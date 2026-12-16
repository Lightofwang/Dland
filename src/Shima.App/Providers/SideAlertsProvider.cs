using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;

namespace Shima.Providers;

/// <summary>
/// 浏览器下载完成轻提示记录。
/// </summary>
public sealed record DownloadCompletedEvent(string FullPath, string FileName, bool IsDirectFile = false);

/// <summary>
/// 右侧快捷状态轻提示源（零第三方依赖、全事件驱动、闲时 0% CPU）：
/// <list type="bullet">
///   <item><b>#1 大写锁定 &amp; 麦克风静音</b>：轻量 <c>WH_KEYBOARD_LL</c> 仅过滤 <c>VK_CAPITAL</c>，配合 WASAPI <c>eCapture</c> 端点音量回调监听硬件/系统麦克风静音。</item>
///   <item><b>#3 屏幕亮度调节</b>：<c>PowerSettingRegisterNotification(GUID_VIDEO_CURRENT_MONITOR_BRIGHTNESS)</c> 原生事件回调，零 WMI、零轮询。</item>
///   <item><b>#7 浏览器下载完成</b>：<c>FileSystemWatcher</c> 监听用户 <c>Downloads</c> 目录，识别临时文件转正与直落文件并支持点击定位。</item>
///   <item><b>#8 省电模式切换回执</b>：复用 <see cref="PowerSaverService"/> 状态流。</item>
/// </list>
/// 本 Provider 不抢占主岛槽位，所有事件交由 <c>IslandWindow</c> 统一右侧横幅协调器渲染，
/// 并接入系统通知开关（<c>Id = "side-alerts"</c>）支持随时热启停。
/// </summary>
public sealed class SideAlertsProvider : IIslandProvider, IDisposable
{
    public const string ProviderKey = "side-alerts";

    // GUID_VIDEO_CURRENT_MONITOR_BRIGHTNESS
    private static readonly Guid GuidVideoCurrentMonitorBrightness = new("aded5e82-b909-4619-9949-f5d71dac0bcb");

    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int VkCapital = 0x14;
    private const uint DeviceNotifyCallback = 2;

    private static readonly TimeSpan MicRegisterGrace = TimeSpan.FromMilliseconds(180);

    private readonly object _gate = new();
    private readonly Lock _lifecycleGate = new();
    private readonly Lock _rootGate = new();
    private readonly HashSet<Delegate> _rootedDelegates = new();
    private readonly PowerProvider? _powerProvider;
    private readonly string? _downloadsDirOverride;
    private readonly Func<DateTime> _clock;
    private readonly bool _enableNativeHooks;
    private readonly bool _enableMicWatcher;
    private readonly ISideAlertsNative _native;
    private readonly Dispatcher? _hookDispatcherOverride;

    // 独立纯状态过滤器（既负责去抖/基线抑制，又可直接单测）
    private readonly ToggleEdgeFilter _capsFilter = new();
    private readonly ToggleEdgeFilter _micMuteFilter = new();
    private readonly ToggleEdgeFilter _powerSaverFilter = new();
    private readonly BrightnessEdgeFilter _brightnessFilter = new();
    private readonly DownloadCompletionFilter _downloadFilter;

    // #1a CapsLock 低层键盘钩子
    private LowLevelKeyboardProc? _kbProc;
    private IntPtr _kbHook;
    private Dispatcher? _hookDispatcher;
    private long _hookGeneration;

    // #1b WASAPI 采集端点（麦克风）静音回调
    private AudioInterop.IMMDeviceEnumerator? _micEnumerator;
    private AudioInterop.IAudioEndpointVolume? _micEndpoint;
    private MicVolumeCallback? _micCallback;
    private MicDeviceNotificationClient? _micDeviceClient;
    private long _micArmedTicks;
    private long _micGeneration;
    private int _micRebindPending;
    private int _micRebindRunning;

    // #3 屏幕亮度 PowerSettingRegisterNotification
    private DeviceNotifyCallbackRoutine? _brightnessCallback;
    private IntPtr _brightnessSub;

    // #7 Downloads 目录 FileSystemWatcher
    private FileSystemWatcher? _downloadsWatcher;
    private readonly Func<string?>? _downloadsResolver;
    private Microsoft.Win32.RegistryKey? _downloadsKey;
    private AutoResetEvent? _downloadsSignal;
    private RegisteredWaitHandle? _downloadsWait;
    private System.Threading.Timer? _downloadsRetry;

    // #8 省电模式状态回执
    private Action<PowerSaverState>? _powerSaverHandler;

    private volatile bool _active;
    private volatile bool _disposed;

    public SideAlertsProvider(PowerProvider? powerProvider = null)
        : this(powerProvider, downloadsDirOverride: null, clock: null, enableNativeHooks: true)
    {
    }

    internal SideAlertsProvider(
        PowerProvider? powerProvider,
        string? downloadsDirOverride,
        Func<DateTime>? clock,
        bool enableNativeHooks)
        : this(powerProvider, downloadsDirOverride, clock, enableNativeHooks, native: null, hookDispatcherOverride: null, enableMicWatcher: true)
    {
    }

    internal SideAlertsProvider(
        PowerProvider? powerProvider,
        string? downloadsDirOverride,
        Func<DateTime>? clock,
        bool enableNativeHooks,
        ISideAlertsNative? native,
        Dispatcher? hookDispatcherOverride = null,
        bool enableMicWatcher = true,
        Func<string?>? downloadsResolver = null)
    {
        _powerProvider = powerProvider;
        _downloadsDirOverride = downloadsDirOverride;
        _downloadsResolver = downloadsResolver;
        _clock = clock ?? (() => DateTime.UtcNow);
        _enableNativeHooks = enableNativeHooks;
        _enableMicWatcher = enableMicWatcher;
        _native = native ?? Win32SideAlertsNative.Instance;
        _hookDispatcherOverride = hookDispatcherOverride;
        _downloadFilter = new DownloadCompletionFilter(_clock);
    }

    public string Id => ProviderKey;

    /// <summary>本 Provider 仅驱动右侧边弹轻提示，不发布主岛活动。</summary>
    public event Action<IslandActivity?>? ActivityChanged
    {
        add { }
        remove { }
    }

    public event Action<bool>? CapsLockChanged;
    public event Action<bool>? MicMuteChanged;
    public event Action<int>? BrightnessChanged;
    public event Action<DownloadCompletedEvent>? DownloadCompleted;
    public event Action<bool>? PowerSaverToggled;

    internal bool IsActive => _active;

    public Task StartAsync()
    {
        lock (_lifecycleGate)
        {
            DetachedResources detached;
            lock (_gate)
            {
                if (_disposed) return Task.CompletedTask;
                detached = DetachCoreLocked();
            }

            CleanupDetachedResources(detached);

            lock (_gate)
            {
                if (_disposed) return Task.CompletedTask;
                _active = true;

                _capsFilter.Reset();
                _micMuteFilter.Reset();
                _powerSaverFilter.Reset();
                _brightnessFilter.Reset();
                _downloadFilter.Reset();

                if (_powerProvider?.PowerSaver is { } saver)
                {
                    _powerSaverFilter.Seed(saver.IsActive);
                    _powerSaverHandler = OnPowerSaverStateChanged;
                    saver.StateChanged += _powerSaverHandler;
                }

                WatchDownloadsLocationLocked();
                StartDownloadsWatcherLocked();

                if (_enableNativeHooks)
                {
                    StartCapsLockHookLocked();
                    if (_enableMicWatcher)
                        StartMicMuteWatcherLocked();
                    StartBrightnessWatcherLocked();
                }
            }
        }

        return Task.CompletedTask;
    }

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            DetachedResources detached;
            lock (_gate)
            {
                detached = DetachCoreLocked();
            }

            CleanupDetachedResources(detached);
        }
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            DetachedResources detached;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                detached = DetachCoreLocked();
            }

            CleanupDetachedResources(detached);
        }
    }

    private readonly record struct DetachedResources(
        PowerSaverService? PowerSaver,
        Action<PowerSaverState>? PowerSaverHandler,
        FileSystemWatcher? DownloadsWatcher,
        IntPtr KbHook,
        LowLevelKeyboardProc? KbProc,
        Dispatcher? KbDispatcher,
        AudioInterop.IAudioEndpointVolume? MicEndpoint,
        MicVolumeCallback? MicCallback,
        AudioInterop.IMMDeviceEnumerator? MicEnumerator,
        MicDeviceNotificationClient? MicDeviceClient,
        IntPtr BrightnessSub,
        DeviceNotifyCallbackRoutine? BrightnessCallback);

    private DetachedResources DetachCoreLocked()
    {
        _active = false;
        _hookGeneration++;
        _micGeneration++;
        Interlocked.Exchange(ref _micRebindPending, 0);
        Interlocked.Exchange(ref _micArmedTicks, 0);

        var powerSaver = _powerProvider?.PowerSaver;
        var powerSaverHandler = _powerSaverHandler;
        _powerSaverHandler = null;

        _downloadsWait?.Unregister(null);
        _downloadsWait = null;
        _downloadsKey?.Dispose();
        _downloadsKey = null;
        _downloadsSignal?.Dispose();
        _downloadsSignal = null;
        _downloadsRetry?.Dispose();
        _downloadsRetry = null;
        var downloadsWatcher = _downloadsWatcher;
        _downloadsWatcher = null;

        // 先摘除句柄与 Dispatcher，托管回调委托保留在 _rootedDelegates 与字段中，
        // 直到对应 Win32 反注册真正返回后再安全释放，杜绝 CallbackOnCollectedDelegate。
        var kbHook = _kbHook;
        var kbProc = _kbProc;
        var kbDispatcher = Volatile.Read(ref _hookDispatcher);
        _kbHook = IntPtr.Zero;
        Volatile.Write(ref _hookDispatcher, null);

        var micEndpoint = _micEndpoint;
        var micCallback = _micCallback;
        _micEndpoint = null;
        _micCallback = null;

        var micEnumerator = _micEnumerator;
        var micDeviceClient = _micDeviceClient;
        _micEnumerator = null;
        _micDeviceClient = null;

        var brightnessSub = _brightnessSub;
        var brightnessCallback = _brightnessCallback;
        _brightnessSub = IntPtr.Zero;

        return new DetachedResources(
            powerSaver,
            powerSaverHandler,
            downloadsWatcher,
            kbHook,
            kbProc,
            kbDispatcher,
            micEndpoint,
            micCallback,
            micEnumerator,
            micDeviceClient,
            brightnessSub,
            brightnessCallback);
    }

    private void CleanupDetachedResources(DetachedResources d)
    {
        if (d.PowerSaver is not null && d.PowerSaverHandler is not null)
        {
            try { d.PowerSaver.StateChanged -= d.PowerSaverHandler; } catch { }
        }

        DisposeDownloadsWatcher(d.DownloadsWatcher);
        UnhookCapsLock(d.KbHook, d.KbProc, d.KbDispatcher);
        DisposeMicWatcher(d.MicEndpoint, d.MicCallback, d.MicEnumerator, d.MicDeviceClient);
        UnregisterBrightnessWatcher(d.BrightnessSub, d.BrightnessCallback);
    }

    private void TrackDelegateRoot(Delegate callback)
    {
        lock (_rootGate) _rootedDelegates.Add(callback);
    }

    private void ReleaseDelegateRoot(Delegate callback)
    {
        lock (_rootGate) _rootedDelegates.Remove(callback);
    }

    private void ReleaseKeyboardCallbackRoot(LowLevelKeyboardProc proc)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_kbProc, proc))
                _kbProc = null;
        }
        ReleaseDelegateRoot(proc);
    }

    private void ReleaseBrightnessCallbackRoot(DeviceNotifyCallbackRoutine callback)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_brightnessCallback, callback))
                _brightnessCallback = null;
        }
        ReleaseDelegateRoot(callback);
    }

    // ================= #1a CapsLock 低层钩子 =================

    private void StartCapsLockHookLocked()
    {
        try
        {
            _capsFilter.Seed(_native.ReadCapsLockOn());

            var dispatcher = _hookDispatcherOverride ?? Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            var gen = _hookGeneration;
            Volatile.Write(ref _hookDispatcher, dispatcher);
            var install = new Action(() =>
            {
                lock (_gate)
                {
                    if (!_active || _disposed || _hookGeneration != gen || _kbHook != IntPtr.Zero) return;
                    LowLevelKeyboardProc proc = OnLowLevelKeyboard;
                    TrackDelegateRoot(proc);
                    _kbProc = proc;

                    var hook = _native.SetLowLevelKeyboardHook(proc);
                    if (hook != IntPtr.Zero)
                    {
                        _kbHook = hook;
                    }
                    else
                    {
                        if (ReferenceEquals(_kbProc, proc)) _kbProc = null;
                        ReleaseDelegateRoot(proc);
                    }
                }
            });

            if (dispatcher.CheckAccess())
                install();
            else
                _ = dispatcher.BeginInvoke(DispatcherPriority.Background, install);
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] CapsLock hook start failed: {ex.GetType().Name}");
        }
    }

    private void UnhookCapsLock(IntPtr hook, LowLevelKeyboardProc? proc, Dispatcher? dispatcher)
    {
        if (hook == IntPtr.Zero)
        {
            if (proc is not null)
                ReleaseKeyboardCallbackRoot(proc);
            return;
        }

        var unhooked = 0;

        void UnhookOnce()
        {
            if (Interlocked.Exchange(ref unhooked, 1) != 0) return;
            try
            {
                _native.UnhookWindowsHookEx(hook);
            }
            catch
            {
            }
            finally
            {
                GC.KeepAlive(proc);
                if (proc is not null)
                    ReleaseKeyboardCallbackRoot(proc);
            }
        }

        try
        {
            if (dispatcher is not null
                && !dispatcher.HasShutdownStarted
                && !dispatcher.HasShutdownFinished
                && !dispatcher.CheckAccess())
            {
                // 跨线程卸载须由安装钩子的 Dispatcher 串行执行，且闭包强持有 proc 直至 Unhook 返回；
                // 若 Dispatcher 在派发前终止导致操作被取消，由 Aborted 回退同步卸载并释放委托根。
                var op = dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(UnhookOnce));
                op.Aborted += (_, _) => UnhookOnce();
                if (op.Status == DispatcherOperationStatus.Aborted)
                    UnhookOnce();
            }
            else
            {
                UnhookOnce();
            }
        }
        catch
        {
            UnhookOnce();
        }
    }

    private IntPtr OnLowLevelKeyboard(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && lParam != IntPtr.Zero && _active && !_disposed)
            {
                var msg = unchecked((int)wParam.ToInt64());
                if (msg is WmKeyDown or WmKeyUp or WmSysKeyDown or WmSysKeyUp)
                {
                    var vkCode = _native.ReadVirtualKeyCode(lParam);
                    if (vkCode == VkCapital)
                    {
                        var dispatcher = Volatile.Read(ref _hookDispatcher);
                        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                        {
                            _ = dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(CheckCapsLockFromSystem));
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] CapsLock hook callback error: {ex.GetType().Name}");
        }

        try
        {
            return _native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private void CheckCapsLockFromSystem()
    {
        if (!_active || _disposed) return;
        try
        {
            var isOn = _native.ReadCapsLockOn();
            if (_capsFilter.TryAccept(isOn))
                SafeInvoke(CapsLockChanged, isOn, nameof(CapsLockChanged));
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] CheckCapsLock error: {ex.GetType().Name}");
        }
    }

    private static bool ReadCapsLockOn() => (GetKeyState(VkCapital) & 0x0001) != 0;

    // ================= #1b 麦克风静音 WASAPI 回调 =================

    private void StartMicMuteWatcherLocked()
    {
        try
        {
            var gen = ++_micGeneration;
            var enumerator = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
            _micEnumerator = enumerator;

            var client = new MicDeviceNotificationClient(this, gen);
            if (enumerator.RegisterEndpointNotificationCallback(client) == 0)
                _micDeviceClient = client;

            BindMicEndpointLocked(enumerator);
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] Mic mute watcher start failed: {ex.GetType().Name}");
            StopMicMuteWatcherLocked();
        }
    }

    private void BindMicEndpointLocked(AudioInterop.IMMDeviceEnumerator enumerator)
    {
        UnbindMicEndpointLocked();

        if (enumerator.GetDefaultAudioEndpoint(AudioInterop.ECapture, AudioInterop.EConsole, out var device) != 0
            || device is null)
        {
            return;
        }

        try
        {
            var iid = typeof(AudioInterop.IAudioEndpointVolume).GUID;
            if (device.Activate(ref iid, AudioInterop.CLSCTX_ALL, IntPtr.Zero, out var obj) != 0
                || obj is not AudioInterop.IAudioEndpointVolume ep)
            {
                return;
            }

            if (ep.GetMute(out var initialMuted) == 0)
                _micMuteFilter.Seed(initialMuted);

            var cb = new MicVolumeCallback(this);
            if (ep.RegisterControlChangeNotify(cb) == 0)
            {
                _micEndpoint = ep;
                _micCallback = cb;
                Interlocked.Exchange(ref _micArmedTicks, Stopwatch.GetTimestamp());
            }
            else
            {
                try { Marshal.ReleaseComObject(ep); } catch { }
            }
        }
        finally
        {
            try { Marshal.ReleaseComObject(device); } catch { }
        }
    }

    private void UnbindMicEndpointLocked()
    {
        if (_micEndpoint is not null)
        {
            try
            {
                if (_micCallback is not null)
                    _micEndpoint.UnregisterControlChangeNotify(_micCallback);
            }
            catch { }

            try { Marshal.ReleaseComObject(_micEndpoint); } catch { }
            _micEndpoint = null;
        }

        _micCallback = null;
    }

    private static void DisposeMicWatcher(
        AudioInterop.IAudioEndpointVolume? endpoint,
        MicVolumeCallback? callback,
        AudioInterop.IMMDeviceEnumerator? enumerator,
        MicDeviceNotificationClient? deviceClient)
    {
        if (endpoint is not null)
        {
            try
            {
                if (callback is not null)
                    endpoint.UnregisterControlChangeNotify(callback);
            }
            catch { }

            try { Marshal.ReleaseComObject(endpoint); } catch { }
        }

        GC.KeepAlive(callback);

        if (enumerator is not null)
        {
            try
            {
                if (deviceClient is not null)
                    enumerator.UnregisterEndpointNotificationCallback(deviceClient);
            }
            catch { }

            try { Marshal.ReleaseComObject(enumerator); } catch { }
        }

        GC.KeepAlive(deviceClient);
    }

    private void StopMicMuteWatcherLocked()
    {
        var ep = _micEndpoint;
        var cb = _micCallback;
        var en = _micEnumerator;
        var dc = _micDeviceClient;
        _micEndpoint = null;
        _micCallback = null;
        _micEnumerator = null;
        _micDeviceClient = null;
        DisposeMicWatcher(ep, cb, en, dc);
    }

    private void ScheduleMicRebind(long generation)
    {
        if (!_active || _disposed) return;
        Interlocked.Exchange(ref _micRebindPending, 1);
        if (Interlocked.CompareExchange(ref _micRebindRunning, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                while (Interlocked.Exchange(ref _micRebindPending, 0) == 1)
                {
                    lock (_gate)
                    {
                        if (!_active || _disposed || _micGeneration != generation || _micEnumerator is null)
                            return;

                        try { BindMicEndpointLocked(_micEnumerator); } catch { }
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _micRebindRunning, 0);
                if (Volatile.Read(ref _micRebindPending) == 1 && _active && !_disposed)
                    ScheduleMicRebind(generation);
            }
        });
    }

    private void OnMicEndpointVolumeNotify(bool muted)
    {
        if (!_active || _disposed) return;

        var armed = Interlocked.Read(ref _micArmedTicks);
        if (armed > 0)
        {
            var elapsedMs = (Stopwatch.GetTimestamp() - armed) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs < MicRegisterGrace.TotalMilliseconds)
            {
                _micMuteFilter.Seed(muted);
                return;
            }
        }

        if (_micMuteFilter.TryAccept(muted))
            SafeInvoke(MicMuteChanged, muted, nameof(MicMuteChanged));
    }

    private sealed class MicVolumeCallback(SideAlertsProvider owner) : AudioInterop.IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr notifyData)
        {
            if (notifyData == IntPtr.Zero) return 0;
            try
            {
                var data = Marshal.PtrToStructure<AudioInterop.AudioVolumeNotificationData>(notifyData);
                owner.OnMicEndpointVolumeNotify(data.Muted);
            }
            catch
            {
            }
            return 0;
        }
    }

    private sealed class MicDeviceNotificationClient(SideAlertsProvider owner, long generation)
        : AudioInterop.IMMNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState) => 0;
        public int OnDeviceAdded(string pwstrDeviceId) => 0;
        public int OnDeviceRemoved(string pwstrDeviceId) => 0;
        public int OnPropertyValueChanged(string pwstrDeviceId, AudioInterop.PropertyKey key) => 0;

        public int OnDefaultDeviceChanged(int flow, int role, string? pwstrDefaultDeviceId)
        {
            if (flow == AudioInterop.ECapture && role == AudioInterop.EConsole)
                owner.ScheduleMicRebind(generation);
            return 0;
        }
    }

    // ================= #3 屏幕亮度 PowerSettingRegisterNotification =================

    private void StartBrightnessWatcherLocked()
    {
        DeviceNotifyCallbackRoutine? cb = null;
        try
        {
            cb = OnBrightnessPowerSettingCallback;
            TrackDelegateRoot(cb);
            _brightnessCallback = cb;

            if (_native.TryRegisterBrightness(cb, out var handle) && handle != IntPtr.Zero)
            {
                _brightnessSub = handle;
            }
            else
            {
                if (ReferenceEquals(_brightnessCallback, cb)) _brightnessCallback = null;
                ReleaseDelegateRoot(cb);
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] Brightness watcher start failed: {ex.GetType().Name}");
            if (cb is not null)
            {
                if (ReferenceEquals(_brightnessCallback, cb)) _brightnessCallback = null;
                ReleaseDelegateRoot(cb);
            }
            _brightnessSub = IntPtr.Zero;
        }
    }

    private void UnregisterBrightnessWatcher(IntPtr handle, DeviceNotifyCallbackRoutine? callback)
    {
        try
        {
            if (handle != IntPtr.Zero)
                _native.UnregisterBrightness(handle);
        }
        catch
        {
        }
        finally
        {
            if (callback is not null)
            {
                GC.KeepAlive(callback);
                ReleaseBrightnessCallbackRoot(callback);
            }
        }
    }

    private uint OnBrightnessPowerSettingCallback(IntPtr context, uint type, IntPtr settingPtr)
    {
        if (!_active || _disposed || settingPtr == IntPtr.Zero) return 0;

        try
        {
            if (TryReadPowerBroadcastBrightness(settingPtr, out var pct)
                && _brightnessFilter.TryAccept(pct, out var accepted))
            {
                SafeInvoke(BrightnessChanged, accepted, nameof(BrightnessChanged));
            }
        }
        catch
        {
        }

        return 0;
    }

    internal static bool TryReadPowerBroadcastBrightness(IntPtr settingPtr, out int percent)
    {
        percent = 0;
        if (settingPtr == IntPtr.Zero) return false;

        // POWERBROADCAST_SETTING: Guid (16B) + DWORD DataLength (4B) + Data[DataLength]
        var dataLen = Marshal.ReadInt32(settingPtr, 16);
        int raw;
        if (dataLen >= 4)
            raw = Marshal.ReadInt32(settingPtr, 20);
        else if (dataLen >= 1)
            raw = Marshal.ReadByte(settingPtr, 20);
        else
            return false;

        if (raw < 0 || raw > 100) return false;
        percent = raw;
        return true;
    }

    // ================= #7 Downloads 目录下载完成监听 =================

    // 目录迁移时即使原目录仍存在也要切换。先注册变更通知，再解析当前路径，避免漏掉并发写入。
    private void WatchDownloadsLocationLocked()
    {
        if (!string.IsNullOrWhiteSpace(_downloadsDirOverride) || _downloadsResolver is not null) return;
        try
        {
            _downloadsKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (_downloadsKey is null) return;
            _downloadsSignal = new AutoResetEvent(false);
            if (!ArmDownloadsLocationLocked()) return;
            _downloadsWait = ThreadPool.RegisterWaitForSingleObject(_downloadsSignal, (state, _) =>
            {
                lock (_gate)
                {
                    if (!_active || !ReferenceEquals(state, _downloadsSignal)) return;
                    ArmDownloadsLocationLocked();
                }
                RefreshDownloadsWatcher();
            }, _downloadsSignal, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] Downloads location listener unavailable: {ex.GetType().Name}");
        }
    }

    private bool ArmDownloadsLocationLocked()
    {
        const uint threadAgnostic = 0x10000000;
        return PrivacyRegistryInterop.RegNotifyChangeKeyValue(_downloadsKey!.Handle, false,
            PrivacyRegistryInterop.REG_NOTIFY_CHANGE_LAST_SET | threadAgnostic,
            _downloadsSignal!.SafeWaitHandle, true) == 0;
    }

    internal void RefreshDownloadsWatcher(FileSystemWatcher? failedWatcher = null)
    {
        FileSystemWatcher? previous;
        lock (_gate)
        {
            if (!_active || _disposed) return;
            previous = _downloadsWatcher;
            if (failedWatcher is not null && !ReferenceEquals(previous, failedWatcher)) return;
            if (failedWatcher is null && previous is not null &&
                string.Equals(previous.Path, ResolveDownloadsDirectory(_downloadsDirOverride, _downloadsResolver),
                    StringComparison.OrdinalIgnoreCase)) return;

            _downloadsWatcher = null;
            StartDownloadsWatcherLocked();
        }
        DisposeDownloadsWatcher(previous);
    }

    private void StartDownloadsWatcherLocked()
    {
        _downloadsRetry?.Dispose();
        _downloadsRetry = null;
        FileSystemWatcher? watcher = null;
        try
        {
            var dir = ResolveDownloadsDirectory(_downloadsDirOverride, _downloadsResolver);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

            watcher = new FileSystemWatcher(dir)
            {
                NotifyFilter = NotifyFilters.FileName,
                IncludeSubdirectories = false,
                InternalBufferSize = 16 * 1024,
            };
            watcher.Renamed += OnDownloadsRenamed;
            watcher.Created += OnDownloadsCreated;
            watcher.Error += OnDownloadsWatcherError;
            _downloadsWatcher = watcher;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            _downloadsWatcher = null;
            DisposeDownloadsWatcher(watcher);
            Diag.Log($"[side-alerts] Downloads watcher start failed: {ex.GetType().Name}");
        }
        finally
        {
            // 迁移过程中目标可能尚未可用，恢复监听后停止重试。
            if (_downloadsWatcher is null && string.IsNullOrWhiteSpace(_downloadsDirOverride))
                _downloadsRetry = new System.Threading.Timer(_ => RefreshDownloadsWatcher(), null, 15000, Timeout.Infinite);
        }
    }

    private void DisposeDownloadsWatcher(FileSystemWatcher? watcher)
    {
        if (watcher is null) return;
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Renamed -= OnDownloadsRenamed;
            watcher.Created -= OnDownloadsCreated;
            watcher.Error -= OnDownloadsWatcherError;
            watcher.Dispose();
        }
        catch
        {
        }
    }

    private bool IsCurrentWatcher(object sender) =>
        _active && !_disposed && ReferenceEquals(sender, Volatile.Read(ref _downloadsWatcher));

    private void OnDownloadsRenamed(object sender, RenamedEventArgs e)
    {
        if (!IsCurrentWatcher(sender)) return;
        try
        {
            if (_downloadFilter.TryAcceptRename(e.OldFullPath, e.FullPath, out var ev) && IsCurrentWatcher(sender))
                SafeInvoke(DownloadCompleted, ev, nameof(DownloadCompleted));
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] Downloads renamed callback error: {ex.GetType().Name}");
        }
    }

    private void OnDownloadsCreated(object sender, FileSystemEventArgs e)
    {
        if (!IsCurrentWatcher(sender) || DownloadCompletionFilter.IsIgnoredOrTempFileName(e.Name)) return;
        _ = CheckCreatedFileAsync(sender, e.FullPath);
    }

    private async Task CheckCreatedFileAsync(object sender, string path)
    {
        try
        {
            // 只对该次新增文件做有限复查。写入者仍持有句柄时即使预分配了全部空间也不能提示。
            var file = new FileInfo(path);
            for (int attempt = 0; attempt < 180 && IsCurrentWatcher(sender); attempt++)
            {
                file.Refresh();
                if (!file.Exists) return;
                var before = (file.Length, file.LastWriteTimeUtc);
                await Task.Delay(attempt < 10 ? 750 : 3000).ConfigureAwait(false);
                if (!IsCurrentWatcher(sender)) return;
                file.Refresh();
                if (!file.Exists) return;
                if (before != (file.Length, file.LastWriteTimeUtc)) continue;
                if (_downloadFilter.TryAcceptCreated(path, out var ev, out var busy) && IsCurrentWatcher(sender))
                    SafeInvoke(DownloadCompleted, ev, nameof(DownloadCompleted));
                if (!busy) return;
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] Downloads created callback error: {ex.GetType().Name}");
        }
    }

    private void OnDownloadsWatcherError(object sender, ErrorEventArgs e)
    {
        Diag.Log($"[side-alerts] Downloads watcher error: {e.GetException()?.GetType().Name ?? "unknown"}");
        if (sender is FileSystemWatcher watcher)
            _ = Task.Run(() => RefreshDownloadsWatcher(watcher));
    }

    internal static string? ResolveDownloadsDirectory(string? overrideDir = null, Func<string?>? knownFolder = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;
        try
        {
            var resolved = (knownFolder ?? GetKnownDownloadsFolder)();
            if (!string.IsNullOrWhiteSpace(resolved)) return resolved;
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] Downloads location unavailable: {ex.GetType().Name}");
        }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(profile) ? null : Path.Combine(profile, "Downloads");
    }

    private static string? GetKnownDownloadsFolder()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        const uint dontVerify = 0x4000; // 不因重定向磁盘暂时离线而退回旧目录
        IntPtr path = IntPtr.Zero;
        try
        {
            return SHGetKnownFolderPath(in id, dontVerify, IntPtr.Zero, out path) == 0
                ? Marshal.PtrToStringUni(path) : null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>在 Windows 资源管理器中选中并定位已下载文件（不存在时静默返回 false）。</summary>
    public static bool RevealInExplorer(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        try
        {
            var full = Path.GetFullPath(fullPath);
            if (!File.Exists(full)) return false;

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{full}\"",
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] RevealInExplorer failed: {ex.GetType().Name}");
            return false;
        }
    }

    // ================= #8a 省电模式状态回执 =================

    private void OnPowerSaverStateChanged(PowerSaverState state)
    {
        if (!_active || _disposed) return;
        try
        {
            if (_powerSaverFilter.TryAccept(state.IsActive))
                SafeInvoke(PowerSaverToggled, state.IsActive, nameof(PowerSaverToggled));
        }
        catch (Exception ex)
        {
            Diag.Log($"[side-alerts] PowerSaver callback error: {ex.GetType().Name}");
        }
    }

    private static void SafeInvoke<T>(Action<T>? handler, T value, string eventName)
    {
        if (handler is null) return;
        foreach (Action<T> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(value);
            }
            catch (Exception ex)
            {
                Diag.Log($"[side-alerts] {eventName} subscriber error: {ex.GetType().Name}");
            }
        }
    }

    // ================= 纯状态过滤器（供生产逻辑与单元测试共享）=================

    internal sealed class ToggleEdgeFilter
    {
        private readonly Lock _lock = new();
        private bool? _last;

        public void Reset()
        {
            lock (_lock) _last = null;
        }

        public void Seed(bool value)
        {
            lock (_lock) _last = value;
        }

        public bool TryAccept(bool value)
        {
            lock (_lock)
            {
                if (_last is null)
                {
                    _last = value;
                    return false;
                }
                if (_last.Value == value) return false;
                _last = value;
                return true;
            }
        }
    }

    internal sealed class BrightnessEdgeFilter
    {
        private readonly Lock _lock = new();
        private int? _last;

        public void Reset()
        {
            lock (_lock) _last = null;
        }

        public void Seed(int value)
        {
            lock (_lock) _last = Math.Clamp(value, 0, 100);
        }

        public bool TryAccept(int rawValue, out int accepted)
        {
            var clamped = Math.Clamp(rawValue, 0, 100);
            lock (_lock)
            {
                if (_last is null)
                {
                    _last = clamped;
                    accepted = clamped;
                    return false;
                }
                if (_last.Value == clamped)
                {
                    accepted = clamped;
                    return false;
                }
                _last = clamped;
                accepted = clamped;
                return true;
            }
        }
    }

    internal sealed class DownloadCompletionFilter(Func<DateTime>? clock = null)
    {
        private static readonly TimeSpan DedupWindow = TimeSpan.FromSeconds(2.5);
        private static readonly string[] TempExtensions =
        [
            ".crdownload",
            ".part",
            ".tmp",
            ".opdownload",
            ".download",
            ".partial",
            ".!ut",
            ".aria2",
            ".downloading",
            ".unconfirmed",
            ".filepart",
        ];

        private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
        private readonly Lock _lock = new();
        private readonly Dictionary<string, DateTime> _recent = new(StringComparer.OrdinalIgnoreCase);

        public void Reset()
        {
            lock (_lock) _recent.Clear();
        }

        public static bool IsIgnoredOrTempFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return true;

            var name = fileName.Trim();
            if (name.StartsWith('.') || name.StartsWith("~$", StringComparison.Ordinal))
                return true;

            if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "thumbs.db", StringComparison.OrdinalIgnoreCase))
                return true;

            // 忽略 Shima 自身部署备份与可执行文件覆盖噪声
            if (name.StartsWith("Shima.exe", StringComparison.OrdinalIgnoreCase)
                || name.Contains(".backup-", StringComparison.OrdinalIgnoreCase)
                || name.Contains(".corrupt", StringComparison.OrdinalIgnoreCase))
                return true;

            foreach (var ext in TempExtensions)
            {
                if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // Chromium / Edge 未确认下载临时文件（如 "Unconfirmed 123456.crdownload"）
            if (name.StartsWith("Unconfirmed ", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        public bool TryAcceptRename(string? oldFullPath, string? newFullPath, out DownloadCompletedEvent ev)
        {
            ev = default!;
            if (string.IsNullOrWhiteSpace(newFullPath)) return false;

            var newName = Path.GetFileName(newFullPath);
            if (IsIgnoredOrTempFileName(newName)) return false;

            // 通用 .tmp 并不能证明是下载，普通手工改名、目录和已删除的文件也不提示。
            var oldExt = Path.GetExtension(oldFullPath);
            if (string.IsNullOrEmpty(oldExt) || oldExt.Equals(".tmp", StringComparison.OrdinalIgnoreCase)
                || !TempExtensions.Contains(oldExt, StringComparer.OrdinalIgnoreCase) || !File.Exists(newFullPath))
                return false;
            return TryCommit(newFullPath, newName, false, out ev);
        }

        public bool TryAcceptCreated(string? fullPath, out DownloadCompletedEvent ev)
            => TryAcceptCreated(fullPath, out ev, out _);

        public bool TryAcceptCreated(string? fullPath, out DownloadCompletedEvent ev, out bool busy)
        {
            ev = default!;
            busy = false;
            if (string.IsNullOrWhiteSpace(fullPath)) return false;
            var name = Path.GetFileName(fullPath);
            if (IsIgnoredOrTempFileName(name) || !File.Exists(fullPath)) return false;
            try
            {
                using var file = File.Open(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return TryCommit(fullPath, name, true, out ev);
            }
            catch (IOException)
            {
                busy = true;
                return false;
            }
            catch (UnauthorizedAccessException) { return false; }
        }

        private bool TryCommit(string fullPath, string fileName, bool direct, out DownloadCompletedEvent ev)
        {
            var now = _clock();
            lock (_lock)
            {
                if (_recent.Count > 64)
                {
                    var stale = _recent.Where(kv => now - kv.Value > TimeSpan.FromMinutes(1)).Select(kv => kv.Key).ToArray();
                    foreach (var k in stale) _recent.Remove(k);
                }

                if (_recent.TryGetValue(fullPath, out var prev) && (now - prev) < DedupWindow)
                {
                    ev = default!;
                    return false;
                }

                _recent[fullPath] = now;
            }

            ev = new DownloadCompletedEvent(fullPath, fileName, direct);
            return true;
        }
    }

    // ================= Native P/Invoke =================

    internal interface ISideAlertsNative
    {
        IntPtr SetLowLevelKeyboardHook(LowLevelKeyboardProc proc);
        bool UnhookWindowsHookEx(IntPtr hook);
        IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
        int ReadVirtualKeyCode(IntPtr lParam);
        bool ReadCapsLockOn();
        bool TryRegisterBrightness(DeviceNotifyCallbackRoutine callback, out IntPtr handle);
        void UnregisterBrightness(IntPtr handle);
    }

    private sealed class Win32SideAlertsNative : ISideAlertsNative
    {
        public static readonly Win32SideAlertsNative Instance = new();

        public IntPtr SetLowLevelKeyboardHook(LowLevelKeyboardProc proc)
            => SetWindowsHookEx(WhKeyboardLl, proc, GetModuleHandle(IntPtr.Zero), 0);

        public bool UnhookWindowsHookEx(IntPtr hook)
            => SideAlertsProvider.UnhookWindowsHookEx(hook);

        public IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam)
            => SideAlertsProvider.CallNextHookEx(hook, nCode, wParam, lParam);

        public int ReadVirtualKeyCode(IntPtr lParam)
            => Marshal.ReadInt32(lParam);

        public bool ReadCapsLockOn()
            => SideAlertsProvider.ReadCapsLockOn();

        public bool TryRegisterBrightness(DeviceNotifyCallbackRoutine callback, out IntPtr handle)
        {
            var guid = GuidVideoCurrentMonitorBrightness;
            var recipient = new DeviceNotifySubscribeParameters
            {
                Callback = Marshal.GetFunctionPointerForDelegate(callback),
                Context = IntPtr.Zero,
            };

            var rc = PowerSettingRegisterNotification(
                ref guid,
                DeviceNotifyCallback,
                ref recipient,
                out handle);
            return rc == 0 && handle != IntPtr.Zero;
        }

        public void UnregisterBrightness(IntPtr handle)
            => _ = PowerSettingUnregisterNotification(handle);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(IntPtr lpModuleName);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSettingRegisterNotification(
        ref Guid settingGuid,
        uint flags,
        ref DeviceNotifySubscribeParameters recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);
}
