using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Shima.Core;
using Shima.Rendering;

namespace Shima;

public partial class IslandWindow
{
    private readonly SpringValue _roseMix = new(0, 255, 31);
    private readonly SpringValue _instrumentalMix = new(0, 220, 29);
    private readonly BlurEffect _echoBlur = new() { RenderingBias = RenderingBias.Performance };
    private readonly BlurEffect _roseExitBlur = new() { RenderingBias = RenderingBias.Performance };
    private readonly BlurEffect _lyricUnfurlBlur = new() { RenderingBias = RenderingBias.Performance };
    private readonly RectangleGeometry _lyricUnfurlClip = new();
    private bool _echoActive;
    private bool _echoIncremental;
    private bool _echoScrolling;
    private double _echoAge;
    private bool _kineticActive;
    private double _kineticAge;
    private string _kineticTitle = "";
    private string? _kineticArtist;
    private string _kineticLyric = "";
    private string? _kineticSub;
    private bool _kineticIsLight;
    private bool _roseExitActive;
    private double _roseExitAge;
    internal enum ArtistIntroKind
    {
        None,
        AlanWalker,
        Kaf,
        Miku,
        Rrharil,
    }

    private ArtistIntroKind _artistIntroKind;
    private ArtistIntroKind _appliedLyricArtistKind;
    private double _appliedLyricPaletteLight = -1.0;
    private int _appliedMediaCardThemeKey = -1;
    private double _appliedMediaCardThemeLight = -1.0;
    private double _appliedInstrumentalSheenAge = -1.0;
    private SolidColorBrush? _instrumentalSubtitleBrush;
    private SolidColorBrush? _instrumentalThumbBrush;
    private SolidColorBrush? _compactGoldRimBrush;
    private LinearGradientBrush? _instrumentalTitleSheenBrush;
    private LinearGradientBrush? _instrumentalCompactTitleSheenBrush;
    private LinearGradientBrush? _instrumentalTrackSheenBrush;
    private LinearGradientBrush? _instrumentalRimSheenBrush;
    private Size _appliedExpandedTitleSheenSpan;
    private Size _appliedCompactTitleSheenSpan;
    private string? _cachedSheenExpandedTitle;
    private double _cachedSheenExpandedFontSize;
    private double _cachedSheenExpandedPpd;
    private double _cachedSheenExpandedTextWidth;
    private string? _cachedSheenCompactTitle;
    private double _cachedSheenCompactFontSize;
    private double _cachedSheenCompactPpd;
    private double _cachedSheenCompactTextWidth;
    private Rendering.InstrumentalPrism.OrganicSheenCursor _titleSheenCursor;
    private Rendering.InstrumentalPrism.OrganicSheenCursor _trackSheenCursor;
    private Rendering.InstrumentalPrism.OrganicSheenCursor _rimSheenCursor;
    private string? _cachedArtistKindTitle;
    private string? _cachedArtistKindSubtitle;
    private ArtistIntroKind _cachedArtistKindResult;
    private bool _cachedArtistKindValid;
    private bool _artistIntroInHandoff;
    private bool _artistIntroExpandStarted;
    private double _artistIntroExpandStartW;
    private double _artistIntroExpandStartH;
    private double _artistIntroMaxExpandedWidth = PillMaxWidth;
    private double _artistIntroRawTitleWidth;
    private string _artistIntroTitle = "";
    private ArtistIntroTitleSlideView.H1FrameState _artistIntroLastH1Frame;
    private double _artistIntroAge;
    private string? _lastArtistIntroTrackKey;
    private double _instrumentalAge;
    private readonly RoseSelection _roseSelection = new(Random.Shared);
    private Contracts.LyricCue? _roseClockCue;
    private TimeSpan _roseClockBasePos;
    private TimeSpan _roseClockLastSamplePos;
    private TimeSpan _roseDisplayedPos;
    private long _roseClockBaseMs;
    private bool IsArtistIntroActive => _artistIntroKind != ArtistIntroKind.None;
    private bool IsExpandedInstrumentalCardActive => _expanded
        && IsOnMediaView
        && _activity?.IsInstrumental == true;

    private bool IsExpandedInstrumentalSheenAnimating => IsExpandedInstrumentalCardActive
        && _activity?.IsPlaying == true
        && !MotionPreferences.IsReducedMotion;

    private bool LyricFxMoving => _echoActive
        || _kineticActive
        || IsArtistIntroActive
        || IsRrharilShowAnimating
        || _roseExitActive
        || IsExpandedInstrumentalSheenAnimating
        || (_roseMix.Target > .5 && _activity?.IsPlaying == true)
        || (_instrumentalMix.Target > .5 && _activity?.IsPlaying == true && !MotionPreferences.IsReducedMotion && IsCompactLyricViewActive);

    internal bool IsKineticTitleToLyricActiveForTest => _kineticActive;
    internal bool IsAlanWalkerIntroActiveForTest => _artistIntroKind == ArtistIntroKind.AlanWalker;
    internal bool IsKafIntroActiveForTest => _artistIntroKind == ArtistIntroKind.Kaf;
    internal bool IsMikuIntroActiveForTest => _artistIntroKind == ArtistIntroKind.Miku;
    internal bool IsArtistIntroExpandingForTest => IsArtistIntroActive && _artistIntroExpandStarted && !_artistIntroInHandoff;
    internal ArtistIntroTitleSlideView.H1FrameState ArtistIntroH1FrameForTest => _artistIntroLastH1Frame;
    internal bool IsRoseExitActiveForTest => _roseExitActive;
    internal bool IsExpandedInstrumentalSheenActiveForTest => IsExpandedInstrumentalCardActive;

    internal static ArtistIntroKind ResolveArtistIntroKind(string? title, string? subtitle)
    {
        // 先按歌手（subtitle）匹配，再回落曲名（title），避免翻唱/Remix 曲名带另一位艺人名时误抢开场
        if (AlanWalkerIntroView.ContainsAlanWalkerToken(subtitle)) return ArtistIntroKind.AlanWalker;
        if (KafIntroView.ContainsKafToken(subtitle, isArtistField: true)) return ArtistIntroKind.Kaf;
        if (MikuIntroView.ContainsMikuToken(subtitle, isArtistField: true)) return ArtistIntroKind.Miku;
        if (AlanWalkerIntroView.ContainsAlanWalkerToken(title)) return ArtistIntroKind.AlanWalker;
        if (KafIntroView.ContainsKafToken(title, isArtistField: false)) return ArtistIntroKind.Kaf;
        if (MikuIntroView.ContainsMikuToken(title, isArtistField: false)) return ArtistIntroKind.Miku;
        return ArtistIntroKind.None;
    }

    /// <summary>
    /// 纯函数：解析胶囊歌词主行与译文前景色（支持花譜樱花粉与初音未来蓝色双主题自适应，其余曲目保持默认纯白/墨黑）。
    /// <paramref name="lightSurface"/> = 0 表示深色黑岛，1 表示浅色白岛。
    /// </summary>
    internal static (Color Main, Color Sub) ResolveLyricPaletteColors(ArtistIntroKind artistKind, double lightSurface)
    {
        var t = double.IsFinite(lightSurface) ? Math.Clamp(lightSurface, 0.0, 1.0) : 0.0;
        var (darkMain, lightMain, darkSub, lightSub) = artistKind switch
        {
            // 花譜（KAF）：黑岛柔和樱雪粉（呼应 K01 花瓣顶色）、白岛深山茶玫粉（保证浅底对比度）
            ArtistIntroKind.Kaf => (
                Color.FromArgb(0xF5, 0xFF, 0xB8, 0xD9),
                Color.FromArgb(0xF2, 0xC8, 0x37, 0x71),
                Color.FromArgb(0xA6, 0xF5, 0xCC, 0xDF),
                Color.FromArgb(0x9E, 0x99, 0x43, 0x65)),
            // 初音未来（Hatsune Miku）：黑岛清透冰蓝、白岛深苍穹蓝（清晰易读且具葱蓝辨识度）
            ArtistIntroKind.Miku => (
                Color.FromArgb(0xF5, 0x7A, 0xDA, 0xFF),
                Color.FromArgb(0xF2, 0x0E, 0x74, 0xB8),
                Color.FromArgb(0xA6, 0xB6, 0xDF, 0xF2),
                Color.FromArgb(0x9E, 0x3B, 0x6B, 0x8C)),
            _ => (
                Color.FromArgb(0xED, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0xED, 0x1D, 0x1D, 0x1F),
                Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x94, 0x1D, 0x1D, 0x1F)),
        };

        return (LerpColor(darkMain, lightMain, t), LerpColor(darkSub, lightSub, t));
    }

    /// <summary>
    /// 纯函数：解析花譜 / 初音未来在胶囊频谱条（主胶囊 + 右侧后台小球）上的自适应主题色。
    /// 返回 <c>null</c> 表示沿用默认专辑封面主色。
    /// </summary>
    internal static Color? ResolveArtistSpectrumAccent(ArtistIntroKind artistKind, double lightSurface)
    {
        var t = double.IsFinite(lightSurface) ? Math.Clamp(lightSurface, 0.0, 1.0) : 0.0;
        return artistKind switch
        {
            ArtistIntroKind.Kaf => LerpColor(Color.FromRgb(0xFF, 0x9F, 0xC8), Color.FromRgb(0xD4, 0x3D, 0x7A), t),
            ArtistIntroKind.Miku => LerpColor(Color.FromRgb(0x5E, 0xD4, 0xFF), Color.FromRgb(0x0E, 0x7C, 0xC4), t),
            _ => null,
        };
    }

    /// <summary>
    /// 纯函数：构造纯音乐展开卡片的零卡顿有机圣殿金色流光画刷（黑岛鎏金暖光、白岛古董深金）。
    /// 当 <paramref name="sheen"/> 的强度归零时所有色标平滑收敛至底金色，彻底杜绝换圈跳变。
    /// 传入 <paramref name="absoluteSpan"/> 时采用 <see cref="BrushMappingMode.Absolute"/> 覆盖整段文字边界，
    /// 避免 WPF <c>TextBlock</c> 在开启换行后按单个单词（独立 <c>GlyphRun</c>）重复映射局部渐变的现象。
    /// </summary>
    internal static LinearGradientBrush BuildInstrumentalGoldSheenBrush(
        double lightSurface,
        Rendering.InstrumentalPrism.OrganicSheenSample sheen,
        bool forProgressTrack = false,
        Size? absoluteSpan = null)
    {
        LinearGradientBrush? brush = null;
        UpdateInstrumentalGoldSheenBrush(ref brush, lightSurface, sheen, forProgressTrack, absoluteSpan);
        brush!.Freeze();
        return brush;
    }

    /// <summary>原地更新 5 色标金色流光画刷（0 分配、0 Freeze 锁竞争），供 120fps 纯音乐展开卡片复用。</summary>
    internal static LinearGradientBrush UpdateInstrumentalGoldSheenBrush(
        ref LinearGradientBrush? cached,
        double lightSurface,
        Rendering.InstrumentalPrism.OrganicSheenSample sheen,
        bool forProgressTrack = false,
        Size? absoluteSpan = null)
    {
        var t = double.IsFinite(lightSurface) ? Math.Clamp(lightSurface, 0.0, 1.0) : 0.0;
        var center = double.IsFinite(sheen.Center) ? sheen.Center : 0.5;
        var halfSpan = Math.Clamp(double.IsFinite(sheen.HalfWidth) ? sheen.HalfWidth : 0.22, 0.10, 0.36);
        var glowAmt = Math.Clamp(sheen.Intensity * sheen.Warmth, 0.0, 1.0);
        var tilt = Math.Clamp(double.IsFinite(sheen.Tilt) ? sheen.Tilt : 0.20, 0.02, 0.45);

        var baseEdge = forProgressTrack
            ? LerpColor(Color.FromRgb(0xDE, 0xAF, 0x5A), Color.FromRgb(0x9A, 0x67, 0x16), t)
            : LerpColor(Color.FromRgb(0xEB, 0xC2, 0x72), Color.FromRgb(0x8E, 0x5E, 0x13), t);
        var midTarget = forProgressTrack
            ? LerpColor(Color.FromRgb(0xF6, 0xD4, 0x8C), Color.FromRgb(0xC4, 0x8B, 0x28), t)
            : LerpColor(Color.FromRgb(0xFA, 0xDF, 0x9E), Color.FromRgb(0xBA, 0x80, 0x20), t);
        var peakTarget = forProgressTrack
            ? LerpColor(Color.FromRgb(0xFF, 0xFC, 0xE8), Color.FromRgb(0xF0, 0xBC, 0x52), t)
            : LerpColor(Color.FromRgb(0xFF, 0xFD, 0xF2), Color.FromRgb(0xEC, 0xB6, 0x4A), t);

        var midGold = LerpColor(baseEdge, midTarget, glowAmt);
        var peakSheen = LerpColor(baseEdge, peakTarget, glowAmt);

        BrushMappingMode mappingMode;
        Point startPt;
        Point endPt;
        if (absoluteSpan is { } span && double.IsFinite(span.Width) && span.Width > 1.0)
        {
            mappingMode = BrushMappingMode.Absolute;
            var h = double.IsFinite(span.Height) && span.Height > 1.0 ? span.Height : 20.0;
            startPt = new Point(0.0, h * (0.5 - (tilt * 0.5)));
            endPt = new Point(span.Width, h * (0.5 + (tilt * 0.5)));
        }
        else
        {
            mappingMode = BrushMappingMode.RelativeToBoundingBox;
            startPt = new Point(0.0, 0.5 - (tilt * 0.5));
            endPt = new Point(1.0, 0.5 + (tilt * 0.5));
        }

        var s0 = Math.Clamp(center - halfSpan, 0.0, 1.0);
        var s1 = Math.Clamp(center, 0.0, 1.0);
        var s2 = Math.Clamp(center + halfSpan, 0.0, 1.0);

        if (cached is null)
        {
            cached = new LinearGradientBrush
            {
                MappingMode = mappingMode,
                StartPoint = startPt,
                EndPoint = endPt,
            };
            cached.GradientStops.Add(new GradientStop(baseEdge, 0.0));
            cached.GradientStops.Add(new GradientStop(midGold, s0));
            cached.GradientStops.Add(new GradientStop(peakSheen, s1));
            cached.GradientStops.Add(new GradientStop(midGold, s2));
            cached.GradientStops.Add(new GradientStop(baseEdge, 1.0));
            return cached;
        }

        if (cached.MappingMode != mappingMode) cached.MappingMode = mappingMode;
        cached.StartPoint = startPt;
        cached.EndPoint = endPt;
        var stops = cached.GradientStops;
        stops[0].Color = baseEdge;
        stops[1].Color = midGold;
        stops[1].Offset = s0;
        stops[2].Color = peakSheen;
        stops[2].Offset = s1;
        stops[3].Color = midGold;
        stops[3].Offset = s2;
        stops[4].Color = baseEdge;
        return cached;
    }

    internal static LinearGradientBrush BuildInstrumentalGoldSheenBrush(double lightSurface, double phase, bool forProgressTrack = false)
    {
        var p = double.IsFinite(phase) ? phase - Math.Floor(phase) : 0.5;
        var center = -0.35 + (p * 1.70);
        var env = Math.Sin(p * Math.PI);
        return BuildInstrumentalGoldSheenBrush(
            lightSurface,
            new Rendering.InstrumentalPrism.OrganicSheenSample(center, 0.22, env, 0.20, 1.0, 0),
            forProgressTrack);
    }

    private Contracts.IslandActivity? ResolveActiveOrBackgroundMediaActivity()
    {
        if (_activity is not null && string.Equals(_activity.ProviderId, MediaViewId, StringComparison.Ordinal))
            return _activity;
        return _scheduler?.CurrentOf(MediaViewId);
    }

    private ArtistIntroKind GetCachedArtistIntroKind(string? title, string? subtitle)
    {
        if (_cachedArtistKindValid
            && string.Equals(title, _cachedArtistKindTitle, StringComparison.Ordinal)
            && string.Equals(subtitle, _cachedArtistKindSubtitle, StringComparison.Ordinal))
        {
            return _cachedArtistKindResult;
        }

        var kind = ResolveArtistIntroKind(title, subtitle);
        _cachedArtistKindTitle = title;
        _cachedArtistKindSubtitle = subtitle;
        _cachedArtistKindResult = kind;
        _cachedArtistKindValid = true;
        return kind;
    }

    private ArtistIntroKind ResolveActiveLyricArtistKind()
    {
        if (_activity is null || !string.Equals(_activity.ProviderId, MediaViewId, StringComparison.Ordinal))
            return ArtistIntroKind.None;

        var kind = GetCachedArtistIntroKind(_activity.Title, _activity.Subtitle);
        return kind is ArtistIntroKind.Kaf or ArtistIntroKind.Miku ? kind : ArtistIntroKind.None;
    }

    private void ApplyLyricPalette(double lightSurface, bool force = false)
    {
        var t = double.IsFinite(lightSurface) ? Math.Clamp(lightSurface, 0.0, 1.0) : 0.0;
        var kind = ResolveActiveLyricArtistKind();
        if (!force
            && kind == _appliedLyricArtistKind
            && Math.Abs(t - _appliedLyricPaletteLight) <= 0.002)
        {
            return;
        }

        _appliedLyricArtistKind = kind;
        _appliedLyricPaletteLight = t;

        var (mainColor, subColor) = ResolveLyricPaletteColors(kind, t);
        var lyricFg = CreateFrozenBrush(mainColor.A, mainColor.R, mainColor.G, mainColor.B);
        var lyricSubFg = CreateFrozenBrush(subColor.A, subColor.R, subColor.G, subColor.B);

        LyricA.Foreground = lyricFg;
        LyricA.SubForeground = lyricSubFg;
        LyricA.RefreshBrushes();
        LyricB.Foreground = lyricFg;
        LyricB.SubForeground = lyricSubFg;
        LyricB.RefreshBrushes();
        LyricEcho.Foreground = lyricFg;
        LyricEcho.SubForeground = lyricSubFg;
        LyricEcho.RefreshBrushes();
    }

    private void SyncExpandedArtistEmblem(double t)
    {
        var emblemKind = ArtistIntroKind.None;
        if (_activity is not null && string.Equals(_activity.ProviderId, MediaViewId, StringComparison.Ordinal))
        {
            emblemKind = IsRrharilShowTrack(_activity)
                ? ArtistIntroKind.Rrharil
                : GetCachedArtistIntroKind(_activity.Title, _activity.Subtitle);
        }

        if (emblemKind == ArtistIntroKind.None)
        {
            if (ExpandedArtistEmblem.Visibility != Visibility.Collapsed)
                ExpandedArtistEmblem.Visibility = Visibility.Collapsed;
            ExpandedArtistEmblem.SetState(ArtistIntroKind.None, t, GetPixelsPerDip());
            return;
        }

        if (ExpandedArtistEmblem.Visibility != Visibility.Visible)
            ExpandedArtistEmblem.Visibility = Visibility.Visible;
        ExpandedArtistEmblem.SetState(emblemKind, t, GetPixelsPerDip());
    }

    /// <summary>
    /// 统一为当前媒体卡片应用胶囊标题、展开音乐卡片字体/时间/进度条及纯音乐圣殿鎏金流光：
    /// - 花譜（KAF）：樱花粉 / 深山茶玫粉；
    /// - 初音未来（Miku）：冰蓝 / 深苍穹蓝；
    /// - 纯音乐（IsInstrumental）：展开态金色流光歌名/进度条与 G3 封面鎏金细框；
    /// - 其余曲目与非媒体卡片（时钟/电池/天气/AGY）：完整保持默认主题画刷，零串色。
    /// </summary>
    private void ApplyMediaCardSpecialTheme(double lightSurface, bool force = false)
    {
        var t = double.IsFinite(lightSurface) ? Math.Clamp(lightSurface, 0.0, 1.0) : 0.0;
        SyncExpandedArtistEmblem(t);
        var isMedia = _activity is not null && string.Equals(_activity.ProviderId, MediaViewId, StringComparison.Ordinal);
        var isInstrumental = isMedia && _activity!.IsInstrumental;
        var artistKind = isMedia && !isInstrumental ? ResolveActiveLyricArtistKind() : ArtistIntroKind.None;

        // 0=默认, 1=花譜粉, 2=初音蓝, 3=纯音乐(未展开), 4=纯音乐(展开流光)
        var modeKey = isInstrumental
            ? (_expanded ? 4 : 3)
            : artistKind switch
            {
                ArtistIntroKind.Kaf => 1,
                ArtistIntroKind.Miku => 2,
                _ => 0,
            };

        if (modeKey == 4)
        {
            ApplyExpandedInstrumentalGoldVisuals(t, force || _appliedMediaCardThemeKey != 4);
            _appliedMediaCardThemeKey = 4;
            _appliedMediaCardThemeLight = t;
            return;
        }

        if (!force
            && modeKey == _appliedMediaCardThemeKey
            && Math.Abs(t - _appliedMediaCardThemeLight) <= 0.002)
        {
            return;
        }

        _appliedMediaCardThemeKey = modeKey;
        _appliedMediaCardThemeLight = t;
        _appliedInstrumentalSheenAge = -1.0;

        if (ExpandedArtGoldRim.Opacity > 0)
            ExpandedArtGoldRim.Opacity = 0;

        if (modeKey == 1 || modeKey == 2)
        {
            var (mainColor, subColor) = ResolveLyricPaletteColors(artistKind, t);
            var mainBrush = CreateFrozenBrush(mainColor.A, mainColor.R, mainColor.G, mainColor.B);
            var subBrush = CreateFrozenBrush(subColor.A, subColor.R, subColor.G, subColor.B);

            CompactTitle.Foreground = mainBrush;
            CompactAgyMarquee.Foreground = mainBrush;
            CompactSubtitle.Foreground = subBrush;
            CompactSubtitleMarquee.Foreground = subBrush;

            ExpandedTitle.Foreground = mainBrush;
            ExpandedTitleMarquee.Foreground = mainBrush;
            ExpandedSubtitle.Foreground = subBrush;
            ExpandedSubtitleMarquee.Foreground = subBrush;
            MediaTimelineText.Foreground = subBrush;
            MediaElapsedText.Foreground = subBrush;
            MediaRemainingText.Foreground = subBrush;
            ProgressFill.Background = mainBrush;
            ProgressThumb.Fill = mainBrush;
            return;
        }

        if (modeKey == 3)
        {
            // 纯音乐收起态：歌名驻留时用温润鎏金与随后展开的圣殿光棱自然衔接
            var goldMain = LerpFrozenBrush(Color.FromArgb(0xF5, 0xFA, 0xDF, 0x9E), Color.FromArgb(0xF2, 0x96, 0x65, 0x16), t);
            var goldSub = LerpFrozenBrush(Color.FromArgb(0xB3, 0xF0, 0xD2, 0x92), Color.FromArgb(0xA6, 0x87, 0x5E, 0x1E), t);
            CompactTitle.Foreground = goldMain;
            CompactAgyMarquee.Foreground = goldMain;
            CompactSubtitle.Foreground = goldSub;
            CompactSubtitleMarquee.Foreground = goldSub;
            ExpandedTitle.Foreground = goldMain;
            ExpandedTitleMarquee.Foreground = goldMain;
            ExpandedSubtitle.Foreground = goldSub;
            ExpandedSubtitleMarquee.Foreground = goldSub;
            MediaTimelineText.Foreground = goldSub;
            MediaElapsedText.Foreground = goldSub;
            MediaRemainingText.Foreground = goldSub;
            ProgressFill.Background = goldMain;
            ProgressThumb.Fill = goldMain;
            return;
        }

        // 恢复默认画刷（电池省电高亮由 UpdatePowerSaverVisuals 接管，不破坏省电琥珀条）
        var defaultCompactSub = LerpFrozenBrush(Color.FromArgb(0x8F, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x8F, 0x1D, 0x1D, 0x1F), t);
        var defaultTimeline = LerpFrozenBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x9E, 0x1D, 0x1D, 0x1F), t);
        CompactTitle.Foreground = ThemeCompactPrimaryBrush;
        CompactAgyMarquee.Foreground = ThemeCompactPrimaryBrush;
        CompactSubtitle.Foreground = defaultCompactSub;
        CompactSubtitleMarquee.Foreground = defaultCompactSub;

        ExpandedTitle.Foreground = ThemeExpandedPrimaryBrush;
        ExpandedTitleMarquee.Foreground = ThemeExpandedPrimaryBrush;
        ExpandedSubtitle.Foreground = ThemeSecondaryBrush;
        ExpandedSubtitleMarquee.Foreground = ThemeSecondaryBrush;
        MediaTimelineText.Foreground = defaultTimeline;
        MediaElapsedText.Foreground = defaultTimeline;
        MediaRemainingText.Foreground = defaultTimeline;
        ProgressThumb.Fill = ThemeExpandedPrimaryBrush;

        var isPowerCard = _activity is not null && string.Equals(_activity.ProviderId, "power", StringComparison.Ordinal);
        if (!isPowerCard)
            ProgressFill.Background = ResolveProgressFillBrushForTransition(t);
    }

    private static SolidColorBrush GetInstrumentalBrush(ref SolidColorBrush? cached, Color color)
    {
        if (cached is null || cached.Color != color)
        {
            cached = new SolidColorBrush(color);
            cached.Freeze();
        }
        return cached;
    }

    private static bool SameSheenSpan(Size a, Size b)
        => Math.Abs(a.Width - b.Width) <= 0.5 && Math.Abs(a.Height - b.Height) <= 0.5;

    private Size ResolveExpandedTitleSheenSpan(bool paintMarquee)
    {
        var title = _activity?.Title ?? string.Empty;
        var ppd = GetPixelsPerDip();
        var fontSize = paintMarquee ? ExpandedTitleMarquee.FontSize : ExpandedTitle.FontSize;
        if (!double.IsFinite(fontSize) || fontSize <= 0) fontSize = 15.0;

        if (!string.Equals(_cachedSheenExpandedTitle, title, StringComparison.Ordinal)
            || Math.Abs(_cachedSheenExpandedFontSize - fontSize) > 0.01
            || Math.Abs(_cachedSheenExpandedPpd - ppd) > 0.01)
        {
            _cachedSheenExpandedTitle = title;
            _cachedSheenExpandedFontSize = fontSize;
            _cachedSheenExpandedPpd = ppd;
            _cachedSheenExpandedTextWidth = string.IsNullOrEmpty(title)
                ? 0.0
                : MeasureText(title, fontSize, FontWeights.SemiBold, ppd);
        }

        double boxW;
        double spanH;
        if (paintMarquee)
        {
            boxW = ExpandedTitleMarquee.ActualWidth > 1.0
                ? ExpandedTitleMarquee.ActualWidth
                : (double.IsFinite(ExpandedTitleMarquee.MaxWidth) && ExpandedTitleMarquee.MaxWidth > 1.0
                    ? ExpandedTitleMarquee.MaxWidth
                    : 240.0);
            spanH = ExpandedTitleMarquee.ActualHeight > 1.0 ? ExpandedTitleMarquee.ActualHeight : 22.0;
        }
        else
        {
            boxW = ExpandedTitle.ActualWidth > 1.0
                ? ExpandedTitle.ActualWidth
                : (!double.IsNaN(ExpandedTitle.Width) && ExpandedTitle.Width > 1.0
                    ? ExpandedTitle.Width
                    : (double.IsFinite(ExpandedTitle.MaxWidth) && ExpandedTitle.MaxWidth > 1.0
                        ? ExpandedTitle.MaxWidth
                        : 240.0));
            spanH = ExpandedTitle.ActualHeight > 1.0
                ? ExpandedTitle.ActualHeight
                : (double.IsFinite(ExpandedTitle.LineHeight) && ExpandedTitle.LineHeight > 1.0
                    ? ExpandedTitle.LineHeight
                    : 21.0);
        }

        // 单行短歌名紧贴文字实际宽度、多行折行歌名铺满文本容器，确保整段歌名共享一条连续流光进度
        var rawW = _cachedSheenExpandedTextWidth > 1.0
            ? Math.Min(_cachedSheenExpandedTextWidth, boxW)
            : boxW;
        var spanW = Math.Clamp(rawW, Math.Min(40.0, boxW), Math.Max(40.0, boxW));
        return new Size(spanW, spanH);
    }

    private Size ResolveCompactTitleSheenSpan()
    {
        var title = _activity?.Title ?? string.Empty;
        var ppd = GetPixelsPerDip();
        var fontSize = CompactAgyMarquee.FontSize;
        if (!double.IsFinite(fontSize) || fontSize <= 0) fontSize = 12.5;

        if (!string.Equals(_cachedSheenCompactTitle, title, StringComparison.Ordinal)
            || Math.Abs(_cachedSheenCompactFontSize - fontSize) > 0.01
            || Math.Abs(_cachedSheenCompactPpd - ppd) > 0.01)
        {
            _cachedSheenCompactTitle = title;
            _cachedSheenCompactFontSize = fontSize;
            _cachedSheenCompactPpd = ppd;
            _cachedSheenCompactTextWidth = string.IsNullOrEmpty(title)
                ? 0.0
                : MeasureText(title, fontSize, CompactAgyMarquee.FontWeight, ppd);
        }

        var boxW = CompactAgyMarquee.ActualWidth > 1.0
            ? CompactAgyMarquee.ActualWidth
            : (double.IsFinite(CompactAgyMarquee.MaxWidth) && CompactAgyMarquee.MaxWidth > 1.0
                ? CompactAgyMarquee.MaxWidth
                : 180.0);
        var rawW = _cachedSheenCompactTextWidth > 1.0
            ? Math.Min(_cachedSheenCompactTextWidth, boxW)
            : boxW;
        var spanW = Math.Clamp(rawW, Math.Min(32.0, boxW), Math.Max(32.0, boxW));
        var spanH = CompactAgyMarquee.ActualHeight > 1.0 ? CompactAgyMarquee.ActualHeight : 18.0;
        return new Size(spanW, spanH);
    }

    private void ApplyExpandedInstrumentalGoldVisuals(double t, bool force)
    {
        var reduced = MotionPreferences.IsReducedMotion || _activity?.IsPlaying != true;
        var effectiveAge = reduced ? 1.70 : _instrumentalAge;
        // 弹簧尚未收尾或重新入场时两层都要着色。暂停时也要补齐首个可见帧。
        var paintCompact = !_compactOpacity.IsAtRest || _compactOpacity.Target > 0 || CompactContent.Opacity > 0;
        var paintMarquee = ExpandedTitleMarquee.Visibility == Visibility.Visible;
        var expandedSpan = ResolveExpandedTitleSheenSpan(paintMarquee);
        var compactSpan = paintCompact ? ResolveCompactTitleSheenSpan() : default;
        if (!force
            && _instrumentalTitleSheenBrush is not null
            && ReferenceEquals(ExpandedTitle.Foreground, _instrumentalTitleSheenBrush)
            && SameSheenSpan(expandedSpan, _appliedExpandedTitleSheenSpan)
            && (!paintCompact
                || (_instrumentalCompactTitleSheenBrush is not null
                    && ReferenceEquals(CompactAgyMarquee.Foreground, _instrumentalCompactTitleSheenBrush)
                    && SameSheenSpan(compactSpan, _appliedCompactTitleSheenSpan)))
            && (!paintMarquee || ReferenceEquals(ExpandedTitleMarquee.Foreground, _instrumentalTitleSheenBrush))
            && Math.Abs(t - _appliedMediaCardThemeLight) <= 0.002
            && Math.Abs(effectiveAge - _appliedInstrumentalSheenAge) < 0.004)
        {
            return;
        }

        _appliedInstrumentalSheenAge = effectiveAge;
        _appliedExpandedTitleSheenSpan = expandedSpan;
        if (paintCompact) _appliedCompactTitleSheenSpan = compactSpan;

        var seed = Rendering.InstrumentalPrism.ComputeTrackSheenSeed(_activity?.Title, _activity?.Subtitle);
        var titleSheenSample = reduced
            ? new Rendering.InstrumentalPrism.OrganicSheenSample(0.46, 0.24, 0.85, 0.18, 0.95, 0)
            : Rendering.InstrumentalPrism.EvaluateOrganicSheen(effectiveAge + 0.55, seed, ref _titleSheenCursor);
        var trackSheenSample = reduced
            ? new Rendering.InstrumentalPrism.OrganicSheenSample(0.58, 0.26, 0.85, 0.18, 0.95, 0)
            : Rendering.InstrumentalPrism.EvaluateOrganicSheen(effectiveAge + 1.15, seed ^ 0xA5A5A5A5u, ref _trackSheenCursor);
        var rimSheenSample = reduced
            ? new Rendering.InstrumentalPrism.OrganicSheenSample(0.50, 0.26, 0.80, 0.28, 0.90, 0)
            : Rendering.InstrumentalPrism.EvaluateOrganicSheen(effectiveAge + 1.85, seed ^ 0x5A5A5A5Au, ref _rimSheenCursor);

        var titleSheen = UpdateInstrumentalGoldSheenBrush(
            ref _instrumentalTitleSheenBrush, t, titleSheenSample, forProgressTrack: false, absoluteSpan: expandedSpan);
        var trackSheen = UpdateInstrumentalGoldSheenBrush(ref _instrumentalTrackSheenBrush, t, trackSheenSample, forProgressTrack: true);
        var goldSub = GetInstrumentalBrush(ref _instrumentalSubtitleBrush,
            LerpColor(Color.FromArgb(0xBF, 0xF3, 0xD8, 0x9B), Color.FromArgb(0xAD, 0x8A, 0x60, 0x1E), t));
        var goldThumb = GetInstrumentalBrush(ref _instrumentalThumbBrush,
            LerpColor(Color.FromRgb(0xFF, 0xF3, 0xCC), Color.FromRgb(0xB5, 0x7E, 0x1F), t));

        if (paintCompact)
        {
            var compactSheen = UpdateInstrumentalGoldSheenBrush(
                ref _instrumentalCompactTitleSheenBrush, t, titleSheenSample, forProgressTrack: false, absoluteSpan: compactSpan);
            if (!ReferenceEquals(CompactTitle.Foreground, compactSheen)) CompactTitle.Foreground = compactSheen;
            if (!ReferenceEquals(CompactAgyMarquee.Foreground, compactSheen)) CompactAgyMarquee.Foreground = compactSheen;
            else CompactAgyMarquee.InvalidateVisual();
            if (!ReferenceEquals(CompactSubtitle.Foreground, goldSub)) CompactSubtitle.Foreground = goldSub;
            if (!ReferenceEquals(CompactSubtitleMarquee.Foreground, goldSub)) CompactSubtitleMarquee.Foreground = goldSub;
        }
        if (!ReferenceEquals(ExpandedTitle.Foreground, titleSheen)) ExpandedTitle.Foreground = titleSheen;
        if (paintMarquee)
        {
            if (!ReferenceEquals(ExpandedTitleMarquee.Foreground, titleSheen)) ExpandedTitleMarquee.Foreground = titleSheen;
            else ExpandedTitleMarquee.InvalidateVisual();
        }
        if (!ReferenceEquals(ExpandedSubtitle.Foreground, goldSub)) ExpandedSubtitle.Foreground = goldSub;
        if (!ReferenceEquals(ExpandedSubtitleMarquee.Foreground, goldSub)) ExpandedSubtitleMarquee.Foreground = goldSub;
        if (!ReferenceEquals(MediaTimelineText.Foreground, goldSub)) MediaTimelineText.Foreground = goldSub;
        if (!ReferenceEquals(MediaElapsedText.Foreground, goldSub)) MediaElapsedText.Foreground = goldSub;
        if (!ReferenceEquals(MediaRemainingText.Foreground, goldSub)) MediaRemainingText.Foreground = goldSub;
        if (!ReferenceEquals(ProgressFill.Background, trackSheen)) ProgressFill.Background = trackSheen;
        if (!ReferenceEquals(ProgressThumb.Fill, goldThumb)) ProgressThumb.Fill = goldThumb;

        // 88×88 G3 封面鎏金流光细框（随有机双谐波自然呼吸，无机械周期感）
        var rimBrush = UpdateInstrumentalGoldSheenBrush(ref _instrumentalRimSheenBrush, t, rimSheenSample, forProgressTrack: true);
        if (!ReferenceEquals(ExpandedArtGoldRim.Stroke, rimBrush)) ExpandedArtGoldRim.Stroke = rimBrush;
        var rimBreath = reduced
            ? 0.78
            : 0.64 + (0.14 * (0.5 + (0.5 * Math.Sin(effectiveAge * 1.37))))
                   + (0.10 * (0.5 + (0.5 * Math.Sin((effectiveAge * 2.23) + 1.1))));
        SetOpacityIfChanged(ExpandedArtGoldRim, rimBreath);
    }

    internal bool HasSpecialMediaProgressFillOverride()
    {
        if (_activity is null || !string.Equals(_activity.ProviderId, MediaViewId, StringComparison.Ordinal))
            return false;
        return _activity.IsInstrumental || ResolveActiveLyricArtistKind() != ArtistIntroKind.None;
    }

    private (double Width, double Height) GetBaseArtistIntroPillSize() => _artistIntroKind switch
    {
        ArtistIntroKind.AlanWalker => (AlanWalkerIntroView.TargetPillWidth, AlanWalkerIntroView.TargetPillHeight),
        ArtistIntroKind.Kaf => (KafIntroView.TargetPillWidth, KafIntroView.TargetPillHeight),
        ArtistIntroKind.Miku => (MikuIntroView.TargetPillWidth, MikuIntroView.TargetPillHeight),
        _ => (PillMinWidth, PillHeight),
    };

    private (double Width, double Height) GetActiveArtistIntroPillSize()
    {
        if (_artistIntroExpandStarted && !_artistIntroInHandoff && _artistIntroLastH1Frame.PillWidth > 1.0)
            return (_artistIntroLastH1Frame.PillWidth, _artistIntroLastH1Frame.PillHeight);
        return GetBaseArtistIntroPillSize();
    }

    private (double LeftLocal, double RightLocal) GetActiveArtistIntroLockupBounds()
    {
        var ppd = GetPixelsPerDip();
        return _artistIntroKind switch
        {
            ArtistIntroKind.AlanWalker => AlanWalkerIntroView.GetLockupLocalHorizontalBounds(),
            ArtistIntroKind.Kaf => KafIntro.GetLockupLocalHorizontalBounds(ppd),
            ArtistIntroKind.Miku => MikuIntro.GetLockupLocalHorizontalBounds(ppd),
            _ => (-50.0, 50.0),
        };
    }

    internal static Color ResolveArtistIntroTitleColor(ArtistIntroKind kind, bool isInstrumental, double lightSurface)
    {
        var t = double.IsFinite(lightSurface) ? Math.Clamp(lightSurface, 0.0, 1.0) : 0.0;
        if (isInstrumental)
            return LerpColor(Color.FromArgb(0xF5, 0xFA, 0xDF, 0x9E), Color.FromArgb(0xF2, 0x96, 0x65, 0x16), t);

        return kind switch
        {
            ArtistIntroKind.Kaf => ResolveLyricPaletteColors(ArtistIntroKind.Kaf, t).Main,
            ArtistIntroKind.Miku => ResolveLyricPaletteColors(ArtistIntroKind.Miku, t).Main,
            _ => LerpColor(Color.FromArgb(0xF5, 0xF5, 0xF7, 0xFA), Color.FromArgb(0xF2, 0x1D, 0x1D, 0x1F), t),
        };
    }

    private ArtistIntroTitleSlideView.H1FrameState EvaluateCurrentArtistIntroH1Frame()
    {
        var (introW, introH) = GetBaseArtistIntroPillSize();
        var startW = _artistIntroExpandStarted ? _artistIntroExpandStartW : introW;
        var startH = _artistIntroExpandStarted ? _artistIntroExpandStartH : introH;
        var (leftLocal, rightLocal) = GetActiveArtistIntroLockupBounds();
        var maxExpandedW = Math.Clamp(_artistIntroMaxExpandedWidth, introW, PillMaxWidth);
        return ArtistIntroTitleSlideView.EvaluateH1Frame(
            elapsedSeconds: _artistIntroAge,
            extendStartSeconds: ArtistIntroTitleSlideView.GetExtendStartSeconds(_artistIntroKind),
            introWidth: introW,
            introHeight: introH,
            startWidth: startW,
            startHeight: startH,
            maxExpandedWidth: maxExpandedW,
            lockLeftLocal: leftLocal,
            lockRightLocal: rightLocal,
            rawTitleWidth: _artistIntroRawTitleWidth,
            hasTitle: !string.IsNullOrWhiteSpace(_artistIntroTitle));
    }

    private void HandleArtistIntroOnActivity(
        Contracts.IslandActivity? activity,
        Contracts.IslandActivity? prevActivity)
    {
        if (activity is null || !string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal))
        {
            FinishArtistIntro(reapplyState: false);
            if (activity is null || !ResolveActualBackgroundMediaPlaying())
                _lastArtistIntroTrackKey = null;
            return;
        }

        var kind = ResolveArtistIntroKind(activity.Title, activity.Subtitle);
        if (kind == ArtistIntroKind.None)
        {
            _lastArtistIntroTrackKey = null;
            FinishArtistIntro(reapplyState: false);
            return;
        }

        var trackKey = $"{kind}:{AlanWalkerIntroView.BuildTrackDedupKey(activity.Title, activity.Subtitle)}";
        if (string.Equals(trackKey, _lastArtistIntroTrackKey, StringComparison.Ordinal))
        {
            if (!activity.IsPlaying && IsArtistIntroActive)
                FinishArtistIntro(reapplyState: false);
            return;
        }

        if (IsArtistIntroActive)
            FinishArtistIntro(reapplyState: false);

        if (!activity.IsPlaying)
            return;

        var isColdStart = _lastArtistIntroTrackKey is null
            && (prevActivity is null || !string.Equals(prevActivity.ProviderId, MediaViewId, StringComparison.Ordinal));
        _lastArtistIntroTrackKey = trackKey;
        if (isColdStart && IsColdStartMidSong(activity))
            return;

        TryStartArtistIntro(activity, kind);
    }

    private bool IsColdStartMidSong(Contracts.IslandActivity activity)
    {
        var threshold = TimeSpan.FromSeconds(15);
        if (activity.LyricPosition > threshold)
            return true;
        var timeline = GetActiveMediaTimeline();
        if (timeline.Duration > TimeSpan.Zero)
            return timeline.Position > threshold;
        return activity.Progress is { } progress
            && double.IsFinite(progress)
            && progress > 0.15;
    }

    private bool TryStartArtistIntro(Contracts.IslandActivity activity, ArtistIntroKind kind)
    {
        if (kind == ArtistIntroKind.None
            || _isClosed
            || MotionPreferences.IsReducedMotion
            || _expanded
            || _welcomeActive
            || _updateBannerActive
            || _bootGreetingActive
            || _shelfMode is not null
            || _airpodsActive
            || IsAgyQuotaCardVisible
            || IsRecentMediaCardVisible
            || activity.Cue?.End is not null
            || ComputeState() != IslandVisualState.Pill)
        {
            return false;
        }

        FinishEcho();
        FinishKineticTitleToLyric();
        FinishRoseExit(restoreCompactVisuals: false);
        _roseMix.SnapTo(0);
        _instrumentalMix.SnapTo(0);
        _instrumentalAge = 0;

        _artistIntroKind = kind;
        _artistIntroInHandoff = false;
        _artistIntroExpandStarted = false;
        _artistIntroAge = 0.0;
        _artistIntroTitle = (activity.Title ?? "").Trim();
        _artistIntroRawTitleWidth = ArtistIntroTitleSlideView.MeasureTitleWidth(
            _artistIntroTitle,
            TryFindResource("UiFont") as FontFamily,
            GetPixelsPerDip());
        var (baseW, baseH) = GetBaseArtistIntroPillSize();
        _artistIntroExpandStartW = baseW;
        _artistIntroExpandStartH = baseH;
        _artistIntroMaxExpandedWidth = PillMaxWidth;

        ArtistIntroLockupScale.ScaleX = 1.0;
        ArtistIntroLockupScale.ScaleY = 1.0;
        ArtistIntroLockupShift.X = 0.0;
        ArtistIntroLockupShift.Y = 0.0;

        ArtistIntroTitleSlide.Opacity = 0;
        ArtistIntroTitleSlide.Visibility = Visibility.Collapsed;
        ArtistIntroTitleSlide.Reset();

        AlanWalkerIntro.Opacity = 0;
        AlanWalkerIntro.Visibility = Visibility.Collapsed;
        AlanWalkerIntro.Reset();

        KafIntro.Opacity = 0;
        KafIntro.Visibility = Visibility.Collapsed;
        KafIntro.Reset();

        MikuIntro.Opacity = 0;
        MikuIntro.Visibility = Visibility.Collapsed;
        MikuIntro.Reset();

        switch (kind)
        {
            case ArtistIntroKind.AlanWalker:
                AlanWalkerIntro.Visibility = Visibility.Visible;
                AlanWalkerIntro.UpdateState(0.0, _lightSurface.Current);
                break;
            case ArtistIntroKind.Kaf:
                KafIntro.Visibility = Visibility.Visible;
                KafIntro.UpdateState(0.0, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
                break;
            case ArtistIntroKind.Miku:
                MikuIntro.Visibility = Visibility.Visible;
                MikuIntro.UpdateState(0.0, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
                break;
        }

        _artistIntroLastH1Frame = EvaluateCurrentArtistIntroH1Frame();
        ApplyArtistIntro();
        HookRender();
        return true;
    }

    private void FinishArtistIntro(bool reapplyState)
    {
        if (!IsArtistIntroActive) return;
        _artistIntroKind = ArtistIntroKind.None;
        _artistIntroInHandoff = false;
        _artistIntroExpandStarted = false;
        _artistIntroAge = 0.0;
        _artistIntroTitle = "";
        _artistIntroRawTitleWidth = 0.0;
        _artistIntroLastH1Frame = default;

        ArtistIntroLockupScale.ScaleX = 1.0;
        ArtistIntroLockupScale.ScaleY = 1.0;
        ArtistIntroLockupShift.X = 0.0;
        ArtistIntroLockupShift.Y = 0.0;

        ArtistIntroTitleSlide.Opacity = 0;
        ArtistIntroTitleSlide.Visibility = Visibility.Collapsed;
        ArtistIntroTitleSlide.Reset();

        AlanWalkerIntro.Opacity = 0;
        AlanWalkerIntro.Visibility = Visibility.Collapsed;
        AlanWalkerIntro.Reset();

        KafIntro.Opacity = 0;
        KafIntro.Visibility = Visibility.Collapsed;
        KafIntro.Reset();

        MikuIntro.Opacity = 0;
        MikuIntro.Visibility = Visibility.Collapsed;
        MikuIntro.Reset();

        if (_roseMix.Current <= 0.001 && _roseMix.Target <= 0.001)
        {
            SetOpacityIfChanged(CompactArt, 1.0);
            SetOpacityIfChanged(CompactTextSlot, 1.0);
            SetOpacityIfChanged(Spectrum, 1.0);
        }

        if (reapplyState && !_isClosed)
            ApplyState(animate: true);
    }

    private void StepArtistIntro(double dt)
    {
        if (!IsArtistIntroActive) return;

        if (_activity is null
            || !_activity.IsPlaying
            || !string.Equals(_activity.ProviderId, MediaViewId, StringComparison.Ordinal)
            || _expanded
            || _welcomeActive
            || _updateBannerActive
            || _bootGreetingActive
            || _shelfMode is not null
            || _airpodsActive
            || IsAgyQuotaCardVisible
            || IsRecentMediaCardVisible
            || MotionPreferences.IsReducedMotion
            || ComputeState() != IslandVisualState.Pill)
        {
            FinishArtistIntro(reapplyState: true);
            return;
        }

        _artistIntroAge += dt;

        var extendStart = ArtistIntroTitleSlideView.GetExtendStartSeconds(_artistIntroKind);
        if (!_artistIntroExpandStarted && _artistIntroAge >= extendStart)
        {
            _artistIntroExpandStarted = true;
            _artistIntroExpandStartW = _width.Current;
            _artistIntroExpandStartH = _height.Current;
        }

        var h1 = EvaluateCurrentArtistIntroH1Frame();
        if (h1.InDwell && !_activity.IsInstrumental && !string.IsNullOrWhiteSpace(_activity.Lyric))
        {
            // 歌词在 H1 定格期已到达时提前切入退场段，避免长时间遮挡首句人声
            if (h1.HasTitle)
            {
                _width.SnapTo(h1.PillWidth);
                _height.SnapTo(h1.PillHeight);
                _radius.SnapTo(h1.PillRadius);
            }
            var exitStart = extendStart + ArtistIntroTitleSlideView.ExtendDurationSeconds + ArtistIntroTitleSlideView.DwellAfterExtendSeconds;
            if (_artistIntroAge < exitStart)
            {
                _artistIntroAge = exitStart;
                h1 = EvaluateCurrentArtistIntroH1Frame();
            }
        }
        _artistIntroLastH1Frame = h1;

        if (h1.Completed)
        {
            FinishArtistIntro(reapplyState: true);
            return;
        }

        if ((h1.InExtend || h1.InDwell) && h1.HasTitle)
        {
            // H1 核心同步律：岛体宽高、开场字标与歌名共用同一条 cubic-bezier(.32,.72,0,1) 曲线同帧推进，绝不超前撞边
            _width.SnapTo(h1.PillWidth);
            _height.SnapTo(h1.PillHeight);
            _radius.SnapTo(h1.PillRadius);
        }

        if (h1.InExit && !_artistIntroInHandoff)
        {
            _artistIntroInHandoff = true;
            ApplyState(animate: true);
        }

        var clampedViewAge = Math.Min(_artistIntroAge, ArtistIntroTitleSlideView.GetViewHoldClampSeconds(_artistIntroKind));
        if (_artistIntroKind == ArtistIntroKind.AlanWalker)
            AlanWalkerIntro.UpdateState(clampedViewAge, _lightSurface.Current);
        else if (_artistIntroKind == ArtistIntroKind.Kaf)
            KafIntro.UpdateState(clampedViewAge, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
        else if (_artistIntroKind == ArtistIntroKind.Miku)
            MikuIntro.UpdateState(clampedViewAge, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
    }

    private void ApplyArtistIntro()
    {
        if (!IsArtistIntroActive)
        {
            HideArtistIntroElement(AlanWalkerIntro);
            HideArtistIntroElement(KafIntro);
            HideArtistIntroElement(MikuIntro);
            HideArtistIntroElement(ArtistIntroTitleSlide);
            return;
        }

        var h1 = EvaluateCurrentArtistIntroH1Frame();
        _artistIntroLastH1Frame = h1;

        var clampedViewAge = Math.Min(_artistIntroAge, ArtistIntroTitleSlideView.GetViewHoldClampSeconds(_artistIntroKind));
        var lockScale = h1.LockScale;
        if (Math.Abs(ArtistIntroLockupScale.ScaleX - lockScale) > 1e-5)
        {
            ArtistIntroLockupScale.ScaleX = lockScale;
            ArtistIntroLockupScale.ScaleY = lockScale;
        }
        SetTranslateXIfChanged(ArtistIntroLockupShift, h1.LockCenterX);

        if (_artistIntroKind == ArtistIntroKind.AlanWalker)
        {
            HideArtistIntroElement(KafIntro);
            HideArtistIntroElement(MikuIntro);
            AlanWalkerIntro.UpdateState(clampedViewAge, _lightSurface.Current);
            SetOpacityIfChanged(AlanWalkerIntro, h1.IntroOverlayAlpha);
        }
        else if (_artistIntroKind == ArtistIntroKind.Kaf)
        {
            HideArtistIntroElement(AlanWalkerIntro);
            HideArtistIntroElement(MikuIntro);
            KafIntro.UpdateState(clampedViewAge, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
            SetOpacityIfChanged(KafIntro, h1.IntroOverlayAlpha);
        }
        else if (_artistIntroKind == ArtistIntroKind.Miku)
        {
            HideArtistIntroElement(AlanWalkerIntro);
            HideArtistIntroElement(KafIntro);
            MikuIntro.UpdateState(clampedViewAge, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
            SetOpacityIfChanged(MikuIntro, h1.IntroOverlayAlpha);
        }

        if (h1.HasTitle && h1.TitleAlpha > 0.004)
        {
            if (ArtistIntroTitleSlide.Visibility != Visibility.Visible)
                ArtistIntroTitleSlide.Visibility = Visibility.Visible;
            var titleColor = ResolveArtistIntroTitleColor(
                _artistIntroKind,
                _activity?.IsInstrumental == true,
                _lightSurface.Current);
            ArtistIntroTitleSlide.UpdateVisual(
                _artistIntroTitle,
                h1.TitleMaxWidth,
                titleColor,
                TryFindResource("UiFont") as FontFamily,
                GetPixelsPerDip(),
                h1.TitleX,
                h1.RevealEdgeX,
                h1.TitleAlpha,
                _artistIntroKind switch
                {
                    ArtistIntroKind.Kaf => KafIntroView.LatinBaselineOffset * lockScale,
                    ArtistIntroKind.Miku => MikuIntroView.NameBaselineOffset * lockScale,
                    _ => null,
                });
            SetOpacityIfChanged(ArtistIntroTitleSlide, 1.0);
        }
        else
        {
            HideArtistIntroElement(ArtistIntroTitleSlide);
        }

        SetOpacityIfChanged(CompactArt, h1.MediaInOpacity);
        SetOpacityIfChanged(CompactTextSlot, h1.MediaInOpacity);
        SetOpacityIfChanged(Spectrum, h1.MediaInOpacity);
    }

    private static void HideArtistIntroElement(UIElement el)
    {
        if (el.Visibility == Visibility.Visible)
            el.Visibility = Visibility.Collapsed;
        if (el.Opacity > 0)
            el.Opacity = 0;
    }

    private bool TryStartKineticTitleToLyric(
        string title,
        string? artist,
        string lyric,
        string? sub,
        double ppd)
    {
        if (MotionPreferences.IsReducedMotion
            || _expanded
            || _roseExitActive
            || !IsCompactLyricViewActive
            || string.IsNullOrWhiteSpace(title)
            || string.IsNullOrWhiteSpace(lyric))
        {
            return false;
        }

        var isLight = _lightSurface.Current > 0.5;
        var uiFont = TryFindResource("UiFont") as FontFamily;
        var lyricArtistKind = ResolveActiveLyricArtistKind();
        Brush? kineticLyricFg = null;
        Brush? kineticSubFg = null;
        if (lyricArtistKind != ArtistIntroKind.None)
        {
            var (mc, sc) = ResolveLyricPaletteColors(lyricArtistKind, isLight ? 1.0 : 0.0);
            kineticLyricFg = CreateFrozenBrush(mc.A, mc.R, mc.G, mc.B);
            kineticSubFg = CreateFrozenBrush(sc.A, sc.R, sc.G, sc.B);
        }
        if (!KineticTitleLyric.Configure(title, artist, lyric, sub, _compactTextSlotWidth, ppd, isLight, uiFont, kineticLyricFg, kineticSubFg))
            return false;

        _kineticActive = true;
        _kineticAge = 0;
        _kineticTitle = title;
        _kineticArtist = artist;
        _kineticLyric = lyric;
        _kineticSub = sub;
        _kineticIsLight = isLight;

        KineticTitleLyric.Visibility = Visibility.Visible;
        KineticTitleLyric.Opacity = 1;
        KineticTitleLyric.SetProgress(0);
        TitleGroup.Opacity = 0;
        LyricGroup.Opacity = 0;
        return true;
    }

    private void FinishKineticTitleToLyric()
    {
        if (!_kineticActive) return;
        _kineticActive = false;
        _kineticAge = 0;
        KineticTitleLyric.Opacity = 0;
        KineticTitleLyric.Visibility = Visibility.Collapsed;
        KineticTitleLyric.Clear();
        _lyricDirty = true;
        ApplyLyricVisuals();
    }

    private void StepKineticTitleToLyric(double dt)
    {
        if (!_kineticActive) return;
        if (_activity?.IsPlaying != true
            || _expanded
            || !IsCompactLyricViewActive
            || MotionPreferences.IsReducedMotion
            || _roseMix.Target > 0.5
            || _instrumentalMix.Target > 0.5)
        {
            FinishKineticTitleToLyric();
            return;
        }

        var nowLight = _lightSurface.Current > 0.5;
        if (nowLight != _kineticIsLight)
        {
            var curP = Math.Clamp(_kineticAge / KineticTitleLyricView.DurationSeconds, 0.0, 1.0);
            var uiFont = TryFindResource("UiFont") as FontFamily;
            var lyricArtistKind = ResolveActiveLyricArtistKind();
            Brush? kineticLyricFg = null;
            Brush? kineticSubFg = null;
            if (lyricArtistKind != ArtistIntroKind.None)
            {
                var (mc, sc) = ResolveLyricPaletteColors(lyricArtistKind, nowLight ? 1.0 : 0.0);
                kineticLyricFg = CreateFrozenBrush(mc.A, mc.R, mc.G, mc.B);
                kineticSubFg = CreateFrozenBrush(sc.A, sc.R, sc.G, sc.B);
            }
            if (KineticTitleLyric.Configure(_kineticTitle, _kineticArtist, _kineticLyric, _kineticSub, _compactTextSlotWidth, GetPixelsPerDip(), nowLight, uiFont, kineticLyricFg, kineticSubFg))
            {
                _kineticIsLight = nowLight;
                KineticTitleLyric.SetProgress(curP);
            }
        }

        _kineticAge += dt;
        var p = _kineticAge / KineticTitleLyricView.DurationSeconds;
        if (p >= 1.0)
        {
            FinishKineticTitleToLyric();
            return;
        }

        KineticTitleLyric.SetProgress(p);
    }

    private void StartEcho(string line, string? sub, int repeat, double ppd)
    {
        var prevRepeat = LyricIn.RepeatCount;
        _echoIncremental = prevRepeat > 1;
        _echoAge = 0;
        _echoActive = true;

        if (_echoIncremental)
            LyricIn.SetRepeatVisual(repeat, scale: 1.0, opacity: 1.0, glow: 0.0);
        else
            LyricIn.SetRepeatVisual(repeat, scale: 0.4, opacity: 0.0, glow: 0.0);

        _echoScrolling = LyricIn.IsScrolling;
        var reserve = LyricIn.EffectiveBadgeReserve;
        LyricEcho.SetExternalBadgeReserve(reserve);
        LyricEcho.SetText(line, sub, LyricFontSize, ppd);
        LyricEcho.SyncScrollTime(LyricIn.ScrollTime);

        var slotW = LyricEcho.ActualWidth > 1 ? LyricEcho.ActualWidth : LyricEcho.MaxTextWidth;
        var originX = _echoScrolling && slotW > 1 && reserve > 0
            ? Math.Clamp((slotW - reserve) / (2.0 * slotW), 0.25, 0.5)
            : 0.5;
        LyricEcho.RenderTransformOrigin = new Point(originX, 0.5);
        LyricEcho.Effect = Skip("blur") ? null : _echoBlur;
        StepEcho(0);
    }

    private void FinishEcho()
    {
        if (!_echoActive) return;
        _echoActive = false;
        _echoIncremental = false;
        _echoScrolling = false;
        LyricEcho.Opacity = 0;
        LyricEcho.Effect = null;
        LyricEcho.SetExternalBadgeReserve(0);
        LyricEcho.RenderTransformOrigin = new Point(0.5, 0.5);
        EchoScale.ScaleX = 1;
        EchoScale.ScaleY = 1;
        LyricIn.SetRepeat(LyricIn.RepeatCount);
    }

    private void StepEcho(double dt)
    {
        if (!_echoActive) return;
        _echoAge += dt;
        if (_echoAge >= .9 || _activity?.IsPlaying != true || _expanded || !IsCompactLyricViewActive || MotionPreferences.IsReducedMotion)
        {
            FinishEcho();
            return;
        }

        // CSS cubic-bezier: x is time, y can overshoot for the 450 ms badge pop.
        static double Ease(double x, double x1, double y1, double x2)
        {
            if (x <= 0 || x >= 1) return Math.Clamp(x, 0, 1);
            static double Curve(double t, double a, double b) =>
                3 * (1 - t) * t * ((1 - t) * a + t * b) + t * t * t;
            double lo = 0, hi = 1;
            for (int i = 0; i < 14; i++)
            {
                var mid = (lo + hi) / 2;
                if (Curve(mid, x1, x2) < x) lo = mid; else hi = mid;
            }
            return Curve((lo + hi) / 2, y1, 1);
        }

        var p = Ease(_echoAge / .9, .2, .7, .2);
        if (_echoScrolling)
        {
            // 长句滚动态：使用受裁切约束的轻柔竖向呼吸回声，避免水平 1.28× 溢出徽章区或与跑马灯打架
            LyricEcho.Opacity = .38 * (1 - p);
            EchoScale.ScaleX = 1 + .04 * p;
            EchoScale.ScaleY = 1 + .14 * p;
            _echoBlur.Radius = 2.4 * p;
        }
        else
        {
            LyricEcho.Opacity = .55 * (1 - p);
            EchoScale.ScaleX = EchoScale.ScaleY = 1 + .28 * p;
            _echoBlur.Radius = 3 * p;
        }
        LyricEcho.SyncScrollTime(LyricIn.ScrollTime);

        if (_echoIncremental)
        {
            // ×2 -> ×3..×7 递增：保持徽章全程满不透明（绝不闪灭），给一次利落弹性脉冲 + 轻柔高光
            var u = Math.Clamp(_echoAge / .42, 0, 1);
            var bump = Math.Sin(u * Math.PI) * Math.Pow(1 - 0.45 * u, 1.2);
            LyricIn.SetRepeatVisual(LyricIn.RepeatCount, 1.0 + .24 * bump, opacity: 1.0, glow: .45 * bump);
        }
        else
        {
            var pop = Ease(_echoAge / .45, .3, 1.6, .5);
            var glow = Math.Sin(Math.Clamp(_echoAge / .45, 0, 1) * Math.PI) * .30;
            LyricIn.SetRepeatVisual(LyricIn.RepeatCount, .4 + .6 * pop, Math.Clamp(pop, 0, 1), glow);
        }
    }

    private void TryStartRoseExit()
    {
        if (_isClosed || MotionPreferences.IsReducedMotion) return;

        _roseExitActive = true;
        _roseExitAge = 0.0;
        _roseMix.SnapTo(0);
        _roseClockCue = null;

        RoseExitPrism.Begin(RoseGlass.For(InterludeRose.Variant).ExitPalette);
        RoseExitPrism.Visibility = Visibility.Visible;
        RoseExitPrism.Opacity = 1.0;
        HookRender();
    }

    private void StepRoseExit(double dt)
    {
        if (!_roseExitActive) return;

        if (_isClosed
            || MotionPreferences.IsReducedMotion
            || _expanded
            || _welcomeActive
            || _updateBannerActive
            || _bootGreetingActive
            || _shelfMode is not null
            || _airpodsActive
            || IsAgyQuotaCardVisible
            || IsRecentMediaCardVisible
            || IsArtistIntroActive
            || ComputeState() != IslandVisualState.Pill)
        {
            FinishRoseExit(restoreCompactVisuals: true);
            return;
        }

        _roseExitAge += dt;
        var frame = RoseExitPrismView.EvaluateFrame(_roseExitAge);
        if (frame.Completed)
        {
            FinishRoseExit(restoreCompactVisuals: true);
        }
    }

    private void FinishRoseExit(bool restoreCompactVisuals)
    {
        if (!_roseExitActive && RoseExitPrism.Visibility != Visibility.Visible)
        {
            ResetRoseExitTransforms();
            return;
        }

        _roseExitActive = false;
        _roseExitAge = 0.0;

        RoseExitPrism.Opacity = 0;
        RoseExitPrism.Visibility = Visibility.Collapsed;
        RoseExitPrism.Reset();
        ResetRoseExitTransforms();

        if (_instrumentalMix.Current <= 0.001 && _instrumentalMix.Target <= 0.001 && CompactArtGoldRim.Opacity > 0)
            CompactArtGoldRim.Opacity = 0;

        if (restoreCompactVisuals && !IsArtistIntroActive && _roseMix.Current <= 0.001 && _roseMix.Target <= 0.001)
        {
            SetOpacityIfChanged(InterludeRose, 0.0);
            SetOpacityIfChanged(RoseWings, 0.0);
            SetOpacityIfChanged(CompactArt, 1.0);
            SetOpacityIfChanged(CompactTextSlot, 1.0);
            SetOpacityIfChanged(Spectrum, 1.0);
        }
    }

    private void ResetRoseExitTransforms()
    {
        if (RoseRotate.Angle != 0.0) RoseRotate.Angle = 0.0;
        if (RoseWingsScale.ScaleX != 1.0) RoseWingsScale.ScaleX = 1.0;
        if (RoseWingsScale.ScaleY != 1.0) RoseWingsScale.ScaleY = 1.0;
        InterludeRose.SetExitSparkBoost(1.0);
        if (InterludeRose.Effect is not null) InterludeRose.Effect = null;

        if (CompactArtScale.ScaleX != 1.0) CompactArtScale.ScaleX = 1.0;
        if (CompactArtScale.ScaleY != 1.0) CompactArtScale.ScaleY = 1.0;

        if (LyricGroupScale.ScaleX != 1.0) LyricGroupScale.ScaleX = 1.0;
        if (LyricGroupScale.ScaleY != 1.0) LyricGroupScale.ScaleY = 1.0;
        if (LyricGroup.Clip is not null) LyricGroup.Clip = null;
        if (LyricGroup.Effect is not null) LyricGroup.Effect = null;

        if (SpectrumScale.ScaleX != 1.0) SpectrumScale.ScaleX = 1.0;
        if (SpectrumScale.ScaleY != 1.0) SpectrumScale.ScaleY = 1.0;
    }

    // 单独识别曲目与间奏边界，不让展开、暂停、拖动或重新布局触发二次抽取。
    private void ObserveRoseCue(Contracts.IslandActivity? activity)
    {
        if (!_roseSelection.Observe(activity)) return;
        _roseClockCue = null;
        InterludeRose.Select(_roseSelection.Selected);
    }

    private void ApplyRose(double width, double compact)
    {
        if (_roseExitActive)
        {
            var f = RoseExitPrismView.EvaluateFrame(_roseExitAge);
            if (RoseExitPrism.Visibility != Visibility.Visible)
                RoseExitPrism.Visibility = Visibility.Visible;
            SetOpacityIfChanged(RoseExitPrism, compact);
            RoseExitPrism.UpdateState(_roseExitAge, width, _lightSurface.Current);

            // 1. 彩窗顺旋凝光并柔和散焦消隐（0.00–0.23s）
            SetOpacityIfChanged(InterludeRose, f.RoseOpacity);
            RoseScale.ScaleX = RoseScale.ScaleY = f.RoseScale;
            RoseRotate.Angle = f.RoseRotationDeg;
            InterludeRose.SetExitSparkBoost(f.RoseSparkBoost);
            if (!Skip("blur") && f.RoseOpacity > 0.004 && f.RoseBlurRadius > 0.05)
            {
                _roseExitBlur.Radius = f.RoseBlurRadius;
                if (!ReferenceEquals(InterludeRose.Effect, _roseExitBlur))
                    InterludeRose.Effect = _roseExitBlur;
            }
            else if (InterludeRose.Effect is not null)
            {
                InterludeRose.Effect = null;
            }

            // 2. 双翼星光柔和内收淡隐（0.00–0.20s）
            var splitHide = 1 - Math.Clamp(_split.Current * 4, 0, 1);
            SetOpacityIfChanged(RoseWings, compact * f.WingsOpacity * ContentLayers.Opacity * splitHide);
            RoseWingsScale.ScaleX = f.WingsScaleX;
            RoseWingsScale.ScaleY = 1.0;

            // 3. 封面随光棱抵边点亮并泛起与彩窗同色的余晖
            SetTranslateXIfChanged(CompactArtShift, CompactArtShift.X + f.ArtOffsetX);
            SetOpacityIfChanged(CompactArt, f.ArtOpacity);
            CompactArtScale.ScaleX = CompactArtScale.ScaleY = f.ArtScale;
            if (f.ArtGoldRimOpacity > 0.005)
            {
                CompactArtGoldRim.BorderBrush = RoseExitPrism.RimBrush;
                SetOpacityIfChanged(CompactArtGoldRim, f.ArtGoldRimOpacity * compact);
            }
            else if (_instrumentalMix.Current <= 0.001 && CompactArtGoldRim.Opacity > 0)
            {
                CompactArtGoldRim.Opacity = 0;
            }

            // 4. 文本槽严守零重影接棒，歌词随光棱波前中心向两侧展幕 + 微缩收锐，且严格裁切在封面与频谱安全槽内
            SetOpacityIfChanged(CompactTextSlot, f.SlotOpacity);
            LyricGroupScale.ScaleX = LyricGroupScale.ScaleY = f.LyricScale;
            var (safeLeft, safeRight) = _activity is not null ? CompactSides(_activity) : (0.0, 0.0);
            var innerClearHalf = Math.Max(0.0, (width - safeLeft - safeRight - 4.0) * 0.5);
            if (f.LyricRevealFraction > 0.001 && (f.LyricRevealFraction < 0.995 || innerClearHalf < _compactTextSlotWidth * 0.49))
            {
                var slotW = LyricGroup.ActualWidth > 1.0 ? LyricGroup.ActualWidth : _compactTextSlotWidth;
                var slotH = LyricGroup.ActualHeight > 1.0 ? LyricGroup.ActualHeight : 44.0;
                var targetHalf = Math.Max(22.0, (slotW * 0.54) * f.LyricRevealFraction);
                var halfReveal = innerClearHalf > 12.0 ? Math.Min(targetHalf, innerClearHalf) : targetHalf;
                _lyricUnfurlClip.Rect = new Rect((slotW * 0.5) - halfReveal, -6.0, halfReveal * 2.0, slotH + 12.0);
                if (!ReferenceEquals(LyricGroup.Clip, _lyricUnfurlClip))
                    LyricGroup.Clip = _lyricUnfurlClip;
            }
            else if (LyricGroup.Clip is not null)
            {
                LyricGroup.Clip = null;
            }

            if (!Skip("blur") && f.SlotOpacity > 0.004 && f.LyricBlurRadius > 0.05)
            {
                _lyricUnfurlBlur.Radius = f.LyricBlurRadius;
                if (!ReferenceEquals(LyricGroup.Effect, _lyricUnfurlBlur))
                    LyricGroup.Effect = _lyricUnfurlBlur;
            }
            else if (LyricGroup.Effect is not null)
            {
                LyricGroup.Effect = null;
            }

            // 5. 右侧频谱随光棱抵右端同步起跳
            SetOpacityIfChanged(Spectrum, f.SpectrumOpacity);
            SpectrumScale.ScaleX = 1.0;
            SpectrumScale.ScaleY = f.SpectrumScaleY;
            return;
        }

        if (RoseExitPrism.Visibility == Visibility.Visible)
        {
            RoseExitPrism.Opacity = 0;
            RoseExitPrism.Visibility = Visibility.Collapsed;
            RoseExitPrism.Reset();
        }
        ResetRoseExitTransforms();

        var mix = Math.Clamp(_roseMix.Current, 0, 1);
        if (IsArtistIntroActive && mix == 0 && InterludeRose.Opacity == 0 && RoseWings.Opacity == 0) return;
        if (mix == 0 && InterludeRose.Opacity == 0 && RoseWings.Opacity == 0 && CompactTextSlot.Opacity == 1) return;
        static double Ramp(double value, double start, double end) => Math.Clamp((value - start) / (end - start), 0, 1);
        // Peek carries the latest latency-corrected sample even when no visual change
        // warranted a scheduler notification. Smoothly extrapolate between 110 ms provider ticks
        // so the rose dial rotates at native display refresh rate, snapping cleanly on pause/seek.
        var sample = _scheduler?.Peek() ?? _activity;
        InterludeRose.SetSpectrum(compact > .001 && mix > .44 && !MotionPreferences.IsReducedMotion
            && sample?.IsPlaying == true && sample.Cue == _activity?.Cue
            && _audio is { IsAvailable: true, IsActive: true } audio
            ? audio.ReadRoseSpectrum() : default);
        if (sample?.Cue is { End: { } end } cue && cue == _activity?.Cue)
        {
            var nowMs = NowMs();
            var rate = double.IsFinite(sample.PlaybackRate)
                ? Math.Clamp(sample.PlaybackRate, 0.25, 4.0)
                : 1.0;
            if (_roseClockCue != cue || sample.IsPlaying != true)
            {
                // The first timestamp on resume may repeat the last paused position.
                _roseClockCue = sample.IsPlaying ? cue : null;
                _roseClockBasePos = sample.LyricPosition;
                _roseClockLastSamplePos = sample.LyricPosition;
                _roseDisplayedPos = sample.LyricPosition;
                _roseClockBaseMs = nowMs;
            }
            else if (_roseClockLastSamplePos != sample.LyricPosition)
            {
                // 直接对齐 Provider 已滤波的最新位置样本，避免二次阻尼/防倒走锁死手动偏移或回拖
                _roseClockBasePos = sample.LyricPosition;
                _roseDisplayedPos = sample.LyricPosition;
                _roseClockLastSamplePos = sample.LyricPosition;
                _roseClockBaseMs = nowMs;
            }
            var extraMs = sample.IsPlaying ? Math.Clamp(nowMs - _roseClockBaseMs, 0L, 400L) * rate : 0.0;
            var smoothPos = _roseClockBasePos + TimeSpan.FromMilliseconds(extraMs);
            if (smoothPos > end) smoothPos = end;
            if (smoothPos < cue.Start) smoothPos = cue.Start;
            _roseDisplayedPos = smoothPos;

            var span = (end - cue.Start).TotalSeconds;
            var elapsed = (smoothPos - cue.Start).TotalSeconds;
            var progress = span > 1.0 ? Ramp(elapsed, .45, span - .55) : Ramp(elapsed, 0, Math.Max(0.001, span));
            InterludeRose.SetProgress(MotionPreferences.IsReducedMotion
                ? (double)new RoseTiming(progress).Completed / RoseTiming.Count : progress);
            var wingBrush = RoseGlass.For(InterludeRose.Variant).WingBrush(_lightSurface.Current > .5);
            if (!ReferenceEquals(RoseWingTrack.Stroke, wingBrush))
            {
                RoseWingTrack.Stroke = wingBrush;
                RoseWingStars.Fill = wingBrush;
                RoseWingLights.Fill = wingBrush;
            }
            if (RoseWingLights.Data is not GeometryGroup dots)
            {
                dots = new GeometryGroup();
                for (var j = 0; j < 5; j++)
                {
                    dots.Children.Add(new EllipseGeometry(new Point(64 - 11 * j, 10), .65, .65));
                    dots.Children.Add(new EllipseGeometry(new Point(196 + 11 * j, 10), .65, .65));
                }
                RoseWingLights.Data = dots;
            }

            // 复用十个圆，仅在半径变化时更新，避免逐帧重建两翼。
            var timing = new RoseTiming(InterludeRose.Progress);
            for (var j = 0; j < 5; j++)
            {
                var radius = .65 + timing.WingLight(j);
                var left = (EllipseGeometry)dots.Children[2 * j];
                if (left.RadiusX == radius) continue;
                var right = (EllipseGeometry)dots.Children[2 * j + 1];
                left.RadiusX = left.RadiusY = right.RadiusX = right.RadiusY = radius;
            }
        }
        else
        {
            _roseClockCue = null;
        }

        // 玫瑰窗盖过文本槽后立即清掉间奏前残留的旧歌词，杜绝淡出/展开/收回时闪回上一句
        if (mix >= .42 && _activity?.Cue?.End is not null && (_lyricText.Length > 0 || LyricA.RepeatCount > 1 || LyricB.RepeatCount > 1))
        {
            ClearLyricsBehindRose();
        }

        var aperture = Math.Clamp(_height.Current / RoseWindow.Diameter, .12, 1);
        var art = Ramp(mix, 0, .75);
        SetTranslateXIfChanged(CompactArtShift, CompactArtShift.X * (1 - art));
        SetOpacityIfChanged(CompactArt, 1 - Ramp(mix, .25, .75));
        SetOpacityIfChanged(Spectrum, 1 - Ramp(mix, .10, .55));
        // 严格错峰防重影：文本槽在 mix >= 0.40 时已彻底归零，玫瑰窗在 mix <= 0.44 时已彻底归零，二者永不同帧重叠
        SetOpacityIfChanged(CompactTextSlot, 1 - Ramp(mix, .00, .40));
        SetOpacityIfChanged(InterludeRose, Ramp(mix, .44, .92));
        RoseScale.ScaleX = RoseScale.ScaleY = aperture * (.5 + .5 * mix);
        var wings = Ramp(mix, .84, 1) * (1 - Ramp(width, 104, 126)) * (1 - Math.Clamp(_split.Current * 4, 0, 1));
        SetOpacityIfChanged(RoseWings, compact * wings * ContentLayers.Opacity);
    }

    private void ClearLyricsBehindRose()
    {
        FinishEcho();
        FinishKineticTitleToLyric();
        ResetLyricsForActivityChange(GetPixelsPerDip());
        LyricA.Opacity = 0;
        LyricB.Opacity = 0;
        _lyricSwap.SnapTo(1);
        _lyricDirty = false;
    }

    private void StepInstrumental(double dt)
    {
        var pillAnimating = (_instrumentalMix.Current > 0.001 || _instrumentalMix.Target > 0.001)
            && _activity?.IsPlaying == true
            && !MotionPreferences.IsReducedMotion
            && IsCompactLyricViewActive;
        if (pillAnimating || IsExpandedInstrumentalSheenAnimating)
        {
            _instrumentalAge += dt;
        }
    }

    private void ApplyInstrumental(double width, double compact)
    {
        var mix = Math.Clamp(_instrumentalMix.Current, 0.0, 1.0);
        if (mix <= 0.001)
        {
            if (InstrumentalPrism.Opacity > 0)
            {
                InstrumentalPrism.Opacity = 0;
                InstrumentalPrism.UpdateState(0, 0, _compactTextSlotWidth, _lightSurface.Current, Loc.Current == UiLanguage.Zh, _activity?.AccentColor, MotionPreferences.IsReducedMotion, GetPixelsPerDip());
            }
            if (!_roseExitActive && CompactArtGoldRim.Opacity > 0)
                CompactArtGoldRim.Opacity = 0;
            // 从纯音乐退回标题或歌词态时，还原 TitleGroup 与 LyricGroup 不透明度（V7-A 磁吸重组进行中时由其接管）
            if (!_kineticActive)
            {
                var hold = Math.Clamp(_titleHold.Current, 0.0, 1.0);
                SetOpacityIfChanged(TitleGroup, 1.0 - hold);
                SetOpacityIfChanged(LyricGroup, hold);
            }
            return;
        }

        static double Ramp(double value, double start, double end) => Math.Clamp((value - start) / (end - start), 0.0, 1.0);
        static double Smooth(double t) => t * t * (3.0 - (2.0 * t));

        // 标题在过渡前 36% 柔和淡出，为鎏金光轴与铭文腾出干净舞台；退出纯音乐进入歌词时同步柔和显露
        var titleOut = 1.0 - Ramp(mix, 0.0, 0.36);
        var holdNormal = Math.Clamp(_titleHold.Current, 0.0, 1.0);
        if (!_kineticActive)
        {
            SetOpacityIfChanged(TitleGroup, (1.0 - holdNormal) * titleOut);
            SetOpacityIfChanged(LyricGroup, holdNormal * titleOut);
        }

        // 封面边缘同步泛起温润教堂金晕（随深浅主题自适应）
        var beamIn = Smooth(Ramp(mix, 0.16, 0.72));
        var lightAmt = Math.Clamp(_lightSurface.Current, 0.0, 1.0);
        var gold = InstrumentalPrism.ResolveGoldForTheme(lightAmt);
        var rimBrush = GetInstrumentalBrush(ref _compactGoldRimBrush, Color.FromArgb(0xB8, gold.R, gold.G, gold.B));
        if (!ReferenceEquals(CompactArtGoldRim.BorderBrush, rimBrush))
            CompactArtGoldRim.BorderBrush = rimBrush;
        SetOpacityIfChanged(CompactArtGoldRim, 0.72 * beamIn * compact);

        var availSpan = _compactTextSlotWidth;
        if (_activity is not null)
        {
            var (left, right) = CompactSides(_activity);
            availSpan = Math.Clamp(width - left - right, 80.0, _compactTextSlotWidth);
        }

        SetOpacityIfChanged(InstrumentalPrism, 1.0);
        var seed = Rendering.InstrumentalPrism.ComputeTrackSheenSeed(_activity?.Title, _activity?.Subtitle);
        InstrumentalPrism.UpdateState(
            mix,
            _instrumentalAge,
            availSpan,
            lightAmt,
            Loc.Current == UiLanguage.Zh,
            _activity?.AccentColor,
            MotionPreferences.IsReducedMotion,
            GetPixelsPerDip(),
            seed);
    }
}
