using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

/// <summary>
/// 收起态右侧的频谱竖条。
///
/// 自绘而不是摆 6 个 Rectangle：每帧都要改高度，走布局系统的话
/// 每次都会触发一轮 Measure/Arrange —— 那正是形变期最贵的开销。
/// 这里尺寸固定，只 InvalidateVisual 重画。
/// </summary>
internal sealed class SpectrumBars : FrameworkElement
{
    private const double DefaultBarWidth = 3;
    private const double DefaultBarGap = 2;
    private const double DefaultMinBarHeight = 3;
    internal const double DefaultMaxBarHeight = 22;
    private const double AttackRatePerSec = 42.0;
    private const double DecayRatePerSec = 18.0;
    private const double SettleEpsilon = 0.002;
    private const double RedrawEpsilon = 0.001;

    private float[] _values = [];
    private float[] _display = [];
    private Brush? _brush;
    private bool _isSmoothing;

    /// <summary>频谱条是否仍在向目标高度平滑收敛（静音回落至圆点期间保持 120fps，归位即停 0% CPU）。</summary>
    internal bool IsSmoothing => _isSmoothing;

    internal float[] DisplayValuesForTest => _display;

    /// <summary>单根频谱条宽度（DIP）。默认 3，右侧 32×32 分离小球可用更紧凑尺寸。</summary>
    internal double BarWidth { get; set; } = DefaultBarWidth;

    /// <summary>相邻频谱条间距（DIP）。</summary>
    internal double BarGap { get; set; } = DefaultBarGap;

    /// <summary>静止时的最小圆点高度（DIP）。</summary>
    internal double MinBarHeight { get; set; } = DefaultMinBarHeight;

    /// <summary>条数由数据决定；控件宽度据此算出。</summary>
    internal static double WidthFor(int bars, double barWidth = DefaultBarWidth, double barGap = DefaultBarGap)
        => bars <= 0 ? 0 : (bars * barWidth) + ((bars - 1) * barGap);

    /// <summary>竖条的最大高度（DIP）。默认 22 适配 40/54 DIP 主胶囊，留足清晰跳动行程。</summary>
    internal double MaxBarHeight { get; set; } = DefaultMaxBarHeight;

    /// <summary>将归一化能量（0..1）线性映射到竖条高度（MinBarHeight..MaxBarHeight），消除低能量死区。</summary>
    internal double ComputeBarHeight(double normalizedValue)
    {
        var v = double.IsFinite(normalizedValue) ? Math.Clamp(normalizedValue, 0.0, 1.0) : 0.0;
        var span = Math.Max(0.0, MaxBarHeight - MinBarHeight);
        return MinBarHeight + (v * span);
    }

    /// <summary>用封面主色画条，null 时回落为半透明白。</summary>
    internal void SetAccent(Color? accent)
    {
        var color = accent ?? Color.FromRgb(220, 224, 232);
        var brush = new LinearGradientBrush(
            Color.FromArgb(0xFF, color.R, color.G, color.B),
            Color.FromArgb(0xB0, color.R, color.G, color.B),
            new Point(0, 1),
            new Point(0, 0));

        brush.Freeze();
        _brush = brush;
        InvalidateVisual();
    }

    internal void SetValues(float[] values)
    {
        var next = values ?? [];
        if (ReferenceEquals(_values, next) && !_isSmoothing && _display.Length == next.Length) return;
        _values = next;
        EnsureDisplayBuffer(next.Length);
        for (var i = 0; i < next.Length; i++)
            _display[i] = float.IsFinite(next[i]) ? Math.Clamp(next[i], 0.0f, 1.0f) : 0.0f;
        _isSmoothing = false;
        InvalidateVisual();
    }

    /// <summary>
    /// 120fps 逐帧平滑插值更新：输入最新 FFT 目标快照并按 dt 独立指数包络逼近（上升利落、回落丝滑），
    /// 零堆分配且仅在高度有可见变化时重绘，收敛到位后立即停止占用渲染帧。
    /// </summary>
    internal void SetTargetsAndStep(float[] targets, double dtSeconds)
    {
        var next = targets ?? [];
        if (next.Length == 0)
        {
            if (_display.Length > 0 || _isSmoothing)
            {
                _values = [];
                _display = [];
                _isSmoothing = false;
                InvalidateVisual();
            }
            return;
        }

        if (dtSeconds <= 0.0 || !double.IsFinite(dtSeconds))
        {
            SetValues(next);
            return;
        }

        _values = next;
        var resized = EnsureDisplayBuffer(next.Length);
        var dt = Math.Clamp(dtSeconds, 0.0, 0.05);
        var riseAlpha = (float)(1.0 - Math.Exp(-AttackRatePerSec * dt));
        var fallAlpha = (float)(1.0 - Math.Exp(-DecayRatePerSec * dt));

        var anyMoved = resized;
        var anyPending = false;
        for (var i = 0; i < next.Length; i++)
        {
            var target = float.IsFinite(next[i]) ? Math.Clamp(next[i], 0.0f, 1.0f) : 0.0f;
            var cur = _display[i];
            var diff = target - cur;
            if (MathF.Abs(diff) <= SettleEpsilon)
            {
                if (cur != target)
                {
                    if (MathF.Abs(target - cur) > RedrawEpsilon) anyMoved = true;
                    _display[i] = target;
                }
                continue;
            }

            var alpha = diff > 0.0f ? riseAlpha : fallAlpha;
            var updated = cur + (diff * alpha);
            if (MathF.Abs(target - updated) <= SettleEpsilon)
            {
                updated = target;
            }
            else
            {
                anyPending = true;
            }

            if (MathF.Abs(updated - cur) > RedrawEpsilon) anyMoved = true;
            _display[i] = updated;
        }

        _isSmoothing = anyPending;
        if (anyMoved) InvalidateVisual();
    }

    private bool EnsureDisplayBuffer(int length)
    {
        if (_display.Length == length) return false;
        _display = length == 0 ? [] : new float[length];
        return true;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (_display.Length == 0 || _brush is null) return;

        var totalWidth = WidthFor(_display.Length, BarWidth, BarGap);
        var startX = (RenderSize.Width - totalWidth) / 2;
        var centerY = RenderSize.Height / 2;
        var radius = BarWidth / 2;

        for (var i = 0; i < _display.Length; i++)
        {
            // 静止时留一排小圆点；有声后从 MinBarHeight 连续线性展开至 MaxBarHeight，消除低能量死区
            var height = ComputeBarHeight(_display[i]);
            var x = startX + (i * (BarWidth + BarGap));

            drawingContext.DrawRoundedRectangle(
                _brush,
                null,
                new Rect(x, centerY - (height / 2), BarWidth, height),
                radius,
                radius);
        }
    }

    /// <summary>纯装饰，不参与命中测试。</summary>
    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
}
