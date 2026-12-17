using System.Windows;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Shima.Providers;

namespace WeatherProbe;

public static class PowerRefreshTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 电量锁定视图自动刷新自检（PowerProvider + IslandWindow）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ---- 1. PowerProvider 状态轮询变化通知 + 去重 + 生命周期 ----
        {
            var gate = new object();
            var rawStatus = new NativeMethods.SYSTEM_POWER_STATUS
            {
                ACLineStatus = 1,
                BatteryFlag = 8,
                BatteryLifePercent = 74,
                BatteryLifeTime = -1,
            };

            int statusEvents = 0;
            int transientEvents = 0;
            IslandActivity? lastTransient = null;

            using var power = new PowerProvider(
                airPods: null,
                powerStatusReader: () =>
                {
                    lock (gate) return (true, rawStatus);
                },
                pollInterval: TimeSpan.FromHours(1));

            power.StatusChanged += () => Interlocked.Increment(ref statusEvents);
            power.ActivityChanged += a =>
            {
                Interlocked.Increment(ref transientEvents);
                lastTransient = a;
            };

            power.StartAsync().GetAwaiter().GetResult();
            var initCountsOk = Volatile.Read(ref statusEvents) == 0 && Volatile.Read(ref transientEvents) == 0;

            // 状态未变化时轮询必须完全去重
            power.PollNowForTest();
            var dedupOk = Volatile.Read(ref statusEvents) == 0 && Volatile.Read(ref transientEvents) == 0;

            // 充电百分比变化：触发 StatusChanged，不触发瞬时插拔弹窗
            lock (gate) rawStatus.BatteryLifePercent = 75;
            power.PollNowForTest();
            var peekAfterPct = power.BuildPeek();
            var pctOk = Volatile.Read(ref statusEvents) == 1
                && Volatile.Read(ref transientEvents) == 0
                && peekAfterPct?.Title == "Battery 75%"
                && peekAfterPct?.Subtitle == "Charging";

            // 重复同状态再去重一次
            power.PollNowForTest();
            var dedup2Ok = Volatile.Read(ref statusEvents) == 1;

            // 拔掉电源并出现剩余分钟估算：同时触发瞬时事件与 StatusChanged
            lock (gate)
            {
                rawStatus.ACLineStatus = 0;
                rawStatus.BatteryFlag = 1;
                rawStatus.BatteryLifeTime = 7200; // 2 h 0 min
            }
            power.PollNowForTest();
            var peekAfterUnplug = power.BuildPeek();
            var unplugOk = Volatile.Read(ref statusEvents) == 2
                && Volatile.Read(ref transientEvents) == 1
                && lastTransient?.Title == "On battery"
                && peekAfterUnplug?.Title == "Battery 75%"
                && peekAfterUnplug?.Subtitle == "About 2 h 0 min left";

            // 剩余时间跨过整分钟边界：触发 StatusChanged 更新预估文本
            lock (gate) rawStatus.BatteryLifeTime = 7140; // 1 h 59 min
            power.PollNowForTest();
            var peekAfterMinute = power.BuildPeek();
            var minuteOk = Volatile.Read(ref statusEvents) == 3
                && peekAfterMinute?.Subtitle == "About 1 h 59 min left";

            // Stop 后静默不触发
            power.Stop();
            lock (gate) rawStatus.BatteryLifePercent = 76;
            power.PollNowForTest();
            var stopOk = Volatile.Read(ref statusEvents) == 3 && Volatile.Read(ref transientEvents) == 1;

            Check("PowerProvider 在电量百分比 / 插拔 / 剩余分钟变化时触发 StatusChanged 且同态去重",
                initCountsOk && dedupOk && pctOk && dedup2Ok && unplugOk && minuteOk && stopOk,
                $"init={initCountsOk}, dedup1={dedupOk}, pct={pctOk}, dedup2={dedup2Ok}, unplug={unplugOk}, min={minuteOk}, stop={stopOk}, statusEv={statusEvents}, transEv={transientEvents}");
        }

        // D04 低电量拔电优先发低电告警，充电后可再次提醒。
        foreach (var (percent, expectedId, priority) in new[]
        {
            (8, "power:low10", ActivityPriority.Critical),
            (15, "power:low20", ActivityPriority.High),
            (60, "power:battery", ActivityPriority.High),
        })
        {
            var status = new NativeMethods.SYSTEM_POWER_STATUS { ACLineStatus = 1, BatteryLifePercent = (byte)percent };
            using var power = new PowerProvider(null, () => (true, status), TimeSpan.FromHours(1));
            var events = new List<IslandActivity>();
            power.ActivityChanged += a => { if (a is not null) events.Add(a); };
            power.StartAsync().GetAwaiter().GetResult();
            status.ACLineStatus = 0;
            power.PollNowForTest();
            status.BatteryLifePercent--;
            power.PollNowForTest();
            status.ACLineStatus = 1;
            power.PollNowForTest();
            status.ACLineStatus = 0;
            power.PollNowForTest();
            Check($"D04 拔电 {percent}% 告警优先且同档不重复，再接电后复位",
                events.Count == 3 && events[0].Id == expectedId && events[0].Priority == priority
                    && events[1].Id == "power:ac" && events[2].Id == expectedId && events[2].Priority == priority,
                string.Join(", ", events.Select(e => $"{e.Id}/{e.Priority}")));
        }

        // D13 未知或读取失败都不能改变供电方式、告警档位、里程碑基线。
        foreach (byte source in new byte[] { 1, 0 })
        {
            var status = new NativeMethods.SYSTEM_POWER_STATUS { ACLineStatus = source, BatteryLifePercent = 75 };
            bool readable = true;
            using var power = new PowerProvider(null, () => (readable, status), TimeSpan.FromHours(1));
            var events = new List<string>();
            var milestones = new List<int>();
            power.ActivityChanged += a => { if (a is not null) events.Add(a.Id); };
            power.BatteryDropMilestone += milestones.Add;
            power.ChargeThresholdReached += milestones.Add;
            power.StartAsync().GetAwaiter().GetResult();
            status.ACLineStatus = 255;
            status.BatteryLifePercent = source == 1 ? (byte)98 : (byte)8;
            power.PollNowForTest();
            readable = false;
            power.PollNowForTest();
            readable = true;
            status.ACLineStatus = source;
            status.BatteryLifePercent = 75;
            power.PollNowForTest();
            var silent = events.Count == 0 && milestones.Count == 0;
            status.BatteryLifePercent = source == 1 ? (byte)80 : (byte)70;
            power.PollNowForTest();
            status.ACLineStatus = 255;
            power.PollNowForTest();
            status.ACLineStatus = (byte)(1 - source);
            power.PollNowForTest();
            Check($"D13 AC={source} 短暂未知时静默，确认变化后仅提醒一次",
                silent && milestones.SequenceEqual([source == 1 ? 80 : 70])
                    && events.SequenceEqual([source == 1 ? "power:battery" : "power:ac"]),
                $"events={string.Join(",", events)}, milestones={string.Join(",", milestones)}");
        }

        // D14 唤醒时静默同步快照，首次有效轮询确认告警。如果已经接电则取消告警。
        foreach (bool plugIn in new[] { false, true })
        {
            var status = new NativeMethods.SYSTEM_POWER_STATUS { ACLineStatus = 0, BatteryLifePercent = 30 };
            using var power = new PowerProvider(null, () => (true, status), TimeSpan.FromHours(1));
            var events = new List<string>();
            power.ActivityChanged += a => { if (a is not null) events.Add(a.Id); };
            power.StartAsync().GetAwaiter().GetResult();
            status.BatteryLifePercent = 8;
            power.ResumeForTest();
            power.ResumeForTest();
            status.ACLineStatus = 255;
            power.PollNowForTest();
            var silent = events.Count == 0;
            status.ACLineStatus = plugIn ? (byte)1 : (byte)0;
            status.BatteryLifePercent = 7;
            power.PollNowForTest();
            power.ResumeForTest();
            power.PollNowForTest();
            Check($"D14 连续唤醒后确认电量（接电={plugIn}）",
                silent && events.SequenceEqual([plugIn ? "power:ac" : "power:low10"]),
                string.Join(",", events));
        }

        // ---- 2. STA WPF：锁定「电量」视图时无需手动刷新即可随后台变化自动更新 UI 与进度 ----
        {
            string? staError = null;
            bool initUiOk = false, pctUiOk = false, unplugUiOk = false, minuteUiOk = false, unpinOk = false;
            string detail = "";

            bool powerTransitionsOk = false;
            var sta = new Thread(() =>
            {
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

                    VerifyVisualSuspension();
                    powerTransitionsOk = true;
                    var gate = new object();
                    var rawStatus = new NativeMethods.SYSTEM_POWER_STATUS
                    {
                        ACLineStatus = 1,
                        BatteryFlag = 8,
                        BatteryLifePercent = 74,
                        BatteryLifeTime = -1,
                    };

                    using var scheduler = new ActivityScheduler();
                    var clock = new ClockProvider();
                    using var power = new PowerProvider(
                        airPods: null,
                        powerStatusReader: () =>
                        {
                            lock (gate) return (true, rawStatus);
                        },
                        pollInterval: TimeSpan.FromHours(1));

                    scheduler.Register(clock);
                    scheduler.Register(power);
                    clock.StartAsync().GetAwaiter().GetResult();
                    power.StartAsync().GetAwaiter().GetResult();

                    var win = new IslandWindow();
                    try
                    {
                        win.BindScheduler(scheduler);
                        win.BindPower(power);

                        var batteryView = new IslandView("\uE83E", "Battery", power.Id, power.BuildPeek);
                        win.SetPeekForTest(batteryView);
                        FlushDispatcher(DispatcherPriority.Background);

                        initUiOk = win.CompactTitle.Text == "Battery 74%"
                            && win.CompactSubtitle.Text == "Charging"
                            && win.ExpandedTitle.Text == "Battery 74%"
                            && win.ExpandedSubtitle.Text == "Charging"
                            && Math.Abs((scheduler.Peek()?.Progress ?? -1) - 0.74) < 1e-6;

                        // 模拟电量上涨 74% -> 75%（不调用 SetPeekForTest）
                        lock (gate) rawStatus.BatteryLifePercent = 75;
                        power.PollNowForTest();
                        FlushDispatcher(DispatcherPriority.Background);

                        pctUiOk = win.CompactTitle.Text == "Battery 75%"
                            && win.CompactSubtitle.Text == "Charging"
                            && win.ExpandedTitle.Text == "Battery 75%"
                            && win.ExpandedSubtitle.Text == "Charging"
                            && Math.Abs((scheduler.Peek()?.Progress ?? -1) - 0.75) < 1e-6;

                        // 模拟拔掉充电器（不调用 SetPeekForTest）
                        lock (gate)
                        {
                            rawStatus.ACLineStatus = 0;
                            rawStatus.BatteryFlag = 1;
                            rawStatus.BatteryLifeTime = 5400; // 1 h 30 min
                        }
                        power.PollNowForTest();
                        FlushDispatcher(DispatcherPriority.Background);

                        unplugUiOk = win.CompactTitle.Text == "Battery 75%"
                            && win.CompactSubtitle.Text == "About 1 h 30 min left"
                            && win.ExpandedTitle.Text == "Battery 75%"
                            && win.ExpandedSubtitle.Text == "About 1 h 30 min left";

                        // 模拟剩余时间变动（1 h 30 min -> 1 h 29 min）
                        lock (gate) rawStatus.BatteryLifeTime = 5340;
                        power.PollNowForTest();
                        FlushDispatcher(DispatcherPriority.Background);

                        minuteUiOk = win.CompactSubtitle.Text == "About 1 h 29 min left"
                            && win.ExpandedSubtitle.Text == "About 1 h 29 min left";

                        // 解除锁定后不再抢占主位，且刷新不回跳至电量
                        win.SetPeekForTest(null);
                        FlushDispatcher(DispatcherPriority.Background);

                        lock (gate) rawStatus.BatteryLifePercent = 76;
                        power.PollNowForTest();
                        FlushDispatcher(DispatcherPriority.Background);

                        unpinOk = !string.Equals(scheduler.Peek()?.ProviderId, power.Id, StringComparison.Ordinal)
                            && win.CompactTitle.Text != "Battery 76%";

                        detail = $"init={initUiOk}, pct={pctUiOk}({win.CompactTitle.Text}), unplug={unplugUiOk}, min={minuteUiOk}, unpin={unpinOk}";
                    }
                    finally
                    {
                        win.Close();
                    }
                }
                catch (Exception ex)
                {
                    staError = ex.ToString();
                }
            });

            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            if (!sta.Join(15_000))
                staError = "STA 线程超时";

            Check("20 次锁屏、息屏、挂起、全屏和隐藏叠加，注册失败回退与关闭后不复活",
                powerTransitionsOk, staError ?? "未完成");
            Check("STA UI：锁定电量视图期间电量百分比 / 插拔 / 剩余分钟自动刷新且解锁后互不干扰",
                staError is null && initUiOk && pctUiOk && unplugUiOk && minuteUiOk && unpinOk,
                staError ?? detail);
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static void VerifyVisualSuspension()
    {
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        var installed = 0;
        var removed = 0;
        using var service = new SystemPowerStateService(Dispatcher.CurrentDispatcher)
        {
            RegisterDisplay = hwnd => hwnd == 99 ? 0 : ++installed,
            UnregisterDisplay = _ => removed++,
        };
        var data = System.Runtime.InteropServices.Marshal.AllocHGlobal(24);
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(new Guid("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5"), data, false);
            void Notify(int hwnd, int status, int bytes = 4)
            {
                System.Runtime.InteropServices.Marshal.WriteInt32(data, 16, bytes);
                System.Runtime.InteropServices.Marshal.WriteInt32(data, 20, status);
                service.HandleMessage(hwnd, 0x218, 0x8013, data);
            }

            service.AttachDisplay(1);
            service.AttachDisplay(1);
            Notify(1, 0, 2);
            Notify(2, 0);
            Require(installed == 1 && !service.DesktopPaused, "duplicate registration or invalid payload");
            Notify(1, 0);
            Notify(1, 3);
            Require(service.DesktopPaused, "display off lost");
            Notify(1, 2);
            Require(!service.DesktopPaused, "dim should still render");
            Notify(1, 0);
            service.AttachDisplay(99);
            Require(!service.DesktopPaused && removed == 1, "failed registration left island frozen");
            service.AttachDisplay(2);
            Notify(1, 0);
            Require(!service.DesktopPaused, "stale HWND");
            Notify(2, 0);
            Notify(2, 1);
            Require(!service.DesktopPaused, "display on");
            service.Dispose();
            service.Dispose();
            Notify(2, 0);
            Require(!service.DesktopPaused && installed == removed, "registration leak");
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(data);
        }

        var win = new IslandWindow();
        int paused = 0, resumed = 0, desktop = 0;
        win.VisualSuspensionChanged += off => { if (off) paused++; else resumed++; };
        win.DesktopSuspensionChanged += _ => desktop++;
        try
        {
            win.SetMonitorTarget(MonitorTargetMode.FollowCursor, null);
            win.SetActivityForTest(new IslandActivity { Id = "clock:test", ProviderId = "clock", Title = "12:34" });
            for (var round = 1; round <= 20; round++)
            {
                win.SetVisualPauseForTest(VisualPauseReason.Locked, true);
                win.SetVisualPauseForTest(VisualPauseReason.Locked, true);
                win.SetVisualPauseForTest(VisualPauseReason.DisplayOff, true);
                win.ApplyFullscreenYieldForTest(true);
                win.SetVisualPauseForTest(VisualPauseReason.Suspended, true);
                win.SetVisualPauseForTest(VisualPauseReason.DisplayOff, false);
                win.ApplyFullscreenYieldForTest(false);
                win.SetVisualPauseForTest(VisualPauseReason.Suspended, false);
                win.ToggleExpanded();
                var width = win.CurrentWidth;
                win.StepRenderFrameForTest(0.5);
                Require(win.IsVisualSuspended && !win.IsRenderHooked && !win.IsFollowCursorTimerRunningForTest
                    && !win.IsExpandedClockRunningForTest && win.CurrentWidth == width, "resume before unlock");
                win.SetVisualPauseForTest(VisualPauseReason.Hidden, true);
                win.SetVisualPauseForTest(VisualPauseReason.Locked, false);
                Require(win.IsVisualSuspended && !win.IsRenderHooked, "resume while hidden");
                win.SetVisualPauseForTest(VisualPauseReason.Hidden, false);
                Require(!win.IsVisualSuspended && win.IsFollowCursorTimerRunningForTest
                    && paused == round && resumed == round && desktop == 2 * round, "unexpected transition count");
            }
            win.ApplyFullscreenYieldForTest(true);
            win.SetVisualPauseForTest(VisualPauseReason.Suspended, true);
            win.ApplyFullscreenYieldForTest(false);
            win.TriggerAgyBannerForTest("model", "test");
            win.TriggerCapsLockForTest(true);
            win.RequestBackdropForTest(displayChanged: true);
            win.TickBackdropForTest();
            Require(!win.IsAgyBannerActive && !win.IsMilestoneBannerActive && !win.IsBackdropSamplerRunningForTest
                && win.MilestoneBannerQueueCount == 0 && !win.IsRenderHooked, "work queued during suspend");
        }
        finally { win.Close(); }
        win.SetVisualPauseForTest(VisualPauseReason.Suspended, false);
        Require(!win.IsRenderHooked && !win.IsFollowCursorTimerRunningForTest && resumed == 20, "resume after close");
    }

    private static void FlushDispatcher(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
