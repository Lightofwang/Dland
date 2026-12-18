using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using Shima.Contracts;
using Shima;
using Shima.Core;
using Shima.Interop;
using Shima.Providers;
using Endpoint = Shima.Core.AudioDeviceService.AudioEndpointInfo;
using FormFactor = Shima.Core.AudioDeviceService.EndpointFormFactor;

namespace WeatherProbe;

public static class AudioDeviceTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 音频输出切换与麦克风活跃检测自检 ===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        var deadline = new AudioDeviceService.RefreshDeadline();
        Check("端点通知已注册时切换麦克风轮询间隔不会提前触发全量刷新",
            deadline.TakeIfDue(100, true)
            && !Enumerable.Range(1, 29).Any(i => deadline.TakeIfDue(100 + 2000 * i, true))
            && !deadline.TakeIfDue(60_099, true)
            && deadline.TakeIfDue(60_100, true), "应每 60 秒兜底");
        Check("长时间挂起后只补一次，下一次从恢复时刻算起",
            deadline.TakeIfDue(721_000, true) && !deadline.TakeIfDue(721_001, true)
            && deadline.TakeIfDue(781_000, true), "发生追赶或错过截止点");
        deadline = default;
        Check("重启后未注册端点通知仍按 6 秒兜底",
            deadline.TakeIfDue(100, false) && !deadline.TakeIfDue(6099, false)
            && deadline.TakeIfDue(6100, false), "旧截止时间泄漏");

        // ---- 1. COM 结构布局与接口契约校验 ----
        var pvSize = Marshal.SizeOf<AudioInterop.PropVariant>();
        Check("x64 PropVariant 布局精确为 24 字节",
            pvSize == 24,
            $"actual={pvSize}");

        var pkey = AudioInterop.PKEY_Device_FriendlyName;
        Check("PKEY_Device_FriendlyName GUID/PID 与 Windows SDK 一致",
            pkey.fmtid == new Guid("a45c254e-df1c-4efd-8020-67d146a850e0") && pkey.pid == 14,
            $"fmtid={pkey.fmtid}, pid={pkey.pid}");

        // 仅验证 CPolicyConfigClient -> IPolicyConfig 可 QI 实例化，严禁调用 SetDefaultEndpoint
        bool policyConfigAvailable = false;
        string policyConfigErr = "";
        object? policyObj = null;
        try
        {
            policyObj = new AudioInterop.CPolicyConfigClient();
            policyConfigAvailable = policyObj is AudioInterop.IPolicyConfig;
        }
        catch (Exception ex)
        {
            policyConfigErr = $"{ex.GetType().Name}: 0x{ex.HResult:X8}";
        }
        finally
        {
            if (policyObj is not null && Marshal.IsComObject(policyObj))
                Marshal.ReleaseComObject(policyObj);
        }
        Check("CPolicyConfigClient 可实例化并支持 IPolicyConfig（只读 QI，不改动默认设备）",
            policyConfigAvailable,
            policyConfigErr);

        // ---- 2. 纯函数 SelectOutputState 分类与配对逻辑 ----
        var epSpeakerEn = new AudioDeviceService.AudioEndpointInfo("ep-spk-en", "Speakers (Realtek(R) Audio)");
        var epAirPodsStereo = new AudioDeviceService.AudioEndpointInfo("ep-ap-st", "Headphones (AirPods Pro Stereo)");
        var epAirPodsHf = new AudioDeviceService.AudioEndpointInfo("ep-ap-hf", "Headset (AirPods Pro Hands-Free AG Audio)");

        // 2a. Speaker + AirPods Stereo + Hands-Free -> 优先选 Stereo 跳过 Hands-Free
        var s1 = AudioDeviceService.SelectOutputState(
            [epSpeakerEn, epAirPodsHf, epAirPodsStereo],
            epSpeakerEn.Id);
        Check("Speaker + AirPods Stereo + Hands-Free：无论顺序如何都优先选 Stereo 跳过 Hands-Free",
            s1.CurrentId == epSpeakerEn.Id
            && !s1.IsAirPodsActive
            && s1.CanSwitch
            && s1.TargetId == epAirPodsStereo.Id
            && s1.TargetName == epAirPodsStereo.FriendlyName
            && s1.TargetIsAirPods,
            $"state={s1}");

        // 2b. 从 AirPods Stereo 切回 Speaker，不误切到 Hands-Free
        var s2 = AudioDeviceService.SelectOutputState(
            [epSpeakerEn, epAirPodsHf, epAirPodsStereo],
            epAirPodsStereo.Id);
        Check("AirPods Stereo 切回 Built-in Speaker（不误切到 Hands-Free AG Audio）",
            s2.CurrentId == epAirPodsStereo.Id
            && s2.IsAirPodsActive
            && s2.CanSwitch
            && s2.TargetId == epSpeakerEn.Id
            && !s2.TargetIsAirPods,
            $"state={s2}");

        // 2c. 中文 Windows 命名：扬声器 (Realtek...) <-> User 的 AirPods
        var epSpeakerZh = new AudioDeviceService.AudioEndpointInfo("ep-spk-zh", "扬声器 (Realtek(R) Audio)");
        var epAirPodsZh = new AudioDeviceService.AudioEndpointInfo("ep-ap-zh", "耳机 (User 的 AirPods)");
        var epAirPodsZhHf = new AudioDeviceService.AudioEndpointInfo("ep-ap-zh-hf", "头戴式耳机 (User 的 AirPods Hands-Free AG Audio)");

        var zhToAirPods = AudioDeviceService.SelectOutputState(
            [epSpeakerZh, epAirPodsZhHf, epAirPodsZh],
            epSpeakerZh.Id,
            knownAirPodsName: "User 的 AirPods");
        var zhToSpeaker = AudioDeviceService.SelectOutputState(
            [epSpeakerZh, epAirPodsZhHf, epAirPodsZh],
            epAirPodsZh.Id,
            knownAirPodsName: "User 的 AirPods");
        Check("中文 Windows 命名双向配对（扬声器 <-> User 的 AirPods）",
            !zhToAirPods.IsAirPodsActive && zhToAirPods.CanSwitch
            && zhToAirPods.TargetId == epAirPodsZh.Id && zhToAirPods.TargetIsAirPods
            && zhToSpeaker.IsAirPodsActive && zhToSpeaker.CanSwitch
            && zhToSpeaker.TargetId == epSpeakerZh.Id && !zhToSpeaker.TargetIsAirPods,
            $"toAP={zhToAirPods} | toSpk={zhToSpeaker}");

        // 2d. 改名后的 AirPods 通过 AirPodsService 提供的友好名识别
        var epSurfaceSpk = new AudioDeviceService.AudioEndpointInfo("ep-surf", "Speakers (Surface Audio)");
        var epRenamedPod = new AudioDeviceService.AudioEndpointInfo("ep-renamed", "Audio (SilverPod Stereo)");
        var renamedState = AudioDeviceService.SelectOutputState(
            [epSurfaceSpk, epRenamedPod],
            epSurfaceSpk.Id,
            knownAirPodsName: "SilverPod");
        Check("改名 AirPods 可借助 AirPodsService 友好名识别为 AirPods 目标",
            renamedState.CanSwitch && renamedState.TargetId == epRenamedPod.Id && renamedState.TargetIsAirPods,
            $"state={renamedState}");

        // 2e. 单设备不可切换
        var single = AudioDeviceService.SelectOutputState([epSpeakerZh], epSpeakerZh.Id);
        Check("仅有一个活跃输出端点时 CanSwitch=false",
            single.CurrentId == epSpeakerZh.Id
            && !single.IsAirPodsActive
            && !single.CanSwitch
            && single.TargetId is null
            && single.TargetName is null
            && !single.TargetIsAirPods,
            $"state={single}");

        // 2f. 无 AirPods 时双非耳机设备兜底切换（Speaker <-> 外接显示器 HDMI 音频）
        var epMonitor = new AudioDeviceService.AudioEndpointInfo("ep-hdmi", "DELL U2720Q (Intel(R) Display Audio)");
        var fbToMonitor = AudioDeviceService.SelectOutputState([epSpeakerZh, epMonitor], epSpeakerZh.Id);
        var fbToSpeaker = AudioDeviceService.SelectOutputState([epSpeakerZh, epMonitor], epMonitor.Id);
        Check("无 AirPods 时双输出端点兜底互切（TargetIsAirPods=false）",
            fbToMonitor.CanSwitch && fbToMonitor.TargetId == epMonitor.Id && !fbToMonitor.TargetIsAirPods
            && fbToSpeaker.CanSwitch && fbToSpeaker.TargetId == epSpeakerZh.Id && !fbToSpeaker.TargetIsAirPods,
            $"toMon={fbToMonitor} | toSpk={fbToSpeaker}");

        // 2g. 仅存 Hands-Free 耳机 + Speaker 时仍可降级配对；但仅存 AirPods Stereo + Hands-Free 无扬声器时拒绝降级切向 Hands-Free
        var onlyHfPair = AudioDeviceService.SelectOutputState([epSpeakerEn, epAirPodsHf], epSpeakerEn.Id);
        var onlyStAndHf = AudioDeviceService.SelectOutputState([epAirPodsStereo, epAirPodsHf], epAirPodsStereo.Id);
        Check("仅剩 Hands-Free 时可与 Speaker 配对；无扬声器时拒绝从 Stereo 降级切向 Hands-Free",
            onlyHfPair.CanSwitch && onlyHfPair.TargetId == epAirPodsHf.Id && onlyHfPair.TargetIsAirPods
            && !onlyStAndHf.CanSwitch && onlyStAndHf.TargetId is null,
            $"onlyHf={onlyHfPair} | onlyStAndHf={onlyStAndHf}");

        // 2h. 空列表不抛异常
        var empty = AudioDeviceService.SelectOutputState([], null);
        Check("空端点列表安全返回不可切换快照",
            !empty.CanSwitch && empty.CurrentId is null && empty.CurrentName == "" && !empty.IsAirPodsActive,
            $"state={empty}");

        CheckEndpointTypes(Check);
        CheckVolumeCallbacks(Check);
        CheckRoleSwitches(Check);
        CheckAutoSwitchOnHeadphoneConnect(Check);

        // ---- 3. 实机只读 CoreAudio 冒烟校验（不修改任何系统默认设备，不打印敏感设备名称）----
        bool liveOk = false;
        string liveDetail = "";
        try
        {
            var (beforeEndpoints, beforeDefaultId) = AudioDeviceService.EnumerateActiveRenderEndpoints();

            using var svc = new AudioDeviceService();
            svc.RefreshNow();
            var snap1 = svc.CurrentOutput;
            var mic1 = svc.IsMicrophoneInUse;

            svc.Start();
            Thread.Sleep(50);
            svc.RefreshNow();
            var snap2 = svc.CurrentOutput;
            var mic2 = svc.IsMicrophoneInUse;
            svc.Stop();

            var (_, afterDefaultId) = AudioDeviceService.EnumerateActiveRenderEndpoints();

            bool unchangedDefault = string.Equals(beforeDefaultId, afterDefaultId, StringComparison.OrdinalIgnoreCase);
            string category = snap2.CurrentId is null
                ? "None"
                : (snap2.IsAirPodsActive ? "AirPods/Headphones" : "Speaker/Other");

            Console.WriteLine(
                $"    [Live ReadOnly] activeRenderCount={beforeEndpoints.Count}, category={category}, " +
                $"canSwitch={snap2.CanSwitch}, targetIsAirPods={snap2.TargetIsAirPods}, micInUse={mic2}");

            liveOk = beforeEndpoints.Count >= 0
                && snap1 is not null
                && snap2 is not null
                && unchangedDefault
                && (mic1 == true || mic1 == false);
            liveDetail = $"count={beforeEndpoints.Count}, defaultUnchanged={unchangedDefault}";
        }
        catch (Exception ex)
        {
            liveDetail = $"{ex.GetType().Name}: {ex.Message}";
        }

        Check("实机只读 CoreAudio 枚举 + 麦克风状态检测 + 启停释放无崩溃且默认设备未变更",
            liveOk,
            liveDetail);

        // ---- 4. 异步输出切换：STA 线程调用不阻塞、MTA 线程执行、事件/UI Dispatcher 更新与异常安全 ----
        {
            string? staErr = null;
            bool staStartedOnSta = false;
            bool returnedBeforeGate = false;
            bool ranOnMta = false;
            bool ranOnOtherThread = false;
            bool completedResultOk = false;
            bool stateUpdatedOk = false;
            bool eventFiredOk = false;
            bool cancelRespectedOk = false;
            bool syncCompatOk = false;
            long returnElapsedMs = -1;

            var sta = new Thread(() =>
            {
                using var mtaEntered = new ManualResetEventSlim(false);
                using var allowFinish = new ManualResetEventSlim(false);
                try
                {
                    staStartedOnSta = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;
                    int staThreadId = Environment.CurrentManagedThreadId;

                    var speaker = new AudioDeviceService.AudioEndpointInfo("ep-spk-async", "Speakers (Test)");
                    var airpods = new AudioDeviceService.AudioEndpointInfo("ep-ap-async", "Headphones (AirPods Pro Stereo)");
                    var initial = AudioDeviceService.SelectOutputState([speaker, airpods], speaker.Id);
                    var switched = AudioDeviceService.SelectOutputState([speaker, airpods], airpods.Id);

                    ApartmentState? workerApt = null;
                    int workerThreadId = -1;
                    int invocationCount = 0;

                    using var svc = new AudioDeviceService(
                        () =>
                        {
                            Interlocked.Increment(ref invocationCount);
                            workerApt = Thread.CurrentThread.GetApartmentState();
                            workerThreadId = Environment.CurrentManagedThreadId;
                            mtaEntered.Set();
                            allowFinish.Wait(5000);
                            return (true, airpods.FriendlyName, switched);
                        },
                        initialOutput: initial);

                    var eventStates = new List<AudioOutputState>();
                    svc.OutputChanged += s =>
                    {
                        lock (eventStates) eventStates.Add(s);
                    };

                    var sw = Stopwatch.StartNew();
                    var pendingTask = svc.TryToggleOutputAsync();
                    sw.Stop();
                    returnElapsedMs = sw.ElapsedMilliseconds;
                    bool notDoneImmediately = !pendingTask.IsCompleted;

                    bool enteredInFlight = mtaEntered.Wait(5000);
                    bool stillInFlightAtGate = !pendingTask.IsCompleted;
                    returnedBeforeGate = notDoneImmediately && enteredInFlight && stillInFlightAtGate;
                    ranOnMta = workerApt == ApartmentState.MTA;
                    ranOnOtherThread = workerThreadId != -1 && workerThreadId != staThreadId;

                    allowFinish.Set();
                    if (!pendingTask.Wait(5000))
                        throw new TimeoutException("TryToggleOutputAsync 在门闩放行后超时未完成");

                    var (success, switchedToName) = pendingTask.Result;
                    completedResultOk = success && switchedToName == airpods.FriendlyName;
                    stateUpdatedOk = svc.CurrentOutput == switched;

                    lock (eventStates)
                    {
                        eventFiredOk = eventStates.Count == 1 && eventStates[0] == switched;
                    }

                    using var cts = new CancellationTokenSource();
                    cts.Cancel();
                    var cancelledTask = svc.TryToggleOutputAsync(cts.Token);
                    cancelRespectedOk = cancelledTask.IsCanceled && Volatile.Read(ref invocationCount) == 1;

                    // 保留同步 TryToggleOutput 兼容路径：仍可在 STA 调用后在 MTA 线程完成切换
                    ApartmentState? syncApt = null;
                    using var syncSvc = new AudioDeviceService(
                        () =>
                        {
                            syncApt = Thread.CurrentThread.GetApartmentState();
                            return (true, speaker.FriendlyName, initial);
                        },
                        initialOutput: switched);
                    bool syncOk = syncSvc.TryToggleOutput(out var syncSwitchedName);
                    syncCompatOk = syncOk
                        && syncSwitchedName == speaker.FriendlyName
                        && syncApt == ApartmentState.MTA
                        && syncSvc.CurrentOutput == initial;
                }
                catch (Exception ex)
                {
                    staErr = ex.ToString();
                }
                finally
                {
                    allowFinish.Set();
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            if (!sta.Join(15_000))
                staErr = "STA 异步服务测试线程超时";

            Check("TryToggleOutputAsync 在 STA 线程不阻塞返回、在 MTA 执行并完整更新状态/事件与取消语义",
                staErr is null
                && staStartedOnSta
                && returnedBeforeGate
                && ranOnMta
                && ranOnOtherThread
                && completedResultOk
                && stateUpdatedOk
                && eventFiredOk
                && cancelRespectedOk
                && syncCompatOk,
                staErr ?? $"sta={staStartedOnSta}, nonBlocking={returnedBeforeGate}(retMs={returnElapsedMs}), mta={ranOnMta}, diffThread={ranOnOtherThread}, result={completedResultOk}, state={stateUpdatedOk}, event={eventFiredOk}, cancel={cancelRespectedOk}, sync={syncCompatOk}");
        }

        {
            string? uiErr = null;
            bool uiNonBlockingOk = false;
            bool uiMtaOk = false;
            bool uiDebounceOk = false;
            bool uiVisualUpdatedOk = false;
            bool uiExceptionRecoveredOk = false;

            var sta = new Thread(() =>
            {
                using var mtaStarted = new ManualResetEventSlim(false);
                using var allowFinish = new ManualResetEventSlim(false);
                try
                {
                    if (Application.Current is null)
                    {
                        var app = new Application
                        {
                            ShutdownMode = ShutdownMode.OnExplicitShutdown,
                        };
                        app.Resources["IconFont"] = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                        app.Resources["UiFont"] = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                    }
                    else
                    {
                        Application.Current.Resources["IconFont"] ??= new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                        Application.Current.Resources["UiFont"] ??= new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                    }

                    SynchronizationContext.SetSynchronizationContext(
                        new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

                    var speaker = new AudioDeviceService.AudioEndpointInfo("ep-spk-ui", "Speakers (Test)");
                    var airpods = new AudioDeviceService.AudioEndpointInfo("ep-ap-ui", "Headphones (AirPods Pro Stereo)");
                    var initial = AudioDeviceService.SelectOutputState([speaker, airpods], speaker.Id);
                    var switched = AudioDeviceService.SelectOutputState([speaker, airpods], airpods.Id);

                    ApartmentState? workerApt = null;
                    int workerThreadId = -1;
                    int callCount = 0;
                    int uiThreadId = Environment.CurrentManagedThreadId;

                    using var svc = new AudioDeviceService(
                        () =>
                        {
                            Interlocked.Increment(ref callCount);
                            workerApt = Thread.CurrentThread.GetApartmentState();
                            workerThreadId = Environment.CurrentManagedThreadId;
                            mtaStarted.Set();
                            allowFinish.Wait(5000);
                            return (true, airpods.FriendlyName, switched);
                        },
                        initialOutput: initial);

                    var win = new IslandWindow();
                    try
                    {
                        win.BindAudioDevice(svc);
                        bool initialGlyphOk = win.AudioOutputGlyph.Text == "\uE7F6"
                            && win.AudioOutputButton.ToolTip?.ToString()?.Contains(airpods.FriendlyName) == true;

                        var clickSw = Stopwatch.StartNew();
                        win.ClickAudioOutputButtonForTest();
                        clickSw.Stop();

                        bool switchingDuringFlight = win.IsAudioSwitchingForTest;
                        bool enteredMta = mtaStarted.Wait(5000);

                        // MTA 工作尚未完成前，UI Dispatcher 必须仍可立即调度回调，同时连点必须被防重入拦截
                        bool dispatcherResponsive = false;
                        _ = Dispatcher.CurrentDispatcher.BeginInvoke(
                            DispatcherPriority.Normal,
                            new Action(() => dispatcherResponsive = true));
                        bool pumpedProbe = PumpDispatcherUntil(() => dispatcherResponsive, timeoutMs: 3000);

                        win.ClickAudioOutputButtonForTest();

                        uiNonBlockingOk = initialGlyphOk
                            && clickSw.ElapsedMilliseconds < 1000
                            && switchingDuringFlight
                            && enteredMta
                            && pumpedProbe
                            && dispatcherResponsive;
                        uiMtaOk = workerApt == ApartmentState.MTA && workerThreadId != -1 && workerThreadId != uiThreadId;
                        uiDebounceOk = Volatile.Read(ref callCount) == 1;

                        allowFinish.Set();

                        bool completed = PumpDispatcherUntil(
                            () => !win.IsAudioSwitchingForTest
                                && svc.CurrentOutput == switched
                                && win.AudioOutputGlyph.Text == "\uE7F6",
                            timeoutMs: 5000);

                        uiVisualUpdatedOk = completed
                            && !win.IsAudioSwitchingForTest
                            && svc.CurrentOutput == switched
                            && win.AudioOutputGlyph.Text == "\uE7F6";

                        // 异常分支：async void 入口必须全量捕获异常并在 finally 复位 _audioSwitching
                        using var throwingSvc = new AudioDeviceService(
                            () => throw new InvalidOperationException("simulated audio switch failure"),
                            initialOutput: initial);
                        win.BindAudioDevice(throwingSvc);
                        win.ClickAudioOutputButtonForTest();

                        bool recovered = PumpDispatcherUntil(() => !win.IsAudioSwitchingForTest, timeoutMs: 5000);
                        uiExceptionRecoveredOk = recovered
                            && !win.IsAudioSwitchingForTest
                            && win.AudioOutputGlyph.Text == "\uE7F6"
                            && win.IsMilestoneBannerActive
                            && win.MilestoneBannerText.Contains(Loc.IsZh ? "切换失败" : "switch failed");

                        CheckMusicVolume(Check, initial, switched);
                    }
                    finally
                    {
                        win.Close();
                    }
                }
                catch (Exception ex)
                {
                    uiErr = ex.ToString();
                }
                finally
                {
                    allowFinish.Set();
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            if (!sta.Join(15_000))
                uiErr = "STA UI 音频切换测试线程超时";

            Check("IslandWindow STA UI：点击切换非阻塞、MTA 执行、防重入、Dispatcher 刷新图标及异常安全复位",
                uiErr is null
                && uiNonBlockingOk
                && uiMtaOk
                && uiDebounceOk
                && uiVisualUpdatedOk
                && uiExceptionRecoveredOk,
                uiErr ?? $"nonBlocking={uiNonBlockingOk}, mta={uiMtaOk}, debounce={uiDebounceOk}, visual={uiVisualUpdatedOk}, recovered={uiExceptionRecoveredOk}");
        }

        // 7. AudioPulse 环形缓冲零堆分配：多轮 FFT 轮转不同数组实例，连续全零静音不重复分配
        {
            var pulse = new AudioPulse();
            var spec1 = pulse.Spectrum;
            var tone = new float[1024];
            for (var i = 0; i < tone.Length; i++)
                tone[i] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);

            pulse.ProcessFloatSamplesForTest(tone, channels: 1);
            var spec2 = pulse.Spectrum;
            pulse.ProcessFloatSamplesForTest(tone, channels: 1);
            var spec3 = pulse.Spectrum;
            pulse.ProcessFloatSamplesForTest(tone, channels: 1);
            var spec4 = pulse.Spectrum;

            var distinctSlots = !ReferenceEquals(spec1, spec2)
                && !ReferenceEquals(spec2, spec3)
                && !ReferenceEquals(spec3, spec4)
                && ReferenceEquals(spec1, spec4);
            var nonZeroEnergy = spec4.Any(v => v > 0.01f);

            // 验证多帧处理零托管堆分配（仅单次 ProcessFloatSamplesForTest 零 GC）
            // Warm tiered compilation and FFT buffers outside the measured interval.
            for (var warm = 0; warm < 64; warm++)
                pulse.ProcessFloatSamplesForTest(tone, channels: 1);
            var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 16; i++)
                pulse.ProcessFloatSamplesForTest(tone, channels: 1);
            var allocBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

            pulse.Dispose();
            Check("AudioPulse 3 槽环形缓冲零堆分配与引用轮转",
                distinctSlots && nonZeroEnergy && allocBytes == 0,
                $"distinctSlots={distinctSlots}, nonZero={nonZeroEnergy}, allocBytes={allocBytes}");
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static void CheckEndpointTypes(Action<string, bool, string> check)
    {
        var speaker = new Endpoint("speaker", "AirPods", FormFactor.Speakers);
        var display = new Endpoint("display", "Speakers (Realtek)", FormFactor.DigitalAudioDisplayDevice);
        var phones = new Endpoint("phones", "Headphones (WH-1000XM5)", FormFactor.Headphones);
        var renamed = phones with { FriendlyName = "WH-1000XM5" };
        var headset = new Endpoint("headset", "USB", FormFactor.Headset);
        var before = AudioDeviceService.SelectOutputState([speaker, phones], phones.Id);
        var after = AudioDeviceService.SelectOutputState([display, speaker, renamed], renamed.Id);
        var reverse = AudioDeviceService.SelectOutputState([display, speaker, headset], speaker.Id);
        check("端点类型优先于名称，改名耳机仍用耳机偏移，切回时优先真实扬声器",
            before.IsAirPodsActive && after.IsAirPodsActive && after.TargetId == speaker.Id && !after.TargetIsAirPods
            && !reverse.IsAirPodsActive && reverse.TargetId == headset.Id && reverse.TargetIsAirPods,
            $"before={before}, after={after}, reverse={reverse}");

        string[] names = ["Headphone (USB)", "Headphones", "Earbuds", "耳機", "ヘッドホン", "Kopfhörer"];
        check("驱动缺少端点类型时兼容单复数和本地化名称，Beats Pill 不套用耳机偏移",
            names.All(name => AudioDeviceService.IsAirPodsOrHeadphone(name))
            && !AudioDeviceService.IsAirPodsOrHeadphone("Beats Pill"),
            "名称分类错误");
    }

    private static void CheckMusicVolume(Action<string, bool, string> check, AudioOutputState initial, AudioOutputState switched)
    {
        // 本测试所有读写都走合成端点。阻塞首次写入，检查 UI 可继续操作且中间拖动值会合并。
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var volume = 47;
        var muted = 0;
        var writes = 0;
        var mta = true;
        using var device = new AudioDeviceService(
            () => (true, switched.CurrentName, switched), initial,
            volumeOverride: (percent, mute) =>
            {
                mta &= Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA;
                if (percent.HasValue && Interlocked.Increment(ref writes) == 1)
                {
                    writing.Set();
                    release.Wait(3000);
                }
                if (percent.HasValue) Volatile.Write(ref volume, percent.Value);
                if (mute.HasValue) Volatile.Write(ref muted, mute.Value ? 1 : 0);
                return new(volume, muted != 0);
            });
        var win = new IslandWindow();
        try
        {
            win.BindAudioDevice(device);
            win.SnapExpandedActivityForTest(new IslandActivity
            {
                Id = "media:test", ProviderId = "media", Title = "Audio", HasTransportControls = true, Progress = 0.5,
            });
            var live = win.MusicVolume;
            var level = (Slider)live.Template.FindName("Level", live);
            var mute = (Button)live.Template.FindName("Mute", live);
            var label = (TextBlock)live.Template.FindName("Percent", live);
            var ready = PumpDispatcherUntil(() => level.IsEnabled && label.Text == "47%");
            level.Value = 18;
            var started = writing.Wait(1500);
            for (var i = 19; i <= 95; i++) level.Value = i;
            var preview = label.Text == "95%" && volume == 47 && writes == 1;
            release.Set();
            var done = PumpDispatcherUntil(() => Volatile.Read(ref volume) == 95);
            check("音乐卡系统音量在 MTA 串行处理，拖动即时预览并合并到末值",
                ready && started && preview && done && mta && writes == 2 && label.Text == "95%",
                $"ready={ready}, started={started}, preview={preview}, actual={volume}, writes={writes}, mta={mta}");

            mute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var silent = PumpDispatcherUntil(() => Volatile.Read(ref muted) == 1 && Equals(mute.Content, "\uE74F"));
            mute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var restored = PumpDispatcherUntil(() => Volatile.Read(ref muted) == 0 && !Equals(mute.Content, "\uE74F"));
            check("喇叭静音与取消静音保留音量，播放键与切换输出共存",
                silent && restored && volume == 95 && win.AudioOutputButton.Visibility == Visibility.Visible
                && new[] { win.PrevButton, win.PlayButton, win.NextButton }.All(b => b.Visibility == Visibility.Visible && b.IsEnabled),
                $"silent={silent}, restored={restored}, volume={volume}");

            Volatile.Write(ref volume, 28);
            win.ClickAudioOutputButtonForTest();
            var rebound = PumpDispatcherUntil(() => !win.IsAudioSwitchingForTest && label.Text == "28%");
            check("切换默认设备后重读音量", rebound, $"label={label.Text}");
            win.SnapExpandedActivityForTest(new IslandActivity { Id = "power:test", ProviderId = "power", Title = "Battery" });
            check("可切换耳机时电池卡仍不显示播放、音量及输出设备按钮",
                win.AudioOutputButton.Visibility == Visibility.Collapsed && live.Visibility == Visibility.Collapsed
                && win.TransportPanel.Visibility == Visibility.Collapsed, "电池卡存在媒体控件");

            win.RenderRecentMediaForTest([new RecentMediaItem { Title = "History" }]);
            var recent = (Slider)win.RecentMusicVolume.Template.FindName("Level", win.RecentMusicVolume);
            var idle = PumpDispatcherUntil(() => recent.IsEnabled && recent.Value == 28);
            recent.Value = 42;
            var recentWrite = PumpDispatcherUntil(() => Volatile.Read(ref volume) == 42);
            win.RenderRecentMediaForTest([]);
            var empty = (Slider)win.EmptyMusicVolume.Template.FindName("Level", win.EmptyMusicVolume);
            empty.Value = 17;
            check("无播放时历史播放器与空态均可调整系统音量",
                idle && recentWrite && PumpDispatcherUntil(() => Volatile.Read(ref volume) == 17),
                $"idle={idle}, recent={recentWrite}, volume={volume}");

            using var unavailable = new AudioDeviceService(() => (false, null, null));
            win.BindAudioDevice(unavailable);
            check("无端点时音量控件禁用，合成设备不会访问真实端点",
                !empty.IsEnabled && unavailable.CreateMusicVolume() is null, $"enabled={empty.IsEnabled}");
        }
        finally
        {
            release.Set();
            win.Close();
        }
    }

    private static void CheckVolumeCallbacks(Action<string, bool, string> check)
    {
        using var provider = new VolumeProvider();
        var events = new List<string?>();
        provider.ActivityChanged += activity => events.Add(activity?.Subtitle ?? activity?.Id);
        var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<AudioInterop.AudioVolumeNotificationData>());
        try
        {
            void Notify(AudioInterop.IAudioEndpointVolumeCallback callback, float volume, bool muted = false, Guid context = default)
            {
                Marshal.StructureToPtr(new AudioInterop.AudioVolumeNotificationData
                {
                    MasterVolume = volume, Muted = muted, EventContext = context,
                }, buffer, false);
                callback.OnNotify(buffer);
            }

            var old = provider.BindForTest(Environment.TickCount64 - 1000);
            Notify(old, 0.35f);
            var quiet = provider.BindForTest(Environment.TickCount64);
            Notify(quiet, 0.45f);
            var current = provider.BindForTest(Environment.TickCount64 - 1000);
            Notify(current, 0.82f);
            Notify(current, 0.21f, context: MusicVolumeService.EventContext);
            Notify(old, 0.23f);
            Notify(quiet, 0f, muted: true);
            provider.Stop();
            Notify(current, 0.61f);
            var reopened = provider.BindForTest(Environment.TickCount64 - 1000);
            Notify(reopened, 0f, muted: true);
            Notify(current, 0.23f);
            check("重绑与停用重开后仅接受当前音量回调，旧音量和静音不能覆盖新端点",
                events.SequenceEqual(new[] { "35%", "82%", "volume:muted" }), $"events={string.Join(",", events)}");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void CheckRoleSwitches(Action<string, bool, string> check)
    {
        // 委托只操作本地数组，绝不把测试写入发送到系统。
        Endpoint[] endpoints = [
            new("spk", "Speakers"), new("target", "Headphones"),
            new("media", "Monitor"), new("comms", "USB"), new("external", "Dock"),
        ];
        string[] original = ["spk", "media", "comms"];
        var initial = AudioDeviceService.SelectOutputState(endpoints, original[AudioInterop.EConsole]);
        var target = endpoints[1].Id;
        var roles = original.ToArray();
        AudioOutputState ReadOutput() => AudioDeviceService.SelectOutputState(endpoints, roles[AudioInterop.EConsole]);
        int Write(string id, int role) { roles[role] = id; return 0; }

        var success = AudioDeviceService.SwitchRenderRoles(initial, role => roles[role], Write, ReadOutput);
        check("三角色全部写入并回读一致才报告成功",
            success.Success && success.SwitchedToName == endpoints[1].FriendlyName
            && roles.All(id => id == target) && success.UpdatedOutput == ReadOutput(), $"result={success}");

        foreach (var failure in new[] { AudioInterop.EConsole, AudioInterop.EMultimedia, AudioInterop.ECommunications })
        {
            roles = original.ToArray();
            var attempts = new List<int>();
            var result = AudioDeviceService.SwitchRenderRoles(initial, role => roles[role], (id, role) =>
            {
                Write(id, role);
                if (id != target) return 0;
                attempts.Add(role);
                return role == failure ? -1 : 0; // 驱动已改变默认值，随后返回错误。
            }, ReadOutput);
            check($"角色 {failure} 写入后报错时停止后续写入，分别恢复三个角色的原值",
                !result.Success && result.SwitchedToName is null && result.UpdatedOutput == initial
                && roles.SequenceEqual(original) && attempts.SequenceEqual(Enumerable.Range(0, failure + 1)),
                $"roles={string.Join(",", roles)}, attempts={string.Join(",", attempts)}");
        }

        roles = original.ToArray();
        var writes = 0;
        var missing = AudioDeviceService.SwitchRenderRoles(initial,
            role => role == AudioInterop.EMultimedia ? null : roles[role],
            (id, role) => { writes++; return Write(id, role); }, ReadOutput);
        check("原始角色不可读时禁止开始切换", !missing.Success && writes == 0, $"writes={writes}");

        roles = original.ToArray();
        var disappeared = AudioDeviceService.SwitchRenderRoles(initial, role => roles[role], Write,
            () => AudioDeviceService.SelectOutputState([endpoints[0]], roles[AudioInterop.EConsole]));
        check("目标消失时恢复原端点，默认端点不在列表中时不冒用第一项",
            !disappeared.Success && roles.SequenceEqual(original) && disappeared.UpdatedOutput.CurrentId == original[0]
            && AudioDeviceService.SelectOutputState([endpoints[0]], target).CurrentId is null,
            $"result={disappeared}");

        roles = original.ToArray();
        var firstRead = true;
        var external = AudioDeviceService.SwitchRenderRoles(initial, role => roles[role], Write, () =>
        {
            // 重新枚举期间其他应用只切换了通讯角色，不能报告三角色成功或把它覆盖。
            if (firstRead) roles[AudioInterop.ECommunications] = "external";
            firstRead = false;
            return ReadOutput();
        });
        check("回读期间外部改选通讯设备时保留外部选择，仅恢复本次仍持有的角色",
            !external.Success && external.UpdatedOutput == initial && roles.SequenceEqual(new[] { "spk", "media", "external" }),
            $"roles={string.Join(",", roles)}");

        roles = original.ToArray();
        var partial = AudioDeviceService.SwitchRenderRoles(initial, role => roles[role], (id, role) =>
        {
            if (role == AudioInterop.ECommunications || id == original[AudioInterop.EConsole]) return -1;
            return Write(id, role);
        }, ReadOutput);
        using var service = new AudioDeviceService(() => partial, initialOutput: initial);
        AudioOutputState? published = null;
        service.OutputChanged += state => published = state;
        var reported = service.TryToggleOutput(out var name);
        check("通讯切换和常规回滚均失败时返回失败，仍向界面发布回读到的真实输出",
            !reported && name is null && roles.SequenceEqual(new[] { target, "media", "comms" })
            && service.CurrentOutput == ReadOutput() && published == ReadOutput(), $"result={partial}, published={published}");
    }

    private static void CheckAutoSwitchOnHeadphoneConnect(Action<string, bool, string> check)
    {
        var speaker = new Endpoint("ep-spk", "Surface Omnisonic 扬声器 (Surface High Definition Audio)", FormFactor.Speakers);
        var monitor = new Endpoint("ep-hdmi", "DELL U2720Q (Intel(R) Display Audio)", FormFactor.DigitalAudioDisplayDevice);
        var btSpeaker = new Endpoint("ep-bt-spk", "扬声器 (Beosound Explore)", FormFactor.Speakers);
        var airpods = new Endpoint("ep-airpods", "耳机 (MirukuのAirPods)", FormFactor.Headphones);
        var airpodsHf = new Endpoint("ep-airpods-hf", "耳机 (MirukuのAirPods Hands-Free AG Audio)", FormFactor.Headset);
        var freebuds = new Endpoint("ep-freebuds", "耳机 (HUAWEI FreeBuds SE 3)", FormFactor.Headphones);
        var wired35 = new Endpoint("ep-35mm", "耳机（3.5mm 接头） (Surface High Definition Audio)", FormFactor.Headphones);
        var renamedPhones = new Endpoint("ep-xm5", "WH-1000XM5", FormFactor.Headphones);
        var usbHeadset = new Endpoint("ep-usb-hs", "USB Audio", FormFactor.Headset);
        var unknownGhost = new Endpoint("ep-ghost", "Audio Output", FormFactor.Unknown);

        // 1. 纯函数边界：首轮未建基线、已在耳机、新连入非耳机/Hands-Free/未知幽灵端点均不自动切
        var noBaseline = AudioDeviceService.SelectAutoSwitchHeadphone(null, [speaker, airpods], speaker.Id);
        var alreadyHeadphone = AudioDeviceService.SelectAutoSwitchHeadphone(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { speaker.Id, airpods.Id },
            [speaker, airpods, freebuds], airpods.Id);
        var nonHeadphoneArrived = AudioDeviceService.SelectAutoSwitchHeadphone(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { speaker.Id },
            [speaker, monitor, btSpeaker, unknownGhost], speaker.Id);
        var handsFreeOnlyArrived = AudioDeviceService.SelectAutoSwitchHeadphone(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { speaker.Id },
            [speaker, airpodsHf], speaker.Id);
        var stereoBeatsHf = AudioDeviceService.SelectAutoSwitchHeadphone(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { speaker.Id },
            [speaker, airpodsHf, airpods], speaker.Id);
        var fromMonitorToRenamed = AudioDeviceService.SelectAutoSwitchHeadphone(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { monitor.Id },
            [monitor, renamedPhones], monitor.Id);
        var fromSpeakerToUsbHeadset = AudioDeviceService.SelectAutoSwitchHeadphone(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { speaker.Id },
            [speaker, usbHeadset], speaker.Id);
        check("纯函数筛选：首轮/已在耳机/非耳机/Hands-Free 不切，新连入耳机（含改名与 USB 耳麦）优先选非 Hands-Free",
            noBaseline is null
            && alreadyHeadphone is null
            && nonHeadphoneArrived is null
            && handsFreeOnlyArrived is null
            && stereoBeatsHf?.Id == airpods.Id
            && fromMonitorToRenamed?.Id == renamedPhones.Id
            && fromSpeakerToUsbHeadset?.Id == usbHeadset.Id,
            $"noBase={noBaseline}, already={alreadyHeadphone}, nonHp={nonHeadphoneArrived}, hfOnly={handsFreeOnlyArrived}, stereo={stereoBeatsHf}, mon={fromMonitorToRenamed}, usb={fromSpeakerToUsbHeadset}");

        // 2. 完整状态机：启动已有耳机不抢切；新连入（含 Hands-Free 先到 140ms 后 Stereo 到达）自动切；
        //    手动切回外放不反抢；断开重连再自动切；瞬时枚举空列表不误触发；失败不循环重试
        {
            using var svc = new AudioDeviceService();
            var roles = new[] { speaker.Id, speaker.Id, speaker.Id };
            Endpoint[] currentEndpoints = [speaker, airpods];
            var switchCalls = 0;

            (bool Success, string? SwitchedToName, AudioOutputState UpdatedOutput) ApplyFakeSwitch(AudioOutputState targetState)
            {
                switchCalls++;
                return AudioDeviceService.SwitchRenderRoles(
                    targetState,
                    role => roles[role],
                    (id, role) => { roles[role] = id; return 0; },
                    () => AudioDeviceService.SelectOutputState(currentEndpoints, roles[AudioInterop.EConsole]));
            }

            // 2a. 首轮快照已有 [speaker, airpods] 且默认在 speaker -> 仅建立基线，不自动抢切
            var s0 = svc.ProcessRenderSnapshot(currentEndpoints, roles[0], null, ApplyFakeSwitch);
            var startupNoHijack = s0.CurrentId == speaker.Id && switchCalls == 0 && roles.All(r => r == speaker.Id);

            // 2b. AirPods 断开后重连（先来 Hands-Free 与幽灵端点，再来 Stereo，Windows 仍留在 speaker）
            currentEndpoints = [speaker];
            _ = svc.ProcessRenderSnapshot(currentEndpoints, roles[0], null, ApplyFakeSwitch);

            currentEndpoints = [speaker, airpodsHf, unknownGhost];
            var sHf = svc.ProcessRenderSnapshot(currentEndpoints, roles[0], null, ApplyFakeSwitch);
            var hfIgnored = sHf.CurrentId == speaker.Id && switchCalls == 0;

            currentEndpoints = [speaker, airpodsHf, unknownGhost, airpods];
            var sStereo = svc.ProcessRenderSnapshot(currentEndpoints, roles[0], null, ApplyFakeSwitch);
            var stereoAutoSwitched = sStereo.CurrentId == airpods.Id
                && sStereo.IsAirPodsActive
                && switchCalls == 1
                && roles.All(r => r == airpods.Id);

            // 2c. 耳机仍在线时用户手动切回外放 -> 后续刷新绝不反抢
            roles = [speaker.Id, speaker.Id, speaker.Id];
            var sManualSpeaker = svc.ProcessRenderSnapshot(currentEndpoints, roles[0], null, ApplyFakeSwitch);
            var manualRespected = sManualSpeaker.CurrentId == speaker.Id && switchCalls == 1 && roles.All(r => r == speaker.Id);

            // 2d. 瞬时枚举空列表后再恢复原端点列表 -> 保留既有基线，绝不误判为新连入
            var sEmpty = svc.ProcessRenderSnapshot([], null, null, ApplyFakeSwitch);
            var sAfterEmpty = svc.ProcessRenderSnapshot(currentEndpoints, roles[0], null, ApplyFakeSwitch);
            var emptyGlitchSafe = sEmpty.CurrentId is null
                && sAfterEmpty.CurrentId == speaker.Id
                && switchCalls == 1;

            // 2e. 其它耳机（FreeBuds / 3.5mm）新连入也能自动切
            currentEndpoints = [speaker, airpods, freebuds];
            var sFreebuds = svc.ProcessRenderSnapshot(currentEndpoints, roles[0], null, ApplyFakeSwitch);
            var freebudsSwitched = sFreebuds.CurrentId == freebuds.Id && switchCalls == 2 && roles.All(r => r == freebuds.Id);

            roles = [speaker.Id, speaker.Id, speaker.Id];
            currentEndpoints = [speaker, airpods, freebuds, wired35];
            var sWired = svc.ProcessRenderSnapshot(currentEndpoints, roles[0], null, ApplyFakeSwitch);
            var wiredSwitched = sWired.CurrentId == wired35.Id && switchCalls == 3 && roles.All(r => r == wired35.Id);

            // 2f. Stop() 清空基线后再次首轮快照不抢切
            svc.Stop();
            roles = [speaker.Id, speaker.Id, speaker.Id];
            currentEndpoints = [speaker, airpods];
            var sAfterStop = svc.ProcessRenderSnapshot(currentEndpoints, roles[0], null, ApplyFakeSwitch);
            var stopResetsBaseline = sAfterStop.CurrentId == speaker.Id && switchCalls == 3;

            check("状态机：首轮不抢切、Hands-Free 竞态后 Stereo 自动切、手动切外放不反抢、空列表抖动与 Stop 重置基线均安全",
                startupNoHijack && hfIgnored && stereoAutoSwitched && manualRespected && emptyGlitchSafe
                && freebudsSwitched && wiredSwitched && stopResetsBaseline,
                $"start={startupNoHijack}, hf={hfIgnored}, stereo={stereoAutoSwitched}, manual={manualRespected}, empty={emptyGlitchSafe}, fb={freebudsSwitched}, wired={wiredSwitched}, stop={stopResetsBaseline}, calls={switchCalls}");
        }

        // 3. 自动切换失败时只尝试一次，不在后续刷新死循环重试
        {
            using var svc = new AudioDeviceService();
            var roles = new[] { speaker.Id, speaker.Id, speaker.Id };
            var failAttempts = 0;

            _ = svc.ProcessRenderSnapshot([speaker], speaker.Id, null, _ => (false, null, AudioDeviceService.SelectOutputState([speaker], speaker.Id)));
            var sFail1 = svc.ProcessRenderSnapshot([speaker, freebuds], speaker.Id, null, targetState =>
            {
                failAttempts++;
                return AudioDeviceService.SwitchRenderRoles(
                    targetState,
                    role => roles[role],
                    (_, _) => -1,
                    () => AudioDeviceService.SelectOutputState([speaker, freebuds], roles[AudioInterop.EConsole]));
            });
            var sFail2 = svc.ProcessRenderSnapshot([speaker, freebuds], speaker.Id, null, _ =>
            {
                failAttempts++;
                return (true, freebuds.FriendlyName, AudioDeviceService.SelectOutputState([speaker, freebuds], freebuds.Id));
            });

            check("自动切换失败时回滚到原输出且仅尝试一次，后续刷新不循环重试",
                failAttempts == 1 && sFail1.CurrentId == speaker.Id && sFail2.CurrentId == speaker.Id && roles.All(r => r == speaker.Id),
                $"attempts={failAttempts}, s1={sFail1.CurrentId}, s2={sFail2.CurrentId}");
        }

        // 4. TL-11d：非中英文系统（如德语/法语本地化名称）的蓝牙 HFP 端点通过 BTHHFENUM / UUID 元数据精确识别并排除自动切入
        {
            var localizedHfEnum = new Endpoint(
                "ep-de-hf-enum", "Kopfhörer (AirPods Pro Freisprech)", FormFactor.Headset,
                EnumeratorName: "BTHHFENUM", DeviceInstanceId: @"{1}.BTHHFENUM\BthHFPAudio\1");
            var localizedHfUuid111E = new Endpoint(
                "ep-fr-hf-111e", "Casque (Mon Casque Appel)", FormFactor.Headset,
                EnumeratorName: "BTHENUM", DeviceInstanceId: @"{1}.BTHENUM\{0000111E-0000-1000-8000-00805F9B34FB}\1");
            var localizedHfUuid1108 = new Endpoint(
                "ep-ja-hf-1108", "ヘッドセット (マイイヤホン)", FormFactor.Headset,
                EnumeratorName: "BTHENUM", DeviceInstanceId: @"{1}.BTHENUM\{00001108-0000-1000-8000-00805F9B34FB}\1");
            var localizedHfLinkType = new Endpoint(
                "ep-ko-hf-lt03", "헤드셋 (테스트)", FormFactor.Headset,
                EnumeratorName: "BTHENUM", DeviceInstanceId: @"{1}.BTHENUM\Dev_LINKTYPE_03\1");
            var localizedStereo = new Endpoint(
                "ep-de-stereo", "Kopfhörer (AirPods Pro)", FormFactor.Headphones,
                EnumeratorName: "BTHENUM", DeviceInstanceId: @"{1}.BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}\1");

            var metaDetected = AudioDeviceService.IsHandsFreeEndpoint(localizedHfEnum)
                && AudioDeviceService.IsHandsFreeEndpoint(localizedHfUuid111E)
                && AudioDeviceService.IsHandsFreeEndpoint(localizedHfUuid1108)
                && AudioDeviceService.IsHandsFreeEndpoint(localizedHfLinkType)
                && !AudioDeviceService.IsHandsFreeEndpoint(localizedStereo);

            var prevBaseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { speaker.Id };
            var autoPickSkipsHf = AudioDeviceService.SelectAutoSwitchHeadphone(
                prevBaseline,
                [speaker, localizedHfEnum, localizedHfUuid111E, localizedHfUuid1108, localizedHfLinkType],
                speaker.Id) is null;
            var autoPickPrefersStereo = AudioDeviceService.SelectAutoSwitchHeadphone(
                prevBaseline,
                [speaker, localizedHfEnum, localizedStereo],
                speaker.Id)?.Id == localizedStereo.Id;
            var statePrefersStereo = AudioDeviceService.SelectOutputState(
                [speaker, localizedHfEnum, localizedStereo], speaker.Id).TargetId == localizedStereo.Id;

            check("TL-11d 本地化名称的蓝牙 HFP 端点按 BTHHFENUM/LINKTYPE_03/0000111E/00001108 识别，不抢切且优先 A2DP Stereo",
                metaDetected && autoPickSkipsHf && autoPickPrefersStereo && statePrefersStereo,
                $"meta={metaDetected}, skipHf={autoPickSkipsHf}, pickSt={autoPickPrefersStereo}, stTarget={statePrefersStereo}");
        }
    }

    private static bool PumpDispatcherUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        if (condition()) return true;

        var frame = new DispatcherFrame();
        var sw = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(15),
        };
        timer.Tick += (_, _) =>
        {
            if (condition() || sw.ElapsedMilliseconds >= timeoutMs)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        return condition();
    }
}
