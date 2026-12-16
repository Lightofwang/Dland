using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace Shima;

/// <summary>
/// 音频输出一键切换（扬声器 ↔ AirPods）、独立右侧 Split 隐私指示气泡（摄像头 / 麦克风 / 位置），
/// 以及 USB 插拔消息转发与 Split 图标强调色辅助。
/// </summary>
public partial class IslandWindow
{
    private const int WmDeviceChange = 0x0219;

    // 独立右侧隐私指示气泡尺寸与图标布局（逻辑像素）
    private const double PrivacyDotSize = 9;
    private const double PrivacyIndicatorGap = 7;
    private const double PrivacyDotPitch = PrivacyDotSize + PrivacyIndicatorGap; // 16px
    private const double SplitPrivacyTwoWidth = 48;
    private const double SplitPrivacyThreeWidth = 64;

    // 隐私三点（摄像头绿 / 麦克风橙 / 位置蓝）平滑出现、消失与位移动画弹簧（与 _splitWidth 32↔48↔64 同频，注册至 _allSprings）
    private readonly SpringValue _privacyCamPresence = new(0, 320, 35.8);
    private readonly SpringValue _privacyMicPresence = new(0, 320, 35.8);
    private readonly SpringValue _privacyLocPresence = new(0, 320, 35.8);
    private readonly SpringValue _privacyCamOffsetX = new(0, 320, 35.8) { RestScale = 4.0 };
    private readonly SpringValue _privacyMicOffsetX = new(0, 320, 35.8) { RestScale = 4.0 };
    private readonly SpringValue _privacyLocOffsetX = new(0, 320, 35.8) { RestScale = 4.0 };
    private bool _privacyDotsDirty;
    private PrivacyStatus _lastNotifiedPrivacy;

    /// <summary>供单元测试检查隐私三点增减/位移插值动画是否正在运行。</summary>
    internal bool IsPrivacyDotAnimating =>
        !_privacyCamPresence.IsAtRest
        || !_privacyMicPresence.IsAtRest
        || !_privacyLocPresence.IsAtRest
        || !_privacyCamOffsetX.IsAtRest
        || !_privacyMicOffsetX.IsAtRest
        || !_privacyLocOffsetX.IsAtRest;

    private static readonly Brush SplitDefaultGlyphBrush = CreateFrozenBrush(0xF2, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightSplitDefaultGlyphBrush = CreateFrozenBrush(0xF5, 0x1D, 0x1D, 0x1F);
    private static readonly Brush AudioAirPodsAccentBrush = CreateFrozenBrush(0xFF, 0x60, 0xA5, 0xFA);
    private static readonly Brush LightAudioAirPodsAccentBrush = CreateFrozenBrush(0xFF, 0x00, 0x66, 0xCC);

    private AudioDeviceService? _audioDevice;
    private Action<AudioOutputState>? _audioOutputChangedHandler;
    private int _audioSwitching;

    private PrivacyIndicatorService? _privacyService;
    private Action<PrivacyStatus>? _privacyStatusChangedHandler;
    private PrivacyStatus _livePrivacyStatus;
    private PrivacyStatus? _privacyDemoOverride;

    /// <summary>
    /// 正在画的隐私指示快照。退场动画期间仍保留，待 Split 气泡缩完或交叉淡出后再清掉。
    /// </summary>
    private PrivacyStatus _displayedPrivacy;

    private Action<IntPtr, IntPtr>? _usbDeviceHandler;

    private static readonly TimeSpan PowerPeekRefreshInterval = TimeSpan.FromSeconds(5);
    private PowerProvider? _power;
    private Action? _powerStatusChangedHandler;
    private Action<int>? _powerDropMilestoneHandler;
    private Action<int>? _powerChargeThresholdHandler;
    private DispatcherTimer? _powerPeekTimer;

    private ClockProvider? _clockProvider;
    private Action<DateTime>? _clockTopOfHourHandler;

    private Color? _splitAccentCache;
    private Brush? _splitAccentBrushCache;

    private PrivacyStatus EffectivePrivacyStatus => _privacyDemoOverride ?? _livePrivacyStatus;

    // ================= 交互接线 =================

    private void WireAudioOutputInteraction()
    {
        foreach (var button in new[] { AudioOutputButton, RecentAudioOutputButton, EmptyAudioOutputButton })
        {
            WireAdaptiveTransportButtonHover(button);
            button.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                TriggerAudioOutputToggle();
            };
        }
    }

    // ================= 音频输出一键切换 =================

    /// <summary>由 App 注入音频设备服务，驱动展开卡输出一键切换按钮。</summary>
    public void BindAudioDevice(AudioDeviceService service)
    {
        UnbindAudioDevice();

        _audioDevice = service;

        _audioOutputChangedHandler = _ =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed || !ReferenceEquals(service, _audioDevice)) return;
                UpdateAudioOutputVisuals(service.CurrentOutput);
                SyncMusicVolume(_musicVolumeActive, rebind: true);
            });
        };

        service.OutputChanged += _audioOutputChangedHandler;
        UpdateAudioOutputVisuals(service.CurrentOutput);
        SyncMusicVolume(_musicVolumeActive, rebind: true);
    }

    private void UnbindAudioDevice()
    {
        if (_audioDevice is not null && _audioOutputChangedHandler is not null)
            _audioDevice.OutputChanged -= _audioOutputChangedHandler;

        _audioOutputChangedHandler = null;
        _audioDevice = null;
        SyncMusicVolume(_musicVolumeActive, rebind: true);
    }

    private void UpdateAudioOutputVisuals(AudioOutputState state)
    {
        var light = _lightSurface.Current > 0.5;
        // 耳机图标始终用于切换设备，当前耳机正在输出时高亮；喇叭仅用于静音。
        AudioOutputGlyph.Text = RecentAudioOutputGlyph.Text = EmptyAudioOutputGlyph.Text = "\uE7F6";
        AudioOutputGlyph.Foreground = RecentAudioOutputGlyph.Foreground = EmptyAudioOutputGlyph.Foreground = state.IsAirPodsActive
            ? (light ? LightAudioAirPodsAccentBrush : AudioAirPodsAccentBrush)
            : (light ? LightSplitDefaultGlyphBrush : SplitDefaultGlyphBrush);

        AudioOutputButton.ToolTip = RecentAudioOutputButton.ToolTip = EmptyAudioOutputButton.ToolTip =
            Loc.Island.AudioOutputTooltip(state.CurrentName, state.TargetName, state.CanSwitch);

        UpdateTransportAndAudioOutputVisibility();
    }

    private void UpdateTransportAndAudioOutputVisibility()
    {
        var hasTransport = IsLiveMediaActivity || _activity?.HasTransportControls == true;
        var canSwitchAudio = _audioDevice?.CurrentOutput.CanSwitch == true;

        var transportVis = hasTransport ? Visibility.Visible : Visibility.Collapsed;
        PrevButton.Visibility = transportVis;
        PlayButton.Visibility = transportVis;
        NextButton.Visibility = transportVis;

        TransportPanel.Visibility = transportVis;
        AudioOutputDivider.Visibility = MusicVolume.Visibility = IsLiveMediaActivity
            ? Visibility.Visible : Visibility.Collapsed;
        AudioOutputButton.Visibility = IsLiveMediaActivity && canSwitchAudio
            ? Visibility.Visible : Visibility.Collapsed;
        RecentAudioOutputButton.Visibility = EmptyAudioOutputButton.Visibility = canSwitchAudio
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>STA 测试辅助：模拟点击音频输出一键切换按钮。</summary>
    internal void ClickAudioOutputButtonForTest() => TriggerAudioOutputToggle();

    internal bool IsAudioSwitchingForTest => Volatile.Read(ref _audioSwitching) != 0;

    // 仅在此单一 UI 点击边界使用 async void，通过完整 try/catch + Diag.Log 兜底未处理异常并在 finally 复位防重入锁
    private async void TriggerAudioOutputToggle()
    {
        var service = _audioDevice;
        if (service is null || !service.CurrentOutput.CanSwitch) return;
        if (Interlocked.Exchange(ref _audioSwitching, 1) != 0) return;

        bool switched = false;
        try
        {
            switched = (await service.TryToggleOutputAsync()).Success;
        }
        catch (Exception ex)
        {
            Diag.Log($"[AudioDevice] 切换输出设备失败: {ex.GetType().Name} (0x{ex.HResult:X8})");
        }
        finally
        {
            Interlocked.Exchange(ref _audioSwitching, 0);
            if (!_isClosed)
            {
                // 正常 WPF UI 上下文下 await 已回到 Dispatcher；若从无 SynchronizationContext 的测试线程触发，显式切回 UI 线程刷新
                if (Dispatcher.CheckAccess())
                {
                    FinishSwitch();
                }
                else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    _ = Dispatcher.BeginInvoke(FinishSwitch);
                }
            }
        }

        void FinishSwitch()
        {
            if (_isClosed || !ReferenceEquals(_audioDevice, service)) return;
            UpdateAudioOutputVisuals(service.CurrentOutput);
            if (switched) return;
            TryEnqueueMilestoneBanner(new SideBannerItem(
                Kind: SideBannerKind.AudioSwitchFailed,
                OwnerProviderId: string.Empty,
                Text: Loc.IsZh ? "音频输出切换失败，请检查系统声音设置" : "Audio switch failed. Check sound settings.",
                Glyph: "\uE7BA",
                UseDot: false,
                DarkAccent: Color.FromRgb(255, 159, 10),
                LightAccent: Color.FromRgb(178, 80, 0),
                DwellMs: 3200,
                ReplaceActiveSameKind: true));
        }
    }

    // ================= 独立右侧 Split 隐私指示气泡 =================

    /// <summary>由 App 注入隐私指示器服务（摄像头 / 麦克风 / 位置）。</summary>
    public void BindPrivacyIndicator(PrivacyIndicatorService service)
    {
        UnbindPrivacyIndicator();

        _privacyService = service;

        _privacyStatusChangedHandler = status =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed) return;
                _livePrivacyStatus = status;
                OnPrivacyStatusUpdated();
            });
        };

        service.StatusChanged += _privacyStatusChangedHandler;
        _livePrivacyStatus = service.CurrentStatus;
        OnPrivacyStatusUpdated();
    }

    private void UnbindPrivacyIndicator()
    {
        if (_privacyService is not null && _privacyStatusChangedHandler is not null)
            _privacyService.StatusChanged -= _privacyStatusChangedHandler;

        _privacyStatusChangedHandler = null;
        _privacyService = null;
    }

    /// <summary>设置或清除演示覆盖状态（用于 SHIMA_PRIVACY_DEMO 确定性验证）。</summary>
    public void SetPrivacyDemoOverride(PrivacyStatus? status)
    {
        _privacyDemoOverride = status;
        OnPrivacyStatusUpdated();
    }

    private void OnPrivacyStatusUpdated()
    {
        if (_isClosed) return;

        var effective = EffectivePrivacyStatus;
        if (effective == _lastNotifiedPrivacy)
            return;

        _lastNotifiedPrivacy = effective;

        if (effective.AnyActive)
        {
            var animateDots = _displayedPrivacy.AnyActive
                && _split.Current > 0.1
                && _privacyGlyphOpacity.Current > 0.1;
            _displayedPrivacy = effective;
            UpdatePrivacyVisualContent(_displayedPrivacy, animateDots);
        }

        ApplyState(animate: true);
    }

    private double ResolveSplitBubbleWidth(
        bool wantTransient,
        bool wantPrivacy,
        bool wantMilestoneBanner,
        bool wantMediaBanner,
        bool wantAgyBanner,
        bool wantAgySpinner,
        PrivacyStatus privacy)
    {
        if (wantTransient) return SplitDotSize;

        if (wantPrivacy)
        {
            return privacy.ActiveCount switch
            {
                <= 1 => SplitDotSize,
                2 => SplitPrivacyTwoWidth,
                _ => SplitPrivacyThreeWidth,
            };
        }

        if (wantMilestoneBanner) return Math.Max(SplitDotSize, _milestoneBannerBubbleWidth);

        if (wantMediaBanner) return Math.Max(SplitDotSize, _mediaBannerBubbleWidth);

        if (wantAgyBanner) return Math.Max(SplitDotSize, _agyBannerBubbleWidth);

        if (wantAgySpinner && _agyContextAlertActive) return Math.Max(SplitDotSize, _agyContextAlertBubbleWidth);

        return SplitDotSize;
    }

    private void UpdatePrivacyVisualContent(PrivacyStatus status, bool animate = false)
    {
        var count = status.ActiveCount;
        var slot = 0;

        double NextSlotX(bool active)
        {
            if (!active || count <= 0) return 0.0;
            var x = (slot - ((count - 1) / 2.0)) * PrivacyDotPitch;
            slot++;
            return x;
        }

        var camTargetX = NextSlotX(status.CameraActive);
        var micTargetX = NextSlotX(status.MicrophoneActive);
        var locTargetX = NextSlotX(status.LocationActive);

        UpdateSinglePrivacyDot(status.CameraActive, camTargetX, _privacyCamPresence, _privacyCamOffsetX, animate);
        UpdateSinglePrivacyDot(status.MicrophoneActive, micTargetX, _privacyMicPresence, _privacyMicOffsetX, animate);
        UpdateSinglePrivacyDot(status.LocationActive, locTargetX, _privacyLocPresence, _privacyLocOffsetX, animate);

        ApplyPrivacyDotVisuals(Math.Max(SplitDotSize, _splitWidth.Current));
    }

    private static void UpdateSinglePrivacyDot(
        bool active,
        double targetX,
        SpringValue presence,
        SpringValue offsetX,
        bool animate)
    {
        if (!animate)
        {
            presence.SnapTo(active ? 1.0 : 0.0);
            offsetX.SnapTo(active ? targetX : 0.0);
            return;
        }

        if (active)
        {
            // 新加入的传感器点从内侧柔和展开并伴随缩放+透明度淡入；已存在的点从原位置平滑滑动到新槽位
            if (presence.Current <= 0.01 && presence.Target <= 0.5)
            {
                offsetX.SnapTo(targetX * 0.45);
                offsetX.SetTarget(targetX);
                presence.SnapTo(0.0);
                presence.SetTarget(1.0);
            }
            else
            {
                offsetX.SetTarget(targetX);
                presence.SetTarget(1.0);
            }
        }
        else
        {
            if (presence.Current > 0.01 || presence.Target > 0.5)
            {
                offsetX.SetTarget(offsetX.Current * 0.45);
                presence.SetTarget(0.0);
            }
            else
            {
                presence.SnapTo(0.0);
                offsetX.SnapTo(0.0);
            }
        }
    }

    private void ApplyPrivacyDotVisuals(double liveBubbleWidth)
    {
        // 将每帧点位移钳在实时气泡边界内侧，确保 3→1 收缩中途退场点绝不探出胶囊边缘
        var maxSafeX = Math.Max(0.0, ((liveBubbleWidth - PrivacyDotSize) / 2.0) - 3.0);

        ApplySinglePrivacyDotVisual(PrivacyCamDot, PrivacyCamScale, PrivacyCamShift, _privacyCamPresence, _privacyCamOffsetX, maxSafeX);
        ApplySinglePrivacyDotVisual(PrivacyMicDot, PrivacyMicScale, PrivacyMicShift, _privacyMicPresence, _privacyMicOffsetX, maxSafeX);
        ApplySinglePrivacyDotVisual(PrivacyLocDot, PrivacyLocScale, PrivacyLocShift, _privacyLocPresence, _privacyLocOffsetX, maxSafeX);

        _privacyDotsDirty = IsPrivacyDotAnimating;
    }

    private static void ApplySinglePrivacyDotVisual(
        System.Windows.Shapes.Ellipse dot,
        ScaleTransform scale,
        TranslateTransform shift,
        SpringValue presence,
        SpringValue offsetX,
        double maxSafeX)
    {
        var p = Math.Clamp(presence.Current, 0.0, 1.0);
        if (p > 0.004 || !presence.IsAtRest)
        {
            if (dot.Visibility != Visibility.Visible)
                dot.Visibility = Visibility.Visible;

            dot.Opacity = p;
            var s = 0.25 + (0.75 * p);
            scale.ScaleX = s;
            scale.ScaleY = s;
            shift.X = Math.Clamp(offsetX.Current, -maxSafeX, maxSafeX);
        }
        else
        {
            if (dot.Opacity != 0.0)
                dot.Opacity = 0.0;
            scale.ScaleX = 0.0;
            scale.ScaleY = 0.0;
            shift.X = 0.0;
            if (dot.Visibility != Visibility.Collapsed)
                dot.Visibility = Visibility.Collapsed;
        }
    }

    private static (double Width, double Height) ResolvePrivacyPanelSize() => (SplitPrivacyThreeWidth, SplitDotSize);

    // ================= USB 插拔消息绑定 =================

    /// <summary>由 App 注入 USB 设备 Provider，接收窗口 WM_DEVICECHANGE 消息。</summary>
    public void BindUsbDevice(UsbDeviceProvider usb)
    {
        _usbDeviceHandler = usb.HandleDeviceChange;
    }

    private void UnbindUsbDevice()
    {
        _usbDeviceHandler = null;
    }

    // ================= Split 瞬时事件圆强调色 =================

    private Brush ResolveSplitAccentBrush(Color? accent, Brush fallback)
    {
        if (accent is not { } color) return fallback;

        if (_splitAccentCache != color || _splitAccentBrushCache is null)
        {
            _splitAccentCache = color;
            _splitAccentBrushCache = CreateFrozenBrush(color.A, color.R, color.G, color.B);
        }

        return _splitAccentBrushCache;
    }

    private void UpdateTransientVisualContent(IslandActivity transient)
    {
        var fallback = _lightSurface.Current > 0.5 ? LightSplitDefaultGlyphBrush : SplitDefaultGlyphBrush;
        SplitGlyph.Text = transient.Glyph;
        SplitGlyph.Foreground = ResolveSplitAccentBrush(transient.AccentColor, fallback);
    }

    // ================= 时钟整点里程碑绑定 =================

    /// <summary>由 App 注入时钟 Provider，订阅整点报时事件驱动右侧轻提示横幅。</summary>
    public void BindClock(ClockProvider provider)
    {
        UnbindClock();

        _clockProvider = provider;
        _clockTopOfHourHandler = hour =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() => OnClockTopOfHour(hour));
        };
        provider.TopOfHourReached += _clockTopOfHourHandler;
    }

    private void UnbindClock()
    {
        if (_clockProvider is not null && _clockTopOfHourHandler is not null)
            _clockProvider.TopOfHourReached -= _clockTopOfHourHandler;

        _clockTopOfHourHandler = null;
        _clockProvider = null;
    }

    // ================= 电量锁定视图实时刷新与里程碑 =================

    /// <summary>由 App 注入电源 Provider，在锁定/查看电量视图期间实时刷新读数并订阅里程碑事件。</summary>
    public void BindPower(PowerProvider provider)
    {
        UnbindPower();

        _power = provider;
        _powerStatusChangedHandler = () =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(RefreshPinnedPowerPeek);
        };
        _powerDropMilestoneHandler = pct =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() => OnBatteryDropMilestone(pct));
        };
        _powerChargeThresholdHandler = pct =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() => OnBatteryChargeThreshold(pct));
        };
        provider.StatusChanged += _powerStatusChangedHandler;
        provider.BatteryDropMilestone += _powerDropMilestoneHandler;
        provider.ChargeThresholdReached += _powerChargeThresholdHandler;
        SyncPowerPeekTimer();
    }

    private void UnbindPower()
    {
        _powerPeekTimer?.Stop();
        if (_power is not null)
        {
            if (_powerStatusChangedHandler is not null)
                _power.StatusChanged -= _powerStatusChangedHandler;
            if (_powerDropMilestoneHandler is not null)
                _power.BatteryDropMilestone -= _powerDropMilestoneHandler;
            if (_powerChargeThresholdHandler is not null)
                _power.ChargeThresholdReached -= _powerChargeThresholdHandler;
        }
        _powerStatusChangedHandler = null;
        _powerDropMilestoneHandler = null;
        _powerChargeThresholdHandler = null;
        _power = null;
    }

    private void SyncPowerPeekTimer()
    {
        var active = !_isClosed
            && _power is not null
            && string.Equals(_peeking, _power.Id, StringComparison.Ordinal);

        if (active)
        {
            if (_powerPeekTimer is null)
            {
                _powerPeekTimer = new DispatcherTimer { Interval = PowerPeekRefreshInterval };
                _powerPeekTimer.Tick += (_, _) => RefreshPinnedPowerPeek();
            }
            _powerPeekTimer.Start();
        }
        else
        {
            _powerPeekTimer?.Stop();
        }
    }

    internal void RefreshPinnedPowerPeek()
    {
        if (_isClosed || _power is null || _scheduler is null) return;
        if (!string.Equals(_peeking, _power.Id, StringComparison.Ordinal)) return;

        var peek = _power.BuildPeek();
        if (peek is null)
        {
            if (string.Equals(_lockedView, _power.Id, StringComparison.Ordinal))
            {
                _lockedView = null;
                SetPeek(null);
            }
            return;
        }

        if ((_scheduler.Peek() ?? _activity) is { } current
            && string.Equals(current.ProviderId, _power.Id, StringComparison.Ordinal)
            && current.Id == peek.Id
            && current.Title == peek.Title
            && current.Subtitle == peek.Subtitle
            && current.Glyph == peek.Glyph
            && current.AccentColor == peek.AccentColor
            && Nullable.Equals(current.Progress, peek.Progress))
        {
            return;
        }

        _scheduler.Pin(_power.Id, peek);
    }

    // ================= 清理 =================

    private void DisposeAudioAndUsbHooks()
    {
        UnbindPrivacyIndicator();
        UnbindAudioDevice();
        UnbindUsbDevice();
        UnbindPower();
        UnbindClock();
    }
}
