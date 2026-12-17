using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Shima.Core;

namespace Shima.Rendering;

/// <summary>
/// 首次启动欢迎胶囊视图（目标尺寸 284 × 64 DIP）：
/// 按 12.50 秒从容三幕缓拍依次呈现：
/// 1) 原创连续手写草书「hello」（2.60s 等弧长逐笔展开 + 停顿退场）；
/// 2) 原创 13 笔标准笔顺手写「你好」（2.60s 逐笔书写 + 停顿退场）；
/// 3) 「Shima」字标（上滑入场 + 字距收敛 + 丝光斜掠）与「© 2026 Miruku-H」版权副标。
/// 支持深色 / 浅色岛体双配色；播放完毕、调用 <see cref="Stop"/> 或卸载时严格摘除
/// <see cref="CompositionTarget.Rendering"/>，保持空闲 0% CPU。
/// </summary>
public sealed class ShimaWelcomeView : FrameworkElement
{
    public const double TotalDurationSeconds = 12.5;
    public const double TargetPillWidth = 284.0;
    public const double TargetPillHeight = 64.0;

    // 阶段时间节点（秒）：开场舒展 1.15s，先手写 hello（2.60s）再手写你好（2.60s），最后落定 Shima
    private const double BloomEnd = 1.15;
    private const double HelloStart = 1.15;
    private const double HelloDrawEnd = 3.75;
    private const double HelloDwellEnd = 4.55;
    private const double HelloExitEnd = 5.10;
    private const double NiHaoStart = 5.25;
    private const double NiHaoDrawEnd = 7.85;
    private const double NiHaoDwellEnd = 8.65;
    private const double NiHaoExitEnd = 9.20;
    private const double BrandStart = 9.35;
    private const double ShimaEnterEnd = 10.20;
    private const double CopyEnterStart = 9.85;
    private const double CopyEnterEnd = 10.45;
    private const double SheenStart = 10.20;
    private const double SheenEnd = 11.05;
    private const double BrandHoldEnd = 11.70;
    private const double BrandExitEnd = 12.25;

    private const double MaxFrameDt = 0.05;
    private const double DefaultFrameDt = 1.0 / 120.0;
    // 减少动画模式：直接呈现最终品牌终态（Shima + © 2026 Miruku-H，无逐笔描边或斜掠），停留 2.0s 后自动收起
    private const double ReducedMotionFinalStateTime = 11.20;
    private const double ReducedMotionHoldSeconds = 2.0;
    private const double NiHaoStrokeThickness = 2.65;
    private const double NiHaoTargetScale = 1.04;
    private const double HelloStrokeThickness = 2.8;
    private const double HelloTargetScale = 1.06;
    private const double BrandVerticalGap = 4.0;
    private const double ShimaInitialTrackingDip = 2.2;

    private static readonly FontFamily BrandFontFamily = new("Segoe UI, Microsoft YaHei UI");
    private static readonly CultureInfo EnUsCulture = CultureInfo.InvariantCulture;

    private sealed record WelcomeThemePack(
        Brush InkBrush,
        Brush MutedBrush,
        Pen NiHaoPen,
        Pen HelloPen);

    private sealed record NiHaoAsset(
        PathGeometry FullGeometry,
        SampledStroke[] Strokes,
        double TotalVirtualLength,
        Rect BoundsInTargetPill);

    private sealed record HelloAsset(
        PathGeometry FullGeometry,
        Point[] Points,
        double[] CumLengths,
        double TotalLength,
        Rect BoundsInTargetPill);

    private static readonly Lazy<WelcomeThemePack> DarkThemePack = new(
        () => BuildThemePack(dark: true),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<WelcomeThemePack> LightThemePack = new(
        () => BuildThemePack(dark: false),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<NiHaoAsset> NiHaoLazy = new(
        BuildOriginalNiHaoStrokes,
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<HelloAsset> HelloLazy = new(
        BuildOriginalHelloPath,
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Color SheenTransparent = Color.FromArgb(0, 255, 255, 255);
    private static readonly Color DarkSheenPeak = Color.FromArgb(0x52, 255, 255, 255);
    private static readonly Color LightSheenPeak = Color.FromArgb(0x6E, 255, 255, 255);

    private readonly record struct SampledStroke(
        Point[] Points,
        double[] CumLengths,
        double Length,
        double StartDist,
        double EndDist);

    internal static bool HasBuiltNiHaoForTest => NiHaoLazy.IsValueCreated;
    internal static bool HasBuiltHelloForTest => HelloLazy.IsValueCreated;

    private static WelcomeThemePack GetThemePack(bool isLight)
        => isLight ? LightThemePack.Value : DarkThemePack.Value;

    private static WelcomeThemePack BuildThemePack(bool dark)
    {
        var ink = CreateFrozenBrush(dark ? Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF2, 0x1D, 0x1D, 0x1F));
        var muted = CreateFrozenBrush(dark ? Color.FromArgb(0x8E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x8C, 0x1D, 0x1D, 0x1F));
        var niHaoPen = CreateFrozenRoundPen(ink, NiHaoStrokeThickness);
        var helloPen = CreateFrozenRoundPen(ink, HelloStrokeThickness);
        return new WelcomeThemePack(ink, muted, niHaoPen, helloPen);
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenRoundPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        return pen;
    }

    /// <summary>
    /// 100% 原创 13 笔标准笔顺手写「你好」三次贝塞尔曲线集合：
    /// 「你」（7 笔：撇、竖、短撇、横钩、竖钩、左点、右点）+ 「好」（6 笔：撇点、撇、提、横撇、弯钩、长横），
    /// 笔画间自带轻微提笔呼吸间隔（同字 6 DIP、字间 18 DIP），营造真实钢笔逐笔书写节奏。
    /// </summary>
    private static NiHaoAsset BuildOriginalNiHaoStrokes()
    {
        var rawStrokes = new List<(PathFigure Figure, double PauseAfter)>(13);

        void AddStroke(Point start, double pauseAfter, params (double c1x, double c1y, double c2x, double c2y, double px, double py)[] cubics)
        {
            var fig = new PathFigure { StartPoint = start, IsClosed = false, IsFilled = false };
            foreach (var (c1x, c1y, c2x, c2y, px, py) in cubics)
            {
                fig.Segments.Add(new BezierSegment(
                    new Point(c1x, c1y),
                    new Point(c2x, c2y),
                    new Point(px, py),
                    isStroked: true));
            }
            rawStrokes.Add((fig, pauseAfter));
        }

        const double intraLift = 6.0;
        const double charLift = 18.0;

        // ===== 字 1：「你」（X: 3..43, Y: 3..37）=====
        // 1. 亻-撇
        AddStroke(new Point(13.8, 4.0), intraLift,
            (11.4, 11.4, 7.6, 17.6, 2.8, 22.8));
        // 2. 亻-竖
        AddStroke(new Point(9.8, 14.6), intraLift,
            (9.6, 21.8, 9.5, 29.2, 9.4, 36.2));
        // 3. 尔-短撇
        AddStroke(new Point(25.6, 3.2), intraLift,
            (23.6, 8.2, 20.8, 12.6, 17.2, 16.2));
        // 4. 尔-横钩
        AddStroke(new Point(22.2, 11.2), intraLift,
            (28.8, 10.4, 35.4, 9.6, 40.6, 9.8),
            (39.2, 13.0, 37.2, 15.8, 34.8, 17.8));
        // 5. 尔-竖钩
        AddStroke(new Point(29.6, 13.8), intraLift,
            (29.6, 21.6, 29.5, 29.2, 29.2, 34.8),
            (29.0, 37.0, 27.2, 36.2, 24.4, 33.4));
        // 6. 尔-左点
        AddStroke(new Point(21.6, 21.2), intraLift,
            (20.0, 24.8, 18.2, 28.0, 16.2, 31.0));
        // 7. 尔-右点（字尾停顿过渡至「好」）
        AddStroke(new Point(36.0, 21.2), charLift,
            (38.4, 24.2, 40.8, 27.6, 42.8, 31.0));

        // ===== 字 2：「好」（X: 54..98, Y: 3..37）=====
        // 8. 女-撇点
        AddStroke(new Point(64.2, 4.2), intraLift,
            (62.4, 11.4, 60.2, 17.6, 57.6, 22.8),
            (62.2, 25.0, 67.2, 27.8, 71.8, 31.4));
        // 9. 女-撇
        AddStroke(new Point(71.2, 14.0), intraLift,
            (69.2, 21.4, 64.4, 29.6, 55.4, 35.6));
        // 10. 女-提
        AddStroke(new Point(54.4, 17.6), intraLift,
            (60.6, 16.4, 67.0, 15.0, 73.4, 13.6));
        // 11. 子-横撇
        AddStroke(new Point(78.0, 6.8), intraLift,
            (83.8, 6.0, 89.6, 5.6, 93.8, 5.8),
            (91.8, 9.6, 88.8, 12.8, 85.8, 15.2));
        // 12. 子-弯钩
        AddStroke(new Point(86.0, 15.6), intraLift,
            (87.8, 21.4, 87.8, 28.6, 86.8, 34.8),
            (86.4, 37.0, 84.6, 36.2, 81.6, 33.4));
        // 13. 子-长横
        AddStroke(new Point(75.0, 22.0), 0.0,
            (82.5, 21.2, 90.5, 20.6, 98.2, 20.5));

        var rawFigures = new PathFigureCollection(rawStrokes.Count);
        foreach (var (fig, _) in rawStrokes) rawFigures.Add(fig);
        var rawGeo = new PathGeometry(rawFigures);
        var measurePen = new Pen(Brushes.Black, 0.01);
        measurePen.Freeze();
        var rawBounds = rawGeo.GetRenderBounds(measurePen);

        var matrix = Matrix.Identity;
        matrix.Translate(-rawBounds.Left - (rawBounds.Width * 0.5), -rawBounds.Top - (rawBounds.Height * 0.5));
        matrix.Scale(NiHaoTargetScale, NiHaoTargetScale);
        matrix.Translate(TargetPillWidth * 0.5, TargetPillHeight * 0.5);

        var fullFigures = new PathFigureCollection(rawStrokes.Count);
        var sampledList = new SampledStroke[rawStrokes.Count];
        var virtualCursor = 0.0;
        const int stepsPerCubic = 32;

        for (var sIdx = 0; sIdx < rawStrokes.Count; sIdx++)
        {
            var (rawFig, pauseAfter) = rawStrokes[sIdx];
            var fullFig = new PathFigure
            {
                StartPoint = matrix.Transform(rawFig.StartPoint),
                IsClosed = false,
                IsFilled = false,
            };

            var pts = new List<Point>(80);
            var cur = fullFig.StartPoint;
            pts.Add(cur);

            foreach (var seg in rawFig.Segments)
            {
                if (seg is BezierSegment bz)
                {
                    var p0 = cur;
                    var p1 = matrix.Transform(bz.Point1);
                    var p2 = matrix.Transform(bz.Point2);
                    var p3 = matrix.Transform(bz.Point3);
                    fullFig.Segments.Add(new BezierSegment(p1, p2, p3, isStroked: true));

                    for (var step = 1; step <= stepsPerCubic; step++)
                    {
                        var u = step / (double)stepsPerCubic;
                        var inv = 1.0 - u;
                        var inv2 = inv * inv;
                        var u2 = u * u;
                        var x = (inv2 * inv * p0.X)
                            + (3.0 * inv2 * u * p1.X)
                            + (3.0 * inv * u2 * p2.X)
                            + (u2 * u * p3.X);
                        var y = (inv2 * inv * p0.Y)
                            + (3.0 * inv2 * u * p1.Y)
                            + (3.0 * inv * u2 * p2.Y)
                            + (u2 * u * p3.Y);
                        AppendDistinctPoint(pts, new Point(x, y));
                    }

                    cur = p3;
                }
            }

            fullFigures.Add(fullFig);

            var ptArr = pts.ToArray();
            var cum = new double[ptArr.Length];
            var acc = 0.0;
            for (var i = 1; i < ptArr.Length; i++)
            {
                var dx = ptArr[i].X - ptArr[i - 1].X;
                var dy = ptArr[i].Y - ptArr[i - 1].Y;
                acc += Math.Sqrt((dx * dx) + (dy * dy));
                cum[i] = acc;
            }

            var startDist = virtualCursor;
            var endDist = startDist + acc;
            sampledList[sIdx] = new SampledStroke(ptArr, cum, acc, startDist, endDist);
            virtualCursor = endDist + pauseAfter;
        }

        var fullGeo = new PathGeometry(fullFigures);
        fullGeo.Freeze();
        var renderedBounds = fullGeo.GetRenderBounds(DarkThemePack.Value.NiHaoPen);
        return new NiHaoAsset(fullGeo, sampledList, virtualCursor, renderedBounds);
    }

    /// <summary>
    /// 100% 原创手写单笔连续草书「hello」三次贝塞尔路径（约 9° 优雅前倾）：
    /// h 高挑起笔与舒展顶环 + 清晰拱桥，e 圆润斜椭圆内腔，
    /// 双 l 舒展通风高环与平稳落底节律，o 贴边入笔无穿腔、收尾轻挑收笔。
    /// 几何按目标胶囊尺寸（284 × 64 DIP）居中并按 0.25 DIP 绝对公差展平为等弧长折线表。
    /// </summary>
    private static HelloAsset BuildOriginalHelloPath()
    {
        var rawFigure = new PathFigure
        {
            StartPoint = new Point(1.5, 22.0),
            IsClosed = false,
            IsFilled = false,
        };

        void AddCubic(double c1x, double c1y, double c2x, double c2y, double px, double py) =>
            rawFigure.Segments.Add(new BezierSegment(
                new Point(c1x, c1y),
                new Point(c2x, c2y),
                new Point(px, py),
                isStroked: true));

        // 1) h：舒展起笔 → 高耸顶环 → 9° 斜竖 → 回提拱桥 → 连笔出锋
        AddCubic(7.0, 20.5, 14.0, 12.5, 17.8, 5.2);
        AddCubic(19.2, 1.8, 17.8, 0.0, 15.5, 0.2);
        AddCubic(12.8, 0.4, 10.6, 12.5, 6.8, 35.6);
        AddCubic(8.4, 24.8, 12.4, 18.0, 17.0, 18.0);
        AddCubic(21.0, 18.0, 21.0, 23.2, 19.8, 29.0);
        AddCubic(19.1, 32.5, 20.2, 35.8, 23.2, 35.8);

        // 2) e：平滑入笔 → 圆润斜椭圆环 → 落底出锋
        AddCubic(29.8, 35.8, 42.6, 29.8, 43.4, 22.8);
        AddCubic(43.9, 18.6, 35.2, 17.4, 31.8, 26.2);
        AddCubic(30.0, 30.8, 32.8, 35.8, 38.0, 35.8);

        // 3) 第一个 l：斜向上扬 → 通风高环 → 9° 斜竖 → 落底转折
        AddCubic(46.5, 35.8, 62.2, 22.0, 65.0, 5.2);
        AddCubic(65.8, 1.2, 63.5, -0.2, 60.8, 0.2);
        AddCubic(57.2, 0.6, 54.8, 14.0, 52.3, 29.0);
        AddCubic(51.5, 33.8, 53.2, 35.8, 57.5, 35.8);

        // 4) 第二个 l：微带手写呼吸感的对称双环
        AddCubic(66.0, 35.8, 82.0, 22.0, 84.8, 5.0);
        AddCubic(85.6, 1.2, 83.2, -0.3, 80.5, 0.0);
        AddCubic(77.0, 0.4, 74.6, 14.0, 72.2, 29.0);
        AddCubic(71.4, 33.8, 73.2, 35.8, 77.0, 35.8);

        // 5) o：沿外缘顺势提至顶弧 → 逆时针圆润内腔闭环 → 轻盈挑尾收笔
        AddCubic(83.0, 35.8, 87.6, 32.4, 89.8, 26.8);
        AddCubic(91.2, 21.5, 94.2, 18.4, 97.8, 18.4);
        AddCubic(93.5, 18.4, 89.8, 21.8, 89.8, 27.2);
        AddCubic(89.8, 32.8, 93.2, 35.8, 97.4, 35.8);
        AddCubic(102.0, 35.8, 104.8, 31.4, 104.8, 26.4);
        AddCubic(104.8, 21.2, 101.6, 18.4, 97.0, 18.5);
        AddCubic(100.5, 20.6, 106.2, 23.2, 113.5, 20.4);

        var rawGeometry = new PathGeometry([rawFigure]);
        var measurePen = new Pen(Brushes.Black, 0.01);
        measurePen.Freeze();
        var rawBounds = rawGeometry.GetRenderBounds(measurePen);

        var matrix = Matrix.Identity;
        matrix.Translate(-rawBounds.Left - (rawBounds.Width * 0.5), -rawBounds.Top - (rawBounds.Height * 0.5));
        matrix.Scale(HelloTargetScale, HelloTargetScale);
        matrix.Translate(TargetPillWidth * 0.5, TargetPillHeight * 0.5);

        var fullFigure = new PathFigure
        {
            StartPoint = matrix.Transform(rawFigure.StartPoint),
            IsClosed = false,
            IsFilled = false,
        };
        foreach (var segment in rawFigure.Segments)
        {
            if (segment is BezierSegment bz)
            {
                fullFigure.Segments.Add(new BezierSegment(
                    matrix.Transform(bz.Point1),
                    matrix.Transform(bz.Point2),
                    matrix.Transform(bz.Point3),
                    isStroked: true));
            }
        }

        var fullGeometry = new PathGeometry([fullFigure]);
        fullGeometry.Freeze();

        // 直接对每段三次贝塞尔曲线按 32 等份细分采样（彻底规避 WPF GetFlattenedPathGeometry 对 IsFilled=false 轮廓丢弃的坑）
        var pts = new List<Point>(800);
        var cur = fullFigure.StartPoint;
        pts.Add(cur);
        const int stepsPerCubic = 32;
        foreach (var seg in fullFigure.Segments)
        {
            if (seg is BezierSegment bz)
            {
                var p0 = cur;
                var p1 = bz.Point1;
                var p2 = bz.Point2;
                var p3 = bz.Point3;
                for (var step = 1; step <= stepsPerCubic; step++)
                {
                    var u = step / (double)stepsPerCubic;
                    var inv = 1.0 - u;
                    var inv2 = inv * inv;
                    var u2 = u * u;
                    var x = (inv2 * inv * p0.X)
                        + (3.0 * inv2 * u * p1.X)
                        + (3.0 * inv * u2 * p2.X)
                        + (u2 * u * p3.X);
                    var y = (inv2 * inv * p0.Y)
                        + (3.0 * inv2 * u * p1.Y)
                        + (3.0 * inv * u2 * p2.Y)
                        + (u2 * u * p3.Y);
                    AppendDistinctPoint(pts, new Point(x, y));
                }

                cur = p3;
            }
        }

        var pointArray = pts.ToArray();
        var cumLengths = new double[pointArray.Length];
        var acc = 0.0;
        for (var i = 1; i < pointArray.Length; i++)
        {
            var dx = pointArray[i].X - pointArray[i - 1].X;
            var dy = pointArray[i].Y - pointArray[i - 1].Y;
            acc += Math.Sqrt((dx * dx) + (dy * dy));
            cumLengths[i] = acc;
        }

        var renderedBounds = fullGeometry.GetRenderBounds(DarkThemePack.Value.HelloPen);
        return new HelloAsset(fullGeometry, pointArray, cumLengths, acc, renderedBounds);
    }

    private static void AppendDistinctPoint(List<Point> pts, Point candidate)
    {
        if (pts.Count == 0)
        {
            pts.Add(candidate);
            return;
        }

        var last = pts[^1];
        var dx = candidate.X - last.X;
        var dy = candidate.Y - last.Y;
        if ((dx * dx) + (dy * dy) > 1e-8)
            pts.Add(candidate);
    }

    private readonly Stopwatch _clock = new();
    private DispatcherTimer? _reducedMotionHoldTimer;
    private Action? _onCompleted;
    private bool _isLightSurface;
    private bool _isRunning;
    private bool _reducedMotionHoldActive;
    private bool _hasActivated;
    private bool _completedFired;
    private bool _renderHooked;
    private double _elapsed;
    private double _lastRenderSec;
    private string _currentPhase = "Idle";

    // 排版与几何缓存（仅在 DPI、浅深主题或容器尺寸变化时重建）
    private bool _textDirty = true;
    private double _cachedPpd = 1.0;
    private bool _cachedLightSurface;
    private double _cachedWidth = TargetPillWidth;
    private double _cachedHeight = TargetPillHeight;

    private FormattedText? _shimaFt;
    private Point _shimaOrigin;
    private Geometry? _shimaGeometry;
    private Rect _shimaGeoBounds;
    private FormattedText[]? _shimaCharFts;
    private double[]? _shimaCharLocalX;
    private FormattedText? _copyFt;
    private Point _copyOrigin;

    public ShimaWelcomeView()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
        RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified);

        Loaded += (_, _) => UpdateRenderHook();
        Unloaded += (_, _) => UnhookRender();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false)
                UnhookRender();
            else
                UpdateRenderHook();
        };
    }

    /// <summary>当动画在 7.80s 自然完成时触发一次（与 <see cref="Start"/> 传入的回调互补）。</summary>
    public event Action? Completed;

    /// <summary>浅色 / 深色岛体自适应切换（默认深色胶囊）。</summary>
    public bool IsLightSurface
    {
        get => _isLightSurface;
        set
        {
            if (_isLightSurface == value) return;
            _isLightSurface = value;
            _textDirty = true;
            InvalidateVisual();
        }
    }

    public bool IsRunning => _isRunning;
    public bool IsRenderHookedForTest => _renderHooked;
    public double ElapsedSeconds => _elapsed;
    public string CurrentPhaseForTest => _currentPhase;

    public double NiHaoStrokeProgressForTest
    {
        get
        {
            if (!_hasActivated || _elapsed <= NiHaoStart) return 0.0;
            if (_elapsed >= NiHaoDrawEnd) return 1.0;
            var u = Math.Clamp((_elapsed - NiHaoStart) / (NiHaoDrawEnd - NiHaoStart), 0.0, 1.0);
            return EaseInOutSine(u);
        }
    }

    public double HelloStrokeProgressForTest
    {
        get
        {
            if (!_hasActivated || _elapsed <= HelloStart) return 0.0;
            if (_elapsed >= HelloDrawEnd) return 1.0;
            var u = Math.Clamp((_elapsed - HelloStart) / (HelloDrawEnd - HelloStart), 0.0, 1.0);
            return EaseInOutCubic(u);
        }
    }

    /// <summary>供单元测试缩短减少动画静态停留时长，避免真实等待 2s 阻塞自检。</summary>
    internal static double? ReducedMotionHoldSecondsOverrideForTest { get; set; }

    /// <summary>供单元测试校验原创手写「你好」几何在 284 × 64 胶囊内的边界与边距。</summary>
    internal Rect GetNiHaoBoundsForTest() => NiHaoLazy.Value.BoundsInTargetPill;

    /// <summary>供单元测试校验原创草书「hello」几何在 284 × 64 胶囊内的边界与边距。</summary>
    internal Rect GetHelloBoundsForTest() => HelloLazy.Value.BoundsInTargetPill;

    /// <summary>启动 12.50s 欢迎序列；在减少动画模式下直接呈现终态并在 2.0s 后完播；结束或调用 <see cref="Stop"/> 后摘除帧回调。</summary>
    public void Start(Action? onCompleted = null)
    {
        _reducedMotionHoldTimer?.Stop();
        _reducedMotionHoldActive = false;

        _onCompleted = onCompleted;
        _completedFired = false;
        _hasActivated = true;
        _isRunning = true;

        if (MotionPreferences.IsReducedMotion)
        {
            _reducedMotionHoldActive = true;
            _elapsed = ReducedMotionFinalStateTime;
            _currentPhase = ComputePhase(_elapsed);
            UnhookRender();
            StartReducedMotionHoldTimer();
            InvalidateVisual();
            return;
        }

        _elapsed = 0.0;
        _currentPhase = ComputePhase(0.0);

        if (Visibility == Visibility.Visible)
            HookRender();

        InvalidateVisual();
    }

    /// <summary>立即停止欢迎动画并摘除帧回调，恢复空闲状态（0% CPU）。</summary>
    public void Stop()
    {
        _reducedMotionHoldTimer?.Stop();
        _reducedMotionHoldActive = false;
        _isRunning = false;
        _hasActivated = false;
        _completedFired = false;
        _onCompleted = null;
        _elapsed = 0.0;
        _currentPhase = "Idle";
        UnhookRender();
        InvalidateVisual();
    }

    private void StartReducedMotionHoldTimer()
    {
        var holdSec = ReducedMotionHoldSecondsOverrideForTest is { } ov && double.IsFinite(ov) && ov > 0.0
            ? ov
            : ReducedMotionHoldSeconds;

        if (_reducedMotionHoldTimer is null)
        {
            _reducedMotionHoldTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
            _reducedMotionHoldTimer.Tick += (_, _) =>
            {
                _reducedMotionHoldTimer.Stop();
                if (!_isRunning || !_reducedMotionHoldActive) return;
                UpdateTimelineState(TotalDurationSeconds);
                InvalidateVisual();
            };
        }

        _reducedMotionHoldTimer.Stop();
        _reducedMotionHoldTimer.Interval = TimeSpan.FromSeconds(holdSec);
        _reducedMotionHoldTimer.Start();
    }

    /// <summary>确定性时间步进接口：直接设置已流逝秒数并刷新视觉状态（适合测试与多 DPI 截图）。</summary>
    public void StepToTimeForTest(double elapsedSeconds)
    {
        if (!double.IsFinite(elapsedSeconds)) return;
        var clamped = elapsedSeconds < 0.0 ? 0.0 : elapsedSeconds;
        _hasActivated = true;
        UpdateTimelineState(clamped);
        InvalidateVisual();
    }

    private void UpdateTimelineState(double elapsed)
    {
        _elapsed = elapsed;
        _currentPhase = ComputePhase(elapsed);

        if (elapsed >= TotalDurationSeconds)
        {
            _reducedMotionHoldTimer?.Stop();
            _reducedMotionHoldActive = false;
            _isRunning = false;
            UnhookRender();
            FireCompletedOnce();
        }
    }

    private void FireCompletedOnce()
    {
        if (_completedFired) return;
        _completedFired = true;

        var callback = _onCompleted;
        _onCompleted = null;
        callback?.Invoke();
        Completed?.Invoke();
    }

    private string ComputePhase(double t)
    {
        if (!_hasActivated) return "Idle";
        if (t < BloomEnd) return "Bloom";
        if (t < HelloExitEnd) return "Hello";
        if (t < NiHaoStart) return "Gap1";
        if (t < NiHaoExitEnd) return "NiHao";
        if (t < BrandStart) return "Gap2";
        if (t < TotalDurationSeconds) return "Brand";
        return "Done";
    }

    private void UpdateRenderHook()
    {
        if (_isRunning && !_reducedMotionHoldActive && Visibility == Visibility.Visible)
            HookRender();
        else
            UnhookRender();
    }

    private bool _renderingSuspended;

    internal void SetRenderingSuspended(bool suspended)
    {
        if (_renderingSuspended == suspended) return;
        _renderingSuspended = suspended;
        if (suspended) UnhookRender();
        else UpdateRenderHook();
    }

    private void HookRender()
    {
        if (_renderHooked || _renderingSuspended) return;
        _renderHooked = true;
        _lastRenderSec = 0.0;
        _clock.Restart();
        CompositionTarget.Rendering += OnCompositionTargetRendering;
    }

    private void UnhookRender()
    {
        if (!_renderHooked) return;
        _renderHooked = false;
        _clock.Stop();
        CompositionTarget.Rendering -= OnCompositionTargetRendering;
    }

    private void OnCompositionTargetRendering(object? sender, EventArgs e)
    {
        if (!_renderHooked) return;
        if (!_isRunning || Visibility != Visibility.Visible)
        {
            UnhookRender();
            return;
        }

        if (PresentationSource.FromVisual(this) is not null && !IsVisible)
        {
            UnhookRender();
            return;
        }

        var nowSec = _clock.Elapsed.TotalSeconds;
        var dt = _lastRenderSec <= 0.0 ? DefaultFrameDt : nowSec - _lastRenderSec;
        _lastRenderSec = nowSec;
        if (!double.IsFinite(dt) || dt <= 0.0) dt = DefaultFrameDt;
        if (dt > MaxFrameDt) dt = MaxFrameDt;

        var nextElapsed = _elapsed + dt;
        if (nextElapsed >= TotalDurationSeconds)
            nextElapsed = TotalDurationSeconds;

        UpdateTimelineState(nextElapsed);
        InvalidateVisual();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _textDirty = true;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsFinite(availableSize.Width)
            ? Math.Min(TargetPillWidth, availableSize.Width)
            : TargetPillWidth;
        var h = double.IsFinite(availableSize.Height)
            ? Math.Min(TargetPillHeight, availableSize.Height)
            : TargetPillHeight;
        return new Size(Math.Max(0.0, w), Math.Max(0.0, h));
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_hasActivated) return;

        var t = _elapsed;
        if (t < BloomEnd || t >= BrandExitEnd) return;

        var width = ActualWidth > 0.0 ? ActualWidth : TargetPillWidth;
        var height = ActualHeight > 0.0 ? ActualHeight : TargetPillHeight;

        if (t >= HelloStart && t < HelloExitEnd)
        {
            RenderHello(dc, t, width, height);
        }
        else if (t >= NiHaoStart && t < NiHaoExitEnd)
        {
            RenderNiHao(dc, t, width, height);
        }
        else if (t >= BrandStart && t < BrandExitEnd)
        {
            EnsureTypographyCache(width, height);
            RenderBrand(dc, t, width);
        }
    }

    private void RenderNiHao(DrawingContext dc, double t, double width, double height)
    {
        var strokeProgress = NiHaoStrokeProgressForTest;
        if (strokeProgress <= 0.0) return;

        var niHao = NiHaoLazy.Value;
        if (niHao.Strokes.Length == 0 || niHao.TotalVirtualLength <= 0.0) return;

        var opacity = 1.0;
        var scale = 1.0;
        var offsetY = 0.0;

        if (t < NiHaoDrawEnd)
        {
            var u = Math.Clamp((t - NiHaoStart) / (NiHaoDrawEnd - NiHaoStart), 0.0, 1.0);
            opacity = Math.Clamp(u / 0.03, 0.0, 1.0);
        }
        else if (t >= NiHaoDwellEnd)
        {
            var v = Math.Clamp((t - NiHaoDwellEnd) / (NiHaoExitEnd - NiHaoDwellEnd), 0.0, 1.0);
            var easedExit = EaseInOutCubic(v);
            opacity = 1.0 - easedExit;
            scale = Lerp(1.00, 0.97, easedExit);
            offsetY = Lerp(0.0, -2.5, easedExit);
        }

        if (opacity <= 0.004) return;

        var pen = GetThemePack(_isLightSurface).NiHaoPen;
        var shiftX = (width - TargetPillWidth) * 0.5;
        var shiftY = ((height - TargetPillHeight) * 0.5) + offsetY;

        var popCount = 0;
        try
        {
            if (opacity < 0.999)
            {
                dc.PushOpacity(opacity);
                popCount++;
            }

            if (Math.Abs(scale - 1.0) > 0.0002)
            {
                var st = new ScaleTransform(scale, scale, width * 0.5, height * 0.5);
                st.Freeze();
                dc.PushTransform(st);
                popCount++;
            }

            if (Math.Abs(shiftX) > 0.01 || Math.Abs(shiftY) > 0.01)
            {
                var tt = new TranslateTransform(shiftX, shiftY);
                tt.Freeze();
                dc.PushTransform(tt);
                popCount++;
            }

            if (strokeProgress >= 0.9999)
            {
                dc.DrawGeometry(null, pen, niHao.FullGeometry);
            }
            else
            {
                var partial = BuildPartialNiHaoGeometry(niHao.Strokes, strokeProgress * niHao.TotalVirtualLength);
                if (partial is not null)
                    dc.DrawGeometry(null, pen, partial);
            }
        }
        finally
        {
            for (var i = 0; i < popCount; i++)
                dc.Pop();
        }
    }

    private void RenderHello(DrawingContext dc, double t, double width, double height)
    {
        var strokeProgress = HelloStrokeProgressForTest;
        if (strokeProgress <= 0.0) return;

        var hello = HelloLazy.Value;
        if (hello.Points.Length < 2 || hello.TotalLength <= 0.0) return;

        var opacity = 1.0;
        var scale = 1.0;

        if (t < HelloDrawEnd)
        {
            var u = Math.Clamp((t - HelloStart) / (HelloDrawEnd - HelloStart), 0.0, 1.0);
            opacity = Math.Clamp(u / 0.03, 0.0, 1.0);
        }
        else if (t >= HelloDwellEnd)
        {
            var v = Math.Clamp((t - HelloDwellEnd) / (HelloExitEnd - HelloDwellEnd), 0.0, 1.0);
            var easedExit = EaseInOutCubic(v);
            opacity = 1.0 - easedExit;
            scale = Lerp(1.00, 0.97, easedExit);
        }

        if (opacity <= 0.004) return;

        var pen = GetThemePack(_isLightSurface).HelloPen;
        var shiftX = (width - TargetPillWidth) * 0.5;
        var shiftY = (height - TargetPillHeight) * 0.5;

        var popCount = 0;
        try
        {
            if (opacity < 0.999)
            {
                dc.PushOpacity(opacity);
                popCount++;
            }

            if (Math.Abs(scale - 1.0) > 0.0002)
            {
                var st = new ScaleTransform(scale, scale, width * 0.5, height * 0.5);
                st.Freeze();
                dc.PushTransform(st);
                popCount++;
            }

            if (Math.Abs(shiftX) > 0.01 || Math.Abs(shiftY) > 0.01)
            {
                var tt = new TranslateTransform(shiftX, shiftY);
                tt.Freeze();
                dc.PushTransform(tt);
                popCount++;
            }

            if (strokeProgress >= 0.9999)
            {
                dc.DrawGeometry(null, pen, hello.FullGeometry);
            }
            else
            {
                var partial = BuildPartialHelloGeometry(hello.Points, hello.CumLengths, strokeProgress * hello.TotalLength);
                if (partial is not null)
                    dc.DrawGeometry(null, pen, partial);
            }
        }
        finally
        {
            for (var i = 0; i < popCount; i++)
                dc.Pop();
        }
    }

    private void RenderBrand(DrawingContext dc, double t, double width)
    {
        if (_shimaFt is null || _copyFt is null) return;

        var exitAlpha = 1.0;
        if (t >= BrandHoldEnd)
        {
            var v = Math.Clamp((t - BrandHoldEnd) / (BrandExitEnd - BrandHoldEnd), 0.0, 1.0);
            exitAlpha = 1.0 - EaseInOutCubic(v);
            if (exitAlpha <= 0.004) return;
        }

        // 1) 「Shima」字标：上滑入场 + 水平字距温和收拢 + 丝光斜掠
        if (t < ShimaEnterEnd)
        {
            var u = Math.Clamp((t - BrandStart) / (ShimaEnterEnd - BrandStart), 0.0, 1.0);
            var eased = EaseOutCubic(u);
            var wordOpacity = EaseOutQuad(u) * exitAlpha;
            if (wordOpacity > 0.004)
            {
                var offsetY = Lerp(4.0, 0.0, eased);
                var tracking = Lerp(ShimaInitialTrackingDip, 0.0, eased);

                dc.PushOpacity(wordOpacity);
                try
                {
                    if (_shimaCharFts is not null && _shimaCharLocalX is not null)
                    {
                        var centerIdx = (_shimaCharFts.Length - 1) * 0.5;
                        for (var i = 0; i < _shimaCharFts.Length; i++)
                        {
                            var charX = _shimaOrigin.X + _shimaCharLocalX[i] + ((i - centerIdx) * tracking);
                            dc.DrawText(_shimaCharFts[i], new Point(charX, _shimaOrigin.Y + offsetY));
                        }
                    }
                    else
                    {
                        dc.DrawText(_shimaFt, new Point(_shimaOrigin.X, _shimaOrigin.Y + offsetY));
                    }
                }
                finally
                {
                    dc.Pop();
                }
            }
        }
        else
        {
            var wordOpacity = exitAlpha;
            if (wordOpacity > 0.004)
            {
                var pushedOpacity = wordOpacity < 0.999;
                if (pushedOpacity) dc.PushOpacity(wordOpacity);
                try
                {
                    dc.DrawText(_shimaFt, _shimaOrigin);

                    if (t >= SheenStart && t <= SheenEnd && _shimaGeometry is not null && !_shimaGeoBounds.IsEmpty)
                    {
                        var s = Math.Clamp((t - SheenStart) / (SheenEnd - SheenStart), 0.0, 1.0);
                        var sheenBrush = BuildSilkSheenBrush(_shimaGeoBounds, EaseInOutSine(s), _isLightSurface);
                        dc.PushClip(_shimaGeometry);
                        try
                        {
                            dc.DrawRectangle(sheenBrush, null, _shimaGeoBounds);
                        }
                        finally
                        {
                            dc.Pop();
                        }
                    }
                }
                finally
                {
                    if (pushedOpacity) dc.Pop();
                }
            }
        }

        // 2) 「© 2026 Miruku-H」版权副标（Shima 下方 4px 居中）
        if (t >= CopyEnterStart)
        {
            var copyIn = t < CopyEnterEnd
                ? EaseOutCubic(Math.Clamp((t - CopyEnterStart) / (CopyEnterEnd - CopyEnterStart), 0.0, 1.0))
                : 1.0;
            var copyOpacity = copyIn * exitAlpha;
            if (copyOpacity > 0.004)
            {
                var pushed = copyOpacity < 0.999;
                if (pushed) dc.PushOpacity(copyOpacity);
                try
                {
                    dc.DrawText(_copyFt, _copyOrigin);
                }
                finally
                {
                    if (pushed) dc.Pop();
                }
            }
        }

        _ = width;
    }

    private static StreamGeometry? BuildPartialNiHaoGeometry(SampledStroke[] strokes, double revealedVirtualDist)
    {
        if (revealedVirtualDist <= 0.001 || strokes.Length == 0)
            return null;

        var sg = new StreamGeometry();
        var anyDrawn = false;
        using (var ctx = sg.Open())
        {
            for (var s = 0; s < strokes.Length; s++)
            {
                var stroke = strokes[s];
                if (revealedVirtualDist <= stroke.StartDist || stroke.Points.Length < 2)
                    break;

                anyDrawn = true;
                var localDist = Math.Min(stroke.Length, revealedVirtualDist - stroke.StartDist);
                EmitPartialStroke(ctx, stroke.Points, stroke.CumLengths, localDist);
            }
        }

        if (!anyDrawn) return null;
        sg.Freeze();
        return sg;
    }

    private static StreamGeometry? BuildPartialHelloGeometry(Point[] points, double[] cumLengths, double revealedLen)
    {
        if (revealedLen <= 0.001 || points.Length < 2)
            return null;

        var sg = new StreamGeometry();
        using (var ctx = sg.Open())
        {
            EmitPartialStroke(ctx, points, cumLengths, revealedLen);
        }

        sg.Freeze();
        return sg;
    }

    private static void EmitPartialStroke(
        StreamGeometryContext ctx,
        Point[] points,
        double[] cumLengths,
        double revealedLen)
    {
        var lo = 0;
        var hi = cumLengths.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) >> 1;
            if (cumLengths[mid] <= revealedLen)
                lo = mid;
            else
                hi = mid - 1;
        }

        ctx.BeginFigure(points[0], isFilled: false, isClosed: false);
        for (var i = 1; i <= lo; i++)
            ctx.LineTo(points[i], isStroked: true, isSmoothJoin: true);

        if (lo < points.Length - 1)
        {
            var segStartLen = cumLengths[lo];
            var segEndLen = cumLengths[lo + 1];
            var segLen = segEndLen - segStartLen;
            if (segLen > 1e-6 && revealedLen > segStartLen)
            {
                var frac = Math.Clamp((revealedLen - segStartLen) / segLen, 0.0, 1.0);
                var a = points[lo];
                var b = points[lo + 1];
                var endPt = new Point(a.X + ((b.X - a.X) * frac), a.Y + ((b.Y - a.Y) * frac));
                ctx.LineTo(endPt, isStroked: true, isSmoothJoin: true);
            }
        }
    }

    private static LinearGradientBrush BuildSilkSheenBrush(Rect bounds, double progress, bool lightSurface)
    {
        // 沿约 -26° 斜向丝光扫过 Shima 字标
        const double dirX = 0.898;
        const double dirY = -0.440;
        var cx = bounds.Left + (bounds.Width * 0.5);
        var cy = bounds.Top + (bounds.Height * 0.5);

        var halfSpan = (bounds.Width * 0.5 * dirX) + (bounds.Height * 0.5 * Math.Abs(dirY)) + 18.0;
        var bandHalf = 22.0;
        var centerDist = Lerp(-(halfSpan + bandHalf), halfSpan + bandHalf, progress);

        var startPt = new Point(cx + ((centerDist - bandHalf) * dirX), cy + ((centerDist - bandHalf) * dirY));
        var endPt = new Point(cx + ((centerDist + bandHalf) * dirX), cy + ((centerDist + bandHalf) * dirY));
        var peakColor = lightSurface ? LightSheenPeak : DarkSheenPeak;

        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = startPt,
            EndPoint = endPt,
            SpreadMethod = GradientSpreadMethod.Pad,
            GradientStops =
            [
                new GradientStop(SheenTransparent, 0.00),
                new GradientStop(SheenTransparent, 0.22),
                new GradientStop(peakColor, 0.50),
                new GradientStop(SheenTransparent, 0.78),
                new GradientStop(SheenTransparent, 1.00),
            ],
        };
        brush.Freeze();
        return brush;
    }

    private void EnsureTypographyCache(double width, double height)
    {
        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!double.IsFinite(ppd) || ppd <= 0.0) ppd = 1.0;

        if (!_textDirty
            && Math.Abs(_cachedPpd - ppd) <= 0.001
            && _cachedLightSurface == _isLightSurface
            && Math.Abs(_cachedWidth - width) <= 0.01
            && Math.Abs(_cachedHeight - height) <= 0.01)
        {
            return;
        }

        _cachedPpd = ppd;
        _cachedLightSurface = _isLightSurface;
        _cachedWidth = width;
        _cachedHeight = height;

        var theme = GetThemePack(_isLightSurface);
        var inkBrush = theme.InkBrush;
        var mutedBrush = theme.MutedBrush;

        // 「Shima」（23pt SemiBold）+ 「© 2026 Miruku-H」（10pt Regular，下方 4px 视觉间距光学居中）
        var shimaTypeface = new Typeface(BrandFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var copyTypeface = new Typeface(BrandFontFamily, FontStyles.Normal, FontWeights.Regular, FontStretches.Normal);

        _shimaFt = BuildText("Shima", EnUsCulture, shimaTypeface, 23.0, inkBrush, ppd);
        _copyFt = BuildText("© 2026 Miruku-H", EnUsCulture, copyTypeface, 10.0, mutedBrush, ppd);

        var shimaLocalBounds = _shimaFt.BuildGeometry(new Point(0.0, 0.0)).Bounds;
        var copyLocalBounds = _copyFt.BuildGeometry(new Point(0.0, 0.0)).Bounds;

        var totalStackH = shimaLocalBounds.Height + BrandVerticalGap + copyLocalBounds.Height;
        var stackTop = (height - totalStackH) * 0.5;

        var shimaX = (width - _shimaFt.Width) * 0.5;
        var shimaY = stackTop - shimaLocalBounds.Top;
        _shimaOrigin = new Point(shimaX, shimaY);

        var copyX = (width - _copyFt.Width) * 0.5;
        var copyY = stackTop + shimaLocalBounds.Height + BrandVerticalGap - copyLocalBounds.Top;
        _copyOrigin = new Point(copyX, copyY);

        _shimaGeometry = _shimaFt.BuildGeometry(_shimaOrigin);
        if (_shimaGeometry.CanFreeze) _shimaGeometry.Freeze();
        _shimaGeoBounds = _shimaGeometry.Bounds;

        // 预缓存「Shima」逐字对象与连字字距对齐位置，确保 5.95s 切至整词绘制时 0 像素跳变
        const string brandWord = "Shima";
        _shimaCharFts = new FormattedText[brandWord.Length];
        _shimaCharLocalX = new double[brandWord.Length];
        for (var i = 0; i < brandWord.Length; i++)
        {
            var chFt = BuildText(brandWord[i].ToString(), EnUsCulture, shimaTypeface, 23.0, inkBrush, ppd);
            _shimaCharFts[i] = chFt;
            if (i == 0)
            {
                _shimaCharLocalX[i] = 0.0;
            }
            else
            {
                var prefixFt = BuildText(brandWord[..(i + 1)], EnUsCulture, shimaTypeface, 23.0, inkBrush, ppd);
                _shimaCharLocalX[i] = prefixFt.Width - chFt.Width;
            }
        }

        _textDirty = false;
    }

    private static FormattedText BuildText(
        string text,
        CultureInfo culture,
        Typeface typeface,
        double fontSize,
        Brush brush,
        double pixelsPerDip) =>
        new(
            text,
            culture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush,
            pixelsPerDip);

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    private static double EaseOutQuad(double t)
    {
        var inv = 1.0 - t;
        return 1.0 - (inv * inv);
    }

    private static double EaseOutCubic(double t)
    {
        var inv = 1.0 - t;
        return 1.0 - (inv * inv * inv);
    }

    private static double EaseInOutCubic(double t) =>
        t < 0.5
            ? 4.0 * t * t * t
            : 1.0 - (Math.Pow((-2.0 * t) + 2.0, 3.0) * 0.5);

    private static double EaseInOutSine(double t) =>
        -(Math.Cos(Math.PI * t) - 1.0) * 0.5;

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
}
