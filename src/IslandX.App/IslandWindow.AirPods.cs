using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using IslandX.Core;

namespace IslandX;

/// <summary>
/// AirPods / Beats 开盖与连接提示 —— 灵动岛原生流体展开卡片。
///
/// 设计规范：与岛体统一原生展开形态，不弹独立系统窗口：
/// 1. 无独立 Windows 弹窗、无边框、无关闭按钮、无标题栏；
/// 2. 深黑微透 (#FA000000)，G3 连续超椭圆圆角，简洁 3 列电量排版（左耳 / 右耳 / 充电盒）；
/// 3. 由灵动岛胶囊经 Spring 弹簧动效流体展开至 420×136 (r=26)；
/// 4. 4.5 秒静默后平滑收缩回胶囊，悬停时自动续期。
/// </summary>
public partial class IslandWindow
{
    private const double AirPodsCardWidth = 420;
    private const double AirPodsCardHeight = 136;
    private const double AirPodsBarMaxWidth = 54.0;
    private const double AirPodsUnavailableOpacity = 0.4;
    private const double AirPodsTextRefreshDipOpacity = 0.35;

    /// <summary>
    /// AirPods 卡片专属透明度弹簧。
    /// 进场与退场走 iOS 弹簧手感 (ζ≈1.0，无生硬闪烁)。
    /// 在 IslandWindow 构造函数中注册至 _allSprings。
    /// </summary>
    private readonly SpringValue _airpodsOpacity = new(0, 150, 24.5);

    // 左耳 / 右耳 / 充电盒三元进度条与文字/闪电图标临界阻尼弹簧（ζ≈1.0，无过冲，注册至 _allSprings）
    private sealed class AirPodsPodMotion
    {
        public SpringValue BarWidth { get; } = new(0, 280, 33.5) { RestScale = 4.0 };
        public SpringValue TextOpacity { get; } = new(AirPodsUnavailableOpacity, 320, 35.8);
        public SpringValue BoltOpacity { get; } = new(0, 320, 35.8);
        public SpringValue IconOpacity { get; } = new(AirPodsUnavailableOpacity, 320, 35.8);
        public int? LastPct { get; set; }
        public bool LastCharging { get; set; }
        public bool Initialized { get; set; }

        public bool IsAnimating =>
            !BarWidth.IsAtRest || !TextOpacity.IsAtRest || !BoltOpacity.IsAtRest || !IconOpacity.IsAtRest;

        public void SnapToRest()
        {
            BarWidth.SnapTo(BarWidth.Target);
            TextOpacity.SnapTo(TextOpacity.Target);
            BoltOpacity.SnapTo(BoltOpacity.Target);
            IconOpacity.SnapTo(IconOpacity.Target);
        }
    }

    private readonly AirPodsPodMotion _airpodsLeftMotion = new();
    private readonly AirPodsPodMotion _airpodsRightMotion = new();
    private readonly AirPodsPodMotion _airpodsCaseMotion = new();
    private bool _airpodsPodDirty;

    private bool _airpodsActive;
    private DispatcherTimer? _airpodsDismissTimer;

    private static readonly Brush AirPodsGreenBrush = CreateFrozenBrush(0xFF, 0x34, 0xC7, 0x59);
    private static readonly Brush AirPodsYellowBrush = CreateFrozenBrush(0xFF, 0xFF, 0xD6, 0x0A);
    private static readonly Brush AirPodsRedBrush = CreateFrozenBrush(0xFF, 0xFF, 0x45, 0x3A);

    private bool _airPodsConnectedGate;
    private AirPodsStatus? _lastRenderedAirPodsStatus;
    private AirPodsService? _airPodsService;
    private AirPodsStatus? _airPodsStatusOverrideForTest;

    /// <summary>由 App 注入 AirPods 服务，供电量卡点击耳机段落直达三列详情视图。</summary>
    public void BindAirPodsService(AirPodsService? service)
    {
        _airPodsService = service;
    }

    internal void SetAirPodsStatusForTest(AirPodsStatus? status)
    {
        _airPodsStatusOverrideForTest = status;
        if (_activity is not null && string.Equals(_activity.ProviderId, "power", StringComparison.Ordinal))
            UpdateBatteryAirPodsLink(_activity);
    }

    internal AirPodsStatus? ResolveCurrentAirPodsStatus() =>
        _airPodsStatusOverrideForTest ?? _airPodsService?.CurrentStatus ?? _lastRenderedAirPodsStatus;

    internal bool IsAirPodsCardActive => _airpodsActive;

    /// <summary>供单元测试检查 AirPods 三元电量条/文字/闪电图标是否仍在平滑过渡中。</summary>
    internal bool IsAirPodsPodAnimating =>
        _airpodsLeftMotion.IsAnimating || _airpodsRightMotion.IsAnimating || _airpodsCaseMotion.IsAnimating;

    /// <summary>
    /// 处理 AirPods 状态更新（具备 Gatekeeper 打扰控制）。
    /// 仅在由未连接变为已连接或初次连接/开盖时触发流体展开弹窗；后续电量更新静默刷新。
    /// </summary>
    public void HandleAirPodsStatusUpdate(AirPodsStatus status, bool isInitialConnection)
    {
        if (_isClosed) return;

        bool wasConnected = _airPodsConnectedGate;
        bool isConnected = status.IsConnected;

        if (!isConnected && wasConnected)
        {
            _airPodsConnectedGate = false;
            _lastRenderedAirPodsStatus = null;
            CloseAirPodsCard();
            return;
        }

        // 仅在显式开盖/运行期新连接事件（isInitialConnection = true）时自动弹出耳机电量卡；
        // 启动初扫与静默电量补全（StatusChanged -> isInitialConnection = false）一律静默更新状态，不在启动时弹窗。
        bool shouldExpand = isInitialConnection && isConnected;
        _airPodsConnectedGate = isConnected;

        if (shouldExpand)
        {
            ShowAirPodsCard(status);
        }
        else
        {
            if (status.Equals(_lastRenderedAirPodsStatus))
                return;

            // 静默更新，不展开岛体，不重置倒计时；若卡片正展开，电量条/数值/充电图标平滑插值过渡
            var animatePods = _airpodsActive && _airpodsOpacity.Current > 0.15;
            var podAnimating = UpdateAirPodsCardVisuals(status, animatePods);
            if (podAnimating) HookRender();
        }
    }

    /// <summary>
    /// 耳机断开时重置闸门并收起卡片。
    /// </summary>
    public void HandleAirPodsDisconnected()
    {
        if (_isClosed) return;

        _airPodsConnectedGate = false;
        _lastRenderedAirPodsStatus = null;
        CloseAirPodsCard();
    }

    /// <summary>
    /// 当 AirPods 开盖、连接或从电量卡点击耳机段落时触发灵动岛流体展开卡片。
    /// </summary>
    public void ShowAirPodsCard(AirPodsStatus status)
    {
        if (_isClosed) return;

        ClearCompetingOverlaysFor(OverlayTarget.AirPods);

        var alreadyVisible = _airpodsActive && _airpodsOpacity.Current > 0.2;
        _airpodsActive = true;
        _airPodsConnectedGate = true;
        _expanded = false;
        _collapseTimer.Stop();

        if (AirPodsContent.Visibility != Visibility.Visible)
            AirPodsContent.Visibility = Visibility.Visible;

        EnsureAirPodsIconWatchers();
        // 仅在卡片新弹出时补查一次（兜底覆盖初始化时尚不存在、未被监视的候选目录）
        if (!alreadyVisible) TryApplyCustomAirPodsIcons();
        UpdateAirPodsCardVisuals(status, animatePods: alreadyVisible);
        ApplyAirPodsTheme();

        // 切歌转场若在进行则先平息，让位给开盖弹窗
        if (_snapshotActive) EndContentTransition();

        ApplyState(animate: true);

        // 启动 4.5 秒自动收起倒计时
        RestartAirPodsDismissTimer();
    }

    /// <summary>
    /// 平滑收起 AirPods 卡片，回弹至日常胶囊或灵动点。
    /// </summary>
    public void CloseAirPodsCard()
    {
        if (!_airpodsActive) return;

        _airpodsActive = false;
        _lastRenderedAirPodsStatus = null;
        _airpodsDismissTimer?.Stop();
        _airpodsIconDebounceTimer?.Stop();
        ApplyState(animate: true);
    }

    private void RestartAirPodsDismissTimer()
    {
        _airpodsDismissTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _airpodsDismissTimer.Stop();
        _airpodsDismissTimer.Tick -= OnAirPodsDismissTimeout;
        _airpodsDismissTimer.Tick += OnAirPodsDismissTimeout;
        _airpodsDismissTimer.Start();
    }

    private void OnAirPodsDismissTimeout(object? sender, EventArgs e)
    {
        _airpodsDismissTimer?.Stop();
        if (_isClosed) return;

        // 若用户指针正停留在岛体上，则不强行收起，续期等待移开
        if (PointerStillInside())
        {
            RestartAirPodsDismissTimer();
            return;
        }

        CloseAirPodsCard();
    }

    private AirPodsIconLoader? _airpodsIconLoader;
    private Geometry? _customLeftGeo;
    private Geometry? _customRightGeo;
    private Geometry? _customCaseGeo;
    private bool _hasCustomAirPodsIcons;
    private AirPodsIconFamily? _appliedAirPodsIconFamily;
    private string? _activeAirPodsModelName;

    private readonly List<FileSystemWatcher> _airpodsIconWatchers = [];
    private DispatcherTimer? _airpodsIconDebounceTimer;
    private bool _airpodsWatchersInitialized;

    private static string[]? _customIconCandidatePaths;

    private static string[] GetCustomIconCandidatePaths() => _customIconCandidatePaths ??=
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "airpods_icons.json"),
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "airpods_icons.json"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandX", "airpods_icons.json")
    ];

    /// <summary>
    /// 首帧渲染后在后台预热自定义耳机图标热加载与文件监视，确保窗口构造与首帧零磁盘 I/O / 正则编译开销。
    /// </summary>
    private void InitAirPodsIconHotReload()
    {
        if (_isClosed) return;
        TryApplyCustomAirPodsIcons();
        ApplyAirPodsIconsForModel(_activeAirPodsModelName);
        EnsureAirPodsIconWatchers();
    }

    private void EnsureAirPodsIconWatchers()
    {
        if (_airpodsWatchersInitialized || _isClosed) return;
        _airpodsWatchersInitialized = true;

        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in GetCustomIconCandidatePaths())
        {
            var dir = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                dirs.Add(dir);
        }

        foreach (var dir in dirs)
        {
            try
            {
                var watcher = new FileSystemWatcher(dir, "airpods_icons.json")
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                };
                watcher.Changed += OnAirPodsIconFileEvent;
                watcher.Created += OnAirPodsIconFileEvent;
                watcher.Deleted += OnAirPodsIconFileEvent;
                watcher.Renamed += OnAirPodsIconFileRenamed;
                watcher.Error += (_, _) => { };
                watcher.EnableRaisingEvents = true;
                _airpodsIconWatchers.Add(watcher);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AirPods] Icon watcher init error ({dir}): {ex.Message}");
            }
        }
    }

    private void OnAirPodsIconFileEvent(object sender, FileSystemEventArgs e)
        => ScheduleAirPodsIconWatchRefresh();

    private void OnAirPodsIconFileRenamed(object sender, RenamedEventArgs e)
        => ScheduleAirPodsIconWatchRefresh();

    private void ScheduleAirPodsIconWatchRefresh()
    {
        if (_isClosed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosed) return;

            _airpodsIconDebounceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _airpodsIconDebounceTimer.Stop();
            _airpodsIconDebounceTimer.Tick -= OnAirPodsIconDebounceTick;
            _airpodsIconDebounceTimer.Tick += OnAirPodsIconDebounceTick;
            _airpodsIconDebounceTimer.Start();
        });
    }

    private void OnAirPodsIconDebounceTick(object? sender, EventArgs e)
    {
        _airpodsIconDebounceTimer?.Stop();
        if (_isClosed) return;

        // 卡片未展示时也照常应用，避免文件变更被丢弃
        TryApplyCustomAirPodsIcons();
    }

    private void DisposeAirPodsWatchers()
    {
        _airpodsIconDebounceTimer?.Stop();
        _airpodsIconDebounceTimer = null;

        foreach (var watcher in _airpodsIconWatchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= OnAirPodsIconFileEvent;
                watcher.Created -= OnAirPodsIconFileEvent;
                watcher.Deleted -= OnAirPodsIconFileEvent;
                watcher.Renamed -= OnAirPodsIconFileRenamed;
                watcher.Dispose();
            }
            catch
            {
                // 退出清理阶段忽略文件监视器释放异常
            }
        }

        _airpodsIconWatchers.Clear();
    }

    private void TryApplyCustomAirPodsIcons()
    {
        try
        {
            var loader = _airpodsIconLoader ??= new AirPodsIconLoader();
            var result = loader.TryReload(GetCustomIconCandidatePaths());
            if (!result.Changed) return;

            if (result.RevertedToDefault)
            {
                _hasCustomAirPodsIcons = false;
                _customLeftGeo = null;
                _customRightGeo = null;
                _customCaseGeo = null;
                ApplyAirPodsIconsForModel(_activeAirPodsModelName, force: true);
                return;
            }

            _customLeftGeo = TryParseGeometry(result.LeftPathData, out var leftGeo) ? leftGeo : null;
            _customRightGeo = TryParseGeometry(result.RightPathData, out var rightGeo) ? rightGeo : null;
            _customCaseGeo = TryParseGeometry(result.CasePathData, out var caseGeo) ? caseGeo : null;
            _hasCustomAirPodsIcons = _customLeftGeo is not null || _customRightGeo is not null || _customCaseGeo is not null;
            ApplyAirPodsIconsForModel(_activeAirPodsModelName, force: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AirPods] Custom icon load error: {ex.Message}");
        }
    }

    private void ApplyAirPodsIconsForModel(string? modelName, bool force = false)
    {
        _activeAirPodsModelName = modelName;
        var family = AirPodsModelIcons.ResolveFamily(modelName);
        if (!force && _appliedAirPodsIconFamily == family) return;

        var builtIn = AirPodsModelIcons.ResolveGeometries(modelName);
        AirPodsLeftIcon.Data = (_hasCustomAirPodsIcons ? _customLeftGeo : null) ?? builtIn.Left;
        AirPodsRightIcon.Data = (_hasCustomAirPodsIcons ? _customRightGeo : null) ?? builtIn.Right;
        AirPodsCaseIcon.Data = (_hasCustomAirPodsIcons ? _customCaseGeo : null) ?? builtIn.Case;
        _appliedAirPodsIconFamily = family;
    }

    private static bool TryParseGeometry(string? pathData, out Geometry? geometry)
    {
        geometry = null;
        if (string.IsNullOrWhiteSpace(pathData)) return false;

        try
        {
            geometry = Geometry.Parse(pathData.Trim());
            if (geometry.CanFreeze) geometry.Freeze();
            return true;
        }
        catch
        {
            geometry = null;
            return false;
        }
    }

    private bool UpdateAirPodsCardVisuals(AirPodsStatus status, bool animatePods)
    {
        AirPodsDeviceTitle.Text = status.DeviceName;
        AirPodsStatusText.Text = status.IsLidOpen ? Loc.Island.AirPodsLidOpen : Loc.Island.AirPodsConnected;

        // 自定义图标不再随每次电量更新在 UI 线程上探测磁盘：初始化、文件监视去抖与卡片新弹出时各加载一次即可
        ApplyAirPodsIconsForModel(status.ModelName);

        UpdateBatteryPod(_airpodsLeftMotion, status.LeftPct, status.LeftCharging, AirPodsLeftPct, AirPodsLeftBar, animatePods);
        UpdateBatteryPod(_airpodsRightMotion, status.RightPct, status.RightCharging, AirPodsRightPct, AirPodsRightBar, animatePods);
        UpdateBatteryPod(_airpodsCaseMotion, status.CasePct, status.CaseCharging, AirPodsCasePct, AirPodsCaseBar, animatePods);

        _lastRenderedAirPodsStatus = status;

        // 当帧落地第 0 帧视觉状态（进度条保持旧宽起步、新闪电从 Opacity=0 浮现、无跳变）
        ApplyAirPodsPodVisuals();
        return IsAirPodsPodAnimating;
    }

    private Brush GetBatteryBrush(int pct, bool charging)
    {
        var light = _lightSurface.Current > 0.5;
        if (charging) return light ? ThemeSemanticGreenLight : AirPodsGreenBrush;
        if (pct > 40) return light ? ThemeSemanticGreenLight : AirPodsGreenBrush;
        if (pct >= 20) return light ? ThemeSemanticAmberLight : AirPodsYellowBrush;
        return light ? ThemeSemanticRedLight : AirPodsRedBrush;
    }

    private void ApplyAirPodsTheme()
    {
        var t = Math.Clamp(_lightSurface.Current, 0.0, 1.0);
        AirPodsDeviceTitle.Foreground = ThemeExpandedPrimaryBrush;
        AirPodsStatusText.Foreground = ThemeSecondaryBrush;
        var cardBg = ThemeTileSurfaceBrush;
        var iconFill = LerpFrozenBrush(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xD9, 0x1D, 0x1D, 0x1F), t);
        var pctFg = ThemeExpandedPrimaryBrush;
        var trackBg = ThemeTrackBrush;
        var boltFg = t > 0.5 ? ThemeSemanticGreenLight : AirPodsGreenBrush;

        AirPodsLeftCard.Background = cardBg;
        AirPodsRightCard.Background = cardBg;
        AirPodsCaseCard.Background = cardBg;
        AirPodsLeftIcon.Fill = iconFill;
        AirPodsRightIcon.Fill = iconFill;
        AirPodsCaseIcon.Fill = iconFill;
        AirPodsLeftPct.Foreground = pctFg;
        AirPodsRightPct.Foreground = pctFg;
        AirPodsCasePct.Foreground = pctFg;
        AirPodsLeftTrack.Background = trackBg;
        AirPodsRightTrack.Background = trackBg;
        AirPodsCaseTrack.Background = trackBg;
        AirPodsLeftBolt.Foreground = boltFg;
        AirPodsRightBolt.Foreground = boltFg;
        AirPodsCaseBolt.Foreground = boltFg;

        if (_lastRenderedAirPodsStatus is { } st)
        {
            if (st.LeftPct is { } lp) AirPodsLeftBar.Background = GetBatteryBrush(lp, st.LeftCharging);
            if (st.RightPct is { } rp) AirPodsRightBar.Background = GetBatteryBrush(rp, st.RightCharging);
            if (st.CasePct is { } cp) AirPodsCaseBar.Background = GetBatteryBrush(cp, st.CaseCharging);
        }
    }

    private void UpdateBatteryPod(
        AirPodsPodMotion motion,
        int? pct,
        bool charging,
        TextBlock pctText,
        Border bar,
        bool animate)
    {
        var effectiveCharging = pct.HasValue && charging;
        var targetWidth = pct is { } pVal ? Math.Clamp(pVal * AirPodsBarMaxWidth / 100.0, 0, AirPodsBarMaxWidth) : 0.0;
        var targetTextOp = pct.HasValue ? 1.0 : AirPodsUnavailableOpacity;
        var targetIconOp = pct.HasValue ? 1.0 : AirPodsUnavailableOpacity;
        var targetBoltOp = effectiveCharging ? 1.0 : 0.0;

        if (pct is { } p)
        {
            pctText.Text = $"{p}%";
            bar.Background = GetBatteryBrush(p, charging);
        }
        else
        {
            pctText.Text = "—%";
        }

        if (!animate || !motion.Initialized)
        {
            motion.BarWidth.SnapTo(targetWidth);
            motion.TextOpacity.SnapTo(targetTextOp);
            motion.IconOpacity.SnapTo(targetIconOp);
            motion.BoltOpacity.SnapTo(targetBoltOp);
            motion.LastPct = pct;
            motion.LastCharging = effectiveCharging;
            motion.Initialized = true;
            return;
        }

        var prevPct = motion.LastPct;
        var prevCharging = motion.LastCharging;

        if (prevPct == pct && prevCharging == effectiveCharging)
            return;

        // 进度条平滑过渡至新宽度（保留当前起点，绝不单帧跳变）
        motion.BarWidth.SetTarget(targetWidth);

        // 电量文案与图标透明度平滑过渡：
        // - —% ↔ 有效数值：从当前透明度自然渐变（0.4 ↔ 1.0）；
        // - 有效数值变更（如 85% → 40%）：轻柔下探至 0.35 后再淡入 1.0，杜绝生硬闪跳。
        if (prevPct.HasValue && pct.HasValue && prevPct.Value != pct.Value)
        {
            motion.TextOpacity.SnapTo(AirPodsTextRefreshDipOpacity);
            motion.TextOpacity.SetTarget(1.0);
        }
        else
        {
            motion.TextOpacity.SetTarget(targetTextOp);
        }

        motion.IconOpacity.SetTarget(targetIconOp);
        motion.BoltOpacity.SetTarget(targetBoltOp);

        motion.LastPct = pct;
        motion.LastCharging = effectiveCharging;
    }

    private void ApplyAirPodsPodVisuals()
    {
        ApplySingleAirPodsPod(_airpodsLeftMotion, AirPodsLeftPct, AirPodsLeftBolt, AirPodsLeftBoltScale, AirPodsLeftBar, AirPodsLeftIcon);
        ApplySingleAirPodsPod(_airpodsRightMotion, AirPodsRightPct, AirPodsRightBolt, AirPodsRightBoltScale, AirPodsRightBar, AirPodsRightIcon);
        ApplySingleAirPodsPod(_airpodsCaseMotion, AirPodsCasePct, AirPodsCaseBolt, AirPodsCaseBoltScale, AirPodsCaseBar, AirPodsCaseIcon);
        _airpodsPodDirty = IsAirPodsPodAnimating;
    }

    private static void ApplySingleAirPodsPod(
        AirPodsPodMotion motion,
        TextBlock pctText,
        TextBlock boltText,
        ScaleTransform boltScale,
        Border bar,
        System.Windows.Shapes.Path icon)
    {
        var barW = Math.Clamp(motion.BarWidth.Current, 0.0, AirPodsBarMaxWidth);
        if (Math.Abs(bar.Width - barW) > 0.005)
            bar.Width = barW;

        var textOp = Math.Clamp(motion.TextOpacity.Current, 0.0, 1.0);
        if (Math.Abs(pctText.Opacity - textOp) > 0.001)
            pctText.Opacity = textOp;

        var iconOp = Math.Clamp(motion.IconOpacity.Current, 0.0, 1.0);
        if (Math.Abs(icon.Opacity - iconOp) > 0.001)
            icon.Opacity = iconOp;

        var boltOp = Math.Clamp(motion.BoltOpacity.Current, 0.0, 1.0);
        if (boltOp > 0.004 || !motion.BoltOpacity.IsAtRest)
        {
            if (boltText.Visibility != Visibility.Visible)
                boltText.Visibility = Visibility.Visible;
            boltText.Opacity = boltOp;
            var s = 0.72 + (0.28 * boltOp);
            boltScale.ScaleX = s;
            boltScale.ScaleY = s;
        }
        else
        {
            if (boltText.Opacity != 0.0)
                boltText.Opacity = 0.0;
            boltScale.ScaleX = 0.72;
            boltScale.ScaleY = 0.72;
            if (boltText.Visibility != Visibility.Collapsed)
                boltText.Visibility = Visibility.Collapsed;
        }
    }

    private void MaybeCollapseAirPodsContent()
    {
        if (_airpodsActive) return;
        if (!_height.IsAtRest) return;
        if (!_airpodsOpacity.IsAtRest || _airpodsOpacity.Current > 0.004) return;

        if (AirPodsContent.Visibility == Visibility.Visible)
        {
            AirPodsContent.Visibility = Visibility.Collapsed;
            _airpodsLeftMotion.SnapToRest();
            _airpodsRightMotion.SnapToRest();
            _airpodsCaseMotion.SnapToRest();
            _airpodsLeftMotion.Initialized = false;
            _airpodsRightMotion.Initialized = false;
            _airpodsCaseMotion.Initialized = false;
            _airpodsPodDirty = false;
        }
    }
}
