using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace IslandX.Rendering;

/// <summary>
/// 初音未来（Hatsune Miku）专属开场动效（H2 · 星环零一 / Celestial 01）：
/// 以高级制表盘美学诠释 CV01 —— 48 道发丝微刻度顺时针点亮、冰青月弧巡游归位、
/// 环心浮现纤细衬线「01」并缀以 2 点位单颗山茶玫红宝石点，右侧明朝体「初音ミク」与
/// 轻体宽距「HATSUNE MIKU」柔和去模糊滑入，定格片刻后温润淡出并无缝交接至歌名胶囊。
/// 全程支持深浅岛面连续插值自适应；完播或隐藏后由主循环摘除，保持空闲 0% CPU。
/// </summary>
internal sealed class MikuIntroView : Grid
{
    internal const double TargetPillWidth = 236.0;
    internal const double TargetPillHeight = 58.0;

    internal const int TickCount = 48;
    internal const double DialDurationSeconds = 1.15;
    internal const double ArcStartSeconds = 0.15;
    internal const double ArcEndSeconds = 1.45;
    internal const double NumStartSeconds = 0.55;
    internal const double NumEndSeconds = 1.35;
    internal const double JewelStartSeconds = 1.05;
    internal const double JewelEndSeconds = 1.55;
    internal const double TextStartSeconds = 0.90;
    internal const double TextEndSeconds = 1.70;
    internal const double HandoffStartSeconds = 3.10;
    internal const double HandoffDurationSeconds = 0.48;
    internal const double TotalDurationSeconds = HandoffStartSeconds + HandoffDurationSeconds; // 3.58s

    private const double DialOuterRadius = 20.5;
    private const double DialMajorInnerRadius = 17.4;
    private const double DialMinorInnerRadius = 18.9;
    private const double ArcRadius = 15.2;
    private const double JewelAngleRad = -Math.PI * 0.25;
    private const double JewelBaseRadius = 1.7;
    private const double TextGapFromDialCenter = 34.0;
    private const double MainFontSize = 16.5;
    private const double MainLetterSpacing = 2.8;
    private const double SubFontSize = 8.5;
    private const double SubLetterSpacing = 3.4;
    private const double DialNumFontSize = 13.5;
    private const double TextEnterOffsetX = -9.0;
    private const double TextEnterBlurRadius = 5.0;

    private static readonly Color DarkJadeHi = Color.FromRgb(0xD6, 0xFF, 0xF9);
    private static readonly Color DarkJade = Color.FromRgb(0x49, 0xD4, 0xC9);
    private static readonly Color DarkRose = Color.FromRgb(0xF0, 0x64, 0x98);
    private static readonly Color DarkInk = Color.FromRgb(0xF7, 0xFA, 0xFA);
    private static readonly Color DarkSub = Color.FromArgb(0x94, 0xF0, 0xFA, 0xF9);

    private static readonly Color LightJadeHi = Color.FromRgb(0x64, 0xD5, 0xCA);
    private static readonly Color LightJade = Color.FromRgb(0x19, 0x96, 0x8E);
    private static readonly Color LightRose = Color.FromRgb(0xC9, 0x3E, 0x74);
    private static readonly Color LightInk = Color.FromRgb(0x18, 0x19, 0x1B);
    private static readonly Color LightSub = Color.FromArgb(0x85, 0x18, 0x19, 0x1B);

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

    private static readonly Typeface DialNumTypeface = new(
        new FontFamily("Georgia, Yu Mincho, Songti SC, STSong"),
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
        double DialProgress,
        double ArcProgress,
        double NumProgress,
        double JewelProgress,
        double TextOpacity,
        double TextOffsetX,
        double TextBlurRadius,
        double LogoAlpha,
        double LogoScale,
        double MediaInOpacity,
        bool InHandoff,
        bool Completed);

    private readonly DialLayer _dialLayer;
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
    private FormattedText? _dialZeroGlyph;
    private FormattedText? _dialOneGlyph;
    private double _mainTotalWidth;
    private double _subTotalWidth;
    private double _cachedLight = -1.0;
    private double _cachedPpd = -1.0;

    internal double ElapsedSecondsForTest => _elapsedSeconds;
    internal FrameState CurrentFrameForTest => _frame;
    internal double DialProgressForTest => _frame.DialProgress;
    internal double ArcProgressForTest => _frame.ArcProgress;
    internal double NumProgressForTest => _frame.NumProgress;
    internal double JewelProgressForTest => _frame.JewelProgress;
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

        _dialLayer = new DialLayer(this);
        _textLayer = new TextLayer(this)
        {
            RenderTransform = _textTranslate,
            Opacity = 0.0,
        };

        Children.Add(_dialLayer);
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
    /// 纯函数时间轴求值：严格对照 H2「星环零一（Celestial 01）」表盘刻度、月弧、01、红宝石点与文字曲线。
    /// </summary>
    internal static FrameState EvaluateFrame(double elapsedSeconds)
    {
        var t = double.IsFinite(elapsedSeconds) ? Math.Max(0.0, elapsedSeconds) : 0.0;

        var dialP = EaseOutQuart(InvLerp(0.0, DialDurationSeconds, t));
        var arcP = EaseInOutCubic(InvLerp(ArcStartSeconds, ArcEndSeconds, t));
        var numP = t < NumStartSeconds
            ? 0.0
            : CubicBezier(InvLerp(NumStartSeconds, NumEndSeconds, t), 0.2, 0.85, 0.2, 1.0);
        var jewelP = t < JewelStartSeconds
            ? 0.0
            : CubicBezier(InvLerp(JewelStartSeconds, JewelEndSeconds, t), 0.3, 1.4, 0.5, 1.0);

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
            DialProgress: dialP,
            ArcProgress: arcP,
            NumProgress: Math.Clamp(numP, 0.0, 1.0),
            JewelProgress: Math.Max(0.0, jewelP),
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

        var prevFrame = _frame;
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

        var dialChanged = wasUninitialized
            || lightChanged
            || ppdChanged
            || Math.Abs(_frame.DialProgress - prevFrame.DialProgress) > 1e-4
            || Math.Abs(_frame.ArcProgress - prevFrame.ArcProgress) > 1e-4
            || Math.Abs(_frame.NumProgress - prevFrame.NumProgress) > 1e-4
            || Math.Abs(_frame.JewelProgress - prevFrame.JewelProgress) > 1e-4;

        if (dialChanged)
            _dialLayer.InvalidateVisual();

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
        _dialLayer.InvalidateVisual();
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
            && _dialZeroGlyph is not null
            && _dialOneGlyph is not null
            && Math.Abs(_cachedLight - _lightAmount) < 0.004
            && Math.Abs(_cachedPpd - _pixelsPerDip) < 0.01)
        {
            return;
        }

        var inkBrush = FrozenBrush(LerpColor(DarkInk, LightInk, _lightAmount));
        var subBrush = FrozenBrush(LerpColor(DarkSub, LightSub, _lightAmount));
        var jadeBrush = FrozenBrush(LerpColor(DarkJade, LightJade, _lightAmount));

        _mainGlyphs = BuildGlyphs("初音ミク", MainTypeface, MainFontSize, inkBrush, MainLetterSpacing, _pixelsPerDip, out _mainTotalWidth);
        _subGlyphs = BuildGlyphs("HATSUNE MIKU", SubTypeface, SubFontSize, subBrush, SubLetterSpacing, _pixelsPerDip, out _subTotalWidth);

        _dialZeroGlyph = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, DialNumTypeface, DialNumFontSize, jadeBrush, _pixelsPerDip);
        _dialOneGlyph = new FormattedText("1", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, DialNumTypeface, DialNumFontSize, inkBrush, _pixelsPerDip);

        _cachedLight = _lightAmount;
        _cachedPpd = _pixelsPerDip;
    }

    private void ComputeLayout(double width, double height, out double dialCx, out double dialCy, out double textStartX)
    {
        EnsureGlyphCache();
        var textBlockW = Math.Max(_mainTotalWidth, _subTotalWidth);
        var totalVisualW = DialOuterRadius + TextGapFromDialCenter + textBlockW;
        var leftEdgeX = (width - totalVisualW) * 0.5;

        dialCx = leftEdgeX + DialOuterRadius;
        dialCy = height * 0.5;
        textStartX = dialCx + TextGapFromDialCenter;
    }

    internal (double LeftLocal, double RightLocal) GetLockupLocalHorizontalBounds(double pixelsPerDip)
    {
        var validPpd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0.0 ? pixelsPerDip : 1.0;
        if (Math.Abs(validPpd - _pixelsPerDip) >= 0.01)
            _pixelsPerDip = validPpd;
        EnsureGlyphCache();
        var textBlockW = Math.Max(_mainTotalWidth, _subTotalWidth);
        var totalVisualW = DialOuterRadius + TextGapFromDialCenter + textBlockW;
        var half = totalVisualW * 0.5;
        return (-half, half);
    }

    private void RenderDial(DrawingContext dc, double width, double height)
    {
        var f = _frame;
        if (f.LogoAlpha <= 0.004) return;

        ComputeLayout(width, height, out var cx, out var cy, out _);

        var jadeHi = LerpColor(DarkJadeHi, LightJadeHi, _lightAmount);
        var jade = LerpColor(DarkJade, LightJade, _lightAmount);
        var rose = LerpColor(DarkRose, LightRose, _lightAmount);

        dc.PushTransform(new TranslateTransform(cx, cy));

        // 1. 柔和表盘青瓷大气晕光
        if (f.DialProgress > 0.005)
        {
            var halo = new RadialGradientBrush(WithAlpha(jade, 0.14 * f.DialProgress), Color.FromArgb(0, jade.R, jade.G, jade.B));
            halo.Freeze();
            dc.DrawEllipse(halo, null, new Point(0, 0), 27.0, 27.0);
        }

        // 2. 48 道精密制表发丝刻度顺时针逐段点亮
        var t = Math.Max(0.0, _elapsedSeconds);
        for (var i = 0; i < TickCount; i++)
        {
            var start = (i / (double)TickCount) * 0.75;
            var lit = InvLerp(start, start + 0.18, t);
            if (lit <= 0.01) continue;

            var angle = (-Math.PI * 0.5) + ((i / (double)TickCount) * Math.PI * 2.0);
            var isMajor = (i % 12) == 0;
            var rIn = isMajor ? DialMajorInnerRadius : DialMinorInnerRadius;
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);
            var tickColor = isMajor ? jadeHi : jade;
            var tickAlpha = lit * (isMajor ? 0.84 : 0.36);

            var pen = new Pen(FrozenBrush(WithAlpha(tickColor, tickAlpha)), isMajor ? 0.95 : 0.60)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            };
            pen.Freeze();
            dc.DrawLine(pen, new Point(cos * rIn, sin * rIn), new Point(cos * DialOuterRadius, sin * DialOuterRadius));
        }

        // 3. 冰青月弧顺时针巡游归位（弧长 1.38π，线性渐隐）
        if (f.ArcProgress > 0.01)
        {
            var startRad = (-Math.PI * 0.72) + ((1.0 - f.ArcProgress) * 0.5);
            var sweepRad = Math.PI * 1.38 * f.ArcProgress;
            var arcGeo = BuildArcGeometry(ArcRadius, startRad, sweepRad);

            var arcBrush = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(jadeHi, 0.0),
                    new(jade, 0.62),
                    new(Color.FromArgb(0, jade.R, jade.G, jade.B), 1.0),
                },
                new Point(0.0, 0.0),
                new Point(1.0, 1.0));
            arcBrush.Freeze();

            var arcPen = new Pen(arcBrush, 1.25)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            };
            arcPen.Freeze();
            dc.DrawGeometry(null, arcPen, arcGeo);
        }

        // 4. 环心极细衬线「01」（0 为冰青，1 为主墨色）
        if (f.NumProgress > 0.005 && _dialZeroGlyph is not null && _dialOneGlyph is not null)
        {
            var scale = Lerp(0.90, 1.0, f.NumProgress);
            dc.PushOpacity(f.NumProgress);
            dc.PushTransform(new ScaleTransform(scale, scale));
            var zeroW = _dialZeroGlyph.WidthIncludingTrailingWhitespace;
            var oneW = _dialOneGlyph.WidthIncludingTrailingWhitespace;
            const double numGap = 1.0;
            var totalNumW = zeroW + numGap + oneW;
            var startX = -totalNumW * 0.5;
            dc.DrawText(_dialZeroGlyph, new Point(startX, -_dialZeroGlyph.Height * 0.5 + 0.5));
            dc.DrawText(_dialOneGlyph, new Point(startX + zeroW + numGap, -_dialOneGlyph.Height * 0.5 + 0.5));
            dc.Pop();
            dc.Pop();
        }

        // 5. 2 点位单颗山茶玫红宝石轴承点（≤ 3% 点缀，画龙点睛）
        if (f.JewelProgress > 0.01)
        {
            var jx = Math.Cos(JewelAngleRad) * ArcRadius;
            var jy = Math.Sin(JewelAngleRad) * ArcRadius;
            var jClamped = Math.Clamp(f.JewelProgress, 0.0, 1.0);
            var jScale = Math.Clamp(f.JewelProgress, 0.0, 1.18);

            var roseHalo = new RadialGradientBrush(WithAlpha(rose, 0.45 * jClamped), Color.FromArgb(0, rose.R, rose.G, rose.B));
            roseHalo.Freeze();
            dc.DrawEllipse(roseHalo, null, new Point(jx, jy), 5.5, 5.5);

            var roseBrush = FrozenBrush(WithAlpha(rose, jClamped));
            dc.DrawEllipse(roseBrush, null, new Point(jx, jy), JewelBaseRadius * jScale, JewelBaseRadius * jScale);
        }

        dc.Pop();
    }

    private void RenderText(DrawingContext dc, double width, double height)
    {
        ComputeLayout(width, height, out _, out var dialCy, out var textStartX);
        if (_mainGlyphs is null || _subGlyphs is null) return;

        DrawSpacedGlyphs(dc, _mainGlyphs, textStartX, dialCy + 2.5, MainLetterSpacing);
        DrawSpacedGlyphs(dc, _subGlyphs, textStartX + 1.0, dialCy + 14.5, SubLetterSpacing);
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

    private static StreamGeometry BuildArcGeometry(double radius, double startRad, double sweepRad)
    {
        var endRad = startRad + sweepRad;
        var startPt = new Point(Math.Cos(startRad) * radius, Math.Sin(startRad) * radius);
        var endPt = new Point(Math.Cos(endRad) * radius, Math.Sin(endRad) * radius);

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
            ctx.ArcTo(
                endPt,
                new Size(radius, radius),
                rotationAngle: 0.0,
                isLargeArc: sweepRad > Math.PI,
                sweepDirection: SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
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

    private static Color WithAlpha(Color c, double alpha)
        => Color.FromArgb((byte)Math.Clamp(Math.Round(255.0 * alpha), 0, 255), c.R, c.G, c.B);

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

    private sealed class DialLayer : FrameworkElement
    {
        private readonly MikuIntroView _owner;

        public DialLayer(MikuIntroView owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            SnapsToDevicePixels = false;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth > 1.0 ? ActualWidth : TargetPillWidth;
            var h = ActualHeight > 1.0 ? ActualHeight : TargetPillHeight;
            _owner.RenderDial(dc, w, h);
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
