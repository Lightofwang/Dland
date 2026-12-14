using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IslandX.Contracts;
using IslandX.Core;
using IslandX.Providers;

namespace IslandX;

/// <summary>
/// Split 态右侧后台切歌歌名气泡：
/// 当主岛体不在歌曲页面（如锁定在 AGY 额度 / 时钟 / 天气等视图）且后台切到新歌时，
/// 右侧独立气泡弹出约 2.8s 展示新歌歌名（带圆角小封面或音符回落图标），随后丝滑收拢回原右侧气泡（如 AGY 旋转小球）或彻底收起。
/// </summary>
public partial class IslandWindow
{
    private const int MediaBannerDurationMs = 2800;
    private const double MediaBannerFontSize = 11.5;
    private const double MediaBannerMaxTextWidth = 196;
    private const double MediaBannerMinWidth = 68;
    private const double MediaBannerMaxWidth = 250;
    private const double MediaBannerSwapShiftPx = 3.5;

    /// <summary>右侧切歌横幅连续切歌交叉淡化弹簧（~150ms 临界阻尼，注册至 _allSprings）。</summary>
    private readonly SpringValue _mediaBannerSwap = new(1, 680, 52.2);

    /// <summary>右侧切歌横幅异步晚到封面独立淡入弹簧（~160ms 临界阻尼，注册至 _allSprings）。</summary>
    private readonly SpringValue _mediaBannerArtOpacity = new(1, 620, 49.8);

    private MediaSessionProvider? _mediaProvider;
    private long _mediaBindingGeneration;
    private bool _mediaDetached;
    private Action<IslandActivity?>? _mediaActivityChangedHandler;
    private Action<MediaTrackBannerInfo>? _mediaTrackChangedHandler;
    private Action<MediaTrackBannerInfo>? _mediaTrackArtworkHandler;
    private DispatcherTimer? _mediaBannerTimer;

    private bool _mediaBannerActive;
    private bool _mediaBannerDisplayed;
    private bool _mediaBannerSwapActive;
    private double _mediaBannerSwapHostWidth;
    private bool _mediaBannerArtFadeActive;
    private ImageSource? _mediaBannerRenderedArtwork;
    private string _mediaBannerTitle = string.Empty;
    private string _mediaBannerArtist = string.Empty;
    private double _mediaBannerBubbleWidth = SplitDotSize;
    private RectangleGeometry? _mediaBannerClip;
    private double _lastMediaBannerClipW = -1;
    private double _lastMediaBannerClipHostW = -1;

    // ===== 右侧后台听歌律动小球状态（不在音乐页且右侧槽位空闲时出现） =====
    private static readonly float[] IdleMediaSplitSpectrum = [0f, 0f, 0f, 0f, 0f, 0f];
    private bool _mediaPulseEnabled = true;
    private bool _backgroundMediaPlaying;
    private Color? _backgroundMediaAccent;
    private bool _mediaPulseDisplayed;
    private bool _mediaPulseHitWired;
    private bool? _mediaPulseOverrideForTest;
    private Color? _mediaPulseAccentOverrideForTest;
    private Color? _lastAppliedMediaSplitAccent;
    private bool _mediaSplitAccentInitialized;

    /// <summary>当前主岛体是否正展示歌曲页面（处于歌曲页时主胶囊已自带切歌驻留，无需在右侧重复弹歌名）。</summary>
    private bool IsOnMediaView =>
        string.Equals(_activity?.ProviderId, "media", StringComparison.Ordinal)
        && _shelfMode is null
        && !_airpodsActive
        && !_agyQuotaDemoActive;

    /// <summary>右侧切歌歌名横幅逻辑上是否处于 2.8s 激活期。</summary>
    internal bool IsMediaBannerActive => _mediaBannerActive;

    /// <summary>右侧切歌歌名横幅图层当前是否仍在展示（含淡出尾段）。</summary>
    internal bool IsMediaBannerDisplayed => _mediaBannerDisplayed;

    /// <summary>右侧切歌横幅连续切歌交叉淡化是否正在运行。</summary>
    internal bool IsMediaBannerSwapActive => _mediaBannerSwapActive;

    /// <summary>右侧切歌横幅晚到封面独立淡入是否正在运行。</summary>
    internal bool IsMediaBannerArtFadeActive => _mediaBannerArtFadeActive;

    /// <summary>右侧切歌歌名横幅当前展示的歌名文本。</summary>
    internal string MediaBannerText => MediaSplitBannerText.Text;

    /// <summary>右侧切歌歌名横幅按歌名实测出的目标气泡宽度（DIP）。</summary>
    internal double MediaBannerBubbleWidth => _mediaBannerBubbleWidth;

    /// <summary>右侧后台听歌律动小球当前是否处于显示态。</summary>
    internal bool IsMediaPulseOrbDisplayed => _mediaPulseDisplayed;

    /// <summary>右侧后台听歌律动小球内的频谱控件（供离线截图与几何测试读取）。</summary>
    internal Rendering.SpectrumBars MediaSplitSpectrumBars => MediaSplitSpectrum;

    /// <summary>由 App 同步音乐与频谱总开关：关掉频谱或音乐模块时同步收回右侧律动小球。</summary>
    public void SetMediaPulseEnabled(bool enabled)
    {
        if (_mediaPulseEnabled == enabled) return;
        _mediaPulseEnabled = enabled;
        SyncMediaSplitPulseState();
    }

    /// <summary>由 App 在第二阶段后台初始化时注入媒体 Provider，监听后台切歌与播放状态（传 null 解绑）。</summary>
    public void BindMedia(MediaSessionProvider? provider)
    {
        UnbindMedia();
        if (provider is null || _isClosed) return;

        _mediaProvider = provider;
        _mediaDetached = false;
        var binding = _mediaBindingGeneration;
        void Post(Action action)
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() =>
            {
                // 即使同一个 Provider 被重新绑定，也不能消费上次排队的切歌和封面。
                if (!_isClosed && binding == _mediaBindingGeneration) action();
            });
        }

        _mediaActivityChangedHandler = activity => Post(() => OnBackgroundMediaActivityChanged(activity));
        _mediaTrackChangedHandler = info => Post(() => OnMediaTrackChanged(info));
        _mediaTrackArtworkHandler = info => Post(() => OnMediaTrackArtworkUpdated(info));

        provider.ActivityChanged += _mediaActivityChangedHandler;
        provider.TrackChanged += _mediaTrackChangedHandler;
        provider.TrackArtworkUpdated += _mediaTrackArtworkHandler;
        EnsureMediaSplitPulseHitWired();

        if (_scheduler?.CurrentOf(MediaViewId) is { } existing)
            OnBackgroundMediaActivityChanged(existing);
    }

    private void UnbindMedia()
    {
        _mediaBindingGeneration++;
        _mediaDetached = true;
        StopMediaBannerTimer();
        if (_mediaProvider is not null)
        {
            if (_mediaActivityChangedHandler is not null)
                _mediaProvider.ActivityChanged -= _mediaActivityChangedHandler;
            if (_mediaTrackChangedHandler is not null)
                _mediaProvider.TrackChanged -= _mediaTrackChangedHandler;
            if (_mediaTrackArtworkHandler is not null)
                _mediaProvider.TrackArtworkUpdated -= _mediaTrackArtworkHandler;
        }

        _mediaActivityChangedHandler = null;
        _mediaTrackChangedHandler = null;
        _mediaTrackArtworkHandler = null;
        _mediaProvider = null;
        _backgroundMediaPlaying = false;
        _backgroundMediaAccent = null;
        if (_isMusicSeeking) CancelMusicSeek();

        var hadSplit = _mediaBannerActive || _mediaBannerDisplayed || _mediaPulseDisplayed;
        _mediaBannerActive = _mediaBannerDisplayed = false;
        _mediaBannerTitle = MediaSplitBannerText.Text = string.Empty;
        _mediaBannerArtist = string.Empty;
        _mediaBannerBubbleWidth = SplitDotSize;
        _mediaBannerOpacity.SnapTo(0);
        EndMediaBannerSwapTransition();
        ApplyMediaBannerIcon(null, animateFadeIn: false);
        MediaSplitBannerHost.Opacity = 0;
        MediaSplitBannerHost.Clip = _mediaBannerClip = null;
        _lastMediaBannerClipW = _lastMediaBannerClipHostW = -1;

        _mediaPulseDisplayed = false;
        _mediaPulseOpacity.SnapTo(0);
        MediaSplitSpectrum.Opacity = 0;
        SetSenseHitTargetActive(MediaSplitPulseHitTarget, false);
        if (!_isClosed && hadSplit) ApplyState(animate: true);
    }

    private void EnsureMediaSplitPulseHitWired()
    {
        if (_mediaPulseHitWired) return;
        _mediaPulseHitWired = true;

        MediaSplitPulseHitTarget.MouseLeftButtonDown += (_, e) => e.Handled = true;
        MediaSplitPulseHitTarget.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SwitchToMusicFromSplitPulseOrb();
        };
    }

    private void SwitchToMusicFromSplitPulseOrb()
    {
        if (_isClosed || !_mediaPulseDisplayed) return;
        SwitchToMusicCore(respectLockedView: false);
        if (_scheduler is not null
            && !string.Equals(_scheduler.Peek()?.ProviderId, MediaViewId, StringComparison.Ordinal)
            && _scheduler.CurrentOf(MediaViewId) is not null)
        {
            // 仅传 providerId 而不传静态快照，避免把歌词冻住在该刻的文本上
            _scheduler.Pin(MediaViewId, peek: null);
        }
    }

    private void TryShowFreshPlaybackMediaBanner()
    {
        if (_isClosed || ComputeState() != IslandVisualState.Pill || IsOnMediaView)
            return;

        if (_scheduler?.CurrentOf(MediaViewId) is not { } mediaAct
            || string.IsNullOrWhiteSpace(mediaAct.Title))
            return;

        TriggerMediaBanner(new MediaTrackBannerInfo(
            mediaAct.Title,
            mediaAct.Subtitle ?? string.Empty,
            mediaAct.Artwork,
            mediaAct.AccentColor));
    }

    private void OnBackgroundMediaActivityChanged(IslandActivity? activity)
    {
        if (_isClosed) return;

        var playing = activity?.IsPlaying == true;
        var accent = activity?.AccentColor;
        var changed = _backgroundMediaPlaying != playing || _backgroundMediaAccent != accent;
        _backgroundMediaPlaying = playing;
        _backgroundMediaAccent = accent;

        if (changed)
            SyncMediaSplitPulseState();
    }

    private bool ResolveBackgroundMediaPlaying()
    {
        if (_mediaPulseOverrideForTest is { } forced) return forced;
        if (_mediaDetached || !_mediaPulseEnabled) return false;
        if (_scheduler?.CurrentOf(MediaViewId) is { } current)
            return current.IsPlaying;
        return _backgroundMediaPlaying;
    }

    private Color? ResolveBackgroundMediaAccent()
    {
        if (_mediaPulseAccentOverrideForTest is { } forced) return forced;
        if (_scheduler?.CurrentOf(MediaViewId) is { } current && current.AccentColor is { } c)
            return c;
        return _backgroundMediaAccent;
    }

    private void ApplyMediaSplitSpectrumAccent(bool force = false)
    {
        Color? resolved;
        if (_mediaPulseAccentOverrideForTest is { } forcedAccent)
        {
            resolved = _lightSurface.Current <= 0.5 ? forcedAccent : AdjustAccentForLightSurface(forcedAccent);
        }
        else
        {
            resolved = ResolveSpectrumAccentForTheme(ResolveBackgroundMediaAccent(), ResolveActiveOrBackgroundMediaActivity());
        }
        if (!force && _mediaSplitAccentInitialized && _lastAppliedMediaSplitAccent == resolved)
            return;

        _mediaSplitAccentInitialized = true;
        _lastAppliedMediaSplitAccent = resolved;
        MediaSplitSpectrum.SetAccent(resolved);
    }

    private void SyncMediaSplitPulseState()
    {
        if (_isClosed) return;

        if (_mediaPulseDisplayed)
            ApplyMediaSplitSpectrumAccent();
        if (DotSpectrum.Visibility == Visibility.Visible || _dotVisualizerMix.Target > 0.5)
            DotSpectrum.SetAppearance(ResolveDotMusicAccent(), _lightSurface.Current);

        var wantPulse = ShouldWantMediaPulseNow();
        var synced = wantPulse == (_mediaPulseDisplayed && _mediaPulseOpacity.Target > 0.5 && _split.Target > 0.5);
        var state = ComputeState();
        var specialBanner = _welcomeActive || _updateBannerActive || _bootGreetingActive;
        var wantDotViz = _dotMode && !specialBanner && !_expanded && !_dotHoverEngaged && state == IslandVisualState.Dot && ResolveDotMusicPlaying();
        var dotSynced = !(_dotMode && state == IslandVisualState.Dot) || wantDotViz == (_dotVisualizerMix.Target > 0.5);
        if (!synced || !dotSynced)
        {
            ApplyState(animate: true);
        }
        else if ((wantPulse && !_renderHooked && IsMediaSplitPulsing)
            || (wantDotViz && !_renderHooked && IsDotMusicPulsing))
        {
            HookRender();
        }
    }

    private bool ShouldWantMediaPulseNow()
    {
        var state = ComputeState();
        var specialBanner = _welcomeActive || _updateBannerActive || _bootGreetingActive;
        var effectivePrivacy = EffectivePrivacyStatus;
        var effectiveAgyRunning = ResolveAgyRunning();
        var wantTransient = !specialBanner && _hasTransient
            && (state == IslandVisualState.Pill || IsPrivacyTransient(_transient));
        var muteHintActive = !specialBanner && !wantTransient && IsMuteHintActive;
        var wantPrivacy = !specialBanner && !wantTransient && !muteHintActive && effectivePrivacy.AnyActive;
        var wantMilestone = !specialBanner && !wantTransient && !wantPrivacy && _milestoneBannerActive && !IsViewingMilestoneOwner && state == IslandVisualState.Pill;
        var wantMediaBanner = !specialBanner && !wantTransient && !wantPrivacy && !wantMilestone && _mediaBannerActive && !IsOnMediaView && state == IslandVisualState.Pill;
        var wantAgyBanner = !specialBanner && !wantTransient && !wantPrivacy && !wantMilestone && !wantMediaBanner && effectiveAgyRunning && _agyBannerActive && state == IslandVisualState.Pill;
        var wantAgySpinner = !specialBanner && !wantTransient && !wantPrivacy && !wantMilestone && !wantMediaBanner && effectiveAgyRunning && !wantAgyBanner && state == IslandVisualState.Pill;

        return !specialBanner
            && !wantTransient
            && !wantPrivacy
            && !wantMilestone
            && !wantMediaBanner
            && !wantAgyBanner
            && !wantAgySpinner
            && !IsOnMediaView
            && state == IslandVisualState.Pill
            && ResolveBackgroundMediaPlaying();
    }

    /// <summary>STA 测试入口：模拟后台听歌状态、封面主色与频谱快照，验证右侧律动小球显隐/让位/点击切回与 2× 渲染。</summary>
    internal void SetBackgroundMediaPulseForTest(bool? playing, Color? accent = null, float[]? spectrum = null)
    {
        _mediaPulseOverrideForTest = playing;
        _mediaPulseAccentOverrideForTest = accent;
        if (spectrum is not null)
            MediaSplitSpectrum.SetValues(spectrum);
        EnsureMediaSplitPulseHitWired();
        ApplyMediaSplitSpectrumAccent(force: true);
        ApplyState(animate: true);
    }

    /// <summary>STA 测试入口：模拟单击右侧律动小球，验证一键切回音乐页。</summary>
    internal void ClickMediaPulseOrbForTest() => SwitchToMusicFromSplitPulseOrb();

    /// <summary>STA 测试入口：模拟后台切到一首新歌，验证非歌曲页右侧弹歌名、歌曲页静默不弹等判据。</summary>
    internal void NotifyMediaTrackChangedForTest(MediaTrackBannerInfo info) => OnMediaTrackChanged(info);

    internal void QueueMediaTrackChangedForTest(MediaTrackBannerInfo info) => _mediaTrackChangedHandler?.Invoke(info);

    /// <summary>STA 测试入口：模拟后台切歌后异步封面晚到，验证封面独立平滑淡入。</summary>
    internal void NotifyMediaTrackArtworkUpdatedForTest(MediaTrackBannerInfo info) => OnMediaTrackArtworkUpdated(info);

    /// <summary>STA 测试入口：立刻触发 2.8s 歌名横幅到期，转入丝滑变回原气泡/收起。</summary>
    internal void ExpireMediaBannerForTest() => OnMediaBannerTimeout(null, EventArgs.Empty);

    private void OnMediaTrackChanged(MediaTrackBannerInfo info)
    {
        if (_isClosed || _mediaDetached || string.IsNullOrWhiteSpace(info.Title)) return;
        if (_isMusicSeeking && !IsCurrentSeekTarget(_musicSeekTarget)) CancelMusicSeek();

        // 仅在收起胶囊态且主岛体不在歌曲页时，才通过右侧气泡弹出新歌歌名；
        // 若主岛体已在歌曲页（或仲裁器刚刚把主位切给歌曲页），主胶囊自带切歌转场，绝不重复弹出。
        var schedulerOnMedia = string.Equals(_scheduler?.Peek()?.ProviderId, "media", StringComparison.Ordinal);
        if (IsOnMediaView || (schedulerOnMedia && _shelfMode is null && !_airpodsActive && !_agyQuotaDemoActive))
            return;

        if (ComputeState() != IslandVisualState.Pill)
            return;

        TriggerMediaBanner(info);
    }

    /// <summary>纯判据：晚到封面或重复切歌事件是否与当前横幅展示的是同一首歌（同时校验标题与艺人，允许艺人从空补全，拒绝非空艺人冲突）。</summary>
    internal static bool MatchesMediaBannerTrack(
        string bannerTitle,
        string bannerArtist,
        string incomingTitle,
        string incomingArtist)
    {
        var bt = (bannerTitle ?? string.Empty).Trim();
        var it = (incomingTitle ?? string.Empty).Trim();
        if (bt.Length == 0 || !string.Equals(bt, it, StringComparison.Ordinal))
            return false;

        var ba = (bannerArtist ?? string.Empty).Trim();
        var ia = (incomingArtist ?? string.Empty).Trim();
        if (ba.Length == 0 || ia.Length == 0)
            return true;

        return string.Equals(ba, ia, StringComparison.OrdinalIgnoreCase);
    }

    private void OnMediaTrackArtworkUpdated(MediaTrackBannerInfo info)
    {
        if (_isClosed || !_mediaBannerActive || info.Artwork is null) return;
        if (!MatchesMediaBannerTrack(_mediaBannerTitle, _mediaBannerArtist, info.Title, info.Artist)) return;
        if (string.IsNullOrEmpty(_mediaBannerArtist) && !string.IsNullOrWhiteSpace(info.Artist))
            _mediaBannerArtist = info.Artist.Trim();
        if (ReferenceEquals(_mediaBannerRenderedArtwork, info.Artwork)) return;

        var shouldFade = _mediaBannerDisplayed
            && _mediaBannerOpacity.Current > 0.2
            && _split.Current > 0.2
            && !_mediaBannerSwapActive;
        ApplyMediaBannerIcon(info.Artwork, animateFadeIn: shouldFade);
        if (shouldFade) HookRender();
    }

    private void TriggerMediaBanner(MediaTrackBannerInfo info)
    {
        var title = info.Title.Trim();
        var artist = (info.Artist ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(title)) return;

        var alreadyVisible = _mediaBannerActive
            && _mediaBannerDisplayed
            && _mediaBannerOpacity.Current > 0.5
            && _split.Current > 0.5;

        if (alreadyVisible && MatchesMediaBannerTrack(_mediaBannerTitle, _mediaBannerArtist, title, artist))
        {
            if (string.IsNullOrEmpty(_mediaBannerArtist) && !string.IsNullOrEmpty(artist))
                _mediaBannerArtist = artist;
            StartMediaBannerTimer();
            if (info.Artwork is not null && !ReferenceEquals(_mediaBannerRenderedArtwork, info.Artwork))
            {
                ApplyMediaBannerIcon(info.Artwork, animateFadeIn: !_mediaBannerSwapActive);
                if (_mediaBannerArtFadeActive) HookRender();
            }
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var newBubbleWidth = MeasureMediaBannerBubbleWidth(title, dpi > 0 ? dpi : 1.0);

        if (alreadyVisible)
        {
            CaptureMediaBannerSwapSnapshot();
            var oldHostW = Math.Max(_mediaBannerBubbleWidth, MediaSplitBannerHost.ActualWidth);
            _mediaBannerTitle = title;
            _mediaBannerArtist = artist;
            _mediaBannerBubbleWidth = newBubbleWidth;
            _mediaBannerSwapHostWidth = Math.Max(oldHostW, newBubbleWidth);
            MediaSplitBannerHost.Width = _mediaBannerSwapHostWidth;
            MediaSplitBannerText.Text = title;
            ApplyMediaBannerIcon(info.Artwork, animateFadeIn: false);

            if (MediaSplitBannerSwapSnapshot.Source is not null)
            {
                _mediaBannerSwapActive = true;
                _mediaBannerSwap.SnapTo(0);
                _mediaBannerSwap.SetTarget(1);
                ApplyMediaBannerSwapVisuals();
            }
            else
            {
                EndMediaBannerSwapTransition();
            }
        }
        else
        {
            EndMediaBannerSwapTransition();
            _mediaBannerTitle = title;
            _mediaBannerArtist = artist;
            _mediaBannerBubbleWidth = newBubbleWidth;
            MediaSplitBannerHost.Width = _mediaBannerBubbleWidth;
            MediaSplitBannerText.Text = title;
            ApplyMediaBannerIcon(info.Artwork, animateFadeIn: false);
        }

        _mediaBannerActive = true;
        StartMediaBannerTimer();
        ApplyState(animate: true);
    }

    private void CaptureMediaBannerSwapSnapshot()
    {
        if (_mediaBannerSwapActive)
            EndMediaBannerSwapTransition();

        try
        {
            if (MediaSplitBannerPanel.ActualWidth <= 1 || MediaSplitBannerPanel.ActualHeight <= 1)
            {
                MediaSplitBannerPanel.Measure(new Size(double.PositiveInfinity, SplitDotSize));
                var desiredW = Math.Max(1.0, MediaSplitBannerPanel.DesiredSize.Width);
                var desiredH = Math.Max(1.0, MediaSplitBannerPanel.DesiredSize.Height);
                MediaSplitBannerPanel.Arrange(new Rect(0, 0, desiredW, desiredH));
            }

            var dipW = MediaSplitBannerPanel.ActualWidth > 1
                ? MediaSplitBannerPanel.ActualWidth
                : Math.Max(1.0, MediaSplitBannerPanel.DesiredSize.Width);
            var dipH = MediaSplitBannerPanel.ActualHeight > 1
                ? MediaSplitBannerPanel.ActualHeight
                : Math.Max(1.0, Math.Min(SplitDotSize, MediaSplitBannerPanel.DesiredSize.Height));
            if (dipW <= 1 || dipH <= 1) return;

            var dpi = VisualTreeHelper.GetDpi(this);
            var pxW = Math.Max(1, (int)Math.Ceiling(dipW * dpi.DpiScaleX));
            var pxH = Math.Max(1, (int)Math.Ceiling(dipH * dpi.DpiScaleY));
            var rtb = new RenderTargetBitmap(
                pxW,
                pxH,
                96.0 * dpi.DpiScaleX,
                96.0 * dpi.DpiScaleY,
                PixelFormats.Pbgra32);
            rtb.Render(MediaSplitBannerPanel);
            rtb.Freeze();

            MediaSplitBannerSwapSnapshot.Source = rtb;
            MediaSplitBannerSwapSnapshot.Visibility = Visibility.Visible;
            MediaSplitBannerSwapSnapshot.Opacity = 1;
            MediaSplitBannerSwapOutShift.Y = 0;
        }
        catch
        {
            MediaSplitBannerSwapSnapshot.Source = null;
            MediaSplitBannerSwapSnapshot.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyMediaBannerSwapVisuals()
    {
        var swap = Math.Clamp(_mediaBannerSwap.Current, 0, 1);
        var fadeOut = Math.Clamp(1.0 - (swap * 1.6), 0, 1);
        var fadeIn = Math.Clamp((swap - 0.12) / 0.72, 0, 1);

        if (MediaSplitBannerSwapSnapshot.Source is not null)
        {
            MediaSplitBannerSwapSnapshot.Opacity = fadeOut;
            MediaSplitBannerSwapOutShift.Y = (1.0 - fadeOut) * -MediaBannerSwapShiftPx;
        }

        MediaSplitBannerPanel.Opacity = fadeIn;
        MediaSplitBannerSwapInShift.Y = (1.0 - fadeIn) * MediaBannerSwapShiftPx;
    }

    private void EndMediaBannerSwapTransition()
    {
        _mediaBannerSwapActive = false;
        _mediaBannerSwapHostWidth = 0;
        _mediaBannerSwap.SnapTo(1);
        MediaSplitBannerSwapSnapshot.Visibility = Visibility.Collapsed;
        MediaSplitBannerSwapSnapshot.Source = null;
        MediaSplitBannerSwapSnapshot.Opacity = 0;
        MediaSplitBannerSwapOutShift.Y = 0;
        MediaSplitBannerPanel.Opacity = 1;
        MediaSplitBannerSwapInShift.Y = 0;
        if (_mediaBannerBubbleWidth >= SplitDotSize)
            MediaSplitBannerHost.Width = _mediaBannerBubbleWidth;
    }

    private void ApplyMediaBannerIcon(ImageSource? artwork, bool animateFadeIn)
    {
        if (artwork is not null)
        {
            if (animateFadeIn)
            {
                if (_mediaBannerRenderedArtwork is { } prevArt)
                {
                    MediaSplitBannerArtPrev.Source = prevArt;
                    MediaSplitBannerArtPrev.Opacity = 1;
                    MediaSplitBannerArtPrev.Visibility = Visibility.Visible;
                    MediaSplitBannerGlyph.Visibility = Visibility.Collapsed;
                }
                else
                {
                    MediaSplitBannerArtPrev.Source = null;
                    MediaSplitBannerArtPrev.Visibility = Visibility.Collapsed;
                    MediaSplitBannerGlyph.Visibility = Visibility.Visible;
                    MediaSplitBannerGlyph.Opacity = 1;
                }

                MediaSplitBannerArt.Source = artwork;
                MediaSplitBannerArt.Visibility = Visibility.Visible;
                _mediaBannerRenderedArtwork = artwork;
                _mediaBannerArtFadeActive = true;
                _mediaBannerArtOpacity.SnapTo(0);
                _mediaBannerArtOpacity.SetTarget(1);
                ApplyMediaBannerArtFadeVisuals();
            }
            else
            {
                _mediaBannerRenderedArtwork = artwork;
                MediaSplitBannerArt.Source = artwork;
                EndMediaBannerArtFade(hasArtwork: true);
            }
        }
        else
        {
            _mediaBannerRenderedArtwork = null;
            MediaSplitBannerArt.Source = null;
            EndMediaBannerArtFade(hasArtwork: false);
        }
    }

    private void ApplyMediaBannerArtFadeVisuals()
    {
        var op = Math.Clamp(_mediaBannerArtOpacity.Current, 0, 1);
        MediaSplitBannerArt.Opacity = op;
        if (MediaSplitBannerGlyph.Visibility == Visibility.Visible)
            MediaSplitBannerGlyph.Opacity = 1.0 - op;
    }

    private void EndMediaBannerArtFade(bool hasArtwork)
    {
        _mediaBannerArtFadeActive = false;
        _mediaBannerArtOpacity.SnapTo(1);
        MediaSplitBannerArtPrev.Visibility = Visibility.Collapsed;
        MediaSplitBannerArtPrev.Source = null;
        MediaSplitBannerArtPrev.Opacity = 0;

        if (hasArtwork)
        {
            MediaSplitBannerArt.Visibility = Visibility.Visible;
            MediaSplitBannerArt.Opacity = 1;
            MediaSplitBannerGlyph.Visibility = Visibility.Collapsed;
            MediaSplitBannerGlyph.Opacity = 1;
        }
        else
        {
            MediaSplitBannerArt.Visibility = Visibility.Collapsed;
            MediaSplitBannerArt.Opacity = 1;
            MediaSplitBannerGlyph.Visibility = Visibility.Visible;
            MediaSplitBannerGlyph.Opacity = 1;
        }
    }

    private void DismissMediaBannerIfActive()
    {
        if (!_mediaBannerActive) return;
        _mediaBannerActive = false;
        StopMediaBannerTimer();
    }

    private static double MeasureMediaBannerBubbleWidth(string text, double pixelsPerDip)
    {
        var textW = Math.Min(
            MediaBannerMaxTextWidth,
            MeasureText(text, MediaBannerFontSize, FontWeights.Medium, pixelsPerDip));
        // 左内边距 8 + 18px 封面/音符槽 + 6px 间距 + 歌名宽度 + 右内边距 11
        return Math.Clamp(Math.Ceiling(8 + 18 + 6 + textW + 11), MediaBannerMinWidth, MediaBannerMaxWidth);
    }

    private void StartMediaBannerTimer()
    {
        _mediaBannerTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(MediaBannerDurationMs) };
        _mediaBannerTimer.Stop();
        _mediaBannerTimer.Tick -= OnMediaBannerTimeout;
        _mediaBannerTimer.Tick += OnMediaBannerTimeout;
        _mediaBannerTimer.Start();
    }

    private void StopMediaBannerTimer() => _mediaBannerTimer?.Stop();

    private void OnMediaBannerTimeout(object? sender, EventArgs e)
    {
        StopMediaBannerTimer();
        if (_isClosed || !_mediaBannerActive) return;

        _mediaBannerActive = false;
        ApplyState(animate: true);
    }
}
