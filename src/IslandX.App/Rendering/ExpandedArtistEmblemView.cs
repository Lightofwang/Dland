using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

/// <summary>
/// 展开音乐卡片右上角的艺人/曲目专属矢量徽章：
/// 与开场专属动效（AW-2 / K1 / H2 及后续新增角色/曲目）共用同一套原生矢量几何与深浅双主题色板，
/// 静止零逐帧开销（0% CPU）；无专属 Logo 的普通曲目与非音乐卡片保持 <see cref="Visibility.Collapsed"/> 不占宽。
/// </summary>
internal sealed class ExpandedArtistEmblemView : FrameworkElement
{
    internal const double EmblemSize = 28.0;
    internal const double ReservedHeaderWidth = EmblemSize + 10.0;

    // 花譜 K1：5 片粉蓝渐变花瓣 + 雪白花心（复用 KafIntroView 几何）
    private static readonly StreamGeometry KafPetalGeometry = CreateKafPetalGeometry();
    private static readonly Color KafDarkTop = Color.FromRgb(0xFF, 0xD6, 0xE7);
    private static readonly Color KafDarkBottom = Color.FromRgb(0x9F, 0xD8, 0xFF);
    private static readonly Color KafLightTop = Color.FromRgb(0xFF, 0x8C, 0xBA);
    private static readonly Color KafLightBottom = Color.FromRgb(0x4C, 0xA8, 0xEA);

    // 初音未来 H2：制表刻度 + 冰青月弧 + 极细衬线 01 + 2 点位山茶玫红宝石点（复用 MikuIntroView 色板）
    private static readonly Typeface MikuDialNumTypeface = new(
        new FontFamily("Georgia, Times New Roman, Cambria"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);
    private static readonly Color MikuDarkJadeHi = Color.FromRgb(0xD6, 0xFF, 0xF9);
    private static readonly Color MikuDarkJade = Color.FromRgb(0x52, 0xD6, 0xEE);
    private static readonly Color MikuDarkRose = Color.FromRgb(0xF0, 0x64, 0x98);
    private static readonly Color MikuDarkInk = Color.FromRgb(0xF7, 0xFA, 0xFA);
    private static readonly Color MikuLightJadeHi = Color.FromRgb(0x30, 0xB8, 0xD6);
    private static readonly Color MikuLightJade = Color.FromRgb(0x0E, 0x7E, 0xB8);
    private static readonly Color MikuLightRose = Color.FromRgb(0xC9, 0x3E, 0x74);
    private static readonly Color MikuLightInk = Color.FromRgb(0x18, 0x19, 0x1B);

    // Alan Walker AW-2：极简交叠手绘 AW + 外围未闭合呼吸弧（复用 AlanWalkerIntroView 坐标）
    private static readonly Point[] AwStrokeA = [new(-24.0, 7.0), new(-2.0, -22.0), new(21.0, 23.0)];
    private static readonly Point[] AwStrokeW = [new(-23.0, -25.0), new(-13.0, 15.0), new(-1.0, -4.0), new(9.0, 16.0), new(21.0, -19.0)];
    private static readonly Color AwDarkInk = Color.FromRgb(0xFC, 0xFD, 0xFF);
    private static readonly Color AwLightInk = Color.FromRgb(0x14, 0x14, 0x13);

    private IslandWindow.ArtistIntroKind _kind;
    private double _lightAmount;
    private double _pixelsPerDip = 1.0;

    internal IslandWindow.ArtistIntroKind CurrentKindForTest => _kind;

    public ExpandedArtistEmblemView()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    internal void SetState(IslandWindow.ArtistIntroKind kind, double lightAmount, double pixelsPerDip)
    {
        var t = double.IsFinite(lightAmount) ? Math.Clamp(lightAmount, 0.0, 1.0) : 0.0;
        var ppd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1.0;
        if (kind == _kind
            && Math.Abs(t - _lightAmount) <= 0.005
            && Math.Abs(ppd - _pixelsPerDip) <= 0.01)
        {
            return;
        }

        _kind = kind;
        _lightAmount = t;
        _pixelsPerDip = ppd;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_kind == IslandWindow.ArtistIntroKind.None) return;

        var w = ActualWidth > 1.0 ? ActualWidth : EmblemSize;
        var h = ActualHeight > 1.0 ? ActualHeight : EmblemSize;
        var cx = w * 0.5;
        var cy = h * 0.5;

        switch (_kind)
        {
            case IslandWindow.ArtistIntroKind.Kaf:
                RenderKafFlower(dc, cx, cy);
                break;
            case IslandWindow.ArtistIntroKind.Miku:
                RenderMikuDial(dc, cx, cy);
                break;
            case IslandWindow.ArtistIntroKind.AlanWalker:
                RenderAlanWalkerMonogram(dc, cx, cy);
                break;
        }
    }

    private void RenderKafFlower(DrawingContext dc, double cx, double cy)
    {
        var top = LerpColor(KafDarkTop, KafLightTop, _lightAmount);
        var bottom = LerpColor(KafDarkBottom, KafLightBottom, _lightAmount);
        var petalBrush = new LinearGradientBrush(top, bottom, new Point(0.0, 0.0), new Point(0.0, 1.0));
        petalBrush.Freeze();

        dc.PushTransform(new TranslateTransform(cx, cy));
        dc.PushTransform(new ScaleTransform(0.72, 0.72));

        // 柔和底光晕
        var halo = new RadialGradientBrush(WithAlpha(top, Lerp(0.20, 0.14, _lightAmount)), WithAlpha(top, 0.0));
        halo.Freeze();
        dc.DrawEllipse(halo, null, new Point(0, 0), 17.5, 17.5);

        dc.PushOpacity(Lerp(0.95, 0.92, _lightAmount));
        for (var i = 0; i < 5; i++)
        {
            dc.PushTransform(new RotateTransform(i * 72.0));
            dc.DrawGeometry(petalBrush, null, KafPetalGeometry);
            dc.Pop();
        }
        dc.Pop();

        var coreBrush = FrozenBrush(Colors.White);
        dc.DrawEllipse(coreBrush, null, new Point(0, 0), 2.8, 2.8);

        dc.Pop();
        dc.Pop();
    }

    private void RenderMikuDial(DrawingContext dc, double cx, double cy)
    {
        var jadeHi = LerpColor(MikuDarkJadeHi, MikuLightJadeHi, _lightAmount);
        var jade = LerpColor(MikuDarkJade, MikuLightJade, _lightAmount);
        var rose = LerpColor(MikuDarkRose, MikuLightRose, _lightAmount);
        var ink = LerpColor(MikuDarkInk, MikuLightInk, _lightAmount);

        dc.PushTransform(new TranslateTransform(cx, cy));

        // 1. 柔和青蓝表盘光晕
        var halo = new RadialGradientBrush(WithAlpha(jade, Lerp(0.18, 0.10, _lightAmount)), WithAlpha(jade, 0.0));
        halo.Freeze();
        dc.DrawEllipse(halo, null, new Point(0, 0), 14.0, 14.0);

        // 2. 24 道精密发丝刻度（缩放至 28px 时在 1x/2x DPI 下依然锋利不糊）
        const int ticks = 24;
        const double outerR = 13.0;
        const double majorIn = 10.9;
        const double minorIn = 11.9;
        for (var i = 0; i < ticks; i++)
        {
            var angle = (-Math.PI * 0.5) + ((i / (double)ticks) * Math.PI * 2.0);
            var isMajor = (i % 6) == 0;
            var rIn = isMajor ? majorIn : minorIn;
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);
            var pen = new Pen(FrozenBrush(WithAlpha(isMajor ? jadeHi : jade, isMajor ? 0.88 : 0.40)), isMajor ? 0.85 : 0.55)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            };
            pen.Freeze();
            dc.DrawLine(pen, new Point(cos * rIn, sin * rIn), new Point(cos * outerR, sin * outerR));
        }

        // 3. 冰青月弧（1.38π 渐变弧）
        const double arcR = 9.7;
        var arcGeo = BuildArcGeometry(arcR, -Math.PI * 0.72, Math.PI * 1.38);
        var arcBrush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(jadeHi, 0.0),
                new(jade, 0.62),
                new(WithAlpha(jade, 0.0), 1.0),
            },
            new Point(0.0, 0.0),
            new Point(1.0, 1.0));
        arcBrush.Freeze();
        var arcPen = new Pen(arcBrush, 1.05)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        arcPen.Freeze();
        dc.DrawGeometry(null, arcPen, arcGeo);

        // 4. 环心衬线「01」（0 冰青、1 主墨）
        var zero = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MikuDialNumTypeface, 9.2, FrozenBrush(jadeHi), _pixelsPerDip);
        var one = new FormattedText("1", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, MikuDialNumTypeface, 9.2, FrozenBrush(ink), _pixelsPerDip);
        const double gap = 0.6;
        var totalW = zero.WidthIncludingTrailingWhitespace + gap + one.WidthIncludingTrailingWhitespace;
        var startX = -totalW * 0.5;
        dc.DrawText(zero, new Point(startX, -zero.Height * 0.5 + 0.3));
        dc.DrawText(one, new Point(startX + zero.WidthIncludingTrailingWhitespace + gap, -one.Height * 0.5 + 0.3));

        // 5. 2 点位山茶玫红宝石轴承点
        const double jewelAngle = -Math.PI * 0.25;
        var jx = Math.Cos(jewelAngle) * arcR;
        var jy = Math.Sin(jewelAngle) * arcR;
        var roseHalo = new RadialGradientBrush(WithAlpha(rose, 0.45), WithAlpha(rose, 0.0));
        roseHalo.Freeze();
        dc.DrawEllipse(roseHalo, null, new Point(jx, jy), 3.6, 3.6);
        dc.DrawEllipse(FrozenBrush(rose), null, new Point(jx, jy), 1.25, 1.25);

        dc.Pop();
    }

    private void RenderAlanWalkerMonogram(DrawingContext dc, double cx, double cy)
    {
        var ink = LerpColor(AwDarkInk, AwLightInk, _lightAmount);
        dc.PushTransform(new TranslateTransform(cx, cy));

        var arcGeo = BuildArcGeometry(12.2, -Math.PI * 0.65, Math.PI * 1.72);
        var arcPen = new Pen(FrozenBrush(WithAlpha(ink, 0.30)), 0.9)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        arcPen.Freeze();
        dc.DrawGeometry(null, arcPen, arcGeo);

        dc.PushTransform(new ScaleTransform(0.38, 0.38));
        var strokePen = new Pen(FrozenBrush(ink), 3.4)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Miter,
            MiterLimit = 4.0,
        };
        strokePen.Freeze();
        dc.DrawGeometry(null, strokePen, BuildPolylineGeometry(AwStrokeW));
        dc.DrawGeometry(null, strokePen, BuildPolylineGeometry(AwStrokeA));
        dc.Pop();

        dc.Pop();
    }

    private static StreamGeometry CreateKafPetalGeometry()
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(0.0, 0.0), isFilled: true, isClosed: true);
            ctx.BezierTo(new Point(-5.0, -7.0), new Point(-4.0, -16.0), new Point(0.0, -18.0), isStroked: false, isSmoothJoin: false);
            ctx.BezierTo(new Point(4.0, -16.0), new Point(5.0, -7.0), new Point(0.0, 0.0), isStroked: false, isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }

    private static StreamGeometry BuildArcGeometry(double radius, double startAngleRad, double sweepAngleRad)
    {
        var endAngleRad = startAngleRad + sweepAngleRad;
        var p0 = new Point(Math.Cos(startAngleRad) * radius, Math.Sin(startAngleRad) * radius);
        var p1 = new Point(Math.Cos(endAngleRad) * radius, Math.Sin(endAngleRad) * radius);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(p0, isFilled: false, isClosed: false);
            ctx.ArcTo(p1, new Size(radius, radius), 0, sweepAngleRad > Math.PI, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }

    private static StreamGeometry BuildPolylineGeometry(Point[] pts)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(pts[0], isFilled: false, isClosed: false);
            for (var i = 1; i < pts.Length; i++)
                ctx.LineTo(pts[i], isStroked: true, isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Color WithAlpha(Color c, double alpha)
        => Color.FromArgb((byte)Math.Clamp(Math.Round(255.0 * alpha), 0, 255), c.R, c.G, c.B);

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    private static Color LerpColor(Color a, Color b, double t)
    {
        var k = Math.Clamp(t, 0.0, 1.0);
        return Color.FromArgb(
            (byte)Math.Round(a.A + ((b.A - a.A) * k)),
            (byte)Math.Round(a.R + ((b.R - a.R) * k)),
            (byte)Math.Round(a.G + ((b.G - a.G) * k)),
            (byte)Math.Round(a.B + ((b.B - a.B) * k)));
    }
}
