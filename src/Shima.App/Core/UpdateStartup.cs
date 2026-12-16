using System.Diagnostics;

namespace Shima.Core;

public sealed partial class UpdateService
{
    private const string StartupReadyArg = "--update-ready";
    private const int StartupTimeoutMs = 90_000;

    // 事件由更新助手创建，只在本次启动的两个进程间使用。助手就是刚下载的新版，
    // 因此升级前的旧版无需了解确认协议，也无需在磁盘上遗留确认文件。
    private static string ReadyEventName(Guid id) => $@"Local\Shima.UpdateReady.{id:N}";

    internal static bool ConfirmUpdateStartup(string[] args)
    {
        var index = Array.IndexOf(args, StartupReadyArg);
        if (index < 0 || index + 1 >= args.Length || !Guid.TryParseExact(args[index + 1], "N", out var id))
            return false;

        try
        {
            using var ready = EventWaitHandle.OpenExisting(ReadyEventName(id));
            if (!ready.Set()) return false;
            QueueUpdateCleanup(args);
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log($"[update] 启动确认不可用: {ex.GetType().Name}");
            return false;
        }
    }

    private enum StartupResult { Ready, LaunchFailed, Exited, TimedOut, StillRunning, Unknown }

    // 离线测试仅模拟子进程的存活和退出，仍走同一个命名事件、等待和回滚逻辑。
    internal sealed record StartupProbe(Func<bool> HasExited, Func<bool> StopAndWait, int TimeoutMs);

    private static StartupResult LaunchAndWaitForStartup(
        string exePath, string[] args, bool fallback,
        Func<string, string[], bool>? launchOverride, StartupProbe? probeOverride)
    {
        var id = Guid.NewGuid();
        string[] startupArgs = [.. args, StartupReadyArg, id.ToString("N")];
        var started = false;
        try
        {
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyEventName(id), out var created);
            if (!created) return StartupResult.LaunchFailed;

            if (launchOverride is not null)
            {
                started = TryInvokeLaunch(exePath, startupArgs, launchOverride);
                if (!started) return StartupResult.LaunchFailed;
                return WaitForStartup(ready, probeOverride ?? new StartupProbe(() => false, () => false, 0));
            }

            using var child = StartUpdatedProcess(exePath, startupArgs, fallback);
            if (child is null) return StartupResult.LaunchFailed;
            started = true;
            return WaitForStartup(ready, new StartupProbe(
                () => child.HasExited,
                () =>
                {
                    // 只使用本次 Process.Start 返回的句柄。绝不能按进程名或外部传入的 PID 结束进程。
                    if (!child.HasExited) child.Kill();
                    return child.WaitForExit(FileUnlockRetryMs);
                },
                StartupTimeoutMs));
        }
        catch (Exception ex)
        {
            Diag.Log($"[update-apply] 等待更新启动确认异常: {ex.GetType().Name}");
            // 句柄或等待异常不能证明子进程已退出。
            return started ? StartupResult.Unknown : StartupResult.LaunchFailed;
        }
    }

    private static Process? StartUpdatedProcess(string exePath, string[] args, bool fallback)
    {
        var child = StartProcessWithArgs(exePath, args);
        if (child is not null || !fallback) return child;

        Thread.Sleep(350);
        // 必须持有子进程句柄才能判断其是否仍在运行。ShellExecute 仅用于已回滚的旧版。
        return StartProcessWithArgs(exePath, args);
    }

    private static StartupResult WaitForStartup(EventWaitHandle ready, StartupProbe child)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (child.HasExited()) return StartupResult.Exited;
            var remaining = Math.Max(0L, child.TimeoutMs - sw.ElapsedMilliseconds);
            if (ready.WaitOne((int)Math.Min(remaining, 100)))
                return child.HasExited() ? StartupResult.Exited : StartupResult.Ready;
            if (sw.ElapsedMilliseconds >= child.TimeoutMs) break;
        }

        if (child.HasExited()) return StartupResult.Exited;
        if (ready.WaitOne(0)) return child.HasExited() ? StartupResult.Exited : StartupResult.Ready;
        try
        {
            if (child.StopAndWait()) return StartupResult.TimedOut;
        }
        catch (Exception ex)
        {
            Diag.Log($"[update-apply] 等待未确认启动的新版退出异常: {ex.GetType().Name}");
        }
        return child.HasExited() ? StartupResult.TimedOut : StartupResult.StillRunning;
    }
}
