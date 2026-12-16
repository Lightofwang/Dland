using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using Windows.Networking.Connectivity;

namespace WeatherProbe;

public static class UsbNetworkTests
{
    public static bool Run()
    {
        Console.WriteLine("=== USB 外接存储与网络状态自检（UsbDeviceProvider / NetworkStatusProvider）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ===== 1. UsbDeviceProvider.ParseDriveLetters =====

        var emptyMask = UsbDeviceProvider.ParseDriveLetters(0);
        Check("ParseDriveLetters(0) 返回空列表",
            emptyMask.Count == 0,
            $"Count={emptyMask.Count}");

        var bit4 = UsbDeviceProvider.ParseDriveLetters(1u << 4);
        Check("ParseDriveLetters(bit 4) 解析为 E:",
            bit4.Count == 1 && bit4[0] == "E:",
            $"得到 [{string.Join(", ", bit4)}]");

        var multiMask = UsbDeviceProvider.ParseDriveLetters((1u << 4) | (1u << 6) | (1u << 12));
        Check("ParseDriveLetters 多盘符位掩码按顺序解析",
            multiMask.SequenceEqual(["E:", "G:", "M:"]),
            $"得到 [{string.Join(", ", multiMask)}]");

        var bit25 = UsbDeviceProvider.ParseDriveLetters(1u << 25);
        Check("ParseDriveLetters(bit 25) 解析为 Z:",
            bit25.Count == 1 && bit25[0] == "Z:",
            $"得到 [{string.Join(", ", bit25)}]");

        var highBitsOnly = UsbDeviceProvider.ParseDriveLetters(0xFC00_0000u);
        Check("ParseDriveLetters 忽略 26..31 越界高位",
            highBitsOnly.Count == 0,
            $"得到 [{string.Join(", ", highBitsOnly)}]");

        var mixedHighBits = UsbDeviceProvider.ParseDriveLetters((1u << 4) | 0xFC00_0000u);
        Check("ParseDriveLetters 混合合法位与越界高位只保留合法盘符",
            mixedHighBits.SequenceEqual(["E:"]),
            $"得到 [{string.Join(", ", mixedHighBits)}]");

        // ===== 2. 容量格式化与 USB 活动构造 =====

        Check("FormatByteSize 覆盖 B/KB/MB/GB/TB 与负数边界",
            UsbDeviceProvider.FormatByteSize(-1) == "0 B"
            && UsbDeviceProvider.FormatByteSize(0) == "0 B"
            && UsbDeviceProvider.FormatByteSize(512) == "512 B"
            && UsbDeviceProvider.FormatByteSize(1024) == "1 KB"
            && UsbDeviceProvider.FormatByteSize(1536L * 1024) == "1.5 MB"
            && UsbDeviceProvider.FormatByteSize(32L << 30) == "32 GB"
            && UsbDeviceProvider.FormatByteSize((long)(1.5 * (1L << 40))) == "1.5 TB",
            $"GB={UsbDeviceProvider.FormatByteSize(32L << 30)}, TB={UsbDeviceProvider.FormatByteSize((long)(1.5 * (1L << 40)))}");

        var detailWithLabel = UsbDeviceProvider.FormatDriveDetail("BACKUP", 32L << 30, 64L << 30);
        Check("FormatDriveDetail 带卷标与可用空间（默认英文）",
            detailWithLabel == "BACKUP · Free 32 GB / 64 GB",
            $"得到「{detailWithLabel}」");

        var detailNoLabel = UsbDeviceProvider.FormatDriveDetail("  ", 16L << 30, 64L << 30);
        Check("FormatDriveDetail 无卷标只展示可用空间（默认英文）",
            detailNoLabel == "Free 16 GB / 64 GB",
            $"得到「{detailNoLabel}」");

        Check("FormatDriveDetail 无可用信息返回 null",
            UsbDeviceProvider.FormatDriveDetail(null, null, null) is null,
            "未返回 null");

        var usbArrival = UsbDeviceProvider.BuildUsbActivity(["E:"], isArrival: true, detail: "Free 28 GB / 64 GB");
        Check("BuildUsbActivity 接入活动字段完整准确（默认英文）",
            usbArrival.Id == "usb:in:E:"
            && usbArrival.ProviderId == UsbDeviceProvider.ProviderKey
            && usbArrival.Priority == ActivityPriority.Normal
            && usbArrival.Glyph == "\uE88E"
            && usbArrival.Title == "E: connected"
            && usbArrival.Subtitle == "Free 28 GB / 64 GB"
            && usbArrival.AccentColor == Color.FromRgb(0x60, 0xA5, 0xFA)
            && usbArrival.AutoDismissAfter == TimeSpan.FromSeconds(3.5)
            && !usbArrival.WantsMainSlot,
            $"Id={usbArrival.Id} Title={usbArrival.Title} Sub={usbArrival.Subtitle} Color={usbArrival.AccentColor}");

        var usbArrivalFallback = UsbDeviceProvider.BuildUsbActivity(["E:"], isArrival: true, detail: null);
        Check("BuildUsbActivity 接入无空间信息回落「External storage」",
            usbArrivalFallback.Subtitle == "External storage",
            $"Subtitle=「{usbArrivalFallback.Subtitle}」");

        var usbRemoval = UsbDeviceProvider.BuildUsbActivity(["E:"], isArrival: false, detail: null);
        Check("BuildUsbActivity 安全弹出活动字段完整准确（默认英文）",
            usbRemoval.Id == "usb:out:E:"
            && usbRemoval.ProviderId == UsbDeviceProvider.ProviderKey
            && usbRemoval.Priority == ActivityPriority.Normal
            && usbRemoval.Glyph == "\uE88E"
            && usbRemoval.Title == "E: safely ejected"
            && usbRemoval.Subtitle == "Safe to remove"
            && usbRemoval.AccentColor == Color.FromRgb(0x34, 0xC7, 0x59)
            && usbRemoval.AutoDismissAfter == TimeSpan.FromSeconds(3.5)
            && !usbRemoval.WantsMainSlot,
            $"Id={usbRemoval.Id} Title={usbRemoval.Title} Sub={usbRemoval.Subtitle} Color={usbRemoval.AccentColor}");

        var usbMulti = UsbDeviceProvider.BuildUsbActivity(["E:", "F:"], isArrival: true, detail: null);
        Check("BuildUsbActivity 多盘符格式化（默认英文）",
            usbMulti.Id == "usb:in:E:, F:" && usbMulti.Title == "E:, F: connected",
            $"Id={usbMulti.Id} Title={usbMulti.Title}");

        // ===== 3. UsbDeviceProvider.HandleDeviceChange：未启动忽略 / 1500ms 去重 / 非阻塞 / 异常兜底 =====

        long fakeClockMs = 1000;
        var usbEvents = new List<IslandActivity>();
        using var arrivalGate = new ManualResetEventSlim();
        var probeShouldThrow = false;
        int callerThreadId = Environment.CurrentManagedThreadId;
        int probeThreadId = -1;

        using var usb = new UsbDeviceProvider(
            clockMs: () => Volatile.Read(ref fakeClockMs),
            driveDetailProbe: drives =>
            {
                probeThreadId = Environment.CurrentManagedThreadId;
                if (probeShouldThrow) throw new IOException("Simulated BitLocker locked volume");
                return $"可用 10 GB / 32 GB";
            });

        usb.ActivityChanged += activity =>
        {
            if (activity is null) return;
            lock (usbEvents) usbEvents.Add(activity);
            arrivalGate.Set();
        };

        // 未 StartAsync 时应静默忽略
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4);
        Thread.Sleep(50);
        Check("UsbDeviceProvider 未启动时忽略 WM_DEVICECHANGE",
            CountOf(usbEvents) == 0,
            $"收到 {CountOf(usbEvents)} 条");

        usb.StartAsync().GetAwaiter().GetResult();

        // 非卷设备、空 lParam、网络映射盘应被过滤
        usb.HandleDeviceChange(new IntPtr(UsbDeviceProvider.DBT_DEVICEARRIVAL), IntPtr.Zero);
        DispatchVolumeEvent(usb, 0x0007, 1u << 4); // DBT_DEVNODES_CHANGED
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4, deviceType: 0x00000005);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4, flags: UsbDeviceProvider.DBTF_NET);
        Thread.Sleep(50);
        Check("UsbDeviceProvider 过滤空指针/无关事件/非卷设备/网络映射盘",
            CountOf(usbEvents) == 0,
            $"误发 {CountOf(usbEvents)} 条");

        // 首次接入 E:（t = 1000），验证异步探测并成功发出
        arrivalGate.Reset();
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4);
        var arrived = arrivalGate.Wait(2000);
        Check("UsbDeviceProvider 接入 E: 后台探测并发出通知",
            arrived
            && CountOf(usbEvents) == 1
            && usbEvents[0].Id == "usb:in:E:"
            && usbEvents[0].Subtitle == "可用 10 GB / 32 GB"
            && probeThreadId != callerThreadId,
            $"arrived={arrived} count={CountOf(usbEvents)} sameThread={probeThreadId == callerThreadId}");

        // 1500ms 内重复接入 E:（t = 1800，间隔 800ms）应被去重
        Interlocked.Exchange(ref fakeClockMs, 1800);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4);
        Thread.Sleep(50);
        Check("UsbDeviceProvider 1500ms 内同盘符同方向去重",
            CountOf(usbEvents) == 1,
            $"收到 {CountOf(usbEvents)} 条");

        // 同盘符但反向（安全弹出，t = 1800）不得被接入去重吃掉
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEREMOVECOMPLETE, 1u << 4);
        Check("UsbDeviceProvider 同盘符弹出不被接入去重误杀",
            CountOf(usbEvents) == 2 && usbEvents[1].Id == "usb:out:E:",
            $"count={CountOf(usbEvents)}");

        // 1500ms 内重复弹出 E:（t = 2200，间隔 400ms）应被去重
        Interlocked.Exchange(ref fakeClockMs, 2200);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEREMOVECOMPLETE, 1u << 4);
        Check("UsbDeviceProvider 1500ms 内重复弹出被去重",
            CountOf(usbEvents) == 2,
            $"count={CountOf(usbEvents)}");

        // 超过 1500ms 后再次接入 E:（t = 2500，间隔 1500ms）且模拟 BitLocker 异常 -> 应回落「External storage」
        probeShouldThrow = true;
        Interlocked.Exchange(ref fakeClockMs, 2500);
        arrivalGate.Reset();
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEARRIVAL, 1u << 4);
        var bitlockerArrived = arrivalGate.Wait(2000);
        Check("UsbDeviceProvider 超过 1500ms 放行且 BitLocker 异常安全回落",
            bitlockerArrived
            && CountOf(usbEvents) == 3
            && usbEvents[2].Id == "usb:in:E:"
            && usbEvents[2].Subtitle == "External storage",
            $"arrived={bitlockerArrived} count={CountOf(usbEvents)} sub={GetSub(usbEvents, 2)}");

        // Stop() 后应忽略后续事件
        usb.Stop();
        Interlocked.Exchange(ref fakeClockMs, 5000);
        DispatchVolumeEvent(usb, UsbDeviceProvider.DBT_DEVICEREMOVECOMPLETE, 1u << 4);
        Check("UsbDeviceProvider Stop 后忽略后续事件",
            CountOf(usbEvents) == 3,
            $"count={CountOf(usbEvents)}");

        // D05 / D06：慢查询完成时，E: 已换盘，F: 留在原批次，重复广播的 G: 只需查询一次。
        using (var entered = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            long time = 0;
            var probes = 0;
            var changes = new System.Collections.Concurrent.ConcurrentQueue<IslandActivity>();
            using var storage = new UsbDeviceProvider(() => time, drives =>
            {
                if (Interlocked.Increment(ref probes) == 1)
                {
                    entered.Set();
                    release.Wait(5000);
                    return "old aggregate";
                }
                return "fresh";
            });
            storage.ActivityChanged += a => { if (a is not null) changes.Enqueue(a); };
            storage.StartAsync().GetAwaiter().GetResult();
            var pending = storage.ProcessDriveChange(["E:", "F:"], true);
            var blocked = entered.Wait(2000);
            time = 400;
            storage.ProcessDriveChange(["E:"], false).GetAwaiter().GetResult();
            time = 750;
            var replug = storage.ProcessDriveChange(["E:", "F:", "G:"], true);
            var duplicate = storage.ProcessDriveChange(["G:"], true);
            var finished = Task.WaitAll([replug, duplicate], 2500);
            release.Set();
            finished &= pending.Wait(2500);
            var messages = changes.ToArray();
            Check("慢盘拔出后不再发旧盘详情，仍在场的其他分区正常提示",
                blocked && finished && messages.Length == 3 && messages[2].Id == "usb:in:F:"
                && messages.All(a => a.Subtitle != "old aggregate"),
                string.Join(",", messages.Select(a => a.Id)));
            Check("750ms 重插与重叠广播按盘符去重",
                messages.Length == 3 && messages[0].Id == "usb:out:E:" && messages[1].Id == "usb:in:E:, G:"
                && messages[1].Subtitle == "fresh" && probes == 2,
                $"probes={probes}");
        }

        // ===== 4. NetworkStatusProvider.BuildTransitionActivity =====

        Check("Network Unknown -> Online 启动静默返回 null",
            NetworkStatusProvider.BuildTransitionActivity(
                NetworkConnectivityState.Unknown, NetworkConnectivityState.Online, "Home-WiFi") is null,
            "启动状态不应发通知");

        Check("Network Unknown -> Offline 启动静默返回 null",
            NetworkStatusProvider.BuildTransitionActivity(
                NetworkConnectivityState.Unknown, NetworkConnectivityState.Offline, null) is null,
            "启动离线不应发通知");

        Check("Network 同态迁移（Online/Offline/Captive）返回 null",
            NetworkStatusProvider.BuildTransitionActivity(
                NetworkConnectivityState.Online, NetworkConnectivityState.Online, "Home-WiFi") is null
            && NetworkStatusProvider.BuildTransitionActivity(
                NetworkConnectivityState.Offline, NetworkConnectivityState.Offline, null) is null
            && NetworkStatusProvider.BuildTransitionActivity(
                NetworkConnectivityState.CaptiveOrLocal, NetworkConnectivityState.CaptiveOrLocal, "Campus-WiFi") is null,
            "同态迁移误发了活动");

        var toOffline = NetworkStatusProvider.BuildTransitionActivity(
            NetworkConnectivityState.Online, NetworkConnectivityState.Offline, null);
        Check("Network Online -> Offline 返回红色高优断网通知（默认英文）",
            toOffline is not null
            && toOffline.Id == "network:offline"
            && toOffline.ProviderId == NetworkStatusProvider.ProviderKey
            && toOffline.Priority == ActivityPriority.High
            && toOffline.Glyph == "\uF384"
            && toOffline.Title == "Network disconnected"
            && toOffline.Subtitle == "Wi-Fi or network connection lost"
            && toOffline.AccentColor == Color.FromRgb(0xFF, 0x45, 0x3A)
            && toOffline.AutoDismissAfter == TimeSpan.FromSeconds(4)
            && !toOffline.WantsMainSlot,
            $"Id={toOffline?.Id} Title={toOffline?.Title} Sub={toOffline?.Subtitle} Color={toOffline?.AccentColor}");

        var toCaptiveNamed = NetworkStatusProvider.BuildTransitionActivity(
            NetworkConnectivityState.Online, NetworkConnectivityState.CaptiveOrLocal, "Campus-WiFi");
        var toCaptiveAnon = NetworkStatusProvider.BuildTransitionActivity(
            NetworkConnectivityState.Online, NetworkConnectivityState.CaptiveOrLocal, null);
        Check("Network Online -> CaptiveOrLocal 返回琥珀色受限通知（默认英文）",
            toCaptiveNamed is not null
            && toCaptiveNamed.Id == "network:captive"
            && toCaptiveNamed.ProviderId == NetworkStatusProvider.ProviderKey
            && toCaptiveNamed.Priority == ActivityPriority.Normal
            && toCaptiveNamed.Glyph == "\uE7BA"
            && toCaptiveNamed.Title == "Limited network"
            && toCaptiveNamed.Subtitle == "Campus-WiFi · sign-in required or limited"
            && toCaptiveNamed.AccentColor == Color.FromRgb(0xFF, 0xD6, 0x0A)
            && toCaptiveNamed.AutoDismissAfter == TimeSpan.FromSeconds(4)
            && !toCaptiveNamed.WantsMainSlot
            && toCaptiveAnon?.Subtitle == "Sign-in required or local only",
            $"Named={toCaptiveNamed?.Subtitle} Anon={toCaptiveAnon?.Subtitle}");

        var offlineToOnline = NetworkStatusProvider.BuildTransitionActivity(
            NetworkConnectivityState.Offline, NetworkConnectivityState.Online, "Home-WiFi");
        var offlineToOnlineAnon = NetworkStatusProvider.BuildTransitionActivity(
            NetworkConnectivityState.Offline, NetworkConnectivityState.Online, "  ");
        Check("Network Offline -> Online 返回绿色重连通知（默认英文）",
            offlineToOnline is not null
            && offlineToOnline.Id == "network:online"
            && offlineToOnline.ProviderId == NetworkStatusProvider.ProviderKey
            && offlineToOnline.Priority == ActivityPriority.Normal
            && offlineToOnline.Glyph == "\uE701"
            && offlineToOnline.Title == "Network reconnected"
            && offlineToOnline.Subtitle == "Home-WiFi restored"
            && offlineToOnline.AccentColor == Color.FromRgb(0x34, 0xC7, 0x59)
            && offlineToOnline.AutoDismissAfter == TimeSpan.FromSeconds(3.5)
            && !offlineToOnline.WantsMainSlot
            && offlineToOnlineAnon?.Subtitle == "Internet restored",
            $"Named={offlineToOnline?.Subtitle} Anon={offlineToOnlineAnon?.Subtitle}");

        var captiveToOnline = NetworkStatusProvider.BuildTransitionActivity(
            NetworkConnectivityState.CaptiveOrLocal, NetworkConnectivityState.Online, "Campus-WiFi");
        Check("Network CaptiveOrLocal -> Online 返回绿色重连通知（默认英文）",
            captiveToOnline is not null
            && captiveToOnline.Id == "network:online"
            && captiveToOnline.Subtitle == "Campus-WiFi restored"
            && captiveToOnline.AccentColor == Color.FromRgb(0x34, 0xC7, 0x59),
            $"Id={captiveToOnline?.Id} Sub={captiveToOnline?.Subtitle}");

        var switchedNet = NetworkStatusProvider.BuildTransitionActivity(
            NetworkConnectivityState.Online, NetworkConnectivityState.Online, "WiFi-A", "WiFi-B");
        var sameCaseSwitched = NetworkStatusProvider.BuildTransitionActivity(
            NetworkConnectivityState.Online, NetworkConnectivityState.Online, "WiFi-A", " wifi-a ");
        var emptySwitched = NetworkStatusProvider.BuildTransitionActivity(
            NetworkConnectivityState.Online, NetworkConnectivityState.Online, "WiFi-A", "  ");
        Check("Network Online(A) -> Online(B) 返回绿色切网通知，同名大小写与空名不误报",
            switchedNet is not null
            && switchedNet.Id == "network:switched"
            && switchedNet.Glyph == "\uE701"
            && switchedNet.Title == "Network switched"
            && switchedNet.Subtitle == "Connected to WiFi-B"
            && switchedNet.AccentColor == Color.FromRgb(0x34, 0xC7, 0x59)
            && sameCaseSwitched is null
            && emptySwitched is null,
            $"Id={switchedNet?.Id} Title={switchedNet?.Title} Sub={switchedNet?.Subtitle}");

        // 双语校验：切到中文后 USB & Network 均切换为中文文案，结束后恢复英文
        try
        {
            Loc.SetLanguage(UiLanguage.Zh);
            var zhDetail = UsbDeviceProvider.FormatDriveDetail("BACKUP", 32L << 30, 64L << 30);
            var zhIn = UsbDeviceProvider.BuildUsbActivity(["E:"], isArrival: true, detail: null);
            var zhOut = UsbDeviceProvider.BuildUsbActivity(["E:"], isArrival: false, detail: null);
            var zhOff = NetworkStatusProvider.BuildTransitionActivity(
                NetworkConnectivityState.Online, NetworkConnectivityState.Offline, null);
            var zhCap = NetworkStatusProvider.BuildTransitionActivity(
                NetworkConnectivityState.Online, NetworkConnectivityState.CaptiveOrLocal, "Campus-WiFi");
            var zhOn = NetworkStatusProvider.BuildTransitionActivity(
                NetworkConnectivityState.Offline, NetworkConnectivityState.Online, "Home-WiFi");
            var zhSw = NetworkStatusProvider.BuildTransitionActivity(
                NetworkConnectivityState.Online, NetworkConnectivityState.Online, "WiFi-A", "Office-5G");
            Check("USB & Network 切换中文后返回中文文案",
                zhDetail == "BACKUP · 可用 32 GB / 64 GB"
                && zhIn.Title == "E: 已接入" && zhIn.Subtitle == "外接存储"
                && zhOut.Title == "E: 已安全弹出" && zhOut.Subtitle == "可放心拔出"
                && zhOff?.Title == "网络已断开" && zhOff.Subtitle == "Wi-Fi 或网络连接中断"
                && zhCap?.Title == "网络受限" && zhCap.Subtitle == "Campus-WiFi · 需认证或受限"
                && zhOn?.Title == "网络已重连" && zhOn.Subtitle == "Home-WiFi 已恢复"
                && zhSw?.Title == "网络已切换" && zhSw.Subtitle == "已切换至 Office-5G",
                $"zhDetail={zhDetail} zhIn={zhIn.Title}/{zhIn.Subtitle} zhOff={zhOff?.Title} zhSw={zhSw?.Title}/{zhSw?.Subtitle}");
        }
        finally
        {
            Loc.SetLanguage(UiLanguage.En);
        }

        Check("MapConnectivityLevel 映射四档 WinRT 连通级别",
            NetworkStatusProvider.MapConnectivityLevel(NetworkConnectivityLevel.None) == NetworkConnectivityState.Offline
            && NetworkStatusProvider.MapConnectivityLevel(NetworkConnectivityLevel.LocalAccess) == NetworkConnectivityState.CaptiveOrLocal
            && NetworkStatusProvider.MapConnectivityLevel(NetworkConnectivityLevel.ConstrainedInternetAccess) == NetworkConnectivityState.CaptiveOrLocal
            && NetworkStatusProvider.MapConnectivityLevel(NetworkConnectivityLevel.InternetAccess) == NetworkConnectivityState.Online,
            "WinRT 级别映射异常");

        // ===== 5. NetworkStatusProvider 启动静默 + 防抖合并 + 实机只读探测 =====

        var fakeNetState = (NetworkConnectivityState.Online, (string?)"Home-WiFi");
        var netEvents = new List<IslandActivity>();
        using var netGate = new ManualResetEventSlim();

        using var net = new NetworkStatusProvider(
            probe: () => fakeNetState,
            debounceMs: 60,
            subscribeSystemEvents: false);

        net.ActivityChanged += activity =>
        {
            if (activity is null) return;
            lock (netEvents) netEvents.Add(activity);
            netGate.Set();
        };

        net.StartAsync().GetAwaiter().GetResult();
        Thread.Sleep(100);
        Check("NetworkStatusProvider StartAsync 静默采样不发通知",
            CountOf(netEvents) == 0,
            $"启动时误发 {CountOf(netEvents)} 条");

        // 模拟网卡抖动连发多次事件，最终落到 CaptiveOrLocal，应防抖合并为 1 条
        netGate.Reset();
        fakeNetState = (NetworkConnectivityState.Offline, null);
        net.NotifyNetworkChangeForTest();
        Thread.Sleep(15);
        fakeNetState = (NetworkConnectivityState.CaptiveOrLocal, "Campus-WiFi");
        net.NotifyNetworkChangeForTest();
        Thread.Sleep(15);
        net.NotifyNetworkChangeForTest();

        var debouncedFired = netGate.Wait(1500);
        Thread.Sleep(100);
        Check("NetworkStatusProvider 防抖合并抖动事件为单条受限通知",
            debouncedFired
            && CountOf(netEvents) == 1
            && netEvents[0].Id == "network:captive",
            $"fired={debouncedFired} count={CountOf(netEvents)} id={GetId(netEvents, 0)}");

        // 认证通过恢复 Online
        netGate.Reset();
        fakeNetState = (NetworkConnectivityState.Online, "Campus-WiFi");
        net.NotifyNetworkChangeForTest();
        var reconnected = netGate.Wait(1500);
        Check("NetworkStatusProvider 认证恢复后发出重连通知",
            reconnected
            && CountOf(netEvents) == 2
            && netEvents[1].Id == "network:online",
            $"fired={reconnected} count={CountOf(netEvents)} id={GetId(netEvents, 1)}");

        // 在线切换网络名（Campus-WiFi -> Mobile-5G），同名大小写（mobile-5g）不误报
        netGate.Reset();
        fakeNetState = (NetworkConnectivityState.Online, "Mobile-5G");
        net.NotifyNetworkChangeForTest();
        var switched = netGate.Wait(1500);
        fakeNetState = (NetworkConnectivityState.Online, "mobile-5g");
        net.NotifyNetworkChangeForTest();
        Thread.Sleep(110);
        Check("NetworkStatusProvider 在线切换网络名发出切网通知且同名大小写去重",
            switched
            && CountOf(netEvents) == 3
            && netEvents[2].Id == "network:switched"
            && GetSub(netEvents, 2) == "Connected to Mobile-5G",
            $"fired={switched} count={CountOf(netEvents)} id={GetId(netEvents, 2)} sub={GetSub(netEvents, 2)}");

        net.Stop();
        fakeNetState = (NetworkConnectivityState.Offline, null);
        net.NotifyNetworkChangeForTest();
        Thread.Sleep(100);
        Check("NetworkStatusProvider Stop 后忽略通知",
            CountOf(netEvents) == 3,
            $"count={CountOf(netEvents)}");

        // D07：旧离线采样必须同时丢弃事件和基线写入。
        using (var slowEntered = new ManualResetEventSlim())
        using (var slowRelease = new ManualResetEventSlim())
        using (var newResult = new ManualResetEventSlim())
        {
            int calls = 0;
            var changes = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var race = new NetworkStatusProvider(() =>
            {
                switch (Interlocked.Increment(ref calls))
                {
                    case 1: return (NetworkConnectivityState.Online, "Wi-Fi");
                    case 2:
                        slowEntered.Set();
                        slowRelease.Wait(5000);
                        return (NetworkConnectivityState.Offline, null);
                    default: return (NetworkConnectivityState.Online, "Ethernet");
                }
            }, debounceMs: 10);
            race.ActivityChanged += a => { changes.Enqueue(a!.Id); newResult.Set(); };
            race.StartAsync().GetAwaiter().GetResult();
            var slow = Task.Run(race.EvaluateConnectivityForTest);
            var blocked = slowEntered.Wait(2000);
            race.NotifyNetworkChangeForTest();
            var published = newResult.Wait(2500);
            slowRelease.Set();
            var finished = slow.Wait(2500);
            race.EvaluateConnectivityForTest();
            Check("切换网卡后迟到的断网结果不会覆盖新状态或触发虚假重连",
                blocked && published && finished && changes.SequenceEqual(["network:switched"]),
                string.Join(",", changes));
        }

        // 实机只读连通性探测（不输出真实 SSID/网络名，仅验证不抛异常且状态有效）
        var probeOk = false;
        var probedState = NetworkConnectivityState.Unknown;
        string? probeErr = null;
        try
        {
            var (state, _) = NetworkStatusProvider.ProbeCurrentConnectivity();
            probedState = state;
            probeOk = state is NetworkConnectivityState.Offline
                or NetworkConnectivityState.CaptiveOrLocal
                or NetworkConnectivityState.Online;
        }
        catch (Exception ex)
        {
            probeErr = $"{ex.GetType().Name}: {ex.Message}";
        }

        Check($"NetworkStatusProvider 实机只读探测不抛异常（当前={probedState}）",
            probeOk,
            probeErr ?? $"意外状态 {probedState}");

        var liveLifecycleOk = false;
        var liveStartupCount = 0;
        string? liveErr = null;
        try
        {
            using var live = new NetworkStatusProvider();
            live.ActivityChanged += _ => Interlocked.Increment(ref liveStartupCount);
            live.StartAsync().GetAwaiter().GetResult();
            live.Stop();
            liveLifecycleOk = liveStartupCount == 0;
        }
        catch (Exception ex)
        {
            liveErr = $"{ex.GetType().Name}: {ex.Message}";
        }

        Check("NetworkStatusProvider 实机订阅/启停无异常且启动零通知",
            liveLifecycleOk,
            liveErr ?? $"startupCount={liveStartupCount}");

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static void DispatchVolumeEvent(
        UsbDeviceProvider provider,
        int wParamEvent,
        uint unitMask,
        uint deviceType = UsbDeviceProvider.DBT_DEVTYP_VOLUME,
        ushort flags = 0)
    {
        var vol = new UsbDeviceProvider.DEV_BROADCAST_VOLUME
        {
            dbcv_size = (uint)Marshal.SizeOf<UsbDeviceProvider.DEV_BROADCAST_VOLUME>(),
            dbcv_devicetype = deviceType,
            dbcv_reserved = 0,
            dbcv_unitmask = unitMask,
            dbcv_flags = flags,
        };

        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<UsbDeviceProvider.DEV_BROADCAST_VOLUME>());
        try
        {
            Marshal.StructureToPtr(vol, ptr, false);
            provider.HandleDeviceChange(new IntPtr(wParamEvent), ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static int CountOf(List<IslandActivity> list)
    {
        lock (list) return list.Count;
    }

    private static string? GetId(List<IslandActivity> list, int index)
    {
        lock (list) return index < list.Count ? list[index].Id : null;
    }

    private static string? GetSub(List<IslandActivity> list, int index)
    {
        lock (list) return index < list.Count ? list[index].Subtitle : null;
    }
}
