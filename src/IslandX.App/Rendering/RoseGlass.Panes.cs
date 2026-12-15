using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

internal sealed partial class RoseGlass
{
    private readonly Drawing[] _insets = new Drawing[Count];
    private readonly Drawing?[] _beads = new Drawing?[Count];
    private readonly Drawing?[] _sideBeads = new Drawing?[Count];

    // Paint after the growing glass and its glint. An opaque backing prevents
    // a passing highlight from lighting a bead before the hand gets there.
    private static void DrawBead(DrawingContext dc, Drawing? bead, bool lit)
    {
        if (bead is null) return;
        if (!lit)
        {
            var box = bead.Bounds;
            dc.DrawEllipse(Ink, null, new(box.X + box.Width / 2, box.Y + box.Height / 2),
                box.Width / 2, box.Height / 2);
            dc.PushOpacity(.23);
        }
        dc.DrawDrawing(bead);
        if (!lit) dc.Pop();
    }


    private static void Gem(DrawingContext dc, double x, double y, double width, double height, Brush brush)
    {
        dc.PushTransform(new MatrixTransform(width, 0, 0, height, x, y));
        dc.DrawGeometry(brush, null, Shape("M0,-1 L1,0 0,1 -1,0Z"));
        dc.PushOpacity(.6);
        dc.DrawGeometry(Cream, null, Shape("M0,-1 L-1,0 0,.23Z"));
        dc.Pop();
        dc.PushOpacity(.4);
        dc.DrawGeometry(Ink, null, Shape("M1,0 L0,1 0,.22Z"));
        dc.Pop();
        dc.Pop();
    }

    private void Seat(DrawingContext dc, double y, double radius, Brush color)
    {
        dc.DrawEllipse(Ink, _rim, new(0, y), radius, radius);
        dc.DrawEllipse(color, null, new(0, y), radius * .84, radius * .84);
        dc.DrawEllipse(Cream, null, new(-radius * .23, y - radius * .3), radius * .24, radius * .24);
    }

    private void BuildPane(DrawingContext dc, int i)
    {
        var col = _colors[i % 4];
        var next = _colors[(i + 1) % 4];
        switch (_variant)
        {
            case RoseVariant.Vesper:
                dc.DrawGeometry(Glass(next, col, Solid(0x481e54)), _rim,
                    Shape("M0,-11 Q-6,-17 -6,-24 C-6,-31 -2,-36 0,-39 C2,-36 6,-31 6,-24 Q6,-17 0,-11Z"));
                dc.DrawGeometry(null, Stroke(Solid(0x412239), .64), Shape("M0,-38 L-4.8,-26 0,-17 4.8,-26Z M0,-38V-13"));
                dc.DrawGeometry(null, Lace, Shape("M-4.8,-26 L0,-30 4.8,-26 0,-22Z"));
                dc.DrawGeometry(next, null, Shape("M0,-15 Q2,-21 4.6,-24 L3,-18Z M0,-15 Q-2,-21 -4.6,-24 L-3,-18Z"));
                _beads[i] = Picture(g => Seat(g, -34, 1.36, col));
                _sideBeads[i] = Picture(g => Seat(g, -35.5, 2.42, next));
                _accents[i] = Picture(g =>
                {
                    g.DrawGeometry(Glass(next, col, Solid(0x572652)), _rim, Shape("M0,-16 Q-4,-24 0,-32 Q4,-24 0,-16Z"));
                    Spark(g, new(0, -26), 1.95, Cream);
                });
                _insets[i] = Picture(g => Gem(g, 0, 0, 3.15, 6.18, Cream));
                break;

            case RoseVariant.Polaris:
                dc.DrawGeometry(Glass(Solid(0x2b4fa7), Solid(0x122755), Solid(0x281450)), _rim,
                    Shape("M-3.6,-17 L-7.75,-30 0,-40 7.75,-30 3.6,-17 0,-14Z"));
                dc.DrawGeometry(col, null, Shape("M-7.75,-30 L0,-40 7.75,-30 0,-34Z"));
                dc.DrawGeometry(null, _fine, Shape("M-7.75,-30 L0,-34 7.75,-30 0,-26Z"));
                Gem(dc, 0, -35, 2.57, 3.18, col);
                _accents[i] = Picture(g =>
                {
                    g.DrawLine(_fine, new(0, -21), new(0, -38));
                    Spark(g, new(0, -36), 2.51, col);
                });
                var stars = Constellation(i);
                for (var j = 0; j < 4; j++)
                {
                    dc.DrawLine(_fine, stars[j], stars[j + 1]);
                    dc.DrawEllipse(col, null, stars[j], .81, .81);
                }
                _insets[i] = Picture(g =>
                {
                    for (var j = 0; j < 4; j++)
                    {
                        g.DrawLine(Lace, stars[j], stars[j + 1]);
                        Spark(g, stars[j], j == 1 ? 2.01 : 1.22, Cream);
                    }
                });
                break;

            case RoseVariant.Solstice:
                var red = Solid(0x68152e);
                var seam = Stroke(Solid(0x462030), .46);
                for (var side = -1; side <= 1; side += 2)
                {
                    dc.PushTransform(new ScaleTransform(side, 1));
                    dc.DrawGeometry(Glass(Solid(0xffd578), col, red), _fine,
                        Shape("M0,-12 L1.2,-36 7.5,-31 4.02,-17Z"));
                    for (var j = 0; j < 5; j++)
                        dc.DrawLine(seam, new(1.1, -17 - j * 3.25), new(3.2 + j * .66, -19.4 - j * 3.34));
                    dc.Pop();
                }
                _accents[i] = Picture(g =>
                {
                    g.DrawGeometry(col, _rim, Shape("M-2.7,-35 L0,-25 2.7,-35 0,-39.5Z"));
                    Gem(g, 0, -34, 1.4, 2.52, Cream);
                });
                _insets[i] = Picture(g =>
                {
                    g.DrawGeometry(Glass(Cream, Solid(0xffc446), Solid(0xb12f32)), _rim,
                        Shape("M0,-11 L-2.6,-28 0,-39.8 2.6,-28Z"));
                    g.DrawGeometry(Solid(0xc45325), null, Shape("M0,-39 L0,-13 2.6,-28Z"));
                    g.DrawEllipse(Cream, null, new(0, -28), 1, 1);
                });
                break;

            case RoseVariant.Wisteria:
                dc.DrawGeometry(Glass(col, Solid(0x45267d), Solid(0x1f1236)), _rim,
                    Shape("M-4,-16 L-6.6,-29 Q-6.3,-34 0,-39.5 Q6.3,-34 6.6,-29 L4,-16 Q0,-11 -4,-16Z"));
                var pillar = Shape("M0,-18 L0,-28 Q2,-32 3,-32 Q5,-30 5,-28 L3,-18 Q1.6,-15 0,-18Z");
                for (var side = -1; side <= 1; side += 2)
                {
                    dc.PushTransform(new ScaleTransform(side, 1));
                    dc.DrawGeometry(col, Stroke(Solid(0x261337), .8), pillar);
                    dc.DrawLine(Lace, new(1, -19), new(2.65, -29));
                    dc.Pop();
                }
                _beads[i] = Picture(g =>
                {
                    g.DrawEllipse(Ink, _fine, new(0, -34), 3.05, 3.05);
                    for (var j = 0; j < 4; j++)
                    {
                        var pt = Polar(j * Math.PI / 2, 1.34);
                        g.DrawEllipse(col, null, new(pt.X, pt.Y - 34), 1.05, 1.05);
                    }
                    Spark(g, new(0, -34), 2.37, Cream);
                });
                _accents[i] = Picture(g =>
                {
                    g.DrawLine(_fine, new(0, -17), new(0, -36));
                    g.DrawEllipse(_bronze, null, new(0, -19), 1, 1);
                });
                _insets[i] = Picture(g => Gem(g, 0, 0, 2.5, 4.54, col));
                break;

            case RoseVariant.Lotus:
                _beads[i] = Picture(g => Seat(g, -31, 2.04, col));
                _sideBeads[i] = Picture(g => g.DrawEllipse(Cream, null, new(0, -34), 1.38, 1.38));
                _accents[i] = Picture(g =>
                {
                    g.DrawGeometry(Glass(Solid(0x8cefcd), Solid(0x209e88), Solid(0x143d3e)), _rim,
                        Shape("M0,-13 Q-7,-26 0,-39.8 Q7,-26 0,-13Z"));
                    g.DrawLine(Lace, new(0, -15), new(0, -37));
                    g.DrawGeometry(null, Stroke(Solid(0x194356), .52),
                        Shape("M-2.5,-24 L0,-20 2.5,-24 M-2.5,-27 L0,-23 2.5,-27 M-2.5,-30 L0,-26 2.5,-30"));
                });
                _insets[i] = Picture(g =>
                {
                    g.DrawGeometry(Glass(Solid(0xd6ffdc), col, Solid(0x145449)), _rim,
                        Shape("M0,-7 C-9,-17 -10,-27 0,-38 C10,-27 9,-17 0,-7Z"));
                    g.PushOpacity(.53);
                    g.DrawGeometry(Solid(0x0a3f50), null, Shape("M0,-37 Q-1,-22 0,-9 C7,-17 9,-26 0,-37Z"));
                    g.Pop();
                    for (var j = 0; j < 4; j++)
                    {
                        var y = -15 - j * 4.1;
                        var w = 3.2 + 2 * Math.Sin(j);
                        g.DrawLine(_fine, new(-w, y - 5), new(0, y));
                        g.DrawLine(_fine, new(0, y), new(w, y - 5));
                    }
                    g.DrawLine(Lace, new(0, -11), new(0, -36));
                });
                break;
        }
    }

    private static Point[] Constellation(int i)
    {
        static double Noise(int n)
        {
            var v = Math.Sin(13.798 * n + 4.123) * 43758.541;
            return v - Math.Floor(v);
        }
        return [new(-2.4, -19.8), new(1.9 + Noise(i) * 1.4, -24), new(-2 - Noise(i) * 1.35, -27.6), new(1.5, -31.1), new(0, -35)];
    }

    private Transform MovingTransform(double k)
    {
        var m = Matrix.Identity;
        switch (_variant)
        {
            case RoseVariant.Vesper:
                var zoom = (1.8 + 1.35 * k) / 3.15;
                m.Scale(zoom, zoom);
                m.Translate(0, -25);
                break;
            case RoseVariant.Solstice:
                m.Scale(1, .68 + .32 * k);
                break;
            case RoseVariant.Wisteria:
                m.Translate(0, -27 - 7 * k);
                break;
            case RoseVariant.Lotus:
                m.Scale(.65 + .35 * k, .82 + .18 * k);
                m.Rotate(-10.31 * (1 - k));
                break;
        }
        return Freeze(new MatrixTransform(m));
    }

    private void DrawMovingGlass(DrawingContext dc, int j, double k)
    {
        if (_variant == RoseVariant.Polaris)
        {
            if (k <= 0) return;
            if (k < 1)
            {
                // The constellation lights up from the centre to the rim.
                dc.PushClip(new RectangleGeometry(new Rect(-8, -18 - k * 19, 16, k * 19)));
            }
            dc.DrawDrawing(_insets[j]);
            if (k < 1) dc.Pop();
            return;
        }
        dc.PushTransform(k == 1 ? _open : k == 0 ? _closed : MovingTransform(k));
        dc.DrawDrawing(_insets[j]);
        dc.Pop();
    }
}
