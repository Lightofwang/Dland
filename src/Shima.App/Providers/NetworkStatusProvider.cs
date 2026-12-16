using System.Net.NetworkInformation;
using System.Windows.Media;
using Shima.Contracts;
using Shima.Core;
using Windows.Networking.Connectivity;

namespace Shima.Providers;

internal enum NetworkConnectivityState
{
    Unknown,
    Offline,
    CaptiveOrLocal,
    Online,
}

/// <summary>
/// 网络连通状态监控：感知断网、校园网认证失效（仅局域网/受限）与重新联网。
///
/// 监听 WinRT <see cref="NetworkInformation.NetworkStatusChanged"/> 与 .NET
/// <see cref="NetworkChange.NetworkAvailabilityChanged"/> 双路事件，并以 800ms 防抖合并
/// 网卡切换抖动；启动时静默记录初始状态，绝不在刚启动时弹出多余提示。
/// </summary>
public sealed class NetworkStatusProvider : IIslandProvider, IDisposable
{
    public const string ProviderKey = "network";

    internal const int DebounceMs = 800;

    private static readonly TimeSpan OfflineDwell = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan CaptiveDwell = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan OnlineDwell = TimeSpan.FromSeconds(3.5);

    private static readonly Color OfflineAccent = Color.FromRgb(0xFF, 0x45, 0x3A);
    private static readonly Color CaptiveAccent = Color.FromRgb(0xFF, 0xD6, 0x0A);
    private static readonly Color OnlineAccent = Color.FromRgb(0x34, 0xC7, 0x59);

    private readonly Lock _gate = new();
    private readonly Func<(NetworkConnectivityState State, string? NetworkName)> _probe;
    private readonly int _debounceMs;
    private readonly bool _subscribeSystemEvents;

    private Timer? _debounceTimer;
    private NetworkConnectivityState _lastState = NetworkConnectivityState.Unknown;
    private string? _lastNetworkName;
    private bool _started;
    private bool _disposed;
    private bool _winrtSubscribed;
    private bool _netChangeSubscribed;
    private long _generation;
    private long _probeSequence;

    public string Id => ProviderKey;

    public event Action<IslandActivity?>? ActivityChanged;

    public NetworkStatusProvider()
        : this(null, DebounceMs, subscribeSystemEvents: true)
    {
    }

    internal NetworkStatusProvider(
        Func<(NetworkConnectivityState State, string? NetworkName)>? probe,
        int debounceMs = DebounceMs,
        bool subscribeSystemEvents = false)
    {
        _probe = probe ?? ProbeCurrentConnectivity;
        _debounceMs = Math.Max(0, debounceMs);
        _subscribeSystemEvents = subscribeSystemEvents;
    }

    public async Task StartAsync()
    {
        long generation, initialSequence;
        lock (_gate)
        {
            if (_disposed || _started) return;
            _started = true;
            _lastState = NetworkConnectivityState.Unknown;
            _lastNetworkName = null;
            generation = ++_generation;
            initialSequence = ++_probeSequence;
        }

        // 启动静默规则：在后台线程先采样初始连通状态并记住，不发出任何通知
        (NetworkConnectivityState State, string? NetworkName) initial;
        try
        {
            initial = await Task.Run(_probe).ConfigureAwait(false);
        }
        catch
        {
            initial = (NetworkConnectivityState.Offline, null);
        }

        lock (_gate)
        {
            if (_disposed || !_started || _generation != generation) return;

            if (initialSequence == _probeSequence)
            {
                _lastState = initial.State;
                _lastNetworkName = initial.State == NetworkConnectivityState.Online
                    ? NormalizeNetworkName(initial.NetworkName)
                    : null;
            }

            if (_subscribeSystemEvents)
            {
                SubscribeSystemEventsLocked();
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
        }
    }

    internal void NotifyNetworkChangeForTest() => ScheduleDebouncedProbe();

    internal static (NetworkConnectivityState State, string? NetworkName) ProbeCurrentConnectivity()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile is null)
            {
                return (NetworkConnectivityState.Offline, null);
            }

            var level = profile.GetNetworkConnectivityLevel();
            var state = MapConnectivityLevel(level);
            var networkName = state == NetworkConnectivityState.Offline
                ? null
                : TryGetNetworkName(profile);

            return (state, networkName);
        }
        catch
        {
            // 仅在 WinRT 接口抛出异常时回落到 .NET NetworkInterface 探测
            try
            {
                var available = NetworkInterface.GetIsNetworkAvailable();
                return (available ? NetworkConnectivityState.Online : NetworkConnectivityState.Offline, null);
            }
            catch
            {
                return (NetworkConnectivityState.Offline, null);
            }
        }
    }

    internal static NetworkConnectivityState MapConnectivityLevel(NetworkConnectivityLevel level) => level switch
    {
        NetworkConnectivityLevel.InternetAccess => NetworkConnectivityState.Online,
        NetworkConnectivityLevel.LocalAccess => NetworkConnectivityState.CaptiveOrLocal,
        NetworkConnectivityLevel.ConstrainedInternetAccess => NetworkConnectivityState.CaptiveOrLocal,
        _ => NetworkConnectivityState.Offline,
    };

    internal static IslandActivity? BuildTransitionActivity(
        NetworkConnectivityState previous,
        NetworkConnectivityState current,
        string? networkName)
        => BuildTransitionActivity(previous, current, previousNetworkName: null, currentNetworkName: networkName);

    internal static IslandActivity? BuildTransitionActivity(
        NetworkConnectivityState previous,
        NetworkConnectivityState current,
        string? previousNetworkName,
        string? currentNetworkName)
    {
        if (previous == NetworkConnectivityState.Unknown || current == NetworkConnectivityState.Unknown)
        {
            return null;
        }

        var prevClean = NormalizeNetworkName(previousNetworkName);
        var cleanName = NormalizeNetworkName(currentNetworkName);

        if (previous == current)
        {
            if (current != NetworkConnectivityState.Online
                || prevClean is null
                || cleanName is null
                || string.Equals(prevClean, cleanName, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return new IslandActivity
            {
                Id = "network:switched",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.Normal,
                Glyph = "\uE701",
                Title = Loc.Island.NetworkSwitchedTitle,
                Subtitle = Loc.Island.NetworkSwitchedSub(cleanName),
                AccentColor = OnlineAccent,
                AutoDismissAfter = OnlineDwell,
                WantsMainSlot = false,
            };
        }

        return current switch
        {
            NetworkConnectivityState.Offline => new IslandActivity
            {
                Id = "network:offline",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.High,
                Glyph = "\uF384",
                Title = Loc.Island.NetworkOfflineTitle,
                Subtitle = Loc.Island.NetworkOfflineSub,
                AccentColor = OfflineAccent,
                AutoDismissAfter = OfflineDwell,
                WantsMainSlot = false,
            },
            NetworkConnectivityState.CaptiveOrLocal => new IslandActivity
            {
                Id = "network:captive",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.Normal,
                Glyph = "\uE7BA",
                Title = Loc.Island.NetworkLimitedTitle,
                Subtitle = Loc.Island.NetworkLimitedSub(cleanName),
                AccentColor = CaptiveAccent,
                AutoDismissAfter = CaptiveDwell,
                WantsMainSlot = false,
            },
            NetworkConnectivityState.Online => new IslandActivity
            {
                Id = "network:online",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.Normal,
                Glyph = "\uE701",
                Title = Loc.Island.NetworkOnlineTitle,
                Subtitle = Loc.Island.NetworkOnlineSub(cleanName),
                AccentColor = OnlineAccent,
                AutoDismissAfter = OnlineDwell,
                WantsMainSlot = false,
            },
            _ => null,
        };
    }

    private static string? NormalizeNetworkName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    private static string? TryGetNetworkName(ConnectionProfile profile)
    {
        try
        {
            var ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid();
            if (!string.IsNullOrWhiteSpace(ssid)) return ssid.Trim();
        }
        catch
        {
            // 非 WLAN 连接或受限场景下静默回落到 ProfileName
        }

        try
        {
            var profileName = profile.ProfileName;
            if (!string.IsNullOrWhiteSpace(profileName)) return profileName.Trim();
        }
        catch
        {
            // 忽略读取失败
        }

        return null;
    }

    private void SubscribeSystemEventsLocked()
    {
        if (!_winrtSubscribed)
        {
            try
            {
                NetworkInformation.NetworkStatusChanged += OnWinRtNetworkStatusChanged;
                _winrtSubscribed = true;
            }
            catch
            {
                // WinRT 订阅失败时仍保留 .NET NetworkChange 回落
            }
        }

        if (!_netChangeSubscribed)
        {
            try
            {
                NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
                _netChangeSubscribed = true;
            }
            catch
            {
                // 忽略不可用的事件源
            }
        }
    }

    private void StopLocked()
    {
        if (!_started && !_winrtSubscribed && !_netChangeSubscribed && _debounceTimer is null)
            return;

        _started = false;
        _generation++;
        _probeSequence++;
        _lastState = NetworkConnectivityState.Unknown;
        _lastNetworkName = null;

        if (_debounceTimer is not null)
        {
            try { _debounceTimer.Dispose(); } catch { }
            _debounceTimer = null;
        }

        if (_winrtSubscribed)
        {
            try { NetworkInformation.NetworkStatusChanged -= OnWinRtNetworkStatusChanged; } catch { }
            _winrtSubscribed = false;
        }

        if (_netChangeSubscribed)
        {
            try { NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; } catch { }
            _netChangeSubscribed = false;
        }
    }

    private void OnWinRtNetworkStatusChanged(object sender) => ScheduleDebouncedProbe();

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        => ScheduleDebouncedProbe();

    private void ScheduleDebouncedProbe()
    {
        lock (_gate)
        {
            if (!_started || _disposed) return;

            // 通知入队即让先前采样过期，包括已经排入线程池、尚未开始的计时器回调。
            var sequence = ++_probeSequence;
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ => EvaluateConnectivity(sequence), null, _debounceMs, Timeout.Infinite);
        }
    }

    internal void EvaluateConnectivityForTest()
    {
        long sequence;
        lock (_gate) sequence = ++_probeSequence;
        EvaluateConnectivity(sequence);
    }

    private void EvaluateConnectivity(long sequence)
    {
        if (Volatile.Read(ref _probeSequence) != sequence) return;

        (NetworkConnectivityState State, string? NetworkName) snapshot;
        try
        {
            snapshot = _probe();
        }
        catch
        {
            return;
        }

        lock (_gate)
        {
            if (!_started || _disposed || _probeSequence != sequence) return;

            var previous = _lastState;
            var previousName = _lastNetworkName;
            var currentName = NormalizeNetworkName(snapshot.NetworkName);

            _lastState = snapshot.State;
            if (snapshot.State == NetworkConnectivityState.Online)
            {
                if (currentName is not null) _lastNetworkName = currentName;
            }
            else
            {
                _lastNetworkName = null;
            }

            var activity = BuildTransitionActivity(previous, snapshot.State, previousName, currentName);
            if (activity is not null) ActivityChanged?.Invoke(activity);
        }
    }
}
