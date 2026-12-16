using System;

namespace Shima.Core;

/// <summary>
/// Apple 厂商特定 BLE 广播包 (Company ID 0x004C, Type 0x07 Proximity Pairing) 的零分配纯静态解析器。
/// 负责精确提取左右耳与充电盒电量、翻转位 (Flip Flag)、充电标志与硬件型号。
/// </summary>
public static class AppleBleParser
{
    public const ushort AppleCompanyId = 0x004C;
    public const byte ProximityPairingType = 0x07;

    /// <summary>
    /// 解析 Apple BLE 广播数据。
    /// </summary>
    /// <param name="companyId">Bluetooth SIG 厂商 ID (Apple 为 0x004C)</param>
    /// <param name="data">厂商特定数据负载 (不含 2 字节 Company ID)</param>
    /// <param name="status">解析出的耳机状态</param>
    /// <returns>若成功解析返回 true，否则 false</returns>
    public static bool TryParse(ushort companyId, ReadOnlySpan<byte> data, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AirPodsStatus? status)
        => TryParse(companyId, data, null, out status);

    /// <summary>
    /// 解析 Apple BLE 广播数据，可附带外部配对解析出的设备友好名称。
    /// </summary>
    public static bool TryParse(ushort companyId, ReadOnlySpan<byte> data, string? friendlyName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AirPodsStatus? status)
    {
        status = null;

        // 仅处理 Apple (0x004C) 厂商广播
        if (companyId != AppleCompanyId) return false;

        // 长度不足 9 字节无法解析基础电量与型号
        if (data.Length < 9) return false;

        // 验证 Apple Continuity 消息子类型：0x07 = Proximity Pairing
        if (data[0] != ProximityPairingType) return false;

        // 字节 3..4: 16-bit 硬件型号代码 (小端存储: data[3] 为低字节, data[4] 为高字节)
        ushort modelId = (ushort)((data[4] << 8) | data[3]);
        string? modelName = ResolveModelName(modelId);
        if (modelName == null) return false;

        string deviceName = string.IsNullOrWhiteSpace(friendlyName) ? modelName : friendlyName;

        // 字节 5: 状态与主广播耳标识（Bit 5 = 0x20）
        // Apple Proximity Pairing (0x07) 约定：
        //   Bit 5 为 1 -> 左耳为主广播端（默认顺序：低 4 位/Bit 4 归左耳，高 4 位/Bit 5 归右耳），flipped = false
        //   Bit 5 为 0 -> 右耳为主广播端（左右对调：低 4 位/Bit 4 归右耳，高 4 位/Bit 5 归左耳），flipped = true
        byte statusByte = data[5];
        bool flipped = (statusByte & 0x20) == 0;

        // 字节 6: 耳塞电量（低 4 位为广播端，高 4 位为另一侧；默认低左高右，flipped 时互换）
        byte earbudByte = data[6];
        int? rawRight = DecodeBatteryNibble((byte)((earbudByte >> 4) & 0x0F));
        int? rawLeft = DecodeBatteryNibble((byte)(earbudByte & 0x0F));

        int? leftPct = flipped ? rawRight : rawLeft;
        int? rightPct = flipped ? rawLeft : rawRight;

        // 字节 7: 充电盒电量 (低 4 位) 与充电状态标志 (高 4 位)
        byte caseAndCharging = data[7];
        int? casePct = DecodeBatteryNibble((byte)(caseAndCharging & 0x0F));

        // 充电位: Bit 4 (0x10) = 广播端充电（默认左耳）, Bit 5 (0x20) = 另一侧充电（默认右耳）, Bit 6 (0x40) = 充电盒充电
        bool rawLeftCharging = (caseAndCharging & 0x10) != 0;
        bool rawRightCharging = (caseAndCharging & 0x20) != 0;
        bool caseCharging = (caseAndCharging & 0x40) != 0;

        bool leftCharging = flipped ? rawRightCharging : rawLeftCharging;
        bool rightCharging = flipped ? rawLeftCharging : rawRightCharging;

        // 盒盖打开状态：当充电盒电量可读 (非 0xF) 或标记位存在时认为盒盖处于开启状态
        bool isLidOpen = casePct.HasValue;

        // 字节 5 入耳光学/皮肤传感器位（Apple Continuity 0x07 标准布局）：
        //   Bit 1 (0x02) = 主广播端入耳 (currInEar)
        //   Bit 2 (0x04) = 双耳均在充电盒内 (bothInCase)
        //   Bit 3 (0x08) = 另一侧耳塞入耳 (anotInEar)
        // 硬件容错：充电中、双耳在盒或该侧无电量报告时强制视为未入耳，屏蔽部分固件在充电盒内误置入耳位的问题
        bool bothInCase = (statusByte & 0x04) != 0;
        bool currInEar = (statusByte & 0x02) != 0;
        bool anotInEar = (statusByte & 0x08) != 0;

        bool leftInEar = !leftCharging && !bothInCase && leftPct.HasValue && (flipped ? anotInEar : currInEar);
        bool rightInEar = !rightCharging && !bothInCase && rightPct.HasValue && (flipped ? currInEar : anotInEar);

        // 遥测数据合法性校验：若三者电量均为 null（此时盒盖亦未开），判定为无效/噪声报文丢弃
        if (leftPct == null && rightPct == null && casePct == null)
        {
            return false;
        }

        status = new AirPodsStatus(
            DeviceName: deviceName,
            LeftPct: leftPct,
            RightPct: rightPct,
            CasePct: casePct,
            LeftCharging: leftCharging,
            RightCharging: rightCharging,
            CaseCharging: caseCharging,
            IsLidOpen: isLidOpen,
            IsConnected: true,
            ModelName: modelName,
            LeftInEar: leftInEar,
            RightInEar: rightInEar,
            HasEarDetection: true
        );

        return true;
    }

    /// <summary>
    /// 将 4-bit 离散电量半字节 (0x0..0xF) 换算为百分比数值。
    /// 0x0..0x9 对应 5%..95%，0xA 对应 100%，0xF 对应已断开/不可用。
    /// </summary>
    public static int? DecodeBatteryNibble(byte nibble)
    {
        int val = nibble & 0x0F;
        if (val >= 0x0F) return null; // 0xF 表示断开或未报告
        if (val >= 10) return 100;
        return (val * 10) + 5;        // 例如: 8 -> 85%, 0 -> 5%, 9 -> 95%
    }

    /// <summary>
    /// 将 16 位硬件型号 ID 转换为标准商业产品名称。
    /// 若为未知或非 Apple 耳机型号，返回 null。
    /// </summary>
    public static string? ResolveModelName(ushort modelId) => modelId switch
    {
        0x2002 => "AirPods (1st Gen)",
        0x200F => "AirPods (2nd Gen)",
        0x2013 => "AirPods (3rd Gen)",
        0x2019 => "AirPods 4",
        0x201B => "AirPods 4 (ANC)",
        0x200E => "AirPods Pro",
        0x2014 => "AirPods Pro 2",
        0x2024 => "AirPods Pro 2",
        0x200A => "AirPods Max",
        0x201F => "AirPods Max (USB-C)",
        0x200B => "Powerbeats Pro",
        0x201D => "Powerbeats Pro 2",
        0x2011 => "Beats Studio Buds",
        0x2016 => "Beats Studio Buds+",
        0x2017 => "Beats Fit Pro",
        0x2026 => "Beats Solo Buds",
        _ => null
    };
}
