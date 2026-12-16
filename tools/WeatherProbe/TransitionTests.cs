using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace WeatherProbe;

/// <summary>
/// 4 大平滑 UI 过渡升级的确定性 STA 单元测试套件：
/// 1) 中转卡（Clipboard ↔ Files 切页 + ShelfStore.Changed 实时刷新 + 同值静默）
/// 2) AirPods 电量卡（三元电量条平滑弹簧 + 文案/闪电淡入淡出 + 同态静默）
/// 3) 右侧 Split 气泡连续替换（切歌横幅 + 晚到封面 + AGY 模型横幅 + 隐私三点 1↔2↔3 平滑位缩放）
/// 4) 主卡 3 处局部刷新（Weather 12h MiniChart 柱高插值 + 晚到/热替换封面独立淡入 + 底部进度/电量条滑移与节电琥珀色保留）
/// </summary>
public static class TransitionTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 平滑 UI 过渡动画确定性 STA 自检（Shelf / AirPods / Split / MainCard）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        var results = RunStaSuite();
        foreach (var (name, ok, detail) in results)
            Check(name, ok, detail);

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static List<(string Name, bool Ok, string Detail)> RunStaSuite()
    {
        var results = new List<(string Name, bool Ok, string Detail)>();

        var sta = new Thread(() =>
        {
            try
            {
                EnsureWpfApplication();

                TestShelfTransitions(results);
                TestAirPodsTransitions(results);
                TestSplitBannerAndPrivacyTransitions(results);
                TestMainCardLocalTransitions(results);
            }
            catch (Exception ex)
            {
                results.Add(("TransitionTests STA 执行无异常", false, ex.ToString()));
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(30_000))
            results.Add(("TransitionTests STA 在 30s 内完成", false, "STA 线程超时"));

        return results;
    }

    // ================= 1. Shelf Transitions =================

    private static void TestShelfTransitions(List<(string Name, bool Ok, string Detail)> results)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-transition-shelf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var fileA = Path.Combine(tmpDir, "spec.pdf");
        var fileB = Path.Combine(tmpDir, "notes.txt");
        File.WriteAllText(fileA, "pdf payload");
        File.WriteAllText(fileB, "txt payload");

        var win = new IslandWindow();
        try
        {
            using var store = new ShelfStore(tmpDir);
            store.AddText("First clip");
            store.AddText("Second clip");
            store.AddFiles([fileA]);

            win.BindShelf(store);
            win.OpenShelf(ShelfMode.Clipboard);
            LayoutIsland(win);
            StepUntilRest(win);

            var openSettled = win.IsShelfOpen
                && !win.IsShelfSwapTransitionActive
                && !win.IsRenderHooked
                && win.ShelfBody.Opacity == 1.0
                && win.ShelfSwapSnapshot.Source is null
                && win.ShelfSwapSnapshot.Visibility == Visibility.Collapsed;

            // 1a. 停留在 Clipboard 页时，给 Files 页加文件（触发 Changed 但当前页指纹未变）-> 必须静默跳过
            store.AddFiles([fileB]);
            var silentOtherTab = !win.IsShelfSwapTransitionActive
                && !win.IsRenderHooked
                && win.ShelfSwapSnapshot.Source is null
                && win.ShelfBody.Opacity == 1.0;

            // 1b. 已打开状态下切换 Clipboard -> Files：第 0 帧零重影（旧快照=1，新内容=0），中间帧严格在 (0,1)，停稳释放快照且 UnhookRender
            win.OpenShelf(ShelfMode.Files);
            var switchFrame0 = win.IsShelfSwapTransitionActive
                && win.IsRenderHooked
                && win.ShelfHeader.Text == "Files"
                && win.ShelfSwapSnapshot.Source is not null
                && win.ShelfSwapSnapshot.Visibility == Visibility.Visible
                && Math.Abs(win.ShelfSwapSnapshot.Opacity - 1.0) < 1e-6
                && win.ShelfBody.Opacity == 0.0;

            var switchMidBodyOp = -1.0;
            var switchMidSnapOp = -1.0;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 5)
                {
                    switchMidBodyOp = win.ShelfBody.Opacity;
                    switchMidSnapOp = win.ShelfSwapSnapshot.Opacity;
                }
            }

            var switchSettled = !win.IsShelfSwapTransitionActive
                && !win.IsRenderHooked
                && win.ShelfSwapSnapshot.Source is null
                && win.ShelfSwapSnapshot.Visibility == Visibility.Collapsed
                && win.ShelfBody.Opacity == 1.0
                && Math.Abs(win.ShelfSwapInShift.Y) < 1e-6;

            // 1c. Files -> Clipboard 再切回并验证实时增删条目（行高同步变化 + 快照交叉淡化）
            win.OpenShelf(ShelfMode.Clipboard);
            StepUntilRest(win);

            var heightBeforeGrow = win.ShelfTargetHeight;
            store.AddText("Third clip");
            store.AddText("Fourth clip");
            store.AddText("Fifth clip");
            var liveAddFrame0 = win.IsShelfSwapTransitionActive
                && win.IsRenderHooked
                && win.ShelfTargetHeight > heightBeforeGrow + 1.0
                && win.ShelfSwapSnapshot.Source is not null
                && win.ShelfSwapSnapshot.Visibility == Visibility.Visible
                && Math.Abs(win.ShelfSwapSnapshot.Opacity - 1.0) < 1e-6
                && win.ShelfBody.Opacity == 0.0;

            var liveMidBodyOp = -1.0;
            for (var i = 0; i < 220 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 5) liveMidBodyOp = win.ShelfBody.Opacity;
            }

            var liveAddSettled = !win.IsShelfSwapTransitionActive
                && !win.IsRenderHooked
                && win.ShelfSwapSnapshot.Source is null
                && win.ShelfSwapSnapshot.Visibility == Visibility.Collapsed
                && win.ShelfBody.Opacity == 1.0;

            // 删除一条条目 -> 同样触发平滑交叉淡化与高度回落并停稳释放
            var heightBeforeDel = win.ShelfTargetHeight;
            store.Remove(store.Clipboard[0]);
            var liveDelFrame0 = win.IsShelfSwapTransitionActive
                && win.IsRenderHooked
                && win.ShelfTargetHeight < heightBeforeDel - 1.0
                && win.ShelfSwapSnapshot.Opacity == 1.0
                && win.ShelfBody.Opacity == 0.0;

            StepUntilRest(win);
            var liveDelSettled = !win.IsShelfSwapTransitionActive
                && !win.IsRenderHooked
                && win.ShelfSwapSnapshot.Source is null
                && win.ShelfBody.Opacity == 1.0;

            results.Add((
                "1. 中转卡平滑过渡：异页变更静默、Clipboard↔Files 切页与增删刷新第 0 帧零重影、中段平滑插值、停稳释放且 0 CPU",
                openSettled && silentOtherTab
                && switchFrame0 && switchMidBodyOp is > 0.0 and < 1.0 && switchMidSnapOp is >= 0.0 and < 1.0 && switchSettled
                && liveAddFrame0 && liveMidBodyOp is > 0.0 and < 1.0 && liveAddSettled
                && liveDelFrame0 && liveDelSettled,
                $"open={openSettled}, silentOther={silentOtherTab}, switch=(f0:{switchFrame0},midB:{switchMidBodyOp:F2},midS:{switchMidSnapOp:F2},set:{switchSettled}), "
                + $"liveAdd=(f0:{liveAddFrame0},mid:{liveMidBodyOp:F2},set:{liveAddSettled}), liveDel=(f0:{liveDelFrame0},set:{liveDelSettled})"));
        }
        finally
        {
            win.Close();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // ================= 2. AirPods Battery Card Transitions =================

    private static void TestAirPodsTransitions(List<(string Name, bool Ok, string Detail)> results)
    {
        var win = new IslandWindow();
        try
        {
            var initialStatus = new AirPodsStatus(
                DeviceName: "AirPods Pro",
                LeftPct: null,
                RightPct: 90,
                CasePct: 60,
                LeftCharging: false,
                RightCharging: false,
                CaseCharging: false,
                IsLidOpen: true,
                IsConnected: true,
                ModelName: "AirPods Pro");

            win.HandleAirPodsStatusUpdate(initialStatus, isInitialConnection: true);
            StepUntilRest(win);

            var initRightTarget = 90.0 * 54.0 / 100.0;
            var initOk = !win.IsRenderHooked
                && !win.IsAirPodsPodAnimating
                && win.AirPodsLeftPct.Text == "—%"
                && Math.Abs(win.AirPodsLeftPct.Opacity - 0.4) < 0.01
                && win.AirPodsLeftBar.Width == 0.0
                && win.AirPodsLeftBolt.Visibility == Visibility.Collapsed
                && Math.Abs(win.AirPodsRightBar.Width - initRightTarget) < 0.1;

            // 2a. 同状态重复更新 -> 完全静默、不挂渲染循环
            win.HandleAirPodsStatusUpdate(initialStatus with { }, isInitialConnection: false);
            var sameStatusSilent = !win.IsRenderHooked && !win.IsAirPodsPodAnimating;

            // 2b. 左耳 —% -> 85% 且开始充电（右耳/盒子不变）
            var leftAppeared = initialStatus with { LeftPct = 85, LeftCharging = true };
            var leftTargetW = 85.0 * 54.0 / 100.0;
            win.HandleAirPodsStatusUpdate(leftAppeared, isInitialConnection: false);

            var appearFrame0 = win.IsRenderHooked
                && win.IsAirPodsPodAnimating
                && win.AirPodsLeftPct.Text == "85%"
                && Math.Abs(win.AirPodsLeftBar.Width - 0.0) < 0.01       // 第 0 帧从 0 起步，未瞬跳
                && Math.Abs(win.AirPodsLeftPct.Opacity - 0.4) < 0.01     // 第 0 帧从 0.4 起步，未瞬跳 1.0
                && win.AirPodsLeftBolt.Visibility == Visibility.Visible
                && win.AirPodsLeftBolt.Opacity == 0.0                    // 充电闪电从 0 柔和浮现
                && Math.Abs(win.AirPodsRightBar.Width - initRightTarget) < 0.1
                && Math.Abs(win.AirPodsRightPct.Opacity - 1.0) < 0.01;

            var midLeftW = -1.0;
            var midLeftTextOp = -1.0;
            var midLeftBoltOp = -1.0;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 5)
                {
                    midLeftW = win.AirPodsLeftBar.Width;
                    midLeftTextOp = win.AirPodsLeftPct.Opacity;
                    midLeftBoltOp = win.AirPodsLeftBolt.Opacity;
                }
            }

            var appearSettled = !win.IsRenderHooked
                && !win.IsAirPodsPodAnimating
                && Math.Abs(win.AirPodsLeftBar.Width - leftTargetW) < 0.15
                && Math.Abs(win.AirPodsLeftPct.Opacity - 1.0) < 0.01
                && Math.Abs(win.AirPodsLeftIcon.Opacity - 1.0) < 0.01
                && win.AirPodsLeftBolt.Visibility == Visibility.Visible
                && Math.Abs(win.AirPodsLeftBolt.Opacity - 1.0) < 0.01;

            // 2c. 电量变动 85% -> 35% 且停止充电 -> 宽度从旧值平滑滑降、文案轻柔淡入、闪电先淡出再折叠
            var leftDropped = leftAppeared with { LeftPct = 35, LeftCharging = false };
            var dropTargetW = 35.0 * 54.0 / 100.0;
            win.HandleAirPodsStatusUpdate(leftDropped, isInitialConnection: false);

            var dropFrame0 = win.IsRenderHooked
                && win.IsAirPodsPodAnimating
                && win.AirPodsLeftPct.Text == "35%"
                && Math.Abs(win.AirPodsLeftBar.Width - leftTargetW) < 0.2
                && win.AirPodsLeftPct.Opacity < 0.5
                && win.AirPodsLeftBolt.Visibility == Visibility.Visible
                && win.AirPodsLeftBolt.Opacity > 0.95;

            var midDropW = -1.0;
            var midDropTextOp = -1.0;
            var midDropBoltOp = -1.0;
            var midDropBoltVisible = false;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 5)
                {
                    midDropW = win.AirPodsLeftBar.Width;
                    midDropTextOp = win.AirPodsLeftPct.Opacity;
                    midDropBoltOp = win.AirPodsLeftBolt.Opacity;
                    midDropBoltVisible = win.AirPodsLeftBolt.Visibility == Visibility.Visible;
                }
            }

            var dropSettled = !win.IsRenderHooked
                && !win.IsAirPodsPodAnimating
                && Math.Abs(win.AirPodsLeftBar.Width - dropTargetW) < 0.15
                && Math.Abs(win.AirPodsLeftPct.Opacity - 1.0) < 0.01
                && win.AirPodsLeftBolt.Visibility == Visibility.Collapsed
                && win.AirPodsLeftBolt.Opacity == 0.0;

            results.Add((
                "2. AirPods 电量卡平滑过渡：同态静默、—%→85%+充电与 85%→35% 停充进度条/文案/闪电均无跳变且停稳 0 CPU",
                initOk && sameStatusSilent
                && appearFrame0 && midLeftW > 0.5 && midLeftW < leftTargetW - 0.5
                && midLeftTextOp is > 0.41 and < 0.99 && midLeftBoltOp is > 0.05 and < 0.99 && appearSettled
                && dropFrame0 && midDropW > dropTargetW + 0.5 && midDropW < leftTargetW - 0.5
                && midDropTextOp is > 0.36 and < 0.99 && midDropBoltVisible && midDropBoltOp is > 0.01 and < 0.95 && dropSettled,
                $"init={initOk}, silent={sameStatusSilent}, appear=(f0:{appearFrame0},w:{midLeftW:F1}/{leftTargetW:F1},tx:{midLeftTextOp:F2},bt:{midLeftBoltOp:F2},set:{appearSettled}), "
                + $"drop=(f0:{dropFrame0},w:{midDropW:F1}/{dropTargetW:F1},tx:{midDropTextOp:F2},bt:{midDropBoltOp:F2}/{midDropBoltVisible},set:{dropSettled})"));
        }
        finally
        {
            win.Close();
        }
    }

    // ================= 3. Right-side Split Pill Consecutive Swaps & Privacy Dots =================

    private static void TestSplitBannerAndPrivacyTransitions(List<(string Name, bool Ok, string Detail)> results)
    {
        var win = new IslandWindow();
        try
        {
            var clockAct = new IslandActivity
            {
                Id = "clock:now",
                ProviderId = "clock",
                Priority = ActivityPriority.Low,
                Glyph = "\uE823",
                Title = "12:00",
                Subtitle = "Mon",
                WantsMainSlot = true,
            };
            win.SetActivityForTest(clockAct, agyRunningOverride: false);
            LayoutIsland(win);
            StepUntilRest(win);

            // ---- 3a. Media Banner 连续切歌交叉淡化 + 晚到异步封面独立柔淡入 ----
            win.NotifyMediaTrackChangedForTest(new MediaTrackBannerInfo("晴天", "周杰伦", null, null));
            StepUntilRest(win);
            var mediaInitOk = win.IsMediaBannerActive
                && !win.IsMediaBannerSwapActive
                && !win.IsRenderHooked
                && win.MediaSplitBannerSwapSnapshot.Source is null;

            // 同歌名重复通知 -> 静默不拍快照、不挂渲染循环
            win.NotifyMediaTrackChangedForTest(new MediaTrackBannerInfo("晴天", "周杰伦", null, null));
            var mediaSameSilent = !win.IsMediaBannerSwapActive
                && !win.IsRenderHooked
                && win.MediaSplitBannerSwapSnapshot.Source is null;

            // 连续切换新歌 "反方向的钟" -> 第 0 帧旧快照=1、新面板=0，中段同步 _splitWidth 平滑过渡，停稳释放且 0 CPU
            var mediaWBefore = win.CurrentSplitWidth;
            win.NotifyMediaTrackChangedForTest(new MediaTrackBannerInfo("反方向的钟", "周杰伦", null, null));
            var mediaSwapFrame0 = win.IsMediaBannerSwapActive
                && win.IsRenderHooked
                && win.MediaBannerText == "反方向的钟"
                && win.MediaSplitBannerSwapSnapshot.Source is not null
                && win.MediaSplitBannerSwapSnapshot.Visibility == Visibility.Visible
                && Math.Abs(win.MediaSplitBannerSwapSnapshot.Opacity - 1.0) < 1e-6
                && win.MediaSplitBannerPanel.Opacity == 0.0;

            var mediaMidPanelOp = -1.0;
            var mediaMidSnapOp = -1.0;
            var mediaMidSplitW = -1.0;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 4)
                {
                    mediaMidPanelOp = win.MediaSplitBannerPanel.Opacity;
                    mediaMidSnapOp = win.MediaSplitBannerSwapSnapshot.Opacity;
                    mediaMidSplitW = win.CurrentSplitWidth;
                }
            }

            var mediaSwapSettled = !win.IsMediaBannerSwapActive
                && !win.IsRenderHooked
                && win.MediaSplitBannerSwapSnapshot.Source is null
                && win.MediaSplitBannerSwapSnapshot.Visibility == Visibility.Collapsed
                && win.MediaSplitBannerPanel.Opacity == 1.0
                && Math.Abs(win.CurrentSplitWidth - win.MediaBannerBubbleWidth) < 0.5;

            // 晚到异步封面 -> 封面独立淡入（不重触发整条文字快照交换）
            var cover1 = CreateSyntheticBitmap(Color.FromRgb(0x3B, 0x82, 0xF6));
            win.NotifyMediaTrackArtworkUpdatedForTest(new MediaTrackBannerInfo("反方向的钟", "周杰伦", cover1, null));
            var bannerArtFrame0 = win.IsMediaBannerArtFadeActive
                && !win.IsMediaBannerSwapActive
                && win.IsRenderHooked
                && win.MediaSplitBannerArt.Visibility == Visibility.Visible
                && win.MediaSplitBannerArt.Opacity == 0.0
                && win.MediaSplitBannerGlyph.Visibility == Visibility.Visible
                && Math.Abs(win.MediaSplitBannerGlyph.Opacity - 1.0) < 1e-6;

            var bannerArtMidOp = -1.0;
            for (var i = 0; i < 160 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 4) bannerArtMidOp = win.MediaSplitBannerArt.Opacity;
            }
            var bannerArtSettled = !win.IsMediaBannerArtFadeActive
                && !win.IsRenderHooked
                && Math.Abs(win.MediaSplitBannerArt.Opacity - 1.0) < 1e-6
                && win.MediaSplitBannerGlyph.Visibility == Visibility.Collapsed;

            // 相同封面重复到达 -> 静默
            win.NotifyMediaTrackArtworkUpdatedForTest(new MediaTrackBannerInfo("反方向的钟", "周杰伦", cover1, null));
            var bannerArtSameSilent = !win.IsMediaBannerArtFadeActive && !win.IsRenderHooked;

            win.ExpireMediaBannerForTest();
            StepUntilRest(win);

            results.Add((
                "3a. Media Split 横幅连续切歌交叉淡化 + 晚到异步封面独立淡入 + 同值静默与 0 CPU 停稳",
                mediaInitOk && mediaSameSilent
                && mediaSwapFrame0 && mediaMidPanelOp is > 0.0 and < 1.0 && mediaMidSnapOp is >= 0.0 and < 1.0
                && mediaMidSplitW > mediaWBefore && mediaMidSplitW < win.MediaBannerBubbleWidth && mediaSwapSettled
                && bannerArtFrame0 && bannerArtMidOp is > 0.05 and < 0.99 && bannerArtSettled && bannerArtSameSilent,
                $"init={mediaInitOk}, silent={mediaSameSilent}, swap=(f0:{mediaSwapFrame0},midP:{mediaMidPanelOp:F2},midS:{mediaMidSnapOp:F2},w:{mediaWBefore:F1}->{mediaMidSplitW:F1}->{win.MediaBannerBubbleWidth:F1},set:{mediaSwapSettled}), "
                + $"art=(f0:{bannerArtFrame0},mid:{bannerArtMidOp:F2},set:{bannerArtSettled},sameSilent:{bannerArtSameSilent})"));

            // ---- 3b. AGY Model Banner 连续替换交叉淡化 ----
            var baseDemo = AgyQuotaProvider.CreateDemoSnapshot(1_795_760_000_000L);
            var convGem = new AgyRunningConversation("tr-1", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "generating");
            var convOpus = new AgyRunningConversation("tr-2", "Claude Opus 5.5 (High)", "Opus 5.5 · High", "3p", "generating");

            win.ApplyAgySnapshotForBannerTest(baseDemo with { Running = [convGem] }, isRunning: true);
            StepUntilRest(win);

            // 同模型同池重复触发 -> 静默
            win.TriggerAgyBannerForTest("Gemini 4 Neon (XHigh)", "gemini");
            var agySameSilent = !win.IsAgyBannerSwapActive
                && !win.IsRenderHooked
                && win.AgySplitBannerSwapSnapshot.Source is null;

            // 横幅可见期间新模型接入 -> 第 0 帧零重影，中段同步平滑，停稳释放且 0 CPU
            win.ApplyAgySnapshotForBannerTest(baseDemo with { Running = [convGem, convOpus] }, isRunning: true);
            var agySwapFrame0 = win.IsAgyBannerSwapActive
                && win.IsRenderHooked
                && win.AgyBannerText == "Claude Opus 5.5 (High)"
                && win.AgySplitBannerSwapSnapshot.Source is not null
                && win.AgySplitBannerSwapSnapshot.Visibility == Visibility.Visible
                && Math.Abs(win.AgySplitBannerSwapSnapshot.Opacity - 1.0) < 1e-6
                && win.AgySplitBannerPanel.Opacity == 0.0;

            var agyMidPanelOp = -1.0;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 4) agyMidPanelOp = win.AgySplitBannerPanel.Opacity;
            }

            var agySwapSettled = !win.IsAgyBannerSwapActive
                && !win.IsRenderHooked
                && win.AgySplitBannerSwapSnapshot.Source is null
                && win.AgySplitBannerSwapSnapshot.Visibility == Visibility.Collapsed
                && win.AgySplitBannerPanel.Opacity == 1.0
                && Math.Abs(win.CurrentSplitWidth - win.AgyBannerBubbleWidth) < 0.5;

            win.ApplyAgySnapshotForBannerTest(baseDemo with { Running = [] }, isRunning: false);
            StepUntilRest(win);

            results.Add((
                "3b. AGY Split 模型横幅连续替换交叉淡化：同值静默、第 0 帧零重影、中段平滑过渡、停稳释放且 0 CPU",
                agySameSilent && agySwapFrame0 && agyMidPanelOp is > 0.0 and < 1.0 && agySwapSettled,
                $"sameSilent={agySameSilent}, f0={agySwapFrame0}, midOp={agyMidPanelOp:F2}, settled={agySwapSettled}, hooked={win.IsRenderHooked}"));

            // ---- 3c. Privacy Indicator 1 ↔ 2 ↔ 3 平滑增减缩放 + 位移 + _splitWidth 逐帧同步 ----
            var p1 = new PrivacyStatus(CameraActive: true, MicrophoneActive: false, LocationActive: false);
            var p2 = new PrivacyStatus(CameraActive: true, MicrophoneActive: true, LocationActive: false);
            var p3 = new PrivacyStatus(CameraActive: true, MicrophoneActive: true, LocationActive: true);
            var pMidOnly = new PrivacyStatus(CameraActive: false, MicrophoneActive: true, LocationActive: false);

            win.SetPrivacyDemoOverride(p1);
            StepUntilRest(win);
            var priv1Ok = !win.IsRenderHooked
                && !win.IsPrivacyDotAnimating
                && Math.Abs(win.CurrentSplitWidth - 32.0) < 0.5
                && win.PrivacyCamDot.Visibility == Visibility.Visible
                && Math.Abs(win.PrivacyCamDot.Opacity - 1.0) < 0.01
                && Math.Abs(win.PrivacyCamShift.X) < 0.05
                && win.PrivacyMicDot.Visibility == Visibility.Collapsed;

            // 同状态重复设置 -> 静默
            win.SetPrivacyDemoOverride(p1);
            var privSameSilent = !win.IsRenderHooked && !win.IsPrivacyDotAnimating;

            // 1 -> 2 (Cam -> Cam + Mic): 第 0 帧 Mic Opacity=0 缩放起步、Cam 仍在 X=0 未瞬跳；中段同步 _splitWidth (32->48)
            win.SetPrivacyDemoOverride(p2);
            var p12Frame0 = win.IsRenderHooked
                && win.IsPrivacyDotAnimating
                && win.PrivacyMicDot.Visibility == Visibility.Visible
                && win.PrivacyMicDot.Opacity == 0.0
                && win.PrivacyMicScale.ScaleX < 0.4
                && Math.Abs(win.PrivacyCamShift.X) < 0.05;

            var p12MidMicOp = -1.0;
            var p12MidCamX = 0.0;
            var p12MidSplitW = 0.0;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 4)
                {
                    p12MidMicOp = win.PrivacyMicDot.Opacity;
                    p12MidCamX = win.PrivacyCamShift.X;
                    p12MidSplitW = win.CurrentSplitWidth;
                }
            }

            var p12Settled = !win.IsRenderHooked
                && !win.IsPrivacyDotAnimating
                && Math.Abs(win.CurrentSplitWidth - 48.0) < 0.5
                && Math.Abs(win.PrivacyCamShift.X - (-8.0)) < 0.15
                && Math.Abs(win.PrivacyMicShift.X - 8.0) < 0.15
                && Math.Abs(win.PrivacyMicDot.Opacity - 1.0) < 0.01
                && Math.Abs(win.PrivacyMicScale.ScaleX - 1.0) < 0.01;

            // 2 -> 3 (Cam + Mic + Loc): 平滑扩至 64px、三点落位 -16 / 0 / +16
            win.SetPrivacyDemoOverride(p3);
            StepUntilRest(win);
            var p23Settled = !win.IsRenderHooked
                && Math.Abs(win.CurrentSplitWidth - 64.0) < 0.5
                && Math.Abs(win.PrivacyCamShift.X - (-16.0)) < 0.15
                && Math.Abs(win.PrivacyMicShift.X - 0.0) < 0.15
                && Math.Abs(win.PrivacyLocShift.X - 16.0) < 0.15
                && win.PrivacyLocDot.Visibility == Visibility.Visible;

            // 3 -> 1 (仅保留 Mic): 第 0 帧 Cam/Loc 仍可见淡出（不瞬间消失），全程不探出收缩中的气泡，停稳折叠且 0 CPU
            win.SetPrivacyDemoOverride(pMidOnly);
            var p31Frame0 = win.IsRenderHooked
                && win.IsPrivacyDotAnimating
                && win.PrivacyCamDot.Visibility == Visibility.Visible
                && win.PrivacyCamDot.Opacity > 0.95
                && win.PrivacyLocDot.Visibility == Visibility.Visible
                && win.PrivacyLocDot.Opacity > 0.95;

            var p31MidCamOp = -1.0;
            var p31NeverOverflowed = true;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 4) p31MidCamOp = win.PrivacyCamDot.Opacity;
                var maxAllowed = Math.Max(0.0, ((win.CurrentSplitWidth - 9.0) / 2.0) - 2.5);
                if (win.PrivacyCamDot.Visibility == Visibility.Visible && Math.Abs(win.PrivacyCamShift.X) > maxAllowed + 0.2)
                    p31NeverOverflowed = false;
                if (win.PrivacyLocDot.Visibility == Visibility.Visible && Math.Abs(win.PrivacyLocShift.X) > maxAllowed + 0.2)
                    p31NeverOverflowed = false;
            }

            var p31Settled = !win.IsRenderHooked
                && !win.IsPrivacyDotAnimating
                && Math.Abs(win.CurrentSplitWidth - 32.0) < 0.5
                && win.PrivacyCamDot.Visibility == Visibility.Collapsed
                && win.PrivacyLocDot.Visibility == Visibility.Collapsed
                && win.PrivacyMicDot.Visibility == Visibility.Visible
                && Math.Abs(win.PrivacyMicShift.X) < 0.15;

            win.SetPrivacyDemoOverride(default(PrivacyStatus));
            StepUntilRest(win);

            results.Add((
                "3c. 隐私指示器 1↔2↔3 传感器点平滑缩放+淡入淡出+位移动画（与 _splitWidth 32↔48↔64 同步且不越界）",
                priv1Ok && privSameSilent
                && p12Frame0 && p12MidMicOp is > 0.05 and < 0.99 && p12MidCamX is < -0.5 and > -7.8
                && p12MidSplitW is > 33.0 and < 47.5 && p12Settled
                && p23Settled
                && p31Frame0 && p31MidCamOp is > 0.01 and < 0.95 && p31NeverOverflowed && p31Settled,
                $"p1={priv1Ok}, silent={privSameSilent}, 1->2=(f0:{p12Frame0},micOp:{p12MidMicOp:F2},camX:{p12MidCamX:F2},w:{p12MidSplitW:F1},set:{p12Settled}), "
                + $"2->3={p23Settled}, 3->1=(f0:{p31Frame0},midCamOp:{p31MidCamOp:F2},inBounds:{p31NeverOverflowed},set:{p31Settled})"));
        }
        finally
        {
            win.Close();
        }
    }

    // ================= 4. Main Card 3 Local Refreshes =================

    private static void TestMainCardLocalTransitions(List<(string Name, bool Ok, string Detail)> results)
    {
        var win = new IslandWindow();
        try
        {
            // ---- 4a. Weather 12h Bar Chart (MiniChart) 平滑柱高插值 ----
            double[] barsA = [0.0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.2, 0.1, 0.0, 0.0, 0.0, 0.0];
            double[] barsB = [0.0, 0.2, 0.8, 0.9, 0.7, 0.3, 0.1, 0.0, 0.2, 0.4, 0.6, 0.1];

            var weatherA = new IslandActivity
            {
                Id = "weather:forecast",
                ProviderId = "weather",
                Priority = ActivityPriority.Normal,
                Glyph = "\uE753",
                Title = "Rain in 30m",
                Subtitle = "Next 12 hours",
                Chart = barsA,
                ChartFrom = 2,
                ChartTo = 5,
                ChartCaption = "12h rain",
                WantsMainSlot = true,
            };

            win.SnapExpandedActivityForTest(weatherA);
            LayoutIsland(win);
            var chartInitOk = !win.IsRenderHooked
                && !win.Chart.IsAnimating
                && win.Chart.BarCount == 12
                && Math.Abs(win.Chart.GetCurrentValue(2) - 0.2) < 1e-6;

            // 同标题 + 相同 12h 数据 -> 零重绘、不挂渲染循环
            var invalidationsBeforeNoop = win.Chart.VisualInvalidationsForTest;
            win.SetActivityForTest(weatherA with { Chart = [.. barsA] });
            var chartNoopOk = !win.IsRenderHooked
                && !win.Chart.IsAnimating
                && win.Chart.VisualInvalidationsForTest == invalidationsBeforeNoop;

            // 同标题 + 变化 12h 数据 -> 第 0 帧保留旧柱高（不瞬跳）、不触发整卡 _contentSwap、中段严格插值、停稳 0 CPU
            win.SetActivityForTest(weatherA with { Chart = barsB });
            var chartFrame0 = win.IsRenderHooked
                && win.Chart.IsAnimating
                && Math.Abs(win.Chart.GetCurrentValue(2) - 0.2) < 1e-6
                && Math.Abs(win.Chart.GetTargetValue(2) - 0.8) < 1e-6
                && Math.Abs(win.ContentLayers.Opacity - 1.0) < 1e-6;

            var chartMidBar2 = -1.0;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 5) chartMidBar2 = win.Chart.GetCurrentValue(2);
            }

            var chartSettled = !win.IsRenderHooked
                && !win.Chart.IsAnimating
                && Math.Abs(win.Chart.GetCurrentValue(2) - 0.8) < 1e-5
                && Math.Abs(win.Chart.GetCurrentValue(10) - 0.6) < 1e-5;

            results.Add((
                "4a. Weather 12h 柱状图（MiniChart）：同数据零重绘不挂循环、变数据平滑柱高插值不触发整卡闪切、停稳 0 CPU",
                chartInitOk && chartNoopOk && chartFrame0 && chartMidBar2 is > 0.25 and < 0.78 && chartSettled,
                $"init={chartInitOk}, noop={chartNoopOk}(inv:{invalidationsBeforeNoop}->{win.Chart.VisualInvalidationsForTest}), "
                + $"f0={chartFrame0}, midBar2={chartMidBar2:F3}, settled={chartSettled}"));

            // ---- 4b. 晚到封面 & 封面热替换独立淡入（保留 G3 圆角、不触发 _contentSwap）----
            var mediaNoArt = new IslandActivity
            {
                Id = "media:track",
                ProviderId = "media",
                Priority = ActivityPriority.Normal,
                Glyph = "\uE8D6",
                Title = "稻香",
                Subtitle = "周杰伦",
                Progress = 0.25,
                HasTransportControls = true,
                IsPlaying = true,
                WantsMainSlot = true,
            };
            win.SnapExpandedActivityForTest(mediaNoArt);
            LayoutIsland(win);
            win.RefreshProgressForTest();

            var art1 = CreateSyntheticBitmap(Color.FromRgb(0x22, 0xC5, 0x5E));
            var art2 = CreateSyntheticBitmap(Color.FromRgb(0xF9, 0x73, 0x16));

            // null -> art1 晚到封面
            win.SetActivityForTest(mediaNoArt with { Artwork = art1 });
            var artAppearFrame0 = win.IsArtworkFadeActive
                && win.IsRenderHooked
                && Math.Abs(win.ContentLayers.Opacity - 1.0) < 1e-6    // 未触发整卡 _contentSwap，文字绝不二次闪烁
                && win.TransitionLayer.Visibility == Visibility.Collapsed
                && win.CompactArtwork.Opacity == 0.0
                && win.ExpandedArtwork.Opacity == 0.0
                && win.CompactArt.Clip is not null
                && win.ExpandedArt.Clip is not null;

            var artMidCompact = -1.0;
            var artMidExpanded = -1.0;
            for (var i = 0; i < 160 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 4)
                {
                    artMidCompact = win.CompactArtwork.Opacity;
                    artMidExpanded = win.ExpandedArtwork.Opacity;
                }
            }

            var artAppearSettled = !win.IsArtworkFadeActive
                && !win.IsRenderHooked
                && Math.Abs(win.CompactArtwork.Opacity - 1.0) < 1e-6
                && Math.Abs(win.ExpandedArtwork.Opacity - 1.0) < 1e-6
                && win.CompactGlyph.Visibility == Visibility.Collapsed
                && win.ArtworkFallback.Visibility == Visibility.Collapsed;

            // 相同封面重复到达 -> 静默
            win.SetActivityForTest(mediaNoArt with { Artwork = art1 });
            var artSameSilent = !win.IsArtworkFadeActive && !win.IsRenderHooked;

            // art1 -> art2 热替换（高清图替换低清图）-> 旧图垫底不黑闪，新图 0->1 柔淡入，停稳释放旧图引用
            win.SetActivityForTest(mediaNoArt with { Artwork = art2 });
            var artSwapFrame0 = win.IsArtworkFadeActive
                && win.IsRenderHooked
                && ReferenceEquals(win.CompactArtworkPrev.Source, art1)
                && ReferenceEquals(win.ExpandedArtworkPrev.Source, art1)
                && win.CompactArtworkPrev.Visibility == Visibility.Visible
                && win.CompactArtwork.Opacity == 0.0
                && win.ExpandedArtwork.Opacity == 0.0
                && Math.Abs(win.ContentLayers.Opacity - 1.0) < 1e-6;

            var artSwapMid = -1.0;
            for (var i = 0; i < 160 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 4) artSwapMid = win.ExpandedArtwork.Opacity;
            }

            var artSwapSettled = !win.IsArtworkFadeActive
                && !win.IsRenderHooked
                && win.CompactArtworkPrev.Source is null
                && win.CompactArtworkPrev.Visibility == Visibility.Collapsed
                && win.ExpandedArtworkPrev.Source is null
                && win.ExpandedArtworkPrev.Visibility == Visibility.Collapsed
                && Math.Abs(win.CompactArtwork.Opacity - 1.0) < 1e-6
                && Math.Abs(win.ExpandedArtwork.Opacity - 1.0) < 1e-6;

            results.Add((
                "4b. 晚到封面 & 热替换独立淡入：不触发整卡 _contentSwap、保留 G3 圆角裁切、同图静默、停稳释放且 0 CPU",
                artAppearFrame0 && artMidCompact is > 0.05 and < 0.99 && artMidExpanded is > 0.05 and < 0.99
                && artAppearSettled && artSameSilent
                && artSwapFrame0 && artSwapMid is > 0.05 and < 0.99 && artSwapSettled,
                $"appear=(f0:{artAppearFrame0},mid:{artMidCompact:F2}/{artMidExpanded:F2},set:{artAppearSettled}), silent={artSameSilent}, "
                + $"swap=(f0:{artSwapFrame0},mid:{artSwapMid:F2},set:{artSwapSettled})"));

            // ---- 4c. 底部进度条 / 电量条平滑滑移（跨活动瞬切、同活动滑移、保留节电模式琥珀色）----
            var trackW = win.ProgressTrack.ActualWidth;
            var snapInitProgressOk = trackW > 50.0
                && Math.Abs(win.CurrentProgressRatio - 0.25) < 1e-4
                && Math.Abs(win.ProgressFill.Width - (trackW * 0.25)) < 0.5
                && !win.IsRenderHooked;

            // 同曲同进度 -> 静默
            win.SetActivityForTest(mediaNoArt with { Artwork = art2, Progress = 0.25 });
            var progressSameSilent = !win.IsProgressAnimating && !win.IsRenderHooked;

            // 同曲拖拽进度 0.25 -> 0.80 -> 第 0 帧保留旧宽，中段平滑滑移，停稳 0 CPU
            win.SetActivityForTest(mediaNoArt with { Artwork = art2, Progress = 0.80 });
            var seekFrame0 = win.IsProgressAnimating
                && win.IsRenderHooked
                && Math.Abs(win.CurrentProgressRatio - 0.25) < 1e-4
                && Math.Abs(win.ProgressFill.Width - (trackW * 0.25)) < 0.5;

            var seekMidW = -1.0;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 5) seekMidW = win.ProgressFill.Width;
            }

            var seekSettled = !win.IsProgressAnimating
                && !win.IsRenderHooked
                && Math.Abs(win.CurrentProgressRatio - 0.80) < 1e-3
                && Math.Abs(win.ProgressFill.Width - (trackW * 0.80)) < 0.8;

            // 切到另一首歌（不同活动）-> 立即瞬切到新起点 0.10（不从 0.80 倒滑）
            win.SetActivityForTest(mediaNoArt with { Title = "晴天", Artwork = art2, Progress = 0.10 });
            var trackSwitchSnapped = Math.Abs(win.CurrentProgressRatio - 0.10) < 1e-4
                && Math.Abs(win.ProgressFill.Width - (trackW * 0.10)) < 0.5;
            StepUntilRest(win);

            // 电量卡 + 节能模式琥珀色（#F5B82E）：电量 74% -> 92% 平滑滑移且保留琥珀色
            var amber = Color.FromRgb(0xF5, 0xB8, 0x2E);
            var battery74 = new IslandActivity
            {
                Id = "power:peek",
                ProviderId = "power",
                Priority = ActivityPriority.High,
                Glyph = "\uE85E",
                Title = "Battery 74%",
                Subtitle = "Charging · Energy Saver",
                Progress = 0.74,
                AccentColor = amber,
                WantsMainSlot = true,
            };
            win.SnapExpandedActivityForTest(battery74);
            LayoutIsland(win);
            win.RefreshProgressForTest();
            var batTrackW = win.ProgressTrack.ActualWidth;
            var batInitAmberOk = batTrackW > 50.0
                && Math.Abs(win.ProgressFill.Width - (batTrackW * 0.74)) < 0.5
                && win.ProgressFill.Background is SolidColorBrush b1 && b1.Color == amber;

            win.SetActivityForTest(battery74 with { Title = "Battery 92%", Progress = 0.92 });
            var batFrame0 = win.IsProgressAnimating
                && win.IsRenderHooked
                && Math.Abs(win.CurrentProgressRatio - 0.74) < 1e-4;

            var batMidRatio = -1.0;
            for (var i = 0; i < 200 && win.IsRenderHooked; i++)
            {
                win.StepRenderFrameForTest(0.016);
                if (i == 5) batMidRatio = win.CurrentProgressRatio;
            }

            var batSettledAmberOk = !win.IsProgressAnimating
                && !win.IsRenderHooked
                && Math.Abs(win.CurrentProgressRatio - 0.92) < 1e-3
                && Math.Abs(win.ProgressFill.Width - (batTrackW * 0.92)) < 0.8
                && win.ProgressFill.Background is SolidColorBrush b2 && b2.Color == amber;

            results.Add((
                "4c. 底部进度条/电量条：跨活动瞬切、同活动/电量%平滑滑移、同值静默、停稳 0 CPU 且保留节电琥珀色",
                snapInitProgressOk && progressSameSilent
                && seekFrame0 && seekMidW > (trackW * 0.30) && seekMidW < (trackW * 0.78) && seekSettled
                && trackSwitchSnapped
                && batInitAmberOk && batFrame0 && batMidRatio is > 0.75 and < 0.91 && batSettledAmberOk,
                $"init={snapInitProgressOk}(track={trackW:F0}), silent={progressSameSilent}, seek=(f0:{seekFrame0},midW:{seekMidW:F1},set:{seekSettled}), "
                + $"switchSnap={trackSwitchSnapped}, bat=(initAmber:{batInitAmberOk},f0:{batFrame0},mid:{batMidRatio:F3},setAmber:{batSettledAmberOk})"));
        }
        finally
        {
            win.Close();
        }
    }

    // ================= Helpers =================

    private static void StepUntilRest(IslandWindow win, int maxFrames = 260)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
            win.StepRenderFrameForTest(0.016);
    }

    private static void LayoutIsland(IslandWindow win)
    {
        var w = !double.IsNaN(win.Width) && win.Width > 0 ? win.Width : 880.0;
        var h = Math.Max(168.0, win.CanvasHeight + 28.0);
        win.IslandBody.Measure(new Size(w, h));
        win.IslandBody.Arrange(new Rect(0, 0, w, h));
        win.IslandBody.UpdateLayout();
    }

    private static BitmapSource CreateSyntheticBitmap(Color color)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            dc.DrawRectangle(brush, null, new Rect(0, 0, 32, 32));
        }

        var rtb = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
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
