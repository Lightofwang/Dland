using System;
using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

/// <summary>
/// Alan Walker 专属开场手绘动效（AW-2 · 极简白笔手写 / 苹果墨迹）：
/// 与 <see cref="ShimaWelcomeView"/> 同源的极简克制美学 —— 无炫光霓虹，
/// 严格还原帽衫交叠 A + W 几何笔顺，按真实手绘停顿节拍先写 A、轻提笔再写 W，
/// 并顺势在外围勾勒一道未闭合呼吸细圆弧，定格片刻后温润淡出并无缝交接至歌曲标题胶囊。
/// 全程支持深浅岛面连续插值自适应；完播或隐藏后由主循环摘除，保持空闲 0% CPU。
/// </summary>
internal sealed class AlanWalkerIntroView : FrameworkElement
{
    internal const double TargetPillWidth = 212.0;
    internal const double TargetPillHeight = 58.0;

    internal const double DrawDurationSeconds = 1.65;
    internal const double HoldDurationSeconds = 0.45;
    internal const double HandoffDurationSeconds = 0.48;
    internal const double HandoffStartSeconds = DrawDurationSeconds + HoldDurationSeconds;
    internal const double TotalDurationSeconds = HandoffStartSeconds + HandoffDurationSeconds;

    private const double StrokeWidth = 2.35;
    private const double ArcWidth = 1.15;
    private const double ArcRadius = 23.5;
    private const double ArcStartAngleRad = -Math.PI * 0.65;
    private const double ArcMaxSweepRad = Math.PI * 1.72;
    private const double ArcOpacityFactor = 0.24;

    private static readonly Color DarkInkColor = Color.FromRgb(0xFC, 0xFD, 0xFF);
    private static readonly Color LightInkColor = Color.FromRgb(0x14, 0x14, 0x13);

    // 对照 Alan Walker 帽衫实拍还原的交叠 AW 归一化几何路径（中心 0, 0）
    // A：中左起笔（横穿 W 左竖）→ 顶部高尖（悬于 W 内峰正上方）→ 右下长收（横穿 W 右竖）
    // W：左上高起 → 左下谷 → 中央内峰 → 右下谷 → 右上高收
    private static readonly Point[] StrokeA =
    [
        new(-24.0, 7.0),
        new(-2.0, -22.0),
        new(21.0, 23.0),
    ];

    private static readonly Point[] StrokeW =
    [
        new(-23.0, -25.0),
        new(-13.0, 15.0),
        new(-1.0, -4.0),
        new(9.0, 16.0),
        new(21.0, -19.0),
    ];

    private static readonly double StrokeALength = ComputePolylineLength(StrokeA);
    private static readonly double StrokeWLength = ComputePolylineLength(StrokeW);

    internal readonly record struct FrameState(
        double StrokeAProgress,
        double StrokeWProgress,
        double ArcProgress,
        double AwAlpha,
        double AwScale,
        double MediaInOpacity,
        bool InHandoff,
        bool Completed);

    private double _elapsedSeconds = -1.0;
    private double _lightAmount;
    private FrameState _frame;

    internal double ElapsedSecondsForTest => _elapsedSeconds;
    internal double StrokeAProgressForTest => _frame.StrokeAProgress;
    internal double StrokeWProgressForTest => _frame.StrokeWProgress;
    internal double ArcProgressForTest => _frame.ArcProgress;
    internal double AwAlphaForTest => _frame.AwAlpha;
    internal double MediaInOpacityForTest => _frame.MediaInOpacity;

    public AlanWalkerIntroView()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    /// <summary>
    /// 判定当前媒体曲目是否属于 Alan Walker（艺人或标题包含整词 "Alan Walker"，或中文译名「艾伦·沃克 / 艾伦沃克」）。
    /// </summary>
    internal static bool IsAlanWalkerTrack(string? title, string? subtitle)
        => ContainsAlanWalkerToken(subtitle) || ContainsAlanWalkerToken(title);

    /// <summary>
    /// 生成用于单曲去重的标准化键：同曲目艺人串微调（如 "Alan Walker" → "Alan Walker / Iselin Solheim"）不会重复触发。
    /// </summary>
    internal static string BuildTrackDedupKey(string? title, string? subtitle)
    {
        var t = (title ?? "").Trim();
        if (t.Length > 0) return t.ToUpperInvariant();
        return (subtitle ?? "").Trim().ToUpperInvariant();
    }

    /// <summary>
    /// 纯函数时间轴求值：严格对应 AW-2（Minimal Ink Sketch）的描边、提笔停顿、呼吸圆弧与交接曲线。
    /// </summary>
    internal static FrameState EvaluateFrame(double elapsedSeconds)
    {
        var t = double.IsFinite(elapsedSeconds) ? Math.Max(0.0, elapsedSeconds) : 0.0;
        var drawP = InvLerp(0.0, DrawDurationSeconds, t);
        var handoffP = InvLerp(HandoffStartSeconds, TotalDurationSeconds, t);

        var pA = EaseInOutCubic(InvLerp(0.05, 0.42, drawP));
        var pW = EaseInOutCubic(InvLerp(0.49, 0.92, drawP));
        var pArc = EaseOutCubic(InvLerp(0.68, 1.00, drawP));
        var awAlpha = 1.0 - SmoothStep(0.0, 0.56, handoffP);
        var awScale = Lerp(0.76, 0.68, SmoothStep(0.0, 0.60, handoffP));
        var mediaIn = SmoothStep(0.36, 0.92, handoffP);

        return new FrameState(
            StrokeAProgress: pA,
            StrokeWProgress: pW,
            ArcProgress: pArc,
            AwAlpha: awAlpha,
            AwScale: awScale,
            MediaInOpacity: mediaIn,
            InHandoff: t >= HandoffStartSeconds,
            Completed: t >= TotalDurationSeconds);
    }

    internal void UpdateState(double elapsedSeconds, double lightAmount)
    {
        var clampedT = double.IsFinite(elapsedSeconds) ? Math.Clamp(elapsedSeconds, 0.0, TotalDurationSeconds) : 0.0;
        var clampedLight = double.IsFinite(lightAmount) ? Math.Clamp(lightAmount, 0.0, 1.0) : 0.0;

        if (Math.Abs(clampedT - _elapsedSeconds) < 1e-5
            && Math.Abs(clampedLight - _lightAmount) < 0.004)
        {
            return;
        }

        _elapsedSeconds = clampedT;
        _lightAmount = clampedLight;
        _frame = EvaluateFrame(clampedT);
        InvalidateVisual();
    }

    internal void Reset()
    {
        _elapsedSeconds = -1.0;
        _frame = default;
        InvalidateVisual();
    }

    internal static (double LeftLocal, double RightLocal) GetLockupLocalHorizontalBounds()
    {
        const double half = ArcRadius + (ArcWidth * 0.5);
        return (-half, half);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsFinite(availableSize.Width) ? Math.Min(TargetPillWidth, availableSize.Width) : TargetPillWidth;
        var h = double.IsFinite(availableSize.Height) ? Math.Min(TargetPillHeight, availableSize.Height) : TargetPillHeight;
        return new Size(Math.Max(0.0, w), Math.Max(0.0, h));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var f = _frame;
        if (f.AwAlpha <= 0.004) return;
        if (f.StrokeAProgress <= 0.001 && f.StrokeWProgress <= 0.001 && f.ArcProgress <= 0.001) return;

        var w = ActualWidth > 1.0 ? ActualWidth : TargetPillWidth;
        var h = ActualHeight > 1.0 ? ActualHeight : TargetPillHeight;
        var cx = w * 0.5;
        var cy = h * 0.5;

        var inkColor = LerpColor(DarkInkColor, LightInkColor, _lightAmount);

        // 1. 外围轻盈未闭合手绘呼吸圆弧（先画于底层）
        if (f.ArcProgress > 0.01)
        {
            var arcSweep = f.ArcProgress * ArcMaxSweepRad;
            var arcGeo = BuildArcGeometry(cx, cy, ArcRadius, ArcStartAngleRad, arcSweep);
            var arcBrush = new SolidColorBrush(Color.FromArgb(
                (byte)Math.Clamp(Math.Round(255.0 * ArcOpacityFactor), 0, 255),
                inkColor.R,
                inkColor.G,
                inkColor.B));
            arcBrush.Freeze();
            var arcPen = new Pen(arcBrush, ArcWidth)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            arcPen.Freeze();
            dc.DrawGeometry(null, arcPen, arcGeo);
        }

        // 2. 主锐利手绘交叠 AW 墨迹（圆笔尖 + 尖折角，交错层叠顺序与帽衫原版一致：W 在底，A 压顶）
        var inkBrush = new SolidColorBrush(inkColor);
        inkBrush.Freeze();
        var strokePen = new Pen(inkBrush, StrokeWidth)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Miter,
            MiterLimit = 4.0,
        };
        strokePen.Freeze();

        if (f.StrokeWProgress > 0.001)
        {
            var wGeo = BuildPartialPolyline(StrokeW, StrokeWLength, f.StrokeWProgress, f.AwScale, cx, cy);
            if (wGeo is not null) dc.DrawGeometry(null, strokePen, wGeo);
        }

        if (f.StrokeAProgress > 0.001)
        {
            var aGeo = BuildPartialPolyline(StrokeA, StrokeALength, f.StrokeAProgress, f.AwScale, cx, cy);
            if (aGeo is not null) dc.DrawGeometry(null, strokePen, aGeo);
        }
    }

    private static StreamGeometry? BuildPartialPolyline(
        Point[] pts,
        double totalLength,
        double progress,
        double scale,
        double ox,
        double oy)
    {
        var p = Math.Clamp(progress, 0.0, 1.0);
        if (p <= 0.001 || pts.Length < 2 || totalLength <= 0.0) return null;

        var remain = totalLength * p;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(ox + (pts[0].X * scale), oy + (pts[0].Y * scale)), isFilled: false, isClosed: false);
            for (var i = 1; i < pts.Length; i++)
            {
                var a = pts[i - 1];
                var b = pts[i];
                var dx = b.X - a.X;
                var dy = b.Y - a.Y;
                var segLen = Math.Sqrt((dx * dx) + (dy * dy));
                if (remain >= segLen)
                {
                    ctx.LineTo(new Point(ox + (b.X * scale), oy + (b.Y * scale)), isStroked: true, isSmoothJoin: false);
                    remain -= segLen;
                }
                else
                {
                    var frac = segLen > 0.0 ? remain / segLen : 0.0;
                    var x = a.X + ((b.X - a.X) * frac);
                    var y = a.Y + ((b.Y - a.Y) * frac);
                    ctx.LineTo(new Point(ox + (x * scale), oy + (y * scale)), isStroked: true, isSmoothJoin: false);
                    break;
                }
            }
        }
        geo.Freeze();
        return geo;
    }

    private static StreamGeometry BuildArcGeometry(double cx, double cy, double radius, double startRad, double sweepRad)
    {
        var endRad = startRad + sweepRad;
        var startPt = new Point(cx + (Math.Cos(startRad) * radius), cy + (Math.Sin(startRad) * radius));
        var endPt = new Point(cx + (Math.Cos(endRad) * radius), cy + (Math.Sin(endRad) * radius));

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
            ctx.ArcTo(
                endPt,
                new Size(radius, radius),
                rotationAngle: 0.0,
                isLargeArc: sweepRad > Math.PI,
                sweepDirection: SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }

    private static double ComputePolylineLength(Point[] pts)
    {
        var total = 0.0;
        for (var i = 1; i < pts.Length; i++)
        {
            var dx = pts[i].X - pts[i - 1].X;
            var dy = pts[i].Y - pts[i - 1].Y;
            total += Math.Sqrt((dx * dx) + (dy * dy));
        }
        return total;
    }

    internal static bool ContainsAlanWalkerToken(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        if (text.Contains("艾伦·沃克", StringComparison.Ordinal)
            || text.Contains("艾伦沃克", StringComparison.Ordinal))
        {
            return true;
        }

        const string needle = "alan walker";
        var span = text.AsSpan();
        var searchFrom = 0;
        while (searchFrom <= span.Length - needle.Length)
        {
            var idx = span[searchFrom..].IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) break;
            var absIdx = searchFrom + idx;
            var endIdx = absIdx + needle.Length;

            var leftOk = absIdx == 0 || !IsAsciiWordChar(span[absIdx - 1]);
            var rightOk = endIdx == span.Length || !IsAsciiWordChar(span[endIdx]);
            if (leftOk && rightOk) return true;

            searchFrom = absIdx + 1;
        }

        return false;
    }

    private static bool IsAsciiWordChar(char ch)
        => (ch >= 'a' && ch <= 'z')
           || (ch >= 'A' && ch <= 'Z')
           || (ch >= '0' && ch <= '9');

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

    private static Color LerpColor(Color a, Color b, double t)
    {
        var k = Math.Clamp(t, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(a.R + ((b.R - a.R) * k)),
            (byte)Math.Round(a.G + ((b.G - a.G) * k)),
            (byte)Math.Round(a.B + ((b.B - a.B) * k)));
    }
}
