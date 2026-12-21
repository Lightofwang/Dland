using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Shima.Core;

public sealed record AgyUsageSummary(
    string? ActiveModelName,
    string? ActiveModelShortName,
    IReadOnlyList<AgyModelUsage> TopModels,
    int ScannedDatabases,
    int CacheHits,
    long ElapsedMs,
    IReadOnlyList<AgyRunningConversation>? RunningConversations = null,
    IReadOnlyList<AgyRunningTaskInfo>? RunningTasks = null)
{
    // null 表示没有会话数据库，未探测宿主。额度与历史用量仍可离线读取。
    internal bool? HostAlive { get; init; }

    public IReadOnlyList<AgyRunningConversation> RunningConversations { get; init; } = RunningConversations ?? [];

    public IReadOnlyList<AgyRunningTaskInfo> RunningTasks { get; init; } = RunningTasks ?? [];
}

public sealed record AgyFastProbeResult(
    IReadOnlyList<AgyRunningConversation> RunningConversations,
    int ActiveWalFiles,
    int ProbedDatabases,
    int CacheHits,
    long ElapsedMs,
    bool HostAlive,
    IReadOnlyList<AgyRunningTaskInfo>? RunningTasks = null)
{
    public IReadOnlyList<AgyRunningTaskInfo> RunningTasks { get; init; } = RunningTasks ?? [];
}

/// <summary>
/// Strictly read-only, zero-NuGet SQLite + protobuf wire reader for local Antigravity
/// <c>conversations/*.db</c> files via built-in <c>winsqlite3.dll</c>.
/// </summary>
public sealed partial class AgyUsageReader
{
    private const long SevenDaysMs = 7L * 24 * 60 * 60 * 1000;
    private const int MaxFilesToScan = 80;
    private const int FallbackRecentFiles = 5;
    private const int MaxTopModels = 6;
    private const int MaxCacheEntries = 160;
    // Bound stale reads when write timestamps do not change and SHM is unavailable.
    private const long RevalidateTailMs = 60_000;
    private const int MaxWalHintEntries = 16;
    private const long WalHintTtlMs = 15_000L;
    private const long WalDirFullScanIntervalMs = 6_000L;

    internal const long WalFreshnessWindowMs = 90_000L;
    internal const string FallbackRunningModelName = "AGY";
    private const long WalFutureSkewAllowanceMs = 5_000L;

    private static readonly DbReadResult EmptyDbResult = new([], null, null);
    private static readonly DbReadResult TransientBusyDbResult = new([], null, null, TransientBusy: true);
    private static readonly FastProbeDbState EmptyFastProbeState = new(null, null, Cacheable: true);

    private readonly Func<bool>? _isHostProcessAlive;
    private readonly HostProbe? _hostProbe;
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, CachedDb> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedFastProbe> _fastProbeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ObservedShmState> _shmObserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _walHints = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActiveRunTiming> _activeRuns = new(StringComparer.Ordinal);
    private string? _lastKnownModelName;
    private long _lastHostExitMs = long.MinValue;
    private string? _cachedWalScanDir;
    private DateTime _cachedWalDirWriteUtc;
    private long _cachedWalScanTickMs = long.MinValue;
    private List<string>? _cachedActiveWalPaths;

    internal readonly record struct ShmStamp(
        bool Present,
        uint Version,
        uint ChangeCounter,
        uint MaxFrame,
        uint PageCount,
        ulong FrameCksum,
        ulong Salt,
        ulong HeaderCksum)
    {
        public static readonly ShmStamp Empty = default;
    }

    internal readonly record struct FileStamp(
        long DbWriteTicks,
        long DbLength,
        long WalWriteTicks,
        long WalLength,
        ShmStamp Shm = default);

    internal readonly record struct FastProbeStamp(
        long WalLength,
        long WalWriteTicks,
        ShmStamp Shm);

    internal sealed class PrefixTailList<T>(IReadOnlyList<T> prefix, IReadOnlyList<T> tail) : IReadOnlyList<T>
    {
        public int Count => prefix.Count + tail.Count;

        public T this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Count)
                    throw new ArgumentOutOfRangeException(nameof(index));
                return index < prefix.Count ? prefix[index] : tail[index - prefix.Count];
            }
        }

        public IEnumerator<T> GetEnumerator()
        {
            for (var i = 0; i < prefix.Count; i++) yield return prefix[i];
            for (var i = 0; i < tail.Count; i++) yield return tail[i];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal sealed record DbReadResult(
        IReadOnlyList<UsageEvent> Events,
        int? LastStepStatus,
        string? LatestModelName,
        bool TransientBusy = false,
        AgyContextWindowSnapshot? LatestContext = null,
        AgyTaskChecklistProgress? LatestChecklist = null,
        int MaxGenIdx = int.MinValue,
        AgyContextWindowSnapshot? ImmutableContext = null,
        IReadOnlyList<UsageEvent>? ImmutableEvents = null);

    internal sealed record FastProbeDbState(
        int? LastStepStatus,
        string? LatestModelName,
        bool Cacheable = true,
        AgyContextWindowSnapshot? LatestContext = null,
        AgyTaskChecklistProgress? LatestChecklist = null,
        int TurnStartIdx = TurnBoundaryUnknown,
        bool ChecklistTransientBusy = false);

    private sealed record CachedDb(FileStamp Stamp, DbReadResult Result, long ReadTick);
    private sealed record CachedFastProbe(FastProbeStamp Stamp, FastProbeDbState State, long ReadTick);

    private sealed record ObservedShmState(ShmStamp LastStamp, long LastChangeMs);

    private sealed record ActiveRunTiming(string TaskKey, long StartedAtMs, long LastSeenMs);

    private readonly record struct DiscoveredDbFile(string FullPath, string Name, DateTime WriteUtc, long Length);

    private readonly record struct DiscoveredWalFile(string FullPath, DateTime WriteUtc, long Length);

    private readonly record struct CandidateDb(string Path, DateTime EffectiveWriteUtc, long EffectiveWalMs, long ShmChangeMs, FileStamp Stamp);

    internal sealed record UsageEvent(
        string DedupeKey,
        string ModelName,
        long TimestampMs,
        long TotalTokens);

    internal sealed record DecodedGeneration(
        int Index,
        string ExecutionId,
        string ModelName,
        string RequestId,
        long InputTokens,
        long CacheReadTokens,
        long OutputTokens,
        int[] StepIndices,
        AgyContextWindowSnapshot? ContextWindow = null);

    public AgyUsageReader(Func<bool>? isHostProcessAlive = null)
        : this(isHostProcessAlive, null) { }

    internal AgyUsageReader(Func<bool>? isHostProcessAlive, Action<AgyUsageReader>? onHostExit)
    {
        _isHostProcessAlive = isHostProcessAlive;
        if (isHostProcessAlive is null)
            _hostProbe = new HostProbe(ScanHost, onHostExit is null ? null : WatchHost,
                onHostExit is null ? null : () => onHostExit(this), () => Environment.TickCount64);
    }

    /// <summary>
    /// Records a short-lived WAL filename hint from <see cref="FileSystemWatcher"/> so the fast probe
    /// refreshes exact <see cref="FileInfo"/> metadata even if NTFS <c>FindFirstFile</c> briefly lags at 0 bytes.
    /// </summary>
    internal void NotifyWalHint(string? fullPathOrName)
    {
        if (string.IsNullOrWhiteSpace(fullPathOrName)) return;

        var fileName = Path.GetFileName(fullPathOrName);
        if (string.IsNullOrWhiteSpace(fileName)
            || !fileName.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var nowTick = Environment.TickCount64;
        lock (_cacheGate)
        {
            _walHints[fileName] = nowTick;
            if (_walHints.Count > MaxWalHintEntries)
            {
                string? oldestKey = null;
                var oldestTick = long.MaxValue;
                foreach (var kv in _walHints)
                {
                    if (kv.Value < oldestTick)
                    {
                        oldestTick = kv.Value;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey is not null)
                    _walHints.Remove(oldestKey);
            }
        }
    }

    /// <summary>
    /// Reads the first 48 bytes of SQLite's <c>.db-shm</c> WAL-index header directly from Windows cache
    /// with full sharing (<c>ReadWrite | Delete</c>). Returns <see cref="ShmStamp.Empty"/> gracefully if
    /// absent, zeroed, or inaccessible.
    /// </summary>
    internal static ShmStamp ReadShmStamp(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            return ShmStamp.Empty;

        var shmPath = dbPath + "-shm";
        if (!File.Exists(shmPath))
            return ShmStamp.Empty;

        try
        {
            using var handle = File.OpenHandle(
                shmPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            Span<byte> buf = stackalloc byte[48];
            buf.Clear();
            var totalRead = 0;
            while (totalRead < buf.Length)
            {
                var read = RandomAccess.Read(handle, buf[totalRead..], totalRead);
                if (read <= 0) break;
                totalRead += read;
            }

            if (totalRead < 24)
                return ShmStamp.Empty;

            var version = BinaryPrimitives.ReadUInt32LittleEndian(buf[0..4]);
            var changeCounter = BinaryPrimitives.ReadUInt32LittleEndian(buf[8..12]);
            var maxFrame = BinaryPrimitives.ReadUInt32LittleEndian(buf[16..20]);
            var pageCount = BinaryPrimitives.ReadUInt32LittleEndian(buf[20..24]);
            var frameCksum = BinaryPrimitives.ReadUInt64LittleEndian(buf[24..32]);
            var salt = BinaryPrimitives.ReadUInt64LittleEndian(buf[32..40]);
            var headerCksum = BinaryPrimitives.ReadUInt64LittleEndian(buf[40..48]);

            if (version == 0
                && changeCounter == 0
                && maxFrame == 0
                && pageCount == 0
                && frameCksum == 0
                && salt == 0
                && headerCksum == 0)
            {
                return ShmStamp.Empty;
            }

            return new ShmStamp(
                Present: true,
                Version: version,
                ChangeCounter: changeCounter,
                MaxFrame: maxFrame,
                PageCount: pageCount,
                FrameCksum: frameCksum,
                Salt: salt,
                HeaderCksum: headerCksum);
        }
        catch
        {
            return ShmStamp.Empty;
        }
    }

    /// <summary>
    /// Check active WAL files only while the host is alive. On WAL or SHM changes, read the
    /// most recent model and valid context from the database.
    /// </summary>
    public AgyFastProbeResult ProbeRunningConversations(
        string conversationsDir,
        long nowMs,
        string? fallbackModelName = null,
        Func<bool>? isHostProcessAlive = null,
        bool bypassHostAliveCache = false)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(conversationsDir) || !Directory.Exists(conversationsDir))
        {
            ClearActiveRuns();
            return new AgyFastProbeResult([], 0, 0, 0, sw.ElapsedMilliseconds, HostAlive: false, RunningTasks: []);
        }

        if (!CheckHostProcessAlive(isHostProcessAlive, bypassHostAliveCache))
        {
            ClearActiveRuns();
            return new AgyFastProbeResult([], 0, 0, 0, sw.ElapsedMilliseconds, HostAlive: false, RunningTasks: []);
        }

        var walHints = SnapshotActiveWalHints();
        var minRecentUtc = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0L, nowMs - WalFreshnessWindowMs - 10_000L)).UtcDateTime;
        var candidateWals = GetCandidateWalPaths(conversationsDir, minRecentUtc, walHints);
        if (candidateWals is null)
            return new AgyFastProbeResult([], 0, 0, 0, sw.ElapsedMilliseconds, HostAlive: true, RunningTasks: []);

        var activeWalFiles = 0;
        var probedDatabases = 0;
        var cacheHits = 0;
        var activeDbPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeOpaqueKeys = new HashSet<string>(StringComparer.Ordinal);
        var runningCandidates = new List<(long EffectiveWalMs, AgyRunningConversation Conversation)>();
        var taskCandidates = new List<(long EffectiveWalMs, string OpaqueKey, AgyRunningTaskInfo Task)>();

        foreach (var walFullPath in candidateWals)
        {
            if (!TryGetActiveWalMeta(walFullPath, out var walLen, out var walWriteTicks))
                continue;

            activeWalFiles++;
            var dbPath = walFullPath[..^4];
            activeDbPaths.Add(dbPath);

            var walWriteMs = new DateTimeOffset(walWriteTicks, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var shmStamp = ReadShmStamp(dbPath);
            var shmChangeMs = ObserveShmAndGetChangeMs(dbPath, shmStamp, nowMs);
            var effectiveWalMs = Math.Max(walWriteMs, shmChangeMs);

            if (effectiveWalMs <= Volatile.Read(ref _lastHostExitMs)) continue;
            var walAgeMs = nowMs - effectiveWalMs;
            if (walAgeMs < -WalFutureSkewAllowanceMs || walAgeMs > WalFreshnessWindowMs)
                continue;

            var stamp = new FastProbeStamp(walLen, walWriteTicks, shmStamp);
            var state = ResolveFastProbeState(dbPath, stamp, ref probedDatabases, ref cacheHits);

            var hasStepPhase = TryMapRunningPhase(state.LastStepStatus, out var convPhase);
            var hasShmFallback = !hasStepPhase
                && state.LastStepStatus is null
                && !state.Cacheable
                && shmChangeMs > 0
                && (nowMs - shmChangeMs) <= WalFreshnessWindowMs;

            if (!hasStepPhase && !hasShmFallback)
                continue;

            string? concreteModelName = null;
            if (!string.IsNullOrWhiteSpace(state.LatestModelName))
            {
                concreteModelName = state.LatestModelName;
                RememberConcreteModelName(concreteModelName);
            }

            var opaqueKey = HashOpaqueConversationKey(dbPath);
            activeOpaqueKeys.Add(opaqueKey);
            var (taskKey, elapsed) = RecordActiveRunElapsed(opaqueKey, nowMs);

            var taskModel = ToSafeShortTaskModelName(concreteModelName ?? ResolveKnownFallbackModel(fallbackModelName));
            var taskPhase = hasStepPhase ? MapTaskPhase(state.LastStepStatus) : "Running";
            var taskContext = state.LatestContext is { IsValid: true } ctx
                ? ctx with { SampledAtMs = effectiveWalMs > 0 ? effectiveWalMs : nowMs }
                : null;
            taskCandidates.Add((
                effectiveWalMs,
                opaqueKey,
                new AgyRunningTaskInfo(taskKey, taskPhase, elapsed, taskModel, taskContext, state.LatestChecklist)));

            if (hasStepPhase)
            {
                var convModel = concreteModelName ?? ResolveFallbackModelName(fallbackModelName);
                var safeConvId = SanitizeConversationId(dbPath, opaqueKey);
                runningCandidates.Add((
                    effectiveWalMs,
                    new AgyRunningConversation(
                        ConversationId: safeConvId,
                        ModelName: convModel,
                        ShortName: AgyQuotaFormat.ShortenModelName(convModel),
                        PoolKey: AgyQuotaFormat.ClassifyModelPool(convModel),
                        Phase: convPhase)));
            }
        }

        PruneFastProbeCache(activeDbPaths);
        PruneActiveRuns(activeOpaqueKeys);

        var runningConversations = SortRunningConversations(runningCandidates);
        var runningTasks = SortRunningTasks(taskCandidates);

        return new AgyFastProbeResult(
            RunningConversations: runningConversations,
            ActiveWalFiles: activeWalFiles,
            ProbedDatabases: probedDatabases,
            CacheHits: cacheHits,
            ElapsedMs: sw.ElapsedMilliseconds,
            HostAlive: true,
            RunningTasks: runningTasks);
    }

    public AgyUsageSummary ReadUsage(string conversationsDir, long nowMs) =>
        ReadUsage(conversationsDir, nowMs, isHostProcessAlive: null);

    public AgyUsageSummary ReadUsage(string conversationsDir, long nowMs, Func<bool>? isHostProcessAlive)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(conversationsDir) || !Directory.Exists(conversationsDir))
        {
            ClearActiveRuns();
            return new AgyUsageSummary(null, null, [], 0, 0, sw.ElapsedMilliseconds, [], []);
        }

        var cutoffMs = nowMs - SevenDaysMs;
        var cutoffUtc = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0L, cutoffMs)).UtcDateTime.AddHours(-1);
        var minRecentWalUtc = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0L, nowMs - WalFreshnessWindowMs - 10_000L)).UtcDateTime;
        var walHints = SnapshotActiveWalHints();

        if (!TryDiscoverConversationFiles(
                conversationsDir,
                minRecentWalUtc,
                walHints,
                out var dbFiles,
                out var walByDbName,
                out var shmDbNames)
            || dbFiles.Count == 0)
        {
            ClearActiveRuns();
            return new AgyUsageSummary(null, null, [], 0, 0, sw.ElapsedMilliseconds, [], []);
        }

        var selected = SelectCandidateDatabases(dbFiles, walByDbName, shmDbNames, nowMs, cutoffUtc);
        var resolvedResults = LoadConversationResults(selected, out var scanned, out var cacheHits);
        var (activeModelName, topModels) = AggregateUsageWindow(resolvedResults, cutoffMs);

        if (!string.IsNullOrWhiteSpace(activeModelName))
            RememberConcreteModelName(activeModelName);

        var hostAlive = CheckHostProcessAlive(isHostProcessAlive, bypassCache: false);
        var (runningConversations, runningTasks) = CollectRunningConversationsAndTasks(
            selected,
            resolvedResults,
            nowMs,
            activeModelName,
            hostAlive);

        var activeShort = string.IsNullOrWhiteSpace(activeModelName)
            ? null
            : AgyQuotaFormat.ShortenModelName(activeModelName);

        return new AgyUsageSummary(
            ActiveModelName: activeModelName,
            ActiveModelShortName: activeShort,
            TopModels: topModels,
            ScannedDatabases: scanned,
            CacheHits: cacheHits,
            ElapsedMs: sw.ElapsedMilliseconds,
            RunningConversations: runningConversations,
            RunningTasks: runningTasks) { HostAlive = hostAlive };
    }

    internal IReadOnlyList<AgyRunningTaskInfo> RefreshLiveTaskElapsed(
        IReadOnlyList<AgyRunningTaskInfo> tasks,
        long nowMs)
    {
        if (tasks.Count == 0) return tasks;

        lock (_cacheGate)
        {
            if (_activeRuns.Count == 0) return tasks;

            var updated = new AgyRunningTaskInfo[tasks.Count];
            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                ActiveRunTiming? matched = null;
                foreach (var timing in _activeRuns.Values)
                {
                    if (string.Equals(timing.TaskKey, task.TaskKey, StringComparison.Ordinal))
                    {
                        matched = timing;
                        break;
                    }
                }

                updated[i] = matched is not null
                    ? task with { Elapsed = TimeSpan.FromMilliseconds(Math.Max(0L, nowMs - matched.StartedAtMs)) }
                    : task;
            }
            return updated;
        }
    }

    private List<string>? GetCandidateWalPaths(
        string conversationsDir,
        DateTime minRecentUtc,
        HashSet<string>? walHints)
    {
        DateTime dirWriteUtc;
        try
        {
            dirWriteUtc = Directory.GetLastWriteTimeUtc(conversationsDir);
        }
        catch
        {
            return null;
        }

        var nowTick = Environment.TickCount64;
        lock (_cacheGate)
        {
            if (_cachedActiveWalPaths is not null
                && string.Equals(_cachedWalScanDir, conversationsDir, StringComparison.OrdinalIgnoreCase)
                && dirWriteUtc == _cachedWalDirWriteUtc
                && (nowTick - _cachedWalScanTickMs) >= 0
                && (nowTick - _cachedWalScanTickMs) < WalDirFullScanIntervalMs)
            {
                if (walHints is { Count: > 0 })
                {
                    var seen = new HashSet<string>(_cachedActiveWalPaths, StringComparer.OrdinalIgnoreCase);
                    var merged = new List<string>(_cachedActiveWalPaths.Count + walHints.Count);
                    merged.AddRange(_cachedActiveWalPaths);
                    foreach (var hintName in walHints)
                    {
                        var fullHint = Path.Combine(conversationsDir, hintName);
                        if (seen.Add(fullHint))
                        {
                            merged.Add(fullHint);
                            _cachedActiveWalPaths.Add(fullHint);
                        }
                    }
                    return merged;
                }

                return [.. _cachedActiveWalPaths];
            }
        }

        var scanned = EnumerateCandidateWals(conversationsDir, minRecentUtc, walHints);
        if (scanned is null)
            return null;

        lock (_cacheGate)
        {
            _cachedWalScanDir = conversationsDir;
            _cachedWalDirWriteUtc = dirWriteUtc;
            _cachedWalScanTickMs = nowTick;
            _cachedActiveWalPaths = [.. scanned];
        }

        return scanned;
    }

    private static List<string>? EnumerateCandidateWals(
        string conversationsDir,
        DateTime minRecentUtc,
        HashSet<string>? walHints)
    {
        var candidateWals = new List<string>();
        try
        {
            var enumerable = new FileSystemEnumerable<string>(
                conversationsDir,
                (ref FileSystemEntry entry) => entry.ToFullPath(),
                new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = false,
                    ReturnSpecialDirectories = false,
                    MatchCasing = MatchCasing.CaseInsensitive,
                })
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    if (entry.IsDirectory) return false;
                    if (!entry.FileName.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase)) return false;
                    if (entry.Length > 0) return true;
                    if (entry.LastWriteTimeUtc >= minRecentUtc) return true;
                    return walHints is { Count: > 0 } && walHints.Contains(entry.FileName.ToString());
                },
            };

            foreach (var walPath in enumerable)
                candidateWals.Add(walPath);

            return candidateWals;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetActiveWalMeta(string walFullPath, out long walLen, out long walWriteTicks)
    {
        walLen = 0;
        walWriteTicks = 0;
        try
        {
            var walInfo = new FileInfo(walFullPath);
            if (!walInfo.Exists) return false;
            walLen = walInfo.Length;
            if (walLen <= 0) return false;
            walWriteTicks = walInfo.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private FastProbeDbState ResolveFastProbeState(
        string dbPath,
        FastProbeStamp stamp,
        ref int probedDatabases,
        ref int cacheHits)
    {
        lock (_cacheGate)
        {
            if (_fastProbeCache.TryGetValue(dbPath, out var cached)
                && cached.Stamp == stamp && Environment.TickCount64 - cached.ReadTick < RevalidateTailMs)
            {
                cacheHits++;
                return cached.State;
            }
        }

        probedDatabases++;
        var state = ReadFastProbeState(dbPath);
        if (state.Cacheable)
        {
            lock (_cacheGate)
            {
                _fastProbeCache[dbPath] = new CachedFastProbe(stamp, state, Environment.TickCount64);
            }
            return state;
        }

        // 瞬时锁库时不覆盖缓存：模型与上下文属于会话级状态可安全沿用；
        // 清单属于轮次级状态，仅在本次清单读取本身遇锁且确认仍处于同一用户轮次时沿用，避免把上一轮旧清单带入新一轮。
        lock (_cacheGate)
        {
            if (_fastProbeCache.TryGetValue(dbPath, out var prev))
            {
                var canKeepChecklist = state.LatestChecklist is null
                    && state.ChecklistTransientBusy
                    && state.TurnStartIdx >= NoUserInputTurnBoundary
                    && prev.State.TurnStartIdx == state.TurnStartIdx
                    && prev.State.LatestChecklist is { } prevChecklist
                    && prevChecklist.SourceStepIdx > state.TurnStartIdx;

                return state with
                {
                    LatestModelName = state.LatestModelName ?? prev.State.LatestModelName,
                    LatestContext = state.LatestContext ?? prev.State.LatestContext,
                    LatestChecklist = state.LatestChecklist ?? (canKeepChecklist ? prev.State.LatestChecklist : null),
                };
            }
        }
        return state;
    }

    private static bool TryDiscoverConversationFiles(
        string conversationsDir,
        DateTime minRecentWalUtc,
        HashSet<string>? walHints,
        out List<DiscoveredDbFile> dbFiles,
        out Dictionary<string, DiscoveredWalFile> walByDbName,
        out HashSet<string> shmDbNames)
    {
        // Single directory enumeration for *.db, *.db-wal, and *.db-shm avoids thousands of per-file Win32 stat syscalls.
        dbFiles = [];
        walByDbName = new Dictionary<string, DiscoveredWalFile>(StringComparer.OrdinalIgnoreCase);
        shmDbNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var dirInfo = new DirectoryInfo(conversationsDir);
            foreach (var fi in dirInfo.EnumerateFiles("*.db*"))
            {
                var name = fi.Name;
                if (name.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
                {
                    if (fi.Length > 0)
                        dbFiles.Add(new DiscoveredDbFile(fi.FullName, name, fi.LastWriteTimeUtc, fi.Length));
                }
                else if (name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase))
                {
                    var baseDbName = name[..^4];
                    var walWriteUtc = fi.LastWriteTimeUtc;
                    var walLen = fi.Length;

                    // Bypass stale FindFirstFile metadata for active/recent WAL files via exact GetFileAttributesEx.
                    if (walLen > 0
                        || walWriteUtc >= minRecentWalUtc
                        || (walHints is { Count: > 0 } && walHints.Contains(name)))
                    {
                        try
                        {
                            var exactInfo = new FileInfo(fi.FullName);
                            if (exactInfo.Exists)
                            {
                                walLen = exactInfo.Length;
                                walWriteUtc = exactInfo.LastWriteTimeUtc;
                            }
                        }
                        catch
                        {
                            // Keep enumerated fallback metadata.
                        }
                    }

                    walByDbName[baseDbName] = new DiscoveredWalFile(fi.FullName, walWriteUtc, walLen);
                }
                else if (name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase))
                {
                    shmDbNames.Add(name[..^4]);
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private List<CandidateDb> SelectCandidateDatabases(
        List<DiscoveredDbFile> dbFiles,
        Dictionary<string, DiscoveredWalFile> walByDbName,
        HashSet<string> shmDbNames,
        long nowMs,
        DateTime cutoffUtc)
    {
        var candidates = new List<CandidateDb>(dbFiles.Count);
        foreach (var db in dbFiles)
        {
            var effectiveWrite = db.WriteUtc;
            long walTicks = 0;
            long walLen = -1;
            long effectiveWalMs = 0;
            long shmChangeMs = 0;
            var shmStamp = ShmStamp.Empty;

            if (walByDbName.TryGetValue(db.Name, out var wal))
            {
                walTicks = wal.WriteUtc.Ticks;
                walLen = wal.Length;
                if (wal.WriteUtc > effectiveWrite)
                    effectiveWrite = wal.WriteUtc;

                if (walLen > 0)
                {
                    var walWriteMs = new DateTimeOffset(walTicks, TimeSpan.Zero).ToUnixTimeMilliseconds();
                    if (shmDbNames.Contains(db.Name))
                        shmStamp = ReadShmStamp(db.FullPath);

                    shmChangeMs = ObserveShmAndGetChangeMs(db.FullPath, shmStamp, nowMs);
                    effectiveWalMs = Math.Max(walWriteMs, shmChangeMs);
                    if (shmChangeMs > 0)
                    {
                        var shmUtc = DateTimeOffset.FromUnixTimeMilliseconds(shmChangeMs).UtcDateTime;
                        if (shmUtc > effectiveWrite)
                            effectiveWrite = shmUtc;
                    }
                }
            }

            candidates.Add(new CandidateDb(
                db.FullPath,
                effectiveWrite,
                effectiveWalMs,
                shmChangeMs,
                new FileStamp(db.WriteUtc.Ticks, db.Length, walTicks, walLen, shmStamp)));
        }

        candidates.Sort((a, b) => b.EffectiveWriteUtc.CompareTo(a.EffectiveWriteUtc));

        var selected = new List<CandidateDb>(Math.Min(candidates.Count, MaxFilesToScan));
        foreach (var c in candidates)
        {
            if (selected.Count >= MaxFilesToScan) break;
            if (c.EffectiveWriteUtc >= cutoffUtc)
                selected.Add(c);
        }

        // If no DB was touched in the last 7 days (e.g. idle user or synthetic future test clock),
        // still scan a few most recent DBs to discover active model cleanly.
        if (selected.Count == 0)
        {
            var fallbackCount = Math.Min(candidates.Count, FallbackRecentFiles);
            for (var i = 0; i < fallbackCount; i++)
                selected.Add(candidates[i]);
        }

        return selected;
    }

    private DbReadResult?[] LoadConversationResults(
        List<CandidateDb> selected,
        out int scanned,
        out int cacheHits)
    {
        cacheHits = 0;
        var selectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolvedResults = new DbReadResult?[selected.Count];
        var toScan = new List<(int Slot, string Path, FileStamp Stamp, DbReadResult? Previous)>();

        lock (_cacheGate)
        {
            for (var i = 0; i < selected.Count; i++)
            {
                var cand = selected[i];
                selectedPaths.Add(cand.Path);
                if (_cache.TryGetValue(cand.Path, out var cached))
                {
                    if (cached.Stamp == cand.Stamp && Environment.TickCount64 - cached.ReadTick < RevalidateTailMs)
                    {
                        resolvedResults[i] = cached.Result;
                        cacheHits++;
                    }
                    else
                    {
                        toScan.Add((i, cand.Path, cand.Stamp, cached.Result));
                    }
                }
                else
                {
                    toScan.Add((i, cand.Path, cand.Stamp, null));
                }
            }
        }

        scanned = toScan.Count;
        if (scanned == 1)
        {
            var item = toScan[0];
            var res = ReadSingleDatabaseWithState(item.Path, item.Previous);
            lock (_cacheGate)
            {
                resolvedResults[item.Slot] = StoreOrKeepPrevious(item.Path, item.Stamp, res);
            }
        }
        else if (scanned > 1)
        {
            var fresh = new ConcurrentBag<(int Slot, string Path, FileStamp Stamp, DbReadResult Result)>();
            var dop = Math.Clamp(Environment.ProcessorCount, 1, 4);
            Parallel.ForEach(
                toScan,
                new ParallelOptions { MaxDegreeOfParallelism = dop },
                item =>
                {
                    var res = ReadSingleDatabaseWithState(item.Path, item.Previous);
                    fresh.Add((item.Slot, item.Path, item.Stamp, res));
                });

            lock (_cacheGate)
            {
                foreach (var item in fresh)
                    resolvedResults[item.Slot] = StoreOrKeepPrevious(item.Path, item.Stamp, item.Result);
            }
        }

        PruneCache(selectedPaths);
        return resolvedResults;
    }

    /// <summary>
    /// 完整读到的结果写入缓存；瞬时失败（BUSY / LOCKED / 读到一半出错）不写缓存，
    /// 有上一次的完整结果就沿用它的用量事件（缓存里的旧戳不变，下个 tick 会重读），没有才用这次的空结果。
    /// 必须在 <see cref="_cacheGate"/> 内调用。
    /// </summary>
    private DbReadResult StoreOrKeepPrevious(string path, FileStamp stamp, DbReadResult result)
    {
        if (!result.TransientBusy)
        {
            _cache[path] = new CachedDb(stamp, result, Environment.TickCount64);
            return result;
        }

        return _cache.TryGetValue(path, out var previous)
            // 步骤状态与轮次清单置空：此刻读不到最新步骤与轮次边界，交给"瞬时锁 + .db-shm 仍在变 → Running"兜底，
            // 且不把上一轮旧清单带入可能已开始的新一轮
            ? previous.Result with { TransientBusy = true, LastStepStatus = null, LatestChecklist = null }
            : result;
    }

    private static (string? ActiveModelName, AgyModelUsage[] TopModels) AggregateUsageWindow(
        DbReadResult?[] resolvedResults,
        long cutoffMs)
    {
        var uniqueEvents = new Dictionary<string, UsageEvent>(StringComparer.Ordinal);
        for (var i = 0; i < resolvedResults.Length; i++)
        {
            var res = resolvedResults[i];
            if (res is null) continue;
            var events = res.Events;
            for (var j = 0; j < events.Count; j++)
            {
                var ev = events[j];
                if (!uniqueEvents.ContainsKey(ev.DedupeKey))
                    uniqueEvents[ev.DedupeKey] = ev;
            }
        }

        string? activeModelName = null;
        long activeModelTs = long.MinValue;
        var aggregates = new Dictionary<string, (int Requests, long TotalTokens, long LastUsedMs)>(StringComparer.Ordinal);

        foreach (var ev in uniqueEvents.Values)
        {
            if (string.IsNullOrWhiteSpace(ev.ModelName)) continue;

            if (ev.TimestampMs > 0 && ev.TimestampMs > activeModelTs)
            {
                activeModelTs = ev.TimestampMs;
                activeModelName = ev.ModelName;
            }
            else if (activeModelName is null && ev.TimestampMs == 0)
            {
                activeModelName = ev.ModelName;
            }

            if (ev.TimestampMs < cutoffMs) continue;

            if (!aggregates.TryGetValue(ev.ModelName, out var agg))
                agg = (0, 0L, 0L);

            aggregates[ev.ModelName] = (
                agg.Requests + 1,
                agg.TotalTokens + ev.TotalTokens,
                Math.Max(agg.LastUsedMs, ev.TimestampMs));
        }

        var topModels = aggregates
            .OrderByDescending(kv => kv.Value.TotalTokens)
            .ThenByDescending(kv => kv.Value.Requests)
            .ThenByDescending(kv => kv.Value.LastUsedMs)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(MaxTopModels)
            .Select(kv => new AgyModelUsage(
                ModelName: kv.Key,
                ShortName: AgyQuotaFormat.ShortenModelName(kv.Key),
                PoolKey: AgyQuotaFormat.ClassifyModelPool(kv.Key),
                Requests: kv.Value.Requests,
                TotalTokens: kv.Value.TotalTokens,
                LastUsedMs: kv.Value.LastUsedMs,
                IsActive: string.Equals(kv.Key, activeModelName, StringComparison.Ordinal)))
            .ToArray();

        return (activeModelName, topModels);
    }

    private (AgyRunningConversation[] Conversations, AgyRunningTaskInfo[] Tasks) CollectRunningConversationsAndTasks(
        List<CandidateDb> selected,
        DbReadResult?[] resolvedResults,
        long nowMs,
        string? activeModelName,
        bool hostAlive)
    {
        // Detect live running conversations only when ALL 4 conditions hold:
        // (1) Antigravity host process alive, (2) .db-wal exists & size > 0,
        // (3) effective .db-wal / observed .db-shm freshness within <= 90s of nowMs,
        // (4) last step status in {1, 2, 8} (or transient lock with live .db-shm mutation -> "Running" task).
        var runningCandidates = new List<(long EffectiveWalMs, AgyRunningConversation Conversation)>();
        var taskEntries = new List<(long EffectiveWalMs, string OpaqueKey, string Phase, string? ModelName, AgyContextWindowSnapshot? Context, AgyTaskChecklistProgress? Checklist)>();

        for (var i = 0; i < selected.Count; i++)
        {
            var cand = selected[i];
            var result = resolvedResults[i];
            if (result is null) continue;
            if (cand.Stamp.WalLength <= 0 || cand.EffectiveWalMs <= 0) continue;

            if (cand.EffectiveWalMs <= Volatile.Read(ref _lastHostExitMs)) continue;
            var walAgeMs = nowMs - cand.EffectiveWalMs;
            if (walAgeMs < -WalFutureSkewAllowanceMs || walAgeMs > WalFreshnessWindowMs)
                continue;

            var hasStepPhase = TryMapRunningPhase(result.LastStepStatus, out var convPhase);
            var hasShmFallback = !hasStepPhase
                && result.LastStepStatus is null
                && result.TransientBusy
                && cand.ShmChangeMs > 0
                && (nowMs - cand.ShmChangeMs) <= WalFreshnessWindowMs;

            if (!hasStepPhase && !hasShmFallback)
                continue;

            var opaqueKey = HashOpaqueConversationKey(cand.Path);
            var concreteOrFallback = !string.IsNullOrWhiteSpace(result.LatestModelName)
                ? result.LatestModelName
                : ResolveKnownFallbackModel(activeModelName);

            var taskPhase = hasStepPhase ? MapTaskPhase(result.LastStepStatus) : "Running";
            var taskContext = result.LatestContext is { IsValid: true } ctx
                ? ctx with { SampledAtMs = cand.EffectiveWalMs > 0 ? cand.EffectiveWalMs : nowMs }
                : null;
            taskEntries.Add((
                cand.EffectiveWalMs,
                opaqueKey,
                taskPhase,
                ToSafeShortTaskModelName(concreteOrFallback),
                taskContext,
                result.LatestChecklist));

            if (hasStepPhase)
            {
                var convModel = !string.IsNullOrWhiteSpace(result.LatestModelName)
                    ? result.LatestModelName
                    : ResolveFallbackModelName(activeModelName);
                var safeConvId = SanitizeConversationId(cand.Path, opaqueKey);

                runningCandidates.Add((
                    cand.EffectiveWalMs,
                    new AgyRunningConversation(
                        ConversationId: safeConvId,
                        ModelName: convModel,
                        ShortName: AgyQuotaFormat.ShortenModelName(convModel),
                        PoolKey: AgyQuotaFormat.ClassifyModelPool(convModel),
                        Phase: convPhase)));
            }
        }

        if (taskEntries.Count == 0 || !hostAlive)
        {
            ClearActiveRuns();
            return ([], []);
        }

        var activeOpaqueKeys = new HashSet<string>(StringComparer.Ordinal);
        var taskCandidates = new List<(long EffectiveWalMs, string OpaqueKey, AgyRunningTaskInfo Task)>(taskEntries.Count);
        foreach (var entry in taskEntries)
        {
            activeOpaqueKeys.Add(entry.OpaqueKey);
            var (taskKey, elapsed) = RecordActiveRunElapsed(entry.OpaqueKey, nowMs);
            taskCandidates.Add((
                entry.EffectiveWalMs,
                entry.OpaqueKey,
                new AgyRunningTaskInfo(taskKey, entry.Phase, elapsed, entry.ModelName, entry.Context, entry.Checklist)));
        }

        PruneActiveRuns(activeOpaqueKeys);
        return (SortRunningConversations(runningCandidates), SortRunningTasks(taskCandidates));
    }

    private static AgyRunningConversation[] SortRunningConversations(
        List<(long EffectiveWalMs, AgyRunningConversation Conversation)> candidates) =>
        candidates.Count == 0
            ? []
            : candidates
                .OrderByDescending(c => c.EffectiveWalMs)
                .ThenBy(c => c.Conversation.ConversationId, StringComparer.Ordinal)
                .Select(c => c.Conversation)
                .ToArray();

    private static AgyRunningTaskInfo[] SortRunningTasks(
        List<(long EffectiveWalMs, string OpaqueKey, AgyRunningTaskInfo Task)> candidates) =>
        candidates.Count == 0
            ? []
            : candidates
                .OrderByDescending(c => c.EffectiveWalMs)
                .ThenBy(c => c.OpaqueKey, StringComparer.Ordinal)
                .Select(c => c.Task)
                .ToArray();

    private (string TaskKey, TimeSpan Elapsed) RecordActiveRunElapsed(string opaqueKey, long nowMs)
    {
        lock (_cacheGate)
        {
            if (_activeRuns.TryGetValue(opaqueKey, out var existing))
            {
                var startedAt = existing.StartedAtMs;
                if (nowMs < startedAt)
                {
                    startedAt = nowMs;
                }
                _activeRuns[opaqueKey] = existing with { StartedAtMs = startedAt, LastSeenMs = nowMs };
                return (existing.TaskKey, TimeSpan.FromMilliseconds(Math.Max(0L, nowMs - startedAt)));
            }

            var taskKey = $"#{opaqueKey[..6]}";
            _activeRuns[opaqueKey] = new ActiveRunTiming(taskKey, nowMs, nowMs);
            return (taskKey, TimeSpan.Zero);
        }
    }

    private void PruneActiveRuns(HashSet<string> activeOpaqueKeys)
    {
        lock (_cacheGate)
        {
            if (_activeRuns.Count == 0) return;

            List<string>? toRemove = null;
            foreach (var key in _activeRuns.Keys)
            {
                if (!activeOpaqueKeys.Contains(key))
                {
                    toRemove ??= [];
                    toRemove.Add(key);
                }
            }

            if (toRemove is not null)
            {
                foreach (var key in toRemove)
                    _activeRuns.Remove(key);
            }
        }
    }

    private void ClearActiveRuns()
    {
        lock (_cacheGate)
        {
            _activeRuns.Clear();
        }
    }

    /// <summary>
    /// Computes an opaque 64-bit truncated SHA-256 key from the DB filename without extension
    /// so in-memory task tracking never stores filesystem paths, conversation titles, or emails.
    /// </summary>
    internal static string HashOpaqueConversationKey(string dbPath)
    {
        var name = Path.GetFileNameWithoutExtension(dbPath);
        if (string.IsNullOrWhiteSpace(name)) name = "unknown";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(name.Trim().ToLowerInvariant()));
        return Convert.ToHexString(hash, 0, 8);
    }

    private static string SanitizeConversationId(string dbPath, string opaqueKey)
    {
        var convId = Path.GetFileNameWithoutExtension(dbPath);
        if (string.IsNullOrWhiteSpace(convId) || convId.Contains('@'))
            return opaqueKey;
        return convId;
    }

    private string? ResolveKnownFallbackModel(string? explicitFallback)
    {
        if (!string.IsNullOrWhiteSpace(explicitFallback)
            && !string.Equals(explicitFallback, FallbackRunningModelName, StringComparison.OrdinalIgnoreCase))
        {
            return explicitFallback;
        }

        lock (_cacheGate)
        {
            if (!string.IsNullOrWhiteSpace(_lastKnownModelName))
                return _lastKnownModelName;
        }

        return null;
    }

    private static string? ToSafeShortTaskModelName(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)
            || string.Equals(modelName, FallbackRunningModelName, StringComparison.OrdinalIgnoreCase)
            || modelName.Contains('@')
            || modelName.Contains('/')
            || modelName.Contains('\\'))
        {
            return null;
        }

        var shortened = AgyQuotaFormat.ShortenModelName(modelName);
        if (string.IsNullOrWhiteSpace(shortened)
            || shortened.Contains('@')
            || shortened.Contains('/')
            || shortened.Contains('\\'))
        {
            return null;
        }

        return shortened;
    }

    internal static string MapTaskPhase(int? lastStepStatus) => lastStepStatus switch
    {
        1 => "Thinking",
        2 => "Tool",
        8 => "Generating",
        _ => "Running",
    };

    internal static bool TryMapRunningPhase(int? lastStepStatus, out string phase)
    {
        switch (lastStepStatus)
        {
            case 8:
            case 1:
                phase = "generating";
                return true;
            case 2:
                phase = "tool";
                return true;
            default:
                phase = string.Empty;
                return false;
        }
    }

    // 退出后残留的 language_server 或其他编辑器的同名进程均不能证明 AGY 正在运行。
    private static readonly string[] HostProcessNames = ["Antigravity", "agy"];

    internal static bool IsHostProcessName(ReadOnlySpan<char> exe)
    {
        if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            exe = exe[..^4];
        foreach (var name in HostProcessNames)
            if (exe.Equals(name, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    // 宿主重启后，退出前仍标为 running 的 WAL 必须有新写入才能再次成为活动任务。
    internal void MarkHostExited(long nowMs)
    {
        Volatile.Write(ref _lastHostExitMs, nowMs);
        lock (_cacheGate)
        {
            _activeRuns.Clear();
            _shmObserved.Clear();
            _fastProbeCache.Clear();
        }
    }

    internal static bool DefaultIsHostProcessAlive() => ScanHost().Alive;

    private static (bool Alive, int Pid) ScanHost()
    {
        // 单次 Toolhelp 快照同时匹配全部宿主进程名（GetProcessesByName 每次调用都会完整快照一次系统进程表）
        var found = TryFindHostProcess(out var pid);
        if (found.HasValue) return (found.Value, pid);

        return (Array.Exists(HostProcessNames, HasNamedProcess), 0);
    }

    /// <returns>是否找到任一进程（名称不含 .exe，忽略大小写，与 GetProcessesByName 语义一致）；快照失败返回 null。</returns>
    private static unsafe bool? TryFindHostProcess(out int pid)
    {
        pid = 0;
        nint snapshot;
        try
        {
            snapshot = NativeToolhelp.CreateToolhelp32Snapshot(NativeToolhelp.TH32CS_SNAPPROCESS, 0);
        }
        catch
        {
            return null;
        }

        if (snapshot == 0 || snapshot == NativeToolhelp.INVALID_HANDLE_VALUE)
            return null;

        try
        {
            NativeToolhelp.PROCESSENTRY32W entry = default;
            entry.dwSize = (uint)sizeof(NativeToolhelp.PROCESSENTRY32W);
            if (NativeToolhelp.Process32FirstW(snapshot, &entry) == 0)
                return null;

            do
            {
                var exe = new ReadOnlySpan<char>(entry.szExeFile, NativeToolhelp.MAX_PATH);
                int nul = exe.IndexOf('\0');
                if (nul >= 0) exe = exe[..nul];
                if (IsHostProcessName(exe))
                {
                    pid = (int)entry.th32ProcessID;
                    return true;
                }
            }
            while (NativeToolhelp.Process32NextW(snapshot, &entry) != 0);

            return false;
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeToolhelp.CloseHandle(snapshot);
        }
    }

    // 监视一个代表性宿主 PID：退出时立刻唤醒快速探测，由全量进程检查确认是否仍有其他宿主存活。
    internal sealed class HostProbe(
        Func<(bool Alive, int Pid)> scan,
        Func<int, Action, IDisposable?>? watch,
        Action? wake,
        Func<long> ticks) : IDisposable
    {
        private readonly Lock _gate = new();
        private IDisposable? _subscription;
        private int _pid;
        private long _generation;
        private long _deadline;
        private int _completed;
        private bool _alive;
        private bool _disposed;

        internal bool Check(bool bypass)
        {
            var before = Volatile.Read(ref _completed);
            lock (_gate)
            {
                if (_disposed) return false;
                if (!bypass && (before != _completed || ticks() < _deadline))
                    return _alive;

                var (alive, pid) = scan();
                if (!alive || pid != _pid || _subscription is null)
                {
                    Detach();
                    if (alive && pid > 0 && watch is not null)
                    {
                        var generation = _generation;
                        _pid = pid;
                        _subscription = watch(pid, () => OnExit(generation));
                    }
                }

                _alive = alive;
                // 未能成功挂上退出监听时绝不缓存阳性结果，自动退回每轮核实。
                _deadline = ticks() + (!alive ? 10_000L : _subscription is null ? 0L : 15_000L);
                Volatile.Write(ref _completed, _completed + 1);
                return alive;
            }
        }

        private void OnExit(long generation)
        {
            lock (_gate)
            {
                if (_disposed || _generation != generation) return;
                _deadline = 0;
                Detach();
            }
            wake?.Invoke();
        }

        private void Detach()
        {
            _generation++;
            _subscription?.Dispose();
            _subscription = null;
            _pid = 0;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                Detach();
            }
        }
    }

    private static IDisposable? WatchHost(int pid, Action exited)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            if (IsHostProcessName(process.ProcessName))
            {
                // 注册期间可能同步触发 Exited，转发到线程池避免在持锁路径重入。
                process.Exited += (_, _) => ThreadPool.QueueUserWorkItem(_ => exited());
                process.EnableRaisingEvents = true;
                if (!process.HasExited) return process;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException or UnauthorizedAccessException)
        {
            // 无权限或 PID 竞态已退出时回退常规轮询。
        }
        process?.Dispose();
        return null;
    }

    internal void StopHostWatch() => _hostProbe?.Dispose();

    private bool CheckHostProcessAlive(Func<bool>? overrideCheck, bool bypassCache)
    {
        if (overrideCheck is not null) return overrideCheck();
        return _hostProbe?.Check(bypassCache) ?? _isHostProcessAlive!();
    }

    private long ObserveShmAndGetChangeMs(string dbPath, ShmStamp shm, long nowMs)
    {
        if (!shm.Present)
            return 0L;

        lock (_cacheGate)
        {
            if (_shmObserved.TryGetValue(dbPath, out var prev))
            {
                if (prev.LastStamp != shm)
                {
                    _shmObserved[dbPath] = new ObservedShmState(shm, nowMs);
                    return nowMs;
                }

                if (prev.LastChangeMs > 0 && prev.LastChangeMs <= nowMs + WalFutureSkewAllowanceMs)
                    return prev.LastChangeMs;

                return 0L;
            }

            // First sighting: establish baseline without synthesizing a mutation timestamp,
            // preserving WalFreshnessWindowMs for crashed/stale WALs on cold startup.
            _shmObserved[dbPath] = new ObservedShmState(shm, 0L);
            return 0L;
        }
    }

    private void RememberConcreteModelName(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)
            || string.Equals(modelName, FallbackRunningModelName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (_cacheGate)
        {
            _lastKnownModelName = modelName;
        }
    }

    private string ResolveFallbackModelName(string? explicitFallback)
    {
        if (!string.IsNullOrWhiteSpace(explicitFallback))
            return explicitFallback;

        lock (_cacheGate)
        {
            if (!string.IsNullOrWhiteSpace(_lastKnownModelName))
                return _lastKnownModelName;
        }

        return FallbackRunningModelName;
    }

    private HashSet<string>? SnapshotActiveWalHints()
    {
        var nowTick = Environment.TickCount64;
        lock (_cacheGate)
        {
            if (_walHints.Count == 0) return null;

            HashSet<string>? active = null;
            List<string>? expired = null;

            foreach (var kv in _walHints)
            {
                if ((nowTick - kv.Value) <= WalHintTtlMs)
                {
                    active ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    active.Add(kv.Key);
                }
                else
                {
                    expired ??= [];
                    expired.Add(kv.Key);
                }
            }

            if (expired is not null)
            {
                foreach (var key in expired)
                    _walHints.Remove(key);
            }

            return active;
        }
    }

    private static bool HasNamedProcess(string processName)
    {
        Process[]? procs = null;
        try
        {
            procs = Process.GetProcessesByName(processName);
            return procs.Length > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (procs is not null)
            {
                foreach (var p in procs)
                {
                    try { p.Dispose(); }
                    catch { }
                }
            }
        }
    }

    private void PruneCache(HashSet<string> keepPaths)
    {
        lock (_cacheGate)
        {
            if (_cache.Count > MaxCacheEntries)
            {
                var toRemove = new List<string>();
                foreach (var key in _cache.Keys)
                {
                    if (!keepPaths.Contains(key))
                        toRemove.Add(key);
                }

                foreach (var key in toRemove)
                    _cache.Remove(key);
            }

            if (_shmObserved.Count > MaxCacheEntries)
            {
                var toRemove = new List<string>();
                foreach (var key in _shmObserved.Keys)
                {
                    if (!keepPaths.Contains(key))
                        toRemove.Add(key);
                }

                foreach (var key in toRemove)
                    _shmObserved.Remove(key);
            }
        }
    }

    private void PruneFastProbeCache(HashSet<string> activeDbPaths)
    {
        lock (_cacheGate)
        {
            if (_fastProbeCache.Count > 0)
            {
                List<string>? toRemove = null;
                foreach (var key in _fastProbeCache.Keys)
                {
                    if (!activeDbPaths.Contains(key))
                    {
                        toRemove ??= [];
                        toRemove.Add(key);
                    }
                }

                if (toRemove is not null)
                {
                    foreach (var key in toRemove)
                        _fastProbeCache.Remove(key);
                }
            }

            if (_shmObserved.Count > MaxCacheEntries)
            {
                var toRemove = new List<string>();
                foreach (var key in _shmObserved.Keys)
                {
                    if (!activeDbPaths.Contains(key) && !_cache.ContainsKey(key))
                        toRemove.Add(key);
                }

                foreach (var key in toRemove)
                    _shmObserved.Remove(key);
            }
        }
    }

    private const int ActiveStepTailWindow = 20;

    private static bool HasStepsCoveringIndexAndStepType(nint db, out bool transientError)
    {
        transientError = false;
        nint idxStmt = 0;
        try
        {
            var prepRc = NativeSqlite.PrepareV2(
                db,
                "SELECT 1 FROM sqlite_master WHERE type='index' AND tbl_name='steps' AND name='idx_steps_status' LIMIT 1",
                -1,
                out idxStmt,
                out _);
            if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return false;
            }
            if (prepRc != NativeSqlite.SQLITE_OK || idxStmt == 0)
                return false;

            var stepRc = NativeSqlite.Step(idxStmt);
            if (stepRc == NativeSqlite.SQLITE_BUSY || stepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return false;
            }
            if (stepRc != NativeSqlite.SQLITE_ROW)
                return false;
        }
        finally
        {
            if (idxStmt != 0) _ = NativeSqlite.Finalize(idxStmt);
        }

        nint colStmt = 0;
        try
        {
            var prepRc = NativeSqlite.PrepareV2(db, "SELECT step_type FROM steps LIMIT 0", -1, out colStmt, out _);
            if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return false;
            }
            return prepRc == NativeSqlite.SQLITE_OK && colStmt != 0;
        }
        finally
        {
            if (colStmt != 0) _ = NativeSqlite.Finalize(colStmt);
        }
    }

    private static int? QueryMaxStepIdx(nint db, out bool transientError, out bool hasRows)
    {
        transientError = false;
        hasRows = false;
        nint stmt = 0;
        try
        {
            var prepRc = NativeSqlite.PrepareV2(db, "SELECT MAX(idx) FROM steps", -1, out stmt, out _);
            if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return null;
            }
            if (prepRc != NativeSqlite.SQLITE_OK || stmt == 0)
                return null;

            var stepRc = NativeSqlite.Step(stmt);
            if (stepRc == NativeSqlite.SQLITE_BUSY || stepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return null;
            }
            if (stepRc != NativeSqlite.SQLITE_ROW || NativeSqlite.ColumnType(stmt, 0) == NativeSqlite.SQLITE_NULL)
                return null;

            hasRows = true;
            return NativeSqlite.ColumnInt(stmt, 0);
        }
        finally
        {
            if (stmt != 0) _ = NativeSqlite.Finalize(stmt);
        }
    }

    private static int? QueryLastStepStatus(nint db, out bool transientError)
    {
        transientError = false;

        // 真实 Antigravity DB 同时拥有 idx_steps_status 索引与 step_type 列：
        // 先走覆盖索引 O(log N) 找最新活跃步，避免扫描最近 20 行包含大 payload 的主表页（480KB -> 64KB）。
        if (HasStepsCoveringIndexAndStepType(db, out transientError))
        {
            var maxIdxVal = QueryMaxStepIdx(db, out transientError, out var hasRows);
            if (transientError) return null;
            if (!hasRows || maxIdxVal is not { } maxIdx) return null;

            nint activeStmt = 0;
            try
            {
                var prepRc = NativeSqlite.PrepareV2(
                    db,
                    "SELECT idx, status FROM steps WHERE status IN (1, 2, 8) ORDER BY idx DESC LIMIT 1",
                    -1,
                    out activeStmt,
                    out _);
                if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
                {
                    transientError = true;
                    return null;
                }

                if (prepRc == NativeSqlite.SQLITE_OK && activeStmt != 0)
                {
                    var stepRc = NativeSqlite.Step(activeStmt);
                    if (stepRc == NativeSqlite.SQLITE_BUSY || stepRc == NativeSqlite.SQLITE_LOCKED)
                    {
                        transientError = true;
                        return null;
                    }
                    if (stepRc == NativeSqlite.SQLITE_ROW)
                    {
                        var activeIdx = NativeSqlite.ColumnInt(activeStmt, 0);
                        var activeStatus = NativeSqlite.ColumnInt(activeStmt, 1);
                        if (activeIdx >= maxIdx - (ActiveStepTailWindow - 1))
                            return activeStatus;
                    }
                }
            }
            finally
            {
                if (activeStmt != 0) _ = NativeSqlite.Finalize(activeStmt);
            }

            nint lastStmt = 0;
            try
            {
                var prepRc = NativeSqlite.PrepareV2(
                    db,
                    "SELECT status FROM steps WHERE idx = ?1",
                    -1,
                    out lastStmt,
                    out _);
                if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
                {
                    transientError = true;
                    return null;
                }
                if (prepRc != NativeSqlite.SQLITE_OK || lastStmt == 0)
                    return null;

                _ = NativeSqlite.BindInt(lastStmt, 1, maxIdx);
                var stepRc = NativeSqlite.Step(lastStmt);
                if (stepRc == NativeSqlite.SQLITE_BUSY || stepRc == NativeSqlite.SQLITE_LOCKED)
                {
                    transientError = true;
                    return null;
                }
                if (stepRc == NativeSqlite.SQLITE_ROW)
                {
                    return NativeSqlite.ColumnType(lastStmt, 0) == NativeSqlite.SQLITE_NULL
                        ? null
                        : NativeSqlite.ColumnInt(lastStmt, 0);
                }
                return null;
            }
            finally
            {
                if (lastStmt != 0) _ = NativeSqlite.Finalize(lastStmt);
            }
        }

        if (transientError) return null;

        nint tailStmt = 0;
        try
        {
            // Real Antigravity DBs include `step_type` and update finished steps in-place to status=3;
            // scan the newest 20 steps so an in-flight parallel run_command (status=2) behind faster
            // sibling steps (status=3) never drops running state. Minimal schemas without `step_type`
            // keep single-tail LIMIT 1 semantics.
            var hasStepType = true;
            var prepRc = NativeSqlite.PrepareV2(
                db,
                "SELECT idx, status, step_type FROM steps ORDER BY idx DESC LIMIT 20",
                -1,
                out tailStmt,
                out _);

            if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return null;
            }

            if (prepRc != NativeSqlite.SQLITE_OK || tailStmt == 0)
            {
                hasStepType = false;
                if (tailStmt != 0)
                {
                    _ = NativeSqlite.Finalize(tailStmt);
                    tailStmt = 0;
                }

                prepRc = NativeSqlite.PrepareV2(
                    db,
                    "SELECT idx, status FROM steps ORDER BY idx DESC LIMIT 1",
                    -1,
                    out tailStmt,
                    out _);

                if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
                {
                    transientError = true;
                    return null;
                }

                if (prepRc != NativeSqlite.SQLITE_OK || tailStmt == 0)
                    return null;
            }

            var maxRows = hasStepType ? ActiveStepTailWindow : 1;
            int? newestStatus = null;
            var hasNewest = false;
            var scanned = 0;
            while (scanned < maxRows)
            {
                var stepRc = NativeSqlite.Step(tailStmt);
                if (stepRc == NativeSqlite.SQLITE_BUSY || stepRc == NativeSqlite.SQLITE_LOCKED)
                {
                    transientError = true;
                    return null;
                }

                if (stepRc != NativeSqlite.SQLITE_ROW)
                    break;

                scanned++;
                int? rowStatus = NativeSqlite.ColumnType(tailStmt, 1) == NativeSqlite.SQLITE_NULL
                    ? null
                    : NativeSqlite.ColumnInt(tailStmt, 1);

                if (!hasNewest)
                {
                    newestStatus = rowStatus;
                    hasNewest = true;
                }

                if (hasStepType && TryMapRunningPhase(rowStatus, out _))
                    return rowStatus;
            }

            return newestStatus;
        }
        finally
        {
            if (tailStmt != 0) _ = NativeSqlite.Finalize(tailStmt);
        }
    }

    internal static unsafe FastProbeDbState ReadFastProbeState(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            return EmptyFastProbeState;

        nint db = 0;
        try
        {
            var openRc = NativeSqlite.OpenV2(dbPath, out db, NativeSqlite.SQLITE_OPEN_READONLY, null);
            if (openRc == NativeSqlite.SQLITE_BUSY || openRc == NativeSqlite.SQLITE_LOCKED)
                return new FastProbeDbState(null, null, Cacheable: false);
            if (openRc != NativeSqlite.SQLITE_OK || db == 0)
                return EmptyFastProbeState;

            if (NativeSqlite.Exec(db, "PRAGMA query_only=ON; PRAGMA busy_timeout=150; PRAGMA cache_size=-512;", 0, 0, out var errPtr) != NativeSqlite.SQLITE_OK
                && errPtr != 0)
            {
                NativeSqlite.Free(errPtr);
            }
            else if (errPtr != 0)
            {
                NativeSqlite.Free(errPtr);
            }

            var lastStepStatus = QueryLastStepStatus(db, out var transientStepErr);
            if (transientStepErr)
                return new FastProbeDbState(null, null, Cacheable: false);

            if (!TryMapRunningPhase(lastStepStatus, out _))
                return new FastProbeDbState(lastStepStatus, null);

            string? latestModelName = null;
            AgyContextWindowSnapshot? latestProviderContext = null;
            AgyContextWindowSnapshot? fallbackEstimateContext = null;
            var cacheable = true;

            // A WAL or SHM change can signal an equal-length overwrite of the latest generation.
            nint genStmt = 0;
            try
            {
                // Walk gen_metadata newest-first via PK B-tree and stop as soon as both latest
                // model name and latest provider-backed context window are found (typically 1 row,
                // skipping failed/unlanded estimate-only attempts while retaining estimate fallback
                // when no provider usage exists yet).
                var prepRc = NativeSqlite.PrepareV2(
                    db,
                    "SELECT data FROM gen_metadata ORDER BY idx DESC",
                    -1,
                    out genStmt,
                    out _);

                if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
                {
                    cacheable = false;
                }
                else if (prepRc == NativeSqlite.SQLITE_OK && genStmt != 0)
                {
                    int stepRc;
                    var foundBoth = false;
                    while ((stepRc = NativeSqlite.Step(genStmt)) == NativeSqlite.SQLITE_ROW)
                    {
                        var blobPtr = NativeSqlite.ColumnBlob(genStmt, 0);
                        var blobLen = NativeSqlite.ColumnBytes(genStmt, 0);
                        if (blobPtr == 0 || blobLen <= 0) continue;

                        var span = new ReadOnlySpan<byte>((void*)blobPtr, blobLen);
                        if (!TryDecodeFastProbeGeneration(
                                span,
                                needModel: latestModelName is null,
                                needContext: latestProviderContext is null,
                                out var rowModel,
                                out var rowContext))
                        {
                            continue;
                        }

                        if (latestModelName is null && !string.IsNullOrWhiteSpace(rowModel))
                            latestModelName = rowModel;

                        if (latestProviderContext is null && rowContext is { IsValid: true })
                        {
                            if (rowContext.IsProviderReported)
                                latestProviderContext = rowContext;
                            else if (fallbackEstimateContext is null)
                                fallbackEstimateContext = rowContext;
                        }

                        if (latestModelName is not null && latestProviderContext is not null)
                        {
                            foundBoth = true;
                            break;
                        }
                    }

                    if (!foundBoth && stepRc != NativeSqlite.SQLITE_DONE)
                        cacheable = false;
                }
            }
            finally
            {
                if (genStmt != 0) _ = NativeSqlite.Finalize(genStmt);
            }

            var latestContext = latestProviderContext ?? fallbackEstimateContext;

            var latestChecklist = QueryLatestChecklistProgress(db, out var turnStartIdx, out var checklistBusy);
            if (checklistBusy)
                cacheable = false;

            return new FastProbeDbState(
                lastStepStatus,
                latestModelName,
                Cacheable: cacheable,
                LatestContext: latestContext,
                LatestChecklist: latestChecklist,
                TurnStartIdx: turnStartIdx,
                ChecklistTransientBusy: checklistBusy);
        }
        catch
        {
            return EmptyFastProbeState;
        }
        finally
        {
            if (db != 0) _ = NativeSqlite.CloseV2(db);
        }
    }

    internal static IReadOnlyList<UsageEvent> ReadSingleDatabase(string dbPath) =>
        ReadSingleDatabaseWithState(dbPath).Events;

    internal static DbReadResult ReadSingleDatabaseWithState(string dbPath) =>
        ReadSingleDatabaseWithState(dbPath, previous: null);

    internal static unsafe DbReadResult ReadSingleDatabaseWithState(string dbPath, DbReadResult? previous)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            return EmptyDbResult;

        nint db = 0;
        try
        {
            var openRc = NativeSqlite.OpenV2(dbPath, out db, NativeSqlite.SQLITE_OPEN_READONLY, null);
            if (openRc == NativeSqlite.SQLITE_BUSY || openRc == NativeSqlite.SQLITE_LOCKED)
                return TransientBusyDbResult;
            if (openRc != NativeSqlite.SQLITE_OK || db == 0)
                return EmptyDbResult;

            if (NativeSqlite.Exec(db, "PRAGMA query_only=ON; PRAGMA busy_timeout=500; PRAGMA cache_size=-512;", 0, 0, out var errPtr) != NativeSqlite.SQLITE_OK
                && errPtr != 0)
            {
                NativeSqlite.Free(errPtr);
            }
            else if (errPtr != 0)
            {
                NativeSqlite.Free(errPtr);
            }

            // The previous tail can change in place without changing length. Re-read it with any new rows.
            var useIncrementalTail = false;
            var minGenIdxInclusive = 0;
            if (previous is { TransientBusy: false, ImmutableEvents: not null } && previous.MaxGenIdx != int.MinValue)
            {
                if (!TryQueryLatestGenIndex(db, out var tailGenIdx, out var tailGenBusy))
                {
                    if (tailGenBusy) return TransientBusyDbResult;
                }
                else if (tailGenIdx >= previous.MaxGenIdx)
                {
                    useIncrementalTail = true;
                    minGenIdxInclusive = previous.MaxGenIdx;
                }
            }

            var generations = new List<DecodedGeneration>();
            var neededStepIndices = new HashSet<int>();
            var latestGenIdx = int.MinValue;
            var immutableContext = useIncrementalTail ? previous?.ImmutableContext : null;
            var latestContext = immutableContext;
            var latestModelName = useIncrementalTail && previous?.ImmutableEvents is { Count: > 0 } prevImmForModel
                ? prevImmForModel[^1].ModelName
                : null;

            nint genStmt = 0;
            try
            {
                var genSql = useIncrementalTail
                    ? "SELECT idx, data FROM gen_metadata WHERE idx >= ?1 ORDER BY idx"
                    : "SELECT idx, data FROM gen_metadata ORDER BY idx";
                var prepRc = NativeSqlite.PrepareV2(
                    db,
                    genSql,
                    -1,
                    out genStmt,
                    out _);

                if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
                    return TransientBusyDbResult;

                if (prepRc == NativeSqlite.SQLITE_OK && genStmt != 0)
                {
                    if (useIncrementalTail)
                        _ = NativeSqlite.BindInt(genStmt, 1, minGenIdxInclusive);

                    int genRc;
                    while ((genRc = NativeSqlite.Step(genStmt)) == NativeSqlite.SQLITE_ROW)
                    {
                        var rowIdx = NativeSqlite.ColumnInt(genStmt, 0);
                        var blobPtr = NativeSqlite.ColumnBlob(genStmt, 1);
                        var blobLen = NativeSqlite.ColumnBytes(genStmt, 1);
                        // ORDER BY idx: retain the last valid context before the mutable tail.
                        immutableContext = latestContext;
                        latestGenIdx = rowIdx;
                        if (blobPtr == 0 || blobLen <= 0) continue;

                        var span = new ReadOnlySpan<byte>((void*)blobPtr, blobLen);
                        var decoded = DecodeGeneration(span, rowIdx);
                        if (decoded is null) continue;

                        if (decoded.ContextWindow is { IsValid: true } ctx
                            && ShouldReplaceContext(latestContext, ctx))
                        {
                            latestContext = ctx;
                        }

                        if (!string.IsNullOrWhiteSpace(decoded.ModelName))
                        {
                            generations.Add(decoded);
                            latestModelName = decoded.ModelName;
                            foreach (var si in decoded.StepIndices)
                                neededStepIndices.Add(si);
                        }
                    }

                    // 循环不是以 SQLITE_DONE 收尾（BUSY / LOCKED / 其他读错误）= 只读到一半：
                    // 丢掉这份残缺结果，不进缓存，调用方沿用上一次的完整结果，下个 tick 重读
                    if (genRc != NativeSqlite.SQLITE_DONE)
                        return TransientBusyDbResult;
                }
            }
            finally
            {
                if (genStmt != 0) _ = NativeSqlite.Finalize(genStmt);
            }

            // Even on Turn 1 before the first gen_metadata row is written, check tail step status via PK index.
            if (useIncrementalTail && latestGenIdx == int.MinValue)
                return TransientBusyDbResult;

            if (!useIncrementalTail && generations.Count == 0)
            {
                var turn1Status = QueryLastStepStatus(db, out var turn1Busy);
                if (turn1Busy)
                    return TransientBusyDbResult;
                if (turn1Status is null)
                    return latestContext is null ? EmptyDbResult : new DbReadResult([], null, null, LatestContext: latestContext);

                AgyTaskChecklistProgress? turn1Checklist = null;
                if (TryMapRunningPhase(turn1Status, out _))
                {
                    turn1Checklist = QueryLatestChecklistProgress(db, out _, out var turn1CheckBusy);
                    if (turn1CheckBusy)
                        return TransientBusyDbResult;
                }
                return new DbReadResult([], turn1Status, null, LatestContext: latestContext, LatestChecklist: turn1Checklist);
            }

            var stepTimes = new Dictionary<int, long>(neededStepIndices.Count);
            if (neededStepIndices.Count > 0)
            {
                var stepsLoaded = neededStepIndices.Count <= 256
                    ? TryReadStepTimesByIndex(db, neededStepIndices, stepTimes, out var stepPkBusy)
                    : TryReadStepTimesFullScan(db, neededStepIndices, stepTimes, out stepPkBusy);
                if (stepPkBusy) return TransientBusyDbResult;
                if (!stepsLoaded && neededStepIndices.Count <= 256)
                {
                    if (!TryReadStepTimesFullScan(db, neededStepIndices, stepTimes, out var fallbackBusy) && fallbackBusy)
                        return TransientBusyDbResult;
                }
            }

            var lastStepStatus = QueryLastStepStatus(db, out var tailStepBusy);
            if (tailStepBusy)
                return TransientBusyDbResult;

            AgyTaskChecklistProgress? latestChecklist = null;
            if (TryMapRunningPhase(lastStepStatus, out _))
            {
                latestChecklist = QueryLatestChecklistProgress(db, out _, out var checklistBusy);
                if (checklistBusy)
                    return TransientBusyDbResult;
            }

            var deltaImmutable = new List<UsageEvent>(Math.Max(0, generations.Count - 1));
            var deltaLatest = new List<UsageEvent>(1);
            foreach (var g in generations)
            {
                long minTs = 0;
                foreach (var stepIdx in g.StepIndices)
                {
                    if (stepTimes.TryGetValue(stepIdx, out var ts) && ts > 0)
                    {
                        if (minTs == 0 || ts < minTs)
                            minTs = ts;
                    }
                }

                var dedupeKey = !string.IsNullOrEmpty(g.RequestId)
                    ? g.RequestId
                    : $"{g.ExecutionId}:{g.Index}:{minTs}:{g.ModelName}";

                var totalTokens = Math.Max(0L, g.InputTokens)
                    + Math.Max(0L, g.CacheReadTokens)
                    + Math.Max(0L, g.OutputTokens);

                var ev = new UsageEvent(dedupeKey, g.ModelName, minTs, totalTokens);
                if (g.Index < latestGenIdx)
                    deltaImmutable.Add(ev);
                else
                    deltaLatest.Add(ev);
            }

            IReadOnlyList<UsageEvent> nextImmutable;
            if (useIncrementalTail && previous?.ImmutableEvents is { } prevImmutable)
            {
                if (deltaImmutable.Count == 0)
                {
                    // Common case: same generation still in flight -> O(1), zero prefix copy.
                    nextImmutable = prevImmutable;
                }
                else
                {
                    // New generation finalized -> materialize flat array once so PrefixTailList never nests > 1 level.
                    var merged = new UsageEvent[prevImmutable.Count + deltaImmutable.Count];
                    for (var i = 0; i < prevImmutable.Count; i++) merged[i] = prevImmutable[i];
                    deltaImmutable.CopyTo(merged, prevImmutable.Count);
                    nextImmutable = merged;
                }
            }
            else
            {
                nextImmutable = deltaImmutable.Count == 0 ? Array.Empty<UsageEvent>() : deltaImmutable.ToArray();
            }

            IReadOnlyList<UsageEvent> events = deltaLatest.Count == 0
                ? nextImmutable
                : nextImmutable.Count == 0
                    ? deltaLatest.ToArray()
                    : new PrefixTailList<UsageEvent>(nextImmutable, deltaLatest.ToArray());

            return new DbReadResult(
                events,
                lastStepStatus,
                latestModelName,
                TransientBusy: false,
                LatestContext: latestContext,
                LatestChecklist: latestChecklist,
                MaxGenIdx: latestGenIdx,
                ImmutableContext: immutableContext,
                ImmutableEvents: nextImmutable);
        }
        catch
        {
            // 读到一半抛异常同样视为瞬时失败：不缓存残缺结果，沿用上一次的完整结果
            return TransientBusyDbResult;
        }
        finally
        {
            if (db != 0) _ = NativeSqlite.CloseV2(db);
        }
    }

    private static bool TryQueryLatestGenIndex(nint db, out int? maxIdx, out bool transientError)
    {
        maxIdx = null;
        transientError = false;
        nint stmt = 0;
        try
        {
            var prepRc = NativeSqlite.PrepareV2(
                db,
                "SELECT idx FROM gen_metadata ORDER BY idx DESC LIMIT 1",
                -1,
                out stmt,
                out _);
            if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return false;
            }
            if (prepRc != NativeSqlite.SQLITE_OK || stmt == 0)
                return false;

            var stepRc = NativeSqlite.Step(stmt);
            if (stepRc == NativeSqlite.SQLITE_BUSY || stepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return false;
            }
            if (stepRc == NativeSqlite.SQLITE_ROW)
            {
                maxIdx = NativeSqlite.ColumnInt(stmt, 0);
                return true;
            }

            return stepRc == NativeSqlite.SQLITE_DONE;
        }
        finally
        {
            if (stmt != 0) _ = NativeSqlite.Finalize(stmt);
        }
    }

    private static unsafe bool TryReadStepTimesByIndex(
        nint db,
        HashSet<int> neededStepIndices,
        Dictionary<int, long> stepTimes,
        out bool transientError)
    {
        transientError = false;
        nint stmt = 0;
        try
        {
            var prepRc = NativeSqlite.PrepareV2(
                db,
                "SELECT metadata FROM steps WHERE idx = ?1",
                -1,
                out stmt,
                out _);
            if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return false;
            }
            if (prepRc != NativeSqlite.SQLITE_OK || stmt == 0)
                return false;

            foreach (var stepIdx in neededStepIndices)
            {
                _ = NativeSqlite.Reset(stmt);
                _ = NativeSqlite.BindInt(stmt, 1, stepIdx);
                var stepRc = NativeSqlite.Step(stmt);
                if (stepRc == NativeSqlite.SQLITE_BUSY || stepRc == NativeSqlite.SQLITE_LOCKED)
                {
                    transientError = true;
                    return false;
                }
                if (stepRc == NativeSqlite.SQLITE_ROW)
                {
                    var metaPtr = NativeSqlite.ColumnBlob(stmt, 0);
                    var metaLen = NativeSqlite.ColumnBytes(stmt, 0);
                    if (metaPtr == 0 || metaLen <= 0) continue;

                    var span = new ReadOnlySpan<byte>((void*)metaPtr, metaLen);
                    var createdMs = DecodeStepCreatedMs(span);
                    if (createdMs is { } ts && ts > 0)
                        stepTimes[stepIdx] = ts;
                }
            }

            return true;
        }
        finally
        {
            if (stmt != 0) _ = NativeSqlite.Finalize(stmt);
        }
    }

    private static unsafe bool TryReadStepTimesFullScan(
        nint db,
        HashSet<int> neededStepIndices,
        Dictionary<int, long> stepTimes,
        out bool transientError)
    {
        transientError = false;
        nint stmt = 0;
        try
        {
            var prepRc = NativeSqlite.PrepareV2(
                db,
                "SELECT idx, metadata FROM steps",
                -1,
                out stmt,
                out _);
            if (prepRc == NativeSqlite.SQLITE_BUSY || prepRc == NativeSqlite.SQLITE_LOCKED)
            {
                transientError = true;
                return false;
            }
            if (prepRc != NativeSqlite.SQLITE_OK || stmt == 0)
                return false;

            int stepsRc;
            while ((stepsRc = NativeSqlite.Step(stmt)) == NativeSqlite.SQLITE_ROW)
            {
                var stepIdx = NativeSqlite.ColumnInt(stmt, 0);
                if (!neededStepIndices.Contains(stepIdx)) continue;

                var metaPtr = NativeSqlite.ColumnBlob(stmt, 1);
                var metaLen = NativeSqlite.ColumnBytes(stmt, 1);
                if (metaPtr == 0 || metaLen <= 0) continue;

                var span = new ReadOnlySpan<byte>((void*)metaPtr, metaLen);
                var createdMs = DecodeStepCreatedMs(span);
                if (createdMs is { } ts && ts > 0)
                    stepTimes[stepIdx] = ts;
            }

            if (stepsRc != NativeSqlite.SQLITE_DONE)
            {
                if (stepsRc == NativeSqlite.SQLITE_BUSY || stepsRc == NativeSqlite.SQLITE_LOCKED)
                    transientError = true;
                return false;
            }

            return true;
        }
        finally
        {
            if (stmt != 0) _ = NativeSqlite.Finalize(stmt);
        }
    }

    // ===== Minimal zero-allocation protobuf wire decoder =====

    /// <summary>
    /// Lightweight fast-probe decoder for <c>gen_metadata.data</c>: extracts only model name and/or
    /// context window stats as needed, skipping usage/request/step fields with zero allocations when
    /// walking backward past rows that omit context breakdown.
    /// </summary>
    private static bool TryDecodeFastProbeGeneration(
        ReadOnlySpan<byte> data,
        bool needModel,
        bool needContext,
        out string? modelName,
        out AgyContextWindowSnapshot? contextWindow)
    {
        modelName = null;
        contextWindow = null;
        var modelName21 = string.Empty;
        var modelName19 = string.Empty;
        long inputTokens = 0;
        long cacheReadTokens = 0;
        long outputTokens = 0;
        var offset = 0;

        while (offset < data.Length)
        {
            if (!TryReadVarint(data, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (fieldNumber == 1 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var chatBytes)) return false;
                if (!DecodeFastProbeChatModel(
                        chatBytes,
                        needModel,
                        needContext,
                        ref modelName21,
                        ref modelName19,
                        ref inputTokens,
                        ref cacheReadTokens,
                        ref outputTokens,
                        ref contextWindow))
                {
                    return false;
                }
            }
            else
            {
                if (!SkipField(data, ref offset, wireType)) return false;
            }
        }

        if (needModel)
        {
            var resolved = !string.IsNullOrEmpty(modelName21) ? modelName21 : modelName19;
            if (!string.IsNullOrEmpty(resolved))
                modelName = resolved;
        }

        if (needContext && contextWindow is not null)
            contextWindow = ReconcileContextWithProviderUsage(contextWindow, inputTokens, cacheReadTokens);

        return true;
    }

    private static bool DecodeFastProbeChatModel(
        ReadOnlySpan<byte> data,
        bool needModel,
        bool needContext,
        ref string modelName21,
        ref string modelName19,
        ref long inputTokens,
        ref long cacheReadTokens,
        ref long outputTokens,
        ref AgyContextWindowSnapshot? contextWindow)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            if (!TryReadVarint(data, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (needModel && fieldNumber == 21 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var bytes)) return false;
                if (string.IsNullOrEmpty(modelName21))
                    modelName21 = Encoding.UTF8.GetString(bytes);
            }
            else if (needModel && fieldNumber == 19 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var bytes)) return false;
                if (string.IsNullOrEmpty(modelName19))
                    modelName19 = Encoding.UTF8.GetString(bytes);
            }
            else if (needContext && fieldNumber == 4 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var usageBytes)) return false;
                if (!DecodeUsage(usageBytes, ref inputTokens, ref cacheReadTokens, ref outputTokens))
                    return false;
            }
            else if (needContext && fieldNumber == 9 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var field9Bytes)) return false;
                var decodedCtx = TryDecodeChatModelField9Context(field9Bytes);
                if (decodedCtx is not null)
                    contextWindow = decodedCtx;
            }
            else
            {
                if (!SkipField(data, ref offset, wireType)) return false;
            }
        }

        return true;
    }

    internal static DecodedGeneration? DecodeGeneration(ReadOnlySpan<byte> data, int rowIdx)
    {
        var offset = 0;
        var executionId = string.Empty;
        var modelName21 = string.Empty;
        var modelName19 = string.Empty;
        var requestId = string.Empty;
        long inputTokens = 0;
        long cacheReadTokens = 0;
        long outputTokens = 0;
        AgyContextWindowSnapshot? contextWindow = null;
        List<int>? stepIndices = null;

        while (offset < data.Length)
        {
            if (!TryReadVarint(data, ref offset, out var tag)) return null;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return null;

            if (fieldNumber == 1 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var chatBytes)) return null;
                if (!DecodeChatModel(chatBytes, ref modelName21, ref modelName19, ref inputTokens, ref cacheReadTokens, ref outputTokens, ref requestId, ref contextWindow))
                    return null;
            }
            else if (fieldNumber == 2 && wireType == 0)
            {
                if (!TryReadVarint(data, ref offset, out var idxVal)) return null;
                stepIndices ??= [];
                stepIndices.Add((int)(long)idxVal);
            }
            else if (fieldNumber == 2 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var packed)) return null;
                stepIndices ??= [];
                var pOff = 0;
                while (pOff < packed.Length)
                {
                    if (!TryReadVarint(packed, ref pOff, out var idxVal)) return null;
                    stepIndices.Add((int)(long)idxVal);
                }
            }
            else if (fieldNumber == 4 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var strBytes)) return null;
                if (string.IsNullOrEmpty(executionId))
                    executionId = Encoding.UTF8.GetString(strBytes);
            }
            else
            {
                if (!SkipField(data, ref offset, wireType)) return null;
            }
        }

        if (contextWindow is not null)
            contextWindow = ReconcileContextWithProviderUsage(contextWindow, inputTokens, cacheReadTokens);

        var modelName = !string.IsNullOrEmpty(modelName21) ? modelName21 : modelName19;
        return new DecodedGeneration(
            Index: rowIdx,
            ExecutionId: executionId,
            ModelName: modelName,
            RequestId: requestId,
            InputTokens: inputTokens,
            CacheReadTokens: cacheReadTokens,
            OutputTokens: outputTokens,
            StepIndices: stepIndices is null ? [] : [.. stepIndices],
            ContextWindow: contextWindow);
    }

    private static bool DecodeChatModel(
        ReadOnlySpan<byte> data,
        ref string modelName21,
        ref string modelName19,
        ref long inputTokens,
        ref long cacheReadTokens,
        ref long outputTokens,
        ref string requestId,
        ref AgyContextWindowSnapshot? contextWindow)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            if (!TryReadVarint(data, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (fieldNumber == 21 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var bytes)) return false;
                if (string.IsNullOrEmpty(modelName21))
                    modelName21 = Encoding.UTF8.GetString(bytes);
            }
            else if (fieldNumber == 19 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var bytes)) return false;
                if (string.IsNullOrEmpty(modelName19))
                    modelName19 = Encoding.UTF8.GetString(bytes);
            }
            else if (fieldNumber == 4 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var usageBytes)) return false;
                if (!DecodeUsage(usageBytes, ref inputTokens, ref cacheReadTokens, ref outputTokens))
                    return false;
            }
            else if (fieldNumber == 9 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var field9Bytes)) return false;
                // Isolate field 9 wire drift so context decode errors never break model/usage extraction.
                var decodedCtx = TryDecodeChatModelField9Context(field9Bytes);
                if (decodedCtx is not null)
                    contextWindow = decodedCtx;
            }
            else if (fieldNumber == 20 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var entryBytes)) return false;
                if (string.IsNullOrEmpty(requestId) && TryDecodeRequestIdMapEntry(entryBytes, out var foundReqId))
                    requestId = foundReqId;
            }
            else
            {
                if (!SkipField(data, ref offset, wireType)) return false;
            }
        }

        return true;
    }

    private static bool DecodeUsage(
        ReadOnlySpan<byte> data,
        ref long inputTokens,
        ref long cacheReadTokens,
        ref long outputTokens)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            if (!TryReadVarint(data, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (wireType == 0 && (fieldNumber is 2 or 3 or 5))
            {
                if (!TryReadVarint(data, ref offset, out var raw)) return false;
                if (raw <= (ulong)long.MaxValue)
                {
                    var val = (long)raw;
                    if (fieldNumber == 2 && inputTokens == 0) inputTokens = val;
                    else if (fieldNumber == 3 && outputTokens == 0) outputTokens = val;
                    else if (fieldNumber == 5 && cacheReadTokens == 0) cacheReadTokens = val;
                }
            }
            else
            {
                if (!SkipField(data, ref offset, wireType)) return false;
            }
        }

        return true;
    }

    private static bool TryDecodeRequestIdMapEntry(ReadOnlySpan<byte> data, out string requestId)
    {
        requestId = string.Empty;
        var offset = 0;
        var key = string.Empty;
        var val = string.Empty;

        while (offset < data.Length)
        {
            if (!TryReadVarint(data, ref offset, out var tag)) return false;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return false;

            if (fieldNumber == 1 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var bytes)) return false;
                if (string.IsNullOrEmpty(key)) key = Encoding.UTF8.GetString(bytes);
            }
            else if (fieldNumber == 2 && wireType == 2)
            {
                if (!TryReadBytes(data, ref offset, out var bytes)) return false;
                if (string.IsNullOrEmpty(val)) val = Encoding.UTF8.GetString(bytes);
            }
            else
            {
                if (!SkipField(data, ref offset, wireType)) return false;
            }
        }

        if (key == "request_id" && !string.IsNullOrEmpty(val))
        {
            requestId = val;
            return true;
        }

        return false;
    }

    internal static long? DecodeStepCreatedMs(ReadOnlySpan<byte> metadata)
    {
        var offset = 0;
        while (offset < metadata.Length)
        {
            if (!TryReadVarint(metadata, ref offset, out var tag)) return null;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return null;

            if (fieldNumber == 1 && wireType == 2)
            {
                if (!TryReadBytes(metadata, ref offset, out var tsBytes)) return null;
                return DecodeTimestampMs(tsBytes);
            }

            if (!SkipField(metadata, ref offset, wireType)) return null;
        }

        return null;
    }

    private static long? DecodeTimestampMs(ReadOnlySpan<byte> tsBytes)
    {
        var offset = 0;
        long seconds = 0;
        long nanos = 0;
        var hasSeconds = false;

        while (offset < tsBytes.Length)
        {
            if (!TryReadVarint(tsBytes, ref offset, out var tag)) return null;
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber <= 0) return null;

            if (fieldNumber == 1 && wireType == 0)
            {
                if (!TryReadVarint(tsBytes, ref offset, out var raw)) return null;
                if (!hasSeconds)
                {
                    seconds = (long)raw;
                    hasSeconds = true;
                }
            }
            else if (fieldNumber == 2 && wireType == 0)
            {
                if (!TryReadVarint(tsBytes, ref offset, out var raw)) return null;
                if (nanos == 0) nanos = (long)raw;
            }
            else
            {
                if (!SkipField(tsBytes, ref offset, wireType)) return null;
            }
        }

        if (!hasSeconds && nanos == 0) return null;
        return (seconds * 1000L) + (nanos / 1_000_000L);
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int offset, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 70 && offset < data.Length; shift += 7)
        {
            var b = data[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    private static bool TryReadBytes(ReadOnlySpan<byte> data, ref int offset, out ReadOnlySpan<byte> slice)
    {
        slice = default;
        if (!TryReadVarint(data, ref offset, out var lenU64)) return false;
        if (lenU64 > (ulong)(data.Length - offset)) return false;
        var len = (int)lenU64;
        slice = data.Slice(offset, len);
        offset += len;
        return true;
    }

    private static bool SkipField(ReadOnlySpan<byte> data, ref int offset, int wireType)
    {
        switch (wireType)
        {
            case 0:
                return TryReadVarint(data, ref offset, out _);
            case 1:
                if (offset + 8 > data.Length) return false;
                offset += 8;
                return true;
            case 2:
                return TryReadBytes(data, ref offset, out _);
            case 5:
                if (offset + 4 > data.Length) return false;
                offset += 4;
                return true;
            default:
                return false;
        }
    }

    // ===== Built-in Windows winsqlite3.dll strictly read-only P/Invoke =====

    private static partial class NativeSqlite
    {
        internal const int SQLITE_OK = 0;
        internal const int SQLITE_BUSY = 5;
        internal const int SQLITE_LOCKED = 6;
        internal const int SQLITE_ROW = 100;
        internal const int SQLITE_DONE = 101;
        internal const int SQLITE_NULL = 5;
        internal const int SQLITE_OPEN_READONLY = 0x00000001;

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int OpenV2(string filename, out nint db, int flags, string? zVfs);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2")]
        internal static partial int CloseV2(nint db);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int Exec(nint db, string sql, nint callback, nint arg, out nint errMsg);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_free")]
        internal static partial void Free(nint ptr);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int PrepareV2(nint db, string sql, int nByte, out nint stmt, out nint tail);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_int")]
        internal static partial int BindInt(nint stmt, int index, int value);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_reset")]
        internal static partial int Reset(nint stmt);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_clear_bindings")]
        internal static partial int ClearBindings(nint stmt);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_step")]
        internal static partial int Step(nint stmt);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize")]
        internal static partial int Finalize(nint stmt);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_column_int")]
        internal static partial int ColumnInt(nint stmt, int iCol);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_column_type")]
        internal static partial int ColumnType(nint stmt, int iCol);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_column_blob")]
        internal static partial nint ColumnBlob(nint stmt, int iCol);

        [LibraryImport("winsqlite3.dll", EntryPoint = "sqlite3_column_bytes")]
        internal static partial int ColumnBytes(nint stmt, int iCol);
    }

    private static unsafe partial class NativeToolhelp
    {
        internal const uint TH32CS_SNAPPROCESS = 0x00000002;
        internal const int MAX_PATH = 260;
        internal static readonly nint INVALID_HANDLE_VALUE = -1;

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public nuint th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            public fixed char szExeFile[MAX_PATH];
        }

        [LibraryImport("kernel32.dll")]
        internal static partial nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [LibraryImport("kernel32.dll")]
        internal static partial int Process32FirstW(nint hSnapshot, PROCESSENTRY32W* lppe);

        [LibraryImport("kernel32.dll")]
        internal static partial int Process32NextW(nint hSnapshot, PROCESSENTRY32W* lppe);

        [LibraryImport("kernel32.dll")]
        internal static partial int CloseHandle(nint hObject);
    }
}
