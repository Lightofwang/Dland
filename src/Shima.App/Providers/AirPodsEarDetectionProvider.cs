using System;
using System.Threading;
using System.Threading.Tasks;
using Shima.Contracts;
using Shima.Core;

namespace Shima.Providers;

internal enum EarDetectionAction
{
    None = 0,
    Pause = 1,
    Resume = 2,
}

internal sealed record EarMediaTarget(
    bool IsPlaying,
    Func<bool> IsCurrent,
    Func<CancellationToken, Task<bool>> PauseAsync,
    Func<CancellationToken, Task<bool>> PlayAsync);

/// <summary>
/// AirPods / Beats 入耳检测自动暂停与自动恢复 Provider。
///
/// 基于 Apple Continuity 0x07 BLE 广播的字节 5 入耳位（经 AirPodsService 2 帧防抖后），
/// 仅在本机 Windows 经典蓝牙确实连接着该耳机时生效，防止耳机连在手机上摘下误停电脑音频：
/// 1. 佩戴数下降（双耳 2→1 / 2→0 或单耳 1→0）且媒体正在播放 → 显式暂停并挂单自动恢复；
/// 2. 60 秒内重新戴回任意一只（0→1 / 1→2 / 0→2，贴近 iOS 原生手感），且期间未被用户手动恢复 → 显式恢复播放；
/// 3. 动作生效后在灵动岛右侧 Split 小圆给出 2~2.5 秒轻量反馈，不抢占主位歌词/封面。
/// </summary>
public sealed class AirPodsEarDetectionProvider : IIslandProvider, IDisposable
{
    public static readonly TimeSpan AutoResumeWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ManualResumeGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PauseToastDwell = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan ResumeToastDwell = TimeSpan.FromSeconds(2.0);

    private readonly AirPodsService _airPods;
    private readonly Func<EarMediaTarget?> _captureTarget;
    private readonly AudioDeviceService? _audioDevice;
    private readonly Func<DateTime> _clock;
    private readonly TimeSpan _commandTimeout;
    private readonly Lock _gate = new();

    private bool _enabled = true;
    private bool _started;
    private bool _disposed;
    private int? _lastWornCount;
    private long _sourceGeneration;
    private string? _outputId;

    // 摘下时记录意图。只有同一次暂停成功，才能消费戴回意图。
    private DateTime? _removedAtUtc;
    private EarMediaTarget? _target;
    private bool _pausing;
    private bool _reworn;
    private CancellationTokenSource? _command;
    private Task _pendingAction = Task.CompletedTask;

    public string Id => "airpods-ear";

    public event Action<IslandActivity?>? ActivityChanged;

    public AirPodsEarDetectionProvider(AirPodsService airPods, MediaSessionProvider media)
        : this(airPods, () => media, audioDevice: null)
    {
    }

    internal AirPodsEarDetectionProvider(
        AirPodsService airPods,
        Func<MediaSessionProvider?> mediaProvider,
        AudioDeviceService? audioDevice)
        : this(airPods, () => mediaProvider()?.CaptureEarTarget(mediaProvider), audioDevice, null, null)
    {
    }

    internal AirPodsEarDetectionProvider(
        AirPodsService airPods,
        Func<bool> isPlaying,
        Func<Task<bool>> pauseAsync,
        Func<Task<bool>> playAsync,
        Func<DateTime>? clock = null,
        Func<object?>? mediaIdentity = null,
        AudioDeviceService? audioDevice = null,
        TimeSpan? commandTimeout = null)
        : this(airPods, () =>
        {
            var captured = mediaIdentity?.Invoke();
            return new EarMediaTarget(isPlaying(), () => Equals(captured, mediaIdentity?.Invoke()),
                _ => pauseAsync(), _ => playAsync());
        }, audioDevice, clock, commandTimeout)
    {
    }

    private AirPodsEarDetectionProvider(AirPodsService airPods, Func<EarMediaTarget?> captureTarget,
        AudioDeviceService? audioDevice, Func<DateTime>? clock, TimeSpan? commandTimeout)
    {
        _airPods = airPods;
        _captureTarget = captureTarget;
        _audioDevice = audioDevice;
        _clock = clock ?? (() => DateTime.UtcNow);
        _commandTimeout = commandTimeout ?? TimeSpan.FromSeconds(3);
    }

    public bool Enabled
    {
        get { lock (_gate) return _enabled; }
        set
        {
            bool clearActivity = false;
            lock (_gate)
            {
                if (_enabled == value) return;
                _enabled = value;
                ResetStateLocked();
                if (value)
                {
                    SeedFromCurrentStatusLocked();
                }
                else
                {
                    clearActivity = _started;
                }
            }

            if (clearActivity)
            {
                ActivityChanged?.Invoke(null);
            }
        }
    }

    public Task StartAsync()
    {
        lock (_gate)
        {
            if (_disposed || _started) return Task.CompletedTask;
            _started = true;
            ResetStateLocked();
            _airPods.StatusChanged += OnAirPodsStatusChanged;
            _airPods.Disconnected += OnAirPodsDisconnected;
            if (_audioDevice is not null)
            {
                _audioDevice.OutputChanged += OnOutputChanged;
                _outputId = _audioDevice.CurrentOutput.CurrentId;
            }
            SeedFromCurrentStatusLocked();
        }
        return Task.CompletedTask;
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_started) return;
            _started = false;
            _airPods.StatusChanged -= OnAirPodsStatusChanged;
            _airPods.Disconnected -= OnAirPodsDisconnected;
            if (_audioDevice is not null) _audioDevice.OutputChanged -= OnOutputChanged;
            ResetStateLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
    }

    internal Task WaitPendingActionsAsync()
    {
        lock (_gate) return _pendingAction;
    }

    internal EarDetectionAction ProcessStatus(AirPodsStatus status, bool mediaIsPlaying, DateTime nowUtc)
    {
        lock (_gate) return ProcessStatusLocked(status, mediaIsPlaying, nowUtc);
    }

    private void OnAirPodsStatusChanged(AirPodsStatus status)
    {
        lock (_gate)
        {
            if (_disposed || !_started || !_enabled) return;
            // 事件在服务锁外派发，丢掉落后于更新快照的回调。
            if (_airPods.CurrentStatus is { } current && current != status) return;
            EarMediaTarget? captured;
            try { captured = _captureTarget(); }
            catch { captured = null; }

            if (captured is null || (_target is not null && !_target.IsCurrent()))
                CancelAttemptLocked();

            var action = ProcessStatusLocked(status, captured?.IsPlaying == true, _clock());
            if (action == EarDetectionAction.Pause)
            {
                _target = captured;
                _pausing = true;
            }
            if (action != EarDetectionAction.None && _target is { } target)
            {
                _pendingAction = ExecuteAsync(target, action);
            }
        }
    }

    private void OnAudioOutputChangedLocked(string? outputId)
    {
        if (string.Equals(_outputId, outputId, StringComparison.OrdinalIgnoreCase)) return;
        _outputId = outputId;
        CancelAttemptLocked();
    }

    private void OnOutputChanged(AudioOutputState output)
    {
        lock (_gate) OnAudioOutputChangedLocked(output.CurrentId);
    }

    private void OnAirPodsDisconnected()
    {
        lock (_gate) ResetStateLocked();
    }

    private EarDetectionAction ProcessStatusLocked(AirPodsStatus status, bool mediaIsPlaying, DateTime nowUtc)
    {
        if (!_enabled || !status.IsConnected || !status.IsOsBluetoothConnected ||
            status.HasNearbyBleConflict || !status.HasEarDetection)
        {
            ResetStateLocked();
            return EarDetectionAction.None;
        }

        int wornCount = status.InEarCount;
        if (_lastWornCount is null || status.EarSourceGeneration != _sourceGeneration)
        {
            CancelAttemptLocked();
            _sourceGeneration = status.EarSourceGeneration;
            _lastWornCount = wornCount;
            return EarDetectionAction.None;
        }

        if (_removedAtUtc is { } removed &&
            (nowUtc < removed || nowUtc - removed > AutoResumeWindow ||
             (!_pausing && mediaIsPlaying && nowUtc - removed > ManualResumeGrace)))
            CancelAttemptLocked();

        int prev = _lastWornCount.Value;
        _lastWornCount = wornCount;
        if (wornCount < prev)
        {
            _reworn = false;
            if (!mediaIsPlaying || _pausing) return EarDetectionAction.None;
            CancelAttemptLocked();
            _removedAtUtc = nowUtc;
            return EarDetectionAction.Pause;
        }

        if (wornCount > prev && _removedAtUtc.HasValue)
        {
            if (_pausing)
            {
                _reworn = true;
                return EarDetectionAction.None;
            }
            var removedAt = _removedAtUtc.Value;
            _removedAtUtc = null;
            if (!mediaIsPlaying || nowUtc - removedAt <= ManualResumeGrace) return EarDetectionAction.Resume;
            CancelAttemptLocked();
        }

        return EarDetectionAction.None;
    }

    private async Task ExecuteAsync(EarMediaTarget target, EarDetectionAction action)
    {
        while (true)
        {
            CancellationTokenSource command;
            lock (_gate)
            {
                if (!IsActiveLocked(target)) return;
                _command = command = new CancellationTokenSource(_commandTimeout);
            }

            bool succeeded = false;
            try
            {
                var token = command.Token;
                // WinRT 调用本身及返回的异步操作均可能卡住，超时后脱离本次任务。
                var operation = Task.Run(async () =>
                {
                    lock (_gate)
                    {
                        if (token.IsCancellationRequested || !IsActiveLocked(target)) return false;
                    }
                    return action == EarDetectionAction.Pause
                        ? await target.PauseAsync(token).ConfigureAwait(false)
                        : await target.PlayAsync(token).ConfigureAwait(false);
                }, token);
                succeeded = await operation.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Diag.Log($"[AirPodsEar] 执行媒体控制失败 ({action}): {ex.Message}");
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_command, command)) _command = null;
                    if (command.IsCancellationRequested) succeeded = false;
                    command.Dispose();
                }
            }

            lock (_gate)
            {
                if (!ReferenceEquals(_target, target)) return;
                if (!succeeded || (action == EarDetectionAction.Pause && !IsActiveLocked(target)))
                {
                    CancelAttemptLocked();
                    return;
                }
                if (action == EarDetectionAction.Pause)
                {
                    _pausing = false;
                    if (_reworn)
                    {
                        _removedAtUtc = null;
                        action = EarDetectionAction.Resume;
                        continue;
                    }
                }
                else
                {
                    _target = null;
                }
            }
            EmitFeedback(action == EarDetectionAction.Pause);
            return;
        }
    }

    private bool IsActiveLocked(EarMediaTarget target) =>
        !_disposed && _started && _enabled && ReferenceEquals(_target, target)
        && target.IsCurrent()
        && (_audioDevice is null || string.Equals(_outputId, _audioDevice.CurrentOutput.CurrentId, StringComparison.OrdinalIgnoreCase))
        && (_removedAtUtc is not { } removed || _clock() - removed <= AutoResumeWindow);

    private void EmitFeedback(bool paused)
    {
        var activity = paused
            ? new IslandActivity
            {
                Id = "airpods-ear:paused",
                ProviderId = Id,
                Priority = ActivityPriority.High,
                Glyph = "\uE7F6",
                Title = Loc.Island.AirPodsRemovedTitle,
                Subtitle = Loc.Island.AirPodsPausedSub,
                AutoDismissAfter = PauseToastDwell,
                WantsMainSlot = false,
            }
            : new IslandActivity
            {
                Id = "airpods-ear:resumed",
                ProviderId = Id,
                Priority = ActivityPriority.High,
                Glyph = "\uE768",
                Title = Loc.Island.AirPodsWornTitle,
                Subtitle = Loc.Island.AirPodsResumedSub,
                AutoDismissAfter = ResumeToastDwell,
                WantsMainSlot = false,
            };

        ActivityChanged?.Invoke(activity);
    }

    private void SeedFromCurrentStatusLocked()
    {
        if (_airPods.CurrentStatus is { IsConnected: true, HasEarDetection: true,
            IsOsBluetoothConnected: true, HasNearbyBleConflict: false } current)
        {
            _sourceGeneration = current.EarSourceGeneration;
            _lastWornCount = current.InEarCount;
        }
    }

    private void CancelAttemptLocked()
    {
        if (_command is { } command) _ = command.CancelAsync();
        _command = null;
        _removedAtUtc = null;
        _target = null;
        _pausing = false;
        _reworn = false;
        _pendingAction = Task.CompletedTask;
    }

    private void ResetStateLocked()
    {
        _lastWornCount = null;
        CancelAttemptLocked();
    }
}
