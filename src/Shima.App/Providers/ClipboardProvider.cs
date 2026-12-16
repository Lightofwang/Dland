using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;

namespace Shima.Providers;

/// <summary>
/// 剪贴板：复制文本或截图后浮出一条确认，几秒后退场。
///
/// 截图之所以走这条路而不是去钩 PrintScreen —— Win+Shift+S、PrtSc、各家截图工具
/// 最终都会把图片放进剪贴板，盯剪贴板一处就能全覆盖，而钩键只认得一种。
///
/// 用 <c>AddClipboardFormatListener</c> 而不是老的剪贴板查看器链
/// （SetClipboardViewer）：后者要求每个监听者转发消息给下一个，
/// 链上任何一个程序崩了或没转发，后面的全部收不到。
/// </summary>
public sealed partial class ClipboardProvider : IIslandProvider, IDisposable
{
    private readonly ShelfStore _store;

    public ClipboardProvider(ShelfStore store) => _store = store;
    private static readonly TimeSpan Dwell = TimeSpan.FromSeconds(2.5);

    /// <summary>标题里最多显示这么多字符的文本预览。</summary>
    private const int PreviewLength = 28;

    private HwndSource? _source;
    private uint _lastSequenceNumber;

    [LibraryImport("user32.dll")]
    internal static partial uint GetClipboardSequenceNumber();

    // ===== 隐私：密码管理器等设置的"别监视我"标记格式 =====
    // KeePass / 1Password / Bitwarden / 浏览器复制密码时会附带这些注册格式。
    // 带标记的更新一律不入历史、不弹横幅预览。
    // https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats#cloud-clipboard-and-clipboard-history-formats

    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint RegisterClipboardFormat(string lpszFormat);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(IntPtr hWndNewOwner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetClipboardData(uint uFormat);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GlobalLock(IntPtr hMem);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(IntPtr hMem);

    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(IntPtr hMem);

    /// <summary>只要出现就跳过：明确要求剪贴板监视器忽略。</summary>
    private static readonly uint CfExcludeFromMonitor = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");

    /// <summary>只要出现就跳过：老式"剪贴板查看器请忽略"约定。</summary>
    private static readonly uint CfViewerIgnore = RegisterClipboardFormat("Clipboard Viewer Ignore");

    /// <summary>DWORD == 0 时跳过：不允许进入剪贴板历史。</summary>
    private static readonly uint CfCanIncludeInHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");

    /// <summary>DWORD == 0 时跳过：不允许上传云剪贴板（密码管理器通常与上一项一起设置）。</summary>
    private static readonly uint CfCanUploadToCloud = RegisterClipboardFormat("CanUploadToCloudClipboard");

    // 下面几个诊断量刻意**不加** #if DEBUG：一共三个 int 加一个字符串，
    // 开销可忽略，而"剪贴板读失败"恰恰是那种线上看不见、出问题又必须能解释的现象。
    // 之前包在 DEBUG 里，还让 Release 编译出"ex 声明了但未使用"的警告。

    /// <summary>收到 WM_CLIPBOARDUPDATE 的次数 —— 用来区分"消息没来"与"读取失败"。</summary>
    internal static int DebugMessageCount;

    /// <summary>读剪贴板抛异常的次数。刚被别的进程写完时经常打不开，属常态。</summary>
    internal static int DebugReadFailCount;

    /// <summary>发布出去的活动数。</summary>
    internal static int DebugPublishCount;

    internal static string DebugLastError = "-";

    public string Id => "clipboard";

    public event Action<IslandActivity?>? ActivityChanged;

    public Task StartAsync()
    {
        if (_source is not null) return Task.CompletedTask;

        // 需要一个窗口句柄来收 WM_CLIPBOARDUPDATE。用消息窗口而不是借岛体的 HWND：
        // 借用的话这个 Provider 就和渲染层绑死了，架构上 Provider 不该知道岛体存在。
        _source = new HwndSource(new HwndSourceParameters("Shima.ClipboardSink")
        {
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3),   // HWND_MESSAGE：纯消息窗口，不上屏
        });

        _source.AddHook(OnMessage);
        _lastSequenceNumber = 0;
        var ok = NativeMethods.AddClipboardFormatListener(_source.Handle);
        DebugLastError = ok
            ? $"listening:{_source.Handle.ToInt64():X}"
            : $"listen-failed:{Marshal.GetLastWin32Error()}";
        return Task.CompletedTask;
    }

    public void Stop()
    {
        if (_source is null) return;

        try
        {
            NativeMethods.RemoveClipboardFormatListener(_source.Handle);
            _source.RemoveHook(OnMessage);
            _source.Dispose();
        }
        catch { /* 退出路径不抛异常 */ }

        _source = null;
        _lastSequenceNumber = 0;
    }

    public void Dispose() => Stop();

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_CLIPBOARDUPDATE) return IntPtr.Zero;

        DebugMessageCount++;
        // OLE 获取数据时可能重入消息循环。旧的监听已停用、或内层已处理过这一版时，直接放弃。
        var source = _source;
        uint UnreadSequence()
        {
            if (source is null || source != _source) return 0;
            var seq = GetClipboardSequenceNumber();
            return seq == _lastSequenceNumber ? 0 : seq;
        }

        try
        {
            ClipboardSnapshot.ReadStable(UnreadSequence, IsExcludedFromMonitoring, ReadContent, Publish);
        }
        catch (Exception ex)
        {
            // 剪贴板被占用或格式异常，不记录正文，也不将读取失败的版本标为已处理。
            DebugReadFailCount++;
            DebugLastError = ex.GetType().Name;
        }
        return IntPtr.Zero;
    }

    private static ClipboardSnapshot ReadContent()
    {
        if (Clipboard.ContainsImage())
            return new(Image: Clipboard.GetImage());

        if (Clipboard.ContainsFileDropList())
        {
            var files = Clipboard.GetFileDropList();
            if (files.Count > 0) return new(Files: files.Cast<string>().ToArray());
        }

        return Clipboard.ContainsText() ? new(Text: Clipboard.GetText()) : default;
    }

    private void Publish(uint seq, ClipboardSnapshot snapshot)
    {
        _lastSequenceNumber = seq;
        if (snapshot.Excluded)
        {
            DebugLastError = "excluded";
            return;
        }

        if (snapshot.Image is { } image)
        {
            PublishImage(image);
        }
        else if (snapshot.Files is { Length: > 0 } files)
        {
            // 自复制回声静默吸收，不重排列表也不重复弹横幅
            if (!_store.TryAddClipboardFiles(files)) return;
            DebugPublishCount++;
            ActivityChanged?.Invoke(new IslandActivity
            {
                Id = "clip:files",
                ProviderId = Id,
                Priority = ActivityPriority.High,
                Glyph = "\uE8B7",   // Folder
                Title = Loc.Island.ClipboardFilesCopied(files.Length),
                Subtitle = System.IO.Path.GetFileName(files[0]),
                AutoDismissAfter = Dwell,
            });
        }
        else if (!string.IsNullOrWhiteSpace(snapshot.Text) && _store.TryAddText(snapshot.Text))
        {
            PublishText(snapshot.Text);
        }
    }

    /// <summary>
    /// 当前剪贴板内容是否声明了不希望被监视 / 记录。
    /// IsClipboardFormatAvailable 无需打开剪贴板；只有 DWORD 型标记才需要打开读取值。
    /// 读值失败（剪贴板被占用等）时按"排除"处理 —— 宁可漏记一条，也不把密码写进历史。
    /// </summary>
    private bool IsExcludedFromMonitoring()
    {
        if (CfExcludeFromMonitor != 0 && IsClipboardFormatAvailable(CfExcludeFromMonitor)) return true;
        if (CfViewerIgnore != 0 && IsClipboardFormatAvailable(CfViewerIgnore)) return true;

        var hasHistoryFlag = CfCanIncludeInHistory != 0 && IsClipboardFormatAvailable(CfCanIncludeInHistory);
        var hasCloudFlag = CfCanUploadToCloud != 0 && IsClipboardFormatAvailable(CfCanUploadToCloud);
        if (!hasHistoryFlag && !hasCloudFlag) return false;

        if (!OpenClipboard(_source?.Handle ?? IntPtr.Zero)) return true;
        try
        {
            // 读不到值（null）与值为 0 一样按排除处理
            if (hasHistoryFlag && ReadDword(CfCanIncludeInHistory) is null or 0) return true;
            if (hasCloudFlag && ReadDword(CfCanUploadToCloud) is null or 0) return true;
            return false;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>读取一个 DWORD 型剪贴板格式的值；须已 OpenClipboard。读不到返回 null。</summary>
    private static uint? ReadDword(uint format)
    {
        var handle = GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;
        if (GlobalSize(handle) < sizeof(uint)) return null;

        var ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            return unchecked((uint)Marshal.ReadInt32(ptr));
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private void PublishImage(BitmapSource image)
    {
        // 自己写回剪贴板的图片（含双次 WM_CLIPBOARDUPDATE 回声）：不重复入库也不重复弹横幅
        if (!_store.TryAddImage(image, out var thumb)) return;

        var size = $"{image.PixelWidth} × {image.PixelHeight}";
        try
        {
            // 使用独立光栅化后的 96px 冻结缩略图，绝不通过 TransformedBitmap 链住原图
            thumb ??= ShelfStore.CreateRasterizedThumbnail(image, 96);
        }
        catch { /* 缩略图生成失败就只显示文字 */ }
        DebugPublishCount++;

        ActivityChanged?.Invoke(new IslandActivity
        {
            Id = "clip:image",
            ProviderId = Id,
            Priority = ActivityPriority.High,
            Glyph = "\uEB9F",   // Photo
            Title = Loc.Island.ClipboardScreenshotTaken,
            Subtitle = size,
            Artwork = thumb,
            AutoDismissAfter = Dwell,
        });
    }

    private void PublishText(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        var preview = flat.Length <= PreviewLength ? flat : flat[..PreviewLength] + "…";
        DebugPublishCount++;

        ActivityChanged?.Invoke(new IslandActivity
        {
            Id = "clip:text",
            ProviderId = Id,
            Priority = ActivityPriority.High,
            Glyph = "\uE8C8",   // Copy
            Title = Loc.Island.ClipboardCopied,
            Subtitle = preview,
            AutoDismissAfter = Dwell,
        });
    }
}

/// <summary>每次读取都从隐私标记开始，只有同一非零序号下取得的内容才可写入历史和预览。</summary>
internal readonly record struct ClipboardSnapshot(
    string? Text = null, BitmapSource? Image = null, string[]? Files = null, bool Excluded = false)
{
    internal static void ReadStable(
        Func<uint> sequence, Func<bool> isExcluded, Func<ClipboardSnapshot> readContent,
        Action<uint, ClipboardSnapshot> publish)
    {
        // 延迟呈现也可能推进剪贴板序号。最多读三次，持续变化则等待下一条更新消息。
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var seq = sequence();
            if (seq == 0) return;
            var excluded = isExcluded();
            if (sequence() != seq) continue;

            var snapshot = excluded ? new ClipboardSnapshot(Excluded: true) : readContent();
            if (sequence() != seq) continue;
            publish(seq, snapshot);
            return;
        }
    }
}
