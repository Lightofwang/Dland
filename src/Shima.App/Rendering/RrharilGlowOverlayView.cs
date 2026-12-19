using System;
using System.Windows;
using System.Windows.Media;

namespace Shima.Rendering;

/// <summary>
/// 岛外放射光晕层（位于 BodyShape 下方、不被主胶囊裁切）：
/// 仅在 Rrhar'il 发光台词 10 秒期间渲染向四周发散的暖金/玫粉光束、冲击波环与星尘，其余时段 Collapsed 0% CPU。
/// </summary>
internal sealed class RrharilGlowOverlayView : FrameworkElement
{
    private static readonly Color[] RayPalette =
    [
        Color.FromRgb(0xFF, 0xDD, 0x8C),
        Color.FromRgb(0xFF, 0x99, 0x5E),
        Color.FromRgb(0xFF, 0xF4, 0xC8),
        Color.FromRgb(0xFF, 0x92, 0xBF),
        Color.FromRgb(0xAA, 0x92, 0xFF),
    ];

    private static readonly (double Angle, double Length, double HalfW, int ColorIdx, bool Bright)[] Rays = BuildRays();
    private static readonly (double Angle, double Vel, double Phase, int ColorIdx, double Thickness)[] Sparks = BuildSparks();

    private static readonly RadialGradientBrush AirglowCenter = MakeRadial(Color.FromArgb(0xA6, 0xFF, 0xAF, 0x5E));
    private static readonly RadialGradientBrush AirglowLeft = MakeRadial(Color.FromArgb(0x62, 0xE5, 0x7A, 0xFF));
    private static readonly RadialGradientBrush AirglowRight = MakeRadial(Color.FromArgb(0x5E, 0xFE, 0x88, 0xBB));
    private static readonly RadialGradientBrush AirglowStreak = MakeRadial(Color.FromArgb(0xB8, 0xFF, 0xF3, 0xBD));
    private static readonly RadialGradientBrush AttackBloom = MakeRadial(Color.FromArgb(0xE8, 0xFF, 0xC5, 0x65));
    private static readonly RadialGradientBrush AttackStreak = MakeRadial(Color.FromArgb(0xF6, 0xFF, 0xF2, 0xC8));
    private static readonly Brush[] RayBrushes = BuildRayBrushes();
    private static readonly Pen[] SparkPens = BuildSparkPens();

    private double _phraseAge = -1.0;
    private double _beatScale = 1.0;
    private double _centerYOffset;

    public RrharilGlowOverlayView()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    internal void UpdateState(double phraseAge, double beatScale, double centerYOffset)
    {
        var active = phraseAge >= 0.0 && phraseAge < RrharilChoreography.PhraseDurationSeconds;
        var nextAge = active ? phraseAge : -1.0;
        if (Math.Abs(nextAge - _phraseAge) < 1e-4
            && Math.Abs(beatScale - _beatScale) < 1e-4
            && Math.Abs(centerYOffset - _centerYOffset) < 0.05)
        {
            return;
        }

        _phraseAge = nextAge;
        _beatScale = beatScale;
        _centerYOffset = centerYOffset;
        InvalidateVisual();
    }

    internal void Reset()
    {
        if (_phraseAge < 0.0) return;
        _phraseAge = -1.0;
        _beatScale = 1.0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var u = _phraseAge;
        if (u < 0.0 || u >= RrharilChoreography.PhraseDurationSeconds) return;

        var air = 1.0 - RrharilTrackMatcher.Rise(u, 9.15, 9.95);
        if (air <= 0.002) return;

        var attack = Math.Exp(-3.7 * u);
        var pulse = RrharilTrackMatcher.EvaluateBeatEnvelope(u);
        var intensity = Math.Clamp((0.68 + (0.18 * pulse) + (0.20 * attack)) * air, 0.0, 1.0);

        var cx = ActualWidth * 0.5;
        var cy = (ActualHeight * 0.5) + _centerYOffset;

        dc.PushTransform(new TranslateTransform(cx, cy));
        dc.PushTransform(new ScaleTransform(_beatScale, _beatScale));

        // 1. Ambient airglow
        dc.PushOpacity(intensity);
        dc.DrawEllipse(AirglowCenter, null, new Point(0, 0), 230, 74);
        dc.DrawEllipse(AirglowLeft, null, new Point(-100, 0), 152, 62);
        dc.DrawEllipse(AirglowRight, null, new Point(106, 0), 154, 66);
        dc.DrawEllipse(AirglowStreak, null, new Point(0, 0), 278, 3.6);
        dc.Pop();

        // 2. Radiating light rays
        var zoom = 0.70 + (0.30 * RrharilTrackMatcher.EaseOut4(RrharilTrackMatcher.Ramp(u, 0.0, 0.48))) + (0.024 * Math.Sin(u * 2.8));
        var rayAlpha = Math.Clamp(air * (0.42 + (0.58 * attack) + (0.08 * pulse)), 0.0, 1.0);
        dc.PushOpacity(rayAlpha);
        dc.PushTransform(new ScaleTransform(zoom, zoom));
        dc.PushTransform(new RotateTransform(Math.Sin(u * 1.42) * 3.2));
        for (var i = 0; i < Rays.Length; i++)
        {
            var r = Rays[i];
            var x = Math.Cos(r.Angle) * r.Length;
            var y = Math.Sin(r.Angle) * r.Length * 0.36;
            var dx = Math.Sin(r.Angle) * r.HalfW;
            var dy = -Math.Cos(r.Angle) * r.HalfW * 0.65;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(0, 0), isFilled: true, isClosed: true);
                ctx.LineTo(new Point(x + dx, y + dy), isStroked: false, isSmoothJoin: false);
                ctx.LineTo(new Point(x - dx, y - dy), isStroked: false, isSmoothJoin: false);
            }
            geo.Freeze();
            dc.DrawGeometry(RayBrushes[i], null, geo);
        }
        dc.Pop();
        dc.Pop();
        dc.Pop();

        // 3. Initial burst bloom & shockwave ellipse
        if (attack > 0.006)
        {
            dc.PushOpacity(Math.Clamp(attack, 0.0, 1.0));
            dc.DrawEllipse(AttackBloom, null, new Point(0, 0), 296, 86);
            dc.DrawEllipse(AttackStreak, null, new Point(0, 0), 305, 11);
            dc.Pop();
        }

        if (u < 1.05)
        {
            var k = RrharilTrackMatcher.Out(u, 0.0, 1.05);
            var ringAlpha = Math.Clamp((1.0 - k) * 0.84, 0.0, 1.0);
            var ringBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(255 * ringAlpha), 0xFF, 0xF3, 0xBF));
            ringBrush.Freeze();
            var ringPen = new Pen(ringBrush, 0.45 + (1.3 * (1.0 - k)));
            ringPen.Freeze();
            dc.DrawEllipse(null, ringPen, new Point(0, 0), 132 + (k * 168), 16 + (k * 70));
        }

        // 4. Outward floating sparks
        for (var i = 0; i < Sparks.Length; i++)
        {
            var sp = Sparks[i];
            var p = ((u * (0.27 + (sp.Vel * 0.27))) + sp.Phase) % 1.0;
            var alpha = Math.Clamp((0.38 + attack) * Math.Sin(Math.PI * p) * intensity, 0.0, 1.0);
            if (alpha <= 0.02) continue;
            var r = 24.0 + (198.0 * p);
            var cos = Math.Cos(sp.Angle);
            var sin = Math.Sin(sp.Angle);
            var x = r * cos * 1.15;
            var y = r * sin * 0.34;
            var len = (1.5 + (sp.Vel * 4.0) + (attack * 36.0)) * p;
            dc.PushOpacity(alpha);
            dc.DrawLine(SparkPens[sp.ColorIdx], new Point(x, y), new Point(x + (len * cos), y + (len * sin * 0.42)));
            dc.Pop();
        }

        dc.Pop();
        dc.Pop();
    }

    private static double Unique(int i)
    {
        var z = Math.Sin((443.989 * i) + 71.113) * 641.389;
        return z - Math.Floor(z);
    }

    private static (double, double, double, int, bool)[] BuildRays()
    {
        const int count = 64;
        var arr = new (double, double, double, int, bool)[count];
        for (var i = 0; i < count; i++)
        {
            var k = Unique(i + 77);
            var angle = Math.PI * 2.0 * Unique(i);
            var length = 110.0 + (Unique(i + 7) * 185.0);
            arr[i] = (angle, length, 2.2 + (k * k * 9.5), i % RayPalette.Length, i % 5 == 0);
        }
        return arr;
    }

    private static (double, double, double, int, double)[] BuildSparks()
    {
        const int count = 56;
        var arr = new (double, double, double, int, double)[count];
        for (var i = 0; i < count; i++)
        {
            arr[i] = (Math.PI * 2.0 * Unique(17 + i), Unique(913 + i), Unique(113 + i), i % RayPalette.Length, 0.45 + (0.65 * Unique(311 + i)));
        }
        return arr;
    }

    private static Brush[] BuildRayBrushes()
    {
        var arr = new Brush[Rays.Length];
        for (var i = 0; i < Rays.Length; i++)
        {
            var r = Rays[i];
            var c = RayPalette[r.ColorIdx];
            var peak = (byte)(r.Bright ? 0x4C : 0x26);
            var mid = (byte)(r.Bright ? 0x2C : 0x14);
            var x = Math.Cos(r.Angle) * r.Length;
            var y = Math.Sin(r.Angle) * r.Length * 0.36;
            var b = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(0, 0),
                EndPoint = new Point(x, y),
            };
            b.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 0.0));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(peak, c.R, c.G, c.B), 0.24));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(mid, c.R, c.G, c.B), 0.58));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0));
            b.Freeze();
            arr[i] = b;
        }
        return arr;
    }

    private static Pen[] BuildSparkPens()
    {
        var arr = new Pen[RayPalette.Length];
        for (var i = 0; i < RayPalette.Length; i++)
        {
            var b = new SolidColorBrush(RayPalette[i]);
            b.Freeze();
            var p = new Pen(b, 0.9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            p.Freeze();
            arr[i] = p;
        }
        return arr;
    }

    private static RadialGradientBrush MakeRadial(Color centerColor)
    {
        var b = new RadialGradientBrush(centerColor, Color.FromArgb(0, centerColor.R, centerColor.G, centerColor.B));
        b.Freeze();
        return b;
    }
}
