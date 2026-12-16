using System.Windows;
using System.Windows.Media;

namespace Shima.Rendering;

/// <summary>
/// 展开态里的迷你柱状图。天气用它画未来几小时的降水预报。
///
/// 与 <see cref="SpectrumBars"/> 分开而不是复用：那个是**每帧**跟着 FFT 跳的，
/// 有峰值跟踪、上升快下降慢的平滑、静止时的圆点占位；这个是一组静态数值，
/// 几分钟才换一次。硬凑到一起的话，两边的"下一步要做什么"会互相拖累。
/// </summary>
internal sealed class MiniChart : FrameworkElement
{
    /// <summary>柱子之间的间隙占单格宽度的比例。</summary>
    private const double GapRatio = 0.34;

    /// <summary>
    /// 零值柱子的可见高度（DIP）。
    ///
    /// 不画成零高：那样"没有降水"的时段会整段消失，柱状图变成断断续续的几根，
    /// 读不出"从哪一格开始下"。留一条底座，横轴才连得起来。
    /// </summary>
    private const double FloorHeight = 2.5;

    // 临界阻尼弹簧参数（ζ ≈ 1.00，无过冲、~240ms 平滑收敛，零堆分配）
    private const double SpringStiffness = 260.0;
    private const double SpringDamping = 32.25;
    private const double MaxSubStep = 1.0 / 240.0;
    private const double ValueEpsilon = 1e-5;
    private const double RestDelta = 0.0025;
    private const double RestSpeed = 0.015;

    private double[] _current = [];
    private double[] _target = [];
    private double[] _velocity = [];
    private bool _isAnimating;

    /// <summary>柱子画刷。须 Freeze。</summary>
    internal Brush? BarBrush { get; set; }

    /// <summary>零值底座的画刷，比柱子暗。须 Freeze。</summary>
    internal Brush? FloorBrush { get; set; }

    /// <summary>
    /// 高亮从第几格开始（含）到第几格结束（含）。<c>-1</c> 表示不高亮。
    /// 用来标出"这场雨"的区间 —— 光看柱子高低分不清哪几格算作一场。
    /// </summary>
    internal int HighlightFrom { get; set; } = -1;
    internal int HighlightTo { get; set; } = -1;

    /// <summary>柱状图是否仍在执行柱高插值动画（主渲染循环据此决定挂接或摘除）。</summary>
    internal bool IsAnimating => _isAnimating;

    /// <summary>当前柱子数量。</summary>
    internal int BarCount => _current.Length;

    /// <summary>供单元测试核验：不变刷新时零重绘触发。</summary>
    internal int VisualInvalidationsForTest { get; private set; }

    internal double GetCurrentValue(int index) =>
        (uint)index < (uint)_current.Length ? _current[index] : 0.0;

    internal double GetTargetValue(int index) =>
        (uint)index < (uint)_target.Length ? _target[index] : 0.0;

    /// <summary>换一组数据（默认立即就位）。值域 0–1，超出会被夹住。</summary>
    internal void SetValues(IReadOnlyList<double>? values) =>
        _ = SetData(values, HighlightFrom, HighlightTo, animate: false);

    /// <summary>
    /// 更新柱状图数据与高亮区间：
    /// - 数值与高亮区间完全一致：零重绘、不启动动画（返回当前 <see cref="IsAnimating"/>）；
    /// - 仅高亮区间变更：单次重绘，不晃动柱高；
    /// - 数值变化且 <paramref name="animate"/> 为真（同活动实时刷新）：保留旧柱高作为第 0 帧起点，
    ///   由 <see cref="Step(double)"/> 走临界阻尼弹簧平滑过渡至新目标，返回 <c>true</c> 通知挂接渲染循环。
    /// </summary>
    internal bool SetData(IReadOnlyList<double>? values, int highlightFrom, int highlightTo, bool animate)
    {
        if (values is null || values.Count == 0)
        {
            var highlightChangedEmpty = HighlightFrom != highlightFrom || HighlightTo != highlightTo;
            HighlightFrom = highlightFrom;
            HighlightTo = highlightTo;

            if (_target.Length == 0 && _current.Length == 0 && !_isAnimating)
            {
                if (highlightChangedEmpty) RequestRedraw();
                return false;
            }

            _current = [];
            _target = [];
            _velocity = [];
            _isAnimating = false;
            RequestRedraw();
            return false;
        }

        var count = values.Count;
        var highlightChanged = HighlightFrom != highlightFrom || HighlightTo != highlightTo;
        var sameLength = _target.Length == count;
        var valuesChanged = !sameLength;

        if (sameLength)
        {
            for (var i = 0; i < count; i++)
            {
                var next = Sanitize(values[i]);
                if (Math.Abs(_target[i] - next) > ValueEpsilon)
                {
                    valuesChanged = true;
                    break;
                }
            }
        }

        if (!valuesChanged)
        {
            if (highlightChanged)
            {
                HighlightFrom = highlightFrom;
                HighlightTo = highlightTo;
                RequestRedraw();
            }

            if (!animate && _isAnimating)
            {
                SnapToTarget();
            }

            return _isAnimating;
        }

        HighlightFrom = highlightFrom;
        HighlightTo = highlightTo;

        var canInterpolate = animate && _current.Length > 0;
        if (!canInterpolate)
        {
            if (_current.Length != count)
            {
                _current = new double[count];
                _target = new double[count];
                _velocity = new double[count];
            }

            for (var i = 0; i < count; i++)
            {
                var next = Sanitize(values[i]);
                _current[i] = next;
                _target[i] = next;
                _velocity[i] = 0.0;
            }

            _isAnimating = false;
            RequestRedraw();
            return false;
        }

        if (_current.Length != count)
        {
            var oldCurrent = _current;
            var oldLen = oldCurrent.Length;
            var newCurrent = new double[count];
            var newTarget = new double[count];
            var newVelocity = new double[count];

            for (var i = 0; i < count; i++)
            {
                var srcIdx = oldLen == 1 ? 0 : (int)Math.Round(i * (oldLen - 1.0) / Math.Max(1.0, count - 1.0));
                newCurrent[i] = oldCurrent[Math.Clamp(srcIdx, 0, oldLen - 1)];
                newTarget[i] = Sanitize(values[i]);
            }

            _current = newCurrent;
            _target = newTarget;
            _velocity = newVelocity;
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                _target[i] = Sanitize(values[i]);
            }
        }

        var anyDiff = false;
        for (var i = 0; i < count; i++)
        {
            if (Math.Abs(_current[i] - _target[i]) > ValueEpsilon || Math.Abs(_velocity[i]) > RestSpeed)
            {
                anyDiff = true;
                break;
            }
        }

        _isAnimating = anyDiff;
        if (highlightChanged || !anyDiff)
        {
            if (!anyDiff)
            {
                for (var i = 0; i < count; i++)
                {
                    _current[i] = _target[i];
                    _velocity[i] = 0.0;
                }
            }
            RequestRedraw();
        }

        return _isAnimating;
    }

    /// <summary>推进一帧临界阻尼柱高插值；全部停稳后返回 <c>false</c>。</summary>
    internal bool Step(double dt)
    {
        if (!_isAnimating) return false;
        if (_current.Length == 0 || _current.Length != _target.Length)
        {
            _isAnimating = false;
            return false;
        }

        if (!double.IsFinite(dt) || dt <= 0) return _isAnimating;
        if (dt > 0.1) dt = 0.1;

        var anyMoving = false;
        var count = _current.Length;

        for (var i = 0; i < count; i++)
        {
            var cur = _current[i];
            var tgt = _target[i];
            var vel = _velocity[i];

            if (Math.Abs(cur - tgt) < RestDelta && Math.Abs(vel) < RestSpeed)
            {
                _current[i] = tgt;
                _velocity[i] = 0.0;
                continue;
            }

            var remaining = dt;
            while (remaining > 0)
            {
                var step = Math.Min(remaining, MaxSubStep);
                var force = (-SpringStiffness * (cur - tgt)) - (SpringDamping * vel);
                vel += force * step;
                cur += vel * step;
                remaining -= step;
            }

            cur = Math.Clamp(cur, 0.0, 1.0);

            if (Math.Abs(cur - tgt) < RestDelta && Math.Abs(vel) < RestSpeed)
            {
                _current[i] = tgt;
                _velocity[i] = 0.0;
            }
            else
            {
                _current[i] = cur;
                _velocity[i] = vel;
                anyMoving = true;
            }
        }

        _isAnimating = anyMoving;
        RequestRedraw();
        return _isAnimating;
    }

    /// <summary>立即收敛至目标柱高（用于无动画快照切换）。</summary>
    internal void SnapToTarget()
    {
        if (!_isAnimating) return;

        var count = Math.Min(_current.Length, _target.Length);
        for (var i = 0; i < count; i++)
        {
            _current[i] = _target[i];
            _velocity[i] = 0.0;
        }

        _isAnimating = false;
        RequestRedraw();
    }

    private static double Sanitize(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;

    private void RequestRedraw()
    {
        VisualInvalidationsForTest++;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_current.Length == 0) return;

        var w = ActualWidth;
        var h = ActualHeight;
        if (!double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0) return;

        var slot = w / _current.Length;
        var barWidth = Math.Max(1.5, slot * (1 - GapRatio));
        var radius = Math.Min(barWidth / 2, 2.5);

        for (var i = 0; i < _current.Length; i++)
        {
            var raw = _current[i];
            var value = double.IsFinite(raw) ? Math.Clamp(raw, 0, 1) : 0;

            // 底座保证空时段也看得见，横轴才连得起来
            var barHeight = Math.Max(FloorHeight, value * h);
            var x = (i * slot) + ((slot - barWidth) / 2);
            var y = h - barHeight;

            var inRange = HighlightFrom >= 0 && i >= HighlightFrom && i <= HighlightTo;
            var brush = value <= 0.001 && !inRange ? FloorBrush : BarBrush;
            if (brush is null) continue;

            dc.DrawRoundedRectangle(
                brush, null,
                new Rect(x, y, barWidth, barHeight),
                radius, radius);
        }
    }

    /// <summary>图表不接收鼠标 —— 点击要落到岛体上去。</summary>
    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
}
