using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace IslandX.Rendering;

/// <summary>
/// 花譜 K01 · 绯樱星轨。双层花冠由中央绽放后左移，两颗星沿交叠轨道巡行。
/// 保留艺人匹配、文字交接和 H1 展开节拍。
/// </summary>
internal sealed class KafIntroView : Grid
{
    internal const double TargetPillWidth = 212.0;
    internal const double TargetPillHeight = 58.0;

    internal const int PetalCount = 5;
    internal const double PetalStaggerSeconds = 0.12;
    internal const double PetalDurationSeconds = 0.70;
    internal const double FlowerSpinDurationSeconds = 2.60;
    internal const double CoreStartSeconds = 0.90;
    internal const double CoreDurationSeconds = 0.40;
    internal const double TextStartSeconds = 1.10;
    internal const double TextDurationSeconds = 0.80;
    internal const double TextEndSeconds = TextStartSeconds + TextDurationSeconds;       // 1.90s
    internal const double HoldAfterTextSeconds = 1.50;
    internal const double HandoffStartSeconds = TextEndSeconds + HoldAfterTextSeconds;   // 3.40s
    internal const double HandoffDurationSeconds = 0.48;
    internal const double TotalDurationSeconds = HandoffStartSeconds + HandoffDurationSeconds; // 3.88s

    private const double FlowerRadius = 22.0;
    private const double CoreRadius = 2.6;
    private const double NameGapFromFlowerCenter = 33.0;
    private const double LatinGapAfterName = 14.0;
    private const double NameFontSize = 20.0;
    private const double NameLetterSpacing = 4.0;
    private const double NameBaselineOffset = 5.0;
    private const double LatinFontSize = 12.0;
    private const double LatinLetterSpacing = 4.0;
    internal const double LatinBaselineOffset = 4.0;
    private const double TextEnterOffsetX = -10.0;
    private const double TextEnterBlurRadius = 6.0;

    private static readonly Color DarkNameColor = Color.FromRgb(0xFF, 0xFF, 0xFF);
    private static readonly Color DarkLatinColor = Color.FromRgb(0xFF, 0xAF, 0xD4);

    private static readonly Color LightNameColor = Color.FromRgb(0x1D, 0x1D, 0x1F);
    private static readonly Color LightLatinColor = Color.FromRgb(0xBD, 0x28, 0x69);

    private static readonly Typeface NameTypeface = new(
        new FontFamily("Yu Mincho, Hiragino Mincho ProN, Noto Serif JP, BIZ UDPMincho, MS PMincho, Songti SC, STSong, SimSun, PMingLiU, Georgia"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    private static readonly Typeface LatinTypeface = new(
        new FontFamily("Georgia, Times New Roman, serif"),
        FontStyles.Normal,
        FontWeights.Light,
        FontStretches.Normal);

    internal readonly record struct FrameState(
        double Petal0Scale,
        double Petal1Scale,
        double Petal2Scale,
        double Petal3Scale,
        double Petal4Scale,
        double Petal0Opacity,
        double Petal1Opacity,
        double Petal2Opacity,
        double Petal3Opacity,
        double Petal4Opacity,
        double FlowerRotationDeg,
        double CoreOpacity,
        double TextOpacity,
        double TextOffsetX,
        double TextBlurRadius,
        double LogoAlpha,
        double LogoScale,
        double MediaInOpacity,
        bool InHandoff,
        bool Completed)
    {
        internal double GetPetalScale(int index) => index switch
        {
            0 => Petal0Scale,
            1 => Petal1Scale,
            2 => Petal2Scale,
            3 => Petal3Scale,
            4 => Petal4Scale,
            _ => 0.0,
        };

        internal double GetPetalOpacity(int index) => index switch
        {
            0 => Petal0Opacity,
            1 => Petal1Opacity,
            2 => Petal2Opacity,
            3 => Petal3Opacity,
            4 => Petal4Opacity,
            _ => 0.0,
        };
    }

    private readonly FlowerLayer _flowerLayer;
    private readonly TextLayer _textLayer;
    private readonly TranslateTransform _textTranslate = new();
    private readonly ScaleTransform _handoffScale = new(1.0, 1.0);
    private readonly BlurEffect _textBlur = new() { RenderingBias = RenderingBias.Performance };

    private double _elapsedSeconds = -1.0;
    private double _lightAmount;
    private double _pixelsPerDip = 1.0;
    private bool _disableBlur;
    private FrameState _frame;

    private FormattedText[]? _nameGlyphs;
    private FormattedText[]? _latinGlyphs;
    private double _nameTotalWidth;
    private double _latinTotalWidth;
    private double _cachedTextLight = -1.0;
    private double _cachedTextPpd = -1.0;

    internal double ElapsedSecondsForTest => _elapsedSeconds;
    internal FrameState CurrentFrameForTest => _frame;
    internal double FlowerRotationDegForTest => _frame.FlowerRotationDeg;
    internal double CoreOpacityForTest => _frame.CoreOpacity;
    internal double TextOpacityForTest => _frame.TextOpacity;
    internal double TextBlurRadiusForTest => _frame.TextBlurRadius;
    internal double LogoAlphaForTest => _frame.LogoAlpha;
    internal double MediaInOpacityForTest => _frame.MediaInOpacity;

    public KafIntroView()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _handoffScale;

        _flowerLayer = new FlowerLayer(this);
        _textLayer = new TextLayer(this)
        {
            RenderTransform = _textTranslate,
            Opacity = 0.0,
        };

        Children.Add(_flowerLayer);
        Children.Add(_textLayer);
    }

    /// <summary>
    /// 判定当前媒体曲目是否属于花譜（KAF），覆盖中文（花谱/花譜）、英文（KAF/ＫＡＦ）、日文（花譜/かふ/カフ）。
    /// </summary>
    internal static bool IsKafTrack(string? title, string? subtitle)
        => ContainsKafToken(subtitle, isArtistField: true) || ContainsKafToken(title, isArtistField: false);

    /// <summary>
    /// 检查指定文本中是否包含花譜（KAF）的有效标识；
    /// 假名「かふ/カフ」与英文「KAF」严格执行词边界校验，避免误伤「カフェ」「カフカ」「かふん」「KAFU」「Kafka」等词；
    /// 标题中的中文「花谱/花譜」额外排除紧邻前置汉字（如「百花谱」「梅花谱」）。
    /// </summary>
    internal static bool ContainsKafToken(string? text, bool isArtistField)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var span = text.AsSpan();
        if (ContainsKanjiName(span, "花譜", allowLeadingCjk: isArtistField)
            || ContainsKanjiName(span, "花谱", allowLeadingCjk: isArtistField))
        {
            return true;
        }

        if (ContainsBoundedKana(span, "かふ") || ContainsBoundedKana(span, "カフ"))
        {
            return true;
        }

        return ContainsAsciiWord(span, "kaf");
    }

    /// <summary>
    /// 生成单曲去重键，与 AlanWalkerIntroView 保持一致：同曲目艺人串补充不会重复触发。
    /// </summary>
    internal static string BuildTrackDedupKey(string? title, string? subtitle)
        => AlanWalkerIntroView.BuildTrackDedupKey(title, subtitle);

    /// <summary>
    /// 纯函数时间轴求值：外层花瓣绽放、回旋、文字与停留交接节拍。
    /// </summary>
    internal static FrameState EvaluateFrame(double elapsedSeconds)
    {
        var t = double.IsFinite(elapsedSeconds) ? Math.Max(0.0, elapsedSeconds) : 0.0;

        EvalPetal(t, 0, out var s0, out var o0);
        EvalPetal(t, 1, out var s1, out var o1);
        EvalPetal(t, 2, out var s2, out var o2);
        EvalPetal(t, 3, out var s3, out var o3);
        EvalPetal(t, 4, out var s4, out var o4);

        var spinU = InvLerp(0.0, FlowerSpinDurationSeconds, t);
        var spinEase = CubicBezier(spinU, 0.2, 0.7, 0.2, 1.0);
        var flowerRot = -60.0 * (1.0 - spinEase);

        var coreU = InvLerp(CoreStartSeconds, CoreStartSeconds + CoreDurationSeconds, t);
        var coreOpacity = t < CoreStartSeconds ? 0.0 : CubicBezier(coreU, 0.25, 0.1, 0.25, 1.0);

        var textU = InvLerp(TextStartSeconds, TextEndSeconds, t);
        var textEase = t < TextStartSeconds ? 0.0 : CubicBezier(textU, 0.2, 0.8, 0.2, 1.0);
        var textOpacity = Math.Clamp(textEase, 0.0, 1.0);
        var textOffsetX = TextEnterOffsetX * (1.0 - textEase);
        var textBlur = t < TextStartSeconds || textEase >= 0.999 ? 0.0 : TextEnterBlurRadius * (1.0 - textEase);

        var handoffP = InvLerp(HandoffStartSeconds, TotalDurationSeconds, t);
        var logoAlpha = 1.0 - SmoothStep(0.0, 0.56, handoffP);
        var logoScale = Lerp(1.0, 0.92, SmoothStep(0.0, 0.60, handoffP));
        var mediaIn = SmoothStep(0.36, 0.92, handoffP);

        return new FrameState(
            Petal0Scale: s0,
            Petal1Scale: s1,
            Petal2Scale: s2,
            Petal3Scale: s3,
            Petal4Scale: s4,
            Petal0Opacity: o0,
            Petal1Opacity: o1,
            Petal2Opacity: o2,
            Petal3Opacity: o3,
            Petal4Opacity: o4,
            FlowerRotationDeg: flowerRot,
            CoreOpacity: Math.Clamp(coreOpacity, 0.0, 1.0),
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

        var needsGlyphRebuild = wasUninitialized || _nameGlyphs is null || lightChanged || ppdChanged;
        if (needsGlyphRebuild)
        {
            EnsureGlyphCache();
            _textLayer.InvalidateVisual();
        }

        if (wasUninitialized || timeChanged || lightChanged || ppdChanged)
            _flowerLayer.InvalidateVisual();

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
        _flowerLayer.InvalidateVisual();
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
        if (_nameGlyphs is not null
            && _latinGlyphs is not null
            && Math.Abs(_cachedTextLight - _lightAmount) < 0.004
            && Math.Abs(_cachedTextPpd - _pixelsPerDip) < 0.01)
        {
            return;
        }

        var nameBrush = new SolidColorBrush(LerpColor(DarkNameColor, LightNameColor, _lightAmount));
        nameBrush.Freeze();
        var latinBrush = new SolidColorBrush(LerpColor(DarkLatinColor, LightLatinColor, _lightAmount));
        latinBrush.Freeze();

        _nameGlyphs = BuildGlyphs("花譜", NameTypeface, NameFontSize, nameBrush, NameLetterSpacing, _pixelsPerDip, out _nameTotalWidth);
        _latinGlyphs = BuildGlyphs("KAF", LatinTypeface, LatinFontSize, latinBrush, LatinLetterSpacing, _pixelsPerDip, out _latinTotalWidth);
        _cachedTextLight = _lightAmount;
        _cachedTextPpd = _pixelsPerDip;
    }

    private void ComputeLayout(double width, double height, out double flowerCx, out double flowerCy, out double nameStartX, out double latinStartX)
    {
        EnsureGlyphCache();
        var latinStartRel = NameGapFromFlowerCenter + _nameTotalWidth + LatinGapAfterName;
        var totalVisualWidth = FlowerRadius + latinStartRel + _latinTotalWidth;
        var leftEdgeX = (width - totalVisualWidth) * 0.5;

        flowerCx = leftEdgeX + FlowerRadius;
        flowerCy = height * 0.5;
        nameStartX = flowerCx + NameGapFromFlowerCenter;
        latinStartX = flowerCx + latinStartRel;
    }

    internal (double LeftLocal, double RightLocal) GetLockupLocalHorizontalBounds(double pixelsPerDip)
    {
        var validPpd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0.0 ? pixelsPerDip : 1.0;
        if (Math.Abs(validPpd - _pixelsPerDip) >= 0.01)
            _pixelsPerDip = validPpd;
        EnsureGlyphCache();
        var latinStartRel = NameGapFromFlowerCenter + _nameTotalWidth + LatinGapAfterName;
        var totalVisualWidth = FlowerRadius + latinStartRel + _latinTotalWidth;
        var half = totalVisualWidth * 0.5;
        return (-half, half);
    }

    private void RenderFlower(DrawingContext dc, double width, double height)
    {
        if (_frame.LogoAlpha <= 0.004) return;
        ComputeLayout(width, height, out var cx, out var cy, out _, out _);
        var p = CubicBezier(InvLerp(.26, 1.35, _elapsedSeconds), .32, .72, 0, 1);
        ArtistMarks.DrawField(dc, width, height, _elapsedSeconds, _lightAmount, sakura: true);
        ArtistMarks.DrawKaf(dc, Lerp(width * .5, cx, p), cy, _elapsedSeconds, _lightAmount, _frame);
    }

    private void RenderText(DrawingContext dc, double width, double height)
    {
        ComputeLayout(width, height, out _, out var flowerCy, out var nameStartX, out var latinStartX);
        if (_nameGlyphs is null || _latinGlyphs is null) return;

        DrawSpacedGlyphs(dc, _nameGlyphs, nameStartX, flowerCy + NameBaselineOffset, NameLetterSpacing);
        DrawSpacedGlyphs(dc, _latinGlyphs, latinStartX, flowerCy + LatinBaselineOffset, LatinLetterSpacing);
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

    private static void EvalPetal(double t, int index, out double scale, out double normalizedOpacity)
    {
        var start = index * PetalStaggerSeconds;
        if (t < start)
        {
            scale = 0.2;
            normalizedOpacity = 0.0;
            return;
        }

        var u = InvLerp(start, start + PetalDurationSeconds, t);
        var eased = CubicBezier(u, 0.3, 1.4, 0.5, 1.0);
        scale = 0.2 + (0.8 * eased);
        normalizedOpacity = Math.Clamp(eased, 0.0, 1.0);
    }

    private static bool ContainsKanjiName(ReadOnlySpan<char> span, string needle, bool allowLeadingCjk)
    {
        var searchFrom = 0;
        while (searchFrom <= span.Length - needle.Length)
        {
            var idx = span[searchFrom..].IndexOf(needle, StringComparison.Ordinal);
            if (idx < 0) break;
            var absIdx = searchFrom + idx;
            if (allowLeadingCjk || absIdx == 0 || !IsCjkIdeograph(span[absIdx - 1]))
                return true;
            searchFrom = absIdx + 1;
        }

        return false;
    }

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

    private static bool ContainsAsciiWord(ReadOnlySpan<char> span, string lowerNeedle)
    {
        var len = lowerNeedle.Length;
        for (var i = 0; i <= span.Length - len; i++)
        {
            var matched = true;
            for (var j = 0; j < len; j++)
            {
                if (NormalizeLowerLatin(span[i + j]) != lowerNeedle[j])
                {
                    matched = false;
                    break;
                }
            }

            if (!matched) continue;

            var endIdx = i + len;
            var leftOk = i == 0 || !IsLatinOrDigit(span[i - 1]);
            var rightOk = endIdx == span.Length || !IsLatinOrDigit(span[endIdx]);
            if (leftOk && rightOk) return true;
        }

        return false;
    }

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
        // 平假名
        if (ch >= '\u3041' && ch <= '\u309F') return true;
        // 片假名（排除中点「・」\u30FB 与双连字符「゠」\u30A0，保留长音「ー」\u30FC）
        if (ch >= '\u30A1' && ch <= '\u30FA') return true;
        if (ch >= '\u30FC' && ch <= '\u30FF') return true;
        if (ch >= '\u31F0' && ch <= '\u31FF') return true;
        // 半角片假名（排除半角中点 \uFF65）
        if (ch >= '\uFF66' && ch <= '\uFF9F') return true;
        return false;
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

    private static double InvLerp(double a, double b, double v)
        => Math.Clamp((v - a) / (b - a), 0.0, 1.0);

    private static double Lerp(double a, double b, double t)
        => a + ((b - a) * t);

    private static double SmoothStep(double a, double b, double x)
    {
        var t = InvLerp(a, b, x);
        return t * t * (3.0 - (2.0 * t));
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

    private sealed class FlowerLayer : FrameworkElement
    {
        private readonly KafIntroView _owner;

        public FlowerLayer(KafIntroView owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            SnapsToDevicePixels = false;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth > 1.0 ? ActualWidth : TargetPillWidth;
            var h = ActualHeight > 1.0 ? ActualHeight : TargetPillHeight;
            _owner.RenderFlower(dc, w, h);
        }
    }

    private sealed class TextLayer : FrameworkElement
    {
        private readonly KafIntroView _owner;

        public TextLayer(KafIntroView owner)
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
