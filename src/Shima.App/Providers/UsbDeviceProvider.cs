using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using Shima.Contracts;
using Shima.Core;

namespace Shima.Providers;

/// <summary>
/// 外接存储（U 盘 / 移动硬盘）插拔与安全弹出通知。
///
/// 由宿主窗口在 <c>WndProc</c> 收到 <c>WM_DEVICECHANGE</c> 时转交 <see cref="HandleDeviceChange"/>：
/// 窗口线程只解析原生结构体并做去重，绝不在此处同步碰 <see cref="DriveInfo"/>——
/// 遇到慢速盘、休眠硬盘或 BitLocker 加密卷时，同步磁盘查询会直接卡死岛体 UI。
/// 接入盘符后的容量与卷标探测全部卸载到后台线程，并吞掉一切磁盘 I/O 异常。
/// </summary>
public sealed class UsbDeviceProvider : IIslandProvider, IDisposable
{
    public const string ProviderKey = "usb";

    public const int WM_DEVICECHANGE = 0x0219;
    public const int DBT_DEVICEARRIVAL = 0x8000;
    public const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    public const uint DBT_DEVTYP_VOLUME = 0x00000002;

    internal const ushort DBTF_MEDIA = 0x0001;
    internal const ushort DBTF_NET = 0x0002;
    internal const int DedupWindowMs = 1500;

    private static readonly TimeSpan Dwell = TimeSpan.FromSeconds(3.5);
    private static readonly Color ArrivalAccent = Color.FromRgb(0x60, 0xA5, 0xFA);
    private static readonly Color RemovalAccent = Color.FromRgb(0x34, 0xC7, 0x59);

    private readonly Lock _gate = new();
    private readonly Func<long> _clockMs;
    private readonly Func<IReadOnlyList<string>, string?> _driveDetailProbe;
    private readonly Dictionary<string, (bool IsArrival, long TimeMs, long Generation)> _recentEvents = [];

    private volatile bool _started;
    private volatile bool _disposed;
    private long _generation;

    public string Id => ProviderKey;

    public event Action<IslandActivity?>? ActivityChanged;

    public UsbDeviceProvider()
        : this(null, null)
    {
    }

    internal UsbDeviceProvider(
        Func<long>? clockMs,
        Func<IReadOnlyList<string>, string?>? driveDetailProbe)
    {
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _driveDetailProbe = driveDetailProbe ?? ProbeDriveDetail;
    }

    public Task StartAsync()
    {
        lock (_gate)
        {
            if (_disposed || _started) return Task.CompletedTask;
            _started = true;
            _generation++;
            _recentEvents.Clear();
        }

        return Task.CompletedTask;
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_started) return;
            _started = false;
            _generation++;
            _recentEvents.Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _started = false;
            _generation++;
            _recentEvents.Clear();
        }
    }

    /// <summary>
    /// 处理来自 <c>IslandWindow.OnWndProc</c> 的 <c>WM_DEVICECHANGE</c> 消息。
    /// 始终保持非阻塞：严禁在此方法内直接访问 <see cref="DriveInfo"/>。
    /// </summary>
    public void HandleDeviceChange(IntPtr wParam, IntPtr lParam)
    {
        if (!_started || _disposed || lParam == IntPtr.Zero) return;

        var eventCode = wParam.ToInt64();
        bool isArrival;
        if (eventCode == DBT_DEVICEARRIVAL)
            isArrival = true;
        else if (eventCode == DBT_DEVICEREMOVECOMPLETE)
            isArrival = false;
        else
            return;

        DEV_BROADCAST_HDR hdr;
        try
        {
            hdr = Marshal.PtrToStructure<DEV_BROADCAST_HDR>(lParam);
        }
        catch
        {
            return;
        }

        if (hdr.dbch_devicetype != DBT_DEVTYP_VOLUME) return;
        // DEV_BROADCAST_VOLUME = 12 字节头 + 4 字节 dbcv_unitmask + 2 字节 dbcv_flags = 18 字节（对齐后通常 20 字节）
        if (hdr.dbch_size < 18) return;

        uint unitMask;
        ushort flags;
        try
        {
            unitMask = unchecked((uint)Marshal.ReadInt32(lParam, 12));
            flags = unchecked((ushort)Marshal.ReadInt16(lParam, 16));
        }
        catch
        {
            return;
        }

        // 网络映射盘（SMB 等）不视为外接 USB 存储
        if ((flags & DBTF_NET) != 0) return;

        var drives = ParseDriveLetters(unitMask);
        if (drives.Count == 0) return;

        _ = ProcessDriveChange(drives, isArrival);
    }

    internal Task ProcessDriveChange(IReadOnlyList<string> drives, bool isArrival)
    {
        long generation;
        List<string> changed = new(drives.Count);
        lock (_gate)
        {
            if (!_started || _disposed) return Task.CompletedTask;

            // 一条广播可能覆盖多个分区。只合并同一盘符连续的同向事件。
            var nowMs = _clockMs();
            generation = ++_generation;
            foreach (var drive in drives)
            {
                if (_recentEvents.TryGetValue(drive, out var last)
                    && last.IsArrival == isArrival
                    && nowMs - last.TimeMs is >= 0 and < DedupWindowMs)
                    continue;

                _recentEvents[drive] = (isArrival, nowMs, generation);
                changed.Add(drive);
            }

            if (changed.Count == 0) return Task.CompletedTask;
            if (!isArrival)
            {
                ActivityChanged?.Invoke(BuildUsbActivity(changed, isArrival: false, detail: null));
                return Task.CompletedTask;
            }
        }

        // 慢盘查询在锁外后台执行，拔出或同盘符换盘时旧查询立即失效。
        return Task.Run(() =>
        {
            string? detail;
            try { detail = _driveDetailProbe(changed); }
            catch { detail = null; }

            lock (_gate)
            {
                if (!_started || _disposed) return;
                var current = changed.Where(drive =>
                    _recentEvents.TryGetValue(drive, out var last) && last.Generation == generation).ToArray();
                if (current.Length == 0) return;
                // 部分盘符已离开时原合计容量失效，仍报告剩余盘符。
                ActivityChanged?.Invoke(BuildUsbActivity(current, true, current.Length == changed.Count ? detail : null));
            }
        });
    }

    internal static IReadOnlyList<string> ParseDriveLetters(uint unitMask)
    {
        var masked = unitMask & 0x03FF_FFFFu; // 仅保留 A(0)..Z(25)，忽略 26..31 越界高位
        if (masked == 0) return Array.Empty<string>();

        var result = new List<string>(2);
        for (var bit = 0; bit < 26; bit++)
        {
            if ((masked & (1u << bit)) != 0)
            {
                result.Add($"{(char)('A' + bit)}:");
            }
        }

        return result;
    }

    internal static IslandActivity BuildUsbActivity(
        IReadOnlyList<string> drives,
        bool isArrival,
        string? detail)
    {
        var drivesText = FormatDriveKey(drives);
        var cleanDetail = string.IsNullOrWhiteSpace(detail) ? null : detail.Trim();

        if (isArrival)
        {
            return new IslandActivity
            {
                Id = $"usb:in:{drivesText}",
                ProviderId = ProviderKey,
                Priority = ActivityPriority.Normal,
                Glyph = "\uE88E",
                Title = Loc.Island.UsbArrivedTitle(drivesText),
                Subtitle = cleanDetail ?? Loc.Island.UsbExternalStorage,
                AccentColor = ArrivalAccent,
                AutoDismissAfter = Dwell,
                WantsMainSlot = false,
            };
        }

        return new IslandActivity
        {
            Id = $"usb:out:{drivesText}",
            ProviderId = ProviderKey,
            Priority = ActivityPriority.Normal,
            Glyph = "\uE88E",
            Title = Loc.Island.UsbEjectedTitle(drivesText),
            Subtitle = cleanDetail ?? Loc.Island.UsbSafeToRemove,
            AccentColor = RemovalAccent,
            AutoDismissAfter = Dwell,
            WantsMainSlot = false,
        };
    }

    internal static string FormatByteSize(long bytes)
    {
        if (bytes <= 0) return "0 B";

        const double kb = 1024.0;
        const double mb = kb * 1024.0;
        const double gb = mb * 1024.0;
        const double tb = gb * 1024.0;

        if (bytes >= tb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / tb:0.#} TB");
        if (bytes >= gb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / gb:0.#} GB");
        if (bytes >= mb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / mb:0.#} MB");
        if (bytes >= kb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / kb:0.#} KB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    internal static string? FormatDriveDetail(string? volumeLabel, long? availableFreeSpace, long? totalSize)
    {
        var label = string.IsNullOrWhiteSpace(volumeLabel) ? null : volumeLabel.Trim();
        var hasSpace = availableFreeSpace is >= 0 && totalSize is > 0;

        if (hasSpace)
        {
            var spaceText = Loc.Island.UsbFreeSpace(FormatByteSize(availableFreeSpace!.Value), FormatByteSize(totalSize!.Value));
            return label is null ? spaceText : $"{label} · {spaceText}";
        }

        return label;
    }

    private static string? ProbeDriveDetail(IReadOnlyList<string> drives)
    {
        if (drives.Count == 0) return null;

        if (drives.Count == 1)
        {
            try
            {
                var info = new DriveInfo(drives[0]);
                if (!info.IsReady) return null;

                string? label = null;
                try { label = info.VolumeLabel; } catch { }

                long? free = null;
                long? total = null;
                try
                {
                    free = info.AvailableFreeSpace;
                    total = info.TotalSize;
                }
                catch { }

                return FormatDriveDetail(label, free, total);
            }
            catch
            {
                return null;
            }
        }

        var readyCount = 0;
        long totalFree = 0;
        long totalSize = 0;
        string? singleLabel = null;

        foreach (var drive in drives)
        {
            try
            {
                var info = new DriveInfo(drive);
                if (!info.IsReady) continue;

                readyCount++;
                try
                {
                    totalFree += info.AvailableFreeSpace;
                    totalSize += info.TotalSize;
                }
                catch { }

                if (readyCount == 1)
                {
                    try { singleLabel = info.VolumeLabel; } catch { }
                }
            }
            catch
            {
                // 跳过未就绪或加密的分区，继续统计其余分区
            }
        }

        if (readyCount == 0) return null;
        if (readyCount == 1)
            return FormatDriveDetail(singleLabel, totalSize > 0 ? totalFree : null, totalSize > 0 ? totalSize : null);

        return FormatDriveDetail(
            Loc.Island.UsbPartitions(readyCount),
            totalSize > 0 ? totalFree : null,
            totalSize > 0 ? totalSize : null);
    }

    private static string FormatDriveKey(IReadOnlyList<string> drives)
        => drives.Count > 0 ? string.Join(", ", drives) : "USB";

    [StructLayout(LayoutKind.Sequential)]
    internal struct DEV_BROADCAST_HDR
    {
        internal uint dbch_size;
        internal uint dbch_devicetype;
        internal uint dbch_reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DEV_BROADCAST_VOLUME
    {
        internal uint dbcv_size;
        internal uint dbcv_devicetype;
        internal uint dbcv_reserved;
        internal uint dbcv_unitmask;
        internal ushort dbcv_flags;
    }
}
