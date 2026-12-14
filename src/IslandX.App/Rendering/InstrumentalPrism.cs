using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using IslandX.Core;

namespace IslandX.Rendering;

/// <summary>
/// 纯音乐专属「圣殿光棱 / 琉璃圣光」（EN-3 / ZH-3）自绘元素：
/// 鎏金水平光轴自正中延展、两端点亮四角星芒、中央浮现英文宽字距 <c>I N S T R U M E N T A L</c>
/// 或中文衬线「纯音乐 · 请欣赏」，伴随柔和封面取色琉璃扫光与微金尘；
/// 暂停 / 隐藏 / 减少动画时零多余渲染，深浅双主题连续插值自适应。
/// </summary>
internal sealed class InstrumentalPrism : FrameworkElement
{
    internal const string EnglishInscription = "I N S T R U M E N T A L";
    internal const string ChineseInscription = "纯音乐 · 请欣赏";

    private static readonly FontFamily EnFont = new("Segoe UI Variable, Segoe UI, Microsoft YaHei UI");
    private static readonly FontFamily ZhSerifFont = new("Songti SC, STSong, SimSun, Georgia, Microsoft YaHei UI");
    private static readonly Geometry UnitStar = Freeze(Geometry.Parse("M0,-1 L0.28,-0.28 L1,0 L0.28,0.28 L0,1 L-0.28,0.28 L-1,0 L-0.28,-0.28 Z"));

    private static readonly Color DarkGold = Color.FromRgb(0xF5, 0xCE, 0x86);
    private static readonly Color LightGold = Color.FromRgb(0xAE, 0x76, 0x2A);
    private static readonly Color DarkInk = Color.FromRgb(0xFF, 0xF5, 0xDE);
    private static readonly Color LightInk = Color.FromRgb(0x2A, 0x24, 0x19);
    private static readonly Color DefaultAccent = Color.FromRgb(0x52, 0xA8, 0xF5);

    private double _mix;
    private double _age;
    private double _spanWidth = 220;
    private double _lightAmount;
    private bool _isZh;
    private Color _accent = DefaultAccent;
    private bool _reducedMotion;
    private double _pixelsPerDip = 1.0;

    private FormattedText? _cachedText;
    private bool _cachedTextIsZh;
    private double _cachedTextLight = -1;
    private double _cachedTextPpd = -1;

    internal double Mix => _mix;
    internal string CurrentInscription => _isZh ? ChineseInscription : EnglishInscription;

    internal static double PreferredSlotWidth(bool isZh, double pixelsPerDip)
    {
        var ppd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1.0;
        var ft = BuildInscription(isZh, lightAmount: 0, ppd);
        // 两侧各留至少 36px 容纳鎏金光轴与四角星芒，整体胶囊约 330~344px
        return Math.Clamp(Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + 84.0, 212.0, 260.0);
    }

    internal void UpdateState(
        double mix,
        double ageSeconds,
        double spanWidth,
        double lightAmount,
        bool isZh,
        Color? accentColor,
        bool reducedMotion,
        double pixelsPerDip)
    {
        var clampedMix = Math.Clamp(mix, 0.0, 1.0);
        var clampedLight = Math.Clamp(lightAmount, 0.0, 1.0);
        var validSpan = double.IsFinite(spanWidth) && spanWidth > 40 ? spanWidth : 210.0;
        var validPpd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1.0;
        var resolvedAccent = accentColor ?? DefaultAccent;

        var changed = Math.Abs(clampedMix - _mix) > 0.0005
            || Math.Abs(ageSeconds - _age) > 0.0005
            || Math.Abs(validSpan - _spanWidth) > 0.5
            || Math.Abs(clampedLight - _lightAmount) > 0.005
            || isZh != _isZh
            || resolvedAccent != _accent
            || reducedMotion != _reducedMotion
            || Math.Abs(validPpd - _pixelsPerDip) > 0.01;

        if (!changed) return;

        _mix = clampedMix;
        _age = ageSeconds;
        _spanWidth = validSpan;
        _lightAmount = clampedLight;
        _isZh = isZh;
        _accent = resolvedAccent;
        _reducedMotion = reducedMotion;
        _pixelsPerDip = validPpd;

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_mix <= 0.001) return;

        var w = ActualWidth > 1 ? ActualWidth : _spanWidth;
        var h = ActualHeight > 1 ? ActualHeight : 40.0;
        var cx = w / 2.0;
        var cy = h / 2.0;

        var beamIn = Smooth(Ramp(_mix, 0.16, 0.72));
        var textIn = Smooth(Ramp(_mix, 0.42, 0.95));
        if (beamIn <= 0.001) return;

        var gold = LerpColor(DarkGold, LightGold, _lightAmount);
        var usableSpan = Math.Clamp(_spanWidth, 80.0, w);
        var leftBound = cx - (usableSpan / 2.0) + 6.0;
        var rightBound = cx + (usableSpan / 2.0) - 6.0;
        var halfSpan = Math.Max(12.0, ((rightBound - leftBound) / 2.0) * beamIn);

        // 1. 柔和琉璃棱镜扫光（仅在播放且未开启减少动画时缓缓掠过）
        if (!_reducedMotion)
        {
            var sweepU = ((_age * 0.16) + 0.15) % 1.0;
            var sweepX = leftBound - 40.0 + ((rightBound - leftBound + 80.0) * sweepU);
            var sweepW = 110.0;
            var prismBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0.35),
            };
            var accentAlpha = (byte)Math.Clamp((int)Math.Round((_lightAmount > 0.5 ? 28 : 38) * beamIn), 0, 255);
            var goldAlpha = (byte)Math.Clamp((int)Math.Round((_lightAmount > 0.5 ? 42 : 52) * beamIn), 0, 255);
            prismBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, _accent.R, _accent.G, _accent.B), 0.0));
            prismBrush.GradientStops.Add(new GradientStop(Color.FromArgb(accentAlpha, _accent.R, _accent.G, _accent.B), 0.35));
            prismBrush.GradientStops.Add(new GradientStop(Color.FromArgb(goldAlpha, gold.R, gold.G, gold.B), 0.55));
            prismBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, gold.R, gold.G, gold.B), 1.0));
            prismBrush.Freeze();

            dc.DrawRectangle(prismBrush, null, new Rect(sweepX - (sweepW / 2.0), 0, sweepW, h));
        }

        var ft = EnsureInscription();
        var textW = ft.WidthIncludingTrailingWhitespace;
        var gapHalf = ((textW / 2.0) + 10.0) * textIn;

        // 2. 鎏金水平光轴（从正中向两侧舒展并被铭文自然留白分开）
        if (halfSpan > gapHalf + 4.0)
        {
            var linePen = new Pen(MakeBrush(gold, 0.58 * beamIn), 0.85);
            linePen.Freeze();
            dc.DrawLine(linePen, new Point(cx - halfSpan + 5.0, cy), new Point(cx - gapHalf, cy));
            dc.DrawLine(linePen, new Point(cx + gapHalf, cy), new Point(cx + halfSpan - 5.0, cy));
        }

        // 3. 两端四角星芒（轻微呼吸闪烁；减少动画时稳定常亮）
        var twinkle = _reducedMotion ? 0.90 : 0.72 + (0.28 * Math.Sin(_age * 2.8));
        var starBrush = MakeBrush(gold, 0.92 * beamIn * twinkle);
        var starR = 3.8 * beamIn;
        DrawStar(dc, starBrush, cx - halfSpan + 2.0, cy, starR);
        DrawStar(dc, starBrush, cx + halfSpan - 2.0, cy, starR);

        // 4. 中央铭文（EN: I N S T R U M E N T A L / ZH: 纯音乐 · 请欣赏）
        if (textIn > 0.005)
        {
            dc.PushOpacity(textIn);
            dc.DrawText(ft, new Point(cx - (textW / 2.0), cy - (ft.Height / 2.0) + 0.4));
            dc.Pop();

            // 5. 4 粒微金尘沿柔波缓缓飘移（减少动画时跳过）
            if (!_reducedMotion && rightBound > leftBound + 16.0)
            {
                for (var i = 0; i < 4; i++)
                {
                    var u = ((_age * 0.12) + (i * 0.27)) % 1.0;
                    var mx = (leftBound + 6.0) + ((rightBound - leftBound - 12.0) * u);
                    var my = cy + (Math.Sin((u * Math.PI * 3.0) + i) * 10.5);
                    var ma = Math.Sin(u * Math.PI) * 0.62 * textIn;
                    if (ma > 0.02)
                    {
                        dc.DrawEllipse(MakeBrush(gold, ma), null, new Point(mx, my), 1.1, 1.1);
                    }
                }
            }
        }
    }

    private FormattedText EnsureInscription()
    {
        if (_cachedText is not null
            && _cachedTextIsZh == _isZh
            && Math.Abs(_cachedTextLight - _lightAmount) < 0.01
            && Math.Abs(_cachedTextPpd - _pixelsPerDip) < 0.01)
        {
            return _cachedText;
        }

        _cachedText = BuildInscription(_isZh, _lightAmount, _pixelsPerDip);
        _cachedTextIsZh = _isZh;
        _cachedTextLight = _lightAmount;
        _cachedTextPpd = _pixelsPerDip;
        return _cachedText;
    }

    private static FormattedText BuildInscription(bool isZh, double lightAmount, double pixelsPerDip)
    {
        var ink = LerpColor(DarkInk, LightInk, lightAmount);
        var brush = new SolidColorBrush(ink);
        brush.Freeze();

        var text = isZh ? ChineseInscription : EnglishInscription;
        var typeface = isZh
            ? new Typeface(ZhSerifFont, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal)
            : new Typeface(EnFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var fontSize = isZh ? 13.0 : 9.8;

        return new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush,
            pixelsPerDip);
    }

    private static void DrawStar(DrawingContext dc, Brush brush, double x, double y, double radius)
    {
        if (radius <= 0.1) return;
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new ScaleTransform(radius, radius));
        dc.DrawGeometry(brush, null, UnitStar);
        dc.Pop();
        dc.Pop();
    }

    internal static Color ResolveGoldForTheme(double lightAmount)
        => LerpColor(DarkGold, LightGold, Math.Clamp(lightAmount, 0.0, 1.0));

    private static SolidColorBrush MakeBrush(Color c, double alpha)
    {
        var a = (byte)Math.Clamp((int)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0), 0, 255);
        var b = new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    private static Color LerpColor(Color a, Color b, double t)
    {
        var k = Math.Clamp(t, 0.0, 1.0);
        static byte L(byte x, byte y, double p) => (byte)Math.Clamp((int)Math.Round(x + ((y - x) * p)), 0, 255);
        return Color.FromArgb(L(a.A, b.A, k), L(a.R, b.R, k), L(a.G, b.G, k), L(a.B, b.B, k));
    }

    private static double Ramp(double value, double start, double end)
        => Math.Clamp((value - start) / (end - start), 0.0, 1.0);

    private static double Smooth(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return t * t * (3.0 - (2.0 * t));
    }

    private static T Freeze<T>(T item) where T : Freezable
    {
        item.Freeze();
        return item;
    }
}
