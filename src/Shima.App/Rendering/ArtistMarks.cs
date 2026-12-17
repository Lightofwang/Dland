using System;
using System.Windows;
using System.Windows.Media;

namespace Shima.Rendering;

/// <summary>
/// K01 与 M04 的开场和 28 DIP 展开徽章共用矢量图形。时间只来自开场时钟，
/// 徽章取稳定帧，不自行订阅 CompositionTarget.Rendering。
/// </summary>
internal static class ArtistMarks
{
    private static T Frozen<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

    private static Color Rgb(int rgb, byte alpha = 255) =>
        Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Brush Solid(int rgb) => Frozen(new SolidColorBrush(Rgb(rgb)));
    private static Brush Glow(int rgb, byte alpha) =>
        Frozen(new RadialGradientBrush(Rgb(rgb, alpha), Rgb(rgb, 0)));
    private static Geometry Path(string data) => Frozen(Geometry.Parse(data));

    private static Brush Ribbon(int high, int middle, int low) =>
        Frozen(new LinearGradientBrush(new GradientStopCollection
        {
            new(Rgb(high), 0), new(Rgb(middle), .51), new(Rgb(low), 1)
        }, new Point(.24, 0), new Point(.67, 1)));

    private static readonly Geometry Petal = Path("M0,.4 C-2.9,-2.1 -10.8,-12 -4,-17.4 Q-1.5,-19.3 0,-16 Q1.2,-19.5 4.5,-17.1 C10,-13 5,-3.5 0,.4Z");
    private static readonly Geometry Ridge = Path("M0,0 Q-1,-7 -3,-14 Q1,-10 0,0Z");
    private static readonly Geometry Flake = Path("M0,0 C-2,-1 -1,-3 .1,-2.7 Q2.4,-3 1,-1Z");
    private static readonly Geometry Spark = Path("M0,-1.2 Q.09,-.09 1,0 Q.09,.09 0,1.2 Q-.09,.09 -1,0 Q-.09,-.09 0,-1.2Z");
    private static readonly Geometry Wing = Path("M2,-12 10,-19 21,-11 15,18 9,22 12,0Z");
    private static readonly Geometry Edge = Path("M10,-19 16,-9 9,22 15,18 21,-11Z");
    private static readonly Geometry Face = Path("M10,-18 5,-9 12,3Z");
    private static readonly Brush Ivory = Solid(0xfff6d2);
    private static readonly Pen Filament = Frozen(new Pen(Ivory, .34));
    private static readonly Brush WarmHalo = Glow(0xffde93, 130);

    // Depth is precomposed once per theme. No per-frame gradient or glyph construction.
    private sealed class Palette(bool light)
    {
        internal readonly Brush Pink = Solid(light ? 0xc32e70 : 0xffafd4);
        internal readonly Brush Blue = Solid(light ? 0x146fab : 0x8cdeff);
        internal readonly Brush Ink = Solid(light ? 0x225592 : 0xfffaff);
        internal readonly Brush RoseGlow = Glow(light ? 0xed79ac : 0xffabc9, 84);
        internal readonly Brush IceGlow = Glow(0x79dfff, light ? (byte)36 : (byte)68);
        internal readonly Brush Outer = light ? Ribbon(0xff9bb9, 0xef78b1, 0x6773df) : Ribbon(0xffecf6, 0xff92c1, 0x9f92ff);
        internal readonly Brush Inner = light ? Ribbon(0xff7799, 0xef528b, 0xc8387b) : Ribbon(0xfff6ea, 0xff9cc8, 0xea5f9d);
        internal readonly Pen Rim = Frozen(new Pen(Solid(light ? 0xd03a75 : 0xffe9ee), .36));
        internal readonly Pen Orbit = Frozen(new Pen(Solid(light ? 0xc83771 : 0xffafd4), .42));
        internal readonly Brush Ceramic = light ? Ribbon(0x168a8a, 0x1475b0, 0x5755be) : Ribbon(0x7affdc, 0x81deff, 0xa28fff);
        internal readonly Brush Shade = Solid(light ? 0x104c94 : 0x4477a3);
        internal readonly Brush Shine = Solid(light ? 0x9ef1ff : 0xcefffd);
        internal readonly Pen Top = Frozen(new Pen(Solid(light ? 0x176b98 : 0xf7ffff), .46));
        internal readonly Pen Accent = Frozen(new Pen(Solid(light ? 0xd91e61 : 0xff669d), 1.95)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
        });
    }

    private static readonly Lazy<Palette> DarkPalette = new(() => new(false));
    private static readonly Lazy<Palette> LightPalette = new(() => new(true));
    private static readonly RotateTransform KafOrbitRight = Frozen(new RotateTransform(-31.5));
    private static readonly RotateTransform KafOrbitLeft = Frozen(new RotateTransform(-44.7));

    private static Palette GetPalette(double light) => light < .5 ? DarkPalette.Value : LightPalette.Value;

    private static double Smooth(double x)
    {
        var t = Math.Clamp(x, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static void Star(DrawingContext dc, Brush fill, double x, double y, double size)
    {
        if (size < .01) return;
        dc.PushTransform(new MatrixTransform(size, 0, 0, size, x, y));
        dc.DrawGeometry(fill, null, Spark);
        dc.Pop();
    }

    internal static void DrawField(DrawingContext dc, double width, double height, double t, double light, bool sakura)
    {
        if (t <= 0) return;
        var colors = GetPalette(light);
        var n = sakura ? 42 : 24;
        var depth = Smooth(t / .95) * (1 - .24 * light);
        for (int i = 0; i < n; i++)
        {
            var u = (i * .618034 + t * (.045 + .023 * (i % 4))) % 1;
            var x = 8 + (width - 16) * u;
            var drift = sakura && i % 4 == 0;
            var y = drift ? (i % 8 == 0 ? 1 : -1) * (19 + 3.4 * Math.Sin(t * 2 + i))
                : (height - 14) * (.5 - (i * .413 % 1)) + 2 * Math.Sin(t * 1.1 + i);
            var col = sakura && i % 3 != 0 ? colors.Pink : colors.Blue;
            dc.PushOpacity(depth * Math.Sin(Math.PI * u) * (.42 + .32 * Math.Sin(i * 12 + t * 3)));
            var point = new Point(x, y + height * .5);
            if (drift)
            {
                var m = Matrix.Identity;
                m.Scale(.4 + .64 * Math.Abs(Math.Sin(i + t * 2)), .78 + i % 3 * .24);
                m.Rotate(i * 38 + t * 92);
                m.Translate(point.X, point.Y);
                dc.PushTransform(new MatrixTransform(m));
                dc.DrawGeometry(col, null, Flake);
                dc.Pop();
            }
            else if (i % 7 == 0) Star(dc, col, point.X, point.Y, 1.6);
            else dc.DrawEllipse(col, null, point, .46, .46);
            dc.Pop();
        }
    }

    internal static void DrawKaf(DrawingContext dc, double x, double y, double t, double light,
        KafIntroView.FrameState frame, bool badge = false)
    {
        if (t <= 0) return;
        var p = GetPalette(light);
        var scale = badge ? .575 : .97 + .02 * Math.Sin(t * 3.2);
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, x, y));
        var bloom = Smooth(t / .88);
        dc.PushOpacity(bloom);
        dc.DrawEllipse(p.RoseGlow, null, default, 24, 24);
        for (var side = -1; side <= 1; side += 2)
        {
            var a = side * .83 * t + 1.1;
            dc.PushTransform(side > 0 ? KafOrbitRight : KafOrbitLeft);
            dc.PushOpacity(.58);
            dc.DrawEllipse(null, p.Orbit, default, 24, 9);
            dc.Pop();
            Star(dc, p.Ink, 24 * Math.Cos(a), 9 * Math.Sin(a), 1.98);
            dc.Pop();
        }
        dc.Pop();

        dc.PushTransform(new RotateTransform(frame.FlowerRotationDeg + 5 * t));
        for (var layer = 0; layer <= 1; layer++)
        {
            for (var i = 0; i < 5; i++)
            {
                var inner = layer == 1;
                var progress = Smooth((t - i * .092 - .26) / .64);
                var k = inner ? progress * .6 : frame.GetPetalScale(i);
                if (k < .001) continue;
                var m = Matrix.Identity;
                m.Scale(inner ? k * .86 : k * .98, k);
                m.Rotate(i * 72 + layer * 36 + 18 * (1 - k / (inner ? .6 : 1)));
                dc.PushTransform(new MatrixTransform(m));
                dc.PushOpacity(inner ? progress : frame.GetPetalOpacity(i));
                dc.DrawGeometry(inner ? p.Inner : p.Outer, p.Rim, Petal);
                dc.PushOpacity(.55);
                dc.DrawGeometry(Brushes.White, null, Ridge);
                dc.Pop();
                dc.Pop();
                dc.Pop();
            }
        }
        dc.PushOpacity(frame.CoreOpacity);
        for (var i = 0; i < 10; i++)
        {
            var a = .31 + i * Math.PI / 5;
            var r = 4.5 + i % 2 * 1.8;
            var tip = new Point(Math.Cos(a) * r, Math.Sin(a) * r);
            dc.DrawLine(Filament, default, tip);
            dc.DrawEllipse(Ivory, null, tip, .53, .53);
        }
        dc.DrawEllipse(WarmHalo, null, default, 8, 8);
        Star(dc, Ivory, 0, 0, 3.6);
        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    internal static void DrawMiku(DrawingContext dc, double x, double y, double light,
        MikuIntroView.FrameState frame, bool badge = false)
    {
        var k = frame.UnfoldProgress;
        if (k < .001) return;
        var p = GetPalette(light);
        var scale = (badge ? .584 : .94) * k;
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, x, y));
        dc.DrawEllipse(p.IceGlow, null, default, 25, 25);
        for (int side = -1; side <= 1; side += 2)
        {
            var m = Matrix.Identity;
            m.Scale(side, 1);
            m.Rotate(-23 * (1 - k));
            dc.PushTransform(new MatrixTransform(m));
            dc.DrawGeometry(p.Ceramic, null, Wing);
            dc.PushOpacity(frame.FacetProgress);
            dc.DrawGeometry(p.Shade, null, Edge);
            dc.DrawGeometry(p.Shine, null, Face);
            dc.DrawLine(p.Top, new Point(2, -12), new Point(10, -19));
            dc.Pop();
            dc.PushOpacity(Math.Min(1, frame.AccentProgress));
            dc.DrawLine(p.Accent, new Point(7, -14), new Point(7 + 5 * frame.AccentProgress, -14 - 4 * frame.AccentProgress));
            dc.Pop();
            dc.Pop();
        }
        Star(dc, p.Ink, 0, 0, 4 * frame.StarProgress);
        dc.Pop();
    }
}
