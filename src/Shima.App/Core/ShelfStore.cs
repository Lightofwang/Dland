using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Timer = System.Threading.Timer;

namespace Shima.Core;

/// <summary>岛内要显示哪个标签页。</summary>
public enum ShelfMode
{
    Clipboard,
    Files,
}

/// <summary>一条中转内容：剪贴板文字 / 剪贴板图片 / 文件路径。</summary>
public enum ShelfKind
{
    Text,
    Image,
    File,
}

/// <summary>
/// 剪贴板历史与文件中转站的条目。
///
/// 全部只存在本机：文字与文件路径落在 <c>%APPDATA%\Shima\shelf.json</c>（剪贴板文字以 DPAPI 加密），
/// 图片只在内存里（不落盘 —— 截图往往含敏感内容，用户没要求保存）。
/// </summary>
public sealed class ShelfEntry
{
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(5);

    public required ShelfKind Kind { get; init; }

    /// <summary>文字内容；文件条目为完整路径。</summary>
    public string Text { get; init; } = "";

    private BitmapSource? _rawImage;

    /// <summary>内存无损压缩 PNG 字节（不落盘），避免 4K 未压缩位图常驻数十 MB 内存。</summary>
    internal byte[]? ImagePngBytes { get; init; }

    /// <summary>图片条目的原始像素尺寸（无需解码整图即可读取标题与指纹维度）。</summary>
    public int ImagePixelWidth { get; init; }

    public int ImagePixelHeight { get; init; }

    /// <summary>独立光栅化后的小尺寸冻结缩略图（不持有原始大图引用，供列表/横幅直接绘制）。</summary>
    public BitmapSource? Thumbnail { get; init; }

    /// <summary>是否持有可用图片负载（压缩 PNG 字节或直接注入的位图）。</summary>
    public bool HasImage => _rawImage is not null || ImagePngBytes is { Length: > 0 };

    /// <summary>
    /// 图片条目的完整分辨率位图（仅内存）。
    /// 压缩存储模式下按需从 <see cref="ImagePngBytes"/> 即时解码且不回写强引用字段，
    /// 复制或拖出结束后整图可立即被 GC 回收。
    /// </summary>
    public BitmapSource? Image
    {
        get => _rawImage ?? (ImagePngBytes is { Length: > 0 } ? ShelfStore.DecodePngBytes(ImagePngBytes) : null);
        init => _rawImage = value;
    }

    /// <summary>标准化 BGRA 像素指纹，忽略 DPI，保留透明度，用于历史去重。</summary>
    public string? ImageFingerprint { get; internal set; }

    /// <summary>懒生成的拖拽临时 PNG 文件路径（位于 Temp 目录，淘汰或移除时物理删除）。</summary>
    public string? DragTempPath { get; internal set; }

    /// <summary>
    /// 条目时间戳。新条目一律存 UTC（<see cref="DateTimeKind.Utc"/>）：本地时间在夏令时切换时会跳 1 小时，
    /// 过期判定会因此早/晚一小时。旧数据 / 测试注入的 Local 时间仍兼容，比较前统一折算成 UTC。
    /// 显示时用 <see cref="LocalAt"/>。
    /// </summary>
    public DateTime At { get; init; } = DateTime.UtcNow;

    /// <summary>用于界面显示的本地时间。</summary>
    public DateTime LocalAt => At.Kind == DateTimeKind.Utc ? At.ToLocalTime() : At;

    /// <summary>是否为暂存的临时物理文件（淘汰时需物理删除）。</summary>
    public bool IsTemporary { get; init; } = false;

    public bool IsExpired(DateTime? now = null) => IsExpired(now, Ttl);

    public bool IsExpired(DateTime? now, TimeSpan? ttl)
    {
        if (ttl is not { } limit) return false;
        var current = ToUtc(now ?? DateTime.UtcNow);
        return current - ToUtc(At) >= limit;
    }

    /// <summary>Utc 原样返回；Local / Unspecified 按本机时区折算为 UTC。</summary>
    internal static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

    public string Title => Kind switch
    {
        ShelfKind.File => Path.GetFileName(Text),
        ShelfKind.Image => ImagePixelWidth > 0 && ImagePixelHeight > 0
            ? $"{ImagePixelWidth} × {ImagePixelHeight}"
            : _rawImage is { } bmp
                ? $"{bmp.PixelWidth} × {bmp.PixelHeight}"
                : Loc.Island.ShelfImageTitleFallback,
        _ => Text.ReplaceLineEndings(" ").Trim(),
    };

    public string Detail => Kind switch
    {
        ShelfKind.File => DescribeSize(),
        ShelfKind.Image => Loc.Island.ShelfImageDetail,
        _ => Loc.Island.ShelfTextDetail(Text.Length, LocalAt),
    };

    private string DescribeSize()
    {
        try
        {
            if (Directory.Exists(Text)) return $"{Loc.Pick("Folder", "文件夹")} · {LocalAt:HH:mm}";
            var info = new FileInfo(Text);
            if (!info.Exists) return Loc.Island.ShelfFileMissing;
            var kb = info.Length / 1024.0;
            return kb >= 1024 ? $"{kb / 1024:0.#} MB · {LocalAt:HH:mm}" : $"{kb:0.#} KB · {LocalAt:HH:mm}";
        }
        catch
        {
            return LocalAt.ToString("HH:mm");
        }
    }
}

/// <summary>
/// 剪贴板历史 + 文件中转站的内存状态与落盘。
///
/// <para><b>UI 线程契约</b>：<see cref="Clipboard"/> 与 <see cref="Files"/> 是供 WPF 绑定/渲染使用的
/// <see cref="ObservableCollection{T}"/>，所有修改集合的公开方法（<see cref="AddText"/>、<see cref="AddImage"/>、
/// <see cref="AddClipboardFiles"/>、<see cref="AddFiles"/>、<see cref="Remove"/>、<see cref="ClearClipboard"/>、
/// <see cref="ClearFiles"/>、<see cref="EvictExpired"/>、<see cref="Load"/>）都应在 UI Dispatcher 线程
/// （或无 <see cref="Application.Current"/> 时的单线程测试宿主）上调用；<see cref="_gate"/> 负责同步内部状态与自复制标记，
/// 后台定时器则始终安全派发回 UI Dispatcher。</para>
///
/// 明确不做的事：**不联网**。这里没有任何 HttpClient，条目只在本机的
/// <c>shelf.json</c> 与内存之间流动 —— 用户要的就是"别传云端"。
/// </summary>
public sealed class ShelfStore : IDisposable
{
    public static readonly TimeSpan Ttl = ShelfEntry.Ttl;

    internal const int MaxClipboardText = 30;
    internal const int MaxClipboardImages = 10;
    internal const int MaxFiles = 100;
    private const int ThumbnailMaxPixels = 96;
    private const int MaxTraversalDepth = 32;
    private const int MaxTraversalEntries = 10_000;
    private static readonly TimeSpan SelfCopyCooldown = TimeSpan.FromSeconds(2.5);

    private readonly string _dataDir;
    private readonly string _dataPath;
    private readonly string _tempDir;
    private readonly Func<DateTime> _clock;
    private readonly Timer _cleanupTimer;
    private readonly Lock _gate = new();
    private volatile bool _isDisposed;
    private TimeSpan? _clipboardTtl = Ttl;
    private TimeSpan? _filesTtl = Ttl;

    /// <summary>当前剪贴板历史保留时长；<c>null</c> 表示永不过期。</summary>
    public TimeSpan? ClipboardTtl { get { lock (_gate) return _clipboardTtl; } }

    /// <summary>当前文件中转站保留时长；<c>null</c> 表示不按定时淘汰（退出时清空）。</summary>
    public TimeSpan? FilesTtl { get { lock (_gate) return _filesTtl; } }

    /// <summary>
    /// 实时更新剪贴板历史与文件中转站的保留时长，并立即按新时长淘汰已超期条目。须在 UI 线程调用。
    /// </summary>
    public int SetRetention(TimeSpan? clipboardTtl, TimeSpan? filesTtl)
    {
        int removed;
        lock (_gate)
        {
            _clipboardTtl = clipboardTtl is { } ct && ct > TimeSpan.Zero ? ct : null;
            _filesTtl = filesTtl is { } ft && ft > TimeSpan.Zero ? ft : null;
            removed = EvictExpiredLocked(Now());
            if (removed > 0) SaveLocked();
        }

        if (removed > 0) RaiseChanged();
        return removed;
    }

    // ===== 防抖后台落盘 =====
    // 每次复制都同步写 shelf.json 会把磁盘 I/O 塞进 WM_CLIPBOARDUPDATE 处理里（UI 线程）。
    // 改为：_gate 内只拍一份快照，300ms 防抖后由线程池写盘；_writeGate 串行化写入，
    // 退出前 Flush() 同步写掉最后一份。
    private static readonly TimeSpan SaveDebounce = TimeSpan.FromMilliseconds(300);
    private readonly Timer _saveTimer;
    private readonly Lock _writeGate = new();
    private Persisted? _pendingSave;   // 受 _gate 保护
    // 首次读取被占用时，实时集合只有本次启动后的增量。恢复并合并前禁止整份覆盖。
    private bool _hasLoaded;
    private volatile bool _needsInitialRead;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    public string DataDir => _dataDir;
    public string DataPath => _dataPath;
    public string TempDir => _tempDir;

    /// <summary>内容变化时触发，面板据此重画。</summary>
    public event Action? Changed;

    public ObservableCollection<ShelfEntry> Clipboard { get; } = [];

    public ObservableCollection<ShelfEntry> Files { get; } = [];

    /// <summary>当前剪贴板历史条目数量（线程安全）。</summary>
    public int ClipboardCount
    {
        get
        {
            lock (_gate) return Clipboard.Count;
        }
    }

    /// <summary>当前文件中转站条目数量（线程安全）。</summary>
    public int FilesCount
    {
        get
        {
            lock (_gate) return Files.Count;
        }
    }

    /// <summary>
    /// 统计中转站本机落盘数据（<c>shelf.json</c>、损坏备份及本应用专属 <c>Temp</c>/<c>Staging</c> 目录）占用的总字节数。
    /// 绝不统计用户真实原始文件大小，且跳过多重解析点（只读、不抛异常）。
    /// </summary>
    public long GetStorageSizeBytes()
    {
        long total = 0;
        total += SafeFileLength(_dataPath);
        total += GetCorruptBackupSizeBytes();
        total += SafeDirectoryLength(_tempDir);
        total += SafeDirectoryLength(Path.Combine(_dataDir, "Staging"));
        return total;
    }

    // 只匹配 AtomicFile.BackupCorrupt 写出的三种名称，绝不按通配符删除同目录其他文件。
    private IEnumerable<string> CorruptBackups()
    {
        foreach (var path in Directory.EnumerateFiles(_dataDir, "shelf.json*.corrupt", SearchOption.TopDirectoryOnly))
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),
                @"\Ashelf\.json(?:\.[0-9]{17}(?:\.[0-9a-f]{32})?)?\.corrupt\z",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                yield return path;
        }
    }

    public long GetCorruptBackupSizeBytes()
    {
        long bytes = 0;
        try
        {
            foreach (var backup in CorruptBackups()) bytes += SafeFileLength(backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return bytes;
    }

    /// <summary>最近一次清空时未能删除的受管路径或备份数量。</summary>
    public int LastClearFailureCount { get; private set; }

    public bool TryClearCorruptBackups()
    {
        lock (_writeGate)
        {
            LastClearFailureCount = DeleteCorruptBackups();
            return LastClearFailureCount == 0;
        }
    }

    private int DeleteCorruptBackups()
    {
        var failures = 0;
        try
        {
            foreach (var backup in CorruptBackups())
            {
                try
                {
                    if ((File.GetAttributes(backup) & FileAttributes.ReparsePoint) != 0)
                    {
                        failures++;
                        continue;
                    }
                    File.Delete(backup);
                }
                catch (FileNotFoundException) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures++;
                }
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures++;
        }
        return failures;
    }

    private static long SafeFileLength(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return 0;
            return Math.Max(0L, info.Length);
        }
        catch
        {
            return 0;
        }
    }

    private static long SafeDirectoryLength(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return 0;
        try
        {
            var rootDir = new DirectoryInfo(dirPath);
            if (!rootDir.Exists || (rootDir.Attributes & FileAttributes.ReparsePoint) != 0)
                return 0;

            long total = 0;
            var visitedEntries = 0;
            var stack = new Stack<(DirectoryInfo Dir, int Depth)>();
            stack.Push((rootDir, 0));

            var enumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                RecurseSubdirectories = false,
            };

            // 绝不使用 SearchOption.AllDirectories：它会穿透子目录联接点把外部文件算进本地统计。
            // 改用受深度与条目数上限约束的显式栈遍历，进入子目录与累计文件前均检查 ReparsePoint。
            while (stack.Count > 0 && visitedEntries < MaxTraversalEntries)
            {
                var (current, depth) = stack.Pop();
                try
                {
                    current.Refresh();
                    if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    foreach (var entry in current.EnumerateFileSystemInfos("*", enumOptions))
                    {
                        if (++visitedEntries > MaxTraversalEntries)
                            break;

                        try
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                                continue;

                            if (entry is DirectoryInfo subDir)
                            {
                                if (depth + 1 <= MaxTraversalDepth)
                                    stack.Push((subDir, depth + 1));
                            }
                            else if (entry is FileInfo file)
                            {
                                total += Math.Max(0L, file.Length);
                            }
                        }
                        catch
                        {
                            // 单个条目权限不足或并发被删时跳过，不影响其余统计
                        }
                    }
                }
                catch
                {
                    // 单个目录权限不足或枚举失败时跳过
                }
            }

            return total;
        }
        catch
        {
            return 0;
        }
    }

    // 岛内点一行"复制"时，自己写进剪贴板的那一份。ClipboardProvider 随后会收到
    // WM_CLIPBOARDUPDATE 并调 AddText/AddImage —— 不认出来的话会再记一条重复的，
    // 列表还会在指针底下重排。短冷却窗内同指纹/同内容的重复回声都会被吸收；
    // 一旦期间出现不同内容则立刻放行。全部读写受 _gate 保护。
    private ShelfKind? _selfCopyKind;
    private string? _selfCopyText;
    private bool _selfCopyImage;
    private string? _selfCopyImageFingerprint;
    private string[]? _selfCopyFiles;
    private DateTime _selfCopyAt;

    public ShelfStore(string? customDataDir = null, Func<DateTime>? clock = null)
    {
        _dataDir = customDataDir ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Shima");
        _dataPath = Path.Combine(_dataDir, "shelf.json");
        _tempDir = Path.Combine(_dataDir, "Temp");
        _clock = clock ?? (static () => DateTime.Now);

        // 定时清理：每 2 分钟执行一次超时淘汰
        _cleanupTimer = new Timer(OnTimerTick, null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
        _saveTimer = new Timer(static s => ((ShelfStore)s!).WritePendingSave(fromTimer: true), this, Timeout.Infinite, Timeout.Infinite);
    }

    private DateTime Now() => _clock();

    private DateTime UtcNow() => ShelfEntry.ToUtc(_clock());

    private void OnTimerTick(object? state)
    {
        if (_isDisposed) return;
        try
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher is not { } dispatcher
                || dispatcher.HasShutdownStarted
                || dispatcher.HasShutdownFinished
                || !dispatcher.Thread.IsAlive)
            {
                // 无可用 UI Dispatcher 时跳过定时器回调：绝不在线程池上直接修改 ObservableCollection
                return;
            }

            if (dispatcher.CheckAccess())
            {
                if (!_isDisposed) EvictExpired();
            }
            else
            {
                dispatcher.InvokeAsync(() =>
                {
                    if (!_isDisposed) EvictExpired();
                });
            }
        }
        catch
        {
            // 忽略后台定时器异常
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_isDisposed) return;
            _isDisposed = true;

            foreach (var entry in Clipboard)
            {
                TryDeleteDragTempFile(entry);
            }
            SweepStaleClipTempFilesLocked(Now());
        }
        _cleanupTimer.Dispose();

        // 把防抖中尚未写盘的最后一份同步落盘
        Flush();
        _saveTimer.Dispose();
    }

    private void RaiseChanged()
    {
        if (_isDisposed) return;
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher is { } dispatcher
            && !dispatcher.HasShutdownStarted
            && !dispatcher.HasShutdownFinished
            && dispatcher.Thread.IsAlive
            && !dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(() =>
            {
                if (!_isDisposed) Changed?.Invoke();
            });
        }
        else
        {
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// 以像素宽高与标准化 BGRA 计算历史指纹。仅在识别自身写回时忽略 CF_DIB 可能改写的透明通道。
    /// </summary>
    internal static string? ComputeImageFingerprint(BitmapSource? image, bool ignoreAlpha = false)
    {
        if (image is null) return null;
        var width = image.PixelWidth;
        var height = image.PixelHeight;
        if (width <= 0 || height <= 0) return null;

        try
        {
            BitmapSource normalized = image;
            if (image.Format != PixelFormats.Bgra32 && image.Format != PixelFormats.Bgr32)
            {
                var converted = new FormatConvertedBitmap();
                converted.BeginInit();
                converted.Source = image;
                converted.DestinationFormat = PixelFormats.Bgra32;
                converted.EndInit();
                if (converted.CanFreeze) converted.Freeze();
                normalized = converted;
            }

            const int stripMaxRows = 64;
            var stride = checked(width * 4);
            var stripRows = Math.Min(stripMaxRows, height);
            var buffer = new byte[checked(stride * stripRows)];

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> dims = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(dims[..4], width);
            BinaryPrimitives.WriteInt32LittleEndian(dims[4..], height);
            hasher.AppendData(dims);

            for (var y = 0; y < height; y += stripMaxRows)
            {
                var rows = Math.Min(stripMaxRows, height - y);
                var byteCount = rows * stride;
                normalized.CopyPixels(new Int32Rect(0, y, width, rows), buffer, stride, 0);

                // Bgr32 最后一字节是填充，历史中按不透明处理。
                if (ignoreAlpha || normalized.Format == PixelFormats.Bgr32)
                {
                    var alpha = ignoreAlpha ? (byte)0 : byte.MaxValue;
                    for (var i = 3; i < byteCount; i += 4) buffer[i] = alpha;
                }

                hasher.AppendData(buffer.AsSpan(0, byteCount));
            }

            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 岛内即将把这条写回剪贴板：在冷却窗内吸收对应的回声变化而不重复入库。
    /// 线程安全（受 <see cref="_gate"/> 保护）。
    /// </summary>
    public void MarkSelfCopy(ShelfEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        string? imgFingerprint = null;
        if (entry.Kind == ShelfKind.Image && entry.HasImage)
        {
            imgFingerprint = ComputeImageFingerprint(entry.Image, ignoreAlpha: true);
        }

        lock (_gate)
        {
            _selfCopyKind = entry.Kind;
            _selfCopyText = entry.Kind == ShelfKind.Text ? entry.Text : null;
            _selfCopyImage = entry.Kind == ShelfKind.Image;
            _selfCopyImageFingerprint = entry.Kind == ShelfKind.Image ? imgFingerprint : null;
            // 文件条目：记下完整路径集合，剪贴板回读时按集合比对（顺序无关）
            _selfCopyFiles = entry.Kind == ShelfKind.File && !string.IsNullOrWhiteSpace(entry.Text)
                ? [entry.Text]
                : null;
            _selfCopyAt = UtcNow();
        }
    }

    private void ClearSelfCopyLocked()
    {
        _selfCopyKind = null;
        _selfCopyText = null;
        _selfCopyImage = false;
        _selfCopyImageFingerprint = null;
        _selfCopyFiles = null;
    }

    internal bool ConsumeSelfCopy(string? text, bool image, string[]? files = null, string? imageFingerprint = null)
    {
        lock (_gate)
        {
            return ConsumeSelfCopyLocked(text, image, files, imageFingerprint);
        }
    }

    private bool ConsumeSelfCopyLocked(string? text, bool image, string[]? files = null, string? imageFingerprint = null)
    {
        if (_selfCopyKind is null) return false;
        if (UtcNow() - _selfCopyAt > SelfCopyCooldown)
        {
            ClearSelfCopyLocked();
            return false;
        }

        // 文件优先：剪贴板里同时带 FileDrop 和文本时不能被当成文字那一条消费掉
        if (files is { Length: > 0 })
        {
            if (_selfCopyKind == ShelfKind.File
                && _selfCopyFiles is { Length: > 0 }
                && files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .SequenceEqual(_selfCopyFiles.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)))
            {
                return true;
            }

            ClearSelfCopyLocked();
            return false;
        }

        if (image)
        {
            if (_selfCopyKind == ShelfKind.Image && _selfCopyImage)
            {
                if (_selfCopyImageFingerprint is not null && imageFingerprint is not null)
                {
                    if (string.Equals(_selfCopyImageFingerprint, imageFingerprint, StringComparison.Ordinal))
                    {
                        // 保持指纹标记至冷却窗过期或捕获到不同图片，吸收同一张图的多次 WM_CLIPBOARDUPDATE 回声
                        return true;
                    }

                    ClearSelfCopyLocked();
                    return false;
                }

                ClearSelfCopyLocked();
                return true;
            }

            ClearSelfCopyLocked();
            return false;
        }

        if (_selfCopyKind == ShelfKind.Text && _selfCopyText is not null && text is not null)
        {
            if (string.Equals(_selfCopyText, text, StringComparison.Ordinal))
            {
                return true;
            }
        }

        ClearSelfCopyLocked();
        return false;
    }

    // ===== 剪贴板 =====

    /// <summary>
    /// 记一条文字。和最新一条相同就忽略（连续复制同一段不该刷屏）；
    /// 与更早的某条相同，就把那条挪到最前面，而不是再存一份。
    /// 须在 UI 线程调用。
    /// </summary>
    public void AddText(string text) => _ = TryAddText(text);

    internal bool TryAddText(string text)
    {
        bool changed;
        var absorbedAsSelfCopy = false;

        lock (_gate)
        {
            var now = Now();
            changed = EvictExpiredLocked(now) > 0;

            if (string.IsNullOrWhiteSpace(text))
            {
                if (changed) SaveLocked();
                absorbedAsSelfCopy = true;
            }
            else if (ConsumeSelfCopyLocked(text, image: false))
            {
                if (changed) SaveLocked();
                absorbedAsSelfCopy = true;
            }
            else if (Clipboard.Count > 0 && Clipboard[0].Kind == ShelfKind.Text && Clipboard[0].Text == text)
            {
                if (changed) SaveLocked();
            }
            else
            {
                for (var i = Clipboard.Count - 1; i > 0; i--)
                {
                    if (Clipboard[i].Kind == ShelfKind.Text && Clipboard[i].Text == text) Clipboard.RemoveAt(i);
                }

                Clipboard.Insert(0, new ShelfEntry { Kind = ShelfKind.Text, Text = text, At = ShelfEntry.ToUtc(now) });
                TrimClipboardLocked();
                SaveLocked();
                changed = true;
            }
        }

        if (changed) RaiseChanged();
        return !absorbedAsSelfCopy;
    }

    /// <summary>将位图无损编码为内存 PNG 字节流；失败返回 <c>null</c>。</summary>
    internal static byte[]? EncodePngBytes(BitmapSource? image)
    {
        if (image is null || image.PixelWidth <= 0 || image.PixelHeight <= 0) return null;
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从内存 PNG 字节解码为冻结的 <see cref="BitmapImage"/>；可指定缩略解码边长以省去整图光栅化。</summary>
    internal static BitmapSource? DecodePngBytes(
        byte[]? pngBytes,
        int? decodePixelWidth = null,
        int? decodePixelHeight = null)
    {
        if (pngBytes is null || pngBytes.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            if (decodePixelWidth is { } dw && dw > 0) bmp.DecodePixelWidth = dw;
            if (decodePixelHeight is { } dh && dh > 0) bmp.DecodePixelHeight = dh;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>直接从 PNG 字节按目标缩略像素解码，生成零原图引用的独立冻结缩略图。</summary>
    internal static BitmapSource? CreateThumbnailFromPng(
        byte[] pngBytes,
        int pixelWidth,
        int pixelHeight,
        int maxDimension = ThumbnailMaxPixels)
    {
        if (pixelWidth <= maxDimension && pixelHeight <= maxDimension)
            return DecodePngBytes(pngBytes);

        return pixelWidth >= pixelHeight
            ? DecodePngBytes(pngBytes, decodePixelWidth: maxDimension)
            : DecodePngBytes(pngBytes, decodePixelHeight: maxDimension);
    }

    /// <summary>
    /// 把任意位图缩放并拷贝为完全独立的新 <see cref="BitmapSource"/>（绝不经 <see cref="TransformedBitmap"/> 链住原大图）。
    /// </summary>
    internal static BitmapSource? CreateRasterizedThumbnail(BitmapSource? source, int maxDimension = ThumbnailMaxPixels)
    {
        if (source is null || source.PixelWidth <= 0 || source.PixelHeight <= 0) return null;
        try
        {
            var maxSide = Math.Max(source.PixelWidth, source.PixelHeight);
            var scale = maxSide > maxDimension ? (double)maxDimension / maxSide : 1.0;
            BitmapSource rasterSource = scale < 1.0
                ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
                : source;

            var targetW = Math.Max(1, rasterSource.PixelWidth);
            var targetH = Math.Max(1, rasterSource.PixelHeight);
            var format = rasterSource.Format;
            if (format.BitsPerPixel <= 0 || (format.BitsPerPixel % 8) != 0)
            {
                var converted = new FormatConvertedBitmap();
                converted.BeginInit();
                converted.Source = rasterSource;
                converted.DestinationFormat = PixelFormats.Pbgra32;
                converted.EndInit();
                rasterSource = converted;
                format = PixelFormats.Pbgra32;
                targetW = Math.Max(1, rasterSource.PixelWidth);
                targetH = Math.Max(1, rasterSource.PixelHeight);
            }

            var bpp = Math.Max(1, format.BitsPerPixel / 8);
            var stride = checked(targetW * bpp);
            var pixels = new byte[checked(stride * targetH)];
            rasterSource.CopyPixels(pixels, stride, 0);

            var independent = BitmapSource.Create(
                targetW, targetH, 96, 96, format, rasterSource.Palette, pixels, stride);
            independent.Freeze();
            return independent;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 记一张图片（只在内存，不落盘）。按标准化像素指纹去重：
    /// 栈顶相同跳过；更早条目相同则刷新置顶；自复制冷却窗内同指纹回声全部吸收。
    /// 存入时自动转为无损内存 PNG 字节 + 96px 独立缩略图，释放 21MB 级原始像素缓冲。
    /// 须在 UI 线程调用。
    /// </summary>
    public void AddImage(BitmapSource image) => _ = TryAddImage(image, out _);

    internal bool TryAddImage(BitmapSource image) => TryAddImage(image, out _);

    internal bool TryAddImage(BitmapSource image, out BitmapSource? thumbnail)
    {
        ArgumentNullException.ThrowIfNull(image);

        bool checkEcho;
        lock (_gate) checkEcho = _selfCopyImage;
        var echoFingerprint = checkEcho ? ComputeImageFingerprint(image, ignoreAlpha: true) : null;
        var fingerprint = ComputeImageFingerprint(image);
        var pixelWidth = image.PixelWidth;
        var pixelHeight = image.PixelHeight;
        bool evicted;
        byte[]? reusedPngBytes = null;
        BitmapSource? reusedThumb = null;
        var needEncode = false;

        lock (_gate)
        {
            var now = Now();
            evicted = EvictExpiredLocked(now) > 0;
            if (evicted) SaveLocked();

            if (ConsumeSelfCopyLocked(null, image: true, imageFingerprint: echoFingerprint))
            {
                if (evicted) RaiseChanged();
                thumbnail = null;
                return false;
            }

            if (fingerprint is not null
                && Clipboard.Count > 0
                && Clipboard[0].Kind == ShelfKind.Image
                && string.Equals(Clipboard[0].ImageFingerprint, fingerprint, StringComparison.Ordinal))
            {
                // 最新一条已是同一张图片，不重复插入
                if (evicted) RaiseChanged();
                thumbnail = Clipboard[0].Thumbnail ?? CreateRasterizedThumbnail(image);
                return true;
            }

            if (fingerprint is not null)
            {
                for (var i = Clipboard.Count - 1; i > 0; i--)
                {
                    var existing = Clipboard[i];
                    if (existing.Kind == ShelfKind.Image
                        && string.Equals(existing.ImageFingerprint, fingerprint, StringComparison.Ordinal))
                    {
                        reusedPngBytes ??= existing.ImagePngBytes;
                        reusedThumb ??= existing.Thumbnail;
                        break;
                    }
                }
            }

            needEncode = reusedPngBytes is null;
        }

        // 在锁外完成 PNG 无损压缩与 96px 缩略图解码，减少 _gate 持有时间
        var pngBytes = needEncode ? EncodePngBytes(image) : reusedPngBytes;
        thumbnail = reusedThumb
            ?? (pngBytes is { Length: > 0 }
                ? CreateThumbnailFromPng(pngBytes, pixelWidth, pixelHeight)
                : null)
            ?? CreateRasterizedThumbnail(image);

        lock (_gate)
        {
            var now = Now();
            if (EvictExpiredLocked(now) > 0)
            {
                evicted = true;
                SaveLocked();
            }

            string? reusedTempPath = null;
            if (fingerprint is not null)
            {
                for (var i = Clipboard.Count - 1; i > 0; i--)
                {
                    var existing = Clipboard[i];
                    if (existing.Kind == ShelfKind.Image
                        && string.Equals(existing.ImageFingerprint, fingerprint, StringComparison.Ordinal))
                    {
                        if (reusedTempPath is null
                            && !string.IsNullOrWhiteSpace(existing.DragTempPath)
                            && File.Exists(existing.DragTempPath))
                        {
                            reusedTempPath = existing.DragTempPath;
                        }
                        else
                        {
                            TryDeleteDragTempFile(existing);
                        }

                        Clipboard.RemoveAt(i);
                    }
                }
            }

            var entry = pngBytes is { Length: > 0 }
                ? new ShelfEntry
                {
                    Kind = ShelfKind.Image,
                    ImagePngBytes = pngBytes,
                    ImagePixelWidth = pixelWidth,
                    ImagePixelHeight = pixelHeight,
                    Thumbnail = thumbnail,
                    ImageFingerprint = fingerprint,
                    DragTempPath = reusedTempPath,
                    At = ShelfEntry.ToUtc(now),
                }
                : new ShelfEntry
                {
                    Kind = ShelfKind.Image,
                    Image = image,
                    ImagePixelWidth = pixelWidth,
                    ImagePixelHeight = pixelHeight,
                    Thumbnail = thumbnail,
                    ImageFingerprint = fingerprint,
                    DragTempPath = reusedTempPath,
                    At = ShelfEntry.ToUtc(now),
                };

            Clipboard.Insert(0, entry);
            TrimClipboardLocked();
        }

        RaiseChanged();
        return true;
    }

    /// <summary>
    /// 记一组从系统剪贴板复制的文件（剪贴板历史页也能拖出来用）。
    /// 与 Files 页相互独立：这里记的是"用户复制过什么"，Files 页记的是"用户拖进来什么"。
    /// 须在 UI 线程调用。
    /// </summary>
    public void AddClipboardFiles(IEnumerable<string> paths) => _ = TryAddClipboardFiles(paths);

    internal bool TryAddClipboardFiles(IEnumerable<string> paths)
    {
        bool evicted;
        var added = 0;
        var absorbedAsSelfCopy = false;

        var validPaths = paths
            .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            .ToArray();

        lock (_gate)
        {
            var now = Now();
            evicted = EvictExpiredLocked(now) > 0;

            if (validPaths.Length == 0)
            {
                if (evicted) SaveLocked();
                absorbedAsSelfCopy = true;
            }
            else if (ConsumeSelfCopyLocked(null, image: false, files: validPaths))
            {
                if (evicted) SaveLocked();
                absorbedAsSelfCopy = true;
            }
            else
            {
                foreach (var path in validPaths)
                {
                    // 和最新一条相同就忽略；与更早的某条相同则挪到最前面
                    if (Clipboard.Count > 0
                        && Clipboard[0].Kind == ShelfKind.File
                        && string.Equals(Clipboard[0].Text, path, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    for (var i = Clipboard.Count - 1; i > 0; i--)
                    {
                        if (Clipboard[i].Kind == ShelfKind.File
                            && string.Equals(Clipboard[i].Text, path, StringComparison.OrdinalIgnoreCase))
                        {
                            Clipboard.RemoveAt(i);
                        }
                    }

                    Clipboard.Insert(0, new ShelfEntry
                    {
                        Kind = ShelfKind.File,
                        Text = path,
                        IsTemporary = IsTemporaryPath(path),
                        At = ShelfEntry.ToUtc(now),
                    });
                    added++;
                }

                if (added > 0)
                {
                    TrimClipboardLocked();
                    SaveLocked();
                }
                else if (evicted)
                {
                    SaveLocked();
                }
            }
        }

        if (evicted || added > 0) RaiseChanged();
        return !absorbedAsSelfCopy;
    }

    /// <summary>
    /// 清空剪贴板历史，先同步落盘确认成功后再清理内存与关联临时文件（绝不删除磁盘上的用户真实文件）。
    /// 须在 UI 线程调用；若落盘失败则返回 <c>false</c> 并保留内存状态以便重试。
    /// </summary>
    public bool TryClearClipboard() =>
        TryClearCore(clearClipboard: true, clearFiles: false, nameof(TryClearClipboard), out _);

    /// <summary>清空剪贴板历史并删除相关临时文件（绝不删除磁盘上的用户真实文件）。须在 UI 线程调用。</summary>
    public void ClearClipboard() => _ = TryClearClipboard();

    // ===== 文件 =====

    /// <summary>向文件中转页添加文件条目。须在 UI 线程调用。</summary>
    public void AddFiles(IEnumerable<string> paths, bool? isTemporary = null)
    {
        bool evicted;
        var added = 0;

        lock (_gate)
        {
            var now = Now();
            evicted = EvictExpiredLocked(now) > 0;

            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (Files.Any(f => string.Equals(f.Text, path, StringComparison.OrdinalIgnoreCase))) continue;

                var temp = isTemporary ?? IsTemporaryPath(path);
                Files.Insert(0, new ShelfEntry
                {
                    Kind = ShelfKind.File,
                    Text = path,
                    IsTemporary = temp,
                    At = ShelfEntry.ToUtc(now)
                });
                added++;
            }

            if (added > 0)
            {
                TrimListLocked(Files, MaxFiles);
                SaveLocked();
            }
            else if (evicted)
            {
                SaveLocked();
            }
        }

        if (evicted || added > 0) RaiseChanged();
    }

    /// <summary>移除指定条目并清理关联临时文件（含图片拖拽 PNG）。须在 UI 线程调用。</summary>
    public void Remove(ShelfEntry entry)
    {
        bool evicted;
        bool removed;

        lock (_gate)
        {
            evicted = EvictExpiredLocked(Now()) > 0;
            removed = Clipboard.Remove(entry) | Files.Remove(entry);
            if (removed)
            {
                TryDeletePhysicalFile(entry);
                SaveLocked();
            }
            else if (evicted)
            {
                SaveLocked();
            }
        }

        if (evicted || removed) RaiseChanged();
    }

    /// <summary>
    /// 清空中转文件列表，先同步落盘确认成功后再清理内存与关联临时文件（绝不删除磁盘上的用户真实文件）。
    /// 须在 UI 线程调用；若落盘失败则返回 <c>false</c> 并保留内存状态以便重试。
    /// </summary>
    public bool TryClearFiles() =>
        TryClearCore(clearClipboard: false, clearFiles: true, nameof(TryClearFiles), out _);

    /// <summary>清空文件中转页并清理关联临时文件（绝不删除磁盘上的用户真实文件）。须在 UI 线程调用。</summary>
    public int ClearFiles() =>
        TryClearCore(clearClipboard: false, clearFiles: true, nameof(ClearFiles), out var clearedCount)
            ? clearedCount
            : 0;

    /// <summary>
    /// 同时清空剪贴板历史与文件中转站，先同步落盘确认成功后再清理内存与关联临时文件。
    /// 须在 UI 线程调用；若落盘失败则返回 <c>false</c> 并保留内存状态以便重试。
    /// </summary>
    public bool TryClearAll() =>
        TryClearCore(clearClipboard: true, clearFiles: true, nameof(TryClearAll), out _);

    /// <summary>同时清空剪贴板历史与文件中转站并清理关联临时文件。须在 UI 线程调用。</summary>
    public void ClearAll() => _ = TryClearAll();

    private bool TryClearCore(bool clearClipboard, bool clearFiles, string operationName, out int clearedCount)
    {
        clearedCount = 0;
        LastClearFailureCount = 0;
        // 冷启动读锁期间还不知道另一页的内容，不能用只有本次增量的快照清空。
        if (_needsInitialRead && !TryLoad(flushChanges: false))
        {
            LastClearFailureCount = 1;
            return false;
        }

        // 与防抖写盘使用同一锁顺序，先提交删除计划，索引不可写时绝不动副本。
        lock (_writeGate)
        lock (_gate)
        {
            var plan = SnapshotLocked();
            if (clearClipboard)
            {
                plan.Clipboard.Clear();
                plan.ClipboardFiles.RemoveAll(item => !IsTemporaryPath(item.Text));
            }
            if (clearFiles) plan.Files.RemoveAll(item => !IsTemporaryPath(item.Text));

            if ((File.Exists(_dataPath) || plan.Clipboard.Count + plan.ClipboardFiles.Count + plan.Files.Count > 0)
                && !TryWritePayload(plan, operationName))
            {
                LastClearFailureCount = 1;
                return false;
            }

            try { _saveTimer.Change(Timeout.Infinite, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
            _pendingSave = null;

            // 跨页引用同一副本时，保留仍有引用的实体。索引中暂留目标副本，删除成功后才摘除。
            var retained = clearClipboard && clearFiles ? null : clearClipboard ? Files : Clipboard;
            var failures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool updatePlan = false;
            int ClearEntries(ObservableCollection<ShelfEntry> entries)
            {
                var before = entries.Count;
                for (var i = before - 1; i >= 0; i--)
                {
                    var entry = entries[i];
                    var path = PhysicalPath(entry);
                    if (path is not null && IsTemporaryPath(path))
                    {
                        var shared = retained?.Any(other => PhysicalPath(other) is { } keep
                            && (string.Equals(path, keep, StringComparison.OrdinalIgnoreCase)
                                || IsSubPathOf(keep, path))) == true;
                        if (!shared && !DeleteManagedCopy(path, entry.Kind == ShelfKind.File))
                        {
                            failures.Add(path);
                            continue;
                        }
                        if (entry.Kind == ShelfKind.File) updatePlan = true;
                        else entry.DragTempPath = null;
                    }
                    entries.RemoveAt(i);
                }
                return before - entries.Count;
            }

            if (clearClipboard) clearedCount += ClearEntries(Clipboard);
            if (clearFiles) clearedCount += ClearEntries(Files);
            LastClearFailureCount = failures.Count;
            if (updatePlan && !TryWritePayload(SnapshotLocked(), operationName))
            {
                // 极少数情况下第二次写盘前索引又被占用，保留重试快照。
                SaveLocked();
                LastClearFailureCount++;
            }

            // 两页共用同一备份。保留另一页时不能单独擦除其备份；清成空后，空列表也可重试。
            if ((clearClipboard && clearFiles) || (Clipboard.Count == 0 && Files.Count == 0))
                LastClearFailureCount += DeleteCorruptBackups();
        }

        if (clearedCount > 0) RaiseChanged();
        return LastClearFailureCount == 0;
    }

    // ===== 拖出支持 =====

    /// <summary>
    /// 为内存图片条目懒生成位于 <see cref="TempDir"/> 的 PNG 文件（<c>clip-&lt;short-id&gt;.png</c>），
    /// 供外部拖拽（<c>DataFormats.FileDrop</c>）使用。若磁盘上已有缓存则直接复用；
    /// 淘汰、移除、清空或释放时均会物理删除。
    /// </summary>
    public string? PrepareImageForDrag(ShelfEntry item)
    {
        if (item is null || item.Kind != ShelfKind.Image || !item.HasImage) return null;

        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(item.DragTempPath) && File.Exists(item.DragTempPath))
            {
                return item.DragTempPath;
            }

            var shortId = !string.IsNullOrWhiteSpace(item.ImageFingerprint) && item.ImageFingerprint.Length >= 8
                ? item.ImageFingerprint[..8].ToLowerInvariant()
                : Guid.NewGuid().ToString("N")[..8];
            var targetPath = Path.Combine(_tempDir, $"clip-{shortId}-{Guid.NewGuid().ToString("N")[..4]}.png");
            var tmpPath = targetPath + ".tmp";

            try
            {
                Directory.CreateDirectory(_tempDir);

                if (item.ImagePngBytes is { Length: > 0 } pngBytes)
                {
                    File.WriteAllBytes(tmpPath, pngBytes);
                }
                else if (item.Image is { } rawBmp)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(rawBmp));
                    using var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    encoder.Save(fs);
                }
                else
                {
                    return null;
                }

                File.Move(tmpPath, targetPath, overwrite: true);
                item.DragTempPath = targetPath;
                return targetPath;
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
                return null;
            }
        }
    }

    /// <summary>获取条目用于拖拽的文本负载；非文本条目返回 <c>null</c>。</summary>
    public string? GetDragText(ShelfEntry item)
    {
        if (item is null || item.Kind != ShelfKind.Text || string.IsNullOrEmpty(item.Text))
            return null;
        return item.Text;
    }

    /// <summary>
    /// 获取条目用于 <c>DataFormats.FileDrop</c> 拖拽的文件路径数组：
    /// 文件条目返回原路径（若本地路径已失效则返回 <c>null</c>）；
    /// 图片条目通过 <see cref="PrepareImageForDrag"/> 懒生成临时 PNG 并返回单元素数组。
    /// </summary>
    public string[]? GetDragFiles(ShelfEntry item)
    {
        if (item is null) return null;

        switch (item.Kind)
        {
            case ShelfKind.File:
                if (string.IsNullOrWhiteSpace(item.Text)) return null;
                if (!item.Text.StartsWith(@"\\", StringComparison.Ordinal)
                    && !File.Exists(item.Text)
                    && !Directory.Exists(item.Text))
                {
                    return null;
                }
                return [item.Text];

            case ShelfKind.Image:
                var pngPath = PrepareImageForDrag(item);
                return string.IsNullOrEmpty(pngPath) ? null : [pngPath];

            default:
                return null;
        }
    }

    /// <summary>测试辅助：在受锁保护下注入精确时间戳条目，并补齐图片指纹。</summary>
    internal void AddTestEntry(ShelfMode tab, ShelfEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind == ShelfKind.Image && entry.HasImage && entry.ImageFingerprint is null)
        {
            entry.ImageFingerprint = ComputeImageFingerprint(entry.Image);
        }

        lock (_gate)
        {
            var list = tab == ShelfMode.Files ? Files : Clipboard;
            list.Insert(0, entry);
        }
    }

    // ===== 淘汰与暂存物理文件清理 =====

    /// <summary>
    /// 主动淘汰超过 5 小时的剪贴板和文件中转条目，并物理清理暂存文件。须在 UI 线程调用。
    /// </summary>
    public int EvictExpired(DateTime? currentTime = null)
    {
        int removed;
        lock (_gate)
        {
            removed = EvictExpiredLocked(currentTime ?? Now());
            if (removed > 0)
            {
                SaveLocked();
            }
        }

        if (removed > 0)
        {
            RaiseChanged();
        }

        return removed;
    }

    private int EvictExpiredLocked(DateTime now)
    {
        var removed = 0;

        for (var i = Clipboard.Count - 1; i >= 0; i--)
        {
            var entry = Clipboard[i];
            if (entry.IsExpired(now, _clipboardTtl))
            {
                Clipboard.RemoveAt(i);
                TryDeletePhysicalFile(entry);
                removed++;
            }
        }

        for (var i = Files.Count - 1; i >= 0; i--)
        {
            var entry = Files[i];
            if (entry.IsExpired(now, _filesTtl))
            {
                Files.RemoveAt(i);
                TryDeletePhysicalFile(entry);
                removed++;
            }
        }

        SweepStaleClipTempFilesLocked(now);
        return removed;
    }

    private void SweepStaleClipTempFilesLocked(DateTime now)
    {
        try
        {
            if (!Directory.Exists(_tempDir)) return;

            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in Clipboard)
            {
                if (!string.IsNullOrWhiteSpace(entry.DragTempPath))
                    active.Add(Path.GetFullPath(entry.DragTempPath));
            }

            var nowUtc = now.Kind == DateTimeKind.Utc ? now : now.ToUniversalTime();
            var tempSweepTtl = _clipboardTtl ?? Ttl;
            foreach (var file in Directory.EnumerateFiles(_tempDir, "clip-*.png"))
            {
                try
                {
                    var full = Path.GetFullPath(file);
                    if (active.Contains(full) || !IsSafeToDelete(full)) continue;
                    if (nowUtc - File.GetLastWriteTimeUtc(full) >= tempSweepTtl)
                    {
                        File.Delete(full);
                    }
                }
                catch (Exception ex)
                {
                    Diag.Log($"ShelfStore 清理过期拖拽临时文件失败 ({file}): {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch
        {
            // 忽略临时目录枚举异常
        }
    }

    private static string? PhysicalPath(ShelfEntry entry) => entry.Kind switch
    {
        ShelfKind.File => entry.Text,
        ShelfKind.Image => entry.DragTempPath,
        _ => null,
    };

    private void TryDeleteDragTempFile(ShelfEntry entry)
    {
        if (entry.DragTempPath is { } path && DeleteManagedCopy(path, allowDirectory: false))
            entry.DragTempPath = null;
    }

    public void TryDeletePhysicalFile(ShelfEntry entry)
    {
        if (entry is null) return;
        if (entry.Kind == ShelfKind.Image) TryDeleteDragTempFile(entry);
        else if (entry.Kind == ShelfKind.File && IsTemporaryPath(entry.Text))
            _ = DeleteManagedCopy(entry.Text, allowDirectory: true);
    }

    private bool DeleteManagedCopy(string path, bool allowDirectory)
    {
        // IsTemporary 来自磁盘，不能作为删除授权。只允许当前实例自己的暂存根目录。
        if (!IsSafeToDelete(path)) return false;
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (allowDirectory && Directory.Exists(fullPath))
                Directory.Delete(fullPath, recursive: true);
            else
                File.Delete(fullPath);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log($"ShelfStore 删除暂存物理文件失败: {ex.GetType().Name}");
            return false;
        }
    }

    public bool IsTemporaryPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && TemporaryRoots().Any(root => IsSubPathOf(path, root));

    private IEnumerable<string> TemporaryRoots()
    {
        yield return _tempDir;
        yield return Path.Combine(_dataDir, "Staging");
    }

    /// <summary>
    /// 物理删除前的唯一闸门：完整路径（GetFullPath 规整 ..）必须严格位于某个暂存根目录之内（不含根本身），
    /// 并且从目标到该根目录（含）的每一级都不是重解析点（联接点 / 符号链接）——
    /// 否则 Staging 被换成指向用户文档的 junction 时，字符串包含检查会被绕过。
    /// </summary>
    private bool IsSafeToDelete(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            foreach (var root in TemporaryRoots())
            {
                var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if (!IsSubPathOf(fullPath, fullRoot)) continue;

                // 自目标向上逐级检查，直到暂存根目录（含）
                var current = fullPath;
                while (true)
                {
                    if (File.Exists(current) || Directory.Exists(current))
                    {
                        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                    }

                    if (string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase)) return true;

                    var parent = Path.GetDirectoryName(current);
                    if (string.IsNullOrEmpty(parent) || parent.Length >= current.Length) return false;
                    current = parent;
                }
            }
        }
        catch
        {
            // 任何异常一律视为不安全，绝不删除
        }
        return false;
    }

    private static bool IsSubPathOf(string path, string parentDir)
    {
        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var fullParent = Path.GetFullPath(parentDir);
            if (!fullParent.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                fullParent += Path.DirectorySeparatorChar;
            }
            return fullPath.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private int TrimListLocked(IList<ShelfEntry> list, int max)
    {
        var removed = 0;
        while (list.Count > max)
        {
            var entry = list[list.Count - 1];
            list.RemoveAt(list.Count - 1);
            TryDeletePhysicalFile(entry);
            removed++;
        }
        return removed;
    }

    /// <summary>
    /// 剪贴板历史按类型分别限额：文字 + 文件路径共用 <see cref="MaxClipboardText"/>，图片单独 <see cref="MaxClipboardImages"/>。
    /// 以前对整个混合列表套同一个上限：加一张图就把整段历史截到 10 条（文字永久丢失），
    /// 反过来文字上限又能让 30 张 4K 位图常驻内存。这里从尾部（最旧）开始逐类计数，只淘汰超额的那一类。
    /// 被淘汰的图片：引用随条目移出集合即释放（BitmapSource 无需 Dispose），拖拽临时 PNG 物理删除。
    /// </summary>
    private void TrimClipboardLocked() => _ = TrimClipboardListLocked(Clipboard);

    private int TrimClipboardListLocked(IList<ShelfEntry> list)
    {
        var texts = 0;
        var images = 0;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Kind == ShelfKind.Image) images++;
            else texts++;
        }
        if (texts <= MaxClipboardText && images <= MaxClipboardImages) return 0;

        var removed = 0;
        for (var i = list.Count - 1; i >= 0 && (texts > MaxClipboardText || images > MaxClipboardImages); i--)
        {
            var entry = list[i];
            if (entry.Kind == ShelfKind.Image)
            {
                if (images <= MaxClipboardImages) continue;
                images--;
            }
            else
            {
                if (texts <= MaxClipboardText) continue;
                texts--;
            }

            list.RemoveAt(i);
            TryDeletePhysicalFile(entry);
            removed++;
        }
        return removed;
    }

    // ===== 落盘 =====

    /// <summary>立即把当前内容同步写盘（不走防抖）。</summary>
    public void Save()
    {
        lock (_gate)
        {
            SaveLocked();
        }
        Flush();
    }

    /// <summary>
    /// 同步写掉防抖中尚未落盘的快照（退出 / Dispose 时调用）。没有待写内容时什么也不做。
    /// 不得在持有 <see cref="_gate"/> 时调用（锁顺序：_writeGate → _gate）。
    /// </summary>
    public void Flush()
    {
        try { _saveTimer.Change(Timeout.Infinite, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
        WritePendingSave();
    }

    /// <summary>在 <see cref="_gate"/> 内拍下当前内容快照，300ms 防抖后由后台线程写盘。</summary>
    private void SaveLocked()
    {
        try
        {
            _pendingSave = SnapshotLocked();
            _saveTimer.Change(SaveDebounce, Timeout.InfiniteTimeSpan);
        }
        catch
        {
            // 存不下来不该让面板崩掉：这一份历史丢了就丢了
        }
    }

    private void WritePendingSave(bool fromTimer = false)
    {
        if (_needsInitialRead)
        {
            // 恢复读取会改动绑定集合，只在 UI 线程（或测试宿主显式 Flush）执行。
            if (fromTimer)
            {
                if (!_isDisposed && System.Windows.Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher)
                    dispatcher.InvokeAsync(() => { if (!_isDisposed) Flush(); });
                return;
            }
            if (!TryLoad(flushChanges: false)) return;
        }

        lock (_writeGate)
        {
            Persisted? payload;
            lock (_gate)
            {
                if (_needsInitialRead) return;
                payload = _pendingSave;
                _pendingSave = null;
            }
            if (payload is null || TryWritePayload(payload, nameof(WritePendingSave))) return;

            // 重读成功后索引可能仍禁止替换。保留未加密的内存快照，优先使用期间采集到的新版。
            lock (_gate)
            {
                _pendingSave ??= payload;
                if (!_isDisposed) _saveTimer.Change(RetryDelay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private bool TryWritePayload(Persisted payload, string operationName)
    {
        try
        {
            // 剪贴板文字可能含密码等敏感内容：落盘前以 DPAPI（CurrentUser）加密。
            // 加密放在写入路径执行，不占 UI 线程；加密失败的条目宁可不存也不写明文。
            var encrypted = new List<PersistedItem>(payload.Clipboard.Count);
            foreach (var item in payload.Clipboard)
            {
                try
                {
                    encrypted.Add(new PersistedItem
                    {
                        Text = SecureText.Protect(item.Text),
                        At = item.At,
                        IsTemporary = item.IsTemporary,
                        Order = item.Order,
                    });
                }
                catch (Exception ex)
                {
                    Diag.Log($"ShelfStore.{operationName} DPAPI 加密跳过条目: {ex.GetType().Name}: {ex.Message}");
                }
            }
            AtomicFile.WriteJson(_dataPath, new Persisted
            {
                Clipboard = encrypted,
                ClipboardFiles = payload.ClipboardFiles,
                Files = payload.Files,
            }, JsonOptions);
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log($"ShelfStore.{operationName} 写盘失败 ({_dataPath}): {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private Persisted SnapshotLocked() => BuildSnapshotLocked(includeClipboard: true, includeFiles: true);

    private Persisted BuildSnapshotLocked(bool includeClipboard, bool includeFiles)
    {
        var payload = new Persisted
        {
            // 文字与文件分开存：旧版本 shelf.json 没有 ClipboardFiles 字段，
            // 反序列化时会得到空列表，完全兼容
            // 文字与文件分两个数组存，重启后要靠 Order（在混合列表里的位置）还原原来的交错顺序；
            // 图片不落盘，Order 留空洞无妨，只用于相对排序。
            Clipboard = includeClipboard
                ? Clipboard
                    .Select((e, index) => (e, index))
                    .Where(x => x.e.Kind == ShelfKind.Text)
                    .Select(x => new PersistedItem
                    {
                        Text = x.e.Text,
                        At = ShelfEntry.ToUtc(x.e.At),
                        IsTemporary = x.e.IsTemporary,
                        Order = x.index,
                    })
                    .ToList()
                : [],
            ClipboardFiles = includeClipboard
                ? Clipboard
                    .Select((e, index) => (e, index))
                    .Where(x => x.e.Kind == ShelfKind.File)
                    .Select(x => new PersistedItem
                    {
                        Text = x.e.Text,
                        At = ShelfEntry.ToUtc(x.e.At),
                        IsTemporary = x.e.IsTemporary,
                        Order = x.index,
                    })
                    .ToList()
                : [],
            Files = includeFiles
                ? Files
                    .Select((e, index) => new PersistedItem
                    {
                        Text = e.Text,
                        At = ShelfEntry.ToUtc(e.At),
                        IsTemporary = e.IsTemporary,
                        Order = index,
                    })
                    .ToList()
                : [],
        };

        return payload;
    }

    /// <summary>从本地 <c>shelf.json</c> 加载历史条目并立即淘汰超期项。须在 UI 线程调用。</summary>
    public void Load() => _ = TryLoad(flushChanges: true);

    private bool TryLoad(bool flushChanges)
    {
        var evicted = 0;
        var needFlush = false;
        var changed = false;

        lock (_writeGate)
        lock (_gate)
        {
            if (!TryReadPersistedPayload(out var payload, out var isTransientError) && isTransientError)
            {
                if (!_hasLoaded)
                {
                    _needsInitialRead = true;
                    if (!_isDisposed) _saveTimer.Change(RetryDelay, Timeout.InfiniteTimeSpan);
                }
                return false;
            }

            var mergeLocal = _needsInitialRead;
            _needsInitialRead = false;
            _hasLoaded = true;
            if (payload is null && !mergeLocal)
            {
                if (Clipboard.Count > 0 || Files.Count > 0)
                {
                    Clipboard.Clear();
                    Files.Clear();
                    changed = true;
                }
            }
            else
            {
                payload ??= new Persisted();
                var now = Now();
                var dirty = mergeLocal && _pendingSave is not null;
                // 先在临时集合内完成解析、校验、过期淘汰与容量裁剪，再原子替换实时集合，
                // 保证重复 Load() 幂等，且读取/解析阶段失败不会撕裂或清空现有内存状态。
                var loadedClip = new List<(ShelfEntry Entry, int? Order)>();

                foreach (var item in payload.Clipboard ?? [])
                {
                    if (item is null || string.IsNullOrWhiteSpace(item.Text))
                    {
                        dirty = true;
                        continue;
                    }

                    string text;
                    if (SecureText.IsProtected(item.Text))
                    {
                        // 换用户 / 换机器后解不开：丢弃该条
                        if (!SecureText.TryUnprotect(item.Text, out text) || string.IsNullOrWhiteSpace(text))
                        {
                            dirty = true;
                            continue;
                        }
                    }
                    else
                    {
                        // 旧版明文条目：照常读入，并标脏以便立即以密文重写
                        text = item.Text;
                        dirty = true;
                    }

                    var entry = new ShelfEntry
                    {
                        Kind = ShelfKind.Text,
                        Text = text,
                        At = item.At,
                        IsTemporary = item.IsTemporary,
                    };

                    if (entry.IsExpired(now, _clipboardTtl))
                    {
                        dirty = true;
                        continue;
                    }

                    loadedClip.Add((entry, item.Order));
                }

                // ClipboardFiles 存的是用户曾经复制过的系统文件路径，本质上是瞬时剪贴板历史：
                // 重启时若本地路径已失效则直接剪枝（UNC \\ 路径跳过探测避免启动阻塞网络）。
                foreach (var item in payload.ClipboardFiles ?? [])
                {
                    if (item is null || string.IsNullOrWhiteSpace(item.Text))
                    {
                        dirty = true;
                        continue;
                    }

                    var entry = new ShelfEntry
                    {
                        Kind = ShelfKind.File,
                        Text = item.Text,
                        At = item.At,
                        IsTemporary = item.IsTemporary,
                    };

                    if (entry.IsExpired(now, _clipboardTtl))
                    {
                        dirty = true;
                        TryDeletePhysicalFile(entry);
                        continue;
                    }

                    if (item.Text.StartsWith(@"\\", StringComparison.Ordinal)
                        || File.Exists(item.Text)
                        || Directory.Exists(item.Text))
                    {
                        loadedClip.Add((entry, item.Order));
                    }
                    else
                    {
                        dirty = true;
                    }
                }

                var orderedClip = RestoreOrder(loadedClip);
                if (mergeLocal) MergeNewEntries(orderedClip, Clipboard);
                if (TrimClipboardListLocked(orderedClip) > 0)
                {
                    dirty = true;
                }

                // Files 页是用户显式拖入的中转站：故意保留本地已缺失的文件条目，
                // 让列表继续显示 "missing / 文件已不在"，提醒用户文件已被移动或删除而非静默消失。
                var loadedFiles = new List<(ShelfEntry Entry, int? Order)>();
                foreach (var item in payload.Files ?? [])
                {
                    if (item is null || string.IsNullOrWhiteSpace(item.Text))
                    {
                        dirty = true;
                        continue;
                    }

                    var entry = new ShelfEntry
                    {
                        Kind = ShelfKind.File,
                        Text = item.Text,
                        At = item.At,
                        IsTemporary = item.IsTemporary,
                    };

                    if (entry.IsExpired(now, _filesTtl))
                    {
                        dirty = true;
                        TryDeletePhysicalFile(entry);
                        continue;
                    }

                    loadedFiles.Add((entry, item.Order));
                }

                var orderedFiles = RestoreOrder(loadedFiles);
                if (mergeLocal) MergeNewEntries(orderedFiles, Files);
                if (TrimListLocked(orderedFiles, MaxFiles) > 0)
                {
                    dirty = true;
                }

                if (Clipboard.Count > 0 || orderedClip.Count > 0)
                {
                    Clipboard.Clear();
                    foreach (var entry in orderedClip)
                    {
                        Clipboard.Add(entry);
                    }
                    changed = true;
                }

                if (Files.Count > 0 || orderedFiles.Count > 0)
                {
                    Files.Clear();
                    foreach (var entry in orderedFiles)
                    {
                        Files.Add(entry);
                    }
                    changed = true;
                }

                // 先停掉旧防抖快照，避免比本次 Load 更早的待写盘数据在后续刷盘覆盖刚加载的磁盘状态
                try { _saveTimer.Change(Timeout.Infinite, Timeout.Infinite); }
                catch (ObjectDisposedException) { }
                _pendingSave = null;

                evicted = EvictExpiredLocked(now);
                if (dirty || evicted > 0)
                {
                    SaveLocked();
                    needFlush = true;
                }
            }
        }

        // 启动时的剪枝 / 超限裁剪 / 明文转密文重写直接同步落盘，不等防抖
        if (needFlush && flushChanges)
        {
            Flush();
        }

        if (changed || evicted > 0)
        {
            RaiseChanged();
        }
        return true;
    }

    private static void MergeNewEntries(List<ShelfEntry> history, ObservableCollection<ShelfEntry> additions)
    {
        if (additions.Count == 0) return;
        // 保留新条目的顺序、时间戳和内存图片。只按同类型比较，文本区分大小写，Windows 路径不区分。
        history.RemoveAll(old => additions.Any(current =>
            old.Kind == current.Kind && string.Equals(old.Text, current.Text,
                old.Kind == ShelfKind.File ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)));
        history.InsertRange(0, additions);
    }

    private bool TryReadPersistedPayload(out Persisted? payload, out bool isTransientError)
    {
        payload = null;
        isTransientError = false;
        try
        {
            var json = File.ReadAllText(_dataPath);
            payload = JsonSerializer.Deserialize<Persisted>(json, JsonOptions);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diag.Log($"ShelfStore.Load 临时读取失败，保留当前内存状态 ({_dataPath}): {ex.GetType().Name}: {ex.Message}");
            isTransientError = true;
            return false;
        }
        catch (Exception ex)
        {
            // 文件损坏先备份为 .corrupt 再回落为空历史，不阻塞启动
            Diag.Log($"ShelfStore.Load 解析失败，备份损坏文件 ({_dataPath}): {ex.GetType().Name}: {ex.Message}");
            AtomicFile.BackupCorrupt(_dataPath);
            return false;
        }
    }

    /// <summary>
    /// 还原条目的原始顺序（新在前）。新版数据每条都带 Order（落盘时在列表中的下标），直接按它排；
    /// 旧版数据没有 Order：保持文件中的原有顺序（与旧版加载行为一致），
    /// 避免以前"先全部文字、再全部文件"把顺序打乱。
    /// </summary>
    private static List<ShelfEntry> RestoreOrder(List<(ShelfEntry Entry, int? Order)> loaded)
    {
        if (loaded.Count == 0) return [];
        if (loaded.TrueForAll(x => x.Order is not null))
        {
            return loaded.OrderBy(x => x.Order!.Value).Select(x => x.Entry).ToList();
        }
        // 旧版数据没有 Order：保持文件中的原有顺序（与旧版加载行为一致）。纯字符串条目的时间戳是读入时刻，
        // 按时间排序会把顺序颠倒；下次保存后即带上 Order。
        return loaded.Select(x => x.Entry).ToList();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new PersistedItemConverter() },
    };

    [JsonConverter(typeof(PersistedItemConverter))]
    public sealed class PersistedItem
    {
        public string Text { get; set; } = "";
        /// <summary>时间戳（UTC）。旧版数据里的本地时间在读入时折算成 UTC。</summary>
        public DateTime At { get; set; } = DateTime.UtcNow;
        public bool IsTemporary { get; set; }
        /// <summary>在所属列表（剪贴板为文字/文件/图片混合列表）中的位置；旧版数据没有此字段（null）。</summary>
        public int? Order { get; set; }
    }

    public sealed class PersistedItemConverter : JsonConverter<PersistedItem>
    {
        public override PersistedItem? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType == JsonTokenType.String)
            {
                // 向下兼容旧版数据：纯字符串数组，赋予当前时间
                return new PersistedItem
                {
                    Text = reader.GetString() ?? "",
                    At = DateTime.UtcNow,
                    IsTemporary = false,
                };
            }

            if (reader.TokenType == JsonTokenType.StartObject)
            {
                string text = "";
                DateTime at = DateTime.UtcNow;
                bool isTemporary = false;
                int? order = null;

                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        break;
                    }

                    if (reader.TokenType == JsonTokenType.PropertyName)
                    {
                        var prop = reader.GetString();
                        if (!reader.Read()) break;

                        if (string.Equals(prop, "Text", StringComparison.OrdinalIgnoreCase))
                        {
                            text = reader.GetString() ?? "";
                        }
                        else if (string.Equals(prop, "At", StringComparison.OrdinalIgnoreCase))
                        {
                            if (reader.TokenType == JsonTokenType.String)
                            {
                                // 统一折算成 UTC：新版写的是 "...Z"；旧版写的是带偏移的本地时间（"o" 格式），
                                // 用 DateTimeOffset 解析可按当时写下的偏移精确换算，不受当前夏令时影响；
                                // 不带偏移的旧值按本机本地时间处理。
                                var raw = reader.GetString();
                                if (reader.TryGetDateTimeOffset(out var dto)
                                    && raw is not null
                                    && (raw.EndsWith('Z') || raw.EndsWith('z') || HasExplicitOffset(raw)))
                                {
                                    at = dto.UtcDateTime;
                                }
                                else if (reader.TryGetDateTime(out var dt))
                                {
                                    at = ShelfEntry.ToUtc(dt);
                                }
                                else if (DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                                             System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeLocal,
                                             out var parsedDt))
                                {
                                    at = DateTime.SpecifyKind(parsedDt, DateTimeKind.Utc);
                                }
                            }
                        }
                        else if (string.Equals(prop, "IsTemporary", StringComparison.OrdinalIgnoreCase))
                        {
                            if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                            {
                                isTemporary = reader.GetBoolean();
                            }
                        }
                        else if (string.Equals(prop, "Order", StringComparison.OrdinalIgnoreCase))
                        {
                            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var o) && o >= 0)
                            {
                                order = o;
                            }
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                }

                return new PersistedItem
                {
                    Text = text,
                    At = at,
                    IsTemporary = isTemporary,
                    Order = order,
                };
            }

            return null;
        }

        public override void Write(Utf8JsonWriter writer, PersistedItem value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteStartObject();
            writer.WriteString("Text", value.Text ?? "");
            writer.WriteString("At", ShelfEntry.ToUtc(value.At).ToString("o", System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteBoolean("IsTemporary", value.IsTemporary);
            if (value.Order is { } order) writer.WriteNumber("Order", order);
            writer.WriteEndObject();
        }

        /// <summary>ISO-8601 时间串的时间部分是否带 ±hh:mm 偏移。</summary>
        private static bool HasExplicitOffset(string raw)
        {
            var t = raw.IndexOf('T');
            if (t < 0) return false;
            return raw.IndexOf('+', t) > 0 || raw.IndexOf('-', t) > 0;
        }
    }

    private sealed class Persisted
    {
        public List<PersistedItem> Clipboard { get; set; } = [];
        public List<PersistedItem> ClipboardFiles { get; set; } = [];
        public List<PersistedItem> Files { get; set; } = [];
    }
}
