using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

/// <summary>
/// 歌词的一层（换句时两层轮流承担进场 / 退场）。自绘而不是 TextBlock + BlurEffect。
///
/// 理由是 WPF 的 <see cref="System.Windows.Media.Effects.BlurEffect"/> 只有一个各向同性的
/// <c>Radius</c>，做不出**只在水平方向**的模糊 —— 而那正是"横向拖影"观感的来源：
/// 垂直方向保持清晰，文字不是"失焦"，是"横着被抹开"。两者观感差别很大，
/// 各向同性模糊看着像没对上焦，方向性模糊才有速度感。
///
/// 实现是把同一行字画 N 份、各自水平偏移并按高斯权重分配不透明度，
/// 也就是手工做一次一维卷积。听起来贵，实际上：
/// - 采样点固定 2px 一个（<see cref="SampleStepDip"/>），份数随模糊强度伸缩，不模糊时只画一份；
/// - <see cref="FormattedText"/> 缓存着，N 份画的是同一组已排版好的 glyph；
/// - 只在换句那 ~300ms 里有多份。
///
/// 附带的好处：常态（不模糊）走的是**一次普通 DrawText**，没有 Effect 挂在元素上，
/// 因此不会像 BlurEffect 那样把 ClearType 降级成灰度抗锯齿。
/// </summary>
internal sealed class LyricLayer : FrameworkElement
{
    /// <summary>
    /// 采样间隔（DIP）。决定模糊看起来是"连续的"还是"几道重影"。
    ///
    /// 2px 是按内容定的，不是拍脑袋：中文笔画间距约 2–3px，
    /// 采样间隔一旦接近或超过它，叠加出来的就不是模糊而是能数得出来的重复笔画。
    /// 份数随 sigma 伸缩、间隔恒定，比"固定份数、间隔随 sigma 变大"稳得多。
    /// </summary>
    private const double SampleStepDip = 2.0;

    /// <summary>单侧采样范围取几倍 sigma。2σ 覆盖高斯 95% 的能量，再往外权重已可忽略。</summary>
    private const double SigmaSpan = 2.0;

    /// <summary>采样份数上限。sigma=12 时正好 25 份，再大也不必更密。</summary>
    private const int MaxSamples = 25;

    /// <summary>低于这个 sigma 就当作不模糊，直接画一份。</summary>
    private const double BlurEpsilon = 0.35;

    /// <summary>iOS 跑马灯巡航速度（DIP/s）。取 38 保证长句匀速推进，阅读舒适清晰。</summary>
    private const double ScrollSpeed = 38.0;

    /// <summary>新歌词刚切入时的句首短暂停留时长（秒），之后持续单向循环滚动不再停顿或回退。</summary>
    private const double PauseHeadSeconds = 0.8;

    /// <summary>无缝循环时前一句尾与后一句首之间的留白间距（DIP）。</summary>
    private const double LoopGap = 48.0;

    /// <summary>边缘透明羽化过渡长度（DIP）。</summary>
    private const double FadeLength = 14.0;

    private static readonly Color MaskOpaque = Color.FromArgb(255, 0, 0, 0);
    private static readonly Color MaskTransparent = Color.FromArgb(0, 0, 0, 0);
    private static readonly FontFamily DefaultFontFamily = new("Microsoft YaHei UI, Segoe UI");
    private static readonly LinearGradientBrush DefaultLeftMask;
    private static readonly LinearGradientBrush DefaultRightMask;
    private static readonly LinearGradientBrush DefaultBothMask;

    static LyricLayer()
    {
        (DefaultLeftMask, DefaultRightMask, DefaultBothMask) = BuildStaticMasks(340.0);
    }

    private static (LinearGradientBrush Left, LinearGradientBrush Right, LinearGradientBrush Both) BuildStaticMasks(double slotWidth)
    {
        var left = BuildMask(slotWidth, FadeLength, 0.0)!;
        var right = BuildMask(slotWidth, 0.0, FadeLength)!;
        var both = BuildMask(slotWidth, FadeLength, FadeLength)!;
        return (left, right, both);
    }

    private static LinearGradientBrush? BuildMask(double slotWidth, double leftFade, double rightFade)
    {
        if (leftFade <= 0 && rightFade <= 0) return null;

        var width = slotWidth > 1 ? slotWidth : 340.0;
        var leftFrac = Math.Clamp(leftFade / width, 0.0, 0.45);
        var rightFrac = Math.Clamp(rightFade / width, 0.0, 0.45);

        var stops = new GradientStopCollection();
        if (leftFrac > 0)
        {
            stops.Add(new GradientStop(MaskTransparent, 0.0));
            stops.Add(new GradientStop(MaskOpaque, leftFrac));
        }
        else
        {
            stops.Add(new GradientStop(MaskOpaque, 0.0));
        }

        if (rightFrac > 0)
        {
            stops.Add(new GradientStop(MaskOpaque, 1.0 - rightFrac));
            stops.Add(new GradientStop(MaskTransparent, 1.0));
        }
        else
        {
            stops.Add(new GradientStop(MaskOpaque, 1.0));
        }

        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, 0),
            EndPoint = new Point(width, 0),
            GradientStops = stops,
        };
        brush.Freeze();
        return brush;
    }

    private struct EdgeMaskCache
    {
        public double Width;
        public double LeftFade;
        public double RightFade;
        public LinearGradientBrush? Brush;
    }

    public LyricLayer()
    {
        ClipToBounds = true;
    }

    private FormattedText? _formatted;
    private FormattedText? _formattedSub;
    private FormattedText? _badge;
    private double _badgePop = 1;
    internal int RepeatCount { get; private set; } = 1;
    private double BadgeReserve => _badge is null ? 0 : Math.Ceiling(_badge.Width) + 21;
    internal double BadgedWidth => Math.Min(MaxTextWidth, (_formatted?.Width ?? 0) + BadgeReserve * 2);

    internal void SetRepeat(int count, double pop = 1)
    {
        count = Math.Max(1, count);
        if (RepeatCount == count && _badgePop == pop) return;
        if (count != RepeatCount)
        {
            RepeatCount = count;
            BuildBadge();
        }
        _badgePop = pop;
        InvalidateVisual();
    }

    private void BuildBadge()
    {
        _badge = RepeatCount > 1 ? Build($"×{RepeatCount}", 10.5, _pixelsPerDip, Foreground, DefaultFontFamily) : null;
        _badge?.SetFontWeight(FontWeights.SemiBold);
        _textOverflows = _formatted is not null && _formatted.Width > MaxTextWidth - BadgeReserve + 1;
    }
    private FontFamily? _builtFontFamily;
    private string _text = "";
    private string _sub = "";
    private double _fontSize = 14;
    private double _pixelsPerDip = 1;
    private double _blurSigma;
    private bool _textOverflows;
    private bool _subOverflows;
    private double _scrollTime;
    private double _maskWidth = 340.0;
    private LinearGradientBrush _leftMask = DefaultLeftMask;
    private LinearGradientBrush _rightMask = DefaultRightMask;
    private LinearGradientBrush _bothMask = DefaultBothMask;
    private EdgeMaskCache _mainFadeCache;
    private EdgeMaskCache _subFadeCache;

    /// <summary>文字画刷。须 Freeze。</summary>
    internal Brush? Foreground { get; set; }

    /// <summary>字体。</summary>
    internal FontFamily? FontFamily { get; set; }

    /// <summary>视口宽度上限，超过该宽度的长句自动开启平滑跑马灯。</summary>
    internal double MaxTextWidth { get; set; } = 340;

    /// <summary>第二行（译文）的画刷，比主行暗。须 Freeze。</summary>
    internal Brush? SubForeground { get; set; }

    /// <summary>第二行相对主行的字号比例。</summary>
    internal double SubScale { get; set; } = 0.82;

    /// <summary>两行之间的间距（DIP）。</summary>
    internal double LineGap { get; set; } = 2;

    /// <summary>当前有没有第二行。岛体据此决定要不要变高。</summary>
    internal bool HasSub => _formattedSub is not null;

    /// <summary>当前这层显示的文字。</summary>
    internal string Text => _text;

    internal double ScrollTime => _scrollTime;
    internal double PixelsPerDip => _pixelsPerDip;

    /// <summary>当前是否有任何一行超长并正在滚动。</summary>
    internal bool IsScrolling => (_formatted is not null && _textOverflows) || (_formattedSub is not null && _subOverflows);

    internal static double LineTrailingExtent(FormattedText line)
        => line.Width + Math.Max(0.0, -line.OverhangTrailing) + 1.0;

    private static double QuantizeFade(double rawFade)
    {
        if (rawFade <= 0.05) return 0.0;
        if (rawFade >= FadeLength - 0.05) return FadeLength;
        return Math.Round(rawFade * 2.0) / 2.0;
    }

    internal static (double LeftFade, double RightFade) ComputeEdgeFades(
        double lineX, double lineExtent, double slotWidth)
    {
        var hiddenLeft = Math.Max(0.0, -lineX);
        var hiddenRight = Math.Max(0.0, (lineX + lineExtent) - slotWidth);
        return (
            QuantizeFade(Math.Clamp(hiddenLeft, 0.0, FadeLength)),
            QuantizeFade(Math.Clamp(hiddenRight, 0.0, FadeLength)));
    }

    internal static (double LeftFade, double RightFade) ComputeMarqueeEdgeFades(double scrollDist)
    {
        if (scrollDist <= 0.0) return (0.0, FadeLength);
        return (
            QuantizeFade(Math.Clamp(scrollDist, 0.0, FadeLength)),
            FadeLength);
    }

    private static double ComputeLoopPeriod(FormattedText? line, bool overflows)
        => overflows && line is not null ? LineTrailingExtent(line) + LoopGap : 0.0;

    private static double ComputeScrollDistance(double scrollTime)
        => scrollTime <= PauseHeadSeconds ? 0.0 : (scrollTime - PauseHeadSeconds) * ScrollSpeed;

    internal void SetScrollTimeForTest(double seconds)
    {
        _scrollTime = double.IsFinite(seconds) && seconds >= 0 ? seconds : 0;
        InvalidateVisual();
    }

    internal (double PeriodMain, double PeriodSub, double LoopDuration, double PauseHead)
        GetMarqueeMetricsForTest(double slotWidth)
    {
        _ = slotWidth;
        var periodMain = ComputeLoopPeriod(_formatted, _textOverflows);
        var periodSub = ComputeLoopPeriod(_formattedSub, _subOverflows);
        var maxPeriod = Math.Max(periodMain, periodSub);
        return (periodMain, periodSub, maxPeriod > 0 ? maxPeriod / ScrollSpeed : 0.0, PauseHeadSeconds);
    }

    internal (double OffsetMain, double OffsetSub) GetScrollOffsetsForTest()
    {
        var scrollDist = ComputeScrollDistance(_scrollTime);
        var periodMain = ComputeLoopPeriod(_formatted, _textOverflows);
        var periodSub = ComputeLoopPeriod(_formattedSub, _subOverflows);
        return (
            periodMain > 0 ? scrollDist % periodMain : 0.0,
            periodSub > 0 ? scrollDist % periodSub : 0.0);
    }

    internal void AdvanceScroll(double dt)
    {
        if (!IsScrolling || !double.IsFinite(dt) || dt <= 0) return;

        var prevTime = _scrollTime;
        var nextTime = prevTime + dt;
        _scrollTime = nextTime;

        if (!(prevTime < PauseHeadSeconds && nextTime < PauseHeadSeconds))
        {
            InvalidateVisual();
        }
    }

    private (LinearGradientBrush LeftMask, LinearGradientBrush RightMask, LinearGradientBrush BothMask) GetStaticMasks(double slotWidth)
    {
        if (Math.Abs(slotWidth - 340.0) < 0.1) return (DefaultLeftMask, DefaultRightMask, DefaultBothMask);
        if (Math.Abs(slotWidth - _maskWidth) < 0.1) return (_leftMask, _rightMask, _bothMask);

        (_leftMask, _rightMask, _bothMask) = BuildStaticMasks(slotWidth);
        _maskWidth = slotWidth;
        return (_leftMask, _rightMask, _bothMask);
    }

    private LinearGradientBrush? GetMarqueeMask(
        double slotWidth, double scrollDist, ref EdgeMaskCache customCache)
    {
        var (leftFade, rightFade) = ComputeMarqueeEdgeFades(scrollDist);
        if (leftFade <= 0 && rightFade <= 0) return null;

        var (leftMask, rightMask, bothMask) = GetStaticMasks(slotWidth);
        if (leftFade <= 0 && rightFade >= FadeLength) return rightMask;
        if (leftFade >= FadeLength && rightFade <= 0) return leftMask;
        if (leftFade >= FadeLength && rightFade >= FadeLength) return bothMask;

        if (customCache.Brush is not null
            && Math.Abs(customCache.Width - slotWidth) < 0.1
            && customCache.LeftFade == leftFade
            && customCache.RightFade == rightFade)
        {
            return customCache.Brush;
        }

        var brush = BuildMask(slotWidth, leftFade, rightFade);
        customCache = new EdgeMaskCache
        {
            Width = slotWidth,
            LeftFade = leftFade,
            RightFade = rightFade,
            Brush = brush,
        };
        return brush;
    }

    /// <summary>
    /// 已排版的文字宽度（DIP），双行时取**较宽的那一行**。<c>0</c> 表示没有文字。
    /// 取 max 而不是主行宽度：译文常比原文长（"I don't wanna go" → "我不想走"反过来也有），
    /// 只按主行算的话译文会溢出岛体被裁掉。
    /// </summary>
    internal double TextWidth => Math.Max(Math.Max(_formatted?.Width ?? 0, BadgedWidth), _formattedSub?.Width ?? 0);

    /// <summary>当前的水平模糊强度。</summary>
    internal double BlurSigma => _blurSigma;

    /// <summary>
    /// 本句显示以来出现过的最大模糊强度，<see cref="SetText"/> 时归零。
    ///
    /// 存在的理由和 <c>SpringValue.PeakOvershoot</c> 一样：模糊只在换句那 100ms 里
    /// 由大变小，而探针限流 20fps，瞬时值**采不到峰**——读到 0.0 分不清是
    /// "已经走完了"还是"压根没模糊过"。峰值是累积量，任何采样频率都读得到。
    /// </summary>
    internal double PeakBlur { get; private set; }

    /// <summary>
    /// 换一句。会重建 <see cref="FormattedText"/>（排版一次），所以只在真的换句时调，
    /// 不要每帧调 —— 每帧变的是模糊与位移，那些不需要重新排版。
    /// </summary>
    internal void SetText(string text, string? sub, double fontSize, double pixelsPerDip)
    {
        var subText = sub ?? "";
        var effectiveFamily = FontFamily ?? DefaultFontFamily;

        if (_text == text && _sub == subText && Math.Abs(_fontSize - fontSize) < 0.01
            && Math.Abs(_pixelsPerDip - pixelsPerDip) < 0.001
            && Equals(_builtFontFamily, effectiveFamily))
        {
            return;
        }

        _text = text;
        _sub = subText;
        _fontSize = fontSize;
        _pixelsPerDip = pixelsPerDip;
        PeakBlur = 0;
        _scrollTime = 0;

        Rebuild();
        InvalidateVisual();
    }

    /// <summary>DPI 变化时刷新字体排版清晰度。</summary>
    public void SetPixelsPerDip(double pixelsPerDip)
    {
        if (!double.IsFinite(pixelsPerDip) || pixelsPerDip <= 0) return;
        if (Math.Abs(_pixelsPerDip - pixelsPerDip) < 0.001) return;

        _pixelsPerDip = pixelsPerDip;
        if (_text.Length > 0 || _sub.Length > 0)
        {
            Rebuild();
            InvalidateVisual();
        }
    }

    /// <summary>浅色/深色岛体切换更改 <see cref="Foreground"/> / <see cref="SubForeground"/> 后重建字形画刷，保留当前滚动进度。</summary>
    internal void RefreshBrushes()
    {
        if (_text.Length > 0 || _sub.Length > 0)
        {
            Rebuild();
        }
        InvalidateVisual();
    }

    private void Rebuild()
    {
        var family = FontFamily ?? DefaultFontFamily;
        _builtFontFamily = family;
        _formatted = _text.Length > 0 ? Build(_text, _fontSize, _pixelsPerDip, Foreground, family) : null;
        BuildBadge();
        _formattedSub = _sub.Length > 0
            ? Build(_sub, _fontSize * SubScale, _pixelsPerDip, SubForeground ?? Foreground, family)
            : null;
        _subOverflows = _formattedSub is not null && _formattedSub.Width > (MaxTextWidth + 1.0);

        if (OpacityMask is not null) OpacityMask = null;
    }

    /// <summary>
    /// 设置水平模糊强度（DIP）。每帧调，只重绘不重排版。
    ///
    /// 阈值 0.25 不是随手写的：<see cref="InvalidateVisual"/> 会让整个
    /// <see cref="OnRender"/> 重跑、十几个 DrawText 指令重建，而这是每帧都在调的。
    /// 模糊从峰值退到 0 大约跨 60 帧，每帧变化约 0.1 —— 阈值取 0.02 等于每帧都重建。
    /// 0.25 让重建降到约三分之一，而 sigma 差 0.25 在 6px 的模糊上肉眼分辨不出。
    /// 跳过的那几帧画的是上一次的 drawing，视觉上没有区别。
    /// </summary>
    internal void SetBlur(double sigma)
    {
        // 峰值先记，且不受下面的阈值影响 —— 阈值只是省重绘，不该让诊断也跟着失真
        if (sigma > PeakBlur) PeakBlur = sigma;

        // 归零必须精确落地，不能被阈值挡掉 —— 那会让动画停在"还剩一点糊"的状态
        var settled = sigma <= 0 && _blurSigma > 0;
        if (!settled && Math.Abs(_blurSigma - sigma) < 0.25) return;

        _blurSigma = sigma;
        InvalidateVisual();
    }

    private static FormattedText Build(
        string text, double fontSize, double pixelsPerDip, Brush? brush, FontFamily family)
    {
        var typeface = new Typeface(
            family,
            FontStyles.Normal,
            FontWeights.Normal,
            FontStretches.Normal);

        return new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush ?? Brushes.White,
            pixelsPerDip);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var text = _formatted;
        if (text is null || _text.Length == 0) return;

        // 整层已经透明就别画了。WPF 在 Opacity=0 时照样会调 OnRender，
        // 而这里最多要画 25 份 —— 换句结束后退场层正是这个状态（透明但模糊值仍是峰值）
        if (Opacity < 0.004) return;

        var sub = _formattedSub;

        // 两行时整体居中：总高 = 主行 + 间距 + 次行，从中间往上退一半。
        // 只把主行居中再往下挂次行的话，双行内容整体会偏下、上边挤着轮廓
        var totalHeight = sub is null ? text.Height : text.Height + LineGap + sub.Height;
        var top = (ActualHeight - totalHeight) / 2;
        var y = top;
        var subY = top + text.Height + LineGap;

        var slotWidth = ActualWidth > 0 ? ActualWidth : MaxTextWidth;
        var scrollDist = ComputeScrollDistance(_scrollTime);
        var mainWidth = Math.Max(1, slotWidth - BadgeReserve);
        var periodMain = ComputeLoopPeriod(text, _textOverflows || text.Width > mainWidth + 1);
        var periodSub = ComputeLoopPeriod(sub, _subOverflows);

        double x1 = periodMain > 0
            ? -(scrollDist % periodMain)
            : Math.Min((slotWidth - text.Width) / 2, mainWidth - text.Width);

        double subX1 = 0;
        if (sub is not null)
        {
            subX1 = periodSub > 0
                ? -(scrollDist % periodSub)
                : (slotWidth - sub.Width) / 2;
        }

        LinearGradientBrush? mainMask = periodMain > 0
            ? GetMarqueeMask(mainWidth, scrollDist, ref _mainFadeCache)
            : null;
        LinearGradientBrush? subMask = (sub is not null && periodSub > 0)
            ? GetMarqueeMask(slotWidth, scrollDist, ref _subFadeCache)
            : null;

        if (_badge is { } badge)
        {
            var right = periodMain > 0 ? mainWidth : x1 + text.Width;
            var center = new Point(right + 7 + (badge.Width + 12) / 2, y + text.Height / 2 - 1);
            var scale = .4 + .6 * _badgePop;
            dc.PushTransform(new ScaleTransform(scale, scale, center.X, center.Y));
            dc.PushOpacity(Math.Clamp(_badgePop, 0, 1));
            dc.PushOpacity(.14);
            dc.DrawRoundedRectangle(Foreground, null, new Rect(right + 7, center.Y - 8, badge.Width + 12, 16), 8, 8);
            dc.Pop();
            dc.PushOpacity(.85);
            dc.DrawText(badge, new Point(center.X - badge.Width / 2, center.Y - badge.Height / 2));
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        void DrawMain(int half, double sq, double total)
        {
            bool clip = _badge is not null && periodMain > 0;
            if (clip) dc.PushClip(new RectangleGeometry(new Rect(0, 0, mainWidth, ActualHeight)));
            DrawLine(dc, text, x1, y, mainWidth, periodMain, mainMask, half, sq, total);
            if (clip) dc.Pop();
        }

        if (_blurSigma < BlurEpsilon)
        {
            DrawMain(0, 0, 0);
            if (sub is not null)
                DrawLine(dc, sub, subX1, subY, slotWidth, periodSub, subMask, half: 0, twoSigmaSq: 0, total: 0);
            return;
        }

        // 一维高斯卷积：份数随 sigma 伸缩，间隔恒定 2px
        var half = Math.Min(MaxSamples / 2, (int)Math.Round(_blurSigma * SigmaSpan / SampleStepDip));
        if (half <= 0)
        {
            DrawMain(0, 0, 0);
            if (sub is not null)
                DrawLine(dc, sub, subX1, subY, slotWidth, periodSub, subMask, half: 0, twoSigmaSq: 0, total: 0);
            return;
        }

        var twoSigmaSq = 2 * _blurSigma * _blurSigma;

        // 先算归一化系数，否则模糊越强整体越暗 ——
        // 那会让"淡出"里混进一段本不该有的变暗，两个效果纠缠在一起说不清
        var total = 0.0;
        for (var i = -half; i <= half; i++)
        {
            var d = i * SampleStepDip;
            total += Math.Exp(-d * d / twoSigmaSq);
        }

        if (total <= 0)
        {
            DrawMain(0, 0, 0);
            if (sub is not null)
                DrawLine(dc, sub, subX1, subY, slotWidth, periodSub, subMask, half: 0, twoSigmaSq: 0, total: 0);
            return;
        }

        DrawMain(half, twoSigmaSq, total);
        if (sub is not null)
            DrawLine(dc, sub, subX1, subY, slotWidth, periodSub, subMask, half, twoSigmaSq, total);
    }

    private static void DrawLine(
        DrawingContext dc,
        FormattedText line,
        double x,
        double y,
        double slotWidth,
        double loopPeriod,
        LinearGradientBrush? mask,
        int half,
        double twoSigmaSq,
        double total)
    {
        if (mask is not null) dc.PushOpacityMask(mask);

        var extent = LineTrailingExtent(line);

        void DrawCopies(double shiftX)
        {
            var firstX = x + shiftX;
            if (firstX + extent > 0 && firstX < slotWidth)
                dc.DrawText(line, new Point(firstX, y));

            if (loopPeriod > 0)
            {
                var secondX = firstX + loopPeriod;
                if (secondX + extent > 0 && secondX < slotWidth)
                    dc.DrawText(line, new Point(secondX, y));
            }
        }

        try
        {
            if (half <= 0 || total <= 0)
            {
                DrawCopies(0.0);
                return;
            }

            for (var i = -half; i <= half; i++)
            {
                var d = i * SampleStepDip;
                var weight = Math.Exp(-d * d / twoSigmaSq) / total;

                // 权重太低的那几份画了也看不见，跳过省几次填充
                if (weight < 0.004) continue;

                // 每份都走 DrawText（字形位图缓存），避免 DrawGeometry 矢量填充的开销
                dc.PushOpacity(weight);
                DrawCopies(d);
                dc.Pop();
            }
        }
        finally
        {
            if (mask is not null) dc.Pop();
        }
    }

    /// <summary>歌词不接收鼠标 —— 点击要落到岛体上去切换展开。</summary>
    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
}
