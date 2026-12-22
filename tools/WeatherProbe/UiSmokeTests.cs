using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Core;
using Shima.Interop;
using Shima.Settings;
using Shima.Tray;

namespace WeatherProbe;

/// <summary>
/// 托盘弹出菜单（TrayMenuWindow）与设置窗口（SettingsWindow）的几何回归、STA 冒烟校验与 2x DPI 离屏截图工具。
/// </summary>
public static class UiSmokeTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 托盘弹层与设置窗口回归自检（TrayMenuWindow / TrayIconHost / SettingsWindow）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ---- 1. TrayMenuWindow.ComputeMenuCardBounds & ComputeWindowOrigin 多 DPI / 边界夹紧 ----
        {
            var cardSize = new Size(260, 440);
            var shadow = new Thickness(16, 12, 16, 20);

            // (a) 100% DPI 1920x1080 底部任务栏右下角：菜单应贴于工作区底边/右边内侧 8 DIP，不越界
            var work100 = new Rect(0, 0, 1920, 1040);
            var bottomRightCursor = new Point(1880, 1060);
            var brCard = TrayMenuWindow.ComputeMenuCardBounds(bottomRightCursor, work100, cardSize);
            var brOrigin = TrayMenuWindow.ComputeWindowOrigin(bottomRightCursor, work100, cardSize, shadow);
            var brOk = brCard.Right <= work100.Right - 8.0 + 1e-6
                && brCard.Bottom <= work100.Bottom - 8.0 + 1e-6
                && brCard.Left >= work100.Left + 8.0 - 1e-6
                && brCard.Top >= work100.Top + 8.0 - 1e-6
                && Math.Abs(brOrigin.X - (brCard.Left - shadow.Left)) < 1e-6
                && Math.Abs(brOrigin.Y - (brCard.Top - shadow.Top)) < 1e-6;

            // (b) 150% DPI 顶部任务栏左上角：光标落在上部 35% 内应改为向下展开，四边保持 >= 8 DIP 间距
            var work150TopBar = new Rect(0, 32, 1280, 688);
            var topLeftCursor = new Point(24, 16);
            var tlCard = TrayMenuWindow.ComputeMenuCardBounds(topLeftCursor, work150TopBar, cardSize);
            var tlOk = tlCard.Left >= work150TopBar.Left + 8.0 - 1e-6
                && tlCard.Top >= work150TopBar.Top + 8.0 - 1e-6
                && tlCard.Right <= work150TopBar.Right - 8.0 + 1e-6
                && tlCard.Bottom <= work150TopBar.Bottom - 8.0 + 1e-6;

            // (c) 200% DPI 窄屏右下角 + 极小工作区容错（不产出 NaN/Infinity）
            var work200 = new Rect(0, 0, 960, 500);
            var br200Card = TrayMenuWindow.ComputeMenuCardBounds(new Point(940, 520), work200, cardSize);
            var br200Ok = br200Card.Left >= 8.0 - 1e-6
                && br200Card.Top >= 8.0 - 1e-6
                && br200Card.Right <= work200.Right - 8.0 + 1e-6
                && br200Card.Bottom <= work200.Bottom - 8.0 + 1e-6;

            var tinyWork = new Rect(100, 50, 200, 300);
            var tinyCard = TrayMenuWindow.ComputeMenuCardBounds(new Point(150, 340), tinyWork, cardSize);
            var tinyOk = double.IsFinite(tinyCard.X) && double.IsFinite(tinyCard.Y)
                && tinyCard.Width == cardSize.Width && tinyCard.Height == cardSize.Height;

            Check("TrayMenuWindow.ComputeMenuCardBounds / ComputeWindowOrigin 多 DPI 与四边夹紧正确",
                brOk && tlOk && br200Ok && tinyOk,
                $"br={brCard} origin={brOrigin} (ok={brOk}), tl={tlCard} (ok={tlOk}), br200={br200Card} (ok={br200Ok}), tiny={tinyCard} (ok={tinyOk})");
        }

        // ---- 2. TrayIconHost.ShouldSuppressReopen 防右键二次重弹窗口 ----
        {
            var zeroDisabled = !TrayIconHost.ShouldSuppressReopen(0, 100);
            var negDisabled = !TrayIconHost.ShouldSuppressReopen(-5, 100);
            var at0Suppressed = TrayIconHost.ShouldSuppressReopen(10_000, 10_000);
            var at120Suppressed = TrayIconHost.ShouldSuppressReopen(10_000, 10_120);
            var at180Suppressed = TrayIconHost.ShouldSuppressReopen(10_000, 10_180);
            var at181Allowed = !TrayIconHost.ShouldSuppressReopen(10_000, 10_181);
            var backTickAllowed = !TrayIconHost.ShouldSuppressReopen(10_000, 9_999);

            Check("TrayIconHost.ShouldSuppressReopen 在 0..180ms 抑制重弹且越界/异常时间戳放行",
                zeroDisabled && negDisabled && at0Suppressed && at120Suppressed && at180Suppressed
                && at181Allowed && backTickAllowed,
                $"zero={zeroDisabled}, neg={negDisabled}, t0={at0Suppressed}, t120={at120Suppressed}, t180={at180Suppressed}, t181={at181Allowed}, back={backTickAllowed}");
        }

        // ---- 2b. TrayIconHost.IsRecoverablePopupShowException 托盘弹层异常恢复判据 ----
        {
            var visualTargetErr = TrayIconHost.IsRecoverablePopupShowException(
                new ArgumentException("The root Visual of a VisualTarget cannot have a parent."));
            var invalidOpErr = TrayIconHost.IsRecoverablePopupShowException(
                new InvalidOperationException("Cannot set Visibility or call Show after window has closed."));
            var unrelatedErr = !TrayIconHost.IsRecoverablePopupShowException(new NullReferenceException());

            Check("TrayIconHost.IsRecoverablePopupShowException 精准识别 VisualTarget/Window 异常且不误吞无关异常",
                visualTargetErr && invalidOpErr && unrelatedErr,
                $"arg={visualTargetErr}, invalidOp={invalidOpErr}, unrelatedRejected={unrelatedErr}");
        }

        // 连点次数超过全局 UI 崩溃循环阈值，构造失败应直接降级，不进入全局异常处理。
        {
            var attempts = 0;
            var discarded = 0;
            void MissingRibbon()
            {
                attempts++;
                throw new System.Windows.Markup.XamlParseException("PropertyPath",
                    new FileNotFoundException("System.Windows.Controls.Ribbon"));
            }

            var fallback = true;
            for (var i = 0; i < 10; i++)
                fallback &= !TrayIconHost.TryShowPopup(MissingRibbon, () => discarded++);
            Check("托盘菜单缺件时连续十次打开均降级，每次只尝试一次",
                fallback && attempts == 10 && discarded == 10, $"attempts={attempts}, discarded={discarded}");

            attempts = discarded = 0;
            var restored = TrayIconHost.TryShowPopup(() =>
            {
                if (++attempts == 1) throw new InvalidOperationException();
            }, () => discarded++);
            Check("托盘旧窗口无效时只重建一次", restored && attempts == 2 && discarded == 1,
                $"attempts={attempts}, discarded={discarded}");

            attempts = discarded = 0;
            var retryFailed = !TrayIconHost.TryShowPopup(() =>
            {
                if (attempts == 0) { attempts++; throw new ArgumentException(); }
                MissingRibbon();
            }, () => discarded++);
            Check("新建托盘窗口时缺件也能降级，致命异常不拦截",
                retryFailed && attempts == 2 && discarded == 2 &&
                !TrayIconHost.IsRecoverablePopupShowException(
                    new System.Windows.Markup.XamlParseException("fatal", new OutOfMemoryException())),
                $"attempts={attempts}, discarded={discarded}");
        }

        // ---- 3. STA 冒烟校验：TrayMenuWindow 与 SettingsWindow 状态同步、图标唯一、SegRoot 宽度非零 ----
        var staResults = RunStaSmokeChecks();
        foreach (var (name, ok, detail) in staResults)
            Check(name, ok, detail);

        Console.WriteLine($"结果：{pass} 通过，{fail} 失败");
        return fail == 0;
    }

    /// <summary>
    /// 离屏 2x DPI（192 DPI）无裁切渲染 TrayMenuWindow 与 SettingsWindow 全部页面为 PNG。
    /// </summary>
    public static bool RenderScreenshots(string outDir)
    {
        Console.WriteLine($"=== 2x DPI 离屏 UI 截图渲染 → {outDir} ===");
        Directory.CreateDirectory(outDir);

        var results = new List<(string Name, bool Ok, string Info)>();
        var sta = new Thread(() =>
        {
            try
            {
                EnsureWpfApplication();

                void RenderLanguagePack(UiLanguage lang, string suffix)
                {
                    Loc.SetLanguage(lang, notify: false);

                    // 1) tray-menu-normal{suffix}.png
                    {
                        var cfg = CreateSampleConfig(mediaEnabled: true, shelfEnabled: true, dotMode: false);
                        cfg.Language = lang;
                        var bridge = CreateSampleBridge(cfg, agyEnabled: true, autoStart: true, startMenu: true);
                        var menu = new TrayMenuWindow(bridge);
                        try
                        {
                            var size = menu.PrepareForRenderTest();
                            FlushDispatcher(DispatcherPriority.Loaded);
                            var fileName = $"tray-menu-normal{suffix}.png";
                            var path = Path.Combine(outDir, fileName);
                            var (ok, info) = RenderElementToPng(menu.RenderRoot, path, size.Width, size.Height, pad: 12, scale: 2.0);
                            results.Add((fileName, ok, info));
                        }
                        finally
                        {
                            menu.CloseMenu();
                        }
                    }

                    // 2) tray-menu-minimal{suffix}.png
                    {
                        var cfg = CreateSampleConfig(mediaEnabled: false, shelfEnabled: false, dotMode: true);
                        cfg.Language = lang;
                        var bridge = CreateSampleBridge(cfg, agyEnabled: false, autoStart: false, startMenu: false);
                        var menu = new TrayMenuWindow(bridge);
                        try
                        {
                            var size = menu.PrepareForRenderTest();
                            FlushDispatcher(DispatcherPriority.Loaded);
                            var fileName = $"tray-menu-minimal{suffix}.png";
                            var path = Path.Combine(outDir, fileName);
                            var (ok, info) = RenderElementToPng(menu.RenderRoot, path, size.Width, size.Height, pad: 12, scale: 2.0);
                            results.Add((fileName, ok, info));
                        }
                        finally
                        {
                            menu.CloseMenu();
                        }
                    }

                    // 3..7) SettingsWindow 5 tabs (Page 0..4)
                    {
                        var cfg = CreateSampleConfig(mediaEnabled: true, shelfEnabled: true, dotMode: false);
                        cfg.Language = lang;
                        cfg.AirPodsEnabled = true;
                        cfg.AirPodsEarDetection = true;
                        cfg.PulseEnabled = true;
                        cfg.LyricsEnabled = true;
                        cfg.LyricTranslation = LyricTranslationMode.Both;
                        cfg.LyricOffsetMs = -150;
                        cfg.LyricOffsetHeadphoneMs = -16;
                        cfg.SetTrackLyricOffsetMs("id:ncm:1890892652", 120);
                        cfg.SetTrackLyricOffsetMs("t:night dancer|imase", -80);
                        cfg.WeatherEnabled = true;
                        cfg.Latitude = 31.2304;
                        cfg.Longitude = 121.4737;
                        cfg.WeatherRegion = "上海市";

                        var sampleAudio = new AudioOutputState(
                            "sample-ap", "MirukuのAirPods", true, true, "sample-spk", "Speaker", false,
                            OutputLatencyMs: 184, LatencyProfileLabel: "AirPods (3rd Gen)", Transport: AudioTransportKind.BluetoothA2dp);
                        var sampleTrack = new TrackLyricOffsetTarget("id:ncm:1890892652", "Rrhar'il", "Team Grimoire");
                        var bridge = CreateSampleBridge(
                            cfg,
                            agyEnabled: true,
                            autoStart: true,
                            startMenu: true,
                            getAudioOutput: () => sampleAudio,
                            getCurrentTrackTarget: () => sampleTrack);
                        var win = new SettingsWindow(bridge);
                        try
                        {
                            (int Tab, string FileName)[] tabs =
                            [
                                (0, $"settings-tab0-general{suffix}.png"),
                                (1, $"settings-tab1-modules{suffix}.png"),
                                (2, $"settings-tab2-music{suffix}.png"),
                                (3, $"settings-tab3-weather{suffix}.png"),
                                (4, $"settings-tab4-hotkeys{suffix}.png"),
                                (5, $"settings-tab5-about{suffix}.png"),
                            ];

                            foreach (var (tab, fileName) in tabs)
                            {
                                win.SelectTabForTest(tab);
                                FlushDispatcher(DispatcherPriority.Loaded);
                                win.SelectTabForTest(tab);
                                var path = Path.Combine(outDir, fileName);
                                var (ok, info) = RenderElementToPng(win.RenderRoot, path, win.Width, win.Height, pad: 20, scale: 2.0);
                                results.Add((fileName, ok, info));

                                if (tab == 2)
                                {
                                    win.ContentScroll.ScrollToBottom();
                                    FlushDispatcher(DispatcherPriority.Loaded);
                                    var timingFile = $"settings-tab2-music-timing{suffix}.png";
                                    var timingPath = Path.Combine(outDir, timingFile);
                                    var (tOk, tInfo) = RenderElementToPng(win.RenderRoot, timingPath, win.Width, win.Height, pad: 20, scale: 2.0);
                                    results.Add((timingFile, tOk, tInfo));
                                }
                            }
                        }
                        finally
                        {
                            win.Close();
                        }
                    }
                }

                try
                {
                    RenderLanguagePack(UiLanguage.En, "");
                    RenderLanguagePack(UiLanguage.Zh, "-zh");
                }
                finally
                {
                    Loc.SetLanguage(UiLanguage.En, notify: false);
                }
            }
            catch (Exception ex)
            {
                results.Add(("STA UI 渲染无异常", false, ex.ToString()));
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(45_000))
            results.Add(("STA UI 渲染在 45s 内完成", false, "STA 线程超时"));

        var pass = 0;
        var fail = 0;
        foreach (var (name, ok, info) in results)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name} — {info}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} — {info}"); }
        }
        Console.WriteLine($"截图渲染结果：{pass} 成功，{fail} 失败");
        return fail == 0 && pass == 18;
    }

    private static List<(string Name, bool Ok, string Detail)> RunStaSmokeChecks()
    {
        var results = new List<(string Name, bool Ok, string Detail)>();
        var sta = new Thread(() =>
        {
            try
            {
                EnsureWpfApplication();
                {
                    var tmp = Directory.CreateTempSubdirectory("Shima-Settings-");
                    var file = Path.Combine(tmp.FullName, "settings.json");
                    var cfg = new AppConfig { PersistencePathOverride = file, SurfaceTheme = SurfaceThemeMode.Dark };
                    cfg.Save();
                    var bridge = CreateSampleBridge(cfg, false, false, false);
                    bridge.TryResetSection = section => App.TryResetSettingsCore(cfg, section);
                    bridge.TryResetAll = () => App.TryResetSettingsCore(cfg, null);
                    var previous = MotionPreferences.ReducedMotionOverrideForTest;
                    MotionPreferences.ReducedMotionOverrideForTest = true;
                    var win = new SettingsWindow(bridge);
                    try
                    {
                        win.SelectTabForTest(0);
                        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                            win.ResetPageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            results.Add(("Locked page reset rolls back and shows an error",
                                cfg.SurfaceTheme == SurfaceThemeMode.Dark && win.ResetPageFeedbackText.Text == Loc.Settings.ResetFailed,
                                win.ResetPageFeedbackText.Text));
                            cfg.Save();
                            results.Add(("Ordinary write failure is visible and retryable",
                                cfg.LastSaveError is not null && win.RetrySaveButton.Visibility == Visibility.Visible, "no retry"));
                        }
                        win.RetrySaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        results.Add(("A successful retry clears the save warning", cfg.LastSaveError is null &&
                            win.RetrySaveButton.Visibility == Visibility.Collapsed, "stale warning"));
                        var radio = win.GetSegmentButtonsForTest(win.ThemeSegRoot).First(x => x.IsChecked != true);
                        var peer = new System.Windows.Automation.Peers.RadioButtonAutomationPeer(radio);
                        ((System.Windows.Automation.Provider.ISelectionItemProvider)peer.GetPattern(
                            System.Windows.Automation.Peers.PatternInterface.SelectionItem)).Select();
                        results.Add(("UI Automation selection is committed once with reduced motion",
                            cfg.SurfaceTheme != SurfaceThemeMode.Dark && AppConfig.LoadFromFile(file).SurfaceTheme == cfg.SurfaceTheme &&
                            !win.IsPageSwapTransitionActive, "selection not committed"));
                        cfg.Latitude = 12.25; cfg.Longitude = 56; cfg.WeatherRegion = "Example";
                        cfg.TargetMonitorDeviceName = "ExampleDisplay";
                        cfg.SetTrackLyricOffsetMs("id:ncm:123456", 90);
                        var copy = Path.Combine(tmp.FullName, "share.json");
                        var exported = cfg.TryExportShareableToFile(copy, out var error);
                        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(copy));
                        string[] omitted = ["Latitude", "Longitude", "WeatherRegion", "TargetMonitorDeviceName",
                            "AgyAccountKeySalt", "AgyAccountAliases", "HiddenAgyAccountKeys", "TrackLyricOffsetsMs"];
                        results.Add(("Shared settings omit location, monitor, track history and account data",
                            exported && omitted.All(k => !json.RootElement.TryGetProperty(k, out _)) &&
                            json.RootElement.TryGetProperty("SurfaceTheme", out _), error ?? "unexpected field"));
                    }
                    finally
                    {
                        MotionPreferences.ReducedMotionOverrideForTest = previous;
                        win.Close();
                        cfg.Flush();
                        tmp.Delete(recursive: true);
                    }
                }

                // (a) TrayMenuWindow 正常态 vs 极简态 + 图标零重复
                {
                    var cfg = CreateSampleConfig(mediaEnabled: true, shelfEnabled: true, dotMode: false);
                    var agyOn = true;
                    var bridge = CreateSampleBridge(
                        cfg,
                        agyEnabled: agyOn,
                        autoStart: true,
                        startMenu: true,
                        getProvider: id => id == "agy-quota" ? agyOn : cfg.IsProviderEnabled(id));
                    var menu = new TrayMenuWindow(bridge);
                    try
                    {
                        var normalSize = menu.PrepareForRenderTest();
                        FlushDispatcher(DispatcherPriority.Loaded);

                        var fallback = TrayIconHost.CreateFallbackMenu(bridge);
                        results.Add(("简化菜单保留展开与退出",
                            fallback.Items.Count == 2 &&
                            Equals(((MenuItem)fallback.Items[0]).Header, Loc.Tray.ToggleExpand) &&
                            Equals(((MenuItem)fallback.Items[1]).Header, Loc.Tray.QuitShima),
                            $"items={fallback.Items.Count}"));

                        var glyphs = CollectVisiblePuaGlyphs(menu.RenderRoot);
                        var uniqueGlyphs = glyphs.Distinct().Count();
                        var normalOk = normalSize.Width == 292.0
                            && normalSize.Height > 220.0
                            && menu.BrandTitleText.Text == "Shima"
                            && menu.StatePillText.Text == "Pill"
                            && menu.ThemeAutoButton.IsChecked == true
                            && menu.AppearanceRow.Visibility == Visibility.Visible
                            && menu.HideIslandSection.Visibility == Visibility.Visible
                            && menu.HideIslandToggle.IsChecked == false
                            && menu.Backdrop.Data is not null
                            && glyphs.Count == 8
                            && uniqueGlyphs == glyphs.Count;

                        // 用真实模板启动按压和悬停动画，防止重新引入需要解析类型的属性路径。
                        var animationCount = 0;
                        var simplePaths = true;
                        foreach (var button in new[] { menu.ToggleExpandButton, menu.UpdateAvailableButton,
                                     menu.ExitButton })
                        {
                            button.ApplyTemplate();
                            foreach (TriggerBase trigger in button.Template.Triggers)
                            foreach (var action in trigger.EnterActions.Cast<TriggerAction>()
                                         .Concat(trigger.ExitActions.Cast<TriggerAction>()).OfType<BeginStoryboard>())
                            {
                                foreach (var animation in action.Storyboard.Children)
                                {
                                    simplePaths &= !Storyboard.GetTargetProperty(animation).Path.Contains('(');
                                    animationCount++;
                                }
                                action.Storyboard.Begin(button, button.Template);
                            }
                        }
                        menu.HideIslandToggle.ApplyTemplate();
                        foreach (TriggerBase trigger in menu.HideIslandToggle.Template.Triggers)
                        foreach (var action in trigger.EnterActions.Cast<TriggerAction>()
                                     .Concat(trigger.ExitActions.Cast<TriggerAction>()).OfType<BeginStoryboard>())
                        {
                            foreach (var animation in action.Storyboard.Children)
                                simplePaths &= !Storyboard.GetTargetProperty(animation).Path.Contains('(');
                        }
                        results.Add(("托盘按钮与开关模板的动画无需额外解析程序集",
                            simplePaths && animationCount == 12, $"animations={animationCount}"));

                        // 切到灵动点 + 深色外观，并验证「隐藏灵动岛」开关联动顶栏徽章
                        cfg.MediaEnabled = false;
                        cfg.ShelfEnabled = false;
                        cfg.DotMode = true;
                        cfg.SurfaceTheme = SurfaceThemeMode.Dark;
                        agyOn = false;
                        bridge.NotifyChanged();
                        var minimalSize = menu.PrepareForRenderTest();
                        FlushDispatcher(DispatcherPriority.Loaded);

                        var dotOk = menu.StatePillText.Text == "Dot"
                            && menu.ThemeDarkButton.IsChecked == true
                            && menu.HideIslandSection.Visibility == Visibility.Visible
                            && menu.HideIslandToggle.IsChecked == false;

                        bridge.ApplyIslandHidden(true);
                        _ = menu.PrepareForRenderTest();
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var hiddenEnOk = menu.HideIslandToggle.IsChecked == true
                            && menu.StatePillText.Text == "Hidden"
                            && menu.HideIslandLabel.Text == "Hide Island";

                        // 双语切换冒烟：切到中文后实时刷新托盘文案与状态徽章（含隐藏态），再恢复英文
                        var zhTrayOk = false;
                        try
                        {
                            Loc.SetLanguage(UiLanguage.Zh);
                            FlushDispatcher(DispatcherPriority.Loaded);
                            var zhHidden = menu.StatePillText.Text == "已隐藏"
                                && menu.HideIslandLabel.Text == "隐藏灵动岛"
                                && menu.ExitButtonLabel.Text == "退出 Shima";
                            bridge.ApplyIslandHidden(false);
                            FlushDispatcher(DispatcherPriority.Loaded);
                            var zhDot = menu.HideIslandToggle.IsChecked == false
                                && menu.StatePillText.Text == "灵动点";
                            cfg.DotMode = false;
                            bridge.NotifyChanged();
                            FlushDispatcher(DispatcherPriority.Loaded);
                            var zhPill = menu.StatePillText.Text == "胶囊态";
                            zhTrayOk = zhHidden && zhDot && zhPill;
                        }
                        finally
                        {
                            bridge.ApplyIslandHidden(false);
                            Loc.SetLanguage(UiLanguage.En);
                            FlushDispatcher(DispatcherPriority.Loaded);
                        }

                        results.Add((
                            "TrayMenuWindow STA 冒烟：G3 轮廓完整、8 枚图标零重复、三态外观与隐藏开关及 En↔Zh 实时同步",
                            normalOk && dotOk && hiddenEnOk && zhTrayOk,
                            $"normal={normalSize}(brand='{menu.BrandTitleText.Text}',pill='{menu.StatePillText.Text}',glyphs={glyphs.Count}/{uniqueGlyphs}), minimal={minimalSize}(dark={menu.ThemeDarkButton.IsChecked},hiddenEn={hiddenEnOk}), zh={zhTrayOk}"));
                    }
                    finally
                    {
                        menu.CloseMenu();
                    }
                }

                // (b) SettingsWindow 5 标签切换、功能模块过滤、SegRoot 非零宽度与音乐模块关闭联动
                {
                    var cfg = CreateSampleConfig(mediaEnabled: true, shelfEnabled: true, dotMode: false);
                    cfg.LyricTranslation = LyricTranslationMode.Both;
                    var bridge = CreateSampleBridge(cfg, agyEnabled: true, autoStart: true, startMenu: true);
                    var win = new SettingsWindow(bridge);
                    try
                    {
                        // 检查左侧 6 导航图标零重复（含 About）
                        var navGlyphs = new[]
                        {
                            win.NavGeneral.Tag as string ?? "",
                            win.NavModules.Tag as string ?? "",
                            win.NavMusic.Tag as string ?? "",
                            win.NavPlugins.Tag as string ?? "",
                            win.NavHotkeys.Tag as string ?? "",
                            win.NavAbout.Tag as string ?? "",
                        };
                        var navUniqueOk = navGlyphs.All(g => g.Length == 1) && navGlyphs.Distinct().Count() == 6;

                        var allTabsOk = true;
                        var modulesProviderCount = -1;
                        var segIndicatorW = 0.0;
                        var segIndicatorH = 0.0;
                        var switchesVisualOk = true;

                        static bool IsSwitchVisually(CheckBox box, bool expectedOn)
                        {
                            box.ApplyTemplate();
                            if (box.Template?.FindName("Track", box) is not Border track
                                || box.Template.FindName("Knob", box) is not Border knob
                                || track.Background is not SolidColorBrush bg)
                            {
                                return false;
                            }

                            return expectedOn
                                ? bg.Color.A >= 0xE0 && knob.HorizontalAlignment == HorizontalAlignment.Right
                                : bg.Color.A <= 0x50 && knob.HorizontalAlignment == HorizontalAlignment.Left;
                        }

                        for (var t = 0; t < 6; t++)
                        {
                            win.SelectTabForTest(t);
                            FlushDispatcher(DispatcherPriority.Loaded);
                            win.SelectTabForTest(t);

                            if (win.ActiveTabIndex != t || win.Backdrop.Data is null || win.ContentShell.Clip is null)
                                allTabsOk = false;

                            if (t == 0)
                            {
                                switchesVisualOk &= IsSwitchVisually(win.DotModeBox, expectedOn: false)
                                    && IsSwitchVisually(win.AutoStartBox, expectedOn: true)
                                    && IsSwitchVisually(win.StartMenuBox, expectedOn: true);
                            }
                            else if (t == 1)
                            {
                                modulesProviderCount = win.ProviderList.Children.Count;
                                switchesVisualOk &= IsSwitchVisually(win.MediaEnabledBox, expectedOn: true)
                                    && IsSwitchVisually(win.AgyQuotaBox, expectedOn: true)
                                    && IsSwitchVisually(win.WeatherBox, expectedOn: true);
                            }
                            else if (t == 2)
                            {
                                switchesVisualOk &= IsSwitchVisually(win.PulseBox, expectedOn: true)
                                    && IsSwitchVisually(win.LyricsBox, expectedOn: true)
                                    && IsSwitchVisually(win.LyricAutoLatencyBox, expectedOn: true);
                                var indicator = win.SegRoot.Children.OfType<Border>().FirstOrDefault();
                                if (indicator is not null)
                                {
                                    segIndicatorW = indicator.Width;
                                    segIndicatorH = indicator.Height;
                                }
                            }
                            else if (t == 3)
                            {
                                allTabsOk &= win.NavPlugins.IsChecked == true;
                            }
                        }

                        // 验证关闭 MediaEnabled 后 Page 3 横幅可见且子控件置灰禁用
                        cfg.MediaEnabled = false;
                        bridge.NotifyChanged();
                        win.SelectTabForTest(2);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var mediaDisabledUiOk = win.MediaDisabledBanner.Visibility == Visibility.Visible
                            && !win.MusicControlsPanel.IsEnabled
                            && win.MusicControlsPanel.Opacity < 0.6;

                        // 双语切换冒烟：切到中文验证标题、导航与双分段指示条重算，再恢复英文
                        var zhSettingsOk = false;
                        var langIndW = 0.0;
                        try
                        {
                            Loc.SetLanguage(UiLanguage.Zh);
                            FlushDispatcher(DispatcherPriority.Loaded);
                            win.SelectTabForTest(0);
                            FlushDispatcher(DispatcherPriority.Loaded);
                            win.SelectTabForTest(0);
                            langIndW = win.LangSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0.0;
                            win.SelectTabForTest(2);
                            FlushDispatcher(DispatcherPriority.Loaded);
                            win.SelectTabForTest(2);
                            var zhSegW = win.SegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0.0;
                            zhSettingsOk = win.Title == "Shima 设置"
                                && (win.NavGeneral.Content as string) == "通用"
                                && langIndW > 20.0
                                && zhSegW > 40.0;
                        }
                        finally
                        {
                            Loc.SetLanguage(UiLanguage.En);
                            FlushDispatcher(DispatcherPriority.Loaded);
                        }

                        results.Add((
                            "SettingsWindow STA 冒烟：6 页切换正常、导航图标零重复、胶囊开关 ON/OFF 视觉准确、系统提醒排除核心模块、SegRoot/LangSegRoot 白胶囊宽度>0 且 En↔Zh 联动生效",
                            navUniqueOk && allTabsOk && switchesVisualOk && modulesProviderCount == 4 && segIndicatorW > 40.0 && segIndicatorH > 16.0 && mediaDisabledUiOk && zhSettingsOk,
                            $"navUnique={navUniqueOk}, tabs={allTabsOk}, switchesVis={switchesVisualOk}, sysProviders={modulesProviderCount}, seg=({segIndicatorW:F1}x{segIndicatorH:F1}), langW={langIndW:F1}, mediaOffUi={mediaDisabledUiOk}, zh={zhSettingsOk}"));
                    }
                    finally
                    {
                        win.Close();
                    }
                }

                // (c) T14: SettingsWindow 无障碍 Name/HelpText（EN↔ZH）、Focusable/键盘操作（分段条/开关/工具栏/导航/无焦点陷阱）与 F11/Esc 全屏键流
                {
                    var prevLang = Loc.Current;
                    var cfg = CreateSampleConfig(mediaEnabled: true, shelfEnabled: true, dotMode: false);
                    cfg.IsReadOnly = true;
                    cfg.MonitorTarget = MonitorTargetMode.Specific;
                    cfg.ClipboardRetention = ClipboardRetentionMode.Custom;
                    cfg.FilesRetention = FilesRetentionMode.Custom;

                    var bridge = CreateSampleBridge(cfg, agyEnabled: true, autoStart: true, startMenu: true);
                    bridge.GetAgyAccountItems = () =>
                    [
                        new("k1", 1, "Main", IsActive: true, IsHidden: false, "G 5h 98%", null),
                        new("k2", 2, "Alt", IsActive: false, IsHidden: false, "G 5h 100%", null),
                        new("k3", 3, "Old", IsActive: false, IsHidden: true, "G 5h 100%", null),
                    ];
                    bridge.GetHiddenAgyAccountCount = () => 1;
                    bridge.GetUpdateSnapshot = () => new UpdateSnapshot(
                        UpdateStatus.Available,
                        "1.2.3",
                        new UpdateInfo(
                            "1.2.4",
                            "v1.2.4",
                            DateTimeOffset.UtcNow,
                            "https://example.com/release",
                            "新特性",
                            "New features",
                            new string('a', 64),
                            1024,
                            null,
                            0,
                            ["https://example.com/app.exe"],
                            IsPreview: false),
                        BytesReceived: 0,
                        TotalBytes: 0,
                        Progress: null,
                        ErrorCode: null,
                        ErrorDetail: null,
                        LastCheckedAt: DateTimeOffset.UtcNow,
                        IsSkipped: false);

                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    var win = new SettingsWindow(bridge);
                    try
                    {
                        var src = new TestPresentationSource(win.RenderRoot);

                        static bool HasA11yName(DependencyObject obj)
                            => !string.IsNullOrWhiteSpace(AutomationProperties.GetName(obj));

                        static bool IsInteractiveReady(Control ctrl)
                            => ctrl.Focusable && HasA11yName(ctrl);

                        var enNamesOk = HasA11yName(win)
                            && IsInteractiveReady(win.NavGeneral)
                            && IsInteractiveReady(win.NavModules)
                            && IsInteractiveReady(win.NavMusic)
                            && IsInteractiveReady(win.NavPlugins)
                            && IsInteractiveReady(win.NavHotkeys)
                            && IsInteractiveReady(win.NavAbout)
                            && IsInteractiveReady(win.ResetAllButton)
                            && IsInteractiveReady(win.ResetPageButton)
                            && IsInteractiveReady(win.FullScreenButton)
                            && IsInteractiveReady(win.CloseButton);

                        win.SelectTabForTest(0);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        Grid[] tab0Segs = [win.LangSegRoot, win.ThemeSegRoot, win.MonitorTargetSegRoot, win.IslandScaleSegRoot, win.FullscreenBehaviorSegRoot];
                        enNamesOk &= IsInteractiveReady(win.LivePreviewStage)
                            && IsInteractiveReady(win.DotModeBox)
                            && IsInteractiveReady(win.ResetPositionButton)
                            && IsInteractiveReady(win.MonitorSelectCombo)
                            && IsInteractiveReady(win.AutoStartBox)
                            && IsInteractiveReady(win.StartMenuBox)
                            && tab0Segs.All(seg =>
                            {
                                var btns = win.GetSegmentButtonsForTest(seg);
                                return btns.Count >= 2 && btns.All(b => b.Focusable && b.FocusVisualStyle is not null && HasA11yName(b));
                            });

                        win.SelectTabForTest(1);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var upBtns = win.GetToolbarMoveUpButtonsForTest();
                        var downBtns = win.GetToolbarMoveDownButtonsForTest();
                        var visSwitches = win.GetToolbarVisibilitySwitchesForTest();
                        var aliasBoxes = win.GetAgyAliasBoxesForTest();
                        var removeBtns = win.GetAgyRemoveButtonsForTest();
                        var restoreSingles = win.GetAgyRestoreSingleButtonsForTest();
                        enNamesOk &= IsInteractiveReady(win.MediaEnabledBox)
                            && IsInteractiveReady(win.AgyQuotaBox)
                            && IsInteractiveReady(win.AgyRestoreHiddenButton)
                            && IsInteractiveReady(win.AgySyncToolButton)
                            && IsInteractiveReady(win.WeatherBox)
                            && IsInteractiveReady(win.AirPodsModuleBox)
                            && IsInteractiveReady(win.ShelfModuleBox)
                            && IsInteractiveReady(win.ClipCustomRetentionBox)
                            && IsInteractiveReady(win.ClipCustomUnitButton)
                            && IsInteractiveReady(win.FilesCustomRetentionBox)
                            && IsInteractiveReady(win.FilesCustomUnitButton)
                            && IsInteractiveReady(win.ToolbarResetOrderButton)
                            && win.GetSegmentButtonsForTest(win.ClipRetentionSegRoot).All(IsInteractiveReady)
                            && win.GetSegmentButtonsForTest(win.FilesRetentionSegRoot).All(IsInteractiveReady)
                            && upBtns.Count > 0 && upBtns.All(IsInteractiveReady)
                            && downBtns.Count > 0 && downBtns.All(IsInteractiveReady)
                            && visSwitches.Count > 0 && visSwitches.All(s => s.Focusable && s.FocusVisualStyle is not null && HasA11yName(s))
                            && aliasBoxes.Count > 0 && aliasBoxes.All(IsInteractiveReady)
                            && removeBtns.Count > 0 && removeBtns.All(IsInteractiveReady)
                            && restoreSingles.Count > 0 && restoreSingles.All(IsInteractiveReady);

                        win.SelectTabForTest(2);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        enNamesOk &= IsInteractiveReady(win.EnableMediaQuickButton)
                            && IsInteractiveReady(win.PulseBox)
                            && IsInteractiveReady(win.EarDetectionBox)
                            && IsInteractiveReady(win.IgnoreBrowserMediaBox)
                            && IsInteractiveReady(win.BackgroundMusicOrbBox)
                            && IsInteractiveReady(win.LyricsBox)
                            && IsInteractiveReady(win.LyricAutoLatencyBox)
                            && win.GetSegmentButtonsForTest(win.SegRoot).All(IsInteractiveReady)
                            && IsInteractiveReady(win.LyricOffsetSlider)
                            && IsInteractiveReady(win.LyricOffsetBox)
                            && IsInteractiveReady(win.LyricOffsetHeadphoneSlider)
                            && IsInteractiveReady(win.LyricOffsetHeadphoneBox)
                            && IsInteractiveReady(win.LyricOffsetHeadphoneResetButton);

                        win.SelectTabForTest(1);
                        win.WeatherDrawer.IsExpanded = true;
                        FlushDispatcher(DispatcherPriority.Loaded);
                        enNamesOk &= IsInteractiveReady(win.WeatherBox)
                            && IsInteractiveReady(win.LatBox)
                            && IsInteractiveReady(win.LonBox)
                            && IsInteractiveReady(win.DetectButton)
                            && IsInteractiveReady(win.RegionBox);

                        win.SelectTabForTest(4);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var hotkeyTabPassThrough = !RaiseKey(win.ExpandHotkeyBox, src, Keyboard.PreviewKeyDownEvent, Key.Tab).Handled;
                        enNamesOk &= IsInteractiveReady(win.ExpandHotkeyBox)
                            && IsInteractiveReady(win.DotHotkeyBox)
                            && hotkeyTabPassThrough;

                        win.SelectTabForTest(5);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        enNamesOk &= IsInteractiveReady(win.UpdatePreviewButton)
                            && IsInteractiveReady(win.UpdateCheckButton)
                            && IsInteractiveReady(win.UpdateNowButton)
                            && IsInteractiveReady(win.UpdateSkipButton)
                            && IsInteractiveReady(win.AutoCheckUpdatesBox)
                            && IsInteractiveReady(win.ClearClipboardButton)
                            && IsInteractiveReady(win.ClearFilesButton)
                            && IsInteractiveReady(win.ClearRecentMediaButton)
                            && IsInteractiveReady(win.OpenConfigFolderButton)
                            && IsInteractiveReady(win.ExportConfigButton)
                            && IsInteractiveReady(win.ImportConfigButton)
                            && win.GetSegmentButtonsForTest(win.FeedbackCategorySegRoot).All(IsInteractiveReady)
                            && IsInteractiveReady(win.FeedbackMessageBox)
                            && IsInteractiveReady(win.FeedbackContactBox)
                            && IsInteractiveReady(win.FeedbackIncludeEnvBox)
                            && IsInteractiveReady(win.FeedbackSubmitButton)
                            && IsInteractiveReady(win.AboutMyRepoButton)
                            && IsInteractiveReady(win.AboutWebsiteButton)
                            && IsInteractiveReady(win.AboutLicenseButton);

                        var enPreviewName = AutomationProperties.GetName(win.LivePreviewStage);
                        var enThemeFirst = AutomationProperties.GetName(win.GetSegmentButtonsForTest(win.ThemeSegRoot)[0]);

                        // 切到中文验证全部 UIA Name 同步刷新
                        Loc.SetLanguage(UiLanguage.Zh);
                        FlushDispatcher(DispatcherPriority.Loaded);

                        var zhPreviewName = AutomationProperties.GetName(win.LivePreviewStage);
                        var zhThemeFirst = AutomationProperties.GetName(win.GetSegmentButtonsForTest(win.ThemeSegRoot)[0]);
                        var zhNamesOk = AutomationProperties.GetName(win) == "Shima 设置"
                            && AutomationProperties.GetName(win.NavGeneral) == Loc.Settings.NavGeneral
                            && AutomationProperties.GetName(win.ClearClipboardButton) == Loc.Settings.ClearClipboardButton
                            && !string.IsNullOrWhiteSpace(zhPreviewName)
                            && !string.Equals(enPreviewName, zhPreviewName, StringComparison.Ordinal)
                            && !string.Equals(enThemeFirst, zhThemeFirst, StringComparison.Ordinal)
                            && HasA11yName(win.GetToolbarMoveUpButtonsForTest()[0])
                            && HasA11yName(win.GetToolbarVisibilitySwitchesForTest()[0]);

                        // 键盘交互：分段条 Left/Right/Up/Down/Enter/Space + Switch Enter/Space + CompactSwitch Enter/Space + Nav Enter
                        Loc.SetLanguage(UiLanguage.En);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        win.SelectTabForTest(0);
                        FlushDispatcher(DispatcherPriority.Loaded);

                        var themeBtns = win.GetSegmentButtonsForTest(win.ThemeSegRoot);
                        RaiseKey(themeBtns[0], src, Keyboard.KeyDownEvent, Key.Right);
                        var segRight = cfg.SurfaceTheme == SurfaceThemeMode.Dark && themeBtns[1].IsChecked == true;
                        RaiseKey(themeBtns[1], src, Keyboard.KeyDownEvent, Key.Down);
                        var segDown = cfg.SurfaceTheme == SurfaceThemeMode.Light && themeBtns[2].IsChecked == true;
                        RaiseKey(themeBtns[2], src, Keyboard.KeyDownEvent, Key.Left);
                        var segLeft = cfg.SurfaceTheme == SurfaceThemeMode.Dark && themeBtns[1].IsChecked == true;
                        RaiseKey(themeBtns[1], src, Keyboard.KeyDownEvent, Key.Up);
                        var segUp = cfg.SurfaceTheme == SurfaceThemeMode.Auto && themeBtns[0].IsChecked == true;
                        RaiseKey(themeBtns[2], src, Keyboard.KeyDownEvent, Key.Enter);
                        var segEnter = cfg.SurfaceTheme == SurfaceThemeMode.Light;
                        RaiseKey(themeBtns[0], src, Keyboard.KeyDownEvent, Key.Space);
                        var segSpace = cfg.SurfaceTheme == SurfaceThemeMode.Auto;

                        RaiseKey(win.DotModeBox, src, Keyboard.KeyDownEvent, Key.Enter);
                        var dotEnterOn = cfg.DotMode;
                        RaiseKey(win.DotModeBox, src, Keyboard.PreviewKeyDownEvent, Key.Space);
                        var dotSpaceOff = !cfg.DotMode;

                        RaiseKey(win.LivePreviewStage, src, Keyboard.KeyDownEvent, Key.Enter);

                        RaiseKey(win.NavModules, src, Keyboard.KeyDownEvent, Key.Enter);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var navEnterOk = win.ActiveTabIndex == 1;

                        win.SelectTabForTest(1);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var firstToolbarToggle = win.GetToolbarVisibilitySwitchesForTest()[0];
                        var beforeVis = firstToolbarToggle.IsChecked == true;
                        RaiseKey(firstToolbarToggle, src, Keyboard.KeyDownEvent, Key.Enter);
                        var compactEnterOk = firstToolbarToggle.IsChecked == !beforeVis;
                        RaiseKey(firstToolbarToggle, src, Keyboard.PreviewKeyDownEvent, Key.Space);
                        var compactSpaceOk = firstToolbarToggle.IsChecked == beforeVis;

                        // F11 进入全屏 -> 首次 Esc 仅退出全屏不关窗 -> 再次 Esc 关闭窗口
                        RaiseKey(win, src, Keyboard.PreviewKeyDownEvent, Key.F11);
                        var f11EnterOk = win.IsFullScreen
                            && !win.IsClosedForTest
                            && AutomationProperties.GetName(win.FullScreenButton) == Loc.Settings.ExitFullScreenTooltip;
                        RaiseKey(win, src, Keyboard.PreviewKeyDownEvent, Key.Escape);
                        var escExitFsOk = !win.IsFullScreen
                            && !win.IsClosedForTest
                            && AutomationProperties.GetName(win.FullScreenButton) == Loc.Settings.FullScreenTooltip;
                        RaiseKey(win, src, Keyboard.PreviewKeyDownEvent, Key.Escape);
                        var escCloseOk = win.IsClosedForTest;

                        var keyboardOk = segRight && segDown && segLeft && segUp && segEnter && segSpace
                            && dotEnterOn && dotSpaceOff && navEnterOk && compactEnterOk && compactSpaceOk
                            && f11EnterOk && escExitFsOk && escCloseOk;

                        results.Add((
                            "SettingsWindow T14 STA：EN/ZH 双语无障碍名称、动态控件 Focusable=True、分段/开关键盘激活与 F11/Esc 路径完整",
                            enNamesOk && zhNamesOk && keyboardOk,
                            $"enNames={enNamesOk}, zhNames={zhNamesOk}, seg=({segRight},{segDown},{segLeft},{segUp},{segEnter},{segSpace}), dot=({dotEnterOn},{dotSpaceOff}), nav={navEnterOk}, compact=({compactEnterOk},{compactSpaceOk}), fs=({f11EnterOk},{escExitFsOk},{escCloseOk})"));
                    }
                    finally
                    {
                        if (!win.IsClosedForTest) win.Close();
                        Loc.SetLanguage(prevLang, notify: false);
                        FlushDispatcher(DispatcherPriority.Loaded);
                    }
                }

                // (d) F02-UI: 诚实清空失败/重试回执 + 配置导入告警信息展示
                {
                    var prevLang = Loc.Current;
                    var cfg = CreateSampleConfig(mediaEnabled: true, shelfEnabled: true, dotMode: false);
                    cfg.IsReadOnly = true;

                    var clearClipOk = false;
                    var clearFilesOk = false;
                    var clearRecentOk = false;
                    var importResult = ConfigTransferResult.Ok;

                    var bridge = CreateSampleBridge(cfg, agyEnabled: true, autoStart: true, startMenu: true);
                    bridge.TryClearClipboardHistory = () => clearClipOk;
                    bridge.TryClearFileShelf = () => clearFilesOk;
                    bridge.TryClearRecentMediaHistory = () => clearRecentOk;
                    bridge.ImportConfig = _ => importResult;

                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    var win = new SettingsWindow(bridge);
                    try
                    {
                        win.SelectTabForTest(5);
                        FlushDispatcher(DispatcherPriority.Loaded);

                        static Color ColorOf(Brush brush)
                            => brush is SolidColorBrush scb ? scb.Color : Colors.Transparent;

                        // 1) 清空失败时不显示成功文案，报红并可继续重试
                        win.ClearClipboardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        win.ClearClipboardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var failClipC = ColorOf(win.DataClearFeedbackText.Foreground);
                        var enFailText = win.DataClearFeedbackText.Text;
                        var clipFailOk = win.DataClearFeedbackText.Visibility == Visibility.Visible
                            && !string.IsNullOrWhiteSpace(enFailText)
                            && string.Equals(enFailText, Loc.Settings.ClearDataFailed, StringComparison.Ordinal)
                            && failClipC.R > failClipC.G
                            && string.Equals(win.ClearClipboardButton.Content as string, Loc.Settings.ClearClipboardButton, StringComparison.Ordinal);

                        // 切换中文后失败提示同步切换为中文且与英文不同
                        Loc.SetLanguage(UiLanguage.Zh);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var zhFailText = win.DataClearFeedbackText.Text;
                        var clipFailZhOk = string.Equals(zhFailText, Loc.Settings.ClearDataFailed, StringComparison.Ordinal)
                            && !string.Equals(enFailText, zhFailText, StringComparison.Ordinal);
                        Loc.SetLanguage(UiLanguage.En);
                        FlushDispatcher(DispatcherPriority.Loaded);

                        // 解锁后重试清空剪贴板、文件板、最近播放均应先败后成
                        clearClipOk = true;
                        win.ClearClipboardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        win.ClearClipboardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var okClipC = ColorOf(win.DataClearFeedbackText.Foreground);
                        var clipRetryOk = string.Equals(win.DataClearFeedbackText.Text, Loc.Settings.ClearClipboardDone, StringComparison.Ordinal)
                            && okClipC.G > okClipC.R;

                        win.ClearFilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        win.ClearFilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var filesFailOk = string.Equals(win.DataClearFeedbackText.Text, Loc.Settings.ClearDataFailed, StringComparison.Ordinal);
                        clearFilesOk = true;
                        win.ClearFilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        win.ClearFilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var filesRetryOk = string.Equals(win.DataClearFeedbackText.Text, Loc.Settings.ClearFilesDone, StringComparison.Ordinal);

                        win.ClearRecentMediaButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        win.ClearRecentMediaButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var recentFailOk = string.Equals(win.DataClearFeedbackText.Text, Loc.Settings.ClearDataFailed, StringComparison.Ordinal);
                        clearRecentOk = true;
                        win.ClearRecentMediaButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        win.ClearRecentMediaButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var recentRetryOk = string.Equals(win.DataClearFeedbackText.Text, Loc.Settings.ClearRecentMediaDone, StringComparison.Ordinal);

                        // 2) 配置导入带 WarningMessage 时以琥珀警告态展示，不吞掉警告
                        const string warningText = "Hotkey Ctrl+Shift+Space could not be registered.";
                        importResult = ConfigTransferResult.OkWithWarning(warningText);
                        var warnRes = win.ImportConfigFromPathForTest("mock-import.json");
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var warnC = ColorOf(win.ConfigTransferFeedbackText.Foreground);
                        var warnShownOk = warnRes.Success
                            && win.ConfigTransferFeedbackText.Visibility == Visibility.Visible
                            && win.ConfigTransferFeedbackText.Text.Contains(warningText, StringComparison.Ordinal)
                            && warnC.R > warnC.G && warnC.G > warnC.B;

                        importResult = ConfigTransferResult.Ok;
                        var cleanRes = win.ImportConfigFromPathForTest("mock-import.json");
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var okImpC = ColorOf(win.ConfigTransferFeedbackText.Foreground);
                        var cleanImportOk = cleanRes.Success
                            && string.Equals(win.ConfigTransferFeedbackText.Text, Loc.Settings.ImportConfigDone, StringComparison.Ordinal)
                            && okImpC.G > okImpC.R;

                        results.Add((
                            "SettingsWindow F02-UI STA：清空失败诚实提示与可重试、语言同步及配置导入 WarningMessage 清晰展示",
                            clipFailOk && clipFailZhOk && clipRetryOk && filesFailOk && filesRetryOk && recentFailOk && recentRetryOk && warnShownOk && cleanImportOk,
                            $"clip=({clipFailOk},{clipFailZhOk},{clipRetryOk}), files=({filesFailOk},{filesRetryOk}), recent=({recentFailOk},{recentRetryOk}), importWarn={warnShownOk}, importClean={cleanImportOk}"));
                    }
                    finally
                    {
                        if (!win.IsClosedForTest) win.Close();
                        Loc.SetLanguage(prevLang, notify: false);
                        FlushDispatcher(DispatcherPriority.Loaded);
                    }
                }

                // (e) 自适应耳机延迟开关 + 耳机微调一键归零按钮 STA 交互与 EN/ZH 实时同步
                {
                    var prevLang = Loc.Current;
                    var cfg = CreateSampleConfig(mediaEnabled: true, shelfEnabled: true, dotMode: false);
                    cfg.IsReadOnly = true;
                    cfg.LyricAutoLatencyEnabled = true;
                    cfg.LyricOffsetHeadphoneMs = -16;

                    var airPodsOut = new AudioOutputState(
                        "id-ap", "MirukuのAirPods", true, true, "id-spk", "Speaker", false,
                        OutputLatencyMs: 184, LatencyProfileLabel: "AirPods (3rd Gen)", Transport: AudioTransportKind.BluetoothA2dp);
                    var bridge = CreateSampleBridge(cfg, agyEnabled: true, autoStart: true, startMenu: true, getAudioOutput: () => airPodsOut);

                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    var win = new SettingsWindow(bridge);
                    try
                    {
                        win.SelectTabForTest(2);
                        FlushDispatcher(DispatcherPriority.Loaded);

                        static Color ColorOf(Brush brush)
                            => brush is SolidColorBrush scb ? scb.Color : Colors.Transparent;

                        var initDot = ColorOf(win.LyricAutoLatencyDot.Background);
                        var initOk = win.LyricAutoLatencyBox.IsChecked == true
                            && win.LyricAutoLatencyText.Text.Contains("Matched AirPods (3rd Gen)", StringComparison.Ordinal)
                            && win.LyricAutoLatencyText.Text.Contains("+184 ms", StringComparison.Ordinal)
                            && initDot.G > initDot.R
                            && win.LyricOffsetHintText.Text == Loc.Settings.LyricOffsetCardHint
                            && win.LyricOffsetHeadphoneResetButton.Visibility == Visibility.Visible;

                        // 点击「归零」按钮 -> 偏移清零并自动收起按钮
                        win.LyricOffsetHeadphoneResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var resetOk = cfg.LyricOffsetHeadphoneMs == 0
                            && (int)Math.Round(win.LyricOffsetHeadphoneSlider.Value) == 0
                            && win.LyricOffsetHeadphoneBox.Text == "0"
                            && win.LyricOffsetHeadphoneResetButton.Visibility == Visibility.Collapsed;

                        // 拖动滑块改为非 0 -> 按钮重新浮现
                        win.LyricOffsetHeadphoneSlider.Value = 45;
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var sliderShowOk = cfg.LyricOffsetHeadphoneMs == 45
                            && win.LyricOffsetHeadphoneBox.Text == "45"
                            && win.LyricOffsetHeadphoneResetButton.Visibility == Visibility.Visible;

                        // 关闭「自适应耳机延迟」开关 -> 状态行变为 Adaptive off (0 ms)，圆点转灰，提示切为手动模式
                        win.LyricAutoLatencyBox.IsChecked = false;
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var offDot = ColorOf(win.LyricAutoLatencyDot.Background);
                        var toggleOffEnOk = !cfg.LyricAutoLatencyEnabled
                            && win.LyricAutoLatencyText.Text.Contains("Adaptive off (0 ms)", StringComparison.Ordinal)
                            && !win.LyricAutoLatencyText.Text.Contains("+184 ms", StringComparison.Ordinal)
                            && Math.Abs(offDot.R - offDot.G) < 12
                            && win.LyricOffsetHintText.Text == Loc.Settings.LyricOffsetManualCardHint;

                        // 切换中文并重新开启自适应 -> 双语实时刷新且恢复绿点与 184 ms 状态
                        Loc.SetLanguage(UiLanguage.Zh);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var zhOffOk = (win.LyricAutoLatencyBox.Content as string) == "自动对齐耳机歌词"
                            && (win.LyricOffsetHeadphoneResetButton.Content as string) == "归零"
                            && win.LyricAutoLatencyText.Text.Contains("已关闭自适应（0 ms）", StringComparison.Ordinal)
                            && win.LyricOffsetHintText.Text == Loc.Settings.LyricOffsetManualCardHint;

                        win.LyricAutoLatencyBox.IsChecked = true;
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var onDot = ColorOf(win.LyricAutoLatencyDot.Background);
                        var toggleOnZhOk = cfg.LyricAutoLatencyEnabled
                            && win.LyricAutoLatencyText.Text.Contains("自动补偿 184 ms", StringComparison.Ordinal)
                            && onDot.G > onDot.R
                            && win.LyricOffsetHintText.Text == Loc.Settings.LyricOffsetCardHint;

                        results.Add((
                            "SettingsWindow STA：自适应耳机延迟开关、耳机微调一键归零按钮与 EN/ZH 状态行实时联动",
                            initOk && resetOk && sliderShowOk && toggleOffEnOk && zhOffOk && toggleOnZhOk,
                            $"init={initOk}, reset={resetOk}, slider={sliderShowOk}, offEn={toggleOffEnOk}, zhOff={zhOffOk}, onZh={toggleOnZhOk}"));
                    }
                    finally
                    {
                        if (!win.IsClosedForTest) win.Close();
                        Loc.SetLanguage(prevLang, notify: false);
                        FlushDispatcher(DispatcherPriority.Loaded);
                    }
                }

                // 测试 9：设置页「关于」意见反馈卡片离线提交流程、校验、占位符、并发锁与语言联动
                {
                    var prevLang = Loc.Current;
                    var cfg = CreateSampleConfig(mediaEnabled: true, shelfEnabled: true, dotMode: false);
                    var received = new List<FeedbackSubmission>();
                    Func<FeedbackSubmission, CancellationToken, Task<FeedbackSubmitResult>>? submitMock = null;
                    var bridge = CreateSampleBridge(cfg, agyEnabled: false, autoStart: false, startMenu: false);
                    bridge.SubmitFeedback = (sub, ct) =>
                    {
                        received.Add(sub);
                        return submitMock is not null
                            ? submitMock(sub, ct)
                            : Task.FromResult(new FeedbackSubmitResult(true, FeedbackErrorKind.None));
                    };

                    Loc.SetLanguage(UiLanguage.Zh, notify: false);
                    var win = new SettingsWindow(bridge);
                    try
                    {
                        win.SelectTabForTest(5);
                        FlushDispatcher(DispatcherPriority.Loaded);

                        // 1) 短于 5 字被本地拦截，不触发提交回调
                        win.FeedbackMessageBox.Text = "太短";
                        win.SubmitFeedbackForTestAsync().GetAwaiter().GetResult();
                        var shortBlockedOk = received.Count == 0
                            && win.FeedbackStatusText.Visibility == Visibility.Visible
                            && win.FeedbackStatusText.Text == Loc.Settings.FeedbackErrorTooShort
                            && win.FeedbackMessagePlaceholderText.Visibility == Visibility.Collapsed
                            && win.FeedbackCharCountText.Text == "2 / 3000";

                        // 2) 切换类别为「功能建议」、填写正文与联系方式、关闭附带环境，并校验提交中忙碌锁与成功后清空草稿
                        var catBtns = win.GetSegmentButtonsForTest(win.FeedbackCategorySegRoot);
                        catBtns[1].IsChecked = true;
                        win.FeedbackMessageBox.Text = "希望设置页增加直投开发者邮箱的意见反馈功能";
                        win.FeedbackContactBox.Text = "tester@example.com";
                        win.FeedbackIncludeEnvBox.IsChecked = false;

                        var pendingTcs = new TaskCompletionSource<FeedbackSubmitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                        submitMock = (_, _) => pendingTcs.Task;

                        var submitTask = win.SubmitFeedbackForTestAsync();
                        var busyGuardOk = !win.FeedbackSubmitButton.IsEnabled
                            && (win.FeedbackSubmitButton.Content as string) == Loc.Settings.FeedbackSubmittingButton
                            && !win.FeedbackMessageBox.IsEnabled;

                        pendingTcs.SetResult(new FeedbackSubmitResult(true, FeedbackErrorKind.None));
                        var deadline = Environment.TickCount64 + 5000;
                        while (!submitTask.IsCompleted && Environment.TickCount64 < deadline)
                        {
                            FlushDispatcher(DispatcherPriority.Background);
                            Thread.Sleep(5);
                        }
                        submitTask.GetAwaiter().GetResult();

                        var successOk = received.Count == 1
                            && received[0].Category == FeedbackCategory.Feature
                            && received[0].Message == "希望设置页增加直投开发者邮箱的意见反馈功能"
                            && received[0].Contact == "tester@example.com"
                            && !received[0].IncludeEnvironment
                            && string.IsNullOrEmpty(win.FeedbackMessageBox.Text)
                            && win.FeedbackMessagePlaceholderText.Visibility == Visibility.Visible
                            && win.FeedbackCharCountText.Text == "0 / 3000"
                            && win.FeedbackSubmitButton.IsEnabled
                            && win.FeedbackStatusText.Visibility == Visibility.Visible
                            && win.FeedbackStatusText.Text == Loc.Settings.FeedbackSentSuccess;

                        // 切换英文时成功提示与标题同步刷新
                        Loc.SetLanguage(UiLanguage.En);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var langSyncOk = win.FeedbackStatusText.Text == Loc.Settings.FeedbackSentSuccess
                            && win.FeedbackSectionTitleText.Text == Loc.Settings.FeedbackSectionTitle;

                        // 3) 429 限流与网络错误均保留用户草稿不丢失
                        const string draft = "Preserve this draft text when rate limited.";
                        win.FeedbackMessageBox.Text = draft;
                        submitMock = (_, _) => Task.FromResult(new FeedbackSubmitResult(false, FeedbackErrorKind.RateLimited, "rate_limited", 55));
                        win.SubmitFeedbackForTestAsync().GetAwaiter().GetResult();
                        var rateLimitDraftOk = win.FeedbackMessageBox.Text == draft
                            && win.FeedbackStatusText.Visibility == Visibility.Visible
                            && win.FeedbackStatusText.Text.Contains("55", StringComparison.Ordinal);

                        submitMock = (_, _) => Task.FromResult(new FeedbackSubmitResult(false, FeedbackErrorKind.NetworkError, "HttpRequestException"));
                        win.SubmitFeedbackForTestAsync().GetAwaiter().GetResult();
                        var netErrDraftOk = win.FeedbackMessageBox.Text == draft
                            && win.FeedbackStatusText.Text == Loc.Settings.FeedbackErrorNetwork;

                        results.Add((
                            "SettingsWindow STA：关于页意见反馈卡片校验、忙碌锁、离线提交与错误保留草稿",
                            shortBlockedOk && busyGuardOk && successOk && langSyncOk && rateLimitDraftOk && netErrDraftOk,
                            $"short={shortBlockedOk}, busy={busyGuardOk}, ok={successOk}, lang={langSyncOk}, rate429={rateLimitDraftOk}, net={netErrDraftOk}"));

                        // Wave 2.3d：DPI 分档预览解码宽度 + CacheOption=OnLoad + 关闭释放引用
                        var tierOk = SettingsWindow.ResolvePreviewDecodePixelWidth(1.0) == 600
                            && SettingsWindow.ResolvePreviewDecodePixelWidth(1.25) == 720
                            && SettingsWindow.ResolvePreviewDecodePixelWidth(1.5) == 860
                            && SettingsWindow.ResolvePreviewDecodePixelWidth(2.0) == 1170
                            && SettingsWindow.ResolvePreviewDecodePixelWidth(double.NaN) == 600
                            && SettingsWindow.ResolvePreviewDecodePixelWidth(0.0) == 600;
                        var expectedW = SettingsWindow.ResolvePreviewDecodePixelWidth(VisualTreeHelper.GetDpi(win).DpiScaleX);
                        var dayBmp = win.DayStageBrush.ImageSource as BitmapImage;
                        var nightBmp = win.NightStageBrush.ImageSource as BitmapImage;
                        var iconBmp = win.SidebarMiniIsland.Source as BitmapImage;
                        var loadedOk = dayBmp is { IsFrozen: true, CacheOption: BitmapCacheOption.OnLoad }
                            && nightBmp is { IsFrozen: true, CacheOption: BitmapCacheOption.OnLoad }
                            && dayBmp.PixelWidth == expectedW
                            && nightBmp.PixelWidth == expectedW
                            && iconBmp is { CacheOption: BitmapCacheOption.OnLoad };
                        win.Close();
                        var clearedOnClose = win.DayStageBrush.ImageSource is null && win.NightStageBrush.ImageSource is null;
                        results.Add((
                            "SettingsWindow STA：昼夜预览按 DPI 分档 OnLoad 冻结解码且关闭立即释放引用",
                            tierOk && loadedOk && clearedOnClose,
                            $"tier={tierOk}, expectedW={expectedW}, day={dayBmp?.PixelWidth}/{dayBmp?.CacheOption}/{dayBmp?.IsFrozen}, night={nightBmp?.PixelWidth}, icon={iconBmp?.CacheOption}, cleared={clearedOnClose}"));
                    }
                    finally
                    {
                        if (!win.IsClosedForTest) win.Close();
                        Loc.SetLanguage(prevLang, notify: false);
                        FlushDispatcher(DispatcherPriority.Loaded);
                    }
                }

                // (g) SettingsWindow STA：音乐页单曲歌词微调联动（无播放禁用 → 有播放启用/写入/单曲归零/切歌隔离/清空全部）
                {
                    var prevLang = Loc.Current;
                    var tmp = Directory.CreateTempSubdirectory("Shima-TrackOffset-");
                    var cfgPath = Path.Combine(tmp.FullName, "config.json");
                    var cfg = CreateSampleConfig(mediaEnabled: true, shelfEnabled: true, dotMode: false);
                    cfg.PersistencePathOverride = cfgPath;
                    cfg.Save();
                    TrackLyricOffsetTarget? liveTrack = null;
                    var bridge = CreateSampleBridge(
                        cfg,
                        agyEnabled: false,
                        autoStart: false,
                        startMenu: false,
                        getCurrentTrackTarget: () => liveTrack);
                    var win = new SettingsWindow(bridge);
                    try
                    {
                        Loc.SetLanguage(UiLanguage.Zh);
                        win.SelectTabForTest(2);
                        FlushDispatcher(DispatcherPriority.Loaded);

                        // 1) 无播放时禁用滑块区、隐藏归零与已保存行
                        var idleOk = !win.LyricOffsetTrackControlsGrid.IsEnabled
                            && win.LyricOffsetTrackResetButton.Visibility == Visibility.Collapsed
                            && win.LyricOffsetTrackSavedRow.Visibility == Visibility.Collapsed
                            && win.LyricOffsetTrackNameText.Text == Loc.Settings.LyricOffsetTrackNoTrack;

                        // 2) 开始播放曲目 A -> 启用并拖动滑块到 +150ms
                        liveTrack = new TrackLyricOffsetTarget("id:ncm:1001", "Song Alpha", "Artist A");
                        bridge.NotifyChanged();
                        FlushDispatcher(DispatcherPriority.Loaded);

                        var activeEnabledOk = win.LyricOffsetTrackControlsGrid.IsEnabled
                            && win.LyricOffsetTrackNameText.Text == "Song Alpha — Artist A";

                        win.LyricOffsetTrackSlider.Value = 150;
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var sliderSavedOk = cfg.GetTrackLyricOffsetMs("id:ncm:1001") == 150
                            && win.LyricOffsetTrackBox.Text == "150"
                            && win.LyricOffsetTrackResetButton.Visibility == Visibility.Visible
                            && win.LyricOffsetTrackSavedRow.Visibility == Visibility.Visible
                            && win.LyricAutoLatencyText.Text.Contains("单曲 +150 ms", StringComparison.Ordinal);

                        // 3) 切到曲目 B -> 滑块回到 0，不串用 A 的 +150ms，再用滑块设 -90ms（此时累计 2 首）
                        liveTrack = new TrackLyricOffsetTarget("id:ncm:2002", "Song Beta", "Artist B");
                        bridge.NotifyChanged();
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var switchedCleanOk = Math.Abs(win.LyricOffsetTrackSlider.Value) < 0.01
                            && win.LyricOffsetTrackBox.Text == "0"
                            && win.LyricOffsetTrackResetButton.Visibility == Visibility.Collapsed;

                        win.LyricOffsetTrackSlider.Value = -90;
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var twoSavedOk = cfg.TrackLyricOffsetCount == 2
                            && cfg.GetTrackLyricOffsetMs("id:ncm:2002") == -90
                            && win.LyricOffsetTrackSavedText.Text == Loc.Settings.LyricOffsetTrackSavedCount(2);

                        // 4) 单曲归零 -> 只清 B，保留 A
                        win.LyricOffsetTrackResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var singleResetOk = cfg.GetTrackLyricOffsetMs("id:ncm:2002") == 0
                            && cfg.GetTrackLyricOffsetMs("id:ncm:1001") == 150
                            && cfg.TrackLyricOffsetCount == 1
                            && win.LyricOffsetTrackResetButton.Visibility == Visibility.Collapsed;

                        // 5) 清空全部 -> 清空 A 并折叠底部行
                        win.LyricOffsetTrackClearAllButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        FlushDispatcher(DispatcherPriority.Loaded);
                        var clearAllOk = cfg.TrackLyricOffsetCount == 0
                            && cfg.GetTrackLyricOffsetMs("id:ncm:1001") == 0
                            && win.LyricOffsetTrackSavedRow.Visibility == Visibility.Collapsed;

                        results.Add((
                            "SettingsWindow STA：音乐页单曲歌词微调联动、切歌隔离、单曲归零与清空全部",
                            idleOk && activeEnabledOk && sliderSavedOk && switchedCleanOk && twoSavedOk && singleResetOk && clearAllOk,
                            $"idle={idleOk}, active={activeEnabledOk}, slide={sliderSavedOk}, switch={switchedCleanOk}, two={twoSavedOk}, reset={singleResetOk}, clear={clearAllOk}"));
                    }
                    finally
                    {
                        if (!win.IsClosedForTest) win.Close();
                        cfg.Flush();
                        Loc.SetLanguage(prevLang, notify: false);
                        FlushDispatcher(DispatcherPriority.Loaded);
                        try { tmp.Delete(recursive: true); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                results.Add(("STA UI 冒烟校验无异常", false, ex.ToString()));
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(30_000))
            results.Add(("STA UI 冒烟在 30s 内完成", false, "STA 线程超时"));

        return results;
    }

    private sealed class TestPresentationSource : PresentationSource
    {
        private Visual? _root;
        public TestPresentationSource(Visual root) => _root = root;
        public override Visual RootVisual { get => _root!; set => _root = value; }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    private static KeyEventArgs RaiseKey(UIElement target, PresentationSource source, RoutedEvent routedEvent, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = routedEvent,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static AppConfig CreateSampleConfig(bool mediaEnabled, bool shelfEnabled, bool dotMode)
    {
        return new AppConfig
        {
            DotMode = dotMode,
            MediaEnabled = mediaEnabled,
            AirPodsEnabled = true,
            ShelfEnabled = shelfEnabled,
            PulseEnabled = true,
            AirPodsEarDetection = true,
            LyricsEnabled = true,
            LyricTranslation = LyricTranslationMode.Both,
            LyricOffsetMs = 0,
            WeatherEnabled = true,
        };
    }

    private static SettingsBridge CreateSampleBridge(
        AppConfig cfg,
        bool agyEnabled,
        bool autoStart,
        bool startMenu,
        Func<string, bool>? getProvider = null,
        Func<AudioOutputState?>? getAudioOutput = null,
        Func<TrackLyricOffsetTarget?>? getCurrentTrackTarget = null)
    {
        var providerStates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["power"] = true,
            ["volume"] = true,
            ["usb"] = true,
            ["network"] = true,
            ["clipboard"] = cfg.ShelfEnabled,
            ["agy-quota"] = agyEnabled,
        };

        SettingsBridge? bridgeRef = null;
        var bridge = new SettingsBridge
        {
            Config = cfg,
            ToggleExpanded = () => { },
            Exit = () => { },
            ResetPosition = () => { },
            OpenClipboardShelf = () => { },
            OpenFilesShelf = () => { },
            SetDotMode = v => cfg.DotMode = v,
            SetMedia = v => cfg.MediaEnabled = v,
            SetAirPodsEnabled = v => cfg.AirPodsEnabled = v,
            SetShelfEnabled = v => cfg.ShelfEnabled = v,
            IsProviderEnabled = getProvider ?? (id => providerStates.TryGetValue(id, out var on) ? on : true),
            SetProviderEnabled = (id, v) => providerStates[id] = v,
            SetPulse = v => cfg.PulseEnabled = v,
            SetAirPodsEarDetection = v => cfg.AirPodsEarDetection = v,
            SetLyrics = v => cfg.LyricsEnabled = v,
            SetLyricTranslation = v => cfg.LyricTranslation = v,
            SetLyricOffset = v => cfg.LyricOffsetMs = v,
            SetLyricOffsetHeadphone = v => cfg.LyricOffsetHeadphoneMs = v,
            SetLyricAutoLatencyEnabled = v => { cfg.LyricAutoLatencyEnabled = v; bridgeRef?.NotifyChanged(); },
            GetCurrentAudioOutput = getAudioOutput,
            GetCurrentTrackOffsetTarget = getCurrentTrackTarget,
            SetWeather = v => cfg.WeatherEnabled = v,
            SetLocation = (lat, lon, reg) => { cfg.Latitude = lat; cfg.Longitude = lon; cfg.WeatherRegion = reg; },
            HotkeyLabel = k => k == HotkeyKind.Expand ? "Ctrl+Shift+Space" : "Ctrl+Shift+D",
            SetHotkey = (_, spec) => spec,
            SubscribeHotkeyFired = _ => { },
            UnsubscribeHotkeyFired = _ => { },
            SetAutoStart = _ => true,
            AutoStartEnabled = () => autoStart,
            SetStartMenu = _ => true,
            StartMenuRegistered = () => startMenu,
            OpenConfigFolder = () => { },
            Providers =
            [
                new ProviderToggle("power", "电源", v => providerStates["power"] = v),
                new ProviderToggle("volume", "音量", v => providerStates["volume"] = v),
                new ProviderToggle("usb", "U 盘插拔", v => providerStates["usb"] = v),
                new ProviderToggle("network", "网络状态", v => providerStates["network"] = v),
                new ProviderToggle("clipboard", "剪贴板 / 截图", v => providerStates["clipboard"] = v),
                new ProviderToggle("agy-quota", "AGY 额度", v => providerStates["agy-quota"] = v),
            ],
        };
        bridgeRef = bridge;
        return bridge;
    }

    private static List<string> CollectVisiblePuaGlyphs(DependencyObject root)
    {
        var list = new List<string>();
        Walk(root, list);
        return list;

        static void Walk(DependencyObject node, List<string> sink)
        {
            if (node is UIElement ue && ue.Visibility != Visibility.Visible)
                return;

            if (node is TextBlock tb && !string.IsNullOrEmpty(tb.Text))
            {
                if (tb.Text.Length == 1 && tb.Text[0] is >= '\uE000' and <= '\uF8FF')
                    sink.Add(tb.Text);
            }

            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
                Walk(VisualTreeHelper.GetChild(node, i), sink);
        }
    }

    private static (bool Ok, string Info) RenderElementToPng(
        FrameworkElement element,
        string outputPath,
        double elemW,
        double elemH,
        double pad,
        double scale)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        element.Measure(new Size(elemW, elemH));
        element.Arrange(new Rect(0, 0, elemW, elemH));
        element.UpdateLayout();

        var elemPxW = Math.Max(1, (int)Math.Ceiling(elemW * scale));
        var elemPxH = Math.Max(1, (int)Math.Ceiling(elemH * scale));
        var elemRtb = new RenderTargetBitmap(elemPxW, elemPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        elemRtb.Render(element);
        elemRtb.Freeze();

        // Programmatic anti-solid-color check directly on the rendered element pixels
        var rawStride = elemPxW * 4;
        var rawPixels = new byte[rawStride * elemPxH];
        elemRtb.CopyPixels(rawPixels, rawStride, 0);

        var distinctColors = new HashSet<uint>();
        double sumLuma = 0;
        double sumLumaSq = 0;
        var opaqueCount = 0;

        for (var y = 0; y < elemPxH; y += 2)
        {
            var rowOff = y * rawStride;
            for (var x = 0; x < elemPxW; x += 2)
            {
                var p = rowOff + (x * 4);
                var a = rawPixels[p + 3];
                if (a < 20) continue;
                var b = rawPixels[p];
                var g = rawPixels[p + 1];
                var r = rawPixels[p + 2];
                var rgb = ((uint)(r >> 2) << 12) | ((uint)(g >> 2) << 6) | (uint)(b >> 2);
                distinctColors.Add(rgb);
                var luma = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
                sumLuma += luma;
                sumLumaSq += luma * luma;
                opaqueCount++;
            }
        }

        var mean = opaqueCount > 0 ? sumLuma / opaqueCount : 0;
        var variance = opaqueCount > 0 ? Math.Max(0.0, (sumLumaSq / opaqueCount) - (mean * mean)) : 0;
        var stdDev = Math.Sqrt(variance);

        // Composite onto a clean mid-dark slate backdrop so squircle outline, 1px stroke, and shadow are crisp
        var outW = elemW + (pad * 2);
        var outH = elemH + (pad * 2);
        var outPxW = Math.Max(1, (int)Math.Ceiling(outW * scale));
        var outPxH = Math.Max(1, (int)Math.Ceiling(outH * scale));

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb(0x28, 0x30, 0x42),
                Color.FromRgb(0x18, 0x1D, 0x2A),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, outW, outH));
            dc.DrawImage(elemRtb, new Rect(pad, pad, elemW, elemH));
        }

        var outRtb = new RenderTargetBitmap(outPxW, outPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        outRtb.Render(dv);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(outRtb));
        using (var fs = File.Create(outputPath))
            encoder.Save(fs);

        var bytes = new FileInfo(outputPath).Length;
        var ok = bytes > 4096 && opaqueCount > 1000 && distinctColors.Count >= 30 && stdDev >= 10.0;
        var info = $"{outputPath} ({outPxW}x{outPxH}, {bytes}B, opaque={opaqueCount}, colors={distinctColors.Count}, lumaStdDev={stdDev:F2})";
        return (ok, info);
    }

    private static void FlushDispatcher(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void EnsureWpfApplication()
    {
        if (Application.Current is null)
        {
            var app = new Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown,
            };
            app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
        }
        else
        {
            Application.Current.Resources["IconFont"] ??= new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            Application.Current.Resources["UiFont"] ??= new FontFamily("Microsoft YaHei UI, Segoe UI");
        }
    }
}
