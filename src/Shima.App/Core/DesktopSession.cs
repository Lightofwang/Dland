using System.Runtime.InteropServices;

namespace Shima.Core;

/// <summary>
/// Win32 线程所属桌面检测。
///
/// 用于拦截从隔离沙盒桌面（如 AI 终端的 <c>WinSta0\exebox-*</c>）意外拉起的实例：
/// 若不拦截，窗口既画在用户看不见的非交互桌面上，又会占住会话级单实例互斥锁，
/// 导致用户在真实 <c>WinSta0\Default</c> 桌面上双击 <c>Shima.exe</c> 时只唤醒幽灵进程并立刻退出。
/// </summary>
public static partial class DesktopSession
{
    public const string AllowNonDefaultDesktopEnvVar = "SHIMA_ALLOW_NONDEFAULT_DESKTOP";

    private const int UOI_NAME = 2;

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr GetThreadDesktop(uint dwThreadId);

    [LibraryImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetUserObjectInformationW(
        IntPtr hObj,
        int nIndex,
        void* pvInfo,
        uint nLength,
        out uint lpnLengthNeeded);

    /// <summary>
    /// 查询当前调用线程关联的 Win32 桌面名称（例如 <c>"Default"</c> 或 <c>"exebox-..."</c>）。
    /// 查询失败时返回 <c>null</c>。注意 <c>GetThreadDesktop</c> 返回的句柄由系统管理，不可调用 <c>CloseDesktop</c>。
    /// </summary>
    public static unsafe string? GetCurrentDesktopName()
    {
        try
        {
            var hDesk = GetThreadDesktop(GetCurrentThreadId());
            if (hDesk == IntPtr.Zero)
                return null;

            var buffer = new char[256];
            uint neededBytes;
            bool ok;
            fixed (char* ptr = buffer)
            {
                ok = GetUserObjectInformationW(
                    hDesk,
                    UOI_NAME,
                    ptr,
                    (uint)(buffer.Length * sizeof(char)),
                    out neededBytes);
            }

            if (!ok && neededBytes > (uint)(buffer.Length * sizeof(char)) && neededBytes <= 64 * 1024)
            {
                var charCount = (int)((neededBytes + 1u) / sizeof(char));
                buffer = new char[charCount];
                fixed (char* ptr = buffer)
                {
                    ok = GetUserObjectInformationW(
                        hDesk,
                        UOI_NAME,
                        ptr,
                        (uint)(buffer.Length * sizeof(char)),
                        out neededBytes);
                }
            }

            if (!ok)
                return null;

            var maxChars = neededBytes > 0
                ? Math.Min(buffer.Length, (int)(neededBytes / sizeof(char)))
                : buffer.Length;
            ReadOnlySpan<char> span = buffer.AsSpan(0, maxChars);
            var nulIndex = span.IndexOf('\0');
            if (nulIndex >= 0)
                span = span[..nulIndex];

            var trimmed = span.Trim();
            return trimmed.IsEmpty ? null : new string(trimmed);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 判断给定桌面名是否为用户可见的主交互桌面（<c>Default</c>）。
    /// 若系统查询不可用（<c>null</c> 或空白）采用 fail-open 返回 <c>true</c>；
    /// 对 <c>exebox-*</c>、<c>Disconnect</c>、<c>Winlogon</c> 等隔离桌面返回 <c>false</c>。
    /// </summary>
    public static bool IsInteractiveDesktopName(string? desktopName)
    {
        if (string.IsNullOrWhiteSpace(desktopName))
            return true;

        return desktopName.Trim().Equals("Default", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断当前进程是否允许继续启动：
    /// 当 <c>SHIMA_ALLOW_NONDEFAULT_DESKTOP=1</c> 时放行（供自动化探针/基准测试使用），
    /// 否则仅允许在主交互桌面（<c>Default</c>）上启动。
    /// </summary>
    public static bool ShouldAllowProcessStartup(string? desktopName = null, string? allowOverrideEnv = null)
    {
        var overrideVal = allowOverrideEnv ?? Environment.GetEnvironmentVariable(AllowNonDefaultDesktopEnvVar);
        if (string.Equals(overrideVal?.Trim(), "1", StringComparison.Ordinal))
            return true;

        return IsInteractiveDesktopName(desktopName ?? GetCurrentDesktopName());
    }
}
