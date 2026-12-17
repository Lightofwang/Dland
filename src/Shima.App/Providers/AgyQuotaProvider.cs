using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using Shima.Contracts;
using Shima.Core;

namespace Shima.Providers;

/// <summary>
/// Local read-only AGY Quota provider: watches <c>quota-samples.json</c> written by agy-powertools
/// and incrementally reads local Antigravity <c>conversations/*.db</c> SQLite usage without any
/// HTTP requests, CDP ports, credentials, or NuGet packages.
/// </summary>
public sealed class AgyQuotaProvider : IIslandProvider, IDisposable
{
    public const string ProviderKey = "agy-quota";

    internal const long StopDebounceMs = 4_000L;
    internal static readonly TimeSpan FastProbeInterval = TimeSpan.FromMilliseconds(1_500);
    // Antigravity 宿主进程未运行时退避的探测间隔；冷启动由 WAL FileSystemWatcher（绕过宿主缓存）即时唤醒
    internal static readonly TimeSpan IdleProbeInterval = TimeSpan.FromSeconds(10);

    private const string Glyph = "\uE9D9";
    private const double RefillCompleteThreshold = 0.999;
    private const double AltReadyThreshold = 0.995;
    private const long ResetTimerHorizonMs = 6L * 60 * 60 * 1000;
    private const long ResetTimerGraceMs = 1_000L;
    private const int MaxAliasChars = 6;
    private const int MaxRetainedQuotaReads = 2;
    private const int MaxDrainSamplesPerPool = 32;
    private const double MinDrainDropPercent = 3.0;
    private const double MinDrainRatePercentPerHour = 8.0;

    private const int MaxContextTrackEntries = 64;
    private const int MaxContextSamplesPerTrack = 16;
    private const long ContextTrackIdleTtlMs = 30L * 60 * 1000;
    private const long ContextSampleWindowMs = 15L * 60 * 1000;
    private const long ContextSampleMinIntervalMs = 30_000L;
    private const long ContextMinGrowthSpanMs = 30_000L;
    private const long ContextMinGrowthTokens = 2_000L;
    private const double ContextMinGrowthRatePerMin = 500.0;
    private static readonly TimeSpan ContextMaxEtaHorizon = TimeSpan.FromHours(12);
    private const long ContextCompactionMinSavedTokens = 10_000L;
    private const double ContextCompactionMinDropRatio = 0.25;
    private const long ContextCompactionBadgeTtlMs = 10L * 60 * 1000;
    private const double ContextWarningThreshold = 0.80;
    private const double ContextWarningResetThreshold = 0.75;
    private const double ContextCriticalThreshold = 0.92;
    private const double ContextCriticalResetThreshold = 0.87;
    private const double ContextOverflowResetThreshold = 0.97;

    private static readonly TimeSpan WatcherDebounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan WalWatcherDebounce = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan ActiveWalWatcherDebounce = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CriticalAlertDwell = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RefillToastDwell = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DrainWindowMaxAge = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan MinDrainObservationSpan = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxDepletionHorizon = TimeSpan.FromHours(4);

    private readonly record struct DrainSample(DateTimeOffset At, double Pct, long? ResetTimeMs);

    private sealed record ActiveDropState(double LastPct, int LowestBucket, long? ResetTimeMs, bool WasReset);

    private sealed class ContextTrackState
    {
        public List<(long AtMs, long UsedTokens)> Samples { get; } = [];
        public long LastUsedTokens { get; set; }
        public long LastMaxTokens { get; set; }
        public long LastSeenMs { get; set; }
        public int HighestAlertLevel { get; set; }
        public long? LastCompactedSavedTokens { get; set; }
        public long? LastCompactedAtMs { get; set; }
        public bool BaselineSeeded { get; set; }
    }

    private static readonly Color ToneOkColor = Color.FromRgb(0x34, 0xC7, 0x59);
    private static readonly Color ToneWarningColor = Color.FromRgb(0xFF, 0xD6, 0x0A);
    private static readonly Color ToneCriticalColor = Color.FromRgb(0xFF, 0x45, 0x3A);

    private readonly string[] _pluginDataDirs;
    private readonly string _conversationsDir;
    private readonly Func<long> _clockMs;
    private readonly Func<bool>? _isHostProcessAlive;
    // Each run owns its reader. Dropping it on Stop also invalidates in-flight work and its caches.
    private AgyUsageReader _usageReader;
    private int _incompleteQuotaReads;

    private readonly Lock _stateGate = new();
    private readonly Timer _pollTimer;
    private readonly Timer _fastProbeTimer;
    private readonly Timer _debounceTimer;
    private readonly Timer _walDebounceTimer;
    private readonly Timer _resetTimer;
    private readonly Timer _stopDebounceTimer;
    private readonly Timer _toastRestoreTimer;
    private readonly RunningDebounceState _runningDebounce = new(StopDebounceMs);

    private readonly FileSystemWatcher?[] _watchers;
    private FileSystemWatcher? _walWatcher;
    private AgyQuotaSnapshot? _rawSnapshot;
    private AgyQuotaSnapshot? _currentSnapshot;

    private bool _baselineEstablished;
    private string? _lastActiveAccountKey;
    private bool _emittedRunningActivity;
    private long _transientToastUntilMs;
    private readonly Dictionary<string, AgyPoolWindow> _lastWindowByBucket = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string? AccountKey, string BucketId, long ResetTimeMs)> _alertedCriticalCycles = [];
    private readonly HashSet<(string? AccountKey, string BucketId, long ResetTimeMs)> _alertedRefillCycles = [];
    private readonly Dictionary<(string AccountKey, string PoolKey), List<DrainSample>> _drainHistory = [];
    private readonly Dictionary<(string AccountKey, string PoolKey), bool> _altFiveHourReadyState = [];
    private readonly Dictionary<(string AccountKey, string PoolKey), ActiveDropState> _activePoolDropState = [];
    private readonly Dictionary<string, ContextTrackState> _contextTracks = new(StringComparer.Ordinal);
    private Func<string, string?>? _aliasResolver;
    private Func<string, bool>? _hiddenAccountFilter;

    private bool _started;
    private bool _languageSubscribed;
    private bool _refreshRunning;
    private bool _refreshPending;
    private bool _fastProbeRunning;
    private bool _fastProbeIdleCadence;
    private bool _fastProbePending;
    private bool _fastProbeBypassHostCache;
    private long _lastFastProbeCommitTicks;
    private long _lastHostExitTicks;
    private volatile bool _disposed;

    public string Id => ProviderKey;

    /// <summary>
    /// 检测本机是否存在 Antigravity（AGY）或 agy-powertools 数据目录。
    /// 用于未显式配置 <c>agy-quota</c> 开关时的智能默认值：未安装 AGY 的用户默认不开启。
    /// </summary>
    public static bool HasLocalInstall()
    {
        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return HasLocalInstallIn(profile);
        }
        catch
        {
            return false;
        }
    }

    internal static bool HasLocalInstallIn(string? userProfileDir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(userProfileDir)) return false;

            var agyRoot = Path.Combine(userProfileDir, ".gemini", "antigravity");
            var shimaSyncDir = Path.Combine(agyRoot, "plugin_data", "shima-quota-sync");
            var powertoolsDir = Path.Combine(agyRoot, "plugin_data", "agy-powertools");
            return Directory.Exists(shimaSyncDir) || Directory.Exists(powertoolsDir) || Directory.Exists(agyRoot);
        }
        catch
        {
            return false;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_stateGate) return _runningDebounce.IsRunning;
        }
    }

    public event Action<IslandActivity?>? ActivityChanged;

    public event Action<AgyQuotaSnapshot?>? SnapshotChanged;

    public event Action<AgyMilestoneEvent>? MilestoneTriggered;

    public AgyQuotaSnapshot? CurrentSnapshot
    {
        get
        {
            lock (_stateGate) return _currentSnapshot;
        }
    }

    /// <summary>
    /// Registers a local-only callback mapping an opaque 64-bit account key hash to a user-chosen
    /// short alias (&lt;= 6 chars, stripped of <c>@</c>). Never stores or logs email addresses.
    /// </summary>
    public void SetAliasResolver(Func<string, string?>? resolver)
    {
        AgyQuotaSnapshot? updated = null;
        lock (_stateGate)
        {
            _aliasResolver = resolver;
            var source = _rawSnapshot ?? _currentSnapshot;
            if (source is not null)
            {
                updated = ApplyAliasesLocked(source);
                _currentSnapshot = updated;
            }
        }

        if (!_disposed && updated is not null && ReferenceEquals(updated, CurrentSnapshot))
            SnapshotChanged?.Invoke(updated);
    }

    /// <summary>
    /// Registers a local-only predicate indicating whether an opaque account key has been hidden
    /// by the user in Settings. Hidden accounts are excluded from island display &amp; alerts without
    /// modifying any external plugin files.
    /// </summary>
    public void SetHiddenAccountFilter(Func<string, bool>? filter)
    {
        AgyQuotaSnapshot? updated = null;
        lock (_stateGate)
        {
            _hiddenAccountFilter = filter;
            var source = _rawSnapshot ?? _currentSnapshot;
            if (source is not null)
            {
                updated = ApplyAliasesLocked(source);
                _currentSnapshot = updated;
            }
        }

        if (!_disposed && updated is not null && ReferenceEquals(updated, CurrentSnapshot))
            SnapshotChanged?.Invoke(updated);
    }

    /// <summary>
    /// Re-evaluates account aliases on the cached snapshot after local settings change.
    /// </summary>
    public void NotifyAliasesChanged()
    {
        AgyQuotaSnapshot? updated = null;
        lock (_stateGate)
        {
            var source = _rawSnapshot ?? _currentSnapshot;
            if (source is not null)
            {
                updated = ApplyAliasesLocked(source);
                _currentSnapshot = updated;
            }
        }

        if (!_disposed && updated is not null && ReferenceEquals(updated, CurrentSnapshot))
            SnapshotChanged?.Invoke(updated);
    }

    /// <summary>
    /// Re-evaluates hidden-account filtering immediately after the user hides or restores accounts in Settings.
    /// </summary>
    public void NotifyHiddenAccountsChanged() => NotifyAliasesChanged();

    /// <summary>
    /// Returns local account alias descriptors (<c>(OpaqueKey, Index, SanitizedAlias)</c>) for visible accounts in Settings UI.
    /// Never exposes raw emails or paths.
    /// </summary>
    public IReadOnlyList<(string Key, int Index, string Alias)> GetAccountAliasList()
    {
        IReadOnlyList<AgyAccountQuota> accounts;
        Func<string, string?>? resolver;
        Func<string, bool>? hiddenFilter;
        lock (_stateGate)
        {
            accounts = _currentSnapshot?.Accounts ?? [];
            resolver = _aliasResolver;
            hiddenFilter = _hiddenAccountFilter;
        }

        if (accounts.Count == 0)
            return [];

        var list = new List<(string Key, int Index, string Alias)>(accounts.Count);
        foreach (var acct in accounts.OrderBy(a => a.Index))
        {
            if (string.IsNullOrEmpty(acct.AccountKey)) continue;
            if (hiddenFilter?.Invoke(acct.AccountKey) == true) continue;
            var alias = SanitizeAlias(resolver is null ? acct.Alias : resolver(acct.AccountKey));
            list.Add((acct.AccountKey, acct.Index, alias));
        }
        return list;
    }

    /// <summary>
    /// Returns privacy-safe account descriptors (both visible and hidden) for the Settings UI
    /// account manager, including active flag, concise quota summary, and hidden state.
    /// Never exposes raw emails or file paths.
    /// </summary>
    public IReadOnlyList<AgySettingsAccountItem> GetSettingsAccountItems()
    {
        IReadOnlyList<AgyAccountQuota> rawAccounts;
        IReadOnlyList<AgyAccountQuota> visibleAccounts;
        Func<string, string?>? resolver;
        Func<string, bool>? hiddenFilter;
        lock (_stateGate)
        {
            rawAccounts = _rawSnapshot?.Accounts ?? _currentSnapshot?.Accounts ?? [];
            visibleAccounts = _currentSnapshot?.Accounts ?? [];
            resolver = _aliasResolver;
            hiddenFilter = _hiddenAccountFilter;
        }

        if (rawAccounts.Count == 0)
            return [];

        string? visibleActiveKey = null;
        foreach (var v in visibleAccounts)
        {
            if (v.IsActive && !string.IsNullOrEmpty(v.AccountKey))
            {
                visibleActiveKey = v.AccountKey;
                break;
            }
        }

        var list = new List<AgySettingsAccountItem>(rawAccounts.Count);
        foreach (var acct in rawAccounts.OrderBy(a => a.Index))
        {
            if (string.IsNullOrEmpty(acct.AccountKey)) continue;
            var isHidden = hiddenFilter?.Invoke(acct.AccountKey) == true;
            var alias = SanitizeAlias(resolver is null ? acct.Alias : resolver(acct.AccountKey));
            var isActive = !isHidden && (visibleActiveKey is not null
                ? string.Equals(acct.AccountKey, visibleActiveKey, StringComparison.Ordinal)
                : acct.IsActive);
            var summary = FormatSettingsQuotaSummary(acct.Pools);
            list.Add(new AgySettingsAccountItem(
                Key: acct.AccountKey,
                Index: acct.Index,
                Alias: alias,
                IsActive: isActive,
                IsHidden: isHidden,
                QuotaSummary: summary,
                LastSampleAtMs: acct.LastSampleAtMs));
        }
        return list;
    }

    private static string FormatSettingsQuotaSummary(IReadOnlyList<AgyPoolGroup> pools)
    {
        if (pools is null || pools.Count == 0)
            return string.Empty;

        var parts = new List<string>(2);
        foreach (var pool in pools)
        {
            var tag = string.Equals(pool.Key, "gemini", StringComparison.OrdinalIgnoreCase)
                ? "G"
                : string.Equals(pool.Key, "3p", StringComparison.OrdinalIgnoreCase)
                    ? "C"
                    : CompactPoolLabel(pool.ShortName);

            if (pool.Window5h is { } w5)
            {
                parts.Add($"{tag} 5h {AgyQuotaFormat.FormatCompactPercent(w5.EffectiveFraction)}");
            }
            else if (pool.WindowWeekly is { } ww)
            {
                parts.Add($"{tag} 7d {AgyQuotaFormat.FormatCompactPercent(ww.EffectiveFraction)}");
            }

            if (parts.Count >= 2) break;
        }

        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Resolves the privacy-safe display label for an account: sanitized local alias (&lt;= 6 chars)
    /// when configured, otherwise <c>"Acct N"</c> (or localized equivalent).
    /// </summary>
    public string ResolveAccountLabel(AgyAccountQuota account)
    {
        Func<string, string?>? resolver;
        lock (_stateGate)
        {
            resolver = _aliasResolver;
        }

        var raw = resolver is not null && !string.IsNullOrEmpty(account.AccountKey)
            ? resolver(account.AccountKey)
            : account.Alias;
        var clean = SanitizeAlias(raw);
        return !string.IsNullOrEmpty(clean) ? clean : Loc.Island.AgyAccountShort(account.Index);
    }

    /// <summary>
    /// Sanitizes a local short alias: rejects values containing <c>@</c> or path separators,
    /// trims whitespace, and caps length at 6 grapheme clusters.
    /// </summary>
    public static string SanitizeAlias(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        if (raw.Contains('@') || raw.Contains('/') || raw.Contains('\\'))
            return string.Empty;

        Span<char> buf = stackalloc char[64];
        var len = 0;
        foreach (var ch in raw)
        {
            if (char.IsControl(ch)) continue;
            if (len == 0 && char.IsWhiteSpace(ch)) continue;
            if (len >= buf.Length) break;
            buf[len++] = ch;
        }

        var trimmed = new string(buf[..len]).Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Contains('@'))
            return string.Empty;

        var info = new StringInfo(trimmed);
        if (info.LengthInTextElements > MaxAliasChars)
            trimmed = info.SubstringByTextElements(0, MaxAliasChars).TrimEnd();

        return trimmed;
    }

    /// <summary>
    /// Returns currently tracked running tasks with elapsed durations updated to the current clock.
    /// </summary>
    public IReadOnlyList<AgyRunningTaskInfo> GetLiveRunningTasks()
    {
        IReadOnlyList<AgyRunningTaskInfo> tasks;
        lock (_stateGate)
        {
            tasks = _currentSnapshot?.RunningTasks ?? [];
        }
        return _usageReader.RefreshLiveTaskElapsed(tasks, _clockMs());
    }

    /// <summary>
    /// Computes estimated time until a 5h quota pool reaches 0% based on recent observations.
    /// Returns <c>null</c> unless the pool is actively draining rapidly (&gt;= 3% drop, &gt;= 8%/h drain rate,
    /// positive ETA &lt; 4h, and strictly earlier than <paramref name="resetIn"/> if known).
    /// </summary>
    public static TimeSpan? ComputeDepletionEstimate(
        IReadOnlyList<(DateTimeOffset At, double Pct)> samples,
        TimeSpan? resetIn)
    {
        if (samples is null || samples.Count < 2)
            return null;

        IReadOnlyList<(DateTimeOffset At, double Pct)> ordered = samples;
        var isSorted = true;
        for (var i = 1; i < samples.Count; i++)
        {
            if (samples[i].At < samples[i - 1].At)
            {
                isSorted = false;
                break;
            }
        }

        if (!isSorted)
        {
            ordered = samples.OrderBy(s => s.At).ToArray();
        }

        // Start from after the latest reset jump (if any) so stale pre-reset drops never skew slope.
        var startIdx = 0;
        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].Pct - ordered[i - 1].Pct > 5.0)
                startIdx = i;
        }

        if (ordered.Count - startIdx < 2)
            return null;

        var first = ordered[startIdx];
        var last = ordered[^1];
        if (!double.IsFinite(first.Pct) || !double.IsFinite(last.Pct)
            || last.Pct <= 0.0 || last.Pct >= 100.0)
        {
            return null;
        }

        var elapsed = last.At - first.At;
        if (elapsed < MinDrainObservationSpan)
            return null;

        var drop = first.Pct - last.Pct;
        if (drop < MinDrainDropPercent)
            return null;

        var ratePerHour = drop / elapsed.TotalHours;
        if (!double.IsFinite(ratePerHour) || ratePerHour < MinDrainRatePercentPerHour)
            return null;

        var etaHours = last.Pct / ratePerHour;
        if (!double.IsFinite(etaHours) || etaHours <= 0.0)
            return null;

        var etaSeconds = Math.Max(1.0, Math.Round(etaHours * 3600.0));
        var eta = TimeSpan.FromSeconds(etaSeconds);
        if (eta <= TimeSpan.Zero || eta >= MaxDepletionHorizon)
            return null;

        if (resetIn is { } r)
        {
            if (r <= TimeSpan.Zero || eta >= r)
                return null;
        }

        return eta;
    }

    public AgyQuotaProvider()
        : this(
            pluginDataDirs:
            [
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".gemini", "antigravity", "plugin_data", "shima-quota-sync"),
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".gemini", "antigravity", "plugin_data", "agy-powertools"),
            ],
            conversationsDir: Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".gemini", "antigravity", "conversations"),
            clockMs: null,
            isHostProcessAlive: null)
    {
    }

    internal AgyQuotaProvider(
        string pluginDataDir,
        string conversationsDir,
        Func<long>? clockMs = null,
        Func<bool>? isHostProcessAlive = null)
        : this(
            pluginDataDirs: [pluginDataDir],
            conversationsDir: conversationsDir,
            clockMs: clockMs,
            isHostProcessAlive: isHostProcessAlive)
    {
    }

    internal AgyQuotaProvider(
        IReadOnlyList<string> pluginDataDirs,
        string conversationsDir,
        Func<long>? clockMs = null,
        Func<bool>? isHostProcessAlive = null)
    {
        var dirs = new List<string>(pluginDataDirs?.Count ?? 0);
        if (pluginDataDirs is not null)
        {
            foreach (var dir in pluginDataDirs)
            {
                if (!string.IsNullOrWhiteSpace(dir))
                    dirs.Add(dir);
            }
        }
        _pluginDataDirs = [.. dirs];
        _watchers = new FileSystemWatcher?[_pluginDataDirs.Length];
        _conversationsDir = conversationsDir;
        _clockMs = clockMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _isHostProcessAlive = isHostProcessAlive;
        _usageReader = new AgyUsageReader(isHostProcessAlive, OnHostProcessExit);

        _pollTimer = new Timer(_ => OnPollTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _fastProbeTimer = new Timer(_ => OnFastProbeTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _debounceTimer = new Timer(_ => RequestRefresh(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _walDebounceTimer = new Timer(_ => RequestFastProbe(bypassHostAliveCache: true), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _resetTimer = new Timer(_ => OnResetBoundaryTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _stopDebounceTimer = new Timer(_ => OnStopDebounceTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _toastRestoreTimer = new Timer(_ => OnToastRestoreTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public Task StartAsync()
    {
        lock (_stateGate)
        {
            if (_disposed || _started) return Task.CompletedTask;
            _started = true;
            if (!_languageSubscribed)
            {
                Loc.Changed += OnLanguageChanged;
                _languageSubscribed = true;
            }
        }

        TryAttachWatcher();
        TryAttachWalWatcher();

        try { _pollTimer.Change(PollInterval, PollInterval); }
        catch (ObjectDisposedException) { }

        lock (_stateGate)
        {
            _fastProbeIdleCadence = false;
            try { _fastProbeTimer.Change(FastProbeInterval, FastProbeInterval); }
            catch (ObjectDisposedException) { }
        }

        RequestRefresh();
        return Task.CompletedTask;
    }

    public void Stop()
    {
        bool shouldNotifyStopped;
        lock (_stateGate)
        {
            var wasRunning = _runningDebounce.IsRunning;
            var hadSnapshot = _currentSnapshot is not null;
            _started = false;
            if (_languageSubscribed)
            {
                Loc.Changed -= OnLanguageChanged;
                _languageSubscribed = false;
            }
            _refreshPending = false;
            _fastProbePending = false;
            _fastProbeBypassHostCache = false;
            _emittedRunningActivity = false;
            _transientToastUntilMs = 0;
            _baselineEstablished = false;
            _lastActiveAccountKey = null;
            _lastWindowByBucket.Clear();
            _drainHistory.Clear();
            _altFiveHourReadyState.Clear();
            _activePoolDropState.Clear();
            _contextTracks.Clear();
            _alertedCriticalCycles.Clear();
            _alertedRefillCycles.Clear();
            _rawSnapshot = null;
            _incompleteQuotaReads = 0;
            _lastFastProbeCommitTicks = 0;
            _lastHostExitTicks = 0;
            _usageReader.StopHostWatch();
            _usageReader = new AgyUsageReader(_isHostProcessAlive, OnHostProcessExit);
            _runningDebounce.Reset();
            _currentSnapshot = null;
            shouldNotifyStopped = !_disposed && (wasRunning || hadSnapshot);
        }

        try { _pollTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }

        try { _fastProbeTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }

        try { _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }

        try { _walDebounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }

        try { _resetTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }

        try { _stopDebounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }

        try { _toastRestoreTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }

        DetachWatcher();
        DetachWalWatcher();

        if (shouldNotifyStopped)
        {
            SnapshotChanged?.Invoke(null);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _pollTimer.Dispose();
        _fastProbeTimer.Dispose();
        _debounceTimer.Dispose();
        _walDebounceTimer.Dispose();
        _resetTimer.Dispose();
        _stopDebounceTimer.Dispose();
        _toastRestoreTimer.Dispose();
    }

    private void OnLanguageChanged(UiLanguage _)
    {
        AgyQuotaSnapshot? snapshot;
        IslandActivity? liveActivity = null;
        var shouldEmitActivity = false;
        var nowMs = _clockMs();

        lock (_stateGate)
        {
            if (_disposed || !_started || _currentSnapshot is null) return;
            snapshot = _currentSnapshot;

            if (_emittedRunningActivity && _runningDebounce.IsRunning && nowMs >= _transientToastUntilMs)
            {
                liveActivity = BuildActivityForSnapshot(snapshot, nowMs, ActivityPriority.Normal);
                shouldEmitActivity = liveActivity is not null;
            }
        }

        if (!_disposed && ReferenceEquals(snapshot, CurrentSnapshot))
        {
            SnapshotChanged?.Invoke(snapshot);
            if (shouldEmitActivity)
                ActivityChanged?.Invoke(liveActivity);
        }
    }

    public void RequestRefresh()
    {
        var shouldStart = false;
        lock (_stateGate)
        {
            if (_disposed || !_started) return;
            if (_refreshRunning)
            {
                _refreshPending = true;
                return;
            }
            _refreshRunning = true;
            _refreshPending = false;
            shouldStart = true;
        }

        if (shouldStart)
            _ = Task.Run(RunRefreshLoop);
    }

    /// <summary>
    /// Formats the collapsed pill title for zero, one, or multiple concurrent running conversations:
    /// - 0 running: <paramref name="activeModelShortName"/> or <c>"AGY Quota"</c>
    /// - 1 distinct model: <c>ShortName</c> (n=1) or <c>"{ShortName} ×{n}"</c> (n&gt;1)
    /// - 2 distinct models: <c>"{ModelA} + {ModelB}"</c> (concise base names with <c>" ×{n}"</c> if count&gt;1)
    /// - &gt;2 distinct models: <c>"{ModelA} + {ModelB} +{extraDistinctCount}"</c>
    /// </summary>
    public static string FormatRunningTitle(
        IReadOnlyList<AgyRunningConversation>? running,
        string? activeModelShortName)
    {
        if (running is null || running.Count == 0)
        {
            return !string.IsNullOrWhiteSpace(activeModelShortName)
                ? activeModelShortName.Trim()
                : Loc.Island.AgyTitle;
        }

        var groups = new List<(string ShortName, int Count)>();
        var indexByShort = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var conv in running)
        {
            var label = !string.IsNullOrWhiteSpace(conv.ShortName)
                ? conv.ShortName.Trim()
                : AgyQuotaFormat.ShortenModelName(conv.ModelName);

            if (string.IsNullOrWhiteSpace(label))
                label = "AGY";

            if (indexByShort.TryGetValue(label, out var existingIdx))
            {
                var prev = groups[existingIdx];
                groups[existingIdx] = (prev.ShortName, prev.Count + 1);
            }
            else
            {
                indexByShort[label] = groups.Count;
                groups.Add((label, 1));
            }
        }

        if (groups.Count == 0)
        {
            return !string.IsNullOrWhiteSpace(activeModelShortName)
                ? activeModelShortName.Trim()
                : Loc.Island.AgyTitle;
        }

        if (groups.Count == 1)
        {
            var (name, count) = groups[0];
            return count > 1 ? $"{name} ×{count}" : name;
        }

        var first = groups[0];
        var second = groups[1];
        var base0 = StripEffortSuffix(first.ShortName);
        var base1 = StripEffortSuffix(second.ShortName);
        var useBase = !string.Equals(base0, base1, StringComparison.OrdinalIgnoreCase);

        var part0 = FormatGroupedPart(useBase ? base0 : first.ShortName, first.Count);
        var part1 = FormatGroupedPart(useBase ? base1 : second.ShortName, second.Count);

        if (groups.Count == 2)
            return $"{part0} + {part1}";

        var extraDistinct = groups.Count - 2;
        return $"{part0} + {part1} +{extraDistinct}";
    }

    public IslandActivity? BuildPeek()
    {
        var snapshot = CurrentSnapshot;
        if (snapshot is null) return null;

        return BuildActivityForSnapshot(snapshot, _clockMs(), ActivityPriority.High);
    }

    private static IslandActivity? BuildActivityForSnapshot(
        AgyQuotaSnapshot snapshot,
        long nowMs,
        ActivityPriority priority)
    {
        if (!snapshot.HasQuotaData || snapshot.LowestWindow is null)
        {
            var hasModels = snapshot.Running.Count > 0
                || !string.IsNullOrWhiteSpace(snapshot.ActiveModelName)
                || !string.IsNullOrWhiteSpace(snapshot.ActiveModelShortName)
                || snapshot.TopModels.Count > 0;
            if (!hasModels) return null;

            string fallbackTitle;
            string fallbackSubtitle;
            Color? fallbackAccent;

            if (snapshot.Running.Count > 0)
            {
                fallbackTitle = FormatRunningTitle(snapshot.Running, snapshot.ActiveModelShortName);
                if (snapshot.Running.Count == 1 && snapshot.RunningTasks.Count >= 1)
                {
                    var task = snapshot.RunningTasks[0];
                    var phase = Loc.Island.AgyPhaseLabel(task.Phase);
                    var elapsed = AgyQuotaFormat.FormatShortDuration(task.Elapsed);
                    fallbackSubtitle = string.IsNullOrEmpty(elapsed) ? phase : $"{phase} · {elapsed}";
                }
                else
                {
                    fallbackSubtitle = Loc.Island.AgyRunningCount(snapshot.Running.Count);
                }
                fallbackAccent = ToneOkColor;
            }
            else
            {
                fallbackTitle = !string.IsNullOrWhiteSpace(snapshot.ActiveModelShortName)
                    ? snapshot.ActiveModelShortName.Trim()
                    : !string.IsNullOrWhiteSpace(snapshot.ActiveModelName)
                        ? AgyQuotaFormat.ShortenModelName(snapshot.ActiveModelName)
                        : Loc.Island.AgyNativeTitle;

                long totalTokens = 0;
                foreach (var m in snapshot.TopModels)
                    totalTokens += Math.Max(0L, m.TotalTokens);

                fallbackSubtitle = totalTokens > 0
                    ? Loc.Island.AgyPillLocalUsage(AgyQuotaFormat.FormatTokens(totalTokens))
                    : Loc.Island.AgyIdle;
                fallbackAccent = null;
            }

            return new IslandActivity
            {
                Id = "agy-quota:peek",
                ProviderId = ProviderKey,
                Priority = priority,
                Glyph = Glyph,
                Title = fallbackTitle,
                Subtitle = fallbackSubtitle,
                Progress = null,
                AccentColor = fallbackAccent,
                WantsMainSlot = true,
                MainSlotWeight = priority == ActivityPriority.Normal ? IslandSlotWeights.BackgroundTask : null,
            };
        }

        // Pool selection priority:
        // 1. If running conversations exist, consider ONLY pools matching the distinct running PoolKeys.
        // 2. Else if ActiveModelName is known, filter to that model's pool (when that pool has data).
        // 3. Else fall back to global tightest pool.
        AgyPoolWindow? bestLowest = null;
        string? bestPoolShort = null;

        if (snapshot.Running.Count > 0)
        {
            var runningPools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var conv in snapshot.Running)
            {
                if (!string.IsNullOrWhiteSpace(conv.PoolKey))
                    runningPools.Add(conv.PoolKey);
            }

            if (runningPools.Count > 0)
            {
                foreach (var pool in snapshot.Pools)
                {
                    if (!runningPools.Contains(pool.Key)) continue;
                    ConsiderLiveWindow(pool, pool.Window5h, nowMs, ref bestLowest, ref bestPoolShort);
                    ConsiderLiveWindow(pool, pool.WindowWeekly, nowMs, ref bestLowest, ref bestPoolShort);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(snapshot.ActiveModelName))
        {
            var activePoolKey = AgyQuotaFormat.ClassifyModelPool(snapshot.ActiveModelName);
            foreach (var pool in snapshot.Pools)
            {
                if (!string.Equals(pool.Key, activePoolKey, StringComparison.OrdinalIgnoreCase)) continue;
                ConsiderLiveWindow(pool, pool.Window5h, nowMs, ref bestLowest, ref bestPoolShort);
                ConsiderLiveWindow(pool, pool.WindowWeekly, nowMs, ref bestLowest, ref bestPoolShort);
            }
        }

        if (bestLowest is null)
        {
            foreach (var pool in snapshot.Pools)
            {
                ConsiderLiveWindow(pool, pool.Window5h, nowMs, ref bestLowest, ref bestPoolShort);
                ConsiderLiveWindow(pool, pool.WindowWeekly, nowMs, ref bestLowest, ref bestPoolShort);
            }
        }

        if (bestLowest is null)
            return null;

        var poolTag = CompactPoolLabel(bestPoolShort ?? snapshot.LowestPoolShortName);
        var windowTag = string.Equals(bestLowest.WindowKind, "weekly", StringComparison.OrdinalIgnoreCase)
            ? "7d"
            : bestLowest.WindowKind;
        var pctText = AgyQuotaFormat.FormatCompactPercent(bestLowest.EffectiveFraction);
        var cdText = AgyQuotaFormat.FormatCountdownWithResetUtc8(bestLowest.ResetTimeMs, nowMs, bestLowest.IsReset);
        var subtitle = string.IsNullOrEmpty(cdText)
            ? $"{poolTag} {windowTag} {pctText}"
            : $"{poolTag} {windowTag} {pctText} · {cdText}";

        var title = FormatRunningTitle(snapshot.Running, snapshot.ActiveModelShortName);

        return new IslandActivity
        {
            Id = "agy-quota:peek",
            ProviderId = ProviderKey,
            Priority = priority,
            Glyph = Glyph,
            Title = title,
            Subtitle = subtitle,
            Progress = bestLowest.EffectiveFraction,
            AccentColor = ToneToColor(bestLowest.Tone),
            WantsMainSlot = true,
            MainSlotWeight = priority == ActivityPriority.Normal ? IslandSlotWeights.BackgroundTask : null,
        };
    }

    internal static AgyQuotaSnapshot CreateDemoSnapshot(long nowMs)
    {
        const long HourMs = 60L * 60 * 1000;
        const long DayMs = 24L * HourMs;
        var syncMs = nowMs - (2L * 60 * 1000);
        var standbySyncMs = nowMs - (3L * HourMs);

        var gem5h = new AgyPoolWindow(
            BucketId: "gemini-5h",
            WindowKind: "5h",
            RawFraction: 0.589,
            EffectiveFraction: 0.589,
            ResetTimeMs: nowMs + (4L * HourMs) + (27L * 60 * 1000),
            LastSampleAtMs: syncMs,
            IsReset: false,
            Tone: AgyQuotaTone.Ok,
            ObservedTokens: 14_950_000,
            ObservedRequests: 90);

        var gemWeekly = new AgyPoolWindow(
            BucketId: "gemini-weekly",
            WindowKind: "weekly",
            RawFraction: 0.627,
            EffectiveFraction: 0.627,
            ResetTimeMs: nowMs + (6L * DayMs) + (7L * HourMs),
            LastSampleAtMs: syncMs,
            IsReset: false,
            Tone: AgyQuotaTone.Ok,
            ObservedTokens: 52_450_000,
            ObservedRequests: 289);

        var tp5h = new AgyPoolWindow(
            BucketId: "3p-5h",
            WindowKind: "5h",
            RawFraction: 0.08,
            EffectiveFraction: 0.08,
            ResetTimeMs: nowMs + HourMs + (5L * 60 * 1000),
            LastSampleAtMs: syncMs,
            IsReset: false,
            Tone: AgyQuotaTone.Critical,
            ObservedTokens: 425_200,
            ObservedRequests: 7);

        var tpWeekly = new AgyPoolWindow(
            BucketId: "3p-weekly",
            WindowKind: "weekly",
            RawFraction: 0.50,
            EffectiveFraction: 0.50,
            ResetTimeMs: nowMs + (5L * DayMs) + (18L * HourMs),
            LastSampleAtMs: syncMs,
            IsReset: false,
            Tone: AgyQuotaTone.Ok,
            ObservedTokens: 2_390_000,
            ObservedRequests: 67);

        var pools = new AgyPoolGroup[]
        {
            new("gemini", "Gemini", "Gemini", gem5h, gemWeekly),
            new("3p", "Claude", "3P", tp5h, tpWeekly),
        };

        var standbyGem5h = new AgyPoolWindow(
            BucketId: "gemini-5h",
            WindowKind: "5h",
            RawFraction: 0.49,
            EffectiveFraction: 1.0,
            ResetTimeMs: nowMs - (2L * HourMs),
            LastSampleAtMs: standbySyncMs,
            IsReset: true,
            Tone: AgyQuotaTone.Ok,
            ObservedTokens: 18_200_000,
            ObservedRequests: 112);

        var standbyGemWeekly = new AgyPoolWindow(
            BucketId: "gemini-weekly",
            WindowKind: "weekly",
            RawFraction: 0.11,
            EffectiveFraction: 0.11,
            ResetTimeMs: nowMs + (3L * DayMs) + (13L * HourMs),
            LastSampleAtMs: standbySyncMs,
            IsReset: false,
            Tone: AgyQuotaTone.Warning,
            ObservedTokens: 64_100_000,
            ObservedRequests: 310);

        var standbyTp5h = new AgyPoolWindow(
            BucketId: "3p-5h",
            WindowKind: "5h",
            RawFraction: 0.30,
            EffectiveFraction: 1.0,
            ResetTimeMs: nowMs - (2L * HourMs),
            LastSampleAtMs: standbySyncMs,
            IsReset: true,
            Tone: AgyQuotaTone.Ok,
            ObservedTokens: 920_000,
            ObservedRequests: 14);

        var standbyTpWeekly = new AgyPoolWindow(
            BucketId: "3p-weekly",
            WindowKind: "weekly",
            RawFraction: 0.0,
            EffectiveFraction: 0.0,
            ResetTimeMs: nowMs + (4L * DayMs) + HourMs,
            LastSampleAtMs: standbySyncMs,
            IsReset: false,
            Tone: AgyQuotaTone.Critical,
            ObservedTokens: 4_800_000,
            ObservedRequests: 82);

        var standbyPools = new AgyPoolGroup[]
        {
            new("gemini", "Gemini", "Gemini", standbyGem5h, standbyGemWeekly),
            new("3p", "Claude", "3P", standbyTp5h, standbyTpWeekly),
        };

        var accounts = new AgyAccountQuota[]
        {
            new(Index: 1, Label: "Account 1", IsActive: false, Pools: standbyPools, LastSampleAtMs: standbySyncMs),
            new(Index: 2, Label: "Account 2", IsActive: true, Pools: pools, LastSampleAtMs: syncMs),
        };

        var running = new AgyRunningConversation[]
        {
            new("demo-conv-1", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "generating"),
            new("demo-conv-2", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "tool"),
            new("demo-conv-3", "Claude Opus 5.5 (High)", "Opus 5.5 · High", "3p", "generating"),
        };

        var demoCtx1 = new AgyContextWindowSnapshot(
            UsedTokens: 172_381,
            MaxContextTokens: 1_000_000,
            Categories:
            [
                new(AgyContextCategoryKind.ChatMessages, false, 147_000),
                new(AgyContextCategoryKind.SystemPrompt, true, 8_000),
                new(AgyContextCategoryKind.Tools, true, 7_200),
                new(AgyContextCategoryKind.McpTools, true, 5_400),
                new(AgyContextCategoryKind.Skills, true, 4_600),
                new(AgyContextCategoryKind.Rules, true, 181),
            ],
            SampledAtMs: nowMs);

        var demoCtx2 = new AgyContextWindowSnapshot(
            UsedTokens: 822_000,
            MaxContextTokens: 1_000_000,
            Categories:
            [
                new(AgyContextCategoryKind.ChatMessages, false, 780_000),
                new(AgyContextCategoryKind.SystemPrompt, true, 16_000),
                new(AgyContextCategoryKind.Tools, true, 12_000),
                new(AgyContextCategoryKind.McpTools, true, 8_000),
                new(AgyContextCategoryKind.Skills, true, 6_000),
            ],
            SampledAtMs: nowMs,
            TokensPerMinute: 4_200,
            EstimatedTimeToFull: TimeSpan.FromMinutes(42));

        var demoCtx3 = new AgyContextWindowSnapshot(
            UsedTokens: 932_000,
            MaxContextTokens: 1_000_000,
            Categories:
            [
                new(AgyContextCategoryKind.ChatMessages, false, 895_000),
                new(AgyContextCategoryKind.SystemPrompt, true, 14_000),
                new(AgyContextCategoryKind.Tools, true, 11_000),
                new(AgyContextCategoryKind.McpTools, true, 7_000),
                new(AgyContextCategoryKind.Skills, true, 5_000),
            ],
            SampledAtMs: nowMs,
            TokensPerMinute: 6_800,
            EstimatedTimeToFull: TimeSpan.FromMinutes(10));

        var runningTasks = new AgyRunningTaskInfo[]
        {
            new("#1A2B3C", "Generating", TimeSpan.FromSeconds(48), "G4 Neon · XHigh",
                Context: demoCtx1,
                Checklist: new AgyTaskChecklistProgress(3, 1, 1, 0, 0, 5, 18)),
            new("#2B3C4D", "Tool", TimeSpan.FromSeconds(19), "G4 Neon · XHigh",
                Context: demoCtx2,
                Checklist: new AgyTaskChecklistProgress(2, 1, 1, 0, 0, 4, 12)),
            new("#3C4D5E", "Thinking", TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(5), "Opus 5.5 · High",
                Context: demoCtx3,
                Checklist: null),
        };

        var topModels = new AgyModelUsage[]
        {
            new("Gemini 3.8 Flash (High)", AgyQuotaFormat.ShortenModelName("Gemini 3.8 Flash (High)"), "gemini", 1187, 125_050_000, nowMs - (15L * 60 * 1000), false),
            new("Gemini 4 Hydrogen (XHigh)", AgyQuotaFormat.ShortenModelName("Gemini 4 Hydrogen (XHigh)"), "gemini", 419, 107_670_000, nowMs - (4L * 60 * 1000), false),
            new("Gemini 4 Neon (XHigh)", AgyQuotaFormat.ShortenModelName("Gemini 4 Neon (XHigh)"), "gemini", 135, 27_500_000, nowMs - 30_000, true),
            new("Claude Sonnet 5.5 (Medium)", AgyQuotaFormat.ShortenModelName("Claude Sonnet 5.5 (Medium)"), "3p", 14, 425_200, nowMs - (30L * 60 * 1000), false),
        };

        return new AgyQuotaSnapshot(
            Pools: pools,
            LowestWindow: tp5h,
            LowestPoolShortName: "3P",
            OverallTone: AgyQuotaTone.Critical,
            ActiveModelName: "Gemini 4 Neon (XHigh)",
            ActiveModelShortName: "G4 Neon · XHigh",
            TopModels: topModels,
            LastQuotaSyncMs: syncMs,
            BuiltAtMs: nowMs,
            HasQuotaData: true,
            Running: running,
            Accounts: accounts,
            RunningTasks: runningTasks);
    }

    internal AgyQuotaSnapshot RefreshNowForTest() => ExecuteSingleRefresh();

    internal AgyFastProbeResult FastProbeNowForTest() => ExecuteFastProbe(bypassHostAliveCache: true);

    /// <summary>
    /// Applies a snapshot transition against this provider's notification and milestone state machines
    /// without touching the filesystem. Used by unit tests to verify startup suppression,
    /// 5h refill toasts, critical crossing alerts, rapid-drain ETA, and milestones deterministically.
    /// </summary>
    internal IslandActivity? EvaluateTransitionForTest(AgyQuotaSnapshot snapshot, long nowMs)
    {
        IslandActivity? activity;
        List<AgyMilestoneEvent> milestones;

        lock (_stateGate)
        {
            var enriched = EnrichSnapshotLocked(snapshot, nowMs);
            var enrichedTasks = EnrichRunningTasksContextLocked(enriched.RunningTasks, nowMs, out var contextMilestones);
            if (!ReferenceEquals(enrichedTasks, enriched.RunningTasks))
                enriched = enriched with { RunningTasks = enrichedTasks };
            _rawSnapshot = enriched;
            enriched = ApplyAliasesLocked(enriched);
            _currentSnapshot = enriched;
            activity = EvaluateNotificationsLocked(enriched, nowMs, out milestones);
            if (contextMilestones.Count > 0)
                milestones.AddRange(contextMilestones);
        }

        if (!_disposed && milestones.Count > 0)
        {
            foreach (var milestone in milestones)
                MilestoneTriggered?.Invoke(milestone);
        }

        return activity;
    }

    /// <summary>
    /// Advances the debounced running state machine deterministically with a synthetic timestamp
    /// (immediate on stopped -&gt; running, 4s hold on running -&gt; stopped) and fires
    /// <see cref="SnapshotChanged"/> whenever <see cref="IsRunning"/> flips.
    /// </summary>
    internal bool EvaluateRunningDebounceForTest(bool rawRunning, long nowMs)
    {
        bool isRunning;
        bool changed;
        AgyQuotaSnapshot? snapshot;
        bool shouldEmitActivity = false;
        IslandActivity? activityToEmit = null;

        lock (_stateGate)
        {
            (isRunning, changed, _) = _runningDebounce.Update(rawRunning, nowMs);
            snapshot = _currentSnapshot;

            if (snapshot is not null && nowMs >= _transientToastUntilMs)
            {
                if (isRunning)
                {
                    var live = BuildActivityForSnapshot(snapshot, nowMs, ActivityPriority.Normal);
                    if (live is not null)
                    {
                        _emittedRunningActivity = true;
                        shouldEmitActivity = true;
                        activityToEmit = live;
                    }
                    else if (_emittedRunningActivity)
                    {
                        _emittedRunningActivity = false;
                        shouldEmitActivity = true;
                        activityToEmit = null;
                    }
                }
                else if (_emittedRunningActivity)
                {
                    _emittedRunningActivity = false;
                    shouldEmitActivity = true;
                    activityToEmit = null;
                }
            }
        }

        if (!_disposed)
        {
            if (changed) SnapshotChanged?.Invoke(snapshot);
            if (shouldEmitActivity) ActivityChanged?.Invoke(activityToEmit);
        }

        return isRunning;
    }

    /// <summary>
    /// Computes the exact delay in milliseconds until the nearest upcoming incomplete 5h
    /// bucket's <c>ResetTimeMs + 1000ms</c> (if within 6 hours), or <c>null</c> if none.
    /// </summary>
    internal static long? ComputeNext5hResetDelayMs(AgyQuotaSnapshot snapshot, long nowMs)
    {
        if (!snapshot.HasQuotaData) return null;

        long? nearestTargetMs = null;

        static void Consider5hPool(AgyPoolGroup pool, long nowMs, ref long? nearest)
        {
            var w = pool.Window5h;
            if (w is null || w.WindowKind != "5h") return;
            if (w.IsReset || w.EffectiveFraction >= RefillCompleteThreshold) return;
            if (w.ResetTimeMs is not { } rt || rt <= nowMs) return;

            var remainingMs = rt - nowMs;
            if (remainingMs > ResetTimerHorizonMs) return;

            var targetMs = rt + ResetTimerGraceMs;
            if (nearest is null || targetMs < nearest.Value)
                nearest = targetMs;
        }

        foreach (var pool in snapshot.Pools)
            Consider5hPool(pool, nowMs, ref nearestTargetMs);

        foreach (var acct in snapshot.Accounts)
        {
            foreach (var pool in acct.Pools)
                Consider5hPool(pool, nowMs, ref nearestTargetMs);
        }

        if (nearestTargetMs is not { } target) return null;
        return Math.Max(250L, target - nowMs);
    }

    private void OnPollTimer()
    {
        if (_disposed) return;

        bool started;
        bool needWatcher;
        bool needWalWatcher;
        lock (_stateGate)
        {
            started = _started;
            needWatcher = false;
            for (var i = 0; i < _watchers.Length; i++)
            {
                if (_watchers[i] is null)
                {
                    needWatcher = true;
                    break;
                }
            }
            needWalWatcher = _walWatcher is null;
        }

        if (!started) return;
        if (needWatcher) TryAttachWatcher();
        if (needWalWatcher) TryAttachWalWatcher();
        RequestRefresh();
    }

    private void OnFastProbeTimer()
    {
        if (_disposed) return;
        lock (_stateGate)
        {
            if (!_started) return;
        }
        RequestFastProbe();
    }

    private void OnResetBoundaryTimer()
    {
        if (_disposed) return;
        lock (_stateGate)
        {
            if (!_started) return;
        }
        RequestRefresh();
    }

    private void OnStopDebounceTimer()
    {
        if (_disposed) return;
        lock (_stateGate)
        {
            if (!_started) return;
        }
        RequestFastProbe();
    }

    private void OnToastRestoreTimer()
    {
        if (_disposed) return;
        lock (_stateGate)
        {
            if (!_started) return;
        }
        RequestFastProbe();
    }

    private void TryAttachWatcher()
    {
        if (_disposed || _pluginDataDirs.Length == 0)
            return;

        for (var i = 0; i < _pluginDataDirs.Length; i++)
        {
            var dir = _pluginDataDirs[i];
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            lock (_stateGate)
            {
                if (_disposed || !_started) return;
                if (_watchers[i] is not null) continue;
            }

            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(dir, "*.json")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true,
                };

                watcher.Changed += OnFileEvent;
                watcher.Created += OnFileEvent;
                watcher.Renamed += OnFileRenamed;
                watcher.Error += OnWatcherError;

                lock (_stateGate)
                {
                    if (_disposed || !_started || _watchers[i] is not null)
                    {
                        DisposeWatcher(watcher);
                        continue;
                    }
                    _watchers[i] = watcher;
                    watcher = null;
                }
            }
            catch
            {
                if (watcher is not null) DisposeWatcher(watcher);
            }
        }
    }

    private void DetachWatcher()
    {
        FileSystemWatcher?[] toDispose;
        lock (_stateGate)
        {
            toDispose = new FileSystemWatcher?[_watchers.Length];
            for (var i = 0; i < _watchers.Length; i++)
            {
                toDispose[i] = _watchers[i];
                _watchers[i] = null;
            }
        }

        foreach (var watcher in toDispose)
        {
            if (watcher is not null)
                DisposeWatcher(watcher);
        }
    }

    private void DisposeWatcher(FileSystemWatcher watcher)
    {
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnFileEvent;
            watcher.Created -= OnFileEvent;
            watcher.Renamed -= OnFileRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        catch
        {
            // Ignore shutdown races.
        }
    }

    private void TryAttachWalWatcher()
    {
        if (_disposed || string.IsNullOrWhiteSpace(_conversationsDir) || !Directory.Exists(_conversationsDir))
            return;

        lock (_stateGate)
        {
            if (_disposed || !_started || _walWatcher is not null) return;
        }

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(_conversationsDir, "*.db-wal")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };

            watcher.Changed += OnWalFileEvent;
            watcher.Created += OnWalFileEvent;
            watcher.Deleted += OnWalFileEvent;
            watcher.Renamed += OnWalFileRenamed;
            watcher.Error += OnWalWatcherError;

            lock (_stateGate)
            {
                if (_disposed || !_started || _walWatcher is not null)
                {
                    DisposeWalWatcher(watcher);
                    return;
                }
                _walWatcher = watcher;
                watcher = null;
            }
        }
        catch
        {
            if (watcher is not null) DisposeWalWatcher(watcher);
        }
    }

    private void DetachWalWatcher()
    {
        FileSystemWatcher? watcher;
        lock (_stateGate)
        {
            watcher = _walWatcher;
            _walWatcher = null;
        }

        if (watcher is not null)
            DisposeWalWatcher(watcher);
    }

    private void DisposeWalWatcher(FileSystemWatcher watcher)
    {
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnWalFileEvent;
            watcher.Created -= OnWalFileEvent;
            watcher.Deleted -= OnWalFileEvent;
            watcher.Renamed -= OnWalFileRenamed;
            watcher.Error -= OnWalWatcherError;
            watcher.Dispose();
        }
        catch
        {
            // Ignore shutdown races.
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (!IsWatchedQuotaFile(e.Name)) return;
        ScheduleDebouncedRefresh();
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (!IsWatchedQuotaFile(e.Name) && !IsWatchedQuotaFile(e.OldName)) return;
        ScheduleDebouncedRefresh();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        FileSystemWatcher? errored = null;
        lock (_stateGate)
        {
            for (var i = 0; i < _watchers.Length; i++)
            {
                if (ReferenceEquals(_watchers[i], sender))
                {
                    errored = _watchers[i];
                    _watchers[i] = null;
                    break;
                }
            }
        }

        if (errored is not null)
            DisposeWatcher(errored);
        else
            DetachWatcher();
    }

    private void OnWalFileEvent(object sender, FileSystemEventArgs e)
    {
        _usageReader.NotifyWalHint(e.FullPath);
        ScheduleDebouncedWalProbe();
    }

    private void OnWalFileRenamed(object sender, RenamedEventArgs e)
    {
        _usageReader.NotifyWalHint(e.FullPath);
        ScheduleDebouncedWalProbe();
    }

    private void OnWalWatcherError(object sender, ErrorEventArgs e)
    {
        DetachWalWatcher();
    }

    private static bool IsWatchedQuotaFile(string? name) =>
        string.Equals(name, "quota-samples.json", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "account-timeline.json", StringComparison.OrdinalIgnoreCase);

    private void ScheduleDebouncedRefresh()
    {
        if (_disposed) return;
        try { _debounceTimer.Change(WatcherDebounce, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    private void ScheduleDebouncedWalProbe()
    {
        if (_disposed) return;
        bool alreadyRunning;
        lock (_stateGate)
        {
            alreadyRunning = _runningDebounce.IsRunning;
        }
        var delay = alreadyRunning ? ActiveWalWatcherDebounce : WalWatcherDebounce;
        try { _walDebounceTimer.Change(delay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    private void OnHostProcessExit(AgyUsageReader reader)
    {
        lock (_stateGate)
        {
            if (_disposed || !_started || !ReferenceEquals(reader, _usageReader))
                return;
        }
        RequestFastProbe(bypassHostAliveCache: true);
    }

    private void RequestFastProbe(bool bypassHostAliveCache = false)
    {
        var shouldStart = false;
        lock (_stateGate)
        {
            if (_disposed || !_started) return;
            if (bypassHostAliveCache)
                _fastProbeBypassHostCache = true;

            if (_fastProbeRunning)
            {
                _fastProbePending = true;
                return;
            }

            _fastProbeRunning = true;
            _fastProbePending = false;
            shouldStart = true;
        }

        if (shouldStart)
            _ = Task.Run(RunFastProbeLoop);
    }

    private void RunFastProbeLoop()
    {
        while (true)
        {
            bool bypass;
            lock (_stateGate)
            {
                if (_disposed || !_started)
                {
                    _fastProbeRunning = false;
                    _fastProbePending = false;
                    _fastProbeBypassHostCache = false;
                    return;
                }
                bypass = _fastProbeBypassHostCache;
                _fastProbeBypassHostCache = false;
            }

            try
            {
                var probe = ExecuteFastProbe(bypass, requireStarted: true);
                AdjustFastProbeCadence(probe.HostAlive);
            }
            catch (Exception ex)
            {
                Diag.Log($"[agy-quota-fast] 探测异常: {ex.GetType().Name}");
            }

            lock (_stateGate)
            {
                if (_disposed || !_started || !_fastProbePending)
                {
                    _fastProbeRunning = false;
                    _fastProbePending = false;
                    _fastProbeBypassHostCache = false;
                    return;
                }
                _fastProbePending = false;
            }
        }
    }

    /// <summary>宿主未运行时把定时探测退避到 IdleProbeInterval，宿主恢复后回到 FastProbeInterval（仅在切换时改动定时器）。</summary>
    private void AdjustFastProbeCadence(bool hostAlive)
    {
        lock (_stateGate)
        {
            if (_disposed || !_started) return;
            var wantIdle = !hostAlive;
            if (wantIdle == _fastProbeIdleCadence) return;
            _fastProbeIdleCadence = wantIdle;
            var interval = wantIdle ? IdleProbeInterval : FastProbeInterval;
            try { _fastProbeTimer.Change(interval, interval); }
            catch (ObjectDisposedException) { }
        }
    }

    // 4 秒防抖只覆盖活跃宿主的步骤间隙。宿主已退出时，立即撤下活动并丢弃旧上下文基线。
    private (bool Running, bool Changed, long? Delay) UpdateRunningLocked(bool rawRunning, long nowMs, bool? hostAlive)
    {
        if (hostAlive != false) return _runningDebounce.Update(rawRunning, nowMs);

        _lastHostExitTicks = Stopwatch.GetTimestamp();
        var wasRunning = _runningDebounce.IsRunning;
        if (wasRunning || _contextTracks.Count > 0)
            _usageReader.MarkHostExited(nowMs);
        _contextTracks.Clear();
        _runningDebounce.Reset();
        return (false, wasRunning, null);
    }

    private AgyFastProbeResult ExecuteFastProbe(bool bypassHostAliveCache = false, bool requireStarted = false)
    {
        var probeStartTicks = Stopwatch.GetTimestamp();
        var nowMs = _clockMs();
        string? knownActiveModel;
        AgyUsageReader reader;
        lock (_stateGate)
        {
            if (_disposed || (requireStarted && !_started))
                return new AgyFastProbeResult([], 0, 0, 0, 0, false);
            reader = _usageReader;
            knownActiveModel = _currentSnapshot?.ActiveModelName;
        }

        var probe = reader.ProbeRunningConversations(
            _conversationsDir,
            nowMs,
            fallbackModelName: knownActiveModel,
            isHostProcessAlive: null,
            bypassHostAliveCache: bypassHostAliveCache);

        AgyQuotaSnapshot? snapshotToEmit = null;
        var shouldEmitSnapshot = false;
        IslandActivity? activityToEmit = null;
        var shouldEmitActivity = false;
        long? stopTimerDelayMs = null;
        var shouldArmStopTimer = false;
        var shouldTriggerFullRefresh = false;
        var shouldLog = false;
        bool debouncedRunning;
        bool debouncedChanged;
        List<AgyMilestoneEvent>? contextMilestones = null;

        lock (_stateGate)
        {
            if (_disposed || reader != _usageReader || (requireStarted && !_started)) return probe;
            // A full refresh may have observed shutdown while this probe was reading the WAL.
            if (probe.HostAlive && _lastHostExitTicks > probeStartTicks)
                return new AgyFastProbeResult([], 0, 0, 0, probe.ElapsedMs, false);

            var prevSnapshot = _currentSnapshot;
            var prevRunning = prevSnapshot?.Running ?? [];
            var prevTasks = prevSnapshot?.RunningTasks ?? [];
            var newRunning = probe.RunningConversations;
            var newTasks = EnrichRunningTasksContextLocked(probe.RunningTasks, nowMs, out contextMilestones);
            var runningChanged = !RunningListsEqual(prevRunning, newRunning)
                || !RunningTaskSignaturesEqual(prevTasks, newTasks);
            var anyStopped = HasStoppedConversation(prevRunning, newRunning);
            var effectiveRawRunning = newRunning.Count > 0 || newTasks.Count > 0;

            (debouncedRunning, debouncedChanged, stopTimerDelayMs) = UpdateRunningLocked(effectiveRawRunning, nowMs, probe.HostAlive);
            _lastFastProbeCommitTicks = Stopwatch.GetTimestamp();

            AgyQuotaSnapshot? effectiveSnapshot = prevSnapshot;
            if (runningChanged || debouncedChanged)
            {
                var concreteModel = FindFirstConcreteRunningModel(newRunning);
                if (prevSnapshot is not null)
                {
                    var nextActiveName = concreteModel?.ModelName ?? prevSnapshot.ActiveModelName;
                    var nextActiveShort = concreteModel is not null
                        ? (!string.IsNullOrWhiteSpace(concreteModel.ShortName)
                            ? concreteModel.ShortName
                            : AgyQuotaFormat.ShortenModelName(concreteModel.ModelName))
                        : prevSnapshot.ActiveModelShortName;

                    effectiveSnapshot = prevSnapshot with
                    {
                        Running = newRunning,
                        RunningTasks = newTasks,
                        BuiltAtMs = nowMs,
                        ActiveModelName = nextActiveName,
                        ActiveModelShortName = nextActiveShort,
                    };
                    _currentSnapshot = effectiveSnapshot;
                }
                else if (effectiveRawRunning)
                {
                    var empty = AgyQuotaParser.CreateEmptySnapshot(nowMs);
                    effectiveSnapshot = empty with
                    {
                        Running = newRunning,
                        RunningTasks = newTasks,
                        BuiltAtMs = nowMs,
                        ActiveModelName = concreteModel?.ModelName,
                        ActiveModelShortName = concreteModel is not null
                            ? (!string.IsNullOrWhiteSpace(concreteModel.ShortName)
                                ? concreteModel.ShortName
                                : AgyQuotaFormat.ShortenModelName(concreteModel.ModelName))
                            : null,
                    };
                    _currentSnapshot = effectiveSnapshot;
                }

                // Settings changes reapply the raw quota view, including the latest task state.
                if (_rawSnapshot is { } raw && effectiveSnapshot is not null)
                {
                    _rawSnapshot = raw with
                    {
                        Running = effectiveSnapshot.Running,
                        RunningTasks = effectiveSnapshot.RunningTasks,
                        BuiltAtMs = effectiveSnapshot.BuiltAtMs,
                        ActiveModelName = effectiveSnapshot.ActiveModelName,
                        ActiveModelShortName = effectiveSnapshot.ActiveModelShortName,
                    };
                }
                shouldEmitSnapshot = effectiveSnapshot is not null;
                snapshotToEmit = effectiveSnapshot;
                shouldLog = true;
            }

            if (effectiveSnapshot is not null && nowMs >= _transientToastUntilMs)
            {
                if (debouncedRunning)
                {
                    if (runningChanged || debouncedChanged || !_emittedRunningActivity)
                    {
                        var live = BuildActivityForSnapshot(effectiveSnapshot, nowMs, ActivityPriority.Normal);
                        if (live is not null)
                        {
                            _emittedRunningActivity = true;
                            activityToEmit = live;
                            shouldEmitActivity = true;
                        }
                        else if (_emittedRunningActivity)
                        {
                            _emittedRunningActivity = false;
                            activityToEmit = null;
                            shouldEmitActivity = true;
                        }
                    }
                }
                else if (_emittedRunningActivity)
                {
                    _emittedRunningActivity = false;
                    activityToEmit = null;
                    shouldEmitActivity = true;
                }
            }

            if (_started && (runningChanged || debouncedChanged || stopTimerDelayMs is not null))
            {
                shouldArmStopTimer = true;
            }

            if (_started && anyStopped)
            {
                shouldTriggerFullRefresh = true;
            }
        }

        if (shouldArmStopTimer && IsCurrentRun(reader))
        {
            try
            {
                _stopDebounceTimer.Change(
                    stopTimerDelayMs is { } stopMs ? TimeSpan.FromMilliseconds(Math.Max(20L, stopMs)) : Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException) { }
        }

        if (shouldLog)
        {
            Diag.Log(
                $"[agy-quota-fast] running={probe.RunningConversations.Count} isRun={debouncedRunning} "
                + $"wals={probe.ActiveWalFiles} probed={probe.ProbedDatabases} hit={probe.CacheHits} ms={probe.ElapsedMs}");
        }

        if (IsCurrentRun(reader))
        {
            if (shouldEmitSnapshot)
                SnapshotChanged?.Invoke(snapshotToEmit);
            if (shouldEmitActivity)
                ActivityChanged?.Invoke(activityToEmit);
            if (contextMilestones is { Count: > 0 } && ReferenceEquals(CurrentSnapshot, snapshotToEmit))
            {
                foreach (var milestone in contextMilestones)
                    MilestoneTriggered?.Invoke(milestone);
            }
        }

        if (shouldTriggerFullRefresh && IsCurrentRun(reader))
        {
            RequestRefresh();
        }

        return probe;
    }

    private void RunRefreshLoop()
    {
        while (true)
        {
            bool canRun;
            lock (_stateGate)
            {
                canRun = !_disposed && _started;
            }

            if (canRun)
            {
                try
                {
                    _ = ExecuteSingleRefresh(requireStarted: true);
                }
                catch (Exception ex)
                {
                    Diag.Log($"[agy-quota] 刷新异常: {ex.GetType().Name}");
                }
            }

            lock (_stateGate)
            {
                if (_disposed || !_started || !_refreshPending)
                {
                    _refreshRunning = false;
                    _refreshPending = false;
                    return;
                }
                _refreshPending = false;
            }
        }
    }

    /// <summary>
    /// 按优先级读取并合并所有本地额度目录（优先 shima-quota-sync，次选 agy-powertools）：
    /// 同账号按规范哈希去重并以最新采样为准（同刻优先靠前目录），同时保留仅存于历史源的备号。
    /// </summary>
    private AgyQuotaSnapshot ReadBestQuotaSnapshot(long nowMs, out bool incomplete)
    {
        var sources = new List<(string QuotaSamplesPath, string? TimelinePath)>(_pluginDataDirs.Length);
        for (var i = 0; i < _pluginDataDirs.Length; i++)
        {
            var dir = _pluginDataDirs[i];
            if (string.IsNullOrWhiteSpace(dir)) continue;

            var samplesPath = Path.Combine(dir, "quota-samples.json");
            if (!File.Exists(samplesPath)) continue;

            var timelinePath = Path.Combine(dir, "account-timeline.json");
            sources.Add((samplesPath, timelinePath));
        }

        return AgyQuotaParser.ParseFromMultipleFiles(sources, nowMs, out incomplete);
    }

    private bool IsCurrentRun(AgyUsageReader reader)
    {
        lock (_stateGate) return !_disposed && reader == _usageReader;
    }

    private AgyQuotaSnapshot ExecuteSingleRefresh(bool requireStarted = false)
    {
        var refreshStartTicks = Stopwatch.GetTimestamp();
        var nowMs = _clockMs();
        AgyUsageReader reader;
        lock (_stateGate)
        {
            if (_disposed || (requireStarted && !_started)) return AgyQuotaParser.CreateEmptySnapshot(nowMs);
            reader = _usageReader;
        }
        var quotaSnapshot = ReadBestQuotaSnapshot(nowMs, out var incompleteQuota);
        if (!IsCurrentRun(reader)) return AgyQuotaParser.CreateEmptySnapshot(nowMs);
        var usageSummary = reader.ReadUsage(_conversationsDir, nowMs);
        AgyQuotaSnapshot snapshot;

        IslandActivity? activityToEmit = null;
        var shouldEmitActivity = false;
        long? nextResetDelayMs = null;
        long? stopTimerDelayMs = null;
        long? toastRestoreDelayMs = null;
        var shouldArmTimers = false;
        bool debouncedRunning;
        List<AgyMilestoneEvent> milestones;

        lock (_stateGate)
        {
            if (_disposed || reader != _usageReader || (requireStarted && !_started))
                return AgyQuotaParser.CreateEmptySnapshot(nowMs);

            // A writer may have truncated the file before replacing its JSON. Keep the last
            // sample timestamp and refresh local tasks, but do not record another quota sample.
            _incompleteQuotaReads = incompleteQuota
                ? Math.Min(_incompleteQuotaReads + 1, MaxRetainedQuotaReads + 1)
                : 0;
            var retainQuota = incompleteQuota && !quotaSnapshot.HasQuotaData && _incompleteQuotaReads <= MaxRetainedQuotaReads
                && _rawSnapshot is { HasQuotaData: true };
            snapshot = AgyQuotaParser.MergeUsage(retainQuota ? _rawSnapshot! : quotaSnapshot, usageSummary, nowMs);
            if (usageSummary.HostAlive != false && _lastFastProbeCommitTicks > refreshStartTicks)
            {
                // A fast probe can see shutdown before even the first quota snapshot is available.
                var newer = _currentSnapshot ?? AgyQuotaParser.CreateEmptySnapshot(nowMs);
                var concrete = FindFirstConcreteRunningModel(newer.Running);
                snapshot = snapshot with
                {
                    Running = newer.Running,
                    RunningTasks = newer.RunningTasks,
                    ActiveModelName = concrete?.ModelName ?? snapshot.ActiveModelName ?? newer.ActiveModelName,
                    ActiveModelShortName = concrete is not null
                        ? (!string.IsNullOrWhiteSpace(concrete.ShortName)
                            ? concrete.ShortName
                            : AgyQuotaFormat.ShortenModelName(concrete.ModelName))
                        : snapshot.ActiveModelShortName ?? newer.ActiveModelShortName,
                };
            }

            var enrichedRaw = retainQuota ? snapshot : EnrichSnapshotLocked(snapshot, nowMs);
            var enrichedTasks = EnrichRunningTasksContextLocked(enrichedRaw.RunningTasks, nowMs, out var contextMilestones);
            if (!ReferenceEquals(enrichedTasks, enrichedRaw.RunningTasks))
                enrichedRaw = enrichedRaw with { RunningTasks = enrichedTasks };
            _rawSnapshot = enrichedRaw;
            snapshot = ApplyAliasesLocked(enrichedRaw);
            _currentSnapshot = snapshot;
            var rawRunning = snapshot.Running.Count > 0 || snapshot.RunningTasks.Count > 0;
            (debouncedRunning, _, stopTimerDelayMs) = UpdateRunningLocked(rawRunning, nowMs, usageSummary.HostAlive);
            milestones = [];
            var notification = retainQuota ? null : EvaluateNotificationsLocked(snapshot, nowMs, out milestones);
            if (contextMilestones.Count > 0)
                milestones.AddRange(contextMilestones);

            if (notification is not null)
            {
                var dwellMs = (long)(notification.AutoDismissAfter?.TotalMilliseconds ?? 4_000.0);
                _transientToastUntilMs = nowMs + dwellMs + 150L;
                toastRestoreDelayMs = dwellMs + 200L;
                _emittedRunningActivity = false;
                activityToEmit = notification;
                shouldEmitActivity = true;
            }
            else if (nowMs >= _transientToastUntilMs)
            {
                if (debouncedRunning)
                {
                    var live = BuildActivityForSnapshot(snapshot, nowMs, ActivityPriority.Normal);
                    if (live is not null)
                    {
                        _emittedRunningActivity = true;
                        activityToEmit = live;
                        shouldEmitActivity = true;
                    }
                    else if (_emittedRunningActivity)
                    {
                        _emittedRunningActivity = false;
                        activityToEmit = null;
                        shouldEmitActivity = true;
                    }
                }
                else if (_emittedRunningActivity)
                {
                    _emittedRunningActivity = false;
                    activityToEmit = null;
                    shouldEmitActivity = true;
                }
            }

            if (_started)
            {
                shouldArmTimers = true;
                nextResetDelayMs = ComputeNext5hResetDelayMs(snapshot, nowMs);
            }
        }

        if (shouldArmTimers && IsCurrentRun(reader))
        {
            try
            {
                _resetTimer.Change(
                    nextResetDelayMs is { } delayMs ? TimeSpan.FromMilliseconds(delayMs) : Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException) { }

            try
            {
                _stopDebounceTimer.Change(
                    stopTimerDelayMs is { } stopMs ? TimeSpan.FromMilliseconds(Math.Max(20L, stopMs)) : Timeout.InfiniteTimeSpan,
                    Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException) { }

            if (toastRestoreDelayMs is { } restoreMs)
            {
                try
                {
                    _toastRestoreTimer.Change(
                        TimeSpan.FromMilliseconds(Math.Max(100L, restoreMs)),
                        Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException) { }
            }
        }

        Diag.Log(
            $"[agy-quota] pools={snapshot.Pools.Count} accts={snapshot.Accounts.Count} models={snapshot.TopModels.Count} "
            + $"running={snapshot.Running.Count} isRun={debouncedRunning} tone={snapshot.OverallTone} "
            + $"dbScan={usageSummary.ScannedDatabases} dbHit={usageSummary.CacheHits} ms={usageSummary.ElapsedMs}");

        if (IsCurrentRun(reader))
        {
            SnapshotChanged?.Invoke(snapshot);
            if (shouldEmitActivity && IsCurrentRun(reader))
                ActivityChanged?.Invoke(activityToEmit);
            foreach (var milestone in milestones)
            {
                if (IsContextMilestone(milestone.Kind) && !ReferenceEquals(CurrentSnapshot, snapshot)) continue;
                MilestoneTriggered?.Invoke(milestone);
            }
        }

        return snapshot;
    }

    private AgyQuotaSnapshot EnrichSnapshotLocked(AgyQuotaSnapshot snapshot, long nowMs)
    {
        if (!snapshot.HasQuotaData && snapshot.Accounts.Count == 0)
            return snapshot;

        var preferredPoolKey = !string.IsNullOrWhiteSpace(snapshot.ActiveModelName)
            ? AgyQuotaFormat.ClassifyModelPool(snapshot.ActiveModelName)
            : "gemini";

        var enrichedAccounts = new AgyAccountQuota[snapshot.Accounts.Count];
        AgyPoolGroup[]? activeAccountPools = null;
        string activeTrackKey = "idx:1";

        for (var i = 0; i < snapshot.Accounts.Count; i++)
        {
            var acct = snapshot.Accounts[i];
            var trackKey = GetAccountTrackingKey(acct);
            if (acct.IsActive)
                activeTrackKey = trackKey;

            var canSampleDrain = acct.IsActive || IsFreshStandbyAccount(acct, nowMs);
            var acctPools = acct.Pools.Count > 0
                ? EnrichPoolsWithDepletionLocked(acct.Pools, trackKey, nowMs, canSampleDrain)
                : [];

            var acctEta = PickAccountDepletionEta(acctPools, acct.IsActive ? preferredPoolKey : null);

            enrichedAccounts[i] = acct with
            {
                Pools = acctPools,
                FiveHourEstimatedDepletion = acctEta,
            };

            if (acct.IsActive && acctPools.Length > 0)
                activeAccountPools = acctPools;
        }

        var topPools = activeAccountPools is not null && activeAccountPools.Length == snapshot.Pools.Count
            ? activeAccountPools
            : EnrichPoolsWithDepletionLocked(snapshot.Pools, activeTrackKey, nowMs, recordSamples: true);

        var topEta = PickAccountDepletionEta(topPools, preferredPoolKey);

        return snapshot with
        {
            Pools = topPools,
            Accounts = enrichedAccounts,
            FiveHourEstimatedDepletion = topEta,
        };
    }

    private AgyQuotaSnapshot ApplyAliasesLocked(AgyQuotaSnapshot snapshot)
    {
        if (snapshot.Accounts.Count == 0)
            return snapshot;

        var visible = new List<AgyAccountQuota>(snapshot.Accounts.Count);
        var activePreserved = false;
        var anyHidden = false;

        for (var i = 0; i < snapshot.Accounts.Count; i++)
        {
            var acct = snapshot.Accounts[i];
            if (!string.IsNullOrEmpty(acct.AccountKey) && _hiddenAccountFilter?.Invoke(acct.AccountKey) == true)
            {
                anyHidden = true;
                continue;
            }

            var alias = ResolveAliasOnlyLocked(acct.AccountKey, acct.Alias);
            var updated = acct with
            {
                Alias = string.IsNullOrEmpty(alias) ? null : alias,
            };
            if (updated.IsActive) activePreserved = true;
            visible.Add(updated);
        }

        if (!anyHidden)
        {
            return snapshot with { Accounts = visible };
        }

        if (visible.Count == 0)
        {
            return snapshot with
            {
                Pools = [],
                LowestWindow = null,
                LowestPoolShortName = null,
                OverallTone = AgyQuotaTone.Unknown,
                HasQuotaData = false,
                LastQuotaSyncMs = null,
                Accounts = [],
                FiveHourEstimatedDepletion = null,
            };
        }

        if (!activePreserved)
        {
            var bestIdx = 0;
            var bestTs = visible[0].LastSampleAtMs ?? long.MinValue;
            for (var i = 1; i < visible.Count; i++)
            {
                var ts = visible[i].LastSampleAtMs ?? long.MinValue;
                if (ts > bestTs)
                {
                    bestTs = ts;
                    bestIdx = i;
                }
            }

            visible[bestIdx] = visible[bestIdx] with { IsActive = true, IsCachedStandby = true };
            var chosen = visible[bestIdx];
            var (lowestWindow, lowestName, tone) = SummarizePoolsForSnapshot(chosen.Pools);
            return snapshot with
            {
                Pools = chosen.Pools,
                LowestWindow = lowestWindow,
                LowestPoolShortName = lowestName,
                OverallTone = tone,
                HasQuotaData = chosen.Pools.Count > 0,
                LastQuotaSyncMs = chosen.LastSampleAtMs,
                Accounts = visible,
                FiveHourEstimatedDepletion = chosen.FiveHourEstimatedDepletion,
            };
        }

        return snapshot with { Accounts = visible };
    }

    private static (AgyPoolWindow? LowestWindow, string? LowestPoolShortName, AgyQuotaTone OverallTone)
        SummarizePoolsForSnapshot(IReadOnlyList<AgyPoolGroup> pools)
    {
        AgyPoolWindow? lowest = null;
        string? lowestName = null;
        var worstTone = AgyQuotaTone.Unknown;

        foreach (var pool in pools)
        {
            foreach (var win in new[] { pool.Window5h, pool.WindowWeekly })
            {
                if (win is null) continue;
                if (lowest is null || win.EffectiveFraction < lowest.EffectiveFraction)
                {
                    lowest = win;
                    lowestName = pool.ShortName;
                }

                if (win.Tone == AgyQuotaTone.Critical) worstTone = AgyQuotaTone.Critical;
                else if (win.Tone == AgyQuotaTone.Warning && worstTone != AgyQuotaTone.Critical) worstTone = AgyQuotaTone.Warning;
                else if (win.Tone == AgyQuotaTone.Ok && worstTone == AgyQuotaTone.Unknown) worstTone = AgyQuotaTone.Ok;
            }
        }

        return (lowest, lowestName, worstTone);
    }

    private string ResolveAliasOnlyLocked(string accountKey, string? existingAlias)
    {
        var raw = _aliasResolver is not null && !string.IsNullOrEmpty(accountKey)
            ? _aliasResolver(accountKey)
            : existingAlias;
        return SanitizeAlias(raw);
    }

    private string ResolveAccountLabelLocked(AgyAccountQuota acct)
    {
        var alias = ResolveAliasOnlyLocked(acct.AccountKey, acct.Alias);
        return !string.IsNullOrEmpty(alias) ? alias : Loc.Island.AgyAccountShort(acct.Index);
    }

    private static bool IsFreshStandbyAccount(AgyAccountQuota acct, long nowMs) =>
        acct.LastSampleAtMs is { } ts && ts > 0 && (nowMs - ts) <= (long)DrainWindowMaxAge.TotalMilliseconds;

    private static string GetAccountTrackingKey(AgyAccountQuota acct) =>
        !string.IsNullOrEmpty(acct.AccountKey) ? acct.AccountKey : $"idx:{acct.Index}";

    private AgyPoolGroup[] EnrichPoolsWithDepletionLocked(
        IReadOnlyList<AgyPoolGroup> pools,
        string accountTrackKey,
        long nowMs,
        bool recordSamples)
    {
        if (pools.Count == 0) return [];

        var result = new AgyPoolGroup[pools.Count];
        for (var i = 0; i < pools.Count; i++)
        {
            var pool = pools[i];
            var eta = pool.Window5h is { } w5
                ? UpdateAndComputeDepletionLocked(accountTrackKey, pool.Key, w5, nowMs, recordSamples)
                : null;
            result[i] = pool with { FiveHourEstimatedDepletion = eta };
        }
        return result;
    }

    private TimeSpan? UpdateAndComputeDepletionLocked(
        string accountTrackKey,
        string poolKey,
        AgyPoolWindow w5,
        long nowMs,
        bool recordSamples)
    {
        var key = (accountTrackKey, poolKey);
        var isReset = IsWindowReady(w5, nowMs);
        if (isReset || w5.EffectiveFraction <= 0.0 || w5.EffectiveFraction >= 0.999)
        {
            _drainHistory.Remove(key);
            return null;
        }

        if (!recordSamples)
            return null;

        var pct = Math.Round(Math.Clamp(w5.EffectiveFraction, 0.0, 1.0) * 100.0, 4);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(nowMs);

        if (!_drainHistory.TryGetValue(key, out var list))
        {
            list = [];
            _drainHistory[key] = list;
        }

        if (list.Count > 0)
        {
            var prev = list[^1];
            var cycleChanged = (w5.ResetTimeMs is { } rt && prev.ResetTimeMs is { } prt && rt != prt)
                || pct > prev.Pct + 2.0
                || at < prev.At;
            if (cycleChanged)
                list.Clear();
        }

        if (list.Count == 0)
        {
            list.Add(new DrainSample(at, pct, w5.ResetTimeMs));
        }
        else
        {
            var prev = list[^1];
            if (at == prev.At)
            {
                list[^1] = new DrainSample(at, pct, w5.ResetTimeMs);
            }
            else if (Math.Abs(pct - prev.Pct) >= 0.01 || (at - prev.At) >= TimeSpan.FromSeconds(60))
            {
                list.Add(new DrainSample(at, pct, w5.ResetTimeMs));
            }
        }

        var cutoff = at - DrainWindowMaxAge;
        while (list.Count > 0 && (list[0].At < cutoff || list.Count > MaxDrainSamplesPerPool))
            list.RemoveAt(0);

        if (list.Count < 2)
            return null;

        var window = new List<(DateTimeOffset At, double Pct)>(list.Count + 1);
        for (var i = 0; i < list.Count; i++)
            window.Add((list[i].At, list[i].Pct));

        // Append live timestamp tail when no state change occurred recently so idle time decays drain rate naturally.
        if (at > list[^1].At)
            window.Add((at, pct));

        var resetIn = w5.ResetTimeMs is { } resetMs && resetMs > nowMs
            ? TimeSpan.FromMilliseconds(resetMs - nowMs)
            : (TimeSpan?)null;

        return ComputeDepletionEstimate(window, resetIn);
    }

    private static TimeSpan? PickAccountDepletionEta(IReadOnlyList<AgyPoolGroup> pools, string? preferredPoolKey)
    {
        if (!string.IsNullOrEmpty(preferredPoolKey))
        {
            for (var i = 0; i < pools.Count; i++)
            {
                var p = pools[i];
                if (string.Equals(p.Key, preferredPoolKey, StringComparison.OrdinalIgnoreCase)
                    && p.FiveHourEstimatedDepletion is { } preferredEta)
                {
                    return preferredEta;
                }
            }
        }

        TimeSpan? earliest = null;
        for (var i = 0; i < pools.Count; i++)
        {
            if (pools[i].FiveHourEstimatedDepletion is { } eta)
            {
                if (earliest is null || eta < earliest.Value)
                    earliest = eta;
            }
        }
        return earliest;
    }

    private IslandActivity? EvaluateNotificationsLocked(
        AgyQuotaSnapshot snapshot,
        long nowMs,
        out List<AgyMilestoneEvent> milestones)
    {
        milestones = [];
        if (!snapshot.HasQuotaData) return null;

        AgyAccountQuota? activeAccount = null;
        foreach (var acct in snapshot.Accounts)
        {
            if (acct.IsActive)
            {
                activeAccount = acct;
                break;
            }
        }

        var activeAccountKey = activeAccount is not null ? GetAccountTrackingKey(activeAccount) : null;
        var switchedAccount = !string.IsNullOrEmpty(_lastActiveAccountKey)
            && !string.IsNullOrEmpty(activeAccountKey)
            && !string.Equals(_lastActiveAccountKey, activeAccountKey, StringComparison.Ordinal);

        var isBaselineOrSwitch = !_baselineEstablished || switchedAccount;
        EvaluateMilestonesLocked(snapshot, activeAccount, nowMs, isBaselineOrSwitch, milestones);

        // The account key stays internal. Two accounts may share both bucket and reset time.
        _lastActiveAccountKey = activeAccountKey;
        var expiredBefore = nowMs - (long)TimeSpan.FromDays(7).TotalMilliseconds;
        _alertedCriticalCycles.RemoveWhere(x => x.ResetTimeMs > 0 && x.ResetTimeMs < expiredBefore);
        _alertedRefillCycles.RemoveWhere(x => x.ResetTimeMs > 0 && x.ResetTimeMs < expiredBefore);
        if (isBaselineOrSwitch)
        {
            _lastWindowByBucket.Clear();
            foreach (var pool in snapshot.Pools)
            {
                SeedBaselineWindowLocked(pool.Window5h);
                SeedBaselineWindowLocked(pool.WindowWeekly);
            }
            _baselineEstablished = true;
            return null;
        }

        (AgyPoolGroup Pool, AgyPoolWindow Window, long ResetKey)? refillHit = null;
        (AgyPoolGroup Pool, AgyPoolWindow Window)? criticalHit = null;

        foreach (var pool in snapshot.Pools)
        {
            EvaluateWindowTransitionLocked(pool, pool.Window5h, nowMs, ref refillHit, ref criticalHit);
            EvaluateWindowTransitionLocked(pool, pool.WindowWeekly, nowMs, ref refillHit, ref criticalHit);
        }

        if (refillHit is { } refilled)
        {
            return new IslandActivity
            {
                Id = $"agy-quota:refilled:{refilled.Window.BucketId}:{refilled.ResetKey}",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.High,
                Glyph = Glyph,
                Title = Loc.Island.AgyRefilledTitle(refilled.Pool.ShortName),
                Subtitle = Loc.Island.AgyRefilledSub,
                Progress = 1.0,
                AccentColor = ToneOkColor,
                AutoDismissAfter = RefillToastDwell,
                WantsMainSlot = true,
            };
        }

        if (criticalHit is { } crit)
        {
            var pctText = AgyQuotaFormat.FormatCompactPercent(crit.Window.EffectiveFraction);
            var cdText = AgyQuotaFormat.FormatCountdownWithResetUtc8(crit.Window.ResetTimeMs, nowMs, crit.Window.IsReset);
            var subtitle = Loc.Island.AgyLowSub(crit.Pool.ShortName, crit.Window.WindowKind, pctText, cdText);

            return new IslandActivity
            {
                Id = $"agy-quota:critical:{crit.Window.BucketId}:{crit.Window.ResetTimeMs ?? 0}",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.High,
                Glyph = Glyph,
                Title = crit.Window.EffectiveFraction <= 0.0
                    ? Loc.Island.AgyExhaustedTitle(crit.Pool.ShortName, crit.Window.WindowKind)
                    : Loc.Island.AgyLowTitle(crit.Pool.ShortName, crit.Window.WindowKind),
                Subtitle = subtitle,
                Progress = crit.Window.EffectiveFraction,
                AccentColor = ToneCriticalColor,
                AutoDismissAfter = CriticalAlertDwell,
                WantsMainSlot = false,
            };
        }

        return null;
    }

    private void EvaluateMilestonesLocked(
        AgyQuotaSnapshot snapshot,
        AgyAccountQuota? activeAccount,
        long nowMs,
        bool isBaselineOrSwitch,
        List<AgyMilestoneEvent> milestones)
    {
        if (isBaselineOrSwitch)
            _activePoolDropState.Clear();

        // 1. Alt-account 5h Ready one-shot transition.
        foreach (var acct in snapshot.Accounts)
        {
            if (acct.IsActive) continue;

            var altTrackKey = GetAccountTrackingKey(acct);
            var accountLabel = ResolveAccountLabelLocked(acct);
            foreach (var pool in acct.Pools)
            {
                if (pool.Window5h is not { } w5) continue;

                var currReady = IsWindowReady(w5, nowMs);
                var key = (altTrackKey, pool.Key);

                if (isBaselineOrSwitch || !_altFiveHourReadyState.TryGetValue(key, out var prevReady))
                {
                    _altFiveHourReadyState[key] = currReady;
                    continue;
                }

                _altFiveHourReadyState[key] = currReady;
                if (!prevReady && currReady)
                {
                    milestones.Add(new AgyMilestoneEvent(
                        Kind: AgyMilestoneKind.AltFiveHourReady,
                        AccountLabel: accountLabel,
                        PoolLabel: AgyQuotaFormat.FormatPool5hLabel(pool.Key, pool.ShortName),
                        Percent: 100,
                        ActiveModel: null));
                }
            }
        }

        // 2. Active account active-pool -10% drop milestone.
        if (snapshot.Pools.Count == 0)
            return;

        var activeTrackKey = activeAccount is not null ? GetAccountTrackingKey(activeAccount) : "idx:1";
        var activeAccountLabel = activeAccount is not null
            ? ResolveAccountLabelLocked(activeAccount)
            : Loc.Island.AgyAccountShort(1);

        var activeModelShort = !string.IsNullOrWhiteSpace(snapshot.ActiveModelShortName)
            ? snapshot.ActiveModelShortName
            : (!string.IsNullOrWhiteSpace(snapshot.ActiveModelName)
                ? AgyQuotaFormat.ShortenModelName(snapshot.ActiveModelName)
                : null);

        foreach (var pool in snapshot.Pools)
        {
            var w = pool.Window5h ?? pool.WindowWeekly;
            if (w is null) continue;

            var isReady = IsWindowReady(w, nowMs);
            var currPct = Math.Round(Math.Clamp(isReady ? 1.0 : w.EffectiveFraction, 0.0, 1.0) * 100.0, 4);
            var currBucket = BucketForPercent(currPct);
            var key = (activeTrackKey, pool.Key);

            if (isBaselineOrSwitch || !_activePoolDropState.TryGetValue(key, out var prevState))
            {
                _activePoolDropState[key] = new ActiveDropState(currPct, currBucket, w.ResetTimeMs, isReady);
                continue;
            }

            var resetOccurred = (isReady && !prevState.WasReset)
                || (w.ResetTimeMs is { } crt && prevState.ResetTimeMs is { } prt && (crt - prt) > 60_000L)
                || (currPct >= 99.5 && prevState.LastPct < 95.0)
                || (currPct - prevState.LastPct >= 15.0);

            if (resetOccurred)
            {
                _activePoolDropState[key] = new ActiveDropState(currPct, currBucket, w.ResetTimeMs, isReady);
                continue;
            }

            var prevFloor = BucketForPercent(prevState.LastPct);
            var crossedDown = prevFloor > currBucket && currBucket < prevState.LowestBucket;
            var nextLowest = Math.Min(prevState.LowestBucket, currBucket);
            _activePoolDropState[key] = new ActiveDropState(currPct, nextLowest, w.ResetTimeMs ?? prevState.ResetTimeMs, isReady);

            if (!isBaselineOrSwitch && crossedDown)
            {
                var displayPct = Math.Clamp((int)Math.Round(currPct, MidpointRounding.AwayFromZero), 0, 100);
                var poolLabel = w.WindowKind == "weekly"
                    ? $"{pool.ShortName} 7d"
                    : AgyQuotaFormat.FormatPool5hLabel(pool.Key, pool.ShortName);

                milestones.Add(new AgyMilestoneEvent(
                    Kind: AgyMilestoneKind.QuotaDrop10,
                    AccountLabel: activeAccountLabel,
                    PoolLabel: poolLabel,
                    Percent: displayPct,
                    ActiveModel: activeModelShort));
            }
        }
    }

    private static int BucketForPercent(double pct) =>
        Math.Clamp((int)Math.Ceiling(pct / 10.0), 0, 10);

    private static bool IsWindowReady(AgyPoolWindow w, long nowMs) =>
        w.IsReset
        || w.EffectiveFraction >= AltReadyThreshold
        || (w.ResetTimeMs is { } rt && rt > 0 && nowMs >= rt && w.LastSampleAtMs < rt);

    private void SeedBaselineWindowLocked(AgyPoolWindow? window)
    {
        if (window is null) return;
        _lastWindowByBucket[window.BucketId] = window;
        if (window.EffectiveFraction <= 0.0)
            _alertedCriticalCycles.Add((_lastActiveAccountKey, window.BucketId, window.ResetTimeMs ?? 0));
        if (window.WindowKind == "5h" && (window.IsReset || window.EffectiveFraction >= RefillCompleteThreshold) && window.ResetTimeMs is { } rt && rt > 0)
            _alertedRefillCycles.Add((_lastActiveAccountKey, window.BucketId, rt));
    }

    private void EvaluateWindowTransitionLocked(
        AgyPoolGroup pool,
        AgyPoolWindow? curr,
        long nowMs,
        ref (AgyPoolGroup Pool, AgyPoolWindow Window, long ResetKey)? refillHit,
        ref (AgyPoolGroup Pool, AgyPoolWindow Window)? criticalHit)
    {
        if (curr is null) return;

        var hasPrev = _lastWindowByBucket.TryGetValue(curr.BucketId, out var prev);
        _lastWindowByBucket[curr.BucketId] = curr;

        if (!hasPrev || prev is null) return;

        // 1. Check 5h pool refilled-to-100% transition (5h windows ONLY).
        if (curr.WindowKind == "5h"
            && prev.WindowKind == "5h"
            && !prev.IsReset
            && prev.EffectiveFraction < RefillCompleteThreshold
            && prev.ResetTimeMs is { } prevReset
            && prevReset > 0)
        {
            var clockReset = nowMs >= prevReset && curr.IsReset && curr.EffectiveFraction >= RefillCompleteThreshold;
            var newCycleRefilled = curr.ResetTimeMs is { } currReset
                && currReset > prevReset
                && curr.EffectiveFraction >= RefillCompleteThreshold;
            var untouchedFullRefilled = nowMs >= prevReset
                && curr.ResetTimeMs is null
                && curr.EffectiveFraction >= RefillCompleteThreshold;

            if ((clockReset || newCycleRefilled || untouchedFullRefilled) && _alertedRefillCycles.Add((_lastActiveAccountKey, curr.BucketId, prevReset)))
            {
                refillHit ??= (pool, curr, prevReset);
            }
        }

        // 2. Check non-intrusive critical threshold crossing (< 10% or hit 0%).
        var crossedCritical = prev.EffectiveFraction >= 0.10 && curr.EffectiveFraction < 0.10;
        var hitZero = prev.EffectiveFraction > 0.0 && curr.EffectiveFraction <= 0.0;
        if (crossedCritical || hitZero)
        {
            var cycleKey = (_lastActiveAccountKey, curr.BucketId, curr.ResetTimeMs ?? 0);
            if (_alertedCriticalCycles.Add(cycleKey))
            {
                if (criticalHit is null
                    || curr.EffectiveFraction < criticalHit.Value.Window.EffectiveFraction
                    || (curr.EffectiveFraction == criticalHit.Value.Window.EffectiveFraction
                        && curr.WindowKind == "5h"
                        && criticalHit.Value.Window.WindowKind != "5h"))
                {
                    criticalHit = (pool, curr);
                }
            }
        }
    }

    private static void ConsiderLiveWindow(
        AgyPoolGroup pool,
        AgyPoolWindow? window,
        long nowMs,
        ref AgyPoolWindow? lowestWindow,
        ref string? lowestPoolShort)
    {
        if (window is null) return;

        var live = window;
        if (!window.IsReset
            && window.ResetTimeMs is { } rt
            && rt > 0
            && nowMs >= rt
            && window.LastSampleAtMs < rt)
        {
            live = window with
            {
                IsReset = true,
                EffectiveFraction = 1.0,
                Tone = AgyQuotaTone.Ok,
            };
        }

        if (lowestWindow is null
            || live.EffectiveFraction < lowestWindow.EffectiveFraction
            || (live.EffectiveFraction == lowestWindow.EffectiveFraction
                && live.WindowKind == "5h"
                && lowestWindow.WindowKind != "5h"))
        {
            lowestWindow = live;
            lowestPoolShort = pool.ShortName;
        }
    }

    private static bool RunningListsEqual(
        IReadOnlyList<AgyRunningConversation> a,
        IReadOnlyList<AgyRunningConversation> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static bool RunningTaskSignaturesEqual(
        IReadOnlyList<AgyRunningTaskInfo> a,
        IReadOnlyList<AgyRunningTaskInfo> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].TaskKey, b[i].TaskKey, StringComparison.Ordinal)
                || !string.Equals(a[i].Phase, b[i].Phase, StringComparison.Ordinal)
                || !string.Equals(a[i].ModelName, b[i].ModelName, StringComparison.Ordinal)
                || !ContextSnapshotsEquivalent(a[i].Context, b[i].Context)
                || !ChecklistProgressEqual(a[i].Checklist, b[i].Checklist))
            {
                return false;
            }
        }
        return true;
    }

    internal static bool ContextSnapshotsEquivalent(AgyContextWindowSnapshot? a, AgyContextWindowSnapshot? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.UsedTokens != b.UsedTokens
            || a.MaxContextTokens != b.MaxContextTokens
            || a.Categories.Count != b.Categories.Count
            || a.LastCompactedSavedTokens != b.LastCompactedSavedTokens
            || a.LastCompactedAtMs != b.LastCompactedAtMs)
        {
            return false;
        }

        // TryDecodeContextWindowStats emits unique Kinds in deterministic (Tokens DESC, Kind ASC) order,
        // and UI renders categories in list order, so sequential structured comparison is exact and zero-alloc.
        for (var i = 0; i < a.Categories.Count; i++)
        {
            var ca = a.Categories[i];
            var cb = b.Categories[i];
            if (ca.Kind != cb.Kind
                || ca.Tokens != cb.Tokens
                || ca.IsInstructionsAndTools != cb.IsInstructionsAndTools)
            {
                return false;
            }
        }

        var etaA = a.EstimatedTimeToFull is { } ea ? (int)Math.Ceiling(ea.TotalMinutes) : -1;
        var etaB = b.EstimatedTimeToFull is { } eb ? (int)Math.Ceiling(eb.TotalMinutes) : -1;
        return etaA == etaB;
    }

    private static bool ChecklistProgressEqual(AgyTaskChecklistProgress? a, AgyTaskChecklistProgress? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.Done == b.Done
            && a.InProgress == b.InProgress
            && a.Pending == b.Pending
            && a.Skipped == b.Skipped
            && a.Failed == b.Failed
            && a.Total == b.Total
            && a.SourceStepIdx == b.SourceStepIdx;
    }

    /// <summary>
    /// Computes context window growth rate (tokens/min) and estimated time until full
    /// from monotonic per-conversation token observations. Returns <c>(null, null)</c> unless
    /// at least 30s elapsed with >= 2K net growth and >= 500 tok/min rate within a 12h horizon.
    /// </summary>
    internal static (double? TokensPerMinute, TimeSpan? TimeToFull) ComputeContextGrowthEstimate(
        IReadOnlyList<(long AtMs, long UsedTokens)> samples,
        long maxContextTokens)
    {
        if (samples is null || samples.Count < 2 || maxContextTokens <= 0)
            return (null, null);

        var first = samples[0];
        var last = samples[^1];
        var spanMs = last.AtMs - first.AtMs;
        if (spanMs < ContextMinGrowthSpanMs)
            return (null, null);

        var deltaTokens = last.UsedTokens - first.UsedTokens;
        if (deltaTokens < ContextMinGrowthTokens)
            return (null, null);

        var ratePerMin = deltaTokens / (spanMs / 60_000.0);
        if (!double.IsFinite(ratePerMin) || ratePerMin < ContextMinGrowthRatePerMin)
            return (null, null);

        var freeTokens = maxContextTokens - last.UsedTokens;
        if (freeTokens <= 0)
            return (ratePerMin, null);

        var etaMinutes = freeTokens / ratePerMin;
        if (!double.IsFinite(etaMinutes) || etaMinutes <= 0.0)
            return (ratePerMin, null);

        var maxEtaSeconds = ContextMaxEtaHorizon.TotalSeconds;
        var etaSeconds = etaMinutes * 60.0;
        if (!double.IsFinite(etaSeconds) || etaSeconds <= 0.0 || etaSeconds > maxEtaSeconds)
            return (ratePerMin, null);

        var roundedSeconds = Math.Max(1.0, Math.Round(etaSeconds));
        if (roundedSeconds > maxEtaSeconds)
            return (ratePerMin, null);

        return (ratePerMin, TimeSpan.FromSeconds(roundedSeconds));
    }

    private IReadOnlyList<AgyRunningTaskInfo> EnrichRunningTasksContextLocked(
        IReadOnlyList<AgyRunningTaskInfo> tasks,
        long nowMs,
        out List<AgyMilestoneEvent> contextMilestones)
    {
        contextMilestones = [];
        PruneStaleContextTracksLocked(nowMs);

        if (tasks.Count == 0)
            return tasks;

        AgyRunningTaskInfo[]? updated = null;
        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (task.Context is not { IsValid: true } ctx)
                continue;

            var key = string.IsNullOrEmpty(task.TaskKey) ? $"idx:{i}" : task.TaskKey;
            if (!_contextTracks.TryGetValue(key, out var track))
            {
                track = new ContextTrackState();
                _contextTracks[key] = track;
            }

            var sampleMs = ctx.SampledAtMs > 0 ? ctx.SampledAtMs : nowMs;
            var currFrac = ctx.UsageFraction;
            var currLevel = ClassifyContextAlertLevel(ctx);

            if (!track.BaselineSeeded)
            {
                track.BaselineSeeded = true;
                track.LastUsedTokens = ctx.UsedTokens;
                track.LastMaxTokens = ctx.MaxContextTokens;
                track.LastSeenMs = nowMs;
                track.HighestAlertLevel = currLevel;
                track.Samples.Add((sampleMs, ctx.UsedTokens));
            }
            else
            {
                track.LastSeenMs = nowMs;
                var prevUsed = track.LastUsedTokens;
                var prevMax = track.LastMaxTokens;
                var saved = prevUsed - ctx.UsedTokens;
                var compacted = prevUsed > 0
                    && ctx.MaxContextTokens >= prevMax
                    && saved >= ContextCompactionMinSavedTokens
                    && saved >= (long)(prevUsed * ContextCompactionMinDropRatio);

                if (compacted)
                {
                    track.Samples.Clear();
                    track.Samples.Add((sampleMs, ctx.UsedTokens));
                    track.HighestAlertLevel = currLevel;
                    track.LastCompactedSavedTokens = saved;
                    track.LastCompactedAtMs = nowMs;

                    var postPct = Math.Clamp((int)Math.Round(currFrac * 100.0, MidpointRounding.AwayFromZero), 0, 100);
                    contextMilestones.Add(new AgyMilestoneEvent(
                        Kind: AgyMilestoneKind.ContextCompacted,
                        AccountLabel: string.Empty,
                        PoolLabel: string.Empty,
                        Percent: postPct,
                        ActiveModel: task.ModelName,
                        SavedTokens: saved));
                }
                else
                {
                    if (currLevel > track.HighestAlertLevel)
                    {
                        var dispPct = (int)Math.Round(currFrac * 100.0, MidpointRounding.AwayFromZero);
                        var kind = currLevel switch
                        {
                            >= 3 => AgyMilestoneKind.ContextOverflow,
                            2 => AgyMilestoneKind.ContextCritical92,
                            _ => AgyMilestoneKind.ContextWarning80,
                        };
                        contextMilestones.Add(new AgyMilestoneEvent(
                            Kind: kind,
                            AccountLabel: string.Empty,
                            PoolLabel: string.Empty,
                            Percent: dispPct,
                            ActiveModel: task.ModelName));
                        track.HighestAlertLevel = currLevel;
                    }
                    else
                    {
                        // Hysteresis reset so fluctuations near 80% / 92% / 100% never double-fire.
                        if (track.HighestAlertLevel >= 3 && currFrac < ContextOverflowResetThreshold)
                            track.HighestAlertLevel = currLevel >= 2 ? 2 : currFrac < ContextCriticalResetThreshold ? (currFrac < ContextWarningResetThreshold ? 0 : 1) : 2;
                        else if (track.HighestAlertLevel == 2 && currFrac < ContextCriticalResetThreshold)
                            track.HighestAlertLevel = currFrac < ContextWarningResetThreshold ? 0 : 1;
                        else if (track.HighestAlertLevel == 1 && currFrac < ContextWarningResetThreshold)
                            track.HighestAlertLevel = 0;
                    }

                    RecordContextSample(track, sampleMs, ctx.UsedTokens);
                }

                track.LastUsedTokens = ctx.UsedTokens;
                track.LastMaxTokens = ctx.MaxContextTokens;
            }

            var (ratePerMin, eta) = ComputeContextGrowthEstimate(track.Samples, ctx.MaxContextTokens);

            // Clear stale compaction badge after TTL or once conversation climbs back into warning/critical.
            long? activeCompactSaved = null;
            long? activeCompactAt = null;
            if (track.LastCompactedSavedTokens is { } compactSaved
                && track.LastCompactedAtMs is { } compactAt
                && currLevel == 0
                && (nowMs - compactAt) >= 0
                && (nowMs - compactAt) <= ContextCompactionBadgeTtlMs)
            {
                activeCompactSaved = compactSaved;
                activeCompactAt = compactAt;
            }

            var enrichedCtx = ctx with
            {
                TokensPerMinute = ratePerMin ?? ctx.TokensPerMinute,
                EstimatedTimeToFull = eta ?? ctx.EstimatedTimeToFull,
                LastCompactedSavedTokens = activeCompactSaved ?? ctx.LastCompactedSavedTokens,
                LastCompactedAtMs = activeCompactAt ?? ctx.LastCompactedAtMs,
            };

            if (!ReferenceEquals(enrichedCtx, ctx))
            {
                updated ??= [.. tasks];
                updated[i] = task with { Context = enrichedCtx };
            }
        }

        return updated ?? tasks;
    }

    internal static bool IsContextMilestone(AgyMilestoneKind kind) => kind is
        AgyMilestoneKind.ContextWarning80 or AgyMilestoneKind.ContextCritical92
        or AgyMilestoneKind.ContextOverflow or AgyMilestoneKind.ContextCompacted;

    private static int ClassifyContextAlertLevel(AgyContextWindowSnapshot ctx)
    {
        if (ctx.IsOverflow) return 3;
        if (ctx.UsageFraction >= ContextCriticalThreshold) return 2;
        if (ctx.UsageFraction >= ContextWarningThreshold) return 1;
        return 0;
    }

    private static void RecordContextSample(ContextTrackState track, long sampleMs, long usedTokens)
    {
        if (track.Samples.Count == 0)
        {
            track.Samples.Add((sampleMs, usedTokens));
            return;
        }

        var prev = track.Samples[^1];
        if (sampleMs < prev.AtMs)
        {
            track.Samples.Clear();
            track.Samples.Add((sampleMs, usedTokens));
            return;
        }

        if (sampleMs == prev.AtMs)
        {
            track.Samples[^1] = (sampleMs, usedTokens);
        }
        else if (usedTokens != prev.UsedTokens || (sampleMs - prev.AtMs) >= ContextSampleMinIntervalMs)
        {
            track.Samples.Add((sampleMs, usedTokens));
        }

        var cutoff = sampleMs - ContextSampleWindowMs;
        while (track.Samples.Count > 2 && (track.Samples[0].AtMs < cutoff || track.Samples.Count > MaxContextSamplesPerTrack))
            track.Samples.RemoveAt(0);
    }

    private void PruneStaleContextTracksLocked(long nowMs)
    {
        if (_contextTracks.Count == 0) return;

        List<string>? expired = null;
        foreach (var kv in _contextTracks)
        {
            if ((nowMs - kv.Value.LastSeenMs) > ContextTrackIdleTtlMs)
            {
                expired ??= [];
                expired.Add(kv.Key);
            }
        }

        if (expired is not null)
        {
            foreach (var key in expired)
                _contextTracks.Remove(key);
        }

        while (_contextTracks.Count > MaxContextTrackEntries)
        {
            string? oldestKey = null;
            var oldestMs = long.MaxValue;
            foreach (var kv in _contextTracks)
            {
                if (kv.Value.LastSeenMs < oldestMs)
                {
                    oldestMs = kv.Value.LastSeenMs;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey is null) break;
            _contextTracks.Remove(oldestKey);
        }
    }

    private static bool HasStoppedConversation(
        IReadOnlyList<AgyRunningConversation> prev,
        IReadOnlyList<AgyRunningConversation> curr)
    {
        if (prev.Count == 0) return false;
        if (curr.Count == 0) return true;
        for (var i = 0; i < prev.Count; i++)
        {
            var prevId = prev[i].ConversationId;
            var stillRunning = false;
            for (var j = 0; j < curr.Count; j++)
            {
                if (string.Equals(curr[j].ConversationId, prevId, StringComparison.Ordinal))
                {
                    stillRunning = true;
                    break;
                }
            }
            if (!stillRunning) return true;
        }
        return false;
    }

    private static AgyRunningConversation? FindFirstConcreteRunningModel(IReadOnlyList<AgyRunningConversation> running)
    {
        for (var i = 0; i < running.Count; i++)
        {
            var conv = running[i];
            if (!string.IsNullOrWhiteSpace(conv.ModelName)
                && !string.Equals(conv.ModelName, AgyUsageReader.FallbackRunningModelName, StringComparison.OrdinalIgnoreCase))
            {
                return conv;
            }
        }
        return null;
    }

    private static string CompactPoolLabel(string? poolShortName)
    {
        if (string.IsNullOrWhiteSpace(poolShortName)) return "AGY";
        if (poolShortName.Equals("Gemini", StringComparison.OrdinalIgnoreCase)) return "G";
        return poolShortName;
    }

    private static string StripEffortSuffix(string shortName)
    {
        var sep = shortName.IndexOf(" · ", StringComparison.Ordinal);
        if (sep > 0)
            return shortName[..sep].Trim();
        return shortName;
    }

    private static string FormatGroupedPart(string label, int count) =>
        count > 1 ? $"{label} ×{count}" : label;

    private static Color? ToneToColor(AgyQuotaTone tone) => tone switch
    {
        AgyQuotaTone.Ok => ToneOkColor,
        AgyQuotaTone.Warning => ToneWarningColor,
        AgyQuotaTone.Critical => ToneCriticalColor,
        _ => null,
    };

    /// <summary>
    /// Pure, deterministic debounce state machine for running status:
    /// immediate flip on <c>stopped -&gt; running</c>, held for <see cref="StopDebounceMs"/>
    /// on <c>running -&gt; stopped</c> so brief inter-step gaps never flicker the status glyph.
    /// </summary>
    internal sealed class RunningDebounceState
    {
        private readonly long _stopHoldMs;
        private bool _isRunning;
        private long? _stoppedSinceMs;

        public RunningDebounceState(long stopHoldMs = StopDebounceMs)
        {
            _stopHoldMs = Math.Max(0L, stopHoldMs);
        }

        public bool IsRunning => _isRunning;

        public void Reset()
        {
            _isRunning = false;
            _stoppedSinceMs = null;
        }

        public (bool IsRunning, bool Changed, long? StopTimerDelayMs) Update(bool rawRunning, long nowMs)
        {
            if (rawRunning)
            {
                _stoppedSinceMs = null;
                if (!_isRunning)
                {
                    _isRunning = true;
                    return (true, true, null);
                }
                return (true, false, null);
            }

            if (!_isRunning)
            {
                _stoppedSinceMs = null;
                return (false, false, null);
            }

            if (_stoppedSinceMs is null)
            {
                if (_stopHoldMs == 0)
                {
                    _isRunning = false;
                    return (false, true, null);
                }

                _stoppedSinceMs = nowMs;
                return (true, false, _stopHoldMs);
            }

            var elapsed = nowMs - _stoppedSinceMs.Value;
            if (elapsed >= _stopHoldMs)
            {
                _isRunning = false;
                _stoppedSinceMs = null;
                return (false, true, null);
            }

            if (elapsed < 0)
            {
                _stoppedSinceMs = nowMs;
                return (true, false, _stopHoldMs);
            }

            var remaining = _stopHoldMs - elapsed;
            return (true, false, Math.Max(1L, remaining));
        }
    }
}
