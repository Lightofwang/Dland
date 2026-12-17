using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace Shima.Core;

/// <summary>
/// 原生 WinRT BLE 监听与 AirPods 状态管理服务。
/// 使用 Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher
/// 0 外部依赖捕获 Apple 广播，具备近场 RSSI 过滤、会话锁定、双层防抖平滑、开盖事件识别与 Mock 模拟注入功能。
/// </summary>
public sealed class AirPodsService : IDisposable
{
    private const string AppleAapServerUuid = "74ec2172-0bad-4d01-8f77-997b2be0722a";

    private static readonly Regex PnpPidRegex = new(
        @"PID&([0-9A-Fa-f]{4})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PnpMacRegex = new(
        @"(?:^|[&_])([0-9A-Fa-f]{12})(?:_|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private const short MinRssiDbm = -74;
    private const short OutOfRangeRssiDbm = -86;
    private const short HandoffMaxRssiDropDbm = 8;
    private const short PreemptMinRssiGainDbm = 8;
    private const short PreemptStrongMinRssiDbm = -62;
    private const short CompetingRivalRssiMarginDbm = 8;

    private static readonly string[] BtDeviceProperties =
    [
        "System.Devices.Aep.IsConnected",
        "System.Devices.Aep.IsPaired",
        "System.Devices.Aep.DeviceAddress"
    ];

    private sealed record BtDeviceTrack(
        string Name,
        string? MacHex,
        bool IsPaired,
        bool IsConnected,
        bool IsAirPodsCandidate);

    private volatile BluetoothLEAdvertisementWatcher? _watcher;
    private volatile DeviceWatcher? _btWatcher;
    private AirPodsStatus? _currentStatus;
    private int _lastLidCounter = -1;
    private string? _cachedFriendlyName;
    private Dictionary<string, string>? _pairedNamesByModel;
    private Dictionary<string, string>? _pairedModelsByMac;
    private DateTime _lastSeenUtc = DateTime.MinValue;
    private readonly object _lock = new();
    private readonly object _lifecycleLock = new();
    private bool _isRunning;
    private bool _disposed;

    // 系统经典蓝牙连接 / 配对即时跟踪
    private bool _btEnumerationCompleted;
    private readonly Dictionary<string, BtDeviceTrack> _btDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _connectedBtMacs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _knownAppleAudioMacs = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _startupUtc = DateTime.MinValue;
    private DateTime _lastSystemPopupUtc = DateTime.MinValue;
    private DateTime _lastBlePopupUtc = DateTime.MinValue;
    private string? _lastPoppedModel;
    private int _lastPoppedLidCounter = -1;
    private DateTime _lastPoppedUtc = DateTime.MinValue;
    private static readonly TimeSpan PostSystemPopupBleGrace = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LidRepeatSuppressionWindow = TimeSpan.FromSeconds(60);

    // 活跃蓝牙会话地址锁定、主副耳无缝接力与交错对手冲突跟踪
    private ulong? _activeBluetoothAddress;
    private long _earSourceGeneration;
    private DateTime _lastActiveAddressUtc = DateTime.MinValue;
    private short _activeLastRssi = short.MinValue;
    private bool? _activeLastFlipped;
    private int? _activeLastRawLeftPct;
    private int? _activeLastRawRightPct;
    private bool _activeLastLeftInEar;
    private bool _activeLastRightInEar;

    private ulong? _handoffCandidateAddress;
    private DateTime _handoffFirstSeenUtc = DateTime.MinValue;
    private DateTime _handoffLastSeenUtc = DateTime.MinValue;
    private short _handoffLastRssi = short.MinValue;
    private int _handoffFrameCount;
    private bool _handoffFirstLeftInEar;
    private bool _handoffFirstRightInEar;
    private bool _handoffFirstLeftForceOut;
    private bool _handoffFirstRightForceOut;

    private static readonly TimeSpan AddressLockTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConnectedAddressLockTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan RpaRotationSilenceTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PrimaryHandoffMinSilence = TimeSpan.FromSeconds(1.2);
    private static readonly TimeSpan PrimaryHandoffMinSpan = TimeSpan.FromSeconds(0.4);
    private static readonly TimeSpan SameModelConflictWindow = TimeSpan.FromSeconds(25);
    private readonly Dictionary<ulong, (DateTime LastSeenUtc, short LastRssi)> _confirmedRivalAddresses = new();
    private string? _confirmedRivalModel;
    private bool _hasPairedAirPods;
    private bool _pairedPnpResolved;
    private DateTime _lastPairedQueryUtc = DateTime.MinValue;
    private CancellationTokenSource? _pairedQuery;
    private static readonly TimeSpan PairedRequeryInterval = TimeSpan.FromSeconds(10);

    // 连接状态机与看门狗
    private bool _isConnected;
    private System.Threading.Timer? _livenessTimer;
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan BatterySampleLifetime = TimeSpan.FromMinutes(5);
    private DateTime _lastBleSampleUtc;
    private DateTime _leftSampleUtc;
    private DateTime _rightSampleUtc;
    private DateTime _caseSampleUtc;

    // BLE Watcher 意外停止（蓝牙关闭 / 适配器重置 / 睡眠唤醒）后的退避自动重启
    private static readonly TimeSpan[] WatcherRestartBackoff =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
    ];
    private static readonly TimeSpan WatcherHealthyRunDuration = TimeSpan.FromMinutes(2);
    private System.Threading.Timer? _restartTimer;   // 仅在 _lifecycleLock 内读写
    private int _restartAttempt;                      // 仅在 _lifecycleLock 内读写
    private int _restartGeneration;                   // Stop/Start 递增，使过期的重启回调失效
    private DateTime _watcherStartedUtc = DateTime.MinValue;
    private DateTime _btWatcherStartedUtc = DateTime.MinValue;

    // 双层电量防抖平滑状态 (Transient 0xF dropout holdoff + Outlier spike rejection)
    private int? _stableLeftPct;
    private int? _stableRightPct;
    private int? _stableCasePct;
    private int _nullCountLeft;
    private int _nullCountRight;
    private int _nullCountCase;
    private bool _prevLeftCharging;
    private bool _prevRightCharging;
    private bool _prevCaseCharging;
    private int? _candidateLeftPct;
    private int? _candidateRightPct;
    private int? _candidateCasePct;

    // 入耳光学/皮肤传感器 2 帧防抖状态（过滤单帧误报，充电或断连即时置 false）
    private bool? _stableLeftInEar;
    private bool? _stableRightInEar;
    private bool _candidateLeftInEar;
    private bool _candidateRightInEar;
    private int _inEarConfirmLeft;
    private int _inEarConfirmRight;

    /// <summary>耳机状态发生变化时触发（电量更新、入耳变化、连接/断开）。</summary>
    public event Action<AirPodsStatus>? StatusChanged;

    /// <summary>耳机盒盖开启或首次识别连接时触发（用于唤起灵动岛弹窗）。</summary>
    public event Action<AirPodsStatus>? LidOpenedOrConnected;

    /// <summary>设备断开连接或超时未收到广播时触发。</summary>
    public event Action? Disconnected;

    /// <summary>设备当前是否处于已连接状态。</summary>
    public bool IsConnected
    {
        get
        {
            lock (_lock) return _isConnected;
        }
    }

    /// <summary>本机 Windows 经典蓝牙当前是否连接着 AirPods / Beats。</summary>
    public bool IsOsBluetoothConnected
    {
        get
        {
            lock (_lock) return _connectedBtMacs.Count > 0;
        }
    }

    /// <summary>当前已缓存的耳机最新状态。</summary>
    public AirPodsStatus? CurrentStatus
    {
        get
        {
            lock (_lock) return _currentStatus;
        }
        private set
        {
            lock (_lock) _currentStatus = value;
        }
    }

    /// <summary>经典蓝牙发现服务是否运行。BLE 仅在本机连接时运行。</summary>
    public bool IsRunning
    {
        get
        {
            lock (_lock) return _isRunning;
        }
    }

    /// <summary>启动后的静默发现窗口：启动瞬间已连接/佩戴中的耳机仅静默同步电量与型号，不自动弹出耳机电量卡。</summary>
    internal static readonly TimeSpan StartupSilentWindow = TimeSpan.FromSeconds(8);

    private bool IsWithinStartupSilentWindowLocked(DateTime nowUtc)
        => _startupUtc != DateTime.MinValue && (nowUtc - _startupUtc) < StartupSilentWindow;

    internal void SetStartupUtcForTest(DateTime startupUtc)
    {
        lock (_lock)
        {
            _startupUtc = startupUtc;
        }
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || IsRunning) return;

            // 用户主动启动：取消待执行的自动重启并重置退避
            CancelWatcherRestart_Locked();
            _restartAttempt = 0;
            StartCore_Locked();
        }
    }

    /// <summary>实际启动逻辑，调用方需持有 _lifecycleLock。</summary>
    private void StartCore_Locked()
    {
        if (_disposed || IsRunning) return;
        try
        {
            lock (_lock)
            {
                _startupUtc = DateTime.UtcNow;
                _pairedPnpResolved = false;
                _isRunning = true;
            }

            var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var btWatcher = DeviceInformation.CreateWatcher(
                selector,
                BtDeviceProperties,
                DeviceInformationKind.AssociationEndpoint);
            _btWatcher = btWatcher;
            btWatcher.Added += OnBtDeviceAdded;
            btWatcher.Updated += OnBtDeviceUpdated;
            btWatcher.Removed += OnBtDeviceRemoved;
            btWatcher.EnumerationCompleted += OnBtEnumerationCompleted;
            btWatcher.Stopped += OnBtWatcherStopped;
            _btWatcherStartedUtc = DateTime.UtcNow;
            btWatcher.Start();
            TriggerPairedDeviceRefreshIfDue(DateTime.UtcNow, force: true);
        }
        catch (Exception ex)
        {
            Shutdown_Locked();
            Diag.Log($"[AirPods] 启动经典蓝牙监听失败: {ex.Message}");
            ScheduleWatcherRestart_Locked();
        }
    }

    internal enum BleAction { None, Start, Pause }

    internal static BleAction SelectBleAction(bool running, bool connected, bool scanning, bool retryPending)
    {
        if (!running) return BleAction.None; // 经典蓝牙故障重试由总生命周期管理
        if (!connected) return BleAction.Pause;
        return scanning || retryPending ? BleAction.None : BleAction.Start;
    }

    // 先释放状态锁再进入生命周期锁，避免与 Stop 的加锁顺序相反。
    private void ReconcileBle()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            bool running;
            bool connected;
            lock (_lock)
            {
                ScheduleLivenessLocked();
                running = _isRunning;
                connected = _connectedBtMacs.Count > 0;
            }
            var action = SelectBleAction(running, connected, _watcher != null, _restartTimer != null);
            if (action == BleAction.Pause)
            {
                if (_restartTimer != null) CancelWatcherRestart_Locked();
                _restartAttempt = 0;
                StopBle_Locked();
                return;
            }
            if (action != BleAction.Start) return;

            try
            {
                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    // Apple Continuity 0x07 近场配对数据位于广播包本体（非扫描响应），被动扫描即可获取，
                    // 避免向周围每个广播者发送扫描请求
                    ScanningMode = BluetoothLEScanningMode.Passive,
                };

                // 硬件/系统层仅筛选 Apple 厂商 ID (0x004C)
                var appleFilter = new BluetoothLEManufacturerData
                {
                    CompanyId = AppleBleParser.AppleCompanyId
                };
                watcher.AdvertisementFilter.Advertisement.ManufacturerData.Add(appleFilter);

                // 近场 RSSI 过滤：对齐 -74 dBm，SamplingInterval 设为 Zero 以免 200ms 攒批延迟
                watcher.SignalStrengthFilter.InRangeThresholdInDBm = MinRssiDbm;
                watcher.SignalStrengthFilter.OutOfRangeThresholdInDBm = OutOfRangeRssiDbm;
                watcher.SignalStrengthFilter.OutOfRangeTimeout = TimeSpan.FromSeconds(10);
                watcher.SignalStrengthFilter.SamplingInterval = TimeSpan.Zero;

                _watcher = watcher;
                watcher.Received += OnAdvertisementReceived;
                watcher.Stopped += OnWatcherStopped;

                _watcherStartedUtc = DateTime.UtcNow;
                watcher.Start();
            }
            catch (Exception ex)
            {
                StopBle_Locked();
                Diag.Log($"[AirPods] 启动 BLE 监听失败: {ex.Message}");
                ScheduleWatcherRestart_Locked();
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            CancelWatcherRestart_Locked();
            _restartAttempt = 0;
            Shutdown_Locked();
        }
    }

    private void Shutdown_Locked()
    {
        CancellationTokenSource? query;
        lock (_lock)
        {
            _isRunning = false;
            _pairedModelsByMac = null;
            _pairedNamesByModel = null;
            _knownAppleAudioMacs.Clear();
            _hasPairedAirPods = false;
            _cachedFriendlyName = null;
            query = _pairedQuery;
            _pairedQuery = null;
            ResetConnectionState_Locked();
            ScheduleLivenessLocked();
        }
        try { query?.Cancel(); }
        catch (ObjectDisposedException) { } // 查询已结束
        catch (AggregateException ex) { Diag.Log($"[AirPods] 取消配对查询失败: {ex.Message}"); }
        StopBle_Locked();
        CleanupBtWatcher_Locked();
    }

    /// <summary>清空连接 / 会话 / 防抖状态，调用方需持有 _lock。</summary>
    private void ResetConnectionState_Locked()
    {
        _isConnected = false;
        _currentStatus = null;
        ResetAddressTrackingLocked();
        _lastSeenUtc = DateTime.MinValue;
        _lastLidCounter = -1;
        _btEnumerationCompleted = false;
        _btDevices.Clear();
        _connectedBtMacs.Clear();
        _lastSystemPopupUtc = DateTime.MinValue;
        _lastBlePopupUtc = DateTime.MinValue;
        _lastPoppedModel = null;
        _lastPoppedLidCounter = -1;
        _lastPoppedUtc = DateTime.MinValue;
        ResetDebounceState();
    }

    private void ResetAddressTrackingLocked()
    {
        _activeBluetoothAddress = null;
        _lastActiveAddressUtc = DateTime.MinValue;
        _activeLastRssi = short.MinValue;
        _activeLastFlipped = null;
        _activeLastRawLeftPct = null;
        _activeLastRawRightPct = null;
        _activeLastLeftInEar = false;
        _activeLastRightInEar = false;
        ClearHandoffCandidateLocked();
        _confirmedRivalAddresses.Clear();
        _confirmedRivalModel = null;
    }

    private void ClearHandoffCandidateLocked()
    {
        _handoffCandidateAddress = null;
        _handoffFirstSeenUtc = DateTime.MinValue;
        _handoffLastSeenUtc = DateTime.MinValue;
        _handoffLastRssi = short.MinValue;
        _handoffFrameCount = 0;
        _handoffFirstLeftInEar = false;
        _handoffFirstRightInEar = false;
        _handoffFirstLeftForceOut = false;
        _handoffFirstRightForceOut = false;
    }

    /// <summary>
    /// 模拟注入广播数据包（用于自动化测试与演示），绕过物理蓝牙硬件。
    /// </summary>
    public void InjectAdvertisement(ushort companyId, byte[] payload, short rssi = -55)
    {
        ProcessPayload(companyId, payload, rssi);
    }

    /// <summary>
    /// 处理单条 BLE 厂商广播（供 WinRT 回调与自动化测试验证地址锁定与包过滤逻辑）。
    /// 真实 BLE 广播严格要求本机 Windows 经典蓝牙已连接已配对 AirPods/Beats，屏蔽一切未连接/未配对设备的串台广播。
    /// </summary>
    internal bool ProcessAdvertisement(
        ulong bluetoothAddress,
        ushort companyId,
        byte[] payload,
        short rssi,
        bool? overrideHasPaired = null)
    {
        if (payload is null || payload.Length < 9) return false;
        if (rssi < MinRssiDbm) return false;

        bool hasPaired = overrideHasPaired ?? HasPairedAirPodsOrRefresh();
        if (!hasPaired) return false;

        return ProcessPayload(companyId, payload, rssi, bluetoothAddress);
    }

    /// <summary>
    /// 供自动化测试同步触发系统经典蓝牙连接/配对/断开状态迁移（复用生产态状态机）。
    /// </summary>
    internal void SimulateSystemBluetoothEventForTest(
        string deviceId,
        string name,
        bool isPaired,
        bool isConnected,
        bool isEnumerationComplete = true,
        string? resolvedModelName = null,
        bool pnpResolved = true)
    {
        bool invokeConnect = false;
        bool invokeStatusOnly = false;
        bool invokeDisconnect = false;
        AirPodsStatus? connectStatus = null;
        var now = DateTime.UtcNow;

        lock (_lock)
        {
            if (_disposed) return;
            var macHex = ExtractMacHexFromBluetoothDeviceId(deviceId);
            if (!string.IsNullOrEmpty(macHex) && !string.IsNullOrWhiteSpace(resolvedModelName))
            {
                _pairedModelsByMac ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _pairedModelsByMac[macHex] = resolvedModelName;
            }
            if (pnpResolved || !string.IsNullOrWhiteSpace(resolvedModelName))
            {
                _pairedPnpResolved = true;
            }
            _btEnumerationCompleted = isEnumerationComplete;
            ApplySystemBtSnapshotLocked(
                deviceId,
                name,
                macHex: macHex,
                hasPairedProp: true,
                isPairedProp: isPaired,
                hasConnectedProp: true,
                isConnectedProp: isConnected,
                nowUtc: now,
                out invokeConnect,
                out invokeStatusOnly,
                out invokeDisconnect,
                out connectStatus);
        }

        if (invokeConnect && connectStatus is not null)
        {
            SafeInvoke(LidOpenedOrConnected, connectStatus, nameof(LidOpenedOrConnected));
            SafeInvoke(StatusChanged, connectStatus, nameof(StatusChanged));
        }
        else if (invokeStatusOnly && connectStatus is not null)
        {
            SafeInvoke(StatusChanged, connectStatus, nameof(StatusChanged));
        }
        else if (invokeDisconnect)
        {
            SafeInvoke(Disconnected, nameof(Disconnected));
        }
    }

    internal void SimulateSystemBluetoothRemovedForTest(string deviceId)
    {
        bool invokeDisconnect;
        lock (_lock)
        {
            if (_disposed) return;
            RemoveSystemBtDeviceLocked(deviceId, out invokeDisconnect);
        }

        if (invokeDisconnect)
        {
            SafeInvoke(Disconnected, nameof(Disconnected));
        }
    }

    private DateTime? _livenessDueUtc;
    private object? _livenessGeneration;

    internal DateTime? NextLivenessUtc
    {
        get
        {
            lock (_lock)
            {
                if (!_isConnected) return null;
                if (_connectedBtMacs.Count == 0)
                    return _lastSeenUtc == default ? null : _lastSeenUtc + DisconnectTimeout;

                DateTime? oldest = null;
                void Include(DateTime sample)
                {
                    if (sample != default && (!oldest.HasValue || sample < oldest.Value))
                        oldest = sample;
                }
                Include(_lastBleSampleUtc);
                Include(_leftSampleUtc);
                Include(_rightSampleUtc);
                Include(_caseSampleUtc);
                return oldest + BatterySampleLifetime;
            }
        }
    }

    private void ScheduleLivenessLocked()
    {
        if (!_isRunning || NextLivenessUtc is not { } deadline)
        {
            _livenessTimer?.Dispose();
            _livenessTimer = null;
            _livenessGeneration = null;
            _livenessDueUtc = null;
            return;
        }
        // 新包只延后期限时沿用已有唤醒，避免每帧修改系统定时器。
        if (_livenessDueUtc <= deadline) return;
        _livenessDueUtc = deadline;
        if (_livenessTimer == null)
        {
            _livenessGeneration = new object();
            _livenessTimer = new System.Threading.Timer(CheckLiveness, _livenessGeneration,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        var delay = deadline - DateTime.UtcNow;
        _livenessTimer.Change(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// 检查设备活跃性看门狗超时（仅在无系统经典蓝牙连接时，超时 15 秒未收到 BLE 广播判定为断开）。
    /// 当 Windows 经典蓝牙仍确认连接着耳机时，绝不因 BLE 静默期误判断开并导致后续心跳重弹。
    /// </summary>
    public void CheckLiveness(object? state = null)
    {
        DateTime now = state is DateTime dt ? dt : DateTime.UtcNow;
        Action? onDisconnected = null;
        AirPodsStatus? expired = null;
        lock (_lock)
        {
            if (_disposed) return;
            if (state is not null and not DateTime &&
                (!_isRunning || !ReferenceEquals(state, _livenessGeneration))) return;

            if (_isConnected &&
                _connectedBtMacs.Count == 0 &&
                _lastSeenUtc != DateTime.MinValue &&
                now - _lastSeenUtc >= DisconnectTimeout)
            {
                _isConnected = false;
                _currentStatus = null;
                ResetAddressTrackingLocked();
                _lastLidCounter = -1;
                ResetDebounceState();
                onDisconnected = Disconnected;
                Diag.Log("[AirPods] 设备超时未收到广播，判定为已断开。");
            }
            else if (_isConnected && _connectedBtMacs.Count > 0)
            {
                expired = ExpireSamplesLocked(now);
            }
            _livenessDueUtc = null;
            ScheduleLivenessLocked();
        }

        SafeInvoke(onDisconnected, nameof(Disconnected));
        if (expired is not null)
            SafeInvoke(StatusChanged, expired, nameof(StatusChanged));
    }

    // 经典蓝牙在线只证明耳机仍连接。每个电量通道独立过期，系统连接心跳不能续期。
    private AirPodsStatus? ExpireSamplesLocked(DateTime now)
    {
        if (_currentStatus is not { } current) return null;
        bool silent = _lastBleSampleUtc != default && now - _lastBleSampleUtc >= BatterySampleLifetime;
        bool left = silent || (_leftSampleUtc != default && now - _leftSampleUtc >= BatterySampleLifetime);
        bool right = silent || (_rightSampleUtc != default && now - _rightSampleUtc >= BatterySampleLifetime);
        bool box = silent || (_caseSampleUtc != default && now - _caseSampleUtc >= BatterySampleLifetime);
        if (!left && !right && !box) return null;

        if (left) { _stableLeftPct = _candidateLeftPct = null; _leftSampleUtc = default; }
        if (right) { _stableRightPct = _candidateRightPct = null; _rightSampleUtc = default; }
        if (box) { _stableCasePct = _candidateCasePct = null; _caseSampleUtc = default; }
        if (silent)
        {
            ResetAddressTrackingLocked();
            ResetDebounceState();
            _earSourceGeneration++;
        }

        var updated = current with
        {
            LeftPct = left ? null : current.LeftPct,
            RightPct = right ? null : current.RightPct,
            CasePct = box ? null : current.CasePct,
            LeftCharging = !left && current.LeftCharging,
            RightCharging = !right && current.RightCharging,
            CaseCharging = !box && current.CaseCharging,
            IsLidOpen = !box && current.IsLidOpen,
            HasEarDetection = !silent && current.HasEarDetection,
            LeftInEar = !silent && current.LeftInEar,
            RightInEar = !silent && current.RightInEar,
            EarSourceGeneration = _earSourceGeneration,
        };
        if (updated == current) return null;
        return _currentStatus = updated;
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        // 门限二次过滤（与 -74 dBm 保持一致）
        if (args.RawSignalStrengthInDBm < MinRssiDbm) return;

        // 严格仅在本机 Windows 经典蓝牙确实连接着已配对 AirPods / Beats 时才处理 BLE 广播，
        // 未连电脑时直接丢弃一切环境开盖/配对广播，杜绝邻座串台并省去无意义的缓冲分配
        if (!ReferenceEquals(sender, _watcher) || !IsOsBluetoothConnected) return;

        foreach (var mfg in args.Advertisement.ManufacturerData)
        {
            if (mfg.CompanyId != AppleBleParser.AppleCompanyId) continue;

            var buffer = mfg.Data;
            if (buffer == null || buffer.Length < 9) continue;

            var data = ReadProximityPayload(buffer);
            if (data is null) continue;

            ProcessPayloadAt(mfg.CompanyId, data, args.RawSignalStrengthInDBm, args.BluetoothAddress, DateTime.UtcNow, sender);
        }
    }

    internal static byte[]? ReadProximityPayload(IBuffer buffer)
    {
        using var reader = DataReader.FromBuffer(buffer);
        uint length = reader.UnconsumedBufferLength;
        if (length < 9 || reader.ReadByte() != AppleBleParser.ProximityPairingType) return null;
        // ReadByte 已推进读指针，从原缓冲区完整复制，保留类型字节。
        var data = new byte[length];
        System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.CopyTo(buffer, data);
        return data;
    }

    private bool ProcessPayload(ushort companyId, ReadOnlySpan<byte> payload, short rssi, ulong? bluetoothAddress = null)
    {
        return ProcessPayloadAt(companyId, payload, rssi, bluetoothAddress, DateTime.UtcNow);
    }

    internal bool ProcessAdvertisementAtForTest(
        ulong bluetoothAddress,
        ushort companyId,
        byte[] payload,
        short rssi,
        DateTime nowUtc,
        bool? overrideHasPaired = null)
    {
        if (payload is null || payload.Length < 9) return false;
        if (rssi < MinRssiDbm) return false;

        bool hasPaired = overrideHasPaired ?? HasPairedAirPodsOrRefresh();
        if (!hasPaired) return false;

        return ProcessPayloadAt(companyId, payload, rssi, bluetoothAddress, nowUtc);
    }

    private bool ProcessPayloadAt(ushort companyId, ReadOnlySpan<byte> payload, short rssi, ulong? bluetoothAddress, DateTime now, BluetoothLEAdvertisementWatcher? source = null)
    {
        if (!AppleBleParser.TryParse(companyId, payload, null, out var parsedStatus))
            return false;

        bool rawFlipped = (payload[5] & 0x20) == 0;
        bool rawBothInCase = (payload[5] & 0x04) != 0;

        bool isConnectTransition = false;
        bool isStateDiff = false;
        bool filteredByLock = false;
        AirPodsStatus? smoothedStatus = null;
        AirPodsStatus? conflictNotifyStatus = null;

        lock (_lock)
        {
            if (_disposed || (source != null && (!_isRunning || !ReferenceEquals(source, _watcher)))) return false;

            bool hasOsBtConnection = _connectedBtMacs.Count > 0;

            // 防串台第 1 层（真实 BLE 广播强制走 Windows 已配对 + 已连接硬闸门）：
            // 1) 本机经典蓝牙未连接 AirPods/Beats 时，彻底丢弃一切外部 BLE 广播（无论开盖与否、是否同型号）；
            // 2) PnP 首次解析完成前 Fail-Closed，防止启动瞬间被邻座异型号抢锁；
            // 3) 若 PnP 已解析出本机已连耳机型号，严格拒绝一切异型号广播（如连 AirPods 3 时屏蔽前桌 AirPods 4 ANC）。
            if (bluetoothAddress.HasValue)
            {
                if (!hasOsBtConnection || !IsConnectedModelReadyAndMatchedLocked(parsedStatus.ModelName))
                {
                    return false;
                }
            }
            else if (hasOsBtConnection && HasConnectedModelMismatchLocked(parsedStatus.ModelName))
            {
                return false;
            }

            // 模拟注入路径（bluetoothAddress == null）保持原有闭盖保护
            if (!_isConnected && !hasOsBtConnection && !parsedStatus.IsLidOpen)
            {
                return false;
            }

            // 防串台第 2 层 + 主副耳切换/RPA 轮换无缝接力：
            // 仅在观测到「主地址与异地址交错并发广播 (A → B → A)」时确认真实物理对手，
            // 而当摘下主耳导致左右耳接力或 15 分钟 RPA 轮换（旧地址静默、新地址电量连续且信号相当）时无缝晋升，
            // 既杜绝 45 秒假锁死与自误判冲突，又能在近场真冲突时安全撤防入耳暂停。
            bool hasNearbyConflict = false;
            bool replayHandoffFirstFrame = false;
            bool handoffFirstLeftInEar = false;
            bool handoffFirstRightInEar = false;
            bool handoffFirstLeftForceOut = false;
            bool handoffFirstRightForceOut = false;
            bool preemptedWeakLock = false;
            bool addressChanged = bluetoothAddress.HasValue && bluetoothAddress != _activeBluetoothAddress;

            if (bluetoothAddress.HasValue)
            {
                var addr = bluetoothAddress.Value;
                var lockTimeout = hasOsBtConnection ? ConnectedAddressLockTimeout : AddressLockTimeout;

                EnsureRivalModelLocked(parsedStatus.ModelName);
                PruneExpiredRivalsLocked(now);

                bool isSameActive = _activeBluetoothAddress.HasValue && addr == _activeBluetoothAddress.Value;
                bool isLockStillValid = _activeBluetoothAddress.HasValue && (now - _lastActiveAddressUtc) < lockTimeout;

                if (isSameActive)
                {
                    // 原主地址在候选新地址之后再次发包（A → B → A 交错）→ 实锤存在第二副物理同型号耳机
                    if (_handoffCandidateAddress is { } rivalCand)
                    {
                        _confirmedRivalAddresses[rivalCand] = (_handoffLastSeenUtc, _handoffLastRssi);
                        ClearHandoffCandidateLocked();
                    }

                    _lastActiveAddressUtc = now;
                    _activeLastRssi = _activeLastRssi == short.MinValue
                        ? rssi
                        : (short)((_activeLastRssi + rssi) / 2);
                    hasNearbyConflict = HasCompetingRivalLocked();
                }
                else if (isLockStillValid)
                {
                    // 若当前被远场弱信号（<= -66 dBm）抢先锁住，而本机近场强信号（+8 dB 且 >= -62 dBm）到达，立刻抢占回本机主耳
                    bool canPreemptWeakLock =
                        _activeLastRssi <= -66 &&
                        rssi >= _activeLastRssi + PreemptMinRssiGainDbm &&
                        rssi >= PreemptStrongMinRssiDbm;

                    if (canPreemptWeakLock)
                    {
                        _confirmedRivalAddresses[_activeBluetoothAddress!.Value] = (_lastActiveAddressUtc, _activeLastRssi);
                        _confirmedRivalAddresses.Remove(addr);
                        ClearHandoffCandidateLocked();
                        _activeBluetoothAddress = addr;
                        _lastActiveAddressUtc = now;
                        _activeLastRssi = rssi;
                        preemptedWeakLock = true;
                        hasNearbyConflict = HasCompetingRivalLocked();
                    }
                    else if (_confirmedRivalAddresses.ContainsKey(addr))
                    {
                        _confirmedRivalAddresses[addr] = (now, rssi);
                        hasNearbyConflict = HasCompetingRivalLocked();
                        if (hasNearbyConflict && _currentStatus is { HasNearbyBleConflict: false } cur)
                        {
                            var flagged = cur with { HasNearbyBleConflict = true };
                            _currentStatus = flagged;
                            conflictNotifyStatus = flagged;
                        }
                        filteredByLock = true;
                    }
                    else
                    {
                        bool batteryCompatible =
                            AreBudBatteriesCompatible(_activeLastRawLeftPct, parsedStatus.LeftPct) &&
                            AreBudBatteriesCompatible(_activeLastRawRightPct, parsedStatus.RightPct);
                        bool rssiCompatible = _activeLastRssi == short.MinValue || rssi >= _activeLastRssi - HandoffMaxRssiDropDbm;

                        if (!batteryCompatible)
                        {
                            // 电量跳变明显不连续，直接归入已确认物理对手，绝不触发主副耳接力
                            _confirmedRivalAddresses[addr] = (now, rssi);
                            hasNearbyConflict = HasCompetingRivalLocked();
                            if (hasNearbyConflict && _currentStatus is { HasNearbyBleConflict: false } cur)
                            {
                                var flagged = cur with { HasNearbyBleConflict = true };
                                _currentStatus = flagged;
                                conflictNotifyStatus = flagged;
                            }
                            filteredByLock = true;
                        }
                        else
                        {
                            if (_handoffCandidateAddress != addr)
                            {
                                _handoffCandidateAddress = addr;
                                _handoffFirstSeenUtc = now;
                                _handoffLastSeenUtc = now;
                                _handoffLastRssi = rssi;
                                _handoffFrameCount = 1;
                                _handoffFirstLeftInEar = parsedStatus.LeftInEar;
                                _handoffFirstRightInEar = parsedStatus.RightInEar;
                                _handoffFirstLeftForceOut = parsedStatus.LeftCharging || rawBothInCase || !parsedStatus.LeftPct.HasValue;
                                _handoffFirstRightForceOut = parsedStatus.RightCharging || rawBothInCase || !parsedStatus.RightPct.HasValue;
                            }
                            else
                            {
                                _handoffLastSeenUtc = now;
                                _handoffLastRssi = rssi;
                                _handoffFrameCount++;
                            }

                            bool flipOrEarChanged =
                                (_activeLastFlipped.HasValue && _activeLastFlipped.Value != rawFlipped) ||
                                parsedStatus.LeftInEar != _activeLastLeftInEar ||
                                parsedStatus.RightInEar != _activeLastRightInEar;

                            TimeSpan activeSilence = now - _lastActiveAddressUtc;
                            TimeSpan candidateSpan = now - _handoffFirstSeenUtc;

                            bool fastPrimaryHandoff =
                                rssiCompatible &&
                                flipOrEarChanged &&
                                _handoffFrameCount >= 2 &&
                                activeSilence >= PrimaryHandoffMinSilence &&
                                candidateSpan >= PrimaryHandoffMinSpan;

                            bool rpaRotationHandoff =
                                rssiCompatible &&
                                activeSilence >= RpaRotationSilenceTimeout;

                            if (fastPrimaryHandoff || rpaRotationHandoff)
                            {
                                if (_handoffFrameCount >= 2)
                                {
                                    replayHandoffFirstFrame = true;
                                    handoffFirstLeftInEar = _handoffFirstLeftInEar;
                                    handoffFirstRightInEar = _handoffFirstRightInEar;
                                    handoffFirstLeftForceOut = _handoffFirstLeftForceOut;
                                    handoffFirstRightForceOut = _handoffFirstRightForceOut;
                                }

                                ClearHandoffCandidateLocked();
                                _activeBluetoothAddress = addr;
                                _lastActiveAddressUtc = now;
                                _activeLastRssi = rssi;
                                hasNearbyConflict = HasCompetingRivalLocked();
                                Diag.Log($"[AirPods] 主耳切换/RPA 轮换 (silence={activeSilence.TotalSeconds:0.0}s, rssi={rssi}dBm)");
                            }
                            else
                            {
                                filteredByLock = true;
                            }
                        }
                    }
                }
                else
                {
                    // 首次锁定或旧锁已过期：直接接管为当前主地址
                    ClearHandoffCandidateLocked();
                    _confirmedRivalAddresses.Remove(addr);
                    _activeBluetoothAddress = addr;
                    _lastActiveAddressUtc = now;
                    _activeLastRssi = rssi;
                    hasNearbyConflict = HasCompetingRivalLocked();
                }
            }

            if (!filteredByLock)
            {
                string? friendlyName = ResolveFriendlyNameLocked(parsedStatus.ModelName, hasOsBtConnection);

                var status = string.IsNullOrWhiteSpace(friendlyName)
                    ? parsedStatus
                    : parsedStatus with { DeviceName = friendlyName };

                var prev = _currentStatus;
                bool prevWasPlaceholder = prev is { LeftPct: null, RightPct: null, CasePct: null };
                bool modelChanged = prev != null && !prevWasPlaceholder && status.ModelName != prev.ModelName;

                // 接替前后即便型号、佩戴数、电量完全相同，也必须通知消费者更换基线。
                if (modelChanged || addressChanged ||
                    (_lastBleSampleUtc != default && now - _lastBleSampleUtc >= BatterySampleLifetime))
                {
                    ResetDebounceState();
                    _earSourceGeneration++;
                    if (modelChanged || preemptedWeakLock) _lastLidCounter = -1;
                    if (modelChanged && bluetoothAddress.HasValue)
                    {
                        ClearHandoffCandidateLocked();
                        _confirmedRivalAddresses.Clear();
                        _confirmedRivalModel = status.ModelName;
                        hasNearbyConflict = false;
                    }
                }

                // 双层电量防抖平滑处理（先平滑，再基于平滑后 IsLidOpen 判定开盖转换）
                int? smoothedLeft = SmoothBatteryChannel(
                    status.LeftPct, status.LeftCharging,
                    ref _stableLeftPct, ref _nullCountLeft,
                    ref _prevLeftCharging, ref _candidateLeftPct);

                int? smoothedRight = SmoothBatteryChannel(
                    status.RightPct, status.RightCharging,
                    ref _stableRightPct, ref _nullCountRight,
                    ref _prevRightCharging, ref _candidateRightPct);

                int? smoothedCase = SmoothBatteryChannel(
                    status.CasePct, status.CaseCharging,
                    ref _stableCasePct, ref _nullCountCase,
                    ref _prevCaseCharging, ref _candidateCasePct);

                _lastBleSampleUtc = now;
                if (status.LeftPct.HasValue && status.LeftPct == smoothedLeft) _leftSampleUtc = now;
                if (status.RightPct.HasValue && status.RightPct == smoothedRight) _rightSampleUtc = now;
                if (status.CasePct.HasValue && status.CasePct == smoothedCase) _caseSampleUtc = now;

                // 主耳切换无缝接力时，先补喂被缓冲的第 1 帧再喂当前帧，使 2 帧防抖立即确认摘耳/重戴
                if (replayHandoffFirstFrame)
                {
                    _ = SmoothInEarChannel(
                        handoffFirstLeftInEar,
                        forceOutOfEar: handoffFirstLeftForceOut,
                        ref _stableLeftInEar,
                        ref _candidateLeftInEar,
                        ref _inEarConfirmLeft);

                    _ = SmoothInEarChannel(
                        handoffFirstRightInEar,
                        forceOutOfEar: handoffFirstRightForceOut,
                        ref _stableRightInEar,
                        ref _candidateRightInEar,
                        ref _inEarConfirmRight);
                }

                // 入耳传感器 2 帧防抖：需放在 StatusChanged 比较前执行，
                // 否则连续第 2 帧确认包会因 Equals(prev) 被上游拦截而永远无法生效
                bool smoothedLeftInEar = SmoothInEarChannel(
                    status.LeftInEar,
                    forceOutOfEar: status.LeftCharging || rawBothInCase || !smoothedLeft.HasValue,
                    ref _stableLeftInEar,
                    ref _candidateLeftInEar,
                    ref _inEarConfirmLeft);

                bool smoothedRightInEar = SmoothInEarChannel(
                    status.RightInEar,
                    forceOutOfEar: status.RightCharging || rawBothInCase || !smoothedRight.HasValue,
                    ref _stableRightInEar,
                    ref _candidateRightInEar,
                    ref _inEarConfirmRight);

                if (bluetoothAddress.HasValue)
                {
                    _activeLastFlipped = rawFlipped;
                    _activeLastRawLeftPct = parsedStatus.LeftPct;
                    _activeLastRawRightPct = parsedStatus.RightPct;
                    _activeLastLeftInEar = parsedStatus.LeftInEar;
                    _activeLastRightInEar = parsedStatus.RightInEar;
                }

                smoothedStatus = status with
                {
                    LeftPct = smoothedLeft,
                    RightPct = smoothedRight,
                    CasePct = smoothedCase,
                    IsLidOpen = smoothedCase.HasValue,
                    LeftInEar = smoothedLeftInEar,
                    RightInEar = smoothedRightInEar,
                    // 强信号首帧仅供显示，下一帧确认该地址后再建立控制基线。
                    HasEarDetection = status.HasEarDetection && !preemptedWeakLock,
                    EarSourceGeneration = _earSourceGeneration,
                    IsOsBluetoothConnected = hasOsBtConnection,
                    HasNearbyBleConflict = hasNearbyConflict
                };

                int lidCounter = payload.Length > 8 ? payload[8] : 0;

                if (!smoothedStatus.IsLidOpen)
                {
                    // 明确观察到合盖，解除上一次开盖计数的重复抑制
                    _lastPoppedLidCounter = -1;
                    _lastPoppedModel = null;
                }

                bool justPoppedFromSystemBt =
                    prevWasPlaceholder &&
                    _lastSystemPopupUtc != DateTime.MinValue &&
                    (now - _lastSystemPopupUtc) < PostSystemPopupBleGrace;

                bool withinStartupWindow = IsWithinStartupSilentWindowLocked(now);
                bool seededAtStartup =
                    prevWasPlaceholder &&
                    _lastSystemPopupUtc == DateTime.MinValue &&
                    withinStartupWindow;

                // 闸门判定：
                // 0) 启动静默发现窗口内 → 仅静默补全状态与电量，绝不在启动时自动弹耳机电量卡
                // 1) 系统蓝牙刚刚秒弹过 → 仅静默补全真实电量，不再二次重弹
                // 2) 未连接 -> 已连接 → 仅当不属于 60s 内同开盖计数回弹时才弹
                // 3) 切换真实硬件型号 或 明确发生新开盖动作（非刚开机静默播种瞬间）
                if (withinStartupWindow)
                {
                    isConnectTransition = false;
                    if (smoothedStatus.IsLidOpen)
                    {
                        _lastPoppedModel = smoothedStatus.ModelName;
                        _lastPoppedLidCounter = lidCounter;
                        _lastPoppedUtc = now;
                    }
                }
                else if (justPoppedFromSystemBt)
                {
                    isConnectTransition = false;
                    if (smoothedStatus.IsLidOpen)
                    {
                        _lastPoppedModel = smoothedStatus.ModelName;
                        _lastPoppedLidCounter = lidCounter;
                        _lastPoppedUtc = now;
                    }
                }
                else if (!_isConnected || prev == null)
                {
                    bool sameUnclosedLid =
                        smoothedStatus.IsLidOpen &&
                        _lastPoppedModel == smoothedStatus.ModelName &&
                        _lastPoppedLidCounter == lidCounter &&
                        (now - _lastPoppedUtc) < LidRepeatSuppressionWindow;

                    isConnectTransition = !sameUnclosedLid;
                }
                else if (modelChanged || (!seededAtStartup && lidCounter != _lastLidCounter && smoothedStatus.IsLidOpen))
                {
                    isConnectTransition = true;
                }

                if (isConnectTransition)
                {
                    _lastBlePopupUtc = now;
                    if (smoothedStatus.IsLidOpen)
                    {
                        _lastPoppedModel = smoothedStatus.ModelName;
                        _lastPoppedLidCounter = lidCounter;
                        _lastPoppedUtc = now;
                    }
                }

                _isConnected = true;
                _lastLidCounter = lidCounter;
                _lastSeenUtc = now;
                ScheduleLivenessLocked();

                if (!smoothedStatus.Equals(prev))
                {
                    _currentStatus = smoothedStatus;
                    isStateDiff = true;
                }
            }
        }

        if (filteredByLock)
        {
            if (conflictNotifyStatus is not null)
            {
                SafeInvoke(StatusChanged, conflictNotifyStatus, nameof(StatusChanged));
            }
            return false;
        }

        if (isConnectTransition && smoothedStatus is not null)
        {
            SafeInvoke(LidOpenedOrConnected, smoothedStatus, nameof(LidOpenedOrConnected));
        }

        if (isStateDiff && smoothedStatus is not null)
        {
            SafeInvoke(StatusChanged, smoothedStatus, nameof(StatusChanged));
        }

        return true;
    }

    private bool IsConnectedModelReadyAndMatchedLocked(string candidateModelName)
    {
        if (_connectedBtMacs.Count == 0)
            return false;

        bool anyKnownConnectedModel = false;
        if (_pairedModelsByMac is { Count: > 0 })
        {
            foreach (var mac in _connectedBtMacs)
            {
                if (_pairedModelsByMac.TryGetValue(mac, out var connectedModel) && !string.IsNullOrWhiteSpace(connectedModel))
                {
                    anyKnownConnectedModel = true;
                    if (string.Equals(connectedModel, candidateModelName, StringComparison.Ordinal))
                        return true;
                }
            }
        }

        if (anyKnownConnectedModel)
            return false;

        // PnP 首次解析完成前 Fail-Closed，杜绝启动竞态期间放行邻座异型号广播
        return _pairedPnpResolved;
    }

    private string? ResolveFriendlyNameLocked(string modelName, bool hasOsBtConnection)
    {
        if (hasOsBtConnection)
        {
            string? unresolvedConnectedName = null;
            foreach (var track in _btDevices.Values)
            {
                if (!track.IsAirPodsCandidate || !track.IsConnected || string.IsNullOrWhiteSpace(track.Name))
                    continue;

                if (!string.IsNullOrEmpty(track.MacHex)
                    && _pairedModelsByMac is not null
                    && _pairedModelsByMac.TryGetValue(track.MacHex, out var trackModel)
                    && !string.IsNullOrWhiteSpace(trackModel))
                {
                    if (string.Equals(trackModel, modelName, StringComparison.Ordinal))
                        return track.Name;
                }
                else
                {
                    unresolvedConnectedName ??= track.Name;
                }
            }

            if (!string.IsNullOrWhiteSpace(unresolvedConnectedName))
                return unresolvedConnectedName;
        }

        if (_pairedNamesByModel is not null && _pairedNamesByModel.TryGetValue(modelName, out var pairedName))
            return pairedName;

        // 绝不将其他型号的 _cachedFriendlyName 强行套用到未配对型号上
        if (_pairedNamesByModel is { Count: > 0 })
            return null;

        return hasOsBtConnection ? _cachedFriendlyName : null;
    }

    private bool HasConnectedModelMismatchLocked(string candidateModelName)
    {
        if (_connectedBtMacs.Count == 0 || _pairedModelsByMac is null || _pairedModelsByMac.Count == 0)
            return false;

        bool anyKnownConnectedModel = false;
        foreach (var mac in _connectedBtMacs)
        {
            if (_pairedModelsByMac.TryGetValue(mac, out var connectedModel) && !string.IsNullOrWhiteSpace(connectedModel))
            {
                anyKnownConnectedModel = true;
                if (string.Equals(connectedModel, candidateModelName, StringComparison.Ordinal))
                    return false;
            }
        }

        return anyKnownConnectedModel;
    }

    private void EnsureRivalModelLocked(string modelName)
    {
        if (!string.Equals(_confirmedRivalModel, modelName, StringComparison.Ordinal))
        {
            _confirmedRivalAddresses.Clear();
            _confirmedRivalModel = modelName;
        }
    }

    private void PruneExpiredRivalsLocked(DateTime now)
    {
        if (_confirmedRivalAddresses.Count == 0) return;

        List<ulong>? expired = null;
        foreach (var kv in _confirmedRivalAddresses)
        {
            if ((now - kv.Value.LastSeenUtc) > SameModelConflictWindow)
            {
                expired ??= [];
                expired.Add(kv.Key);
            }
        }

        if (expired is not null)
        {
            foreach (var oldAddr in expired)
                _confirmedRivalAddresses.Remove(oldAddr);
        }
    }

    private bool HasCompetingRivalLocked()
    {
        if (_confirmedRivalAddresses.Count == 0) return false;
        if (_activeLastRssi == short.MinValue) return true;

        short minCompetingRssi = (short)(_activeLastRssi - CompetingRivalRssiMarginDbm);
        foreach (var kv in _confirmedRivalAddresses)
        {
            if (kv.Value.LastRssi >= minCompetingRssi)
                return true;
        }

        return false;
    }

    private static bool AreBudBatteriesCompatible(int? activePct, int? candidatePct)
    {
        if (!activePct.HasValue || !candidatePct.HasValue)
            return true;

        return Math.Abs(activePct.Value - candidatePct.Value) <= 15;
    }

    private bool HasPairedAirPodsOrRefresh()
    {
        bool hasPaired;
        bool shouldRefresh = false;
        var now = DateTime.UtcNow;

        lock (_lock)
        {
            hasPaired = _hasPairedAirPods;
            if (!hasPaired && (now - _lastPairedQueryUtc) >= PairedRequeryInterval)
            {
                shouldRefresh = true;
            }
        }

        if (shouldRefresh)
        {
            TriggerPairedDeviceRefreshIfDue(now, force: false);
        }

        return hasPaired;
    }

    private void TriggerPairedDeviceRefreshIfDue(DateTime nowUtc, bool force)
    {
        CancellationTokenSource query;
        lock (_lock)
        {
            if (_disposed || !_isRunning || _pairedQuery != null) return;
            if (!force && (nowUtc - _lastPairedQueryUtc) < PairedRequeryInterval) return;
            _lastPairedQueryUtc = nowUtc;
            query = _pairedQuery = new CancellationTokenSource();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await TryResolvePairedDeviceNameAsync(query.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    if (_pairedQuery == query) _pairedQuery = null;
                }
                query.Dispose();
            }
        });
    }

    private static int? SmoothBatteryChannel(
        int? rawPct,
        bool isCharging,
        ref int? stablePct,
        ref int nullCount,
        ref bool prevCharging,
        ref int? candidatePct)
    {
        if (rawPct == null)
        {
            candidatePct = null;
            if (stablePct == null)
            {
                nullCount++;
                return null;
            }

            nullCount++;
            if (nullCount >= 2)
            {
                stablePct = null;
                return null;
            }

            // 瞬态 0xF 掉落保持：在未达 2 次前维持先前稳定电量
            return stablePct;
        }

        nullCount = 0;
        bool chargingChanged = isCharging != prevCharging;
        prevCharging = isCharging;

        if (stablePct == null)
        {
            stablePct = rawPct;
            candidatePct = null;
            return stablePct;
        }

        int delta = Math.Abs(rawPct.Value - stablePct.Value);
        if (delta > 25 && !chargingChanged)
        {
            if (candidatePct == rawPct)
            {
                // 连续包确认跳变
                stablePct = rawPct;
                candidatePct = null;
                return stablePct;
            }

            // 异常孤立跳变，拒绝本次更新并记录候选值
            candidatePct = rawPct;
            return stablePct;
        }

        // 正常电量变化或充电状态已改变
        stablePct = rawPct;
        candidatePct = null;
        return stablePct;
    }

    private static bool SmoothInEarChannel(
        bool rawInEar,
        bool forceOutOfEar,
        ref bool? stableInEar,
        ref bool candidateInEar,
        ref int confirmCount)
    {
        if (forceOutOfEar)
        {
            stableInEar = false;
            candidateInEar = false;
            confirmCount = 0;
            return false;
        }

        if (stableInEar is null)
        {
            // 首帧立即建立佩戴基线，避免首次连接后延迟感知
            stableInEar = rawInEar;
            candidateInEar = rawInEar;
            confirmCount = 0;
            return rawInEar;
        }

        if (rawInEar == stableInEar.Value)
        {
            candidateInEar = rawInEar;
            confirmCount = 0;
            return stableInEar.Value;
        }

        // 状态切换要求连续 2 帧一致确认，屏蔽单帧光学传感器抖动
        if (confirmCount > 0 && candidateInEar == rawInEar)
        {
            stableInEar = rawInEar;
            confirmCount = 0;
            return rawInEar;
        }

        candidateInEar = rawInEar;
        confirmCount = 1;
        return stableInEar.Value;
    }

    private void ResetDebounceState()
    {
        _lastBleSampleUtc = _leftSampleUtc = _rightSampleUtc = _caseSampleUtc = default;
        _stableLeftPct = null;
        _stableRightPct = null;
        _stableCasePct = null;
        _nullCountLeft = 0;
        _nullCountRight = 0;
        _nullCountCase = 0;
        _prevLeftCharging = false;
        _prevRightCharging = false;
        _prevCaseCharging = false;
        _candidateLeftPct = null;
        _candidateRightPct = null;
        _candidateCasePct = null;
        _stableLeftInEar = null;
        _stableRightInEar = null;
        _candidateLeftInEar = false;
        _candidateRightInEar = false;
        _inEarConfirmLeft = 0;
        _inEarConfirmRight = 0;
    }

    private static bool IsAirPodsName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("AirPods", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("Beats", StringComparison.OrdinalIgnoreCase));

    private static bool TryReadBoolProperty(
        IReadOnlyDictionary<string, object>? props,
        string key,
        out bool value)
    {
        value = false;
        if (props is null || !props.TryGetValue(key, out var raw) || raw is null)
            return false;

        if (raw is bool b)
        {
            value = b;
            return true;
        }

        if (bool.TryParse(raw.ToString(), out bool parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static string? ExtractMacHex(string? deviceId, IReadOnlyDictionary<string, object>? props)
    {
        var mac = ExtractMacHexFromBluetoothDeviceId(deviceId);
        if (!string.IsNullOrEmpty(mac)) return mac;

        if (props is not null &&
            props.TryGetValue("System.Devices.Aep.DeviceAddress", out var raw) &&
            raw is string s &&
            !string.IsNullOrWhiteSpace(s))
        {
            var normalized = s.Replace(":", "", StringComparison.Ordinal)
                              .Replace("-", "", StringComparison.Ordinal)
                              .Trim();
            if (normalized.Length == 12) return normalized;
        }

        return null;
    }

    private void ApplySystemBtSnapshotLocked(
        string deviceId,
        string? name,
        string? macHex,
        bool hasPairedProp,
        bool isPairedProp,
        bool hasConnectedProp,
        bool isConnectedProp,
        DateTime nowUtc,
        out bool invokeConnect,
        out bool invokeStatusOnly,
        out bool invokeDisconnect,
        out AirPodsStatus? connectStatus)
    {
        invokeConnect = false;
        invokeStatusOnly = false;
        invokeDisconnect = false;
        connectStatus = null;

        _btDevices.TryGetValue(deviceId, out var prev);
        var effectiveName = !string.IsNullOrWhiteSpace(name) ? name : (prev?.Name ?? string.Empty);
        var effectiveMac = !string.IsNullOrEmpty(macHex) ? macHex : prev?.MacHex;
        bool isPaired = hasPairedProp ? isPairedProp : (prev?.IsPaired ?? false);
        bool isConnected = hasConnectedProp ? isConnectedProp : (prev?.IsConnected ?? false);
        bool wasConnected = prev is { IsPaired: true, IsConnected: true, IsAirPodsCandidate: true };

        bool isCandidate =
            IsAirPodsName(effectiveName) ||
            (prev?.IsAirPodsCandidate ?? false) ||
            (!string.IsNullOrEmpty(effectiveMac) && _knownAppleAudioMacs.Contains(effectiveMac));

        _btDevices[deviceId] = new BtDeviceTrack(effectiveName, effectiveMac, isPaired, isConnected, isCandidate);

        if (!isCandidate) return;

        if (isPaired)
        {
            _hasPairedAirPods = true;
            if (!string.IsNullOrWhiteSpace(effectiveName))
                _cachedFriendlyName ??= effectiveName;
        }

        string trackKey = !string.IsNullOrEmpty(effectiveMac) ? effectiveMac : deviceId;

        if (wasConnected && prev?.MacHex != effectiveMac)
            _connectedBtMacs.Remove(prev?.MacHex ?? deviceId);

        if (isPaired && isConnected)
        {
            _connectedBtMacs.Add(trackKey);

            string? resolvedModel = null;
            if (!string.IsNullOrEmpty(effectiveMac))
                _pairedModelsByMac?.TryGetValue(effectiveMac, out resolvedModel);

            var displayName = !string.IsNullOrWhiteSpace(effectiveName)
                ? effectiveName
                : (_cachedFriendlyName ?? resolvedModel ?? "AirPods");
            var modelName = resolvedModel ?? _currentStatus?.ModelName ?? "AirPods";

            if (!_btEnumerationCompleted)
            {
                // 启动时设备已连着：静默播种连接态，不打扰用户弹卡
                _isConnected = true;
                _lastSeenUtc = nowUtc;
                _currentStatus = _currentStatus is not null
                    ? _currentStatus with { IsConnected = true, IsOsBluetoothConnected = true }
                    : new AirPodsStatus(
                        displayName, null, null, null,
                        false, false, false,
                        IsLidOpen: false,
                        IsConnected: true,
                        ModelName: modelName,
                        IsOsBluetoothConnected: true);
                return;
            }

            if (!wasConnected)
            {
                bool alreadyPoppedViaBleRecently =
                    _isConnected &&
                    _lastBlePopupUtc != DateTime.MinValue &&
                    (nowUtc - _lastBlePopupUtc) < TimeSpan.FromSeconds(5);

                _lastSeenUtc = nowUtc;
                if (IsWithinStartupSilentWindowLocked(nowUtc))
                {
                    var existing = _currentStatus;
                    var nextStatus = existing != null && string.Equals(existing.DeviceName, displayName, StringComparison.OrdinalIgnoreCase)
                        ? existing with { IsConnected = true, IsOsBluetoothConnected = true }
                        : new AirPodsStatus(
                            displayName, null, null, null,
                            false, false, false,
                            IsLidOpen: false,
                            IsConnected: true,
                            ModelName: modelName,
                            IsOsBluetoothConnected: true);

                    _isConnected = true;
                    _currentStatus = nextStatus;
                    connectStatus = nextStatus;
                    invokeStatusOnly = true;
                }
                else if (!alreadyPoppedViaBleRecently)
                {
                    _lastSystemPopupUtc = nowUtc;
                    var existing = _currentStatus;
                    var nextStatus = existing != null && string.Equals(existing.DeviceName, displayName, StringComparison.OrdinalIgnoreCase)
                        ? existing with { IsConnected = true, IsOsBluetoothConnected = true }
                        : new AirPodsStatus(
                            displayName, null, null, null,
                            false, false, false,
                            IsLidOpen: false,
                            IsConnected: true,
                            ModelName: modelName,
                            IsOsBluetoothConnected: true);

                    _isConnected = true;
                    _currentStatus = nextStatus;
                    connectStatus = nextStatus;
                    invokeConnect = true;
                }
                else if (_currentStatus is { IsOsBluetoothConnected: false } existingBle)
                {
                    var synced = existingBle with { IsOsBluetoothConnected = true };
                    _currentStatus = synced;
                    connectStatus = synced;
                    invokeStatusOnly = true;
                }
            }
        }
        else if (wasConnected)
        {
            _connectedBtMacs.Remove(trackKey);
            if (_connectedBtMacs.Count == 0 && _isConnected)
            {
                _isConnected = false;
                _currentStatus = null;
                ResetAddressTrackingLocked();
                _lastLidCounter = -1;
                _lastPoppedLidCounter = -1;
                _lastPoppedModel = null;
                ResetDebounceState();
                invokeDisconnect = true;
                Diag.Log("[AirPods] 系统经典蓝牙已断开。");
            }
        }
    }

    private void RemoveSystemBtDeviceLocked(string deviceId, out bool invokeDisconnect)
    {
        invokeDisconnect = false;
        if (!_btDevices.Remove(deviceId, out var prev)) return;

        string trackKey = !string.IsNullOrEmpty(prev.MacHex) ? prev.MacHex : deviceId;
        _connectedBtMacs.Remove(trackKey);

        if (prev.IsAirPodsCandidate && prev.IsConnected && _connectedBtMacs.Count == 0 && _isConnected)
        {
            _isConnected = false;
            _currentStatus = null;
            ResetAddressTrackingLocked();
            _lastLidCounter = -1;
            _lastPoppedLidCounter = -1;
            _lastPoppedModel = null;
            ResetDebounceState();
            invokeDisconnect = true;
            Diag.Log("[AirPods] 系统已配对蓝牙设备移除，重置连接状态。");
        }
    }

    private void OnBtDeviceAdded(DeviceWatcher sender, DeviceInformation args)
    {
        if (!ReferenceEquals(sender, _btWatcher)) return;

        var now = DateTime.UtcNow;
        var macHex = ExtractMacHex(args.Id, args.Properties);
        bool hasPairedProp = TryReadBoolProperty(args.Properties, "System.Devices.Aep.IsPaired", out bool isPairedProp);
        bool hasConnectedProp = TryReadBoolProperty(args.Properties, "System.Devices.Aep.IsConnected", out bool isConnectedProp);

        bool invokeConnect;
        bool invokeStatusOnly;
        bool invokeDisconnect;
        AirPodsStatus? connectStatus;
        bool shouldForceRefresh = false;

        lock (_lock)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(sender, _btWatcher)) return;
            ApplySystemBtSnapshotLocked(
                args.Id,
                args.Name,
                macHex,
                true,
                hasPairedProp ? isPairedProp : true,
                hasConnectedProp,
                isConnectedProp,
                now,
                out invokeConnect,
                out invokeStatusOnly,
                out invokeDisconnect,
                out connectStatus);

            if (_btEnumerationCompleted &&
                _btDevices.TryGetValue(args.Id, out var addedTrack) &&
                (!addedTrack.IsAirPodsCandidate ||
                 (!string.IsNullOrEmpty(addedTrack.MacHex) &&
                  (_pairedModelsByMac is null || !_pairedModelsByMac.ContainsKey(addedTrack.MacHex)))))
            {
                shouldForceRefresh = true;
            }
        }

        ReconcileBle();
        if (shouldForceRefresh)
        {
            TriggerPairedDeviceRefreshIfDue(now, force: true);
        }

        if (invokeConnect && connectStatus is not null)
        {
            Diag.Log($"[AirPods] 系统蓝牙配对/连接秒弹: {connectStatus.DeviceName}");
            SafeInvoke(LidOpenedOrConnected, connectStatus, nameof(LidOpenedOrConnected));
            SafeInvoke(StatusChanged, connectStatus, nameof(StatusChanged));
        }
        else if (invokeStatusOnly && connectStatus is not null)
        {
            SafeInvoke(StatusChanged, connectStatus, nameof(StatusChanged));
        }
        else if (invokeDisconnect)
        {
            SafeInvoke(Disconnected, nameof(Disconnected));
        }
    }

    private void OnBtDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (!ReferenceEquals(sender, _btWatcher)) return;

        var now = DateTime.UtcNow;
        var macHex = ExtractMacHex(args.Id, args.Properties);
        bool hasPairedProp = TryReadBoolProperty(args.Properties, "System.Devices.Aep.IsPaired", out bool isPairedProp);
        bool hasConnectedProp = TryReadBoolProperty(args.Properties, "System.Devices.Aep.IsConnected", out bool isConnectedProp);
        string? updatedName = args.Properties.TryGetValue("System.ItemNameDisplay", out var nameObj) && nameObj is string s
            ? s
            : null;

        bool invokeConnect;
        bool invokeStatusOnly;
        bool invokeDisconnect;
        AirPodsStatus? connectStatus;
        bool shouldForceRefresh = false;

        lock (_lock)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(sender, _btWatcher)) return;
            ApplySystemBtSnapshotLocked(
                args.Id,
                updatedName,
                macHex,
                hasPairedProp,
                isPairedProp,
                hasConnectedProp,
                isConnectedProp,
                now,
                out invokeConnect,
                out invokeStatusOnly,
                out invokeDisconnect,
                out connectStatus);

            if (_btEnumerationCompleted &&
                hasConnectedProp &&
                isConnectedProp &&
                _btDevices.TryGetValue(args.Id, out var track) &&
                (!track.IsAirPodsCandidate ||
                 (!string.IsNullOrEmpty(track.MacHex) &&
                  (_pairedModelsByMac is null || !_pairedModelsByMac.ContainsKey(track.MacHex)))))
            {
                shouldForceRefresh = true;
            }
        }

        ReconcileBle();
        if (shouldForceRefresh)
        {
            TriggerPairedDeviceRefreshIfDue(now, force: true);
        }

        if (invokeConnect && connectStatus is not null)
        {
            Diag.Log($"[AirPods] 系统蓝牙连接秒弹: {connectStatus.DeviceName}");
            SafeInvoke(LidOpenedOrConnected, connectStatus, nameof(LidOpenedOrConnected));
            SafeInvoke(StatusChanged, connectStatus, nameof(StatusChanged));
        }
        else if (invokeStatusOnly && connectStatus is not null)
        {
            SafeInvoke(StatusChanged, connectStatus, nameof(StatusChanged));
        }
        else if (invokeDisconnect)
        {
            SafeInvoke(Disconnected, nameof(Disconnected));
        }
    }

    private void OnBtDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (!ReferenceEquals(sender, _btWatcher)) return;

        bool invokeDisconnect;
        lock (_lock)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(sender, _btWatcher)) return;
            RemoveSystemBtDeviceLocked(args.Id, out invokeDisconnect);
        }

        ReconcileBle();
        if (invokeDisconnect)
        {
            SafeInvoke(Disconnected, nameof(Disconnected));
        }
    }

    private void OnBtEnumerationCompleted(DeviceWatcher sender, object args)
    {
        if (!ReferenceEquals(sender, _btWatcher)) return;

        lock (_lock)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(sender, _btWatcher)) return;
            _btEnumerationCompleted = true;
        }

        TriggerPairedDeviceRefreshIfDue(DateTime.UtcNow, force: true);
    }

    private void OnBtWatcherStopped(DeviceWatcher sender, object args)
    {
        bool notify;
        lock (_lifecycleLock)
        {
            if (!ReferenceEquals(sender, _btWatcher)) return;
            notify = IsConnected;
            bool wasHealthy = _btWatcherStartedUtc != DateTime.MinValue &&
                DateTime.UtcNow - _btWatcherStartedUtc >= WatcherHealthyRunDuration;
            Shutdown_Locked();
            if (wasHealthy) _restartAttempt = 0;
            ScheduleWatcherRestart_Locked();
        }
        Diag.Log("[AirPods] 经典蓝牙 Watcher 意外停止，已安排退避恢复。");
        if (notify) SafeInvoke(Disconnected, nameof(Disconnected));
    }

    private async Task TryResolvePairedDeviceNameAsync(CancellationToken token)
    {
        try
        {
            var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            token.ThrowIfCancellationRequested();
            var devices = await DeviceInformation.FindAllAsync(selector).AsTask(token);

            bool hasPaired = false;
            string? firstFriendlyName = null;
            var byModel = new Dictionary<string, string>(StringComparer.Ordinal);
            var modelsByMac = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pairedByMac = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var appleMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var dev in devices)
            {
                var mac = ExtractMacHexFromBluetoothDeviceId(dev.Id);
                if (!string.IsNullOrEmpty(mac) && !string.IsNullOrWhiteSpace(dev.Name))
                {
                    pairedByMac[mac] = dev.Name;
                }

                if (IsAirPodsName(dev.Name))
                {
                    hasPaired = true;
                    firstFriendlyName ??= dev.Name;
                    if (!string.IsNullOrEmpty(mac)) appleMacs.Add(mac);
                }
            }

            // 扩展检测：通过 Windows PnP Apple VID (0x004C) + 已知耳机 PID / AAP Server UUID 识别改名后的已配对 AirPods/Beats
            try
            {
                const string appleVidAqs = "System.Devices.DeviceInstanceId:~~\"VID&0001004C\" OR System.Devices.DeviceInstanceId:~~\"VID&0002004C\"";
                var pnpDevices = await DeviceInformation.FindAllAsync(
                    appleVidAqs,
                    Array.Empty<string>(),
                    DeviceInformationKind.Device).AsTask(token);

                foreach (var pnp in pnpDevices)
                {
                    string? modelName = null;
                    var pidMatch = PnpPidRegex.Match(pnp.Id);
                    if (pidMatch.Success &&
                        ushort.TryParse(pidMatch.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort pid))
                    {
                        modelName = AppleBleParser.ResolveModelName(pid);
                    }

                    bool isAapServer = pnp.Id.Contains(AppleAapServerUuid, StringComparison.OrdinalIgnoreCase);
                    if (modelName == null && !isAapServer) continue;

                    var mac = ExtractMacHexFromPnpInstanceId(pnp.Id);
                    if (string.IsNullOrEmpty(mac) || !pairedByMac.TryGetValue(mac, out var friendlyName))
                        continue;

                    hasPaired = true;
                    firstFriendlyName ??= friendlyName;
                    appleMacs.Add(mac);
                    if (modelName != null)
                    {
                        if (!byModel.ContainsKey(modelName))
                            byModel[modelName] = friendlyName;
                        if (!modelsByMac.ContainsKey(mac))
                            modelsByMac[mac] = modelName;
                    }
                }
            }
            catch
            {
                // PnP 扩展查询不可用时保持基础名称匹配结果
            }

            bool invokeConnect = false;
            bool invokeStatusOnly = false;
            AirPodsStatus? connectStatus = null;
            var now = DateTime.UtcNow;

            lock (_lock)
            {
                if (_disposed || !_isRunning || _pairedQuery?.Token != token) return;
                _hasPairedAirPods = hasPaired || appleMacs.Count > 0;
                _pairedPnpResolved = true;
                _cachedFriendlyName = firstFriendlyName;
                _pairedNamesByModel = byModel.Count > 0 ? byModel : null;
                _pairedModelsByMac = modelsByMac.Count > 0 ? modelsByMac : null;
                foreach (var m in appleMacs)
                    _knownAppleAudioMacs.Add(m);

                // 若当前仍是系统蓝牙占位快照（ModelName="AirPods"），立即补齐刚解析出的精确型号
                if (_connectedBtMacs.Count > 0
                    && _currentStatus is { LeftPct: null, RightPct: null, CasePct: null } placeholder
                    && string.Equals(placeholder.ModelName, "AirPods", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var mac in _connectedBtMacs)
                    {
                        if (modelsByMac.TryGetValue(mac, out var resolvedModel) && !string.IsNullOrWhiteSpace(resolvedModel))
                        {
                            _currentStatus = placeholder with { ModelName = resolvedModel };
                            break;
                        }
                    }
                }

                // 若 PnP 刚刚解析出本机已连耳机的精确型号，而启动竞态窗口内先锁到了旁人的异型号广播，立刻回滚纠偏
                if (TryRollbackMismatchedStatusLocked(pairedByMac, modelsByMac, byModel, firstFriendlyName, out var correctedStatus))
                {
                    connectStatus = correctedStatus;
                    invokeStatusOnly = true;
                }

                // 若刚才有一个"改了名的耳机"通过系统蓝牙新连上且当时尚未认出是 Apple 耳机，现在补认后立刻秒弹
                if (appleMacs.Count > 0)
                {
                    foreach (var kv in _btDevices.ToArray())
                    {
                        var track = kv.Value;
                        if (track.IsAirPodsCandidate || string.IsNullOrEmpty(track.MacHex) || !appleMacs.Contains(track.MacHex))
                            continue;

                        _btDevices[kv.Key] = track with { IsAirPodsCandidate = true };
                        if (!track.IsPaired || !track.IsConnected) continue;

                        _connectedBtMacs.Add(track.MacHex);
                        if (!_btEnumerationCompleted)
                        {
                            _isConnected = true;
                            _lastSeenUtc = now;
                            modelsByMac.TryGetValue(track.MacHex, out var mName);
                            _currentStatus = _currentStatus is not null
                                ? _currentStatus with { IsConnected = true, IsOsBluetoothConnected = true }
                                : new AirPodsStatus(
                                    track.Name, null, null, null,
                                    false, false, false,
                                    IsLidOpen: false,
                                    IsConnected: true,
                                    ModelName: mName ?? "AirPods",
                                    IsOsBluetoothConnected: true);
                        }
                        else if (!_isConnected)
                        {
                            _lastSeenUtc = now;
                            modelsByMac.TryGetValue(track.MacHex, out var mName);
                            connectStatus = new AirPodsStatus(
                                track.Name, null, null, null,
                                false, false, false,
                                IsLidOpen: false,
                                IsConnected: true,
                                ModelName: mName ?? "AirPods",
                                IsOsBluetoothConnected: true);
                            _isConnected = true;
                            _currentStatus = connectStatus;
                            if (IsWithinStartupSilentWindowLocked(now))
                            {
                                invokeStatusOnly = true;
                            }
                            else
                            {
                                _lastSystemPopupUtc = now;
                                invokeConnect = true;
                            }
                        }
                        else if (_currentStatus is { IsOsBluetoothConnected: false } existingBle)
                        {
                            var synced = existingBle with { IsOsBluetoothConnected = true };
                            _currentStatus = synced;
                            connectStatus = synced;
                            invokeStatusOnly = true;
                        }
                    }
                }
            }

            if (token.IsCancellationRequested) return;
            ReconcileBle();
            if (invokeConnect && connectStatus is not null)
            {
                SafeInvoke(LidOpenedOrConnected, connectStatus, nameof(LidOpenedOrConnected));
                SafeInvoke(StatusChanged, connectStatus, nameof(StatusChanged));
            }
            else if (invokeStatusOnly && connectStatus is not null)
            {
                SafeInvoke(StatusChanged, connectStatus, nameof(StatusChanged));
            }
        }
        catch
        {
            // 无配对权限或系统未就绪时标记本轮解析结束，避免已连耳机永久阻塞
            lock (_lock)
            {
                if (!_disposed && _isRunning && _pairedQuery?.Token == token) _pairedPnpResolved = true;
            }
        }
    }

    private bool TryRollbackMismatchedStatusLocked(
        IReadOnlyDictionary<string, string> pairedByMac,
        IReadOnlyDictionary<string, string> modelsByMac,
        IReadOnlyDictionary<string, string> byModel,
        string? firstFriendlyName,
        out AirPodsStatus? correctedStatus)
    {
        correctedStatus = null;
        if (_connectedBtMacs.Count == 0 || _currentStatus is null || !HasConnectedModelMismatchLocked(_currentStatus.ModelName))
            return false;

        string? matchedMac = null;
        string? realModel = null;
        foreach (var mac in _connectedBtMacs)
        {
            if (modelsByMac.TryGetValue(mac, out realModel) && !string.IsNullOrWhiteSpace(realModel))
            {
                matchedMac = mac;
                break;
            }
        }

        string? resolvedName = null;
        if (!string.IsNullOrEmpty(matchedMac)
            && pairedByMac.TryGetValue(matchedMac, out var pairedFriendly)
            && !string.IsNullOrWhiteSpace(pairedFriendly))
        {
            resolvedName = pairedFriendly;
        }

        if (string.IsNullOrWhiteSpace(resolvedName) && !string.IsNullOrEmpty(matchedMac))
        {
            foreach (var track in _btDevices.Values)
            {
                if (string.Equals(track.MacHex, matchedMac, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(track.Name))
                {
                    resolvedName = track.Name;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(resolvedName)
            && !string.IsNullOrWhiteSpace(realModel)
            && byModel.TryGetValue(realModel, out var modelFriendly)
            && !string.IsNullOrWhiteSpace(modelFriendly))
        {
            resolvedName = modelFriendly;
        }

        var effectiveModel = realModel ?? "AirPods";
        var effectiveName = !string.IsNullOrWhiteSpace(resolvedName)
            ? resolvedName
            : (realModel ?? firstFriendlyName ?? "AirPods");

        ResetAddressTrackingLocked();
        ResetDebounceState();

        var corrected = new AirPodsStatus(
            effectiveName, null, null, null,
            false, false, false,
            IsLidOpen: false,
            IsConnected: true,
            ModelName: effectiveModel,
            IsOsBluetoothConnected: true);
        _currentStatus = corrected;
        correctedStatus = corrected;
        return true;
    }

    internal void ApplyPairedPnpResolutionForTest(
        IReadOnlyDictionary<string, string> pairedByMac,
        IReadOnlyDictionary<string, string> modelsByMac,
        IReadOnlyDictionary<string, string> byModel,
        string? firstFriendlyName = null)
    {
        AirPodsStatus? corrected = null;
        lock (_lock)
        {
            if (_disposed) return;
            _hasPairedAirPods = pairedByMac.Count > 0 || modelsByMac.Count > 0;
            _pairedPnpResolved = true;
            _cachedFriendlyName = firstFriendlyName;
            _pairedNamesByModel = byModel.Count > 0
                ? new Dictionary<string, string>(byModel, StringComparer.Ordinal)
                : null;
            _pairedModelsByMac = modelsByMac.Count > 0
                ? new Dictionary<string, string>(modelsByMac, StringComparer.OrdinalIgnoreCase)
                : null;
            foreach (var mac in modelsByMac.Keys)
                _knownAppleAudioMacs.Add(mac);

            _ = TryRollbackMismatchedStatusLocked(pairedByMac, modelsByMac, byModel, firstFriendlyName, out corrected);
        }

        if (corrected is not null)
            SafeInvoke(StatusChanged, corrected, nameof(StatusChanged));
    }

    private static string? ExtractMacHexFromBluetoothDeviceId(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        int dash = deviceId.LastIndexOf('-');
        if (dash < 0 || dash + 1 >= deviceId.Length) return null;

        var raw = deviceId[(dash + 1)..].Replace(":", "", StringComparison.Ordinal);
        return raw.Length == 12 ? raw : null;
    }

    private static string? ExtractMacHexFromPnpInstanceId(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return null;
        int slash = instanceId.LastIndexOf('\\');
        var tail = slash >= 0 ? instanceId[(slash + 1)..] : instanceId;
        var match = PnpMacRegex.Match(tail);
        return match.Success ? match.Groups[1].Value : null;
    }

    private void CleanupBtWatcher_Locked()
    {
        var btWatcher = _btWatcher;
        _btWatcher = null;
        _btWatcherStartedUtc = DateTime.MinValue;
        if (btWatcher is not null)
        {
            try
            {
                btWatcher.Added -= OnBtDeviceAdded;
                btWatcher.Updated -= OnBtDeviceUpdated;
                btWatcher.Removed -= OnBtDeviceRemoved;
                btWatcher.EnumerationCompleted -= OnBtEnumerationCompleted;
                btWatcher.Stopped -= OnBtWatcherStopped;
                if (btWatcher.Status == DeviceWatcherStatus.Started ||
                    btWatcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                {
                    btWatcher.Stop();
                }
            }
            catch (Exception ex)
            {
                Diag.Log($"[AirPods] 解除 BT Watcher 事件异常: {ex.Message}");
            }
        }
    }

    private void StopBle_Locked()
    {
        var watcher = _watcher;
        _watcher = null; // 每一代使用新实例，先失效旧回调再解绑、停机
        _watcherStartedUtc = DateTime.MinValue;
        if (watcher is null) return;
        try
        {
            watcher.Received -= OnAdvertisementReceived;
            watcher.Stopped -= OnWatcherStopped;
            if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
                watcher.Stop();
        }
        catch (Exception ex)
        {
            Diag.Log($"[AirPods] 停止 BLE 监听失败: {ex.Message}");
        }
    }

    private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        lock (_lifecycleLock)
        {
            if (!ReferenceEquals(sender, _watcher)) return;
            bool wasHealthy = _watcherStartedUtc != DateTime.MinValue &&
                DateTime.UtcNow - _watcherStartedUtc >= WatcherHealthyRunDuration;
            StopBle_Locked();
            if (!IsRunning || !IsOsBluetoothConnected) return;
            if (wasHealthy) _restartAttempt = 0;
            ScheduleWatcherRestart_Locked();
        }
        Diag.Log($"[AirPods] BLE Watcher 停止，错误码: {args.Error}");
    }

    /// <summary>按退避间隔安排一次自动重启，调用方需持有 _lifecycleLock。</summary>
    private void ScheduleWatcherRestart_Locked()
    {
        if (_disposed) return;

        CancelWatcherRestart_Locked();
        var delay = WatcherRestartBackoff[Math.Min(_restartAttempt, WatcherRestartBackoff.Length - 1)];
        if (_restartAttempt < int.MaxValue) _restartAttempt++;
        int generation = _restartGeneration;
        try
        {
            _restartTimer = new System.Threading.Timer(
                _ => OnWatcherRestartTimer(generation),
                null,
                delay,
                Timeout.InfiniteTimeSpan);
            Diag.Log($"[AirPods] 将在 {delay.TotalSeconds:0} 秒后尝试恢复监听（第 {_restartAttempt} 次）。");
        }
        catch (Exception ex)
        {
            _restartTimer = null;
            Diag.Log($"[AirPods] 安排监听重启失败: {ex.Message}");
        }
    }

    /// <summary>取消待执行的自动重启并使已排队的回调失效，调用方需持有 _lifecycleLock。</summary>
    private void CancelWatcherRestart_Locked()
    {
        unchecked { _restartGeneration++; }
        var timer = _restartTimer;
        _restartTimer = null;
        try
        {
            timer?.Dispose();
        }
        catch (Exception ex)
        {
            Diag.Log($"[AirPods] 释放重启定时器异常: {ex.Message}");
        }
    }

    internal static bool IsCurrentRetry(bool disposed, int generation, int currentGeneration, bool pending)
        => !disposed && generation == currentGeneration && pending;

    private void OnWatcherRestartTimer(int generation)
    {
        lock (_lifecycleLock)
        {
            if (!IsCurrentRetry(_disposed, generation, _restartGeneration, _restartTimer != null)) return;
            CancelWatcherRestart_Locked();
            if (IsRunning) ReconcileBle();
            else StartCore_Locked();
        }
    }

    private static void SafeInvoke(Action? handler, string eventName)
    {
        if (handler is null) return;
        foreach (Action subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber();
            }
            catch (Exception ex)
            {
                Diag.Log($"[AirPods] {eventName} 订阅者异常: {ex}");
            }
        }
    }

    private static void SafeInvoke(Action<AirPodsStatus>? handler, AirPodsStatus status, string eventName)
    {
        if (handler is null) return;
        foreach (Action<AirPodsStatus> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(status);
            }
            catch (Exception ex)
            {
                Diag.Log($"[AirPods] {eventName} 订阅者异常: {ex}");
            }
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            lock (_lock)
            {
                _disposed = true;
            }
            Stop();
        }
    }
}
