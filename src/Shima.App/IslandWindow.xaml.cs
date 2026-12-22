using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Shima.Rendering;

namespace Shima;

public enum IslandVisualState
{
    /// <summary>灵动点：一条细横条，不干扰使用。</summary>
    Dot,

    /// <summary>收起胶囊：图标 + 一行摘要。</summary>
    Pill,

    /// <summary>展开卡片：完整信息 + 可交互控件。</summary>
    Expanded,
}

public partial class IslandWindow : Window
{
    // ===== 岛体几何（逻辑像素）=====
    private const double DotWidth = 68, DotHeight = 8, DotRadius = 4;
    private const double PillHeight = 40, PillRadius = 20;

    /// <summary>
    /// 双行歌词（原文 + 译文）时的胶囊尺寸。
    ///
    /// 不硬塞进 40 高里：那样两行各只剩 16px，字号得压到 11 以下才放得下，
    /// 小到不如不显示。加高 14px 换来两行都能读，而窗口画布（140）远够。
    /// 圆角跟着走保持半圆，否则加高后两端会从"胶囊"变成"圆角矩形"。
    /// </summary>
    private const double PillHeightTwoLine = 54, PillRadiusTwoLine = 27;
    private const double ExpandedHeight = 140, MediaExpandedHeight = 176, ExpandedRadius = 26;
    private const double PeekScale = 1.06;      // 悬停时胶囊轻微"呼吸"
    /// <summary>收起态 ↔ 展开态切换时，内容的淡入淡出位移量。</summary>
    private const double ContentShift = 8;

    /// <summary>
    /// 切歌转场时新旧两层的错开距离。
    ///
    /// 比 <see cref="ContentShift"/> 大得多是**必须的**：那两层在交叉期同时可见，
    /// 靠垂直错位才不糊（8px 时两层压在同一位置，是一团重影）。
    /// 14px 约等于一行文字的高度，中点两层相距约 18px，刚好错开。
    /// 展开/收起没有这个问题 —— 那里同一时刻只有一套内容在动。
    /// </summary>
    private const double SwapShift = 14;

    /// <summary>
    /// 形变期的目标帧率，按 vsync 整数倍分频逼近（见 <see cref="OnRendering"/>）。
    ///
    /// 240 在本机意味着除数 1（跟满回调流）。实际到不了 240：WPF 分层窗口的
    /// 呈现路径每帧固定 ~5.1ms（逐项 SHIMA_SKIP 对照过，我们自己的每帧操作
    /// 各只占 0.3–0.5ms，大头在渲染线程→表面拷贝→DWM 这条路上），
    /// 上限约 195fps —— 这已是 WPF 能给的全部，再往上只能换 DirectComposition（M6）。
    /// 要省电可降回 120（除数 2，快段 ~105fps，形变 CPU 从 ~20% 降到 ~17%）。
    /// </summary>
    private const double MorphTargetFps = 240;

    /// <summary>纯律动（频谱条）的目标帧率：配合 SpectrumBars 指数插值锁定 120fps 丝滑律动。</summary>
    internal const double PulseTargetFps = 120;

    /// <summary>AGY 右侧旋转指示器、扫光与跑马灯的目标帧率（锁定 120fps / 60Hz 屏原生满帧）。</summary>
    internal const double AgyGlyphTargetFps = 120;

    /// <summary>
    /// 岛体画布的恒定尺寸。所有元素尺寸固定、形变只走几何与 RenderTransform，
    /// 这样每帧都不触发布局 —— 布局是 WPF 里最贵的一项，形变期尤其明显。
    /// 宽度须 ≥ <see cref="ExpandedMaxWidth"/>。
    ///
    /// 与 XAML 里窗口尺寸（880×168）的耦合：分层窗口每帧要把整个表面推给 DWM，
    /// 面积直接就是钱，所以窗口按"居中 560 画布 + 左右各 160px 透明溢出区"计算：
    /// 既覆盖 Dot→Expanded 首摆过冲（宽 ≈624、高 ≈152），也容纳收起胶囊右侧弹出完整模型名横幅（最高 250px）
    /// 而不挤压主胶囊宽度或硬切右边缘。若把入场阻尼再调低（更弹），先重算这笔账，
    /// 否则过冲的形状会探出窗口边被硬切。
    /// </summary>
    private const double BodyCanvasWidth = 560, BodyCanvasHeight = 140;
    private const double BaseWindowWidth = 880.0;
    private const double BaseWindowHeightIdle = 168.0;
    private static readonly TimeSpan FollowCursorPollInterval = TimeSpan.FromMilliseconds(300);

    /// <summary>画布高度。平时 140；中转列表打开时临时长高，收起后再还原。</summary>
    private double _canvasHeight = BodyCanvasHeight;

    /// <summary>感应区的基准边长，实际尺寸靠 ScaleTransform 撑开。</summary>
    private const double HitBase = 100;

    // 两态宽度都随内容自适应（流体云的重要特征：宽度跟着信息量走）
    private const double PillMinWidth = 190, PillMaxWidth = 480;
    private const double ExpandedMinWidth = 380, ExpandedMaxWidth = 560;
    private const double CompactArtSize = 28;
    private const double CompactPadLeft = 6, CompactPadRight = 14, CompactGap = 10, CompactSubGap = 10;

    /// <summary>频谱条与文字之间的间距。</summary>
    private const double SpectrumGap = 12;

    // ===== 歌词逐句切换 =====
    //
    // 参数对齐 WinIsland（Rust + Skia）的做法：
    // 旧句向上飘 10px、越飘越糊、线性淡出；新句从下方 10px 上来、由糊转清、线性淡入。
    // 两条透明度曲线**严格互补**，不做错峰 —— 这一点与切歌转场刻意相反：
    // 那里两层内容完全不同、必须靠错开区分；而这里两层是同一位置的连续歌词，
    // 靠"一个在糊掉、一个在变清"就足以区分，再错峰反而显得拖沓。
    //
    // 关键是模糊**只在水平方向**（见 Rendering/LyricLayer.cs）。
    // 各向同性模糊看着像没对上焦，方向性模糊才有横向抹开的速度感。

    /// <summary>进出场的位移（DIP）。对称：旧句上飘多少，新句就从下方多少上来。</summary>
    private const double LyricShift = 10;

    /// <summary>
    /// 水平模糊的峰值 sigma（DIP）。旧句飘到头 / 新句刚起步时的强度。
    ///
    /// WinIsland 用的是 12（对它 12px 的歌词字号，比例 1.0），但**不能照抄**：
    /// 它走 Skia 的真高斯，而这里是多份偏移叠加（见 <see cref="LyricLayer"/>）。
    /// 两者对文字这种"细笔画 + 大量空隙"的形状差别很大 ——
    /// 真高斯让空隙得到低强度的能量，而多份叠加走的是 source-over
    /// （1−(1−a₁)(1−a₂)…），空隙会被相邻份**完整填满**，很快糊成一团。
    /// 实测 12 时中间帧完全看不出是文字，6 才对得上 WinIsland 那种"抹开但还认得出"。
    /// </summary>
    private const double LyricBlurSigma = 6;

    /// <summary>
    /// 旧句淡到看不见的行程点，也就是**槽宽可以收窄的时刻**。
    ///
    /// 透明度是线性互补的（旧句 = 1 − t），所以 0.88 对应残余 0.12 —— 已经看不出来了。
    /// 不等 t=1 是因为弹簧还要走完过冲回弹，实测多等约 200ms，
    /// 看到的是"新句早就位了、岛体过一会儿才想起来收窄"的两段式。
    /// </summary>
    private const double LyricOutFaded = 0.88;

    /// <summary>歌词字号。比艺人名（12）大 —— 它接管的是主体位置，不再是附注。</summary>
    private const double LyricFontSize = 14;

    /// <summary>歌词单句的最大宽度，与 XAML 里 LyricA/B 的 MaxWidth 一致。</summary>
    private const double LyricMaxWidth = 340;

    /// <summary>译文相对原文的字号比例。小一号，让原文仍是主角。</summary>
    private const double LyricSubScale = 0.82;

    // ===== Split 态：常驻活动 + 右侧瞬时事件圆 =====

    /// <summary>瞬时事件圆的直径。</summary>
    private const double SplitDotSize = 32;

    /// <summary>
    /// 主体与事件圆之间的间距。
    ///
    /// 这里**刻意不连流体桥**。桥做出来了（<see cref="Rendering.FluidBridge"/>，
    /// 几何正确、有验证台），但实际挂在岛体上是个哑铃形，笨重、不像灵动岛 ——
    /// 真机的 Split 就是两个分离的形状。桥留给 M4 的 Merged 聚合态。
    ///
    /// 10px 是"明确分开"与"仍是一组"的平衡：再窄会看着像没分开，再宽就散了。
    /// </summary>
    private const double SplitGap = 10;
    private const double ExpandedArtSize = 88;
    private const double ExpandedPad = 20, ExpandedGap = 16;

    // ===== 形变弹簧 =====
    private readonly SpringValue _width = new(DotWidth, 220, 26);
    private readonly SpringValue _height = new(DotHeight, 220, 26);
    private readonly SpringValue _radius = new(DotRadius, 220, 26);
    private readonly SpringValue _compactOpacity = new(0, 320, 30);   // 快出
    private readonly SpringValue _expandedOpacity = new(0, 200, 28);  // 慢入，形成错峰

    /// <summary>
    /// 切歌转场进度：0 = 完全是旧内容快照，1 = 完全是新内容。
    /// 刚度取得比形变更高 —— 内容转场拖沓会让空档期变长，看着像卡了一下。
    /// ζ≈0.82 不过冲：透明度过冲会被 clamp 成"到了又退回来"，是明显的抖。
    /// </summary>
    private readonly SpringValue _contentSwap = new(1, 480, 36);

    /// <summary>
    /// 歌词换句进度：0 = 旧句原位、新句还在下方，1 = 新句就位。
    ///
    /// ζ≈0.59（约 10% 过冲），是这里唯一**刻意过冲**的内容动画。
    /// 过冲落在**位移**上而不是缩放上：行程 7px × 10% ≈ 0.7px 肉眼刚好能感到"顶一下"，
    /// 而缩放行程只有 0.10，同样的过冲率折算到 14px 字上是 0.02px —— 等于没有。
    /// 透明度则一律 clamp，冲过 1 再退回来是肉眼可见的闪。
    /// </summary>
    private readonly SpringValue _lyricSwap = new(1, 680, 31);

    /// <summary>
    /// 歌名组 ↔ 歌词组的让位进度：0 = 显示「歌名 + 艺人」，1 = 显示歌词。
    /// 不过冲（ζ≈0.95）：这是一次纯交叉淡化，过冲只会让两组一起忽明忽暗。
    /// </summary>
    private readonly SpringValue _titleHold = new(0, 400, 38);

    /// <summary>
    /// 晚到封面 / 热替换封面的独立淡入弹簧（~160ms 临界阻尼，不触发整卡 _contentSwap，文字绝不二次闪烁）。
    /// </summary>
    private readonly SpringValue _artworkFade = new(1, 620, 49.8);
    private ImageSource? _renderedArtwork;
    private bool _artworkFadeActive;

    private const double ProgressDefaultStiffness = 320;
    private const double ProgressDefaultDamping = 35.8;
    internal const double ProgressClickStiffness = 260;
    internal const double ProgressClickDamping = 24;
    internal const double ProgressDragStiffness = 950;
    internal const double ProgressDragDamping = 58;
    private const double ProgressDragThreshold = 0.008;
    private const double MediaNormalTickSnapThreshold = 0.02;
    private const double MediaExpandedMinWidth = 420;
    private const double MediaExpandedMaxWidth = 480;
    private const double ProgressThumbPressedScale = 1.18;
    private const double ProgressTrackHoverGain = 0.75;
    private const double ProgressStretchFactor = 0.28;
    private const double ProgressStretchMax = 0.30;

    /// <summary>
    /// 底部进度条 / 电量条归一化进度弹簧（0..1，RestScale=0.05 对应 ~0.2px 静止精度）。
    /// </summary>
    private readonly SpringValue _progressSpring = new(0, ProgressDefaultStiffness, ProgressDefaultDamping) { RestScale = 0.05 };
    private readonly SpringValue _progressHoverSpring = new(0, 320, 26);
    private readonly SpringValue _progressThumbSpring = new(0, 460, 26) { RestScale = 0.5 };
    private readonly SpringValue _progressStretchSpring = new(0, 400, 24) { RestScale = 0.5 };
    private double _progressHoverFraction;
    private double _lastGhostWidth = -1;
    private bool _lastMediaTimelineVisible;
    private string? _lastElapsedText;
    private string? _lastRemainingText;
    private string? _lastTipText;
    private bool ProgressVisualAnimating => !_progressSpring.IsAtRest || !_progressHoverSpring.IsAtRest
        || !_progressThumbSpring.IsAtRest || !_progressStretchSpring.IsAtRest;
    // Keep detection fast. Only the surface color uses the gentler, critically damped curve.
    private readonly SpringValue _lightSurface = new(0, 260, 32.25);
    private readonly SpringValue _milestoneBannerOpacity = new(0, 320, 35.8);
    private readonly SpringValue _milestoneBannerSwap = new(1, 680, 52.2);
    private readonly record struct ProgressActivityIdentity(string ProviderId, string ActivityId, string Title, string Subtitle);
    private ProgressActivityIdentity? _progressActivityIdentity;
    private bool _hasProgressValue;
    private bool _progressDirty;
    private double _lastAppliedProgressWidth = -1;
    private bool _progressHovering;
    private bool _isMusicSeeking;
    private readonly record struct MusicSeekTarget(long Binding, long Generation, string ProviderId, string ActivityId, string Title, string Subtitle);
    private MusicSeekTarget _musicSeekTarget;
    private double _musicSeekPreviewFraction;
    private double _musicSeekStartFraction;
    private bool _musicSeekDragged;
    private bool _musicSeekAnimating;
    private bool? _lastProgressGlowLight;
    private Func<Providers.MediaTimelineSnapshot>? _timelineSnapshotOverrideForTest;
    private Func<TimeSpan, Task<bool>>? _seekOverrideForTest;

    private static readonly Brush DarkProgressGlowBrush = CreateFrozenVerticalGlowBrush(
        Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF),
        Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF),
        Color.FromArgb(0x56, 0xFF, 0xFF, 0xFF));

    private static readonly Brush LightProgressGlowBrush = CreateFrozenVerticalGlowBrush(
        Color.FromArgb(0x00, 0x1D, 0x1D, 0x1F),
        Color.FromArgb(0x14, 0x1D, 0x1D, 0x1F),
        Color.FromArgb(0x32, 0x1D, 0x1D, 0x1F));

    private static readonly Brush DarkProgressHeadGlowBrush = CreateFrozenHeadGlowBrush(
        Color.FromArgb(0x54, 0xFF, 0xFF, 0xFF),
        Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF),
        Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF));

    private static readonly Brush LightProgressHeadGlowBrush = CreateFrozenHeadGlowBrush(
        Color.FromArgb(0x36, 0x1D, 0x1D, 0x1F),
        Color.FromArgb(0x14, 0x1D, 0x1D, 0x1F),
        Color.FromArgb(0x00, 0x1D, 0x1D, 0x1F));

    // ===== 自适应亮面（深色桌面背景自动平滑切换为 #F5F5F7 白岛，支持 Auto / Dark / Light 三态）=====
    internal static readonly TimeSpan BackdropSteadyInterval = TimeSpan.FromMilliseconds(220);
    internal static readonly TimeSpan BackdropMidInterval = TimeSpan.FromMilliseconds(750);
    internal static readonly TimeSpan BackdropIdleInterval = TimeSpan.FromMilliseconds(2500);
    internal static readonly TimeSpan BackdropFastConfirmInterval = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan BackdropForegroundDelay = TimeSpan.FromMilliseconds(65);
    private const double BackdropStableLuminanceDelta = 0.03;
    private readonly BackdropContrastSampler _backdropSampler = new();
    private readonly DispatcherTimer _backdropSampleTimer;
    private SurfaceThemeMode _surfaceThemeMode = SurfaceThemeMode.Auto;
    private bool _adaptiveLightSurfaceEnabled = true;
    private bool _lightSurfaceTestOverride;
    private double _lastAppliedLightSurface = -1.0;
    private bool _lastAppliedIsLight;
    private double _lastBackdropLuminance = double.NaN;
    private int _backdropStableTicks;
    private int _backdropFailureStreak;
    private int _backdropGeneration;
    private IntPtr _lastBackdropForegroundHwnd;

    private static readonly Color DarkShellFillColor = Color.FromArgb(0xFA, 0x00, 0x00, 0x00);
    private static readonly Color LightShellFillColor = Color.FromArgb(0xF7, 0xF5, 0xF5, 0xF7);
    private static readonly Color DarkShellStrokeColor = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);
    private static readonly Color LightShellStrokeColor = Color.FromArgb(0x24, 0x00, 0x00, 0x00);
    private static readonly Color DarkToolbarStrokeColor = Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF);
    private static readonly Color LightToolbarStrokeColor = Color.FromArgb(0x24, 0x00, 0x00, 0x00);
    private static readonly Color DarkToolbarShadowColor = Color.FromArgb(0x28, 0x00, 0x00, 0x00);
    private static readonly Color LightToolbarShadowColor = Color.FromArgb(0x1E, 0x00, 0x00, 0x00);

    private static readonly Brush ThemeSemanticGreenDark = CreateFrozenBrush(0xFF, 0x34, 0xC7, 0x59);
    private static readonly Brush ThemeSemanticGreenLight = CreateFrozenBrush(0xFF, 0x24, 0x8A, 0x3D);
    private static readonly Brush ThemeSemanticAmberLight = CreateFrozenBrush(0xFF, 0xB2, 0x50, 0x00);
    private static readonly Brush ThemeSemanticRedLight = CreateFrozenBrush(0xFF, 0xD7, 0x00, 0x15);
    private static readonly Brush ThemeSemanticBlueDark = CreateFrozenBrush(0xFF, 0x60, 0xA5, 0xFA);
    private static readonly Brush ThemeSemanticBlueLight = CreateFrozenBrush(0xFF, 0x00, 0x66, 0xCC);
    private static readonly Brush ThemeSemanticAmberDark = CreateFrozenBrush(0xFF, 0xFF, 0xD6, 0x0A);
    private static readonly Brush ThemeSemanticRedDark = CreateFrozenBrush(0xFF, 0xFF, 0x45, 0x3A);

    private Brush ThemeShellFillBrush { get; set; } = CreateFrozenBrush(0xFA, 0x00, 0x00, 0x00);
    private Brush ThemeCompactPrimaryBrush { get; set; } = CreateFrozenBrush(0xF7, 0xFF, 0xFF, 0xFF);
    private Brush ThemeExpandedPrimaryBrush { get; set; } = CreateFrozenBrush(0xFA, 0xFF, 0xFF, 0xFF);
    private Brush ThemeSecondaryBrush { get; set; } = CreateFrozenBrush(0x99, 0xFF, 0xFF, 0xFF);
    private Brush ThemeMutedBrush { get; set; } = CreateFrozenBrush(0x80, 0xFF, 0xFF, 0xFF);
    private Brush ThemeTileSurfaceBrush { get; set; } = CreateFrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private Brush ThemeTrackBrush { get; set; } = CreateFrozenBrush(0x4D, 0xFF, 0xFF, 0xFF);

    private bool _weatherSettingsHovering;
    private bool _weatherSettingsPressed;
    private const long WeatherLoadingRefreshIntervalMs = 2_000L;
    private long _weatherLoadingNextRefreshMs;

    // ===== 覆盖层严格互斥枚举 =====
    private enum OverlayTarget
    {
        StandardActivity,
        PluginCard,
        Shelf,
        AirPods,
        RecentMedia,
        AgyQuotaDemo,
    }

    // ===== 统一右侧里程碑 / 快捷状态轻提示横幅（整点 / 电量 / AGY / 大写 / 麦克风静音 / 亮度 / 下载完成 / 省电与勿扰）=====
    private enum SideBannerKind
    {
        PluginNotice,
        ClockTopOfHour,
        BatteryDrop,
        BatteryCharged,
        AgyQuotaDrop,
        AgyAltReady,
        AgyContextWarning,
        AgyContextCritical,
        AgyContextOverflow,
        AgyContextCompacted,
        CapsLock,
        MicMute,
        Brightness,
        DownloadComplete,
        PowerSaverToggle,
        AudioSwitchFailed,
        ClipboardPasteCancelled,
    }

    private sealed record SideBannerItem(
        SideBannerKind Kind,
        string OwnerProviderId,
        string Text,
        string? Glyph,
        bool UseDot,
        Color DarkAccent,
        Color LightAccent,
        int DwellMs = MilestoneBannerDurationMs,
        bool ReplaceActiveSameKind = false,
        Action? OnClick = null,
        long EnqueuedAtMs = 0);

    private Providers.SideAlertsProvider? _sideAlerts;
    private Action<bool>? _sideCapsHandler;
    private Action<bool>? _sideMicMuteHandler;
    private Action<int>? _sideBrightnessHandler;
    private Action<Providers.DownloadCompletedEvent>? _sideDownloadHandler;
    private Action<bool>? _sidePowerSaverHandler;

    private const int MilestoneBannerDurationMs = 3000;
    private const long MaxMilestoneDeferMs = 45_000L;
    private const int MilestoneBannerMaxQueue = 4;
    private const double MilestoneBannerFontSize = 11.5;
    private const double MilestoneBannerMaxTextWidth = 216;
    private const double MilestoneBannerMinWidth = 68;
    private const double MilestoneBannerMaxWidth = 250;
    private const double MilestoneBannerSwapShiftPx = 3.5;

    private readonly Queue<SideBannerItem> _milestoneBannerQueue = new();
    private DispatcherTimer? _milestoneBannerTimer;
    private SideBannerItem? _activeMilestoneBanner;
    private bool _milestoneBannerActive;
    private bool _milestoneBannerDisplayed;
    private bool _milestoneBannerTimerArmedForCurrent;
    private long _activeMilestoneEnqueuedAtMs;
    internal long? MilestoneClockMsOverrideForTest;
    private bool _milestoneBannerSwapActive;
    private double _milestoneBannerSwapHostWidth;
    private double _milestoneBannerBubbleWidth = SplitDotSize;
    private RectangleGeometry? _milestoneBannerClip;
    private double _lastMilestoneBannerClipW = -1;
    private double _lastMilestoneBannerClipHostW = -1;

    private readonly SpringValue[] _allSprings;

    // ===== 歌词双层轮换 =====

    /// <summary>当前承担"进场/显示"角色的是不是 LyricB。每换一句翻转一次。</summary>
    private bool _lyricUseB;

    /// <summary>当前显示的歌词，用于识别换句。</summary>
    private string _lyricText = "";

    /// <summary>当前的第二行（译文），null = 单行。</summary>
    private string? _lyricSub;

    /// <summary>
    /// 换句期间文本槽宽度的下限 —— 上一句的宽度。换完清零。
    ///
    /// 没有它的话，槽宽在换句那一瞬就跳到新句的长度，而**旧句还完整地待在退场层里**，
    /// 于是被立刻收窄的槽连同 TextTrimming 一起硬截断：
    /// 长句「把所有没说出口的答案都留给明天早上的风」当场变成「把所有…」，
    /// 而那一帧它还是 100% 不透明 —— 看到的是"文字突然被切短，然后才飘走"。
    /// 顺带还解决了另一半：岛体宽度目标同样按 max 算，动画期间几乎不动、
    /// 旧句飘走后才收窄，中途那段"内容居中、左右大片留白"也就没有了。
    /// </summary>
    private double _lyricSlotFloor;
    private double _lyricOutStartOpacity = 1.0;
    private double _compactTextSlotWidth = TextSlotWidth;
    private bool _islandBodyPressed;
    private bool _inApplyState;
    private Border? _pressedTransportButton;

    /// <summary>
    /// 歌词动画还有没有未落地的一帧。
    ///
    /// 两个歌词弹簧静止时就不必每帧重刷了 —— 律动期的渲染是持续跑着的，
    /// 而歌词几秒才换一句，白刷十几个属性会变成常驻开销。
    /// 但**弹簧刚静止那一帧的终值必须写下去**，否则动画会停在最后一个中间态上
    /// （差个零点几像素的位移、半点模糊），所以用这个标记补上收尾的那次。
    /// </summary>
    private bool _lyricDirty;

    /// <summary>歌词文字色。比艺人名亮得多 —— 它接管的是主体位置，不再是附注。</summary>
    private static readonly Brush LyricBrush = CreateFrozenBrush(0xED, 0xFF, 0xFF, 0xFF);

    /// <summary>译文比原文暗一档，视觉上分出主次。</summary>
    private static readonly Brush LyricSubBrush = CreateFrozenBrush(0x9E, 0xFF, 0xFF, 0xFF);

    /// <summary>收起态字形图标默认颜色。</summary>
    private static readonly Brush DefaultCompactGlyphBrush = CreateFrozenBrush(0xD9, 0xFF, 0xFF, 0xFF);

    /// <summary>收起态 AGY 额度字形强调色缓存，避免重复创建画刷。</summary>
    private Color _compactGlyphAccentColor;
    private Brush? _compactGlyphAccentBrush;

    /// <summary>右侧 Split 气泡当前是否正在显示 AGY 运行态白色旋转小球。</summary>
    private bool _agySpinnerDisplayed;

    /// <summary>单元测试可选覆写的 AGY 运行态（产品路径为 null，直接读 _agyQuota.IsRunning）。</summary>
    private bool? _agyRunningOverride;

    /// <summary>单元测试可选覆写的 AGY 并发运行会话数（产品路径为 null，直接读当前快照的 Running.Count）。</summary>
    private int? _agyRunningCountOverride;

    private static Brush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateFrozenVerticalGlowBrush(Color edge, Color shoulder, Color center)
    {
        var brush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(edge, 0.0),
                new(shoulder, 0.28),
                new(center, 0.5),
                new(shoulder, 0.72),
                new(edge, 1.0),
            },
            new Point(0.5, 0.0),
            new Point(0.5, 1.0));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateFrozenHeadGlowBrush(Color core, Color halo, Color edge)
    {
        var brush = new RadialGradientBrush(
            new GradientStopCollection
            {
                new(core, 0.0),
                new(halo, 0.45),
                new(edge, 1.0),
            });
        brush.Freeze();
        return brush;
    }

    private readonly Stopwatch _frameClock = new();
    private double _cachedPixelsPerDip;

    /// <summary>收起态的自适应目标宽度，由标题/副标题实测文本宽度算出。</summary>
    private double _pillWidth = 300;

    /// <summary>展开态的自适应目标宽度，避免长标题被固定宽度截断。</summary>
    private double _expandedWidth = 420;

    /// <summary>指针离开展开卡片后的自动收起宽限期。</summary>
    internal static readonly TimeSpan LeaveCollapseDelay = TimeSpan.FromMilliseconds(2500);

    /// <summary>
    /// 从托盘图标、托盘右键菜单或全局热键等外部入口展开（指针不在岛体上）时的空闲自动收起延时。
    /// 略长于离场宽限（2.5s），方便用户从任务栏移目或移鼠至顶部交互；
    /// 一旦鼠标进入岛体即暂停，离开后切回 2.5s 正常离场宽限。
    /// </summary>
    internal static readonly TimeSpan RemoteExpandAutoCollapseDelay = TimeSpan.FromMilliseconds(4000);

    /// <summary>
    /// 开启「悬停自动展开」时，若离场瞬间光标仍停在 6px 缓冲边或内部子元素切换间隙，
    /// 用 40ms 极短复核代替 2.5s 宽限，做到离场立刻回弹且不因跨子元素误闪。
    /// </summary>
    internal static readonly TimeSpan HoverLeaveRecheckDelay = TimeSpan.FromMilliseconds(40);

    private readonly DispatcherTimer _collapseTimer;
    private readonly DispatcherTimer _dotLeaveTimer;
    private readonly DispatcherTimer _progressTimer;
    private static readonly TimeSpan GuardNormalInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GuardHiddenRecoveryInterval = TimeSpan.FromMilliseconds(200);
    private readonly DispatcherTimer _guardTimer;
    private NativeMethods.WinEventDelegate? _foregroundWinEventProc;
    private IntPtr _foregroundWinEventHook;

    private ActivityScheduler? _scheduler;
    private IslandActivity? _activity;
    private AudioPulse? _audio;

    /// <summary>
    /// 正在画的瞬时事件。**退场动画期间仍然保留** —— 圆要缩回去才算走完，
    /// 一撤下就置 null 的话渲染分支立刻停画，split 弹簧白跑一趟，
    /// 看到的是圆凭空消失。等 split 归零静止后才真正清掉。
    /// </summary>
    private IslandActivity? _transient;

    /// <summary>逻辑上此刻有没有瞬时事件。决定 split 的目标值，与"还画不画"分开。</summary>
    private bool _hasTransient;

    /// <summary>SplitGlyph 此刻画的是非胶囊态的静音轻提示字形（而非 _transient 的字形）。退场动画期间仍保留。</summary>
    private bool _hintGlyphDisplayed;

    /// <summary>最近一次 ApplyState 是否要求显示静音轻提示字形小圆。</summary>
    private bool _wantHintGlyph;

    /// <summary>
    /// Split 的展开度：0 = 事件圆缩到看不见，1 = 圆到位。
    /// ζ≈0.58，过冲约 11% —— 圆弹出时先胀一下再收住，比匀速放大有生气。
    /// </summary>
    private readonly SpringValue _split = new(0, 300, 20);

    /// <summary>右侧 Split 气泡宽度弹簧（瞬时事件 / 单项隐私 / AGY 小球 = 32，两项隐私 = 48，三项 = 64，切歌 / AGY 横幅 = 64..250）。</summary>
    private readonly SpringValue _splitWidth = new(SplitDotSize, 320, 32);

    /// <summary>Split 气泡内瞬时图标、隐私图标、后台切歌歌名横幅、AGY 模型名横幅与 AGY 旋转小球的交叉淡化弹簧（ζ≈1.0，无过冲闪烁）。</summary>
    private readonly SpringValue _transientGlyphOpacity = new(0, 460, 43);
    private readonly SpringValue _privacyGlyphOpacity = new(0, 460, 43);
    private readonly SpringValue _mediaBannerOpacity = new(0, 320, 35.8);
    private readonly SpringValue _agyBannerOpacity = new(0, 320, 35.8);
    private readonly SpringValue _agySpinnerOpacity = new(0, 460, 43);
    private readonly SpringValue _mediaPulseOpacity = new(0, 460, 43);

    /// <summary>最近 9 次渲染回调间隔的环形窗口，取中位数当 vsync 周期估计。</summary>
    private readonly double[] _dtWindow = new double[9];
    private int _dtIndex;
    private int _dtFill;

    /// <summary>分频计数器：攒够除数才渲染一帧。</summary>
    private int _skipCounter;

    // 上次重建几何时的形状，用于跳过律动期无谓的轮廓重建
    private double _geoWidth = -1, _geoHeight = -1, _geoRadius = -1, _geoSplit = -1, _geoSplitWidth = -1;
    private bool _geoSplitVisible;

    /// <summary>
    /// 上次重建几何时的画布高度。画布一变，形状在画布里的偏移（offsetY）和 LayoutShift 都得重算 ——
    /// 漏了它，中转卡打开的那一帧整座岛会往下跳一截（画布已经长高、LayoutShift 还是旧值）。
    /// </summary>
    private double _geoCanvas = -1;
    private double _geoHoverW = -1, _geoHoverH = -1;

    private bool _renderHooked;
    private bool _expanded;
    private bool _zoneHover;
    private bool _bodyHover;
    private bool _hovering => _zoneHover || _bodyHover;
    private bool _dotMode;
    private bool _hoverAutoExpand;

    /// <summary>
    /// 用户在鼠标仍停留于岛体上时手动点击收起卡片后置 true，
    /// 直到光标真正离开岛体再清零，避免刚手动收起又在同一次悬停中重新弹出。
    /// </summary>
    private bool _hoverAutoExpandSuppressedUntilLeave;

    // ===== 多屏目标 / 缩放倍率 / 全屏避让 / 后台听歌律动小球开关 =====
    private MonitorTargetMode _monitorTargetMode = MonitorTargetMode.Primary;
    private string? _targetMonitorDeviceName;
    private DispatcherTimer? _followCursorTimer;

    private IslandScalePreset _islandScalePreset = IslandScalePreset.Standard;
    private double _islandScale = AppConfig.StandardScaleFactor;

    private FullscreenBehavior _fullscreenBehavior = FullscreenBehavior.AutoHide;
    private bool _backgroundMusicOrbEnabled = true;

    internal double CurrentIslandScaleForTest => _islandScale;
    internal IslandScalePreset CurrentIslandScalePresetForTest => _islandScalePreset;
    internal FullscreenBehavior CurrentFullscreenBehaviorForTest => _fullscreenBehavior;
    internal bool IsBackgroundMusicOrbEnabledForTest => _backgroundMusicOrbEnabled;
    internal MonitorTargetMode CurrentMonitorTargetModeForTest => _monitorTargetMode;
    internal string? CurrentTargetMonitorDeviceNameForTest => _targetMonitorDeviceName;
    internal bool IsFollowCursorTimerRunningForTest => _followCursorTimer?.IsEnabled == true;

    /// <summary>灵动点模式下是否处于悬停展开态（含离场宽限期内保持展开，杜绝跨元素/边缘微抖振荡）。</summary>
    private bool _dotHoverEngaged;

    /// <summary>主动开始从胶囊收回至灵动点的时间戳（ms）；冷却期内屏蔽收缩边缘扫过光标的误重触。</summary>
    private long? _dotCollapseStartedMs;

    /// <summary>单元测试可选注入的窗口 DIP 光标坐标与单调毫秒时钟。</summary>
    private Func<Point?>? _cursorPositionOverrideForTest;
    private Func<long>? _clockMsOverrideForTest;
    private volatile bool _isClosed;
    private IntPtr _hwnd;
    private Action? _audioSignalResumedHandler;
    private Action<ActivitySet>? _winnerChangedHandler;
    private Action<UiLanguage>? _languageChangedHandler;

    /// <summary>限帧用的时间累积器：被跳过的 vsync 的时长留在这里，不丢弃。</summary>
    private double _pendingDt;

    /// <summary>是否正在做切歌交叉淡化（TransitionLayer 持有旧内容快照）。</summary>
    private bool _snapshotActive;

    /// <summary>
    /// 切歌代次：每次内容变化 +1。TransitionLayer 上的快照只属于拍下它的那一代（<see cref="_snapshotGeneration"/>）；
    /// 代次对不上 = 快照是更早那首歌的，绝不能再显示（快速连切时会闪回上一首）。
    /// </summary>
    private int _contentSwapGeneration;
    private int _snapshotGeneration = -1;

    /// <summary>
    /// 性能定位用：跳过每帧某一类操作，测出真正的开销所在。
    /// Release 下是编译期常量 null，分支会被 JIT 消除。
    /// </summary>
#if DEBUG
    private static readonly string? PerfSkipMode = Environment.GetEnvironmentVariable("SHIMA_SKIP");
    private static bool Skip(string what) => PerfSkipMode == what;

    /// <summary>调参用：SHIMA_FPS 覆盖形变帧率上限，0 = 不限（跟随 vsync）。</summary>
    private static readonly double FpsOverride =
        double.TryParse(Environment.GetEnvironmentVariable("SHIMA_FPS"), out var f) && f >= 0 ? f : -1;
#else
    private static bool Skip(string what) => false;
#endif

    /// <summary>媒体控制与天气设置回调，由 App 接线，避免窗口直接依赖具体 Provider 或设置宿主。</summary>
    public Func<Task>? OnPrevious { get; set; }
    public Func<Task>? OnTogglePlay { get; set; }
    public Func<Task>? OnNext { get; set; }
    public Action? OnOpenWeatherSettings { get; set; }

    private readonly SystemPowerStateService _powerState;
    internal bool IsVisualSuspended => _renderingSuspended;
    internal event Action<bool>? VisualSuspensionChanged;
    internal event Action? AudioDemandChanged;
    internal bool NeedsMainSpectrum { get; private set; }
    internal bool NeedsBackgroundSpectrum { get; private set; }
    internal event Action<bool>? DesktopSuspensionChanged;

    public IslandWindow()
    {
        _powerState = new SystemPowerStateService(Dispatcher);
        _powerState.Changed += OnVisualPauseChanged;
        InitializeComponent();
        InitMarqueeDriver();

        _allSprings =
        [
            _width, _height, _radius, _compactOpacity, _expandedOpacity,
            _contentSwap, _split, _splitWidth, _transientGlyphOpacity, _privacyGlyphOpacity, _milestoneBannerOpacity, _mediaBannerOpacity, _agyBannerOpacity, _agySpinnerOpacity, _mediaPulseOpacity,
            _lyricSwap, _titleHold, _roseMix, _instrumentalMix,
            _pluginCardOpacity,
            _shelfOpacity,       // 中转卡的淡入淡出（IslandWindow.Shelf.cs）
            _shelfSwap,          // 中转卡内切页与实时刷新的快照交叉淡化（IslandWindow.Shelf.cs）
            _airpodsOpacity,     // AirPods 卡片的淡入淡出（IslandWindow.AirPods.cs）
            _airpodsLeftMotion.BarWidth, _airpodsLeftMotion.TextOpacity, _airpodsLeftMotion.BoltOpacity, _airpodsLeftMotion.IconOpacity,
            _airpodsRightMotion.BarWidth, _airpodsRightMotion.TextOpacity, _airpodsRightMotion.BoltOpacity, _airpodsRightMotion.IconOpacity,
            _airpodsCaseMotion.BarWidth, _airpodsCaseMotion.TextOpacity, _airpodsCaseMotion.BoltOpacity, _airpodsCaseMotion.IconOpacity,
            _agyQuotaOpacity,    // AGY 额度卡片的淡入淡出（IslandWindow.AgyQuota.cs）
            _agyTasksPopoverProgress, // AGY 运行中任务浮层弹性弹出/收敛（IslandWindow.AgyQuota.cs）
            _agySwitchSwap,      // AGY 卡片内双号视图丝滑交叉淡化（IslandWindow.AgyQuota.cs）
            _agyBannerSwap,      // 右侧 AGY 模型名横幅连续替换交叉淡化（IslandWindow.AgyQuota.cs）
            _mediaBannerSwap,    // 右侧切歌歌名横幅连续切歌交叉淡化（IslandWindow.MediaBanner.cs）
            _mediaBannerArtOpacity, // 右侧切歌横幅晚到封面独立淡入（IslandWindow.MediaBanner.cs）
            _milestoneBannerSwap,// 右侧统一里程碑横幅队列无缝切换交叉淡化
            _privacyCamPresence, _privacyMicPresence, _privacyLocPresence,
            _privacyCamOffsetX, _privacyMicOffsetX, _privacyLocOffsetX,
            _recentMediaOpacity, // 最近播放卡片的淡入淡出（IslandWindow.RecentMedia.cs）
            _artworkFade,        // 主卡晚到封面 / 热替换独立淡入
            _progressSpring,     // 主卡底部进度条 / 电量条平滑滑移
            _progressHoverSpring,// Type 1 轨道增厚与提示淡入
            _progressThumbSpring, _progressStretchSpring,
            _lightSurface,       // 自适应亮面（黑岛 ↔ 白岛）临界阻尼平滑渐变
            _welcomeOpacity,     // 首次启动欢迎胶囊视图透明度（IslandWindow.Welcome.cs）
            _updateBannerOpacity,// 启动发现更新手写胶囊视图透明度（IslandWindow.Update.cs）
            _bootGreetingOpacity,// 开机自启时段轻问候透明度（IslandWindow.Welcome.cs）
        ];

        System.Windows.Documents.Typography.SetNumeralAlignment(AgySplitBannerText, FontNumeralAlignment.Tabular);

        // 右侧 32×32 后台听歌律动小球：6 根紧凑封面主色圆角柱，居中不贴边
        MediaSplitSpectrum.BarWidth = 2.4;
        MediaSplitSpectrum.BarGap = 1.6;
        MediaSplitSpectrum.MinBarHeight = 2.6;
        MediaSplitSpectrum.MaxBarHeight = 13.5;
        MediaSplitSpectrum.Width = Rendering.SpectrumBars.WidthFor(AudioPulse.BandCount, 2.4, 1.6);
        MediaSplitSpectrum.SetValues(IdleMediaSplitSpectrum);
        EnsureMediaSplitPulseHitWired();

        // 尺寸弹簧按像素量级判定静止；透明度与 Split 展开度留在默认的 0–1 量级。
        _width.RestScale = _height.RestScale = _radius.RestScale = 25;
        _splitWidth.RestScale = 10;

        // 岛体画布尺寸恒定，形变只改几何
        IslandBody.Width = BodyCanvasWidth;
        IslandBody.Height = BodyCanvasHeight;

        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1);
        pen.Freeze();
        BodyShape.ShapeFill = new SolidColorBrush(Color.FromArgb(0xFA, 0, 0, 0));
        BodyShape.ShapeFill.Freeze();
        BodyShape.ShapePen = pen;

        // 歌词两层是自绘元素，画刷/字体/截断上限由代码给（XAML 里没有这些属性）
        var uiFont = ResolveUiFont();
        foreach (var layer in new[] { LyricA, LyricB, LyricEcho })
        {
            layer.Foreground = LyricBrush;
            layer.SubForeground = LyricSubBrush;
            layer.SubScale = LyricSubScale;
            layer.FontFamily = uiFont;
            layer.MaxTextWidth = LyricMaxWidth;
        }

        // 柱状图同样是自绘的。两档亮度：有值的柱子亮，空时段只留一条暗底座 ——
        // 底座让横轴连得起来，否则"没有降水"的时段整段消失，读不出雨从哪一格开始
        Chart.BarBrush = CreateFrozenBrush(0xF2, 0xFF, 0xFF, 0xFF);
        Chart.FloorBrush = CreateFrozenBrush(0x33, 0xFF, 0xFF, 0xFF);

        // 封面缩略图尺寸固定，G3 圆角只需生成一次
        CompactArt.Clip = Squircle.Build(new Rect(0, 0, CompactArtSize, CompactArtSize), 9);
        ExpandedArt.Clip = Squircle.Build(new Rect(0, 0, ExpandedArtSize, ExpandedArtSize), 22);
        ExpandedArtGoldRim.Data = Squircle.Build(new Rect(0.9, 0.9, ExpandedArtSize - 1.8, ExpandedArtSize - 1.8), 21.1);
        ProgressTrack.SizeChanged += (_, _) =>
        {
            UpdateProgressTrackClip();
            ApplyProgressVisual();
        };
        ProgressTip.SizeChanged += (_, _) => UpdateProgressTipPosition();

        _collapseTimer = new DispatcherTimer { Interval = LeaveCollapseDelay };
        _collapseTimer.Tick += (_, _) => OnCollapseTimerTick();

        _dotLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DotHoverPolicy.LeaveGraceMs) };
        _dotLeaveTimer.Tick += (_, _) => OnDotLeaveGraceTick();

        _backdropSampleTimer = new DispatcherTimer { Interval = BackdropSteadyInterval };
        _backdropSampleTimer.Tick += (_, _) => SampleBackdropContrastOnce();

#if DEBUG
        StartLyricBeat();
#endif

        // 进度独立于内容转场刷新，避免每 500ms 重播一次入场动画
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _progressTimer.Tick += (_, _) => OnProgressTimerTick();

        // 置顶权巡检 + 全屏让位（正常可见 3s 零开销；让位隐藏期间自动切至 200ms 快速恢复）
        _guardTimer = new DispatcherTimer { Interval = GuardNormalInterval };
        _guardTimer.Tick += (_, _) => RunGuards();

        Loaded += OnLoaded;
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            WindowInterop.MakeOverlay(this);
            RegisterHotKeys();
            if (_hwndSource is not null) _powerState.Attach(_hwnd);
        };
        DpiChanged += (_, e) =>
        {
            var dpi = e.NewDpi.PixelsPerDip;
            _cachedPixelsPerDip = dpi;
            LyricA.SetPixelsPerDip(dpi);
            LyricB.SetPixelsPerDip(dpi);
            LyricEcho.SetPixelsPerDip(dpi);

            var needApply = false;
            if (_mediaBannerActive && !string.IsNullOrEmpty(MediaSplitBannerText.Text))
            {
                _mediaBannerBubbleWidth = MeasureMediaBannerBubbleWidth(MediaSplitBannerText.Text, dpi > 0 ? dpi : 1.0);
                MediaSplitBannerHost.Width = _mediaBannerBubbleWidth;
                needApply = true;
            }
            if (_agyBannerActive && !string.IsNullOrEmpty(AgySplitBannerText.Text))
            {
                _agyBannerBubbleWidth = MeasureAgyBannerBubbleWidth(AgySplitBannerText.Text, dpi > 0 ? dpi : 1.0);
                AgySplitBannerHost.Width = _agyBannerBubbleWidth;
                needApply = true;
            }
            if (_milestoneBannerActive && _activeMilestoneBanner is { } activeMilestone)
            {
                _milestoneBannerBubbleWidth = MeasureMilestoneBannerBubbleWidth(activeMilestone, dpi > 0 ? dpi : 1.0);
                MilestoneSplitBannerHost.Width = _milestoneBannerBubbleWidth;
                needApply = true;
            }

            if (_activity is { } act)
            {
                UpdateCompactTitleMaxWidth(act, dpi);
                UpdateCompactSubtitleDisplay(act, dpi);

                var line = string.IsNullOrWhiteSpace(act.Lyric) ? null : act.Lyric.Trim();
                var sub = string.IsNullOrWhiteSpace(act.LyricSub) ? null : act.LyricSub.Trim();
#if DEBUG
                if (LyricBeatMs > 0 && line is not null)
                {
                    line = BeatSamples[_beatIndex % BeatSamples.Length];
                    sub = BeatSubs[_beatIndex % BeatSubs.Length];
                }
#endif
                var activeLine = _titleHold.Target > 0.5 && _lyricText.Length > 0 ? _lyricText : line;
                var activeSub = activeLine is null ? null : (_titleHold.Target > 0.5 && _lyricText.Length > 0 ? _lyricSub : sub);
                _pillWidth = MeasurePillWidth(act, activeLine, activeSub, dpi);
                _expandedWidth = MeasureExpandedWidth(act, dpi);
                ExpandedContent.Width = _expandedWidth;
                UpdateExpandedMarqueeBudgets(act);
                ApplyState(animate: true);
                needApply = false;
            }

            if (needApply)
            {
                ApplyState(animate: true);
            }

            ScheduleReposition();
        };

        WireInteractions();
        IsVisibleChanged += (_, _) =>
        {
            SyncExpandedClock();
            if (!IsVisible)
            {
                _islandBodyPressed = false;
                ClearPressedTransportButton();
                CloseAgyTasksPopover();
            }
            _powerState.Set(VisualPauseReason.Hidden, !IsVisible || WindowState == WindowState.Minimized);
            SyncBackdropSamplingTimer();
        };
        StateChanged += (_, _) =>
            _powerState.Set(VisualPauseReason.Hidden, !IsVisible || WindowState == WindowState.Minimized);
        Deactivated += (_, _) =>
        {
            _islandBodyPressed = false;
            ClearPressedTransportButton();
        };
        WelcomeView.Completed += OnWelcomeCompletedMaybePlayQueuedUpdate;

        _languageChangedHandler = OnIslandLanguageChanged;
        Loc.Changed += _languageChangedHandler;
    }

    private void OnIslandLanguageChanged(UiLanguage language)
    {
        if (_isClosed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosed) RefreshLocalization();
            });
            return;
        }

        RefreshLocalization();
    }

    internal void RefreshLocalization()
    {
        if (_isClosed) return;
        SyncExpandedClock();

        if (PluginCardOpen) RenderPluginCard();
        if (_toolbarButtons.Count > 0)
            RefreshToolbarStates();

        if (_peeking is not null && _scheduler is not null)
        {
            for (var i = 0; i < _views.Count; i++)
            {
                var view = _views[i];
                if (!string.Equals(view.ProviderId, _peeking, StringComparison.Ordinal))
                    continue;
                var rebuilt = SafeBuild(view);
                if (rebuilt is not null)
                    _scheduler.Pin(_peeking, rebuilt);
                break;
            }
        }

        UpdatePowerSaverVisuals();
        UpdateWeatherSettingsButtonVisuals();
        UpdateBatteryAirPodsLink(_activity);
        if (_updateBannerActive)
            UpdateView.DisplayLanguage = Loc.Current;

        RenderMusicVolume(_musicVolumeState);
        if (_audioDevice is { } audioDev)
            UpdateAudioOutputVisuals(audioDev.CurrentOutput);

        if (_agyTasksPopoverOpen)
            RebuildAgyTasksPopover();

        if (_airpodsActive && _lastRenderedAirPodsStatus is { } apStatus)
            UpdateAirPodsCardVisuals(apStatus, animatePods: false);

        if (_shelfMode is not null && _shelfStore is not null)
        {
            _shelfHintFlash = null;
            _lastShelfFingerprint = null;
            RebuildShelfInternal(isTabSwitch: false, preCapturedSnapshot: false);
        }

        if (_activity?.IsInstrumental == true)
        {
            var ppd = GetPixelsPerDip();
            _pillWidth = MeasurePillWidth(_activity, null, null, ppd);
            ApplyState(animate: true);
        }

        if (IsRecentMediaCardVisible)
        {
            _recentMediaHintFlash = null;
            RebuildRecentMediaCard();
        }

        if (IsAgyQuotaCardVisible)
        {
            RefreshVisibleAgyQuotaCard(GetDisplayAgyQuotaSnapshot(), animate: false);
        }
    }

    // ================= 全局热键 =================

    private const int HotkeyToggleExpand = 0xA101;
    private const int HotkeyToggleDot = 0xA102;

    /// <summary>
    /// 热键候选，按序尝试。全局热键在不同机器上被占用的情况差别很大
    /// （显卡驱动、输入法、录屏工具都会抢），所以必须有回退，而不是硬编码一组就完事。
    /// </summary>
    private static readonly (uint Mod, uint Vk, string Label)[] ExpandCandidates =
    [
        (NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, 0x49, "Ctrl+Alt+I"),
        (NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT, 0x49, "Ctrl+Shift+I"),
        (NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, 0x59, "Ctrl+Alt+Y"),
    ];

    private static readonly (uint Mod, uint Vk, string Label)[] DotCandidates =
    [
        (NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, 0x44, "Ctrl+Alt+D"),
        (NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, 0x4A, "Ctrl+Alt+J"),
        (NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT, 0x44, "Ctrl+Shift+D"),
    ];

    private HwndSource? _hwndSource;

    /// <summary>实际生效的热键组合，供托盘菜单展示；注册全失败时为 null。</summary>
    public string? ExpandHotkeyLabel { get; private set; }
    public string? DotHotkeyLabel { get; private set; }

    /// <summary>
    /// 用户在配置里指定的热键文本。设了就优先用它，注册失败再回落到内置候选 ——
    /// 不静默忽略用户的选择，也不因为它无效就彻底没有热键。
    /// </summary>
    public string? PreferredExpandHotkey { get; set; }
    public string? PreferredDotHotkey { get; set; }

    /// <summary>
    /// 注册展开与灵动点模式的全局热键。
    /// 灵动点态只有 8px 高，没有键盘途径的话几乎无法唤回。
    /// </summary>
    private void RegisterHotKeys()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        _hwndSource?.RemoveHook(OnWndProc);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(OnWndProc);

        ExpandHotkeyLabel = Register(hwnd, HotkeyToggleExpand, PreferredExpandHotkey, ExpandCandidates);
        DotHotkeyLabel = Register(hwnd, HotkeyToggleDot, PreferredDotHotkey, DotCandidates);

#if DEBUG
        _hotkeyStatus = $"I={ExpandHotkeyLabel ?? "FAIL"},D={DotHotkeyLabel ?? "FAIL"}";
#endif
    }

    /// <summary>
    /// 先试用户配置的组合，再退回内置候选。
    /// 用户填了但注册不上（被占用或写错）时不静默作废，仍给一组能用的。
    /// </summary>
    private static string? Register(
        IntPtr hwnd, int id, string? preferred, (uint Mod, uint Vk, string Label)[] candidates)
    {
        if (Core.Hotkey.TryParse(preferred, out var mod, out var vk, out var label)
            && NativeMethods.RegisterHotKey(hwnd, id, mod, vk))
        {
            return label;
        }

        return TryRegisterFirst(hwnd, id, candidates);
    }

    /// <summary>
    /// 热键真的被按到时触发。
    ///
    /// 设置页需要它，而且这个需求不是锦上添花：<c>RegisterHotKey</c>
    /// **报成功不代表按下去有反应** —— 被低级键盘钩子截住的组合注册照样成功
    /// （本机 Ctrl+Alt+D 与 Ctrl+Alt+J 都是这样）。所以设置页只能让用户
    /// 当场按一下、看它有没有响，光看注册返回值等于什么都没验。
    /// </summary>
    public event Action<HotkeyKind>? HotkeyFired;
    public event Action<bool>? DotModeChanged;

    /// <summary>
    /// 运行时换一组热键。成功返回生效的标签，失败返回 null 且**保持原来那组不变** ——
    /// 换不上就把旧的也弄丢，用户会连唤回岛体的途径都没有。
    /// </summary>
    public string? TrySetHotkey(HotkeyKind kind, string? text)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return null;

        if (!Core.Hotkey.TryParse(text, out var mod, out var vk, out var label)) return null;

        var id = kind == HotkeyKind.Expand ? HotkeyToggleExpand : HotkeyToggleDot;
        var old = kind == HotkeyKind.Expand ? ExpandHotkeyLabel : DotHotkeyLabel;

        // 必须先退订再注册：同一个 id 重复注册会失败，而不是覆盖
        NativeMethods.UnregisterHotKey(hwnd, id);

        if (!NativeMethods.RegisterHotKey(hwnd, id, mod, vk))
        {
            // 新的注册不上，把旧的那组恢复回去
            var restored = Core.Hotkey.TryParse(old, out var oldMod, out var oldVk, out _)
                && NativeMethods.RegisterHotKey(hwnd, id, oldMod, oldVk);

            if (!restored)
            {
                if (kind == HotkeyKind.Expand) ExpandHotkeyLabel = null;
                else DotHotkeyLabel = null;
#if DEBUG
                _hotkeyStatus = $"I={ExpandHotkeyLabel ?? "FAIL"},D={DotHotkeyLabel ?? "FAIL"}";
#endif
            }

            return null;
        }

        if (kind == HotkeyKind.Expand) ExpandHotkeyLabel = label;
        else DotHotkeyLabel = label;

#if DEBUG
        _hotkeyStatus = $"I={ExpandHotkeyLabel ?? "FAIL"},D={DotHotkeyLabel ?? "FAIL"}";
#endif
        return label;
    }

    /// <summary>清除自定义热键并恢复内置默认热键候选组合（设置重置时调用）。</summary>
    public void ResetHotkeysToDefault()
    {
        PreferredExpandHotkey = null;
        PreferredDotHotkey = null;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) hwnd = _hwnd;
        if (hwnd == IntPtr.Zero) return;

        NativeMethods.UnregisterHotKey(hwnd, HotkeyToggleExpand);
        NativeMethods.UnregisterHotKey(hwnd, HotkeyToggleDot);

        ExpandHotkeyLabel = TryRegisterFirst(hwnd, HotkeyToggleExpand, ExpandCandidates);
        DotHotkeyLabel = TryRegisterFirst(hwnd, HotkeyToggleDot, DotCandidates);

#if DEBUG
        _hotkeyStatus = $"I={ExpandHotkeyLabel ?? "FAIL"},D={DotHotkeyLabel ?? "FAIL"}";
#endif
    }

    /// <summary>依次尝试候选组合，返回第一个注册成功的标签；全部失败返回 null。</summary>
    private static string? TryRegisterFirst(
        IntPtr hwnd, int id, (uint Mod, uint Vk, string Label)[] candidates)
    {
        foreach (var (mod, vk, label) in candidates)
        {
            if (NativeMethods.RegisterHotKey(hwnd, id, mod, vk)) return label;
        }

        // 全部被占用时静默降级 —— 托盘菜单仍然可用
        return null;
    }

#if DEBUG
    private string _hotkeyStatus = "?";
    private int _hotkeyHits;

#if DEBUG
    /// <summary>岛体收到右键的次数。用来区分"事件没到"与"到了但没生效"。</summary>
    private int _rightClicks;
#endif

    // 几何构建耗时的移动平均，用于区分"几何构建成本"与"渲染管线成本"
    private readonly Stopwatch _geoClock = new();
    private double _geoAvgMs;
    private long _geoFrames;

    /// <summary>内容转场发生次数：一次切歌若触发两次，说明标题与封面不是原子更新的。</summary>
    private int _swapCount;

    /// <summary>渲染帧数。与 _geoFrames（几何重建次数）对照，可看出脏检查是否真的跳过了重建。</summary>
    private long _renderFrames;

    /// <summary>最近一次 WM_NCHITTEST 命中的元素与窗口内坐标。</summary>
    private string _lastHit = "-";

    // 最近一次形变的帧间隔统计
    private bool _morphActive;
    private int _morphFrames;
    private double _morphMs, _morphMaxDt;
    private int _morphGen0;

    // 尾段（亚像素回弹，刻意半帧率）单独统计
    private int _tailFrames;
    private double _tailMs;

    /// <summary>最近一次算出的分频除数。</summary>
    private int _lastDivisor;

    /// <summary>探针上次刷新的时刻，用于限流。</summary>
    private long _probeTicks;

    /// <summary>最近一次切歌转场起步时的「旧层/新层」透明度。</summary>
    private string _swapStart = "-";

    /// <summary>换句次数，以及起步那一帧两层的透明度（进场/退场）。</summary>
    private int _lyricSwitches;
    private string _lyricStart = "-";
#endif

    private void UnregisterHotKeys()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) hwnd = _hwnd;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(hwnd, HotkeyToggleExpand);
            NativeMethods.UnregisterHotKey(hwnd, HotkeyToggleDot);
        }

        _hwndSource?.RemoveHook(OnWndProc);
        _hwndSource = null;
    }

    private IntPtr OnWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0218) _powerState.HandleMessage(hwnd, msg, wParam, lParam);
        if (msg == 0x001E) OnSystemTimeChanged(); // WM_TIMECHANGE
        if (msg == NativeMethods.WM_NCHITTEST)
        {
            // 分层窗口按像素 alpha 决定鼠标是否穿透：alpha==0 系统直接放行、连这条消息
            // 都不发；alpha>0 就把消息投给本窗口。感应区那块 #01FFFFFF 正属后者 ——
            // 它肉眼不可见，却会在非灵动点态把整片矩形上的点击吞掉（既不响应也不下传）。
            // 所以这里自己回答：WPF 命中测试找不到元素的点，一律让给下方窗口。
            // 注意 HTTRANSPARENT 只会把消息转给**同线程**的下层窗口，跨进程并不穿透 ——
            // 真正的穿透靠 SetSenseHitTargetActive：感应区停用时把像素清成 alpha=0，系统直接放行。
            // 这里仍保留，作为本进程内其他窗口（设置窗口等）的兜底。
            var raw = lParam.ToInt64();
            var point = new NativeMethods.POINT
            {
                X = (short)(raw & 0xFFFF),
                Y = (short)((raw >> 16) & 0xFFFF),
            };

            try
            {
                // 两步换算：屏幕物理 → 客户区物理 → DIP。
                // 直接用 PointFromScreen 在 PerMonitorV2 下会漏掉 DPI 缩放，
                // 算出的点偏到窗口外，命中判定于是整个错位。
                if (!NativeMethods.ScreenToClient(hwnd, ref point)) return IntPtr.Zero;
                if (_hwndSource?.CompositionTarget is not { } target) return IntPtr.Zero;

                var local = target.TransformFromDevice.Transform(new Point(point.X, point.Y));
                var hit = InputHitTest(local);
#if DEBUG
                _lastHit = $"{hit?.GetType().Name ?? "null"}@{local.X:F0},{local.Y:F0}";

                // 就地刷新探针。命中测试在弹簧静止之后照常工作，而探针平时挂在
                // 渲染回调上 —— 静止时回调已被摘除，标题就停在最后一帧的值上。
                // 拿那份陈旧的 box 去判定当前的命中结果，等于拿旧尺子量新东西。
                UpdateDebugProbe(_width.Current, _height.Current, _radius.Current, force: true);
#endif

                if (hit is null)
                {
                    handled = true;
                    return NativeMethods.HTTRANSPARENT;
                }
            }
            catch
            {
                // 布局尚未就绪时不干预，交给默认处理
            }

            return IntPtr.Zero;
        }

        if (WindowCentering.IsDisplayOrDpiChanged(msg))
        {
            ScheduleReposition();
            return IntPtr.Zero;
        }

        if (msg == WmDeviceChange)
        {
            _usbDeviceHandler?.Invoke(wParam, lParam);
            return IntPtr.Zero;
        }

        if (msg != NativeMethods.WM_HOTKEY) return IntPtr.Zero;

#if DEBUG
        _hotkeyHits++;
#endif

        switch (wParam.ToInt32())
        {
            case HotkeyToggleExpand:
                ToggleExpanded();
                HotkeyFired?.Invoke(HotkeyKind.Expand);
                handled = true;
                break;

            case HotkeyToggleDot:
                SetDotMode(!_dotMode);
                DotModeChanged?.Invoke(_dotMode);
                HotkeyFired?.Invoke(HotkeyKind.Dot);
                handled = true;
                break;
        }

        return IntPtr.Zero;
    }

    // ================= 生命周期 =================

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _cachedPixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        Reposition();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        SyncProgressTimer();
        if (!_powerState.DesktopPaused) _guardTimer.Start();
        InstallForegroundWinEventHook();
        SyncBackdropSamplingTimer();

        ApplySurfaceTheme(_lightSurface.Current, force: true);
        if (_welcomeActive)
        {
            _width.SnapTo(DotWidth);
            _height.SnapTo(DotHeight);
            _radius.SnapTo(DotRadius);
            _compactOpacity.SnapTo(0);
            _expandedOpacity.SnapTo(0);
            _bootGreetingOpacity.SnapTo(0);
            _welcomeOpacity.SnapTo(1);
            ApplyVisuals();
            ApplyState(animate: true);
        }
        else if (!MotionPreferences.IsReducedMotion && !_dotMode)
        {
            // 开机自启问候与常规冷启：从顶部微胶囊流体舒展进场，避免首帧突兀硬弹
            _width.SnapTo(DotWidth);
            _height.SnapTo(DotHeight);
            _radius.SnapTo(DotRadius);
            _compactOpacity.SnapTo(0);
            _expandedOpacity.SnapTo(0);
            _bootGreetingOpacity.SnapTo(0);
            ApplyVisuals();
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (!_isClosed) ApplyState(animate: true);
            });
        }
        else
        {
            ApplyState(animate: false);
            ApplyVisuals();
        }

        // 自定义耳机图标 JSON 磁盘检查与 FileSystemWatcher 延后到首帧渲染之后，不占构造与首帧耗时
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_isClosed) InitAirPodsIconHotReload();
        });
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        CloseAgyTasksPopover();
        base.OnClosing(e);
        if (!e.Cancel) UnregisterHotKeys();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        DetachPlugins();
        _powerState.Dispose();
        VisualSuspensionChanged = null;
        AudioDemandChanged = null;
        DesktopSuspensionChanged = null;
        ManuallyHiddenChanged = null;
        StopExpandedClock();
        UnregisterHotKeys();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _progressTimer.Stop();
        _guardTimer.Stop();
        StopFollowCursorTimer();
        UninstallForegroundWinEventHook();
        _collapseTimer.Stop();
        _dotLeaveTimer.Stop();
        _backdropSampleTimer.Stop();
        _backdropSampler.Dispose();
        _toolbarCloseTimer?.Stop();
        _shelfHintTimer?.Stop();
        _shelfClearArmTimer?.Stop();
        _pasteTimer?.Stop();
        _shelfIdleTimer?.Stop();
        _airpodsDismissTimer?.Stop();
        DisposeWelcomeAndBootGreetingTimers();
        DisposeUpdateAnimation();
        CompactAgyMarquee.Pause();
        CompactSubtitleMarquee.Pause();
        ExpandedTitleMarquee.Pause();
        ExpandedSubtitleMarquee.Pause();
        BatteryAirPodsLinkMarquee.Pause();
        StopAgyBannerTimer();
        StopMediaBannerTimer();
        StopMilestoneBannerTimer();
        CloseAgyTasksPopover();
        DisposeAgyContextPreviewWindow();
        UnbindAgyQuota();
        UnbindRecentMedia();
        UnbindMedia();
        UnbindPowerSaver();
        UnbindSideAlerts();
        DisposeAudioAndUsbHooks();
#if DEBUG
        _lyricBeat?.Stop();
#endif
        DisposeAirPodsWatchers();

        if (_shelfStore is not null) _shelfStore.Changed -= OnShelfStoreChanged;
        if (_scheduler is not null && _winnerChangedHandler is not null)
            _scheduler.WinnerChanged -= _winnerChangedHandler;
        if (_audio is not null && _audioSignalResumedHandler is not null)
            _audio.SignalResumed -= _audioSignalResumedHandler;
        if (_languageChangedHandler is not null)
        {
            Loc.Changed -= _languageChangedHandler;
            _languageChangedHandler = null;
        }

        UnhookRender();
        base.OnClosed(e);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => ScheduleReposition();

    private int _repositionScheduled;

    /// <summary>
    /// 防抖延后重新居中调度。
    /// 屏幕旋转与 DPI 变更在数十毫秒内可能触发多个密集事件，且 DWM 和 WPF 处于过渡态。
    /// 通过 DispatcherPriority.Loaded 延后到布局与渲染就绪后执行，并合并高频触发。
    /// </summary>
    internal void ScheduleReposition()
    {
        if (Interlocked.Exchange(ref _repositionScheduled, 1) != 0) return;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            Interlocked.Exchange(ref _repositionScheduled, 0);
            if (_isClosed) return;
            Reposition();
            ScheduleFastBackdropSample(displayChanged: true);
        });
    }

    /// <summary>切换岛体显示目标显示器策略（Primary / Specific / FollowCursor）。</summary>
    public void SetMonitorTarget(MonitorTargetMode mode, string? deviceName)
    {
        var normalizedMode = Enum.IsDefined(mode) ? mode : MonitorTargetMode.Primary;
        var normalizedDevice = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName.Trim();

        var changed = _monitorTargetMode != normalizedMode
            || !string.Equals(_targetMonitorDeviceName, normalizedDevice, StringComparison.OrdinalIgnoreCase);

        _monitorTargetMode = normalizedMode;
        _targetMonitorDeviceName = normalizedDevice;

        SyncFollowCursorTimer();

        if (!_isClosed && changed && (_hwnd != IntPtr.Zero || IsLoaded))
        {
            Reposition();
            if (_surfaceThemeMode == SurfaceThemeMode.Auto
                && _adaptiveLightSurfaceEnabled
                && !_lightSurfaceTestOverride)
            {
                ScheduleFastBackdropSample();
            }
        }
    }

    /// <summary>切换岛体整体缩放预设（90% Compact / 100% Standard / 115% Large）。</summary>
    public void SetIslandScalePreset(IslandScalePreset preset)
    {
        var normalized = Enum.IsDefined(preset) ? preset : IslandScalePreset.Standard;
        var factor = AppConfig.GetIslandScaleFactor(normalized);
        if (_islandScalePreset == normalized && Math.Abs(_islandScale - factor) < 0.0001)
            return;

        _islandScalePreset = normalized;
        _islandScale = factor;
        ApplyIslandScaleLayout();
    }

    /// <summary>切换全屏应用避让策略（AutoHide / GamesOnly / AlwaysShow）。</summary>
    public void SetFullscreenBehavior(FullscreenBehavior behavior)
    {
        var normalized = Enum.IsDefined(behavior) ? behavior : FullscreenBehavior.AutoHide;
        if (_fullscreenBehavior == normalized) return;
        _fullscreenBehavior = normalized;
        if (!_isClosed && (_hwnd != IntPtr.Zero || IsLoaded))
            RunGuards();
    }

    /// <summary>开关右侧后台听歌律动小球（关闭后立即收回小球并归零空闲渲染）。</summary>
    public void SetBackgroundMusicOrbEnabled(bool enabled)
    {
        if (_backgroundMusicOrbEnabled == enabled) return;
        _backgroundMusicOrbEnabled = enabled;
        if (!_isClosed)
            ApplyState(animate: true);
    }

    private double ScaleWindowDimension(double logicalDip)
    {
        var scale = double.IsFinite(_islandScale) && _islandScale > 0 ? _islandScale : AppConfig.StandardScaleFactor;
        return Math.Abs(scale - 1.0) < 0.0001
            ? logicalDip
            : Math.Ceiling(logicalDip * scale);
    }

    private double OuterWindowWidthDip =>
        !double.IsNaN(Width) && Width > 0
            ? Width
            : (!double.IsNaN(ActualWidth) && ActualWidth > 0
                ? ActualWidth
                : ScaleWindowDimension(BaseWindowWidth));

    private void ApplyIslandScaleLayout()
    {
        if (_isClosed) return;

        IslandScaleTransform.ScaleX = _islandScale;
        IslandScaleTransform.ScaleY = _islandScale;

        var targetWidth = ScaleWindowDimension(BaseWindowWidth);
        if (Math.Abs(Width - targetWidth) > 0.5)
            Width = targetWidth;

        if (_toolbarOpen)
            UpdateToolbarPosition(_height.Current);

        UpdateWindowHeight();

        if (_hwnd != IntPtr.Zero || IsLoaded)
        {
            Reposition();
            _backdropSampler.Hysteresis.Reset(_lightSurface.Target > 0.5);
            if (_surfaceThemeMode == SurfaceThemeMode.Auto
                && _adaptiveLightSurfaceEnabled
                && !_lightSurfaceTestOverride)
            {
                ScheduleFastBackdropSample();
            }
        }
    }

    private void SyncFollowCursorTimer()
    {
        if (_isClosed || _renderingSuspended || _monitorTargetMode != MonitorTargetMode.FollowCursor)
        {
            StopFollowCursorTimer();
            return;
        }

        if (_followCursorTimer is null)
        {
            _followCursorTimer = new DispatcherTimer { Interval = FollowCursorPollInterval };
            _followCursorTimer.Tick += OnFollowCursorTimerTick;
        }

        if (!_followCursorTimer.IsEnabled)
            _followCursorTimer.Start();
    }

    private void StopFollowCursorTimer()
    {
        if (_followCursorTimer is not null && _followCursorTimer.IsEnabled)
            _followCursorTimer.Stop();
    }

    /// <summary>FollowCursor 模式下当前是否允许跨屏跳转（交互、悬停、展开、拖拽或弹窗期间严禁跳屏）。</summary>
    internal bool CanFollowCursorJumpNow() =>
        !_isClosed
        && Visibility == Visibility.Visible
        && !_hovering
        && !_expanded
        && !_toolbarOpen
        && !_draggingOut
        && !_isMusicSeeking
        && _shelfMode is null
        && !_airpodsActive
        && !IsAgyQuotaCardVisible
        && !IsRecentMediaCardVisible
        && !_agyTasksPopoverOpen;

    private void OnFollowCursorTimerTick(object? sender, EventArgs e)
    {
        if (_renderingSuspended || _monitorTargetMode != MonitorTargetMode.FollowCursor || !CanFollowCursorJumpNow())
            return;

        var hwnd = _hwnd != IntPtr.Zero ? _hwnd : new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var cursorMon = WindowCentering.GetCursorMonitorHandle();
        var winMon = WindowCentering.GetWindowMonitorHandle(hwnd);
        if (cursorMon == IntPtr.Zero || winMon == IntPtr.Zero || cursorMon == winMon)
            return;

        RunGuards();
        if (!_renderingSuspended && _surfaceThemeMode == SurfaceThemeMode.Auto
            && _adaptiveLightSurfaceEnabled && !_lightSurfaceTestOverride)
            ScheduleFastBackdropSample();
    }

    /// <summary>
    /// 计算窗口在目标显示器工作区的物理居中坐标（以 DIP 为单位）。
    /// 支持 Primary / Specific（失配回落 Primary）/ FollowCursor 与混合 DPI 目标屏查询。
    /// </summary>
    internal (double Left, double Top) CalculateTargetPosition()
    {
        var winWidth = OuterWindowWidthDip;
        var hwnd = _hwnd != IntPtr.Zero ? _hwnd : new WindowInteropHelper(this).Handle;
        if (WindowCentering.TryResolveTargetMonitorWorkAreaPx(
                _monitorTargetMode,
                _targetMonitorDeviceName,
                hwnd,
                out var target))
        {
            return WindowCentering.Calculate(target.WorkAreaPx, winWidth, target.DpiScaleX, target.DpiScaleY);
        }

        return ((SystemParameters.PrimaryScreenWidth - winWidth) / 2.0, 0);
    }

    /// <summary>顶部居中。跨显示器迁移时按目标屏有效 DPI 计算物理像素并走 SetWindowPos，避免混合 DPI 跳偏。</summary>
    internal void Reposition() => RepositionCore(allowCrossMonitorJump: true);

    private void RepositionCore(bool allowCrossMonitorJump)
    {
        var winWidth = OuterWindowWidthDip;
        var hwnd = _hwnd != IntPtr.Zero ? _hwnd : new WindowInteropHelper(this).Handle;

        if (hwnd != IntPtr.Zero
            && _monitorTargetMode == MonitorTargetMode.FollowCursor
            && !allowCrossMonitorJump)
        {
            if (WindowCentering.TryGetMonitorWorkAreaDip(hwnd, out var currentWorkDip, out _, out _))
            {
                Left = WindowCentering.CalculatePhysicalCenteredLeft(currentWorkDip.Left, currentWorkDip.Width, winWidth);
                Top = currentWorkDip.Top;
                return;
            }
        }

        if (hwnd != IntPtr.Zero
            && WindowCentering.TryResolveTargetMonitorWorkAreaPx(
                _monitorTargetMode,
                _targetMonitorDeviceName,
                hwnd,
                out var target))
        {
            var currentMonitor = WindowCentering.GetWindowMonitorHandle(hwnd);
            if (allowCrossMonitorJump
                && currentMonitor != IntPtr.Zero
                && target.HMonitor != IntPtr.Zero
                && target.HMonitor != currentMonitor)
            {
                var (physLeft, physTop) = WindowCentering.CalculatePhysicalTopCentered(
                    target.WorkAreaPx,
                    winWidth,
                    target.DpiScaleX);
                if (WindowCentering.MoveWindowPhysicalTopLeft(hwnd, physLeft, physTop))
                {
                    ScheduleReposition();
                    return;
                }
            }

            var (targetLeft, targetTop) = WindowCentering.Calculate(
                target.WorkAreaPx,
                winWidth,
                target.DpiScaleX,
                target.DpiScaleY);
            Left = targetLeft;
            Top = targetTop;
            return;
        }

        var (fallbackLeft, fallbackTop) = CalculateTargetPosition();
        Left = fallbackLeft;
        Top = fallbackTop;
    }

    /// <summary>
    /// 居中看门狗校验：检测当前坐标是否相对目标显示器物理中心产生漂移，若发生漂移则自动纠偏。
    /// FollowCursor 模式下若当前正处于交互防跳期，只在当前显示器内纠偏，绝不打断交互跳屏。
    /// </summary>
    internal void EnsureCentered()
    {
        var winWidth = OuterWindowWidthDip;
        var hwnd = _hwnd != IntPtr.Zero ? _hwnd : new WindowInteropHelper(this).Handle;

        if (_monitorTargetMode == MonitorTargetMode.FollowCursor && !CanFollowCursorJumpNow())
        {
            if (hwnd != IntPtr.Zero && WindowCentering.TryGetMonitorWorkAreaDip(hwnd, out var workDip, out _, out _))
            {
                var curLeft = WindowCentering.CalculatePhysicalCenteredLeft(workDip.Left, workDip.Width, winWidth);
                var curTop = workDip.Top;
                if (WindowCentering.IsDrifted(Left, Top, curLeft, curTop))
                {
                    Diag.Log($"watchdog: 胶囊居中漂移 (L={Left:F1},T={Top:F1} -> 目标 L={curLeft:F1},T={curTop:F1})，已纠偏对齐");
                    Left = curLeft;
                    Top = curTop;
                }
            }
            return;
        }

        if (hwnd != IntPtr.Zero
            && WindowCentering.TryResolveTargetMonitorWorkAreaPx(
                _monitorTargetMode,
                _targetMonitorDeviceName,
                hwnd,
                out var target))
        {
            var currentMonitor = WindowCentering.GetWindowMonitorHandle(hwnd);
            if (currentMonitor != IntPtr.Zero && target.HMonitor != IntPtr.Zero && target.HMonitor != currentMonitor)
            {
                RepositionCore(allowCrossMonitorJump: true);
                return;
            }

            var (targetLeft, targetTop) = WindowCentering.Calculate(
                target.WorkAreaPx,
                winWidth,
                target.DpiScaleX,
                target.DpiScaleY);
            if (WindowCentering.IsDrifted(Left, Top, targetLeft, targetTop))
            {
                Diag.Log($"watchdog: 胶囊居中漂移 (L={Left:F1},T={Top:F1} -> 目标 L={targetLeft:F1},T={targetTop:F1})，已纠偏对齐");
                Left = targetLeft;
                Top = targetTop;
            }
            return;
        }

        var (fallbackLeft, fallbackTop) = CalculateTargetPosition();
        if (WindowCentering.IsDrifted(Left, Top, fallbackLeft, fallbackTop))
        {
            Diag.Log($"watchdog: 胶囊居中漂移 (L={Left:F1},T={Top:F1} -> 目标 L={fallbackLeft:F1},T={fallbackTop:F1})，已纠偏对齐");
            Left = fallbackLeft;
            Top = fallbackTop;
        }
    }

    private void InstallForegroundWinEventHook()
    {
        if (_isClosed || _foregroundWinEventHook != IntPtr.Zero) return;
        try
        {
            _foregroundWinEventProc = OnForegroundWindowChanged;
            _foregroundWinEventHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _foregroundWinEventProc,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
            if (_foregroundWinEventHook == IntPtr.Zero)
                _foregroundWinEventProc = null;
        }
        catch
        {
            _foregroundWinEventHook = IntPtr.Zero;
            _foregroundWinEventProc = null;
        }
    }

    private void UninstallForegroundWinEventHook()
    {
        var hook = _foregroundWinEventHook;
        var proc = _foregroundWinEventProc;
        _foregroundWinEventHook = IntPtr.Zero;
        try
        {
            if (hook != IntPtr.Zero)
                _ = NativeMethods.UnhookWinEvent(hook);
        }
        catch
        {
        }
        finally
        {
            if (proc is not null) GC.KeepAlive(proc);
            _foregroundWinEventProc = null;
        }
    }

    private void OnForegroundWindowChanged(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_isClosed || _powerState.DesktopPaused) return;
        // 前台切换时立即判定全屏，定时巡检只负责补漏。
        RunGuards();
        if (!_renderingSuspended && _surfaceThemeMode == SurfaceThemeMode.Auto
            && _adaptiveLightSurfaceEnabled
            && !_lightSurfaceTestOverride)
        {
            ScheduleFastBackdropSample();
        }
    }

    private bool ShouldYieldAtTarget()
    {
        // 隐藏后无需等待悬停、展开等交互状态复位，允许光标单独移至空闲屏。
        var follow = _monitorTargetMode == MonitorTargetMode.FollowCursor
            && (_renderingSuspended || CanFollowCursorJumpNow());
        var targetMonitor = follow ? WindowCentering.GetCursorMonitorHandle() : IntPtr.Zero;
        return WindowInterop.ShouldYieldToFullscreen(_hwnd, _fullscreenBehavior, targetMonitor);
    }

    private void RunGuards()
    {
        if (_isClosed || _manuallyHidden || _powerState.DesktopPaused || ApplyFullscreenYield(ShouldYieldAtTarget()) || _renderingSuspended)
            return;

        WindowInterop.ReassertTopmost(this);

        // 居中看门狗：防止屏幕旋转、DPI 变动或分辨率切换后胶囊位置漂移
        EnsureCentered();

        // 若音频采集在活动绑定之后才就绪或切换设备，补同步频谱可见性
        if (_activity is { } act && (Spectrum.Visibility == Visibility.Visible) != ShowSpectrumFor(act))
        {
            SetActivity(act);
        }

        // 从全屏游戏让位回来时，渲染循环早就停了 —— 频谱、歌词或 AGY 活动环会冻在最后一帧上，
        // 这里做一次看门狗：该律动、滚屏或运行动画就重新开循环。
        if (!_renderHooked && (IsPulsing || IsAgyAnimating || IsLyricScrolling)) HookRender();
    }

    internal void ApplyFullscreenYieldForTest(bool shouldYield) => ApplyFullscreenYield(shouldYield);

    private bool ApplyFullscreenYield(bool shouldYield)
    {
        if (shouldYield)
        {
            // 独立 Topmost 上下文预览窗无 Owner，全屏让位时必须先同步关闭任务浮层与预览窗，
            // 避免主窗隐藏后预览卡残留置顶覆盖全屏画面，且恢复主窗后不自动弹出过期预览。
            _powerState.Set(VisualPauseReason.Fullscreen, true);
            CloseAgyTasksPopover();
            if (Visibility == Visibility.Visible)
            {
                _hiddenForFullscreen = true;
                Visibility = Visibility.Hidden;
                SyncBackdropSamplingTimer();
            }
            if (_guardTimer.Interval != GuardHiddenRecoveryInterval)
                _guardTimer.Interval = GuardHiddenRecoveryInterval;
            return true;
        }

        if (_guardTimer.Interval != GuardNormalInterval)
            _guardTimer.Interval = GuardNormalInterval;

        // A guard poll can undo only a hide it owns. An independently hidden
        // window must remain hidden even after an unrelated foreground event.
        if (!_manuallyHidden && _hiddenForFullscreen && Visibility != Visibility.Visible && _hwnd != IntPtr.Zero)
        {
            if (_monitorTargetMode == MonitorTargetMode.FollowCursor) Reposition();
            Visibility = Visibility.Visible;
            SyncBackdropSamplingTimer();
        }
        _hiddenForFullscreen = false;
        _powerState.Set(VisualPauseReason.Fullscreen, false);
        return false;
    }

    // ================= 活动绑定 =================

    /// <summary>接入音频能量源，频谱条据此随音乐律动。不接也能正常工作，只是频谱条不动。</summary>
    public void BindAudio(AudioPulse audio)
    {
        _audio = audio;

        // 声音从静音恢复时把渲染循环叫醒。
        // 事件在采集线程上触发，切回 UI 线程再动渲染开关。
        _audioSignalResumedHandler = () => Dispatcher.BeginInvoke(() =>
        {
            if (_isClosed || _renderingSuspended) return;
            if (_activity is { } act && (Spectrum.Visibility == Visibility.Visible) != ShowSpectrumFor(act))
            {
                SetActivity(act);
            }
            SyncAgySplitSpinnerState();
            if (!_renderHooked && (IsPulsing || IsAgyAnimating || IsAgyTaskSheenAnimating || IsLyricScrolling || LyricFxMoving || (_activity is { } act2 && ShowSpectrumFor(act2)))) HookRender();
        });
        audio.SignalResumed += _audioSignalResumedHandler;
    }

    public void BindScheduler(ActivityScheduler scheduler)
    {
        _scheduler = scheduler;
        _winnerChangedHandler = _ =>
            Dispatcher.InvokeAsync(() =>
            {
                if (_isClosed || _renderingSuspended || _scheduler is null) return;
                SetActivitySet(_scheduler.PeekSet());
            }, DispatcherPriority.Normal);
        scheduler.WinnerChanged += _winnerChangedHandler;
    }

    private void SetActivitySet(ActivitySet set)
    {
        Diag.Log($"ui: SetActivitySet 主={set.Main?.ProviderId ?? "-"}");

        // 瞬时事件只改右侧那个圆，不参与主体的交叉淡化 ——
        // 让它走 SetActivity 的话，插一次电就会把正在播的歌当成"切歌"重播一次转场
        _hasTransient = set.Transient is not null;

        // 撤下时不清 _transient：圆还要缩回去，那期间仍得照着它画
        if (set.Transient is not null)
        {
            var changed = _transient?.Id != set.Transient.Id
                || _transient?.Title != set.Transient.Title
                || _transient?.Glyph != set.Transient.Glyph
                || _transient?.AccentColor != set.Transient.AccentColor;

            _transient = set.Transient;
            if (changed) UpdateTransientVisualContent(_transient);
        }

        SetActivity(set.Main);
    }

    private void SetActivity(IslandActivity? activity)
    {
        var prevActivity = _activity;
        var prevArtwork = _renderedArtwork;
        var prevHadChart = ChartPanel.Visibility == Visibility.Visible && Chart.BarCount > 0;

        // 切歌（同一个活动但内容换了）要交叉淡化，不能硬切。
        // 判据只看文字不看封面；同为时钟且仅分钟跳变时跳过整卡快照，交给 RollingClockText 仅滚变化位。
        var contentChanged = _activity is not null
            && activity is not null
            && (_activity.Title != activity.Title
                || _activity.Subtitle != activity.Subtitle);

        var titleOrSubChanged = activity is not null
            && (_activity is null
                || _activity.Title != activity.Title
                || _activity.Subtitle != activity.Subtitle);

        var isSameClockMinuteTick = contentChanged
            && prevActivity is not null
            && activity is not null
            && string.Equals(prevActivity.ProviderId, "clock", StringComparison.Ordinal)
            && string.Equals(activity.ProviderId, "clock", StringComparison.Ordinal)
            && string.Equals(prevActivity.Subtitle, activity.Subtitle, StringComparison.Ordinal);

        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        if (contentChanged)
        {
            _contentSwapGeneration++;

            // 上一次切歌转场还没走完就又切了：TransitionLayer 里拍的是再上一首，
            // 若沿用并把进度拉回 0，旧歌会在新歌上重新拉满闪一下。直接作废旧快照、硬接这一次（不叠加快照）。
            var swapInFlight = _snapshotActive;
            if (swapInFlight) EndContentTransition();

            var incomingAgyCard = _expanded && _shelfMode is null && !_airpodsActive && !_recentMediaActive
                && string.Equals(activity!.ProviderId, Providers.AgyQuotaProvider.ProviderKey, StringComparison.Ordinal);
            var replacingRecentMedia = _recentMediaActive
                && string.Equals(activity!.ProviderId, MediaViewId, StringComparison.Ordinal);
            if (!_renderingSuspended && !_restoringVisuals && !swapInFlight && !incomingAgyCard && !replacingRecentMedia && !isSameClockMinuteTick)
                CaptureContentSnapshot();

            ResetLyricsForActivityChange(ppd);
#if DEBUG
            _swapCount++;
#endif
        }

        if (prevActivity?.Cue?.End is not null && activity?.Cue?.End is null)
        {
            // After an interlude neither the last lyric nor its badge is an outgoing line.
            ResetLyricsForActivityChange(ppd);
            LyricA.Opacity = 0;
            LyricB.Opacity = 0;
            _titleHold.SnapTo(activity?.Lyric is null ? 0 : 1);
            _lyricDirty = true;
        }
        if (contentChanged || activity is null)
        {
            FinishEcho();
            FinishKineticTitleToLyric();
            FinishRoseExit(restoreCompactVisuals: true);
            _roseMix.SnapTo(0); // the existing content snapshot owns any outgoing rose
            _instrumentalMix.SnapTo(0);
            _instrumentalAge = 0;
        }
        _activity = activity;
        ObserveRoseCue(activity);
        if (activity?.Priority == ActivityPriority.Critical)
        {
            DismissUpdateAnimationForCritical();
        }
        else if (_pendingUpdateAnimation is not null && !_welcomeActive && !_updateBannerActive)
        {
            TryDrainPendingUpdateAnimation();
        }
        var dismissedRecentMedia = false;
        if (activity is not null && string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal))
        {
            if (_recentMediaActive)
            {
                _recentMediaActive = false;
                _recentMediaOpenedFromPill = false;
                _expanded = true;
                dismissedRecentMedia = true;
            }
        }
        if (IsOnMediaView)
        {
            DismissMediaBannerIfActive();
        }
        DismissMilestoneIfViewingCurrent();

        var lyricChanged = false;
        ApplyLyricPalette(_lightSurface.Current);
        ApplyMediaCardSpecialTheme(_lightSurface.Current);
        if (activity is not null)
        {
            ApplyActivityTypographyAndLyrics(activity, prevActivity, titleOrSubChanged, ppd, out var line, out var sub, out lyricChanged);
            ApplyActivityArtwork(activity, prevActivity, prevArtwork, contentChanged);
            ApplyActivityProgressChartAndSpectrum(activity, prevActivity, prevHadChart, contentChanged);

            _pillWidth = MeasurePillWidth(activity, line, line is null ? null : sub);
            _expandedWidth = MeasureExpandedWidth(activity);
            if (double.IsNaN(ExpandedContent.Width) || Math.Abs(ExpandedContent.Width - _expandedWidth) > 0.01)
                ExpandedContent.Width = _expandedWidth;
            UpdateExpandedMarqueeBudgets(activity);
        }
        else
        {
            ResetVisualsForEmptyActivity(prevHadChart, ppd);
        }

        HandleArtistIntroOnActivity(activity, prevActivity);
        HandleRrharilOnActivity(activity);

        RefreshProgress();

        if (contentChanged && _snapshotActive)
        {
            _contentSwap.SnapTo(0);
            _contentSwap.SetTarget(1);
            ApplyContentSwap();
            HookRender();
#if DEBUG
            _swapStart = $"{TransitionLayer.Opacity:F2}/{ContentLayers.Opacity:F2}";
#endif
        }

        if (lyricChanged || !_titleHold.IsAtRest || _lyricDirty)
        {
            ApplyLyricVisuals();
            if (lyricChanged || !_titleHold.IsAtRest || !_lyricSwap.IsAtRest)
                HookRender();
            else
                _lyricDirty = false;
#if DEBUG
            if (lyricChanged) _lyricStart = $"{LyricIn.Opacity:F2}/{LyricOut.Opacity:F2}";
#endif
        }

        ApplyState(animate: true);
        if (dismissedRecentMedia && _toolbarOpen) RefreshToolbarStates();
    }

    private void ResetLyricsForActivityChange(double ppd)
    {
        LyricA.SetRepeat(1);
        LyricB.SetRepeat(1);
        _lyricText = "";
        _lyricSlotFloor = 0;
        _lyricOutStartOpacity = 1.0;
        _lyricSub = null;
        LyricA.SetText("", null, LyricFontSize, ppd);
        LyricB.SetText("", null, LyricFontSize, ppd);
    }

    private void ApplyActivityTypographyAndLyrics(
        IslandActivity activity,
        IslandActivity? prevActivity,
        bool titleOrSubChanged,
        double ppd,
        out string? line,
        out string? sub,
        out bool lyricChanged)
    {
        line = activity.IsInstrumental || string.IsNullOrWhiteSpace(activity.Lyric) ? null : activity.Lyric.Trim();
#if DEBUG
        if (LyricBeatMs > 0) line = BeatSamples[_beatIndex % BeatSamples.Length];
#endif

        var isClock = string.Equals(activity.ProviderId, "clock", StringComparison.Ordinal);
        var animateClockDigits = isClock
            && prevActivity is not null
            && string.Equals(prevActivity.ProviderId, "clock", StringComparison.Ordinal);

        // 保持 CompactTitle / ExpandedTitle 同步，兼容既有探针与单元测试断言；
        // 所有非时钟视图统一使用 MarqueeText（短文本静态 0% CPU，长文本平滑羽化滚动，彻底消除 "..." 截断）
        CompactTitle.Text = activity.Title;
        CompactSubtitle.Text = activity.Subtitle ?? "";
        ExpandedTitle.Text = activity.Title;
        ExpandedSubtitle.Text = activity.Subtitle ?? "";

        if (isClock)
        {
            CompactTitle.Visibility = Visibility.Collapsed;
            CompactAgyMarquee.Visibility = Visibility.Collapsed;
            CompactAgyMarquee.Pause();
            CompactRollingClock.Visibility = Visibility.Visible;
            CompactRollingClock.SetText(activity.Title, animate: animateClockDigits);

            ExpandedTitle.Visibility = Visibility.Collapsed;
            ExpandedTitleMarquee.Visibility = Visibility.Collapsed;
            ExpandedTitleMarquee.Pause();
            ExpandedRollingClock.Visibility = Visibility.Visible;
        }
        else
        {
            CompactTitle.Visibility = Visibility.Collapsed;
            CompactRollingClock.Visibility = Visibility.Collapsed;
            CompactAgyMarquee.Visibility = Visibility.Visible;
            if (!string.Equals(CompactAgyMarquee.Text, activity.Title, StringComparison.Ordinal))
                CompactAgyMarquee.Text = activity.Title;

            ExpandedRollingClock.Visibility = Visibility.Collapsed;
            var isMediaTitle = string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal);
            ExpandedTitle.Visibility = isMediaTitle ? Visibility.Visible : Visibility.Collapsed;
            ExpandedTitle.TextWrapping = isMediaTitle ? TextWrapping.Wrap : TextWrapping.NoWrap;
            ExpandedTitle.FontSize = isMediaTitle ? 15 : 17;
            // 留 2 DIP 取整余量（2×21=42 < 44 < 3×21=63），避免 110%/125%/225% 等非整数缩放下 UseLayoutRounding 吞掉第二行
            ExpandedTitle.MaxHeight = isMediaTitle ? 44 : double.PositiveInfinity;
            ExpandedTitle.LineHeight = isMediaTitle ? 21 : double.NaN;
            ExpandedTitle.LineStackingStrategy = isMediaTitle
                ? LineStackingStrategy.BlockLineHeight
                : LineStackingStrategy.MaxHeight;
            ExpandedTitle.TextTrimming = isMediaTitle ? TextTrimming.CharacterEllipsis : TextTrimming.None;
            ExpandedTitleMarquee.Visibility = isMediaTitle ? Visibility.Collapsed : Visibility.Visible;
            if (isMediaTitle) ExpandedTitleMarquee.Pause();
            if (!string.Equals(ExpandedTitleMarquee.Text, activity.Title, StringComparison.Ordinal))
                ExpandedTitleMarquee.Text = activity.Title;
        }

        UpdateCompactTitleMaxWidth(activity, ppd);
        UpdateCompactSubtitleDisplay(activity, ppd);
        UpdateBatteryAirPodsLink(activity);
        if (string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal))
        {
            ExpandedSubtitle.Visibility = string.IsNullOrEmpty(activity.Subtitle) ? Visibility.Collapsed : Visibility.Visible;
            ExpandedSubtitle.TextTrimming = TextTrimming.CharacterEllipsis;
            ExpandedSubtitleMarquee.Visibility = Visibility.Collapsed;
            ExpandedSubtitleMarquee.Pause();
        }
        ConfigureExpandedMediaLayout(activity);

        sub = activity.IsInstrumental || string.IsNullOrWhiteSpace(activity.LyricSub) ? null : activity.LyricSub.Trim();
#if DEBUG
        if (LyricBeatMs > 0 && line is not null) sub = BeatSubs[_beatIndex % BeatSubs.Length];
#endif

        var wasShowingTitle = _titleHold.Current < 0.35
            && _titleHold.Target < 0.5
            && _lyricText.Length == 0
            && prevActivity is not null
            && prevActivity.Cue?.End is null
            && !prevActivity.IsInstrumental
            && string.Equals(prevActivity.ProviderId, MediaViewId, StringComparison.Ordinal)
            && string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal)
            && !titleOrSubChanged;

        var enteringFromTitle = _titleHold.Current < 0.05 && _titleHold.Target < 0.5;
        var repeat = activity.Cue?.Repeat ?? 1;
        var sameRun = line is not null && !enteringFromTitle && line == _lyricText && repeat > 1;
        var reattack = sameRun && !titleOrSubChanged && activity.IsPlaying
            && prevActivity?.Cue is { End: null } previous && previous.Repeat + 1 == repeat
            && activity.Cue is { } cue && cue.Start > previous.Start
            && activity.LyricPosition - cue.Start < TimeSpan.FromMilliseconds(350);
        lyricChanged = line is not null && (enteringFromTitle || line != _lyricText || (sub != _lyricSub && !sameRun));
        if (lyricChanged || line is null || prevActivity?.Cue != activity.Cue)
        {
            FinishEcho();
            FinishKineticTitleToLyric();
        }

        var startedKinetic = false;
        if (lyricChanged)
        {
            _lyricOutStartOpacity = enteringFromTitle ? 0.0 : ComputeLyricOutStartOpacity(_lyricText, _lyricSwap.Current);
            _lyricSlotFloor = (!enteringFromTitle && LyricIn.TextWidth > 0)
                ? Math.Min(LyricMaxWidth, Math.Ceiling(LyricIn.TextWidth) + 1)
                : 0;
            _lyricUseB = !_lyricUseB;
            LyricIn.SetText(line!, sub, LyricFontSize, ppd);
            _lyricText = line!;
            _lyricSub = sub;

            if (wasShowingTitle
                && activity.IsPlaying
                && !activity.IsInstrumental
                && TryStartKineticTitleToLyric(activity.Title, activity.Subtitle, line!, sub, ppd))
            {
                startedKinetic = true;
                _lyricSwap.SnapTo(1);
                LyricIn.Opacity = 1;
                LyricOut.Opacity = 0;
                LyricAShift.Y = 0;
                LyricBShift.Y = 0;
                LyricA.SetBlur(0);
                LyricB.SetBlur(0);
            }
            else
            {
                _lyricSwap.SnapTo(0);
                _lyricSwap.SetTarget(1);
            }
        }
        else if (sameRun && _lyricSub != sub)
        {
            LyricIn.SetText(line!, sub, LyricFontSize, ppd, preserveScroll: true);
            _lyricSub = sub;
        }
        if (line is not null)
        {
            if (reattack && !MotionPreferences.IsReducedMotion && !_expanded)
                StartEcho(line, sub, repeat, ppd);
            else if (!_echoActive) LyricIn.SetRepeat(repeat);
        }
#if DEBUG
        if (lyricChanged) _lyricSwitches++;
#endif

        // Crossfade the previous lyric directly into the window, never via the track title.
        if (startedKinetic)
        {
            _titleHold.SnapTo(1);
        }
        else
        {
            var wantLyricHold = line is not null || activity.Cue?.End is not null;
            _titleHold.SetTarget(wantLyricHold ? 1 : 0);
            if (!wantLyricHold && (_lyricText.Length > 0 || _lyricSlotFloor > 0 || LyricA.TextWidth > 0 || LyricB.TextWidth > 0))
                _lyricDirty = true;
        }
    }

    private void ApplyActivityArtwork(
        IslandActivity activity,
        IslandActivity? prevActivity,
        ImageSource? prevArtwork,
        bool contentChanged)
    {
        CompactGlyph.Text = activity.Glyph;
        ApplyCompactGlyphForeground(activity);

        var newArt = activity.Artwork;
        var noArt = newArt is null;
        var hasGlyph = !string.IsNullOrEmpty(activity.Glyph);
        var prevHasGlyph = prevActivity is not null && !string.IsNullOrEmpty(prevActivity.Glyph);
        var artworkChanged = !ReferenceEquals(prevArtwork, newArt);
        var shouldFadeArtwork = artworkChanged
            && newArt is not null
            && prevActivity is not null
            && !contentChanged
            && !_snapshotActive;

        CompactArt.Visibility = (noArt && !hasGlyph) ? Visibility.Collapsed : Visibility.Visible;
        ArtworkFallback.Text = activity.Glyph;
        ExpandedArt.Visibility = (noArt && !hasGlyph) ? Visibility.Collapsed : Visibility.Visible;

        if (shouldFadeArtwork)
        {
            if (prevArtwork is not null)
            {
                CompactArtworkPrev.Source = prevArtwork;
                CompactArtworkPrev.Opacity = 1;
                CompactArtworkPrev.Visibility = Visibility.Visible;
                ExpandedArtworkPrev.Source = prevArtwork;
                ExpandedArtworkPrev.Opacity = 1;
                ExpandedArtworkPrev.Visibility = Visibility.Visible;
                CompactGlyph.Visibility = Visibility.Collapsed;
                CompactArtBackdrop.Visibility = Visibility.Collapsed;
                ArtworkFallback.Visibility = Visibility.Collapsed;
            }
            else
            {
                CompactArtworkPrev.Source = null;
                CompactArtworkPrev.Visibility = Visibility.Collapsed;
                ExpandedArtworkPrev.Source = null;
                ExpandedArtworkPrev.Visibility = Visibility.Collapsed;
                CompactGlyph.Visibility = hasGlyph ? Visibility.Visible : Visibility.Collapsed;
                CompactGlyph.Opacity = 1;
                CompactArtBackdrop.Visibility = hasGlyph ? Visibility.Visible : Visibility.Collapsed;
                ArtworkFallback.Visibility = Visibility.Visible;
                ArtworkFallback.Opacity = 1;
            }

            CompactArtwork.Source = newArt;
            ExpandedArtwork.Source = newArt;
            _renderedArtwork = newArt;
            _artworkFadeActive = true;
            _artworkFade.SnapTo(0);
            _artworkFade.SetTarget(1);
            ApplyArtworkFadeVisuals();
        }
        else if (artworkChanged || _artworkFadeActive || prevActivity is null || prevHasGlyph != hasGlyph)
        {
            CompactArtwork.Source = newArt;
            ExpandedArtwork.Source = newArt;
            _renderedArtwork = newArt;
            EndArtworkFade(hasArtwork: !noArt, hasGlyph: hasGlyph);
        }
        else
        {
            var showGlyph = noArt && hasGlyph;
            CompactGlyph.Visibility = showGlyph ? Visibility.Visible : Visibility.Collapsed;
            CompactGlyph.Opacity = 1;
            CompactArtBackdrop.Visibility = showGlyph ? Visibility.Visible : Visibility.Collapsed;
            ArtworkFallback.Visibility = noArt ? Visibility.Visible : Visibility.Collapsed;
            ArtworkFallback.Opacity = 1;
        }
    }

    private void ApplyCompactGlyphForeground(IslandActivity? activity)
    {
        var isLight = _lightSurface.Current > 0.5;
        if (activity is not null
            && string.Equals(activity.ProviderId, Providers.AgyQuotaProvider.ProviderKey, StringComparison.Ordinal)
            && activity.AccentColor is { } glyphAccent)
        {
            var themed = isLight ? AdjustAccentForLightSurface(glyphAccent) : glyphAccent;
            if (_compactGlyphAccentBrush is null || _compactGlyphAccentColor != themed)
            {
                _compactGlyphAccentColor = themed;
                _compactGlyphAccentBrush = CreateFrozenBrush(0xFF, themed.R, themed.G, themed.B);
            }
            CompactGlyph.Foreground = _compactGlyphAccentBrush;
        }
        else
        {
            CompactGlyph.Foreground = isLight
                ? LerpFrozenBrush(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xD9, 0x1D, 0x1D, 0x1F), Math.Clamp(_lightSurface.Current, 0.0, 1.0))
                : DefaultCompactGlyphBrush;
        }
    }

    private void ApplyActivityProgressChartAndSpectrum(
        IslandActivity activity,
        IslandActivity? prevActivity,
        bool prevHadChart,
        bool contentChanged)
    {
        PlayPauseGlyph.Text = activity.IsPlaying ? "\uE769" : "\uE768";  // 暂停 / 播放
        UpdateTransportAndAudioOutputVisibility();
        UpdatePowerSaverVisuals();
        UpdateWeatherSettingsButtonVisuals();

        var hasProgress = activity.Progress is not null;
        ProgressArea.Visibility = hasProgress ? Visibility.Visible : Visibility.Collapsed;
        ProgressTrack.Visibility = hasProgress ? Visibility.Visible : Visibility.Collapsed;

        var isMediaProgress = hasProgress && string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal);
        MediaTimelineText.Visibility = Visibility.Collapsed;
        if (!isMediaProgress)
        {
            _progressHovering = false;
            if (_isMusicSeeking)
            {
                _isMusicSeeking = false;
                if (ProgressHitTarget.IsMouseCaptured)
                    ProgressHitTarget.ReleaseMouseCapture();
            }
            _musicSeekDragged = false;
            _musicSeekAnimating = false;
            _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
            _progressHoverSpring.SnapTo(0);
            _progressThumbSpring.SnapTo(0);
            _progressStretchSpring.SnapTo(0);
            MediaTimelineText.Opacity = 0;
            if (_lastMediaTimelineVisible || MediaTimelineLabels.Visibility != Visibility.Collapsed)
            {
                _lastMediaTimelineVisible = false;
                MediaTimelineLabels.Visibility = Visibility.Collapsed;
                _lastElapsedText = null;
                _lastRemainingText = null;
                _lastTipText = null;
            }
            ProgressGlow.Opacity = 0;
            ProgressHeadGlow.Opacity = 0;
        }
        UpdateProgressThumbTarget();

        var hasChart = activity.Chart is { Count: > 0 };
        ChartPanel.Visibility = hasChart ? Visibility.Visible : Visibility.Collapsed;

        if (hasChart)
        {
            var animateChart = !contentChanged
                && !_snapshotActive
                && prevActivity is not null
                && prevHadChart
                && string.Equals(prevActivity.ProviderId, activity.ProviderId, StringComparison.Ordinal)
                && string.Equals(prevActivity.Title, activity.Title, StringComparison.Ordinal);
            Chart.SetData(activity.Chart, activity.ChartFrom, activity.ChartTo, animate: animateChart);
            ChartCaption.Text = activity.ChartCaption ?? "";
            ChartCaption.Visibility = string.IsNullOrEmpty(activity.ChartCaption)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        else if (prevHadChart)
        {
            Chart.SetData(null, -1, -1, animate: false);
            ChartCaption.Text = "";
            ChartCaption.Visibility = Visibility.Collapsed;
        }
        else
        {
            ChartCaption.Text = "";
            ChartCaption.Visibility = Visibility.Collapsed;
        }

        var showSpectrum = ShowSpectrumFor(activity);
        Spectrum.Visibility = showSpectrum ? Visibility.Visible : Visibility.Collapsed;
        Spectrum.Width = SpectrumBars.WidthFor(AudioPulse.BandCount);
        if (showSpectrum)
        {
            Spectrum.SetAccent(ResolveSpectrumAccentForTheme(activity.AccentColor));
            if (_audio is not null) Spectrum.SetValues(_audio.Spectrum);
        }
    }

    private void ResetVisualsForEmptyActivity(bool prevHadChart, double ppd)
    {
        _expanded = false;
        _dotHoverEngaged = false;
        _dotCollapseStartedMs = null;
        _dotLeaveTimer.Stop();
        _lyricText = "";
        _lyricSub = null;
        _lyricSlotFloor = 0;
        _lyricOutStartOpacity = 1.0;
        _renderedArtwork = null;
        CompactArtwork.Source = null;
        ExpandedArtwork.Source = null;
        CompactRollingClock.Visibility = Visibility.Collapsed;
        CompactAgyMarquee.Visibility = Visibility.Collapsed;
        CompactAgyMarquee.Pause();
        CompactAgyMarquee.Text = string.Empty;
        CompactSubtitleMarquee.Visibility = Visibility.Collapsed;
        CompactSubtitleMarquee.Pause();
        CompactSubtitleMarquee.Text = string.Empty;
        CompactSubtitle.Visibility = Visibility.Collapsed;
        CompactSubtitle.Text = string.Empty;
        CompactTitle.Visibility = Visibility.Collapsed;
        ExpandedRollingClock.Visibility = Visibility.Collapsed;
        ExpandedTitle.Visibility = Visibility.Collapsed;
        ExpandedTitleMarquee.Visibility = Visibility.Collapsed;
        ExpandedTitleMarquee.Pause();
        ExpandedTitleMarquee.Text = string.Empty;
        ExpandedSubtitleMarquee.Visibility = Visibility.Collapsed;
        ExpandedSubtitleMarquee.Pause();
        ExpandedSubtitleMarquee.Text = string.Empty;
        BatteryAirPodsLinkMarquee.Pause();
        BatteryAirPodsLinkMarquee.Text = string.Empty;
        UpdateBatteryAirPodsLink(null);
        EndArtworkFade(hasArtwork: false, hasGlyph: false);
        if (prevHadChart) Chart.SetData(null, -1, -1, animate: false);
        ChartCaption.Text = "";
        ChartCaption.Visibility = Visibility.Collapsed;

        LyricA.SetText("", null, LyricFontSize, ppd);
        LyricB.SetText("", null, LyricFontSize, ppd);
        _titleHold.SetTarget(0);
        ProgressArea.Visibility = Visibility.Collapsed;
        ProgressTrack.Visibility = Visibility.Collapsed;
        MediaTimelineText.Visibility = Visibility.Collapsed;
        _progressHovering = false;
        _isMusicSeeking = false;
        _musicSeekDragged = false;
        _musicSeekAnimating = false;
        if (ProgressHitTarget.IsMouseCaptured)
            ProgressHitTarget.ReleaseMouseCapture();
        _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
        _progressHoverSpring.SnapTo(0);
        _progressThumbSpring.SnapTo(0);
        _progressStretchSpring.SnapTo(0);
        MediaTimelineLabels.Visibility = Visibility.Collapsed;
        _lastMediaTimelineVisible = false;
        _lastElapsedText = null;
        _lastRemainingText = null;
        _lastTipText = null;
        _lastGhostWidth = -1;
        ProgressGhost.Width = 0;
        ProgressGhost.Opacity = 0;
        ProgressTip.Opacity = 0;
        ProgressThumb.Opacity = 0;
        ProgressGlow.Opacity = 0;
        ProgressGlow.Width = 0;
        ProgressHeadGlow.Opacity = 0;
        ProgressHeadGlowShift.X = -9;
        ProgressThumbShift.X = -6;
        UpdateTransportAndAudioOutputVisibility();
        UpdatePowerSaverVisuals();
        UpdateWeatherSettingsButtonVisuals();
    }

    /// <summary>
    /// 把当前内容渲染成一张位图，作为交叉淡化的"旧的那一半"。
    /// 用快照而不是第二套控件树：常态零开销，代价只是切歌时一次约 1–3ms 的软件渲染。
    /// </summary>
    private void CaptureContentSnapshot()
    {
        // 中转卡、AirPods 或 AGY 额度卡片占着时绝不拍快照：快照拍的是"当前这一帧的内容"，
        // 这时候卡片里是独立视图 —— 一拍就会把卡片或空白糊到旧活动上，切换瞬间闪出重影。
        // 从工具栏点开列表时正好走这条路径：工具栏收起 → SetPeek(null) → 活动变化 → 快照。
        if (_welcomeActive || _updateBannerActive || _bootGreetingActive
            || _welcomeOpacity.Current > 0.01 || _updateBannerOpacity.Current > 0.01 || _bootGreetingOpacity.Current > 0.01
            || PluginCardOpen || _shelfMode is not null || _airpodsActive || IsAgyQuotaCardVisible || _agyQuotaOpacity.Current > 0.01 || IsRecentMediaCardVisible || _recentMediaOpacity.Current > 0.01) return;

        // 上一次转场还没结束就又切歌了，直接硬接下一次，不叠加快照
        if (_snapshotActive) return;

        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var pixelWidth = Math.Max(1, (int)Math.Ceiling(BodyCanvasWidth * dpi.DpiScaleX));
            var pixelHeight = Math.Max(1, (int)Math.Ceiling(Math.Max(BodyCanvasHeight, _canvasHeight) * dpi.DpiScaleY));
            var bitmap = new RenderTargetBitmap(
                pixelWidth,
                pixelHeight,
                96 * dpi.DpiScaleX,
                96 * dpi.DpiScaleY,
                PixelFormats.Pbgra32);

            bitmap.Render(ContentLayers);
            bitmap.Freeze();

            TransitionLayer.Source = bitmap;
            TransitionLayer.Visibility = Visibility.Visible;
            _snapshotGeneration = _contentSwapGeneration;
            _snapshotActive = true;
        }
        catch (Exception ex)
        {
            // 快照失败就退化成硬切，不能因为转场把内容更新弄丢
            System.Diagnostics.Debug.WriteLine($"[island] 内容快照失败: {ex.Message}");
            _snapshotActive = false;
        }
    }

    /// <summary>
    /// 把交叉淡化的当前进度铺到两层上：旧快照淡出并上移，新内容淡入并从下方就位。
    ///
    /// 两条曲线的重叠窗口是调出来的，两个方向都会翻车：
    ///
    /// - **重叠太宽**（最初：旧的 ×1.5 快退、新的延后 0.25，窗口 [0.25, 1]）：
    ///   中途两层各有五成不透明度、位置又只差 7px，糊成一团重影。
    /// - **重叠太窄**（[0.45, 0.55]，两层透明度都不到 0.12）：重影是没了，
    ///   但中点岛体几乎全空 —— 空档本身就是一次闪。
    ///
    /// 落在 [0.32, 0.68]：中点两层各约 0.4，**位置相距约 18px**（近一行的高度），
    /// 靠错位而不是靠"不同时出现"来避免糊；同时任何时刻都至少有一层在 0.3 以上，
    /// 不会出现空档。<see cref="SwapShift"/> 是这个平衡的前提，调小了就只能退回窄窗口。
    ///
    /// 单独成方法是因为它有两个调用点：每帧的 ApplyVisuals，
    /// 以及转场刚起步时的 SetActivity —— 后者不能等下一帧，否则会闪一帧重影。
    /// </summary>
    private void ApplyContentSwap()
    {
        if (_snapshotGeneration != _contentSwapGeneration)
        {
            // 快照属于更早的一代内容：立即撤掉，新内容直接满显
            EndContentTransition();
            return;
        }

        var swap = Math.Clamp(_contentSwap.Current, 0, 1);
        var fadeOut = Math.Clamp((0.68 - swap) / 0.45, 0, 1);
        var fadeIn = Math.Clamp((swap - 0.32) / 0.55, 0, 1);

        TransitionLayer.Opacity = fadeOut;
        TransitionShift.Y = (1 - fadeOut) * -SwapShift;
        ContentLayers.Opacity = fadeIn;
        ContentLayersShift.Y = (1 - fadeIn) * SwapShift;
    }

    private void EndContentTransition()
    {
        _snapshotActive = false;
        _snapshotGeneration = -1;
        TransitionLayer.Visibility = Visibility.Collapsed;
        TransitionLayer.Source = null;
        TransitionLayer.Opacity = 1;
        TransitionShift.Y = 0;
        ContentLayers.Opacity = 1;
        ContentLayersShift.Y = 0;
    }

    private void ApplyArtworkFadeVisuals()
    {
        var op = Math.Clamp(_artworkFade.Current, 0.0, 1.0);
        CompactArtwork.Opacity = op;
        ExpandedArtwork.Opacity = op;

        if (CompactGlyph.Visibility == Visibility.Visible)
            CompactGlyph.Opacity = 1.0 - op;
        if (ArtworkFallback.Visibility == Visibility.Visible)
            ArtworkFallback.Opacity = 1.0 - op;
    }

    private void EndArtworkFade(bool hasArtwork, bool hasGlyph)
    {
        _artworkFadeActive = false;
        _artworkFade.SnapTo(1);
        CompactArtworkPrev.Visibility = Visibility.Collapsed;
        CompactArtworkPrev.Source = null;
        CompactArtworkPrev.Opacity = 0;
        ExpandedArtworkPrev.Visibility = Visibility.Collapsed;
        ExpandedArtworkPrev.Source = null;
        ExpandedArtworkPrev.Opacity = 0;

        CompactArtwork.Opacity = 1;
        ExpandedArtwork.Opacity = 1;
        CompactGlyph.Opacity = 1;
        ArtworkFallback.Opacity = 1;

        CompactGlyph.Visibility = (!hasArtwork && hasGlyph) ? Visibility.Visible : Visibility.Collapsed;
        CompactArtBackdrop.Visibility = (!hasArtwork && hasGlyph) ? Visibility.Visible : Visibility.Collapsed;
        ArtworkFallback.Visibility = !hasArtwork ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 歌词的两级动画：外层是「歌名组 ↔ 歌词组」的让位，内层是歌词自己的逐句换行。
    ///
    /// 逐句换行的四个量（位移 / 缩放 / 透明度 / 模糊）全部由同一个弹簧
    /// <see cref="_lyricSwap"/> 驱动，但**各自取不同的映射**：
    ///
    /// - 位移与缩放用弹簧的**原始值**（可以 &gt;1），过冲因此真的表现出来；
    /// - 透明度用 clamp 后的值，且分母不同（进场 0.7、退场 0.55）——
    ///   退场淡得更快，两句才不会在中途一起半亮地糊成一团；
    /// - 模糊只在 raw &lt; 1 的区间有值，过冲段已经是清晰的了。
    ///
    /// 退场向上 13px、进场从下方 7px 上来，两句最远相距 20px（约一行高度）。
    /// 这个"靠错开而不是靠不重叠"的做法是从切歌转场那次学到的：
    /// 一味压窄重叠窗口会换来一段两层都近乎透明的空档，而空档本身就是一次闪。
    /// </summary>
    /// <summary>正在进场（当前显示）的歌词层。</summary>
    private LyricLayer LyricIn => _lyricUseB ? LyricB : LyricA;

    /// <summary>正在退场的歌词层。</summary>
    private LyricLayer LyricOut => _lyricUseB ? LyricA : LyricB;

    /// <summary>收起态紧凑胶囊的歌词视图当前是否真正处于前台可见态（未展开、未收成灵动点、未进入间奏玫瑰窗、未被任意覆盖层遮挡）。</summary>
    private bool IsCompactLyricViewActive =>
        !_welcomeActive
        && !_updateBannerActive
        && !_bootGreetingActive
        && !IsArtistIntroActive
        && _shelfMode is null
        && !_airpodsActive
        && !IsAgyQuotaCardVisible
        && !IsRecentMediaCardVisible
        && _roseMix.Current < 0.5
        && _roseMix.Target < 0.5
        && ComputeState() == IslandVisualState.Pill;

    /// <summary>纯判据：紧凑胶囊长歌词是否应当继续占用渲染循环执行跑马灯滚动。</summary>
    internal static bool ShouldScrollCompactLyric(
        double titleHoldCurrent,
        bool isPlaying,
        bool lyricOverflows,
        double compactOpacityCurrent,
        bool isCompactPillActive) =>
        isCompactPillActive
        && compactOpacityCurrent > 0.01
        && titleHoldCurrent > 0.05
        && isPlaying
        && lyricOverflows;

    /// <summary>纯判据：快速连切歌词时，计算即将退场层的起始透明度（沿用当前动画透明度，避免半透明直接闪回 1.0）。</summary>
    internal static double ComputeLyricOutStartOpacity(string previousLyricText, double currentSwapProgress)
    {
        if (string.IsNullOrEmpty(previousLyricText)) return 0.0;
        if (!double.IsFinite(currentSwapProgress)) return 1.0;
        return Math.Clamp(currentSwapProgress, 0.0, 1.0);
    }

    /// <summary>当前是否有可见歌词正在进行横向跑马灯滚动。</summary>
    private bool IsLyricScrolling => ShouldScrollCompactLyric(
        _titleHold.Current,
        _activity?.IsPlaying ?? false,
        LyricIn.IsScrolling,
        _compactOpacity.Current,
        IsCompactLyricViewActive);

    internal bool IsLyricScrollingForTest => IsLyricScrolling;
    internal double LyricInOpacityForTest => LyricIn.Opacity;
    internal double LyricOutOpacityForTest => LyricOut.Opacity;
    internal double CompactTextSlotWidthForTest => CompactTextSlot.Width;
    internal double LyricMaxTextWidthForTest => LyricIn.MaxTextWidth;

    private void StepLyricScroll(double dt)
    {
        if (IsLyricScrolling && !_kineticActive)
        {
            LyricIn.AdvanceScroll(dt);
        }
    }

    private void ApplyLyricVisuals()
    {
        if (_kineticActive)
        {
            TitleGroup.Opacity = 0;
            LyricGroup.Opacity = 0;
            LyricA.SetBlur(0);
            LyricB.SetBlur(0);
            return;
        }

        var hold = Math.Clamp(_titleHold.Current, 0, 1);
        TitleGroup.Opacity = 1 - hold;
        LyricGroup.Opacity = hold;

        // 歌词整组不可见时不必算逐句动画，顺手把模糊归零 ——
        // 留着的话下次歌词回来时会先闪一帧上次残留的模糊；若目标也是归回歌名（非玫瑰窗），同步清掉旧句避免空窗返回后闪回
        if (hold <= 0.001)
        {
            LyricA.SetBlur(0);
            LyricB.SetBlur(0);
            if (_titleHold.Target < 0.5 && _activity?.Cue?.End is null
                && (_lyricText.Length > 0 || _lyricSlotFloor > 0
                    || LyricA.TextWidth > 0 || LyricB.TextWidth > 0
                    || LyricA.RepeatCount > 1 || LyricB.RepeatCount > 1))
            {
                ResetLyricsForActivityChange(GetPixelsPerDip());
                LyricA.Opacity = 0;
                LyricB.Opacity = 0;
                _lyricSwap.SnapTo(1);
            }
            return;
        }

        var raw = _lyricSwap.Current;          // 可 >1：过冲留给位移
        var t = Math.Clamp(raw, 0, 1);

        var inIsB = _lyricUseB;
        var inLayer = inIsB ? LyricB : LyricA;
        var outLayer = inIsB ? LyricA : LyricB;

        // 进场：从下方 10px 上来、由糊转清、线性淡入。
        // 位移用 raw 而不是 t —— 过冲（约 9%）让它掠过终点约 0.9px 再落回，
        // 那一下"顶"是全部的弹性感来源；透明度与模糊用 clamp 后的值，
        // 冲过头再退回来会是肉眼可见的闪。
        // SHIMA_SKIP=blur 只摘模糊、位移与透明度照旧 —— 这是唯一能单独量出
        // 「模糊值不值这个钱」的办法：三个量同时在跑，光看总 CPU 分不出是谁花的
        var sigma = Skip("blur") ? 0 : LyricBlurSigma;

        inLayer.Opacity = t;
        (inIsB ? LyricBShift : LyricAShift).Y = (1 - raw) * LyricShift;
        inLayer.SetBlur((1 - t) * sigma);

        // 退场：向上飘 10px、越飘越糊、线性淡出。
        // 与进场**严格互补**，不错峰 —— 两层是同一位置的连续歌词，
        // 靠"一个在糊掉、一个在变清"就足以区分。
        // 快速连切时从上一句的当前透明度继续淡出，不先跳回 1.0 闪一下。
        var outAlpha = _lyricOutStartOpacity * (1 - t);
        outLayer.Opacity = outAlpha;
        (inIsB ? LyricAShift : LyricBShift).Y = -t * LyricShift;

        // 淡尽后把 sigma 也归零。LyricLayer 的 OnRender 已经会在整层透明时短路，
        // 所以这不是为了省开销，是为了**探针读数不骗人** ——
        // 停在 @6.0 会让人以为动画还没走完，而那时它早已一片都不画了
        outLayer.SetBlur(outAlpha <= 0.004 ? 0 : t * sigma);
    }

    /// <summary>
    /// 旧句淡尽之后，把**岛体**宽度从 <c>max(旧句, 新句)</c> 收到新句的实际长度。
    ///
    /// 这就是"旧句长、新句短"时看到的两段式收窄：先等旧句淡完（宽度不动），再收拢。
    /// 反过来立刻收窄的话，还在场上的旧句两端会被正在收拢的岛体裁掉。
    /// 只动岛体目标宽度，内容布局全程不变（文本槽宽度恒定、两侧靠 Transform 定位）。
    /// </summary>
    private void ReleaseSlotFloor()
    {
        _lyricSlotFloor = 0;

        if (_activity is null) return;

        // 此刻显示的是歌词还是歌名，看让位弹簧的目标而不是当前值 ——
        // 当前值可能还在路上，而目标才是"该显示谁"的结论
        var line = _titleHold.Target > 0.5 && _lyricText.Length > 0 ? _lyricText : null;

        _pillWidth = MeasurePillWidth(_activity, line, line is null ? null : _lyricSub);
        ApplyState(animate: true);
    }

    /// <summary>胶囊测宽、文本定位及歌词裁切共用同一对边距。</summary>
    private (double Left, double Right) CompactSides(IslandActivity activity)
    {
        // 与 CompactArt 的可见条件一致。静音时频谱仍显示圆点，保留原来的占宽。
        var hasIcon = activity.Artwork is not null || !string.IsNullOrEmpty(activity.Glyph);
        var hasSpectrum = ShowSpectrumFor(activity);
        var left = hasIcon ? CompactPadLeft + CompactArtSize : 0;
        var right = hasSpectrum ? CompactPadRight + SpectrumBars.WidthFor(AudioPulse.BandCount) : 0;

        // 固定图标和频谱，在两者内缘（缺席时取胶囊边缘）之间均分原有留白。
        // 两侧之和不变，短标题、长标题和歌词都沿用同一个中心。
        var gap = ((hasIcon ? CompactGap : CompactPadLeft)
                 + (hasSpectrum ? SpectrumGap : CompactPadRight)) / 2;
        return (left + gap, right + gap);
    }

    /// <summary>根据文本宽度和两侧固定占宽计算收起态胶囊宽度。</summary>
    private double MeasurePillWidth(IslandActivity activity, string? line, string? sub, double? pixelsPerDip = null)
    {
        var ppd = pixelsPerDip ?? VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var textWidth = MeasureTextSlot(activity, line, sub, ppd);

        var (left, right) = CompactSides(activity);
        return Math.Clamp(Math.Ceiling(left + textWidth + right), PillMinWidth, PillMaxWidth);
    }

    /// <summary>
    /// 按胶囊有效宽度上限与左右固定边距计算收起态文本/歌词槽宽度：
    /// 右侧宽横幅把主胶囊钳窄时，按实际可用宽度同步收缩文本与歌词槽，防止长歌词越界压到封面或频谱。
    /// </summary>
    internal static double ComputeCompactTextSlotWidth(
        double effectivePillCapWidth,
        double leftInset,
        double rightInset,
        double maxSlotWidth = LyricMaxWidth)
    {
        var cap = double.IsFinite(effectivePillCapWidth) && effectivePillCapWidth > 0
            ? effectivePillCapWidth
            : PillMaxWidth;
        var left = double.IsFinite(leftInset) && leftInset > 0 ? leftInset : 0.0;
        var right = double.IsFinite(rightInset) && rightInset > 0 ? rightInset : 0.0;
        var maxSlot = double.IsFinite(maxSlotWidth) && maxSlotWidth > 0 ? maxSlotWidth : LyricMaxWidth;
        var available = Math.Floor(cap - left - right);
        return Math.Clamp(available, 60.0, maxSlot);
    }

    private void UpdateCompactTextSlotWidth(double slotWidth)
    {
        if (Math.Abs(slotWidth - _compactTextSlotWidth) <= 0.5) return;
        _compactTextSlotWidth = slotWidth;
        CompactTextSlot.Width = slotWidth;
        LyricA.MaxTextWidth = slotWidth;
        LyricB.MaxTextWidth = slotWidth;
        LyricEcho.MaxTextWidth = slotWidth;
        LyricA.RefreshBrushes();
        LyricB.RefreshBrushes();
        LyricEcho.RefreshBrushes();
        if (_kineticActive)
            FinishKineticTitleToLyric();
        if (_activity is { } act)
        {
            var ppd = GetPixelsPerDip();
            UpdateCompactTitleMaxWidth(act, ppd);
            UpdateCompactSubtitleDisplay(act, ppd);
        }
    }

    private double ComputeCompactSubtitleBudget(IslandActivity activity, double pixelsPerDip)
    {
        var isAgy = string.Equals(activity.ProviderId, Providers.AgyQuotaProvider.ProviderKey, StringComparison.Ordinal);
        if (isAgy) return Math.Min(CompactSubtitleMaxWidth, Math.Max(80.0, _compactTextSlotWidth - 60.0));

        var titleW = MeasureText(activity.Title, 15, FontWeights.Medium, pixelsPerDip);
        var minSubFloor = Math.Min(120.0, Math.Max(60.0, _compactTextSlotWidth * 0.45));
        var remain = _compactTextSlotWidth - Math.Min(titleW, Math.Max(60.0, _compactTextSlotWidth - 130)) - CompactSubGap;
        return Math.Min(CompactSubtitleMaxWidth, Math.Max(minSubFloor, remain));
    }

    private void UpdateCompactTitleMaxWidth(IslandActivity activity, double pixelsPerDip)
    {
        var subBudget = ComputeCompactSubtitleBudget(activity, pixelsPerDip);
        var subtitleTake = string.IsNullOrEmpty(activity.Subtitle)
            ? 0
            : CompactSubGap + Math.Min(subBudget, MeasureText(
                activity.Subtitle, 12, FontWeights.Normal, pixelsPerDip));

        var slotRemain = Math.Max(60, _compactTextSlotWidth - subtitleTake);
        CompactTitle.MaxWidth = slotRemain + 2;
        CompactAgyMarquee.MaxWidth = slotRemain;
    }

    private void UpdateCompactSubtitleDisplay(IslandActivity activity, double pixelsPerDip)
    {
        var subtitle = activity.Subtitle;
        CompactSubtitle.Visibility = Visibility.Collapsed;

        if (string.IsNullOrEmpty(subtitle))
        {
            CompactSubtitleMarquee.Visibility = Visibility.Collapsed;
            CompactSubtitleMarquee.Text = string.Empty;
            CompactSubtitleMarquee.Pause();
            return;
        }

        var subBudget = ComputeCompactSubtitleBudget(activity, pixelsPerDip);
        CompactSubtitle.MaxWidth = subBudget;
        CompactSubtitleMarquee.MaxWidth = subBudget;

        if (!string.Equals(CompactSubtitleMarquee.Text, subtitle, StringComparison.Ordinal))
            CompactSubtitleMarquee.Text = subtitle;
        CompactSubtitleMarquee.Visibility = Visibility.Visible;
    }

    private void UpdateExpandedMarqueeBudgets(IslandActivity activity)
    {
        var hasArt = activity.Artwork is not null || !string.IsNullOrEmpty(activity.Glyph);
        var media = string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal);
        var hasEmblem = media && (IsRrharilShowTrack(activity) || ResolveArtistIntroKind(activity.Title, activity.Subtitle) != ArtistIntroKind.None);
        var emblemReserve = hasEmblem ? ExpandedArtistEmblemView.ReservedHeaderWidth : 0.0;
        var rightBudget = Math.Max(120.0, _expandedWidth - (ExpandedPad * 2.0) - (hasArt ? ExpandedArtSize + ExpandedGap : 0) - emblemReserve);
        ExpandedTitleMarquee.MaxWidth = rightBudget;
        ExpandedTitle.MaxWidth = rightBudget;
        ExpandedTitle.Width = media ? rightBudget : double.NaN;
        ExpandedSubtitle.MaxWidth = rightBudget;
        ExpandedSubtitleMarquee.MaxWidth = rightBudget;
    }

    /// <summary>
    /// 文本槽该有多宽 —— 歌词模式下**只按当前这句歌词算**，否则按「歌名 + 艺人」算。
    ///
    /// 歌词一句长一句短，所以胶囊会跟着逐句伸缩。这是刻意的：宽度跟着内容走
    /// 才有"流体"的意思。之所以不难看，是因为宽度走的是 <see cref="_width"/> 弹簧，
    /// 而新句是在岛体张开的过程中淡入的 —— 连拍看得到短句换长句时新句左右两端
    /// 确实被还没张开的岛体裁掉一点，但那一帧它的不透明度只有 0.3 上下，
    /// 淡到基本看不出来。不是"没有中间态"，是中间态恰好落在最淡的时候。
    ///
    /// 上一版给歌词留的是固定预算（190px，整首歌宽度不变）。那样确实稳，
    /// 但胶囊与歌词长度完全脱钩，短句时右边空一大块，长句又被截断。
    /// </summary>
    /// <param name="line">
    /// 此刻**实际显示**的那句歌词（已 trim），null 表示回落到歌名。
    /// 显式传入而不是从 <paramref name="activity"/> 里取：压测节拍器会替换掉歌词，
    /// 两处各自判断的话宽度就和屏上的字对不上了。
    /// </param>
    /// <param name="sub">
    /// 第二行（译文），null 表示单行。同样显式传入，理由与 <paramref name="line"/> 相同。
    /// </param>
    private double MeasureTextSlot(IslandActivity activity, string? line, string? sub, double pixelsPerDip)
    {
        if (activity.IsInstrumental)
            return InstrumentalPrism.PreferredSlotWidth(Loc.Current == UiLanguage.Zh, pixelsPerDip);

        if (line is not null)
        {
            var lyricWidth = MeasureText(line, LyricFontSize, FontWeights.Normal, pixelsPerDip);
            if (LyricIn.RepeatCount > 1) lyricWidth = Math.Max(lyricWidth, LyricIn.BadgedWidth);

            // 译文常常比原文长（英译中尤其），只按原文算的话译文会溢出岛体两端被裁掉。
            // 字号要带上 LyricSubScale —— 渲染层就是按这个比例排第二行的
            if (sub is not null)
            {
                lyricWidth = Math.Max(lyricWidth, MeasureText(
                    sub, LyricFontSize * LyricSubScale, FontWeights.Normal, pixelsPerDip));
            }

            // 下限是上一句的宽度，直到它飘走为止（见 _lyricSlotFloor）
            return Math.Max(_lyricSlotFloor, Math.Min(LyricMaxWidth, lyricWidth));
        }

        var width = MeasureText(activity.Title, 15, FontWeights.Medium, pixelsPerDip);

        if (!string.IsNullOrEmpty(activity.Subtitle))
        {
            // 要按**截断后**的宽度算：CompactSubtitle 在 XAML 里有 MaxWidth=240，
            // 量未截断的宽度会把胶囊撑得比内容宽 —— 剪贴板预览最长 28 字，
            // 12px 下约 336px，右边就白空出 96px。
            // 又一次"量的模型和画的模型不一致"，和图标重叠那次同一个病根。
            width += CompactSubGap + Math.Min(
                CompactSubtitleMaxWidth,
                MeasureText(activity.Subtitle, 12, FontWeights.Normal, pixelsPerDip));
        }

        // 和歌词那一路一样要有上限。歌词有 LyricMaxWidth 兜着，歌名以前没有 ——
        // 超长曲名会把 total 顶过 PillMaxWidth，胶囊被钳住而文本照旧按原宽居中，
        // 于是又从左边压进图标里（和预警那个 bug 同一个病，只是触发条件更少见）。
        // 上限取文本槽自己的宽度：再宽也放不下，CompactTitle 会截成省略号。
        return Math.Min(TextSlotWidth, width);
    }

    /// <summary>
    /// 文本槽的宽度，与 XAML 里 <c>CompactTextSlot</c> 的 Width 一致。
    /// 超过它的文本无论如何都会被截，所以宽度计算也不该按超出的部分去撑胶囊。
    /// </summary>
    private const double TextSlotWidth = 340;

    /// <summary>副标题的宽度上限，与 XAML 里 <c>CompactSubtitle</c> / <c>CompactSubtitleMarquee</c> 的 MaxWidth 一致。</summary>
    private const double CompactSubtitleMaxWidth = 200;

    /// <summary>只有能播放的媒体活动才配频谱条；时钟之类的没有意义。</summary>
    private bool ShowSpectrumFor(IslandActivity activity) =>
        activity.HasTransportControls && _audio is { IsAvailable: true };

    private bool? _expandedMediaLayout;
    private bool? _expandedMediaHasProgress;

    /// <summary>
    /// 切换音乐与非音乐展开卡的排版参数，保持左侧 88×88 大封面与静态双栏结构，全程不拆装可视树。
    /// </summary>
    private void ConfigureExpandedMediaLayout(IslandActivity activity)
    {
        var media = string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal);
        var tip = media ? activity.Title : null;
        if (!Equals(ExpandedTitle.ToolTip, tip))
            ExpandedTitle.ToolTip = tip;

        if (_expandedMediaLayout != media)
        {
            _expandedMediaLayout = media;
            _expandedMediaHasProgress = null;

            ExpandedSubtitleRow.Margin = new Thickness(0, media ? 4 : 3, 0, 0);
            ExpandedSubtitle.FontSize = 12;
            ExpandedSubtitle.LineHeight = media ? 16 : double.NaN;
            ExpandedSubtitle.LineStackingStrategy = media
                ? LineStackingStrategy.BlockLineHeight
                : LineStackingStrategy.MaxHeight;

            ProgressArea.Margin = media ? new Thickness(0, 12, 0, 0) : new Thickness(0, 6, 0, 0);
            ProgressHitTarget.Height = media ? 20 : 15;
            ProgressVisualLayer.Height = media ? 12 : 15;
            ProgressVisualLayer.VerticalAlignment = media
                ? VerticalAlignment.Bottom
                : VerticalAlignment.Center;

            var trackHeight = media ? 4.0 : 3.0;
            var radius = new CornerRadius(trackHeight / 2);
            ProgressTrack.Height = trackHeight;
            ProgressTrack.CornerRadius = radius;
            ProgressFill.CornerRadius = radius;
            ProgressGhost.CornerRadius = radius;

            if (!media)
            {
                MediaControlsRow.Margin = new Thickness(0);
                ExpandedActionsRow.HorizontalAlignment = HorizontalAlignment.Left;
                TransportPanel.Margin = new Thickness(0, 12, 0, 0);
            }
        }

        if (media)
        {
            var hasProgress = activity.Progress is not null;
            if (_expandedMediaHasProgress != hasProgress)
            {
                _expandedMediaHasProgress = hasProgress;
                MediaControlsRow.Margin = new Thickness(0, hasProgress ? 4 : 12, 0, 0);
                TransportPanel.Margin = new Thickness(0);
            }
        }
    }

    /// <summary>音乐按两行标题自适应 [420, 480]（左 88×88 大封面 + 右信息/进度/控制区），其余卡片沿用原宽度策略。</summary>
    private double MeasureExpandedWidth(IslandActivity activity, double? pixelsPerDip = null)
    {
        if (activity.ProviderId == "clock") return 380;
        var ppd = pixelsPerDip ?? VisualTreeHelper.GetDpi(this).PixelsPerDip;

        if (string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal))
        {
            var titleSingle = MeasureText(activity.Title, 15, FontWeights.SemiBold, ppd);
            var subSingle = MeasureText(activity.Subtitle ?? "", 12, FontWeights.Normal, ppd);
            var rightNeeded = Math.Max(subSingle, Math.Ceiling(titleSingle * 0.54));
            var mediaTotal = ExpandedPad + ExpandedArtSize + ExpandedGap + rightNeeded + ExpandedPad;
            return Math.Clamp(Math.Ceiling(mediaTotal), MediaExpandedMinWidth, MediaExpandedMaxWidth);
        }

        var textWidth = Math.Max(
            MeasureText(activity.Title, 17, FontWeights.SemiBold, ppd),
            MeasureText(activity.Subtitle ?? "", 12, FontWeights.Normal, ppd));

        if (string.Equals(activity.ProviderId, "power", StringComparison.Ordinal))
        {
            textWidth = Math.Max(textWidth, 180);
            if (!string.IsNullOrEmpty(activity.Subtitle) && activity.Subtitle.Contains(':'))
                textWidth += 22;
        }

        if (Providers.WeatherProvider.IsSettingsPromptActivity(activity))
            textWidth = Math.Max(textWidth, 250);

        var total = ExpandedPad + ExpandedArtSize + ExpandedGap + textWidth + ExpandedPad;
        return Math.Clamp(Math.Ceiling(total), ExpandedMinWidth, ExpandedMaxWidth);
    }

    internal static FontFamily ResolveUiFont() =>
        (Application.Current?.TryFindResource("UiFont") as FontFamily)
        ?? new FontFamily("Microsoft YaHei UI, Segoe UI");

    internal static FontFamily ResolveIconFont() =>
        (Application.Current?.TryFindResource("IconFont") as FontFamily)
        ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

    private static FontFamily UiFontFamily => ResolveUiFont();

    /// <summary>
    /// 文本的排版宽度，**向上取整并留 1px 余量**。
    ///
    /// 余量不是"保险起见"：返回值被直接当作容器宽度用，而窗口开了
    /// <c>UseLayoutRounding</c>，布局尺寸会舍入到整像素。容器宽度恰好等于
    /// 文本宽度时（266.4 → 266），被舍掉的那点亚像素就足以触发 TextBlock 的
    /// TextTrimming —— 表现是一句明明放得下的歌词末尾莫名变成省略号，
    /// 而探针里的宽度数字看起来完全正确，从数字上根本查不出来。
    /// </summary>
    private static double MeasureText(string text, double fontSize, FontWeight weight, double pixelsPerDip)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(UiFontFamily, FontStyles.Normal, weight, FontStretches.Normal),
            fontSize,
            Brushes.White,
            pixelsPerDip);

        return Math.Ceiling(formatted.WidthIncludingTrailingWhitespace) + 1;
    }

    private static ProgressActivityIdentity BuildProgressActivityIdentity(IslandActivity activity) =>
        new(
            activity.ProviderId,
            activity.Id,
            string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal) ? activity.Title : string.Empty,
            string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal) ? (activity.Subtitle ?? string.Empty) : string.Empty);

    /// <summary>
    /// 纯判据：两个进度/拖动目标是否属于同一首歌或同一活动。
    /// 播放器常先上报歌名、拖动进度条中途才补上艺人名：只要 ProviderId / ActivityId / Title 一致，
    /// 艺人从空补全（或一方为空）视为同一曲目，不打断正在进行的拖动；只有换歌或非空艺人冲突时才判为切换。
    /// </summary>
    internal static bool IsSameTrackIdentity(
        string prevProviderId,
        string prevActivityId,
        string prevTitle,
        string prevSubtitle,
        string nextProviderId,
        string nextActivityId,
        string nextTitle,
        string nextSubtitle)
    {
        if (!string.Equals(prevProviderId, nextProviderId, StringComparison.Ordinal)
            || !string.Equals(prevActivityId, nextActivityId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(prevProviderId, MediaViewId, StringComparison.Ordinal))
            return true;

        if (!string.Equals(prevTitle, nextTitle, StringComparison.Ordinal))
            return false;

        var ps = (prevSubtitle ?? string.Empty).Trim();
        var ns = (nextSubtitle ?? string.Empty).Trim();
        if (ps.Length == 0 || ns.Length == 0)
            return true;

        return string.Equals(ps, ns, StringComparison.Ordinal);
    }

    private static bool IsSameProgressActivity(ProgressActivityIdentity prev, ProgressActivityIdentity next)
        => IsSameTrackIdentity(
            prev.ProviderId, prev.ActivityId, prev.Title, prev.Subtitle,
            next.ProviderId, next.ActivityId, next.Title, next.Subtitle);

    private bool IsActiveMediaSeekableActivity =>
        string.Equals(_activity?.ProviderId, MediaViewId, StringComparison.Ordinal)
        && _activity?.Progress is not null;

    private Providers.MediaTimelineSnapshot GetActiveMediaTimeline() =>
        _timelineSnapshotOverrideForTest?.Invoke()
        ?? _mediaProvider?.GetTimelineSnapshot()
        ?? default;

    /// <summary>纯判据：500ms 进度定时器在当前可见态下是否需要刷新展开态进度条。</summary>
    internal static bool ShouldPollProgressTimer(
        bool expanded,
        double expandedOpacityCurrent,
        bool isMusicSeeking,
        bool isWeatherLoadingPeek) =>
        expanded || expandedOpacityCurrent > 0.01 || isMusicSeeking || isWeatherLoadingPeek;

    /// <summary>纯判据：天气加载占位态按显式截止时间每 2s 重刷一次，避免用定时器拍数计数。</summary>
    internal static bool ShouldRefreshWeatherLoading(
        long nowMs,
        ref long nextRefreshMs,
        long intervalMs = WeatherLoadingRefreshIntervalMs)
    {
        if (intervalMs <= 0) return false;
        if (nextRefreshMs <= 0)
        {
            nextRefreshMs = nowMs + intervalMs;
            return false;
        }
        if (nowMs < nextRefreshMs) return false;
        nextRefreshMs = nowMs + intervalMs;
        return true;
    }

    private bool IsWeatherLoadingPeekActive =>
        string.Equals(_peeking, "weather", StringComparison.Ordinal)
        && string.Equals(_activity?.Id, Providers.WeatherProvider.LoadingActivityId, StringComparison.Ordinal);

    internal bool IsProgressTimerRunningForTest => _progressTimer.IsEnabled;

    private void SyncProgressTimer()
    {
        if (_isClosed || _renderingSuspended || !IsLoaded)
        {
            _progressTimer.Stop();
            return;
        }

        if (ShouldPollProgressTimer(_expanded, _expandedOpacity.Current, _isMusicSeeking, IsWeatherLoadingPeekActive))
        {
            if (!_progressTimer.IsEnabled) _progressTimer.Start();
        }
        else
        {
            if (_progressTimer.IsEnabled) _progressTimer.Stop();
            _weatherLoadingNextRefreshMs = 0;
        }
    }

    private void OnProgressTimerTick()
    {
        if (_renderingSuspended)
        {
            _progressTimer.Stop();
            return;
        }

        if (!ShouldPollProgressTimer(_expanded, _expandedOpacity.Current, _isMusicSeeking, IsWeatherLoadingPeekActive))
        {
            SyncProgressTimer();
            return;
        }

        RefreshProgress();

        // 音乐刚开始播放、滚屏歌词或 AGY 开始运行时渲染循环可能已停掉，这里把它唤起来
        if (!_renderHooked && (IsPulsing || IsAgyAnimating || IsAgyTaskSheenAnimating || IsLyricScrolling || LyricFxMoving)) HookRender();
    }

    private void RefreshProgress(bool syncSplitSpinner = true)
    {
        if (_isMusicSeeking && !IsCurrentSeekTarget(_musicSeekTarget))
        {
            CancelMusicSeek();
            return;
        }
        var current = _scheduler?.Peek() ?? _activity;
        var progress = current?.Progress;
        if (current is not null
            && string.Equals(current.ProviderId, MediaViewId, StringComparison.Ordinal)
            && progress is not null)
        {
            var timeline = GetActiveMediaTimeline();
            if (timeline.Duration > TimeSpan.Zero)
                progress = Math.Clamp(timeline.Position.TotalSeconds / timeline.Duration.TotalSeconds, 0.0, 1.0);
        }

        // 天气处于加载占位态时，按显式 2 秒截止时间重刷一次钉住视图，一旦预报或未配置提示就绪立刻切换
        if (syncSplitSpinner && IsWeatherLoadingPeekActive)
        {
            if (ShouldRefreshWeatherLoading(Environment.TickCount64, ref _weatherLoadingNextRefreshMs))
            {
                RefreshPinnedWeatherPeek();
            }
        }
        else if (syncSplitSpinner)
        {
            _weatherLoadingNextRefreshMs = 0;
        }

        if (current is null || progress is not { } rawProgress)
        {
            _hasProgressValue = false;
            _progressActivityIdentity = null;
            _musicSeekDragged = false;
            _musicSeekAnimating = false;
            _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
            _progressSpring.SnapTo(0);
            _progressDirty = false;
            if (Math.Abs(_lastAppliedProgressWidth) > 0.001 || Math.Abs(ProgressFill.Width) > 0.001)
            {
                ProgressFill.Width = 0;
                ProgressGlow.Width = 0;
                ProgressHeadGlowShift.X = -9;
                _lastAppliedProgressWidth = 0;
            }
            if (ProgressGlow.Opacity != 0) ProgressGlow.Opacity = 0;
            if (ProgressHeadGlow.Opacity != 0) ProgressHeadGlow.Opacity = 0;
        }
        else if (!_isMusicSeeking)
        {
            var clamped = double.IsFinite(rawProgress) ? Math.Clamp(rawProgress, 0.0, 1.0) : 0.0;
            var identity = BuildProgressActivityIdentity(current);
            var sameActivity = _hasProgressValue
                && _progressActivityIdentity is { } prevId
                && IsSameProgressActivity(prevId, identity);
            _progressActivityIdentity = identity;
            _hasProgressValue = true;

            var expandedVisible = _expandedOpacity.Current > 0.01 || _expandedOpacity.Target > 0.01;
            if (!sameActivity || !expandedVisible)
            {
                // 跨活动切换 / 从无到有 / 卡片未展开时立即就位，无无效动画开销
                _musicSeekAnimating = false;
                _musicSeekDragged = false;
                _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
                _progressSpring.SnapTo(clamped);
                _progressDirty = false;
                ApplyProgressVisual();
            }
            else if (_musicSeekAnimating && !_progressSpring.IsAtRest)
            {
                // 点击/松手弹簧滑行期不打断、不二次触发滑动
                ApplyProgressVisual();
            }
            else
            {
                if (_musicSeekAnimating)
                {
                    _musicSeekAnimating = false;
                    _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
                }

                var isMedia = string.Equals(current.ProviderId, MediaViewId, StringComparison.Ordinal);
                if (isMedia && Math.Abs(clamped - _progressSpring.Current) < MediaNormalTickSnapThreshold)
                {
                    // 正常 500ms 播放步进与松手后回传的微差直接就位，零延迟且停稳 0 CPU
                    _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
                    _progressSpring.SnapTo(clamped);
                    _progressDirty = false;
                    ApplyProgressVisual();
                }
                else if (Math.Abs(clamped - _progressSpring.Target) > 1e-5)
                {
                    // 大跨度进度更新 / 电量百分比变化：平滑滑移
                    _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
                    _progressSpring.SetTarget(clamped);
                    _progressDirty = true;
                    ApplyProgressVisual();
                    HookRender();
                }
                else
                {
                    ApplyProgressVisual();
                }
            }
        }
        else
        {
            ApplyProgressVisual();
        }

        if (syncSplitSpinner && !_inApplyState)
            SyncAgySplitSpinnerState();

#if DEBUG
        UpdateDebugProbe(_width.Current, _height.Current, _radius.Current);
#endif
    }

    private void UpdateProgressTrackClip()
    {
        var w = ProgressTrack.ActualWidth;
        var h = ProgressTrack.ActualHeight;
        if (w <= 0 || h <= 0) return;

        var r = h / 2;
        var clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        clip.Freeze();
        ProgressTrackInner.Clip = clip;
    }

    private bool CanSeekActiveMedia(out Providers.MediaTimelineSnapshot timeline)
    {
        if (!IsActiveMediaSeekableActivity)
        {
            timeline = default;
            return false;
        }
        timeline = GetActiveMediaTimeline();
        return timeline.CanSeek && timeline.Duration > TimeSpan.Zero;
    }

    private void UpdateProgressThumbTarget()
    {
        var interactive = CanSeekActiveMedia(out _) && _expanded && (_isMusicSeeking || _progressHovering);
        var target = interactive ? (_isMusicSeeking ? ProgressThumbPressedScale : 1.0) : 0.0;
        _progressThumbSpring.Configure(460, target > 0 ? 26 : 38);
        _progressThumbSpring.SetTarget(target);
        if (!interactive) _progressStretchSpring.SetTarget(0.0);
    }

    private void UpdateProgressStretchTarget()
    {
        var active = CanSeekActiveMedia(out _) && _expanded
            && (_isMusicSeeking || _progressHovering || _musicSeekAnimating);
        var target = active
            ? Math.Clamp(_progressSpring.Velocity * ProgressStretchFactor, -ProgressStretchMax, ProgressStretchMax)
            : 0.0;
        _progressStretchSpring.SetTarget(target);
    }

    private void UpdateProgressTipPosition()
    {
        if (ProgressTip.Opacity <= 0.001) return;

        var track = ProgressTrack.ActualWidth;
        if (track <= 0) return;

        var tipFraction = Math.Clamp(_isMusicSeeking ? _musicSeekPreviewFraction : _progressHoverFraction, 0, 1);
        var tipWidth = ProgressTip.ActualWidth > 0
            ? ProgressTip.ActualWidth
            : ProgressTip.DesiredSize.Width > 0 ? ProgressTip.DesiredSize.Width : 36;
        var tipX = Math.Clamp((track * tipFraction) - (tipWidth / 2), 0, Math.Max(0, track - tipWidth));
        if (Math.Abs(ProgressTipShift.X - tipX) > 0.05)
            ProgressTipShift.X = tipX;
    }

    private void UpdateProgressGlowBrushes(bool isLight)
    {
        if (_lastProgressGlowLight == isLight) return;
        _lastProgressGlowLight = isLight;
        ProgressGlow.Background = isLight ? LightProgressGlowBrush : DarkProgressGlowBrush;
        ProgressHeadGlow.Fill = isLight ? LightProgressHeadGlowBrush : DarkProgressHeadGlowBrush;
    }

    private void ApplyProgressVisual()
    {
        var isMedia = IsActiveMediaSeekableActivity;
        var timeline = isMedia ? GetActiveMediaTimeline() : default;
        var canSeek = isMedia && timeline.CanSeek && timeline.Duration > TimeSpan.Zero;
        if (!canSeek && _progressHovering && !_isMusicSeeking)
        {
            _progressHovering = false;
            _progressHoverSpring.SetTarget(0.0);
            _progressThumbSpring.SetTarget(0.0);
            _progressStretchSpring.SetTarget(0.0);
        }

        var hover = canSeek ? Math.Clamp(_progressHoverSpring.Current, 0.0, 1.0) : 0.0;
        var scaleY = canSeek ? 1.0 + (ProgressTrackHoverGain * hover) : 1.0;

        if (Math.Abs(ProgressTrackScale.ScaleY - scaleY) > 0.001)
            ProgressTrackScale.ScaleY = scaleY;

        UpdateProgressGlowBrushes(_lightSurface.Current > 0.5);

        if (!_isMusicSeeking && _musicSeekAnimating && _progressSpring.IsAtRest)
        {
            _musicSeekAnimating = false;
            _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
        }

        var cursor = canSeek ? Cursors.Hand : Cursors.Arrow;
        if (ProgressHitTarget.Cursor != cursor)
            ProgressHitTarget.Cursor = cursor;

        if (isMedia)
        {
            UpdateMediaTimelineVisuals(timeline, hover);
        }
        else
        {
            if (MediaTimelineText.Opacity != 0) MediaTimelineText.Opacity = 0;
            if (_lastMediaTimelineVisible)
            {
                _lastMediaTimelineVisible = false;
                MediaTimelineLabels.Visibility = Visibility.Collapsed;
                _lastElapsedText = null;
                _lastRemainingText = null;
                _lastTipText = null;
            }
        }

        var showThumb = canSeek && _hasProgressValue;
        var size = showThumb ? Math.Max(0, _progressThumbSpring.Current) : 0;
        var stretch = showThumb ? Math.Abs(_progressStretchSpring.Current) : 0;
        var thumbOp = showThumb && size > 0.001 ? 1.0 : 0.0;
        if (Math.Abs(ProgressThumb.Opacity - thumbOp) > 0.001)
            ProgressThumb.Opacity = thumbOp;

        var thumbScaleX = size * (1 + stretch);
        var thumbScaleY = size / (1 + (stretch * 0.45));
        if (Math.Abs(ProgressThumbScale.ScaleX - thumbScaleX) > 0.001)
            ProgressThumbScale.ScaleX = thumbScaleX;
        if (Math.Abs(ProgressThumbScale.ScaleY - thumbScaleY) > 0.001)
            ProgressThumbScale.ScaleY = thumbScaleY;

        var ghostOp = showThumb && !_isMusicSeeking ? hover : 0.0;
        if (Math.Abs(ProgressGhost.Opacity - ghostOp) > 0.001)
            ProgressGhost.Opacity = ghostOp;

        var tipOp = showThumb && timeline.Duration > TimeSpan.Zero ? hover : 0.0;
        if (Math.Abs(ProgressTip.Opacity - tipOp) > 0.001)
            ProgressTip.Opacity = tipOp;

        var tipScale = 0.9 + (0.1 * tipOp);
        if (Math.Abs(ProgressTipScale.ScaleX - tipScale) > 0.001)
            ProgressTipScale.ScaleX = ProgressTipScale.ScaleY = tipScale;

        var tipY = -8.5 - (2.5 * tipOp);
        if (Math.Abs(ProgressTipShift.Y - tipY) > 0.05)
            ProgressTipShift.Y = tipY;

        if (!_hasProgressValue)
        {
            if (Math.Abs(_lastAppliedProgressWidth) > 0.001 || Math.Abs(ProgressFill.Width) > 0.001)
            {
                ProgressFill.Width = 0;
                ProgressGlow.Width = 0;
                ProgressHeadGlowShift.X = -9;
                ProgressThumbShift.X = -6;
                _lastAppliedProgressWidth = 0;
            }
            if (Math.Abs(_lastGhostWidth) > 0.001)
            {
                _lastGhostWidth = 0;
                ProgressGhost.Width = 0;
            }
            if (ProgressGlow.Opacity != 0) ProgressGlow.Opacity = 0;
            if (ProgressHeadGlow.Opacity != 0) ProgressHeadGlow.Opacity = 0;
            _progressDirty = ProgressVisualAnimating;
            return;
        }

        var track = ProgressTrack.ActualWidth;
        var currentTargetW = _lastAppliedProgressWidth > 0 ? _lastAppliedProgressWidth : ProgressFill.Width;
        if (track > 0)
        {
            var ratio = Math.Clamp(_progressSpring.Current, 0.0, 1.0);
            var targetW = Math.Clamp(track * ratio, 0.0, track);
            currentTargetW = targetW;

            var thumbX = targetW - 6;
            if (Math.Abs(ProgressThumbShift.X - thumbX) > 0.05)
                ProgressThumbShift.X = thumbX;

            var ghostPx = ghostOp > 0.001 ? Math.Clamp(track * _progressHoverFraction, 0, track) : 0;
            if (Math.Abs(ghostPx - _lastGhostWidth) > 0.05)
            {
                _lastGhostWidth = ghostPx;
                ProgressGhost.Width = ghostPx;
            }

            if (tipOp > 0.001) UpdateProgressTipPosition();

            if (Math.Abs(targetW - _lastAppliedProgressWidth) > 0.05 || Math.Abs(ProgressFill.Width - targetW) > 0.05)
            {
                ProgressFill.Width = targetW;
                ProgressGlow.Width = targetW;
                ProgressHeadGlowShift.X = targetW - 9.0;
                _lastAppliedProgressWidth = targetW;
            }
        }

        var glowOp = canSeek ? hover : 0.0;
        if (Math.Abs(ProgressGlow.Opacity - glowOp) > 0.001)
            ProgressGlow.Opacity = glowOp;

        var headOp = (canSeek && currentTargetW > 0.5) ? hover : 0.0;
        if (Math.Abs(ProgressHeadGlow.Opacity - headOp) > 0.001)
            ProgressHeadGlow.Opacity = headOp;

        _progressDirty = ProgressVisualAnimating;
    }

    private void UpdateMediaTimelineVisuals(Providers.MediaTimelineSnapshot timeline, double hover)
    {
        if (timeline.Duration > TimeSpan.Zero)
        {
            var pos = _isMusicSeeking
                ? Providers.MediaSessionProvider.ComputeSeekPosition(_musicSeekPreviewFraction, timeline.Duration)
                : timeline.Position;
            var text = $"{Providers.MediaSessionProvider.FormatTrackTime(pos)} / {Providers.MediaSessionProvider.FormatTrackTime(timeline.Duration)}";
            if (!string.Equals(MediaTimelineText.Text, text, StringComparison.Ordinal))
                MediaTimelineText.Text = text;
            if (Math.Abs(MediaTimelineText.Opacity - hover) > 0.001)
                MediaTimelineText.Opacity = hover;

            if (!_lastMediaTimelineVisible)
            {
                _lastMediaTimelineVisible = true;
                MediaTimelineLabels.Visibility = Visibility.Visible;
            }

            var elapsedStr = Providers.MediaSessionProvider.FormatTrackTime(pos);
            if (!string.Equals(_lastElapsedText, elapsedStr, StringComparison.Ordinal))
            {
                _lastElapsedText = elapsedStr;
                MediaElapsedText.Text = elapsedStr;
            }

            var remStr = "-" + Providers.MediaSessionProvider.FormatTrackTime(timeline.Duration - pos);
            if (!string.Equals(_lastRemainingText, remStr, StringComparison.Ordinal))
            {
                _lastRemainingText = remStr;
                MediaRemainingText.Text = remStr;
            }

            if (hover > 0.001)
            {
                var tipFraction = _isMusicSeeking ? _musicSeekPreviewFraction : _progressHoverFraction;
                var tipStr = Providers.MediaSessionProvider.FormatTrackTime(
                    Providers.MediaSessionProvider.ComputeSeekPosition(tipFraction, timeline.Duration));
                if (!string.Equals(_lastTipText, tipStr, StringComparison.Ordinal))
                {
                    _lastTipText = tipStr;
                    ProgressTipText.Text = tipStr;
                }
            }
        }
        else
        {
            if (MediaTimelineText.Opacity != 0) MediaTimelineText.Opacity = 0;
            if (_lastMediaTimelineVisible)
            {
                _lastMediaTimelineVisible = false;
                MediaTimelineLabels.Visibility = Visibility.Collapsed;
                _lastElapsedText = null;
                _lastRemainingText = null;
                _lastTipText = null;
            }
        }
    }

    private double ComputeProgressFractionFromPointer(MouseEventArgs e)
    {
        var width = ProgressTrack.ActualWidth > 0 ? ProgressTrack.ActualWidth : ProgressHitTarget.ActualWidth;
        if (width <= 1.0) return _progressSpring.Current;
        var x = e.GetPosition(ProgressTrack).X;
        return Math.Clamp(x / width, 0.0, 1.0);
    }

    private bool IsCurrentSeekTarget(MusicSeekTarget target)
    {
        if (_isClosed || _mediaDetached || !IsActiveMediaSeekableActivity) return false;
        if (target.Binding != _mediaBindingGeneration || target.Generation != (_mediaProvider?.SeekGeneration ?? 0))
            return false;

        var actId = BuildProgressActivityIdentity(_activity!);
        if (!IsSameTrackIdentity(target.ProviderId, target.ActivityId, target.Title, target.Subtitle,
            actId.ProviderId, actId.ActivityId, actId.Title, actId.Subtitle))
            return false;

        if (_scheduler?.Peek() is { } current)
        {
            var curId = BuildProgressActivityIdentity(current);
            if (!IsSameTrackIdentity(target.ProviderId, target.ActivityId, target.Title, target.Subtitle,
                curId.ProviderId, curId.ActivityId, curId.Title, curId.Subtitle))
                return false;
        }

        return true;
    }

    private bool TryGetSeekTimeline(out Providers.MediaTimelineSnapshot timeline)
    {
        timeline = default;
        if (!IsActiveMediaSeekableActivity) return false;
        if (!_isMusicSeeking)
        {
            var id = BuildProgressActivityIdentity(_activity!);
            _musicSeekTarget = new(_mediaBindingGeneration, _mediaProvider?.SeekGeneration ?? 0,
                id.ProviderId, id.ActivityId, id.Title, id.Subtitle);
        }

        timeline = GetActiveMediaTimeline();
        if (timeline.CanSeek && timeline.Duration > TimeSpan.Zero && IsCurrentSeekTarget(_musicSeekTarget))
            return true;
        if (_isMusicSeeking) CancelMusicSeek();
        return false;
    }

    private Task<bool> CommitMediaSeekAsync(TimeSpan targetPos, MusicSeekTarget target)
    {
        // 释放鼠标捕获可同步触发其他事件，发送前再核对按下时的绑定、会话及曲目。
        if (!IsCurrentSeekTarget(target)) return Task.FromResult(false);
        if (_seekOverrideForTest is { } overrideSeek)
            return overrideSeek(targetPos);
        return _mediaProvider?.TrySeekAsync(targetPos, target.Generation) ?? Task.FromResult(false);
    }

    private async Task RunMediaSeekSafelyAsync(TimeSpan targetPos, MusicSeekTarget target)
    {
        try
        {
            await CommitMediaSeekAsync(targetPos, target).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Diag.Log($"ui: 媒体进度跳转异常: {ex.Message}");
        }
    }

    internal Func<Providers.MediaTimelineSnapshot>? TimelineSnapshotOverrideForTest
    {
        get => _timelineSnapshotOverrideForTest;
        set => _timelineSnapshotOverrideForTest = value;
    }

    internal Func<TimeSpan, Task<bool>>? SeekOverrideForTest
    {
        get => _seekOverrideForTest;
        set => _seekOverrideForTest = value;
    }

    internal double CurrentProgressTrackHeight => ProgressTrack.Height * ProgressTrackScale.ScaleY;
    internal double CurrentProgressGlowOpacity => ProgressGlow.Opacity;
    internal double CurrentProgressThumbScale => ProgressThumbScale.ScaleX;
    internal string CurrentProgressTipText => ProgressTipText.Text;
    internal string CurrentMediaTimelineText => MediaTimelineText.Text;
    internal double CurrentMediaTimelineOpacity => MediaTimelineText.Opacity;
    internal bool IsMusicSeekingForTest => _isMusicSeeking;

    internal void SimulateProgressHoverForTest(bool hovering, bool immediate = false, double fraction = 0.5)
    {
        _progressHovering = hovering && CanSeekActiveMedia(out _);
        _progressHoverFraction = Math.Clamp(fraction, 0, 1);
        var target = _progressHovering ? 1.0 : 0.0;
        if (immediate)
        {
            _progressHoverSpring.SnapTo(target);
            _progressThumbSpring.SnapTo(_progressHovering ? 1.0 : 0.0);
            _progressStretchSpring.SnapTo(0.0);
            ApplyProgressVisual();
        }
        else
        {
            _progressHoverSpring.SetTarget(target);
            UpdateProgressThumbTarget();
            _progressDirty = true;
            ApplyProgressVisual();
            HookRender();
        }
    }

    internal Task<bool> SimulateProgressSeekDragForTest(double fraction, bool commit = true)
    {
        if (!TryGetSeekTimeline(out var timeline)) return Task.FromResult(false);
        var target = _musicSeekTarget;

        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        if (!_isMusicSeeking)
        {
            _musicSeekStartFraction = _progressSpring.Current;
            _musicSeekDragged = false;
            _progressSpring.Configure(ProgressClickStiffness, ProgressClickDamping);
        }
        else if (!_musicSeekDragged && Math.Abs(clamped - _musicSeekStartFraction) >= ProgressDragThreshold)
        {
            _musicSeekDragged = true;
            _progressSpring.Configure(ProgressDragStiffness, ProgressDragDamping);
        }

        _isMusicSeeking = true;
        SyncProgressTimer();
        _musicSeekAnimating = true;
        _collapseTimer.Stop();
        _musicSeekPreviewFraction = clamped;
        _progressHoverFraction = clamped;
        _progressHoverSpring.SetTarget(1.0);
        _progressSpring.SetTarget(clamped);
        UpdateProgressThumbTarget();
        _progressDirty = true;
        ApplyProgressVisual();
        HookRender();

        if (!commit)
            return Task.FromResult(true);

        if (!_musicSeekDragged && Math.Abs(clamped - _musicSeekStartFraction) >= ProgressDragThreshold)
        {
            _musicSeekDragged = true;
            _progressSpring.Configure(ProgressDragStiffness, ProgressDragDamping);
        }

        var targetPos = Providers.MediaSessionProvider.ComputeSeekPosition(clamped, timeline.Duration);
        _isMusicSeeking = false;
        SyncProgressTimer();
        _progressSpring.SetTarget(clamped);
        _musicSeekAnimating = !_progressSpring.IsAtRest;
        if (!_progressHovering) _progressHoverSpring.SetTarget(0.0);
        UpdateProgressThumbTarget();
        _progressDirty = true;
        ApplyProgressVisual();
        if (ProgressVisualAnimating) HookRender();
        if (_expanded && !IsInteractionPreventingAutoCollapse())
            HandleLeaveAutoCollapse();
        return CommitMediaSeekAsync(targetPos, target);
    }

    // ================= 交互 =================

    private void WireInteractions()
    {
        HoverZone.Cursor = Cursors.Hand;
        HoverZone.MouseEnter += (_, _) => OnPointerEnter(fromZone: true);
        HoverZone.MouseLeave += (_, _) => OnPointerLeave(fromZone: true);
        HoverZone.MouseMove += (_, _) => OnPointerMove();
        HoverZone.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            HandleHoverZoneLeftClick();
        };
        HoverZone.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            HandleHoverZoneRightClick();
        };

        IslandBody.MouseEnter += (_, _) => OnPointerEnter(fromZone: false);
        IslandBody.MouseLeave += (_, _) =>
        {
            _islandBodyPressed = false;
            ClearPressedTransportButton();
            OnPointerLeave(fromZone: false);
        };
        IslandBody.MouseMove += (_, _) => OnPointerMove();

        IslandBody.MouseLeftButtonDown += (_, _) =>
        {
            _islandBodyPressed = true;
        };

        IslandBody.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var wasBodyPressed = _islandBodyPressed;
            _islandBodyPressed = false;
            ClearPressedTransportButton();
            if (!wasBodyPressed) return;
            if (_welcomeActive) return;
            if (HandleUpdateBannerClick()) return;
            if (_bootGreetingActive) DismissBootGreeting(applyState: false);
            if (_dotMode)
            {
                _dotHoverEngaged = true;
                _dotCollapseStartedMs = null;
                _dotLeaveTimer.Stop();
            }
            ToggleExpanded();
        };

        // 右键弹工具栏。左键是展开／收起，两者互不干扰
        IslandBody.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_welcomeActive) return;
            if (_updateBannerActive) StopUpdateAvailableAnimation(applyState: true, invokeOnDone: true);
            if (_bootGreetingActive) DismissBootGreeting(applyState: true);
            if (_dotMode)
            {
                _dotHoverEngaged = true;
                _dotCollapseStartedMs = null;
                _dotLeaveTimer.Stop();
                ApplyState(animate: true);
            }
#if DEBUG
            _rightClicks++;
#endif
            Diag.Log("=== 岛体收到右键 ===");
            Diag.Timed("整个右键处理", ToggleToolbar, warnMs: 100);
            Diag.Log("=== 右键处理返回 ===");
        };

        // 传输控件必须同时跟踪按下与松手（并在按下时吞掉事件），防止：
        // 1) 按住按钮后移到背景松手误关闭卡片；2) 在别处按下、移到按钮上松手误切歌/暂停。
        WireTransportButtonClick(PrevButton, () => OnPrevious);
        WireTransportButtonClick(PlayButton, () => OnTogglePlay);
        WireTransportButtonClick(NextButton, () => OnNext);

        WireAdaptiveTransportButtonHover(PrevButton);
        WireAdaptiveTransportButtonHover(PlayButton);
        WireAdaptiveTransportButtonHover(NextButton);
        WireMusicVolume();

        WireProgressSeekInteractions();
        WireWeatherSettingsButtonInteractions();
        WireAudioOutputInteraction();
        EnsurePowerSaverWired();
        EnsureAgyTasksPopoverWired();
    }

    private void ClearPressedTransportButton()
    {
        if (_pressedTransportButton is null) return;
        var prev = _pressedTransportButton;
        _pressedTransportButton = null;
        ApplySingleTransportButtonBackground(prev, hovered: prev.IsMouseOver);
    }

    private void WireTransportButtonClick(Border btn, Func<Func<Task>?> getAction)
    {
        btn.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _islandBodyPressed = false;
            _pressedTransportButton = btn;
        };
        btn.MouseLeave += (_, _) =>
        {
            if (ReferenceEquals(_pressedTransportButton, btn))
                _pressedTransportButton = null;
        };
        btn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _islandBodyPressed = false;
            var shouldInvoke = ReferenceEquals(_pressedTransportButton, btn);
            _pressedTransportButton = null;
            if (shouldInvoke) Invoke(getAction());
        };
    }

    private void HandleHoverZoneLeftClick()
    {
        if (_welcomeActive) return;
        if (HandleUpdateBannerClick()) return;
        if (_bootGreetingActive) DismissBootGreeting(applyState: false);
        if (_dotMode)
        {
            _dotHoverEngaged = true;
            _dotCollapseStartedMs = null;
            _dotLeaveTimer.Stop();
        }
        ToggleExpanded();
    }

    private void HandleHoverZoneRightClick()
    {
        if (_welcomeActive) return;
        if (_updateBannerActive) StopUpdateAvailableAnimation(applyState: true, invokeOnDone: true);
        if (_bootGreetingActive) DismissBootGreeting(applyState: true);
        if (_dotMode)
        {
            _dotHoverEngaged = true;
            _dotCollapseStartedMs = null;
            _dotLeaveTimer.Stop();
            ApplyState(animate: true);
        }
        ToggleToolbar();
    }

    internal void SimulateHoverZoneLeftClickForTest() => HandleHoverZoneLeftClick();
    internal void SimulateHoverZoneRightClickForTest() => HandleHoverZoneRightClick();

    private void WireAdaptiveTransportButtonHover(Border btn)
    {
        btn.MouseEnter += (_, _) => ApplySingleTransportButtonBackground(btn, hovered: true);
        btn.MouseLeave += (_, _) => ApplySingleTransportButtonBackground(btn, hovered: false);
    }

    private void WireProgressSeekInteractions()
    {
        ProgressHitTarget.MouseEnter += (_, e) =>
        {
            if (!CanSeekActiveMedia(out var _)) return;
            _progressHovering = true;
            _progressHoverFraction = ComputeProgressFractionFromPointer(e);
            _progressHoverSpring.SetTarget(1.0);
            UpdateProgressThumbTarget();
            _progressDirty = true;
            ApplyProgressVisual();
            HookRender();
        };

        ProgressHitTarget.MouseLeave += (_, _) =>
        {
            _progressHovering = false;
            if (!_isMusicSeeking)
            {
                _progressHoverSpring.SetTarget(0.0);
                UpdateProgressThumbTarget();
                _progressDirty = true;
                if (ProgressVisualAnimating) HookRender();
            }
        };

        ProgressHitTarget.MouseLeftButtonDown += (sender, e) =>
        {
            if (!IsActiveMediaSeekableActivity) return;
            e.Handled = true;
            if (!TryGetSeekTimeline(out _)) return;

            var fraction = ComputeProgressFractionFromPointer(e);
            _musicSeekStartFraction = fraction;
            _musicSeekDragged = false;
            _musicSeekAnimating = true;
            _isMusicSeeking = true;
            SyncProgressTimer();
            _collapseTimer.Stop();
            _musicSeekPreviewFraction = fraction;
            _progressHoverFraction = fraction;
            _progressSpring.Configure(ProgressClickStiffness, ProgressClickDamping);
            _progressSpring.SetTarget(fraction);
            _progressHoverSpring.SetTarget(1.0);
            UpdateProgressThumbTarget();
            _progressDirty = true;
            if (!ProgressHitTarget.CaptureMouse())
            {
                CancelMusicSeek();
                return;
            }
            ApplyProgressVisual();
            HookRender();
        };

        ProgressHitTarget.MouseMove += (_, e) =>
        {
            if (!_isMusicSeeking && !CanSeekActiveMedia(out var _)) return;
            var fraction = ComputeProgressFractionFromPointer(e);
            _progressHoverFraction = fraction;
            if (!_isMusicSeeking)
            {
                if (_progressHovering) ApplyProgressVisual();
                return;
            }
            _musicSeekPreviewFraction = fraction;
            if (!_musicSeekDragged && Math.Abs(fraction - _musicSeekStartFraction) >= ProgressDragThreshold)
            {
                _musicSeekDragged = true;
                _progressSpring.Configure(ProgressDragStiffness, ProgressDragDamping);
            }
            _progressSpring.SetTarget(fraction);
            _progressDirty = true;
            ApplyProgressVisual();
            HookRender();
        };

        ProgressHitTarget.MouseLeftButtonUp += (_, e) =>
        {
            if (!_isMusicSeeking)
            {
                if (IsActiveMediaSeekableActivity) e.Handled = true;
                return;
            }

            e.Handled = true;
            if (!TryGetSeekTimeline(out var timeline)) return;
            var target = _musicSeekTarget;
            var fraction = ComputeProgressFractionFromPointer(e);
            _musicSeekPreviewFraction = fraction;
            _progressHoverFraction = fraction;
            if (!_musicSeekDragged && Math.Abs(fraction - _musicSeekStartFraction) >= ProgressDragThreshold)
            {
                _musicSeekDragged = true;
                _progressSpring.Configure(ProgressDragStiffness, ProgressDragDamping);
            }

            _isMusicSeeking = false;
            SyncProgressTimer();
            _progressSpring.SetTarget(fraction);
            _musicSeekAnimating = !_progressSpring.IsAtRest;
            _progressDirty = true;

            if (ProgressHitTarget.IsMouseCaptured)
                ProgressHitTarget.ReleaseMouseCapture();

            var targetPos = Providers.MediaSessionProvider.ComputeSeekPosition(fraction, timeline.Duration);
            _ = RunMediaSeekSafelyAsync(targetPos, target);

            if (!_progressHovering)
                _progressHoverSpring.SetTarget(0.0);

            UpdateProgressThumbTarget();
            ApplyProgressVisual();
            if (ProgressVisualAnimating) HookRender();
            if (_expanded && !IsInteractionPreventingAutoCollapse())
                ScheduleAutoCollapse(LeaveCollapseDelay);
        };

        ProgressHitTarget.LostMouseCapture += (_, _) =>
        {
            if (!_isMusicSeeking) return;
            _isMusicSeeking = false;
            SyncProgressTimer();
            _musicSeekDragged = false;
            _musicSeekAnimating = false;
            _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
            if (!_progressHovering)
                _progressHoverSpring.SetTarget(0.0);
            UpdateProgressThumbTarget();
            _progressDirty = true;
            RefreshProgress();
            if (ProgressVisualAnimating) HookRender();
            if (_expanded && !IsInteractionPreventingAutoCollapse())
                ScheduleAutoCollapse(LeaveCollapseDelay);
        };
    }

    private void CancelMusicSeek()
    {
        var wasSeeking = _isMusicSeeking;
        _isMusicSeeking = false;
        SyncProgressTimer();
        _musicSeekDragged = false;
        _musicSeekAnimating = false;
        _progressHovering = false;
        _progressSpring.Configure(ProgressDefaultStiffness, ProgressDefaultDamping);
        _progressHoverSpring.SetTarget(0.0);
        UpdateProgressThumbTarget();
        if (ProgressHitTarget.IsMouseCaptured)
            ProgressHitTarget.ReleaseMouseCapture();
        if (wasSeeking) RefreshProgress();
        else ApplyProgressVisual();
        if (ProgressVisualAnimating) HookRender();
    }

    private void WireWeatherSettingsButtonInteractions()
    {
        WeatherSettingsButton.MouseEnter += (_, _) =>
        {
            _weatherSettingsHovering = true;
            UpdateWeatherSettingsButtonVisuals();
        };
        WeatherSettingsButton.MouseLeave += (_, _) =>
        {
            _weatherSettingsHovering = false;
            _weatherSettingsPressed = false;
            UpdateWeatherSettingsButtonVisuals();
        };
        WeatherSettingsButton.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _weatherSettingsPressed = true;
            UpdateWeatherSettingsButtonVisuals();
        };
        WeatherSettingsButton.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var wasPressed = _weatherSettingsPressed;
            _weatherSettingsPressed = false;
            UpdateWeatherSettingsButtonVisuals();
            if (wasPressed) OnOpenWeatherSettings?.Invoke();
        };
    }

    private static void Invoke(Func<Task>? action)
    {
        if (action is null) return;
        action().SafeFireAndForget("IslandWindow.MediaAction");
    }

    /// <summary>IslandScaleRoot 内部的未缩放逻辑画布宽度（恒定 880 DIP）。</summary>
    private double CurrentWindowWidth =>
        IslandScaleRoot is { Width: > 0 } ? IslandScaleRoot.Width : BaseWindowWidth;

    /// <summary>将窗口客户区 DIP 坐标逆映射到 IslandScaleRoot 内部 1.0 逻辑 DIP 坐标系。</summary>
    internal Point WindowDipToLogicalRoot(Point windowDip)
    {
        var scale = double.IsFinite(_islandScale) && _islandScale > 0 ? _islandScale : AppConfig.StandardScaleFactor;
        if (Math.Abs(scale - 1.0) < 0.0001)
            return windowDip;

        var offsetX = Math.Max(0.0, (OuterWindowWidthDip - (BaseWindowWidth * scale)) / 2.0);
        return new Point((windowDip.X - offsetX) / scale, windowDip.Y / scale);
    }

    private long NowMs() => _clockMsOverrideForTest?.Invoke() ?? Environment.TickCount64;

    /// <summary>
    /// 读取鼠标在 IslandScaleRoot 逻辑画布内的真实 DIP 坐标（PerMonitorV2 与岛体缩放安全：GetCursorPos → ScreenToClient → TransformFromDevice → 逆缩放）。
    /// 窗口尚未创建句柄时返回 null，测试环境可通过 <see cref="CursorPositionOverrideForTest"/> 注入确定性逻辑坐标。
    /// </summary>
    private Point? TryGetCursorInWindowDip()
    {
        if (_cursorPositionOverrideForTest is { } overrideCursor)
            return overrideCursor();

        var hwnd = _hwnd != IntPtr.Zero ? _hwnd : new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return null;

        if (!DotHoverPolicy.GetCursorPos(out var pt)) return null;
        if (!NativeMethods.ScreenToClient(hwnd, ref pt)) return null;

        var target = _hwndSource?.CompositionTarget ?? PresentationSource.FromVisual(this)?.CompositionTarget;
        if (target is null) return null;

        var winDip = target.TransformFromDevice.Transform(new Point(pt.X, pt.Y));
        return WindowDipToLogicalRoot(winDip);
    }

    private double CurrentRightSplitExtra()
    {
        var split = Math.Clamp(_split.Current, 0.0, 1.0);
        if (split <= 0.05 && _split.Target <= 0.5) return 0.0;

        var bubbleW = Math.Max(SplitDotSize, Math.Max(_splitWidth.Current, _splitWidth.Target));
        return SplitGap + bubbleW;
    }

    private bool IsCursorInsideCurrentDotHoverBounds(Point? cursor = null)
    {
        var pt = cursor ?? TryGetCursorInWindowDip();
        if (pt is not { } p) return false;

        var effectiveW = Math.Max(_width.Current, _width.Target);
        var effectiveH = Math.Max(_height.Current, _height.Target);
        return DotHoverPolicy.IsInsidePaddedHoverBounds(
            p, CurrentWindowWidth, IslandLayout.Margin.Top, effectiveW, effectiveH, CurrentRightSplitExtra());
    }

    /// <summary>
    /// 启停一块 #01FFFFFF 感应区。只关 IsHitTestVisible 不够：那片 alpha=1 的像素还在，
    /// 系统照样把鼠标消息投给本窗口，而 WM_NCHITTEST 回 HTTRANSPARENT 只能把消息让给
    /// **同线程**的窗口 —— 下方其他应用依旧收不到点击。所以停用时连像素一起清成 alpha=0
    /// （Opacity=0），让系统在合成层就直接穿透；启用时再恢复。
    /// </summary>
    private static void SetSenseHitTargetActive(UIElement target, bool active)
    {
        if (target.IsHitTestVisible != active) target.IsHitTestVisible = active;
        var opacity = active ? 1.0 : 0.0;
        if (target.Opacity != opacity) target.Opacity = opacity;
    }

    private void UpdateHoverZoneScale(double w, double h)
    {
        var engaged = _dotMode && _dotHoverEngaged && ComputeState() == IslandVisualState.Pill;
        var size = DotHoverPolicy.ComputeHoverZoneSize(
            w, h, IslandLayout.Margin.Top, engaged, CurrentWindowWidth);

        if (Math.Abs(size.Width - _geoHoverW) > 0.01 || Math.Abs(size.Height - _geoHoverH) > 0.01)
        {
            _geoHoverW = size.Width;
            _geoHoverH = size.Height;
            HoverScale.ScaleX = size.Width / HitBase;
            HoverScale.ScaleY = size.Height / HitBase;
        }
    }

    private void OnPointerEnter(bool fromZone)
    {
        if (fromZone) _zoneHover = true;
        else _bodyHover = true;

        _collapseTimer.Stop();
        _dotLeaveTimer.Stop();

        if (_dotMode && !_expanded && ComputeState() != IslandVisualState.Expanded)
        {
            if (_dotHoverEngaged)
            {
                if (TryExpandImmediatelyOnHover()) return;
                return;
            }
            TryEngageDotHover();
            return;
        }

        if (_dotMode && _expanded)
        {
            _dotHoverEngaged = true;
            _dotCollapseStartedMs = null;
        }

        if (TryExpandImmediatelyOnHover()) return;
        ApplyState(animate: true);
    }

    private void OnPointerMove()
    {
        // 常态单分支快速返回；仅在主动收回灵动点后的短冷却窗口内，若用户立刻移回核心磁吸区则及时响应
        if (!_dotMode || _dotHoverEngaged || _expanded || _dotCollapseStartedMs is null) return;
        if (ComputeState() == IslandVisualState.Expanded) return;

        TryEngageDotHover();
    }

    private void TryEngageDotHover()
    {
        if (!_dotMode || _dotHoverEngaged || _activity is null) return;

        var nowMs = NowMs();
        var cursor = TryGetCursorInWindowDip();
        if (!DotHoverPolicy.ShouldAllowDotEnter(cursor, CurrentWindowWidth, nowMs, _dotCollapseStartedMs))
            return;

        _dotHoverEngaged = true;
        _dotCollapseStartedMs = null;
        _dotLeaveTimer.Stop();
        if (TryExpandImmediatelyOnHover()) return;
        ApplyState(animate: true);
    }

    private void OnPointerLeave(bool fromZone)
    {
        if (fromZone) _zoneHover = false;
        else _bodyHover = false;

        if (!_hovering)
        {
            _hoverAutoExpandSuppressedUntilLeave = false;

            if (_expanded)
            {
                if (_hoverAutoExpand)
                {
                    if (!IsInteractionPreventingAutoCollapse())
                    {
                        Collapse();
                        ScheduleToolbarClose();
                        return;
                    }
                    ScheduleAutoCollapse(HoverLeaveRecheckDelay);
                }
                else
                {
                    // 默认点击模式：给 2.5s 离场宽限，避免鼠标稍微滑出就立刻收起
                    ScheduleAutoCollapse(LeaveCollapseDelay);
                }
            }

            // 离开岛体同样要开始收工具栏。原先只有 Toolbar.MouseLeave 会启动它，
            // 于是"工具栏 → 岛体 → 移开"这条路上没人再启动过计时器，
            // 工具栏（和被钉住的视图）就一直留着 —— 而"指针离开岛体就还原"正是它的约定
            ScheduleToolbarClose();

            // 灵动点模式下绝不瞬间翻回 Dot：HoverZone ↔ IslandBody 切换时 WPF 先发 Leave 再发 Enter，
            // 改由 280ms 离场宽限计时器叠加真实光标几何边界核验，彻底消除鬼畜振荡。
            if (_dotMode && _dotHoverEngaged && !_expanded && ComputeState() != IslandVisualState.Expanded)
            {
                _dotLeaveTimer.Stop();
                _dotLeaveTimer.Start();
                return;
            }
        }

        if (_dotMode && !_expanded && (_dotHoverEngaged || ComputeState() == IslandVisualState.Dot))
            return;

        ApplyState(animate: true);
    }

    private void OnDotLeaveGraceTick()
    {
        _dotLeaveTimer.Stop();

        if (_isClosed || !_dotMode || !_dotHoverEngaged) return;
        if (_expanded || ComputeState() == IslandVisualState.Expanded) return;

        // 只要右键工具栏仍开着、指针回落到岛体/工具栏、正在查看运行任务浮层/拖拽/拖动进度，
        // 或真实光标仍在膨胀后的迟滞边界内，就继续稳住胶囊不收回，直到指针真正离开。
        if (_toolbarOpen || _agyTasksPopoverOpen || _isMusicSeeking || _draggingOut || PointerStillInside() || IsCursorInsideCurrentDotHoverBounds())
        {
            _dotLeaveTimer.Start();
            return;
        }

        // 光标确已持续停留在膨胀边界外：收回至灵动点并启动防重触冷却窗口
        _dotHoverEngaged = false;
        _dotCollapseStartedMs = NowMs();
        ApplyState(animate: true);
    }

    public void ToggleExpanded()
    {
        if (PluginCardOpen) { ClosePluginCard(); return; }
        if (_welcomeActive || _manuallyHidden) return;
        if (_updateBannerActive) StopUpdateAvailableAnimation(applyState: false, invokeOnDone: true);
        if (_bootGreetingActive) DismissBootGreeting(applyState: false);

        // AirPods 弹窗开着时，点岛体是平滑收回
        if (_airpodsActive)
        {
            CloseAirPodsCard();
            return;
        }

        // AGY 额度演示态开着时，点岛体平滑收回
        if (_agyQuotaDemoActive)
        {
            _agyQuotaDemoActive = false;
            _expanded = false;
            if (string.Equals(_peeking, Providers.AgyQuotaProvider.ProviderKey, StringComparison.Ordinal))
                _peeking = null;
            if (string.Equals(_lockedView, Providers.AgyQuotaProvider.ProviderKey, StringComparison.Ordinal))
                _lockedView = null;
            _collapseTimer.Stop();
            if (_dotMode && !_hovering && !IsCursorInsideCurrentDotHoverBounds())
            {
                _dotLeaveTimer.Stop();
                _dotHoverEngaged = false;
                _dotCollapseStartedMs = NowMs();
            }
            ApplyState(animate: true);
            return;
        }

        // 最近播放卡片开着时，点空白区平滑收回
        if (_recentMediaActive)
        {
            _collapseTimer.Stop();
            if (_dotMode && !_hovering && !IsCursorInsideCurrentDotHoverBounds())
            {
                _dotLeaveTimer.Stop();
                _dotHoverEngaged = false;
                _dotCollapseStartedMs = NowMs();
            }
            CloseRecentMediaCard(unlockMedia: true);
            return;
        }

        if (_activity is null) return;

        // 中转区域开着时，点岛体是"收回去"，不是切展开态
        if (_shelfMode is not null)
        {
            CloseShelf();
            return;
        }

        _expanded = !_expanded;
        _collapseTimer.Stop();
        _hoverAutoExpandSuppressedUntilLeave = !_expanded && _hovering;
        if (!_expanded) CancelMusicSeek();
        if (!_expanded && _dotMode && !_hovering && !IsCursorInsideCurrentDotHoverBounds())
        {
            _dotLeaveTimer.Stop();
            _dotHoverEngaged = false;
            _dotCollapseStartedMs = NowMs();
        }
        ApplyState(animate: true);
        // 托盘图标点击、托盘菜单或全局热键等外部展开时，指针通常不在岛体上（不会再收到 MouseLeave），
        // 启动空闲自动收起计时；若期间用户移入岛体或开始交互则立即暂停，离开后再走正常离场宽限。
        if (_expanded && !IsInteractionPreventingAutoCollapse())
        {
            ScheduleAutoCollapse(RemoteExpandAutoCollapseDelay);
        }
    }

    private void ScheduleAutoCollapse(TimeSpan delay)
    {
        if (_isClosed || !_expanded) return;
        _collapseTimer.Stop();
        _collapseTimer.Interval = delay;
        _collapseTimer.Start();
    }

    private bool IsInteractionPreventingAutoCollapse()
    {
        if (_isMusicSeeking
            || _draggingVolume is not null
            || _draggingOut
            || _agyTasksPopoverOpen
            || _toolbarOpen
            || _islandBodyPressed
            || _pressedTransportButton is not null
            || _shelfMode is not null)
        {
            return true;
        }

        return PointerStillInside();
    }

    private void OnCollapseTimerTick()
    {
        _collapseTimer.Stop();
        if (_isClosed || !_expanded) return;

        if (IsInteractionPreventingAutoCollapse())
        {
            // 正在悬停或交互中：不抢收；若未被常规悬停托管，则切回巡检（悬停模式 40ms 速检，点击模式 2.5s 宽限）
            if (!_hovering)
                ScheduleAutoCollapse(_hoverAutoExpand ? HoverLeaveRecheckDelay : LeaveCollapseDelay);
            return;
        }

        Collapse();
    }

    private void HandleLeaveAutoCollapse()
    {
        if (!_expanded) return;
        if (_hoverAutoExpand)
        {
            if (!IsInteractionPreventingAutoCollapse())
            {
                Collapse();
                return;
            }
            ScheduleAutoCollapse(HoverLeaveRecheckDelay);
            return;
        }
        ScheduleAutoCollapse(LeaveCollapseDelay);
    }

    public void Collapse()
    {
        if (PluginCardOpen) { ClosePluginCard(); return; }
        if (!_expanded && !_recentMediaActive) return;
        _expanded = false;
        _collapseTimer.Stop();
        if (_hovering) _hoverAutoExpandSuppressedUntilLeave = true;
        CancelMusicSeek();
        if (_dotMode)
        {
            _dotLeaveTimer.Stop();
            if (!_hovering && !IsCursorInsideCurrentDotHoverBounds())
            {
                _dotHoverEngaged = false;
                _dotCollapseStartedMs = NowMs();
            }
        }
        if (_recentMediaActive)
        {
            CloseRecentMediaCard(unlockMedia: true);
            return;
        }
        ApplyState(animate: true);
    }

    /// <summary>灵动点模式：不交互时缩为一条细横条，用于观察完整形变链路。</summary>
    public void SetDotMode(bool enabled)
    {
        _dotMode = enabled;
        if (enabled) UnsubscribePluginCard();
        _dotLeaveTimer.Stop();
        _hoverAutoExpandSuppressedUntilLeave = false;
        _dotHoverEngaged = false;
        _dotCollapseStartedMs = null;
        if (enabled)
        {
            _expanded = false;
            _collapseTimer.Stop();
            CancelMusicSeek();
            if (_recentMediaActive)
            {
                CloseRecentMediaCard(unlockMedia: true);
                return;
            }
        }
        ApplyState(animate: true);
    }

    private const double ActivationBounceWidthVelocity = 420;
    private const double ActivationBounceHeightVelocity = 160;
    private const double ActivationBounceRadiusVelocity = 80;

    /// <summary>
    /// 已有实例在后台运行时被用户再次点击开始菜单或 exe 唤醒：
    /// 全屏让位与欢迎开场动画期间静默忽略；否则恢复可见、重申置顶，
    /// 收起/灵动点态下短暂展开并复用 2.5s 自动收回，已展开或无活动时原地轻弹反馈。
    /// </summary>
    public void RevealFromActivation() => RevealFromActivation(ShouldYieldAtTarget());

    internal bool RevealFromActivation(bool yieldingToFullscreen)
    {
        if (_isClosed || _powerState.DesktopPaused || _welcomeActive || yieldingToFullscreen) return false;

        if (_manuallyHidden) SetManuallyHidden(false);
        ApplyFullscreenYield(false);
        if (_hwnd != IntPtr.Zero && Visibility != Visibility.Visible) Visibility = Visibility.Visible;
        Reposition();
        WindowInterop.ReassertTopmost(this);

        if (_activity is not null && !_expanded && !_airpodsActive && _shelfMode is null && !IsAgyQuotaCardVisible && !IsRecentMediaCardVisible)
        {
            _expanded = true;
            ApplyState(animate: true);
            if (!IsInteractionPreventingAutoCollapse())
            {
                ScheduleAutoCollapse(LeaveCollapseDelay);
            }
        }
        else
        {
            ApplyState(animate: true);
            ApplyActivationBounce();
            if (_expanded && _collapseTimer.IsEnabled)
            {
                ScheduleAutoCollapse(_collapseTimer.Interval);
            }
        }

        return true;
    }

    private void ApplyActivationBounce()
    {
        _width.Configure(260, 20);
        _height.Configure(220, 20);
        _radius.Configure(220, 20);

        _width.Impulse(ActivationBounceWidthVelocity);
        _height.Impulse(ActivationBounceHeightVelocity);
        _radius.Impulse(ActivationBounceRadiusVelocity);
        HookRender();
    }

    /// <summary>
    /// 当媒体从未在播放状态（无会话 / 已停止）全新开始播放时尝试切回音乐主胶囊：
    /// 若用户已通过右键工具栏手动锁定在非音乐视图（如 AGY / 天气 / 电量），则尊重手动锁定不强行切走主位，
    /// 仅在胶囊态右侧弹出 2.8s 新歌名+封面提示；未锁定时清除互斥覆盖层并切回音乐主胶囊。
    /// </summary>
    public void SwitchToMusicOnFreshPlayback()
    {
        if (!_mediaDetached) SwitchToMusicCore(respectLockedView: true);
    }

    private void SwitchToMusicCore(bool respectLockedView)
    {
        if (_isClosed || _welcomeActive) return;

        if (respectLockedView
            && _lockedView is not null
            && !string.Equals(_lockedView, MediaViewId, StringComparison.Ordinal))
        {
            if (ComputeState() == IslandVisualState.Pill)
                TryShowFreshPlaybackMediaBanner();
            return;
        }

        if (_updateBannerActive) StopUpdateAvailableAnimation(applyState: false, invokeOnDone: true);
        DismissBootGreeting(applyState: false);

        var shelfWasOpen = _shelfMode is not null;
        var keepExpandedMedia = !shelfWasOpen && (_recentMediaActive || (_expanded && IsLiveMediaActivity));
        ClearCompetingOverlaysFor(OverlayTarget.StandardActivity);
        if (shelfWasOpen)
        {
            _lastShelfFingerprint = null;
            StopScroll();
            StopShelfIdleTimer();
            ResetShelfClearConfirm(updateVisuals: false);
            _dragOrigin = null;
            _dragEntry = null;
        }

        if (_lockedView is not null && !string.Equals(_lockedView, MediaViewId, StringComparison.Ordinal))
            _lockedView = null;
        if (_peeking is not null && !string.Equals(_peeking, MediaViewId, StringComparison.Ordinal))
            _peeking = null;

        _expanded = keepExpandedMedia;
        _collapseTimer.Stop();
        _scheduler?.ClearPinIfNot(MediaViewId);

        SyncPowerPeekTimer();
        ApplyState(animate: true);
        if (_toolbarOpen) RefreshToolbarStates();
    }

    // ================= 状态机 =================

    private IslandVisualState ComputeState()
    {
        if (_welcomeActive) return IslandVisualState.Pill;
        if (_updateBannerActive) return IslandVisualState.Pill;
        if (_bootGreetingActive) return IslandVisualState.Pill;

        // AirPods 弹窗、中转区域、AGY 额度演示态或最近播放卡片是岛内的一页：它自己就把岛体撑成卡片，不依赖有没有活动
        if (_airpodsActive) return IslandVisualState.Expanded;
        if (PluginCardOpen || _shelfMode is not null) return IslandVisualState.Expanded;
        if (_agyQuotaDemoActive) return IslandVisualState.Expanded;
        if (_recentMediaActive && !IsLiveMediaActivity) return IslandVisualState.Expanded;

        if (_activity is null) return IslandVisualState.Dot;
        if (_expanded) return IslandVisualState.Expanded;

        // 灵动条模式下只要摄像头/麦克风/定位任一隐私点亮起，自动平滑切换为常规胶囊岛伴随隐私点；全部消失后再自动缩回灵动条
        if (_dotMode && !_dotHoverEngaged && !EffectivePrivacyStatus.AnyActive) return IslandVisualState.Dot;
        return IslandVisualState.Pill;
    }

    private void ApplyState(bool animate)
    {
        var prevInApplyState = _inApplyState;
        _inApplyState = true;
        try
        {
            ApplyStateCore(animate);
        }
        finally
        {
            _inApplyState = prevInApplyState;
        }
    }

    private void ApplyStateCore(bool animate)
    {
        var state = ComputeState();
        var specialBanner = _welcomeActive || _updateBannerActive || _bootGreetingActive;
        if (IsArtistIntroActive && (specialBanner
            || state != IslandVisualState.Pill
            || _shelfMode is not null
            || _airpodsActive
            || MotionPreferences.IsReducedMotion))
        {
            FinishArtistIntro(reapplyState: false);
        }

        var wasRoseVisible = _roseMix.Target > 0.5 || _roseMix.Current > 0.45;
        var rrharilOverride = IsRrharilShowOverrideActive;
        var inInterlude = !specialBanner && !IsArtistIntroActive && !rrharilOverride && state == IslandVisualState.Pill && _activity?.Cue?.End is not null;
        var roseOpening = inInterlude && _activity!.IsPlaying && _activity.OpeningAfterInterlude;
        var rose = inInterlude && !roseOpening;
        if (rose)
        {
            FinishRoseExit(restoreCompactVisuals: false);
            _roseMix.Configure(255, 31);
            _roseMix.SetTarget(1);
        }
        else
        {
            var canRunV1Exit = wasRoseVisible
                && !_roseExitActive
                && !MotionPreferences.IsReducedMotion
                && !specialBanner
                && !IsArtistIntroActive
                && state == IslandVisualState.Pill
                && _shelfMode is null
                && !_airpodsActive
                && !IsAgyQuotaCardVisible
                && !IsRecentMediaCardVisible
                && string.Equals(_activity?.ProviderId, MediaViewId, StringComparison.Ordinal);

            if (canRunV1Exit)
            {
                TryStartRoseExit();
            }
            else if (_roseExitActive && (specialBanner
                || IsArtistIntroActive
                || state != IslandVisualState.Pill
                || _shelfMode is not null
                || _airpodsActive
                || MotionPreferences.IsReducedMotion))
            {
                FinishRoseExit(restoreCompactVisuals: true);
            }

            if (!_roseExitActive)
            {
                _roseMix.Configure(440, 42);
                _roseMix.SetTarget(0);
            }
        }

        var instrumental = !specialBanner && !IsArtistIntroActive && !rrharilOverride && state == IslandVisualState.Pill && _activity?.IsInstrumental == true && !inInterlude;
        _instrumentalMix.Configure(instrumental ? 220 : 380, instrumental ? 29 : 39);
        _instrumentalMix.SetTarget(instrumental ? 1 : 0);

        // 严格互斥：最近播放卡片优先于 AGY 额度卡片（防止点击音乐标签但无实况播放时回落到 AGY 额度视图）
        var showRecentMedia = !specialBanner
            && state == IslandVisualState.Expanded
            && _shelfMode is null
            && !_airpodsActive
            && _recentMediaActive
            && !IsLiveMediaActivity;
        var showAgyQuota = !specialBanner && !PluginCardOpen
            && state == IslandVisualState.Expanded
            && _shelfMode is null
            && !_airpodsActive
            && !showRecentMedia
            && IsAgyQuotaActivity;

        if (showAgyQuota)
        {
            PrepareAgyQuotaForExpanded();
        }
        else if (_agyQuotaCardShown)
        {
            OnAgyQuotaCardClosing();
        }

        if (showRecentMedia)
        {
            PrepareRecentMediaForExpanded();
        }
        else if (_recentMediaCardShown)
        {
            OnRecentMediaCardClosing();
        }

        // 所有跑马灯严格按当前可见态起停：不可见、被歌词替代、纯音乐棱镜接管或卡片收起时立刻摘除渲染回调（0% 空闲 CPU）
        var showCompactMarquees = !specialBanner
            && !IsArtistIntroActive
            && !instrumental
            && state == IslandVisualState.Pill
            && _shelfMode is null
            && !_airpodsActive
            && !showRecentMedia
            && !showAgyQuota
            && _titleHold.Target <= 0.5;
        if (showCompactMarquees && CompactAgyMarquee.Visibility == Visibility.Visible)
            CompactAgyMarquee.Resume();
        else
            CompactAgyMarquee.Pause();

        if (showCompactMarquees && CompactSubtitleMarquee.Visibility == Visibility.Visible)
            CompactSubtitleMarquee.Resume();
        else
            CompactSubtitleMarquee.Pause();

        var showExpandedStandard = !specialBanner && !PluginCardOpen
            && state == IslandVisualState.Expanded
            && _shelfMode is null
            && !_airpodsActive
            && !showAgyQuota
            && !showRecentMedia;
        SyncMusicVolume(showRecentMedia || (showExpandedStandard && IsLiveMediaActivity));
        if (showExpandedStandard && ExpandedTitleMarquee.Visibility == Visibility.Visible)
            ExpandedTitleMarquee.Resume();
        else
            ExpandedTitleMarquee.Pause();

        if (showExpandedStandard && ExpandedSubtitleMarquee.Visibility == Visibility.Visible)
            ExpandedSubtitleMarquee.Resume();
        else
            ExpandedSubtitleMarquee.Pause();

        if (showExpandedStandard && BatteryAirPodsLink.Visibility == Visibility.Visible)
            BatteryAirPodsLinkMarquee.Resume();
        else
            BatteryAirPodsLinkMarquee.Pause();

        // Split 优先级：瞬时事件 > 隐私传感器（永不被遮挡）> 里程碑/绿点侧边横幅 > 后台切歌歌名横幅 > AGY 模型名横幅 > AGY 旋转小球 > 后台听歌律动小球
        var effectivePrivacy = EffectivePrivacyStatus;
        var effectiveAgyRunning = ResolveAgyRunning();
        // 隐私 / 静音类轻提示（系统静音、麦克风静音）不只在胶囊态出现：通话时岛体常处于展开 / 灵动点态，
        // 也正是这时最需要确认"我是不是静音了"。非胶囊态它们以 32px 字形小圆的形式出现在 Split 气泡里。
        var wantTransient = !specialBanner && _hasTransient
            && (state == IslandVisualState.Pill || IsPrivacyTransient(_transient));
        var muteHintActive = !specialBanner && !wantTransient && IsMuteHintActive;
        // 胶囊态：静音横幅压过隐私圆点（通话中麦克风圆点常亮，否则横幅永远出不来），几秒后自动让回，
        // 走下面 wantMilestoneBanner 的原有横幅路径。其他态：没有空间放整条横幅，改用与瞬时事件相同的字形小圆。
        var wantHintGlyph = muteHintActive && state != IslandVisualState.Pill;
        _wantHintGlyph = wantHintGlyph;
        var wantPrivacy = !specialBanner && !wantTransient && !muteHintActive && effectivePrivacy.AnyActive;
        if (!specialBanner && !wantTransient && !wantPrivacy && state == IslandVisualState.Pill
            && TryDisplayPluginNotice()) return;
        var wantMilestoneBanner = !specialBanner && !wantTransient && !wantPrivacy && _milestoneBannerActive && !IsViewingMilestoneOwner && state == IslandVisualState.Pill;
        if (SyncMilestoneBannerTimer(wantMilestoneBanner || wantHintGlyph))
            return;
        var wantMediaBanner = !specialBanner && !wantTransient && !wantPrivacy && !wantMilestoneBanner && _mediaBannerActive && !IsOnMediaView && state == IslandVisualState.Pill;
        var wantAgyBanner = !specialBanner && !wantTransient && !wantPrivacy && !wantMilestoneBanner && !wantMediaBanner && effectiveAgyRunning && _agyBannerActive && state == IslandVisualState.Pill;
        var wantAgySpinner = !specialBanner && !wantTransient && !wantPrivacy && !wantMilestoneBanner && !wantMediaBanner && effectiveAgyRunning && !wantAgyBanner && state == IslandVisualState.Pill;
        if (wantAgySpinner)
            SyncAgyContextSplitAlertState();
        else
            AgySplitSpinner.SetAlertTone(AgyContextTone.Unknown);
        var wantMediaPulse = _backgroundMusicOrbEnabled && !specialBanner && !wantTransient && !wantPrivacy && !wantMilestoneBanner && !wantMediaBanner && !wantAgyBanner && !wantAgySpinner && !IsOnMediaView && state == IslandVisualState.Pill && ResolveBackgroundMediaPlaying();
        // Demand cannot depend on AudioPulse.IsAvailable: the capture thread may still be stopped.
        var wantMain = !specialBanner && state == IslandVisualState.Pill && _activity is { HasTransportControls: true };
        if (NeedsMainSpectrum != wantMain || NeedsBackgroundSpectrum != wantMediaPulse)
        {
            NeedsMainSpectrum = wantMain;
            NeedsBackgroundSpectrum = wantMediaPulse;
            AudioDemandChanged?.Invoke();
        }
        var wantSplit = wantTransient || wantHintGlyph || wantPrivacy || wantMilestoneBanner || wantMediaBanner || wantAgyBanner || wantAgySpinner || wantMediaPulse;
        _showPluginSplit = !wantSplit && !specialBanner && state == IslandVisualState.Pill && _pluginSplitValue != null;
        wantSplit |= _showPluginSplit;
        var targetBubbleW = _showPluginSplit ? PluginSplit.Width : wantSplit
            ? ResolveSplitBubbleWidth(wantTransient || wantHintGlyph, wantPrivacy, wantMilestoneBanner, wantMediaBanner, wantAgyBanner, wantAgySpinner, effectivePrivacy)
            : SplitDotSize;

        if (!wantAgySpinner && _agyTasksPopoverOpen)
        {
            CloseAgyTasksPopover(animate: animate);
        }


        double targetWidth, targetHeight, targetRadius;

        if (_welcomeActive)
        {
            targetWidth = ShimaWelcomeView.TargetPillWidth;
            targetHeight = ShimaWelcomeView.TargetPillHeight;
            targetRadius = ShimaWelcomeView.TargetPillHeight / 2.0;
        }
        else if (_updateBannerActive)
        {
            targetWidth = ShimaUpdateView.TargetPillWidth;
            targetHeight = ShimaUpdateView.TargetPillHeight;
            targetRadius = ShimaUpdateView.TargetPillHeight / 2.0;
        }
        else if (_bootGreetingActive)
        {
            targetWidth = _bootGreetingWidth;
            targetHeight = PillHeight;
            targetRadius = PillRadius;
        }
        else
        {
            switch (state)
            {
                case IslandVisualState.Expanded:
                    if (_airpodsActive)
                    {
                        targetWidth = AirPodsCardWidth;
                        targetHeight = AirPodsCardHeight;
                    }
                    else if (PluginCardOpen)
                    {
                        targetWidth = ShelfWidth;
                        targetHeight = _pluginCardHeight;
                    }
                    else if (_shelfMode is not null)
                    {
                        targetWidth = ShelfWidth;
                        targetHeight = _shelfHeight;
                    }
                    else if (showAgyQuota)
                    {
                        targetWidth = AgyQuotaCardWidth;
                        targetHeight = _agyQuotaHeight;
                    }
                    else if (showRecentMedia)
                    {
                        targetWidth = RecentMediaCardWidth;
                        targetHeight = _recentMediaHeight;
                    }
                    else
                    {
                        var usesTallMedia = string.Equals(_activity?.ProviderId, MediaViewId, StringComparison.Ordinal)
                            && _activity?.Progress is not null;
                        targetWidth = _expandedWidth;
                        targetHeight = usesTallMedia ? MediaExpandedHeight : ExpandedHeight;
                        if (targetHeight > ExpandedHeight)
                            SetCanvasHeight(Math.Max(_canvasHeight, ShelfCanvasFor(targetHeight)));
                    }

                    targetRadius = ExpandedRadius;
                    break;

                case IslandVisualState.Pill:
                    if (rrharilOverride)
                    {
                        var (rw, rh, rr) = GetActiveRrharilPillSize();
                        var maxRrW = PillMaxWidth;
                        if (wantSplit)
                        {
                            var winHalf = (CurrentWindowWidth / 2.0) - 8.0;
                            maxRrW = Math.Min(maxRrW, Math.Max(PillMinWidth, (winHalf - SplitGap - targetBubbleW) * 2.0));
                        }
                        targetWidth = Math.Min(rw, maxRrW);
                        targetHeight = rh;
                        targetRadius = rr;
                        break;
                    }
                    if (IsArtistIntroActive && !_artistIntroInHandoff)
                    {
                        var maxExpandedW = PillMaxWidth;
                        if (wantSplit)
                        {
                            var winHalf = (CurrentWindowWidth / 2.0) - 8.0;
                            var maxWidthWithSplit = Math.Max(PillMinWidth, (winHalf - SplitGap - targetBubbleW) * 2.0);
                            maxExpandedW = Math.Min(maxExpandedW, maxWidthWithSplit);
                        }
                        _artistIntroMaxExpandedWidth = maxExpandedW;
                        var (introW, introH) = GetActiveArtistIntroPillSize();
                        targetWidth = Math.Min(introW, maxExpandedW);
                        targetHeight = introH;
                        targetRadius = introH / 2.0;
                        break;
                    }
                    if (inInterlude)
                    {
                        targetWidth = roseOpening ? PillMinWidth : RoseWindow.Diameter;
                        targetHeight = roseOpening ? PillHeightTwoLine : RoseWindow.Diameter;
                        targetRadius = targetHeight / 2;
                        break;
                    }
                    targetWidth = (!_dotMode && _hovering) ? _pillWidth * PeekScale : _pillWidth;
                    var effectivePillCap = PillMaxWidth;
                    if (wantSplit)
                    {
                        var winWidth = CurrentWindowWidth;
                        var winHalf = (winWidth / 2.0) - 8.0;
                        var maxWidthWithSplit = Math.Max(PillMinWidth, (winHalf - SplitGap - targetBubbleW) * 2.0);
                        effectivePillCap = Math.Min(PillMaxWidth, maxWidthWithSplit);
                        if (targetWidth > maxWidthWithSplit) targetWidth = maxWidthWithSplit;
                    }
                    {
                        var (slotLeft, slotRight) = _activity is not null ? CompactSides(_activity) : (0.0, 0.0);
                        UpdateCompactTextSlotWidth(ComputeCompactTextSlotWidth(effectivePillCap, slotLeft, slotRight));
                    }
                    var twoLine = _titleHold.Target > 0.5 && LyricIn.HasSub;
                    targetHeight = twoLine ? PillHeightTwoLine : PillHeight;
                    targetRadius = twoLine ? PillRadiusTwoLine : PillRadius;
                    break;

                default:
                    targetWidth = DotWidth;
                    targetHeight = DotHeight;
                    targetRadius = DotRadius;
                    break;
            }
        }

        ConfigureFeel(state, targetWidth, targetHeight);
        if (_roseExitActive)
        {
            // V1 光虹展幕：宽度舒展略先于高度收拢，沉稳丝滑呼应水平鎏金彩玻光棱
            _width.Configure(210, 24);
            _height.Configure(185, 25);
            _radius.Configure(195, 24.5);
        }
        else if (inInterlude || _roseMix.Current > .001)
        {
            // Damped closure keeps the glass inside the shrinking clip even on an interrupted seek.
            _width.Configure(245, 31);
            _height.Configure(245, 31);
            _radius.Configure(245, 31);
        }

        _width.SetTarget(targetWidth);
        _height.SetTarget(targetHeight);
        _radius.SetTarget(targetRadius);
        if (_toolbarOpen) UpdateWindowHeight();

        if (wantPrivacy && _displayedPrivacy != effectivePrivacy)
        {
            var animateDots = _displayedPrivacy.AnyActive
                && _split.Current > 0.1
                && _privacyGlyphOpacity.Current > 0.1;
            _displayedPrivacy = effectivePrivacy;
            UpdatePrivacyVisualContent(_displayedPrivacy, animateDots);
        }

        if (wantMilestoneBanner)
        {
            _milestoneBannerDisplayed = true;
        }

        if (wantMediaBanner)
        {
            _mediaBannerDisplayed = true;
        }

        if (wantAgyBanner)
        {
            _agyBannerDisplayed = true;
        }

        if (wantAgySpinner)
        {
            _agySpinnerDisplayed = true;
            AgySplitSpinner.SetRunningCount(ResolveAgyRunningCount());
            AgySplitSpinner.SetSpinning(true);
        }

        if (wantMediaPulse)
        {
            _mediaPulseDisplayed = true;
            ApplyMediaSplitSpectrumAccent();
            if (_audio is not null && _mediaPulseOverrideForTest is null)
                MediaSplitSpectrum.SetValues(_audio.Spectrum);
        }

        if (wantTransient && _hintGlyphDisplayed && _transient is not null)
        {
            _hintGlyphDisplayed = false;
            UpdateTransientVisualContent(_transient);
        }
        else if (wantHintGlyph && _activeMilestoneBanner is { } hint)
        {
            _hintGlyphDisplayed = true;
            UpdateHintGlyphVisualContent(hint);
        }

        _split.Configure(wantSplit ? 300 : 340, wantSplit ? 20 : 34);
        _split.SetTarget(wantSplit ? 1 : 0);

        if (wantSplit)
        {
            if (wantMilestoneBanner || wantMediaBanner || wantAgyBanner)
            {
                _splitWidth.Configure(280, 29);
                _milestoneBannerOpacity.Configure(wantMilestoneBanner ? 240 : 520, wantMilestoneBanner ? 31 : 45.6);
                _mediaBannerOpacity.Configure(wantMediaBanner ? 240 : 520, wantMediaBanner ? 31 : 45.6);
                _agyBannerOpacity.Configure(wantAgyBanner ? 240 : 520, wantAgyBanner ? 31 : 45.6);
                _agySpinnerOpacity.Configure(480, 44);
                _mediaPulseOpacity.Configure(480, 44);
            }
            else if ((wantAgySpinner || wantMediaPulse) && _splitWidth.Current > SplitDotSize + 1)
            {
                _splitWidth.Configure(260, 30);
                _milestoneBannerOpacity.Configure(520, 45.6);
                _mediaBannerOpacity.Configure(520, 45.6);
                _agyBannerOpacity.Configure(520, 45.6);
                _agySpinnerOpacity.Configure(wantAgySpinner ? 220 : 480, wantAgySpinner ? 29.7 : 44);
                _mediaPulseOpacity.Configure(wantMediaPulse ? 220 : 480, wantMediaPulse ? 29.7 : 44);
            }
            else if (wantAgySpinner)
            {
                _splitWidth.Configure(280, 29);
                _milestoneBannerOpacity.Configure(
                    (_milestoneBannerDisplayed || _milestoneBannerOpacity.Current > 0.01) ? 520 : 320,
                    (_milestoneBannerDisplayed || _milestoneBannerOpacity.Current > 0.01) ? 45.6 : 35.8);
                _mediaBannerOpacity.Configure(
                    (_mediaBannerDisplayed || _mediaBannerOpacity.Current > 0.01) ? 520 : 320,
                    (_mediaBannerDisplayed || _mediaBannerOpacity.Current > 0.01) ? 45.6 : 35.8);
                _agyBannerOpacity.Configure(
                    (_agyBannerDisplayed || _agyBannerOpacity.Current > 0.01) ? 520 : 320,
                    (_agyBannerDisplayed || _agyBannerOpacity.Current > 0.01) ? 45.6 : 35.8);
                _agySpinnerOpacity.Configure(460, 43);
                _mediaPulseOpacity.Configure(460, 43);
            }
            else
            {
                _splitWidth.Configure(320, 32);
                _milestoneBannerOpacity.Configure(
                    (_milestoneBannerDisplayed || _milestoneBannerOpacity.Current > 0.01) ? 520 : 320,
                    (_milestoneBannerDisplayed || _milestoneBannerOpacity.Current > 0.01) ? 45.6 : 35.8);
                _mediaBannerOpacity.Configure(
                    (_mediaBannerDisplayed || _mediaBannerOpacity.Current > 0.01) ? 520 : 320,
                    (_mediaBannerDisplayed || _mediaBannerOpacity.Current > 0.01) ? 45.6 : 35.8);
                _agyBannerOpacity.Configure(
                    (_agyBannerDisplayed || _agyBannerOpacity.Current > 0.01) ? 520 : 320,
                    (_agyBannerDisplayed || _agyBannerOpacity.Current > 0.01) ? 45.6 : 35.8);
                _agySpinnerOpacity.Configure(460, 43);
                _mediaPulseOpacity.Configure(460, 43);
            }

            if (_split.Current <= 0.01)
            {
                _splitWidth.SnapTo(targetBubbleW);
                _transientGlyphOpacity.SnapTo(wantTransient || wantHintGlyph ? 1 : 0);
                _privacyGlyphOpacity.SnapTo(wantPrivacy ? 1 : 0);
                _milestoneBannerOpacity.SnapTo(wantMilestoneBanner ? 1 : 0);
                _mediaBannerOpacity.SnapTo(wantMediaBanner ? 1 : 0);
                _agyBannerOpacity.SnapTo(wantAgyBanner ? 1 : 0);
                _agySpinnerOpacity.SnapTo(wantAgySpinner ? 1 : 0);
                _mediaPulseOpacity.SnapTo(wantMediaPulse ? 1 : 0);
            }
            else
            {
                _splitWidth.SetTarget(targetBubbleW);
                _transientGlyphOpacity.SetTarget(wantTransient || wantHintGlyph ? 1 : 0);
                _privacyGlyphOpacity.SetTarget(wantPrivacy ? 1 : 0);
                _milestoneBannerOpacity.SetTarget(wantMilestoneBanner ? 1 : 0);
                _mediaBannerOpacity.SetTarget(wantMediaBanner ? 1 : 0);
                _agyBannerOpacity.SetTarget(wantAgyBanner ? 1 : 0);
                _agySpinnerOpacity.SetTarget(wantAgySpinner ? 1 : 0);
                _mediaPulseOpacity.SetTarget(wantMediaPulse ? 1 : 0);
            }
        }

        if (_airpodsActive)
        {
            _compactOpacity.Configure(560, 47.3);
            _expandedOpacity.Configure(560, 47.3);
            _airpodsOpacity.Configure(560, 47.3);
        }
        else
        {
            _compactOpacity.Configure(320, 30);
            _expandedOpacity.Configure(200, 28);
            _airpodsOpacity.Configure(460, 42.9);
        }
        _compactOpacity.SetTarget(!specialBanner && state == IslandVisualState.Pill ? 1 : 0);
        _expandedOpacity.SetTarget(showExpandedStandard ? 1 : 0);
        _pluginCardOpacity.SetTarget(!specialBanner && PluginCardOpen ? 1 : 0);
        SyncExpandedClock();

        if (_welcomeActive) _welcomeOpacity.Configure(260, 32.25);
        else _welcomeOpacity.Configure(420, 41);
        _welcomeOpacity.SetTarget(_welcomeActive ? 1 : 0);

        if (_updateBannerActive) _updateBannerOpacity.Configure(260, 32.25);
        else _updateBannerOpacity.Configure(420, 41);
        _updateBannerOpacity.SetTarget(!_welcomeActive && _updateBannerActive ? 1 : 0);

        if (_bootGreetingActive) _bootGreetingOpacity.Configure(240, 31);
        else _bootGreetingOpacity.Configure(360, 38);
        _bootGreetingOpacity.SetTarget(!_welcomeActive && !_updateBannerActive && _bootGreetingActive ? 1 : 0);

        if (_shelfMode is not null) _shelfOpacity.Configure(150, 24.5);
        else _shelfOpacity.Configure(380, 39);
        _shelfOpacity.SetTarget(!specialBanner && _shelfMode is not null ? 1 : 0);

        _airpodsOpacity.SetTarget(!specialBanner && _airpodsActive ? 1 : 0);

        if (showAgyQuota) _agyQuotaOpacity.Configure(180, 26.8);
        else _agyQuotaOpacity.Configure(380, 39);
        _agyQuotaOpacity.SetTarget(showAgyQuota ? 1 : 0);

        if (showRecentMedia) _recentMediaOpacity.Configure(180, 26.8);
        else _recentMediaOpacity.Configure(380, 39);
        _recentMediaOpacity.SetTarget(showRecentMedia ? 1 : 0);

        SetSenseHitTargetActive(HoverZone, state == IslandVisualState.Dot
            || (_dotMode && state == IslandVisualState.Pill && (_hovering || _dotHoverEngaged)));
        UpdateProgressThumbTarget();
        if (showExpandedStandard)
            RefreshProgress(syncSplitSpinner: false);
        SyncProgressTimer();

        if (animate)
        {
            if (AnyAnimationActive()) HookRender();
            else ApplyVisuals();
        }
        else
        {
            foreach (var spring in _allSprings) spring.SnapTo(spring.Target);
            Chart.SnapToTarget();
            if (_artworkFadeActive)
                EndArtworkFade(hasArtwork: _renderedArtwork is not null, hasGlyph: !string.IsNullOrEmpty(_activity?.Glyph));
            if (_mediaBannerArtFadeActive)
                EndMediaBannerArtFade(hasArtwork: _mediaBannerRenderedArtwork is not null);
            if (_shelfSwapActive) EndShelfSwapTransition();
            if (_milestoneBannerSwapActive) EndMilestoneBannerSwapTransition();
            if (_mediaBannerSwapActive) EndMediaBannerSwapTransition();
            if (_agyBannerSwapActive) EndAgyBannerSwapTransition();
            _progressDirty = true;
            _airpodsPodDirty = true;
            _privacyDotsDirty = true;
            if (IsPulsing || IsScrolling || IsLyricScrolling || IsAgyAnimating || IsAgyTaskSheenAnimating || LyricFxMoving) HookRender();
            else UnhookRender();
        }

        UpdateHoverZoneScale(Math.Max(1, _width.Current), Math.Max(1, _height.Current));

        if (_dotMode && _dotHoverEngaged && state == IslandVisualState.Pill && !_hovering && !_dotLeaveTimer.IsEnabled)
        {
            _dotLeaveTimer.Start();
        }
    }

    /// <summary>
    /// 形变手感。三个维度**刻意不同步** —— 这是"流体"与"整体缩放"的分界线：
    /// 参数一致时形状全程是等比胶囊，每一帧都只是上一帧的放大版，看着硬；
    /// 错开之后形变中途会经过一个被拉伸或挤压的中间形态，那才是液体铺开的样子。
    ///
    /// 错峰方向跟着形变方向走：
    ///   变大 —— 宽度先冲出去，高度慢半拍跟上（水先铺开，再涌起来）
    ///   变小 —— 高度先塌下去，宽度慢半拍收拢
    ///            （反过来会在中途得到一个窄而高的方块，非常难看）
    ///
    /// 刚度决定快慢（ω = √k），阻尼比决定弹不弹：
    /// ζ = damping / (2√stiffness)，首次超调约 exp(-πζ/√(1-ζ²)) ——
    ///   0.55 → 13%    0.62 → 8%    0.70 → 5%    0.76 → 3%    0.88 → 1%
    /// 原先三个维度统一用 0.88，那 1% 肉眼根本看不出来，所以形变一直是"到位就停"。
    /// </summary>
    private void ConfigureFeel(IslandVisualState state, double targetWidth, double targetHeight)
    {
        // 首次启动欢迎胶囊：慢节奏优雅舒展曲线（~1.1s 丝滑收敛），与 ShimaWelcomeView 的 1.15s Bloom 节拍精准贴合
        if (_welcomeActive)
        {
            _width.Configure(68, 13.5);
            _height.Configure(64, 13.2);
            _radius.Configure(66, 13.4);
            return;
        }

        // 启动发现更新手写胶囊：与欢迎胶囊同源的有机弹簧舒展（~0.42s 到位，轻柔呼吸感）
        if (_updateBannerActive)
        {
            _width.Configure(118, 17.5);
            _height.Configure(112, 17.2);
            _radius.Configure(115, 17.4);
            return;
        }

        // 艺人专属开场（AW-2 / K01 绯樱星轨 / M04 青瓷折光）：与欢迎页同源的从容舒展（ω≈11.0, ζ≈0.80），交接阶段利落回弹至歌名胶囊（ω≈11.4, ζ≈0.74）
        if (IsArtistIntroActive)
        {
            var stiffness = _artistIntroInHandoff ? 130.0 : 120.0;
            var damping = _artistIntroInHandoff ? 16.9 : 17.6;
            _width.Configure(stiffness, damping);
            _height.Configure(stiffness, damping);
            _radius.Configure(stiffness, damping);
            return;
        }

        // AirPods 弹窗：高刚度近同步流体展开，秒弹出不粘滞（避免先横拉出空黑框、内容再慢半拍冒出来）
        if (_airpodsActive && state == IslandVisualState.Expanded)
        {
            _width.Configure(460, 31);    // ζ≈0.72
            _height.Configure(420, 30);   // ζ≈0.73
            _radius.Configure(440, 30);   // ζ≈0.72
            return;
        }

        // AGY 卡片内切换账号仅改变高度（宽度恒为 440）：
        // 避免走到退场高弹性曲线产生生硬的垂直回弹，改用与原版岛一致的丝滑临界阻尼液态曲线，
        // 升/降两向节奏完全对称，配合顶边锚定与快照交叉淡化实现原生流体形变。
        if ((PluginCardOpen || _agyQuotaCardShown || _shelfMode is not null)
            && state == IslandVisualState.Expanded
            && Math.Abs(targetWidth - _width.Current) < 1.0
            && Math.Abs(targetHeight - _height.Current) > 0.5)
        {
            _width.Configure(300, 31);    // ζ≈0.895
            _height.Configure(300, 31);   // ζ≈0.895，丝滑收敛、几乎零回弹抖动
            _radius.Configure(300, 31);
            return;
        }

        // 灵动点模式悬停展开（Dot → Pill）：阻尼比 ζ≈0.72–0.78，响应利落且收敛顺滑、无剧烈边缘回弹；
        // 灵动点模式收回（Pill → Dot）：近临界阻尼 ζ≈0.88–0.92，高度先折回、零反跳，避免边缘扫过光标误重触。
        if (_dotMode && state == IslandVisualState.Pill && _height.Current < PillHeight - 2)
        {
            _width.Configure(300, 25);    // ζ≈0.72
            _height.Configure(260, 25);   // ζ≈0.78
            _radius.Configure(280, 25);   // ζ≈0.75
            return;
        }

        if (_dotMode && state == IslandVisualState.Dot)
        {
            _width.Configure(230, 28);    // ζ≈0.92  顺滑收拢不过冲
            _height.Configure(290, 30);   // ζ≈0.88  高度先收，保持胶囊比例
            _radius.Configure(260, 29);   // ζ≈0.90
            return;
        }

        // 入场（细横条 → 胶囊/卡片）是个"冒出来"的动作，比日常形变更跳
        if (state != IslandVisualState.Dot && _height.Current <= DotHeight + 1)
        {
            _width.Configure(300, 19);    // ζ=0.55
            _height.Configure(250, 19);   // ζ=0.60
            _radius.Configure(270, 20);   // ζ=0.61
            return;
        }

        // 用宽高之和判断整体方向，而不是各维度分别判断 ——
        // 宽增高减时分别判断会让两个维度取到相反的错峰顺序，形变就散了
        if (targetWidth + targetHeight > _width.Current + _height.Current)
        {
            _width.Configure(260, 20);    // ζ=0.62  快而弹，先冲出去
            _height.Configure(190, 21);   // ζ=0.76  慢半拍跟上
            _radius.Configure(215, 21);   // ζ=0.72  居中，跟着高度走但略快，中途更饱满
        }
        else
        {
            _width.Configure(200, 25);    // ζ=0.88  慢半拍收拢，几乎不过冲
            _height.Configure(270, 23);   // ζ=0.70  快而弹，先塌下去
            _radius.Configure(240, 23);   // ζ=0.74
        }
    }

    // ================= 渲染循环 =================

    /// <summary>供单元测试检查渲染循环是否已挂接（验证空闲 0 CPU 摘除）。</summary>
    internal bool IsRenderHooked => _renderHooked;

    /// <summary>供单元测试检查晚到/热替换封面独立淡入是否正在运行。</summary>
    internal bool IsArtworkFadeActive => _artworkFadeActive;

    /// <summary>供单元测试读取底部进度条当前插值比例（0..1）。</summary>
    internal double CurrentProgressRatio => _progressSpring.Current;

    /// <summary>供单元测试检查底部进度条是否仍在平滑滑移。</summary>
    internal bool IsProgressAnimating => !_progressSpring.IsAtRest;

    /// <summary>天气 12h 柱状图是否仍在平滑插值。</summary>
    internal bool IsChartAnimating => Chart.IsAnimating && ChartPanel.Visibility == Visibility.Visible;

    /// <summary>供单元测试检查右侧 Split 气泡内的白色旋转指示器状态。</summary>
    internal AgySplitSpinner AgySpinner => AgySplitSpinner;

    /// <summary>右侧 Split 气泡当前是否显示 AGY 运行态旋转小球。</summary>
    internal bool IsAgySpinnerDisplayed => _agySpinnerDisplayed;

    /// <summary>右侧 Split 气泡弹簧当前宽度（DIP），供单元测试验证胶囊展开与收缩至 32px。</summary>
    internal double CurrentSplitWidth => _splitWidth.Current;

    /// <summary>主岛体弹簧当前宽度（DIP），供单元测试验证不被右侧模型横幅挤压。</summary>
    internal double CurrentWidth => _width.Current;

    /// <summary>供单元测试读取主岛体目标宽度（DIP），校验灵动点悬停无 PeekScale 跳变。</summary>
    internal double TargetWidthForTest => _width.Target;

    /// <summary>供单元测试读取当前视觉状态（Dot / Pill / Expanded）。</summary>
    internal IslandVisualState CurrentVisualState => ComputeState();

    /// <summary>供单元测试检查灵动点模式悬停是否已锁定展开（含离场宽限期内）。</summary>
    internal bool IsDotHoverEngaged => _dotHoverEngaged;

    /// <summary>供单元测试检查灵动点离场宽限计时器是否处于运行态。</summary>
    internal bool IsDotLeaveTimerRunning => _dotLeaveTimer.IsEnabled;

    internal static bool CanHoverAutoExpand(
        bool hoverAutoExpandEnabled,
        bool isClosed,
        bool suppressedUntilLeave,
        bool expanded,
        bool hasActivity,
        bool welcomeActive,
        bool updateBannerActive,
        bool bootGreetingActive,
        bool airpodsActive,
        bool agyQuotaDemoActive,
        bool recentMediaActive,
        bool shelfActive,
        bool toolbarOpen)
        => hoverAutoExpandEnabled
            && !isClosed
            && !suppressedUntilLeave
            && !expanded
            && hasActivity
            && !welcomeActive
            && !updateBannerActive
            && !bootGreetingActive
            && !airpodsActive
            && !agyQuotaDemoActive
            && !recentMediaActive
            && !shelfActive
            && !toolbarOpen;

    private bool CanScheduleHoverAutoExpand()
        => CanHoverAutoExpand(
            hoverAutoExpandEnabled: _hoverAutoExpand,
            isClosed: _isClosed,
            suppressedUntilLeave: _hoverAutoExpandSuppressedUntilLeave,
            expanded: _expanded,
            hasActivity: _activity is not null,
            welcomeActive: _welcomeActive,
            updateBannerActive: _updateBannerActive,
            bootGreetingActive: _bootGreetingActive,
            airpodsActive: _airpodsActive,
            agyQuotaDemoActive: _agyQuotaDemoActive,
            recentMediaActive: _recentMediaActive,
            shelfActive: PluginCardOpen || _shelfMode is not null,
            toolbarOpen: _toolbarOpen)
        && ComputeState() != IslandVisualState.Expanded;

    private bool TryExpandImmediatelyOnHover()
    {
        if (!CanScheduleHoverAutoExpand()) return false;

        if (_dotMode)
        {
            _dotHoverEngaged = true;
            _dotCollapseStartedMs = null;
            _dotLeaveTimer.Stop();
        }

        _expanded = true;
        _collapseTimer.Stop();
        ApplyState(animate: true);
        return true;
    }

    /// <summary>切换「悬停自动展开」模式。开启时若指针正悬停在岛体上则立刻展开。</summary>
    public void SetHoverAutoExpand(bool enabled)
    {
        _hoverAutoExpand = enabled;
        _hoverAutoExpandSuppressedUntilLeave = false;
        if (!enabled) return;

        if (_hovering)
        {
            TryExpandImmediatelyOnHover();
        }
    }

    internal bool IsHoverAutoExpandEnabledForTest => _hoverAutoExpand;
    internal bool IsHoverAutoExpandSuppressedForTest => _hoverAutoExpandSuppressedUntilLeave;

    /// <summary>供单元测试检查感应区命中开关状态。</summary>
    internal bool IsHoverZoneHitTestVisible => HoverZone.IsHitTestVisible;

    /// <summary>供单元测试读取感应区当前缩放后的逻辑宽高（DIP）。</summary>
    internal Size CurrentHoverZoneSizeForTest => new(HoverScale.ScaleX * HitBase, HoverScale.ScaleY * HitBase);

    /// <summary>供单元测试注入确定性的窗口 DIP 光标坐标（null 表示走真实 Win32 GetCursorPos）。</summary>
    internal Func<Point?>? CursorPositionOverrideForTest
    {
        get => _cursorPositionOverrideForTest;
        set => _cursorPositionOverrideForTest = value;
    }

    /// <summary>供单元测试注入确定性的单调毫秒时钟（null 表示使用 Environment.TickCount64）。</summary>
    internal Func<long>? ClockMsOverrideForTest
    {
        get => _clockMsOverrideForTest;
        set => _clockMsOverrideForTest = value;
    }

    internal void SimulatePointerEnterForTest(bool fromZone) => OnPointerEnter(fromZone);
    internal void SimulatePointerLeaveForTest(bool fromZone) => OnPointerLeave(fromZone);
    internal void SimulatePointerMoveForTest() => OnPointerMove();
    internal void TriggerDotLeaveGraceTickForTest() => OnDotLeaveGraceTick();
    internal bool IsCollapseTimerRunningForTest => _collapseTimer.IsEnabled;
    internal TimeSpan CollapseTimerIntervalForTest => _collapseTimer.Interval;
    internal void TriggerCollapseTimerTickForTest() => OnCollapseTimerTick();
    internal void SetDraggingVolumeForTest(bool dragging)
    {
        _draggingVolume = dragging && _volumeStrips.Length > 0 ? _volumeStrips[0].Level : null;
        if (dragging)
            _collapseTimer.Stop();
        else if (_expanded && !IsInteractionPreventingAutoCollapse())
            ScheduleAutoCollapse(LeaveCollapseDelay);
    }
    internal void SetDraggingOutForTest(bool dragging) => _draggingOut = dragging;

    private bool ResolveAgyRunning()
    {
        if (_agyRunningOverride is { } forced) return forced;
        if (_agyQuota is { IsRunning: true }) return true;
        if (_agyQuotaDemoActive && !_agyQuotaDemoUseLive && _agyQuotaDemoSnapshot is { Running.Count: > 0 })
            return true;
        return false;
    }

    private int ResolveAgyRunningCount()
    {
        if (!ResolveAgyRunning()) return 0;
        if (_agyRunningCountOverride is { } forcedCount) return Math.Max(0, forcedCount);
        if (_agyQuotaDemoActive && !_agyQuotaDemoUseLive)
            return _agyQuotaDemoSnapshot?.Running.Count ?? 0;
        return _agyQuota?.CurrentSnapshot?.Running.Count ?? 0;
    }

    private void SyncAgySplitSpinnerState()
    {
        if (_isClosed || _inApplyState) return;

        var running = ResolveAgyRunning();
        if (!running && (_wasAgyRunningForBanner || _agyBannerActive || _knownRunningModels.Count > 0))
        {
            ResetAgyBannerState();
        }

        var alertChanged = SyncAgyContextSplitAlertState();

        var state = ComputeState();
        var wantMilestone = !_hasTransient
            && !EffectivePrivacyStatus.AnyActive
            && _milestoneBannerActive
            && !IsViewingMilestoneOwner
            && state == IslandVisualState.Pill;
        var wantMediaBanner = !_hasTransient
            && !EffectivePrivacyStatus.AnyActive
            && !wantMilestone
            && _mediaBannerActive
            && !IsOnMediaView
            && state == IslandVisualState.Pill;
        var wantBanner = !_hasTransient
            && !EffectivePrivacyStatus.AnyActive
            && !wantMilestone
            && !wantMediaBanner
            && running
            && _agyBannerActive
            && state == IslandVisualState.Pill;
        var wantSpinner = !_hasTransient
            && !EffectivePrivacyStatus.AnyActive
            && !wantMilestone
            && !wantMediaBanner
            && running
            && !wantBanner
            && state == IslandVisualState.Pill;

        if (wantSpinner)
        {
            AgySplitSpinner.SetRunningCount(ResolveAgyRunningCount());
        }
        else if (_agyTasksPopoverOpen)
        {
            CloseAgyTasksPopover(animate: true);
        }

        var wantMediaPulse = _backgroundMusicOrbEnabled
            && !_hasTransient
            && !EffectivePrivacyStatus.AnyActive
            && !wantMilestone
            && !wantMediaBanner
            && !wantBanner
            && !wantSpinner
            && !IsOnMediaView
            && state == IslandVisualState.Pill
            && ResolveBackgroundMediaPlaying();

        var bannerSynced = wantBanner == (_agyBannerDisplayed && _agyBannerOpacity.Target > 0.5 && _split.Target > 0.5);
        var spinnerSynced = wantSpinner == (_agySpinnerDisplayed && _agySpinnerOpacity.Target > 0.5 && _split.Target > 0.5);
        var targetSpinnerWidth = wantSpinner && _agyContextAlertActive ? Math.Max(SplitDotSize, _agyContextAlertBubbleWidth) : SplitDotSize;
        var spinnerWidthSynced = !wantSpinner || Math.Abs(_splitWidth.Target - targetSpinnerWidth) <= 0.5;
        var mediaPulseSynced = wantMediaPulse == (_mediaPulseDisplayed && _mediaPulseOpacity.Target > 0.5 && _split.Target > 0.5);

        if (!bannerSynced || !spinnerSynced || !spinnerWidthSynced || !mediaPulseSynced || alertChanged)
        {
            ApplyState(animate: true);
        }
        else if ((wantSpinner && IsAgyAnimating) || (wantMediaPulse && IsMediaSplitPulsing))
        {
            if (!_renderHooked) HookRender();
        }
    }

    /// <summary>供单元测试直接注入活动（与调度器 WinnerChanged 走同一 SetActivity 路径）。</summary>
    internal void SetActivityForTest(IslandActivity? activity, bool? agyRunningOverride = null, int? agyRunningCountOverride = null)
    {
        _agyRunningOverride = agyRunningOverride;
        _agyRunningCountOverride = agyRunningOverride == false ? 0 : agyRunningCountOverride;
        if (agyRunningOverride == false) ResetAgyBannerState();
        SetActivity(activity);
    }

    /// <summary>供单元测试显式切换 AGY 运行状态（驱动右侧白色旋转小球弹出/收回与渲染循环挂接/摘除）。</summary>
    internal void SetAgyRunningForTest(bool running, int? runningCount = null)
    {
        _agyRunningOverride = running;
        _agyRunningCountOverride = running ? runningCount : 0;
        if (!running) ResetAgyBannerState();
        ApplyState(animate: true);
    }

    private bool HasMovingSprings()
    {
        foreach (var spring in _allSprings)
        {
            if (!spring.IsAtRest) return true;
        }
        return false;
    }

    private bool AnyAnimationActive() =>
        HasMovingSprings()
        || LyricFxMoving
        || IsPulsing
        || IsScrolling
        || IsLyricScrolling
        || IsAgyAnimating
        || IsAgyTaskSheenAnimating
        || IsMarqueeScrolling
        || IsChartAnimating;

    private MarqueeText[] _marquees = [];

    /// <summary>
    /// 5 个跑马灯统一由主渲染循环驱动（遵循限帧分频），不再各自挂接 CompositionTarget.Rendering 逐 vsync 重绘；
    /// 任一跑马灯转入滚动时唤醒主循环。
    /// </summary>
    private void InitMarqueeDriver()
    {
        _marquees =
        [
            CompactAgyMarquee, CompactSubtitleMarquee, ExpandedTitleMarquee, ExpandedSubtitleMarquee, BatteryAirPodsLinkMarquee,
        ];
        foreach (var m in _marquees)
        {
            m.DrivenExternally = true;
            m.FramesRequested += OnMarqueeFramesRequested;
        }
    }

    private void OnMarqueeFramesRequested()
    {
        if (!_renderHooked) HookRender();
    }

    /// <summary>是否有跑马灯正在可见地滚动（需要持续渲染）。</summary>
    private bool IsMarqueeScrolling
    {
        get
        {
            foreach (var m in _marquees)
            {
                if (m.NeedsFrames) return true;
            }

            return false;
        }
    }

    private void StepMarquees(double dt)
    {
        foreach (var m in _marquees)
            m.Step(dt);
    }

    /// <summary>供单元测试确定性推进一帧渲染循环（与 OnRendering 共用同一 StepFrame 与摘除判据）。</summary>
    internal void StepRenderFrameForTest(double dtSeconds)
    {
        if (_renderingSuspended || _isClosed) return;
        var morphing = HasMovingSprings() || IsChartAnimating;
        StepFrame(dtSeconds, morphing, slowTail: false);
    }

    private bool _renderingSuspended;
    private bool _restoringVisuals;
    private bool _hiddenForFullscreen;
    private bool _manuallyHidden;

    /// <summary>用户是否通过托盘「隐藏灵动岛」开关主动暂时隐藏岛体（仅当前会话生效，不落盘）。</summary>
    public bool IsManuallyHidden => _manuallyHidden;

    /// <summary>主动隐藏态变更时触发，用于同步托盘菜单开关与顶栏状态徽章。</summary>
    public event Action<bool>? ManuallyHiddenChanged;

    /// <summary>
    /// 切换岛体主动隐藏态：开启时立即收起浮层、挂起渲染与音频采集（0% CPU）并隐藏主窗，
    /// 期间全屏退出、切歌与看门狗均不会擅自把岛体顶回前台；关闭时若当前无全屏独占则立刻恢复可见。
    /// </summary>
    public void SetManuallyHidden(bool hidden)
    {
        if (_isClosed || _manuallyHidden == hidden) return;

        _manuallyHidden = hidden;

        if (hidden)
        {
            _hiddenForFullscreen = false;
            _zoneHover = false;
            _bodyHover = false;
            _hoverAutoExpandSuppressedUntilLeave = false;
            _dotLeaveTimer.Stop();
            _dotHoverEngaged = false;
            _collapseTimer.Stop();
            _expanded = false;
            CancelMusicSeek();
            if (_toolbarOpen) SetToolbarOpen(false);
            ClearCompetingOverlaysFor(OverlayTarget.StandardActivity);
            ApplyState(animate: false);

            // 先置 ManualHide 立即停转渲染循环、音频采集与看门狗，再隐藏主窗（避免离屏测试与实窗出现二次切换）
            _powerState.Set(VisualPauseReason.ManualHide, true);
            if (Visibility != Visibility.Hidden)
            {
                Visibility = Visibility.Hidden;
                SyncBackdropSamplingTimer();
            }
        }
        else
        {
            var shouldYield = _hwnd != IntPtr.Zero && ShouldYieldAtTarget();
            if (shouldYield)
            {
                _hiddenForFullscreen = true;
                _powerState.Set(VisualPauseReason.Fullscreen, true);
            }
            else
            {
                _hiddenForFullscreen = false;
                _powerState.Set(VisualPauseReason.Fullscreen, false);
                if (Visibility != Visibility.Visible)
                {
                    if (_hwnd != IntPtr.Zero && _monitorTargetMode == MonitorTargetMode.FollowCursor)
                        Reposition();
                    Visibility = Visibility.Visible;
                    if (_hwnd != IntPtr.Zero)
                    {
                        Reposition();
                        WindowInterop.ReassertTopmost(this);
                    }
                    SyncBackdropSamplingTimer();
                }
            }

            _powerState.Set(VisualPauseReason.ManualHide, false);
        }

        ManuallyHiddenChanged?.Invoke(hidden);
    }

    internal void SetVisualPauseForTest(VisualPauseReason reason, bool active) => _powerState.Set(reason, active);

    private void OnVisualPauseChanged(VisualPauseReason previous, VisualPauseReason current)
    {
        if (_isClosed || current == previous) return;
        // Settings follows the desktop, not the island's own fullscreen policy.
        var wasDesktopPaused = (previous & VisualPauseReason.Desktop) != 0;
        if (wasDesktopPaused != _powerState.DesktopPaused)
        {
            if (_powerState.DesktopPaused)
            {
                _guardTimer.Stop();
                SetRenderingSuspended(true);
                ClearDesktopNotifications();
            }
            else if (IsLoaded && _hwnd != IntPtr.Zero)
            {
                // Recheck the target screen before releasing the last pause bit.
                // Visibility changes can synchronously re-enter this callback.
                ApplyFullscreenYield(ShouldYieldAtTarget());
                _guardTimer.Start();
            }
            DesktopSuspensionChanged?.Invoke(_powerState.DesktopPaused);
        }
        SetRenderingSuspended(_powerState.Reasons != VisualPauseReason.None);
    }

    private void SetRenderingSuspended(bool suspended)
    {
        if (_renderingSuspended == suspended || _isClosed) return;
        _renderingSuspended = suspended;
        if (suspended)
        {
            UnhookRender();
            _progressTimer.Stop();
            StopFollowCursorTimer();
            StopExpandedClock();
            StopAgyQuotaTickTimer();
            SyncBackdropSamplingTimer();
            SetChildRenderingSuspended(true);
            VisualSuspensionChanged?.Invoke(true);
            if (_isMusicSeeking) CancelMusicSeek();
            CloseAgyTasksPopover();
            _contentSwapGeneration++;
            if (_snapshotActive) EndContentTransition();
            if (_mediaBannerSwapActive) EndMediaBannerSwapTransition();
            if (_agyBannerSwapActive) EndAgyBannerSwapTransition();
            if (_milestoneBannerSwapActive) EndMilestoneBannerSwapTransition();
            FinishArtistIntro(reapplyState: false);
            FinishRoseExit(restoreCompactVisuals: true);
            FinishKineticTitleToLyric();
            FinishEcho();
            return;
        }

        // Read the current winner once. Never replay UI work queued while hidden.
        _restoringVisuals = true;
        try
        {
            _clockProvider?.RefreshSystemTime();
            _shelfStore?.EvictExpired();
            VisualSuspensionChanged?.Invoke(false);
            if (_scheduler is not null) SetActivitySet(_scheduler.PeekSet());
            else ApplyState(animate: true);
            RefreshProgress();
            SyncExpandedClock();
            SyncFollowCursorTimer();
            SyncProgressTimer();
            if (IsAgyQuotaCardVisible)
            {
                OnAgyQuotaTick(null, EventArgs.Empty);
                StartAgyQuotaTickTimer();
            }
            if (IsLoaded) EnsureCentered();
            SyncBackdropSamplingTimer();
            ScheduleFastBackdropSample(displayChanged: true);
        }
        finally
        {
            _restoringVisuals = false;
            if (!_renderingSuspended && !_isClosed) SetChildRenderingSuspended(false);
        }
        if (AnyAnimationActive()) HookRender();
    }

    private void ClearDesktopNotifications()
    {
        // Fullscreen alone may still show the most recent track on return.
        // Lock/off/suspend must never accumulate notifications for a later session.
        CloseAirPodsCard();
        DismissMediaBannerIfActive();
        StopAgyBannerTimer();
        _agyBannerActive = false;
        StopMilestoneBannerTimer();
        _pluginNotices.ClearPending();
        _milestoneBannerQueue.Clear();
        if (_milestoneBannerActive) AdvanceMilestoneBannerQueue();
    }

    private void SetChildRenderingSuspended(bool suspended)
    {
        WelcomeView.SetRenderingSuspended(suspended);
        UpdateView.SetRenderingSuspended(suspended);
        CompactRollingClock.SetRenderingSuspended(suspended);
        ExpandedRollingClock.SetRenderingSuspended(suspended);
    }

    private bool _firstRenderFrameAfterHook;

    private void HookRender()
    {
        if (_renderHooked || _renderingSuspended || _restoringVisuals || _isClosed) return;
        _renderHooked = true;
        _firstRenderFrameAfterHook = true;
        _pendingDt = 0;
        _skipCounter = 999;   // 首帧立即渲染，不等分频攒数
        _frameClock.Restart();
#if DEBUG
        // 每次形变重新统计。不能靠 OnRendering 的 else 分支重置 ——
        // 弹簧一静止渲染回调就被摘掉了，那个分支根本轮不到执行，
        // 于是两次形变的帧数会累加到一起。
        _morphActive = false;
#endif
        CompositionTarget.Rendering += OnRendering;
    }

    private void UnhookRender()
    {
        if (!_renderHooked) return;
        _renderHooked = false;
        CompositionTarget.Rendering -= OnRendering;
        _frameClock.Stop();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_renderHooked) return;
        var rawDt = _frameClock.Elapsed.TotalSeconds;
        _frameClock.Restart();
        // 刚挂接渲染循环的首帧夹紧到 1/60s，杜绝唤醒/冷启首帧因前序布局耗时直接跳帧瞬移
        if (_firstRenderFrameAfterHook)
        {
            _firstRenderFrameAfterHook = false;
            if (rawDt > 1.0 / 60.0) rawDt = 1.0 / 60.0;
        }
        _pendingDt += rawDt;

        // vsync 周期估计：最近 9 次回调间隔的**中位数**。
        // Rendering 回调并不严格一 vsync 一次，间隔向两个方向都会撒野：
        // 刚挂上回调时第一次几乎立刻到（≈0ms，曾把"衰减最小值"方案咬死，
        // 除数算到几百、渲染一停一秒多）；补偿调度又会提前到 2.5–3.3ms；
        // 渲染帧自己的耗时则把间隔拖长到 5ms+。均值和最值都会被这些离群值
        // 拽偏，中位数对两侧都免疫。
        if (rawDt > 0.001 && rawDt < 0.05)
        {
            _dtWindow[_dtIndex] = rawDt;
            _dtIndex = (_dtIndex + 1) % _dtWindow.Length;
            if (_dtFill < _dtWindow.Length) _dtFill++;
        }

        var vsyncPeriod = 0.0;
        if (_dtFill == _dtWindow.Length)
        {
            Span<double> sorted = stackalloc double[9];
            _dtWindow.CopyTo(sorted);
            sorted.Sort();
            vsyncPeriod = sorted[4];
        }

        // 判断用"当前有没有弹簧或柱状图插值还没静止"，而不是上一帧的结论：
        // 用上一帧的话，形变第一帧会按律动档多等一个间隔才动，开头凭空一顿。
        var morphing = HasMovingSprings() || IsChartAnimating;

        // 限帧按 vsync 整数倍**分频**，绝不拿绝对时间当阈值卡：
        // 阈值一旦接近 vsync 周期，浮点抖动会让约一半回调恰好落在阈值下方被跳过，
        // 帧率减半且节奏不均（实测限 240 反而只剩 92fps，而不限帧有 194fps）。
        // 分频锁在回调流本身上，间隔恒为整数个 vsync，节奏均匀。
        // 全岛所有活动动效（形变、歌词特效、滚屏、AGY 旋转环与任务扫光、跑马灯、频谱律动）均保持 ≥120fps 原生满帧，
        // 且取消弹簧收尾半帧率降频，全程丝滑到底；所有动画归稳后立即摘除回调保持空闲 0% CPU。
        var target = ResolveTargetFps(
            morphing,
            LyricFxMoving,
            IsScrolling,
            IsLyricScrolling,
            _kineticActive || IsArtistIntroActive || IsRrharilShowAnimating || _roseExitActive,
            IsAgyAnimating,
            IsAgyTaskSheenAnimating,
            IsMarqueeScrolling);
#if DEBUG
        if (FpsOverride == 0) target = 0;                  // 0 = 不限帧，做 A/B 用
        else if (FpsOverride > 0) target = FpsOverride;
#endif
        var divisor = ComputeRenderDivisor(vsyncPeriod, target);

#if DEBUG
        _lastDivisor = divisor;
#endif
        if (++_skipCounter < divisor) return;
        _skipCounter = 0;

        var dt = Math.Min(_pendingDt, 1.0 / 24.0);
        _pendingDt = 0;

        StepFrame(dt, morphing, slowTail: false);
    }

    internal static double ResolveTargetFps(
        bool morphing,
        bool lyricFxMoving,
        bool isScrolling,
        bool isLyricScrolling,
        bool isKineticOrAwIntro,
        bool isAgyAnimating,
        bool isAgyTaskSheenAnimating,
        bool isMarqueeScrolling)
        => (morphing || lyricFxMoving || isScrolling || isLyricScrolling || isKineticOrAwIntro)
            ? MorphTargetFps
            : (isAgyAnimating || isAgyTaskSheenAnimating || isMarqueeScrolling)
                ? AgyGlyphTargetFps
                : PulseTargetFps;

    internal static int ComputeRenderDivisor(double vsyncPeriodSeconds, double targetFps)
        => targetFps > 0 && vsyncPeriodSeconds > 0
            ? Math.Clamp((int)Math.Floor((1.0 / (vsyncPeriodSeconds * targetFps)) + 0.02), 1, 8)
            : 1;

    private void StepFrame(double dt, bool morphing, bool slowTail)
    {
        // 中转卡的惯性滚动、歌词跑马灯、天气柱状图插值与弹簧同帧推进 —— 共用同一条渲染循环
        StepShelfScroll(dt);
        StepLyricScroll(dt);
        StepEcho(dt);
        StepKineticTitleToLyric(dt);
        StepArtistIntro(dt);
        StepRrharilShow(dt);
        StepRoseExit(dt);
        StepInstrumental(dt);
        StepMarquees(dt);
        if (IsChartAnimating) Chart.Step(dt);
        if (IsAgyTaskSheenAnimating) StepAgyTaskSheen(dt);

        if (morphing)
        {
            foreach (var spring in _allSprings)
            {
                spring.Update(dt);
                if (ReferenceEquals(spring, _progressSpring))
                    UpdateProgressStretchTarget();
            }
        }

        ApplyVisuals(dt);

#if DEBUG
        // 形变期的帧统计，快段与尾段分开记 —— 尾段是刻意的半帧率，
        // 混在一起平均会把快段的真实帧率拉低，读数失真。
        if (morphing)
        {
            if (!_morphActive)
            {
                _morphActive = true;
                _morphFrames = 0; _morphMs = 0; _tailFrames = 0; _tailMs = 0; _morphMaxDt = 0;
                _morphGen0 = GC.CollectionCount(0);
            }

            if (slowTail) { _tailFrames++; _tailMs += dt * 1000; }
            else { _morphFrames++; _morphMs += dt * 1000; }
            if (dt * 1000 > _morphMaxDt) _morphMaxDt = dt * 1000;
        }
        else
        {
            _morphActive = false;
        }
#endif

        // 形变结束后，只要还在律动、跑马灯滚动、柱状图插值或 AGY 活动环动画中就继续渲染；全部停稳立即摘掉回调，空闲 CPU 归零
        // 必须在 ApplyVisuals() 之后重算：ApplyVisuals() 里的 ReleaseSlotFloor() 可能新起了 _width 动画
        if (_progressTimer.IsEnabled
            && !ShouldPollProgressTimer(_expanded, _expandedOpacity.Current, _isMusicSeeking, IsWeatherLoadingPeekActive))
        {
            SyncProgressTimer();
        }
        if (!AnyAnimationActive()) UnhookRender();
    }

    /// <summary>右侧 Split 气泡中心（32px 圆或 48/64px 胶囊），展开态与灵动点态均贴近主岛体右上缘且不顶出上边界。</summary>
    private static Point SplitBubbleCenter(Rect body, double bubbleW)
        => new(
            body.Right + SplitGap + (bubbleW / 2),
            body.Top + Math.Clamp(body.Height / 2.0, SplitDotSize / 2.0, PillHeightTwoLine / 2.0));

    /// <summary>把事件圆并进主体几何。两者不相交，所以填充规则无所谓。</summary>
    private static Geometry? Group(Geometry? body, Geometry dot)
    {
        // 每帧新建的几何一律冻结：免去变更通知与跨线程封送开销，合成层可直接复用
        if (!dot.IsFrozen && dot.CanFreeze) dot.Freeze();
        if (body is null) return dot;

        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        group.Children.Add(body);
        group.Children.Add(dot);
        if (group.CanFreeze) group.Freeze();
        return group;
    }

    /// <summary>右侧后台听歌律动小球是否正在随音乐律动（需要持续渲染）。</summary>
    private bool IsMediaSplitPulsing =>
        _mediaPulseDisplayed
        && _split.Current > 0.01
        && _mediaPulseOpacity.Current > 0.005
        && (_audio is { IsAvailable: true, IsActive: true } || MediaSplitSpectrum.IsSmoothing);

    /// <summary>主胶囊频谱或右侧律动小球任一激活即持续渲染。灵动点独立于音乐播放状态。</summary>
    private bool IsPulsing =>
        (Spectrum.Visibility == Visibility.Visible
            && _compactOpacity.Current > 0.01
            && Spectrum.Opacity > 0.01
            && (_audio is { IsAvailable: true, IsActive: true } || Spectrum.IsSmoothing))
        || IsMediaSplitPulsing;

    /// <summary>右侧 Split 气泡内的 AGY 白色旋转指示器是否正在运行并可见（需要持续渲染）。</summary>
    internal bool IsAgyAnimating =>
        _agySpinnerDisplayed
        && AgySplitSpinner.IsAnimating
        && _split.Current > 0.01
        && _agySpinnerOpacity.Current > 0.005;

    private void ApplyVisuals() => ApplyVisuals(0.0);

    private void ApplyVisuals(double frameDt)
    {
#if DEBUG
        _renderFrames++;
#endif
        var w = Math.Max(1, _width.Current);
        var h = Math.Max(1, _height.Current);
        var r = Math.Max(0, _radius.Current);

        if (Math.Abs(_lightSurface.Current - _lastAppliedLightSurface) > 0.002)
            ApplySurfaceTheme(_lightSurface.Current);

        MaybeCollapseAgyQuotaContent();
        MaybeCollapseAgyTasksPopover();
        MaybeCollapsePluginContent();
        MaybeCollapseShelfContent();
        MaybeCollapseRecentMediaContent();
        if (!IsRecentMediaCardVisible && _recentMediaOpacity.IsAtRest && _recentMediaOpacity.Current <= 0.004)
            MaybeShrinkShelfCanvas();
        MaybeCollapseAirPodsContent();
        MaybeCollapseUpdateView();
        MaybeCollapseBootGreetingContent();

        var offsetX = (BodyCanvasWidth - w) / 2;
        var offsetY = (_canvasHeight - h) / 2;

        if (_toolbarOpen) UpdateToolbarPosition(h);

        var split = Math.Clamp(_split.Current, 0, 1);
        var bubbleW = Math.Max(SplitDotSize, _splitWidth.Current);
        var shapeChanged = UpdateIslandGeometryIfChanged(w, h, r, offsetX, offsetY, split, bubbleW);

        UpdateHoverZoneScale(w, h);

        var compact = ApplyOverlayLayerOpacitiesAndTransforms(w, offsetY);
        ApplyMediaCardSpecialTheme(_lightSurface.Current);
        ApplyAgyTasksPopoverAnimationVisuals();
        StepActiveTransitionsAndSubAnimations();
        ApplyRightSplitVisuals(w, h, offsetX, offsetY, split, bubbleW, shapeChanged, frameDt);
        CleanupSettledSplitVisuals(split);

        var mainSpectrumActive = Spectrum.Visibility == Visibility.Visible && compact > 0.01 && Spectrum.Opacity > .01;
        var splitSpectrumActive = _mediaPulseDisplayed && split > 0.01 && _mediaPulseOpacity.Current > 0.005 && _mediaPulseOverrideForTest is null;
        if (_audio is not null && (mainSpectrumActive || splitSpectrumActive))
        {
            var values = _audio.Spectrum;
            if (mainSpectrumActive) Spectrum.SetTargetsAndStep(values, frameDt);
            if (splitSpectrumActive) MediaSplitSpectrum.SetTargetsAndStep(values, frameDt);
        }

#if DEBUG
        UpdateDebugProbe(w, h, r);
#endif
    }

    private bool UpdateIslandGeometryIfChanged(
        double w,
        double h,
        double r,
        double offsetX,
        double offsetY,
        double split,
        double bubbleW)
    {
        var hasSplitContent = _transient is not null
            || _hintGlyphDisplayed
            || _displayedPrivacy.AnyActive
            || _milestoneBannerDisplayed
            || _mediaBannerDisplayed
            || _agyBannerDisplayed
            || _agySpinnerDisplayed
            || _mediaPulseDisplayed || _showPluginSplit;
        var showSplitGeo = split > 0.01 && hasSplitContent;

        var shapeChanged =
            Math.Abs(w - _geoWidth) > 0.01 ||
            Math.Abs(h - _geoHeight) > 0.01 ||
            Math.Abs(r - _geoRadius) > 0.01 ||
            Math.Abs(split - _geoSplit) > 0.002 ||
            Math.Abs(bubbleW - _geoSplitWidth) > 0.01 ||
            showSplitGeo != _geoSplitVisible ||
            Math.Abs(_canvasHeight - _geoCanvas) > 0.01;

        if (!shapeChanged) return false;

        _geoWidth = w;
        _geoHeight = h;
        _geoRadius = r;
        _geoSplit = split;
        _geoSplitWidth = bubbleW;
        _geoSplitVisible = showSplitGeo;
        _geoCanvas = _canvasHeight;

        if (!Skip("size")) LayoutShift.Y = -offsetY;

#if DEBUG
        _geoClock.Restart();
#endif
        var body = new Rect(offsetX, offsetY, w, h);

        Geometry? outline = null;
        if (!Skip("geo") || !Skip("clip"))
            outline = Squircle.Build(body, r);

        var clip = outline;

        if (!Skip("geo"))
        {
            var stroke = Squircle.Build(
                new Rect(offsetX + 0.5, offsetY + 0.5, Math.Max(0, w - 1), Math.Max(0, h - 1)),
                Math.Max(0, r - 0.5));

            if (showSplitGeo)
            {
                var center = SplitBubbleCenter(body, bubbleW);
                var sw = bubbleW * split;
                var sh = SplitDotSize * split;

                if (Math.Abs(bubbleW - SplitDotSize) < 0.25)
                {
                    var radius = sh / 2;
                    outline = Group(outline, new EllipseGeometry(center, radius, radius));
                    stroke = Group(stroke, new EllipseGeometry(
                        center, Math.Max(0, radius - 0.5), Math.Max(0, radius - 0.5)));
                }
                else
                {
                    var bubbleRect = new Rect(center.X - (sw / 2), center.Y - (sh / 2), sw, sh);
                    outline = Group(outline, Squircle.Build(bubbleRect, sh / 2));

                    if (sw > 1 && sh > 1)
                    {
                        var strokeRect = new Rect(
                            bubbleRect.Left + 0.5,
                            bubbleRect.Top + 0.5,
                            Math.Max(0, sw - 1),
                            Math.Max(0, sh - 1));
                        stroke = Group(stroke, Squircle.Build(strokeRect, Math.Max(0, (sh / 2) - 0.5)));
                    }
                }
            }

            BodyShape.SetGeometry(outline, stroke);
        }
#if DEBUG
        _geoClock.Stop();
        _geoFrames++;
        _geoAvgMs += (_geoClock.Elapsed.TotalMilliseconds - _geoAvgMs) / _geoFrames;
#endif

        if (!Skip("clip")) ContentHost.Clip = clip;
        return true;
    }

    private double GetPixelsPerDip()
    {
        if (_cachedPixelsPerDip > 0.0 && double.IsFinite(_cachedPixelsPerDip))
            return _cachedPixelsPerDip;
        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (ppd > 0.0 && double.IsFinite(ppd))
        {
            _cachedPixelsPerDip = ppd;
            return ppd;
        }
        return 1.0;
    }

    private static void SetOpacityIfChanged(UIElement el, double value)
    {
        if (Math.Abs(el.Opacity - value) > 1e-6)
            el.Opacity = value;
    }

    private static void SetHitTestIfChanged(UIElement el, bool value)
    {
        if (el.IsHitTestVisible != value)
            el.IsHitTestVisible = value;
    }

    private static void SetTranslateXIfChanged(TranslateTransform t, double x)
    {
        if (Math.Abs(t.X - x) > 1e-6)
            t.X = x;
    }

    private static void SetTranslateYIfChanged(TranslateTransform t, double y)
    {
        if (Math.Abs(t.Y - y) > 1e-6)
            t.Y = y;
    }

    private static void SetTranslateIfChanged(TranslateTransform t, double x, double y)
    {
        if (Math.Abs(t.X - x) > 1e-6) t.X = x;
        if (Math.Abs(t.Y - y) > 1e-6) t.Y = y;
    }

    private static void SetUniformScaleIfChanged(ScaleTransform s, double cx, double cy, double scale)
    {
        if (Math.Abs(s.CenterX - cx) > 1e-6) s.CenterX = cx;
        if (Math.Abs(s.CenterY - cy) > 1e-6) s.CenterY = cy;
        if (Math.Abs(s.ScaleX - scale) > 1e-6) s.ScaleX = scale;
        if (Math.Abs(s.ScaleY - scale) > 1e-6) s.ScaleY = scale;
    }

    private double ApplyOverlayLayerOpacitiesAndTransforms(double w, double offsetY)
    {
        var compact = Math.Clamp(_compactOpacity.Current, 0, 1);
        var expanded = Math.Clamp(_expandedOpacity.Current, 0, 1);
        var shelf = Math.Clamp(_shelfOpacity.Current, 0, 1);
        var airpods = Math.Clamp(_airpodsOpacity.Current, 0, 1);
        var agyQuota = Math.Clamp(_agyQuotaOpacity.Current, 0, 1);
        var recentMedia = Math.Clamp(_recentMediaOpacity.Current, 0, 1);
        var welcome = Math.Clamp(_welcomeOpacity.Current, 0, 1);
        var updateBanner = Math.Clamp(_updateBannerOpacity.Current, 0, 1);
        var bootGreeting = Math.Clamp(_bootGreetingOpacity.Current, 0, 1);

        if (!Skip("content"))
        {
            var oldVisible = Math.Max(compact, expanded);
            var plugin = Math.Clamp(_pluginCardOpacity.Current, 0, 1);
            var specialOverlay = Math.Max(welcome, Math.Max(updateBanner, bootGreeting));
            var competing = Math.Max(specialOverlay, Math.Max(oldVisible, Math.Max(Math.Max(shelf, airpods), Math.Max(agyQuota, recentMedia))));
            SetOpacityIfChanged(PluginContent, plugin * Math.Clamp(1 - ShelfCrossGate * competing, 0, 1));
            SetTranslateYIfChanged(PluginShift, (1 - plugin) * ContentShift);
            SetHitTestIfChanged(PluginContent, PluginCardOpen && PluginContent.Opacity > 0.5);
            specialOverlay = Math.Max(specialOverlay, plugin);
            var shelfShown = shelf * Math.Clamp(1 - (ShelfCrossGate * Math.Max(Math.Max(Math.Max(Math.Max(oldVisible, airpods), agyQuota), recentMedia), specialOverlay)), 0, 1);
            var airpodsShown = airpods * Math.Clamp(1 - (ShelfCrossGate * Math.Max(Math.Max(Math.Max(shelf, agyQuota), recentMedia), specialOverlay)), 0, 1);
            var agyQuotaShown = agyQuota * Math.Clamp(1 - Math.Max(ShelfCrossGate * Math.Max(Math.Max(Math.Max(oldVisible, shelf), recentMedia), specialOverlay), 3.0 * airpods), 0, 1);
            var recentMediaShown = recentMedia * Math.Clamp(1 - Math.Max(ShelfCrossGate * Math.Max(Math.Max(Math.Max(oldVisible, shelf), agyQuota), specialOverlay), 3.0 * airpods), 0, 1);
            var oldGate = Math.Clamp(1 - Math.Max(ShelfCrossGate * Math.Max(Math.Max(Math.Max(shelf, agyQuota), recentMedia), specialOverlay), 3.0 * airpods), 0, 1);
            var bootGreetingShown = bootGreeting * Math.Clamp(1 - (ShelfCrossGate * Math.Max(oldVisible, Math.Max(welcome, updateBanner))), 0, 1);

            SetOpacityIfChanged(CompactContent, compact * oldGate);
            SetOpacityIfChanged(ExpandedContent, expanded * oldGate);
            SetOpacityIfChanged(ShelfContent, shelfShown);
            SetOpacityIfChanged(AirPodsContent, airpodsShown);
            SetOpacityIfChanged(AgyQuotaContent, agyQuotaShown);
            SetOpacityIfChanged(RecentMediaContent, recentMediaShown);
            SetOpacityIfChanged(BootGreetingContent, bootGreetingShown);
            if (WelcomeView.Visibility == Visibility.Visible)
                SetOpacityIfChanged(WelcomeView, welcome);
            if (UpdateView.Visibility == Visibility.Visible)
                SetOpacityIfChanged(UpdateView, updateBanner);

            SetTranslateYIfChanged(CompactTransform, (1 - compact) * -ContentShift);
            SetTranslateYIfChanged(ExpandedTransform, (1 - expanded) * ContentShift);
            SetTranslateYIfChanged(ShelfShift, (1 - shelf) * ContentShift);
            SetTranslateYIfChanged(AirPodsShift, (1 - airpods) * 2.0);
            SetTranslateYIfChanged(AgyQuotaShift, offsetY + AgyQuotaPadV + ((1 - agyQuota) * ContentShift));
            SetTranslateYIfChanged(RecentMediaShift, (1 - recentMedia) * ContentShift);
            SetTranslateYIfChanged(BootGreetingShift, (1 - bootGreeting) * (ContentShift * 0.75));

            if (!_lyricSwap.IsAtRest || !_titleHold.IsAtRest || _lyricDirty)
            {
                ApplyLyricVisuals();
                var moving = !_lyricSwap.IsAtRest || !_titleHold.IsAtRest;
                if (_lyricSlotFloor > 0 && _lyricSwap.Current >= LyricOutFaded) ReleaseSlotFloor();
                _lyricDirty = moving;
            }

            var half = w / 2;
            SetTranslateXIfChanged(CompactArtShift, -half + CompactPadLeft + (CompactArtSize / 2));

            if (Spectrum.Visibility == Visibility.Visible && Spectrum.Width > 0)
                SetTranslateXIfChanged(SpectrumShift, half - CompactPadRight - (Spectrum.Width / 2));

            if (_activity is not null)
            {
                var (left, right) = CompactSides(_activity);
                SetTranslateXIfChanged(CompactTextShift, (left - right) / 2);
            }
            ApplyInstrumental(w, compact * oldGate);
            ApplyRose(w, compact * oldGate);
            ApplyArtistIntro();
            ApplyRrharilShow(compact * oldGate);
        }

        SetHitTestIfChanged(CompactContent, !PluginCardOpen && compact > 0.5 && !_welcomeActive && !_updateBannerActive && !_bootGreetingActive && _shelfMode is null && !_airpodsActive && !IsAgyQuotaCardVisible && !IsRecentMediaCardVisible);
        SetHitTestIfChanged(ExpandedContent, !PluginCardOpen && expanded > 0.5 && !_welcomeActive && !_updateBannerActive && !_bootGreetingActive && _shelfMode is null && !_airpodsActive && !IsAgyQuotaCardVisible && !IsRecentMediaCardVisible);
        SetHitTestIfChanged(ShelfContent, _shelfMode is not null && shelf > 0.5 && !_welcomeActive && !_updateBannerActive && !_bootGreetingActive);
        SetHitTestIfChanged(AirPodsContent, _airpodsActive && airpods > 0.5 && !_welcomeActive && !_updateBannerActive && !_bootGreetingActive);
        SetHitTestIfChanged(AgyQuotaContent, IsAgyQuotaCardVisible && agyQuota > 0.5 && !_welcomeActive && !_updateBannerActive && !_bootGreetingActive);
        SetHitTestIfChanged(RecentMediaContent, IsRecentMediaCardVisible && recentMedia > 0.5 && !_welcomeActive && !_updateBannerActive && !_bootGreetingActive);
        return compact;
    }

    private void StepActiveTransitionsAndSubAnimations()
    {
        if (_snapshotActive)
        {
            ApplyContentSwap();
            if (_snapshotActive && _contentSwap.IsAtRest) EndContentTransition();
        }

        if (_agySwitchActive)
        {
            ApplyAgyQuotaSwitchVisuals();
            if (_agySwitchSwap.IsAtRest) EndAgyQuotaSwitchTransition();
        }

        if (_shelfSwapActive)
        {
            ApplyShelfSwapVisuals();
            if (_shelfSwap.IsAtRest) EndShelfSwapTransition();
        }

        if (_artworkFadeActive)
        {
            ApplyArtworkFadeVisuals();
            if (_artworkFade.IsAtRest)
                EndArtworkFade(hasArtwork: _renderedArtwork is not null, hasGlyph: !string.IsNullOrEmpty(_activity?.Glyph));
        }

        if (_progressDirty || ProgressVisualAnimating)
        {
            ApplyProgressVisual();
        }

        if (_airpodsPodDirty || IsAirPodsPodAnimating)
        {
            ApplyAirPodsPodVisuals();
        }

        if (_milestoneBannerSwapActive)
        {
            ApplyMilestoneBannerSwapVisuals();
            if (_milestoneBannerSwap.IsAtRest) EndMilestoneBannerSwapTransition();
        }

        if (_mediaBannerSwapActive)
        {
            ApplyMediaBannerSwapVisuals();
            if (_mediaBannerSwap.IsAtRest) EndMediaBannerSwapTransition();
        }

        if (_mediaBannerArtFadeActive)
        {
            ApplyMediaBannerArtFadeVisuals();
            if (_mediaBannerArtOpacity.IsAtRest)
                EndMediaBannerArtFade(hasArtwork: _mediaBannerRenderedArtwork is not null);
        }

        if (_agyBannerSwapActive)
        {
            ApplyAgyBannerSwapVisuals();
            if (_agyBannerSwap.IsAtRest) EndAgyBannerSwapTransition();
        }
    }

    private void ApplyRightSplitVisuals(
        double w,
        double h,
        double offsetX,
        double offsetY,
        double split,
        double bubbleW,
        bool shapeChanged,
        double frameDt)
    {
        var splitReveal = Math.Clamp((split - 0.35) / 0.4, 0, 1);
        var transientOp = Math.Clamp(_transientGlyphOpacity.Current, 0, 1) * splitReveal;
        var privacyOp = Math.Clamp(_privacyGlyphOpacity.Current, 0, 1) * splitReveal;
        var liveSplitW = bubbleW * split;

        var milestoneSpan = Math.Max(20.0, _milestoneBannerBubbleWidth - SplitDotSize);
        var milestoneWidthGate = Math.Clamp((liveSplitW - SplitDotSize - (milestoneSpan * 0.2)) / (milestoneSpan * 0.55), 0, 1);
        var milestoneOpRaw = Math.Clamp(_milestoneBannerOpacity.Current, 0, 1);
        var milestoneBannerOp = milestoneOpRaw * splitReveal * milestoneWidthGate;

        var mediaBannerSpan = Math.Max(20.0, _mediaBannerBubbleWidth - SplitDotSize);
        var mediaBannerWidthGate = Math.Clamp((liveSplitW - SplitDotSize - (mediaBannerSpan * 0.2)) / (mediaBannerSpan * 0.55), 0, 1);
        var mediaCrossGate = Math.Clamp(1.0 - (1.8 * milestoneOpRaw), 0, 1);
        var mediaOpRaw = Math.Clamp(_mediaBannerOpacity.Current, 0, 1);
        var mediaBannerOp = mediaOpRaw * splitReveal * mediaBannerWidthGate * mediaCrossGate;

        var agyBannerSpan = Math.Max(20.0, _agyBannerBubbleWidth - SplitDotSize);
        var agyBannerWidthGate = Math.Clamp((liveSplitW - SplitDotSize - (agyBannerSpan * 0.2)) / (agyBannerSpan * 0.55), 0, 1);
        var agyBannerCrossGate = Math.Clamp(1.0 - (1.8 * Math.Max(mediaOpRaw, milestoneOpRaw)), 0, 1);
        var agyOpRaw = Math.Clamp(_agyBannerOpacity.Current, 0, 1);
        var agyBannerOp = agyOpRaw * splitReveal * agyBannerWidthGate * agyBannerCrossGate;

        var activeBannerOp = Math.Max(Math.Max(agyOpRaw, mediaOpRaw), milestoneOpRaw);
        var spinnerGate = Math.Clamp(1.0 - (1.8 * activeBannerOp), 0, 1);
        var agySpinnerRaw = Math.Clamp(_agySpinnerOpacity.Current, 0, 1);
        var agySpinnerOp = agySpinnerRaw * splitReveal * spinnerGate;
        var mediaPulseGate = spinnerGate * Math.Clamp(1.0 - (1.8 * agySpinnerRaw), 0, 1);
        var mediaPulseOp = Math.Clamp(_mediaPulseOpacity.Current, 0, 1) * splitReveal * mediaPulseGate;
        var bubbleCenter = SplitBubbleCenter(new Rect(offsetX, offsetY, w, h), bubbleW);
        if (_showPluginSplit)
        {
            var competing = Math.Max(Math.Max(transientOp, privacyOp), Math.Max(activeBannerOp, Math.Max(agySpinnerOp, mediaPulseOp)));
            var reveal = Math.Clamp((liveSplitW - SplitDotSize) / (PluginSplit.Width - SplitDotSize), 0, 1);
            SetTranslateIfChanged(PluginSplitShift, bubbleCenter.X - PluginSplit.Width / 2, bubbleCenter.Y - 16);
            SetOpacityIfChanged(PluginSplit, reveal * Math.Clamp(1 - 2 * competing, 0, 1));
        }
        else SetOpacityIfChanged(PluginSplit, 0);

        if (split > 0.01 && (_transient is not null || _hintGlyphDisplayed) && transientOp > 0.001)
        {
            var gw = SplitGlyph.ActualWidth;
            var gh = SplitGlyph.ActualHeight;
            SetUniformScaleIfChanged(SplitScale, gw / 2, gh / 2, split);
            SetTranslateIfChanged(SplitShift, bubbleCenter.X - (gw / 2), bubbleCenter.Y - (gh / 2));
            SetOpacityIfChanged(SplitGlyph, transientOp);
        }
        else if (SplitGlyph.Opacity != 0)
        {
            SplitGlyph.Opacity = 0;
        }

        if (split > 0.01 && _displayedPrivacy.AnyActive && privacyOp > 0.001)
        {
            if (_privacyDotsDirty || IsPrivacyDotAnimating || shapeChanged)
                ApplyPrivacyDotVisuals(bubbleW);

            var (pw, ph) = ResolvePrivacyPanelSize();
            SetUniformScaleIfChanged(PrivacySplitScale, pw / 2, ph / 2, split);
            SetTranslateIfChanged(PrivacySplitShift, bubbleCenter.X - (pw / 2), bubbleCenter.Y - (ph / 2));
            SetOpacityIfChanged(PrivacySplitPanel, privacyOp);
        }
        else if (PrivacySplitPanel.Opacity != 0)
        {
            PrivacySplitPanel.Opacity = 0;
        }

        if (split > 0.01 && _milestoneBannerDisplayed && milestoneBannerOp > 0.001)
        {
            var hostW = !double.IsNaN(MilestoneSplitBannerHost.Width) && MilestoneSplitBannerHost.Width > 0
                ? MilestoneSplitBannerHost.Width
                : Math.Max(SplitDotSize, _milestoneBannerBubbleWidth);
            const double hostH = SplitDotSize;

            SetUniformScaleIfChanged(MilestoneSplitBannerScale, hostW / 2, hostH / 2, split);
            SetTranslateIfChanged(MilestoneSplitBannerShift, bubbleCenter.X - (hostW / 2), bubbleCenter.Y - (hostH / 2));

            ApplySplitBannerClip(
                MilestoneSplitBannerHost,
                ref _milestoneBannerClip,
                ref _lastMilestoneBannerClipW,
                ref _lastMilestoneBannerClipHostW,
                bubbleW,
                hostW,
                hostH);

            SetOpacityIfChanged(MilestoneSplitBannerHost, milestoneBannerOp);
            var clickable = _activeMilestoneBanner?.OnClick is not null && milestoneBannerOp > 0.5;
            if (MilestoneSplitBannerHost.IsHitTestVisible != clickable)
                MilestoneSplitBannerHost.IsHitTestVisible = clickable;
            var targetCursor = clickable ? Cursors.Hand : Cursors.Arrow;
            if (MilestoneSplitBannerHost.Cursor != targetCursor)
                MilestoneSplitBannerHost.Cursor = targetCursor;
        }
        else if (MilestoneSplitBannerHost.Opacity != 0 || MilestoneSplitBannerHost.IsHitTestVisible)
        {
            MilestoneSplitBannerHost.Opacity = 0;
            MilestoneSplitBannerHost.IsHitTestVisible = false;
            MilestoneSplitBannerHost.Cursor = Cursors.Arrow;
        }

        if (split > 0.01 && _mediaBannerDisplayed && mediaBannerOp > 0.001)
        {
            var hostW = !double.IsNaN(MediaSplitBannerHost.Width) && MediaSplitBannerHost.Width > 0
                ? MediaSplitBannerHost.Width
                : Math.Max(SplitDotSize, _mediaBannerBubbleWidth);
            const double hostH = SplitDotSize;

            SetUniformScaleIfChanged(MediaSplitBannerScale, hostW / 2, hostH / 2, split);
            SetTranslateIfChanged(MediaSplitBannerShift, bubbleCenter.X - (hostW / 2), bubbleCenter.Y - (hostH / 2));

            ApplySplitBannerClip(
                MediaSplitBannerHost,
                ref _mediaBannerClip,
                ref _lastMediaBannerClipW,
                ref _lastMediaBannerClipHostW,
                bubbleW,
                hostW,
                hostH);

            SetOpacityIfChanged(MediaSplitBannerHost, mediaBannerOp);
        }
        else if (MediaSplitBannerHost.Opacity != 0)
        {
            MediaSplitBannerHost.Opacity = 0;
        }

        if (split > 0.01 && _agyBannerDisplayed && agyBannerOp > 0.001)
        {
            var hostW = !double.IsNaN(AgySplitBannerHost.Width) && AgySplitBannerHost.Width > 0
                ? AgySplitBannerHost.Width
                : Math.Max(SplitDotSize, _agyBannerBubbleWidth);
            const double hostH = SplitDotSize;

            SetUniformScaleIfChanged(AgySplitBannerScale, hostW / 2, hostH / 2, split);
            SetTranslateIfChanged(AgySplitBannerShift, bubbleCenter.X - (hostW / 2), bubbleCenter.Y - (hostH / 2));

            ApplySplitBannerClip(
                AgySplitBannerHost,
                ref _agyBannerClip,
                ref _lastBannerClipW,
                ref _lastBannerClipHostW,
                bubbleW,
                hostW,
                hostH);

            SetOpacityIfChanged(AgySplitBannerHost, agyBannerOp);
        }
        else if (AgySplitBannerHost.Opacity != 0)
        {
            AgySplitBannerHost.Opacity = 0;
        }

        if (split > 0.01 && _agySpinnerDisplayed && agySpinnerOp > 0.001)
        {
            const double spinnerSize = AgySplitSpinner.CanvasSize;
            var effScale = Math.Abs(split - 1.0) < 0.001 ? 1.0 : split;
            SetUniformScaleIfChanged(AgySplitScale, spinnerSize / 2, spinnerSize / 2, effScale);

            var bubbleLeft = bubbleCenter.X - (liveSplitW / 2.0);
            var spinnerCenterX = bubbleLeft + (SplitDotSize / 2.0);
            var rawX = spinnerCenterX - (spinnerSize / 2.0);
            var rawY = bubbleCenter.Y - (spinnerSize / 2.0);
            var ppd = effScale == 1.0 ? GetPixelsPerDip() : 1.0;
            if (effScale == 1.0)
            {
                rawX = Math.Round(rawX * ppd) / ppd;
                rawY = Math.Round(rawY * ppd) / ppd;
            }

            SetTranslateIfChanged(AgySplitShift, rawX, rawY);
            SetOpacityIfChanged(AgySplitSpinner, agySpinnerOp);

            var pctTextWidthGate = _agyContextAlertActive && liveSplitW > SplitDotSize + 2.0
                ? Math.Clamp((liveSplitW - SplitDotSize - 4.0) / Math.Max(14.0, (bubbleW - SplitDotSize) * 0.55), 0.0, 1.0)
                : 0.0;
            var pctOpacity = agySpinnerOp * pctTextWidthGate;
            if (_agyContextAlertActive && !string.IsNullOrEmpty(AgySplitContextPctText.Text) && pctOpacity > 0.001)
            {
                if (AgySplitContextPctText.DesiredSize.Width <= 0.5 && AgySplitContextPctText.ActualWidth <= 0.5)
                    AgySplitContextPctText.Measure(new Size(double.PositiveInfinity, SplitDotSize));

                var pctW = AgySplitContextPctText.ActualWidth > 0.5
                    ? AgySplitContextPctText.ActualWidth
                    : Math.Max(16.0, AgySplitContextPctText.DesiredSize.Width);
                var pctH = AgySplitContextPctText.ActualHeight > 0.5
                    ? AgySplitContextPctText.ActualHeight
                    : Math.Max(12.0, AgySplitContextPctText.DesiredSize.Height);
                var pctX = rawX + spinnerSize + AgyContextAlertGapPx;
                var pctY = bubbleCenter.Y - (pctH / 2.0);
                if (effScale == 1.0)
                {
                    pctX = Math.Round(pctX * ppd) / ppd;
                    pctY = Math.Round(pctY * ppd) / ppd;
                }
                SetUniformScaleIfChanged(AgySplitContextPctScale, pctW / 2.0, pctH / 2.0, effScale);
                SetTranslateIfChanged(AgySplitContextPctShift, pctX, pctY);
                SetOpacityIfChanged(AgySplitContextPctText, pctOpacity);
            }
            else if (AgySplitContextPctText.Opacity != 0)
            {
                AgySplitContextPctText.Opacity = 0;
            }

            var hitW = Math.Max(SplitDotSize, liveSplitW);
            if (Math.Abs(AgySplitSpinnerHitTarget.Width - hitW) > 0.25)
                AgySplitSpinnerHitTarget.Width = hitW;
            SetTranslateIfChanged(AgySplitSpinnerHitShift, bubbleCenter.X - (hitW / 2.0), bubbleCenter.Y - (SplitDotSize / 2.0));
            SetSenseHitTargetActive(AgySplitSpinnerHitTarget, agySpinnerOp > 0.5 && split > 0.8);
            _lastAgySpinnerBubbleCenter = bubbleCenter;
            if (_agyTasksPopoverOpen)
                UpdateAgyTasksPopoverPosition(bubbleCenter);

            if (AgySplitSpinner.IsAnimating && frameDt > 0.0)
                AgySplitSpinner.Step(frameDt);
        }
        else
        {
            if (AgySplitSpinner.Opacity != 0)
                AgySplitSpinner.Opacity = 0;
            if (AgySplitContextPctText.Opacity != 0)
                AgySplitContextPctText.Opacity = 0;
            SetSenseHitTargetActive(AgySplitSpinnerHitTarget, false);
        }

        if (split > 0.01 && _mediaPulseDisplayed && mediaPulseOp > 0.001)
        {
            var mw = !double.IsNaN(MediaSplitSpectrum.Width) && MediaSplitSpectrum.Width > 0
                ? MediaSplitSpectrum.Width
                : Rendering.SpectrumBars.WidthFor(AudioPulse.BandCount, MediaSplitSpectrum.BarWidth, MediaSplitSpectrum.BarGap);
            var mh = !double.IsNaN(MediaSplitSpectrum.Height) && MediaSplitSpectrum.Height > 0
                ? MediaSplitSpectrum.Height
                : 16.0;
            var effScale = Math.Abs(split - 1.0) < 0.001 ? 1.0 : split;
            SetUniformScaleIfChanged(MediaSplitPulseScale, mw / 2.0, mh / 2.0, effScale);

            var rawX = bubbleCenter.X - (mw / 2.0);
            var rawY = bubbleCenter.Y - (mh / 2.0);
            if (effScale == 1.0)
            {
                var ppd = GetPixelsPerDip();
                rawX = Math.Round(rawX * ppd) / ppd;
                rawY = Math.Round(rawY * ppd) / ppd;
            }

            SetTranslateIfChanged(MediaSplitPulseShift, rawX, rawY);
            SetOpacityIfChanged(MediaSplitSpectrum, mediaPulseOp);

            SetTranslateIfChanged(MediaSplitPulseHitShift, bubbleCenter.X - (SplitDotSize / 2.0), bubbleCenter.Y - (SplitDotSize / 2.0));
            SetSenseHitTargetActive(MediaSplitPulseHitTarget, mediaPulseOp > 0.5 && split > 0.8);
        }
        else
        {
            if (MediaSplitSpectrum.Opacity != 0)
                MediaSplitSpectrum.Opacity = 0;
            SetSenseHitTargetActive(MediaSplitPulseHitTarget, false);
        }
    }

    private static void ApplySplitBannerClip(
        UIElement host,
        ref RectangleGeometry? clip,
        ref double lastClipW,
        ref double lastHostW,
        double bubbleW,
        double hostW,
        double hostH)
    {
        var clipW = Math.Clamp(bubbleW - 4.0, 0.0, hostW);
        clip ??= new RectangleGeometry();
        if (host.Clip is null
            || Math.Abs(clipW - lastClipW) > 0.05
            || Math.Abs(hostW - lastHostW) > 0.05)
        {
            var clipX = (hostW - clipW) / 2.0;
            var clipR = Math.Min(hostH / 2.0, clipW / 2.0);
            clip.Rect = new Rect(clipX, 0, clipW, hostH);
            clip.RadiusX = clipR;
            clip.RadiusY = clipR;
            if (!ReferenceEquals(host.Clip, clip))
                host.Clip = clip;
            lastClipW = clipW;
            lastHostW = hostW;
        }
    }

    private void CleanupSettledSplitVisuals(double split)
    {
        if (!_hasTransient && ((_split.IsAtRest && split <= 0.01) || (_transientGlyphOpacity.IsAtRest && _transientGlyphOpacity.Current <= 0.005)))
            _transient = null;

        if (_hintGlyphDisplayed && !_wantHintGlyph
            && ((_split.IsAtRest && split <= 0.01) || (_transientGlyphOpacity.IsAtRest && _transientGlyphOpacity.Current <= 0.005)))
        {
            _hintGlyphDisplayed = false;
            if (_transient is not null) UpdateTransientVisualContent(_transient);
        }

        if (!EffectivePrivacyStatus.AnyActive && ((_split.IsAtRest && split <= 0.01) || (_privacyGlyphOpacity.IsAtRest && _privacyGlyphOpacity.Current <= 0.005)))
        {
            if (_displayedPrivacy.AnyActive)
            {
                _displayedPrivacy = default;
                UpdatePrivacyVisualContent(default, animate: false);
            }
        }

        var effectiveRunningNow = ResolveAgyRunning();
        var isPillNow = ComputeState() == IslandVisualState.Pill;

        var shouldKeepMilestoneBanner = !_hasTransient
            && (!EffectivePrivacyStatus.AnyActive || IsMuteHintActive)
            && _milestoneBannerActive
            && !IsViewingMilestoneOwner
            && isPillNow;
        if (!shouldKeepMilestoneBanner
            && ((_split.IsAtRest && split <= 0.01)
                || (_milestoneBannerOpacity.IsAtRest && _milestoneBannerOpacity.Current <= 0.005)))
        {
            if (_milestoneBannerDisplayed)
            {
                _milestoneBannerDisplayed = false;
                if (_milestoneBannerSwapActive) EndMilestoneBannerSwapTransition();
                MilestoneSplitBannerHost.Opacity = 0;
                MilestoneSplitBannerHost.Clip = null;
                _lastMilestoneBannerClipW = -1;
                _lastMilestoneBannerClipHostW = -1;
            }
        }

        var shouldKeepMediaBanner = !_hasTransient
            && !EffectivePrivacyStatus.AnyActive
            && !shouldKeepMilestoneBanner
            && _mediaBannerActive
            && !IsOnMediaView
            && isPillNow;
        if (!shouldKeepMediaBanner
            && ((_split.IsAtRest && split <= 0.01)
                || (_mediaBannerOpacity.IsAtRest && _mediaBannerOpacity.Current <= 0.005)))
        {
            if (_mediaBannerDisplayed)
            {
                _mediaBannerDisplayed = false;
                if (_mediaBannerSwapActive) EndMediaBannerSwapTransition();
                if (_mediaBannerArtFadeActive) EndMediaBannerArtFade(hasArtwork: _mediaBannerRenderedArtwork is not null);
                MediaSplitBannerHost.Opacity = 0;
                MediaSplitBannerHost.Clip = null;
                _lastMediaBannerClipW = -1;
                _lastMediaBannerClipHostW = -1;
            }
        }

        var shouldKeepAgyBanner = !_hasTransient
            && !EffectivePrivacyStatus.AnyActive
            && !shouldKeepMilestoneBanner
            && !shouldKeepMediaBanner
            && effectiveRunningNow
            && _agyBannerActive
            && isPillNow;
        if (!shouldKeepAgyBanner
            && ((_split.IsAtRest && split <= 0.01)
                || (_agyBannerOpacity.IsAtRest && _agyBannerOpacity.Current <= 0.005)))
        {
            if (_agyBannerDisplayed)
            {
                _agyBannerDisplayed = false;
                if (_agyBannerSwapActive) EndAgyBannerSwapTransition();
                AgySplitBannerHost.Opacity = 0;
                AgySplitBannerHost.Clip = null;
                _lastBannerClipW = -1;
                _lastBannerClipHostW = -1;
            }
        }

        var shouldKeepAgySpinner = !_hasTransient
            && !EffectivePrivacyStatus.AnyActive
            && !shouldKeepMilestoneBanner
            && !shouldKeepMediaBanner
            && effectiveRunningNow
            && !_agyBannerActive
            && isPillNow;
        if (!shouldKeepAgySpinner
            && ((_split.IsAtRest && split <= 0.01)
                || _agySpinnerOpacity.Current <= 0.005))
        {
            if (_agySpinnerDisplayed)
            {
                _agySpinnerDisplayed = false;
                AgySplitSpinner.SetSpinning(false);
                AgySplitSpinner.SetRunningCount(0);
                AgySplitSpinner.SetAlertTone(AgyContextTone.Unknown);
                AgySplitContextPctText.Opacity = 0;
                SetSenseHitTargetActive(AgySplitSpinnerHitTarget, false);
                if (_agyTasksPopoverOpen) CloseAgyTasksPopover(animate: true);
            }
        }

        var shouldKeepMediaPulse = _backgroundMusicOrbEnabled
            && !_hasTransient
            && !EffectivePrivacyStatus.AnyActive
            && !shouldKeepMilestoneBanner
            && !shouldKeepMediaBanner
            && !shouldKeepAgyBanner
            && !shouldKeepAgySpinner
            && !IsOnMediaView
            && isPillNow
            && ResolveBackgroundMediaPlaying();
        if (!shouldKeepMediaPulse
            && ((_split.IsAtRest && split <= 0.01)
                || _mediaPulseOpacity.Current <= 0.005))
        {
            if (_mediaPulseDisplayed)
            {
                _mediaPulseDisplayed = false;
                MediaSplitSpectrum.Opacity = 0;
                SetSenseHitTargetActive(MediaSplitPulseHitTarget, false);
            }
        }
    }

    // ================= 覆盖层严格互斥 =================

    private void ClearCompetingOverlaysFor(OverlayTarget target)
    {
        if (_agyTasksPopoverOpen)
            CloseAgyTasksPopover();

        if (target != OverlayTarget.PluginCard) UnsubscribePluginCard();

        if (target != OverlayTarget.Shelf && _shelfMode is not null)
        {
            _shelfMode = null;
            if (_shelfSwapActive) EndShelfSwapTransition();
        }

        if (target != OverlayTarget.AirPods && _airpodsActive)
        {
            _airpodsActive = false;
            _airpodsDismissTimer?.Stop();
        }

        if (target != OverlayTarget.RecentMedia && _recentMediaActive)
        {
            _recentMediaActive = false;
            _recentMediaOpenedFromPill = false;
        }

        if (target != OverlayTarget.AgyQuotaDemo && _agyQuotaDemoActive)
        {
            _agyQuotaDemoActive = false;
            _agyQuotaDemoUseLive = false;
            _agyQuotaDemoSnapshot = null;
            _agyQuotaDemoNowMs = null;
        }
    }

    // ================= 三态外观系统（Auto / Dark / Light）=================

    public SurfaceThemeMode CurrentSurfaceThemeMode => _surfaceThemeMode;
    internal bool IsBackdropSamplerRunningForTest => _backdropSampleTimer.IsEnabled;
    internal BackdropContrastSampler BackdropSamplerForTest => _backdropSampler;
    internal TimeSpan BackdropIntervalForTest => _backdropSampleTimer.Interval;
    internal void RequestBackdropForTest(bool displayChanged) => ScheduleFastBackdropSample(displayChanged);
    internal void TickBackdropForTest() => SampleBackdropContrastOnce();

    public void SetSurfaceThemeMode(SurfaceThemeMode mode)
    {
        if (!Enum.IsDefined(mode)) mode = SurfaceThemeMode.Auto;
        _surfaceThemeMode = mode;
        _adaptiveLightSurfaceEnabled = mode == SurfaceThemeMode.Auto;
        _lightSurfaceTestOverride = false;

        if (mode == SurfaceThemeMode.Dark)
        {
            _backdropSampler.Hysteresis.Reset(false);
            _lightSurface.SetTarget(0.0);
            if (!_lightSurface.IsAtRest) HookRender();
            else ApplySurfaceTheme(0.0);
        }
        else if (mode == SurfaceThemeMode.Light)
        {
            _backdropSampler.Hysteresis.Reset(true);
            _lightSurface.SetTarget(1.0);
            if (!_lightSurface.IsAtRest) HookRender();
            else ApplySurfaceTheme(1.0);
        }

        else if (mode == SurfaceThemeMode.Auto)
        {
            _backdropSampler.Hysteresis.Reset(_lightSurface.Target > 0.5);
        }

        SyncBackdropSamplingTimer();
        if (mode == SurfaceThemeMode.Auto)
            ScheduleFastBackdropSample();
    }

    public void SetAdaptiveLightSurfaceEnabled(bool enabled)
        => SetSurfaceThemeMode(enabled ? SurfaceThemeMode.Auto : SurfaceThemeMode.Dark);

    internal void SetLightSurfaceForTest(bool light, bool immediate = true)
    {
        _lightSurfaceTestOverride = true;
        _backdropSampler.Hysteresis.Reset(light);
        SyncBackdropSamplingTimer();
        var target = light ? 1.0 : 0.0;
        if (immediate)
        {
            _lightSurface.SnapTo(target);
            ApplySurfaceTheme(target, force: true);
        }
        else
        {
            _lightSurface.SetTarget(target);
            HookRender();
        }
    }

    internal bool IsLightSurfaceForTest => _lightSurface.Current > 0.5;
    internal double CurrentLightSurfaceAmountForTest => _lightSurface.Current;

    private bool CanSampleBackdrop => !_isClosed && !_renderingSuspended
        && _surfaceThemeMode == SurfaceThemeMode.Auto && _adaptiveLightSurfaceEnabled
        && !_lightSurfaceTestOverride && WindowState != WindowState.Minimized
        && ((_hwnd != IntPtr.Zero && IsVisible) || _backdropSampler.ReadForTest is not null);

    private void SyncBackdropSamplingTimer()
    {
        if (CanSampleBackdrop)
        {
            if (!_backdropSampleTimer.IsEnabled)
                ScheduleFastBackdropSample(displayChanged: true);
            return;
        }

        _backdropGeneration++;
        _backdropSampleTimer.Stop();
        if (_surfaceThemeMode != SurfaceThemeMode.Auto) _backdropFailureStreak = 0;
    }

    private void ScheduleFastBackdropSample(bool displayChanged = false)
    {
        // 普通切窗不得打断失败退避；连续事件共用一次已排定的采样，不重新计时。
        if (!CanSampleBackdrop || (_backdropFailureStreak != 0 && !displayChanged)) return;
        if (displayChanged) _backdropGeneration++;
        if (_backdropSampleTimer.IsEnabled && _backdropSampleTimer.Interval == BackdropForegroundDelay) return;
        _backdropStableTicks = 0;
        _lastBackdropLuminance = double.NaN;
        _backdropSampleTimer.Interval = BackdropForegroundDelay;
        _backdropSampleTimer.Start();
    }

    internal static TimeSpan ComputeNextBackdropInterval(
        bool hasPendingFlip,
        bool foregroundChanged,
        double prevLuminance,
        double newLuminance,
        ref int stableTicks)
    {
        if (hasPendingFlip)
        {
            stableTicks = 0;
            return BackdropFastConfirmInterval;
        }

        if (foregroundChanged
            || !double.IsFinite(prevLuminance)
            || !double.IsFinite(newLuminance)
            || Math.Abs(newLuminance - prevLuminance) >= BackdropStableLuminanceDelta)
        {
            stableTicks = 0;
            return BackdropSteadyInterval;
        }

        stableTicks = Math.Min(stableTicks + 1, 100);
        if (stableTicks < 2) return BackdropSteadyInterval;
        if (stableTicks < 5) return BackdropMidInterval;
        return BackdropIdleInterval;
    }

    /// <summary>计算当前缩放后岛体外壳在窗口客户区内的 DIP 边界（供背景对比度采样避开岛体自身防频闪）。</summary>
    internal Rect ComputeBackdropSampleRectWindowDip()
    {
        var scale = double.IsFinite(_islandScale) && _islandScale > 0 ? _islandScale : AppConfig.StandardScaleFactor;
        var w = Math.Max(DotWidth, _width.Current) * scale;
        var h = Math.Max(DotHeight, _height.Current) * scale;
        var leftDip = (OuterWindowWidthDip - w) / 2.0;
        var topDip = IslandLayout.Margin.Top * scale;
        return new Rect(leftDip, topDip, w, h);
    }

    private void SampleBackdropContrastOnce()
    {
        if (!CanSampleBackdrop || !_backdropSampleTimer.IsEnabled)
        {
            SyncBackdropSamplingTimer();
            return;
        }

        var generation = _backdropGeneration;
        var started = Stopwatch.GetTimestamp();
        var success = false;
        var luma = 0.0;
        var fg = IntPtr.Zero;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var sampleRect = ComputeBackdropSampleRectWindowDip();
            var synthetic = _backdropSampler.ReadForTest is not null;
            var topLeftPx = synthetic ? sampleRect.TopLeft : PointToScreen(sampleRect.TopLeft);
            var widthPx = Math.Max(1, (int)Math.Round(sampleRect.Width * dpi.DpiScaleX));
            var heightPx = Math.Max(1, (int)Math.Round(sampleRect.Height * dpi.DpiScaleY));
            if (!synthetic) fg = NativeMethods.GetForegroundWindow();
            success = _backdropSampler.TrySampleDarkBackdrop(
                (int)Math.Round(topLeftPx.X),
                (int)Math.Round(topLeftPx.Y),
                widthPx,
                heightPx,
                out luma);
        }
        catch
        {
            // 句柄重建期间 PointToScreen 也可能失败，采用同一退避策略。
            _backdropSampler.RecordCoordinateFailure(started);
        }

        // 采样期间若关闭、挂起或换屏，不让旧结果改变主题或覆盖刚安排的快采。
        if (generation != _backdropGeneration || !CanSampleBackdrop || !_backdropSampleTimer.IsEnabled) return;
        if (!success)
        {
            _backdropStableTicks = 0;
            _lastBackdropLuminance = double.NaN;
            _backdropFailureStreak = Math.Min(3, _backdropFailureStreak + 1);
            _backdropSampleTimer.Interval = BackdropIdleInterval * (1 << (_backdropFailureStreak - 1));
            return;
        }

        _backdropFailureStreak = 0;
        var wantLight = _backdropSampler.Hysteresis.Update(luma);
        var nextInterval = ComputeNextBackdropInterval(
            _backdropSampler.Hysteresis.HasPendingFlip,
            fg != _lastBackdropForegroundHwnd,
            _lastBackdropLuminance,
            luma,
            ref _backdropStableTicks);
        _lastBackdropForegroundHwnd = fg;
        _lastBackdropLuminance = luma;
        if (_backdropSampleTimer.Interval != nextInterval) _backdropSampleTimer.Interval = nextInterval;

        var target = wantLight ? 1.0 : 0.0;
        if (Math.Abs(_lightSurface.Target - target) > 0.01)
        {
            _lightSurface.SetTarget(target);
            HookRender();
        }
    }

    private static Color LerpColor(Color dark, Color light, double t)
    {
        var clamped = Math.Clamp(t, 0.0, 1.0);
        static byte Mix(byte a, byte b, double k) => (byte)Math.Clamp(Math.Round(a + ((b - a) * k)), 0, 255);
        return Color.FromArgb(
            Mix(dark.A, light.A, clamped),
            Mix(dark.R, light.R, clamped),
            Mix(dark.G, light.G, clamped),
            Mix(dark.B, light.B, clamped));
    }

    private static Brush LerpFrozenBrush(Color dark, Color light, double t)
    {
        var brush = new SolidColorBrush(LerpColor(dark, light, t));
        brush.Freeze();
        return brush;
    }

    private static Color AdjustAccentForLightSurface(Color c)
    {
        // 在 #F5F5F7 白岛上把高亮度荧光色平滑加深，保证清晰对比度
        var lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
        if (lum <= 0.58) return c;
        var scale = 0.62;
        return Color.FromArgb(
            c.A,
            (byte)Math.Clamp(Math.Round(c.R * scale), 0, 255),
            (byte)Math.Clamp(Math.Round(c.G * scale), 0, 255),
            (byte)Math.Clamp(Math.Round(c.B * scale), 0, 255));
    }

    private Color? ResolveSpectrumAccentForTheme(Color? accent, IslandActivity? mediaActivity = null)
    {
        var target = mediaActivity ?? ResolveActiveOrBackgroundMediaActivity();
        if (target?.IsInstrumental == true)
            return InstrumentalPrism.ResolveGoldForTheme(_lightSurface.Current);
        if (target is not null
            && string.Equals(target.ProviderId, MediaViewId, StringComparison.Ordinal)
            && ResolveArtistSpectrumAccent(ResolveArtistIntroKind(target.Title, target.Subtitle), _lightSurface.Current) is { } artistAccent)
        {
            return artistAccent;
        }
        if (_lightSurface.Current <= 0.5) return accent;
        return accent is { } c
            ? AdjustAccentForLightSurface(c)
            : Color.FromRgb(0x1D, 0x1D, 0x1F);
    }

    private void ApplySurfaceTheme(double amount, bool force = false)
    {
        var t = amount <= 0.002 ? 0.0 : (amount >= 0.998 ? 1.0 : Math.Clamp(amount, 0.0, 1.0));
        var atEndpoint = t == 0.0 || t == 1.0;
        if (!force && !atEndpoint && Math.Abs(t - _lastAppliedLightSurface) < 0.015)
            return;
        if (!force && Math.Abs(t - _lastAppliedLightSurface) < 1e-6)
            return;

        var isLight = t > 0.5;
        var lightFlipped = force || isLight != _lastAppliedIsLight;
        _lastAppliedLightSurface = t;
        _lastAppliedIsLight = isLight;

        // 1. 壳体、描边与工具栏外壳
        var shellFill = LerpFrozenBrush(DarkShellFillColor, LightShellFillColor, t);
        var shellPen = new Pen(LerpFrozenBrush(DarkShellStrokeColor, LightShellStrokeColor, t), 1);
        shellPen.Freeze();
        ThemeShellFillBrush = shellFill;
        BodyShape.ShapeFill = shellFill;
        BodyShape.ShapePen = shellPen;
        BodyShape.InvalidateVisual();

        ToolbarBackdrop.Fill = shellFill;
        ToolbarBackdrop.Stroke = LerpFrozenBrush(DarkToolbarStrokeColor, LightToolbarStrokeColor, t);
        ToolbarShadow.Fill = LerpFrozenBrush(DarkToolbarShadowColor, LightToolbarShadowColor, t);

        // 2. 文本、副标题、封面背板与滚动控件画刷（每次新建冻结画刷，确保 RollingClockText / MarqueeText 感知变更）
        ThemeCompactPrimaryBrush = LerpFrozenBrush(Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xF5, 0x1D, 0x1D, 0x1F), t);
        ThemeExpandedPrimaryBrush = LerpFrozenBrush(Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xFA, 0x1D, 0x1D, 0x1F), t);
        ThemeSecondaryBrush = LerpFrozenBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x9E, 0x1D, 0x1D, 0x1F), t);
        ThemeMutedBrush = LerpFrozenBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x7A, 0x1D, 0x1D, 0x1F), t);
        ThemeTileSurfaceBrush = LerpFrozenBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x0D, 0x00, 0x00, 0x00), t);
        ThemeTrackBrush = LerpFrozenBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x38, 0x00, 0x00, 0x00), t);

        var compactSubBrush = LerpFrozenBrush(Color.FromArgb(0x8F, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x8F, 0x1D, 0x1D, 0x1F), t);
        CompactTitle.Foreground = ThemeCompactPrimaryBrush;
        CompactRollingClock.Foreground = ThemeCompactPrimaryBrush;
        CompactAgyMarquee.Foreground = ThemeCompactPrimaryBrush;
        CompactSubtitle.Foreground = compactSubBrush;
        CompactSubtitleMarquee.Foreground = compactSubBrush;
        CompactArtBackdrop.Background = LerpFrozenBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x12, 0x00, 0x00, 0x00), t);
        ApplyCompactGlyphForeground(_activity);

        ExpandedTitle.Foreground = ThemeExpandedPrimaryBrush;
        ExpandedTitleMarquee.Foreground = ThemeExpandedPrimaryBrush;
        ExpandedRollingClock.Foreground = ThemeExpandedPrimaryBrush;
        ExpandedSubtitle.Foreground = ThemeSecondaryBrush;
        ExpandedSubtitleMarquee.Foreground = ThemeSecondaryBrush;
        ExpandedArtBackdrop.Background = LerpFrozenBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x0F, 0x00, 0x00, 0x00), t);
        ArtworkFallback.Foreground = LerpFrozenBrush(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x59, 0x1D, 0x1D, 0x1F), t);

        // 3. 进度条、时间轴、柱状图、歌词与频谱
        ProgressTrack.Background = ThemeTrackBrush;
        MediaTimelineText.Foreground = LerpFrozenBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x9E, 0x1D, 0x1D, 0x1F), t);
        MediaElapsedText.Foreground = MediaRemainingText.Foreground = MediaTimelineText.Foreground;
        ProgressThumb.Fill = ThemeExpandedPrimaryBrush;
        ProgressGhost.Background = LerpFrozenBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x28, 0x1D, 0x1D, 0x1F), t);
        ProgressTip.Background = LerpFrozenBrush(Color.FromArgb(0xF2, 0xF5, 0xF5, 0xF7), Color.FromArgb(0xF2, 0x24, 0x24, 0x27), t);
        ProgressTipText.Foreground = LerpFrozenBrush(Color.FromRgb(0x11, 0x11, 0x11), Color.FromRgb(0xFA, 0xFA, 0xFA), t);
        Chart.BarBrush = LerpFrozenBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xE0, 0x1D, 0x1D, 0x1F), t);
        Chart.FloorBrush = LerpFrozenBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x24, 0x00, 0x00, 0x00), t);
        ChartCaption.Foreground = LerpFrozenBrush(Color.FromArgb(0x8F, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x8F, 0x1D, 0x1D, 0x1F), t);

        ApplyLyricPalette(t, force: true);
        ApplyMediaCardSpecialTheme(t, force: true);

        if (Spectrum.Visibility == Visibility.Visible)
            Spectrum.SetAccent(ResolveSpectrumAccentForTheme(_activity?.AccentColor));
        if (_mediaPulseDisplayed)
            ApplyMediaSplitSpectrumAccent(force: true);

        // 4. 媒体传输按钮、节电按钮、AirPods 入口与天气设置按钮
        ApplyTransportButtonColors(t);
        UpdatePowerSaverVisuals();
        ApplyBatteryAirPodsLinkStyle();
        UpdateWeatherSettingsButtonVisuals();

        // 5. 右侧 Split 气泡内容
        var bannerFg = LerpFrozenBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xF2, 0x1D, 0x1D, 0x1F), t);
        MediaSplitBannerText.Foreground = bannerFg;
        MediaSplitBannerArtClip.Background = LerpFrozenBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x12, 0x00, 0x00, 0x00), t);
        MediaSplitBannerGlyph.Foreground = LerpFrozenBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xE0, 0x1D, 0x1D, 0x1F), t);
        AgySplitBannerText.Foreground = bannerFg;
        PluginSplitText.Foreground = bannerFg;
        if (lightFlipped) UpdatePluginTheme();
        MilestoneSplitBannerText.Foreground = bannerFg;
        if (_hintGlyphDisplayed && _activeMilestoneBanner is { } hintItem) UpdateHintGlyphVisualContent(hintItem);
        else if (_transient is not null) UpdateTransientVisualContent(_transient);
        else SplitGlyph.Foreground = bannerFg;
        ApplyMilestoneBannerTheme();
        ApplyBootGreetingTheme();

        // 6. 离散亮/暗子视图更新（仅在跨 0.5 阈值或 force 时重建子行，保证 120fps 零卡顿）
        if (lightFlipped)
        {
            WelcomeView.IsLightSurface = isLight;
            UpdateView.IsLightSurface = isLight;
            AgySplitSpinner.SetLightSurface(isLight);
            UpdateProgressGlowBrushes(isLight);
            RefreshToolbarStates();
            ApplyAgyQuotaTheme(rebuildIfVisible: true);
            ApplyAgyTasksPopoverTheme();
            ApplyShelfTheme(rebuildRowsIfVisible: true);
            ApplyRecentMediaTheme(rebuildRowsIfVisible: true);
            ApplyAirPodsTheme();
        }
    }

    private void ApplyTransportButtonColors(double t)
    {
        var glyphBrush = LerpFrozenBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xE8, 0x1D, 0x1D, 0x1F), t);
        PrevGlyph.Foreground = glyphBrush;
        PlayPauseGlyph.Foreground = glyphBrush;
        NextGlyph.Foreground = glyphBrush;
        ApplyMusicVolumeColors(glyphBrush);
        AudioOutputDivider.Background = LerpFrozenBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x1E, 0x00, 0x00, 0x00), t);
        if (_audioDevice is not null) UpdateAudioOutputVisuals(_audioDevice.CurrentOutput);
        else AudioOutputGlyph.Foreground = glyphBrush;

        ApplySingleTransportButtonBackground(PrevButton, PrevButton.IsMouseOver);
        ApplySingleTransportButtonBackground(PlayButton, PlayButton.IsMouseOver);
        ApplySingleTransportButtonBackground(NextButton, NextButton.IsMouseOver);
        ApplySingleTransportButtonBackground(AudioOutputButton, AudioOutputButton.IsMouseOver);
        ApplySingleTransportButtonBackground(RecentAudioOutputButton, RecentAudioOutputButton.IsMouseOver);
        ApplySingleTransportButtonBackground(EmptyAudioOutputButton, EmptyAudioOutputButton.IsMouseOver);
    }

    private void ApplySingleTransportButtonBackground(Border btn, bool hovered)
    {
        var t = Math.Clamp(_lightSurface.Current, 0.0, 1.0);
        var visual = btn.Child as Border ?? btn;
        visual.Background = hovered
            ? LerpFrozenBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x22, 0x00, 0x00, 0x00), t)
            : LerpFrozenBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x12, 0x00, 0x00, 0x00), t);
    }

    private void UpdateWeatherSettingsButtonVisuals()
    {
        var show = _activity is not null && Providers.WeatherProvider.IsSettingsPromptActivity(_activity);
        WeatherSettingsButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        WeatherSettingsLabel.Text = Loc.Island.WeatherOpenSettingsButton;
        var t = Math.Clamp(_lightSurface.Current, 0.0, 1.0);

        var bg = _weatherSettingsPressed
            ? LerpFrozenBrush(Color.FromArgb(0x38, 0x60, 0xA5, 0xFA), Color.FromArgb(0x30, 0x00, 0x66, 0xCC), t)
            : _weatherSettingsHovering
                ? LerpFrozenBrush(Color.FromArgb(0x2B, 0x60, 0xA5, 0xFA), Color.FromArgb(0x22, 0x00, 0x66, 0xCC), t)
                : LerpFrozenBrush(Color.FromArgb(0x1E, 0x60, 0xA5, 0xFA), Color.FromArgb(0x16, 0x00, 0x66, 0xCC), t);
        var border = LerpFrozenBrush(Color.FromArgb(0x52, 0x60, 0xA5, 0xFA), Color.FromArgb(0x42, 0x00, 0x66, 0xCC), t);
        var fg = LerpFrozenBrush(Color.FromArgb(0xFA, 0xBF, 0xDB, 0xFE), Color.FromArgb(0xFF, 0x00, 0x55, 0xB3), t);

        WeatherSettingsButton.Background = bg;
        WeatherSettingsButton.BorderBrush = border;
        WeatherSettingsGlyph.Foreground = fg;
        WeatherSettingsLabel.Foreground = fg;
    }

    internal bool IsWeatherSettingsButtonVisible => WeatherSettingsButton.Visibility == Visibility.Visible;

    internal bool ClickWeatherSettingsButtonForTest()
    {
        if (!IsWeatherSettingsButtonVisible) return false;
        OnOpenWeatherSettings?.Invoke();
        return true;
    }

    // ================= 统一右侧里程碑 / 轻提示横幅协调器（防碰撞 + 当前视图免打扰）=================

    private bool IsViewingProvider(string ownerProviderId)
    {
        if (string.IsNullOrEmpty(ownerProviderId)) return false;

        if (string.Equals(ownerProviderId, Providers.AgyQuotaProvider.ProviderKey, StringComparison.Ordinal))
        {
            // 收起态 AGY 胶囊不展示其余池或备号全貌，仅在展开完整 AGY 配额卡片时才免打扰
            return IsAgyQuotaCardVisible;
        }

        if (_shelfMode is null && !_airpodsActive && !_recentMediaActive && !_agyQuotaDemoActive
            && string.Equals(_activity?.ProviderId, ownerProviderId, StringComparison.Ordinal))
            return true;

        return string.Equals(_lockedView, ownerProviderId, StringComparison.Ordinal)
            || string.Equals(_peeking, ownerProviderId, StringComparison.Ordinal);
    }

    /// <summary>当前右侧横幅是否为麦克风静音 / 取消静音提示 —— 这类隐私提示在任何岛体形态下都要可见。</summary>
    private bool IsMuteHintActive =>
        _milestoneBannerActive && _activeMilestoneBanner is { Kind: SideBannerKind.MicMute };

    /// <summary>系统静音这类隐私 / 静音瞬时事件：非胶囊态也照常弹出右侧小圆。</summary>
    private static bool IsPrivacyTransient(IslandActivity? activity) =>
        activity is { Id: "volume:muted" };

    /// <summary>把静音轻提示画进 SplitGlyph（与瞬时事件共用 32px 字形小圆）。</summary>
    private void UpdateHintGlyphVisualContent(SideBannerItem item)
    {
        SplitGlyph.Text = item.Glyph ?? string.Empty;
        SplitGlyph.Foreground = LerpFrozenBrush(item.DarkAccent, item.LightAccent, Math.Clamp(_lightSurface.Current, 0.0, 1.0));
    }

    private static bool IsAgyContextMilestoneKind(SideBannerKind kind) => kind is
        SideBannerKind.AgyContextWarning
        or SideBannerKind.AgyContextCritical
        or SideBannerKind.AgyContextOverflow
        or SideBannerKind.AgyContextCompacted;

    private bool IsViewingMilestoneItem(SideBannerItem item)
    {
        if (item.Kind == SideBannerKind.PluginNotice) return item.OwnerProviderId == _pluginId;
        if (IsAgyContextMilestoneKind(item.Kind))
        {
            // 上下文横幅仅在用户正查看任务浮层/预览卡或展开完整 AGY 卡片（此时 Split 隐藏）时免打扰；
            // 主岛处于 AGY 收起胶囊时（只显示额度），仍允许弹出上下文告警横幅。
            return _agyTasksPopoverOpen
                || IsAgyContextPreviewWindowVisible
                || IsAgyQuotaCardVisible;
        }

        return IsViewingProvider(item.OwnerProviderId);
    }

    private bool IsViewingMilestoneOwner =>
        _activeMilestoneBanner is not null && IsViewingMilestoneItem(_activeMilestoneBanner);

    private void OnClockTopOfHour(DateTime hour)
    {
        var item = new SideBannerItem(
            Kind: SideBannerKind.ClockTopOfHour,
            OwnerProviderId: "clock",
            Text: $"{hour:HH:00}",
            Glyph: "\uE823",
            UseDot: false,
            DarkAccent: Color.FromArgb(0xFF, 0x60, 0xA5, 0xFA),
            LightAccent: Color.FromArgb(0xFF, 0x00, 0x66, 0xCC));
        TryEnqueueMilestoneBanner(item);
    }

    private void OnBatteryDropMilestone(int percent)
    {
        var (darkAcc, lightAcc) = percent <= 20
            ? (Color.FromArgb(0xFF, 0xFF, 0x45, 0x3A), Color.FromArgb(0xFF, 0xD7, 0x00, 0x15))
            : percent <= 30
                ? (Color.FromArgb(0xFF, 0xFF, 0xD6, 0x0A), Color.FromArgb(0xFF, 0xB2, 0x50, 0x00))
                : (Color.FromArgb(0xFF, 0x60, 0xA5, 0xFA), Color.FromArgb(0xFF, 0x00, 0x66, 0xCC));

        var item = new SideBannerItem(
            Kind: SideBannerKind.BatteryDrop,
            OwnerProviderId: "power",
            Text: Loc.Island.BatteryDropMilestone(percent),
            Glyph: null,
            UseDot: false,
            DarkAccent: darkAcc,
            LightAccent: lightAcc);
        TryEnqueueMilestoneBanner(item);
    }

    private void OnBatteryChargeThreshold(int percent)
    {
        var text = percent >= 100 ? Loc.Island.BatteryCharged100 : Loc.Island.BatteryCharged80;
        var item = new SideBannerItem(
            Kind: SideBannerKind.BatteryCharged,
            OwnerProviderId: "power",
            Text: text,
            Glyph: null,
            UseDot: true,
            DarkAccent: Color.FromArgb(0xFF, 0x34, 0xC7, 0x59),
            LightAccent: Color.FromArgb(0xFF, 0x24, 0x8A, 0x3D));
        TryEnqueueMilestoneBanner(item);
    }

    private void OnAgyMilestoneTriggered(AgyMilestoneEvent ev)
    {
        if (ev.Kind == AgyMilestoneKind.AltFiveHourReady)
        {
            var item = new SideBannerItem(
                Kind: SideBannerKind.AgyAltReady,
                OwnerProviderId: Providers.AgyQuotaProvider.ProviderKey,
                Text: Loc.Island.AgyAltFiveHourReady(ev.AccountLabel),
                Glyph: null,
                UseDot: true,
                DarkAccent: Color.FromArgb(0xFF, 0x34, 0xC7, 0x59),
                LightAccent: Color.FromArgb(0xFF, 0x24, 0x8A, 0x3D));
            TryEnqueueMilestoneBanner(item);
            return;
        }

        if (ev.Kind == AgyMilestoneKind.QuotaDrop10)
        {
            var (darkAcc, lightAcc) = ev.Percent <= 20
                ? (Color.FromArgb(0xFF, 0xFF, 0x45, 0x3A), Color.FromArgb(0xFF, 0xD7, 0x00, 0x15))
                : ev.Percent <= 50
                    ? (Color.FromArgb(0xFF, 0xFF, 0xD6, 0x0A), Color.FromArgb(0xFF, 0xB2, 0x50, 0x00))
                    : (Color.FromArgb(0xFF, 0x60, 0xA5, 0xFA), Color.FromArgb(0xFF, 0x00, 0x66, 0xCC));

            var item = new SideBannerItem(
                Kind: SideBannerKind.AgyQuotaDrop,
                OwnerProviderId: Providers.AgyQuotaProvider.ProviderKey,
                Text: Loc.Island.AgyQuotaDropMilestone(ev.PoolLabel, ev.Percent),
                Glyph: null,
                UseDot: false,
                DarkAccent: darkAcc,
                LightAccent: lightAcc);
            TryEnqueueMilestoneBanner(item);
            return;
        }

        if (ev.Kind == AgyMilestoneKind.ContextWarning80)
        {
            TryEnqueueMilestoneBanner(new SideBannerItem(
                Kind: SideBannerKind.AgyContextWarning,
                OwnerProviderId: Providers.AgyQuotaProvider.ProviderKey,
                Text: Loc.Island.AgyContextMilestoneWarning(ev.Percent),
                Glyph: null,
                UseDot: true,
                DarkAccent: Color.FromArgb(0xFF, 0xFF, 0xD6, 0x0A),
                LightAccent: Color.FromArgb(0xFF, 0xB2, 0x50, 0x00),
                DwellMs: 3000,
                OnClick: () => OpenAgyTasksPopoverFromContextMilestone()));
            return;
        }

        if (ev.Kind == AgyMilestoneKind.ContextCritical92)
        {
            TryEnqueueMilestoneBanner(new SideBannerItem(
                Kind: SideBannerKind.AgyContextCritical,
                OwnerProviderId: Providers.AgyQuotaProvider.ProviderKey,
                Text: Loc.Island.AgyContextMilestoneCritical(ev.Percent),
                Glyph: null,
                UseDot: true,
                DarkAccent: Color.FromArgb(0xFF, 0xFF, 0x45, 0x3A),
                LightAccent: Color.FromArgb(0xFF, 0xD7, 0x00, 0x15),
                DwellMs: 3500,
                OnClick: () => OpenAgyTasksPopoverFromContextMilestone()));
            return;
        }

        if (ev.Kind == AgyMilestoneKind.ContextOverflow)
        {
            TryEnqueueMilestoneBanner(new SideBannerItem(
                Kind: SideBannerKind.AgyContextOverflow,
                OwnerProviderId: Providers.AgyQuotaProvider.ProviderKey,
                Text: Loc.Island.AgyContextMilestoneOverflow,
                Glyph: null,
                UseDot: true,
                DarkAccent: Color.FromArgb(0xFF, 0xFF, 0x45, 0x3A),
                LightAccent: Color.FromArgb(0xFF, 0xD7, 0x00, 0x15),
                DwellMs: 3500,
                OnClick: () => OpenAgyTasksPopoverFromContextMilestone()));
            return;
        }

        if (ev.Kind == AgyMilestoneKind.ContextCompacted)
        {
            var savedLabel = AgyQuotaFormat.FormatTokens(Math.Max(0L, ev.SavedTokens));
            TryEnqueueMilestoneBanner(new SideBannerItem(
                Kind: SideBannerKind.AgyContextCompacted,
                OwnerProviderId: Providers.AgyQuotaProvider.ProviderKey,
                Text: Loc.Island.AgyContextMilestoneCompacted(savedLabel),
                Glyph: null,
                UseDot: true,
                DarkAccent: Color.FromArgb(0xFF, 0x34, 0xC7, 0x59),
                LightAccent: Color.FromArgb(0xFF, 0x24, 0x8A, 0x3D),
                DwellMs: 3600,
                OnClick: () => OpenAgyTasksPopoverFromContextMilestone()));
        }
    }

    private long CurrentMilestoneClockMs() => MilestoneClockMsOverrideForTest ?? Environment.TickCount64;

    private static bool IsMilestoneEnqueuedTimestampExpired(long enqueuedAtMs, long nowMs) =>
        enqueuedAtMs > 0 && nowMs >= enqueuedAtMs && (nowMs - enqueuedAtMs) > MaxMilestoneDeferMs;

    private bool TryEnqueueMilestoneBanner(SideBannerItem item)
    {
        if (_isClosed || _renderingSuspended) return false;
        if (string.IsNullOrWhiteSpace(item.Text)) return false;

        // 当前视图免打扰：用户正在看/钉住该模块时静默抑制
        if (IsViewingMilestoneItem(item))
            return false;

        var stamped = item.EnqueuedAtMs > 0
            ? item
            : item with { EnqueuedAtMs = CurrentMilestoneClockMs() };

        if (!_milestoneBannerActive || _activeMilestoneBanner?.Kind == SideBannerKind.PluginNotice)
        {
            ShowMilestoneBanner(stamped, crossFade: false);
            return true;
        }

        // 同类型高频/状态翻转轻提示（如亮度连续调节、大写锁定、静音、勿扰、省电）就地平滑替换，不堆积队列
        if (_activeMilestoneBanner is not null
            && stamped.ReplaceActiveSameKind
            && _activeMilestoneBanner.Kind == stamped.Kind)
        {
            ShowMilestoneBanner(stamped, crossFade: false);
            return true;
        }

        // 去重（同类型同文案已在展示或已在队列）
        if (_activeMilestoneBanner is not null
            && _activeMilestoneBanner.Kind == stamped.Kind
            && string.Equals(_activeMilestoneBanner.Text, stamped.Text, StringComparison.Ordinal))
            return false;

        foreach (var queued in _milestoneBannerQueue)
        {
            if (queued.Kind == stamped.Kind && string.Equals(queued.Text, stamped.Text, StringComparison.Ordinal))
                return false;
        }

        while (_milestoneBannerQueue.Count >= MilestoneBannerMaxQueue)
            _milestoneBannerQueue.Dequeue();

        _milestoneBannerQueue.Enqueue(stamped);
        return true;
    }

    private void ShowMilestoneBanner(SideBannerItem item, bool crossFade)
    {
        var shouldCrossFade = crossFade
            && _milestoneBannerDisplayed
            && _milestoneBannerOpacity.Current > 0.35
            && MilestoneSplitBannerHost.Opacity > 0.15;

        if (shouldCrossFade)
            CaptureMilestoneBannerSwapSnapshot();
        else
            EndMilestoneBannerSwapTransition();

        _activeMilestoneBanner = item;
        _milestoneBannerActive = true;
        _activeMilestoneEnqueuedAtMs = item.EnqueuedAtMs > 0 ? item.EnqueuedAtMs : CurrentMilestoneClockMs();
        _milestoneBannerTimerArmedForCurrent = false;
        StopMilestoneBannerTimer();

        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        _milestoneBannerBubbleWidth = MeasureMilestoneBannerBubbleWidth(item, ppd > 0 ? ppd : 1.0);
        MilestoneSplitBannerHost.Width = _milestoneBannerBubbleWidth;

        MilestoneSplitBannerDot.Visibility = item.UseDot ? Visibility.Visible : Visibility.Collapsed;
        MilestoneSplitBannerGlyph.Visibility = (!item.UseDot && !string.IsNullOrEmpty(item.Glyph))
            ? Visibility.Visible
            : Visibility.Collapsed;
        MilestoneSplitBannerGlyph.Text = item.Glyph ?? string.Empty;
        MilestoneSplitBannerText.Text = item.Text;
        ApplyMilestoneBannerTheme();

        if (shouldCrossFade && MilestoneSplitBannerSwapSnapshot.Source is not null)
        {
            _milestoneBannerSwapActive = true;
            _milestoneBannerSwap.SnapTo(0);
            _milestoneBannerSwap.SetTarget(1);
            ApplyMilestoneBannerSwapVisuals();
        }
        else if (shouldCrossFade)
        {
            EndMilestoneBannerSwapTransition();
        }

        // 计时器交由 ApplyState 里的 SyncMilestoneBannerTimer 按实际可见性武装：
        // 若此刻正被瞬时圆点 / 隐私点 / 展开态遮挡，先暂停计时，待真正露出后再计满停留时长。
        ApplyState(animate: true);
    }

    private bool SyncMilestoneBannerTimer(bool currentlyVisible)
    {
        if (!_milestoneBannerActive || _activeMilestoneBanner is null)
        {
            if (_milestoneBannerTimerArmedForCurrent || _milestoneBannerTimer?.IsEnabled == true)
                StopMilestoneBannerTimer();
            _milestoneBannerTimerArmedForCurrent = false;
            return false;
        }

        if (!currentlyVisible)
        {
            if (_milestoneBannerTimerArmedForCurrent || _milestoneBannerTimer?.IsEnabled == true)
                StopMilestoneBannerTimer();
            _milestoneBannerTimerArmedForCurrent = false;
            return false;
        }

        if (!_milestoneBannerTimerArmedForCurrent)
        {
            if (IsMilestoneEnqueuedTimestampExpired(_activeMilestoneEnqueuedAtMs, CurrentMilestoneClockMs()))
            {
                StopMilestoneBannerTimer();
                AdvanceMilestoneBannerQueue();
                return true;
            }

            _milestoneBannerTimerArmedForCurrent = true;
            RestartMilestoneBannerTimer();
        }

        return false;
    }

    private void ApplyMilestoneBannerTheme()
    {
        if (_activeMilestoneBanner is not { } item) return;
        var accent = LerpFrozenBrush(item.DarkAccent, item.LightAccent, Math.Clamp(_lightSurface.Current, 0.0, 1.0));
        MilestoneSplitBannerDot.Background = accent;
        MilestoneSplitBannerGlyph.Foreground = accent;
    }

    private double MeasureMilestoneBannerBubbleWidth(SideBannerItem item, double pixelsPerDip)
    {
        var textW = Math.Min(MilestoneBannerMaxTextWidth, MeasureText(item.Text, MilestoneBannerFontSize, FontWeights.Medium, pixelsPerDip));
        var iconTake = item.UseDot ? (7.0 + 6.0) : (!string.IsNullOrEmpty(item.Glyph) ? (12.0 + 6.0) : 0.0);
        return Math.Clamp(Math.Ceiling(12.0 + iconTake + textW + 12.0), MilestoneBannerMinWidth, MilestoneBannerMaxWidth);
    }

    private void CaptureMilestoneBannerSwapSnapshot()
    {
        try
        {
            var hostW = !double.IsNaN(MilestoneSplitBannerHost.Width) && MilestoneSplitBannerHost.Width > 0
                ? MilestoneSplitBannerHost.Width
                : Math.Max(SplitDotSize, _milestoneBannerBubbleWidth);
            const double hostH = SplitDotSize;
            var dpi = VisualTreeHelper.GetDpi(this);
            var pxW = Math.Max(1, (int)Math.Ceiling(hostW * dpi.DpiScaleX));
            var pxH = Math.Max(1, (int)Math.Ceiling(hostH * dpi.DpiScaleY));
            var rtb = new RenderTargetBitmap(pxW, pxH, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);

            var prevOpacity = MilestoneSplitBannerPanel.Opacity;
            var prevShiftY = MilestoneSplitBannerSwapInShift.Y;
            MilestoneSplitBannerPanel.Opacity = 1;
            MilestoneSplitBannerSwapInShift.Y = 0;
            MilestoneSplitBannerHost.Measure(new Size(hostW, hostH));
            MilestoneSplitBannerHost.Arrange(new Rect(0, 0, hostW, hostH));
            rtb.Render(MilestoneSplitBannerPanel);
            MilestoneSplitBannerPanel.Opacity = prevOpacity;
            MilestoneSplitBannerSwapInShift.Y = prevShiftY;
            rtb.Freeze();

            _milestoneBannerSwapHostWidth = hostW;
            MilestoneSplitBannerSwapSnapshot.Source = rtb;
            MilestoneSplitBannerSwapSnapshot.Width = hostW;
            MilestoneSplitBannerSwapSnapshot.Height = hostH;
            MilestoneSplitBannerSwapSnapshot.Visibility = Visibility.Visible;
            MilestoneSplitBannerSwapSnapshot.Opacity = 1;
            MilestoneSplitBannerSwapOutShift.Y = 0;
        }
        catch
        {
            MilestoneSplitBannerSwapSnapshot.Source = null;
            MilestoneSplitBannerSwapSnapshot.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyMilestoneBannerSwapVisuals()
    {
        var swap = Math.Clamp(_milestoneBannerSwap.Current, 0, 1);
        var fadeOut = Math.Clamp(1.0 - (swap * 1.65), 0, 1);
        var fadeIn = Math.Clamp((swap - 0.14) / 0.72, 0, 1);

        if (MilestoneSplitBannerSwapSnapshot.Source is not null)
        {
            MilestoneSplitBannerSwapSnapshot.Opacity = fadeOut;
            MilestoneSplitBannerSwapOutShift.Y = (1.0 - fadeOut) * -MilestoneBannerSwapShiftPx;
        }

        MilestoneSplitBannerPanel.Opacity = fadeIn;
        MilestoneSplitBannerSwapInShift.Y = (1.0 - fadeIn) * MilestoneBannerSwapShiftPx;
    }

    private void EndMilestoneBannerSwapTransition()
    {
        _milestoneBannerSwapActive = false;
        _milestoneBannerSwap.SnapTo(1);
        MilestoneSplitBannerSwapSnapshot.Visibility = Visibility.Collapsed;
        MilestoneSplitBannerSwapSnapshot.Source = null;
        MilestoneSplitBannerSwapSnapshot.Opacity = 0;
        MilestoneSplitBannerSwapOutShift.Y = 0;
        MilestoneSplitBannerPanel.Opacity = 1;
        MilestoneSplitBannerSwapInShift.Y = 0;
        _milestoneBannerSwapHostWidth = 0;
    }

    private void RestartMilestoneBannerTimer()
    {
        var intervalMs = Math.Clamp(_activeMilestoneBanner?.DwellMs ?? MilestoneBannerDurationMs, 800, 10_000);
        if (_milestoneBannerTimer is null)
        {
            _milestoneBannerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
            _milestoneBannerTimer.Tick += OnMilestoneBannerTimeout;
        }
        else
        {
            _milestoneBannerTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        }
        _milestoneBannerTimer.Stop();
        _milestoneBannerTimer.Start();
    }

    private void OnMilestoneBannerClick(object sender, MouseButtonEventArgs e)
    {
        if (_activeMilestoneBanner?.OnClick is not { } onClick) return;
        e.Handled = true;
        InvokeActiveMilestoneBannerClick();
    }

    private bool InvokeActiveMilestoneBannerClick()
    {
        if (_activeMilestoneBanner?.OnClick is not { } onClick) return false;
        try { onClick(); }
        catch (Exception ex) { Diag.Log($"[island] SideBanner click failed: {ex.GetType().Name}"); }
        StopMilestoneBannerTimer();
        AdvanceMilestoneBannerQueue();
        return true;
    }

    public void BindSideAlerts(Providers.SideAlertsProvider provider)
    {
        UnbindSideAlerts();
        _sideAlerts = provider;

        _sideCapsHandler = isOn => DispatchSideAlert(() => OnCapsLockChanged(isOn));
        _sideMicMuteHandler = muted => DispatchSideAlert(() => OnMicMuteChanged(muted));
        _sideBrightnessHandler = pct => DispatchSideAlert(() => OnBrightnessChanged(pct));
        _sideDownloadHandler = ev => DispatchSideAlert(() => OnDownloadCompleted(ev));
        _sidePowerSaverHandler = isOn => DispatchSideAlert(() => OnPowerSaverToggled(isOn));

        provider.CapsLockChanged += _sideCapsHandler;
        provider.MicMuteChanged += _sideMicMuteHandler;
        provider.BrightnessChanged += _sideBrightnessHandler;
        provider.DownloadCompleted += _sideDownloadHandler;
        provider.PowerSaverToggled += _sidePowerSaverHandler;
    }

    public void UnbindSideAlerts()
    {
        if (_sideAlerts is { } p)
        {
            if (_sideCapsHandler is not null) p.CapsLockChanged -= _sideCapsHandler;
            if (_sideMicMuteHandler is not null) p.MicMuteChanged -= _sideMicMuteHandler;
            if (_sideBrightnessHandler is not null) p.BrightnessChanged -= _sideBrightnessHandler;
            if (_sideDownloadHandler is not null) p.DownloadCompleted -= _sideDownloadHandler;
            if (_sidePowerSaverHandler is not null) p.PowerSaverToggled -= _sidePowerSaverHandler;
        }
        _sideAlerts = null;
        _sideCapsHandler = null;
        _sideMicMuteHandler = null;
        _sideBrightnessHandler = null;
        _sideDownloadHandler = null;
        _sidePowerSaverHandler = null;
    }

    private void DispatchSideAlert(Action action)
    {
        if (_isClosed) return;
        if (Dispatcher.CheckAccess())
        {
            action();
            return;
        }
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
    }

    private void OnCapsLockChanged(bool isOn)
    {
        var item = new SideBannerItem(
            Kind: SideBannerKind.CapsLock,
            OwnerProviderId: string.Empty,
            Text: isOn ? Loc.Island.SideCapsLockOn : Loc.Island.SideCapsLockOff,
            Glyph: "\uE8D2",
            UseDot: false,
            DarkAccent: isOn ? Color.FromArgb(0xFF, 0x60, 0xA5, 0xFA) : Color.FromArgb(0xFF, 0xA1, 0xA1, 0xAA),
            LightAccent: isOn ? Color.FromArgb(0xFF, 0x00, 0x66, 0xCC) : Color.FromArgb(0xFF, 0x6E, 0x6E, 0x73),
            DwellMs: 1500,
            ReplaceActiveSameKind: true);
        TryEnqueueMilestoneBanner(item);
    }

    private void OnMicMuteChanged(bool isMuted)
    {
        var item = new SideBannerItem(
            Kind: SideBannerKind.MicMute,
            OwnerProviderId: string.Empty,
            Text: isMuted ? Loc.Island.SideMicMuted : Loc.Island.SideMicUnmuted,
            Glyph: isMuted ? "\uEC54" : "\uE720",
            UseDot: false,
            DarkAccent: isMuted ? Color.FromArgb(0xFF, 0xFF, 0x45, 0x3A) : Color.FromArgb(0xFF, 0x34, 0xC7, 0x59),
            LightAccent: isMuted ? Color.FromArgb(0xFF, 0xD7, 0x00, 0x15) : Color.FromArgb(0xFF, 0x24, 0x8A, 0x3D),
            DwellMs: 1800,
            ReplaceActiveSameKind: true);
        TryEnqueueMilestoneBanner(item);
    }

    private void OnBrightnessChanged(int percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        var item = new SideBannerItem(
            Kind: SideBannerKind.Brightness,
            OwnerProviderId: string.Empty,
            Text: Loc.Island.SideBrightness(clamped),
            Glyph: "\uE706",
            UseDot: false,
            DarkAccent: Color.FromArgb(0xFF, 0xFF, 0xD6, 0x0A),
            LightAccent: Color.FromArgb(0xFF, 0xB2, 0x50, 0x00),
            DwellMs: 1800,
            ReplaceActiveSameKind: true);
        TryEnqueueMilestoneBanner(item);
    }

    private void OnDownloadCompleted(Providers.DownloadCompletedEvent ev, Action? onClickOverride = null)
    {
        var item = new SideBannerItem(
            Kind: SideBannerKind.DownloadComplete,
            OwnerProviderId: string.Empty,
            Text: ev.IsDirectFile
                ? (Loc.IsZh ? $"下载目录新增文件 · {ev.FileName}" : $"New file in Downloads · {ev.FileName}")
                : Loc.Island.SideDownloadCompleted(ev.FileName),
            Glyph: "\uE896",
            UseDot: false,
            DarkAccent: Color.FromArgb(0xFF, 0x34, 0xC7, 0x59),
            LightAccent: Color.FromArgb(0xFF, 0x24, 0x8A, 0x3D),
            DwellMs: 3200,
            ReplaceActiveSameKind: false,
            OnClick: onClickOverride ?? (() => Providers.SideAlertsProvider.RevealInExplorer(ev.FullPath)));
        TryEnqueueMilestoneBanner(item);
    }

    private void OnPowerSaverToggled(bool isOn)
    {
        var item = new SideBannerItem(
            Kind: SideBannerKind.PowerSaverToggle,
            OwnerProviderId: "power",
            Text: isOn ? Loc.Island.SidePowerSaverOn : Loc.Island.SidePowerSaverOff,
            Glyph: "\uEBC0",
            UseDot: false,
            DarkAccent: isOn ? Color.FromArgb(0xFF, 0xF5, 0xB8, 0x2E) : Color.FromArgb(0xFF, 0xA1, 0xA1, 0xAA),
            LightAccent: isOn ? Color.FromArgb(0xFF, 0xB4, 0x53, 0x09) : Color.FromArgb(0xFF, 0x6E, 0x6E, 0x73),
            DwellMs: 2000,
            ReplaceActiveSameKind: true);
        TryEnqueueMilestoneBanner(item);
    }

    private void StopMilestoneBannerTimer()
    {
        _milestoneBannerTimer?.Stop();
    }

    private void OnMilestoneBannerTimeout(object? sender, EventArgs e)
    {
        StopMilestoneBannerTimer();
        if (_isClosed) return;
        AdvanceMilestoneBannerQueue();
    }

    private void AdvanceMilestoneBannerQueue()
    {
        var nowMs = CurrentMilestoneClockMs();
        while (_milestoneBannerQueue.Count > 0)
        {
            var next = _milestoneBannerQueue.Dequeue();
            if (IsViewingMilestoneItem(next)
                || IsMilestoneEnqueuedTimestampExpired(next.EnqueuedAtMs, nowMs))
            {
                continue;
            }
            ShowMilestoneBanner(next, crossFade: true);
            return;
        }

        _milestoneBannerActive = false;
        _activeMilestoneBanner = null;
        _activeMilestoneEnqueuedAtMs = 0;
        _milestoneBannerTimerArmedForCurrent = false;
        ApplyState(animate: true);
    }

    private void DismissMilestoneIfViewingCurrent()
    {
        if (!_milestoneBannerActive || !IsViewingMilestoneOwner) return;
        StopMilestoneBannerTimer();
        AdvanceMilestoneBannerQueue();
    }

    internal bool IsMilestoneBannerActive => _milestoneBannerActive;
    internal bool IsMilestoneBannerDisplayed => _milestoneBannerDisplayed;
    internal bool IsMilestoneBannerTimerRunningForTest => _milestoneBannerTimer?.IsEnabled == true;
    internal string MilestoneBannerText => MilestoneSplitBannerText.Text;
    internal int MilestoneBannerQueueCount => _milestoneBannerQueue.Count;
    internal bool IsMilestoneBannerDotVisible => MilestoneSplitBannerDot.Visibility == Visibility.Visible;

    internal void TriggerClockTopOfHourForTest(DateTime hour) => OnClockTopOfHour(hour);
    internal void TriggerBatteryDropMilestoneForTest(int percent) => OnBatteryDropMilestone(percent);
    internal void TriggerBatteryChargeThresholdForTest(int percent) => OnBatteryChargeThreshold(percent);
    internal void TriggerAgyMilestoneForTest(AgyMilestoneEvent ev) => OnAgyMilestoneTriggered(ev);
    internal void TriggerCapsLockForTest(bool isOn) => OnCapsLockChanged(isOn);
    internal void TriggerMicMuteForTest(bool isMuted) => OnMicMuteChanged(isMuted);
    internal void TriggerBrightnessForTest(int percent) => OnBrightnessChanged(percent);
    internal void TriggerDownloadCompletedForTest(string fullPath, string fileName, Action? onClickOverride = null)
        => OnDownloadCompleted(new Providers.DownloadCompletedEvent(fullPath, fileName), onClickOverride);
    internal void TriggerPowerSaverToggledForTest(bool isOn) => OnPowerSaverToggled(isOn);
    internal bool ClickMilestoneBannerForTest() => InvokeActiveMilestoneBannerClick();
    internal void ExpireMilestoneBannerForTest() => OnMilestoneBannerTimeout(null, EventArgs.Empty);

#if DEBUG
    /// <summary>
    /// 调试通道：把状态、实时尺寸与进度挂到窗口标题上。
    /// 窗口无边框，标题不可见，但外部脚本可据此断言形变与数据链路确实在工作。
    /// </summary>
    private void UpdateDebugProbe(double w, double h, double r, bool force = false)
    {
        // 探针自己不能成为瓶颈。拼一条 300 字符的标题再 SetWindowText（同步窗口消息）
        // 每帧跑一次，足以把形变帧率压下去 —— 那样测出来的"帧率低"是探针造成的，
        // 跟产品代码无关。20fps 对外部轮询脚本绰绰有余。
        // 命中测试那条路径要的是即时值，用 force 绕过限流。
        var now = Environment.TickCount64;
        if (!force && now - _probeTicks < 50) return;
        _probeTicks = now;

        var prog = _scheduler?.Peek()?.Progress is { } pv ? pv.ToString("F3") : "null";
        var acc = _activity?.AccentColor is { } ac ? $"{ac.R:X2}{ac.G:X2}{ac.B:X2}" : "null";

        // 标题与封面各自的短指纹：用于判断两者是否同一时刻更新
        var titleTag = (_activity?.Title ?? "-").GetHashCode() & 0xFFFF;
        var artTag = _activity?.Artwork is null ? 0 : _activity.Artwork.GetHashCode() & 0xFFFF;

        // 岛体轮廓与感应区的矩形，坐标系是**窗口客户区 DIP** —— 也就是 WM_NCHITTEST
        // 处理里 InputHitTest 用的那个空间。测试脚本必须用它来构造测试点。
        //
        // 这里原先报的是 PointToScreen 得到的屏幕坐标，结果它与 WM_NCHITTEST 收到的
        // 坐标不在同一空间（本机 125% 缩放下相差一个 DPI 因子）。据此构造测试点，
        // 采样点整体偏移，测出来"轮廓内不响应、轮廓外反而响应"，
        // 于是去改根本没错的命中代码 —— 白查一轮。探针自己错了最难发现，
        // 所以这两个字段只报命中测试自己的坐标系。
        var box = RectIn(BodyShape, (BodyCanvasWidth - w) / 2, (_canvasHeight - h) / 2, w, h);
        var hz = RectIn(HoverZone, 0, 0, HoverZone.ActualWidth, HoverZone.ActualHeight);

        var probe = $"Shima|{ComputeState()}|{(int)Math.Round(w)}x{(int)Math.Round(h)}|r{(int)Math.Round(r)}|p{prog}|hk{_hotkeyStatus}/{_hotkeyHits}|a{acc}"
            + $"|tier{RenderCapability.Tier >> 16}|hov{(_hovering ? 1 : 0)}"
            + $"|T{titleTag:X4}|A{artTag:X4}|n{_swapCount}"
            + $"|ev{Providers.MediaSessionProvider.DebugEventCount}"
            + $"/dr{Providers.MediaSessionProvider.DebugDroppedCount}"
            + $"/ld{Providers.MediaSessionProvider.DebugArtLoadCount}"
            + $"/ch{Providers.MediaSessionProvider.DebugChaseHitCount}"
            + $"|sha{Providers.MediaSessionProvider.DebugThumbHash}"
            + $"|hit{_lastHit}"
            + $"|tb{(_toolbarOpen ? "open" : "shut")}/{_toolbarButtons.Count}btn/rc{_rightClicks}/{ToolbarStateProbe()}"
            + $"|why{Providers.ArtworkColor.DebugLastReason}"
            + $"|lyr{Providers.MediaSessionProvider.DebugLyricState}"
            // 会话选取。"进度条/歌词忽有忽无"最可能的原因就是挑错了会话，
            // 而那在界面上完全看不出是选取问题
            + $"|sess{Providers.MediaSessionProvider.DebugSessionPick}"
            // 天气链路。同样不加 #if DEBUG —— "没提醒我下雨"有六种原因
            // （没开、没定到位、请求失败、判据没触发、去重吃掉了、真的不下雨），
            // 在界面上全都表现为什么都没发生，肉眼零区分度
            + $"|wx{Providers.WeatherProvider.DebugState}"
            + $"|al{Providers.WeatherProvider.DebugAlertState}"
            + $"|clip{Providers.ClipboardProvider.DebugMessageCount}"
            + $"/f{Providers.ClipboardProvider.DebugReadFailCount}"
            + $"/p{Providers.ClipboardProvider.DebugPublishCount}"
            + $"/{Providers.ClipboardProvider.DebugLastError}"
            + $"|aud{(_audio is null ? "off" : _audio.IsAvailable ? "on" : "fail")}"
            + $"/l{_audio?.Level ?? 0:F2}/act{(_audio?.IsActive == true ? 1 : 0)}"
            + $"|err{(string.IsNullOrEmpty(_audio?.LastError) ? "-" : _audio.LastError)}"
            + $"|swap{(_snapshotActive ? _contentSwap.Current.ToString("F2") : "-")}@{_swapStart}"
            + $"|os{_width.PeakOvershoot:F3}/{_height.PeakOvershoot:F3}/{_radius.PeakOvershoot:F3}"
            + $"|ms{_width.SettleMs:F0}/{_height.SettleMs:F0}/{_radius.SettleMs:F0}"
            + $"|bt{_width.PeakBacktrack:F3}@{_width.BacktrackMs:F0}/{_height.PeakBacktrack:F3}@{_height.BacktrackMs:F0}"
            + $"|split{_split.Current:F2}/{(_transient is null ? "-" : _transient.Id)}"
            + $"|priv{(EffectivePrivacyStatus.CameraActive ? "C" : "")}{(EffectivePrivacyStatus.MicrophoneActive ? "M" : "")}{(EffectivePrivacyStatus.LocationActive ? "L" : "")}{(EffectivePrivacyStatus.AnyActive ? "" : "-")}/{_splitWidth.Current:F0}"
            + $"|lsw{_lyricSwap.Current:F2}/{_titleHold.Current:F2}"
            // 模糊同时给瞬时值与本句峰值（pk）。瞬时值受探针 20fps 限流，
            // 采不到那 100ms 的峰 —— 读到 0.0 分不清"走完了"还是"压根没模糊过"
            + $"/i{LyricIn.Opacity:F2}@{LyricIn.BlurSigma:F1}pk{LyricIn.PeakBlur:F1}"
            + $"/o{LyricOut.Opacity:F2}@{LyricOut.BlurSigma:F1}pk{LyricOut.PeakBlur:F1}"
            // 岛体目标宽度，以及封面/频谱相对岛体中心的偏移。
            // 后两个用来断言它们真的钉在两端：art 应恒等于 −w/2+20、spec 恒等于 +w/2−14−频谱半宽，
            // 而且必须跟着**弹簧当前宽度**变，不是跟着目标宽度瞬间跳
            + $"/w{_pillWidth:F0}@{CompactArtShift.X:F0},{SpectrumShift.X:F0}"
            // 文本槽的偏移。它和上面两个必须与 CompactSides 同源 ——
            // 一旦各算各的，文字就会压到图标上（本项目栽过一次）。
            // 断言：txt 应恒等于 (左侧占用 − 右侧占用)/2，即无频谱 +15、有频谱 −5
            + $"txt{CompactTextShift.X:F0}"
            + $"/sub{(LyricIn.HasSub ? 1 : 0)}"
            // 换句次数、起步瞬间两层透明度、本次换句的实测过冲。
            // 过冲由弹簧在子步级别自记，是**累积峰值** —— 200ms 的动画靠外部轮询
            // 采不到那一瞬，而这个量一直保持到下次换句，任何采样频率都读得到。
            + $"|lsn{_lyricSwitches}@{_lyricStart}/os{_lyricSwap.PeakOvershoot:F3}"
            + $"|box{box}|hz{hz}/{(HoverZone.IsHitTestVisible ? 1 : 0)}"
            + $"|mf{_morphFrames}/{_morphMs:F0}+{_tailFrames}/{_tailMs:F0}/max{_morphMaxDt:F1}/gc{GC.CollectionCount(0) - _morphGen0}/dv{_lastDivisor}"
            + $"|rf{_renderFrames}|geo{_geoAvgMs:F3}ms/{_geoFrames}";
        if (!string.Equals(Title, probe, StringComparison.Ordinal)) Title = probe;
    }

#if DEBUG
    /// <summary>
    /// 换句压测节拍器：<c>SHIMA_LYRICBEAT=&lt;毫秒&gt;</c> 时按固定间隔强制换句。
    ///
    /// 存在的理由是**真实歌词的换句次数不受控**：同一首歌不同段落的歌词密度差得多，
    /// 而每轮测量重启岛体、播放器却一直在走，各轮采到的根本是歌曲的不同段落。
    /// 实测 A/B/A 三轮分别换了 13 / 6 / 8 句 —— 换句次数直接决定动画占了多少时间，
    /// 它在 CPU 对比里的权重远超被测的模糊开销本身，那组数据得不出任何结论。
    ///
    /// 节拍器走的是完整的 <see cref="SetActivity"/> 路径，只是歌词由它给：
    /// 双层轮换、宽度重算、四个弹簧、模糊挂摘全都真实发生，不是合成负载。
    /// </summary>
    private static readonly int LyricBeatMs =
        int.TryParse(Environment.GetEnvironmentVariable("SHIMA_LYRICBEAT"), out var lb) && lb > 0 ? lb : 0;

    private DispatcherTimer? _lyricBeat;
    private int _beatIndex;

    /// <summary>长短轮换的假歌词，顺带把宽度自适应那条路径也压上。</summary>
    private static readonly string[] BeatSamples =
    [
        "Hey there Delilah",
        "We are standing at the edge of time",
        "Rain",
        "And I will keep every word you never said to me",
    ];

    /// <summary>
    /// 压测用的译文，与 <see cref="BeatSamples"/> 一一对应。
    ///
    /// 第三条**故意为 null**：外语歌里纯感叹句（"Oh oh oh"）常常没有译文
    /// （实测《Spring Day》80 行里有 3 行如此）。有了它，节拍器每轮都会走一遍
    /// 双行 ↔ 单行的高度切换（54 ↔ 40），而那正是最容易抖的一段。
    /// 全给译文的话这条路径压根测不到。
    /// </summary>
    private static readonly string?[] BeatSubs =
    [
        "嘿 迪丽拉",
        "我们站在时间的边缘",
        null,
        "我会记住每一句你从未说出口的话",
    ];

    private void StartLyricBeat()
    {
        if (LyricBeatMs <= 0) return;

        _lyricBeat = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LyricBeatMs) };
        _lyricBeat.Tick += (_, _) =>
        {
            if (_activity is null) return;

            // 只推进索引，歌词本身在 SetActivity 里被替换 ——
            // Provider 每 110ms 也在推活动，若这里直接塞 Lyric，两边就会互相打断，
            // 换句次数重新变得不可控，正是这个节拍器要消除的东西。
            _beatIndex++;
            SetActivity(_activity);
        };

        _lyricBeat.Start();
    }
#endif

    /// <summary>
    /// 把元素内的一块矩形换算到窗口客户区 DIP，形如 "x,y,wxh"。
    /// 用 TransformBounds 而不是变换左上角一个点：感应区靠 ScaleTransform 撑开，
    /// 只换算原点会报出未缩放的 100×100，探针自己先骗了自己。
    /// </summary>
    private string RectIn(UIElement element, double x, double y, double w, double h)
    {
        try
        {
            var r = element.TransformToAncestor(this).TransformBounds(new Rect(x, y, w, h));
            return $"{(int)Math.Round(r.X)},{(int)Math.Round(r.Y)},{(int)Math.Round(r.Width)}x{(int)Math.Round(r.Height)}";
        }
        catch { return "?"; }
    }
#endif
}

/// <summary>
/// 灵动点模式（Dot mode）悬停磁吸热区、离场滞后迟滞与收缩防重触策略。
/// 纯几何与时间函数无 UI 依赖，供 <see cref="IslandWindow"/> 运行时与单元测试共用同一套契约。
/// </summary>
internal static partial class DotHoverPolicy
{
    /// <summary>灵动点待机时的最小磁吸命中宽（DIP，水平居中覆盖 68px 细条及两侧宽裕热区）。</summary>
    internal const double CoreHitWidth = 188.0;

    /// <summary>灵动点待机时的最小磁吸命中高（DIP，从屏幕顶缘 y=0 向下覆盖至 y=36）。</summary>
    internal const double CoreHitHeight = 36.0;

    /// <summary>胶囊悬停期左右外扩迟滞缓冲（DIP），吸收边缘微抖与弹簧微幅收敛。</summary>
    internal const double LeavePadX = 16.0;

    /// <summary>胶囊悬停期底边外扩迟滞缓冲（DIP）。</summary>
    internal const double LeavePadBottom = 14.0;

    /// <summary>指针离开后延迟收回的宽限期（毫秒），消除跨 HoverZone/IslandBody 瞬间或边缘微颤振荡。</summary>
    internal const int LeaveGraceMs = 280;

    /// <summary>主动开始从胶囊收回至灵动点后的防重触冷却期（毫秒）。</summary>
    internal const int CollapseRetriggerCooldownMs = 180;

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetCursorPos(out NativeMethods.POINT lpPoint);

    /// <summary>返回顶缘锚定（y=0）的核心灵动点磁吸矩形（窗口客户区 DIP）。</summary>
    internal static Rect ComputeCoreDotHitRect(double windowWidth)
    {
        var w = Math.Max(1.0, windowWidth);
        var hitW = Math.Min(w, CoreHitWidth);
        return new Rect((w - hitW) / 2.0, 0.0, hitW, CoreHitHeight);
    }

    /// <summary>
    /// 计算当前 HoverZone 的目标宽高（窗口客户区 DIP，顶边恒锚定于 y=0）。
    /// 灵动点待机/收回期维持核心磁吸区；悬停展开或离场宽限期内随岛体平滑外扩，消除与岛体间的命中死区。
    /// </summary>
    internal static Size ComputeHoverZoneSize(
        double bodyWidth,
        double bodyHeight,
        double topMargin,
        bool dotHoverEngaged,
        double maxWidth = 880.0)
    {
        var capW = maxWidth > 0 ? maxWidth : 880.0;
        var baseW = Math.Min(capW, CoreHitWidth);
        if (!dotHoverEngaged)
            return new Size(baseW, CoreHitHeight);

        var w = Math.Clamp(Math.Max(baseW, Math.Max(0.0, bodyWidth) + (LeavePadX * 2.0)), baseW, capW);
        var h = Math.Max(CoreHitHeight, Math.Max(0.0, topMargin) + Math.Max(0.0, bodyHeight) + LeavePadBottom);
        return new Size(w, h);
    }

    /// <summary>
    /// 计算灵动点悬停展开胶囊期间的"保留不收回"膨胀边界（窗口客户区 DIP）：
    /// 顶边贴满屏幕 y=0，左右各外扩 <see cref="LeavePadX"/>，底边外扩 <see cref="LeavePadBottom"/>，
    /// 并始终包含核心磁吸区（保证展开中途也不会收缩小于待机热区）。
    /// </summary>
    internal static Rect ComputePaddedHoverBounds(
        double windowWidth,
        double topMargin,
        double bodyWidth,
        double bodyHeight,
        double rightExtra = 0.0)
    {
        var core = ComputeCoreDotHitRect(windowWidth);
        var centerX = windowWidth / 2.0;
        var halfBody = Math.Max(0.0, bodyWidth) / 2.0;

        var left = Math.Min(core.Left, centerX - halfBody - LeavePadX);
        var right = Math.Max(core.Right, centerX + halfBody + LeavePadX + Math.Max(0.0, rightExtra));
        var bottom = Math.Max(core.Bottom, Math.Max(0.0, topMargin) + Math.Max(0.0, bodyHeight) + LeavePadBottom);

        return new Rect(left, 0.0, Math.Max(0.0, right - left), bottom);
    }

    /// <summary>闭区间包含判定（顶边 y=0 与四条边界均视为命中）。</summary>
    internal static bool ContainsInclusive(Rect rect, Point point) =>
        point.X >= rect.Left
        && point.X <= rect.Right
        && point.Y >= rect.Top
        && point.Y <= rect.Bottom;

    /// <summary>判断给定窗口 DIP 坐标是否位于核心磁吸灵动点区（含屏幕顶缘 y=0）。</summary>
    internal static bool IsInsideCoreDotZone(Point point, double windowWidth) =>
        ContainsInclusive(ComputeCoreDotHitRect(windowWidth), point);

    /// <summary>判断给定窗口 DIP 坐标是否位于当前胶囊的膨胀迟滞边界内（含屏幕顶缘 y=0）。</summary>
    internal static bool IsInsidePaddedHoverBounds(
        Point point,
        double windowWidth,
        double topMargin,
        double bodyWidth,
        double bodyHeight,
        double rightExtra = 0.0) =>
        ContainsInclusive(ComputePaddedHoverBounds(windowWidth, topMargin, bodyWidth, bodyHeight, rightExtra), point);

    /// <summary>
    /// 灵动点收缩期防重触判据：
    /// 主动开始 Pill → Dot 收回后的 <see cref="CollapseRetriggerCooldownMs"/> 内，
    /// 正在缩小的胶囊边缘扫过附近光标绝不应再次拉回展开；仅当光标明确进入核心磁吸灵动点区，
    /// 或冷却期结束后，才允许重新触发灵动点悬停展开。
    /// </summary>
    internal static bool ShouldAllowDotEnter(
        Point? cursorWindowDip,
        double windowWidth,
        long nowMs,
        long? collapseStartedMs)
    {
        if (collapseStartedMs is not { } started) return true;

        var elapsed = nowMs - started;
        if (elapsed < 0 || elapsed >= CollapseRetriggerCooldownMs) return true;

        return cursorWindowDip is { } pt && IsInsideCoreDotZone(pt, windowWidth);
    }
}
