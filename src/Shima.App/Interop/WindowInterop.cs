using System.Collections.Frozen;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Shima.Core;

namespace Shima.Interop;

internal static class WindowInterop
{
    /// <summary>
    /// 把 WPF 窗口改造成"悬浮件"：点击不抢焦点、不进 Alt+Tab、不占任务栏。
    /// 必须在 SourceInitialized 之后调用（此时 HWND 才存在）。
    /// </summary>
    internal static void MakeOverlay(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        var exStyle = (long)NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        exStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
    }

    /// <summary>
    /// 重新抢占置顶层级。其他置顶窗口（输入法候选、部分播放器）会盖住岛体，
    /// 所以需要低频巡检把自己抬回去。
    /// </summary>
    internal static void ReassertTopmost(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        NativeMethods.SetWindowPos(
            hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    /// <summary>
    /// 前台是否为全屏应用（独占全屏游戏、无边框全屏游戏、浏览器 F11 / 视频全屏、投影模式），此时岛体应当隐藏、
    /// 且不再周期性重申置顶。默认按 <see cref="FullscreenBehavior.AutoHide"/> 判定。
    /// </summary>
    /// <param name="islandHwnd">岛体窗口句柄；给出时除系统级投影模式外只认与岛体同一显示器上的全屏窗口（多屏时副屏全屏不影响主屏岛体）。</param>
    internal static bool ShouldYieldToFullscreen(IntPtr islandHwnd = default)
        => ShouldYieldToFullscreen(islandHwnd, FullscreenBehavior.AutoHide);

    /// <summary>
    /// 按用户指定的全屏避让策略（<see cref="FullscreenBehavior.AutoHide"/> / <see cref="FullscreenBehavior.GamesOnly"/> / <see cref="FullscreenBehavior.AlwaysShow"/>）
    /// 判断岛体此刻是否应当隐藏让位。始终保留截屏覆层免隐藏豁免。
    /// </summary>
    internal static bool ShouldYieldToFullscreen(IntPtr islandHwnd, FullscreenBehavior behavior, IntPtr targetMonitor = default)
    {
        if (behavior == FullscreenBehavior.AlwaysShow)
            return false;

        // 截屏工具的冻结覆层（Win+Shift+S ScreenClippingHost / Snipaste / PixPin 等）本身就位于顶层；
        // 若期间将岛体设为 Hidden，截屏结束覆层撤走后岛体会空窗消失片刻再回来，故截屏期间不触发隐藏。
        if (IsForegroundScreenshotOverlay())
            return false;

        // 跟随光标时按即将迁入的显示器判断，窗口还可能隐藏在上一屏。
        var islandMonitor = ResolveYieldMonitor(WindowCentering.GetWindowMonitorHandle(islandHwnd), targetMonitor);
        var qunsOk = NativeMethods.SHQueryUserNotificationState(out var state) == 0;
        var effectiveQuns = qunsOk ? state : default;

        if (behavior == FullscreenBehavior.AutoHide)
        {
            if (qunsOk)
            {
                if (state == NativeMethods.UserNotificationState.PresentationMode)
                    return true;

                if ((state is NativeMethods.UserNotificationState.Busy
                        or NativeMethods.UserNotificationState.RunningD3dFullScreen)
                    && IsForegroundOnSameMonitor(islandMonitor))
                {
                    return true;
                }
            }

            // QUNS 对无边框全屏（多数现代游戏、浏览器 F11 / 网页视频全屏）并不总能报出 BUSY，补一道几何判定。
            return IsForegroundCoveringMonitor(islandMonitor, out _, out _);
        }

        // GamesOnly：独占 D3D 全屏快路径（零进程查询开销，仅当前台位于岛体同一显示器时才触发）
        if (qunsOk
            && state == NativeMethods.UserNotificationState.RunningD3dFullScreen
            && IsForegroundOnSameMonitor(islandMonitor))
        {
            return true;
        }

        // 非独占全屏：仅当前台无标题栏窗口覆盖与岛体同一显示器的完整物理边界时才查询进程名
        if (!IsForegroundCoveringMonitor(islandMonitor, out var fgHwnd, out var fgClassName))
            return false;

        TryGetProcessName(fgHwnd, out var fgProcessName, out var accessDenied);

        return EvaluateFullscreenYield(
            behavior,
            effectiveQuns,
            isScreenshotOverlay: false,
            isCoveringSameMonitor: true,
            fgProcessName,
            fgClassName,
            accessDenied);
    }

    /// <summary>
    /// 全屏避让纯逻辑决策函数（供运行时与离线确定性单元测试共用）。
    /// </summary>
    internal static bool EvaluateFullscreenYield(
        FullscreenBehavior behavior,
        NativeMethods.UserNotificationState quns,
        bool isScreenshotOverlay,
        bool isCoveringSameMonitor,
        string? fgProcessName,
        string? fgClassName,
        bool fgProcessAccessDenied = false)
    {
        if (behavior == FullscreenBehavior.AlwaysShow)
            return false;

        if (isScreenshotOverlay)
            return false;

        if (behavior == FullscreenBehavior.AutoHide)
        {
            // PresentationMode 属于系统级投影状态，全局避让；
            // Busy / RunningD3dFullScreen 仅在同屏时避让，避免副屏全屏误隐藏主屏岛体。
            if (quns == NativeMethods.UserNotificationState.PresentationMode)
                return true;

            if (quns is NativeMethods.UserNotificationState.Busy
                or NativeMethods.UserNotificationState.RunningD3dFullScreen)
            {
                return isCoveringSameMonitor;
            }

            return isCoveringSameMonitor;
        }

        // GamesOnly：先校验是否位于同一显示器，确保跨屏独占 D3D 也不会隐藏主屏岛体
        if (!isCoveringSameMonitor)
            return false;

        if (quns == NativeMethods.UserNotificationState.RunningD3dFullScreen)
            return true;

        // 受反作弊保护的无标题栏全屏进程无法 OpenProcess 时，按游戏避让
        if (fgProcessAccessDenied)
            return true;

        if (IsKnownGameWindowClass(fgClassName))
            return true;

        if (IsKnownNonGameFullscreenProcess(fgProcessName))
            return false;

        return true;
    }

    private static readonly string[] ScreenshotOverlayProcesses =
    [
        "ScreenClippingHost",
        "SnippingTool",
        "Snipaste",
        "PixPin",
        "ShareX",
        "FSCapture",
    ];

    private static readonly FrozenSet<string> KnownGameWindowClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "UnityWndClass",
        "UnrealWindow",
        "SDL_app",
        "CryENGINE",
        "GLFW30",
        "Valve001",
        "LaunchUnrealUWindowsClient",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> KnownNonGameFullscreenProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Browsers
        "chrome",
        "msedge",
        "firefox",
        "brave",
        "opera",
        "vivaldi",
        "arc",
        "whale",
        "waterfox",
        "librewolf",
        "zen",
        "floorp",
        "360se",
        "360chrome",
        "qqbrowser",
        "sogouexplorer",
        "quark",

        // IDEs, editors & terminals
        "devenv",
        "code",
        "code - insiders",
        "cursor",
        "windsurf",
        "antigravity",
        "rider",
        "rider64",
        "idea64",
        "pycharm64",
        "webstorm64",
        "clion64",
        "goland64",
        "sublime_text",
        "notepad++",
        "windowsterminal",
        "wt",
        "powershell",
        "pwsh",
        "cmd",
        "wezterm-gui",
        "alacritty",
        "kitty",
        "mintty",

        // Media players & photo viewers
        "vlc",
        "potplayer",
        "potplayer64",
        "potplayermini",
        "potplayermini64",
        "mpv",
        "mpc-hc",
        "mpc-hc64",
        "mpc-be",
        "mpc-be64",
        "wmplayer",
        "video.ui",
        "microsoft.media.player",
        "iina",
        "kodi",
        "bilibili",
        "iqiyi",
        "qqplayer",
        "plex",
        "jellyfinmediaplayer",
        "photos",
        "photosapp",

        // Office, notes, meetings, chat, remote & shell
        "powerpnt",
        "winword",
        "excel",
        "onenote",
        "obsidian",
        "notion",
        "figma",
        "mstsc",
        "moonlight",
        "parsec",
        "sunshine",
        "zoom",
        "teams",
        "ms-teams",
        "wemeetapp",
        "feishu",
        "lark",
        "dingtalk",
        "discord",
        "slack",
        "wechat",
        "weixin",
        "qq",
        "explorer",
        "applicationframehost",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool IsKnownGameWindowClass(string? className)
        => !string.IsNullOrWhiteSpace(className) && KnownGameWindowClasses.Contains(className.Trim());

    internal static bool IsKnownNonGameFullscreenProcess(string? processName)
    {
        var clean = NormalizeProcessStem(processName);
        if (string.IsNullOrEmpty(clean)) return false;

        if (KnownNonGameFullscreenProcesses.Contains(clean))
            return true;

        return clean.StartsWith("potplayer", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsScreenshotOverlayProcessName(string? processName)
    {
        var clean = NormalizeProcessStem(processName);
        if (string.IsNullOrEmpty(clean)) return false;

        for (var i = 0; i < ScreenshotOverlayProcesses.Length; i++)
        {
            if (string.Equals(clean, ScreenshotOverlayProcesses[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string NormalizeProcessStem(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return string.Empty;
        var clean = processName.Trim();
        var slashIdx = clean.LastIndexOfAny(['\\', '/']);
        if (slashIdx >= 0 && slashIdx + 1 < clean.Length)
            clean = clean[(slashIdx + 1)..];
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^4];
        return clean.Trim();
    }

    private static bool TryGetProcessName(IntPtr hwnd, out string? processName, out bool accessDenied)
    {
        processName = null;
        accessDenied = false;

        if (hwnd == IntPtr.Zero) return false;

        try
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

            var hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                if (Marshal.GetLastWin32Error() == NativeMethods.ERROR_ACCESS_DENIED)
                    accessDenied = true;
                return false;
            }

            try
            {
                var buf = new char[512];
                var len = (uint)buf.Length;
                if (NativeMethods.QueryFullProcessImageName(hProc, 0, buf, ref len) && len > 0)
                {
                    var fullPath = new string(buf, 0, (int)len);
                    processName = Path.GetFileNameWithoutExtension(fullPath);
                    return !string.IsNullOrWhiteSpace(processName);
                }
            }
            finally
            {
                _ = NativeMethods.CloseHandle(hProc);
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool IsForegroundScreenshotOverlay()
    {
        try
        {
            var fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;

            if (TryGetProcessName(fg, out var procName, out _))
                return IsScreenshotOverlayProcessName(procName);

            _ = NativeMethods.GetWindowThreadProcessId(fg, out var pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

            using var proc = Process.GetProcessById((int)pid);
            return IsScreenshotOverlayProcessName(proc.ProcessName);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>不参与全屏判定的系统外壳窗口类（桌面、任务栏、开始菜单 / 搜索 / 任务视图等沉浸式外壳）。</summary>
    private static readonly string[] ShellClassNames =
    [
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow",
        "MultitaskingViewFrame",
        "TaskSwitcherWnd",
        "ForegroundStaging",
        "LockScreenControllerProxyWindow",
    ];

    internal static IntPtr ResolveYieldMonitor(IntPtr windowMonitor, IntPtr targetMonitor) =>
        targetMonitor != IntPtr.Zero ? targetMonitor : windowMonitor;

    /// <summary>
    /// 判断当前前台窗口是否与岛体位于同一显示器上（用于约束 QUNS Busy / D3D 全屏仅在同屏时生效）。
    /// 未提供 <paramref name="islandMonitor"/> 时回退为 <c>true</c>；前台为空句柄、桌面/外壳窗口或位于不同显示器时返回 <c>false</c>。
    /// </summary>
    private static bool IsForegroundOnSameMonitor(IntPtr islandMonitor)
    {
        if (islandMonitor == IntPtr.Zero)
            return true;

        try
        {
            var fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero
                || fg == NativeMethods.GetShellWindow()
                || fg == NativeMethods.GetDesktopWindow())
            {
                return false;
            }

            var fgMonitor = NativeMethods.MonitorFromWindow(fg, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (fgMonitor == IntPtr.Zero)
                return false;

            return fgMonitor == islandMonitor;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 前台窗口（非外壳 / 桌面 / 本进程窗口）是否覆盖其所在显示器的完整物理边界且没有标题栏。
    /// 去掉标题栏这一条是为了排除"任务栏自动隐藏 + 最大化"这类边框溢出到显示器外的普通窗口。
    /// </summary>
    private static bool IsForegroundCoveringMonitor(IntPtr islandMonitor, out IntPtr fgHwnd, out string? fgClassName)
    {
        fgHwnd = IntPtr.Zero;
        fgClassName = null;

        try
        {
            var fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            if (fg == NativeMethods.GetShellWindow() || fg == NativeMethods.GetDesktopWindow()) return false;
            if (!NativeMethods.IsWindowVisible(fg) || NativeMethods.IsIconic(fg)) return false;

            _ = NativeMethods.GetWindowThreadProcessId(fg, out var pid);
            if (pid == (uint)Environment.ProcessId) return false;

            var buf = new char[256];
            var len = NativeMethods.GetClassName(fg, buf, buf.Length);
            if (len > 0)
            {
                var cls = new string(buf, 0, len);
                fgClassName = cls;
                foreach (var shell in ShellClassNames)
                {
                    if (string.Equals(cls, shell, StringComparison.Ordinal)) return false;
                }
            }

            var style = (long)NativeMethods.GetWindowLongPtr(fg, NativeMethods.GWL_STYLE);
            if ((style & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION) return false;

            if (!NativeMethods.GetWindowRect(fg, out var wr)) return false;

            var monitor = NativeMethods.MonitorFromWindow(fg, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero) return false;
            if (islandMonitor != IntPtr.Zero && islandMonitor != monitor)
            {
                return false;
            }

            var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (!NativeMethods.GetMonitorInfo(monitor, ref mi)) return false;

            var mr = mi.rcMonitor;
            var covering = mr.Width > 0 && mr.Height > 0
                && wr.Left <= mr.Left && wr.Top <= mr.Top
                && wr.Right >= mr.Right && wr.Bottom >= mr.Bottom;

            if (covering)
            {
                fgHwnd = fg;
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }
}
