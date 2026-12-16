using System.Runtime.InteropServices;
using Shima.Interop;

namespace Shima.Core;

/// <summary>让进程和开始菜单使用同一个固定标识，不随绿色版 exe 的文件名或目录变化。</summary>
internal static partial class ShortcutIdentity
{
    internal const string AppId = "Miruku.Shima";

    // PKEY_AppUserModel_ID (propkey.h). 复用已有的 Windows IPropertyStore / PROPVARIANT 声明。
    private static readonly AudioInterop.PropertyKey AppIdKey = new()
    {
        fmtid = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
        pid = 5,
    };

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial void SHChangeNotify(int eventId, uint flags, string path, IntPtr unused);

    internal static void RefreshShellItem(string path)
    {
        const int UpdateItem = 0x2000;
        const uint PathW = 5;
        SHChangeNotify(UpdateItem, PathW, path, IntPtr.Zero);
    }

    internal static void SetForProcess()
    {
        // 必须早于首个 WPF 窗口。Shell 无法设置标识时仍允许启动。
        var hr = SetCurrentProcessExplicitAppUserModelID(AppId);
        if (hr < 0) Diag.Log($"[start-menu] SetAppID: 0x{hr:X8}");
    }

    internal static string? Read(object link)
    {
        var store = (AudioInterop.IPropertyStore)link;
        var key = AppIdKey;
        Marshal.ThrowExceptionForHR(store.GetValue(ref key, out var value));
        try { return value.GetString(); }
        finally { _ = AudioInterop.PropVariantClear(ref value); }
    }

    internal static void Write(object link)
    {
        var store = (AudioInterop.IPropertyStore)link;
        var key = AppIdKey;
        var value = new AudioInterop.PropVariant
        {
            vt = AudioInterop.VT_LPWSTR,
            ptrVal = Marshal.StringToCoTaskMemUni(AppId),
        };
        try
        {
            Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref value));
            Marshal.ThrowExceptionForHR(store.Commit());
        }
        finally { _ = AudioInterop.PropVariantClear(ref value); }
    }
}
