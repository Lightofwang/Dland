using System.IO;
using System.Runtime.InteropServices;

namespace Shima.Core;

/// <summary>
/// 把自己注册进**当前用户**的开始菜单。
///
/// 这是个绿色单文件程序，没有安装器，所以「开始」里搜不到它 ——
/// 用户只能记住 exe 扔在哪。这里补的就是这个缺口。
///
/// 只写 <c>%APPDATA%\Microsoft\Windows\Start Menu\Programs</c>（当前用户），
/// **不碰 %ProgramData% 的全局目录** —— 那个要管理员权限，而这只是个托盘小程序。
/// 和开机自启写 HKCU 是同一个取舍。
///
/// 快捷方式直接放在 Programs 根下而不是建一个同名文件夹：
/// 一个文件夹里只装一个快捷方式，在开始菜单的"所有应用"里反而多一层要点开。
/// </summary>
public static class StartMenu
{
    internal const string LinkName = "Shima.lnk";
    private const string LegacyName = LegacyIdentity.Name + ".lnk";
    private static string Programs => Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    private static string LinkPath => Path.Combine(Programs, LinkName);
    private static string LegacyPath => Path.Combine(Programs, LegacyName);

    private static IShellLinkW? FindOurLink(string file, string exe, bool writable = false)
    {
        if (!File.Exists(file) || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            return null;

        var link = Load(file, writable);
        var target = ReadTarget(link);
        if (!Path.IsPathFullyQualified(target)) return null;
        var full = Path.GetFullPath(target);
        if (string.Equals(full, Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) return link;
        if (!string.Equals(full, AutoStart.LegacyExe(exe), StringComparison.OrdinalIgnoreCase)) return null;
        var identity = ShortcutIdentity.Read(link);
        return string.IsNullOrEmpty(identity) || identity == ShortcutIdentity.AppId ? link : null;
    }

    private static bool PointsHere(string file, string exe) => FindOurLink(file, exe) != null;

    private static int _cachedRegistered = -1; // -1=未探测, 0=false, 1=true

    public static bool IsRegistered
    {
        get
        {
            var cached = Volatile.Read(ref _cachedRegistered);
            if (cached >= 0) return cached == 1;
            return ProbeAndCacheRegistered();
        }
    }

    internal static bool ProbeAndCacheRegistered()
    {
        try
        {
            var registered = !string.IsNullOrEmpty(Programs) && Environment.ProcessPath is { } exe &&
                (PointsHere(LinkPath, exe) || PointsHere(LegacyPath, exe));
            Volatile.Write(ref _cachedRegistered, registered ? 1 : 0);
            return registered;
        }
        catch
        {
            Volatile.Write(ref _cachedRegistered, 0);
            return false;
        }
    }

    // Preserve the old shortcut's icon, arguments and window preferences. Never
    // migrate an unrelated copy or overwrite an existing destination.
    public static void MigrateLegacyLink()
    {
        try
        {
            if (!string.IsNullOrEmpty(Programs) && Environment.ProcessPath is { } exe)
            {
                var changed = MigrateLegacyLink(Programs, exe);
                var hasLink = changed || PointsHere(LinkPath, exe);
                Volatile.Write(ref _cachedRegistered, hasLink ? 1 : 0);
                if (hasLink)
                {
                    // Windows can keep a cached icon after a same-path, in-place update.
                    ShortcutIdentity.RefreshShellItem(exe);
                    ShortcutIdentity.RefreshShellItem(LinkPath);
                }
            }
        }
        catch (Exception ex) { Diag.Log($"[start-menu] migration: {ex.GetType().Name}"); }
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            var l = Path.IsPathFullyQualified(left) ? Path.GetFullPath(left) : left.Trim();
            var r = Path.IsPathFullyQualified(right) ? Path.GetFullPath(right) : right.Trim();
            return string.Equals(l, r, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static bool MigrateLegacyLink(string programs, string exe)
    {
        var old = Path.Combine(programs, LegacyName);
        var current = Path.Combine(programs, LinkName);
        var renamed = !File.Exists(current) && PointsHere(old, exe);
        if (renamed) File.Move(old, current);

        // 早期 Shima.lnk 已改名但未写 AppID。只在原对象上补写，保留参数、图标与工作目录。
        var link = FindOurLink(current, exe, writable: true);
        if (link == null) return renamed;
        var previousTarget = ReadTarget(link);
        var retarget = !PathsEqual(previousTarget, exe);
        var iconBuffer = new char[1024];
        link.GetIconLocation(iconBuffer, iconBuffer.Length, out var iconIndex);
        var icon = new string(iconBuffer).TrimEnd('\0');
        var followsTarget = string.IsNullOrWhiteSpace(icon) ||
            (retarget && PathsEqual(icon, previousTarget));
        if (!retarget && !followsTarget && ShortcutIdentity.Read(link) == ShortcutIdentity.AppId) return renamed;
        if (retarget) link.SetPath(exe);
        if (followsTarget) link.SetIconLocation(exe, string.IsNullOrWhiteSpace(icon) ? 0 : iconIndex);
        Save(link, current);
        return true;
    }

    internal static bool RegisterIn(string programs, string exe)
    {
        if (string.IsNullOrEmpty(programs) || string.IsNullOrEmpty(exe) || !File.Exists(exe)) return false;
        var linkPath = Path.Combine(programs, LinkName);
        MigrateLegacyLink(programs, exe);
        if (!File.Exists(linkPath))
        {
            Write(linkPath, exe);
        }
        else if (FindOurLink(linkPath, exe) is null &&
                 !File.GetAttributes(linkPath).HasFlag(FileAttributes.ReparsePoint))
        {
            // 若已有 Shima.lnk 明确带有我们的 AppUserModelID（例如用户将绿色版 exe 移到了新目录），
            // 允许在显式开启时更新目标路径与默认图标，同时拒绝覆盖无关应用的快捷方式。
            var existing = Load(linkPath, writable: true);
            if (ShortcutIdentity.Read(existing) == ShortcutIdentity.AppId)
            {
                var previousTarget = ReadTarget(existing);
                var iconBuffer = new char[1024];
                existing.GetIconLocation(iconBuffer, iconBuffer.Length, out var iconIndex);
                var icon = new string(iconBuffer).TrimEnd('\0');
                var followsTarget = string.IsNullOrWhiteSpace(icon) || PathsEqual(icon, previousTarget);

                var workDirBuffer = new char[1024];
                existing.GetWorkingDirectory(workDirBuffer, workDirBuffer.Length);
                var workDir = new string(workDirBuffer).TrimEnd('\0');
                var prevDir = Path.IsPathFullyQualified(previousTarget) ? Path.GetDirectoryName(previousTarget) : null;
                var nextDir = Path.GetDirectoryName(exe);

                existing.SetPath(exe);
                if (followsTarget) existing.SetIconLocation(exe, string.IsNullOrWhiteSpace(icon) ? 0 : iconIndex);
                if (!string.IsNullOrEmpty(nextDir) &&
                    (string.IsNullOrWhiteSpace(workDir) || PathsEqual(workDir, prevDir)))
                {
                    existing.SetWorkingDirectory(nextDir);
                }
                Save(existing, linkPath);
            }
        }
        return FindOurLink(linkPath, exe) is { } link && ShortcutIdentity.Read(link) == ShortcutIdentity.AppId;
    }

    public static bool Set(bool enabled)
    {
        try
        {
            if (string.IsNullOrEmpty(Programs) || Environment.ProcessPath is not { } exe) return false;
            if (!enabled)
            {
                if (PointsHere(LinkPath, exe)) File.Delete(LinkPath);
                if (PointsHere(LegacyPath, exe)) File.Delete(LegacyPath);
                Volatile.Write(ref _cachedRegistered, 0);
                return true;
            }
            var ok = RegisterIn(Programs, exe);
            Volatile.Write(ref _cachedRegistered, ok ? 1 : 0);
            return ok;
        }
        catch { return false; }
    }

    // ================= .lnk 读写 =================
    //
    // .NET 没有内建的快捷方式 API，只能走 COM 的 IShellLink。
    // 另一条路是后期绑定 WScript.Shell —— 代码少得多，但它依赖 Windows Script Host，
    // 而那东西在不少企业策略里是被关掉的。IShellLink 是系统自带的，不会被那样挡住。

    internal static void Write(string linkPath, string targetExe)
    {
        var link = (IShellLinkW)new ShellLink();

        link.SetPath(targetExe);
        link.SetIconLocation(targetExe, 0);

        // 工作目录设成 exe 所在目录：程序自己不依赖它，
        // 但从开始菜单启动时若不设，工作目录会是 system32，
        // 之后任何相对路径的行为都会变得莫名其妙
        var dir = Path.GetDirectoryName(targetExe);
        if (!string.IsNullOrEmpty(dir)) link.SetWorkingDirectory(dir);

        Save(link, linkPath);
    }

    private static void Save(IShellLinkW link, string path)
    {
        link.SetDescription("Shima");
        ShortcutIdentity.Write(link);
        ((IPersistFile)link).Save(path, fRemember: true);
    }

    internal static IShellLinkW Load(string linkPath, bool writable = false)
    {
        var link = (IShellLinkW)new ShellLink();
        ((IPersistFile)link).Load(linkPath, writable ? STGM_READWRITE : STGM_READ);
        return link;
    }

    private static string ReadTarget(IShellLinkW link)
    {
        var buffer = new char[MAX_PATH];
        link.GetPath(buffer, buffer.Length, IntPtr.Zero, SLGP_RAWPATH);

        var end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    private const int MAX_PATH = 260;
    private const uint STGM_READ = 0;
    private const uint STGM_READWRITE = 2;
    private const uint SLGP_RAWPATH = 4;

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    internal class ShellLink { }

    /// <summary>
    /// ⚠ 方法的**声明顺序就是 vtable 顺序**，一个都不能少、不能换位 ——
    /// 用不到的也要占着位置，否则调用会跑到相邻的槽上去。
    /// </summary>
    [ComImport,
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown),
     Guid("000214F9-0000-0000-C000-000000000046")]
    internal interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszFile,
            int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszIconPath,
            int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport,
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown),
     Guid("0000010B-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        // IPersist 的那一个也要占位 —— IPersistFile 继承自它
        void GetClassID(out Guid pClassID);

        [PreserveSig] int IsDirty();

        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName,
            [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
