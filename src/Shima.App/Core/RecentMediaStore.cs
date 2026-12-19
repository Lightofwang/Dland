using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Shima.Core;

/// <summary>
/// 最近播放媒体条目（不可变快照）。
/// 数据仅存于本机 <c>%LOCALAPPDATA%\Shima\recent-media.json</c>，
/// 缩略图缓存于 <c>%LOCALAPPDATA%\Shima\recent-art\</c>，不联网、不上传。
/// </summary>
public sealed record RecentMediaItem
{
    public required string Title { get; init; }
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string SourceAppId { get; init; } = "";
    public string SourceAppDisplayName { get; init; } = "";
    public DateTimeOffset PlayedAtUtc { get; init; }

    /// <summary>本地缓存封面缩略图的绝对路径；无封面或文件缺失时为 null。</summary>
    public string? ArtworkPath { get; init; }

    /// <summary>封面提取的主色调（#RRGGBB）；无封面或未提取时为 null。</summary>
    public string? AccentColorHex { get; init; }

    /// <summary>来源播放器的曲目 ID（如网易云 <c>ncm:1419449691</c>），用于冷启动精准恢复对应歌曲。</summary>
    public string? SourceTrackId { get; init; }

    /// <summary>上次暂停或退出时的播放进度（秒）；未知时为 null。</summary>
    public double? LastPositionSeconds { get; init; }

    /// <summary>曲目总时长（秒）；未知时为 null。</summary>
    public double? DurationSeconds { get; init; }
}

/// <summary>
/// 最近播放媒体历史持久化存储：
/// - MRU 排序，按规范化后的 Title + Artist 去重，重播自动顶置并刷新时间戳；
/// - 上限 10 条（可配置），超限自动淘汰最旧条目并清理孤立封面缓存文件；
/// - 原子落盘（临时文件 + 覆盖替换），UTF-8 编码，损坏 JSON 自动备份并静默回落空列表；
/// - 敏感文本字段（曲名 / 艺人 / 专辑 / 来源应用 / 曲目 ID）经 DPAPI（CurrentUser）加密落盘，读取时自动迁移旧版明文并安全丢弃不可解密条目；
/// - 支持自定义目录构造，便于离线确定性单元测试。
/// </summary>
public sealed class RecentMediaStore
{
    public const int DefaultMaxItems = 10;
    public const string DataFileName = "recent-media.json";
    public const string ArtworkFolderName = "recent-art";

    private const int CurrentSchemaVersion = 1;
    private const int MaxArtworkDecodePixels = 160;
    private const int MaxArtworkInputBytes = 16 * 1024 * 1024;
    private const int JpegQualityLevel = 88;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _dataDir;
    private readonly string _dataPath;
    private readonly string _artworkDir;
    private readonly int _maxItems;
    private readonly Lock _gate = new();
    private readonly List<RecentMediaItem> _items = [];

    // 冷读失败时 _items 只含本次进程新增的记录，尚不能覆盖磁盘或清理旧封面。
    private bool _loaded;
    private bool _pendingSave;

    // 同一存储的所有 Provider 共用一条写队列，模块重开时继续排在旧任务之后。
    internal object WriteQueueLock { get; } = new();
    internal Task WriteTail { get; set; } = Task.CompletedTask;

    // 每次 Clear 递增，用于配合后台串行队列拦截已经过期的写回任务（F03）
    private long _writeEpoch;
    private static readonly AsyncLocal<(RecentMediaStore Store, long ExpectedEpoch)?> ActiveWriteScope = new();

    internal long CurrentWriteEpoch => Volatile.Read(ref _writeEpoch);

    internal long AdvanceWriteEpoch() => Interlocked.Increment(ref _writeEpoch);

    internal IDisposable EnterWriteEpochScope(long expectedEpoch)
    {
        var prior = ActiveWriteScope.Value;
        ActiveWriteScope.Value = (this, expectedEpoch);
        return new WriteEpochScope(prior);
    }

    private bool IsScopedWriteStaleLocked()
    {
        if (ActiveWriteScope.Value is { } scope && ReferenceEquals(scope.Store, this))
        {
            return scope.ExpectedEpoch != Volatile.Read(ref _writeEpoch);
        }
        return false;
    }

    private sealed class WriteEpochScope((RecentMediaStore Store, long ExpectedEpoch)? prior) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ActiveWriteScope.Value = prior;
        }
    }

    public string DataDir => _dataDir;
    public string DataPath => _dataPath;
    public string ArtworkDir => _artworkDir;
    public int MaxItems => _maxItems;

    /// <summary>最近播放列表或封面发生变化时触发（可能在后台线程触发，UI 需自行 marshal）。</summary>
    public event Action? Changed;

    /// <summary>当前最近播放快照（按最近播放倒序，线程安全不可变副本）。</summary>
    public IReadOnlyList<RecentMediaItem> Items => GetItems();

    /// <summary>当前最近播放条目数量（线程安全）。</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _items.Count;
        }
    }

    /// <summary>统计最近播放数据文件与本地封面缓存目录占用的总字节数（跳过多重解析点，只读且绝不抛异常）。</summary>
    public long GetStorageSizeBytes()
    {
        lock (_gate)
        {
            if (!TryCheckNotReparseDirectory(_dataDir, mustExist: true, out _))
                return 0;

            long total = 0;
            total += SafeFileLength(_dataPath) + GetCorruptBackupSizeBytes();
            if (IsSafeArtworkDirectoryChain(allowMissingArtworkDir: false, out _))
                total += SafeDirectoryLength(_artworkDir);
            return total;
        }
    }

    // 与 AtomicFile.BackupCorrupt 的命名约定一致，绝不删除其他后缀相似的用户文件。
    private IEnumerable<string> CorruptBackups()
    {
        foreach (var path in Directory.EnumerateFiles(_dataDir, DataFileName + "*.corrupt", SearchOption.TopDirectoryOnly))
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),
                @"\Arecent-media\.json(?:\.[0-9]{17}(?:\.[0-9a-f]{32})?)?\.corrupt\z",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                yield return path;
        }
    }

    public long GetCorruptBackupSizeBytes()
    {
        lock (_gate)
        {
            if (!TryCheckNotReparseDirectory(_dataDir, mustExist: true, out _)) return 0;
            long total = 0;
            try
            {
                foreach (var backup in CorruptBackups()) total += SafeFileLength(backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return total;
        }
    }

    public bool TryClearCorruptBackups()
    {
        lock (_gate)
        {
            if (!TryCheckNotReparseDirectory(_dataDir, mustExist: false, out _)) return false;
            var success = true;
            try
            {
                foreach (var backup in CorruptBackups())
                {
                    try
                    {
                        if (IsReparseOrUnexpectedEntry(backup)) success = false;
                        else File.Delete(backup);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { success = false; }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            return success;
        }
    }

    public RecentMediaStore(string? customDataDir = null, int maxItems = DefaultMaxItems)
    {
        _dataDir = string.IsNullOrWhiteSpace(customDataDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Shima")
            : customDataDir.Trim();
        _dataPath = Path.Combine(_dataDir, DataFileName);
        _artworkDir = Path.Combine(_dataDir, ArtworkFolderName);
        _maxItems = Math.Clamp(maxItems, 1, 50);
    }

    /// <summary>获取线程安全的只读快照。</summary>
    public IReadOnlyList<RecentMediaItem> GetItems()
    {
        lock (_gate)
        {
            return _items.Count == 0 ? [] : _items.ToArray();
        }
    }

    /// <summary>
    /// 零磁盘 I/O 查表：若内存中的最近播放历史已记录同一曲目版本且带有效总时长，返回其时长供切歌首帧识别（不伪造实时进度）。
    /// </summary>
    internal TimeSpan? TryLookupKnownDuration(
        string? title,
        string? artist,
        string? sourceAppId = null,
        string? album = null,
        string? sourceTrackId = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var normTitle = title.Trim();
        var normArtist = (artist ?? "").Trim();
        var normTrackId = NormalizeSourceTrackId(sourceTrackId);
        var key = BuildTrackKey(normTitle, normArtist);

        lock (_gate)
        {
            if (_items.Count == 0) return null;
            var idx = FindIndexByKeyLocked(key);
            if (idx < 0) return null;
            var item = _items[idx];
            if (item.DurationSeconds is not { } dur || !double.IsFinite(dur) || dur <= 0)
                return null;
            if (!MatchesVersion(item, sourceAppId, album, normTrackId, null))
                return null;
            return TimeSpan.FromSeconds(dur);
        }
    }

    /// <summary>
    /// 从磁盘加载历史记录；遇到损坏 JSON 时备份为 <c>.corrupt</c> 并安全回落空列表，
    /// 临时 I/O 或文件锁冲突时保留现有内存状态且不删除有效封面，
    /// 同时校验封面文件存在性并安全清理孤立封面文件。
    /// </summary>
    public void Load()
    {
        bool changed;
        lock (_gate)
        {
            var hadItems = _items.Count > 0;
            if (_loaded && _pendingSave && !SaveLocked()) return;
            changed = TryLoadLocked() && (hadItems || _items.Count > 0);
        }
        if (changed) RaiseChanged();
    }

    private bool TryLoadLocked()
    {
        if (!TryCheckNotReparseDirectory(_dataDir, mustExist: false, out var dirReason)
            || IsReparseOrUnexpectedEntry(_dataPath))
        {
            Diag.Log($"[recent-media] 历史路径不可用，跳过加载 ({dirReason})");
            return false;
        }

        var loadedItems = new List<RecentMediaItem>(_maxItems);
        var dirty = false;
        try
        {
            // File.Exists 遇权限错误也会返回 false，只有明确的文件缺失才算空历史。
            var json = File.ReadAllText(_dataPath, Encoding.UTF8);
            var persisted = JsonSerializer.Deserialize<PersistedPayload>(json, JsonOptions);
            if (persisted?.Items is { Count: > 0 })
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var raw in persisted.Items)
                {
                    if (raw is null)
                    {
                        dirty = true;
                        continue;
                    }

                    // 密文解不开（如换用户 / 换机器 / 密文损坏）时安全丢弃整条，防止把 dpapi:v1:... 密文串泄漏到界面
                    if (!TryDecryptTextField(raw.Title, out var title, ref dirty)
                        || string.IsNullOrWhiteSpace(title)
                        || !TryDecryptTextField(raw.Artist, out var artist, ref dirty)
                        || !TryDecryptTextField(raw.Album, out var album, ref dirty)
                        || !TryDecryptTextField(raw.SourceAppId, out var appId, ref dirty)
                        || !TryDecryptTextField(raw.SourceAppDisplayName, out var rawAppName, ref dirty)
                        || !TryDecryptTextField(raw.SourceTrackId, out var rawTrackId, ref dirty))
                    {
                        dirty = true;
                        continue;
                    }

                    var appName = string.IsNullOrWhiteSpace(rawAppName)
                        ? ResolveSourceAppDisplayName(appId)
                        : rawAppName;
                    var playedAt = raw.PlayedAtUtc == default
                        ? DateTimeOffset.UtcNow
                        : raw.PlayedAtUtc.ToUniversalTime();
                    var accentHex = NormalizeAccentHex(raw.AccentColorHex);

                    var key = BuildTrackKey(title, artist);
                    if (!seen.Add(key))
                    {
                        dirty = true;
                        continue;
                    }

                    var artPath = ResolveExistingArtworkPath(raw.ArtworkFile, raw.ArtworkPath);
                    if ((!string.IsNullOrWhiteSpace(raw.ArtworkFile) || !string.IsNullOrWhiteSpace(raw.ArtworkPath))
                        && artPath is null)
                    {
                        dirty = true;
                    }

                    var sourceTrackId = NormalizeSourceTrackId(rawTrackId);
                    var (lastPosSec, durSec) = NormalizeProgressSeconds(raw.LastPositionSeconds, raw.DurationSeconds);

                    loadedItems.Add(new RecentMediaItem
                    {
                        Title = title,
                        Artist = artist,
                        Album = album,
                        SourceAppId = appId,
                        SourceAppDisplayName = appName,
                        PlayedAtUtc = playedAt,
                        ArtworkPath = artPath,
                        AccentColorHex = accentHex,
                        SourceTrackId = sourceTrackId,
                        LastPositionSeconds = lastPosSec,
                        DurationSeconds = durSec,
                    });

                    if (loadedItems.Count >= _maxItems)
                    {
                        if (persisted.Items.Count > _maxItems) dirty = true;
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (JsonException ex)
        {
            Diag.Log($"[recent-media] 历史 JSON 损坏，备份为 .corrupt 并重置: {ex.Message}");
            if (AtomicFile.BackupCorrupt(_dataPath) is null) return false;
            loadedItems.Clear();
            dirty = true;
        }
        catch (Exception ex)
        {
            Diag.Log($"[recent-media] 暂时无法读取历史，保留内存记录与封面 ({ex.GetType().Name})");
            return false;
        }

        if (!_loaded && _pendingSave)
        {
            // 冷读失败期间新增的曲目已按 MRU 排序，优先保留；其余位置补回旧历史。
            foreach (var old in loadedItems)
            {
                if (_items.Count >= _maxItems) break;
                if (FindIndexByKeyLocked(BuildTrackKey(old.Title, old.Artist)) < 0)
                    _items.Add(old);
            }
            dirty = true;
        }
        else
        {
            _items.Clear();
            _items.AddRange(loadedItems);
        }
        _loaded = true;
        if (!dirty || SaveLocked()) PruneOrphanArtworkLocked();
        return true;
    }

    // 在已有串行队列上重试，避免播放器暂停后必须再切歌才能补写。
    internal bool HasPendingSave { get { lock (_gate) return _pendingSave; } }

    internal void RetryPendingSave()
    {
        bool merged = false;
        lock (_gate)
        {
            if (IsScopedWriteStaleLocked() || !_pendingSave) return;
            if (!_loaded) merged = TryLoadLocked();
            else if (SaveLocked()) PruneOrphanArtworkLocked();
        }
        if (merged) RaiseChanged();
    }

    /// <summary>
    /// 记录一次播放并顶置为最近一条（MRU）。
    /// 同曲（规范化 Title + Artist 相同）去重并更新时间戳与可用元数据/封面；
    /// 空标题直接忽略并返回 null。
    /// </summary>
    public RecentMediaItem? RecordTrack(
        string title,
        string? artist,
        string? album,
        string? sourceAppId,
        DateTimeOffset? playedAtUtc = null,
        byte[]? artworkBytes = null,
        string? accentColorHex = null,
        string? sourceAppDisplayName = null,
        string? sourceTrackId = null,
        double? lastPositionSeconds = null,
        double? durationSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        var normTitle = title.Trim();
        var normArtist = (artist ?? "").Trim();
        var normAlbum = (album ?? "").Trim();
        var normAppId = (sourceAppId ?? "").Trim();
        var playedAt = (playedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var normAccent = NormalizeAccentHex(accentColorHex);
        var normDisplayName = string.IsNullOrWhiteSpace(sourceAppDisplayName)
            ? ResolveSourceAppDisplayName(normAppId)
            : sourceAppDisplayName.Trim();

        RecentMediaItem recorded;

        lock (_gate)
        {
            if (IsScopedWriteStaleLocked())
            {
                Diag.Log("[recent-media] 跳过过期代际的 RecordTrack 写回");
                return null;
            }

            if (!_loaded) TryLoadLocked();
            var key = BuildTrackKey(normTitle, normArtist);
            var existingIdx = FindIndexByKeyLocked(key);

            // 兼容播放器先发标题、几百毫秒后补齐艺人的常见情况：
            // 若队首条目同标题、无艺人、同来源且时间紧邻，原地合并升级而非制造重复项。
            if (existingIdx < 0 && _items.Count > 0 && !string.IsNullOrEmpty(normArtist))
            {
                var head = _items[0];
                if (string.IsNullOrEmpty(head.Artist)
                    && string.Equals(NormalizeKeyPart(head.Title), NormalizeKeyPart(normTitle), StringComparison.Ordinal)
                    && (string.IsNullOrEmpty(head.SourceAppId)
                        || string.IsNullOrEmpty(normAppId)
                        || MediaSessionPick.IsSameSource(head.SourceAppId, normAppId))
                    && (playedAt - head.PlayedAtUtc).Duration() <= TimeSpan.FromSeconds(30))
                {
                    existingIdx = 0;
                }
            }

            RecentMediaItem? existing = existingIdx >= 0 ? _items[existingIdx] : null;
            var normTrackId = NormalizeSourceTrackId(sourceTrackId);
            var (normPos, normDur) = NormalizeProgressSeconds(lastPositionSeconds, durationSeconds);
            // 列表仍按标题、艺人去重，但版本不一致时不能复用旧播放器的恢复信息。
            if (existing is not null && !MatchesVersion(existing, normAppId, normAlbum, normTrackId, normDur))
                existing = null;

            string? savedArtPath = null;
            if (artworkBytes is { Length: > 0 })
            {
                savedArtPath = SaveArtworkLocked(artworkBytes);
            }

            var finalArtPath = savedArtPath;
            if (finalArtPath is null
                && existing?.ArtworkPath is { } prevArt
                && IsSafeArtworkFilePath(prevArt, requireExisting: true, out var safePrevArt))
            {
                finalArtPath = safePrevArt;
            }

            var finalAlbum = !string.IsNullOrEmpty(normAlbum) ? normAlbum : (existing?.Album ?? "");
            var finalAppId = !string.IsNullOrEmpty(normAppId) ? normAppId : (existing?.SourceAppId ?? "");
            var finalDisplayName = !string.IsNullOrEmpty(normDisplayName)
                ? normDisplayName
                : (!string.IsNullOrEmpty(existing?.SourceAppDisplayName)
                    ? existing.SourceAppDisplayName
                    : ResolveSourceAppDisplayName(finalAppId));
            var finalAccent = normAccent ?? existing?.AccentColorHex;
            var finalTrackId = normTrackId ?? existing?.SourceTrackId;
            var finalPos = normPos ?? existing?.LastPositionSeconds;
            var finalDur = normDur ?? existing?.DurationSeconds;
            if (finalPos is { } p && finalDur is { } d && p > d) finalPos = d;

            recorded = new RecentMediaItem
            {
                Title = normTitle,
                Artist = normArtist,
                Album = finalAlbum,
                SourceAppId = finalAppId,
                SourceAppDisplayName = finalDisplayName,
                PlayedAtUtc = playedAt,
                ArtworkPath = finalArtPath,
                AccentColorHex = finalAccent,
                SourceTrackId = finalTrackId,
                LastPositionSeconds = finalPos,
                DurationSeconds = finalDur,
            };

            if (existingIdx >= 0)
            {
                _items.RemoveAt(existingIdx);
            }

            _items.Insert(0, recorded);

            while (_items.Count > _maxItems)
            {
                _items.RemoveAt(_items.Count - 1);
            }

            if (SaveLocked()) PruneOrphanArtworkLocked();
        }

        RaiseChanged();
        return recorded;
    }

    /// <summary>
    /// 异步封面落地后回填对应条目的 <see cref="RecentMediaItem.ArtworkPath"/>、
    /// <see cref="RecentMediaItem.AccentColorHex"/>（及可选的 <see cref="RecentMediaItem.PlayedAtUtc"/>），
    /// 并清理被替换后不再被引用的旧封面文件。
    /// </summary>
    public bool UpdateArtwork(
        string title,
        string? artist,
        byte[] artworkBytes,
        string? accentColorHex = null,
        DateTimeOffset? playedAtUtc = null,
        string? sourceAppId = null,
        string? album = null,
        string? sourceTrackId = null,
        double? durationSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(title) || artworkBytes is not { Length: > 0 })
            return false;

        var normTitle = title.Trim();
        var normArtist = (artist ?? "").Trim();
        var normAccent = NormalizeAccentHex(accentColorHex);
        var updated = false;

        lock (_gate)
        {
            if (IsScopedWriteStaleLocked())
            {
                Diag.Log("[recent-media] 跳过过期代际的 UpdateArtwork 写回");
                return false;
            }

            if (!_loaded) TryLoadLocked();
            var idx = FindIndexByKeyLocked(BuildTrackKey(normTitle, normArtist));

            // 兼容记录时艺人尚空、追查封面时艺人已就绪的情形
            if (idx < 0 && _items.Count > 0 && !string.IsNullOrEmpty(normArtist)
                && string.IsNullOrEmpty(_items[0].Artist)
                && string.Equals(NormalizeKeyPart(_items[0].Title), NormalizeKeyPart(normTitle), StringComparison.Ordinal))
            {
                idx = 0;
            }

            if (idx < 0 || !MatchesVersion(_items[idx], sourceAppId, album, sourceTrackId, durationSeconds))
                return false;

            var savedArtPath = SaveArtworkLocked(artworkBytes);
            if (savedArtPath is null) return false;

            var current = _items[idx];
            var nextAccent = normAccent ?? current.AccentColorHex;
            var nextPlayedAt = playedAtUtc?.ToUniversalTime() ?? current.PlayedAtUtc;
            var nextArtist = string.IsNullOrEmpty(current.Artist) && !string.IsNullOrEmpty(normArtist)
                ? normArtist
                : current.Artist;

            if (string.Equals(current.ArtworkPath, savedArtPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.AccentColorHex, nextAccent, StringComparison.OrdinalIgnoreCase)
                && current.PlayedAtUtc == nextPlayedAt
                && string.Equals(current.Artist, nextArtist, StringComparison.Ordinal))
            {
                return false;
            }

            _items[idx] = current with
            {
                Artist = nextArtist,
                ArtworkPath = savedArtPath,
                AccentColorHex = nextAccent,
                PlayedAtUtc = nextPlayedAt,
            };

            if (SaveLocked()) PruneOrphanArtworkLocked();
            updated = true;
        }

        if (updated) RaiseChanged();
        return updated;
    }

    /// <summary>
    /// 原地更新指定曲目的上次播放进度、总时长与可选的曲目 ID（不改变 MRU 顺序）。
    /// 仅在进度变化 >= 1 秒、时长补齐或曲目 ID 补齐时写盘。
    /// </summary>
    public bool UpdatePlaybackProgress(
        string title,
        string? artist,
        double? positionSeconds,
        double? durationSeconds,
        string? sourceTrackId = null,
        string? sourceAppId = null,
        string? album = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;

        var normTitle = title.Trim();
        var normArtist = (artist ?? "").Trim();
        var normTrackId = NormalizeSourceTrackId(sourceTrackId);
        var (normPos, normDur) = NormalizeProgressSeconds(positionSeconds, durationSeconds);
        if (normPos is null && normDur is null && normTrackId is null)
            return false;

        var updated = false;
        lock (_gate)
        {
            if (IsScopedWriteStaleLocked())
            {
                Diag.Log("[recent-media] 跳过过期代际的 UpdatePlaybackProgress 写回");
                return false;
            }

            if (!_loaded) TryLoadLocked();
            var idx = FindIndexByKeyLocked(BuildTrackKey(normTitle, normArtist));
            if (idx < 0 && _items.Count > 0 && string.IsNullOrEmpty(_items[0].Artist)
                && string.Equals(NormalizeKeyPart(_items[0].Title), NormalizeKeyPart(normTitle), StringComparison.Ordinal))
            {
                idx = 0;
            }
            if (idx < 0 || !MatchesVersion(_items[idx], sourceAppId, album, normTrackId, normDur))
                return false;

            var current = _items[idx];
            var nextDur = normDur ?? current.DurationSeconds;
            var nextPos = normPos ?? current.LastPositionSeconds;
            if (nextPos is { } p && nextDur is { } d && p > d) nextPos = d;
            var nextTrackId = normTrackId ?? current.SourceTrackId;

            var posChanged = nextPos is { } np && (current.LastPositionSeconds is not { } cp || Math.Abs(np - cp) >= 1.0);
            var durChanged = nextDur is { } nd && (current.DurationSeconds is not { } cd || Math.Abs(nd - cd) >= 1.0);
            var idChanged = !string.Equals(current.SourceTrackId, nextTrackId, StringComparison.Ordinal);

            if (!posChanged && !durChanged && !idChanged)
                return false;

            _items[idx] = current with
            {
                LastPositionSeconds = nextPos,
                DurationSeconds = nextDur,
                SourceTrackId = nextTrackId,
            };
            SaveLocked();
            updated = true;
        }

        if (updated) RaiseChanged();
        return updated;
    }

    /// <summary>
    /// 原地更新同一曲目的总时长（不改变 MRU 顺序、不新增重复项、不抹除既有封面/曲目 ID）。
    /// 用于播放器在标题与艺人未变时修正或动态更新总时长（如流媒体缓冲或延迟上报时长）；
    /// 仍严格校验来源应用、专辑与曲目 ID 一致，防止跨版本误覆盖。
    /// </summary>
    public bool UpdateDuration(
        string title,
        string? artist,
        double? durationSeconds,
        string? sourceTrackId = null,
        string? sourceAppId = null,
        string? album = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;

        var normTitle = title.Trim();
        var normArtist = (artist ?? "").Trim();
        var normTrackId = NormalizeSourceTrackId(sourceTrackId);
        var (_, normDur) = NormalizeProgressSeconds(null, durationSeconds);
        if (normDur is null) return false;

        var updated = false;
        lock (_gate)
        {
            if (IsScopedWriteStaleLocked())
            {
                Diag.Log("[recent-media] 跳过过期代际的 UpdateDuration 写回");
                return false;
            }

            if (!_loaded) TryLoadLocked();
            var idx = FindIndexByKeyLocked(BuildTrackKey(normTitle, normArtist));
            if (idx < 0 && _items.Count > 0 && string.IsNullOrEmpty(_items[0].Artist)
                && string.Equals(NormalizeKeyPart(_items[0].Title), NormalizeKeyPart(normTitle), StringComparison.Ordinal))
            {
                idx = 0;
            }
            if (idx < 0 || !MatchesVersion(_items[idx], sourceAppId, album, normTrackId, duration: null))
                return false;

            var current = _items[idx];
            var nextDur = normDur.Value;
            if (current.DurationSeconds is { } curDur && Math.Abs(nextDur - curDur) < 1.0)
                return false;

            var nextPos = current.LastPositionSeconds;
            if (nextPos is { } p && p > nextDur) nextPos = nextDur;
            var nextTrackId = normTrackId ?? current.SourceTrackId;

            _items[idx] = current with
            {
                DurationSeconds = nextDur,
                LastPositionSeconds = nextPos,
                SourceTrackId = nextTrackId,
            };
            SaveLocked();
            updated = true;
        }

        if (updated) RaiseChanged();
        return updated;
    }

    // 部分播放器以整秒上报时间，保留小幅舍入误差。
    internal static bool DurationChanged(double? previous, double? next)
        => previous is > 0 && next is > 0 && Math.Abs(previous.Value - next.Value) > 2;

    private static bool MatchesVersion(RecentMediaItem item, string? app, string? album, string? trackId, double? duration)
    {
        if (app is not null && !string.Equals(app, item.SourceAppId, StringComparison.OrdinalIgnoreCase)
            && !MediaSessionPick.IsSameSource(item.SourceAppId, app)) return false;
        if (!string.IsNullOrWhiteSpace(album) && !string.IsNullOrWhiteSpace(item.Album)
            && NormalizeKeyPart(album) != NormalizeKeyPart(item.Album)) return false;
        if (!string.IsNullOrWhiteSpace(trackId) && !string.IsNullOrWhiteSpace(item.SourceTrackId)
            && !string.Equals(trackId, item.SourceTrackId, StringComparison.Ordinal)) return false;
        return !DurationChanged(item.DurationSeconds, duration);
    }

    private static readonly HashSet<string> BrowserExactStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "arc",
        "thebrowsercompany.arc",
        "naver.whale",
        "chromium",
        "microsoftedge",
        "microsoft.microsoftedge",
        "mozilla.firefox",
        "google.chrome",
        "opera gx",
        "edge",
        "msedge",
        "microsoft edge",
        "chrome",
        "google chrome",
        "firefox",
        "mozilla firefox",
        "brave",
        "brave browser",
        "opera",
        "vivaldi",
        "whale",
        "waterfox",
        "librewolf",
        "zen",
        "floorp",
        "360se",
        "360chrome",
        "qqbrowser",
        "sogouexplorer",
        "quark",
    };

    /// <summary>判断来源应用是否为常见浏览器（用于空闲音乐页优先展示专用音乐播放器曲目及忽略浏览器媒体过滤）。</summary>
    public static bool IsBrowserSource(string? sourceAppId, string? sourceAppDisplayName = null)
    {
        return MatchesBrowserIdentifier(string.IsNullOrWhiteSpace(sourceAppId) ? sourceAppDisplayName : sourceAppId);
    }

    private static bool MatchesBrowserIdentifier(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var id = raw.Trim().Trim('"');
        id = id[(id.LastIndexOfAny(['\\', '/']) + 1)..];
        if (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return BrowserExactStems.Contains(id[..^4]);

        // 应用包格式 Publisher.App_hash!Entry 与 Chromium 的 Chrome.<profile-id>。
        if (id.IndexOf('!') is var bang && bang > 0)
        {
            id = id[..bang];
            if (id.IndexOf('_') is var split && split > 0) id = id[..split];
        }
        if (BrowserExactStems.Contains(id)) return true;
        var suffix = id.IndexOfAny(['.', ' ']);
        if (suffix <= 0) return false;
        var stem = id[..suffix].ToLowerInvariant();
        if (stem is not ("chrome" or "msedge" or "chromium" or "brave" or "vivaldi" or "opera" or "firefox"))
            return false;
        var channel = id[(suffix + 1)..];
        return channel.ToLowerInvariant() is "beta" or "dev" or "canary" or "sxs" or "nightly" or "developer"
            || (id[suffix] == '.' && channel.Length >= 16 && channel.All(char.IsAsciiLetterOrDigit));
    }

    /// <summary>
    /// 选择空闲音乐播放器卡片的默认展示曲目索引：
    /// 优先停在最近一次专用音乐播放器（如网易云 / Spotify / QQ 音乐）的曲目上；
    /// 若所有历史记录都来自浏览器，则回落最新一条（索引 0）。
    /// </summary>
    public static int PickPreferredIdleTrackIndex(IReadOnlyList<RecentMediaItem> items)
    {
        if (items is null || items.Count == 0) return -1;

        for (var i = 0; i < items.Count; i++)
        {
            if (!IsBrowserSource(items[i].SourceAppId, items[i].SourceAppDisplayName))
                return i;
        }

        return 0;
    }

    private static string? NormalizeSourceTrackId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        return clean.Length is > 0 and <= 64 ? clean : null;
    }

    private static (double? Position, double? Duration) NormalizeProgressSeconds(double? position, double? duration)
    {
        double? cleanDur = duration is { } d && double.IsFinite(d) && d > 0 && d <= 86_400 * 7
            ? Math.Round(d, 1)
            : null;
        double? cleanPos = position is { } p && double.IsFinite(p) && p >= 0 && p <= 86_400 * 7
            ? Math.Round(p, 1)
            : null;

        if (cleanPos is { } pos && cleanDur is { } dur && pos > dur)
            cleanPos = dur;

        return (cleanPos, cleanDur);
    }

    /// <summary>删除指定条目并同步清理孤立封面。</summary>
    public bool Remove(RecentMediaItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Remove(item.Title, item.Artist);
    }

    /// <summary>按规范化 Title + Artist 删除条目并同步清理孤立封面。</summary>
    public bool Remove(string title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;

        var removed = false;
        lock (_gate)
        {
            if (!_loaded) TryLoadLocked();
            var idx = FindIndexByKeyLocked(BuildTrackKey(title, artist));
            if (idx >= 0)
            {
                _items.RemoveAt(idx);
                if (SaveLocked()) PruneOrphanArtworkLocked();
                removed = true;
            }
        }

        if (removed) RaiseChanged();
        return removed;
    }

    /// <summary>清空全部历史记录并清理所有缓存封面；仅当索引持久化与安全封面清理均确认成功时返回 true。</summary>
    public bool TryClear() => TryClearCore(advanceEpoch: true);

    // Provider 已在写队列锁内推进纪元。再次推进会误丢清空期间排在屏障之后的新记录。
    internal bool TryClearAfterQueueBarrier() => TryClearCore(advanceEpoch: false);

    private bool TryClearCore(bool advanceEpoch)
    {
        var raiseChanged = false;
        var allCleaned = true;

        lock (_gate)
        {
            // 推进写入纪元，阻止任何已开始但尚未写盘的旧代际后台写入在清空后写回
            if (advanceEpoch) Interlocked.Increment(ref _writeEpoch);

            if (!TryCheckNotReparseDirectory(_dataDir, mustExist: false, out _)
                || IsReparseOrUnexpectedEntry(_dataPath)) return false;
            var hadItems = _items.Count > 0;
            var diskExists = File.Exists(_dataPath);

            if (hadItems || diskExists)
            {
                if (!TrySaveItemsLocked([]))
                {
                    // 磁盘索引未能写空时不擦除内存条目，保证 UI 统计与磁盘状态诚实一致以便重试
                    Diag.Log("[recent-media] 清空历史落盘失败，保留状态以便重试");
                    return false;
                }
            }

            _items.Clear();
            _loaded = true;
            _pendingSave = false;
            raiseChanged = hadItems;
            if (!TryClearCorruptBackups()) allCleaned = false;

            if (!PruneOrphanArtworkLocked())
            {
                Diag.Log("[recent-media] 历史索引已清空，但封面目录受重解析点保护或部分文件无法删除");
                allCleaned = false;
            }
        }

        if (raiseChanged) RaiseChanged();
        return allCleaned;
    }

    /// <summary>清空全部历史记录并清理所有缓存封面。</summary>
    public void Clear() => _ = TryClear();

    // ================= 静态纯函数工具（UI & 测试共用） =================

    /// <summary>将歌名或艺人做 Unicode FormKC 规范化、去首尾空白、折叠连续空白并转小写。</summary>
    public static string NormalizeKeyPart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";

        var normalized = value.Trim().Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(normalized.Length);
        var prevSpace = false;

        foreach (var ch in normalized)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
        }

        return sb.ToString();
    }

    /// <summary>生成用于去重的规范化曲目键（Title + Artist）。</summary>
    public static string BuildTrackKey(string title, string? artist)
        => $"{NormalizeKeyPart(title)}\0{NormalizeKeyPart(artist)}";

    /// <summary>
    /// 格式化 Shima 英文风格的相对时间：
    /// <c>Just now</c> / <c>5m ago</c> / <c>2h ago</c> / <c>Yesterday</c> / <c>Dec 1</c>（跨年带年份）。
    /// </summary>
    /// <param name="playedAtUtc">播放时间。</param>
    /// <param name="now">参考当前时刻；为 null 时取本机 <see cref="DateTimeOffset.Now"/>。</param>
    public static string FormatRelativeTime(DateTimeOffset playedAtUtc, DateTimeOffset? now = null)
    {
        var refNow = now ?? DateTimeOffset.Now;
        var refPlayed = playedAtUtc.ToOffset(refNow.Offset);
        var diff = refNow - refPlayed;

        if (diff < TimeSpan.FromMinutes(1))
            return Loc.Island.RelativeJustNow;

        if (diff < TimeSpan.FromHours(1))
            return Loc.Island.RelativeMinutesAgo((int)diff.TotalMinutes);

        if (diff < TimeSpan.FromHours(24))
            return Loc.Island.RelativeHoursAgo((int)diff.TotalHours);

        var dayDiff = (refNow.Date - refPlayed.Date).Days;
        if (dayDiff <= 1)
            return Loc.Island.RelativeYesterday;

        if (Loc.IsZh)
        {
            return refPlayed.Year == refNow.Year
                ? refPlayed.ToString("M月d日", CultureInfo.InvariantCulture)
                : refPlayed.ToString("yyyy年M月d日", CultureInfo.InvariantCulture);
        }

        return refPlayed.Year == refNow.Year
            ? refPlayed.ToString("MMM d", CultureInfo.InvariantCulture)
            : refPlayed.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
    }

    /// <summary>把 WinRT SMTC 的 <c>SourceAppUserModelId</c> 映射为简洁的英文展示名。</summary>
    public static string ResolveSourceAppDisplayName(string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId)) return "";

        var raw = sourceAppId.Trim();
        var lower = raw.ToLowerInvariant();

        if (lower.Contains("cloudmusic") || lower.Contains("netease") || lower.Contains("inflink"))
            return "NetEase Music";
        if (lower.Contains("spotify"))
            return "Spotify";
        if (lower.Contains("qqmusic"))
            return "QQ Music";
        if (lower.Contains("kugou"))
            return "KuGou";
        if (lower.Contains("kwmusic") || lower.Contains("kuwo"))
            return "Kuwo";
        if (lower.Contains("applemusic") || lower.Contains("itunes"))
            return "Apple Music";
        if (lower.Contains("zunemusic") || lower.Contains("windowsmediaplayer"))
            return "Media Player";
        if (MatchesBrowserIdentifier(raw) && (lower.Contains("msedge") || lower.Contains("microsoftedge")))
            return "Edge";
        if (MatchesBrowserIdentifier(raw) && lower.Contains("chrome") && !lower.Contains("edge"))
            return "Chrome";
        if (MatchesBrowserIdentifier(raw) && lower.Contains("firefox"))
            return "Firefox";
        if (MatchesBrowserIdentifier(raw) && lower.Contains("brave"))
            return "Brave";
        if (lower.Contains("thebrowsercompany.arc") || lower.EndsWith("\\arc.exe", StringComparison.Ordinal) || lower == "arc.exe")
            return "Arc";
        if (lower.Contains("potplayer"))
            return "PotPlayer";
        if (lower.Contains("vlc"))
            return "VLC";
        if (lower.Contains("bilibili"))
            return "Bilibili";
        if (lower.Contains("yesplaymusic"))
            return "YesPlayMusic";
        if (lower.Contains("lx-music"))
            return "LX Music";
        if (lower.Contains("foobar2000"))
            return "foobar2000";
        if (lower.Contains("musicbee"))
            return "MusicBee";
        if (lower.Contains("telegram"))
            return "Telegram";
        if (lower.Contains("discord"))
            return "Discord";
        if (lower.Contains("wechat") || lower.Contains("weixin"))
            return "WeChat";

        // Packaged AUMID 形如 Publisher.AppName_hash!EntryPoint
        var bangIdx = raw.IndexOf('!');
        if (bangIdx > 0)
        {
            var entry = raw[(bangIdx + 1)..].Trim();
            var pkg = raw[..bangIdx];
            var underscoreIdx = pkg.IndexOf('_');
            if (underscoreIdx > 0) pkg = pkg[..underscoreIdx];

            if (!string.IsNullOrWhiteSpace(entry)
                && !entry.Equals("App", StringComparison.OrdinalIgnoreCase)
                && !entry.Equals("Application", StringComparison.OrdinalIgnoreCase)
                && !entry.Equals("Main", StringComparison.OrdinalIgnoreCase))
            {
                var dotInEntry = entry.LastIndexOf('.');
                return CleanGenericAppLabel(dotInEntry >= 0 ? entry[(dotInEntry + 1)..] : entry);
            }

            var dotInPkg = pkg.LastIndexOf('.');
            return CleanGenericAppLabel(dotInPkg >= 0 ? pkg[(dotInPkg + 1)..] : pkg);
        }

        // 路径或 .exe 文件名（兼容 {GUID}\Vendor\App\app.exe）
        var fileName = Path.GetFileName(raw);
        if (string.IsNullOrWhiteSpace(fileName)) return "";
        if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            fileName = fileName[..^4];

        return CleanGenericAppLabel(fileName);
    }

    /// <summary>将 WPF <see cref="Color"/> 转为 <c>#RRGGBB</c> 字符串。</summary>
    public static string? FormatAccentHex(Color? color)
        => color is { } c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : null;

    /// <summary>安全解析 <c>#RRGGBB</c> 或 <c>#AARRGGBB</c> 为 WPF <see cref="Color"/>。</summary>
    public static Color? TryParseAccentHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var span = hex.Trim().AsSpan();
        if (span.Length > 0 && span[0] == '#') span = span[1..];

        if (span.Length == 6
            && byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            && byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            && byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return Color.FromRgb(r, g, b);
        }

        if (span.Length == 8
            && byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a)
            && byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r8)
            && byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g8)
            && byte.TryParse(span[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b8))
        {
            return Color.FromArgb(a, r8, g8, b8);
        }

        return null;
    }

    /// <summary>
    /// 以无文件锁方式解码本地缓存封面并冻结（<see cref="BitmapCacheOption.OnLoad"/>），
    /// 确保淘汰清理孤立文件时不会被 WPF 句柄占用；文件不存在或损坏时安全返回 null。
    /// </summary>
    public static ImageSource? LoadArtwork(string? artworkPath, int decodePixelWidth = 96)
    {
        if (string.IsNullOrWhiteSpace(artworkPath)) return null;

        try
        {
            if (!File.Exists(artworkPath)) return null;
            if ((File.GetAttributes(artworkPath) & FileAttributes.ReparsePoint) != 0)
                return null;

            var bytes = File.ReadAllBytes(artworkPath);
            if (bytes.Length == 0) return null;

            using var ms = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = ms;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth > 0)
                bitmap.DecodePixelWidth = decodePixelWidth;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    // ================= 内部实现 =================

    private int FindIndexByKeyLocked(string key)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(BuildTrackKey(_items[i].Title, _items[i].Artist), key, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private string? ResolveExistingArtworkPath(string? artworkFile, string? legacyFullPath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(artworkFile))
            {
                var trimmed = artworkFile.Trim();
                // 防止路径穿越：仅接受单层文件名，且严格验证目录链不含重解析点
                if (trimmed is not ("." or "..")
                    && string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal))
                {
                    var candidate = Path.Combine(_artworkDir, trimmed);
                    if (IsSafeArtworkFilePath(candidate, requireExisting: true, out var safeCandidate))
                        return safeCandidate;
                }
            }

            if (!string.IsNullOrWhiteSpace(legacyFullPath))
            {
                var trimmed = legacyFullPath.Trim();
                // 历史绝对路径也必须严格落在可控封面缓存目录内且整条链无重解析点
                if (IsSafeArtworkFilePath(trimmed, requireExisting: true, out var safeLegacy))
                    return safeLegacy;
            }
        }
        catch { }

        return null;
    }

    private string? SaveArtworkLocked(byte[] artworkBytes)
    {
        if (artworkBytes.Length == 0 || artworkBytes.Length > MaxArtworkInputBytes)
            return null;

        try
        {
            if (!IsSafeArtworkDirectoryChain(allowMissingArtworkDir: true, out var preReason))
            {
                Diag.Log($"[recent-media] 封面目录链路不安全，拒绝写入 ({preReason}): {_artworkDir}");
                return null;
            }

            var prepared = PrepareThumbnailBytes(artworkBytes);
            if (prepared is null) return null;

            var (bytesToWrite, ext) = prepared.Value;
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytesToWrite));

            Directory.CreateDirectory(_artworkDir);
            if (!IsSafeArtworkDirectoryChain(allowMissingArtworkDir: false, out var postReason))
            {
                Diag.Log($"[recent-media] 封面目录创建后检测到重解析点，拒绝写入 ({postReason}): {_artworkDir}");
                return null;
            }

            var targetCandidate = Path.Combine(_artworkDir, hash + ext);
            if (!IsSafeArtworkFilePath(targetCandidate, requireExisting: false, out var targetPath))
            {
                Diag.Log($"[recent-media] 目标封面路径安全校验失败，拒绝写入: {targetCandidate}");
                return null;
            }

            if (File.Exists(targetPath))
            {
                var info = new FileInfo(targetPath);
                if (info.Length > 0) return targetPath;
            }

            var tmpCandidate = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            if (!IsSafeArtworkFilePath(tmpCandidate, requireExisting: false, out var tmpPath))
            {
                Diag.Log($"[recent-media] 临时封面路径安全校验失败，拒绝写入: {tmpCandidate}");
                return null;
            }

            try
            {
                WriteDurable(tmpPath, bytesToWrite);
                if (!IsSafeArtworkFilePath(targetPath, requireExisting: false, out _))
                {
                    Diag.Log($"[recent-media] 移动前封面目标校验失败，拒绝覆盖: {targetPath}");
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    return null;
                }
                File.Move(tmpPath, targetPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }

            return targetPath;
        }
        catch (Exception ex)
        {
            Diag.Log($"[recent-media] 封面落盘失败 ({ex.GetType().Name}): {ex.Message}");
            return null;
        }
    }

    internal static (byte[] Bytes, string Ext)? PrepareThumbnailBytes(byte[] rawBytes)
    {
        if (rawBytes is not { Length: > 0 })
            return null;

        var detectedExt = DetectImageExtension(rawBytes);

        try
        {
            // 只读首帧尺寸，避免探测时先缓存整幅原图。像素解码使用独立流。
            using var probeMs = new MemoryStream(rawBytes, writable: false);
            var decoder = BitmapDecoder.Create(probeMs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
                return null;

            var probe = decoder.Frames[0];
            int width = probe.PixelWidth, height = probe.PixelHeight;
            if (width <= 0 || height <= 0)
                return null;

            // 已经足够小且本身为 PNG/JPG，直接原样缓存以省一次重编码
            bool needsScale = Math.Max(width, height) > MaxArtworkDecodePixels;
            if (!needsScale && rawBytes.Length <= 48 * 1024 && detectedExt is ".png" or ".jpg")
                return (rawBytes, detectedExt);

            // 大图按长边单次缩放解码到 <= 160px 缩略图，避免全分辨率双解码峰值
            using var source = new MemoryStream(rawBytes, writable: false);
            var toEncode = new BitmapImage();
            toEncode.BeginInit();
            toEncode.StreamSource = source;
            toEncode.CacheOption = BitmapCacheOption.OnLoad;
            if (needsScale)
            {
                if (width >= height)
                    toEncode.DecodePixelWidth = MaxArtworkDecodePixels;
                else
                    toEncode.DecodePixelHeight = MaxArtworkDecodePixels;
            }
            toEncode.EndInit();
            toEncode.Freeze();

            using var outMs = new MemoryStream();
            if (detectedExt == ".png" && !needsScale)
            {
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(toEncode));
                png.Save(outMs);
                return (outMs.ToArray(), ".png");
            }
            else
            {
                var jpg = new JpegBitmapEncoder { QualityLevel = JpegQualityLevel };
                jpg.Frames.Add(BitmapFrame.Create(toEncode));
                jpg.Save(outMs);
                return (outMs.ToArray(), ".jpg");
            }
        }
        catch
        {
            // 若解码器暂时不可用但字节本身带有标准 PNG/JPEG 文件头且体量可控，允许原样落盘兜底
            if (detectedExt is ".png" or ".jpg" && rawBytes.Length <= 512 * 1024)
            {
                return (rawBytes, detectedExt);
            }

            return null;
        }
    }

    private static string? DetectImageExtension(byte[] bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return ".png";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg";

        if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D)
            return ".bmp";

        if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38)
            return ".gif";

        if (bytes.Length >= 12
            && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
        {
            return ".webp";
        }

        return null;
    }

    private bool PruneOrphanArtworkLocked()
    {
        try
        {
            // 先校验 _dataDir 到 _artworkDir 整条链（含悬空联接点），一旦发现重解析点立刻拒绝进入枚举或删除
            if (!IsSafeArtworkDirectoryChain(allowMissingArtworkDir: true, out var chainReason))
            {
                Diag.Log($"[recent-media] 封面目录或父数据目录存在重解析点/异常，拒绝清理 ({chainReason}): {_artworkDir}");
                return false;
            }

            if (!Directory.Exists(_artworkDir)) return true;

            if (!IsSafeArtworkDirectoryChain(allowMissingArtworkDir: false, out var activeReason))
            {
                Diag.Log($"[recent-media] 封面目录安全校验失败，拒绝清理 ({activeReason}): {_artworkDir}");
                return false;
            }

            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _items)
            {
                if (!string.IsNullOrWhiteSpace(item.ArtworkPath))
                {
                    try { referenced.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.ArtworkPath))); } catch { }
                }
            }

            var allClean = true;
            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                AttributesToSkip = 0,
                IgnoreInaccessible = true,
            };

            foreach (var file in new DirectoryInfo(_artworkDir).EnumerateFiles("*", enumOpts))
            {
                try
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        Diag.Log($"[recent-media] 跳过重解析点封面文件: {file.FullName}");
                        allClean = false;
                        continue;
                    }

                    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(file.FullName));
                    if (referenced.Contains(full)) continue;

                    // 删除前再次核验规范归属与整条父链无重解析点，防范枚举后至删除前的竞态替换
                    if (!IsSafeArtworkFilePath(full, requireExisting: true, out var verifiedPath))
                    {
                        Diag.Log($"[recent-media] 删除前归属/重解析点二次校验失败，跳过: {full}");
                        allClean = false;
                        continue;
                    }

                    File.Delete(verifiedPath);
                }
                catch (Exception ex)
                {
                    // 单个文件正被占用时不阻塞其余清理，但如实向上反映未完全清理
                    Diag.Log($"[recent-media] 清理孤立封面失败 ({ex.GetType().Name}): {file.FullName} - {ex.Message}");
                    allClean = false;
                }
            }

            return allClean;
        }
        catch (Exception ex)
        {
            Diag.Log($"[recent-media] 清理封面目录异常 ({ex.GetType().Name}): {ex.Message}");
            return false;
        }
    }

    private bool IsSafeArtworkDirectoryChain(bool allowMissingArtworkDir, out string reason)
    {
        reason = "";
        try
        {
            var fullDataDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_dataDir));
            var fullArtDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_artworkDir));

            if (!IsSubPathOf(fullArtDir, fullDataDir))
            {
                reason = $"封面目录不在数据目录之内: {fullArtDir}";
                return false;
            }

            // 自 _artworkDir 向上逐级检查至 _dataDir（含）—— 不越过 _dataDir，避免误伤系统或测试 TEMP 上层合法目录
            var current = fullArtDir;
            while (true)
            {
                var isDataRoot = string.Equals(current, fullDataDir, StringComparison.OrdinalIgnoreCase);
                var mustExist = !allowMissingArtworkDir;
                if (!TryCheckNotReparseDirectory(current, mustExist, out reason))
                    return false;

                if (isDataRoot)
                    return true;

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent.Length >= current.Length)
                {
                    reason = $"无法解析父目录链: {current}";
                    return false;
                }
                current = Path.TrimEndingDirectorySeparator(parent);
            }
        }
        catch (Exception ex)
        {
            reason = $"目录链校验异常 ({ex.GetType().Name}): {ex.Message}";
            return false;
        }
    }

    private bool IsSafeArtworkFilePath(string? candidatePath, bool requireExisting, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(candidatePath)) return false;

        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            var fullArtDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_artworkDir));

            if (!IsSubPathOf(fullPath, fullArtDir))
                return false;

            if (!IsSafeArtworkDirectoryChain(allowMissingArtworkDir: !requireExisting, out _))
                return false;

            // 若未来出现子目录层级，逐级向上检查到 _artworkDir 为止，均不允许重解析点
            var dir = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrEmpty(dir))
            {
                var trimmedDir = Path.TrimEndingDirectorySeparator(dir);
                if (string.Equals(trimmedDir, fullArtDir, StringComparison.OrdinalIgnoreCase))
                    break;

                if (!TryCheckNotReparseDirectory(trimmedDir, mustExist: requireExisting, out _))
                    return false;

                var parent = Path.GetDirectoryName(trimmedDir);
                if (string.IsNullOrEmpty(parent) || parent.Length >= trimmedDir.Length)
                    return false;
                dir = parent;
            }

            if (Directory.Exists(fullPath))
                return false;

            if (File.Exists(fullPath))
            {
                var attrs = File.GetAttributes(fullPath);
                return (attrs & FileAttributes.ReparsePoint) == 0;
            }

            if (requireExisting)
                return false;

            // 目标文件尚未创建时也需拦截悬空文件符号链接
            return !IsReparseOrUnexpectedEntry(fullPath);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCheckNotReparseDirectory(string dirPath, bool mustExist, out string reason)
    {
        reason = "";
        try
        {
            if (File.Exists(dirPath))
            {
                reason = $"路径为文件而非目录: {dirPath}";
                return false;
            }

            var dirInfo = new DirectoryInfo(dirPath);
            if (!dirInfo.Exists)
            {
                // 悬空联接点/目录符号链接的 Exists 可能为 false，仍可通过 GetAttributes 检出 ReparsePoint
                if (IsReparseOrUnexpectedEntry(dirPath))
                {
                    reason = $"检测到悬空重解析点: {dirPath}";
                    return false;
                }

                if (mustExist)
                {
                    reason = $"目录不存在: {dirPath}";
                    return false;
                }

                return true;
            }

            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                reason = $"检测到重解析点目录: {dirPath}";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            reason = $"目录安全校验失败 ({ex.GetType().Name}): {ex.Message}";
            return false;
        }
    }

    private static bool IsReparseOrUnexpectedEntry(string path)
    {
        try
        {
            if (Directory.Exists(path)) return true;
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsSubPathOf(string path, string parentDir)
    {
        try
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var fullParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDir));
            var parentPrefix = fullParent.EndsWith(Path.DirectorySeparatorChar)
                ? fullParent
                : fullParent + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase)
                && fullPath.Length > parentPrefix.Length;
        }
        catch
        {
            return false;
        }
    }

    private bool SaveLocked()
    {
        _pendingSave = !_loaded || !TrySaveItemsLocked(_items);
        return !_pendingSave;
    }

    private bool TrySaveItemsLocked(IReadOnlyList<RecentMediaItem> itemsToSave)
    {
        try
        {
            if (!TryCheckNotReparseDirectory(_dataDir, mustExist: false, out var preDirReason))
            {
                Diag.Log($"[recent-media] 数据目录不安全，拒绝写盘 ({preDirReason}): {_dataDir}");
                return false;
            }

            Directory.CreateDirectory(_dataDir);

            if (!TryCheckNotReparseDirectory(_dataDir, mustExist: true, out var postDirReason))
            {
                Diag.Log($"[recent-media] 数据目录创建后校验失败，拒绝写盘 ({postDirReason}): {_dataDir}");
                return false;
            }

            if (IsReparseOrUnexpectedEntry(_dataPath))
            {
                Diag.Log($"[recent-media] 历史目标路径为重解析点或目录，拒绝写盘: {_dataPath}");
                return false;
            }

            // 曲名 / 艺人 / 专辑 / 来源应用与曲目 ID 可能暴露用户隐私：落盘前统一走 DPAPI（CurrentUser）加密，
            // 单条加密失败时跳过而不写明文（与 ShelfStore 保持同一安全边界）；封面文件名与数值/时间字段维持原样。
            var encryptedItems = new List<PersistedItem>(itemsToSave.Count);
            foreach (var item in itemsToSave)
            {
                if (TryBuildEncryptedPersistedItem(item) is { } encrypted)
                    encryptedItems.Add(encrypted);
            }

            var payload = new PersistedPayload
            {
                Version = CurrentSchemaVersion,
                Items = encryptedItems,
            };

            var json = JsonSerializer.Serialize(payload, JsonOptions);
            var tmpPath = $"{_dataPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

            try
            {
                WriteDurable(tmpPath, Utf8NoBom.GetBytes(json));
                File.Move(tmpPath, _dataPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }

            return true;
        }
        catch (Exception ex)
        {
            // 记录诊断日志并诚实向上报告失败；普通后台写盘调用者忽略返回值而不打断播放
            Diag.Log($"[recent-media] 写盘失败 ({ex.GetType().Name}): {ex.Message}");
            return false;
        }
    }

    private PersistedItem? TryBuildEncryptedPersistedItem(RecentMediaItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Title))
            return null;

        try
        {
            return new PersistedItem
            {
                Title = SecureText.Protect(item.Title),
                Artist = ProtectOptionalText(item.Artist),
                Album = ProtectOptionalText(item.Album),
                SourceAppId = ProtectOptionalText(item.SourceAppId),
                SourceAppDisplayName = ProtectOptionalText(item.SourceAppDisplayName),
                PlayedAtUtc = item.PlayedAtUtc.ToUniversalTime(),
                ArtworkFile = ExtractArtworkFileName(item.ArtworkPath),
                AccentColorHex = item.AccentColorHex,
                SourceTrackId = ProtectOptionalText(item.SourceTrackId),
                LastPositionSeconds = item.LastPositionSeconds,
                DurationSeconds = item.DurationSeconds,
            };
        }
        catch
        {
            // DPAPI 加密失败时宁可跳过该条，也不允许降级回落为明文落盘
            return null;
        }
    }

    private static string? ProtectOptionalText(string? value)
        => string.IsNullOrEmpty(value) ? null : SecureText.Protect(value);

    private static bool TryDecryptTextField(string? rawValue, out string plainValue, ref bool dirty)
    {
        plainValue = "";
        if (string.IsNullOrWhiteSpace(rawValue))
            return true;

        if (SecureText.IsProtected(rawValue))
        {
            if (!SecureText.TryUnprotect(rawValue, out var unprotected))
                return false;

            plainValue = unprotected.Trim();
            return true;
        }

        // 旧版明文条目：兼容读入并标脏，随后由 Load() 立即以密文重写升级
        plainValue = rawValue.Trim();
        dirty = true;
        return true;
    }

    /// <summary>
    /// 写临时文件并强制落盘（WriteThrough + Flush(true)）后才交给 File.Move 原子替换：
    /// 否则断电时 NTFS 可能只提交了重命名、数据仍在缓存里，留下全零/空的目标文件。
    /// </summary>
    private static void WriteDurable(string path, byte[] bytes)
    {
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 4096, FileOptions.WriteThrough);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    private string? ExtractArtworkFileName(string? artworkPath)
    {
        if (string.IsNullOrWhiteSpace(artworkPath)) return null;
        try
        {
            var fullArtDir = Path.GetFullPath(_artworkDir);
            if (!fullArtDir.EndsWith(Path.DirectorySeparatorChar))
                fullArtDir += Path.DirectorySeparatorChar;

            var fullPath = Path.GetFullPath(artworkPath);
            if (fullPath.StartsWith(fullArtDir, StringComparison.OrdinalIgnoreCase))
                return Path.GetFileName(fullPath);
        }
        catch { }

        return Path.GetFileName(artworkPath);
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
            var dirInfo = new DirectoryInfo(dirPath);
            if (!dirInfo.Exists || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                return 0;

            long total = 0;
            foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) == 0)
                        total += Math.Max(0L, file.Length);
                }
                catch { }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[recent-media] Changed 回调异常: {ex.Message}");
        }
    }

    private static string? NormalizeAccentHex(string? hex)
        => TryParseAccentHex(hex) is { } c ? FormatAccentHex(c) : null;

    private static string CleanGenericAppLabel(string raw)
    {
        var s = raw.Trim();
        if (string.IsNullOrEmpty(s)) return "";

        // 纯 16 位十六进制哈希（如 Firefox 某些安装生成的 AUMID）对用户无可读意义
        if (s.Length >= 12 && s.All(Uri.IsHexDigit))
            return "";

        if (s.Length > 1 && s.All(c => !char.IsUpper(c)))
            return char.ToUpperInvariant(s[0]) + s[1..];

        return s;
    }

    private sealed class PersistedPayload
    {
        public int Version { get; set; } = CurrentSchemaVersion;
        public List<PersistedItem>? Items { get; set; }
    }

    private sealed class PersistedItem
    {
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public string? SourceAppId { get; set; }
        public string? SourceAppDisplayName { get; set; }
        public DateTimeOffset PlayedAtUtc { get; set; }
        public string? ArtworkFile { get; set; }
        public string? ArtworkPath { get; set; }
        public string? AccentColorHex { get; set; }
        public string? SourceTrackId { get; set; }
        public double? LastPositionSeconds { get; set; }
        public double? DurationSeconds { get; set; }
    }
}
