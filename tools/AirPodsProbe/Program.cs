using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace AirPodsProbe;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static int Main(string[] args)
    {
        // 全局防写护栏：探针绝不允许覆盖用户真实的 %APPDATA%\Shima\config.json
        AppConfig.BlockDefaultPathWritesForTests = true;

        if (args.Any(a => a.Equals("--diag", StringComparison.OrdinalIgnoreCase)))
        {
            return RunLiveBluetoothDiagnostic();
        }

        if (args.Any(a => a.Equals("--sniff", StringComparison.OrdinalIgnoreCase)))
        {
            int seconds = 15;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i].Equals("--sniff", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(args[i + 1], out int parsed) &&
                    parsed is >= 3 and <= 120)
                {
                    seconds = parsed;
                    break;
                }
            }
            return RunLiveBleSniffer(seconds);
        }

        Console.WriteLine("=================================================");
        Console.WriteLine(" Shima AirPods BLE Parser & Service Test Suite ");
        Console.WriteLine("=================================================");
        Console.WriteLine();

        TestVector1_AirPodsPro2();
        TestVector2_AirPods3();
        TestVector3_AirPods4ANC_Flipped();
        TestInvalidAndEdgeCases();
        TestAirPodsServiceMockInjection();
        TestPowerProviderIntegration();
        TestTransientGlitchDebounce();
        TestErraticJumpRejection();
        TestUnknownModelAndIllegalTelemetryRejection();
        TestConnectionStateMachineAndWatchdog();
        TestNearbyAppleHijackAndRssiBounds();
        TestSystemBluetoothInstantPopupAndNoFakeDisconnect();
        TestAntiSpuriousPopupAndLidSmoothing();
        TestIconLoaderAndPowerCriticalEdgeCases();
        TestIconLoaderAndPowerIntegrationEdgeCases();
        TestEarDetectionParserDebounceAndAutoPauseStateMachine();
        TestCrossModelRejectionAndSameModelConflictDisarm();
        TestStrictOsBtAntiCrosstalkAndPrimaryHandoffAndRaceSafety();
        TestAllModelIconsCoverageAndGeometryIntegrity();
        TestAddressChangesAndBatteryExpiry();
        TestEarCommandLifecycleAsync().GetAwaiter().GetResult();
        TestBleLifecycle();

        Console.WriteLine();
        Console.WriteLine("-------------------------------------------------");
        Console.WriteLine($"Results: {_passed} passed, {_failed} failed.");
        Console.WriteLine("-------------------------------------------------");

        if (_failed > 0)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("TEST SUITE FAILED");
            Console.ResetColor();
            return 1;
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("ALL TEST ASSERTIONS PASSED PERFECTLY!");
        Console.ResetColor();
        return 0;
    }

    private static void Assert(bool condition, string testName, string? details = null)
    {
        if (condition)
        {
            _passed++;
            Console.ForegroundColor = ConsoleColor.Green;
            Console.Write("  [PASS] ");
            Console.ResetColor();
            Console.WriteLine(testName);
        }
        else
        {
            _failed++;
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Write("  [FAIL] ");
            Console.ResetColor();
            Console.WriteLine($"{testName} - {details ?? "Condition was false"}");
        }
    }

    private static void TestVector1_AirPodsPro2()
    {
        Console.WriteLine("[1] Testing Vector 1: AirPods Pro 2 in case, lid opened, charging...");
        var payload = Convert.FromHexString("071901142055887805000000000000000000000000000000000000");

        var success = AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, payload, out var status);
        Assert(success && status != null, "Vector 1 parse success");
        if (status == null) return;

        Assert(status.ModelName == "AirPods Pro 2", "Vector 1 model is AirPods Pro 2", $"Actual: {status.ModelName}");
        Assert(status.LeftPct == 85, "Vector 1 Left battery is 85%", $"Actual: {status.LeftPct}");
        Assert(status.RightPct == 85, "Vector 1 Right battery is 85%", $"Actual: {status.RightPct}");
        Assert(status.CasePct == 85, "Vector 1 Case battery is 85%", $"Actual: {status.CasePct}");
        Assert(status.LeftCharging, "Vector 1 Left charging is true");
        Assert(status.RightCharging, "Vector 1 Right charging is true");
        Assert(status.CaseCharging, "Vector 1 Case charging is true");
        Assert(status.IsLidOpen, "Vector 1 IsLidOpen is true");
        Assert(status.IsConnected, "Vector 1 IsConnected is true");
    }

    private static void TestVector2_AirPods3()
    {
        Console.WriteLine("[2] Testing Vector 2: AirPods 3 in ear, case closed/unavailable...");
        // data[5] = 0x20 (bit 5 = 1, Left-primary / not flipped): rawLeft=0xA (100%), rawRight=0x9 (95%)
        var payloadLeftPrimary = Convert.FromHexString("0719011320209A0F02000000000000000000000000000000000000");

        var success = AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, payloadLeftPrimary, out var status);
        Assert(success && status != null, "Vector 2 parse success");
        if (status == null) return;

        Assert(status.ModelName == "AirPods (3rd Gen)", "Vector 2 model is AirPods (3rd Gen)", $"Actual: {status.ModelName}");
        Assert(status.LeftPct == 100, "Vector 2 Left battery is 100%", $"Actual: {status.LeftPct}");
        Assert(status.RightPct == 95, "Vector 2 Right battery is 95%", $"Actual: {status.RightPct}");
        Assert(status.CasePct == null, "Vector 2 Case battery is null (lid closed/unavailable)", $"Actual: {status.CasePct}");
        Assert(!status.LeftCharging, "Vector 2 Left charging is false");
        Assert(!status.RightCharging, "Vector 2 Right charging is false");
        Assert(!status.CaseCharging, "Vector 2 Case charging is false");
        Assert(!status.IsLidOpen, "Vector 2 IsLidOpen is false (case is null)");

        // Same battery nibbles 0x9A with data[5] = 0x00 (bit 5 = 0, Right-primary / flipped) -> Left=95%, Right=100%
        var payloadRightPrimary = Convert.FromHexString("0719011320009A0F02000000000000000000000000000000000000");
        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, payloadRightPrimary, out var statusFlipped)
            && statusFlipped != null && statusFlipped.LeftPct == 95 && statusFlipped.RightPct == 100,
            "Vector 2 Right-primary (bit5=0) flips nibbles: Left=95%, Right=100%",
            $"Actual: L={statusFlipped?.LeftPct} R={statusFlipped?.RightPct}");
    }

    private static void TestVector3_AirPods4ANC_Flipped()
    {
        Console.WriteLine("[3] Testing Vector 3: AirPods 4 ANC with Flipped (bit5=0) vs Non-Flipped (bit5=1)...");
        // data[5] = 0x55 (bit 5 = 0 -> Right-primary / flipped): Byte 6 = 0x54 (curr=4/45% -> Right, anot=5/55% -> Left)
        var payload = Convert.FromHexString("0719011B205554591A000000000000000000000000000000000000");

        var success = AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, payload, out var status);
        Assert(success && status != null, "Vector 3 parse success");
        if (status == null) return;

        Assert(status.ModelName == "AirPods 4 (ANC)", "Vector 3 model is AirPods 4 (ANC)", $"Actual: {status.ModelName}");
        Assert(status.LeftPct == 55, "Vector 3 Flipped (bit5=0) Left battery is 55%", $"Actual: {status.LeftPct}");
        Assert(status.RightPct == 45, "Vector 3 Flipped (bit5=0) Right battery is 45%", $"Actual: {status.RightPct}");
        Assert(status.CasePct == 95, "Vector 3 Case battery is 95%", $"Actual: {status.CasePct}");
        // Raw byte 7: 0x59 (flags 0x50: currCharging=bit4 true, anotCharging=bit5 false, CaseCharging=bit6 true).
        // Since flipped (bit5=0): RightCharging gets currCharging (true), LeftCharging gets anotCharging (false)
        Assert(!status.LeftCharging, "Vector 3 Flipped (bit5=0) Left charging is false");
        Assert(status.RightCharging, "Vector 3 Flipped (bit5=0) Right charging is true");
        Assert(status.CaseCharging, "Vector 3 Case charging is true");
        Assert(status.IsLidOpen, "Vector 3 IsLidOpen is true");

        // Non-flipped counterpart data[5] = 0x75 (bit 5 = 1 -> Left-primary): Left=45%, Right=55%, LeftCharging=true, RightCharging=false
        var payloadUnflipped = Convert.FromHexString("0719011B207554591A000000000000000000000000000000000000");
        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, payloadUnflipped, out var statusUnflipped)
            && statusUnflipped != null
            && statusUnflipped.LeftPct == 45 && statusUnflipped.RightPct == 55
            && statusUnflipped.LeftCharging && !statusUnflipped.RightCharging && statusUnflipped.CaseCharging,
            "Vector 3 Left-primary (bit5=1) maps direct Left=45%⚡ Right=55%",
            $"Actual: L={statusUnflipped?.LeftPct}({statusUnflipped?.LeftCharging}) R={statusUnflipped?.RightPct}({statusUnflipped?.RightCharging})");
    }

    private static void TestInvalidAndEdgeCases()
    {
        Console.WriteLine("[4] Testing Invalid & Edge Cases...");

        // Non-Apple company ID
        var validPayload = Convert.FromHexString("071901142055887805000000000000000000000000000000000000");
        Assert(!AppleBleParser.TryParse(0x000F, validPayload, out _), "Reject non-Apple company ID (0x000F)");

        // Truncated payload (< 9 bytes)
        var truncated = new byte[] { 0x07, 0x19, 0x01, 0x14, 0x20 };
        Assert(!AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, truncated, out _), "Reject truncated payload (< 9 bytes)");

        // Non-proximity pairing sub-type (e.g. 0x10 Nearby Info)
        var nearbyInfo = Convert.FromHexString("101901142055887805000000000000000000000000000000000000");
        Assert(!AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, nearbyInfo, out _), "Reject non-0x07 Apple sub-type");

        // Nibble decode boundaries
        Assert(AppleBleParser.DecodeBatteryNibble(0x00) == 5, "Decode nibble 0x0 is 5%");
        Assert(AppleBleParser.DecodeBatteryNibble(0x09) == 95, "Decode nibble 0x9 is 95%");
        Assert(AppleBleParser.DecodeBatteryNibble(0x0A) == 100, "Decode nibble 0xA is 100%");
        Assert(AppleBleParser.DecodeBatteryNibble(0x0B) == 100, "Decode nibble 0xB clamped to 100%");
        Assert(AppleBleParser.DecodeBatteryNibble(0x0F) == null, "Decode nibble 0xF is null (unavailable)");
    }

    private static void TestAirPodsServiceMockInjection()
    {
        Console.WriteLine("[5] Testing AirPodsService Mock Advertisement Injection & Events...");
        using var service = new AirPodsService();

        AirPodsStatus? lidOpenedStatus = null;
        AirPodsStatus? statusChangedStatus = null;
        int lidTriggerCount = 0;
        int statusChangeCount = 0;

        service.LidOpenedOrConnected += s =>
        {
            lidOpenedStatus = s;
            lidTriggerCount++;
        };

        service.StatusChanged += s =>
        {
            statusChangedStatus = s;
            statusChangeCount++;
        };

        var p1 = Convert.FromHexString("071901142055887805000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, p1, -55);

        Assert(lidOpenedStatus != null, "First injection fired LidOpenedOrConnected");
        Assert(lidTriggerCount == 1, "Lid trigger count is 1");
        Assert(statusChangedStatus != null, "First injection fired StatusChanged");
        Assert(service.CurrentStatus?.ModelName == "AirPods Pro 2", "CurrentStatus updated to AirPods Pro 2");

        // Duplicate packet with same lid counter should NOT trigger LidOpened again
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, p1, -55);
        Assert(lidTriggerCount == 1, "Duplicate packet did NOT fire LidOpenedOrConnected again (debounce)");

        // Packet with incremented lid counter (0x06 instead of 0x05)
        var p1NewLid = Convert.FromHexString("071901142055887806000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, p1NewLid, -55);
        Assert(lidTriggerCount == 2, "Incremented lid counter fired LidOpenedOrConnected");

        // Inject new device state (AirPods 3)
        var p2 = Convert.FromHexString("0719011320009A0F02000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, p2, -55);
        Assert(service.CurrentStatus?.ModelName == "AirPods (3rd Gen)", "Status transitioned to AirPods (3rd Gen)");
    }

    private static void TestPowerProviderIntegration()
    {
        Console.WriteLine("[6] Testing PowerProvider Battery Module Integration...");
        using var service = new AirPodsService();
        var power = new PowerProvider(service);

        // Before any AirPods packet, if desktop PC has no battery, BuildPeek is null
        // Inject AirPods status
        var p1 = Convert.FromHexString("071901142055887805000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, p1, -50);

        var peek = power.BuildPeek();
        Assert(peek != null, "BuildPeek is not null when AirPods is connected");
        Assert(peek?.ProviderId == "power", "ProviderId is 'power'");
        Assert(peek?.WantsMainSlot == true, "Peek wants main slot");
        Assert(peek?.Subtitle != null && peek.Subtitle.Contains("AirPods"), 
            "Peek Subtitle contains AirPods battery info", $"Subtitle: {peek?.Subtitle}");
        Assert(peek?.Subtitle != null && peek.Subtitle.Contains("L 85%⚡"), 
            "Peek Subtitle contains Left earbud charging glyph", $"Subtitle: {peek?.Subtitle}");
    }

    private static void TestTransientGlitchDebounce()
    {
        Console.WriteLine("[7] Testing Dual-Layer Battery Debounce: Transient 0xF Dropout Holdoff...");
        using var service = new AirPodsService();

        // 注入初始正常报文 (AirPods Pro 2, data[5]=0x75 bit5=1 左耳广播: Left 85%, Right 85%, Case 85%)
        var pNormal = Convert.FromHexString("071901142075887805000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pNormal, -55);
        Assert(service.CurrentStatus?.LeftPct == 85, "Initial status Left battery is 85%");

        int statusChangeCount = 0;
        service.StatusChanged += _ => statusChangeCount++;

        // 构造单次瞬态 0xF 异常报文 (Byte 6 低半字节为 0xF -> LeftPct 为 null, 右耳仍为 85%)
        // Byte 6: 0x8F (Right raw=8 -> 85%, Left raw=0xF -> null)
        var pTransientGlitch = Convert.FromHexString("0719011420758F7805000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pTransientGlitch, -55);

        // 验证：单次瞬态 dropout 被防抖抑制，LeftPct 维持原先稳定的 85% 读数，未触发 StatusChanged 扰屏
        Assert(service.CurrentStatus?.LeftPct == 85, "Transient 0xF dropout held off, Left battery remains 85%");
        Assert(statusChangeCount == 0, "No flicker / StatusChanged event triggered during transient dropout");

        // 注入正常报文恢复
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pNormal, -55);
        Assert(service.CurrentStatus?.LeftPct == 85, "Status after recovery remains stable at 85%");
        Assert(statusChangeCount == 0, "Recovery from single dropout maintained seamless stability");

        // 连续注入 2 次 null 报文 (确认断开/入盒关盖)
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pTransientGlitch, -55); // 第一次 null (维持 85%)
        Assert(service.CurrentStatus?.LeftPct == 85, "1st consecutive null reading still held off at 85%");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pTransientGlitch, -55); // 第二次连续 null (满足 >= 2 条件，转换为 null)
        Assert(service.CurrentStatus?.LeftPct == null, "2nd consecutive null reading transitions Left battery to null");
        Assert(statusChangeCount == 1, "StatusChanged correctly fired upon confirmed null transition");
    }

    private static void TestErraticJumpRejection()
    {
        Console.WriteLine("[8] Testing Dual-Layer Battery Debounce: Outlier Spike Rejection...");
        using var service = new AirPodsService();

        // 注入初始正常报文 (data[5]=0x75 bit5=1 左耳广播: Left 85%, Right 85%, Case 85%)
        var pNormal = Convert.FromHexString("071901142075887805000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pNormal, -55);
        Assert(service.CurrentStatus?.LeftPct == 85, "Initial Left battery is 85%");

        int statusChangeCount = 0;
        service.StatusChanged += _ => statusChangeCount++;

        // 构造单次孤立异常暴跌报文 (Left 5%: Byte 6 低半字节为 0x0 -> 5%, 差值 80% > 25%)
        // Byte 6: 0x80 (Right raw=8 -> 85%, Left raw=0 -> 5%)
        var pSpike = Convert.FromHexString("071901142075807805000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pSpike, -55);

        // 验证：单次跳变 > 25% 且充电状态未改变时被拒绝，维持 85%
        Assert(service.CurrentStatus?.LeftPct == 85, "Erratic spike (85% -> 5%) rejected, Left battery remains 85%");
        Assert(statusChangeCount == 0, "No spurious StatusChanged event emitted on rejected spike");

        // 正常报文恢复
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pNormal, -55);
        Assert(service.CurrentStatus?.LeftPct == 85, "Status remains 85% after spike absorbed");

        // 测试连续包确认跳变 (真实大幅掉电或换入低电耳机)
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pSpike, -55); // 第一次跳变 (记录候选值 5%，维持 85%)
        Assert(service.CurrentStatus?.LeftPct == 85, "First spike packet holds stable 85%");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pSpike, -55); // 第二次连续报文确认 5%
        Assert(service.CurrentStatus?.LeftPct == 5, "Confirmed consecutive jump accepted, Left battery updated to 5%");
        Assert(statusChangeCount == 1, "StatusChanged emitted on confirmed jump");
    }

    private static void TestUnknownModelAndIllegalTelemetryRejection()
    {
        Console.WriteLine("[9] Testing Unknown Model Rejection & Telemetry Legality...");

        // 1. 未知硬件型号代码 (0xFFFF) 拒绝解析
        var pUnknownModel = Convert.FromHexString("071901FFFF55887805000000000000000000000000000000000000");
        bool parsedUnknown = AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, pUnknownModel, out var statusUnknown);
        Assert(!parsedUnknown && statusUnknown == null, "Reject unknown hardware model ID (0xFFFF)");
        Assert(AppleBleParser.ResolveModelName(0xFFFF) == null, "ResolveModelName(0xFFFF) returns null");

        // 2. 遥测合法性校验：三者电量均为 0xF (null) 且盒盖未开 (casePct 为 null, isLidOpen 为 false)
        // Byte 6: 0xFF (Left=null, Right=null)
        // Byte 7: 0x0F (Case=null, charging=0, isLidOpen=false)
        var pAllNullNoise = Convert.FromHexString("071901142000FF0F05000000000000000000000000000000000000");
        bool parsedNoise = AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, pAllNullNoise, out var statusNoise);
        Assert(!parsedNoise && statusNoise == null, "Reject all-null battery telemetry noise packet when lid is not open");
    }

    private static void TestConnectionStateMachineAndWatchdog()
    {
        Console.WriteLine("[10] Testing Connection State Machine & Liveness Watchdog...");
        using var service = new AirPodsService();

        bool disconnectedFired = false;
        service.Disconnected += () => disconnectedFired = true;

        Assert(!service.IsConnected, "Initial connection state is false");
        Assert(service.CurrentStatus == null, "Initial CurrentStatus is null");

        // 注入正常报文，触发连接
        var p1 = Convert.FromHexString("071901142055887805000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, p1, -55);

        Assert(service.IsConnected, "Device transitions to IsConnected == true upon payload receipt");
        Assert(service.CurrentStatus != null, "CurrentStatus populated upon connection");
        Assert(!disconnectedFired, "Disconnected not fired during active connection");

        // 在活跃期内执行看门狗检查（未超时，不应断开）
        service.CheckLiveness();
        Assert(service.IsConnected, "CheckLiveness does not disconnect active device within timeout");
        Assert(!disconnectedFired, "Disconnected not fired within timeout window");

        // 模拟超时 16 秒后看门狗检查
        service.CheckLiveness(DateTime.UtcNow.AddSeconds(16));
        Assert(!service.IsConnected, "Device transitions to IsConnected == false on 15s timeout");
        Assert(service.CurrentStatus == null, "CurrentStatus reset to null on disconnect");
        Assert(disconnectedFired, "Disconnected event fired on watchdog timeout");
    }

    private static void TestNearbyAppleHijackAndRssiBounds()
    {
        Console.WriteLine("[11] Testing Anti-Hijack BLE Lock, Strict OS-BT Gate & RSSI Thresholds...");
        using var service = new AirPodsService();

        var pValid = Convert.FromHexString("071901142055887805000000000000000000000000000000000000");
        var pPairingMode = Convert.FromHexString("071900142055887805000000000000000000000000000000000000");
        var pContinuityNearby = Convert.FromHexString("10050B1C9E1B112233445566778899");
        var nearbyPhone = Convert.FromHexString("101901142055887805000000000000000000000000000000000000");

        // 本机经典蓝牙未连接时，一切外部开盖/配对模式 BLE 广播必须严格拒绝（绝不串台）
        Assert(!service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pValid, -50, overrideHasPaired: true),
            "Disconnected OS BT strictly rejects nearby open-lid AirPods BLE packet");
        Assert(!service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pPairingMode, -50, overrideHasPaired: false),
            "Disconnected OS BT strictly rejects stranger pairing-mode (byte2=0x00) BLE packet");

        // 建立本机经典蓝牙连接后再校验 RSSI 门限、0x10 防抢占与地址锁
        const string btId = "Bluetooth#Bluetooth001122334455-020000000099";
        service.SimulateSystemBluetoothEventForTest(btId, "User AirPods", isPaired: true, isConnected: true, isEnumerationComplete: true);

        // 信号弱于 MinRssiDbm (-74) 拒绝接收（-75 / -76 dBm）
        Assert(!service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pValid, -75, overrideHasPaired: true),
            "RSSI below -74 dBm (-75) rejected");
        Assert(!service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pValid, -76, overrideHasPaired: true),
            "Reject weak packet at -76 dBm (< -74 dBm)");

        // 未建立活跃地址锁前，邻近 iPhone Continuity 0x10 帧拒绝且不得抢占锁
        Assert(!service.ProcessAdvertisement(0xAABBCCDDEEFFUL, AppleBleParser.AppleCompanyId, pContinuityNearby, -45, overrideHasPaired: true),
            "Nearby Apple 0x10 continuity packet rejected without locking");
        Assert(!service.ProcessAdvertisement(0xAAAABBBBCCCCUL, AppleBleParser.AppleCompanyId, nearbyPhone, -50, overrideHasPaired: true),
            "Ignore non-0x07 nearby Apple Continuity frame");

        // 合法 0x07 开盖帧在 -74 dBm 边界锁定首个地址，-72 dBm 桌面距离解析 AirPods 3
        Assert(service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pValid, -74, overrideHasPaired: true),
            "Valid AirPods 0x07 frame at -74 dBm accepted and locks active address");

        var pAirPods3 = Convert.FromHexString("071901132055887805000000000000000000000000000000000000");
        Assert(service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pAirPods3, -72, overrideHasPaired: true)
            && service.IsConnected
            && service.CurrentStatus?.ModelName == "AirPods (3rd Gen)",
            "Accept AirPods packet at -72 dBm and resolve AirPods (3rd Gen) after 0x10 non-hijack");

        // 活跃锁定期内，陌生地址合法 0x07 帧（含同距离强信号）被屏蔽，原地址继续放行
        Assert(!service.ProcessAdvertisement(0xAABBCCDDEEFFUL, AppleBleParser.AppleCompanyId, pValid, -70, overrideHasPaired: true),
            "Different AirPods address blocked during active lock");
        Assert(service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pValid, -50, overrideHasPaired: true),
            "Locked active address continues receiving updates");
    }

    private static void TestSystemBluetoothInstantPopupAndNoFakeDisconnect()
    {
        Console.WriteLine("[12] Testing System BT Instant Popup & No Fake Watchdog Disconnect...");
        using var service = new AirPodsService();

        int lidCount = 0;
        int statusCount = 0;
        int disconnectCount = 0;
        service.LidOpenedOrConnected += _ => lidCount++;
        service.StatusChanged += _ => statusCount++;
        service.Disconnected += () => disconnectCount++;

        const string btId = "Bluetooth#Bluetooth001122334455-aabbccddeeff";

        // 1. 启动初扫期间已连接（isEnumerationComplete: false）仅静默播种，不弹窗
        service.SimulateSystemBluetoothEventForTest(btId, "User AirPods", isPaired: true, isConnected: true, isEnumerationComplete: false);
        Assert(service.IsConnected && lidCount == 0 && statusCount == 0,
            "Startup pre-connected device seeds silently without popup");

        // 启动播种期间系统经典蓝牙仍在线时，20s BLE 静默期不得误判断开
        service.CheckLiveness(DateTime.UtcNow.AddSeconds(20));
        Assert(service.IsConnected && disconnectCount == 0,
            "20s BLE silence does NOT fake-disconnect while startup-seeded system BT connected");

        // 2. 模拟断开再在运行期重新连上 -> 秒弹
        service.SimulateSystemBluetoothEventForTest(btId, "User AirPods", isPaired: true, isConnected: false, isEnumerationComplete: true);
        Assert(!service.IsConnected && disconnectCount == 1,
            "System BT disconnect clears connection and emits Disconnected");

        service.SimulateSystemBluetoothEventForTest(btId, "User AirPods", isPaired: true, isConnected: true, isEnumerationComplete: true);
        Assert(service.IsConnected && lidCount == 1 && statusCount == 1
            && service.CurrentStatus?.DeviceName == "User AirPods",
            "Runtime system BT connect emits instant popup and sets friendly name");

        // 3. 紧随其后的 BLE 帧在 3s 宽限期内静默补全电量，不二次重弹
        var pBle = Convert.FromHexString("071901142055887805000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBle, -55);
        Assert(lidCount == 1 && statusCount >= 2
            && service.CurrentStatus?.LeftPct == 85 && service.CurrentStatus?.CasePct == 85,
            "Subsequent BLE packet hydrates battery without double popup");

        // 4. 系统经典蓝牙仍在线时，看门狗 25s 不得误判断开
        service.CheckLiveness(DateTime.UtcNow.AddSeconds(25));
        Assert(service.IsConnected && disconnectCount == 1,
            "Watchdog does not fake-disconnect while classic BT remains connected");

        // 5. 经典蓝牙移除时断开
        service.SimulateSystemBluetoothRemovedForTest(btId);
        Assert(!service.IsConnected && disconnectCount == 2,
            "Removing active classic BT device disconnects cleanly");
    }

    private static void TestAntiSpuriousPopupAndLidSmoothing()
    {
        Console.WriteLine("[13] Testing Closed-Lid Ambient Rejection, Lid Smoothing & Repeat Window...");
        using var service = new AirPodsService();

        int lidCount = 0;
        service.LidOpenedOrConnected += _ => lidCount++;

        // 1. 未连接本机且未开盖的外部佩戴广播不得误弹
        var pClosedEar = Convert.FromHexString("0719011320009A0F02000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pClosedEar, -55);
        Assert(!service.IsConnected && lidCount == 0,
            "Ambient closed-lid advertisement ignored when disconnected");

        // 2. 开盖帧触发首次弹窗 (lidCounter = 0x05)
        var pOpenLid5 = Convert.FromHexString("071901142055887805000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pOpenLid5, -55);
        Assert(service.IsConnected && lidCount == 1 && service.CurrentStatus?.IsLidOpen == true,
            "Open-lid advertisement triggers initial popup");

        // 3. 盒电量单次瞬态 0xF 掉落经平滑维持 IsLidOpen == true（0x7F: case=null, left/right=85%）
        var pSingleCaseNull = Convert.FromHexString("071901142055887F05000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pSingleCaseNull, -55);
        Assert(service.CurrentStatus?.CasePct == 85 && service.CurrentStatus?.IsLidOpen == true,
            "Single null case nibble is smoothed to preserve IsLidOpen == true");

        // 4. 看门狗超时断开后，60s 内同一未合盖 lidCounter=0x05 恢复只静默连回，不重复弹窗
        service.CheckLiveness(DateTime.UtcNow.AddSeconds(16));
        Assert(!service.IsConnected, "Watchdog disconnects stale BLE session");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pOpenLid5, -55);
        Assert(service.IsConnected && lidCount == 1,
            "Same unclosed lid counter suppressed within 60s repeat window");

        // 5. 新开盖计数 (lidCounter = 0x06) 伴随瞬态 case 0x0F 防抖维持 IsLidOpen == true 并触发弹窗 #2
        var pOpenLid6TransientCaseNull = Convert.FromHexString("071901142055880F06000000000000000000000000000000000000");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pOpenLid6TransientCaseNull, -55);
        Assert(lidCount == 2 && service.CurrentStatus?.IsLidOpen == true,
            "Incremented lid counter with transient case 0x0F preserves IsLidOpen == true and re-triggers popup");
    }

    private static void TestIconLoaderAndPowerCriticalEdgeCases()
    {
        Console.WriteLine("[14] Testing PowerProvider Charging-Bud Exclusion, Recovery Reset & Newer Models...");

        Assert(AppleBleParser.ResolveModelName(0x201F) == "AirPods Max (USB-C)", "Resolve AirPods Max USB-C model ID");
        Assert(AppleBleParser.ResolveModelName(0x201D) == "Powerbeats Pro 2", "Resolve Powerbeats Pro 2 model ID");

        using var service = new AirPodsService();
        var power = new PowerProvider(service);
        var events = new System.Collections.Generic.List<IslandActivity?>();
        power.ActivityChanged += a => events.Add(a);
        power.StartAsync().GetAwaiter().GetResult();
        try
        {
            // 1. 左耳 5% 但正在充电 (data[5]=0x75 bit5=1 左耳广播; Byte 7 = 0x18: LeftCharging=1, Case=85%)，右耳 85% 未充电 -> 不触发危急告警
            var pChargingLowLeft = Convert.FromHexString("071901142075801805000000000000000000000000000000000000");
            service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pChargingLowLeft, -55);
            Assert(events.Count == 0,
                "Critical warning suppressed when <=10% bud is actively charging");

            // 2. 左耳未充 <=10% 且右耳在充电 (Byte 7 = 0x28: RightCharging=1, LeftCharging=0, Case=85%) -> 触发第 1 次危急告警
            var pUnchargedLowLeftRightChg = Convert.FromHexString("071901142075802805000000000000000000000000000000000000");
            service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pUnchargedLowLeftRightChg, -55);
            Assert(events.Count == 1 && events[0]?.Id == "power:airpods:critical",
                "Emits critical warning when one bud drops <=10% uncharged while other bud charges");

            // 3. 电量恢复到 >20%（左耳 55%, 右耳 85%, 2 帧防抖）后重置告警档位，再次跌至 5%（2 帧防抖）应可再次提醒
            var pRecovered = Convert.FromHexString("071901142075850805000000000000000000000000000000000000");
            var pUnchargedLowLeft = Convert.FromHexString("071901142075800805000000000000000000000000000000000000");
            service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pRecovered, -55);
            service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pRecovered, -55);
            service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pUnchargedLowLeft, -55);
            service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pUnchargedLowLeft, -55);
            Assert(events.Count == 2 && events[1]?.Id == "power:airpods:critical",
                "Re-arms and emits critical warning after recovery >20% and subsequent drop");

            // 4. 看门狗超时断开 (+20s) 后重连 <=10% 未充耳机应重置告警档位并再次提醒
            service.CheckLiveness(DateTime.UtcNow.AddSeconds(20));
            service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pUnchargedLowLeftRightChg, -55);
            Assert(events.Count == 3 && events[2]?.Id == "power:airpods:critical",
                "PowerProvider warn level resets cleanly on AirPods disconnect (+20s)");
        }
        finally
        {
            power.Stop();
        }
    }

    private static void TestIconLoaderAndPowerIntegrationEdgeCases()
    {
        Console.WriteLine("[15] Testing AirPodsIconLoader, Address Lock & PowerProvider Critical Check...");

        // 1. SVG path 提取边界
        Assert(AirPodsIconLoader.TryExtractPathData("""<path id="L" d="M 1,2 L 3,4 Z"/>""") == "M 1,2 L 3,4 Z",
            "TryExtractPathData extracts double-quoted d= attribute without matching id=");
        Assert(AirPodsIconLoader.TryExtractPathData("<svg><rect width='10'/></svg>") == null,
            "TryExtractPathData rejects XML tag without d= attribute");

        // 2. 热重载文件读写：加载 -> 损坏保留缓存 -> 删除回退默认
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"shima-icons-{Guid.NewGuid():N}");
        try
        {
            System.IO.Directory.CreateDirectory(tempDir);
            var jsonPath = System.IO.Path.Combine(tempDir, "airpods_icons.json");
            System.IO.File.WriteAllText(jsonPath, """{"left":"M 0,0 L 1,1","right":"<path d='M 2,2 L 3,3'/>","case":"  "}""");

            var loader = new AirPodsIconLoader();
            var r1 = loader.TryReload([jsonPath]);
            Assert(r1.Changed && !r1.RevertedToDefault && r1.LeftPathData == "M 0,0 L 1,1"
                && r1.RightPathData == "M 2,2 L 3,3" && r1.CasePathData == null,
                "AirPodsIconLoader loads valid custom icons cleanly");

            // 破坏 JSON + 推进时间，不应破坏上次有效缓存（Changed == false）
            System.IO.File.WriteAllText(jsonPath, "{ broken json");
            System.IO.File.SetLastWriteTimeUtc(jsonPath, DateTime.UtcNow.AddSeconds(5));
            var r2 = loader.TryReload([jsonPath]);
            Assert(!r2.Changed && !r2.RevertedToDefault,
                "AirPodsIconLoader preserves cache on invalid JSON write");

            // 删除文件触发 RevertedToDefault
            System.IO.File.Delete(jsonPath);
            var r3 = loader.TryReload([jsonPath]);
            Assert(r3.Changed && r3.RevertedToDefault,
                "AirPodsIconLoader reports RevertedToDefault when file deleted");
        }
        finally
        {
            try { if (System.IO.Directory.Exists(tempDir)) System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // 3. ProcessAdvertisement 校验未配对/未连拒绝 + 有效帧后地址锁定 + PowerProvider 单耳未充 <=10% 告警
        using var service = new AirPodsService();
        var power = new PowerProvider(service);
        IslandActivity? critical = null;
        power.ActivityChanged += a => critical = a;
        _ = power.StartAsync();

        var pValidHigh = Convert.FromHexString("071901142075887805000000000000000000000000000000000000");
        Assert(!service.ProcessAdvertisement(0xAABBCCDDEEFFUL, AppleBleParser.AppleCompanyId, pValidHigh, -55, overrideHasPaired: false),
            "ProcessAdvertisement rejects unpaired environment cleanly");

        const string btId = "Bluetooth#Bluetooth001122334455-020000000077";
        service.SimulateSystemBluetoothEventForTest(btId, "User AirPods Pro 2", isPaired: true, isConnected: true, isEnumerationComplete: true, resolvedModelName: "AirPods Pro 2");

        Assert(service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pValidHigh, -55, overrideHasPaired: true),
            "ProcessAdvertisement accepts connected paired AirPods advertisement");

        // 异地同号段地址在活跃锁定期内应被过滤
        Assert(!service.ProcessAdvertisement(0x998877665544UL, AppleBleParser.AppleCompanyId, pValidHigh, -55, overrideHasPaired: true),
            "ProcessAdvertisement filters secondary BLE address during active lock");

        // 左耳掉电至 5%（未充电），右耳 85%：需连发 2 帧防抖后触发 AirPods critical 告警
        var pLowBud = Convert.FromHexString("071901142075800805000000000000000000000000000000000000");
        service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pLowBud, -55, overrideHasPaired: true);
        service.ProcessAdvertisement(0x112233445566UL, AppleBleParser.AppleCompanyId, pLowBud, -55, overrideHasPaired: true);
        Assert(critical is { Id: "power:airpods:critical", Priority: ActivityPriority.High },
            "PowerProvider emits AirPods critical warning when uncharged bud <= 10%");

        power.Stop();
    }

    private static byte[] MakeAirPodsPacket(byte statusByte, byte earbudByte, byte caseAndChargingByte, byte lidCounter = 0x05)
    {
        var payload = new byte[27];
        payload[0] = 0x07;
        payload[1] = 0x19;
        payload[2] = 0x01;
        payload[3] = 0x14; // AirPods Pro 2 (0x2014)
        payload[4] = 0x20;
        payload[5] = statusByte;
        payload[6] = earbudByte;
        payload[7] = caseAndChargingByte;
        payload[8] = lidCounter;
        return payload;
    }

    private static void TestEarDetectionParserDebounceAndAutoPauseStateMachine()
    {
        Console.WriteLine("[16] Testing AirPods In-Ear Detection Parsing, 2-Frame Debounce & Auto-Pause/Resume...");

        // 1. Parser Byte 5 位域校验：左耳主广播 (bit5=1, flipped=false)
        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, MakeAirPodsPacket(0x22, 0x88, 0x0F), out var pLOnly)
            && pLOnly is { LeftInEar: true, RightInEar: false, InEarCount: 1, HasEarDetection: true },
            "Unflipped Byte5=0x22 decodes LeftInEar=true, RightInEar=false");

        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, MakeAirPodsPacket(0x28, 0x88, 0x0F), out var pROnly)
            && pROnly is { LeftInEar: false, RightInEar: true, InEarCount: 1, HasEarDetection: true },
            "Unflipped Byte5=0x28 decodes LeftInEar=false, RightInEar=true");

        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, MakeAirPodsPacket(0x2A, 0x88, 0x0F), out var pBoth)
            && pBoth is { LeftInEar: true, RightInEar: true, InEarCount: 2, HasEarDetection: true },
            "Unflipped Byte5=0x2A decodes both earbuds in ear");

        // 2. Parser Byte 5 位域校验：右耳主广播 (bit5=0, flipped=true)
        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, MakeAirPodsPacket(0x02, 0x88, 0x0F), out var pFlipR)
            && pFlipR is { LeftInEar: false, RightInEar: true, InEarCount: 1, HasEarDetection: true },
            "Flipped Byte5=0x02 maps currInEar to RightInEar=true");

        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, MakeAirPodsPacket(0x08, 0x88, 0x0F), out var pFlipL)
            && pFlipL is { LeftInEar: true, RightInEar: false, InEarCount: 1, HasEarDetection: true },
            "Flipped Byte5=0x08 maps anotInEar to LeftInEar=true");

        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, MakeAirPodsPacket(0x0A, 0x88, 0x0F), out var pFlipBoth)
            && pFlipBoth is { LeftInEar: true, RightInEar: true, InEarCount: 2, HasEarDetection: true },
            "Flipped Byte5=0x0A decodes both earbuds in ear");

        // 3. 硬件容错：bothInCase (0x04)、充电中、无电量报告(0xF) 均强制未入耳
        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, MakeAirPodsPacket(0x2E, 0x88, 0x08), out var pInCase)
            && pInCase is { LeftInEar: false, RightInEar: false, InEarCount: 0 },
            "bothInCase bit (0x04) forces both earbuds out-of-ear even if in-ear bits are set");

        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, MakeAirPodsPacket(0x2A, 0x88, 0x1F), out var pLeftChg)
            && pLeftChg is { LeftCharging: true, LeftInEar: false, RightInEar: true, InEarCount: 1 },
            "Charging earbud is forced LeftInEar=false despite in-ear bit set");

        Assert(AppleBleParser.TryParse(AppleBleParser.AppleCompanyId, MakeAirPodsPacket(0x2A, 0x8F, 0x0F), out var pLeftMissing)
            && pLeftMissing is { LeftPct: null, LeftInEar: false, RightInEar: true, InEarCount: 1 },
            "Missing bud battery (0xF) is forced LeftInEar=false");

        // 4. AirPodsService 2 帧防抖 + AirPodsEarDetectionProvider 端到端集成测试
        var now = new DateTime(2026, 11, 27, 13, 30, 0, DateTimeKind.Utc);
        bool mediaPlaying = true;
        int pauseCalls = 0;
        int playCalls = 0;
        var activities = new List<IslandActivity?>();

        using var service = new AirPodsService();
        using var provider = new AirPodsEarDetectionProvider(
            service,
            isPlaying: () => mediaPlaying,
            pauseAsync: () =>
            {
                if (!mediaPlaying) return Task.FromResult(false);
                pauseCalls++;
                mediaPlaying = false;
                return Task.FromResult(true);
            },
            playAsync: () =>
            {
                if (mediaPlaying) return Task.FromResult(false);
                playCalls++;
                mediaPlaying = true;
                return Task.FromResult(true);
            },
            clock: () => now);

        provider.ActivityChanged += a => activities.Add(a);
        provider.StartAsync().GetAwaiter().GetResult();

        const string btId = "Bluetooth#Bluetooth001122334455-aabbccddeeff";

        // 4a. 未连本机经典蓝牙时（仅 BLE 开盖，例如连着手机），摘耳不得暂停电脑媒体
        var pOpenBoth = MakeAirPodsPacket(0x2A, 0x88, 0x08);
        var pOpenRightOnly = MakeAirPodsPacket(0x28, 0x88, 0x08);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pOpenBoth, -55);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pOpenRightOnly, -55);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pOpenRightOnly, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(!service.IsOsBluetoothConnected && pauseCalls == 0 && mediaPlaying,
            "BLE-only (non-OS Bluetooth) ear removal never pauses PC media");

        // 重置进入本机经典蓝牙连接态
        service.CheckLiveness(DateTime.UtcNow.AddSeconds(20));
        service.SimulateSystemBluetoothEventForTest(btId, "User AirPods Pro 2", isPaired: true, isConnected: true, isEnumerationComplete: true);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(service.IsOsBluetoothConnected && service.CurrentStatus is { HasEarDetection: false, IsOsBluetoothConnected: true } && pauseCalls == 0,
            "System BT placeholder snapshot has HasEarDetection=false and triggers no action");

        // 4b. 首帧双耳佩戴建立基线，单帧毛刺被 2 帧防抖拦截
        var pBothIn = MakeAirPodsPacket(0x2A, 0x88, 0x0F);
        var pRightOnly = MakeAirPodsPacket(0x28, 0x88, 0x0F);
        var pNoneIn = MakeAirPodsPacket(0x20, 0x88, 0x0F);

        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBothIn, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(service.CurrentStatus is { InEarCount: 2, IsOsBluetoothConnected: true } && pauseCalls == 0,
            "First BLE in-ear packet seeds baseline (2) without pausing");

        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pRightOnly, -55); // 单帧抖动
        Assert(service.CurrentStatus?.InEarCount == 2,
            "Single-frame optical glitch held off at InEarCount=2");
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBothIn, -55);    // 恢复
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(pauseCalls == 0 && mediaPlaying,
            "Recovered single-frame glitch triggers zero pauses");

        // 4c. 连续 2 帧摘下左耳 (2 -> 1) -> 自动暂停 + Split 小圆反馈
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pRightOnly, -55);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pRightOnly, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(service.CurrentStatus?.InEarCount == 1 && pauseCalls == 1 && !mediaPlaying,
            "2-frame confirmed take-out (2 -> 1) auto-pauses playing media");
        Assert(activities.Count == 1
            && activities[0] is { Id: "airpods-ear:paused", WantsMainSlot: false, Priority: ActivityPriority.High }
            && activities[0]!.AutoDismissAfter is not null,
            "Auto-pause emits Split-dot transient activity without stealing main slot");

        // 4d. 10 秒后戴回左耳 (1 -> 2, 2 帧确认) -> 60 秒窗口内自动恢复 + Split 小圆反馈
        now = now.AddSeconds(10);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBothIn, -55);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBothIn, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(playCalls == 1 && mediaPlaying,
            "Putting earbud back within 60s (1 -> 2) auto-resumes media");
        Assert(activities.Count == 2
            && activities[1] is { Id: "airpods-ear:resumed", WantsMainSlot: false, Priority: ActivityPriority.High },
            "Auto-resume emits Split-dot transient activity");

        // 4e. 放入充电盒充电位即时生效（1 帧即停，无需等第 2 帧）
        now = now.AddSeconds(5);
        var pLeftChargingFast = MakeAirPodsPacket(0x28, 0x88, 0x1F);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pLeftChargingFast, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(service.CurrentStatus?.LeftInEar == false && pauseCalls == 2 && !mediaPlaying,
            "Bud entering charging state forces immediate out-of-ear and pauses on frame 1");

        // 恢复双耳在耳（2 帧确认）
        now = now.AddSeconds(5);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBothIn, -55);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBothIn, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(playCalls == 2 && mediaPlaying,
            "Re-wearing after charging restores playback cleanly");

        // 4f. 双耳全摘 (2 -> 0) 后，60s 内重新戴回任意一只 (0 -> 1) 即按 iOS 原生手感立即恢复，随后戴回第二只 (1 -> 2) 保持播放不重复触发
        now = now.AddSeconds(5);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pNoneIn, -55);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pNoneIn, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(pauseCalls == 3 && !mediaPlaying, "Rapid dual removal (2 -> 0) auto-pauses");

        now = now.AddSeconds(5);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pRightOnly, -55);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pRightOnly, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(playCalls == 3 && mediaPlaying,
            "Re-wearing single earbud (0 -> 1 after dual pause) immediately resumes playback like iOS");

        now = now.AddSeconds(3);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBothIn, -55);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBothIn, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(playCalls == 3 && mediaPlaying,
            "Completing dual re-wear (1 -> 2) stays playing without duplicate resume");

        // 5. 纯状态机边界校验：单耳模式、手动暂停不干涉、手动恢复取消挂单、60s 超时、开关关闭与断连重置
        static AirPodsStatus MakeStatus(bool left, bool right, bool osBt = true, bool hasEar = true) =>
            new("AirPods Pro 2", 85, 85, null, false, false, false, false, true, "AirPods Pro 2",
                LeftInEar: left, RightInEar: right, HasEarDetection: hasEar, IsOsBluetoothConnected: osBt);

        var t = new DateTime(2026, 11, 27, 14, 0, 0, DateTimeKind.Utc);
        using var smService = new AirPodsService();
        using var sm = new AirPodsEarDetectionProvider(
            smService, () => false, () => Task.FromResult(true), () => Task.FromResult(true), () => t);

        // 5a. 单耳佩戴场景: 1 -> 0 暂停, 0 -> 1 恢复
        Assert(sm.ProcessStatus(MakeStatus(false, true), mediaIsPlaying: true, t) == EarDetectionAction.None,
            "Single-ear baseline (1) returns None");
        Assert(sm.ProcessStatus(MakeStatus(false, false), mediaIsPlaying: true, t.AddSeconds(2)) == EarDetectionAction.Pause,
            "Single-ear removal (1 -> 0) triggers Pause");
        Assert(sm.ProcessStatus(MakeStatus(false, true), mediaIsPlaying: false, t.AddSeconds(12)) == EarDetectionAction.Resume,
            "Single-ear re-wear (0 -> 1) within 60s triggers Resume");

        // 5b. 媒体原本已暂停时摘耳不介入，戴回也不自动播
        Assert(sm.ProcessStatus(MakeStatus(false, false), mediaIsPlaying: false, t.AddSeconds(20)) == EarDetectionAction.None,
            "Taking bud out while media already paused triggers None");
        Assert(sm.ProcessStatus(MakeStatus(false, true), mediaIsPlaying: false, t.AddSeconds(25)) == EarDetectionAction.None,
            "Putting bud back after non-AirPods pause does NOT auto-resume");

        // 5c. 摘耳暂停后用户手动恢复再手动暂停 -> 戴回时不自动恢复
        Assert(sm.ProcessStatus(MakeStatus(true, true), mediaIsPlaying: true, t.AddSeconds(30)) == EarDetectionAction.None,
            "Dual-wear transition while playing triggers None");
        Assert(sm.ProcessStatus(MakeStatus(false, true), mediaIsPlaying: true, t.AddSeconds(32)) == EarDetectionAction.Pause,
            "Dual-wear 2 -> 1 triggers Pause");
        // >2s 后发现 mediaIsPlaying=true（用户手动点了播放）
        Assert(sm.ProcessStatus(MakeStatus(false, true), mediaIsPlaying: true, t.AddSeconds(36)) == EarDetectionAction.None,
            "Heartbeat observing manual resume (>2s grace) clears pending auto-resume");
        Assert(sm.ProcessStatus(MakeStatus(true, true), mediaIsPlaying: false, t.AddSeconds(40)) == EarDetectionAction.None,
            "Re-wearing after manual resume + manual pause does NOT auto-resume");

        // 5d. 超过 60 秒窗口不自动恢复
        Assert(sm.ProcessStatus(MakeStatus(false, true), mediaIsPlaying: true, t.AddSeconds(50)) == EarDetectionAction.Pause,
            "Trigger Pause for timeout test");
        Assert(sm.ProcessStatus(MakeStatus(true, true), mediaIsPlaying: false, t.AddSeconds(111)) == EarDetectionAction.None,
            "Re-wearing after 61s (>60s window) does NOT auto-resume");

        // 5e. 开关关闭禁用状态机
        sm.Enabled = false;
        Assert(sm.ProcessStatus(MakeStatus(false, true), mediaIsPlaying: true, t.AddSeconds(120)) == EarDetectionAction.None,
            "Disabled provider ignores take-out transition");

        // 5f. 断连重置：断开前自动暂停过，断开重连后戴回不得误恢复
        provider.Enabled = true;
        now = now.AddSeconds(5);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pRightOnly, -55);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pRightOnly, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(pauseCalls == 4 && !mediaPlaying, "Pause armed before disconnect");

        service.SimulateSystemBluetoothEventForTest(btId, "User AirPods Pro 2", isPaired: true, isConnected: false, isEnumerationComplete: true);
        service.SimulateSystemBluetoothEventForTest(btId, "User AirPods Pro 2", isPaired: true, isConnected: true, isEnumerationComplete: true);
        now = now.AddSeconds(5);
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId, pBothIn, -55);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(playCalls == 3 && !mediaPlaying,
            "Classic BT disconnect clears armed auto-resume state cleanly");

        // 6. AppConfig 持久化与旧版配置缺省值回归
        var tempCfg = Path.Combine(Path.GetTempPath(), $"shima-ear-cfg-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempCfg, """{"PulseEnabled":true}""");
            var legacy = AppConfig.LoadFromFile(tempCfg);
            Assert(legacy.AirPodsEarDetection,
                "Legacy config without AirPodsEarDetection defaults to true");

            legacy.AirPodsEarDetection = false;
            legacy.SaveToFile(tempCfg);
            var reloaded = AppConfig.LoadFromFile(tempCfg);
            Assert(!reloaded.AirPodsEarDetection,
                "AppConfig persists AirPodsEarDetection=false cleanly");
        }
        finally
        {
            try { if (File.Exists(tempCfg)) File.Delete(tempCfg); } catch { }
        }
    }

    private static byte[] MakeModelAirPodsPacket(ushort modelId, byte statusByte, byte earbudByte, byte caseAndChargingByte, byte lidCounter = 0x05)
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

    private static void TestCrossModelRejectionAndSameModelConflictDisarm()
    {
        Console.WriteLine("[17] Testing Connected-Model BLE Filtering & Same-Model Multi-Device Ear-Detection Auto-Disarm...");

        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        bool mediaPlaying = true;
        int pauseCalls = 0;
        int playCalls = 0;

        using var service = new AirPodsService();
        using var provider = new AirPodsEarDetectionProvider(
            service,
            isPlaying: () => mediaPlaying,
            pauseAsync: () =>
            {
                if (!mediaPlaying) return Task.FromResult(false);
                pauseCalls++;
                mediaPlaying = false;
                return Task.FromResult(true);
            },
            playAsync: () =>
            {
                if (mediaPlaying) return Task.FromResult(false);
                playCalls++;
                mediaPlaying = true;
                return Task.FromResult(true);
            },
            clock: () => now);
        provider.StartAsync().GetAwaiter().GetResult();

        // Synthetic locally-administered IEEE 802 addresses (02:00:00:xx:xx:xx)
        const ulong neighborAddrA = 0x020000000011UL;
        const ulong neighborAddrB = 0x020000000012UL;
        const ulong ownAddrA = 0x020000000021UL;
        const ulong conflictAddrB = 0x020000000022UL;

        // 1. 本机经典蓝牙连着 AirPods (3rd Gen) (0x2013)
        const string btId = "Bluetooth#Bluetooth001122334455-020000000001";
        service.SimulateSystemBluetoothEventForTest(
            btId, "User AirPods", isPaired: true, isConnected: true,
            isEnumerationComplete: true, resolvedModelName: "AirPods (3rd Gen)");

        // 2. 旁人高信号 AirPods 4 (ANC) (0x201B) 单耳/双耳广播必须被严格拦截，绝不污染电量也不误停音乐
        var pNeighbor4Dual = MakeModelAirPodsPacket(0x201B, 0x2A, 0x88, 0x0F);
        var pNeighbor4Single = MakeModelAirPodsPacket(0x201B, 0x02, 0xF7, 0x0F);
        bool accepted4a = service.ProcessAdvertisementAtForTest(neighborAddrA, AppleBleParser.AppleCompanyId, pNeighbor4Dual, -66, now, overrideHasPaired: true);
        bool accepted4b = service.ProcessAdvertisementAtForTest(neighborAddrB, AppleBleParser.AppleCompanyId, pNeighbor4Single, -64, now.AddMilliseconds(200), overrideHasPaired: true);
        bool accepted4c = service.ProcessAdvertisementAtForTest(neighborAddrB, AppleBleParser.AppleCompanyId, pNeighbor4Single, -64, now.AddMilliseconds(400), overrideHasPaired: true);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();

        Assert(!accepted4a && !accepted4b && !accepted4c
            && service.CurrentStatus?.ModelName == "AirPods (3rd Gen)"
            && pauseCalls == 0 && mediaPlaying,
            "Connected AirPods (3rd Gen) strictly rejects nearby AirPods 4 (ANC) BLE advertisements");

        // 3. 自己的 AirPods (3rd Gen) (Addr A) 正常建立双耳基线 (worn=2)
        var pOwn3Dual = MakeModelAirPodsPacket(0x2013, 0x2A, 0x66, 0x0F);
        var pOwn3Single = MakeModelAirPodsPacket(0x2013, 0x28, 0x66, 0x0F);
        bool acceptedOwn = service.ProcessAdvertisementAtForTest(ownAddrA, AppleBleParser.AppleCompanyId, pOwn3Dual, -58, now.AddSeconds(1), overrideHasPaired: true);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(acceptedOwn && service.CurrentStatus is { ModelName: "AirPods (3rd Gen)", InEarCount: 2, HasNearbyBleConflict: false } && pauseCalls == 0,
            "Own AirPods (3rd Gen) accepted and establishes conflict-free baseline");

        // 4. 25 秒内出现第二副同型号 AirPods (3rd Gen) (Addr B) 且随后与原主耳形成交错广播 (A -> B -> A)：
        //    单帧阶段锁保护拒绝覆写电量且不误杀主副耳接力，A 再次发包确认交错后立即标记 HasNearbyBleConflict=true 并撤防入耳自动暂停
        bool acceptedConflictB = service.ProcessAdvertisementAtForTest(conflictAddrB, AppleBleParser.AppleCompanyId, pOwn3Single, -60, now.AddSeconds(3), overrideHasPaired: true);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(!acceptedConflictB && service.CurrentStatus is { LeftPct: 65, RightPct: 65 },
            "Second same-model BLE address rejected by lock without corrupting battery");

        // 原主耳再次发包（A -> B -> A 交错实锤双设备并发）→ 即时标记 HasNearbyBleConflict=true，即使收到摘耳 2 帧也不得误停本机音乐
        now = now.AddSeconds(5);
        service.ProcessAdvertisementAtForTest(ownAddrA, AppleBleParser.AppleCompanyId, pOwn3Single, -58, now, overrideHasPaired: true);
        service.ProcessAdvertisementAtForTest(ownAddrA, AppleBleParser.AppleCompanyId, pOwn3Single, -58, now.AddMilliseconds(200), overrideHasPaired: true);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(service.CurrentStatus is { HasNearbyBleConflict: true } && pauseCalls == 0 && mediaPlaying,
            "Interleaved same-model rival (A -> B -> A) flags HasNearbyBleConflict=true and disarms ear detection");

        // 5. 30 秒后（超过 25 秒冲突滑窗）仅剩自己一副设备：自动解除冲突并静默重建基线，随后真摘耳恢复生效
        now = now.AddSeconds(30);
        service.ProcessAdvertisementAtForTest(ownAddrA, AppleBleParser.AppleCompanyId, pOwn3Dual, -58, now, overrideHasPaired: true);
        service.ProcessAdvertisementAtForTest(ownAddrA, AppleBleParser.AppleCompanyId, pOwn3Dual, -58, now.AddMilliseconds(200), overrideHasPaired: true);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(service.CurrentStatus is { HasNearbyBleConflict: false, InEarCount: 2 } && pauseCalls == 0 && playCalls == 0,
            "Conflict clears after 25s quiet window and cleanly re-seeds baseline without spurious actions");

        now = now.AddSeconds(2);
        service.ProcessAdvertisementAtForTest(ownAddrA, AppleBleParser.AppleCompanyId, pOwn3Single, -58, now, overrideHasPaired: true);
        service.ProcessAdvertisementAtForTest(ownAddrA, AppleBleParser.AppleCompanyId, pOwn3Single, -58, now.AddMilliseconds(200), overrideHasPaired: true);
        provider.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(pauseCalls == 1 && !mediaPlaying,
            "Normal ear-removal auto-pause resumes working cleanly once nearby conflict clears");
    }

    private static void TestStrictOsBtAntiCrosstalkAndPrimaryHandoffAndRaceSafety()
    {
        Console.WriteLine("[19] Testing Strict OS-BT Anti-Crosstalk, Primary-Bud Handoff, RPA Rotation & Async Race Safety...");

        var now = new DateTime(2026, 12, 7, 10, 30, 0, DateTimeKind.Utc);
        const string ownMacHex = "020000000033";
        const string ownBtId = "Bluetooth#Bluetooth020000000000-020000000033";

        // 1. 复现前桌场景：本机仅配对 User AirPods (AirPods 3rd Gen)，未连接时前桌打开 AirPods 4 (ANC) 或同款 AirPods 3 均必须 100% 屏蔽
        using (var svc = new AirPodsService())
        {
            int popups = 0;
            svc.LidOpenedOrConnected += _ => popups++;
            svc.ApplyPairedPnpResolutionForTest(
                pairedByMac: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ownMacHex] = "User AirPods" },
                modelsByMac: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ownMacHex] = "AirPods (3rd Gen)" },
                byModel: new Dictionary<string, string>(StringComparer.Ordinal) { ["AirPods (3rd Gen)"] = "User AirPods" },
                firstFriendlyName: "User AirPods");

            var frontDeskAirPods4Open = MakeModelAirPodsPacket(0x201B, 0x55, 0xAA, 0x36);
            var frontDeskAirPods4Pair = MakeModelAirPodsPacket(0x201B, 0x55, 0xAA, 0x36);
            frontDeskAirPods4Pair[2] = 0x00;
            var frontDeskSameModel3Open = MakeModelAirPodsPacket(0x2013, 0x55, 0xAA, 0x36);

            bool a1 = svc.ProcessAdvertisementAtForTest(0x0200000000D1UL, AppleBleParser.AppleCompanyId, frontDeskAirPods4Open, -58, now, overrideHasPaired: true);
            bool a2 = svc.ProcessAdvertisementAtForTest(0x0200000000D2UL, AppleBleParser.AppleCompanyId, frontDeskAirPods4Pair, -55, now.AddSeconds(1), overrideHasPaired: true);
            bool a3 = svc.ProcessAdvertisementAtForTest(0x0200000000D3UL, AppleBleParser.AppleCompanyId, frontDeskSameModel3Open, -55, now.AddSeconds(2), overrideHasPaired: true);

            Assert(!a1 && !a2 && !a3 && !svc.IsConnected && popups == 0 && svc.CurrentStatus is null,
                "Disconnected PC strictly blocks front-desk AirPods 4 (ANC), pairing mode, and even same-model AirPods 3");

            // 2. 启动竞态 Fail-Closed：刚连上本机经典蓝牙但 PnP 尚未完成 (pnpResolved=false) 时，前桌 AirPods 4 必须被拦截
            svc.SimulateSystemBluetoothEventForTest(
                ownBtId, "User AirPods", isPaired: true, isConnected: true,
                isEnumerationComplete: false, resolvedModelName: null, pnpResolved: false);
            using var coldSvc = new AirPodsService();
            coldSvc.SimulateSystemBluetoothEventForTest(
                ownBtId, "User AirPods", isPaired: true, isConnected: true,
                isEnumerationComplete: false, resolvedModelName: null, pnpResolved: false);
            bool prePnpAccepted = coldSvc.ProcessAdvertisementAtForTest(0x0200000000D4UL, AppleBleParser.AppleCompanyId, frontDeskAirPods4Open, -58, now, overrideHasPaired: true);
            Assert(!prePnpAccepted && coldSvc.CurrentStatus is { DeviceName: "User AirPods", LeftPct: null, ModelName: "AirPods" },
                "Pre-PnP startup race fails closed and blocks front-desk AirPods 4 from hijacking User AirPods");

            coldSvc.ApplyPairedPnpResolutionForTest(
                pairedByMac: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ownMacHex] = "User AirPods" },
                modelsByMac: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ownMacHex] = "AirPods (3rd Gen)" },
                byModel: new Dictionary<string, string>(StringComparer.Ordinal) { ["AirPods (3rd Gen)"] = "User AirPods" },
                firstFriendlyName: "User AirPods");

            bool postPnpForeign = coldSvc.ProcessAdvertisementAtForTest(0x0200000000D4UL, AppleBleParser.AppleCompanyId, frontDeskAirPods4Open, -58, now.AddSeconds(1), overrideHasPaired: true);
            var ownAirPods3Dual = MakeModelAirPodsPacket(0x2013, 0x2B, 0x9A, 0x0F);
            bool postPnpOwn = coldSvc.ProcessAdvertisementAtForTest(0x0200000000E1UL, AppleBleParser.AppleCompanyId, ownAirPods3Dual, -59, now.AddSeconds(2), overrideHasPaired: true);
            Assert(!postPnpForeign && postPnpOwn && coldSvc.CurrentStatus is { DeviceName: "User AirPods", ModelName: "AirPods (3rd Gen)", LeftPct: 100, RightPct: 95, InEarCount: 2 },
                "Post-PnP strictly rejects AirPods 4 (ANC) while accepting own AirPods (3rd Gen) as User AirPods");
        }

        // 3. 主副耳切换后新地址继续更新显示，但不能跨地址比较佩戴数或复用待恢复的播放会话。
        {
            var t = now;
            bool playing = true;
            int pauses = 0, plays = 0;
            bool everSawConflict = false;

            using var svc = new AirPodsService();
            svc.StatusChanged += s => { if (s.HasNearbyBleConflict) everSawConflict = true; };
            using var ear = new AirPodsEarDetectionProvider(
                svc,
                isPlaying: () => playing,
                pauseAsync: () => { if (!playing) return Task.FromResult(false); pauses++; playing = false; return Task.FromResult(true); },
                playAsync: () => { if (playing) return Task.FromResult(false); plays++; playing = true; return Task.FromResult(true); },
                clock: () => t);
            ear.StartAsync().GetAwaiter().GetResult();

            svc.SimulateSystemBluetoothEventForTest(
                ownBtId, "User AirPods", isPaired: true, isConnected: true,
                isEnumerationComplete: true, resolvedModelName: "AirPods (3rd Gen)");

            const ulong addrLeftPrimary = 0x0200000000F1UL;
            const ulong addrRightHandoff = 0x0200000000F2UL;
            const ulong addrRewearRpa = 0x0200000000F3UL;
            const ulong addrTimedRotation = 0x0200000000F4UL;

            // 双耳佩戴，左耳主广播 (flip=false, B5=0x2B, L=100%, R=95%)
            var pBothLeftPrimary = MakeModelAirPodsPacket(0x2013, 0x2B, 0x9A, 0x0F);
            svc.ProcessAdvertisementAtForTest(addrLeftPrimary, AppleBleParser.AppleCompanyId, pBothLeftPrimary, -59, t, overrideHasPaired: true);
            ear.WaitPendingActionsAsync().GetAwaiter().GetResult();
            Assert(svc.CurrentStatus is { InEarCount: 2, HasNearbyBleConflict: false } && pauses == 0,
                "Dual in-ear Left-primary baseline established cleanly");

            // 摘下左耳：左耳停止广播，右耳接管为新 RPA (flip=true, B5=0x02, curr=R=95% inEar, anot=L=100% outOfEar -> byte6=0xA9)
            var pRightOnlyRightPrimary = MakeModelAirPodsPacket(0x2013, 0x02, 0xA9, 0x0F);
            t = t.AddMilliseconds(600);
            svc.ProcessAdvertisementAtForTest(addrRightHandoff, AppleBleParser.AppleCompanyId, pRightOnlyRightPrimary, -60, t, overrideHasPaired: true);
            t = t.AddMilliseconds(800); // total activeSilence = 1.4s >= 1.2s, candidateSpan = 0.8s >= 0.4s
            bool promotedOut = svc.ProcessAdvertisementAtForTest(addrRightHandoff, AppleBleParser.AppleCompanyId, pRightOnlyRightPrimary, -60, t, overrideHasPaired: true);
            ear.WaitPendingActionsAsync().GetAwaiter().GetResult();

            Assert(promotedOut && !everSawConflict && svc.CurrentStatus is { InEarCount: 1, LeftInEar: false, RightInEar: true }
                && pauses == 0 && plays == 0 && playing,
                "Primary-bud handoff (Left->Right) updates the display and silently seeds the new address");

            // 在同一地址摘下最后一只，确认本次暂停有效；10 秒后双耳戴回却切换地址，取消自动恢复。
            var pNeitherRightPrimary = MakeModelAirPodsPacket(0x2013, 0x00, 0xA9, 0x0F);
            for (int i = 0; i < 2; i++)
            {
                t = t.AddMilliseconds(200);
                svc.ProcessAdvertisementAtForTest(addrRightHandoff, AppleBleParser.AppleCompanyId, pNeitherRightPrimary, -60, t, overrideHasPaired: true);
            }
            ear.WaitPendingActionsAsync().GetAwaiter().GetResult();
            Assert(svc.CurrentStatus is { InEarCount: 0 } && pauses == 1 && !playing,
                "Removing the last bud on the same address still pauses playback");

            t = t.AddSeconds(10);
            svc.ProcessAdvertisementAtForTest(addrRewearRpa, AppleBleParser.AppleCompanyId, pBothLeftPrimary, -59, t, overrideHasPaired: true);
            t = t.AddMilliseconds(700);
            bool promotedIn = svc.ProcessAdvertisementAtForTest(addrRewearRpa, AppleBleParser.AppleCompanyId, pBothLeftPrimary, -59, t, overrideHasPaired: true);
            ear.WaitPendingActionsAsync().GetAwaiter().GetResult();

            Assert(promotedIn && !everSawConflict && svc.CurrentStatus is { InEarCount: 2 }
                && pauses == 1 && plays == 0 && !playing,
                "Re-wearing on another RPA cannot consume an earlier address's pending resume");

            // 4. 手动重新播放，然后同状态 RPA 轮换也要更新基线，后续同址摘耳立即生效。
            playing = true;
            var previousGeneration = svc.CurrentStatus?.EarSourceGeneration;
            t = t.AddSeconds(4.5);
            bool rotated = svc.ProcessAdvertisementAtForTest(addrTimedRotation, AppleBleParser.AppleCompanyId, pBothLeftPrimary, -59, t, overrideHasPaired: true);
            ear.WaitPendingActionsAsync().GetAwaiter().GetResult();
            Assert(rotated && !everSawConflict && svc.CurrentStatus is { InEarCount: 2, HasNearbyBleConflict: false } rotatedStatus
                && rotatedStatus.EarSourceGeneration != previousGeneration && pauses == 1 && plays == 0 && playing,
                "An identical snapshot on a rotated address silently establishes a new baseline");

            // 5. bothInCase (0x04) 在满电未充电时 1 帧即判定摘下暂停
            t = t.AddSeconds(2);
            var pBothInCaseNotCharging = MakeModelAirPodsPacket(0x2013, 0x24, 0x9A, 0x08);
            svc.ProcessAdvertisementAtForTest(addrTimedRotation, AppleBleParser.AppleCompanyId, pBothInCaseNotCharging, -59, t, overrideHasPaired: true);
            ear.WaitPendingActionsAsync().GetAwaiter().GetResult();
            Assert(svc.CurrentStatus is { InEarCount: 0 } && pauses == 2 && !playing,
                "bothInCase bit (0x04) triggers immediate 1-frame out-of-ear auto-pause even when not charging");
        }

        // 6. 远场同型号同学 (-70 dBm) 交错广播不破坏本机近场 (-58 dBm) 入耳检测，且近场强信号可抢占弱信号误锁
        {
            var t = now;
            bool playing = true;
            int pauses = 0;
            using var svc = new AirPodsService();
            using var ear = new AirPodsEarDetectionProvider(
                svc,
                isPlaying: () => playing,
                pauseAsync: () => { if (!playing) return Task.FromResult(false); pauses++; playing = false; return Task.FromResult(true); },
                playAsync: () => { if (playing) return Task.FromResult(false); playing = true; return Task.FromResult(true); },
                clock: () => t);
            ear.StartAsync().GetAwaiter().GetResult();

            svc.SimulateSystemBluetoothEventForTest(
                ownBtId, "User AirPods", isPaired: true, isConnected: true,
                isEnumerationComplete: true, resolvedModelName: "AirPods (3rd Gen)");

            const ulong distantClassmate = 0x0200000000A8UL;
            const ulong ownCloseBuds = 0x0200000000A9UL;
            var pClassmateSingle = MakeModelAirPodsPacket(0x2013, 0x28, 0x55, 0x0F);
            var pOwnDual = MakeModelAirPodsPacket(0x2013, 0x2B, 0x9A, 0x0F);
            var pOwnSingle = MakeModelAirPodsPacket(0x2013, 0x28, 0x9A, 0x0F);

            // 远场同学先发了一帧 (-70 dBm)，紧接着本机近场强信号 (-58 dBm, +12 dB) 立刻抢占回来
            svc.ProcessAdvertisementAtForTest(distantClassmate, AppleBleParser.AppleCompanyId, pClassmateSingle, -70, t, overrideHasPaired: true);
            t = t.AddMilliseconds(300);
            bool preempted = svc.ProcessAdvertisementAtForTest(ownCloseBuds, AppleBleParser.AppleCompanyId, pOwnDual, -58, t, overrideHasPaired: true);
            ear.WaitPendingActionsAsync().GetAwaiter().GetResult();
            Assert(preempted && svc.CurrentStatus is { LeftPct: 100, RightPct: 95, InEarCount: 2, HasNearbyBleConflict: false },
                "Strong own AirPods (-58 dBm) immediately preempts accidental weak distant lock (-70 dBm)");

            // 远场同学继续交错发包 (-70 dBm)，差值 12 dB > 8 dB -> 静默忽略且不影响本机入耳自动暂停
            t = t.AddSeconds(1);
            bool rivalRejected = !svc.ProcessAdvertisementAtForTest(distantClassmate, AppleBleParser.AppleCompanyId, pClassmateSingle, -70, t, overrideHasPaired: true);
            t = t.AddSeconds(1);
            svc.ProcessAdvertisementAtForTest(ownCloseBuds, AppleBleParser.AppleCompanyId, pOwnSingle, -58, t, overrideHasPaired: true);
            t = t.AddMilliseconds(300);
            svc.ProcessAdvertisementAtForTest(ownCloseBuds, AppleBleParser.AppleCompanyId, pOwnSingle, -58, t, overrideHasPaired: true);
            ear.WaitPendingActionsAsync().GetAwaiter().GetResult();
            Assert(rivalRejected && svc.CurrentStatus is { HasNearbyBleConflict: false, InEarCount: 1 } && pauses == 1 && !playing,
                "Distant same-model classmate (-70 dBm) stays blocked without disarming close-range own ear detection (-58 dBm)");
        }

        // 7. 快摘快戴异步竞态防护：PauseAsync 尚未返回时用户已戴回耳机，最终媒体必须恢复为播放态，绝不戴着耳机被旧 Pause 停住
        {
            var t = now;
            bool playing = true;
            int pauseCalls = 0, playCalls = 0;
            var pauseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var svc = new AirPodsService();
            using var ear = new AirPodsEarDetectionProvider(
                svc,
                isPlaying: () => playing,
                pauseAsync: async () =>
                {
                    pauseCalls++;
                    pauseStarted.TrySetResult();
                    await releasePause.Task.ConfigureAwait(false);
                    playing = false;
                    return true;
                },
                playAsync: () =>
                {
                    if (playing) return Task.FromResult(false);
                    playCalls++;
                    playing = true;
                    return Task.FromResult(true);
                },
                clock: () => t);
            ear.StartAsync().GetAwaiter().GetResult();

            svc.SimulateSystemBluetoothEventForTest(
                ownBtId, "User AirPods", isPaired: true, isConnected: true,
                isEnumerationComplete: true, resolvedModelName: "AirPods (3rd Gen)");

            var pDual = MakeModelAirPodsPacket(0x2013, 0x2B, 0x9A, 0x0F);
            var pSingle = MakeModelAirPodsPacket(0x2013, 0x28, 0x9A, 0x0F);
            svc.InjectAdvertisement(AppleBleParser.AppleCompanyId, pDual, -58);

            // 摘下一只 -> PauseAsync 进入执行中但尚未把 playing 改成 false
            t = t.AddSeconds(1);
            svc.InjectAdvertisement(AppleBleParser.AppleCompanyId, pSingle, -58);
            svc.InjectAdvertisement(AppleBleParser.AppleCompanyId, pSingle, -58);
            pauseStarted.Task.Wait(TimeSpan.FromSeconds(2));

            // 此时 playing 仍为 true，用户立刻戴回耳机
            t = t.AddMilliseconds(300);
            svc.InjectAdvertisement(AppleBleParser.AppleCompanyId, pDual, -58);
            svc.InjectAdvertisement(AppleBleParser.AppleCompanyId, pDual, -58);

            // 放行迟到的 PauseAsync，随后排队的 Resume 必须把音乐恢复为播放态
            releasePause.TrySetResult();
            ear.WaitPendingActionsAsync().GetAwaiter().GetResult();

            Assert(pauseCalls == 1 && playCalls == 1 && playing,
                "Quick remove-and-rewear while PauseAsync is in-flight reliably ends in Playing state");
        }
    }

    private static void TestBleLifecycle()
    {
        Console.WriteLine("[22] Testing on-demand BLE, synthetic WinRT buffers and liveness deadlines...");
        using var service = new AirPodsService();
        const string id = "Bluetooth#Bluetooth020000000000-020000000035";
        void Change(bool paired, bool connected) =>
            service.SimulateSystemBluetoothEventForTest(id, "Test AirPods", paired, connected,
                resolvedModelName: "AirPods (3rd Gen)");
        AirPodsService.BleAction Decide(bool scanning = false, bool retry = false) =>
            AirPodsService.SelectBleAction(true, service.IsOsBluetoothConnected, scanning, retry);

        Change(true, false);
        Assert(Decide() == AirPodsService.BleAction.Pause && service.NextLivenessUtc == null,
            "Pairing alone leaves BLE and watchdog idle");
        Change(false, true);
        Assert(Decide() == AirPodsService.BleAction.Pause, "Unpaired connections cannot open BLE");
        Change(true, true);
        Assert(Decide() == AirPodsService.BleAction.Start && service.NextLivenessUtc == null,
            "Classic connection starts BLE immediately without polling for empty samples");
        Assert(Decide(scanning: true) == AirPodsService.BleAction.None &&
            Decide(retry: true) == AirPodsService.BleAction.None,
            "Duplicate callbacks neither resubscribe nor bypass BLE fault backoff");
        Assert(!AirPodsService.IsCurrentRetry(false, 1, 2, true) &&
            !AirPodsService.IsCurrentRetry(true, 2, 2, true) &&
            !AirPodsService.IsCurrentRetry(false, 2, 2, false) &&
            AirPodsService.IsCurrentRetry(false, 2, 2, true), "Only a live, pending retry may run");

        static byte[]? Read(byte[] bytes)
        {
            using var writer = new DataWriter();
            writer.WriteBytes(bytes);
            return AirPodsService.ReadProximityPayload(writer.DetachBuffer());
        }
        var packet = MakeModelAirPodsPacket(0x2013, 0x2A, 0x66, 0x0F);
        Assert(Read(packet[..8]) == null && Read(packet[..9])?.SequenceEqual(packet[..9]) == true,
            "WinRT reader checks minimum length without losing the first byte");
        var other = (byte[])packet.Clone();
        other[0] = 0x10;
        Assert(Read(other) == null, "Non-proximity packets are rejected before copying");
        var first = Read(packet);
        var now = DateTime.UtcNow;
        Assert(first != null && first.SequenceEqual(packet) &&
            service.ProcessAdvertisementAtForTest(0x020000000035UL, AppleBleParser.AppleCompanyId,
                first, -58, now, overrideHasPaired: true), "Complete first proximity frame reaches parser");
        Assert(service.NextLivenessUtc == now + AirPodsService.BatterySampleLifetime,
            "Battery sample schedules expiry");
        service.CheckLiveness(now + AirPodsService.BatterySampleLifetime);
        Assert(service.IsConnected && service.NextLivenessUtc == null,
            "Expiry disarms the watchdog without disconnecting classic Bluetooth");
        Change(true, false);
        Assert(Decide(true, true) == AirPodsService.BleAction.Pause && !service.IsConnected,
            "Last disconnect cancels pending BLE work");
        Change(true, true);
        Assert(Decide() == AirPodsService.BleAction.Start, "Classic reconnect resumes BLE");
        service.SimulateSystemBluetoothRemovedForTest(id);
        Assert(Decide(true) == AirPodsService.BleAction.Pause, "Removal pauses BLE");
        var start = DateTime.UtcNow;
        service.InjectAdvertisement(AppleBleParser.AppleCompanyId,
            Convert.FromHexString("071901142055887805000000000000000000000000000000000000"));
        var grace = service.NextLivenessUtc;
        Assert(grace >= start.AddSeconds(15) && grace <= DateTime.UtcNow.AddSeconds(15),
            "A pending disconnect grace period keeps the watchdog armed");
        service.CheckLiveness(grace!.Value.AddTicks(-1));
        Assert(service.IsConnected, "Grace period is honored until its deadline");
        service.CheckLiveness(grace.Value);
        Assert(!service.IsConnected && service.NextLivenessUtc == null, "Grace expiry disarms the watchdog");
        service.Stop();
        service.Stop();
        Assert(!service.IsRunning && service.NextLivenessUtc == null &&
            AirPodsService.SelectBleAction(false, true, false, false) == AirPodsService.BleAction.None,
            "Repeated stop is idempotent and stale connection cannot start BLE");
    }

    private static void TestAddressChangesAndBatteryExpiry()
    {
        Console.WriteLine("[20] Testing same-model preemption and per-channel battery expiry...");
        using var service = new AirPodsService();
        var now = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
        int pauses = 0, plays = 0;
        using var ear = new AirPodsEarDetectionProvider(service, () => true,
            () => { pauses++; return Task.FromResult(true); },
            () => { plays++; return Task.FromResult(true); }, () => now);
        ear.StartAsync().GetAwaiter().GetResult();
        service.SimulateSystemBluetoothEventForTest("Bluetooth#Bluetooth020000000000-020000000033",
            "Test AirPods", isPaired: true, isConnected: true, isEnumerationComplete: true,
            resolvedModelName: "AirPods (3rd Gen)");

        bool Feed(ulong address, short rssi, byte state, byte battery, byte box) =>
            service.ProcessAdvertisementAtForTest(address, AppleBleParser.AppleCompanyId,
                MakeModelAirPodsPacket(0x2013, state, battery, box), rssi, now, overrideHasPaired: true);

        const ulong a = 0x020000000041UL, b = 0x020000000042UL;
        bool seeded = Feed(a, -70, 0x2A, 0x66, 0x0F);
        Assert(seeded && service.CurrentStatus is { InEarCount: 2, LeftPct: 65, HasEarDetection: true },
            "Weak same-model address starts with two buds worn");
        now = now.AddMilliseconds(100);
        bool first = Feed(b, -48, 0x28, 0x22, 0x48);
        Assert(first && service.CurrentStatus is { LeftPct: 25, HasEarDetection: false },
            "Stronger address is display-only on its first packet");
        now = now.AddMilliseconds(200);
        bool confirmed = Feed(b, -48, 0x28, 0x22, 0x48);
        ear.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(confirmed && service.CurrentStatus is { InEarCount: 1, HasEarDetection: true, HasNearbyBleConflict: false }
            && pauses == 0 && plays == 0, "Two stronger single-bud packets never pause the previous address's session");

        var expires = now + AirPodsService.BatterySampleLifetime;
        now = expires.AddSeconds(-1);
        Feed(b, -48, 0x28, 0x2F, 0x0F);
        service.CheckLiveness(now);
        Assert(service.CurrentStatus is { LeftPct: 25, RightPct: 25, CasePct: 85 },
            "The single missing-packet filter retains unexpired samples");
        now = expires;
        service.CheckLiveness(now);
        Assert(service.CurrentStatus is { LeftPct: null, RightPct: 25, CasePct: null, CaseCharging: false,
            IsLidOpen: false, IsOsBluetoothConnected: true, HasEarDetection: true },
            "A fresh right sample cannot renew a stale left bud or case");

        now = now.AddHours(1);
        int changes = 0;
        service.StatusChanged += _ => changes++;
        service.CheckLiveness(now);
        service.CheckLiveness(now.AddSeconds(1));
        Assert(changes == 1 && service.CurrentStatus is { IsConnected: true, IsOsBluetoothConnected: true,
            HasBudBattery: false, CasePct: null, AnyCharging: false, HasEarDetection: false, InEarCount: 0 },
            "BLE silence publishes unknown readings once without disconnecting classic Bluetooth");
        now = now.AddSeconds(2);
        bool refreshed = Feed(b, -48, 0x24, 0x99, 0x47);
        ear.WaitPendingActionsAsync().GetAwaiter().GetResult();
        Assert(refreshed && service.CurrentStatus is { LeftPct: 95, RightPct: 95, CasePct: 75,
            IsLidOpen: true, CaseCharging: true, HasEarDetection: true } && pauses == 0 && plays == 0,
            "Reopening after silence restores current readings and starts a fresh ear baseline");
    }

    private static async Task TestEarCommandLifecycleAsync()
    {
        Console.WriteLine("[21] Testing pause ownership, rapid re-wear and cancellation...");
        var deadline = TimeSpan.FromSeconds(5);
        var both = MakeAirPodsPacket(0x2A, 0x88, 0x0F);
        var single = MakeAirPodsPacket(0x28, 0x88, 0x0F);
        foreach (var scenario in new[] { "same", "session", "track", "output", "expired", "manual pause",
                     "failed", "threw", "timeout", "restart", "disable" })
        {
            var now = new DateTime(2026, 12, 8, 11, 0, 0, DateTimeKind.Utc);
            var identity = (Session: "A", Track: "1");
            var playing = scenario != "manual pause";
            int pauses = 0, plays = 0;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var initial = new AudioOutputState("buds", "Test buds", true, true, "desk", "Test desk", false);
            var changed = new AudioOutputState("desk", "Test desk", false, true, "buds", "Test buds", true);
            using var output = new AudioDeviceService(() => (true, changed.CurrentName, changed), initial);
            using var service = new AirPodsService();
            using var ear = new AirPodsEarDetectionProvider(service, () => playing,
                pauseAsync: () =>
                {
                    if (Interlocked.Increment(ref pauses) == 1)
                    {
                        started.TrySetResult();
                        return release.Task;
                    }
                    playing = false;
                    return Task.FromResult(true);
                },
                playAsync: () => { Interlocked.Increment(ref plays); playing = true; return Task.FromResult(true); },
                clock: () => now, mediaIdentity: () => identity, audioDevice: output,
                commandTimeout: scenario == "timeout" ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(10));

            void Wear(byte[] packet)
            {
                service.InjectAdvertisement(AppleBleParser.AppleCompanyId, packet, -55);
                service.InjectAdvertisement(AppleBleParser.AppleCompanyId, packet, -55);
            }

            await ear.StartAsync();
            service.SimulateSystemBluetoothEventForTest("Bluetooth#Bluetooth020000000000-020000000034",
                "Test AirPods Pro 2", isPaired: true, isConnected: true, isEnumerationComplete: true,
                resolvedModelName: "AirPods Pro 2");
            Wear(both);
            Wear(single);
            var first = ear.WaitPendingActionsAsync();
            if (scenario == "manual pause")
            {
                await first.WaitAsync(deadline);
                Wear(both);
                await ear.WaitPendingActionsAsync().WaitAsync(deadline);
                Assert(pauses == 0 && plays == 0, "A manually paused track stays paused across removal and re-wear");
                continue;
            }

            try
            {
                await started.Task.WaitAsync(deadline);
                if (scenario is "restart" or "disable")
                {
                    if (scenario == "restart") { ear.Stop(); await ear.StartAsync(); }
                    else { ear.Enabled = false; ear.Enabled = true; }
                    Wear(both);
                    Wear(single);
                    await ear.WaitPendingActionsAsync().WaitAsync(deadline);
                    Assert(pauses == 2 && !playing && !release.Task.IsCompleted,
                        $"A hung pause does not block the next removal after {scenario}");
                    release.TrySetResult(true);
                    await first.WaitAsync(deadline);
                    Wear(both);
                    await ear.WaitPendingActionsAsync().WaitAsync(deadline);
                    Assert(plays == 1 && playing, $"Only the new pause owns the resume after {scenario}");
                    continue;
                }

                playing = false;
                if (scenario is "failed" or "threw" or "timeout")
                {
                    Wear(both);
                    if (scenario == "timeout") await first.WaitAsync(deadline);
                    if (scenario == "threw") release.TrySetException(new InvalidOperationException("simulated failure"));
                    else release.TrySetResult(scenario == "timeout");
                    await first.WaitAsync(deadline);
                }
                else
                {
                    release.TrySetResult(true);
                    await first.WaitAsync(deadline);
                    if (scenario == "session") identity.Session = "B";
                    if (scenario == "track") identity.Track = "2";
                    if (scenario == "output") await output.TryToggleOutputAsync().WaitAsync(deadline);
                    now = now.AddSeconds(scenario == "expired" ? 61 : 60);
                    Wear(both);
                }
                await ear.WaitPendingActionsAsync().WaitAsync(deadline);
                bool resume = scenario == "same";
                Assert(pauses == 1 && plays == (resume ? 1 : 0) && playing == resume,
                    $"Automatic resume requires a successful pause on the same track, session and output ({scenario})");
            }
            finally { release.TrySetResult(false); }
        }
    }

    private static void TestAllModelIconsCoverageAndGeometryIntegrity()
    {
        Console.WriteLine("[18] Testing Per-Model AirPods / Beats Vector Icon Catalog (All 16 Model IDs -> 10 Families)...");

        (ushort Id, AirPodsIconFamily ExpectedFamily)[] matrix =
        [
            (0x2002, AirPodsIconFamily.AirPods1And2),
            (0x200F, AirPodsIconFamily.AirPods1And2),
            (0x2013, AirPodsIconFamily.AirPods3),
            (0x2019, AirPodsIconFamily.AirPods4),
            (0x201B, AirPodsIconFamily.AirPods4),
            (0x200E, AirPodsIconFamily.AirPodsPro),
            (0x2014, AirPodsIconFamily.AirPodsPro2),
            (0x2024, AirPodsIconFamily.AirPodsPro2),
            (0x200A, AirPodsIconFamily.AirPodsMax),
            (0x201F, AirPodsIconFamily.AirPodsMax),
            (0x200B, AirPodsIconFamily.PowerbeatsPro),
            (0x201D, AirPodsIconFamily.PowerbeatsPro),
            (0x2011, AirPodsIconFamily.BeatsStudioBuds),
            (0x2016, AirPodsIconFamily.BeatsStudioBuds),
            (0x2017, AirPodsIconFamily.BeatsFitPro),
            (0x2026, AirPodsIconFamily.BeatsSoloBuds),
        ];

        var seenFamilies = new HashSet<AirPodsIconFamily>();
        foreach (var (id, expectedFamily) in matrix)
        {
            var modelName = AppleBleParser.ResolveModelName(id);
            Assert(modelName is not null, $"Model ID 0x{id:X4} resolves to non-null name");

            var family = AirPodsModelIcons.ResolveFamily(modelName);
            seenFamilies.Add(family);
            Assert(family == expectedFamily, $"Model '{modelName}' maps to {expectedFamily} (got {family})");

            var geos = AirPodsModelIcons.ResolveGeometries(modelName);
            bool valid = geos.Left.IsFrozen && geos.Right.IsFrozen && geos.Case.IsFrozen && geos.Mini.IsFrozen
                && geos.Left.Bounds.Width > 5 && geos.Left.Bounds.Height > 5
                && geos.Right.Bounds.Width > 5 && geos.Right.Bounds.Height > 5
                && geos.Case.Bounds.Width > 5 && geos.Case.Bounds.Height > 5
                && geos.Mini.Bounds.Width > 5 && geos.Mini.Bounds.Height > 5;
            Assert(valid, $"Model '{modelName}' icon geometries parse, freeze, and have valid bounds");
        }

        Assert(seenFamilies.Count == 10, $"All 10 distinct AirPods/Beats icon families covered (got {seenFamilies.Count})");
        Assert(AirPodsModelIcons.ResolveSet("AirPods Pro").CasePathData != AirPodsModelIcons.ResolveSet("AirPods Pro 2").CasePathData,
            "AirPods Pro and AirPods Pro 2 have distinct case silhouettes (lanyard loop)");
        Assert(AirPodsModelIcons.ResolveSet("AirPods (3rd Gen)").CasePathData != AirPodsModelIcons.ResolveSet("AirPods 4 (ANC)").CasePathData,
            "AirPods 3 and AirPods 4 have distinct compact case silhouettes");
        Assert(AirPodsModelIcons.ResolveSet("AirPods (1st Gen)").LeftPathData != AirPodsModelIcons.ResolveSet("AirPods (3rd Gen)").LeftPathData,
            "AirPods 1/2 and AirPods 3 have distinct long-stem vs contoured-stem silhouettes");
    }

    private static int RunLiveBleSniffer(int durationSeconds)
    {
        Console.WriteLine($"[Sniff] Listening for Apple Continuity 0x07 BLE packets for {durationSeconds}s...");
        Console.WriteLine("[Sniff] Take an AirPod out / put it back in to inspect Byte 5 in-ear bits live.");
        Console.WriteLine();

        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active,
        };
        watcher.AdvertisementFilter.Advertisement.ManufacturerData.Add(new BluetoothLEManufacturerData
        {
            CompanyId = AppleBleParser.AppleCompanyId,
        });

        int count = 0;
        watcher.Received += (_, args) =>
        {
            foreach (var mfg in args.Advertisement.ManufacturerData)
            {
                if (mfg.CompanyId != AppleBleParser.AppleCompanyId || mfg.Data == null || mfg.Data.Length < 9)
                    continue;

                byte[] data;
                using (var reader = DataReader.FromBuffer(mfg.Data))
                {
                    data = new byte[reader.UnconsumedBufferLength];
                    reader.ReadBytes(data);
                }

                if (data[0] != AppleBleParser.ProximityPairingType)
                    continue;

                byte b5 = data[5];
                bool flipped = (b5 & 0x20) == 0;
                bool currInEar = (b5 & 0x02) != 0;
                bool bothInCase = (b5 & 0x04) != 0;
                bool anotInEar = (b5 & 0x08) != 0;

                if (AppleBleParser.TryParse(mfg.CompanyId, data, out var s))
                {
                    count++;
                    Console.WriteLine(
                        $"[{DateTime.Now:HH:mm:ss.fff}] RSSI={args.RawSignalStrengthInDBm,4}dBm Addr={args.BluetoothAddress:X12} " +
                        $"Model={s.ModelName} B5=0x{b5:X2}({Convert.ToString(b5, 2).PadLeft(8, '0')}) " +
                        $"flip={flipped} curr={currInEar} anot={anotInEar} case={bothInCase} => " +
                        $"L={s.LeftPct?.ToString() ?? "--"}%(inEar={s.LeftInEar},chg={s.LeftCharging}) " +
                        $"R={s.RightPct?.ToString() ?? "--"}%(inEar={s.RightInEar},chg={s.RightCharging}) " +
                        $"Case={s.CasePct?.ToString() ?? "--"}%");
                }
            }
        };

        try
        {
            watcher.Start();
            Thread.Sleep(TimeSpan.FromSeconds(durationSeconds));
            watcher.Stop();
            Console.WriteLine();
            Console.WriteLine($"[Sniff] Done. Captured {count} Apple 0x07 AirPods packets.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Sniff] Failed: {ex.Message}");
            return 1;
        }
    }

    private static int RunLiveBluetoothDiagnostic()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var props = new[]
        {
            "System.Devices.Aep.IsConnected",
            "System.Devices.Aep.IsPaired",
            "System.Devices.Aep.DeviceAddress"
        };

        var selector = Windows.Devices.Bluetooth.BluetoothDevice.GetDeviceSelectorFromPairingState(true);
        Console.WriteLine($"=== 1. Selector ===\n{selector}\n");

        Console.WriteLine("=== 1a. FindAllAsync(selector, props) [DeviceInterface] ===");
        var devsDefault = Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(selector, props).AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"Count = {devsDefault.Count}");
        foreach (var d in devsDefault)
        {
            var bt = Windows.Devices.Bluetooth.BluetoothDevice.FromIdAsync(d.Id).AsTask().GetAwaiter().GetResult();
            var connProp = d.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var c) ? c : "(missing)";
            var pairProp = d.Properties.TryGetValue("System.Devices.Aep.IsPaired", out var p) ? p : "(missing)";
            var addrProp = d.Properties.TryGetValue("System.Devices.Aep.DeviceAddress", out var a) ? a : "(missing)";
            Console.WriteLine($"  Name='{d.Name}' Id='{d.Id}' Aep.Conn={connProp} Aep.Pair={pairProp} Aep.Addr={addrProp} | BtDev.Status={bt?.ConnectionStatus} Addr={bt?.BluetoothAddress:X12}");
            bt?.Dispose();
        }

        Console.WriteLine("\n=== 1b. FindAllAsync(selector, props, AssociationEndpoint) [CURRENT btWatcher!] ===");
        var devsAep = Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(selector, props, Windows.Devices.Enumeration.DeviceInformationKind.AssociationEndpoint).AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"Count = {devsAep.Count}");
        foreach (var d in devsAep)
        {
            var connProp = d.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var c) ? c : "(missing)";
            var pairProp = d.Properties.TryGetValue("System.Devices.Aep.IsPaired", out var p) ? p : "(missing)";
            var addrProp = d.Properties.TryGetValue("System.Devices.Aep.DeviceAddress", out var a) ? a : "(missing)";
            Console.WriteLine($"  Name='{d.Name}' Id='{d.Id}' Aep.Conn={connProp} Aep.Pair={pairProp} Aep.Addr={addrProp}");
        }

        Console.WriteLine("\n=== 2. Apple VID PnP Query (CURRENT CODE) ===");
        const string appleVidAqs = "System.Devices.DeviceInstanceId:~~\"VID&0001004C\" OR System.Devices.DeviceInstanceId:~~\"VID&0002004C\"";
        var pnpDevices = Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(appleVidAqs, Array.Empty<string>(), Windows.Devices.Enumeration.DeviceInformationKind.Device).AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"Count = {pnpDevices.Count}");
        foreach (var p in pnpDevices)
        {
            Console.WriteLine($"  PnpName='{p.Name}' PnpId='{p.Id}'");
        }

        Console.WriteLine("\n=== 3. Live AirPodsService internal state after 4s ===");
        using (var svc = new AirPodsService())
        {
            svc.LidOpenedOrConnected += s => Console.WriteLine($"  [EVENT LidOpenedOrConnected] {s}");
            svc.StatusChanged += s => Console.WriteLine($"  [EVENT StatusChanged] {s}");
            svc.Disconnected += () => Console.WriteLine($"  [EVENT Disconnected]");
            svc.Start();
            Thread.Sleep(4000);

            var t = typeof(AirPodsService);
            string DumpField(string name)
            {
                var f = t.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var val = f?.GetValue(svc);
                if (val is System.Collections.IDictionary dict)
                    return "{" + string.Join(", ", dict.Keys.Cast<object>().Select(k => $"{k}={dict[k]}")) + "}";
                if (val is System.Collections.IEnumerable en && val is not string)
                    return "[" + string.Join(", ", en.Cast<object>()) + "]";
                return val?.ToString() ?? "(null)";
            }

            Console.WriteLine($"  IsRunning: {svc.IsRunning}");
            Console.WriteLine($"  IsConnected: {svc.IsConnected}");
            Console.WriteLine($"  IsOsBluetoothConnected: {svc.IsOsBluetoothConnected}");
            Console.WriteLine($"  CurrentStatus: {svc.CurrentStatus}");
            Console.WriteLine($"  _hasPairedAirPods: {DumpField("_hasPairedAirPods")}");
            Console.WriteLine($"  _cachedFriendlyName: {DumpField("_cachedFriendlyName")}");
            Console.WriteLine($"  _btEnumerationCompleted: {DumpField("_btEnumerationCompleted")}");
            Console.WriteLine($"  _btDevices: {DumpField("_btDevices")}");
            Console.WriteLine($"  _connectedBtMacs: {DumpField("_connectedBtMacs")}");
            Console.WriteLine($"  _knownAppleAudioMacs: {DumpField("_knownAppleAudioMacs")}");
            Console.WriteLine($"  _pairedNamesByModel: {DumpField("_pairedNamesByModel")}");
            Console.WriteLine($"  _pairedModelsByMac: {DumpField("_pairedModelsByMac")}");
            Console.WriteLine($"  _activeBluetoothAddress: {DumpField("_activeBluetoothAddress")}");
        }

        Console.WriteLine("\n=== 4. GSMTC Media Sessions ===");
        var mgr = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().GetAwaiter().GetResult();
        foreach (var s in mgr.GetSessions())
        {
            var pb = s.GetPlaybackInfo();
            var ctrl = pb?.Controls;
            Console.WriteLine($"  App={s.SourceAppUserModelId} Status={pb?.PlaybackStatus} CanPause={ctrl?.IsPauseEnabled} CanPlay={ctrl?.IsPlayEnabled} CanToggle={ctrl?.IsPlayPauseToggleEnabled}");
        }

        return 0;
    }
}
