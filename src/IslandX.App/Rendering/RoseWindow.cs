using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

/// <summary>B1：固定矢量窗格。十二片玻璃与七十二道刻度共用同一个播放进度。</summary>
internal sealed class RoseWindow : FrameworkElement
{
    internal const double Diameter = 103;
    private static readonly Brush Gold = Solid(0xFFCE84);
    private static readonly Brush Ivory = Solid(0xFFF6DA);
    private static readonly Pen Lead = Stroke(0xD3A563, .7);
    private static readonly Pen Seam = Stroke(0x644032, .52);
    private static readonly Brush Halo = Light(0xFFB94F);
    private static readonly Brush Moon = Light(0x589EFF);
    private static readonly Geometry Spark = Shape("M0,-7 Q1,-1 7,0 Q1,1 0,7 Q-1,1 -7,0 Q-1,-1 0,-7Z");
    private static readonly Drawing[] Glass = [Pane(0xF07D62), Pane(0x79CAFA), Pane(0x9997FF), Pane(0xF9B85C)];
    private static readonly Drawing Dial = BuildDial();
    private static readonly Drawing Heart = BuildHeart();
    private static readonly RotateTransform Turn = Freeze(new RotateTransform(30));
    private static readonly Pen Lit = Stroke(0xFFF2CB, .78);
    private static readonly Pen Dim = Stroke(0x967450, .52);
    private readonly RotateTransform _heartAngle = new();
    private double _exitSparkBoost = 1.0;
    internal double Progress { get; private set; }
    internal double ExitSparkBoostForTest => _exitSparkBoost;

    internal void SetProgress(double value)
    {
        var p = Math.Clamp(value, 0, 1);
        if (Math.Abs(p - Progress) < .00004) return;
        Progress = p;
        _heartAngle.Angle = p * 48;
        InvalidateVisual();
    }

    internal void SetExitSparkBoost(double boost)
    {
        var clamped = double.IsFinite(boost) ? Math.Clamp(boost, 1.0, 2.2) : 1.0;
        if (Math.Abs(clamped - _exitSparkBoost) < 0.005) return;
        _exitSparkBoost = clamped;
        InvalidateVisual();
    }

    private static T Freeze<T>(T item) where T : Freezable { item.Freeze(); return item; }
    private static SolidColorBrush Solid(int rgb) => Freeze(new SolidColorBrush(
        Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)));
    private static Pen Stroke(int rgb, double width) => Freeze(new Pen(Solid(rgb), width));
    private static Geometry Shape(string path) => Freeze(Geometry.Parse(path));
    private static Brush Light(int rgb)
    {
        var c = Solid(rgb).Color;
        var b = new RadialGradientBrush();
        b.GradientStops.Add(new GradientStop(Colors.FloralWhite, 0));
        b.GradientStops.Add(new GradientStop(c, .14));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(55, c.R, c.G, c.B), .52));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1));
        return Freeze(b);
    }

    private static Drawing Pane(int rgb)
    {
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            var glass = Solid(rgb);
            dc.DrawGeometry(glass, Lead, Shape("M0,-7 Q-16,-20 0,-40 Q16,-20 0,-7Z"));
            dc.DrawEllipse(rgb is 0x79CAFA or 0x9997FF ? Moon : Halo, null, new Point(0, -24), 9, 14);
            dc.DrawGeometry(Ivory, null, Shape("M0,-15 L-3,-24 0,-34 3,-24Z"));
            dc.DrawGeometry(null, Seam, Shape("M0,-9V-39 M-6.5,-24L0,-30L6.5,-24L0,-18Z"));
            dc.DrawEllipse(glass, Lead, new Point(9.32, -34.77), 2.8, 2.8);
        }
        return Freeze(g);
    }

    private static Drawing BuildDial()
    {
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            dc.DrawEllipse(Solid(0x100E18), Lead, default, 46, 46);
            dc.PushOpacity(.47);
            dc.DrawEllipse(Moon, null, default, 45, 45);
            dc.Pop();
            var rim = Shape("M0,-7 Q-16,-20 0,-40 Q16,-20 0,-7Z");
            for (int i = 0; i < 12; i++)
            {
                dc.PushTransform(new RotateTransform(i * 30));
                dc.DrawGeometry(Solid(0x181C31), Lead, rim);
                dc.Pop();
            }
        }
        return Freeze(g);
    }

    private static Drawing BuildHeart()
    {
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            var petal = Shape("M0,-2Q-6,-9 0,-19Q6,-9 0,-2Z");
            var flame = Shape("M0,-4L-1.9,-10 0,-15 1.9,-10Z");
            for (int i = 0; i < 12; i++)
            {
                dc.PushTransform(new RotateTransform(i * 30));
                dc.DrawGeometry(Solid(0x672D32), Lead, petal);
                dc.DrawGeometry(Gold, null, flame);
                dc.Pop();
            }
        }
        return Freeze(g);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(ActualWidth / 2, ActualHeight / 2));
        dc.DrawDrawing(Dial);
        for (var i = 0; i < 72; i++)
        {
            var a = i * Math.PI / 36;
            var dir = new Vector(Math.Sin(a), -Math.Cos(a));
            dc.DrawLine(i < 72 * Progress ? Lit : Dim, (Point)(dir * 44), (Point)(dir * (i % 6 == 0 ? 40 : 43)));
        }
        for (var i = 0; i < 12; i++)
        {
            var f = Math.Clamp(Progress * 12 - i, 0, 1);
            dc.PushOpacity(.21 + .79 * f * f * (3 - 2 * f));
            dc.DrawDrawing(Glass[i % 4]);
            dc.Pop();
            dc.PushTransform(Turn);
        }
        for (var i = 0; i < 12; i++) dc.Pop();
        dc.PushTransform(_heartAngle);
        dc.DrawDrawing(Heart);
        dc.Pop();
        dc.DrawEllipse(Brushes.Maroon, Lead, default, 7, 7);
        if (_exitSparkBoost > 1.005)
        {
            dc.DrawEllipse(Halo, null, default, 21 * _exitSparkBoost, 21 * _exitSparkBoost);
            dc.PushTransform(new ScaleTransform(_exitSparkBoost, _exitSparkBoost));
            dc.DrawGeometry(Ivory, null, Spark);
            dc.Pop();
        }
        else
        {
            dc.DrawEllipse(Halo, null, default, 21, 21);
            dc.DrawGeometry(Ivory, null, Spark);
        }
        dc.Pop();
    }
}
