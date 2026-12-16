using System.Threading;

namespace Shima.Core;

/// <summary>
/// 单实例互斥锁与跨进程唤醒信号。
///
/// 解决"已有实例在后台运行或刚退出收尾时，用户点击开始菜单 / exe 毫无反应"的问题：
/// 1. 采用每用户会话隔离的 Local\ 命名空间，并兼容旧实例异常崩溃留下的 AbandonedMutexException。
/// 2. 已有实例正常运行时，二次启动不再静默退出，而是立即通过命名事件唤醒已有实例显形并置顶。
/// 3. 旧实例刚触发退出、唤醒句柄已关闭但仍在清理线程时，短暂等待接管，避免"刚退完点不开"。
/// </summary>
internal sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\Shima.SingleInstance.v1";
    public const string DefaultWakeEventName = @"Local\Shima.Wakeup.v1";
    public const string DefaultWakeAckEventName = @"Local\Shima.WakeupAck.v1";
    public const int DefaultWakeAckTimeoutMs = 400;

    private enum WakeSignalOutcome
    {
        NoSignal,
        Acknowledged,
        TimedOut,
        MutexAcquired,
    }

    private readonly string _wakeEventName;
    private readonly string _wakeAckEventName;
    private readonly Lock _gate = new();
    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _wakeEvent;
    private EventWaitHandle? _wakeAckEvent;
    private RegisteredWaitHandle? _waitRegistration;
    private SingleInstanceGuard? _legacy;
    private bool _disposed;

    public bool IsPrimaryInstance => _ownsMutex;

    private SingleInstanceGuard(string wakeEventName, string wakeAckEventName, Mutex? mutex, bool ownsMutex)
    {
        _wakeEventName = wakeEventName;
        _wakeAckEventName = wakeAckEventName;
        _mutex = mutex;
        _ownsMutex = ownsMutex;
    }

    /// <summary>
    /// 为非默认隔离桌面（如自动化测试使用的 <c>exebox-*</c>）生成带桌面后缀的内核对象名，
    /// 避免 <c>SHIMA_ALLOW_NONDEFAULT_DESKTOP=1</c> 测试实例占用或干扰用户真实 <c>Default</c> 桌面的单实例锁。
    /// </summary>
    public static string BuildScopedName(string baseName, string? desktopName)
    {
        ArgumentNullException.ThrowIfNull(baseName);

        if (string.IsNullOrWhiteSpace(desktopName) || DesktopSession.IsInteractiveDesktopName(desktopName))
            return baseName;

        var trimmed = desktopName.Trim();
        var len = Math.Min(trimmed.Length, 128);
        var sanitized = string.Create(len, trimmed, static (dst, src) =>
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var c = src[i];
                dst[i] = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_';
            }
        });

        return $"{baseName}.desk_{sanitized}";
    }

    public static SingleInstanceGuard AcquireOrSignal(
        string mutexName = DefaultMutexName,
        string wakeEventName = DefaultWakeEventName,
        int shutdownTakeoverMs = 1500,
        string? wakeAckEventName = null,
        int wakeAckTimeoutMs = DefaultWakeAckTimeoutMs)
    {
        if (mutexName == DefaultMutexName && wakeEventName == DefaultWakeEventName &&
            (string.IsNullOrWhiteSpace(wakeAckEventName) || wakeAckEventName == DefaultWakeAckEventName))
        {
            return AcquireCompatible(DesktopSession.GetCurrentDesktopName(), shutdownTakeoverMs, wakeAckTimeoutMs);
        }

        string? currentDesktop = null;
        if (string.Equals(mutexName, DefaultMutexName, StringComparison.Ordinal))
        {
            currentDesktop = DesktopSession.GetCurrentDesktopName();
            mutexName = BuildScopedName(mutexName, currentDesktop);
        }

        var isDefaultWake = string.Equals(wakeEventName, DefaultWakeEventName, StringComparison.Ordinal);
        if (isDefaultWake)
        {
            currentDesktop ??= DesktopSession.GetCurrentDesktopName();
            wakeEventName = BuildScopedName(wakeEventName, currentDesktop);
        }

        string resolvedWakeAckName;
        if (string.IsNullOrWhiteSpace(wakeAckEventName))
        {
            resolvedWakeAckName = isDefaultWake
                ? BuildScopedName(DefaultWakeAckEventName, currentDesktop ?? DesktopSession.GetCurrentDesktopName())
                : $"{wakeEventName}.ack";
        }
        else if (string.Equals(wakeAckEventName, DefaultWakeAckEventName, StringComparison.Ordinal))
        {
            currentDesktop ??= DesktopSession.GetCurrentDesktopName();
            resolvedWakeAckName = BuildScopedName(wakeAckEventName, currentDesktop);
        }
        else
        {
            resolvedWakeAckName = wakeAckEventName;
        }

        return AcquireScoped(mutexName, wakeEventName, resolvedWakeAckName, shutdownTakeoverMs, wakeAckTimeoutMs);
    }

    // 新旧两个进程都必须持有旧锁才能运行。新版本之间优先在新锁上相遇，避免发出两次唤醒。
    internal static SingleInstanceGuard AcquireCompatible(string? desktop, int shutdownTakeoverMs, int wakeAckTimeoutMs)
    {
        string Scope(string name) => BuildScopedName(name, desktop);
        var primary = AcquireScoped(Scope(DefaultMutexName), Scope(DefaultWakeEventName),
            Scope(DefaultWakeAckEventName), shutdownTakeoverMs, wakeAckTimeoutMs);
        if (!primary.IsPrimaryInstance) return primary;
        try
        {
            const string prefix = @"Local\" + LegacyIdentity.Name;
            var legacy = AcquireScoped(Scope(prefix + ".SingleInstance.v1"), Scope(prefix + ".Wakeup.v1"),
                Scope(prefix + ".WakeupAck.v1"), shutdownTakeoverMs, wakeAckTimeoutMs);
            if (legacy.IsPrimaryInstance)
            {
                primary._legacy = legacy;
                return primary;
            }
            primary.Dispose();
            return legacy;
        }
        catch
        {
            primary.Dispose();
            throw;
        }
    }

    private static SingleInstanceGuard AcquireScoped(string mutexName, string wakeEventName,
        string resolvedWakeAckName, int shutdownTakeoverMs, int wakeAckTimeoutMs)
    {
        Mutex? mutex = null;

        try
        {
            mutex = new Mutex(initiallyOwned: false, name: mutexName);

            // 1. 快速路径：无其它实例时 0ms 拿到锁
            if (TryWaitMutex(mutex, 0))
            {
                return new SingleInstanceGuard(wakeEventName, resolvedWakeAckName, mutex, ownsMutex: true);
            }

            // 2. 已有实例正在运行：发送唤醒信号并等待主实例确认（ACK）；若主实例正在退出未 ACK 且互斥锁释放，则直接接管
            var wakeOutcome = TrySignalWakeupAndAwaitAck(wakeEventName, resolvedWakeAckName, mutex, wakeAckTimeoutMs);
            if (wakeOutcome == WakeSignalOutcome.Acknowledged)
            {
                mutex.Dispose();
                return new SingleInstanceGuard(wakeEventName, resolvedWakeAckName, mutex: null, ownsMutex: false);
            }
            if (wakeOutcome == WakeSignalOutcome.MutexAcquired)
            {
                return new SingleInstanceGuard(wakeEventName, resolvedWakeAckName, mutex, ownsMutex: true);
            }

            // 3. 唤醒句柄不存在，或主实例未在超时内确认唤醒（可能正在退出收尾）：短暂等待接管互斥锁，避免双方同时退出
            if (shutdownTakeoverMs > 0 && TryWaitMutex(mutex, shutdownTakeoverMs))
            {
                return new SingleInstanceGuard(wakeEventName, resolvedWakeAckName, mutex, ownsMutex: true);
            }

            // 若等待期间旧实例刚完成早期启动并注册好唤醒句柄，再补发一次唤醒并确认
            var retryOutcome = TrySignalWakeupAndAwaitAck(wakeEventName, resolvedWakeAckName, mutex, wakeAckTimeoutMs);
            if (retryOutcome == WakeSignalOutcome.MutexAcquired)
            {
                return new SingleInstanceGuard(wakeEventName, resolvedWakeAckName, mutex, ownsMutex: true);
            }

            mutex.Dispose();
            return new SingleInstanceGuard(wakeEventName, resolvedWakeAckName, mutex: null, ownsMutex: false);
        }
        catch (UnauthorizedAccessException)
        {
            // 同会话中已有更高权限实例持有同名互斥锁：尝试唤醒后优雅退出
            mutex?.Dispose();
            TrySignalWakeup(wakeEventName);
            return new SingleInstanceGuard(wakeEventName, resolvedWakeAckName, mutex: null, ownsMutex: false);
        }
        catch
        {
            mutex?.Dispose();
            throw;
        }
    }

    /// <summary>主实例注册跨进程唤醒监听。</summary>
    public void StartListening(Action onWakeRequested)
    {
        ArgumentNullException.ThrowIfNull(onWakeRequested);
        StartListeningForAcceptance(() => { onWakeRequested(); return true; });
    }

    internal void StartListeningForAcceptance(Func<bool> onWakeRequested)
    {
        ArgumentNullException.ThrowIfNull(onWakeRequested);

        lock (_gate)
        {
            if (_disposed || !_ownsMutex || _wakeEvent is not null) return;
            _legacy?.StartListeningForAcceptance(onWakeRequested);

            // 先创建 ACK 事件再开放唤醒句柄，确保次实例只要看得到唤醒句柄就一定有对应的 ACK 通道
            _wakeAckEvent = new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: _wakeAckEventName);

            _wakeEvent = new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: _wakeEventName);

            _waitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _wakeEvent,
                (state, timedOut) =>
                {
                    if (timedOut) return;

                    EventWaitHandle? ack;
                    lock (_gate)
                    {
                        if (_disposed) return;
                        ack = _wakeAckEvent;
                    }

                    try
                    {
                        if (!((Func<bool>)state!).Invoke()) return;
                    }
                    catch (Exception ex)
                    {
                        Diag.Log($"[single-instance] 唤醒回调异常: {ex.Message}");
                        return;
                    }

                    // 回调已投递且实例尚未进入 Dispose 时才发回 ACK，防止退出过程中误让新实例提前退出
                    lock (_gate)
                    {
                        if (_disposed || ack is null || !ReferenceEquals(ack, _wakeAckEvent))
                            return;

                        try
                        {
                            ack.Set();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }
                },
                onWakeRequested,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
    }

    private static WakeSignalOutcome TrySignalWakeupAndAwaitAck(
        string wakeEventName,
        string wakeAckEventName,
        Mutex mutex,
        int wakeAckTimeoutMs)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(wakeEventName, out var wakeHandle))
                return WakeSignalOutcome.NoSignal;

            using (wakeHandle)
            {
                EventWaitHandle? ackHandle;
                try
                {
                    // 发唤醒前打开并清除残留 ACK 状态，保证只能观察到本次唤醒触发后的主实例确认
                    ackHandle = new EventWaitHandle(
                        initialState: false,
                        mode: EventResetMode.AutoReset,
                        name: wakeAckEventName);
                    ackHandle.Reset();
                }
                catch (UnauthorizedAccessException)
                {
                    // 高权限主实例创建的命名事件不可跨权限重置时，退回纯唤醒
                    return wakeHandle.Set() ? WakeSignalOutcome.Acknowledged : WakeSignalOutcome.NoSignal;
                }

                using (ackHandle)
                {
                    if (!wakeHandle.Set())
                        return WakeSignalOutcome.NoSignal;

                    var timeoutMs = Math.Max(0, wakeAckTimeoutMs);
                    try
                    {
                        // 同时等待 ACK 与互斥锁：主实例确认则退出；主实例未 ACK 就释放锁则立即接管
                        var signaled = WaitHandle.WaitAny([ackHandle, mutex], timeoutMs);
                        return signaled switch
                        {
                            0 => WakeSignalOutcome.Acknowledged,
                            1 => WakeSignalOutcome.MutexAcquired,
                            _ => WakeSignalOutcome.TimedOut,
                        };
                    }
                    catch (AbandonedMutexException ex) when (ex.MutexIndex == 1)
                    {
                        return WakeSignalOutcome.MutexAcquired;
                    }
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return TrySignalWakeup(wakeEventName) ? WakeSignalOutcome.Acknowledged : WakeSignalOutcome.NoSignal;
        }
        catch
        {
            return WakeSignalOutcome.NoSignal;
        }
    }

    public static bool TrySignalWakeup(string wakeEventName = DefaultWakeEventName)
    {
        if (string.Equals(wakeEventName, DefaultWakeEventName, StringComparison.Ordinal))
        {
            var desktop = DesktopSession.GetCurrentDesktopName();
            return SignalScoped(BuildScopedName(wakeEventName, desktop)) ||
                   SignalScoped(BuildScopedName(@"Local\" + LegacyIdentity.Name + ".Wakeup.v1", desktop));
        }

        return SignalScoped(wakeEventName);
    }

    private static bool SignalScoped(string wakeEventName)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(wakeEventName, out var existing))
                return false;

            using (existing)
            {
                return existing.Set();
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool TryWaitMutex(Mutex mutex, int timeoutMs)
    {
        try
        {
            return mutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            // 前一个实例异常崩毁未释放互斥锁；捕获该异常时当前线程已合法获得锁所有权
            return true;
        }
    }

    public void Dispose()
    {
        Mutex? mutexToRelease;
        bool owns;
        RegisteredWaitHandle? reg;
        EventWaitHandle? wake;
        EventWaitHandle? wakeAck;
        SingleInstanceGuard? legacyToDispose;

        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            reg = _waitRegistration;
            _waitRegistration = null;
            wake = _wakeEvent;
            _wakeEvent = null;
            wakeAck = _wakeAckEvent;
            _wakeAckEvent = null;

            legacyToDispose = _legacy;
            _legacy = null;

            mutexToRelease = _mutex;
            _mutex = null;
            owns = _ownsMutex;
            _ownsMutex = false;
        }

        if (reg is not null)
        {
            try { reg.Unregister(waitObject: null); } catch { }
        }

        if (wake is not null)
        {
            try { wake.Dispose(); } catch { }
        }

        if (wakeAck is not null)
        {
            try { wakeAck.Dispose(); } catch { }
        }

        if (legacyToDispose is not null)
        {
            try { legacyToDispose.Dispose(); } catch { }
        }

        if (mutexToRelease is not null)
        {
            if (owns)
            {
                try { mutexToRelease.ReleaseMutex(); } catch { }
            }
            try { mutexToRelease.Dispose(); } catch { }
        }
    }
}
