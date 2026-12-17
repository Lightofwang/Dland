using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Shima.Rendering;

/// <summary>
/// V7-A 字母磁吸重组（Kinetic Typography）渲染控件：
/// 切歌后由「歌名 + 艺人」过渡到「第一句歌词（及译文）」时接管文本槽：
/// - 优先精准配对标题与首句中完全相同的字符（忽略英文大小写），沿优雅抛物线直接飞往目标槽位；
/// - 当重合字符不足 3 枚（例如中/英/日跨语种或零重合曲目）时，自动挑选 3–5 枚均匀分布的「领航字」
///   起飞并在弧线最高点做 3D 水平翻面（scaleX 1→0→1）伴随四芒星芒微闪，化作首句对应字符落位；
/// - 其余未配对标题字符轻旋飘散，首句剩余空位按左到右节奏弹性跃入；
/// - 全程在 <see cref="Configure"/> 阶段一次性预排版，动画帧内零 FormattedText / Brush 分配，
///   支持深浅岛面自动配色，完播后即刻清空释放并归零 CPU。
/// </summary>
internal sealed class KineticTitleLyricView : FrameworkElement
{
    internal const double DurationSeconds = 0.92;
    private const double TitleFontSize = 15.0;
    private const double ArtistFontSize = 12.0;
    private const double LyricFontSize = 14.0;
    private const double LyricSubScale = 0.82;
    private const double LyricLineGap = 2.0;
    private const double TitleSubtitleGap = 10.0;
    private const double MaxArtistWidth = 200.0;
    private const int MaxMeasuredGlyphs = 48;

    private static readonly FontFamily DefaultUiFont = new("Microsoft YaHei UI, Segoe UI");
    private static readonly Geometry StarGeometry = Freeze(Geometry.Parse("M0,-1 Q0.18,-0.18 1,0 Q0.18,0.18 0,1 Q-0.18,0.18 -1,0 Q-0.18,-0.18 0,-1 Z"));

    private static readonly Brush DarkPrimaryBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush DarkArtistBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x8F, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush DarkSubBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush DarkGoldBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xE2, 0x99)));
    private static readonly Brush DarkStarBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xF3, 0xC4)));

    private static readonly Brush LightPrimaryBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xF2, 0x1D, 0x1D, 0x1F)));
    private static readonly Brush LightArtistBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x99, 0x1D, 0x1D, 0x1F)));
    private static readonly Brush LightSubBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x99, 0x1D, 0x1D, 0x1F)));
    private static readonly Brush LightGoldBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xFF, 0xB8, 0x6B, 0x09)));
    private static readonly Brush LightStarBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xFF, 0xC9, 0x7A, 0x10)));

    private static readonly LinearGradientBrush RightFeatherMask = BuildRightFeatherMask();

    internal readonly record struct GlyphSlot(string Glyph, double CenterX, double Width, int Index);

    internal readonly record struct FlightSpec(
        string SrcGlyph,
        string DstGlyph,
        double SrcX,
        double DstX,
        bool MorphFlip,
        double ArcHeight,
        double Delay);

    internal readonly record struct FallingSpec(
        string Glyph,
        double SrcX,
        int Direction,
        double Delay);

    internal readonly record struct IncomingSpec(
        string Glyph,
        double DstX,
        double Delay);

    internal readonly record struct KineticPlan(
        int ExactMatchCount,
        int MorphFlipCount,
        IReadOnlyList<FlightSpec> Flights,
        IReadOnlyList<FallingSpec> Falling,
        IReadOnlyList<IncomingSpec> Incoming);

    private sealed class FlightVisual
    {
        public required FlightSpec Spec;
        public required FormattedText SrcInk;
        public required FormattedText SrcAccent;
        public required FormattedText DstInk;
        public required FormattedText DstAccent;
        public readonly MatrixTransform Transform = new();
        public readonly MatrixTransform StarTransform = new();
    }

    private sealed class FallingVisual
    {
        public required FallingSpec Spec;
        public required FormattedText Ink;
        public readonly MatrixTransform Transform = new();
    }

    private sealed class IncomingVisual
    {
        public required IncomingSpec Spec;
        public required FormattedText Ink;
        public readonly MatrixTransform Transform = new();
    }

    private readonly List<FlightVisual> _flights = [];
    private readonly List<FallingVisual> _falling = [];
    private readonly List<IncomingVisual> _incoming = [];
    private readonly RectangleGeometry _overflowClip = new();
    private Rect _overflowClipRect;
    private FormattedText? _artistText;
    private double _artistLeft;
    private FormattedText? _lyricSubText;
    private double _lyricSubLeft;
    private double _lyricSubTop;
    private double _titleCenterY;
    private double _lyricMainCenterY;
    private bool _lyricOverflows;
    private double _slotWidth = 340.0;
    private double _progress;
    private bool _isLight;
    private bool _hasContent;

    internal int ExactMatchCountForTest { get; private set; }
    internal int MorphFlipCountForTest { get; private set; }
    internal int FlightCountForTest => _flights.Count;
    internal int FallingCountForTest => _falling.Count;
    internal int IncomingCountForTest => _incoming.Count;
    internal double ProgressForTest => _progress;

    public KineticTitleLyricView()
    {
        ClipToBounds = false;
        IsHitTestVisible = false;
    }

    /// <summary>
    /// 纯函数 V7-A 字符配对算法（零 WPF 依赖，供单测直接覆盖中/英/日混排与零重合边界）：
    /// 1) 优先按最近水平距离精准配对完全相同字符（忽略英文大小写）；
    /// 2) 若精准配对数 &lt; 3，则均匀挑选领航标题字与目标空位组成空中翻面变身飞跃（使总飞行数达 3–5 枚）；
    /// 3) 剩余标题字归入轻旋退场，剩余首句空位按左到右依次弹性跃入。
    /// </summary>
    internal static KineticPlan ComputePlan(
        IReadOnlyList<GlyphSlot> srcGlyphs,
        IReadOnlyList<GlyphSlot> dstGlyphs)
    {
        var src = new List<GlyphSlot>(srcGlyphs.Count);
        for (var i = 0; i < srcGlyphs.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(srcGlyphs[i].Glyph))
                src.Add(srcGlyphs[i]);
        }

        var dst = new List<GlyphSlot>(dstGlyphs.Count);
        for (var i = 0; i < dstGlyphs.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(dstGlyphs[i].Glyph))
                dst.Add(dstGlyphs[i]);
        }

        var usedSrc = new bool[src.Count];
        var usedDst = new bool[dst.Count];
        var flights = new List<FlightSpec>(Math.Min(src.Count, dst.Count));

        // 1) 同字优先直飞（忽略大小写，择水平距离最近者避免无谓大跨度交叉）
        for (var i = 0; i < src.Count; i++)
        {
            var bestJ = -1;
            var bestDist = double.MaxValue;
            for (var j = 0; j < dst.Count; j++)
            {
                if (usedDst[j]) continue;
                if (string.Equals(src[i].Glyph, dst[j].Glyph, StringComparison.OrdinalIgnoreCase))
                {
                    var dist = Math.Abs(dst[j].CenterX - src[i].CenterX);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestJ = j;
                    }
                }
            }

            if (bestJ >= 0)
            {
                usedSrc[i] = true;
                usedDst[bestJ] = true;
                var dir = (flights.Count & 1) == 0 ? -1.0 : 1.0;
                var arc = dir * (8.5 + Hash01(i * 9.3 + 1.1) * 4.5);
                var delay = src.Count > 1 ? (i / (double)(src.Count - 1)) * 0.18 : 0.0;
                flights.Add(new FlightSpec(
                    src[i].Glyph,
                    dst[bestJ].Glyph,
                    src[i].CenterX,
                    dst[bestJ].CenterX,
                    MorphFlip: false,
                    ArcHeight: arc,
                    Delay: delay));
            }
        }

        var exactCount = flights.Count;
        var morphCount = 0;

        // 2) V7-A 跨语种 / 零重合兜底：重合数 < 3 时挑选 3–5 枚均匀分布领航字做弧顶翻面变身
        if (exactCount < 3)
        {
            var remSrcIdx = new List<int>(src.Count - exactCount);
            for (var i = 0; i < src.Count; i++)
            {
                if (!usedSrc[i]) remSrcIdx.Add(i);
            }

            var remDstIdx = new List<int>(dst.Count - exactCount);
            for (var j = 0; j < dst.Count; j++)
            {
                if (!usedDst[j]) remDstIdx.Add(j);
            }

            if (remSrcIdx.Count > 0 && remDstIdx.Count > 0)
            {
                var desiredTotal = Math.Min(5, Math.Max(3, Math.Min(remSrcIdx.Count, 4)));
                var wantExtra = Math.Min(
                    Math.Max(0, desiredTotal - exactCount),
                    Math.Min(remSrcIdx.Count, remDstIdx.Count));

                for (var k = 0; k < wantExtra; k++)
                {
                    var siPos = wantExtra == 1
                        ? remSrcIdx.Count / 2
                        : (int)Math.Round((k / (double)(wantExtra - 1)) * (remSrcIdx.Count - 1));
                    var diPos = wantExtra == 1
                        ? remDstIdx.Count / 2
                        : (int)Math.Round(((k + 0.5) / wantExtra) * (remDstIdx.Count - 1));

                    siPos = Math.Clamp(siPos, 0, remSrcIdx.Count - 1);
                    diPos = Math.Clamp(diPos, 0, remDstIdx.Count - 1);

                    var si = remSrcIdx[siPos];
                    var di = remDstIdx[diPos];
                    if (usedSrc[si] || usedDst[di]) continue;

                    usedSrc[si] = true;
                    usedDst[di] = true;
                    morphCount++;

                    var dir = (k & 1) == 0 ? -1.0 : 1.0;
                    var arc = dir * (9.5 + Hash01(k * 7.1 + 2.3) * 4.0);
                    var delay = 0.03 + (wantExtra > 1 ? (k / (double)(wantExtra - 1)) * 0.20 : 0.0);
                    flights.Add(new FlightSpec(
                        src[si].Glyph,
                        dst[di].Glyph,
                        src[si].CenterX,
                        dst[di].CenterX,
                        MorphFlip: true,
                        ArcHeight: arc,
                        Delay: delay));
                }
            }
        }

        // 3) 其余未起飞的标题字符：轻旋飘散
        var falling = new List<FallingSpec>(src.Count);
        for (var i = 0; i < src.Count; i++)
        {
            if (usedSrc[i]) continue;
            var delay = src.Count > 1 ? (i / (double)(src.Count - 1)) * 0.15 : 0.0;
            falling.Add(new FallingSpec(
                src[i].Glyph,
                src[i].CenterX,
                Direction: (i & 1) == 0 ? -1 : 1,
                Delay: delay));
        }

        // 4) 首句剩余空位字符：左到右弹性补齐
        var incoming = new List<IncomingSpec>(dst.Count);
        for (var j = 0; j < dst.Count; j++)
        {
            if (usedDst[j]) continue;
            var frac = dst.Count > 1 ? j / (double)(dst.Count - 1) : 0.0;
            incoming.Add(new IncomingSpec(
                dst[j].Glyph,
                dst[j].CenterX,
                Delay: 0.32 + frac * 0.34));
        }

        return new KineticPlan(exactCount, morphCount, flights, falling, incoming);
    }

    /// <summary>按当前歌名/艺人与首句歌词/译文一次性预排版全部字形槽位。</summary>
    internal bool Configure(
        string title,
        string? artist,
        string lyric,
        string? lyricSub,
        double slotWidth,
        double pixelsPerDip,
        bool isLightSurface,
        FontFamily? uiFont = null,
        Brush? lyricPrimaryOverride = null,
        Brush? lyricSubOverride = null)
    {
        Clear();

        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(lyric))
            return false;

        var family = uiFont ?? DefaultUiFont;
        var ppd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1.0;
        _slotWidth = double.IsFinite(slotWidth) && slotWidth > 40 ? slotWidth : 340.0;
        _isLight = isLightSurface;

        var primaryBrush = isLightSurface ? LightPrimaryBrush : DarkPrimaryBrush;
        var artistBrush = isLightSurface ? LightArtistBrush : DarkArtistBrush;
        var lyricBrush = lyricPrimaryOverride ?? primaryBrush;
        var titleBrush = lyricPrimaryOverride ?? primaryBrush;
        var subBrush = lyricSubOverride ?? (isLightSurface ? LightSubBrush : DarkSubBrush);
        var accentBrush = isLightSurface ? LightGoldBrush : DarkGoldBrush;

        var titleText = title.Trim();
        var artistTrim = string.IsNullOrWhiteSpace(artist) ? null : artist.Trim();
        var lyricText = lyric.Trim();
        var subTrim = string.IsNullOrWhiteSpace(lyricSub) ? null : lyricSub.Trim();

        var titleTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
        var regularTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        // 计算 TitleGroup（水平排列）的精确起始横坐标，与真实 CompactTitle / CompactSubtitle 零像素偏差
        var titleFullFt = BuildText(titleText, TitleFontSize, titleTypeface, titleBrush, ppd);
        FormattedText? artistFt = null;
        var artistW = 0.0;
        if (artistTrim is not null)
        {
            artistFt = BuildText(artistTrim, ArtistFontSize, regularTypeface, artistBrush, ppd);
            if (artistFt.Width > MaxArtistWidth)
            {
                artistFt.MaxTextWidth = MaxArtistWidth;
                artistFt.MaxLineCount = 1;
                artistFt.Trimming = TextTrimming.CharacterEllipsis;
            }
            artistW = Math.Min(artistFt.Width, MaxArtistWidth);
        }

        var titleAvailW = artistFt is not null
            ? Math.Max(40.0, _slotWidth - artistW - TitleSubtitleGap)
            : _slotWidth;
        var visibleTitleW = Math.Min(titleFullFt.Width, titleAvailW);
        var titleGroupTotalW = visibleTitleW + (artistFt is not null ? TitleSubtitleGap + artistW : 0.0);
        var titleLeft = (_slotWidth - titleGroupTotalW) / 2.0;

        _artistText = artistFt;
        _artistLeft = titleLeft + visibleTitleW + TitleSubtitleGap;

        // 计算 LyricLayer 的精确垂直与水平落点（与 LyricLayer.OnRender 完全同源）
        var lyricFullFt = BuildText(lyricText, LyricFontSize, regularTypeface, lyricBrush, ppd);
        FormattedText? subFt = null;
        if (subTrim is not null)
            subFt = BuildText(subTrim, LyricFontSize * LyricSubScale, regularTypeface, subBrush, ppd);

        var layerHeight = ActualHeight > 1.0 ? ActualHeight : 40.0;
        _titleCenterY = layerHeight / 2.0;

        var lyricTotalH = subFt is null ? lyricFullFt.Height : lyricFullFt.Height + LyricLineGap + subFt.Height;
        var lyricTop = (layerHeight - lyricTotalH) / 2.0;
        _lyricMainCenterY = lyricTop + (lyricFullFt.Height / 2.0);

        _lyricOverflows = lyricFullFt.Width > _slotWidth + 1.0;
        var lyricLeft = _lyricOverflows ? 0.0 : (_slotWidth - lyricFullFt.Width) / 2.0;

        if (subFt is not null)
        {
            var subOverflows = subFt.Width > _slotWidth + 1.0;
            _lyricSubText = subFt;
            _lyricSubLeft = subOverflows ? 0.0 : (_slotWidth - subFt.Width) / 2.0;
            _lyricSubTop = lyricTop + lyricFullFt.Height + LyricLineGap;
        }

        // 按字素簇测量每个可见字符在容器内的精确水平中心（含字偶距，复用完整 FormattedText 高亮盒）
        var srcSlots = MeasureGlyphSlots(
            titleText, titleFullFt, TitleFontSize, titleTypeface, titleBrush, ppd,
            originLeft: titleLeft, maxVisibleRight: titleLeft + titleAvailW + 2.0);
        var dstSlots = MeasureGlyphSlots(
            lyricText, lyricFullFt, LyricFontSize, regularTypeface, lyricBrush, ppd,
            originLeft: lyricLeft, maxVisibleRight: _slotWidth + 24.0);

        if (srcSlots.Count == 0 || dstSlots.Count == 0)
            return false;

        var plan = ComputePlan(srcSlots, dstSlots);
        ExactMatchCountForTest = plan.ExactMatchCount;
        MorphFlipCountForTest = plan.MorphFlipCount;

        for (var i = 0; i < plan.Flights.Count; i++)
        {
            var f = plan.Flights[i];
            _flights.Add(new FlightVisual
            {
                Spec = f,
                SrcInk = BuildText(f.SrcGlyph, TitleFontSize, titleTypeface, titleBrush, ppd),
                SrcAccent = BuildText(f.SrcGlyph, TitleFontSize, titleTypeface, accentBrush, ppd),
                DstInk = BuildText(f.DstGlyph, LyricFontSize, regularTypeface, lyricBrush, ppd),
                DstAccent = BuildText(f.DstGlyph, LyricFontSize, regularTypeface, accentBrush, ppd),
            });
        }

        for (var i = 0; i < plan.Falling.Count; i++)
        {
            var f = plan.Falling[i];
            _falling.Add(new FallingVisual
            {
                Spec = f,
                Ink = BuildText(f.Glyph, TitleFontSize, titleTypeface, titleBrush, ppd),
            });
        }

        for (var i = 0; i < plan.Incoming.Count; i++)
        {
            var inc = plan.Incoming[i];
            _incoming.Add(new IncomingVisual
            {
                Spec = inc,
                Ink = BuildText(inc.Glyph, LyricFontSize, regularTypeface, lyricBrush, ppd),
            });
        }

        _progress = 0.0;
        _hasContent = true;
        InvalidateVisual();
        return true;
    }

    internal void SetProgress(double progress)
    {
        var p = Math.Clamp(progress, 0.0, 1.0);
        if (Math.Abs(p - _progress) < 0.0002 && _hasContent) return;
        _progress = p;
        InvalidateVisual();
    }

    internal void Clear()
    {
        _flights.Clear();
        _falling.Clear();
        _incoming.Clear();
        _artistText = null;
        _lyricSubText = null;
        _hasContent = false;
        _progress = 0.0;
        ExactMatchCountForTest = 0;
        MorphFlipCountForTest = 0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_hasContent || Opacity < 0.004) return;

        var p = _progress;
        var slotW = ActualWidth > 1.0 ? ActualWidth : _slotWidth;
        var height = ActualHeight > 1.0 ? ActualHeight : 40.0;
        var titleCy = _titleCenterY > 0.5 ? _titleCenterY : height / 2.0;
        var lyricCy = _lyricMainCenterY > 0.5 ? _lyricMainCenterY : height / 2.0;

        // 若首句本身超宽待滚动，给整层右缘加与 LyricLayer 同款 14px 柔和羽化裁切
        if (_lyricOverflows)
        {
            var clipRect = new Rect(0, -14, slotW, height + 28);
            if (_overflowClipRect != clipRect)
            {
                _overflowClip.Rect = clipRect;
                _overflowClipRect = clipRect;
            }
            dc.PushClip(_overflowClip);
            dc.PushOpacityMask(RightFeatherMask);
        }

        try
        {
            // 0) 歌手副标题在前 22% 柔和淡出
            if (_artistText is { } artist)
            {
                var artistAlpha = 1.0 - SmoothStep(0.0, 0.22, p);
                if (artistAlpha > 0.008)
                {
                    var dy = (1.0 - artistAlpha) * 4.5;
                    var ay = titleCy - (artist.Height / 2.0) + 1.0 + dy;
                    dc.PushOpacity(artistAlpha);
                    dc.DrawText(artist, new Point(_artistLeft, ay));
                    dc.Pop();
                }
            }

            // 1) 未起飞的标题字符：轻旋飘散退场
            for (var i = 0; i < _falling.Count; i++)
            {
                var fv = _falling[i];
                var u = EaseInCubic(InvLerp(fv.Spec.Delay, fv.Spec.Delay + 0.30, p));
                if (u >= 0.995) continue;

                var alpha = 1.0 - u;
                var x = fv.Spec.SrcX + (fv.Spec.Direction * u * 5.0);
                var y = titleCy + (fv.Spec.Direction * u * 13.5);
                var scale = Lerp(1.0, 0.86, u);
                var angleDeg = fv.Spec.Direction * u * 19.0;

                var m = Matrix.Identity;
                m.Scale(scale, scale);
                m.Rotate(angleDeg);
                m.Translate(x, y);
                fv.Transform.Matrix = m;

                dc.PushTransform(fv.Transform);
                dc.PushOpacity(alpha);
                dc.DrawText(fv.Ink, new Point(-fv.Ink.Width / 2.0, -fv.Ink.Height / 2.0));
                dc.Pop();
                dc.Pop();
            }

            // 2) 飞行字符（同字直飞 + 跨语种领航字弧顶 3D 水平翻面 + 四芒星芒微闪）
            var starBrush = _isLight ? LightStarBrush : DarkStarBrush;
            for (var i = 0; i < _flights.Count; i++)
            {
                var fv = _flights[i];
                var spec = fv.Spec;
                var u = Math.Clamp(InvLerp(spec.Delay, spec.Delay + 0.62, p), 0.0, 1.0);
                var e = SpringOut(u, omega: 11.4, zeta: 0.76);
                var x = Lerp(spec.SrcX, spec.DstX, e);
                var arc = Math.Sin(u * Math.PI) * spec.ArcHeight;
                var y = Lerp(titleCy, lyricCy, e) + arc;
                var flying = Math.Sin(u * Math.PI);

                var flipScaleX = 1.0;
                var flipFlash = 0.0;
                if (spec.MorphFlip)
                {
                    var fU = InvLerp(0.35, 0.65, u);
                    if (fU > 0.0 && fU < 1.0)
                    {
                        flipScaleX = Math.Max(0.05, Math.Abs(Math.Cos(fU * Math.PI)));
                        var s = Math.Sin(fU * Math.PI);
                        flipFlash = s * s;
                    }
                }

                var showDst = u >= 0.5;
                var inkFt = showDst ? fv.DstInk : fv.SrcInk;
                var accentFt = showDst ? fv.DstAccent : fv.SrcAccent;
                var accentMix = Math.Clamp((flying * 0.72) + (flipFlash * 0.40), 0.0, 1.0);
                var tiltDeg = (spec.DstX >= spec.SrcX ? 1.0 : -1.0) * flying * 7.5;

                var m = Matrix.Identity;
                m.Scale(flipScaleX, 1.0);
                m.Rotate(tiltDeg);
                m.Translate(x, y);
                fv.Transform.Matrix = m;

                var pt = new Point(-inkFt.Width / 2.0, -inkFt.Height / 2.0);
                dc.PushTransform(fv.Transform);
                if (accentMix < 0.995)
                {
                    dc.PushOpacity(1.0 - (accentMix * 0.65));
                    dc.DrawText(inkFt, pt);
                    dc.Pop();
                }
                if (accentMix > 0.01)
                {
                    dc.PushOpacity(accentMix);
                    dc.DrawText(accentFt, pt);
                    dc.Pop();
                }
                dc.Pop();

                if (flipFlash > 0.05)
                {
                    var starR = 4.6 * flipFlash;
                    fv.StarTransform.Matrix = new Matrix(starR, 0, 0, starR, x, y);
                    dc.PushTransform(fv.StarTransform);
                    dc.PushOpacity(flipFlash * 0.92);
                    dc.DrawGeometry(starBrush, null, StarGeometry);
                    dc.Pop();
                    dc.Pop();
                }
            }

            // 3) 首句剩余空位字符：左到右弹性补齐
            for (var i = 0; i < _incoming.Count; i++)
            {
                var iv = _incoming[i];
                var u = InvLerp(iv.Spec.Delay, iv.Spec.Delay + 0.30, p);
                if (u <= 0.005) continue;

                var s = SpringOut(u, omega: 14.2, zeta: 0.66);
                var alpha = EaseOutCubic(u);
                var sc = Lerp(0.74, 1.0, Math.Clamp(s, 0.0, 1.04));
                var y = lyricCy + ((1.0 - s) * 9.5);

                iv.Transform.Matrix = new Matrix(sc, 0, 0, sc, iv.Spec.DstX, y);

                dc.PushTransform(iv.Transform);
                dc.PushOpacity(alpha);
                dc.DrawText(iv.Ink, new Point(-iv.Ink.Width / 2.0, -iv.Ink.Height / 2.0));
                dc.Pop();
                dc.Pop();
            }

            // 4) 外语译文在尾段柔和上浮落位
            if (_lyricSubText is { } sub)
            {
                var subAlpha = SmoothStep(0.64, 0.96, p);
                if (subAlpha > 0.008)
                {
                    var dy = (1.0 - subAlpha) * 4.5;
                    dc.PushOpacity(subAlpha);
                    dc.DrawText(sub, new Point(_lyricSubLeft, _lyricSubTop + dy));
                    dc.Pop();
                }
            }
        }
        finally
        {
            if (_lyricOverflows)
            {
                dc.Pop();
                dc.Pop();
            }
        }
    }

    internal static List<GlyphSlot> MeasureGlyphSlotsForTest(
        string text,
        double fontSize,
        FontWeight weight,
        double ppd,
        double originLeft,
        double maxVisibleRight)
    {
        var tf = new Typeface(DefaultUiFont, FontStyles.Normal, weight, FontStretches.Normal);
        var fullFt = BuildText(text, fontSize, tf, DarkPrimaryBrush, ppd);
        return MeasureGlyphSlots(text, fullFt, fontSize, tf, DarkPrimaryBrush, ppd, originLeft, maxVisibleRight);
    }

    internal static List<GlyphSlot> MeasureGlyphSlotsByPrefixForTest(
        string text,
        double fontSize,
        FontWeight weight,
        double ppd,
        double originLeft,
        double maxVisibleRight)
    {
        var tf = new Typeface(DefaultUiFont, FontStyles.Normal, weight, FontStretches.Normal);
        var clusters = SplitGraphemes(text);
        var count = Math.Min(clusters.Count, MaxMeasuredGlyphs);
        var result = new List<GlyphSlot>(count);

        var prevWidth = 0.0;
        var prefix = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < count; i++)
        {
            var g = clusters[i];
            prefix.Append(g);
            var curWidth = BuildText(prefix.ToString(), fontSize, tf, DarkPrimaryBrush, ppd).WidthIncludingTrailingWhitespace;
            var glyphW = Math.Max(0.0, curWidth - prevWidth);
            var centerX = originLeft + prevWidth + (glyphW / 2.0);
            prevWidth = curWidth;

            if (centerX - (glyphW / 2.0) > maxVisibleRight)
                break;

            result.Add(new GlyphSlot(g, centerX, glyphW, i));
        }

        return result;
    }

    private static List<GlyphSlot> MeasureGlyphSlots(
        string text,
        FormattedText fullText,
        double fontSize,
        Typeface typeface,
        Brush brush,
        double ppd,
        double originLeft,
        double maxVisibleRight)
    {
        var clusters = SplitGraphemes(text);
        var count = Math.Min(clusters.Count, MaxMeasuredGlyphs);
        var result = new List<GlyphSlot>(count);

        var charIndex = 0;
        var prevWidth = 0.0;
        for (var i = 0; i < count; i++)
        {
            var g = clusters[i];
            double glyphW;
            double centerX;
            var geom = fullText.BuildHighlightGeometry(default, charIndex, g.Length);
            var bounds = geom?.Bounds ?? Rect.Empty;
            if (!bounds.IsEmpty && double.IsFinite(bounds.Left) && bounds.Width > 0.0)
            {
                glyphW = bounds.Width;
                centerX = originLeft + bounds.Left + (glyphW / 2.0);
                prevWidth = Math.Max(prevWidth, bounds.Right);
            }
            else
            {
                var curWidth = BuildText(text[..(charIndex + g.Length)], fontSize, typeface, brush, ppd).WidthIncludingTrailingWhitespace;
                glyphW = Math.Max(0.0, curWidth - prevWidth);
                centerX = originLeft + prevWidth + (glyphW / 2.0);
                prevWidth = curWidth;
            }
            charIndex += g.Length;

            if (centerX - (glyphW / 2.0) > maxVisibleRight)
                break;

            result.Add(new GlyphSlot(g, centerX, glyphW, i));
        }

        return result;
    }

    private static List<string> SplitGraphemes(string text)
    {
        var list = new List<string>(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            if (enumerator.GetTextElement() is { Length: > 0 } elem)
                list.Add(elem);
        }
        return list;
    }

    private static FormattedText BuildText(
        string text,
        double fontSize,
        Typeface typeface,
        Brush brush,
        double ppd)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush,
            ppd);
    }

    private static LinearGradientBrush BuildRightFeatherMask()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.0),
                new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.94),
                new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0),
            ],
        };
        brush.Freeze();
        return brush;
    }

    private static T Freeze<T>(T item) where T : Freezable
    {
        item.Freeze();
        return item;
    }

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);
    private static double InvLerp(double a, double b, double v) => Math.Clamp((v - a) / (b - a), 0.0, 1.0);
    private static double SmoothStep(double a, double b, double x)
    {
        var t = InvLerp(a, b, x);
        return t * t * (3.0 - (2.0 * t));
    }
    private static double EaseOutCubic(double x)
    {
        x = Math.Clamp(x, 0.0, 1.0);
        var inv = 1.0 - x;
        return 1.0 - (inv * inv * inv);
    }
    private static double EaseInCubic(double x)
    {
        x = Math.Clamp(x, 0.0, 1.0);
        return x * x * x;
    }
    private static double SpringOut(double x, double omega, double zeta)
    {
        if (x <= 0.0) return 0.0;
        if (x >= 1.0) return 1.0;
        var wd = omega * Math.Sqrt(Math.Max(0.01, 1.0 - (zeta * zeta)));
        var env = Math.Exp(-zeta * omega * x);
        var val = 1.0 - (env * (Math.Cos(wd * x) + ((zeta * omega / wd) * Math.Sin(wd * x))));
        var tail = InvLerp(0.88, 1.0, x);
        return Lerp(val, 1.0, tail * tail);
    }
    private static double Hash01(double n)
    {
        var x = Math.Sin((n * 127.1) + 311.7) * 43758.5453123;
        return x - Math.Floor(x);
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
}
