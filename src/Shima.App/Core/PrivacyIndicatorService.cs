using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Shima.Core;

/// <summary>
/// 系统隐私传感器（摄像头、麦克风、定位）实时活跃状态快照。
/// 仅聚合布尔状态，不记录任何应用名称、包族名或可执行文件路径。
/// </summary>
public readonly record struct PrivacyStatus(bool CameraActive, bool MicrophoneActive, bool LocationActive)
{
    public bool AnyActive => CameraActive || MicrophoneActive || LocationActive;

    public int ActiveCount => (CameraActive ? 1 : 0) + (MicrophoneActive ? 1 : 0) + (LocationActive ? 1 : 0);
}

/// <summary>
/// 单条 Windows CapabilityAccessManager ConsentStore 使用记录（纯数值时间戳，不含任何应用标识）。
/// </summary>
internal readonly record struct PrivacyUsageEntry(long LastUsedTimeStart, long LastUsedTimeStop);

/// <summary>
/// 能力评估结果：除当前是否活跃外，若仅因定位近期保持窗口处于活跃态，附带剩余保持时长用于精确单次复检。
/// </summary>
internal readonly record struct CapabilityEvaluationResult(bool IsActive, TimeSpan? HoldRemaining);

/// <summary>
/// 零依赖 Windows 11 隐私指示器后台服务（摄像头绿点 / 麦克风橙点 / 定位蓝点）。
/// 监听 SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore 的变化
/// （RegNotifyChangeKeyValue 事件驱动，空闲 0% CPU）：webcam / microphone 同时覆盖 HKCU 与 HKLM，
/// location 仅监听当前用户 HKCU 且过滤极短已结束瞬时探针，避免底层系统服务误亮蓝点；
/// 麦克风同时与 AudioDeviceService 的实时 CoreAudio 采集状态取并集。
/// </summary>
public sealed class PrivacyIndicatorService : IDisposable
{
    internal enum CapabilityKind
    {
        Webcam = 0,
        Microphone = 1,
        Location = 2,
    }

    internal const int DefaultFallbackPollIntervalMs = 1000;

    // 所有注册表监听槽位均已挂载时，仅依赖 RegNotifyChangeKeyValue 事件驱动，保留慢速安全轮询兜底
    internal const int ArmedSafetyPollIntervalMs = 10000;

    internal static readonly TimeSpan BootClockSkewTolerance = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LocationRecentHold = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LocationMinCompletedDurationForHold = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan MediaSensorRecentHold = TimeSpan.FromMilliseconds(1500);

    private const string ConsentStoreBasePath =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";

    private const string NonPackagedSubKeyName = "NonPackaged";
    private const string LastUsedTimeStartValueName = "LastUsedTimeStart";
    private const string LastUsedTimeStopValueName = "LastUsedTimeStop";

    private static readonly string[] CapabilityNames = ["webcam", "microphone", "location"];

    private static readonly string[] CapabilitySubKeyPaths =
    [
        $@"{ConsentStoreBasePath}\webcam",
        $@"{ConsentStoreBasePath}\microphone",
        $@"{ConsentStoreBasePath}\location",
    ];

    private static readonly long MaxValidFileTimeUtc = DateTime.MaxValue.ToFileTimeUtc();

    private readonly AudioDeviceService? _audioDevice;
    private readonly Func<CapabilityKind, IReadOnlyList<PrivacyUsageEntry>>? _customCapabilityReader;
    private readonly Func<bool>? _customAudioMicReader;
    private readonly Func<long> _nowFileTimeUtcProvider;
    private readonly Func<long> _tickCount64Provider;
    private readonly TimeSpan _locationRecentHold;
    private readonly TimeSpan _locationMinCompletedDurationForHold;
    private readonly TimeSpan _mediaSensorRecentHold;
    private readonly int _fallbackPollIntervalMs;
    private readonly bool _enableRegistryWatch;

    private readonly object _lifecycleLock = new();
    private readonly object _evalLock = new();
    private readonly object _stateLock = new();

    private PrivacyStatus _currentStatus;
    private bool _regCameraActive;
    private bool _regMicActive;
    private bool _regLocationActive;
    private bool _audioMicActive;

    private MonitorSession? _session;
    private bool _running;
    private bool _disposed;
    private long _generation;

    public PrivacyIndicatorService(AudioDeviceService? audioDevice = null)
    {
        _audioDevice = audioDevice;
        _nowFileTimeUtcProvider = static () => DateTime.UtcNow.ToFileTimeUtc();
        _tickCount64Provider = static () => Environment.TickCount64;
        _locationRecentHold = LocationRecentHold;
        _locationMinCompletedDurationForHold = LocationMinCompletedDurationForHold;
        _mediaSensorRecentHold = MediaSensorRecentHold;
        _fallbackPollIntervalMs = DefaultFallbackPollIntervalMs;
        _enableRegistryWatch = true;
    }

    internal PrivacyIndicatorService(
        Func<CapabilityKind, IReadOnlyList<PrivacyUsageEntry>> capabilityReader,
        Func<bool>? audioMicReader = null,
        Func<long>? nowFileTimeUtcProvider = null,
        Func<long>? tickCount64Provider = null,
        TimeSpan? locationRecentHold = null,
        TimeSpan? mediaSensorRecentHold = null,
        int fallbackPollIntervalMs = DefaultFallbackPollIntervalMs,
        bool enableRegistryWatch = false,
        TimeSpan? locationMinCompletedDurationForHold = null)
    {
        _customCapabilityReader = capabilityReader ?? throw new ArgumentNullException(nameof(capabilityReader));
        _customAudioMicReader = audioMicReader;
        _nowFileTimeUtcProvider = nowFileTimeUtcProvider ?? (static () => DateTime.UtcNow.ToFileTimeUtc());
        _tickCount64Provider = tickCount64Provider ?? (static () => Environment.TickCount64);
        _locationRecentHold = locationRecentHold ?? LocationRecentHold;
        _locationMinCompletedDurationForHold = locationMinCompletedDurationForHold ?? LocationMinCompletedDurationForHold;
        _mediaSensorRecentHold = mediaSensorRecentHold ?? MediaSensorRecentHold;
        _fallbackPollIntervalMs = Math.Max(50, fallbackPollIntervalMs);
        _enableRegistryWatch = enableRegistryWatch;
    }

    public PrivacyStatus CurrentStatus
    {
        get
        {
            lock (_stateLock) return _currentStatus;
        }
    }

    public event Action<PrivacyStatus>? StatusChanged;

    public void Start()
    {
        MonitorSession session;
        long generation;

        lock (_lifecycleLock)
        {
            if (_disposed || _running) return;

            _running = true;
            generation = ++_generation;
            session = new MonitorSession();
            _session = session;

            if (_audioDevice is not null)
            {
                _audioDevice.MicrophoneInUseChanged += OnMicrophoneInUseChanged;
            }
        }

        // 启动时先同步完成首轮快照，确保调用方读取 CurrentStatus 立即可用
        _ = EvaluateOnce(generation, slots: null);

        bool shouldStartThread;
        lock (_lifecycleLock)
        {
            shouldStartThread = !_disposed && _running && _generation == generation && ReferenceEquals(_session, session);
            if (shouldStartThread)
            {
                var thread = new Thread(() => MonitorLoop(session, generation))
                {
                    IsBackground = true,
                    Name = "Shima-PrivacyMonitor",
                };
                session.Thread = thread;
                thread.Start();
            }
        }

        if (!shouldStartThread)
        {
            session.DisposeEvents();
        }
    }

    public void Stop()
    {
        MonitorSession? session;

        lock (_lifecycleLock)
        {
            if (!_running && _session is null)
                return;

            _running = false;
            _generation++;

            if (_audioDevice is not null)
            {
                _audioDevice.MicrophoneInUseChanged -= OnMicrophoneInUseChanged;
            }

            session = _session;
            _session = null;
        }

        if (session is not null)
        {
            session.SignalStop();

            var thread = session.Thread;
            if (thread is not null && thread != Thread.CurrentThread)
            {
                try
                {
                    thread.Join(1500);
                }
                catch
                {
                    // 停止路径不向外抛异常
                }
            }
            else if (thread is null)
            {
                session.DisposeEvents();
            }
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Stop();
    }

    /// <summary>
    /// 解析调试/截图演示覆盖参数（如 "mic"、"cam"、"loc"、"all"、"cam+mic"、"cam,mic,loc"）。
    /// 大小写不敏感；空值或包含任意未知字段均返回 null。
    /// </summary>
    public static PrivacyStatus? ParseDemoOverride(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        bool cam = false;
        bool mic = false;
        bool loc = false;

        var segments = value.Split(['+', ','], StringSplitOptions.None);
        if (segments.Length == 0)
            return null;

        for (int i = 0; i < segments.Length; i++)
        {
            var token = segments[i].Trim();
            if (token.Length == 0)
                return null;

            if (token.Equals("cam", StringComparison.OrdinalIgnoreCase)
                || token.Equals("camera", StringComparison.OrdinalIgnoreCase))
            {
                cam = true;
            }
            else if (token.Equals("mic", StringComparison.OrdinalIgnoreCase)
                || token.Equals("microphone", StringComparison.OrdinalIgnoreCase))
            {
                mic = true;
            }
            else if (token.Equals("loc", StringComparison.OrdinalIgnoreCase)
                || token.Equals("location", StringComparison.OrdinalIgnoreCase))
            {
                loc = true;
            }
            else if (token.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                cam = true;
                mic = true;
                loc = true;
            }
            else
            {
                return null;
            }
        }

        return new PrivacyStatus(cam, mic, loc);
    }

    /// <summary>
    /// 基于当前 UTC FILETIME 与系统已运行毫秒数计算本次开机基准下界，并预留 5 秒时钟偏移容差（bootFt - 5s）。
    /// 用于滤除上次关机或进程崩溃遗留的 LastUsedTimeStop == 0 僵尸条目。
    /// </summary>
    internal static long ComputeBootFileTimeUtc(long nowFileTimeUtc, long tickCount64Ms)
    {
        if (nowFileTimeUtc <= 0)
            return 0;

        long clampedTicksMs = tickCount64Ms > 0 ? tickCount64Ms : 0;
        if (clampedTicksMs > long.MaxValue / TimeSpan.TicksPerMillisecond)
            return 0;

        long uptimeTicks = clampedTicksMs * TimeSpan.TicksPerMillisecond;
        if (uptimeTicks >= nowFileTimeUtc)
            return 0;

        long bootFt = nowFileTimeUtc - uptimeTicks;
        if (bootFt <= BootClockSkewTolerance.Ticks)
            return 0;

        return bootFt - BootClockSkewTolerance.Ticks;
    }

    internal static bool ShouldReadLocalMachine(CapabilityKind kind)
        => kind != CapabilityKind.Location;

    internal static (CapabilityKind Kind, string HiveName)[] GetMonitoredRegistryScopes()
    {
        var scopes = new List<(CapabilityKind, string)>(6);
        for (int i = 0; i < CapabilitySubKeyPaths.Length; i++)
        {
            var kind = (CapabilityKind)i;
            scopes.Add((kind, "HKCU"));
            if (ShouldReadLocalMachine(kind))
                scopes.Add((kind, "HKLM"));
        }

        return scopes.ToArray();
    }

    /// <summary>
    /// 纯函数评估某一项隐私能力的使用条目列表是否处于活跃状态。
    /// </summary>
    internal static bool EvaluateCapabilityEntries(
        IEnumerable<PrivacyUsageEntry> entries,
        long bootFileTimeUtc,
        long nowFileTimeUtc,
        TimeSpan recentHold,
        TimeSpan minCompletedDurationForHold = default)
        => EvaluateCapabilityEntriesDetailed(
            entries, bootFileTimeUtc, nowFileTimeUtc, recentHold, minCompletedDurationForHold).IsActive;

    /// <summary>
    /// 纯函数评估某一项隐私能力是否活跃，并在仅靠 recentHold 窗口维持活跃时返回最大剩余保持时长。
    /// </summary>
    internal static CapabilityEvaluationResult EvaluateCapabilityEntriesDetailed(
        IEnumerable<PrivacyUsageEntry>? entries,
        long bootFileTimeUtc,
        long nowFileTimeUtc,
        TimeSpan recentHold,
        TimeSpan minCompletedDurationForHold = default)
    {
        if (entries is null || nowFileTimeUtc <= 0 || nowFileTimeUtc > MaxValidFileTimeUtc)
            return default;

        long bootFloor = bootFileTimeUtc > 0 ? bootFileTimeUtc : 0;
        long holdTicks = recentHold > TimeSpan.Zero ? recentHold.Ticks : 0;
        long minHoldDurationTicks = minCompletedDurationForHold > TimeSpan.Zero ? minCompletedDurationForHold.Ticks : 0;
        long maxAllowedStart = nowFileTimeUtc <= MaxValidFileTimeUtc - BootClockSkewTolerance.Ticks
            ? nowFileTimeUtc + BootClockSkewTolerance.Ticks
            : MaxValidFileTimeUtc;

        bool hasRecentHold = false;
        long maxHoldRemainingTicks = 0;

        foreach (var entry in entries)
        {
            long start = entry.LastUsedTimeStart;
            long stop = entry.LastUsedTimeStop;

            // 拦截无效/损坏的负时间戳或越界值
            if (start < 0 || stop < 0 || start > MaxValidFileTimeUtc || stop > MaxValidFileTimeUtc)
                continue;

            // 分支 1：本次开机后启动且尚未写入停止时间，或新一轮启动时间戳已反超上一轮停止时间（持续占用中）
            if (start > 0 && start >= bootFloor && start <= maxAllowedStart && (stop == 0 || start > stop))
                return new CapabilityEvaluationResult(IsActive: true, HoldRemaining: null);

            // 分支 2：近期刚停止且落在 recentHold 保持窗口内（定位短查询 5 秒可见；已结束瞬时探针按耗时门槛滤除）
            if (holdTicks > 0 && stop > 0 && stop >= bootFloor && nowFileTimeUtc >= stop)
            {
                if (minHoldDurationTicks > 0 && (start <= 0 || stop < start || (stop - start) < minHoldDurationTicks))
                    continue;

                long elapsedTicks = nowFileTimeUtc - stop;
                if (elapsedTicks <= holdTicks)
                {
                    hasRecentHold = true;
                    long remainingTicks = holdTicks - elapsedTicks;
                    if (remainingTicks > maxHoldRemainingTicks)
                        maxHoldRemainingTicks = remainingTicks;
                }
            }
        }

        return hasRecentHold
            ? new CapabilityEvaluationResult(IsActive: true, HoldRemaining: TimeSpan.FromTicks(maxHoldRemainingTicks))
            : default;
    }

    internal static PrivacyStatus CombineStatus(bool cameraReg, bool micReg, bool audioMicInUse, bool locationReg)
        => new(
            CameraActive: cameraReg,
            MicrophoneActive: audioMicInUse || micReg,
            LocationActive: locationReg);

    internal static int ComputeWaitTimeoutMs(TimeSpan? holdRemaining, int fallbackPollIntervalMs)
    {
        int fallback = Math.Max(50, fallbackPollIntervalMs);
        if (holdRemaining is null)
            return fallback;

        // 附加 25ms 余量覆盖 Windows 15.6ms 计时器分辨率，避免唤醒瞬间尚未越过过期边界
        double remainingMs = Math.Max(0, holdRemaining.Value.TotalMilliseconds);
        long targetMs = (long)Math.Ceiling(remainingMs) + 25L;
        if (targetMs >= fallback)
            return fallback;

        return (int)Math.Clamp(targetMs, 25L, fallback);
    }

    internal void NotifyAudioMicChangedForTest(bool inUse)
        => OnMicrophoneInUseChanged(inUse);

    internal void RefreshNowForTest()
    {
        long generation;
        lock (_lifecycleLock)
        {
            if (_disposed || !_running) return;
            generation = _generation;
        }

        _ = EvaluateOnce(generation, slots: null);
    }

    private void OnMicrophoneInUseChanged(bool inUse)
    {
        MonitorSession? session;
        PrivacyStatus? changedTo = null;

        lock (_lifecycleLock)
        {
            if (_disposed || !_running) return;
            session = _session;
        }

        lock (_stateLock)
        {
            _audioMicActive = inUse;
            var next = CombineStatus(_regCameraActive, _regMicActive, _audioMicActive, _regLocationActive);
            if (next != _currentStatus)
            {
                _currentStatus = next;
                changedTo = next;
            }
        }

        if (changedTo.HasValue)
        {
            SafeInvokeStatusChanged(changedTo.Value);
        }

        // 同时唤醒后台监听线程复核注册表状态（例如 CoreAudio 释放麦克风瞬间与 ConsentStore 对齐）
        session?.SignalWake();
    }

    private void MonitorLoop(MonitorSession session, long generation)
    {
        RegistryWatchSlot[]? slots = null;

        try
        {
            if (!IsActiveGeneration(generation) || session.StopEvent.WaitOne(0))
                return;

            WaitHandle[] waitHandles;
            if (_enableRegistryWatch)
            {
                var scopes = GetMonitoredRegistryScopes();
                slots = new RegistryWatchSlot[scopes.Length];
                waitHandles = new WaitHandle[2 + scopes.Length];
                waitHandles[0] = session.StopEvent;
                waitHandles[1] = session.WakeEvent;

                for (int i = 0; i < scopes.Length; i++)
                {
                    var (kind, hiveName) = scopes[i];
                    var rootHive = hiveName == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
                    slots[i] = new RegistryWatchSlot(kind, rootHive, hiveName, CapabilitySubKeyPaths[(int)kind]);
                    waitHandles[2 + i] = slots[i].Event;
                }
            }
            else
            {
                waitHandles =
                [
                    session.StopEvent,
                    session.WakeEvent,
                ];
            }

            while (IsActiveGeneration(generation))
            {
                // 必须在读取前先挂载 RegNotifyChangeKeyValue，避免读取期间漏掉并发写入事件
                if (slots is not null)
                {
                    ArmAllWatchSlots(slots);
                }

                var holdRemaining = EvaluateOnce(generation, slots);
                if (!IsActiveGeneration(generation))
                    break;

                int pollIntervalMs = slots is null ? _fallbackPollIntervalMs : GetPollIntervalMs(slots);
                int waitTimeoutMs = ComputeWaitTimeoutMs(holdRemaining, pollIntervalMs);
                int signaled = WaitHandle.WaitAny(waitHandles, waitTimeoutMs);

                if (signaled == 0) // StopEvent
                    break;

                if (slots is not null && signaled >= 2 && signaled < 2 + slots.Length)
                {
                    slots[signaled - 2].OnSignaled();

                    // 若多个传感器键同时触发，顺手回收其余已置位事件，合并为一次平滑状态刷新
                    for (int i = 0; i < slots.Length; i++)
                    {
                        if (i == signaled - 2) continue;
                        if (slots[i].Event.WaitOne(0))
                        {
                            slots[i].OnSignaled();
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"[Privacy] 监听循环异常: {ex.GetType().Name} (0x{ex.HResult:X8})");
        }
        finally
        {
            // 释放顺序严格保证：先关闭所有 RegistryKey 取消内核异步通知，再销毁对应 Event 句柄
            if (slots is not null)
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    slots[i].CloseKey();
                }

                for (int i = 0; i < slots.Length; i++)
                {
                    slots[i].DisposeEvent();
                }
            }

            session.DisposeEvents();
        }
    }

    private TimeSpan? EvaluateOnce(long generation, RegistryWatchSlot[]? slots)
    {
        if (!IsActiveGeneration(generation))
            return null;

        PrivacyStatus? changedTo = null;
        TimeSpan? holdRemaining;

        lock (_evalLock)
        {
            if (!IsActiveGeneration(generation))
                return null;

            long nowFt = _nowFileTimeUtcProvider();
            long bootFloor = ComputeBootFileTimeUtc(nowFt, _tickCount64Provider());

            var camEntries = ReadEntries(CapabilityKind.Webcam, slots);
            var micEntries = ReadEntries(CapabilityKind.Microphone, slots);
            var locEntries = ReadEntries(CapabilityKind.Location, slots);

            var camEval = EvaluateCapabilityEntriesDetailed(camEntries, bootFloor, nowFt, _mediaSensorRecentHold);
            var micEval = EvaluateCapabilityEntriesDetailed(micEntries, bootFloor, nowFt, _mediaSensorRecentHold);
            var locEval = EvaluateCapabilityEntriesDetailed(
                locEntries, bootFloor, nowFt, _locationRecentHold, _locationMinCompletedDurationForHold);
            holdRemaining = MinNonNull(camEval.HoldRemaining, micEval.HoldRemaining, locEval.HoldRemaining);

            if (!IsActiveGeneration(generation))
                return null;

            lock (_stateLock)
            {
                _regCameraActive = camEval.IsActive;
                _regMicActive = micEval.IsActive;
                _regLocationActive = locEval.IsActive;

                if (_customAudioMicReader is not null)
                {
                    _audioMicActive = _customAudioMicReader();
                }
                else if (_audioDevice is not null)
                {
                    _audioMicActive = _audioDevice.IsMicrophoneInUse;
                }

                var next = CombineStatus(_regCameraActive, _regMicActive, _audioMicActive, _regLocationActive);
                if (next != _currentStatus)
                {
                    _currentStatus = next;
                    changedTo = next;
                }
            }
        }

        if (changedTo.HasValue && IsActiveGeneration(generation))
        {
            SafeInvokeStatusChanged(changedTo.Value);
        }

        return holdRemaining;
    }

    private static TimeSpan? MinNonNull(TimeSpan? a, TimeSpan? b, TimeSpan? c)
    {
        TimeSpan? best = a;
        if (b is { } bv && (best is null || bv < best.Value)) best = bv;
        if (c is { } cv && (best is null || cv < best.Value)) best = cv;
        return best;
    }

    private IReadOnlyList<PrivacyUsageEntry> ReadEntries(CapabilityKind kind, RegistryWatchSlot[]? slots)
    {
        if (_customCapabilityReader is not null)
        {
            try
            {
                return _customCapabilityReader(kind) ?? Array.Empty<PrivacyUsageEntry>();
            }
            catch (Exception ex)
            {
                Diag.Log($"[Privacy] 自定义读取 {CapabilityNames[(int)kind]} 异常: {ex.GetType().Name}");
                return Array.Empty<PrivacyUsageEntry>();
            }
        }

        var entries = new List<PrivacyUsageEntry>(24);

        if (slots is not null)
        {
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                if (slot.Kind != kind || slot.Key is null)
                    continue;

                ReadCapabilityEntriesFromKey(slot.Key, kind, entries, out bool keyInvalidated);
                if (keyInvalidated)
                {
                    slot.CloseKey();
                    // 关闭正监听的句柄也会置位事件，不能把自身清理当成权限恢复。
                    slot.Event.Reset();
                    slot.Retry.Fail(Environment.TickCount64, _fallbackPollIntervalMs, false);
                }
                else
                {
                    slot.Retry.Reset();
                }
            }

            return entries;
        }

        ReadEntriesFromHive(Registry.CurrentUser, "HKCU", kind, entries);
        if (ShouldReadLocalMachine(kind))
        {
            ReadEntriesFromHive(Registry.LocalMachine, "HKLM", kind, entries);
        }
        return entries;
    }

    private static void ReadEntriesFromHive(
        RegistryKey rootHive,
        string hiveName,
        CapabilityKind kind,
        List<PrivacyUsageEntry> entries)
    {
        try
        {
            using var rootKey = rootHive.OpenSubKey(CapabilitySubKeyPaths[(int)kind], writable: false);
            if (rootKey is null)
                return;

            ReadCapabilityEntriesFromKey(rootKey, kind, entries, out _);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            Diag.Log($"[Privacy] 打开 {hiveName}\\{CapabilityNames[(int)kind]} 注册表键受限: {ex.GetType().Name}");
        }
    }

    private static void ReadCapabilityEntriesFromKey(
        RegistryKey capabilityKey,
        CapabilityKind kind,
        List<PrivacyUsageEntry> entries,
        out bool keyInvalidated)
    {
        keyInvalidated = false;

        string[] subKeyNames;
        try
        {
            subKeyNames = capabilityKey.GetSubKeyNames();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            keyInvalidated = true;
            Diag.Log($"[Privacy] 枚举 {CapabilityNames[(int)kind]} 子键失效: {ex.GetType().Name}");
            return;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            keyInvalidated = true;
            Diag.Log($"[Privacy] 枚举 {CapabilityNames[(int)kind]} 子键无权限: {ex.GetType().Name}");
            return;
        }

        for (int i = 0; i < subKeyNames.Length; i++)
        {
            string subKeyName = subKeyNames[i];
            try
            {
                using var childKey = capabilityKey.OpenSubKey(subKeyName, writable: false);
                if (childKey is null)
                    continue;

                if (string.Equals(subKeyName, NonPackagedSubKeyName, StringComparison.OrdinalIgnoreCase))
                {
                    ReadNonPackagedSubKeys(childKey, entries);
                }
                else
                {
                    TryCollectUsageEntry(childKey, entries);
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
            {
                // 严禁记录子键名（含包名或可执行路径）；单个子键瞬时移除或受限时跳过
            }
        }
    }

    private static void ReadNonPackagedSubKeys(RegistryKey nonPackagedKey, List<PrivacyUsageEntry> entries)
    {
        string[] appSubKeyNames;
        try
        {
            appSubKeyNames = nonPackagedKey.GetSubKeyNames();
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            return;
        }

        for (int i = 0; i < appSubKeyNames.Length; i++)
        {
            try
            {
                using var appKey = nonPackagedKey.OpenSubKey(appSubKeyNames[i], writable: false);
                if (appKey is null)
                    continue;

                TryCollectUsageEntry(appKey, entries);
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
            {
                // 严禁记录 NonPackaged 子键路径
            }
        }
    }

    private static void TryCollectUsageEntry(RegistryKey appKey, List<PrivacyUsageEntry> entries)
    {
        if (!TryReadFileTimeValue(appKey, LastUsedTimeStartValueName, out long? start))
            return;

        if (!TryReadFileTimeValue(appKey, LastUsedTimeStopValueName, out long? stop))
            return;

        if (start is null && stop is null)
            return;

        entries.Add(new PrivacyUsageEntry(start ?? 0L, stop ?? 0L));
    }

    private static bool TryReadFileTimeValue(RegistryKey key, string valueName, out long? value)
    {
        object? raw;
        try
        {
            raw = key.GetValue(valueName, defaultValue: null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
        {
            value = null;
            return false;
        }

        if (raw is null)
        {
            value = null;
            return true;
        }

        if (raw is long qword)
        {
            value = qword;
            return true;
        }

        if (raw is int dword)
        {
            value = dword;
            return true;
        }

        value = null;
        return false;
    }

    internal struct WatchRetry
    {
        private int _delayMs;
        private long _dueMs;

        public void Fail(long nowMs, int fallbackMs, bool parentArmed)
        {
            // 无父键通知时缩短上限，避免恢复权限或新建键后长时间无指示。
            int cap = parentArmed ? ArmedSafetyPollIntervalMs : 4000;
            _delayMs = Math.Min(cap, Math.Max(fallbackMs, 2 * _delayMs));
            _dueMs = nowMs + _delayMs;
        }

        public void Reset() => this = default;

        public int RemainingMs(long nowMs) => (int)Math.Max(0L, _dueMs - nowMs);
    }

    private int GetPollIntervalMs(RegistryWatchSlot[] slots)
    {
        int wait = Math.Max(_fallbackPollIntervalMs, ArmedSafetyPollIntervalMs);
        long now = Environment.TickCount64;
        foreach (var slot in slots)
        {
            if (slot.Key is not null && slot.Armed) continue;
            int remaining = slot.Retry.RemainingMs(now);
            wait = Math.Min(wait, remaining == 0 ? 50 : remaining);
        }
        return wait;
    }

    private void ArmAllWatchSlots(RegistryWatchSlot[] slots)
    {
        foreach (var slot in slots)
        {
            if (slot.Armed && slot.Key is not null) continue;
            if (slot.Retry.RemainingMs(Environment.TickCount64) > 0) continue;

            if (slot.Key is not null && !TryArmSlot(slot))
            {
                slot.CloseKey();
                slot.Event.Reset();
            }

            if (slot.Key is not null) continue;

            var key = slot.TryOpen(slot.SubKeyPath);
            if (key is null && !slot.Armed)
            {
                // 监听父键创建和访问权限变化，再检查一次，覆盖首次打开与挂载之间的竞态。
                slot.Parent = slot.TryOpen(ConsentStoreBasePath);
                if (slot.Parent is not null)
                {
                    if (TryArmSlot(slot))
                        key = slot.TryOpen(slot.SubKeyPath);
                    else
                    {
                        slot.CloseKey();
                        slot.Event.Reset();
                    }
                }
            }

            if (key is not null)
            {
                slot.CloseKey();
                slot.Key = key;
                if (TryArmSlot(slot)) continue;
                slot.CloseKey();
                slot.Event.Reset();
            }
            slot.Retry.Fail(Environment.TickCount64, _fallbackPollIntervalMs, slot.Armed);
        }
    }

    private static bool TryArmSlot(RegistryWatchSlot slot)
    {
        var key = slot.Key ?? slot.Parent;
        if (key is null)
            return false;

        try
        {
            slot.Event.Reset();
            int err = PrivacyRegistryInterop.RegNotifyChangeKeyValue(
                key.Handle,
                bWatchSubtree: true,
                slot.Parent is null ? PrivacyRegistryInterop.REG_NOTIFY_FILTER
                    : PrivacyRegistryInterop.REG_NOTIFY_CHANGE_NAME | PrivacyRegistryInterop.REG_NOTIFY_CHANGE_SECURITY,
                slot.Event.SafeWaitHandle,
                fAsynchronous: true);

            if (err == 0)
            {
                slot.Armed = true;
                return true;
            }

            Diag.Log($"[Privacy] RegNotifyChangeKeyValue({slot.HiveName}\\{CapabilityNames[(int)slot.Kind]}) 返回 {err}");
            return false;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool IsActiveGeneration(long generation)
    {
        lock (_lifecycleLock)
        {
            return !_disposed && _running && _generation == generation;
        }
    }

    private void SafeInvokeStatusChanged(PrivacyStatus status)
    {
        var handler = StatusChanged;
        if (handler is null) return;

        foreach (Action<PrivacyStatus> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(status);
            }
            catch (Exception ex)
            {
                Diag.Log($"[Privacy] StatusChanged 订阅者异常: {ex.GetType().Name}");
            }
        }
    }

    private sealed class MonitorSession
    {
        public readonly object EventGate = new();
        public readonly ManualResetEvent StopEvent = new(false);
        public readonly AutoResetEvent WakeEvent = new(false);
        public bool EventsDisposed;
        public Thread? Thread;

        public void SignalStop()
        {
            lock (EventGate)
            {
                if (!EventsDisposed)
                {
                    try { StopEvent.Set(); } catch { }
                }
            }
        }

        public void SignalWake()
        {
            lock (EventGate)
            {
                if (!EventsDisposed)
                {
                    try { WakeEvent.Set(); } catch { }
                }
            }
        }

        public void DisposeEvents()
        {
            lock (EventGate)
            {
                if (EventsDisposed) return;
                EventsDisposed = true;
                try { StopEvent.Dispose(); } catch { }
                try { WakeEvent.Dispose(); } catch { }
            }
        }
    }

    private sealed class RegistryWatchSlot
    {
        public readonly CapabilityKind Kind;
        public readonly RegistryKey RootHive;
        public readonly string HiveName;
        public readonly string SubKeyPath;
        public readonly AutoResetEvent Event = new(false);
        public RegistryKey? Key;
        public RegistryKey? Parent;
        public WatchRetry Retry;
        public bool Armed;

        public RegistryKey? TryOpen(string path)
        {
            try { return RootHive.OpenSubKey(path, writable: false); }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException)
            {
                return null;
            }
        }

        public void OnSignaled()
        {
            Armed = false;
            Retry.Reset();
            if (Parent is not null) CloseKey();
        }

        public RegistryWatchSlot(CapabilityKind kind, RegistryKey rootHive, string hiveName, string subKeyPath)
        {
            Kind = kind;
            RootHive = rootHive;
            HiveName = hiveName;
            SubKeyPath = subKeyPath;
        }

        public void CloseKey()
        {
            Armed = false;
            var key = Key;
            var parent = Parent;
            Key = null;
            Parent = null;
            if (key is not null)
            {
                try { key.Dispose(); } catch { }
            }
            if (parent is not null)
            {
                try { parent.Dispose(); } catch { }
            }
        }

        public void DisposeEvent()
        {
            try { Event.Dispose(); } catch { }
        }
    }
}

internal static partial class PrivacyRegistryInterop
{
    internal const uint REG_NOTIFY_CHANGE_NAME = 0x00000001;
    internal const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;
    internal const uint REG_NOTIFY_CHANGE_SECURITY = 0x00000008;
    internal const uint REG_NOTIFY_FILTER = REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET | REG_NOTIFY_CHANGE_SECURITY;

    [LibraryImport("advapi32.dll")]
    internal static partial int RegNotifyChangeKeyValue(
        SafeRegistryHandle hKey,
        [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
        uint dwNotifyFilter,
        SafeWaitHandle hEvent,
        [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);
}
