using System.Runtime.InteropServices;
using IslandX.Interop;
using Microsoft.Win32;
using Windows.System.Power;

namespace IslandX.Core;

/// <summary>
/// Windows 节能模式 / 节电模式（Energy Saver / Battery Saver）当前状态快照。
/// </summary>
public sealed record PowerSaverState(
    bool IsActive,
    bool CanToggle,
    bool IsOnAcPower,
    bool HasBattery,
    bool SupportsAcToggle,
    int? BatteryPercent,
    uint? DcThresholdPercent,
    string StatusHint,
    bool ManualRestorePending = false,
    string? RestoreRestriction = null,
    Guid? LegacyRestoreSchemeId = null);

/// <summary>
/// 需持久化到 <see cref="AppConfig"/> 的节电模式归属与阈值状态快照。
/// </summary>
public readonly record struct PowerSaverPersistenceState(
    uint? RestoreThreshold,
    bool EnabledByShima,
    uint? AppliedThreshold,
    Guid? SchemeId = null);

/// <summary>
/// 启动对账结果：决定自动恢复原阈值、尊重外部修改并清标，或保持系统现状等待用户确认。
/// </summary>
public enum PowerSaverReconciliationOutcome
{
    NotNeeded,
    AutoRestored,
    ClearedExternallyChanged,
    ManualRestoreRequired,
}

public readonly record struct PowerSaverReconciliationResult(
    PowerSaverReconciliationOutcome Outcome,
    uint? ObservedDcThreshold,
    uint? RestoredThreshold,
    string? FailureReason);

/// <summary>
/// Windows 11 24H2+ <c>WNF_PO_ENERGY_SAVER_OVERRIDE</c> 三态覆盖值：
/// 0 = 强制关闭（覆盖电池低电量自动开启）、1 = 强制开启、2 = 清除覆盖（按自动阈值运行）。
/// </summary>
internal enum WnfEnergySaverOverrideMode
{
    ForceOff = 0,
    ForceOn = 1,
    Auto = 2,
}

/// <summary>
/// 低层系统读写抽象，供 <see cref="PowerSaverService"/> 在真实 Win32/WNF 与单元测试替身间切换。
/// </summary>
internal interface IPowerSaverBackend : IDisposable
{
    PowerSaverHardwareSnapshot ReadSnapshot();
    bool TrySetWnfEnergySaver(bool enable, out int errorCode);
    bool TrySetWnfEnergySaverOverride(WnfEnergySaverOverrideMode mode, out int errorCode)
        => TrySetWnfEnergySaver(mode == WnfEnergySaverOverrideMode.ForceOn, out errorCode);
    // 只读后端默认拒绝写入。可写后端须在写前核对计划和旧值，激活前再次核对计划。
    bool TryWriteDcThreshold(Guid schemeId, uint expected, uint threshold, out uint errorCode, out bool attempted)
    {
        attempted = false;
        errorCode = 50; // ERROR_NOT_SUPPORTED
        return false;
    }
    void Subscribe(Action onChanged);
    void Unsubscribe();
}

internal readonly record struct PowerSaverHardwareSnapshot(
    bool HasSystemPower,
    bool HasBattery,
    bool IsOnAcPower,
    int? BatteryPercent,
    bool LegacyBatterySaverFlag,
    bool WinRtEnergySaverOn,
    bool SupportsWnfEnergySaver,
    bool WnfEnergySaverOn,
    uint? DcThresholdPercent,
    bool CanWriteDcThreshold,
    Guid? SchemeId = null,
    int? WnfStateValue = null,
    int? WnfOverrideValue = null);

/// <summary>
/// Windows 11 节能模式 / 节电模式服务：
/// <list type="bullet">
///   <item>在 Windows 11 24H2+ 上优先使用零 UAC、AC/DC 双通的 WNF 状态通道（<c>WNF_PO_ENERGY_SAVER_OVERRIDE</c> / <c>WNF_PO_ENERGY_SAVER_STATE</c>），并经读回核实生效后再汇报成功。</item>
///   <item>在旧版 Windows 10 / 23H2 上自动回退到 <c>powrprof.dll</c> <c>SUB_ENERGYSAVER / ESBATTTHRESHOLD</c>（DC 切换并保留用户原有阈值，AC 限制时诚实暴露 <c>CanToggle = false</c> 与说明，绝不伪造成功）。</item>
///   <item>事件驱动监听（WNF 订阅 + <c>PowerSettingRegisterNotification</c> + <c>PowerModeChanged</c> + WinRT <c>EnergySaverStatusChanged</c>），闲时 0 轮询、0% CPU。</item>
/// </list>
/// </summary>
public sealed class PowerSaverService : IDisposable
{
    internal const uint DefaultRestoreThreshold = 20;
    internal const uint EnabledDcThreshold = 100;
    private const int VerifyTimeoutMs = 350;
    private const int VerifyPollStepMs = 10;

    private readonly IPowerSaverBackend _backend;
    private readonly Lock _gate = new();
    private readonly Lock _lifecycleGate = new();
    private readonly Lock _toggleGate = new();
    private readonly Func<int, bool>? _delayWait;

    private volatile bool _started;
    private volatile bool _disposed;
    private uint? _savedDcThreshold;
    private bool _enabledByShima;
    private uint? _appliedDcThreshold;
    private Guid? _schemeId;
    private bool _manualRestorePending;
    private PowerSaverState _currentState;

    public PowerSaverService()
        : this(new Win32PowerSaverBackend(), delayWait: null)
    {
    }

    internal PowerSaverService(IPowerSaverBackend backend, Func<int, bool>? delayWait = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _delayWait = delayWait;
        _currentState = BuildStateLocked(_backend.ReadSnapshot());
    }

    public PowerSaverState CurrentState
    {
        get
        {
            lock (_gate) return _currentState;
        }
    }

    public bool IsActive => CurrentState.IsActive;

    public bool CanToggle => CurrentState.CanToggle;

    public bool IsOnAcPower => CurrentState.IsOnAcPower;

    public string StatusHint => CurrentState.StatusHint;

    public bool EnabledByShima
    {
        get
        {
            lock (_gate) return _enabledByShima;
        }
    }

    public uint? SavedDcThreshold
    {
        get
        {
            lock (_gate) return _savedDcThreshold;
        }
    }

    public uint? AppliedDcThreshold
    {
        get
        {
            lock (_gate) return _appliedDcThreshold;
        }
    }

    public bool ManualRestorePending
    {
        get
        {
            lock (_gate) return _manualRestorePending;
        }
    }

    public uint PendingRestoreThresholdPercent
    {
        get
        {
            lock (_gate) return PendingRestoreThresholdLocked();
        }
    }

    public event Action<PowerSaverState>? StateChanged;

    /// <summary>
    /// 写入恢复记录成功后通知观察者。持久化由 PersistState 同步完成。
    /// </summary>
    public event Action<uint>? SavedDcThresholdChanged;

    /// <summary>
    /// 在修改阈值前同步保存完整恢复记录。未接线或保存失败时禁止接管。
    /// </summary>
    public Func<PowerSaverPersistenceState, bool>? PersistState { get; set; }

    /// <summary>通知观察者已保存的恢复记录。</summary>
    public event Action<PowerSaverPersistenceState>? PersistenceStateChanged;

    /// <summary>
    /// 启动对账发现状态不确定且未擅自改动系统设置，需要界面提示用户一键恢复或已清除时触发。
    /// </summary>
    public event Action<bool>? ManualRestorePendingChanged;

    /// <summary>
    /// 用配置里持久化的原阈值做初值。只在尚未从系统读到"关闭态阈值"时生效 ——
    /// 系统当前真实的关闭态阈值永远优先。
    /// </summary>
    public void SeedSavedDcThreshold(uint threshold)
    {
        if (threshold >= EnabledDcThreshold) return;
        lock (_gate)
        {
            _savedDcThreshold ??= threshold;
        }
    }

    /// <summary>
    /// 用配置里持久化的原阈值与"是否由 Shima 开启"标记做初值，供启动对账使用。
    /// </summary>
    public void SeedPersistenceState(uint? savedDcThreshold, bool enabledByShima,
        uint? appliedThreshold = null, Guid? schemeId = null)
    {
        lock (_gate)
        {
            _savedDcThreshold = savedDcThreshold < EnabledDcThreshold ? savedDcThreshold : null;
            _enabledByShima = enabledByShima;
            _appliedDcThreshold = enabledByShima && appliedThreshold == EnabledDcThreshold ? appliedThreshold : null;
            _schemeId = enabledByShima && schemeId != Guid.Empty ? schemeId : null;
        }
    }

    public void Start()
    {
        PowerSaverState? stateToNotify = null;

        lock (_lifecycleGate)
        {
            lock (_gate)
            {
                if (_disposed || _started) return;
                _started = true;
            }

            try
            {
                _backend.Subscribe(OnBackendChanged);
                Loc.Changed += OnLanguageChanged;

                var snap = _backend.ReadSnapshot();
                lock (_gate)
                {
                    RememberThresholdIfOff(snap);
                    var updated = BuildStateLocked(snap);
                    if (updated != _currentState)
                        stateToNotify = updated;
                    _currentState = updated;
                }
            }
            catch
            {
                lock (_gate) _started = false;
                try { Loc.Changed -= OnLanguageChanged; } catch { }
                try { _backend.Unsubscribe(); } catch { }
                throw;
            }
        }

        if (stateToNotify is { } sn) SafeInvokeStateChanged(sn);
    }

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            lock (_gate)
            {
                if (!_started) return;
                _started = false;
            }

            // 必须在释放 _gate 后再同步反注册 WNF / PowerSetting，
            // 防止在途回调进入 OnBackendChanged -> Refresh 争抢 _gate 导致 AB-BA 死锁。
            Loc.Changed -= OnLanguageChanged;
            _backend.Unsubscribe();
        }
    }

    public void Dispose()
    {
        bool shouldDisposeBackend = false;
        lock (_lifecycleGate)
        {
            bool wasStarted;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                wasStarted = _started;
                _started = false;
            }

            if (wasStarted)
            {
                Loc.Changed -= OnLanguageChanged;
                _backend.Unsubscribe();
            }

            shouldDisposeBackend = true;
        }

        if (shouldDisposeBackend)
        {
            _backend.Dispose();
        }
    }

    /// <summary>立即从系统重读一次状态；若快照变化则触发 <see cref="StateChanged"/>。</summary>
    public PowerSaverState Refresh()
    {
        // 外部改值可以清标，但计划切换、恢复失败和写入中的回调都不能丢失接管记录。
        // UI 刷新不得阻塞正在等待 Dispatcher 落盘的切换线程。
        if (!_toggleGate.IsHeldByCurrentThread && _toggleGate.TryEnter())
        {
            try
            {
                if (!_disposed && EnabledByShima && !ManualRestorePending)
                {
                    var observed = _backend.ReadSnapshot();
                    if (observed.SchemeId is { } id && id == _schemeId &&
                        observed.DcThresholdPercent is { } dc && dc < EnabledDcThreshold)
                        ClearOwnership(dc);
                    else if (observed.SchemeId != _schemeId)
                        SetManualRestorePendingState(true);
                }
            }
            finally { _toggleGate.Exit(); }
        }

        PowerSaverState updated;
        bool changed;
        lock (_gate)
        {
            if (_disposed) return _currentState;
            var snap = _backend.ReadSnapshot();
            RememberThresholdIfOff(snap);
            updated = BuildStateLocked(snap);
            changed = updated != _currentState;
            _currentState = updated;
        }
        if (changed && !_disposed) SafeInvokeStateChanged(updated);
        return updated;
    }

    /// <summary>只自动恢复可验证属于原计划且未被用户修改的记录。</summary>
    public PowerSaverReconciliationResult ReconcileStartupState()
    {
        lock (_toggleGate)
        {
            if (_disposed || !EnabledByShima)
                return new(PowerSaverReconciliationOutcome.NotNeeded, null, null, null);

            var snap = _backend.ReadSnapshot();
            var observed = snap.DcThresholdPercent;
            if (_schemeId is not { } scheme || snap.SchemeId != scheme ||
                _appliedDcThreshold != EnabledDcThreshold || observed is not (<= EnabledDcThreshold))
                return PendingResult(observed, RestoreRestriction(snap) ?? LegacyPlanHint);

            if (observed != EnabledDcThreshold)
            {
                if (!ClearOwnership(observed.Value)) return PendingResult(observed, SaveFailedHint);
                Refresh();
                return new(PowerSaverReconciliationOutcome.ClearedExternallyChanged, observed, null, null);
            }

            if (_savedDcThreshold is not { } target)
                return PendingResult(observed, Loc.Island.PowerSaverManualRestoreHint(DefaultRestoreThreshold));

            if (!TryRestoreThreshold(scheme, EnabledDcThreshold, target, out var reason))
                return PendingResult(observed, reason);

            return new(PowerSaverReconciliationOutcome.AutoRestored, observed, target, null);
        }
    }

    private PowerSaverReconciliationResult PendingResult(uint? observed, string? reason)
    {
        SetManualRestorePendingState(true);
        return new(PowerSaverReconciliationOutcome.ManualRestoreRequired, observed, null, reason);
    }

    private static string LegacyPlanHint => Loc.Pick(
        "Previous plan unknown. Confirm the current plan before restoring.",
        "旧记录缺少计划信息，请确认当前电源计划后再恢复。");

    private static string SaveFailedHint => Loc.Pick(
        "Could not save the Battery Saver recovery record.",
        "无法保存节电阈值恢复记录。");

    private static string AutomaticSaverHint => Loc.Pick(
        "Windows turned on Battery Saver. Temporary off is unavailable. Your threshold is unchanged.",
        "系统已自动开启节电模式，当前无法临时关闭。已保留你的自动开启阈值。");

    private string? RestoreRestriction(PowerSaverHardwareSnapshot snap)
    {
        if (snap.SchemeId is null || snap.DcThresholdPercent is not (<= EnabledDcThreshold))
            return Loc.Pick("Unable to verify the current power plan.", "无法确认当前电源计划或节电阈值。");
        if (_schemeId is { } id && snap.SchemeId != id)
            return Loc.Pick("Switch back to the original power plan to restore.", "请切回原电源计划再恢复。");
        if ((_schemeId is null || _appliedDcThreshold is null) && snap.DcThresholdPercent != EnabledDcThreshold)
            return Loc.Pick("Check the original plan. This threshold differs from the previous change.",
                "当前阈值与旧记录不符，请核对原电源计划。");
        return null;
    }

    public Task<bool> RestoreManualPowerSaverAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<bool>(ct);
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return TryRestoreManualPowerSaver(out _);
        }, ct);
    }

    /// <summary>
    /// 旧记录需要用户确认本次显示的计划，提交时再次核对，绝不把确认套到另一计划上。
    /// </summary>
    public bool TryRestoreManualPowerSaver(out string? failureReason, Guid? confirmedLegacySchemeId = null)
    {
        lock (_toggleGate)
        {
            if (_disposed || !EnabledByShima || !ManualRestorePending)
            {
                failureReason = Loc.Pick("No pending restore.", "没有待恢复的节电阈值。");
                return false;
            }

            var snap = _backend.ReadSnapshot();
            failureReason = RestoreRestriction(snap);
            if (failureReason is not null || snap.SchemeId is not { } scheme ||
                snap.DcThresholdPercent is not { } observed)
            {
                Refresh();
                return false;
            }

            if ((_schemeId is null || _appliedDcThreshold is null) && confirmedLegacySchemeId != scheme)
            {
                failureReason = LegacyPlanHint;
                return false;
            }

            var target = PendingRestoreThresholdPercent;
            if (observed != EnabledDcThreshold && observed != target)
            {
                // 等待确认期间用户已自行调整，保留外部设置。
                var cleared = ClearOwnership(observed);
                if (!cleared) failureReason = SaveFailedHint;
                Refresh();
                return cleared;
            }

            return TryRestoreThreshold(scheme, observed, target, out failureReason);
        }
    }

    private bool TryRestoreThreshold(Guid scheme, uint expected, uint target, out string? failureReason)
    {
        var written = _backend.TryWriteDcThreshold(scheme, expected, target, out var error, out _);
        var after = _backend.ReadSnapshot();
        if (!written || after.SchemeId != scheme || after.DcThresholdPercent != target)
        {
            // PowerWriteDCValueIndex 可能已成功但 PowerSetActiveScheme 失败。
            // 保留记录，允许在原计划上重试激活，即使读回值已是目标值。
            failureReason = Loc.Island.PowerSaverRestoreFailed(written ? 13u : error);
            SetManualRestorePendingState(true);
            return false;
        }
        if (!ClearOwnership(target))
        {
            failureReason = SaveFailedHint;
            SetManualRestorePendingState(true);
            return false;
        }
        Refresh();
        failureReason = null;
        return true;
    }

    public bool ToggleEnergySaver(out string? failureReason)
    {
        var target = !CurrentState.IsActive;
        return TrySetEnergySaver(target, out failureReason);
    }

    public Task<bool> ToggleEnergySaverAsync(CancellationToken ct = default)
        => SetEnergySaverAsync(!CurrentState.IsActive, ct);

    public Task<bool> SetEnergySaverAsync(bool enable, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<bool>(ct);
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return TrySetEnergySaver(enable, out _);
        }, ct);
    }

    public bool TrySetEnergySaver(bool enable, out string? failureReason)
    {
        lock (_toggleGate)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    failureReason = Loc.Pick("Power saver service is disposed.", "节电服务已释放。");
                    return false;
                }
            }

            var before = Refresh();

            // 已接管的计划必须先归还阈值，即使系统当前已关闭节电或重新支持直接切换。
            if (!enable && EnabledByShima && !ManualRestorePending)
            {
                var owned = _backend.ReadSnapshot();
                if (_schemeId is not { } scheme || owned.SchemeId != scheme ||
                    owned.DcThresholdPercent != EnabledDcThreshold || _appliedDcThreshold != EnabledDcThreshold ||
                    _savedDcThreshold is not { } target)
                {
                    failureReason = RestoreRestriction(owned) ?? Loc.Pick(
                        "Verify the original Battery Saver threshold.", "请核对原节电阈值。");
                    SetManualRestorePendingState(true);
                    return false;
                }

                if (!TryRestoreThreshold(scheme, EnabledDcThreshold, target, out failureReason))
                    return false;
                if (WaitForActiveState(false, out var settled))
                {
                    Refresh();
                    return true;
                }
                failureReason = settled.BatteryPercent is { } pct && pct <= target
                    ? Loc.Pick($"Battery ({pct}%) is at or below threshold ({target}%).",
                        $"当前电量（{pct}%）未高于自动开启阈值（{target}%）。")
                    : Loc.Pick("Windows did not turn Battery Saver off.", "系统未关闭节电模式。");
                Refresh();
                return false;
            }

            if (ManualRestorePending)
            {
                failureReason = before.StatusHint;
                return false;
            }

            // 幂等：已经在目标状态时直接确认返回，不覆盖用户原有阈值
            if (before.IsActive == enable)
            {
                failureReason = null;
                return true;
            }

            if (!before.CanToggle)
            {
                failureReason = before.StatusHint;
                return false;
            }

            var snap = _backend.ReadSnapshot();

            // 路径 A：Windows 11 24H2+ WNF Energy Saver（零 UAC，AC/DC 均有效，含低电量自动开启时的 ForceOff=0 覆盖）
            if (snap.SupportsWnfEnergySaver)
            {
                var (primaryMode, fallbackMode) = ResolveWnfOverridePlan(snap, enable);
                if (_backend.TrySetWnfEnergySaverOverride(primaryMode, out var wnfErr))
                {
                    if (WaitForActiveState(enable, out _))
                    {
                        Refresh();
                        failureReason = null;
                        return true;
                    }

                    if (fallbackMode is { } retryMode)
                    {
                        Diag.Log($"[PowerSaver] WNF {primaryMode} 未确认切换至 enable={enable}，补发 {retryMode}。");
                        if (_backend.TrySetWnfEnergySaverOverride(retryMode, out var retryErr))
                        {
                            if (WaitForActiveState(enable, out _))
                            {
                                Refresh();
                                failureReason = null;
                                return true;
                            }
                        }
                        else
                        {
                            Diag.Log($"[PowerSaver] WNF 补发 {retryMode} 失败 (rc=0x{retryErr:X8})。");
                        }
                    }

                    failureReason = Loc.Pick(
                        "Windows did not confirm the Energy Saver state change.",
                        "系统未确认节能模式状态变化。");
                    return false;
                }

                Diag.Log($"[PowerSaver] WNF 切换失败 (mode={primaryMode}, rc=0x{wnfErr:X8})，尝试回退 powrprof 阈值路径。");
            }

            // 系统自行开启时，不能靠降低自动开启阈值暂时关闭节电模式。
            if (!enable)
            {
                failureReason = AutomaticSaverHint;
                return false;
            }

            if (EnabledByShima || !snap.HasSystemPower || snap.IsOnAcPower || !snap.HasBattery ||
                !snap.CanWriteDcThreshold || snap.SchemeId is not { } plan || plan == Guid.Empty ||
                snap.DcThresholdPercent is not { } original || original >= EnabledDcThreshold)
            {
                failureReason = Loc.Pick("Cannot safely change the current Battery Saver threshold.",
                    "当前无法安全调整节电阈值。");
                return false;
            }

            var record = new PowerSaverPersistenceState(original, true, EnabledDcThreshold, plan);
            if (!SaveRecord(record))
            {
                failureReason = SaveFailedHint;
                return false;
            }

            try { SavedDcThresholdChanged?.Invoke(original); }
            catch (Exception ex) { Diag.Log($"[PowerSaver] SavedDcThresholdChanged: {ex.GetType().Name}"); }

            bool written = _backend.TryWriteDcThreshold(plan, original, EnabledDcThreshold, out var error, out var attempted);
            if (written && WaitForActiveState(true, out _))
            {
                var verified = _backend.ReadSnapshot();
                if (verified.SchemeId == plan && verified.DcThresholdPercent == EnabledDcThreshold && IsHardwareActive(verified))
                {
                    Refresh();
                    failureReason = null;
                    return true;
                }
            }

            // 激活失败也可能已经写入。只在原计划、仍为本次目标值时补偿，其他计划绝不写入。
            var after = _backend.ReadSnapshot();
            if (!attempted)
            {
                if (!ClearOwnership(original)) SetManualRestorePendingState(true);
            }
            else if (after.SchemeId != plan || after.DcThresholdPercent is not (<= EnabledDcThreshold))
            {
                SetManualRestorePendingState(true);
            }
            else if (after.DcThresholdPercent == EnabledDcThreshold)
            {
                TryRestoreThreshold(plan, EnabledDcThreshold, original, out _);
            }
            else if (!ClearOwnership(after.DcThresholdPercent.Value))
            {
                SetManualRestorePendingState(true);
            }

            Refresh();
            failureReason = written
                ? Loc.Pick("Windows did not confirm the Battery Saver change.", "系统未确认节电模式更改。")
                : Loc.Pick($"Failed to update Battery Saver threshold (0x{error:X8}).",
                    $"更新节电阈值失败（错误码 0x{error:X8}）。");
            return false;
        }
    }

    private void OnBackendChanged()
    {
        if (_started && !_disposed) Refresh();
    }

    private void OnLanguageChanged(UiLanguage _)
    {
        Refresh();
    }

    private void RememberThresholdIfOff(PowerSaverHardwareSnapshot snap)
    {
        if (!_enabledByShima && !IsHardwareActive(snap) && snap.DcThresholdPercent is { } dc && dc < EnabledDcThreshold)
        {
            _savedDcThreshold = dc;
        }
    }

    private uint PendingRestoreThresholdLocked()
        => _savedDcThreshold is { } s && s < EnabledDcThreshold ? s : DefaultRestoreThreshold;

    private PowerSaverState BuildStateLocked(PowerSaverHardwareSnapshot snap)
    {
        var state = BuildState(snap, _manualRestorePending, PendingRestoreThresholdLocked());
        if (_manualRestorePending)
        {
            var restriction = RestoreRestriction(snap);
            bool legacy = _schemeId is null || _appliedDcThreshold is null;
            return state with
            {
                RestoreRestriction = restriction,
                LegacyRestoreSchemeId = legacy && restriction is null ? snap.SchemeId : null,
                StatusHint = restriction ?? (legacy ? LegacyPlanHint : state.StatusHint),
            };
        }
        if (state.IsActive && !snap.SupportsWnfEnergySaver && !_enabledByShima)
            return state with { CanToggle = false, StatusHint = AutomaticSaverHint };
        return state;
    }

    private void SetManualRestorePendingState(bool pending)
    {
        bool manualChanged;
        PowerSaverState updated;
        bool stateChanged;
        bool disposed;

        lock (_gate)
        {
            disposed = _disposed;
            manualChanged = _manualRestorePending != pending;
            _manualRestorePending = pending;
            var snap = _backend.ReadSnapshot();
            updated = BuildStateLocked(snap);
            stateChanged = updated != _currentState;
            _currentState = updated;
        }

        if (!disposed)
        {
            if (manualChanged) SafeInvokeManualRestorePendingChanged(pending);
            if (stateChanged) SafeInvokeStateChanged(updated);
        }
    }

    // 调用期间只持有切换锁。宿主可能同步调度到 UI 线程，不能在 _gate 内等待。
    private bool SaveRecord(PowerSaverPersistenceState state)
    {
        try
        {
            if (PersistState?.Invoke(state) != true) return false;
        }
        catch (Exception ex)
        {
            Diag.Log($"[PowerSaver] PersistState: {ex.GetType().Name}");
            return false;
        }
        lock (_gate)
        {
            _enabledByShima = state.EnabledByShima;
            _savedDcThreshold = state.RestoreThreshold;
            _appliedDcThreshold = state.AppliedThreshold;
            _schemeId = state.SchemeId;
        }
        SafeInvokePersistenceStateChanged(state);
        return true;
    }

    private bool ClearOwnership(uint restoredThreshold)
    {
        if (!SaveRecord(new(restoredThreshold, false, null))) return false;
        if (ManualRestorePending) SetManualRestorePendingState(false);
        return true;
    }

    private bool WaitForActiveState(bool expectedActive, out PowerSaverState settledState)
    {
        var deadline = Environment.TickCount64 + VerifyTimeoutMs;
        bool manualPending;
        uint pendingRestore;
        lock (_gate)
        {
            manualPending = _manualRestorePending;
            pendingRestore = PendingRestoreThresholdLocked();
        }

        while (true)
        {
            var snap = _backend.ReadSnapshot();
            var state = BuildState(snap, manualPending, pendingRestore);
            if (state.IsActive == expectedActive)
            {
                settledState = state;
                return true;
            }

            if (Environment.TickCount64 >= deadline)
            {
                settledState = state;
                return false;
            }

            if (_delayWait is not null)
            {
                if (!_delayWait(VerifyPollStepMs))
                {
                    settledState = state;
                    return false;
                }
            }
            else
            {
                Thread.Sleep(VerifyPollStepMs);
            }
        }
    }

    private void SafeInvokeStateChanged(PowerSaverState state)
    {
        var handler = StateChanged;
        if (handler is null) return;

        foreach (Action<PowerSaverState> sub in handler.GetInvocationList())
        {
            try
            {
                sub(state);
            }
            catch (Exception ex)
            {
                Diag.Log($"[PowerSaver] StateChanged 订阅者异常: {ex.GetType().Name}");
            }
        }
    }

    private void SafeInvokePersistenceStateChanged(PowerSaverPersistenceState state)
    {
        var handler = PersistenceStateChanged;
        if (handler is null) return;

        foreach (Action<PowerSaverPersistenceState> sub in handler.GetInvocationList())
        {
            try
            {
                sub(state);
            }
            catch (Exception ex)
            {
                Diag.Log($"[PowerSaver] PersistenceStateChanged 订阅者异常: {ex.GetType().Name}");
            }
        }
    }

    private void SafeInvokeManualRestorePendingChanged(bool pending)
    {
        var handler = ManualRestorePendingChanged;
        if (handler is null) return;

        foreach (Action<bool> sub in handler.GetInvocationList())
        {
            try
            {
                sub(pending);
            }
            catch (Exception ex)
            {
                Diag.Log($"[PowerSaver] ManualRestorePendingChanged 订阅者异常: {ex.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// 解析 Windows 11 24H2+ <c>WNF_PO_ENERGY_SAVER_STATE</c> / <c>WNF_PO_ENERGY_SAVER_OVERRIDE</c> 三态整数：
    /// 0 = 强制关闭 / 禁用、1 = 开启、2 = 关闭 / 自动态。
    /// </summary>
    internal static bool TryParseWnfStateValue(int rawValue, out bool isOn)
    {
        switch (rawValue)
        {
            case (int)WnfEnergySaverOverrideMode.ForceOff:
            case (int)WnfEnergySaverOverrideMode.Auto:
                isOn = false;
                return true;
            case (int)WnfEnergySaverOverrideMode.ForceOn:
                isOn = true;
                return true;
            default:
                isOn = false;
                return false;
        }
    }

    /// <summary>
    /// 决定向 <c>WNF_PO_ENERGY_SAVER_OVERRIDE</c> 写入的主覆盖值与兜底重试值（对齐 Win11 系统快捷设置状态机）：
    /// - 关闭时：使用电池且电量 ≤ 自动开启阈值，直接发 <see cref="WnfEnergySaverOverrideMode.ForceOff"/> (0) 压制系统自动省电；
    ///   插电或高于阈值时优先发 <see cref="WnfEnergySaverOverrideMode.Auto"/> (2) 清除覆盖，若读回仍开启（阈值刚越界或不可读）再补发 ForceOff (0)。
    /// - 开启时：若使用电池且电量 ≤ 自动阈值且当前处于强关态 (0)，优先发 <see cref="WnfEnergySaverOverrideMode.Auto"/> (2) 恢复自动开启
    ///   （便于日后插电自动退出），未确认再补发 <see cref="WnfEnergySaverOverrideMode.ForceOn"/> (1)；其余场景直接发 ForceOn (1)。
    /// </summary>
    internal static (WnfEnergySaverOverrideMode Primary, WnfEnergySaverOverrideMode? Fallback) ResolveWnfOverridePlan(
        PowerSaverHardwareSnapshot snap,
        bool enable)
    {
        var atOrBelowDcThreshold = !snap.IsOnAcPower
            && snap.BatteryPercent is { } pct
            && snap.DcThresholdPercent is { } thresh
            && thresh > 0
            && pct <= thresh;

        if (!enable)
        {
            return atOrBelowDcThreshold
                ? (WnfEnergySaverOverrideMode.ForceOff, null)
                : (WnfEnergySaverOverrideMode.Auto, WnfEnergySaverOverrideMode.ForceOff);
        }

        var wasForcedOffBelowThreshold = atOrBelowDcThreshold
            && (snap.WnfOverrideValue == (int)WnfEnergySaverOverrideMode.ForceOff
                || snap.WnfStateValue == (int)WnfEnergySaverOverrideMode.ForceOff);

        return wasForcedOffBelowThreshold
            ? (WnfEnergySaverOverrideMode.Auto, WnfEnergySaverOverrideMode.ForceOn)
            : (WnfEnergySaverOverrideMode.ForceOn, null);
    }

    private static bool IsHardwareActive(PowerSaverHardwareSnapshot snap)
        => snap.SupportsWnfEnergySaver
            ? (snap.WnfEnergySaverOn || snap.LegacyBatterySaverFlag || snap.WinRtEnergySaverOn)
            : (snap.LegacyBatterySaverFlag || snap.WinRtEnergySaverOn);

    private static PowerSaverState BuildState(
        PowerSaverHardwareSnapshot snap,
        bool manualRestorePending = false,
        uint pendingRestoreThreshold = DefaultRestoreThreshold)
    {
        var isActive = IsHardwareActive(snap);
        var supportsAcToggle = snap.SupportsWnfEnergySaver;
        var canToggle = snap.SupportsWnfEnergySaver
            || (snap.HasSystemPower && snap.HasBattery && !snap.IsOnAcPower && snap.CanWriteDcThreshold);

        string hint;
        if (manualRestorePending)
        {
            hint = Loc.Island.PowerSaverManualRestoreHint(pendingRestoreThreshold);
        }
        else if (isActive)
        {
            hint = snap.IsOnAcPower
                ? Loc.Pick("Energy Saver is on (plugged in)", "节能模式已开启（已接电源）")
                : Loc.Pick("Energy Saver is on", "节能模式已开启");
        }
        else if (canToggle)
        {
            hint = snap.SupportsWnfEnergySaver
                ? Loc.Pick("Energy Saver is off · Click to turn on", "节能模式已关闭 · 点击开启")
                : Loc.Pick("Battery Saver is off · Click to turn on", "节电模式已关闭 · 点击开启");
        }
        else if (!snap.HasBattery)
        {
            hint = Loc.Pick("Energy Saver unavailable without battery on this build", "当前系统无电池时不支持节电模式");
        }
        else if (snap.IsOnAcPower)
        {
            hint = Loc.Pick("Plugged in — Battery Saver applies on battery", "已接通电源 — 节电模式仅在使用电池时生效");
        }
        else
        {
            hint = Loc.Pick("Energy Saver control restricted by system policy", "节电模式控制受系统策略限制");
        }

        return new PowerSaverState(
            IsActive: isActive,
            CanToggle: canToggle,
            IsOnAcPower: snap.IsOnAcPower,
            HasBattery: snap.HasBattery,
            SupportsAcToggle: supportsAcToggle,
            BatteryPercent: snap.BatteryPercent,
            DcThresholdPercent: snap.DcThresholdPercent,
            StatusHint: hint,
            ManualRestorePending: manualRestorePending);
    }

    // ================= 真实 Windows 11 / Win32 / WNF 后端 =================

    private sealed class Win32PowerSaverBackend : IPowerSaverBackend
    {
        // WNF_PO_ENERGY_SAVER_STATE (内核维护的 12 字节实际状态，首 DWORD: 0=强制关闭, 1=开启, 2=正常关闭)
        private const ulong WnfPoEnergySaverState = 0x41C6013DA3BC2875;

        // WNF_PO_ENERGY_SAVER_OVERRIDE (用户/系统设置写入的 4 字节切换请求: 0=强制关闭, 1=强制开启, 2=自动/清除覆盖)
        private const ulong WnfPoEnergySaverOverride = 0x41C6013DA3BC3075;

        private const uint DeviceNotifyCallback = 2;
        private const uint AccessDcPowerSettingIndex = 1;

        private static readonly Guid SubEnergySaver = new("de830923-a562-41af-a086-e3a2c6bad2da");
        private static readonly Guid EsBattThreshold = new("e69653ca-cf7f-4f05-aa73-cb833fa90ad4");
        private static readonly Guid GuidPowerSavingStatus = new("e00958c0-c213-4ace-ac77-fecced2eeea5");

        private const string PowerRegPath = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Power";
        private const string EnergySaverRegValue = "EnergySaverState";

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int WnfUserCallback(
            ulong stateName,
            uint changeStamp,
            IntPtr typeId,
            IntPtr callbackContext,
            IntPtr buffer,
            uint bufferSize);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint DeviceNotifyCallbackRoutine(
            IntPtr context,
            uint type,
            IntPtr setting);

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceNotifySubscribeParameters
        {
            public IntPtr Callback;
            public IntPtr Context;
        }

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern uint NtQueryWnfStateData(
            ref ulong stateName,
            IntPtr typeId,
            IntPtr explicitScope,
            out uint changeStamp,
            byte[] buffer,
            ref uint bufferSize);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern uint RtlPublishWnfStateData(
            ulong stateName,
            IntPtr typeId,
            byte[] buffer,
            int length,
            IntPtr explicitScope);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern uint RtlSubscribeWnfStateChangeNotification(
            out IntPtr subscription,
            ulong stateName,
            uint changeStamp,
            WnfUserCallback callback,
            IntPtr callbackContext,
            IntPtr typeId,
            uint serializationGroup,
            uint unknown);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern uint RtlUnsubscribeWnfStateChangeNotification(IntPtr subscription);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerReadDCValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            out uint dcValueIndex);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerWriteDCValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            uint dcValueIndex);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerSettingAccessCheck(uint accessFlags, ref Guid powerGuid);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerSettingRegisterNotification(
            ref Guid settingGuid,
            uint flags,
            ref DeviceNotifySubscribeParameters recipient,
            out IntPtr registrationHandle);

        [DllImport("powrprof.dll", ExactSpelling = true)]
        private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private readonly Lock _subGate = new();
        private Action? _onChanged;
        private WnfUserCallback? _wnfCallback;
        private IntPtr _wnfStateSub;
        private IntPtr _wnfOverrideSub;
        private DeviceNotifyCallbackRoutine? _powerSettingCallback;
        private IntPtr _powerSettingSub;
        private bool _powerModeSubscribed;
        private bool _winRtSubscribed;
        private int _initialCallbacksSuppressed;
        private int _asyncNotifyQueued;

        public PowerSaverHardwareSnapshot ReadSnapshot()
        {
            var hasStatus = false;
            var hasBattery = false;
            var isOnAc = false;
            int? pct = null;
            var legacyFlag = false;

            try
            {
                if (NativeMethods.GetSystemPowerStatus(out var sps))
                {
                    hasStatus = sps.ACLineStatus is 0 or 1;
                    hasBattery = (sps.BatteryFlag & 128) == 0 && sps.BatteryFlag != 255;
                    isOnAc = sps.ACLineStatus == 1;
                    if (sps.BatteryLifePercent <= 100) pct = sps.BatteryLifePercent;
                    legacyFlag = (sps.SystemStatusFlag & 1) != 0;
                }
            }
            catch
            {
            }

            var winRtOn = false;
            try
            {
                winRtOn = PowerManager.EnergySaverStatus == EnergySaverStatus.On;
            }
            catch
            {
            }

            var supportsWnf = TryReadWnfEnergySaver(out var wnfOn, out var wnfStateVal, out var wnfOverrideVal);
            if (!supportsWnf && TryReadRegistryEnergySaver(out var regOn))
            {
                // 若 WNF 查询偶发失败但 24H2 注册表键存在，也按其读取状态
                wnfOn = regOn;
            }

            Guid? schemeId = TryGetActiveScheme(out var plan) ? plan : null;
            uint? dcThresh = schemeId is { } scheme && TryReadDcThreshold(scheme, out var t) ? t : null;
            var canWriteDc = dcThresh is <= EnabledDcThreshold && CheckDcWriteAccess();

            return new PowerSaverHardwareSnapshot(
                HasSystemPower: hasStatus,
                HasBattery: hasBattery,
                IsOnAcPower: isOnAc,
                BatteryPercent: pct,
                LegacyBatterySaverFlag: legacyFlag,
                WinRtEnergySaverOn: winRtOn,
                SupportsWnfEnergySaver: supportsWnf,
                WnfEnergySaverOn: wnfOn,
                DcThresholdPercent: dcThresh,
                CanWriteDcThreshold: canWriteDc,
                SchemeId: schemeId,
                WnfStateValue: wnfStateVal,
                WnfOverrideValue: wnfOverrideVal);
        }

        public bool TrySetWnfEnergySaver(bool enable, out int errorCode)
            => TrySetWnfEnergySaverOverride(
                enable ? WnfEnergySaverOverrideMode.ForceOn : WnfEnergySaverOverrideMode.Auto,
                out errorCode);

        public bool TrySetWnfEnergySaverOverride(WnfEnergySaverOverrideMode mode, out int errorCode)
        {
            try
            {
                var payload = BitConverter.GetBytes((int)mode);
                var rc = RtlPublishWnfStateData(
                    WnfPoEnergySaverOverride,
                    IntPtr.Zero,
                    payload,
                    payload.Length,
                    IntPtr.Zero);
                errorCode = unchecked((int)rc);
                return rc == 0;
            }
            catch (Exception ex)
            {
                errorCode = ex.HResult;
                return false;
            }
        }

        private static bool TryReadDcThreshold(Guid scheme, out uint threshold)
        {
            threshold = 0;

            try
            {
                var sub = SubEnergySaver;
                var set = EsBattThreshold;
                return PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out threshold) == 0
                    && TryGetActiveScheme(out var active) && active == scheme;
            }
            catch
            {
                return false;
            }
        }

        public bool TryWriteDcThreshold(Guid scheme, uint expected, uint threshold,
            out uint errorCode, out bool attempted)
        {
            attempted = false;
            errorCode = 13; // ERROR_INVALID_DATA
            if (scheme == Guid.Empty || threshold > EnabledDcThreshold ||
                !TryReadDcThreshold(scheme, out var current) || current != expected) return false;

            try
            {
                var sub = SubEnergySaver;
                var set = EsBattThreshold;
                attempted = true;
                errorCode = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, threshold);
                if (errorCode != 0) return false;

                // 激活会切换系统计划。写入与激活之间若用户已切走，留待回到原计划再处理。
                if (!TryReadDcThreshold(scheme, out var updated) || updated != threshold)
                {
                    errorCode = 13;
                    return false;
                }
                errorCode = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
                return errorCode == 0;
            }
            catch (Exception ex)
            {
                errorCode = unchecked((uint)ex.HResult);
                return false;
            }
        }

        public void Subscribe(Action onChanged)
        {
            lock (_subGate)
            {
                if (Volatile.Read(ref _onChanged) is not null) return;
                Volatile.Write(ref _onChanged, onChanged);
                Interlocked.Exchange(ref _initialCallbacksSuppressed, 0);
                Interlocked.Exchange(ref _asyncNotifyQueued, 0);

                try
                {
                    _wnfCallback = OnWnfChanged;
                    if (RtlSubscribeWnfStateChangeNotification(
                        out var subState,
                        WnfPoEnergySaverState,
                        0,
                        _wnfCallback,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        0,
                        0) == 0)
                    {
                        _wnfStateSub = subState;
                    }

                    if (RtlSubscribeWnfStateChangeNotification(
                        out var subOverride,
                        WnfPoEnergySaverOverride,
                        0,
                        _wnfCallback,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        0,
                        0) == 0)
                    {
                        _wnfOverrideSub = subOverride;
                    }
                }
                catch (Exception ex)
                {
                    Diag.Log($"[PowerSaver] WNF 订阅跳过: {ex.Message}");
                }

                try
                {
                    _powerSettingCallback = OnPowerSettingNotify;
                    var recipient = new DeviceNotifySubscribeParameters
                    {
                        Callback = Marshal.GetFunctionPointerForDelegate(_powerSettingCallback),
                        Context = IntPtr.Zero,
                    };
                    var guid = GuidPowerSavingStatus;
                    if (PowerSettingRegisterNotification(
                        ref guid,
                        DeviceNotifyCallback,
                        ref recipient,
                        out var handle) == 0)
                    {
                        _powerSettingSub = handle;
                    }
                }
                catch (Exception ex)
                {
                    Diag.Log($"[PowerSaver] PowerSetting 订阅失败: {ex.Message}");
                }

                try
                {
                    SystemEvents.PowerModeChanged += OnPowerModeChanged;
                    _powerModeSubscribed = true;
                }
                catch
                {
                }

                try
                {
                    PowerManager.EnergySaverStatusChanged += OnWinRtEnergySaverChanged;
                    _winRtSubscribed = true;
                }
                catch
                {
                }

                // 延迟标记初始同步回调阶段已过（WNF/PowerSetting 订阅瞬间会各发一次当前态）
                Interlocked.Exchange(ref _initialCallbacksSuppressed, 1);
            }
        }

        public void Unsubscribe()
        {
            lock (_subGate)
            {
                Volatile.Write(ref _onChanged, null);

                if (_wnfStateSub != IntPtr.Zero)
                {
                    try { _ = RtlUnsubscribeWnfStateChangeNotification(_wnfStateSub); }
                    catch { }
                    _wnfStateSub = IntPtr.Zero;
                }

                if (_wnfOverrideSub != IntPtr.Zero)
                {
                    try { _ = RtlUnsubscribeWnfStateChangeNotification(_wnfOverrideSub); }
                    catch { }
                    _wnfOverrideSub = IntPtr.Zero;
                }

                GC.KeepAlive(_wnfCallback);
                _wnfCallback = null;

                if (_powerSettingSub != IntPtr.Zero)
                {
                    try { _ = PowerSettingUnregisterNotification(_powerSettingSub); }
                    catch { }
                    _powerSettingSub = IntPtr.Zero;
                }

                GC.KeepAlive(_powerSettingCallback);
                _powerSettingCallback = null;

                if (_powerModeSubscribed)
                {
                    try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; }
                    catch { }
                    _powerModeSubscribed = false;
                }

                if (_winRtSubscribed)
                {
                    try { PowerManager.EnergySaverStatusChanged -= OnWinRtEnergySaverChanged; }
                    catch { }
                    _winRtSubscribed = false;
                }
            }
        }

        public void Dispose() => Unsubscribe();

        private void ScheduleAsyncChangedNotification()
        {
            if (Volatile.Read(ref _onChanged) is null) return;
            if (Interlocked.Exchange(ref _asyncNotifyQueued, 1) != 0) return;

            ThreadPool.QueueUserWorkItem(static state =>
            {
                var self = (Win32PowerSaverBackend)state!;
                try
                {
                    Interlocked.Exchange(ref self._asyncNotifyQueued, 0);
                    Volatile.Read(ref self._onChanged)?.Invoke();
                }
                catch (Exception ex)
                {
                    Diag.Log($"[PowerSaver] 异步状态刷新回调异常: {ex.GetType().Name}");
                }
            }, this);
        }

        private int OnWnfChanged(
            ulong stateName,
            uint changeStamp,
            IntPtr typeId,
            IntPtr callbackContext,
            IntPtr buffer,
            uint bufferSize)
        {
            try
            {
                if (Volatile.Read(ref _initialCallbacksSuppressed) == 0) return 0;
                ScheduleAsyncChangedNotification();
            }
            catch
            {
            }
            return 0;
        }

        private uint OnPowerSettingNotify(IntPtr context, uint type, IntPtr setting)
        {
            try
            {
                if (Volatile.Read(ref _initialCallbacksSuppressed) == 0) return 0;
                ScheduleAsyncChangedNotification();
            }
            catch
            {
            }
            return 0;
        }

        private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
        {
            try
            {
                if (e.Mode is PowerModes.StatusChange or PowerModes.Resume)
                {
                    Volatile.Read(ref _onChanged)?.Invoke();
                }
            }
            catch (Exception ex)
            {
                Diag.Log($"[PowerSaver] PowerModeChanged 回调异常: {ex.GetType().Name}");
            }
        }

        private void OnWinRtEnergySaverChanged(object? sender, object e)
        {
            try
            {
                Volatile.Read(ref _onChanged)?.Invoke();
            }
            catch (Exception ex)
            {
                Diag.Log($"[PowerSaver] WinRT EnergySaverStatusChanged 回调异常: {ex.GetType().Name}");
            }
        }

        private static bool TryReadWnfEnergySaver(out bool isOn, out int? stateValue, out int? overrideValue)
        {
            isOn = false;
            stateValue = null;
            overrideValue = null;
            try
            {
                var hasOverride = TryQueryWnfInt32(WnfPoEnergySaverOverride, out var rawOverride)
                    && TryParseWnfStateValue(rawOverride, out _);
                if (hasOverride) overrideValue = rawOverride;

                if (TryQueryWnfInt32(WnfPoEnergySaverState, out var rawState)
                    && TryParseWnfStateValue(rawState, out var stateOn))
                {
                    stateValue = rawState;
                    isOn = stateOn;
                    return true;
                }

                if (hasOverride)
                {
                    isOn = rawOverride == (int)WnfEnergySaverOverrideMode.ForceOn;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool TryQueryWnfInt32(ulong stateName, out int value)
        {
            value = 0;
            var name = stateName;
            var buf = new byte[32];
            var len = (uint)buf.Length;
            var rc = NtQueryWnfStateData(ref name, IntPtr.Zero, IntPtr.Zero, out _, buf, ref len);
            if (rc != 0 || len < 4) return false;

            value = BitConverter.ToInt32(buf, 0);
            return true;
        }

        private static bool TryReadRegistryEnergySaver(out bool isOn)
        {
            isOn = false;
            try
            {
                var raw = Registry.GetValue(PowerRegPath, EnergySaverRegValue, null);
                if (raw is int i && TryParseWnfStateValue(i, out isOn))
                {
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool TryGetActiveScheme(out Guid schemeGuid)
        {
            schemeGuid = Guid.Empty;
            var ptr = IntPtr.Zero;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out ptr) != 0 || ptr == IntPtr.Zero)
                    return false;

                schemeGuid = Marshal.PtrToStructure<Guid>(ptr);
                return schemeGuid != Guid.Empty;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (ptr != IntPtr.Zero) LocalFree(ptr);
            }
        }

        private static bool CheckDcWriteAccess()
        {
            try
            {
                var set = EsBattThreshold;
                return PowerSettingAccessCheck(AccessDcPowerSettingIndex, ref set) == 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
