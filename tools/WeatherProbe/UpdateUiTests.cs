using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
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

internal static class UpdateUiTests
{
    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== Shima 发现更新动画与设置/托盘 UI（UpdateUiTests）STA 自检 ===");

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

        RunCase("EN「Update Available」与 ZH「发现更新」原创手写路径包围盒非空、居中且不裁切", () =>
        {
            var enBounds = ShimaUpdateView.GetEnBoundsForTest();
            var zhBounds = ShimaUpdateView.GetZhBoundsForTest();
            var enStrokes = ShimaUpdateView.GetEnStrokeCountForTest();
            var zhStrokes = ShimaUpdateView.GetZhStrokeCountForTest();

            static bool CheckCalligraphyBounds(Rect bounds, double minW)
            {
                var nonEmpty = !bounds.IsEmpty
                    && bounds.Width >= minW
                    && bounds.Width <= ShimaUpdateView.TargetPillWidth - 48.0
                    && bounds.Height >= 22.0
                    && bounds.Height <= 42.0;
                var insideWithRoomForSubtitle = bounds.Left >= 24.0
                    && bounds.Right <= ShimaUpdateView.TargetPillWidth - 24.0
                    && bounds.Top >= 4.0
                    && bounds.Bottom <= 46.5;
                var cx = (bounds.Left + bounds.Right) * 0.5;
                var centeredX = Math.Abs(cx - (ShimaUpdateView.TargetPillWidth * 0.5)) < 2.0;
                return nonEmpty && insideWithRoomForSubtitle && centeredX;
            }

            var enOk = enStrokes >= 6 && CheckCalligraphyBounds(enBounds, 170.0);
            var zhOk = zhStrokes == 33 && CheckCalligraphyBounds(zhBounds, 130.0);
            var w1Bounds = ShimaUpdateView.GetWelcomeVersionBoundsForTest("v1.1.1");
            var w2Bounds = ShimaUpdateView.GetWelcomeVersionBoundsForTest("v2.10.4");
            var w1Strokes = ShimaUpdateView.GetWelcomeVersionStrokeCountForTest("v1.1.1");
            var w1Ok = w1Strokes >= 10 && CheckCalligraphyBounds(w1Bounds, 160.0);
            var w2Ok = CheckCalligraphyBounds(w2Bounds, 160.0);
            var ok = enOk && zhOk && w1Ok && w2Ok;
            return (ok, $"en=({enOk},{enStrokes} strokes,{enBounds.Width:F1}x{enBounds.Height:F1}), zh=({zhOk},{zhStrokes} strokes,{zhBounds.Width:F1}x{zhBounds.Height:F1}), welcomeV1=({w1Ok},{w1Strokes} strokes,{w1Bounds.Width:F1}x{w1Bounds.Height:F1}), welcomeV2=({w2Ok},{w2Bounds.Width:F1}x{w2Bounds.Height:F1})");
        });

        RunCase("ShimaUpdateView 时序、描边递增、Completed 仅触发一次与 0% CPU 摘除", () =>
        {
            var view = new ShimaUpdateView { DisplayLanguage = UiLanguage.En, VersionTag = "v1.1.0" };
            var cbCount = 0;
            var evCount = 0;
            view.Completed += () => evCount++;

            var initOk = !view.IsRunning && !view.IsRenderHookedForTest && view.CurrentPhaseForTest == "Idle" && view.StrokeProgressForTest == 0.0;

            view.Start(() => cbCount++);
            var startedOk = view.IsRunning && view.IsRenderHookedForTest;

            view.StepToTimeForTest(0.15);
            var bloomOk = view.CurrentPhaseForTest == "Bloom" && view.StrokeProgressForTest == 0.0;

            view.StepToTimeForTest(1.10);
            var midProg = view.StrokeProgressForTest;
            var drawOk = view.CurrentPhaseForTest == "Draw" && midProg is > 0.15 and < 0.90;

            view.StepToTimeForTest(2.40);
            var dwellOk = view.CurrentPhaseForTest == "Dwell" && Math.Abs(view.StrokeProgressForTest - 1.0) < 1e-9;

            view.StepToTimeForTest(3.35);
            var exitOk = view.CurrentPhaseForTest == "Exit" && cbCount == 0 && evCount == 0;

            view.StepToTimeForTest(ShimaUpdateView.TotalDurationSeconds + 0.05);
            var doneOk = !view.IsRunning
                && !view.IsRenderHookedForTest
                && view.CurrentPhaseForTest == "Done"
                && cbCount == 1
                && evCount == 1;

            // 额外步进不得重复触发
            view.StepToTimeForTest(ShimaUpdateView.TotalDurationSeconds + 0.8);
            var noDoubleOk = cbCount == 1 && evCount == 1 && !view.IsRenderHookedForTest;

            // 中途 Stop() 立即摘除帧回调且不触发回调
            var stoppedCb = 0;
            view.Start(() => stoppedCb++);
            var rehookOk = view.IsRenderHookedForTest && view.IsRunning;
            view.StepToTimeForTest(1.0);
            view.Stop();
            var stopUnhookOk = !view.IsRenderHookedForTest && !view.IsRunning && stoppedCb == 0 && view.CurrentPhaseForTest == "Idle";

            var ok = initOk && startedOk && bloomOk && drawOk && dwellOk && exitOk && doneOk && noDoubleOk && rehookOk && stopUnhookOk;
            return (ok, $"init={initOk}, start={startedOk}, bloom={bloomOk}, draw=({drawOk},{midProg:F2}), dwell={dwellOk}, exit={exitOk}, done={doneOk}, noDouble={noDoubleOk}, stop={stopUnhookOk}");
        });

        RunCase("2x DPI 离屏渲染：EN 暗面、ZH 暗面与 ZH 浅面手写像素递增且完播全透明", () =>
        {
            static (int NonZeroPixels, double AvgLuma) RenderView(ShimaUpdateView view, double t)
            {
                view.StepToTimeForTest(t);
                return MeasureRenderedViewPixels(view);
            }

            var enDark = new ShimaUpdateView { DisplayLanguage = UiLanguage.En, IsLightSurface = false, VersionTag = "v1.1.0" };
            var (enMid, _) = RenderView(enDark, 1.10);
            var (enFull, enDarkLuma) = RenderView(enDark, 2.35);
            var (enDone, _) = RenderView(enDark, 3.65);

            var zhDark = new ShimaUpdateView { DisplayLanguage = UiLanguage.Zh, IsLightSurface = false, VersionTag = "v1.1.0" };
            var (zhMid, _) = RenderView(zhDark, 1.10);
            var (zhFull, zhDarkLuma) = RenderView(zhDark, 2.35);

            var zhLight = new ShimaUpdateView { DisplayLanguage = UiLanguage.Zh, IsLightSurface = true, VersionTag = "v1.1.0" };
            var (zhLightFull, zhLightLuma) = RenderView(zhLight, 2.35);

            var enOk = enMid > 200 && enFull > enMid && enDone == 0 && enDarkLuma > 180.0;
            var zhDarkOk = zhMid > 200 && zhFull > zhMid && zhDarkLuma > 180.0;
            var zhLightOk = zhLightFull > 400 && zhLightLuma < 85.0;
            var ok = enOk && zhDarkOk && zhLightOk;
            return (ok, $"en=({enMid}->{enFull},done={enDone},luma={enDarkLuma:F0}), zhD=({zhMid}->{zhFull},luma={zhDarkLuma:F0}), zhL=({zhLightFull},luma={zhLightLuma:F0})");
        });

        RunCase("IslandWindow 集成：舒展 340×72、深浅同步、点击直达关于页、完播归零 CPU", () =>
        {
            var prevLang = Loc.Current;
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SetActivityForTest(MakeClockActivity("10:15", "Sun, Dec 6"), agyRunningOverride: false);
                StepUntilSettled(win, 120);

                var aboutOpened = 0;
                var doneCount = 0;
                win.OnOpenAboutSettings = () => aboutOpened++;

                var info = MakeSampleUpdateInfo("1.1.0");
                win.PlayUpdateAvailableAnimation(info, () => doneCount++);

                var startedOk = win.IsUpdateBannerActiveForTest
                    && win.UpdateView.Visibility == Visibility.Visible
                    && win.UpdateView.IsRunning
                    && win.UpdateBannerVersionForTest == "v1.1.0"
                    && Math.Abs(win.TargetWidthForTest - ShimaUpdateView.TargetPillWidth) < 0.1;

                StepUntilSettled(win, 240);
                var bloomedOk = Math.Abs(win.CurrentWidth - ShimaUpdateView.TargetPillWidth) < 1.0
                    && Math.Abs(win.CurrentHeight - ShimaUpdateView.TargetPillHeight) < 1.0
                    && win.CompactContent.Opacity < 0.05;

                // 深浅主题切换同步
                win.SetSurfaceThemeMode(SurfaceThemeMode.Light);
                StepUntilSettled(win, 180);
                var lightSync = win.UpdateView.IsLightSurface;
                win.SetSurfaceThemeMode(SurfaceThemeMode.Dark);
                StepUntilSettled(win, 180);
                var darkSync = !win.UpdateView.IsLightSurface;

                // 点击岛体立即关闭更新动画并打开设置关于页
                var clicked = win.TriggerUpdateBannerClickForTest();
                StepUntilSettled(win, 200);
                var clickOk = clicked
                    && aboutOpened == 1
                    && doneCount == 1
                    && !win.IsUpdateBannerActiveForTest
                    && !win.UpdateView.IsRenderHookedForTest
                    && !win.IsRenderHooked
                    && win.CompactContent.Opacity > 0.95;

                // 再播一次验证自然完播回弹与 0% CPU
                var naturalDone = 0;
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                win.PlayUpdateAvailableAnimation(info, () => naturalDone++);
                var zhLangOk = win.UpdateView.DisplayLanguage == UiLanguage.Zh;
                win.UpdateView.StepToTimeForTest(ShimaUpdateView.TotalDurationSeconds + 0.05);
                FlushUi(DispatcherPriority.Background);
                StepUntilSettled(win, 240);

                var naturalOk = zhLangOk
                    && naturalDone == 1
                    && !win.IsUpdateBannerActiveForTest
                    && win.UpdateView.Visibility == Visibility.Collapsed
                    && !win.UpdateView.IsRunning
                    && !win.UpdateView.IsRenderHookedForTest
                    && !win.IsRenderHooked
                    && Math.Abs(win.CurrentHeight - 40.0) < 1.0;

                var ok = startedOk && bloomedOk && lightSync && darkSync && clickOk && naturalOk;
                return (ok, $"start={startedOk}, bloom={bloomedOk}({win.CurrentWidth:F0}x{win.CurrentHeight:F0}), sync=({lightSync},{darkSync}), click={clickOk}(about={aboutOpened}), natural={naturalOk}(hook={win.IsRenderHooked},uHook={win.UpdateView.IsRenderHookedForTest})");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
                win.Close();
            }
        });

        RunCase("不抢占 Hello 首次欢迎与 Critical 告警：自动排队并在结束后播发", () =>
        {
            var prevLang = Loc.Current;
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SetActivityForTest(MakeClockActivity("10:15", "Sun, Dec 6"), agyRunningOverride: false);
                StepUntilSettled(win, 100);

                var info = MakeSampleUpdateInfo("1.1.0");

                // 1) Hello 首次欢迎播放中：更新动画排队不覆盖
                win.PlayFirstLaunchWelcome();
                win.PlayUpdateAvailableAnimation(info);
                var queuedBehindWelcome = win.IsWelcomeActiveForTest
                    && !win.IsUpdateBannerActiveForTest
                    && win.HasPendingUpdateAnimationForTest;

                // 欢迎完播后自动弹出排队的更新动画
                win.WelcomeView.StepToTimeForTest(ShimaWelcomeView.TotalDurationSeconds + 0.05);
                FlushUi(DispatcherPriority.Background);
                FlushUi(DispatcherPriority.Background);
                var playedAfterWelcome = !win.IsWelcomeActiveForTest && win.IsUpdateBannerActiveForTest;

                // 2) Critical 告警到来：立即让位，绝不遮挡高危提醒
                win.SetActivityForTest(MakeCriticalActivity("Red Storm Warning", "Take shelter"), agyRunningOverride: false);
                var yieldedToCritical = !win.IsUpdateBannerActiveForTest && !win.UpdateView.IsRunning;

                // 3) Critical 期间触发更新动画：同样排队直到 Critical 解除
                win.PlayUpdateAvailableAnimation(info);
                var queuedBehindCritical = !win.IsUpdateBannerActiveForTest && win.HasPendingUpdateAnimationForTest;

                win.SetActivityForTest(MakeClockActivity("10:16", "Sun, Dec 6"), agyRunningOverride: false);
                FlushUi(DispatcherPriority.Background);
                FlushUi(DispatcherPriority.Background);
                var resumedAfterCritical = win.IsUpdateBannerActiveForTest;

                var ok = queuedBehindWelcome && playedAfterWelcome && yieldedToCritical && queuedBehindCritical && resumedAfterCritical;
                return (ok, $"qWelcome={queuedBehindWelcome}, afterWelcome={playedAfterWelcome}, yieldCrit={yieldedToCritical}, qCrit={queuedBehindCritical}, afterCrit={resumedAfterCritical}");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
                win.Close();
            }
        });

        RunCase("SettingsWindow 关于页更新卡片全状态转换、中立同步文案与双语实时刷新", () =>
        {
            var prevLang = Loc.Current;
            var cfg = new AppConfig { Language = UiLanguage.En, AutoCheckUpdates = true };
            var snapshot = UpdateSnapshot.CreateIdle("1.0.2");
            var previewCalls = 0;
            var skipCalls = 0;
            var autoCheckLast = cfg.AutoCheckUpdates;

            SettingsBridge? bridgeRef = null;
            var bridge = CreateSampleBridge(
                cfg,
                getSnapshot: () => snapshot,
                onPreview: () => previewCalls++,
                onSkip: () =>
                {
                    skipCalls++;
                    snapshot = snapshot with { IsSkipped = true };
                    bridgeRef?.NotifyUpdateSnapshotChanged(snapshot);
                },
                onAutoCheck: v => { autoCheckLast = v; cfg.AutoCheckUpdates = v; });
            bridgeRef = bridge;

            var win = new SettingsWindow(bridge);
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SelectTabForTest(5);
                FlushUi(DispatcherPriority.Loaded);

                var defaultAutoCheck = win.AutoCheckUpdatesBox.IsChecked == true;
                var neutralAgyEn = Loc.Settings.AgySyncToolButton == "Standalone Quota Sync";
                var privacyMentionsUpdate = win.AboutPrivacyPromiseText.Text.Contains("turned off above", StringComparison.OrdinalIgnoreCase)
                    && !win.AboutPrivacyPromiseText.Text.Contains("turned off below", StringComparison.OrdinalIgnoreCase)
                    && win.AboutPrivacyPromiseText.Text.Contains("zero telemetry", StringComparison.OrdinalIgnoreCase);

                // Checking -> UpToDate -> Available -> Downloading -> Verifying -> TargetNotWritable -> Error -> Skipped
                var checking = snapshot with { Status = UpdateStatus.Checking };
                win.SyncUpdateSnapshotForTest(checking);
                var checkingOk = !win.UpdateCheckButton.IsEnabled && win.UpdateNotesPanel.Visibility == Visibility.Collapsed;

                var upToDate = snapshot with { Status = UpdateStatus.UpToDate };
                win.SyncUpdateSnapshotForTest(upToDate);
                var upToDateOk = win.UpdateCheckButton.IsEnabled && win.UpdateStatusTitleText.Text.Contains("Up to date", StringComparison.Ordinal);

                var info = MakeSampleUpdateInfo("1.1.0");
                var avail = new UpdateSnapshot(UpdateStatus.Available, "1.0.2", info, 0, info.BrSize, null, null, null, DateTimeOffset.UtcNow, false);
                snapshot = avail;
                win.SyncUpdateSnapshotForTest(avail);
                var availOk = win.UpdateVersionBadge.Visibility == Visibility.Visible
                    && win.UpdateNotesPanel.Visibility == Visibility.Visible
                    && win.UpdateNotesText.Text.Contains("handwritten", StringComparison.OrdinalIgnoreCase)
                    && win.UpdateNowButton.Visibility == Visibility.Visible
                    && win.UpdateSkipButton.Visibility == Visibility.Visible;

                // 切换中文立即刷新更新说明与按钮文案
                Loc.SetLanguage(UiLanguage.Zh);
                FlushUi(DispatcherPriority.Loaded);
                var zhNotesOk = win.UpdateNotesText.Text.Contains("手写", StringComparison.Ordinal)
                    && Loc.Settings.AgySyncToolButton == "独立额度同步组件";

                // Downloading 42%
                var dl = avail with { Status = UpdateStatus.Downloading, BytesReceived = 2_800_000, TotalBytes = 6_600_000, Progress = 0.42 };
                win.SyncUpdateSnapshotForTest(dl);
                var dlOk = win.UpdateProgressPanel.Visibility == Visibility.Visible
                    && win.UpdateProgressScale.ScaleX is > 0.40 and < 0.45
                    && win.UpdateProgressText.Text.Contains("42%", StringComparison.Ordinal)
                    && win.UpdateCancelButton.Visibility == Visibility.Visible
                    && win.UpdateNowButton.Visibility == Visibility.Collapsed;

                // Verifying
                var ver = dl with { Status = UpdateStatus.Verifying, Progress = 1.0 };
                win.SyncUpdateSnapshotForTest(ver);
                var verOk = win.UpdateProgressPanel.Visibility == Visibility.Visible
                    && win.UpdateProgressText.Text.Contains("SHA-256", StringComparison.Ordinal);

                // TargetNotWritable
                var ro = avail with { Status = UpdateStatus.TargetNotWritable, ErrorCode = "target_not_writable" };
                win.SyncUpdateSnapshotForTest(ro);
                var roOk = win.UpdateFeedbackText.Visibility == Visibility.Visible
                    && win.UpdateReleasePageButton.Visibility == Visibility.Visible
                    && win.UpdateNowButton.Visibility == Visibility.Collapsed;

                // Error
                var err = avail with { Status = UpdateStatus.Error, ErrorCode = "network", ErrorDetail = "timeout" };
                win.SyncUpdateSnapshotForTest(err);
                var errOk = win.UpdateFeedbackText.Visibility == Visibility.Visible
                    && win.UpdateFeedbackText.Text.Contains("timeout", StringComparison.Ordinal);

                // Preview & Skip & AutoCheck toggle
                bridge.ApplyPreviewUpdateAnimation();
                bridge.ApplySkipCurrentUpdate();
                FlushUi(DispatcherPriority.Loaded);
                var skippedOk = skipCalls == 1 && previewCalls == 1 && win.UpdateSkipButton.Visibility == Visibility.Collapsed;

                win.AutoCheckUpdatesBox.IsChecked = false;
                var toggleOk = !autoCheckLast && !cfg.AutoCheckUpdates;

                // 点击「立即更新」后关闭设置窗口不应取消后台下载令牌
                CancellationToken capturedDownloadCt = default;
                var downloadStarted = false;
                var downloadTcs = new System.Threading.Tasks.TaskCompletionSource<UpdateSnapshot>();
                bridge.DownloadAndApplyUpdateAsync = ct =>
                {
                    capturedDownloadCt = ct;
                    downloadStarted = true;
                    return downloadTcs.Task;
                };
                win.SyncUpdateSnapshotForTest(avail);
                win.UpdateNowButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                win.Close();
                var bgDownloadOk = downloadStarted && !capturedDownloadCt.CanBeCanceled && !capturedDownloadCt.IsCancellationRequested;
                downloadTcs.TrySetResult(avail);

                var ok = defaultAutoCheck && neutralAgyEn && privacyMentionsUpdate && checkingOk && upToDateOk && availOk && zhNotesOk && dlOk && verOk && roOk && errOk && skippedOk && toggleOk && bgDownloadOk;
                return (ok, $"def={defaultAutoCheck}, agy={neutralAgyEn}, priv={privacyMentionsUpdate}, chk={checkingOk}, utd={upToDateOk}, av={availOk}, zh={zhNotesOk}, dl={dlOk}, ver={verOk}, ro={roOk}, err={errOk}, skip={skippedOk}, tog={toggleOk}, bgDl={bgDownloadOk}");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
                win.Close();
            }
        });

        RunCase("TrayMenuWindow 发现更新行按状态显隐、双语同步与点击跳转关于页", () =>
        {
            var prevLang = Loc.Current;
            var cfg = new AppConfig { Language = UiLanguage.En, ShelfEnabled = true };
            var snapshot = UpdateSnapshot.CreateIdle("1.0.2");
            var aboutClicks = 0;

            SettingsBridge? bridgeRef = null;
            var bridge = CreateSampleBridge(
                cfg,
                getSnapshot: () => snapshot,
                onOpenAbout: () => aboutClicks++);
            bridgeRef = bridge;

            var menu = new TrayMenuWindow(bridge);
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                _ = menu.PrepareForRenderTest();
                var hiddenIdle = menu.UpdateAvailableButton.Visibility == Visibility.Collapsed;

                var info = MakeSampleUpdateInfo("1.1.0");
                snapshot = new UpdateSnapshot(UpdateStatus.Available, "1.0.2", info, 0, info.BrSize, null, null, null, DateTimeOffset.UtcNow, false);
                bridge.NotifyUpdateSnapshotChanged(snapshot);
                _ = menu.PrepareForRenderTest();
                var shownEn = menu.UpdateAvailableButton.Visibility == Visibility.Visible
                    && menu.UpdateAvailableLabel.Text == "Update v1.1.0 available…";

                Loc.SetLanguage(UiLanguage.Zh);
                FlushUi(DispatcherPriority.Loaded);
                var shownZh = menu.UpdateAvailableButton.Visibility == Visibility.Visible
                    && menu.UpdateAvailableLabel.Text == "发现新版本 v1.1.0…";

                // 模拟点击更新行
                menu.UpdateAvailableButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var clickOpenedAbout = aboutClicks == 1;

                // 跳过此版本后应自动隐藏
                snapshot = snapshot with { IsSkipped = true };
                bridge.NotifyUpdateSnapshotChanged(snapshot);
                FlushUi(DispatcherPriority.Loaded);
                var hiddenSkipped = menu.UpdateAvailableButton.Visibility == Visibility.Collapsed;

                var ok = hiddenIdle && shownEn && shownZh && clickOpenedAbout && hiddenSkipped;
                return (ok, $"idle={hiddenIdle}, en={shownEn}('{menu.UpdateAvailableLabel.Text}'), zh={shownZh}, click={clickOpenedAbout}, skip={hiddenSkipped}");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
                menu.CloseMenu();
            }
        });

        RunCase("减少动画模式：EN「Update Available」/ ZH「发现更新」与版本欢迎立即呈现终态并摘除渲染回调", () =>
        {
            var prevLang = Loc.Current;
            var prevReducedMotion = MotionPreferences.ReducedMotionOverrideForTest;
            try
            {
                MotionPreferences.ReducedMotionOverrideForTest = true;
                ShimaUpdateView.ReducedMotionHoldSecondsOverrideForTest = 0.05;

                // 1) 独立 ShimaUpdateView（EN / ZH / VersionWelcome）：Start() 后立即呈现完整描边终态且不挂接渲染循环
                var enView = new ShimaUpdateView { DisplayLanguage = UiLanguage.En, IsLightSurface = false, VersionTag = "v1.2.3" };
                var enViewDone = 0;
                enView.Start(() => enViewDone++);
                var (enPx, enLuma) = MeasureRenderedViewPixels(enView);
                var enViewImmediateOk = enView.IsRunning
                    && !enView.IsRenderHookedForTest
                    && enView.CurrentPhaseForTest == "Dwell"
                    && Math.Abs(enView.StrokeProgressForTest - 1.0) < 1e-9
                    && enPx > 200
                    && enLuma > 180.0;
                var enViewTimerOk = PumpUntil(() => !enView.IsRunning && enViewDone == 1)
                    && !enView.IsRenderHookedForTest
                    && enView.CurrentPhaseForTest == "Done";

                var zhView = new ShimaUpdateView { DisplayLanguage = UiLanguage.Zh, IsLightSurface = true, VersionTag = "v1.2.3" };
                zhView.Start();
                var (zhPx, zhLuma) = MeasureRenderedViewPixels(zhView);
                var zhViewImmediateOk = !zhView.IsRenderHookedForTest
                    && Math.Abs(zhView.StrokeProgressForTest - 1.0) < 1e-9
                    && zhPx > 200
                    && zhLuma < 85.0;
                zhView.Stop();

                var verView = new ShimaUpdateView { Mode = UpdateBannerMode.VersionWelcome, IsLightSurface = false, VersionTag = "v1.2.3" };
                verView.Start();
                var (verPx, _) = MeasureRenderedViewPixels(verView);
                var verViewImmediateOk = !verView.IsRenderHookedForTest
                    && Math.Abs(verView.StrokeProgressForTest - 1.0) < 1e-9
                    && verPx > 200;
                verView.Stop();

                // 2) IslandWindow 集成：EN 更新横幅 / ZH 更新横幅 / 版本欢迎横幅立即 340×72 全不透明终态并干净摘除回调
                var win = new IslandWindow();
                try
                {
                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    win.SetActivityForTest(MakeClockActivity("10:15", "Sun, Dec 6"), agyRunningOverride: false);

                    var info = MakeSampleUpdateInfo("1.2.3");
                    var enDone = 0;
                    win.PlayUpdateAvailableAnimation(info, () => enDone++);
                    var enIslandStartOk = win.IsUpdateBannerActiveForTest
                        && win.UpdateView.Visibility == Visibility.Visible
                        && Math.Abs(win.UpdateView.Opacity - 1.0) < 1e-6
                        && Math.Abs(win.UpdateView.StrokeProgressForTest - 1.0) < 1e-9
                        && Math.Abs(win.CurrentWidth - ShimaUpdateView.TargetPillWidth) < 0.5
                        && Math.Abs(win.CurrentHeight - ShimaUpdateView.TargetPillHeight) < 0.5
                        && !win.UpdateView.IsRenderHookedForTest
                        && !win.IsRenderHooked;
                    var enIslandDoneOk = PumpUntil(() => !win.IsUpdateBannerActiveForTest && enDone == 1)
                        && win.UpdateView.Visibility == Visibility.Collapsed
                        && !win.UpdateView.IsRunning
                        && !win.UpdateView.IsRenderHookedForTest
                        && !win.IsRenderHooked
                        && win.CompactContent.Opacity > 0.99
                        && Math.Abs(win.CurrentHeight - 40.0) < 0.5;

                    // 中文「发现更新」+ 点击直达关于页（取消停留定时器且无残留钩子）
                    Loc.SetLanguage(UiLanguage.Zh, notify: false);
                    var zhDone = 0;
                    var aboutOpened = 0;
                    win.OnOpenAboutSettings = () => aboutOpened++;
                    win.PlayUpdateAvailableAnimation(info, () => zhDone++);
                    var zhIslandStartOk = win.IsUpdateBannerActiveForTest
                        && win.UpdateView.DisplayLanguage == UiLanguage.Zh
                        && Math.Abs(win.UpdateView.Opacity - 1.0) < 1e-6
                        && Math.Abs(win.UpdateView.StrokeProgressForTest - 1.0) < 1e-9
                        && !win.UpdateView.IsRenderHookedForTest
                        && !win.IsRenderHooked;
                    var zhClickedOk = win.TriggerUpdateBannerClickForTest()
                        && aboutOpened == 1
                        && zhDone == 1
                        && !win.IsUpdateBannerActiveForTest
                        && !win.UpdateView.IsRenderHookedForTest
                        && !win.IsRenderHooked
                        && win.CompactContent.Opacity > 0.99;

                    // 升级后「Welcome to v1.2.3」
                    var verDone = 0;
                    win.PlayVersionWelcomeAnimation("v1.2.3", () => verDone++);
                    var verStartOk = win.IsUpdateBannerActiveForTest
                        && win.UpdateBannerModeForTest == UpdateBannerMode.VersionWelcome
                        && Math.Abs(win.UpdateView.Opacity - 1.0) < 1e-6
                        && Math.Abs(win.UpdateView.StrokeProgressForTest - 1.0) < 1e-9
                        && !win.UpdateView.IsRenderHookedForTest
                        && !win.IsRenderHooked;
                    var verEndOk = PumpUntil(() => !win.IsUpdateBannerActiveForTest && verDone == 1)
                        && !win.UpdateView.IsRenderHookedForTest
                        && !win.IsRenderHooked;

                    var ok = enViewImmediateOk && enViewTimerOk && zhViewImmediateOk && verViewImmediateOk
                        && enIslandStartOk && enIslandDoneOk && zhIslandStartOk && zhClickedOk && verStartOk && verEndOk;
                    return (ok, $"enV=({enViewImmediateOk},{enViewTimerOk},px={enPx}), zhV=({zhViewImmediateOk},px={zhPx}), verV=({verViewImmediateOk},px={verPx}), enI=({enIslandStartOk},{enIslandDoneOk}), zhI=({zhIslandStartOk},{zhClickedOk}), ver=({verStartOk},{verEndOk})");
                }
                finally
                {
                    win.Close();
                }
            }
            finally
            {
                ShimaUpdateView.ReducedMotionHoldSecondsOverrideForTest = null;
                MotionPreferences.ReducedMotionOverrideForTest = prevReducedMotion;
                Loc.SetLanguage(prevLang, notify: false);
            }
        });

        var shotsDir = Environment.GetEnvironmentVariable("SHIMA_UPDATE_SHOTS_DIR");
        if (!string.IsNullOrWhiteSpace(shotsDir))
        {
            var shotsOk = RenderUpdateShots(shotsDir);
            if (!shotsOk) failed++;
        }

        Console.WriteLine($"  UpdateUiTests: {passed} 项通过, {failed} 项失败");
        return (passed, failed);
    }

    public static bool RenderUpdateShots(string outDir)
    {
        Console.WriteLine($"=== 导出 Update UI 2x DPI 视觉截图 -> {outDir} ===");
        return RunSta(() =>
        {
            Directory.CreateDirectory(outDir);
            var prevLang = Loc.Current;
            var allOk = true;
            var win = new IslandWindow();
            try
            {
                // 1) EN "Update Available" Dark (2x DPI)
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SnapUpdateForTest(elapsedSeconds: 2.38, lightSurface: false, language: UiLanguage.En, versionTag: "v1.1.0");
                var (ok1, info1) = RenderIslandPng(win.IslandBody, Path.Combine(outDir, "update-en-dark.png"), 560, 140, 400, 112, scale: 2.0, darkDesktopBackdrop: false);
                Console.WriteLine($"  {(ok1 ? "✓" : "✗")} update-en-dark.png ({info1})");
                allOk &= ok1;

                // 2) ZH "发现更新" Dark (2x DPI)
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                win.SnapUpdateForTest(elapsedSeconds: 2.38, lightSurface: false, language: UiLanguage.Zh, versionTag: "v1.1.0");
                var (ok2, info2) = RenderIslandPng(win.IslandBody, Path.Combine(outDir, "update-zh-dark.png"), 560, 140, 400, 112, scale: 2.0, darkDesktopBackdrop: false);
                Console.WriteLine($"  {(ok2 ? "✓" : "✗")} update-zh-dark.png ({info2})");
                allOk &= ok2;

                // 3) ZH "发现更新" Light (2x DPI, over dark desktop frame)
                win.SnapUpdateForTest(elapsedSeconds: 2.38, lightSurface: true, language: UiLanguage.Zh, versionTag: "v1.1.0");
                var (ok3, info3) = RenderIslandPng(win.IslandBody, Path.Combine(outDir, "update-zh-light.png"), 560, 140, 400, 112, scale: 2.0, darkDesktopBackdrop: true);
                Console.WriteLine($"  {(ok3 ? "✓" : "✗")} update-zh-light.png ({info3})");
                allOk &= ok3;

                // 3b) Post-update "Welcome to v1.1.1" Dark (2x DPI)
                win.SnapVersionWelcomeForTest(elapsedSeconds: 2.38, lightSurface: false, language: UiLanguage.Zh, versionTag: "v1.1.1");
                var (okW1, infoW1) = RenderIslandPng(win.IslandBody, Path.Combine(outDir, "welcome-ver-dark.png"), 560, 140, 400, 112, scale: 2.0, darkDesktopBackdrop: false);
                Console.WriteLine($"  {(okW1 ? "✓" : "✗")} welcome-ver-dark.png ({infoW1})");
                allOk &= okW1;

                // 3c) Post-update "Welcome to v1.1.1" Light (2x DPI, EN)
                win.SnapVersionWelcomeForTest(elapsedSeconds: 2.38, lightSurface: true, language: UiLanguage.En, versionTag: "v1.1.1");
                var (okW2, infoW2) = RenderIslandPng(win.IslandBody, Path.Combine(outDir, "welcome-ver-light.png"), 560, 140, 400, 112, scale: 2.0, darkDesktopBackdrop: true);
                Console.WriteLine($"  {(okW2 ? "✓" : "✗")} welcome-ver-light.png ({infoW2})");
                allOk &= okW2;

                // 4) Settings About Page with Software Update card visible (2x DPI, ZH)
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var cfg = new AppConfig { Language = UiLanguage.Zh, AutoCheckUpdates = true };
                var sampleInfo = MakeSampleUpdateInfo("1.1.0");
                var availSnap = new UpdateSnapshot(UpdateStatus.Available, "1.0.2", sampleInfo, 0, sampleInfo.BrSize, null, null, null, DateTimeOffset.UtcNow, false);
                var bridge = CreateSampleBridge(cfg, getSnapshot: () => availSnap);
                var sw = new SettingsWindow(bridge);
                try
                {
                    sw.SelectTabForTest(5);
                    FlushUi(DispatcherPriority.Loaded);
                    sw.SyncUpdateSnapshotForTest(availSnap);
                    sw.SelectTabForTest(5);
                    var (ok4, info4) = RenderWindowRootToPng(sw.RenderRoot, Path.Combine(outDir, "settings-about-update.png"), sw.Width, sw.Height, pad: 18, scale: 2.0);
                    Console.WriteLine($"  {(ok4 ? "✓" : "✗")} settings-about-update.png ({info4})");
                    allOk &= ok4;
                }
                finally
                {
                    sw.Close();
                }

                return allOk;
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
                win.Close();
            }
        });
    }

    private static UpdateInfo MakeSampleUpdateInfo(string version) => new(
        Version: version,
        Tag: $"v{version}",
        PublishedAt: new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero),
        ReleaseUrl: $"https://github.com/Miruku-H/Shima/releases/tag/v{version}",
        NotesZh: "新增零依赖自动更新、启动流体手写「发现更新」动画，以及独立额度同步组件支持。",
        NotesEn: "Added zero-dependency auto-updater, handwritten Update Available launch animation, and standalone quota sync support.",
        ExeSha256: new string('a', 64),
        ExeSize: 18_500_000,
        BrSha256: new string('b', 64),
        BrSize: 6_600_000,
        Urls: ["https://shima.miruku.tech/Shima.exe.br", "https://github.com/Miruku-H/Shima/releases/download/v1.1.0/Shima.exe"],
        IsPreview: false);

    private static SettingsBridge CreateSampleBridge(
        AppConfig cfg,
        Func<UpdateSnapshot>? getSnapshot = null,
        Action? onPreview = null,
        Action? onSkip = null,
        Action<bool>? onAutoCheck = null,
        Action? onOpenAbout = null)
    {
        return new SettingsBridge
        {
            Config = cfg,
            ToggleExpanded = () => { },
            Exit = () => { },
            SetDotMode = v => cfg.DotMode = v,
            SetPulse = v => cfg.PulseEnabled = v,
            SetAirPodsEarDetection = v => cfg.AirPodsEarDetection = v,
            SetLyrics = v => cfg.LyricsEnabled = v,
            SetLyricTranslation = v => cfg.LyricTranslation = v,
            SetLyricOffset = v => cfg.LyricOffsetMs = v,
            SetWeather = v => cfg.WeatherEnabled = v,
            SetLocation = (_, _, _) => { },
            GetAutoCheckUpdates = () => cfg.AutoCheckUpdates,
            SetAutoCheckUpdates = onAutoCheck,
            GetUpdateSnapshot = getSnapshot,
            PreviewUpdateAnimation = onPreview,
            SkipCurrentUpdate = onSkip,
            OpenAboutSettings = onOpenAbout,
            HotkeyLabel = k => k == HotkeyKind.Expand ? "Ctrl+Alt+I" : "Ctrl+Alt+D",
            SetHotkey = (_, spec) => spec,
            SubscribeHotkeyFired = _ => { },
            UnsubscribeHotkeyFired = _ => { },
            SetAutoStart = _ => true,
            AutoStartEnabled = () => true,
            SetStartMenu = _ => true,
            StartMenuRegistered = () => true,
            OpenConfigFolder = () => { },
        };
    }

    private static IslandActivity MakeClockActivity(string hhmm, string dateSub) => new()
    {
        Id = "clock:now",
        ProviderId = "clock",
        Priority = ActivityPriority.Low,
        Glyph = "",
        Title = hhmm,
        Subtitle = dateSub,
    };

    private static IslandActivity MakeCriticalActivity(string title, string sub) => new()
    {
        Id = "weather:critical",
        ProviderId = "weather",
        Priority = ActivityPriority.Critical,
        Glyph = "\uE7BA",
        Title = title,
        Subtitle = sub,
    };

    private static void StepUntilSettled(IslandWindow win, int maxFrames = 240, double dt = 0.016)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
            win.StepRenderFrameForTest(dt);
    }

    private static (bool Ok, string Info) RenderIslandPng(
        FrameworkElement element,
        string outputPath,
        double canvasW,
        double canvasH,
        int cropW,
        int cropH,
        double scale,
        bool darkDesktopBackdrop)
    {
        element.Measure(new Size(canvasW, canvasH));
        element.Arrange(new Rect(0, 0, canvasW, canvasH));
        element.UpdateLayout();

        var fullPxW = Math.Max(1, (int)Math.Ceiling(canvasW * scale));
        var fullPxH = Math.Max(1, (int)Math.Ceiling(canvasH * scale));
        var elemRtb = new RenderTargetBitmap(fullPxW, fullPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        elemRtb.Render(element);
        elemRtb.Freeze();

        var outPxW = Math.Max(1, (int)Math.Ceiling(cropW * scale));
        var outPxH = Math.Max(1, (int)Math.Ceiling(cropH * scale));
        var srcX = (canvasW - cropW) / 2.0;
        var srcY = (canvasH - cropH) / 2.0;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = darkDesktopBackdrop
                ? new LinearGradientBrush(Color.FromRgb(0x16, 0x18, 0x1D), Color.FromRgb(0x10, 0x12, 0x17), new Point(0, 0), new Point(1, 1))
                : new LinearGradientBrush(Color.FromRgb(0xF6, 0xF4, 0xEC), Color.FromRgb(0xEB, 0xE7, 0xDC), new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, cropW, cropH));
            dc.DrawImage(elemRtb, new Rect(-srcX, -srcY, canvasW, canvasH));
        }

        var outRtb = new RenderTargetBitmap(outPxW, outPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        outRtb.Render(dv);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(outRtb));
        using (var fs = File.Create(outputPath))
            encoder.Save(fs);

        var bytes = new FileInfo(outputPath).Length;
        return (bytes > 2048, $"{outPxW}x{outPxH}, {bytes}B");
    }

    private static (bool Ok, string Info) RenderWindowRootToPng(
        FrameworkElement element,
        string outputPath,
        double elemW,
        double elemH,
        double pad,
        double scale)
    {
        element.Measure(new Size(elemW, elemH));
        element.Arrange(new Rect(0, 0, elemW, elemH));
        element.UpdateLayout();

        var elemPxW = Math.Max(1, (int)Math.Ceiling(elemW * scale));
        var elemPxH = Math.Max(1, (int)Math.Ceiling(elemH * scale));
        var elemRtb = new RenderTargetBitmap(elemPxW, elemPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        elemRtb.Render(element);
        elemRtb.Freeze();

        var outW = elemW + (pad * 2);
        var outH = elemH + (pad * 2);
        var outPxW = Math.Max(1, (int)Math.Ceiling(outW * scale));
        var outPxH = Math.Max(1, (int)Math.Ceiling(outH * scale));

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(Color.FromRgb(0x28, 0x30, 0x42), Color.FromRgb(0x18, 0x1D, 0x2A), new Point(0, 0), new Point(1, 1));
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
        return (bytes > 4096, $"{outPxW}x{outPxH}, {bytes}B");
    }

    private static (int NonZeroPixels, double AvgLuma) MeasureRenderedViewPixels(ShimaUpdateView view)
    {
        view.Measure(new Size(ShimaUpdateView.TargetPillWidth, ShimaUpdateView.TargetPillHeight));
        view.Arrange(new Rect(0, 0, ShimaUpdateView.TargetPillWidth, ShimaUpdateView.TargetPillHeight));
        view.UpdateLayout();

        const double scale = 2.0;
        var pxW = (int)Math.Ceiling(ShimaUpdateView.TargetPillWidth * scale);
        var pxH = (int)Math.Ceiling(ShimaUpdateView.TargetPillHeight * scale);
        var rtb = new RenderTargetBitmap(pxW, pxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        rtb.Render(view);

        var stride = pxW * 4;
        var buf = new byte[pxH * stride];
        rtb.CopyPixels(buf, stride, 0);

        var nonZero = 0;
        var lumaSum = 0.0;
        for (var i = 0; i < buf.Length; i += 4)
        {
            var a = buf[i + 3];
            if (a > 140)
            {
                nonZero++;
                var b = buf[i];
                var g = buf[i + 1];
                var r = buf[i + 2];
                var af = a / 255.0;
                lumaSum += ((0.2126 * r) + (0.7152 * g) + (0.0722 * b)) / af;
            }
        }

        return (nonZero, nonZero > 0 ? lumaSum / nonZero : 0.0);
    }

    private static bool PumpUntil(Func<bool> condition, int timeoutMs = 2000)
    {
        if (condition()) return true;

        var frame = new DispatcherFrame();
        var met = false;
        var sw = Stopwatch.StartNew();
        var poll = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(10),
        };
        poll.Tick += (_, _) =>
        {
            if (condition() || sw.ElapsedMilliseconds >= timeoutMs)
            {
                met = condition();
                poll.Stop();
                frame.Continue = false;
            }
        };
        poll.Start();
        Dispatcher.PushFrame(frame);
        return met;
    }

    private static void FlushUi(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static T RunSta<T>(Func<T> action)
    {
        T? result = default;
        Exception? error = null;
        var sta = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
                }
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
}
