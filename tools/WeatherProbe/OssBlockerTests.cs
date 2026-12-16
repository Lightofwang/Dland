using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Shima.Providers;
using Shima.Settings;

namespace WeatherProbe;

internal static class OssBlockerTests
{
    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== 开源前 BLOCKER 与高优缺陷确定性回归测试 ===");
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
                Console.WriteLine($"  ✗ {name} —— 抛出异常 {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ---- 1a. BLK-01: SideAlertsProvider 原生回调先反注册再释放委托（同线程两路 + 键盘钩子异常隔离） ----
        RunCase("1. [BLK-01] SideAlertsProvider 两处原生回调均在反注册完成前保持委托强根并隔离钩子异常", () =>
        {
            var native = new WeakRefTrackingNativeHost();
            var staResult = RunOnDedicatedStaDispatcher(dispatcher =>
            {
                using var provider = new SideAlertsProvider(
                    powerProvider: null,
                    downloadsDirOverride: null,
                    clock: null,
                    enableNativeHooks: true,
                    native: native,
                    hookDispatcherOverride: dispatcher,
                    enableMicWatcher: false);

                provider.StartAsync().GetAwaiter().GetResult();

                // 强制 GC 验证注册期内两路委托仍被强根持有
                ForceFullGc();
                var aliveWhileActive = native.IsKeyboardDelegateAlive
                    && native.IsBrightnessDelegateAlive;

                // 验证 OnLowLevelKeyboard 在异常路径下不越界抛出且仍调用 CallNextHookEx
                native.ThrowOnReadVk = true;
                var nextBefore = native.CallNextHookCount;
                var (hadDelegate, retOnErr) = InvokeKeyboardDelegateNoInline(native, 0, (IntPtr)0x0100, (IntPtr)0x7777);
                native.ThrowOnReadVk = false;
                var hookCaughtAndChained = hadDelegate
                    && native.CallNextHookCount == nextBefore + 1
                    && retOnErr == FakeNextHookResult;

                provider.Stop();

                // Stop 完成后两路委托根均已释放（不造成永久泄漏）
                ForceFullGc();
                var releasedAfterStop = !native.IsKeyboardDelegateAlive
                    && !native.IsBrightnessDelegateAlive;
                var allUnregisteredWhileAlive = native.KeyboardUnhookCount == 1
                    && native.KeyboardAliveDuringUnhook
                    && native.BrightnessUnregisterCount == 1
                    && native.BrightnessAliveDuringUnregister;

                return (aliveWhileActive && hookCaughtAndChained && allUnregisteredWhileAlive && releasedAfterStop,
                    $"activeAlive={aliveWhileActive}, caughtChain={hookCaughtAndChained}, unregAlive=({native.KeyboardAliveDuringUnhook},{native.BrightnessAliveDuringUnregister}), released={releasedAfterStop}, counts=({native.KeyboardUnhookCount},{native.BrightnessUnregisterCount})");
            });

            return staResult;
        });

        // ---- 1b. BLK-01: SideAlertsProvider 跨线程 Stop() 经 Dispatcher.BeginInvoke 卸载键盘钩子期间委托不可被 GC ----
        RunCase("2. [BLK-01] SideAlertsProvider 跨线程 Stop 经 BeginInvoke 延迟卸载钩子期间保持委托存活并在 STA 线程卸载", () =>
        {
            var native = new WeakRefTrackingNativeHost();
            using var staReady = new ManualResetEventSlim(false);
            using var staBlocked = new ManualResetEventSlim(false);
            using var releaseSta = new ManualResetEventSlim(false);
            Dispatcher? staDispatcher = null;
            int staThreadId = 0;

            var staThread = new Thread(() =>
            {
                staThreadId = Environment.CurrentManagedThreadId;
                staDispatcher = Dispatcher.CurrentDispatcher;
                staReady.Set();
                Dispatcher.Run();
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();

            if (!staReady.Wait(5000) || staDispatcher is null)
                return (false, "STA Dispatcher 启动超时");

            try
            {
                using var provider = new SideAlertsProvider(
                    powerProvider: null,
                    downloadsDirOverride: null,
                    clock: null,
                    enableNativeHooks: true,
                    native: native,
                    hookDispatcherOverride: staDispatcher,
                    enableMicWatcher: false);

                // 在 STA 线程完成 StartAsync，确保钩子安装在 STA 线程
                staDispatcher.Invoke(() => provider.StartAsync().GetAwaiter().GetResult());
                if (!native.IsKeyboardDelegateAlive || native.KeyboardSetCount != 1)
                    return (false, $"钩子未安装 set={native.KeyboardSetCount}");

                // 阻塞 STA 消息泵，确保跨线程 Stop() 投递的 BeginInvoke 处于排队未执行状态
                _ = staDispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                {
                    staBlocked.Set();
                    releaseSta.Wait(5000);
                }));
                if (!staBlocked.Wait(5000))
                    return (false, "未能阻塞 STA Dispatcher");

                // 从后台线程（非 STA）调用 Stop()
                provider.Stop();

                // 此时 UnhookWindowsHookEx 尚未在 STA 上执行，强制多轮 GC 验证委托依然强根存活
                var unhookStillPending = native.KeyboardUnhookCount == 0;
                ForceFullGc();
                var aliveWhileQueued = native.IsKeyboardDelegateAlive;

                // 模拟队列等待期间仍有按键触发钩子：委托仍有效且安全转发 CallNextHookEx
                var beforeCallNext = native.CallNextHookCount;
                var (hadQueuedDelegate, retDuringPending) = InvokeKeyboardDelegateNoInline(native, 0, (IntPtr)0x0100, IntPtr.Zero);
                var safeCallWhileQueued = hadQueuedDelegate
                    && native.CallNextHookCount == beforeCallNext + 1
                    && retDuringPending == FakeNextHookResult;

                // 放行 STA 并冲刷队列，验证 UnhookWindowsHookEx 在 STA 线程执行且执行瞬间委托仍存活
                releaseSta.Set();
                staDispatcher.Invoke(() => { }, DispatcherPriority.Background);

                var unhookedOnSta = native.KeyboardUnhookCount == 1
                    && native.LastKeyboardUnhookThreadId == staThreadId
                    && native.KeyboardAliveDuringUnhook;

                // 卸载完毕并退出后委托可正常回收（无泄漏）
                ForceFullGc();
                var releasedAfterUnhook = !native.IsKeyboardDelegateAlive;

                var ok = unhookStillPending && aliveWhileQueued && safeCallWhileQueued && unhookedOnSta && releasedAfterUnhook;
                return (ok, $"pending={unhookStillPending}, aliveQueued={aliveWhileQueued}, safeCall={safeCallWhileQueued}, unhookSta={unhookedOnSta}(tid={native.LastKeyboardUnhookThreadId}/{staThreadId}), released={releasedAfterUnhook}");
            }
            finally
            {
                releaseSta.Set();
                staDispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                staThread.Join(5000);
            }
        });

        // ---- 1c. BLK-01: Dispatcher 关闭中止 BeginInvoke 时，Aborted 回退必须完成 Unhook 且委托仍存活 ----
        RunCase("3. [BLK-01] Dispatcher 关闭中止跨线程 BeginInvoke 卸载时通过 Aborted 回退安全卸载钩子", () =>
        {
            var native = new WeakRefTrackingNativeHost();
            using var staReady = new ManualResetEventSlim(false);
            using var staBlocked = new ManualResetEventSlim(false);
            using var releaseSta = new ManualResetEventSlim(false);
            Dispatcher? staDispatcher = null;

            var staThread = new Thread(() =>
            {
                staDispatcher = Dispatcher.CurrentDispatcher;
                staReady.Set();
                Dispatcher.Run();
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();

            if (!staReady.Wait(5000) || staDispatcher is null)
                return (false, "STA Dispatcher 启动超时");

            try
            {
                using var provider = new SideAlertsProvider(
                    powerProvider: null,
                    downloadsDirOverride: null,
                    clock: null,
                    enableNativeHooks: true,
                    native: native,
                    hookDispatcherOverride: staDispatcher,
                    enableMicWatcher: false);

                staDispatcher.Invoke(() => provider.StartAsync().GetAwaiter().GetResult());

                _ = staDispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                {
                    staBlocked.Set();
                    releaseSta.Wait(5000);
                }));
                if (!staBlocked.Wait(5000))
                    return (false, "未能阻塞 STA Dispatcher");

                provider.Stop();

                // 在 Normal 优先级 Unhook 尚未执行前以更高优先级关闭 Dispatcher，迫使 op 进入 Aborted
                staDispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                releaseSta.Set();
                var joined = staThread.Join(5000);

                var ok = joined && native.KeyboardUnhookCount == 1 && native.KeyboardAliveDuringUnhook;
                return (ok, $"joined={joined}, unhookCount={native.KeyboardUnhookCount}, aliveDuringUnhook={native.KeyboardAliveDuringUnhook}");
            }
            finally
            {
                releaseSta.Set();
                if (staThread.IsAlive)
                {
                    staDispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                    staThread.Join(3000);
                }
            }
        });

        // ---- 2. BLK-02: PowerSaverService Stop() / Dispose() 与在途回调并发不再发生 AB-BA 死锁 ----
        RunCase("4. [BLK-02] PowerSaverService Stop() 与 Dispose() 并发 WNF/PowerSetting 回调零 AB-BA 死锁", () =>
        {
            var stopNoDeadlock = RunPowerSaverDeadlockCase(useDispose: false, invokePublicRefresh: false, out var stopDetail);
            var disposeNoDeadlock = RunPowerSaverDeadlockCase(useDispose: true, invokePublicRefresh: false, out var disposeDetail);
            var publicRefreshNoDeadlock = RunPowerSaverDeadlockCase(useDispose: false, invokePublicRefresh: true, out var refreshDetail);

            var ok = stopNoDeadlock && disposeNoDeadlock && publicRefreshNoDeadlock;
            return (ok, $"stop=({stopDetail}), dispose=({disposeDetail}), pubRefresh=({refreshDetail})");
        });

        // ---- 3. BLK-03: SideAlertsProvider FileSystemWatcher 下载事件订阅者抛异常不击穿监听线程且不影响后续订阅者 ----
        RunCase("5. [BLK-03] SideAlertsProvider FileSystemWatcher Created/Renamed 回调隔离订阅者异常且持续派发", () =>
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-blk03-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                using var bothReceived = new CountdownEvent(2);
                var receivedNames = new List<string>();
                var listGate = new object();
                int throwingSubCalls = 0;

                using var provider = new SideAlertsProvider(
                    powerProvider: null,
                    downloadsDirOverride: tmpDir,
                    clock: null,
                    enableNativeHooks: false);

                provider.DownloadCompleted += _ =>
                {
                    Interlocked.Increment(ref throwingSubCalls);
                    throw new InvalidOperationException("simulated subscriber crash on FSW thread");
                };
                provider.DownloadCompleted += ev =>
                {
                    lock (listGate) receivedNames.Add(ev.FileName);
                    if (!bothReceived.IsSet)
                        bothReceived.Signal();
                };

                provider.StartAsync().GetAwaiter().GetResult();

                // 1) 直落 Created 路径
                File.WriteAllText(Path.Combine(tmpDir, "direct-report.pdf"), "content-1");

                // 2) 临时文件转正 Renamed 路径
                var tempPart = Path.Combine(tmpDir, "bundle.zip.crdownload");
                var finalZip = Path.Combine(tmpDir, "bundle.zip");
                File.WriteAllText(tempPart, "content-2");
                Thread.Sleep(60);
                File.Move(tempPart, finalZip);

                var signaled = bothReceived.Wait(TimeSpan.FromSeconds(4));
                provider.Stop();

                List<string> snapshot;
                lock (listGate) snapshot = [.. receivedNames];

                var ok = signaled
                    && Volatile.Read(ref throwingSubCalls) >= 2
                    && snapshot.Contains("direct-report.pdf")
                    && snapshot.Contains("bundle.zip");
                return (ok, $"signaled={signaled}, throws={throwingSubCalls}, received=[{string.Join(",", snapshot)}]");
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });

        // ---- 4. BLK-04: PowerProvider 20%→10% 危急电量提醒必触发，回弹不反向误报，充电/回升后正确复位 ----
        RunCase("6. [BLK-04] PowerProvider 21→20→10→9 逐级提醒、10→11 不误报、回升及充电后复位重报", () =>
        {
            var gate = new object();
            var raw = new NativeMethods.SYSTEM_POWER_STATUS
            {
                ACLineStatus = 0,
                BatteryFlag = 1,
                BatteryLifePercent = 25,
                BatteryLifeTime = 3600,
            };

            var emitted = new List<IslandActivity>();
            using var provider = new PowerProvider(
                airPods: null,
                powerStatusReader: () => { lock (gate) return (true, raw); },
                pollInterval: TimeSpan.FromHours(1));

            provider.ActivityChanged += a =>
            {
                if (a is not null) emitted.Add(a);
            };

            provider.StartAsync().GetAwaiter().GetResult();

            void Step(byte ac, byte pct)
            {
                lock (gate)
                {
                    raw.ACLineStatus = ac;
                    raw.BatteryFlag = ac == 1 ? (byte)8 : (byte)1;
                    raw.BatteryLifePercent = pct;
                }
                provider.PollNowForTest();
            }

            // 21% 仍正常：不报
            Step(0, 21);
            var ok21 = emitted.Count == 0;

            // 20%：触发低电提醒（High）
            Step(0, 20);
            var ok20 = emitted.Count == 1
                && emitted[0].Id == "power:low20"
                && emitted[0].Priority == ActivityPriority.High;

            // 19%、11%：同档去重
            Step(0, 19);
            Step(0, 11);
            var okMid = emitted.Count == 1;

            // 10%：必须升级触发危急低电提醒（Critical）
            Step(0, 10);
            var ok10 = emitted.Count == 2
                && emitted[1].Id == "power:low10"
                && emitted[1].Priority == ActivityPriority.Critical;

            // 9%：危急档去重
            Step(0, 9);
            var ok9 = emitted.Count == 2;

            // 10→11% 电量估算回弹：绝不能反向误报 20% 提醒
            Step(0, 11);
            var okRebound = emitted.Count == 2;

            // 回升至 25%（脱离低电区间复位）后再跌回 20%：应重新提醒 20%
            Step(0, 25);
            var okRiseSilent = emitted.Count == 2;
            Step(0, 20);
            var okReWarn20 = emitted.Count == 3 && emitted[2].Id == "power:low20";

            // 插电充电复位 -> 拔电 -> 直跌 10% 触发危急提醒
            Step(1, 20); // power:ac
            Step(1, 35); // charging silent
            Step(0, 35); // power:battery
            Step(0, 10); // power:low10 (Critical)
            var okAfterCharge = emitted.Count == 6
                && emitted[3].Id == "power:ac"
                && emitted[4].Id == "power:battery"
                && emitted[5].Id == "power:low10"
                && emitted[5].Priority == ActivityPriority.Critical;

            provider.Stop();

            var ok = ok21 && ok20 && okMid && ok10 && ok9 && okRebound && okRiseSilent && okReWarn20 && okAfterCharge;
            return (ok, $"ids=[{string.Join(",", emitted.Select(e => $"{e.Id}:{e.Priority}"))}]");
        });

        // ---- 5. SettingsWindow [NEW-SET-01]: 空白逐框录入经纬度 LostFocus 保留刚填纬度，成对后正常提交 ----
        RunCase("7. [NEW-SET-01] SettingsWindow 逐框输入纬度切到经度时 LostFocus 不清空刚填纬度，填全后正确提交", () =>
        {
            // 纯决策逻辑覆盖
            var dLatOnlyFocusIn = SettingsWindow.EvaluateLocationCommit("39.9", "", "", null, null, null, focusWithinCoordPair: true);
            var dLatOnlyFocusOut = SettingsWindow.EvaluateLocationCommit("39.9", "", "", null, null, null, focusWithinCoordPair: false);
            var dLonOnly = SettingsWindow.EvaluateLocationCommit("", "116.4", "", null, null, null, focusWithinCoordPair: true);
            var dPair = SettingsWindow.EvaluateLocationCommit("39.9", "116.4", "北京市", null, null, null, focusWithinCoordPair: false);
            var dBothBlank = SettingsWindow.EvaluateLocationCommit("", "", "", 39.9, 116.4, null, focusWithinCoordPair: false);
            var dInvalidLatKeepLon = SettingsWindow.EvaluateLocationCommit("999", "116.4", "", null, null, null, focusWithinCoordPair: false);
            var dRegionWithLatDraft = SettingsWindow.EvaluateLocationCommit("39.9", "", "上海市", null, null, null, focusWithinCoordPair: false);

            var logicOk = !dLatOnlyFocusIn.ShouldCommitToBridge && dLatOnlyFocusIn.FormattedLatitude == "39.9" && dLatOnlyFocusIn.FormattedLongitude == ""
                && !dLatOnlyFocusOut.ShouldCommitToBridge && dLatOnlyFocusOut.FormattedLatitude == "39.9" && dLatOnlyFocusOut.FormattedLongitude == ""
                && !dLonOnly.ShouldCommitToBridge && dLonOnly.FormattedLongitude == "116.4" && dLonOnly.FormattedLatitude == ""
                && dPair.ShouldCommitToBridge && dPair.CommitLatitude == 39.9 && dPair.CommitLongitude == 116.4 && dPair.CommitRegion == "北京市"
                && dBothBlank.ShouldCommitToBridge && dBothBlank.CommitLatitude is null && dBothBlank.CommitLongitude is null
                && !dInvalidLatKeepLon.ShouldCommitToBridge && dInvalidLatKeepLon.FormattedLatitude == "" && dInvalidLatKeepLon.FormattedLongitude == "116.4"
                && dRegionWithLatDraft.ShouldCommitToBridge && dRegionWithLatDraft.CommitRegion == "上海市"
                && dRegionWithLatDraft.CommitLatitude is null && dRegionWithLatDraft.FormattedLatitude == "39.9";

            // 真实 STA WPF SettingsWindow 验证
            var staOk = RunOnDedicatedStaDispatcher(_ =>
            {
                var cfg = new AppConfig();
                int setCalls = 0;
                double? savedLat = null, savedLon = null;
                string? savedRegion = null;

                var bridge = new SettingsBridge
                {
                    Config = cfg,
                    ToggleExpanded = () => { },
                    Exit = () => { },
                    SetDotMode = _ => { },
                    SetPulse = _ => { },
                    SetAirPodsEarDetection = _ => { },
                    SetLyrics = _ => { },
                    SetLyricTranslation = _ => { },
                    SetLyricOffset = _ => { },
                    SetWeather = _ => { },
                    SetLocation = (la, lo, reg) =>
                    {
                        setCalls++;
                        savedLat = la;
                        savedLon = lo;
                        savedRegion = reg;
                        cfg.Latitude = la;
                        cfg.Longitude = lo;
                        cfg.WeatherRegion = reg;
                    },
                    HotkeyLabel = _ => "Ctrl+Alt+I",
                    SetHotkey = (_, h) => h,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    SetAutoStart = _ => true,
                    AutoStartEnabled = () => false,
                    SetStartMenu = _ => true,
                    StartMenuRegistered = () => false,
                    OpenConfigFolder = () => { },
                };

                var win = new SettingsWindow(bridge);
                try
                {
                    win.LatBox.Text = "39.9";
                    win.LonBox.Text = "";
                    win.CommitLocationForTest();
                    var keptLat = win.LatBox.Text == "39.9" && win.LonBox.Text == "" && setCalls == 0;

                    // 外部桥刷新也不得抹掉半填草稿
                    bridge.NotifyChanged();
                    var keptAfterBridgeSync = win.LatBox.Text == "39.9" && win.LonBox.Text == "";

                    win.LonBox.Text = "116.4";
                    win.RegionBox.Text = "北京市";
                    win.CommitLocationForTest();
                    var committedPair = setCalls == 1
                        && savedLat == 39.9 && savedLon == 116.4 && savedRegion == "北京市"
                        && win.LatBox.Text == "39.9" && win.LonBox.Text == "116.4";

                    return (keptLat && keptAfterBridgeSync && committedPair,
                        $"keptLat={keptLat}(lat='{win.LatBox.Text}',calls={setCalls}), sync={keptAfterBridgeSync}, pair={committedPair}");
                }
                finally
                {
                    win.Close();
                }
            });

            return (logicOk && staOk.Ok, $"logic={logicOk}, sta=({staOk.Detail})");
        });

        // ---- 6. AirPodsService [NEW-AP-01 / WIN-002] & [NEW-AP-03] ----
        RunCase("8. [NEW-AP-01/03] AirPodsService 未连经典蓝牙严格拒绝外部广播、PnP 前 Fail-Closed 且后置纠偏恢复本机友好名", () =>
        {
            var now = new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc);

            // (A) 未连接本机经典蓝牙时，旁人闭盖与开盖广播一律严格拒绝，绝不抢锁也不污染冲突表
            using var svc1 = new AirPodsService();
            int lidPopups = 0;
            svc1.LidOpenedOrConnected += _ => lidPopups++;

            // 全部采用合成的 IEEE 本地管理测试地址（02:00:00:...）
            const ulong neighborClosedAddr = 0x0200000000A1UL;
            const ulong neighborOpenAddr = 0x0200000000B2UL;
            const ulong ownOpenAddr = 0x0200000000B3UL;
            const string ownBtId1 = "Bluetooth#Bluetooth020000000000-020000000010";

            var closedPacket = MakeAirPodsPacket(0x2013, statusByte: 0x2A, earbudByte: 0x88, caseAndChargingByte: 0x0F);
            var openPacket = MakeAirPodsPacket(0x2013, statusByte: 0x20, earbudByte: 0x88, caseAndChargingByte: 0x08);

            var closedAccepted = svc1.ProcessAdvertisementAtForTest(
                neighborClosedAddr, AppleBleParser.AppleCompanyId, closedPacket, -60, now, overrideHasPaired: true);
            var disconnectedOpenAccepted = svc1.ProcessAdvertisementAtForTest(
                neighborOpenAddr, AppleBleParser.AppleCompanyId, openPacket, -58, now.AddSeconds(1), overrideHasPaired: true);

            // 连接本机经典蓝牙后，自己同型号开盖帧正常接收且无冲突污染
            svc1.SimulateSystemBluetoothEventForTest(
                ownBtId1, "User AirPods", isPaired: true, isConnected: true,
                isEnumerationComplete: true, resolvedModelName: "AirPods (3rd Gen)");
            var connectedOpenAccepted = svc1.ProcessAdvertisementAtForTest(
                ownOpenAddr, AppleBleParser.AppleCompanyId, openPacket, -58, now.AddSeconds(2), overrideHasPaired: true);

            var closedGateOk = !closedAccepted
                && !disconnectedOpenAccepted
                && connectedOpenAccepted
                && svc1.IsConnected
                && lidPopups == 1
                && svc1.CurrentStatus is { ModelName: "AirPods (3rd Gen)", IsLidOpen: true, HasNearbyBleConflict: false };

            // (B) NEW-AP-03: 1) PnP 未完成时启动竞态 Fail-Closed 拦截异型号；
            //     2) 若 PnP 已放行且尚未查到 PID 时被异型号占用，后续 PnP 补全后纠偏仍必须恢复本机友好名
            using var svc2 = new AirPodsService();
            const ulong neighborOtherAddr = 0x0200000000C3UL;
            const string ownMacHex = "020000000011";
            const string ownBtId = "Bluetooth#Bluetooth020000000000-020000000011";

            var neighborAirPods4Open = MakeAirPodsPacket(0x201B, statusByte: 0x20, earbudByte: 0x99, caseAndChargingByte: 0x09);

            // 启动初始枚举尚未完成且 PnP 尚未解析完成 (pnpResolved: false) -> Fail-Closed 拦截异型号
            svc2.SimulateSystemBluetoothEventForTest(
                ownBtId, "User Studio AirPods", isPaired: true, isConnected: true,
                isEnumerationComplete: false, resolvedModelName: null, pnpResolved: false);
            var blockedBeforePnp = !svc2.ProcessAdvertisementAtForTest(
                neighborOtherAddr, AppleBleParser.AppleCompanyId, neighborAirPods4Open, -58, now, overrideHasPaired: true);

            // 若 PnP 首次无 PID 后先收到了异型号帧，后续 PnP 刷出精确 PID 时仍需回滚纠偏并恢复本机友好名
            svc2.SimulateSystemBluetoothEventForTest(
                ownBtId, "User Studio AirPods", isPaired: true, isConnected: true,
                isEnumerationComplete: false, resolvedModelName: null, pnpResolved: true);
            var fallbackAccepted = svc2.ProcessAdvertisementAtForTest(
                neighborOtherAddr, AppleBleParser.AppleCompanyId, neighborAirPods4Open, -58, now.AddSeconds(1), overrideHasPaired: true);

            AirPodsStatus? notifiedCorrected = null;
            svc2.StatusChanged += s => notifiedCorrected = s;

            svc2.ApplyPairedPnpResolutionForTest(
                pairedByMac: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ownMacHex] = "User Studio AirPods" },
                modelsByMac: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ownMacHex] = "AirPods (3rd Gen)" },
                byModel: new Dictionary<string, string>(StringComparer.Ordinal) { ["AirPods (3rd Gen)"] = "User Studio AirPods" },
                firstFriendlyName: "User Studio AirPods");

            var pnpCorrectionOk = blockedBeforePnp
                && fallbackAccepted
                && svc2.CurrentStatus is
                {
                    DeviceName: "User Studio AirPods",
                    ModelName: "AirPods (3rd Gen)",
                    LeftPct: null,
                    RightPct: null,
                    CasePct: null,
                    IsOsBluetoothConnected: true,
                }
                && notifiedCorrected is { DeviceName: "User Studio AirPods", ModelName: "AirPods (3rd Gen)" };

            return (closedGateOk && pnpCorrectionOk,
                $"closedGate={closedGateOk}(closed={closedAccepted},discOpen={disconnectedOpenAccepted},connOpen={connectedOpenAccepted},conflict={svc1.CurrentStatus?.HasNearbyBleConflict}), pnp={pnpCorrectionOk}(blockedPre={blockedBeforePnp},fallback={fallbackAccepted},name='{svc2.CurrentStatus?.DeviceName}',model='{svc2.CurrentStatus?.ModelName}')");
        });

        Console.WriteLine($"  {passed} 项通过，{failed} 项失败");
        return (passed, failed);
    }

    private static bool RunPowerSaverDeadlockCase(bool useDispose, bool invokePublicRefresh, out string detail)
    {
        using var callbackEntered = new ManualResetEventSlim(false);
        using var proceedCallback = new ManualResetEventSlim(false);
        using var callbackExited = new ManualResetEventSlim(false);

        var backend = new BlockingUnsubscribeBackend(proceedCallback, callbackExited);
        var svc = new PowerSaverService(backend, delayWait: _ => true);
        int postStopEvents = 0;
        var stopping = 0;
        svc.StateChanged += _ =>
        {
            if (Volatile.Read(ref stopping) == 1)
                Interlocked.Increment(ref postStopEvents);
        };

        svc.Start();

        Exception? cbError = null;
        var callbackThread = new Thread(() =>
        {
            try
            {
                callbackEntered.Set();
                proceedCallback.Wait(5000);
                backend.WnfOn = true;
                if (invokePublicRefresh)
                    _ = svc.Refresh();
                else
                    backend.InvokeCapturedCallback();
            }
            catch (Exception ex)
            {
                cbError = ex;
            }
            finally
            {
                callbackExited.Set();
            }
        });
        callbackThread.IsBackground = true;
        callbackThread.Start();

        if (!callbackEntered.Wait(3000))
        {
            detail = "回调线程启动超时";
            return false;
        }

        Volatile.Write(ref stopping, 1);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (useDispose)
            svc.Dispose();
        else
            svc.Stop();
        sw.Stop();

        var joined = callbackThread.Join(3000);
        if (!useDispose)
            svc.Dispose();

        var ok = joined && backend.UnsubscribeCompletedWithoutTimeout && cbError is null
            && (invokePublicRefresh || Volatile.Read(ref postStopEvents) == 0);
        detail = $"ok={ok}, ms={sw.ElapsedMilliseconds}, unsubWait={backend.UnsubscribeCompletedWithoutTimeout}, joined={joined}, postStop={postStopEvents}, err={cbError?.GetType().Name ?? "none"}";
        return ok;
    }

    private static byte[] MakeAirPodsPacket(ushort modelId, byte statusByte, byte earbudByte, byte caseAndChargingByte, byte lidCounter = 0x05)
    {
        var payload = new byte[27];
        payload[0] = 0x07;
        payload[1] = 0x19;
        payload[2] = 0x01;
        payload[3] = (byte)(modelId & 0xFF);
        payload[4] = (byte)((modelId >> 8) & 0xFF);
        payload[5] = statusByte;
        payload[6] = earbudByte;
        payload[7] = caseAndChargingByte;
        payload[8] = lidCounter;
        return payload;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool HadDelegate, IntPtr Result) InvokeKeyboardDelegateNoInline(
        WeakRefTrackingNativeHost native,
        int nCode,
        IntPtr wParam,
        IntPtr lParam)
    {
        var proc = native.TryGetKeyboardDelegate();
        return proc is null ? (false, IntPtr.Zero) : (true, proc(nCode, wParam, lParam));
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static readonly IntPtr FakeNextHookResult = (IntPtr)0x1234;

    private static (bool Ok, string Detail) RunOnDedicatedStaDispatcher(Func<Dispatcher, (bool Ok, string Detail)> body)
    {
        (bool Ok, string Detail) result = (false, "STA 未执行");
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources["IconFont"] = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    app.Resources["UiFont"] = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                result = body(Dispatcher.CurrentDispatcher);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(15_000))
            return (false, "STA 超时");

        return error is not null ? (false, $"{error.GetType().Name}: {error.Message}") : result;
    }

    /// <summary>
    /// 模拟 Win32 原生注册表：仅以 WeakReference 追踪委托（对应非托管函数指针无 GC 根），
    /// 并在反注册执行瞬间强制全量 GC，精确验证托管委托是否在反注册前仍被强根持有。
    /// </summary>
    private sealed class WeakRefTrackingNativeHost : SideAlertsProvider.ISideAlertsNative
    {
        private WeakReference<SideAlertsProvider.LowLevelKeyboardProc>? _kbWeak;
        private WeakReference<SideAlertsProvider.DeviceNotifyCallbackRoutine>? _brightnessWeak;
        public bool ThrowOnReadVk { get; set; }
        public bool ThrowOnReadCapsLock { get; set; }
        public int KeyboardSetCount { get; private set; }
        public int KeyboardUnhookCount { get; private set; }
        public int LastKeyboardUnhookThreadId { get; private set; }
        public bool KeyboardAliveDuringUnhook { get; private set; }
        public int CallNextHookCount { get; private set; }

        public int BrightnessUnregisterCount { get; private set; }
        public bool BrightnessAliveDuringUnregister { get; private set; }

        public bool IsKeyboardDelegateAlive => _kbWeak is not null && _kbWeak.TryGetTarget(out _);
        public bool IsBrightnessDelegateAlive => _brightnessWeak is not null && _brightnessWeak.TryGetTarget(out _);

        public SideAlertsProvider.LowLevelKeyboardProc? TryGetKeyboardDelegate()
            => _kbWeak is not null && _kbWeak.TryGetTarget(out var d) ? d : null;

        public IntPtr SetLowLevelKeyboardHook(SideAlertsProvider.LowLevelKeyboardProc proc)
        {
            KeyboardSetCount++;
            _kbWeak = new WeakReference<SideAlertsProvider.LowLevelKeyboardProc>(proc);
            return (IntPtr)0x1001;
        }

        public bool UnhookWindowsHookEx(IntPtr hook)
        {
            ForceFullGc();
            KeyboardUnhookCount++;
            LastKeyboardUnhookThreadId = Environment.CurrentManagedThreadId;
            KeyboardAliveDuringUnhook = IsKeyboardDelegateAlive;
            return true;
        }

        public IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam)
        {
            CallNextHookCount++;
            return FakeNextHookResult;
        }

        public int ReadVirtualKeyCode(IntPtr lParam)
        {
            if (ThrowOnReadVk)
                throw new InvalidOperationException("simulated vk read error");
            return 0x14;
        }

        public bool ReadCapsLockOn()
        {
            if (ThrowOnReadCapsLock)
                throw new InvalidOperationException("simulated caps read error");
            return false;
        }

        public bool TryRegisterBrightness(SideAlertsProvider.DeviceNotifyCallbackRoutine callback, out IntPtr handle)
        {
            _brightnessWeak = new WeakReference<SideAlertsProvider.DeviceNotifyCallbackRoutine>(callback);
            handle = (IntPtr)0x2001;
            return true;
        }

        public void UnregisterBrightness(IntPtr handle)
        {
            ForceFullGc();
            BrightnessUnregisterCount++;
            BrightnessAliveDuringUnregister = IsBrightnessDelegateAlive;
        }
    }

    /// <summary>
    /// 模拟 Win32 RtlUnsubscribeWnfStateChangeNotification / PowerSettingUnregisterNotification
    /// 的同步等待在途回调语义：Unsubscribe 必须等到回调线程退出后才返回。
    /// </summary>
    private sealed class BlockingUnsubscribeBackend(
        ManualResetEventSlim proceedCallback,
        ManualResetEventSlim callbackExited) : IPowerSaverBackend
    {
        private Action? _capturedCallback;

        public bool WnfOn { get; set; }
        public bool UnsubscribeCompletedWithoutTimeout { get; private set; }

        public PowerSaverHardwareSnapshot ReadSnapshot() => new(
            HasSystemPower: true,
            HasBattery: true,
            IsOnAcPower: true,
            BatteryPercent: 80,
            LegacyBatterySaverFlag: false,
            WinRtEnergySaverOn: false,
            SupportsWnfEnergySaver: true,
            WnfEnergySaverOn: WnfOn,
            DcThresholdPercent: 20,
            CanWriteDcThreshold: true);

        public bool TrySetWnfEnergySaver(bool enable, out int errorCode)
        {
            WnfOn = enable;
            errorCode = 0;
            return true;
        }

        public bool TryReadDcThreshold(out uint threshold)
        {
            threshold = 20;
            return true;
        }

        public bool TryWriteDcThreshold(uint threshold, out uint errorCode)
        {
            errorCode = 0;
            return true;
        }

        public void Subscribe(Action onChanged) => _capturedCallback = onChanged;

        public void InvokeCapturedCallback() => _capturedCallback?.Invoke();

        public void Unsubscribe()
        {
            proceedCallback.Set();
            UnsubscribeCompletedWithoutTimeout = callbackExited.Wait(TimeSpan.FromSeconds(3));
            _capturedCallback = null;
        }

        public void Dispose() => _capturedCallback = null;
    }
}
