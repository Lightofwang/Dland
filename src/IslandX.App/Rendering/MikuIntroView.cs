using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace IslandX.Rendering;

/// <summary>
/// 初音未来 M04 · 青瓷折光。镜像棱面展开，冰蓝星芒与玫红细边依次显现。
/// 全程支持深浅岛面连续插值自适应；完播或隐藏后由主循环摘除，保持空闲 0% CPU。
/// </summary>
internal sealed class MikuIntroView : Grid
{
    internal const double TargetPillWidth = 236.0;
    internal const double TargetPillHeight = 58.0;

    internal const double UnfoldDurationSeconds = 1.15;
    internal const double FacetStartSeconds = 0.15;
    internal const double FacetEndSeconds = 1.45;
    internal const double StarStartSeconds = 0.55;
    internal const double StarEndSeconds = 1.35;
    internal const double AccentStartSeconds = 1.05;
    internal const double AccentEndSeconds = 1.55;
    internal const double TextStartSeconds = 0.90;
    internal const double TextEndSeconds = 1.70;
    internal const double HandoffStartSeconds = 3.10;
    internal const double HandoffDurationSeconds = 0.48;
    internal const double TotalDurationSeconds = HandoffStartSeconds + HandoffDurationSeconds;

    private const double MarkRadius = 21;
    private const double TextGapFromFoldCenter = 39.0;
    internal const double NameBaselineOffset = 2.5;
    private const double MainFontSize = 18.0;
    private const double MainLetterSpacing = 4.0;
    private const double SubFontSize = 8.0;
    private const double SubLetterSpacing = 2.7;
    private const double TextEnterOffsetX = -9.0;
    private const double TextEnterBlurRadius = 5.0;

    private static readonly Color DarkInk = Color.FromRgb(0xF7, 0xFA, 0xFA);
    private static readonly Color DarkSub = Color.FromRgb(0x81, 0xDE, 0xFF);
    private static readonly Color LightInk = Color.FromRgb(0x18, 0x19, 0x1B);
    private static readonly Color LightSub = Color.FromRgb(0x09, 0x6B, 0x9B);

    private static readonly Typeface MainTypeface = new(
        new FontFamily("Yu Mincho, Hiragino Mincho ProN, Noto Serif JP, BIZ UDPMincho, MS PMincho, Songti SC, STSong, SimSun, PMingLiU, Georgia"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    private static readonly Typeface SubTypeface = new(
        new FontFamily("Segoe UI Variable, Segoe UI, Microsoft YaHei UI"),
        FontStyles.Normal,
        FontWeights.Light,
        FontStretches.Normal);

    private static readonly string[] AllowedStandaloneMikuNextTokens =
    [
        "hatsune", "feat", "ft", "featuring", "vs", "x", "and", "with",
        "cover", "ver", "version", "remix", "append", "nt", "sp",
        "v2", "v3", "v4", "v4x", "dark", "soft", "sweet", "solid", "vivid", "light",
        "english", "chinese", "symphony", "expo", "live", "official", "vocaloid", "cv01", "01",
    ];

    internal readonly record struct FrameState(
        double UnfoldProgress,
        double FacetProgress,
        double StarProgress,
        double AccentProgress,
        double TextOpacity,
        double TextOffsetX,
        double TextBlurRadius,
        double LogoAlpha,
        double LogoScale,
        double MediaInOpacity,
        bool InHandoff,
        bool Completed);

    private readonly MarkLayer _markLayer;
    private readonly TextLayer _textLayer;
    private readonly TranslateTransform _textTranslate = new();
    private readonly ScaleTransform _handoffScale = new(1.0, 1.0);
    private readonly BlurEffect _textBlur = new() { RenderingBias = RenderingBias.Performance };

    private double _elapsedSeconds = -1.0;
    private double _lightAmount;
    private double _pixelsPerDip = 1.0;
    private bool _disableBlur;
    private FrameState _frame;

    private FormattedText[]? _mainGlyphs;
    private FormattedText[]? _subGlyphs;
    private double _mainTotalWidth;
    private double _subTotalWidth;
    private double _cachedLight = -1.0;
    private double _cachedPpd = -1.0;

    internal double ElapsedSecondsForTest => _elapsedSeconds;
    internal FrameState CurrentFrameForTest => _frame;
    internal double UnfoldProgressForTest => _frame.UnfoldProgress;
    internal double FacetProgressForTest => _frame.FacetProgress;
    internal double StarProgressForTest => _frame.StarProgress;
    internal double AccentProgressForTest => _frame.AccentProgress;
    internal double TextOpacityForTest => _frame.TextOpacity;
    internal double TextBlurRadiusForTest => _frame.TextBlurRadius;
    internal double LogoAlphaForTest => _frame.LogoAlpha;
    internal double MediaInOpacityForTest => _frame.MediaInOpacity;

    public MikuIntroView()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _handoffScale;

        _markLayer = new MarkLayer(this);
        _textLayer = new TextLayer(this)
        {
            RenderTransform = _textTranslate,
            Opacity = 0.0,
        };

        Children.Add(_markLayer);
        Children.Add(_textLayer);
    }

    /// <summary>
    /// 判定当前媒体曲目是否属于初音未来（Hatsune Miku）：
    /// 覆盖中文（初音未来/初音未來）、日文（初音ミク/はつねみく/ハツネミク/词边界ミク）、
    /// 英文（Hatsune Miku/Miku Hatsune/全角与受保护独立词 Miku），并排除真名含 Miku 的其他艺人及无关子串。
    /// </summary>
    internal static bool IsMikuTrack(string? title, string? subtitle)
        => ContainsMikuToken(subtitle, isArtistField: true) || ContainsMikuToken(title, isArtistField: false);

    internal static bool ContainsMikuToken(string? text, bool isArtistField)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        if (text.Contains("初音未来", StringComparison.Ordinal)
            || text.Contains("初音未來", StringComparison.Ordinal)
            || text.Contains("初音ミク", StringComparison.Ordinal)
            || text.Contains("はつねみく", StringComparison.Ordinal)
            || text.Contains("ハツネミク", StringComparison.Ordinal))
        {
            return true;
        }

        var span = text.AsSpan();
        if (ContainsBoundedKana(span, "ミク"))
            return true;

        if (ContainsHatsuneMikuPhrase(span))
            return true;

        return ContainsStandaloneMikuWord(span, isArtistField);
    }

    internal static string BuildTrackDedupKey(string? title, string? subtitle)
        => AlanWalkerIntroView.BuildTrackDedupKey(title, subtitle);

    /// <summary>
    /// 纯函数时间轴求值：双翼、内侧切面、中央星芒、玫红细边与文字曲线。
    /// </summary>
    internal static FrameState EvaluateFrame(double elapsedSeconds)
    {
        var t = double.IsFinite(elapsedSeconds) ? Math.Max(0.0, elapsedSeconds) : 0.0;

        var unfoldP = EaseOutQuart(InvLerp(0.0, UnfoldDurationSeconds, t));
        var facetP = EaseInOutCubic(InvLerp(FacetStartSeconds, FacetEndSeconds, t));
        var starP = t < StarStartSeconds
            ? 0.0
            : CubicBezier(InvLerp(StarStartSeconds, StarEndSeconds, t), 0.2, 0.85, 0.2, 1.0);
        var accentP = t < AccentStartSeconds
            ? 0.0
            : CubicBezier(InvLerp(AccentStartSeconds, AccentEndSeconds, t), 0.3, 1.4, 0.5, 1.0);

        var textEase = t < TextStartSeconds
            ? 0.0
            : CubicBezier(InvLerp(TextStartSeconds, TextEndSeconds, t), 0.2, 0.82, 0.2, 1.0);
        var textOpacity = Math.Clamp(textEase, 0.0, 1.0);
        var textOffsetX = TextEnterOffsetX * (1.0 - textEase);
        var textBlur = t < TextStartSeconds || textEase >= 0.995
            ? 0.0
            : TextEnterBlurRadius * (1.0 - textEase);

        var handoffP = InvLerp(HandoffStartSeconds, TotalDurationSeconds, t);
        var logoAlpha = 1.0 - SmoothStep(0.0, 0.56, handoffP);
        var logoScale = Lerp(1.0, 0.92, SmoothStep(0.0, 0.60, handoffP));
        var mediaIn = SmoothStep(0.36, 0.92, handoffP);

        return new FrameState(
            UnfoldProgress: unfoldP,
            FacetProgress: facetP,
            StarProgress: Math.Clamp(starP, 0.0, 1.0),
            AccentProgress: Math.Max(0.0, accentP),
            TextOpacity: textOpacity,
            TextOffsetX: textOffsetX,
            TextBlurRadius: Math.Max(0.0, textBlur),
            LogoAlpha: logoAlpha,
            LogoScale: logoScale,
            MediaInOpacity: mediaIn,
            InHandoff: t >= HandoffStartSeconds,
            Completed: t >= TotalDurationSeconds);
    }

    internal void UpdateState(double elapsedSeconds, double lightAmount, double pixelsPerDip = 1.0, bool disableBlur = false)
    {
        var clampedT = double.IsFinite(elapsedSeconds) ? Math.Clamp(elapsedSeconds, 0.0, TotalDurationSeconds) : 0.0;
        var clampedLight = double.IsFinite(lightAmount) ? Math.Clamp(lightAmount, 0.0, 1.0) : 0.0;
        var validPpd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0.0 ? pixelsPerDip : 1.0;

        var lightChanged = Math.Abs(clampedLight - _lightAmount) >= 0.004;
        var ppdChanged = Math.Abs(validPpd - _pixelsPerDip) >= 0.01;
        var blurFlagChanged = disableBlur != _disableBlur;
        var timeChanged = Math.Abs(clampedT - _elapsedSeconds) >= 1e-5;

        if (!timeChanged && !lightChanged && !ppdChanged && !blurFlagChanged)
            return;

        var wasUninitialized = _elapsedSeconds < 0.0;

        _elapsedSeconds = clampedT;
        _lightAmount = clampedLight;
        _pixelsPerDip = validPpd;
        _disableBlur = disableBlur;
        _frame = EvaluateFrame(clampedT);

        var needsGlyphRebuild = wasUninitialized || _mainGlyphs is null || lightChanged || ppdChanged;
        if (needsGlyphRebuild)
        {
            EnsureGlyphCache();
            _textLayer.InvalidateVisual();
        }

        if (wasUninitialized || timeChanged || lightChanged || ppdChanged)
            _markLayer.InvalidateVisual();

        if (Math.Abs(_textLayer.Opacity - _frame.TextOpacity) > 1e-4)
            _textLayer.Opacity = _frame.TextOpacity;

        if (Math.Abs(_textTranslate.X - _frame.TextOffsetX) > 1e-3)
            _textTranslate.X = _frame.TextOffsetX;

        var wantBlur = !_disableBlur && _frame.TextOpacity > 0.004 && _frame.TextBlurRadius > 0.05;
        if (wantBlur)
        {
            if (Math.Abs(_textBlur.Radius - _frame.TextBlurRadius) > 0.02)
                _textBlur.Radius = _frame.TextBlurRadius;
            if (!ReferenceEquals(_textLayer.Effect, _textBlur))
                _textLayer.Effect = _textBlur;
        }
        else if (_textLayer.Effect is not null)
        {
            _textLayer.Effect = null;
        }

        if (Math.Abs(_handoffScale.ScaleX - _frame.LogoScale) > 1e-4)
        {
            _handoffScale.ScaleX = _frame.LogoScale;
            _handoffScale.ScaleY = _frame.LogoScale;
        }
    }

    internal void Reset()
    {
        _elapsedSeconds = -1.0;
        _frame = default;
        _textLayer.Opacity = 0.0;
        _textLayer.Effect = null;
        _textTranslate.X = 0.0;
        _handoffScale.ScaleX = 1.0;
        _handoffScale.ScaleY = 1.0;
        _markLayer.InvalidateVisual();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var w = double.IsFinite(constraint.Width) ? Math.Min(TargetPillWidth, constraint.Width) : TargetPillWidth;
        var h = double.IsFinite(constraint.Height) ? Math.Min(TargetPillHeight, constraint.Height) : TargetPillHeight;
        var size = new Size(Math.Max(0.0, w), Math.Max(0.0, h));
        base.MeasureOverride(size);
        return size;
    }

    private void EnsureGlyphCache()
    {
        if (_mainGlyphs is not null
            && _subGlyphs is not null
            && Math.Abs(_cachedLight - _lightAmount) < 0.004
            && Math.Abs(_cachedPpd - _pixelsPerDip) < 0.01)
        {
            return;
        }

        var inkBrush = FrozenBrush(LerpColor(DarkInk, LightInk, _lightAmount));
        var subBrush = FrozenBrush(LerpColor(DarkSub, LightSub, _lightAmount));

        _mainGlyphs = BuildGlyphs("初音ミク", MainTypeface, MainFontSize, inkBrush, MainLetterSpacing, _pixelsPerDip, out _mainTotalWidth);
        _subGlyphs = BuildGlyphs("HATSUNE MIKU", SubTypeface, SubFontSize, subBrush, SubLetterSpacing, _pixelsPerDip, out _subTotalWidth);

        _cachedLight = _lightAmount;
        _cachedPpd = _pixelsPerDip;
    }

    private void ComputeLayout(double width, double height, out double markCx, out double markCy, out double textStartX)
    {
        EnsureGlyphCache();
        var textBlockW = Math.Max(_mainTotalWidth, _subTotalWidth);
        var totalVisualW = MarkRadius + TextGapFromFoldCenter + textBlockW;
        var leftEdgeX = (width - totalVisualW) * 0.5;

        markCx = leftEdgeX + MarkRadius;
        markCy = height * 0.5;
        textStartX = markCx + TextGapFromFoldCenter;
    }

    internal (double LeftLocal, double RightLocal) GetLockupLocalHorizontalBounds(double pixelsPerDip)
    {
        var validPpd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0.0 ? pixelsPerDip : 1.0;
        if (Math.Abs(validPpd - _pixelsPerDip) >= 0.01)
            _pixelsPerDip = validPpd;
        EnsureGlyphCache();
        var textBlockW = Math.Max(_mainTotalWidth, _subTotalWidth);
        var totalVisualW = MarkRadius + TextGapFromFoldCenter + textBlockW;
        var half = totalVisualW * 0.5;
        return (-half, half);
    }

    private void RenderMark(DrawingContext dc, double width, double height)
    {
        if (_frame.LogoAlpha <= 0.004) return;
        ComputeLayout(width, height, out var cx, out var cy, out _);
        ArtistMarks.DrawField(dc, width, height, _elapsedSeconds, _lightAmount, sakura: false);
        ArtistMarks.DrawMiku(dc, Lerp(width * .5, cx, _frame.UnfoldProgress), cy, _lightAmount, _frame);
    }

    private void RenderText(DrawingContext dc, double width, double height)
    {
        ComputeLayout(width, height, out _, out var markCy, out var textStartX);
        if (_mainGlyphs is null || _subGlyphs is null) return;

        DrawSpacedGlyphs(dc, _mainGlyphs, textStartX + Math.Max(0, _subTotalWidth - _mainTotalWidth) * .5, markCy + NameBaselineOffset, MainLetterSpacing);
        DrawSpacedGlyphs(dc, _subGlyphs, textStartX + Math.Max(0, _mainTotalWidth - _subTotalWidth) * .5, markCy + 15.5, SubLetterSpacing);
    }

    private static void DrawSpacedGlyphs(DrawingContext dc, FormattedText[] glyphs, double startX, double baselineY, double letterSpacing)
    {
        var cursorX = startX;
        for (var i = 0; i < glyphs.Length; i++)
        {
            var ft = glyphs[i];
            dc.DrawText(ft, new Point(cursorX, baselineY - ft.Baseline));
            cursorX += ft.WidthIncludingTrailingWhitespace + letterSpacing;
        }
    }

    private static FormattedText[] BuildGlyphs(
        string text,
        Typeface typeface,
        double fontSize,
        Brush brush,
        double letterSpacing,
        double ppd,
        out double totalWidth)
    {
        var glyphs = new FormattedText[text.Length];
        var widthSum = 0.0;
        for (var i = 0; i < text.Length; i++)
        {
            var ft = new FormattedText(
                text[i].ToString(),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                brush,
                ppd);
            glyphs[i] = ft;
            widthSum += ft.WidthIncludingTrailingWhitespace;
            if (i + 1 < text.Length) widthSum += letterSpacing;
        }

        totalWidth = widthSum;
        return glyphs;
    }

    // ===== 多语种精确匹配（中 / 日 / 英 + 防误伤边界） =====

    private static bool ContainsBoundedKana(ReadOnlySpan<char> span, string needle)
    {
        var searchFrom = 0;
        while (searchFrom <= span.Length - needle.Length)
        {
            var idx = span[searchFrom..].IndexOf(needle, StringComparison.Ordinal);
            if (idx < 0) break;
            var absIdx = searchFrom + idx;
            var endIdx = absIdx + needle.Length;

            var leftOk = absIdx == 0 || !IsJapaneseOrWordChar(span[absIdx - 1]);
            var rightOk = endIdx == span.Length || !IsJapaneseOrWordChar(span[endIdx]);
            if (leftOk && rightOk) return true;

            searchFrom = absIdx + 1;
        }
        return false;
    }

    private static bool ContainsHatsuneMikuPhrase(ReadOnlySpan<char> span)
        => ContainsWordPair(span, "hatsune", "miku") || ContainsWordPair(span, "miku", "hatsune");

    private static bool ContainsWordPair(ReadOnlySpan<char> span, string first, string second)
    {
        var i = 0;
        while (i <= span.Length - first.Length)
        {
            if (MatchesAsciiWordAt(span, i, first))
            {
                var sep = i + first.Length;
                while (sep < span.Length && IsPhraseSeparator(span[sep])) sep++;
                if (sep > i + first.Length && MatchesAsciiWordAt(span, sep, second))
                    return true;
            }
            i++;
        }
        return false;
    }

    private static bool ContainsStandaloneMikuWord(ReadOnlySpan<char> span, bool isArtistField)
    {
        const string needle = "miku";
        for (var i = 0; i <= span.Length - needle.Length; i++)
        {
            if (!MatchesAsciiWordAt(span, i, needle)) continue;

            var endIdx = i + needle.Length;
            // 若紧随其后是空格 + 其他普通拉丁姓氏词（如 "Miku Ito" / "Miku Sawai" / "Miku Nakamura"），视为同名真人歌手排除
            if (TryReadImmediateFollowingAsciiWord(span, endIdx, out var nextWord))
            {
                if (!IsAllowedStandaloneMikuNextToken(nextWord))
                    continue;
            }

            if (isArtistField) return true;

            // 曲名侧（title）：仅匹配整串就是 "Miku"、或作为括号/feat/分隔信用出现，避免误伤普通英文歌名中的人名
            var leftClean = i == 0 || IsTitleCreditPrefix(span, i);
            var rightClean = endIdx == span.Length || !IsLatinOrDigit(span[endIdx]);
            if (leftClean && rightClean) return true;
        }
        return false;
    }

    private static bool IsTitleCreditPrefix(ReadOnlySpan<char> span, int mikuStart)
    {
        // 回退跳过空白
        var p = mikuStart - 1;
        while (p >= 0 && char.IsWhiteSpace(span[p])) p--;
        if (p < 0) return true;

        var ch = span[p];
        // 括弧、分隔符或 feat./ft./with/by/×/& 信用引导
        if (ch is '(' or '[' or '{' or '（' or '【' or '「' or '/' or '&' or '×' or '-' or '–' or '—' or ',' or '、' or '·' or ':' or '：' or '.')
            return true;

        // 检查紧邻前置词是否为 feat / ft / with / by / vs / x
        var wordEnd = p + 1;
        while (p >= 0 && IsLatinOrDigit(span[p])) p--;
        var wordStart = p + 1;
        var len = wordEnd - wordStart;
        if (len is < 1 or > 9) return false;

        Span<char> buf = stackalloc char[len];
        for (var k = 0; k < len; k++) buf[k] = NormalizeLowerLatin(span[wordStart + k]);
        return buf.SequenceEqual("feat")
            || buf.SequenceEqual("ft")
            || buf.SequenceEqual("featuring")
            || buf.SequenceEqual("with")
            || buf.SequenceEqual("by")
            || buf.SequenceEqual("vs")
            || buf.SequenceEqual("x");
    }

    private static bool TryReadImmediateFollowingAsciiWord(ReadOnlySpan<char> span, int afterIdx, out string word)
    {
        word = "";
        if (afterIdx >= span.Length) return false;

        // 仅检查紧邻空白（不含逗号、斜杠、括弧、连字符等艺人分隔符）后直接跟着的单词
        var p = afterIdx;
        var sawSpace = false;
        while (p < span.Length && (span[p] == ' ' || span[p] == '\u3000' || span[p] == '\t'))
        {
            sawSpace = true;
            p++;
        }
        if (!sawSpace || p >= span.Length || !IsLatinOrDigit(span[p]))
            return false;

        var start = p;
        while (p < span.Length && IsLatinOrDigit(span[p])) p++;
        var len = p - start;
        if (len <= 0) return false;

        Span<char> buf = len <= 32 ? stackalloc char[len] : new char[len];
        for (var k = 0; k < len; k++) buf[k] = NormalizeLowerLatin(span[start + k]);
        word = new string(buf);
        return true;
    }

    private static bool IsAllowedStandaloneMikuNextToken(string lowerWord)
    {
        for (var i = 0; i < AllowedStandaloneMikuNextTokens.Length; i++)
        {
            if (string.Equals(AllowedStandaloneMikuNextTokens[i], lowerWord, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool MatchesAsciiWordAt(ReadOnlySpan<char> span, int start, string lowerWord)
    {
        var len = lowerWord.Length;
        if (start < 0 || start + len > span.Length) return false;
        if (start > 0 && IsLatinOrDigit(span[start - 1])) return false;
        if (start + len < span.Length && IsLatinOrDigit(span[start + len])) return false;

        for (var j = 0; j < len; j++)
        {
            if (NormalizeLowerLatin(span[start + j]) != lowerWord[j])
                return false;
        }
        return true;
    }

    private static bool IsPhraseSeparator(char ch)
        => char.IsWhiteSpace(ch) || ch is '-' or '_' or '·' or '・' or '.';

    private static char NormalizeLowerLatin(char ch)
    {
        if (ch >= 'A' && ch <= 'Z') return (char)(ch + 32);
        if (ch >= '\uFF21' && ch <= '\uFF3A') return (char)(ch - '\uFF21' + 'a');
        if (ch >= '\uFF41' && ch <= '\uFF5A') return (char)(ch - '\uFF41' + 'a');
        return ch;
    }

    private static bool IsLatinOrDigit(char ch)
        => (ch >= 'a' && ch <= 'z')
           || (ch >= 'A' && ch <= 'Z')
           || (ch >= '0' && ch <= '9')
           || (ch >= '\uFF10' && ch <= '\uFF19')
           || (ch >= '\uFF21' && ch <= '\uFF3A')
           || (ch >= '\uFF41' && ch <= '\uFF5A');

    private static bool IsCjkIdeograph(char ch)
        => (ch >= '\u4E00' && ch <= '\u9FFF')
           || (ch >= '\u3400' && ch <= '\u4DBF');

    private static bool IsJapaneseOrWordChar(char ch)
    {
        if (IsLatinOrDigit(ch) || IsCjkIdeograph(ch)) return true;
        if (ch >= '\u3041' && ch <= '\u309F') return true;
        if (ch >= '\u30A1' && ch <= '\u30FA') return true;
        if (ch >= '\u30FC' && ch <= '\u30FF') return true;
        if (ch >= '\u31F0' && ch <= '\u31FF') return true;
        if (ch >= '\uFF66' && ch <= '\uFF9F') return true;
        return false;
    }

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Color LerpColor(Color a, Color b, double t)
    {
        var k = Math.Clamp(t, 0.0, 1.0);
        return Color.FromArgb(
            (byte)Math.Round(a.A + ((b.A - a.A) * k)),
            (byte)Math.Round(a.R + ((b.R - a.R) * k)),
            (byte)Math.Round(a.G + ((b.G - a.G) * k)),
            (byte)Math.Round(a.B + ((b.B - a.B) * k)));
    }

    private static double InvLerp(double a, double b, double v)
        => Math.Clamp((v - a) / (b - a), 0.0, 1.0);

    private static double Lerp(double a, double b, double t)
        => a + ((b - a) * t);

    private static double SmoothStep(double a, double b, double x)
    {
        var t = InvLerp(a, b, x);
        return t * t * (3.0 - (2.0 * t));
    }

    private static double EaseInOutCubic(double x)
    {
        var u = Math.Clamp(x, 0.0, 1.0);
        return u < 0.5 ? 4.0 * u * u * u : 1.0 - (Math.Pow((-2.0 * u) + 2.0, 3.0) * 0.5);
    }

    private static double EaseOutQuart(double x)
    {
        var u = 1.0 - Math.Clamp(x, 0.0, 1.0);
        var u2 = u * u;
        return 1.0 - (u2 * u2);
    }

    private static double CubicBezier(double x, double x1, double y1, double x2, double y2)
    {
        if (x <= 0.0) return 0.0;
        if (x >= 1.0) return 1.0;

        static double Sample(double u, double p1, double p2)
        {
            var inv = 1.0 - u;
            return (3.0 * inv * inv * u * p1) + (3.0 * inv * u * u * p2) + (u * u * u);
        }

        double lo = 0.0, hi = 1.0;
        for (var i = 0; i < 16; i++)
        {
            var mid = (lo + hi) * 0.5;
            if (Sample(mid, x1, x2) < x) lo = mid;
            else hi = mid;
        }

        return Sample((lo + hi) * 0.5, y1, y2);
    }

    private sealed class MarkLayer : FrameworkElement
    {
        private readonly MikuIntroView _owner;

        public MarkLayer(MikuIntroView owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            SnapsToDevicePixels = false;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth > 1.0 ? ActualWidth : TargetPillWidth;
            var h = ActualHeight > 1.0 ? ActualHeight : TargetPillHeight;
            _owner.RenderMark(dc, w, h);
        }
    }

    private sealed class TextLayer : FrameworkElement
    {
        private readonly MikuIntroView _owner;

        public TextLayer(MikuIntroView owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            SnapsToDevicePixels = false;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth > 1.0 ? ActualWidth : TargetPillWidth;
            var h = ActualHeight > 1.0 ? ActualHeight : TargetPillHeight;
            _owner.RenderText(dc, w, h);
        }
    }
}
