using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Shima.Providers;
using Endpoint = Shima.Core.AudioDeviceService.AudioEndpointInfo;
using FormFactor = Shima.Core.AudioDeviceService.EndpointFormFactor;

namespace WeatherProbe;

public static class AudioLatencyTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 音频输出延迟自动配置自检 ===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        {
            bool valid = true;
            for (int mask = 0; mask < 32; mask++)
            {
                bool Bit(int i) => (mask & (1 << i)) != 0;
                bool demand = Shima.App.NeedsAudioCapture(Bit(0), Bit(1), Bit(2), Bit(3), Bit(4));
                valid &= demand == ((mask & 3) == 1 && (mask & 28) != 0);
            }
            Check("主频谱、后台小球、静音校准与视觉挂起 32 种组合", valid, "capture demand");
        }

        foreach (var cancel in new[] { false, true })
        {
            using var entered = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            using var restarted = new ManualResetEventSlim();
            int starts = 0;
            using var capture = new AudioPulse
            {
                StopTimeoutMs = 10,
                CaptureForTest = () =>
                {
                    if (Interlocked.Increment(ref starts) == 1)
                    {
                        entered.Set();
                        finish.Wait(TimeSpan.FromSeconds(5));
                    }
                    else restarted.Set();
                },
            };
            capture.Start();
            bool first = entered.Wait(TimeSpan.FromSeconds(3));
            capture.Stop();
            for (int i = 0; i < 20; i++) capture.Start();
            if (cancel) capture.Stop();
            finish.Set();
            bool again = restarted.Wait(cancel ? 150 : 3000);
            Check($"音频退出超时后按最新意愿恢复一次，取消={cancel}",
                first && again != cancel && starts == (cancel ? 1 : 2), $"starts={starts}");
        }

        // ---- 1. CoreAudio 新增属性键契约校验 ----
        var enumKey = AudioInterop.PKEY_Device_EnumeratorName;
        var instKey = AudioInterop.PKEY_Device_InstanceId;
        Check("PKEY_Device_EnumeratorName 与 PKEY_Device_InstanceId GUID/PID 精确匹配 Windows SDK",
            enumKey.fmtid == new Guid("a45c254e-df1c-4efd-8020-67d146a850e0") && enumKey.pid == 24
            && instKey.fmtid == new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc") && instKey.pid == 2,
            $"enum=({enumKey.fmtid},{enumKey.pid}), inst=({instKey.fmtid},{instKey.pid})");

        // ---- 2. TryExtractBluetoothVidPid 解析各种 Windows 格式与异常输入 ----
        const string realAirPods3InstanceId =
            @"{1}.BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&2013\7&26b3e1a4&0&AABBCCDDEEFF_C00000000";

        bool okReal = AudioLatencyProfiles.TryExtractBluetoothVidPid(realAirPods3InstanceId, out ushort vid1, out ushort pid1);
        bool okUsbIf = AudioLatencyProfiles.TryExtractBluetoothVidPid("VID&0002004C_PID&2014", out ushort vid2, out ushort pid2);
        bool okUnderscore = AudioLatencyProfiles.TryExtractBluetoothVidPid("BTHLE\\DEV_VID_004C&PID_201F\\8&1234", out ushort vid3, out ushort pid3);
        bool okLower = AudioLatencyProfiles.TryExtractBluetoothVidPid("vid&0001004c_pid&201b", out ushort vid4, out ushort pid4);
        bool badNull = AudioLatencyProfiles.TryExtractBluetoothVidPid(null, out ushort bVid1, out ushort bPid1);
        bool badEmpty = AudioLatencyProfiles.TryExtractBluetoothVidPid("", out _, out _);
        bool badIntel = AudioLatencyProfiles.TryExtractBluetoothVidPid(@"INTELAUDIO\FUNC_01&VEN_8086&DEV_280F", out _, out _);
        bool badShort = AudioLatencyProfiles.TryExtractBluetoothVidPid("VID&0001004C_PID&201", out _, out _);
        bool badLong = AudioLatencyProfiles.TryExtractBluetoothVidPid("VID&0001004C_PID&20135", out _, out _);
        bool badHex = AudioLatencyProfiles.TryExtractBluetoothVidPid("VID&0001004C_PID&ZZZZ", out _, out _);

        Check("TryExtractBluetoothVidPid 正确解析 8 位/4 位/大小写混合格式并拒绝非法串",
            okReal && vid1 == 0x004C && pid1 == 0x2013
            && okUsbIf && vid2 == 0x004C && pid2 == 0x2014
            && okUnderscore && vid3 == 0x004C && pid3 == 0x201F
            && okLower && vid4 == 0x004C && pid4 == 0x201B
            && !badNull && bVid1 == 0 && bPid1 == 0
            && !badEmpty && !badIntel && !badShort && !badLong && !badHex,
            $"real=({okReal},0x{vid1:X4},0x{pid1:X4}), usbIf=({okUsbIf},0x{vid2:X4},0x{pid2:X4}), us=({okUnderscore},0x{vid3:X4},0x{pid3:X4}), low=({okLower},0x{vid4:X4},0x{pid4:X4})");

        // ---- 3. 改名 AirPods 通过真实 Windows BTHENUM VID/PID 精确识别 ----
        var mirukuAirPods = AudioLatencyProfiles.Resolve(
            "耳机 (MirukuのAirPods)",
            FormFactor.Headphones,
            enumeratorName: "BTHENUM",
            deviceInstanceId: realAirPods3InstanceId);
        var fullyRenamedPro2 = AudioLatencyProfiles.Resolve(
            "耳机 (我的小豆豆)",
            FormFactor.Headphones,
            enumeratorName: "BTHENUM",
            deviceInstanceId: @"{1}.BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&2014\7&1&0&112233445566");

        Check("改名 AirPods 经 BTHENUM VID&0001004C_PID&XXXX 精确还原硬件型号与 RTINGS 延迟",
            mirukuAirPods.LatencyMs == 184
            && mirukuAirPods.ProfileLabel == "AirPods (3rd Gen)"
            && mirukuAirPods.Transport == AudioTransportKind.BluetoothA2dp
            && mirukuAirPods.IsMatchedByModel
            && fullyRenamedPro2.LatencyMs == 160
            && fullyRenamedPro2.ProfileLabel == "AirPods Pro 2"
            && fullyRenamedPro2.Transport == AudioTransportKind.BluetoothA2dp
            && fullyRenamedPro2.IsMatchedByModel,
            $"miruku={mirukuAirPods} | renamed={fullyRenamedPro2}");

        // ---- 4. 全量 Apple AirPods / Beats 硬件 PID 映射 ----
        (ushort Pid, int ExpectedMs, string ExpectedLabel)[] applePidCases =
        [
            (0x2002, 180, "AirPods (1st Gen)"),
            (0x200F, 176, "AirPods (2nd Gen)"),
            (0x2013, 184, "AirPods (3rd Gen)"),
            (0x2019, 215, "AirPods 4"),
            (0x201B, 243, "AirPods 4 (ANC)"),
            (0x200E, 188, "AirPods Pro"),
            (0x2014, 160, "AirPods Pro 2"),
            (0x2024, 160, "AirPods Pro 2"),
            (0x200A, 185, "AirPods Max"),
            (0x201F, 189, "AirPods Max (USB-C)"),
            (0x2017, 173, "Beats Fit Pro"),
            (0x200B, 200, "Powerbeats Pro"),
            (0x201D, 200, "Powerbeats Pro 2"),
            (0x2011, 200, "Beats Studio Buds"),
            (0x2016, 200, "Beats Studio Buds+"),
            (0x2026, 200, "Beats Solo Buds"),
        ];
        var pidMismatches = new List<string>();
        foreach (var (pid, expectedMs, expectedLabel) in applePidCases)
        {
            var p = AudioLatencyProfiles.Resolve(
                "耳机 (Custom Name)",
                FormFactor.Headphones,
                enumeratorName: "BTHENUM",
                deviceInstanceId: $@"{{1}}.BTHENUM\{{0000110B-0000-1000-8000-00805F9B34FB}}_VID&0001004C_PID&{pid:X4}\7&0");
            if (p.LatencyMs != expectedMs
                || p.ProfileLabel != expectedLabel
                || p.Transport != AudioTransportKind.BluetoothA2dp
                || !p.IsMatchedByModel)
            {
                pidMismatches.Add($"0x{pid:X4}=>{p}");
            }
        }
        Check($"全部 {applePidCases.Length} 个 Apple AirPods / Beats 蓝牙 PID 精确匹配 RTINGS 延迟",
            pidMismatches.Count == 0,
            string.Join("; ", pidMismatches));

        // ---- 5. AirPods / Beats 名称优先级、knownAirPodsModelName 与防误匹配 ----
        var apPro3 = AudioLatencyProfiles.Resolve("Headphones (AirPods Pro 3 Stereo)", FormFactor.Headphones);
        var apPro2 = AudioLatencyProfiles.Resolve("Headphones (AirPods Pro 2 Stereo)", FormFactor.Headphones);
        var apPro1 = AudioLatencyProfiles.Resolve("Headphones (AirPods Pro Stereo)", FormFactor.Headphones);
        var ap4Anc = AudioLatencyProfiles.Resolve("Headphones (AirPods 4 (ANC) Stereo)", FormFactor.Headphones);
        var ap4 = AudioLatencyProfiles.Resolve("Headphones (AirPods 4 Stereo)", FormFactor.Headphones);
        var ap2024 = AudioLatencyProfiles.Resolve("Headphones (AirPods 2024)", FormFactor.Headphones);
        var husbandAp = AudioLatencyProfiles.Resolve("Headphones (Husband's AirPods)", FormFactor.Headphones);
        var beatsStudioProBt = AudioLatencyProfiles.Resolve("Headphones (Beats Studio Pro)", FormFactor.Headphones, "BTHENUM");
        var beatsSolo4Bt = AudioLatencyProfiles.Resolve("Headphones (Beats Solo 4)", FormFactor.Headphones, "BTHENUM");
        var viaKnownModel = AudioLatencyProfiles.Resolve("耳机 (SilverPod)", FormFactor.Headphones, "BTHENUM", null, knownAirPodsModelName: "AirPods (3rd Gen)");
        var genericKnownDoesNotOverride = AudioLatencyProfiles.Resolve(
            "Headphones (AirPods Pro 2 Stereo)", FormFactor.Headphones, "BTHENUM", null, knownAirPodsModelName: "AirPods");

        Check("AirPods/Beats 名称特异性排序、边界防护与 knownAirPodsModelName 准确",
            apPro3.LatencyMs == 183 && apPro3.Transport == AudioTransportKind.BluetoothA2dp
            && apPro2.LatencyMs == 160 && apPro1.LatencyMs == 188
            && ap4Anc.LatencyMs == 243 && ap4.LatencyMs == 215
            && ap2024.LatencyMs == 185 && ap2024.ProfileLabel == "AirPods"
            && husbandAp.LatencyMs == 185 && husbandAp.Transport == AudioTransportKind.BluetoothA2dp
            && beatsStudioProBt.LatencyMs == 225 && beatsSolo4Bt.LatencyMs == 200
            && viaKnownModel.LatencyMs == 184 && viaKnownModel.ProfileLabel == "AirPods (3rd Gen)"
            && genericKnownDoesNotOverride.LatencyMs == 160 && genericKnownDoesNotOverride.ProfileLabel == "AirPods Pro 2",
            $"pro3={apPro3}, pro2={apPro2}, pro1={apPro1}, ap4Anc={ap4Anc}, ap4={ap4}, ap2024={ap2024}, husb={husbandAp}, bsp={beatsStudioProBt}, bs4={beatsSolo4Bt}, known={viaKnownModel}, genOv={genericKnownDoesNotOverride}");

        // ---- 6. 主流蓝牙品牌与具体型号 RTINGS 延迟表 ----
        (string Name, string? Enumerator, int ExpectedMs)[] btBrandCases =
        [
            // Sony
            ("Headphones (WH-1000XM5 Stereo)", "BTHENUM", 250),
            ("Headphones (WH-1000XM6 Stereo)", "BTHENUM", 250),
            ("Headphones (WH-1000XM4 Stereo)", "BTHENUM", 240),
            ("Headphones (WH-1000XM3 Stereo)", "BTHENUM", 240),
            ("Headphones (WF-1000XM5 Stereo)", "BTHENUM", 235),
            ("Headphones (WF-1000XM4 Stereo)", "BTHENUM", 235),
            ("Headphones (LinkBuds S)", "BTHENUM", 220),
            ("Headphones (ULT WEAR)", "BTHENUM", 220),
            ("Headphones (WH-CH720N)", "BTHENUM", 220),
            ("Headphones (Sony MDR-XB950BT)", "BTHENUM", 220),
            // Bose
            ("Headphones (Bose QuietComfort Ultra)", "BTHENUM", 290),
            ("Headphones (QC Ultra Headphones)", "BTHENUM", 290),
            ("Headphones (Bose QuietComfort 45)", "BTHENUM", 183),
            ("Headphones (Bose QC35 II)", "BTHENUM", 183),
            ("Headphones (Bose NC 700)", "BTHENUM", 183),
            ("Headphones (Bose 700)", "BTHENUM", 183),
            // Samsung Galaxy Buds
            ("Headphones (Galaxy Buds2 Pro Stereo)", "BTHENUM", 361),
            ("Headphones (Galaxy Buds 2 Pro)", "BTHENUM", 361),
            ("Headphones (Galaxy Buds3 Pro Stereo)", "BTHENUM", 273),
            ("Headphones (Galaxy Buds 3)", "BTHENUM", 273),
            ("Headphones (Galaxy Buds FE)", "BTHENUM", 335),
            ("Headphones (Galaxy Buds Live)", "BTHENUM", 335),
            ("Headphones (Galaxy Buds+)", "BTHENUM", 335),
            // Sennheiser
            ("Headphones (MOMENTUM 4 Stereo)", "BTHENUM", 271),
            ("Headphones (Momentum True Wireless 4)", "BTHENUM", 271),
            ("Headphones (MTW3)", "BTHENUM", 271),
            ("Headphones (ACCENTUM Plus)", "BTHENUM", 271),
            ("Headphones (Sennheiser HD 450BT)", "BTHENUM", 240),
            // Anker Soundcore
            ("Headphones (Soundcore Space Q45)", "BTHENUM", 230),
            ("Headphones (Liberty 4 NC)", "BTHENUM", 230),
            ("Headphones (Life Q30)", "BTHENUM", 230),
            // Huawei
            ("耳机 (HUAWEI FreeBuds SE 3)", "BTHENUM", 210),
            ("耳机 (HUAWEI FreeClip)", "BTHENUM", 210),
            // 200ms 主流品牌（同时验证 Redmi/Xiaomi/OnePlus Buds 3 不被 Samsung Buds 3 截胡）
            ("耳机 (Xiaomi Buds 3)", "BTHENUM", 200),
            ("耳机 (Redmi Buds 3 Pro)", "BTHENUM", 200),
            ("耳机 (OPPO Enco X3)", "BTHENUM", 200),
            ("Headphones (OnePlus Buds 3)", "BTHENUM", 200),
            ("Headphones (Nothing Ear (a))", "BTHENUM", 200),
            ("Headphones (Marshall Major V)", "BTHENUM", 200),
            ("Headphones (JBL Tour Pro 3)", "BTHENUM", 200),
            ("Headphones (Beoplay HX)", "BTHENUM", 200),
            ("Headphones (Edifier W820NB)", "BTHENUM", 200),
            ("Headphones (Shokz OpenRun Pro 2)", "BTHENUM", 200),
            ("Headphones (Bowers & Wilkins Px7 S2e)", "BTHENUM", 200),
            ("Headphones (PX8)", "BTHENUM", 200),
            ("Headphones (Audio-Technica ATH-M50xBT2)", "BTHENUM", 200),
            // 纯名称无枚举器回退测试（知名蓝牙型号）
            ("WH-1000XM5", null, 250),
            ("QuietComfort Ultra", null, 290),
            ("HUAWEI FreeBuds Pro 3", null, 210),
            ("OnePlus Buds 3", null, 200),
        ];

        var brandMismatches = new List<string>();
        foreach (var (name, enumerator, expectedMs) in btBrandCases)
        {
            var p = AudioLatencyProfiles.Resolve(name, FormFactor.Headphones, enumerator);
            if (p.LatencyMs != expectedMs || p.Transport != AudioTransportKind.BluetoothA2dp || !p.IsMatchedByModel)
                brandMismatches.Add($"{name}=>{p} (expect {expectedMs}ms)");
        }
        Check($"Sony/Bose/Samsung/Sennheiser/Soundcore/Huawei/Xiaomi/OPPO/Marshall/JBL/B&O 等 {btBrandCases.Length} 款蓝牙型号全部命中",
            brandMismatches.Count == 0,
            string.Join("; ", brandMismatches));

        // ---- 7. 蓝牙音箱与通用蓝牙 A2DP 兜底 ----
        var btSpeaker = AudioLatencyProfiles.Resolve("扬声器 (Beosound Explore)", FormFactor.Speakers, "BTHENUM");
        var genericBt = AudioLatencyProfiles.Resolve("Headphones (Workspace Audio BT)", FormFactor.Headphones, "BTHENUM");
        var uuidOnlyBt = AudioLatencyProfiles.Resolve(
            "Headphones (Custom Earbuds)",
            FormFactor.Headphones,
            enumeratorName: null,
            deviceInstanceId: @"{1}.BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}\7&123");

        Check("蓝牙音箱（Beosound Explore）与通用蓝牙 A2DP 兜底均为 200ms 且非 Soundcore 不误匹配",
            btSpeaker.LatencyMs == 200 && btSpeaker.Transport == AudioTransportKind.BluetoothA2dp
            && genericBt.LatencyMs == AudioLatencyProfiles.GenericBluetoothA2dpMs
            && genericBt.Transport == AudioTransportKind.BluetoothA2dp
            && !genericBt.IsMatchedByModel
            && uuidOnlyBt.LatencyMs == 200 && uuidOnlyBt.Transport == AudioTransportKind.BluetoothA2dp,
            $"btSpk={btSpeaker}, gen={genericBt}, uuid={uuidOnlyBt}");

        // ---- 8. Bluetooth Hands-Free HFP (320ms) 最高优先级 ----
        var hfWithApplePid = AudioLatencyProfiles.Resolve(
            "头戴式耳机 (MirukuのAirPods Hands-Free AG Audio)",
            FormFactor.Headset,
            enumeratorName: "BTHHFENUM",
            deviceInstanceId: @"{1}.BTHHFENUM\BthHFPAudio\8&123_VID&0001004C_PID&2013");
        var hfZh = AudioLatencyProfiles.Resolve("耳机 (免提)", FormFactor.Headset, "BTHENUM");
        var hfLinkType = AudioLatencyProfiles.Resolve(
            "Headset (Unknown)", FormFactor.Headset, null, @"{1}.BTHENUM\Dev_LINKTYPE_03\1");
        var hfUuid111E = AudioLatencyProfiles.Resolve(
            "Headset (Unknown)", FormFactor.Headset, null, @"{1}.BTHENUM\{0000111E-0000-1000-8000-00805F9B34FB}\1");
        var hfUuid1108 = AudioLatencyProfiles.Resolve(
            "Headset (Unknown)", FormFactor.Headset, null, @"{1}.BTHENUM\{00001108-0000-1000-8000-00805F9B34FB}\1");

        Check("Bluetooth Hands-Free (名称/BTHHFENUM/LINKTYPE_03/0000111E/00001108) 均判 320ms 且优先于 Apple PID",
            hfWithApplePid.LatencyMs == 320 && hfWithApplePid.Transport == AudioTransportKind.BluetoothHandsFree
            && hfZh.LatencyMs == 320 && hfZh.Transport == AudioTransportKind.BluetoothHandsFree
            && hfLinkType.LatencyMs == 320 && hfLinkType.Transport == AudioTransportKind.BluetoothHandsFree
            && hfUuid111E.LatencyMs == 320 && hfUuid111E.Transport == AudioTransportKind.BluetoothHandsFree
            && hfUuid1108.LatencyMs == 320 && hfUuid1108.Transport == AudioTransportKind.BluetoothHandsFree,
            $"apHf={hfWithApplePid}, zh={hfZh}, lt={hfLinkType}, u111E={hfUuid111E}, u1108={hfUuid1108}");

        // ---- 9. 有线 3.5mm、内置扬声器与 USB 有线 DAC/耳麦严格归零（杜绝 200ms 误判）----
        var wired35 = AudioLatencyProfiles.Resolve(
            "耳机（3.5mm 接头） (Surface High Definition Audio)", FormFactor.Headphones, "INTELAUDIO", @"INTELAUDIO\FUNC_01");
        var builtInSpeaker = AudioLatencyProfiles.Resolve(
            "Surface Omnisonic 扬声器 (Surface High Definition Audio)", FormFactor.Speakers, "INTELAUDIO", @"INTELAUDIO\FUNC_01");
        var realtekSpk = AudioLatencyProfiles.Resolve(
            "Speakers (Realtek(R) Audio)", FormFactor.Speakers, "HDAUDIO");
        var usbDac = AudioLatencyProfiles.Resolve(
            "Headphones (FiiO K7 USB DAC)", FormFactor.Headphones, "USB", @"USB\VID_2972&PID_0055\1");
        var usbHeadset = AudioLatencyProfiles.Resolve(
            "Headset (USB Audio Device)", FormFactor.Headset, "USB");
        var wiredSonyXm5 = AudioLatencyProfiles.Resolve(
            "Headphones (WH-1000XM5)", FormFactor.Headphones, "INTELAUDIO");
        var pureNameWired35 = AudioLatencyProfiles.Resolve(
            "AirPods Max (3.5mm)", FormFactor.Headphones);
        var pureNameGenericHp = AudioLatencyProfiles.Resolve(
            "Headphones", FormFactor.Headphones);

        Check("有线 3.5mm / 内置扬声器 / USB 有线 DAC / 有线 WH-1000XM5 / 未知耳机均严格 0ms (WiredOrBuiltIn)",
            wired35.LatencyMs == 0 && wired35.Transport == AudioTransportKind.WiredOrBuiltIn
            && builtInSpeaker.LatencyMs == 0 && builtInSpeaker.Transport == AudioTransportKind.WiredOrBuiltIn
            && realtekSpk.LatencyMs == 0 && realtekSpk.Transport == AudioTransportKind.WiredOrBuiltIn
            && usbDac.LatencyMs == 0 && usbDac.Transport == AudioTransportKind.WiredOrBuiltIn
            && usbHeadset.LatencyMs == 0 && usbHeadset.Transport == AudioTransportKind.WiredOrBuiltIn
            && wiredSonyXm5.LatencyMs == 0 && wiredSonyXm5.Transport == AudioTransportKind.WiredOrBuiltIn
            && pureNameWired35.LatencyMs == 0 && pureNameWired35.Transport == AudioTransportKind.WiredOrBuiltIn
            && pureNameGenericHp.LatencyMs == 0 && pureNameGenericHp.Transport == AudioTransportKind.WiredOrBuiltIn,
            $"35={wired35}, spk={builtInSpeaker}, rt={realtekSpk}, dac={usbDac}, usb={usbHeadset}, xm5={wiredSonyXm5}, apm35={pureNameWired35}, genHp={pureNameGenericHp}");

        // ---- 10. 2.4GHz 低延迟 USB 无线游戏耳麦 (25ms) ----
        (string Name, string? Enumerator)[] gaming24Cases =
        [
            ("Headset (Logitech G Pro X Wireless LIGHTSPEED)", "USB"),
            ("Headset (Razer BlackShark V2 Pro HyperSpeed)", "USB"),
            ("Headset (SteelSeries Arctis Nova 7)", "USB"),
            ("Headset (HyperX Cloud Alpha Wireless)", "USB"),
            ("Headset (Logitech G733 Gaming Headset)", "USB"),
            ("Headset (Corsair HS80 RGB Wireless)", "USB"),
            ("Headset (Sony INZONE H9 - Game)", "USB"),
            ("Headset (PULSE Elite Wireless Headset)", "USB"),
            ("Headset (2.4G Wireless Dongle)", "USB"),
            ("Logitech G733", null),
        ];
        var gamingMismatches = new List<string>();
        foreach (var (name, enumerator) in gaming24Cases)
        {
            var p = AudioLatencyProfiles.Resolve(name, FormFactor.Headset, enumerator);
            if (p.LatencyMs != AudioLatencyProfiles.Wireless24GhzMs || p.Transport != AudioTransportKind.Wireless24Ghz)
                gamingMismatches.Add($"{name}=>{p}");
        }
        // 同一款 Sony INZONE H9 切到蓝牙模式（BTHENUM）时应走蓝牙 Sony 220ms 而非 25ms
        var inzoneOverBt = AudioLatencyProfiles.Resolve("Headphones (Sony INZONE H9)", FormFactor.Headphones, "BTHENUM");

        Check("2.4GHz 低延迟游戏耳麦均判 25ms (Wireless24Ghz)，同款走蓝牙时切回 BluetoothA2dp",
            gamingMismatches.Count == 0
            && inzoneOverBt.LatencyMs == 220 && inzoneOverBt.Transport == AudioTransportKind.BluetoothA2dp,
            $"mismatches=[{string.Join("; ", gamingMismatches)}], inzoneBt={inzoneOverBt}");

        // ---- 11. 有线主动 DSP 特例（AirPods Max USB / Beats Studio Pro & Solo 4 / QC Ultra / MOMENTUM 4 USB）----
        var apMaxUsb = AudioLatencyProfiles.Resolve("Headphones (AirPods Max (USB-C))", FormFactor.Headphones, "USB");
        var apMaxUsbNameOnly = AudioLatencyProfiles.Resolve("Headphones (AirPods Max USB)", FormFactor.Headphones);
        var apMaxAnalog = AudioLatencyProfiles.Resolve("Headphones (AirPods Max)", FormFactor.Headphones, "INTELAUDIO");
        var beatsStudioProWired = AudioLatencyProfiles.Resolve("Headphones (Beats Studio Pro)", FormFactor.Headphones, "USB");
        var beatsSolo4Wired = AudioLatencyProfiles.Resolve("Headphones (Beats Solo 4)", FormFactor.Headphones, "INTELAUDIO");
        var qcUltraWired = AudioLatencyProfiles.Resolve("Headphones (Bose QuietComfort Ultra)", FormFactor.Headphones, "INTELAUDIO");
        var momentum4Usb = AudioLatencyProfiles.Resolve("Headphones (Sennheiser MOMENTUM 4)", FormFactor.Headphones, "USB");
        var momentum4Analog = AudioLatencyProfiles.Resolve("Headphones (Sennheiser MOMENTUM 4)", FormFactor.Headphones, "INTELAUDIO");

        Check("有线主动 DSP 特例精确生效（AirPods Max USB=17ms/模拟=0ms, Beats=25ms, QC Ultra=35ms, MOMENTUM 4 USB=40ms/3.5mm=0ms）",
            apMaxUsb.LatencyMs == 17 && apMaxUsb.Transport == AudioTransportKind.WiredOrBuiltIn && apMaxUsb.IsMatchedByModel
            && apMaxUsbNameOnly.LatencyMs == 17 && apMaxUsbNameOnly.Transport == AudioTransportKind.WiredOrBuiltIn
            && apMaxAnalog.LatencyMs == 0 && apMaxAnalog.Transport == AudioTransportKind.WiredOrBuiltIn
            && beatsStudioProWired.LatencyMs == 25 && beatsStudioProWired.Transport == AudioTransportKind.WiredOrBuiltIn
            && beatsSolo4Wired.LatencyMs == 25 && beatsSolo4Wired.Transport == AudioTransportKind.WiredOrBuiltIn
            && qcUltraWired.LatencyMs == 35 && qcUltraWired.Transport == AudioTransportKind.WiredOrBuiltIn
            && momentum4Usb.LatencyMs == 40 && momentum4Usb.Transport == AudioTransportKind.WiredOrBuiltIn
            && momentum4Analog.LatencyMs == 0 && momentum4Analog.Transport == AudioTransportKind.WiredOrBuiltIn,
            $"apUsb={apMaxUsb}, apUsbName={apMaxUsbNameOnly}, apAnalog={apMaxAnalog}, bsp={beatsStudioProWired}, bs4={beatsSolo4Wired}, qc={qcUltraWired}, m4Usb={momentum4Usb}, m4Ana={momentum4Analog}");

        // ---- 12. AudioDeviceService.SelectOutputState 集成与防串型号校验 ----
        var epSpk = new Endpoint("ep-spk", "Surface Omnisonic 扬声器", FormFactor.Speakers, "INTELAUDIO", @"INTELAUDIO\FUNC_01");
        var epAirPods = new Endpoint("ep-ap", "耳机 (MirukuのAirPods)", FormFactor.Headphones, "BTHENUM", realAirPods3InstanceId);
        var epFreeBuds = new Endpoint("ep-fb", "耳机 (HUAWEI FreeBuds SE 3)", FormFactor.Headphones, "BTHENUM", @"{1}.BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}\1");
        var epRenamedPod = new Endpoint("ep-ren", "耳机 (SilverPod Stereo)", FormFactor.Headphones, "BTHENUM");

        var stAirPods = AudioDeviceService.SelectOutputState([epSpk, epAirPods], epAirPods.Id);
        var stSpeakerWithApConnected = AudioDeviceService.SelectOutputState(
            [epSpk, epAirPods], epSpk.Id, knownAirPodsName: "MirukuのAirPods", knownAirPodsModelName: "AirPods (3rd Gen)");
        var stFreeBudsWithApConnected = AudioDeviceService.SelectOutputState(
            [epSpk, epAirPods, epFreeBuds], epFreeBuds.Id, knownAirPodsName: "MirukuのAirPods", knownAirPodsModelName: "AirPods (3rd Gen)");
        var stRenamedWithKnownModel = AudioDeviceService.SelectOutputState(
            [epSpk, epRenamedPod], epRenamedPod.Id, knownAirPodsName: "SilverPod", knownAirPodsModelName: "AirPods Pro 2");
        var stSingle = AudioDeviceService.SelectOutputState([epAirPods], epAirPods.Id);

        Check("SelectOutputState 正确填充 OutputLatencyMs/LatencyProfileLabel/Transport 且不向其他耳机/扬声器串型号",
            stAirPods.OutputLatencyMs == 184 && stAirPods.LatencyProfileLabel == "AirPods (3rd Gen)" && stAirPods.Transport == AudioTransportKind.BluetoothA2dp
            && stSpeakerWithApConnected.OutputLatencyMs == 0 && stSpeakerWithApConnected.Transport == AudioTransportKind.WiredOrBuiltIn
            && stFreeBudsWithApConnected.OutputLatencyMs == 210 && stFreeBudsWithApConnected.LatencyProfileLabel == "Huawei FreeBuds"
            && stRenamedWithKnownModel.OutputLatencyMs == 160 && stRenamedWithKnownModel.LatencyProfileLabel == "AirPods Pro 2"
            && stSingle.OutputLatencyMs == 184 && !stSingle.CanSwitch,
            $"ap={stAirPods} | spk={stSpeakerWithApConnected} | fb={stFreeBudsWithApConnected} | ren={stRenamedWithKnownModel} | single={stSingle}");

        // ---- 13. 实机只读 CoreAudio 枚举属性校验（不修改默认设备，不打印敏感设备名称/MAC）----
        bool liveOk = false;
        string liveDetail = "";
        try
        {
            var (endpoints, defaultBefore) = AudioDeviceService.EnumerateActiveRenderEndpoints();
            var (_, defaultAfter) = AudioDeviceService.EnumerateActiveRenderEndpoints();
            bool unchangedDefault = string.Equals(defaultBefore, defaultAfter, StringComparison.OrdinalIgnoreCase);

            bool anyMetadataPopulated = endpoints.Count == 0;
            bool allResolvedValid = true;
            for (int i = 0; i < endpoints.Count; i++)
            {
                var ep = endpoints[i];
                if (!string.IsNullOrWhiteSpace(ep.EnumeratorName) || !string.IsNullOrWhiteSpace(ep.DeviceInstanceId))
                    anyMetadataPopulated = true;

                var profile = AudioLatencyProfiles.Resolve(ep.FriendlyName, ep.FormFactor, ep.EnumeratorName, ep.DeviceInstanceId);
                if (profile.LatencyMs < 0 || string.IsNullOrWhiteSpace(profile.ProfileLabel))
                    allResolvedValid = false;

                string vidPidText = AudioLatencyProfiles.TryExtractBluetoothVidPid(ep.DeviceInstanceId, out ushort lv, out ushort lp)
                    ? $"0x{lv:X4}/0x{lp:X4}"
                    : "none";
                string enumText = string.IsNullOrWhiteSpace(ep.EnumeratorName) ? "(empty)" : ep.EnumeratorName;
                Console.WriteLine(
                    $"    [Live #{i}] form={ep.FormFactor}, enum={enumText}, vidPid={vidPidText}, " +
                    $"profile={profile.ProfileLabel}, transport={profile.Transport}, latency={profile.LatencyMs}ms, matchedByModel={profile.IsMatchedByModel}");
            }

            liveOk = unchangedDefault && anyMetadataPopulated && allResolvedValid;
            liveDetail = $"count={endpoints.Count}, defaultUnchanged={unchangedDefault}, anyMeta={anyMetadataPopulated}, valid={allResolvedValid}";
        }
        catch (Exception ex)
        {
            liveDetail = $"{ex.GetType().Name}: {ex.Message}";
        }

        Check("实机只读 CoreAudio 成功填充 EnumeratorName/DeviceInstanceId 并无崩溃解析延迟配置",
            liveOk,
            liveDetail);

        // ---- 14. TL-04：偶数样本真中位数平均、冷启动预热期拒臂、QPC 首帧时刻回溯与 Stop 重置 ----
        {
            const int ncmBase = MediaSessionProvider.NeteasePipelineLeadMs; // 275
            var cal = new PipelineLatencyCalibrator();
            long t = 10_000;
            void FeedSample(int observedLeadMs, string? deviceId = null, string? app = "cloudmusic.exe")
            {
                if (deviceId is not null) cal.SetOutputDevice(deviceId);
                cal.ObservePlayback(app, false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, t, t - 2000, true, 1000);
                t += 600;
                cal.ObservePlayback(app, true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, t, t - 600, true, 1000);
                cal.ObserveAudioOnset(t + observedLeadMs, app, out _, out _);
                t += 1000;
            }

            // [200, 210] -> median 205, delta = -70 (非旧上限中位数 -65)
            FeedSample(200, "dev-A");
            FeedSample(210, "dev-A");
            var d2 = cal.GetCalibrationDeltaMs("cloudmusic.exe", ncmBase);
            // [200, 210, 205, 500] -> sorted [200,205,210,500] -> median 207, delta = -68
            FeedSample(205, "dev-A");
            FeedSample(500, "dev-A");
            var d4 = cal.GetCalibrationDeltaMs("cloudmusic.exe", ncmBase);

            // [200, 450] -> median 325, delta = +50 (旧实现会取 450 被钳为 +150)
            var calSkew = new PipelineLatencyCalibrator();
            long ts = 10_000;
            foreach (var obs in new[] { 200, 450 })
            {
                calSkew.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, ts, ts - 2000, true, 1000);
                ts += 600;
                calSkew.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, ts, ts - 600, true, 1000);
                calSkew.ObserveAudioOnset(ts + obs, "cloudmusic.exe", out _, out _);
                ts += 1000;
            }
            var dSkew = calSkew.GetCalibrationDeltaMs("cloudmusic.exe", ncmBase);

            // 冷启动预热门控：audioCaptureReady=false 或 captureStartedTickMs < 450ms 不得武装
            var calCold = new PipelineLatencyCalibrator();
            calCold.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, 10_000, 0, audioCaptureReady: false, captureStartedTickMs: 0);
            calCold.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, 10_600, 0, audioCaptureReady: false, captureStartedTickMs: 0);
            var coldNotReadyBlocked = !calCold.HasPendingResume;

            calCold.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, 12_000, 0, audioCaptureReady: true, captureStartedTickMs: 11_900);
            calCold.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, 12_500, 0, audioCaptureReady: true, captureStartedTickMs: 12_300);
            var coldWarmupBlocked = !calCold.HasPendingResume;

            calCold.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, 14_000, 0, audioCaptureReady: true, captureStartedTickMs: 12_300);
            calCold.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(240), ncmBase, 14_600, 0, audioCaptureReady: true, captureStartedTickMs: 12_300);
            var warmedArmsOk = calCold.HasPendingResume;

            // QPC 首帧回溯：45ms 前的 qpcPosition100Ns 应将 onsetTick 回推 45ms；越界/0 回退 nowTick
            const long qpcFreq = 10_000_000; // 1 tick = 100ns
            const long qpcNow = 50_000_000;  // 5.000s
            var qpcShifted = AudioPulse.ComputeOnsetTickMs(10_000, (ulong)(qpcNow - 450_000), qpcNow, qpcFreq);
            var qpcFallbackZero = AudioPulse.ComputeOnsetTickMs(10_000, 0, qpcNow, qpcFreq);
            var qpcFallbackOutOfRange = AudioPulse.ComputeOnsetTickMs(10_000, (ulong)(qpcNow - 4_000_000), qpcNow, qpcFreq);

            using var pulseReset = new AudioPulse();
            pulseReset.ProcessFloatSamplesForTest([0.5f, -0.5f, 0.5f, -0.5f]);
            var hadSignalBeforeStop = pulseReset.LastSignalTickMs > 0;
            pulseReset.Stop();
            var clearedAfterStop = pulseReset.LastSignalTickMs == 0 && pulseReset.CaptureReadyTickMs == 0;

            Check("TL-04 偶数样本真中位数平均、冷启动预热拒臂、QPC 首帧时刻回溯与 Stop 基线重置",
                d2 == -70 && d4 == -68 && dSkew == 50
                && coldNotReadyBlocked && coldWarmupBlocked && warmedArmsOk
                && qpcShifted == 9_955 && qpcFallbackZero == 10_000 && qpcFallbackOutOfRange == 10_000
                && hadSignalBeforeStop && clearedAfterStop,
                $"d2={d2}, d4={d4}, dSkew={dSkew}, cold=({coldNotReadyBlocked},{coldWarmupBlocked},{warmedArmsOk}), qpc=({qpcShifted},{qpcFallbackZero},{qpcFallbackOutOfRange}), stop=({hadSignalBeforeStop},{clearedAfterStop})");
        }

        // ---- 15. TL-05 & TL-11a & SEAM-03a：设备隔离桶、跨播放器过滤、非播放器系统提示音拒采、Stop 后防泄漏与 NetEase 统一判定 ----
        {
            const int ncmBase = MediaSessionProvider.NeteasePipelineLeadMs;
            var cal = new PipelineLatencyCalibrator();
            cal.SetOutputDevice("dev-speaker");
            for (int i = 0; i < 2; i++)
            {
                long b = 10_000 + i * 2_000;
                cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), ncmBase, b, b - 1000, true, 1000);
                cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), ncmBase, b + 600, b, true, 1000);
                cal.ObserveAudioOnset(b + 805, "cloudmusic.exe", out _, out _);
            }
            var deltaSpk = cal.GetCalibrationDeltaMs("cloudmusic.exe", ncmBase);

            // 切设备：新设备桶归零且旧设备待采样臂失效；切回旧设备可还原
            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), ncmBase, 20_000, 19_000, true, 1000);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), ncmBase, 20_600, 20_000, true, 1000);
            var armedBeforeSwitch = cal.HasPendingResume;
            cal.SetOutputDevice("dev-bt");
            var clearedOnSwitch = !cal.HasPendingResume && cal.GetCalibrationDeltaMs("cloudmusic.exe", ncmBase) == 0;
            cal.SetOutputDevice("dev-speaker");
            var restoredSpk = cal.GetCalibrationDeltaMs("cloudmusic.exe", ncmBase) == deltaSpk;
            cal.OnAudioOutputChanged(null);
            var anonEpochIsolated = cal.GetCalibrationDeltaMs("cloudmusic.exe", ncmBase) == 0;

            // 跨播放器过滤：为 cloudmusic 武装的待采样臂，被 Spotify 上报 onset 时拒绝并清理
            cal.SetOutputDevice("dev-filter");
            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), ncmBase, 30_000, 29_000, true, 1000);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), ncmBase, 30_600, 30_000, true, 1000);
            var crossRejected = !cal.ObserveAudioOnset(30_800, "Spotify.exe", out _, out _) && !cal.HasPendingResume;

            // SEAM-03a：SourcePipelineLeadMs 与 NormalizePlayerKey 对齐 LyricsService.IsNetEaseSource
            var seam3aOk = MediaSessionProvider.SourcePipelineLeadMs("NetEaseMusic.exe", null) == ncmBase
                && MediaSessionProvider.SourcePipelineLeadMs("custom.exe", "NCM-12345") == ncmBase
                && PipelineLatencyCalibrator.NormalizePlayerKey("NetEaseMusic.exe", null) == "cloudmusic"
                && PipelineLatencyCalibrator.NormalizePlayerKey("custom.exe", "NCM-12345") == "cloudmusic";

            // MediaSessionProvider 集成：非播放器提示音（PlayerAudioActiveProbe=false）拒采；有声采信；停止归零并派发事件；Stop 后 BindAudioPulse 不泄漏
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"shima-tl05-{Guid.NewGuid():N}");
            long clk = 10_000;
            var provider = new MediaSessionProvider(new RecentMediaStore(tmp), null, () => clk, () => clk);
            bool providerCalOk;
            try
            {
                var calEvents = new List<int>();
                provider.PipelineCalibrationChanged += d => calEvents.Add(d);
                provider.AudioPulseStateProbeForTest = () => (true, 1_000, clk - 1_000, "dev-test");
                bool playerAudible = false;
                provider.PlayerAudioActiveProbeForTest = (_, _) => playerAudible;

                provider.SetSyntheticTrackForTest("cloudmusic.exe", "CalTrack", "Artist", trackDuration: TimeSpan.FromSeconds(240));
                // 第一次：系统提示音触发 onset，但播放器自身无声 -> 必须拒采
                provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                clk += 600;
                provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                provider.HandleAudioOnset(clk + 120);

                // 接下来两次真实播放器发声 (205ms, 205ms -> delta = -70)
                playerAudible = true;
                for (int i = 0; i < 2; i++)
                {
                    clk += 1_000;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    clk += 600;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    provider.HandleAudioOnset(clk + 205);
                }
                var calibratedDelta = provider.CurrentPipelineCalibrationDeltaMs;

                // 停止播放 -> 校准值归零并触发 PipelineCalibrationChanged(0)
                clk += 500;
                provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped);
                var resetOnStop = provider.CurrentPipelineCalibrationDeltaMs == 0
                    && calEvents.Contains(-70)
                    && calEvents[^1] == 0;

                // TL-11a：Stop 后再调用 BindAudioPulse 不挂接事件、不抛异常
                provider.Stop();
                using var latePulse = new AudioPulse();
                provider.BindAudioPulse(latePulse);
                providerCalOk = calibratedDelta == -70 && resetOnStop;
            }
            finally
            {
                provider.Stop();
                try { if (System.IO.Directory.Exists(tmp)) System.IO.Directory.Delete(tmp, true); } catch { }
            }

            Check("TL-05/TL-11a/SEAM-03a 设备桶隔离、跨播放器过滤、系统提示音拒采、停止归零事件与 NetEase 统一识别",
                deltaSpk == -70 && armedBeforeSwitch && clearedOnSwitch && restoredSpk && anonEpochIsolated
                && crossRejected && seam3aOk && providerCalOk,
                $"spk={deltaSpk}, sw=({armedBeforeSwitch},{clearedOnSwitch},{restoredSpk},{anonEpochIsolated}), cross={crossRejected}, seam3a={seam3aOk}, prov={providerCalOk}");
        }

        // ---- 16. TL-05 运行期切输出设备与滞后 AudioPulse 防回退回归 ----
        {
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"shima-tl05-lag-{Guid.NewGuid():N}");
            long clk = 10_000;
            var provider = new MediaSessionProvider(new RecentMediaStore(tmp), null, () => clk, () => clk);
            try
            {
                bool pulseAvailable = true;
                string? pulseDeviceId = "dev-speaker";
                provider.AudioPulseStateProbeForTest = () => (pulseAvailable, 1_000, clk - 1_000, pulseDeviceId);
                provider.PlayerAudioActiveProbeForTest = (_, _) => true;
                provider.SetAudioOutputDeviceId("dev-speaker");
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "SwitchTrack", "Artist", trackDuration: TimeSpan.FromSeconds(240));

                // 1) 在 dev-speaker 上完成 2 次实测自校准 (205ms -> delta = -70)
                for (int i = 0; i < 2; i++)
                {
                    clk += 1_000;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    clk += 600;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    provider.HandleAudioOnset(clk + 205);
                }
                var spkLearned = provider.CurrentPipelineCalibrationDeltaMs == -70;

                // 2) 运行期切到 dev-bt，此时 AudioPulse 仍滞后停留在旧设备 dev-speaker
                provider.NotifyAudioOutputChanged("dev-bt");
                var immediateBtZero = provider.CurrentPipelineCalibrationDeltaMs == 0;

                // 3) 滞后期间继续发布状态并触发旧设备首帧出声 -> 绝不回退到 dev-speaker 桶，也不误采进 dev-bt
                for (int i = 0; i < 2; i++)
                {
                    clk += 1_000;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    clk += 600;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    provider.HandleAudioOnset(clk + 180);
                }
                var noRevertWhileLagging = provider.CurrentPipelineCalibrationDeltaMs == 0;

                // 4) AudioPulse 重连切到 dev-bt 后恢复正常采信 (235ms -> delta = -40)
                pulseDeviceId = "dev-bt";
                for (int i = 0; i < 2; i++)
                {
                    clk += 1_000;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    clk += 600;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    provider.HandleAudioOnset(clk + 235);
                }
                var btLearned = provider.CurrentPipelineCalibrationDeltaMs == -40;

                // 5) AudioPulse 停止/挂起时切回 dev-speaker -> 立即按权威设备 ID 恢复 -70ms 桶（不落入匿名桶）
                pulseAvailable = false;
                pulseDeviceId = null;
                provider.NotifyAudioOutputChanged("dev-speaker");
                var restoredWhilePulseStopped = provider.CurrentPipelineCalibrationDeltaMs == -70;

                Check("TL-05 运行期 NotifyAudioOutputChanged(id) 切桶、阻止滞后 AudioPulse 回退旧桶且停采时可恢复已学设备桶",
                    spkLearned && immediateBtZero && noRevertWhileLagging && btLearned && restoredWhilePulseStopped,
                    $"spk={spkLearned}, bt0={immediateBtZero}, noRev={noRevertWhileLagging}, bt={btLearned}, restore={restoredWhilePulseStopped}, cur={provider.CurrentPipelineCalibrationDeltaMs}");
            }
            finally
            {
                provider.Stop();
                try { if (System.IO.Directory.Exists(tmp)) System.IO.Directory.Delete(tmp, true); } catch { }
            }
        }

        // ---- 17. 防卡顿/休眠污染 WASAPI 管道自校准（AudioPulse.IsCaptureLoopStutter + PipelineLatencyCalibrator + MediaSessionProvider）----
        {
            const int ncmBase = MediaSessionProvider.NeteasePipelineLeadMs;

            // (a) AudioPulse 采集循环调度超期判定
            var normalNotStutter = !AudioPulse.IsCaptureLoopStutter(10, 10)
                && !AudioPulse.IsCaptureLoopStutter(80, 80)
                && !AudioPulse.IsCaptureLoopStutter(5, 80)
                && !AudioPulse.IsCaptureLoopStutter(130, 10);
            var overshootIsStutter = AudioPulse.IsCaptureLoopStutter(131, 10)
                && AudioPulse.IsCaptureLoopStutter(250, 80);

            // (b) PipelineLatencyCalibrator：起播前 600ms 内卡顿拒臂、OS 休眠拒臂、等待首帧期间卡顿丢样且不污染既有中位数
            var cal = new PipelineLatencyCalibrator();
            cal.SetOutputDevice("dev-stutter");

            // 先学 2 次干净样本（205ms -> delta = -70ms）
            for (int i = 0; i < 2; i++)
            {
                long b = 10_000 + i * 2_000;
                cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), ncmBase, b, b - 1000, true, 1000);
                cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), ncmBase, b + 600, b, true, 1000);
                cal.ObserveAudioOnset(b + 805, "cloudmusic.exe", out _, out _);
            }
            var baselineDelta = cal.GetCalibrationDeltaMs("cloudmusic.exe", ncmBase);

            // 1) 续播前 200ms 发生卡顿 -> 拒臂
            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(240), ncmBase, 20_000, 19_000, true, 1000);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(240), ncmBase, 20_600, 20_000, true, 1000, lastStutterTickMs: 20_400);
            var preStutterBlocked = !cal.HasPendingResume;

            // 2) 续播帧检测到 OS 休眠 -> 拒臂
            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(55), TimeSpan.FromSeconds(240), ncmBase, 22_000, 21_000, true, 1000);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(55), TimeSpan.FromSeconds(240), ncmBase, 22_600, 22_000, true, 1000, osSleepMs: 1200);
            var osSleepBlocked = !cal.HasPendingResume;

            // 3) 连续 3 次在武装后至首帧出声窗口内发生卡顿（异常高延迟 480ms）-> 全部丢样，既有中位数 -70ms 丝毫不受污染
            var midStutterRejectedAll = true;
            for (int i = 0; i < 3; i++)
            {
                long b = 30_000 + i * 2_000;
                cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(60 + i * 5), TimeSpan.FromSeconds(240), ncmBase, b, b - 1000, true, 1000);
                cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(60 + i * 5), TimeSpan.FromSeconds(240), ncmBase, b + 600, b, true, 1000);
                if (cal.ObserveAudioOnset(b + 1_080, "cloudmusic.exe", out _, out _, lastStutterTickMs: b + 900))
                    midStutterRejectedAll = false;
            }
            var medianUnpolluted = cal.GetCalibrationDeltaMs("cloudmusic.exe", ncmBase) == -70;

            // (c) MediaSessionProvider 集成：通过 AudioStutterTickProbeForTest 验证卡顿丢样，随后干净续播仍能正常校准
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"shima-stutter-cal-{Guid.NewGuid():N}");
            long clk = 10_000;
            long stutterTick = 0;
            var provider = new MediaSessionProvider(new RecentMediaStore(tmp), null, () => clk, () => clk);
            bool providerGuardOk;
            try
            {
                provider.AudioPulseStateProbeForTest = () => (true, 1_000, clk - 1_000, "dev-guard");
                provider.AudioStutterTickProbeForTest = () => stutterTick;
                provider.PlayerAudioActiveProbeForTest = (_, _) => true;
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "StutterTrack", "Artist", trackDuration: TimeSpan.FromSeconds(240));

                // 2 次带卡顿的续播（若未过滤会学出 +150ms）
                for (int i = 0; i < 2; i++)
                {
                    clk += 1_000;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    clk += 600;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing, TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    stutterTick = clk + 150;
                    provider.HandleAudioOnset(clk + 450);
                }
                var stillZeroAfterStutters = provider.CurrentPipelineCalibrationDeltaMs == 0;

                // 远离卡顿窗口后的 2 次干净续播（205ms -> delta = -70ms）
                clk += 2_000;
                for (int i = 0; i < 2; i++)
                {
                    clk += 1_000;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    clk += 600;
                    provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(240), DateTime.UtcNow);
                    provider.HandleAudioOnset(clk + 205);
                }
                var cleanLearnedOk = provider.CurrentPipelineCalibrationDeltaMs == -70;
                providerGuardOk = stillZeroAfterStutters && cleanLearnedOk;
            }
            finally
            {
                provider.Stop();
                try { if (System.IO.Directory.Exists(tmp)) System.IO.Directory.Delete(tmp, true); } catch { }
            }

            Check("防卡顿/休眠自校准护栏：采集超期判定、拒臂、等待期丢样不污染中位数与 MediaSessionProvider 集成",
                normalNotStutter && overshootIsStutter && baselineDelta == -70
                && preStutterBlocked && osSleepBlocked && midStutterRejectedAll && medianUnpolluted && providerGuardOk,
                $"pulse=({normalNotStutter},{overshootIsStutter}), base={baselineDelta}, pre={preStutterBlocked}, sleep={osSleepBlocked}, mid={midStutterRejectedAll}, unpolluted={medianUnpolluted}, prov={providerGuardOk}");
        }

        // ---- 18. 单曲独立歌词偏移记忆（AppConfig 键隔离/容量/重置/导出导入 + MediaSessionProvider 叠加生效 + Loc 状态）----
        {
            // (a) 键生成与隔离：有曲目 ID 优先 id:，无 ID 回落规范化 t:title|artist
            var keyId1 = AppConfig.BuildTrackLyricOffsetKey("Rrhar'il", "Team Grimoire", "ncm:1890892652");
            var keyId2 = AppConfig.BuildTrackLyricOffsetKey("Rrhar'il", "Team Grimoire", "ncm:9999999999");
            var keyTitleArtist = AppConfig.BuildTrackLyricOffsetKey("  Night   Dancer ", " imase ", null);
            var keyTitleOnly = AppConfig.BuildTrackLyricOffsetKey("Instrumental", "", null);
            var keyEmpty = AppConfig.BuildTrackLyricOffsetKey("  ", "Artist", null);
            var keyOk = keyId1 == "id:ncm:1890892652"
                && keyId2 == "id:ncm:9999999999"
                && keyId1 != keyId2
                && keyTitleArtist == "t:night dancer|imase"
                && keyTitleOnly == "t:instrumental"
                && keyEmpty == "";

            // (b) AppConfig 增删改、范围夹紧、0 值自动删除、200 条上限、Normalize、ResetSection(Music) 与完整导入导出
            var cfg = new AppConfig();
            cfg.SetTrackLyricOffsetMs(keyId1, 1650); // clamped to +1000
            cfg.SetTrackLyricOffsetMs(keyTitleArtist, -180);
            var clampAndStoreOk = cfg.GetTrackLyricOffsetMs(keyId1) == 1000
                && cfg.GetTrackLyricOffsetMs(keyTitleArtist) == -180
                && cfg.TrackLyricOffsetCount == 2;

            cfg.SetTrackLyricOffsetMs(keyId1, 0); // 0 removes entry
            var zeroDeletesOk = cfg.GetTrackLyricOffsetMs(keyId1) == 0 && cfg.TrackLyricOffsetCount == 1;

            cfg.SetTrackLyricOffsetMs(keyId1, 140);
            var exportedJson = cfg.ExportToJson();
            var reimported = new AppConfig();
            var importOk = reimported.TryImportFromJson(exportedJson, out _)
                && reimported.GetTrackLyricOffsetMs(keyId1) == 140
                && reimported.GetTrackLyricOffsetMs(keyTitleArtist) == -180
                && reimported.TrackLyricOffsetCount == 2;

            // 上限 200 条不越界
            for (int i = 0; i < 215; i++)
                reimported.SetTrackLyricOffsetMs($"id:ncm:{10_000 + i}", 50);
            var capOk = reimported.TrackLyricOffsetCount == AppConfig.MaxTrackLyricOffsets;

            reimported.ResetSection(SettingsSection.Music);
            var resetClearsOk = reimported.TrackLyricOffsetCount == 0 && reimported.GetTrackLyricOffsetMs(keyId1) == 0;

            // (c) MediaSessionProvider 叠加生效（global + per-track）且跨 NCM-ID 不串味，切歌触发 CurrentTrackChanged
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"shima-track-off-{Guid.NewGuid():N}");
            long clk = 10_000;
            var provider = new MediaSessionProvider(new RecentMediaStore(tmp), null, () => clk, () => clk)
            {
                LyricOffsetMs = -200,
                OutputLatencyMs = 0,
                TrackLyricOffsetResolver = key => cfg.GetTrackLyricOffsetMs(key),
            };
            bool mediaAdditiveOk;
            try
            {
                IslandActivity? lastAct = null;
                int trackChangedCount = 0;
                provider.ActivityChanged += a => lastAct = a;
                provider.CurrentTrackChanged += () => trackChangedCount++;

                // 曲目 1（ncm:1890892652，单曲偏移 +140ms，叠加全局 -200ms -> 生效 -60ms）
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "Rrhar'il", "Team Grimoire", genre: "NCM-1890892652", trackDuration: TimeSpan.FromSeconds(152));
                provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(152), DateTime.UtcNow);
                var target1 = provider.GetCurrentTrackOffsetTarget();
                var posWithTrackOffset = lastAct?.TrackPosition;

                // 切到同歌名不同 ID 曲目 2（ncm:9999999999，单曲偏移 0 -> 仅全局 -200ms）
                clk += 100;
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "Rrhar'il", "Team Grimoire", genre: "NCM-9999999999", trackDuration: TimeSpan.FromSeconds(152));
                provider.PublishSyntheticStateForTest(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(152), DateTime.UtcNow);
                var target2 = provider.GetCurrentTrackOffsetTarget();
                var posWithoutTrackOffset = lastAct?.TrackPosition;

                // +140ms 单曲偏移延后歌词/听感位置 140ms，故 posWithout - posWith 应约等于 140ms
                var diffMs = (posWithoutTrackOffset - posWithTrackOffset)?.TotalMilliseconds ?? double.NaN;
                mediaAdditiveOk = target1 is { TrackKey: "id:ncm:1890892652", Title: "Rrhar'il" }
                    && target2 is { TrackKey: "id:ncm:9999999999" }
                    && trackChangedCount >= 2
                    && Math.Abs(diffMs - 140.0) <= 5.0;
            }
            finally
            {
                provider.Stop();
                try { if (System.IO.Directory.Exists(tmp)) System.IO.Directory.Delete(tmp, true); } catch { }
            }

            // (d) Loc.Settings.LyricAutoLatencyStatus 附加单曲偏移文案（EN/ZH）
            var prevLang = Loc.Current;
            bool statusLocOk;
            try
            {
                var apOut = new AudioOutputState("ap1", "AirPods Pro", true, true, null, null, false, 184, "AirPods Pro", AudioTransportKind.BluetoothA2dp);
                Loc.SetLanguage(UiLanguage.En, notify: false);
                var enStatus = Loc.Settings.LyricAutoLatencyStatus(apOut, autoLatencyEnabled: true, headphoneManualOffsetMs: -100, pipelineCalibrationDeltaMs: -20, speakerManualOffsetMs: 0, trackOffsetMs: 140);
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var zhStatus = Loc.Settings.LyricAutoLatencyStatus(apOut, autoLatencyEnabled: true, headphoneManualOffsetMs: -100, pipelineCalibrationDeltaMs: -20, speakerManualOffsetMs: 0, trackOffsetMs: 140);
                statusLocOk = enStatus.Contains("Track +140 ms", StringComparison.Ordinal)
                    && zhStatus.Contains("单曲 +140 ms", StringComparison.Ordinal);
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
            }

            Check("单曲独立歌词偏移：键隔离、夹紧/0删/上限/重置/导入导出、MediaSessionProvider 叠加生效与状态行文案",
                keyOk && clampAndStoreOk && zeroDeletesOk && importOk && capOk && resetClearsOk && mediaAdditiveOk && statusLocOk,
                $"key={keyOk}, store={clampAndStoreOk}, zeroDel={zeroDeletesOk}, imp={importOk}, cap={capOk}, reset={resetClearsOk}, media={mediaAdditiveOk}, loc={statusLocOk}");
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }
}
