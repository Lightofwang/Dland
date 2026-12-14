using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using IslandX.Core;
using IslandX.Providers;
using IslandX.Rendering;

namespace IslandX;

/// <summary>
/// 无活跃媒体时的「上次播放」播放器卡片（与实时 Now Playing 100% 同源视觉）：
///
/// 交互与生命周期约定：
/// - 工具栏左侧音乐图标（\uE8D6）始终可点；无实时媒体时停在上一次播放的播放器界面
///   （88×88 G3 圆角封面、歌名、艺人、上次进度条与时间戳、上一首/播放/下一首控件）；
/// - 优先停在最近一次专用音乐播放器（如网易云音乐）的曲目上；点「上一首/下一首」可切换浏览历史曲目；
/// - 点击「播放（▶）」异步调用 <see cref="MediaSessionProvider.TryResumeOrLaunchAsync"/> 恢复播放或冷启动播放器并精准续播对应歌曲；
/// - 一旦实时媒体开始播放（SetActivity 收到 ProviderId=="media"），立刻清掉 _recentMediaActive，
///   以完全一致的 420×176 尺寸零跳变无缝切回实时 Now Playing 卡片。
/// </summary>
public partial class IslandWindow
{
    private const double RecentMediaCardWidth = 420;
    private const double RecentMediaContentWidth = 380;
    private const double RecentMediaPadV = 18;
    private const double RecentMediaMinHeight = ExpandedHeight;
    private const double RecentMediaMaxHeight = 290;
    private const int RecentMediaArtCacheLimit = 16;
    private const double RecentPlayerProgressBarWidth = 276; // 380 - 88 - 16

    /// <summary>空闲音乐播放器卡片专属透明度弹簧（ζ≈1.0，无过冲闪烁），在构造函数中注册至 _allSprings。</summary>
    private readonly SpringValue _recentMediaOpacity = new(0, 180, 26.8);

    private static readonly Brush DarkRecentEmptyBg = CreateFrozenBrush(0x10, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DarkRecentEmptyBorder = CreateFrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DarkRecentEmptyIconBg = CreateFrozenBrush(0x16, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DarkRecentEmptyGlyph = CreateFrozenBrush(0x73, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DarkRecentEmptyTitle = CreateFrozenBrush(0xD4, 0xFF, 0xFF, 0xFF);
    private static readonly Brush DarkRecentEmptySub = CreateFrozenBrush(0x75, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightRecentEmptyBg = CreateFrozenBrush(0x0A, 0x00, 0x00, 0x00);
    private static readonly Brush LightRecentEmptyBorder = CreateFrozenBrush(0x14, 0x00, 0x00, 0x00);
    private static readonly Brush LightRecentEmptyIconBg = CreateFrozenBrush(0x12, 0x00, 0x00, 0x00);
    private static readonly Brush LightRecentEmptyGlyph = CreateFrozenBrush(0x8C, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightRecentEmptyTitle = CreateFrozenBrush(0xE6, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightRecentEmptySub = CreateFrozenBrush(0x8A, 0x1D, 0x1D, 0x1F);

    private static readonly Brush DarkPlayerArtBg = CreateFrozenBrush(0x1A, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightPlayerArtBg = CreateFrozenBrush(0x12, 0x00, 0x00, 0x00);
    private static readonly Brush DarkPlayerArtGlyph = CreateFrozenBrush(0x59, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightPlayerArtGlyph = CreateFrozenBrush(0x66, 0x1D, 0x1D, 0x1F);
    private static readonly Brush DarkPlayerTrackBg = CreateFrozenBrush(0x2E, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightPlayerTrackBg = CreateFrozenBrush(0x22, 0x00, 0x00, 0x00);
    private static readonly Brush DarkPlayerFillBg = CreateFrozenBrush(0xFA, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightPlayerFillBg = CreateFrozenBrush(0xE8, 0x1D, 0x1D, 0x1F);
    private static readonly Brush DarkPlayerTimeFg = CreateFrozenBrush(0xA6, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightPlayerTimeFg = CreateFrozenBrush(0x9E, 0x1D, 0x1D, 0x1F);

    private readonly Dictionary<string, ImageSource?> _recentArtCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _recentArtPending = new(StringComparer.OrdinalIgnoreCase);
    private int _recentArtGeneration;

    private MediaSessionProvider? _recentMediaProvider;
    private Action? _recentTracksChangedHandler;
    private Action<UiLanguage>? _recentMediaLanguageHandler;
    private DispatcherTimer? _recentMediaHintTimer;

    private bool _recentMediaActive;
    private bool _recentMediaCardShown;
    private bool _recentMediaOpenedFromPill;
    private bool _recentPlayerControlsWired;
    private double _recentMediaHeight = MediaExpandedHeight;
    private string? _recentMediaHintFlash;
    private int _recentMediaLaunching;
    private int _recentPlayerIndex = -1;
    private string? _recentSelectedIdentityKey;
    private RecentMediaItem? _displayedRecentItem;

    internal static string BuildRecentSelectionKey(RecentMediaItem item)
        => $"{RecentMediaStore.BuildTrackKey(item.Title, item.Artist)}\0{(item.SourceAppId ?? string.Empty).Trim().ToLowerInvariant()}\0{(item.SourceTrackId ?? string.Empty).Trim().ToLowerInvariant()}";

    internal static int ResolveRecentSelectionIndex(
        IReadOnlyList<RecentMediaItem> items,
        string? selectedIdentityKey,
        int fallbackIndex)
    {
        if (items.Count == 0) return -1;

        if (!string.IsNullOrEmpty(selectedIdentityKey))
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (string.Equals(BuildRecentSelectionKey(items[i]), selectedIdentityKey, StringComparison.Ordinal))
                    return i;
            }
        }

        if (fallbackIndex >= 0 && fallbackIndex < items.Count)
            return fallbackIndex;

        return RecentMediaStore.PickPreferredIdleTrackIndex(items);
    }

    // 确定性 STA 测试与截图导出覆盖项（产品路径为 null）
    private IReadOnlyList<RecentMediaItem>? _recentMediaOverrideItems;
    private DateTimeOffset? _recentMediaNowOverride;
    private Func<RecentMediaItem, Task<bool>>? _recentMediaResumeOverride;

    private bool IsLiveMediaActivity =>
        string.Equals(_activity?.ProviderId, "media", StringComparison.Ordinal);

    private bool IsRecentMediaCardVisible =>
        ComputeState() == IslandVisualState.Expanded
        && _shelfMode is null
        && !_airpodsActive
        && _recentMediaActive
        && !IsLiveMediaActivity;

    internal bool IsRecentMediaActive => _recentMediaActive;
    internal double RecentMediaTargetHeight => _recentMediaHeight;
    internal RecentMediaItem? DisplayedRecentMediaItem => _displayedRecentItem;

    /// <summary>由 App 在第二阶段注入媒体 Provider，监听最近播放历史变化（传 null 解绑）。</summary>
    public void BindRecentMedia(MediaSessionProvider? provider)
    {
        UnbindRecentMedia();
        if (provider is null) return;

        _recentMediaProvider = provider;
        _recentTracksChangedHandler = () =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(OnRecentTracksChanged);
        };
        _recentMediaLanguageHandler = _ =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed) return;
                if (IsRecentMediaCardVisible)
                    RebuildRecentMediaCard();
                if (_toolbarOpen)
                    RefreshToolbarStates();
            });
        };

        provider.RecentTracksChanged += _recentTracksChangedHandler;
        Loc.Changed += _recentMediaLanguageHandler;
    }

    private void UnbindRecentMedia()
    {
        StopRecentMediaTimers();

        if (_recentMediaProvider is not null && _recentTracksChangedHandler is not null)
            _recentMediaProvider.RecentTracksChanged -= _recentTracksChangedHandler;

        if (_recentMediaLanguageHandler is not null)
            Loc.Changed -= _recentMediaLanguageHandler;

        _recentTracksChangedHandler = null;
        _recentMediaLanguageHandler = null;
        _recentMediaProvider = null;
        ResetRecentArtCache();
    }

    private void StopRecentMediaTimers()
    {
        _recentMediaHintTimer?.Stop();
    }

    private void EnsureRecentPlayerControlsWired()
    {
        if (_recentPlayerControlsWired) return;
        _recentPlayerControlsWired = true;

        RecentPlayerArt.Clip = Squircle.Build(new Rect(0, 0, ExpandedArtSize, ExpandedArtSize), 22);

        WireRecentTransportButton(RecentPrevButton, () => StepRecentPlayerTrack(-1));
        WireRecentTransportButton(RecentPlayButton, () =>
        {
            if (_displayedRecentItem is { } item)
                TriggerRecentMediaResume(item);
        });
        WireRecentTransportButton(RecentNextButton, () => StepRecentPlayerTrack(+1));

        RecentPlayerPanel.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ToggleToolbar();
        };
    }

    private void WireRecentTransportButton(Border button, Action onClick)
    {
        var pressed = false;
        button.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            pressed = true;
            button.Opacity = 0.72;
        };
        button.MouseLeave += (_, _) =>
        {
            pressed = false;
            RefreshRecentNavButtonOpacity();
        };
        button.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var wasPressed = pressed;
            pressed = false;
            RefreshRecentNavButtonOpacity();
            if (wasPressed) onClick();
        };
        button.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ToggleToolbar();
        };
    }

    private void OnRecentTracksChanged()
    {
        if (_isClosed) return;
        PruneFailedRecentArt();

        if (IsRecentMediaCardVisible)
        {
            var prevHeight = _recentMediaHeight;
            RebuildRecentMediaCard();
            if (Math.Abs(_recentMediaHeight - prevHeight) > 0.5)
            {
                EnsureRecentMediaCanvasHeight();
                ApplyState(animate: true);
            }
        }
    }

    /// <summary>从右键工具栏点击音乐图标且无活跃媒体时打开「上次播放」播放器卡片。</summary>
    private void OpenRecentMediaCardFromToolbar()
    {
        if (_isClosed) return;

        ClearCompetingOverlaysFor(OverlayTarget.RecentMedia);

        if (!_recentMediaActive)
        {
            _recentMediaOpenedFromPill = !_expanded;
            _recentPlayerIndex = -1; // 每次新打开时默认停在最近一次音乐播放器曲目上
            _recentSelectedIdentityKey = null;
        }

        _recentMediaActive = true;
        _expanded = true;
        _collapseTimer.Stop();

        if (_snapshotActive) EndContentTransition();

        PrepareRecentMediaForExpanded();
        ApplyState(animate: true);
    }

    /// <summary>关闭空闲音乐播放器卡片；必要时同步解除无实时媒体时的音乐锁定态。</summary>
    private void CloseRecentMediaCard(bool unlockMedia)
    {
        if (!_recentMediaActive && !_recentMediaCardShown) return;

        var wasOpenedFromPill = _recentMediaOpenedFromPill;
        _recentMediaActive = false;
        _recentMediaOpenedFromPill = false;
        _recentMediaHintFlash = null;
        StopRecentMediaTimers();

        if (unlockMedia)
        {
            _expanded = false;
            if (string.Equals(_lockedView, MediaViewId, StringComparison.Ordinal)
                && _scheduler?.CurrentOf(MediaViewId) is null)
            {
                _lockedView = null;
                _peeking = null;
                _scheduler?.Pin(null, null);
            }
        }
        else if (wasOpenedFromPill && !IsLiveMediaActivity)
        {
            _expanded = false;
        }

        ApplyState(animate: true);
        if (_toolbarOpen) RefreshToolbarStates();
    }

    private void PrepareRecentMediaForExpanded()
    {
        EnsureRecentPlayerControlsWired();

        var entering = !_recentMediaCardShown;
        _recentMediaCardShown = true;

        if (entering)
        {
            if (_snapshotActive) EndContentTransition();
            RebuildRecentMediaCard();
        }
        else if (RecentMediaContent.Visibility != Visibility.Visible)
        {
            RecentMediaContent.Visibility = Visibility.Visible;
        }

        EnsureRecentMediaCanvasHeight();
    }

    private void OnRecentMediaCardClosing()
    {
        _recentMediaCardShown = false;
        _recentMediaHintFlash = null;
        StopRecentMediaTimers();
    }

    private void MaybeCollapseRecentMediaContent()
    {
        if (IsRecentMediaCardVisible) return;
        if (!_height.IsAtRest) return;
        if (!_recentMediaOpacity.IsAtRest || _recentMediaOpacity.Current > 0.004) return;

        if (RecentMediaContent.Visibility == Visibility.Visible)
            RecentMediaContent.Visibility = Visibility.Collapsed;
    }

    private void EnsureRecentMediaCanvasHeight()
    {
        var canvas = Math.Max(_canvasHeight, ShelfCanvasFor(_recentMediaHeight));
        if (canvas > _canvasHeight + 0.5)
        {
            SetCanvasHeight(canvas);
            ApplyVisuals();
        }
        else if (_toolbarOpen)
        {
            ApplyRequiredWindowHeight(ComputeRequiredWindowHeight(_canvasHeight));
        }
    }

    private IReadOnlyList<RecentMediaItem> GetDisplayRecentMediaItems()
    {
        if (_recentMediaOverrideItems is { } overridden)
            return overridden;

        return _recentMediaProvider?.RecentTracks ?? [];
    }

    private void StepRecentPlayerTrack(int delta)
    {
        var items = GetDisplayRecentMediaItems();
        if (items.Count <= 1) return;

        var currentIndex = ResolveRecentSelectionIndex(items, _recentSelectedIdentityKey, _recentPlayerIndex);
        _recentPlayerIndex = (currentIndex + delta + items.Count) % items.Count;
        _recentSelectedIdentityKey = BuildRecentSelectionKey(items[_recentPlayerIndex]);
        _recentMediaHintFlash = null;
        RebuildRecentMediaCard();
    }

    private void RebuildRecentMediaCard()
    {
        EnsureRecentPlayerControlsWired();

        if (RecentMediaContent.Visibility != Visibility.Visible)
            RecentMediaContent.Visibility = Visibility.Visible;

        var items = GetDisplayRecentMediaItems();
        RecentMediaHeader.Text = Loc.Island.RecentMediaHeader;
        RecentMediaSub.Text = string.Empty;

        if (items.Count == 0)
        {
            _displayedRecentItem = null;
            _recentPlayerIndex = -1;
            _recentSelectedIdentityKey = null;
            RecentPlayerPanel.Visibility = Visibility.Collapsed;
            RecentMediaEmptyWrapper.Visibility = Visibility.Visible;
            RecentMediaEmptyPanel.Visibility = Visibility.Visible;
            RecentMediaEmptyTitle.Text = Loc.Island.RecentMediaEmptyTitle;
            RecentMediaEmptySubtitle.Text = Loc.Island.RecentMediaEmptySubtitle;

            RecentMediaEmptyWrapper.InvalidateMeasure();
            RecentMediaEmptyWrapper.Measure(new Size(RecentMediaContentWidth, double.PositiveInfinity));
            var emptyMeasured = RecentMediaEmptyWrapper.DesiredSize.Height;
            if (emptyMeasured <= 0) emptyMeasured = 96;
            _recentMediaHeight = Math.Clamp(
                Math.Ceiling(emptyMeasured) + (2 * RecentMediaPadV),
                RecentMediaMinHeight,
                RecentMediaMaxHeight);
            ApplyRecentMediaTheme(rebuildRowsIfVisible: false);
            return;
        }

        _recentPlayerIndex = ResolveRecentSelectionIndex(items, _recentSelectedIdentityKey, _recentPlayerIndex);

        var item = items[_recentPlayerIndex];
        _recentSelectedIdentityKey = BuildRecentSelectionKey(item);
        _displayedRecentItem = item;

        RecentMediaEmptyWrapper.Visibility = Visibility.Collapsed;
        RecentMediaEmptyPanel.Visibility = Visibility.Collapsed;
        RecentPlayerPanel.Visibility = Visibility.Visible;

        RecentPlayerTitle.Text = item.Title;
        RefreshRecentPlayerSubtitle(item);
        ApplyRecentPlayerArtwork(item);
        ApplyRecentPlayerProgress(item);
        RefreshRecentNavButtonOpacity();
        ApplyRecentMediaTheme(rebuildRowsIfVisible: false);

        // 与实时媒体播放器卡片（MediaExpandedHeight = 176）严格等高，恢复播放切回 Now Playing 零高度跳变
        _recentMediaHeight = MediaExpandedHeight;
    }

    private void RefreshRecentPlayerSubtitle(RecentMediaItem item)
    {
        if (!string.IsNullOrWhiteSpace(_recentMediaHintFlash))
        {
            RecentPlayerArtist.Text = _recentMediaHintFlash;
            return;
        }

        if (!string.IsNullOrWhiteSpace(item.Artist))
        {
            RecentPlayerArtist.Text = item.Artist.Trim();
            return;
        }

        var app = !string.IsNullOrWhiteSpace(item.SourceAppDisplayName)
            ? item.SourceAppDisplayName.Trim()
            : RecentMediaStore.ResolveSourceAppDisplayName(item.SourceAppId);
        RecentPlayerArtist.Text = !string.IsNullOrEmpty(app) ? app : item.Album.Trim();
    }

    private void ApplyRecentPlayerArtwork(RecentMediaItem item)
    {
        var artwork = ResolveRecentArtwork(item.ArtworkPath, out _);
        if (artwork is not null)
        {
            RecentPlayerArtwork.Source = artwork;
            RecentPlayerArtwork.Visibility = Visibility.Visible;
            RecentPlayerArtFallback.Visibility = Visibility.Collapsed;
            return;
        }

        RecentPlayerArtwork.Source = null;
        RecentPlayerArtwork.Visibility = Visibility.Collapsed;
        RecentPlayerArtFallback.Visibility = Visibility.Visible;

        var accent = RecentMediaStore.TryParseAccentHex(item.AccentColorHex);
        var light = _lightSurface.Current > 0.5;
        if (accent is { } c)
        {
            RecentPlayerArtBackdrop.Background = CreateFrozenBrush(light ? (byte)0x26 : (byte)0x2E, c.R, c.G, c.B);
        }
        else
        {
            RecentPlayerArtBackdrop.Background = light ? LightPlayerArtBg : DarkPlayerArtBg;
        }
    }

    private void ApplyRecentPlayerProgress(RecentMediaItem item)
    {
        var trackWidth = RecentPlayerProgressHost.ActualWidth > 20
            ? RecentPlayerProgressHost.ActualWidth
            : RecentPlayerProgressBarWidth;

        if (item.DurationSeconds is { } dur && dur > 0)
        {
            var pos = Math.Clamp(item.LastPositionSeconds ?? 0.0, 0.0, dur);
            var ratio = Math.Clamp(pos / dur, 0.0, 1.0);
            var rem = Math.Max(0.0, dur - pos);

            RecentPlayerProgressFill.Width = Math.Round(trackWidth * ratio, 1);
            RecentPlayerElapsed.Text = MediaSessionProvider.FormatTrackTime(TimeSpan.FromSeconds(pos));
            RecentPlayerRemaining.Text = "-" + MediaSessionProvider.FormatTrackTime(TimeSpan.FromSeconds(rem));
        }
        else
        {
            RecentPlayerProgressFill.Width = 0;
            RecentPlayerElapsed.Text = "00:00";
            RecentPlayerRemaining.Text = "--:--";
        }
    }

    private void RefreshRecentNavButtonOpacity()
    {
        var multi = GetDisplayRecentMediaItems().Count > 1;
        RecentPrevButton.Opacity = multi ? 1.0 : 0.38;
        RecentNextButton.Opacity = multi ? 1.0 : 0.38;
        RecentPlayButton.Opacity = 1.0;
    }

    private void FlashRecentMediaHint(string text, int durationMs = 2200)
    {
        _recentMediaHintFlash = text;
        if (_displayedRecentItem is not null)
            RecentPlayerArtist.Text = text;
        RecentMediaSub.Text = text;

        _recentMediaHintTimer ??= new DispatcherTimer();
        _recentMediaHintTimer.Stop();
        _recentMediaHintTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
        _recentMediaHintTimer.Tick -= OnRecentMediaHintTimeout;
        _recentMediaHintTimer.Tick += OnRecentMediaHintTimeout;
        _recentMediaHintTimer.Start();
    }

    private void OnRecentMediaHintTimeout(object? sender, EventArgs e)
    {
        _recentMediaHintTimer?.Stop();
        if (_isClosed) return;
        _recentMediaHintFlash = null;
        if (_displayedRecentItem is { } item)
            RefreshRecentPlayerSubtitle(item);
        RecentMediaSub.Text = string.Empty;
    }

    private void ApplyRecentMediaTheme(bool rebuildRowsIfVisible = false)
    {
        var light = _lightSurface.Current > 0.5;
        RecentMediaHeader.Foreground = ThemeExpandedPrimaryBrush;
        RecentMediaSub.Foreground = ThemeSecondaryBrush;
        RecentMediaEmptyPanel.Background = light ? LightRecentEmptyBg : DarkRecentEmptyBg;
        RecentMediaEmptyPanel.BorderBrush = light ? LightRecentEmptyBorder : DarkRecentEmptyBorder;
        RecentMediaEmptyIconBg.Background = light ? LightRecentEmptyIconBg : DarkRecentEmptyIconBg;
        RecentMediaEmptyGlyph.Foreground = light ? LightRecentEmptyGlyph : DarkRecentEmptyGlyph;
        RecentMediaEmptyTitle.Foreground = light ? LightRecentEmptyTitle : DarkRecentEmptyTitle;
        RecentMediaEmptySubtitle.Foreground = light ? LightRecentEmptySub : DarkRecentEmptySub;

        RecentPlayerTitle.Foreground = ThemeExpandedPrimaryBrush;
        RecentPlayerArtist.Foreground = ThemeSecondaryBrush;
        RecentPlayerArtFallback.Foreground = light ? LightPlayerArtGlyph : DarkPlayerArtGlyph;
        if (RecentPlayerArtwork.Visibility != Visibility.Visible)
        {
            var accent = _displayedRecentItem is { } cur
                ? RecentMediaStore.TryParseAccentHex(cur.AccentColorHex)
                : null;
            RecentPlayerArtBackdrop.Background = accent is { } c
                ? CreateFrozenBrush(light ? (byte)0x26 : (byte)0x2E, c.R, c.G, c.B)
                : (light ? LightPlayerArtBg : DarkPlayerArtBg);
        }
        else
        {
            RecentPlayerArtBackdrop.Background = light ? LightPlayerArtBg : DarkPlayerArtBg;
        }
        RecentPlayerProgressTrack.Background = light ? LightPlayerTrackBg : DarkPlayerTrackBg;
        RecentPlayerProgressFill.Background = light ? LightPlayerFillBg : DarkPlayerFillBg;
        RecentPlayerElapsed.Foreground = light ? LightPlayerTimeFg : DarkPlayerTimeFg;
        RecentPlayerRemaining.Foreground = light ? LightPlayerTimeFg : DarkPlayerTimeFg;

        var glyphFg = ThemeExpandedPrimaryBrush;
        RecentPrevGlyph.Foreground = glyphFg;
        RecentPlayGlyph.Foreground = glyphFg;
        RecentNextGlyph.Foreground = glyphFg;

        if (rebuildRowsIfVisible && IsRecentMediaCardVisible)
            RebuildRecentMediaCard();
    }

    /// <summary>
    /// 取缓存封面（176px 高清适配 88×88 @ 2× DPI）。未命中时确定性测试路径同步解码，产品路径后台异步解码并回填。
    /// </summary>
    private ImageSource? ResolveRecentArtwork(string? artworkPath, out bool pending)
    {
        pending = false;
        if (string.IsNullOrWhiteSpace(artworkPath))
            return null;

        if (_recentArtCache.TryGetValue(artworkPath, out var cached))
            return cached;

        if (_recentArtCache.Count >= RecentMediaArtCacheLimit)
            _recentArtCache.Clear();

        if (_recentMediaOverrideItems is not null)
        {
            var loaded = RecentMediaStore.LoadArtwork(artworkPath, decodePixelWidth: 176);
            _recentArtCache[artworkPath] = loaded;
            return loaded;
        }

        pending = true;
        if (!_recentArtPending.ContainsKey(artworkPath))
        {
            _recentArtPending[artworkPath] = [];
            _ = DecodeRecentArtworkAsync(artworkPath, _recentArtGeneration);
        }
        return null;
    }

    private async Task DecodeRecentArtworkAsync(string artworkPath, int generation)
    {
        ImageSource? loaded = null;
        try
        {
            loaded = await Task.Run(() => RecentMediaStore.LoadArtwork(artworkPath, decodePixelWidth: 176)).ConfigureAwait(false);
        }
        catch
        {
            loaded = null;
        }

        if (_isClosed) return;
        try
        {
            _ = Dispatcher.BeginInvoke(() => CompleteRecentArtworkDecode(artworkPath, generation, loaded));
        }
        catch
        {
        }
    }

    private void CompleteRecentArtworkDecode(string artworkPath, int generation, ImageSource? loaded)
    {
        if (_isClosed || generation != _recentArtGeneration) return;
        _recentArtPending.Remove(artworkPath);

        if (_recentArtCache.Count >= RecentMediaArtCacheLimit)
            _recentArtCache.Clear();
        _recentArtCache[artworkPath] = loaded;

        if (loaded is null) return;
        if (_displayedRecentItem is { } cur
            && string.Equals(cur.ArtworkPath, artworkPath, StringComparison.OrdinalIgnoreCase))
        {
            RecentPlayerArtwork.Source = loaded;
            RecentPlayerArtwork.Visibility = Visibility.Visible;
            RecentPlayerArtFallback.Visibility = Visibility.Collapsed;
        }
    }

    private void ResetRecentArtCache()
    {
        _recentArtGeneration++;
        _recentArtCache.Clear();
        _recentArtPending.Clear();
    }

    private void PruneFailedRecentArt()
    {
        List<string>? failed = null;
        foreach (var (path, image) in _recentArtCache)
        {
            if (image is null) (failed ??= []).Add(path);
        }
        if (failed is null) return;
        foreach (var path in failed) _recentArtCache.Remove(path);
    }

    private void TriggerRecentMediaResume(RecentMediaItem item)
    {
        if (_isClosed) return;
        if (Interlocked.Exchange(ref _recentMediaLaunching, 1) != 0) return;

        var appName = !string.IsNullOrWhiteSpace(item.SourceAppDisplayName)
            ? item.SourceAppDisplayName.Trim()
            : RecentMediaStore.ResolveSourceAppDisplayName(item.SourceAppId);

        FlashRecentMediaHint(
            Loc.Island.RecentMediaOpeningHint(appName),
            durationMs: 3200);

        var resumeFunc = _recentMediaResumeOverride
            ?? (_recentMediaProvider is { } provider
                ? new Func<RecentMediaItem, Task<bool>>(provider.TryResumeOrLaunchAsync)
                : null);

        if (resumeFunc is null)
        {
            Interlocked.Exchange(ref _recentMediaLaunching, 0);
            FlashRecentMediaHint(Loc.Island.RecentMediaPlayerUnavailable);
            return;
        }

        _ = Task.Run(async () =>
        {
            var ok = false;
            try
            {
                ok = await resumeFunc(item).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Diag.Log($"[RecentMedia] TryResumeOrLaunchAsync 异常: {ex.Message}");
                ok = false;
            }
            finally
            {
                Interlocked.Exchange(ref _recentMediaLaunching, 0);
                if (!_isClosed)
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_isClosed || !IsRecentMediaCardVisible) return;
                        FlashRecentMediaHint(ok
                            ? Loc.Island.RecentMediaResumed
                            : Loc.Island.RecentMediaUnableToOpen);
                    });
                }
            }
        });
    }

    /// <summary>STA 测试与截图导出入口：用确定性曲目列表与时间戳渲染「上次播放」播放器卡片。</summary>
    internal void RenderRecentMediaForTest(
        IReadOnlyList<RecentMediaItem> items,
        DateTimeOffset? nowOverride = null,
        Func<RecentMediaItem, Task<bool>>? resumeOverride = null)
    {
        if (_isClosed) return;

        if (_shelfMode is not null) CloseShelf();
        if (_airpodsActive) CloseAirPodsCard();
        _agyQuotaDemoActive = false;

        _recentMediaOverrideItems = items;
        _recentMediaNowOverride = nowOverride;
        _recentMediaResumeOverride = resumeOverride;
        _recentMediaHintFlash = null;
        _recentMediaHintTimer?.Stop();
        _recentPlayerIndex = -1;
        ResetRecentArtCache();

        _recentMediaActive = true;
        _expanded = true;
        _collapseTimer.Stop();
        _peeking = MediaViewId;
        _lockedView = MediaViewId;

        if (_snapshotActive) EndContentTransition();

        RebuildRecentMediaCard();
        _recentMediaCardShown = true;
        EnsureRecentMediaCanvasHeight();
        ApplyState(animate: false);
        ApplyVisuals();
        if (_toolbarOpen) RefreshToolbarStates();
    }

    internal void ClickRecentMediaItemForTest(RecentMediaItem item) => TriggerRecentMediaResume(item);

    internal void StepRecentPlayerTrackForTest(int delta) => StepRecentPlayerTrack(delta);
}
