using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

/// <summary>
/// 在第一次抽到一款时创建并冻结窗框、刻度、十二片玻璃及花心。
/// 每帧只更新当前窗格、进度和中央的月相 / 日轮 / 花瓣。
/// </summary>
internal sealed partial class RoseGlass
{
    private static readonly Lazy<RoseGlass>[] Designs =
    [
        new(() => new(RoseVariant.Vesper, 0xffc67d, 0x21122a, 0xff476d, 0xff9260, 0x956fff, 0x60ccff)),
        new(() => new(RoseVariant.Polaris, 0xb2ddff, 0x081934, 0x66bdff, 0x91a7ff, 0x66ffe6, 0xcfaaff)),
        new(() => new(RoseVariant.Solstice, 0xffd389, 0x301420, 0xffae3a, 0xff6b46, 0xffca6a, 0xff9157)),
        new(() => new(RoseVariant.Wisteria, 0xf6d0fd, 0x21123b, 0xc390ff, 0xff90ce, 0x8c7bff, 0x92bcff)),
        new(() => new(RoseVariant.Lotus, 0xf7d48d, 0x09272e, 0x1cd7a2, 0x71e0f0, 0x33cbb1, 0xbce179))
    ];

    internal static RoseGlass For(RoseVariant variant) => Designs[(int)variant].Value;
    private const int Count = 12;
    private const double Step = Math.Tau / Count;
    private static readonly Brush Cream = Solid(0xfff4cd);
    private static readonly Brush Amber = Solid(0x9c6742);
    private static readonly Brush Ink = Solid(0x100d20);
    private static readonly Brush IvoryGlow = Glow(0xfff4cd, 192);
    private static readonly Geometry Star = Shape("M0,-1.2 Q.09,-.09 1,0 Q.09,.09 0,1.2 Q-.09,.09 -1,0 Q-.09,-.09 0,-1.2Z");
    private static readonly Pen Lace = Stroke(Cream, .43);
    private static readonly Pen Lit = Stroke(Cream, .66);
    private static readonly RotateTransform HalfStep = Freeze(new RotateTransform(15));
    private static readonly RotateTransform[] Turns = Enumerable.Range(0, Count)
        .Select(i => Freeze(new RotateTransform(i * 30))).ToArray();

    private readonly RoseVariant _variant;
    private readonly Brush _bronze, _base, _halo, _wash;
    private readonly Pen _rim, _fine;
    private readonly Brush[] _colors;
    private readonly Drawing _plate, _heart;
    private readonly Transform _open, _closed;
    private readonly Drawing[] _panes = new Drawing[Count];
    private readonly Drawing[] _litTicks = new Drawing[73];

    internal Brush WingBrush(bool light) => light ? Amber : _bronze;

    private RoseGlass(RoseVariant variant, int rim, int ground, params int[] palette)
    {
        _variant = variant;
        _bronze = Solid(rim);
        _base = Solid(ground);
        _halo = Glow(rim, 160);
        _wash = Glow(palette[0], 110);
        _colors = palette.Select(Solid).ToArray();
        _rim = Stroke(_bronze, .57);
        _fine = Stroke(_bronze, .4);
        _closed = MovingTransform(0);
        _open = MovingTransform(1);
        _plate = Picture(BuildPlate);
        // Cached cumulative geometry avoids rebuilding 72 ticks on each render.
        for (var i = 0; i <= 72; i++)
        {
            var tickMarks = new StreamGeometry();
            using (var context = tickMarks.Open())
            {
                for (var j = 0; j < i; j++)
                {
                    var a = Math.Tau * j / 72;
                    context.BeginFigure(Polar(a, 44), false, false);
                    context.LineTo(Polar(a, j % 6 == 0 ? 40.7 : 42.45), true, false);
                }
            }
            _litTicks[i] = Freeze(new GeometryDrawing(null, Lit, tickMarks));
        }
        for (var i = 0; i < Count; i++)
        {
            var index = i;
            _panes[i] = Picture(dc => BuildPane(dc, index));
        }
        _heart = Picture(BuildHeart);
    }

    private static T Freeze<T>(T value) where T : Freezable { value.Freeze(); return value; }
    private static Color Rgb(int rgb, byte a = 255) =>
        Color.FromArgb(a, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    private static SolidColorBrush Solid(int rgb) => Freeze(new SolidColorBrush(Rgb(rgb)));
    private static Pen Stroke(Brush brush, double w) => Freeze(new Pen(brush, w));
    private static Geometry Shape(string data) => Freeze(Geometry.Parse(data));
    private static Brush Glow(int color, byte alpha) => Freeze(new RadialGradientBrush(Rgb(color, alpha), Rgb(color, 0)));

    private static Brush Glass(Brush top, Brush middle, Brush bottom) =>
        Freeze(new LinearGradientBrush(new GradientStopCollection
        {
            new(((SolidColorBrush)top).Color, 0),
            new(((SolidColorBrush)middle).Color, .49),
            new(((SolidColorBrush)bottom).Color, 1)
        }, new Point(.5, 0), new Point(.5, 1)));

    private static Drawing Picture(Action<DrawingContext> paint)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open()) paint(dc);
        return Freeze(group);
    }

    private static Point Polar(double angle, double r) => new(r * Math.Sin(angle), -r * Math.Cos(angle));
    private static double Smooth(double p) => p * p * (3 - 2 * p);
    private static void Ring(DrawingContext dc, double r, Pen stroke, Brush? fill = null) =>
        dc.DrawEllipse(fill, stroke, default, r, r);

    private static void Spark(DrawingContext dc, Point center, double size, Brush brush)
    {
        if (size <= .001) return;
        dc.PushTransform(new MatrixTransform(size, 0, 0, size, center.X, center.Y));
        dc.DrawGeometry(brush, null, Star);
        dc.Pop();
    }

    private static void Tick(DrawingContext dc, int i, Pen pen)
    {
        var a = Math.Tau * i / 72;
        dc.DrawLine(pen, Polar(a, 44), Polar(a, i % 6 == 0 ? 40.7 : 42.45));
    }

    private void BuildPlate(DrawingContext dc)
    {
        Ring(dc, 46, _rim, _base);
        Ring(dc, 44.99, _fine);
        Ring(dc, 40.2, _fine);
        dc.PushOpacity(.4);
        for (var j = 0; j < 72; j++) Tick(dc, j, _rim);
        dc.Pop();
    }

    internal void Draw(DrawingContext dc, double p, double exitBoost)
    {
        dc.DrawDrawing(_plate);
        dc.PushOpacity(.35 + .35 * p);
        dc.DrawEllipse(_wash, null, default, 42, 42);
        dc.Pop();
        dc.DrawDrawing(_litTicks[(int)Math.Ceiling(72 * p)]);

        for (var j = 0; j < Count; j++)
        {
            var filled = Smooth(Math.Clamp(p * Count - j, 0, 1));
            dc.PushTransform(Turns[j]);
            dc.PushOpacity(.21 + .79 * filled);
            dc.DrawDrawing(_panes[j]);
            DrawMovingGlass(dc, j, filled);
            dc.Pop();
            dc.Pop();
        }

        if (p is > 0 and < 1)
        {
            var fraction = p * Count % 1;
            var shimmer = Math.Sin(Math.PI * fraction);
            dc.PushTransform(Turns[(int)(p * Count)]);
            var tip = new Point(0, -15 - 22 * fraction);
            dc.PushOpacity(shimmer);
            dc.DrawEllipse(IvoryGlow, null, tip, 7, 7);
            Spark(dc, tip, 3.45, Cream);
            dc.Pop();
            dc.Pop();
            var edge = Polar(p * Math.Tau, 44.5);
            dc.DrawEllipse(_halo, null, edge, 4.5, 4.5);
            Spark(dc, edge, 2.05, Cream);
        }

        DrawHeart(dc, p);
        if (exitBoost > 1.005)
        {
            dc.DrawEllipse(_halo, null, default, 21 * exitBoost, 21 * exitBoost);
            Spark(dc, default, 6.65 * exitBoost, Cream);
        }
    }
}
