using System;
using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

internal readonly record struct RoseExitPalette(Color Left, Color Accent, Color Right, Color Ground)
{
    internal Color Highlight => LerpColor(Accent, Colors.White, .64);

    // Keep the glass hue on dark surfaces. Mix in the window's ground for
    // contrast on light surfaces, including intermediate frames of a theme switch.
    internal Color OnSurface(Color color, double light) => LerpColor(color, Ground, .36 * light);
    internal Color Core(double light) => LerpColor(Highlight, OnSurface(Accent, 1), light);

    private static Color LerpColor(Color a, Color b, double t)
    {
        var k = Math.Clamp(t, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(a.R + ((b.R - a.R) * k)),
            (byte)Math.Round(a.G + ((b.G - a.G) * k)),
            (byte)Math.Round(a.B + ((b.B - a.B) * k)));
    }
}

/// <summary>
/// 玫瑰彩窗退场回到歌词的「V1 · 光虹展幕（Prismatic Unfurl）」原生矢量渲染层：
/// 在彩窗顺时针凝光收拢（0.00–0.23s）的尾段，从中央星芒处拉出一道水平同色彩玻光棱
/// 向左右两侧舒展，伴随柔和光晕带与两端四芒星尖，依次点亮封面、双语歌词与频谱后温润消隐。
/// 全程支持深浅岛面连续插值自适应；完播即摘除渲染，保持空闲 0% CPU。
/// </summary>
internal sealed class RoseExitPrismView : FrameworkElement
{
    internal const double RoseFadeEndSeconds = 0.23;
    internal const double TextRevealStartSeconds = 0.24;
    internal const double TotalDurationSeconds = 0.74;

    private static readonly Geometry UnitStar = Freeze(
        Geometry.Parse("M0,-1 Q0.16,-0.16 1,0 Q0.16,0.16 0,1 Q-0.16,0.16 -1,0 Q-0.16,-0.16 0,-1 Z"));

    private RoseExitPalette _palette;
    internal SolidColorBrush RimBrush { get; private set; } = Brushes.Transparent;

    internal readonly record struct FrameState(
        double RoseOpacity,
        double RoseScale,
        double RoseRotationDeg,
        double RoseBlurRadius,
        double RoseSparkBoost,
        double WingsOpacity,
        double WingsScaleX,
        double BeamSpanFraction,
        double BeamAlpha,
        double BeamThickness,
        double SlotOpacity,
        double LyricRevealFraction,
        double LyricScale,
        double LyricBlurRadius,
        double ArtOpacity,
        double ArtScale,
        double ArtOffsetX,
        double ArtGoldRimOpacity,
        double SpectrumOpacity,
        double SpectrumScaleY,
        bool Completed);

    private double _elapsedSeconds = -1.0;
    private double _spanWidth = 200.0;
    private double _lightAmount;
    private FrameState _frame;

    internal double ElapsedSecondsForTest => _elapsedSeconds;
    internal FrameState CurrentFrameForTest => _frame;

    public RoseExitPrismView()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    /// <summary>
    /// 纯函数求值 V1「光虹展幕」完整时间轴：
    /// 保证彩窗在 0.23s 前彻底退净、文本槽自 0.24s 起揭幕（零重影），并在 0.28s 预展开边界前准备就绪，
    /// 光棱横贯 0.12–0.74s 衔接新歌词与封面余晖。
    /// </summary>
    internal static FrameState EvaluateFrame(double elapsedSeconds)
    {
        var t = double.IsFinite(elapsedSeconds) ? Math.Max(0.0, elapsedSeconds) : 0.0;

        // 1. 彩窗顺旋凝光（0.00–0.23s）与双翼轻柔内收（0.00–0.20s）
        var gatherP = EaseInOutCubic(InvLerp(0.0, RoseFadeEndSeconds, t));
        var roseRot = 26.0 * gatherP;
        var roseScale = Lerp(1.0, 0.56, gatherP);
        var roseOpacity = t >= RoseFadeEndSeconds ? 0.0 : 1.0 - SmoothStep(0.08, RoseFadeEndSeconds, t);
        var roseBlur = t >= RoseFadeEndSeconds ? 0.0 : 3.0 * SmoothStep(0.08, RoseFadeEndSeconds, t);
        var sparkEnv = Math.Sin(InvLerp(0.02, RoseFadeEndSeconds, t) * Math.PI);
        var roseSparkBoost = t >= RoseFadeEndSeconds ? 1.0 : 1.0 + (0.78 * sparkEnv);

        var wingsOut = EaseOutCubic(InvLerp(0.0, 0.20, t));
        var wingsOpacity = 1.0 - wingsOut;
        var wingsScaleX = Lerp(1.0, 0.88, wingsOut);

        // 2. 水平同色彩玻光棱（0.12–0.74s，无缝承接彩窗中心星芒）
        var beamIn = EaseOutQuart(InvLerp(0.12, 0.52, t));
        var beamOut = 1.0 - SmoothStep(0.42, TotalDurationSeconds, t);
        var beamAlpha = beamIn * beamOut;
        var beamThickness = Lerp(2.2, 0.9, beamIn);

        // 3. 歌词槽与双语歌词随光棱波前中心向两侧展幕（严守 t <= 0.24s 时 SlotOpacity == 0 杜绝与彩窗重叠）
        var slotOpacity = t <= TextRevealStartSeconds ? 0.0 : SmoothStep(TextRevealStartSeconds, 0.28, t);
        var lyricEase = t <= TextRevealStartSeconds
            ? 0.0
            : CubicBezier(InvLerp(TextRevealStartSeconds, 0.66, t), 0.2, 0.85, 0.2, 1.0);
        var lyricScale = Lerp(0.94, 1.0, lyricEase);
        var lyricReveal = t <= TextRevealStartSeconds ? 0.0 : EaseOutQuart(InvLerp(TextRevealStartSeconds, 0.60, t));
        var lyricBlur = t <= TextRevealStartSeconds || lyricEase >= 0.995
            ? 0.0
            : 3.0 * (1.0 - CubicBezier(InvLerp(TextRevealStartSeconds, 0.62, t), 0.2, 0.85, 0.2, 1.0));

        // 4. 专辑封面与频谱随光棱抵边点亮，封面原地轻弹缩放并泛起一瞬同色余晖
        var edgeP = EaseOutCubic(InvLerp(0.26, 0.66, t));
        var artOpacity = edgeP;
        var artScale = Lerp(0.86, 1.0, edgeP);
        var artOffsetX = 0.0;
        var artGoldRim = t >= TotalDurationSeconds ? 0.0 : Math.Sin(edgeP * Math.PI) * 0.68;

        var specP = EaseOutCubic(InvLerp(0.32, 0.70, t));
        var specOpacity = specP;
        var specScaleY = Lerp(0.35, 1.0, specP);

        return new FrameState(
            RoseOpacity: roseOpacity,
            RoseScale: roseScale,
            RoseRotationDeg: roseRot,
            RoseBlurRadius: roseBlur,
            RoseSparkBoost: roseSparkBoost,
            WingsOpacity: wingsOpacity,
            WingsScaleX: wingsScaleX,
            BeamSpanFraction: beamIn,
            BeamAlpha: beamAlpha,
            BeamThickness: beamThickness,
            SlotOpacity: slotOpacity,
            LyricRevealFraction: lyricReveal,
            LyricScale: lyricScale,
            LyricBlurRadius: Math.Max(0.0, lyricBlur),
            ArtOpacity: artOpacity,
            ArtScale: artScale,
            ArtOffsetX: artOffsetX,
            ArtGoldRimOpacity: Math.Max(0.0, artGoldRim),
            SpectrumOpacity: specOpacity,
            SpectrumScaleY: specScaleY,
            Completed: t >= TotalDurationSeconds);
    }

    // The lyric cue may change while the beam is still on screen.
    internal void Begin(RoseExitPalette palette)
    {
        Reset();
        _palette = palette;
        _lightAmount = -1;
    }

    internal void UpdateState(double elapsedSeconds, double spanWidth, double lightAmount)
    {
        var clampedT = double.IsFinite(elapsedSeconds) ? Math.Clamp(elapsedSeconds, 0.0, TotalDurationSeconds) : 0.0;
        var validSpan = double.IsFinite(spanWidth) && spanWidth > 40.0 ? spanWidth : 200.0;
        var clampedLight = double.IsFinite(lightAmount) ? Math.Clamp(lightAmount, 0.0, 1.0) : 0.0;

        if (Math.Abs(clampedT - _elapsedSeconds) < 1e-5
            && Math.Abs(validSpan - _spanWidth) < 0.5
            && Math.Abs(clampedLight - _lightAmount) < 0.004)
        {
            return;
        }

        _elapsedSeconds = clampedT;
        _spanWidth = validSpan;
        if (Math.Abs(clampedLight - _lightAmount) >= 0.004)
        {
            _lightAmount = clampedLight;
            RimBrush = Freeze(new SolidColorBrush(WithAlpha(_palette.OnSurface(_palette.Accent, _lightAmount), 0xD0 / 255d)));
        }
        _frame = EvaluateFrame(clampedT);
        InvalidateVisual();
    }

    internal void Reset()
    {
        _elapsedSeconds = -1.0;
        _frame = default;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var f = _frame;
        if (f.BeamAlpha <= 0.004 || f.BeamSpanFraction <= 0.004) return;

        var w = ActualWidth > 1.0 ? ActualWidth : _spanWidth;
        var h = ActualHeight > 1.0 ? ActualHeight : 50.0;
        var cx = w * 0.5;
        var cy = h * 0.5;
        var halfSpan = Math.Max(2.0, (Math.Max(24.0, _spanWidth - 26.0) * 0.5) * f.BeamSpanFraction);

        var left = _palette.OnSurface(_palette.Left, _lightAmount);
        var center = _palette.Core(_lightAmount);
        var right = _palette.OnSurface(_palette.Right, _lightAmount);
        var glow = _palette.OnSurface(_palette.Accent, _lightAmount);

        dc.PushOpacity(f.BeamAlpha);

        // 1. 柔和水平圣殿光晕带（位于歌词层后方，柔光不遮字）
        var glowH = Math.Max(4.0, 26.0 * f.BeamAlpha);
        var glowPeak = Lerp(0.22, 0.16, _lightAmount);
        var vGlow = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        vGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0, glow.R, glow.G, glow.B), 0.0));
        vGlow.GradientStops.Add(new GradientStop(WithAlpha(glow, glowPeak), 0.5));
        vGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0, glow.R, glow.G, glow.B), 1.0));
        vGlow.Freeze();
        dc.DrawRectangle(vGlow, null, new Rect(cx - halfSpan, cy - (glowH * 0.5), halfSpan * 2.0, glowH));

        // 2. 水平光棱由两侧窗格色过渡至花心高光
        var lineBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
        };
        lineBrush.GradientStops.Add(new GradientStop(WithAlpha(left, 0), 0.0));
        lineBrush.GradientStops.Add(new GradientStop(WithAlpha(left, Lerp(0.65, 0.55, _lightAmount)), 0.22));
        lineBrush.GradientStops.Add(new GradientStop(WithAlpha(center, Lerp(0.95, 0.92, _lightAmount)), 0.50));
        lineBrush.GradientStops.Add(new GradientStop(WithAlpha(right, Lerp(0.65, 0.52, _lightAmount)), 0.78));
        lineBrush.GradientStops.Add(new GradientStop(WithAlpha(right, 0), 1.0));
        lineBrush.Freeze();

        var linePen = new Pen(lineBrush, f.BeamThickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        linePen.Freeze();
        dc.DrawLine(linePen, new Point(cx - halfSpan, cy), new Point(cx + halfSpan, cy));

        // 3. 左右双端四芒星尖（随光棱展开滑向两侧边缘）
        var tipR = 4.2 * f.BeamAlpha;
        if (tipR > 0.4)
        {
            var tipBrush = new SolidColorBrush(center);
            tipBrush.Freeze();
            DrawStar(dc, tipBrush, cx - halfSpan, cy, tipR);
            DrawStar(dc, tipBrush, cx + halfSpan, cy, tipR);
        }

        dc.Pop();
    }

    private static void DrawStar(DrawingContext dc, Brush brush, double x, double y, double radius)
    {
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new ScaleTransform(radius, radius));
        dc.DrawGeometry(brush, null, UnitStar);
        dc.Pop();
        dc.Pop();
    }

    private static T Freeze<T>(T item) where T : Freezable
    {
        item.Freeze();
        return item;
    }

    private static Color WithAlpha(Color c, double alpha)
        => Color.FromArgb((byte)Math.Clamp(Math.Round(255.0 * alpha), 0, 255), c.R, c.G, c.B);

    private static double InvLerp(double a, double b, double v)
        => Math.Clamp((v - a) / (b - a), 0.0, 1.0);

    private static double Lerp(double a, double b, double t)
        => a + ((b - a) * t);

    private static double SmoothStep(double a, double b, double x)
    {
        var t = InvLerp(a, b, x);
        return t * t * (3.0 - (2.0 * t));
    }

    private static double EaseOutCubic(double x)
    {
        var u = 1.0 - Math.Clamp(x, 0.0, 1.0);
        return 1.0 - (u * u * u);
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
        for (var i = 0; i < 14; i++)
        {
            var mid = (lo + hi) * 0.5;
            if (Sample(mid, x1, x2) < x) lo = mid;
            else hi = mid;
        }

        return Sample((lo + hi) * 0.5, y1, y2);
    }
}
