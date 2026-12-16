using System;
using System.Collections.Generic;
using System.Windows.Media;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Microsoft.Win32;

namespace Shima.Providers;

/// <summary>
/// 电源：插拔充电器与低电量提醒，以及 AirPods 蓝牙耳机电量状态集成。
///
/// 这是第一个**瞬时**活动 —— 浮现几秒就自动退场，而不是像媒体/时钟那样常驻。
/// 计时交给 <see cref="Core.ActivityScheduler"/>（见 <see cref="IslandActivity.AutoDismissAfter"/>）。
///
/// 只在"状态真的变了"时才发布：电量每掉 1% 都弹一次会烦死人，
/// 所以记住上一次的交流电状态与低电量档位，只在跨越边界时出声。
/// </summary>
public sealed class PowerProvider : IIslandProvider, IDisposable
{
    private readonly record struct PowerSnapshotKey(
        bool HasStatus,
        byte AcLine,
        byte Percent,
        byte BatteryFlag,
        int LifeMinutes);

    /// <summary>低电量阈值。20% 是 Windows 自己的第一档提醒线。</summary>
    private const int LowBattery = 20;

    /// <summary>危急阈值，用 Critical 优先级压过一切。</summary>
    private const int CriticalBattery = 10;

    private static readonly TimeSpan Dwell = TimeSpan.FromSeconds(3.5);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ManualRestoreNoticeDwell = TimeSpan.FromSeconds(12);
    private static readonly Color EnergySaverAmber = Color.FromRgb(0xF5, 0xB8, 0x2E);

    public const string ManualRestoreActivityId = "power:manual-restore";

    private enum WarnSeverity
    {
        None = 0,
        Low = 1,
        Critical = 2,
    }

    private readonly AirPodsService? _airPods;
    private readonly PowerSaverService? _powerSaver;
    private readonly bool _ownsPowerSaver;
    private readonly Func<(bool Ok, NativeMethods.SYSTEM_POWER_STATUS Status)>? _statusReader;
    private readonly TimeSpan _pollInterval;
    private readonly Lock _gate = new();
    private bool _started;
    private bool _powerSaverSubscribed;
    private bool _languageSubscribed;
    private bool? _lastOnAc;
    private WarnSeverity _lastNotifiedSeverity;   // None < Low(20%) < Critical(10%)
    private int _lastAirPodsWarnLevel;
    private PowerSnapshotKey _lastSnapshotKey;
    private readonly BatteryMilestoneState _milestoneState = new();
    private Timer? _pollTimer;
    private bool _manualRestoreNoticeActive;

    public string Id => "power";

    public event Action<IslandActivity?>? ActivityChanged;

    /// <summary>系统电量、充电状态、剩余估算、节能模式或耳机电量发生实质变化时触发。</summary>
    public event Action? StatusChanged;

    /// <summary>Windows 节能模式 / 节电模式状态或可切换性发生变化时触发。</summary>
    public event Action<PowerSaverState>? EnergySaverChanged;

    /// <summary>节电模式异常退出对账需要用户手动确认恢复（或恢复完成清除）时触发。</summary>
    public event Action<bool>? ManualRestorePendingChanged;

    /// <summary>使用电池放电期间电量每向下跨越 10% 整数档位（90..10）时触发一次。</summary>
    public event Action<int>? BatteryDropMilestone;

    /// <summary>单次充电会话中电量首次达到 80% 或 100% 时各触发一次。</summary>
    public event Action<int>? ChargeThresholdReached;

    public PowerSaverService? PowerSaver => _powerSaver;

    public PowerSaverState? EnergySaverState => _powerSaver?.CurrentState;

    public bool IsEnergySaverOn => _powerSaver?.IsActive ?? false;

    public bool CanToggleEnergySaver => _powerSaver?.CanToggle ?? false;

    public bool ManualRestorePending => _powerSaver?.ManualRestorePending ?? false;

    public uint PendingRestoreThresholdPercent => _powerSaver?.PendingRestoreThresholdPercent ?? PowerSaverService.DefaultRestoreThreshold;

    public bool IsOnAcPower => _powerSaver?.IsOnAcPower ?? (ReadStatus(out var st) && st.ACLineStatus == 1);

    public string EnergySaverHint => _powerSaver?.StatusHint ?? string.Empty;

    public PowerProvider(AirPodsService? airPods = null, PowerSaverService? powerSaver = null)
        : this(airPods, powerStatusReader: null, pollInterval: null, powerSaver: powerSaver)
    {
    }

    internal PowerProvider(
        AirPodsService? airPods,
        Func<(bool Ok, NativeMethods.SYSTEM_POWER_STATUS Status)>? powerStatusReader,
        TimeSpan? pollInterval = null,
        PowerSaverService? powerSaver = null)
    {
        _airPods = airPods;
        _statusReader = powerStatusReader;
        _pollInterval = pollInterval is { } custom && custom > TimeSpan.Zero
            ? custom
            : DefaultPollInterval;

        if (powerSaver is not null)
        {
            _powerSaver = powerSaver;
            _ownsPowerSaver = false;
        }
        else if (powerStatusReader is null)
        {
            _powerSaver = new PowerSaverService();
            _ownsPowerSaver = true;
        }
    }

    public bool ToggleEnergySaver() => TryToggleEnergySaver(out _);

    public bool TryToggleEnergySaver(out string? failureReason)
    {
        if (_powerSaver is null)
        {
            failureReason = null;
            return false;
        }
        return _powerSaver.ToggleEnergySaver(out failureReason);
    }

    public bool TrySetEnergySaver(bool enable, out string? failureReason)
    {
        if (_powerSaver is null)
        {
            failureReason = null;
            return false;
        }
        return _powerSaver.TrySetEnergySaver(enable, out failureReason);
    }

    public Task<bool> ToggleEnergySaverAsync(CancellationToken ct = default)
        => _powerSaver is null ? Task.FromResult(false) : _powerSaver.ToggleEnergySaverAsync(ct);

    public Task<bool> SetEnergySaverAsync(bool enable, CancellationToken ct = default)
        => _powerSaver is null ? Task.FromResult(false) : _powerSaver.SetEnergySaverAsync(enable, ct);

    public bool TryRestoreManualPowerSaver(out string? failureReason, Guid? confirmedLegacySchemeId = null)
    {
        if (_powerSaver is null)
        {
            failureReason = null;
            return false;
        }

        var ok = _powerSaver.TryRestoreManualPowerSaver(out failureReason, confirmedLegacySchemeId);
        if (ok)
        {
            ClearManualRestoreNotice();
        }
        return ok;
    }

    public Task<bool> RestoreManualPowerSaverAsync(CancellationToken ct = default)
        => _powerSaver is null ? Task.FromResult(false) : _powerSaver.RestoreManualPowerSaverAsync(ct);

    private string? RestoreHint => EnergySaverState is { } state &&
        (state.RestoreRestriction is not null || state.LegacyRestoreSchemeId.HasValue) ? state.StatusHint : null;

    public IslandActivity BuildManualRestoreActivity()
    {
        var restoreTarget = PendingRestoreThresholdPercent;
        return new IslandActivity
        {
            Id = ManualRestoreActivityId,
            ProviderId = Id,
            Priority = ActivityPriority.High,
            Glyph = "\uE7BA",
            Title = Loc.Island.PowerSaverManualRestoreTitle,
            Subtitle = RestoreHint ?? Loc.Island.PowerSaverManualRestoreSubtitle(restoreTarget),
            AccentColor = EnergySaverAmber,
            AutoDismissAfter = ManualRestoreNoticeDwell,
            WantsMainSlot = true,
        };
    }

    public void PublishManualRestoreNotice()
    {
        if (!ManualRestorePending) return;
        lock (_gate)
        {
            _manualRestoreNoticeActive = true;
        }
        ActivityChanged?.Invoke(BuildManualRestoreActivity());
    }

    private void ClearManualRestoreNotice()
    {
        bool shouldClear;
        lock (_gate)
        {
            shouldClear = _manualRestoreNoticeActive;
            _manualRestoreNoticeActive = false;
        }
        if (shouldClear)
        {
            ActivityChanged?.Invoke(null);
        }
    }

    public Task StartAsync()
    {
        lock (_gate)
        {
            if (_started) return Task.CompletedTask;

            // 先记下当前状态但**不发布** —— 否则开机自启时会凭空弹一条电源通知
            _milestoneState.Reset();
            if (ReadStatus(out var status) && status.ACLineStatus is 0 or 1)
            {
                _lastOnAc = status.ACLineStatus == 1;
                _lastNotifiedSeverity = WarnSeverityOf(status);
                _lastSnapshotKey = SnapshotKeyOf(hasStatus: true, status);
                _milestoneState.Update(status.ACLineStatus == 1, PercentOf(status));
            }
            else
            {
                _lastOnAc = null;
                _lastNotifiedSeverity = WarnSeverity.None;
                _lastSnapshotKey = default;
            }

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            if (_airPods != null)
            {
                _airPods.StatusChanged += OnAirPodsStatusChanged;
                _airPods.LidOpenedOrConnected += OnAirPodsStatusChanged;
                _airPods.Disconnected += OnAirPodsDisconnected;
            }

            _pollTimer = new Timer(_ => PollSystemPower(), null, _pollInterval, _pollInterval);
            if (_powerSaver is not null && !_powerSaverSubscribed)
            {
                _powerSaver.StateChanged += OnPowerSaverStateChanged;
                _powerSaver.ManualRestorePendingChanged += OnPowerSaverManualRestorePendingChanged;
                _powerSaverSubscribed = true;
            }
            if (!_languageSubscribed)
            {
                Loc.Changed += OnLanguageChanged;
                _languageSubscribed = true;
            }
            _started = true;
        }

        if (_powerSaver is not null)
        {
            if (_ownsPowerSaver) _powerSaver.Start();
            else _powerSaver.Refresh();

            if (_powerSaver.ManualRestorePending)
            {
                PublishManualRestoreNotice();
            }
        }
        return Task.CompletedTask;
    }

    public void Stop()
    {
        Timer? timerToDispose;
        bool shouldStopPowerSaver = false;
        lock (_gate)
        {
            if (!_started) return;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            if (_airPods != null)
            {
                _airPods.StatusChanged -= OnAirPodsStatusChanged;
                _airPods.LidOpenedOrConnected -= OnAirPodsStatusChanged;
                _airPods.Disconnected -= OnAirPodsDisconnected;
            }

            if (_powerSaver is not null && _powerSaverSubscribed)
            {
                _powerSaver.StateChanged -= OnPowerSaverStateChanged;
                _powerSaver.ManualRestorePendingChanged -= OnPowerSaverManualRestorePendingChanged;
                _powerSaverSubscribed = false;
                shouldStopPowerSaver = _ownsPowerSaver;
            }
            if (_languageSubscribed)
            {
                Loc.Changed -= OnLanguageChanged;
                _languageSubscribed = false;
            }

            timerToDispose = _pollTimer;
            _pollTimer = null;
            _started = false;
            _lastNotifiedSeverity = WarnSeverity.None;
            _lastSnapshotKey = default;
            _manualRestoreNoticeActive = false;
            _milestoneState.Reset();
            Interlocked.Exchange(ref _lastAirPodsWarnLevel, 0);
        }

        if (shouldStopPowerSaver)
        {
            try { _powerSaver?.Stop(); }
            catch { }
        }

        try { timerToDispose?.Dispose(); }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        if (_ownsPowerSaver)
        {
            try { _powerSaver?.Dispose(); }
            catch { }
        }
    }

    internal void PollNowForTest() => EvaluateSystemPower(publishTransientEvents: true);

    internal void ResumeForTest() => EvaluateSystemPower(publishTransientEvents: false);

    private void OnAirPodsDisconnected()
    {
        bool active;
        lock (_gate)
        {
            active = _started;
        }

        Interlocked.Exchange(ref _lastAirPodsWarnLevel, 0);
        if (active) SafeInvokeStatusChanged();
    }

    private void OnAirPodsStatusChanged(AirPodsStatus status)
    {
        int? minUnchargedBud = null;
        if (status.LeftPct is { } l && !status.LeftCharging)
            minUnchargedBud = l;
        if (status.RightPct is { } r && !status.RightCharging)
            minUnchargedBud = minUnchargedBud.HasValue ? Math.Min(minUnchargedBud.Value, r) : r;

        IslandActivity? activity = null;
        lock (_gate)
        {
            if (!_started) return;

            if (minUnchargedBud is { } criticalPct && criticalPct <= CriticalBattery)
            {
                if (Interlocked.Exchange(ref _lastAirPodsWarnLevel, CriticalBattery) != CriticalBattery)
                {
                    activity = new IslandActivity
                    {
                        Id = "power:airpods:critical",
                        ProviderId = Id,
                        Priority = ActivityPriority.High,
                        Glyph = "\uE7F6",
                        Title = Loc.Island.AirPodsBatteryCriticalTitle(status.DeviceName),
                        Subtitle = Loc.Island.AirPodsBatteryLowSub(criticalPct),
                        Progress = criticalPct / 100.0,
                        AutoDismissAfter = TimeSpan.FromSeconds(5),
                    };
                }
            }
            else
            {
                int? minReportedBud = null;
                if (status.LeftPct is { } lp) minReportedBud = lp;
                if (status.RightPct is { } rp)
                    minReportedBud = minReportedBud.HasValue ? Math.Min(minReportedBud.Value, rp) : rp;

                if (minReportedBud is > LowBattery)
                {
                    Interlocked.Exchange(ref _lastAirPodsWarnLevel, 0);
                }
            }
        }

        if (activity != null)
        {
            ActivityChanged?.Invoke(activity);
        }

        SafeInvokeStatusChanged();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.StatusChange && e.Mode != PowerModes.Resume)
            return;

        _powerSaver?.Refresh();
        EvaluateSystemPower(publishTransientEvents: e.Mode == PowerModes.StatusChange);
    }

    private void OnPowerSaverStateChanged(PowerSaverState state)
    {
        var handler = EnergySaverChanged;
        if (handler is not null)
        {
            foreach (Action<PowerSaverState> subscriber in handler.GetInvocationList())
            {
                try
                {
                    subscriber(state);
                }
                catch (Exception ex)
                {
                    Diag.Log($"[Power] EnergySaverChanged 订阅者异常: {ex.GetType().Name}");
                }
            }
        }

        bool active;
        lock (_gate) active = _started;
        if (active) SafeInvokeStatusChanged();
    }

    private void OnPowerSaverManualRestorePendingChanged(bool pending)
    {
        var handler = ManualRestorePendingChanged;
        if (handler is not null)
        {
            foreach (Action<bool> subscriber in handler.GetInvocationList())
            {
                try
                {
                    subscriber(pending);
                }
                catch (Exception ex)
                {
                    Diag.Log($"[Power] ManualRestorePendingChanged 订阅者异常: {ex.GetType().Name}");
                }
            }
        }

        bool active;
        lock (_gate) active = _started;
        if (!pending) ClearManualRestoreNotice();
        if (!active) return;

        if (pending) PublishManualRestoreNotice();

        SafeInvokeStatusChanged();
    }

    private void OnLanguageChanged(UiLanguage _)
    {
        bool active;
        bool republishManualNotice;
        lock (_gate)
        {
            active = _started;
            republishManualNotice = _started && _manualRestoreNoticeActive && ManualRestorePending;
        }
        if (republishManualNotice) PublishManualRestoreNotice();
        if (active) SafeInvokeStatusChanged();
    }

    private void PollSystemPower() => EvaluateSystemPower(publishTransientEvents: true);

    private void EvaluateSystemPower(bool publishTransientEvents)
    {
        // 未知 AC 状态不是一次拔电。保留供电方式、报警档位和里程碑基线，等待有效样本。
        if (!ReadStatus(out var status) || status.ACLineStatus is not (0 or 1))
            return;

        var onAc = status.ACLineStatus == 1;
        var warn = WarnSeverityOf(status);
        var nextKey = SnapshotKeyOf(hasStatus: true, status);

        bool plugChanged;
        bool warnEscalated;
        bool snapshotChanged;
        int? dropMilestone;
        int? chargeMilestone;
        lock (_gate)
        {
            if (!_started) return;
            plugChanged = _lastOnAc is { } prev && prev != onAc;
            // 唤醒时只同步观测值，不消耗尚未推送的低电提醒。接电或电量回升则复位。
            warnEscalated = publishTransientEvents && warn > _lastNotifiedSeverity;
            snapshotChanged = nextKey != _lastSnapshotKey;
            (dropMilestone, chargeMilestone) = _milestoneState.Update(onAc, PercentOf(status));

            _lastOnAc = onAc;
            if (warnEscalated || (warn < _lastNotifiedSeverity && (onAc || PercentOf(status).HasValue)))
                _lastNotifiedSeverity = warn;
            _lastSnapshotKey = nextKey;
        }

        if (publishTransientEvents)
        {
            if (warnEscalated) PublishWarning(status, ThresholdFor(warn));
            else if (plugChanged) PublishPlug(status, onAc);

            if (dropMilestone is { } dm)
                SafeInvokeMilestone(BatteryDropMilestone, dm, nameof(BatteryDropMilestone));
            if (chargeMilestone is { } cm)
                SafeInvokeMilestone(ChargeThresholdReached, cm, nameof(ChargeThresholdReached));
        }

        if (snapshotChanged || plugChanged || warnEscalated)
        {
            SafeInvokeStatusChanged();
        }
    }

    private void PublishPlug(NativeMethods.SYSTEM_POWER_STATUS status, bool onAc)
    {
        var pct = PercentOf(status);
        var full = onAc && pct >= 100;

        ActivityChanged?.Invoke(new IslandActivity
        {
            Id = $"power:{(onAc ? "ac" : "battery")}",
            ProviderId = Id,
            Priority = ActivityPriority.High,
            Glyph = GlyphFor(status),
            Title = full ? Loc.Island.BatteryFullyCharged : onAc ? Loc.Island.BatteryCharging : Loc.Island.BatteryOnBattery,
            Subtitle = pct is { } p ? $"{p}%" : null,
            Progress = pct is { } q ? q / 100.0 : null,
            AutoDismissAfter = Dwell,
        });
    }

    private void PublishWarning(NativeMethods.SYSTEM_POWER_STATUS status, int level)
    {
        var pct = PercentOf(status);

        ActivityChanged?.Invoke(new IslandActivity
        {
            Id = $"power:low{level}",
            ProviderId = Id,
            Priority = level == CriticalBattery
                ? ActivityPriority.Critical
                : ActivityPriority.High,
            Glyph = GlyphFor(status),
            Title = level == CriticalBattery ? Loc.Island.BatteryCritical : Loc.Island.BatteryLow,
            Subtitle = pct is { } p ? Loc.Island.BatteryRemaining(p) : null,
            Progress = pct is { } q ? q / 100.0 : null,
            // 低电量比插拔更值得多看两眼
            AutoDismissAfter = TimeSpan.FromSeconds(5),
        });
    }

    /// <summary>
    /// 主动查看时用的那条活动 —— 右键工具栏点「电量」走这里。
    ///
    /// 这个 Provider 平时**只在事件发生时**说话（插拔充电器、电量跌破档位），
    /// 所以"现在还剩多少电"从来没有一条常驻活动可看。这条补上那个缺口。
    /// 台式机（没有电池）且无耳机时返回 null，工具栏据此把按钮置灰；若连接了 AirPods 则展示耳机电量。
    /// </summary>
    public IslandActivity? BuildPeek()
    {
        var hasSystemPower = ReadStatus(out var status);
        if (hasSystemPower && status.ACLineStatus is not (0 or 1))
        {
            lock (_gate)
            {
                if (_lastOnAc is { } confirmed)
                    status.ACLineStatus = confirmed ? (byte)1 : (byte)0;
            }
        }
        var pct = hasSystemPower ? PercentOf(status) : null;
        var airPodsStatus = _airPods?.CurrentStatus;
        var manualRestorePending = ManualRestorePending;

        // 若电脑既无自身电池，也无 AirPods 连接，则返回 null（工具栏置灰按钮）；
        // 但若存在待用户手动恢复的节电阈值残留，仍允许点击查看并执行一键恢复
        if (pct is null && airPodsStatus is null)
            return manualRestorePending ? BuildManualRestoreActivity() : null;

        // 台式机无内置电池但连接了 AirPods：直接以 AirPods 作为电量模块的主体展示
        if (pct is null && airPodsStatus is not null)
        {
            if (manualRestorePending)
                return BuildManualRestoreActivity();

            var apSummary = FormatAirPodsSummary(airPodsStatus);
            return new IslandActivity
            {
                Id = "power:peek:airpods",
                ProviderId = Id,
                Priority = ActivityPriority.High,
                Glyph = "\uE7F6",
                Title = airPodsStatus.DeviceName,
                Subtitle = apSummary,
                WantsMainSlot = true,
            };
        }

        // 笔记本有自身电池：展示 PC 电池，若同时连接了 AirPods 则合并显示耳机电量
        var onAc = status.ACLineStatus == 1;
        var full = onAc && pct >= 99;
        var energySaverOn = IsEnergySaverOn;

        // 剩余时间只有用电池时才有意义，而且系统常给 -1（还没算出来）
        var left = status.ACLineStatus == 0 && status.BatteryLifeTime > 0
            ? TimeSpan.FromSeconds(status.BatteryLifeTime)
            : (TimeSpan?)null;

        var detail = status.ACLineStatus is not (0 or 1)
            ? Loc.Pick("Power source unknown", "供电状态未知")
            : left is { } span
            ? Loc.Island.BatteryTimeLeft(span)
            : onAc ? (full ? Loc.Island.BatteryPluggedIn : Loc.Island.BatteryCharging) : Loc.Island.BatteryOnBattery;

        if (energySaverOn)
        {
            detail = $"{detail} · {Loc.Island.EnergySaverShort}";
        }

        if (manualRestorePending)
        {
            detail = $"{detail} · {RestoreHint ?? Loc.Island.PowerSaverManualRestoreShort(PendingRestoreThresholdPercent)}";
        }

        if (airPodsStatus is not null)
        {
            var apSummary = FormatAirPodsSummary(airPodsStatus);
            detail = $"{detail} · {apSummary}";
        }

        return new IslandActivity
        {
            Id = "power:peek",
            ProviderId = Id,
            Priority = ActivityPriority.High,
            Glyph = GlyphFor(status),
            Title = Loc.Island.BatteryTitle(pct!.Value),
            Subtitle = detail,
            Progress = pct is { } p ? p / 100.0 : null,
            AccentColor = (energySaverOn || manualRestorePending) ? EnergySaverAmber : null,
            WantsMainSlot = true,

            // 没有 AutoDismissAfter：主动看的东西不该自己跑掉
        };
    }

    private static string FormatAirPodsSummary(AirPodsStatus status)
    {
        var parts = new List<string>();
        if (status.LeftPct is { } l) parts.Add(Loc.Island.AirPodsLeftTag(l, status.LeftCharging));
        if (status.RightPct is { } r) parts.Add(Loc.Island.AirPodsRightTag(r, status.RightCharging));
        if (status.CasePct is { } c) parts.Add(Loc.Island.AirPodsCaseTag(c, status.CaseCharging));

        if (parts.Count == 0) return status.DeviceName;
        return $"{status.DeviceName}: {string.Join("  ", parts)}";
    }

    private bool ReadStatus(out NativeMethods.SYSTEM_POWER_STATUS status)
    {
        if (_statusReader is not null)
        {
            try
            {
                var (ok, value) = _statusReader();
                status = ok ? value : default;
                return ok;
            }
            catch
            {
                status = default;
                return false;
            }
        }

        return TryRead(out status);
    }

    private static PowerSnapshotKey SnapshotKeyOf(bool hasStatus, NativeMethods.SYSTEM_POWER_STATUS status)
    {
        if (!hasStatus) return default;

        var lifeMinutes = status.ACLineStatus != 1 && status.BatteryLifeTime > 0
            ? status.BatteryLifeTime / 60
            : -1;

        return new PowerSnapshotKey(
            HasStatus: true,
            AcLine: status.ACLineStatus,
            Percent: status.BatteryLifePercent,
            BatteryFlag: status.BatteryFlag,
            LifeMinutes: lifeMinutes);
    }

    private void SafeInvokeStatusChanged()
    {
        var handler = StatusChanged;
        if (handler is null) return;

        foreach (Action subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber();
            }
            catch (Exception ex)
            {
                Diag.Log($"[Power] StatusChanged 订阅者异常: {ex.GetType().Name}");
            }
        }
    }

    private static bool TryRead(out NativeMethods.SYSTEM_POWER_STATUS status)
    {
        try { return NativeMethods.GetSystemPowerStatus(out status); }
        catch { status = default; return false; }
    }

    private static int? PercentOf(NativeMethods.SYSTEM_POWER_STATUS status)
        => status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null;

    /// <summary>返回当前低电提醒严重度：None(正常) &lt; Low(≤20%) &lt; Critical(≤10%)。</summary>
    private static WarnSeverity WarnSeverityOf(NativeMethods.SYSTEM_POWER_STATUS status)
    {
        if (status.ACLineStatus != 0) return WarnSeverity.None;          // 充着电不提醒
        if (PercentOf(status) is not { } pct) return WarnSeverity.None;

        if (pct <= CriticalBattery) return WarnSeverity.Critical;
        if (pct <= LowBattery) return WarnSeverity.Low;
        return WarnSeverity.None;
    }

    private static int ThresholdFor(WarnSeverity severity) => severity switch
    {
        WarnSeverity.Critical => CriticalBattery,
        WarnSeverity.Low => LowBattery,
        _ => 0,
    };

    /// <summary>Battery0–Battery10 是连号的 E850–E85A。</summary>
    private const int Battery0 = 0xE850;

    /// <summary>BatteryCharging0–BatteryCharging9 是连号的 E85B–E864。</summary>
    private const int BatteryCharging0 = 0xE85B;

    /// <summary>
    /// 按电量取档。只用上面两段**连号**区间，不碰 BatteryCharging10 ——
    /// 那个码位在 MDL2 与 Fluent 两套字体里对不上，充满时回落到静态满电池即可。
    /// 字形码位属于编译期无声、运行期渲染成豆腐块的那类东西，宁可少用几个。
    /// </summary>
    private static string GlyphFor(NativeMethods.SYSTEM_POWER_STATUS status)
    {
        // 没有电池（台式机）就拿满电池当电源指示
        if ((status.BatteryFlag & 128) != 0) return ((char)(Battery0 + 10)).ToString();

        var pct = PercentOf(status) ?? 100;
        var step = Math.Clamp((int)Math.Round(pct / 10.0), 0, 10);

        if (status.ACLineStatus != 1) return ((char)(Battery0 + step)).ToString();

        return step >= 10
            ? ((char)(Battery0 + 10)).ToString()
            : ((char)(BatteryCharging0 + step)).ToString();
    }

    private static void SafeInvokeMilestone(Action<int>? handler, int value, string eventName)
    {
        if (handler is null) return;

        foreach (Action<int> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(value);
            }
            catch (Exception ex)
            {
                Diag.Log($"[Power] {eventName} 订阅者异常: {ex.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// 电池里程碑纯状态机：
    /// 1) 放电每向下跨越 10% 整数档（90..10）触发一次，带 3% 回升滞回避免边界抖动；
    /// 2) 充电达到 80% 与 100% 在每次充电会话各触发一次，仅在拔电或跌破复位阈值（&lt;75% / &lt;95%）后重置。
    /// </summary>
    internal sealed class BatteryMilestoneState
    {
        public const int DropHysteresis = 3;
        public const int Charge80ResetThreshold = 75;
        public const int Charge100ResetThreshold = 95;

        private bool _initialized;
        private bool _lastOnAc;
        private int _lastDropMilestone = 100;
        private bool _charged80Notified;
        private bool _charged100Notified;

        public void Reset()
        {
            _initialized = false;
            _lastOnAc = false;
            _lastDropMilestone = 100;
            _charged80Notified = false;
            _charged100Notified = false;
        }

        public (int? DropMilestone, int? ChargeMilestone) Update(bool onAc, int? percent)
        {
            if (percent is not { } rawPct)
                return (null, null);

            var pct = Math.Clamp(rawPct, 0, 100);

            if (!_initialized)
            {
                _initialized = true;
                _lastOnAc = onAc;
                _lastDropMilestone = BaselineDropMilestone(pct);
                _charged80Notified = onAc && pct >= 80;
                _charged100Notified = onAc && pct >= 100;
                return (null, null);
            }

            while (_lastDropMilestone < 100 && pct >= _lastDropMilestone + DropHysteresis)
                _lastDropMilestone += 10;

            int? dropMilestone = null;
            if (!onAc && pct <= 90)
            {
                var crossed = Math.Max(10, ((pct + 9) / 10) * 10);
                if (crossed < _lastDropMilestone)
                {
                    dropMilestone = crossed;
                    _lastDropMilestone = crossed;
                }
            }

            int? chargeMilestone = null;
            if (!onAc)
            {
                _charged80Notified = false;
                _charged100Notified = false;
            }
            else if (!_lastOnAc)
            {
                _charged80Notified = pct >= 80;
                _charged100Notified = pct >= 100;
            }
            else
            {
                if (pct < Charge80ResetThreshold) _charged80Notified = false;
                if (pct < Charge100ResetThreshold) _charged100Notified = false;

                if (pct >= 100 && !_charged100Notified)
                {
                    _charged100Notified = true;
                    _charged80Notified = true;
                    chargeMilestone = 100;
                }
                else if (pct >= 80 && !_charged80Notified)
                {
                    _charged80Notified = true;
                    chargeMilestone = 80;
                }
            }

            _lastOnAc = onAc;
            return (dropMilestone, chargeMilestone);
        }

        internal static int BaselineDropMilestone(int pct)
        {
            var clamped = Math.Clamp(pct, 0, 100);
            return ((clamped + 9) / 10) * 10;
        }
    }
}
