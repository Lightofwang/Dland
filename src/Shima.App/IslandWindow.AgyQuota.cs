using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Shima.Core;
using Shima.Providers;
using Shima.Rendering;

namespace Shima;

/// <summary>
/// AGY 额度灵动岛原生展开卡片 —— 展示实时运行模型胶囊、多账号本地视图切换（方案 2A）、
/// Gemini / Claude / Argon 配额池 5h 与周窗口余量与倒计时，以及主号近 7 天模型消耗。
///
/// 几何与生命周期约定与 ShelfContent 一致：
/// - 卡片宽 440（内容宽 400，左右各 20 内边距），高度按实测内容动态计算并钳位在 176..420，
///   确保多行胶囊与底部账号切换栏永不底边裁切；
/// - 打开或高度增长前先通过 SetCanvasHeight 撑高画布并立即 ApplyVisuals，杜绝底边裁切或透明缺口；
/// - 关闭后等 _agyQuotaOpacity 淡出完毕且 _height 缩回 BodyCanvasHeight 以内，由主渲染循环统一回收画布。
/// </summary>
public partial class IslandWindow
{
    private const double AgyQuotaCardWidth = 440;
    private const double AgyQuotaContentWidth = 400;
    private const double AgyQuotaPadV = 20;
    private const double AgyQuotaMinHeight = 176;
    private const double AgyQuotaMaxHeight = 420;
    private const int AgyQuotaMaxModelRows = 4;

    // 右侧 Split 模型名胶囊横幅常量（启动或新模型加入时弹出 2.2s，随后丝滑收拢为 32×32 旋转小球）
    private const int AgyBannerDurationMs = 2200;
    private const double AgyBannerFontSize = 11.5;
    private const double AgyBannerMaxTextWidth = 216;
    private const double AgyBannerMinWidth = 64;
    private const double AgyBannerMaxWidth = 250;
    private const double AgyBannerSwapShiftPx = 3.5;

    /// <summary>右侧 AGY 模型名横幅连续替换时的交叉淡化弹簧（~150ms 临界阻尼，注册至 _allSprings）。</summary>
    private readonly SpringValue _agyBannerSwap = new(1, 680, 52.2);

    /// <summary>
    /// AGY 额度卡片专属透明度弹簧（ζ≈1.0，无过冲闪烁）。
    /// 在 IslandWindow 构造函数中注册至 _allSprings。
    /// </summary>
    private readonly SpringValue _agyQuotaOpacity = new(0, 180, 26.8);

    /// <summary>
    /// 卡片内双号视图切换与数据刷新时的交叉淡化弹簧（ζ≈0.99~1.0，丝滑无闪烁）。
    /// 与 IslandWindow 原版 _contentSwap 保持一致的流体观感，在构造函数中注册至 _allSprings。
    /// </summary>
    private readonly SpringValue _agySwitchSwap = new(1, 260, 32);
    private bool _agySwitchActive;
    private const double AgySwitchOutShift = 4.0;
    private const double AgySwitchInShift = 5.0;
    private const double AgyRefreshOutShift = 2.0;
    private const double AgyRefreshInShift = 2.5;
    private double _agySwapOutShiftPx = AgySwitchOutShift;
    private double _agySwapInShiftPx = AgySwitchInShift;
    private string? _lastAgyBodyFingerprint;
    private string? _lastAgySyncText;

    // 语义色（与 AirPodsContent 同色系）
    private static readonly Brush AgyToneOkBrush = CreateFrozenBrush(0xFF, 0x34, 0xC7, 0x59);
    private static readonly Brush AgyToneWarningBrush = CreateFrozenBrush(0xFF, 0xFF, 0xD6, 0x0A);
    private static readonly Brush AgyToneCriticalBrush = CreateFrozenBrush(0xFF, 0xFF, 0x45, 0x3A);
    private static readonly Brush AgyToneUnknownBrush = CreateFrozenBrush(0x66, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyReadyBrush = CreateFrozenBrush(0xCC, 0x34, 0xC7, 0x59);

    // 配额池指示圆点色
    private static readonly Brush AgyPoolGeminiBrush = CreateFrozenBrush(0xFF, 0x60, 0xA5, 0xFA);
    private static readonly Brush AgyPool3pBrush = CreateFrozenBrush(0xFF, 0xC0, 0x84, 0xFC);
    private static readonly Brush AgyPoolArgonBrush = CreateFrozenBrush(0xFF, 0x34, 0xD3, 0x99);
    private static readonly Brush AgyPoolFallbackBrush = CreateFrozenBrush(0x99, 0xFF, 0xFF, 0xFF);

    // 卡片与文本层次色
    private static readonly Brush AgyCardSurfaceBrush = CreateFrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyTrackBrush = CreateFrozenBrush(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyPoolTitleBrush = CreateFrozenBrush(0xF2, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyWindowLabelBrush = CreateFrozenBrush(0x8F, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyMutedBrush = CreateFrozenBrush(0x80, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyResetLabelBrush = CreateFrozenBrush(0x66, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyResetTimeBrush = CreateFrozenBrush(0xA6, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyModelNameBrush = CreateFrozenBrush(0xE6, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyActiveTagBgBrush = CreateFrozenBrush(0x1F, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyActiveTagFgBrush = CreateFrozenBrush(0xD9, 0xFF, 0xFF, 0xFF);

    // 顶部多模型运行胶囊与空闲胶囊色
    private static readonly Brush AgyRunningCapsuleBgBrush = CreateFrozenBrush(0x1C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyRunningCapsuleBorderBrush = CreateFrozenBrush(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyRunningCapsuleFgBrush = CreateFrozenBrush(0xED, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyIdleCapsuleBgBrush = CreateFrozenBrush(0x12, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyIdleCapsuleBorderBrush = CreateFrozenBrush(0x1A, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyIdleCapsuleFgBrush = CreateFrozenBrush(0x9E, 0xFF, 0xFF, 0xFF);

    // 底部 Apple 风格分段切换器色
    private static readonly Brush AgySegmentSelectedBgBrush = CreateFrozenBrush(0x2B, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgySegmentSelectedBorderBrush = CreateFrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgySegmentSelectedFgBrush = CreateFrozenBrush(0xFA, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgySegmentUnselectedFgBrush = CreateFrozenBrush(0x8C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgySegmentHoverBgBrush = CreateFrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyAccountLiveDotBrush = CreateFrozenBrush(0xCC, 0x34, 0xC7, 0x59);
    private static readonly Brush AgyDrainEtaBrush = CreateFrozenBrush(0xC8, 0xFF, 0xD6, 0x0A);

    // 亮面（Adaptive White Island）AGY 配色
    private static readonly Brush LightAgyToneOkBrush = CreateFrozenBrush(0xFF, 0x24, 0x8A, 0x3D);
    private static readonly Brush LightAgyToneWarningBrush = CreateFrozenBrush(0xFF, 0xB2, 0x50, 0x00);
    private static readonly Brush LightAgyToneCriticalBrush = CreateFrozenBrush(0xFF, 0xD7, 0x00, 0x15);
    private static readonly Brush LightAgyToneUnknownBrush = CreateFrozenBrush(0x78, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyReadyBrush = CreateFrozenBrush(0xE0, 0x24, 0x8A, 0x3D);
    private static readonly Brush LightAgyPoolGeminiBrush = CreateFrozenBrush(0xFF, 0x00, 0x66, 0xCC);
    private static readonly Brush LightAgyPool3pBrush = CreateFrozenBrush(0xFF, 0x7C, 0x3A, 0xED);
    private static readonly Brush LightAgyPoolArgonBrush = CreateFrozenBrush(0xFF, 0x0D, 0x94, 0x88);
    private static readonly Brush LightAgyPoolFallbackBrush = CreateFrozenBrush(0x99, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyCardSurfaceBrush = CreateFrozenBrush(0x0B, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgyTrackBrush = CreateFrozenBrush(0x1C, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgyPoolTitleBrush = CreateFrozenBrush(0xF2, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyWindowLabelBrush = CreateFrozenBrush(0x99, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyMutedBrush = CreateFrozenBrush(0x8A, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyResetLabelBrush = CreateFrozenBrush(0x75, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyResetTimeBrush = CreateFrozenBrush(0xB3, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyModelNameBrush = CreateFrozenBrush(0xEB, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyActiveTagBgBrush = CreateFrozenBrush(0x14, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgyActiveTagFgBrush = CreateFrozenBrush(0xD9, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyRunningCapsuleBgBrush = CreateFrozenBrush(0x12, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgyRunningCapsuleBorderBrush = CreateFrozenBrush(0x20, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgyRunningCapsuleFgBrush = CreateFrozenBrush(0xF2, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgyIdleCapsuleBgBrush = CreateFrozenBrush(0x0B, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgyIdleCapsuleBorderBrush = CreateFrozenBrush(0x16, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgyIdleCapsuleFgBrush = CreateFrozenBrush(0xA6, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgySegmentSelectedBgBrush = CreateFrozenBrush(0x1E, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgySegmentSelectedBorderBrush = CreateFrozenBrush(0x24, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgySegmentSelectedFgBrush = CreateFrozenBrush(0xF5, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgySegmentUnselectedFgBrush = CreateFrozenBrush(0x94, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightAgySegmentHoverBgBrush = CreateFrozenBrush(0x0E, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgyDrainEtaBrush = CreateFrozenBrush(0xE6, 0xB2, 0x50, 0x00);
    private static readonly Brush DarkAgyFooterBorderBrush = CreateFrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightAgyFooterBorderBrush = CreateFrozenBrush(0x18, 0x00, 0x00, 0x00);
    private static readonly Brush DarkAgyTrackOuterBgBrush = CreateFrozenBrush(0x12, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DarkAgyTrackOuterBorderBrush = CreateFrozenBrush(0x1C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightAgyTrackOuterBgBrush = CreateFrozenBrush(0x0B, 0x00, 0x00, 0x00);
    private static readonly Brush LightAgyTrackOuterBorderBrush = CreateFrozenBrush(0x18, 0x00, 0x00, 0x00);

    private AgyQuotaProvider? _agyQuota;
    private Action<AgyQuotaSnapshot?>? _agyQuotaSnapshotHandler;
    private Action<AgyMilestoneEvent>? _agyMilestoneHandler;
    private DispatcherTimer? _agyQuotaTickTimer;
    private DispatcherTimer? _agyBannerTimer;

    // 右侧 AGY 旋转小球运行中任务浮层与悬停上下文预览卡状态
    private sealed class AgyTaskRowVisual
    {
        public required string TaskKey { get; init; }
        public required int RowIndex { get; init; }
        public required string PoolKey { get; init; }
        public required Grid Root { get; init; }
        public required Border ProgressHost { get; init; }
        public required Border ProgressFill { get; init; }
        public required TranslateTransform SheenShift { get; init; }
        public required TextBlock ModelText { get; init; }
        public required TextBlock PhaseText { get; init; }
        public required Border ContextHitBox { get; init; }
        public required Border TubeFill { get; init; }
        public required TextBlock ContextPctText { get; init; }
        public required TextBlock ElapsedText { get; init; }
        public double ProgressFraction { get; set; }
        public double TargetProgressFraction { get; set; }
        public bool HasProgress { get; set; }
        public required AgyRunningTaskInfo CurrentTask { get; set; }
    }

    private const double AgyTaskTubeHeight = 14.0;
    private const double AgyTaskFillFeatherPx = 7.0;
    private const double AgyTaskSheenPeriodSec = 2.8;
    private const double AgyTaskSheenStaggerSec = 0.5;
    private const int AgyContextPreviewHideDelayMs = 150;
    private const double AgyTasksPopoverStartScale = 0.86;
    private const double AgyTasksPopoverDropOffsetPx = 8.0;
    private const double AgyContextAlertFontSize = 11.0;
    private const double AgyContextAlertGapPx = 3.0;
    private const double AgyContextAlertRightPadPx = 10.0;
    private const double AgyContextAlertMinWidth = 60.0;
    private const double AgyContextAlertMaxWidth = 86.0;

    private static readonly Brush AgyTransparentHitBrush = CreateFrozenBrush(0x01, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyContextNormalTubeDarkBrush = CreateFrozenBrush(0x8C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyContextNormalTubeLightBrush = CreateFrozenBrush(0x99, 0x1D, 0x1D, 0x1F);
    private static readonly Brush AgyContextHoverDarkBrush = CreateFrozenBrush(0x1C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush AgyContextHoverLightBrush = CreateFrozenBrush(0x12, 0x00, 0x00, 0x00);

    private static readonly Brush DarkProgressBevelBrush = CreateFrozenVerticalBevelBrush(
        Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF),
        Color.FromArgb(0x29, 0x00, 0x00, 0x00));
    private static readonly Brush LightProgressBevelBrush = CreateFrozenVerticalBevelBrush(
        Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF),
        Color.FromArgb(0x0A, 0x00, 0x00, 0x00));

    /// <summary>AGY 任务浮层开合进度弹簧（0 = 收起，1 = 展开；弹出微过冲，透明度严格钳制无闪烁，注册至 _allSprings）。</summary>
    private readonly SpringValue _agyTasksPopoverProgress = new(0, 320, 24.5) { RestScale = 0.01 };
    private double _agyTasksPopoverTargetX;
    private double _agyTasksPopoverTargetY;
    private double _agyTasksPopoverAnchorX = 124.0;

    private bool _agyContextAlertActive;
    private AgyContextTone _agyContextAlertTone = AgyContextTone.Unknown;
    private string _agyContextAlertText = string.Empty;
    private double _agyContextAlertBubbleWidth = SplitDotSize;
    private string? _agyContextAlertTaskKey;

    private bool _agyTasksPopoverWired;
    private bool _agyTasksPopoverOpen;
    private bool _agyTasksPopoverPinnedByClick;
    private DispatcherTimer? _agyTasksPopoverCloseTimer;
    private DispatcherTimer? _agyTasksPopoverRefreshTimer;
    private static readonly TimeSpan DefaultAgyContextPreviewIdleDisposeDelay = TimeSpan.FromMinutes(5);
    private DispatcherTimer? _agyContextPreviewHideTimer;
    private DispatcherTimer? _agyContextPreviewIdleDisposeTimer;
    private int _agyContextPreviewGeneration;
    private int _agyContextPreviewIdleDisposeScheduledGen;
    private IReadOnlyList<AgyRunningTaskInfo>? _agyRunningTasksOverrideForTest;
    private Point _lastAgySpinnerBubbleCenter;
    private readonly List<AgyTaskRowVisual> _agyTaskRows = [];
    private bool _agyTaskRowsBuiltLight;
    private bool _agyTaskRowsBuiltZh;
    private bool _agyHasTaskProgressFill;
    private double _agySheenClockSec;
    private AgyContextPreviewWindow? _agyContextPreviewWindow;
    private AgyContextPreviewCard? _agyContextPreviewCardForTest;
    private string? _agyContextPreviewTaskKey;

    internal bool IsAgyTaskSheenAnimating =>
        _agyTasksPopoverOpen
        && _agyHasTaskProgressFill
        && !MotionPreferences.IsReducedMotion;

    internal bool IsAgyContextPreviewOpen => _agyContextPreviewTaskKey is not null;

    internal bool IsAgyContextPreviewWindowVisible => _agyContextPreviewWindow is { IsVisible: true };

    internal bool HasAgyContextPreviewWindow => _agyContextPreviewWindow is not null;

    internal TimeSpan AgyContextPreviewIdleDisposeDelayForTest { get; set; } = DefaultAgyContextPreviewIdleDisposeDelay;

    internal int AgyContextPreviewGenerationForTest => _agyContextPreviewGeneration;

    internal bool IsAgyContextPreviewIdleDisposeArmedForTest => _agyContextPreviewIdleDisposeTimer?.IsEnabled == true;

    internal void TriggerAgyContextPreviewIdleDisposeForTest(int expectedGeneration)
        => TryExecuteAgyContextPreviewIdleDispose(expectedGeneration);

    internal double CurrentAgyTasksPopoverProgress => _agyTasksPopoverProgress.Current;

    internal double CurrentAgyTasksPopoverScale => AgyTasksPopoverScale.ScaleX;

    internal double CurrentAgyTasksPopoverOpacityForTest => AgyTasksPopover.Opacity;

    internal bool IsAgyTasksPopoverHitTestVisibleForTest => AgyTasksPopover.IsHitTestVisible;

    internal bool IsAgyTasksPopoverAnimating => !_agyTasksPopoverProgress.IsAtRest;

    internal bool IsAgyTasksPopoverClosing => !_agyTasksPopoverOpen && AgyTasksPopover.Visibility == Visibility.Visible;

    internal bool IsAgyContextSplitAlertActive => _agyContextAlertActive;

    internal AgyContextTone AgyContextSplitAlertTone => _agyContextAlertTone;

    internal string AgyContextSplitAlertText => _agyContextAlertText;

    internal double AgyContextSplitAlertBubbleWidth => _agyContextAlertBubbleWidth;

    internal double CurrentAgySplitContextPctOpacityForTest => AgySplitContextPctText.Opacity;

    internal Brush CurrentAgySplitContextPctBrushForTest => AgySplitContextPctText.Foreground;

    internal double CurrentAgySplitHitTargetWidthForTest => AgySplitSpinnerHitTarget.Width;

    internal int AgyTaskRowRebuildCount { get; private set; }

    private readonly HashSet<string> _knownRunningModels = new(StringComparer.OrdinalIgnoreCase);
    private bool _wasAgyRunningForBanner;
    private bool _agyBannerActive;
    private bool _agyBannerDisplayed;
    private bool _agyBannerSwapActive;
    private double _agyBannerSwapHostWidth;
    private string _agyBannerLastText = string.Empty;
    private string _agyBannerLastPoolKey = string.Empty;
    private double _agyBannerBubbleWidth = SplitDotSize;
    private RectangleGeometry? _agyBannerClip;
    private double _lastBannerClipW = -1;
    private double _lastBannerClipHostW = -1;

    private double _agyQuotaHeight = 216;
    private bool _agyQuotaCardShown;
    private bool _agyQuotaDemoActive;
    private bool _agyQuotaDemoUseLive;
    private AgyQuotaSnapshot? _agyQuotaDemoSnapshot;
    private long? _agyQuotaDemoNowMs;

    // 方案 2A 本地卡片视图状态：null 表示跟随当前主号，非 null 表示正在查看指定 1-based 账号视图
    private int? _selectedAgyAccountIndex;
    private int _lastViewedAgyAccountIndex;
    private bool _agyQuotaFooterWired;

    private bool IsAgyQuotaActivity =>
        _agyQuotaDemoActive
        || string.Equals(_activity?.ProviderId, AgyQuotaProvider.ProviderKey, StringComparison.Ordinal);

    internal bool IsAgyQuotaCardVisible =>
        ComputeState() == IslandVisualState.Expanded
        && _shelfMode is null
        && !_airpodsActive
        && !_recentMediaActive
        && IsAgyQuotaActivity;

    /// <summary>当前展开卡片渲染的 1-based 账号索引（无多账号数据时为 0）。</summary>
    internal int SelectedAgyQuotaAccountIndex => _lastViewedAgyAccountIndex;

    /// <summary>展开卡片计算出的目标高度（DIP，含上下留白），供 STA 布局无裁切测试断言。</summary>
    internal double AgyQuotaTargetHeight => _agyQuotaHeight;

    /// <summary>展开卡片上下单边留白（DIP）。</summary>
    internal double AgyQuotaVerticalPadding => AgyQuotaPadV;

    /// <summary>右侧 Split 模型名胶囊横幅逻辑上是否处于 2.2s 激活期。</summary>
    internal bool IsAgyBannerActive => _agyBannerActive;

    /// <summary>右侧 Split 模型名胶囊横幅图层当前是否保留显示（含淡出尾段）。</summary>
    internal bool IsAgyBannerDisplayed => _agyBannerDisplayed;

    /// <summary>右侧 Split 模型名横幅连续替换交叉淡化是否正在运行。</summary>
    internal bool IsAgyBannerSwapActive => _agyBannerSwapActive;

    /// <summary>右侧 Split 模型名胶囊横幅当前显示的模型文本。</summary>
    internal string AgyBannerText => AgySplitBannerText.Text;

    /// <summary>STA 测试入口：直接以指定文本与配额池色触发右侧模型名横幅（便于验证同值静默与连续替换平滑过渡）。</summary>
    internal void TriggerAgyBannerForTest(string text, string poolKey) => TriggerAgyBanner(text, poolKey);

    /// <summary>右侧 Split 模型名胶囊横幅按文本实测出的目标气泡宽度（DIP）。</summary>
    internal double AgyBannerBubbleWidth => _agyBannerBubbleWidth;

    /// <summary>STA 测试入口：以确定性快照与运行态驱动右侧模型名横幅触发状态机。</summary>
    internal void ApplyAgySnapshotForBannerTest(AgyQuotaSnapshot? snapshot, bool isRunning)
    {
        if (_isClosed) return;

        _agyRunningOverride = isRunning;
        _agyRunningCountOverride = isRunning ? (snapshot?.Running.Count ?? 0) : 0;
        var stateApplied = UpdateAgyBannerState(snapshot, isRunning);
        if (!stateApplied)
        {
            SyncAgySplitSpinnerState();
        }
    }

    /// <summary>STA 测试入口：立刻触发 2.2s 模型名横幅到期，转入收缩至白色旋转小球的丝滑过渡。</summary>
    internal void ExpireAgyBannerForTest() => OnAgyBannerTimeout(null, EventArgs.Empty);

    /// <summary>由 App 在第二阶段后台初始化时注入本地 AGY 额度 Provider。</summary>
    public void BindAgyQuota(AgyQuotaProvider provider)
    {
        UnbindAgyQuota();

        _agyQuota = provider;
        _agyQuotaSnapshotHandler = _ =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() =>
            {
                // 旧回调可能在退出或切换 Provider 后才获调度。只读取当前绑定的最新快照。
                if (ReferenceEquals(_agyQuota, provider))
                    OnAgyQuotaSnapshotChanged(provider.CurrentSnapshot);
            });
        };
        _agyMilestoneHandler = ev =>
        {
            if (_isClosed) return;
            var source = provider.CurrentSnapshot;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed || !ReferenceEquals(_agyQuota, provider)) return;
                if (AgyQuotaProvider.IsContextMilestone(ev.Kind)
                    && (!ReferenceEquals(provider.CurrentSnapshot, source) || !HasLiveAgyTasks())) return;
                OnAgyMilestoneTriggered(ev);
            });
        };
        provider.SnapshotChanged += _agyQuotaSnapshotHandler;
        provider.MilestoneTriggered += _agyMilestoneHandler;
    }

    private void UnbindAgyQuota()
    {
        StopAgyQuotaTickTimer();
        StopAgyBannerTimer();
        ClearInactiveAgyContext();
        if (_agyQuota is not null)
        {
            if (_agyQuotaSnapshotHandler is not null)
                _agyQuota.SnapshotChanged -= _agyQuotaSnapshotHandler;
            if (_agyMilestoneHandler is not null)
                _agyQuota.MilestoneTriggered -= _agyMilestoneHandler;
        }
        _agyQuotaSnapshotHandler = null;
        _agyMilestoneHandler = null;
        _agyQuota = null;
    }

    internal bool IsAgyTasksPopoverOpen => _agyTasksPopoverOpen;

    private void EnsureAgyTasksPopoverWired()
    {
        if (_agyTasksPopoverWired) return;
        _agyTasksPopoverWired = true;

        AgySplitSpinnerHitTarget.MouseEnter += (_, _) =>
        {
            _agyTasksPopoverCloseTimer?.Stop();
            if (!_agyTasksPopoverOpen && ResolveAgyRunning())
                OpenAgyTasksPopover(pinnedByClick: false, animate: true);
        };
        AgySplitSpinnerHitTarget.MouseLeave += (_, _) =>
        {
            if (_agyTasksPopoverOpen && !_agyTasksPopoverPinnedByClick)
                ScheduleAgyTasksPopoverClose();
        };
        AgySplitSpinnerHitTarget.MouseLeftButtonDown += (_, e) => e.Handled = true;
        AgySplitSpinnerHitTarget.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_agyTasksPopoverOpen && _agyTasksPopoverPinnedByClick)
                CloseAgyTasksPopover(animate: true);
            else if (ResolveAgyRunning())
                OpenAgyTasksPopover(pinnedByClick: true, animate: true);
        };

        AgyTasksPopover.MouseEnter += (_, _) =>
        {
            _agyTasksPopoverCloseTimer?.Stop();
        };
        AgyTasksPopover.MouseLeave += (_, _) =>
        {
            ScheduleAgyContextPreviewHide();
            if (_agyTasksPopoverOpen && !_agyTasksPopoverPinnedByClick)
                ScheduleAgyTasksPopoverClose();
        };
        AgyTasksPopover.MouseLeftButtonDown += (_, e) => e.Handled = true;
        AgyTasksPopover.MouseLeftButtonUp += (_, e) => e.Handled = true;
    }

    private bool HasLiveAgyTasks(string? taskKey = null)
    {
        if (_isClosed || !ResolveAgyRunning()) return false;
        var tasks = _agyRunningTasksOverrideForTest ?? GetDisplayAgyQuotaSnapshot()?.RunningTasks;
        if (tasks is not { Count: > 0 }) return false;
        if (taskKey is null) return true;
        foreach (var task in tasks)
            if (string.Equals(task.TaskKey, taskKey, StringComparison.Ordinal)) return true;
        return false;
    }

    private void ClearInactiveAgyContext()
    {
        // 即使弹簧已经开始收拢，也必须同步隐藏并释放独立置顶窗，防止旧动画或悬停恢复它。
        CloseAgyTasksPopover(animate: false);
        DisposeAgyContextPreviewWindow();
        _agyTaskRows.Clear();
        AgyTasksPopoverRows.Children.Clear();

        // 队列也承载时钟、电池及额度提醒，只撤掉失效的上下文提醒。
        for (var count = _milestoneBannerQueue.Count; count > 0; count--)
        {
            var item = _milestoneBannerQueue.Dequeue();
            if (!IsAgyContextMilestoneKind(item.Kind))
                _milestoneBannerQueue.Enqueue(item);
        }
        if (_activeMilestoneBanner is { } active && IsAgyContextMilestoneKind(active.Kind))
        {
            StopMilestoneBannerTimer();
            if (!_isClosed) AdvanceMilestoneBannerQueue();
        }
    }

    private IReadOnlyList<AgyRunningTaskInfo> GetLiveAgyRunningTasks()
    {
        if (_agyRunningTasksOverrideForTest is { } forced)
            return forced;

        if (_agyQuota is { } provider)
        {
            var live = provider.GetLiveRunningTasks();
            if (live.Count > 0) return live;
        }

        if (_agyQuotaDemoActive && !_agyQuotaDemoUseLive && _agyQuotaDemoSnapshot is { RunningTasks.Count: > 0 } demo)
            return demo.RunningTasks;

        return [];
    }

    private const string AgyTasksPopoverHeightSource = "agyTasksPopover";

    private void OpenAgyTasksPopover(bool pinnedByClick, bool animate = true)
    {
        if (!HasLiveAgyTasks()) return;
        EnsureAgyTasksPopoverWired();
        _agyTasksPopoverCloseTimer?.Stop();

        var wasOpen = _agyTasksPopoverOpen;
        var wasVisible = AgyTasksPopover.Visibility == Visibility.Visible;
        _agyTasksPopoverOpen = true;
        _agyTasksPopoverPinnedByClick = pinnedByClick;

        SyncAgyTasksPopover(forceRebuild: false);
        if (!_agyTasksPopoverOpen) return;
        ApplyAgyTasksPopoverTheme(syncRows: false);

        var shouldAnimate = animate && !MotionPreferences.IsReducedMotion && IsVisible;
        if (shouldAnimate && !wasOpen && !wasVisible)
        {
            _agyTasksPopoverProgress.SnapTo(0.0);
        }

        AgyTasksPopover.Visibility = Visibility.Visible;
        AgyTasksPopover.IsHitTestVisible = true;
        UpdateAgyTasksPopoverPosition(_lastAgySpinnerBubbleCenter);

        // 先按目标高度同步窗口尺寸，再武装 _agyTasksPopoverProgress.SetTarget(1.0)：
        // 避免在软件渲染或高度变化触发同步 OnRendering 时，弹簧尚未返回就被提前推进首帧。
        UpdateWindowHeight();

        if (shouldAnimate)
        {
            _agyTasksPopoverProgress.Configure(320, 24.5); // ζ≈0.685：弹性浮出（Scale 微过冲，位移下滑，透明度无过冲）
            _agyTasksPopoverProgress.SetTarget(1.0);
            ApplyAgyTasksPopoverAnimationVisuals();
            HookRender();
        }
        else
        {
            _agyTasksPopoverProgress.SnapTo(1.0);
            ApplyAgyTasksPopoverAnimationVisuals();
            if (IsAgyTaskSheenAnimating)
                HookRender();
        }

        _agyTasksPopoverRefreshTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _agyTasksPopoverRefreshTimer.Stop();
        _agyTasksPopoverRefreshTimer.Tick -= OnAgyTasksPopoverRefreshTick;
        _agyTasksPopoverRefreshTimer.Tick += OnAgyTasksPopoverRefreshTick;
        _agyTasksPopoverRefreshTimer.Start();
    }

    internal void CloseAgyTasksPopover(bool animate = false)
    {
        _agyTasksPopoverCloseTimer?.Stop();
        _agyTasksPopoverRefreshTimer?.Stop();
        _agyHasTaskProgressFill = false;

        var shouldAnimate = animate && !MotionPreferences.IsReducedMotion && IsVisible;
        HideAgyContextPreview(animate: shouldAnimate);

        if (!_agyTasksPopoverOpen && AgyTasksPopover.Visibility != Visibility.Visible)
        {
            _agyTasksPopoverProgress.SnapTo(0.0);
            return;
        }

        _agyTasksPopoverOpen = false;
        _agyTasksPopoverPinnedByClick = false;
        AgyTasksPopover.IsHitTestVisible = false;

        if (shouldAnimate)
        {
            // 干脆无过冲收拢（ζ≈0.87），待动画完全归零后再 Collapsed 并回收窗口高度
            _agyTasksPopoverProgress.Configure(360, 33.0);
            _agyTasksPopoverProgress.SetTarget(0.0);
            ApplyAgyTasksPopoverAnimationVisuals();
            HookRender();
            return;
        }

        _agyTasksPopoverProgress.SnapTo(0.0);
        AgyTasksPopover.Opacity = 0.0;
        AgyTasksPopover.Visibility = Visibility.Collapsed;
        SetUniformScaleIfChanged(AgyTasksPopoverScale, _agyTasksPopoverAnchorX, 0.0, AgyTasksPopoverStartScale);
        RequestMinWindowHeight(AgyTasksPopoverHeightSource, 0.0);
        UpdateWindowHeight();
    }

    private void ApplyAgyTasksPopoverAnimationVisuals()
    {
        if (AgyTasksPopover.Visibility != Visibility.Visible) return;

        var p = _agyTasksPopoverProgress.Current;
        var scale = AgyTasksPopoverStartScale + ((1.0 - AgyTasksPopoverStartScale) * p);
        var dropY = (1.0 - p) * AgyTasksPopoverDropOffsetPx;
        var opacity = Math.Clamp(p * 1.45, 0.0, 1.0);

        SetUniformScaleIfChanged(AgyTasksPopoverScale, _agyTasksPopoverAnchorX, 0.0, scale);
        SetTranslateIfChanged(AgyTasksPopoverShift, _agyTasksPopoverTargetX, _agyTasksPopoverTargetY - dropY);
        SetOpacityIfChanged(AgyTasksPopover, opacity);
    }

    private void MaybeCollapseAgyTasksPopover()
    {
        if (_agyTasksPopoverOpen) return;
        if (!_agyTasksPopoverProgress.IsAtRest || _agyTasksPopoverProgress.Current > 0.005) return;

        if (AgyTasksPopover.Visibility == Visibility.Visible)
        {
            AgyTasksPopover.Opacity = 0.0;
            AgyTasksPopover.Visibility = Visibility.Collapsed;
            AgyTasksPopover.IsHitTestVisible = false;
            RequestMinWindowHeight(AgyTasksPopoverHeightSource, 0.0);
            ScheduleDeferredWindowHeightUpdate();
        }
    }

    private void ScheduleAgyTasksPopoverClose()
    {
        _agyTasksPopoverCloseTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _agyTasksPopoverCloseTimer.Stop();
        _agyTasksPopoverCloseTimer.Tick -= OnAgyTasksPopoverCloseTick;
        _agyTasksPopoverCloseTimer.Tick += OnAgyTasksPopoverCloseTick;
        _agyTasksPopoverCloseTimer.Start();
    }

    private void OnAgyTasksPopoverCloseTick(object? sender, EventArgs e)
    {
        _agyTasksPopoverCloseTimer?.Stop();
        if (_isClosed || !_agyTasksPopoverOpen || _agyTasksPopoverPinnedByClick) return;
        if (AgySplitSpinnerHitTarget.IsMouseOver
            || AgyTasksPopover.IsMouseOver
            || _agyContextPreviewWindow is { IsVisible: true, IsMouseOver: true })
        {
            return;
        }
        CloseAgyTasksPopover(animate: true);
    }

    private void OnAgyTasksPopoverRefreshTick(object? sender, EventArgs e)
    {
        if (_isClosed || !_agyTasksPopoverOpen)
        {
            _agyTasksPopoverRefreshTimer?.Stop();
            return;
        }

        if (!HasLiveAgyTasks())
        {
            ClearInactiveAgyContext();
            return;
        }

        SyncAgyTasksPopover(forceRebuild: false);
        UpdateAgyTasksPopoverPosition(_lastAgySpinnerBubbleCenter);
    }

    private void RebuildAgyTasksPopover() => SyncAgyTasksPopover(forceRebuild: true);

    private void SyncAgyTasksPopover(bool forceRebuild)
    {
        AgyTasksPopoverHeader.Text = Loc.Island.AgyRunningTasksHeader;
        AgyTasksPopoverPinState.Text = _agyTasksPopoverPinnedByClick
            ? Loc.Island.AgyTasksPinned
            : Loc.Island.AgyTasksHoverPreview;

        var tasks = GetLiveAgyRunningTasks();
        if (tasks.Count == 0 || !ResolveAgyRunning())
        {
            ClearInactiveAgyContext();
            return;
        }

        var light = _lightSurface.Current > 0.5;
        var count = Math.Min(6, tasks.Count);

        if (tasks.Count > 6)
        {
            AgyTasksPopoverMoreText.Text = Loc.Island.AgyTasksMore(6);
            AgyTasksPopoverMoreText.Visibility = Visibility.Visible;
        }
        else
        {
            AgyTasksPopoverMoreText.Visibility = Visibility.Collapsed;
        }

        if (!forceRebuild
            && count > 0
            && _agyTaskRows.Count == count
            && _agyTaskRowsBuiltLight == light
            && _agyTaskRowsBuiltZh == Loc.IsZh
            && AgyTaskRowKeysMatch(tasks, count))
        {
            var anyProgress = false;
            for (var i = 0; i < count; i++)
            {
                var row = _agyTaskRows[i];
                var task = tasks[i];
                UpdateAgyTaskRowInPlace(row, task, light, snapProgress: false);
                if (row.HasProgress) anyProgress = true;
            }
            _agyHasTaskProgressFill = anyProgress;
            if (IsAgyTaskSheenAnimating) HookRender();
            RefreshOpenContextPreviewIfNeeded(light);
            return;
        }

        AgyTaskRowRebuildCount++;
        AgyTasksPopoverRows.Children.Clear();
        _agyTaskRows.Clear();
        _agyTaskRowsBuiltLight = light;
        _agyTaskRowsBuiltZh = Loc.IsZh;
        _agyHasTaskProgressFill = false;

        var uiFont = ResolveUiFont();

        var hasAnyProgress = false;
        for (var i = 0; i < count; i++)
        {
            var rowVisual = BuildAgyTaskRowVisual(tasks[i], i, light, uiFont);
            _agyTaskRows.Add(rowVisual);
            AgyTasksPopoverRows.Children.Add(rowVisual.Root);
            if (rowVisual.HasProgress) hasAnyProgress = true;
        }

        _agyHasTaskProgressFill = hasAnyProgress;
        if (IsAgyTaskSheenAnimating) HookRender();
        RefreshOpenContextPreviewIfNeeded(light);
    }

    private bool AgyTaskRowKeysMatch(IReadOnlyList<AgyRunningTaskInfo> tasks, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var row = _agyTaskRows[i];
            var task = tasks[i];
            if (!string.Equals(row.TaskKey, task.TaskKey, StringComparison.Ordinal))
                return false;
            if (!string.Equals(row.PoolKey, AgyQuotaFormat.ClassifyModelPool(task.ModelName), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private AgyTaskRowVisual BuildAgyTaskRowVisual(
        AgyRunningTaskInfo task,
        int index,
        bool light,
        FontFamily uiFont)
    {
        var poolKey = AgyQuotaFormat.ClassifyModelPool(task.ModelName);
        var shortModel = FormatShortTaskModelName(task.ModelName);

        var modelFg = light ? LightAgyModelNameBrush : AgyModelNameBrush;
        var phaseBg = light ? LightAgyActiveTagBgBrush : AgyActiveTagBgBrush;
        var phaseFg = light ? LightAgyActiveTagFgBrush : AgyActiveTagFgBrush;
        var elapsedFg = light ? LightAgyMutedBrush : AgyMutedBrush;
        var trackBg = light ? LightAgyTrackBrush : AgyTrackBrush;

        var root = new Grid
        {
            MinHeight = 25,
            Margin = new Thickness(-5, index == 0 ? 1 : 4, -5, 0),
            Background = Brushes.Transparent,
            Tag = task.TaskKey,
        };

        // Layer 0: Pool-tinted checklist progress fill + subtle top/bottom bevel + sweeping sheen
        var poolColor = ResolveAgyPoolRgbColor(poolKey, light);
        var sheenShift = new TranslateTransform();
        var sheenOverlay = new Border
        {
            Background = CreateProgressSheenBrush(poolColor, light),
            IsHitTestVisible = false,
            RenderTransform = sheenShift,
        };

        var bevelOverlay = new Border
        {
            Background = light ? LightProgressBevelBrush : DarkProgressBevelBrush,
            IsHitTestVisible = false,
        };

        var fillGrid = new Grid { ClipToBounds = true };
        // WPF Border.ClipToBounds 仅按外接矩形裁剪，必须为 fillGrid 绑定冻结圆角 Clip 才能保留进度填充圆角轮廓
        fillGrid.SizeChanged += (_, e) => ApplyAgyRoundedRectClip(fillGrid, e.NewSize, radius: 6.0);
        fillGrid.Children.Add(new Border
        {
            Background = CreateProgressTintBrush(poolColor, light),
            IsHitTestVisible = false,
        });
        fillGrid.Children.Add(bevelOverlay);
        fillGrid.Children.Add(sheenOverlay);

        var progressFill = new Border
        {
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Width = 0,
            ClipToBounds = true,
            IsHitTestVisible = false,
            Child = fillGrid,
        };

        var progressHost = new Border
        {
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(0, 0.5, 0, 0.5),
            ClipToBounds = true,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = progressFill,
        };
        root.Children.Add(progressHost);

        // Layer 1: Foreground content [dot] [model] [phase] [tube+pct] [elapsed]
        var fg = new Grid { Margin = new Thickness(5, 0, 5, 0) };
        fg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Border
        {
            Width = 5.5,
            Height = 5.5,
            CornerRadius = new CornerRadius(2.75),
            Background = GetAgyQuotaPoolDotBrush(poolKey),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        Grid.SetColumn(dot, 0);
        fg.Children.Add(dot);

        var modelTb = new TextBlock
        {
            Text = shortModel,
            FontFamily = uiFont,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = modelFg,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(modelTb, 1);
        fg.Children.Add(modelTb);

        var phaseTb = new TextBlock
        {
            Text = Loc.Island.AgyPhaseLabel(task.Phase),
            FontFamily = uiFont,
            FontSize = 10,
            Foreground = phaseFg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var phasePill = new Border
        {
            Background = phaseBg,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 1, 5, 1.5),
            Margin = new Thickness(6, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = phaseTb,
        };
        Grid.SetColumn(phasePill, 2);
        fg.Children.Add(phasePill);

        var tubeFill = new Border
        {
            CornerRadius = new CornerRadius(2),
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = 0,
            Background = light ? AgyContextNormalTubeLightBrush : AgyContextNormalTubeDarkBrush,
        };
        var tubeTrack = new Border
        {
            Width = 4,
            Height = AgyTaskTubeHeight,
            CornerRadius = new CornerRadius(2),
            Background = trackBg,
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            Child = tubeFill,
        };

        var pctTb = new TextBlock
        {
            FontFamily = uiFont,
            FontSize = 9.5,
            Foreground = elapsedFg,
            MinWidth = 22,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        Typography.SetNumeralAlignment(pctTb, FontNumeralAlignment.Tabular);

        var ctxStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ctxStack.Children.Add(tubeTrack);
        ctxStack.Children.Add(pctTb);

        var ctxHitBox = new Border
        {
            Background = AgyTransparentHitBrush,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(3, 2, 3, 2),
            Margin = new Thickness(0, 0, 3, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed,
            Child = ctxStack,
        };
        Grid.SetColumn(ctxHitBox, 3);
        fg.Children.Add(ctxHitBox);

        var elapsedTb = new TextBlock
        {
            Text = AgyQuotaFormat.FormatShortDuration(task.Elapsed),
            FontFamily = uiFont,
            FontSize = 10,
            Foreground = elapsedFg,
            MinWidth = 24,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(elapsedTb, FontNumeralAlignment.Tabular);
        Grid.SetColumn(elapsedTb, 4);
        fg.Children.Add(elapsedTb);

        root.Children.Add(fg);

        var rowVisual = new AgyTaskRowVisual
        {
            TaskKey = task.TaskKey,
            RowIndex = index,
            PoolKey = poolKey,
            Root = root,
            ProgressHost = progressHost,
            ProgressFill = progressFill,
            SheenShift = sheenShift,
            ModelText = modelTb,
            PhaseText = phaseTb,
            ContextHitBox = ctxHitBox,
            TubeFill = tubeFill,
            ContextPctText = pctTb,
            ElapsedText = elapsedTb,
            CurrentTask = task,
        };

        UpdateAgyTaskRowInPlace(rowVisual, task, light, snapProgress: true);

        root.SizeChanged += (_, _) => ApplyAgyTaskRowProgressWidth(rowVisual);
        ctxHitBox.MouseEnter += (_, _) =>
        {
            ctxHitBox.Background = (_lightSurface.Current > 0.5) ? AgyContextHoverLightBrush : AgyContextHoverDarkBrush;
            _agyContextPreviewHideTimer?.Stop();
            ShowAgyContextPreviewForRow(rowVisual);
        };
        ctxHitBox.MouseLeave += (_, _) =>
        {
            ctxHitBox.Background = AgyTransparentHitBrush;
        };
        root.MouseEnter += (_, _) =>
        {
            if (_agyContextPreviewTaskKey is not null
                && !string.Equals(_agyContextPreviewTaskKey, rowVisual.TaskKey, StringComparison.Ordinal))
            {
                _agyContextPreviewHideTimer?.Stop();
                ShowAgyContextPreviewForRow(rowVisual);
            }
        };

        return rowVisual;
    }

    private static string FormatShortTaskModelName(string? modelName)
    {
        var shortModel = !string.IsNullOrWhiteSpace(modelName)
            ? AgyQuotaFormat.ShortenModelName(modelName)
            : "AGY";
        return string.IsNullOrWhiteSpace(shortModel) ? "AGY" : shortModel;
    }

    private void UpdateAgyTaskRowInPlace(
        AgyTaskRowVisual row,
        AgyRunningTaskInfo task,
        bool light,
        bool snapProgress)
    {
        row.CurrentTask = task;
        row.ModelText.Text = FormatShortTaskModelName(task.ModelName);
        row.PhaseText.Text = Loc.Island.AgyPhaseLabel(task.Phase);
        row.ElapsedText.Text = AgyQuotaFormat.FormatShortDuration(task.Elapsed);

        if (task.Checklist is { HasValidProgress: true } checklist)
        {
            row.HasProgress = true;
            row.TargetProgressFraction = Math.Clamp(checklist.CompletionFraction, 0.0, 1.0);
            if (snapProgress || MotionPreferences.IsReducedMotion)
                row.ProgressFraction = row.TargetProgressFraction;
            row.ProgressHost.Visibility = Visibility.Visible;
            ApplyAgyTaskRowProgressWidth(row);
        }
        else
        {
            row.HasProgress = false;
            row.TargetProgressFraction = 0.0;
            row.ProgressFraction = 0.0;
            row.ProgressFill.Width = 0.0;
            row.ProgressHost.Visibility = Visibility.Collapsed;
        }

        if (task.Context is { IsValid: true } ctx)
        {
            var clamped = Math.Clamp(ctx.ClampedFraction, 0.0, 1.0);
            row.TubeFill.Height = Math.Max(clamped > 0.0 ? 1.5 : 0.0, AgyTaskTubeHeight * clamped);
            row.TubeFill.Background = ResolveContextTubeBrush(ctx.Tone, light);
            var roundedPct = Math.Clamp((int)Math.Round(clamped * 100.0, MidpointRounding.AwayFromZero), 0, 100);
            row.ContextPctText.Text = $"{roundedPct}%";
            row.ContextHitBox.Visibility = Visibility.Visible;
        }
        else
        {
            row.ContextHitBox.Visibility = Visibility.Collapsed;
        }
    }

    private static void ApplyAgyTaskRowProgressWidth(AgyTaskRowVisual row)
    {
        if (!row.HasProgress)
        {
            row.ProgressFill.Width = 0.0;
            return;
        }

        var rowW = row.Root.ActualWidth > 1.0 ? row.Root.ActualWidth : 256.0;
        var targetW = Math.Clamp((rowW * row.ProgressFraction) + AgyTaskFillFeatherPx, 0.0, rowW);
        row.ProgressFill.Width = targetW;
    }

    private void StepAgyTaskSheen(double dtSeconds)
    {
        if (!IsAgyTaskSheenAnimating || dtSeconds <= 0.0 || !double.IsFinite(dtSeconds))
            return;

        var clampedDt = Math.Min(dtSeconds, 0.05);
        _agySheenClockSec = (_agySheenClockSec + clampedDt) % (AgyTaskSheenPeriodSec * 100.0);
        var easeFactor = 1.0 - Math.Exp(-clampedDt * 7.5);

        for (var i = 0; i < _agyTaskRows.Count; i++)
        {
            var row = _agyTaskRows[i];
            if (!row.HasProgress) continue;

            if (Math.Abs(row.ProgressFraction - row.TargetProgressFraction) > 0.001)
            {
                row.ProgressFraction += (row.TargetProgressFraction - row.ProgressFraction) * easeFactor;
                if (Math.Abs(row.ProgressFraction - row.TargetProgressFraction) <= 0.001)
                    row.ProgressFraction = row.TargetProgressFraction;
                ApplyAgyTaskRowProgressWidth(row);
            }

            var fillW = row.ProgressFill.Width;
            if (fillW <= 4.0) continue;

            var phase = ((_agySheenClockSec + (row.RowIndex * AgyTaskSheenStaggerSec)) % AgyTaskSheenPeriodSec) / AgyTaskSheenPeriodSec;
            var eased = phase < 0.5
                ? 2.0 * phase * phase
                : 1.0 - (Math.Pow(-2.0 * phase + 2.0, 2.0) * 0.5);
            row.SheenShift.X = -fillW + (2.0 * fillW * eased);
        }
    }

    private void ShowAgyContextPreviewForRow(AgyTaskRowVisual row)
    {
        if (!_agyTasksPopoverOpen || !IsVisible || !_agyTaskRows.Contains(row) || !HasLiveAgyTasks(row.TaskKey))
            return;
        if (!TryGetScreenRectsDip(row.Root, out var popRect, out var rowRect, out var workArea))
            return;

        _agyContextPreviewTaskKey = row.TaskKey;
        var win = EnsureAgyContextPreviewWindow();
        win.ShowForRow(row.CurrentTask, popRect, rowRect, workArea, _lightSurface.Current > 0.5, ResolveUiFont(), animate: true);
    }

    private void RefreshOpenContextPreviewIfNeeded(bool light)
    {
        if (_agyContextPreviewTaskKey is null) return;
        if (!_agyTasksPopoverOpen || !HasLiveAgyTasks(_agyContextPreviewTaskKey))
        {
            HideAgyContextPreview();
            return;
        }

        AgyTaskRowVisual? matched = null;
        for (var i = 0; i < _agyTaskRows.Count; i++)
        {
            if (string.Equals(_agyTaskRows[i].TaskKey, _agyContextPreviewTaskKey, StringComparison.Ordinal))
            {
                matched = _agyTaskRows[i];
                break;
            }
        }

        if (matched is null)
        {
            HideAgyContextPreview();
            return;
        }

        if (_agyContextPreviewWindow is { IsVisible: true } win)
        {
            if (Visibility != Visibility.Visible)
            {
                HideAgyContextPreview();
                return;
            }

            if (TryGetScreenRectsDip(matched.Root, out var popRect, out var rowRect, out var workArea))
            {
                CancelAgyContextPreviewIdleDispose();
                win.ShowForRow(matched.CurrentTask, popRect, rowRect, workArea, light, ResolveUiFont(), animate: false);
            }
        }
        else if (_agyContextPreviewCardForTest is { } testCard)
        {
            testCard.Update(matched.CurrentTask, light, ResolveUiFont());
        }
    }

    private AgyContextPreviewWindow EnsureAgyContextPreviewWindow()
    {
        CancelAgyContextPreviewIdleDispose();
        if (_agyContextPreviewWindow is not null)
            return _agyContextPreviewWindow;

        var win = new AgyContextPreviewWindow();
        win.HiddenCompleted += OnAgyContextPreviewHiddenCompleted;
        win.MouseEnter += (_, _) =>
        {
            CancelAgyContextPreviewIdleDispose();
            _agyContextPreviewHideTimer?.Stop();
            _agyTasksPopoverCloseTimer?.Stop();
        };
        win.MouseLeave += (_, _) =>
        {
            ScheduleAgyContextPreviewHide();
            if (_agyTasksPopoverOpen && !_agyTasksPopoverPinnedByClick)
                ScheduleAgyTasksPopoverClose();
        };
        _agyContextPreviewWindow = win;
        return win;
    }

    private void CancelAgyContextPreviewIdleDispose()
    {
        _agyContextPreviewGeneration++;
        _agyContextPreviewIdleDisposeTimer?.Stop();
    }

    private void OnAgyContextPreviewHiddenCompleted()
    {
        if (_isClosed || _agyContextPreviewWindow is null) return;
        if (_agyContextPreviewWindow.IsVisible || _agyContextPreviewTaskKey is not null) return;

        var delay = AgyContextPreviewIdleDisposeDelayForTest;
        if (delay <= TimeSpan.Zero) delay = DefaultAgyContextPreviewIdleDisposeDelay;

        _agyContextPreviewIdleDisposeScheduledGen = _agyContextPreviewGeneration;
        if (_agyContextPreviewIdleDisposeTimer is null)
        {
            _agyContextPreviewIdleDisposeTimer = new DispatcherTimer { Interval = delay };
            _agyContextPreviewIdleDisposeTimer.Tick += OnAgyContextPreviewIdleDisposeTick;
        }
        else
        {
            _agyContextPreviewIdleDisposeTimer.Stop();
            _agyContextPreviewIdleDisposeTimer.Interval = delay;
        }
        _agyContextPreviewIdleDisposeTimer.Start();
    }

    private void OnAgyContextPreviewIdleDisposeTick(object? sender, EventArgs e)
    {
        _agyContextPreviewIdleDisposeTimer?.Stop();
        TryExecuteAgyContextPreviewIdleDispose(_agyContextPreviewIdleDisposeScheduledGen);
    }

    private void TryExecuteAgyContextPreviewIdleDispose(int expectedGeneration)
    {
        if (_isClosed || _agyContextPreviewWindow is null) return;
        if (_agyContextPreviewWindow.IsVisible || _agyContextPreviewTaskKey is not null) return;
        if (expectedGeneration != _agyContextPreviewGeneration) return;
        DisposeAgyContextPreviewWindow();
    }

    private void ScheduleAgyContextPreviewHide()
    {
        if (_isClosed || !_agyTasksPopoverOpen || _agyContextPreviewTaskKey is null) return;
        _agyContextPreviewHideTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AgyContextPreviewHideDelayMs) };
        _agyContextPreviewHideTimer.Stop();
        _agyContextPreviewHideTimer.Tick -= OnAgyContextPreviewHideTick;
        _agyContextPreviewHideTimer.Tick += OnAgyContextPreviewHideTick;
        _agyContextPreviewHideTimer.Start();
    }

    private void OnAgyContextPreviewHideTick(object? sender, EventArgs e)
    {
        _agyContextPreviewHideTimer?.Stop();
        if (_isClosed) return;
        if (AgyTasksPopover.IsMouseOver || _agyContextPreviewWindow is { IsVisible: true, IsMouseOver: true })
            return;
        HideAgyContextPreview();
    }

    private void HideAgyContextPreview(bool animate = false)
    {
        _agyContextPreviewGeneration++;
        _agyContextPreviewIdleDisposeTimer?.Stop();
        _agyContextPreviewHideTimer?.Stop();
        _agyContextPreviewTaskKey = null;
        _agyContextPreviewWindow?.HidePreview(animate: animate);
    }

    private void DisposeAgyContextPreviewWindow()
    {
        _agyContextPreviewGeneration++;
        _agyContextPreviewIdleDisposeTimer?.Stop();
        _agyContextPreviewHideTimer?.Stop();
        _agyContextPreviewTaskKey = null;
        var win = _agyContextPreviewWindow;
        _agyContextPreviewWindow = null;
        if (win is not null)
        {
            win.HiddenCompleted -= OnAgyContextPreviewHiddenCompleted;
            win.ForceDisposeClose();
        }
    }

    private bool TryGetScreenRectsDip(
        FrameworkElement rowElement,
        out Rect popoverScreenDip,
        out Rect rowScreenDip,
        out Rect workAreaDip)
    {
        popoverScreenDip = Rect.Empty;
        rowScreenDip = Rect.Empty;
        workAreaDip = new Rect(0, 0, SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);

        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            var popLogicalW = AgyTasksPopoverBorder.ActualWidth > 1 ? AgyTasksPopoverBorder.ActualWidth : 272.0;
            var popLogicalH = AgyTasksPopoverBorder.ActualHeight > 1 ? AgyTasksPopoverBorder.ActualHeight : 120.0;
            var popOriginPx = AgyTasksPopoverBorder.PointToScreen(new Point(0, 0));
            var popBrPx = AgyTasksPopoverBorder.PointToScreen(new Point(popLogicalW, popLogicalH));
            var popW = Math.Max(1.0, (popBrPx.X - popOriginPx.X) / scaleX);
            var popH = Math.Max(1.0, (popBrPx.Y - popOriginPx.Y) / scaleY);
            popoverScreenDip = new Rect(popOriginPx.X / scaleX, popOriginPx.Y / scaleY, popW, popH);

            var rowLogicalW = rowElement.ActualWidth > 1 ? rowElement.ActualWidth : popLogicalW - 12.0;
            var rowLogicalH = rowElement.ActualHeight > 1 ? rowElement.ActualHeight : 25.0;
            var rowOriginPx = rowElement.PointToScreen(new Point(0, 0));
            var rowBrPx = rowElement.PointToScreen(new Point(rowLogicalW, rowLogicalH));
            var rowW = Math.Max(1.0, (rowBrPx.X - rowOriginPx.X) / scaleX);
            var rowH = Math.Max(1.0, (rowBrPx.Y - rowOriginPx.Y) / scaleY);
            rowScreenDip = new Rect(rowOriginPx.X / scaleX, rowOriginPx.Y / scaleY, rowW, rowH);

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero
                && WindowCentering.TryGetMonitorWorkAreaDip(hwnd, out var monitorWork, out _, out _))
            {
                workAreaDip = monitorWork;
            }
            else
            {
                workAreaDip = SystemParameters.WorkArea;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyAgyRoundedRectClip(UIElement target, Size size, double radius)
    {
        if (size.Width <= 0.0 || size.Height <= 0.0)
        {
            target.Clip = null;
            return;
        }

        var clip = new RectangleGeometry(new Rect(0, 0, size.Width, size.Height), radius, radius);
        clip.Freeze();
        target.Clip = clip;
    }

    private static Brush ResolveContextTubeBrush(AgyContextTone tone, bool light) => tone switch
    {
        AgyContextTone.Critical => light ? LightAgyToneCriticalBrush : AgyToneCriticalBrush,
        AgyContextTone.Warning => light ? LightAgyToneWarningBrush : AgyToneWarningBrush,
        _ => light ? AgyContextNormalTubeLightBrush : AgyContextNormalTubeDarkBrush,
    };

    private static Color ResolveAgyPoolRgbColor(string? poolKey, bool light)
    {
        if (string.Equals(poolKey, "gemini", StringComparison.OrdinalIgnoreCase))
            return light ? Color.FromRgb(0x00, 0x66, 0xCC) : Color.FromRgb(0x60, 0xA5, 0xFA);
        if (string.Equals(poolKey, "3p", StringComparison.OrdinalIgnoreCase))
            return light ? Color.FromRgb(0x7C, 0x3A, 0xED) : Color.FromRgb(0xC0, 0x84, 0xFC);
        if (string.Equals(poolKey, "argon", StringComparison.OrdinalIgnoreCase))
            return light ? Color.FromRgb(0x0D, 0x94, 0x88) : Color.FromRgb(0x34, 0xD3, 0x99);
        return light ? Color.FromRgb(0x64, 0x74, 0x8B) : Color.FromRgb(0x94, 0xA3, 0xB8);
    }

    private static Brush CreateProgressTintBrush(Color rgb, bool light)
    {
        var a0 = light ? (byte)15 : (byte)20;  // ~6% / 8%
        var a1 = light ? (byte)26 : (byte)38;  // ~10% / 15%
        var a2 = light ? (byte)61 : (byte)87;  // ~24% / 34%
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(a0, rgb.R, rgb.G, rgb.B), 0.0),
                new GradientStop(Color.FromArgb(a1, rgb.R, rgb.G, rgb.B), 0.62),
                new GradientStop(Color.FromArgb(a2, rgb.R, rgb.G, rgb.B), 0.93),
                new GradientStop(Color.FromArgb(0x00, rgb.R, rgb.G, rgb.B), 1.0),
            ],
        };
        brush.Freeze();
        return brush;
    }

    private static Brush CreateProgressSheenBrush(Color rgb, bool light)
    {
        var midAlpha = light ? (byte)86 : (byte)76;
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0.18),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(0x00, rgb.R, rgb.G, rgb.B), 0.34),
                new GradientStop(Color.FromArgb(midAlpha, rgb.R, rgb.G, rgb.B), 0.50),
                new GradientStop(Color.FromArgb(0x00, rgb.R, rgb.G, rgb.B), 0.66),
            ],
        };
        brush.Freeze();
        return brush;
    }

    private static Brush CreateFrozenVerticalBevelBrush(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
            GradientStops =
            [
                new GradientStop(top, 0.0),
                new GradientStop(Color.FromArgb(0, top.R, top.G, top.B), 0.44),
                new GradientStop(Color.FromArgb(0, bottom.R, bottom.G, bottom.B), 0.62),
                new GradientStop(bottom, 1.0),
            ],
        };
        brush.Freeze();
        return brush;
    }

    private void ApplyAgyTasksPopoverTheme(bool syncRows = true)
    {
        var light = _lightSurface.Current > 0.5;
        AgyTasksPopoverBorder.Background = ThemeShellFillBrush;
        AgyTasksPopoverBorder.BorderBrush = light ? LightAgyTrackOuterBorderBrush : DarkAgyTrackOuterBorderBrush;
        AgyTasksPopoverHeader.Foreground = ThemeSecondaryBrush;
        AgyTasksPopoverPinState.Foreground = light ? LightAgyMutedBrush : AgyMutedBrush;
        AgyTasksPopoverMoreText.Foreground = light ? LightAgyMutedBrush : AgyMutedBrush;
        _agyContextPreviewWindow?.ApplyTheme(light);
        if (syncRows && _agyTasksPopoverOpen)
            SyncAgyTasksPopover(forceRebuild: true);
    }

    private void UpdateAgyTasksPopoverPosition(Point bubbleCenterInBody)
    {
        if (!_agyTasksPopoverOpen) return;

        AgyTasksPopover.Measure(new Size(296, 360));
        var popW = Math.Max(248.0, AgyTasksPopover.DesiredSize.Width);
        var popH = Math.Max(48.0, AgyTasksPopover.DesiredSize.Height);

        var winW = CurrentWindowWidth;
        var bodyLeft = (winW - BodyCanvasWidth) / 2.0;
        var centerInWindowX = bubbleCenterInBody.X > 1.0
            ? bodyLeft + bubbleCenterInBody.X
            : (winW / 2.0) + (_width.Current / 2.0) + SplitGap + (SplitDotSize / 2.0);
        var targetX = Math.Clamp(centerInWindowX - (popW / 2.0), 8.0, Math.Max(8.0, winW - popW - 8.0));
        var targetY = IslandLayout.Margin.Top + Math.Max(PillHeight, _height.Current) + 8.0;

        _agyTasksPopoverTargetX = targetX;
        _agyTasksPopoverTargetY = targetY;
        _agyTasksPopoverAnchorX = Math.Clamp(centerInWindowX - targetX, popW * 0.15, popW * 0.85);
        ApplyAgyTasksPopoverAnimationVisuals();

        RequestMinWindowHeight(AgyTasksPopoverHeightSource, Math.Ceiling(targetY + popH + 12.0));
    }

    internal static (AgyContextTone Tone, string Text, string? TaskKey) EvaluateRunningContextAlert(IReadOnlyList<AgyRunningTaskInfo> tasks)
    {
        AgyRunningTaskInfo? hottest = null;
        var hottestRank = 0;
        var hottestFrac = -1.0;

        for (var i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (task.Context is not { IsValid: true } ctx)
                continue;

            var tone = ctx.Tone;
            var rank = tone switch
            {
                AgyContextTone.Critical => 2,
                AgyContextTone.Warning => 1,
                _ => 0,
            };
            if (rank == 0) continue;

            var frac = ctx.UsageFraction;
            if (rank > hottestRank || (rank == hottestRank && frac > hottestFrac))
            {
                hottest = task;
                hottestRank = rank;
                hottestFrac = frac;
            }
        }

        if (hottest?.Context is not { IsValid: true } hotCtx)
            return (AgyContextTone.Unknown, string.Empty, null);

        var text = hotCtx.IsOverflow
            ? "100%+"
            : $"{Math.Clamp((int)Math.Round(hotCtx.UsageFraction * 100.0, MidpointRounding.AwayFromZero), 80, 100)}%";
        return (hotCtx.Tone, text, hottest.TaskKey);
    }

    private bool SyncAgyContextSplitAlertState()
    {
        var running = ResolveAgyRunning();
        var (nextTone, nextText, nextTaskKey) = running
            ? EvaluateRunningContextAlert(GetLiveAgyRunningTasks())
            : (AgyContextTone.Unknown, string.Empty, null);
        var nextActive = nextTone is AgyContextTone.Warning or AgyContextTone.Critical
            && !string.IsNullOrEmpty(nextText);

        var nextWidth = SplitDotSize;
        if (nextActive)
        {
            var ppd = GetPixelsPerDip();
            var textW = MeasureText(nextText, AgyContextAlertFontSize, FontWeights.SemiBold, ppd);
            nextWidth = Math.Clamp(
                Math.Ceiling(4.0 + AgySplitSpinner.CanvasSize + AgyContextAlertGapPx + textW + AgyContextAlertRightPadPx),
                AgyContextAlertMinWidth,
                AgyContextAlertMaxWidth);
        }

        var changed = nextActive != _agyContextAlertActive
            || nextTone != _agyContextAlertTone
            || !string.Equals(nextText, _agyContextAlertText, StringComparison.Ordinal)
            || Math.Abs(nextWidth - _agyContextAlertBubbleWidth) > 0.5;

        _agyContextAlertActive = nextActive;
        _agyContextAlertTone = nextTone;
        _agyContextAlertText = nextText;
        _agyContextAlertBubbleWidth = nextWidth;
        _agyContextAlertTaskKey = nextTaskKey;

        AgySplitSpinner.SetAlertTone(nextActive ? nextTone : AgyContextTone.Unknown);
        if (!string.Equals(AgySplitContextPctText.Text, nextText, StringComparison.Ordinal))
            AgySplitContextPctText.Text = nextText;
        ApplyAgyContextAlertTheme();

        return changed;
    }

    private void ApplyAgyContextAlertTheme()
    {
        var t = Math.Clamp(_lightSurface.Current, 0.0, 1.0);
        AgySplitContextPctText.Foreground = _agyContextAlertTone == AgyContextTone.Critical
            ? LerpFrozenBrush(Color.FromArgb(0xFF, 0xFF, 0x45, 0x3A), Color.FromArgb(0xFF, 0xD7, 0x00, 0x15), t)
            : LerpFrozenBrush(Color.FromArgb(0xFF, 0xFF, 0xD6, 0x0A), Color.FromArgb(0xFF, 0xB2, 0x50, 0x00), t);
    }

    private void OpenAgyTasksPopoverFromContextMilestone()
    {
        if (!HasLiveAgyTasks()) return;

        if (ComputeState() == IslandVisualState.Dot)
            SetDotMode(false);
        if (ComputeState() != IslandVisualState.Pill) return;

        OpenAgyTasksPopover(pinnedByClick: true, animate: true);
    }

    internal void OpenAgyTasksPopoverForTest(bool pinnedByClick = true, bool animate = true, IReadOnlyList<AgyRunningTaskInfo>? overrideTasks = null)
    {
        if (overrideTasks is not null)
        {
            _agyRunningTasksOverrideForTest = overrideTasks;
            _agyRunningOverride = overrideTasks.Count > 0;
            _agyRunningCountOverride = overrideTasks.Count;
            ApplyState(animate: false);
            ApplyVisuals();
        }
        OpenAgyTasksPopover(pinnedByClick, animate);
    }

    internal void CloseAgyTasksPopoverForTest(bool animate = true) => CloseAgyTasksPopover(animate);

    internal void SetAgyTasksPopoverOpenForTest(bool open, IReadOnlyList<AgyRunningTaskInfo>? overrideTasks = null)
    {
        _agyRunningTasksOverrideForTest = overrideTasks;
        if (open)
        {
            if (overrideTasks is { Count: > 0 })
            {
                _agyRunningOverride = true;
                _agyRunningCountOverride = overrideTasks.Count;
                ApplyState(animate: false);
                ApplyVisuals();
            }
            OpenAgyTasksPopover(pinnedByClick: true, animate: false);
        }
        else
        {
            CloseAgyTasksPopover(animate: false);
        }
    }

    internal void RefreshAgyTasksPopoverForTest(IReadOnlyList<AgyRunningTaskInfo> updatedTasks)
    {
        _agyRunningTasksOverrideForTest = updatedTasks;
        if (_agyTasksPopoverOpen)
            SyncAgyTasksPopover(forceRebuild: false);
        if (ComputeState() == IslandVisualState.Pill)
            SyncAgySplitSpinnerState();
    }

    internal AgyContextPreviewCard? RenderAgyContextPreviewForTest(int rowIndex)
    {
        if (!_agyTasksPopoverOpen || rowIndex < 0 || rowIndex >= _agyTaskRows.Count)
            return null;

        var row = _agyTaskRows[rowIndex];
        _agyContextPreviewTaskKey = row.TaskKey;
        _agyContextPreviewCardForTest ??= new AgyContextPreviewCard();
        _agyContextPreviewCardForTest.Update(row.CurrentTask, _lightSurface.Current > 0.5, ResolveUiFont());
        return _agyContextPreviewCardForTest;
    }

    internal void HideAgyContextPreviewForTest(bool animate = false)
    {
        HideAgyContextPreview(animate: animate);
    }

    internal string? GetAgyTaskRowModelTextForTest(int rowIndex) =>
        rowIndex >= 0 && rowIndex < _agyTaskRows.Count ? _agyTaskRows[rowIndex].ModelText.Text : null;

    internal bool OpenAgyContextPreviewWindowForTest(int rowIndex)
    {
        if (_isClosed || !_agyTasksPopoverOpen || Visibility != Visibility.Visible || rowIndex < 0 || rowIndex >= _agyTaskRows.Count)
            return false;

        var row = _agyTaskRows[rowIndex];
        _agyContextPreviewTaskKey = row.TaskKey;
        var win = EnsureAgyContextPreviewWindow();
        win.ShowForRow(
            row.CurrentTask,
            popoverScreenDip: new Rect(400, 60, 272, 120),
            rowScreenDip: new Rect(410, 88 + (rowIndex * 28), 252, 25),
            workAreaDip: new Rect(0, 0, 1920, 1040),
            lightSurface: _lightSurface.Current > 0.5,
            uiFont: ResolveUiFont(),
            animate: false);
        return win.IsVisible;
    }

    /// <summary>
    /// 调试/视觉验收入口（SHIMA_AGY_QUOTA_DEMO=1|live）：直接钉住并展开 AGY 额度卡片。
    /// useLive=true 时展示本机实时缓存并在快照就绪时自动更新；false 时展示内置演示快照。
    /// </summary>
    public void ShowAgyQuotaDemo(bool useLive = false)
    {
        if (_isClosed) return;

        ClearCompetingOverlaysFor(OverlayTarget.AgyQuotaDemo);

        _agyQuotaDemoActive = true;
        _agyQuotaDemoUseLive = useLive;
        _selectedAgyAccountIndex = null;

        if (useLive)
        {
            _agyQuotaDemoSnapshot = null;
            _agyQuotaDemoNowMs = null;
        }
        else
        {
            var demoNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _agyQuotaDemoNowMs = demoNow;
            _agyQuotaDemoSnapshot = AgyQuotaProvider.CreateDemoSnapshot(demoNow);
        }

        _expanded = true;
        _collapseTimer.Stop();
        _peeking = AgyQuotaProvider.ProviderKey;
        _lockedView = AgyQuotaProvider.ProviderKey;

        if (useLive && _agyQuota is not null)
        {
            if (_agyQuota.BuildPeek() is { } livePeek)
            {
                _scheduler?.Pin(AgyQuotaProvider.ProviderKey, livePeek);
            }
            _agyQuota.RequestRefresh();
        }

        if (_snapshotActive) EndContentTransition();

        RebuildAgyQuotaCard(GetDisplayAgyQuotaSnapshot(), _agyQuotaDemoNowMs);
        EnsureAgyQuotaCanvasHeight();
        ApplyState(animate: true);

        if (_toolbarOpen) RefreshToolbarStates();
    }

    /// <summary>
    /// STA 测试入口：用确定性快照与时间戳渲染 AGY 额度展开卡片，便于验证多胶囊、双号视图与无裁切布局。
    /// </summary>
    internal void RenderAgyQuotaSnapshotForTest(AgyQuotaSnapshot snapshot, long? nowMsOverride = null, bool resetSelectedAccount = true)
    {
        if (_isClosed) return;

        ClearCompetingOverlaysFor(OverlayTarget.AgyQuotaDemo);

        _agyQuotaDemoActive = true;
        _agyQuotaDemoUseLive = false;
        _agyQuotaDemoSnapshot = snapshot;
        _agyQuotaDemoNowMs = nowMsOverride ?? snapshot.BuiltAtMs;
        if (resetSelectedAccount)
            _selectedAgyAccountIndex = null;

        _expanded = true;
        _collapseTimer.Stop();
        _peeking = AgyQuotaProvider.ProviderKey;
        _lockedView = AgyQuotaProvider.ProviderKey;

        if (_snapshotActive) EndContentTransition();

        RebuildAgyQuotaCard(snapshot, _agyQuotaDemoNowMs);
        EnsureAgyQuotaCanvasHeight();
        ApplyState(animate: false);
        ApplyVisuals();
    }

    /// <summary>
    /// STA 测试入口：仅切换卡片内部查看的账号索引（方案 2A），绝不触发真实切号或改动收起胶囊。
    /// </summary>
    internal bool SelectAgyQuotaAccountForTest(int accountIndex, long? nowMsOverride = null) =>
        SelectAgyQuotaAccount(accountIndex, nowMsOverride, animate: false);

    /// <summary>STA 测试入口：以真实丝滑动画路径切换账号视图，便于断言顶边锚定、快照交叉淡化与停稳摘除。</summary>
    internal bool SelectAgyQuotaAccountAnimatedForTest(int accountIndex, long? nowMsOverride = null) =>
        SelectAgyQuotaAccount(accountIndex, nowMsOverride, animate: true);

    /// <summary>STA 测试入口：在展开态以真实刷新路径推送新快照，验证数据变化平滑交叉淡化与无变化静默跳过。</summary>
    internal bool RefreshAgyQuotaSnapshotAnimatedForTest(AgyQuotaSnapshot? snapshot, long? nowMsOverride = null)
    {
        if (_isClosed) return false;
        if (_agyQuotaDemoActive && !_agyQuotaDemoUseLive)
        {
            _agyQuotaDemoSnapshot = snapshot;
            if (nowMsOverride is { } ts) _agyQuotaDemoNowMs = ts;
        }
        return RefreshVisibleAgyQuotaCard(snapshot, nowMsOverride, animate: true);
    }

    /// <summary>供单元测试检查卡片内切号或刷新交叉淡化是否仍在运行。</summary>
    internal bool IsAgySwitchTransitionActive => _agySwitchActive;

    private bool SelectAgyQuotaAccount(int accountIndex, long? nowMsOverride = null, bool animate = true)
    {
        if (_isClosed) return false;

        var snapshot = GetDisplayAgyQuotaSnapshot();
        if (snapshot is null || snapshot.Accounts.Count == 0)
            return false;

        AgyAccountQuota? matched = null;
        foreach (var acct in snapshot.Accounts)
        {
            if (acct.Index == accountIndex)
            {
                matched = acct;
                break;
            }
        }

        if (matched is null) return false;

        // 点击已选中的当前视图不再重播冗余切换动画
        if (matched.Index == _lastViewedAgyAccountIndex && IsAgyQuotaCardVisible)
            return true;

        var shouldCrossFade = animate && IsAgyQuotaCardVisible && _agyQuotaOpacity.Current > 0.5;
        if (shouldCrossFade)
            CaptureAgyQuotaSwapSnapshot();
        else
            EndAgyQuotaSwitchTransition();

        var activeAccount = FindActiveAccount(snapshot.Accounts);
        _selectedAgyAccountIndex = activeAccount is not null && matched.Index == activeAccount.Index
            ? null
            : matched.Index;

        var prevHeight = _agyQuotaHeight;
        var effectiveNow = nowMsOverride ?? (_agyQuotaDemoActive && !_agyQuotaDemoUseLive ? _agyQuotaDemoNowMs : null);
        RebuildAgyQuotaCard(snapshot, effectiveNow);

        if (shouldCrossFade)
        {
            _agySwapOutShiftPx = AgySwitchOutShift;
            _agySwapInShiftPx = AgySwitchInShift;
            _agySwitchSwap.Configure(260, 32);
            _agySwitchActive = true;
            _agySwitchSwap.SnapTo(0);
            _agySwitchSwap.SetTarget(1);
            ApplyAgyQuotaSwitchVisuals();
        }

        if (IsAgyQuotaCardVisible)
        {
            if (Math.Abs(_agyQuotaHeight - prevHeight) > 0.5)
            {
                EnsureAgyQuotaCanvasHeight();
                ApplyState(animate: animate);
                if (!animate) ApplyVisuals();
            }
            else if (shouldCrossFade)
            {
                HookRender();
            }
            else if (!animate)
            {
                ApplyVisuals();
            }
        }

        return true;
    }

    private void CaptureAgyQuotaSwapSnapshot()
    {
        if (_agySwitchActive)
            EndAgyQuotaSwitchTransition();

        try
        {
            var dipW = AgyQuotaBody.ActualWidth > 1 ? AgyQuotaBody.ActualWidth : AgyQuotaContentWidth;
            var dipH = AgyQuotaBody.ActualHeight > 1 ? AgyQuotaBody.ActualHeight : AgyQuotaBody.DesiredSize.Height;
            if (dipW <= 1 || dipH <= 1) return;

            var dpi = VisualTreeHelper.GetDpi(this);
            var pxW = Math.Max(1, (int)Math.Ceiling(dipW * dpi.DpiScaleX));
            var pxH = Math.Max(1, (int)Math.Ceiling(dipH * dpi.DpiScaleY));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                pxW,
                pxH,
                96.0 * dpi.DpiScaleX,
                96.0 * dpi.DpiScaleY,
                PixelFormats.Pbgra32);

            rtb.Render(AgyQuotaBody);
            rtb.Freeze();

            AgyQuotaSwapSnapshot.Source = rtb;
            AgyQuotaSwapSnapshot.Visibility = Visibility.Visible;
            AgyQuotaSwapSnapshot.Opacity = 1;
            AgyQuotaSwapOutShift.Y = 0;
        }
        catch
        {
            AgyQuotaSwapSnapshot.Source = null;
            AgyQuotaSwapSnapshot.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyAgyQuotaSwitchVisuals()
    {
        var swap = Math.Clamp(_agySwitchSwap.Current, 0, 1);
        var fadeOut = Math.Clamp(1.0 - (swap * 1.55), 0, 1);
        var fadeIn = Math.Clamp((swap - 0.10) / 0.72, 0, 1);

        if (AgyQuotaSwapSnapshot.Source is not null)
        {
            AgyQuotaSwapSnapshot.Opacity = fadeOut;
            AgyQuotaSwapOutShift.Y = (1.0 - fadeOut) * -_agySwapOutShiftPx;
        }

        AgyQuotaBody.Opacity = fadeIn;
        AgyQuotaSwapInShift.Y = (1.0 - fadeIn) * _agySwapInShiftPx;
    }

    private void EndAgyQuotaSwitchTransition()
    {
        _agySwitchActive = false;
        _agySwitchSwap.SnapTo(1);
        AgyQuotaSwapSnapshot.Visibility = Visibility.Collapsed;
        AgyQuotaSwapSnapshot.Source = null;
        AgyQuotaSwapSnapshot.Opacity = 0;
        AgyQuotaSwapOutShift.Y = 0;
        AgyQuotaBody.Opacity = 1;
        AgyQuotaSwapInShift.Y = 0;
    }

    private AgyQuotaSnapshot? GetDisplayAgyQuotaSnapshot()
    {
        if (_agyQuotaDemoActive && !_agyQuotaDemoUseLive)
            return _agyQuotaDemoSnapshot;

        return _agyQuota?.CurrentSnapshot;
    }

    private void OnAgyQuotaSnapshotChanged(AgyQuotaSnapshot? snapshot)
    {
        if (_isClosed) return;

        // 静态演示模式下不让后台快照覆盖演示数据
        if (_agyQuotaDemoActive && !_agyQuotaDemoUseLive)
            return;

        if (!HasLiveAgyTasks())
            ClearInactiveAgyContext();

        // 若当前在工具栏锁定/查看 AGY 额度，平滑刷新收起胶囊的钉住活动
        if (string.Equals(_peeking, AgyQuotaProvider.ProviderKey, StringComparison.Ordinal))
        {
            RefreshPinnedAgyQuotaPeek();
        }

        // 更新右侧 AGY 模型名胶囊横幅，并同步右侧 Split 气泡（横幅 / 白色旋转小球，停稳后自动摘除渲染循环）
        var bannerApplied = UpdateAgyBannerState(snapshot, ResolveAgyRunning());
        if (!bannerApplied)
        {
            SyncAgySplitSpinnerState();
        }

        // 若任务浮层打开，立即原地刷新进度条与上下文试管（无需等 1s 定时器）
        if (_agyTasksPopoverOpen)
        {
            SyncAgyTasksPopover(forceRebuild: false);
            UpdateAgyTasksPopoverPosition(_lastAgySpinnerBubbleCenter);
        }

        // 若展开卡片可见，走指纹差分与柔和快照交叉淡化刷新，杜绝画面直接硬切覆盖
        if (IsAgyQuotaCardVisible)
        {
            RefreshVisibleAgyQuotaCard(snapshot, animate: true);
        }
    }

    /// <summary>
    /// 在展开卡片可见期间刷新快照或定时倒计时：
    /// - 整卡视觉完全未变 → 直接跳过（零重建、零闪烁、零 CPU）；
    /// - 仅右上角相对同步时间文本微变 → 原位更新文字，不晃动整卡；
    /// - 配额数值/进度条/倒计时/运行胶囊/模型消耗/底部栏有实质变化 → 先拍旧快照再重建，
    ///   经 _agySwitchSwap 柔和交叉淡化过渡（高度变化时同步走顶边锚定液态弹簧伸缩）。
    /// </summary>
    private bool RefreshVisibleAgyQuotaCard(AgyQuotaSnapshot? snapshot, long? nowMsOverride = null, bool animate = true)
    {
        if (_isClosed || !IsAgyQuotaCardVisible) return false;

        var effectiveNow = nowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (syncText, bodyFp) = ComputeAgyQuotaRenderFingerprint(snapshot, effectiveNow);

        if (_lastAgyBodyFingerprint is not null && string.Equals(bodyFp, _lastAgyBodyFingerprint, StringComparison.Ordinal))
        {
            if (!string.Equals(syncText, _lastAgySyncText, StringComparison.Ordinal))
            {
                AgyQuotaSyncText.Text = syncText;
                _lastAgySyncText = syncText;
            }
            return false;
        }

        var shouldCrossFade = animate
            && _agyQuotaOpacity.Current > 0.5
            && _lastAgyBodyFingerprint is not null;

        if (shouldCrossFade)
            CaptureAgyQuotaSwapSnapshot();
        else
            EndAgyQuotaSwitchTransition();

        var prevHeight = _agyQuotaHeight;
        RebuildAgyQuotaCard(snapshot, effectiveNow);

        var transitioned = shouldCrossFade && AgyQuotaSwapSnapshot.Source is not null;
        if (transitioned)
        {
            _agySwapOutShiftPx = AgyRefreshOutShift;
            _agySwapInShiftPx = AgyRefreshInShift;
            _agySwitchSwap.Configure(220, 29.7); // ζ≈1.0，轻柔无过冲交叉淡化
            _agySwitchActive = true;
            _agySwitchSwap.SnapTo(0);
            _agySwitchSwap.SetTarget(1);
            ApplyAgyQuotaSwitchVisuals();
        }
        else if (shouldCrossFade)
        {
            EndAgyQuotaSwitchTransition();
        }

        if (Math.Abs(_agyQuotaHeight - prevHeight) > 0.5)
        {
            EnsureAgyQuotaCanvasHeight();
            ApplyState(animate: animate);
            if (!animate) ApplyVisuals();
        }
        else if (transitioned)
        {
            HookRender();
        }
        else if (!animate)
        {
            ApplyVisuals();
        }

        return transitioned;
    }

    private (string SyncText, string BodyFingerprint) ComputeAgyQuotaRenderFingerprint(AgyQuotaSnapshot? snapshot, long nowMs)
    {
        var (activeAccount, viewedAccount, isStandby) = PeekViewedAccount(snapshot);
        var displayPools = ResolveDisplayPools(snapshot, viewedAccount, isStandby);
        var hasPools = displayPools.Count > 0;
        var showModels = !isStandby && snapshot is { TopModels.Count: > 0 };
        var syncText = BuildAgyQuotaSyncText(snapshot, viewedAccount, isStandby, hasPools, nowMs);

        var sb = new StringBuilder(512);
        sb.Append(Loc.IsZh ? "Zh|" : "En|");
        sb.Append(_lightSurface.Current > 0.5 ? "L|" : "D|");
        sb.Append(viewedAccount?.Index ?? 0).Append('|').Append(isStandby ? 'S' : 'A').Append('|');

        // 1. 顶部模型胶囊指纹
        if (snapshot is not null)
        {
            if (snapshot.Running.Count > 0)
            {
                var groups = BuildRunningBadgeGroups(snapshot);
                sb.Append("R:");
                foreach (var (poolKey, shortName, count) in groups)
                {
                    sb.Append(poolKey).Append(':').Append(shortName).Append('x').Append(count).Append(',');
                }
            }
            else if (!string.IsNullOrWhiteSpace(snapshot.ActiveModelShortName))
            {
                sb.Append("I:").Append(snapshot.ActiveModelShortName.Trim());
            }
        }
        sb.Append('|');

        // 2. 配额池卡片指纹（百分比、色调、倒计时、UTC+8 重置时刻、5h 耗尽 ETA 与对齐占位）
        if (hasPools)
        {
            sb.Append("P:");
            foreach (var pool in displayPools)
            {
                sb.Append(pool.Key).Append('=').Append(pool.DisplayName).Append('(');
                AppendWindowFingerprint(sb, pool.Window5h, nowMs);
                if (pool.FiveHourEstimatedDepletion is { } eta && eta > TimeSpan.Zero)
                    sb.Append('~').Append(AgyQuotaFormat.FormatShortDuration(eta));
                sb.Append(';');
                AppendWindowFingerprint(sb, pool.WindowWeekly, nowMs);
                sb.Append("),");
            }
        }
        else
        {
            var hasNativeData = !isStandby && (showModels || (snapshot is not null && (snapshot.Running.Count > 0 || !string.IsNullOrWhiteSpace(snapshot.ActiveModelShortName))));
            if (hasNativeData && snapshot is not null)
            {
                var (totTokens, totReqs) = SumTopModelUsage(snapshot.TopModels);
                sb.Append("N:").Append(snapshot.Running.Count).Append(':').Append(totTokens).Append(':').Append(totReqs);
            }
            else
            {
                sb.Append(isStandby ? "ES" : "E0");
            }
        }
        sb.Append('|');

        // 3. 近 7 天模型消耗指纹
        if (showModels)
        {
            sb.Append("M:");
            var count = Math.Min(AgyQuotaMaxModelRows, snapshot!.TopModels.Count);
            for (var i = 0; i < count; i++)
            {
                var m = snapshot.TopModels[i];
                var disp = string.IsNullOrWhiteSpace(m.ModelName) ? m.ShortName : m.ModelName;
                sb.Append(m.PoolKey).Append(':').Append(disp).Append(':')
                  .Append(m.IsActive ? '1' : '0').Append(':')
                  .Append(AgyQuotaFormat.FormatTokens(m.TotalTokens)).Append(':')
                  .Append(m.Requests).Append(',');
            }
        }
        sb.Append('|');

        // 4. 底部账号切换与备号摘要指纹
        if (snapshot is { Accounts.Count: >= 2 })
        {
            sb.Append("F:");
            foreach (var acct in snapshot.Accounts)
            {
                var sel = viewedAccount is not null && acct.Index == viewedAccount.Index;
                sb.Append(acct.Index).Append(':').Append(ResolveAgyAccountDisplayLabel(acct))
                  .Append(acct.IsActive ? 'L' : 'S').Append(sel ? '*' : '-').Append(',');
            }
            if (isStandby)
            {
                sb.Append("Standby");
            }
            else
            {
                var primaryStandby = SelectPrimaryStandbyAccount(snapshot.Accounts, activeAccount);
                sb.Append(FormatStandbyFooterSummary(primaryStandby, nowMs));
            }
        }

        return (syncText, sb.ToString());
    }

    private static void AppendWindowFingerprint(StringBuilder sb, AgyPoolWindow? window, long nowMs)
    {
        if (window is null)
        {
            sb.Append('-');
            return;
        }

        var isReset = IsWindowEffectivelyReset(window, nowMs);
        var fraction = isReset ? 1.0 : Math.Clamp(window.EffectiveFraction, 0.0, 1.0);
        var tone = isReset ? AgyQuotaTone.Ok : window.Tone;
        var countdown = isReset ? Loc.Island.AgyReady : AgyQuotaFormat.FormatCountdown(window.ResetTimeMs, nowMs, isReset: false);
        var resetClock = isReset ? string.Empty : AgyQuotaFormat.FormatResetTimeUtc8(window.ResetTimeMs, nowMs, isReset: false);
        sb.Append(AgyQuotaFormat.FormatPercent(fraction)).Append('/')
          .Append((int)tone).Append('/')
          .Append(countdown).Append('/')
          .Append(resetClock);
    }

    private static IReadOnlyList<AgyPoolGroup> ResolveDisplayPools(
        AgyQuotaSnapshot? snapshot,
        AgyAccountQuota? viewedAccount,
        bool isStandby) =>
        snapshot is null
            ? []
            : isStandby
                ? viewedAccount?.Pools ?? []
                : viewedAccount is { Pools.Count: > 0 }
                    ? viewedAccount.Pools
                    : snapshot.Pools;

    private static string BuildAgyQuotaSyncText(
        AgyQuotaSnapshot? snapshot,
        AgyAccountQuota? viewedAccount,
        bool isStandby,
        bool hasPools,
        long nowMs)
    {
        if (!hasPools && !isStandby)
        {
            if (snapshot is { Running.Count: > 0 })
                return Loc.Island.AgyLocalLive;

            var hasLocalUsage = snapshot is { TopModels.Count: > 0 }
                || !string.IsNullOrWhiteSpace(snapshot?.ActiveModelShortName);
            return hasLocalUsage ? Loc.Island.AgyLocal7d : Loc.Island.AgyLocalMode;
        }

        string baseSyncText;
        if (snapshot is null)
        {
            baseSyncText = Loc.Island.AgyNotSynced;
        }
        else if (isStandby || viewedAccount?.IsCachedStandby == true)
        {
            var sampleMs = viewedAccount?.LastSampleAtMs;
            baseSyncText = sampleMs is { } ts && ts > 0
                ? Loc.Island.AgyCachedAgo(AgyQuotaFormat.FormatRelativeSync(ts, nowMs))
                : Loc.Island.AgyCached;
        }
        else
        {
            var syncMs = snapshot.LastQuotaSyncMs ?? viewedAccount?.LastSampleAtMs;
            baseSyncText = AgyQuotaFormat.FormatRelativeSync(syncMs, nowMs);
        }

        return hasPools ? $"{baseSyncText} · UTC+8" : baseSyncText;
    }

    private static List<(string PoolKey, string ShortName, int Count)> BuildRunningBadgeGroups(AgyQuotaSnapshot snapshot)
    {
        var groups = new List<(string PoolKey, string ShortName, int Count)>();
        var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var conv in snapshot.Running)
        {
            var shortName = !string.IsNullOrWhiteSpace(conv.ShortName)
                ? conv.ShortName.Trim()
                : AgyQuotaFormat.ShortenModelName(conv.ModelName);
            if (string.IsNullOrWhiteSpace(shortName))
                continue;

            var poolKey = !string.IsNullOrWhiteSpace(conv.PoolKey)
                ? conv.PoolKey.Trim()
                : AgyQuotaFormat.ClassifyModelPool(conv.ModelName);

            var dedupKey = $"{poolKey}|{shortName}";
            if (indexByKey.TryGetValue(dedupKey, out var existingIdx))
            {
                var cur = groups[existingIdx];
                groups[existingIdx] = (cur.PoolKey, cur.ShortName, cur.Count + 1);
            }
            else
            {
                indexByKey[dedupKey] = groups.Count;
                groups.Add((poolKey, shortName, 1));
            }
        }

        return groups;
    }

    private (AgyAccountQuota? ActiveAccount, AgyAccountQuota? ViewedAccount, bool IsStandby) PeekViewedAccount(AgyQuotaSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.Accounts.Count == 0)
            return (null, null, false);

        var activeAccount = FindActiveAccount(snapshot.Accounts);
        AgyAccountQuota? viewedAccount = null;

        if (_selectedAgyAccountIndex is { } selectedIdx)
        {
            foreach (var acct in snapshot.Accounts)
            {
                if (acct.Index == selectedIdx)
                {
                    viewedAccount = acct;
                    break;
                }
            }
        }

        viewedAccount ??= activeAccount;
        var isStandby = viewedAccount is not null
            && activeAccount is not null
            && viewedAccount.Index != activeAccount.Index;

        return (activeAccount, viewedAccount, isStandby);
    }

    private void RefreshPinnedAgyQuotaPeek()
    {
        if (_agyQuota is null || _scheduler is null) return;

        var peek = _agyQuota.BuildPeek();
        if (peek is null) return;

        // 视觉文案、进度与色调未变化时不重复加锁 Pin，避免不必要的状态波动
        if (_activity is { } current
            && string.Equals(current.ProviderId, AgyQuotaProvider.ProviderKey, StringComparison.Ordinal)
            && current.Title == peek.Title
            && current.Subtitle == peek.Subtitle
            && current.Glyph == peek.Glyph
            && current.AccentColor == peek.AccentColor
            && Nullable.Equals(current.Progress, peek.Progress))
        {
            return;
        }

        _scheduler.Pin(AgyQuotaProvider.ProviderKey, peek);
    }

    private void PrepareAgyQuotaForExpanded()
    {
        var entering = !_agyQuotaCardShown;
        _agyQuotaCardShown = true;

        if (entering)
        {
            if (_snapshotActive) EndContentTransition();
            var effectiveNow = _agyQuotaDemoActive && !_agyQuotaDemoUseLive ? _agyQuotaDemoNowMs : null;
            RebuildAgyQuotaCard(GetDisplayAgyQuotaSnapshot(), effectiveNow);
            StartAgyQuotaTickTimer();

            if (!_agyQuotaDemoActive || _agyQuotaDemoUseLive)
            {
                _agyQuota?.RequestRefresh();
            }
        }
        else if (AgyQuotaContent.Visibility != Visibility.Visible)
        {
            AgyQuotaContent.Visibility = Visibility.Visible;
        }

        EnsureAgyQuotaCanvasHeight();
    }

    private void OnAgyQuotaCardClosing()
    {
        _agyQuotaCardShown = false;
        _selectedAgyAccountIndex = null;
        _lastAgyBodyFingerprint = null;
        _lastAgySyncText = null;
        EndAgyQuotaSwitchTransition();
        StopAgyQuotaTickTimer();
    }

    private void EnsureAgyQuotaCanvasHeight()
    {
        var canvas = Math.Max(_canvasHeight, ShelfCanvasFor(_agyQuotaHeight));
        if (canvas > _canvasHeight + 0.5)
        {
            SetCanvasHeight(canvas);
            ApplyVisuals();
        }
        else if (_toolbarOpen)
        {
            ApplyRequiredWindowHeight(ComputeRequiredWindowHeight(_canvasHeight));
        }
    }

    private void StartAgyQuotaTickTimer()
    {
        if (_renderingSuspended) return;
        _agyQuotaTickTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _agyQuotaTickTimer.Stop();
        _agyQuotaTickTimer.Tick -= OnAgyQuotaTick;
        _agyQuotaTickTimer.Tick += OnAgyQuotaTick;
        _agyQuotaTickTimer.Start();
    }

    private void StopAgyQuotaTickTimer() => _agyQuotaTickTimer?.Stop();

    private bool UpdateAgyBannerState(AgyQuotaSnapshot? snapshot, bool isRunning)
    {
        if (_isClosed) return false;

        if (!isRunning)
        {
            var hadBanner = _agyBannerActive;
            ResetAgyBannerState();
            if (hadBanner)
            {
                ApplyState(animate: true);
                return true;
            }
            return false;
        }

        var concreteGroups = new List<(string ModelName, string PoolKey, int Count)>();
        var indexByModel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (snapshot?.Running is { Count: > 0 } running)
        {
            foreach (var conv in running)
            {
                var modelName = conv.ModelName?.Trim();
                if (string.IsNullOrWhiteSpace(modelName)
                    || string.Equals(modelName, AgyUsageReader.FallbackRunningModelName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var poolKey = !string.IsNullOrWhiteSpace(conv.PoolKey)
                    ? conv.PoolKey.Trim()
                    : AgyQuotaFormat.ClassifyModelPool(modelName);

                if (indexByModel.TryGetValue(modelName, out var existingIdx))
                {
                    var cur = concreteGroups[existingIdx];
                    concreteGroups[existingIdx] = (cur.ModelName, cur.PoolKey, cur.Count + 1);
                }
                else
                {
                    indexByModel[modelName] = concreteGroups.Count;
                    concreteGroups.Add((modelName, poolKey, 1));
                }
            }
        }

        var newlyAdded = new List<(string ModelName, string PoolKey, int Count)>();
        foreach (var group in concreteGroups)
        {
            if (!_wasAgyRunningForBanner || !_knownRunningModels.Contains(group.ModelName))
            {
                newlyAdded.Add(group);
            }
        }

        _wasAgyRunningForBanner = true;
        if (concreteGroups.Count > 0)
        {
            _knownRunningModels.Clear();
            foreach (var group in concreteGroups)
            {
                _knownRunningModels.Add(group.ModelName);
            }
        }

        if (newlyAdded.Count == 0)
            return false;

        var primary = newlyAdded[0];
        var text = newlyAdded.Count == 1
            ? (primary.Count > 1 ? $"{primary.ModelName} ×{primary.Count}" : primary.ModelName)
            : $"{primary.ModelName} +{newlyAdded.Count - 1}";

        TriggerAgyBanner(text, primary.PoolKey);
        return true;
    }

    private void ResetAgyBannerState()
    {
        _knownRunningModels.Clear();
        _wasAgyRunningForBanner = false;
        _agyBannerActive = false;
        _agyBannerLastText = string.Empty;
        _agyBannerLastPoolKey = string.Empty;
        StopAgyBannerTimer();
    }

    private void TriggerAgyBanner(string text, string poolKey)
    {
        if (_renderingSuspended) return;
        text = text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text)) return;

        var alreadyVisible = _agyBannerActive
            && _agyBannerDisplayed
            && _agyBannerOpacity.Current > 0.5
            && _split.Current > 0.5;

        if (alreadyVisible
            && string.Equals(_agyBannerLastText, text, StringComparison.Ordinal)
            && string.Equals(_agyBannerLastPoolKey, poolKey, StringComparison.OrdinalIgnoreCase))
        {
            StartAgyBannerTimer();
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var newBubbleWidth = MeasureAgyBannerBubbleWidth(text, dpi > 0 ? dpi : 1.0);

        if (alreadyVisible)
        {
            CaptureAgyBannerSwapSnapshot();
            var oldHostW = Math.Max(_agyBannerBubbleWidth, AgySplitBannerHost.ActualWidth);
            _agyBannerLastText = text;
            _agyBannerLastPoolKey = poolKey;
            _agyBannerBubbleWidth = newBubbleWidth;
            _agyBannerSwapHostWidth = Math.Max(oldHostW, newBubbleWidth);
            AgySplitBannerHost.Width = _agyBannerSwapHostWidth;
            AgySplitBannerDot.Background = GetAgyQuotaPoolDotBrush(poolKey);
            AgySplitBannerText.Text = text;

            if (AgySplitBannerSwapSnapshot.Source is not null)
            {
                _agyBannerSwapActive = true;
                _agyBannerSwap.SnapTo(0);
                _agyBannerSwap.SetTarget(1);
                ApplyAgyBannerSwapVisuals();
            }
            else
            {
                EndAgyBannerSwapTransition();
            }
        }
        else
        {
            EndAgyBannerSwapTransition();
            _agyBannerLastText = text;
            _agyBannerLastPoolKey = poolKey;
            _agyBannerBubbleWidth = newBubbleWidth;
            AgySplitBannerHost.Width = _agyBannerBubbleWidth;
            AgySplitBannerDot.Background = GetAgyQuotaPoolDotBrush(poolKey);
            AgySplitBannerText.Text = text;
        }

        _agyBannerActive = true;
        StartAgyBannerTimer();
        ApplyState(animate: true);
    }

    private void CaptureAgyBannerSwapSnapshot()
    {
        if (_agyBannerSwapActive)
            EndAgyBannerSwapTransition();

        try
        {
            if (AgySplitBannerPanel.ActualWidth <= 1 || AgySplitBannerPanel.ActualHeight <= 1)
            {
                AgySplitBannerPanel.Measure(new Size(double.PositiveInfinity, SplitDotSize));
                var desiredW = Math.Max(1.0, AgySplitBannerPanel.DesiredSize.Width);
                var desiredH = Math.Max(1.0, AgySplitBannerPanel.DesiredSize.Height);
                AgySplitBannerPanel.Arrange(new Rect(0, 0, desiredW, desiredH));
            }

            var dipW = AgySplitBannerPanel.ActualWidth > 1
                ? AgySplitBannerPanel.ActualWidth
                : Math.Max(1.0, AgySplitBannerPanel.DesiredSize.Width);
            var dipH = AgySplitBannerPanel.ActualHeight > 1
                ? AgySplitBannerPanel.ActualHeight
                : Math.Max(1.0, Math.Min(SplitDotSize, AgySplitBannerPanel.DesiredSize.Height));
            if (dipW <= 1 || dipH <= 1) return;

            var dpi = VisualTreeHelper.GetDpi(this);
            var pxW = Math.Max(1, (int)Math.Ceiling(dipW * dpi.DpiScaleX));
            var pxH = Math.Max(1, (int)Math.Ceiling(dipH * dpi.DpiScaleY));
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                pxW,
                pxH,
                96.0 * dpi.DpiScaleX,
                96.0 * dpi.DpiScaleY,
                PixelFormats.Pbgra32);
            rtb.Render(AgySplitBannerPanel);
            rtb.Freeze();

            AgySplitBannerSwapSnapshot.Source = rtb;
            AgySplitBannerSwapSnapshot.Visibility = Visibility.Visible;
            AgySplitBannerSwapSnapshot.Opacity = 1;
            AgySplitBannerSwapOutShift.Y = 0;
        }
        catch
        {
            AgySplitBannerSwapSnapshot.Source = null;
            AgySplitBannerSwapSnapshot.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyAgyBannerSwapVisuals()
    {
        var swap = Math.Clamp(_agyBannerSwap.Current, 0, 1);
        var fadeOut = Math.Clamp(1.0 - (swap * 1.6), 0, 1);
        var fadeIn = Math.Clamp((swap - 0.12) / 0.72, 0, 1);

        if (AgySplitBannerSwapSnapshot.Source is not null)
        {
            AgySplitBannerSwapSnapshot.Opacity = fadeOut;
            AgySplitBannerSwapOutShift.Y = (1.0 - fadeOut) * -AgyBannerSwapShiftPx;
        }

        AgySplitBannerPanel.Opacity = fadeIn;
        AgySplitBannerSwapInShift.Y = (1.0 - fadeIn) * AgyBannerSwapShiftPx;
    }

    private void EndAgyBannerSwapTransition()
    {
        _agyBannerSwapActive = false;
        _agyBannerSwapHostWidth = 0;
        _agyBannerSwap.SnapTo(1);
        AgySplitBannerSwapSnapshot.Visibility = Visibility.Collapsed;
        AgySplitBannerSwapSnapshot.Source = null;
        AgySplitBannerSwapSnapshot.Opacity = 0;
        AgySplitBannerSwapOutShift.Y = 0;
        AgySplitBannerPanel.Opacity = 1;
        AgySplitBannerSwapInShift.Y = 0;
        if (_agyBannerBubbleWidth >= SplitDotSize)
            AgySplitBannerHost.Width = _agyBannerBubbleWidth;
    }

    private static double MeasureAgyBannerBubbleWidth(string text, double pixelsPerDip)
    {
        var textW = Math.Min(
            AgyBannerMaxTextWidth,
            MeasureText(text, AgyBannerFontSize, FontWeights.Medium, pixelsPerDip));
        return Math.Clamp(Math.Ceiling(10 + 6.5 + 6 + textW + 11), AgyBannerMinWidth, AgyBannerMaxWidth);
    }

    private void StartAgyBannerTimer()
    {
        _agyBannerTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AgyBannerDurationMs) };
        _agyBannerTimer.Stop();
        _agyBannerTimer.Tick -= OnAgyBannerTimeout;
        _agyBannerTimer.Tick += OnAgyBannerTimeout;
        _agyBannerTimer.Start();
    }

    private void StopAgyBannerTimer() => _agyBannerTimer?.Stop();

    private void OnAgyBannerTimeout(object? sender, EventArgs e)
    {
        StopAgyBannerTimer();
        if (_isClosed || !_agyBannerActive) return;

        _agyBannerActive = false;
        ApplyState(animate: true);
    }

    private void OnAgyQuotaTick(object? sender, EventArgs e)
    {
        if (_isClosed || !IsAgyQuotaCardVisible)
        {
            StopAgyQuotaTickTimer();
            return;
        }

        // 静态演示模式保持冻结，不冲掉演示倒计时
        if (_agyQuotaDemoActive && !_agyQuotaDemoUseLive)
            return;

        RefreshVisibleAgyQuotaCard(GetDisplayAgyQuotaSnapshot(), animate: true);
    }

    private void MaybeCollapseAgyQuotaContent()
    {
        if (IsAgyQuotaCardVisible) return;
        if (!_height.IsAtRest) return;
        if (!_agyQuotaOpacity.IsAtRest || _agyQuotaOpacity.Current > 0.004) return;

        if (AgyQuotaContent.Visibility == Visibility.Visible)
            AgyQuotaContent.Visibility = Visibility.Collapsed;
    }

    private void EnsureAgyQuotaFooterWired()
    {
        if (_agyQuotaFooterWired) return;
        _agyQuotaFooterWired = true;

        // 吞掉分段控制条槽体上的点击，防止点到两颗按钮间的 2px 缝隙时冒泡把卡片收起
        AgyQuotaAccountTrack.MouseLeftButtonDown += (_, e) => e.Handled = true;
        AgyQuotaAccountTrack.MouseLeftButtonUp += (_, e) => e.Handled = true;
    }

    private void ApplyAgyQuotaTheme(bool rebuildIfVisible = false)
    {
        var light = _lightSurface.Current > 0.5;
        AgyQuotaTitleText.Foreground = ThemeExpandedPrimaryBrush;
        AgyQuotaSyncText.Foreground = ThemeMutedBrush;
        AgyQuotaEmptyPanel.Background = light ? LightAgyCardSurfaceBrush : AgyCardSurfaceBrush;
        AgyQuotaEmptyText.Foreground = ThemeMutedBrush;
        AgyQuotaModelsTitle.Foreground = light ? LightAgyMutedBrush : AgyMutedBrush;
        AgyQuotaFooter.BorderBrush = light ? LightAgyFooterBorderBrush : DarkAgyFooterBorderBrush;
        AgyQuotaAccountTrack.Background = light ? LightAgyTrackOuterBgBrush : DarkAgyTrackOuterBgBrush;
        AgyQuotaAccountTrack.BorderBrush = light ? LightAgyTrackOuterBorderBrush : DarkAgyTrackOuterBorderBrush;
        AgyQuotaFooterSummary.Foreground = ThemeMutedBrush;
        AgySplitBannerText.Foreground = ThemeCompactPrimaryBrush;

        if (!string.IsNullOrEmpty(_agyBannerLastPoolKey))
            AgySplitBannerDot.Background = GetAgyQuotaPoolDotBrush(_agyBannerLastPoolKey);

        ApplyAgyTasksPopoverTheme();
        ApplyAgyContextAlertTheme();

        if (rebuildIfVisible && IsAgyQuotaCardVisible)
        {
            _lastAgyBodyFingerprint = null;
            var effectiveNow = _agyQuotaDemoActive && !_agyQuotaDemoUseLive ? _agyQuotaDemoNowMs : null;
            RebuildAgyQuotaCard(GetDisplayAgyQuotaSnapshot(), effectiveNow);
        }
    }

    private string ResolveAgyAccountDisplayLabel(AgyAccountQuota account)
    {
        if (_agyQuota is { } provider)
            return provider.ResolveAccountLabel(account);

        var clean = AgyQuotaProvider.SanitizeAlias(account.Alias);
        return !string.IsNullOrEmpty(clean) ? clean : Loc.Island.AgyAccountShort(account.Index);
    }

    private void RebuildAgyQuotaCard(AgyQuotaSnapshot? snapshot, long? nowMsOverride = null)
    {
        EnsureAgyQuotaFooterWired();
        ApplyAgyQuotaTheme(rebuildIfVisible: false);

        if (AgyQuotaContent.Visibility != Visibility.Visible)
            AgyQuotaContent.Visibility = Visibility.Visible;

        var nowMs = nowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (activeAccount, viewedAccount, isStandby) = ResolveViewedAccount(snapshot);
        _lastViewedAgyAccountIndex = viewedAccount?.Index ?? 0;

        // 顶部多模型运行胶囊栏（运行时按模型合并 ×N，空闲回落单枚低对比胶囊）
        var hasBadges = RebuildAgyQuotaActiveBadges(snapshot);
        AgyQuotaHeaderRow.Margin = hasBadges ? new Thickness(0, 0, 0, 0) : new Thickness(0, 0, 0, 8);

        var displayPools = ResolveDisplayPools(snapshot, viewedAccount, isStandby);
        var hasPools = displayPools.Count > 0;
        var showModels = !isStandby && snapshot is { TopModels.Count: > 0 };

        AgyQuotaTitleText.Text = (hasPools || isStandby) ? Loc.Island.AgyTitle : Loc.Island.AgyNativeTitle;
        AgyQuotaModelsTitle.Text = Loc.Island.AgyModelUsage7d;

        // 顶部右侧同步新鲜度 / 备号缓存时间（展示配额池时附加显式 UTC+8 时区标识）
        AgyQuotaSyncText.Text = BuildAgyQuotaSyncText(snapshot, viewedAccount, isStandby, hasPools, nowMs);

        AgyQuotaPoolGrid.Children.Clear();
        AgyQuotaModelRows.Children.Clear();

        if (!hasPools && !showModels && !hasBadges)
        {
            AgyQuotaPoolGrid.Visibility = Visibility.Collapsed;
            AgyQuotaModelsSection.Visibility = Visibility.Collapsed;
            AgyQuotaEmptyPanel.Padding = new Thickness(16, 20, 16, 20);
            AgyQuotaEmptyText.Text = isStandby
                ? Loc.Island.AgyStandbyNoCache
                : Loc.Island.AgyNoActivityYet;
            AgyQuotaEmptyPanel.Visibility = Visibility.Visible;
        }
        else
        {
            if (hasPools)
            {
                AgyQuotaEmptyPanel.Visibility = Visibility.Collapsed;

                var reserve5hResetRow = false;
                var reserve5hEtaRow = false;
                var reserveWeeklyResetRow = false;
                foreach (var pool in displayPools)
                {
                    if (!reserve5hResetRow && pool.Window5h is { } w5
                        && !string.IsNullOrEmpty(AgyQuotaFormat.FormatResetTimeUtc8(w5.ResetTimeMs, nowMs, IsWindowEffectivelyReset(w5, nowMs))))
                    {
                        reserve5hResetRow = true;
                    }
                    if (!reserve5hEtaRow && pool.FiveHourEstimatedDepletion is { } eta && eta > TimeSpan.Zero
                        && (pool.Window5h is null || !IsWindowEffectivelyReset(pool.Window5h, nowMs)))
                    {
                        reserve5hEtaRow = true;
                    }
                    if (!reserveWeeklyResetRow && pool.WindowWeekly is { } ww
                        && !string.IsNullOrEmpty(AgyQuotaFormat.FormatResetTimeUtc8(ww.ResetTimeMs, nowMs, IsWindowEffectivelyReset(ww, nowMs))))
                    {
                        reserveWeeklyResetRow = true;
                    }
                }

                var cols = displayPools.Count <= 1 ? 1 : displayPools.Count == 2 ? 2 : 3;
                AgyQuotaPoolGrid.Columns = cols;
                AgyQuotaPoolGrid.Rows = (displayPools.Count + cols - 1) / cols;

                foreach (var pool in displayPools)
                {
                    AgyQuotaPoolGrid.Children.Add(BuildAgyQuotaPoolCard(pool, nowMs, reserve5hResetRow, reserve5hEtaRow, reserveWeeklyResetRow));
                }

                AgyQuotaPoolGrid.Visibility = Visibility.Visible;
            }
            else if (isStandby)
            {
                AgyQuotaPoolGrid.Visibility = Visibility.Collapsed;
                AgyQuotaEmptyPanel.Padding = new Thickness(12, 10, 12, 10);
                AgyQuotaEmptyText.Text = Loc.Island.AgyStandbyNoCache;
                AgyQuotaEmptyPanel.Visibility = Visibility.Visible;
            }
            else if (snapshot is not null)
            {
                // 纯 Antigravity 本体模式：不展示任何“等待插件”提示条，改用三栏本地实时活动与 7 天用量概览卡
                AgyQuotaEmptyPanel.Visibility = Visibility.Collapsed;
                AgyQuotaPoolGrid.Columns = 1;
                AgyQuotaPoolGrid.Rows = 1;
                AgyQuotaPoolGrid.Children.Add(BuildAgyNativeSummaryCard(snapshot));
                AgyQuotaPoolGrid.Visibility = Visibility.Visible;
            }
            else
            {
                AgyQuotaPoolGrid.Visibility = Visibility.Collapsed;
                AgyQuotaEmptyPanel.Visibility = Visibility.Collapsed;
            }

            if (showModels)
            {
                var count = Math.Min(AgyQuotaMaxModelRows, snapshot!.TopModels.Count);
                for (var i = 0; i < count; i++)
                {
                    AgyQuotaModelRows.Children.Add(BuildAgyQuotaModelRow(snapshot.TopModels[i]));
                }

                AgyQuotaModelsSection.Visibility = Visibility.Visible;
            }
            else
            {
                AgyQuotaModelsSection.Visibility = Visibility.Collapsed;
            }
        }

        // 底部多账号视图切换栏（Accounts.Count >= 2 时显示）
        var hasFooter = RebuildAgyQuotaFooter(snapshot, activeAccount, viewedAccount, isStandby, nowMs);

        // 先强制失效布局缓存再实测，确保多行胶囊换行、池卡片与底部栏变化都被完整计入高度，杜绝底边裁切
        AgyQuotaActiveBadge.InvalidateMeasure();
        AgyQuotaPoolGrid.InvalidateMeasure();
        AgyQuotaModelsSection.InvalidateMeasure();
        AgyQuotaFooter.InvalidateMeasure();
        AgyQuotaBody.InvalidateMeasure();
        AgyQuotaBody.Measure(new Size(AgyQuotaContentWidth, double.PositiveInfinity));
        var measured = AgyQuotaBody.DesiredSize.Height;

        if (measured <= 0)
        {
            var modelCount = showModels ? Math.Min(AgyQuotaMaxModelRows, snapshot!.TopModels.Count) : 0;
            measured = 30
                + (hasBadges ? 28 : 0)
                + (hasPools ? 118 : showModels ? 36 : 64)
                + (modelCount > 0 ? 26 + (modelCount * 20) : 0)
                + (hasFooter ? 36 : 0);
        }

        _agyQuotaHeight = Math.Clamp(Math.Ceiling(measured) + (2 * AgyQuotaPadV), AgyQuotaMinHeight, AgyQuotaMaxHeight);
        var (renderedSync, renderedBodyFp) = ComputeAgyQuotaRenderFingerprint(snapshot, nowMs);
        _lastAgySyncText = renderedSync;
        _lastAgyBodyFingerprint = renderedBodyFp;
    }

    private static (long TotalTokens, int TotalRequests) SumTopModelUsage(IReadOnlyList<AgyModelUsage> models)
    {
        long totalTokens = 0;
        int totalRequests = 0;
        for (var i = 0; i < models.Count; i++)
        {
            totalTokens += Math.Max(0L, models[i].TotalTokens);
            totalRequests += Math.Max(0, models[i].Requests);
        }
        return (totalTokens, totalRequests);
    }

    /// <summary>
    /// 纯 Antigravity 本体模式下（无第三方配额缓存）的三栏本地活动与 7 天用量摘要卡片。
    /// 深浅双主题自适应，全部使用等宽数字与冻结画刷，零运行期额外开销。
    /// </summary>
    private Border BuildAgyNativeSummaryCard(AgyQuotaSnapshot snapshot)
    {
        var uiFont = ResolveUiFont();
        var light = _lightSurface.Current > 0.5;
        var cardBg = light ? LightAgyCardSurfaceBrush : AgyCardSurfaceBrush;
        var labelBrush = light ? LightAgyResetLabelBrush : AgyResetLabelBrush;
        var valueBrush = light ? LightAgyPoolTitleBrush : AgyPoolTitleBrush;
        var okBrush = light ? LightAgyToneOkBrush : AgyToneOkBrush;
        var dividerBrush = light ? LightAgyFooterBorderBrush : DarkAgyFooterBorderBrush;

        var (totalTokens, totalRequests) = SumTopModelUsage(snapshot.TopModels);
        var isRunning = snapshot.Running.Count > 0;
        var statusText = isRunning ? Loc.Island.AgyRunningCount(snapshot.Running.Count) : Loc.Island.AgyIdle;
        var tokensText = totalTokens > 0 ? AgyQuotaFormat.FormatTokens(totalTokens) : "0";
        var reqsText = totalRequests.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        UIElement BuildMetricCell(string label, string value, Brush valBrush, bool withLiveDot, HorizontalAlignment align)
        {
            var stack = new StackPanel
            {
                HorizontalAlignment = align,
                VerticalAlignment = VerticalAlignment.Center,
            };

            stack.Children.Add(new TextBlock
            {
                Text = label,
                FontFamily = uiFont,
                FontSize = 10.5,
                Foreground = labelBrush,
                HorizontalAlignment = align,
                Margin = new Thickness(0, 0, 0, 3),
            });

            var valRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = align,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (withLiveDot)
            {
                valRow.Children.Add(new Border
                {
                    Width = 6,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    Background = okBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 5.5, 0),
                });
            }

            var valText = new TextBlock
            {
                Text = value,
                FontFamily = uiFont,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = valBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Typography.SetNumeralAlignment(valText, FontNumeralAlignment.Tabular);
            valRow.Children.Add(valText);

            stack.Children.Add(valRow);
            return stack;
        }

        Border BuildDivider() => new()
        {
            Width = 1,
            Height = 24,
            Background = dividerBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 10, 0),
        };

        var c0 = BuildMetricCell(Loc.Island.AgyMetricStatus, statusText, isRunning ? okBrush : valueBrush, isRunning, HorizontalAlignment.Left);
        var d1 = BuildDivider();
        var c1 = BuildMetricCell(Loc.Island.AgyMetricTokens7d, tokensText, valueBrush, false, HorizontalAlignment.Center);
        var d2 = BuildDivider();
        var c2 = BuildMetricCell(Loc.Island.AgyMetricRequests7d, reqsText, valueBrush, false, HorizontalAlignment.Right);

        Grid.SetColumn(c0, 0);
        Grid.SetColumn(d1, 1);
        Grid.SetColumn(c1, 2);
        Grid.SetColumn(d2, 3);
        Grid.SetColumn(c2, 4);

        grid.Children.Add(c0);
        grid.Children.Add(d1);
        grid.Children.Add(c1);
        grid.Children.Add(d2);
        grid.Children.Add(c2);

        return new Border
        {
            Background = cardBg,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(13, 10, 13, 10),
            Margin = new Thickness(4, 2, 4, 2),
            Child = grid,
        };
    }

    private bool RebuildAgyQuotaActiveBadges(AgyQuotaSnapshot? snapshot)
    {
        AgyQuotaActiveBadge.Children.Clear();

        if (snapshot is null)
        {
            AgyQuotaActiveBadge.Visibility = Visibility.Collapsed;
            return false;
        }

        var uiFont = ResolveUiFont();

        if (snapshot.Running.Count > 0)
        {
            var groups = BuildRunningBadgeGroups(snapshot);
            if (groups.Count > 0)
            {
                foreach (var (poolKey, shortName, count) in groups)
                {
                    var label = count > 1 ? $"{shortName} ×{count}" : shortName;
                    AgyQuotaActiveBadge.Children.Add(BuildAgyQuotaRunningCapsule(uiFont, poolKey, label));
                }

                AgyQuotaActiveBadge.Visibility = Visibility.Visible;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(snapshot.ActiveModelShortName))
        {
            AgyQuotaActiveBadge.Children.Add(BuildAgyQuotaIdleCapsule(uiFont, snapshot.ActiveModelShortName.Trim()));
            AgyQuotaActiveBadge.Visibility = Visibility.Visible;
            return true;
        }

        AgyQuotaActiveBadge.Visibility = Visibility.Collapsed;
        return false;
    }

    private Border BuildAgyQuotaRunningCapsule(FontFamily uiFont, string poolKey, string label)
    {
        var light = _lightSurface.Current > 0.5;
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = GetAgyQuotaPoolDotBrush(poolKey),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5.5, 0),
        };
        Grid.SetColumn(dot, 0);
        content.Children.Add(dot);

        var text = new TextBlock
        {
            Text = label,
            FontFamily = uiFont,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = light ? LightAgyRunningCapsuleFgBrush : AgyRunningCapsuleFgBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        Grid.SetColumn(text, 1);
        content.Children.Add(text);

        return new Border
        {
            Background = light ? LightAgyRunningCapsuleBgBrush : AgyRunningCapsuleBgBrush,
            BorderBrush = light ? LightAgyRunningCapsuleBorderBrush : AgyRunningCapsuleBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 2, 8, 2.5),
            Margin = new Thickness(0, 0, 6, 6),
            MaxWidth = AgyQuotaContentWidth - 6,
            Child = content,
        };
    }

    private Border BuildAgyQuotaIdleCapsule(FontFamily uiFont, string shortName)
    {
        var light = _lightSurface.Current > 0.5;
        var text = new TextBlock
        {
            Text = shortName,
            FontFamily = uiFont,
            FontSize = 11,
            Foreground = light ? LightAgyIdleCapsuleFgBrush : AgyIdleCapsuleFgBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);

        return new Border
        {
            Background = light ? LightAgyIdleCapsuleBgBrush : AgyIdleCapsuleBgBrush,
            BorderBrush = light ? LightAgyIdleCapsuleBorderBrush : AgyIdleCapsuleBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 2, 7, 2.5),
            Margin = new Thickness(0, 0, 6, 6),
            MaxWidth = AgyQuotaContentWidth - 6,
            Child = text,
        };
    }

    private bool RebuildAgyQuotaFooter(
        AgyQuotaSnapshot? snapshot,
        AgyAccountQuota? activeAccount,
        AgyAccountQuota? viewedAccount,
        bool isStandby,
        long nowMs)
    {
        AgyQuotaAccountSegments.Children.Clear();

        if (snapshot is null || snapshot.Accounts.Count < 2)
        {
            AgyQuotaFooterSummary.Text = string.Empty;
            AgyQuotaFooter.Visibility = Visibility.Collapsed;
            return false;
        }

        var uiFont = ResolveUiFont();
        foreach (var acct in snapshot.Accounts)
        {
            var isSelected = viewedAccount is not null && acct.Index == viewedAccount.Index;
            AgyQuotaAccountSegments.Children.Add(BuildAgyQuotaAccountSegment(uiFont, acct, isSelected));
        }

        Typography.SetNumeralAlignment(AgyQuotaFooterSummary, FontNumeralAlignment.Tabular);

        if (isStandby)
        {
            AgyQuotaFooterSummary.Text = Loc.Island.AgyStandbyFooterNotice;
        }
        else
        {
            var primaryStandby = SelectPrimaryStandbyAccount(snapshot.Accounts, activeAccount);
            AgyQuotaFooterSummary.Text = FormatStandbyFooterSummary(primaryStandby, nowMs);
        }

        AgyQuotaFooter.Visibility = Visibility.Visible;
        return true;
    }

    private Border BuildAgyQuotaAccountSegment(FontFamily uiFont, AgyAccountQuota account, bool isSelected)
    {
        var light = _lightSurface.Current > 0.5;
        var selectedBg = light ? LightAgySegmentSelectedBgBrush : AgySegmentSelectedBgBrush;
        var selectedBorder = light ? LightAgySegmentSelectedBorderBrush : AgySegmentSelectedBorderBrush;
        var selectedFg = light ? LightAgySegmentSelectedFgBrush : AgySegmentSelectedFgBrush;
        var unselectedFg = light ? LightAgySegmentUnselectedFgBrush : AgySegmentUnselectedFgBrush;
        var hoverBg = light ? LightAgySegmentHoverBgBrush : AgySegmentHoverBgBrush;

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (account.IsActive)
        {
            content.Children.Add(new Border
            {
                Width = 4.5,
                Height = 4.5,
                CornerRadius = new CornerRadius(2.25),
                Background = light ? LightAgyToneOkBrush : AgyAccountLiveDotBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4.5, 0),
            });
        }

        var labelText = new TextBlock
        {
            Text = ResolveAgyAccountDisplayLabel(account),
            FontFamily = uiFont,
            FontSize = 10.5,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = isSelected ? selectedFg : unselectedFg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(labelText, FontNumeralAlignment.Tabular);
        content.Children.Add(labelText);

        var segment = new Border
        {
            Background = isSelected ? selectedBg : Brushes.Transparent,
            BorderBrush = isSelected ? selectedBorder : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            Cursor = Cursors.Hand,
            Child = content,
        };

        if (!isSelected)
        {
            segment.MouseEnter += (_, _) => segment.Background = hoverBg;
            segment.MouseLeave += (_, _) => segment.Background = Brushes.Transparent;
        }

        var targetIndex = account.Index;
        segment.MouseLeftButtonDown += (_, e) => e.Handled = true;
        segment.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SelectAgyQuotaAccount(targetIndex);
        };

        return segment;
    }

    private (AgyAccountQuota? ActiveAccount, AgyAccountQuota? ViewedAccount, bool IsStandby) ResolveViewedAccount(AgyQuotaSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.Accounts.Count == 0)
        {
            _selectedAgyAccountIndex = null;
            return (null, null, false);
        }

        var activeAccount = FindActiveAccount(snapshot.Accounts);
        AgyAccountQuota? viewedAccount = null;

        if (_selectedAgyAccountIndex is { } selectedIdx)
        {
            foreach (var acct in snapshot.Accounts)
            {
                if (acct.Index == selectedIdx)
                {
                    viewedAccount = acct;
                    break;
                }
            }
        }

        if (viewedAccount is null)
        {
            viewedAccount = activeAccount;
            _selectedAgyAccountIndex = null;
        }

        var isStandby = viewedAccount is not null
            && activeAccount is not null
            && viewedAccount.Index != activeAccount.Index;

        return (activeAccount, viewedAccount, isStandby);
    }

    private static AgyAccountQuota? FindActiveAccount(IReadOnlyList<AgyAccountQuota> accounts)
    {
        if (accounts.Count == 0) return null;

        foreach (var acct in accounts)
        {
            if (acct.IsActive) return acct;
        }

        return accounts[0];
    }

    private static AgyAccountQuota? SelectPrimaryStandbyAccount(
        IReadOnlyList<AgyAccountQuota> accounts,
        AgyAccountQuota? activeAccount)
    {
        AgyAccountQuota? best = null;
        var bestSample = long.MinValue;

        foreach (var acct in accounts)
        {
            if (activeAccount is not null && acct.Index == activeAccount.Index)
                continue;
            if (acct.IsActive)
                continue;

            var sample = acct.LastSampleAtMs ?? long.MinValue;
            if (best is null || sample > bestSample)
            {
                best = acct;
                bestSample = sample;
            }
        }

        return best;
    }

    private static string FormatStandbyFooterSummary(AgyAccountQuota? standby, long nowMs)
    {
        if (standby is null || standby.Pools.Count == 0)
            return Loc.Island.AgyAltNoCache;

        var status5h = SummarizeStandbyWindowKind(standby.Pools, isWeekly: false, nowMs);
        var status7d = SummarizeStandbyWindowKind(standby.Pools, isWeekly: true, nowMs);

        if (status5h is not null && status7d is not null)
            return Loc.Island.AgyAltSummary5h7d(status5h, status7d);
        if (status5h is not null)
            return Loc.Island.AgyAltSummary5h(status5h);
        if (status7d is not null)
            return Loc.Island.AgyAltSummary7d(status7d);

        return Loc.Island.AgyAltNoCache;
    }

    private static string? SummarizeStandbyWindowKind(IReadOnlyList<AgyPoolGroup> pools, bool isWeekly, long nowMs)
    {
        var count = 0;
        var resetCount = 0;
        var fullCount = 0;

        AgyPoolWindow? tightest = null;
        var tightestFraction = double.PositiveInfinity;
        var tightestReset = long.MaxValue;

        foreach (var pool in pools)
        {
            var w = isWeekly ? pool.WindowWeekly : pool.Window5h;
            if (w is null) continue;

            count++;
            var isReset = IsWindowEffectivelyReset(w, nowMs);
            var eff = isReset ? 1.0 : Math.Clamp(w.EffectiveFraction, 0.0, 1.0);
            if (isReset) resetCount++;
            if (eff >= 0.999) fullCount++;

            var resetOrder = w.ResetTimeMs is { } rt && rt > nowMs ? rt : long.MaxValue;
            if (tightest is null
                || eff < tightestFraction - 1e-6
                || (Math.Abs(eff - tightestFraction) <= 1e-6 && resetOrder < tightestReset))
            {
                tightest = w;
                tightestFraction = eff;
                tightestReset = resetOrder;
            }
        }

        if (count == 0 || tightest is null) return null;

        if (resetCount == count || (resetCount > 0 && fullCount == count))
            return Loc.Island.AgyReady;

        var countdown = AgyQuotaFormat.FormatCountdownWithResetUtc8(tightest.ResetTimeMs, nowMs, isReset: false);
        var pct = AgyQuotaFormat.FormatCompactPercent(tightestFraction);

        if (isWeekly)
        {
            return !string.IsNullOrEmpty(countdown) ? countdown : pct;
        }

        if (tightestFraction >= 0.999)
            return "100%";

        return !string.IsNullOrEmpty(countdown) ? $"{pct} {countdown}" : pct;
    }

    private static bool IsWindowEffectivelyReset(AgyPoolWindow window, long nowMs) =>
        window.IsReset
        || (window.ResetTimeMs is { } rt && rt > 0 && rt <= nowMs && window.LastSampleAtMs < rt);

    private Border BuildAgyQuotaPoolCard(
        AgyPoolGroup pool,
        long nowMs,
        bool reserve5hResetRow,
        bool reserve5hEtaRow,
        bool reserveWeeklyResetRow)
    {
        var uiFont = ResolveUiFont();
        var light = _lightSurface.Current > 0.5;

        var stack = new StackPanel();

        // 顶部池名行：6px 指示圆点 + 池显示名
        var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = GetAgyQuotaPoolDotBrush(pool.Key),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        Grid.SetColumn(dot, 0);
        header.Children.Add(dot);

        var title = new TextBlock
        {
            Text = pool.DisplayName,
            FontFamily = uiFont,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = light ? LightAgyPoolTitleBrush : AgyPoolTitleBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 1);
        header.Children.Add(title);

        stack.Children.Add(header);
        stack.Children.Add(BuildAgyQuotaWindowRow(
            "5h",
            pool.Window5h,
            nowMs,
            isLast: false,
            reserveResetRow: reserve5hResetRow,
            drainEta: pool.FiveHourEstimatedDepletion,
            reserveEtaRow: reserve5hEtaRow));
        stack.Children.Add(BuildAgyQuotaWindowRow(
            "7d",
            pool.WindowWeekly,
            nowMs,
            isLast: true,
            reserveResetRow: reserveWeeklyResetRow,
            drainEta: null,
            reserveEtaRow: false));

        return new Border
        {
            Background = light ? LightAgyCardSurfaceBrush : AgyCardSurfaceBrush,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(4, 0, 4, 0),
            Child = stack,
        };
    }

    private UIElement BuildAgyQuotaWindowRow(
        string label,
        AgyPoolWindow? window,
        long nowMs,
        bool isLast,
        bool reserveResetRow,
        TimeSpan? drainEta,
        bool reserveEtaRow)
    {
        var uiFont = ResolveUiFont();
        var light = _lightSurface.Current > 0.5;
        var container = new StackPanel
        {
            Margin = new Thickness(0, 0, 0, isLast ? 0 : 7),
        };

        var isReset = window is not null && IsWindowEffectivelyReset(window, nowMs);
        var fraction = window is null ? 0.0 : (isReset ? 1.0 : Math.Clamp(window.EffectiveFraction, 0.0, 1.0));
        var tone = window is null ? AgyQuotaTone.Unknown : (isReset ? AgyQuotaTone.Ok : window.Tone);
        var toneBrush = GetAgyQuotaToneBrush(tone);

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 17 });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelText = new TextBlock
        {
            Text = label,
            FontFamily = uiFont,
            FontSize = 11,
            Foreground = light ? LightAgyWindowLabelBrush : AgyWindowLabelBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(labelText, 0);
        topRow.Children.Add(labelText);

        var pctText = new TextBlock
        {
            Text = window is null ? "—" : AgyQuotaFormat.FormatPercent(fraction),
            FontFamily = uiFont,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = toneBrush,
            Margin = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(pctText, FontNumeralAlignment.Tabular);
        Grid.SetColumn(pctText, 1);
        topRow.Children.Add(pctText);

        var countdownStr = window is null
            ? string.Empty
            : isReset
                ? Loc.Island.AgyReady
                : AgyQuotaFormat.FormatCountdown(window.ResetTimeMs, nowMs, isReset: false);

        var countdownText = new TextBlock
        {
            Text = countdownStr,
            FontFamily = uiFont,
            FontSize = 10.5,
            Foreground = isReset
                ? (light ? LightAgyReadyBrush : AgyReadyBrush)
                : (light ? LightAgyMutedBrush : AgyMutedBrush),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Typography.SetNumeralAlignment(countdownText, FontNumeralAlignment.Tabular);
        Grid.SetColumn(countdownText, 2);
        topRow.Children.Add(countdownText);

        container.Children.Add(topRow);

        // 3px 细圆角进度条：用双 Star 列按比例分配宽度，首帧布局即精确就位，不依赖 ActualWidth
        var trackGrid = new Grid();
        var clamped = Math.Clamp(fraction, 0.0, 1.0);
        trackGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(clamped, GridUnitType.Star) });
        trackGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0 - clamped, GridUnitType.Star) });

        if (window is not null && clamped > 0.0001)
        {
            var fill = new Border
            {
                CornerRadius = new CornerRadius(1.5),
                Background = toneBrush,
            };
            Grid.SetColumn(fill, 0);
            trackGrid.Children.Add(fill);
        }

        var track = new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = light ? LightAgyTrackBrush : AgyTrackBrush,
            Margin = new Thickness(0, 3, 0, 0),
            ClipToBounds = true,
            Child = trackGrid,
        };
        container.Children.Add(track);

        var resetClockStr = window is null || isReset
            ? string.Empty
            : AgyQuotaFormat.FormatResetTimeUtc8(window.ResetTimeMs, nowMs, isReset: false);

        if (!string.IsNullOrEmpty(resetClockStr))
        {
            var resetRow = new Grid
            {
                Height = 14,
                Margin = new Thickness(0, 2.5, 0, 0),
            };
            resetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            resetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var resetLabel = new TextBlock
            {
                Text = Loc.Island.AgyResetLabel,
                FontFamily = uiFont,
                FontSize = 9.5,
                Foreground = light ? LightAgyResetLabelBrush : AgyResetLabelBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(resetLabel, 0);
            resetRow.Children.Add(resetLabel);

            var resetTimeText = new TextBlock
            {
                Text = resetClockStr,
                FontFamily = uiFont,
                FontSize = 10,
                Foreground = light ? LightAgyResetTimeBrush : AgyResetTimeBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(6, 0, 0, 0),
            };
            Typography.SetNumeralAlignment(resetTimeText, FontNumeralAlignment.Tabular);
            Grid.SetColumn(resetTimeText, 1);
            resetRow.Children.Add(resetTimeText);

            container.Children.Add(resetRow);
        }
        else if (reserveResetRow)
        {
            // 同窗口中若邻卡存在重置时刻而本池为 Ready，占位同高 14px，确保左右池卡片竖向像素完全齐平
            container.Children.Add(new Border
            {
                Height = 14,
                Margin = new Thickness(0, 2.5, 0, 0),
            });
        }

        // 5h 速率耗尽预测（仅在活跃快速消耗且早于重置时轻柔展示；邻卡保留等高占位维持多列齐平）
        if (!isReset && drainEta is { } eta && eta > TimeSpan.Zero)
        {
            var etaText = new TextBlock
            {
                Text = Loc.Island.AgyDrainEta(AgyQuotaFormat.FormatShortDuration(eta)),
                FontFamily = uiFont,
                FontSize = 9.5,
                Foreground = light ? LightAgyDrainEtaBrush : AgyDrainEtaBrush,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Height = 13,
                Margin = new Thickness(0, 1.5, 0, 0),
            };
            Typography.SetNumeralAlignment(etaText, FontNumeralAlignment.Tabular);
            container.Children.Add(etaText);
        }
        else if (reserveEtaRow)
        {
            container.Children.Add(new Border
            {
                Height = 13,
                Margin = new Thickness(0, 1.5, 0, 0),
            });
        }

        return container;
    }

    private UIElement BuildAgyQuotaModelRow(AgyModelUsage model)
    {
        var uiFont = ResolveUiFont();
        var light = _lightSurface.Current > 0.5;

        var row = new Grid
        {
            Height = 20,
            Margin = new Thickness(2, 0, 2, 0),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Border
        {
            Width = 5,
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = GetAgyQuotaPoolDotBrush(model.PoolKey),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        Grid.SetColumn(dot, 0);
        row.Children.Add(dot);

        // 左对齐嵌套 Grid：模型名正常紧贴“活跃”徽章，超长时优先截断模型名而不挤掉徽章或右侧数值
        var nameGroup = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        nameGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nameGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var displayModel = string.IsNullOrWhiteSpace(model.ModelName) ? model.ShortName : model.ModelName;
        var nameText = new TextBlock
        {
            Text = displayModel,
            FontFamily = uiFont,
            FontSize = 11.5,
            Foreground = light ? LightAgyModelNameBrush : AgyModelNameBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(nameText, 0);
        nameGroup.Children.Add(nameText);

        if (model.IsActive)
        {
            var badge = new Border
            {
                Background = light ? LightAgyActiveTagBgBrush : AgyActiveTagBgBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 0.5, 5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = Loc.Island.AgyActive,
                    FontFamily = uiFont,
                    FontSize = 9.5,
                    Foreground = light ? LightAgyActiveTagFgBrush : AgyActiveTagFgBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Grid.SetColumn(badge, 1);
            nameGroup.Children.Add(badge);
        }

        Grid.SetColumn(nameGroup, 1);
        row.Children.Add(nameGroup);

        var statsText = new TextBlock
        {
            Text = $"{AgyQuotaFormat.FormatTokens(model.TotalTokens)} · {Loc.Island.AgyRequestsText(model.Requests)}",
            FontFamily = uiFont,
            FontSize = 11,
            Foreground = light ? LightAgyWindowLabelBrush : AgyWindowLabelBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        Typography.SetNumeralAlignment(statsText, FontNumeralAlignment.Tabular);
        Grid.SetColumn(statsText, 2);
        row.Children.Add(statsText);

        return row;
    }

    private Brush GetAgyQuotaToneBrush(AgyQuotaTone tone)
    {
        var light = _lightSurface.Current > 0.5;
        return tone switch
        {
            AgyQuotaTone.Ok => light ? LightAgyToneOkBrush : AgyToneOkBrush,
            AgyQuotaTone.Warning => light ? LightAgyToneWarningBrush : AgyToneWarningBrush,
            AgyQuotaTone.Critical => light ? LightAgyToneCriticalBrush : AgyToneCriticalBrush,
            _ => light ? LightAgyToneUnknownBrush : AgyToneUnknownBrush,
        };
    }

    private Brush GetAgyQuotaPoolDotBrush(string? poolKey)
    {
        var light = _lightSurface.Current > 0.5;
        if (string.Equals(poolKey, "gemini", StringComparison.OrdinalIgnoreCase))
            return light ? LightAgyPoolGeminiBrush : AgyPoolGeminiBrush;
        if (string.Equals(poolKey, "3p", StringComparison.OrdinalIgnoreCase))
            return light ? LightAgyPool3pBrush : AgyPool3pBrush;
        if (string.Equals(poolKey, "argon", StringComparison.OrdinalIgnoreCase))
            return light ? LightAgyPoolArgonBrush : AgyPoolArgonBrush;
        return light ? LightAgyPoolFallbackBrush : AgyPoolFallbackBrush;
    }
}
