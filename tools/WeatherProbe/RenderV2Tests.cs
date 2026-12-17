using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Shima.Core;
using Shima.Providers;
using Shima.Rendering;
using Shima.Settings;

namespace WeatherProbe;

internal static class RenderV2Tests
{
    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== Render V2 渲染与双语/设置自检（RollingClockText / BackdropContrastSampler / MarqueeText / Loc / SettingsWindow）===");
        var passed = 0;
        var failed = 0;

        void RunCase(string name, Func<(bool Ok, string Detail)> body)
        {
            try
            {
                var (ok, detail) = body();
                if (ok)
                {
                    passed++;
                    Console.WriteLine($"  ✓ {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  ✗ {name} —— {detail}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  ✗ {name} —— {ex.GetType().Name}: {ex.Message}");
            }
        }

        RunCase("ClockProvider: 整点、负偏移、半小时、45 分钟与时区名称回退", () =>
        {
            (int Minutes, string Expected)[] offsets =
            [
                (0, "UTC+0"), (480, "UTC+8"), (345, "UTC+5:45"),
                (-210, "UTC−3:30"), (-30, "UTC−0:30"), (-480, "UTC−8"),
            ];
            foreach (var (minutes, expected) in offsets)
            {
                var actual = ClockProvider.FormatUtcOffset(TimeSpan.FromMinutes(minutes));
                if (actual != expected) return (false, $"{minutes}: {actual} != {expected}");
            }

            var city = TimeZoneInfo.CreateCustomTimeZone("America/New_York", TimeSpan.FromHours(-5), "Eastern", "Eastern");
            var region = TimeZoneInfo.CreateCustomTimeZone("Test Region", TimeSpan.Zero, "(UTC) Test Region", "Test");
            return (ClockProvider.FormatZoneName(city) == "New York" && ClockProvider.FormatZoneName(region) == "Test Region",
                $"city={ClockProvider.FormatZoneName(city)}, fallback={ClockProvider.FormatZoneName(region)}");
        });

        RunCase("S16: 10:00 报时后回拨至 09:59，重过 10:00 不重复，11:00 正常", () =>
        {
            var ten = new DateTime(2026, 12, 2, 10, 0, 0);
            DateTime? previous = null;
            var fired = new List<DateTime>();
            foreach (var now in new[] { ten.AddSeconds(-1), ten, ten.AddSeconds(-1), ten.AddSeconds(1), ten.AddHours(1) })
            {
                if (ClockProvider.ShouldFireTopOfHour(previous, now, out var bucket))
                    fired.Add(bucket);
                previous = bucket;
            }
            return (fired.Count == 2 && fired[0] == ten && fired[1] == ten.AddHours(1),
                $"fired=[{string.Join(", ", fired)}]");
        });

        RunCase("RollingClockText: 10:00 -> 10:01 仅槽位 4 动画，10:59 -> 11:00 仅槽位 1/3/4 动画，等宽步进且停稳归零", () =>
        {
            return RunSta(() =>
            {
                var clock = new RollingClockText { FontSize = 15 };
                clock.SetText("10:00", animate: false);
                clock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var width1000 = clock.DesiredSize.Width;

                var initStates = clock.GetSlotStatesForTest();
                if (initStates.Count != 5 || clock.IsAnimating || initStates.Any(s => s.IsAnimating))
                    return (false, $"初始态异常: count={initStates.Count}, anim={clock.IsAnimating}");

                // 10:00 -> 10:01: 仅 index 4 ('0'->'1') 动画
                clock.SetText("10:01", animate: true);
                clock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var width1001 = clock.DesiredSize.Width;
                var s1 = clock.GetSlotStatesForTest();

                var onlySlot4 = clock.IsAnimating
                    && !s1[0].IsAnimating && s1[0].NewChar == '1'
                    && !s1[1].IsAnimating && s1[1].NewChar == '0'
                    && !s1[2].IsAnimating && s1[2].NewChar == ':'
                    && !s1[3].IsAnimating && s1[3].NewChar == '0'
                    && s1[4].IsAnimating && s1[4].OldChar == '0' && s1[4].NewChar == '1' && s1[4].Progress == 0.0;

                if (!onlySlot4)
                    return (false, $"10:00->10:01 槽位状态错误: anim={clock.IsAnimating}, slots=[{FormatSlots(s1)}]");

                // 推进若干帧验证中间态单调推进且 0..3 不动
                var prevProg = 0.0;
                for (var i = 0; i < 6; i++)
                    clock.StepAnimationForTest(0.016);

                var sMid = clock.GetSlotStatesForTest();
                var midOk = clock.IsAnimating
                    && sMid[4].IsAnimating
                    && sMid[4].Progress > prevProg && sMid[4].Progress < 1.0
                    && !sMid[0].IsAnimating && !sMid[1].IsAnimating && !sMid[2].IsAnimating && !sMid[3].IsAnimating;

                if (!midOk)
                    return (false, $"10:00->10:01 中间帧异常: slots=[{FormatSlots(sMid)}]");

                // 推进至停稳
                for (var i = 0; i < 60 && clock.IsAnimating; i++)
                    clock.StepAnimationForTest(0.016);

                var sDone = clock.GetSlotStatesForTest();
                var settledOk = !clock.IsAnimating
                    && !clock.IsRenderHookedForTest
                    && sDone.All(s => !s.IsAnimating && Math.Abs(s.Progress - 1.0) < 1e-6);

                if (!settledOk)
                    return (false, $"停稳判定失败: anim={clock.IsAnimating}, hooked={clock.IsRenderHookedForTest}, slots=[{FormatSlots(sDone)}]");

                // 10:59 -> 11:00: 仅 index 1, 3, 4 动画，index 0, 2 保持静止
                clock.SetText("10:59", animate: false);
                clock.SetText("11:00", animate: true);
                var sRoll = clock.GetSlotStatesForTest();
                var rollOk = clock.IsAnimating
                    && !sRoll[0].IsAnimating && sRoll[0].NewChar == '1'
                    && sRoll[1].IsAnimating && sRoll[1].OldChar == '0' && sRoll[1].NewChar == '1'
                    && !sRoll[2].IsAnimating && sRoll[2].NewChar == ':'
                    && sRoll[3].IsAnimating && sRoll[3].OldChar == '5' && sRoll[3].NewChar == '0'
                    && sRoll[4].IsAnimating && sRoll[4].OldChar == '9' && sRoll[4].NewChar == '0';

                for (var i = 0; i < 60 && clock.IsAnimating; i++)
                    clock.StepAnimationForTest(0.016);

                var tabularOk = Math.Abs(width1000 - width1001) < 0.01 && width1000 > 10.0;
                return (onlySlot4 && midOk && settledOk && rollOk && !clock.IsAnimating && tabularOk,
                    $"rollOk={rollOk}, animAfter={clock.IsAnimating}, w1000={width1000:F2}, w1001={width1001:F2}");
            });
        });

        RunCase("BackdropContrastSampler.ContrastHysteresisState: 暗色切白岛、死区防抖不闪、亮色回黑岛及外周条带零自交", () =>
        {
            var state = new BackdropContrastSampler.ContrastHysteresisState();

            // 暗背景 (0.10) 首采直接触发浅色岛体
            var afterDark = state.Update(0.10);
            // 死区 (0.28) 保持浅色态不变
            var deadbandFromLight1 = state.Update(0.28);
            var deadbandFromLight2 = state.Update(0.28);
            // 单次亮色毛刺 (0.45) 后立即落回死区 -> 防抖不切回黑岛，但首采期间应标记 HasPendingFlip 触发快速二次确认
            var singleBrightSpike = state.Update(0.45);
            var pendingAfterSpike = state.HasPendingFlip;
            var backToDeadband = state.Update(0.28);
            var clearedAfterDeadband = !state.HasPendingFlip;
            // 连续两次亮色 (0.45, 0.45) -> 切回深色黑岛并清除 pending
            var bright1 = state.Update(0.45);
            var pendingBeforeConfirm = state.HasPendingFlip;
            var bright2 = state.Update(0.45);
            var clearedAfterConfirm = !state.HasPendingFlip;
            // 死区 (0.28) 保持深色态不变
            var deadbandFromDark = state.Update(0.28);
            // 单次暗色毛刺 (0.10) 不切白岛，连续两次 (0.10, 0.10) 切回白岛
            var singleDarkSpike = state.Update(0.10);
            var backToDeadband2 = state.Update(0.28);
            var darkReturn1 = state.Update(0.10);
            var darkReturn2 = state.Update(0.10);

            var hOk = afterDark
                && deadbandFromLight1 && deadbandFromLight2
                && singleBrightSpike && pendingAfterSpike && backToDeadband && clearedAfterDeadband
                && bright1 && pendingBeforeConfirm && !bright2 && clearedAfterConfirm
                && !deadbandFromDark
                && !singleDarkSpike && !backToDeadband2
                && !darkReturn1 && darkReturn2;

            // 外周采样条带几何不得与岛体自身矩形产生任何像素交集
            var monitor = new BackdropContrastSampler.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
            const int ix = 760, iy = 6, iw = 400, ih = 40;
            BackdropContrastSampler.ComputePerimeterStrips(ix, iy, iw, ih, monitor, out var left, out var right, out var bottom);
            var disjoint = !left.IsEmpty && !right.IsEmpty && !bottom.IsEmpty
                && left.Right <= ix
                && right.Left >= ix + iw
                && bottom.Top >= iy + ih;

            // 零尺寸与 Dispose 安全调用，绝不抛异常
            using var sampler = new BackdropContrastSampler();
            var invalidOk = !sampler.TrySampleDarkBackdrop(0, 0, 0, 40, out _);
            sampler.Dispose();
            sampler.Dispose();
            var disposedOk = !sampler.TrySampleDarkBackdrop(100, 100, 200, 40, out _);

            return (hOk && disjoint && invalidOk && disposedOk,
                $"hOk={hOk}, disjoint={disjoint}, invalid={invalidOk}, disposed={disposedOk}");
        });

        RunCase("MarqueeText: 1,200 次纯换色不重排，换字、字体、DPI 和语言正确刷新", () =>
        {
            return RunSta(() =>
            {
                var originalCulture = CultureInfo.CurrentUICulture;
                try
                {
                    CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
                    var m = new MarqueeText { DrivenExternally = true, Width = 80, Text = "長い曲名 • Piano Variation" };
                    var empty = new MarqueeText { DrivenExternally = true };
                    var width = m.MeasureTextWidthForTest();
                    empty.MeasureTextWidthForTest();
                    m.StepAnimationForTest(1.8);
                    var offset = m.ScrollOffset;
                    var fullCount = m.TextLayoutsForTest;
                    var emptyCount = empty.EmptyLayoutsForTest;
                    for (int i = 0; i < 1200; i++)
                        m.Foreground = empty.Foreground = i % 2 == 0 ? Brushes.Silver : Brushes.Gold;
                    bool reused = fullCount > 0 && emptyCount > 0 && m.TextLayoutsForTest == fullCount
                        && empty.EmptyLayoutsForTest == emptyCount && offset > 0 && offset == m.ScrollOffset
                        && width == m.MeasureTextWidthForTest() && empty.MeasureTextWidthForTest() == 0;

                    m.Text += " II";
                    bool changed = m.TextLayoutsForTest == ++fullCount && m.ScrollOffset == 0;
                    m.FontSize = empty.FontSize = 17;
                    m.FontFamily = empty.FontFamily = new FontFamily("Segoe UI");
                    m.FontWeight = empty.FontWeight = FontWeights.Bold;
                    fullCount += 3;
                    emptyCount += 3;
                    bool fonts = m.TextLayoutsForTest == fullCount && empty.EmptyLayoutsForTest == emptyCount;
                    var scale = VisualTreeHelper.GetDpi(m).PixelsPerDip == 2 ? 1.5 : 2;
                    VisualTreeHelper.SetRootDpi(m, new DpiScale(scale, scale));
                    VisualTreeHelper.SetRootDpi(empty, new DpiScale(scale, scale));
                    m.MeasureTextWidthForTest();
                    empty.MeasureTextWidthForTest();
                    fullCount++;
                    emptyCount++;
                    bool dpi = m.TextLayoutsForTest == fullCount && empty.EmptyLayoutsForTest == emptyCount;
                    CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
                    m.Foreground = empty.Foreground = Brushes.Blue;
                    fullCount++;
                    emptyCount++;
                    bool culture = m.TextLayoutsForTest == fullCount && empty.EmptyLayoutsForTest == emptyCount;
                    empty.Text = "interlude";
                    empty.Text = "";
                    bool restored = empty.EmptyLayoutsForTest == emptyCount && empty.MeasureTextWidthForTest() == 0;
                    return (reused && changed && fonts && dpi && culture && restored,
                        $"reuse={reused}, text={changed}, fonts={fonts}, DPI={dpi}, culture={culture}, restored={restored}, layouts={m.TextLayoutsForTest}/{empty.EmptyLayoutsForTest}");
                }
                finally { CultureInfo.CurrentUICulture = originalCulture; }
            });
        });

        RunCase("MarqueeText: 短文本静态 0 Hook，窄视口长文本开启跑马灯、停留后单调左滚且支持 Pause/Resume", () =>
        {
            return RunSta(() =>
            {
                var marquee = new MarqueeText { Width = 110, Height = 24, FontSize = 12 };

                // 短文本 "G4 Neon" 应完全静态
                marquee.Text = "G4 Neon";
                var shortW = marquee.MeasureTextWidthForTest();
                marquee.Measure(new Size(110, 24));
                marquee.Arrange(new Rect(0, 0, 110, 24));
                var shortStaticOk = shortW > 10.0 && shortW < 110.0
                    && !marquee.IsScrolling
                    && marquee.ScrollOffset == 0.0
                    && !marquee.IsRenderHookedForTest;

                // 长文本 "G4 Hydrogen · High (Extended)" 在 110 DIP 视口下溢出并启动跑马灯
                marquee.Text = "G4 Hydrogen · High (Extended)";
                var longW = marquee.MeasureTextWidthForTest();
                marquee.Measure(new Size(110, 24));
                marquee.Arrange(new Rect(0, 0, 110, 24));
                var longActiveOk = longW > 110.0 && marquee.IsScrolling && marquee.ScrollOffset == 0.0;

                // 初始停留 (~1.2s) 期间 ScrollOffset 保持 0，越过停留期后随步进单调递增
                marquee.StepAnimationForTest(0.5);
                var dwellOk = marquee.ScrollOffset == 0.0;

                marquee.StepAnimationForTest(0.8); // total 1.3s > 1.2s dwell
                var off1 = marquee.ScrollOffset;
                marquee.StepAnimationForTest(0.25);
                var off2 = marquee.ScrollOffset;
                marquee.StepAnimationForTest(0.25);
                var off3 = marquee.ScrollOffset;
                var monotonicOk = off1 > 0.0 && off2 > off1 && off3 > off2;

                // 绕完一整圈回环后绝不再次停顿（连续无缝滚动）
                var lapSeconds = (longW + 36.5) / 32.0;
                marquee.StepAnimationForTest(lapSeconds);
                var lap2a = marquee.ScrollOffset;
                marquee.StepAnimationForTest(0.25);
                var lap2b = marquee.ScrollOffset;
                var continuousWrapOk = Math.Abs(lap2b - lap2a) > 1.0 && lap2b > 0.0;

                // Pause / Resume 控制
                marquee.Pause();
                var pausedStateOk = !marquee.IsScrolling && !marquee.IsRenderHookedForTest;
                marquee.StepAnimationForTest(0.5);
                var pausedFrozenOk = Math.Abs(marquee.ScrollOffset - lap2b) < 1e-6;
                marquee.Resume();
                var resumedOk = marquee.IsScrolling;

                return (shortStaticOk && longActiveOk && dwellOk && monotonicOk && continuousWrapOk && pausedStateOk && pausedFrozenOk && resumedOk,
                    $"shortW={shortW:F1}, longW={longW:F1}, shortOk={shortStaticOk}, longOk={longActiveOk}, dwell={dwellOk}, offs=({off1:F1},{off2:F1},{off3:F1}), wrap=({lap2a:F1}->{lap2b:F1},{continuousWrapOk}), pause={pausedStateOk}/{pausedFrozenOk}/{resumedOk}");
            });
        });

        RunCase("Loc: V2 全量新增词条 En/Zh 非空且实时切换正确，专有名词保留原文", () =>
        {
            var prev = Loc.Current;
            try
            {
                string[] CollectValues() =>
                [
                    Loc.Settings.AdaptiveLightSurfaceLabel,
                    Loc.Settings.AdaptiveLightSurfaceHint,
                    Loc.Settings.AgyAliasesTitle,
                    Loc.Settings.AgyAliasesHint,
                    Loc.Settings.AgyAliasesPlaceholder,
                    Loc.Island.AgyRunningTasksHeader,
                    Loc.Island.AgyPhaseLabel("Thinking"),
                    Loc.Island.AgyPhaseLabel("Tool"),
                    Loc.Island.AgyPhaseLabel("Generating"),
                    Loc.Island.AgyPhaseLabel("Running"),
                    Loc.Island.AgyDrainEta("35m"),
                    Loc.Island.AgyAltFiveHourReady("Main"),
                    Loc.Island.AgyQuotaDropMilestone("Gemini 5h", 80),
                    Loc.Island.BatteryDropMilestone(80),
                    Loc.Island.BatteryCharged80,
                    Loc.Island.BatteryCharged100,
                    Loc.Island.TapForAirPodsDetails,
                    Loc.Island.ClockOnTheHour,
                    Loc.Island.WeatherDisabledTitle,
                    Loc.Island.WeatherDisabledSubtitle,
                    Loc.Island.WeatherOpenSettingsButton,
                    Loc.Island.WeatherUpdating,
                    Loc.Island.WeatherLocationUnavailableTitle,
                    Loc.Island.WeatherLocationUnavailableSubtitle,
                    Loc.Island.ShelfClipboardDragHint,
                ];

                Loc.SetLanguage(UiLanguage.En, notify: false);
                var enVals = CollectValues();
                var enExact = Loc.Settings.AdaptiveLightSurfaceLabel == "Adaptive light surface"
                    && Loc.Island.AgyRunningTasksHeader == "Running tasks"
                    && Loc.Island.AgyPhaseLabel("Thinking") == "Thinking"
                    && Loc.Island.AgyPhaseLabel("Tool") == "Tool"
                    && Loc.Island.AgyDrainEta("35m") == "~35m left"
                    && Loc.Island.AgyAltFiveHourReady("Main") == "Main · 5h Ready"
                    && Loc.Island.BatteryDropMilestone(80) == "Battery 80%"
                    && Loc.Island.BatteryCharged80 == "Charged to 80%"
                    && Loc.Island.BatteryCharged100 == "Fully charged · 100%"
                    && Loc.Island.TapForAirPodsDetails.Contains("AirPods", StringComparison.Ordinal)
                    && Loc.Island.ClockOnTheHour == "On the hour"
                    && Loc.Island.WeatherDisabledTitle == "Weather is off"
                    && Loc.Island.WeatherOpenSettingsButton == "Open Weather Settings"
                    && Loc.Island.ShelfClipboardDragHint == "Left-click paste · Right-click copy · Drag";

                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var zhVals = CollectValues();
                var zhExact = Loc.Settings.AdaptiveLightSurfaceLabel == "深色背景自动变白"
                    && Loc.Island.AgyRunningTasksHeader == "进行中任务"
                    && Loc.Island.AgyPhaseLabel("Thinking") == "思考中"
                    && Loc.Island.AgyPhaseLabel("Tool") == "调用工具"
                    && Loc.Island.AgyDrainEta("35m") == "约 35m 见底"
                    && Loc.Island.AgyAltFiveHourReady("Main") == "Main · 5h 已回满"
                    && Loc.Island.BatteryDropMilestone(80) == "电量 80%"
                    && Loc.Island.BatteryCharged80 == "已充至 80%"
                    && Loc.Island.BatteryCharged100 == "已充满 · 100%"
                    && Loc.Island.TapForAirPodsDetails.Contains("AirPods", StringComparison.Ordinal)
                    && Loc.Island.ClockOnTheHour == "整点报时"
                    && Loc.Island.WeatherDisabledTitle == "天气尚未开启"
                    && Loc.Island.WeatherOpenSettingsButton == "打开天气设置"
                    && Loc.Island.ShelfClipboardDragHint == "左键填充 · 右键复制 · 拖拽拖出";

                var nonEmpty = enVals.All(v => !string.IsNullOrWhiteSpace(v))
                    && zhVals.All(v => !string.IsNullOrWhiteSpace(v));
                return (nonEmpty && enExact && zhExact,
                    $"nonEmpty={nonEmpty}, enExact={enExact}, zhExact={zhExact}");
            }
            finally
            {
                Loc.SetLanguage(prev, notify: false);
            }
        });

        RunCase("SettingsWindow: 3 态外观分段条（Auto/Dark/Light）与 AGY 本地短别名（去@、<=6字、提交、无滚动条溢出）", () =>
        {
            return RunSta(() =>
            {
                var prevLang = Loc.Current;
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var cfg = new AppConfig();
                var surfaceTheme = SurfaceThemeMode.Auto;
                var aliases = new List<(string Key, int Index, string Alias)>
                {
                    ("hash-1", 1, "Main"),
                    ("hash-2", 2, ""),
                    ("hash-3", 3, "Work"),
                };
                var committed = new List<(string Key, string Alias)>();

                SettingsBridge? bridgeRef = null;
                var bridge = new SettingsBridge
                {
                    Config = cfg,
                    ToggleExpanded = () => { },
                    Exit = () => { },
                    SetDotMode = v => cfg.DotMode = v,
                    SetPulse = _ => { },
                    SetAirPodsEarDetection = _ => { },
                    SetLyrics = _ => { },
                    SetLyricTranslation = _ => { },
                    SetLyricOffset = _ => { },
                    SetWeather = _ => { },
                    SetLocation = (_, _, _) => { },
                    HotkeyLabel = _ => "Ctrl+Alt+I",
                    SetHotkey = (_, c) => c,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    SetAutoStart = _ => true,
                    AutoStartEnabled = () => true,
                    SetStartMenu = _ => true,
                    StartMenuRegistered = () => true,
                    OpenConfigFolder = () => { },
                    GetSurfaceTheme = () => surfaceTheme,
                    SetSurfaceTheme = m => { surfaceTheme = m; cfg.SurfaceTheme = m; bridgeRef?.NotifyChanged(); },
                    GetAdaptiveLightSurface = () => surfaceTheme == SurfaceThemeMode.Auto,
                    SetAdaptiveLightSurface = v => { surfaceTheme = v ? SurfaceThemeMode.Auto : SurfaceThemeMode.Dark; cfg.SurfaceTheme = surfaceTheme; bridgeRef?.NotifyChanged(); },
                    GetAgyAccountAliases = () => aliases,
                    SetAgyAccountAlias = (k, a) => committed.Add((k, a)),
                    IsProviderEnabled = _ => true,
                };
                bridgeRef = bridge;

                var win = new SettingsWindow(bridge);
                try
                {
                    win.SelectTabForTest(0);
                    FlushDispatcher();
                    var tab0NoOverflowEn = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                        && double.IsFinite(win.ContentScroll.ExtentHeight) && win.ContentScroll.ExtentHeight > 0
                        && double.IsFinite(win.ContentScroll.ViewportHeight) && win.ContentScroll.ViewportHeight > 0;
                    var themeIndEn = win.ThemeSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0.0;
                    var themeInitial = bridge.SurfaceTheme == SurfaceThemeMode.Auto && themeIndEn > 20.0;
                    bridge.ApplySurfaceTheme(SurfaceThemeMode.Light);
                    FlushDispatcher();
                    var themeToggled = surfaceTheme == SurfaceThemeMode.Light && cfg.SurfaceTheme == SurfaceThemeMode.Light;

                    win.SelectTabForTest(1);
                    FlushDispatcher();
                    var tab1NoOverflowEn = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                        && double.IsFinite(win.ContentScroll.ExtentHeight) && win.ContentScroll.ExtentHeight > 0
                        && double.IsFinite(win.ContentScroll.ViewportHeight) && win.ContentScroll.ViewportHeight > 0;
                    var boxes = win.GetAgyAliasBoxesForTest();
                    var aliasesShown = win.AgyAliasesPanel.Visibility == Visibility.Visible && boxes.Count == 3 && boxes[0].MaxLength == 6;

                    // 输入含 @ 且超过 6 字符的文本并触发 LostFocus 提交
                    boxes[1].Text = "a@b1234567";
                    var strippedAt = !boxes[1].Text.Contains('@', StringComparison.Ordinal);
                    boxes[1].RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                    var committedOk = committed.Count >= 1
                        && committed[^1].Key == "hash-2"
                        && committed[^1].Alias == "ab1234";

                    // 切到中文检查零水平裁切与有效布局
                    Loc.SetLanguage(UiLanguage.Zh);
                    win.SelectTabForTest(0);
                    FlushDispatcher();
                    var tab0NoOverflowZh = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                        && double.IsFinite(win.ContentScroll.ExtentHeight) && win.ContentScroll.ExtentHeight > 0
                        && double.IsFinite(win.ContentScroll.ViewportHeight) && win.ContentScroll.ViewportHeight > 0;
                    win.SelectTabForTest(1);
                    FlushDispatcher();
                    var tab1NoOverflowZh = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                        && double.IsFinite(win.ContentScroll.ExtentHeight) && win.ContentScroll.ExtentHeight > 0
                        && double.IsFinite(win.ContentScroll.ViewportHeight) && win.ContentScroll.ViewportHeight > 0;

                    return (tab0NoOverflowEn && tab1NoOverflowEn && tab0NoOverflowZh && tab1NoOverflowZh
                        && themeInitial && themeToggled && aliasesShown && strippedAt && committedOk,
                        $"overflow(en0:{tab0NoOverflowEn},en1:{tab1NoOverflowEn},zh0:{tab0NoOverflowZh},zh1:{tab1NoOverflowZh}), "
                        + $"theme={themeInitial}(w={themeIndEn:F1})/{themeToggled}, aliases={aliasesShown}, at={strippedAt}, commit={committedOk}");
                }
                finally
                {
                    win.Close();
                    Loc.SetLanguage(prevLang, notify: false);
                }
            });
        });

        RunCase("IslandWindow.ComputeNextBackdropInterval: 前台切窗/亮度跳变/待确认快速采样与稳态渐进退避", () =>
        {
            var stable = 0;
            var iFirst = Shima.IslandWindow.ComputeNextBackdropInterval(false, false, double.NaN, 0.80, ref stable);
            var iSteady1 = Shima.IslandWindow.ComputeNextBackdropInterval(false, false, 0.80, 0.81, ref stable);
            var iMid1 = Shima.IslandWindow.ComputeNextBackdropInterval(false, false, 0.81, 0.81, ref stable);
            var iMid2 = Shima.IslandWindow.ComputeNextBackdropInterval(false, false, 0.81, 0.81, ref stable);
            var iMid3 = Shima.IslandWindow.ComputeNextBackdropInterval(false, false, 0.81, 0.81, ref stable);
            var iIdle = Shima.IslandWindow.ComputeNextBackdropInterval(false, false, 0.81, 0.81, ref stable);

            var iFlip = Shima.IslandWindow.ComputeNextBackdropInterval(true, false, 0.81, 0.10, ref stable);
            var stableAfterFlip = stable;
            var iFg = Shima.IslandWindow.ComputeNextBackdropInterval(false, true, 0.81, 0.81, ref stable);
            var iDelta = Shima.IslandWindow.ComputeNextBackdropInterval(false, false, 0.81, 0.70, ref stable);

            var ok = iFirst == Shima.IslandWindow.BackdropSteadyInterval
                && iSteady1 == Shima.IslandWindow.BackdropSteadyInterval
                && iMid1 == Shima.IslandWindow.BackdropMidInterval
                && iMid2 == Shima.IslandWindow.BackdropMidInterval
                && iMid3 == Shima.IslandWindow.BackdropMidInterval
                && iIdle == Shima.IslandWindow.BackdropIdleInterval
                && iFlip == Shima.IslandWindow.BackdropFastConfirmInterval
                && stableAfterFlip == 0
                && iFg == Shima.IslandWindow.BackdropSteadyInterval
                && iDelta == Shima.IslandWindow.BackdropSteadyInterval;

            return (ok, $"first={iFirst.TotalMilliseconds}, s1={iSteady1.TotalMilliseconds}, mid={iMid1.TotalMilliseconds}, idle={iIdle.TotalMilliseconds}, flip={iFlip.TotalMilliseconds}, fg={iFg.TotalMilliseconds}, delta={iDelta.TotalMilliseconds}");
        });

        RunCase("全岛高帧率档位：所有活动动效 >= 120fps、全高刷屏分频不跌破 120fps、频谱 120fps 零分配平滑与玫瑰窗细步进", () =>
        {
            var pulseFps = Shima.IslandWindow.ResolveTargetFps(
                morphing: false, lyricFxMoving: false, isScrolling: false, isLyricScrolling: false,
                isKineticOrAwIntro: false, isAgyAnimating: false, isAgyTaskSheenAnimating: false, isMarqueeScrolling: false);
            var sheenFps = Shima.IslandWindow.ResolveTargetFps(
                morphing: false, lyricFxMoving: false, isScrolling: false, isLyricScrolling: false,
                isKineticOrAwIntro: false, isAgyAnimating: false, isAgyTaskSheenAnimating: true, isMarqueeScrolling: false);
            var morphFps = Shima.IslandWindow.ResolveTargetFps(
                morphing: true, lyricFxMoving: false, isScrolling: false, isLyricScrolling: false,
                isKineticOrAwIntro: false, isAgyAnimating: false, isAgyTaskSheenAnimating: false, isMarqueeScrolling: false);

            var div60 = Shima.IslandWindow.ComputeRenderDivisor(1.0 / 60.0, pulseFps);
            var div120 = Shima.IslandWindow.ComputeRenderDivisor(1.0 / 120.0, pulseFps);
            var div144 = Shima.IslandWindow.ComputeRenderDivisor(1.0 / 144.0, pulseFps);
            var div165 = Shima.IslandWindow.ComputeRenderDivisor(1.0 / 165.0, pulseFps);
            var div180 = Shima.IslandWindow.ComputeRenderDivisor(1.0 / 180.0, pulseFps);
            var div240Pulse = Shima.IslandWindow.ComputeRenderDivisor(1.0 / 240.0, pulseFps);
            var div240Morph = Shima.IslandWindow.ComputeRenderDivisor(1.0 / 240.0, morphFps);

            var pacingOk = pulseFps >= 120.0
                && sheenFps >= 120.0
                && morphFps >= 240.0
                && div60 == 1 && div120 == 1 && div144 == 1 && div165 == 1 && div180 == 1
                && div240Pulse == 2 && div240Morph == 1;

            return RunSta(() =>
            {
                var bars = new SpectrumBars();
                var high = new float[] { 0.8f, 0.6f, 0.9f, 0.5f, 0.7f, 0.4f };
                var zero = new float[6];

                // 1) 120fps (8.33ms) 逐帧推进：单帧平滑抬升而非一步跳死，且上升快于回落
                bars.SetValues(zero);
                bars.SetTargetsAndStep(high, 1.0 / 120.0);
                var riseStep1 = bars.DisplayValuesForTest[0];
                var smoothingWhileRising = bars.IsSmoothing;
                bars.SetTargetsAndStep(high, 1.0 / 120.0);
                var riseStep2 = bars.DisplayValuesForTest[0];

                bars.SetValues(high);
                bars.SetTargetsAndStep(zero, 1.0 / 120.0);
                var fallDelta1 = high[0] - bars.DisplayValuesForTest[0];
                var attackFasterThanDecay = riseStep1 > fallDelta1 && riseStep2 > riseStep1 && riseStep2 < high[0];

                // 2) 稳态 120fps 步进零堆分配 + 静音最终归零并停止平滑（0% 空闲 CPU）
                for (var w = 0; w < 16; w++)
                    bars.SetTargetsAndStep(high, 1.0 / 120.0);
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 60; i++)
                    bars.SetTargetsAndStep(high, 1.0 / 120.0);
                var allocAfter = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

                var convergedHigh = !bars.IsSmoothing;
                var decaySteps = 0;
                do
                {
                    bars.SetTargetsAndStep(zero, 1.0 / 120.0);
                    decaySteps++;
                }
                while (bars.IsSmoothing && decaySteps < 120);
                var settledToZero = convergedHigh && decaySteps is > 10 and < 90
                    && !bars.IsSmoothing && bars.DisplayValuesForTest[0] == 0.0f;

                // 3) RoseWindow 在超长间奏（如 80s @ 120fps，单帧 Δ≈0.0001）下不丢帧
                var rose = new RoseWindow();
                rose.SetProgress(0.5000);
                rose.SetProgress(0.5001);
                var roseFineOk = Math.Abs(rose.Progress - 0.5001) < 1e-6;

                return (pacingOk && smoothingWhileRising && attackFasterThanDecay && allocAfter == 0 && settledToZero && roseFineOk,
                    $"pacing={pacingOk}(fps={pulseFps}/{sheenFps}/{morphFps}, divs={div60},{div120},{div144},{div165},{div180},{div240Pulse},{div240Morph}), "
                    + $"rise=({riseStep1:F3}->{riseStep2:F3}), fall={fallDelta1:F3}, alloc={allocAfter}, settled={settledToZero}, roseFine={roseFineOk}");
            });
        });

        Console.WriteLine($"  {passed} 项通过，{failed} 项失败");
        return (passed, failed);
    }

    private static (bool Ok, string Detail) RunSta(Func<(bool Ok, string Detail)> body)
    {
        (bool Ok, string Detail) result = (false, "STA 未返回");
        Exception? captured = null;

        var sta = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources["IconFont"] = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    app.Resources["UiFont"] = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                result = body();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(20_000))
            return (false, "STA 线程超时");

        return captured is null
            ? result
            : (false, $"{captured.GetType().Name}: {captured.Message}");
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static string FormatSlots(IReadOnlyList<(char OldChar, char NewChar, double Progress, bool IsAnimating)> slots)
    {
        var parts = new string[slots.Count];
        for (var i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            parts[i] = $"{i}:{s.OldChar}->{s.NewChar}@{s.Progress:F2}({(s.IsAnimating ? "A" : "-")})";
        }
        return string.Join(", ", parts);
    }
}
