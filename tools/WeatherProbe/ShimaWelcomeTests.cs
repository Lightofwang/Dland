using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Rendering;

namespace WeatherProbe;

internal static class ShimaWelcomeTests
{
    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== Shima 首次启动欢迎胶囊视图（ShimaWelcomeView）STA 自检 ===");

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

        RunCase("阶段时序与双语手写描边进度（Bloom/Hello/Gap1/NiHao/Gap2/Brand/Done）精确匹配", () =>
        {
            var view = new ShimaWelcomeView();
            var initialIdle = !view.IsRunning
                && !view.IsRenderHookedForTest
                && view.ElapsedSeconds == 0.0
                && view.CurrentPhaseForTest == "Idle"
                && view.NiHaoStrokeProgressForTest == 0.0
                && view.HelloStrokeProgressForTest == 0.0;

            view.StepToTimeForTest(0.5);
            var bloomOk = view.CurrentPhaseForTest == "Bloom"
                && view.HelloStrokeProgressForTest == 0.0
                && view.NiHaoStrokeProgressForTest == 0.0;

            view.StepToTimeForTest(2.4);
            var strokeMid = view.HelloStrokeProgressForTest;
            var helloMidOk = view.CurrentPhaseForTest == "Hello" && strokeMid > 0.1 && strokeMid < 0.95 && view.NiHaoStrokeProgressForTest == 0.0;

            view.StepToTimeForTest(4.1);
            var strokeFull = view.HelloStrokeProgressForTest;
            var helloFullOk = view.CurrentPhaseForTest == "Hello" && Math.Abs(strokeFull - 1.0) < 1e-9;

            view.StepToTimeForTest(5.18);
            var gap1Ok = view.CurrentPhaseForTest == "Gap1" && view.NiHaoStrokeProgressForTest == 0.0;

            view.StepToTimeForTest(6.55);
            var niHaoMid = view.NiHaoStrokeProgressForTest;
            var niHaoMidOk = view.CurrentPhaseForTest == "NiHao" && niHaoMid > 0.1 && niHaoMid < 0.95;

            view.StepToTimeForTest(8.2);
            var niHaoFull = view.NiHaoStrokeProgressForTest;
            var niHaoFullOk = view.CurrentPhaseForTest == "NiHao" && Math.Abs(niHaoFull - 1.0) < 1e-9;

            view.StepToTimeForTest(9.28);
            var gap2Ok = view.CurrentPhaseForTest == "Gap2";

            view.StepToTimeForTest(10.8);
            var brandOk = view.CurrentPhaseForTest == "Brand";

            view.StepToTimeForTest(12.6);
            var doneOk = view.CurrentPhaseForTest == "Done";

            var ok = initialIdle && bloomOk && helloMidOk && helloFullOk && gap1Ok && niHaoMidOk && niHaoFullOk && gap2Ok && brandOk && doneOk;
            return (ok, $"idle={initialIdle}, bloom={bloomOk}, helloMid=({helloMidOk},{strokeMid:F3}), helloFull=({helloFullOk},{strokeFull:F3}), gap1={gap1Ok}, nihaoMid=({niHaoMidOk},{niHaoMid:F3}), nihaoFull=({niHaoFullOk},{niHaoFull:F3}), gap2={gap2Ok}, brand={brandOk}, done={doneOk}");
        });

        RunCase("Completed 回调仅在 >= TotalDurationSeconds 时精确触发一次", () =>
        {
            var view = new ShimaWelcomeView();
            var callbackCount = 0;
            var eventCount = 0;
            view.Completed += () => eventCount++;

            view.Start(() => callbackCount++);
            var startedOk = view.IsRunning && view.IsRenderHookedForTest && callbackCount == 0 && eventCount == 0;

            view.StepToTimeForTest(ShimaWelcomeView.TotalDurationSeconds - 0.1);
            var beforeEndOk = view.IsRunning && view.CurrentPhaseForTest == "Brand" && callbackCount == 0 && eventCount == 0;

            view.StepToTimeForTest(ShimaWelcomeView.TotalDurationSeconds);
            var atEndOk = !view.IsRunning
                && !view.IsRenderHookedForTest
                && view.CurrentPhaseForTest == "Done"
                && callbackCount == 1
                && eventCount == 1;

            view.StepToTimeForTest(ShimaWelcomeView.TotalDurationSeconds + 0.2);
            view.StepToTimeForTest(ShimaWelcomeView.TotalDurationSeconds + 1.0);
            var noDoubleFireOk = callbackCount == 1 && eventCount == 1 && !view.IsRenderHookedForTest;

            var ok = startedOk && beforeEndOk && atEndOk && noDoubleFireOk;
            return (ok, $"started={startedOk}, beforeEnd={beforeEndOk}, atEnd={atEndOk}, noDouble={noDoubleFireOk}, cb={callbackCount}, ev={eventCount}");
        });

        RunCase("完成后及 Stop() 调用后严格摘除 CompositionTarget.Rendering（0% 空闲 CPU）", () =>
        {
            var view = new ShimaWelcomeView();
            var stoppedCallbackFired = false;

            view.Start(() => stoppedCallbackFired = true);
            var hookedWhileRunning = view.IsRenderHookedForTest && view.IsRunning;

            view.StepToTimeForTest(6.55);
            view.Stop();
            var unhookedAfterStop = !view.IsRenderHookedForTest
                && !view.IsRunning
                && view.CurrentPhaseForTest == "Idle"
                && !stoppedCallbackFired;

            var restartCount = 0;
            view.Start(() => restartCount++);
            var rehookedOk = view.IsRenderHookedForTest && view.IsRunning;
            view.StepToTimeForTest(ShimaWelcomeView.TotalDurationSeconds + 0.1);
            var unhookedAfterComplete = !view.IsRenderHookedForTest && !view.IsRunning && restartCount == 1;

            var ok = hookedWhileRunning && unhookedAfterStop && rehookedOk && unhookedAfterComplete;
            return (ok, $"hooked={hookedWhileRunning}, stopUnhook={unhookedAfterStop}, rehook={rehookedOk}, completeUnhook={unhookedAfterComplete}");
        });

        RunCase("原创手写「你好」与草书「hello」几何包围盒非空且在 284×64 胶囊内居中保留清晰边距", () =>
        {
            var view = new ShimaWelcomeView();
            static bool CheckBounds(Rect bounds)
            {
                var nonEmpty = !bounds.IsEmpty && bounds.Width > 60.0 && bounds.Height > 20.0;
                var insideWithMargins = bounds.Left >= 20.0
                    && bounds.Right <= ShimaWelcomeView.TargetPillWidth - 20.0
                    && bounds.Top >= 8.0
                    && bounds.Bottom <= ShimaWelcomeView.TargetPillHeight - 8.0;
                var cx = (bounds.Left + bounds.Right) * 0.5;
                var cy = (bounds.Top + bounds.Bottom) * 0.5;
                var centered = Math.Abs(cx - (ShimaWelcomeView.TargetPillWidth * 0.5)) < 1.5
                    && Math.Abs(cy - (ShimaWelcomeView.TargetPillHeight * 0.5)) < 1.5;
                return nonEmpty && insideWithMargins && centered;
            }

            var niBounds = view.GetNiHaoBoundsForTest();
            var heBounds = view.GetHelloBoundsForTest();
            var ok = CheckBounds(niBounds) && CheckBounds(heBounds);
            return (ok, $"nihao=({niBounds.Left:F1},{niBounds.Top:F1},{niBounds.Width:F1}x{niBounds.Height:F1}), hello=({heBounds.Left:F1},{heBounds.Top:F1},{heBounds.Width:F1}x{heBounds.Height:F1})");
        });

        RunCase("2x DPI 离屏渲染：暗/浅双主题手写「你好」与「hello」各关键帧像素递增且间隙全透明", () =>
        {
            static (int NonZeroPixels, double AvgLuma) RenderAndMeasure(ShimaWelcomeView v, double t)
            {
                v.StepToTimeForTest(t);
                return MeasureRenderedPixels(v);
            }

            var dark = new ShimaWelcomeView { IsLightSurface = false };
            var (bloomPx, _) = RenderAndMeasure(dark, 0.5);
            var (helloMidPx, _) = RenderAndMeasure(dark, 2.4);
            var (helloFullPx, _) = RenderAndMeasure(dark, 4.1);
            var (gap1Px, _) = RenderAndMeasure(dark, 5.18);
            var (niHaoMidPx, _) = RenderAndMeasure(dark, 6.55);
            var (niHaoFullPx, niHaoDarkLuma) = RenderAndMeasure(dark, 8.2);
            var (gap2Px, _) = RenderAndMeasure(dark, 9.28);
            var (sheenPx, _) = RenderAndMeasure(dark, 10.6);
            var (brandPx, brandDarkLuma) = RenderAndMeasure(dark, 10.9);
            var (donePx, _) = RenderAndMeasure(dark, 12.6);

            var light = new ShimaWelcomeView { IsLightSurface = true };
            var (lightHelloPx, helloLightLuma) = RenderAndMeasure(light, 4.1);
            var (lightNiHaoPx, niHaoLightLuma) = RenderAndMeasure(light, 8.2);
            var (lightBrandPx, brandLightLuma) = RenderAndMeasure(light, 10.9);

            var gapsEmpty = bloomPx == 0 && gap1Px == 0 && gap2Px == 0 && donePx == 0;
            var phasesDrawn = niHaoMidPx > 100 && niHaoFullPx > niHaoMidPx
                && helloMidPx > 100 && helloFullPx > helloMidPx
                && sheenPx > 100 && brandPx > 100;
            var lightDrawn = lightNiHaoPx > 100 && lightHelloPx > 100 && lightBrandPx > 100;
            var adaptiveInkContrast = niHaoDarkLuma > 200.0 && brandDarkLuma > 180.0
                && niHaoLightLuma < 80.0 && helloLightLuma < 80.0 && brandLightLuma < 80.0;

            var ok = gapsEmpty && phasesDrawn && lightDrawn && adaptiveInkContrast;
            return (ok, $"gaps=({bloomPx},{gap1Px},{gap2Px},{donePx}), nihao=({niHaoMidPx}->{niHaoFullPx}), hello=({helloMidPx}->{helloFullPx}), brand={brandPx}, lumaD=({niHaoDarkLuma:F0},{brandDarkLuma:F0}), lumaL=({niHaoLightLuma:F0},{helloLightLuma:F0},{brandLightLuma:F0})");
        });

        RunCase("SpringValue 减少动画模式：零过冲快速收敛，关闭后恢复正常过冲", () =>
        {
            var prevReducedMotion = MotionPreferences.ReducedMotionOverrideForTest;
            try
            {
                // 1) 正常模式（强制关闭减少动画）：欠阻尼弹簧保留真实过冲
                MotionPreferences.ReducedMotionOverrideForTest = false;
                var normal = new SpringValue(0, stiffness: 220, damping: 16);
                normal.SetTarget(100);
                var normalSteps = 0;
                while (!normal.IsAtRest && normalSteps < 240)
                {
                    normal.Update(0.016);
                    normalSteps++;
                }
                var normalOk = normal.IsAtRest
                    && Math.Abs(normal.Current - 100.0) < 1e-6
                    && normal.PeakOvershoot > 0.05
                    && normalSteps > 10;

                // 2) 减少动画模式：同参数实例步进快速收敛、零过冲、忽略装饰性脉冲
                MotionPreferences.ReducedMotionOverrideForTest = true;
                var reduced = new SpringValue(0, stiffness: 220, damping: 16);
                reduced.SetTarget(100);
                reduced.Update(0.016);
                var step1Progressed = reduced.Current > 50.0 && reduced.Current <= 100.0;
                var reducedSteps = 1;
                while (!reduced.IsAtRest && reducedSteps < 20)
                {
                    reduced.Update(0.016);
                    reducedSteps++;
                }
                var firstOvershoot = reduced.PeakOvershoot;

                // 打断场景与脉冲抑制
                reduced.SetTarget(40);
                var interruptSteps = 0;
                while (!reduced.IsAtRest && interruptSteps < 20)
                {
                    reduced.Update(0.016);
                    interruptSteps++;
                }
                reduced.Impulse(120);
                var impulseIgnored = reduced.IsAtRest;

                var reducedOk = step1Progressed
                    && reduced.IsAtRest
                    && Math.Abs(reduced.Current - 40.0) < 1e-6
                    && firstOvershoot == 0.0
                    && reduced.PeakOvershoot == 0.0
                    && reducedSteps <= 4
                    && reducedSteps < normalSteps
                    && interruptSteps <= 4
                    && impulseIgnored;

                // 3) 关闭减少动画后原实例必须保留原始 Stiffness/Damping，恢复正常过冲
                MotionPreferences.ReducedMotionOverrideForTest = false;
                reduced.SnapTo(0);
                reduced.SetTarget(100);
                var restoredSteps = 0;
                while (!reduced.IsAtRest && restoredSteps < 240)
                {
                    reduced.Update(0.016);
                    restoredSteps++;
                }
                var restoredOk = reduced.IsAtRest && reduced.PeakOvershoot > 0.05;

                var ok = normalOk && reducedOk && restoredOk;
                return (ok, $"normal=({normalOk},over={normal.PeakOvershoot:F3},steps={normalSteps}), reduced=({reducedOk},step1={step1Progressed},steps={reducedSteps},over={reduced.PeakOvershoot:F4},imp={impulseIgnored}), restored=({restoredOk},over={reduced.PeakOvershoot:F3})");
            }
            finally
            {
                MotionPreferences.ReducedMotionOverrideForTest = prevReducedMotion;
            }
        });

        RunCase("减少动画模式：ShimaWelcomeView 与 IslandWindow 立即呈现可见终态并摘除渲染回调", () =>
        {
            var prevReducedMotion = MotionPreferences.ReducedMotionOverrideForTest;
            try
            {
                MotionPreferences.ReducedMotionOverrideForTest = true;
                ShimaWelcomeView.ReducedMotionHoldSecondsOverrideForTest = 0.05;

                // 1) 独立 ShimaWelcomeView：Start() 后立即呈现 Shima 字标终态且不挂接 CompositionTarget.Rendering
                var darkView = new ShimaWelcomeView { IsLightSurface = false };
                var doneCount = 0;
                var eventCount = 0;
                darkView.Completed += () => eventCount++;
                darkView.Start(() => doneCount++);

                var (darkPx, darkLuma) = MeasureRenderedPixels(darkView);
                var immediateViewOk = darkView.IsRunning
                    && !darkView.IsRenderHookedForTest
                    && darkView.CurrentPhaseForTest == "Brand"
                    && Math.Abs(darkView.HelloStrokeProgressForTest - 1.0) < 1e-9
                    && Math.Abs(darkView.NiHaoStrokeProgressForTest - 1.0) < 1e-9
                    && !darkView.GetHelloBoundsForTest().IsEmpty
                    && !darkView.GetNiHaoBoundsForTest().IsEmpty
                    && darkPx > 100
                    && darkLuma > 180.0;

                var lightView = new ShimaWelcomeView { IsLightSurface = true };
                lightView.Start();
                var (lightPx, lightLuma) = MeasureRenderedPixels(lightView);
                var lightViewOk = !lightView.IsRenderHookedForTest && lightPx > 100 && lightLuma < 80.0;
                lightView.Stop();

                darkView.StepToTimeForTest(ShimaWelcomeView.TotalDurationSeconds);
                var stepCompleteOk = !darkView.IsRunning
                    && !darkView.IsRenderHookedForTest
                    && darkView.CurrentPhaseForTest == "Done"
                    && doneCount == 1
                    && eventCount == 1;

                // 2) 自然定时器停留结束后完播且零残留
                var timerDone = 0;
                darkView.Start(() => timerDone++);
                var timerCompleted = PumpUntil(() => !darkView.IsRunning && timerDone == 1);
                var timerCleanOk = timerCompleted && !darkView.IsRenderHookedForTest && darkView.CurrentPhaseForTest == "Done";

                // 3) IslandWindow 集成：立即展开至 284×64 且 WelcomeView 全不透明，结束后回到时钟胶囊 0% CPU
                var win = new IslandWindow();
                var prevLang = Loc.Current;
                try
                {
                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    win.SetActivityForTest(new IslandActivity
                    {
                        Id = "clock:now",
                        ProviderId = "clock",
                        Priority = ActivityPriority.Low,
                        Glyph = "",
                        Title = "09:30",
                        Subtitle = "Wed, Dec 2",
                    }, agyRunningOverride: false);

                    var islandDone = 0;
                    win.PlayFirstLaunchWelcome(() => islandDone++);

                    var islandImmediateOk = win.IsWelcomeActiveForTest
                        && win.WelcomeView.Visibility == Visibility.Visible
                        && Math.Abs(win.WelcomeView.Opacity - 1.0) < 1e-6
                        && Math.Abs(win.CurrentWidth - ShimaWelcomeView.TargetPillWidth) < 0.5
                        && Math.Abs(win.CurrentHeight - ShimaWelcomeView.TargetPillHeight) < 0.5
                        && !win.WelcomeView.IsRenderHookedForTest
                        && !win.IsRenderHooked;

                    var islandFinished = PumpUntil(() => !win.IsWelcomeActiveForTest && islandDone == 1);
                    var islandCleanOk = islandFinished
                        && win.WelcomeView.Visibility == Visibility.Collapsed
                        && !win.WelcomeView.IsRunning
                        && !win.WelcomeView.IsRenderHookedForTest
                        && !win.IsRenderHooked
                        && win.CompactContent.Opacity > 0.99
                        && Math.Abs(win.CurrentHeight - 40.0) < 0.5;

                    var ok = immediateViewOk && lightViewOk && stepCompleteOk && timerCleanOk && islandImmediateOk && islandCleanOk;
                    return (ok, $"view=({immediateViewOk},px={darkPx},luma={darkLuma:F0}), light=({lightViewOk},px={lightPx}), step={stepCompleteOk}, timer={timerCleanOk}, islandStart={islandImmediateOk}, islandEnd={islandCleanOk}");
                }
                finally
                {
                    Loc.SetLanguage(prevLang, notify: false);
                    win.Close();
                }
            }
            finally
            {
                ShimaWelcomeView.ReducedMotionHoldSecondsOverrideForTest = null;
                MotionPreferences.ReducedMotionOverrideForTest = prevReducedMotion;
            }
        });

        Console.WriteLine($"  ShimaWelcomeTests: {passed} 项通过, {failed} 项失败");
        return (passed, failed);
    }

    private static (int NonZeroPixels, double AvgLuma) MeasureRenderedPixels(ShimaWelcomeView v)
    {
        v.Measure(new Size(ShimaWelcomeView.TargetPillWidth, ShimaWelcomeView.TargetPillHeight));
        v.Arrange(new Rect(0, 0, ShimaWelcomeView.TargetPillWidth, ShimaWelcomeView.TargetPillHeight));
        v.UpdateLayout();

        const double scale = 2.0;
        var pxW = (int)Math.Ceiling(ShimaWelcomeView.TargetPillWidth * scale);
        var pxH = (int)Math.Ceiling(ShimaWelcomeView.TargetPillHeight * scale);
        var rtb = new RenderTargetBitmap(pxW, pxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        rtb.Render(v);

        var stride = pxW * 4;
        var buf = new byte[pxH * stride];
        rtb.CopyPixels(buf, stride, 0);

        var nonZero = 0;
        double lumaSum = 0.0;
        for (var i = 0; i < buf.Length; i += 4)
        {
            var a = buf[i + 3];
            if (a > 8)
            {
                nonZero++;
                var b = buf[i];
                var g = buf[i + 1];
                var r = buf[i + 2];
                var af = a / 255.0;
                var luma = ((0.2126 * r) + (0.7152 * g) + (0.0722 * b)) / af;
                lumaSum += luma;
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
}
