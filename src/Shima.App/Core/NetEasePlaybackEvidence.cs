using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Shima.Interop;
using Windows.Media.Control;

namespace Shima.Core;

/// <summary>
/// A Windows session can have valid metadata but remain Opened for the
/// entire track. Only the player's own Windows audio sessions may confirm
/// playback. No capture, other-app audio, seek, lyric or transport inference.
/// </summary>
internal sealed class NetEasePlaybackEvidence
{
    internal enum Signal { Unknown, Idle, Quiet, Audible, Muted }
    internal const int ActiveCheckMs = 900;
    internal const int IdleCheckMs = 2500;
    private long _lastSound = -1;
    private long _lastRead = -1;
    internal bool Confirmed { get; private set; }

    internal static bool Applicable(string? source, bool hasTitle,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus? status)
    {
        if (!hasTitle || status != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Opened
            || string.IsNullOrWhiteSpace(source)) return false;
        var exe = Path.GetFileName(source.Trim().Trim('"'));
        return exe.Equals("cloudmusic.exe", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("cloudmusic", StringComparison.OrdinalIgnoreCase);
    }

    internal void Reset()
    {
        _lastSound = _lastRead = -1;
        Confirmed = false;
    }

    internal bool Due(long now) => _lastRead < 0 || now < _lastRead
        || now - _lastRead >= (Confirmed ? ActiveCheckMs : IdleCheckMs) - 40;

    internal int Delay(long now) => (int)Math.Max(60, (Confirmed ? ActiveCheckMs : IdleCheckMs)
        - Math.Max(0, now - _lastRead));

    internal bool Observe(Signal sample, long now)
    {
        _lastRead = now;
        if (sample == Signal.Audible) _lastSound = now;
        Confirmed = sample == Signal.Audible ||
            (Confirmed && sample == Signal.Quiet && _lastSound >= 0 && now - _lastSound is >= 0 and < 3500);
        if (!Confirmed) _lastSound = -1;
        return Confirmed;
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl slots 0..8 followed by the two identity getters.
        void GetState(); void GetDisplayName(); void SetDisplayName(); void GetIconPath(); void SetIconPath();
        void GetGroupingParam(); void SetGroupingParam(); void Register(); void Unregister();
        void GetSessionIdentifier(); void GetSessionInstanceIdentifier();
        [PreserveSig] int GetProcessId(out uint processId);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float level);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        void SetMasterVolume();
        [PreserveSig] int GetMasterVolume(out float volume);
        void SetMute();
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }

    internal static Signal Classify(bool active, bool ownProcess, bool muted, float gain, float peak)
    {
        if (!active || !ownProcess) return Signal.Idle;
        if (!float.IsFinite(gain) || !float.IsFinite(peak) || gain is < 0 or > 1 || peak < 0)
            return Signal.Unknown;
        if (muted || gain == 0) return Signal.Muted;
        return peak > 0 ? Signal.Audible : Signal.Quiet;
    }

    private static Signal Read(AudioInterop.IAudioSessionControl session)
    {
        if (session.GetState(out int state) != 0 || state != AudioInterop.AudioSessionStateActive
            || session is not IAudioSessionControl2 info || info.GetProcessId(out uint pid) != 0
            || pid is 0 or > int.MaxValue) return Signal.Idle;
        using var process = Process.GetProcessById((int)pid);
        if (!string.Equals(process.ProcessName, "cloudmusic", StringComparison.OrdinalIgnoreCase))
            return Signal.Idle;
        if (session is not ISimpleAudioVolume vol || vol.GetMute(out bool muted) != 0 ||
            vol.GetMasterVolume(out float gain) != 0 || session is not IAudioMeterInformation meter ||
            meter.GetPeakValue(out float peak) != 0) return Signal.Unknown;
        return Classify(true, true, muted, gain, peak);
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    /// <summary>Run on the publish worker, never on the WPF dispatcher.</summary>
    internal static Signal Measure()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA) return Signal.Unknown;
        AudioInterop.IMMDeviceEnumerator? devices = null;
        AudioInterop.IMMDeviceCollection? outputs = null;
        var result = Signal.Idle;
        try
        {
            devices = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
            if (devices.EnumAudioEndpoints(AudioInterop.ERender, AudioInterop.DEVICE_STATE_ACTIVE, out var ptr) != 0
                || ptr == IntPtr.Zero) return Signal.Unknown;
            try { outputs = (AudioInterop.IMMDeviceCollection)Marshal.GetObjectForIUnknown(ptr); }
            finally { Marshal.Release(ptr); }
            if (outputs.GetCount(out uint total) != 0) return Signal.Unknown;
            for (uint i = 0; i < total; i++)
            {
                AudioInterop.IMMDevice? device = null;
                AudioInterop.IAudioSessionEnumerator? sessions = null;
                object? manager = null;
                try
                {
                    var iid = AudioInterop.IID_IAudioSessionManager2;
                    if (outputs.Item(i, out device) != 0 || device is null ||
                        device.Activate(ref iid, AudioInterop.CLSCTX_ALL, IntPtr.Zero, out manager) != 0 ||
                        manager is not AudioInterop.IAudioSessionManager2 mgr ||
                        mgr.GetSessionEnumerator(out sessions) != 0 || sessions is null ||
                        sessions.GetCount(out int count) != 0) continue;
                    for (int j = 0; j < count; j++)
                    {
                        AudioInterop.IAudioSessionControl? session = null;
                        try
                        {
                            if (sessions.GetSession(j, out session) != 0 || session is null) continue;
                            var value = Read(session);
                            if (value == Signal.Audible) return value;
                            if (value == Signal.Quiet || value == Signal.Muted && result != Signal.Quiet)
                                result = value;
                        }
                        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
                        finally { Release(session); }
                    }
                }
                catch (COMException) { }
                finally { Release(sessions); Release(manager); Release(device); }
            }
            return result;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Signal.Unknown;
        }
        finally { Release(outputs); Release(devices); }
    }
}
