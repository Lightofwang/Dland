using System.Runtime.InteropServices;
using Shima.Interop;

namespace Shima.Core;

internal readonly record struct MusicVolumeState(int Percent, bool Muted);

/// <summary>
/// 仅在音乐卡可见时持有默认播放端点。读、写、注册和释放都由同一个串行 MTA 工作循环处理。
/// 拖动时只保留最后一次设值，外部音量回调只请求重读，不在 COM 回调里访问端点。
/// </summary>
internal sealed class MusicVolumeService(
    Func<int?, bool?, MusicVolumeState>? simulatedAccess = null) : IDisposable
{
    internal static readonly Guid EventContext = Guid.NewGuid();
    private readonly object _gate = new();
    private AudioInterop.IAudioEndpointVolume? _endpoint;
    private VolumeCallback? _callback;
    private bool _running, _disposed, _pending;
    private int? _percent;
    private bool? _muted;
    private long _version;

    internal event Action<MusicVolumeState?, long>? Changed;

    internal long Request(int? percent = null, bool? muted = null)
    {
        lock (_gate)
        {
            if (_disposed) return _version;
            if (percent.HasValue) _percent = Math.Clamp(percent.Value, 0, 100);
            if (muted.HasValue) _muted = muted;
            _pending = true;
            StartWorker();
            return ++_version;
        }
    }

    private void StartWorker()
    {
        if (_running) return;
        _running = true;
        _ = Task.Run(Process);
    }

    private void Process()
    {
        while (true)
        {
            int? percent;
            bool? muted;
            long version;
            lock (_gate)
            {
                if (_disposed) break;
                if (!_pending)
                {
                    _running = false;
                    return;
                }

                version = _version;
                (percent, muted) = (_percent, _muted);
                _percent = null;
                _muted = null;
                _pending = false;
            }

            MusicVolumeState? state;
            try
            {
                state = simulatedAccess is null
                    ? AccessEndpoint(percent, muted)
                    : simulatedAccess(percent, muted);
            }
            catch (Exception ex)
            {
                Diag.Log($"[MusicVolume] 端点读写失败: 0x{ex.HResult:X8}");
                Disconnect();
                state = null;
            }

            lock (_gate)
            {
                if (_disposed || version != _version) continue;
            }
            Changed?.Invoke(state, version);
        }
        Disconnect();
    }

    private MusicVolumeState AccessEndpoint(int? percent, bool? muted)
    {
        var endpoint = _endpoint ?? Connect();
        var context = EventContext;
        if (percent.HasValue)
            Marshal.ThrowExceptionForHR(endpoint.SetMasterVolumeLevelScalar(percent.Value / 100f, ref context));
        if (muted.HasValue)
            Marshal.ThrowExceptionForHR(endpoint.SetMute(muted.Value, ref context));

        Marshal.ThrowExceptionForHR(endpoint.GetMasterVolumeLevelScalar(out var level));
        Marshal.ThrowExceptionForHR(endpoint.GetMute(out var isMuted));
        if (!float.IsFinite(level)) throw new InvalidOperationException();
        return new((int)Math.Round(Math.Clamp(level, 0f, 1f) * 100), isMuted);
    }

    private AudioInterop.IAudioEndpointVolume Connect()
    {
        var enumerator = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
        AudioInterop.IMMDevice? device = null;
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(
                AudioInterop.ERender, AudioInterop.EConsole, out device));
            var iid = AudioInterop.IID_IAudioEndpointVolume;
            Marshal.ThrowExceptionForHR(device.Activate(ref iid, AudioInterop.CLSCTX_INPROC_SERVER,
                IntPtr.Zero, out var instance));
            _endpoint = (AudioInterop.IAudioEndpointVolume)instance;
            var callback = new VolumeCallback(this);
            if (_endpoint.RegisterControlChangeNotify(callback) == 0)
                _callback = callback;
            return _endpoint;
        }
        finally
        {
            if (device is not null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private void Disconnect()
    {
        if (_endpoint is null) return;
        try
        {
            if (_callback is not null) _endpoint.UnregisterControlChangeNotify(_callback);
        }
        catch (COMException) { /* 设备可能已移除 */ }
        finally
        {
            Marshal.ReleaseComObject(_endpoint);
            _callback = null;
            _endpoint = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StartWorker();
        }
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class VolumeCallback(MusicVolumeService owner) : AudioInterop.IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr notifyData)
        {
            try
            {
                if (notifyData != IntPtr.Zero &&
                    Marshal.PtrToStructure<AudioInterop.AudioVolumeNotificationData>(notifyData).EventContext != EventContext)
                    owner.Request();
            }
            catch { /* 不跨 COM 边界传播异常 */ }
            return 0;
        }
    }
}
