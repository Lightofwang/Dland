using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

internal sealed partial class RoseGlass
{
    private static readonly Brush Moonlight = Glass(Solid(0xfffae7), Solid(0xb0ecff), Solid(0x68bcff));
    private static readonly Brush MoonHalo = Glow(0x77cfff, 135);
    private static readonly Brush SunHalo = Glow(0xffba3a, 125);
    private static readonly Brush Eclipse = Solid(0x471c30);
    private static readonly Geometry SunMask = Freeze(new EllipseGeometry(default, 10, 10));
    private static readonly Pen Ripple = Stroke(Solid(0xa9ffe4), .51);
    private readonly Drawing[] _innerLeaves = new Drawing[4];

    private void BuildHeart(DrawingContext dc)
    {
        if (_variant == RoseVariant.Polaris)
        {
            Ring(dc, 16.7, _rim, Solid(0x081324));
            Ring(dc, 13.4, _fine);
            for (var j = 0; j < 20; j++)
            {
                var r = j % 5 == 0 ? .69 : .23;
                dc.DrawEllipse(_bronze, null, Polar(j * Math.Tau / 20, 15.05), r, r);
            }
            for (var j = 0; j < 19; j++)
                dc.DrawEllipse(Cream, null, Polar(j * 2.4, 4.2 + (j * 7.4 % 8)), .4, .4);
            Ring(dc, 10.5, _fine, Solid(0x1a2850));
            return;
        }

        if (_variant == RoseVariant.Solstice)
        {
            Ring(dc, 15, _rim, Solid(0x501b1a));
            for (var i = 0; i < 36; i++)
            {
                var a = i * Math.Tau / 36;
                var major = i % 3 == 0;
                dc.DrawLine(major ? _rim : Lit, Polar(a, 10.8), Polar(a, major ? 14.5 : 12.7));
            }
            Ring(dc, 10, _rim, Glass(Cream, Solid(0xffc353), Solid(0xff6918)));
            return;
        }

        var leaf = Shape(_variant switch
        {
            RoseVariant.Vesper => "M0,-4 Q-7,-10 0,-19 Q7,-10 0,-4Z",
            RoseVariant.Lotus => "M0,-1 Q-7,-14 0,-21 Q7,-14 0,-1Z",
            _ => "M0,-5 L-3.6,-14 0,-18.7 3.6,-14Z"
        });
        for (var i = 0; i < 4; i++)
        {
            var top = _variant == RoseVariant.Vesper ? Solid(0x96294a) : _colors[(i + 2) % 4];
            var crystal = _variant == RoseVariant.Vesper ? Solid(0xffc372) : _colors[i];
            _innerLeaves[i] = Picture(g =>
            {
                g.DrawGeometry(Glass(top, top, _base), _rim, leaf);
                Gem(g, 0, -11.2, 1.81, 3.8, crystal);
                Spark(g, new(0, -15), 1.38, Cream);
            });
        }
        Ring(dc, 6.8, _rim, _base);
        Ring(dc, 5.4, _fine);
    }

    private static void DrawMoon(DrawingContext dc, double p)
    {
        if (p <= 0) return;
        // A fixed outer semicircle and a moving elliptical terminator, including the half-moon at p=.5.
        const double r = 10.45;
        var phase = new StreamGeometry();
        using (var g = phase.Open())
        {
            g.BeginFigure(new(0, -r), true, true);
            g.ArcTo(new(0, r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            var rx = r * Math.Cos(p * Math.PI);
            if (Math.Abs(rx) < .001)
                g.LineTo(new(0, -r), true, false);
            else
                g.ArcTo(new(0, -r), new Size(Math.Abs(rx), r), 0, false,
                    rx > 0 ? SweepDirection.Counterclockwise : SweepDirection.Clockwise, true, false);
        }
        dc.PushOpacity(p);
        dc.DrawEllipse(MoonHalo, null, default, 15, 15);
        dc.Pop();
        dc.PushTransform(new RotateTransform(-31.5 + 22.35 * p));
        dc.DrawGeometry(Moonlight, null, Freeze(phase));
        dc.Pop();
        Spark(dc, Polar(p * Math.Tau, 15), 2.1, Cream);
    }

    private void DrawHeart(DrawingContext dc, double p, RoseTiming timing)
    {
        if (_variant is RoseVariant.Polaris or RoseVariant.Solstice)
        {
            dc.PushTransform(new RotateTransform(p * 48));
            dc.DrawDrawing(_heart);
            dc.Pop();
            if (_variant == RoseVariant.Polaris)
            {
                DrawMoon(dc, p);
                return;
            }

            dc.PushClip(SunMask);
            dc.DrawEllipse(Eclipse, null, new(-p * 19.5 - 1, 0), 10.2, 10.2);
            dc.Pop();
            dc.PushOpacity(p);
            dc.DrawEllipse(SunHalo, null, default, 22, 22);
            dc.Pop();
            Ring(dc, 10, _fine);
            Spark(dc, new(9 * (1 - p), 0), 1.8 + 4 * p, Cream);
            return;
        }

        var angle = _variant == RoseVariant.Wisteria ? -90 : 48;
        dc.PushTransform(new RotateTransform(p * angle));
        if (_variant == RoseVariant.Wisteria)
        {
            var zoom = .71 + .29 * p;
            dc.PushTransform(new ScaleTransform(zoom, zoom));
        }
        for (var i = 0; i < Count; i++)
        {
            var k = Smooth(timing.Main(i));
            dc.PushTransform(Turns[i]);
            if (_variant == RoseVariant.Lotus)
            {
                var s = .79 + .18 * k;
                dc.PushTransform(k == 0 ? ClosedLotus : k == 1 ? OpenLotus : new ScaleTransform(s, s));
            }
            dc.DrawDrawing(_innerLeaves[i % 4]);
            if (k > 0)
            {
                dc.PushOpacity(k);
                dc.DrawEllipse(IvoryGlow, null, new(0, -12), 2, 4);
                dc.Pop();
            }
            if (_variant == RoseVariant.Lotus) dc.Pop();
            dc.Pop();
        }
        if (_variant == RoseVariant.Wisteria) dc.Pop();
        dc.Pop();
        if (_variant == RoseVariant.Lotus)
        {
            for (var i = 0; i < 2; i++)
            {
                var f = (p * 4 + i * .5) % 1;
                dc.PushOpacity(.85 * (1 - f));
                Ring(dc, 7 + 15 * f, Ripple);
                dc.Pop();
            }
        }
        dc.DrawDrawing(_heart);
        for (var i = 1; i <= Count; i++)
            dc.DrawEllipse(i <= timing.Completed ? Cream : _base, null, Polar(i * Step, 5.96), .46, .46);
        dc.PushOpacity(.36 + .58 * p);
        dc.DrawEllipse(_halo, null, default, 14, 14);
        dc.Pop();
        dc.PushTransform(new RotateTransform(p * 90));
        Spark(dc, default, 4.4 + p, Cream);
        dc.Pop();
    }

    private static readonly ScaleTransform ClosedLotus = Freeze(new ScaleTransform(.79, .79));
    private static readonly ScaleTransform OpenLotus = Freeze(new ScaleTransform(.97, .97));
}
