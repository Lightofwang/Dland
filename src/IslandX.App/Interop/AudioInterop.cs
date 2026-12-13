using System.Runtime.InteropServices;

namespace IslandX.Interop;

/// <summary>
/// WASAPI 环回采集所需的最小 COM 定义。
/// 手写而非引入 NAudio：只用到四个接口、十来个方法，不值得为此加一个依赖。
/// 方法声明顺序必须与 vtable 严格一致，不用的方法也得占位。
/// </summary>
internal static partial class AudioInterop
{
    internal const int AUDCLNT_SHAREMODE_SHARED = 0;
    internal const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    internal const int CLSCTX_INPROC_SERVER = 0x1;
    internal const int CLSCTX_ALL = 0x17;

    /// <summary>WAVE_FORMAT_PCM</summary>
    internal const ushort WAVE_FORMAT_PCM = 0x0001;

    /// <summary>WAVE_FORMAT_IEEE_FLOAT</summary>
    internal const ushort WAVE_FORMAT_IEEE_FLOAT = 0x0003;

    /// <summary>WAVE_FORMAT_EXTENSIBLE —— 现代混音格式基本都是这个，实际采样格式看 SubFormat。</summary>
    internal const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    internal static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    internal static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    /// <summary>eRender：我们要抓的是"播放出去的声音"，所以取渲染端点做环回。</summary>
    internal const int ERender = 0;

    /// <summary>eCapture：麦克风等音频采集端点。</summary>
    internal const int ECapture = 1;

    /// <summary>eAll</summary>
    internal const int EAll = 2;

    /// <summary>eConsole</summary>
    internal const int EConsole = 0;

    /// <summary>eMultimedia</summary>
    internal const int EMultimedia = 1;

    /// <summary>eCommunications</summary>
    internal const int ECommunications = 2;

    /// <summary>DEVICE_STATE_ACTIVE：仅枚举当前启用的音频端点。</summary>
    internal const int DEVICE_STATE_ACTIVE = 0x00000001;

    /// <summary>STGM_READ：只读打开属性存储。</summary>
    internal const int STGM_READ = 0;

    /// <summary>AudioSessionStateActive：存在正在采集或播放的活跃音频会话。</summary>
    internal const int AudioSessionStateActive = 1;

    /// <summary>PROPVARIANT 中 Unicode 字符串类型（VT_LPWSTR）。</summary>
    internal const ushort VT_LPWSTR = 31;

    /// <summary>端点友好名称属性键（functiondiscoverykeys_devpkey.h）。</summary>
    internal static readonly PropertyKey PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14,
    };

    /// <summary>端点父设备枚举器名称属性键（DEVPKEY_Device_EnumeratorName，如 BTHENUM / BTHHFENUM / INTELAUDIO / USB）。</summary>
    internal static readonly PropertyKey PKEY_Device_EnumeratorName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 24,
    };

    /// <summary>端点父 PnP 设备实例 ID 属性键（CoreAudio 端点 DevNodeId，如 {1}.BTHENUM\{...}_VID&amp;0001004C_PID&amp;2013\...）。</summary>
    internal static readonly PropertyKey PKEY_Device_InstanceId = new()
    {
        fmtid = new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"),
        pid = 2,
    };

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormatEx
    {
        internal ushort FormatTag;
        internal ushort Channels;
        internal uint SamplesPerSec;
        internal uint AvgBytesPerSec;
        internal ushort BlockAlign;
        internal ushort BitsPerSample;
        internal ushort CbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormatExtensible
    {
        internal WaveFormatEx Format;
        internal ushort ValidBitsPerSample;
        internal uint ChannelMask;
        internal Guid SubFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey
    {
        internal Guid fmtid;
        internal uint pid;
    }

    [ComImport]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);

        [PreserveSig]
        int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropertyKey key);
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumerator
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IMMNotificationClient client);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);

        [PreserveSig]
        int OpenPropertyStore(int access, out IntPtr properties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

        [PreserveSig]
        int GetState(out int state);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long bufferDuration,
            long periodicity, IntPtr format, IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint bufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long latency);

        [PreserveSig]
        int GetCurrentPadding(out uint padding);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr format, IntPtr closestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr format);

        [PreserveSig]
        int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr handle);

        [PreserveSig]
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint frames, out uint flags,
            out ulong devicePosition, out ulong performanceCounter);

        [PreserveSig]
        int ReleaseBuffer(uint frames);

        [PreserveSig]
        int GetNextPacketSize(out uint frames);
    }

    /// <summary>
    /// 端点音量。方法顺序照 endpointvolume.h 的 vtable 抄，一个都不能少、不能换 ——
    /// 用不到的也要占位，否则调用会跳到错误的槽位上。
    /// </summary>
    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IAudioEndpointVolumeCallback notify);

        [PreserveSig]
        int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback notify);

        [PreserveSig]
        int GetChannelCount(out uint count);

        [PreserveSig]
        int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);

        [PreserveSig]
        int GetMasterVolumeLevel(out float levelDb);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float level);

        [PreserveSig]
        int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);

        [PreserveSig]
        int GetChannelVolumeLevel(uint channel, out float levelDb);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint channel, out float level);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);

        [PreserveSig]
        int GetVolumeStepInfo(out uint step, out uint stepCount);

        [PreserveSig]
        int VolumeStepUp(ref Guid eventContext);

        [PreserveSig]
        int VolumeStepDown(ref Guid eventContext);

        [PreserveSig]
        int QueryHardwareSupport(out uint hardwareSupportMask);

        [PreserveSig]
        int GetVolumeRange(out float minDb, out float maxDb, out float incrementDb);
    }

    /// <summary>
    /// 音量变化回调。由 CLR 生成 CCW 交给系统调用，实现类必须保持存活 ——
    /// 被 GC 掉的话系统回调会打到已释放的 CCW 上。
    /// </summary>
    [ComImport]
    [Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolumeCallback
    {
        [PreserveSig]
        int OnNotify(IntPtr notifyData);
    }

    /// <summary>
    /// AUDIO_VOLUME_NOTIFICATION_DATA 的前三个字段。
    /// 后面还有 nChannels 与变长的通道音量数组，我们用不到。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioVolumeNotificationData
    {
        internal Guid EventContext;

        [MarshalAs(UnmanagedType.Bool)]
        internal bool Muted;

        internal float MasterVolume;
    }

    /// <summary>
    /// x64 下的 PROPVARIANT（24 字节：8 字节头 + 16 字节 union）。
    /// 仅解析 VT_LPWSTR 字符串字段，调用方必须在 finally 中调 <see cref="PropVariantClear"/> 释放。
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PropVariant
    {
        [FieldOffset(0)]
        internal ushort vt;

        [FieldOffset(8)]
        internal IntPtr ptrVal;

        internal readonly string? GetString() =>
            vt == VT_LPWSTR && ptrVal != IntPtr.Zero
                ? Marshal.PtrToStringUni(ptrVal)
                : null;
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint count);

        [PreserveSig]
        int Item(uint index, out IMMDevice device);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint propCount);

        [PreserveSig]
        int GetAt(uint propIndex, out PropertyKey key);

        [PreserveSig]
        int GetValue(ref PropertyKey key, out PropVariant value);

        [PreserveSig]
        int SetValue(ref PropertyKey key, ref PropVariant value);

        [PreserveSig]
        int Commit();
    }

    /// <summary>
    /// 音频会话管理器（audiopolicy.h）。
    /// 必须先按顺序声明基接口 IAudioSessionManager 的前两个槽位，再声明 IAudioSessionManager2 自身方法。
    /// </summary>
    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionManager2
    {
        // IAudioSessionManager 槽位 0..1
        [PreserveSig]
        int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IAudioSessionControl sessionControl);

        [PreserveSig]
        int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);

        // IAudioSessionManager2 槽位 2..6
        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnumerator);

        [PreserveSig]
        int RegisterSessionNotification(IntPtr sessionNotification);

        [PreserveSig]
        int UnregisterSessionNotification(IntPtr sessionNotification);

        [PreserveSig]
        int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);

        [PreserveSig]
        int UnregisterDuckNotification(IntPtr duckNotification);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);

        [PreserveSig]
        int GetSession(int sessionIndex, out IAudioSessionControl session);
    }

    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl
    {
        [PreserveSig]
        int GetState(out int state);

        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);

        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

        [PreserveSig]
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);

        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid groupingParam);

        [PreserveSig]
        int SetGroupingParam(ref Guid overrideValue, ref Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr newNotifications);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    /// <summary>
    /// Windows 系统默认音频端点切换所需的内部 COM 对象（CPolicyConfigClient）。
    /// </summary>
    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    internal class CPolicyConfigClient
    {
    }

    /// <summary>
    /// 切换默认音频端点的 IPolicyConfig 接口。
    /// IUnknown 之后第 11 个方法（vtable 索引 13）为 SetDefaultEndpoint，前 10 个槽位必须严格占位。
    /// </summary>
    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPolicyConfig
    {
        [PreserveSig]
        int GetMixFormat();

        [PreserveSig]
        int GetDeviceFormat();

        [PreserveSig]
        int ResetDeviceFormat();

        [PreserveSig]
        int SetDeviceFormat();

        [PreserveSig]
        int GetProcessingPeriod();

        [PreserveSig]
        int SetProcessingPeriod();

        [PreserveSig]
        int GetShareMode();

        [PreserveSig]
        int SetShareMode();

        [PreserveSig]
        int GetPropertyValue();

        [PreserveSig]
        int SetPropertyValue();

        [PreserveSig]
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int role);

        [PreserveSig]
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, [MarshalAs(UnmanagedType.Bool)] bool visible);
    }

    internal static Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    internal static Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    internal static Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    internal static Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    [LibraryImport("ole32.dll")]
    internal static partial void CoTaskMemFree(IntPtr ptr);

    [LibraryImport("ole32.dll")]
    internal static partial int PropVariantClear(ref PropVariant pvar);
}
