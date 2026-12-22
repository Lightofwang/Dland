using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Rendering;
using Shima.Settings;
using Shima.Tray;

namespace WeatherProbe;

/// <summary>
/// 校验两项新增体验：
/// 1) 「悬停自动展开」（HoverAutoExpand）配置、回滚、状态机、防手动收起反跳与灵动点二段联动；
/// 2) 网易云 SMTC 3 步内嵌脱敏图、非图片动态矢量特效箭头（GuideArrowOverlay）零空闲 CPU 与双语交互窗，
///    同时支持导出 2× 真 WPF 窗口离屏高清截图供目视验收。
/// </summary>
public static class HoverAndGuideTests
{
    public static bool Run(string? shotDir = null)
    {
        Console.WriteLine("=== 悬停自动展开 & 网易云 SMTC 3 步动态引导自检（HoverAndGuideTests）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // 1. AppConfig 默认值、ResetSection、导出/导入往返
        var cfg = new AppConfig();
        var defaultFalse = !cfg.HoverAutoExpand;
        cfg.HoverAutoExpand = true;
        var snap = cfg.CaptureUserSettingsSnapshot();
        cfg.ResetSection(SettingsSection.General);
        var resetToFalse = !cfg.HoverAutoExpand;
        cfg.RestoreUserSettingsSnapshot(snap);
        var restoredTrue = cfg.HoverAutoExpand;
        Check("AppConfig.HoverAutoExpand 默认关闭、ResetSection(General) 归零、快照往返完整保留",
            defaultFalse && resetToFalse && restoredTrue,
            $"defaultFalse={defaultFalse}, reset={resetToFalse}, restored={restoredTrue}");

        // 2. 纯状态判据覆盖所有独占与抑制边界
        var pureAllow = IslandWindow.CanHoverAutoExpand(
            hoverAutoExpandEnabled: true,
            isClosed: false,
            suppressedUntilLeave: false,
            expanded: false,
            hasActivity: true,
            welcomeActive: false,
            updateBannerActive: false,
            bootGreetingActive: false,
            airpodsActive: false,
            agyQuotaDemoActive: false,
            recentMediaActive: false,
            shelfActive: false,
            toolbarOpen: false);
        var pureBlockOff = !IslandWindow.CanHoverAutoExpand(false, false, false, false, true, false, false, false, false, false, false, false, false);
        var pureBlockSuppressed = !IslandWindow.CanHoverAutoExpand(true, false, true, false, true, false, false, false, false, false, false, false, false);
        var pureBlockExpanded = !IslandWindow.CanHoverAutoExpand(true, false, false, true, true, false, false, false, false, false, false, false, false);
        var pureBlockToolbar = !IslandWindow.CanHoverAutoExpand(true, false, false, false, true, false, false, false, false, false, false, false, true);
        var pureBlockShelf = !IslandWindow.CanHoverAutoExpand(true, false, false, false, true, false, false, false, false, false, false, true, false);
        var pureBlockAirPods = !IslandWindow.CanHoverAutoExpand(true, false, false, false, true, false, false, false, true, false, false, false, false);
        Check("CanHoverAutoExpand 纯判据精确拦截关闭、抑制、已展开、工具栏/中转站/AirPods 独占态",
            pureAllow && pureBlockOff && pureBlockSuppressed && pureBlockExpanded && pureBlockToolbar && pureBlockShelf && pureBlockAirPods,
            $"allow={pureAllow}, off={pureBlockOff}, sup={pureBlockSuppressed}, exp={pureBlockExpanded}, tb={pureBlockToolbar}, shelf={pureBlockShelf}, ap={pureBlockAirPods}");

        // 3. 内嵌 3 张脱敏指南图完整性与比例核验
        var (assetCount, assetW, assetH) = NetEaseSmtcGuideWindow.VerifyEmbeddedGuideAssets();
        var aspectRatio = assetH > 0 ? (double)assetW / assetH : 0.0;
        Check("3 张脱敏网易云指南截图内嵌完整且精确保持 3:2 比例",
            assetCount == 3 && assetW == 1440 && assetH == 960 && Math.Abs(aspectRatio - 1.5) < 0.002,
            $"count={assetCount}, size={assetW}x{assetH}");

        // 4. 动态矢量箭头 3 步坐标与贝塞尔子曲线几何自检
        var geoOk = true;
        for (var i = 0; i < 3; i++)
        {
            var g = GuideArrowOverlay.GetStepGeometry(i);
            var sub = GuideArrowOverlay.BuildQuadraticSubCurve(g.CurveStart, g.CurveControl, g.CurveEnd, 0.2, 0.8);
            var mid = GuideArrowOverlay.EvalQuadratic(g.CurveStart, g.CurveControl, g.CurveEnd, 0.5);
            if (g.StepNumber != i + 1
                || g.TargetCenter.X is <= 0 or >= GuideArrowOverlay.DesignWidth
                || g.TargetCenter.Y is <= 0 or >= GuideArrowOverlay.DesignHeight
                || sub.Bounds.Width + sub.Bounds.Height <= 1.0
                || mid.X is <= 0 or >= GuideArrowOverlay.DesignWidth)
            {
                geoOk = false;
            }
        }
        Check("GuideArrowOverlay 3 步归一化坐标与二次贝塞尔子曲线裁切有效", geoOk, "geometry check failed");

        // 5. STA 真窗口验证（零桌面闪现 + 零污染 config.json）
        var staOk = false;
        var staDetail = "";
        var prevLang = Loc.Current;
        var prevReduced = MotionPreferences.ReducedMotionOverrideForTest;
        AppConfig.BlockDefaultPathWritesForTests = true;

        var staThread = new Thread(() =>
        {
            try
            {
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources["IconFont"] ??= new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                app.Resources["UiFont"] ??= new FontFamily("Microsoft YaHei UI, Segoe UI");

                // 5a. IslandWindow 悬停自动展开完整生命周期（关态不触发 / 开态自动展开 / 手动点收抑制防反跳 / 移开解锁 / 灵动点二段展开）
                var island = new IslandWindow();
                try
                {
                    var cursor = new Point(440, 26);
                    long clockMs = 20_000;
                    island.CursorPositionOverrideForTest = () => cursor;
                    island.ClockMsOverrideForTest = () => clockMs;
                    island.Show();
                    FlushUi();

                    var act = new IslandActivity
                    {
                        Id = "media:hover-test",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE8D6",
                        Title = "七秒钟的记忆",
                        Subtitle = "徐良 / 孙羽幽",
                        IsPlaying = true,
                        WantsMainSlot = true,
                    };
                    island.SetActivityForTest(act);
                    FlushUi();

                    // 默认关闭：悬停不展开，移开也不干涉
                    island.SetHoverAutoExpand(false);
                    island.SimulatePointerEnterForTest(fromZone: false);
                    var offNoExpand = island.CurrentVisualState != IslandVisualState.Expanded;
                    island.SimulatePointerLeaveForTest(fromZone: false);

                    // 开启：移入 0ms 当场立即展开
                    island.SetHoverAutoExpand(true);
                    cursor = new Point(440, 26);
                    island.SimulatePointerEnterForTest(fromZone: false);
                    var expandedImmediatelyOnEnter = island.CurrentVisualState == IslandVisualState.Expanded;

                    // 光标真正移出岛体边界：0ms 当场立即回弹收起（不走 2.5s 延时）
                    cursor = new Point(440, 320);
                    island.SimulatePointerLeaveForTest(fromZone: false);
                    var collapsedImmediatelyOnLeave = island.CurrentVisualState != IslandVisualState.Expanded;

                    // 再次移入立即展开 → 在鼠标仍在岛上时手动左键点收：置抑制位，绝不马上反弹
                    cursor = new Point(440, 26);
                    island.SimulatePointerEnterForTest(fromZone: false);
                    var reenteredExpanded = island.CurrentVisualState == IslandVisualState.Expanded;
                    island.ToggleExpanded();
                    var suppressedAfterManualClose = island.CurrentVisualState != IslandVisualState.Expanded
                        && island.IsHoverAutoExpandSuppressedForTest;

                    // 鼠标未离开前再次触发移入：仍保持收起被抑制
                    island.SimulatePointerEnterForTest(fromZone: false);
                    var stillSuppressed = island.CurrentVisualState != IslandVisualState.Expanded;

                    // 移出解除抑制后，再移入立刻恢复 0ms 展开
                    cursor = new Point(440, 320);
                    island.SimulatePointerLeaveForTest(fromZone: false);
                    var clearedOnLeave = !island.IsHoverAutoExpandSuppressedForTest;
                    cursor = new Point(440, 26);
                    island.SimulatePointerEnterForTest(fromZone: false);
                    var rearmedAfterLeave = island.CurrentVisualState == IslandVisualState.Expanded;

                    // 移出瞬间若光标仍在岛内边界（例如跨子元素切换），绝不误收
                    cursor = new Point(440, 26);
                    island.SimulatePointerLeaveForTest(fromZone: false);
                    var holdsInsideBounds = island.CurrentVisualState == IslandVisualState.Expanded;
                    cursor = new Point(440, 320);
                    island.SimulatePointerLeaveForTest(fromZone: false);
                    var collapsesOnceOutside = island.CurrentVisualState != IslandVisualState.Expanded;

                    // 灵动点模式 + 悬停自动展开：移入核心磁吸区直接 0ms 一步展开，移出边界立刻回弹至灵动点
                    island.SetDotMode(true);
                    cursor = new Point(440, 8);
                    clockMs = 25_000;
                    island.SimulatePointerEnterForTest(fromZone: true);
                    var dotInstantExpand = island.CurrentVisualState == IslandVisualState.Expanded;
                    cursor = new Point(440, 320);
                    island.SimulatePointerLeaveForTest(fromZone: true);
                    var dotInstantCollapse = island.CurrentVisualState == IslandVisualState.Dot;

                    // 关闭开关生效
                    island.SetHoverAutoExpand(false);
                    var offStops = !island.IsHoverAutoExpandEnabledForTest;

                    Check("IslandWindow 悬停自动展开 0ms 秒弹与离场 0ms 秒回（含手动点收抑制、边界防误收与灵动点一步联动）",
                        offNoExpand && expandedImmediatelyOnEnter && collapsedImmediatelyOnLeave
                        && reenteredExpanded && suppressedAfterManualClose && stillSuppressed
                        && clearedOnLeave && rearmedAfterLeave && holdsInsideBounds && collapsesOnceOutside
                        && dotInstantExpand && dotInstantCollapse && offStops,
                        $"off={offNoExpand}, enter={expandedImmediatelyOnEnter}, leave={collapsedImmediatelyOnLeave}, reenter={reenteredExpanded}, sup={suppressedAfterManualClose}, stillSup={stillSuppressed}, clear={clearedOnLeave}, rearm={rearmedAfterLeave}, hold={holdsInsideBounds}, out={collapsesOnceOutside}, dotExp={dotInstantExpand}, dotCol={dotInstantCollapse}, stop={offStops}");
                }
                finally
                {
                    island.Close();
                }

                // 5b. NetEaseSmtcGuideWindow 双语、翻页、减少动态 0 CPU 与关闭释放验证
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                MotionPreferences.ReducedMotionOverrideForTest = true;
                var guide = new NetEaseSmtcGuideWindow();
                try
                {
                    guide.Show();
                    FlushUi();
                    var reducedNoLoop = !guide.ArrowOverlayForTest.IsRenderLoopActiveForTest;
                    guide.JumpToStepForTest(1, frozenFxSeconds: 1.05);
                    FlushUi();
                    var step2Ok = guide.CurrentStepIndexForTest == 1;
                    guide.JumpToStepForTest(2, frozenFxSeconds: 1.05);
                    FlushUi();
                    var step3Ok = guide.CurrentStepIndexForTest == 2;

                    // 导出 2× 真 WPF 截图（如果请求）
                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        Directory.CreateDirectory(shotDir);
                        MotionPreferences.ReducedMotionOverrideForTest = false;
                        Loc.SetLanguage(UiLanguage.Zh, notify: true);
                        FlushUi();

                        guide.JumpToStepForTest(0, frozenFxSeconds: 1.05);
                        FlushUi();
                        SaveElementPng2x((FrameworkElement)guide.Content, Path.Combine(shotDir, "wpf-guide-step1-zh.png"));

                        guide.JumpToStepForTest(1, frozenFxSeconds: 1.05);
                        FlushUi();
                        SaveElementPng2x((FrameworkElement)guide.Content, Path.Combine(shotDir, "wpf-guide-step2-zh.png"));

                        guide.JumpToStepForTest(2, frozenFxSeconds: 1.05);
                        FlushUi();
                        SaveElementPng2x((FrameworkElement)guide.Content, Path.Combine(shotDir, "wpf-guide-step3-zh.png"));

                        Loc.SetLanguage(UiLanguage.En, notify: true);
                        guide.JumpToStepForTest(0, frozenFxSeconds: 1.05);
                        FlushUi();
                        SaveElementPng2x((FrameworkElement)guide.Content, Path.Combine(shotDir, "wpf-guide-step1-en.png"));
                    }

                    guide.Close();
                    FlushUi();
                    var closedNoLoop = !guide.ArrowOverlayForTest.IsRenderLoopActiveForTest;
                    Check("NetEaseSmtcGuideWindow 3 步翻页、减少动画 0% CPU 与关闭停渲验证通过",
                        reducedNoLoop && step2Ok && step3Ok && closedNoLoop,
                        $"reducedNoLoop={reducedNoLoop}, step2={step2Ok}, step3={step3Ok}, closedNoLoop={closedNoLoop}");
                }
                finally
                {
                    if (guide.IsLoaded) guide.Close();
                }

                // 5c. SettingsWindow 通用页新开关与音乐页最底部专门入口验收 + 可选 2× 截图
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var testCfg = new AppConfig { Language = UiLanguage.Zh, HoverAutoExpand = false };
                var hoverChangedCount = 0;
                var bridge = new SettingsBridge
                {
                    Config = testCfg,
                    ToggleExpanded = () => { },
                    Exit = () => { },
                    SetDotMode = v => testCfg.DotMode = v,
                    SetHoverAutoExpand = v => { testCfg.HoverAutoExpand = v; hoverChangedCount++; },
                    SetPulse = _ => { },
                    SetAirPodsEarDetection = _ => { },
                    SetLyrics = _ => { },
                    SetLyricTranslation = _ => { },
                    SetLyricOffset = _ => { },
                    SetWeather = _ => { },
                    SetLocation = (_, _, _) => { },
                    AutoStartEnabled = () => false,
                    SetAutoStart = _ => true,
                    StartMenuRegistered = () => false,
                    SetStartMenu = _ => true,
                    HotkeyLabel = k => k == HotkeyKind.Expand ? "Ctrl+Alt+I" : "Ctrl+Alt+D",
                    SetHotkey = (_, spec) => spec,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    OpenConfigFolder = () => { },
                    Providers = [],
                };

                var settings = new SettingsWindow(bridge);
                try
                {
                    settings.SelectTabForTest(0);
                    FlushUi();
                    settings.SelectTabForTest(0);

                    var hoverBox = settings.FindName("HoverAutoExpandBox") as CheckBox;
                    var openGuideBtn = settings.FindName("OpenNetEaseGuideButton") as Button;
                    var openGuideBtnText = settings.FindName("OpenNetEaseGuideButtonText") as TextBlock;
                    var guideCard = settings.FindName("NetEaseGuideCard") as Border;
                    var viewedBadgeRemoved = settings.FindName("NetEaseGuideViewedBadge") is null;
                    var scroll = settings.FindName("ContentScroll") as ScrollViewer;

                    var controlsPresent = hoverBox is not null
                        && openGuideBtn is not null
                        && openGuideBtnText?.Text == "查看 3 步开启"
                        && guideCard is not null
                        && viewedBadgeRemoved;
                    if (hoverBox is not null)
                    {
                        hoverBox.IsChecked = true;
                        FlushUi();
                    }
                    var toggleWired = testCfg.HoverAutoExpand && hoverChangedCount == 1;

                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        SaveRootOffscreen2x(settings.RenderRoot, settings.Width, settings.Height, Path.Combine(shotDir, "wpf-settings-general-hover-zh.png"));

                        settings.SelectTabForTest(2);
                        FlushUi();
                        settings.SelectTabForTest(2);
                        scroll?.ScrollToTop();
                        FlushUi();
                        SaveRootOffscreen2x(settings.RenderRoot, settings.Width, settings.Height, Path.Combine(shotDir, "wpf-settings-music-bottom-guide-zh.png"));
                    }

                    Check("SettingsWindow 通用页悬停开关联动 & 音乐页网易云三步引导入口就绪",
                        controlsPresent && toggleWired,
                        $"present={controlsPresent}, wired={toggleWired}, count={hoverChangedCount}");
                }
                finally
                {
                    settings.Close();
                }

                // 5d. 托盘「隐藏灵动岛」开关端到端联动（含 0% CPU 挂起、抗全屏退出反跳、热键静默与召回恢复）+ 2× 截图
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var hideIsland = new IslandWindow();
                SettingsBridge? hideBridge = null;
                var hideCfg = new AppConfig { Language = UiLanguage.Zh, DotMode = false };
                hideBridge = new SettingsBridge
                {
                    Config = hideCfg,
                    ToggleExpanded = () =>
                    {
                        if (hideIsland.IsManuallyHidden) { hideIsland.SetManuallyHidden(false); return; }
                        hideIsland.ToggleExpanded();
                    },
                    Exit = () => { },
                    SetDotMode = v => { hideCfg.DotMode = v; hideIsland.SetDotMode(v); hideBridge?.NotifyChanged(); },
                    GetIslandHidden = () => hideIsland.IsManuallyHidden,
                    SetIslandHidden = h => hideIsland.SetManuallyHidden(h),
                    SetPulse = _ => { },
                    SetAirPodsEarDetection = _ => { },
                    SetLyrics = _ => { },
                    SetLyricTranslation = _ => { },
                    SetLyricOffset = _ => { },
                    SetWeather = _ => { },
                    SetLocation = (_, _, _) => { },
                    AutoStartEnabled = () => false,
                    SetAutoStart = _ => true,
                    StartMenuRegistered = () => false,
                    SetStartMenu = _ => true,
                    HotkeyLabel = k => k == HotkeyKind.Expand ? "Ctrl+Alt+I" : "Ctrl+Alt+D",
                    SetHotkey = (_, spec) => spec,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    OpenConfigFolder = () => { },
                    Providers = [],
                };
                hideIsland.ManuallyHiddenChanged += _ => hideBridge.NotifyChanged();

                var hideTray = new TrayMenuWindow(hideBridge);
                try
                {
                    hideIsland.Show();
                    FlushUi();
                    hideIsland.SetActivityForTest(new IslandActivity
                    {
                        Id = "media:hide-test",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE8D6",
                        Title = "Test Track",
                        Subtitle = "Artist",
                        IsPlaying = true,
                        WantsMainSlot = true,
                    });
                    hideIsland.ToggleExpanded();
                    FlushUi();

                    var offSize = hideTray.PrepareForRenderTest();
                    FlushUi();
                    var initiallyVisible = !hideIsland.IsManuallyHidden
                        && hideIsland.Visibility == Visibility.Visible
                        && !hideIsland.IsVisualSuspended
                        && hideTray.HideIslandToggle.IsChecked == false
                        && hideTray.StatePillText.Text == "胶囊态";

                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        Directory.CreateDirectory(shotDir);
                        SaveRootOffscreen2x(hideTray.RenderRoot, offSize.Width, offSize.Height, Path.Combine(shotDir, "wpf-tray-hide-off-zh.png"));
                    }

                    // 拨开「隐藏灵动岛」开关：立即隐藏、收起展开态、0% CPU 停渲、顶栏变为「已隐藏」
                    hideTray.HideIslandToggle.IsChecked = true;
                    FlushUi();
                    var hiddenOk = hideIsland.IsManuallyHidden
                        && hideIsland.Visibility == Visibility.Hidden
                        && hideIsland.IsVisualSuspended
                        && !hideIsland.IsRenderHooked
                        && hideIsland.CurrentVisualState != IslandVisualState.Expanded
                        && hideTray.StatePillText.Text == "已隐藏";

                    // 期间经历全屏进出、全局热键、切灵动点，均绝不擅自恢复可见
                    hideIsland.ApplyFullscreenYieldForTest(true);
                    hideIsland.ApplyFullscreenYieldForTest(false);
                    hideIsland.ToggleExpanded();
                    hideBridge.SetDotMode(true);
                    FlushUi();
                    var staysHidden = hideIsland.IsManuallyHidden
                        && hideIsland.Visibility == Visibility.Hidden
                        && hideIsland.IsVisualSuspended
                        && !hideIsland.IsRenderHooked
                        && hideTray.StatePillText.Text == "已隐藏";

                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        var onSizeZh = hideTray.PrepareForRenderTest();
                        FlushUi();
                        SaveRootOffscreen2x(hideTray.RenderRoot, onSizeZh.Width, onSizeZh.Height, Path.Combine(shotDir, "wpf-tray-hide-on-zh.png"));

                        Loc.SetLanguage(UiLanguage.En, notify: true);
                        var onSizeEn = hideTray.PrepareForRenderTest();
                        FlushUi();
                        SaveRootOffscreen2x(hideTray.RenderRoot, onSizeEn.Width, onSizeEn.Height, Path.Combine(shotDir, "wpf-tray-hide-on-en.png"));

                        Loc.SetLanguage(UiLanguage.Zh, notify: true);
                        _ = hideTray.PrepareForRenderTest();
                        FlushUi();
                    }

                    // 拨关开关：立即恢复可见与渲染，并回到最新灵动点态
                    // The foreground desktop can itself be fullscreen. Isolate manual restore
                    // from that external condition after exercising the fullscreen edge above.
                    if (Shima.Interop.WindowInterop.ShouldYieldToFullscreen(new System.Windows.Interop.WindowInteropHelper(hideIsland).Handle))
                        hideIsland.SetFullscreenBehavior(FullscreenBehavior.AlwaysShow);
                    hideTray.HideIslandToggle.IsChecked = false;
                    FlushUi();
                    var restoredOk = !hideIsland.IsManuallyHidden
                        && hideIsland.Visibility == Visibility.Visible
                        && !hideIsland.IsVisualSuspended
                        && hideTray.StatePillText.Text == "灵动点";

                    // 再次隐藏后通过居中召回（或重开 exe）也能安全解除隐藏并同步托盘开关
                    hideIsland.SetManuallyHidden(true);
                    FlushUi();
                    var revealedOk = hideIsland.RevealFromActivation(yieldingToFullscreen: false)
                        && !hideIsland.IsManuallyHidden
                        && hideIsland.Visibility == Visibility.Visible
                        && hideTray.HideIslandToggle.IsChecked == false;

                    // 再次隐藏后点击托盘左键（bridge.ToggleExpanded）直接恢复显示并同步托盘开关
                    hideIsland.SetManuallyHidden(true);
                    FlushUi();
                    hideBridge.ToggleExpanded();
                    FlushUi();
                    var trayClickUnhideOk = !hideIsland.IsManuallyHidden
                        && hideIsland.Visibility == Visibility.Visible
                        && hideTray.HideIslandToggle.IsChecked == false;

                    // 模拟上次点击「设置…」后收起菜单（复用 HWND），校验逻辑焦点已清空、不再残留深色高亮
                    System.Windows.Input.FocusManager.SetFocusedElement(hideTray, hideTray.SettingsButton);
                    hideTray.HideMenu();
                    FlushUi();
                    var staleFocusCleared = !ReferenceEquals(
                        System.Windows.Input.FocusManager.GetFocusedElement(hideTray),
                        hideTray.SettingsButton)
                        && !hideTray.SettingsButton.IsKeyboardFocused;

                    Check("托盘「隐藏灵动岛」开关：0% CPU 暂隐、抗全屏/热键反跳、拨关恢复、召回同步与复弹零焦点残留",
                        initiallyVisible && hiddenOk && staysHidden && restoredOk && revealedOk && trayClickUnhideOk && staleFocusCleared,
                        $"init={initiallyVisible}, hide={hiddenOk}, stay={staysHidden}, restore={restoredOk}, reveal={revealedOk}, trayClick={trayClickUnhideOk}, focusCleared={staleFocusCleared}");
                }
                finally
                {
                    hideTray.CloseMenu();
                    hideIsland.Close();
                }

                staOk = true;
            }
            catch (Exception ex)
            {
                staDetail = ex.ToString();
            }
            finally
            {
                MotionPreferences.ReducedMotionOverrideForTest = prevReduced;
                Loc.SetLanguage(prevLang, notify: false);
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        Check("STA 真窗口生命周期全程无异常", staOk, staDetail);

        Console.WriteLine($"HoverAndGuideTests 结果：{pass} 通过，{fail} 失败");
        return fail == 0;
    }

    private static void FlushUi()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static void SaveElementPng2x(FrameworkElement elem, string outPath)
    {
        elem.UpdateLayout();
        var w = Math.Max(1, (int)Math.Ceiling(elem.ActualWidth));
        var h = Math.Max(1, (int)Math.Ceiling(elem.ActualHeight));
        const double scale = 2.0;
        var rtb = new RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new VisualBrush(elem), null, new Rect(0, 0, w, h));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outPath);
        enc.Save(fs);
    }

    private static void SaveRootOffscreen2x(FrameworkElement elem, double width, double height, string outPath)
    {
        elem.Measure(new Size(width, height));
        elem.Arrange(new Rect(0, 0, width, height));
        elem.UpdateLayout();
        const double scale = 2.0;
        var w = Math.Max(1, (int)Math.Ceiling(width));
        var h = Math.Max(1, (int)Math.Ceiling(height));
        var rtb = new RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new VisualBrush(elem), null, new Rect(0, 0, w, h));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outPath);
        enc.Save(fs);
    }
}
