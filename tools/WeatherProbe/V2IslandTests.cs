using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using Shima.Rendering;
using Shima.Settings;

namespace WeatherProbe;

internal static class V2IslandTests
{
    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== V2 Island 集成回归与全功能 STA 自检（BUG #1/#8/#9 + FEATURE #2/#4/#5/#6/#7/#10/#11/#12/#13）===");

        var passed = 0;
        var failed = 0;

        void RunCase(string name, Func<(bool Ok, string Detail)> body)
        {
            try
            {
                var (ok, detail) = RunSta(body);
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

        // 1. BUG #1: Music tab vs AGY Quota strict overlay exclusivity
        RunCase("BUG #1：AGY 额度打开/活跃时点击音乐标签展示最近播放而非 AGY，全部覆盖层严格互斥", () =>
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-v2-b1-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            var scheduler = new ActivityScheduler();
            var clock = new ClockProvider();
            using var shelfStore = new ShelfStore(tmpDir);
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                scheduler.Register(clock);
                win.BindScheduler(scheduler);
                win.BindShelf(shelfStore);

                var agyPeek = MakeAgyPeekActivity();
                var views = BuildSampleViews(win, agyPeek, MakeWeatherForecastActivity(), MakeBatteryActivity());
                win.BindViews(views);

                // 先展开 AGY 额度卡片（既有快照卡片又钉住 AGY）
                var snap = MakeRichAgySnapshot(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                win.RenderAgyQuotaSnapshotForTest(snap);
                win.SetActivityForTest(agyPeek, agyRunningOverride: true, agyRunningCountOverride: 2);
                StepFrames(win, 40);
                var agyInitiallyOpen = win.IsAgyQuotaCardVisible && win.AgyQuotaContent.Opacity > 0.9;

                // 点击音乐标签（当前无实况播放）→ 必须进入最近播放，绝不能残留 AGY 额度卡片
                win.SetToolbarOpenInstantForTest(true);
                var clickedMusic = win.ClickToolbarViewForTest("media");
                FlushUi(DispatcherPriority.Background);
                StepFrames(win, 140);

                var musicWins = clickedMusic
                    && win.IsRecentMediaActive
                    && !win.IsAgyQuotaCardVisible
                    && win.RecentMediaContent.Opacity > 0.95
                    && win.AgyQuotaContent.Opacity < 0.01
                    && win.AgyQuotaContent.Visibility == Visibility.Collapsed;

                // 切到剪贴板 → 最近播放必须关闭
                win.SetToolbarOpenInstantForTest(true);
                var clickedClip = win.ClickToolbarViewForTest("shelf:clipboard");
                FlushUi(DispatcherPriority.Background);
                StepFrames(win, 140);
                var shelfExclusive = clickedClip
                    && !win.IsRecentMediaActive
                    && !win.IsAgyQuotaCardVisible
                    && win.ShelfContent.Opacity > 0.95;

                // 弹出 AirPods → 剪贴板必须关闭
                win.ShowAirPodsCard(MakeSampleAirPodsStatus());
                StepFrames(win, 140);
                var airpodsExclusive = win.IsAirPodsCardActive
                    && !win.IsRecentMediaActive
                    && !win.IsAgyQuotaCardVisible
                    && win.AirPodsContent.Opacity > 0.95
                    && win.ShelfContent.Opacity < 0.01;

                // 再切回 AGY 额度 → AirPods 必须关闭
                win.RenderAgyQuotaSnapshotForTest(snap);
                StepFrames(win, 40);
                var agyBackExclusive = win.IsAgyQuotaCardVisible
                    && !win.IsAirPodsCardActive
                    && !win.IsRecentMediaActive;

                var ok = agyInitiallyOpen && musicWins && shelfExclusive && airpodsExclusive && agyBackExclusive;
                return (ok, $"agyInit={agyInitiallyOpen}, musicWins={musicWins}, shelf={shelfExclusive}, airpods={airpodsExclusive}, agyBack={agyBackExclusive}");
            }
            finally
            {
                win.Close();
                clock.Stop();
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        // 2. BUG #8: Dot Mode clicking HoverZone and Toolbar components pops open Expanded cleanly
        RunCase("BUG #8：灵动条模式下点击热区与工具栏全部组件均顺滑弹出展开卡且不回弹", () =>
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-v2-b8-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            var scheduler = new ActivityScheduler();
            using var shelfStore = new ShelfStore(tmpDir);
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.BindScheduler(scheduler);
                win.BindShelf(shelfStore);
                var clockAct = MakeClockActivity("10:42", "Wed, Dec 2");
                win.SetActivityForTest(clockAct, agyRunningOverride: false);

                var agyPeek = MakeAgyPeekActivity();
                var views = BuildSampleViews(win, agyPeek, WeatherProvider.CreateDisabledPromptActivity(), MakeBatteryActivity());
                win.BindViews(views);

                // 进入灵动条态并停稳
                win.SetDotMode(true);
                StepUntilSettled(win, 180);
                var settledDot = win.CurrentVisualState == IslandVisualState.Dot && !win.IsRenderHooked;

                // 左键点击 HoverZone → 必须平滑弹出展开态且停稳后保持展开
                win.SimulateHoverZoneLeftClickForTest();
                StepUntilSettled(win, 180);
                var hoverZoneExpanded = win.CurrentVisualState == IslandVisualState.Expanded
                    && win.ExpandedContent.Opacity > 0.95;

                // 回到灵动条，右键打开工具栏并逐一点击每个组件验证全部稳定展开
                string[] ids = ["weather", "power", "clock", "agy-quota", "media", "shelf:clipboard", "shelf:files"];
                var failures = new List<string>();
                foreach (var id in ids)
                {
                    win.SetDotMode(true);
                    StepUntilSettled(win, 120);
                    win.SimulateHoverZoneRightClickForTest();
                    StepFrames(win, 20);
                    var clicked = win.ClickToolbarViewForTest(id);
                    FlushUi(DispatcherPriority.Background);
                    StepUntilSettled(win, 160);
                    if (!clicked || win.CurrentVisualState != IslandVisualState.Expanded)
                        failures.Add($"{id}(click={clicked},state={win.CurrentVisualState})");
                }

                var ok = settledDot && hoverZoneExpanded && failures.Count == 0;
                return (ok, $"dot={settledDot}, hzExp={hoverZoneExpanded}, failures=[{string.Join(", ", failures)}]");
            }
            finally
            {
                win.Close();
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        // 3. BUG #9: Weather button always clickable on fresh PCs + Open Weather Settings pill (En & Zh)
        RunCase("BUG #9：新机器未开天气/无定位时天气按钮始终可点，展示双语引导卡并可一键直达天气设置", () =>
        {
            var scheduler = new ActivityScheduler();
            using var weather = new WeatherProvider();
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.BindScheduler(scheduler);
                var settingsClicks = 0;
                win.OnOpenWeatherSettings = () => settingsClicks++;

                var views = new List<IslandView>
                {
                    new("\uE753", Loc.Island.ViewWeather, "weather", () => weather.Peek()),
                };
                win.BindViews(views);

                var usable = win.IsToolbarViewUsableForTest("weather");
                win.SetToolbarOpenInstantForTest(true);
                var clicked = win.ClickToolbarViewForTest("weather");
                FlushUi(DispatcherPriority.Background);
                StepUntilSettled(win, 160);

                var enPromptOk = usable && clicked
                    && win.CurrentVisualState == IslandVisualState.Expanded
                    && win.IsWeatherSettingsButtonVisible
                    && win.ExpandedTitle.Text == Loc.Island.WeatherDisabledTitle
                    && win.WeatherSettingsLabel.Text == Loc.Island.WeatherOpenSettingsButton;

                var btnClicked = win.ClickWeatherSettingsButtonForTest();
                var callbackOk = btnClicked && settingsClicks == 1;

                // 切换中文验证实时双语刷新
                Loc.SetLanguage(UiLanguage.Zh);
                var zhPrompt = weather.Peek();
                win.SetActivityForTest(zhPrompt, agyRunningOverride: false);
                StepFrames(win, 10);
                var zhOk = win.IsWeatherSettingsButtonVisible
                    && win.ExpandedTitle.Text == "天气尚未开启"
                    && win.WeatherSettingsLabel.Text == "打开天气设置";

                // 定位不可用提示活动（真实 WeatherProvider.Peek() 路径）同样显示设置按钮
                weather.SetIssueForTest(running: true, isFetching: false, locationRequired: true, reason: "denied");
                var locUnavailable = weather.Peek();
                win.SetActivityForTest(locUnavailable, agyRunningOverride: false);
                var locPromptOk = WeatherProvider.IsSettingsPromptActivity(locUnavailable)
                    && win.IsWeatherSettingsButtonVisible;

                Loc.SetLanguage(UiLanguage.En, notify: false);
                var ok = enPromptOk && callbackOk && zhOk && locPromptOk;
                return (ok, $"en={enPromptOk}, cb={callbackOk}(n={settingsClicks}), zh={zhOk}, loc={locPromptOk}(id={locUnavailable.Id})");
            }
            finally
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.Close();
            }
        });

        // 4. FEATURE #10: Dot Mode + Privacy indicator dots auto-switch to normal capsule and restore to Dot
        RunCase("FEATURE #10：灵动条模式下隐私点亮起自动切换为常规胶囊岛，隐私点全灭自动缩回灵动条并 0 CPU 停稳", () =>
        {
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SetActivityForTest(MakeClockActivity("14:20", "Wed, Dec 2"), agyRunningOverride: false);
                win.SetDotMode(true);
                StepUntilSettled(win, 180);
                var initialDot = win.CurrentVisualState == IslandVisualState.Dot
                    && win.CurrentWidth <= 72.0
                    && !win.IsRenderHooked;

                // 摄像头隐私点激活 → 自动展开为常规胶囊岛（Pill）并展示绿点
                win.SetPrivacyDemoOverride(new PrivacyStatus(CameraActive: true, MicrophoneActive: false, LocationActive: false));
                var switchedToPill = win.CurrentVisualState == IslandVisualState.Pill;
                StepUntilSettled(win, 180);
                var pillWithDot = win.CurrentWidth >= 140.0
                    && win.PrivacySplitPanel.Opacity > 0.95
                    && win.PrivacyCamDot.Visibility == Visibility.Visible
                    && !win.IsRenderHooked;

                // 隐私点清除 → 自动平滑缩回 68px 灵动条并摘除渲染循环
                win.SetPrivacyDemoOverride(default(PrivacyStatus));
                var backToDotState = win.CurrentVisualState == IslandVisualState.Dot;
                StepUntilSettled(win, 220);
                var restoredDot = win.CurrentWidth <= 72.0
                    && win.PrivacySplitPanel.Opacity == 0.0
                    && !win.IsRenderHooked;

                var ok = initialDot && switchedToPill && pillWithDot && backToDotState && restoredDot;
                return (ok, $"initDot={initialDot}, toPill={switchedToPill}, pillDot={pillWithDot}(w={win.CurrentWidth:F0}), backDot={backToDotState}, restored={restoredDot}(w={win.CurrentWidth:F0},hook={win.IsRenderHooked})");
            }
            finally
            {
                win.Close();
            }
        });

        // 5. FEATURE #2: Adaptive White Island smooth spring + full surface color sync + 0% idle CPU
        RunCase("FEATURE #2：自适应亮面黑岛↔白岛弹簧平滑过渡、壳体/文字/工具栏同步且停稳 0 CPU", () =>
        {
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SetActivityForTest(MakeClockActivity("09:30", "Wed, Dec 2"), agyRunningOverride: false);
                win.SetLightSurfaceForTest(false, immediate: true);

                var darkShell = (win.BodyShape.ShapeFill as SolidColorBrush)?.Color;
                var darkFg = (win.CompactTitle.Foreground as SolidColorBrush)?.Color;
                var darkOk = darkShell == Color.FromArgb(0xFA, 0x00, 0x00, 0x00)
                    && darkFg is { R: >= 240, G: >= 240, B: >= 240 };

                // 动画过渡到白岛（在 192ms 仍处于渐变中，320ms 时达到 95%）
                win.SetLightSurfaceForTest(true, immediate: false);
                var hookedOnMorph = win.IsRenderHooked;
                StepFrames(win, 5);
                var midAmt = win.CurrentLightSurfaceAmountForTest;
                var smoothMid = midAmt > 0.05 && midAmt < 0.95;

                StepFrames(win, 7);
                var at192 = win.CurrentLightSurfaceAmountForTest;
                StepFrames(win, 8);
                var at320 = win.CurrentLightSurfaceAmountForTest;
                var gradual = at192 is > 0.70 and < 0.90 && at320 is >= 0.95 and < 1.0;

                StepUntilSettled(win, 200);
                var lightShell = (win.BodyShape.ShapeFill as SolidColorBrush)?.Color;
                var lightFg = (win.CompactTitle.Foreground as SolidColorBrush)?.Color;
                var lightToolbar = (win.ToolbarBackdrop.Fill as SolidColorBrush)?.Color;
                var lightOk = !win.IsRenderHooked
                    && win.IsLightSurfaceForTest
                    && lightShell is { R: >= 240, G: >= 240, B: >= 242 }
                    && lightFg is { R: <= 40, G: <= 40, B: <= 45 }
                    && lightToolbar == lightShell;

                // 动画过渡回黑岛
                win.SetLightSurfaceForTest(false, immediate: false);
                StepUntilSettled(win, 200);
                var backDarkShell = (win.BodyShape.ShapeFill as SolidColorBrush)?.Color;
                var backDarkOk = !win.IsRenderHooked
                    && !win.IsLightSurfaceForTest
                    && backDarkShell == Color.FromArgb(0xFA, 0x00, 0x00, 0x00);

                var ok = darkOk && hookedOnMorph && smoothMid && gradual && lightOk && backDarkOk;
                return (ok, $"dark={darkOk}, hook={hookedOnMorph}, mid={midAmt:F2}, at192={at192:F3}, at320={at320:F3}, light={lightOk}({lightShell}), backDark={backDarkOk}");
            }
            finally
            {
                win.Close();
            }
        });

        // 6. Type 1 音乐进度条：4→7 DIP 胶囊、弹簧滑块、双主题柔光、ghost 预览、实时时间轴与拖拽提交
        RunCase("FEATURE #4：Type 1 音乐进度条 4→7 DIP + 弹簧滑块 + 柔光 + 实时时间轴 + 拖拽提交", () =>
        {
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var media = MakeMediaActivity("Midnight City", "M83", 84.0 / 228.0);
                win.SnapExpandedActivityForTest(media);
                ForceLayout(win.IslandBody, 560, win.CanvasHeight);

                TimeSpan? sought = null;
                var timelinePos = TimeSpan.FromSeconds(84);
                win.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                    Position: timelinePos,
                    Duration: TimeSpan.FromSeconds(228),
                    CanSeek: true,
                    IsPlaying: true);
                win.SeekOverrideForTest = pos =>
                {
                    sought = pos;
                    timelinePos = pos;
                    return Task.FromResult(true);
                };
                win.RefreshProgressForTest();

                var idleOk = Math.Abs(win.CurrentProgressTrackHeight - 4.0) < 0.05
                    && win.CurrentProgressThumbScale < 0.01
                    && win.CurrentMediaTimelineOpacity < 0.01
                    && win.CurrentProgressGlowOpacity < 0.01;

                // 悬停增厚至 7px、淡入 01:24 / 03:48 与 ClearView 柔白光晕（停稳 0 CPU）
                win.SimulateProgressHoverForTest(true, immediate: false);
                StepUntilSettled(win, 140);
                var hoverOk = Math.Abs(win.CurrentProgressTrackHeight - 7.0) < 0.05
                    && Math.Abs(win.CurrentProgressThumbScale - 1) < 0.02
                    && win.ExpandedTitle.Visibility == Visibility.Visible
                    && win.ExpandedTitleMarquee.Visibility == Visibility.Collapsed
                    && win.CurrentMediaTimelineOpacity > 0.95
                    && win.CurrentProgressGlowOpacity > 0.95
                    && win.CurrentMediaTimelineText == "01:24 / 03:48"
                    && win.CurrentProgressTipText == "01:54"
                    && !win.IsRenderHooked;

                // 拖拽预览 50% (01:54 / 03:48) 走弹簧滑移且保持岛体展开
                var previewTask = win.SimulateProgressSeekDragForTest(0.5, commit: false);
                var previewOk = previewTask.IsCompletedSuccessfully
                    && previewTask.Result
                    && win.IsMusicSeekingForTest
                    && win.IsProgressAnimating
                    && win.CurrentVisualState == IslandVisualState.Expanded
                    && win.CurrentMediaTimelineText == "01:54 / 03:48";

                // 松手提交 75% (02:51 = 171s)
                var commitTask = win.SimulateProgressSeekDragForTest(0.75, commit: true);
                var commitOk = commitTask.IsCompletedSuccessfully
                    && commitTask.Result
                    && !win.IsMusicSeekingForTest
                    && win.IsProgressAnimating
                    && sought == TimeSpan.FromSeconds(171);

                // 移出恢复 4 DIP、柔光熄灭、滑行精准停在 0.75 并停止渲染
                win.SimulateProgressHoverForTest(false, immediate: false);
                StepUntilSettled(win, 140);
                var unhoverOk = Math.Abs(win.CurrentProgressTrackHeight - 4.0) < 0.05
                    && win.CurrentProgressThumbScale < 0.01
                    && win.CurrentMediaTimelineOpacity < 0.01
                    && win.CurrentProgressGlowOpacity < 0.01
                    && !win.IsProgressAnimating
                    && Math.Abs(win.CurrentProgressRatio - 0.75) < 1e-3
                    && !win.IsRenderHooked;

                // 正常 500ms 播放细步进 (< 0.02)：直接 SnapTo 不慢半拍，不挂起渲染循环
                timelinePos = TimeSpan.FromSeconds(228.0 * 0.756);
                win.SetActivityForTest(MakeMediaActivity("Midnight City", "M83", 0.756));
                win.RefreshProgressForTest();
                var snapTickOk = !win.IsProgressAnimating
                    && !win.IsRenderHooked
                    && Math.Abs(win.CurrentProgressRatio - 0.756) < 1e-4;

                // 唤醒反馈护栏：全屏让位静默忽略；已展开状态下唤醒原地轻弹不收起；Impulse 受能量上界约束
                var fsIgnored = !win.RevealFromActivation(yieldingToFullscreen: true);
                var activeBounce = win.RevealFromActivation(yieldingToFullscreen: false)
                    && win.CurrentVisualState == IslandVisualState.Expanded
                    && win.IsRenderHooked
                    && win.Opacity == 0 && !win.IsActive && !win.ShowActivated && !win.ShowInTaskbar;
                StepUntilSettled(win, 140);
                var settledBounce = !win.IsRenderHooked;

                var ok = idleOk && hoverOk && previewOk && commitOk && unhoverOk
                    && snapTickOk && fsIgnored && activeBounce && settledBounce;
                return (ok, $"idle={idleOk}, hover={hoverOk}(h={win.CurrentProgressTrackHeight:F2},glow={win.CurrentProgressGlowOpacity:F2},txt='{win.CurrentMediaTimelineText}'), preview={previewOk}, commit={commitOk}(sought={sought}), unhover={unhoverOk}, tick={snapTickOk}, wake=({fsIgnored}/{activeBounce}/{settledBounce})");
            }
            finally
            {
                win.Close();
            }
        });

        RunCase("Type 1 边界：提示两端夹紧、浅色可读、非媒体页面无滑块残留、零时长禁止 Seek", () =>
        {
            var win = new IslandWindow();
            try
            {
                win.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                    TimeSpan.FromSeconds(84), TimeSpan.FromSeconds(228), true, true);
                win.SnapExpandedActivityForTest(MakeMediaActivity("Midnight City", "M83", 84.0 / 228));
                ForceLayout(win.IslandBody, 560, win.CanvasHeight);
                win.SimulateProgressHoverForTest(true, immediate: true, fraction: 0);
                ForceLayout(win.IslandBody, 560, win.CanvasHeight);
                win.RefreshProgressForTest();
                var leftOk = win.CurrentProgressTipText == "00:00" && win.ProgressTipShift.X >= 0;
                win.SimulateProgressHoverForTest(true, immediate: true, fraction: 1);
                ForceLayout(win.IslandBody, 560, win.CanvasHeight);
                win.RefreshProgressForTest();
                var rightOk = win.CurrentProgressTipText == "03:48"
                    && win.ProgressTipShift.X + win.ProgressTip.ActualWidth <= win.ProgressTrack.ActualWidth + 0.1;
                win.SetLightSurfaceForTest(true, immediate: true);
                var labelBrush = (SolidColorBrush)win.MediaElapsedText.Foreground;
                var thumbBrush = (SolidColorBrush)win.ProgressThumb.Fill;
                var lightOk = labelBrush.Color.R < 80 && thumbBrush.Color.R < 80;

                win.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(TimeSpan.Zero, TimeSpan.Zero, false, false);
                var invalidSeek = win.SimulateProgressSeekDragForTest(0.5);
                var invalidOk = invalidSeek.IsCompletedSuccessfully && !invalidSeek.Result;
                win.SnapExpandedActivityForTest(MakeBatteryActivity());
                StepUntilSettled(win, 180);
                var batteryOk = Math.Abs(win.CurrentProgressTrackHeight - 3) < 0.05
                    && win.ProgressThumb.Opacity == 0 && win.ProgressTip.Opacity == 0
                    && win.ProgressGhost.Opacity == 0 && win.MediaTimelineLabels.Visibility == Visibility.Collapsed
                    && !win.IsRenderHooked;
                return (leftOk && rightOk && lightOk && invalidOk && batteryOk,
                    $"left={leftOk}, right={rightOk}, light={lightOk}, invalid={invalidOk}, battery={batteryOk}");
            }
            finally { win.Close(); }
        });

        foreach (var title in new[]
        {
            "Midnight City",
            "Candy Bounce (2023 Remastered Extended Instrumental Concert Edition Live in Tokyo)",
            "这是一首很长很长的中文歌曲标题现场演奏交响乐特别完整版直到第二行结束以后仍然继续",
            new string('W', 160),
        })
        {
            RunCase($"本地左大封面音乐卡：88×88 封面、两行标题、无遮挡气泡、静态树与输出控制 [{title[..Math.Min(16, title.Length)]}]", () =>
            {
                var win = new IslandWindow();
                try
                {
                    win.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                        TimeSpan.FromSeconds(84), TimeSpan.FromSeconds(228), true, true);
                    win.SnapExpandedActivityForTest(MakeMediaActivity(title, "M83 · Hurry Up, We're Dreaming", 84.0 / 228));
                    ForceLayout(win.IslandBody, 560, win.CanvasHeight);
                    // First layout must fill the track without a manual progress refresh.
                    var firstFill = Math.Abs(win.ProgressFill.Width / win.ProgressTrack.ActualWidth - 84.0 / 228) < 0.002;
                    var initialInfoParent = win.ExpandedInfo.Parent;
                    var initialActionsParent = win.ExpandedActionsRow.Parent;
                    var artBounds = win.ExpandedArt.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.ExpandedArt.RenderSize));
                    var infoBounds = win.ExpandedInfo.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.ExpandedInfo.RenderSize));
                    var titleBounds = win.ExpandedTitle.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.ExpandedTitle.RenderSize));
                    var subBounds = win.ExpandedSubtitleRow.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.ExpandedSubtitleRow.RenderSize));
                    var trackBounds = win.ProgressTrack.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.ProgressTrack.RenderSize));
                    var timeBounds = win.MediaTimelineLabels.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.MediaTimelineLabels.RenderSize));
                    var volumeLevel = (Slider)win.MusicVolume.Template.FindName("Level", win.MusicVolume);
                    var volumeBounds = win.MusicVolume.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.MusicVolume.RenderSize));
                    var nextBounds = win.NextButton.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.NextButton.RenderSize));
                    var controlsBounds = win.MediaControlsRow.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.MediaControlsRow.RenderSize));

                    win.SimulateProgressHoverForTest(true, immediate: true, fraction: 0.72);
                    ForceLayout(win.IslandBody, 560, win.CanvasHeight);
                    win.RefreshProgressForTest();
                    var tipBounds = win.ProgressTip.TransformToAncestor(win.ExpandedContent)
                        .TransformBounds(new Rect(win.ProgressTip.RenderSize));
                    var tipNoOverlap = tipBounds.Top >= subBounds.Bottom - 0.1
                        && tipBounds.Bottom <= trackBounds.Top + 0.1
                        && tipBounds.Left >= trackBounds.Left - 0.1
                        && tipBounds.Right <= trackBounds.Right + 0.1;

                    var playCircle = (Border)win.PlayButton.Child;
                    var cardTop = (win.CanvasHeight - win.CurrentHeight) / 2.0;
                    var cardBottom = cardTop + win.CurrentHeight;
                    var titleOk = win.ExpandedTitle.Visibility == Visibility.Visible
                        && win.ExpandedTitleMarquee.Visibility == Visibility.Collapsed
                        && win.ExpandedTitle.TextWrapping == TextWrapping.Wrap
                        && win.ExpandedTitle.LineHeight == 21
                        && win.ExpandedTitle.ActualHeight <= 44.5
                        && (title.Length < 20 || win.ExpandedTitle.ActualHeight >= 39.5)
                        && Equals(win.ExpandedTitle.ToolTip, title);
                    var multiDpiOk = true;
                    if (title.Length >= 20)
                    {
                        foreach (var dpiScale in new[] { 1.0, 1.1, 1.25, 1.33, 1.5, 1.75, 2.0, 2.25, 2.5, 3.0 })
                        {
                            var probeTitle = new TextBlock
                            {
                                FontFamily = win.ExpandedTitle.FontFamily,
                                FontSize = win.ExpandedTitle.FontSize,
                                FontWeight = win.ExpandedTitle.FontWeight,
                                TextWrapping = win.ExpandedTitle.TextWrapping,
                                TextTrimming = win.ExpandedTitle.TextTrimming,
                                LineHeight = win.ExpandedTitle.LineHeight,
                                LineStackingStrategy = win.ExpandedTitle.LineStackingStrategy,
                                MaxHeight = win.ExpandedTitle.MaxHeight,
                                UseLayoutRounding = true,
                                Text = title,
                            };
                            VisualTreeHelper.SetRootDpi(probeTitle, new DpiScale(dpiScale, dpiScale));
                            probeTitle.Measure(new Size(276, double.PositiveInfinity));
                            probeTitle.Arrange(new Rect(0, 0, 276, probeTitle.DesiredSize.Height));
                            if (probeTitle.DesiredSize.Height is < 40.0 or > 44.0)
                            {
                                multiDpiOk = false;
                                break;
                            }
                        }
                    }
                    titleOk = titleOk && multiDpiOk;
                    var layoutOk = artBounds.Width == 88 && artBounds.Height == 88
                        && artBounds.Right <= infoBounds.Left - 15.5
                        && titleBounds.Bottom <= subBounds.Top + 0.1
                        && subBounds.Bottom <= trackBounds.Top - 12
                        && trackBounds.Bottom <= timeBounds.Top + 0.1
                        && timeBounds.Bottom <= controlsBounds.Top + 0.1
                        && infoBounds.Top - cardTop >= 10 && cardBottom - infoBounds.Bottom >= 10
                        && win.CurrentWidth is >= 420 and <= 480
                        && Math.Abs(win.CurrentHeight - 176) < 0.1
                        && win.ProgressTrack.ActualWidth >= 270
                        && win.PlayButton.ActualWidth >= 40 && playCircle.Width == 34 && win.PlayPauseGlyph.FontSize >= 16
                        && win.MediaElapsedText.FontSize >= 11 && win.ProgressTipText.FontSize >= 11
                        && win.MediaElapsedText.Text == "01:24" && win.MediaRemainingText.Text == "-02:24"
                        && ReferenceEquals(win.ExpandedActionsRow.Parent, win.MediaControlsRow)
                        && ReferenceEquals(win.AudioOutputButton.Parent, win.MediaControlsRow)
                        && win.MusicVolume.Visibility == Visibility.Visible && volumeLevel.ActualWidth >= 55
                        && nextBounds.Right <= volumeBounds.Left && volumeBounds.Right <= infoBounds.Right + 0.1
                        && volumeBounds.Top >= timeBounds.Bottom
                        && tipNoOverlap;

                    win.SnapExpandedActivityForTest(MakeBatteryActivity());
                    ForceLayout(win.IslandBody, 560, win.CanvasHeight);
                    StepUntilSettled(win, 180);
                    var genericOk = ReferenceEquals(win.ExpandedInfo.Parent, initialInfoParent)
                        && ReferenceEquals(win.ExpandedActionsRow.Parent, initialActionsParent)
                        && win.ExpandedArt.Width == 88 && win.ExpandedArt.Height == 88
                        && win.MediaTimelineLabels.Visibility == Visibility.Collapsed
                        && win.BatteryAirPodsLink.Parent == win.ExpandedSubtitleRow && !win.IsRenderHooked;
                    return (firstFill && titleOk && layoutOk && genericOk,
                        $"fill={firstFill}, title={titleOk}({titleBounds}), layout={layoutOk}(art={artBounds}, info={infoBounds}, tip={tipBounds}, subB={subBounds.Bottom:F1}), generic={genericOk}");
                }
                finally { win.Close(); }
            });
        }

        // 7. FEATURE #5: Battery card headphone link → AirPods 3-col detail + Charge 80%/100% green dot & DND
        RunCase("FEATURE #5：电池卡耳机文本可点击原位切 AirPods 三列详情 + 充电 80%/100% 绿点提示与当前页免打扰", () =>
        {
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var apStatus = MakeSampleAirPodsStatus();
                win.SetAirPodsStatusForTest(apStatus);

                var battery = MakeBatteryActivity("Charging · User AirPods: L 90%  R 85%");
                win.SnapExpandedActivityForTest(battery);

                var linkVisible = win.IsBatteryAirPodsLinkVisible
                    && win.ExpandedSubtitle.Text == "Charging · "
                    && win.BatteryAirPodsLinkText.Text == "User AirPods: L 90%  R 85%"
                    && Equals(win.BatteryAirPodsLink.ToolTip, Loc.Island.TapForAirPodsDetails);

                // 点击耳机段 → 原位切入 AirPods 三列详情卡
                var clickedLink = win.ClickBatteryAirPodsLinkForTest();
                StepUntilSettled(win, 160);
                var airpodsOpened = clickedLink
                    && win.IsAirPodsCardActive
                    && win.AirPodsContent.Opacity > 0.95
                    && !win.IsRenderHooked;

                // 切到时钟胶囊后触发 80% 充电绿点提示
                win.CloseAirPodsCard();
                win.SetActivityForTest(MakeClockActivity("16:05", "Wed, Dec 2"), agyRunningOverride: false);
                StepUntilSettled(win, 160);

                win.TriggerBatteryChargeThresholdForTest(80);
                StepFrames(win, 60);
                var charged80Ok = win.IsMilestoneBannerActive
                    && win.IsMilestoneBannerDotVisible
                    && win.MilestoneBannerText == Loc.Island.BatteryCharged80;

                // 切到电池视图 → 自动消退且 100% 触发被免打扰拦截
                win.SetActivityForTest(battery, agyRunningOverride: false);
                StepFrames(win, 20);
                var dismissedOnBattery = !win.IsMilestoneBannerActive;
                win.TriggerBatteryChargeThresholdForTest(100);
                var dndOnBattery = !win.IsMilestoneBannerActive;

                var ok = linkVisible && airpodsOpened && charged80Ok && dismissedOnBattery && dndOnBattery;
                return (ok, $"link={linkVisible}, airpods={airpodsOpened}, c80={charged80Ok}('{win.MilestoneBannerText}'), dismiss={dismissedOnBattery}, dnd={dndOnBattery}");
            }
            finally
            {
                win.Close();
            }
        });

        // 8. FEATURE #6: AGY running-task Phase/Elapsed popover + 5h ETA + <=6 char alias + Alt Ready green dot
        RunCase("FEATURE #6：AGY 运行球任务 Phase/耗时浮层 + 5h 耗尽预测 + 本地短别名（零邮箱）+ 备号 5h 回满通知", () =>
        {
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SetActivityForTest(MakeClockActivity("18:10", "Wed, Dec 2"), agyRunningOverride: true, agyRunningCountOverride: 2);
                StepFrames(win, 40);

                var tasks = new AgyRunningTaskInfo[]
                {
                    new("task-1", "thinking", TimeSpan.FromSeconds(84), "Gemini 4 Neon"),
                    new("task-2", "tool", TimeSpan.FromSeconds(12), "Claude Opus"),
                };
                win.SetAgyTasksPopoverOpenForTest(true, tasks);
                var popTexts = CollectAllTexts(win.AgyTasksPopoverRows);
                var expectedElapsed = AgyQuotaFormat.FormatShortDuration(TimeSpan.FromSeconds(84));
                var popoverOk = win.IsAgyTasksPopoverOpen
                    && win.AgyTasksPopoverRows.Children.Count == 2
                    && popTexts.Any(t => t.Contains("Thinking", StringComparison.Ordinal))
                    && popTexts.Any(t => t.Contains("Tool", StringComparison.Ordinal))
                    && popTexts.Any(t => t.Contains(expectedElapsed, StringComparison.Ordinal))
                    && popTexts.All(t => !t.Contains('@'));

                win.SetAgyTasksPopoverOpenForTest(false);
                var popoverClosed = !win.IsAgyTasksPopoverOpen;

                // 渲染带 5h ETA 与本地短别名（Main / Alt）的 AGY 卡片
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var snap = MakeRichAgySnapshot(nowMs);
                win.RenderAgyQuotaSnapshotForTest(snap, nowMs);
                var agyTexts = CollectAllTexts(win.AgyQuotaBody);
                var hasEta = agyTexts.Any(t => t.Contains("~42m left", StringComparison.Ordinal));
                var hasAliases = agyTexts.Contains("Main") && agyTexts.Contains("Alt");
                var zeroEmail = agyTexts.All(t => !t.Contains('@'));

                // 备号 5h 回满：查看 AGY 时免打扰，切到时钟时弹出绿点横幅
                win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.AltFiveHourReady, "Alt", "Gemini", 100, null));
                var dndOnAgy = !win.IsMilestoneBannerActive;

                win.ToggleExpanded();
                win.SetActivityForTest(MakeClockActivity("18:11", "Wed, Dec 2"), agyRunningOverride: false);
                StepUntilSettled(win, 140);
                win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.AltFiveHourReady, "Alt", "Gemini", 100, null));
                StepFrames(win, 60);
                var altReadyShown = win.IsMilestoneBannerActive
                    && win.IsMilestoneBannerDotVisible
                    && win.MilestoneBannerText == Loc.Island.AgyAltFiveHourReady("Alt");

                var ok = popoverOk && popoverClosed && hasEta && hasAliases && zeroEmail && dndOnAgy && altReadyShown;
                return (ok, $"pop={popoverOk}, popClosed={popoverClosed}, eta={hasEta}, alias={hasAliases}, zeroEmail={zeroEmail}, dnd={dndOnAgy}, altReady={altReadyShown}");
            }
            finally
            {
                win.Close();
            }
        });

        // 9. FEATURE #7: Clipboard drag-out (Text/Image/File) with zero click-to-copy conflict
        RunCase("FEATURE #7：剪贴板文本/图片/文件拖拽拖出（图片按需落临时 PNG）与单击复制零冲突 + 提示文案可见", () =>
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-v2-shelf-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            var win = new IslandWindow();
            ShelfStore? store = null;
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                store = new ShelfStore(tmpDir);
                var sampleFile = Path.Combine(tmpDir, "notes.txt");
                File.WriteAllText(sampleFile, "shima drag sample");

                store.AddText("Hello Shima drag text");
                store.AddImage(CreateSyntheticBitmapSource(48, 48));
                store.AddClipboardFiles([sampleFile]);

                var fileEntry = store.Clipboard.First(e => e.Kind == ShelfKind.File);
                var imgEntry = store.Clipboard.First(e => e.Kind == ShelfKind.Image);
                var textEntry = store.Clipboard.First(e => e.Kind == ShelfKind.Text);

                win.BindShelf(store);
                win.OpenShelf(ShelfMode.Clipboard);
                StepFrames(win, 40);

                var hintHasDrag = win.ShelfSub.Text.Contains(Loc.Island.ShelfClipboardDragHint, StringComparison.Ordinal);

                var draggedPayloads = new List<DataObject>();
                var copiedTexts = new List<string>();
                win.ShelfDragOutOverrideForTest = (_, data) => { draggedPayloads.Add(data); return true; };
                win.ShelfCopyOverrideForTest = entry => copiedTexts.Add(entry.Text);

                // 文本拖拽 (> 6 DIP) -> UnicodeText 且绝不触发 click-to-copy
                var dragTextRes = win.SimulateShelfRowDragOrClickForTest(textEntry, new Point(10, 10), new Point(22, 12));
                var textDragOk = dragTextRes.Dragged && !dragTextRes.Copied
                    && draggedPayloads.Count == 1
                    && draggedPayloads[0].GetDataPresent(DataFormats.UnicodeText)
                    && Equals(draggedPayloads[0].GetData(DataFormats.UnicodeText), "Hello Shima drag text");

                // 图片拖拽 -> 延迟导出临时 PNG 并提供 FileDrop，绝不触发 copy
                var dragImgRes = win.SimulateShelfRowDragOrClickForTest(imgEntry, new Point(10, 10), new Point(24, 10));
                string? tempImgPath = null;
                var imgDragOk = dragImgRes.Dragged && !dragImgRes.Copied
                    && draggedPayloads.Count == 2
                    && draggedPayloads[1].GetDataPresent(DataFormats.FileDrop)
                    && draggedPayloads[1].GetData(DataFormats.FileDrop) is string[] imgFiles
                    && imgFiles.Length == 1
                    && File.Exists(tempImgPath = imgFiles[0])
                    && tempImgPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

                // 文件拖拽 -> FileDrop，绝不触发 copy
                var dragFileRes = win.SimulateShelfRowDragOrClickForTest(fileEntry, new Point(10, 10), new Point(10, 22));
                var fileDragOk = dragFileRes.Dragged && !dragFileRes.Copied
                    && draggedPayloads.Count == 3
                    && draggedPayloads[2].GetDataPresent(DataFormats.FileDrop)
                    && draggedPayloads[2].GetData(DataFormats.FileDrop) is string[] files
                    && files.Length == 1 && string.Equals(files[0], sampleFile, StringComparison.OrdinalIgnoreCase);

                // 单击 (< 6 DIP) -> 触发 click-to-copy 且不触发 drag-out
                var clickRes = win.SimulateShelfRowDragOrClickForTest(textEntry, new Point(10, 10), new Point(12, 11));
                var clickCopyOk = !clickRes.Dragged && clickRes.Copied
                    && draggedPayloads.Count == 3
                    && copiedTexts.Count == 1 && copiedTexts[0] == textEntry.Text;

                var ok = hintHasDrag && textDragOk && imgDragOk && fileDragOk && clickCopyOk;
                return (ok, $"hint={hintHasDrag}('{win.ShelfSub.Text}'), txtDrag={textDragOk}, imgDrag={imgDragOk}({tempImgPath}), fileDrag={fileDragOk}, clickCopy={clickCopyOk}");
            }
            finally
            {
                win.Close();
                store?.Dispose();
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        RunCase("收起时钟：中英文的时间和日期作为整体水平居中", () =>
        {
            var win = new IslandWindow();
            try
            {
                foreach (var date in new[] { "Dec 16 · Wednesday", "12月16日 · 星期三" })
                {
                    win.SetActivityForTest(MakeClockActivity("08:12", date), agyRunningOverride: false);
                    SnapAndRender(win);
                    ForceLayout(win.IslandBody, 560, 140);
                    var group = win.TitleGroup;
                    var center = group.TranslatePoint(new Point(group.ActualWidth / 2, 0), win.CompactContent);
                    var offset = center.X - win.CompactContent.ActualWidth / 2;
                    if (group.ActualWidth <= 0 || Math.Abs(offset) > 0.5)
                        return (false, $"{date}: width={group.ActualWidth:F2}, offset={offset:F2} DIP");
                }
                return (true, "centered");
            }
            finally
            {
                win.Close();
            }
        });

        RunCase("收起卡：标题和歌词槽居于图标与右边界或频谱之间，切换时两端位置不变", () =>
        {
            using var audio = new AudioPulse();
            var win = new IslandWindow();
            try
            {
                var media = MakeMediaActivity("Starlight", "Muse", .4, CreateSyntheticBitmapSource(96, 96));
                var battery = MakeBatteryActivity();
                var cases = new[]
                {
                    (battery, false), (MakeWeatherForecastActivity(), false), (MakeAgyPeekActivity(), false), (media, false),
                    (battery with { Glyph = "", Title = "纯文字", Subtitle = null }, false),
                    (media with { Title = "带频谱的歌曲" }, true), (battery, false)
                };
                foreach (var (activity, spectrum) in cases)
                {
                    // 只模拟频谱可用性，不启动音频采集。
                    if (spectrum)
                    {
                        typeof(AudioPulse).GetProperty(nameof(AudioPulse.IsAvailable))!.SetValue(audio, true);
                        win.BindAudio(audio);
                    }
                    win.SetActivityForTest(activity, agyRunningOverride: false);
                    SnapAndRender(win);
                    ForceLayout(win.IslandBody, 560, 140);

                    double X(FrameworkElement e, double x) =>
                        e.TranslatePoint(new Point(x, 0), win.CompactContent).X - win.CompactContent.ActualWidth / 2;
                    var half = win.TargetWidthForTest / 2;
                    var icon = win.CompactArt.Visibility == Visibility.Visible;
                    var left = icon ? X(win.CompactArt, win.CompactArt.ActualWidth) : -half;
                    var right = spectrum ? X(win.Spectrum, 0) : half;
                    var mid = (left + right) / 2;
                    if ((win.Spectrum.Visibility == Visibility.Visible) != spectrum
                        || (icon && Math.Abs(X(win.CompactArt, 0) + half - 6) > .5)
                        || (spectrum && Math.Abs(half - X(win.Spectrum, win.Spectrum.ActualWidth) - 14) > .5)
                        || win.TitleGroup.ActualWidth <= 0
                        || Math.Abs(X(win.TitleGroup, win.TitleGroup.ActualWidth / 2) - mid) > .5
                        || Math.Abs(X(win.CompactTextSlot, win.CompactTextSlot.ActualWidth / 2) - mid) > .5)
                        return (false, $"{activity.Title}: bounds={left:F1}/{right:F1}, shift={win.CompactTextShift.X:F1}");
                }
                return (true, "centered");
            }
            finally
            {
                win.Close();
            }
        });

        RunCase("展开时钟：秒位滚动、跨日、双语、时区与夏令时切换，切卡停表", () =>
        {
            var previousLanguage = Loc.Current;
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var utc = new DateTimeOffset(2026, 12, 2, 15, 59, 58, TimeSpan.Zero);
                var zone = TimeZoneInfo.CreateCustomTimeZone("Asia/Ulaanbaatar", TimeSpan.FromHours(8), "Ulaanbaatar", "ULAT");
                win.ExpandedClockSourceForTest = () => (utc, zone);
                var clock = MakeClockActivity("23:59", "Wed, Dec 2");
                win.SetActivityForTest(clock, agyRunningOverride: false);
                var compact = win.CompactRollingClock.Text == "23:59" && !win.IsExpandedClockRunningForTest;

                win.SnapExpandedActivityForTest(clock);
                ForceLayout(win.IslandBody, 560, 140);
                var expanded = win.IsExpandedClockRunningForTest && win.ExpandedClockLayout.Visibility == Visibility.Visible
                    && win.ExpandedLayout.Visibility == Visibility.Collapsed && win.ExpandedContent.Width == 380
                    && win.ExpandedRollingClock.Text == "23:59:58" && win.ExpandedClockDate.Text == "Wed, Dec 2"
                    && win.ExpandedClockOffset.Text == "Local time · UTC+8" && win.ExpandedClockZone.Text == "Ulaanbaatar";
                utc = utc.AddSeconds(1);
                win.RefreshLocalization();
                var slots = win.ExpandedRollingClock.GetSlotStatesForTest();
                var rolling = slots.Count == 8 && slots[7].IsAnimating && slots.Take(7).All(s => !s.IsAnimating)
                    && win.CompactRollingClock.Text == "23:59" && !win.CompactRollingClock.IsAnimating;

                utc = utc.AddSeconds(1);
                Loc.SetLanguage(UiLanguage.Zh);
                var midnight = win.ExpandedRollingClock.Text == "00:00:00"
                    && win.ExpandedClockDate.Text.Contains("12月3日", StringComparison.Ordinal)
                    && win.ExpandedClockOffset.Text == "本地时间 · UTC+8";

                zone = TimeZoneInfo.CreateCustomTimeZone("Asia/Kathmandu", TimeSpan.FromMinutes(345), "Kathmandu", "NPT");
                win.RefreshLocalization();
                var switched = win.ExpandedRollingClock.Text == "21:45:00" && win.ExpandedClockZone.Text == "Kathmandu"
                    && win.ExpandedClockOffset.Text == "本地时间 · UTC+5:45";

                zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
                utc = new DateTimeOffset(2026, 3, 8, 6, 59, 59, TimeSpan.Zero);
                Loc.SetLanguage(UiLanguage.En);
                var winter = win.ExpandedRollingClock.Text == "01:59:59" && win.ExpandedClockOffset.Text == "Local time · UTC−5";
                utc = utc.AddSeconds(1);
                win.RefreshLocalization();
                var summer = win.ExpandedRollingClock.Text == "03:00:00" && win.ExpandedClockOffset.Text == "Local time · UTC−4";

                win.SnapExpandedActivityForTest(MakeBatteryActivity());
                var restored = !win.IsExpandedClockRunningForTest && win.ExpandedClockLayout.Visibility == Visibility.Collapsed
                    && win.ExpandedLayout.Visibility == Visibility.Visible;
                return (compact && expanded && rolling && midnight && switched && winter && summer && restored,
                    $"compact={compact}, expanded={expanded}, rolling={rolling}, midnight={midnight}, switched={switched}, DST={winter}/{summer}, restored={restored}");
            }
            finally
            {
                win.Close();
                Loc.SetLanguage(previousLanguage, notify: false);
            }
        });

        // 10. FEATURES #11, #12, #13: Milestone banners + Privacy anti-collision + DND + RollingClockText + MarqueeText
        RunCase("FEATURES #11/#12/#13：三大里程碑侧边横幅队列/免打扰/隐私零遮挡 + 单数字滚动时钟 + AGY 长标题跑马灯", () =>
        {
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);

                // A. 三大里程碑横幅排队 + 依次展示 + 隐私点防碰撞
                win.SetActivityForTest(MakeMediaActivity("Starlight", "Muse", 0.3), agyRunningOverride: false);
                StepUntilSettled(win, 120);

                win.TriggerClockTopOfHourForTest(new DateTime(2026, 12, 2, 15, 0, 0));
                win.TriggerBatteryDropMilestoneForTest(30);
                win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.QuotaDrop10, "Main", "Gemini", 50, null));
                StepFrames(win, 60);

                var firstBannerOk = win.IsMilestoneBannerActive
                    && win.MilestoneBannerText == "15:00"
                    && win.MilestoneBannerQueueCount == 2
                    && win.MilestoneSplitBannerHost.Opacity > 0.9;

                // 隐私点亮起必须压过里程碑横幅（隐私绿点绝不被遮挡）
                win.SetPrivacyDemoOverride(new PrivacyStatus(CameraActive: true, MicrophoneActive: false, LocationActive: false));
                StepFrames(win, 90);
                var privacyPriorityOk = win.PrivacySplitPanel.Opacity > 0.95
                    && win.MilestoneSplitBannerHost.Opacity < 0.05;
                win.SetPrivacyDemoOverride(default(PrivacyStatus));
                StepFrames(win, 90);

                // 依次到期：Battery 30% -> AGY Gemini 50% -> 干净收起 0 CPU
                win.ExpireMilestoneBannerForTest();
                StepFrames(win, 40);
                var secondBannerOk = win.MilestoneBannerText == Loc.Island.BatteryDropMilestone(30)
                    && win.MilestoneBannerQueueCount == 1;

                win.ExpireMilestoneBannerForTest();
                StepFrames(win, 40);
                var thirdBannerOk = win.MilestoneBannerText == Loc.Island.AgyQuotaDropMilestone("Gemini", 50)
                    && win.MilestoneBannerQueueCount == 0;

                win.ExpireMilestoneBannerForTest();
                StepUntilSettled(win, 180);
                var bannersCleared = !win.IsMilestoneBannerActive
                    && !win.IsMilestoneBannerDisplayed
                    && !win.IsRenderHooked;

                // B. 当前视图免打扰：时钟页不弹整点，电量页不弹电量 -10%，AGY 页不弹 AGY -10%
                win.SetActivityForTest(MakeClockActivity("10:59", "Wed, Dec 2"), agyRunningOverride: false);
                StepUntilSettled(win, 140);
                win.TriggerClockTopOfHourForTest(new DateTime(2026, 12, 2, 11, 0, 0));
                var dndClock = !win.IsMilestoneBannerActive;

                // C. FEATURE #12: RollingClockText 10:59 -> 11:00 无整卡快照闪烁，仅数字位滚动
                win.SetActivityForTest(MakeClockActivity("11:00", "Wed, Dec 2"), agyRunningOverride: false);
                var rollingClockOk = win.CompactRollingClock.Visibility == Visibility.Visible
                    && win.ExpandedRollingClock.Visibility == Visibility.Visible
                    && win.CompactRollingClock.IsAnimating
                    && win.TransitionLayer.Visibility == Visibility.Collapsed;

                // D. FEATURE #13 + 回归：从无图标时钟切到 AGY 胶囊时，左侧图标与底板必须恢复可见且长标题启用跑马灯
                var agyLong = MakeAgyPeekActivity(
                    title: "Gemini 4 Hydrogen · High Reasoning",
                    subtitle: "Gemini 5h 62% · 2h15m · 14:30");
                win.SetActivityForTest(agyLong, agyRunningOverride: false);
                StepFrames(win, 30);
                ForceLayout(win.IslandBody, 560, 140);
                var agyLeftIconVisible = win.CompactArt.Visibility == Visibility.Visible
                    && win.CompactGlyph.Visibility == Visibility.Visible
                    && win.CompactArtBackdrop.Visibility == Visibility.Visible
                    && win.CompactGlyph.Opacity >= 0.99
                    && win.CompactGlyph.Text == "\uE9D9";
                var marqueeScrollingInPill = win.CompactAgyMarquee.Visibility == Visibility.Visible
                    && win.CompactAgyMarquee.IsScrolling;

                win.ToggleExpanded();
                StepFrames(win, 10);
                var marqueePausedInExpanded = !win.CompactAgyMarquee.IsScrolling;

                var ok = firstBannerOk && privacyPriorityOk && secondBannerOk && thirdBannerOk
                    && bannersCleared && dndClock && rollingClockOk && agyLeftIconVisible
                    && marqueeScrollingInPill && marqueePausedInExpanded;
                return (ok, $"b1={firstBannerOk}, priv={privacyPriorityOk}, b2={secondBannerOk}, b3={thirdBannerOk}, clr={bannersCleared}, dndClk={dndClock}, roll={rollingClockOk}, agyIcon={agyLeftIconVisible}, mqPill={marqueeScrollingInPill}, mqExp={marqueePausedInExpanded}");
            }
            finally
            {
                win.Close();
            }
        });

        Console.WriteLine($"  {passed} 项通过，{failed} 项失败");
        return (passed, failed);
    }

    /// <summary>
    /// 渲染 Wave 2 全部 2x DPI 高清验收截图（含深色/亮色桌面对比、黑岛/自适应白岛、悬停进度条、
    /// 滚动时钟、长标题跑马灯、AirPods 入口与详情、天气未开启引导、灵动条+隐私自动展开、
    /// 五类右侧里程碑/绿点横幅、AGY 任务浮层、剪贴板拖拽提示及设置窗口 En/Zh）。
    /// </summary>
    public static bool RenderV2Shots(string outDir)
    {
        Console.WriteLine($"=== V2 Island 2x DPI 视觉验收截图导出 ({outDir}) ===");
        Directory.CreateDirectory(outDir);

        var (ok, detail, count) = RunSta(() =>
        {
            var shots = new List<(string Name, bool Ok, string Info)>();
            var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-v2-shots-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            ShelfStore? shelfStore = null;
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var rootGrid = (FrameworkElement)win.Content;
                var nowMs = new DateTimeOffset(2026, 12, 2, 15, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
                var coverImg = CreateSyntheticBitmapSource(96, 96);

                var agyPeek = MakeAgyPeekActivity("Gemini 4 Hydrogen · High Reasoning", "Gemini 5h 62% · 2h15m · 14:30");
                var views = BuildSampleViews(win, agyPeek, WeatherProvider.CreateDisabledPromptActivity(), MakeBatteryActivity());
                win.BindViews(views);

                void SaveShot(string fileName, FrameworkElement elem, double canvasW, double canvasH, int cropW, int cropH, bool darkDesktopBackdrop, bool alignTop = false, bool refreshProgress = false)
                {
                    var path = Path.Combine(outDir, fileName);
                    var (sOk, sInfo) = RenderPng(elem, win, path, canvasW, canvasH, cropW, cropH, scale: 2.0, darkDesktopBackdrop, refreshProgress, alignTop);
                    shots.Add((fileName, sOk, sInfo));
                }

                // 1. Dark island clock capsule (on warm light desktop)
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SetActivityForTest(MakeClockActivity("08:12", "Dec 16 · Wednesday"), agyRunningOverride: false);
                SnapAndRender(win);
                SaveShot("01-capsule-clock-dark.png", win.IslandBody, 560, 140, 320, 84, darkDesktopBackdrop: false);

                // 2. Adaptive White island clock capsule + toolbar dock (on dark desktop #14161A)
                win.SetLightSurfaceForTest(true, immediate: true);
                win.SetActivityForTest(MakeClockActivity("08:12", "12月16日 · 星期三"), agyRunningOverride: false);
                SnapAndRender(win);
                SaveShot("01-capsule-clock-white-zh.png", win.IslandBody, 560, 140, 320, 84, darkDesktopBackdrop: true);
                win.SetToolbarOpenInstantForTest(true);
                SnapAndRender(win);
                SaveShot("02-capsule-clock-white-dock.png", rootGrid, 880, Math.Max(180, Math.Ceiling(win.Height)), 460, 132, darkDesktopBackdrop: true, alignTop: true);
                win.SetToolbarOpenInstantForTest(false);

                // 3. Adaptive White island media capsule with album cover
                win.SetActivityForTest(MakeMediaActivity("Midnight City", "M83", 0.37, coverImg), agyRunningOverride: false);
                SnapAndRender(win);
                SaveShot("03-capsule-media-white.png", win.IslandBody, 560, 140, 380, 84, darkDesktopBackdrop: true);

                // 4 & 5. Music expanded hover-seek (5px track + 01:24 / 03:48) — Dark & White
                win.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                    Position: TimeSpan.FromSeconds(84),
                    Duration: TimeSpan.FromSeconds(228),
                    CanSeek: true,
                    IsPlaying: true);
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SnapExpandedActivityForTest(MakeMediaActivity("Midnight City", "M83", 84.0 / 228.0, coverImg));
                ForceLayout(win.IslandBody, 560, 140);
                win.SimulateProgressHoverForTest(true, immediate: true);
                using var simulatedDevice = new AudioDeviceService(
                    () => (false, null, null),
                    new AudioOutputState("demo", "Speakers", false, true, "phones", "Headphones", true),
                    volumeOverride: (_, _) => new MusicVolumeState(62, false));
                win.BindAudioDevice(simulatedDevice);
                var demoLevel = (Slider)win.MusicVolume.Template.FindName("Level", win.MusicVolume);
                for (int wait = 0; wait < 50 && !demoLevel.IsEnabled; wait++)
                {
                    Thread.Sleep(5);
                    FlushUi(DispatcherPriority.Background);
                }
                ForceLayout(win.IslandBody, 560, win.CanvasHeight);
                SaveShot("04-music-hover-seek-dark.png", win.IslandBody, 560, win.CanvasHeight, 480, 224, darkDesktopBackdrop: false, refreshProgress: true);

                win.SetLightSurfaceForTest(true, immediate: true);
                win.SimulateProgressHoverForTest(true, immediate: true);
                SaveShot("05-music-hover-seek-white.png", win.IslandBody, 560, win.CanvasHeight, 480, 224, darkDesktopBackdrop: true, refreshProgress: true);
                win.SimulateProgressHoverForTest(false, immediate: true);

                win.SnapExpandedActivityForTest(MakeMediaActivity(
                    "Candy Bounce (2023 Remastered Extended Instrumental Concert Edition Live in Tokyo)",
                    "Miruku Orchestra Featuring Special Guest Ensemble", 84.0 / 228.0, coverImg));
                win.SetLightSurfaceForTest(false, immediate: true);
                SaveShot("26-music-long-title-dark.png", win.IslandBody, 560, win.CanvasHeight, 560, 224, darkDesktopBackdrop: false, refreshProgress: true);
                win.SetLightSurfaceForTest(true, immediate: true);
                SaveShot("27-music-long-title-white.png", win.IslandBody, 560, win.CanvasHeight, 560, 224, darkDesktopBackdrop: true, refreshProgress: true);

                // 6 & 7. AGY Quota card with 5h ETA & short aliases (Main / Alt) — Dark & White
                var richAgy = MakeRichAgySnapshot(nowMs);
                win.SetLightSurfaceForTest(false, immediate: true);
                win.RenderAgyQuotaSnapshotForTest(richAgy, nowMs);
                var agyCropH = (int)Math.Ceiling(win.AgyQuotaTargetHeight + 48);
                SaveShot("06-agy-quota-eta-alias-dark.png", rootGrid, 880, Math.Ceiling(win.Height), 496, agyCropH, darkDesktopBackdrop: false, alignTop: true);

                win.SetLightSurfaceForTest(true, immediate: true);
                win.RenderAgyQuotaSnapshotForTest(richAgy, nowMs);
                SaveShot("07-agy-quota-eta-alias-white.png", rootGrid, 880, Math.Ceiling(win.Height), 496, agyCropH, darkDesktopBackdrop: true, alignTop: true);

                // 8. AGY capsule MarqueeText mid-scroll (dark island)
                win.SetLightSurfaceForTest(false, immediate: true);
                win.ToggleExpanded();
                win.SetActivityForTest(agyPeek, agyRunningOverride: false);
                SnapAndRender(win);
                ForceLayout(win.IslandBody, 560, 140);
                win.CompactAgyMarquee.StepAnimationForTest(2.1); // past 1.2s dwell -> mid-scroll with dual feathered edges!
                SaveShot("08-agy-marquee-midscroll.png", win.IslandBody, 560, 140, 460, 84, darkDesktopBackdrop: false);

                // 9. RollingClockText mid-roll (10:59 -> 11:00)
                win.SetActivityForTest(MakeClockActivity("10:59", "Wed, Dec 2"), agyRunningOverride: false);
                SnapAndRender(win);
                win.SetActivityForTest(MakeClockActivity("11:00", "Wed, Dec 2"), agyRunningOverride: false);
                SnapAndRender(win);
                win.CompactRollingClock.StepAnimationForTest(0.035);
                win.CompactRollingClock.StepAnimationForTest(0.035); // ~45% mid-roll of digits 1, 3, 4 while '1' & ':' stay rock solid!
                SaveShot("09-rolling-clock-midroll.png", win.IslandBody, 560, 140, 320, 84, darkDesktopBackdrop: false);

                // 展开时钟以固定 UTC 瞬间和时区离屏呈现，不依赖截图机器的时间设置。
                var clockZone = TimeZoneInfo.CreateCustomTimeZone("Asia/Ulaanbaatar", TimeSpan.FromHours(8), "Ulaanbaatar", "ULAT");
                win.ExpandedClockSourceForTest = () => (new DateTimeOffset(2026, 12, 2, 2, 42, 36, TimeSpan.Zero), clockZone);
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SnapExpandedActivityForTest(MakeClockActivity("10:42", "Wed, Dec 2"));
                SaveShot("28-clock-expanded-en-dark.png", win.IslandBody, 560, 140, 460, 184, darkDesktopBackdrop: false);
                Loc.SetLanguage(UiLanguage.Zh);
                win.SetLightSurfaceForTest(true, immediate: true);
                SaveShot("29-clock-expanded-zh-white.png", win.IslandBody, 560, 140, 460, 184, darkDesktopBackdrop: true);
                win.ExpandedClockSourceForTest = null;
                Loc.SetLanguage(UiLanguage.En);

                // 10, 11, 12. Battery card clickable AirPods link -> AirPods 3-col detail (White & Dark)
                var apStatus = MakeSampleAirPodsStatus();
                win.SetAirPodsStatusForTest(apStatus);
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SnapExpandedActivityForTest(MakeBatteryActivity("Charging · User AirPods: L 90%  R 85%"));
                SaveShot("10-battery-airpods-link-dark.png", win.IslandBody, 560, 140, 500, 184, darkDesktopBackdrop: false, refreshProgress: true);

                win.ClickBatteryAirPodsLinkForTest();
                StepUntilSettled(win, 160);
                SaveShot("11-airpods-detail-dark.png", win.IslandBody, 560, 140, 476, 180, darkDesktopBackdrop: false);

                win.SetLightSurfaceForTest(true, immediate: true);
                SaveShot("12-airpods-detail-white.png", win.IslandBody, 560, 140, 476, 180, darkDesktopBackdrop: true);
                win.CloseAirPodsCard();
                StepUntilSettled(win, 140);

                // 13 & 14. Weather unconfigured/disabled prompt card with Open Weather Settings pill (En & Zh)
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SnapExpandedActivityForTest(WeatherProvider.CreateDisabledPromptActivity());
                SaveShot("13-weather-disabled-prompt-en.png", win.IslandBody, 560, 140, 460, 184, darkDesktopBackdrop: false);

                Loc.SetLanguage(UiLanguage.Zh);
                win.SnapExpandedActivityForTest(WeatherProvider.CreateDisabledPromptActivity());
                SaveShot("14-weather-disabled-prompt-zh.png", win.IslandBody, 560, 140, 460, 184, darkDesktopBackdrop: false);
                Loc.SetLanguage(UiLanguage.En);

                // 15. Dot mode + Privacy dot auto-expanded capsule
                win.SetActivityForTest(MakeClockActivity("14:20", "Wed, Dec 2"), agyRunningOverride: false);
                win.SetDotMode(true);
                StepUntilSettled(win, 160);
                win.SetPrivacyDemoOverride(new PrivacyStatus(CameraActive: true, MicrophoneActive: true, LocationActive: false));
                StepUntilSettled(win, 180);
                SaveShot("15-dot-privacy-auto-capsule.png", win.IslandBody, 560, 140, 380, 84, darkDesktopBackdrop: false);
                win.SetPrivacyDemoOverride(default(PrivacyStatus));
                win.SetDotMode(false);
                StepUntilSettled(win, 160);

                // 16..20. Milestone side banners (Clock top-of-hour, Battery -10%, Charge 80% green dot, AGY -10%, AGY Alt Ready on White)
                win.SetActivityForTest(MakeMediaActivity("Starlight", "Muse", 0.4, coverImg), agyRunningOverride: false);
                SnapAndRender(win);

                win.TriggerClockTopOfHourForTest(new DateTime(2026, 12, 2, 15, 0, 0));
                StepUntilSettled(win, 140);
                SaveShot("16-banner-clock-top-of-hour.png", win.IslandBody, 560, 140, 560, 84, darkDesktopBackdrop: false);
                win.ExpireMilestoneBannerForTest();
                StepUntilSettled(win, 140);

                win.TriggerBatteryDropMilestoneForTest(30);
                StepUntilSettled(win, 140);
                SaveShot("17-banner-battery-drop-30.png", win.IslandBody, 560, 140, 560, 84, darkDesktopBackdrop: false);
                win.ExpireMilestoneBannerForTest();
                StepUntilSettled(win, 140);

                win.TriggerBatteryChargeThresholdForTest(80);
                StepUntilSettled(win, 140);
                SaveShot("18-banner-battery-charged-80.png", win.IslandBody, 560, 140, 560, 84, darkDesktopBackdrop: false);
                win.ExpireMilestoneBannerForTest();
                StepUntilSettled(win, 140);

                win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.QuotaDrop10, "Main", "Gemini", 50, null));
                StepUntilSettled(win, 140);
                SaveShot("19-banner-agy-drop-50.png", win.IslandBody, 560, 140, 560, 84, darkDesktopBackdrop: false);
                win.ExpireMilestoneBannerForTest();
                StepUntilSettled(win, 140);

                win.SetLightSurfaceForTest(true, immediate: true);
                win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.AltFiveHourReady, "Alt", "Gemini", 100, null));
                StepUntilSettled(win, 140);
                SaveShot("20-banner-agy-alt-ready-white.png", win.IslandBody, 560, 140, 560, 84, darkDesktopBackdrop: true);
                win.ExpireMilestoneBannerForTest();
                StepUntilSettled(win, 140);

                // 21. AGY running-task Phase/Elapsed popover below spinner
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SetActivityForTest(MakeClockActivity("18:10", "Wed, Dec 2"), agyRunningOverride: true, agyRunningCountOverride: 2);
                StepFrames(win, 80);
                var runningTasks = new AgyRunningTaskInfo[]
                {
                    new("t1", "thinking", TimeSpan.FromSeconds(94), "G4 Neon"),
                    new("t2", "tool", TimeSpan.FromSeconds(18), "Opus"),
                };
                win.SetAgyTasksPopoverOpenForTest(true, runningTasks);
                FlushUi(DispatcherPriority.Loaded);
                SaveShot("21-agy-tasks-popover.png", rootGrid, 880, Math.Max(200, Math.Ceiling(win.Height)), 520, 180, darkDesktopBackdrop: false, alignTop: true);
                win.SetAgyTasksPopoverOpenForTest(false);
                win.SetAgyRunningForTest(false);
                StepUntilSettled(win, 120);

                // 22..24. SettingsWindow General (Adaptive light surface) & Modules (AGY short aliases) in En & Zh
                RenderSettingsV2Shots(outDir, shots);

                // 25. Clipboard drag hint card (Adaptive White island)
                shelfStore = new ShelfStore(tmpDir);
                shelfStore.AddText("https://github.com/Miruku-H/Shima");
                shelfStore.AddImage(coverImg);
                win.BindShelf(shelfStore);
                win.SetLightSurfaceForTest(true, immediate: true);
                win.OpenShelf(ShelfMode.Clipboard);
                StepUntilSettled(win, 140);
                SaveShot("25-clipboard-drag-hint-white.png", rootGrid, 880, Math.Max(200, Math.Ceiling(win.Height)), 480, 210, darkDesktopBackdrop: true, alignTop: true);

                var allOk = shots.All(s => s.Ok);
                var failedList = string.Join("; ", shots.Where(s => !s.Ok).Select(s => $"{s.Name}:{s.Info}"));
                return (allOk, allOk ? $"{shots.Count} screenshots rendered OK" : $"Failed: {failedList}", shots.Count);
            }
            finally
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.Close();
                shelfStore?.Dispose();
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        Console.WriteLine($"  V2 Shots: {(ok ? "PASS" : "FAIL")} ({count} files) — {detail}");
        return ok;
    }

    private static void RenderSettingsV2Shots(string outDir, List<(string Name, bool Ok, string Info)> shots)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["acct-1"] = "Main",
            ["acct-2"] = "Alt",
        };

        void CaptureForLang(UiLanguage lang, string genFile, string modFile)
        {
            Loc.SetLanguage(lang, notify: false);
            var cfg = new AppConfig
            {
                Language = lang,
                AdaptiveLightSurface = true,
                MediaEnabled = true,
                ShelfEnabled = true,
                WeatherEnabled = true,
                LyricsEnabled = true,
                PulseEnabled = true,
                AgyAccountAliases = new Dictionary<string, string>(aliases),
            };
            var bridge = new SettingsBridge
            {
                Config = cfg,
                ToggleExpanded = () => { },
                Exit = () => { },
                ResetPosition = () => { },
                OpenClipboardShelf = () => { },
                OpenFilesShelf = () => { },
                SetDotMode = v => cfg.DotMode = v,
                GetAdaptiveLightSurface = () => cfg.AdaptiveLightSurface,
                SetAdaptiveLightSurface = v => cfg.AdaptiveLightSurface = v,
                SetPulse = v => cfg.PulseEnabled = v,
                SetLyrics = v => cfg.LyricsEnabled = v,
                SetLyricTranslation = v => cfg.LyricTranslation = v,
                SetLyricOffset = v => cfg.LyricOffsetMs = v,
                SetWeather = v => cfg.WeatherEnabled = v,
                SetLocation = (lat, lon, region) => { cfg.Latitude = lat; cfg.Longitude = lon; cfg.WeatherRegion = region; },
                SetMedia = v => cfg.MediaEnabled = v,
                SetShelfEnabled = v => cfg.ShelfEnabled = v,
                SetAirPodsEnabled = v => cfg.AirPodsEnabled = v,
                SetAirPodsEarDetection = v => cfg.AirPodsEarDetection = v,
                SetProviderEnabled = (_, _) => { },
                IsProviderEnabled = _ => true,
                GetAgyAccountAliases = () => new (string Key, int Index, string Alias)[]
                {
                    ("acct-1", 1, aliases["acct-1"]),
                    ("acct-2", 2, aliases["acct-2"]),
                },
                SetAgyAccountAlias = (k, a) => aliases[k] = AppConfig.SanitizeAgyAlias(a),
                HotkeyLabel = k => k == HotkeyKind.Expand ? "Ctrl+Shift+Space" : "Ctrl+Shift+D",
                SetHotkey = (_, spec) => spec,
                SubscribeHotkeyFired = _ => { },
                UnsubscribeHotkeyFired = _ => { },
                SetAutoStart = _ => true,
                AutoStartEnabled = () => true,
                SetStartMenu = _ => true,
                StartMenuRegistered = () => true,
                OpenConfigFolder = () => { },
                Providers =
                [
                    new ProviderToggle("agy-quota", "AGY Quota", _ => { }),
                    new ProviderToggle("volume", "Volume", _ => { }),
                    new ProviderToggle("usb", "USB Drives", _ => { }),
                    new ProviderToggle("network", "Network", _ => { }),
                ],
            };

            var sw = new SettingsWindow(bridge);
            try
            {
                if (!string.IsNullOrEmpty(genFile))
                {
                    sw.SelectTabForTest(0);
                    FlushUi(DispatcherPriority.Loaded);
                    sw.SelectTabForTest(0);
                    var p = Path.Combine(outDir, genFile);
                    var (ok, info) = RenderControlToPng(sw.RenderRoot, p, sw.Width, sw.Height, pad: 18, scale: 2.0);
                    shots.Add((genFile, ok, info));
                }

                sw.SelectTabForTest(1);
                FlushUi(DispatcherPriority.Loaded);
                sw.SelectTabForTest(1);
                var pm = Path.Combine(outDir, modFile);
                var (okm, infom) = RenderControlToPng(sw.RenderRoot, pm, sw.Width, sw.Height, pad: 18, scale: 2.0);
                shots.Add((modFile, okm, infom));
            }
            finally
            {
                sw.Close();
            }
        }

        CaptureForLang(UiLanguage.En, "22-settings-general-en.png", "23-settings-modules-aliases-en.png");
        CaptureForLang(UiLanguage.Zh, "", "24-settings-modules-aliases-zh.png");
        Loc.SetLanguage(UiLanguage.En, notify: false);
    }

    // ===== Helpers =====

    private static T RunSta<T>(Func<T> action)
    {
        T? result = default;
        Exception? error = null;
        var sta = new Thread(() =>
        {
            try
            {
                EnsureWpfApplication();
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(45_000))
            throw new TimeoutException("STA test thread timed out (45s)");
        if (error is not null)
            throw error;
        return result!;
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
    }

    private static void FlushUi(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void StepFrames(IslandWindow win, int count, double dt = 0.016)
    {
        for (var i = 0; i < count; i++)
            win.StepRenderFrameForTest(dt);
    }

    private static void StepUntilSettled(IslandWindow win, int maxFrames = 200, double dt = 0.016)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
            win.StepRenderFrameForTest(dt);
        win.StepRenderFrameForTest(0.0);
    }

    private static void SnapAndRender(IslandWindow win)
    {
        StepUntilSettled(win, 200);
        FlushUi(DispatcherPriority.Background);
    }

    private static void ForceLayout(FrameworkElement elem, double w, double h)
    {
        elem.Measure(new Size(w, h));
        elem.Arrange(new Rect(0, 0, w, h));
        elem.UpdateLayout();
    }

    private static List<string> CollectAllTexts(DependencyObject root)
    {
        var list = new List<string>();
        void Walk(DependencyObject node)
        {
            if (node is TextBlock tb && !string.IsNullOrEmpty(tb.Text))
                list.Add(tb.Text);
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
                Walk(VisualTreeHelper.GetChild(node, i));
            if (count == 0)
            {
                foreach (var child in LogicalTreeHelper.GetChildren(node))
                {
                    if (child is DependencyObject dep) Walk(dep);
                }
            }
        }
        Walk(root);
        return list;
    }

    private static List<IslandView> BuildSampleViews(
        IslandWindow win,
        IslandActivity agyPeek,
        IslandActivity weatherPeek,
        IslandActivity batteryPeek) =>
    [
        new("\uE8D6", Loc.Island.ViewMusic, "media", () => null),
        new("\uE753", Loc.Island.ViewWeather, "weather", () => weatherPeek),
        new("\uE823", Loc.Island.ViewClock, "clock", () => MakeClockActivity("10:42", "Wed, Dec 2")),
        new("\uE83E", Loc.Island.ViewBattery, "power", () => batteryPeek),
        new("\uE9D9", Loc.Island.ViewAgyQuota, AgyQuotaProvider.ProviderKey, () => agyPeek),
        new("\uE8C8", Loc.Island.ViewClipboard, "shelf:clipboard", () => null, () => win.OpenShelf(ShelfMode.Clipboard)),
        new("\uE8B7", Loc.Island.ViewFiles, "shelf:files", () => null, () => win.OpenShelf(ShelfMode.Files)),
    ];

    private static IslandActivity MakeClockActivity(string time, string date) => new()
    {
        Id = $"clock:{time}",
        ProviderId = "clock",
        Priority = ActivityPriority.Low,
        Glyph = "",
        Title = time,
        Subtitle = date,
        WantsMainSlot = true,
    };

    private static IslandActivity MakeMediaActivity(string title, string artist, double progress, ImageSource? art = null) => new()
    {
        Id = $"media:{title}",
        ProviderId = "media",
        Priority = ActivityPriority.Normal,
        Glyph = "\uE8D6",
        Title = title,
        Subtitle = artist,
        Artwork = art,
        Progress = progress,
        HasTransportControls = true,
        IsPlaying = true,
        WantsMainSlot = true,
    };

    private static IslandActivity MakeBatteryActivity(string subtitle = "Charging · 1 h 20 min left") => new()
    {
        Id = "power:peek",
        ProviderId = "power",
        Priority = ActivityPriority.Low,
        Glyph = "\uE83E",
        Title = "Battery 86%",
        Subtitle = subtitle,
        Progress = 0.86,
        WantsMainSlot = true,
    };

    private static IslandActivity MakeWeatherForecastActivity() => new()
    {
        Id = "weather:forecast",
        ProviderId = "weather",
        Priority = ActivityPriority.Low,
        Glyph = "\uE753",
        Title = "19° · Cloudy",
        Subtitle = "Feels 18° · no rain",
        Chart = [0.7, 0.6, 0.55, 0.65, 0.8, 0.9, 0.85, 0.7, 0.4, 0.2, 0.15, 0.3],
        ChartCaption = "Next 12 h · 1 h per bar",
        WantsMainSlot = true,
    };

    private static IslandActivity MakeAgyPeekActivity(
        string title = "G4 Neon · XHigh",
        string subtitle = "Gemini 5h 62% · 2h15m") => new()
    {
        Id = "agy-quota:peek",
        ProviderId = AgyQuotaProvider.ProviderKey,
        Priority = ActivityPriority.Low,
        Glyph = "\uE9D9",
        Title = title,
        Subtitle = subtitle,
        AccentColor = Color.FromRgb(0x34, 0xC7, 0x59),
        WantsMainSlot = true,
    };

    private static AirPodsStatus MakeSampleAirPodsStatus() => new(
        DeviceName: "User AirPods",
        LeftPct: 90,
        RightPct: 85,
        CasePct: 68,
        LeftCharging: false,
        RightCharging: true,
        CaseCharging: false,
        IsLidOpen: true,
        IsConnected: true,
        ModelName: "AirPods Pro 2",
        LeftInEar: true,
        RightInEar: true,
        HasEarDetection: true,
        IsOsBluetoothConnected: true);

    private static AgyQuotaSnapshot MakeRichAgySnapshot(long nowMs)
    {
        var baseSnap = AgyQuotaProvider.CreateDemoSnapshot(nowMs);
        var updatedPools = new List<AgyPoolGroup>();
        for (var i = 0; i < baseSnap.Pools.Count; i++)
        {
            var p = baseSnap.Pools[i];
            updatedPools.Add(i == 0
                ? p with { FiveHourEstimatedDepletion = TimeSpan.FromMinutes(42) }
                : p);
        }

        var updatedAccounts = new List<AgyAccountQuota>();
        foreach (var acct in baseSnap.Accounts)
        {
            var alias = acct.Index == 1 ? "Alt" : "Main";
            var pools = acct.IsActive ? updatedPools : acct.Pools;
            updatedAccounts.Add(acct with
            {
                AccountKey = $"acct-{acct.Index}",
                Alias = alias,
                Pools = pools,
            });
        }

        return baseSnap with
        {
            Pools = updatedPools,
            Accounts = updatedAccounts,
            FiveHourEstimatedDepletion = TimeSpan.FromMinutes(42),
            RunningTasks =
            [
                new AgyRunningTaskInfo("task-1", "thinking", TimeSpan.FromSeconds(84), "G4 Neon"),
                new AgyRunningTaskInfo("task-2", "tool", TimeSpan.FromSeconds(18), "Opus"),
            ],
        };
    }

    private static BitmapSource CreateSyntheticBitmapSource(int w, int h)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var grad = new LinearGradientBrush(
                Color.FromRgb(0x25, 0x63, 0xEB),
                Color.FromRgb(0xA8, 0x55, 0xF7),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRoundedRectangle(grad, null, new Rect(0, 0, w, h), 14, 14);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)), null, new Point(w / 2.0, h / 2.0), w * 0.24, h * 0.24);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF)), null, new Point(w / 2.0, h / 2.0), w * 0.08, h * 0.08);
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static (bool Ok, string Info) RenderPng(
        FrameworkElement element,
        IslandWindow win,
        string outputPath,
        double canvasW,
        double canvasH,
        int cropW,
        int cropH,
        double scale,
        bool darkDesktopBackdrop,
        bool refreshProgress,
        bool alignTop)
    {
        ForceLayout(element, canvasW, canvasH);
        if (refreshProgress)
        {
            win.RefreshProgressForTest();
            element.UpdateLayout();
        }

        var fullPxW = Math.Max(1, (int)Math.Ceiling(canvasW * scale));
        var fullPxH = Math.Max(1, (int)Math.Ceiling(canvasH * scale));
        var elemRtb = new RenderTargetBitmap(fullPxW, fullPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        elemRtb.Render(element);
        elemRtb.Freeze();

        var outPxW = Math.Max(1, (int)Math.Ceiling(cropW * scale));
        var outPxH = Math.Max(1, (int)Math.Ceiling(cropH * scale));
        var srcX = (canvasW - cropW) / 2.0;
        var srcY = alignTop ? -10.0 : (canvasH - cropH) / 2.0;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            Brush bg = darkDesktopBackdrop
                ? new LinearGradientBrush(Color.FromRgb(0x14, 0x16, 0x1A), Color.FromRgb(0x1E, 0x22, 0x29), new Point(0, 0), new Point(1, 1))
                : new LinearGradientBrush(Color.FromRgb(0xF6, 0xF4, 0xEC), Color.FromRgb(0xEB, 0xE7, 0xDC), new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, cropW, cropH));
            dc.DrawImage(elemRtb, new Rect(-srcX, -srcY, canvasW, canvasH));
        }

        var outRtb = new RenderTargetBitmap(outPxW, outPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        outRtb.Render(dv);

        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(outRtb));
        using (var fs = File.Create(outputPath))
            enc.Save(fs);

        var bytes = new FileInfo(outputPath).Length;
        var ok = bytes > 2048;
        var info = $"{outPxW}x{outPxH}, {bytes}B";
        Console.WriteLine($"  [V2-SHOT] {Path.GetFileName(outputPath)} ({info})");
        return (ok, info);
    }

    private static (bool Ok, string Info) RenderControlToPng(
        FrameworkElement element,
        string outputPath,
        double width,
        double height,
        double pad,
        double scale)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();

        var totalW = width + (pad * 2);
        var totalH = height + (pad * 2);
        var pxW = Math.Max(1, (int)Math.Ceiling(totalW * scale));
        var pxH = Math.Max(1, (int)Math.Ceiling(totalH * scale));

        var elemRtb = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(width * scale)),
            Math.Max(1, (int)Math.Ceiling(height * scale)),
            96.0 * scale,
            96.0 * scale,
            PixelFormats.Pbgra32);
        elemRtb.Render(element);
        elemRtb.Freeze();

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(Color.FromRgb(0xF6, 0xF4, 0xEC), Color.FromRgb(0xE9, 0xE5, 0xDA), new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, totalW, totalH));
            dc.DrawImage(elemRtb, new Rect(pad, pad, width, height));
        }

        var outRtb = new RenderTargetBitmap(pxW, pxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        outRtb.Render(dv);

        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(outRtb));
        using (var fs = File.Create(outputPath))
            enc.Save(fs);

        var bytes = new FileInfo(outputPath).Length;
        var ok = bytes > 4096;
        var info = $"{pxW}x{pxH}, {bytes}B";
        Console.WriteLine($"  [V2-SHOT] {Path.GetFileName(outputPath)} ({info})");
        return (ok, info);
    }
}
