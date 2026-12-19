using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Shima.Rendering;

/// <summary>
/// Phigros 版《Rrhar'il》单曲专属五幕演出视图（位于 ContentHost 内，严格跟随岛体 G3 轮廓裁切）：
/// 1) 00:00–00:06.32：AT 17 开场判定线扫动 + Phigros 原版双滑键时钟；
/// 2) 00:06.32–00:08.47：Rrhar'il 逐字入场 + TEAM GRIMOIRE；
/// 3) 00:08.47–00:13.89：全程水平平行右滑展开纯文字 AT 17；
/// 4) 00:13.89–00:23.89：向下微展至 74px，左缘无框满高 10 秒动态视频（右缘透明羽化）+ 右侧黑体发光「老师，我的作业会发光！」与平滑淡出；
/// 5) 02:10.105 敲钟「铛」起：居中展示黄色 φ 原图。
/// </summary>
internal sealed class RrharilShowView : FrameworkElement
{
    internal const double OpeningLineHalfLength = 600.0;

    private static readonly Typeface TitleTypeface = new(new FontFamily("Georgia, Times New Roman"), FontStyles.Italic, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface SubtitleTypeface = new(new FontFamily("Segoe UI, Arial"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface AtTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei, Arial"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly string[] TitleChars = ["R", "r", "h", "a", "r", "'", "i", "l"];

    private static readonly LinearGradientBrush PearlTextBrush = BuildPearlTextBrush();
    private static readonly SolidColorBrush GlowHazeBrush = FrozenBrush(Color.FromArgb(0x96, 0xFF, 0xB9, 0x45));
    private static readonly SolidColorBrush PhiBgBrush = FrozenBrush(Color.FromRgb(0x3E, 0x3D, 0x36));
    private static readonly RadialGradientBrush PhraseDarkMist = MakeRadial(Color.FromArgb(0xB4, 0x23, 0x0F, 0x24));
    private static readonly RadialGradientBrush PhraseAmberGlow = MakeRadial(Color.FromArgb(0xC2, 0xF5, 0x96, 0x50));
    private static readonly RadialGradientBrush PhrasePinkGlow = MakeRadial(Color.FromArgb(0x8E, 0xD7, 0x58, 0x8F));
    private static readonly RadialGradientBrush PhraseCoralGlow = MakeRadial(Color.FromArgb(0x8C, 0xFF, 0x86, 0x59));
    private static readonly RadialGradientBrush FlickGlowDark = MakeRadial(Color.FromArgb(0x36, 0xFF, 0x71, 0x93));
    private static readonly RadialGradientBrush FlickGlowLight = MakeRadial(Color.FromArgb(0x33, 0xE5, 0x68, 0x92));
    private static readonly RadialGradientBrush HandOffGlowDark = MakeRadial(Color.FromArgb(0x8E, 0xFF, 0xBD, 0x75));
    private static readonly RadialGradientBrush HandOffGlowLight = MakeRadial(Color.FromArgb(0x88, 0xFF, 0xC1, 0x70));

    private RrharilFrameState _frame;
    private double _lightSurface;
    private double _pixelsPerDip = 1.0;
    private ImageSource? _fallbackArtwork;

    public RrharilShowView()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    internal void UpdateState(RrharilFrameState frame, double lightSurface, double pixelsPerDip, ImageSource? artwork)
    {
        var light = double.IsFinite(lightSurface) ? Math.Clamp(lightSurface, 0.0, 1.0) : 0.0;
        var ppd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1.0;
        _frame = frame;
        _lightSurface = light;
        _pixelsPerDip = ppd;
        _fallbackArtwork = artwork;
        InvalidateVisual();
    }

    internal void Reset()
    {
        _frame = default;
        _fallbackArtwork = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_frame.IsOverrideActive) return;

        var cx = ActualWidth * 0.5;
        var cy = ActualHeight * 0.5;
        var dark = _lightSurface < 0.5;

        dc.PushTransform(new TranslateTransform(cx, cy));

        switch (_frame.Phase)
        {
            case RrharilPhase.Clock:
                RenderOpeningLinesAndFlicks(dc, _frame.SongSeconds, dark);
                RenderClockToTitleFlash(dc, _frame.SongSeconds, dark);
                break;

            case RrharilPhase.Title:
            case RrharilPhase.At:
                RenderClockToTitleFlash(dc, _frame.SongSeconds, dark);
                RenderTitleAndAt(dc, _frame, dark);
                break;

            case RrharilPhase.Phrase:
                RenderPhraseStage(dc, _frame, dark);
                break;

            case RrharilPhase.Phi:
                RenderPhiStage(dc, _frame);
                break;
        }

        dc.Pop();
    }

    private static void RenderClockToTitleFlash(DrawingContext dc, double t, bool dark)
    {
        var delta = t - RrharilChoreography.ClockEndSeconds;
        if (delta <= -0.22 || delta >= 0.33) return;
        var flash = RrharilTrackMatcher.Rise(delta, -0.22, -0.018) * (1.0 - RrharilTrackMatcher.Rise(delta, 0.015, 0.33));
        if (flash <= 0.005) return;

        dc.PushOpacity(flash);
        var gold = GoldColor(dark);
        var pink = PinkColor(dark);
        DrawHorizontalStreak(dc, 161, 1.4, gold);
        DrawHorizontalStreak(dc, 99, 0.8, pink);
        dc.DrawEllipse(dark ? HandOffGlowDark : HandOffGlowLight, null, new Point(0, 0), 26, 26);
        DrawFourPointStar(dc, 0, 0, 7.0 * flash, gold, delta * 115.0);
        dc.Pop();
    }

    private static void RenderOpeningLinesAndFlicks(DrawingContext dc, double t, bool dark)
    {
        var ticks = t / RrharilChoreography.TickUnitSeconds;
        var linesAlpha = 1.0 - RrharilTrackMatcher.Rise(ticks, 608.0, 640.0);
        if (linesAlpha > 0.005)
        {
            var gold = GoldColor(dark);
            var pink = PinkColor(dark);
            dc.PushOpacity(linesAlpha);
            for (var i = 0; i < RrharilChoreography.OpeningLines.Length; i++)
            {
                var ln = RrharilChoreography.OpeningLines[i];
                var op = RrharilTrackMatcher.Clamp01(RrharilTrackMatcher.SampleScalar(ln.Opacity, ticks));
                if (op <= 0.02) continue;

                var (mx, my) = RrharilTrackMatcher.SampleMove(ln.Move, ticks);
                var rotDeg = -RrharilTrackMatcher.SampleScalar(ln.Rotate, ticks);
                var px = (mx - 0.5) * 320.0;
                var py = (0.5 - my) * 64.0;
                var tone = i is 2 or 4 ? pink : gold;

                dc.PushOpacity(op * 0.82);
                dc.PushTransform(new TranslateTransform(px, py));
                dc.PushTransform(new RotateTransform(rotDeg));
                var pen = new Pen(FrozenBrush(tone), i is 2 or 4 ? 1.35 : 0.9);
                pen.Freeze();
                dc.DrawLine(pen, new Point(-OpeningLineHalfLength, 0), new Point(OpeningLineHalfLength, 0));
                dc.Pop();
                dc.Pop();
                dc.Pop();
            }
            dc.Pop();
        }

        // Phigros Origin 两枚滑键组成时钟指针（判定线 11 & 12）
        if (ticks < 128.0 || ticks >= 640.0) return;
        var hands = RrharilChoreography.ClockHands;
        var (hx, hy) = RrharilTrackMatcher.SampleMove(hands[0].Move, ticks);
        var cx = (hx - 0.5) * 304.0;
        var cy = (0.5 - hy) * 102.0;

        var sprite = RrharilAssets.GetFlickSprite();
        var fw = 30.0;
        var fh = sprite is not null && sprite.PixelWidth > 0
            ? fw * sprite.PixelHeight / sprite.PixelWidth
            : fw * (200.0 / 989.0);

        dc.PushTransform(new TranslateTransform(cx, cy));
        dc.PushTransform(new ScaleTransform(1.37, 1.37));
        dc.DrawEllipse(dark ? FlickGlowDark : FlickGlowLight, null, new Point(0, 0), 30, 30);

        for (var i = 0; i < hands.Length; i++)
        {
            var angleDeg = -RrharilTrackMatcher.SampleScalar(hands[i].Rotate, ticks);
            var dx = hands[i].PositionOffset * 9.5;
            dc.PushTransform(new RotateTransform(angleDeg));
            dc.PushTransform(new TranslateTransform(dx, 0));

            if (sprite is not null)
            {
                // 浅色灵动岛下加柔和背影，确保原版白边与折箭清晰锐利
                var shadowBrush = FrozenBrush(dark ? Color.FromArgb(0x50, 0xFF, 0x4A, 0x7C) : Color.FromArgb(0x45, 0x5E, 0x1F, 0x3A));
                dc.DrawRoundedRectangle(shadowBrush, null, new Rect((-fw * 0.5) - 0.5, (-fh * 0.5) - 0.3, fw + 1.0, fh + 0.6), 2.0, 2.0);
                dc.DrawImage(sprite, new Rect(-fw * 0.5, -fh * 0.5, fw, fh));
            }
            else
            {
                dc.DrawRoundedRectangle(FrozenBrush(PinkColor(dark)), null, new Rect(-13, -1.8, 26, 3.6), 1.0, 1.0);
            }

            dc.Pop();
            dc.Pop();
        }

        dc.Pop();
        dc.Pop();
    }

    private void RenderTitleAndAt(DrawingContext dc, RrharilFrameState frame, bool dark)
    {
        var t = frame.SongSeconds;
        var u = t - RrharilChoreography.ClockEndSeconds;
        var fade = 1.0 - (0.36 * RrharilTrackMatcher.Rise(t, RrharilChoreography.AccentAtSeconds - 0.10, RrharilChoreography.AccentAtSeconds));
        if (fade <= 0.005) return;

        var ink = InkColor(dark);
        var gold = GoldColor(dark);
        var pink = PinkColor(dark);

        dc.PushOpacity(fade);

        // 1. 左侧歌名 + TEAM GRIMOIRE（共用 H1 曲线左移微缩至 0.86x）
        dc.PushTransform(new TranslateTransform(frame.TitleCenterX, 0));
        dc.PushTransform(new ScaleTransform(frame.TitleScale, frame.TitleScale));

        var formattedChars = new FormattedText[TitleChars.Length];
        var totalW = 0.0;
        var inkBrush = FrozenBrush(ink);
        var pinkGhostBrush = FrozenBrush(Color.FromArgb(0x8C, pink.R, pink.G, pink.B));
        for (var i = 0; i < TitleChars.Length; i++)
        {
            formattedChars[i] = new FormattedText(
                TitleChars[i], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                TitleTypeface, 31.0, inkBrush, _pixelsPerDip);
            totalW += formattedChars[i].WidthIncludingTrailingWhitespace;
        }

        var xx = -totalW * 0.5;
        for (var i = 0; i < TitleChars.Length; i++)
        {
            var ft = formattedChars[i];
            var w = ft.WidthIncludingTrailingWhitespace;
            var p = RrharilTrackMatcher.Out(u, 0.034 * i, 0.51 + (0.034 * i));
            if (p > 0.005)
            {
                var cxChar = xx + (w * 0.5) + (14.0 * (1.0 - p));
                var cyChar = -5.0 + ((i % 2 == 1 ? -1.0 : 1.0) * 20.0 * (1.0 - p));
                var sc = 0.82 + (0.18 * p);
                var rotDeg = (1.0 - p) * 19.0;

                dc.PushOpacity(p);
                dc.PushTransform(new TranslateTransform(cxChar, cyChar));
                dc.PushTransform(new RotateTransform(rotDeg));
                dc.PushTransform(new ScaleTransform(sc, sc));
                if (p < 0.98)
                {
                    var ghost = new FormattedText(TitleChars[i], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        TitleTypeface, 31.0, pinkGhostBrush, _pixelsPerDip);
                    dc.DrawText(ghost, new Point((-w * 0.5) - 3.0, (-ft.Height * 0.5) + 1.0));
                }
                dc.DrawText(ft, new Point(-w * 0.5, -ft.Height * 0.5));
                dc.Pop();
                dc.Pop();
                dc.Pop();
                dc.Pop();
            }
            xx += w;
        }

        // Subtitle: TEAM GRIMOIRE
        var subAlpha = RrharilTrackMatcher.Rise(u, 0.32, 0.83);
        if (subAlpha > 0.005)
        {
            dc.PushOpacity(subAlpha);
            var subFt = new FormattedText(
                "T E A M  G R I M O I R E", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                SubtitleTypeface, 6.8, FrozenBrush(gold), _pixelsPerDip);
            dc.DrawText(subFt, new Point(-subFt.Width * 0.5, 13.5 - (subFt.Height * 0.5)));
            var linePen = new Pen(FrozenBrush(gold), 0.55);
            linePen.Freeze();
            dc.DrawLine(linePen, new Point(-46, 13.5), new Point(-60, 13.5));
            dc.DrawLine(linePen, new Point(46, 13.5), new Point(60, 13.5));
            DrawFourPointStar(dc, -62, 13.5, 2.0, gold, 0);
            DrawFourPointStar(dc, 62, 13.5, 2.0, gold, 0);
            dc.Pop();
        }

        dc.Pop();
        dc.Pop();

        // 2. 扫光（u < 0.95s）
        if (u is >= 0.0 and < 0.95)
        {
            var gate = RrharilTrackMatcher.Mix(-103.0, 112.0, RrharilTrackMatcher.Out(u, 0.0, 0.95));
            var gleamAlpha = 0.52 * (1.0 - RrharilTrackMatcher.Rise(u, 0.4, 0.95));
            if (gleamAlpha > 0.005)
            {
                dc.PushOpacity(gleamAlpha);
                dc.PushTransform(new TranslateTransform(gate, 0));
                dc.PushTransform(new RotateTransform(16.0));
                DrawHorizontalStreak(dc, 20.0, 96.0, Colors.White);
                dc.Pop();
                dc.Pop();
                dc.Pop();
            }
        }

        // 3. 右侧纯文字 AT 17（无斜框/无星饰，经 16px 随动柔边羽化遮罩平滑滑出）
        if (frame.ExtendCurve > 0.005)
        {
            var atAlpha = RrharilTrackMatcher.Rise(frame.ExtendCurve, 0.0, 0.55);
            var atX = frame.AtLeftX + 36.0;
            var atFt = new FormattedText(
                "AT 17", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                AtTypeface, 18.5, inkBrush, _pixelsPerDip);

            var maskLeft = frame.RevealEdgeX;
            var maskRight = maskLeft + 16.0;
            var maskBrush = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(maskLeft, 0),
                EndPoint = new Point(maskRight, 0),
            };
            maskBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.0));
            maskBrush.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 1.0));
            maskBrush.Freeze();

            dc.PushOpacity(atAlpha);
            dc.PushOpacityMask(maskBrush);
            dc.DrawText(atFt, new Point(atX - (atFt.Width * 0.5), 0.5 - (atFt.Height * 0.5)));
            dc.Pop();
            dc.Pop();
        }

        dc.Pop();
    }

    private void RenderPhraseStage(DrawingContext dc, RrharilFrameState frame, bool dark)
    {
        var u = frame.PhraseAge;
        if (u < 0.0 || u >= RrharilChoreography.PhraseDurationSeconds) return;

        var w = frame.PillWidth;
        var h = frame.PillHeight;
        var impact = Math.Exp(-6.0 * u);
        var p = RrharilTrackMatcher.EvaluateBeatEnvelope(u);
        var enter = RrharilTrackMatcher.Out(u, 0.0, 0.18);
        var exit = RrharilTrackMatcher.Rise(u, 9.2, 10.0);
        var bgFade = 1.0 - RrharilTrackMatcher.Rise(u, 9.25, 10.0);
        var textFade = 1.0 - RrharilTrackMatcher.Rise(u, 9.12, 9.86);

        // 1. 深紫-暖金底幕（随 bgFade 柔和退去，无缝过渡回底层常规灵动岛）
        if (bgFade > 0.005)
        {
            var shade = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
            };
            shade.GradientStops.Add(new GradientStop(dark ? Color.FromRgb(0x15, 0x0E, 0x24) : Color.FromRgb(0x34, 0x1E, 0x49), 0.0));
            shade.GradientStops.Add(new GradientStop(dark ? Color.FromRgb(0x25, 0x14, 0x2B) : Color.FromRgb(0x40, 0x24, 0x39), 0.48));
            shade.GradientStops.Add(new GradientStop(dark ? Color.FromRgb(0x13, 0x0E, 0x25) : Color.FromRgb(0x32, 0x1F, 0x46), 1.0));
            shade.Freeze();

            dc.PushOpacity(bgFade);
            dc.DrawRectangle(shade, null, new Rect((-w * 0.5) - 10, (-h * 0.5) - 10, w + 20, h + 20));
            dc.Pop();
        }

        // 2. 左侧无框贴边 10 秒动态视频（右缘透明柔边羽化融入背景，末尾平滑缩回 28×28 封面）
        var artW = (RrharilTrackMatcher.Mix(28.0, h * 1.5, enter) * (1.0 - exit)) + (28.0 * exit);
        var artH = (RrharilTrackMatcher.Mix(28.0, h, enter) * (1.0 - exit)) + (28.0 * exit);
        var artR = (RrharilTrackMatcher.Mix(8.0, 0.0, enter) * (1.0 - exit)) + (8.0 * exit);
        var artX = (RrharilTrackMatcher.Mix((-w * 0.5) + 6.0, -w * 0.5, enter) * (1.0 - exit)) + (-149.0 * exit);
        var artY = -artH * 0.5;
        var artRect = new Rect(artX, artY, artW, artH);
        // u=0 重音当拍即以 0.55 高可见度直接呈现第 0 帧白闪爆发，随后 0.18s 内完全展开，避免前 0.3s 被封面遮挡造成滞后体感
        var blend = (0.55 + (0.45 * enter)) * (1.0 - exit);

        var hasClip = artR > 0.25;
        if (hasClip)
        {
            var clipGeo = new RectangleGeometry(artRect, artR, artR);
            clipGeo.Freeze();
            dc.PushClip(clipGeo);
        }

        if (_fallbackArtwork is not null && blend < 0.98)
        {
            dc.PushOpacity(1.0 - blend);
            dc.DrawImage(_fallbackArtwork, artRect);
            dc.Pop();
        }

        if (blend > 0.02)
        {
            var videoFrame = RrharilAssets.GetVideoFrameAt(u) ?? _fallbackArtwork;
            if (videoFrame is not null)
            {
                dc.PushOpacity(blend);
                dc.PushOpacityMask(RrharilAssets.GetRightFeatherMask());
                dc.DrawImage(videoFrame, artRect);
                dc.Pop();
                dc.Pop();
            }
        }

        if (hasClip) dc.Pop();

        // 3. 岛内暖光辉晕与文字背衬
        if (bgFade > 0.005)
        {
            var glowAlpha = Math.Clamp((0.24 + (0.14 * p) + (0.30 * impact)) * bgFade, 0.0, 1.0);
            dc.PushOpacity(glowAlpha);
            dc.DrawEllipse(PhraseAmberGlow, null, new Point(38, 0), 170, 44);
            dc.DrawEllipse(PhrasePinkGlow, null, new Point(-42, 0), 102, 42);
            dc.DrawEllipse(PhraseCoralGlow, null, new Point(104, 0), 96, 40);
            dc.Pop();

            dc.PushOpacity(0.70 * bgFade);
            dc.DrawEllipse(PhraseDarkMist, null, new Point(40, 0), 134, 21);
            dc.Pop();
        }

        // 4. 右侧 SimHei（微软自带黑体）「老师，我的作业会发光！」与平滑淡出
        if (textFade > 0.005)
        {
            var textX = (artX + (artW * 0.86) + (w * 0.5) - 12.0) * 0.5;
            var textScale = 0.86 * (1.0 + (0.07 * impact)) * (0.95 + (0.05 * textFade));
            var phraseGeo = RrharilAssets.GetPhraseGeometry();

            dc.PushOpacity(textFade);
            dc.PushTransform(new TranslateTransform(textX, 0));
            dc.PushTransform(new ScaleTransform(textScale, textScale));

            // 暖金辉光描边叠层（模拟发光外晕，零 BlurEffect 实时开销）
            var hazeAlpha = Math.Clamp(0.42 + (0.24 * p) + (0.20 * impact), 0.0, 1.0);
            dc.PushOpacity(hazeAlpha);
            var outerGlowPen = new Pen(GlowHazeBrush, 3.6) { LineJoin = PenLineJoin.Round };
            outerGlowPen.Freeze();
            dc.DrawGeometry(null, outerGlowPen, phraseGeo);
            var innerGlowPen = new Pen(FrozenBrush(Color.FromArgb(0xB8, 0xFF, 0xDF, 0x8A)), 1.6) { LineJoin = PenLineJoin.Round };
            innerGlowPen.Freeze();
            dc.DrawGeometry(null, innerGlowPen, phraseGeo);
            dc.Pop();

            // 珍珠白-暖金渐变本体字形
            dc.DrawGeometry(PearlTextBrush, null, phraseGeo);

            dc.Pop();
            dc.Pop();
            dc.Pop();
        }
    }

    private static void RenderPhiStage(DrawingContext dc, RrharilFrameState frame)
    {
        var u = Math.Max(0.0, frame.PhiAge);
        dc.DrawRectangle(PhiBgBrush, null, new Rect(-frame.PillWidth * 0.55, -frame.PillHeight * 0.55, frame.PillWidth * 1.1, frame.PillHeight * 1.1));

        var sprite = RrharilAssets.GetPhiSprite();
        var r = 26.0 + (2.5 * RrharilTrackMatcher.Out(u, 0.0, 0.29)) + (0.32 * Math.Sin(u * 3.7));
        if (sprite is not null)
        {
            dc.DrawImage(sprite, new Rect(-r, -r, r * 2.0, r * 2.0));
        }

        // 左右两侧边缘柔和融入 #3E3D36 底色
        for (var d = -1; d <= 1; d += 2)
        {
            var fadeBrush = new LinearGradientBrush
            {
                StartPoint = new Point(d > 0 ? 0 : 1, 0.5),
                EndPoint = new Point(d > 0 ? 1 : 0, 0.5),
            };
            fadeBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x3E, 0x3D, 0x36), 0.0));
            fadeBrush.GradientStops.Add(new GradientStop(Color.FromRgb(0x3E, 0x3D, 0x36), 1.0));
            fadeBrush.Freeze();
            var x0 = d > 0 ? 23.0 : -r;
            dc.DrawRectangle(fadeBrush, null, new Rect(x0, -r - 0.5, Math.Max(1.0, r - 22.0), (r * 2.0) + 1.0));
        }
    }

    private static Color GoldColor(bool dark) => dark ? Color.FromRgb(0xFF, 0xDC, 0x96) : Color.FromRgb(0xAC, 0x6A, 0x2A);
    private static Color InkColor(bool dark) => dark ? Color.FromRgb(0xFF, 0xF4, 0xE0) : Color.FromRgb(0x22, 0x16, 0x2E);
    private static Color PinkColor(bool dark) => dark ? Color.FromRgb(0xFF, 0x95, 0xCE) : Color.FromRgb(0xAC, 0x29, 0x6D);

    private static void DrawHorizontalStreak(DrawingContext dc, double halfWidth, double height, Color color)
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 0.0));
        g.GradientStops.Add(new GradientStop(color, 0.5));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1.0));
        g.Freeze();
        dc.DrawRectangle(g, null, new Rect(-halfWidth, -height * 0.5, halfWidth * 2.0, height));
    }

    private static void DrawFourPointStar(DrawingContext dc, double x, double y, double r, Color color, double angleDeg)
    {
        if (r <= 0.1) return;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(0, -1), isFilled: true, isClosed: true);
            ctx.QuadraticBezierTo(new Point(0.09, -0.09), new Point(1, 0), isStroked: false, isSmoothJoin: false);
            ctx.QuadraticBezierTo(new Point(0.09, 0.09), new Point(0, 1), isStroked: false, isSmoothJoin: false);
            ctx.QuadraticBezierTo(new Point(-0.09, 0.09), new Point(-1, 0), isStroked: false, isSmoothJoin: false);
            ctx.QuadraticBezierTo(new Point(-0.09, -0.09), new Point(0, -1), isStroked: false, isSmoothJoin: false);
        }
        geo.Freeze();

        dc.PushTransform(new TranslateTransform(x, y));
        if (Math.Abs(angleDeg) > 0.01) dc.PushTransform(new RotateTransform(angleDeg));
        dc.PushTransform(new ScaleTransform(r, r));
        dc.DrawGeometry(FrozenBrush(color), null, geo);
        dc.Pop();
        if (Math.Abs(angleDeg) > 0.01) dc.Pop();
        dc.Pop();
    }

    private static LinearGradientBrush BuildPearlTextBrush()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0.5, 0.0), EndPoint = new Point(0.5, 1.0) };
        b.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0xF7, 0xDD), 0.0));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0xFE, 0xFA), 0.42));
        b.GradientStops.Add(new GradientStop(Color.FromRgb(0xFF, 0xE6, 0xAE), 1.0));
        b.Freeze();
        return b;
    }

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static RadialGradientBrush MakeRadial(Color center)
    {
        var b = new RadialGradientBrush(center, Color.FromArgb(0, center.R, center.G, center.B));
        b.Freeze();
        return b;
    }
}
