using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Shima.Providers;

namespace WeatherProbe;

public static class AuditRegressionTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 易错缺陷回归自检（COM / 并发 / 直辖市预警 / 分页去重 / 配置原子性）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ---- 1. GeoLocation 直辖市解析（无 state 字段时回落 city，且不重复进 Locals）----
        var bj = GeoLocation.ParseRegion(
            """{"address":{"city":"北京市","city_district":"朝阳区"},"display_name":"某街道, 朝阳区, 北京市, 中国"}""");
        Check("直辖市无 state 时回落 city 并去重提取 city_district",
            bj is { Province: "北京市" } && bj.Value.Locals.SequenceEqual(["朝阳区"]),
            $"得到 {(bj is null ? "null" : bj.Value.ToConfigText())}");

        // ---- 2. Weather.MatchAlerts 直辖市台名与区划精确过滤 ----
        var now = new DateTime(2026, 8, 25, 12, 0, 0);
        var freshTime = now.AddMinutes(-20).ToString("yyyy/MM/dd HH:mm");
        var shAlerts = new[]
        {
            new WeatherAlert("sh1", "上海中心气象台发布暴雨黄色预警信号", freshTime),
            new WeatherAlert("sh2", "上海市浦东新区气象台发布大风蓝色预警信号", freshTime),
            new WeatherAlert("sh3", "上海市崇明区气象台发布雷电黄色预警信号", freshTime),
        };
        var shCity = new Region("上海市", []);
        var shMatched = Weather.MatchAlerts(shAlerts, shCity, new DateTimeOffset(now, Weather.ChinaStandardOffset));
        Check("上海市空 Locals 匹配上海中心气象台且不误报外区",
            shMatched.Length == 1 && shMatched[0].Id == "sh1",
            $"命中 [{string.Join(",", shMatched.Select(a => a.Id))}]");

        if (bj is { } bjRegion)
        {
            var bjAlerts = new[]
            {
                new WeatherAlert("bj1", "北京市气象台发布大风蓝色预警信号", freshTime),
                new WeatherAlert("bj2", "北京市房山区气象台发布暴雨蓝色预警信号", freshTime),
            };
            var bjMatched = Weather.MatchAlerts(bjAlerts, bjRegion, new DateTimeOffset(now, Weather.ChinaStandardOffset));
            Check("北京市朝阳区匹配市台且屏蔽其它郊区",
                bjMatched.Length == 1 && bjMatched[0].Id == "bj1",
                $"命中 [{string.Join(",", bjMatched.Select(a => a.Id))}]");
        }

        // ---- 3. WeatherProvider 多页拉取部分失败时不误清未拉到页的已播报预警 ----
        var announced = new HashSet<string>(["p1", "p2"]);
        var page1Only = new[] { new WeatherAlert("p1", "a", freshTime), new WeatherAlert("p3", "c", freshTime) };
        WeatherProvider.ApplyAlertDeduplication(announced, page1Only, partialFetch: true, out var freshPartial);
        Check("分页部分失败时保留 page2 已有预警 ID 不触发重播",
            announced.Contains("p1") && announced.Contains("p2") && announced.Contains("p3")
            && freshPartial.Length == 1 && freshPartial[0].Id == "p3",
            $"announced=[{string.Join(",", announced)}]");

        var announcedFull = new HashSet<string>(["p1", "p2"]);
        WeatherProvider.ApplyAlertDeduplication(announcedFull, page1Only, partialFetch: false, out _);
        Check("完整拉取时正常清理已解除预警 ID",
            announcedFull.Contains("p1") && announcedFull.Contains("p3") && !announcedFull.Contains("p2"),
            $"announcedFull=[{string.Join(",", announcedFull)}]");

        // ---- 4. AudioInterop [PreserveSig] 与激活上下文常量校验 ----
        var comTypes = new[]
        {
            typeof(AudioInterop.IMMDeviceEnumerator),
            typeof(AudioInterop.IMMDevice),
            typeof(AudioInterop.IAudioClient),
            typeof(AudioInterop.IAudioCaptureClient),
            typeof(AudioInterop.IAudioEndpointVolume),
        };
        var allPreserveSig = comTypes.All(t => t.GetMethods().All(m =>
            (m.MethodImplementationFlags & MethodImplAttributes.PreserveSig) != 0
            && m.ReturnType == typeof(int)));
        Check("WASAPI 五个出站 COM 接口全部显式标注 PreserveSig 且返回 int HRESULT",
            allPreserveSig && AudioInterop.CLSCTX_INPROC_SERVER == 1 && AudioInterop.CLSCTX_ALL == 0x17,
            "COM PreserveSig 或 CLSCTX 常量不一致");

        // ---- 5. AudioPulse 采样分析、默认端点防抖与安全释放 ----
        using (var silentPulse = new AudioPulse())
        using (var pulse = new AudioPulse())
        {
            float[] silence = [0f, 0f, 0f, 0f, 0f, 0f];
            silentPulse.ProcessFloatSamplesForTest(silence, channels: 2);
            var silenceZero = silentPulse.Level == 0f && !silentPulse.IsActive;

            // 同相立体声交织波形（每帧 L=R），确保真实产生非零有效电平与活跃态而非空洞断言
            float[] tone = [0.25f, 0.25f, -0.5f, -0.5f, 0.25f, 0.25f];
            pulse.ProcessFloatSamplesForTest(tone, channels: 2);
            var signalPositive = pulse.Level > 0f && pulse.Level <= 1f && pulse.IsActive;

            var ignoreCapture = pulse.TriggerDefaultDeviceChangedForTest(1 /* eCapture */, AudioInterop.EConsole, "dev-2", "dev-1");
            var ignoreSame = pulse.TriggerDefaultDeviceChangedForTest(AudioInterop.ERender, AudioInterop.EConsole, "dev-1", "dev-1");
            var acceptNew = pulse.TriggerDefaultDeviceChangedForTest(AudioInterop.ERender, AudioInterop.EConsole, "dev-2", "dev-1");
            Check("AudioPulse 采样电平响应与默认端点过滤（静音归零、同相立体声抬升、忽略录音/同设备）",
                silenceZero && signalPositive && !ignoreCapture && !ignoreSame && acceptNew && pulse.DeviceEpoch == 1,
                $"silenceZero={silenceZero}(lvl={silentPulse.Level:F4}), signalPos={signalPositive}(lvl={pulse.Level:F4}, active={pulse.IsActive}), epoch={pulse.DeviceEpoch}");
        }

        // ---- 6. MediaSessionProvider.ComputeTimelinePosition 超过 10 秒不再截断并按时长钳位 ----
        var tBase = new DateTime(2026, 8, 25, 12, 0, 0, DateTimeKind.Utc);
        var (extPos, extDur) = MediaSessionProvider.ComputeTimelinePosition(
            raw: TimeSpan.FromSeconds(30),
            duration: TimeSpan.FromSeconds(120),
            isPlaying: true,
            lastUpdatedUtc: tBase,
            nowUtc: tBase.AddSeconds(25),
            prevReported: TimeSpan.FromSeconds(30),
            prevReportedAtUtc: tBase);
        var (clampPos, _) = MediaSessionProvider.ComputeTimelinePosition(
            raw: TimeSpan.FromSeconds(110),
            duration: TimeSpan.FromSeconds(120),
            isPlaying: true,
            lastUpdatedUtc: tBase,
            nowUtc: tBase.AddSeconds(25),
            prevReported: TimeSpan.FromSeconds(110),
            prevReportedAtUtc: tBase);
        Check("时间轴外推支持长曲持续推进且不超过总时长",
            extPos == TimeSpan.FromSeconds(55) && extDur == TimeSpan.FromSeconds(120) && clampPos == TimeSpan.FromSeconds(120),
            $"ext={extPos}, clamp={clampPos}");

        // ---- 7. AppConfig 原子写入与越界参数规范化 ----
        var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-cfg-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tmpDir);
            var cfgPath = Path.Combine(tmpDir, "config.json");
            var cfg = new AppConfig
            {
                LyricOffsetMs = 5000,
                Latitude = 39.9,
                Longitude = null,
                WeatherRegion = "   ",
                ExpandHotkey = "  Ctrl+Alt+I  ",
            };
            cfg.SaveToFile(cfgPath);
            var reloaded = AppConfig.LoadFromFile(cfgPath);
            Check("AppConfig 原子落盘并规范化越界偏移、不成对坐标与空白字符串",
                reloaded.LyricOffsetMs == 1000
                && reloaded.Latitude is null && reloaded.Longitude is null
                && reloaded.WeatherRegion is null
                && reloaded.ExpandHotkey == "Ctrl+Alt+I",
                $"offset={reloaded.LyricOffsetMs}, lat={reloaded.Latitude}, hk={reloaded.ExpandHotkey}");
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        // ---- 8. SingleInstanceGuard 单实例唤醒、退出接管与 AbandonedMutex 恢复 ----
        var testSuffix = Guid.NewGuid().ToString("N");
        var testMutex = $@"Local\Shima.Test.Mutex.{testSuffix}";
        var testWake = $@"Local\Shima.Test.Wake.{testSuffix}";
        using (var wakeFired = new ManualResetEventSlim(false))
        {
            var primary = SingleInstanceGuard.AcquireOrSignal(testMutex, testWake, shutdownTakeoverMs: 300);
            primary.StartListening(() => wakeFired.Set());

            // 必须在独立线程模拟第二个进程（同一线程对 Windows Mutex 是可重入的）
            bool secondaryIsPrimary = true;
            var secondThread = new Thread(() =>
            {
                using var secondary = SingleInstanceGuard.AcquireOrSignal(testMutex, testWake, shutdownTakeoverMs: 300);
                secondaryIsPrimary = secondary.IsPrimaryInstance;
            });
            secondThread.Start();
            secondThread.Join(3000);
            var woken = wakeFired.Wait(2000);

            Check("单实例运行期二次启动自动唤醒已有主实例而非静默吞掉",
                primary.IsPrimaryInstance && !secondaryIsPrimary && woken,
                $"primary={primary.IsPrimaryInstance}, secondary={secondaryIsPrimary}, woken={woken}");

            primary.Dispose();

            // 模拟旧实例刚进入退出（无唤醒句柄，150ms 后释放互斥锁），新实例等待后顺利接管
            using var heldReady = new ManualResetEventSlim(false);
            var exitingThread = new Thread(() =>
            {
                using var m = new Mutex(initiallyOwned: true, name: testMutex);
                heldReady.Set();
                Thread.Sleep(150);
                m.ReleaseMutex();
            });
            exitingThread.Start();
            heldReady.Wait(1000);

            using var takeover = SingleInstanceGuard.AcquireOrSignal(testMutex, testWake, shutdownTakeoverMs: 1200);
            exitingThread.Join(1000);
            Check("旧实例退出收尾释放锁后新实例可在等待窗口内顺利接管启动",
                takeover.IsPrimaryInstance,
                $"takeover={takeover.IsPrimaryInstance}");
        }

        // 模拟前实例崩溃遗留 AbandonedMutex（线程持有锁后直接结束未 ReleaseMutex）
        var abandonedMutexName = $@"Local\Shima.Test.Abandoned.{testSuffix}";
        var abandonedWakeName = $@"Local\Shima.Test.AbandonedWake.{testSuffix}";
        using var abandonedReady = new ManualResetEventSlim(false);
        using var holdAbandonedAlive = new ManualResetEventSlim(false);
        // 先打开第二个句柄确保内核 Mutex 对象在崩溃线程退出后依然存活并处于 Abandoned 状态
        using var watcherHandle = new Mutex(initiallyOwned: false, name: abandonedMutexName);
        var crashThread = new Thread(() =>
        {
            var m = new Mutex(initiallyOwned: false, name: abandonedMutexName);
            m.WaitOne();
            abandonedReady.Set();
            holdAbandonedAlive.Wait(1000);
            GC.KeepAlive(m);
            // 刻意不调用 ReleaseMutex 即退出线程，制造系统级 AbandonedMutex
        });
        crashThread.Start();
        abandonedReady.Wait(1000);
        holdAbandonedAlive.Set();
        crashThread.Join(1000);
        using (var recovered = SingleInstanceGuard.AcquireOrSignal(abandonedMutexName, abandonedWakeName, shutdownTakeoverMs: 500))
        {
            Check("旧进程异常崩溃留下的遗弃互斥锁可被新实例安全接管",
                recovered.IsPrimaryInstance,
                $"recovered={recovered.IsPrimaryInstance}");
        }

        // ---- 8b. T12: 唤醒 ACK 握手与主实例未 ACK 退出时次实例接管 ----
        var ackTestMutex = $@"Local\Shima.Test.AckMutex.{testSuffix}";
        var ackTestWake = $@"Local\Shima.Test.AckWake.{testSuffix}";
        var ackTestAck = $@"Local\Shima.Test.AckEvent.{testSuffix}";
        using (var wakeHandled = new ManualResetEventSlim(false))
        {
            var wakeCount = 0;
            using var primary = SingleInstanceGuard.AcquireOrSignal(
                ackTestMutex,
                ackTestWake,
                shutdownTakeoverMs: 400,
                wakeAckEventName: ackTestAck,
                wakeAckTimeoutMs: 600);
            primary.StartListening(() =>
            {
                Interlocked.Increment(ref wakeCount);
                wakeHandled.Set();
            });

            var sec1Primary = true;
            var sec1CallbackReady = false;
            var t1 = new Thread(() =>
            {
                using var sec1 = SingleInstanceGuard.AcquireOrSignal(
                    ackTestMutex,
                    ackTestWake,
                    shutdownTakeoverMs: 400,
                    wakeAckEventName: ackTestAck,
                    wakeAckTimeoutMs: 600);
                sec1Primary = sec1.IsPrimaryInstance;
                sec1CallbackReady = wakeHandled.Wait(0);
            });
            t1.Start();
            var t1Done = t1.Join(3000);

            wakeHandled.Reset();
            var sec2Primary = true;
            var sec2CallbackReady = false;
            var t2 = new Thread(() =>
            {
                using var sec2 = SingleInstanceGuard.AcquireOrSignal(
                    ackTestMutex,
                    ackTestWake,
                    shutdownTakeoverMs: 400,
                    wakeAckEventName: ackTestAck,
                    wakeAckTimeoutMs: 600);
                sec2Primary = sec2.IsPrimaryInstance;
                sec2CallbackReady = wakeHandled.Wait(0);
            });
            t2.Start();
            var t2Done = t2.Join(3000);

            Check("T12 唤醒 ACK 握手成功：连续多次次实例唤醒后均返回非主实例且回调已执行",
                primary.IsPrimaryInstance && t1Done && t2Done
                && !sec1Primary && !sec2Primary
                && sec1CallbackReady && sec2CallbackReady
                && Volatile.Read(ref wakeCount) == 2,
                $"primary={primary.IsPrimaryInstance}, t1=({t1Done},{sec1Primary},{sec1CallbackReady}), t2=({t2Done},{sec2Primary},{sec2CallbackReady}), count={wakeCount}");
        }

        // 模拟主实例处于退出中（持有互斥锁与唤醒句柄但不回 ACK，收到唤醒后延迟释放锁）：次实例等满 ACK 超时后接管互斥锁而不双退或死锁
        var noAckMutex = $@"Local\Shima.Test.NoAckMutex.{testSuffix}";
        var noAckWake = $@"Local\Shima.Test.NoAckWake.{testSuffix}";
        var noAckEvent = $@"Local\Shima.Test.NoAckEvent.{testSuffix}";
        using (var primaryReady = new ManualResetEventSlim(false))
        {
            var wakeSignaled = false;
            var exitingPrimary = new Thread(() =>
            {
                using var m = new Mutex(initiallyOwned: true, name: noAckMutex);
                using var wake = new EventWaitHandle(initialState: false, mode: EventResetMode.AutoReset, name: noAckWake);
                primaryReady.Set();

                // 收到次实例唤醒信号但不发 ACK，等待超过 wakeAckTimeoutMs(120ms) 后再销毁句柄并释放锁
                wakeSignaled = wake.WaitOne(2000);
                Thread.Sleep(220);
                wake.Dispose();
                m.ReleaseMutex();
            });
            exitingPrimary.Start();
            primaryReady.Wait(1500);

            var secTakeover = false;
            var swNoAck = System.Diagnostics.Stopwatch.StartNew();
            var secThread = new Thread(() =>
            {
                using var sec = SingleInstanceGuard.AcquireOrSignal(
                    noAckMutex,
                    noAckWake,
                    shutdownTakeoverMs: 1500,
                    wakeAckEventName: noAckEvent,
                    wakeAckTimeoutMs: 120);
                secTakeover = sec.IsPrimaryInstance;
            });
            secThread.Start();
            var secDone = secThread.Join(3000);
            swNoAck.Stop();
            var primaryDone = exitingPrimary.Join(2000);

            Check("T12 主实例未发 ACK 退出释放互斥锁时，次实例等待 ACK 超时后成功接管且不死锁",
                secDone && primaryDone && wakeSignaled && secTakeover && swNoAck.ElapsedMilliseconds >= 180,
                $"secDone={secDone}, primaryDone={primaryDone}, wakeSignaled={wakeSignaled}, takeover={secTakeover}, elapsed={swNoAck.ElapsedMilliseconds}ms");
        }

        // 模拟主实例在 ACK 超时窗内迅速释放锁（不发 ACK）：WaitAny 立即感知互斥锁释放并接管
        var fastMutex = $@"Local\Shima.Test.FastNoAckMutex.{testSuffix}";
        var fastWake = $@"Local\Shima.Test.FastNoAckWake.{testSuffix}";
        var fastAck = $@"Local\Shima.Test.FastNoAckEvent.{testSuffix}";
        using (var fastReady = new ManualResetEventSlim(false))
        {
            var fastWakeSignaled = false;
            var fastExiting = new Thread(() =>
            {
                using var m = new Mutex(initiallyOwned: true, name: fastMutex);
                using var wake = new EventWaitHandle(initialState: false, mode: EventResetMode.AutoReset, name: fastWake);
                fastReady.Set();
                fastWakeSignaled = wake.WaitOne(2000);
                Thread.Sleep(20);
                wake.Dispose();
                m.ReleaseMutex();
            });
            fastExiting.Start();
            fastReady.Wait(1500);

            var fastTakeover = false;
            var swFast = System.Diagnostics.Stopwatch.StartNew();
            var fastSecThread = new Thread(() =>
            {
                using var sec = SingleInstanceGuard.AcquireOrSignal(
                    fastMutex,
                    fastWake,
                    shutdownTakeoverMs: 1500,
                    wakeAckEventName: fastAck,
                    wakeAckTimeoutMs: 1500);
                fastTakeover = sec.IsPrimaryInstance;
            });
            fastSecThread.Start();
            var fastSecDone = fastSecThread.Join(3000);
            swFast.Stop();
            var fastPrimaryDone = fastExiting.Join(2000);

            Check("T12 主实例未 ACK 但在超时前快速释放互斥锁时，次实例立即接管不空等",
                fastSecDone && fastPrimaryDone && fastWakeSignaled && fastTakeover && swFast.ElapsedMilliseconds < 1200,
                $"secDone={fastSecDone}, primaryDone={fastPrimaryDone}, wakeSignaled={fastWakeSignaled}, takeover={fastTakeover}, elapsed={swFast.ElapsedMilliseconds}ms");
        }

        // ---- 9. Diag.WriteCrash 在未开启 SHIMA_DIAG 时也能稳定落盘并轮转 ----
        var crashDir = Path.Combine(Path.GetTempPath(), $"shima-crash-{testSuffix}");
        try
        {
            var crashFile = Path.Combine(crashDir, "crash.log");
            Diag.WriteCrash("StartupTest", new InvalidOperationException("simulated-boom"), crashFile);
            var text = File.Exists(crashFile) ? File.ReadAllText(crashFile) : "";
            Check("常开崩溃日志在默认模式下正常写入异常堆栈与进程上下文",
                text.Contains("StartupTest") && text.Contains("InvalidOperationException") && text.Contains("simulated-boom"),
                $"len={text.Length}");

            // 写入 >256KB 后再次记录应触发 crash.log.1 轮转
            File.WriteAllText(crashFile, new string('x', 270_000));
            Diag.WriteCrash("RotateTest", "after-rotate", crashFile);
            var rotatedExists = File.Exists(crashFile + ".1");
            var newText = File.ReadAllText(crashFile);
            Check("崩溃日志超过 256KB 自动轮转且保留新记录",
                rotatedExists && newText.Contains("RotateTest") && newText.Length < 10_000,
                $"rotated={rotatedExists}, newLen={newText.Length}");
        }
        finally
        {
            try { if (Directory.Exists(crashDir)) Directory.Delete(crashDir, recursive: true); } catch { }
        }

        // ---- 10. AudioPulse 空闲超时保持会话常驻（防止 10ms 超时误断连引起频谱消失与胶囊闪烁）----
        using (var livePulse = new AudioPulse())
        {
            var stoppedRet = livePulse.SleepUnlessStopped(1);
            livePulse.Start();
            var runningTimeoutRet = livePulse.SleepUnlessStopped(5);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!livePulse.IsAvailable && string.IsNullOrEmpty(livePulse.LastError) && sw.ElapsedMilliseconds < 800)
            {
                Thread.Sleep(15);
            }

            var becameAvailable = livePulse.IsAvailable;
            var remainedStable = true;
            if (becameAvailable)
            {
                // 连续观察 260ms（跨越 20+ 次 10ms 空包等待），IsAvailable 必须全程保持 true 且不重建会话
                for (var i = 0; i < 13; i++)
                {
                    Thread.Sleep(20);
                    if (!livePulse.IsAvailable || livePulse.SessionStartCount != 1)
                    {
                        remainedStable = false;
                        break;
                    }
                }
            }

            livePulse.Stop();
            var afterStopRet = livePulse.SleepUnlessStopped(1);

            Check("AudioPulse 空闲等待超时不误断连，会话持续稳定无重连抖动",
                !stoppedRet && runningTimeoutRet && !afterStopRet
                && (!becameAvailable || (remainedStable && livePulse.SessionStartCount == 1)),
                $"stopped={stoppedRet}, run={runningTimeoutRet}, avail={becameAvailable}, stable={remainedStable}, starts={livePulse.SessionStartCount}, err={livePulse.LastError}");
        }

        // ---- 11. DesktopSession 隔离桌面防幽灵锁与 SingleInstanceGuard 桌面作用域后缀 ----
        var curDesktop = DesktopSession.GetCurrentDesktopName();
        Check("DesktopSession.IsInteractiveDesktopName 正确放行 Default/空值并拦截 exebox/Winlogon 隔离桌面",
            DesktopSession.IsInteractiveDesktopName("Default")
            && DesktopSession.IsInteractiveDesktopName("default")
            && DesktopSession.IsInteractiveDesktopName(null)
            && DesktopSession.IsInteractiveDesktopName("   ")
            && !DesktopSession.IsInteractiveDesktopName("exebox-T53SA23HX")
            && !DesktopSession.IsInteractiveDesktopName("Winlogon")
            && !DesktopSession.IsInteractiveDesktopName("Disconnect")
            && !string.IsNullOrWhiteSpace(curDesktop)
            && !curDesktop.Contains('\0'),
            $"curDesktop={curDesktop ?? "(null)"}");

        Check("DesktopSession.ShouldAllowProcessStartup 支持环境变量 1 显式放行且默认阻断非交互桌面",
            DesktopSession.ShouldAllowProcessStartup(desktopName: "Default", allowOverrideEnv: "0")
            && !DesktopSession.ShouldAllowProcessStartup(desktopName: "exebox-T53SA23HX", allowOverrideEnv: "0")
            && !DesktopSession.ShouldAllowProcessStartup(desktopName: "exebox-T53SA23HX", allowOverrideEnv: "")
            && DesktopSession.ShouldAllowProcessStartup(desktopName: "exebox-T53SA23HX", allowOverrideEnv: "1"),
            "ShouldAllowProcessStartup 判定不符合预期");

        var unscopedDefault = SingleInstanceGuard.BuildScopedName(SingleInstanceGuard.DefaultMutexName, "Default");
        var unscopedLower = SingleInstanceGuard.BuildScopedName(SingleInstanceGuard.DefaultMutexName, "default");
        var unscopedNull = SingleInstanceGuard.BuildScopedName(SingleInstanceGuard.DefaultMutexName, null);
        var scopedExebox = SingleInstanceGuard.BuildScopedName(SingleInstanceGuard.DefaultMutexName, "exebox-test");
        var scopedSanitized = SingleInstanceGuard.BuildScopedName(SingleInstanceGuard.DefaultWakeEventName, @"WinSta0\exebox:1");
        var unscopedAckDefault = SingleInstanceGuard.BuildScopedName(SingleInstanceGuard.DefaultWakeAckEventName, "Default");
        var scopedAckSanitized = SingleInstanceGuard.BuildScopedName(SingleInstanceGuard.DefaultWakeAckEventName, @"WinSta0\exebox:1");
        Check("SingleInstanceGuard.BuildScopedName 保持 Default 原名并为 exebox 等隔离桌面追加安全后缀",
            unscopedDefault == SingleInstanceGuard.DefaultMutexName
            && unscopedLower == SingleInstanceGuard.DefaultMutexName
            && unscopedNull == SingleInstanceGuard.DefaultMutexName
            && unscopedAckDefault == SingleInstanceGuard.DefaultWakeAckEventName
            && scopedExebox == $@"{SingleInstanceGuard.DefaultMutexName}.desk_exebox-test"
            && scopedSanitized == $@"{SingleInstanceGuard.DefaultWakeEventName}.desk_WinSta0_exebox_1"
            && scopedAckSanitized == $@"{SingleInstanceGuard.DefaultWakeAckEventName}.desk_WinSta0_exebox_1",
            $"default={unscopedDefault}, exebox={scopedExebox}, sanitized={scopedSanitized}, ack={scopedAckSanitized}");

        // ---- 12. 长卡片（6 行 Clipboard / AGY 额度）+ 右键工具栏同屏窗口高度防截断 ----
        {
            string? toolbarClipError = null;
            string toolbarDiag = "";
            bool shadowAndAutoCloseOk = false;
            string shadowAndAutoCloseDiag = "STA 未完成";
            var sta = new Thread(() =>
            {
                var tempDir = Path.Combine(Path.GetTempPath(), "Shima_ToolbarHeightTest_" + Guid.NewGuid().ToString("N"));
                Shima.IslandWindow? win = null;
                try
                {
                    Directory.CreateDirectory(tempDir);
                    if (System.Windows.Application.Current is null)
                    {
                        var app = new System.Windows.Application
                        {
                            ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown,
                        };
                        app.Resources["IconFont"] = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                        app.Resources["UiFont"] = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                    }

                    using var store = new ShelfStore(tempDir);
                    for (var i = 1; i <= 10; i++)
                    {
                        store.AddText($"Clipboard test item #{i} for tall shelf height");
                    }

                    win = new Shima.IslandWindow();
                    win.BindShelf(store);
                    win.BindViews(
                    [
                        new IslandView("\uE8D6", "Now playing", "media", () => null),
                        new IslandView("\uE753", "Rain", "weather", () => null),
                        new IslandView("\uE823", "Clock", "clock", () => null),
                        new IslandView("\uE83E", "Battery", "power", () => null),
                        new IslandView("\uE9D9", "AGY Quota", "agy-quota", () => null),
                        new IslandView("\uE8C8", "Clipboard", "shelf:clipboard", () => null, () => win.OpenShelf(ShelfMode.Clipboard)),
                        new IslandView("\uE8B7", "Files", "shelf:files", () => null, () => win.OpenShelf(ShelfMode.Files)),
                    ]);

                    // 场景 A：先开 6 行 Clipboard 撑高画布，再切到 AGY 额度卡，展开工具栏后再切回 6 行 Clipboard
                    win.OpenShelf(ShelfMode.Clipboard);
                    win.ShowAgyQuotaDemo(useLive: false);
                    win.SetToolbarOpen(true);
                    win.OpenShelf(ShelfMode.Clipboard);
                    win.UpdateToolbarPosition(298);

                    var requiredAfterSwitch = Math.Ceiling(win.ToolbarShift.Y + (win.Toolbar.Height * 1.12) + 4);
                    var heightAfterSwitch = win.Height;

                    // 场景 B：切到空 Files 再切回 6 行 Clipboard（工具栏保持打开）
                    win.OpenShelf(ShelfMode.Files);
                    win.OpenShelf(ShelfMode.Clipboard);
                    win.UpdateToolbarPosition(298);

                    var requiredAfterFiles = Math.Ceiling(win.ToolbarShift.Y + (win.Toolbar.Height * 1.12) + 4);
                    var heightAfterFiles = win.Height;

                    // 场景 C：工具栏打开时动态新增条目让卡片长高（模拟 2 行 -> 6 行）
                    win.SetToolbarOpen(false);
                    while (store.Clipboard.Count > 2) store.Remove(store.Clipboard[^1]);
                    win.OpenShelf(ShelfMode.Clipboard);
                    win.SetToolbarOpen(true);
                    for (var i = 1; i <= 8; i++) store.AddText($"New copied line {i}");
                    win.UpdateToolbarPosition(298);

                    var requiredAfterGrow = Math.Ceiling(win.ToolbarShift.Y + (win.Toolbar.Height * 1.12) + 4);
                    var heightAfterGrow = win.Height;

                    // 场景 D：模拟极端更高卡片（如 360px 弹簧过冲），UpdateToolbarPosition 兜底防裁切必须同步托高窗口
                    win.UpdateToolbarPosition(360);
                    var requiredExtreme = Math.Ceiling(win.ToolbarShift.Y + (win.Toolbar.Height * 1.12) + 4);
                    var heightExtreme = win.Height;

                    toolbarDiag = $"A:{heightAfterSwitch:F1}/{requiredAfterSwitch:F1}, B:{heightAfterFiles:F1}/{requiredAfterFiles:F1}, C:{heightAfterGrow:F1}/{requiredAfterGrow:F1}, D:{heightExtreme:F1}/{requiredExtreme:F1}";

                    if (heightAfterSwitch < requiredAfterSwitch
                        || heightAfterFiles < requiredAfterFiles
                        || heightAfterGrow < requiredAfterGrow
                        || heightExtreme < requiredExtreme)
                    {
                        toolbarClipError = $"窗口高度不足以容纳工具栏 ({toolbarDiag})";
                    }

                    // 场景 E：投影包在 Canvas 内且左右内缩无灰耳 + 真实光标离场自动收回工具栏并停表
                    var shadowBounds = win.ToolbarShadow.Data?.Bounds ?? System.Windows.Rect.Empty;
                    var shadowOk = win.ToolbarShadow.Parent is System.Windows.Controls.Canvas
                        && !shadowBounds.IsEmpty
                        && shadowBounds.Left >= 0.5
                        && shadowBounds.Right <= win.Toolbar.Width - 0.5
                        && shadowBounds.Bottom <= win.Toolbar.Height + 3.0;

                    static void PumpDispatcherMs(int ms)
                    {
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
                        {
                            Interval = TimeSpan.FromMilliseconds(ms),
                        };
                        timer.Tick += (_, _) =>
                        {
                            timer.Stop();
                            frame.Continue = false;
                        };
                        timer.Start();
                        System.Windows.Threading.Dispatcher.PushFrame(frame);
                    }

                    var centerX = win.IslandScaleRoot.Width > 0 ? win.IslandScaleRoot.Width * 0.5 : 440.0;
                    var cursorPoint = new System.Windows.Point(centerX, win.ToolbarShift.Y + (win.Toolbar.Height * 0.5));
                    win.ToolbarAutoCloseDelayMsForTest = 120;
                    win.CursorPositionOverrideForTest = () => cursorPoint;
                    win.SetToolbarOpen(false);
                    win.SetToolbarOpen(true);
                    win.UpdateToolbarPosition(298);
                    cursorPoint = new System.Windows.Point(centerX, win.ToolbarShift.Y + (win.Toolbar.Height * 0.5));

                    // 光标在工具栏内 -> 保持打开与轮询计时器运行
                    PumpDispatcherMs(320);
                    var keptOnToolbar = win.IsToolbarOpenForTest && win.IsToolbarCloseTimerEnabledForTest;

                    // 光标移入岛体 -> 仍保持打开与轮询计时器运行
                    cursorPoint = new System.Windows.Point(centerX, 20.0);
                    PumpDispatcherMs(320);
                    var keptOnIsland = win.IsToolbarOpenForTest && win.IsToolbarCloseTimerEnabledForTest;

                    // 光标移出岛体与工具栏之外（无 MouseLeave）-> 自动收回并停表
                    cursorPoint = new System.Windows.Point(20.0, 520.0);
                    for (var step = 0; step < 15 && win.IsToolbarOpenForTest; step++)
                        PumpDispatcherMs(120);

                    var autoClosed = !win.IsToolbarOpenForTest && !win.IsToolbarCloseTimerEnabledForTest;

                    shadowAndAutoCloseOk = shadowOk && keptOnToolbar && keptOnIsland && autoClosed;
                    shadowAndAutoCloseDiag = $"shadow={shadowOk}({shadowBounds.Left:F1},{shadowBounds.Right:F1}/{win.Toolbar.Width:F1},{shadowBounds.Bottom:F1}/{win.Toolbar.Height:F1}), onToolbar={keptOnToolbar}, onIsland={keptOnIsland}, autoClosed={autoClosed}";
                }
                catch (Exception ex)
                {
                    toolbarClipError ??= ex.ToString();
                    shadowAndAutoCloseDiag = ex.ToString();
                }
                finally
                {
                    if (win is not null)
                    {
                        win.CursorPositionOverrideForTest = null;
                        try { win.Close(); } catch { }
                    }
                    try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join(20000);

            Check("长中转卡（6 行 Clipboard）与右键工具栏切换/增长时窗口高度完整容纳工具栏与阴影（不截断）",
                toolbarClipError is null && !string.IsNullOrEmpty(toolbarDiag),
                toolbarClipError ?? "STA 线程超时");
            Check("右键工具栏无底角灰耳投影（Canvas 内缩几何）+ 真实光标离场自动收回与空闲停表",
                shadowAndAutoCloseOk,
                shadowAndAutoCloseDiag);
        }

        // ---- 13. AirPodsIconLoader 4 MB JSON 读取上限保护 ----
        {
            var iconDir = Path.Combine(Path.GetTempPath(), $"shima-airpods-icon-limit-{testSuffix}");
            try
            {
                Directory.CreateDirectory(iconDir);
                var iconPath = Path.Combine(iconDir, "airpods_icons.json");
                var validIconJson = """{"left":"M 0,0 L 1,1","right":"M 2,2 L 3,3","case":"M 4,4 L 5,5"}""";

                static void WritePaddedIconJson(string path, string prefixJson, long totalBytes)
                {
                    var prefix = System.Text.Encoding.UTF8.GetBytes(prefixJson);
                    using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                    fs.Write(prefix, 0, prefix.Length);
                    var remaining = totalBytes - prefix.Length;
                    if (remaining > 0)
                    {
                        var pad = new byte[64 * 1024];
                        Array.Fill(pad, (byte)' ');
                        while (remaining > 0)
                        {
                            var chunk = (int)Math.Min(pad.Length, remaining);
                            fs.Write(pad, 0, chunk);
                            remaining -= chunk;
                        }
                    }
                }

                WritePaddedIconJson(iconPath, validIconJson, (long)AirPodsIconLoader.MaxJsonFileBytes + 1);
                var freshLoader = new AirPodsIconLoader();
                var freshOver = freshLoader.TryReload([iconPath]);

                WritePaddedIconJson(iconPath, validIconJson, AirPodsIconLoader.MaxJsonFileBytes);
                var t0 = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(iconPath, t0);
                var warmLoader = new AirPodsIconLoader();
                var exactLoad = warmLoader.TryReload([iconPath]);

                WritePaddedIconJson(iconPath, """{"left":"M 9,9 L 10,10"}""", (long)AirPodsIconLoader.MaxJsonFileBytes + 1);
                File.SetLastWriteTimeUtc(iconPath, t0.AddSeconds(5));
                var warmOver = warmLoader.TryReload([iconPath]);

                File.WriteAllText(iconPath, """{"left":"M 7,7 L 8,8"}""");
                File.SetLastWriteTimeUtc(iconPath, t0.AddSeconds(10));
                var recovered = warmLoader.TryReload([iconPath]);

                Check("AirPodsIconLoader 拒绝超过 4 MB 的 JSON（零异常且保留既有有效缓存），恰好 4 MB 正常加载",
                    !freshOver.Changed && !freshOver.RevertedToDefault && freshOver.LeftPathData is null
                    && exactLoad.Changed && !exactLoad.RevertedToDefault && exactLoad.LeftPathData == "M 0,0 L 1,1"
                    && !warmOver.Changed && !warmOver.RevertedToDefault && warmOver.LeftPathData is null
                    && recovered.Changed && recovered.LeftPathData == "M 7,7 L 8,8",
                    $"freshOver=({freshOver.Changed},{freshOver.LeftPathData}), exact=({exactLoad.Changed},{exactLoad.LeftPathData}), warmOver=({warmOver.Changed},{warmOver.LeftPathData}), rec=({recovered.Changed},{recovered.LeftPathData})");
            }
            finally
            {
                try { if (Directory.Exists(iconDir)) Directory.Delete(iconDir, recursive: true); } catch { }
            }
        }

        // ---- 14. TaskExtensions.SafeFireAndForget 异常观测与非故障路径零副作用 ----
        {
            var marker = $"sff-{testSuffix}";
            var logGate = new Lock();
            var loggedLines = new List<string>();
            using var asyncFaultObserved = new ManualResetEventSlim(false);
            var unobservedHits = 0;

            EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, args) =>
            {
                var flattened = args.Exception.Flatten();
                if (flattened.InnerExceptions.Any(ex => ex.Message.Contains(marker, StringComparison.Ordinal)))
                {
                    Interlocked.Increment(ref unobservedHits);
                    args.SetObserved();
                }
            };

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static void DispatchSyncFault(string msg)
                => Task.FromException(new InvalidOperationException(msg)).SafeFireAndForget("sync-fault");

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static void DispatchAsyncFault(TaskCompletionSource tcs)
                => tcs.Task.SafeFireAndForget("async-fault");

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static void DispatchOceFault(string msg)
                => Task.FromException(new OperationCanceledException(msg)).SafeFireAndForget("oce-fault");

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static void DispatchBlankCtxFault(string msg)
                => Task.FromException(new InvalidDataException(msg)).SafeFireAndForget("   ");

            TaskScheduler.UnobservedTaskException += onUnobserved;
            Shima.Core.TaskExtensions.LogHookForTest = line =>
            {
                lock (logGate)
                {
                    loggedLines.Add(line);
                }
                if (line.Contains("async-fault", StringComparison.Ordinal))
                    asyncFaultObserved.Set();
            };

            try
            {
                Task? nullTask = null;
                nullTask.SafeFireAndForget("null-ctx");
                Task.CompletedTask.SafeFireAndForget("completed-ctx");

                var okTcs = new TaskCompletionSource();
                okTcs.Task.SafeFireAndForget("async-ok");
                okTcs.SetResult();

                var preCanceled = Task.FromCanceled(new CancellationToken(canceled: true));
                preCanceled.SafeFireAndForget("pre-canceled");

                using var cts = new CancellationTokenSource();
                var asyncCanceled = Task.Delay(Timeout.InfiniteTimeSpan, cts.Token);
                asyncCanceled.SafeFireAndForget("async-canceled");
                cts.Cancel();

                SpinWait.SpinUntil(() => okTcs.Task.IsCompleted && asyncCanceled.IsCompleted, 1000);

                DispatchSyncFault($"sync-{marker}");
                DispatchOceFault($"oce-{marker}");
                DispatchBlankCtxFault($"blank-{marker}");

                var asyncTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                DispatchAsyncFault(asyncTcs);
                asyncTcs.SetException(new InvalidOperationException($"async-{marker}"));

                var asyncLoggedInTime = asyncFaultObserved.Wait(3000);

                // 确保在释放栈帧引用后触发 GC + Finalizer，验证异常确实已被观测而不触发 UnobservedTaskException
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                List<string> snapshot;
                lock (logGate) snapshot = [.. loggedLines];

                var hasSyncLog = snapshot.Any(l => l == $"[async] sync-fault: InvalidOperationException - sync-{marker}");
                var hasAsyncLog = snapshot.Any(l => l == $"[async] async-fault: InvalidOperationException - async-{marker}");
                var hasBlankLog = snapshot.Any(l => l == $"[async] unknown: InvalidDataException - blank-{marker}");
                var noOceOrOkLogs = snapshot.Count == 3;

                Check("SafeFireAndForget 安全处理 null/成功/取消任务，并将同步与异步故障写入诊断上下文且不泄漏 UnobservedTaskException",
                    asyncLoggedInTime && hasSyncLog && hasAsyncLog && hasBlankLog && noOceOrOkLogs && Volatile.Read(ref unobservedHits) == 0,
                    $"inTime={asyncLoggedInTime}, sync={hasSyncLog}, async={hasAsyncLog}, blank={hasBlankLog}, count={snapshot.Count}, unobserved={unobservedHits}, logs=[{string.Join(" | ", snapshot)}]");
            }
            finally
            {
                Shima.Core.TaskExtensions.LogHookForTest = null;
                TaskScheduler.UnobservedTaskException -= onUnobserved;
            }
        }

        RunClipboardChecks(Check);

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    // 仅模拟窗口、序号、剪贴板内容和按键，不调用任何系统剪贴板或前台窗口 API。
    private static void RunClipboardChecks(Action<string, bool, string> check)
    {
        var target = new Shima.ShelfPasteTarget(11, 12, 13);
        var live = target;
        nint self = 21, other = 31, foreground = target.Window;
        uint sequence = 42;
        int sent = 0, restores = 0;
        bool Prepare(bool restoreResult = true, bool regainFocus = true) =>
            target.TryPrepare(self, () => foreground, _ => live, window =>
            {
                restores++;
                if (regainFocus) foreground = window;
                return restoreResult;
            });
        bool Send(uint expected = 42) =>
            target.TrySend(expected, () => foreground, _ => live, () => sequence, () => sent++);

        check("S02 原目标和剪贴板序号未变时只投递一次",
            Prepare() && Send() && sent == 1 && restores == 0, "正常投递或前台恢复次数有误");
        foreground = self;
        check("S02 岛体抢焦点后仅可在还原成功且核实前台后投递",
            Prepare() && Send() && sent == 2 && restores == 1, "未正确恢复原窗口");
        foreground = self;
        check("S02 恢复返回失败或返回成功但未取得前台时均取消",
            !Prepare(false, false) && !Prepare(true, false) && restores == 3, "误判为恢复成功");
        foreground = other;
        check("S02 其他窗口已取得焦点时不强行抢回",
            !Prepare() && restores == 3, "抢回了其他窗口的前台");
        foreground = target.Window;
        var ready = Prepare();
        foreground = other;
        check("S02 延迟期间切换窗口取消按键",
            ready && !Send() && sent == 2, "向新窗口投递了按键");
        foreground = target.Window;
        live = default;
        var destroyed = !Send();
        live = target with { Process = 99 };
        var reused = !Send();
        live = target with { Thread = 99 };
        check("S02 原窗口销毁、句柄被其他进程或线程复用均取消按键",
            destroyed && reused && !Send() && sent == 2, "已失效的目标仍可投递");
        live = target;
        sequence++;
        var changed = !Send();
        sequence = 0;
        check("S02 剪贴板被替换或序号不可用时取消按键",
            changed && !Send() && !Send(0) && sent == 2, "向原窗口粘贴了未核实的内容");

        var pixel = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, new byte[] { 1, 2, 3, 255 }, 4);
        pixel.Freeze();
        foreach (var (kind, content) in new[]
        {
            ("文本", new ClipboardSnapshot(Text: "sample")),
            ("图片", new ClipboardSnapshot(Image: pixel)),
            ("文件", new ClipboardSnapshot(Files: ["sample.txt"])),
        })
        {
            uint version = 1;
            int reads = 0;
            var results = new List<(uint Version, ClipboardSnapshot Content)>();
            void Publish(uint seq, ClipboardSnapshot data) => results.Add((seq, data));

            // 第一版允许记录，取正文时被带禁止标记的第二版替换。绝不能沿用第一版的许可。
            ClipboardSnapshot.ReadStable(() => version, () => version == 2,
                () => { reads++; version = 2; return content; }, Publish);
            check($"S18 读取{kind}时换成隐私内容，只提交不含正文的排除标记",
                reads == 1 && results.Count == 1 && results[0] == (2u, new ClipboardSnapshot(Excluded: true)),
                $"读取 {reads} 次，提交 {results.Count} 次");

            results.Clear();
            ClipboardSnapshot.ReadStable(() => version, () => false, () => content, Publish);
            check($"S18 稳定的普通{kind}可正常提交",
                results.Count == 1 && results[0] == (version, content), "缺失或错误的快照");
        }

        uint revision = 1;
        int flags = 0, bodies = 0, commits = 0;
        ClipboardSnapshot.ReadStable(() => revision, () => { flags++; revision++; return false; },
            () => { bodies++; return default; }, (_, _) => commits++);
        check("S18 读取标记时持续变化，三次后放弃且不读取正文",
            flags == 3 && bodies == 0 && commits == 0, $"检查 {flags} 次，读取 {bodies} 次，提交 {commits} 次");
        ClipboardSnapshot.ReadStable(() => 0, () => { flags++; return false; },
            () => { bodies++; return default; }, (_, _) => commits++);
        check("S18 零序号不读取也不提交",
            flags == 3 && bodies == 0 && commits == 0, "读取了无法核验的快照");
    }
}
