using System.Globalization;
using System.Text.RegularExpressions;

namespace IslandX.Core;

/// <summary>
/// 音频输出端点的物理/协议传输类型，决定自动歌词延迟补偿的基准层级。
/// </summary>
public enum AudioTransportKind
{
    WiredOrBuiltIn,
    BluetoothA2dp,
    BluetoothHandsFree,
    Wireless24Ghz,
}

/// <summary>
/// 音频输出端点的自动延迟配置快照。
/// </summary>
public readonly record struct AudioLatencyProfile(
    int LatencyMs,
    string ProfileLabel,
    AudioTransportKind Transport,
    bool IsMatchedByModel);

/// <summary>
/// 基于 Windows CoreAudio 端点属性（枚举器、PnP 设备实例 ID、友好名称）与 RTINGS PC 实测基准的
/// 零依赖、纯函数音频输出延迟解析器。
/// </summary>
public static partial class AudioLatencyProfiles
{
    public const int GenericBluetoothA2dpMs = 200;
    public const int BluetoothHandsFreeMs = 320;
    public const int Wireless24GhzMs = 25;

    private const ushort AppleBluetoothVid = 0x004C;

    private static readonly AudioLatencyProfile WiredOrBuiltInDefault = new(
        LatencyMs: 0,
        ProfileLabel: "Wired / Built-in",
        Transport: AudioTransportKind.WiredOrBuiltIn,
        IsMatchedByModel: false);

    private static readonly AudioLatencyProfile BluetoothHandsFreeDefault = new(
        LatencyMs: BluetoothHandsFreeMs,
        ProfileLabel: "Bluetooth Hands-Free",
        Transport: AudioTransportKind.BluetoothHandsFree,
        IsMatchedByModel: false);

    private static readonly AudioLatencyProfile GenericBluetoothA2dpDefault = new(
        LatencyMs: GenericBluetoothA2dpMs,
        ProfileLabel: "Bluetooth A2DP",
        Transport: AudioTransportKind.BluetoothA2dp,
        IsMatchedByModel: false);

    // 支持 Windows BTHENUM/BTHLE 的 8 位带源前缀格式（VID&0001004C_PID&2013 / VID&0002004C_PID&2013）
    // 以及 4 位短格式（VID_004C&PID_2013 / VID&004C_PID&2013）。
    [GeneratedRegex(
        @"(?<![0-9A-Za-z])VID[&_](?:[0-9A-Fa-f]{4})?([0-9A-Fa-f]{4})[_&]PID[&_]([0-9A-Fa-f]{4})(?![0-9A-Fa-f])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BluetoothVidPidRegex();

    private readonly record struct ModelKeywordRule(
        string[] Keywords,
        int LatencyMs,
        string Label,
        bool RequireLeftBoundary = false,
        bool RequireRightBoundary = false,
        bool AllowRightDigit = false);

    // 仅包含明确的 Apple 具体型号（不包含兜底占位词 "AirPods"），供 knownAirPodsModelName 优先解析使用。
    private static readonly ModelKeywordRule[] SpecificAppleBluetoothRules =
    [
        new(["AirPods Pro 3", "AirPods Pro (3rd", "AirPods Pro 3rd"], 183, "AirPods Pro 3", RequireRightBoundary: true),
        new(["AirPods Pro 2", "AirPods Pro (2nd", "AirPods Pro 2nd"], 160, "AirPods Pro 2", RequireRightBoundary: true),
        new(["AirPods Pro"], 188, "AirPods Pro"),
        new(["AirPods Max (USB-C)", "AirPods Max USB-C", "AirPods Max (USB C)"], 189, "AirPods Max (USB-C)"),
        new(["AirPods Max"], 185, "AirPods Max"),
        new(["AirPods 4 (ANC)", "AirPods 4 ANC", "AirPods 4 with Active Noise Cancellation"], 243, "AirPods 4 (ANC)"),
        new(["AirPods 4", "AirPods (4th"], 215, "AirPods 4", RequireRightBoundary: true),
        new(["AirPods (3rd", "AirPods 3rd", "AirPods 3"], 184, "AirPods (3rd Gen)", RequireRightBoundary: true),
        new(["AirPods (2nd", "AirPods 2nd", "AirPods 2"], 176, "AirPods (2nd Gen)", RequireRightBoundary: true),
        new(["AirPods (1st", "AirPods 1st", "AirPods 1"], 180, "AirPods (1st Gen)", RequireRightBoundary: true),
        new(["Beats Fit Pro"], 173, "Beats Fit Pro"),
        new(["Beats Studio Pro"], 225, "Beats Studio Pro"),
        new(["Beats Solo 4"], 200, "Beats Solo 4", RequireRightBoundary: true),
        new(["Beats Studio Buds+", "Beats Studio Buds Plus"], 200, "Beats Studio Buds+"),
        new(["Beats Studio Buds"], 200, "Beats Studio Buds"),
        new(["Powerbeats Pro 2"], 200, "Powerbeats Pro 2", RequireRightBoundary: true),
        new(["Powerbeats Pro"], 200, "Powerbeats Pro"),
        new(["Beats Solo Buds"], 200, "Beats Solo Buds"),
    ];

    // 主流蓝牙 A2DP 型号/品牌表（严格按「具体型号优先于泛品牌」排序）。
    // 延迟基准取自 RTINGS Windows PC SBC 标准化实测。
    private static readonly ModelKeywordRule[] BluetoothModelRules =
    [
        // ---- Apple AirPods（具体代际优先于泛 AirPods）----
        new(["AirPods Pro 3", "AirPods Pro (3rd", "AirPods Pro 3rd"], 183, "AirPods Pro 3", RequireRightBoundary: true),
        new(["AirPods Pro 2", "AirPods Pro (2nd", "AirPods Pro 2nd"], 160, "AirPods Pro 2", RequireRightBoundary: true),
        new(["AirPods Pro"], 188, "AirPods Pro"),
        new(["AirPods Max (USB-C)", "AirPods Max USB-C", "AirPods Max (USB C)"], 189, "AirPods Max (USB-C)"),
        new(["AirPods Max"], 185, "AirPods Max"),
        new(["AirPods 4 (ANC)", "AirPods 4 ANC", "AirPods 4 with Active Noise Cancellation"], 243, "AirPods 4 (ANC)"),
        new(["AirPods 4", "AirPods (4th"], 215, "AirPods 4", RequireRightBoundary: true),
        new(["AirPods (3rd", "AirPods 3rd", "AirPods 3"], 184, "AirPods (3rd Gen)", RequireRightBoundary: true),
        new(["AirPods (2nd", "AirPods 2nd", "AirPods 2"], 176, "AirPods (2nd Gen)", RequireRightBoundary: true),
        new(["AirPods (1st", "AirPods 1st", "AirPods 1"], 180, "AirPods (1st Gen)", RequireRightBoundary: true),
        new(["AirPods"], 185, "AirPods"),

        // ---- Apple Beats ----
        new(["Beats Fit Pro"], 173, "Beats Fit Pro"),
        new(["Beats Studio Pro"], 225, "Beats Studio Pro"),
        new(["Beats Solo 4"], 200, "Beats Solo 4", RequireRightBoundary: true),
        new(["Beats Studio Buds+", "Beats Studio Buds Plus"], 200, "Beats Studio Buds+"),
        new(["Beats Studio Buds"], 200, "Beats Studio Buds"),
        new(["Powerbeats Pro 2"], 200, "Powerbeats Pro 2", RequireRightBoundary: true),
        new(["Powerbeats Pro"], 200, "Powerbeats Pro"),
        new(["Beats Solo Buds"], 200, "Beats Solo Buds"),
        new(["Powerbeats", "Beats Flex", "Beats Solo", "Beats Studio", "BeatsX"], 200, "Beats"),

        // ---- Sony（具体旗舰型号优先于泛 Sony）----
        new(["WH-1000XM6", "WH1000XM6"], 250, "Sony WH-1000XM6", RequireRightBoundary: true),
        new(["WH-1000XM5", "WH1000XM5"], 250, "Sony WH-1000XM5", RequireRightBoundary: true),
        new(["WH-1000XM4", "WH1000XM4"], 240, "Sony WH-1000XM4", RequireRightBoundary: true),
        new(["WH-1000XM3", "WH1000XM3"], 240, "Sony WH-1000XM3", RequireRightBoundary: true),
        new(["WF-1000XM5", "WF1000XM5"], 235, "Sony WF-1000XM5", RequireRightBoundary: true),
        new(["WF-1000XM4", "WF1000XM4"], 235, "Sony WF-1000XM4", RequireRightBoundary: true),
        new(["LinkBuds", "ULT WEAR", "WH-CH", "WF-C", "WH-XB", "WF-XB"], 220, "Sony"),
        new(["Sony"], 220, "Sony", RequireLeftBoundary: true, RequireRightBoundary: true),

        // ---- Bose（QuietComfort Ultra 优先于 QuietComfort）----
        new(["QuietComfort Ultra", "QC Ultra"], 290, "Bose QuietComfort Ultra"),
        new(["QuietComfort 45", "QC45", "QC 45"], 183, "Bose QuietComfort 45", RequireRightBoundary: true),
        new(["QuietComfort 35", "QC35", "QC 35"], 183, "Bose QuietComfort 35", RequireRightBoundary: true),
        new(["Bose NC 700", "Bose 700", "NC 700", "Noise Cancelling Headphones 700"], 183, "Bose NC 700", RequireRightBoundary: true),
        new(["QuietComfort", "Bose QC"], 183, "Bose QuietComfort"),

        // ---- Samsung Galaxy Buds（精确 Galaxy 型号优先于泛 Galaxy Buds；无品牌前缀的 Buds2/3 放在其他品牌 Buds 之后防误伤）----
        new(["Galaxy Buds2 Pro", "Galaxy Buds 2 Pro"], 361, "Galaxy Buds2 Pro"),
        new(["Galaxy Buds3 Pro", "Galaxy Buds 3 Pro"], 273, "Galaxy Buds3 Pro"),
        new(["Galaxy Buds3", "Galaxy Buds 3"], 273, "Galaxy Buds3", RequireRightBoundary: true),
        new(["Galaxy Buds"], 335, "Galaxy Buds"),

        // ---- Sennheiser（MOMENTUM 4 / MTW / ACCENTUM 优先于泛 Sennheiser）----
        new(["MOMENTUM 4"], 271, "Sennheiser MOMENTUM 4", RequireRightBoundary: true),
        new(["Momentum True Wireless"], 271, "Sennheiser Momentum TW"),
        new(["MTW"], 271, "Sennheiser Momentum TW", RequireLeftBoundary: true, RequireRightBoundary: true, AllowRightDigit: true),
        new(["ACCENTUM"], 271, "Sennheiser ACCENTUM"),
        new(["Sennheiser"], 240, "Sennheiser"),

        // ---- Anker Soundcore ----
        new(["Soundcore", "Anker Space", "Anker Liberty", "Anker Life"], 230, "Anker Soundcore"),
        new(
            [
                "Space Q", "Space One", "Space A40",
                "Liberty 4", "Liberty 3", "Liberty 2", "Liberty Air", "Liberty Neo",
                "Life Q20", "Life Q30", "Life Q35", "Life P2", "Life P3", "Life Dot", "Life Note", "Life A1", "Life A2", "Life A3",
            ],
            230,
            "Anker Soundcore",
            RequireLeftBoundary: true),

        // ---- Huawei ----
        new(["FreeBuds"], 210, "Huawei FreeBuds"),
        new(["FreeClip"], 210, "Huawei FreeClip"),

        // ---- 其他 200ms 主流蓝牙音频品牌（置于无品牌前缀的 Samsung Buds 简写之前，防止误伤 Redmi/Xiaomi/OnePlus Buds 3）----
        new(["Xiaomi Buds", "Xiaomi FlipBuds", "Mi True Wireless"], 200, "Xiaomi Buds"),
        new(["Redmi Buds", "Redmi AirDots"], 200, "Redmi Buds"),
        new(["OPPO Enco"], 200, "OPPO Enco"),
        new(["Enco"], 200, "OPPO Enco", RequireLeftBoundary: true, RequireRightBoundary: true),
        new(["OnePlus Buds"], 200, "OnePlus Buds"),
        new(["Nothing Ear", "CMF Buds"], 200, "Nothing Ear"),
        new(["Ear (a)", "Ear (2)", "Ear (1)"], 200, "Nothing Ear", RequireLeftBoundary: true),
        new(["Marshall"], 200, "Marshall", RequireLeftBoundary: true, RequireRightBoundary: true),
        new(["JBL"], 200, "JBL", RequireLeftBoundary: true, RequireRightBoundary: true),
        new(["Beoplay"], 200, "B&O Beoplay"),
        new(["Beosound"], 200, "B&O Beosound"),
        new(["Edifier", "漫步者"], 200, "Edifier"),
        new(["Shokz", "AfterShokz", "韶音"], 200, "Shokz"),
        new(["Bowers & Wilkins", "Bowers and Wilkins", "B&W PX"], 200, "Bowers & Wilkins"),
        new(["PX7", "PX8"], 200, "Bowers & Wilkins", RequireLeftBoundary: true, RequireRightBoundary: true),
        new(["Audio-Technica", "ATH-"], 200, "Audio-Technica"),

        // ---- Samsung 无品牌前缀简写（仅在排除其他品牌 Buds 后匹配）----
        new(["Buds2 Pro", "Buds 2 Pro"], 361, "Galaxy Buds2 Pro", RequireLeftBoundary: true),
        new(["Buds3 Pro", "Buds 3 Pro"], 273, "Galaxy Buds3 Pro", RequireLeftBoundary: true),
        new(["Buds3", "Buds 3"], 273, "Galaxy Buds3", RequireLeftBoundary: true, RequireRightBoundary: true),
    ];

    // 2.4GHz 低延迟 USB 无线游戏耳麦特征词（仅在非蓝牙通道下生效）。
    private static readonly ModelKeywordRule[] Wireless24GhzNamedRules =
    [
        new(["Lightspeed"], Wireless24GhzMs, "2.4GHz Wireless"),
        new(["HyperSpeed"], Wireless24GhzMs, "2.4GHz Wireless"),
        new(["Arctis Nova", "Arctis Pro Wireless"], Wireless24GhzMs, "2.4GHz Wireless"),
        new(["Slipstream"], Wireless24GhzMs, "2.4GHz Wireless"),
        new(["Cloud Alpha Wireless", "Cloud III Wireless", "Cloud 3 Wireless", "Cloud Flight"], Wireless24GhzMs, "2.4GHz Wireless"),
        new(["G Pro X Wireless", "G Pro X 2"], Wireless24GhzMs, "2.4GHz Wireless"),
        new(["G733", "G535", "G435", "HS80"], Wireless24GhzMs, "2.4GHz Wireless", RequireLeftBoundary: true, RequireRightBoundary: true),
        new(["Virtuoso", "BlackShark V2 Pro", "Barracuda", "INZONE H", "Pulse 3D", "Pulse Elite"], Wireless24GhzMs, "2.4GHz Wireless"),
    ];

    // 当驱动省略 EnumeratorName 和 DeviceInstanceId（或纯名称单测）时，
    // 仅对明确属于蓝牙耳机的名称推断为 BluetoothA2dp（绝不把未知有线耳机误判为 200ms）。
    private static readonly string[] PureNameBluetoothIndicators =
    [
        "AirPods",
        "FreeBuds",
        "FreeClip",
        "Galaxy Buds",
        "Buds2 Pro",
        "Buds 2 Pro",
        "Buds3 Pro",
        "Buds 3 Pro",
        "Buds3",
        "Buds 3",
        "WF-1000X",
        "WF1000X",
        "WH-1000X",
        "WH1000X",
        "LinkBuds",
        "ULT WEAR",
        "Beats Fit Pro",
        "Beats Studio Buds",
        "Beats Studio Pro",
        "Beats Solo 4",
        "Beats Solo Buds",
        "Powerbeats",
        "QuietComfort",
        "QC Ultra",
        "QC45",
        "QC 45",
        "QC35",
        "QC 35",
        "Bose NC 700",
        "Bose 700",
        "MOMENTUM",
        "ACCENTUM",
        "Soundcore",
        "Nothing Ear",
        "CMF Buds",
        "Xiaomi Buds",
        "Redmi Buds",
        "OPPO Enco",
        "OnePlus Buds",
        "Beoplay",
        "Beosound",
        "Shokz",
        "AfterShokz",
        "Bluetooth",
        "蓝牙",
        "藍牙",
    ];

    /// <summary>
    /// 从 Windows 设备实例 ID 中提取蓝牙 16 位厂商 ID (VID) 与产品 ID (PID)。
    /// 支持大小写无关的 <c>VID&amp;0001004C_PID&amp;2013</c>、<c>VID&amp;0002004C_PID&amp;2013</c>、<c>VID_004C&amp;PID_2013</c> 等格式。
    /// </summary>
    public static bool TryExtractBluetoothVidPid(string? deviceInstanceId, out ushort vid, out ushort pid)
    {
        vid = 0;
        pid = 0;
        if (string.IsNullOrWhiteSpace(deviceInstanceId))
            return false;

        var match = BluetoothVidPidRegex().Match(deviceInstanceId);
        if (!match.Success)
            return false;

        if (!ushort.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vid)
            || !ushort.TryParse(match.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out pid))
        {
            vid = 0;
            pid = 0;
            return false;
        }

        return true;
    }

    /// <summary>
    /// 解析音频输出端点的传输通道与自动歌词延迟补偿配置。
    /// </summary>
    public static AudioLatencyProfile Resolve(
        string? friendlyName,
        AudioDeviceService.EndpointFormFactor formFactor,
        string? enumeratorName = null,
        string? deviceInstanceId = null,
        string? knownAirPodsModelName = null)
    {
        var name = friendlyName ?? string.Empty;
        var enumerator = enumeratorName ?? string.Empty;
        var instanceId = deviceInstanceId ?? string.Empty;

        // (a) Hands-Free (HFP/HSP) 最高优先级：即使存在 Apple VID/PID，SCO 语音链路延迟仍显著高于 A2DP。
        if (IsHandsFreeEndpoint(name, enumerator, instanceId))
            return BluetoothHandsFreeDefault;

        // (b) 传输类型识别：优先依据 Windows CoreAudio 硬件属性（EnumeratorName / DeviceInstanceId）。
        bool hasTransportMetadata = !string.IsNullOrWhiteSpace(enumerator)
            || !string.IsNullOrWhiteSpace(instanceId);

        bool isBluetoothA2dp = hasTransportMetadata
            ? IsBluetoothTransportByMetadata(enumerator, instanceId)
            : IsBluetoothTransportByNameFallback(name, formFactor, knownAirPodsModelName);

        // (c) Bluetooth A2DP：按「Apple 硬件 VID/PID -> knownAirPodsModelName 精确型号 -> 主流型号关键词 -> 兜底」逐级解析。
        if (isBluetoothA2dp)
        {
            if (TryExtractBluetoothVidPid(instanceId, out ushort vid, out ushort pid)
                && vid == AppleBluetoothVid
                && TryResolveAppleBluetoothPid(pid, out var applePidProfile))
            {
                return applePidProfile;
            }

            if (!string.IsNullOrWhiteSpace(knownAirPodsModelName)
                && TryMatchRules(knownAirPodsModelName, SpecificAppleBluetoothRules, AudioTransportKind.BluetoothA2dp, out var knownModelProfile))
            {
                return knownModelProfile;
            }

            if (!string.IsNullOrWhiteSpace(name)
                && TryMatchRules(name, BluetoothModelRules, AudioTransportKind.BluetoothA2dp, out var namedBtProfile))
            {
                return namedBtProfile;
            }

            if (!string.IsNullOrWhiteSpace(knownAirPodsModelName)
                && ContainsIgnoreCase(knownAirPodsModelName, "AirPods"))
            {
                return new AudioLatencyProfile(185, "AirPods", AudioTransportKind.BluetoothA2dp, IsMatchedByModel: true);
            }

            return GenericBluetoothA2dpDefault;
        }

        // (d) 非蓝牙端点：先判 2.4GHz 低延迟无线游戏耳麦，再判有线主动 DSP 特例，其余归零。
        if (TryResolveWireless24Ghz(name, out var wireless24Profile))
            return wireless24Profile;

        if (TryResolveWiredActiveDsp(name, enumerator, instanceId, out var wiredDspProfile))
            return wiredDspProfile;

        return WiredOrBuiltInDefault;
    }

    private static bool TryResolveAppleBluetoothPid(ushort pid, out AudioLatencyProfile profile)
    {
        (int latencyMs, string label)? matched = pid switch
        {
            0x2002 => (180, "AirPods (1st Gen)"),
            0x200F => (176, "AirPods (2nd Gen)"),
            0x2013 => (184, "AirPods (3rd Gen)"),
            0x2019 => (215, "AirPods 4"),
            0x201B => (243, "AirPods 4 (ANC)"),
            0x200E => (188, "AirPods Pro"),
            0x2014 => (160, "AirPods Pro 2"),
            0x2024 => (160, "AirPods Pro 2"),
            0x200A => (185, "AirPods Max"),
            0x201F => (189, "AirPods Max (USB-C)"),
            0x2017 => (173, "Beats Fit Pro"),
            0x200B => (200, "Powerbeats Pro"),
            0x201D => (200, "Powerbeats Pro 2"),
            0x2011 => (200, "Beats Studio Buds"),
            0x2016 => (200, "Beats Studio Buds+"),
            0x2026 => (200, "Beats Solo Buds"),
            _ => null,
        };

        if (matched is { } hit)
        {
            profile = new AudioLatencyProfile(hit.latencyMs, hit.label, AudioTransportKind.BluetoothA2dp, IsMatchedByModel: true);
            return true;
        }

        profile = default;
        return false;
    }

    private static bool IsHandsFreeEndpoint(string friendlyName, string enumeratorName, string deviceInstanceId)
    {
        if (ContainsIgnoreCase(friendlyName, "Hands-Free")
            || ContainsIgnoreCase(friendlyName, "Hands Free")
            || ContainsIgnoreCase(friendlyName, "AG Audio")
            || ContainsIgnoreCase(friendlyName, "免提"))
        {
            return true;
        }

        if (ContainsIgnoreCase(enumeratorName, "BTHHFENUM"))
            return true;

        return ContainsIgnoreCase(deviceInstanceId, "BTHHFENUM")
            || ContainsIgnoreCase(deviceInstanceId, "LINKTYPE_03")
            || ContainsIgnoreCase(deviceInstanceId, "0000111E")
            || ContainsIgnoreCase(deviceInstanceId, "00001108");
    }

    private static bool IsBluetoothTransportByMetadata(string enumeratorName, string deviceInstanceId)
    {
        if (enumeratorName.TrimStart().StartsWith("BTH", StringComparison.OrdinalIgnoreCase))
            return true;

        return ContainsIgnoreCase(deviceInstanceId, "BTHENUM")
            || ContainsIgnoreCase(deviceInstanceId, "BTHLE")
            || ContainsIgnoreCase(deviceInstanceId, "0000110B");
    }

    private static bool IsBluetoothTransportByNameFallback(
        string friendlyName,
        AudioDeviceService.EndpointFormFactor formFactor,
        string? knownAirPodsModelName)
    {
        if (HasExplicitWiredMarker(friendlyName))
            return false;

        if (IsWireless24GhzMarker(friendlyName))
            return false;

        if (!string.IsNullOrWhiteSpace(friendlyName))
        {
            for (int i = 0; i < PureNameBluetoothIndicators.Length; i++)
            {
                if (ContainsIgnoreCase(friendlyName, PureNameBluetoothIndicators[i]))
                    return true;
            }

            if (ContainsToken(friendlyName, "MTW", requireLeftBoundary: true, requireRightBoundary: true, allowRightDigit: true))
                return true;
        }

        return !string.IsNullOrWhiteSpace(knownAirPodsModelName)
            && formFactor != AudioDeviceService.EndpointFormFactor.Speakers
            && formFactor != AudioDeviceService.EndpointFormFactor.DigitalAudioDisplayDevice;
    }

    private static bool HasExplicitWiredMarker(string friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
            return false;

        return ContainsIgnoreCase(friendlyName, "3.5mm")
            || ContainsIgnoreCase(friendlyName, "3.5 mm")
            || ContainsIgnoreCase(friendlyName, "有线")
            || ContainsIgnoreCase(friendlyName, "有線")
            || ContainsIgnoreCase(friendlyName, "模拟")
            || ContainsIgnoreCase(friendlyName, "類比")
            || ContainsToken(friendlyName, "Wired", requireLeftBoundary: true, requireRightBoundary: true)
            || ContainsToken(friendlyName, "USB", requireLeftBoundary: true, requireRightBoundary: true)
            || ContainsToken(friendlyName, "Analog", requireLeftBoundary: true, requireRightBoundary: false)
            || ContainsToken(friendlyName, "AUX", requireLeftBoundary: true, requireRightBoundary: true)
            || ContainsToken(friendlyName, "SPDIF", requireLeftBoundary: true, requireRightBoundary: true)
            || ContainsToken(friendlyName, "Optical", requireLeftBoundary: true, requireRightBoundary: true)
            || ContainsToken(friendlyName, "HDMI", requireLeftBoundary: true, requireRightBoundary: true)
            || ContainsToken(friendlyName, "DisplayPort", requireLeftBoundary: true, requireRightBoundary: true);
    }

    private static bool TryResolveWireless24Ghz(string friendlyName, out AudioLatencyProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(friendlyName))
        {
            if (TryMatchRules(friendlyName, Wireless24GhzNamedRules, AudioTransportKind.Wireless24Ghz, out profile))
                return true;

            if (HasGeneric24GhzMarker(friendlyName))
            {
                profile = new AudioLatencyProfile(Wireless24GhzMs, "2.4GHz Wireless", AudioTransportKind.Wireless24Ghz, IsMatchedByModel: false);
                return true;
            }
        }

        profile = default;
        return false;
    }

    private static bool IsWireless24GhzMarker(string friendlyName) =>
        TryResolveWireless24Ghz(friendlyName, out _);

    private static bool HasGeneric24GhzMarker(string friendlyName)
    {
        if (ContainsIgnoreCase(friendlyName, "Wireless Dongle")
            || ContainsIgnoreCase(friendlyName, "2.4 GHz")
            || ContainsIgnoreCase(friendlyName, "2.4GHz")
            || ContainsIgnoreCase(friendlyName, "无线接收器"))
        {
            return true;
        }

        return ContainsToken(friendlyName, "2.4G", requireLeftBoundary: true, requireRightBoundary: true);
    }

    private static bool TryResolveWiredActiveDsp(
        string friendlyName,
        string enumeratorName,
        string deviceInstanceId,
        out AudioLatencyProfile profile)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            profile = default;
            return false;
        }

        bool isAnalogJack = ContainsIgnoreCase(enumeratorName, "INTELAUDIO")
            || ContainsIgnoreCase(enumeratorName, "HDAUDIO")
            || ContainsIgnoreCase(friendlyName, "3.5mm")
            || ContainsIgnoreCase(friendlyName, "3.5 mm")
            || ContainsIgnoreCase(friendlyName, "模拟")
            || ContainsToken(friendlyName, "Analog", requireLeftBoundary: true, requireRightBoundary: false)
            || ContainsToken(friendlyName, "AUX", requireLeftBoundary: true, requireRightBoundary: true);

        bool isUsb = !isAnalogJack && (
            enumeratorName.TrimStart().StartsWith("USB", StringComparison.OrdinalIgnoreCase)
            || ContainsIgnoreCase(deviceInstanceId, "USB\\")
            || ContainsToken(friendlyName, "USB", requireLeftBoundary: true, requireRightBoundary: true));

        if (isUsb && ContainsIgnoreCase(friendlyName, "AirPods Max"))
        {
            profile = new AudioLatencyProfile(17, "AirPods Max (USB)", AudioTransportKind.WiredOrBuiltIn, IsMatchedByModel: true);
            return true;
        }

        if (ContainsIgnoreCase(friendlyName, "Beats Studio Pro"))
        {
            profile = new AudioLatencyProfile(25, "Beats Studio Pro (Wired)", AudioTransportKind.WiredOrBuiltIn, IsMatchedByModel: true);
            return true;
        }

        if (ContainsToken(friendlyName, "Beats Solo 4", requireLeftBoundary: false, requireRightBoundary: true))
        {
            profile = new AudioLatencyProfile(25, "Beats Solo 4 (Wired)", AudioTransportKind.WiredOrBuiltIn, IsMatchedByModel: true);
            return true;
        }

        if (ContainsIgnoreCase(friendlyName, "QuietComfort Ultra") || ContainsIgnoreCase(friendlyName, "QC Ultra"))
        {
            profile = new AudioLatencyProfile(35, "Bose QuietComfort Ultra (Wired)", AudioTransportKind.WiredOrBuiltIn, IsMatchedByModel: true);
            return true;
        }

        if (isUsb && ContainsToken(friendlyName, "MOMENTUM 4", requireLeftBoundary: false, requireRightBoundary: true))
        {
            profile = new AudioLatencyProfile(40, "Sennheiser MOMENTUM 4 (USB)", AudioTransportKind.WiredOrBuiltIn, IsMatchedByModel: true);
            return true;
        }

        profile = default;
        return false;
    }

    private static bool TryMatchRules(
        string text,
        ModelKeywordRule[] rules,
        AudioTransportKind transport,
        out AudioLatencyProfile profile)
    {
        for (int i = 0; i < rules.Length; i++)
        {
            var rule = rules[i];
            for (int j = 0; j < rule.Keywords.Length; j++)
            {
                bool matched = rule.RequireLeftBoundary || rule.RequireRightBoundary
                    ? ContainsToken(text, rule.Keywords[j], rule.RequireLeftBoundary, rule.RequireRightBoundary, rule.AllowRightDigit)
                    : ContainsIgnoreCase(text, rule.Keywords[j]);

                if (matched)
                {
                    profile = new AudioLatencyProfile(rule.LatencyMs, rule.Label, transport, IsMatchedByModel: true);
                    return true;
                }
            }
        }

        profile = default;
        return false;
    }

    private static bool ContainsToken(
        string source,
        string token,
        bool requireLeftBoundary,
        bool requireRightBoundary,
        bool allowRightDigit = false)
    {
        int start = 0;
        while (start <= source.Length - token.Length)
        {
            int idx = source.IndexOf(token, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return false;

            bool leftOk = !requireLeftBoundary
                || idx == 0
                || !char.IsAsciiLetterOrDigit(source[idx - 1]);

            int end = idx + token.Length;
            bool rightOk = !requireRightBoundary
                || end == source.Length
                || (allowRightDigit
                    ? !char.IsAsciiLetter(source[end])
                    : !char.IsAsciiLetterOrDigit(source[end]));

            if (leftOk && rightOk)
                return true;

            start = idx + 1;
        }

        return false;
    }

    private static bool ContainsIgnoreCase(string source, string value) =>
        !string.IsNullOrEmpty(source) && source.Contains(value, StringComparison.OrdinalIgnoreCase);
}
