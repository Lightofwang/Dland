using System;
using System.Collections.Generic;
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
using Shima.Interop;
using Shima.Providers;
using Shima.Rendering;
using Shima.Settings;
using Shima.Tray;

namespace WeatherProbe;

internal static class ShimaV3Tests
{
    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== Shima V3 集成自检（Welcome / BootGreeting / 3-Way Theme / FreshPlayback / Marquee / Weather / PowerSaver / ShelfClear / Banners）===");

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

        // 1. ShimaWelcomeView embedded in IslandWindow: bloom, phases, dark/light sync, 0 CPU after finish
        RunCase("Welcome: 嵌入 IslandWindow 从细条舒展至 284×64、深浅同步、回调一次、完播回时钟且 0% CPU", () =>
        {
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SetActivityForTest(MakeClockActivity("09:30", "Wed, Dec 2"), agyRunningOverride: false);
                StepUntilSettled(win, 120);

                var doneCount = 0;
                win.PlayFirstLaunchWelcome(() => doneCount++);

                var startedOk = win.IsWelcomeActiveForTest
                    && win.WelcomeView.Visibility == Visibility.Visible
                    && win.WelcomeView.IsRunning
                    && Math.Abs(win.TargetWidthForTest - ShimaWelcomeView.TargetPillWidth) < 0.1
                    && win.CompactContent.Opacity < 0.01
                    && win.ExpandedContent.Opacity < 0.01;

                // Bloom 展开至 284×64（慢节奏舒展弹簧）
                StepUntilSettled(win, 360);
                var bloomedOk = Math.Abs(win.CurrentWidth - ShimaWelcomeView.TargetPillWidth) < 1.0
                    && Math.Abs(win.CurrentHeight - ShimaWelcomeView.TargetPillHeight) < 1.0;

                // 深浅面同步到 WelcomeView
                win.SetSurfaceThemeMode(SurfaceThemeMode.Light);
                StepUntilSettled(win, 180);
                var lightSynced = win.WelcomeView.IsLightSurface;
                win.SetSurfaceThemeMode(SurfaceThemeMode.Dark);
                StepUntilSettled(win, 180);
                var darkSynced = !win.WelcomeView.IsLightSurface;

                // 步进至各阶段并完播（12.5s 慢节奏：先 hello 再你好，最后 Shima）
                win.WelcomeView.StepToTimeForTest(2.4);
                var pHello = win.WelcomeView.CurrentPhaseForTest == "Hello" && win.WelcomeView.HelloStrokeProgressForTest is > 0.1 and < 0.95;
                win.WelcomeView.StepToTimeForTest(6.55);
                var pNiHao = win.WelcomeView.CurrentPhaseForTest == "NiHao" && win.WelcomeView.NiHaoStrokeProgressForTest is > 0.1 and < 0.95;
                win.WelcomeView.StepToTimeForTest(10.8);
                var pBrand = win.WelcomeView.CurrentPhaseForTest == "Brand";

                win.WelcomeView.StepToTimeForTest(ShimaWelcomeView.TotalDurationSeconds + 0.05);
                FlushUi(DispatcherPriority.Background);
                StepUntilSettled(win, 240);

                var finishedOk = !win.IsWelcomeActiveForTest
                    && doneCount == 1
                    && win.WelcomeView.Visibility == Visibility.Collapsed
                    && !win.WelcomeView.IsRunning
                    && !win.WelcomeView.IsRenderHookedForTest
                    && !win.IsRenderHooked
                    && win.CompactContent.Opacity > 0.95
                    && Math.Abs(win.CurrentHeight - 40.0) < 1.0;

                var ok = startedOk && bloomedOk && lightSynced && darkSynced && pNiHao && pHello && pBrand && finishedOk;
                return (ok, $"start={startedOk}, bloom={bloomedOk}({win.CurrentWidth:F0}x{win.CurrentHeight:F0}), sync=({lightSynced},{darkSynced}), phases=({pNiHao},{pHello},{pBrand}), fin={finishedOk}(done={doneCount},hook={win.IsRenderHooked},wHook={win.WelcomeView.IsRenderHookedForTest})");
            }
            finally
            {
                win.Close();
            }
        });

        // 2. BuildBootGreeting all 4 time-of-day buckets (En & Zh) + PlayBootGreeting transient pill
        RunCase("BootGreeting: 四时段 En/Zh 图标文案配色准确 + 瞬时问候胶囊平滑退回时钟 0 CPU", () =>
        {
            var prev = Loc.Current;
            var win = new IslandWindow();
            try
            {
                var d = new DateTime(2026, 12, 2, 0, 0, 0);

                Loc.SetLanguage(UiLanguage.En, notify: false);
                var enM1 = IslandWindow.BuildBootGreeting(d.AddHours(5));
                var enM2 = IslandWindow.BuildBootGreeting(d.AddHours(11));
                var enA1 = IslandWindow.BuildBootGreeting(d.AddHours(12));
                var enA2 = IslandWindow.BuildBootGreeting(d.AddHours(17));
                var enE1 = IslandWindow.BuildBootGreeting(d.AddHours(18));
                var enE2 = IslandWindow.BuildBootGreeting(d.AddHours(21));
                var enN1 = IslandWindow.BuildBootGreeting(d.AddHours(22));
                var enN2 = IslandWindow.BuildBootGreeting(d.AddHours(0));
                var enN3 = IslandWindow.BuildBootGreeting(d.AddHours(4));

                var enOk = enM1 == ("\uE706", "Good morning", Color.FromRgb(0xFF, 0xD6, 0x0A))
                    && enM2 == enM1
                    && enA1 == ("\uE706", "Good afternoon", Color.FromRgb(0xFF, 0x9F, 0x0A))
                    && enA2 == enA1
                    && enE1 == ("\uE708", "Good evening", Color.FromRgb(0x8E, 0x9B, 0xFF))
                    && enE2 == enE1
                    && enN1 == ("\uE708", "Good night", Color.FromRgb(0xA7, 0x8B, 0xFA))
                    && enN2 == enN1
                    && enN3 == enN1;

                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var zhM = IslandWindow.BuildBootGreeting(d.AddHours(8));
                var zhA = IslandWindow.BuildBootGreeting(d.AddHours(14));
                var zhE = IslandWindow.BuildBootGreeting(d.AddHours(19));
                var zhN = IslandWindow.BuildBootGreeting(d.AddHours(23));
                var zhOk = zhM.Text == "早上好" && zhM.Glyph == "\uE706"
                    && zhA.Text == "下午好" && zhA.Glyph == "\uE706"
                    && zhE.Text == "晚上好" && zhE.Glyph == "\uE708"
                    && zhN.Text == "夜深了" && zhN.Glyph == "\uE708";

                // 岛内瞬时问候 → 退场回时钟
                win.SetActivityForTest(MakeClockActivity("08:05", "12月2日 · 星期三"), agyRunningOverride: false);
                StepUntilSettled(win, 120);
                win.PlayBootGreeting(d.AddHours(8));
                StepUntilSettled(win, 180);
                var shownOk = win.IsBootGreetingActiveForTest
                    && win.BootGreetingContent.Visibility == Visibility.Visible
                    && win.BootGreetingContent.Opacity > 0.95
                    && win.BootGreetingTextForTest == "早上好"
                    && win.BootGreetingGlyphForTest == "\uE706"
                    && win.CompactContent.Opacity < 0.05;

                win.DismissBootGreetingForTest();
                StepUntilSettled(win, 200);
                var dismissedOk = !win.IsBootGreetingActiveForTest
                    && win.BootGreetingContent.Visibility == Visibility.Collapsed
                    && win.CompactContent.Opacity > 0.95
                    && !win.IsRenderHooked;

                var ok = enOk && zhOk && shownOk && dismissedOk;
                return (ok, $"en={enOk}, zh={zhOk}, shown={shownOk}, dismissed={dismissedOk}(hook={win.IsRenderHooked})");
            }
            finally
            {
                Loc.SetLanguage(prev, notify: false);
                win.Close();
            }
        });

        // 3. SetSurfaceThemeMode (Auto / Dark / Light) & sampler timer control
        RunCase("黑白主题快速响应、双向柔和渐变，途中反转无跳帧", () =>
        {
            var win = new IslandWindow();
            var previous = MotionPreferences.ReducedMotionOverrideForTest;
            try
            {
                MotionPreferences.ReducedMotionOverrideForTest = false;
                win.SetActivityForTest(MakeClockActivity("10:00", "Wed, Dec 2"), agyRunningOverride: false);
                foreach (var hz in new[] { 60, 120 })
                {
                    foreach (var toLight in new[] { true, false })
                    {
                        win.SetLightSurfaceForTest(!toLight);
                        win.SetLightSurfaceForTest(toLight, immediate: false);
                        double last = 0;
                        int crossing = 0;
                        for (int frame = 1; frame <= hz; frame++)
                        {
                            win.StepRenderFrameForTest(1.0 / hz);
                            double amount = win.CurrentLightSurfaceAmountForTest;
                            double progress = toLight ? amount : 1 - amount;
                            if (progress <= 0 || progress + 1e-6 < last || progress > 1.00001)
                                return (false, $"hz={hz} frame={frame} progress={progress:F4}");
                            if (frame == hz / 10 && progress is < .42 or > .57)
                                return (false, $"100ms progress={progress:F3}");
                            if (crossing == 0 && progress >= .95) crossing = frame;
                            last = progress;
                        }
                        double ms = crossing * 1000.0 / hz;
                        if (ms < 270 || ms > 350 || last < .999)
                            return (false, $"hz={hz} t95={ms:F1} end={last:F3}");
                    }
                }
                win.SetLightSurfaceForTest(false);
                win.SetLightSurfaceForTest(true, immediate: false);
                StepFrames(win, 12, 1.0 / 120);
                var halfway = win.CurrentLightSurfaceAmountForTest;
                win.SetLightSurfaceForTest(false, immediate: false);
                if (Math.Abs(win.CurrentLightSurfaceAmountForTest - halfway) > 1e-6)
                    return (false, "reversal snapped");
                StepUntilSettled(win);
                return (!win.IsRenderHooked && win.CurrentLightSurfaceAmountForTest == 0, "reversal did not settle");
            }
            finally
            {
                MotionPreferences.ReducedMotionOverrideForTest = previous;
                win.Close();
            }
        });

        RunCase("SurfaceThemeMode: Auto 启采样器，Dark/Light 停采样器(0 CPU)并平滑过渡到 0.0 / 1.0", () =>
        {
            var win = new IslandWindow();
            try
            {
                win.SetActivityForTest(MakeClockActivity("10:00", "Wed, Dec 2"), agyRunningOverride: false);

                win.SetSurfaceThemeMode(SurfaceThemeMode.Auto);
                if (win.IsBackdropSamplerRunningForTest) return (false, "未显示的窗口不应读取桌面");
                win.BackdropSamplerForTest.ReadForTest = () => 0.5;
                win.SetSurfaceThemeMode(SurfaceThemeMode.Auto);
                var autoOk = win.CurrentSurfaceThemeMode == SurfaceThemeMode.Auto
                    && win.IsBackdropSamplerRunningForTest;

                win.SetSurfaceThemeMode(SurfaceThemeMode.Light);
                StepUntilSettled(win, 220);
                var lightOk = win.CurrentSurfaceThemeMode == SurfaceThemeMode.Light
                    && !win.IsBackdropSamplerRunningForTest
                    && win.IsLightSurfaceForTest
                    && win.CurrentLightSurfaceAmountForTest > 0.98
                    && !win.IsRenderHooked;

                win.SetSurfaceThemeMode(SurfaceThemeMode.Dark);
                StepUntilSettled(win, 220);
                var darkOk = win.CurrentSurfaceThemeMode == SurfaceThemeMode.Dark
                    && !win.IsBackdropSamplerRunningForTest
                    && !win.IsLightSurfaceForTest
                    && win.CurrentLightSurfaceAmountForTest < 0.02
                    && !win.IsRenderHooked;

                // 兼容接口委托
                win.SetAdaptiveLightSurfaceEnabled(true);
                var compatAuto = win.CurrentSurfaceThemeMode == SurfaceThemeMode.Auto && win.IsBackdropSamplerRunningForTest;
                win.SetAdaptiveLightSurfaceEnabled(false);
                var compatDark = win.CurrentSurfaceThemeMode == SurfaceThemeMode.Dark && !win.IsBackdropSamplerRunningForTest;

                var ok = autoOk && lightOk && darkOk && compatAuto && compatDark;
                return (ok, $"auto={autoOk}, light={lightOk}({win.CurrentLightSurfaceAmountForTest:F2}), dark={darkOk}, compat=({compatAuto},{compatDark})");
            }
            finally
            {
                win.Close();
            }
        });

        RunCase("Backdrop: 失败退避、普通前台事件合并、显示变化快采与资源重建", () =>
        {
            var win = new IslandWindow();
            var sampler = win.BackdropSamplerForTest;
            try
            {
                sampler.ReadForTest = () => 0.1;
                win.SetSurfaceThemeMode(SurfaceThemeMode.Auto);
                win.TickBackdropForTest();
                StepUntilSettled(win, 220);
                if (!win.IsLightSurfaceForTest || !sampler.HasResourcesForTest)
                    return (false, "首次采样未建立浅色主题或 GDI 资源");

                sampler.ReadForTest = () => null;
                foreach (var expected in new[] { 2500, 5000, 10000, 10000 })
                {
                    win.TickBackdropForTest();
                    for (var i = 0; i < 20; i++) win.RequestBackdropForTest(displayChanged: false);
                    if (win.BackdropIntervalForTest.TotalMilliseconds != expected || !win.IsLightSurfaceForTest
                        || !sampler.Hysteresis.IsLightSurface || sampler.HasResourcesForTest)
                        return (false, $"退避或资源释放失败，期望 {expected}ms，实际 {win.BackdropIntervalForTest}");
                }
                if (sampler.Attempts != 5 || sampler.Failures != 4
                    || sampler.FailureCount(BackdropContrastSampler.SampleFailure.Read) != 4)
                    return (false, $"尝试 {sampler.Attempts}，失败 {sampler.Failures}");

                win.RequestBackdropForTest(displayChanged: true);
                if (win.BackdropIntervalForTest.TotalMilliseconds != 65)
                    return (false, "显示器或 DPI 变化未允许快采");
                sampler.ReadForTest = () => 0.1;
                foreach (var expected in new[] { 220, 220, 750, 750, 750, 2500 })
                {
                    win.TickBackdropForTest();
                    if (win.BackdropIntervalForTest.TotalMilliseconds != expected)
                        return (false, $"恢复阶梯错位，期望 {expected}ms，实际 {win.BackdropIntervalForTest}");
                }
                if (sampler.Rebuilds != 4 || !sampler.HasResourcesForTest || sampler.SamplingTime <= TimeSpan.Zero)
                    return (false, $"重建 {sampler.Rebuilds}，耗时 {sampler.SamplingTime}");

                sampler.ReadForTest = () => throw new InvalidOperationException("Injected read error");
                win.TickBackdropForTest();
                if (sampler.FailureCount(BackdropContrastSampler.SampleFailure.Exception) != 1
                    || sampler.HasResourcesForTest || win.BackdropIntervalForTest.TotalMilliseconds != 2500)
                    return (false, "异常分类错误，或退避未清零");

                var attempts = sampler.Attempts;
                win.ApplyFullscreenYieldForTest(true);
                win.RequestBackdropForTest(displayChanged: true);
                win.TickBackdropForTest();
                if (win.IsBackdropSamplerRunningForTest || sampler.Attempts != attempts)
                    return (false, "不可见时仍然采样");
                win.ApplyFullscreenYieldForTest(false);
                if (!win.IsBackdropSamplerRunningForTest || win.BackdropIntervalForTest.TotalMilliseconds != 65)
                    return (false, "恢复后未允许一次快采");

                sampler.ReadForTest = () => { win.SetSurfaceThemeMode(SurfaceThemeMode.Dark); return 0.1; };
                win.TickBackdropForTest();
                win.RequestBackdropForTest(displayChanged: true);
                win.TickBackdropForTest();
                if (win.IsBackdropSamplerRunningForTest || sampler.Hysteresis.IsLightSurface
                    || sampler.Attempts != attempts + 1)
                    return (false, "固定主题被过期采样覆盖或重新启表");
                return (true, "");
            }
            finally
            {
                win.Close();
            }
        });

        RunCase("Backdrop: 采样中关窗不回写旧结果，不滞留 GDI 资源", () =>
        {
            var win = new IslandWindow();
            var sampler = win.BackdropSamplerForTest;
            sampler.ReadForTest = () => { win.Close(); return 0.1; };
            win.SetSurfaceThemeMode(SurfaceThemeMode.Auto);
            win.TickBackdropForTest();
            win.RequestBackdropForTest(displayChanged: true);
            win.TickBackdropForTest();
            return (!win.IsBackdropSamplerRunningForTest && !sampler.HasResourcesForTest
                && !sampler.Hysteresis.IsLightSurface && sampler.Attempts == 1
                && sampler.FailureCount(BackdropContrastSampler.SampleFailure.Disposed) == 1,
                $"attempts={sampler.Attempts}, resources={sampler.HasResourcesForTest}");
        });

        // 4. SwitchToMusicOnFreshPlayback respects manually locked views (showing right MediaBanner in Pill),
        //    clears unlocked overlays, and ClickMediaPulseOrbForTest unlocks & switches to music
        RunCase("FreshPlayback: 手动锁定时保锁并在胶囊态右侧弹歌名，未锁定时清覆盖层切回音乐，点击音乐小球显式解锁切回", () =>
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-v3-fp-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            using var scheduler = new ActivityScheduler();
            using var shelfStore = new ShelfStore(tmpDir);
            var clockProv = new StubProvider("clock");
            var mediaProv = new StubProvider("media");
            scheduler.Register(clockProv);
            scheduler.Register(mediaProv);

            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.BindScheduler(scheduler);
                win.BindShelf(shelfStore);

                var batteryAct = MakeBatteryActivity("Charging");
                var views = new List<IslandView>
                {
                    new("\uE8D6", "Music", "media", () => null),
                    new("\uE823", "Clock", "clock", () => null),
                    new("\uE83E", "Battery", "power", () => batteryAct),
                    new("\uE8C8", "Clipboard", "shelf:clipboard", () => null, () => win.OpenShelf(ShelfMode.Clipboard)),
                };
                win.BindViews(views);

                clockProv.Emit(MakeClockActivity("12:00", "Wed, Dec 2"));
                mediaProv.Emit(MakeMediaActivity("Candy Bounce", "Artist", 0.1));
                FlushUi(DispatcherPriority.Background);

                // (a) 手动锁定到电池视图（胶囊态）：全新开播尊重锁定不强切，同时在右侧弹出 2.8s 歌名气泡
                win.SetPeekForTest(views[2]);
                FlushUi(DispatcherPriority.Background);
                StepFrames(win, 40);
                var lockedPower = win.LockedViewIdForTest == "power" && scheduler.Peek()?.ProviderId == "power";

                win.SwitchToMusicOnFreshPlayback();
                FlushUi(DispatcherPriority.Background);
                StepFrames(win, 40);

                var lockRespectedInPill = win.LockedViewIdForTest == "power"
                    && win.PeekingProviderIdForTest == "power"
                    && scheduler.Peek()?.ProviderId == "power"
                    && win.CurrentVisualState == IslandVisualState.Pill
                    && win.IsMediaBannerActive
                    && win.MediaBannerText == "Candy Bounce";

                // 歌名横幅收起后右侧转为后台音乐律动小球；显式点击小球应解锁并切回音乐
                win.ExpireMediaBannerForTest();
                StepFrames(win, 75);
                FlushUi(DispatcherPriority.Background);
                var pulseOrbVisible = win.IsMediaPulseOrbDisplayed;

                win.ClickMediaPulseOrbForTest();
                FlushUi(DispatcherPriority.Background);
                StepUntilSettled(win, 220);

                var unlockedByOrb = win.LockedViewIdForTest is null
                    && win.PeekingProviderIdForTest is null
                    && scheduler.Peek()?.ProviderId == "media"
                    && win.CurrentVisualState == IslandVisualState.Pill
                    && win.CompactTitle.Text == "Candy Bounce";

                // (b) 未手动锁定时打开中转站覆盖层：全新开播正常清覆盖层并切回音乐
                win.OpenShelf(ShelfMode.Clipboard);
                StepFrames(win, 40);
                var unlockedShelfOpen = win.LockedViewIdForTest is null && win.IsShelfOpen;

                win.SwitchToMusicOnFreshPlayback();
                FlushUi(DispatcherPriority.Background);
                StepUntilSettled(win, 220);

                var clearedUnlockedOverlay = !win.IsShelfOpen
                    && !win.IsAgyQuotaCardVisible
                    && !win.IsRecentMediaActive
                    && !win.IsAirPodsCardActive
                    && win.CurrentVisualState == IslandVisualState.Pill
                    && scheduler.Peek()?.ProviderId == "media"
                    && win.CompactTitle.Text == "Candy Bounce";

                // (c) 手动锁定并展开 AGY 额度卡片时，全新开播同样尊重锁定不打断当前查看
                win.RenderAgyQuotaSnapshotForTest(AgyQuotaProvider.CreateDemoSnapshot(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                StepFrames(win, 20);
                var agyLockedOpen = win.IsAgyQuotaCardVisible && win.LockedViewIdForTest == AgyQuotaProvider.ProviderKey;
                win.SwitchToMusicOnFreshPlayback();
                FlushUi(DispatcherPriority.Background);
                StepFrames(win, 40);
                var agyLockRespected = win.IsAgyQuotaCardVisible && win.LockedViewIdForTest == AgyQuotaProvider.ProviderKey;

                var ok = lockedPower && lockRespectedInPill && pulseOrbVisible && unlockedByOrb
                    && unlockedShelfOpen && clearedUnlockedOverlay && agyLockedOpen && agyLockRespected;
                return (ok, $"lockedPower={lockedPower}, respectPill={lockRespectedInPill}, orb={pulseOrbVisible}, byOrb={unlockedByOrb}, shelfOpen={unlockedShelfOpen}, clearedOverlay={clearedUnlockedOverlay}, agyOpen={agyLockedOpen}, agyRespect={agyLockRespected}");
            }
            finally
            {
                win.Close();
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        // 5. Universal MarqueeText: Battery subtitle + Music long instrumental title + Expanded Title/Subtitle + 0% idle CPU
        RunCase("媒体文字：收起胶囊保留跑马灯，展开曲名静态两行、艺人静态，收起后零渲染", () =>
        {
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.Zh, notify: false);

                // (a) 电池短副标题 -> 静态 0 Hook
                win.SetActivityForTest(MakeBatteryActivity("充电中", "电池 96%"), agyRunningOverride: false);
                StepUntilSettled(win, 100);
                ForceLayout(win.IslandBody, 560, 140);
                var batShortStatic = win.CompactSubtitleMarquee.Visibility == Visibility.Visible
                    && !win.CompactSubtitleMarquee.IsScrolling
                    && !win.CompactSubtitleMarquee.IsRenderHookedForTest;

                // (b) 电池长 AirPods 副标题 -> 跑马灯滚动（零 "..." 截断）
                win.SetActivityForTest(MakeBatteryActivity("已接电源 · User AirPods: 左 75% 右 75%", "电池 96%"), agyRunningOverride: false);
                StepUntilSettled(win, 100);
                ForceLayout(win.IslandBody, 560, 140);
                var batLongScrolls = win.CompactSubtitleMarquee.Visibility == Visibility.Visible
                    && win.CompactSubtitleMarquee.IsScrolling
                    && win.CompactSubtitle.Visibility == Visibility.Collapsed;
                win.CompactSubtitleMarquee.StepAnimationForTest(1.8);
                var batScrolledPx = win.CompactSubtitleMarquee.ScrollOffset > 5.0;

                // 展开后收起态跑马灯立刻暂停卸载
                win.ToggleExpanded();
                StepFrames(win, 10);
                var batPausedInExpanded = !win.CompactSubtitleMarquee.IsScrolling && !win.CompactSubtitleMarquee.IsRenderHookedForTest;

                // (c) 长纯音乐曲名（收起胶囊无 "..." 截断）
                win.ToggleExpanded(); // back to Pill
                var longSong = MakeMediaActivity("Candy Bounce (2023 Remastered Instrumental)", "Miruku Sound", 0.35);
                win.SetActivityForTest(longSong, agyRunningOverride: false);
                StepUntilSettled(win, 120);
                ForceLayout(win.IslandBody, 560, 140);
                var songTitleMarquee = win.CompactAgyMarquee.Visibility == Visibility.Visible
                    && win.CompactTitle.Visibility == Visibility.Collapsed
                    && win.CompactAgyMarquee.IsScrolling;
                win.CompactAgyMarquee.StepAnimationForTest(1.9);
                var songTitleScrolled = win.CompactAgyMarquee.ScrollOffset > 5.0;

                // (d) 新音乐布局：曲名最多两行，艺人静态；保留收起胶囊的跑马灯。
                var veryLongExpanded = MakeMediaActivity(
                    "Candy Bounce (2023 Remastered Extended Instrumental Concert Edition Live in Tokyo)",
                    "Miruku Orchestra Featuring Special Guest Ensemble — Live Studio Recording 2026",
                    0.4);
                win.SnapExpandedActivityForTest(veryLongExpanded);
                ForceLayout(win.IslandBody, 560, 140);
                var expMarqueeActive = win.ExpandedTitleMarquee.Visibility == Visibility.Collapsed
                    && win.ExpandedTitle.Visibility == Visibility.Visible
                    && !win.ExpandedTitleMarquee.IsRenderHookedForTest
                    && win.ExpandedTitle.TextWrapping == TextWrapping.Wrap
                    && win.ExpandedTitle.MaxHeight > 2 * win.ExpandedTitle.LineHeight
                    && win.ExpandedTitle.MaxHeight < 3 * win.ExpandedTitle.LineHeight
                    && win.ExpandedTitle.ActualHeight > win.ExpandedTitle.LineHeight + 1
                    && win.ExpandedTitle.ActualHeight <= win.ExpandedTitle.MaxHeight + 0.1
                    && win.ExpandedSubtitleMarquee.Visibility == Visibility.Collapsed
                    && win.ExpandedSubtitle.Visibility == Visibility.Visible
                    && !win.ExpandedSubtitleMarquee.IsRenderHookedForTest;

                win.Collapse();
                StepUntilSettled(win, 180);
                var expPausedWhenCollapsed = !win.ExpandedTitleMarquee.IsScrolling
                    && !win.ExpandedTitleMarquee.IsRenderHookedForTest
                    && !win.ExpandedSubtitleMarquee.IsScrolling
                    && !win.ExpandedSubtitleMarquee.IsRenderHookedForTest;

                var ok = batShortStatic && batLongScrolls && batScrolledPx && batPausedInExpanded
                    && songTitleMarquee && songTitleScrolled && expMarqueeActive && expPausedWhenCollapsed;
                return (ok, $"batShort={batShortStatic}, batLong={batLongScrolls}(px={batScrolledPx}), batExpPause={batPausedInExpanded}, songMq={songTitleMarquee}/{songTitleScrolled}, expMq={expMarqueeActive}, expPause={expPausedWhenCollapsed}");
            }
            finally
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.Close();
            }
        });

        // 6. Toolbar tooltips, Weather ChartCaption removal, Drop banners (no lightning) & ClockTopOfHour (time only)
        RunCase("UI 细节回归：工具栏 Tooltip 零串页、天气无 ChartCaption、掉档横幅无闪电、整点仅显示时间", () =>
        {
            using var weather = new WeatherProvider();
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var nowUtc = DateTime.UtcNow;
                weather.SetSnapshotForTest(
                    temperatureC: 19.2,
                    feelsC: 18.0,
                    weatherCode: 2,
                    hourlyTemps: [18, 19, 20, 21, 22, 21, 20, 19, 17, 16, 15, 16],
                    slots: [],
                    outlookAtUtc: nowUtc);

                var wxAct = weather.Peek();
                win.SnapExpandedActivityForTest(wxAct);
                var weatherCaptionGone = wxAct.Chart is { Count: 12 }
                    && wxAct.ChartCaption is null
                    && win.ChartPanel.Visibility == Visibility.Visible
                    && win.ChartCaption.Visibility == Visibility.Collapsed
                    && string.IsNullOrEmpty(win.ChartCaption.Text);

                // 工具栏按钮 Tooltip 精准匹配且 BetweenShowDelay == 0 防串页
                var views = new List<IslandView>
                {
                    new("\uE823", "Clock", "clock", () => null),
                    new("\uE83E", "Battery", "power", () => MakeBatteryActivity("Charging")),
                    new("\uE753", "Weather", "weather", () => wxAct),
                };
                win.BindViews(views);
                var tipEnOk = win.GetToolbarTooltipForTest("power") == "Battery"
                    && win.GetToolbarTooltipForTest("clock") == "Clock"
                    && win.GetToolbarTooltipForTest("weather") == "Rain";
                var betweenDelayZero = win.ToolbarItems.Children.OfType<Border>()
                    .All(c => ToolTipService.GetBetweenShowDelay(c) == 0);

                Loc.SetLanguage(UiLanguage.Zh);
                var tipZhOk = win.GetToolbarTooltipForTest("power") == "电池"
                    && win.GetToolbarTooltipForTest("clock") == "时钟";
                Loc.SetLanguage(UiLanguage.En, notify: false);

                // 掉档横幅无闪电图标，整点横幅仅显示时间 "15:00"
                win.Collapse();
                win.SetActivityForTest(MakeMediaActivity("Track", "Artist", 0.2), agyRunningOverride: false);
                StepUntilSettled(win, 120);

                win.TriggerClockTopOfHourForTest(new DateTime(2026, 12, 2, 15, 0, 0));
                StepFrames(win, 40);
                var topHourClean = win.MilestoneBannerText == "15:00"
                    && win.MilestoneSplitBannerGlyph.Visibility == Visibility.Visible
                    && win.MilestoneSplitBannerGlyph.Text == "\uE823";

                win.ExpireMilestoneBannerForTest();
                win.TriggerBatteryDropMilestoneForTest(30);
                StepFrames(win, 40);
                var batDropNoBolt = win.MilestoneBannerText == "Battery 30%"
                    && win.MilestoneSplitBannerGlyph.Visibility == Visibility.Collapsed
                    && win.MilestoneSplitBannerDot.Visibility == Visibility.Collapsed
                    && !win.MilestoneSplitBannerGlyph.Text.Contains('\uE945');

                win.ExpireMilestoneBannerForTest();
                win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.QuotaDrop10, "Main", "Gemini", 50, null));
                StepFrames(win, 40);
                var agyDropNoBolt = win.MilestoneBannerText == "AGY Gemini · 50%"
                    && win.MilestoneSplitBannerGlyph.Visibility == Visibility.Collapsed
                    && win.MilestoneSplitBannerDot.Visibility == Visibility.Collapsed
                    && !win.MilestoneSplitBannerGlyph.Text.Contains('\uE945');

                var ok = weatherCaptionGone && tipEnOk && tipZhOk && betweenDelayZero
                    && topHourClean && batDropNoBolt && agyDropNoBolt;
                return (ok, $"wx={weatherCaptionGone}, tip=({tipEnOk},{tipZhOk},{betweenDelayZero}), hr={topHourClean}('{win.MilestoneBannerText}'), batDrop={batDropNoBolt}, agyDrop={agyDropNoBolt}");
            }
            finally
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.Close();
            }
        });

        // 7. Battery PowerSaver icon-only button + soft emerald ON + dynamic tooltip (En & Zh)
        RunCase("PowerSaver: 34×34 纯图标圆形按钮（无文字标签）、开启翠绿高亮（深/浅自适应）与双语动态 Tooltip", () =>
        {
            var rawPower = new NativeMethods.SYSTEM_POWER_STATUS
            {
                ACLineStatus = 1,
                BatteryFlag = 8,
                BatteryLifePercent = 88,
                BatteryLifeTime = -1,
            };
            using var backend = new V3FakePowerSaverBackend();
            using var saver = new PowerSaverService(backend, delayWait: _ => true);
            using var power = new PowerProvider(null, () => (true, rawPower), TimeSpan.FromHours(1), saver);
            power.StartAsync().GetAwaiter().GetResult();

            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.BindPower(power);
                win.BindPowerSaver(power);
                win.SnapExpandedActivityForTest(power.BuildPeek()!);
                win.RefreshPowerSaverUiForTest();

                var iconOnly = win.PowerSaverButton.Visibility == Visibility.Visible
                    && win.PowerSaverButton.Width == 34.0
                    && win.PowerSaverButton.Height == 34.0
                    && ReferenceEquals(win.PowerSaverButton.Child, win.PowerSaverGlyph)
                    && Equals(win.PowerSaverButton.ToolTip, Loc.Island.PowerSaverTooltipOff);

                // 开启省电 -> 柔和翠绿高亮 + Tooltip 更新
                power.ToggleEnergySaver();
                FlushUi(DispatcherPriority.Background);
                win.SnapExpandedActivityForTest(power.BuildPeek()!);
                win.RefreshPowerSaverUiForTest();

                var darkEmeraldOn = Equals(win.PowerSaverButton.ToolTip, Loc.Island.PowerSaverTooltipOn)
                    && win.PowerSaverGlyph.Foreground is SolidColorBrush dg && dg.Color == Color.FromRgb(0x34, 0xC7, 0x59);

                win.SetLightSurfaceForTest(true, immediate: true);
                win.RefreshPowerSaverUiForTest();
                var lightEmeraldOn = win.PowerSaverGlyph.Foreground is SolidColorBrush lg && lg.Color == Color.FromRgb(0x1E, 0x7A, 0x34);

                Loc.SetLanguage(UiLanguage.Zh);
                FlushUi(DispatcherPriority.Background);
                win.RefreshPowerSaverUiForTest();
                var zhTooltipOn = Equals(win.PowerSaverButton.ToolTip, "省电模式：已开启");

                var ok = iconOnly && darkEmeraldOn && lightEmeraldOn && zhTooltipOn;
                return (ok, $"iconOnly={iconOnly}, darkEm={darkEmeraldOn}, lightEm={lightEmeraldOn}, zhTip={zhTooltipOn}('{win.PowerSaverButton.ToolTip}')");
            }
            finally
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.Close();
            }
        });

        // 8. Shelf Clipboard & Files manual Clear button (2-click inline confirm, never deletes real user files)
        RunCase("ShelfClear: 剪贴板/文件暂存标题行一键清空按钮两步内联确认、切页撤防且绝不删除用户真实文件", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"shima-v3-shelf-{Guid.NewGuid():N}");
            var dataDir = Path.Combine(root, "data");
            var userDir = Path.Combine(root, "user");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(userDir);

            using var store = new ShelfStore(dataDir);
            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var realFile = Path.Combine(userDir, "precious.txt");
                File.WriteAllText(realFile, "do not delete");
                Directory.CreateDirectory(store.TempDir);
                var tempFile = Path.Combine(store.TempDir, "staged-temp.txt");
                File.WriteAllText(tempFile, "delete me");

                win.BindShelf(store);

                // 空列表隐藏按钮
                win.OpenShelf(ShelfMode.Clipboard);
                var hiddenWhenEmpty = !win.IsShelfClearButtonVisible;

                // 剪贴板有内容 -> 按钮出现 -> 第 1 次武装 -> 超时撤防 -> 两连击清空
                store.AddText("First clip");
                store.AddText("Second clip");
                FlushUi(DispatcherPriority.Background);
                var shownClip = win.IsShelfClearButtonVisible
                    && !win.IsShelfClearArmedForTest
                    && win.ShelfClearButtonLabelForTest == "Clear";

                win.ClickShelfClearButtonForTest();
                var armedClip = win.IsShelfClearArmedForTest
                    && win.ShelfClearButtonLabelForTest == "Confirm?"
                    && store.Clipboard.Count == 2;

                win.ExpireShelfClearConfirmForTest();
                var disarmedOnTimeout = !win.IsShelfClearArmedForTest
                    && win.ShelfClearButtonLabelForTest == "Clear"
                    && store.Clipboard.Count == 2;

                win.ClickShelfClearButtonForTest();
                win.ClickShelfClearButtonForTest();
                FlushUi(DispatcherPriority.Background);
                var clearedClip = store.Clipboard.Count == 0
                    && !win.IsShelfClearButtonVisible
                    && !win.IsShelfClearArmedForTest;

                // 文件暂存：切页必须自动撤防；两连击仅清列表与临时文件，绝不删 realFile
                store.AddFiles([realFile, tempFile]);
                win.OpenShelf(ShelfMode.Files);
                FlushUi(DispatcherPriority.Background);
                var shownFiles = win.IsShelfClearButtonVisible && store.Files.Count == 2;

                win.ClickShelfClearButtonForTest();
                var armedFiles = win.IsShelfClearArmedForTest;
                win.OpenShelf(ShelfMode.Clipboard);
                var disarmedOnSwitch = !win.IsShelfClearArmedForTest;

                win.OpenShelf(ShelfMode.Files);
                win.ClickShelfClearButtonForTest();
                win.ClickShelfClearButtonForTest();
                FlushUi(DispatcherPriority.Background);

                var clearedFilesSafe = store.Files.Count == 0
                    && !win.IsShelfClearButtonVisible
                    && File.Exists(realFile)
                    && !File.Exists(tempFile);

                var ok = hiddenWhenEmpty && shownClip && armedClip && disarmedOnTimeout
                    && clearedClip && shownFiles && armedFiles && disarmedOnSwitch && clearedFilesSafe;
                return (ok, $"empty={hiddenWhenEmpty}, clip=({shownClip},{armedClip},{disarmedOnTimeout},{clearedClip}), files=({shownFiles},{armedFiles},{disarmedOnSwitch},{clearedFilesSafe},realExists={File.Exists(realFile)})");
            }
            finally
            {
                win.Close();
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
            }
        });

        // 9. Clipboard Shelf UX: Left-click = Copy + Close + Paste (SendPasteOverrideForTest), Right-click = Copy only, Left-drag = Drag-out only
        RunCase("ClipboardShelf: 左键填充（复制+收起+非阻塞 Ctrl+V）、右键仅复制不粘贴、左键拖拽不触发复制/粘贴与双语提示", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"shima-clip-ux-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            using var store = new ShelfStore(root);
            store.AddText("Shima clipboard fill payload");
            var entry = store.Clipboard[0];

            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var enHintOk = Loc.Island.ShelfClipboardDragHint == "Left-click paste · Right-click copy · Drag";

                win.BindShelf(store);
                win.OpenShelf(ShelfMode.Clipboard);
                StepFrames(win, 30);

                var subHasEnHint = win.ShelfSub.Text.Contains(Loc.Island.ShelfClipboardDragHint, StringComparison.Ordinal);

                var copied = new List<string>();
                var pasteCount = 0;
                var dragCount = 0;
                win.ShelfCopyOverrideForTest = e => copied.Add(e.Text);
                win.SendPasteOverrideForTest = () => pasteCount++;
                win.ShelfDragOutOverrideForTest = (_, _) => { dragCount++; return true; };

                // 1) 右键仅复制：触发 copy，不关中转站，不排粘贴，不触发 paste
                win.SimulateShelfRowRightClickForTest(entry);
                var rightClickOk = copied.Count == 1
                    && copied[0] == entry.Text
                    && win.IsShelfOpen
                    && !win.IsPasteTimerPendingForTest
                    && pasteCount == 0
                    && dragCount == 0;

                // 2) 左键拖拽（超过阈值）：仅触发 drag-out，跳过 copy 和 paste
                var dragRes = win.SimulateShelfRowDragOrClickForTest(entry, new Point(10, 10), new Point(26, 12));
                var leftDragOk = dragRes.Dragged
                    && !dragRes.Copied
                    && dragCount == 1
                    && copied.Count == 1
                    && !win.IsPasteTimerPendingForTest
                    && pasteCount == 0;

                // 3) 左键单击（未超拖拽阈值）：复制 + 关闭中转站 + 启动非阻塞粘贴定时器 -> 触发 SendPasteOverrideForTest
                var clickRes = win.SimulateShelfRowDragOrClickForTest(entry, new Point(10, 10), new Point(11, 11));
                var armedBeforeTick = !clickRes.Dragged
                    && clickRes.Copied
                    && !win.IsShelfOpen
                    && copied.Count == 2
                    && win.IsPasteTimerPendingForTest
                    && pasteCount == 0;

                win.FlushPendingPasteForTest();
                var pastedAfterTick = !win.IsPasteTimerPendingForTest && pasteCount == 1 && dragCount == 1;

                // 4) 中文提示验证
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var zhHintOk = Loc.Island.ShelfClipboardDragHint == "左键填充 · 右键复制 · 拖拽拖出";
                win.OpenShelf(ShelfMode.Clipboard);
                var subHasZhHint = win.ShelfSub.Text.Contains(Loc.Island.ShelfClipboardDragHint, StringComparison.Ordinal);

                var ok = enHintOk && subHasEnHint && rightClickOk && leftDragOk && armedBeforeTick && pastedAfterTick && zhHintOk && subHasZhHint;
                return (ok, $"enHint={enHintOk}/{subHasEnHint}, rc={rightClickOk}, drag={leftDragOk}, lcArmed={armedBeforeTick}, pasted={pastedAfterTick}, zhHint={zhHintOk}/{subHasZhHint}");
            }
            finally
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.Close();
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
            }
        });

        Console.WriteLine($"  ShimaV3Tests: {passed} 项通过, {failed} 项失败");
        return (passed, failed);
    }

    /// <summary>
    /// 渲染 Shima V3 全量 2x DPI 高清视觉 QA 截图（20 张核心验收图 + 2 张扩展验收图）。
    /// </summary>
    public static bool RenderShimaShots(string outDir)
    {
        Console.WriteLine($"=== Shima V3 2x DPI 视觉验收截图导出 → {outDir} ===");
        Directory.CreateDirectory(outDir);

        var (ok, detail, count) = RunSta(() =>
        {
            var shots = new List<(string Name, bool Ok, string Info)>();
            var root = Path.Combine(Path.GetTempPath(), $"shima-v3-shots-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var shelfDataDir = Path.Combine(root, "shelf");
            var userFilesDir = Path.Combine(root, "userfiles");
            Directory.CreateDirectory(shelfDataDir);
            Directory.CreateDirectory(userFilesDir);

            using var shelfStore = new ShelfStore(shelfDataDir);
            using var backend = new V3FakePowerSaverBackend();
            using var saver = new PowerSaverService(backend, delayWait: _ => true);
            var rawPower = new NativeMethods.SYSTEM_POWER_STATUS
            {
                ACLineStatus = 1,
                BatteryFlag = 8,
                BatteryLifePercent = 96,
                BatteryLifeTime = -1,
            };
            using var power = new PowerProvider(null, () => (true, rawPower), TimeSpan.FromHours(1), saver);
            power.StartAsync().GetAwaiter().GetResult();

            using var weather = new WeatherProvider();
            weather.SetSnapshotForTest(
                temperatureC: 18.4,
                feelsC: 17.0,
                weatherCode: 2,
                hourlyTemps: [16, 17, 18, 20, 22, 23, 22, 20, 18, 17, 16, 15],
                slots: [],
                outlookAtUtc: DateTime.UtcNow);

            var win = new IslandWindow();
            try
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.BindShelf(shelfStore);
                win.BindPower(power);
                win.BindPowerSaver(power);

                void SaveIslandShot(string fileName, FrameworkElement elem, double canvasW, double canvasH, int cropW, int cropH, bool darkDesktop, bool alignTop = false, bool refreshProgress = false)
                {
                    var path = Path.Combine(outDir, fileName);
                    var (sOk, sInfo) = RenderIslandPng(elem, win, path, canvasW, canvasH, cropW, cropH, scale: 2.0, darkDesktop, refreshProgress, alignTop);
                    shots.Add((fileName, sOk, sInfo));
                }

                // 01..06: Welcome animation keyframes (Dark & White island — slow 12.5s hello -> 你好 -> Shima)
                win.SnapWelcomeForTest(2.45, lightSurface: false);
                SaveIslandShot("02-welcome-hello-midstroke.png", win.IslandBody, 560, 140, 340, 108, darkDesktop: false);

                win.SnapWelcomeForTest(4.10, lightSurface: false);
                SaveIslandShot("03-welcome-hello-full-dark.png", win.IslandBody, 560, 140, 340, 108, darkDesktop: false);

                win.SnapWelcomeForTest(4.10, lightSurface: true);
                SaveIslandShot("04-welcome-hello-full-white.png", win.IslandBody, 560, 140, 340, 108, darkDesktop: true);

                win.SnapWelcomeForTest(6.65, lightSurface: false);
                SaveIslandShot("01a-welcome-nihao-midstroke.png", win.IslandBody, 560, 140, 340, 108, darkDesktop: false);

                win.SnapWelcomeForTest(8.20, lightSurface: false);
                SaveIslandShot("01-welcome-nihao-dark.png", win.IslandBody, 560, 140, 340, 108, darkDesktop: false);

                win.SnapWelcomeForTest(10.85, lightSurface: false);
                SaveIslandShot("05-welcome-brand-dark.png", win.IslandBody, 560, 140, 340, 108, darkDesktop: false);

                win.SnapWelcomeForTest(10.85, lightSurface: true);
                SaveIslandShot("06-welcome-brand-white.png", win.IslandBody, 560, 140, 340, 108, darkDesktop: true);

                // 07..08: Boot greeting Morning En & Zh
                var morning = new DateTime(2026, 12, 2, 8, 30, 0);
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SnapBootGreetingForTest(morning, lightSurface: false);
                SaveIslandShot("07-boot-greeting-morning-en.png", win.IslandBody, 560, 140, 300, 84, darkDesktop: false);

                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                win.SnapBootGreetingForTest(morning, lightSurface: false);
                SaveIslandShot("08-boot-greeting-morning-zh.png", win.IslandBody, 560, 140, 280, 84, darkDesktop: false);

                // Clear boot greeting before subsequent island shots
                win.DismissBootGreetingForTest();
                StepUntilSettled(win, 120);

                // 09: Battery collapsed capsule marquee mid-scroll (Zh)
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SetActivityForTest(MakeBatteryActivity("已接电源 · User AirPods: 左 75% 右 75%", "电池 96%"), agyRunningOverride: false);
                StepUntilSettled(win, 100);
                ForceLayout(win.IslandBody, 560, 140);
                win.CompactSubtitleMarquee.StepAnimationForTest(1.9);
                SaveIslandShot("09-battery-marquee-collapsed.png", win.IslandBody, 560, 140, 420, 84, darkDesktop: false);

                // 10: Battery expanded card with icon-only Power Saver (emerald ON + AirPods audio button)
                Loc.SetLanguage(UiLanguage.En, notify: false);
                power.ToggleEnergySaver();
                FlushUi(DispatcherPriority.Background);
                var batOn = power.BuildPeek()! with { Subtitle = "Charging · User AirPods: L 90%  R 85%" };
                win.SnapExpandedActivityForTest(batOn);
                win.RefreshPowerSaverUiForTest();
                SaveIslandShot("10-battery-powersaver-icon-only.png", win.IslandBody, 560, 140, 480, 184, darkDesktop: false, refreshProgress: true);

                // 11: Weather expanded card with NO ChartCaption
                win.SnapExpandedActivityForTest(weather.Peek());
                SaveIslandShot("11-weather-no-caption.png", win.IslandBody, 560, 140, 460, 184, darkDesktop: false);

                // 12..13: Shelf Clipboard & Files with Clear button (including armed state preview on Files)
                var sampleFile1 = Path.Combine(userFilesDir, "Design-Spec-v3.pdf");
                var sampleFile2 = Path.Combine(userFilesDir, "shima-logo.svg");
                File.WriteAllText(sampleFile1, "pdf");
                File.WriteAllText(sampleFile2, "<svg/>");

                shelfStore.AddText("https://github.com/Miruku-H/shima-quota-sync");
                shelfStore.AddText("Shima — minimalist floating island for Windows");
                shelfStore.AddFiles([sampleFile1, sampleFile2]);

                win.OpenShelf(ShelfMode.Clipboard);
                StepUntilSettled(win, 140);
                var rootGrid = (FrameworkElement)win.Content;
                SaveIslandShot("12-shelf-clipboard-clear-btn.png", rootGrid, 880, Math.Max(180, Math.Ceiling(win.Height)), 460, (int)Math.Ceiling(win.ShelfTargetHeight + 36), darkDesktop: false, alignTop: true);

                win.OpenShelf(ShelfMode.Files);
                StepUntilSettled(win, 140);
                win.ClickShelfClearButtonForTest(); // Show crisp red Confirm? state on Files tab!
                SaveIslandShot("13-shelf-files-clear-btn.png", rootGrid, 880, Math.Max(180, Math.Ceiling(win.Height)), 460, (int)Math.Ceiling(win.ShelfTargetHeight + 36), darkDesktop: false, alignTop: true);
                win.CloseShelf();
                win.Collapse();
                StepUntilSettled(win, 200);

                // 21 (bonus QA): Music collapsed capsule marquee mid-scroll ("Candy Bounce (2023 Remastered Instrumental)")
                var coverImg = CreateSyntheticBitmapSource(96, 96);
                win.SetActivityForTest(MakeMediaActivity("Candy Bounce (2023 Remastered Instrumental)", "Miruku Sound", 0.42, coverImg), agyRunningOverride: false);
                win.Collapse();
                StepUntilSettled(win, 200);
                ForceLayout(win.IslandBody, 560, 140);
                win.CompactAgyMarquee.StepAnimationForTest(2.0);
                SaveIslandShot("21-music-marquee-collapsed.png", win.IslandBody, 560, 140, 460, 84, darkDesktop: false);

                // 22 (bonus QA): AGY -10% drop side banner (ZERO lightning bolt!)
                win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.QuotaDrop10, "Main", "Gemini", 50, null));
                StepUntilSettled(win, 160);
                SaveIslandShot("22-drop-banners-no-lightning.png", win.IslandBody, 880, 140, 740, 84, darkDesktop: false);

                // 14..15: TrayMenuWindow streamlined En & Zh
                void RenderTray(UiLanguage lang, string fileName)
                {
                    Loc.SetLanguage(lang, notify: false);
                    var cfg = new AppConfig
                    {
                        Language = lang,
                        SurfaceTheme = SurfaceThemeMode.Auto,
                        ShelfEnabled = true,
                        MediaEnabled = true,
                    };
                    var bridge = CreateSampleBridge(cfg, agyConnected: true);
                    var menu = new TrayMenuWindow(bridge);
                    try
                    {
                        var size = menu.PrepareForRenderTest();
                        FlushUi(DispatcherPriority.Loaded);
                        var path = Path.Combine(outDir, fileName);
                        var (sOk, sInfo) = RenderWindowRootToPng(menu.RenderRoot, path, size.Width, size.Height, pad: 14, scale: 2.0);
                        shots.Add((fileName, sOk, sInfo));
                    }
                    finally
                    {
                        menu.CloseMenu();
                    }
                }

                RenderTray(UiLanguage.En, "14-tray-streamlined-en.png");
                RenderTray(UiLanguage.Zh, "15-tray-streamlined-zh.png");

                // 16..20: SettingsWindow (General 3-way En/Zh, Modules Sync En, About Zh/En)
                void RenderSettingsTab(UiLanguage lang, int tab, string fileName, SurfaceThemeMode theme = SurfaceThemeMode.Auto, bool agyConnected = true)
                {
                    Loc.SetLanguage(lang, notify: false);
                    var cfg = new AppConfig
                    {
                        Language = lang,
                        SurfaceTheme = theme,
                        MediaEnabled = true,
                        AirPodsEnabled = true,
                        ShelfEnabled = true,
                        WeatherEnabled = true,
                        PulseEnabled = true,
                        LyricsEnabled = true,
                    };
                    var bridge = CreateSampleBridge(cfg, agyConnected);
                    var sw = new SettingsWindow(bridge);
                    try
                    {
                        sw.SelectTabForTest(tab);
                        FlushUi(DispatcherPriority.Loaded);
                        sw.SelectTabForTest(tab);
                        var path = Path.Combine(outDir, fileName);
                        var (sOk, sInfo) = RenderWindowRootToPng(sw.RenderRoot, path, sw.Width, sw.Height, pad: 18, scale: 2.0);
                        shots.Add((fileName, sOk, sInfo));
                    }
                    finally
                    {
                        sw.Close();
                    }
                }

                RenderSettingsTab(UiLanguage.En, 0, "16-settings-general-3way-en.png", SurfaceThemeMode.Auto);
                RenderSettingsTab(UiLanguage.Zh, 0, "17-settings-general-3way-zh.png", SurfaceThemeMode.Light);
                RenderSettingsTab(UiLanguage.En, 1, "18-settings-modules-sync-en.png", SurfaceThemeMode.Auto, agyConnected: true);
                RenderSettingsTab(UiLanguage.Zh, 5, "19-settings-about-zh.png");
                RenderSettingsTab(UiLanguage.En, 5, "20-settings-about-en.png");

                var allOk = shots.All(s => s.Ok);
                var lines = string.Join("\n", shots.Select(s => $"  {(s.Ok ? "✓" : "✗")} {s.Name} — {s.Info}"));
                return (allOk, lines, shots.Count);
            }
            finally
            {
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.Close();
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
            }
        });

        Console.WriteLine(detail);
        Console.WriteLine($"Shima V3 截图完成: {count} 张, ok={ok}");
        return ok;
    }

    // ================= Helpers =================

    private sealed class StubProvider(string id) : IIslandProvider
    {
        public string Id => id;
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }

    private sealed class V3FakePowerSaverBackend : IPowerSaverBackend
    {
        private bool _wnfOn;
        private Action? _onChanged;

        public PowerSaverHardwareSnapshot ReadSnapshot() => new(
            HasSystemPower: true,
            HasBattery: true,
            IsOnAcPower: true,
            BatteryPercent: 96,
            LegacyBatterySaverFlag: false,
            WinRtEnergySaverOn: false,
            SupportsWnfEnergySaver: true,
            WnfEnergySaverOn: _wnfOn,
            DcThresholdPercent: 10,
            CanWriteDcThreshold: true);

        public bool TrySetWnfEnergySaver(bool enable, out int errorCode)
        {
            _wnfOn = enable;
            errorCode = 0;
            _onChanged?.Invoke();
            return true;
        }

        public bool TryReadDcThreshold(out uint threshold) { threshold = 10; return true; }
        public bool TryWriteDcThreshold(uint threshold, out uint errorCode) { errorCode = 0; return true; }
        public void Subscribe(Action onChanged) => _onChanged = onChanged;
        public void Unsubscribe() => _onChanged = null;
        public void Dispose() => _onChanged = null;
    }

    private static SettingsBridge CreateSampleBridge(AppConfig cfg, bool agyConnected)
    {
        var providerStates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["power"] = true,
            ["volume"] = true,
            ["usb"] = true,
            ["network"] = true,
            ["clipboard"] = cfg.ShelfEnabled,
            ["agy-quota"] = true,
        };

        var aliases = new List<(string Key, int Index, string Alias)>
        {
            ("hash-main", 1, "Main"),
            ("hash-alt", 2, "Alt"),
        };

        return new SettingsBridge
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
            IsProviderEnabled = id => providerStates.TryGetValue(id, out var on) ? on : true,
            SetProviderEnabled = (id, v) => providerStates[id] = v,
            SetPulse = v => cfg.PulseEnabled = v,
            SetAirPodsEarDetection = v => cfg.AirPodsEarDetection = v,
            SetLyrics = v => cfg.LyricsEnabled = v,
            SetLyricTranslation = v => cfg.LyricTranslation = v,
            SetLyricOffset = v => cfg.LyricOffsetMs = v,
            SetWeather = v => cfg.WeatherEnabled = v,
            SetLocation = (lat, lon, reg) => { cfg.Latitude = lat; cfg.Longitude = lon; cfg.WeatherRegion = reg; },
            GetSurfaceTheme = () => cfg.SurfaceTheme,
            SetSurfaceTheme = m => cfg.SurfaceTheme = m,
            GetAgyQuotaConnected = () => agyConnected,
            OpenAgySyncToolUrl = () => { },
            GetAgyAccountAliases = () => aliases,
            SetAgyAccountAlias = (_, _) => { },
            HotkeyLabel = k => k == HotkeyKind.Expand ? "Ctrl+Alt+I" : "Ctrl+Alt+D",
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
                new ProviderToggle("power", "Power", v => providerStates["power"] = v),
                new ProviderToggle("volume", "Volume", v => providerStates["volume"] = v),
                new ProviderToggle("usb", "USB Drives", v => providerStates["usb"] = v),
                new ProviderToggle("network", "Network", v => providerStates["network"] = v),
                new ProviderToggle("clipboard", "Clipboard & Screenshots", v => providerStates["clipboard"] = v),
                new ProviderToggle("agy-quota", "AGY Quota", v => providerStates["agy-quota"] = v),
            ],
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

    private static IslandActivity MakeMediaActivity(string title, string artist, double progress, ImageSource? art = null) => new()
    {
        Id = "media:current",
        ProviderId = "media",
        Priority = ActivityPriority.Normal,
        Glyph = "\uE8D6",
        Title = title,
        Subtitle = artist,
        Progress = progress,
        Artwork = art,
        HasTransportControls = true,
        IsPlaying = true,
    };

    private static IslandActivity MakeBatteryActivity(string subtitle, string title = "Battery 96%") => new()
    {
        Id = "power:peek",
        ProviderId = "power",
        Priority = ActivityPriority.High,
        Glyph = "\uE83E",
        Title = title,
        Subtitle = subtitle,
        Progress = 0.96,
        WantsMainSlot = true,
    };

    private static BitmapSource CreateSyntheticBitmapSource(int w, int h)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var grad = new LinearGradientBrush(
                Color.FromRgb(0x63, 0x66, 0xF1),
                Color.FromRgb(0xEC, 0x48, 0x99),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRoundedRectangle(grad, null, new Rect(0, 0, w, h), 14, 14);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), null, new Point(w * 0.5, h * 0.5), w * 0.25, h * 0.25);
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)), null, new Point(w * 0.5, h * 0.5), w * 0.08, h * 0.08);
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void StepFrames(IslandWindow win, int frames, double dt = 0.016)
    {
        for (var i = 0; i < frames; i++)
            win.StepRenderFrameForTest(dt);
    }

    private static void StepUntilSettled(IslandWindow win, int maxFrames = 240, double dt = 0.016)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
            win.StepRenderFrameForTest(dt);
    }

    private static void ForceLayout(FrameworkElement element, double w, double h)
    {
        element.Measure(new Size(w, h));
        element.Arrange(new Rect(0, 0, w, h));
        element.UpdateLayout();
    }

    private static (bool Ok, string Info) RenderIslandPng(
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
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        element.Measure(new Size(canvasW, canvasH));
        element.Arrange(new Rect(0, 0, canvasW, canvasH));
        element.UpdateLayout();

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

        var (opaqueCount, distinctColors, stdDev) = AnalyzePixels(elemRtb, fullPxW, fullPxH);

        var outPxW = Math.Max(1, (int)Math.Ceiling(cropW * scale));
        var outPxH = Math.Max(1, (int)Math.Ceiling(cropH * scale));
        var srcX = (canvasW - cropW) / 2.0;
        var srcY = alignTop ? -10.0 : (canvasH - cropH) / 2.0;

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
        var ok = bytes > 2048 && opaqueCount > 300 && distinctColors >= 10 && stdDev >= 5.0;
        var info = $"{outPxW}x{outPxH}, {bytes}B, opaque={opaqueCount}, colors={distinctColors}, stdDev={stdDev:F2}";
        return (ok, info);
    }

    private static (bool Ok, string Info) RenderWindowRootToPng(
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

        var (opaqueCount, distinctColors, stdDev) = AnalyzePixels(elemRtb, elemPxW, elemPxH);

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
        var ok = bytes > 4096 && opaqueCount > 1000 && distinctColors >= 25 && stdDev >= 8.0;
        var info = $"{outPxW}x{outPxH}, {bytes}B, opaque={opaqueCount}, colors={distinctColors}, stdDev={stdDev:F2}";
        return (ok, info);
    }

    private static (int OpaqueCount, int DistinctColors, double StdDev) AnalyzePixels(RenderTargetBitmap rtb, int pxW, int pxH)
    {
        var stride = pxW * 4;
        var pixels = new byte[stride * pxH];
        rtb.CopyPixels(pixels, stride, 0);

        var distinctColors = new HashSet<uint>();
        double sumLuma = 0;
        double sumLumaSq = 0;
        var opaqueCount = 0;

        for (var y = 0; y < pxH; y += 2)
        {
            var rowOff = y * stride;
            for (var x = 0; x < pxW; x += 2)
            {
                var p = rowOff + (x * 4);
                var a = pixels[p + 3];
                if (a < 20) continue;
                var b = pixels[p];
                var g = pixels[p + 1];
                var r = pixels[p + 2];
                distinctColors.Add(((uint)(r >> 2) << 12) | ((uint)(g >> 2) << 6) | (uint)(b >> 2));
                var luma = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
                sumLuma += luma;
                sumLumaSq += luma * luma;
                opaqueCount++;
            }
        }

        var mean = opaqueCount > 0 ? sumLuma / opaqueCount : 0;
        var stdDev = Math.Sqrt(opaqueCount > 0 ? Math.Max(0.0, (sumLumaSq / opaqueCount) - (mean * mean)) : 0);
        return (opaqueCount, distinctColors.Count, stdDev);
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
                else
                {
                    Application.Current.Resources["IconFont"] ??= new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    Application.Current.Resources["UiFont"] ??= new FontFamily("Microsoft YaHei UI, Segoe UI");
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
