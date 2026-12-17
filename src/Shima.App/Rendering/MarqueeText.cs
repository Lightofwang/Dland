using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Shima.Rendering;

/// <summary>
/// 单行平滑跑马灯文本控件（供 AGY 额度胶囊与长标题等场景使用）：
/// - 宿主可设 <see cref="DrivenExternally"/> 改由其渲染循环调用 <see cref="Step"/> 推进（遵循宿主限帧），否则自挂回调兜底；
/// - 文本宽度 &lt;= 可用视口宽度时：在 x=0 静态绘制，不挂接 <see cref="CompositionTarget.Rendering"/>（0% 空闲 CPU）且无边缘遮罩；
/// - 文本溢出视口时：边缘使用透明羽化渐变（无丑陋的 "..." 截断），首停约 1.2s 后以 32 DIP/s 向左平滑无缝循环滚动（间隔 36 DIP），
///   滚回起点再次短暂停留；隐藏、卸载、暂停或文本缩窄时立即摘除渲染回调。
/// </summary>
internal sealed class MarqueeText : FrameworkElement
{
    private const double InitialDwellSeconds = 1.2;
    private const double ScrollSpeedDipPerSec = 32.0;
    private const double LoopGapDip = 36.0;
    private const double FadeLengthDip = 12.0;
    private const double OverflowToleranceDip = 0.5;
    private const double MaxFrameDt = 0.05;
    private const double DefaultFrameDt = 1.0 / 120.0;

    private static readonly Color MaskOpaque = Color.FromArgb(255, 0, 0, 0);
    private static readonly Color MaskTransparent = Color.FromArgb(0, 0, 0, 0);
    private static readonly FontFamily DefaultMarqueeFont = new("Microsoft YaHei UI, Segoe UI");
    private static readonly Brush DefaultMarqueeForeground = CreateFrozenForeground();

    private static Brush CreateFrozenForeground()
    {
        var b = new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
        b.Freeze();
        return b;
    }

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(MarqueeText),
        new FrameworkPropertyMetadata(string.Empty, OnContentChanged));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground),
        typeof(Brush),
        typeof(MarqueeText),
        new FrameworkPropertyMetadata(DefaultMarqueeForeground, OnAppearanceChanged));

    public static readonly DependencyProperty FontFamilyProperty = DependencyProperty.Register(
        nameof(FontFamily),
        typeof(FontFamily),
        typeof(MarqueeText),
        new FrameworkPropertyMetadata(DefaultMarqueeFont, OnTypographyChanged));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize),
        typeof(double),
        typeof(MarqueeText),
        new FrameworkPropertyMetadata(12.0, OnTypographyChanged));

    public static readonly DependencyProperty FontWeightProperty = DependencyProperty.Register(
        nameof(FontWeight),
        typeof(FontWeight),
        typeof(MarqueeText),
        new FrameworkPropertyMetadata(FontWeights.Medium, OnTypographyChanged));

    private struct EdgeMaskCache
    {
        public double Width;
        public double LeftFade;
        public double RightFade;
        public LinearGradientBrush? Brush;
    }

    private readonly Stopwatch _clock = new();
    private FormattedText? _formatted;
    private Typeface? _cachedTypeface;
    private CultureInfo? _cachedCulture;
    private Brush? _cachedBrush;
    private string _cachedText = string.Empty;
    private double _cachedFontSize;
    private double _cachedPpd = 1.0;
    private double _textWidth;
    private double _lineExtent;
    private double _lineHeight;
    private double _emptyLineHeight;
    private bool _overflows;
    private bool _paused;
    private bool _renderHooked;
    private bool _drivenExternally;
    private bool _externalFramesWanted;
    private double _cycleTime;
    private double _lastRenderSec;
    private EdgeMaskCache _maskCache;

    public MarqueeText()
    {
        ClipToBounds = true;
        Loaded += (_, _) =>
        {
            EvaluateOverflowState(resetPhase: false);
            UpdateRenderHook();
        };
        Unloaded += (_, _) => UnhookRender();
        IsVisibleChanged += (_, _) => UpdateRenderHook();
        SizeChanged += (_, _) =>
        {
            EvaluateOverflowState(resetPhase: false);
            UpdateRenderHook();
            InvalidateVisual();
        };
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public FontFamily FontFamily
    {
        get => (FontFamily)GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontWeight FontWeight
    {
        get => (FontWeight)GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public bool IsScrolling => _overflows && !_paused && _formatted is not null;

    public double ScrollOffset
    {
        get
        {
            var period = LoopPeriod;
            if (!_overflows || period <= 0.0) return 0.0;
            if (_cycleTime <= InitialDwellSeconds) return 0.0;

            return ((_cycleTime - InitialDwellSeconds) * ScrollSpeedDipPerSec) % period;
        }
    }

    private double TotalScrollDistance
        => !_overflows || _cycleTime <= InitialDwellSeconds
            ? 0.0
            : (_cycleTime - InitialDwellSeconds) * ScrollSpeedDipPerSec;

    internal bool IsRenderHookedForTest => _renderHooked;
    internal int TextLayoutsForTest { get; private set; }
    internal int EmptyLayoutsForTest { get; private set; }

    /// <summary>
    /// 由宿主渲染循环外部驱动：为 true 时不再自挂 <see cref="CompositionTarget.Rendering"/>，
    /// 由宿主每帧调用 <see cref="Step"/>（遵循宿主的限帧分频）；需要帧时触发 <see cref="FramesRequested"/> 唤醒宿主循环。
    /// 默认 false：无宿主驱动的场景保留自挂回调兜底。
    /// </summary>
    public bool DrivenExternally
    {
        get => _drivenExternally;
        set
        {
            if (_drivenExternally == value) return;
            _drivenExternally = value;
            _externalFramesWanted = false;
            if (value) UnhookRender();
            UpdateRenderHook();
        }
    }

    /// <summary>外部驱动模式下当前是否需要宿主继续推帧（正在滚动且可见）。</summary>
    public bool NeedsFrames => IsScrolling && IsVisible;

    /// <summary>外部驱动模式下由"无需推帧"转为"需要推帧"时触发，宿主据此挂接渲染循环。</summary>
    public event Action? FramesRequested;

    /// <summary>外部驱动模式下由宿主渲染循环每帧调用，按宿主帧间隔推进滚动相位。</summary>
    public void Step(double dtSeconds)
    {
        if (!NeedsFrames)
        {
            _externalFramesWanted = false;
            return;
        }

        if (!double.IsFinite(dtSeconds) || dtSeconds <= 0.0) return;
        if (dtSeconds > MaxFrameDt) dtSeconds = MaxFrameDt;
        AdvanceClock(dtSeconds);
    }

    private double LoopPeriod => _overflows && _lineExtent > 0.0 ? _lineExtent + LoopGapDip : 0.0;

    public void Pause()
    {
        if (_paused) return;
        _paused = true;
        UnhookRender();
    }

    public void Resume()
    {
        if (!_paused) return;
        _paused = false;
        EvaluateOverflowState(resetPhase: false);
        UpdateRenderHook();
    }

    public double MeasureTextWidthForTest()
    {
        EnsureFormatted();
        return _textWidth;
    }

    public void StepAnimationForTest(double dtSeconds)
    {
        if (!double.IsFinite(dtSeconds) || dtSeconds <= 0.0) return;

        EnsureFormatted();
        EvaluateOverflowState(resetPhase: false);
        if (!IsScrolling) return;

        AdvanceClock(dtSeconds);
    }

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var self = (MarqueeText)d;
        self._cycleTime = 0.0;
        self._formatted = null;
        self.EnsureFormatted();
        self.EvaluateOverflowState(resetPhase: true);
        self.UpdateRenderHook();
        self.InvalidateMeasure();
        self.InvalidateVisual();
    }

    private static void OnAppearanceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var self = (MarqueeText)d;
        if (Equals(self._cachedCulture, CultureInfo.CurrentUICulture))
        {
            self.EnsureFormatted();
        }
        else
        {
            self.EvaluateOverflowState(resetPhase: false);
            self.UpdateRenderHook();
            self.InvalidateMeasure();
        }
        self.InvalidateVisual();
    }

    private static void OnTypographyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var self = (MarqueeText)d;
        self._formatted = null;
        self.EnsureFormatted();
        self.EvaluateOverflowState(resetPhase: true);
        self.UpdateRenderHook();
        self.InvalidateMeasure();
        self.InvalidateVisual();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == WidthProperty || e.Property == MaxWidthProperty)
        {
            EvaluateOverflowState(resetPhase: false);
            UpdateRenderHook();
            InvalidateVisual();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _formatted = null;
        EnsureFormatted();
        EvaluateOverflowState(resetPhase: false);
        UpdateRenderHook();
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        EnsureFormatted();
        var w = Math.Ceiling(_textWidth);
        var h = Math.Ceiling(_lineHeight > 0.0 ? _lineHeight : FontSize * 1.35);

        return new Size(
            double.IsFinite(availableSize.Width) ? Math.Min(w, availableSize.Width) : w,
            double.IsFinite(availableSize.Height) ? Math.Min(h, availableSize.Height) : h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        EvaluateOverflowState(resetPhase: false, explicitWidth: arranged.Width);
        UpdateRenderHook();
        return arranged;
    }

    private void AdvanceClock(double dtSeconds)
    {
        var period = LoopPeriod;
        if (period <= 0.0) return;

        var prev = _cycleTime;
        var next = prev + dtSeconds;

        // 防止长时间连续运行浮点累积失真：在已完成首次停留且已过左缘淡入期后，
        // 按整圈周期无缝回折，确保回环零停顿、零左缘闪烁。
        var scrollDuration = period / ScrollSpeedDipPerSec;
        var wrapFloor = InitialDwellSeconds + scrollDuration;
        if (scrollDuration > 0.0 && next >= wrapFloor + scrollDuration)
            next = wrapFloor + ((next - wrapFloor) % scrollDuration);

        _cycleTime = next;

        if (!(prev < InitialDwellSeconds && next < InitialDwellSeconds))
        {
            InvalidateVisual();
        }
    }

    private double ResolveViewportWidth(double? explicitWidth = null)
    {
        if (explicitWidth is { } ew && ew > 0.5) return ew;
        if (ActualWidth > 0.5) return ActualWidth;
        if (!double.IsNaN(Width) && Width > 0.5) return Width;
        if (double.IsFinite(MaxWidth) && MaxWidth > 0.5) return MaxWidth;
        return 0.0;
    }

    private void EvaluateOverflowState(bool resetPhase, double? explicitWidth = null)
    {
        EnsureFormatted();
        var viewport = ResolveViewportWidth(explicitWidth);
        var nextOverflow = _formatted is not null && viewport > 0.5 && _textWidth > viewport + OverflowToleranceDip;

        if (nextOverflow != _overflows || resetPhase)
        {
            _overflows = nextOverflow;
            if (!nextOverflow || resetPhase)
                _cycleTime = 0.0;
        }
    }

    private void UpdateRenderHook()
    {
        if (_drivenExternally)
        {
            // 外部驱动：不自挂回调，仅在转入需要推帧时通知宿主唤醒其（已限帧的）渲染循环
            var wanted = NeedsFrames;
            var rising = wanted && !_externalFramesWanted;
            _externalFramesWanted = wanted;
            if (rising) FramesRequested?.Invoke();
            return;
        }

        if (IsScrolling && IsVisible)
        {
            HookRender();
        }
        else
        {
            UnhookRender();
        }
    }

    private void HookRender()
    {
        if (_renderHooked || _drivenExternally) return;
        _renderHooked = true;
        _clock.Restart();
        _lastRenderSec = 0.0;
        CompositionTarget.Rendering += OnCompositionTargetRendering;
    }

    private void UnhookRender()
    {
        _externalFramesWanted = false;
        if (!_renderHooked) return;
        _renderHooked = false;
        _clock.Stop();
        CompositionTarget.Rendering -= OnCompositionTargetRendering;
    }

    private void OnCompositionTargetRendering(object? sender, EventArgs e)
    {
        if (!IsScrolling || !IsVisible)
        {
            UnhookRender();
            return;
        }

        var nowSec = _clock.Elapsed.TotalSeconds;
        var dt = _lastRenderSec <= 0.0 ? DefaultFrameDt : nowSec - _lastRenderSec;
        _lastRenderSec = nowSec;
        if (!double.IsFinite(dt) || dt <= 0.0) dt = DefaultFrameDt;
        if (dt > MaxFrameDt) dt = MaxFrameDt;

        AdvanceClock(dt);
    }

    private void EnsureFormatted()
    {
        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!double.IsFinite(ppd) || ppd <= 0.0) ppd = 1.0;

        var text = Text ?? string.Empty;
        var family = FontFamily ?? DefaultMarqueeFont;
        var fontSize = double.IsFinite(FontSize) && FontSize > 0.0 ? FontSize : 12.0;
        var weight = FontWeight;
        var brush = Foreground ?? DefaultMarqueeForeground;
        var culture = CultureInfo.CurrentUICulture;

        if (_cachedTypeface is null
            || !Equals(_cachedTypeface.FontFamily, family)
            || _cachedTypeface.Weight != weight
            || _cachedFontSize != fontSize
            || _cachedPpd != ppd
            || !Equals(_cachedCulture, culture))
        {
            _cachedTypeface = new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal);
            _cachedPpd = ppd;
            _cachedFontSize = fontSize;
            _cachedCulture = culture;
            _formatted = null;
            _emptyLineHeight = 0.0;
        }

        // 换色只改已有文字的绘制属性，保留排版、滚动相位与羽化遮罩。
        if (_formatted is not null && string.Equals(_cachedText, text, StringComparison.Ordinal))
        {
            if (!ReferenceEquals(_cachedBrush, brush))
            {
                _formatted.SetForegroundBrush(brush);
                _cachedBrush = brush;
            }
            return;
        }

        _cachedText = text;

        if (string.IsNullOrEmpty(text))
        {
            _formatted = null;
            _cachedBrush = null;
            _textWidth = 0.0;
            _lineExtent = 0.0;
            if (_emptyLineHeight <= 0.0)
            {
                EmptyLayoutsForTest++;
                _emptyLineHeight = new FormattedText(
                    "Ag", culture, FlowDirection.LeftToRight, _cachedTypeface, fontSize, brush, ppd).Height;
            }
            _lineHeight = _emptyLineHeight;
            return;
        }

        TextLayoutsForTest++;
        var ft = new FormattedText(
            text,
            culture,
            FlowDirection.LeftToRight,
            _cachedTypeface,
            fontSize,
            brush,
            ppd);

        _formatted = ft;
        _cachedBrush = brush;
        _textWidth = ft.WidthIncludingTrailingWhitespace;
        _lineExtent = ft.Width + Math.Max(0.0, -ft.OverhangTrailing) + 0.5;
        _lineHeight = ft.Height;
    }

    protected override void OnRender(DrawingContext dc)
    {
        EnsureFormatted();
        var ft = _formatted;
        if (ft is null || string.IsNullOrEmpty(_cachedText)) return;

        var slotWidth = ResolveViewportWidth();
        if (slotWidth <= 0.5) slotWidth = _textWidth;

        var y = ActualHeight > 0.0 ? (ActualHeight - ft.Height) / 2.0 : 0.0;

        if (!_overflows)
        {
            dc.DrawText(ft, new Point(0.0, y));
            return;
        }

        var offset = ScrollOffset;
        var period = LoopPeriod;
        var (leftFade, rightFade) = ComputeEdgeFades(TotalScrollDistance);
        var mask = GetOrBuildMask(slotWidth, leftFade, rightFade);

        if (mask is not null) dc.PushOpacityMask(mask);
        try
        {
            var firstX = -offset;
            if (firstX + _lineExtent > 0.0 && firstX < slotWidth)
                dc.DrawText(ft, new Point(firstX, y));

            if (period > 0.0)
            {
                var secondX = firstX + period;
                if (secondX + _lineExtent > 0.0 && secondX < slotWidth)
                    dc.DrawText(ft, new Point(secondX, y));
            }
        }
        finally
        {
            if (mask is not null) dc.Pop();
        }
    }

    private static (double LeftFade, double RightFade) ComputeEdgeFades(double totalScrollDistance)
    {
        if (totalScrollDistance <= 0.05)
            return (0.0, FadeLengthDip);

        var left = QuantizeFade(Math.Clamp(totalScrollDistance, 0.0, FadeLengthDip));
        return (left, FadeLengthDip);
    }

    private static double QuantizeFade(double rawFade)
    {
        if (rawFade <= 0.05) return 0.0;
        if (rawFade >= FadeLengthDip - 0.05) return FadeLengthDip;
        return Math.Round(rawFade * 2.0) / 2.0;
    }

    private LinearGradientBrush? GetOrBuildMask(double slotWidth, double leftFade, double rightFade)
    {
        if (leftFade <= 0.0 && rightFade <= 0.0) return null;

        if (_maskCache.Brush is not null
            && Math.Abs(_maskCache.Width - slotWidth) < 0.1
            && _maskCache.LeftFade == leftFade
            && _maskCache.RightFade == rightFade)
        {
            return _maskCache.Brush;
        }

        var width = slotWidth > 1.0 ? slotWidth : 160.0;
        var leftFrac = Math.Clamp(leftFade / width, 0.0, 0.45);
        var rightFrac = Math.Clamp(rightFade / width, 0.0, 0.45);

        var stops = new GradientStopCollection();
        if (leftFrac > 0.0)
        {
            stops.Add(new GradientStop(MaskTransparent, 0.0));
            stops.Add(new GradientStop(MaskOpaque, leftFrac));
        }
        else
        {
            stops.Add(new GradientStop(MaskOpaque, 0.0));
        }

        if (rightFrac > 0.0)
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

        _maskCache = new EdgeMaskCache
        {
            Width = slotWidth,
            LeftFade = leftFade,
            RightFade = rightFade,
            Brush = brush,
        };
        return brush;
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
}
