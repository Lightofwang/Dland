using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using IslandX.Core;
using IslandX.Providers;

namespace IslandX;

/// <summary>
/// 电量展开卡内的 Windows 节能模式 / 节电模式纯图标开关（位于音频输出按钮旁）。
///
/// 视觉语义：
/// - 关闭态：极简圆形半透明图标钮 + 淡描边（与 34×34 传输/音频输出按钮同系）；
/// - 开启态：柔和翠绿微光填充 `#3034C759` + 描边 `#8834C759` + `#FF34C759` 叶片图标（浅色岛体自适应加深）；
/// - 受限态（桌面端无电池或系统受限）：低对比置灰并透出准确原因提示，绝不假装可切。
/// </summary>
public partial class IslandWindow
{
    private static readonly Brush PowerSaverOffBg = CreateFrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Brush PowerSaverOffHoverBg = CreateFrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
    private static readonly Brush PowerSaverOffBorder = CreateFrozenBrush(0x1F, 0xFF, 0xFF, 0xFF);
    private static readonly Brush PowerSaverOffGlyph = CreateFrozenBrush(0xD9, 0xFF, 0xFF, 0xFF);

    private static readonly Brush PowerSaverOnBg = CreateFrozenBrush(0x30, 0x34, 0xC7, 0x59);
    private static readonly Brush PowerSaverOnHoverBg = CreateFrozenBrush(0x45, 0x34, 0xC7, 0x59);
    private static readonly Brush PowerSaverOnBorder = CreateFrozenBrush(0x88, 0x34, 0xC7, 0x59);
    private static readonly Brush PowerSaverOnGlyph = CreateFrozenBrush(0xFF, 0x34, 0xC7, 0x59);

    private static readonly Brush PowerSaverDisabledBg = CreateFrozenBrush(0x0C, 0xFF, 0xFF, 0xFF);
    private static readonly Brush PowerSaverDisabledBorder = CreateFrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Brush PowerSaverDisabledFg = CreateFrozenBrush(0x59, 0xFF, 0xFF, 0xFF);

    private static readonly Brush LightPowerSaverOffBg = CreateFrozenBrush(0x0E, 0x00, 0x00, 0x00);
    private static readonly Brush LightPowerSaverOffHoverBg = CreateFrozenBrush(0x1C, 0x00, 0x00, 0x00);
    private static readonly Brush LightPowerSaverOffBorder = CreateFrozenBrush(0x1A, 0x00, 0x00, 0x00);
    private static readonly Brush LightPowerSaverOffGlyph = CreateFrozenBrush(0xCC, 0x1D, 0x1D, 0x1F);

    private static readonly Brush LightPowerSaverOnBg = CreateFrozenBrush(0x24, 0x24, 0x8A, 0x3D);
    private static readonly Brush LightPowerSaverOnHoverBg = CreateFrozenBrush(0x36, 0x24, 0x8A, 0x3D);
    private static readonly Brush LightPowerSaverOnBorder = CreateFrozenBrush(0x70, 0x24, 0x8A, 0x3D);
    private static readonly Brush LightPowerSaverOnGlyph = CreateFrozenBrush(0xFF, 0x1E, 0x7A, 0x34);

    private static readonly Brush LightPowerSaverDisabledBg = CreateFrozenBrush(0x08, 0x00, 0x00, 0x00);
    private static readonly Brush LightPowerSaverDisabledBorder = CreateFrozenBrush(0x12, 0x00, 0x00, 0x00);
    private static readonly Brush LightPowerSaverDisabledFg = CreateFrozenBrush(0x66, 0x1D, 0x1D, 0x1F);

    private static readonly Brush PowerSaverManualBg = CreateFrozenBrush(0x30, 0xF5, 0xB8, 0x2E);
    private static readonly Brush PowerSaverManualHoverBg = CreateFrozenBrush(0x45, 0xF5, 0xB8, 0x2E);
    private static readonly Brush PowerSaverManualBorder = CreateFrozenBrush(0x99, 0xF5, 0xB8, 0x2E);
    private static readonly Brush PowerSaverManualGlyph = CreateFrozenBrush(0xFF, 0xF5, 0xB8, 0x2E);

    private static readonly Brush LightPowerSaverManualBg = CreateFrozenBrush(0x24, 0xB4, 0x53, 0x09);
    private static readonly Brush LightPowerSaverManualHoverBg = CreateFrozenBrush(0x36, 0xB4, 0x53, 0x09);
    private static readonly Brush LightPowerSaverManualBorder = CreateFrozenBrush(0x80, 0xB4, 0x53, 0x09);
    private static readonly Brush LightPowerSaverManualGlyph = CreateFrozenBrush(0xFF, 0xB4, 0x53, 0x09);

    private static readonly Color DefaultProgressFillColor = Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF);
    private static readonly Color LightProgressFillColor = Color.FromArgb(0xE6, 0x1D, 0x1D, 0x1F);
    private static readonly Brush DefaultProgressFillBrush = CreateFrozenBrush(0xE0, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightProgressFillBrush = CreateFrozenBrush(0xE6, 0x1D, 0x1D, 0x1F);
    private static readonly Brush PowerSaverAmberBrush = CreateFrozenBrush(0xFF, 0xF5, 0xB8, 0x2E);
    private static readonly Color DefaultArtworkFallbackColor = Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF);
    private static readonly Color LightArtworkFallbackColor = Color.FromArgb(0x59, 0x1D, 0x1D, 0x1F);
    private static readonly Brush DefaultArtworkFallbackBrush = CreateFrozenBrush(0x59, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightArtworkFallbackBrush = CreateFrozenBrush(0x59, 0x1D, 0x1D, 0x1F);

    internal static Color LerpTransitionColor(Color from, Color to, double t)
    {
        var c = double.IsFinite(t) ? Math.Clamp(t, 0.0, 1.0) : 0.0;
        static byte LerpByte(byte a, byte b, double k) => (byte)Math.Clamp((int)Math.Round(a + ((b - a) * k)), 0, 255);
        return Color.FromArgb(
            LerpByte(from.A, to.A, c),
            LerpByte(from.R, to.R, c),
            LerpByte(from.G, to.G, c),
            LerpByte(from.B, to.B, c));
    }

    private static Brush ResolveProgressFillBrushForTransition(double t)
    {
        if (t <= 0.001) return DefaultProgressFillBrush;
        if (t >= 0.999) return LightProgressFillBrush;
        return LerpFrozenBrush(DefaultProgressFillColor, LightProgressFillColor, t);
    }

    private static Brush ResolveArtworkFallbackBrushForTransition(double t)
    {
        if (t <= 0.001) return DefaultArtworkFallbackBrush;
        if (t >= 0.999) return LightArtworkFallbackBrush;
        return LerpFrozenBrush(DefaultArtworkFallbackColor, LightArtworkFallbackColor, t);
    }

    private static readonly Brush DarkAirPodsLinkHoverBg = CreateFrozenBrush(0x1A, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightAirPodsLinkHoverBg = CreateFrozenBrush(0x14, 0x00, 0x00, 0x00);
    private static readonly Brush DarkAirPodsLinkFg = CreateFrozenBrush(0xCC, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightAirPodsLinkFg = CreateFrozenBrush(0xCC, 0x1D, 0x1D, 0x1F);
    private static readonly Brush DarkAirPodsChevronFg = CreateFrozenBrush(0x88, 0xFF, 0xFF, 0xFF);
    private static readonly Brush LightAirPodsChevronFg = CreateFrozenBrush(0x88, 0x1D, 0x1D, 0x1F);
    private bool _batteryAirPodsLinkHovering;
    private bool _batteryAirPodsLinkPressed;

    private PowerProvider? _powerSaverProvider;
    private Action<PowerSaverState>? _powerSaverChangedHandler;
    private Action<bool>? _powerSaverManualRestoreHandler;
    private Action<UiLanguage>? _powerSaverLanguageHandler;
    private bool _powerSaverWired;
    private bool _powerSaverHovering;
    private bool _powerSaverPressed;
    private int _powerSaverToggling;
    private string? _powerSaverFailureFlash;

    /// <summary>由 App 注入电源 Provider（或与 BindPower 成对调用），驱动电量卡内节电模式开关。</summary>
    public void BindPowerSaver(PowerProvider provider)
    {
        UnbindPowerSaver();
        EnsurePowerSaverWired();

        _powerSaverProvider = provider;
        _powerSaverChangedHandler = _ =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed) return;
                _powerSaverFailureFlash = null;
                UpdatePowerSaverVisuals();
            });
        };
        _powerSaverManualRestoreHandler = _ =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed) return;
                _powerSaverFailureFlash = null;
                RefreshPinnedPowerPeek();
                UpdatePowerSaverVisuals();
            });
        };
        _powerSaverLanguageHandler = _ =>
        {
            if (_isClosed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosed) return;
                UpdatePowerSaverVisuals();
            });
        };

        provider.EnergySaverChanged += _powerSaverChangedHandler;
        provider.ManualRestorePendingChanged += _powerSaverManualRestoreHandler;
        Loc.Changed += _powerSaverLanguageHandler;

        UpdatePowerSaverVisuals();
    }

    private void UnbindPowerSaver()
    {
        if (_powerSaverProvider is not null)
        {
            if (_powerSaverChangedHandler is not null)
                _powerSaverProvider.EnergySaverChanged -= _powerSaverChangedHandler;
            if (_powerSaverManualRestoreHandler is not null)
                _powerSaverProvider.ManualRestorePendingChanged -= _powerSaverManualRestoreHandler;
        }

        if (_powerSaverLanguageHandler is not null)
        {
            Loc.Changed -= _powerSaverLanguageHandler;
        }

        _powerSaverChangedHandler = null;
        _powerSaverManualRestoreHandler = null;
        _powerSaverLanguageHandler = null;
        _powerSaverProvider = null;
    }

    private void EnsurePowerSaverWired()
    {
        if (_powerSaverWired) return;
        _powerSaverWired = true;

        PowerSaverButton.MouseEnter += (_, _) =>
        {
            _powerSaverHovering = true;
            UpdatePowerSaverVisuals();
        };
        PowerSaverButton.MouseLeave += (_, _) =>
        {
            _powerSaverHovering = false;
            _powerSaverPressed = false;
            UpdatePowerSaverVisuals();
        };
        PowerSaverButton.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _powerSaverPressed = true;
            UpdatePowerSaverVisuals();
        };
        PowerSaverButton.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var wasPressed = _powerSaverPressed;
            _powerSaverPressed = false;
            UpdatePowerSaverVisuals();
            if (wasPressed) TriggerPowerSaverToggle();
        };

        TransportPanel.IsVisibleChanged += (_, _) => UpdatePowerSaverButtonMargin();

        BatteryAirPodsLink.MouseEnter += (_, _) =>
        {
            _batteryAirPodsLinkHovering = true;
            ApplyBatteryAirPodsLinkStyle();
        };
        BatteryAirPodsLink.MouseLeave += (_, _) =>
        {
            _batteryAirPodsLinkHovering = false;
            _batteryAirPodsLinkPressed = false;
            ApplyBatteryAirPodsLinkStyle();
        };
        BatteryAirPodsLink.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _batteryAirPodsLinkPressed = true;
            ApplyBatteryAirPodsLinkStyle();
        };
        BatteryAirPodsLink.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var wasPressed = _batteryAirPodsLinkPressed;
            _batteryAirPodsLinkPressed = false;
            ApplyBatteryAirPodsLinkStyle();
            if (wasPressed) OpenAirPodsDetailsFromBatteryCard();
        };
    }

    internal bool IsBatteryAirPodsLinkVisible => BatteryAirPodsLink.Visibility == Visibility.Visible;

    internal bool ClickBatteryAirPodsLinkForTest() => OpenAirPodsDetailsFromBatteryCard();

    private bool OpenAirPodsDetailsFromBatteryCard()
    {
        if (_isClosed) return false;
        var status = ResolveCurrentAirPodsStatus();
        if (status is null) return false;

        ShowAirPodsCard(status);
        return true;
    }

    private void ApplyBatteryAirPodsLinkStyle()
    {
        var light = _lightSurface.Current > 0.5;
        var linkFg = light ? LightAirPodsLinkFg : DarkAirPodsLinkFg;
        BatteryAirPodsLink.Background = _batteryAirPodsLinkHovering
            ? (light ? LightAirPodsLinkHoverBg : DarkAirPodsLinkHoverBg)
            : Brushes.Transparent;
        BatteryAirPodsIcon.Fill = linkFg;
        BatteryAirPodsLinkText.Foreground = linkFg;
        BatteryAirPodsLinkMarquee.Foreground = linkFg;
        BatteryAirPodsChevron.Foreground = light ? LightAirPodsChevronFg : DarkAirPodsChevronFg;
        BatteryAirPodsLink.Opacity = _batteryAirPodsLinkPressed ? 0.78 : 1.0;
    }

    private void ApplyBatteryAirPodsModelIcon(string? modelName)
    {
        var geos = Core.AirPodsModelIcons.ResolveGeometries(modelName);
        BatteryAirPodsIcon.Data = geos.Mini;
        BatteryAirPodsIcon.Visibility = Visibility.Visible;
    }

    private void UpdateBatteryAirPodsLink(Contracts.IslandActivity? activity)
    {
        if (activity is null || !string.Equals(activity.ProviderId, "power", StringComparison.Ordinal))
        {
            ResetExpandedSubtitleNormal(activity?.Subtitle ?? "");
            return;
        }

        var apStatus = ResolveCurrentAirPodsStatus();
        var subtitle = activity.Subtitle ?? "";

        if (apStatus is null)
        {
            ResetExpandedSubtitleNormal(subtitle);
            return;
        }

        // 纯 AirPods 电量视图（桌面端无电池）
        if (string.Equals(activity.Id, "power:peek:airpods", StringComparison.Ordinal))
        {
            ExpandedSubtitle.Text = "";
            ExpandedSubtitle.Visibility = Visibility.Collapsed;
            ExpandedSubtitleMarquee.Text = "";
            ExpandedSubtitleMarquee.Visibility = Visibility.Collapsed;
            ExpandedSubtitleMarquee.Pause();
            System.Windows.Controls.Grid.SetColumn(BatteryAirPodsLink, 0);
            System.Windows.Controls.Grid.SetColumnSpan(BatteryAirPodsLink, 2);
            BatteryAirPodsLink.Margin = new Thickness(-5, -1, 0, -1);
            var linkText = string.IsNullOrWhiteSpace(subtitle) ? apStatus.DeviceName : subtitle;
            BatteryAirPodsLinkText.Text = linkText;
            if (!string.Equals(BatteryAirPodsLinkMarquee.Text, linkText, StringComparison.Ordinal))
                BatteryAirPodsLinkMarquee.Text = linkText;
            BatteryAirPodsLink.ToolTip = Loc.Island.TapForAirPodsDetails;
            ApplyBatteryAirPodsModelIcon(apStatus.ModelName);
            BatteryAirPodsLink.Visibility = Visibility.Visible;
            ApplyBatteryAirPodsLinkStyle();
            return;
        }

        // 笔记本电池 + 耳机合并副标题：拆出 " · <DeviceName>: ..." 作为可点击直达 3 列 AirPods 详情的交互段
        var marker = $" · {apStatus.DeviceName}";
        var idx = subtitle.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            idx = subtitle.IndexOf(" · AirPods", StringComparison.OrdinalIgnoreCase);
        if (idx < 0 && !string.IsNullOrWhiteSpace(apStatus.DeviceName))
            idx = subtitle.IndexOf(apStatus.DeviceName, StringComparison.OrdinalIgnoreCase);

        if (idx >= 0)
        {
            var hasSeparator = idx + 3 <= subtitle.Length && subtitle.AsSpan(idx, 3).SequenceEqual(" · ");
            var prefix = hasSeparator ? subtitle[..(idx + 3)] : subtitle[..idx];
            var segment = hasSeparator ? subtitle[(idx + 3)..] : subtitle[idx..];

            ExpandedSubtitle.Text = prefix;
            ExpandedSubtitle.Visibility = Visibility.Collapsed;
            if (!string.Equals(ExpandedSubtitleMarquee.Text, prefix, StringComparison.Ordinal))
                ExpandedSubtitleMarquee.Text = prefix;
            ExpandedSubtitleMarquee.Visibility = string.IsNullOrEmpty(prefix) ? Visibility.Collapsed : Visibility.Visible;
            if (string.IsNullOrEmpty(prefix)) ExpandedSubtitleMarquee.Pause();
            System.Windows.Controls.Grid.SetColumn(ExpandedSubtitleMarquee, 0);
            System.Windows.Controls.Grid.SetColumnSpan(ExpandedSubtitleMarquee, 1);

            System.Windows.Controls.Grid.SetColumn(BatteryAirPodsLink, string.IsNullOrEmpty(prefix) ? 0 : 1);
            System.Windows.Controls.Grid.SetColumnSpan(BatteryAirPodsLink, string.IsNullOrEmpty(prefix) ? 2 : 1);
            BatteryAirPodsLink.Margin = string.IsNullOrEmpty(prefix)
                ? new Thickness(-5, -1, 0, -1)
                : new Thickness(0, -1, 0, -1);
            BatteryAirPodsLinkText.Text = segment;
            if (!string.Equals(BatteryAirPodsLinkMarquee.Text, segment, StringComparison.Ordinal))
                BatteryAirPodsLinkMarquee.Text = segment;
            BatteryAirPodsLink.ToolTip = Loc.Island.TapForAirPodsDetails;
            ApplyBatteryAirPodsModelIcon(apStatus.ModelName);
            BatteryAirPodsLink.Visibility = Visibility.Visible;
            ApplyBatteryAirPodsLinkStyle();
            return;
        }

        ResetExpandedSubtitleNormal(subtitle);
    }

    private void ResetExpandedSubtitleNormal(string subtitle)
    {
        ExpandedSubtitle.Text = subtitle;
        ExpandedSubtitle.Visibility = Visibility.Collapsed;

        if (!string.Equals(ExpandedSubtitleMarquee.Text, subtitle, StringComparison.Ordinal))
            ExpandedSubtitleMarquee.Text = subtitle;
        ExpandedSubtitleMarquee.Visibility = string.IsNullOrEmpty(subtitle) ? Visibility.Collapsed : Visibility.Visible;
        if (string.IsNullOrEmpty(subtitle)) ExpandedSubtitleMarquee.Pause();
        System.Windows.Controls.Grid.SetColumn(ExpandedSubtitleMarquee, 0);
        System.Windows.Controls.Grid.SetColumnSpan(ExpandedSubtitleMarquee, 2);

        BatteryAirPodsIcon.Visibility = Visibility.Collapsed;
        BatteryAirPodsLink.Visibility = Visibility.Collapsed;
        BatteryAirPodsLinkMarquee.Pause();
        _batteryAirPodsLinkHovering = false;
        _batteryAirPodsLinkPressed = false;
    }

    private bool IsPowerActivityWithBattery()
    {
        if (_activity is null || !string.Equals(_activity.ProviderId, "power", StringComparison.Ordinal))
            return false;

        // 纯 AirPods 电量视图（桌面端无内置电池）不显示 Windows 节电开关
        if (string.Equals(_activity.Id, "power:peek:airpods", StringComparison.Ordinal))
            return false;

        if (_powerSaverProvider?.ManualRestorePending == true)
            return true;

        if (_powerSaverProvider?.EnergySaverState is { } state)
            return state.HasBattery;

        return _powerSaverProvider is not null;
    }

    private void UpdatePowerSaverButtonMargin()
    {
        var hasLeftSibling = TransportPanel.Visibility == Visibility.Visible;
        PowerSaverButton.Margin = hasLeftSibling
            ? new Thickness(8, 12, 0, 0)
            : new Thickness(0, 12, 0, 0);
    }

    private void UpdatePowerSaverVisuals()
    {
        var showButton = IsPowerActivityWithBattery();
        PowerSaverButton.Visibility = showButton ? Visibility.Visible : Visibility.Collapsed;
        UpdatePowerSaverButtonMargin();

        var light = _lightSurface.Current > 0.5;
        var isPowerCard = _activity is not null
            && string.Equals(_activity.ProviderId, "power", StringComparison.Ordinal);

        var state = _powerSaverProvider?.EnergySaverState;
        var manualRestorePending = _powerSaverProvider?.ManualRestorePending == true
            || (state?.ManualRestorePending ?? false);
        var isOn = state?.IsActive ?? (_activity?.AccentColor is not null && isPowerCard);
        var canToggle = state?.CanToggle ?? false;
        var isBusy = Volatile.Read(ref _powerSaverToggling) != 0;

        // 同步点亮或恢复进度条与左侧电池图标色调（保留 Windows 节能模式琥珀色或活动指定强调色，绝不污染其他展开卡）。
        // 非节电高亮态按 _lightSurface.Current 连续插值，避免明暗渐变中点发生颜色突变。
        if (isPowerCard && (isOn || manualRestorePending))
        {
            var barAccent = _activity?.AccentColor is { } accent
                ? (accent == Color.FromRgb(0xF5, 0xB8, 0x2E)
                    ? PowerSaverAmberBrush
                    : CreateFrozenBrush(accent.A, accent.R, accent.G, accent.B))
                : PowerSaverAmberBrush;
            ProgressFill.Background = barAccent;
            ArtworkFallback.Foreground = barAccent;
        }
        else
        {
            var t = Math.Clamp(_lightSurface.Current, 0.0, 1.0);
            if (!HasSpecialMediaProgressFillOverride())
                ProgressFill.Background = ResolveProgressFillBrushForTransition(t);
            ArtworkFallback.Foreground = ResolveArtworkFallbackBrushForTransition(t);
        }

        if (!showButton)
        {
            PowerSaverButton.Opacity = 1.0;
            return;
        }

        if (manualRestorePending)
        {
            // 已知计划不符时不给出可以直接恢复的提示。
            PowerSaverButton.Cursor = state?.RestoreRestriction is null ? Cursors.Hand : Cursors.Arrow;
            PowerSaverButton.Opacity = isBusy ? 0.65 : _powerSaverPressed ? 0.82 : 1.0;
            PowerSaverButton.Background = _powerSaverHovering
                ? (light ? LightPowerSaverManualHoverBg : PowerSaverManualHoverBg)
                : (light ? LightPowerSaverManualBg : PowerSaverManualBg);
            PowerSaverButton.BorderBrush = light ? LightPowerSaverManualBorder : PowerSaverManualBorder;
            PowerSaverGlyph.Foreground = light ? LightPowerSaverManualGlyph : PowerSaverManualGlyph;

            var restoreTarget = _powerSaverProvider?.PendingRestoreThresholdPercent
                ?? PowerSaverService.DefaultRestoreThreshold;
            PowerSaverButton.ToolTip = !string.IsNullOrWhiteSpace(_powerSaverFailureFlash)
                ? _powerSaverFailureFlash
                : state is { } pending && (pending.RestoreRestriction is not null || pending.LegacyRestoreSchemeId.HasValue)
                    ? pending.StatusHint
                    : Loc.Island.PowerSaverManualRestoreTooltip(restoreTarget);
            return;
        }

        if (!canToggle)
        {
            PowerSaverButton.Background = light ? LightPowerSaverDisabledBg : PowerSaverDisabledBg;
            PowerSaverButton.BorderBrush = light ? LightPowerSaverDisabledBorder : PowerSaverDisabledBorder;
            PowerSaverGlyph.Foreground = light ? LightPowerSaverDisabledFg : PowerSaverDisabledFg;
            PowerSaverButton.Cursor = Cursors.Arrow;
            PowerSaverButton.Opacity = 0.85;
            PowerSaverButton.ToolTip = !string.IsNullOrWhiteSpace(_powerSaverFailureFlash)
                ? _powerSaverFailureFlash
                : state?.StatusHint ?? Loc.Island.EnergySaverUnavailable;
            return;
        }

        PowerSaverButton.Cursor = Cursors.Hand;
        PowerSaverButton.Opacity = isBusy ? 0.65 : _powerSaverPressed ? 0.82 : 1.0;

        if (isOn)
        {
            PowerSaverButton.Background = _powerSaverHovering
                ? (light ? LightPowerSaverOnHoverBg : PowerSaverOnHoverBg)
                : (light ? LightPowerSaverOnBg : PowerSaverOnBg);
            PowerSaverButton.BorderBrush = light ? LightPowerSaverOnBorder : PowerSaverOnBorder;
            PowerSaverGlyph.Foreground = light ? LightPowerSaverOnGlyph : PowerSaverOnGlyph;
        }
        else
        {
            PowerSaverButton.Background = _powerSaverHovering
                ? (light ? LightPowerSaverOffHoverBg : PowerSaverOffHoverBg)
                : (light ? LightPowerSaverOffBg : PowerSaverOffBg);
            PowerSaverButton.BorderBrush = light ? LightPowerSaverOffBorder : PowerSaverOffBorder;
            PowerSaverGlyph.Foreground = light ? LightPowerSaverOffGlyph : PowerSaverOffGlyph;
        }

        PowerSaverButton.ToolTip = !string.IsNullOrWhiteSpace(_powerSaverFailureFlash)
            ? _powerSaverFailureFlash
            : isOn
                ? Loc.Island.PowerSaverTooltipOn
                : Loc.Island.PowerSaverTooltipOff;
    }

    private void TriggerPowerSaverToggle()
    {
        var provider = _powerSaverProvider;
        if (provider is null) return;

        var isManualRestore = provider.ManualRestorePending;
        Guid? confirmedLegacySchemeId = null;
        if (isManualRestore)
        {
            // 切换计划不一定产生节电状态事件。确认前重读，写入时服务还会再次核对。
            var state = provider.PowerSaver?.Refresh();
            if (state?.RestoreRestriction is not null) return;
            if (state?.LegacyRestoreSchemeId is { } plan)
            {
                var target = provider.PendingRestoreThresholdPercent;
                var question = Loc.Pick(
                    $"The old record does not identify the original power plan. Only continue if this is the original plan.\n\nCurrent plan: {plan}\nChange its Battery Saver threshold from 100% to {target}%?",
                    $"旧记录无法确认原电源计划。请核对当前计划，只有在它是原计划时才继续。\n\n当前计划：{plan}\n将此计划的节电阈值从 100% 改为 {target}% 吗？");
                if (System.Windows.MessageBox.Show(this, question, Loc.Island.PowerSaverManualRestoreTitle,
                        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
                confirmedLegacySchemeId = plan;
            }
        }
        else if (!provider.CanToggleEnergySaver) return;
        if (Interlocked.Exchange(ref _powerSaverToggling, 1) != 0) return;

        var wasManualRestoreCard = string.Equals(_activity?.Id, PowerProvider.ManualRestoreActivityId, StringComparison.Ordinal);
        _powerSaverFailureFlash = null;
        UpdatePowerSaverVisuals();

        _ = Task.Run(() =>
        {
            string? failureReason = null;
            var ok = false;
            try
            {
                ok = isManualRestore
                    ? provider.TryRestoreManualPowerSaver(out failureReason, confirmedLegacySchemeId)
                    : provider.TryToggleEnergySaver(out failureReason);
            }
            catch (Exception ex)
            {
                failureReason = ex.Message;
                ok = false;
            }
            finally
            {
                Interlocked.Exchange(ref _powerSaverToggling, 0);
                if (!_isClosed)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_isClosed) return;
                        _powerSaverFailureFlash = ok ? null : failureReason;
                        if (ok && isManualRestore && _peeking is null && _expanded && wasManualRestoreCard)
                        {
                            _expanded = false;
                            _collapseTimer.Stop();
                            ApplyState(animate: true);
                        }
                        RefreshPinnedPowerPeek();
                        UpdatePowerSaverVisuals();
                    });
                }
            }
        });
    }

    internal bool IsPowerSaverButtonVisible => PowerSaverButton.Visibility == Visibility.Visible;

    internal bool IsPowerSaverTogglingForTest => Volatile.Read(ref _powerSaverToggling) != 0;

    internal bool ClickPowerSaverButtonForTest()
    {
        if (!IsPowerSaverButtonVisible) return false;
        TriggerPowerSaverToggle();
        return true;
    }

    /// <summary>STA 测试辅助：触发节电按钮可视化刷新（同步校验状态/样式）。</summary>
    internal void RefreshPowerSaverUiForTest() => UpdatePowerSaverVisuals();

    /// <summary>STA 测试辅助：布局完成后同步刷新展开卡进度条宽度。</summary>
    internal void RefreshProgressForTest() => RefreshProgress();

    /// <summary>STA 测试与截图导出辅助：立即以展开态呈现指定活动并同步进度条。</summary>
    internal void SnapExpandedActivityForTest(Contracts.IslandActivity activity)
    {
        if (_isClosed) return;
        if (_shelfMode is not null) CloseShelf();
        if (_airpodsActive) CloseAirPodsCard();
        _agyQuotaDemoActive = false;
        _recentMediaActive = false;

        _expanded = true;
        _collapseTimer.Stop();
        SetActivity(activity);
        ApplyState(animate: false);
        ApplyVisuals();
        UpdatePowerSaverVisuals();
    }
}
