using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using IslandX.Core;
using IslandX.Interop;
using IslandX.Rendering;
using IslandX.Settings;
using DrawingPoint = System.Drawing.Point;
using WinForms = System.Windows.Forms;

namespace IslandX.Tray;

/// <summary>
/// 自定义托盘右键弹层菜单。
///
/// 替代旧版 WinForms <c>ContextMenuStrip</c>：与岛体、设置页共享同一套深色 G3 Squircle
/// 视觉语言，仅保留日常高频快捷操作与外观三段切换，深度配置收口到 <see cref="SettingsWindow"/>；
/// 单实例常驻复用 HWND，并在 <see cref="Show"/> 前完成透明锁定、布局预量、定位与轮廓构建，
/// 彻底消除首帧闪烁。
/// </summary>
public partial class TrayMenuWindow : Window
{
    private const string ClipboardProviderId = "clipboard";
    private const double WindowFixedWidth = 292.0;
    private const double CardWidth = 260.0;
    private const double CornerRadiusDip = 16.0;
    private const double WorkAreaEdgeMargin = 8.0;
    private const double CursorVerticalGap = 10.0;
    private const int MdtEffectiveDpi = 0;

    private static readonly Thickness ShadowMargin = new(16, 12, 16, 20);
    private static readonly Brush PillDotBrush = Frozen(0xFF, 0x1F, 0x9D, 0x4D);
    private static readonly Brush DotModeDotBrush = Frozen(0xFF, 0x1D, 0x5F, 0xCC);
    private static readonly Brush MiniIslandDarkBg = Frozen(0xFF, 0x14, 0x14, 0x13);
    private static readonly Brush MiniIslandLightBg = Frozen(0xFF, 0xFF, 0xFF, 0xFF);
    private static readonly Brush MiniIslandLightBorder = Frozen(0xFF, 0xD8, 0xD4, 0xC6);

    private readonly SettingsBridge _bridge;
    private readonly Action _bridgeChangedHandler;
    private readonly Action<UpdateSnapshot> _updateSnapshotChangedHandler;
    private readonly Action<UiLanguage> _languageChangedHandler;

    private bool _syncing;
    private bool _isShowing;
    private bool _isHiding;
    private bool _isClosing;
    private bool _isClosed;
    private bool _suppressAnimations;
    private int _openGeneration;
    private DrawingPoint? _anchorCursorPx;

    /// <summary>当菜单隐藏（非销毁）时触发，供 <see cref="TrayIconHost"/> 记录失焦收起时间戳。</summary>
    internal event EventHandler? MenuHidden;

    /// <summary>标记是否因失去焦点而自动收起，供 <see cref="TrayIconHost"/> 防右键二次重弹。</summary>
    internal bool ClosedByDeactivate { get; private set; }

    /// <summary>窗口是否正在执行首次/再次 <see cref="Show"/> 流程，供宿主防重入。</summary>
    internal bool IsShowing => _isShowing;

    /// <summary>窗口实例是否仍健康可复用（未关闭、未处于关闭中）。</summary>
    internal bool CanReuse => !_isClosed && !_isClosing;

    /// <summary>供离线渲染测试直接抓取的根视觉元素。</summary>
    internal FrameworkElement RenderRoot => RootHost;

    public TrayMenuWindow(SettingsBridge bridge)
    {
        _bridge = bridge;

        // 兜底字体资源：在无 App.xaml 的独立 STA 测试宿主中仍可正常实例化与截图
        if (TryFindResource("UiFont") is null)
            Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
        if (TryFindResource("IconFont") is null)
            Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        InitializeComponent();

        _bridgeChangedHandler = OnBridgeChanged;
        _updateSnapshotChangedHandler = OnUpdateSnapshotChanged;
        _languageChangedHandler = OnLanguageChanged;
        _bridge.Changed += _bridgeChangedHandler;
        _bridge.UpdateSnapshotChanged += _updateSnapshotChangedHandler;
        Loc.Changed += _languageChangedHandler;

        WireInteractions();
        ApplyLocalization();
        SyncFromBridge();
    }

    // ================= 生命周期与弹出 =================

    /// <summary>在给定物理像素光标坐标附近弹出菜单，自动适配 DPI 并夹紧至工作区以内。</summary>
    internal void ShowAtCursor(DrawingPoint cursorScreenPx)
    {
        if (_isClosed || _isClosing || _isShowing) return;

        _isShowing = true;
        try
        {
            _isHiding = false;
            _anchorCursorPx = cursorScreenPx;
            _suppressAnimations = false;
            ClosedByDeactivate = false;
            var generation = ++_openGeneration;

            var isUpperRegion = IsUpperCursorRegion(cursorScreenPx);

            // 在 Show() 之前锁死完全透明与入场初始变换，确保 DWM 绝不合成任何未定位的不透明帧
            StopEntranceAnimations();
            MenuSurface.Opacity = 0.0;
            MenuSurface.RenderTransformOrigin = isUpperRegion ? new Point(0.5, 0.0) : new Point(0.5, 1.0);
            PopScale.ScaleX = 0.93;
            PopScale.ScaleY = 0.93;
            PopShift.Y = isUpperRegion ? -8.0 : 8.0;

            SyncFromBridge();

            // 在 Show() 之前先完成预测量、DPI 定位与 G3 Squircle 轮廓预构建
            var initialCardSize = MeasureCardSize();
            PositionWindowForCursor(cursorScreenPx, initialCardSize);
            UpdateShape(initialCardSize);

            Show();
            UpdateLayout();

            // Show 之后在仍为 Opacity == 0 的状态下复核真实布局高度、坐标与轮廓
            var actualCardSize = GetCurrentCardSize(initialCardSize);
            PositionWindowForCursor(cursorScreenPx, actualCardSize);
            UpdateShape(actualCardSize);
            EnsureForegroundAndTopmost();

            // 延后至 Render 优先级再启动入场动画，保证首帧合成即处于正确坐标与完整圆角轮廓
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (generation != _openGeneration || _isClosing || _isClosed || _isHiding || _suppressAnimations || !IsVisible)
                    return;

                PlayPopInAnimation(isUpperRegion);
            });

            // 某些 Win11 任务栏/溢出托盘右键后焦点移交略滞后一拍，补一次温和激活确保失焦即可关闭
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (generation == _openGeneration && !_isClosing && !_isClosed && !_isHiding && IsVisible && !IsActive)
                    EnsureForegroundAndTopmost();
            });
        }
        finally
        {
            _isShowing = false;
        }
    }

    /// <summary>
    /// 离线 STA 截图测试准备钩子：同步所有开关与标签、关闭入场动画并物化 G3 轮廓，
    /// 无需真正调用 <see cref="Window.Show"/> 即可通过 <c>RenderTargetBitmap</c> 拍出完整清晰的菜单。
    /// </summary>
    internal Size PrepareForRenderTest()
    {
        _suppressAnimations = true;
        _openGeneration++;
        SyncFromBridge();

        StopEntranceAnimations();
        MenuSurface.Opacity = 1.0;
        MenuSurface.RenderTransformOrigin = new Point(0.5, 1.0);
        PopScale.ScaleX = 1.0;
        PopScale.ScaleY = 1.0;
        PopShift.Y = 0.0;

        RootHost.UpdateLayout();
        MenuSurface.InvalidateMeasure();
        RootHost.InvalidateMeasure();
        RootHost.Measure(new Size(WindowFixedWidth, double.PositiveInfinity));
        var size = new Size(WindowFixedWidth, Math.Ceiling(RootHost.DesiredSize.Height));
        RootHost.Arrange(new Rect(size));
        RootHost.UpdateLayout();

        UpdateShape(GetCurrentCardSize(new Size(CardWidth, Math.Max(120.0, size.Height - ShadowMargin.Top - ShadowMargin.Bottom))));
        PositionThemeThumb(_bridge.SurfaceTheme, animate: false);
        PositionLangThumb(Loc.Current, animate: false);
        RootHost.UpdateLayout();
        return size;
    }

    /// <summary>主动刷新菜单内全部状态。</summary>
    internal void RefreshState() => SyncFromBridge();

    /// <summary>隐藏菜单并保留底层 HWND 以便下次零闪烁秒开。</summary>
    internal void HideMenu(bool fromDeactivate = false)
    {
        if (_isClosed || _isClosing || _isHiding) return;
        _isHiding = true;
        try
        {
            _openGeneration++;
            ClosedByDeactivate = fromDeactivate;

            StopEntranceAnimations();
            MenuSurface.Opacity = 0.0;

            if (IsVisible)
                Hide();

            MenuHidden?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _isHiding = false;
        }
    }

    /// <summary>真正销毁窗口（仅在宿主释放或测试清理时调用）。</summary>
    internal void ForceDisposeClose()
    {
        if (_isClosing || _isClosed) return;
        _isClosing = true;
        _openGeneration++;
        StopEntranceAnimations();

        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {
            // 窗口正处于关闭过程中，忽略
        }
    }

    /// <summary>安全关闭菜单，允许重复调用。</summary>
    internal void CloseMenu(bool fromDeactivate = false)
    {
        ClosedByDeactivate = fromDeactivate;
        ForceDisposeClose();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 仅加 WS_EX_TOOLWINDOW 隐藏出 Alt+Tab；保留可激活能力以接收 Esc 并可靠触发 Deactivated
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var exStyle = (long)NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            exStyle |= NativeMethods.WS_EX_TOOLWINDOW;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
        }
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (!_isClosing && !_isClosed && !_isHiding && !_suppressAnimations && IsVisible)
            HideMenu(fromDeactivate: true);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            HideMenu(fromDeactivate: false);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _isClosing = true;
        _openGeneration++;
        _bridge.Changed -= _bridgeChangedHandler;
        _bridge.UpdateSnapshotChanged -= _updateSnapshotChangedHandler;
        Loc.Changed -= _languageChangedHandler;
        base.OnClosed(e);
    }

    // ================= 交互接线 =================

    private void WireInteractions()
    {
        MenuSurface.SizeChanged += (_, _) =>
        {
            UpdateShape();
            // 若菜单打开期间因外部配置变更（如 ShelfEnabled 切换）导致高度变化，实时重新夹紧防越界
            if (!_isClosing && !_isClosed && !_isHiding && IsVisible && _anchorCursorPx is { } cursor)
                PositionWindowForCursor(cursor, GetCurrentCardSize(new Size(CardWidth, 260)));
        };

        ToggleExpandButton.Click += (_, _) =>
        {
            HideMenu();
            _bridge.ToggleExpanded();
        };

        ResetPositionButton.Click += (_, _) =>
        {
            HideMenu();
            _bridge.ResetPosition();
        };

        ClipboardShelfButton.Click += (_, _) =>
        {
            HideMenu();
            _bridge.OpenClipboardShelf();
        };

        FilesShelfButton.Click += (_, _) =>
        {
            HideMenu();
            _bridge.OpenFilesShelf();
        };

        UpdateAvailableButton.Click += (_, _) =>
        {
            HideMenu();
            if (_bridge.OpenAboutSettings is not null)
                _bridge.ApplyOpenAboutSettings();
            else
                SettingsWindowHost.Show(_bridge, 5);
        };

        SettingsButton.Click += (_, _) =>
        {
            HideMenu();
            SettingsWindowHost.Show(_bridge);
        };

        ExitButton.Click += (_, _) =>
        {
            HideMenu();
            _bridge.Exit();
        };

        WireToggle(DotModeToggle, enabled =>
        {
            _bridge.SetDotMode(enabled);
            UpdateStatePill(_bridge.Config.DotMode);
        });

        ThemeAutoButton.Click += (_, _) => OnThemePillClicked(SurfaceThemeMode.Auto);
        ThemeDarkButton.Click += (_, _) => OnThemePillClicked(SurfaceThemeMode.Dark);
        ThemeLightButton.Click += (_, _) => OnThemePillClicked(SurfaceThemeMode.Light);
        ThemePillGrid.SizeChanged += (_, _) => PositionThemeThumb(_bridge.SurfaceTheme, animate: false);

        LangEnButton.Click += (_, _) => OnLanguagePillClicked(UiLanguage.En);
        LangZhButton.Click += (_, _) => OnLanguagePillClicked(UiLanguage.Zh);
        LangPillGrid.SizeChanged += (_, _) => PositionLangThumb(Loc.Current, animate: false);
    }

    private void OnThemePillClicked(SurfaceThemeMode mode)
    {
        if (_syncing) return;
        _bridge.ApplySurfaceTheme(mode);
        UpdateAppearanceSelection(_bridge.SurfaceTheme, animateThumb: true);
    }

    private void OnLanguagePillClicked(UiLanguage language)
    {
        if (_syncing) return;
        _bridge.ApplyLanguage(language);
        UpdateLanguageSelection(Loc.Current, animateThumb: true);
    }

    private void WireToggle(CheckBox box, Action<bool> onChanged)
    {
        box.Checked += (_, _) =>
        {
            if (_syncing) return;
            onChanged(true);
            AnimateSwitchKnob(box, turnedOn: true);
        };

        box.Unchecked += (_, _) =>
        {
            if (_syncing) return;
            onChanged(false);
            AnimateSwitchKnob(box, turnedOn: false);
        };
    }

    // ================= 状态同步 =================

    private void OnBridgeChanged()
    {
        if (_isClosed || _isClosing) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(OnBridgeChanged);
            return;
        }

        if (_isClosed || _isClosing) return;
        SyncFromBridge();
    }

    private void OnLanguageChanged(UiLanguage language)
    {
        if (_isClosed || _isClosing) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosed && !_isClosing) ApplyLocalization();
            });
            return;
        }

        ApplyLocalization();
    }

    private void OnUpdateSnapshotChanged(UpdateSnapshot snapshot)
    {
        if (_isClosed || _isClosing) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosed && !_isClosing) UpdateUpdateRow(snapshot);
            });
            return;
        }

        UpdateUpdateRow(snapshot);
    }

    private void UpdateUpdateRow(UpdateSnapshot snapshot)
    {
        if (_isClosed) return;
        if (snapshot.HasUpdate && snapshot.AvailableUpdate is { } info)
        {
            var tag = !string.IsNullOrWhiteSpace(info.Tag) ? info.Tag : $"v{info.Version}";
            UpdateAvailableLabel.Text = Loc.Tray.UpdateAvailableItem(tag);
            UpdateAvailableButton.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateAvailableButton.Visibility = Visibility.Collapsed;
        }
    }

    internal void ApplyLocalization()
    {
        if (_isClosed) return;

        Title = Loc.Tray.MenuWindowTitle;
        VersionBadgeText.Text = $"v{UpdateService.GetCurrentAppVersion()}";
        ToggleExpandLabel.Text = Loc.Tray.ToggleExpand;
        DotModeLabel.Text = Loc.Tray.DotMode;
        ResetPositionLabel.Text = Loc.Tray.ResetPosition;
        AppearanceLabel.Text = Loc.Tray.AppearanceLabel;
        LanguageLabel.Text = Loc.Tray.LanguageLabel;
        ThemeAutoButton.Content = Loc.Settings.SurfaceAuto;
        ThemeDarkButton.Content = Loc.Settings.SurfaceDark;
        ThemeLightButton.Content = Loc.Settings.SurfaceLight;
        ClipboardShelfLabel.Text = Loc.Tray.ShelfClipboard;
        FilesShelfLabel.Text = Loc.Tray.ShelfFiles;
        SettingsButtonLabel.Text = Loc.Tray.SettingsItem;
        ExitButtonLabel.Text = Loc.Tray.QuitShima;
        UpdateStatePill(_bridge.Config.DotMode);
        UpdateLanguageSelection(Loc.Current, animateThumb: false);
        UpdateUpdateRow(_bridge.UpdateSnapshot);
    }

    private void SyncFromBridge()
    {
        if (_isClosed) return;

        _syncing = true;
        try
        {
            var cfg = _bridge.Config;

            ApplyLocalization();
            SetHotkeyBadge(ExpandHotkeyBadge, ExpandHotkeyText, _bridge.HotkeyLabel(HotkeyKind.Expand));
            SetHotkeyBadge(DotHotkeyBadge, DotHotkeyText, _bridge.HotkeyLabel(HotkeyKind.Dot));

            DotModeToggle.IsChecked = cfg.DotMode;
            UpdateAppearanceSelection(_bridge.SurfaceTheme, animateThumb: false);
            UpdateLanguageSelection(Loc.Current, animateThumb: false);

            if (!cfg.ShelfEnabled)
            {
                ShelfSection.Visibility = Visibility.Collapsed;
            }
            else
            {
                ShelfSection.Visibility = Visibility.Visible;
                var clipboardEnabled = _bridge.IsProviderEnabled(ClipboardProviderId);
                ClipboardShelfButton.Visibility = clipboardEnabled ? Visibility.Visible : Visibility.Collapsed;
                ShelfColClipboard.Width = clipboardEnabled ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                ShelfColGap.Width = clipboardEnabled ? new GridLength(6) : new GridLength(0);
                ShelfColFiles.Width = new GridLength(1, GridUnitType.Star);
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void UpdateAppearanceSelection(SurfaceThemeMode mode, bool animateThumb = false)
    {
        ThemeAutoButton.IsChecked = mode == SurfaceThemeMode.Auto;
        ThemeDarkButton.IsChecked = mode == SurfaceThemeMode.Dark;
        ThemeLightButton.IsChecked = mode == SurfaceThemeMode.Light;
        UpdateMiniIslandAppearance(mode);
        PositionThemeThumb(mode, animateThumb);
    }

    private void UpdateMiniIslandAppearance(SurfaceThemeMode mode)
    {
        var isLight = mode == SurfaceThemeMode.Light;
        TrayMiniIsland.Background = isLight ? MiniIslandLightBg : MiniIslandDarkBg;
        TrayMiniIsland.BorderBrush = isLight ? MiniIslandLightBorder : null;
        TrayMiniIsland.BorderThickness = isLight ? new Thickness(1) : new Thickness(0);
    }

    private void PositionThemeThumb(SurfaceThemeMode mode, bool animate)
    {
        var idx = mode switch
        {
            SurfaceThemeMode.Dark => 1,
            SurfaceThemeMode.Light => 2,
            _ => 0,
        };

        var totalW = ThemePillGrid.ActualWidth;
        if (totalW < 12)
        {
            ThemeThumb.Width = 0;
            return;
        }

        var cellW = totalW / 3.0;
        var targetX = idx * cellW;
        ThemeThumb.Width = Math.Max(1.0, cellW);

        if (!animate || _suppressAnimations || !IsVisible)
        {
            ThemeThumbShift.BeginAnimation(TranslateTransform.XProperty, null);
            ThemeThumbShift.X = targetX;
            return;
        }

        var slide = new DoubleAnimation
        {
            To = targetX,
            Duration = TimeSpan.FromMilliseconds(240),
            EasingFunction = new BackEase { Amplitude = 0.24, EasingMode = EasingMode.EaseOut },
        };
        ThemeThumbShift.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private void UpdateLanguageSelection(UiLanguage language, bool animateThumb = false)
    {
        LangEnButton.IsChecked = language == UiLanguage.En;
        LangZhButton.IsChecked = language == UiLanguage.Zh;
        PositionLangThumb(language, animateThumb);
    }

    private void PositionLangThumb(UiLanguage language, bool animate)
    {
        var idx = language == UiLanguage.Zh ? 1 : 0;
        var totalW = LangPillGrid.ActualWidth;
        if (totalW < 12)
        {
            LangThumb.Width = 0;
            return;
        }

        var cellW = totalW / 2.0;
        var targetX = idx * cellW;
        LangThumb.Width = Math.Max(1.0, cellW);

        if (!animate || _suppressAnimations || !IsVisible)
        {
            LangThumbShift.BeginAnimation(TranslateTransform.XProperty, null);
            LangThumbShift.X = targetX;
            return;
        }

        var slide = new DoubleAnimation
        {
            To = targetX,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new BackEase { Amplitude = 0.24, EasingMode = EasingMode.EaseOut },
        };
        LangThumbShift.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private void UpdateStatePill(bool dotMode)
    {
        StatePillText.Text = dotMode ? Loc.Tray.StateDotMode : Loc.Tray.StatePillMode;
        StatePillDot.Fill = dotMode ? DotModeDotBrush : PillDotBrush;
        TrayMiniIslandDot.Fill = dotMode ? DotModeDotBrush : PillDotBrush;
    }

    private static void SetHotkeyBadge(Border badge, TextBlock label, string? hotkey)
    {
        if (string.IsNullOrWhiteSpace(hotkey))
        {
            badge.Visibility = Visibility.Collapsed;
            label.Text = string.Empty;
            return;
        }

        label.Text = hotkey;
        badge.Visibility = Visibility.Visible;
    }

    // ================= 外观、轮廓与动效 =================

    private void UpdateShape(Size? fallbackSize = null)
    {
        var w = MenuSurface.ActualWidth > 2 ? MenuSurface.ActualWidth : (fallbackSize?.Width ?? CardWidth);
        var h = MenuSurface.ActualHeight > 2 ? MenuSurface.ActualHeight : (fallbackSize?.Height ?? 0.0);
        if (w < 2 || h < 2) return;

        // 1px 描边内缩 0.5px，确保边缘清晰锐利不被裁切；阴影几何再内收 0.5px 不弄脏亮边
        Backdrop.Data = Squircle.Build(new Rect(0.5, 0.5, w - 1.0, h - 1.0), CornerRadiusDip);
        BackdropShadow.Data = Squircle.Build(new Rect(1.0, 1.0, w - 2.0, h - 2.0), CornerRadiusDip - 0.5);
    }

    private void StopEntranceAnimations()
    {
        MenuSurface.BeginAnimation(OpacityProperty, null);
        PopScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PopScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PopShift.BeginAnimation(TranslateTransform.YProperty, null);
        TrayMiniIslandScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        TrayMiniIslandScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        TrayMiniIslandScale.ScaleX = 1.0;
        TrayMiniIslandScale.ScaleY = 1.0;

        foreach (var (el, shift) in GetCascadeSections())
        {
            el.BeginAnimation(OpacityProperty, null);
            shift.BeginAnimation(TranslateTransform.YProperty, null);
            el.Opacity = 1.0;
            shift.Y = 0.0;
        }
    }

    private (UIElement Element, TranslateTransform Shift)[] GetCascadeSections() =>
    [
        (HeaderCard, HeaderShift),
        (ControlsSection, ControlsShift),
        (ShelfSection, ShelfShift),
        (FooterSection, FooterShift),
    ];

    private void PlayPopInAnimation(bool isUpperRegion)
    {
        if (_suppressAnimations) return;

        var springEase = new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut };
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        // 透明度绝不过冲，避免高亮闪烁
        var fade = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(145),
            EasingFunction = fadeEase,
        };

        var scaleX = new DoubleAnimation
        {
            From = 0.93,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(225),
            EasingFunction = springEase,
        };

        var scaleY = new DoubleAnimation
        {
            From = 0.93,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(225),
            EasingFunction = springEase,
        };

        var slide = new DoubleAnimation
        {
            From = isUpperRegion ? -8.0 : 8.0,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(225),
            EasingFunction = springEase,
        };

        MenuSurface.BeginAnimation(OpacityProperty, fade);
        PopScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        PopScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
        PopShift.BeginAnimation(TranslateTransform.YProperty, slide);

        // 分组微级联上浮（每段错峰 22ms，总长 < 250ms，丝滑有韵律）
        var dir = isUpperRegion ? -4.5 : 4.5;
        var sections = GetCascadeSections();
        for (var i = 0; i < sections.Length; i++)
        {
            var (el, shift) = sections[i];
            if (el.Visibility != Visibility.Visible) continue;
            var delay = TimeSpan.FromMilliseconds(i * 22);
            var rowShift = new DoubleAnimation
            {
                From = dir,
                To = 0.0,
                BeginTime = delay,
                Duration = TimeSpan.FromMilliseconds(185),
                EasingFunction = fadeEase,
            };
            shift.BeginAnimation(TranslateTransform.YProperty, rowShift);
        }

        // 顶栏迷你灵动岛温柔单次呼吸（仅弹出时触发一次，播完静止 = 0% 空闲 CPU）
        var miniBreath = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.FromMilliseconds(120) };
        miniBreath.KeyFrames.Add(new EasingDoubleKeyFrame(1.09, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
        });
        miniBreath.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(480)))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        });
        TrayMiniIslandScale.BeginAnimation(ScaleTransform.ScaleXProperty, miniBreath);
        TrayMiniIslandScale.BeginAnimation(ScaleTransform.ScaleYProperty, miniBreath);

        PositionThemeThumb(_bridge.SurfaceTheme, animate: false);
    }

    private void AnimateSwitchKnob(CheckBox toggle, bool turnedOn)
    {
        if (_suppressAnimations || !IsLoaded) return;
        if (toggle.Template?.FindName("PART_Knob", toggle) is not Border knob) return;

        if (knob.RenderTransform is not TranslateTransform shift || shift.IsFrozen)
        {
            shift = new TranslateTransform();
            knob.RenderTransform = shift;
        }

        // FLIP 位移：Trigger 已把旋钮落到目标端（行程 14 DIP），从 ±14 滑回 0
        var slide = new DoubleAnimation
        {
            From = turnedOn ? -14.0 : 14.0,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(turnedOn ? 165 : 130),
            EasingFunction = turnedOn
                ? new BackEase { Amplitude = 0.30, EasingMode = EasingMode.EaseOut }
                : new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        shift.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private void EnsureForegroundAndTopmost()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _ = SetForegroundWindow(hwnd);
            _ = NativeMethods.SetWindowPos(
                hwnd,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        Activate();
    }

    // ================= DPI 自适应定位 =================

    private bool IsUpperCursorRegion(DrawingPoint cursorScreenPx)
    {
        var (_, scaleY) = ResolveDpiScale(cursorScreenPx);
        var workPx = WinForms.Screen.FromPoint(cursorScreenPx).WorkingArea;
        return IsUpperTaskbarRegion(
            cursorScreenPx.Y / scaleY,
            workPx.Top / scaleY,
            workPx.Height / scaleY);
    }

    private Size MeasureCardSize()
    {
        RootHost.Measure(new Size(WindowFixedWidth, double.PositiveInfinity));
        var cardHeight = Math.Max(120.0, Math.Ceiling(MenuSurface.DesiredSize.Height));
        return new Size(CardWidth, cardHeight);
    }

    private Size GetCurrentCardSize(Size fallback)
    {
        var w = MenuSurface.ActualWidth > 10 ? MenuSurface.ActualWidth : fallback.Width;
        var h = MenuSurface.ActualHeight > 10 ? MenuSurface.ActualHeight : fallback.Height;
        return new Size(w, h);
    }

    private void PositionWindowForCursor(DrawingPoint cursorScreenPx, Size cardSize)
    {
        var (scaleX, scaleY) = ResolveDpiScale(cursorScreenPx);
        var workPx = WinForms.Screen.FromPoint(cursorScreenPx).WorkingArea;

        var cursorDip = new Point(cursorScreenPx.X / scaleX, cursorScreenPx.Y / scaleY);
        var workDip = new Rect(
            workPx.Left / scaleX,
            workPx.Top / scaleY,
            workPx.Width / scaleX,
            workPx.Height / scaleY);

        var origin = ComputeWindowOrigin(cursorDip, workDip, cardSize, ShadowMargin, WorkAreaEdgeMargin);
        Left = origin.X;
        Top = origin.Y;
    }

    internal static bool IsUpperTaskbarRegion(double cursorDipY, double workTopDip, double workHeightDip)
        => cursorDipY < workTopDip + (workHeightDip * 0.35);

    /// <summary>
    /// 纯几何计算可见卡片矩形（DIP）：默认贴在任务栏上方，顶部任务栏时自动改向下展开，
    /// 并四边严格夹紧在 <paramref name="workAreaDip"/> 内留出 <paramref name="edgeMargin"/> 呼吸间距。
    /// </summary>
    internal static Rect ComputeMenuCardBounds(
        Point cursorDip,
        Rect workAreaDip,
        Size cardSize,
        double edgeMargin = WorkAreaEdgeMargin)
    {
        var cardW = Math.Max(1.0, cardSize.Width);
        var cardH = Math.Max(1.0, cardSize.Height);

        var desiredX = cursorDip.X - (cardW * 0.5);
        var isUpperRegion = IsUpperTaskbarRegion(cursorDip.Y, workAreaDip.Top, workAreaDip.Height);
        var desiredY = isUpperRegion
            ? Math.Max(cursorDip.Y + CursorVerticalGap, workAreaDip.Top + edgeMargin)
            : Math.Min(cursorDip.Y - cardH - CursorVerticalGap, workAreaDip.Bottom - cardH - edgeMargin);

        var clampedX = ClampAxis(desiredX, workAreaDip.Left, workAreaDip.Right, cardW, edgeMargin);
        var clampedY = ClampAxis(desiredY, workAreaDip.Top, workAreaDip.Bottom, cardH, edgeMargin);

        return new Rect(clampedX, clampedY, cardW, cardH);
    }

    /// <summary>扣除阴影外边距后换算为 WPF Window 的 (Left, Top) 坐标。</summary>
    internal static Point ComputeWindowOrigin(
        Point cursorDip,
        Rect workAreaDip,
        Size cardSize,
        Thickness shadowMargin,
        double edgeMargin = WorkAreaEdgeMargin)
    {
        var card = ComputeMenuCardBounds(cursorDip, workAreaDip, cardSize, edgeMargin);
        return new Point(card.Left - shadowMargin.Left, card.Top - shadowMargin.Top);
    }

    private static double ClampAxis(double desired, double minBound, double maxBound, double size, double margin)
    {
        var lo = minBound + margin;
        var hi = maxBound - size - margin;
        if (hi < lo)
            return minBound + Math.Max(0.0, (maxBound - minBound - size) * 0.5);

        return Math.Clamp(desired, lo, hi);
    }

    private (double ScaleX, double ScaleY) ResolveDpiScale(DrawingPoint physicalPoint)
    {
        try
        {
            var pt = new NativeMethods.POINT { X = physicalPoint.X, Y = physicalPoint.Y };
            var hMonitor = MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (hMonitor != IntPtr.Zero
                && GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out var dpiX, out var dpiY) == 0
                && dpiX > 0 && dpiY > 0)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch
        {
            // 回退到窗口 DPI
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var winDpi = NativeMethods.GetDpiForWindow(hwnd);
            if (winDpi > 0)
            {
                var s = winDpi / 96.0;
                return (s, s);
            }
        }

        var visualDpi = VisualTreeHelper.GetDpi(this);
        var sx = visualDpi.DpiScaleX > 0 ? visualDpi.DpiScaleX : 1.0;
        var sy = visualDpi.DpiScaleY > 0 ? visualDpi.DpiScaleY : sx;
        return (sx, sy);
    }

    private static SolidColorBrush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    // ================= Win32 P/Invoke（仅本弹窗所需） =================

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromPoint(NativeMethods.POINT pt, uint dwFlags);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);
}
