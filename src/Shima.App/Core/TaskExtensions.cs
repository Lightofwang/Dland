using System.Threading;

namespace Shima.Core;

/// <summary>
/// 统一托管"发射后不管"（fire-and-forget）异步任务的异常观测：
/// 对已完成且成功或已取消的任务零分配快速返回；仅在发生故障时读取
/// <see cref="Task.Exception"/> 防止泄漏 <see cref="TaskScheduler.UnobservedTaskException"/>，
/// 并把真实异常写入 <see cref="Diag.Log"/> 留下可诊断证据，绝不无声吞错。
/// </summary>
public static class TaskExtensions
{
    private static Action<string>? _logHookForTest;

    /// <summary>供离线回归测试捕获诊断输出，避免写盘或污染真实 Diag 状态。</summary>
    internal static Action<string>? LogHookForTest
    {
        get => Volatile.Read(ref _logHookForTest);
        set => Volatile.Write(ref _logHookForTest, value);
    }

    /// <summary>
    /// 观察 fire-and-forget <see cref="Task"/> 的异常并记录诊断上下文；
    /// 取消异常（<see cref="OperationCanceledException"/>）视作正常生命周期收尾，只标记已观测而不刷错误日志。
    /// </summary>
    public static void SafeFireAndForget(this Task? task, string context)
    {
        if (task is null) return;

        // 已成功或已取消的任务不会触发 UnobservedTaskException，直接返回以避免额外委托/任务分配
        if (task.IsCompletedSuccessfully || task.IsCanceled) return;

        if (task.IsFaulted)
        {
            ObserveFaultedTask(task, context);
            return;
        }

        _ = task.ContinueWith(
            static (faultedTask, state) => ObserveFaultedTask(faultedTask, state as string),
            context,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void ObserveFaultedTask(Task faultedTask, string? context)
    {
        // 先读取 .Exception 将异常标记为已观测，确保哪怕全是取消异常也不会触发 UnobservedTaskException
        var agg = faultedTask.Exception;
        if (agg is null) return;

        try
        {
            var label = string.IsNullOrWhiteSpace(context) ? "unknown" : context;
            var flattened = agg.Flatten();

            foreach (var ex in flattened.InnerExceptions)
            {
                if (ex is OperationCanceledException)
                    continue;

                var line = $"[async] {label}: {ex.GetType().Name} - {ex.Message}";
                System.Diagnostics.Debug.WriteLine(line);
                Diag.Log(line);
                Volatile.Read(ref _logHookForTest)?.Invoke(line);
            }
        }
        catch
        {
            // 日志格式化或测试钩子异常不得逃逸到 ContinueWith 导致新的未观察异常
        }
    }
}
