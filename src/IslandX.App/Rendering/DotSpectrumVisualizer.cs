using System;
using System.Windows;
using System.Windows.Media;

namespace IslandX.Rendering;

/// <summary>
/// 灵动点模式放音乐时的「D3 · 悬空纯声波（Floating Naked Bars）」原生 120fps 矢量律动条：
/// 放歌时隐去灵动点底壳，直接在屏幕顶缘悬浮 11 根纺锤轮廓的专辑主色圆头频谱竖条，
/// 由 <see cref="Core.AudioPulse"/> 的 6 段实时 WASAPI FFT 映射为低音居中、中高音向两翼舒展的对称声波；
/// 依据当前桌面背景明暗（<c>lightSurfaceAmount</c>）自动调节色彩亮度与轻柔对比阴影，
/// 确保在纯白浏览器顶栏、深色桌面与彩色壁纸上皆清晰优雅；静止收敛后 0% CPU。
/// </summary>
internal sealed class DotSpectrumVisualizer : FrameworkElement
{
    internal const int BarCount = 11;
    internal const double DotVisualizerWidth = 68.0;
    internal const double DotVisualizerHeight = 14.0;

    internal const double BarWidth = 2.6;
    internal const double BarGap = 3.0;
    internal const double MinBarHeight = 3.0;
    internal const double MaxBarHeight = 12.6;

    private const double AttackRatePerSec = 34.0;
    private const double DecayRatePerSec = 16.0;
    private const double SettleEpsilon = 0.002;
    private const double RedrawEpsilon = 0.001;

    private static readonly float[] SpindleWeights =
        [0.52f, 0.68f, 0.82f, 0.93f, 0.98f, 1.00f, 0.98f, 0.93f, 0.82f, 0.68f, 0.52f];

    private readonly float[] _targets = new float[BarCount];
    private readonly float[] _display = new float[BarCount];

    private readonly Brush?[] _barBrushes = new Brush?[BarCount];
    private Brush? _shadowOuterBrush;
    private Brush? _shadowInnerBrush;
    private Color? _lastAccent;
    private double _lastLightSurface = -1.0;
    private bool _isSmoothing;

    internal bool IsSmoothing => _isSmoothing;
    internal float[] DisplayValuesForTest => _display;

    public DotSpectrumVisualizer()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
        SetAppearance(null, 0.0);
    }

    internal static double TotalBarsWidth => (BarCount * BarWidth) + ((BarCount - 1) * BarGap);

    /// <summary>
    /// 纯函数：将 AudioPulse 的 6 段对数 FFT 能量映射为 11 根低音居中、中高音向两翼递展的纺锤频谱目标值（0..1）。
    /// </summary>
    internal static void MapBandsTo11(ReadOnlySpan<float> bands, Span<float> dst)
    {
        if (dst.Length < BarCount)
            throw new ArgumentException($"Destination span must hold at least {BarCount} bars.", nameof(dst));

        if (bands.Length == 0)
        {
            dst[..BarCount].Clear();
            return;
        }

        static float ReadBand(ReadOnlySpan<float> src, int idx)
        {
            var clampedIdx = Math.Clamp(idx, 0, src.Length - 1);
            var raw = src[clampedIdx];
            return float.IsFinite(raw) ? Math.Clamp(raw, 0.0f, 1.0f) : 0.0f;
        }

        var b0 = ReadBand(bands, 0);
        var b1 = ReadBand(bands, 1);
        var b2 = ReadBand(bands, 2);
        var b3 = ReadBand(bands, 3);
        var b4 = ReadBand(bands, 4);
        var b5 = ReadBand(bands, 5);

        dst[0] = Math.Clamp(((0.35f * b4) + (0.65f * b5)) * SpindleWeights[0], 0.0f, 1.0f);
        dst[1] = Math.Clamp(((0.30f * b3) + (0.70f * b4)) * SpindleWeights[1], 0.0f, 1.0f);
        dst[2] = Math.Clamp(((0.30f * b2) + (0.70f * b3)) * SpindleWeights[2], 0.0f, 1.0f);
        dst[3] = Math.Clamp(((0.25f * b1) + (0.75f * b2)) * SpindleWeights[3], 0.0f, 1.0f);
        dst[4] = Math.Clamp(((0.30f * b0) + (0.70f * b1)) * SpindleWeights[4], 0.0f, 1.0f);
        dst[5] = Math.Clamp(((0.72f * b0) + (0.28f * b1)) * SpindleWeights[5], 0.0f, 1.0f);
        dst[6] = Math.Clamp(((0.40f * b0) + (0.60f * b1)) * SpindleWeights[6], 0.0f, 1.0f);
        dst[7] = Math.Clamp(((0.30f * b1) + (0.70f * b2)) * SpindleWeights[7], 0.0f, 1.0f);
        dst[8] = Math.Clamp(((0.35f * b2) + (0.65f * b3)) * SpindleWeights[8], 0.0f, 1.0f);
        dst[9] = Math.Clamp(((0.35f * b3) + (0.65f * b4)) * SpindleWeights[9], 0.0f, 1.0f);
        dst[10] = Math.Clamp(((0.40f * b4) + (0.60f * b5)) * SpindleWeights[10], 0.0f, 1.0f);
    }

    /// <summary>
    /// 按专辑封面主色与当前背景明暗更新双色渐变与对比柔影：
    /// <paramref name="lightSurfaceAmount"/> = 0 表示背景偏亮（常规岛为深黑壳），此时悬空竖条压深饱和以在白底清晰可读；
    /// <paramref name="lightSurfaceAmount"/> = 1 表示背景偏暗（常规岛为浅白壳），此时悬空竖条提亮通透以在暗底发光醒目。
    /// </summary>
    internal void SetAppearance(Color? accent, double lightSurfaceAmount)
    {
        var t = double.IsFinite(lightSurfaceAmount) ? Math.Clamp(lightSurfaceAmount, 0.0, 1.0) : 0.0;
        if (_barBrushes[0] is not null
            && _lastAccent == accent
            && Math.Abs(t - _lastLightSurface) < 0.01)
        {
            return;
        }

        _lastAccent = accent;
        _lastLightSurface = t;

        var (cOnLightBg1, cOnLightBg2) = ResolvePalette(accent, forDarkBackground: false);
        var (cOnDarkBg1, cOnDarkBg2) = ResolvePalette(accent, forDarkBackground: true);

        var leftColor = LerpColor(cOnLightBg1, cOnDarkBg1, t);
        var rightColor = LerpColor(cOnLightBg2, cOnDarkBg2, t);

        for (var i = 0; i < BarCount; i++)
        {
            var u = BarCount > 1 ? i / (double)(BarCount - 1) : 0.5;
            var barBrush = new SolidColorBrush(LerpColor(leftColor, rightColor, u));
            barBrush.Freeze();
            _barBrushes[i] = barBrush;
        }

        var outerAlpha = (byte)Math.Clamp(Math.Round(255.0 * Lerp(0.06, 0.18, t)), 0, 255);
        var innerAlpha = (byte)Math.Clamp(Math.Round(255.0 * Lerp(0.11, 0.30, t)), 0, 255);
        var shadowOuter = new SolidColorBrush(Color.FromArgb(outerAlpha, 0x0C, 0x0D, 0x12));
        var shadowInner = new SolidColorBrush(Color.FromArgb(innerAlpha, 0x0C, 0x0D, 0x12));
        shadowOuter.Freeze();
        shadowInner.Freeze();
        _shadowOuterBrush = shadowOuter;
        _shadowInnerBrush = shadowInner;

        InvalidateVisual();
    }

    internal void SetValues(float[] bands)
    {
        MapBandsTo11(bands ?? [], _targets);
        Array.Copy(_targets, _display, BarCount);
        _isSmoothing = false;
        InvalidateVisual();
    }

    internal void SetTargetsAndStep(float[] bands, double dtSeconds)
    {
        MapBandsTo11(bands ?? [], _targets);

        if (dtSeconds <= 0.0 || !double.IsFinite(dtSeconds))
        {
            Array.Copy(_targets, _display, BarCount);
            _isSmoothing = false;
            InvalidateVisual();
            return;
        }

        var dt = Math.Clamp(dtSeconds, 0.0, 0.05);
        var riseAlpha = (float)(1.0 - Math.Exp(-AttackRatePerSec * dt));
        var fallAlpha = (float)(1.0 - Math.Exp(-DecayRatePerSec * dt));

        var anyMoved = false;
        var anyPending = false;
        for (var i = 0; i < BarCount; i++)
        {
            var target = _targets[i];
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

    internal void Reset()
    {
        Array.Clear(_targets);
        Array.Clear(_display);
        _isSmoothing = false;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_barBrushes[0] is null) return;

        var totalW = TotalBarsWidth;
        var startX = (RenderSize.Width - totalW) * 0.5;
        var centerY = RenderSize.Height * 0.5;
        var radius = BarWidth * 0.5;

        // 1. 双层轻柔对比投影（外晕 + 近底影，零 GPU BlurEffect 开销，确保浅底与复杂壁纸下轮廓清晰且不生硬）
        if (_shadowOuterBrush is not null && _shadowInnerBrush is not null)
        {
            for (var i = 0; i < BarCount; i++)
            {
                var v = double.IsFinite(_display[i]) ? Math.Clamp(_display[i], 0.0, 1.0) : 0.0;
                var h = Math.Max(MinBarHeight, MinBarHeight + (v * (MaxBarHeight - MinBarHeight)));
                var x = startX + (i * (BarWidth + BarGap));
                var y = centerY - (h * 0.5);
                dc.DrawRoundedRectangle(
                    _shadowOuterBrush,
                    null,
                    new Rect(x - 1.1, y + 0.9, BarWidth + 2.2, h + 1.4),
                    radius + 1.1,
                    radius + 1.1);
                dc.DrawRoundedRectangle(
                    _shadowInnerBrush,
                    null,
                    new Rect(x - 0.4, y + 0.65, BarWidth + 0.8, h + 0.6),
                    radius + 0.4,
                    radius + 0.4);
            }
        }

        // 2. 主悬空圆头声波竖条（11 根沿横轴连续渐变）
        for (var i = 0; i < BarCount; i++)
        {
            var brush = _barBrushes[i];
            if (brush is null) continue;
            var v = double.IsFinite(_display[i]) ? Math.Clamp(_display[i], 0.0, 1.0) : 0.0;
            var h = Math.Max(MinBarHeight, MinBarHeight + (v * (MaxBarHeight - MinBarHeight)));
            var x = startX + (i * (BarWidth + BarGap));
            dc.DrawRoundedRectangle(
                brush,
                null,
                new Rect(x, centerY - (h * 0.5), BarWidth, h),
                radius,
                radius);
        }
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;

    internal static (Color Left, Color Right) ResolvePalette(Color? accent, bool forDarkBackground)
    {
        if (accent is not { } c)
        {
            return forDarkBackground
                ? (Color.FromRgb(0xF5, 0xF7, 0xFA), Color.FromRgb(0xB8, 0xD8, 0xFA))
                : (Color.FromRgb(0x1D, 0x1D, 0x20), Color.FromRgb(0x46, 0x52, 0x64));
        }

        RgbToHsl(c, out var h, out var s, out var l);
        if (s < 0.09)
        {
            return forDarkBackground
                ? (Color.FromRgb(0xF2, 0xF4, 0xF8), Color.FromRgb(0xCA, 0xD2, 0xDC))
                : (Color.FromRgb(0x20, 0x20, 0x24), Color.FromRgb(0x4A, 0x4E, 0x57));
        }

        var sat = forDarkBackground ? Math.Clamp(s * 1.10, 0.56, 0.92) : Math.Clamp(s * 1.12, 0.58, 0.88);
        var lum1 = forDarkBackground ? Math.Clamp(l, 0.70, 0.84) : Math.Clamp(l, 0.38, 0.52);
        var lum2 = forDarkBackground ? Math.Clamp(lum1 + 0.04, 0.72, 0.88) : Math.Clamp(lum1 + 0.05, 0.42, 0.56);
        var h2 = (h + 44.0) % 360.0;
        return (HslToRgb(h, sat, lum1), HslToRgb(h2, sat, lum2));
    }

    private static void RgbToHsl(Color c, out double h, out double s, out double l)
    {
        var r = c.R / 255.0;
        var g = c.G / 255.0;
        var b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        l = (max + min) * 0.5;
        var d = max - min;
        if (d < 1e-6)
        {
            h = 0.0;
            s = 0.0;
            return;
        }

        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        if (max == r) h = (((g - b) / d) + (g < b ? 6.0 : 0.0)) * 60.0;
        else if (max == g) h = (((b - r) / d) + 2.0) * 60.0;
        else h = (((r - g) / d) + 4.0) * 60.0;
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        var c = (1.0 - Math.Abs((2.0 * l) - 1.0)) * s;
        var x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
        var m = l - (c * 0.5);
        double r1, g1, b1;
        if (h < 60) (r1, g1, b1) = (c, x, 0);
        else if (h < 120) (r1, g1, b1) = (x, c, 0);
        else if (h < 180) (r1, g1, b1) = (0, c, x);
        else if (h < 240) (r1, g1, b1) = (0, x, c);
        else if (h < 300) (r1, g1, b1) = (x, 0, c);
        else (r1, g1, b1) = (c, 0, x);

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255.0), 0, 255));
    }

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    private static Color LerpColor(Color a, Color b, double t)
    {
        var k = Math.Clamp(t, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(a.R + ((b.R - a.R) * k)),
            (byte)Math.Round(a.G + ((b.G - a.G) * k)),
            (byte)Math.Round(a.B + ((b.B - a.B) * k)));
    }
}
