using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Shima.Core;

[Flags]
internal enum VisualPauseReason
{
    None = 0,
    Locked = 1,
    DisplayOff = 2,
    Suspended = 4,
    Fullscreen = 8,
    Hidden = 16,
    ManualHide = 32,
    Desktop = Locked | DisplayOff | Suspended,
}

/// <summary>One independent bit per signal. Only the UI dispatcher publishes transitions.</summary>
internal sealed class SystemPowerStateService(Dispatcher dispatcher) : IDisposable
{
    private static readonly Guid SessionDisplayStatus = new("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5");
    private const int WmPowerBroadcast = 0x0218;
    private const int PbtPowerSettingChange = 0x8013;
    private nint _hwnd;
    private nint _registration;
    private bool _listeningSession;
    private bool _listeningPower;
    private bool _disposed;

    internal VisualPauseReason Reasons { get; private set; }
    internal bool DesktopPaused => (Reasons & VisualPauseReason.Desktop) != 0;
    internal event Action<VisualPauseReason, VisualPauseReason>? Changed;

    internal void Attach(nint hwnd)
    {
        dispatcher.VerifyAccess();
        if (_disposed || hwnd == 0) return;
        if (!_listeningSession)
        {
            try
            {
                SystemEvents.SessionSwitch += OnSessionSwitch;
                _listeningSession = true;
            }
            catch (Exception e) { Diag.Log($"[session] SessionSwitch: {e.GetType().Name}"); }
        }
        if (!_listeningPower)
        {
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                _listeningPower = true;
            }
            catch (Exception e) { Diag.Log($"[session] PowerModeChanged: {e.GetType().Name}"); }
        }
        AttachDisplay(hwnd);
    }

    internal void AttachDisplay(nint hwnd)
    {
        dispatcher.VerifyAccess();
        if (_disposed || (_hwnd == hwnd && _registration != 0)) return;
        ReleaseDisplay();
        if (hwnd != 0)
        {
            try
            {
                _hwnd = hwnd;
                _registration = RegisterDisplay(hwnd);
                if (_registration == 0) Diag.Log("[session] Display notifications unavailable");
            }
            catch (Exception e) { Diag.Log($"[session] Display: {e.GetType().Name}"); }
        }
        // A lost registration has no matching 'on' notification. Do not carry that bit forever.
        if (_registration == 0) Set(VisualPauseReason.DisplayOff, false);
    }

    internal void HandleMessage(nint hwnd, int msg, nint wParam, nint lParam)
    {
        if (_disposed || hwnd != _hwnd || _registration == 0
            || msg != WmPowerBroadcast || wParam != PbtPowerSettingChange || lParam == 0) return;
        // POWERBROADCAST_SETTING is a GUID, a DWORD length and inline data.
        if (Marshal.PtrToStructure<Guid>(lParam) != SessionDisplayStatus || Marshal.ReadInt32(lParam, 16) != 4) return;
        var status = Marshal.ReadInt32(lParam, 20);
        if (status is 0 or 1 or 2) Set(VisualPauseReason.DisplayOff, status == 0);
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
            Post(VisualPauseReason.Locked, e.Reason == SessionSwitchReason.SessionLock);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is PowerModes.Suspend or PowerModes.Resume)
            Post(VisualPauseReason.Suspended, e.Mode == PowerModes.Suspend);
    }

    private void Post(VisualPauseReason reason, bool active)
    {
        if (!dispatcher.HasShutdownStarted)
            dispatcher.BeginInvoke(DispatcherPriority.Send, () => Set(reason, active));
    }

    internal void Set(VisualPauseReason reason, bool active)
    {
        dispatcher.VerifyAccess();
        if (_disposed) return;
        var previous = Reasons;
        var next = active ? previous | reason : previous & ~reason;
        if (next == previous) return;
        Reasons = next;
        Changed?.Invoke(previous, next);
    }

    private void ReleaseDisplay()
    {
        var registration = _registration;
        _registration = _hwnd = 0;
        if (registration == 0) return;
        try { UnregisterDisplay(registration); }
        catch (Exception e) { Diag.Log($"[session] Unregister: {e.GetType().Name}"); }
    }

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        Changed = null;
        ReleaseDisplay();
        try { if (_listeningPower) SystemEvents.PowerModeChanged -= OnPowerModeChanged; }
        catch (Exception e) { Diag.Log($"[session] Power detach: {e.GetType().Name}"); }
        try { if (_listeningSession) SystemEvents.SessionSwitch -= OnSessionSwitch; }
        catch (Exception e) { Diag.Log($"[session] Session detach: {e.GetType().Name}"); }
    }

    internal Func<nint, nint> RegisterDisplay { get; init; } = static hwnd =>
        RegisterPowerSettingNotification(hwnd, in SessionDisplayStatus, 0);
    internal Action<nint> UnregisterDisplay { get; init; } = static handle =>
        UnregisterPowerSettingNotification(handle);

    [DllImport("user32.dll")]
    private static extern nint RegisterPowerSettingNotification(nint hwnd, in Guid setting, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(nint handle);
}
