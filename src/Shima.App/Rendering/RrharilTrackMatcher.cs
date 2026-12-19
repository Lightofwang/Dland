using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Shima.Rendering;

internal enum RrharilPhase
{
    None,
    Clock,
    Title,
    At,
    Phrase,
    Normal,
    Phi,
}

internal readonly record struct RrharilFrameState(
    RrharilPhase Phase,
    double SongSeconds,
    double PillWidth,
    double PillHeight,
    double PillRadius,
    double BeatScale,
    double ExtendCurve,
    double TitleCenterX,
    double TitleScale,
    double RevealEdgeX,
    double AtLeftX,
    double PhraseAge,
    double PhiAge,
    double NormalFadeIn,
    bool IsOverrideActive);

/// <summary>
/// 全平台 Phigros 版《Rrhar'il》（Team Grimoire）严格匹配与时间轴编排纯函数：
/// 仅命中 2:12 左右的游戏版，明确排除原曲/加长版/翻唱/Remix 等非游戏版误触发。
/// </summary>
internal static partial class RrharilTrackMatcher
{
    private const double MinPhigrosDurationSeconds = 128.0;
    private const double MaxPhigrosDurationSeconds = 137.0;

    [GeneratedRegex(@"['’‘ʼ`´′ʻ＇\u0301\u200B\u200C\u200D\uFEFF]+", RegexOptions.Compiled)]
    private static partial Regex ApostropheRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"原曲|原版|完整版|混音|加长|翻奏|翻唱|\boriginal\b|\blong\b|\bextended\b|\bfull\b|\bremix\b|\brework\b|\barrange\b|\bcover\b|\blive\b|\bsped\b|\bslowed\b|\bnightcore\b|\bedit\b", RegexOptions.Compiled)]
    private static partial Regex ExcludedTagRegex();

    [GeneratedRegex(@"\bphigros\b|game\s*(?:ver(?:sion)?\b|size)|游戏版|遊戲版|ゲーム版", RegexOptions.Compiled)]
    private static partial Regex ExplicitPhigrosTagRegex();

    [GeneratedRegex(@"(?:from\s+)?\bphigros\b|game\s*(?:ver(?:sion)?\.?|size)|游戏版|遊戲版|ゲーム版|\[?\bofficial\b\]?", RegexOptions.Compiled)]
    private static partial Regex StripEditionTagRegex();

    [GeneratedRegex(@"[\s()\[\]【】「」<>《》.·:–—_\-/]+", RegexOptions.Compiled)]
    private static partial Regex PunctuationRegex();

    internal static string NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var normalized = value.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        normalized = ApostropheRegex().Replace(normalized, "");
        return WhitespaceRegex().Replace(normalized, " ").Trim();
    }

    internal static bool IsPhigrosRrharil(string? title, string? subtitle, string? album, TimeSpan? duration)
    {
        var normTitle = NormalizeText(title);
        if (normTitle.Length == 0) return false;

        var normArtist = NormalizeText(subtitle);
        var normAlbum = NormalizeText(album);
        var combinedTags = $"{normTitle} {normAlbum}";

        // 明确排除原曲/加长版/混音/翻唱
        if (ExcludedTagRegex().IsMatch(combinedTags))
            return false;

        // 兼容 YouTube / B 站等 "Team Grimoire - Rrhar'il (game ver.)[from Phigros]" 标题格式
        var titleForSong = normTitle;
        var artistInTitle = false;
        if (titleForSong.Contains("team grimoire", StringComparison.Ordinal))
        {
            artistInTitle = true;
            titleForSong = titleForSong.Replace("team grimoire", " ", StringComparison.Ordinal);
        }

        var bareTitle = PunctuationRegex().Replace(StripEditionTagRegex().Replace(titleForSong, " "), "");
        if (!string.Equals(bareTitle, "rrharil", StringComparison.Ordinal))
            return false;

        var hasExplicitPhigros = ExplicitPhigrosTagRegex().IsMatch(combinedTags);
        var artistMatches = normArtist.Contains("team grimoire", StringComparison.Ordinal)
            || artistInTitle
            || (hasExplicitPhigros && (normArtist.Length == 0 || normArtist.Contains("phigros", StringComparison.Ordinal)));

        if (!artistMatches)
            return false;

        // 时长锁：Phigros 版约 2:12.63（允许编码差异 128s~137s）；原曲/加长版通常 > 4 分钟
        if (duration is { } dur && dur > TimeSpan.Zero)
        {
            var secs = dur.TotalSeconds;
            return secs is >= MinPhigrosDurationSeconds and <= MaxPhigrosDurationSeconds;
        }

        // 无时长上报时（部分网页端刚起播），仅在显式标明 Phigros / game ver 时才放行
        return hasExplicitPhigros;
    }

    internal static double Clamp01(double x) => x <= 0.0 ? 0.0 : x >= 1.0 ? 1.0 : x;
    internal static double Mix(double a, double b, double t) => a + ((b - a) * t);
    internal static double Ramp(double t, double a, double b) => Clamp01((t - a) / (b - a));
    internal static double SmoothStep(double x) { var c = Clamp01(x); return c * c * (3.0 - (2.0 * c)); }
    internal static double Rise(double t, double a, double b) => SmoothStep(Ramp(t, a, b));
    internal static double EaseOut4(double x) { var c = Clamp01(x); var n = 1.0 - c; return 1.0 - (n * n * n * n); }
    internal static double Out(double t, double a, double b) => EaseOut4(Ramp(t, a, b));

    internal static double SlideEase(double x)
    {
        if (x <= 0.0) return 0.0;
        if (x >= 1.0) return 1.0;
        var lo = 0.0;
        var hi = 1.0;
        for (var i = 0; i < 18; i++)
        {
            var m = (lo + hi) * 0.5;
            var n = 1.0 - m;
            // cubic-bezier(0.32, 0.72, 0, 1): x(m) = 3*(1-m)^2*m*0.32 + m^3 = 0.96*n*n*m + m^3
            if ((0.96 * n * n * m) + (m * m * m) < x) lo = m;
            else hi = m;
        }
        var mid = (lo + hi) * 0.5;
        var inv = 1.0 - mid;
        return (2.16 * inv * inv * mid) + (3.0 * inv * mid * mid) + (mid * mid * mid);
    }

    internal static double EvaluateBeatEnvelope(double phraseAge)
    {
        if (phraseAge < 0.0 || phraseAge >= RrharilChoreography.PhraseDurationSeconds) return 0.0;
        var beats = phraseAge / (32.0 * RrharilChoreography.TickUnitSeconds);
        var idx = (int)Math.Floor(beats);
        var frac = beats - idx;
        var amp = (uint)idx < (uint)RrharilChoreography.BeatPowers.Length
            ? RrharilChoreography.BeatPowers[idx]
            : 0.0;
        var attack = Rise(frac, 0.0, 0.14);
        var fall = 1.0 - Rise(frac, 0.14, 0.91);
        return amp * attack * fall * (1.0 - Rise(phraseAge, 9.65, 10.0));
    }

    internal static double EvaluateBeatScale(double phraseAge)
    {
        if (phraseAge < 0.0 || phraseAge >= RrharilChoreography.PhraseDurationSeconds) return 1.0;
        var thump = 0.066 * EvaluateBeatEnvelope(phraseAge);
        var raw = 1.0 + (0.10 * Math.Exp(-8.0 * phraseAge)) + (thump * (0.38 + (0.62 * Rise(phraseAge, 0.0, 0.31))));
        return Mix(raw, 1.0, Rise(phraseAge, 9.2, 10.0));
    }

    internal static RrharilPhase ResolvePhase(double songSeconds, double? trackDurationSeconds = null)
    {
        if (!double.IsFinite(songSeconds) || songSeconds < 0.0) return RrharilPhase.None;
        var dur = trackDurationSeconds is > 1.0 ? trackDurationSeconds.Value : RrharilChoreography.ReferenceDurationSeconds;
        if (songSeconds >= dur + 0.25) return RrharilPhase.Normal;
        if (songSeconds >= RrharilChoreography.PhiAtSeconds) return RrharilPhase.Phi;
        if (songSeconds >= RrharilChoreography.AccentAtSeconds
            && songSeconds < RrharilChoreography.AccentAtSeconds + RrharilChoreography.PhraseDurationSeconds)
            return RrharilPhase.Phrase;
        if (songSeconds < RrharilChoreography.ClockEndSeconds) return RrharilPhase.Clock;
        if (songSeconds < RrharilChoreography.ExtendAtSeconds) return RrharilPhase.Title;
        if (songSeconds < RrharilChoreography.AccentAtSeconds) return RrharilPhase.At;
        return RrharilPhase.Normal;
    }

    internal static RrharilFrameState EvaluateFrame(double songSeconds, double? trackDurationSeconds = null)
    {
        var t = double.IsFinite(songSeconds) ? Math.Max(0.0, songSeconds) : 0.0;
        var phase = ResolvePhase(t, trackDurationSeconds);
        var e = SlideEase((t - RrharilChoreography.ExtendAtSeconds) / RrharilChoreography.ExtendDurationSeconds);
        var targetOpeningW = 218.0 + (62.0 * e);
        var titleScale = 1.0 - (0.14 * e);
        var titleCenter = ((-targetOpeningW * 0.5) + 24.0 + (76.0 * 0.86)) * e;
        var revealEdge = titleCenter + (76.0 * titleScale) + 2.0;
        var atLeft = revealEdge + Mix(-86.0, 18.0, e);

        var phraseAge = t - RrharilChoreography.AccentAtSeconds;
        var phiAge = t - RrharilChoreography.PhiAtSeconds;
        double w = 310.0, h = 40.0, radius = 20.0, beatScale = 1.0, normalFadeIn = 0.0;

        switch (phase)
        {
            case RrharilPhase.Clock:
                w = 310.0;
                h = 64.0;
                radius = 32.0;
                break;

            case RrharilPhase.Title:
            case RrharilPhase.At:
            {
                // 全程水平平行：高度在 ClockEnd 后 0.49s 收稳至 54px，右滑展开 AT 17 期间保持恒定 54px 零上下波动
                var settle = Out(t, RrharilChoreography.ClockEndSeconds, RrharilChoreography.ClockEndSeconds + 0.49);
                w = Mix(310.0, targetOpeningW, settle);
                h = Mix(64.0, 54.0, settle);
                radius = h * 0.5;
                break;
            }

            case RrharilPhase.Phrase:
            {
                var enter = Out(phraseAge, 0.0, 0.38);
                var exit = Rise(phraseAge, 9.2, 10.0);
                w = (Mix(280.0, 346.0, enter) * (1.0 - exit)) + (310.0 * exit);
                h = (Mix(54.0, 74.0, enter) * (1.0 - exit)) + (40.0 * exit);
                radius = (Mix(27.0, 24.0, enter) * (1.0 - exit)) + (20.0 * exit);
                beatScale = EvaluateBeatScale(phraseAge);
                normalFadeIn = Rise(phraseAge, 9.45, 10.0);
                break;
            }

            case RrharilPhase.Phi:
                w = 310.0 - (211.0 * Out(phiAge, 0.0, 0.42));
                h = 59.0;
                radius = h * 0.5;
                break;

            default:
                normalFadeIn = 1.0;
                break;
        }

        var isOverride = phase is RrharilPhase.Clock or RrharilPhase.Title or RrharilPhase.At or RrharilPhase.Phrase or RrharilPhase.Phi;
        return new RrharilFrameState(
            phase, t, w, h, radius, beatScale, e,
            titleCenter, titleScale, revealEdge, atLeft,
            phraseAge, phiAge, normalFadeIn, isOverride);
    }

    internal static (double X, double Y) SampleMove(RrharilChoreography.MoveEvent[] list, double tick)
    {
        var l = 0;
        var r = list.Length;
        while (l < r)
        {
            var m = (l + r) >> 1;
            if (list[m].StartTick <= tick) l = m + 1;
            else r = m;
        }
        if (l <= 0) return (0.0, 0.0);
        var ev = list[l - 1];
        var p = Ramp(tick, ev.StartTick, ev.EndTick);
        return (Mix(ev.X0, ev.X1, p), Mix(ev.Y0, ev.Y1, p));
    }

    internal static double SampleScalar(RrharilChoreography.ScalarEvent[] list, double tick)
    {
        var l = 0;
        var r = list.Length;
        while (l < r)
        {
            var m = (l + r) >> 1;
            if (list[m].StartTick <= tick) l = m + 1;
            else r = m;
        }
        if (l <= 0) return 0.0;
        var ev = list[l - 1];
        return Mix(ev.V0, ev.V1, Ramp(tick, ev.StartTick, ev.EndTick));
    }
}
