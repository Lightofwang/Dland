using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Microsoft.Win32;
using Windows.Media.Control;
using Windows.Storage.Streams;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Shima.Providers;

/// <summary>后台切歌通知载体，供非歌曲页时在右侧 Split 气泡短暂弹出新歌歌名与封面。</summary>
public sealed record MediaTrackBannerInfo(
    string Title,
    string Artist,
    ImageSource? Artwork,
    Color? AccentColor);

/// <summary>当前媒体时间轴快照，供岛体进度条渲染实时时间戳（如 01:24 / 03:48）与点击/拖拽定位。</summary>
public readonly record struct MediaTimelineSnapshot(
    TimeSpan Position,
    TimeSpan Duration,
    bool CanSeek,
    bool IsPlaying);

/// <summary>
/// 通过 WinRT 全局媒体传输控件（GSMTC）读取系统当前播放的任何媒体 ——
/// Spotify、网易云、QQ 音乐、浏览器视频都会上报到这里，不需要针对播放器做适配。
/// </summary>
public sealed partial class MediaSessionProvider : IIslandProvider
{
    private const string ProviderId = "media";

    /// <summary>
    /// 追查缩略图的间隔（毫秒，逐次递增）。累计约 15 秒。
    ///
    /// 前几档对付"换歌时播放器晚几百毫秒才换图"；后两档是给
    /// **图还在下载**的情形留的 —— 流媒体播放器首次播一首歌时，
    /// 封面可能要好几秒才落地。每一档只是一次属性读取，成功或换歌立刻取消，
    /// 所以尾巴拉长几乎不花什么。
    /// </summary>
    private static readonly int[] ChaseDelaysMs = [180, 400, 800, 1500, 2600, 4000, 6000];

    private const ulong MaxThumbnailBytes = 16 * 1024 * 1024;

    /// <summary>
    /// 持有 <see cref="_refreshGate"/> 期间每个 WinRT 调用的超时上限。
    /// 卡死的播放器/浏览器会话会让 IAsyncOperation 永不完成，闸门随之永不释放，
    /// 之后所有刷新只会置 pending 标志 —— 超时后放弃本轮刷新，保证闸门总能释放。
    /// </summary>
    private static readonly TimeSpan WinRtCallTimeout = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    /// <summary>
    /// 会话复选的互斥闸。CurrentSessionChanged 与 SessionsChanged 常常紧挨着响，
    /// 两次并发的接管会互相踩掉对方的事件订阅（一个 Detach 撤掉另一个刚订上的）。
    /// 用 WaitAsync(0) + pending 标志合并并发请求，既不排队阻塞也不丢更新。
    /// </summary>
    private readonly SemaphoreSlim _pickGate = new(1, 1);
    private readonly System.Threading.Timer _tickTimer;
    private readonly object _stateLock = new();

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    private int _repickPending;
    private int _refreshPending;

    /// <summary>
    /// 快照发布重入门闩（0 = 空闲，1 = 发布中）与合并挂起标志。
    /// 110ms 周期定时器若因 WinRT 调用或事件分发耗时超过周期而重入，并发 tick 直接返回以防回调在线程池叠加；
    /// 封面落地、会话切换、手动 seek 等直调入口繁忙时则置挂起标志并立即返回，
    /// 由当前持闸者退出前合并补跑，避免阻塞 UI 线程或丢失重要更新、产生乱序覆盖。
    /// </summary>
    private int _publishGate;
    private int _publishPending;
    private int _deferredMtaPublish;

    // 封面解码开销大，用缩略图内容的哈希判断是否真的换了图
    private ImageSource? _cachedArtwork;
    private byte[]? _cachedArtworkBytes;
    private Color? _cachedAccent;
    private string _cachedTitle = "";
    private string _cachedArtist = "";
    private string _cachedSearchArtist = "";
    private string _cachedAlbum = "";
    private string _cachedSourceAppId = "";
    private TimeSpan? _cachedDuration;
    // 时间线可能先于媒体元数据切换，版本比对保留上一份已提交快照的时长。
    private TimeSpan? _committedDuration;
    private string _cachedThumbnailHash = "";
    private string _staleTrackThumbHash = "";
    private bool _cachedHasRealTitle;
    private bool _cachedSessionActive;
    private bool _cachedSessionPlaying;
    private double _cachedPlaybackRate = 1.0;
    private bool _cachedCanSeekControl = true;
    private TimeSpan? _cachedTimelineRaw;
    private DateTime _cachedTimelineUpdatedUtc = DateTime.MinValue;
    private long _optimisticSeekToken;
    private long _timelineEventSeq;
    private long _lastConsumedTimelineEventSeq;
    private bool _trackNotifyBaselineEstablished;
    private bool _currentTrackRecorded;
    private bool _suppressCurrentTrackRecordUntilChange;
    private string _lastRecordedKey = "";
    private long _artVersion;

    private enum PublishedMediaState { None, Playing, PausedDwell }
    private readonly NetEasePlaybackEvidence _netEaseEvidence = new();
    private readonly Func<NetEasePlaybackEvidence.Signal>? _netEaseSignalProbe;
    private readonly Func<long> _clockMs;
    private readonly Func<long> _unbiasedClockMs;
    private bool _netEaseAudioConfirmed;
    private long _audioDeviceGeneration;
    private string? _authoritativeOutputDeviceId;
    private PublishedMediaState _lastPublishedMediaState;
    private bool _syntheticSessionAttached;
    internal int LastScheduledTickDelayMsForTest { get; private set; } = -1;
    internal bool IsNetEaseAudioFallbackConfirmed { get { lock (_stateLock) return _netEaseAudioConfirmed; } }

    // 最近播放持久化存储与串行异步写入链（零空闲线程，严格保序，绝不阻塞 PublishFromCache）
    private readonly RecentMediaStore _recentStore;
    private static readonly Lazy<RecentMediaStore> SharedRecentStore = new(() =>
    {
        var store = new RecentMediaStore();
        store.Load();
        return store;
    });

    internal static RecentMediaStore DefaultRecentStore => SharedRecentStore.Value;
    private long _seekGeneration;
    private long _earPlaybackGeneration;
    internal long SeekGeneration { get { lock (_stateLock) return _seekGeneration; } }
    private long _recentWriteGeneration;
    private bool _recentWriteClosed;

    private CancellationTokenSource? _chaseCts;
    private bool _languageSubscribed;
    private bool _hasActiveOrPausedMedia;
    private bool _ignoreBrowserMedia;
    private bool _disposed;

    // ===== 歌词 =====

    /// <summary>歌词服务。为 null 表示功能关闭（默认如此，它要联网）。</summary>
    private LyricsService? _lyrics;

    /// <summary>当前曲目的歌词行；null = 没有或还没拉到。</summary>
    private LyricLine[]? _lyricLines;

    private bool _lyricsUseAmllTtml = true;
    private bool _lyricsUseLrclib = true;
    private int _currentLyricSource;
    private long _lyricConfigGeneration;
    private int _lyricFetchSuspendDepth;

    /// <summary>当前生效的歌词源（线程安全读取）。</summary>
    public LyricSourceKind CurrentLyricSource => (LyricSourceKind)Volatile.Read(ref _currentLyricSource);

    /// <summary>当前生效歌词源发生变化时在锁外触发（含切歌、关闭歌词或无会话时复位为 <see cref="LyricSourceKind.None"/>）。</summary>
    public event Action<LyricSourceKind>? LyricSourceChanged;

    /// <summary>是否优先查询社区 CC0 AMLL TTML 精校词库（仅在歌词开启时生效）。</summary>
    public bool LyricsUseAmllTtml
    {
        get { lock (_stateLock) return _lyricsUseAmllTtml; }
        set => SetLyricSourcesCore(useAmllTtml: value, useLrclib: null);
    }

    /// <summary>是否启用 LRCLIB 开源词库（仅在歌词开启时生效）。</summary>
    public bool LyricsUseLrclib
    {
        get { lock (_stateLock) return _lyricsUseLrclib; }
        set => SetLyricSourcesCore(useAmllTtml: null, useLrclib: value);
    }

    /// <summary>原子更新多源歌词策略开关，变化时清空缓存并立即重发快照。</summary>
    public void SetLyricSources(bool useAmllTtml, bool useLrclib)
        => SetLyricSourcesCore(useAmllTtml, useLrclib);

    private void SetLyricSourcesCore(bool? useAmllTtml, bool? useLrclib)
    {
        LyricsService? lyricsToClear = null;
        bool sourceReset = false;

        lock (_stateLock)
        {
            var nextAmll = useAmllTtml ?? _lyricsUseAmllTtml;
            var nextLrclib = useLrclib ?? _lyricsUseLrclib;
            if (_lyricsUseAmllTtml == nextAmll && _lyricsUseLrclib == nextLrclib)
                return;

            _lyricsUseAmllTtml = nextAmll;
            _lyricsUseLrclib = nextLrclib;
            _lyricLines = null;
            _lyricConfigGeneration++;

            if (_lyrics is not null)
            {
                _lyrics.EnableAmllTtml = nextAmll;
                _lyrics.EnableLrclib = nextLrclib;
                lyricsToClear = _lyrics;
            }

            sourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
        }

        lyricsToClear?.ClearLyricCache();
        if (sourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);
        SchedulePublishFromCache();
    }

    private bool TrySetCurrentLyricSourceLocked(LyricSourceKind source)
    {
        var prev = (LyricSourceKind)Interlocked.Exchange(ref _currentLyricSource, (int)source);
        return prev != source;
    }

    private void NotifyLyricSourceChanged(LyricSourceKind source)
    {
        if (IsDisposed) return;
        try
        {
            LyricSourceChanged?.Invoke(source);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] LyricSourceChanged 回调异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 外语歌词的翻译显示方式，由 App 从配置注入，也可在托盘里随时改。
    ///
    /// 改完立刻重发一次：不然要等到下一句才看得出切换生效，
    /// 慢歌一句能唱十几秒，那时用户早就以为菜单没起作用了。
    /// </summary>
    public LyricTranslationMode TranslationMode
    {
        get;
        set
        {
            if (field == value) return;
            var wasOriginalOnly = field == LyricTranslationMode.OriginalOnly;
            field = value;
            if (wasOriginalOnly && value != LyricTranslationMode.OriginalOnly)
            {
                // 从 OriginalOnly 切回需译文模式时清掉行缓存，以便 LRCLIB 轨道补拉网易云交叉校核译文
                lock (_stateLock)
                {
                    _lyricLines = null;
                    _lyricConfigGeneration++;
                }
            }
            SchedulePublishFromCache();
        }
    } = LyricTranslationMode.Both;

    private int _lyricOffsetMs;
    private int _outputLatencyMs;
    private readonly PipelineLatencyCalibrator _pipelineCalibrator = new();
    private AudioPulse? _audioPulse;
    private Action<long>? _audioOnsetHandler;
    private int _currentPipelineCalibrationDeltaMs;
    internal Func<string?, string?, bool?>? PlayerAudioActiveProbeForTest { get; set; }
    internal Func<(bool Available, long ReadyTickMs, long LastSignalTickMs, string? DeviceId)>? AudioPulseStateProbeForTest { get; set; }
    internal Func<long>? AudioStutterTickProbeForTest { get; set; }

    /// <summary>单曲歌词偏移解析器（从 AppConfig 只读快照无锁读取；传入曲目键返回附加毫秒偏移）。</summary>
    public Func<string, int>? TrackLyricOffsetResolver { get; set; }

    private TrackLyricOffsetTarget? _lastNotifiedTrackTarget;

    /// <summary>当前活跃曲目（歌名/歌手/曲目 ID 键）变化或清空时触发（供设置页刷新单曲偏移目标）。</summary>
    public event Action? CurrentTrackChanged;

    /// <summary>返回当前活跃曲目的单曲偏移目标信息；无活跃曲目或无真实歌名时返回 null。</summary>
    public TrackLyricOffsetTarget? GetCurrentTrackOffsetTarget()
    {
        lock (_stateLock)
        {
            if (_disposed || !_cachedSessionActive || !_cachedHasRealTitle || string.IsNullOrWhiteSpace(_cachedTitle))
                return null;

            var key = AppConfig.BuildTrackLyricOffsetKey(
                _cachedTitle,
                _cachedArtist,
                ExtractSourceTrackId(_cachedSourceAppId, _cachedGenre));
            if (string.IsNullOrEmpty(key)) return null;
            return new TrackLyricOffsetTarget(key, _cachedTitle, _cachedArtist);
        }
    }

    /// <summary>单曲歌词偏移变更后立刻重发当前状态，使岛体歌词与单曲彩蛋进度实时跟随。</summary>
    public void RefreshTrackLyricOffset() => SchedulePublishFromCache();

    private void NotifyCurrentTrackChangedIfNeeded(TrackLyricOffsetTarget? nextTarget)
    {
        bool changed;
        lock (_stateLock)
        {
            if (_disposed || _lastNotifiedTrackTarget == nextTarget)
                return;
            _lastNotifiedTrackTarget = nextTarget;
            changed = true;
        }
        if (!changed || IsDisposed) return;
        try { CurrentTrackChanged?.Invoke(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] CurrentTrackChanged 回调异常: {ex.Message}");
        }
    }

    /// <summary>当前活跃播放器经 WASAPI 首帧出声实测自校准的管道延迟修正量（ms，0 表示尚未完成采样或与基准一致）。</summary>
    public int CurrentPipelineCalibrationDeltaMs => Volatile.Read(ref _currentPipelineCalibrationDeltaMs);

    /// <summary>播放器管道延迟自校准值更新时触发（供设置页状态行刷新）。</summary>
    public event Action<int>? PipelineCalibrationChanged;

    private void UpdatePipelineCalibrationDelta(int nextDelta, bool republish)
    {
        var prev = Interlocked.Exchange(ref _currentPipelineCalibrationDeltaMs, nextDelta);
        if (prev != nextDelta && !IsDisposed)
        {
            try { PipelineCalibrationChanged?.Invoke(nextDelta); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[media] PipelineCalibrationChanged 回调异常: {ex.Message}");
            }
        }
        if (republish && !IsDisposed)
            SchedulePublishFromCache();
    }

    private void SyncAudioPulseCalibrationArmed()
    {
        AudioPulse? pulse;
        lock (_stateLock) pulse = _audioPulse;
        pulse?.SetCalibrationArmed(_pipelineCalibrator.HasPendingResume);
    }

    /// <summary>设置当前音频输出设备 ID，按设备隔离自校准样本桶并作废跨设备残留待采样臂。</summary>
    public void SetAudioOutputDeviceId(string? outputDeviceId)
    {
        var normalized = string.IsNullOrWhiteSpace(outputDeviceId) ? null : outputDeviceId.Trim();
        string appId, genre;
        bool active;
        lock (_stateLock)
        {
            if (_disposed) return;
            _authoritativeOutputDeviceId = normalized;
            active = _cachedSessionActive && (_session is not null || _syntheticSessionAttached);
            appId = _cachedSourceAppId;
            genre = _cachedGenre;
        }
        _pipelineCalibrator.SetOutputDevice(normalized);
        SyncAudioPulseCalibrationArmed();

        var nextDelta = active
            ? _pipelineCalibrator.GetCalibrationDeltaMs(appId, SourcePipelineLeadMs(appId, genre), genre)
            : 0;
        UpdatePipelineCalibrationDelta(nextDelta, republish: false);
    }

    internal void HandleAudioOnset(long onsetTickMs)
    {
        if (IsDisposed || !_pipelineCalibrator.HasPendingResume) return;

        string activeAppId;
        string activeGenre;
        string? authoritativeDeviceId;
        bool hasRealSession;
        AudioPulse? pulse;
        lock (_stateLock)
        {
            if (_disposed || !_cachedSessionActive || !_cachedSessionPlaying
                || (_session is null && !_syntheticSessionAttached))
            {
                _pipelineCalibrator.InvalidatePending(resetPauseBaseline: false);
                _audioPulse?.SetCalibrationArmed(false);
                return;
            }
            activeAppId = _cachedSourceAppId;
            activeGenre = _cachedGenre;
            authoritativeDeviceId = _authoritativeOutputDeviceId;
            hasRealSession = _session is not null;
            pulse = _audioPulse;
        }

        var liveDeviceId = AudioPulseStateProbeForTest?.Invoke().DeviceId ?? pulse?.CurrentDeviceId;
        if (!string.IsNullOrWhiteSpace(authoritativeDeviceId))
        {
            if (!string.IsNullOrWhiteSpace(liveDeviceId)
                && !string.Equals(liveDeviceId.Trim(), authoritativeDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                // AudioPulse 尚未切到新输出设备（仍停留在旧设备会话），忽略滞后的首帧出声，绝不把设备桶回退到旧设备
                _pipelineCalibrator.InvalidatePending(resetPauseBaseline: false);
                pulse?.SetCalibrationArmed(false);
                return;
            }
        }
        else if (!string.IsNullOrWhiteSpace(liveDeviceId))
        {
            _pipelineCalibrator.SetOutputDevice(liveDeviceId);
        }

        // 防系统提示音/其他应用误触发：实机会话下核验当前播放器自身音频会话确实有电平输出
        bool? playerAudible = PlayerAudioActiveProbeForTest is not null
            ? PlayerAudioActiveProbeForTest(activeAppId, activeGenre)
            : (hasRealSession ? IsPlayerAudioSessionAudible(activeAppId, activeGenre) : true);
        if (playerAudible == false)
        {
            _pipelineCalibrator.InvalidatePending(resetPauseBaseline: false);
            pulse?.SetCalibrationArmed(false);
            return;
        }

        var lastStutterTickMs = AudioStutterTickProbeForTest?.Invoke() ?? pulse?.LastStutterTickMs ?? 0;
        var updated = _pipelineCalibrator.ObserveAudioOnset(
            onsetTickMs, activeAppId, out _, out var newDelta, activeGenre, lastStutterTickMs);
        pulse?.SetCalibrationArmed(_pipelineCalibrator.HasPendingResume);
        if (updated)
        {
            UpdatePipelineCalibrationDelta(newDelta, republish: hasRealSession);
        }
    }

    /// <summary>绑定 WASAPI 音频脉冲采集器以启用中途续播首帧出声管道延迟自校准。</summary>
    public void BindAudioPulse(AudioPulse? audioPulse)
    {
        AudioPulse? prevPulse = null;
        Action<long>? prevHandler = null;
        Action<long>? nextHandler = null;

        lock (_stateLock)
        {
            if (_disposed) return;
            if (ReferenceEquals(_audioPulse, audioPulse)) return;

            prevPulse = _audioPulse;
            prevHandler = _audioOnsetHandler;
            _audioPulse = audioPulse;

            if (audioPulse is null)
            {
                _audioOnsetHandler = null;
            }
            else
            {
                nextHandler = HandleAudioOnset;
                _audioOnsetHandler = nextHandler;
            }
        }

        if (prevPulse is not null && prevHandler is not null)
        {
            prevPulse.AudioOnsetDetected -= prevHandler;
            prevPulse.SetCalibrationArmed(false);
        }

        if (audioPulse is not null && nextHandler is not null)
        {
            audioPulse.AudioOnsetDetected += nextHandler;
            bool rollback;
            lock (_stateLock)
                rollback = _disposed || !ReferenceEquals(_audioPulse, audioPulse);
            if (rollback)
                audioPulse.AudioOnsetDetected -= nextHandler;
        }
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICalAudioSessionControl2
    {
        void GetState(); void GetDisplayName(); void SetDisplayName(); void GetIconPath(); void SetIconPath();
        void GetGroupingParam(); void SetGroupingParam(); void Register(); void Unregister();
        void GetSessionIdentifier(); void GetSessionInstanceIdentifier();
        [PreserveSig] int GetProcessId(out uint processId);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICalAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float level);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICalSimpleAudioVolume
    {
        void SetMasterVolume();
        [PreserveSig] int GetMasterVolume(out float volume);
        void SetMute();
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }

    private static string? TryExtractPlayerProcessName(string? sourceAppId, string? genreTag)
    {
        if (LyricsService.IsNetEaseSource(sourceAppId, genreTag))
            return "cloudmusic";
        if (string.IsNullOrWhiteSpace(sourceAppId)) return null;
        var raw = sourceAppId.Trim().Trim('"');
        if (raw.Contains('!')) return null;
        var file = Path.GetFileName(raw);
        if (string.IsNullOrWhiteSpace(file)) return null;
        if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return file[..^4];
        return null;
    }

    private static bool? IsPlayerAudioSessionAudible(string? sourceAppId, string? genreTag)
    {
        var procName = TryExtractPlayerProcessName(sourceAppId, genreTag);
        if (string.IsNullOrEmpty(procName)) return null;
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA) return null;

        AudioInterop.IMMDeviceEnumerator? devices = null;
        AudioInterop.IMMDeviceCollection? outputs = null;
        try
        {
            devices = (AudioInterop.IMMDeviceEnumerator)new AudioInterop.MMDeviceEnumerator();
            if (devices.EnumAudioEndpoints(AudioInterop.ERender, AudioInterop.DEVICE_STATE_ACTIVE, out var ptr) != 0
                || ptr == IntPtr.Zero) return null;
            try { outputs = (AudioInterop.IMMDeviceCollection)Marshal.GetObjectForIUnknown(ptr); }
            finally { Marshal.Release(ptr); }
            if (outputs.GetCount(out uint total) != 0) return null;

            for (uint i = 0; i < total; i++)
            {
                AudioInterop.IMMDevice? device = null;
                AudioInterop.IAudioSessionEnumerator? sessions = null;
                object? manager = null;
                try
                {
                    var iid = AudioInterop.IID_IAudioSessionManager2;
                    if (outputs.Item(i, out device) != 0 || device is null
                        || device.Activate(ref iid, AudioInterop.CLSCTX_ALL, IntPtr.Zero, out manager) != 0
                        || manager is not AudioInterop.IAudioSessionManager2 mgr
                        || mgr.GetSessionEnumerator(out sessions) != 0 || sessions is null
                        || sessions.GetCount(out int count) != 0) continue;

                    for (int j = 0; j < count; j++)
                    {
                        AudioInterop.IAudioSessionControl? session = null;
                        try
                        {
                            if (sessions.GetSession(j, out session) != 0 || session is null) continue;
                            if (session.GetState(out int state) != 0 || state != AudioInterop.AudioSessionStateActive) continue;
                            if (session is not ICalAudioSessionControl2 info || info.GetProcessId(out uint pid) != 0
                                || pid is 0 or > int.MaxValue) continue;

                            using var process = Process.GetProcessById((int)pid);
                            if (!string.Equals(process.ProcessName, procName, StringComparison.OrdinalIgnoreCase))
                                continue;

                            if (session is ICalSimpleAudioVolume vol
                                && vol.GetMute(out bool muted) == 0
                                && vol.GetMasterVolume(out float gain) == 0
                                && session is ICalAudioMeterInformation meter
                                && meter.GetPeakValue(out float peak) == 0
                                && !muted && float.IsFinite(gain) && gain > 0f && float.IsFinite(peak) && peak > 0f)
                            {
                                return true;
                            }
                        }
                        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
                        finally
                        {
                            if (session is not null && Marshal.IsComObject(session)) Marshal.ReleaseComObject(session);
                        }
                    }
                }
                catch (COMException) { }
                finally
                {
                    if (sessions is not null && Marshal.IsComObject(sessions)) Marshal.ReleaseComObject(sessions);
                    if (manager is not null && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager);
                    if (device is not null && Marshal.IsComObject(device)) Marshal.ReleaseComObject(device);
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (outputs is not null && Marshal.IsComObject(outputs)) Marshal.ReleaseComObject(outputs);
            if (devices is not null && Marshal.IsComObject(devices)) Marshal.ReleaseComObject(devices);
        }
    }

    /// <summary>
    /// 用户歌词微调偏移（毫秒）。正数延后、负数提前。由 App 按当前输出设备（扬声器 / 耳机）
    /// 从配置里挑对应的那个值注入，设置页可实时改。
    /// </summary>
    public int LyricOffsetMs
    {
        get => Volatile.Read(ref _lyricOffsetMs);
        set
        {
            bool changed;
            lock (_stateLock)
            {
                changed = _lyricOffsetMs != value;
                _lyricOffsetMs = value;
            }
            if (changed) SchedulePublishFromCache();
        }
    }

    /// <summary>
    /// 当前输出设备的自动校准音频延迟（毫秒，如 AirPods 蓝牙 A2DP 延迟；有线 / 内置为 0）。
    /// 由 App 从 <see cref="AudioDeviceService.CurrentOutput"/> 实时注入。
    /// </summary>
    public int OutputLatencyMs
    {
        get => Volatile.Read(ref _outputLatencyMs);
        set
        {
            bool changed;
            lock (_stateLock)
            {
                changed = _outputLatencyMs != value;
                _outputLatencyMs = value;
            }
            if (changed) SchedulePublishFromCache();
        }
    }

    /// <summary>
    /// 原子更新用户偏移与当前输出设备自动延迟，仅在任一值变化时在后台线程池重发一次快照，绝不阻塞 UI 线程。
    /// </summary>
    public void SetLyricTiming(int userOffsetMs, int outputLatencyMs)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _lyricOffsetMs != userOffsetMs || _outputLatencyMs != outputLatencyMs;
            _lyricOffsetMs = userOffsetMs;
            _outputLatencyMs = outputLatencyMs;
        }
        if (changed) SchedulePublishFromCache();
    }

    /// <summary>将快照发布异步派发到线程池，避免设置页滑块/切换音频设备等 UI 线程回调同步调用 WinRT 导致卡死。</summary>
    private void SchedulePublishFromCache()
    {
        if (IsDisposed) return;
        bool hasSession;
        lock (_stateLock) hasSession = _session is not null;
        if (!hasSession)
        {
            // 无活跃 WinRT 会话时无跨进程调用，直接同步发布保持即时一致性
            PublishFromCache();
            return;
        }
        ThreadPool.QueueUserWorkItem(static state => ((MediaSessionProvider)state!).PublishFromCache(), this);
    }

    /// <summary>SMTC 的 Genre 字段。InfLink 会把网易云歌曲 ID 塞在这里。</summary>
    private string _cachedGenre = "";

    /// <summary>
    /// 换歌后歌名的驻留时长。歌词一上来就顶掉歌名的话，用户根本没看清在放什么歌 ——
    /// 而"换歌了，是这首"恰恰是这一刻最该传达的信息。
    /// 实现方式是这段时间内不给歌词（返回 null），岛体那边看到 null 自然显示歌名。
    /// </summary>
    private const int TitleHoldMs = 1500;

    /// <summary>
    /// 歌词换句动画的独立视觉前瞻（毫秒）。
    /// 对应岛体 <c>_lyricSwap</c> 弹簧（k=680, c=31）到达清晰可读态所需的 ~85–104ms 加上约 10ms 唤醒与渲染耗时，
    /// 使新一句在人声落地瞬间刚好清晰可读，与播放器上报领先量及输出设备音频延迟相互正交。
    /// </summary>
    internal const int LyricAnimationLeadMs = 110;

    /// <summary>
    /// 精准行边界唤醒的最小等待时长（毫秒），避免极短余量触发高频空转。
    /// </summary>
    internal const int MinLyricWakeDelayMs = 15;

    /// <summary>
    /// 网易云上报位置领先实际出声的毫秒数，查询歌词时扣掉。
    ///
    /// 2026-12-11 实测：用本地 flac 原文件的包络与网易云音频会话的峰值电平做互相关，
    /// InfLink 上报（经本类外推）的位置稳定领先混音器出声约 275ms
    /// （8 段各约 14s，260～295ms，相关系数最高 0.96）。
    /// 只对网易云生效：其他播放器没有实测数据，不乱补。
    /// </summary>
    internal const int NeteasePipelineLeadMs = 275;

    /// <summary>
    /// 发布间隔。歌词开启时必须细得多 —— 500ms 一次的话切句时刻最多偏半秒，
    /// 完全跟不上唱。开启歌词时以 110ms 为基准周期，并在下一句行边界进入 110ms 窗口时动态缩短唤醒间隔。
    /// </summary>
    internal const int TickWithLyricsMs = 110, TickPlainMs = 500;

    /// <summary>本首歌开始播的时刻，用于 <see cref="TitleHoldMs"/> 的驻留计时。</summary>
    private DateTimeOffset _trackChangedAt = DateTimeOffset.MinValue;
    private long _trackChangedTickMs;
    private DateTime _trackChangedUtc = DateTime.MinValue;
    private bool _trackSwitchFromPrevious;
    private DateTime _prevTrackTimelineUpdatedUtc = DateTime.MinValue;
    private TimeSpan? _prevTrackDuration;

    // ===== 无 timeline 时的内置计时器 =====
    //
    // 网易云（不装 InfLink）、酷狗等压根不上报 timeline，位置无从得知，
    // 歌词就完全显示不出来 —— 功能等于没有。所以回落成自己数秒：
    // 从"这首歌开始播"起累计，暂停时冻结。
    //
    // 代价很明确：**用户拖动进度条之后会错位**，因为播放器不会告诉我们它跳了。
    // 这也是为什么有 timeline 时一定优先用真实值，计时器只是兜底。

    /// <summary>本次连续播放起算时的单调时钟（ms）；0 表示当前暂停或未起算。</summary>
    private long _timerLastTickMs;

    /// <summary>此前累计的播放时长（跨暂停累加）。</summary>
    private TimeSpan _timerElapsed;

    /// <summary>上一次发布时的播放态，用于识别暂停/恢复的跳变。</summary>
    private bool _timerWasPlaying;

    // 平滑位置外推基线与容错缓存（均在 _stateLock 内读写）
    private TimeSpan _lastReportedPosition = TimeSpan.MinValue;
    private DateTime _lastReportedAtUtc = DateTime.MinValue;
    private DateTime _lastTimelineUpdatedUtc = DateTime.MinValue;
    private bool _posWasPlaying;
    private long _lastReportedTickMs;
    private long _lastTickMs;
    private long _lastUnbiasedTickMs;
    private double _lastPosPlaybackRate = 1.0;
    private double _timelineBlockedNegativeMs;
    private long _lastTimelineSampleTickMs;
    private TimeSpan? _lastValidPosition;
    private long _lastValidPositionTickMs;

    // 主动拖动/点击进度条后的乐观锚点：在 GSMTC 推送下一次 TimelinePropertiesChanged 前防止进度条回弹
    private const int OptimisticSeekHoldMs = 1500;
    private TimeSpan? _optimisticSeekPosition;
    private long _optimisticSeekTickMs;
    private TimeSpan? _optimisticSeekBaseRaw;
    private DateTime _optimisticSeekBaseUpdatedUtc = DateTime.MinValue;
    private bool _awaitingPostSeekTimeline;
    private long _postSeekBypassUntilTickMs;

    // 诊断日志节流时间戳（毫秒单调时钟），避免高频刷新刷屏
    private readonly Dictionary<string, long> _diagLastLogTicks = new(StringComparer.Ordinal);

    private void LogDiagRateLimited(string category, string message, int minIntervalMs = 5000)
    {
        if (!Diag.Enabled) return;

        var now = Environment.TickCount64;
        lock (_diagLastLogTicks)
        {
            if (_diagLastLogTicks.TryGetValue(category, out var last)
                && now >= last
                && now - last < minIntervalMs)
            {
                return;
            }
            _diagLastLogTicks[category] = now;
        }

        Diag.Log($"[media:{category}] {message}");
    }

    /// <summary>
    /// 开启或关闭歌词。开启时才会联网 —— 这个开关同时是隐私开关，
    /// 关掉之后不会再有任何请求发往第三方。
    /// </summary>
    public void SetLyricsEnabled(bool enabled)
    {
        LyricsService? toDispose = null;
        bool sourceReset = false;

        lock (_stateLock)
        {
            if (_disposed) return;

            if (enabled)
            {
                if (_lyrics is null)
                {
                    _lyrics = new LyricsService
                    {
                        EnableAmllTtml = _lyricsUseAmllTtml,
                        EnableLrclib = _lyricsUseLrclib,
                    };
                }
                else
                {
                    _lyrics.EnableAmllTtml = _lyricsUseAmllTtml;
                    _lyrics.EnableLrclib = _lyricsUseLrclib;
                }
            }
            else
            {
                toDispose = _lyrics;
                _lyrics = null;
                _lyricLines = null;
                sourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
            }
        }

        toDispose?.Dispose();
        if (sourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);

        // 异步派发到线程池刷新并按最新歌词开关重算发布周期，避免在 UI 线程同步调用 WinRT
        SchedulePublishFromCache();
    }

    // The periodic timer serves on-screen progress and lyrics. SMTC event callbacks
    // keep recording track, pause and resume changes even with no visual consumer.
    private volatile bool _visualsSuspended;

    internal void SetVisualsSuspended(bool suspended)
    {
        lock (_stateLock)
        {
            if (_disposed || _visualsSuspended == suspended) return;
            _visualsSuspended = suspended;
            if (suspended) _tickTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        if (!suspended) SchedulePublishFromCache();
    }

    internal bool CachedPlaybackActive
    {
        get { lock (_stateLock) return !_disposed && _cachedSessionActive && _cachedSessionPlaying; }
    }

    private void SetTickTimer(TimeSpan period)
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            try { _tickTimer.Change(period, period); } catch (ObjectDisposedException) { }
        }
    }

    private void ScheduleNextTick(GlobalSystemMediaTransportControlsSession session, int dueMs, int periodMs)
    {
        lock (_stateLock)
        {
            if (_disposed || !ReferenceEquals(_session, session)) return;
            if (_visualsSuspended) return;
            var due = dueMs < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(dueMs);
            var period = dueMs < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(periodMs);
            try { _tickTimer.Change(due, period); } catch (ObjectDisposedException) { }
        }
    }

    internal LyricsService? LyricsDiagnostics
    {
        get { lock (_stateLock) return _lyrics; }
    }

    public MediaSessionProvider() : this(recentStore: null) { }

    public MediaSessionProvider(RecentMediaStore? recentStore)
        : this(recentStore, netEaseSignalProbe: null, clockMs: null)
    {
    }

    internal MediaSessionProvider(
        RecentMediaStore? recentStore,
        Func<NetEasePlaybackEvidence.Signal>? netEaseSignalProbe,
        Func<long>? clockMs = null,
        Func<long>? unbiasedClockMs = null)
    {
        _netEaseSignalProbe = netEaseSignalProbe;
        _clockMs = clockMs ?? (static () => Environment.TickCount64);
        _unbiasedClockMs = unbiasedClockMs ?? (clockMs is not null ? _clockMs : QueryUnbiasedClockMs);
        _tickTimer = new System.Threading.Timer(_ => OnPublishTimerTick(), null, Timeout.Infinite, Timeout.Infinite);
        _recentStore = recentStore ?? DefaultRecentStore;
        _recentStore.Changed += OnRecentStoreChanged;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

    private static long QueryUnbiasedClockMs()
    {
        try
        {
            if (QueryUnbiasedInterruptTime(out var unbiased100Ns))
                return (long)(unbiased100Ns / 10_000UL);
        }
        catch { }
        return Environment.TickCount64;
    }

    /// <summary>
    /// 基于总单调时钟与不含系统休眠时间的无偏中断时钟之差，提取真实 OS 休眠/挂起时长（ms）。
    /// 仅在总跨度 &gt; 30s 且真实休眠差值 &gt; 5s 时扣除，避免把全屏隐藏/息屏等视觉挂起误判为系统休眠。
    /// </summary>
    internal static long ComputeOsSleepGapMs(long tickGapMs, long unbiasedGapMs)
    {
        if (tickGapMs <= 30_000 || unbiasedGapMs < 0) return 0;
        var sleepMs = tickGapMs - unbiasedGapMs;
        return sleepMs > 5_000 ? Math.Min(sleepMs, tickGapMs) : 0;
    }

    /// <summary>
    /// 音频输出设备变化时调用：立即清空网易云 Opened 音频证据缓存、作废管道自校准待采样臂并切换设备桶，
    /// 防止旧设备的静音宽限窗口或旧设备管道自校准延迟延续到新设备。
    /// </summary>
    public void NotifyAudioOutputChanged(string? outputDeviceId = null)
    {
        var normalized = string.IsNullOrWhiteSpace(outputDeviceId) ? null : outputDeviceId.Trim();
        bool hasRealSession;
        bool shouldRepublish;
        string appId;
        string genre;
        bool active;
        lock (_stateLock)
        {
            if (_disposed) return;
            _audioDeviceGeneration++;
            _authoritativeOutputDeviceId = normalized;
            var wasFallback = _netEaseAudioConfirmed;
            _netEaseEvidence.Reset();
            hasRealSession = _session is not null;
            active = _cachedSessionActive && (hasRealSession || _syntheticSessionAttached);
            appId = _cachedSourceAppId;
            genre = _cachedGenre;
            shouldRepublish = hasRealSession
                && (wasFallback || NetEasePlaybackEvidence.Applicable(
                    _cachedSourceAppId,
                    _cachedHasRealTitle,
                    PlaybackStatus.Opened));
        }

        _pipelineCalibrator.OnAudioOutputChanged(normalized);
        SyncAudioPulseCalibrationArmed();
        var nextDelta = active
            ? _pipelineCalibrator.GetCalibrationDeltaMs(appId, SourcePipelineLeadMs(appId, genre), genre)
            : 0;
        var prevDelta = Volatile.Read(ref _currentPipelineCalibrationDeltaMs);
        UpdatePipelineCalibrationDelta(nextDelta, republish: hasRealSession && (shouldRepublish || prevDelta != nextDelta));
    }

    public string Id => ProviderId;

    public event Action<IslandActivity?>? ActivityChanged;

    /// <summary>后台切到一首新的真实曲目时触发（冷启动首帧基线不误弹，同曲仅补全艺人/封面不重复弹）。</summary>
    public event Action<MediaTrackBannerInfo>? TrackChanged;

    /// <summary>当前曲目延迟封面或追查封面落地后触发，用于平滑补齐仍在展示中的右侧歌名气泡封面。</summary>
    public event Action<MediaTrackBannerInfo>? TrackArtworkUpdated;

    /// <summary>从无媒体会话/已停止状态首次开始播放曲目时触发（暂停后恢复不触发）。</summary>
    public event Action? FreshPlaybackStarted;

    /// <summary>最近播放记录列表（按最近播放时间倒序的只读快照，持久化于本机）。</summary>
    public IReadOnlyList<RecentMediaItem> RecentTracks => _recentStore.GetItems();

    /// <summary>最近播放列表或条目封面变更时触发（可能在后台线程触发，UI 需自行 marshal）。</summary>
    public event Action? RecentTracksChanged;

    /// <summary>当前是否存在活跃的播放/暂停媒体会话。</summary>
    public bool HasActiveMedia
    {
        get
        {
            GlobalSystemMediaTransportControlsSession? session;
            bool fallbackConfirmed;
            lock (_stateLock)
            {
                if (_disposed) return false;
                session = _session;
                fallbackConfirmed = _netEaseAudioConfirmed;
            }
            if (session is null) return false;
            try
            {
                var status = session.GetPlaybackInfo()?.PlaybackStatus;
                return status is GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                    or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused
                    || (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Opened && fallbackConfirmed);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>是否忽略浏览器（Chrome / Edge / Firefox / Brave 等）的 SMTC 媒体会话与最近播放采集。</summary>
    public bool IgnoreBrowserMedia
    {
        get
        {
            lock (_stateLock) return _ignoreBrowserMedia;
        }
        set => SetIgnoreBrowserMedia(value);
    }

    /// <summary>
    /// 实时切换是否忽略浏览器媒体会话。开启时若当前附着的正是浏览器会话，会立刻重选并退场；
    /// 关闭时会立刻重选以便恢复接管活跃的浏览器媒体。
    /// </summary>
    public void SetIgnoreBrowserMedia(bool ignore)
    {
        GlobalSystemMediaTransportControlsSessionManager? manager = null;
        var changed = false;

        lock (_stateLock)
        {
            if (_ignoreBrowserMedia != ignore)
            {
                _ignoreBrowserMedia = ignore;
                changed = true;
            }
            if (!_disposed)
                manager = _manager;
        }

        if (changed && manager is not null)
        {
            _ = AttachBestAsync(manager);
        }
    }

    /// <summary>判断 SMTC 来源 AppId 是否属于常见浏览器。</summary>
    public static bool IsBrowserSource(string? sourceAppId)
        => RecentMediaStore.IsBrowserSource(sourceAppId);

    /// <summary>纯逻辑辅助：判断在当前过滤开关下是否应忽略给定来源 AppId 的媒体会话。</summary>
    internal static bool ShouldIgnoreSessionSource(string? sourceAppId, bool ignoreBrowserMedia)
        => ignoreBrowserMedia && IsBrowserSource(sourceAppId);

    /// <summary>最近播放条目数量。</summary>
    public int RecentMediaCount => _recentStore.Count;

    /// <summary>统计最近播放记录与本地封面缓存占用的总字节数。</summary>
    public long GetRecentMediaStorageSizeBytes() => _recentStore.GetStorageSizeBytes();

    /// <summary>从最近播放历史中移除单条曲目并同步清理孤立封面缓存。</summary>
    public bool RemoveRecentTrack(RecentMediaItem item) => _recentStore.Remove(item);

    /// <summary>清空全部最近播放历史与本地封面缓存（与 <see cref="TryClearRecentTracks"/> 等价），返回磁盘与封面清理是否全部成功。</summary>
    public bool TryClearRecentMedia() => TryClearRecentTracks();

    /// <summary>清空全部最近播放历史与本地封面缓存，返回磁盘与封面清理是否全部成功。</summary>
    public bool TryClearRecentTracks()
    {
        Task pendingTail;
        var clearBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 先在队列锁内递增代际并推进 Store 写入纪元，随后挂入清空屏障：
        // 1) 未执行的旧任务会在出队时被 _recentWriteGeneration 直接跳过；
        // 2) 已在慢 I/O 中阻塞的旧任务苏醒后也会被 Store 写入纪元拦截，绝不在清空后写回；
        // 3) 清空完成前新入队的下一代任务排在 clearBarrier 之后，防止新写入被随后执行的 TryClear 误删。
        lock (_recentStore.WriteQueueLock)
        {
            Interlocked.Increment(ref _recentWriteGeneration);
            _recentStore.AdvanceWriteEpoch();
            pendingTail = _recentStore.WriteTail;
            _recentStore.WriteTail = _recentStore.WriteTail.ContinueWith(
                static (_, state) => ((TaskCompletionSource)state!).Task,
                clearBarrier,
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }

        // 短超时有界等待已入队任务收尾，避免旧写入卡死时无限阻塞 UI 线程
        if (!pendingTail.IsCompleted)
        {
            try { pendingTail.Wait(TimeSpan.FromMilliseconds(200)); } catch { }
        }

        try
        {
            var cleared = _recentStore.TryClearAfterQueueBarrier();
            if (cleared)
            {
                lock (_stateLock)
                {
                    _cachedArtworkBytes = null;
                    _currentTrackRecorded = false;
                    _suppressCurrentTrackRecordUntilChange = _cachedHasRealTitle;
                    _lastRecordedKey = "";
                }
            }
            return cleared;
        }
        finally
        {
            clearBarrier.TrySetResult();
        }
    }

    /// <summary>清空全部最近播放历史与本地封面缓存（与 <see cref="ClearRecentTracks"/> 等价）。</summary>
    public void ClearRecentMedia() => _ = TryClearRecentMedia();

    /// <summary>清空全部最近播放历史与本地封面缓存。</summary>
    public void ClearRecentTracks() => _ = TryClearRecentTracks();

    private void OnLanguageChanged(UiLanguage _)
    {
        bool shouldRepublish;
        lock (_stateLock)
        {
            shouldRepublish = !_disposed && _session is not null && !_cachedHasRealTitle;
        }

        if (shouldRepublish) SchedulePublishFromCache();
    }

    private void OnRecentStoreChanged()
    {
        if (_disposed) return;
        try
        {
            RecentTracksChanged?.Invoke();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] RecentTracksChanged 回调异常: {ex.Message}");
        }
    }

    private void EnqueueRecentStoreWrite(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);

        lock (_recentStore.WriteQueueLock)
        {
            if (_recentWriteClosed) return;
            var gen = Interlocked.Read(ref _recentWriteGeneration);
            var epoch = _recentStore.CurrentWriteEpoch;
            EnqueueRecentStoreWriteLocked(work, gen, epoch);
        }
    }

    private void EnqueueRecentStoreWriteWithGeneration(Action work, long expectedGeneration, long expectedEpoch)
    {
        ArgumentNullException.ThrowIfNull(work);

        lock (_recentStore.WriteQueueLock)
        {
            if (_recentWriteClosed) return;
            if (expectedGeneration != Interlocked.Read(ref _recentWriteGeneration))
                return;
            EnqueueRecentStoreWriteLocked(work, expectedGeneration, expectedEpoch);
        }
    }

    private void EnqueueRecentStoreWriteLocked(Action work, long expectedGeneration, long expectedEpoch)
    {
        _recentStore.WriteTail = _recentStore.WriteTail.ContinueWith(
            static async (_, state) =>
            {
                var (provider, action, gen, epoch) =
                    ((MediaSessionProvider Provider, Action Action, long Gen, long Epoch))state!;

                if (gen != Interlocked.Read(ref provider._recentWriteGeneration))
                {
                    Diag.Log($"[media] 跳过过期队列写回 (capturedGen={gen}, currentGen={Interlocked.Read(ref provider._recentWriteGeneration)})");
                    return;
                }

                using (provider._recentStore.EnterWriteEpochScope(epoch))
                {
                    if (gen != Interlocked.Read(ref provider._recentWriteGeneration))
                        return;

                    try
                    {
                        action();
                        // 独占锁可能在本次事件后才释放。仅在仍欠写时于同一个串行队列重试。
                        if (provider._recentStore.HasPendingSave)
                        {
                            await Task.Delay(300).ConfigureAwait(false);
                            provider._recentStore.RetryPendingSave();
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[media] 最近播放落盘失败: {ex.Message}");
                        Diag.Log($"[media] 最近播放落盘异常 ({ex.GetType().Name}): {ex.Message}");
                    }
                }
            },
            (this, work, expectedGeneration, expectedEpoch),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default).Unwrap();
    }

    internal Task FlushRecentWritesForTestAsync()
    {
        lock (_recentStore.WriteQueueLock) return _recentStore.WriteTail;
    }

    internal static bool ShouldNotifyTrackChange(
        bool baselineEstablished,
        bool hasRealTitle,
        string prevTitle,
        string prevArtist,
        bool prevHasRealTitle,
        string nextTitle,
        string nextArtist)
    {
        if (!baselineEstablished || !hasRealTitle) return false;
        if (!prevHasRealTitle) return true;
        if (!string.Equals(nextTitle, prevTitle, StringComparison.Ordinal)) return true;
        if (!string.IsNullOrEmpty(prevArtist)
            && !string.IsNullOrEmpty(nextArtist)
            && !string.Equals(nextArtist, prevArtist, StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// 检测是否从"未在听歌（无会话或已停止）"首次进入播放态。
    /// 暂停态仍保持 <paramref name="nextHadSessionOrPaused"/> 为 true，避免暂停恢复误触发。
    /// </summary>
    internal static bool DetectFreshPlaybackStart(
        bool prevHadSessionOrPaused,
        bool nowPlaying,
        bool nowPaused,
        out bool nextHadSessionOrPaused)
    {
        if (nowPlaying)
        {
            nextHadSessionOrPaused = true;
            return !prevHadSessionOrPaused;
        }

        nextHadSessionOrPaused = nowPaused;
        return false;
    }

    /// <summary>
    /// 判断本次媒体状态是否应当写入最近播放历史（纯函数，对齐 <see cref="ShouldNotifyTrackChange"/> 的元数据卫生规则）：
    /// - 拒绝空标题/占位标题、拒绝未处于播放态的瞬时会话；
    /// - 允许冷启动时捕获已经在播放的曲目（<paramref name="currentTrackRecorded"/> 为 false）；
    /// - 允许同曲首次补齐艺人名时原地升级；
    /// - 同曲重复事件不重复刷盘。
    /// </summary>
    internal static bool ShouldRecordRecentTrack(
        bool hasRealTitle,
        bool isPlaying,
        bool currentTrackRecorded,
        string lastRecordedKey,
        string prevTitle,
        string prevArtist,
        bool prevHasRealTitle,
        string nextTitle,
        string nextArtist)
    {
        if (!hasRealTitle || !isPlaying || string.IsNullOrWhiteSpace(nextTitle))
            return false;

        if (!currentTrackRecorded)
            return true;

        if (prevHasRealTitle
            && string.Equals(nextTitle, prevTitle, StringComparison.Ordinal)
            && string.IsNullOrEmpty(prevArtist)
            && !string.IsNullOrEmpty(nextArtist))
        {
            return true;
        }

        if (ShouldNotifyTrackChange(
            baselineEstablished: true,
            hasRealTitle: true,
            prevTitle: prevTitle,
            prevArtist: prevArtist,
            prevHasRealTitle: prevHasRealTitle,
            nextTitle: nextTitle,
            nextArtist: nextArtist))
        {
            return true;
        }

        var nextKey = RecentMediaStore.BuildTrackKey(nextTitle, nextArtist);
        return !string.Equals(nextKey, lastRecordedKey, StringComparison.Ordinal);
    }

#if DEBUG
    /// <summary>诊断计数：属性变更事件 / 被闸门丢弃 / 实际解码封面 / 追查命中。</summary>
    internal static int DebugEventCount;
    internal static int DebugDroppedCount;
    internal static int DebugArtLoadCount;
    internal static int DebugChaseHitCount;

    /// <summary>当前生效的缩略图哈希，与 tools/MediaProbe 的输出同格式，可直接对比。</summary>
    internal static string DebugThumbHash = "";
#endif

    /// <summary>
    /// 歌词链路状态：off / 行数 / 有无 timeline / 命中缓存与网络次数。
    /// 不加 #if DEBUG —— 歌词"没显示"有五种原因（功能关、没拉到、匹配失败、
    /// 播放器没给进度、间奏），肉眼完全分不清，线上也需要能问出来。
    /// </summary>
    internal static string DebugLyricState = "init";

    internal bool IsDisposed
    {
        get { lock (_stateLock) return _disposed; }
    }

    private GlobalSystemMediaTransportControlsSession? GetSession()
    {
        lock (_stateLock) return _session;
    }

    private void UnsubscribeManager(GlobalSystemMediaTransportControlsSessionManager? manager)
    {
        if (manager is null) return;
        try
        {
            manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            manager.SessionsChanged -= OnSessionsChanged;
        }
        catch { }
    }

    private void DetachAndUnsubscribeSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session is null) return;
        try
        {
            session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }
        catch { }
    }

    private void RollbackDisposedStartup(GlobalSystemMediaTransportControlsSessionManager? manager)
    {
        lock (_stateLock)
        {
            _manager = null;
            _hasActiveOrPausedMedia = false;
            if (_languageSubscribed)
            {
                Loc.Changed -= OnLanguageChanged;
                _languageSubscribed = false;
            }
        }

        CancelChase();
        UnsubscribeManager(manager);
        DetachSession();
    }

    public async Task StartAsync()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
        }

        GlobalSystemMediaTransportControlsSessionManager? manager = null;
        try
        {
            manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
                .AsTask()
                .ConfigureAwait(false);

            lock (_stateLock)
            {
                if (_disposed) return;
                _manager = manager;
                if (!_languageSubscribed)
                {
                    Loc.Changed += OnLanguageChanged;
                    _languageSubscribed = true;
                }
            }

            manager.CurrentSessionChanged += OnCurrentSessionChanged;

            // SessionsChanged 也要订：更丰富的那个会话可能**后到**（InfLink 比网易云
            // 原生 SMTC 晚注册），而它到达时"当前会话"没变，CurrentSessionChanged 不会响。
            // 只订前者就会一直挂在先到的那个残缺会话上。
            manager.SessionsChanged += OnSessionsChanged;

            bool disposedAfterSubscribe;
            lock (_stateLock)
            {
                disposedAfterSubscribe = _disposed;
            }
            if (disposedAfterSubscribe)
            {
                RollbackDisposedStartup(manager);
                return;
            }

            // 启动选会话与事件触发的 AttachBestAsync 共用 _pickGate：上面已订阅事件，
            // 若不加闸两条路径可能并发选中同一会话并各挂一次 handler（事件重复触发）。
            // 这里阻塞等待而不是 WaitAsync(0)，保证启动选择一定执行。
            await _pickGate.WaitAsync().ConfigureAwait(false);
            try
            {
                // 启动这次会完整复选，事件路径此前留下的 pending 已被覆盖
                Interlocked.Exchange(ref _repickPending, 0);

                var picked = await PickSessionAsync(manager).ConfigureAwait(false);

                bool disposedAfterPick;
                lock (_stateLock)
                {
                    disposedAfterPick = _disposed;
                }
                if (disposedAfterPick)
                {
                    RollbackDisposedStartup(manager);
                    return;
                }

                AttachSession(picked);
            }
            finally
            {
                _pickGate.Release();
                // 持闸期间到达的会话事件只置了 pending，由这里接手补选
                if (!IsDisposed && Volatile.Read(ref _repickPending) == 1)
                {
                    _ = AttachBestAsync(manager);
                }
            }

            bool disposedAfterAttach;
            lock (_stateLock)
            {
                disposedAfterAttach = _disposed;
            }
            if (disposedAfterAttach)
            {
                RollbackDisposedStartup(manager);
            }
        }
        catch (Exception ex)
        {
            if (IsDisposed)
            {
                RollbackDisposedStartup(manager);
                return;
            }

            // 媒体服务不可用时静默降级，不能因为一个 Provider 挂掉整个岛
            System.Diagnostics.Debug.WriteLine($"[media] 初始化失败: {ex.Message}");
            LogDiagRateLimited("start", $"初始化失败 ({ex.GetType().Name}): {ex.Message}");
            ActivityChanged?.Invoke(null);
        }
    }

    public void Stop()
    {
        LyricsService? lyricsToDispose;
        GlobalSystemMediaTransportControlsSessionManager? manager;

        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _hasActiveOrPausedMedia = false;

            if (_audioPulse is not null && _audioOnsetHandler is not null)
            {
                _audioPulse.AudioOnsetDetected -= _audioOnsetHandler;
                _audioPulse.SetCalibrationArmed(false);
                _audioOnsetHandler = null;
                _audioPulse = null;
            }
            _pipelineCalibrator.InvalidatePending(resetPauseBaseline: true);
            Interlocked.Exchange(ref _currentPipelineCalibrationDeltaMs, 0);

            lyricsToDispose = _lyrics;
            _lyrics = null;
            _lyricLines = null;
            _ = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);

            manager = _manager;
            _manager = null;
            if (_languageSubscribed)
            {
                Loc.Changed -= OnLanguageChanged;
                _languageSubscribed = false;
            }

            try { _tickTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            try { _tickTimer.Dispose(); } catch { }
        }

        CancelChase();
        UnsubscribeManager(manager);
        DetachSession();
        _recentStore.Changed -= OnRecentStoreChanged;
        lyricsToDispose?.Dispose();

        // 仅关闭该 Provider 的入口。已接收的进度更新继续排空，下一实例接在同一存储的队尾。
        lock (_recentStore.WriteQueueLock) _recentWriteClosed = true;
    }

    internal void StopForShutdown()
    {
        Stop();
        FlushRecentWritesOnShutdown(_recentStore);
    }

    internal static void FlushDefaultRecentWritesForShutdown()
    {
        if (SharedRecentStore.IsValueCreated)
            FlushRecentWritesOnShutdown(SharedRecentStore.Value);
    }

    private static void FlushRecentWritesOnShutdown(RecentMediaStore store)
    {
        Task tail;
        lock (store.WriteQueueLock)
        {
            tail = store.WriteTail = store.WriteTail.ContinueWith(
                _ => store.RetryPendingSave(), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
        }
        if (tail.IsCompleted) return;

        try
        {
            if (!tail.Wait(TimeSpan.FromSeconds(2)))
                System.Diagnostics.Debug.WriteLine("[media] 退出时最近播放落盘超时，放弃等待");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 退出时等待最近播放落盘失败: {ex.Message}");
        }
    }

    public async Task SkipPreviousAsync()
    {
        var session = GetSession();
        try { if (session is not null) await session.TrySkipPreviousAsync(); } catch { /* 播放器可能已退出 */ }
    }

    public async Task TogglePlayPauseAsync()
    {
        var session = GetSession();
        try { if (session is not null) await session.TryTogglePlayPauseAsync(); } catch { }
    }

    /// <summary>当前附着的媒体会话是否正处于播放状态。</summary>
    public bool IsCurrentlyPlaying
    {
        get
        {
            GlobalSystemMediaTransportControlsSession? session;
            bool fallbackConfirmed;
            lock (_stateLock)
            {
                if (_disposed) return false;
                session = _session;
                fallbackConfirmed = _netEaseAudioConfirmed;
            }
            if (session is null) return false;
            try
            {
                var status = session.GetPlaybackInfo()?.PlaybackStatus;
                return status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                    || (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Opened && fallbackConfirmed);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>仅在确实处于播放态时发送明确暂停指令（支持仅响应 Toggle 的播放器兜底），避免误将已暂停媒体反向播起。</summary>
    public async Task<bool> PauseAsync()
    {
        var session = GetSession();
        if (session is null) return false;
        try
        {
            if (session.GetPlaybackInfo()?.PlaybackStatus !=
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
            {
                return false;
            }

            if (await session.TryPauseAsync().AsTask().ConfigureAwait(false))
                return true;

            // 部分 Chromium / Electron / 音乐播放器仅响应 TogglePlayPause；再次确认为 Playing 才兜底，绝不反向播起
            if (session.GetPlaybackInfo()?.PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                && await session.TryTogglePlayPauseAsync().AsTask().ConfigureAwait(false))
            {
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>仅在确实处于暂停态时发送明确播放指令（支持仅响应 Toggle 的播放器兜底），避免误把正在播放的媒体反向暂停。</summary>
    public async Task<bool> PlayAsync()
    {
        var session = GetSession();
        if (session is null) return false;
        try
        {
            if (session.GetPlaybackInfo()?.PlaybackStatus !=
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)
            {
                return false;
            }

            if (await session.TryPlayAsync().AsTask().ConfigureAwait(false))
                return true;

            // 部分 Chromium / Electron / 音乐播放器仅响应 TogglePlayPause；再次确认为 Paused 才兜底，绝不反向暂停
            if (session.GetPlaybackInfo()?.PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused
                && await session.TryTogglePlayPauseAsync().AsTask().ConfigureAwait(false))
            {
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public async Task SkipNextAsync()
    {
        var session = GetSession();
        try { if (session is not null) await session.TrySkipNextAsync(); } catch { }
    }

    /// <summary>
    /// 读取当前媒体时间轴快照（含实时平滑外推位置、总时长、是否支持拖动定位及播放状态）。
    /// 纯内存锁读 + 单调时钟外推，绝不在 UI 线程同步调用 WinRT；无活跃会话或已停止时返回空快照。
    /// </summary>
    public MediaTimelineSnapshot GetTimelineSnapshot()
    {
        var nowUtc = DateTime.UtcNow;
        var nowTick = _clockMs();

        lock (_stateLock)
        {
            if (_disposed || (_session is null && !_syntheticSessionAttached) || !_cachedSessionActive)
                return new MediaTimelineSnapshot(TimeSpan.Zero, TimeSpan.Zero, CanSeek: false, IsPlaying: false);

            var isPlaying = _cachedSessionPlaying;
            if (_netEaseAudioConfirmed)
                return new MediaTimelineSnapshot(TimeSpan.Zero, TimeSpan.Zero, CanSeek: false, IsPlaying: isPlaying);

            var duration = _cachedDuration ?? TimeSpan.Zero;
            if (duration <= TimeSpan.Zero)
                return new MediaTimelineSnapshot(TimeSpan.Zero, TimeSpan.Zero, CanSeek: false, IsPlaying: isPlaying);

            var position = InterpolateSnapshotPositionLocked(
                _cachedTimelineRaw, _cachedTimelineUpdatedUtc, isPlaying, duration, nowUtc, nowTick);

            return new MediaTimelineSnapshot(
                position,
                duration,
                CanSeek: _cachedCanSeekControl && duration > TimeSpan.Zero,
                IsPlaying: isPlaying);
        }
    }

    /// <summary>
    /// 将当前媒体跳转到指定播放位置（自动钳位到 <c>[0, Duration]</c>）。
    /// 先于 WinRT 异步调用设置乐观锚点防进度条弹回，且全部 WinRT 调用在后台线程池执行不卡 UI；
    /// 若跳转失败或异常则仅回滚本次令牌对应的乐观锚点并重发真实快照。
    /// </summary>
    public Task<bool> TrySeekAsync(TimeSpan targetPosition)
        => TrySeekAsync(targetPosition, SeekGeneration);

    internal async Task<bool> TrySeekAsync(TimeSpan targetPosition, long expectedGeneration)
    {
        GlobalSystemMediaTransportControlsSession? session;
        TimeSpan? cachedDuration;
        long optimisticToken = 0;

        lock (_stateLock)
        {
            if (_disposed || _session is null || expectedGeneration != _seekGeneration) return false;
            session = _session;
            cachedDuration = _cachedDuration;

            // 先于 await 分配独占令牌并写入乐观锚点，杜绝并发旧 seek 覆盖较新 seek 或 500ms 定时器弹回旧位置
            optimisticToken = ++_optimisticSeekToken;
            if (cachedDuration is { } preDur && preDur > TimeSpan.Zero)
            {
                var preClamped = ClampPosition(targetPosition, preDur);
                var preTick = _clockMs();
                _optimisticSeekPosition = preClamped;
                _optimisticSeekTickMs = preTick;
                _optimisticSeekBaseRaw = _cachedTimelineRaw;
                _optimisticSeekBaseUpdatedUtc = _cachedTimelineUpdatedUtc;
            }
        }

        void RollbackOptimisticIfOwned()
        {
            if (optimisticToken == 0) return;
            var rolledBack = false;
            lock (_stateLock)
            {
                if (_optimisticSeekToken == optimisticToken)
                {
                    ClearOptimisticSeekLocked();
                    rolledBack = true;
                }
            }
            if (rolledBack) SchedulePublishFromCache();
        }

        try
        {
            // 把同步 WinRT GetPlaybackInfo/GetTimelineProperties 与异步 Seek 全部卸载到线程池，确保 UI 线程零同步 WinRT 阻塞
            var seekPrep = await Task.Run(() =>
            {
                GlobalSystemMediaTransportControlsSessionPlaybackInfo? playback = null;
                try { playback = session.GetPlaybackInfo(); } catch { }

                var status = playback?.PlaybackStatus;
                if (status is null
                    or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed
                    or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped)
                {
                    return (Valid: false, StartTime: TimeSpan.Zero, Duration: TimeSpan.Zero, CurrentRaw: (TimeSpan?)null, UpdatedUtc: DateTime.MinValue);
                }

                GlobalSystemMediaTransportControlsSessionTimelineProperties? timeline = null;
                try { timeline = session.GetTimelineProperties(); } catch { }

                var hasValidTimeline = timeline is not null && timeline.EndTime - timeline.StartTime > TimeSpan.Zero;
                var startTime = hasValidTimeline ? timeline!.StartTime : TimeSpan.Zero;
                var duration = hasValidTimeline
                    ? timeline!.EndTime - timeline!.StartTime
                    : (cachedDuration ?? TimeSpan.Zero);

                if (duration <= TimeSpan.Zero)
                    return (Valid: false, StartTime: TimeSpan.Zero, Duration: TimeSpan.Zero, CurrentRaw: (TimeSpan?)null, UpdatedUtc: DateTime.MinValue);

                TimeSpan? currentRaw = hasValidTimeline
                    ? ClampPosition(timeline!.Position - timeline.StartTime, duration)
                    : null;
                var currentTimelineUpdatedUtc = timeline?.LastUpdatedTime.UtcDateTime ?? DateTime.MinValue;
                return (Valid: true, StartTime: startTime, Duration: duration, CurrentRaw: currentRaw, UpdatedUtc: currentTimelineUpdatedUtc);
            }).ConfigureAwait(false);

            if (!seekPrep.Valid)
            {
                RollbackOptimisticIfOwned();
                return false;
            }

            var duration = seekPrep.Duration;
            var clamped = ClampPosition(targetPosition, duration);

            Task<bool> seek;
            lock (_stateLock)
            {
                if (_disposed || expectedGeneration != _seekGeneration || !ReferenceEquals(_session, session)
                    || _optimisticSeekToken != optimisticToken)
                {
                    if (_optimisticSeekToken == optimisticToken) ClearOptimisticSeekLocked();
                    return false;
                }

                var nowTick = _clockMs();
                _cachedDuration = duration;
                _optimisticSeekPosition = clamped;
                _optimisticSeekTickMs = nowTick;
                _optimisticSeekBaseRaw = seekPrep.CurrentRaw;
                _optimisticSeekBaseUpdatedUtc = seekPrep.UpdatedUtc;

                seek = session.TryChangePlaybackPositionAsync((seekPrep.StartTime + clamped).Ticks).AsTask();
            }

            var ok = await seek.ConfigureAwait(false);

            if (!ok)
            {
                RollbackOptimisticIfOwned();
                LogDiagRateLimited(
                    "seek",
                    $"TryChangePlaybackPositionAsync 返回 false (target={FormatTrackTime(clamped)}/{FormatTrackTime(duration)})",
                    minIntervalMs: 1000);
                return false;
            }

            bool committed;
            lock (_stateLock)
            {
                committed = !_disposed
                    && ReferenceEquals(_session, session)
                    && TryCommitSeekBaselineLocked(
                        expectedGeneration,
                        optimisticToken,
                        clamped,
                        duration,
                        seekPrep.CurrentRaw,
                        seekPrep.UpdatedUtc,
                        _clockMs(),
                        DateTime.UtcNow);
            }

            if (!committed) return false;

            PublishFromCache();
            return true;
        }
        catch (Exception ex)
        {
            RollbackOptimisticIfOwned();
            LogDiagRateLimited("seek", $"TrySeekAsync 异常 ({ex.GetType().Name}): {ex.Message}", minIntervalMs: 1000);
            return false;
        }
    }

    private bool TryCommitSeekBaselineLocked(
        long expectedGeneration,
        long optimisticToken,
        TimeSpan clamped,
        TimeSpan duration,
        TimeSpan? baseRaw,
        DateTime baseUpdatedUtc,
        long nowTick,
        DateTime nowUtc)
    {
        if (expectedGeneration != _seekGeneration || _optimisticSeekToken != optimisticToken)
            return false;

        _cachedDuration = duration;
        _lastReportedPosition = clamped;
        _lastReportedAtUtc = nowUtc;
        _lastReportedTickMs = nowTick;
        _lastValidPosition = clamped;
        _lastValidPositionTickMs = nowTick;
        _timerElapsed = clamped;
        _timerLastTickMs = _timerWasPlaying ? nowTick : 0;
        _timelineBlockedNegativeMs = 0;
        _awaitingPostSeekTimeline = true;
        _postSeekBypassUntilTickMs = nowTick + OptimisticSeekHoldMs + 1500;
        _pipelineCalibrator.InvalidatePending(resetPauseBaseline: true);
        _audioPulse?.SetCalibrationArmed(false);

        _optimisticSeekPosition = clamped;
        _optimisticSeekTickMs = nowTick;
        _optimisticSeekBaseRaw = baseRaw;
        _optimisticSeekBaseUpdatedUtc = baseUpdatedUtc;
        return true;
    }

    internal (long Generation, long Token) BeginSeekTokenForTest(TimeSpan targetPosition, TimeSpan duration)
    {
        lock (_stateLock)
        {
            var token = ++_optimisticSeekToken;
            var clamped = ClampPosition(targetPosition, duration);
            _cachedDuration = duration;
            _optimisticSeekPosition = clamped;
            _optimisticSeekTickMs = _clockMs();
            _optimisticSeekBaseRaw = _cachedTimelineRaw;
            _optimisticSeekBaseUpdatedUtc = _cachedTimelineUpdatedUtc;
            return (_seekGeneration, token);
        }
    }

    internal bool TryCommitSeekBaselineForTest(
        long expectedGeneration,
        long optimisticToken,
        TimeSpan targetPosition,
        TimeSpan duration,
        TimeSpan? baseRaw = null,
        DateTime? baseUpdatedUtc = null)
    {
        lock (_stateLock)
        {
            if (_disposed) return false;
            return TryCommitSeekBaselineLocked(
                expectedGeneration,
                optimisticToken,
                ClampPosition(targetPosition, duration),
                duration,
                baseRaw ?? _cachedTimelineRaw,
                baseUpdatedUtc ?? _cachedTimelineUpdatedUtc,
                _clockMs(),
                DateTime.UtcNow);
        }
    }

    internal void SetLyricsServiceForTest(LyricsService? lyrics)
    {
        LyricsService? old;
        lock (_stateLock)
        {
            if (_disposed) return;
            old = _lyrics;
            _lyrics = lyrics;
            _lyricLines = null;
            _lyricConfigGeneration++;
            TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
        }
        if (!ReferenceEquals(old, lyrics)) old?.Dispose();
    }

    internal (long Generation, bool Playing) GetEarStateForTest()
    {
        lock (_stateLock) return (_earPlaybackGeneration, _cachedSessionPlaying || _timerWasPlaying);
    }

    internal (TimeSpan? CachedDuration, TimeSpan? CommittedDuration, LyricLine[]? CachedLines, long LyricConfigGeneration) GetTrackLyricStateForTest()
    {
        lock (_stateLock) return (_cachedDuration, _committedDuration, _lyricLines, _lyricConfigGeneration);
    }

    internal static TimeSpan ComputeSeekPosition(double fraction, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || double.IsNaN(fraction))
            return TimeSpan.Zero;

        var clampedFraction = Math.Clamp(fraction, 0.0, 1.0);
        var ticks = (long)Math.Round(duration.Ticks * clampedFraction);
        if (ticks <= 0) return TimeSpan.Zero;
        if (ticks >= duration.Ticks) return duration;
        return TimeSpan.FromTicks(ticks);
    }

    internal static string FormatTrackTime(TimeSpan value)
    {
        if (value <= TimeSpan.Zero) return "00:00";

        var totalSeconds = (long)value.TotalSeconds;
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;

        return hours > 0
            ? $"{hours}:{minutes:D2}:{seconds:D2}"
            : $"{minutes:D2}:{seconds:D2}";
    }

    private static TimeSpan ClampPosition(TimeSpan position, TimeSpan duration)
    {
        if (position <= TimeSpan.Zero || duration <= TimeSpan.Zero) return TimeSpan.Zero;
        return position >= duration ? duration : position;
    }

    private static (TimeSpan? Raw, TimeSpan? Duration, DateTime UpdatedUtc) ExtractTimelineMetrics(
        GlobalSystemMediaTransportControlsSessionTimelineProperties? timeline)
    {
        if (timeline is null || timeline.EndTime - timeline.StartTime <= TimeSpan.Zero)
            return (null, null, DateTime.MinValue);

        var duration = timeline.EndTime - timeline.StartTime;
        var raw = timeline.Position - timeline.StartTime;
        if (raw < TimeSpan.Zero) raw = TimeSpan.Zero;
        return (raw, duration, timeline.LastUpdatedTime.UtcDateTime);
    }

    /// <summary>
    /// 恢复播放或启动最近播放条目对应的来源应用并自动续播对应曲目：
    /// 1) 若存在与 <paramref name="item"/> 同源的活跃 SMTC 会话：曲目已匹配时直接续播，
    ///    若网易云停在别的曲目且已知歌曲 ID 则走 <c>orpheus://song/{id}/?autoplay=1</c> 精准切歌播放；
    /// 2) 若播放器已关闭/无匹配会话：网易云已知歌曲 ID 时优先经 <c>orpheus://</c> 拉起，
    ///    否则按 <c>SourceAppId</c> 解析路径安全启动，并在后台等待 SMTC 会话就绪后自动补发播放指令（必要时二次精准定位曲目）。
    /// </summary>
    public async Task<bool> TryResumeOrLaunchAsync(RecentMediaItem? item = null)
    {
        if (_disposed) return false;

        try
        {
            var targetItem = item;
            if (targetItem is null)
            {
                var recent = _recentStore.GetItems();
                var prefIdx = RecentMediaStore.PickPreferredIdleTrackIndex(recent);
                if (prefIdx >= 0 && prefIdx < recent.Count)
                    targetItem = recent[prefIdx];
            }

            var targetAppId = targetItem?.SourceAppId?.Trim() ?? "";
            var ncmSongId = targetItem is not null ? ResolveNetEaseSongId(targetItem) : null;

            GlobalSystemMediaTransportControlsSessionManager? manager;
            GlobalSystemMediaTransportControlsSession? attached;
            lock (_stateLock)
            {
                if (_disposed) return false;
                manager = _manager;
                attached = _session;
            }

            // 1. 优先尝试在当前活跃 SMTC 会话中恢复播放
            if (manager is not null || attached is not null)
            {
                var candidates = CollectResumeCandidates(manager, attached, targetAppId);
                foreach (var session in candidates)
                {
                    if (!string.IsNullOrEmpty(ncmSongId) && targetItem is not null)
                    {
                        var loadedTitle = await TryReadSessionTitleAsync(session).ConfigureAwait(false);
                        if (!IsSameTrackTitle(loadedTitle, targetItem.Title) && TryLaunchNetEaseSongUri(ncmSongId))
                        {
                            await WaitAndEnsureSessionPlayingAsync(manager, targetAppId, targetItem.Title, ncmSongId: null, maxWaitMs: 3_000).ConfigureAwait(false);
                            return true;
                        }
                    }

                    if (await TryResumeSessionAsync(session).ConfigureAwait(false))
                        return true;
                }
            }

            if (string.IsNullOrWhiteSpace(targetAppId) && string.IsNullOrEmpty(ncmSongId))
                return false;

            // 2. 播放器已关闭：优先网易云精准协议拉起，否则按 SourceAppId 安全启动
            var launched = false;
            var launchedViaOrpheus = false;
            if (!string.IsNullOrEmpty(ncmSongId) && IsOrpheusProtocolRegistered())
            {
                launched = await Task.Run(() => TryLaunchNetEaseSongUri(ncmSongId)).ConfigureAwait(false);
                launchedViaOrpheus = launched;
            }

            if (!launched && !string.IsNullOrWhiteSpace(targetAppId))
            {
                launched = await Task.Run(() => TryLaunchSourceApp(targetAppId)).ConfigureAwait(false);
            }

            if (!launched)
                return false;

            // 3. 冷启动完成后自动等待 SMTC 会话注册并补发精准切歌/播放指令，确保“关掉网易云后再点播放也能真正响起来且曲目对应”
            var effectiveAppId = !string.IsNullOrWhiteSpace(targetAppId)
                ? targetAppId
                : (!string.IsNullOrEmpty(ncmSongId) ? "cloudmusic.exe" : "");
            if (manager is not null && !string.IsNullOrWhiteSpace(effectiveAppId))
            {
                WaitAndEnsureSessionPlayingAsync(
                    manager,
                    effectiveAppId,
                    targetItem?.Title,
                    ncmSongId: launchedViaOrpheus || !string.IsNullOrEmpty(ncmSongId) ? ncmSongId : null,
                    maxWaitMs: 10_000)
                    .SafeFireAndForget("Media.WaitAndEnsurePlaying");
            }

            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 恢复或拉起播放器失败: {ex.Message}");
            return false;
        }
    }

    private async Task WaitAndEnsureSessionPlayingAsync(
        GlobalSystemMediaTransportControlsSessionManager? manager,
        string targetAppId,
        string? expectedTitle,
        string? ncmSongId,
        int maxWaitMs)
    {
        if (manager is null || _disposed) return;

        var deadline = Environment.TickCount64 + maxWaitMs;
        var reSentOrpheus = false;
        var playAttempts = 0;

        while (!_disposed && Environment.TickCount64 < deadline)
        {
            await Task.Delay(400).ConfigureAwait(false);
            if (_disposed) return;

            var candidates = CollectResumeCandidates(manager, attached: null, targetAppId);
            if (candidates.Count == 0) continue;

            var session = candidates[0];
            try
            {
                var status = session.GetPlaybackInfo()?.PlaybackStatus;
                var loadedTitle = await TryReadSessionTitleAsync(session).ConfigureAwait(false);

                // 冷启动的网易云有时在 CEF 未就绪时丢掉首条 --webcmd，会话刚上线且曲目不对时补发一次精确协议
                if (!reSentOrpheus
                    && !string.IsNullOrEmpty(ncmSongId)
                    && !string.IsNullOrWhiteSpace(expectedTitle)
                    && !IsSameTrackTitle(loadedTitle, expectedTitle))
                {
                    reSentOrpheus = true;
                    TryLaunchNetEaseSongUri(ncmSongId);
                    await Task.Delay(900).ConfigureAwait(false);
                    continue;
                }

                if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    return;

                if (await TryResumeSessionAsync(session).ConfigureAwait(false))
                {
                    playAttempts++;
                    await Task.Delay(600).ConfigureAwait(false);
                    var after = session.GetPlaybackInfo()?.PlaybackStatus;
                    if (after == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing || playAttempts >= 3)
                        return;
                }
            }
            catch
            {
                // 启动瞬间 WinRT 会话可能尚在初始化，等待下一轮重试
            }
        }
    }

    private static async Task<string?> TryReadSessionTitleAsync(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var props = await session.TryGetMediaPropertiesAsync().AsTask()
                .WaitAsync(WinRtCallTimeout).ConfigureAwait(false);
            return props?.Title?.Trim();
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsSameTrackTitle(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        return string.Equals(
            RecentMediaStore.NormalizeKeyPart(a),
            RecentMediaStore.NormalizeKeyPart(b),
            StringComparison.Ordinal);
    }

    internal static bool IsNetEaseSource(string? sourceAppId, string? sourceAppDisplayName = null)
    {
        var combined = $"{sourceAppId} {sourceAppDisplayName}";
        if (string.IsNullOrWhiteSpace(combined)) return false;
        return combined.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("netease", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("网易云", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ExtractSourceTrackId(string? sourceAppId, string? genre)
    {
        var ncmId = LyricsService.ExtractNcmId(genre);
        if (!string.IsNullOrEmpty(ncmId) && IsNetEaseSource(sourceAppId))
            return $"ncm:{ncmId}";
        return null;
    }

    internal static string? BuildNetEasePlayUri(string? songId)
    {
        if (string.IsNullOrWhiteSpace(songId)) return null;
        var clean = songId.Trim();
        if (clean.Length is 0 or > 20) return null;
        for (var i = 0; i < clean.Length; i++)
        {
            if (clean[i] is < '0' or > '9') return null;
        }
        return $"orpheus://song/{clean}/?autoplay=1";
    }

    /// <summary>
    /// 解析网易云歌曲数字 ID：优先读 <see cref="RecentMediaItem.SourceTrackId"/>（<c>ncm:{id}</c>），
    /// 缺失时只读查询本机 <c>%LOCALAPPDATA%\Netease\CloudMusic\webdata\file\playingList</c> 按规范歌名/艺人匹配。
    /// </summary>
    internal static string? ResolveNetEaseSongId(RecentMediaItem item, string? playingListPathOverride = null)
    {
        if (item is null || !IsNetEaseSource(string.IsNullOrWhiteSpace(item.SourceAppId)
                ? item.SourceAppDisplayName : item.SourceAppId))
            return null;

        if (!string.IsNullOrWhiteSpace(item.SourceTrackId)
            && item.SourceTrackId.StartsWith("ncm:", StringComparison.OrdinalIgnoreCase))
        {
            var digits = item.SourceTrackId[4..].Trim();
            if (BuildNetEasePlayUri(digits) is not null)
                return digits;
        }

        var path = playingListPathOverride;
        if (string.IsNullOrWhiteSpace(path))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData)) return null;
            path = Path.Combine(localAppData, "Netease", "CloudMusic", "webdata", "file", "playingList");
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 2 || info.Length > 16 * 1024 * 1024)
                return null;

            var targetTitle = RecentMediaStore.NormalizeKeyPart(item.Title);
            var targetArtist = RecentMediaStore.NormalizeKeyPart(item.Artist);
            var targetAlbum = RecentMediaStore.NormalizeKeyPart(item.Album);
            if (string.IsNullOrEmpty(targetTitle)) return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = System.Text.Json.JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("list", out var listProp)
                || listProp.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return null;
            }

            string? bestId = null;
            int bestScore = -1;
            foreach (var entry in listProp.EnumerateArray())
            {
                if (entry.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("track", out var track) || track.ValueKind != System.Text.Json.JsonValueKind.Object)
                    continue;
                if (!track.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != System.Text.Json.JsonValueKind.String)
                    continue;

                var candTitle = RecentMediaStore.NormalizeKeyPart(nameProp.GetString());
                if (!string.Equals(candTitle, targetTitle, StringComparison.Ordinal))
                    continue;

                string? candId = null;
                if (track.TryGetProperty("id", out var tidProp))
                {
                    candId = tidProp.ValueKind == System.Text.Json.JsonValueKind.String
                        ? tidProp.GetString()
                        : tidProp.ValueKind == System.Text.Json.JsonValueKind.Number
                            ? tidProp.GetRawText()
                            : null;
                }
                if (string.IsNullOrEmpty(candId) && entry.TryGetProperty("id", out var eidProp))
                {
                    candId = eidProp.ValueKind == System.Text.Json.JsonValueKind.String
                        ? eidProp.GetString()
                        : eidProp.ValueKind == System.Text.Json.JsonValueKind.Number
                            ? eidProp.GetRawText()
                            : null;
                }

                if (BuildNetEasePlayUri(candId) is null)
                    continue;

                // 历史中没有曲号时，也不能用旧专辑的同名曲目重新补回错误 ID。
                // 元数据不全的老歌单仍可使用，但优先选有匹配依据的版本。
                int score = 0;
                if (targetAlbum.Length > 0 && track.TryGetProperty("album", out var album)
                    && album.ValueKind == JsonValueKind.Object && album.TryGetProperty("name", out var albumName)
                    && albumName.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(albumName.GetString()))
                {
                    if (RecentMediaStore.NormalizeKeyPart(albumName.GetString()) != targetAlbum) continue;
                    score++;
                }
                if (item.DurationSeconds is > 0 && track.TryGetProperty("duration", out var duration)
                    && duration.ValueKind == JsonValueKind.Number && duration.TryGetDouble(out var ms) && ms > 0)
                {
                    if (RecentMediaStore.DurationChanged(item.DurationSeconds, ms / 1000)) continue;
                    score++;
                }

                if (targetArtist.Length > 0 && track.TryGetProperty("artists", out var artistsProp)
                    && artistsProp.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    bool knownArtist = false, artistMatches = false;
                    foreach (var art in artistsProp.EnumerateArray())
                    {
                        if (art.ValueKind == System.Text.Json.JsonValueKind.Object
                            && art.TryGetProperty("name", out var an)
                            && an.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            var candArt = RecentMediaStore.NormalizeKeyPart(an.GetString());
                            if (string.IsNullOrEmpty(candArt)) continue;
                            knownArtist = true;
                            if (targetArtist.Contains(candArt, StringComparison.Ordinal)
                                || candArt.Contains(targetArtist, StringComparison.Ordinal))
                            {
                                artistMatches = true;
                                break;
                            }
                        }
                    }
                    if (knownArtist && !artistMatches) continue;
                    if (artistMatches) score += 4;
                }
                if (score > bestScore)
                {
                    bestId = candId!.Trim();
                    bestScore = score;
                }
            }

            return bestId;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsOrpheusProtocolRegistered()
    {
        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Classes\orpheus\shell\open\command");
            if (!string.IsNullOrWhiteSpace(hkcu?.GetValue(null) as string)) return true;
            using var hklm = Registry.LocalMachine.OpenSubKey(@"Software\Classes\orpheus\shell\open\command");
            return !string.IsNullOrWhiteSpace(hklm?.GetValue(null) as string);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryLaunchNetEaseSongUri(string songId)
    {
        var uri = BuildNetEasePlayUri(songId);
        if (uri is null) return false;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<GlobalSystemMediaTransportControlsSession> CollectResumeCandidates(
        GlobalSystemMediaTransportControlsSessionManager? manager,
        GlobalSystemMediaTransportControlsSession? attached,
        string targetAppId)
    {
        var result = new List<GlobalSystemMediaTransportControlsSession>();
        var hasTargetApp = !string.IsNullOrWhiteSpace(targetAppId);

        void TryAdd(GlobalSystemMediaTransportControlsSession? session)
        {
            if (session is null) return;
            foreach (var existing in result)
            {
                if (ReferenceEquals(existing, session)) return;
            }

            try
            {
                var status = session.GetPlaybackInfo()?.PlaybackStatus;
                if (status is null or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed)
                    return;

                if (hasTargetApp && !MatchesSessionForResume(session.SourceAppUserModelId, targetAppId))
                    return;

                result.Add(session);
            }
            catch { }
        }

        TryAdd(attached);

        if (manager is not null)
        {
            try { TryAdd(manager.GetCurrentSession()); } catch { }
            try
            {
                var sessions = manager.GetSessions();
                if (sessions is not null)
                {
                    foreach (var s in sessions) TryAdd(s);
                }
            }
            catch { }
        }

        return result;
    }

    private Task<bool> TryResumeSessionAsync(GlobalSystemMediaTransportControlsSession session)
    {
        var generation = SeekGeneration;
        return TryResumePlaybackAsync(
            () => session.GetPlaybackInfo()?.PlaybackStatus,
            () => session.TryPlayAsync().AsTask(),
            () => session.TryTogglePlayPauseAsync().AsTask(),
            () => !IsDisposed && generation == SeekGeneration);
    }

    internal static async Task<bool> TryResumePlaybackAsync(
        Func<PlaybackStatus?> readStatus, Func<Task<bool>> play, Func<Task<bool>> toggle, Func<bool> stillCurrent)
    {
        try
        {
            if (!stillCurrent()) return false;
            var status = readStatus();
            if (status == PlaybackStatus.Playing) return true;
            if (status is null or PlaybackStatus.Closed) return false;
            if (await play().ConfigureAwait(false)) return true;

            // Play 等待期间用户可能手动恢复或切换播放器。只对同一会话的最新暂停状态兜底。
            if (!stillCurrent()) return false;
            var latest = readStatus();
            if (latest == PlaybackStatus.Playing) return true;
            return latest == PlaybackStatus.Paused && stillCurrent() && await toggle().ConfigureAwait(false);
        }
        catch { return false; }
    }

    /// <summary>判断实时 SMTC 会话的 AppId 是否与目标历史条目的来源应用匹配。</summary>
    internal static bool MatchesSessionForResume(string? sessionAppId, string? targetAppId)
    {
        if (string.IsNullOrWhiteSpace(sessionAppId) || string.IsNullOrWhiteSpace(targetAppId))
            return false;

        if (MediaSessionPick.IsSameSource(sessionAppId, targetAppId))
            return true;

        var d1 = RecentMediaStore.ResolveSourceAppDisplayName(sessionAppId);
        var d2 = RecentMediaStore.ResolveSourceAppDisplayName(targetAppId);
        return !string.IsNullOrEmpty(d1)
            && string.Equals(d1, d2, StringComparison.OrdinalIgnoreCase);
    }

    internal readonly record struct LaunchPlan(
        string FileName,
        string? Argument,
        string? WorkingDirectory,
        bool UseShellExecute);

    /// <summary>
    /// 将 SMTC <c>SourceAppId</c> 解析为安全的启动方案（纯逻辑可注入依赖，便于离线单测）。
    /// 支持：绝对 exe 路径、KnownFolder <c>{GUID}\...</c> 路径、Packaged AUMID（含 <c>!</c>）、
    /// App Paths 注册表、常见播放器默认路径、开始菜单快捷方式及已注册短 AUMID（如 MSEdge / Chrome）。
    /// </summary>
    internal static LaunchPlan? ResolveLaunchPlan(
        string? sourceAppId,
        Func<string, bool>? fileExists = null,
        Func<Guid, string?>? resolveKnownFolder = null,
        Func<string, string?>? lookupAppPath = null,
        Func<string, string?>? lookupStartMenuShortcut = null)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId)) return null;

        var raw = sourceAppId.Trim().Trim('"');
        if (raw.Length == 0 || raw.IndexOfAny(['\r', '\n', '\0']) >= 0) return null;

        var exists = fileExists ?? File.Exists;
        var knownFolder = resolveKnownFolder ?? ResolveKnownFolderPath;
        var appPathLookup = lookupAppPath ?? LookupAppPathRegistry;
        var shortcutLookup = lookupStartMenuShortcut ?? LookupStartMenuShortcut;

        // SourceAppId 来自任意进程的 SMTC 会话：所有 exe 方案都必须是本地盘符绝对路径，
        // 拒绝 UNC/网络路径（\\host\share、//host、\\?\UNC\…），避免点击时触发 SMB/NTLM 认证与远程启动
        static LaunchPlan? ExePlan(string path)
            => IsSafeLocalExePath(path)
                ? new LaunchPlan(path, null, Path.GetDirectoryName(path), UseShellExecute: true)
                : null;

        // 1. 直接绝对 exe 路径（如 D:\Apps\VLC\vlc.exe）
        if (Path.IsPathRooted(raw))
        {
            if (raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && exists(raw))
            {
                return ExePlan(raw);
            }
            return null;
        }

        // 2. KnownFolder GUID 路径（如 {6D809377-6AF0-444B-8957-A3773F02200E}\NetEase\CloudMusic\cloudmusic.exe）
        if (raw.StartsWith('{'))
        {
            var resolved = TryExpandKnownFolderPath(raw, knownFolder);
            if (!string.IsNullOrEmpty(resolved)
                && resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && exists(resolved))
            {
                return ExePlan(resolved);
            }

            // 路径对应文件被移走时，尝试按文件名走后续查找（如重装到别的盘）
            var fallbackFile = Path.GetFileName(raw);
            if (!string.IsNullOrEmpty(fallbackFile) && fallbackFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var found = TryLocateExeByName(fallbackFile, exists, appPathLookup, shortcutLookup);
                if (found is not null)
                    return ExePlan(found);
            }
            return null;
        }

        // 3. Packaged UWP / Store / MSIX AUMID（包含 '!'）
        if (raw.Contains('!'))
        {
            return IsSafeAppsFolderAumid(raw)
                ? new LaunchPlan("explorer.exe", $@"shell:AppsFolder\{raw}", null, UseShellExecute: false)
                : null;
        }

        // 4. 已知别名或裸 exe 名（如 cloudmusic.exe / Spotify.exe / MSEdge / Chrome）
        foreach (var candidateExe in GetCandidateExeNames(raw))
        {
            var found = TryLocateExeByName(candidateExe, exists, appPathLookup, shortcutLookup);
            if (found is not null)
            {
                return ExePlan(found);
            }
        }

        // 5. 已注册的知名短 AUMID 兜底（如 MSEdge / Chrome）
        if (IsKnownShortAppsFolderId(raw) && IsSafeAppsFolderAumid(raw))
        {
            return new LaunchPlan("explorer.exe", $@"shell:AppsFolder\{raw}", null, UseShellExecute: false);
        }

        return null;
    }

    /// <summary>
    /// 纯字符串校验：仅接受 <c>X:\...\*.exe</c> 形式的本地盘符绝对路径。
    /// 拒绝 UNC（<c>\\</c>、<c>//</c>）、设备/长路径前缀（<c>\\?\</c>、<c>\\.\</c>，含 <c>\\?\UNC\</c>）、相对路径与非 exe。
    /// </summary>
    internal static bool IsSafeLocalExePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.Length < 4 || path.IndexOfAny(['\r', '\n', '\0', '"']) >= 0) return false;
        if (!char.IsAsciiLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/')) return false;
        // 盘符之后不应再出现 UNC/设备前缀或备用数据流（如 C:\x.exe:ads）
        if (path.IndexOf(':', 2) >= 0) return false;
        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>运行时再确认：本地固定盘上真实存在的 exe（可移动盘/网络映射盘/光驱一律拒绝）。</summary>
    private static bool IsLaunchableLocalExe(string path)
    {
        if (!IsSafeLocalExePath(path)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            if (!IsSafeLocalExePath(full)) return false;
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return false;
            if (new DriveInfo(root).DriveType != DriveType.Fixed) return false;
            return File.Exists(full);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryLaunchSourceApp(string sourceAppId)
    {
        var plan = ResolveLaunchPlan(sourceAppId);
        if (plan is null) return false;

        // exe 方案在 Process.Start 前再校验一次（explorer.exe + AppsFolder AUMID 方案不受影响）
        if (plan.Value.UseShellExecute && !IsLaunchableLocalExe(plan.Value.FileName))
        {
            System.Diagnostics.Debug.WriteLine($"[media] 拒绝启动非本地 exe: {plan.Value.FileName}");
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(plan.Value.FileName)
            {
                UseShellExecute = plan.Value.UseShellExecute,
            };

            if (!string.IsNullOrWhiteSpace(plan.Value.WorkingDirectory))
                psi.WorkingDirectory = plan.Value.WorkingDirectory;

            if (!string.IsNullOrWhiteSpace(plan.Value.Argument))
                psi.ArgumentList.Add(plan.Value.Argument);

            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 启动播放器失败 ({sourceAppId}): {ex.Message}");
            return false;
        }
    }

    private static string? TryExpandKnownFolderPath(string raw, Func<Guid, string?> resolveKnownFolder)
    {
        var closeBrace = raw.IndexOf('}');
        if (closeBrace <= 1 || closeBrace + 1 >= raw.Length) return null;

        var guidText = raw[1..closeBrace];
        if (!Guid.TryParse(guidText, out var folderId)) return null;

        var tail = raw[(closeBrace + 1)..].TrimStart('\\', '/');
        if (string.IsNullOrWhiteSpace(tail) || tail.Contains("..", StringComparison.Ordinal))
            return null;

        var baseDir = resolveKnownFolder(folderId);
        if (string.IsNullOrWhiteSpace(baseDir)) return null;

        try
        {
            return Path.Combine(baseDir, tail);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryLocateExeByName(
        string exeName,
        Func<string, bool> fileExists,
        Func<string, string?> lookupAppPath,
        Func<string, string?> lookupStartMenuShortcut)
    {
        if (string.IsNullOrWhiteSpace(exeName)) return null;

        // 1) Windows App Paths 注册表
        var fromReg = lookupAppPath(exeName);
        if (!string.IsNullOrWhiteSpace(fromReg) && fileExists(fromReg))
            return fromReg;

        // 2) 常见播放器标准安装目录
        foreach (var candidate in GetKnownInstallCandidates(exeName))
        {
            if (fileExists(candidate)) return candidate;
        }

        // 3) 开始菜单快捷方式目标解析（兼容用户装在 D:\Apps 等自定义路径的程序）
        var fromStartMenu = lookupStartMenuShortcut(exeName);
        if (!string.IsNullOrWhiteSpace(fromStartMenu) && fileExists(fromStartMenu))
            return fromStartMenu;

        return null;
    }

    private static IReadOnlyList<string> GetCandidateExeNames(string sourceAppId)
    {
        var lower = sourceAppId.ToLowerInvariant();
        if (lower.Contains("cloudmusic") || lower.Contains("netease") || lower.Contains("inflink"))
            return ["cloudmusic.exe"];
        if (lower.Contains("spotify"))
            return ["Spotify.exe"];
        if (lower.Contains("qqmusic"))
            return ["QQMusic.exe"];
        if (lower.Contains("kugou"))
            return ["KuGou.exe"];
        if (lower.Contains("kwmusic") || lower.Contains("kuwo"))
            return ["kwmusic.exe"];
        if (lower.Contains("msedge") || lower.Contains("microsoftedge"))
            return ["msedge.exe"];
        if (lower.Contains("chrome") && !lower.Contains("edge"))
            return ["chrome.exe"];
        if (lower.Contains("firefox"))
            return ["firefox.exe"];
        if (lower.Contains("brave"))
            return ["brave.exe"];
        if (lower.Contains("vlc"))
            return ["vlc.exe"];
        if (lower.Contains("potplayer"))
            return ["PotPlayerMini64.exe", "PotPlayerMini.exe", "PotPlayer64.exe"];
        if (lower.Contains("bilibili"))
            return ["bilibili.exe"];
        if (lower.Contains("yesplaymusic"))
            return ["YesPlayMusic.exe"];
        if (lower.Contains("lx-music"))
            return ["lx-music-desktop.exe"];
        if (lower.Contains("foobar2000"))
            return ["foobar2000.exe"];
        if (lower.Contains("musicbee"))
            return ["MusicBee.exe"];

        var file = Path.GetFileName(sourceAppId);
        if (!string.IsNullOrWhiteSpace(file)
            && file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && file.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
        {
            return [file];
        }

        return [];
    }

    private static IEnumerable<string> GetKnownInstallCandidates(string exeName)
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (exeName.Equals("cloudmusic.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "NetEase", "CloudMusic", "cloudmusic.exe");
            if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, "NetEase", "CloudMusic", "cloudmusic.exe");
            if (!string.IsNullOrEmpty(local)) yield return Path.Combine(local, "NetEase", "CloudMusic", "cloudmusic.exe");
        }
        else if (exeName.Equals("Spotify.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(roaming)) yield return Path.Combine(roaming, "Spotify", "Spotify.exe");
            if (!string.IsNullOrEmpty(local)) yield return Path.Combine(local, "Microsoft", "WindowsApps", "Spotify.exe");
        }
        else if (exeName.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe");
            if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe");
        }
        else if (exeName.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe");
            if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe");
            if (!string.IsNullOrEmpty(local)) yield return Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe");
        }
        else if (exeName.Equals("QQMusic.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, "Tencent", "QQMusic", "QQMusic.exe");
            if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "Tencent", "QQMusic", "QQMusic.exe");
        }
        else if (exeName.Equals("vlc.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "VideoLAN", "VLC", "vlc.exe");
            if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, "VideoLAN", "VLC", "vlc.exe");
        }
        else if (exeName.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "Mozilla Firefox", "firefox.exe");
            if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, "Mozilla Firefox", "firefox.exe");
        }
    }

    private static bool IsKnownShortAppsFolderId(string raw)
        => raw.Equals("MSEdge", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("Chrome", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSafeAppsFolderAumid(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 256) return false;
        if (raw.Contains("..", StringComparison.Ordinal)) return false;

        foreach (var c in raw)
        {
            if (!(char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or '!'))
                return false;
        }

        return true;
    }

    private static string? LookupAppPathRegistry(string exeName)
    {
        var subKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = root.OpenSubKey(subKey);
                if (key?.GetValue(null) is string value && !string.IsNullOrWhiteSpace(value))
                {
                    var trimmed = value.Trim().Trim('"');
                    if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        return trimmed;
                }
            }
            catch { }
        }
        return null;
    }

    private static string? LookupStartMenuShortcut(string exeName)
    {
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
        ];

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    var lnkName = Path.GetFileNameWithoutExtension(lnk);
                    if (lnkName.Contains("uninstall", StringComparison.OrdinalIgnoreCase)
                        || lnkName.Contains("卸载", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var target = TryReadShortcutTarget(lnk);
                    if (string.IsNullOrWhiteSpace(target)) continue;

                    if (string.Equals(Path.GetFileName(target), exeName, StringComparison.OrdinalIgnoreCase))
                        return target;
                }
            }
            catch { }
        }

        return null;
    }

    private static string? ResolveKnownFolderPath(Guid folderId)
    {
        var id = folderId;
        IntPtr ptr = IntPtr.Zero;
        try
        {
            var hr = SHGetKnownFolderPath(in id, 0, IntPtr.Zero, out ptr);
            return hr == 0 && ptr != IntPtr.Zero ? Marshal.PtrToStringUni(ptr) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero) Marshal.FreeCoTaskMem(ptr);
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(
        in Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    private static string? TryReadShortcutTarget(string linkPath)
    {
        try
        {
            var link = (IShellLinkW)new ShellLink();
            ((IPersistFile)link).Load(linkPath, 0);

            var buffer = new char[260];
            link.GetPath(buffer, buffer.Length, IntPtr.Zero, 4);

            var end = Array.IndexOf(buffer, '\0');
            var path = new string(buffer, 0, end < 0 ? buffer.Length : end).Trim();
            return string.IsNullOrEmpty(path) ? null : path;
        }
        catch
        {
            return null;
        }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport,
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown),
     Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszFile,
            int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] pszIconPath,
            int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport,
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown),
     Guid("0000010B-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName,
            [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    // 两个事件都走同一条复选路径：会话集合变了、或系统认为的"当前"变了，
    // 都要重新挑一次。故意不 await —— 事件回调里 await 会把 WinRT 的事件线程占住。
    private void OnCurrentSessionChanged(
        GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        if (IsDisposed) return;
        _ = AttachBestAsync(sender);
    }

    private void OnSessionsChanged(
        GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        if (IsDisposed) return;
        _ = AttachBestAsync(sender);
    }

    /// <summary>复选一次并接管。<see cref="_pickGate"/> + pending 标志保证既不并发踩踏也不丢失事件。</summary>
    private async Task AttachBestAsync(GlobalSystemMediaTransportControlsSessionManager manager)
    {
        if (IsDisposed) return;

        Interlocked.Exchange(ref _repickPending, 1);
        if (!await _pickGate.WaitAsync(0).ConfigureAwait(false)) return;

        try
        {
            while (Interlocked.Exchange(ref _repickPending, 0) == 1)
            {
                if (IsDisposed) return;

                var picked = await PickSessionAsync(manager).ConfigureAwait(false);
                if (IsDisposed) return;

                var current = GetSession();
                if (!ReferenceEquals(picked, current))
                {
                    AttachSession(picked);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 复选失败: {ex.Message}");
            LogDiagRateLimited("pick", $"复选失败 ({ex.GetType().Name}): {ex.Message}");
        }
        finally
        {
            _pickGate.Release();
            if (!IsDisposed && Volatile.Read(ref _repickPending) == 1)
            {
                _ = AttachBestAsync(manager);
            }
        }
    }

    internal static int MatchCurrentIndex(
        IReadOnlyList<(string AppId, int PlaybackStatus, string? Title, bool IsRef)> candidates,
        string? currentAppId,
        int currentStatus,
        string? currentTitle)
    {
        // 1. 优先跨全列表匹配引用相等
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].IsRef) return i;
        }

        if (string.IsNullOrEmpty(currentAppId)) return -1;

        var statusAndTitleMatch = -1;
        var statusMatch = -1;
        var appIdMatch = -1;

        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (!string.Equals(c.AppId, currentAppId, StringComparison.OrdinalIgnoreCase)) continue;

            if (appIdMatch < 0) appIdMatch = i;

            if (c.PlaybackStatus == currentStatus)
            {
                if (statusMatch < 0) statusMatch = i;

                if (!string.IsNullOrWhiteSpace(currentTitle)
                    && string.Equals(c.Title, currentTitle, StringComparison.Ordinal))
                {
                    statusAndTitleMatch = i;
                    break;
                }
            }
        }

        return statusAndTitleMatch >= 0 ? statusAndTitleMatch
            : statusMatch >= 0 ? statusMatch
            : appIdMatch;
    }

    /// <summary>
    /// 挑一个会话接管。判据在 <see cref="MediaSessionPick"/> 里（纯函数，有自检），
    /// 这里只负责把 WinRT 会话读成它要的特征、再把结论映射回真会话。
    ///
    /// 单个会话读属性失败就当它"什么都没有"，不能让一个正在消失的会话把整条链路带崩。
    /// </summary>
    private async Task<GlobalSystemMediaTransportControlsSession?> PickSessionAsync(
        GlobalSystemMediaTransportControlsSessionManager manager)
    {
        var ignoreBrowser = IgnoreBrowserMedia;
        try
        {
            var rawSessions = manager.GetSessions();
            var current = manager.GetCurrentSession();
            if (current is not null && ShouldIgnoreSessionSource(current.SourceAppUserModelId, ignoreBrowser))
            {
                current = null;
            }

            List<GlobalSystemMediaTransportControlsSession> sessions;
            if (ignoreBrowser)
            {
                sessions = new List<GlobalSystemMediaTransportControlsSession>(rawSessions.Count);
                for (var i = 0; i < rawSessions.Count; i++)
                {
                    var candidate = rawSessions[i];
                    string? appId = null;
                    try { appId = candidate.SourceAppUserModelId; } catch { }
                    if (!IsBrowserSource(appId))
                        sessions.Add(candidate);
                }
            }
            else
            {
                sessions = [.. rawSessions];
            }

            if (sessions.Count == 0)
            {
                DebugSessionPick = ignoreBrowser && rawSessions.Count > 0
                    ? $"{rawSessions.Count}sess/browser-ignored"
                    : "0sess/trust";
                return null;
            }

            // 只有一个（绝大多数情况）就没什么可挑的，直接沿用系统的判断（若系统未选定则取该会话）。
            // 顺带省掉 N 次 TryGetMediaPropertiesAsync
            if (sessions.Count == 1)
            {
                DebugSessionPick = ignoreBrowser && rawSessions.Count != 1
                    ? $"1/{rawSessions.Count}sess/filtered"
                    : "1sess/trust";
                return current ?? sessions[0];
            }

            var currentId = current?.SourceAppUserModelId;
            var currentStatus = -1;
            string? currentTitle = null;
            if (current is not null)
            {
                try { currentStatus = (int)(current.GetPlaybackInfo()?.PlaybackStatus ?? 0); } catch { }
                try
                {
                    var curProps = await current.TryGetMediaPropertiesAsync().AsTask()
                        .WaitAsync(TimeSpan.FromMilliseconds(1000)).ConfigureAwait(false);
                    currentTitle = curProps?.Title?.Trim();
                }
                catch { }
            }

            // 并发读取各会话属性并设 1s 超时，防止单个卡住的浏览器/第三方会话阻塞选歌与开播
            var probeTasks = new Task<(MediaSessionInfo Info, (string AppId, int PlaybackStatus, string? Title, bool IsRef) Candidate)>[sessions.Count];
            for (var i = 0; i < sessions.Count; i++)
            {
                var idx = i;
                var s = sessions[idx];
                probeTasks[idx] = ProbeSessionAsync(idx, s, current);
            }

            var probed = await Task.WhenAll(probeTasks).ConfigureAwait(false);
            var infos = new List<MediaSessionInfo>(probed.Length);
            var candidates = new List<(string AppId, int PlaybackStatus, string? Title, bool IsRef)>(probed.Length);
            foreach (var item in probed)
            {
                infos.Add(item.Info);
                candidates.Add(item.Candidate);
            }

            var currentIndex = current is not null
                ? MatchCurrentIndex(candidates, currentId, currentStatus, currentTitle)
                : -1;

            var pick = MediaSessionPick.Choose(infos, currentIndex);

            // 探针要能看出"系统给的是哪个、我们改成了哪个、依据是什么"。
            // 只报结论的话，挑错时根本无从判断是判据错了还是特征读错了
            DebugSessionPick = $"{sessions.Count}sess/cur{currentIndex}/pick{pick}/"
                + string.Concat(infos.Select(x => MediaSessionPick.Score(x).ToString("X1")));

            return pick >= 0 ? sessions[pick] : (current ?? sessions[0]);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 会话选取失败，回落 GetCurrentSession: {ex.Message}");
            DebugSessionPick = $"fail/{ex.GetType().Name}";
            try
            {
                var fallback = manager.GetCurrentSession();
                return fallback is not null && ShouldIgnoreSessionSource(fallback.SourceAppUserModelId, ignoreBrowser)
                    ? null
                    : fallback;
            }
            catch
            {
                return null;
            }
        }
    }

    internal static bool HasPositiveTimelineDuration(TimeSpan startTime, TimeSpan endTime)
        => endTime - startTime > TimeSpan.Zero;

    private static async Task<(MediaSessionInfo Info, (string AppId, int PlaybackStatus, string? Title, bool IsRef) Candidate)>
        ProbeSessionAsync(
            int index,
            GlobalSystemMediaTransportControlsSession session,
            GlobalSystemMediaTransportControlsSession? current)
    {
        var appId = session.SourceAppUserModelId ?? "";
        var isRef = current is not null && ReferenceEquals(session, current);

        bool hasTimeline = false, hasGenre = false, hasTitle = false;
        var pbStatus = -1;
        string? title = null;

        try
        {
            var tl = session.GetTimelineProperties();
            hasTimeline = tl is not null && HasPositiveTimelineDuration(tl.StartTime, tl.EndTime);

            try { pbStatus = (int)(session.GetPlaybackInfo()?.PlaybackStatus ?? 0); } catch { }

            var props = await session.TryGetMediaPropertiesAsync().AsTask()
                .WaitAsync(TimeSpan.FromMilliseconds(1000)).ConfigureAwait(false);
            title = props?.Title?.Trim();
            hasTitle = !string.IsNullOrWhiteSpace(title);
            hasGenre = props?.Genres is { Count: > 0 };
        }
        catch { /* 会话正在消失或响应超时，按当前已知字段计分 */ }

        var isPlaying = pbStatus == (int)GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        return (
            new MediaSessionInfo(index, appId, hasTimeline, hasGenre, hasTitle, isPlaying),
            (appId, pbStatus, title, isRef));
    }

    /// <summary>
    /// 会话选取的调试状态：几个会话、系统认为哪个是当前、我们挑了哪个、各自的评分。
    /// 不加 #if DEBUG —— "进度条/歌词忽有忽无"在界面上就是个玄学现象，
    /// 而它最可能的原因恰恰是挑错了会话，线上也需要能问出来。
    /// </summary>
    internal static string DebugSessionPick = "-";

    private void ClearOptimisticSeekLocked()
    {
        _optimisticSeekPosition = null;
        _optimisticSeekTickMs = 0;
        _optimisticSeekBaseRaw = null;
        _optimisticSeekBaseUpdatedUtc = DateTime.MinValue;
    }

    private bool ShouldRetainArtworkBytesLocked(string sourceAppId, bool hasRealTitle)
        => !_currentTrackRecorded
           && !_suppressCurrentTrackRecordUntilChange
           && hasRealTitle
           && !ShouldIgnoreSessionSource(sourceAppId, _ignoreBrowserMedia);

    private void ClearCachedArtworkLocked()
    {
        _cachedArtwork = null;
        _cachedArtworkBytes = null;
        _cachedAccent = null;
        _cachedThumbnailHash = "";
    }

    private void ApplyArtworkOutcomeLocked(ArtworkOutcome outcome, bool retainBytes)
    {
        if (outcome.Cleared)
        {
            ClearCachedArtworkLocked();
            _staleTrackThumbHash = "";
        }
        else if (outcome.Updated)
        {
            _cachedThumbnailHash = outcome.Hash!;
            _staleTrackThumbHash = "";
            _cachedArtwork = outcome.Image;
            _cachedArtworkBytes = retainBytes ? outcome.Bytes : null;
            _cachedAccent = outcome.Accent;
        }
    }

    private void ApplyLateArtworkLocked(
        ArtworkOutcome outcome,
        bool hasRealTitle,
        out bool shouldUpdateRecentArt,
        out long writeGen,
        out long writeEpoch)
    {
        var retainBytes = ShouldRetainArtworkBytesLocked(_cachedSourceAppId, hasRealTitle);
        ApplyArtworkOutcomeLocked(outcome, retainBytes);
        shouldUpdateRecentArt = outcome.Updated
            && _currentTrackRecorded
            && !_suppressCurrentTrackRecordUntilChange
            && hasRealTitle
            && !ShouldIgnoreSessionSource(_cachedSourceAppId, _ignoreBrowserMedia)
            && outcome.Bytes is { Length: > 0 };
        writeGen = Interlocked.Read(ref _recentWriteGeneration);
        writeEpoch = _recentStore.CurrentWriteEpoch;
    }

    internal bool HasCachedArtworkBytesForTest
    {
        get { lock (_stateLock) return _cachedArtworkBytes is { Length: > 0 }; }
    }

    internal bool HasCachedArtworkImageForTest
    {
        get { lock (_stateLock) return _cachedArtwork is not null; }
    }

    internal void CommitTrackForTest(
        string title,
        string artist,
        string sourceAppId,
        bool isPlaying,
        byte[]? artworkBytes = null,
        ImageSource? artworkImage = null,
        Color? accent = null)
    {
        var hasRealTitle = !string.IsNullOrWhiteSpace(title);
        bool shouldRecord;
        bool shouldUpdateArt;
        byte[]? artBytesToRecord;
        Color? accentToRecord;
        long seekGen;
        long writeGen;
        long writeEpoch;

        lock (_stateLock)
        {
            var prevTitle = _cachedTitle;
            var prevArtist = _cachedArtist;
            var prevHasRealTitle = _cachedHasRealTitle;
            var trackChanged = !string.Equals(prevTitle, title, StringComparison.Ordinal)
                || (hasRealTitle && !prevHasRealTitle)
                || (!string.IsNullOrWhiteSpace(prevArtist) && !string.IsNullOrWhiteSpace(artist)
                    && !string.Equals(prevArtist, artist, StringComparison.Ordinal));

            _cachedTitle = title;
            _cachedArtist = artist;
            _cachedSearchArtist = artist;
            _cachedAlbum = "";
            _cachedSourceAppId = sourceAppId;
            _cachedGenre = "";
            _cachedHasRealTitle = hasRealTitle;
            _cachedSessionPlaying = isPlaying;

            if (trackChanged)
            {
                _seekGeneration++;
                _currentTrackRecorded = false;
                _suppressCurrentTrackRecordUntilChange = false;
                if (artworkBytes is null && artworkImage is null) ClearCachedArtworkLocked();
            }

            if (artworkBytes is { Length: > 0 } || artworkImage is not null)
            {
                _cachedArtwork = artworkImage;
                _cachedAccent = accent;
            }

            CommitRecentTrackDecisionLocked(
                sourceAppId,
                hasRealTitle,
                isPlaying,
                prevTitle,
                prevArtist,
                prevHasRealTitle,
                title,
                artist,
                durationChanged: false,
                trackDuration: null,
                freshArtBytes: artworkBytes,
                freshArtAccent: accent,
                out shouldRecord,
                out shouldUpdateArt,
                out _,
                out artBytesToRecord,
                out accentToRecord);

            seekGen = _seekGeneration;
            writeGen = Interlocked.Read(ref _recentWriteGeneration);
            writeEpoch = _recentStore.CurrentWriteEpoch;
        }

        if (shouldRecord)
        {
            EnqueueRecentTrackRecord(
                title, artist, "", sourceAppId, artBytesToRecord, RecentMediaStore.FormatAccentHex(accentToRecord),
                expectedGeneration: writeGen, expectedEpoch: writeEpoch);
        }
        else if (shouldUpdateArt)
        {
            EnqueueRecentArtworkUpdate(
                seekGen, title, artist, artBytesToRecord, accentToRecord, DateTimeOffset.UtcNow, writeGen, writeEpoch);
        }
    }

    internal void SimulateResumeTickForTest()
    {
        bool shouldRecord;
        string title;
        string artist;
        string album;
        string sourceAppId;
        string genre;
        byte[]? artBytes;
        string? accentHex;
        long writeGen;
        long writeEpoch;

        lock (_stateLock)
        {
            _cachedSessionPlaying = true;
            title = _cachedTitle;
            artist = _cachedArtist;
            album = _cachedAlbum;
            sourceAppId = _cachedSourceAppId;
            genre = _cachedGenre;
            writeGen = Interlocked.Read(ref _recentWriteGeneration);
            writeEpoch = _recentStore.CurrentWriteEpoch;
            shouldRecord = TryTakeResumeRecordLocked(
                isPlaying: true,
                title,
                artist,
                sourceAppId,
                _cachedAccent,
                out artBytes,
                out accentHex);
        }

        if (shouldRecord)
        {
            EnqueueRecentTrackRecord(
                title, artist, album, sourceAppId, artBytes, accentHex,
                sourceTrackId: ExtractSourceTrackId(sourceAppId, genre),
                expectedGeneration: writeGen, expectedEpoch: writeEpoch);
        }
    }

    internal void SimulateLateArtworkForTest(byte[] bytes, ImageSource? image, Color? accent)
    {
        bool shouldUpdateRecentArt;
        long seekGen;
        long writeGen;
        long writeEpoch;
        string title;
        string artist;

        lock (_stateLock)
        {
            title = _cachedTitle;
            artist = _cachedArtist;
            seekGen = _seekGeneration;
            var outcome = new ArtworkOutcome(Updated: true, Cleared: false, Hash: "test-late", Image: image, Bytes: bytes, Accent: accent);
            ApplyLateArtworkLocked(outcome, _cachedHasRealTitle, out shouldUpdateRecentArt, out writeGen, out writeEpoch);
        }

        if (shouldUpdateRecentArt)
        {
            EnqueueRecentArtworkUpdate(seekGen, title, artist, bytes, accent, DateTimeOffset.UtcNow, writeGen, writeEpoch);
        }
    }

    private void CommitRecentTrackDecisionLocked(
        string sourceAppId,
        bool hasRealTitle,
        bool isPlayingNow,
        string prevTitle,
        string prevArtist,
        bool prevHasRealTitle,
        string nextTitle,
        string nextArtist,
        bool durationChanged,
        TimeSpan? trackDuration,
        byte[]? freshArtBytes,
        Color? freshArtAccent,
        out bool shouldRecordRecent,
        out bool shouldUpdateRecentArt,
        out bool shouldUpdateRecentDuration,
        out byte[]? artBytesToRecord,
        out Color? accentToRecord)
    {
        shouldRecordRecent = false;
        shouldUpdateRecentArt = false;
        shouldUpdateRecentDuration = false;
        artBytesToRecord = null;
        accentToRecord = null;

        var suppressRecentForBrowser = ShouldIgnoreSessionSource(sourceAppId, _ignoreBrowserMedia);

        if (!suppressRecentForBrowser
            && !_suppressCurrentTrackRecordUntilChange
            && ShouldRecordRecentTrack(
                hasRealTitle: hasRealTitle,
                isPlaying: isPlayingNow,
                currentTrackRecorded: _currentTrackRecorded,
                lastRecordedKey: _lastRecordedKey,
                prevTitle: prevTitle,
                prevArtist: prevArtist,
                prevHasRealTitle: prevHasRealTitle,
                nextTitle: nextTitle,
                nextArtist: nextArtist))
        {
            shouldRecordRecent = true;
            _currentTrackRecorded = true;
            _lastRecordedKey = RecentMediaStore.BuildTrackKey(nextTitle, nextArtist);
            artBytesToRecord = freshArtBytes is { Length: > 0 } ? freshArtBytes : _cachedArtworkBytes;
            _cachedArtworkBytes = null;
            accentToRecord = _cachedAccent;
        }
        else if (!suppressRecentForBrowser
            && !_suppressCurrentTrackRecordUntilChange
            && freshArtBytes is { Length: > 0 }
            && _currentTrackRecorded && hasRealTitle)
        {
            shouldUpdateRecentArt = true;
            artBytesToRecord = freshArtBytes;
            _cachedArtworkBytes = null;
            accentToRecord = freshArtAccent;
        }
        else if (!suppressRecentForBrowser
            && !_suppressCurrentTrackRecordUntilChange
            && durationChanged && _currentTrackRecorded && hasRealTitle
            && trackDuration is { } updatedDur && updatedDur > TimeSpan.Zero)
        {
            shouldUpdateRecentDuration = true;
            _cachedArtworkBytes = null;
        }
        else if (ShouldRetainArtworkBytesLocked(sourceAppId, hasRealTitle))
        {
            if (freshArtBytes is { Length: > 0 })
                _cachedArtworkBytes = freshArtBytes;
        }
        else
        {
            _cachedArtworkBytes = null;
        }
    }

    private bool TryTakeResumeRecordLocked(
        bool isPlaying,
        string title,
        string artist,
        string sourceAppId,
        Color? accent,
        out byte[]? artBytesToRecord,
        out string? accentHexToRecord)
    {
        artBytesToRecord = null;
        accentHexToRecord = null;

        if (!isPlaying || _currentTrackRecorded || _suppressCurrentTrackRecordUntilChange
            || !_cachedHasRealTitle || string.IsNullOrWhiteSpace(title)
            || ShouldIgnoreSessionSource(sourceAppId, _ignoreBrowserMedia))
        {
            return false;
        }

        _currentTrackRecorded = true;
        _lastRecordedKey = RecentMediaStore.BuildTrackKey(title, artist);
        artBytesToRecord = _cachedArtworkBytes;
        _cachedArtworkBytes = null;
        accentHexToRecord = RecentMediaStore.FormatAccentHex(accent);
        return true;
    }

    private void EnqueueRecentArtworkUpdate(
        long expectedSeekGeneration,
        string title,
        string artist,
        byte[]? bytes,
        Color? accent,
        DateTimeOffset? updatedAt = null,
        long? expectedGeneration = null,
        long? expectedEpoch = null)
    {
        if (bytes is not { Length: > 0 }) return;
        string appId, album;
        string? trackId;
        double? duration;
        lock (_stateLock)
        {
            if (_disposed || _seekGeneration != expectedSeekGeneration) return;
            appId = _cachedSourceAppId;
            album = _cachedAlbum;
            trackId = ExtractSourceTrackId(appId, _cachedGenre);
            duration = _committedDuration?.TotalSeconds;
        }
        var updAccent = RecentMediaStore.FormatAccentHex(accent);
        Action work = () => _recentStore.UpdateArtwork(
            title, artist, bytes, updAccent, updatedAt, appId, album, trackId, duration);

        if (expectedGeneration is { } gen && expectedEpoch is { } epoch)
            EnqueueRecentStoreWriteWithGeneration(work, gen, epoch);
        else
            EnqueueRecentStoreWrite(work);
    }

    private void EnqueueRecentTrackRecord(
        string title,
        string artist,
        string album,
        string sourceAppId,
        byte[]? artBytes,
        string? accentHex,
        string? sourceTrackId = null,
        double? lastPositionSeconds = null,
        double? durationSeconds = null,
        long? expectedGeneration = null,
        long? expectedEpoch = null)
    {
        var recNow = DateTimeOffset.UtcNow;
        Action work = () => _recentStore.RecordTrack(
            title,
            artist,
            album,
            sourceAppId,
            recNow,
            artBytes,
            accentHex,
            sourceTrackId: sourceTrackId,
            lastPositionSeconds: lastPositionSeconds,
            durationSeconds: durationSeconds);

        if (expectedGeneration is { } gen && expectedEpoch is { } epoch)
            EnqueueRecentStoreWriteWithGeneration(work, gen, epoch);
        else
            EnqueueRecentStoreWrite(work);
    }

    private void EnqueueRecentProgressUpdate(
        string title,
        string artist,
        string sourceAppId,
        string album,
        double? positionSeconds,
        double? durationSeconds,
        string? sourceTrackId = null,
        long? expectedGeneration = null,
        long? expectedEpoch = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        Action work = () => _recentStore.UpdatePlaybackProgress(
            title, artist, positionSeconds, durationSeconds, sourceTrackId, sourceAppId, album);

        if (expectedGeneration is { } gen && expectedEpoch is { } epoch)
            EnqueueRecentStoreWriteWithGeneration(work, gen, epoch);
        else
            EnqueueRecentStoreWrite(work);
    }

    private void EnqueueRecentDurationUpdate(
        string title,
        string artist,
        string sourceAppId,
        string album,
        double? durationSeconds,
        string? sourceTrackId = null,
        long? expectedGeneration = null,
        long? expectedEpoch = null)
    {
        if (string.IsNullOrWhiteSpace(title) || durationSeconds is not > 0) return;
        Action work = () => _recentStore.UpdateDuration(
            title, artist, durationSeconds, sourceTrackId, sourceAppId, album);

        if (expectedGeneration is { } gen && expectedEpoch is { } epoch)
            EnqueueRecentStoreWriteWithGeneration(work, gen, epoch);
        else
            EnqueueRecentStoreWrite(work);
    }

    private void ResetCachedStateLocked(bool clearTrackAndArtwork)
    {
        if (clearTrackAndArtwork)
        {
            _cachedTitle = "";
            _cachedArtist = "";
            _cachedSearchArtist = "";
            _cachedAlbum = "";
            _cachedSourceAppId = "";
            _cachedDuration = null;
            _committedDuration = null;
            _cachedGenre = "";
            _cachedHasRealTitle = false;
            ClearCachedArtworkLocked();
            _staleTrackThumbHash = "";
            _currentTrackRecorded = false;
            _suppressCurrentTrackRecordUntilChange = false;
            _lyricLines = null;
            _timerElapsed = TimeSpan.Zero;
            _timerLastTickMs = 0;
            _timerWasPlaying = false;
            _trackChangedAt = DateTimeOffset.MinValue;
            _trackChangedTickMs = 0;
            _trackChangedUtc = DateTime.MinValue;
            _trackSwitchFromPrevious = false;
            _prevTrackTimelineUpdatedUtc = DateTime.MinValue;
            _prevTrackDuration = null;
        }

        _cachedSessionActive = false;
        _cachedSessionPlaying = false;
        _cachedPlaybackRate = 1.0;
        _cachedCanSeekControl = true;
        _cachedTimelineRaw = null;
        _cachedTimelineUpdatedUtc = DateTime.MinValue;
        _lastReportedPosition = TimeSpan.MinValue;
        _lastReportedAtUtc = DateTime.MinValue;
        _lastTimelineUpdatedUtc = DateTime.MinValue;
        _posWasPlaying = false;
        _lastReportedTickMs = 0;
        _lastTickMs = 0;
        _lastUnbiasedTickMs = 0;
        _lastPosPlaybackRate = 1.0;
        _timelineBlockedNegativeMs = 0;
        _lastTimelineSampleTickMs = 0;
        _lastConsumedTimelineEventSeq = _timelineEventSeq;
        _lastValidPosition = null;
        _lastValidPositionTickMs = 0;
        _awaitingPostSeekTimeline = false;
        _postSeekBypassUntilTickMs = 0;
        _pipelineCalibrator.InvalidatePending(resetPauseBaseline: true);
        _audioPulse?.SetCalibrationArmed(false);
        _netEaseEvidence.Reset();
        if (clearTrackAndArtwork)
            _netEaseAudioConfirmed = false;
        ClearOptimisticSeekLocked();
    }

    internal static bool ShouldClearCachedTrackOnAttach(string previousAppId, string? nextAppId)
    {
        if (string.IsNullOrWhiteSpace(nextAppId)) return true;
        if (string.IsNullOrWhiteSpace(previousAppId)) return false;
        return !string.Equals(previousAppId.Trim(), nextAppId.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        CancelChase();
        DetachSession();

        string? nextAppId = null;
        if (session is not null)
        {
            try { nextAppId = session.SourceAppUserModelId; } catch { }
        }

        bool lyricsEnabled;
        bool sourceReset = false;
        LyricsService? preCancelLyrics = null;
        lock (_stateLock)
        {
            if (_disposed) return;

            var willClear = session is null || ShouldClearCachedTrackOnAttach(_cachedSourceAppId, nextAppId);
            if (willClear && _lyrics is not null)
            {
                preCancelLyrics = _lyrics;
                _lyricFetchSuspendDepth++;
            }
        }

        var suspendHeld = preCancelLyrics is not null;
        try
        {
            // 先取消旧曲在途歌词拉取，再挂接新会话并暴露新状态，避免并发发布误把新曲请求挂到将被取消的 CTS 上
            preCancelLyrics?.CancelPendingLyricFetches();

            lock (_stateLock)
            {
                if (suspendHeld)
                {
                    if (_lyricFetchSuspendDepth > 0) _lyricFetchSuspendDepth--;
                    suspendHeld = false;
                }
                if (_disposed) return;

                _session = session;
                lyricsEnabled = _lyrics is not null;

                if (session is null)
                {
                    _hasActiveOrPausedMedia = false;
                    _lastPublishedMediaState = PublishedMediaState.None;
                    _trackNotifyBaselineEstablished = true;
                    ResetCachedStateLocked(clearTrackAndArtwork: true);
                    sourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
                    try { _tickTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                }
                else if (ShouldClearCachedTrackOnAttach(_cachedSourceAppId, nextAppId))
                {
                    // 跨应用切换会话时立即清理旧应用的歌名/封面/歌词，避免新会话首次读属性超时或出错时残留上一应用的曲目
                    ResetCachedStateLocked(clearTrackAndArtwork: true);
                    sourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
                }
                else
                {
                    ResetCachedStateLocked(clearTrackAndArtwork: false);
                }
            }
        }
        finally
        {
            if (suspendHeld)
            {
                lock (_stateLock)
                {
                    if (_lyricFetchSuspendDepth > 0) _lyricFetchSuspendDepth--;
                }
            }
        }

        if (sourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);

        if (session is null)
        {
            UpdatePipelineCalibrationDelta(0, republish: false);
            if (IsDisposed) return;
            DebugLyricState = lyricsEnabled ? "nosession" : "off";
            ActivityChanged?.Invoke(null);
            return;
        }

        // 幂等挂接：先摘再挂，即使同一会话被重复 AttachSession 也只保留一份 handler
        DetachAndUnsubscribeSession(session);
        session.MediaPropertiesChanged += OnMediaPropertiesChanged;
        session.PlaybackInfoChanged += OnPlaybackInfoChanged;
        session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;

        bool shouldRollback;
        bool isDisposed;
        lock (_stateLock)
        {
            isDisposed = _disposed;
            shouldRollback = isDisposed || !ReferenceEquals(_session, session);
        }

        if (shouldRollback)
        {
            DetachAndUnsubscribeSession(session);
            if (isDisposed)
            {
                DetachSession();
                CancelChase();
            }
            return;
        }

        _ = RefreshAsync();
    }

    private void DetachSession()
    {
        GlobalSystemMediaTransportControlsSession? old;
        string? saveTitle = null;
        string saveAppId = "", saveAlbum = "";
        string saveArtist = "";
        double? savePos = null;
        double? saveDur = null;
        string? saveTrackId = null;
        long saveGen = 0;
        long saveEpoch = 0;

        lock (_stateLock)
        {
            old = _session;
            _session = null;
            _seekGeneration++;
            _earPlaybackGeneration++;
            _pipelineCalibrator.InvalidatePending(resetPauseBaseline: true);
            _audioPulse?.SetCalibrationArmed(false);

            if (_cachedHasRealTitle
                && !string.IsNullOrWhiteSpace(_cachedTitle)
                && !ShouldIgnoreSessionSource(_cachedSourceAppId, _ignoreBrowserMedia))
            {
                saveTitle = _cachedTitle;
                saveAppId = _cachedSourceAppId;
                saveAlbum = _cachedAlbum;
                saveArtist = _cachedArtist;
                savePos = _lastValidPosition?.TotalSeconds ?? (_timerElapsed > TimeSpan.Zero ? _timerElapsed.TotalSeconds : null);
                saveDur = _cachedDuration?.TotalSeconds;
                saveTrackId = ExtractSourceTrackId(_cachedSourceAppId, _cachedGenre);
                saveGen = Interlocked.Read(ref _recentWriteGeneration);
                saveEpoch = _recentStore.CurrentWriteEpoch;
            }
        }

        if (!string.IsNullOrWhiteSpace(saveTitle))
            EnqueueRecentProgressUpdate(saveTitle, saveArtist, saveAppId, saveAlbum, savePos, saveDur, saveTrackId, saveGen, saveEpoch);

        DetachAndUnsubscribeSession(old);
    }

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, GetSession())) return;
#if DEBUG
        Interlocked.Increment(ref DebugEventCount);
#endif
        _ = RefreshAsync();
    }

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, GetSession())) return;
        PublishFromCache();
    }

    private void OnTimelinePropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, GetSession())) return;

        TimeSpan? newDuration = null;
        var tlUpdatedUtc = DateTime.MinValue;
        try
        {
            var (_, dur, updatedUtc) = ExtractTimelineMetrics(sender.GetTimelineProperties());
            newDuration = dur;
            tlUpdatedUtc = updatedUtc;
        }
        catch { }

        ApplyTimelineUpdateCore(sender, isSynthetic: false, newDuration, tlUpdatedUtc);
        PublishFromCache();
    }

    internal void ApplyTimelineUpdateForTest(TimeSpan? newDuration, DateTime? timelineUpdatedUtc = null)
        => ApplyTimelineUpdateCore(session: null, isSynthetic: true, newDuration, timelineUpdatedUtc ?? DateTime.MinValue);

    private void ApplyTimelineUpdateCore(
        GlobalSystemMediaTransportControlsSession? session,
        bool isSynthetic,
        TimeSpan? newDuration,
        DateTime tlUpdatedUtc)
    {
        bool SessionMatchesLocked() => isSynthetic ? _syntheticSessionAttached : ReferenceEquals(_session, session);

        var nowTick = _clockMs();
        LyricsService? preCancelLyrics = null;
        lock (_stateLock)
        {
            if (_disposed || !SessionMatchesLocked()) return;
            var stalePreSwitch = IsStalePreSwitchTimeline(
                _trackSwitchFromPrevious, _trackChangedUtc, _trackChangedTickMs, _prevTrackTimelineUpdatedUtc, tlUpdatedUtc, nowTick,
                sampleRaw: null, prevTrackDuration: _prevTrackDuration, sampleDuration: newDuration);
            if (!stalePreSwitch
                && newDuration is { } dur
                && ShouldInvalidateLyricsOnDurationChange(_committedDuration, dur, _cachedGenre)
                && _lyrics is not null)
            {
                preCancelLyrics = _lyrics;
                _lyricFetchSuspendDepth++;
            }
        }

        var suspendHeld = preCancelLyrics is not null;
        bool sourceReset = false;
        try
        {
            preCancelLyrics?.CancelPendingLyricFetches();

            lock (_stateLock)
            {
                if (suspendHeld)
                {
                    if (_lyricFetchSuspendDepth > 0) _lyricFetchSuspendDepth--;
                    suspendHeld = false;
                }
                if (_disposed || !SessionMatchesLocked()) return;

                _timelineEventSeq++;
                if (newDuration is { } dur)
                {
                    var stalePreSwitch = IsStalePreSwitchTimeline(
                        _trackSwitchFromPrevious, _trackChangedUtc, _trackChangedTickMs, _prevTrackTimelineUpdatedUtc, tlUpdatedUtc, nowTick,
                        sampleRaw: null, prevTrackDuration: _prevTrackDuration, sampleDuration: dur);
                    if (!stalePreSwitch)
                    {
                        var invalidateLyrics = ShouldInvalidateLyricsOnDurationChange(_committedDuration, dur, _cachedGenre);
                        _cachedDuration = dur;
                        if (invalidateLyrics)
                        {
                            _committedDuration = dur;
                            _lyricLines = null;
                            _lyricConfigGeneration++;
                            sourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
                        }
                        else if (_committedDuration is null)
                        {
                            _committedDuration = dur;
                        }
                    }
                }
            }
        }
        finally
        {
            if (suspendHeld)
            {
                lock (_stateLock)
                {
                    if (_lyricFetchSuspendDepth > 0) _lyricFetchSuspendDepth--;
                }
            }
        }

        if (sourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);
    }

    private readonly record struct MediaSnapshot(
        bool HasRealTitle,
        string Title,
        string RawArtist,
        string Album,
        string Artist,
        string SourceAppId,
        bool IsPlayingNow,
        TimeSpan? TrackPosition,
        TimeSpan? TrackDuration,
        DateTime TimelineUpdatedUtc,
        string Genre,
        IRandomAccessStreamReference? Thumbnail);

    private readonly record struct InitialArtworkResult(
        bool ArtReady,
        bool InitialTrackChanged,
        string BaselineThumbHash,
        ArtworkOutcome Outcome,
        Task<ArtworkOutcome> Task);

    private readonly record struct MediaCommitResult(
        bool TrackChanged,
        bool ShouldChase,
        bool ShouldFallbackArtwork,
        bool ShouldRecordRecent,
        bool ShouldUpdateRecentArt,
        bool ShouldUpdateRecentDuration,
        long SeekGeneration,
        byte[]? ArtBytesToRecord,
        Color? AccentToRecord,
        long ArtVersion,
        long RecentWriteGeneration,
        long RecentWriteEpoch,
        MediaTrackBannerInfo? TrackBannerToNotify);

    /// <summary>重新拉取标题/艺人/封面。多个事件同时到达时合并串行化，不丢更新也不重复解码。</summary>
    private async Task RefreshAsync()
    {
        if (IsDisposed) return;

        Interlocked.Exchange(ref _refreshPending, 1);
        if (!await _refreshGate.WaitAsync(0).ConfigureAwait(false))
        {
#if DEBUG
            Interlocked.Increment(ref DebugDroppedCount);
#endif
            return;
        }

        try
        {
            while (Interlocked.Exchange(ref _refreshPending, 0) == 1)
            {
                if (IsDisposed) return;
                await RefreshOnceCoreAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 刷新失败: {ex.Message}");
            LogDiagRateLimited("refresh", $"RefreshAsync 异常 ({ex.GetType().Name}): {ex.Message}");
        }
        finally
        {
            _refreshGate.Release();
            if (!IsDisposed && Volatile.Read(ref _refreshPending) == 1)
            {
                _ = RefreshAsync();
            }
        }
    }

    /// <summary>补跑挂起的刷新（fire-and-forget），异常只记日志。</summary>
    private void RunPendingRefresh()
    {
        _ = RefreshAsync().ContinueWith(
            static t =>
            {
                var ex = t.Exception?.GetBaseException();
                System.Diagnostics.Debug.WriteLine($"[media] 补跑刷新失败: {ex?.Message}");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RefreshOnceCoreAsync()
    {
        var session = GetSession();
        if (session is null || IsDisposed) return;

        var snapshot = await TryReadMediaSnapshotAsync(session).ConfigureAwait(false);
        if (snapshot is not { } snap) return;

        var artwork = await ResolveInitialArtworkAsync(session, snap).ConfigureAwait(false);
        if (artwork is not { } art) return;

        var commit = CommitMediaSnapshot(session, snap, art);
        if (commit is not { } committed) return;

        PublishAndScheduleFollowups(session, snap, art, committed);
    }

    private async Task<MediaSnapshot?> TryReadMediaSnapshotAsync(GlobalSystemMediaTransportControlsSession session)
    {
        GlobalSystemMediaTransportControlsSessionMediaProperties? props;
        try
        {
            props = await session.TryGetMediaPropertiesAsync().AsTask()
                .WaitAsync(WinRtCallTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 超时（TimeoutException）同样放弃本轮刷新，闸门由 RefreshAsync 的 finally 释放。
            // 播放器瞬时退出可能抛出 COMException，节流记入 Diag 后安全退出本轮
            LogDiagRateLimited("props", $"TryGetMediaPropertiesAsync 失败 ({ex.GetType().Name}): {ex.Message}");
            return null;
        }

        if (props is null || IsDisposed || !ReferenceEquals(session, GetSession()))
            return null;

        var hasRealTitle = !string.IsNullOrWhiteSpace(props.Title);
        var title = hasRealTitle ? props.Title!.Trim() : Loc.Island.UnknownTrack;
        var rawArtist = (props.Artist ?? "").Trim();
        var album = (props.AlbumTitle ?? "").Trim();
        var artist = !string.IsNullOrWhiteSpace(rawArtist) ? rawArtist : album;

        var sourceAppId = "";
        try { sourceAppId = (session.SourceAppUserModelId ?? "").Trim(); } catch { }

        var isPlayingNow = false;
        try
        {
            isPlayingNow = session.GetPlaybackInfo()?.PlaybackStatus ==
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch { }

        TimeSpan? trackPosition = null;
        TimeSpan? trackDuration = null;
        var trackTimelineUpdatedUtc = DateTime.MinValue;
        try
        {
            var (rawPos, dur, updatedUtc) = ExtractTimelineMetrics(session.GetTimelineProperties());
            trackPosition = rawPos;
            trackDuration = dur;
            trackTimelineUpdatedUtc = updatedUtc;
        }
        catch { }

        // InfLink 把网易云歌曲 ID 塞在 Genre 里（NCM-{id}），有它就能精确匹配歌词，
        // 免去按标题搜索时配到同名翻唱的风险
        var genre = props.Genres is { Count: > 0 } ? string.Join(" ", props.Genres) : "";

        return new MediaSnapshot(
            hasRealTitle,
            title,
            rawArtist,
            album,
            artist,
            sourceAppId,
            isPlayingNow,
            trackPosition,
            trackDuration,
            trackTimelineUpdatedUtc,
            genre,
            props.Thumbnail);
    }

    /// <summary>切歌后过滤上一首遗留旧时间轴的宽限窗口（毫秒）；超过该窗口仍无新时间轴时回退放行，避免永久空位置。</summary>
    internal const int StalePreSwitchTimelineGraceMs = 2000;

    /// <summary>切歌时间戳与 SMTC LastUpdatedTime 之间的时钟偏移容差（毫秒）。</summary>
    internal const int PreSwitchClockSkewToleranceMs = 500;

    /// <summary>
    /// 纯判据：切歌到新曲后，SMTC 在短时间内仍返回的上一首时间轴（LastUpdatedTime 早于切歌时刻或与上一首完全一致）应视为陈旧样本。
    /// 若播放器先发新曲时间轴（时间戳在切歌前 ≤500ms 且已归零 ≤1.5s 或总时长实质变化）再发 MediaPropertiesChanged，则视为新曲有效时间轴放行。
    /// 冷启动中途接入（<paramref name="switchedFromPreviousTrack"/> 为 false）绝不触发拦截。
    /// </summary>
    internal static bool IsStalePreSwitchTimeline(
        bool switchedFromPreviousTrack,
        DateTime trackChangedUtc,
        long trackChangedTickMs,
        DateTime prevTrackTimelineUpdatedUtc,
        DateTime sampleUpdatedUtc,
        long nowTick,
        TimeSpan? sampleRaw = null,
        TimeSpan? prevTrackDuration = null,
        TimeSpan? sampleDuration = null)
    {
        if (!switchedFromPreviousTrack || sampleUpdatedUtc.Year < 2020) return false;
        if (trackChangedTickMs > 0 && nowTick >= trackChangedTickMs
            && nowTick - trackChangedTickMs > StalePreSwitchTimelineGraceMs)
        {
            return false;
        }

        var withinSkew = trackChangedUtc.Year >= 2020
            && Math.Abs((trackChangedUtc - sampleUpdatedUtc).TotalMilliseconds) <= PreSwitchClockSkewToleranceMs;
        if (prevTrackTimelineUpdatedUtc.Year >= 2020 && sampleUpdatedUtc == prevTrackTimelineUpdatedUtc)
        {
            if (withinSkew)
            {
                var resetToTrackStart = sampleRaw is { } raw && raw <= TimeSpan.FromSeconds(1.5);
                var durationChanged = prevTrackDuration is { } pd && pd > TimeSpan.Zero
                    && sampleDuration is { } sd && sd > TimeSpan.Zero
                    && RecentMediaStore.DurationChanged(pd.TotalSeconds, sd.TotalSeconds);
                if (resetToTrackStart || durationChanged)
                    return false;
            }
            return true;
        }

        return trackChangedUtc.Year >= 2020
            && (trackChangedUtc - sampleUpdatedUtc).TotalMilliseconds > PreSwitchClockSkewToleranceMs;
    }

    /// <summary>
    /// 纯判据：非 NCM-ID 曲目在同曲目下首次获知有效总时长或总时长发生实质变化（&gt;2s）时，
    /// 应失效旧歌词缓存并按新总时长重新匹配（带精确 NCM-ID 的曲目不受影响）。
    /// </summary>
    internal static bool ShouldInvalidateLyricsOnDurationChange(
        TimeSpan? previousDuration,
        TimeSpan? nextDuration,
        string? genre)
    {
        if (nextDuration is not { } next || next <= TimeSpan.Zero) return false;
        if (LyricsService.ExtractNcmId(genre) is not null) return false;
        if (previousDuration is not { } prev || prev <= TimeSpan.Zero) return true;
        return RecentMediaStore.DurationChanged(prev.TotalSeconds, next.TotalSeconds);
    }

    /// <summary>纯判据：两份曲目元数据是否代表曲目切换（不包含纯总时长微调/增长与迟到的 NCM-ID 补全）。</summary>
    internal static bool IsTrackIdentityChanged(
        string prevTitle,
        string prevArtist,
        string prevSearchArtist,
        string prevAlbum,
        string prevSourceAppId,
        string prevGenre,
        string nextTitle,
        string nextArtist,
        string nextSearchArtist,
        string nextAlbum,
        string nextSourceAppId,
        string nextGenre)
    {
        if (nextTitle != prevTitle
            || nextArtist != prevArtist
            || nextSearchArtist != prevSearchArtist
            || nextAlbum != prevAlbum
            || !string.Equals(nextSourceAppId, prevSourceAppId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 同歌刚切入时 InfLink 可能稍晚补写 NCM-ID（"" -> "NCM-12345"）；
        // 仅当新旧都带有效 NCM-ID 且 ID 不同时才视为换歌（同名不同版本）。
        var prevNcm = LyricsService.ExtractNcmId(prevGenre);
        var nextNcm = LyricsService.ExtractNcmId(nextGenre);
        return !string.IsNullOrEmpty(prevNcm)
            && !string.IsNullOrEmpty(nextNcm)
            && !string.Equals(prevNcm, nextNcm, StringComparison.Ordinal);
    }

    /// <summary>纯判据：同歌场景下是否从无 NCM-ID 升级为带精确 NCM-ID（仅触发精确搜词，不重置歌名驻留/封面/耳检代次）。</summary>
    internal static bool IsNcmIdEnriched(string prevGenre, string nextGenre)
    {
        var prevNcm = LyricsService.ExtractNcmId(prevGenre);
        var nextNcm = LyricsService.ExtractNcmId(nextGenre);
        return string.IsNullOrEmpty(prevNcm) && !string.IsNullOrEmpty(nextNcm);
    }

    /// <summary>纯判据：切歌初始读缩略图与追查期应当沿用的基线哈希，防止旧歌缩略图被当成新封面直接采信并取消追查。</summary>
    internal static string ResolveArtworkBaselineHash(string cachedThumbHash, string staleTrackThumbHash)
        => !string.IsNullOrEmpty(cachedThumbHash) ? cachedThumbHash : staleTrackThumbHash;

    private bool TrackChangedLocked(MediaSnapshot snap)
        => IsTrackIdentityChanged(
            _cachedTitle, _cachedArtist, _cachedSearchArtist, _cachedAlbum, _cachedSourceAppId, _cachedGenre,
            snap.Title, snap.Artist, snap.RawArtist, snap.Album, snap.SourceAppId, snap.Genre);

    private async Task<InitialArtworkResult?> ResolveInitialArtworkAsync(
        GlobalSystemMediaTransportControlsSession session,
        MediaSnapshot snap)
    {
        bool trackChanged, ncmEnriched;
        string baselineThumbHash;
        lock (_stateLock)
        {
            if (_disposed || !ReferenceEquals(session, _session)) return null;

            trackChanged = TrackChangedLocked(snap);
            ncmEnriched = !trackChanged && IsNcmIdEnriched(_cachedGenre, snap.Genre);
            // 切歌时保留上一首缩略图哈希作为基线：播放器尚未换图时会返回同一批字节，
            // 由此被识别为"未更新"→ 清空显示并启动追查，而不是误把上一首封面绑定给新歌并取消追查。
            baselineThumbHash = ResolveArtworkBaselineHash(_cachedThumbnailHash, _staleTrackThumbHash);
        }

        // 先在锁外启动缩略图 I/O 与解码；若换歌或 NCM-ID 补全且封面超过 120ms 仍未就绪
        //（常见于海外封面 CDN 或浏览器异步流卡顿），先立刻发布歌名/艺人并触发歌词拉取，封面就绪后再异步补发。
        var artTask = PrepareArtworkAsync(snap.Thumbnail, baselineThumbHash);
        ArtworkOutcome artOutcome = default;
        var artReady = true;

        if (trackChanged || ncmEnriched)
        {
            var done = await Task.WhenAny(artTask, Task.Delay(120)).ConfigureAwait(false);
            if (done == artTask)
            {
                artOutcome = await artTask.ConfigureAwait(false);
            }
            else
            {
                artReady = false;
            }
        }
        else
        {
            artOutcome = await artTask.ConfigureAwait(false);
        }

        return new InitialArtworkResult(artReady, trackChanged, baselineThumbHash, artOutcome, artTask);
    }

    private MediaCommitResult? CommitMediaSnapshot(
        GlobalSystemMediaTransportControlsSession session,
        MediaSnapshot snap,
        InitialArtworkResult art)
    {
        var shouldChase = false;
        var shouldFallbackArtwork = false;
        var shouldRecordRecent = false;
        var shouldUpdateRecentArt = false;
        var shouldUpdateRecentDuration = false;
        byte[]? artBytesToRecord = null;
        Color? accentToRecord = null;
        long artVersion;
        long seekGeneration;
        long recentWriteGen;
        long recentWriteEpoch;
        MediaTrackBannerInfo? trackBannerToNotify = null;
        bool trackChanged;
        bool lyricSourceReset = false;

        LyricsService? preCancelLyrics = null;
        lock (_stateLock)
        {
            if (_disposed || !ReferenceEquals(session, _session)) return null;

            var preTrackChanged = TrackChangedLocked(snap);
            var preNcmEnriched = !preTrackChanged && IsNcmIdEnriched(_cachedGenre, snap.Genre);
            var preDurInvalidate = !preTrackChanged
                && ShouldInvalidateLyricsOnDurationChange(_committedDuration, snap.TrackDuration, snap.Genre);
            if ((preTrackChanged || preNcmEnriched || preDurInvalidate) && _lyrics is not null)
            {
                preCancelLyrics = _lyrics;
                _lyricFetchSuspendDepth++;
            }
        }

        var suspendHeld = preCancelLyrics is not null;
        try
        {
            // 先于提交新曲状态取消旧曲在途拉取，且取消期间挂起新拉取，彻底消除 SEAM-01 误杀新曲请求的竞态
            preCancelLyrics?.CancelPendingLyricFetches();

            lock (_stateLock)
            {
                if (suspendHeld)
                {
                    if (_lyricFetchSuspendDepth > 0) _lyricFetchSuspendDepth--;
                    suspendHeld = false;
                }
                if (_disposed || !ReferenceEquals(session, _session)) return null;

                var prevTitle = _cachedTitle;
                var prevArtist = _cachedArtist;
                var prevHasRealTitle = _cachedHasRealTitle;
                var prevThumbHash = ResolveArtworkBaselineHash(_cachedThumbnailHash, _staleTrackThumbHash);
                var hadPreviousTrack = prevHasRealTitle || !string.IsNullOrEmpty(prevTitle);
                var prevTimelineUpdatedUtc = _lastTimelineUpdatedUtc != DateTime.MinValue
                    ? _lastTimelineUpdatedUtc
                    : _cachedTimelineUpdatedUtc;

                // 若等待期间状态又变了，重新以当前缓存计算变化标记
                trackChanged = TrackChangedLocked(snap);
                var ncmEnriched = !trackChanged && IsNcmIdEnriched(_cachedGenre, snap.Genre);
                var durationChanged = !trackChanged
                    && RecentMediaStore.DurationChanged(_committedDuration?.TotalSeconds, snap.TrackDuration?.TotalSeconds);
                var lyricDurationInvalidate = !trackChanged
                    && ShouldInvalidateLyricsOnDurationChange(_committedDuration, snap.TrackDuration, snap.Genre);
                if (trackChanged) _earPlaybackGeneration++;

                var prevDuration = _committedDuration ?? _cachedDuration;
                var nowUtc = DateTime.UtcNow;
                var nowTick = _clockMs();
                var effectiveDuration = snap.TrackDuration;
                if (trackChanged && IsStalePreSwitchTimeline(
                    hadPreviousTrack, nowUtc, nowTick, prevTimelineUpdatedUtc, snap.TimelineUpdatedUtc, nowTick,
                    sampleRaw: snap.TrackPosition, prevTrackDuration: prevDuration, sampleDuration: snap.TrackDuration))
                {
                    // 切歌瞬间 SMTC 常残留上一首的时间轴，丢弃该陈旧时长，等待新曲时间轴落地后再匹配歌词
                    effectiveDuration = null;
                }

                _cachedTitle = snap.Title;
                _cachedArtist = snap.Artist;
                _cachedSearchArtist = snap.RawArtist;
                _cachedAlbum = snap.Album;
                _cachedSourceAppId = snap.SourceAppId;
                if (effectiveDuration is not null || trackChanged)
                {
                    _cachedDuration = effectiveDuration;
                    _committedDuration = effectiveDuration;
                }
                _cachedGenre = snap.Genre;
                _cachedHasRealTitle = snap.HasRealTitle;

                // 换歌就把上一首的歌词丢掉，否则新歌会顶着旧词唱；计时器也从零重开
                if (trackChanged)
                {
                    _seekGeneration++;
                    _lyricLines = null;
                    lyricSourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
                    _timerElapsed = TimeSpan.Zero;
                    _timerLastTickMs = 0;
                    _timerWasPlaying = false;
                    _trackChangedAt = DateTimeOffset.Now;   // 歌名驻留从此刻起算
                    _trackChangedTickMs = nowTick;
                    _trackChangedUtc = nowUtc;
                    _trackSwitchFromPrevious = hadPreviousTrack;
                    _prevTrackTimelineUpdatedUtc = prevTimelineUpdatedUtc;
                    _prevTrackDuration = prevDuration;
                    _currentTrackRecorded = false;
                    _suppressCurrentTrackRecordUntilChange = false;

                    ResetCachedStateLocked(clearTrackAndArtwork: false);

                    // 连续播歌切曲时同步保留在播态，防止 CaptureEarTarget 误读 playing=false 或后续 Publish 二次递增耳检代次
                    if (snap.IsPlayingNow)
                    {
                        _cachedSessionActive = true;
                        _cachedSessionPlaying = true;
                        _timerWasPlaying = true;
                        _timerLastTickMs = nowTick;
                    }

                    if (!art.ArtReady || !art.Outcome.Updated)
                    {
                        ClearCachedArtworkLocked();
                        // 保留旧歌哈希供追查比对；只有真正换了字节才采信，若追查耗尽仍相同再作同专辑兜底
                        _staleTrackThumbHash = prevThumbHash;
                    }
                }
                else if (ncmEnriched || lyricDurationInvalidate)
                {
                    // 同歌补全 NCM-ID 或非 NCM-ID 曲目总时长更正时，仅刷新歌词缓存与代次，不重置歌名驻留/封面/耳检代次
                    _lyricLines = null;
                    _lyricConfigGeneration++;
                    lyricSourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
                }

                if (art.ArtReady)
                {
                    // 原始封面字节所有权由下方 CommitRecentTrackDecisionLocked 统一决定（移交写队列 / 立即释放 / 暂停暂存）
                    ApplyArtworkOutcomeLocked(art.Outcome, retainBytes: false);

                    var hasThumbRef = snap.Thumbnail is not null;
                    var artworkChanged = art.Outcome.Updated || art.Outcome.Cleared;
                    shouldChase = !artworkChanged && (trackChanged || (hasThumbRef && _cachedArtwork is null));
                    shouldFallbackArtwork = ShouldRequestOnlineFallbackArtwork(
                        _lyrics is not null, snap.HasRealTitle, _cachedArtwork is not null, hasThumbRef);
                }

                if (!_trackNotifyBaselineEstablished)
                {
                    _trackNotifyBaselineEstablished = true;
                }
                else if (ShouldNotifyTrackChange(
                    baselineEstablished: true,
                    hasRealTitle: snap.HasRealTitle,
                    prevTitle: prevTitle,
                    prevArtist: prevArtist,
                    prevHasRealTitle: prevHasRealTitle,
                    nextTitle: snap.Title,
                    nextArtist: snap.Artist))
                {
                    trackBannerToNotify = new MediaTrackBannerInfo(snap.Title, snap.Artist, _cachedArtwork, _cachedAccent);
                }

                CommitRecentTrackDecisionLocked(
                    snap.SourceAppId,
                    snap.HasRealTitle,
                    snap.IsPlayingNow,
                    prevTitle,
                    prevArtist,
                    prevHasRealTitle,
                    snap.Title,
                    snap.Artist,
                    durationChanged,
                    effectiveDuration,
                    freshArtBytes: art.ArtReady && art.Outcome.Updated ? art.Outcome.Bytes : null,
                    freshArtAccent: art.ArtReady && art.Outcome.Updated ? art.Outcome.Accent : null,
                    out shouldRecordRecent,
                    out shouldUpdateRecentArt,
                    out shouldUpdateRecentDuration,
                    out artBytesToRecord,
                    out accentToRecord);

                artVersion = ++_artVersion;
                seekGeneration = _seekGeneration;
                recentWriteGen = Interlocked.Read(ref _recentWriteGeneration);
                recentWriteEpoch = _recentStore.CurrentWriteEpoch;
            }
        }
        finally
        {
            if (suspendHeld)
            {
                lock (_stateLock)
                {
                    if (_lyricFetchSuspendDepth > 0) _lyricFetchSuspendDepth--;
                }
            }
        }

        if (lyricSourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);

        return new MediaCommitResult(
            trackChanged,
            shouldChase,
            shouldFallbackArtwork,
            shouldRecordRecent,
            shouldUpdateRecentArt,
            shouldUpdateRecentDuration,
            seekGeneration,
            artBytesToRecord,
            accentToRecord,
            artVersion,
            recentWriteGen,
            recentWriteEpoch,
            trackBannerToNotify);
    }

    private void PublishAndScheduleFollowups(
        GlobalSystemMediaTransportControlsSession session,
        MediaSnapshot snap,
        InitialArtworkResult art,
        MediaCommitResult commit)
    {
        // PublishFromCache 内部已根据下一句歌词边界与歌名驻留精准排程，不再多调一次 RestartTick 覆盖为 110ms
        PublishFromCache();

        if (commit.ShouldRecordRecent)
        {
            EnqueueRecentTrackRecord(
                snap.Title,
                snap.Artist,
                snap.Album,
                snap.SourceAppId,
                commit.ArtBytesToRecord,
                RecentMediaStore.FormatAccentHex(commit.AccentToRecord),
                sourceTrackId: ExtractSourceTrackId(snap.SourceAppId, snap.Genre),
                durationSeconds: snap.TrackDuration?.TotalSeconds,
                expectedGeneration: commit.RecentWriteGeneration,
                expectedEpoch: commit.RecentWriteEpoch);
        }
        else if (commit.ShouldUpdateRecentArt)
        {
            EnqueueRecentArtworkUpdate(
                commit.SeekGeneration,
                snap.Title,
                snap.Artist,
                commit.ArtBytesToRecord,
                commit.AccentToRecord,
                expectedGeneration: commit.RecentWriteGeneration,
                expectedEpoch: commit.RecentWriteEpoch);
        }
        else if (commit.ShouldUpdateRecentDuration)
        {
            EnqueueRecentDurationUpdate(
                snap.Title,
                snap.Artist,
                snap.SourceAppId,
                snap.Album,
                snap.TrackDuration?.TotalSeconds,
                ExtractSourceTrackId(snap.SourceAppId, snap.Genre),
                expectedGeneration: commit.RecentWriteGeneration,
                expectedEpoch: commit.RecentWriteEpoch);
        }

        if (commit.TrackBannerToNotify is not null && !IsDisposed && !_visualsSuspended)
        {
            TrackChanged?.Invoke(commit.TrackBannerToNotify);
        }

        if (!art.ArtReady)
        {
            if (commit.TrackChanged) CancelChase();
            _ = CompleteDeferredArtworkAsync(
                session,
                snap.Title,
                snap.Artist,
                snap.RawArtist,
                snap.Album,
                snap.TrackDuration,
                snap.Genre,
                snap.HasRealTitle,
                snap.Thumbnail,
                art.BaselineThumbHash,
                commit.TrackChanged,
                commit.ArtVersion,
                art.Task);
            return;
        }

        if (art.Outcome.Updated || art.Outcome.Cleared) CancelChase();
        else if (commit.ShouldChase) StartArtworkChase();

        if (commit.ShouldFallbackArtwork)
        {
            _ = FetchFallbackArtworkAsync(
                snap.Title, snap.Artist, snap.RawArtist, snap.Genre, snap.Album, snap.TrackDuration);
        }
    }

    private async Task CompleteDeferredArtworkAsync(
        GlobalSystemMediaTransportControlsSession session,
        string title,
        string artist,
        string searchArtist,
        string album,
        TimeSpan? trackDuration,
        string genre,
        bool hasRealTitle,
        IRandomAccessStreamReference? thumbnail,
        string baselineThumbHash,
        bool hadTrackChange,
        long expectedArtVersion,
        Task<ArtworkOutcome> artTask)
    {
        try
        {
            var artOutcome = await artTask.ConfigureAwait(false);
            if (_disposed) return;

            bool shouldChase;
            bool shouldFallbackArtwork;
            bool shouldUpdateRecentArt = false;
            long artGeneration = 0;
            long artWriteGen = 0;
            long artWriteEpoch = 0;
            var hasThumbRef = thumbnail is not null;

            lock (_stateLock)
            {
                if (_disposed || !ReferenceEquals(session, _session)
                    || _artVersion != expectedArtVersion
                    || _cachedTitle != title || _cachedArtist != artist
                    || _cachedSearchArtist != searchArtist || _cachedGenre != genre)
                {
                    return;
                }

                ApplyLateArtworkLocked(artOutcome, hasRealTitle, out shouldUpdateRecentArt, out artWriteGen, out artWriteEpoch);
                if (artOutcome.Updated)
                {
                    artGeneration = _seekGeneration;
                }

                var artworkChanged = artOutcome.Updated || artOutcome.Cleared;
                shouldChase = !artworkChanged && (hadTrackChange || (hasThumbRef && _cachedArtwork is null));
                shouldFallbackArtwork = ShouldRequestOnlineFallbackArtwork(
                    _lyrics is not null, hasRealTitle, _cachedArtwork is not null, hasThumbRef);
            }

            if (artOutcome.Updated || artOutcome.Cleared)
            {
                CancelChase();
                PublishFromCache();
                if (shouldUpdateRecentArt)
                {
                    EnqueueRecentArtworkUpdate(
                        artGeneration, title, artist, artOutcome.Bytes, artOutcome.Accent, DateTimeOffset.UtcNow,
                        artWriteGen, artWriteEpoch);
                }
                if (artOutcome.Updated && hasRealTitle && !IsDisposed)
                {
                    TrackArtworkUpdated?.Invoke(new MediaTrackBannerInfo(title, artist, artOutcome.Image, artOutcome.Accent));
                }
            }
            else if (shouldChase)
            {
                StartArtworkChase();
            }

            if (shouldFallbackArtwork)
            {
                _ = FetchFallbackArtworkAsync(title, artist, searchArtist, genre, album, trackDuration);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 延迟封面加载失败: {ex.Message}");
            LogDiagRateLimited("art-deferred", $"延迟封面加载失败 ({ex.GetType().Name}): {ex.Message}");
        }
    }

    internal static bool ShouldRequestOnlineFallbackArtwork(
        bool lyricsEnabled, bool hasRealTitle, bool hasCachedArtwork, bool hasThumbRef)
        => lyricsEnabled && hasRealTitle && !hasCachedArtwork && !hasThumbRef;

    private readonly record struct ArtworkOutcome(bool Updated, bool Cleared, string? Hash, ImageSource? Image, Color? Accent, byte[]? Bytes);

    /// <summary>
    /// 读取缩略图并在内容真的变化时解码（不直接修改实例字段，便于原子提交）。
    /// </summary>
    private static async Task<ArtworkOutcome> PrepareArtworkAsync(
        IRandomAccessStreamReference? thumbnail, string currentHash)
    {
        if (thumbnail is null)
        {
            return currentHash.Length == 0
                ? default
                : new ArtworkOutcome(Updated: false, Cleared: true, Hash: null, Image: null, Accent: null, Bytes: null);
        }

        var bytes = await ReadThumbnailBytesAsync(thumbnail).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0) return default;

        var hash = Convert.ToHexString(SHA256.HashData(bytes), 0, 8);
        if (hash == currentHash) return default;

        var (image, accent) = DecodeArtwork(bytes);

        // 解码失败时不记哈希（避免固化一次偶发失败），也不取消追查
        if (image is null) return default;

#if DEBUG
        Interlocked.Increment(ref DebugArtLoadCount);
        DebugThumbHash = hash;
#endif
        return new ArtworkOutcome(Updated: true, Cleared: false, Hash: hash, Image: image, Accent: accent, Bytes: bytes);
    }

    private static async Task<byte[]?> ReadThumbnailBytesAsync(IRandomAccessStreamReference thumbnail)
    {
        try
        {
            // 两步 WinRT 调用都带超时：超时后主动取消操作，并在后台完成时安全 Dispose 原生流防句柄泄漏
            var openOp = thumbnail.OpenReadAsync();
            var openTask = openOp.AsTask();
            Windows.Storage.Streams.IRandomAccessStreamWithContentType stream;
            try
            {
                stream = await openTask.WaitAsync(WinRtCallTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                try { openOp.Cancel(); } catch { }
                _ = openTask.ContinueWith(
                    static t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            try { t.Result?.Dispose(); } catch { }
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return null;
            }

            using (stream)
            {
                if (stream.Size == 0 || stream.Size > MaxThumbnailBytes) return null;

                var requested = (uint)stream.Size;
                using var reader = new DataReader(stream);
                var loadOp = reader.LoadAsync(requested);
                uint loaded;
                try
                {
                    loaded = await loadOp.AsTask().WaitAsync(WinRtCallTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    try { loadOp.Cancel(); } catch { }
                    return null;
                }

                if (loaded == 0) return null;

                var bytes = new byte[loaded];
                reader.ReadBytes(bytes);
                reader.DetachStream();
                return bytes;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 缩略图读取失败: {ex.Message}");
            return null;
        }
    }

    private static (ImageSource?, Color?) DecodeArtwork(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = ms;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 192;   // 展开态最大只用到 88px，192 足够且省内存
            bitmap.EndInit();
            bitmap.Freeze();                 // 冻结后可跨线程传给 UI

            return (bitmap, ArtworkColor.Extract(bitmap));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 封面解码失败: {ex.Message}");
            return (null, null);
        }
    }

    // ================= 缩略图追查 =================

    private void StartArtworkChase()
    {
        CancelChase();
        if (IsDisposed) return;

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _chaseCts, cts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
        if (IsDisposed)
        {
            CancelChase();
            return;
        }
        ChaseArtworkAsync(cts.Token).SafeFireAndForget("Media.ChaseArtwork");
    }

    private void CancelChase()
    {
        var cts = Interlocked.Exchange(ref _chaseCts, null);
        if (cts is null) return;

        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    /// <summary>在几个递增的时刻重查缩略图，直到它真的换了图或次数用尽。</summary>
    private async Task ChaseArtworkAsync(CancellationToken ct)
    {
        foreach (var delay in ChaseDelaysMs)
        {
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { return; }

            if (IsDisposed || ct.IsCancellationRequested) return;

            var session = GetSession();
            if (session is null) return;

            // 与 RefreshAsync 共用闸门，避免并发改缓存字段
            if (!await _refreshGate.WaitAsync(400, CancellationToken.None)) continue;

            try
            {
                if (IsDisposed || ct.IsCancellationRequested || !ReferenceEquals(session, GetSession())) return;

                var props = await session.TryGetMediaPropertiesAsync().AsTask()
                    .WaitAsync(WinRtCallTimeout).ConfigureAwait(false);
                if (props is null) continue;

                long chaseGeneration;
                string snapHash, snapTitle, snapArtist, snapGenre;
                lock (_stateLock)
                {
                    if (_disposed || !ReferenceEquals(session, _session)) return;
                    chaseGeneration = _seekGeneration;
                    snapHash = ResolveArtworkBaselineHash(_cachedThumbnailHash, _staleTrackThumbHash);
                    snapTitle = _cachedTitle;
                    snapArtist = _cachedArtist;
                    snapGenre = _cachedGenre;
                }

                var outcome = await PrepareArtworkAsync(props.Thumbnail, snapHash).ConfigureAwait(false);
                if (!outcome.Updated && !outcome.Cleared) continue;

                var committed = false;
                var shouldUpdateRecentArt = false;
                long chaseWriteGen = 0;
                long chaseWriteEpoch = 0;
                lock (_stateLock)
                {
                    if (!_disposed && ReferenceEquals(session, _session)
                        && chaseGeneration == _seekGeneration && _cachedTitle == snapTitle && _cachedArtist == snapArtist && _cachedGenre == snapGenre)
                    {
                        ApplyLateArtworkLocked(outcome, _cachedHasRealTitle, out shouldUpdateRecentArt, out chaseWriteGen, out chaseWriteEpoch);
                        committed = true;
                    }
                }

                if (committed)
                {
#if DEBUG
                    if (outcome.Updated) Interlocked.Increment(ref DebugChaseHitCount);
#endif
                    PublishFromCache();
                    if (outcome.Updated)
                    {
                        if (shouldUpdateRecentArt)
                        {
                            EnqueueRecentArtworkUpdate(
                                chaseGeneration, snapTitle, snapArtist, outcome.Bytes, outcome.Accent, DateTimeOffset.UtcNow,
                                chaseWriteGen, chaseWriteEpoch);
                        }
                        if (!string.IsNullOrWhiteSpace(snapTitle) && !IsDisposed)
                            TrackArtworkUpdated?.Invoke(new MediaTrackBannerInfo(snapTitle, snapArtist, outcome.Image, outcome.Accent));
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                // 含 TimeoutException：放弃这一步，闸门在 finally 中释放
                System.Diagnostics.Debug.WriteLine($"[media] 追查缩略图失败: {ex.Message}");
            }
            finally
            {
                _refreshGate.Release();
                // RefreshAsync 抢闸失败时只置 pending、依赖持闸者补跑；追查也持闸，
                // 释放后必须接手，否则追查期间到达的 MediaPropertiesChanged 会被吞掉
                if (!IsDisposed && Volatile.Read(ref _refreshPending) == 1)
                {
                    RunPendingRefresh();
                }
            }
        }

        // 同专辑连续切歌兜底：若追查全部耗尽仍无新封面，且播放器依然返回与旧歌一致的有效缩略图，
        // 说明两首歌本来共用同一张专辑封面，此时补采信它，避免同专辑曲目永久停在空白音符。
        if (!IsDisposed && !ct.IsCancellationRequested)
        {
            var sameAlbumSession = GetSession();
            if (sameAlbumSession is not null && await _refreshGate.WaitAsync(400, CancellationToken.None))
            {
                try
                {
                    long fallbackGen = 0;
                    string fbSameTitle = "", fbSameArtist = "", fbSameGenre = "";
                    bool needsSameAlbumAccept = false;
                    lock (_stateLock)
                    {
                        if (!_disposed && ReferenceEquals(sameAlbumSession, _session)
                            && _cachedArtwork is null && !string.IsNullOrEmpty(_staleTrackThumbHash))
                        {
                            needsSameAlbumAccept = true;
                            fallbackGen = _seekGeneration;
                            fbSameTitle = _cachedTitle;
                            fbSameArtist = _cachedArtist;
                            fbSameGenre = _cachedGenre;
                        }
                    }

                    if (needsSameAlbumAccept)
                    {
                        var props = await sameAlbumSession.TryGetMediaPropertiesAsync().AsTask()
                            .WaitAsync(WinRtCallTimeout).ConfigureAwait(false);
                        if (props?.Thumbnail is not null)
                        {
                            var sameOutcome = await PrepareArtworkAsync(props.Thumbnail, "").ConfigureAwait(false);
                            if (sameOutcome.Updated)
                            {
                                var committed = false;
                                var shouldUpdateRecentArt = false;
                                long chaseWriteGen = 0, chaseWriteEpoch = 0;
                                lock (_stateLock)
                                {
                                    if (!_disposed && ReferenceEquals(sameAlbumSession, _session)
                                        && _cachedArtwork is null
                                        && fallbackGen == _seekGeneration
                                        && _cachedTitle == fbSameTitle && _cachedArtist == fbSameArtist && _cachedGenre == fbSameGenre)
                                    {
                                        ApplyLateArtworkLocked(sameOutcome, _cachedHasRealTitle, out shouldUpdateRecentArt, out chaseWriteGen, out chaseWriteEpoch);
                                        committed = true;
                                    }
                                }

                                if (committed)
                                {
                                    PublishFromCache();
                                    if (shouldUpdateRecentArt)
                                    {
                                        EnqueueRecentArtworkUpdate(
                                            fallbackGen, fbSameTitle, fbSameArtist, sameOutcome.Bytes, sameOutcome.Accent, DateTimeOffset.UtcNow,
                                            chaseWriteGen, chaseWriteEpoch);
                                    }
                                    if (!string.IsNullOrWhiteSpace(fbSameTitle) && !IsDisposed)
                                        TrackArtworkUpdated?.Invoke(new MediaTrackBannerInfo(fbSameTitle, fbSameArtist, sameOutcome.Image, sameOutcome.Accent));
                                    return;
                                }
                            }
                        }
                    }
                }
                catch { }
                finally
                {
                    _refreshGate.Release();
                    if (!IsDisposed && Volatile.Read(ref _refreshPending) == 1)
                        RunPendingRefresh();
                }
            }
        }

        // 追查用尽后如果依然没有封面，且用户开启了歌词/联网权限且曲目名有效，尝试在线兜底拉取
        string? fbTitle = null, fbArtist = null, fbSearchArtist = null, fbAlbum = null, fbGenre = null;
        TimeSpan? fbDuration = null;
        var shouldFallback = false;
        lock (_stateLock)
        {
            if (!_disposed && _cachedArtwork is null && _cachedHasRealTitle && _lyrics is not null)
            {
                shouldFallback = true;
                fbTitle = _cachedTitle;
                fbArtist = _cachedArtist;
                fbSearchArtist = _cachedSearchArtist;
                fbAlbum = _cachedAlbum;
                fbDuration = _cachedDuration;
                fbGenre = _cachedGenre;
            }
        }

        if (shouldFallback)
        {
            _ = FetchFallbackArtworkAsync(fbTitle!, fbArtist!, fbSearchArtist!, fbGenre!, fbAlbum, fbDuration);
        }
    }

    /// <summary>
    /// 当本地媒体控件未提供封面时，异步从网易云获取高清专辑封面兜底（受 LyricsEnabled 隐私开关约束）。
    /// </summary>
    private async Task FetchFallbackArtworkAsync(
        string title, string artist, string searchArtist, string genre, string? album, TimeSpan? duration)
    {
        try
        {
            long generation;
            LyricsService? lyrics;
            lock (_stateLock)
            {
                generation = _seekGeneration;
                if (_disposed || _lyrics is null || !_cachedHasRealTitle
                    || _cachedAlbum != album || _cachedSearchArtist != searchArtist
                    || RecentMediaStore.DurationChanged(_committedDuration?.TotalSeconds, duration?.TotalSeconds)
                    || _cachedTitle != title || _cachedArtist != artist || _cachedGenre != genre
                    || _cachedArtwork is not null)
                {
                    return;
                }
                lyrics = _lyrics;
            }

            var bytes = await lyrics.FetchAlbumArtworkBytesAsync(
                title, searchArtist, genre, album, duration).ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0) return;

            var (image, accent) = DecodeArtwork(bytes);
            if (image is null) return;

            var committed = false;
            var shouldUpdateRecentArt = false;
            long fbWriteGen = 0;
            long fbWriteEpoch = 0;
            lock (_stateLock)
            {
                // 切歌（含同名不同艺人/流派）、已注销、关闭联网或本地缩略图已解析成功，则不覆盖
                if (!_disposed && ReferenceEquals(_lyrics, lyrics) && _cachedHasRealTitle && generation == _seekGeneration
                    && _cachedTitle == title && _cachedArtist == artist && _cachedGenre == genre
                    && _cachedArtwork is null)
                {
                    _cachedArtwork = image;
                    _cachedArtworkBytes = ShouldRetainArtworkBytesLocked(_cachedSourceAppId, _cachedHasRealTitle)
                        ? bytes
                        : null;
                    _cachedAccent = accent;
                    shouldUpdateRecentArt = _currentTrackRecorded
                        && !_suppressCurrentTrackRecordUntilChange
                        && !ShouldIgnoreSessionSource(_cachedSourceAppId, _ignoreBrowserMedia);
                    fbWriteGen = Interlocked.Read(ref _recentWriteGeneration);
                    fbWriteEpoch = _recentStore.CurrentWriteEpoch;
                    committed = true;
                }
            }

            if (committed)
            {
                PublishFromCache();
                if (shouldUpdateRecentArt)
                {
                    EnqueueRecentArtworkUpdate(generation, title, artist, bytes, accent, DateTimeOffset.UtcNow, fbWriteGen, fbWriteEpoch);
                }
                if (!IsDisposed)
                    TrackArtworkUpdated?.Invoke(new MediaTrackBannerInfo(title, artist, image, accent));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 封面兜底拉取失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 非阻塞快照发布闸门（纯逻辑，支持独立并发单测与零分配热路径）：
    /// - <paramref name="coalesceIfBusy"/> 为 <c>false</c>（定时器 tick）：抢闸失败直接跳过并返回 <c>false</c>，
    ///   不置挂起标志，防止耗时超过 110ms 周期时回调在线程池持续堆积；
    /// - <paramref name="coalesceIfBusy"/> 为 <c>true</c>（封面/切歌/seek 等直调）：先置 <paramref name="pending"/> 再抢闸，
    ///   繁忙时立即返回，由当前持闸者在释放前循环合并补跑，确保重要状态不丢失且发布顺序不倒挂。
    /// </summary>
    internal static bool RunWithPublishGate<TState>(
        ref int gate,
        ref int pending,
        bool coalesceIfBusy,
        TState state,
        Func<TState, bool> shouldAbort,
        Action<TState> body)
    {
        if (shouldAbort(state)) return false;

        if (coalesceIfBusy)
        {
            Interlocked.Exchange(ref pending, 1);
        }

        var entered = false;
        while (true)
        {
            if (Interlocked.CompareExchange(ref gate, 1, 0) != 0)
            {
                return entered;
            }

            entered = true;
            try
            {
                do
                {
                    Interlocked.Exchange(ref pending, 0);
                    if (shouldAbort(state)) return true;
                    body(state);
                }
                while (!shouldAbort(state) && Volatile.Read(ref pending) == 1);
            }
            finally
            {
                Interlocked.Exchange(ref gate, 0);
            }

            // 边界窗口兜底：在检查 pending == 0 之后、释放 gate 之前，
            // 若直调线程刚好置入 pending = 1 并因抢闸失败返回，由此处接手再进闸补跑一次。
            if (shouldAbort(state) || Volatile.Read(ref pending) != 1)
            {
                return true;
            }
        }
    }

    /// <summary>周期发布定时器回调：上一轮仍在发布时直接跳过，防止耗时超 110ms 时回调叠加。</summary>
    internal void OnPublishTimerTick()
    {
        // Suppress the timer only at entry. A direct SMTC event may be waiting
        // for this owner to drain it if suspension happens while holding the gate.
        if (_visualsSuspended) return;
        var isMta = Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA;
        var ran = RunWithPublishGate(
            ref _publishGate,
            ref _publishPending,
            coalesceIfBusy: false,
            this,
            isMta
                ? static p => p.IsDisposed
                : static p => p.IsDisposed || Volatile.Read(ref p._deferredMtaPublish) != 0,
            static p => p.PublishFromCacheCore());
        if (ran) FlushDeferredMtaPublish();
    }

    /// <summary>用缓存的标题/封面加上实时进度，合成一个活动快照发出去；并发直调时合并补跑。</summary>
    internal void PublishFromCache()
    {
        var isMta = Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA;
        var ran = RunWithPublishGate(
            ref _publishGate,
            ref _publishPending,
            coalesceIfBusy: true,
            this,
            isMta
                ? static p => p.IsDisposed
                : static p => p.IsDisposed || Volatile.Read(ref p._deferredMtaPublish) != 0,
            static p => p.PublishFromCacheCore());
        if (ran) FlushDeferredMtaPublish();
    }

    private void FlushDeferredMtaPublish()
    {
        if (Interlocked.Exchange(ref _deferredMtaPublish, 0) == 1 && !IsDisposed)
        {
            ThreadPool.QueueUserWorkItem(static state => ((MediaSessionProvider)state!).PublishFromCache(), this);
        }
    }

    private void PublishFromCacheCore()
    {
        GlobalSystemMediaTransportControlsSession? session;
        bool lyricsEnabled;
        bool noSessionSourceReset = false;
        lock (_stateLock)
        {
            if (_disposed) return;
            session = _session;
            lyricsEnabled = _lyrics is not null;
            if (session is null)
            {
                _hasActiveOrPausedMedia = false;
                _netEaseEvidence.Reset();
                _netEaseAudioConfirmed = false;
                _lastPublishedMediaState = PublishedMediaState.None;
                noSessionSourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
            }
        }

        if (noSessionSourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);

        if (session is null)
        {
            NotifyCurrentTrackChangedIfNeeded(null);
            _pipelineCalibrator.InvalidatePending(resetPauseBaseline: true);
            SyncAudioPulseCalibrationArmed();
            UpdatePipelineCalibrationDelta(0, republish: false);
            // 压根没有媒体会话，和"歌词功能被关掉"是两件事。
            // 不区分的话探针停在初始值 off，而 off 在文档里的含义是"功能未开启" ——
            // 于是"没在放歌"读起来就像"你把歌词关了"，这正是这套探针要消除的歧义。
            DebugLyricState = lyricsEnabled ? "nosession" : "off";
            if (!IsDisposed) ActivityChanged?.Invoke(null);
            return;
        }

        try
        {
            var playback = session.GetPlaybackInfo();
            var status = playback?.PlaybackStatus;
            var playbackRate = 1.0;
            try { playbackRate = NormalizePlaybackRate(playback?.PlaybackRate); } catch { }
            var canSeekControl = true;
            try
            {
                if (playback?.Controls is { } controls)
                    canSeekControl = controls.IsPlaybackPositionEnabled;
            }
            catch
            {
                canSeekControl = true;
            }

            // 每个 tick 只读一次 timeline，同时供给歌词与进度条
            GlobalSystemMediaTransportControlsSessionTimelineProperties? timeline = null;
            try { timeline = session.GetTimelineProperties(); } catch { }
            var (snapRaw, snapDur, snapUpdatedUtc) = ExtractTimelineMetrics(timeline);

            PublishStateCore(
                session,
                isSynthetic: false,
                status,
                canSeekControl,
                snapRaw,
                snapDur,
                snapUpdatedUtc,
                playbackRate);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[media] 发布失败: {ex.Message}");
            LogDiagRateLimited("publish", $"PublishFromCache 异常 ({ex.GetType().Name}): {ex.Message}");
        }
    }

    internal void SetSyntheticTrackForTest(
        string sourceAppId,
        string title,
        string artist = "",
        string album = "",
        string genre = "",
        bool hasRealTitle = true,
        TimeSpan? trackDuration = null,
        bool isPlayingNow = false,
        DateTime? timelineUpdatedUtc = null,
        DateTime? trackChangedUtc = null,
        Action? onBeforeCancelLyrics = null)
    {
        var cleanTitle = hasRealTitle && !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : Loc.Island.UnknownTrack;
        var cleanRawArtist = (artist ?? "").Trim();
        var cleanAlbum = (album ?? "").Trim();
        var cleanArtist = !string.IsNullOrWhiteSpace(cleanRawArtist) ? cleanRawArtist : cleanAlbum;
        var cleanAppId = (sourceAppId ?? "").Trim();
        var cleanGenre = genre ?? "";

        LyricsService? preCancelLyrics = null;
        lock (_stateLock)
        {
            if (_disposed) return;
            var preTrackChanged = IsTrackIdentityChanged(
                _cachedTitle, _cachedArtist, _cachedSearchArtist, _cachedAlbum, _cachedSourceAppId, _cachedGenre,
                cleanTitle, cleanArtist, cleanRawArtist, cleanAlbum, cleanAppId, cleanGenre);
            var preNcmEnriched = !preTrackChanged && IsNcmIdEnriched(_cachedGenre, cleanGenre);
            var preDurInvalidate = !preTrackChanged
                && ShouldInvalidateLyricsOnDurationChange(_committedDuration, trackDuration, cleanGenre);
            if ((preTrackChanged || preNcmEnriched || preDurInvalidate) && _lyrics is not null)
            {
                preCancelLyrics = _lyrics;
                _lyricFetchSuspendDepth++;
            }
        }

        var suspendHeld = preCancelLyrics is not null;
        bool sourceReset = false;
        try
        {
            if (preCancelLyrics is not null)
            {
                onBeforeCancelLyrics?.Invoke();
                preCancelLyrics.CancelPendingLyricFetches();
            }

            lock (_stateLock)
            {
                if (suspendHeld)
                {
                    if (_lyricFetchSuspendDepth > 0) _lyricFetchSuspendDepth--;
                    suspendHeld = false;
                }
                if (_disposed) return;
                _syntheticSessionAttached = true;

                var hadPreviousTrack = _cachedHasRealTitle || !string.IsNullOrEmpty(_cachedTitle);
                var prevTimelineUpdatedUtc = _lastTimelineUpdatedUtc != DateTime.MinValue
                    ? _lastTimelineUpdatedUtc
                    : _cachedTimelineUpdatedUtc;

                var trackChanged = IsTrackIdentityChanged(
                    _cachedTitle, _cachedArtist, _cachedSearchArtist, _cachedAlbum, _cachedSourceAppId, _cachedGenre,
                    cleanTitle, cleanArtist, cleanRawArtist, cleanAlbum, cleanAppId, cleanGenre);
                var ncmEnriched = !trackChanged && IsNcmIdEnriched(_cachedGenre, cleanGenre);
                var lyricDurationInvalidate = !trackChanged
                    && ShouldInvalidateLyricsOnDurationChange(_committedDuration, trackDuration, cleanGenre);
                if (trackChanged) _earPlaybackGeneration++;

                var prevDuration = _committedDuration ?? _cachedDuration;
                var nowUtc = trackChangedUtc ?? DateTime.UtcNow;
                var nowTick = _clockMs();
                var effectiveDuration = trackDuration;
                if (trackChanged && IsStalePreSwitchTimeline(
                    hadPreviousTrack, nowUtc, nowTick, prevTimelineUpdatedUtc, timelineUpdatedUtc ?? DateTime.MinValue, nowTick,
                    sampleRaw: null, prevTrackDuration: prevDuration, sampleDuration: trackDuration))
                {
                    effectiveDuration = null;
                }

                _cachedTitle = cleanTitle;
                _cachedArtist = cleanArtist;
                _cachedSearchArtist = cleanRawArtist;
                _cachedAlbum = cleanAlbum;
                _cachedSourceAppId = cleanAppId;
                _cachedGenre = cleanGenre;
                _cachedHasRealTitle = hasRealTitle && !string.IsNullOrWhiteSpace(title);

                if (effectiveDuration is not null || trackChanged)
                {
                    _cachedDuration = effectiveDuration;
                    _committedDuration = effectiveDuration;
                }

                if (trackChanged)
                {
                    _seekGeneration++;
                    _lyricLines = null;
                    sourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
                    _timerElapsed = TimeSpan.Zero;
                    _timerLastTickMs = 0;
                    _timerWasPlaying = false;
                    _trackChangedAt = DateTimeOffset.Now;
                    _trackChangedTickMs = nowTick;
                    _trackChangedUtc = nowUtc;
                    _trackSwitchFromPrevious = hadPreviousTrack;
                    _prevTrackTimelineUpdatedUtc = prevTimelineUpdatedUtc;
                    _prevTrackDuration = prevDuration;
                    _currentTrackRecorded = false;
                    ResetCachedStateLocked(clearTrackAndArtwork: false);

                    if (isPlayingNow)
                    {
                        _cachedSessionActive = true;
                        _cachedSessionPlaying = true;
                        _timerWasPlaying = true;
                        _timerLastTickMs = nowTick;
                    }
                }
                else if (ncmEnriched || lyricDurationInvalidate)
                {
                    _lyricLines = null;
                    _lyricConfigGeneration++;
                    sourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
                }
            }
        }
        finally
        {
            if (suspendHeld)
            {
                lock (_stateLock)
                {
                    if (_lyricFetchSuspendDepth > 0) _lyricFetchSuspendDepth--;
                }
            }
        }

        if (sourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);
    }

    internal void PublishSyntheticStateForTest(
        PlaybackStatus? status,
        TimeSpan? timelineRaw = null,
        TimeSpan? timelineDuration = null,
        DateTime? timelineUpdatedUtc = null,
        bool canSeekControl = true,
        double playbackRate = 1.0,
        bool freshTimelineEvent = false)
    {
        if (freshTimelineEvent)
        {
            lock (_stateLock)
            {
                if (!_disposed && _syntheticSessionAttached)
                    _timelineEventSeq++;
            }
        }
        PublishStateCore(
            session: null,
            isSynthetic: true,
            status,
            canSeekControl,
            timelineRaw,
            timelineDuration,
            timelineUpdatedUtc ?? DateTime.MinValue,
            NormalizePlaybackRate(playbackRate));
    }

    internal void ClearSyntheticSessionForTest()
    {
        bool sourceReset;
        lock (_stateLock)
        {
            if (_disposed) return;
            _syntheticSessionAttached = false;
            _hasActiveOrPausedMedia = false;
            _lastPublishedMediaState = PublishedMediaState.None;
            ResetCachedStateLocked(clearTrackAndArtwork: true);
            sourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
            LastScheduledTickDelayMsForTest = -1;
        }
        if (sourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);
        if (!IsDisposed) ActivityChanged?.Invoke(null);
    }

    private void PublishStateCore(
        GlobalSystemMediaTransportControlsSession? session,
        bool isSynthetic,
        PlaybackStatus? status,
        bool canSeekControl,
        TimeSpan? snapRaw,
        TimeSpan? snapDur,
        DateTime snapUpdatedUtc,
        double playbackRate = 1.0)
    {
        bool SessionMatchesLocked() => isSynthetic ? _syntheticSessionAttached : ReferenceEquals(_session, session);

        void StopTick()
        {
            LastScheduledTickDelayMsForTest = -1;
            if (!isSynthetic) SetTickTimer(Timeout.InfiniteTimeSpan);
        }

        void ScheduleTick(int dueMs, int periodMs)
        {
            LastScheduledTickDelayMsForTest = dueMs;
            if (!isSynthetic && session is not null) ScheduleNextTick(session, dueMs, periodMs);
        }

        // 已停止/关闭的会话不占用岛体
        if (status is null
            or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed
            or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped)
        {
            bool stoppedSourceReset = false;
            lock (_stateLock)
            {
                if (!_disposed && SessionMatchesLocked())
                {
                    _hasActiveOrPausedMedia = false;
                    _cachedSessionActive = false;
                    _cachedSessionPlaying = false;
                    _netEaseEvidence.Reset();
                    _netEaseAudioConfirmed = false;
                    _lastPublishedMediaState = PublishedMediaState.None;
                    stoppedSourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
                }
            }
            if (stoppedSourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);
            _pipelineCalibrator.InvalidatePending(resetPauseBaseline: true);
            SyncAudioPulseCalibrationArmed();
            UpdatePipelineCalibrationDelta(0, republish: false);
            StopTick();
            if (!IsDisposed) ActivityChanged?.Invoke(null);
            return;
        }

        var nowTick = _clockMs();
        string preSourceAppId;
        bool preHasRealTitle;
        bool applicable;
        bool needMeasure = false;
        long preSeekGen;
        long preDeviceGen;

        lock (_stateLock)
        {
            if (_disposed || !SessionMatchesLocked()) return;

            preSourceAppId = _cachedSourceAppId;
            preHasRealTitle = _cachedHasRealTitle;
            preSeekGen = _seekGeneration;
            preDeviceGen = _audioDeviceGeneration;
            applicable = NetEasePlaybackEvidence.Applicable(preSourceAppId, preHasRealTitle, status);
            if (!applicable)
            {
                _netEaseEvidence.Reset();
                _netEaseAudioConfirmed = false;
            }
            else
            {
                needMeasure = _netEaseEvidence.Due(nowTick);
            }
        }

        NetEasePlaybackEvidence.Signal? measuredSignal = null;
        if (applicable && needMeasure)
        {
            if (_netEaseSignalProbe is not null)
            {
                measuredSignal = _netEaseSignalProbe();
            }
            else if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            {
                measuredSignal = NetEasePlaybackEvidence.Measure();
            }
            else
            {
                // 切勿在 WPF STA 线程上枚举 CoreAudio 会话或把 Unknown 误判为静音：
                // 释放 _publishGate 后由外层派发到 MTA 线程池重跑，避免持闸期间同线程被 _publishPending 反复拉回空转
                if (!isSynthetic) Volatile.Write(ref _deferredMtaPublish, 1);
                return;
            }
        }

        var isPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var isPaused = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;
        var usingNetEaseFallback = false;
        var netEasePollDelayMs = -1;

        TimeSpan? position, duration, cachedDuration;
        string title, artist, searchArtist, album, genre, sourceAppId;
        bool hasRealTitle;
        ImageSource? artwork;
        Color? accent;
        LyricsService? lyrics;
        LyricLine[]? lines;
        LyricSourceKind cachedLyricSource;
        DateTimeOffset trackChangedAt;
        TimeSpan? lastValidPosition;
        TimeSpan timerElapsed;
        bool shouldRecordOnResume = false;
        bool freshPlaybackStarted = false;
        byte[]? artBytesToRecord = null;
        string? accentHexToRecord = null;
        long publishGeneration;
        long lyricConfigGeneration;
        long publishWriteGen = 0;
        long publishWriteEpoch = 0;
        int lyricOffsetMs;
        int outputLatencyMs;
        long osSleepMs = 0;
        bool suppressEmit = false;
        bool emitNullInstead = false;
        bool emitExitedFallbackPaused = false;
        bool fallbackSourceReset = false;
        bool lyricFetchSuspended = false;
        LyricsService? staleDurationLyricsToCancel = null;

        lock (_stateLock)
        {
            if (_disposed || !SessionMatchesLocked()) return;

            if (applicable)
            {
                // 锁外采样期间若已切歌或切换音频设备，丢弃陈旧样本并触发补采，绝不串用旧歌/旧设备的声音证据
                if (measuredSignal is not null
                    && (_seekGeneration != preSeekGen
                        || _audioDeviceGeneration != preDeviceGen
                        || _cachedHasRealTitle != preHasRealTitle
                        || !string.Equals(_cachedSourceAppId, preSourceAppId, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!isSynthetic) Interlocked.Exchange(ref _publishPending, 1);
                    return;
                }

                var sampleTick = _clockMs();
                var confirmed = measuredSignal is { } sig
                    ? _netEaseEvidence.Observe(sig, sampleTick)
                    : _netEaseEvidence.Confirmed;
                netEasePollDelayMs = _netEaseEvidence.Delay(sampleTick);

                var wasConfirmed = _netEaseAudioConfirmed;
                _netEaseAudioConfirmed = confirmed;

                if (confirmed)
                {
                    usingNetEaseFallback = true;
                    isPlaying = true;
                    isPaused = false;
                }
                else
                {
                    usingNetEaseFallback = false;
                    isPlaying = false;
                    isPaused = false;
                    _cachedSessionActive = false;
                    _cachedSessionPlaying = false;
                    _cachedCanSeekControl = false;
                    _cachedTimelineRaw = null;
                    _cachedTimelineUpdatedUtc = DateTime.MinValue;
                    AdvanceTimerLocked(false, sampleTick, osSleepMs: 0, playbackRate: 1.0);
                    _lastValidPosition = null;
                    _lastValidPositionTickMs = 0;
                    _posWasPlaying = false;
                    ClearOptimisticSeekLocked();
                    fallbackSourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);

                    if (measuredSignal == NetEasePlaybackEvidence.Signal.Muted)
                    {
                        _hasActiveOrPausedMedia = false;
                        if (_lastPublishedMediaState != PublishedMediaState.None)
                        {
                            _lastPublishedMediaState = PublishedMediaState.None;
                            emitNullInstead = true;
                        }
                        else
                        {
                            suppressEmit = true;
                        }
                    }
                    else if (wasConfirmed)
                    {
                        _hasActiveOrPausedMedia = false;
                        _lastPublishedMediaState = PublishedMediaState.PausedDwell;
                        emitExitedFallbackPaused = true;
                    }
                    else if (_lastPublishedMediaState == PublishedMediaState.Playing)
                    {
                        _hasActiveOrPausedMedia = false;
                        _lastPublishedMediaState = PublishedMediaState.None;
                        emitNullInstead = true;
                    }
                    else
                    {
                        suppressEmit = true;
                    }
                }
            }

            hasRealTitle = _cachedHasRealTitle;
            title = hasRealTitle ? _cachedTitle : Loc.Island.UnknownTrack;
            artist = _cachedArtist;
            searchArtist = _cachedSearchArtist;
            album = _cachedAlbum;
            sourceAppId = _cachedSourceAppId;
            genre = _cachedGenre;
            artwork = _cachedArtwork;
            accent = _cachedAccent;
            lyrics = _lyrics;
            lines = _lyricLines;
            lyricFetchSuspended = _lyricFetchSuspendDepth > 0;
            cachedLyricSource = CurrentLyricSource;
            trackChangedAt = _trackChangedAt;
            publishGeneration = _seekGeneration;
            lyricConfigGeneration = _lyricConfigGeneration;
            publishWriteGen = Interlocked.Read(ref _recentWriteGeneration);
            publishWriteEpoch = _recentStore.CurrentWriteEpoch;
            lyricOffsetMs = _lyricOffsetMs;
            outputLatencyMs = _outputLatencyMs;

            if (suppressEmit || emitNullInstead || emitExitedFallbackPaused)
            {
                position = null;
                duration = null;
                cachedDuration = null;
                lastValidPosition = null;
                timerElapsed = TimeSpan.Zero;
            }
            else if (usingNetEaseFallback)
            {
                freshPlaybackStarted = DetectFreshPlaybackStart(
                    _hasActiveOrPausedMedia, nowPlaying: true, nowPaused: false, out _hasActiveOrPausedMedia);

                _cachedSessionActive = true;
                _cachedSessionPlaying = true;
                _cachedCanSeekControl = false;
                _cachedTimelineRaw = null;
                _cachedTimelineUpdatedUtc = DateTime.MinValue;
                _lastPublishedMediaState = PublishedMediaState.Playing;

                // 网易云 Opened 音频证据兜底：不推进内置假计时器、不外推静止时间轴、不伪造进度与歌词
                AdvanceTimerLocked(false, _clockMs(), osSleepMs: 0, playbackRate: 1.0);
                _lastValidPosition = null;
                _lastValidPositionTickMs = 0;
                _posWasPlaying = false;
                ClearOptimisticSeekLocked();
                fallbackSourceReset = TrySetCurrentLyricSourceLocked(LyricSourceKind.None);

                position = null;
                duration = null;
                cachedDuration = null;
                lastValidPosition = null;
                timerElapsed = TimeSpan.Zero;

                shouldRecordOnResume = TryTakeResumeRecordLocked(
                    isPlaying: true,
                    title,
                    artist,
                    sourceAppId,
                    accent,
                    out artBytesToRecord,
                    out accentHexToRecord);
            }
            else
            {
                freshPlaybackStarted = DetectFreshPlaybackStart(
                    _hasActiveOrPausedMedia, isPlaying, isPaused, out _hasActiveOrPausedMedia);

                _cachedSessionActive = true;
                _cachedSessionPlaying = isPlaying;
                _cachedPlaybackRate = playbackRate;
                _cachedCanSeekControl = canSeekControl;
                _cachedTimelineRaw = snapRaw;
                _cachedTimelineUpdatedUtc = snapUpdatedUtc;
                _lastPublishedMediaState = isPlaying ? PublishedMediaState.Playing : PublishedMediaState.PausedDwell;

                var posNowTick = _clockMs();
                var posNowUnbiased = _unbiasedClockMs();
                osSleepMs = SampleOsSleepGapLocked(posNowTick, posNowUnbiased);

                if (isPlaying && !_timerWasPlaying) _earPlaybackGeneration++;
                AdvanceTimerLocked(isPlaying, posNowTick, osSleepMs, playbackRate);
                (position, duration) = ComputePositionLocked(
                    snapRaw, snapDur, snapUpdatedUtc, isPlaying, playbackRate, posNowTick, osSleepMs);

                if (duration is { } d && d > TimeSpan.Zero)
                {
                    if (ShouldInvalidateLyricsOnDurationChange(_committedDuration, d, _cachedGenre))
                    {
                        var hadPriorDurOrLines = _committedDuration is not null || _lyricLines is not null;
                        _cachedDuration = d;
                        _committedDuration = d;
                        if (hadPriorDurOrLines)
                        {
                            _lyricLines = null;
                            lines = null;
                            _lyricConfigGeneration++;
                            lyricConfigGeneration = _lyricConfigGeneration;
                            fallbackSourceReset |= TrySetCurrentLyricSourceLocked(LyricSourceKind.None);
                            staleDurationLyricsToCancel = _lyrics;
                        }
                    }
                    else
                    {
                        _cachedDuration = d;
                        if (_committedDuration is null) _committedDuration = d;
                    }
                }

                cachedDuration = duration ?? _cachedDuration;
                lastValidPosition = _lastValidPosition;
                timerElapsed = _timerElapsed;

                // 若歌曲先以 Paused 接入、随后用户按播放恢复，补记进最近播放历史（同时释放原始封面字节）
                shouldRecordOnResume = TryTakeResumeRecordLocked(
                    isPlaying,
                    title,
                    artist,
                    sourceAppId,
                    accent,
                    out artBytesToRecord,
                    out accentHexToRecord);
            }
        }

        if (fallbackSourceReset) NotifyLyricSourceChanged(LyricSourceKind.None);

        var sourceTrackId = ExtractSourceTrackId(sourceAppId, genre);
        var currentTrackKey = hasRealTitle
            ? AppConfig.BuildTrackLyricOffsetKey(title, artist, sourceTrackId)
            : string.Empty;

        if (suppressEmit || emitNullInstead || emitExitedFallbackPaused)
        {
            if (emitNullInstead)
                NotifyCurrentTrackChangedIfNeeded(null);
            else if (emitExitedFallbackPaused)
                NotifyCurrentTrackChangedIfNeeded(
                    string.IsNullOrEmpty(currentTrackKey)
                        ? null
                        : new TrackLyricOffsetTarget(currentTrackKey, title, artist));

            DebugLyricState = lyrics is null ? "off" : "notimeline/opened-idle";
            if (netEasePollDelayMs > 0)
                ScheduleTick(netEasePollDelayMs, netEasePollDelayMs);
            else
                StopTick();

            if (_visualsSuspended) return;
            if (emitNullInstead && !IsDisposed)
            {
                ActivityChanged?.Invoke(null);
            }
            else if (emitExitedFallbackPaused && !IsDisposed)
            {
                ActivityChanged?.Invoke(BuildIslandActivity(
                    title, artist, isPlaying: false, progress: null,
                    lyric: null, lyricSub: null, artwork, accent,
                    cue: null, lyricPosition: TimeSpan.Zero, isInstrumental: false));
            }
            return;
        }

        if (shouldRecordOnResume)
        {
            EnqueueRecentTrackRecord(
                title,
                artist,
                album,
                sourceAppId,
                artBytesToRecord,
                accentHexToRecord,
                sourceTrackId: ExtractSourceTrackId(sourceAppId, genre),
                lastPositionSeconds: usingNetEaseFallback ? null : lastValidPosition?.TotalSeconds,
                durationSeconds: usingNetEaseFallback ? null : cachedDuration?.TotalSeconds,
                expectedGeneration: publishWriteGen,
                expectedEpoch: publishWriteEpoch);
        }

        NotifyCurrentTrackChangedIfNeeded(
            string.IsNullOrEmpty(currentTrackKey)
                ? null
                : new TrackLyricOffsetTarget(currentTrackKey, title, artist));

        var trackExtraOffsetMs = (!string.IsNullOrEmpty(currentTrackKey) && TrackLyricOffsetResolver is { } trackResolver)
            ? Math.Clamp(trackResolver(currentTrackKey), AppConfig.MinTrackLyricOffsetMs, AppConfig.MaxTrackLyricOffsetMs)
            : 0;
        var effectiveLyricOffsetMs = Math.Clamp(lyricOffsetMs + trackExtraOffsetMs, -2000, 2000);

        string? lyric = null;
        string? lyricSub = null;
        TimeSpan? lyricQueryPosition = null;
        double? titleHoldRemainingMs = null;
        LyricCue? cue = null;
        bool isInstrumental = false;

        if (usingNetEaseFallback)
        {
            DebugLyricState = lyrics is null ? "off" : "notimeline/opened-audio";
            ScheduleTick(netEasePollDelayMs, netEasePollDelayMs);
        }
        else
        {
            var calEffective = position ?? (lastValidPosition ?? timerElapsed);
            var baseLeadMs = SourcePipelineLeadMs(sourceAppId, genre);
            AudioPulse? pulse;
            string? authoritativeDeviceId;
            lock (_stateLock)
            {
                pulse = _audioPulse;
                authoritativeDeviceId = _authoritativeOutputDeviceId;
            }

            bool audioCaptureReady;
            long captureReadyTickMs;
            long lastAudioSignalTickMs;
            string? liveDeviceId;
            if (AudioPulseStateProbeForTest is { } probe)
            {
                (audioCaptureReady, captureReadyTickMs, lastAudioSignalTickMs, liveDeviceId) = probe();
            }
            else if (pulse is not null)
            {
                audioCaptureReady = pulse.IsAvailable;
                captureReadyTickMs = pulse.CaptureReadyTickMs;
                lastAudioSignalTickMs = pulse.LastSignalTickMs;
                liveDeviceId = pulse.CurrentDeviceId;
            }
            else
            {
                audioCaptureReady = false;
                captureReadyTickMs = 0;
                lastAudioSignalTickMs = 0;
                liveDeviceId = null;
            }

            if (!string.IsNullOrWhiteSpace(authoritativeDeviceId))
            {
                // 已有权威输出设备 ID 时，若 AudioPulse 仍挂在旧设备会话上，视作采集未就绪，绝不把设备桶回退到旧设备
                if (!string.IsNullOrWhiteSpace(liveDeviceId)
                    && !string.Equals(liveDeviceId.Trim(), authoritativeDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    audioCaptureReady = false;
                }
            }
            else if (!string.IsNullOrWhiteSpace(liveDeviceId))
            {
                _pipelineCalibrator.SetOutputDevice(liveDeviceId);
            }

            var lastStutterTickMs = AudioStutterTickProbeForTest?.Invoke() ?? pulse?.LastStutterTickMs ?? 0;
            _pipelineCalibrator.ObservePlayback(
                sourceAppId,
                isPlaying,
                calEffective,
                cachedDuration,
                baseLeadMs,
                _clockMs(),
                lastAudioSignalTickMs,
                audioCaptureReady,
                captureReadyTickMs,
                genre,
                lastStutterTickMs,
                osSleepMs);
            pulse?.SetCalibrationArmed(_pipelineCalibrator.HasPendingResume);
            var pipelineCalDeltaMs = _pipelineCalibrator.GetCalibrationDeltaMs(sourceAppId, baseLeadMs, genre);
            UpdatePipelineCalibrationDelta(pipelineCalDeltaMs, republish: false);

            if (!isPlaying)
            {
                // 暂停时停止发布循环，避免重复 push 冲刷 AutoDismissAfter 计时器，并顺手持久化当前暂停进度
                StopTick();
                if (hasRealTitle && !string.IsNullOrWhiteSpace(title) && !ShouldIgnoreSessionSource(sourceAppId, IgnoreBrowserMedia))
                {
                    EnqueueRecentProgressUpdate(
                        title,
                        artist,
                        sourceAppId,
                        album,
                        lastValidPosition?.TotalSeconds ?? (timerElapsed > TimeSpan.Zero ? timerElapsed.TotalSeconds : null),
                        cachedDuration?.TotalSeconds,
                        sourceTrackId,
                        publishWriteGen,
                        publishWriteEpoch);
                }
            }

            if (_visualsSuspended) return;

            staleDurationLyricsToCancel?.CancelPendingLyricFetches();

            (lyric, lyricSub) = CurrentLyric(
                lyrics, ref lines, cachedLyricSource, hasRealTitle, title, searchArtist, album, cachedDuration, genre,
                trackChangedAt, position, lastValidPosition, timerElapsed, sourceAppId,
                effectiveLyricOffsetMs, outputLatencyMs, pipelineCalDeltaMs,
                out lyricQueryPosition, out titleHoldRemainingMs, out var resolvedLyricSource, out cue, out isInstrumental,
                suppressNewFetch: lyricFetchSuspended);

            LyricSourceKind? lyricSourceToNotify = null;
            if (resolvedLyricSource is { } nextSrc)
            {
                lock (_stateLock)
                {
                    if (!_disposed && ReferenceEquals(lyrics, _lyrics))
                    {
                        if (lyrics is null)
                        {
                            if (TrySetCurrentLyricSourceLocked(nextSrc))
                                lyricSourceToNotify = nextSrc;
                        }
                        else if (publishGeneration == _seekGeneration
                            && lyricConfigGeneration == _lyricConfigGeneration
                            && _cachedTitle == title && _cachedArtist == artist && _cachedGenre == genre)
                        {
                            if (lines is not null && _lyricLines is null)
                            {
                                _lyricLines = lines;
                            }
                            if (TrySetCurrentLyricSourceLocked(nextSrc))
                            {
                                lyricSourceToNotify = nextSrc;
                            }
                        }
                    }
                }
            }

            if (lyricSourceToNotify is { } notifiedSource)
            {
                NotifyLyricSourceChanged(notifiedSource);
            }

            // 切歌首帧尚未拿到实时时长时，从最近播放内存缓存查同版本已知时长供单曲彩蛋即时识别（绝不伪造实时进度条）
            var showTrackDuration = duration ?? (hasRealTitle
                ? _recentStore.TryLookupKnownDuration(
                    title,
                    artist,
                    sourceAppId,
                    album,
                    ExtractSourceTrackId(sourceAppId, genre))
                : null);

            if (isPlaying)
            {
                var hasLyrics = lyrics is not null;
                var fastSongShow = Rendering.RrharilTrackMatcher.IsPhigrosRrharil(title, artist, album, showTrackDuration);
                var dueMs = ComputeNextTickDelayMs(
                    isPlaying: true,
                    hasLyrics: hasLyrics,
                    lines: lines,
                    queryPosition: lyricQueryPosition,
                    titleHoldRemainingMs: titleHoldRemainingMs,
                    activeCue: cue,
                    playbackRate: playbackRate);
                if (fastSongShow && (dueMs < 0 || dueMs > TickWithLyricsMs))
                    dueMs = TickWithLyricsMs;
                ScheduleTick(dueMs, (hasLyrics || fastSongShow) ? TickWithLyricsMs : TickPlainMs);
            }
        }

        if (_visualsSuspended) return;

        if (!IsDisposed)
        {
            var activityTrackDuration = usingNetEaseFallback
                ? null
                : (duration ?? (hasRealTitle
                    ? _recentStore.TryLookupKnownDuration(
                        title,
                        artist,
                        sourceAppId,
                        album,
                        ExtractSourceTrackId(sourceAppId, genre))
                    : null));
            TimeSpan? trackPosForActivity = usingNetEaseFallback
                ? null
                : ComputeAudibleTrackPosition(
                    position ?? (lastValidPosition ?? timerElapsed),
                    sourceAppId,
                    effectiveLyricOffsetMs,
                    outputLatencyMs,
                    Volatile.Read(ref _currentPipelineCalibrationDeltaMs),
                    genre);
            ActivityChanged?.Invoke(BuildIslandActivity(
                title, artist, isPlaying, usingNetEaseFallback ? null : ComputeProgress(position, duration),
                lyric, lyricSub, artwork, accent, cue, lyricQueryPosition.GetValueOrDefault(), isInstrumental,
                usingNetEaseFallback ? 1.0 : playbackRate,
                album, activityTrackDuration, trackPosForActivity));
        }

        if (freshPlaybackStarted && !IsDisposed)
        {
            try
            {
                FreshPlaybackStarted?.Invoke();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[media] FreshPlaybackStarted 回调异常: {ex.Message}");
            }
        }
    }

    private static IslandActivity BuildIslandActivity(
        string title,
        string artist,
        bool isPlaying,
        double? progress,
        string? lyric,
        string? lyricSub,
        ImageSource? artwork,
        Color? accent,
        LyricCue? cue,
        TimeSpan lyricPosition,
        bool isInstrumental,
        double playbackRate = 1.0,
        string? albumTitle = null,
        TimeSpan? trackDuration = null,
        TimeSpan? trackPosition = null) => new()
    {
        Id = "media:current",
        ProviderId = ProviderId,
        Priority = ActivityPriority.Normal,
        // Segoe Fluent Icons: E8D6 音乐, E769 暂停
        Glyph = isPlaying ? "\uE8D6" : "\uE769",
        Title = title,
        Subtitle = string.IsNullOrEmpty(artist) ? null : artist,
        Progress = progress,
        Lyric = lyric,
        LyricSub = lyricSub,
        Cue = cue,
        LyricPosition = lyricPosition,
        TrackPosition = trackPosition,
        TrackDuration = trackDuration,
        AlbumTitle = string.IsNullOrWhiteSpace(albumTitle) ? null : albumTitle,
        IsInstrumental = isInstrumental,
        PlaybackRate = playbackRate,
        Artwork = artwork,
        AccentColor = accent,
        HasTransportControls = true,
        IsPlaying = isPlaying,
        AutoDismissAfter = isPlaying ? null : TimeSpan.FromSeconds(5),
        WantsMainSlot = true,
        MainSlotWeight = isPlaying ? IslandSlotWeights.MediaPlaying : IslandSlotWeights.MediaPaused,
    };

    internal static string FormatTranslationCode(LyricTranslationMode mode) => mode switch
    {
        LyricTranslationMode.Both => "bo",
        LyricTranslationMode.TranslationOnly => "tr",
        LyricTranslationMode.OriginalOnly => "or",
        _ => "??",
    };

    internal static string FormatLyricSourceCode(LyricSourceKind source) => source switch
    {
        LyricSourceKind.AmllTtml => "amll",
        LyricSourceKind.NetEaseYrc => "yrc",
        LyricSourceKind.NetEaseLrc => "lrc",
        LyricSourceKind.Lrclib => "lrclib",
        LyricSourceKind.LrclibWithNetEaseTranslation => "lrclib+t",
        _ => "none",
    };

    /// <summary>
    /// 当前该显示的那句歌词。
    ///
    /// **完全依赖播放器上报 timeline**：没有位置就无从知道唱到哪了，
    /// 这时返回 null 而不是从第一句开始猜 —— 一句对不上的歌词比没有歌词更碍眼。
    /// 网易云需要装 InfLink 插件才有 timeline（见 README）。
    /// </summary>
    private (string? Main, string? Sub) CurrentLyric(
        LyricsService? lyrics,
        ref LyricLine[]? lines,
        LyricSourceKind cachedSource,
        bool hasRealTitle,
        string title,
        string searchArtist,
        string? album,
        TimeSpan? duration,
        string genre,
        DateTimeOffset trackChangedAt,
        TimeSpan? reported,
        TimeSpan? lastValidPosition,
        TimeSpan timerElapsed,
        string? sourceAppId,
        int lyricOffsetMs,
        int outputLatencyMs,
        int pipelineCalibrationDeltaMs,
        out TimeSpan? queryPosition,
        out double? titleHoldRemainingMs,
        out LyricSourceKind? resolvedLyricSource,
        out LyricCue? cue,
        out bool isInstrumental,
        bool suppressNewFetch = false)
    {
        cue = null;
        isInstrumental = false;
        queryPosition = null;
        titleHoldRemainingMs = null;
        resolvedLyricSource = null;

        if (lyrics is null)
        {
            resolvedLyricSource = LyricSourceKind.None;
            DebugLyricState = "off";
            return (null, null);
        }

        if (!hasRealTitle && LyricsService.ExtractNcmId(genre) is null)
        {
            resolvedLyricSource = LyricSourceKind.None;
            DebugLyricState = "notitle";
            return (null, null);
        }

        var activeSource = cachedSource;

        // 缓存里没有就顺手触发一次后台拉取，拉到后回调重新发布；切歌取消在途请求期间暂停新拉取，防误杀新曲请求
        if (lines is null)
        {
            if (suppressNewFetch)
                return (null, null);

            if (!lyrics.TryGetWithSource(
                title,
                searchArtist,
                genre,
                sourceAppId,
                TranslationMode != LyricTranslationMode.OriginalOnly,
                out var fetched,
                out var fetchedSource,
                PublishFromCache,
                album,
                duration))
            {
                resolvedLyricSource = LyricSourceKind.None;
                DebugLyricState = $"fetching/c{lyrics.CacheHits}/n{lyrics.Fetches}";
                return (null, null);
            }

            lines = fetched;
            activeSource = fetched is { Length: > 0 } ? fetchedSource : LyricSourceKind.None;
            resolvedLyricSource = activeSource;
        }

        var stat = $"c{lyrics.CacheHits}/n{lyrics.Fetches}/m{lyrics.Misses}"
            + (genre.Contains("NCM-", StringComparison.OrdinalIgnoreCase) ? "/id" : "/search")
            + $"/{FormatLyricSourceCode(activeSource)}";

        if (lines is null || lines.Length == 0)
        {
            DebugLyricState = $"nomatch/{stat}/{lyrics.LastError}";
            if (!string.IsNullOrWhiteSpace(lyrics.LastError) && lyrics.LastError != "-")
            {
                LogDiagRateLimited(
                    $"lyric:{title}",
                    $"歌词未命中 title={title} stat={stat} err={lyrics.LastError}",
                    minIntervalMs: 30_000);
            }
            return (null, null);
        }

        // 换歌后先让歌名站一会儿。返回 null，岛体那边就显示「歌名 + 艺人」——
        // 与"前奏还没唱到第一句"走的是同一条路径，不需要额外的状态。
        var held = (DateTimeOffset.Now - trackChangedAt).TotalMilliseconds;
        if (held < TitleHoldMs)
        {
            var remaining = TitleHoldMs - held;
            titleHoldRemainingMs = remaining;
            DebugLyricState = $"{lines.Length}line/hold{remaining:F0}ms/{stat}";
            return (null, null);
        }

        // 真实 timeline 优先；没有就用 3s 容错平滑值或自己数的秒兜底。
        // 叠加独立动画前瞻，再扣掉播放器上报领先出声的固定量、输出设备自动延迟与用户微调偏移。
        var effective = reported ?? (lastValidPosition ?? timerElapsed);
        var position = ComputeLyricQueryPosition(effective, sourceAppId, lyricOffsetMs, outputLatencyMs, pipelineCalibrationDeltaMs, genre);
        queryPosition = position;
        var source = reported is not null ? "smtc" : (lastValidPosition is not null ? "smooth" : "timer");

        var display = Lyrics.ResolveDisplay(lines, position);
        var line = display.Line;
        cue = display.Cue;
        isInstrumental = line is { Text: var rawText } && Lyrics.IsInstrumentalNotice(rawText);
        var (main, sub) = Lyrics.Present(line, TranslationMode);

        DebugLyricState = $"{lines.Length}line/{source}@{position.TotalSeconds:F0}s/{stat}"
            + $"/{FormatTranslationCode(TranslationMode)}"
            + (sub is not null ? "+t" : "")
            + (isInstrumental ? "/inst" : cue?.End is not null ? "/rose" : line is null ? "/intro-or-outro" : $"/x{cue?.Repeat}");

        return (main, sub);
    }

    /// <summary>该播放器上报位置领先实际出声的固定毫秒数；没有实测数据的播放器返回 0。</summary>
    internal static int SourcePipelineLeadMs(string? sourceAppId, string? genreTag = null) =>
        LyricsService.IsNetEaseSource(sourceAppId, genreTag)
            ? NeteasePipelineLeadMs
            : 0;

    /// <summary>
    /// 纯函数：与歌词共享同一听感时间轴口径的单曲实时位置（含动画前瞻、播放器管道领先+自校准夹紧、蓝牙输出延迟及用户分设备手动微调），
    /// 钳位在 ≥0 供单曲演出五幕与重音卡点使用。
    /// </summary>
    internal static TimeSpan ComputeAudibleTrackPosition(
        TimeSpan effective,
        string? sourceAppId,
        int offsetMs,
        int outputLatencyMs = 0,
        int pipelineCalibrationDeltaMs = 0,
        string? genreTag = null,
        int visualLeadMs = LyricAnimationLeadMs)
    {
        var ms = effective.TotalMilliseconds
            + visualLeadMs
            - Math.Clamp(SourcePipelineLeadMs(sourceAppId, genreTag) + pipelineCalibrationDeltaMs, 0, 500)
            - outputLatencyMs
            - offsetMs;
        return TimeSpan.FromMilliseconds(Math.Max(0.0, ms));
    }

    /// <summary>
    /// 纯函数：拿去查歌词的位置 = 播放位置 + 动画视觉前瞻 − 播放器固定领先量 − 输出设备自动延迟 − 用户偏移（正数延后）。
    /// 结果可以为负（开头一小段），<see cref="Lyrics.LineAt"/> 会当作前奏处理。
    /// </summary>
    internal static TimeSpan ComputeLyricQueryPosition(
        TimeSpan effective,
        string? sourceAppId,
        int offsetMs,
        int outputLatencyMs = 0,
        int pipelineCalibrationDeltaMs = 0,
        string? genreTag = null) =>
        effective + TimeSpan.FromMilliseconds(
            LyricAnimationLeadMs
            - Math.Clamp(SourcePipelineLeadMs(sourceAppId, genreTag) + pipelineCalibrationDeltaMs, 0, 500)
            - outputLatencyMs
            - offsetMs);

    /// <summary>
    /// 纯函数：计算下一次发布定时器的唤醒延迟（毫秒）。
    /// 暂停返回 -1；关闭歌词返回 <see cref="TickPlainMs"/>；开启歌词时以 <see cref="TickWithLyricsMs"/> 为上限，
    /// 当歌名驻留结束、彩窗 280ms 预展开边界或下一句歌词边界落在 &lt;110ms 窗口内时，缩短唤醒至边界后 +2ms（不低于 <see cref="MinLyricWakeDelayMs"/>）。
    /// </summary>
    internal static int ComputeNextTickDelayMs(
        bool isPlaying,
        bool hasLyrics,
        LyricLine[]? lines,
        TimeSpan? queryPosition,
        double? titleHoldRemainingMs,
        LyricCue? activeCue = null,
        double playbackRate = 1.0)
    {
        if (!isPlaying) return -1;
        if (!hasLyrics) return TickPlainMs;

        if (titleHoldRemainingMs is > 0)
        {
            if (titleHoldRemainingMs.Value < TickWithLyricsMs)
                return Math.Clamp((int)Math.Ceiling(titleHoldRemainingMs.Value) + 2, MinLyricWakeDelayMs, TickWithLyricsMs);
            return TickWithLyricsMs;
        }

        var rate = NormalizePlaybackRate(playbackRate);
        var bestDueMs = (double)TickWithLyricsMs;

        if (queryPosition is { } pos)
        {
            if (activeCue is { End: { } interludeEnd })
            {
                var preOpenAt = interludeEnd - TimeSpan.FromMilliseconds(IslandActivity.RosePreOpenLeadMs);
                var remPreOpen = (preOpenAt - pos).TotalMilliseconds / rate;
                if (remPreOpen > 0 && remPreOpen < bestDueMs)
                    bestDueMs = remPreOpen;
            }

            if (lines is { Length: > 0 } && Lyrics.NextLineTime(lines, pos) is { } nextTime)
            {
                var rem = (nextTime - pos).TotalMilliseconds / rate;
                if (rem > 0 && rem < bestDueMs)
                    bestDueMs = rem;
            }
        }

        if (bestDueMs < TickWithLyricsMs)
            return Math.Clamp((int)Math.Ceiling(bestDueMs) + 2, MinLyricWakeDelayMs, TickWithLyricsMs);

        return TickWithLyricsMs;
    }

    private long SampleOsSleepGapLocked(long nowTick, long nowUnbiased)
    {
        var prevTick = _lastTickMs;
        var prevUnbiased = _lastUnbiasedTickMs;
        _lastTickMs = nowTick;
        _lastUnbiasedTickMs = nowUnbiased;

        if (prevTick <= 0 || prevUnbiased <= 0) return 0;
        var tickGap = nowTick - prevTick;
        var unbiasedGap = nowUnbiased - prevUnbiased;
        return ComputeOsSleepGapMs(tickGap, unbiasedGap);
    }

    /// <summary>
    /// 维护内置计时器。每次发布都要调 —— 它靠"上一次是不是在播"来识别暂停与恢复，
    /// 仅扣除真实 OS 休眠时长（由无偏中断时钟识别），不会在全屏/视觉挂起 &gt;30s 时丢掉后台播放时长。
    /// </summary>
    private void AdvanceTimerLocked(bool isPlaying, long nowTick, long osSleepMs, double playbackRate)
    {
        if (isPlaying)
        {
            if (!_timerWasPlaying || _timerLastTickMs == 0)
            {
                _timerLastTickMs = nowTick;
            }
            else
            {
                var rawDeltaMs = nowTick - _timerLastTickMs;
                var awakeDeltaMs = Math.Max(0L, rawDeltaMs - Math.Max(0L, osSleepMs));
                if (awakeDeltaMs > 0)
                {
                    var scaledMs = awakeDeltaMs * NormalizePlaybackRate(playbackRate);
                    _timerElapsed += TimeSpan.FromMilliseconds(scaledMs);
                    if (_cachedDuration is { } dur && dur > TimeSpan.Zero && _timerElapsed > dur)
                        _timerElapsed = dur;
                }
                _timerLastTickMs = nowTick;
            }
        }
        else
        {
            _timerLastTickMs = 0;
        }

        _timerWasPlaying = isPlaying;
    }

    /// <summary>
    /// 纯函数：根据 SMTC 原始位置、时长、播放状态与上次上报基线推算当前位置。
    /// 无 10 秒截断上限，依靠 <paramref name="duration"/> 钳位；只在上报值变化或非播放时刷新基线。
    /// </summary>
    internal static (TimeSpan? Position, TimeSpan? Duration) ComputeTimelinePosition(
        TimeSpan raw,
        TimeSpan? duration,
        bool isPlaying,
        DateTime lastUpdatedUtc,
        DateTime nowUtc,
        TimeSpan? prevReported,
        DateTime prevReportedAtUtc)
    {
        if (raw < TimeSpan.Zero) raw = TimeSpan.Zero;

        var validDuration = duration is { } d && d > TimeSpan.Zero ? d : (TimeSpan?)null;
        TimeSpan position;

        if (!isPlaying)
        {
            position = raw;
        }
        else
        {
            var baselineAt = prevReported is { } prev && prev == raw && prevReportedAtUtc != DateTime.MinValue
                ? prevReportedAtUtc
                : nowUtc;
            var elapsed = nowUtc - baselineAt;
            position = elapsed > TimeSpan.Zero ? raw + elapsed : raw;
        }

        if (validDuration is { } dur && position > dur)
        {
            position = dur;
        }

        return (position, validDuration);
    }

    /// <summary>连续播放时区分小幅 SMTC 抖动与真实进度跳转的阈值（毫秒）。</summary>
    internal const double TimelineJitterSeekThresholdMs = 350.0;

    /// <summary>连续播放遇到小幅 SMTC 漂移（≤ 350ms）时的阻尼收敛系数。</summary>
    internal const double TimelineJitterBlendFactor = 0.35;

    /// <summary>两次 SMTC 样本间隔超过该值（ms）视为非周期单次事件，不套用周期抖动阻尼。</summary>
    internal const long TimelineOneShotUpdateGapMs = 2500;

    /// <summary>原始上报位置显式回退达到该阈值（ms）时视为真实短距回拖而非抖动。</summary>
    internal const double ExplicitBackwardRawSeekMs = 150.0;

    internal const double MinPlaybackRate = 0.25;
    internal const double MaxPlaybackRate = 4.0;

    internal static double NormalizePlaybackRate(double? rate)
    {
        if (rate is not { } r || !double.IsFinite(r) || r <= 0.0) return 1.0;
        return Math.Clamp(r, MinPlaybackRate, MaxPlaybackRate);
    }

    /// <summary>
    /// 推进带状态的 SMTC 时间轴追踪器（兼容旧 12 参单测签名，转发至含速率与防棘轮状态的完整版本）。
    /// </summary>
    internal static (TimeSpan? Position, TimeSpan? Duration) AdvanceTimelinePosition(
        TimeSpan raw,
        TimeSpan duration,
        bool isPlaying,
        DateTime timelineUpdatedUtc,
        DateTime nowUtc,
        long nowTick,
        ref TimeSpan lastReportedPosition,
        ref DateTime lastReportedAtUtc,
        ref DateTime lastTimelineUpdatedUtc,
        ref long lastReportedTickMs,
        ref bool wasPlaying,
        TimeSpan? lastValidPosition = null)
    {
        double blockedNeg = 0;
        long lastSampleTick = 0;
        return AdvanceTimelinePosition(
            raw,
            duration,
            isPlaying,
            timelineUpdatedUtc,
            nowUtc,
            nowTick,
            ref lastReportedPosition,
            ref lastReportedAtUtc,
            ref lastTimelineUpdatedUtc,
            ref lastReportedTickMs,
            ref wasPlaying,
            ref blockedNeg,
            ref lastSampleTick,
            lastValidPosition);
    }

    /// <summary>
    /// 推进带状态的 SMTC 时间轴追踪器（纯函数，可直接单测）：
    /// - 暂停时若播放器未刷新位置和时间戳，冻结已推算的进度；恢复时按当前倍速补回已播放的部分；
    /// - 首次接入或新鲜时间轴刷新时按倍速补偿 SMTC 上报滞后；
    /// - 曲首缓冲归零（raw==0 重置）、歌名驻留期、主动 seek 后首个落地帧、显式短距回拖、非周期单次更新与 &gt;350ms 跳转均立即对齐；
    /// - 周期小幅抖动（±350ms）按 0.35 阻尼平滑收敛且不倒走，同时累计被 floorPos 拦截的负向修正抵消后续正向尖峰，杜绝不对称正向棘轮漂移；
    /// - 无有效 LastUpdatedTime 时通过显式事件序号（forceFreshSample）支持单曲循环 / 归零重播。
    /// </summary>
    internal static (TimeSpan? Position, TimeSpan? Duration) AdvanceTimelinePosition(
        TimeSpan raw,
        TimeSpan duration,
        bool isPlaying,
        DateTime timelineUpdatedUtc,
        DateTime nowUtc,
        long nowTick,
        ref TimeSpan lastReportedPosition,
        ref DateTime lastReportedAtUtc,
        ref DateTime lastTimelineUpdatedUtc,
        ref long lastReportedTickMs,
        ref bool wasPlaying,
        ref double blockedNegativeMs,
        ref long lastSampleReceivedTickMs,
        TimeSpan? lastValidPosition = null,
        double playbackRate = 1.0,
        double prevPlaybackRate = 1.0,
        bool bypassJitterDamping = false,
        bool forceFreshSample = false)
    {
        var rate = NormalizePlaybackRate(playbackRate);
        var prevRate = NormalizePlaybackRate(prevPlaybackRate);
        if (raw < TimeSpan.Zero) raw = TimeSpan.Zero;
        var validUpdated = timelineUpdatedUtc.Year >= 2020;
        var hasPrev = lastReportedPosition != TimeSpan.MinValue && lastReportedTickMs != 0;
        var rawChanged = !hasPrev || raw != lastReportedPosition;
        var updatedChanged = validUpdated && timelineUpdatedUtc != lastTimelineUpdatedUtc;
        var sameSample = !rawChanged && !updatedChanged;
        var validDuration = duration > TimeSpan.Zero ? duration : (TimeSpan?)null;

        if (sameSample && forceFreshSample && !validUpdated && raw == TimeSpan.Zero && hasPrev && lastReportedPosition == TimeSpan.Zero)
        {
            var currentEst = wasPlaying
                ? raw + TimeSpan.FromMilliseconds(Math.Max(-TimelineJitterSeekThresholdMs, (nowTick - lastReportedTickMs) * prevRate))
                : (lastValidPosition ?? TimeSpan.Zero);
            if (currentEst > TimeSpan.FromSeconds(1))
            {
                sameSample = false;
                bypassJitterDamping = true;
            }
        }

        if (!isPlaying)
        {
            blockedNegativeMs = 0;
            // 有些播放器只在曲首或跳转时更新 raw。首次暂停算到这一刻，后续重复通知保持冻结。
            var frozen = raw;
            if (sameSample)
            {
                if (wasPlaying)
                {
                    var elapsedMediaMs = Math.Max(-TimelineJitterSeekThresholdMs, (nowTick - lastReportedTickMs) * prevRate);
                    frozen = raw + TimeSpan.FromMilliseconds(elapsedMediaMs);
                    if (frozen < TimeSpan.Zero) frozen = TimeSpan.Zero;
                    if (lastValidPosition is { } prevValid && frozen < prevValid) frozen = prevValid;
                }
                else
                {
                    frozen = lastValidPosition ?? raw;
                }
            }
            if (validDuration is { } dur && frozen > dur) frozen = dur;
            lastReportedPosition = raw;
            lastReportedTickMs = nowTick;
            lastReportedAtUtc = nowUtc;
            if (validUpdated) lastTimelineUpdatedUtc = timelineUpdatedUtc;
            if (!sameSample) lastSampleReceivedTickMs = nowTick;
            wasPlaying = false;
            return ComputeTimelinePosition(
                frozen, duration, isPlaying: false, timelineUpdatedUtc, nowUtc, frozen, nowUtc);
        }

        if (sameSample && wasPlaying && Math.Abs(rate - prevRate) > 1e-4)
        {
            // 播放中切换倍速且播放器未发新时间轴样本：先按旧倍速结算到此刻，再按新倍速重锚基线，避免倍速切换瞬间跳秒
            var currentElapsedMediaMs = Math.Max(-TimelineJitterSeekThresholdMs, (nowTick - lastReportedTickMs) * prevRate);
            var currentPos = raw + TimeSpan.FromMilliseconds(currentElapsedMediaMs);
            if (currentPos < TimeSpan.Zero) currentPos = TimeSpan.Zero;
            if (validDuration is { } dRate && currentPos > dRate) currentPos = dRate;
            var reanchoredWallMs = (long)Math.Round((currentPos - raw).TotalMilliseconds / rate);
            lastReportedTickMs = nowTick - reanchoredWallMs;
            lastReportedAtUtc = nowUtc.AddMilliseconds(-reanchoredWallMs);
            blockedNegativeMs = 0;
        }
        else if (!sameSample || !wasPlaying)
        {
            long anchorWallMs = 0;
            if (sameSample && lastValidPosition is { } paused)
            {
                // 保留原始上报值用于识别下一次跳转，只把暂停前已播放的时间按新倍速折算进新基线。
                anchorWallMs = (long)Math.Round((paused - raw).TotalMilliseconds / rate);
                blockedNegativeMs = 0;
            }
            else if (updatedChanged)
            {
                var lagMs = (nowUtc - timelineUpdatedUtc).TotalMilliseconds;
                // 首次中途接入正在播放的曲目时，播放器可能很久未刷新 LastUpdatedTime（超过 5s）；
                // 只要推算位置仍在当前曲目时长窗口内（且 ≤ 1 小时防陈旧历史时间戳），按真实滞后外推，避免整首偏慢。
                var maxAllowedLagMs = !hasPrev && duration > TimeSpan.Zero
                    ? Math.Clamp((duration - raw).TotalMilliseconds / rate + 5000.0, 5000.0, 3_600_000.0)
                    : 5000.0;
                if (lagMs >= -500 && lagMs < maxAllowedLagMs)
                {
                    anchorWallMs = Math.Max(0, (long)Math.Round(lagMs));
                }
            }

            if (wasPlaying && hasPrev && !sameSample)
            {
                var isTrackStartReset = raw == TimeSpan.Zero && updatedChanged && lastReportedPosition == TimeSpan.Zero;
                var isExplicitBackwardRaw = raw < lastReportedPosition - TimeSpan.FromMilliseconds(ExplicitBackwardRawSeekMs);
                var isOneShotUpdate = lastSampleReceivedTickMs > 0
                    && nowTick - lastSampleReceivedTickMs > TimelineOneShotUpdateGapMs;

                if (bypassJitterDamping || isTrackStartReset || isExplicitBackwardRaw || isOneShotUpdate)
                {
                    blockedNegativeMs = 0;
                }
                else
                {
                    var prevElapsedMediaMs = Math.Max(-TimelineJitterSeekThresholdMs, (nowTick - lastReportedTickMs) * prevRate);
                    var predicted = lastReportedPosition + TimeSpan.FromMilliseconds(prevElapsedMediaMs);
                    if (predicted < TimeSpan.Zero) predicted = TimeSpan.Zero;
                    if (validDuration is { } dPred && predicted > dPred) predicted = dPred;

                    var samplePos = raw + TimeSpan.FromMilliseconds(anchorWallMs * rate);
                    if (validDuration is { } dSamp && samplePos > dSamp) samplePos = dSamp;

                    var driftMs = (samplePos - predicted).TotalMilliseconds;
                    // validPos 来自上一 tick，正常 500ms 步进时 samplePos - validPos 本就会超过 350ms；
                    // 前向大跳已由 Math.Abs(driftMs) 捕获，此处仅拦截相对已展示位置大幅倒退的真实回跳。
                    var validDriftOk = lastValidPosition is not { } validPos
                        || (validPos - samplePos).TotalMilliseconds <= TimelineJitterSeekThresholdMs;
                    if (Math.Abs(driftMs) <= TimelineJitterSeekThresholdMs && validDriftOk)
                    {
                        var stepMs = driftMs * TimelineJitterBlendFactor;
                        if (stepMs > 0 && blockedNegativeMs > 0)
                        {
                            var absorbed = Math.Min(stepMs, blockedNegativeMs);
                            stepMs -= absorbed;
                            blockedNegativeMs -= absorbed;
                        }

                        var blended = predicted + TimeSpan.FromMilliseconds(stepMs);
                        var floorPos = lastValidPosition ?? predicted;
                        if (blended < floorPos)
                        {
                            blockedNegativeMs = Math.Min(
                                TimelineJitterSeekThresholdMs,
                                blockedNegativeMs + (floorPos - blended).TotalMilliseconds);
                            blended = floorPos;
                        }
                        else if (stepMs < 0)
                        {
                            blockedNegativeMs = Math.Max(0, blockedNegativeMs + stepMs);
                        }

                        if (blended < TimeSpan.Zero) blended = TimeSpan.Zero;
                        if (validDuration is { } dBlend && blended > dBlend) blended = dBlend;
                        anchorWallMs = (long)Math.Round((blended - raw).TotalMilliseconds / rate);
                    }
                    else
                    {
                        blockedNegativeMs = 0;
                    }
                }
            }
            else if (!wasPlaying)
            {
                blockedNegativeMs = 0;
            }

            lastReportedPosition = raw;
            lastReportedTickMs = nowTick - anchorWallMs;
            lastReportedAtUtc = nowUtc.AddMilliseconds(-anchorWallMs);
            if (validUpdated) lastTimelineUpdatedUtc = timelineUpdatedUtc;
            if (!sameSample) lastSampleReceivedTickMs = nowTick;
        }

        wasPlaying = true;

        var effectiveMediaMs = Math.Max(-TimelineJitterSeekThresholdMs, (nowTick - lastReportedTickMs) * rate);
        var effectivePos = raw + TimeSpan.FromMilliseconds(effectiveMediaMs);
        if (effectivePos < TimeSpan.Zero) effectivePos = TimeSpan.Zero;
        if (validDuration is { } clampedDur && effectivePos > clampedDur) effectivePos = clampedDur;
        return (effectivePos, validDuration);
    }

    internal static bool IsOptimisticSeekSuperseded(
        TimeSpan? raw,
        DateTime timelineUpdatedUtc,
        TimeSpan optimisticTarget,
        long optimisticTickMs,
        TimeSpan? baseRaw,
        DateTime baseUpdatedUtc,
        long nowTick)
    {
        if (nowTick < optimisticTickMs || nowTick - optimisticTickMs >= OptimisticSeekHoldMs)
            return true;

        if (raw is not { } r)
            return false;

        var hasValidUpdated = timelineUpdatedUtc.Year >= 2020;
        var updatedAdvanced = hasValidUpdated
            && (baseUpdatedUtc == DateTime.MinValue || timelineUpdatedUtc > baseUpdatedUtc);
        var movedFromBase = baseRaw is null
            || Math.Abs((r - baseRaw.Value).TotalMilliseconds) >= 400;
        var nearTarget = Math.Abs((r - optimisticTarget).TotalMilliseconds) < 1200;

        return (updatedAdvanced && movedFromBase) || (nearTarget && movedFromBase);
    }

    private static TimeSpan? TryComputeOptimisticSeekPosition(
        TimeSpan? raw,
        TimeSpan? duration,
        DateTime timelineUpdatedUtc,
        bool isPlaying,
        TimeSpan? optimisticSeekPosition,
        long optimisticSeekTickMs,
        TimeSpan? baseRaw,
        DateTime baseUpdatedUtc,
        long nowTick,
        double playbackRate = 1.0)
    {
        if (optimisticSeekPosition is not { } optPos)
            return null;

        if (IsOptimisticSeekSuperseded(
            raw,
            timelineUpdatedUtc,
            optPos,
            optimisticSeekTickMs,
            baseRaw,
            baseUpdatedUtc,
            nowTick))
        {
            return null;
        }

        var rate = NormalizePlaybackRate(playbackRate);
        var elapsed = isPlaying
            ? TimeSpan.FromMilliseconds(Math.Max(0, nowTick - optimisticSeekTickMs) * rate)
            : TimeSpan.Zero;
        var extrapolated = optPos + elapsed;
        return duration is { } d && d > TimeSpan.Zero
            ? ClampPosition(extrapolated, d)
            : extrapolated;
    }

    internal static TimeSpan InterpolateTimelinePosition(
        TimeSpan? timelineRaw,
        TimeSpan duration,
        DateTime timelineUpdatedUtc,
        bool isPlaying,
        TimeSpan lastReportedPosition,
        DateTime lastReportedAtUtc,
        DateTime lastTimelineUpdatedUtc,
        long lastReportedTickMs,
        bool wasPlaying,
        TimeSpan? lastValidPosition,
        long lastValidPositionTickMs,
        TimeSpan? optimisticSeekPosition,
        long optimisticSeekTickMs,
        TimeSpan? optimisticSeekBaseRaw,
        DateTime optimisticSeekBaseUpdatedUtc,
        DateTime nowUtc,
        long nowTick,
        double playbackRate = 1.0)
    {
        if (duration <= TimeSpan.Zero) return TimeSpan.Zero;
        var rate = NormalizePlaybackRate(playbackRate);

        if (TryComputeOptimisticSeekPosition(
            timelineRaw,
            duration,
            timelineUpdatedUtc,
            isPlaying,
            optimisticSeekPosition,
            optimisticSeekTickMs,
            optimisticSeekBaseRaw,
            optimisticSeekBaseUpdatedUtc,
            nowTick,
            rate) is { } optPos)
        {
            return optPos;
        }

        if (timelineRaw is { } raw)
        {
            var repPos = lastReportedPosition;
            var repUtc = lastReportedAtUtc;
            var tlUtc = lastTimelineUpdatedUtc;
            var repTick = lastReportedTickMs;
            var wasPlay = wasPlaying;
            double blockedNeg = 0;
            long lastSampleTick = 0;

            var (pos, _) = AdvanceTimelinePosition(
                raw,
                duration,
                isPlaying,
                timelineUpdatedUtc,
                nowUtc,
                nowTick,
                ref repPos,
                ref repUtc,
                ref tlUtc,
                ref repTick,
                ref wasPlay,
                ref blockedNeg,
                ref lastSampleTick,
                lastValidPosition,
                playbackRate: rate,
                prevPlaybackRate: rate);

            return ClampPosition(pos ?? TimeSpan.Zero, duration);
        }

        if (isPlaying && lastValidPosition is { } lastPos && lastValidPositionTickMs > 0)
        {
            var graceMs = nowTick - lastValidPositionTickMs;
            if (graceMs >= 0 && graceMs < 3000)
                return ClampPosition(lastPos + TimeSpan.FromMilliseconds(graceMs * rate), duration);
        }

        if (!isPlaying && lastValidPosition is { } pausedPos)
            return ClampPosition(pausedPos, duration);

        return TimeSpan.Zero;
    }

    private TimeSpan InterpolateSnapshotPositionLocked(
        TimeSpan? raw,
        DateTime tlUpdatedUtc,
        bool isPlaying,
        TimeSpan effectiveDuration,
        DateTime nowUtc,
        long nowTick)
    {
        return InterpolateTimelinePosition(
            raw,
            effectiveDuration,
            tlUpdatedUtc,
            isPlaying,
            _lastReportedPosition,
            _lastReportedAtUtc,
            _lastTimelineUpdatedUtc,
            _lastReportedTickMs,
            _posWasPlaying,
            _lastValidPosition,
            _lastValidPositionTickMs,
            _optimisticSeekPosition,
            _optimisticSeekTickMs,
            _optimisticSeekBaseRaw,
            _optimisticSeekBaseUpdatedUtc,
            nowUtc,
            nowTick,
            _cachedPlaybackRate);
    }

    /// <summary>
    /// 实时播放位置与总时长。与 <see cref="ComputeProgress"/> 共用单次 timeline 读取。
    /// </summary>
    private (TimeSpan? Position, TimeSpan? Duration) ComputePositionLocked(
        TimeSpan? rawOpt,
        TimeSpan? tlDurOpt,
        DateTime tlUpdatedOpt,
        bool isPlaying,
        double playbackRate,
        long nowTick,
        long osSleepMs)
    {
        var nowUtc = DateTime.UtcNow;
        var rate = NormalizePlaybackRate(playbackRate);
        var freshTimelineEvent = _timelineEventSeq != _lastConsumedTimelineEventSeq;
        _lastConsumedTimelineEventSeq = _timelineEventSeq;

        // 仅扣除真实 OS 休眠时长（由 QueryUnbiasedInterruptTime 区分），绝不误扣全屏隐藏/息屏等视觉挂起期间的真实播放
        if (_posWasPlaying && osSleepMs > 0 && _lastReportedTickMs > 0)
        {
            _lastReportedTickMs += osSleepMs;
            if (_lastReportedAtUtc != DateTime.MinValue)
                _lastReportedAtUtc = _lastReportedAtUtc.AddMilliseconds(osSleepMs);
        }

        if (_optimisticSeekPosition is not null)
        {
            var dur = tlDurOpt ?? _cachedDuration;
            if (TryComputeOptimisticSeekPosition(
                rawOpt,
                dur,
                tlUpdatedOpt,
                isPlaying,
                _optimisticSeekPosition,
                _optimisticSeekTickMs,
                _optimisticSeekBaseRaw,
                _optimisticSeekBaseUpdatedUtc,
                nowTick,
                rate) is { } optPos)
            {
                _lastValidPosition = optPos;
                _lastValidPositionTickMs = nowTick;
                _timerElapsed = optPos;
                _posWasPlaying = isPlaying;
                _lastPosPlaybackRate = rate;
                return (optPos, dur);
            }

            ClearOptimisticSeekLocked();
        }

        if (rawOpt is { } raw && tlDurOpt is { } duration && duration > TimeSpan.Zero)
        {
            var inTitleHold = _trackChangedTickMs > 0 && nowTick >= _trackChangedTickMs
                && nowTick - _trackChangedTickMs < TitleHoldMs;
            var postSeekBypass = _awaitingPostSeekTimeline && nowTick <= _postSeekBypassUntilTickMs;
            if (_awaitingPostSeekTimeline && nowTick > _postSeekBypassUntilTickMs)
                _awaitingPostSeekTimeline = false;

            var validUpdated = tlUpdatedOpt.Year >= 2020;
            var hasPrev = _lastReportedPosition != TimeSpan.MinValue && _lastReportedTickMs != 0;
            if (!hasPrev && _trackSwitchFromPrevious)
            {
                if (IsStalePreSwitchTimeline(
                    _trackSwitchFromPrevious, _trackChangedUtc, _trackChangedTickMs, _prevTrackTimelineUpdatedUtc, tlUpdatedOpt, nowTick,
                    sampleRaw: raw, prevTrackDuration: _prevTrackDuration, sampleDuration: duration))
                {
                    _posWasPlaying = isPlaying;
                    _lastPosPlaybackRate = rate;
                    return (null, null);
                }
                _trackSwitchFromPrevious = false;
            }

            var sampleChanged = !hasPrev || raw != _lastReportedPosition
                || (validUpdated && tlUpdatedOpt != _lastTimelineUpdatedUtc);

            var (pos, dur) = AdvanceTimelinePosition(
                raw,
                duration,
                isPlaying,
                tlUpdatedOpt,
                nowUtc,
                nowTick,
                ref _lastReportedPosition,
                ref _lastReportedAtUtc,
                ref _lastTimelineUpdatedUtc,
                ref _lastReportedTickMs,
                ref _posWasPlaying,
                ref _timelineBlockedNegativeMs,
                ref _lastTimelineSampleTickMs,
                _lastValidPosition,
                playbackRate: rate,
                prevPlaybackRate: _lastPosPlaybackRate,
                bypassJitterDamping: inTitleHold || postSeekBypass,
                forceFreshSample: freshTimelineEvent);

            _lastPosPlaybackRate = rate;
            if (postSeekBypass && sampleChanged)
                _awaitingPostSeekTimeline = false;

            if (pos is { } validPos)
            {
                _lastValidPosition = validPos;
                _lastValidPositionTickMs = nowTick;
                _timerElapsed = validPos;   // 实时同步计时器基线，杜绝回落时产生时钟跳跃
            }

            return (pos, dur);
        }

        _posWasPlaying = isPlaying;
        _lastPosPlaybackRate = rate;

        // 容错与平滑过渡：若刚刚还在有效播放（3 秒内），继续沿着上一次有效位置按当前倍速外推
        if (isPlaying && _lastValidPosition is { } lastPos && _lastValidPositionTickMs > 0)
        {
            var graceMs = nowTick - _lastValidPositionTickMs;
            if (graceMs >= 0 && graceMs < 3000)
            {
                var smooth = lastPos + TimeSpan.FromMilliseconds(graceMs * rate);
                if (_cachedDuration is { } dSmooth && dSmooth > TimeSpan.Zero && smooth > dSmooth)
                    smooth = dSmooth;
                _timerElapsed = smooth;
                return (smooth, null);
            }
        }

        // 宽限期过期（或暂停）：清空 _lastValidPosition，使 CurrentLyric 回落到 _timerElapsed
        _lastValidPosition = null;
        _lastValidPositionTickMs = 0;
        return (null, null);
    }

    internal static double? ComputeProgress(TimeSpan? position, TimeSpan? duration)
    {
        if (position is null || duration is not { } d || d <= TimeSpan.Zero) return null;
        return Math.Clamp(position.Value.TotalSeconds / d.TotalSeconds, 0, 1);
    }
}
