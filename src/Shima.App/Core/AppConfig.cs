using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shima.Core;

/// <summary>界面显示语言。</summary>
public enum UiLanguage
{
    /// <summary>English（默认）。</summary>
    En,

    /// <summary>简体中文。</summary>
    Zh,
}

/// <summary>外语歌词的翻译显示方式。</summary>
public enum LyricTranslationMode
{
    /// <summary>原文 + 译文双行。</summary>
    Both,

    /// <summary>只显示译文。没有译文时回落到原文 —— 否则中文歌会整个空掉。</summary>
    TranslationOnly,

    /// <summary>只显示原文，不显示译文。</summary>
    OriginalOnly,
}

/// <summary>岛体表面外观模式。</summary>
public enum SurfaceThemeMode
{
    /// <summary>自动：深色桌面背景下切换为浅色岛体。</summary>
    Auto,

    /// <summary>始终深色岛体。</summary>
    Dark,

    /// <summary>始终浅色岛体。</summary>
    Light,
}

/// <summary>剪贴板历史条目的保留时长。</summary>
public enum ClipboardRetentionMode
{
    OneHour,
    FiveHours,
    TwelveHours,
    OneDay,
    SevenDays,
    Never,
    Custom,
}

/// <summary>文件中转站条目的保留时长。</summary>
public enum FilesRetentionMode
{
    OneHour,
    FiveHours,
    TwelveHours,
    OneDay,
    ClearOnExit,
    Custom,
}

/// <summary>多显示器显示策略。</summary>
public enum MonitorTargetMode
{
    /// <summary>始终显示在主显示器（默认）。</summary>
    Primary,

    /// <summary>固定在指定显示器（按 <see cref="AppConfig.TargetMonitorDeviceName"/> 匹配，未连接时回落主屏）。</summary>
    Specific,

    /// <summary>跟随鼠标指针所在的显示器自动切换。</summary>
    FollowCursor,
}

/// <summary>岛体整体缩放档位。</summary>
public enum IslandScalePreset
{
    /// <summary>标准（100%，默认）。</summary>
    Standard,

    /// <summary>紧凑（90%）。</summary>
    Compact,

    /// <summary>宽大（115%）。</summary>
    Large,
}

/// <summary>前台窗口进入全屏时岛体的避让行为。</summary>
public enum FullscreenBehavior
{
    /// <summary>自动避让：任意前台全屏应用时自动隐藏（默认）。</summary>
    AutoHide,

    /// <summary>仅游戏避让：允许浏览器 F11 / IDE / 视频全屏时保持可见，仅全屏游戏时隐藏。</summary>
    GamesOnly,

    /// <summary>始终显示：全屏时也不隐藏岛体。</summary>
    AlwaysShow,
}

/// <summary>设置窗口可恢复默认的分页。</summary>
public enum SettingsSection
{
    General,
    Modules,
    Music,
    Weather,
    Hotkeys,
}

/// <summary>当前正在播放曲目的单曲歌词偏移目标标识。</summary>
public readonly record struct TrackLyricOffsetTarget(string TrackKey, string Title, string Artist);

/// <summary>
/// 用户配置，存在 %APPDATA%\Shima\config.json。
///
/// 读失败一律回落到默认值而不是报错退出 —— 配置文件损坏不该让岛体起不来。
/// 写失败也只是静默放弃：下次启动回到默认，比弹一个用户无从处理的错误框好。
/// </summary>
public sealed class AppConfig : IJsonOnDeserializing, IJsonOnDeserialized
{
    /// <summary>各 Provider 的开关。键是 Provider 的 Id，缺省视为启用。</summary>
    public Dictionary<string, bool> Providers { get; set; } = [];

    /// <summary>界面显示语言（全应用统一：设置页、托盘菜单、岛体卡片与提示）。默认英文。</summary>
    public UiLanguage Language { get; set; } = UiLanguage.En;

    /// <summary>音乐与媒体模块（播放控制、逐句歌词与频谱）。默认启用，不听歌的用户可关闭。</summary>
    public bool MediaEnabled { get; set; } = true;

    /// <summary>AirPods 蓝牙交互模块（开盖弹窗、电量联动与摘耳自动暂停）。默认启用。</summary>
    public bool AirPodsEnabled { get; set; } = true;

    /// <summary>剪贴板与文件中转站模块。默认启用，关闭后隐藏工具栏入口并停止剪贴板监听。</summary>
    public bool ShelfEnabled { get; set; } = true;

    public const int MinCustomRetentionMinutes = 1;
    public const int MaxCustomRetentionMinutes = 43_200; // 30 天
    public const int DefaultCustomRetentionMinutes = 180; // 3 小时

    /// <summary>剪贴板历史留存时长。默认 5 小时。</summary>
    public ClipboardRetentionMode ClipboardRetention { get; set; } = ClipboardRetentionMode.FiveHours;

    /// <summary>文件中转站留存时长。默认 5 小时。</summary>
    public FilesRetentionMode FilesRetention { get; set; } = FilesRetentionMode.FiveHours;

    /// <summary>剪贴板自定义留存时长（分钟，范围 1..43200）。当 <see cref="ClipboardRetention"/> 为 Custom 时生效。</summary>
    public int ClipboardCustomRetentionMinutes { get; set; } = DefaultCustomRetentionMinutes;

    /// <summary>文件中转站自定义留存时长（分钟，范围 1..43200）。当 <see cref="FilesRetention"/> 为 Custom 时生效。</summary>
    public int FilesCustomRetentionMinutes { get; set; } = DefaultCustomRetentionMinutes;

    /// <summary>规范化自定义留存分钟数至合法区间 [1, 43200]。</summary>
    public static int ClampCustomRetentionMinutes(int minutes) =>
        Math.Clamp(minutes, MinCustomRetentionMinutes, MaxCustomRetentionMinutes);

    /// <summary>将剪贴板留存档位折算为 TTL；返回 <c>null</c> 表示永不过期。</summary>
    public static TimeSpan? GetClipboardRetentionTtl(
        ClipboardRetentionMode mode,
        int customMinutes = DefaultCustomRetentionMinutes) => mode switch
    {
        ClipboardRetentionMode.OneHour => TimeSpan.FromHours(1),
        ClipboardRetentionMode.FiveHours => TimeSpan.FromHours(5),
        ClipboardRetentionMode.TwelveHours => TimeSpan.FromHours(12),
        ClipboardRetentionMode.OneDay => TimeSpan.FromHours(24),
        ClipboardRetentionMode.SevenDays => TimeSpan.FromDays(7),
        ClipboardRetentionMode.Never => null,
        ClipboardRetentionMode.Custom => TimeSpan.FromMinutes(ClampCustomRetentionMinutes(customMinutes)),
        _ => TimeSpan.FromHours(5),
    };

    /// <summary>将文件中转站留存档位折算为 TTL；返回 <c>null</c> 表示不按定时器淘汰（退出时清空）。</summary>
    public static TimeSpan? GetFilesRetentionTtl(
        FilesRetentionMode mode,
        int customMinutes = DefaultCustomRetentionMinutes) => mode switch
    {
        FilesRetentionMode.OneHour => TimeSpan.FromHours(1),
        FilesRetentionMode.FiveHours => TimeSpan.FromHours(5),
        FilesRetentionMode.TwelveHours => TimeSpan.FromHours(12),
        FilesRetentionMode.OneDay => TimeSpan.FromHours(24),
        FilesRetentionMode.ClearOnExit => null,
        FilesRetentionMode.Custom => TimeSpan.FromMinutes(ClampCustomRetentionMinutes(customMinutes)),
        _ => TimeSpan.FromHours(5),
    };

    [JsonIgnore]
    public TimeSpan? EffectiveClipboardRetentionTtl =>
        GetClipboardRetentionTtl(ClipboardRetention, ClipboardCustomRetentionMinutes);

    [JsonIgnore]
    public TimeSpan? EffectiveFilesRetentionTtl =>
        GetFilesRetentionTtl(FilesRetention, FilesCustomRetentionMinutes);

    /// <summary>频谱随音乐律动。</summary>
    public bool PulseEnabled { get; set; } = true;

    /// <summary>忽略浏览器（Chrome / Edge / Firefox / Brave / Opera / Vivaldi 等）的 SMTC 媒体会话，避免网页视频抢占音乐卡片。默认关闭。</summary>
    public bool IgnoreBrowserMedia { get; set; } = false;

    /// <summary>岛体被其他通知占据或切到非音乐视图时，在岛体右侧显示紧凑的后台音乐频谱圆球。默认开启。</summary>
    public bool BackgroundMusicOrbEnabled { get; set; } = true;

    /// <summary>摘下 AirPods 时自动暂停媒体播放，60 秒内重新佩戴自动恢复（全程本地蓝牙检测）。</summary>
    public bool AirPodsEarDetection { get; set; } = true;

    /// <summary>
    /// 收起态显示歌词。**默认关闭**：它需要联网，会把当前播放的曲目名
    /// 发到第三方词库（网易云 / AMLL TTML / LRCLIB）去换歌词。这属于用户该主动同意的事，不该默认替他决定。
    /// 关闭后不会创建歌词服务，绝不会发起任何网络请求。
    /// </summary>
    public bool LyricsEnabled { get; set; }

    /// <summary>
    /// 网易云曲目是否优先匹配社区 CC0 精校逐字词库（AMLL TTML DB）。默认开启；
    /// 当 <see cref="LyricsEnabled"/> 为 <c>false</c> 时绝不发起任何网络请求。
    /// </summary>
    public bool LyricsUseAmllTtml { get; set; } = true;

    /// <summary>
    /// 是否启用 LRCLIB 开源词库作为非网易云播放器主源与兜底源（含交叉校核网易云译文补全）。默认开启；
    /// 当 <see cref="LyricsEnabled"/> 为 <c>false</c> 时绝不发起任何网络请求。
    /// </summary>
    public bool LyricsUseLrclib { get; set; } = true;

    /// <summary>
    /// 降水提醒与气象预警。**默认关闭**：它要用系统定位，并把坐标发到天气服务商。
    /// 位置比曲目名敏感得多，更该由用户主动点头。
    /// </summary>
    public bool WeatherEnabled { get; set; }

    /// <summary>
    /// 手填的坐标，填了就**不再调用系统定位**。
    /// 用于两种情况：系统定位权限拿不到，或者不愿意让程序读真实位置而想给个大概的地点。
    /// </summary>
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }

    /// <summary>
    /// 手填的行政区，形如「辽宁省沈阳市」。填了就**跳过反向地理编码**。
    ///
    /// 气象预警是按行政区组织的，而系统定位只给坐标（实测 CivicAddress 是空的），
    /// 中间要一次反查。填了这一项就不必让坐标经过第三方地理服务，
    /// 反查结果不准时也能手动纠正。
    /// </summary>
    public string? WeatherRegion { get; set; }

    /// <summary>
    /// 外语歌词的翻译显示方式。
    ///
    /// <c>Both</c>（默认）= 原文 + 译文双行，<c>TranslationOnly</c> = 只显示译文，
    /// <c>OriginalOnly</c> = 只显示原文（等于关掉翻译）。
    ///
    /// 中文歌不受影响 —— 数据源只对外语歌提供译文，中文歌的译文字段直接是空的，
    /// 所以"非简体中文才翻译"是自动的，不需要在这里配。
    /// </summary>
    public LyricTranslationMode LyricTranslation { get; set; } = LyricTranslationMode.Both;

    /// <summary>
    /// 扬声器（及其他非耳机输出）下的歌词微调偏移（毫秒）。**正数 = 歌词延后**，负数 = 提前。
    /// 默认 0：动画视觉前瞻（+110ms）、网易云上报领先量（-275ms）与当前输出设备自动延迟已独立扣除。
    /// 觉得早可往右加（正数延后），觉得慢可往左拉（负数提前）。
    /// </summary>
    public int LyricOffsetMs { get; set; } = 0;

    private const int LegacyDefaultLyricOffsetHeadphoneMs = 200;

    public const int DefaultLyricOffsetHeadphoneMs = 0;

    public const int CurrentLyricOffsetCalibrationVersion = 2;

    private int _lyricOffsetHeadphoneMs = DefaultLyricOffsetHeadphoneMs;
    private int _lyricOffsetCalibrationVersion = CurrentLyricOffsetCalibrationVersion;
    private int? _deserializedLyricOffsetHeadphoneMs;
    private int? _deserializedLyricOffsetCalibrationVersion;

    /// <summary>
    /// 耳机 / AirPods 输出下的用户歌词微调偏移（毫秒），含义同 <see cref="LyricOffsetMs"/>。
    /// 蓝牙 / 无线耳机延迟已按型号与传输链路自动校准，此处默认 0 仅用于个人微调。
    /// 输出设备在扬声器与耳机间切换时自动改用对应的值。
    /// </summary>
    public int LyricOffsetHeadphoneMs
    {
        get => _lyricOffsetHeadphoneMs;
        set
        {
            if (_isDeserializing) _deserializedLyricOffsetHeadphoneMs = value;
            _lyricOffsetHeadphoneMs = value;
        }
    }

    /// <summary>
    /// 歌词偏移基准版本号。v1 时代耳机默认偏移含 +200ms 估算蓝牙延迟；
    /// v2 起蓝牙/耳机延迟改为按型号自动校准，反序列化旧版配置时自动执行一次性 -200ms 迁移。
    /// </summary>
    public int LyricOffsetCalibrationVersion
    {
        get => _lyricOffsetCalibrationVersion;
        set
        {
            if (_isDeserializing) _deserializedLyricOffsetCalibrationVersion = value;
            _lyricOffsetCalibrationVersion = value;
        }
    }

    /// <summary>
    /// 是否按检测到的蓝牙 / 无线耳机型号与传输链路自动补偿歌词音频延迟。
    /// 默认开启；关闭时自动延迟视为 0 ms，完全交由用户手动偏移滑块控制。
    /// </summary>
    public bool LyricAutoLatencyEnabled { get; set; } = true;

    public const int MinTrackLyricOffsetMs = -1000;
    public const int MaxTrackLyricOffsetMs = 1000;
    public const int MaxTrackLyricOffsets = 200;

    private Dictionary<string, int> _trackLyricOffsetsMs = new(StringComparer.Ordinal);
    private FrozenDictionary<string, int> _trackLyricOffsetSnapshot = FrozenDictionary<string, int>.Empty;

    /// <summary>
    /// 单曲歌词微调偏移表（毫秒，范围 -1000..1000，叠加在当前扬声器/耳机全局偏移之上）。
    /// 键优先使用播放器曲目 ID（如 id:ncm:1890892652），无 ID 时回落规范化歌名+歌手（t:title|artist）。
    /// 值为 0 的条目自动移除，最多保留 200 条。
    /// </summary>
    public Dictionary<string, int> TrackLyricOffsetsMs
    {
        get => _trackLyricOffsetsMs;
        set
        {
            _trackLyricOffsetsMs = SanitizeTrackLyricOffsets(value);
            RefreshTrackLyricOffsetSnapshot();
        }
    }

    /// <summary>当前已保存的单曲独立偏移数量（线程安全快照）。</summary>
    [JsonIgnore]
    public int TrackLyricOffsetCount => _trackLyricOffsetSnapshot.Count;

    /// <summary>按当前输出是否为耳机 / AirPods 挑出生效的歌词偏移。</summary>
    public int ResolveLyricOffsetMs(bool headphoneActive) =>
        headphoneActive ? LyricOffsetHeadphoneMs : LyricOffsetMs;

    /// <summary>计算当前生效的输出设备自动延迟（毫秒）：关闭自适应时返回 0。</summary>
    public int ResolveOutputLatencyMs(int detectedOutputLatencyMs) =>
        LyricAutoLatencyEnabled ? Math.Max(0, detectedOutputLatencyMs) : 0;

    /// <summary>
    /// 构造单曲偏移稳定主键：有播放器曲目 ID（如 ncm:1890892652）时优先用 id: 键隔离同歌名不同版本，
    /// 否则回落规范化歌名+歌手键 t:title|artist。无效标题且无 ID 时返回空串。
    /// </summary>
    public static string BuildTrackLyricOffsetKey(string? title, string? artist, string? sourceTrackId = null)
    {
        var normId = NormalizeTrackKeyPart(sourceTrackId, maxLen: 120);
        if (!string.IsNullOrEmpty(normId))
            return "id:" + normId;

        var normTitle = NormalizeTrackKeyPart(title, maxLen: 110);
        if (string.IsNullOrEmpty(normTitle))
            return string.Empty;

        var normArtist = NormalizeTrackKeyPart(artist, maxLen: 70);
        return string.IsNullOrEmpty(normArtist)
            ? "t:" + normTitle
            : $"t:{normTitle}|{normArtist}";
    }

    /// <summary>后台线程安全：读取指定曲目键的单曲偏移（毫秒，未设置返回 0）。</summary>
    public int GetTrackLyricOffsetMs(string? trackKey)
    {
        if (string.IsNullOrWhiteSpace(trackKey)) return 0;
        return _trackLyricOffsetSnapshot.TryGetValue(trackKey.Trim(), out var ms) ? ms : 0;
    }

    /// <summary>
    /// 设置或清除（ms == 0）指定曲目键的单曲歌词微调偏移，并刷新只读快照。
    /// 返回是否发生了实际变更。
    /// </summary>
    public bool SetTrackLyricOffsetMs(string? trackKey, int offsetMs)
    {
        var cleanKey = SanitizeTrackOffsetKey(trackKey);
        if (string.IsNullOrEmpty(cleanKey)) return false;

        var clamped = Math.Clamp(offsetMs, MinTrackLyricOffsetMs, MaxTrackLyricOffsetMs);
        lock (_gate)
        {
            if (clamped == 0)
            {
                if (!_trackLyricOffsetsMs.Remove(cleanKey)) return false;
                RefreshTrackLyricOffsetSnapshot();
                return true;
            }

            if (_trackLyricOffsetsMs.TryGetValue(cleanKey, out var existing) && existing == clamped)
                return false;

            if (!_trackLyricOffsetsMs.ContainsKey(cleanKey) && _trackLyricOffsetsMs.Count >= MaxTrackLyricOffsets)
            {
                string? oldestKey = null;
                foreach (var k in _trackLyricOffsetsMs.Keys)
                {
                    oldestKey = k;
                    break;
                }
                if (oldestKey is not null)
                    _trackLyricOffsetsMs.Remove(oldestKey);
            }

            _trackLyricOffsetsMs[cleanKey] = clamped;
            RefreshTrackLyricOffsetSnapshot();
            return true;
        }
    }

    /// <summary>清空全部单曲歌词偏移记忆，返回清除条数。</summary>
    public int ClearTrackLyricOffsets()
    {
        lock (_gate)
        {
            var count = _trackLyricOffsetsMs.Count;
            if (count == 0) return 0;
            _trackLyricOffsetsMs.Clear();
            RefreshTrackLyricOffsetSnapshot();
            return count;
        }
    }

    private void RefreshTrackLyricOffsetSnapshot()
        => _trackLyricOffsetSnapshot = _trackLyricOffsetsMs.ToFrozenDictionary(StringComparer.Ordinal);

    private static string NormalizeTrackKeyPart(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        var pendingSpace = false;
        foreach (var ch in raw.Trim())
        {
            if (char.IsControl(ch)) continue;
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                if (sb.Length + 1 >= maxLen) break;
                sb.Append(' ');
                pendingSpace = false;
            }

            if (sb.Length >= maxLen) break;
            sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString().Trim();
    }

    private static string SanitizeTrackOffsetKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return string.Empty;
        var key = rawKey.Trim();
        if (key.Length > 200) return string.Empty;
        foreach (var ch in key)
        {
            if (char.IsControl(ch)) return string.Empty;
        }
        return key;
    }

    private static Dictionary<string, int> SanitizeTrackLyricOffsets(Dictionary<string, int>? source)
    {
        var clean = new Dictionary<string, int>(StringComparer.Ordinal);
        if (source is null || source.Count == 0) return clean;

        foreach (var (rawKey, rawValue) in source)
        {
            if (clean.Count >= MaxTrackLyricOffsets) break;
            var key = SanitizeTrackOffsetKey(rawKey);
            if (string.IsNullOrEmpty(key)) continue;
            var clamped = Math.Clamp(rawValue, MinTrackLyricOffsetMs, MaxTrackLyricOffsetMs);
            if (clamped == 0) continue;
            clean[key] = clamped;
        }

        return clean;
    }

    /// <summary>灵动点模式。</summary>
    public bool DotMode { get; set; }

    /// <summary>鼠标悬停在岛体上片刻自动展开详情卡，移开后平滑收起。默认关闭。</summary>
    public bool HoverAutoExpand { get; set; }

    public const double CompactScaleFactor = 0.90;
    public const double StandardScaleFactor = 1.00;
    public const double LargeScaleFactor = 1.15;

    /// <summary>多显示器显示策略（Primary / Specific / FollowCursor）。默认 Primary。</summary>
    public MonitorTargetMode MonitorTarget { get; set; } = MonitorTargetMode.Primary;

    /// <summary>当 <see cref="MonitorTarget"/> 为 Specific 时指定的显示器设备名（如 "\\\\.\\DISPLAY1"）。</summary>
    public string? TargetMonitorDeviceName { get; set; }

    /// <summary>岛体整体缩放档位（Compact 90% / Standard 100% / Large 115%）。默认 Standard。</summary>
    public IslandScalePreset IslandScale { get; set; } = IslandScalePreset.Standard;

    /// <summary>将岛体缩放档位折算为倍率系数。</summary>
    public static double GetIslandScaleFactor(IslandScalePreset preset) => preset switch
    {
        IslandScalePreset.Compact => CompactScaleFactor,
        IslandScalePreset.Large => LargeScaleFactor,
        _ => StandardScaleFactor,
    };

    [JsonIgnore]
    public double EffectiveIslandScaleFactor => GetIslandScaleFactor(IslandScale);

    /// <summary>前台全屏窗口时的避让策略（AutoHide / GamesOnly / AlwaysShow）。默认 AutoHide。</summary>
    public FullscreenBehavior FullscreenBehavior { get; set; } = FullscreenBehavior.AutoHide;

    /// <summary>右键工具栏内置默认视图 ProviderId 顺序。</summary>
    public static readonly IReadOnlyList<string> DefaultToolbarOrder = App.ToolbarCatalog.Ids;

    private List<string> _toolbarOrder = [];
    private List<string> _toolbarHiddenItems = ["plugins"];
    // Old profiles wrote an empty hidden list even before the plugin entry existed.
    public int ToolbarDefaultsVersion { get; set; } = 1;

    /// <summary>
    /// 右键工具栏视图图标的自定义顺序（ProviderId 列表）。
    /// 空列表表示沿用内置默认顺序；未列出的已启用视图按默认顺序追加到末尾。
    /// </summary>
    public List<string> ToolbarOrder
    {
        get => _toolbarOrder;
        set => _toolbarOrder = SanitizeToolbarIdList(value);
    }

    /// <summary>
    /// 从右键工具栏隐藏的视图 ProviderId 列表。仅隐藏工具栏入口，不关闭后台模块本身。
    /// </summary>
    public List<string> ToolbarHiddenItems
    {
        get => _toolbarHiddenItems;
        set => _toolbarHiddenItems = SanitizeToolbarIdList(value);
    }

    private SurfaceThemeMode _surfaceTheme = SurfaceThemeMode.Auto;
    private bool _isDeserializing;
    private SurfaceThemeMode? _deserializedSurfaceTheme;
    private bool? _deserializedAdaptiveLightSurface;

    /// <summary>岛体表面主题模式（Auto / Dark / Light）。默认 Auto。</summary>
    public SurfaceThemeMode SurfaceTheme
    {
        get => _surfaceTheme;
        set
        {
            if (_isDeserializing) _deserializedSurfaceTheme = value;
            _surfaceTheme = value;
        }
    }

    /// <summary>是否已看过首次启动欢迎引导。</summary>
    public bool HasSeenWelcome { get; set; } = false;

    /// <summary>启动时自动匿名检查更新（仅读取版本清单，零遥测）。默认开启，可在设置中关闭。</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>用户选择跳过的新版本号（如 "1.1.0"）。</summary>
    public string? SkippedVersion { get; set; }

    /// <summary>上次成功检查更新的 UTC 时间（用于 6 小时自动检查节流）。</summary>
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    /// <summary>上次启动时的应用版本号（用于升级后首启播发「Welcome to vX.Y.Z」动画）。</summary>
    public string? LastLaunchedVersion { get; set; }

    /// <summary>深色桌面背景下自动平滑切换为白色亮面岛体，保持清晰可见。默认开启，与 SurfaceTheme 保持同步。</summary>
    public bool AdaptiveLightSurface
    {
        get => _surfaceTheme == SurfaceThemeMode.Auto;
        set
        {
            if (_isDeserializing)
            {
                _deserializedAdaptiveLightSurface = value;
                return;
            }

            _surfaceTheme = value ? SurfaceThemeMode.Auto : SurfaceThemeMode.Dark;
        }
    }

    void IJsonOnDeserializing.OnDeserializing()
    {
        _isDeserializing = true;
        ToolbarDefaultsVersion = 0;
        _deserializedSurfaceTheme = null;
        _deserializedAdaptiveLightSurface = null;
        _deserializedLyricOffsetHeadphoneMs = null;
        _deserializedLyricOffsetCalibrationVersion = null;
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        _isDeserializing = false;
        if (ToolbarDefaultsVersion < 1)
        {
            SetToolbarItemVisible("plugins", false);
            ToolbarDefaultsVersion = 1;
        }
        if (_deserializedSurfaceTheme is { } st)
        {
            _surfaceTheme = st;
        }
        else if (_deserializedAdaptiveLightSurface is { } adaptive)
        {
            _surfaceTheme = adaptive ? SurfaceThemeMode.Auto : SurfaceThemeMode.Dark;
        }

        // 一次性 v1 -> v2 迁移：旧版无校准版本号（或 < 2）且 JSON 显式存有耳机偏移时扣除旧默认 200ms，
        // 避免与自动检测的蓝牙设备延迟叠加双扣；更早期无耳机字段的配置保持 0。
        if ((_deserializedLyricOffsetCalibrationVersion is null
                || _deserializedLyricOffsetCalibrationVersion.Value < CurrentLyricOffsetCalibrationVersion)
            && _deserializedLyricOffsetHeadphoneMs is { } oldHp)
        {
            _lyricOffsetHeadphoneMs = Math.Clamp(oldHp - LegacyDefaultLyricOffsetHeadphoneMs, -1000, 1000);
        }

        _lyricOffsetCalibrationVersion = CurrentLyricOffsetCalibrationVersion;
    }

    private Dictionary<string, string> _agyAccountAliases = new(StringComparer.Ordinal);
    private List<string> _hiddenAgyAccountKeys = [];

    /// <summary>
    /// 只读快照：AgyQuotaProvider 的后台线程通过 <see cref="TryGetAgyAccountAlias"/> 读它，
    /// UI 线程每次改动别名后整体替换，读写两侧永远不碰同一个可变字典。
    /// </summary>
    private volatile FrozenDictionary<string, string> _agyAliasSnapshot = FrozenDictionary<string, string>.Empty;

    /// <summary>只读快照：AgyQuotaProvider 后台线程据此过滤被用户移出的不透明账号键。</summary>
    private volatile FrozenSet<string> _hiddenAgyKeySnapshot = FrozenSet<string>.Empty;

    /// <summary>
    /// AGY 账号本地短别名映射，键为不透明账号键哈希（绝不存储邮箱）。
    /// 经过归一化清理：禁止含 '@'、裁剪并限制最多 6 个字符。
    /// 运行时改动请走 <see cref="SetAgyAccountAlias"/>，不要直接改这个字典 —— 否则后台快照不会刷新。
    /// </summary>
    public Dictionary<string, string> AgyAccountAliases
    {
        get => _agyAccountAliases;
        set
        {
            _agyAccountAliases = value ?? new Dictionary<string, string>(StringComparer.Ordinal);
            RefreshAgyAliasSnapshot();
        }
    }

    /// <summary>
    /// 被用户从设置页移出的 AGY 账号键（不透明哈希，绝不存储邮箱）。
    /// 运行时改动请走 <see cref="HideAgyAccount"/> / <see cref="RestoreAllHiddenAgyAccounts"/>。
    /// </summary>
    public List<string> HiddenAgyAccountKeys
    {
        get => _hiddenAgyAccountKeys;
        set
        {
            _hiddenAgyAccountKeys = SanitizeAccountKeyList(value);
            RefreshHiddenAgyKeySnapshot();
        }
    }

    /// <summary>当前被移出/隐藏的 AGY 账号数量。</summary>
    [JsonIgnore]
    public int HiddenAgyAccountCount => _hiddenAgyKeySnapshot.Count;

    /// <summary>
    /// AGY 账号键 HMAC 的本机随机盐（Base64，32 字节）。缺失时自动生成。
    /// 有了它，配置文件里的账号键就无法通过对常见邮箱做 SHA-256 字典比对反推出来。
    /// </summary>
    public string? AgyAccountKeySalt { get; set; }

    /// <summary>
    /// 本次会话是否以只读方式加载（config.json 存在但被占用 / 无权限读取）。
    /// 只读时 <see cref="Save"/> 不落盘，避免用默认值覆盖用户真实配置。
    /// </summary>
    [JsonIgnore]
    public bool IsReadOnly { get; internal set; }

    // An explicit null in a complete backup clears the binding. Partial imports may omit it.
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? ExpandHotkey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? DotHotkey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? ClipboardHotkey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? FilesHotkey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? PluginsHotkey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? SettingsHotkey { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? HideHotkey { get; set; }

    internal string? GetHotkey(HotkeyKind kind) => kind switch
    {
        HotkeyKind.Expand => ExpandHotkey,
        HotkeyKind.Dot => DotHotkey,
        HotkeyKind.Clipboard => ClipboardHotkey,
        HotkeyKind.Files => FilesHotkey,
        HotkeyKind.Plugins => PluginsHotkey,
        HotkeyKind.Settings => SettingsHotkey,
        HotkeyKind.Hide => HideHotkey,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal void SetHotkey(HotkeyKind kind, string? label)
    {
        label = NormalizeString(label);
        switch (kind)
        {
            case HotkeyKind.Expand: ExpandHotkey = label; break;
            case HotkeyKind.Dot: DotHotkey = label; break;
            case HotkeyKind.Clipboard: ClipboardHotkey = label; break;
            case HotkeyKind.Files: FilesHotkey = label; break;
            case HotkeyKind.Plugins: PluginsHotkey = label; break;
            case HotkeyKind.Settings: SettingsHotkey = label; break;
            case HotkeyKind.Hide: HideHotkey = label; break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    /// <summary>
    /// 节电模式（旧版 powrprof 阈值路径）开启前用户原本的自动开启阈值（%）。
    /// 开启时阈值被改成 100，原值只在内存里的话，重启后再关闭就只能写回默认 20%。
    /// 为 null 表示尚未记录。
    /// </summary>
    public uint? PowerSaverRestoreThreshold { get; set; }

    /// <summary>
    /// 标记是否正由 Shima 通过旧版 powrprof DC 阈值路径（写入 100%）开启了节电模式。
    /// 若进程在开启期间崩溃或被强制终止，下次启动据此对账以决定是否自动恢复用户原阈值。
    /// </summary>
    public bool PowerSaverEnabledByShima { get; set; }

    /// <summary>
    /// Shima 通过 DC 阈值路径开启节电时实际写入系统的阈值（正常为 100），
    /// 供下次启动对账核对系统当前值是否仍为 Shima 所写。未开启时为 null。
    /// </summary>
    public uint? PowerSaverAppliedThreshold { get; set; }
    public Guid? PowerSaverSchemeId { get; set; }

    private readonly Lock _gate = new();

    /// <summary>串行化"序列化 + 写盘"：后序列化的一定后落盘，磁盘上永远是最新状态。</summary>
    private readonly Lock _writeGate = new();

    // ===== 防抖保存 =====
    private const int SaveDebounceMs = 400;
    private readonly Lock _saveTimerGate = new();
    private Timer? _saveTimer;
    private int _saveDirty;
    [JsonIgnore] public string? LastSaveError { get; private set; }
    public event Action? SaveStatusChanged;

    private void SetSaveError(string? error)
    {
        if (LastSaveError == error) return;
        LastSaveError = error;
        try { SaveStatusChanged?.Invoke(); }
        catch (Exception ex) { Diag.Log($"[config] save indicator: {ex.GetType().Name}"); }
    }

    // Transaction failures must not be replayed as ordinary deferred writes.
    internal bool TryCommitEdit(Action edit)
    {
        lock (_writeGate)
        {
            var snapshot = CaptureUserSettingsSnapshot();
            edit();
            if (TrySaveToFile(ResolvePersistencePath(), normalize: true, out _))
            {
                SetSaveError(null);
                return true;
            }
            RestoreUserSettingsSnapshot(snapshot);
            return false;
        }
    }
    private bool _flushed;
    private bool _readOnlyLogged;

    public bool IsProviderEnabled(string id) => IsProviderEnabled(id, defaultEnabled: true);

    public bool IsProviderEnabled(string id, bool defaultEnabled)
    {
        if (string.IsNullOrEmpty(id)) return defaultEnabled;
        lock (_gate)
        {
            return Providers is null || !Providers.TryGetValue(id, out var on) ? defaultEnabled : on;
        }
    }

    public void SetProviderEnabled(string id, bool enabled)
    {
        lock (_gate)
        {
            Providers ??= [];
            Providers[id] = enabled;
        }
        Save();
    }

    // ===== 持久化 =====

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // 枚举存成字符串。存数字的话配置文件里是个 0/1/2，用户没法手改，
        // 而这个项目的配置本来就指望人直接编辑。
        // 读取是宽松的：新版本写入的未知枚举值只把那一项回落默认，不会让整份配置被判损坏
        Converters = { new LenientEnumConverterFactory() },
    };

    private static readonly JsonSerializerOptions ImportOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new LenientEnumConverterFactory() },
    };

    private static readonly JsonDocumentOptions ImportDocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly FrozenSet<string> KnownJsonPropertyNames = typeof(AppConfig)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(static p => p.GetCustomAttribute<JsonIgnoreAttribute>() is null or { Condition: JsonIgnoreCondition.Never })
        .Select(static p => p.Name)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> LocalSessionOnlyPropertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        nameof(HasSeenWelcome),
        nameof(LastUpdateCheckUtc),
        nameof(LastLaunchedVersion),
        nameof(PowerSaverRestoreThreshold),
        nameof(PowerSaverEnabledByShima),
        nameof(PowerSaverAppliedThreshold),
        nameof(PowerSaverSchemeId),
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ImportableJsonPropertyNames = KnownJsonPropertyNames
        .Where(static name => !LocalSessionOnlyPropertyNames.Contains(name))
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>导入 JSON 配置文件的最大字节数限制（1 MB），防止误选超大文件导致内存飙升。</summary>
    public const int MaxImportFileBytes = 1024 * 1024;

    private static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Shima");

    internal static string DefaultFilePath => Path.Combine(Directory, "config.json");

    /// <summary>
    /// 测试进程保护开关：开启后，任何尝试写入用户真实 <see cref="DefaultFilePath"/>
    /// （%APPDATA%\Shima\config.json）的保存调用都会在落盘前立即抛出
    /// <see cref="InvalidOperationException"/>，杜绝自检或探针覆盖真实用户配置。
    /// </summary>
    internal static bool BlockDefaultPathWritesForTests { get; set; }

    /// <summary>
    /// 单实例持久化路径覆写（仅测试用）。非空时 <see cref="Save"/> / <see cref="RequestSave"/>
    /// / <see cref="Flush"/> 均写往该隔离文件而非 <see cref="DefaultFilePath"/>。
    /// </summary>
    [JsonIgnore]
    internal string? PersistencePathOverride { get; set; }

    private static string FilePath => DefaultFilePath;

    private string ResolvePersistencePath()
        => string.IsNullOrWhiteSpace(PersistencePathOverride) ? FilePath : PersistencePathOverride;

    public static AppConfig Load()
    {
        var cfg = LoadFromFile(FilePath);
        Loc.SetLanguage(cfg.Language, notify: false);
        return cfg;
    }

    private const int LoadIoAttempts = 3;
    private const int LoadIoRetryDelayMs = 50;

    internal static AppConfig LoadFromFile(string path)
    {
        if (!File.Exists(path))
            return CreateDefault(readOnly: false);

        // 杀毒软件 / OneDrive 同步可能短暂锁住文件：重试几次。
        // 仍然读不到时**不能**当成损坏 —— 回落默认值并标记只读，否则下一次 Save 会把真实配置覆盖掉
        string? json = null;
        for (var attempt = 1; attempt <= LoadIoAttempts; attempt++)
        {
            try
            {
                json = File.ReadAllText(path);
                break;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // 检查与读取之间文件被删掉了：等同于首次启动
                return CreateDefault(readOnly: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Diag.Log($"[config] 读取 config.json 失败（第 {attempt}/{LoadIoAttempts} 次）: {ex.GetType().Name}: {ex.Message}");
                if (attempt < LoadIoAttempts) Thread.Sleep(LoadIoRetryDelayMs);
            }
        }

        if (json is null)
        {
            Diag.Log("[config] config.json 持续无法读取，本次会话使用默认值且不写回（只读）");
            return CreateDefault(readOnly: true);
        }

        try
        {
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, Options) ?? new AppConfig();
            cfg.Normalize();
            return cfg;
        }
        catch (JsonException ex)
        {
            // 只有 JSON 本身坏了才算损坏：备份后回落默认值，允许写回
            Diag.Log($"[config] config.json 解析失败，已备份为 .corrupt 并回落默认: {ex.Message}");
            _ = AtomicFile.BackupCorrupt(path);
            return CreateDefault(readOnly: false);
        }
        catch (Exception ex)
        {
            // 意料之外的异常不能断定文件损坏：保守起见只读，绝不覆盖
            Diag.Log($"[config] 加载 config.json 异常，本次会话只读: {ex}");
            return CreateDefault(readOnly: true);
        }
    }

    private static AppConfig CreateDefault(bool readOnly)
    {
        var cfg = new AppConfig { IsReadOnly = readOnly };
        cfg.Normalize();
        return cfg;
    }

    /// <summary>立即同步保存。用于一次性的关键路径（开关、重置等）；高频改动请用 <see cref="RequestSave"/>。</summary>
    public void Save()
    {
        // 测试模式下非只读默认路径写入仍需显式拦截，保持护栏语义；实际落盘统一走 TrySave
        if (!IsReadOnly)
            EnsureNotWritingBlockedDefaultPath(ResolvePersistencePath());

        _ = TrySave(out _);
    }

    /// <summary>
    /// 尝试立即同步保存配置到磁盘。任何 I/O 失败、只读会话或测试护栏拦截均会记入诊断日志并返回 false，
    /// 由调用方决定是否回滚内存或向用户反馈（不再静默吞错）。
    /// </summary>
    public bool TrySave(out string? error)
    {
        var path = ResolvePersistencePath();
        // 先消费挂起的防抖脏标记；若本次写盘因瞬态 I/O 失败且非只读/非测试拦截，恢复脏标记以便 Flush 重试
        Interlocked.Exchange(ref _saveDirty, 0);
        if (TrySaveToFile(path, normalize: true, out error))
        {
            SetSaveError(null);
            return true;
        }
        SetSaveError(error);
        if (!IsReadOnly && !IsBlockedDefaultPath(path))
            Interlocked.CompareExchange(ref _saveDirty, 1, 0);
        return false;
    }

    /// <summary>
    /// 请求一次防抖保存：约 400ms 内没有新的改动才在线程池上真正落盘。
    /// 给滑块拖动这类高频改动用，避免每一帧都在 UI 线程上写盘。
    /// </summary>
    public void RequestSave()
    {
        if (IsReadOnly)
        {
            LogReadOnlySkip();
            SetSaveError(Loc.Settings.ConfigReadOnlySaveFailed);
            return;
        }

        EnsureNotWritingBlockedDefaultPath(ResolvePersistencePath());

        lock (_saveTimerGate)
        {
            if (_flushed)
            {
                // 已经进入退出流程：不再挂定时器，直接同步写，保证不会在单实例锁释放后才落盘
                Save();
                return;
            }

            Volatile.Write(ref _saveDirty, 1);
            _saveTimer ??= new Timer(_ => OnSaveTimer(), null, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(SaveDebounceMs, Timeout.Infinite);
        }
    }

    internal bool IsFlushedForShutdownForTest
    {
        get
        {
            lock (_saveTimerGate) return _flushed;
        }
    }

    /// <summary>
    /// 窗口关闭等运行期收口调用：立即将已挂起的防抖改动同步落盘，
    /// 但保留防抖定时器与后续 <see cref="RequestSave"/> 的防抖能力。
    /// </summary>
    public void FlushPending()
    {
        lock (_saveTimerGate)
        {
            _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        if (Interlocked.Exchange(ref _saveDirty, 0) != 0)
            SaveToFile(ResolvePersistencePath());
    }

    /// <summary>进程退出时调用：永久停用防抖定时器，若有未落盘的改动立即同步写入。</summary>
    public void FlushForShutdown()
    {
        lock (_saveTimerGate)
        {
            _flushed = true;
            _saveTimer?.Dispose();
            _saveTimer = null;
        }

        if (Interlocked.Exchange(ref _saveDirty, 0) != 0)
            SaveToFile(ResolvePersistencePath());
    }

    /// <summary>兼容旧调用方：等同于 <see cref="FlushForShutdown"/>。</summary>
    public void Flush() => FlushForShutdown();

    private void OnSaveTimer()
    {
        if (Interlocked.Exchange(ref _saveDirty, 0) == 0) return;

        var path = ResolvePersistencePath();
        // 后台线程不做 Normalize：它会改写字段，可能和 UI 线程正在进行的多字段赋值交错
        // （比如经纬度刚写了一半就被判成"不成对"清空）。加载时总会再规范化一次
        var saved = TrySaveToFile(path, normalize: false, out var error);
        SetSaveError(error);
        if (!saved && !IsReadOnly
            && !IsBlockedDefaultPath(path))
        {
            Interlocked.CompareExchange(ref _saveDirty, 1, 0);
        }
    }

    internal void SaveToFile(string path)
    {
        if (!IsReadOnly)
            EnsureNotWritingBlockedDefaultPath(path);

        _ = TrySaveToFile(path, normalize: true, out _);
    }

    private bool TrySaveToFile(string path, bool normalize, out string? error)
    {
        error = null;
        if (IsReadOnly)
        {
            LogReadOnlySkip();
            error = Loc.Settings.ConfigReadOnlySaveFailed;
            return false;
        }

        try
        {
            EnsureNotWritingBlockedDefaultPath(path);

            lock (_writeGate)
            {
                string json;
                lock (_gate)
                {
                    if (normalize) Normalize();
                    json = JsonSerializer.Serialize(this, Options);
                }

                // 写盘（WriteThrough）放在 _gate 外：UI 线程查询开关时不必等磁盘
                AtomicFile.WriteText(path, json);
            }

            return true;
        }
        catch (Exception ex)
        {
            // 磁盘满 / 权限不足 / 测试护栏拦截 —— 记录日志并向上返回失败
            error = ex.Message;
            Diag.Log($"[config] 保存 config.json 失败: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool IsBlockedDefaultPath(string path)
    {
        if (!BlockDefaultPathWritesForTests) return false;

        string normalizedTarget;
        string normalizedDefault;
        try
        {
            normalizedTarget = Path.GetFullPath(path);
            normalizedDefault = Path.GetFullPath(DefaultFilePath);
        }
        catch
        {
            normalizedTarget = path;
            normalizedDefault = DefaultFilePath;
        }

        return string.Equals(normalizedTarget, normalizedDefault, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureNotWritingBlockedDefaultPath(string path)
    {
        if (IsBlockedDefaultPath(path))
        {
            throw new InvalidOperationException(
                $"Blocked write to real user config '{DefaultFilePath}' in test mode. " +
                "Set AppConfig.PersistencePathOverride to an isolated temp path or set IsReadOnly = true.");
        }
    }

    private void LogReadOnlySkip()
    {
        if (_readOnlyLogged) return;
        _readOnlyLogged = true;
        Diag.Log("[config] 配置处于只读会话，跳过保存");
    }

    internal void Normalize()
    {
        Providers ??= [];
        AgyAccountAliases = SanitizeAliases(AgyAccountAliases);
        HiddenAgyAccountKeys = SanitizeAccountKeyList(HiddenAgyAccountKeys);
        if (!IsValidSalt(AgyAccountKeySalt))
            AgyAccountKeySalt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        LyricOffsetMs = Math.Clamp(LyricOffsetMs, -1000, 1000);
        LyricOffsetHeadphoneMs = Math.Clamp(LyricOffsetHeadphoneMs, -1000, 1000);
        TrackLyricOffsetsMs = SanitizeTrackLyricOffsets(TrackLyricOffsetsMs);
        if (LyricOffsetCalibrationVersion < CurrentLyricOffsetCalibrationVersion)
            LyricOffsetCalibrationVersion = CurrentLyricOffsetCalibrationVersion;

        if (!Enum.IsDefined(ClipboardRetention))
            ClipboardRetention = ClipboardRetentionMode.FiveHours;
        if (!Enum.IsDefined(FilesRetention))
            FilesRetention = FilesRetentionMode.FiveHours;
        ClipboardCustomRetentionMinutes = ClampCustomRetentionMinutes(ClipboardCustomRetentionMinutes);
        FilesCustomRetentionMinutes = ClampCustomRetentionMinutes(FilesCustomRetentionMinutes);

        var latValid = Latitude is { } lat && double.IsFinite(lat) && lat is >= -90 and <= 90;
        var lonValid = Longitude is { } lon && double.IsFinite(lon) && lon is >= -180 and <= 180;
        if (!latValid || !lonValid)
        {
            Latitude = null;
            Longitude = null;
        }

        WeatherRegion = NormalizeString(WeatherRegion);
        foreach (var kind in Enum.GetValues<HotkeyKind>()) SetHotkey(kind, GetHotkey(kind));
        SkippedVersion = NormalizeString(SkippedVersion);
        LastLaunchedVersion = NormalizeString(LastLaunchedVersion);
        if (PowerSaverRestoreThreshold is >= 100) PowerSaverRestoreThreshold = null;
        if (!PowerSaverEnabledByShima)
        {
            PowerSaverAppliedThreshold = null;
            PowerSaverSchemeId = null;
        }
        else if (PowerSaverAppliedThreshold is not null && PowerSaverAppliedThreshold != 100)
        {
            PowerSaverAppliedThreshold = null;
        }

        if (!Enum.IsDefined(LyricTranslation))
        {
            LyricTranslation = LyricTranslationMode.Both;
        }

        if (!Enum.IsDefined(Language))
        {
            Language = UiLanguage.En;
        }

        if (!Enum.IsDefined(_surfaceTheme))
        {
            _surfaceTheme = SurfaceThemeMode.Auto;
        }

        if (!Enum.IsDefined(MonitorTarget))
        {
            MonitorTarget = MonitorTargetMode.Primary;
        }

        TargetMonitorDeviceName = NormalizeString(TargetMonitorDeviceName);

        if (!Enum.IsDefined(IslandScale))
        {
            IslandScale = IslandScalePreset.Standard;
        }

        if (!Enum.IsDefined(FullscreenBehavior))
        {
            FullscreenBehavior = FullscreenBehavior.AutoHide;
        }

        _toolbarOrder = SanitizeToolbarIdList(_toolbarOrder);
        _toolbarHiddenItems = SanitizeToolbarIdList(_toolbarHiddenItems);
    }

    /// <summary>按页面分组恢复默认设置（保留 HasSeenWelcome）。</summary>
    public void ResetSection(SettingsSection section)
    {
        switch (section)
        {
            case SettingsSection.General:
                Language = UiLanguage.En;
                SurfaceTheme = SurfaceThemeMode.Auto;
                DotMode = false;
                HoverAutoExpand = false;
                MonitorTarget = MonitorTargetMode.Primary;
                TargetMonitorDeviceName = null;
                IslandScale = IslandScalePreset.Standard;
                FullscreenBehavior = FullscreenBehavior.AutoHide;
                AutoCheckUpdates = true;
                SkippedVersion = null;
                break;

            case SettingsSection.Modules:
                MediaEnabled = true;
                AirPodsEnabled = true;
                ShelfEnabled = true;
                ClipboardRetention = ClipboardRetentionMode.FiveHours;
                FilesRetention = FilesRetentionMode.FiveHours;
                ClipboardCustomRetentionMinutes = DefaultCustomRetentionMinutes;
                FilesCustomRetentionMinutes = DefaultCustomRetentionMinutes;
                WeatherEnabled = false;
                lock (_gate)
                {
                    Providers ??= [];
                    Providers.Clear();
                    AgyAccountAliases.Clear();
                    RefreshAgyAliasSnapshot();
                    _hiddenAgyAccountKeys.Clear();
                    RefreshHiddenAgyKeySnapshot();
                    _toolbarOrder.Clear();
                    _toolbarHiddenItems = ["plugins"];
                }
                break;

            case SettingsSection.Music:
                PulseEnabled = true;
                IgnoreBrowserMedia = false;
                BackgroundMusicOrbEnabled = true;
                AirPodsEarDetection = true;
                LyricsEnabled = false;
                LyricsUseAmllTtml = true;
                LyricsUseLrclib = true;
                LyricTranslation = LyricTranslationMode.Both;
                LyricOffsetMs = 0;
                LyricOffsetHeadphoneMs = DefaultLyricOffsetHeadphoneMs;
                LyricOffsetCalibrationVersion = CurrentLyricOffsetCalibrationVersion;
                LyricAutoLatencyEnabled = true;
                lock (_gate)
                {
                    _trackLyricOffsetsMs.Clear();
                    RefreshTrackLyricOffsetSnapshot();
                }
                break;

            case SettingsSection.Weather:
                WeatherEnabled = false;
                Latitude = null;
                Longitude = null;
                WeatherRegion = null;
                break;

            case SettingsSection.Hotkeys:
                foreach (var kind in Enum.GetValues<HotkeyKind>()) SetHotkey(kind, null);
                break;
        }
    }

    /// <summary>恢复全部设置页为默认值（保留 HasSeenWelcome）。</summary>
    public void ResetAll()
    {
        ResetSection(SettingsSection.General);
        ResetSection(SettingsSection.Modules);
        ResetSection(SettingsSection.Music);
        ResetSection(SettingsSection.Weather);
        ResetSection(SettingsSection.Hotkeys);
    }

    // ===== AGY 账号别名（线程安全访问） =====

    /// <summary>后台线程安全：从不可变快照里查别名。</summary>
    public bool TryGetAgyAccountAlias(string? accountKey, [NotNullWhen(true)] out string? alias)
    {
        alias = null;
        if (string.IsNullOrEmpty(accountKey)) return false;
        return _agyAliasSnapshot.TryGetValue(accountKey, out alias);
    }

    /// <summary>
    /// 设置或清除（别名为空）某个账号键的短别名，并刷新快照。
    /// <paramref name="legacyAccountKey"/> 是同一账号的旧版无盐哈希键，一并移除以完成迁移。
    /// </summary>
    public void SetAgyAccountAlias(string accountKey, string? rawAlias, string? legacyAccountKey = null)
    {
        if (string.IsNullOrWhiteSpace(accountKey)) return;

        var clean = SanitizeAgyAlias(rawAlias);
        lock (_gate)
        {
            if (string.IsNullOrEmpty(clean))
                AgyAccountAliases.Remove(accountKey);
            else
                AgyAccountAliases[accountKey] = clean;

            if (!string.IsNullOrEmpty(legacyAccountKey)
                && !string.Equals(legacyAccountKey, accountKey, StringComparison.Ordinal))
            {
                AgyAccountAliases.Remove(legacyAccountKey);
            }

            RefreshAgyAliasSnapshot();
        }
    }

    /// <summary>把旧版无盐哈希键下的别名迁移到新的 HMAC 键下。返回是否发生了迁移。</summary>
    public bool MigrateAgyAccountAlias(string legacyAccountKey, string accountKey)
    {
        if (string.IsNullOrEmpty(legacyAccountKey) || string.IsNullOrEmpty(accountKey)
            || string.Equals(legacyAccountKey, accountKey, StringComparison.Ordinal))
        {
            return false;
        }

        lock (_gate)
        {
            if (!AgyAccountAliases.Remove(legacyAccountKey, out var alias)) return false;
            AgyAccountAliases.TryAdd(accountKey, alias);
            RefreshAgyAliasSnapshot();
            return true;
        }
    }

    /// <summary>账号键 HMAC 盐（已保证存在：Normalize 会补生成）。</summary>
    public byte[] GetAgyAccountKeySaltBytes()
    {
        lock (_gate)
        {
            if (!IsValidSalt(AgyAccountKeySalt))
                AgyAccountKeySalt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            return Convert.FromBase64String(AgyAccountKeySalt!);
        }
    }

    private static bool IsValidSalt(string? salt)
    {
        if (string.IsNullOrWhiteSpace(salt)) return false;
        Span<byte> buffer = stackalloc byte[64];
        return Convert.TryFromBase64String(salt, buffer, out var written) && written >= 16;
    }

    private void RefreshAgyAliasSnapshot()
        => _agyAliasSnapshot = _agyAccountAliases.ToFrozenDictionary(StringComparer.Ordinal);

    private void RefreshHiddenAgyKeySnapshot()
        => _hiddenAgyKeySnapshot = _hiddenAgyAccountKeys.ToFrozenSet(StringComparer.Ordinal);

    // ===== AGY 账号移出/恢复（线程安全访问，仅存不透明键） =====

    /// <summary>后台线程安全：判断该不透明账号键是否已被用户移出。</summary>
    public bool IsAgyAccountHidden(string? accountKey)
        => !string.IsNullOrEmpty(accountKey) && _hiddenAgyKeySnapshot.Contains(accountKey);

    /// <summary>移出一个 AGY 账号（同时清理其旧版无盐哈希键），并刷新只读快照。</summary>
    public bool HideAgyAccount(string accountKey, string? legacyAccountKey = null)
    {
        var clean = SanitizeAccountKey(accountKey);
        if (string.IsNullOrEmpty(clean)) return false;

        lock (_gate)
        {
            var changed = false;
            if (!string.IsNullOrEmpty(legacyAccountKey)
                && !string.Equals(legacyAccountKey, clean, StringComparison.Ordinal))
            {
                changed |= _hiddenAgyAccountKeys.Remove(legacyAccountKey);
            }

            if (!_hiddenAgyAccountKeys.Contains(clean, StringComparer.Ordinal))
            {
                _hiddenAgyAccountKeys.Add(clean);
                changed = true;
            }

            if (changed) RefreshHiddenAgyKeySnapshot();
            return changed;
        }
    }

    /// <summary>恢复单个被移出的 AGY 账号。</summary>
    public bool UnhideAgyAccount(string accountKey, string? legacyAccountKey = null)
    {
        if (string.IsNullOrWhiteSpace(accountKey)) return false;

        lock (_gate)
        {
            var removed = _hiddenAgyAccountKeys.Remove(accountKey.Trim());
            if (!string.IsNullOrEmpty(legacyAccountKey))
                removed |= _hiddenAgyAccountKeys.Remove(legacyAccountKey);
            if (removed) RefreshHiddenAgyKeySnapshot();
            return removed;
        }
    }

    /// <summary>恢复全部被移出的 AGY 账号，返回恢复个数。</summary>
    public int RestoreAllHiddenAgyAccounts()
    {
        lock (_gate)
        {
            var count = _hiddenAgyAccountKeys.Count;
            if (count == 0) return 0;
            _hiddenAgyAccountKeys.Clear();
            RefreshHiddenAgyKeySnapshot();
            return count;
        }
    }

    /// <summary>将旧版无盐隐藏账号键迁移到新的 HMAC 键下。</summary>
    public bool MigrateHiddenAgyAccountKey(string legacyAccountKey, string accountKey)
    {
        if (string.IsNullOrEmpty(legacyAccountKey) || string.IsNullOrEmpty(accountKey)
            || string.Equals(legacyAccountKey, accountKey, StringComparison.Ordinal))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_hiddenAgyAccountKeys.Remove(legacyAccountKey)) return false;
            if (!_hiddenAgyAccountKeys.Contains(accountKey, StringComparer.Ordinal))
                _hiddenAgyAccountKeys.Add(accountKey);
            RefreshHiddenAgyKeySnapshot();
            return true;
        }
    }

    private static string SanitizeAccountKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return string.Empty;
        var key = rawKey.Trim();
        if (key.Length > 64
            || key.Contains('@', StringComparison.Ordinal)
            || key.Contains('/', StringComparison.Ordinal)
            || key.Contains('\\', StringComparison.Ordinal))
        {
            return string.Empty;
        }
        return key;
    }

    private static List<string> SanitizeAccountKeyList(IEnumerable<string>? source)
    {
        var list = new List<string>();
        if (source is null) return list;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in source)
        {
            var clean = SanitizeAccountKey(raw);
            if (!string.IsNullOrEmpty(clean) && seen.Add(clean))
                list.Add(clean);
        }
        return list;
    }

    /// <summary>
    /// 清理 AGY 账号短别名：去除首尾空白、拒绝任何含 '@' 的输入、按字素簇截断至最多 6 个字符。
    /// </summary>
    public static string SanitizeAgyAlias(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        var trimmed = raw.Trim();
        if (trimmed.Contains('@', StringComparison.Ordinal))
            return string.Empty;

        var info = new StringInfo(trimmed);
        if (info.LengthInTextElements <= 6)
            return trimmed;

        return info.SubstringByTextElements(0, 6).TrimEnd();
    }

    private static Dictionary<string, string> SanitizeAliases(Dictionary<string, string>? source)
    {
        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        if (source is null || source.Count == 0) return clean;

        foreach (var (rawKey, rawValue) in source)
        {
            if (string.IsNullOrWhiteSpace(rawKey)) continue;
            var key = rawKey.Trim();
            if (key.Contains('@', StringComparison.Ordinal)) continue;

            var alias = SanitizeAgyAlias(rawValue);
            if (string.IsNullOrEmpty(alias)) continue;

            clean[key] = alias;
        }

        return clean;
    }

    // ===== 右键工具栏排序与显隐（线程安全访问） =====

    /// <summary>判断指定视图 ProviderId 是否被用户从右键工具栏隐藏。</summary>
    public bool IsToolbarItemHidden(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return false;
        lock (_gate)
        {
            return _toolbarHiddenItems.Contains(providerId.Trim(), StringComparer.Ordinal);
        }
    }

    /// <summary>设置指定视图在右键工具栏中是否可见。返回是否发生了变化。</summary>
    public bool SetToolbarItemVisible(string providerId, bool visible)
    {
        var clean = SanitizeToolbarId(providerId);
        if (string.IsNullOrEmpty(clean)) return false;

        lock (_gate)
        {
            if (visible)
                return _toolbarHiddenItems.Remove(clean);

            if (_toolbarHiddenItems.Contains(clean, StringComparer.Ordinal))
                return false;

            _toolbarHiddenItems.Add(clean);
            return true;
        }
    }

    /// <summary>更新右键工具栏图标的自定义排序。</summary>
    public void SetToolbarOrder(IEnumerable<string>? orderedIds)
    {
        var clean = SanitizeToolbarIdList(orderedIds);
        lock (_gate)
        {
            _toolbarOrder = clean;
        }
    }

    /// <summary>恢复右键工具栏默认顺序与显隐状态，插件入口默认隐藏。</summary>
    public void ResetToolbarPreferences()
    {
        lock (_gate)
        {
            _toolbarOrder.Clear();
            _toolbarHiddenItems = ["plugins"];
        }
    }

    /// <summary>
    /// 将用户自定义的排序与显隐偏好应用到一组候选视图 ID。
    /// <paramref name="includeHidden"/> 为 false 时会过滤掉隐藏项（供右键工具栏渲染使用）；
    /// 为 true 时仅按用户顺序重排（供设置页管理列表使用）。
    /// </summary>
    public IReadOnlyList<string> ApplyToolbarPreferences(IReadOnlyList<string> availableIds, bool includeHidden = false)
    {
        if (availableIds is null || availableIds.Count == 0) return [];

        string[] orderSnapshot;
        HashSet<string>? hiddenSet;
        lock (_gate)
        {
            orderSnapshot = _toolbarOrder.Count == 0 ? [] : [.. _toolbarOrder];
            hiddenSet = !includeHidden && _toolbarHiddenItems.Count > 0
                ? new HashSet<string>(_toolbarHiddenItems, StringComparer.Ordinal)
                : null;
        }

        var availableSet = new HashSet<string>(availableIds, StringComparer.Ordinal);
        var added = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(availableIds.Count);

        foreach (var id in orderSnapshot)
        {
            if (availableSet.Contains(id)
                && (hiddenSet is null || !hiddenSet.Contains(id))
                && added.Add(id))
            {
                result.Add(id);
            }
        }

        foreach (var id in availableIds)
        {
            if ((hiddenSet is null || !hiddenSet.Contains(id))
                && added.Add(id))
            {
                result.Add(id);
            }
        }

        return result;
    }

    // ===== 安全配置导出 / 导入（遵循只读与测试写盘防线） =====

    /// <summary>导出当前用户配置的规范化 JSON 字符串（不改动当前实例，不含瞬态运行字段）。</summary>
    public string ExportToJson()
    {
        lock (_gate)
        {
            var snapshot = CreateExportSnapshotLocked();
            snapshot.Normalize();
            return JsonSerializer.Serialize(snapshot, Options);
        }
    }

    /// <summary>
    /// 将当前配置原子导出到指定 JSON 文件。
    /// 始终遵循 <see cref="BlockDefaultPathWritesForTests"/>：测试模式下禁止覆盖真实用户默认路径。
    /// </summary>
    public bool TryExportToFile(string destinationPath, out string? error)
        => TryExportToFile(destinationPath, shareable: false, out error);

    public bool TryExportShareableToFile(string destinationPath, out string? error)
        => TryExportToFile(destinationPath, shareable: true, out error);

    private bool TryExportToFile(string destinationPath, bool shareable, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            error = Loc.Pick("Destination path is empty.", "导出路径为空。");
            return false;
        }

        var trimmedPath = destinationPath.Trim();
        EnsureNotWritingBlockedDefaultPath(trimmedPath);

        try
        {
            var json = ExportToJson();
            if (shareable)
            {
                var settings = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
                foreach (var key in LocalSessionOnlyPropertyNames) settings.Remove(key);
                foreach (var key in new[] { nameof(Latitude), nameof(Longitude), nameof(WeatherRegion),
                    nameof(TargetMonitorDeviceName), nameof(MonitorTarget), nameof(AgyAccountAliases),
                    nameof(HiddenAgyAccountKeys), nameof(AgyAccountKeySalt), nameof(Providers),
                    nameof(TrackLyricOffsetsMs) })
                    settings.Remove(key);
                foreach (var key in new[] { nameof(ToolbarOrder), nameof(ToolbarHiddenItems) })
                {
                    if (settings[key] is not System.Text.Json.Nodes.JsonArray ids) continue;
                    for (var index = ids.Count - 1; index >= 0; index--)
                        if (ids[index]?.GetValue<string>() is not { } id || !DefaultToolbarOrder.Contains(id))
                            ids.RemoveAt(index);
                }
                json = settings.ToJsonString(Options);
            }
            AtomicFile.WriteText(trimmedPath, json);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Diag.Log($"[config] 导出配置失败: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 校验并从 JSON 字符串安全导入配置到当前实例（不会主动写盘；调用方随后调用 <see cref="Save"/> 时
    /// 自动受 <see cref="IsReadOnly"/>、<see cref="PersistencePathOverride"/> 与 <see cref="BlockDefaultPathWritesForTests"/> 保护）。
    /// 保留本机会话状态（HasSeenWelcome / LastUpdateCheckUtc / LastLaunchedVersion / PowerSaverRestoreThreshold / PowerSaverEnabledByShima / PowerSaverAppliedThreshold / IsReadOnly / PersistencePathOverride）。
    /// </summary>
    public bool TryImportFromJson(string? json, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = Loc.Pick("Configuration JSON is empty.", "配置文件内容为空。");
            return false;
        }

        if (Encoding.UTF8.GetByteCount(json) > MaxImportFileBytes)
        {
            error = Loc.Pick("Configuration file exceeds the 1 MB safety limit.", "配置文件超过 1 MB 安全上限。");
            return false;
        }

        var hasSaltInJson = false;
        var presentProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json, ImportDocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = Loc.Pick("Configuration root must be a JSON object.", "配置根节点必须是 JSON 对象。");
                return false;
            }

            var totalProps = 0;
            var recognizedProps = 0;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                totalProps++;
                presentProps.Add(prop.Name);
                if (ImportableJsonPropertyNames.Contains(prop.Name))
                    recognizedProps++;
                if (string.Equals(prop.Name, nameof(AgyAccountKeySalt), StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.String)
                {
                    hasSaltInJson = true;
                }
            }

            if (totalProps == 0)
            {
                error = Loc.Settings.ImportConfigEmptyObject;
                return false;
            }

            if (recognizedProps == 0)
            {
                error = Loc.Pick("This JSON file does not contain any Shima settings.", "该 JSON 文件不包含任何可识别的 Shima 配置项。");
                return false;
            }
        }
        catch (JsonException ex)
        {
            error = Loc.Pick($"Invalid JSON syntax: {ex.Message}", $"JSON 语法错误：{ex.Message}");
            return false;
        }

        AppConfig? imported;
        try
        {
            imported = JsonSerializer.Deserialize<AppConfig>(json, ImportOptions);
        }
        catch (JsonException ex)
        {
            error = Loc.Pick($"Invalid configuration values: {ex.Message}", $"配置字段格式错误：{ex.Message}");
            return false;
        }

        if (imported is null)
        {
            error = Loc.Pick("Configuration JSON could not be parsed.", "无法解析配置文件。");
            return false;
        }

        lock (_gate)
        {
            // 仅覆盖 JSON 中显式出现的已识别字段，避免局部配置导入把缺席字段重置为默认值；
            // 规范化放在合并之后执行，避免单独更新 Latitude/Longitude 时被未合并的半对坐标误清。
            CopyUserSettingsFromLocked(imported, adoptSalt: hasSaltInJson, onlyProperties: presentProps, preserveNullSalt: false);
            Normalize();
        }

        return true;
    }

    /// <summary>校验并从指定 JSON 文件安全导入配置到当前实例。</summary>
    public bool TryImportFromFile(string sourcePath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            error = Loc.Pick("Source path is empty.", "导入路径为空。");
            return false;
        }

        var trimmedPath = sourcePath.Trim();
        try
        {
            var info = new FileInfo(trimmedPath);
            if (!info.Exists)
            {
                error = Loc.Pick("Configuration file was not found.", "找不到指定的配置文件。");
                return false;
            }

            if (info.Length > MaxImportFileBytes)
            {
                error = Loc.Pick("Configuration file exceeds the 1 MB safety limit.", "配置文件超过 1 MB 安全上限。");
                return false;
            }

            var json = File.ReadAllText(trimmedPath, Encoding.UTF8);
            return TryImportFromJson(json, out error);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Diag.Log($"[config] 导入配置失败: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private AppConfig CreateExportSnapshotLocked()
    {
        var snapshot = new AppConfig
        {
            Providers = Providers is null ? [] : new Dictionary<string, bool>(Providers, StringComparer.Ordinal),
            Language = Language,
            MediaEnabled = MediaEnabled,
            AirPodsEnabled = AirPodsEnabled,
            ShelfEnabled = ShelfEnabled,
            ClipboardRetention = ClipboardRetention,
            FilesRetention = FilesRetention,
            ClipboardCustomRetentionMinutes = ClipboardCustomRetentionMinutes,
            FilesCustomRetentionMinutes = FilesCustomRetentionMinutes,
            PulseEnabled = PulseEnabled,
            IgnoreBrowserMedia = IgnoreBrowserMedia,
            BackgroundMusicOrbEnabled = BackgroundMusicOrbEnabled,
            AirPodsEarDetection = AirPodsEarDetection,
            LyricsEnabled = LyricsEnabled,
            LyricsUseAmllTtml = LyricsUseAmllTtml,
            LyricsUseLrclib = LyricsUseLrclib,
            WeatherEnabled = WeatherEnabled,
            Latitude = Latitude,
            Longitude = Longitude,
            WeatherRegion = WeatherRegion,
            LyricTranslation = LyricTranslation,
            LyricOffsetMs = LyricOffsetMs,
            LyricOffsetHeadphoneMs = LyricOffsetHeadphoneMs,
            TrackLyricOffsetsMs = new Dictionary<string, int>(_trackLyricOffsetsMs, StringComparer.Ordinal),
            LyricOffsetCalibrationVersion = CurrentLyricOffsetCalibrationVersion,
            LyricAutoLatencyEnabled = LyricAutoLatencyEnabled,
            DotMode = DotMode,
            HoverAutoExpand = HoverAutoExpand,
            MonitorTarget = MonitorTarget,
            TargetMonitorDeviceName = TargetMonitorDeviceName,
            IslandScale = IslandScale,
            FullscreenBehavior = FullscreenBehavior,
            ToolbarOrder = [.. _toolbarOrder],
            ToolbarHiddenItems = [.. _toolbarHiddenItems],
            SurfaceTheme = _surfaceTheme,
            AutoCheckUpdates = AutoCheckUpdates,
            SkippedVersion = SkippedVersion,
            AgyAccountAliases = new Dictionary<string, string>(_agyAccountAliases, StringComparer.Ordinal),
            HiddenAgyAccountKeys = [.. _hiddenAgyAccountKeys],
            AgyAccountKeySalt = AgyAccountKeySalt,
        };
        foreach (var kind in Enum.GetValues<HotkeyKind>()) snapshot.SetHotkey(kind, GetHotkey(kind));
        return snapshot;
    }

    /// <summary>捕获当前用户设置快照（含盐值，不含本机会话瞬态字段），用于写盘失败时原子回滚。</summary>
    internal AppConfig CaptureUserSettingsSnapshot()
    {
        lock (_gate)
        {
            return CreateExportSnapshotLocked();
        }
    }

    /// <summary>从先前的快照恢复所有用户设置（用于导入后写盘失败时的内存回滚）。</summary>
    internal void RestoreUserSettingsSnapshot(AppConfig snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            CopyUserSettingsFromLocked(snapshot, adoptSalt: true, onlyProperties: null, preserveNullSalt: true);
        }
    }

    private void CopyUserSettingsFromLocked(
        AppConfig source,
        bool adoptSalt,
        IReadOnlySet<string>? onlyProperties = null,
        bool preserveNullSalt = false)
    {
        bool ShouldCopy(string name) => onlyProperties is null || onlyProperties.Contains(name);

        if (ShouldCopy(nameof(Providers)))
            Providers = new Dictionary<string, bool>(source.Providers ?? [], StringComparer.Ordinal);
        if (ShouldCopy(nameof(Language))) Language = source.Language;
        if (ShouldCopy(nameof(MediaEnabled))) MediaEnabled = source.MediaEnabled;
        if (ShouldCopy(nameof(AirPodsEnabled))) AirPodsEnabled = source.AirPodsEnabled;
        if (ShouldCopy(nameof(ShelfEnabled))) ShelfEnabled = source.ShelfEnabled;
        if (ShouldCopy(nameof(ClipboardRetention))) ClipboardRetention = source.ClipboardRetention;
        if (ShouldCopy(nameof(FilesRetention))) FilesRetention = source.FilesRetention;
        if (ShouldCopy(nameof(ClipboardCustomRetentionMinutes))) ClipboardCustomRetentionMinutes = source.ClipboardCustomRetentionMinutes;
        if (ShouldCopy(nameof(FilesCustomRetentionMinutes))) FilesCustomRetentionMinutes = source.FilesCustomRetentionMinutes;
        if (ShouldCopy(nameof(PulseEnabled))) PulseEnabled = source.PulseEnabled;
        if (ShouldCopy(nameof(IgnoreBrowserMedia))) IgnoreBrowserMedia = source.IgnoreBrowserMedia;
        if (ShouldCopy(nameof(BackgroundMusicOrbEnabled))) BackgroundMusicOrbEnabled = source.BackgroundMusicOrbEnabled;
        if (ShouldCopy(nameof(AirPodsEarDetection))) AirPodsEarDetection = source.AirPodsEarDetection;
        if (ShouldCopy(nameof(LyricsEnabled))) LyricsEnabled = source.LyricsEnabled;
        if (ShouldCopy(nameof(LyricsUseAmllTtml))) LyricsUseAmllTtml = source.LyricsUseAmllTtml;
        if (ShouldCopy(nameof(LyricsUseLrclib))) LyricsUseLrclib = source.LyricsUseLrclib;
        if (ShouldCopy(nameof(WeatherEnabled))) WeatherEnabled = source.WeatherEnabled;
        if (ShouldCopy(nameof(Latitude))) Latitude = source.Latitude;
        if (ShouldCopy(nameof(Longitude))) Longitude = source.Longitude;
        if (ShouldCopy(nameof(WeatherRegion))) WeatherRegion = source.WeatherRegion;
        if (ShouldCopy(nameof(LyricTranslation))) LyricTranslation = source.LyricTranslation;
        if (ShouldCopy(nameof(LyricOffsetMs))) LyricOffsetMs = source.LyricOffsetMs;
        if (ShouldCopy(nameof(LyricOffsetHeadphoneMs))) LyricOffsetHeadphoneMs = source.LyricOffsetHeadphoneMs;
        if (ShouldCopy(nameof(TrackLyricOffsetsMs)))
        {
            _trackLyricOffsetsMs = SanitizeTrackLyricOffsets(source._trackLyricOffsetsMs);
            RefreshTrackLyricOffsetSnapshot();
        }
        if (ShouldCopy(nameof(LyricOffsetCalibrationVersion)))
            LyricOffsetCalibrationVersion = Math.Max(source.LyricOffsetCalibrationVersion, CurrentLyricOffsetCalibrationVersion);
        if (ShouldCopy(nameof(LyricAutoLatencyEnabled))) LyricAutoLatencyEnabled = source.LyricAutoLatencyEnabled;
        if (ShouldCopy(nameof(DotMode))) DotMode = source.DotMode;
        if (ShouldCopy(nameof(HoverAutoExpand))) HoverAutoExpand = source.HoverAutoExpand;
        if (ShouldCopy(nameof(MonitorTarget))) MonitorTarget = source.MonitorTarget;
        if (ShouldCopy(nameof(TargetMonitorDeviceName))) TargetMonitorDeviceName = source.TargetMonitorDeviceName;
        if (ShouldCopy(nameof(IslandScale))) IslandScale = source.IslandScale;
        if (ShouldCopy(nameof(FullscreenBehavior))) FullscreenBehavior = source.FullscreenBehavior;
        if (ShouldCopy(nameof(ToolbarOrder))) _toolbarOrder = [.. source._toolbarOrder];
        if (ShouldCopy(nameof(ToolbarHiddenItems))) _toolbarHiddenItems = [.. source._toolbarHiddenItems];
        if (ShouldCopy(nameof(SurfaceTheme)) || ShouldCopy(nameof(AdaptiveLightSurface)))
            _surfaceTheme = source._surfaceTheme;
        if (ShouldCopy(nameof(AutoCheckUpdates))) AutoCheckUpdates = source.AutoCheckUpdates;
        if (ShouldCopy(nameof(SkippedVersion))) SkippedVersion = source.SkippedVersion;
        if (ShouldCopy(nameof(AgyAccountAliases)))
        {
            _agyAccountAliases = new Dictionary<string, string>(source._agyAccountAliases, StringComparer.Ordinal);
            RefreshAgyAliasSnapshot();
        }
        if (ShouldCopy(nameof(HiddenAgyAccountKeys)))
        {
            _hiddenAgyAccountKeys = [.. source._hiddenAgyAccountKeys];
            RefreshHiddenAgyKeySnapshot();
        }

        if (preserveNullSalt)
        {
            AgyAccountKeySalt = source.AgyAccountKeySalt;
        }
        else if (adoptSalt && IsValidSalt(source.AgyAccountKeySalt))
        {
            AgyAccountKeySalt = source.AgyAccountKeySalt;
        }
        else if (!IsValidSalt(AgyAccountKeySalt))
        {
            AgyAccountKeySalt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        }

        if (ShouldCopy(nameof(ExpandHotkey))) ExpandHotkey = source.ExpandHotkey;
        if (ShouldCopy(nameof(DotHotkey))) DotHotkey = source.DotHotkey;
        if (ShouldCopy(nameof(ClipboardHotkey))) ClipboardHotkey = source.ClipboardHotkey;
        if (ShouldCopy(nameof(FilesHotkey))) FilesHotkey = source.FilesHotkey;
        if (ShouldCopy(nameof(PluginsHotkey))) PluginsHotkey = source.PluginsHotkey;
        if (ShouldCopy(nameof(SettingsHotkey))) SettingsHotkey = source.SettingsHotkey;
        if (ShouldCopy(nameof(HideHotkey))) HideHotkey = source.HideHotkey;
    }

    private static string SanitizeToolbarId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId)) return string.Empty;
        var id = rawId.Trim();
        if (id.Length > 64) return string.Empty;
        foreach (var ch in id)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)) return string.Empty;
        }
        return id;
    }

    private static List<string> SanitizeToolbarIdList(IEnumerable<string>? source)
    {
        var list = new List<string>();
        if (source is null) return list;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in source)
        {
            var clean = SanitizeToolbarId(raw);
            if (!string.IsNullOrEmpty(clean) && seen.Add(clean))
                list.Add(clean);
        }
        return list;
    }

    private static string? NormalizeString(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// 宽松的字符串枚举转换器：写出成员名；读取时认不出的值（新版本新增的枚举成员、手改写错）
/// 回落到该枚举的默认值（第一个成员），而不是抛异常让整份配置被判为损坏。
/// </summary>
internal sealed class LenientEnumConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

    public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options)
        => (JsonConverter?)Activator.CreateInstance(typeof(LenientEnumConverter<>).MakeGenericType(typeToConvert));

    private sealed class LenientEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    {
                        var text = reader.GetString();
                        if (!string.IsNullOrWhiteSpace(text)
                            && Enum.TryParse<T>(text.Trim(), ignoreCase: true, out var parsed)
                            && Enum.IsDefined(parsed))
                        {
                            return parsed;
                        }
                        return default;
                    }

                case JsonTokenType.Number:
                    {
                        if (reader.TryGetInt64(out var number))
                        {
                            var value = (T)Enum.ToObject(typeof(T), number);
                            if (Enum.IsDefined(value)) return value;
                        }
                        return default;
                    }

                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    reader.Skip();
                    return default;

                default:
                    return default;
            }
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }
}
