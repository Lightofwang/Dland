using System.Globalization;

namespace Shima.Core;

public enum AgyQuotaTone
{
    Unknown,
    Ok,
    Warning,
    Critical,
}

public sealed record AgyPoolWindow(
    string BucketId,
    string WindowKind,
    double RawFraction,
    double EffectiveFraction,
    long? ResetTimeMs,
    long LastSampleAtMs,
    bool IsReset,
    AgyQuotaTone Tone,
    long ObservedTokens,
    int ObservedRequests);

public sealed record AgyPoolGroup(
    string Key,
    string DisplayName,
    string ShortName,
    AgyPoolWindow? Window5h,
    AgyPoolWindow? WindowWeekly,
    TimeSpan? FiveHourEstimatedDepletion = null);

public sealed record AgyModelUsage(
    string ModelName,
    string ShortName,
    string PoolKey,
    int Requests,
    long TotalTokens,
    long LastUsedMs,
    bool IsActive);

public sealed record AgyRunningConversation(
    string ConversationId,
    string ModelName,
    string ShortName,
    string PoolKey,
    string Phase);

public enum AgyContextTone
{
    Unknown,
    Normal,
    Warning,
    Critical,
}

public enum AgyContextCategoryKind
{
    ChatMessages,
    SystemPrompt,
    Tools,
    McpTools,
    Skills,
    Rules,
    Subagents,
    Plugins,
    OtherInstructions,
    Other,
}

public sealed record AgyContextCategorySlice(
    AgyContextCategoryKind Kind,
    bool IsInstructionsAndTools,
    long Tokens);

/// <summary>
/// Privacy-safe per-conversation context window occupancy snapshot decoded strictly read-only
/// from local Antigravity <c>gen_metadata</c> protobuf stats. Never carries chat text or file paths.
/// </summary>
public sealed record AgyContextWindowSnapshot(
    long UsedTokens,
    long MaxContextTokens,
    IReadOnlyList<AgyContextCategorySlice> Categories,
    long SampledAtMs,
    double? TokensPerMinute = null,
    TimeSpan? EstimatedTimeToFull = null,
    long? LastCompactedSavedTokens = null,
    long? LastCompactedAtMs = null)
{
    public IReadOnlyList<AgyContextCategorySlice> Categories { get; init; } = Categories ?? [];

    /// <summary>
    /// True when <see cref="UsedTokens"/> reflects provider-reported prompt tokens
    /// (<c>input_tokens + cache_read_tokens</c>) rather than the pre-request client tokenizer estimate.
    /// </summary>
    internal bool IsProviderReported { get; init; }

    public bool IsValid => MaxContextTokens > 0 && UsedTokens >= 0;

    public double UsageFraction => IsValid ? (double)UsedTokens / MaxContextTokens : 0.0;

    public double ClampedFraction => Math.Clamp(UsageFraction, 0.0, 1.0);

    public long FreeTokens => IsValid ? Math.Max(0L, MaxContextTokens - UsedTokens) : 0L;

    public long OverflowTokens => IsValid ? Math.Max(0L, UsedTokens - MaxContextTokens) : 0L;

    public bool IsOverflow => IsValid && UsedTokens > MaxContextTokens;

    public AgyContextTone Tone => IsValid
        ? AgyQuotaFormat.ClassifyContextTone(UsageFraction)
        : AgyContextTone.Unknown;

    public bool HasBreakdown => Categories.Count > 0;
}

/// <summary>
/// Privacy-safe per-conversation checklist progress snapshot decoded from applied
/// <c>update_steps</c> tool calls. Task titles are discarded during streaming parse and never stored.
/// </summary>
public sealed record AgyTaskChecklistProgress(
    int Done,
    int InProgress,
    int Pending,
    int Skipped,
    int Failed,
    int Total,
    int SourceStepIdx)
{
    public bool HasValidProgress => Total > 0 && Done >= 0 && Done <= Total;

    public double CompletionFraction => HasValidProgress ? (double)Done / Total : 0.0;

    /// <summary>
    /// Strict completion percentage: returns 100 only when all items are done,
    /// avoiding premature rounding up to 100%.
    /// </summary>
    public int StrictPercent =>
        !HasValidProgress ? 0
        : Done >= Total ? 100
        : Done <= 0 ? 0
        : Math.Clamp((int)Math.Round(CompletionFraction * 100.0, MidpointRounding.AwayFromZero), 1, 99);
}

/// <summary>
/// Privacy-safe running task descriptor exposed for UI popovers:
/// never carries file paths, workspace directories, user prompts, emails, or conversation titles.
/// </summary>
public sealed record AgyRunningTaskInfo(
    string TaskKey,
    string Phase,
    TimeSpan Elapsed,
    string? ModelName,
    AgyContextWindowSnapshot? Context = null,
    AgyTaskChecklistProgress? Checklist = null);

public enum AgyMilestoneKind
{
    QuotaDrop10,
    AltFiveHourReady,
    ContextWarning80,
    ContextCritical92,
    ContextOverflow,
    ContextCompacted,
}

/// <summary>
/// Privacy-safe quota/context milestone notification event (account label uses local alias or "Acct N", never email).
/// </summary>
public sealed record AgyMilestoneEvent(
    AgyMilestoneKind Kind,
    string AccountLabel,
    string PoolLabel,
    int Percent,
    string? ActiveModel,
    long SavedTokens = 0);

public sealed record AgyAccountQuota(
    int Index,
    string Label,
    bool IsActive,
    IReadOnlyList<AgyPoolGroup> Pools,
    long? LastSampleAtMs,
    string AccountKey = "",
    string? Alias = null,
    TimeSpan? FiveHourEstimatedDepletion = null)
{
    // A hidden active account can promote a cached standby to the default card.
    public bool IsCachedStandby { get; init; }
}

/// <summary>
/// Privacy-safe account descriptor for Settings UI account management (aliases, quota summary, remove/restore).
/// Never carries email addresses or file paths.
/// </summary>
public sealed record AgySettingsAccountItem(
    string Key,
    int Index,
    string Alias,
    bool IsActive,
    bool IsHidden,
    string QuotaSummary,
    long? LastSampleAtMs);

public sealed record AgyQuotaSnapshot(
    IReadOnlyList<AgyPoolGroup> Pools,
    AgyPoolWindow? LowestWindow,
    string? LowestPoolShortName,
    AgyQuotaTone OverallTone,
    string? ActiveModelName,
    string? ActiveModelShortName,
    IReadOnlyList<AgyModelUsage> TopModels,
    long? LastQuotaSyncMs,
    long BuiltAtMs,
    bool HasQuotaData,
    IReadOnlyList<AgyRunningConversation>? Running = null,
    IReadOnlyList<AgyAccountQuota>? Accounts = null,
    IReadOnlyList<AgyRunningTaskInfo>? RunningTasks = null,
    TimeSpan? FiveHourEstimatedDepletion = null)
{
    public IReadOnlyList<AgyRunningConversation> Running { get; init; } = Running ?? [];

    public IReadOnlyList<AgyAccountQuota> Accounts { get; init; } = Accounts ?? [];

    public IReadOnlyList<AgyRunningTaskInfo> RunningTasks { get; init; } = RunningTasks ?? [];
}

public static class AgyQuotaFormat
{
    private static readonly TimeSpan UtcPlus8Offset = TimeSpan.FromHours(8);

    public static AgyQuotaTone ClassifyTone(double? fraction)
    {
        if (fraction is not { } f || !double.IsFinite(f))
            return AgyQuotaTone.Unknown;

        var clamped = Math.Clamp(f, 0.0, 1.0);
        if (clamped < 0.10) return AgyQuotaTone.Critical;
        if (clamped < 0.25) return AgyQuotaTone.Warning;
        return AgyQuotaTone.Ok;
    }

    public static AgyContextTone ClassifyContextTone(double? fraction)
    {
        if (fraction is not { } f || !double.IsFinite(f) || f < 0.0)
            return AgyContextTone.Unknown;

        if (f >= 0.92) return AgyContextTone.Critical;
        if (f >= 0.80) return AgyContextTone.Warning;
        return AgyContextTone.Normal;
    }

    public static string FormatContextPercent(AgyContextWindowSnapshot? context)
    {
        if (context is null || !context.IsValid) return "--";
        if (context.IsOverflow) return "100%+";
        var rounded = (int)Math.Round(context.ClampedFraction * 100.0, MidpointRounding.AwayFromZero);
        return $"{Math.Clamp(rounded, 0, 100)}%";
    }

    public static string FormatPercent(double fraction)
    {
        if (!double.IsFinite(fraction)) return "--";

        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        var rounded1 = Math.Round(clamped * 100.0, 1, MidpointRounding.AwayFromZero);

        if (rounded1 <= 0.0) return "0%";
        if (rounded1 >= 100.0) return "100%";

        var nearestInt = Math.Round(rounded1, MidpointRounding.AwayFromZero);
        if (Math.Abs(rounded1 - nearestInt) < 0.05)
            return $"{(int)nearestInt}%";

        return rounded1.ToString("0.0", CultureInfo.InvariantCulture) + "%";
    }

    public static string FormatCompactPercent(double fraction)
    {
        if (!double.IsFinite(fraction)) return "--";

        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        var rounded = (int)Math.Round(clamped * 100.0, MidpointRounding.AwayFromZero);
        return $"{Math.Clamp(rounded, 0, 100)}%";
    }

    public static string FormatCountdown(long? resetTimeMs, long nowMs, bool isReset)
    {
        if (isReset) return Loc.Island.AgyReady;
        if (resetTimeMs is not { } target) return string.Empty;

        var diffMs = target - nowMs;
        if (diffMs <= 0) return string.Empty;

        var totalMin = Math.Max(1L, (long)Math.Ceiling(diffMs / 60_000.0));
        var days = totalMin / 1440;
        var hours = (totalMin % 1440) / 60;
        var mins = totalMin % 60;

        if (Loc.IsZh)
        {
            if (days > 0)
                return hours > 0 ? $"{days}天{hours}时" : $"{days}天";

            if (hours > 0)
                return mins > 0 ? $"{hours}时{mins}分" : $"{hours}时";

            return $"{mins}分";
        }

        if (days > 0)
            return hours > 0 ? $"{days}d {hours}h" : $"{days}d";

        if (hours > 0)
            return mins > 0 ? $"{hours}h {mins}m" : $"{hours}h";

        return $"{mins}m";
    }

    private const long MinSafeUnixMs = 0L;
    private const long MaxSafeUnixMs = 250_000_000_000_000L;

    public static string FormatResetTimeUtc8(long? resetTimeMs, long nowMs, bool isReset)
    {
        if (isReset) return string.Empty;
        if (resetTimeMs is not { } target || target <= nowMs) return string.Empty;
        if (target < MinSafeUnixMs || target > MaxSafeUnixMs || nowMs < MinSafeUnixMs || nowMs > MaxSafeUnixMs)
            return string.Empty;

        var resetAt = DateTimeOffset.FromUnixTimeMilliseconds(target).ToOffset(UtcPlus8Offset);
        var nowAt = DateTimeOffset.FromUnixTimeMilliseconds(nowMs).ToOffset(UtcPlus8Offset);

        return resetAt.Date == nowAt.Date
            ? resetAt.ToString("HH:mm", CultureInfo.InvariantCulture)
            : resetAt.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string FormatPool5hLabel(string? poolKey, string? poolShortName = null)
    {
        if (string.Equals(poolKey, "gemini", StringComparison.OrdinalIgnoreCase))
            return "Gemini 5h";
        if (string.Equals(poolKey, "3p", StringComparison.OrdinalIgnoreCase))
            return "Claude 5h";
        if (string.Equals(poolKey, "argon", StringComparison.OrdinalIgnoreCase))
            return "Argon 5h";

        var name = string.IsNullOrWhiteSpace(poolShortName) ? "AGY" : poolShortName.Trim();
        return $"{name} 5h";
    }

    public static string FormatShortDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return Loc.IsZh ? "<1分" : "<1m";

        var totalMin = Math.Max(1L, (long)Math.Ceiling(duration.TotalMinutes));
        var hours = totalMin / 60;
        var mins = totalMin % 60;

        if (Loc.IsZh)
        {
            if (hours > 0)
                return mins > 0 ? $"{hours}时{mins}分" : $"{hours}时";
            return $"{mins}分";
        }

        if (hours > 0)
            return mins > 0 ? $"{hours}h {mins}m" : $"{hours}h";
        return $"{mins}m";
    }

    public static string FormatCountdownWithResetUtc8(long? resetTimeMs, long nowMs, bool isReset)
    {
        var cd = FormatCountdown(resetTimeMs, nowMs, isReset);
        if (isReset || string.IsNullOrEmpty(cd)) return cd;

        var resetClock = FormatResetTimeUtc8(resetTimeMs, nowMs, isReset: false);
        return string.IsNullOrEmpty(resetClock) ? cd : $"{cd} ({resetClock})";
    }

    public static string FormatRelativeSync(long? syncMs, long nowMs)
    {
        if (syncMs is not { } ts || ts <= 0) return Loc.Island.AgyNotSynced;

        var diffSec = Math.Max(0L, (nowMs - ts) / 1000L);
        if (diffSec < 60) return Loc.Island.RelativeJustNow;
        if (diffSec < 3600) return Loc.Island.RelativeMinutesAgo(diffSec / 60);
        if (diffSec < 86400) return Loc.Island.RelativeHoursAgo(diffSec / 3600);
        return Loc.Island.RelativeDaysAgo(diffSec / 86400);
    }

    public static string FormatTokens(long tokens)
    {
        if (tokens <= 0) return "0";

        if (tokens >= 999_500_000L)
        {
            var b = tokens / 1_000_000_000.0;
            return b >= 100.0
                ? $"{Math.Round(b, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}B"
                : $"{b.ToString("0.#", CultureInfo.InvariantCulture)}B";
        }

        if (tokens >= 999_500L)
        {
            var m = tokens / 1_000_000.0;
            return m >= 100.0
                ? $"{Math.Round(m, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}M"
                : $"{m.ToString("0.#", CultureInfo.InvariantCulture)}M";
        }

        if (tokens >= 1_000L)
        {
            var k = tokens / 1_000.0;
            return k >= 100.0
                ? $"{Math.Round(k, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}K"
                : $"{k.ToString("0.#", CultureInfo.InvariantCulture)}K";
        }

        return tokens.ToString(CultureInfo.InvariantCulture);
    }

    public static string ShortenModelName(string? fullModelName)
    {
        if (string.IsNullOrWhiteSpace(fullModelName)) return string.Empty;

        var raw = fullModelName.Trim();

        // Unwrap "Orchestrator (Inner Model)" when present.
        if (raw.StartsWith("Orchestrator", StringComparison.OrdinalIgnoreCase))
        {
            var firstOpen = raw.IndexOf('(');
            var lastClose = raw.LastIndexOf(')');
            if (firstOpen >= 0 && lastClose > firstOpen)
                raw = raw[(firstOpen + 1)..lastClose].Trim();
        }

        var baseName = raw;
        var suffix = string.Empty;

        if (raw.EndsWith(')'))
        {
            var openIdx = raw.LastIndexOf('(');
            if (openIdx > 0)
            {
                baseName = raw[..openIdx].Trim();
                suffix = raw[(openIdx + 1)..^1].Trim();
            }
        }

        if (baseName.StartsWith("GPT-OSS", StringComparison.OrdinalIgnoreCase))
        {
            return baseName;
        }

        if (baseName.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) && !baseName.Contains(' '))
        {
            var parts = baseName.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                var modelTokens = new List<string>(parts.Length);
                var startIdx = 1;
                if (char.IsDigit(parts[1][0]))
                {
                    modelTokens.Add($"G{parts[1]}");
                    startIdx = 2;
                }
                else
                {
                    modelTokens.Add("G");
                }

                var endIdx = parts.Length;
                if (string.IsNullOrEmpty(suffix) && endIdx > startIdx + 1 && IsSlugVariant(parts[^1]))
                {
                    suffix = TitleWord(parts[^1]);
                    endIdx--;
                }

                for (var i = startIdx; i < endIdx; i++)
                    modelTokens.Add(TitleWord(parts[i]));

                baseName = string.Join(' ', modelTokens);
            }
        }
        else if (baseName.StartsWith("Gemini ", StringComparison.OrdinalIgnoreCase))
        {
            baseName = "G" + baseName[7..].TrimStart();
        }
        else if (baseName.StartsWith("Claude ", StringComparison.OrdinalIgnoreCase))
        {
            baseName = baseName[7..].TrimStart();
        }

        var shortSuffix = NormalizeEffortSuffix(suffix);
        return string.IsNullOrEmpty(shortSuffix) ? baseName : $"{baseName} · {shortSuffix}";
    }

    public static string ClassifyModelPool(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName)) return "gemini";

        if (modelName.Contains("argon", StringComparison.OrdinalIgnoreCase))
            return "argon";

        if (modelName.Contains("claude", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("gpt", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("sonnet", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("opus", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("haiku", StringComparison.OrdinalIgnoreCase))
        {
            return "3p";
        }

        return "gemini";
    }

    private static string NormalizeEffortSuffix(string suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix)) return string.Empty;

        var trimmed = suffix.Trim();
        if (trimmed.Equals("Medium", StringComparison.OrdinalIgnoreCase)) return "Med";
        if (trimmed.Equals("Thinking", StringComparison.OrdinalIgnoreCase)) return "Think";
        if (trimmed.Equals("Extra High", StringComparison.OrdinalIgnoreCase)) return "XHigh";
        if (trimmed.Equals("Minimal", StringComparison.OrdinalIgnoreCase)) return "Min";
        if (trimmed.Equals("XHigh", StringComparison.OrdinalIgnoreCase)) return "XHigh";
        if (trimmed.Equals("High", StringComparison.OrdinalIgnoreCase)) return "High";
        if (trimmed.Equals("Low", StringComparison.OrdinalIgnoreCase)) return "Low";
        if (trimmed.Equals("Max", StringComparison.OrdinalIgnoreCase)) return "Max";
        return trimmed;
    }

    private static bool IsSlugVariant(string token) =>
        token.Equals("tiered", StringComparison.OrdinalIgnoreCase)
        || token.Equals("thinking", StringComparison.OrdinalIgnoreCase)
        || token.Equals("high", StringComparison.OrdinalIgnoreCase)
        || token.Equals("medium", StringComparison.OrdinalIgnoreCase)
        || token.Equals("low", StringComparison.OrdinalIgnoreCase)
        || token.Equals("xhigh", StringComparison.OrdinalIgnoreCase)
        || token.Equals("minimal", StringComparison.OrdinalIgnoreCase);

    private static string TitleWord(string token)
    {
        if (string.IsNullOrEmpty(token)) return token;
        if (char.IsDigit(token[0])) return token;
        return char.ToUpperInvariant(token[0]) + token[1..];
    }
}
