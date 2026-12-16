namespace Shima.Core;

/// <summary>
/// AirPods / Beats 耳机与充电盒的实时状态快照。
/// 包含左右耳与电池盒三元电量、充电状态、开盖与连接指示。
/// </summary>
public sealed record AirPodsStatus(
    string DeviceName,
    int? LeftPct,
    int? RightPct,
    int? CasePct,
    bool LeftCharging,
    bool RightCharging,
    bool CaseCharging,
    bool IsLidOpen,
    bool IsConnected,
    string ModelName,
    bool LeftInEar = false,
    bool RightInEar = false,
    bool HasEarDetection = false,
    bool IsOsBluetoothConnected = false,
    bool HasNearbyBleConflict = false
)
{
    // 只传递本地代号，不向界面或日志暴露 BLE 地址。地址更换后不得沿用旧设备的佩戴基线。
    internal long EarSourceGeneration { get; init; }

    /// <summary>是否有任意组件正在充电。</summary>
    public bool AnyCharging => LeftCharging || RightCharging || CaseCharging;

    /// <summary>耳塞是否至少有一个已报告电量。</summary>
    public bool HasBudBattery => LeftPct.HasValue || RightPct.HasValue;

    /// <summary>当前在耳内的耳塞数量（0、1 或 2）。</summary>
    public int InEarCount => (LeftInEar ? 1 : 0) + (RightInEar ? 1 : 0);
}
