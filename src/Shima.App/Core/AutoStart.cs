using System.IO;
using Microsoft.Win32;

namespace Shima.Core;

/// <summary>
/// 开机自启，走 HKCU 的 Run 键。
///
/// 不用启动文件夹：那是个用户能看见也能随手删掉的 .lnk，状态查询还得解析快捷方式。
/// 也不用计划任务：那需要管理员权限，而这只是个托盘小程序。
/// HKCU\...\Run 不需要提权，读写都是一行。
/// </summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Shima";

    private static bool IsOurProductName(string? productName) =>
        string.Equals(productName, ValueName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(productName, LegacyIdentity.Name, StringComparison.OrdinalIgnoreCase);

    // 绿色版允许改文件名。仅识别当前路径及由同目录旧文件名迁移到标准文件名的情况。
    internal static string? LegacyExe(string exe)
    {
        if (!Path.IsPathFullyQualified(exe) ||
            !string.Equals(Path.GetFileName(exe), "Shima.exe", StringComparison.OrdinalIgnoreCase))
            return null;
        var previous = Path.Combine(Path.GetDirectoryName(exe)!, LegacyIdentity.Name + ".exe");
        if (Directory.Exists(previous)) return null;
        if (File.Exists(previous))
        {
            if (File.GetAttributes(previous).HasFlag(FileAttributes.ReparsePoint) ||
                !IsOurProductName(System.Diagnostics.FileVersionInfo.GetVersionInfo(previous).ProductName))
                return null;
        }
        return previous;
    }

    private static bool IsOurs(object? entry, string exe) => entry is string command &&
        (MatchesCommandLine(command, exe, out _) || MatchesCommandLine(command, LegacyExe(exe), out _));

    /// <summary>
    /// 判断 HKCU\...\Run\Shima 现有值是否可安全由用户显式开启自启时覆盖：
    /// 空值、指向当前位置/同目录旧文件名，或指向已移动/旧目录的本应用可执行文件均可覆盖；
    /// 若指向无关第三方程序则拒绝覆盖。
    /// </summary>
    internal static bool IsOwnedRunEntry(object? entry, string exe)
    {
        if (entry is null || IsOurs(entry, exe)) return true;
        if (entry is not string command || !TryParseCommandLine(command, out var regExe, out _))
            return false;
        if (!Path.IsPathFullyQualified(regExe)) return false;

        var fileName = Path.GetFileName(regExe);
        if (!string.Equals(fileName, "Shima.exe", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(fileName, LegacyIdentity.Name + ".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        if (Directory.Exists(regExe)) return false;
        if (!File.Exists(regExe)) return true;
        try
        {
            return !File.GetAttributes(regExe).HasFlag(FileAttributes.ReparsePoint) &&
                   IsOurProductName(System.Diagnostics.FileVersionInfo.GetVersionInfo(regExe).ProductName);
        }
        catch
        {
            return false;
        }
    }

    internal readonly record struct Plan(bool WriteRun, bool RemoveLegacy, byte[]? CopyApproval);

    internal static Plan PlanUpgrade(string exe, object? current, object? previous,
        object? currentApproval, object? previousApproval)
    {
        if (current is not null && !IsOurs(current, exe)) return default;
        var migrate = IsOurs(previous, exe);
        if (current is null && !migrate) return default;
        if (current is string command && MatchesCommandLine(command, exe, out var withArg) && withArg)
            return new(false, migrate, null);
        // Disable wins for an unclaimed destination. Never enable a user-disabled
        // entry or delete the old entry before its replacement can be read back.
        if (current is null &&
            ((previousApproval is not null && previousApproval is not byte[] { Length: > 0 }) ||
             (currentApproval is not null && currentApproval is not byte[] { Length: > 0 })))
            return default;
        var approval = current is null && IsApprovedValueEnabled(currentApproval) &&
            !IsApprovedValueEnabled(previousApproval) ? (byte[])previousApproval! : null;
        return new(true, migrate, approval);
    }

    /// <summary>
    /// 任务管理器「启动应用」页的启用 / 禁用开关不动 Run 键，而是写在这里（同名 REG_BINARY 值）。
    /// 只看 Run 键的话，用户在任务管理器里禁用之后，设置页仍显示"已开启"，但开机并不会启动。
    /// </summary>
    private const string StartupApprovedRunKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    /// <summary>
    /// 当前是否已注册。比较的是可执行文件路径本身（兼容带或不带 --autostart 参数）——
    /// 程序被移动过之后，注册表里还留着指向旧位置的项，那种情况应视为"未启用"并允许重新写入。
    /// </summary>
    public static bool IsEnabled
    {
        get
        {
            if (string.IsNullOrEmpty(Environment.ProcessPath)) return false;

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                if (key is null) return false;
                var name = key.GetValue(ValueName) == null ? LegacyIdentity.Name : ValueName;
                if (!IsOurs(key.GetValue(name), Environment.ProcessPath)) return false;

                using var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKey);
                return IsApprovedValueEnabled(approved?.GetValue(name));
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 解读 StartupApproved\Run 下的值。没有这个值（从没在任务管理器里动过）视为启用；
    /// 首字节为偶数（0x02 / 0x06）为启用，奇数（0x03 等）为禁用。
    /// </summary>
    internal static bool IsApprovedValueEnabled(object? value)
    {
        if (value is not byte[] bytes || bytes.Length == 0) return true;
        return (bytes[0] & 0x01) == 0;
    }

    /// <summary>若当前已启用自启但注册表仍为不带 --autostart 的旧格式，则静默升级为带参数命令行。</summary>
    public static void UpgradeCommandLineIfNeeded()
    {
        if (Environment.ProcessPath is not { Length: > 0 } exe) return;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key is null) return;
            var current = key.GetValue(ValueName);
            var previous = key.GetValue(LegacyIdentity.Name);
            using var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKey);
            var plan = PlanUpgrade(exe, current, previous,
                approved?.GetValue(ValueName), approved?.GetValue(LegacyIdentity.Name));
            if (plan.CopyApproval is { } disabled)
            {
                using var target = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKey, writable: true);
                if (target is null || !Equals(key.GetValue(ValueName), current) ||
                    !Equals(key.GetValue(LegacyIdentity.Name), previous)) return;
                target.SetValue(ValueName, disabled, RegistryValueKind.Binary);
                if (IsApprovedValueEnabled(target.GetValue(ValueName))) return;
            }
            if (!Equals(key.GetValue(ValueName), current) ||
                !Equals(key.GetValue(LegacyIdentity.Name), previous)) return;
            if (plan.WriteRun) key.SetValue(ValueName, CommandLine, RegistryValueKind.String);
            if (plan.RemoveLegacy && MatchesCommandLine(key.GetValue(ValueName) as string, exe, out var arg)
                && arg && Equals(key.GetValue(LegacyIdentity.Name), previous) &&
                (plan.CopyApproval is null || !IsApprovedValueEnabled(approved?.GetValue(ValueName))))
                key.DeleteValue(LegacyIdentity.Name, throwOnMissingValue: false);
        }
        catch
        {
            // 策略限制或权限不足时静默忽略
        }
    }

    /// <summary>判断本次进程启动参数是否包含 --autostart（忽略大小写）。</summary>
    public static bool IsAutoStartLaunch(string[]? args)
    {
        if (args is null || args.Length == 0) return false;
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--autostart", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>设置开机自启。返回是否达到了期望状态。</summary>
    public static bool Set(bool enabled)
    {
        if (Environment.ProcessPath is not { Length: > 0 } exe) return false;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key is null) return false;

            var current = key.GetValue(ValueName);
            var legacy = key.GetValue(LegacyIdentity.Name);
            if (!enabled)
            {
                if (current is not null && !IsOurs(current, exe) && !IsOurs(legacy, exe)) return false;
                if (IsOurs(current, exe) && Equals(key.GetValue(ValueName), current))
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                if (IsOurs(legacy, exe) && Equals(key.GetValue(LegacyIdentity.Name), legacy))
                    key.DeleteValue(LegacyIdentity.Name, throwOnMissingValue: false);
                return true;
            }

            if (!IsOwnedRunEntry(current, exe)) return false;
            if (!Equals(key.GetValue(ValueName), current)) return false;
            key.SetValue(ValueName, CommandLine, RegistryValueKind.String);

            // 任务管理器里被禁用过的话，光写 Run 键没用 —— 同时把 StartupApproved 标回启用。
            // 格式与任务管理器一致：12 字节，首字节 0x02，其余为 0（时间戳仅在禁用时有意义）。
            using var approved = Registry.CurrentUser.CreateSubKey(StartupApprovedRunKey, writable: true);
            if (approved is null) return false;
            if (!IsApprovedValueEnabled(approved.GetValue(ValueName)))
            {
                var enabledValue = new byte[12];
                enabledValue[0] = 0x02;
                approved.SetValue(ValueName, enabledValue, RegistryValueKind.Binary);
            }

            if (!IsApprovedValueEnabled(approved.GetValue(ValueName))) return false;
            if (IsOurs(legacy, exe) && Equals(key.GetValue(LegacyIdentity.Name), legacy))
                key.DeleteValue(LegacyIdentity.Name, throwOnMissingValue: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 可执行文件路径，带引号并附加 --autostart —— 路径里有空格时不加引号，
    /// 系统会把 "C:\Program Files\..." 拆成两个参数，启动直接失败。
    /// </summary>
    private static string CommandLine
    {
        get
        {
            var path = Environment.ProcessPath ?? "";
            return $"\"{path}\" --autostart";
        }
    }

    private static bool TryParseCommandLine(string? registered, out string exeToken, out bool hasAutoStartArg)
    {
        exeToken = string.Empty;
        hasAutoStartArg = false;
        if (string.IsNullOrWhiteSpace(registered))
            return false;

        var trimmed = registered.Trim();
        string remainder;

        if (trimmed.StartsWith('"'))
        {
            var closeQuote = trimmed.IndexOf('"', 1);
            if (closeQuote <= 1) return false;
            exeToken = trimmed[1..closeQuote].Trim();
            remainder = trimmed[(closeQuote + 1)..].Trim();
        }
        else
        {
            var autoStartSuffix = " --autostart";
            if (trimmed.EndsWith(autoStartSuffix, StringComparison.OrdinalIgnoreCase))
            {
                exeToken = trimmed[..^autoStartSuffix.Length].Trim();
                remainder = "--autostart";
            }
            else if (trimmed.IndexOfAny([' ', '\t']) is var firstSpace and >= 0)
            {
                exeToken = trimmed[..firstSpace].Trim();
                remainder = trimmed[(firstSpace + 1)..].Trim();
            }
            else
            {
                exeToken = trimmed;
                remainder = string.Empty;
            }
        }

        if (string.IsNullOrEmpty(exeToken))
            return false;

        if (string.IsNullOrEmpty(remainder))
        {
            hasAutoStartArg = false;
            return true;
        }

        if (string.Equals(remainder, "--autostart", StringComparison.OrdinalIgnoreCase))
        {
            hasAutoStartArg = true;
            return true;
        }

        return false;
    }

    internal static bool MatchesCommandLine(string? registered, string? processPath, out bool hasAutoStartArg)
    {
        hasAutoStartArg = false;
        if (string.IsNullOrWhiteSpace(registered) || string.IsNullOrWhiteSpace(processPath))
            return false;

        var trimmed = registered.Trim();
        if (!trimmed.StartsWith('"') && string.Equals(trimmed, processPath.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            hasAutoStartArg = false;
            return true;
        }

        if (!TryParseCommandLine(trimmed, out var exeToken, out hasAutoStartArg))
            return false;

        return string.Equals(exeToken, processPath.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
