using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shima.Core;

/// <summary>
/// Read-only parser for agy-powertools <c>quota-samples.json</c> and <c>account-timeline.json</c>.
/// Privacy invariant: account prefixes are stripped and immediately hashed into a 64-bit truncated SHA-256
/// local grouping key used strictly in-memory and in local config. No email string, prompt, or local path
/// is ever stored in snapshots, activities, or diagnostic logs.
/// </summary>
public static class AgyQuotaParser
{
    private const long MaxSafeUnixMs = 250_000_000_000_000L;

    /// <summary>本地配额/时间线 JSON 读取上限（4 MB），防止异常超大文件导致内存飙升。</summary>
    internal const int MaxJsonFileBytes = 4 * 1024 * 1024;
    private sealed record RawSampleEntry(
        string AccountHash,
        string BucketId,
        long ResetTimeMs,
        long LastAtMs,
        double RawFraction,
        long CheckpointAtMs,
        long ObservedTokens,
        int ObservedRequests,
        bool IsActive,
        int SourcePriority = 0);

    private sealed record BuiltAccountData(
        string AccountHash,
        AgyPoolGroup[] Pools,
        AgyPoolWindow? LowestWindow,
        string? LowestPoolShortName,
        AgyQuotaTone OverallTone,
        long? LastSampleAtMs,
        long MaxLastAtMs,
        long MaxResetTimeMs,
        long MinLastAtMs);

    private sealed record TimelineSummary(
        string LatestAccountHash,
        long LatestSinceMs,
        Dictionary<string, long> FirstSinceMsByAccount);

    public static AgyQuotaSnapshot CreateEmptySnapshot(long nowMs) => new(
        Pools: [],
        LowestWindow: null,
        LowestPoolShortName: null,
        OverallTone: AgyQuotaTone.Unknown,
        ActiveModelName: null,
        ActiveModelShortName: null,
        TopModels: [],
        LastQuotaSyncMs: null,
        BuiltAtMs: nowMs,
        HasQuotaData: false,
        Running: [],
        Accounts: [],
        RunningTasks: [],
        FiveHourEstimatedDepletion: null);

    public static AgyQuotaSnapshot ParseFromFiles(string quotaSamplesPath, string? timelinePath, long nowMs)
    {
        var quotaJson = TryReadSharedUtf8(quotaSamplesPath);
        if (string.IsNullOrWhiteSpace(quotaJson))
            return CreateEmptySnapshot(nowMs);

        var timelineJson = string.IsNullOrWhiteSpace(timelinePath)
            ? null
            : TryReadSharedUtf8(timelinePath);

        return ParseQuotaSamples(quotaJson, timelineJson, nowMs);
    }

    /// <summary>
    /// Reads and merges multiple local quota directories (e.g. <c>shima-quota-sync</c> + <c>agy-powertools</c>)
    /// in priority order (index 0 = highest priority). Accounts present in multiple sources are deduplicated
    /// via canonical account key hashing and merged per-bucket with the freshest sample winning (priority
    /// breaks exact timestamp ties), while historical accounts present only in secondary sources are preserved.
    /// </summary>
    public static AgyQuotaSnapshot ParseFromMultipleFiles(
        IReadOnlyList<(string QuotaSamplesPath, string? TimelinePath)> sources,
        long nowMs) => ParseFromMultipleFiles(sources, nowMs, out _);

    internal static AgyQuotaSnapshot ParseFromMultipleFiles(
        IReadOnlyList<(string QuotaSamplesPath, string? TimelinePath)> sources,
        long nowMs,
        out bool incomplete)
    {
        incomplete = false;
        if (sources is null || sources.Count == 0)
            return CreateEmptySnapshot(nowMs);

        var payloads = new List<(string QuotaJson, string? TimelineJson, int Priority)>(sources.Count);
        for (var i = 0; i < sources.Count; i++)
        {
            var (samplesPath, timelinePath) = sources[i];
            if (string.IsNullOrWhiteSpace(samplesPath) || !File.Exists(samplesPath))
                continue;

            var quotaJson = TryReadSharedUtf8(samplesPath);
            if (string.IsNullOrWhiteSpace(quotaJson))
            {
                incomplete = true;
                continue;
            }

            var timelineJson = string.IsNullOrWhiteSpace(timelinePath)
                ? null
                : TryReadSharedUtf8(timelinePath);
            payloads.Add((quotaJson, timelineJson, i));
        }

        if (payloads.Count == 0)
            return CreateEmptySnapshot(nowMs);

        var snapshot = ParseMergedQuotaSamples(payloads, nowMs, out var parseFailed);
        incomplete |= parseFailed;
        return snapshot;
    }

    public static AgyQuotaSnapshot ParseQuotaSamples(string quotaJson, string? timelineJson, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(quotaJson))
            return CreateEmptySnapshot(nowMs);

        var timeline = ParseTimeline(timelineJson);
        var entries = ParseRawEntries(quotaJson, 0, out _);
        if (entries.Count == 0)
            return CreateEmptySnapshot(nowMs);

        return BuildSnapshotFromParsed(entries, timeline, nowMs);
    }

    internal static AgyQuotaSnapshot ParseMergedQuotaSamples(
        IReadOnlyList<(string QuotaJson, string? TimelineJson, int Priority)> sources,
        long nowMs) => ParseMergedQuotaSamples(sources, nowMs, out _);

    private static AgyQuotaSnapshot ParseMergedQuotaSamples(
        IReadOnlyList<(string QuotaJson, string? TimelineJson, int Priority)> sources,
        long nowMs,
        out bool incomplete)
    {
        incomplete = false;
        if (sources is null || sources.Count == 0)
            return CreateEmptySnapshot(nowMs);

        var allEntries = new List<RawSampleEntry>();
        var mergedFirstSince = new Dictionary<string, long>(StringComparer.Ordinal);
        var bestLatestHash = string.Empty;
        var bestLatestSinceMs = long.MinValue;
        var bestLatestPriority = int.MaxValue;

        for (var i = 0; i < sources.Count; i++)
        {
            var (quotaJson, timelineJson, priority) = sources[i];
            var parsed = ParseRawEntries(quotaJson, priority, out var validArray);
            incomplete |= !validArray;
            if (parsed.Count == 0)
                continue;

            allEntries.AddRange(parsed);

            var tl = ParseTimeline(timelineJson);
            foreach (var (acctHash, sinceMs) in tl.FirstSinceMsByAccount)
            {
                if (!mergedFirstSince.TryGetValue(acctHash, out var existingMin) || sinceMs < existingMin)
                    mergedFirstSince[acctHash] = sinceMs;
            }

            if (!string.IsNullOrEmpty(tl.LatestAccountHash)
                && (tl.LatestSinceMs > bestLatestSinceMs
                    || (tl.LatestSinceMs == bestLatestSinceMs && priority < bestLatestPriority)))
            {
                bestLatestSinceMs = tl.LatestSinceMs;
                bestLatestPriority = priority;
                bestLatestHash = tl.LatestAccountHash;
            }
        }

        if (allEntries.Count == 0)
            return CreateEmptySnapshot(nowMs);

        var mergedTimeline = new TimelineSummary(bestLatestHash, bestLatestSinceMs, mergedFirstSince);
        return BuildSnapshotFromParsed(allEntries, mergedTimeline, nowMs);
    }

    private static AgyQuotaSnapshot BuildSnapshotFromParsed(
        List<RawSampleEntry> entries,
        TimelineSummary timeline,
        long nowMs)
    {

        var byAccount = new Dictionary<string, List<RawSampleEntry>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!byAccount.TryGetValue(entry.AccountHash, out var list))
            {
                list = [];
                byAccount[entry.AccountHash] = list;
            }
            list.Add(entry);
        }

        var builtAccounts = new Dictionary<string, BuiltAccountData>(StringComparer.Ordinal);
        foreach (var (accountHash, accountEntries) in byAccount)
        {
            var built = BuildAccountData(accountHash, accountEntries, nowMs);
            if (built.Pools.Length > 0)
                builtAccounts[accountHash] = built;
        }

        // agy-powertools writes unscoped bucket IDs (no "<email>::" prefix -> accountHash == "")
        // during brief signed-out transitions while switching accounts. Ignore those orphan entries
        // whenever at least one real scoped account is present, while keeping legacy unscoped files working.
        if (builtAccounts.Count > 1 && builtAccounts.ContainsKey(string.Empty))
        {
            builtAccounts.Remove(string.Empty);
        }

        if (builtAccounts.Count == 0)
            return CreateEmptySnapshot(nowMs);

        // Active account = latest entry in account-timeline.json (if present in samples),
        // else account with greatest lastAt (tie-break resetTimeMs).
        string activeAccountHash;
        if (!string.IsNullOrEmpty(timeline.LatestAccountHash)
            && builtAccounts.ContainsKey(timeline.LatestAccountHash))
        {
            activeAccountHash = timeline.LatestAccountHash;
        }
        else
        {
            BuiltAccountData? best = null;
            foreach (var acct in builtAccounts.Values)
            {
                if (best is null
                    || acct.MaxLastAtMs > best.MaxLastAtMs
                    || (acct.MaxLastAtMs == best.MaxLastAtMs && acct.MaxResetTimeMs > best.MaxResetTimeMs)
                    || (acct.MaxLastAtMs == best.MaxLastAtMs
                        && acct.MaxResetTimeMs == best.MaxResetTimeMs
                        && string.CompareOrdinal(acct.AccountHash, best.AccountHash) < 0))
                {
                    best = acct;
                }
            }
            activeAccountHash = best!.AccountHash;
        }

        // Order accounts stably by earliest timeline sinceMs ascending (1-based Index, "Account N").
        var orderedAccounts = builtAccounts.Values
            .OrderBy(a => timeline.FirstSinceMsByAccount.TryGetValue(a.AccountHash, out var since) ? since : long.MaxValue)
            .ThenBy(a => a.MinLastAtMs)
            .ThenBy(a => a.AccountHash, StringComparer.Ordinal)
            .ToArray();

        var accountSnapshots = new AgyAccountQuota[orderedAccounts.Length];
        for (var i = 0; i < orderedAccounts.Length; i++)
        {
            var acct = orderedAccounts[i];
            var index = i + 1;
            accountSnapshots[i] = new AgyAccountQuota(
                Index: index,
                Label: $"Account {index}",
                IsActive: string.Equals(acct.AccountHash, activeAccountHash, StringComparison.Ordinal),
                Pools: acct.Pools,
                LastSampleAtMs: acct.LastSampleAtMs,
                AccountKey: acct.AccountHash);
        }

        var activeData = builtAccounts[activeAccountHash];

        return new AgyQuotaSnapshot(
            Pools: activeData.Pools,
            LowestWindow: activeData.LowestWindow,
            LowestPoolShortName: activeData.LowestPoolShortName,
            OverallTone: activeData.OverallTone,
            ActiveModelName: null,
            ActiveModelShortName: null,
            TopModels: [],
            LastQuotaSyncMs: activeData.LastSampleAtMs,
            BuiltAtMs: nowMs,
            HasQuotaData: activeData.Pools.Length > 0,
            Running: [],
            Accounts: accountSnapshots,
            RunningTasks: [],
            FiveHourEstimatedDepletion: null);
    }

    public static AgyQuotaSnapshot MergeUsage(AgyQuotaSnapshot quotaSnapshot, AgyUsageSummary? usage, long nowMs)
    {
        if (usage is null)
            return quotaSnapshot with { BuiltAtMs = nowMs };

        return quotaSnapshot with
        {
            ActiveModelName = usage.ActiveModelName,
            ActiveModelShortName = usage.ActiveModelShortName,
            TopModels = usage.TopModels,
            Running = usage.RunningConversations,
            RunningTasks = usage.RunningTasks,
            BuiltAtMs = nowMs,
        };
    }

    private static BuiltAccountData BuildAccountData(
        string accountHash,
        List<RawSampleEntry> accountEntries,
        long nowMs)
    {
        // Deduplicate multiple reset cycles for the same account & bucketId:
        // pick the entry with the GREATEST lastAt (tie-break resetTimeMs, checkpointAtMs, active).
        var latestByBucket = new Dictionary<string, RawSampleEntry>(StringComparer.OrdinalIgnoreCase);
        long? lastSampleAtMs = null;
        long maxLastAtMs = long.MinValue;
        long maxResetTimeMs = long.MinValue;
        long minLastAtMs = long.MaxValue;

        foreach (var entry in accountEntries)
        {
            var effectiveLastAt = entry.LastAtMs > 0 ? entry.LastAtMs : entry.CheckpointAtMs;
            var entrySync = Math.Max(entry.LastAtMs, entry.CheckpointAtMs);
            if (entrySync > 0 && (lastSampleAtMs is null || entrySync > lastSampleAtMs.Value))
                lastSampleAtMs = entrySync;

            if (effectiveLastAt > maxLastAtMs) maxLastAtMs = effectiveLastAt;
            if (effectiveLastAt < minLastAtMs) minLastAtMs = effectiveLastAt;
            if (entry.ResetTimeMs > maxResetTimeMs) maxResetTimeMs = entry.ResetTimeMs;

            if (!latestByBucket.TryGetValue(entry.BucketId, out var existing)
                || IsNewerSample(entry, existing))
            {
                latestByBucket[entry.BucketId] = entry;
            }
        }

        var poolBuilders = new Dictionary<string, (int Order, string DisplayName, string ShortName, AgyPoolWindow? W5h, AgyPoolWindow? WWeekly)>(
            StringComparer.Ordinal);

        foreach (var entry in latestByBucket.Values)
        {
            var (poolKey, displayName, shortName, sortOrder, windowKind) = ClassifyBucket(entry.BucketId);
            var sampleAtMs = entry.LastAtMs > 0
                ? Math.Max(entry.LastAtMs, entry.CheckpointAtMs)
                : entry.CheckpointAtMs;

            var rawFraction = Math.Clamp(entry.RawFraction, 0.0, 1.0);
            var resetTimeMs = entry.ResetTimeMs > 0 ? entry.ResetTimeMs : (long?)null;

            // Offline/past-reset projection (matches agy-powertools refreshLocalQuotas):
            // if nowMs >= resetTimeMs and the sample predates the reset, project 100% · Ready.
            // Untouched 100% pools with null/<=0 resetTimeMs stay at 1.0 with IsReset=false, Tone=Ok.
            var isReset = resetTimeMs is { } rt
                && rt > 0
                && nowMs >= rt
                && sampleAtMs < rt;

            var effectiveFraction = isReset || (resetTimeMs is null && rawFraction >= 0.999)
                ? 1.0
                : rawFraction;
            var tone = AgyQuotaFormat.ClassifyTone(effectiveFraction);

            var window = new AgyPoolWindow(
                BucketId: entry.BucketId,
                WindowKind: windowKind,
                RawFraction: rawFraction,
                EffectiveFraction: effectiveFraction,
                ResetTimeMs: resetTimeMs,
                LastSampleAtMs: sampleAtMs,
                IsReset: isReset,
                Tone: tone,
                ObservedTokens: Math.Max(0L, entry.ObservedTokens),
                ObservedRequests: Math.Max(0, entry.ObservedRequests));

            if (!poolBuilders.TryGetValue(poolKey, out var builder))
                builder = (sortOrder, displayName, shortName, null, null);

            if (windowKind == "weekly")
            {
                if (builder.WWeekly is null || window.LastSampleAtMs >= builder.WWeekly.LastSampleAtMs)
                    builder = builder with { WWeekly = window };
            }
            else
            {
                if (builder.W5h is null || window.LastSampleAtMs >= builder.W5h.LastSampleAtMs)
                    builder = builder with { W5h = window };
            }

            poolBuilders[poolKey] = builder;
        }

        var pools = poolBuilders
            .OrderBy(kv => kv.Value.Order)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new AgyPoolGroup(
                Key: kv.Key,
                DisplayName: kv.Value.DisplayName,
                ShortName: kv.Value.ShortName,
                Window5h: kv.Value.W5h,
                WindowWeekly: kv.Value.WWeekly))
            .ToArray();

        AgyPoolWindow? lowestWindow = null;
        string? lowestPoolShortName = null;
        var hasCritical = false;
        var hasWarning = false;

        foreach (var pool in pools)
        {
            ConsiderWindow(pool, pool.Window5h, ref lowestWindow, ref lowestPoolShortName, ref hasCritical, ref hasWarning);
            ConsiderWindow(pool, pool.WindowWeekly, ref lowestWindow, ref lowestPoolShortName, ref hasCritical, ref hasWarning);
        }

        var overallTone = hasCritical
            ? AgyQuotaTone.Critical
            : hasWarning
                ? AgyQuotaTone.Warning
                : lowestWindow is not null
                    ? AgyQuotaTone.Ok
                    : AgyQuotaTone.Unknown;

        return new BuiltAccountData(
            AccountHash: accountHash,
            Pools: pools,
            LowestWindow: lowestWindow,
            LowestPoolShortName: lowestPoolShortName,
            OverallTone: overallTone,
            LastSampleAtMs: lastSampleAtMs,
            MaxLastAtMs: maxLastAtMs,
            MaxResetTimeMs: maxResetTimeMs,
            MinLastAtMs: minLastAtMs);
    }

    private static bool IsNewerSample(RawSampleEntry candidate, RawSampleEntry existing)
    {
        var candLast = candidate.LastAtMs > 0 ? candidate.LastAtMs : candidate.CheckpointAtMs;
        var existLast = existing.LastAtMs > 0 ? existing.LastAtMs : existing.CheckpointAtMs;
        if (candLast != existLast)
            return candLast > existLast;

        if (candidate.ResetTimeMs != existing.ResetTimeMs)
            return candidate.ResetTimeMs > existing.ResetTimeMs;

        if (candidate.CheckpointAtMs != existing.CheckpointAtMs)
            return candidate.CheckpointAtMs > existing.CheckpointAtMs;

        if (candidate.IsActive != existing.IsActive)
            return candidate.IsActive && !existing.IsActive;

        return candidate.SourcePriority < existing.SourcePriority;
    }

    private static void ConsiderWindow(
        AgyPoolGroup pool,
        AgyPoolWindow? window,
        ref AgyPoolWindow? lowestWindow,
        ref string? lowestPoolShortName,
        ref bool hasCritical,
        ref bool hasWarning)
    {
        if (window is null) return;

        if (window.Tone == AgyQuotaTone.Critical) hasCritical = true;
        else if (window.Tone == AgyQuotaTone.Warning) hasWarning = true;

        if (lowestWindow is null
            || window.EffectiveFraction < lowestWindow.EffectiveFraction
            || (window.EffectiveFraction == lowestWindow.EffectiveFraction
                && window.WindowKind == "5h"
                && lowestWindow.WindowKind != "5h"))
        {
            lowestWindow = window;
            lowestPoolShortName = pool.ShortName;
        }
    }

    private static List<RawSampleEntry> ParseRawEntries(string quotaJson, int sourcePriority, out bool validArray)
    {
        validArray = false;
        var list = new List<RawSampleEntry>();
        var byteLen = Encoding.UTF8.GetByteCount(quotaJson);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(quotaJson);
        }
        catch (Exception ex)
        {
            Diag.Log($"[agy-quota] quota-samples.json parse failed: {ex.GetType().Name} (bytes={byteLen}, msg={SanitizeDiagMessage(ex.Message)})");
            return list;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                Diag.Log($"[agy-quota] quota-samples.json unexpected root {doc.RootElement.ValueKind} (bytes={byteLen})");
                return list;
            }

            // A complete empty array intentionally clears the quota view.
            validArray = true;
            var entryIndex = 0;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                try
                {
                    if (TryParseRawSampleEntry(item, sourcePriority, out var entry))
                        list.Add(entry);
                }
                catch (Exception ex)
                {
                    Diag.Log($"[agy-quota] skipped malformed sample entry #{entryIndex}: {ex.GetType().Name}");
                }
                entryIndex++;
            }
        }

        return list;
    }

    private static bool TryParseRawSampleEntry(JsonElement item, int sourcePriority, out RawSampleEntry entry)
    {
        entry = default!;
        if (item.ValueKind != JsonValueKind.Object) return false;

        var isActive = !(item.TryGetProperty("active", out var activeProp)
            && activeProp.ValueKind == JsonValueKind.False);

        if (!item.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String)
            return false;

        var rawId = idProp.GetString();
        if (string.IsNullOrWhiteSpace(rawId)) return false;

        // Strip "<account>::" immediately and replace with a 64-bit truncated SHA-256 grouping key.
        string accountHash;
        string bucketId;
        var sep = rawId.IndexOf("::", StringComparison.Ordinal);
        if (sep >= 0)
        {
            accountHash = HashOpaqueAccountKey(rawId[..sep]);
            bucketId = rawId[(sep + 2)..].Trim();
        }
        else
        {
            accountHash = string.Empty;
            bucketId = rawId.Trim();
        }

        // Defensive guard: never allow an email-like token or filesystem path inside bucketId.
        if (string.IsNullOrEmpty(bucketId)
            || bucketId.Contains('@')
            || bucketId.Contains('/')
            || bucketId.Contains('\\'))
        {
            return false;
        }

        var hasValidResetTime = false;
        long resetTimeMs = 0;
        if (item.TryGetProperty("resetTimeMs", out var rtProp))
        {
            if (rtProp.ValueKind == JsonValueKind.Null)
            {
                hasValidResetTime = false;
                resetTimeMs = 0;
            }
            else if (TryReadInt64(item, "resetTimeMs", out var parsedRt))
            {
                if (parsedRt > MaxSafeUnixMs)
                    return false;

                if (parsedRt > 0)
                {
                    hasValidResetTime = true;
                    resetTimeMs = parsedRt;
                }
            }
            else
            {
                return false;
            }
        }

        TryReadInt64(item, "lastAt", out var lastAtMs);
        if (lastAtMs < 0 || lastAtMs > MaxSafeUnixMs)
            lastAtMs = 0;

        double? bestFraction = null;
        long bestCpAtMs = 0;
        long bestTokens = 0;
        int bestRequests = 0;

        if (item.TryGetProperty("checkpoints", out var cpsProp) && cpsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var cp in cpsProp.EnumerateArray())
            {
                try
                {
                    if (cp.ValueKind != JsonValueKind.Object) continue;
                    if (!TryReadDouble(cp, "fraction", out var frac) || frac < 0.0 || frac > 1.0) continue;

                    TryReadInt64(cp, "atMs", out var atMs);
                    if (atMs < 0 || atMs > MaxSafeUnixMs) atMs = 0;
                    if (bestFraction is null || atMs >= bestCpAtMs)
                    {
                        bestFraction = frac;
                        bestCpAtMs = atMs;
                        TryReadInt64(cp, "observedTokens", out bestTokens);
                        TryReadInt32(cp, "observedRequests", out bestRequests);
                    }
                }
                catch
                {
                    // Isolate malformed checkpoint entries so sibling checkpoints still parse.
                }
            }
        }

        // agy-powertools 2.19.8+ records sub-0.5% drops in `pendingCheckpoint` before promoting to `checkpoints`.
        if (item.TryGetProperty("pendingCheckpoint", out var pendingProp)
            && pendingProp.ValueKind == JsonValueKind.Object)
        {
            try
            {
                if (TryReadDouble(pendingProp, "fraction", out var pFrac)
                    && pFrac >= 0.0 && pFrac <= 1.0)
                {
                    TryReadInt64(pendingProp, "atMs", out var pAtMs);
                    if (pAtMs < 0 || pAtMs > MaxSafeUnixMs) pAtMs = 0;
                    if (bestFraction is null || pAtMs >= bestCpAtMs)
                    {
                        bestFraction = pFrac;
                        bestCpAtMs = pAtMs;
                        TryReadInt64(pendingProp, "observedTokens", out bestTokens);
                        TryReadInt32(pendingProp, "observedRequests", out bestRequests);
                    }
                }
            }
            catch
            {
                // Isolate malformed pendingCheckpoint so sibling checkpoints still parse.
            }
        }

        // Prefer top-level live fraction when present and at least as fresh as the latest checkpoint
        // (also serves as fallback when checkpoints is empty/missing), so sub-0.5% drops surface immediately.
        if ((TryReadDouble(item, "fraction", out var topFrac)
             || TryReadDouble(item, "remainingFraction", out topFrac))
            && topFrac >= 0.0 && topFrac <= 1.0
            && (bestFraction is null || lastAtMs >= bestCpAtMs))
        {
            bestFraction = topFrac;
            bestCpAtMs = Math.Max(bestCpAtMs, lastAtMs);
            if (bestTokens == 0) TryReadInt64(item, "observedTokens", out bestTokens);
            if (bestRequests == 0) TryReadInt32(item, "observedRequests", out bestRequests);
        }

        if (bestFraction is null) return false;

        // Untouched 100% pools may omit resetTimeMs (null / <= 0); depleted pools still require a valid reset timestamp.
        if (!hasValidResetTime)
        {
            if (bestFraction.Value < 0.999) return false;
            resetTimeMs = 0;
        }

        entry = new RawSampleEntry(
            AccountHash: accountHash,
            BucketId: bucketId,
            ResetTimeMs: resetTimeMs,
            LastAtMs: lastAtMs,
            RawFraction: bestFraction.Value,
            CheckpointAtMs: bestCpAtMs,
            ObservedTokens: bestTokens,
            ObservedRequests: bestRequests,
            IsActive: isActive,
            SourcePriority: sourcePriority);
        return true;
    }

    private static TimelineSummary ParseTimeline(string? timelineJson)
    {
        var firstSinceByAccount = new Dictionary<string, long>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(timelineJson))
            return new TimelineSummary(string.Empty, long.MinValue, firstSinceByAccount);

        var byteLen = Encoding.UTF8.GetByteCount(timelineJson);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(timelineJson);
        }
        catch (Exception ex)
        {
            Diag.Log($"[agy-quota] account-timeline.json parse failed: {ex.GetType().Name} (bytes={byteLen}, msg={SanitizeDiagMessage(ex.Message)})");
            return new TimelineSummary(string.Empty, long.MinValue, firstSinceByAccount);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return new TimelineSummary(string.Empty, long.MinValue, firstSinceByAccount);

            var latestHash = string.Empty;
            var latestSinceMs = long.MinValue;
            var entryIndex = 0;

            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                try
                {
                    if (entry.ValueKind != JsonValueKind.Object) { entryIndex++; continue; }
                    if (!entry.TryGetProperty("email", out var emailProp) || emailProp.ValueKind != JsonValueKind.String)
                    {
                        entryIndex++;
                        continue;
                    }

                    var hash = HashOpaqueAccountKey(emailProp.GetString());
                    if (string.IsNullOrEmpty(hash)) { entryIndex++; continue; }

                    if (!TryReadInt64(entry, "sinceMs", out var sinceMs) || sinceMs < 0)
                    {
                        entryIndex++;
                        continue;
                    }

                    if (!firstSinceByAccount.TryGetValue(hash, out var existingMin) || sinceMs < existingMin)
                        firstSinceByAccount[hash] = sinceMs;

                    if (sinceMs >= latestSinceMs)
                    {
                        latestSinceMs = sinceMs;
                        latestHash = hash;
                    }
                }
                catch (Exception ex)
                {
                    Diag.Log($"[agy-quota] skipped malformed timeline entry #{entryIndex}: {ex.GetType().Name}");
                }
                entryIndex++;
            }

            return new TimelineSummary(latestHash, latestSinceMs, firstSinceByAccount);
        }
    }

    private static (string PoolKey, string DisplayName, string ShortName, int SortOrder, string WindowKind) ClassifyBucket(
        string bucketId)
    {
        var windowKind = bucketId.Contains("weekly", StringComparison.OrdinalIgnoreCase) ? "weekly" : "5h";

        if (bucketId.Contains("argon", StringComparison.OrdinalIgnoreCase))
            return ("argon", "Argon", "Argon", 2, windowKind);

        if (bucketId.Contains("3p", StringComparison.OrdinalIgnoreCase)
            || bucketId.Contains("claude", StringComparison.OrdinalIgnoreCase)
            || bucketId.Contains("gpt", StringComparison.OrdinalIgnoreCase))
        {
            return ("3p", "Claude", "3P", 1, windowKind);
        }

        if (bucketId.Contains("gemini", StringComparison.OrdinalIgnoreCase))
            return ("gemini", "Gemini", "Gemini", 0, windowKind);

        var slug = bucketId;
        if (slug.EndsWith("-weekly", StringComparison.OrdinalIgnoreCase))
            slug = slug[..^7];
        else if (slug.EndsWith("-5h", StringComparison.OrdinalIgnoreCase))
            slug = slug[..^3];

        slug = slug.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(slug)) slug = "other";

        var label = char.ToUpperInvariant(slug[0]) + slug[1..];
        return (slug, label, label, 3, windowKind);
    }

    /// <summary>
    /// Computes a local single-machine grouping key by taking the first 8 bytes (64-bit truncation)
    /// of HMAC-SHA256(per-install salt, trimmed lowercased account identifier); falls back to plain
    /// SHA-256 when no salt has been set (legacy behavior, kept for tests and alias migration).
    /// Collision-free at single-user account scale and non-reversible for display purposes
    /// (without claiming full 256-bit preimage resistance over small input spaces).
    /// </summary>
    internal static string HashOpaqueAccountKey(string? rawAccountIdentifier)
    {
        if (string.IsNullOrWhiteSpace(rawAccountIdentifier)) return string.Empty;

        var normalized = rawAccountIdentifier.Trim().ToLowerInvariant();
        // Normalize raw email identifiers (from agy-powertools) into the same 16-hex lowercase SHA-256
        // prefix that shima-quota-sync writes, so the same account deduplicates across both sources.
        if (normalized.Contains('@', StringComparison.Ordinal))
        {
            var rawEmailBytes = Encoding.UTF8.GetBytes(normalized);
            normalized = Convert.ToHexString(SHA256.HashData(rawEmailBytes), 0, 8).ToLowerInvariant();
        }

        var bytes = Encoding.UTF8.GetBytes(normalized);
        var legacy = Convert.ToHexString(SHA256.HashData(bytes), 0, 8);

        // 有本机盐时改用 HMAC-SHA256(盐, 账号)：配置文件里的键无法再靠对常见邮箱做 SHA-256 字典比对反推。
        // 未设置盐（单元测试 / 工具）时保持旧行为
        if (_accountKeySalt is not { Length: > 0 } salt) return legacy;

        var key = Convert.ToHexString(HMACSHA256.HashData(salt, bytes), 0, 8);

        // 记下"新键 → 旧键"（两者都是不可逆哈希，不含邮箱），供旧版配置里的别名迁移
        if (LegacyKeyMap.Count >= MaxLegacyKeyMapEntries) LegacyKeyMap.Clear();
        LegacyKeyMap[key] = legacy;
        return key;
    }

    private const int MaxLegacyKeyMapEntries = 256;
    private static volatile byte[]? _accountKeySalt;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> LegacyKeyMap =
        new(StringComparer.Ordinal);

    /// <summary>
    /// 设置账号键 HMAC 的本机随机盐（来自 AppConfig.AgyAccountKeySalt）。
    /// 应在 AgyQuotaProvider 开始解析之前调用；传 null 回到旧版无盐 SHA-256。
    /// </summary>
    public static void SetAccountKeySalt(byte[]? salt)
    {
        _accountKeySalt = salt is { Length: > 0 } ? (byte[])salt.Clone() : null;
        LegacyKeyMap.Clear();
    }

    /// <summary>
    /// 查同一账号的旧版（无盐 SHA-256）键，用于兼容/迁移旧配置里的别名。
    /// 只对本进程解析过的账号有效。
    /// </summary>
    public static bool TryGetLegacyAccountKey(string? accountKey, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? legacyKey)
    {
        legacyKey = null;
        if (string.IsNullOrEmpty(accountKey)) return false;
        return LegacyKeyMap.TryGetValue(accountKey, out legacyKey);
    }

    private static string SanitizeDiagMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "unknown";

        var cleaned = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (cleaned.Contains('@')
            || cleaned.Contains(":\\", StringComparison.Ordinal)
            || cleaned.Contains("/Users/", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("\\Users\\", StringComparison.OrdinalIgnoreCase))
        {
            return "(redacted)";
        }

        return cleaned.Length <= 120 ? cleaned : cleaned[..120];
    }

    private static bool TryReadInt64(JsonElement obj, string propName, out long value)
    {
        value = 0;
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind != JsonValueKind.Number)
            return false;

        if (prop.TryGetInt64(out value)) return true;
        if (prop.TryGetDouble(out var dbl) && double.IsFinite(dbl)
            && dbl >= -MaxSafeUnixMs && dbl <= MaxSafeUnixMs)
        {
            value = (long)Math.Round(dbl, MidpointRounding.AwayFromZero);
            return true;
        }
        return false;
    }

    private static bool TryReadInt32(JsonElement obj, string propName, out int value)
    {
        value = 0;
        if (!TryReadInt64(obj, propName, out var v64)) return false;
        value = (int)Math.Clamp(v64, int.MinValue, int.MaxValue);
        return true;
    }

    private static bool TryReadDouble(JsonElement obj, string propName, out double value)
    {
        value = 0;
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind != JsonValueKind.Number)
            return false;

        if (prop.TryGetDouble(out value) && double.IsFinite(value))
            return true;

        value = 0;
        return false;
    }

    private static string? TryReadSharedUtf8(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var info = new FileInfo(path);
            if (info.Exists && IsOversizedJson(path, info.Length))
                return null;
        }
        catch
        {
            // 元数据探测失败时不提前放弃，交由下方流读取重试并再次校对长度
        }

        Exception? lastEx = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.CanSeek && IsOversizedJson(path, stream.Length))
                    return null;

                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (Exception ex)
            {
                lastEx = ex;
                if (attempt < 2) Thread.Sleep(40);
            }
        }

        if (lastEx is not null)
        {
            Diag.Log($"[agy-quota] read failed for {Path.GetFileName(path)}: {lastEx.GetType().Name}");
        }

        return null;
    }

    private static bool IsOversizedJson(string path, long byteLength)
    {
        if (byteLength <= MaxJsonFileBytes)
            return false;

        // 仅记录文件名以遵守不落盘完整本地路径的隐私约束
        Diag.Log($"[agy-quota] skipping oversized json {Path.GetFileName(path)} ({byteLength} bytes > {MaxJsonFileBytes})");
        return true;
    }
}
