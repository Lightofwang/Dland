using System;
using System.Windows;
using System.Windows.Media;

namespace Shima.Rendering;

/// <summary>
/// 展开音乐卡片右上角的艺人/曲目专属矢量徽章：
/// 与开场专属动效（AW-2 / K01 / M04 及后续新增角色/曲目）共用同一套原生矢量几何与深浅双主题色板，
/// 静止零逐帧开销（0% CPU）；无专属 Logo 的普通曲目与非音乐卡片保持 <see cref="Visibility.Collapsed"/> 不占宽。
/// </summary>
internal sealed class ExpandedArtistEmblemView : FrameworkElement
{
    internal const double EmblemSize = 28.0;
    internal const double ReservedHeaderWidth = EmblemSize + 10.0;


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
                ArtistMarks.DrawKaf(dc, cx, cy, 2.18, _lightAmount, KafIntroView.EvaluateFrame(2.18), badge: true);
                break;
            case IslandWindow.ArtistIntroKind.Miku:
                ArtistMarks.DrawMiku(dc, cx, cy, _lightAmount, MikuIntroView.EvaluateFrame(2), badge: true);
                break;
            case IslandWindow.ArtistIntroKind.AlanWalker:
                RenderAlanWalkerMonogram(dc, cx, cy);
                break;
            case IslandWindow.ArtistIntroKind.Rrharil:
                RenderRrharilPhiEmblem(dc, cx, cy);
                break;
        }
    }

    private void RenderRrharilPhiEmblem(DrawingContext dc, double cx, double cy)
    {
        var clip = new EllipseGeometry(new Point(cx, cy), 13.0, 13.0);
        clip.Freeze();
        dc.PushClip(clip);
        dc.DrawEllipse(FrozenBrush(Color.FromRgb(0x3E, 0x3D, 0x36)), null, new Point(cx, cy), 13.0, 13.0);
        var phi = RrharilAssets.GetPhiSprite();
        if (phi is not null)
        {
            const double size = 24.0;
            dc.DrawImage(phi, new Rect(cx - (size * 0.5), cy - (size * 0.5), size, size));
        }
        dc.Pop();
        var rimColor = LerpColor(Color.FromArgb(0x55, 0xFF, 0xEE, 0x99), Color.FromArgb(0x45, 0x6B, 0x5C, 0x24), _lightAmount);
        var rimPen = new Pen(FrozenBrush(rimColor), 0.9);
        rimPen.Freeze();
        dc.DrawEllipse(null, rimPen, new Point(cx, cy), 12.6, 12.6);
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
