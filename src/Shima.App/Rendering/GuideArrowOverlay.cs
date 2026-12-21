using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shima.Core;

namespace Shima.Rendering;

/// <summary>单步动态引导箭头的归一化几何规格（严格锁定 2000×1333 截图坐标系）。</summary>
internal sealed record GuideStepGeometry(
    int StepNumber,
    Point TargetCenter,
    Rect TargetRect,
    double TargetCornerRadius,
    bool IsCircularTarget,
    Rect? RowAccentRect,
    Point CurveStart,
    Point CurveControl,
    Point CurveEnd,
    Vector NudgeVector,
    Point PillTopLeft,
    double PillWidth,
    bool IsLoupeCircle,
    Rect LoupeRect,
    Point LoupeFocalSource,
    double LoupeZoom,
    Point LoupeConnectorStart,
    Point LoupeConnectorEnd,
    Color AccentStart,
    Color AccentMid,
    Color AccentEnd,
    Color GlowColor,
    Color BadgeFill,
    Color PillBorder);

/// <summary>
/// 网易云 SMTC 3 步交互引导的非图片动态矢量特效层。
///
/// 在原图 2000×1333 规范坐标系下按控件实际尺寸实时映射绘制：
/// 1. 柔焦聚光灯遮罩（锁定目标按钮，四周通透可读）；
/// 2. 目标聚焦光环 + 双层扩散脉冲涟漪；
/// 3. 流体生长二次贝塞尔弧形箭头 + 多层柔光 + 沿线能量流光弧 + 飞驰星光光粒 + 指向轻点呼吸微动；
/// 4. 尾部暖宣纸磨砂引导胶囊；
/// 5. 0.00px 同变换高清局部放大镜（可随手开关）。
///
/// 严格遵守 Shima 零空闲 CPU 铁律：不可见、未加载或处于系统“减少动态效果”模式时立刻解绑
/// <see cref="CompositionTarget.Rendering"/>。
/// </summary>
internal sealed class GuideArrowOverlay : FrameworkElement
{
    internal const double DesignWidth = 2000.0;
    internal const double DesignHeight = 1333.0;

    private static readonly SolidColorBrush DimScrimBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x56, 0x10, 0x0E, 0x0C)));
    private static readonly SolidColorBrush PaperFillBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFA, 0xF9, 0xF5)));
    private static readonly SolidColorBrush InkBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x13)));
    private static readonly SolidColorBrush LoupeBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x13)));
    private static readonly SolidColorBrush LoupeShadowBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x52, 0x0E, 0x0D, 0x0B)));
    private static readonly SolidColorBrush WhiteRimBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xE8, 0xFF, 0xFA, 0xF0)));
    private static readonly SolidColorBrush ShimmerBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xF5, 0xFF, 0xFB, 0xEE)));
    private static readonly SolidColorBrush GreenShimmerBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xF8, 0xF4, 0xFF, 0xF7)));
    private static readonly Typeface UiBoldTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoBoldTypeface = new(new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    private static readonly GuideStepGeometry[] Steps =
    [
        // 步骤 1：指向右上角「设置」六边形齿轮图标（精准锁点 1743, 52，避开正下方小图标）
        new(
            StepNumber: 1,
            TargetCenter: new Point(1743, 52),
            TargetRect: new Rect(1715, 24, 56, 56),
            TargetCornerRadius: 28,
            IsCircularTarget: true,
            RowAccentRect: null,
            CurveStart: new Point(1435, 288),
            CurveControl: new Point(1528, 134),
            CurveEnd: new Point(1705, 72),
            NudgeVector: new Vector(11, -11),
            PillTopLeft: new Point(1168, 294),
            PillWidth: 306,
            IsLoupeCircle: true,
            LoupeRect: new Rect(1663, 210, 244, 244),
            LoupeFocalSource: new Point(1743, 49),
            LoupeZoom: 2.85,
            LoupeConnectorStart: new Point(1752, 84),
            LoupeConnectorEnd: new Point(1776, 208),
            AccentStart: Color.FromRgb(0xFF, 0xD4, 0x70),
            AccentMid: Color.FromRgb(0xFF, 0x7D, 0x45),
            AccentEnd: Color.FromRgb(0xFF, 0x47, 0x42),
            GlowColor: Color.FromRgb(0xFF, 0x6A, 0x3D),
            BadgeFill: Color.FromRgb(0xE0, 0x53, 0x3C),
            PillBorder: Color.FromRgb(0xE5, 0xD5, 0xB8)),

        // 步骤 2：指向顶部一排设置菜单中的「系统」按钮（468..554, 187..245）
        new(
            StepNumber: 2,
            TargetCenter: new Point(511, 216),
            TargetRect: new Rect(468, 187, 86, 58),
            TargetCornerRadius: 16,
            IsCircularTarget: false,
            RowAccentRect: null,
            CurveStart: new Point(432, 412),
            CurveControl: new Point(440, 318),
            CurveEnd: new Point(502, 256),
            NudgeVector: new Vector(6, -12),
            PillTopLeft: new Point(282, 418),
            PillWidth: 306,
            IsLoupeCircle: false,
            LoupeRect: new Rect(760, 290, 350, 154),
            LoupeFocalSource: new Point(511, 216),
            LoupeZoom: 1.80,
            LoupeConnectorStart: new Point(560, 224),
            LoupeConnectorEnd: new Point(760, 334),
            AccentStart: Color.FromRgb(0xFF, 0xD4, 0x70),
            AccentMid: Color.FromRgb(0xFF, 0x7D, 0x45),
            AccentEnd: Color.FromRgb(0xFF, 0x47, 0x42),
            GlowColor: Color.FromRgb(0xFF, 0x6A, 0x3D),
            BadgeFill: Color.FromRgb(0xE0, 0x53, 0x3C),
            PillBorder: Color.FromRgb(0xE5, 0xD5, 0xB8)),

        // 步骤 3：指向「开启 SMTC」绿色打开勾选按钮（514..556, 522..564）
        new(
            StepNumber: 3,
            TargetCenter: new Point(535, 543),
            TargetRect: new Rect(514, 522, 42, 42),
            TargetCornerRadius: 11,
            IsCircularTarget: false,
            RowAccentRect: new Rect(512, 519, 206, 48),
            CurveStart: new Point(358, 630),
            CurveControl: new Point(412, 562),
            CurveEnd: new Point(497, 545),
            NudgeVector: new Vector(12, -5),
            PillTopLeft: new Point(274, 644),
            PillWidth: 298,
            IsLoupeCircle: false,
            LoupeRect: new Rect(720, 652, 318, 132),
            LoupeFocalSource: new Point(590, 543),
            LoupeZoom: 1.92,
            LoupeConnectorStart: new Point(564, 568),
            LoupeConnectorEnd: new Point(722, 682),
            AccentStart: Color.FromRgb(0x7A, 0xF0, 0xAB),
            AccentMid: Color.FromRgb(0x34, 0xD9, 0x7F),
            AccentEnd: Color.FromRgb(0xFF, 0xE2, 0x7A),
            GlowColor: Color.FromRgb(0x3C, 0xE0, 0x86),
            BadgeFill: Color.FromRgb(0x25, 0x85, 0x50),
            PillBorder: Color.FromRgb(0xBF, 0xE4, 0xCD)),
    ];

    private readonly Stopwatch _stepClock = new();
    private int _stepIndex;
    private BitmapSource? _sourceImage;
    private string _calloutText = "";
    private bool _showLoupe = true;
    private bool _renderHooked;
    private double? _frozenTimeSeconds;

    public GuideArrowOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        Loaded += (_, _) => SyncRenderLoop();
        Unloaded += (_, _) => StopAnimation();
        IsVisibleChanged += (_, _) => SyncRenderLoop();
    }

    internal static GuideStepGeometry GetStepGeometry(int stepIndex)
        => Steps[Math.Clamp(stepIndex, 0, Steps.Length - 1)];

    internal bool IsRenderLoopActiveForTest => _renderHooked;

    public void Configure(int stepIndex, BitmapSource? image, string calloutText, bool showLoupe, bool restartAnimation = true)
    {
        _stepIndex = Math.Clamp(stepIndex, 0, Steps.Length - 1);
        _sourceImage = image;
        _calloutText = calloutText ?? "";
        _showLoupe = showLoupe;
        if (restartAnimation)
        {
            _stepClock.Restart();
        }
        SyncRenderLoop();
        InvalidateVisual();
    }

    public void SetShowLoupe(bool showLoupe)
    {
        if (_showLoupe == showLoupe) return;
        _showLoupe = showLoupe;
        InvalidateVisual();
    }

    public void SetCalloutText(string calloutText)
    {
        if (string.Equals(_calloutText, calloutText, StringComparison.Ordinal)) return;
        _calloutText = calloutText ?? "";
        InvalidateVisual();
    }

    /// <summary>供截图导出器与自动化测试冻结到指定动画时刻（秒）；传 null 恢复实时高刷。</summary>
    internal void SetAnimationTimeForTest(double? seconds)
    {
        _frozenTimeSeconds = seconds;
        SyncRenderLoop();
        InvalidateVisual();
    }

    public void StopAnimation()
    {
        if (_renderHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _renderHooked = false;
        }
        _stepClock.Stop();
    }

    private void SyncRenderLoop()
    {
        var shouldRun = IsLoaded
            && IsVisible
            && _frozenTimeSeconds is null
            && !MotionPreferences.IsReducedMotion;

        if (shouldRun)
        {
            if (!_stepClock.IsRunning) _stepClock.Start();
            if (!_renderHooked)
            {
                CompositionTarget.Rendering += OnCompositionRendering;
                _renderHooked = true;
            }
        }
        else if (_renderHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _renderHooked = false;
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!IsVisible || !IsLoaded)
        {
            StopAnimation();
            return;
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        var g = GetStepGeometry(_stepIndex);
        var reduced = MotionPreferences.IsReducedMotion && _frozenTimeSeconds is null;
        var elapsed = _frozenTimeSeconds ?? (reduced ? 1.0 : _stepClock.Elapsed.TotalSeconds);
        var sx = w / DesignWidth;
        var sy = h / DesignHeight;

        // 统一推入 2000×1333 设计坐标系变换，保证与底层原图 0.00px 严丝合缝
        dc.PushTransform(new ScaleTransform(sx, sy));
        try
        {
            DrawSpotlightScrim(dc, g);
            DrawTargetHighlight(dc, g, elapsed, reduced);
            DrawAnimatedArrow(dc, g, elapsed, reduced);
            DrawCalloutPill(dc, g, elapsed, reduced);
            if (_showLoupe && _sourceImage is not null)
            {
                DrawLoupe(dc, g, _sourceImage, elapsed, reduced);
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    private static void DrawSpotlightScrim(DrawingContext dc, GuideStepGeometry g)
    {
        var full = new RectangleGeometry(new Rect(0, 0, DesignWidth, DesignHeight));
        Geometry hole = g.IsCircularTarget
            ? new EllipseGeometry(g.TargetCenter, 58, 58)
            : g.RowAccentRect is { } row
                ? new RectangleGeometry(InflateRect(row, 16, 14), 28, 28)
                : new RectangleGeometry(InflateRect(g.TargetRect, 20, 14), 30, 30);

        var scrim = new CombinedGeometry(GeometryCombineMode.Exclude, full, hole);
        dc.DrawGeometry(DimScrimBrush, null, scrim);
    }

    private static void DrawTargetHighlight(DrawingContext dc, GuideStepGeometry g, double elapsed, bool reduced)
    {
        if (g.RowAccentRect is { } row)
        {
            var rowFill = new SolidColorBrush(Color.FromArgb(0x18, g.GlowColor.R, g.GlowColor.G, g.GlowColor.B));
            var rowPen = new Pen(new SolidColorBrush(Color.FromArgb(0x7A, g.AccentStart.R, g.AccentStart.G, g.AccentStart.B)), 2.6);
            dc.DrawRoundedRectangle(rowFill, rowPen, row, 14, 14);
        }

        // 两圈相位错开的扩散脉冲涟漪
        if (!reduced)
        {
            DrawRippleRing(dc, g, elapsed - 0.12, g.AccentMid, 5.2);
            DrawRippleRing(dc, g, elapsed - 0.90, g.AccentStart, 3.6);
        }

        // 核心呼吸光环（软外晕 + 饱和主圈 + 暖白细内环）
        var breath = reduced ? 1.0 : 1.0 + 0.055 * (0.5 - 0.5 * Math.Cos(elapsed * (Math.PI * 2.0 / 2.1)));
        dc.PushTransform(new ScaleTransform(breath, breath, g.TargetCenter.X, g.TargetCenter.Y));
        try
        {
            var outerGlowPen = new Pen(new SolidColorBrush(Color.FromArgb(0x42, g.GlowColor.R, g.GlowColor.G, g.GlowColor.B)), 16.0);
            var midGlowPen = new Pen(new SolidColorBrush(Color.FromArgb(0x6E, g.GlowColor.R, g.GlowColor.G, g.GlowColor.B)), 9.5);
            var coreFill = new SolidColorBrush(Color.FromArgb(0x2A, g.GlowColor.R, g.GlowColor.G, g.GlowColor.B));
            var corePen = new Pen(new SolidColorBrush(g.AccentMid), 5.6);
            var rimPen = new Pen(WhiteRimBrush, 1.9);

            DrawTargetShape(dc, g, null, outerGlowPen);
            DrawTargetShape(dc, g, null, midGlowPen);
            DrawTargetShape(dc, g, coreFill, corePen);
            DrawTargetShape(dc, g, null, rimPen);
        }
        finally
        {
            dc.Pop();
        }
    }

    private static void DrawRippleRing(DrawingContext dc, GuideStepGeometry g, double localTime, Color color, double strokeWidth)
    {
        if (localTime < 0) return;
        const double period = 2.1;
        var u = (localTime % period) / period;
        var eased = EaseOutExpo(u);
        var scale = 0.92 + eased * 1.15;
        var alpha = Math.Clamp((1.0 - u) * (1.0 - u) * 0.92, 0.0, 1.0);
        if (alpha <= 0.01) return;

        dc.PushTransform(new ScaleTransform(scale, scale, g.TargetCenter.X, g.TargetCenter.Y));
        try
        {
            var pen = new Pen(new SolidColorBrush(Color.FromArgb((byte)(alpha * 255), color.R, color.G, color.B)), strokeWidth);
            DrawTargetShape(dc, g, null, pen);
        }
        finally
        {
            dc.Pop();
        }
    }

    private static void DrawTargetShape(DrawingContext dc, GuideStepGeometry g, Brush? fill, Pen? pen)
    {
        if (g.IsCircularTarget)
        {
            var r = g.TargetRect.Width * 0.5;
            dc.DrawEllipse(fill, pen, g.TargetCenter, r, r);
        }
        else
        {
            dc.DrawRoundedRectangle(fill, pen, g.TargetRect, g.TargetCornerRadius, g.TargetCornerRadius);
        }
    }

    private static void DrawAnimatedArrow(DrawingContext dc, GuideStepGeometry g, double elapsed, bool reduced)
    {
        // 1. 曲线绘制生长（0..460ms）
        var drawProgress = reduced ? 1.0 : EaseOutQuart(Math.Clamp((elapsed - 0.04) / 0.44, 0.0, 1.0));
        if (drawProgress <= 0.01) return;

        // 2. 轻柔指向弹性微动（生长完成后持续 2.1s 周期轻点呼吸）
        var nudge = new Vector(0, 0);
        if (!reduced && elapsed > 0.50)
        {
            var phase = ((elapsed - 0.50) % 2.1) / 2.1;
            var pulse = 0.5 - 0.5 * Math.Cos(phase * Math.PI * 2.0);
            pulse = Math.Pow(pulse, 1.35);
            nudge = g.NudgeVector * pulse;
        }

        dc.PushTransform(new TranslateTransform(nudge.X, nudge.Y));
        try
        {
            var mainGeo = BuildQuadraticSubCurve(g.CurveStart, g.CurveControl, g.CurveEnd, 0.0, drawProgress);

            // 深投影层（高对比度，暗亮背景皆锐利）
            dc.PushTransform(new TranslateTransform(0, 6));
            dc.DrawGeometry(null, MakeRoundPen(Color.FromArgb(0x8A, 0x10, 0x0B, 0x08), 18.0), mainGeo);
            dc.Pop();

            // 双层外发光层（纯矢量无 BitmapEffect 卡顿）
            dc.DrawGeometry(null, MakeRoundPen(Color.FromArgb(0x36, g.GlowColor.R, g.GlowColor.G, g.GlowColor.B), 28.0), mainGeo);
            dc.DrawGeometry(null, MakeRoundPen(Color.FromArgb(0x64, g.GlowColor.R, g.GlowColor.G, g.GlowColor.B), 18.0), mainGeo);

            // 渐变主箭身
            var grad = new LinearGradientBrush
            {
                StartPoint = g.CurveStart,
                EndPoint = g.CurveEnd,
                MappingMode = BrushMappingMode.Absolute,
            };
            grad.GradientStops.Add(new GradientStop(g.AccentStart, 0.0));
            grad.GradientStops.Add(new GradientStop(g.AccentMid, 0.52));
            grad.GradientStops.Add(new GradientStop(g.AccentEnd, 1.0));

            var mainPen = new Pen(grad, 12.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawGeometry(null, mainPen, mainGeo);

            // 3. 沿曲线流动的暖白高光能量流 + 飞驰星光光粒
            if (!reduced && elapsed > 0.44)
            {
                const double flowPeriod = 1.75;
                var u = ((elapsed - 0.44) % flowPeriod) / flowPeriod;
                var easedU = EaseInOutCubic(u);
                var t1 = Math.Clamp(easedU, 0.0, 1.0);
                var t0 = Math.Clamp(t1 - 0.26, 0.0, t1);
                var fade = Math.Sin(Math.Clamp(u, 0.0, 1.0) * Math.PI);

                if (t1 - t0 > 0.01 && fade > 0.02)
                {
                    var shimmerGeo = BuildQuadraticSubCurve(g.CurveStart, g.CurveControl, g.CurveEnd, t0, t1);
                    var baseColor = g.StepNumber == 3 ? Color.FromRgb(0xF4, 0xFF, 0xF7) : Color.FromRgb(0xFF, 0xFB, 0xEE);
                    var shimmerPen = MakeRoundPen(Color.FromArgb((byte)(fade * 242), baseColor.R, baseColor.G, baseColor.B), 5.6);
                    dc.DrawGeometry(null, shimmerPen, shimmerGeo);
                }

                // 飞驰星光光粒（三层软径向光晕）
                if (fade > 0.04)
                {
                    var orbPt = EvalQuadratic(g.CurveStart, g.CurveControl, g.CurveEnd, t1);
                    var outerOrb = new SolidColorBrush(Color.FromArgb((byte)(fade * 95), g.AccentStart.R, g.AccentStart.G, g.AccentStart.B));
                    var midOrb = new SolidColorBrush(Color.FromArgb((byte)(fade * 175), 0xFF, 0xF8, 0xE2));
                    var coreOrb = new SolidColorBrush(Color.FromArgb((byte)(fade * 255), 0xFF, 0xFF, 0xFC));
                    dc.DrawEllipse(outerOrb, null, orbPt, 20.0, 20.0);
                    dc.DrawEllipse(midOrb, null, orbPt, 11.5, 11.5);
                    dc.DrawEllipse(coreOrb, null, orbPt, 6.2, 6.2);
                }
            }

            // 4. 箭尖羽翼（随曲线末端弹入张开）
            var headT = reduced ? 1.0 : Math.Clamp((elapsed - 0.25) / 0.30, 0.0, 1.0);
            if (headT > 0.01)
            {
                var headScale = reduced ? 1.0 : EaseOutBack(headT);
                var headAlpha = Math.Clamp(headT * 1.4, 0.0, 1.0);
                DrawArrowHead(dc, g, headScale, headAlpha);
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    private static void DrawArrowHead(DrawingContext dc, GuideStepGeometry g, double scale, double alpha)
    {
        // 末端切线方向：2*(P2 - P1)
        var tangent = g.CurveEnd - g.CurveControl;
        if (tangent.LengthSquared < 1e-6) return;
        tangent.Normalize();
        var normal = new Vector(-tangent.Y, tangent.X);

        const double wingLength = 42.0;
        const double wingSpread = 25.5;
        var tip = g.CurveEnd + tangent * 4.0;
        var left = tip - tangent * wingLength + normal * wingSpread;
        var right = tip - tangent * wingLength - normal * wingSpread;

        var headGeo = new StreamGeometry();
        using (var ctx = headGeo.Open())
        {
            ctx.BeginFigure(left, isFilled: false, isClosed: false);
            ctx.LineTo(tip, isStroked: true, isSmoothJoin: true);
            ctx.LineTo(right, isStroked: true, isSmoothJoin: true);
        }
        headGeo.Freeze();

        dc.PushTransform(new ScaleTransform(scale, scale, tip.X, tip.Y));
        try
        {
            var a = (byte)(alpha * 255);
            var glowA = (byte)(alpha * 110);
            var shadowA = (byte)(alpha * 138);

            dc.PushTransform(new TranslateTransform(0, 5));
            dc.DrawGeometry(null, MakeRoundPen(Color.FromArgb(shadowA, 0x10, 0x0B, 0x08), 16.0), headGeo);
            dc.Pop();

            dc.DrawGeometry(null, MakeRoundPen(Color.FromArgb(glowA, g.GlowColor.R, g.GlowColor.G, g.GlowColor.B), 22.0), headGeo);
            dc.DrawGeometry(null, MakeRoundPen(Color.FromArgb(a, g.AccentEnd.R, g.AccentEnd.G, g.AccentEnd.B), 12.0), headGeo);

            var innerHighlight = g.StepNumber == 3 ? GreenShimmerBrush : ShimmerBrush;
            var innerPen = new Pen(innerHighlight, 3.8)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            dc.PushOpacity(alpha * 0.90);
            dc.DrawGeometry(null, innerPen, headGeo);
            dc.Pop();
        }
        finally
        {
            dc.Pop();
        }
    }

    private void DrawCalloutPill(DrawingContext dc, GuideStepGeometry g, double elapsed, bool reduced)
    {
        var t = reduced ? 1.0 : EaseOutQuart(Math.Clamp((elapsed - 0.14) / 0.34, 0.0, 1.0));
        if (t <= 0.01) return;

        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var labelFt = new FormattedText(
            _calloutText,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            UiBoldTypeface,
            22.5,
            InkBrush,
            dip);

        // 动态按文案宽度适配胶囊宽度（中/英文皆不裁字且比例协调）
        var pillW = Math.Max(g.PillWidth, Math.Ceiling(labelFt.Width) + 88.0);
        const double pillH = 62.0;
        var pillX = Math.Clamp(g.PillTopLeft.X, 24.0, DesignWidth - pillW - 24.0);
        var pillY = g.PillTopLeft.Y + (1.0 - t) * 14.0;
        var rect = new Rect(pillX, pillY, pillW, pillH);

        dc.PushOpacity(t);
        try
        {
            // 软投影
            var shadowRect = new Rect(rect.X, rect.Y + 8, rect.Width, rect.Height);
            dc.DrawRoundedRectangle(LoupeShadowBrush, null, shadowRect, 31, 31);

            // 暖宣纸胶囊底与描边
            var borderPen = new Pen(new SolidColorBrush(g.PillBorder), 2.6);
            dc.DrawRoundedRectangle(PaperFillBrush, borderPen, rect, 31, 31);

            // 序号圆点
            var badgeCenter = new Point(rect.X + 34, rect.Y + pillH * 0.5);
            dc.DrawEllipse(new SolidColorBrush(g.BadgeFill), null, badgeCenter, 14.5, 14.5);

            var numFt = new FormattedText(
                g.StepNumber.ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                MonoBoldTypeface,
                16.5,
                PaperFillBrush,
                dip);
            dc.DrawText(numFt, new Point(badgeCenter.X - numFt.Width * 0.5, badgeCenter.Y - numFt.Height * 0.5));

            // 引导标签文案
            dc.DrawText(labelFt, new Point(rect.X + 62, rect.Y + (pillH - labelFt.Height) * 0.5));
        }
        finally
        {
            dc.Pop();
        }
    }

    private static void DrawLoupe(DrawingContext dc, GuideStepGeometry g, BitmapSource image, double elapsed, bool reduced)
    {
        var t = reduced ? 1.0 : EaseOutQuart(Math.Clamp((elapsed - 0.12) / 0.36, 0.0, 1.0));
        if (t <= 0.01) return;

        var lr = g.LoupeRect;
        var center = new Point(lr.X + lr.Width * 0.5, lr.Y + lr.Height * 0.5);
        var scale = 0.88 + 0.12 * t;

        dc.PushOpacity(t);
        try
        {
            // 细金/翠绿虚线牵引线
            var dashPen = new Pen(
                new SolidColorBrush(Color.FromArgb(0xD8, g.AccentStart.R, g.AccentStart.G, g.AccentStart.B)),
                3.0)
            {
                DashStyle = new DashStyle([3.0, 3.0], 0),
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            };
            dc.DrawLine(dashPen, g.LoupeConnectorStart, g.LoupeConnectorEnd);

            dc.PushTransform(new ScaleTransform(scale, scale, center.X, center.Y));
            try
            {
                Geometry clip = g.IsLoupeCircle
                    ? new EllipseGeometry(center, lr.Width * 0.5, lr.Height * 0.5)
                    : new RectangleGeometry(lr, 26, 26);

                // 外投影 + 暗底
                dc.PushTransform(new TranslateTransform(0, 10));
                dc.DrawGeometry(LoupeShadowBrush, null, clip);
                dc.Pop();
                dc.DrawGeometry(LoupeBgBrush, null, clip);

                // 裁切并按原图 2000×1333 同坐标系高清放大（目标高亮框同组绘制，0.00px 绝对对齐）
                dc.PushClip(clip);
                try
                {
                    var group = new TransformGroup();
                    group.Children.Add(new TranslateTransform(-g.LoupeFocalSource.X, -g.LoupeFocalSource.Y));
                    group.Children.Add(new ScaleTransform(g.LoupeZoom, g.LoupeZoom));
                    group.Children.Add(new TranslateTransform(center.X, center.Y));
                    dc.PushTransform(group);
                    try
                    {
                        dc.DrawImage(image, new Rect(0, 0, DesignWidth, DesignHeight));

                        var innerHighlightFill = new SolidColorBrush(Color.FromArgb(0x1E, g.GlowColor.R, g.GlowColor.G, g.GlowColor.B));
                        var innerHighlightPen = new Pen(new SolidColorBrush(g.AccentMid), 2.3);
                        if (g.IsCircularTarget)
                        {
                            dc.DrawEllipse(innerHighlightFill, innerHighlightPen, g.TargetCenter, 20, 20);
                        }
                        else
                        {
                            var inset = InflateRect(g.TargetRect, -3, -3);
                            dc.DrawRoundedRectangle(innerHighlightFill, innerHighlightPen, inset, Math.Max(6, g.TargetCornerRadius - 4), Math.Max(6, g.TargetCornerRadius - 4));
                        }
                    }
                    finally
                    {
                        dc.Pop();
                    }
                }
                finally
                {
                    dc.Pop();
                }

                // 暖白内框 + 主题细外框
                dc.DrawGeometry(null, new Pen(PaperFillBrush, 5.2), clip);
                var outerAccentPen = new Pen(new SolidColorBrush(Color.FromArgb(0xD0, g.BadgeFill.R, g.BadgeFill.G, g.BadgeFill.B)), 2.4);
                dc.DrawGeometry(null, outerAccentPen, clip);
            }
            finally
            {
                dc.Pop();
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    /// <summary>De Casteljau 二次贝塞尔曲线精确子区间裁切 [t0, t1]。</summary>
    internal static StreamGeometry BuildQuadraticSubCurve(Point p0, Point p1, Point p2, double t0, double t1)
    {
        t0 = Math.Clamp(t0, 0.0, 1.0);
        t1 = Math.Clamp(t1, t0, 1.0);

        // 先在 t1 截断 [0, t1]，再在 u = t0/t1 截断后半段
        var q0 = p0;
        var q1 = Lerp(p0, p1, t1);
        var q2 = EvalQuadratic(p0, p1, p2, t1);

        var u = t1 > 1e-6 ? t0 / t1 : 0.0;
        var s0 = EvalQuadratic(q0, q1, q2, u);
        var s1 = Lerp(q1, q2, u);
        var s2 = q2;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(s0, isFilled: false, isClosed: false);
            ctx.QuadraticBezierTo(s1, s2, isStroked: true, isSmoothJoin: true);
        }
        geo.Freeze();
        return geo;
    }

    internal static Point EvalQuadratic(Point p0, Point p1, Point p2, double t)
    {
        var inv = 1.0 - t;
        return new Point(
            inv * inv * p0.X + 2.0 * inv * t * p1.X + t * t * p2.X,
            inv * inv * p0.Y + 2.0 * inv * t * p1.Y + t * t * p2.Y);
    }

    private static Point Lerp(Point a, Point b, double t)
        => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private static Rect InflateRect(Rect r, double dx, double dy)
        => new(r.X - dx, r.Y - dy, Math.Max(0, r.Width + dx * 2), Math.Max(0, r.Height + dy * 2));

    private static Pen MakeRoundPen(Color color, double thickness) => new(new SolidColorBrush(color), thickness)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round,
    };

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static double EaseOutQuart(double x)
    {
        var inv = 1.0 - Math.Clamp(x, 0.0, 1.0);
        return 1.0 - inv * inv * inv * inv;
    }

    private static double EaseOutExpo(double x)
        => x >= 1.0 ? 1.0 : 1.0 - Math.Pow(2.0, -7.0 * Math.Clamp(x, 0.0, 1.0));

    private static double EaseInOutCubic(double x)
    {
        x = Math.Clamp(x, 0.0, 1.0);
        return x < 0.5 ? 4.0 * x * x * x : 1.0 - Math.Pow(-2.0 * x + 2.0, 3.0) / 2.0;
    }

    private static double EaseOutBack(double x)
    {
        const double c1 = 1.70158;
        const double c3 = c1 + 1.0;
        var t = Math.Clamp(x, 0.0, 1.0) - 1.0;
        return 1.0 + c3 * t * t * t + c1 * t * t;
    }
}
