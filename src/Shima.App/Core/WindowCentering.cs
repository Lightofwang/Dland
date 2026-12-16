using System;
using System.Runtime.InteropServices;
using System.Windows;
using Shima.Interop;

namespace Shima.Core;

/// <summary>
/// 窗口物理居中与屏幕旋转自适应核心计算。
/// 纯逻辑计算：计算物理居中坐标、DPI 换算、漂移判定、对称性判定。
/// </summary>
public static class WindowCentering
{
    public const int WM_DISPLAYCHANGE = NativeMethods.WM_DISPLAYCHANGE;
    public const int WM_DPICHANGED = NativeMethods.WM_DPICHANGED;

    /// <summary>
    /// 判断 Win32 消息是否为显示器变更或 DPI 变更消息。
    /// </summary>
    public static bool IsDisplayOrDpiChanged(int msg) =>
        msg is WM_DISPLAYCHANGE or WM_DPICHANGED;

    /// <summary>
    /// 显示器工作区物理矩形（以物理像素为单位）。
    /// </summary>
    public readonly record struct MonitorWorkArea(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    /// <summary>
    /// 从 Win32 RECT 转换为 MonitorWorkArea。
    /// </summary>
    internal static MonitorWorkArea FromRect(NativeMethods.RECT rect) =>
        new(rect.Left, rect.Top, rect.Right, rect.Bottom);

    /// <summary>
    /// 计算物理居中的 Left 坐标（以 DIP 为单位）。
    /// 满足PROJECT.md接口契约：
    /// CalculatePhysicalCenteredLeft(double monitorLeftDip, double monitorWidthDip, double windowWidthDip)
    /// </summary>
    public static double CalculatePhysicalCenteredLeft(double monitorLeftDip, double monitorWidthDip, double windowWidthDip)
    {
        return monitorLeftDip + (monitorWidthDip - windowWidthDip) / 2.0;
    }

    /// <summary>
    /// 基于工作区物理矩形与 DPI 换算计算窗口在 WPF DIP 坐标系下的物理居中坐标。
    /// </summary>
    public static (double Left, double Top) Calculate(
        MonitorWorkArea workArea,
        double windowWidthDip,
        double dpiScaleX,
        double dpiScaleY = 0)
    {
        if (!double.IsFinite(dpiScaleX) || dpiScaleX <= 0) dpiScaleX = 1.0;
        if (!double.IsFinite(dpiScaleY) || dpiScaleY <= 0) dpiScaleY = dpiScaleX;

        double workDipLeft = workArea.Left / dpiScaleX;
        double workDipTop = workArea.Top / dpiScaleY;
        double workDipWidth = workArea.Width / dpiScaleX;

        double targetLeft = CalculatePhysicalCenteredLeft(workDipLeft, workDipWidth, windowWidthDip);
        double targetTop = workDipTop;

        return (targetLeft, targetTop);
    }

    /// <summary>
    /// 尝试通过窗口句柄获取所在显示器的工作区 DIP 矩形与 DPI 缩放比。
    /// 满足PROJECT.md接口契约：
    /// TryGetMonitorWorkAreaDip(IntPtr hWnd, out Rect workAreaDip, out double dpiScaleX, out double dpiScaleY)
    /// </summary>
    public static bool TryGetMonitorWorkAreaDip(IntPtr hWnd, out Rect workAreaDip, out double dpiScaleX, out double dpiScaleY)
    {
        workAreaDip = Rect.Empty;
        dpiScaleX = 1.0;
        dpiScaleY = 1.0;

        if (hWnd == IntPtr.Zero) return false;

        IntPtr hMonitor = NativeMethods.MonitorFromWindow(hWnd, NativeMethods.MONITOR_DEFAULTTOPRIMARY);
        if (hMonitor == IntPtr.Zero) return false;

        var mi = new NativeMethods.MONITORINFO();
        mi.cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>();
        if (!NativeMethods.GetMonitorInfo(hMonitor, ref mi)) return false;

        uint winDpi = NativeMethods.GetDpiForWindow(hWnd);
        if (winDpi > 0)
        {
            dpiScaleX = winDpi / 96.0;
            dpiScaleY = dpiScaleX;
        }

        double left = mi.rcWork.Left / dpiScaleX;
        double top = mi.rcWork.Top / dpiScaleY;
        double width = mi.rcWork.Width / dpiScaleX;
        double height = mi.rcWork.Height / dpiScaleY;

        workAreaDip = new Rect(left, top, width, height);
        return true;
    }

    /// <summary>
    /// 判断当前 Left 坐标是否已在物理居中容差范围内。
    /// 满足PROJECT.md接口契约：
    /// IsPhysicallyCentered(double currentLeft, double monitorLeftDip, double monitorWidthDip, double windowWidthDip, double toleranceDip = 1.0)
    /// </summary>
    public static bool IsPhysicallyCentered(
        double currentLeft,
        double monitorLeftDip,
        double monitorWidthDip,
        double windowWidthDip,
        double toleranceDip = 1.0)
    {
        double targetLeft = CalculatePhysicalCenteredLeft(monitorLeftDip, monitorWidthDip, windowWidthDip);
        return Math.Abs(currentLeft - targetLeft) <= toleranceDip;
    }

    /// <summary>
    /// 判断窗口当前坐标 (Left, Top) 是否相对于目标坐标发生漂移。
    /// tolerance 默认为 0.5 DIP（在 200% DPI 下对应 1 物理像素），避免微小浮点误差频繁触发纠偏。
    /// </summary>
    public static bool IsDrifted(
        double currentLeft,
        double currentTop,
        double targetLeft,
        double targetTop,
        double tolerance = 0.5)
    {
        return Math.Abs(currentLeft - targetLeft) > tolerance || Math.Abs(currentTop - targetTop) > tolerance;
    }

    /// <summary>
    /// 校验窗口在工作区内的左右物理像素边距是否对称（误差在 1 物理像素内）。
    /// </summary>
    public static bool IsPhysicallySymmetric(
        MonitorWorkArea workArea,
        double windowLeftDip,
        double windowWidthDip,
        double dpiScaleX)
    {
        if (!double.IsFinite(dpiScaleX) || dpiScaleX <= 0) dpiScaleX = 1.0;

        double leftPhys = (windowLeftDip * dpiScaleX) - workArea.Left;
        double rightPhys = workArea.Right - ((windowLeftDip + windowWidthDip) * dpiScaleX);

        return Math.Abs(leftPhys - rightPhys) <= 1.0;
    }

    /// <summary>解析出的目标显示器物理工作区、边界与目标显示器有效 DPI 缩放比。</summary>
    public readonly record struct ResolvedMonitorTarget(
        IntPtr HMonitor,
        string DeviceName,
        bool IsPrimary,
        MonitorWorkArea WorkAreaPx,
        MonitorWorkArea MonitorBoundsPx,
        double DpiScaleX,
        double DpiScaleY);

    /// <summary>
    /// 枚举当前所有活动显示器（主屏置前，其余按屏幕左到右、上到下排序），供设置页选择目标显示器。
    /// </summary>
    public static IReadOnlyList<MonitorOption> EnumerateMonitors()
    {
        var raw = EnumerateRawMonitors();
        if (raw.Count == 0) return [];

        raw.Sort(CompareRawMonitors);

        var result = new List<MonitorOption>(raw.Count);
        for (var i = 0; i < raw.Count; i++)
        {
            var m = raw[i];
            result.Add(new MonitorOption(
                m.DeviceName,
                FormatMonitorDisplayName(m.DeviceName, i + 1),
                m.IsPrimary,
                m.MonitorBoundsPx.Width,
                m.MonitorBoundsPx.Height));
        }

        return result;
    }

    /// <summary>
    /// 根据多屏策略解析目标显示器的物理工作区与该显示器的有效 DPI 缩放比。
    /// - Primary：始终锁定主显示器；
    /// - Specific：按 <c>szDevice</c> 忽略大小写匹配；未连接时自动回落主显示器（不改写配置）；
    /// - FollowCursor：按当前物理鼠标指针所在显示器解析，失败回落主显示器。
    /// </summary>
    public static bool TryResolveTargetMonitorWorkAreaPx(
        MonitorTargetMode mode,
        string? targetDeviceName,
        IntPtr fallbackHwnd,
        out ResolvedMonitorTarget target)
    {
        target = default;

        IntPtr hMonitor = IntPtr.Zero;
        NativeMethods.MONITORINFOEX matchedInfo = default;
        var hasInfo = false;

        switch (mode)
        {
            case MonitorTargetMode.Specific:
            {
                var monitors = EnumerateRawMonitors();
                RawMonitorEntry? chosen = null;
                if (!string.IsNullOrWhiteSpace(targetDeviceName))
                {
                    var wanted = targetDeviceName.Trim();
                    foreach (var m in monitors)
                    {
                        if (string.Equals(m.DeviceName, wanted, StringComparison.OrdinalIgnoreCase))
                        {
                            chosen = m;
                            break;
                        }
                    }
                }

                if (chosen is null)
                {
                    foreach (var m in monitors)
                    {
                        if (m.IsPrimary)
                        {
                            chosen = m;
                            break;
                        }
                    }
                }

                chosen ??= monitors.Count > 0 ? monitors[0] : null;
                if (chosen is { } found)
                {
                    var (dpiX, dpiY) = ResolveEffectiveDpiScale(found.HMonitor, fallbackHwnd);
                    target = new ResolvedMonitorTarget(
                        found.HMonitor,
                        found.DeviceName,
                        found.IsPrimary,
                        found.WorkAreaPx,
                        found.MonitorBoundsPx,
                        dpiX,
                        dpiY);
                    return true;
                }
                break;
            }

            case MonitorTargetMode.FollowCursor:
            {
                if (NativeMethods.GetCursorPos(out var pt))
                {
                    hMonitor = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
                }
                if (hMonitor == IntPtr.Zero)
                {
                    hMonitor = NativeMethods.MonitorFromPoint(
                        new NativeMethods.POINT { X = 0, Y = 0 },
                        NativeMethods.MONITOR_DEFAULTTOPRIMARY);
                }
                hasInfo = TryReadMonitorInfoEx(hMonitor, out matchedInfo);
                break;
            }

            case MonitorTargetMode.Primary:
            default:
            {
                hMonitor = NativeMethods.MonitorFromPoint(
                    new NativeMethods.POINT { X = 0, Y = 0 },
                    NativeMethods.MONITOR_DEFAULTTOPRIMARY);
                hasInfo = TryReadMonitorInfoEx(hMonitor, out matchedInfo);
                break;
            }
        }

        if (!hasInfo && fallbackHwnd != IntPtr.Zero)
        {
            hMonitor = NativeMethods.MonitorFromWindow(fallbackHwnd, NativeMethods.MONITOR_DEFAULTTOPRIMARY);
            hasInfo = TryReadMonitorInfoEx(hMonitor, out matchedInfo);
        }

        if (!hasInfo || hMonitor == IntPtr.Zero)
            return false;

        var (scaleX, scaleY) = ResolveEffectiveDpiScale(hMonitor, fallbackHwnd);
        target = new ResolvedMonitorTarget(
            hMonitor,
            (matchedInfo.szDevice ?? string.Empty).Trim(),
            (matchedInfo.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0,
            FromRect(matchedInfo.rcWork),
            FromRect(matchedInfo.rcMonitor),
            scaleX,
            scaleY);
        return true;
    }

    /// <summary>
    /// 使用目标显示器的物理工作区与目标 DPI 缩放比直接计算跨屏移动用的物理像素左上角坐标，
    /// 避免在混合 DPI 多屏切换时因借用旧窗口 DPI 造成坐标跳偏。
    /// </summary>
    public static (int PhysicalLeft, int PhysicalTop) CalculatePhysicalTopCentered(
        MonitorWorkArea workAreaPx,
        double windowWidthDip,
        double targetDpiScaleX)
    {
        if (!double.IsFinite(targetDpiScaleX) || targetDpiScaleX <= 0) targetDpiScaleX = 1.0;
        if (!double.IsFinite(windowWidthDip) || windowWidthDip <= 0) windowWidthDip = 880.0;

        var physWidth = (int)Math.Round(windowWidthDip * targetDpiScaleX);
        var physLeft = workAreaPx.Left + (workAreaPx.Width - physWidth) / 2;
        var physTop = workAreaPx.Top;
        return (physLeft, physTop);
    }

    /// <summary>纯逻辑辅助：在给定显示器列表中按模式挑选目标（Specific 失配时回落 Primary，不改原配置）。</summary>
    public static MonitorOption? ResolveMonitorSelection(
        IReadOnlyList<MonitorOption> monitors,
        MonitorTargetMode mode,
        string? targetDeviceName)
    {
        if (monitors is null || monitors.Count == 0) return null;

        if (mode == MonitorTargetMode.Specific && !string.IsNullOrWhiteSpace(targetDeviceName))
        {
            var wanted = targetDeviceName.Trim();
            for (var i = 0; i < monitors.Count; i++)
            {
                if (string.Equals(monitors[i].DeviceName, wanted, StringComparison.OrdinalIgnoreCase))
                    return monitors[i];
            }
        }

        for (var i = 0; i < monitors.Count; i++)
        {
            if (monitors[i].IsPrimary)
                return monitors[i];
        }

        return monitors[0];
    }

    /// <summary>获取鼠标指针当前所在显示器的句柄（用于 FollowCursor 低开销轮询对比）。</summary>
    internal static IntPtr GetCursorMonitorHandle()
    {
        if (!NativeMethods.GetCursorPos(out var pt))
            return IntPtr.Zero;
        return NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
    }

    /// <summary>获取窗口当前所在显示器的句柄。</summary>
    internal static IntPtr GetWindowMonitorHandle(IntPtr hwnd)
        => hwnd != IntPtr.Zero
            ? NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST)
            : IntPtr.Zero;

    /// <summary>将窗口移动到指定物理像素坐标（不改尺寸、不抢焦点、不改 Z 序），供跨屏迁移触发干净的 WM_DPICHANGED。</summary>
    internal static bool MoveWindowPhysicalTopLeft(IntPtr hwnd, int physicalLeft, int physicalTop)
    {
        if (hwnd == IntPtr.Zero) return false;
        return NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            physicalLeft,
            physicalTop,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    internal static (double ScaleX, double ScaleY) ResolveEffectiveDpiScale(IntPtr hMonitor, IntPtr fallbackHwnd)
    {
        if (hMonitor != IntPtr.Zero)
        {
            try
            {
                if (NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpiX, out var dpiY) == 0
                    && dpiX > 0 && dpiY > 0)
                {
                    return (dpiX / 96.0, dpiY / 96.0);
                }
            }
            catch
            {
                // 旧版系统或受限环境缺少 shcore.dll 时回落 GetDpiForWindow
            }
        }

        if (fallbackHwnd != IntPtr.Zero)
        {
            try
            {
                var winDpi = NativeMethods.GetDpiForWindow(fallbackHwnd);
                if (winDpi > 0)
                {
                    var scale = winDpi / 96.0;
                    return (scale, scale);
                }
            }
            catch
            {
            }
        }

        return (1.0, 1.0);
    }

    private readonly record struct RawMonitorEntry(
        IntPtr HMonitor,
        string DeviceName,
        bool IsPrimary,
        MonitorWorkArea WorkAreaPx,
        MonitorWorkArea MonitorBoundsPx);

    private static List<RawMonitorEntry> EnumerateRawMonitors()
    {
        var list = new List<RawMonitorEntry>(4);
        try
        {
            NativeMethods.MonitorEnumProc callback = (IntPtr hMonitor, IntPtr _, ref NativeMethods.RECT _, IntPtr _) =>
            {
                if (TryReadMonitorInfoEx(hMonitor, out var mi))
                {
                    list.Add(new RawMonitorEntry(
                        hMonitor,
                        (mi.szDevice ?? string.Empty).Trim(),
                        (mi.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0,
                        FromRect(mi.rcWork),
                        FromRect(mi.rcMonitor)));
                }
                return true;
            };

            _ = NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
        }
        catch
        {
            // 枚举异常时静默返回已收集列表
        }

        return list;
    }

    private static bool TryReadMonitorInfoEx(IntPtr hMonitor, out NativeMethods.MONITORINFOEX info)
    {
        info = new NativeMethods.MONITORINFOEX
        {
            cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>(),
            szDevice = string.Empty,
        };
        if (hMonitor == IntPtr.Zero) return false;
        try
        {
            return NativeMethods.GetMonitorInfoEx(hMonitor, ref info);
        }
        catch
        {
            return false;
        }
    }

    private static int CompareRawMonitors(RawMonitorEntry a, RawMonitorEntry b)
    {
        if (a.IsPrimary != b.IsPrimary) return a.IsPrimary ? -1 : 1;
        var cmpX = a.MonitorBoundsPx.Left.CompareTo(b.MonitorBoundsPx.Left);
        if (cmpX != 0) return cmpX;
        var cmpY = a.MonitorBoundsPx.Top.CompareTo(b.MonitorBoundsPx.Top);
        if (cmpY != 0) return cmpY;
        return StringComparer.OrdinalIgnoreCase.Compare(a.DeviceName, b.DeviceName);
    }

    internal static string FormatMonitorDisplayName(string? deviceName, int fallbackIndex)
    {
        var num = fallbackIndex;
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var span = deviceName.AsSpan().Trim();
            var end = span.Length;
            var start = end;
            while (start > 0 && char.IsAsciiDigit(span[start - 1]))
                start--;
            if (start < end && int.TryParse(span[start..end], out var parsed) && parsed > 0)
                num = parsed;
        }

        return Loc.Pick($"Display {num}", $"显示器 {num}");
    }
}
