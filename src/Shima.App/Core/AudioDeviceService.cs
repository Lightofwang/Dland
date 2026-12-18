using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Shima.Interop;

namespace Shima.Core;

/// <summary>
/// 当前音频输出端点与一键切换目标的状态快照。
/// </summary>
public sealed record AudioOutputState(
    string? CurrentId,
    string CurrentName,
    bool IsAirPodsActive,
    bool CanSwitch,
    string? TargetId,
    string? TargetName,
    bool TargetIsAirPods,
    int OutputLatencyMs = 0,
    string? LatencyProfileLabel = null,
    AudioTransportKind Transport = AudioTransportKind.WiredOrBuiltIn);

/// <summary>
/// 零依赖 CoreAudio 输出端点切换服务（Built-in Speaker &lt;-&gt; AirPods / 耳机）与实时麦克风占用检测器。
/// 所有 COM 访问均在 MTA 安全路径执行，所有中间接口在 finally 中显式释放以杜绝长期运行泄漏。
/// </summary>
public sealed class AudioDeviceService : IDisposable
{
    // Windows SDK mmdeviceapi.h: EndpointFormFactor / PKEY_AudioEndpoint_FormFactor。
    public enum EndpointFormFactor : uint
    {
        Speakers = 1,
        Headphones = 3,
        Headset = 5,
        DigitalAudioDisplayDevice = 9,
        Unknown = 10,
    }

    private static readonly AudioInterop.PropertyKey FormFactorKey = new()
    {
        fmtid = new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"),
        pid = 0,
    };

    internal sealed record AudioEndpointInfo(
        string Id,
        string FriendlyName,
        EndpointFormFactor FormFactor = EndpointFormFactor.Unknown,
        string? EnumeratorName = null,
        string? DeviceInstanceId = null);

    private static readonly AudioOutputState EmptyOutput = new(
        CurrentId: null,
        CurrentName: "",
        IsAirPodsActive: false,
        CanSwitch: false,
        TargetId: null,
        TargetName: null,
        TargetIsAirPods: false);

    // 麦克风会话轮询：隐私气泡另有 ConsentStore 注册表变更通知兜底即时性；
    // 端点通知已挂载且无麦克风占用时退避至 5s（60s 做一次防漏全刷新），麦克风占用期间切回 2s 快速侦测结束。
    private static readonly TimeSpan MicPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan IdleMicPollInterval = TimeSpan.FromSeconds(5);

    internal struct RefreshDeadline
    {
        private long _nextMs;

        public bool TakeIfDue(long nowMs, bool registered)
        {
            if (_nextMs != 0 && nowMs < _nextMs) return false;
            _nextMs = nowMs + (registered ? 60_000 : 6_000);
            return true;
        }
    }

    private const int RefreshModeNone = 0;
    private const int RefreshModeMicOnly = 1;
    private const int RefreshModeFull = 2;

    private readonly AirPodsService? _airPods;
    private readonly Func<(bool Success, string? SwitchedToName, AudioOutputState? UpdatedOutput)>? _toggleOutputOverride;
    private readonly Func<int?, bool?, MusicVolumeState>? _volumeOverride;
    private readonly object _lifecycleLock = new();
    private readonly object _stateLock = new();
    private readonly object _switchGate = new();

    private AudioOutputState _currentOutput = EmptyOutput;
    private bool _isMicrophoneInUse;
    private string? _lastKnownAirPodsName;
    private string? _lastKnownAirPodsModelName;
    private HashSet<string>? _knownActiveEndpointIds;

    private AudioInterop.IMMDeviceEnumerator? _notifyEnumerator;
    private EndpointNotificationClient? _notificationClient;
    private System.Threading.Timer? _pollTimer;

    private bool _running;
    private bool _disposed;
    private long _generation;
    private int _refreshRunning;
    private int _pendingRefreshMode;
    private RefreshDeadline _refreshDeadline;
    private TimeSpan _currentPollInterval = MicPollInterval;

    public AudioDeviceService(AirPodsService? airPods = null)
    {
        _airPods = airPods;
    }

    internal AudioDeviceService(
        Func<(bool Success, string? SwitchedToName, AudioOutputState? UpdatedOutput)> toggleOutputOverride,
        AudioOutputState? initialOutput = null,
        AirPodsService? airPods = null,
        Func<int?, bool?, MusicVolumeState>? volumeOverride = null)
    {
        _airPods = airPods;
        _volumeOverride = volumeOverride;
        _toggleOutputOverride = toggleOutputOverride ?? throw new ArgumentNullException(nameof(toggleOutputOverride));
        if (initialOutput is not null)
            _currentOutput = initialOutput;
    }

    // 合成端点即使未提供音量模拟器，也绝不回退到真实设备。
    internal MusicVolumeService? CreateMusicVolume() =>
        _toggleOutputOverride is not null && _volumeOverride is null ? null : new(_volumeOverride);

    public AudioOutputState CurrentOutput
    {
        get
        {
            lock (_stateLock) return _currentOutput;
        }
    }

    public bool IsMicrophoneInUse
    {
        get
        {
            lock (_stateLock) return _isMicrophoneInUse;
        }
    }

    public event Action<AudioOutputState>? OutputChanged;

    public event Action<bool>? MicrophoneInUseChanged;

    public void Start()
    {
        long generation;
        lock (_lifecycleLock)
        {
            if (_disposed || _running) return;

            _running = true;
            generation = ++_generation;
            Interlocked.Exchange(ref _pendingRefreshMode, RefreshModeNone);

            if (_airPods is not null)
            {
                (_lastKnownAirPodsName, _lastKnownAirPodsModelName) = GetConnectedAirPodsInfo();
                _airPods.StatusChanged += OnAirPodsStatusChanged;
                _airPods.LidOpenedOrConnected += OnAirPodsStatusChanged;
                _airPods.Disconnected += OnAirPodsDisconnected;
            }
        }

        ResetKnownActiveEndpoints();

        // 在线程池（MTA）上异步注册 CoreAudio 端点通知回调并完成首轮状态快照，
        // 不阻塞调用方（启动时为 UI 线程）；首轮快照通过 OutputChanged / MicrophoneInUseChanged 事件送达
        _ = Task.Run(() =>
        {
            AudioInterop.IMMDeviceEnumerator? enumerator = null;
            EndpointNotificationClient? client = null;
            bool registered = false;

            try
            {
                enumerator = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
                client = new EndpointNotificationClient(this, generation);
                if (enumerator.RegisterEndpointNotificationCallback(client) == 0)
                {
                    registered = true;
                }
            }
            catch (Exception ex)
            {
                Diag.Log($"[AudioDevice] 注册端点通知失败: 0x{ex.HResult:X8}");
            }

            lock (_lifecycleLock)
            {
                if (_disposed || !_running || _generation != generation)
                {
                    // Start 期间已收到 Stop/Dispose，立即清理刚创建的 COM 对象
                    ReleaseNotificationRegistration(enumerator, registered ? client : null);
                    return;
                }

                if (registered)
                {
                    _notifyEnumerator = enumerator;
                    _notificationClient = client;
                }
                else
                {
                    ReleaseNotificationRegistration(enumerator, null);
                }

                var initialPollInterval = registered ? IdleMicPollInterval : MicPollInterval;
                _currentPollInterval = initialPollInterval;
                _refreshDeadline = default;
                _refreshDeadline.TakeIfDue(Environment.TickCount64, registered);
                _pollTimer = new System.Threading.Timer(
                    OnPollTimerTick,
                    generation,
                    initialPollInterval,
                    initialPollInterval);
            }

            // 首轮完整快照（受 generation 保护，Stop/Dispose 后自动跳过）
            ScheduleRefresh(generation, fullRefresh: true);
        });
    }

    public void Stop()
    {
        AudioInterop.IMMDeviceEnumerator? enumerator = null;
        EndpointNotificationClient? client = null;
        System.Threading.Timer? timer = null;

        bool alreadyStopped = false;
        lock (_lifecycleLock)
        {
            if (!_running && _pollTimer is null && _notifyEnumerator is null && _notificationClient is null)
            {
                alreadyStopped = true;
            }
            else
            {
                _running = false;
                _generation++;
                Interlocked.Exchange(ref _pendingRefreshMode, RefreshModeNone);

                if (_airPods is not null)
                {
                    _airPods.StatusChanged -= OnAirPodsStatusChanged;
                    _airPods.LidOpenedOrConnected -= OnAirPodsStatusChanged;
                    _airPods.Disconnected -= OnAirPodsDisconnected;
                }

                timer = _pollTimer;
                _pollTimer = null;

                enumerator = _notifyEnumerator;
                _notifyEnumerator = null;

                client = _notificationClient;
                _notificationClient = null;
            }
        }

        if (alreadyStopped)
        {
            ResetKnownActiveEndpoints();
            return;
        }

        try { timer?.Dispose(); } catch { }
        ResetKnownActiveEndpoints();

        if (enumerator is not null)
        {
            RunOnMta(() => ReleaseNotificationRegistration(enumerator, client));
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

    public void RefreshNow()
    {
        if (IsDisposed()) return;

        var (output, micInUse) = RunOnMta(QuerySnapshotCore);
        ApplySnapshot(output, micInUse);
    }

    public bool TryToggleOutput(out string? switchedToName)
    {
        switchedToName = null;
        if (IsDisposed()) return false;

        var result = RunOnMta(ExecuteToggleOutput);
        var finalized = FinalizeToggleResult(result);
        switchedToName = finalized.SwitchedToName;
        return finalized.Success;
    }

    /// <summary>
    /// 异步切换默认音频输出端点：COM 枚举与 IPolicyConfig 调用全程在 MTA 线程执行，
    /// 绝不在 STA/UI 调用线程上同步等待，切换完成后更新状态并触发 <see cref="OutputChanged"/>。
    /// </summary>
    public async Task<(bool Success, string? SwitchedToName)> TryToggleOutputAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (IsDisposed()) return (false, null);

        var result = await RunOnMtaAsync(ExecuteToggleOutput, ct).ConfigureAwait(false);
        var finalized = FinalizeToggleResult(result);
        ct.ThrowIfCancellationRequested();
        return finalized;
    }

    private bool IsDisposed()
    {
        lock (_lifecycleLock)
        {
            return _disposed;
        }
    }

    private (bool Success, string? SwitchedToName, AudioOutputState? UpdatedOutput) ExecuteToggleOutput()
        => _toggleOutputOverride is not null ? _toggleOutputOverride() : ToggleOutputCore();

    private (bool Success, string? SwitchedToName) FinalizeToggleResult(
        (bool Success, string? SwitchedToName, AudioOutputState? UpdatedOutput) result)
    {
        if (IsDisposed()) return (false, null);

        if (result.UpdatedOutput is not null)
        {
            ApplyOutputState(result.UpdatedOutput);
        }

        return result.Success
            ? (true, result.SwitchedToName)
            : (false, null);
    }

    /// <summary>
    /// 纯函数端点分类与切换目标选择（无 COM 依赖，供单测直接覆盖所有边界场景）。
    /// </summary>
    internal static AudioOutputState SelectOutputState(
        IReadOnlyList<AudioEndpointInfo> endpoints,
        string? currentDefaultId,
        string? knownAirPodsName = null,
        string? knownAirPodsModelName = null)
    {
        if (endpoints is null || endpoints.Count == 0)
            return EmptyOutput;

        AudioEndpointInfo? current = null;
        if (!string.IsNullOrWhiteSpace(currentDefaultId))
        {
            for (int i = 0; i < endpoints.Count; i++)
            {
                if (string.Equals(endpoints[i].Id, currentDefaultId, StringComparison.OrdinalIgnoreCase))
                {
                    current = endpoints[i];
                    break;
                }
            }
        }

        // 默认端点消失或读取失败时不能假设枚举到的第一项就是默认值。
        if (current is null) return EmptyOutput;
        bool isCurrentAirPods = IsHeadphone(current, knownAirPodsName);
        var effectiveKnownModel = ResolveKnownAirPodsModelForEndpoint(current, knownAirPodsName, knownAirPodsModelName);
        var latencyProfile = AudioLatencyProfiles.Resolve(
            current.FriendlyName,
            current.FormFactor,
            current.EnumeratorName,
            current.DeviceInstanceId,
            effectiveKnownModel);

        if (endpoints.Count < 2)
        {
            return new AudioOutputState(
                CurrentId: current.Id,
                CurrentName: current.FriendlyName,
                IsAirPodsActive: isCurrentAirPods,
                CanSwitch: false,
                TargetId: null,
                TargetName: null,
                TargetIsAirPods: false,
                OutputLatencyMs: latencyProfile.LatencyMs,
                LatencyProfileLabel: latencyProfile.ProfileLabel,
                Transport: latencyProfile.Transport);
        }

        AudioEndpointInfo? target = isCurrentAirPods
            ? SelectTargetFromAirPods(endpoints, current, knownAirPodsName)
            : SelectTargetFromSpeakerOrOther(endpoints, current, knownAirPodsName);

        if (target is null)
        {
            return new AudioOutputState(
                CurrentId: current.Id,
                CurrentName: current.FriendlyName,
                IsAirPodsActive: isCurrentAirPods,
                CanSwitch: false,
                TargetId: null,
                TargetName: null,
                TargetIsAirPods: false,
                OutputLatencyMs: latencyProfile.LatencyMs,
                LatencyProfileLabel: latencyProfile.ProfileLabel,
                Transport: latencyProfile.Transport);
        }

        return new AudioOutputState(
            CurrentId: current.Id,
            CurrentName: current.FriendlyName,
            IsAirPodsActive: isCurrentAirPods,
            CanSwitch: true,
            TargetId: target.Id,
            TargetName: target.FriendlyName,
            TargetIsAirPods: IsHeadphone(target, knownAirPodsName),
            OutputLatencyMs: latencyProfile.LatencyMs,
            LatencyProfileLabel: latencyProfile.ProfileLabel,
            Transport: latencyProfile.Transport);
    }

    private static string? ResolveKnownAirPodsModelForEndpoint(
        AudioEndpointInfo endpoint,
        string? knownAirPodsName,
        string? knownAirPodsModelName)
    {
        if (string.IsNullOrWhiteSpace(knownAirPodsModelName))
            return null;

        if (MatchesKnownAirPodsName(endpoint.FriendlyName, knownAirPodsName))
            return knownAirPodsModelName;

        if (AudioLatencyProfiles.TryExtractBluetoothVidPid(endpoint.DeviceInstanceId, out ushort vid, out _)
            && vid == AppleBleParser.AppleCompanyId)
        {
            return knownAirPodsModelName;
        }

        if (string.IsNullOrWhiteSpace(knownAirPodsName) && IsAirPodsBrand(endpoint.FriendlyName))
            return knownAirPodsModelName;

        return null;
    }

    internal static (IReadOnlyList<AudioEndpointInfo> Endpoints, string? DefaultId) EnumerateActiveRenderEndpoints()
    {
        return RunOnMta(EnumerateActiveRenderEndpointsCore);
    }

    /// <summary>
    /// 当检测到新连入的非 Hands-Free 耳机端点且当前默认输出并非耳机时，选出得分最高的自动切换目标。
    /// 首轮快照（previousActiveIds 为 null）仅用于建立基线，绝不抢切用户既有输出。
    /// </summary>
    internal static AudioEndpointInfo? SelectAutoSwitchHeadphone(
        IReadOnlySet<string>? previousActiveIds,
        IReadOnlyList<AudioEndpointInfo> endpoints,
        string? currentDefaultId,
        string? knownAirPodsName = null)
    {
        if (previousActiveIds is null
            || endpoints is null
            || endpoints.Count < 2
            || string.IsNullOrWhiteSpace(currentDefaultId))
        {
            return null;
        }

        AudioEndpointInfo? current = null;
        for (int i = 0; i < endpoints.Count; i++)
        {
            if (string.Equals(endpoints[i].Id, currentDefaultId, StringComparison.OrdinalIgnoreCase))
            {
                current = endpoints[i];
                break;
            }
        }

        if (current is null || IsHeadphone(current, knownAirPodsName))
            return null;

        AudioEndpointInfo? best = null;
        int bestScore = int.MinValue;
        for (int i = 0; i < endpoints.Count; i++)
        {
            var ep = endpoints[i];
            if (string.Equals(ep.Id, current.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            if (previousActiveIds.Contains(ep.Id))
                continue;

            if (!IsHeadphone(ep, knownAirPodsName) || IsHandsFreeEndpoint(ep))
                continue;

            int score = ScoreAirPodsCandidate(ep, knownAirPodsName);
            if (score > bestScore)
            {
                bestScore = score;
                best = ep;
            }
        }

        return best;
    }

    internal AudioOutputState ProcessRenderSnapshot(
        IReadOnlyList<AudioEndpointInfo> endpoints,
        string? defaultId,
        string? knownAirPodsName,
        Func<AudioOutputState, (bool Success, string? SwitchedToName, AudioOutputState UpdatedOutput)> switchOutput,
        string? knownAirPodsModelName = null)
    {
        var output = SelectOutputState(endpoints, defaultId, knownAirPodsName, knownAirPodsModelName);
        if (endpoints is null || endpoints.Count == 0 || string.IsNullOrWhiteSpace(output.CurrentId))
            return output;

        lock (_switchGate)
        {
            var previousIds = _knownActiveEndpointIds;
            var currentIds = new HashSet<string>(endpoints.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < endpoints.Count; i++)
                currentIds.Add(endpoints[i].Id);
            _knownActiveEndpointIds = currentIds;

            var autoTarget = SelectAutoSwitchHeadphone(previousIds, endpoints, output.CurrentId, knownAirPodsName);
            if (autoTarget is null)
                return output;

            var switchInitial = output with
            {
                CanSwitch = true,
                TargetId = autoTarget.Id,
                TargetName = autoTarget.FriendlyName,
                TargetIsAirPods = true,
            };
            var switched = switchOutput(switchInitial);
            if (switched.Success)
                Diag.Log("[AudioDevice] 检测到新连入耳机，已自动切换默认输出");
            return switched.UpdatedOutput;
        }
    }

    private void ResetKnownActiveEndpoints()
    {
        lock (_switchGate)
            _knownActiveEndpointIds = null;
    }

    private static AudioEndpointInfo? SelectTargetFromSpeakerOrOther(
        IReadOnlyList<AudioEndpointInfo> endpoints,
        AudioEndpointInfo current,
        string? knownAirPodsName)
    {
        // 第一优先级：存在任意 AirPods / 蓝牙耳机 / 耳机端点时，优先切到音质最高的非 Hands-Free Stereo 端点
        AudioEndpointInfo? bestHeadphone = null;
        int bestHeadphoneScore = int.MinValue;

        for (int i = 0; i < endpoints.Count; i++)
        {
            var ep = endpoints[i];
            if (string.Equals(ep.Id, current.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!IsHeadphone(ep, knownAirPodsName))
                continue;

            int score = ScoreAirPodsCandidate(ep, knownAirPodsName);
            if (score > bestHeadphoneScore)
            {
                bestHeadphoneScore = score;
                bestHeadphone = ep;
            }
        }

        if (bestHeadphone is not null)
            return bestHeadphone;

        // 兜底：当前未连 AirPods/耳机，但存在 >=2 个活跃输出端点时，切到最佳备选非 Hands-Free 输出
        AudioEndpointInfo? bestFallback = null;
        int bestFallbackScore = int.MinValue;
        bool currentIsBuiltIn = IsSpeaker(current, knownAirPodsName);

        for (int i = 0; i < endpoints.Count; i++)
        {
            var ep = endpoints[i];
            if (string.Equals(ep.Id, current.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            int score = 0;
            if (!IsHandsFreeEndpoint(ep)) score += 500;
            if (!currentIsBuiltIn && IsSpeaker(ep, knownAirPodsName))
                score += ScoreSpeakerCandidate(ep.FriendlyName);

            if (score > bestFallbackScore)
            {
                bestFallbackScore = score;
                bestFallback = ep;
            }
        }

        return bestFallback;
    }

    private static AudioEndpointInfo? SelectTargetFromAirPods(
        IReadOnlyList<AudioEndpointInfo> endpoints,
        AudioEndpointInfo current,
        string? knownAirPodsName)
    {
        // 从 AirPods / 耳机切回时，优先找非耳机类输出（且内置扬声器最高优先级），避免误切到同一耳机的 Hands-Free AG Audio
        AudioEndpointInfo? bestSpeaker = null;
        int bestSpeakerScore = int.MinValue;

        for (int i = 0; i < endpoints.Count; i++)
        {
            var ep = endpoints[i];
            if (string.Equals(ep.Id, current.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            if (IsHeadphone(ep, knownAirPodsName))
                continue;

            int score = IsSpeaker(ep, knownAirPodsName)
                ? 1000 + ScoreSpeakerCandidate(ep.FriendlyName)
                : 100;

            if (score > bestSpeakerScore)
            {
                bestSpeakerScore = score;
                bestSpeaker = ep;
            }
        }

        if (bestSpeaker is not null)
            return bestSpeaker;

        // 极端兜底：机器无扬声器/外接音频，仅存在多个耳机端点时，只允许切到非 Hands-Free 端点（拒绝把 Stereo 降级切向 Hands-Free）
        AudioEndpointInfo? bestAltHeadphone = null;
        int bestAltScore = int.MinValue;

        for (int i = 0; i < endpoints.Count; i++)
        {
            var ep = endpoints[i];
            if (string.Equals(ep.Id, current.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            if (IsHandsFreeEndpoint(ep))
                continue;

            int score = ScoreAirPodsCandidate(ep, knownAirPodsName);
            if (score > bestAltScore)
            {
                bestAltScore = score;
                bestAltHeadphone = ep;
            }
        }

        return bestAltHeadphone;
    }

    private static int ScoreAirPodsCandidate(AudioEndpointInfo endpoint, string? knownAirPodsName)
    {
        var name = endpoint.FriendlyName;
        int score = 0;
        if (!IsHandsFreeEndpoint(endpoint)) score += 1000;
        if (MatchesKnownAirPodsName(name, knownAirPodsName)) score += 300;
        if (IsAirPodsBrand(name)) score += 200;
        if (IsStereoProfile(name)) score += 50;
        return score;
    }

    private static int ScoreSpeakerCandidate(string name)
    {
        int score = 0;
        if (ContainsIgnoreCase(name, "Speaker") || ContainsIgnoreCase(name, "扬声器")) score += 200;
        if (ContainsIgnoreCase(name, "Surface")
            || ContainsIgnoreCase(name, "Realtek")
            || ContainsIgnoreCase(name, "Internal")
            || ContainsIgnoreCase(name, "内置"))
        {
            score += 100;
        }
        return score;
    }

    private static bool IsHeadphone(AudioEndpointInfo endpoint, string? knownAirPodsName) =>
        endpoint.FormFactor switch
        {
            EndpointFormFactor.Headphones or EndpointFormFactor.Headset => true,
            EndpointFormFactor.Speakers or EndpointFormFactor.DigitalAudioDisplayDevice => false,
            _ => IsAirPodsOrHeadphone(endpoint.FriendlyName, knownAirPodsName),
        };

    private static bool IsSpeaker(AudioEndpointInfo endpoint, string? knownAirPodsName) =>
        endpoint.FormFactor switch
        {
            EndpointFormFactor.Speakers => true,
            EndpointFormFactor.Headphones or EndpointFormFactor.Headset or EndpointFormFactor.DigitalAudioDisplayDevice => false,
            _ => IsBuiltInSpeaker(endpoint.FriendlyName, knownAirPodsName),
        };

    internal static bool IsAirPodsOrHeadphone(string? name, string? knownAirPodsName = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;

        if (ContainsIgnoreCase(name, "Beats Pill")) return false;
        return MatchesKnownAirPodsName(name, knownAirPodsName)
            || IsAirPodsBrand(name)
            || IsHandsFreeProfile(name)
            || ContainsIgnoreCase(name, "Headphone")
            || ContainsIgnoreCase(name, "Headset")
            || ContainsIgnoreCase(name, "Earbud")
            || ContainsIgnoreCase(name, "Earphone")
            || ContainsIgnoreCase(name, "Buds")
            || ContainsIgnoreCase(name, "耳机")
            || ContainsIgnoreCase(name, "耳機")
            || ContainsIgnoreCase(name, "ヘッドホン")
            || ContainsIgnoreCase(name, "イヤホン")
            || ContainsIgnoreCase(name, "Kopfhörer");
    }

    internal static bool IsBuiltInSpeaker(string? name, string? knownAirPodsName = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (IsAirPodsOrHeadphone(name, knownAirPodsName)) return false;

        return ContainsIgnoreCase(name, "Speaker")
            || ContainsIgnoreCase(name, "扬声器")
            || ContainsIgnoreCase(name, "Realtek")
            || ContainsIgnoreCase(name, "Surface")
            || ContainsIgnoreCase(name, "Internal")
            || ContainsIgnoreCase(name, "内置");
    }

    private static bool MatchesKnownAirPodsName(string name, string? knownAirPodsName)
    {
        if (string.IsNullOrWhiteSpace(knownAirPodsName)) return false;
        var trimmed = knownAirPodsName.Trim();
        return trimmed.Length >= 2 && ContainsIgnoreCase(name, trimmed);
    }

    private static bool IsAirPodsBrand(string name) =>
        ContainsIgnoreCase(name, "AirPods")
        || ContainsIgnoreCase(name, "Beats Studio")
        || ContainsIgnoreCase(name, "Beats Solo")
        || ContainsIgnoreCase(name, "Beats Fit")
        || ContainsIgnoreCase(name, "Powerbeats");

    internal static bool IsHandsFreeEndpoint(AudioEndpointInfo endpoint)
    {
        if (IsHandsFreeProfile(endpoint.FriendlyName))
            return true;

        if (!string.IsNullOrWhiteSpace(endpoint.EnumeratorName)
            && ContainsIgnoreCase(endpoint.EnumeratorName, "BTHHFENUM"))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(endpoint.DeviceInstanceId)
            && (ContainsIgnoreCase(endpoint.DeviceInstanceId, "BTHHFENUM")
                || ContainsIgnoreCase(endpoint.DeviceInstanceId, "LINKTYPE_03")
                || ContainsIgnoreCase(endpoint.DeviceInstanceId, "0000111E")
                || ContainsIgnoreCase(endpoint.DeviceInstanceId, "00001108")))
        {
            return true;
        }

        return false;
    }

    private static bool IsHandsFreeProfile(string name) =>
        ContainsIgnoreCase(name, "Hands-Free")
        || ContainsIgnoreCase(name, "Hands Free")
        || ContainsIgnoreCase(name, "AG Audio")
        || ContainsIgnoreCase(name, "免提");

    private static bool IsStereoProfile(string name) =>
        ContainsIgnoreCase(name, "Stereo") || ContainsIgnoreCase(name, "立体声");

    private static bool ContainsIgnoreCase(string source, string value) =>
        source.Contains(value, StringComparison.OrdinalIgnoreCase);

    private (AudioOutputState Output, bool MicInUse) QuerySnapshotCore()
    {
        AudioInterop.IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
            var (knownAirPodsName, knownAirPodsModelName) = GetConnectedAirPodsInfo();
            var (endpoints, defaultId) = EnumerateActiveRenderEndpointsWithEnumerator(enumerator);
            var output = ProcessRenderSnapshot(endpoints, defaultId, knownAirPodsName,
                targetState => SwitchToTargetWithPolicyConfig(enumerator, targetState, knownAirPodsName, knownAirPodsModelName),
                knownAirPodsModelName);
            bool micInUse = QueryMicrophoneInUseWithEnumerator(enumerator);
            return (output, micInUse);
        }
        catch (Exception ex)
        {
            Diag.Log($"[AudioDevice] 刷新音频状态异常: 0x{ex.HResult:X8}");
            return (CurrentOutput, IsMicrophoneInUse);
        }
        finally
        {
            ReleaseComQuietly(enumerator);
        }
    }

    private bool QueryMicrophoneOnlyCore()
    {
        AudioInterop.IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
            return QueryMicrophoneInUseWithEnumerator(enumerator);
        }
        catch (Exception ex)
        {
            Diag.Log($"[AudioDevice] 刷新麦克风采集状态异常: 0x{ex.HResult:X8}");
            return IsMicrophoneInUse;
        }
        finally
        {
            ReleaseComQuietly(enumerator);
        }
    }

    private (bool Success, string? SwitchedToName, AudioOutputState? UpdatedOutput) ToggleOutputCore()
    {
        AudioInterop.IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
            var (knownAirPodsName, knownAirPodsModelName) = GetConnectedAirPodsInfo();
            lock (_switchGate)
            {
                var (endpoints, defaultId) = EnumerateActiveRenderEndpointsWithEnumerator(enumerator);
                var currentState = SelectOutputState(endpoints, defaultId, knownAirPodsName, knownAirPodsModelName);
                if (endpoints.Count > 0 && !string.IsNullOrWhiteSpace(currentState.CurrentId))
                {
                    var currentIds = new HashSet<string>(endpoints.Count, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < endpoints.Count; i++)
                        currentIds.Add(endpoints[i].Id);
                    _knownActiveEndpointIds = currentIds;
                }

                if (!currentState.CanSwitch
                    || string.IsNullOrWhiteSpace(currentState.TargetId)
                    || string.IsNullOrWhiteSpace(currentState.TargetName))
                {
                    return (false, null, currentState);
                }

                return SwitchToTargetWithPolicyConfig(enumerator, currentState, knownAirPodsName, knownAirPodsModelName);
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"[AudioDevice] 切换音频输出异常: 0x{ex.HResult:X8}");
            return (false, null, null);
        }
        finally
        {
            ReleaseComQuietly(enumerator);
        }
    }

    private static (bool Success, string? SwitchedToName, AudioOutputState UpdatedOutput) SwitchToTargetWithPolicyConfig(
        AudioInterop.IMMDeviceEnumerator enumerator,
        AudioOutputState initial,
        string? knownAirPodsName,
        string? knownAirPodsModelName = null)
    {
        AudioInterop.IPolicyConfig? policyConfig = null;
        try
        {
            policyConfig = (AudioInterop.IPolicyConfig)new AudioInterop.CPolicyConfigClient();
            return SwitchRenderRoles(initial, role => ReadDefaultId(enumerator, role),
                policyConfig.SetDefaultEndpoint, () =>
                {
                    var (active, id) = EnumerateActiveRenderEndpointsWithEnumerator(enumerator);
                    return SelectOutputState(active, id, knownAirPodsName, knownAirPodsModelName);
                });
        }
        finally
        {
            ReleaseComQuietly(policyConfig);
        }
    }

    // 用委托隔离 COM，使部分失败、外部抢切、设备消失等场景可在内存中验证。
    internal static (bool Success, string? SwitchedToName, AudioOutputState UpdatedOutput) SwitchRenderRoles(
        AudioOutputState initial, Func<int, string?> readRole, Func<string, int, int> writeRole,
        Func<AudioOutputState> readOutput)
    {
        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        int[] roles = [AudioInterop.EConsole, AudioInterop.EMultimedia, AudioInterop.ECommunications];
        string?[] original = new string?[roles.Length];
        var attempted = new List<int>(roles.Length);
        var target = initial.TargetId;
        if (string.IsNullOrWhiteSpace(target)) return (false, null, readOutput());

        try
        {
            foreach (int role in roles)
                original[role] = readRole(role);
            // 无法保留任一原值，或用户在选目标期间已切换，均取消写入。
            if (original.Any(string.IsNullOrWhiteSpace) || !Same(original[AudioInterop.EConsole], initial.CurrentId))
                return (false, null, readOutput());

            bool ok = true;
            foreach (int role in roles)
            {
                string? current = readRole(role);
                if (Same(current, target)) continue;
                if (!Same(current, original[role]))
                {
                    ok = false;
                    break;
                }

                // 驱动可能在写入后才返回失败，故要先记录本次尝试。
                attempted.Add(role);
                int hr = writeRole(target, role);
                if (hr != 0)
                {
                    Diag.Log($"[AudioDevice] SetDefaultEndpoint role={role} failed: 0x{hr:X8}");
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                // 重新枚举端点可能耗时，随后再检查各角色，避免漏掉此期间发生的外部切换。
                var actual = readOutput();
                if (Same(actual.CurrentId, target) && roles.All(role => Same(readRole(role), target)))
                    return (true, actual.CurrentName, actual);
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"[AudioDevice] Switch failed: 0x{ex.HResult:X8}");
        }

        // 仅恢复本次尝试过且仍指向目标的角色，不覆盖期间其他应用选中的新端点。
        for (int i = attempted.Count - 1; i >= 0; i--)
        {
            int role = attempted[i];
            try
            {
                if (Same(readRole(role), target) && writeRole(original[role]!, role) != 0)
                    Diag.Log($"[AudioDevice] Restore role={role} failed");
            }
            catch (Exception ex)
            {
                Diag.Log($"[AudioDevice] Restore role={role} failed: 0x{ex.HResult:X8}");
            }
        }

        return (false, null, readOutput());
    }

    private static (IReadOnlyList<AudioEndpointInfo> Endpoints, string? DefaultId) EnumerateActiveRenderEndpointsCore()
    {
        AudioInterop.IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
            return EnumerateActiveRenderEndpointsWithEnumerator(enumerator);
        }
        catch (Exception ex)
        {
            Diag.Log($"[AudioDevice] 枚举渲染端点失败: 0x{ex.HResult:X8}");
            return (Array.Empty<AudioEndpointInfo>(), null);
        }
        finally
        {
            ReleaseComQuietly(enumerator);
        }
    }

    private static string? ReadDefaultId(AudioInterop.IMMDeviceEnumerator enumerator, int role)
    {
        AudioInterop.IMMDevice? device = null;
        try
        {
            return enumerator.GetDefaultAudioEndpoint(AudioInterop.ERender, role, out device) == 0
                && device is not null && device.GetId(out var id) == 0 ? id : null;
        }
        catch { return null; }
        finally { ReleaseComQuietly(device); }
    }

    private static (IReadOnlyList<AudioEndpointInfo> Endpoints, string? DefaultId) EnumerateActiveRenderEndpointsWithEnumerator(
        AudioInterop.IMMDeviceEnumerator enumerator)
    {
        var defaultId = ReadDefaultId(enumerator, AudioInterop.EConsole);
        AudioInterop.IMMDeviceCollection? collection = null;
        try
        {
            if (enumerator.EnumAudioEndpoints(AudioInterop.ERender, AudioInterop.DEVICE_STATE_ACTIVE, out var rawCollectionPtr) != 0
                || rawCollectionPtr == IntPtr.Zero)
            {
                return (Array.Empty<AudioEndpointInfo>(), defaultId);
            }

            try
            {
                collection = (AudioInterop.IMMDeviceCollection)Marshal.GetObjectForIUnknown(rawCollectionPtr);
            }
            finally
            {
                Marshal.Release(rawCollectionPtr);
            }

            if (collection.GetCount(out uint count) != 0 || count == 0)
                return (Array.Empty<AudioEndpointInfo>(), defaultId);

            var list = new List<AudioEndpointInfo>((int)Math.Min(count, 64));
            for (uint i = 0; i < count; i++)
            {
                AudioInterop.IMMDevice? device = null;
                try
                {
                    if (collection.Item(i, out device) != 0 || device is null)
                        continue;

                    if (device.GetId(out var id) != 0 || string.IsNullOrWhiteSpace(id))
                        continue;

                    var friendlyName = ReadDeviceFriendlyName(
                        device,
                        out var formFactor,
                        out var enumeratorName,
                        out var deviceInstanceId);
                    if (string.IsNullOrWhiteSpace(friendlyName))
                        friendlyName = "Audio Output";

                    list.Add(new AudioEndpointInfo(id, friendlyName, formFactor, enumeratorName, deviceInstanceId));
                }
                catch
                {
                    // 单个设备在枚举瞬间离线时跳过
                }
                finally
                {
                    ReleaseComQuietly(device);
                }
            }

            return (list, defaultId);
        }
        finally
        {
            ReleaseComQuietly(collection);
        }
    }

    private static string? ReadDeviceFriendlyName(
        AudioInterop.IMMDevice device,
        out EndpointFormFactor formFactor,
        out string? enumeratorName,
        out string? deviceInstanceId)
    {
        formFactor = EndpointFormFactor.Unknown;
        enumeratorName = null;
        deviceInstanceId = null;
        AudioInterop.IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(AudioInterop.STGM_READ, out var rawStorePtr) != 0
                || rawStorePtr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                store = (AudioInterop.IPropertyStore)Marshal.GetObjectForIUnknown(rawStorePtr);
            }
            finally
            {
                Marshal.Release(rawStorePtr);
            }

            try
            {
                var formKey = FormFactorKey;
                if (store.GetValue(ref formKey, out var form) == 0)
                {
                    try
                    {
                        const ushort vtUi4 = 19;
                        if (form.vt == vtUi4)
                            formFactor = (EndpointFormFactor)unchecked((uint)form.ptrVal.ToInt64());
                    }
                    finally { _ = AudioInterop.PropVariantClear(ref form); }
                }
            }
            catch (COMException) { /* 部分驱动不支持端点类型，保留名称识别。 */ }

            enumeratorName = TryReadStringProperty(store, AudioInterop.PKEY_Device_EnumeratorName);
            deviceInstanceId = TryReadStringProperty(store, AudioInterop.PKEY_Device_InstanceId);
            return TryReadStringProperty(store, AudioInterop.PKEY_Device_FriendlyName);
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseComQuietly(store);
        }
    }

    private static string? TryReadStringProperty(AudioInterop.IPropertyStore store, AudioInterop.PropertyKey key)
    {
        try
        {
            if (store.GetValue(ref key, out var propVar) != 0)
                return null;

            try
            {
                return propVar.GetString();
            }
            finally
            {
                _ = AudioInterop.PropVariantClear(ref propVar);
            }
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static bool QueryMicrophoneInUseWithEnumerator(AudioInterop.IMMDeviceEnumerator enumerator)
    {
        AudioInterop.IMMDeviceCollection? collection = null;
        try
        {
            if (enumerator.EnumAudioEndpoints(AudioInterop.ECapture, AudioInterop.DEVICE_STATE_ACTIVE, out var rawCollectionPtr) != 0
                || rawCollectionPtr == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                collection = (AudioInterop.IMMDeviceCollection)Marshal.GetObjectForIUnknown(rawCollectionPtr);
            }
            finally
            {
                Marshal.Release(rawCollectionPtr);
            }

            if (collection.GetCount(out uint deviceCount) != 0 || deviceCount == 0)
                return false;

            for (uint i = 0; i < deviceCount; i++)
            {
                AudioInterop.IMMDevice? device = null;
                object? managerRaw = null;
                AudioInterop.IAudioSessionEnumerator? sessionEnumerator = null;

                try
                {
                    if (collection.Item(i, out device) != 0 || device is null)
                        continue;

                    var iid = AudioInterop.IID_IAudioSessionManager2;
                    if (device.Activate(ref iid, AudioInterop.CLSCTX_ALL, IntPtr.Zero, out managerRaw) != 0
                        || managerRaw is null)
                    {
                        continue;
                    }

                    var manager = (AudioInterop.IAudioSessionManager2)managerRaw;
                    if (manager.GetSessionEnumerator(out sessionEnumerator) != 0
                        || sessionEnumerator is null)
                    {
                        continue;
                    }

                    if (sessionEnumerator.GetCount(out int sessionCount) != 0 || sessionCount <= 0)
                        continue;

                    for (int j = 0; j < sessionCount; j++)
                    {
                        AudioInterop.IAudioSessionControl? session = null;
                        try
                        {
                            if (sessionEnumerator.GetSession(j, out session) != 0 || session is null)
                                continue;

                            if (session.GetState(out int state) == 0
                                && state == AudioInterop.AudioSessionStateActive)
                            {
                                return true;
                            }
                        }
                        catch
                        {
                            // 单会话失效不影响后续会话检测
                        }
                        finally
                        {
                            ReleaseComQuietly(session);
                        }
                    }
                }
                catch
                {
                    // 采集端点热插拔或失效时跳过该端点继续扫描其余麦克风
                }
                finally
                {
                    ReleaseComQuietly(sessionEnumerator);
                    ReleaseComQuietly(managerRaw);
                    ReleaseComQuietly(device);
                }
            }

            return false;
        }
        finally
        {
            ReleaseComQuietly(collection);
        }
    }

    private void ApplySnapshot(AudioOutputState output, bool micInUse)
    {
        bool outputChanged = false;
        bool micChanged = false;

        lock (_stateLock)
        {
            if (!_currentOutput.Equals(output))
            {
                _currentOutput = output;
                outputChanged = true;
            }

            if (_isMicrophoneInUse != micInUse)
            {
                _isMicrophoneInUse = micInUse;
                micChanged = true;
            }
        }

        if (outputChanged) SafeInvoke(OutputChanged, output, nameof(OutputChanged));
        if (micChanged)
        {
            UpdatePollCadence(micInUse);
            SafeInvoke(MicrophoneInUseChanged, micInUse, nameof(MicrophoneInUseChanged));
        }
    }

    private void ApplyOutputState(AudioOutputState output)
    {
        bool changed = false;
        lock (_stateLock)
        {
            if (!_currentOutput.Equals(output))
            {
                _currentOutput = output;
                changed = true;
            }
        }

        if (changed) SafeInvoke(OutputChanged, output, nameof(OutputChanged));
    }

    private void ApplyMicrophoneState(bool micInUse)
    {
        bool micChanged = false;
        lock (_stateLock)
        {
            if (_isMicrophoneInUse != micInUse)
            {
                _isMicrophoneInUse = micInUse;
                micChanged = true;
            }
        }

        if (micChanged)
        {
            UpdatePollCadence(micInUse);
            SafeInvoke(MicrophoneInUseChanged, micInUse, nameof(MicrophoneInUseChanged));
        }
    }

    private void UpdatePollCadence(bool micInUse)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || !_running || _pollTimer is null) return;
            var desired = (micInUse || _notificationClient is null)
                ? MicPollInterval
                : IdleMicPollInterval;
            if (desired == _currentPollInterval) return;
            _currentPollInterval = desired;
            try { _pollTimer.Change(desired, desired); }
            catch (ObjectDisposedException) { }
        }
    }

    private void OnPollTimerTick(object? state)
    {
        if (state is not long generation) return;
        bool fullRefresh;
        lock (_lifecycleLock)
        {
            if (_disposed || !_running || _generation != generation) return;
            fullRefresh = _refreshDeadline.TakeIfDue(Environment.TickCount64, _notificationClient is not null);
        }
        ScheduleRefresh(generation, fullRefresh);
    }

    internal void RequestRefresh()
    {
        long generation;
        lock (_lifecycleLock)
        {
            if (_disposed || !_running) return;
            generation = _generation;
        }
        ScheduleRefresh(generation, fullRefresh: true);
    }

    private void OnAirPodsStatusChanged(AirPodsStatus status)
    {
        bool isConnected = status.IsConnected || status.IsOsBluetoothConnected;
        var nextName = isConnected && !string.IsNullOrWhiteSpace(status.DeviceName)
            ? status.DeviceName
            : null;
        var nextModel = isConnected && !string.IsNullOrWhiteSpace(status.ModelName)
            ? status.ModelName
            : null;

        bool changed;
        long gen;
        lock (_lifecycleLock)
        {
            if (_disposed || !_running) return;
            changed = !string.Equals(_lastKnownAirPodsName, nextName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_lastKnownAirPodsModelName, nextModel, StringComparison.OrdinalIgnoreCase);
            _lastKnownAirPodsName = nextName;
            _lastKnownAirPodsModelName = nextModel;
            gen = _generation;
        }

        if (changed) ScheduleRefresh(gen);
    }

    private void OnAirPodsDisconnected()
    {
        bool hadState;
        long gen;
        lock (_lifecycleLock)
        {
            if (_disposed || !_running) return;
            hadState = _lastKnownAirPodsName is not null || _lastKnownAirPodsModelName is not null;
            _lastKnownAirPodsName = null;
            _lastKnownAirPodsModelName = null;
            gen = _generation;
        }

        if (hadState) ScheduleRefresh(gen);
    }

    private void ScheduleRefresh(long generation, bool fullRefresh = true)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || !_running || _generation != generation)
                return;
        }

        int targetMode = fullRefresh ? RefreshModeFull : RefreshModeMicOnly;
        while (true)
        {
            int currentPending = Volatile.Read(ref _pendingRefreshMode);
            if (currentPending >= targetMode) break;
            if (Interlocked.CompareExchange(ref _pendingRefreshMode, targetMode, currentPending) == currentPending)
                break;
        }

        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    int mode = Interlocked.Exchange(ref _pendingRefreshMode, RefreshModeNone);
                    if (mode == RefreshModeNone)
                        break;

                    lock (_lifecycleLock)
                    {
                        if (_disposed || !_running || _generation != generation)
                            break;
                    }

                    if (mode >= RefreshModeFull)
                    {
                        var (output, micInUse) = QuerySnapshotCore();

                        lock (_lifecycleLock)
                        {
                            if (_disposed || !_running || _generation != generation)
                                break;
                        }

                        ApplySnapshot(output, micInUse);
                    }
                    else
                    {
                        bool micInUse = QueryMicrophoneOnlyCore();

                        lock (_lifecycleLock)
                        {
                            if (_disposed || !_running || _generation != generation)
                                break;
                        }

                        ApplyMicrophoneState(micInUse);
                    }

                    if (Volatile.Read(ref _pendingRefreshMode) == RefreshModeNone)
                        break;
                }
            }
            catch (Exception ex)
            {
                Diag.Log($"[AudioDevice] 后台刷新异常: 0x{ex.HResult:X8}");
            }
            finally
            {
                Interlocked.Exchange(ref _refreshRunning, 0);
                int remainingMode = RefreshModeNone;
                long activeGeneration = 0;
                lock (_lifecycleLock)
                {
                    if (!_disposed && _running)
                    {
                        remainingMode = Volatile.Read(ref _pendingRefreshMode);
                        activeGeneration = _generation;
                    }
                }

                if (remainingMode != RefreshModeNone)
                    ScheduleRefresh(activeGeneration, fullRefresh: remainingMode >= RefreshModeFull);
            }
        });
    }

    private (string? DeviceName, string? ModelName) GetConnectedAirPodsInfo()
    {
        var status = _airPods?.CurrentStatus;
        if (status is null) return (null, null);
        if (!status.IsConnected && !status.IsOsBluetoothConnected) return (null, null);
        var deviceName = string.IsNullOrWhiteSpace(status.DeviceName) ? null : status.DeviceName;
        var modelName = string.IsNullOrWhiteSpace(status.ModelName) ? null : status.ModelName;
        return (deviceName, modelName);
    }

    private static Task<T> RunOnMtaAsync<T>(Func<T> action, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        // 总是派发到线程池 MTA 执行，确保 STA/UI（以及任意同步上下文）调用方绝不在此同步阻塞等待 COM 结果
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
                return action();

            // 极少数宿主环境下线程池线程若未处于 MTA，显式切到一次性 MTA 线程保证 COM 套间安全
            return RunOnDedicatedMtaThread(action);
        }, ct);
    }

    private static T RunOnDedicatedMtaThread<T>(Func<T> action)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
            Name = "Shima.AudioMta",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();

        if (error is not null)
            ExceptionDispatchInfo.Capture(error).Throw();

        return result;
    }

    private static T RunOnMta<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            return action();

        return RunOnMtaAsync(action).GetAwaiter().GetResult();
    }

    private static void RunOnMta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
        {
            action();
            return;
        }

        RunOnMtaAsync(() =>
        {
            action();
            return true;
        }).GetAwaiter().GetResult();
    }

    private static void ReleaseNotificationRegistration(
        AudioInterop.IMMDeviceEnumerator? enumerator,
        EndpointNotificationClient? client)
    {
        if (enumerator is not null)
        {
            if (client is not null)
            {
                try { enumerator.UnregisterEndpointNotificationCallback(client); } catch { }
            }

            ReleaseComQuietly(enumerator);
        }
    }

    private static void ReleaseComQuietly(object? comObject)
    {
        if (comObject is null) return;
        try
        {
            if (Marshal.IsComObject(comObject))
                Marshal.ReleaseComObject(comObject);
        }
        catch
        {
            // 释放路径不向外抛异常
        }
    }

    private static void SafeInvoke<T>(Action<T>? handler, T arg, string eventName)
    {
        if (handler is null) return;
        foreach (Action<T> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(arg);
            }
            catch (Exception ex)
            {
                Diag.Log($"[AudioDevice] {eventName} 订阅者异常: {ex.GetType().Name}");
            }
        }
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class EndpointNotificationClient : AudioInterop.IMMNotificationClient
    {
        private readonly AudioDeviceService _owner;
        private readonly long _generation;

        internal EndpointNotificationClient(AudioDeviceService owner, long generation)
        {
            _owner = owner;
            _generation = generation;
        }

        public int OnDefaultDeviceChanged(int flow, int role, string? pwstrDefaultDeviceId)
        {
            try
            {
                if (flow == AudioInterop.ERender || flow == AudioInterop.ECapture || flow == AudioInterop.EAll)
                    _owner.ScheduleRefresh(_generation);
            }
            catch { }
            return 0;
        }

        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
        {
            try { _owner.ScheduleRefresh(_generation); } catch { }
            return 0;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            try { _owner.ScheduleRefresh(_generation); } catch { }
            return 0;
        }

        public int OnDeviceRemoved(string pwstrDeviceId)
        {
            try { _owner.ScheduleRefresh(_generation); } catch { }
            return 0;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, AudioInterop.PropertyKey key)
        {
            try
            {
                if (key.Equals(AudioInterop.PKEY_Device_FriendlyName)
                    || key.Equals(FormFactorKey)
                    || key.Equals(AudioInterop.PKEY_Device_EnumeratorName)
                    || key.Equals(AudioInterop.PKEY_Device_InstanceId))
                {
                    _owner.ScheduleRefresh(_generation);
                }
            }
            catch { }
            return 0;
        }
    }
}
