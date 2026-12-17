using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Shima.Core;

namespace Shima.Rendering;

/// <summary>
/// 单数字独立滚轮时钟文本控件：时间跳变（如 10:00 → 10:01 或 10:59 → 11:00）时，
/// 仅发生变化的字符槽位执行垂直槽滚（旧字上滑淡出 + 新字从下方滑入，严密裁剪在行高内），
/// 未变化的字符保持完全静止，数字采用等宽表格式步进宽度以杜绝任何横向抖动。
/// 仅在存在活动弹簧时挂接 <see cref="CompositionTarget.Rendering"/>，停稳或卸载后立即摘除（空闲 0% CPU）。
/// </summary>
public sealed class RollingClockText : FrameworkElement
{
    private const double RollStiffness = 360.0;
    private const double RollDamping = 37.94733192202055; // 2 * sqrt(360): 临界阻尼，无过冲
    private const double SlideTravelRatio = 0.82;
    private const double MaxFrameDt = 0.05;
    private const double DefaultFrameDt = 1.0 / 120.0;

    private static readonly FontFamily DefaultClockFont = new("Microsoft YaHei UI, Segoe UI");
    private static readonly Brush DefaultClockForeground = CreateFrozenWhite();

    private static Brush CreateFrozenWhite()
    {
        var b = new SolidColorBrush(Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF));
        b.Freeze();
        return b;
    }

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(RollingClockText),
        new FrameworkPropertyMetadata(string.Empty, OnTextPropertyChanged));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground),
        typeof(Brush),
        typeof(RollingClockText),
        new FrameworkPropertyMetadata(DefaultClockForeground, OnAppearanceChanged));

    public static readonly DependencyProperty FontFamilyProperty = DependencyProperty.Register(
        nameof(FontFamily),
        typeof(FontFamily),
        typeof(RollingClockText),
        new FrameworkPropertyMetadata(DefaultClockFont, OnTypographyChanged));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize),
        typeof(double),
        typeof(RollingClockText),
        new FrameworkPropertyMetadata(15.0, OnTypographyChanged));

    public static readonly DependencyProperty FontWeightProperty = DependencyProperty.Register(
        nameof(FontWeight),
        typeof(FontWeight),
        typeof(RollingClockText),
        new FrameworkPropertyMetadata(FontWeights.Medium, OnTypographyChanged));

    public static readonly DependencyProperty AnimateTransitionsProperty = DependencyProperty.Register(
        nameof(AnimateTransitions),
        typeof(bool),
        typeof(RollingClockText),
        new FrameworkPropertyMetadata(true));

    private static readonly DependencyPropertyKey IsAnimatingPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsAnimating),
        typeof(bool),
        typeof(RollingClockText),
        new PropertyMetadata(false));

    public static readonly DependencyProperty IsAnimatingProperty = IsAnimatingPropertyKey.DependencyProperty;

    private sealed class CharSlot
    {
        public char OldChar;
        public char NewChar;
        public readonly SpringValue Spring = new(1.0, RollStiffness, RollDamping);
        public FormattedText? OldFormatted;
        public FormattedText? NewFormatted;
        public double SlotWidth;
        public bool IsAnimating;
    }

    private readonly List<CharSlot> _slots = [];
    private readonly Stopwatch _clock = new();
    private string _text = string.Empty;
    private bool _hasInitialText;
    private bool _suppressTextDpCallback;
    private bool _metricsDirty = true;
    private double _digitAdvance;
    private double _lineHeight;
    private double _totalWidth;
    private double _cachedPpd = 1.0;
    private Typeface? _cachedTypeface;
    private Brush? _cachedBrush;
    private double _cachedFontSize;
    private bool _isAnimating;
    private bool _renderHooked;
    private double _lastRenderSec;
    private RectangleGeometry? _sharedClipGeo;
    private double _lastClipX = double.NaN;
    private double _lastClipY = double.NaN;
    private double _lastClipW = double.NaN;
    private double _lastClipH = double.NaN;

    public RollingClockText()
    {
        ClipToBounds = true;
        Loaded += (_, _) => UpdateRenderHook();
        Unloaded += (_, _) => UnhookRender();
        IsVisibleChanged += (_, _) => UpdateRenderHook();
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

    public bool AnimateTransitions
    {
        get => (bool)GetValue(AnimateTransitionsProperty);
        set => SetValue(AnimateTransitionsProperty, value);
    }

    public bool IsAnimating => _isAnimating;

    internal bool IsRenderHookedForTest => _renderHooked;

    /// <summary>设置时钟文本；<paramref name="animate"/> 为真且字符数相同时仅对变化位启动独立滚轮动画。</summary>
    public void SetText(string text, bool animate = true)
    {
        var normalized = text ?? string.Empty;
        if (!string.Equals(Text, normalized, StringComparison.Ordinal))
        {
            _suppressTextDpCallback = true;
            try
            {
                SetCurrentValue(TextProperty, normalized);
            }
            finally
            {
                _suppressTextDpCallback = false;
            }
        }

        ApplyText(normalized, animate);
    }

    /// <summary>确定性单元测试步进接口：推进所有活动槽位的弹簧并按需收尾。</summary>
    public void StepAnimationForTest(double dtSeconds)
    {
        if (!double.IsFinite(dtSeconds) || dtSeconds <= 0.0) return;

        var clampedDt = Math.Min(dtSeconds, MaxFrameDt);
        var anyMoving = StepSlots(clampedDt);
        SetAnimatingState(anyMoving);
        if (!anyMoving) UnhookRender();
        InvalidateVisual();
    }

    /// <summary>返回当前各字符槽位的状态快照，用于测试验证仅变化数字在滚动。</summary>
    internal IReadOnlyList<(char OldChar, char NewChar, double Progress, bool IsAnimating)> GetSlotStatesForTest()
    {
        var list = new (char OldChar, char NewChar, double Progress, bool IsAnimating)[_slots.Count];
        for (var i = 0; i < _slots.Count; i++)
        {
            var s = _slots[i];
            list[i] = (s.OldChar, s.NewChar, s.Spring.Current, s.IsAnimating);
        }
        return list;
    }

    private static void OnTextPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var self = (RollingClockText)d;
        if (self._suppressTextDpCallback) return;

        var next = (e.NewValue as string) ?? string.Empty;
        self.ApplyText(next, self.AnimateTransitions && self._hasInitialText);
    }

    private static void OnAppearanceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var self = (RollingClockText)d;
        self._metricsDirty = true;
        self.InvalidateVisual();
    }

    private static void OnTypographyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var self = (RollingClockText)d;
        self._metricsDirty = true;
        self.InvalidateMeasure();
        self.InvalidateVisual();
    }

    private void ApplyText(string next, bool animate)
    {
        var canDiffAnimate = animate
            && _hasInitialText
            && _slots.Count == next.Length
            && next.Length > 0;

        if (!canDiffAnimate)
        {
            var prevWidth = _totalWidth;
            var lengthChanged = _slots.Count != next.Length;
            _text = next;
            _hasInitialText = true;

            _slots.Clear();
            for (var i = 0; i < next.Length; i++)
            {
                var ch = next[i];
                var slot = new CharSlot
                {
                    OldChar = ch,
                    NewChar = ch,
                    IsAnimating = false,
                };
                slot.Spring.SnapTo(1.0);
                _slots.Add(slot);
            }

            _metricsDirty = true;
            EnsureMetrics();
            SetAnimatingState(false);
            UnhookRender();

            if (lengthChanged || Math.Abs(_totalWidth - prevWidth) > 0.01)
                InvalidateMeasure();
            InvalidateVisual();
            return;
        }

        if (string.Equals(_text, next, StringComparison.Ordinal))
        {
            if (!animate && _isAnimating)
            {
                SnapAllSlots();
                SetAnimatingState(false);
                UnhookRender();
                InvalidateVisual();
            }
            return;
        }

        var oldWidth = _totalWidth;
        var anyGeometryChanged = false;
        var anyAnimating = false;
        _text = next;

        for (var i = 0; i < next.Length; i++)
        {
            var slot = _slots[i];
            var nextChar = next[i];

            if (slot.NewChar == nextChar)
            {
                if (slot.IsAnimating) anyAnimating = true;
                continue;
            }

            if (IsAsciiDigit(slot.NewChar) != IsAsciiDigit(nextChar) || !IsAsciiDigit(nextChar))
                anyGeometryChanged = true;

            slot.OldChar = slot.NewChar;
            slot.NewChar = nextChar;
            slot.OldFormatted = slot.NewFormatted;
            slot.NewFormatted = null;
            slot.Spring.SnapTo(0.0);
            slot.Spring.SetTarget(1.0);
            slot.IsAnimating = true;
            anyAnimating = true;
        }

        _metricsDirty = true;
        EnsureMetrics();
        SetAnimatingState(anyAnimating);
        UpdateRenderHook();

        if (anyGeometryChanged && Math.Abs(_totalWidth - oldWidth) > 0.01)
            InvalidateMeasure();

        InvalidateVisual();
    }

    private void SnapAllSlots()
    {
        for (var i = 0; i < _slots.Count; i++)
        {
            var s = _slots[i];
            s.Spring.SnapTo(1.0);
            s.IsAnimating = false;
        }
    }

    private bool StepSlots(double dt)
    {
        var anyMoving = false;
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (!slot.IsAnimating) continue;

            slot.Spring.Update(dt);
            if (slot.Spring.IsAtRest)
            {
                slot.Spring.SnapTo(1.0);
                slot.IsAnimating = false;
            }
            else
            {
                anyMoving = true;
            }
        }
        return anyMoving;
    }

    private void SetAnimatingState(bool animating)
    {
        if (_isAnimating == animating) return;
        _isAnimating = animating;
        SetValue(IsAnimatingPropertyKey, animating);
    }

    private void UpdateRenderHook()
    {
        if (_isAnimating && IsVisible)
        {
            HookRender();
        }
        else
        {
            UnhookRender();
        }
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
        _clock.Restart();
        _lastRenderSec = 0.0;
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
        if (!_isAnimating || !IsVisible)
        {
            UnhookRender();
            return;
        }

        var nowSec = _clock.Elapsed.TotalSeconds;
        var dt = _lastRenderSec <= 0.0 ? DefaultFrameDt : nowSec - _lastRenderSec;
        _lastRenderSec = nowSec;
        if (!double.IsFinite(dt) || dt <= 0.0) dt = DefaultFrameDt;
        if (dt > MaxFrameDt) dt = MaxFrameDt;

        var anyMoving = StepSlots(dt);
        SetAnimatingState(anyMoving);
        if (!anyMoving) UnhookRender();
        InvalidateVisual();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _metricsDirty = true;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        EnsureMetrics();
        var w = Math.Ceiling(_totalWidth);
        var h = Math.Ceiling(_lineHeight);
        return new Size(
            double.IsFinite(availableSize.Width) ? Math.Min(w, availableSize.Width) : w,
            double.IsFinite(availableSize.Height) ? Math.Min(h, availableSize.Height) : h);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_slots.Count == 0) return;

        EnsureMetrics();
        if (_lineHeight <= 0.0) return;

        var baseY = ActualHeight > 0.0 ? (ActualHeight - _lineHeight) / 2.0 : 0.0;
        var slideTravel = _lineHeight * SlideTravelRatio;
        var x = 0.0;

        var anyAnimating = false;
        for (var i = 0; i < _slots.Count; i++)
        {
            if (_slots[i].IsAnimating)
            {
                anyAnimating = true;
                break;
            }
        }

        if (anyAnimating)
        {
            var clip = GetOrUpdateClip(0.0, baseY, Math.Max(_totalWidth, ActualWidth), _lineHeight);
            dc.PushClip(clip);
        }

        try
        {
            for (var i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                var slotWidth = slot.SlotWidth;

                if (!slot.IsAnimating)
                {
                    if (slot.NewFormatted is { } staticFt)
                    {
                        var drawX = x + Math.Max(0.0, (slotWidth - staticFt.Width) / 2.0);
                        dc.DrawText(staticFt, new Point(drawX, baseY));
                    }
                    x += slotWidth;
                    continue;
                }

                var progress = Math.Clamp(slot.Spring.Current, 0.0, 1.0);
                var outOpacity = Math.Clamp(1.0 - (progress * 1.35), 0.0, 1.0);
                var inOpacity = Math.Clamp((progress - 0.08) / 0.85, 0.0, 1.0);

                if (outOpacity > 0.004 && slot.OldFormatted is { } oldFt && slot.OldChar != '\0')
                {
                    var outX = x + Math.Max(0.0, (slotWidth - oldFt.Width) / 2.0);
                    var outY = baseY - (progress * slideTravel);
                    dc.PushOpacity(outOpacity);
                    dc.DrawText(oldFt, new Point(outX, outY));
                    dc.Pop();
                }

                if (inOpacity > 0.004 && slot.NewFormatted is { } newFt && slot.NewChar != '\0')
                {
                    var inX = x + Math.Max(0.0, (slotWidth - newFt.Width) / 2.0);
                    var inY = baseY + ((1.0 - progress) * slideTravel);
                    dc.PushOpacity(inOpacity);
                    dc.DrawText(newFt, new Point(inX, inY));
                    dc.Pop();
                }

                x += slotWidth;
            }
        }
        finally
        {
            if (anyAnimating)
                dc.Pop();
        }
    }

    private RectangleGeometry GetOrUpdateClip(double x, double y, double w, double h)
    {
        if (_sharedClipGeo is null)
            _sharedClipGeo = new RectangleGeometry();

        if (!(Math.Abs(_lastClipX - x) <= 0.01)
            || !(Math.Abs(_lastClipY - y) <= 0.01)
            || !(Math.Abs(_lastClipW - w) <= 0.01)
            || !(Math.Abs(_lastClipH - h) <= 0.01))
        {
            _lastClipX = x;
            _lastClipY = y;
            _lastClipW = w;
            _lastClipH = h;
            _sharedClipGeo.Rect = new Rect(x, y, Math.Max(0.0, w), Math.Max(0.0, h));
        }

        return _sharedClipGeo;
    }

    private void EnsureMetrics()
    {
        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!double.IsFinite(ppd) || ppd <= 0.0) ppd = 1.0;

        var family = FontFamily ?? DefaultClockFont;
        var fontSize = double.IsFinite(FontSize) && FontSize > 0.0 ? FontSize : 15.0;
        var weight = FontWeight;
        var brush = Foreground ?? DefaultClockForeground;

        var typographyChanged = _cachedTypeface is null
            || Math.Abs(_cachedPpd - ppd) > 0.001
            || Math.Abs(_cachedFontSize - fontSize) > 0.001
            || !Equals(_cachedTypeface.FontFamily, family)
            || _cachedTypeface.Weight != weight
            || !ReferenceEquals(_cachedBrush, brush);

        if (!_metricsDirty && !typographyChanged) return;

        if (typographyChanged)
        {
            _cachedTypeface = new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal);
            _cachedPpd = ppd;
            _cachedFontSize = fontSize;
            _cachedBrush = brush;

            var maxDigitW = 0.0;
            var maxDigitH = 0.0;
            for (var d = '0'; d <= '9'; d++)
            {
                var ft = BuildGlyphText(d, _cachedTypeface, fontSize, brush, ppd);
                if (ft.WidthIncludingTrailingWhitespace > maxDigitW)
                    maxDigitW = ft.WidthIncludingTrailingWhitespace;
                if (ft.Height > maxDigitH)
                    maxDigitH = ft.Height;
            }

            _digitAdvance = Math.Ceiling(maxDigitW * 2.0) / 2.0;
            _lineHeight = maxDigitH;
        }

        var totalW = 0.0;
        for (var i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            if (typographyChanged || slot.NewFormatted is null)
            {
                slot.NewFormatted = slot.NewChar != '\0'
                    ? BuildGlyphText(slot.NewChar, _cachedTypeface!, fontSize, brush, ppd)
                    : null;
            }
            if (typographyChanged || (slot.IsAnimating && slot.OldFormatted is null && slot.OldChar != '\0'))
            {
                slot.OldFormatted = slot.OldChar != '\0'
                    ? BuildGlyphText(slot.OldChar, _cachedTypeface!, fontSize, brush, ppd)
                    : null;
            }

            if (IsAsciiDigit(slot.NewChar))
            {
                slot.SlotWidth = _digitAdvance;
            }
            else if (slot.NewFormatted is { } nonDigitFt)
            {
                slot.SlotWidth = nonDigitFt.WidthIncludingTrailingWhitespace;
            }
            else
            {
                slot.SlotWidth = 0.0;
            }

            totalW += slot.SlotWidth;
        }

        _totalWidth = totalW;
        _metricsDirty = false;
    }

    private static FormattedText BuildGlyphText(
        char ch, Typeface typeface, double fontSize, Brush brush, double pixelsPerDip) =>
        new(
            ch.ToString(),
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush,
            pixelsPerDip);

    private static bool IsAsciiDigit(char ch) => ch is >= '0' and <= '9';

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
}
