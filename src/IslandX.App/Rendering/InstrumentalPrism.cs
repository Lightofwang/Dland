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
    private uint _sheenSeed = 0x51A7BEEFu;
    private double _spanWidth = 220;
    private double _lightAmount;
    private bool _isZh;
    private Color _accent = DefaultAccent;
    private bool _reducedMotion;
    private double _pixelsPerDip = 1.0;

    internal readonly record struct OrganicSheenSample(
        double Center,
        double HalfWidth,
        double Intensity,
        double Tilt,
        double Warmth,
        int PassIndex);

    /// <summary>
    /// 纯函数：生成零卡顿、带自然随机节奏（变周期、变间隔、变宽度、偶发轻柔反向掠过）的圣殿流光采样。
    /// 每次掠过首尾包络严格归零（C² 连续），彻底消除传统取模循环开头的跳变与卡顿感。
    /// </summary>
    internal static OrganicSheenSample EvaluateOrganicSheen(double ageSeconds, uint seed)
    {
        if (!double.IsFinite(ageSeconds) || ageSeconds < 0.0)
            return new OrganicSheenSample(0.5, 0.22, 0.0, 0.20, 0.90, 0);

        // 将连续时间拆分为变长随机段落（每段含活跃掠过 + 自然呼吸停顿），按曲目 seed 决定各段随机参数
        var cursor = 0.0;
        for (var pass = 0; pass < 4096; pass++)
        {
            var rDur = Hash01((uint)pass, seed ^ 0x9E3779B9u);
            var rGap = Hash01((uint)pass, seed ^ 0x85EBCA6Bu);
            var activeDur = 2.65 + (rDur * 2.15); // 2.65s ~ 4.80s 随机流光掠过时长
            var restGap = 0.45 + (rGap * 1.45);   // 0.45s ~ 1.90s 随机呼吸留白
            var segTotal = activeDur + restGap;

            if (ageSeconds < cursor + segTotal || pass == 4095)
            {
                var local = Math.Max(0.0, ageSeconds - cursor);
                var rDir = Hash01((uint)pass, seed ^ 0xC2B2AE35u);
                var rWidth = Hash01((uint)pass, seed ^ 0x27D4EB2Fu);
                var rTilt = Hash01((uint)pass, seed ^ 0x165667B1u);
                var rWarm = Hash01((uint)pass, seed ^ 0xD3A2646Cu);

                var halfWidth = 0.16 + (rWidth * 0.12); // 0.16 ~ 0.28 随机光带宽度
                var tilt = 0.08 + (rTilt * 0.28);       // 0.08 ~ 0.36 随机斜角
                var warmth = 0.80 + (rWarm * 0.25);     // 0.80 ~ 1.05 随机流光明亮度

                if (local >= activeDur)
                {
                    return new OrganicSheenSample(0.5, halfWidth, 0.0, tilt, warmth, pass);
                }

                var u = Math.Clamp(local / activeDur, 0.0, 1.0);
                // 轻微平滑变速曲线 + 微谐波呼吸，使移动像自然掠光而非匀速机械条
                var warped = u + (0.045 * Math.Sin(u * Math.PI * 2.0));
                var travel = rDir < 0.82 ? warped : (1.0 - warped); // 82% 左→右，18% 轻柔右→左回掠
                var center = -0.35 + (travel * 1.70);

                // 首尾 22% 严格平缓淡入淡出归零 -> 绝对零循环跳变与开头卡顿
                var envIn = Smooth(Ramp(u, 0.0, 0.22));
                var envOut = 1.0 - Smooth(Ramp(u, 0.78, 1.0));
                var intensity = Math.Clamp(envIn * envOut, 0.0, 1.0);

                return new OrganicSheenSample(center, halfWidth, intensity, tilt, warmth, pass);
            }

            cursor += segTotal;
        }

        return new OrganicSheenSample(0.5, 0.22, 0.0, 0.20, 0.90, 0);
    }

    internal static uint ComputeTrackSheenSeed(string? title, string? subtitle)
    {
        unchecked
        {
            uint h = 2166136261u;
            if (!string.IsNullOrEmpty(title))
                foreach (var ch in title) h = (h ^ ch) * 16777619u;
            h = (h ^ 0xFFu) * 16777619u;
            if (!string.IsNullOrEmpty(subtitle))
                foreach (var ch in subtitle) h = (h ^ ch) * 16777619u;
            return h == 0 ? 0x51A7BEEFu : h;
        }
    }

    private static double Hash01(uint index, uint seed)
    {
        unchecked
        {
            var x = (index + 1u) * 0x9E3779B1u ^ seed;
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return (x & 0x00FFFFFFu) / (double)0x01000000u;
        }
    }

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
        double pixelsPerDip,
        uint sheenSeed = 0x51A7BEEFu)
    {
        var clampedMix = Math.Clamp(mix, 0.0, 1.0);
        var clampedLight = Math.Clamp(lightAmount, 0.0, 1.0);
        var validSpan = double.IsFinite(spanWidth) && spanWidth > 40 ? spanWidth : 210.0;
        var validPpd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1.0;
        var resolvedAccent = accentColor ?? DefaultAccent;

        var changed = Math.Abs(clampedMix - _mix) > 0.0005
            || Math.Abs(ageSeconds - _age) > 0.0005
            || sheenSeed != _sheenSeed
            || Math.Abs(validSpan - _spanWidth) > 0.5
            || Math.Abs(clampedLight - _lightAmount) > 0.005
            || isZh != _isZh
            || resolvedAccent != _accent
            || reducedMotion != _reducedMotion
            || Math.Abs(validPpd - _pixelsPerDip) > 0.01;

        if (!changed) return;

        _mix = clampedMix;
        _age = ageSeconds;
        _sheenSeed = sheenSeed;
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

        // 1. 柔和琉璃棱镜扫光（采用有机随机节奏 + 首尾零包络淡入淡出，彻底消除回绕卡顿）
        if (!_reducedMotion)
        {
            var sheen = EvaluateOrganicSheen(_age, _sheenSeed);
            if (sheen.Intensity > 0.004)
            {
                var sweepW = 92.0 + (sheen.HalfWidth * 180.0);
                var span = rightBound - leftBound;
                var sweepX = leftBound + (span * sheen.Center);
                var prismBrush = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0),
                    EndPoint = new Point(1, sheen.Tilt),
                };
                var env = beamIn * sheen.Intensity * sheen.Warmth;
                var accentAlpha = (byte)Math.Clamp((int)Math.Round((_lightAmount > 0.5 ? 28 : 38) * env), 0, 255);
                var goldAlpha = (byte)Math.Clamp((int)Math.Round((_lightAmount > 0.5 ? 44 : 56) * env), 0, 255);
                prismBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, _accent.R, _accent.G, _accent.B), 0.0));
                prismBrush.GradientStops.Add(new GradientStop(Color.FromArgb(accentAlpha, _accent.R, _accent.G, _accent.B), 0.34));
                prismBrush.GradientStops.Add(new GradientStop(Color.FromArgb(goldAlpha, gold.R, gold.G, gold.B), 0.54));
                prismBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, gold.R, gold.G, gold.B), 1.0));
                prismBrush.Freeze();

                dc.DrawRectangle(prismBrush, null, new Rect(sweepX - (sweepW / 2.0), 0, sweepW, h));
            }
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

            // 5. 4 粒微金尘沿无理数倍速柔波有机飘移（减少动画时跳过）
            if (!_reducedMotion && rightBound > leftBound + 16.0)
            {
                ReadOnlySpan<double> speeds = [0.091, 0.117, 0.133, 0.104];
                ReadOnlySpan<double> offsets = [0.11, 0.37, 0.64, 0.89];
                for (var i = 0; i < 4; i++)
                {
                    var u = ((_age * speeds[i]) + offsets[i] + Hash01((uint)i, _sheenSeed)) % 1.0;
                    var mx = (leftBound + 6.0) + ((rightBound - leftBound - 12.0) * u);
                    var my = cy + (Math.Sin((u * Math.PI * (2.6 + (i * 0.45))) + (i * 1.7)) * 10.5);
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
