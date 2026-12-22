using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Shima.Core;

namespace Shima.Settings;

/// <summary>
/// 设置窗口。
///
/// 采用左侧导航栏 + 右侧卡片内容的双栏结构，与岛体共享 G3 Squircle 轮廓和即时生效语义：
/// 每一项改动立刻作用在岛体并写回 config.json，同时与托盘弹出菜单通过 <see cref="SettingsBridge"/> 双向同步。
/// </summary>
public partial class SettingsWindow : Window
{
    private static int _highFrameRateConfigured;
    internal const int TargetTimelineFrameRate = 120;

    static SettingsWindow()
    {
        EnsureHighFrameRateTimelines();
    }

    /// <summary>将全进程 WPF Timeline 默认动画帧率从 60fps 提升至 120fps（适配高刷屏，全局仅注册一次）。</summary>
    internal static void EnsureHighFrameRateTimelines()
    {
        if (Interlocked.Exchange(ref _highFrameRateConfigured, 1) != 0)
            return;

        try
        {
            Timeline.DesiredFrameRateProperty.OverrideMetadata(
                typeof(Timeline),
                new FrameworkPropertyMetadata { DefaultValue = TargetTimelineFrameRate });
        }
        catch (ArgumentException)
        {
            // 已由其他入口覆写，安全忽略
        }
    }

    private const string AgyQuotaProviderId = "agy-quota";
    private const string ClipboardProviderId = "clipboard";

    private const int TabGeneral = 0;
    private const int TabModules = 1;
    private const int TabMusic = 2;
    private const int TabPlugins = 3;
    private const int TabHotkeys = 4;
    private const int TabAbout = 5;

    private readonly SettingsBridge _bridge;
    private readonly RadioButton[] _navButtons;
    private readonly FrameworkElement[] _pages;

    /// <summary>正在初始化或同步 UI —— 此期间的 Checked 事件不该回写配置。</summary>
    private bool _loading = true;
    private bool _syncingOffset;
    private bool _syncingRetention;
    private bool _clipCustomUnitIsHours = true;
    private bool _filesCustomUnitIsHours = true;
    private bool _smoothScrollHooked;
    private double _scrollTargetOffset;
    private long _scrollLastTicks;
    private double _visualScrollOffset;
    private bool _previewNight;
    private SurfaceThemeMode? _lastPreviewTheme;

    // 灵动岛同款切页弹簧与快照交叉淡化状态（与 IslandWindow._contentSwap 480/36 同源，静止即自动退订 0% CPU）
    private const double PageSwapShiftDip = 32;
    private const double HeaderSwapShiftDip = 18;
    private readonly SpringValue _pageSwap = new(1, 355, 34);
    private readonly SpringValue _navPillY = new(0, 368, 31) { RestScale = 15 };
    private bool _pageSwapActive;
    private int _leavingIndex = -1;
    private double _leavingOffset;
    private readonly TranslateTransform[] _pageOffsets;
    private TimeSpan _lastCompositionStamp;
    private double _pageSwapDirection = 1.0;
    private bool _transitionRenderHooked;
    private long _transitionLastTicks;

    private bool _syncingAliases;
    private bool _syncingMonitorCombo;
    private bool _syncingToolbar;
    private bool _syncingFromBridge;
    private bool _switchingTab;
    private bool? _resetAllSucceeded;
    private bool _resetPageSucceeded;
    private bool _isClosed;
    private bool _isFullScreen;
    private Rect? _restoreBounds;
    private int _activeTab = TabGeneral;

    private enum ClearDataTarget { Clipboard, Files, RecentMedia }

    private sealed record MonitorChoiceItem(string DeviceName, string Label, bool IsDisconnected)
    {
        public override string ToString() => Label;
    }

    private sealed record ToolbarRowRefs(
        string ProviderId,
        Border RowBorder,
        FrameworkElement ContentHost,
        TextBlock LabelText,
        Border ModuleOffBadge,
        TextBlock ModuleOffBadgeText,
        Button MoveUpButton,
        Button MoveDownButton,
        CheckBox VisibleToggle);

    /// <summary>正在等哪个热键被按到（"按一下试试"）；null 表示没在等。</summary>
    private HotkeyKind? _awaitingTest;

    private readonly DispatcherTimer _testTimeout;
    private readonly DispatcherTimer _resetPageFeedbackTimer;
    private readonly DispatcherTimer _resetAllFeedbackTimer;
    private readonly DispatcherTimer _clearConfirmResetTimer;
    private readonly DispatcherTimer _dataClearFeedbackTimer;
    private readonly DispatcherTimer _configTransferFeedbackTimer;
    private ClearDataTarget? _pendingClearTarget;
    private ClearDataTarget? _lastClearedFeedbackTarget;
    private bool _lastClearFailed;
    private readonly List<ToolbarRowRefs> _toolbarRows = [];
    private string _toolbarOrderSignature = string.Empty;
    private readonly Action<HotkeyKind> _hotkeyFiredHandler;
    private readonly Action _bridgeChangedHandler;
    private readonly Action<UpdateSnapshot> _updateSnapshotChangedHandler;
    private readonly Action<UiLanguage> _languageChangedHandler;
    private UpdateSnapshot _currentUpdateSnapshot;
    private readonly CancellationTokenSource _closeCts = new();
    private readonly List<(string Id, string FallbackLabel, CheckBox Box, TextBlock LabelText)> _providerBoxes = [];
    private readonly List<(string Key, int Index, TextBlock PrefixLabel, TextBox Box, TextBlock Placeholder, Button? RemoveBtn, TextBlock? ActiveBadge)> _agyAliasInputs = [];
    private readonly List<Button> _agyRestoreSingleButtons = [];
    private string _agyAliasesSignature = string.Empty;
    private string _agyHiddenChipsSignature = string.Empty;
    private int _agyVisibleRealCount;
    private FeedbackCategory _feedbackCategory = FeedbackCategory.Bug;
    private bool _feedbackSubmitting;
    private FeedbackSubmitResult? _lastFeedbackResult;

    /// <summary>
    /// 反查行政区用。按需创建、随窗口释放 —— 每次点按钮新建一个是经典的
    /// socket 耗尽反模式，而这里是个手点的按钮，一个实例足够。
    /// </summary>
    private System.Net.Http.HttpClient? _http;

    public SettingsWindow(SettingsBridge bridge)
    {
        _bridge = bridge;

        // 允许在没有 App.xaml 资源的独立 STA 测试宿主里直接实例化并渲染
        if (Application.Current?.TryFindResource("UiFont") is null)
            Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
        if (Application.Current?.TryFindResource("IconFont") is null)
            Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        UpdatePopupAnimation();
        InitializeComponent();
        SetResourceReference(HighContrastModeProperty, SystemParameters.HighContrastKey);

        _navButtons = [NavGeneral, NavModules, NavMusic, NavPlugins, NavHotkeys, NavAbout];
        _pages = [PageGeneral, PageModules, PageMusic, PagePlugins, PageHotkeys, PageAbout];
        _pageOffsets = new TranslateTransform[_pages.Length];
        for (var i = 0; i < _pages.Length; i++)
        {
            var slide = _pageOffsets[i] = new TranslateTransform();
            _pages[i].RenderTransform = slide;
        }

        // 热键测试的超时。没有它的话"没反应"和"还没按"在界面上是同一个样子，
        // 而这两件事的含义完全相反 —— 一个是热键坏了，一个是用户还没动手
        _testTimeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _testTimeout.Tick += (_, _) => FinishTest(fired: false);

        _resetPageFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _resetPageFeedbackTimer.Tick += (_, _) =>
        {
            _resetPageFeedbackTimer.Stop();
            ResetPageFeedbackText.Visibility = Visibility.Collapsed;
        };

        _resetAllFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _resetAllFeedbackTimer.Tick += (_, _) => ClearResetAllFeedback();

        _clearConfirmResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.0) };
        _clearConfirmResetTimer.Tick += (_, _) => ResetPendingClearConfirm();

        _dataClearFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _dataClearFeedbackTimer.Tick += (_, _) =>
        {
            _dataClearFeedbackTimer.Stop();
            _lastClearedFeedbackTarget = null;
            _lastClearFailed = false;
            DataClearFeedbackText.Visibility = Visibility.Collapsed;
        };

        _configTransferFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _configTransferFeedbackTimer.Tick += (_, _) =>
        {
            _configTransferFeedbackTimer.Stop();
            ConfigTransferFeedbackText.Visibility = Visibility.Collapsed;
        };

        _hotkeyFiredHandler = OnHotkeyFired;
        _bridgeChangedHandler = OnBridgeChanged;
        _updateSnapshotChangedHandler = OnUpdateSnapshotChanged;
        _languageChangedHandler = OnLanguageChanged;
        _currentUpdateSnapshot = _bridge.UpdateSnapshot;
        _bridge.SubscribeHotkeyFired(_hotkeyFiredHandler);
        Loc.Changed += _languageChangedHandler;
        _bridge.Config.SaveStatusChanged += OnSaveStatusChanged;

        WireUp();

        // 构造阶段先灌入配置与轮廓，确保无 Show() 的离屏布局测试也能立即看到完整状态
        ApplyPreviewStageBitmaps(VisualTreeHelper.GetDpi(this).DpiScaleX);
        LoadFromConfig();
        ApplyLocalization(animateSegments: false);
        PositionNavActivePill(_activeTab, animate: false);
        SyncLivePreviewIsland(animate: false);
        _loading = false;
        UpdateShape(Width, Height);

        DataPrivacyCard.IsVisibleChanged += (_, _) => SetLocalDataVisible(DataPrivacyCard.IsVisible);
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        Loaded += OnLoaded;
        IsVisibleChanged += (_, _) => SyncRenderingSuspension();
        StateChanged += (_, _) => SyncRenderingSuspension();
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private const string DayPreviewPackUri = "pack://application:,,,/Shima;component/Art/Day.jpg";
    private const string NightPreviewPackUri = "pack://application:,,,/Shima;component/Art/Night.jpg";
    private int _appliedPreviewDecodeWidth;

    /// <summary>
    /// 按当前窗口 DPI 选择昼夜预览背景图解码宽度（LivePreviewStage 554×92 DIP，UniformToFill 宽度受限）：
    /// 100%→600px、125%→720px、150%→860px、200%+→1170px，高分屏无画质损失且 100%/150% 避免固定 1170px 冗余内存。
    /// </summary>
    internal static int ResolvePreviewDecodePixelWidth(double dpiScale)
    {
        var scale = double.IsFinite(dpiScale) && dpiScale > 0.0 ? dpiScale : 1.0;
        if (scale <= 1.05) return 600;
        if (scale <= 1.30) return 720;
        if (scale <= 1.55) return 860;
        return 1170;
    }

    private static System.Windows.Media.Imaging.BitmapImage LoadFrozenResourceBitmap(string packUri, int decodePixelWidth)
    {
        var bmp = new System.Windows.Media.Imaging.BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri(packUri, UriKind.Absolute);
        bmp.DecodePixelWidth = decodePixelWidth;
        bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private void ApplyPreviewStageBitmaps(double dpiScale)
    {
        if (_isClosed) return;
        var targetWidth = ResolvePreviewDecodePixelWidth(dpiScale);
        if (targetWidth == _appliedPreviewDecodeWidth
            && DayStageBrush.ImageSource is not null
            && NightStageBrush.ImageSource is not null)
        {
            return;
        }

        DayStageBrush.ImageSource = LoadFrozenResourceBitmap(DayPreviewPackUri, targetWidth);
        NightStageBrush.ImageSource = LoadFrozenResourceBitmap(NightPreviewPackUri, targetWidth);
        _appliedPreviewDecodeWidth = targetWidth;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyPreviewStageBitmaps(newDpi.DpiScaleX);
    }

    internal int ActiveTabIndex => _activeTab;

    internal bool IsFullScreen => _isFullScreen;

    internal bool IsClosedForTest => _isClosed;

    internal Button MinimizeButtonForTest => MinimizeButton;

    internal Button FullScreenButtonForTest => FullScreenButton;

    internal IReadOnlyList<RadioButton> GetSegmentButtonsForTest(Grid segRoot)
        => segRoot.Children.OfType<StackPanel>().LastOrDefault()?.Children.OfType<RadioButton>().ToList() ?? [];

    internal void SetFullScreenForTest(bool enable, Rect? targetBounds = null) => SetFullScreen(enable, targetBounds);

    internal bool IsPageSwapTransitionActive => _pageSwapActive;

    internal bool IsTransitionRenderHookedForTest => _transitionRenderHooked;

    internal bool HasOutgoingPageForTest => _leavingIndex >= 0 && _pages[_leavingIndex].Visibility == Visibility.Visible;
    internal int VisiblePageCountForTest => _pages.Count(p => p.Visibility == Visibility.Visible);

    internal double PageSwapProgressForTest => _pageSwap.Current;

    internal double NavPillYForTest => _navPillY.Current;

    internal double ContentScrollOpacityForTest => _pages[_activeTab].Opacity;

    internal double PageTransitionOpacityForTest => _leavingIndex >= 0 ? _pages[_leavingIndex].Opacity : 0;

    internal double ContentScrollShiftYForTest => _pageOffsets[_activeTab].Y;

    internal double PageTransitionShiftYForTest => _leavingIndex >= 0 ? _pageOffsets[_leavingIndex].Y : 0;

    internal void SelectTabAnimatedForTest(int index) => SwitchToTab(index, animate: true);

    internal void StepTransitionForTest(double dtSeconds) => StepTransitionSprings(dtSeconds);

    /// <summary>供离线渲染测试直接抓取的根视觉元素。</summary>
    internal FrameworkElement RenderRoot => RootGrid;

    /// <summary>
    /// 供自动化验收测试无动画切换页面并即时完成布局与开关视觉快照
    /// （0=通用与外观, 1=功能模块, 2=音乐与歌词, 3=天气与位置, 4=全局热键, 5=关于 Shima）。
    /// </summary>
    internal void SelectTabForTest(int index)
    {
        if (index < 0 || index >= _pages.Length)
            throw new ArgumentOutOfRangeException(nameof(index));

        SwitchToTab(index, animate: false);
        // 离屏布局不触发 IsVisibleChanged，按测试实际渲染的页模拟同一可见性通知。
        if (!IsLoaded) SetLocalDataVisible(index == TabAbout);
        UpdateShape();

        if (!IsLoaded)
        {
            var size = new Size(Width, Height);
            RootGrid.Measure(size);
            RootGrid.Arrange(new Rect(size));
            RootGrid.UpdateLayout();
        }
        else
        {
            UpdateLayout();
        }

        if (index == TabGeneral)
        {
            _langSeg?.ApplyCurrent(animate: false);
            _themeSeg?.ApplyCurrent(animate: false);
            _monitorTargetSeg?.ApplyCurrent(animate: false);
            _islandScaleSeg?.ApplyCurrent(animate: false);
            _fullscreenSeg?.ApplyCurrent(animate: false);
            if (!IsLoaded)
            {
                var size = new Size(Width, Height);
                RootGrid.Measure(size);
                RootGrid.Arrange(new Rect(size));
            }
            RootGrid.UpdateLayout();
        }
        else if (index == TabModules)
        {
            _clipRetSeg?.ApplyCurrent(animate: false);
            _filesRetSeg?.ApplyCurrent(animate: false);
            if (!IsLoaded)
            {
                var size = new Size(Width, Height);
                RootGrid.Measure(size);
                RootGrid.Arrange(new Rect(size));
            }
            RootGrid.UpdateLayout();
        }
        else if (index == TabMusic)
        {
            _lyricSeg?.ApplyCurrent(animate: false);
            if (!IsLoaded)
            {
                var size = new Size(Width, Height);
                RootGrid.Measure(size);
                RootGrid.Arrange(new Rect(size));
            }
            RootGrid.UpdateLayout();
        }
        else if (index == TabAbout)
        {
            _feedbackCategorySeg?.ApplyCurrent(animate: false);
            if (!IsLoaded)
            {
                var size = new Size(Width, Height);
                RootGrid.Measure(size);
                RootGrid.Arrange(new Rect(size));
            }
            RootGrid.UpdateLayout();
        }

        SnapSwitchesInTab(index);
    }

    internal void Navigate(SettingsNavigationTarget target)
    {
        var page = target == SettingsNavigationTarget.FeaturesWeather ? SettingsNavigationTarget.Features : target;
        var index = Array.IndexOf(NavigationPages, page);
        if (index < 0) return;
        SwitchToTab(index, animate: IsLoaded);
        var generation = _navigationGeneration;

        // Run after the initial Loaded pass and the ScrollViewer's deferred ScrollToTop.
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (_isClosed || !IsLoaded || generation != _navigationGeneration) return;
            if (_pageSwapActive) EndPageTransition();
            if (target == SettingsNavigationTarget.FeaturesWeather)
            {
                WeatherDrawer.IsExpanded = true;
                ContentScroll.UpdateLayout();
                WeatherBox.Focus();
                var top = WeatherBox.TranslatePoint(new Point(), PageModules).Y;
                ContentScroll.ScrollToVerticalOffset(Math.Max(0, top - 10));
            }
            else
            {
                if (target == SettingsNavigationTarget.About) UpdateCheckButton.Focus();
                else _navButtons[index].Focus();
                ContentScroll.ScrollToTop();
            }
        }));
    }

    private bool _initialSyncDone;

    internal void PrepareForSmoothShow()
    {
        if (_isClosed || MotionPreferences.IsReducedMotion) return;
        RootGrid.BeginAnimation(OpacityProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        RootGrid.Opacity = 0.0;
        WindowScale.ScaleX = 0.972;
        WindowScale.ScaleY = 0.972;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        MountPluginSettings();
        FitToWorkArea();
        UpdateShape();
        // 构造函数刚执行过 LoadFromConfig()，首次 Loaded 不再重复全量同步 6 页控件，消除开窗瞬间主线程双倍耗时
        if (_initialSyncDone)
            SyncFromBridgeCore();
        else
            _initialSyncDone = true;
        PositionNavActivePill(_activeTab, animate: false);

        Dispatcher.BeginInvoke(
            DispatcherPriority.Render,
            () =>
            {
                if (_isClosed) return;
                SnapSwitchesInTab(_activeTab);
                if (_activeTab == TabGeneral)
                {
                    _langSeg?.ApplyCurrent(animate: false);
                    _themeSeg?.ApplyCurrent(animate: false);
                    _monitorTargetSeg?.ApplyCurrent(animate: false);
                    _islandScaleSeg?.ApplyCurrent(animate: false);
                    _fullscreenSeg?.ApplyCurrent(animate: false);
                }
                else if (_activeTab == TabModules)
                {
                    _clipRetSeg?.ApplyCurrent(animate: false);
                    _filesRetSeg?.ApplyCurrent(animate: false);
                }
                else if (_activeTab == TabMusic)
                {
                    _lyricSeg?.ApplyCurrent(animate: false);
                }
                else if (_activeTab == TabAbout)
                {
                    _feedbackCategorySeg?.ApplyCurrent(animate: false);
                }
                PlayWindowEntranceAnimation();
            });
    }

    /// <summary>
    /// 任何关窗途径（关闭按钮、Esc、Alt+F4、任务栏关闭）都先提交还在输入框里的改动 ——
    /// 这些框靠 LostFocus 提交，Alt+F4 之类直接销毁窗口时不保证有 LostFocus，改动会悄悄丢掉。
    /// </summary>
    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isClosed) return;
        try
        {
            CommitPendingInput();
            _bridge.ApplyFlushLyricOffset();
            _bridge.Config.FlushPending();
        }
        catch (Exception ex)
        {
            Diag.Log($"[settings] 关闭前提交输入失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void CommitPendingInput()
    {
        if (LyricOffsetBox.IsKeyboardFocusWithin) CommitLyricOffset();
        else if (LyricOffsetHeadphoneBox.IsKeyboardFocusWithin) CommitLyricOffset(headphone: true);
        else if (LyricOffsetTrackBox.IsKeyboardFocusWithin) CommitTrackLyricOffset();
        else if (LatBox.IsKeyboardFocusWithin || LonBox.IsKeyboardFocusWithin || RegionBox.IsKeyboardFocusWithin) CommitLocation();
        else if (ClipCustomRetentionBox.IsKeyboardFocusWithin) CommitCustomRetention(isClipboard: true);
        else if (FilesCustomRetentionBox.IsKeyboardFocusWithin) CommitCustomRetention(isClipboard: false);
        else CommitFocusedAliasBox();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        CloseHelp();
        _isClosed = true;
        DayStageBrush.ImageSource = null;
        NightStageBrush.ImageSource = null;
        _appliedPreviewDecodeWidth = 0;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        FinishMotion();
        _closeCts.Cancel();
        _closeCts.Dispose();
        _testTimeout.Stop();
        _resetPageFeedbackTimer.Stop();
        _resetAllFeedbackTimer.Stop();
        _clearConfirmResetTimer.Stop();
        _dataClearFeedbackTimer.Stop();
        _configTransferFeedbackTimer.Stop();
        _bridge.UnsubscribeHotkeyFired(_hotkeyFiredHandler);
        _bridge.Changed -= _bridgeChangedHandler;
        _bridge.UpdateSnapshotChanged -= _updateSnapshotChangedHandler;
        Loc.Changed -= _languageChangedHandler;
        _bridge.Config.SaveStatusChanged -= OnSaveStatusChanged;
        _http?.Dispose();
        _http = null;
    }

    // ================= 窗口轮廓（自绘） =================

    /// <summary>
    /// 用产品里那份 <see cref="Rendering.Squircle"/> 画窗口轮廓与双栏内裁剪区域，
    /// 保证左侧深色侧栏严丝合缝贴合 G3 圆角、不溢出 1px 描边。
    /// </summary>
    private void UpdateShape()
    {
        var w = ActualWidth > 1 ? ActualWidth : Width;
        var h = ActualHeight > 1 ? ActualHeight : Height;
        UpdateShape(w, h);
    }

    private void UpdateShape(double w, double h)
    {
        if (w < 4 || h < 4) return;
        // Preserve the sidebar and the minimum width of the segmented controls on small work areas.
        var scale = Math.Min(1, Math.Min(w / 810, h / 490));
        ContentShell.LayoutTransform = scale < 1 ? new ScaleTransform(scale, scale) : Transform.Identity;

        if (_isFullScreen)
        {
            var fullRect = new RectangleGeometry(new Rect(0, 0, w, h));
            fullRect.Freeze();
            Backdrop.Data = fullRect;
            BackdropStroke.Visibility = Visibility.Collapsed;
            ContentShell.Margin = new Thickness(0);
            ContentShell.Clip = new RectangleGeometry(new Rect(0, 0, w / scale, h / scale));
            return;
        }

        BackdropStroke.Visibility = Visibility.Visible;
        ContentShell.Margin = new Thickness(1);

        // 内缩半个描边宽度，否则 1px 的线有一半画在几何之外、被窗口边缘切掉
        var outer = Rendering.Squircle.Build(new Rect(0.5, 0.5, w - 1, h - 1), 18);
        Backdrop.Data = outer;
        BackdropStroke.Data = outer;
        ContentShell.Clip = Rendering.Squircle.Build(new Rect(0, 0, (w - 2) / scale, (h - 2) / scale), 17 / scale);
    }

    private Rect GetCurrentMonitorWorkAreaDip()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        return WindowCentering.TryGetMonitorWorkAreaDip(hwnd, out var monitorWorkArea, out _, out _)
            && monitorWorkArea.Width > 0 && monitorWorkArea.Height > 0
                ? monitorWorkArea
                : SystemParameters.WorkArea;
    }

    private void ToggleFullScreen() => SetFullScreen(!_isFullScreen);

    private void SetFullScreen(bool enable, Rect? targetBoundsOverride = null)
    {
        if (_isFullScreen == enable) return;

        if (enable)
        {
            var curW = ActualWidth > 1 ? ActualWidth : Width;
            var curH = ActualHeight > 1 ? ActualHeight : Height;
            _restoreBounds = new Rect(Left, Top, curW, curH);

            var target = targetBoundsOverride ?? GetCurrentMonitorWorkAreaDip();
            _isFullScreen = true;
            Left = target.Left;
            Top = target.Top;
            Width = Math.Max(640, target.Width);
            Height = Math.Max(480, target.Height);
        }
        else
        {
            _isFullScreen = false;
            if (_restoreBounds is { } rb && rb.Width >= 520 && rb.Height >= 360)
            {
                Left = rb.Left;
                Top = rb.Top;
                Width = rb.Width;
                Height = rb.Height;
            }
            else
            {
                Width = 810;
                Height = 668;
                FitToWorkArea();
            }
        }

        UpdateFullScreenButtonState();
        EndPageTransition();
        UpdateShape(Width, Height);
        PositionNavActivePill(_activeTab, animate: false);
        RefreshSegmentLabelsAndPosition(animate: false);
    }

    private void UpdateFullScreenButtonState()
    {
        FullScreenButton.Content = _isFullScreen ? "\uE73F" : "\uE740";
        var tip = _isFullScreen
            ? Loc.Settings.ExitFullScreenTooltip
            : Loc.Settings.FullScreenTooltip;
        FullScreenButton.ToolTip = tip;
        AutomationProperties.SetName(FullScreenButton, tip);
        AutomationProperties.SetHelpText(
            FullScreenButton,
            Loc.Pick("Toggle fullscreen mode (F11)", "切换全屏显示 (F11)"));
    }

    /// <summary>
    /// 标题栏拖动与双击全屏。<see cref="Window.DragMove"/> 必须在按下的那一刻调用 ——
    /// 它内部靠 WM_NCLBUTTONDOWN 接管，晚一步（比如在 MouseMove 里）会抛异常。
    /// </summary>
    private void OnTitleBarDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed) return;

        if (e.ClickCount == 2)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }

        if (_isFullScreen) return;

        try { DragMove(); }
        catch (InvalidOperationException) { /* 按键已被释放，忽略 */ }
    }

    /// <summary>
    /// 宽高均不超过窗口**所在显示器**的工作区，避免高 DPI 或小屏竖屏下窗口裁出屏幕外。
    /// SystemParameters.WorkArea 只是主屏的工作区，窗口开在副屏上时按它夹会夹错。
    /// </summary>
    private void FitToWorkArea()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var workArea = WindowCentering.TryGetMonitorWorkAreaDip(hwnd, out var monitorWorkArea, out _, out _)
            && monitorWorkArea.Width > 0 && monitorWorkArea.Height > 0
                ? monitorWorkArea
                : SystemParameters.WorkArea;
        var maxWidth = workArea.Width - Math.Min(60, workArea.Width * 0.04);
        var maxHeight = workArea.Height - Math.Min(60, workArea.Height * 0.04);
        var clamped = false;

        if (maxWidth > 0 && Width > maxWidth)
        {
            Width = maxWidth;
            clamped = true;
        }

        if (maxHeight > 0 && Height > maxHeight)
        {
            Height = maxHeight;
            clamped = true;
        }

        if (clamped)
        {
            Left = Math.Max(workArea.Left, workArea.Left + ((workArea.Width - Width) / 2));
            Top = Math.Max(workArea.Top, workArea.Top + ((workArea.Height - Height) / 2));
        }
    }

    // ================= 导航与页面切换 =================

    private void SwitchToTab(int index, bool animate)
    {
        if (index < 0 || index >= _pages.Length) return;
        CloseHelp();
        _navigationGeneration++;
        var prevIndex = _activeTab;
        var changed = prevIndex != index;
        var shouldSwapAnimate = animate && changed && !MotionPreferences.IsReducedMotion;

        var previousOffset = ContentScroll.VerticalOffset - PageShift.Y;
        StopSmoothScroll();
        var interrupted = _pageSwapActive;
        if (interrupted) EndPageTransition();
        if (shouldSwapAnimate)
        {
            _pageSwapDirection = index > prevIndex ? 1.0 : -1.0;
            if (!interrupted && prevIndex >= 0)
            {
                _leavingIndex = prevIndex;
                _leavingOffset = previousOffset;
                _pages[prevIndex].IsHitTestVisible = false;
                CacheMovingSurface(_pages[prevIndex]);
                KeyboardNavigation.SetTabNavigation(_pages[prevIndex], KeyboardNavigationMode.None);
                LeavingEyebrow.Text = PageEyebrowText.Text;
                LeavingTitle.Text = PageTitle.Text;
                LeavingSubtitle.Text = PageSubtitle.Text;
                HeaderTransitionLayer.Visibility = Visibility.Visible;
            }
        }
        _activeTab = index;
        for (var i = 0; i < _pages.Length; i++)
            _pages[i].Visibility = i == index || i == _leavingIndex ? Visibility.Visible : Visibility.Collapsed;
        Panel.SetZIndex(_pages[index], 1);

        if (_navButtons[index].IsChecked != true)
        {
            var prev = _switchingTab;
            _switchingTab = true;
            _navButtons[index].IsChecked = true;
            _switchingTab = prev;
        }

        var (title, subtitle) = Loc.Settings.PageMeta(index);
        PageEyebrowText.Text = GetPageEyebrow(index);
        PageTitle.Text = title;
        PageSubtitle.Text = subtitle;
        PositionNavActivePill(index, shouldSwapAnimate);

        UpdateResetButton();
        if (changed)
        {
            _resetPageFeedbackTimer.Stop();
            ResetPageFeedbackText.Visibility = Visibility.Collapsed;
            ResetPendingClearConfirm();
        }

        ContentScroll.ScrollToTop();
        ResetPageCardsTransform(_pages[index]);

        if (shouldSwapAnimate)
        {
            CacheMovingSurface(_pages[index]);
            _pageSwapActive = true;
            _pageSwap.SnapTo(_leavingIndex >= 0 ? 0.0 : 0.32);
            _pageSwap.SetTarget(1.0);
            ApplyPageSwapVisuals();
            HookTransitionRender();
        }
        else
        {
            PagesHost.BeginAnimation(OpacityProperty, null);
            PageShift.BeginAnimation(TranslateTransform.YProperty, null);
            PagesHost.Opacity = 1;
            PageShift.Y = 0;
        }

        // 分段选择器在初始 Collapsed 页首次切入时 ActualWidth 刚产生，必须重新定位滑动白胶囊
        if (index == TabGeneral)
        {
            _langSeg?.Select(Loc.Current, animate: false, Dispatcher, () => _isClosed);
            _themeSeg?.Select(_bridge.SurfaceTheme, animate: false, Dispatcher, () => _isClosed);
            _monitorTargetSeg?.Select(_bridge.MonitorTarget, animate: false, Dispatcher, () => _isClosed);
            _islandScaleSeg?.Select(_bridge.IslandScale, animate: false, Dispatcher, () => _isClosed);
            _fullscreenSeg?.Select(_bridge.FullscreenBehavior, animate: false, Dispatcher, () => _isClosed);
            SyncMonitorSelector();
        }
        else if (index == TabModules)
        {
            _clipRetSeg?.Select(_bridge.Config.ClipboardRetention, animate: false, Dispatcher, () => _isClosed);
            _filesRetSeg?.Select(_bridge.Config.FilesRetention, animate: false, Dispatcher, () => _isClosed);
            SyncToolbarLayout();
        }
        else if (index == TabMusic)
        {
            _lyricSeg?.Select(_bridge.Config.LyricTranslation, animate: false, Dispatcher, () => _isClosed);
            SyncLyricActiveSource();
            SyncLyricAutoLatency();
        }
        else if (index == TabAbout)
        {
            _feedbackCategorySeg?.Select(_feedbackCategory, animate: false, Dispatcher, () => _isClosed);
        }

        if (animate && IsLoaded)
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                () =>
                {
                    if (!_isClosed && index == _activeTab) SnapSwitchesInTab(index);
                });
        }
    }

    // No synchronous rasterization. A pair of already constructed pages moves under the
    // viewport clip. Translation/opacity change together without scaling text or reflow.
    private void CacheMovingSurface(FrameworkElement element)
    {
        // A texture is reused by the compositor only while this page is in motion.
        if (RenderCapability.Tier < 0x10000 || !IsVisible) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var w = Math.Max(ContentScroll.ViewportWidth, element.ActualWidth);
        var h = Math.Max(ContentScroll.ViewportHeight, element.ActualHeight);
        if (w * dpi.DpiScaleX > 4096 || h * dpi.DpiScaleY > 4096) return;
        element.CacheMode = new BitmapCache { SnapsToDevicePixels = false };
    }

    private void ApplyPageSwapVisuals()
    {
        var t = Math.Clamp(_pageSwap.Current, 0, 1);
        var dir = _pageSwapDirection;
        var enter = Math.Clamp((t - 0.12) / 0.80, 0, 1);
        var leave = Math.Clamp(1 - t / 0.72, 0, 1);
        var header = Math.Clamp(t * 1.3, 0, 1);
        if (_leavingIndex >= 0)
        {
            _pages[_leavingIndex].Opacity = leave;
            _pageOffsets[_leavingIndex].Y = -_leavingOffset - (1 - leave) * dir * PageSwapShiftDip * .74;
            HeaderTransitionLayer.Opacity = Math.Max(0, 1 - t * 1.9);
            HeaderTransitionShift.Y = -dir * HeaderSwapShiftDip * header;
        }

        _pages[_activeTab].Opacity = enter;
        _pageOffsets[_activeTab].Y = dir * PageSwapShiftDip * (1 - t);
        PageHeaderTitleStack.Opacity = header;
        HeaderContentShift.Y = dir * HeaderSwapShiftDip * (1 - header);
        HorizonShift.X = (dir > 0 ? t : 1 - t) * (PageViewport.ActualWidth + 158) - 210;
        Horizon.Opacity = Math.Sin(t * Math.PI) * .92;
    }

    private void EndPageTransition()
    {
        _pageSwapActive = false;
        _pageSwap.SnapTo(1);
        if (_leavingIndex >= 0)
        {
            var previous = _pages[_leavingIndex];
            previous.Visibility = Visibility.Collapsed;
            previous.CacheMode = null;
            previous.IsHitTestVisible = true;
            previous.ClearValue(KeyboardNavigation.TabNavigationProperty);
            previous.Opacity = 1;
            Panel.SetZIndex(previous, 0);
            _pageOffsets[_leavingIndex].Y = 0;
            _leavingIndex = -1;
        }
        if (_activeTab >= 0)
        {
            _pages[_activeTab].CacheMode = null;
            _pages[_activeTab].Opacity = 1;
            _pageOffsets[_activeTab].Y = 0;
        }
        Horizon.Opacity = 0;
        HeaderTransitionLayer.Visibility = Visibility.Collapsed;
        HeaderTransitionLayer.Opacity = 1;
        HeaderTransitionShift.Y = 0;
        PageHeaderTitleStack.Opacity = 1;
        HeaderContentShift.Y = 0;
        if (_navPillY.IsAtRest) StopTransitionRender();
    }

    private void ApplyNavPillVisuals()
    {
        NavActivePillShift.Y = _navPillY.Current;
        var stretch = _navPillY.IsAtRest
            ? 0.0
            : Math.Min(0.09, Math.Abs(_navPillY.Velocity) / 3600.0);
        NavActivePillScale.ScaleY = 1.0 + stretch;
        NavActivePillScale.ScaleX = 1.0 - (stretch * 0.25);
    }

    private bool _desktopSuspended;
    private bool _renderingSuspended;

    internal void SetDesktopSuspended(bool suspended)
    {
        if (_desktopSuspended == suspended) return;
        _desktopSuspended = suspended;
        SyncRenderingSuspension();
    }

    private void SyncRenderingSuspension()
    {
        if (_isClosed) return;
        var suspended = _desktopSuspended || !IsVisible || WindowState == WindowState.Minimized;
        if (suspended == _renderingSuspended) return;
        _renderingSuspended = suspended;
        if (suspended)
        {
            StopTransitionRender();
            StopSmoothScroll();
        }
        else if (_pageSwapActive || !_navPillY.IsAtRest)
        {
            HookTransitionRender();
        }
    }

    private void HookTransitionRender()
    {
        if (_isClosed || _renderingSuspended || _transitionRenderHooked) return;
        _lastCompositionStamp = TimeSpan.MinValue;
        _transitionLastTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnTransitionRendering;
        _transitionRenderHooked = true;
    }

    private void StopTransitionRender()
    {
        if (!_transitionRenderHooked) return;
        CompositionTarget.Rendering -= OnTransitionRendering;
        _transitionRenderHooked = false;
        _transitionLastTicks = 0;
    }

    private void OnTransitionRendering(object? sender, EventArgs e)
    {
        if (!_transitionRenderHooked) return;
        if (_isClosed)
        {
            StopTransitionRender();
            return;
        }

        if (e is RenderingEventArgs frame)
        {
            if (frame.RenderingTime == _lastCompositionStamp) return;
            _lastCompositionStamp = frame.RenderingTime;
        }
        var now = Stopwatch.GetTimestamp();
        var dt = _transitionLastTicks > 0
            ? (double)(now - _transitionLastTicks) / Stopwatch.Frequency
            : 1.0 / 120.0;
        _transitionLastTicks = now;
        dt = Math.Clamp(dt, 1.0 / 240.0, 0.05);

        StepTransitionSprings(dt);
    }

    private void StepTransitionSprings(double dt)
    {
        if (MotionPreferences.IsReducedMotion)
        {
            FinishMotion();
            return;
        }

        var navMoving = !_navPillY.IsAtRest;
        if (navMoving)
        {
            _navPillY.Update(dt);
            ApplyNavPillVisuals();
        }

        if (_pageSwapActive)
        {
            _pageSwap.Update(dt);
            if (_pageSwap.IsAtRest)
            {
                EndPageTransition();
            }
            else
            {
                ApplyPageSwapVisuals();
            }
        }

        if (!_pageSwapActive && _navPillY.IsAtRest)
        {
            ApplyNavPillVisuals();
            StopTransitionRender();
        }
    }

    // ================= 读取与双向同步配置 =================

    private void LoadFromConfig()
    {
        var c = _bridge.Config;

        DotModeBox.IsChecked = c.DotMode;
        HoverAutoExpandBox.IsChecked = c.HoverAutoExpand;
        MediaEnabledBox.IsChecked = c.MediaEnabled;
        AgyQuotaBox.IsChecked = _bridge.IsProviderEnabled(AgyQuotaProviderId);
        AirPodsModuleBox.IsChecked = c.AirPodsEnabled;
        ShelfModuleBox.IsChecked = c.ShelfEnabled;

        PulseBox.IsChecked = c.PulseEnabled;
        EarDetectionBox.IsChecked = c.AirPodsEarDetection;
        IgnoreBrowserMediaBox.IsChecked = _bridge.IgnoreBrowserMedia;
        BackgroundMusicOrbBox.IsChecked = _bridge.BackgroundMusicOrbEnabled;
        LyricsBox.IsChecked = c.LyricsEnabled;
        LyricsAmllBox.IsChecked = c.LyricsUseAmllTtml;
        LyricsLrclibBox.IsChecked = c.LyricsUseLrclib;
        LyricAutoLatencyBox.IsChecked = c.LyricAutoLatencyEnabled;
        WeatherBox.IsChecked = c.WeatherEnabled;

        var clampedOffset = Math.Clamp(c.LyricOffsetMs, -1000, 1000);
        var clampedHeadphoneOffset = Math.Clamp(c.LyricOffsetHeadphoneMs, -1000, 1000);
        _syncingOffset = true;
        LyricOffsetSlider.Value = clampedOffset;
        LyricOffsetBox.Text = clampedOffset.ToString();
        LyricOffsetHeadphoneSlider.Value = clampedHeadphoneOffset;
        LyricOffsetHeadphoneBox.Text = clampedHeadphoneOffset.ToString();
        _syncingOffset = false;
        UpdateLyricOffsetHeadphoneResetVisibility(clampedHeadphoneOffset);
        SyncTrackLyricOffset(forceFields: true);

        BuildSegmentStrips();
        _langSeg?.Select(Loc.Current, animate: false, Dispatcher, () => _isClosed);
        _themeSeg?.Select(_bridge.SurfaceTheme, animate: false, Dispatcher, () => _isClosed);
        _monitorTargetSeg?.Select(_bridge.MonitorTarget, animate: false, Dispatcher, () => _isClosed);
        _islandScaleSeg?.Select(_bridge.IslandScale, animate: false, Dispatcher, () => _isClosed);
        _fullscreenSeg?.Select(_bridge.FullscreenBehavior, animate: false, Dispatcher, () => _isClosed);
        _clipRetSeg?.Select(c.ClipboardRetention, animate: false, Dispatcher, () => _isClosed);
        _filesRetSeg?.Select(c.FilesRetention, animate: false, Dispatcher, () => _isClosed);
        _lyricSeg?.Select(c.LyricTranslation, animate: false, Dispatcher, () => _isClosed);
        SyncMonitorSelector();

        LatBox.Text = Fmt(c.Latitude);
        LonBox.Text = Fmt(c.Longitude);
        RegionBox.Text = c.WeatherRegion ?? "";

        AutoStartBox.IsChecked = _bridge.AutoStartEnabled();
        StartMenuBox.IsChecked = _bridge.StartMenuRegistered();
        AutoCheckUpdatesBox.IsChecked = _bridge.AutoCheckUpdates;

        ShowHotkey(HotkeyKind.Expand);
        ShowHotkey(HotkeyKind.Dot);

        SyncAgyAliases();
        SyncAgySyncRow();
        SyncUpdateCard(_bridge.UpdateSnapshot);
        BuildProviderList();
        SyncToolbarLayout(forceRebuild: true);
        SyncLyricActiveSource();
        SyncLyricAutoLatency();
        UpdateDependentStates();
    }

    private void OnBridgeChanged()
    {
        if (_isClosed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnBridgeChanged);
            return;
        }

        if (_isClosed || _loading || _syncingFromBridge) return;
        SyncFromBridgeCore();
    }

    private void SyncFromBridgeCore(bool forceFields = false)
    {
        if (_isClosed || _syncingFromBridge) return;

        _syncingFromBridge = true;
        _loading = true;
        _syncingOffset = true;
        try
        {
            var c = _bridge.Config;
            DotModeBox.IsChecked = c.DotMode;
            HoverAutoExpandBox.IsChecked = c.HoverAutoExpand;
            MediaEnabledBox.IsChecked = c.MediaEnabled;
            AgyQuotaBox.IsChecked = _bridge.IsProviderEnabled(AgyQuotaProviderId);
            AirPodsModuleBox.IsChecked = c.AirPodsEnabled;
            ShelfModuleBox.IsChecked = c.ShelfEnabled;

            PulseBox.IsChecked = c.PulseEnabled;
            EarDetectionBox.IsChecked = c.AirPodsEarDetection;
            IgnoreBrowserMediaBox.IsChecked = _bridge.IgnoreBrowserMedia;
            BackgroundMusicOrbBox.IsChecked = _bridge.BackgroundMusicOrbEnabled;
            LyricsBox.IsChecked = c.LyricsEnabled;
            LyricsAmllBox.IsChecked = c.LyricsUseAmllTtml;
            LyricsLrclibBox.IsChecked = c.LyricsUseLrclib;
            LyricAutoLatencyBox.IsChecked = c.LyricAutoLatencyEnabled;
            WeatherBox.IsChecked = c.WeatherEnabled;

            var clampedOffset = Math.Clamp(c.LyricOffsetMs, -1000, 1000);
            if (forceFields || !LyricOffsetBox.IsKeyboardFocusWithin)
            {
                LyricOffsetSlider.Value = clampedOffset;
                LyricOffsetBox.Text = clampedOffset.ToString();
            }

            var clampedHeadphoneOffset = Math.Clamp(c.LyricOffsetHeadphoneMs, -1000, 1000);
            if (forceFields || !LyricOffsetHeadphoneBox.IsKeyboardFocusWithin)
            {
                LyricOffsetHeadphoneSlider.Value = clampedHeadphoneOffset;
                LyricOffsetHeadphoneBox.Text = clampedHeadphoneOffset.ToString();
                UpdateLyricOffsetHeadphoneResetVisibility(clampedHeadphoneOffset);
            }
            SyncTrackLyricOffset(forceFields);

            if (_langSeg is not null && _langSeg.Current != Loc.Current)
            {
                _langSeg.Select(Loc.Current, animate: _activeTab == TabGeneral && IsLoaded, Dispatcher, () => _isClosed);
            }

            var surfaceTheme = _bridge.SurfaceTheme;
            if (_themeSeg is not null && _themeSeg.Current != surfaceTheme)
            {
                _themeSeg.Select(surfaceTheme, animate: _activeTab == TabGeneral && IsLoaded, Dispatcher, () => _isClosed);
            }

            var monitorTarget = _bridge.MonitorTarget;
            if (_monitorTargetSeg is not null && _monitorTargetSeg.Current != monitorTarget)
            {
                _monitorTargetSeg.Select(monitorTarget, animate: _activeTab == TabGeneral && IsLoaded, Dispatcher, () => _isClosed);
            }

            var islandScale = _bridge.IslandScale;
            if (_islandScaleSeg is not null && _islandScaleSeg.Current != islandScale)
            {
                _islandScaleSeg.Select(islandScale, animate: _activeTab == TabGeneral && IsLoaded, Dispatcher, () => _isClosed);
            }

            var fullscreenBehavior = _bridge.FullscreenBehavior;
            if (_fullscreenSeg is not null && _fullscreenSeg.Current != fullscreenBehavior)
            {
                _fullscreenSeg.Select(fullscreenBehavior, animate: _activeTab == TabGeneral && IsLoaded, Dispatcher, () => _isClosed);
            }

            SyncMonitorSelector();

            if (_clipRetSeg is not null && _clipRetSeg.Current != c.ClipboardRetention)
            {
                _clipRetSeg.Select(c.ClipboardRetention, animate: _activeTab == TabModules && IsLoaded, Dispatcher, () => _isClosed);
            }

            if (_filesRetSeg is not null && _filesRetSeg.Current != c.FilesRetention)
            {
                _filesRetSeg.Select(c.FilesRetention, animate: _activeTab == TabModules && IsLoaded, Dispatcher, () => _isClosed);
            }

            if (_lyricSeg is not null && _lyricSeg.Current != c.LyricTranslation)
            {
                _lyricSeg.Select(c.LyricTranslation, animate: _activeTab == TabMusic && IsLoaded, Dispatcher, () => _isClosed);
            }

            var preserveCoordDraft = !forceFields
                && (LatBox.IsKeyboardFocusWithin
                    || LonBox.IsKeyboardFocusWithin
                    || HasPendingCoordinateDraft(LatBox.Text, LonBox.Text));
            if (!preserveCoordDraft)
            {
                LatBox.Text = Fmt(c.Latitude);
                LonBox.Text = Fmt(c.Longitude);
            }
            if (forceFields || !RegionBox.IsKeyboardFocusWithin) RegionBox.Text = c.WeatherRegion ?? "";

            AutoStartBox.IsChecked = _bridge.AutoStartEnabled();
            StartMenuBox.IsChecked = _bridge.StartMenuRegistered();
            AutoCheckUpdatesBox.IsChecked = _bridge.AutoCheckUpdates;

            RefreshHotkeyIfIdle(HotkeyKind.Expand);
            RefreshHotkeyIfIdle(HotkeyKind.Dot);

            foreach (var (id, _, box, _) in _providerBoxes)
            {
                box.IsChecked = _bridge.IsProviderEnabled(id);
            }

            SyncAgyAliases();
            SyncLivePreviewIsland(animate: IsLoaded && _activeTab == TabGeneral);
            SyncAgySyncRow();
            SyncUpdateCard(_bridge.UpdateSnapshot);
            SyncToolbarLayout();
            SyncLyricActiveSource();
            SyncLyricAutoLatency();
            UpdateDependentStates();
            SyncCustomRetentionControls(forceText: forceFields);
        }
        finally
        {
            _syncingOffset = false;
            _loading = false;
            _syncingFromBridge = false;
        }
    }

    private void OnLanguageChanged(UiLanguage _)
    {
        if (_isClosed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosed) ApplyLocalization(animateSegments: true);
            });
            return;
        }

        ApplyLocalization(animateSegments: true);
    }

    /// <summary>即时刷新窗口全部文案与全部分段选择器白胶囊尺寸/位置（无重启、无闪烁）。</summary>
    internal void ApplyLocalization(bool animateSegments = false)
    {
        if (_isClosed) return;

        Title = Loc.Settings.WindowTitle;
        BrandSubtitleText.Text = Loc.Settings.BrandSubtitle;
        NavGeneral.Content = Loc.Settings.NavGeneral;
        NavModules.Content = Loc.Settings.NavModules;
        NavMusic.Content = Loc.Settings.NavMusic;
        NavPlugins.Content = Loc.Settings.NavPlugins;
        NavHotkeys.Content = Loc.Settings.NavHotkeys;
        NavAbout.Content = Loc.Settings.NavAbout;

        ResetAllButtonText.Text = Loc.Settings.ResetAllButton;
        ResetAllConfirmButton.Content = Loc.Settings.ResetAllConfirm;
        ResetAllCancelButton.Content = Loc.Settings.ResetAllCancel;
        RetrySaveButton.Content = Loc.Settings.RetrySave;
        AutomationProperties.SetName(RetrySaveButton, Loc.Settings.RetrySave);
        UpdateSaveFeedback();
        LocalizeDrawers();
        if (ResetPageFeedbackText.Visibility == Visibility.Visible)
        {
            ResetPageFeedbackText.Text = _resetPageSucceeded ? Loc.Settings.ResetPageDone : Loc.Settings.ResetFailed;
        }
        MinimizeButton.ToolTip = Loc.Settings.MinimizeTooltip;
        UpdateFullScreenButtonState();
        CloseButton.ToolTip = Loc.Settings.CloseTooltipWithKey;

        var (pageTitle, pageSubtitle) = Loc.Settings.PageMeta(_activeTab);
        PageTitle.Text = pageTitle;
        PageSubtitle.Text = pageSubtitle;

        // Page 1: 通用与外观
        SectionGeneralAppearance.Text = Loc.Settings.SectionShapePosition;
        LanguageLabelText.Text = Loc.Settings.LanguageLabel;
        LanguageHintText.Text = Loc.Settings.LanguageHint;
        SurfaceThemeLabelText.Text = Loc.Settings.SurfaceThemeLabel;
        SurfaceThemeHintText.Text = Loc.Settings.SurfaceThemeHint;
        DotModeBox.Content = Loc.Settings.DotModeLabel;
        DotModeHintText.Text = Loc.Settings.DotModeCardHint;
        HoverAutoExpandBox.Content = Loc.Settings.HoverAutoExpandLabel;
        HoverAutoExpandHintText.Text = Loc.Settings.HoverAutoExpandCardHint;
        ResetPositionLabelText.Text = Loc.Settings.ResetPositionLabel;
        ResetPositionHintText.Text = Loc.Settings.ResetPositionHint;
        ResetPositionButtonText.Text = Loc.Settings.ResetPositionButton;
        SectionDisplayBehaviorText.Text = Loc.Settings.SectionDisplayBehavior;
        MonitorTargetLabelText.Text = Loc.Settings.MonitorTargetLabel;
        MonitorTargetHintText.Text = Loc.Settings.MonitorTargetHint;
        MonitorSelectLabelText.Text = Loc.Settings.MonitorSelectLabel;
        MonitorSelectHintText.Text = Loc.Settings.MonitorSelectHint;
        MonitorSingleDisplayHintText.Text = Loc.Settings.MonitorSingleDisplayHint;
        IslandScaleLabelText.Text = Loc.Settings.IslandScaleLabel;
        IslandScaleHintText.Text = Loc.Settings.IslandScaleHint;
        FullscreenBehaviorLabelText.Text = Loc.Settings.FullscreenBehaviorLabel;
        FullscreenBehaviorHintText.Text = Loc.Settings.FullscreenBehaviorHint;
        SyncMonitorSelector();
        SectionGeneralSystem.Text = Loc.Settings.SectionSystemIntegration;
        AutoStartBox.Content = Loc.Settings.AutoStartLabel;
        AutoStartHintText.Text = Loc.Settings.AutoStartCardHint;
        StartMenuBox.Content = Loc.Settings.StartMenuLabel;
        StartMenuHintText.Text = Loc.Settings.StartMenuCardHint;

        // Page 2: 功能模块
        SectionCoreModulesText.Text = Loc.Settings.SectionCoreModules;
        ModuleMediaLabelText.Text = Loc.Settings.ModuleMediaLabel;
        ModuleMediaHintText.Text = Loc.Settings.ModuleMediaHint;
        ModuleAgyQuotaLabelText.Text = Loc.Settings.ModuleAgyQuotaLabel;
        ModuleAgyQuotaHintText.Text = Loc.Settings.ModuleAgyQuotaHint;
        AgyAliasesTitleText.Text = Loc.Settings.AgyAccountsTitle(_agyVisibleRealCount);
        AgyAliasesHintText.Text = Loc.Settings.AgyAliasesHint;
        foreach (var (_, index, prefixLabel, box, placeholder, removeBtn, activeBadge) in _agyAliasInputs)
        {
            var acctLabel = Loc.Island.AgyAccountShort(index);
            prefixLabel.Text = acctLabel;
            placeholder.Text = Loc.Settings.AgyAliasesPlaceholder;
            AutomationProperties.SetName(
                box,
                Loc.Pick($"Short alias for {acctLabel}", $"{acctLabel} 短别名"));
            AutomationProperties.SetHelpText(box, Loc.Settings.AgyAliasesHint);
            if (removeBtn is not null)
            {
                removeBtn.ToolTip = Loc.Settings.AgyAccountRemoveTooltip;
                AutomationProperties.SetName(
                    removeBtn,
                    Loc.Pick($"Remove {acctLabel}", $"移除 {acctLabel}"));
                AutomationProperties.SetHelpText(removeBtn, Loc.Settings.AgyAccountRemoveTooltip);
            }
            if (activeBadge is not null) activeBadge.Text = Loc.Settings.AgyAccountActiveBadge;
        }
        AgyRestoreHiddenButton.Content = Loc.Settings.AgyRestoreHiddenButton;
        _agyHiddenChipsSignature = string.Empty;
        SyncAgyHiddenRestoreRow();
        SyncAgySyncRow();
        ModuleWeatherLabelText.Text = Loc.Settings.ModuleWeatherLabel;
        ModuleWeatherBadgeText.Text = Loc.Settings.BadgeLocationNetwork;
        ModuleWeatherHintText.Text = Loc.Settings.WeatherCardHint;
        ModuleAirPodsLabelText.Text = Loc.Settings.ModuleAirPodsLabel;
        ModuleAirPodsHintText.Text = Loc.Settings.ModuleAirPodsHint;
        ModuleShelfLabelText.Text = Loc.Settings.ModuleShelfLabel;
        ModuleShelfHintText.Text = Loc.Settings.ModuleShelfHint;
        ClipboardRetentionLabelText.Text = Loc.Settings.ClipboardRetentionLabel;
        FilesRetentionLabelText.Text = Loc.Settings.FilesRetentionLabel;
        ClipCustomRetentionHintText.Text = Loc.Settings.CustomRetentionHint;
        FilesCustomRetentionHintText.Text = Loc.Settings.CustomRetentionHint;
        ClipCustomUnitButton.ToolTip = Loc.Settings.RetentionUnitToggleTooltip;
        FilesCustomUnitButton.ToolTip = Loc.Settings.RetentionUnitToggleTooltip;
        SyncCustomRetentionControls(forceText: false);
        foreach (var (id, fallback, box, labelText) in _providerBoxes)
        {
            var localizedLabel = Loc.ProviderLabel(id, fallback);
            labelText.Text = localizedLabel;
            AutomationProperties.SetName(box, localizedLabel);
            AutomationProperties.SetHelpText(box, Loc.Settings.EventsHint);
        }
        ToolbarResetOrderButton.Content = Loc.Settings.ToolbarResetOrderButton;
        ToolbarLayoutHintText.Text = Loc.Settings.ToolbarLayoutHint;
        ToolbarAllHiddenNoticeText.Text = Loc.Settings.ToolbarAllHiddenNotice;
        SyncToolbarLayout();

        // Page 3: 音乐与歌词
        MediaDisabledBannerText.Text = Loc.Settings.MediaDisabledBannerText;
        EnableMediaQuickButton.Content = Loc.Settings.EnableNowButton;
        SectionPlaybackText.Text = Loc.Settings.SectionPlaybackHeadphones;
        PulseBox.Content = Loc.Settings.PulseLabel;
        PulseHintText.Text = Loc.Settings.PulseCardHint;
        EarDetectionBox.Content = Loc.Settings.EarDetectionShortLabel;
        IgnoreBrowserMediaBox.Content = Loc.Settings.IgnoreBrowserMediaLabel;
        IgnoreBrowserMediaHintText.Text = Loc.Settings.IgnoreBrowserMediaHint;
        BackgroundMusicOrbBox.Content = Loc.Settings.BackgroundMusicOrbLabel;
        BackgroundMusicOrbHintText.Text = Loc.Settings.BackgroundMusicOrbHint;
        LyricsLabelText.Text = Loc.Settings.LyricsLabel;
        LyricsBadgeText.Text = Loc.Settings.BadgeNetwork;
        LyricsHintText.Text = Loc.Settings.LyricsCardHint;
        LyricsAmllBox.Content = Loc.Settings.LyricsAmllLabel;
        LyricsAmllHintText.Text = Loc.Settings.LyricsAmllHint;
        LyricsLrclibBox.Content = Loc.Settings.LyricsLrclibLabel;
        LyricsLrclibHintText.Text = Loc.Settings.LyricsLrclibHint;
        LyricTranslationLabelText.Text = Loc.Settings.LyricTranslationShortLabel;
        LyricTranslationHintText.Text = Loc.Settings.LyricTranslationCardHint;
        LyricTimingTipBodyText.Text = Loc.Settings.LyricTimingTipBody;
        LyricAutoLatencyBox.Content = Loc.Settings.LyricAutoLatencyLabel;
        LyricAutoLatencyHintText.Text = Loc.Settings.LyricAutoLatencyHint;
        LyricOffsetLabelText.Text = Loc.Settings.LyricOffsetShortLabel;
        LyricOffsetHeadphoneLabelText.Text = Loc.Settings.LyricOffsetHeadphoneLabel;
        LyricOffsetHeadphoneResetButton.Content = Loc.Settings.LyricOffsetHeadphoneResetButton;
        LyricOffsetHeadphoneResetButton.ToolTip = Loc.Settings.LyricOffsetHeadphoneResetTooltip;
        LyricOffsetTrackLabelText.Text = Loc.Settings.LyricOffsetTrackLabel;
        LyricOffsetTrackResetButton.Content = Loc.Settings.LyricOffsetHeadphoneResetButton;
        LyricOffsetTrackResetButton.ToolTip = Loc.Settings.LyricOffsetTrackResetTooltip;
        LyricOffsetTrackClearAllButton.Content = Loc.Settings.LyricOffsetTrackClearAllButton;
        LyricOffsetTrackClearAllButton.ToolTip = Loc.Settings.LyricOffsetTrackClearAllTooltip;
        SyncTrackLyricOffset(forceFields: false);
        SyncLyricActiveSource();
        SyncLyricAutoLatency();
        NetEaseGuideCardTitleText.Text = Loc.Settings.NetEaseGuideCardTitle;
        NetEaseGuideCardHintText.Text = Loc.Settings.NetEaseGuideCardHint;
        OpenNetEaseGuideButtonText.Text = Loc.Settings.NetEaseGuideOpenButton;

        // Page 4: 天气与位置
        ManualLocationHintText.Text = Loc.Settings.ManualLocationHint;
        LatLabelText.Text = Loc.Settings.LatitudeLabel;
        LonLabelText.Text = Loc.Settings.LongitudeLabel;
        DetectButton.Content = Loc.Settings.DetectCurrentButton;
        RegionLabelText.Text = Loc.Settings.RegionLabel;
        RegionCardHintText.Text = Loc.Settings.RegionCardHint;

        // Page 5: 全局热键
        SectionHotkeysText.Text = Loc.Settings.SectionHotkeyBindings;
        HotkeysCardHintText.Text = Loc.Settings.HotkeysCardHint;
        ExpandHotkeyLabelText.Text = Loc.Settings.HotkeyExpandLabel;
        ExpandHotkeyBox.ToolTip = Loc.Settings.HotkeyBoxTooltip;
        DotHotkeyLabelText.Text = Loc.Settings.HotkeyDotLabel;
        DotHotkeyBox.ToolTip = Loc.Settings.HotkeyBoxTooltip;

        if (_awaitingTest != HotkeyKind.Expand) ShowHotkey(HotkeyKind.Expand);
        if (_awaitingTest != HotkeyKind.Dot) ShowHotkey(HotkeyKind.Dot);

        // Page 6: 关于 Shima
        AboutVersionText.Text = Loc.Settings.AboutVersion;
        AboutHeroSubtitleText.Text = Loc.Settings.BrandSubtitle;
        AutoCheckUpdatesLabelText.Text = Loc.Settings.AboutAutoCheckLabel;
        AutoCheckUpdatesHintText.Text = Loc.Settings.AboutAutoCheckHint;
        UpdatePreviewButton.Content = Loc.Settings.AboutPreviewAnimButton;
        UpdateNowButton.Content = Loc.Settings.AboutUpdateNowButton;
        UpdateReleasePageButton.Content = Loc.Settings.AboutOpenReleaseButton;
        UpdateCancelButton.Content = Loc.Settings.AboutCancelDownloadButton;
        UpdateSkipButton.Content = Loc.Settings.AboutSkipVersionButton;
        SyncUpdateCard(_currentUpdateSnapshot);
        FeedbackSectionTitleText.Text = Loc.Settings.FeedbackSectionTitle;
        FeedbackHintText.Text = Loc.Settings.FeedbackHint;
        FeedbackMessagePlaceholderText.Text = Loc.Settings.FeedbackMessagePlaceholder;
        FeedbackContactPlaceholderText.Text = Loc.Settings.FeedbackContactPlaceholder;
        FeedbackIncludeEnvLabelText.Text = Loc.Settings.FeedbackIncludeEnvLabel;
        FeedbackIncludeEnvHintText.Text = Loc.Settings.FeedbackIncludeEnvHint(FeedbackService.BuildEnvironmentPreviewLabel());
        FeedbackSubmitButton.Content = _feedbackSubmitting
            ? Loc.Settings.FeedbackSubmittingButton
            : Loc.Settings.FeedbackSubmitButton;
        SyncFeedbackInputState();
        RenderFeedbackStatus();
        AboutAuthorCopyrightText.Text = Loc.Settings.AboutAuthorCopyright;
        AboutContributorsCreditText.Text = Loc.Settings.AboutContributorsCredit;
        AboutPrivacyPromiseText.Text = Loc.Settings.AboutPrivacyPromise;
        DataPrivacyHintText.Text = Loc.Settings.DataPrivacyHint;
        LocalDataSizeLabelText.Text = Loc.Settings.LocalDataSizeLabel;
        ConfigTransferLabelText.Text = Loc.Settings.ConfigTransferLabel;
        ConfigTransferHintText.Text = Loc.Settings.ConfigTransferHint;
        OpenConfigFolderButton.Content = Loc.Settings.OpenFolderButton;
        OpenConfigFolderButton.ToolTip = Loc.Settings.OpenFolderTooltip;
        ExportConfigButton.Content = Loc.Settings.ExportConfigButton;
        ExportShareableButton.Content = Loc.Settings.ExportShareableButton;
        ImportConfigButton.Content = Loc.Settings.ImportConfigButton;
        UpdateClearButtonsVisuals();
        RenderLocalDataUsage();
        if (DataClearFeedbackText.Visibility == Visibility.Visible)
        {
            if (_lastClearFailed)
                DataClearFeedbackText.Text = Loc.Settings.ClearDataFailed;
            else if (_lastClearedFeedbackTarget is { } lastCleared)
                DataClearFeedbackText.Text = ClearDoneText(lastCleared);
        }
        AboutMyRepoButtonText.Text = Loc.Settings.AboutLinkMyRepo;
        AboutWebsiteButtonText.Text = Loc.Settings.AboutLinkWebsite;
        AboutLicenseButtonText.Text = Loc.Settings.AboutLinkLicense;

        PageEyebrowText.Text = GetPageEyebrow(_activeTab);
        SyncLivePreviewIsland(animate: false);
        UpdateDependentStates();
        SyncAccessibilityMetadata();
        RefreshSegmentLabelsAndPosition(animateSegments);
    }

    /// <summary>同步全部静态可交互控件与分段条组的 UIA 名称及提示（随中英切换实时更新）。</summary>
    private void SyncAccessibilityMetadata()
    {
        AutomationProperties.SetName(this, Loc.Settings.WindowTitle);

        for (var i = 0; i < _navButtons.Length; i++)
        {
            var (metaTitle, metaSub) = Loc.Settings.PageMeta(i);
            AutomationProperties.SetName(_navButtons[i], _navButtons[i].Content as string ?? metaTitle);
            AutomationProperties.SetHelpText(_navButtons[i], metaSub);
        }

        AutomationProperties.SetName(ResetAllButton, Loc.Settings.ResetAllButton);
        AutomationProperties.SetHelpText(
            ResetAllButton,
            Loc.Pick("Restore all settings across every page to defaults", "将全部页面的设置恢复为默认值"));
        AutomationProperties.SetName(ResetAllConfirmButton, Loc.Settings.ResetAllConfirm);
        AutomationProperties.SetName(ResetAllCancelButton, Loc.Settings.ResetAllCancel);
        UpdateResetButton();
        AutomationProperties.SetName(MinimizeButton, Loc.Settings.MinimizeTooltip);
        AutomationProperties.SetHelpText(
            MinimizeButton,
            Loc.Pick("Minimize settings window to taskbar", "最小化设置窗口到任务栏"));
        AutomationProperties.SetName(CloseButton, Loc.Settings.CloseTooltipWithKey);
        AutomationProperties.SetHelpText(
            CloseButton,
            Loc.Pick("Close settings window (Esc)", "关闭设置窗口 (Esc)"));

        // Page 1: 通用与外观
        AutomationProperties.SetName(
            LivePreviewStage,
            Loc.Pick("Interactive island preview", "灵动岛实时互动预览"));
        AutomationProperties.SetHelpText(
            LivePreviewStage,
            Loc.Pick("Click or press Enter to trigger the preview island bounce", "点击或按回车触发预览岛呼吸动画"));
        _langSeg?.SetAccessibility(Loc.Settings.LanguageLabel, Loc.Settings.LanguageHint);
        _themeSeg?.SetAccessibility(Loc.Settings.SurfaceThemeLabel, Loc.Settings.SurfaceThemeHint);
        AutomationProperties.SetName(DotModeBox, Loc.Settings.DotModeLabel);
        AutomationProperties.SetHelpText(DotModeBox, Loc.Settings.DotModeCardHint);
        AutomationProperties.SetName(HoverAutoExpandBox, Loc.Settings.HoverAutoExpandLabel);
        AutomationProperties.SetHelpText(HoverAutoExpandBox, Loc.Settings.HoverAutoExpandCardHint);
        AutomationProperties.SetName(ResetPositionButton, Loc.Settings.ResetPositionButton);
        AutomationProperties.SetHelpText(ResetPositionButton, Loc.Settings.ResetPositionHint);
        _monitorTargetSeg?.SetAccessibility(Loc.Settings.MonitorTargetLabel, Loc.Settings.MonitorTargetHint);
        AutomationProperties.SetName(MonitorSelectCombo, Loc.Settings.MonitorSelectLabel);
        AutomationProperties.SetHelpText(MonitorSelectCombo, Loc.Settings.MonitorSelectHint);
        _islandScaleSeg?.SetAccessibility(Loc.Settings.IslandScaleLabel, Loc.Settings.IslandScaleHint);
        _fullscreenSeg?.SetAccessibility(Loc.Settings.FullscreenBehaviorLabel, Loc.Settings.FullscreenBehaviorHint);
        AutomationProperties.SetName(AutoStartBox, Loc.Settings.AutoStartLabel);
        AutomationProperties.SetHelpText(AutoStartBox, Loc.Settings.AutoStartCardHint);
        AutomationProperties.SetName(StartMenuBox, Loc.Settings.StartMenuLabel);
        AutomationProperties.SetHelpText(StartMenuBox, Loc.Settings.StartMenuCardHint);

        // Page 2: 功能模块
        AutomationProperties.SetName(MediaEnabledBox, Loc.Settings.ModuleMediaLabel);
        AutomationProperties.SetHelpText(MediaEnabledBox, Loc.Settings.ModuleMediaHint);
        AutomationProperties.SetName(AgyQuotaBox, Loc.Settings.ModuleAgyQuotaLabel);
        AutomationProperties.SetHelpText(AgyQuotaBox, Loc.Settings.ModuleAgyQuotaHint);
        AutomationProperties.SetName(AgyRestoreHiddenButton, Loc.Settings.AgyRestoreHiddenButton);
        AutomationProperties.SetHelpText(
            AgyRestoreHiddenButton,
            Loc.Pick("Restore all removed AGY accounts", "恢复全部已移除的 AGY 账号"));
        AutomationProperties.SetName(AgySyncToolButton, Loc.Settings.AgySyncToolButton);
        AutomationProperties.SetHelpText(
            AgySyncToolButton,
            Loc.Pick("Open standalone AGY quota sync tool", "打开独立额度同步组件页面"));
        AutomationProperties.SetName(WeatherBox, Loc.Settings.ModuleWeatherLabel);
        AutomationProperties.SetHelpText(WeatherBox, $"{Loc.Settings.BadgeLocationNetwork} · {Loc.Settings.WeatherCardHint}");
        AutomationProperties.SetName(AirPodsModuleBox, Loc.Settings.ModuleAirPodsLabel);
        AutomationProperties.SetHelpText(AirPodsModuleBox, Loc.Settings.ModuleAirPodsHint);
        AutomationProperties.SetName(ShelfModuleBox, Loc.Settings.ModuleShelfLabel);
        AutomationProperties.SetHelpText(ShelfModuleBox, Loc.Settings.ModuleShelfHint);
        _clipRetSeg?.SetAccessibility(Loc.Settings.ClipboardRetentionLabel, Loc.Settings.CustomRetentionHint);
        AutomationProperties.SetName(
            ClipCustomRetentionBox,
            Loc.Pick("Custom clipboard retention duration", "剪贴板自定义留存时长"));
        AutomationProperties.SetHelpText(ClipCustomRetentionBox, Loc.Settings.CustomRetentionHint);
        _filesRetSeg?.SetAccessibility(Loc.Settings.FilesRetentionLabel, Loc.Settings.CustomRetentionHint);
        AutomationProperties.SetName(
            FilesCustomRetentionBox,
            Loc.Pick("Custom file shelf retention duration", "文件板自定义留存时长"));
        AutomationProperties.SetHelpText(FilesCustomRetentionBox, Loc.Settings.CustomRetentionHint);
        AutomationProperties.SetName(ToolbarResetOrderButton, Loc.Settings.ToolbarResetOrderButton);
        AutomationProperties.SetHelpText(ToolbarResetOrderButton, Loc.Settings.ToolbarLayoutHint);

        // Page 3: 音乐与歌词
        AutomationProperties.SetName(EnableMediaQuickButton, Loc.Settings.EnableNowButton);
        AutomationProperties.SetHelpText(EnableMediaQuickButton, Loc.Settings.MediaDisabledBannerText);
        AutomationProperties.SetName(PulseBox, Loc.Settings.PulseLabel);
        AutomationProperties.SetHelpText(PulseBox, Loc.Settings.PulseCardHint);
        AutomationProperties.SetName(EarDetectionBox, Loc.Settings.EarDetectionShortLabel);
        AutomationProperties.SetHelpText(EarDetectionBox, EarDetectionHint.Text);
        AutomationProperties.SetName(IgnoreBrowserMediaBox, Loc.Settings.IgnoreBrowserMediaLabel);
        AutomationProperties.SetHelpText(IgnoreBrowserMediaBox, Loc.Settings.IgnoreBrowserMediaHint);
        AutomationProperties.SetName(BackgroundMusicOrbBox, Loc.Settings.BackgroundMusicOrbLabel);
        AutomationProperties.SetHelpText(BackgroundMusicOrbBox, Loc.Settings.BackgroundMusicOrbHint);
        AutomationProperties.SetName(LyricsBox, Loc.Settings.LyricsLabel);
        AutomationProperties.SetHelpText(LyricsBox, $"{Loc.Settings.BadgeNetwork} · {Loc.Settings.LyricsCardHint}");
        AutomationProperties.SetName(LyricActiveSourceText, LyricActiveSourceText.Text);
        AutomationProperties.SetHelpText(LyricActiveSourceText, Loc.Settings.LyricsCardHint);
        AutomationProperties.SetName(LyricsAmllBox, Loc.Settings.LyricsAmllLabel);
        AutomationProperties.SetHelpText(LyricsAmllBox, Loc.Settings.LyricsAmllHint);
        AutomationProperties.SetName(LyricsLrclibBox, Loc.Settings.LyricsLrclibLabel);
        AutomationProperties.SetHelpText(LyricsLrclibBox, Loc.Settings.LyricsLrclibHint);
        _lyricSeg?.SetAccessibility(Loc.Settings.LyricTranslationShortLabel, Loc.Settings.LyricTranslationCardHint);
        AutomationProperties.SetName(LyricAutoLatencyBox, Loc.Settings.LyricAutoLatencyLabel);
        AutomationProperties.SetHelpText(LyricAutoLatencyBox, Loc.Settings.LyricAutoLatencyHint);
        var activeOffsetHint = _bridge.LyricAutoLatencyEnabled
            ? Loc.Settings.LyricOffsetCardHint
            : Loc.Settings.LyricOffsetManualCardHint;
        AutomationProperties.SetName(LyricAutoLatencyText, LyricAutoLatencyText.Text);
        AutomationProperties.SetHelpText(LyricAutoLatencyText, activeOffsetHint);
        AutomationProperties.SetName(LyricOffsetSlider, Loc.Settings.LyricOffsetShortLabel);
        AutomationProperties.SetHelpText(LyricOffsetSlider, activeOffsetHint);
        AutomationProperties.SetName(
            LyricOffsetBox,
            Loc.Pick($"{Loc.Settings.LyricOffsetShortLabel} (ms)", $"{Loc.Settings.LyricOffsetShortLabel}（毫秒）"));
        AutomationProperties.SetHelpText(LyricOffsetBox, activeOffsetHint);
        AutomationProperties.SetName(LyricOffsetHeadphoneSlider, Loc.Settings.LyricOffsetHeadphoneLabel);
        AutomationProperties.SetHelpText(LyricOffsetHeadphoneSlider, activeOffsetHint);
        AutomationProperties.SetName(
            LyricOffsetHeadphoneBox,
            Loc.Pick($"{Loc.Settings.LyricOffsetHeadphoneLabel} (ms)", $"{Loc.Settings.LyricOffsetHeadphoneLabel}（毫秒）"));
        AutomationProperties.SetHelpText(LyricOffsetHeadphoneBox, activeOffsetHint);
        AutomationProperties.SetName(LyricOffsetHeadphoneResetButton, Loc.Settings.LyricOffsetHeadphoneResetButton);
        AutomationProperties.SetHelpText(LyricOffsetHeadphoneResetButton, Loc.Settings.LyricOffsetHeadphoneResetTooltip);
        AutomationProperties.SetName(LyricOffsetTrackSlider, Loc.Settings.LyricOffsetTrackLabel);
        AutomationProperties.SetHelpText(LyricOffsetTrackSlider, Loc.Settings.LyricOffsetTrackHint);
        AutomationProperties.SetName(
            LyricOffsetTrackBox,
            Loc.Pick($"{Loc.Settings.LyricOffsetTrackLabel} (ms)", $"{Loc.Settings.LyricOffsetTrackLabel}（毫秒）"));
        AutomationProperties.SetHelpText(LyricOffsetTrackBox, Loc.Settings.LyricOffsetTrackHint);
        AutomationProperties.SetName(LyricOffsetTrackResetButton, Loc.Settings.LyricOffsetHeadphoneResetButton);
        AutomationProperties.SetHelpText(LyricOffsetTrackResetButton, Loc.Settings.LyricOffsetTrackResetTooltip);
        AutomationProperties.SetName(OpenNetEaseGuideButton, Loc.Settings.NetEaseGuideOpenButton);
        AutomationProperties.SetHelpText(OpenNetEaseGuideButton, Loc.Settings.NetEaseGuideCardHint);
        AutomationProperties.SetName(LyricOffsetTrackClearAllButton, Loc.Settings.LyricOffsetTrackClearAllButton);
        AutomationProperties.SetHelpText(LyricOffsetTrackClearAllButton, Loc.Settings.LyricOffsetTrackClearAllTooltip);

        // Page 4: 天气与位置
        AutomationProperties.SetName(LatBox, Loc.Settings.LatitudeLabel);
        AutomationProperties.SetHelpText(LatBox, Loc.Settings.ManualLocationHint);
        AutomationProperties.SetName(LonBox, Loc.Settings.LongitudeLabel);
        AutomationProperties.SetHelpText(LonBox, Loc.Settings.ManualLocationHint);
        AutomationProperties.SetName(DetectButton, Loc.Settings.DetectCurrentButton);
        AutomationProperties.SetHelpText(DetectButton, Loc.Settings.ManualLocationHint);
        AutomationProperties.SetName(RegionBox, Loc.Settings.RegionLabel);
        AutomationProperties.SetHelpText(RegionBox, Loc.Settings.RegionCardHint);

        // Page 5: 全局热键
        AutomationProperties.SetName(ExpandHotkeyBox, Loc.Settings.HotkeyExpandLabel);
        AutomationProperties.SetHelpText(ExpandHotkeyBox, Loc.Settings.HotkeysCardHint);
        AutomationProperties.SetName(DotHotkeyBox, Loc.Settings.HotkeyDotLabel);
        AutomationProperties.SetHelpText(DotHotkeyBox, Loc.Settings.HotkeysCardHint);

        // Page 6: 关于与数据
        AutomationProperties.SetName(UpdatePreviewButton, Loc.Settings.AboutPreviewAnimButton);
        AutomationProperties.SetHelpText(UpdatePreviewButton, Loc.Settings.AboutUpdatePreviewNote);
        AutomationProperties.SetName(UpdateNowButton, Loc.Settings.AboutUpdateNowButton);
        AutomationProperties.SetName(UpdateReleasePageButton, Loc.Settings.AboutOpenReleaseButton);
        AutomationProperties.SetName(UpdateCancelButton, Loc.Settings.AboutCancelDownloadButton);
        AutomationProperties.SetName(UpdateSkipButton, Loc.Settings.AboutSkipVersionButton);
        AutomationProperties.SetName(AutoCheckUpdatesBox, Loc.Settings.AboutAutoCheckLabel);
        AutomationProperties.SetHelpText(AutoCheckUpdatesBox, Loc.Settings.AboutAutoCheckHint);
        AutomationProperties.SetName(OpenConfigFolderButton, Loc.Settings.OpenFolderButton);
        AutomationProperties.SetHelpText(OpenConfigFolderButton, Loc.Settings.OpenFolderTooltip);
        AutomationProperties.SetName(ExportConfigButton, Loc.Settings.ExportConfigButton);
        AutomationProperties.SetHelpText(ExportConfigButton, Loc.Settings.ConfigTransferHint);
        AutomationProperties.SetName(ExportShareableButton, Loc.Settings.ExportShareableButton);
        AutomationProperties.SetHelpText(ExportShareableButton, Loc.Settings.ConfigTransferHint);
        AutomationProperties.SetName(ImportConfigButton, Loc.Settings.ImportConfigButton);
        AutomationProperties.SetHelpText(ImportConfigButton, Loc.Settings.ConfigTransferHint);
        _feedbackCategorySeg?.SetAccessibility(Loc.Settings.FeedbackSectionTitle, Loc.Settings.FeedbackHint);
        AutomationProperties.SetName(FeedbackMessageBox, Loc.Settings.FeedbackSectionTitle);
        AutomationProperties.SetHelpText(FeedbackMessageBox, Loc.Settings.FeedbackMessagePlaceholder);
        AutomationProperties.SetName(FeedbackContactBox, Loc.Settings.FeedbackContactPlaceholder);
        AutomationProperties.SetName(FeedbackIncludeEnvBox, Loc.Settings.FeedbackIncludeEnvLabel);
        AutomationProperties.SetHelpText(FeedbackIncludeEnvBox, FeedbackIncludeEnvHintText.Text);
        AutomationProperties.SetName(FeedbackSubmitButton, Loc.Settings.FeedbackSubmitButton);
        AutomationProperties.SetHelpText(FeedbackSubmitButton, Loc.Settings.FeedbackHint);
        AutomationProperties.SetName(AboutMyRepoButton, Loc.Settings.AboutLinkMyRepo);
        AutomationProperties.SetHelpText(AboutMyRepoButton, AboutMyRepoButton.Tag as string);
        AutomationProperties.SetName(AboutWebsiteButton, Loc.Settings.AboutLinkWebsite);
        AutomationProperties.SetHelpText(AboutWebsiteButton, AboutWebsiteButton.Tag as string);
        AutomationProperties.SetName(AboutLicenseButton, Loc.Settings.AboutLinkLicense);
        AutomationProperties.SetHelpText(AboutLicenseButton, AboutLicenseButton.Tag as string);
    }

    private void UpdateDependentStates()
    {
        var mediaOn = _bridge.Config.MediaEnabled;
        var airPodsOn = _bridge.Config.AirPodsEnabled;

        MediaDisabledBanner.Visibility = mediaOn ? Visibility.Collapsed : Visibility.Visible;
        MusicControlsPanel.IsEnabled = mediaOn;
        MusicControlsPanel.Opacity = mediaOn ? 1.0 : 0.45;
        MusicAdvancedPanel.IsEnabled = mediaOn;
        MusicAdvancedPanel.Opacity = MusicControlsPanel.Opacity;

        EarDetectionBox.IsEnabled = mediaOn && airPodsOn;
        EarDetectionHint.Text = !airPodsOn
            ? Loc.Settings.EarDetectionNeedAirPodsHint
            : Loc.Settings.EarDetectionCardHint;
        AutomationProperties.SetHelpText(EarDetectionBox, EarDetectionHint.Text);

        var shelfOn = _bridge.Config.ShelfEnabled;
        ShelfRetentionPanel.Visibility = shelfOn ? Visibility.Visible : Visibility.Collapsed;
        RetentionDrawer.Visibility = ShelfRetentionPanel.Visibility;
        SyncCustomRetentionControls(forceText: false);
        if (shelfOn && PageModules.Visibility == Visibility.Visible)
        {
            _clipRetSeg?.Select(_bridge.Config.ClipboardRetention, animate: false, Dispatcher, () => _isClosed);
            _filesRetSeg?.Select(_bridge.Config.FilesRetention, animate: false, Dispatcher, () => _isClosed);
        }
    }

    private void RefreshHotkeyIfIdle(HotkeyKind kind)
    {
        if (_awaitingTest == kind) return;
        var label = _bridge.HotkeyLabel(kind) ?? Loc.Settings.HotkeyNone;
        if (BoxOf(kind).Text != label)
        {
            ShowHotkey(kind);
        }
    }

    /// <summary>坐标用不变文化格式化。跟着系统区域走会写出 "45,80" 这种用逗号做小数点的值。</summary>
    private static string Fmt(double? value)
        => value is { } v ? v.ToString("0.####", CultureInfo.InvariantCulture) : "";

    private static bool IsCoreModuleProvider(string id)
        => string.Equals(id, AgyQuotaProviderId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(id, ClipboardProviderId, StringComparison.OrdinalIgnoreCase);

    private static string SystemProviderGlyph(string id) => id.ToLowerInvariant() switch
    {
        "power" => "\uE83E",
        "volume" => "\uE995",
        "usb" => "\uE88E",
        "network" => "\uE701",
        _ => "\uE946",
    };

    private void BuildProviderList()
    {
        ProviderList.Children.Clear();
        _providerBoxes.Clear();

        var uiFont = ResolveUiFont();
        var iconFont = ResolveIconFont();
        var cellBg = Frozen(0xFF, 0xF2, 0xEF, 0xE5);
        var cellBorder = Frozen(0xFF, 0xE4, 0xE1, 0xD5);
        var glyphBrush = Frozen(0xFF, 0x5E, 0x5D, 0x59);
        var labelBrush = Frozen(0xFF, 0x14, 0x14, 0x13);

        foreach (var provider in _bridge.Providers)
        {
            if (IsCoreModuleProvider(provider.Id)) continue;

            var labelPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            labelPanel.Children.Add(new TextBlock
            {
                Text = SystemProviderGlyph(provider.Id),
                FontFamily = iconFont,
                FontSize = 13,
                Foreground = glyphBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            });
            var localizedLabel = Loc.ProviderLabel(provider.Id, provider.Label);
            var labelText = new TextBlock
            {
                Text = localizedLabel,
                FontFamily = uiFont,
                FontSize = 13,
                Foreground = labelBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            labelPanel.Children.Add(labelText);

            var box = new CheckBox
            {
                Content = labelPanel,
                IsChecked = _bridge.IsProviderEnabled(provider.Id),
            };
            AutomationProperties.SetName(box, localizedLabel);
            AutomationProperties.SetHelpText(box, Loc.Settings.EventsHint);

            var set = provider.Set;
            box.Checked += (_, _) => { if (!_loading) { AnimateSwitchKnob(box, turnedOn: true); set(true); SyncToolbarLayout(); } };
            box.Unchecked += (_, _) => { if (!_loading) { AnimateSwitchKnob(box, turnedOn: false); set(false); SyncToolbarLayout(); } };

            var cell = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = cellBg,
                BorderBrush = cellBorder,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(3),
                Child = box,
            };

            _providerBoxes.Add((provider.Id, provider.Label, box, labelText));
            ProviderList.Children.Add(cell);
        }

        var hasEvents = _providerBoxes.Count > 0;
        SystemDrawer.Visibility = hasEvents ? Visibility.Visible : Visibility.Collapsed;
        SystemEventsCard.Visibility = hasEvents ? Visibility.Visible : Visibility.Collapsed;
    }

    private static readonly (string Key, int Index, string Alias)[] FallbackAliasSlots =
    [
        ("acct-1", 1, string.Empty),
        ("acct-2", 2, string.Empty),
        ("acct-3", 3, string.Empty),
    ];

    internal IReadOnlyList<TextBox> GetAgyAliasBoxesForTest()
    {
        var list = new TextBox[_agyAliasInputs.Count];
        for (var i = 0; i < _agyAliasInputs.Count; i++)
            list[i] = _agyAliasInputs[i].Box;
        return list;
    }

    internal IReadOnlyList<Button> GetAgyRemoveButtonsForTest()
    {
        var list = new List<Button>();
        for (var i = 0; i < _agyAliasInputs.Count; i++)
        {
            if (_agyAliasInputs[i].RemoveBtn is { } btn) list.Add(btn);
        }
        return list;
    }

    internal Button AgyRestoreHiddenButtonForTest => AgyRestoreHiddenButton;

    internal IReadOnlyList<Button> GetAgyRestoreSingleButtonsForTest() => _agyRestoreSingleButtons;

    private void SyncAgyHiddenRestoreRow(IReadOnlyList<AgySettingsAccountItem>? hiddenItems = null)
    {
        var items = hiddenItems;
        if (items is null)
        {
            var all = _bridge.AgyAccountItems;
            if (all.Count > 0)
            {
                var list = new List<AgySettingsAccountItem>();
                for (var i = 0; i < all.Count; i++)
                {
                    if (all[i].IsHidden) list.Add(all[i]);
                }
                items = list;
            }
            else
            {
                items = [];
            }
        }

        var hiddenCount = Math.Max(_bridge.HiddenAgyAccountCount, items.Count);
        if (hiddenCount > 0)
        {
            AgyHiddenSummaryText.Text = Loc.Settings.AgyHiddenAccountsSummary(hiddenCount);
            AgyRestoreHiddenButton.Content = Loc.Settings.AgyRestoreHiddenButton;
            AgyHiddenRestoreRow.Visibility = Visibility.Visible;

            var chipsSig = BuildHiddenChipsSignature(items);
            if (!string.Equals(chipsSig, _agyHiddenChipsSignature, StringComparison.Ordinal))
            {
                _agyHiddenChipsSignature = chipsSig;
                AgyHiddenChipsRow.Children.Clear();
                _agyRestoreSingleButtons.Clear();

                var chipStyle = TryFindResource("AgyRestoreChipButton") as Style;
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var display = !string.IsNullOrEmpty(item.Alias)
                        ? item.Alias
                        : Loc.Island.AgyAccountShort(item.Index);
                    var capturedKey = item.Key;
                    var chip = new Button
                    {
                        Content = $"↺ {display}",
                        Tag = capturedKey,
                        ToolTip = Loc.Settings.AgyAccountRestoreSingleTooltip,
                    };
                    AutomationProperties.SetName(
                        chip,
                        Loc.Pick($"Restore {display}", $"恢复 {display}"));
                    AutomationProperties.SetHelpText(chip, Loc.Settings.AgyAccountRestoreSingleTooltip);
                    if (chipStyle is not null)
                        chip.Style = chipStyle;
                    chip.Click += (_, _) =>
                    {
                        if (_loading) return;
                        _bridge.ApplyUnhideAgyAccount(capturedKey);
                        SyncAgyAliases();
                    };
                    AgyHiddenChipsRow.Children.Add(chip);
                    _agyRestoreSingleButtons.Add(chip);
                }
            }
        }
        else
        {
            _agyHiddenChipsSignature = string.Empty;
            AgyHiddenChipsRow.Children.Clear();
            _agyRestoreSingleButtons.Clear();
            AgyHiddenRestoreRow.Visibility = Visibility.Collapsed;
        }
    }

    private static string BuildHiddenChipsSignature(IReadOnlyList<AgySettingsAccountItem> items)
    {
        if (items.Count == 0) return string.Empty;
        var sb = new System.Text.StringBuilder(items.Count * 20);
        sb.Append(Loc.Current).Append('#');
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append('|');
            sb.Append(items[i].Index).Append(':').Append(items[i].Key).Append(':').Append(items[i].Alias);
        }
        return sb.ToString();
    }

    private void SyncAgyAliases()
    {
        var richItems = _bridge.AgyAccountItems;
        var hasRichSource = richItems.Count > 0;
        var visibleItems = new List<AgySettingsAccountItem>();
        var hiddenItems = new List<AgySettingsAccountItem>();

        if (hasRichSource)
        {
            for (var i = 0; i < richItems.Count; i++)
            {
                if (richItems[i].IsHidden) hiddenItems.Add(richItems[i]);
                else visibleItems.Add(richItems[i]);
            }
        }
        else
        {
            var bridgeAliases = _bridge.AgyAccountAliases;
            for (var i = 0; i < bridgeAliases.Count; i++)
            {
                var (k, idx, al) = bridgeAliases[i];
                visibleItems.Add(new AgySettingsAccountItem(k, idx, al, IsActive: false, IsHidden: false, QuotaSummary: string.Empty, LastSampleAtMs: null));
            }
        }

        var hiddenCount = Math.Max(_bridge.HiddenAgyAccountCount, hiddenItems.Count);
        var agyEnabled = AgyQuotaBox.IsChecked == true;
        var shouldShow = agyEnabled || visibleItems.Count > 0 || hiddenCount > 0;

        if (!shouldShow)
        {
            _agyVisibleRealCount = 0;
            AgyAliasesPanel.Visibility = Visibility.Collapsed;
            return;
        }

        AgyAliasesPanel.Visibility = Visibility.Visible;
        SyncAgyHiddenRestoreRow(hiddenItems);

        var isRealAccounts = visibleItems.Count > 0;
        _agyVisibleRealCount = isRealAccounts ? visibleItems.Count : 0;
        AgyAliasesTitleText.Text = Loc.Settings.AgyAccountsTitle(_agyVisibleRealCount);

        IReadOnlyList<AgySettingsAccountItem> effective;
        if (isRealAccounts)
        {
            effective = visibleItems;
        }
        else if (hiddenCount > 0)
        {
            effective = [];
        }
        else
        {
            var fb = new AgySettingsAccountItem[FallbackAliasSlots.Length];
            for (var i = 0; i < FallbackAliasSlots.Length; i++)
            {
                var (k, idx, al) = FallbackAliasSlots[i];
                fb[i] = new AgySettingsAccountItem(k, idx, al, IsActive: false, IsHidden: false, QuotaSummary: string.Empty, LastSampleAtMs: null);
            }
            effective = fb;
        }

        var sig = (isRealAccounts ? "R:" : "F:") + BuildAccountItemsSignature(effective);

        if (string.Equals(sig, _agyAliasesSignature, StringComparison.Ordinal)
            && _agyAliasInputs.Count == effective.Count)
        {
            _syncingAliases = true;
            try
            {
                for (var i = 0; i < effective.Count; i++)
                {
                    var sanitized = SanitizeAliasInput(effective[i].Alias);
                    var (_, _, _, box, placeholder, _, _) = _agyAliasInputs[i];
                    if (!box.IsKeyboardFocusWithin)
                    {
                        box.Text = sanitized;
                        placeholder.Visibility = string.IsNullOrEmpty(sanitized) ? Visibility.Visible : Visibility.Collapsed;
                    }
                }
            }
            finally
            {
                _syncingAliases = false;
            }
            return;
        }

        _agyAliasesSignature = sig;
        AgyAliasesRow.Children.Clear();
        _agyAliasInputs.Clear();

        var uiFont = ResolveUiFont();
        var monoFont = (TryFindResource("MonoFont") as FontFamily) ?? new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI");
        var compactStyle = TryFindResource("CompactAliasTextBox") as Style;
        var removeStyle = TryFindResource("AgyAccountRemoveButton") as Style;
        var prefixBrush = Frozen(0xFF, 0x3E, 0x3D, 0x39);
        var activePrefixBrush = Frozen(0xFF, 0x14, 0x14, 0x13);
        var placeholderBrush = Frozen(0xFF, 0x69, 0x67, 0x5F);
        var cardBg = Frozen(0xFF, 0xF3, 0xF0, 0xE6);
        var cardBorder = Frozen(0xFF, 0xE2, 0xDF, 0xD2);
        var activeCardBg = Frozen(0xFF, 0xF7, 0xF9, 0xF4);
        var activeCardBorder = Frozen(0xFF, 0xC4, 0xDE, 0xCB);
        var activeDotBrush = Frozen(0xFF, 0x1F, 0x9D, 0x4D);
        var activeBadgeBg = Frozen(0x1E, 0x1F, 0x9D, 0x4D);
        var activeBadgeFg = Frozen(0xFF, 0x16, 0x61, 0x34);
        var summaryBrush = Frozen(0xFF, 0x69, 0x67, 0x5F);

        _syncingAliases = true;
        try
        {
            for (var i = 0; i < effective.Count; i++)
            {
                var item = effective[i];
                var key = item.Key;
                var index = item.Index;
                var alias = SanitizeAliasInput(item.Alias);
                var hasSummary = isRealAccounts && !string.IsNullOrWhiteSpace(item.QuotaSummary);

                var topRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                if (isRealAccounts && item.IsActive)
                {
                    topRow.Children.Add(new Border
                    {
                        Width = 6,
                        Height = 6,
                        CornerRadius = new CornerRadius(3),
                        Background = activeDotBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 5, 0),
                    });
                }

                var acctLabel = Loc.Island.AgyAccountShort(index);
                var prefixLabel = new TextBlock
                {
                    Text = acctLabel,
                    FontFamily = uiFont,
                    FontSize = 11.5,
                    FontWeight = item.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = item.IsActive ? activePrefixBrush : prefixBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 5, 0),
                };
                topRow.Children.Add(prefixLabel);

                TextBlock? activeBadge = null;
                if (isRealAccounts && item.IsActive)
                {
                    activeBadge = new TextBlock
                    {
                        Text = Loc.Settings.AgyAccountActiveBadge,
                        FontFamily = uiFont,
                        FontSize = 9.5,
                        FontWeight = FontWeights.Medium,
                        Foreground = activeBadgeFg,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    topRow.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(5),
                        Background = activeBadgeBg,
                        Padding = new Thickness(5, 0.5, 5, 1),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 5, 0),
                        Child = activeBadge,
                    });
                }

                var inputHost = new Grid
                {
                    Width = isRealAccounts ? 58 : 66,
                    Height = 22,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var box = new TextBox
                {
                    Text = alias,
                    MaxLength = 6,
                    Tag = key,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                if (compactStyle is not null)
                    box.Style = compactStyle;
                AutomationProperties.SetName(
                    box,
                    Loc.Pick($"Short alias for {acctLabel}", $"{acctLabel} 短别名"));
                AutomationProperties.SetHelpText(box, Loc.Settings.AgyAliasesHint);

                var placeholder = new TextBlock
                {
                    Text = Loc.Settings.AgyAliasesPlaceholder,
                    FontFamily = uiFont,
                    FontSize = 10.5,
                    Foreground = placeholderBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(7, 0, 5, 0),
                    IsHitTestVisible = false,
                    Visibility = string.IsNullOrEmpty(alias) ? Visibility.Visible : Visibility.Collapsed,
                };

                var capturedKey = key;
                box.TextChanged += (_, _) =>
                {
                    if (_syncingAliases) return;
                    if (box.Text.Contains('@', StringComparison.Ordinal))
                    {
                        var caret = box.CaretIndex;
                        var stripped = box.Text.Replace("@", string.Empty, StringComparison.Ordinal);
                        _syncingAliases = true;
                        try
                        {
                            box.Text = stripped;
                            box.CaretIndex = Math.Min(caret, stripped.Length);
                        }
                        finally
                        {
                            _syncingAliases = false;
                        }
                    }
                    placeholder.Visibility = string.IsNullOrEmpty(box.Text) ? Visibility.Visible : Visibility.Collapsed;
                };
                box.LostFocus += (_, _) => CommitAliasInput(capturedKey, box, placeholder);
                box.KeyDown += (_, e) =>
                {
                    if (e.Key != Key.Enter) return;
                    CommitAliasInput(capturedKey, box, placeholder);
                    e.Handled = true;
                };

                inputHost.Children.Add(box);
                inputHost.Children.Add(placeholder);
                topRow.Children.Add(inputHost);

                Button? removeBtn = null;
                if (isRealAccounts)
                {
                    removeBtn = new Button
                    {
                        Tag = capturedKey,
                        ToolTip = Loc.Settings.AgyAccountRemoveTooltip,
                        Margin = new Thickness(3, 0, 0, 0),
                    };
                    if (removeStyle is not null)
                        removeBtn.Style = removeStyle;
                    AutomationProperties.SetName(
                        removeBtn,
                        Loc.Pick($"Remove {acctLabel}", $"移除 {acctLabel}"));
                    AutomationProperties.SetHelpText(removeBtn, Loc.Settings.AgyAccountRemoveTooltip);
                    removeBtn.Click += (_, _) =>
                    {
                        if (_loading) return;
                        _bridge.ApplyHideAgyAccount(capturedKey);
                        SyncAgyAliases();
                    };
                    topRow.Children.Add(removeBtn);
                }

                if (isRealAccounts)
                {
                    var cardContent = new StackPanel();
                    cardContent.Children.Add(topRow);
                    if (hasSummary)
                    {
                        cardContent.Children.Add(new TextBlock
                        {
                            Text = item.QuotaSummary,
                            FontFamily = monoFont,
                            FontSize = 9.5,
                            Foreground = summaryBrush,
                            Margin = new Thickness(1, 2, 0, 0),
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        });
                    }

                    var chipCard = new Border
                    {
                        CornerRadius = new CornerRadius(8),
                        Background = item.IsActive ? activeCardBg : cardBg,
                        BorderBrush = item.IsActive ? activeCardBorder : cardBorder,
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(6, 1.5, 4, 1.5),
                        Margin = new Thickness(0, 0, 5, 2),
                        Child = cardContent,
                    };
                    AgyAliasesRow.Children.Add(chipCard);
                }
                else
                {
                    topRow.Margin = new Thickness(0, 0, 10, 2);
                    AgyAliasesRow.Children.Add(topRow);
                }

                _agyAliasInputs.Add((key, index, prefixLabel, box, placeholder, removeBtn, activeBadge));
            }
        }
        finally
        {
            _syncingAliases = false;
        }
    }

    private void CommitAliasInput(string key, TextBox box, TextBlock placeholder)
    {
        if (_loading || _syncingAliases) return;

        var sanitized = SanitizeAliasInput(box.Text);
        if (!string.Equals(box.Text, sanitized, StringComparison.Ordinal))
        {
            _syncingAliases = true;
            try
            {
                box.Text = sanitized;
            }
            finally
            {
                _syncingAliases = false;
            }
        }

        placeholder.Visibility = string.IsNullOrEmpty(sanitized) ? Visibility.Visible : Visibility.Collapsed;
        _bridge.ApplyAgyAccountAlias(key, sanitized);
    }

    private void CommitFocusedAliasBox()
    {
        foreach (var (key, _, _, box, placeholder, _, _) in _agyAliasInputs)
        {
            if (box.IsKeyboardFocusWithin)
            {
                CommitAliasInput(key, box, placeholder);
                break;
            }
        }
    }

    private static string BuildAccountItemsSignature(IReadOnlyList<AgySettingsAccountItem> items)
    {
        if (items.Count == 0) return string.Empty;
        var sb = new System.Text.StringBuilder(items.Count * 28);
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append('|');
            sb.Append(items[i].Index)
              .Append(':')
              .Append(items[i].Key)
              .Append(':')
              .Append(items[i].IsActive ? '1' : '0')
              .Append(':')
              .Append(items[i].QuotaSummary);
        }
        return sb.ToString();
    }

    internal static string SanitizeAliasInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var cleaned = raw.Replace("@", string.Empty, StringComparison.Ordinal).Trim();
        if (cleaned.Length <= 6) return cleaned;
        var info = new StringInfo(cleaned);
        return info.LengthInTextElements <= 6 ? cleaned : info.SubstringByTextElements(0, 6);
    }

    private static readonly Brush SyncConnectedDotBrush = Frozen(0xFF, 0x1F, 0x9D, 0x4D);
    private static readonly Brush SyncLocalOnlyDotBrush = Frozen(0xFF, 0x8B, 0x89, 0x81);
    private static readonly Brush SyncConnectedTextBrush = Frozen(0xFF, 0x16, 0x61, 0x34);
    private static readonly Brush SyncLocalOnlyTextBrush = Frozen(0xFF, 0x5E, 0x5D, 0x59);
    private static readonly Brush FooterIdleDotBrush = Frozen(0xFF, 0x1F, 0x9D, 0x4D);
    private static readonly Brush FooterIdleTextBrush = Frozen(0xFF, 0x69, 0x67, 0x5F);
    private static readonly Brush FeedbackOkBrush = Frozen(0xFF, 0x17, 0x6B, 0x37);
    private static readonly Brush UpdateBlueDotBrush = Frozen(0xFF, 0x1D, 0x5F, 0xCC);
    private static readonly Brush UpdateAmberDotBrush = Frozen(0xFF, 0xB8, 0x6B, 0x09);
    private static readonly Brush UpdateRedDotBrush = Frozen(0xFF, 0xC2, 0x3B, 0x2B);
    private static readonly Brush UpdateBlueNoteBrush = Frozen(0xFF, 0x16, 0x4B, 0xB0);
    private static readonly Brush PreviewDarkIslandBg = Frozen(0xFF, 0x14, 0x14, 0x13);
    private static readonly Brush PreviewDarkIslandBorder = Frozen(0x28, 0xFF, 0xFF, 0xFF);
    private static readonly Brush PreviewDarkTitleFg = Frozen(0xFF, 0xFA, 0xF9, 0xF5);
    private static readonly Brush PreviewDarkBadgeFg = Frozen(0x9E, 0xFA, 0xF9, 0xF5);
    private static readonly Brush PreviewLightIslandBg = Frozen(0xFF, 0xFF, 0xFF, 0xFF);
    private static readonly Brush PreviewLightIslandBorder = Frozen(0xFF, 0xDC, 0xD8, 0xCA);
    private static readonly Brush PreviewLightTitleFg = Frozen(0xFF, 0x14, 0x14, 0x13);
    private static readonly Brush PreviewLightBadgeFg = Frozen(0xFF, 0x69, 0x67, 0x5F);

    private void OnUpdateSnapshotChanged(UpdateSnapshot snapshot)
    {
        if (_isClosed) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!_isClosed) SyncUpdateCard(snapshot);
            });
            return;
        }

        SyncUpdateCard(snapshot);
    }

    internal void SyncUpdateSnapshotForTest(UpdateSnapshot snapshot) => SyncUpdateCard(snapshot);

    private void SyncUpdateCard(UpdateSnapshot snapshot)
    {
        if (_isClosed) return;

        _currentUpdateSnapshot = snapshot;
        var currentVer = string.IsNullOrWhiteSpace(snapshot.CurrentVersion)
            ? UpdateService.GetCurrentAppVersion()
            : snapshot.CurrentVersion;
        var info = snapshot.AvailableUpdate;
        var newTag = info is null
            ? string.Empty
            : (!string.IsNullOrWhiteSpace(info.Tag) ? info.Tag : $"v{info.Version}");

        var checkLabel = snapshot.Status == UpdateStatus.Checking
            ? Loc.Settings.AboutCheckingButton
            : Loc.Settings.AboutCheckNowButton;
        UpdateCheckButton.Content = checkLabel;
        AutomationProperties.SetName(UpdateCheckButton, checkLabel);
        UpdateCheckButton.IsEnabled = !snapshot.IsBusy;
        UpdatePreviewButton.IsEnabled = true;

        // 1) 状态圆点 + 标题 + 版本徽章
        switch (snapshot.Status)
        {
            case UpdateStatus.Checking:
                UpdateStatusDot.Background = UpdateAmberDotBrush;
                UpdateStatusTitleText.Text = Loc.Settings.AboutUpdateChecking;
                UpdateVersionBadge.Visibility = Visibility.Collapsed;
                break;

            case UpdateStatus.UpToDate:
                UpdateStatusDot.Background = SyncConnectedDotBrush;
                UpdateStatusTitleText.Text = Loc.Settings.AboutUpdateUpToDate(currentVer);
                UpdateVersionBadge.Visibility = Visibility.Collapsed;
                break;

            case UpdateStatus.Available:
            case UpdateStatus.Downloading:
            case UpdateStatus.Verifying:
            case UpdateStatus.ReadyToRestart:
            case UpdateStatus.Applying:
                if (snapshot.IsSkipped && snapshot.Status == UpdateStatus.Available)
                {
                    UpdateStatusDot.Background = SyncLocalOnlyDotBrush;
                    UpdateStatusTitleText.Text = Loc.Settings.AboutUpdateSkippedStatus(newTag);
                    UpdateVersionBadge.Visibility = Visibility.Collapsed;
                }
                else
                {
                    UpdateStatusDot.Background = snapshot.Status is UpdateStatus.ReadyToRestart or UpdateStatus.Applying
                        ? SyncConnectedDotBrush
                        : snapshot.Status == UpdateStatus.Verifying
                            ? UpdateAmberDotBrush
                            : UpdateBlueDotBrush;
                    UpdateStatusTitleText.Text = info is not null
                        ? Loc.Settings.AboutUpdateAvailableStatus
                        : Loc.Settings.AboutUpdateCurrentLabel(currentVer);
                    UpdateVersionBadgeText.Text = Loc.Settings.AboutUpdateAvailableBadge(currentVer, newTag);
                    UpdateVersionBadge.Visibility = info is not null ? Visibility.Visible : Visibility.Collapsed;
                }
                break;

            case UpdateStatus.TargetNotWritable:
                UpdateStatusDot.Background = UpdateAmberDotBrush;
                UpdateStatusTitleText.Text = info is not null
                    ? Loc.Settings.AboutUpdateAvailableStatus
                    : Loc.Settings.AboutUpdateCurrentLabel(currentVer);
                UpdateVersionBadgeText.Text = Loc.Settings.AboutUpdateAvailableBadge(currentVer, newTag);
                UpdateVersionBadge.Visibility = info is not null ? Visibility.Visible : Visibility.Collapsed;
                break;

            case UpdateStatus.Error:
                UpdateStatusDot.Background = UpdateRedDotBrush;
                UpdateStatusTitleText.Text = info is not null
                    ? Loc.Settings.AboutUpdateAvailableStatus
                    : Loc.Settings.AboutUpdateCurrentLabel(currentVer);
                UpdateVersionBadge.Visibility = info is not null && !snapshot.IsSkipped ? Visibility.Visible : Visibility.Collapsed;
                if (info is not null) UpdateVersionBadgeText.Text = Loc.Settings.AboutUpdateAvailableBadge(currentVer, newTag);
                break;

            default:
                UpdateStatusDot.Background = SyncLocalOnlyDotBrush;
                UpdateStatusTitleText.Text = Loc.Settings.AboutUpdateCurrentLabel(currentVer);
                UpdateVersionBadge.Visibility = Visibility.Collapsed;
                break;
        }

        // 2) 双语更新日志 + 操作按钮行
        if (info is not null)
        {
            var notes = info.GetLocalizedNotes(Loc.IsZh);
            UpdateNotesText.Text = string.IsNullOrWhiteSpace(notes)
                ? Loc.Settings.AboutReleaseNotesFallback
                : notes.Trim();
            UpdateNotesPanel.Visibility = Visibility.Visible;

            var canShowDirectInstall = info.CanDirectInstall
                && !info.IsPreview
                && !snapshot.IsBusy
                && snapshot.Status != UpdateStatus.TargetNotWritable;
            var canShowReleaseLink = !snapshot.IsBusy
                && (!canShowDirectInstall || snapshot.Status == UpdateStatus.TargetNotWritable || snapshot.Status == UpdateStatus.Error)
                && !string.IsNullOrWhiteSpace(info.ReleaseUrl);
            var canShowCancel = snapshot.Status == UpdateStatus.Downloading;
            var canShowSkip = !snapshot.IsBusy && !snapshot.IsSkipped;

            UpdateNowButton.Visibility = canShowDirectInstall ? Visibility.Visible : Visibility.Collapsed;
            UpdateReleasePageButton.Visibility = canShowReleaseLink ? Visibility.Visible : Visibility.Collapsed;
            UpdateCancelButton.Visibility = canShowCancel ? Visibility.Visible : Visibility.Collapsed;
            UpdateSkipButton.Visibility = canShowSkip ? Visibility.Visible : Visibility.Collapsed;
            UpdateActionRow.Visibility = (canShowDirectInstall || canShowReleaseLink || canShowCancel || canShowSkip)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            UpdateNotesPanel.Visibility = Visibility.Collapsed;
        }

        // 3) 下载 / SHA-256 校验进度条
        if (snapshot.Status is UpdateStatus.Downloading or UpdateStatus.Verifying or UpdateStatus.ReadyToRestart or UpdateStatus.Applying)
        {
            UpdateProgressPanel.Visibility = Visibility.Visible;
            if (snapshot.Status == UpdateStatus.Downloading)
            {
                var fraction = snapshot.Progress ?? (snapshot.TotalBytes > 0
                    ? Math.Clamp((double)snapshot.BytesReceived / snapshot.TotalBytes, 0.0, 1.0)
                    : 0.0);
                var pct = (int)Math.Round(Math.Clamp(fraction, 0.0, 1.0) * 100.0);
                var rxMb = snapshot.BytesReceived / (1024.0 * 1024.0);
                var totalMb = snapshot.TotalBytes / (1024.0 * 1024.0);
                UpdateProgressScale.ScaleX = Math.Clamp(fraction, 0.02, 1.0);
                UpdateProgressFill.Background = UpdateBlueDotBrush;
                UpdateProgressText.Text = Loc.Settings.AboutUpdateDownloading(pct, rxMb, totalMb);
            }
            else if (snapshot.Status == UpdateStatus.Verifying)
            {
                UpdateProgressScale.ScaleX = 1.0;
                UpdateProgressFill.Background = UpdateAmberDotBrush;
                UpdateProgressText.Text = Loc.Settings.AboutUpdateVerifying;
            }
            else
            {
                UpdateProgressScale.ScaleX = 1.0;
                UpdateProgressFill.Background = SyncConnectedDotBrush;
                UpdateProgressText.Text = Loc.Settings.AboutUpdateApplying;
            }
        }
        else
        {
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            UpdateProgressScale.ScaleX = 0.0;
        }

        // 4) 底部状态回执 / 报错文案
        if (snapshot.Status == UpdateStatus.TargetNotWritable
            || string.Equals(snapshot.ErrorCode, "target_not_writable", StringComparison.Ordinal))
        {
            UpdateFeedbackText.Text = Loc.Settings.AboutUpdateTargetNotWritable;
            UpdateFeedbackText.Foreground = BadBrush;
            UpdateFeedbackText.Visibility = Visibility.Visible;
        }
        else if (snapshot.Status == UpdateStatus.Error)
        {
            var isPreviewOnly = string.Equals(snapshot.ErrorCode, "preview_only", StringComparison.Ordinal);
            var isSignatureError = string.Equals(snapshot.ErrorCode, "signature_invalid", StringComparison.Ordinal)
                || string.Equals(snapshot.ErrorCode, "signature_missing", StringComparison.Ordinal);
            var msg = isPreviewOnly
                ? Loc.Settings.AboutUpdatePreviewNote
                : isSignatureError
                    ? Loc.Settings.AboutUpdateSignatureFailed
                    : Loc.Settings.AboutUpdateError(snapshot.ErrorDetail ?? snapshot.ErrorCode);
            UpdateFeedbackText.Text = msg;
            UpdateFeedbackText.Foreground = isPreviewOnly
                ? UpdateBlueNoteBrush
                : BadBrush;
            UpdateFeedbackText.Visibility = Visibility.Visible;
        }
        else if (info?.IsPreview == true)
        {
            UpdateFeedbackText.Text = Loc.Settings.AboutUpdatePreviewNote;
            UpdateFeedbackText.Foreground = UpdateBlueNoteBrush;
            UpdateFeedbackText.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateFeedbackText.Visibility = Visibility.Collapsed;
            UpdateFeedbackText.Text = string.Empty;
        }
    }

    private async Task RunCheckForUpdatesAsync()
    {
        if (_isClosed) return;
        CancellationToken ct;
        try { ct = _closeCts.Token; }
        catch (ObjectDisposedException) { return; }

        try
        {
            var snap = await _bridge.ApplyCheckForUpdatesAsync(ct);
            if (!_isClosed && !ct.IsCancellationRequested)
                SyncUpdateCard(snap);
        }
        catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
        {
            // 窗口已关闭，忽略取消
        }
        catch (Exception ex)
        {
            if (!_isClosed && !ct.IsCancellationRequested)
            {
                UpdateFeedbackText.Text = Loc.Settings.AboutUpdateError(ex.Message);
                UpdateFeedbackText.Foreground = BadBrush;
                UpdateFeedbackText.Visibility = Visibility.Visible;
            }
        }
    }

    private async Task RunDownloadAndApplyUpdateAsync()
    {
        if (_isClosed) return;

        try
        {
            // 传 CancellationToken.None：关闭设置窗口不中断后台下载（显式取消由「取消」按钮调用 ApplyCancelUpdateDownload）
            var snap = await _bridge.ApplyDownloadAndApplyUpdateAsync(CancellationToken.None);
            if (!_isClosed)
                SyncUpdateCard(snap);
        }
        catch (OperationCanceledException)
        {
            // 用户显式取消或应用退出，静默忽略
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                UpdateFeedbackText.Text = Loc.Settings.AboutUpdateError(ex.Message);
                UpdateFeedbackText.Foreground = BadBrush;
                UpdateFeedbackText.Visibility = Visibility.Visible;
            }
        }
    }

    private void SyncAgySyncRow()
    {
        var agyEnabled = AgyQuotaBox.IsChecked == true;
        AgySyncRow.Visibility = agyEnabled ? Visibility.Visible : Visibility.Collapsed;
        AgyDrawer.Visibility = AgySyncRow.Visibility;
        if (!agyEnabled) return;

        var connected = _bridge.IsAgyQuotaConnected;
        AgySyncStatusDot.Background = connected ? SyncConnectedDotBrush : SyncLocalOnlyDotBrush;
        AgySyncStatusText.Text = connected ? Loc.Settings.AgySyncConnected : Loc.Settings.AgySyncLocalOnly;
        AgySyncStatusText.Foreground = connected ? SyncConnectedTextBrush : SyncLocalOnlyTextBrush;
        AgySyncToolButtonText.Text = Loc.Settings.AgySyncToolButton;
    }

    // ================= 接线 =================

    private void WireUp()
    {
        _bridge.Changed += _bridgeChangedHandler;
        _bridge.UpdateSnapshotChanged += _updateSnapshotChangedHandler;

        // 左侧 6 个导航标签
        for (var i = 0; i < _navButtons.Length; i++)
        {
            var tabIndex = i;
            _navButtons[i].Checked += (_, _) =>
            {
                if (!_switchingTab) SwitchToTab(tabIndex, animate: IsLoaded);
            };
        }

        // Page 1: 通用与外观
        LangSegRoot.SizeChanged += (_, _) =>
        {
            if (PageGeneral.Visibility == Visibility.Visible)
                _langSeg?.ApplyCurrent(animate: false);
        };
        ThemeSegRoot.SizeChanged += (_, _) =>
        {
            if (PageGeneral.Visibility == Visibility.Visible)
                _themeSeg?.ApplyCurrent(animate: false);
        };
        MonitorTargetSegRoot.SizeChanged += (_, _) =>
        {
            if (PageGeneral.Visibility == Visibility.Visible)
                _monitorTargetSeg?.ApplyCurrent(animate: false);
        };
        IslandScaleSegRoot.SizeChanged += (_, _) =>
        {
            if (PageGeneral.Visibility == Visibility.Visible)
                _islandScaleSeg?.ApplyCurrent(animate: false);
        };
        FullscreenBehaviorSegRoot.SizeChanged += (_, _) =>
        {
            if (PageGeneral.Visibility == Visibility.Visible)
                _fullscreenSeg?.ApplyCurrent(animate: false);
        };
        MonitorSelectCombo.SelectionChanged += OnMonitorSelectionChanged;
        Toggle(DotModeBox, enabled =>
        {
            _bridge.SetDotMode(enabled);
            SyncLivePreviewIsland(animate: true);
        });
        Toggle(HoverAutoExpandBox, enabled =>
        {
            _bridge.ApplyHoverAutoExpand(enabled);
        });
        LivePreviewStage.Click += (_, _) =>
        {
            SetPreviewSky(!_previewNight, animate: true);
            PlayLivePreviewPulse();
        };
        ResetPositionButton.Click += (_, _) =>
        {
            _bridge.ResetPosition();
            PlayLivePreviewPulse();
        };
        AutoStartBox.Checked += (_, _) => CommitAutoStart(true);
        AutoStartBox.Unchecked += (_, _) => CommitAutoStart(false);
        StartMenuBox.Checked += (_, _) => CommitStartMenu(true);
        StartMenuBox.Unchecked += (_, _) => CommitStartMenu(false);

        // Page 2: 功能模块
        Toggle(MediaEnabledBox, enabled =>
        {
            _bridge.SetMedia(enabled);
            UpdateDependentStates();
            SyncToolbarLayout();
        });
        Toggle(AgyQuotaBox, enabled =>
        {
            _bridge.SetProviderEnabled(AgyQuotaProviderId, enabled);
            SyncAgyAliases();
            SyncLivePreviewIsland(animate: IsLoaded && _activeTab == TabGeneral);
            SyncAgySyncRow();
            SyncToolbarLayout();
        });
        AgySyncToolButton.Click += (_, _) => _bridge.ApplyOpenAgySyncToolUrl();
        AgyRestoreHiddenButton.Click += (_, _) =>
        {
            if (_loading) return;
            _bridge.ApplyRestoreHiddenAgyAccounts();
            SyncAgyAliases();
        };
        Toggle(WeatherBox, enabled =>
        {
            _bridge.SetWeather(enabled);
            SyncToolbarLayout();
        });
        Toggle(AirPodsModuleBox, enabled =>
        {
            _bridge.SetAirPodsEnabled(enabled);
            UpdateDependentStates();
        });
        Toggle(ShelfModuleBox, enabled =>
        {
            _bridge.SetShelfEnabled(enabled);
            UpdateDependentStates();
            SyncToolbarLayout();
        });
        ToolbarResetOrderButton.Click += (_, _) =>
        {
            if (_loading) return;
            _bridge.ApplyResetToolbarLayout();
            SyncToolbarLayout(forceRebuild: true);
        };
        ClipRetentionSegRoot.SizeChanged += (_, _) =>
        {
            if (PageModules.Visibility == Visibility.Visible)
                _clipRetSeg?.ApplyCurrent(animate: false);
        };
        FilesRetentionSegRoot.SizeChanged += (_, _) =>
        {
            if (PageModules.Visibility == Visibility.Visible)
                _filesRetSeg?.ApplyCurrent(animate: false);
        };
        ClipCustomRetentionBox.LostFocus += (_, _) => CommitCustomRetention(isClipboard: true);
        ClipCustomRetentionBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitCustomRetention(isClipboard: true);
            e.Handled = true;
        };
        ClipCustomUnitButton.Click += (_, _) => ToggleCustomRetentionUnit(isClipboard: true);
        FilesCustomRetentionBox.LostFocus += (_, _) => CommitCustomRetention(isClipboard: false);
        FilesCustomRetentionBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitCustomRetention(isClipboard: false);
            e.Handled = true;
        };
        FilesCustomUnitButton.Click += (_, _) => ToggleCustomRetentionUnit(isClipboard: false);

        ContentScroll.PreviewMouseWheel += OnContentScrollPreviewMouseWheel;
        ContentScroll.ScrollChanged += (_, e) =>
        {
            if (!_smoothScrollHooked || !ReferenceEquals(e.OriginalSource, ContentScroll)) return;
            if (Math.Abs(e.VerticalOffset - _scrollTargetOffset) > 1.0 && Math.Abs(e.VerticalChange) > 0.01)
            {
                StopSmoothScroll();
                return;
            }
            PageShift.Y = e.VerticalOffset - _visualScrollOffset;
        };
        ContentScroll.PreviewMouseDown += (_, _) => StopSmoothScroll();

        // Page 3: 音乐与歌词
        EnableMediaQuickButton.Click += (_, _) =>
        {
            _bridge.SetMedia(true);
            MirrorCheckBox(MediaEnabledBox, true);
            UpdateDependentStates();
        };
        TimingDrawer.Expanded += (_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ScrollToLyricTimingSection));
        RetentionDrawer.Expanded += (_, _) => RefreshSegmentLabelsAndPosition(animate: false);
        ClearWeatherButton.Click += (_, _) =>
        {
            _locationGeneration++;
            if (!_bridge.TryClearWeatherLocation())
            {
                Status(DetectStatus, Loc.Settings.ResetFailed, ok: false);
                return;
            }
            LatBox.Clear();
            LonBox.Clear();
            RegionBox.Clear();
            Status(DetectStatus, Loc.Pick("Location cleared", "已清除天气位置"), ok: true);
        };
        Deactivated += (_, _) => CloseHelp();
        ContentScroll.ScrollChanged += (_, e) =>
        {
            if (e.VerticalChange != 0 || e.HorizontalChange != 0) CloseHelp();
        };
        Toggle(PulseBox, _bridge.SetPulse);
        Toggle(EarDetectionBox, _bridge.SetAirPodsEarDetection);
        Toggle(IgnoreBrowserMediaBox, _bridge.ApplyIgnoreBrowserMedia);
        Toggle(BackgroundMusicOrbBox, _bridge.ApplyBackgroundMusicOrbEnabled);
        Toggle(LyricsBox, _bridge.SetLyrics);
        Toggle(LyricsAmllBox, _bridge.ApplyLyricsUseAmllTtml);
        Toggle(LyricsLrclibBox, _bridge.ApplyLyricsUseLrclib);
        Toggle(LyricAutoLatencyBox, enabled =>
        {
            _bridge.ApplyLyricAutoLatencyEnabled(enabled);
            SyncLyricAutoLatency();
        });
        LyricOffsetHeadphoneResetButton.Click += (_, _) => ResetHeadphoneLyricOffsetToZero();
        LyricOffsetTrackResetButton.Click += (_, _) => ResetCurrentTrackLyricOffsetToZero();
        LyricOffsetTrackClearAllButton.Click += (_, _) => ClearAllTrackLyricOffsets();
        OpenNetEaseGuideButton.Click += (_, _) => OpenNetEaseSmtcGuide();

        SegRoot.SizeChanged += (_, _) =>
        {
            if (PageMusic.Visibility == Visibility.Visible)
                _lyricSeg?.ApplyCurrent(animate: false);
        };

        LyricOffsetSlider.ValueChanged += (_, _) =>
        {
            if (_loading || _syncingOffset) return;

            var ms = (int)Math.Round(LyricOffsetSlider.Value);
            _syncingOffset = true;
            LyricOffsetBox.Text = ms.ToString();
            _syncingOffset = false;
            _bridge.SetLyricOffset(ms);
            SyncLyricAutoLatency();
        };
        LyricOffsetBox.LostFocus += (_, _) => CommitLyricOffset();
        LyricOffsetBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitLyricOffset();
            e.Handled = true;
        };

        LyricOffsetHeadphoneSlider.ValueChanged += (_, _) =>
        {
            if (_loading || _syncingOffset) return;

            var ms = (int)Math.Round(LyricOffsetHeadphoneSlider.Value);
            _syncingOffset = true;
            LyricOffsetHeadphoneBox.Text = ms.ToString();
            _syncingOffset = false;
            UpdateLyricOffsetHeadphoneResetVisibility(ms);
            _bridge.SetLyricOffsetHeadphone(ms);
            SyncLyricAutoLatency();
        };
        LyricOffsetHeadphoneBox.LostFocus += (_, _) => CommitLyricOffset(headphone: true);
        LyricOffsetHeadphoneBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitLyricOffset(headphone: true);
            e.Handled = true;
        };

        LyricOffsetTrackSlider.ValueChanged += (_, _) =>
        {
            if (_loading || _syncingOffset) return;
            if (_currentTrackOffsetTarget is not { } target) return;

            var ms = (int)Math.Round(LyricOffsetTrackSlider.Value);
            _syncingOffset = true;
            LyricOffsetTrackBox.Text = ms.ToString(CultureInfo.InvariantCulture);
            _syncingOffset = false;
            UpdateLyricOffsetTrackResetVisibility(ms);
            _bridge.ApplyTrackLyricOffset(target.TrackKey, ms);
            SyncTrackLyricOffsetSavedRow();
            SyncLyricAutoLatency();
        };
        LyricOffsetTrackBox.LostFocus += (_, _) => CommitTrackLyricOffset();
        LyricOffsetTrackBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitTrackLyricOffset();
            e.Handled = true;
        };

        // Page 4: 天气与位置
        // 位置三项一起提交：坐标与行政区是一组，分开写会出现
        // "坐标已换、行政区还是上一个地方"的中间状态，而预警就是按行政区筛的
        LatBox.LostFocus += (_, _) => CommitLocation();
        LonBox.LostFocus += (_, _) => CommitLocation();
        RegionBox.LostFocus += (_, _) => CommitLocation();
        LatBox.KeyDown += CommitOnEnter;
        LonBox.KeyDown += CommitOnEnter;
        RegionBox.KeyDown += CommitOnEnter;

        DetectButton.Click += (_, _) => _ = DetectLocationAsync();

        // Page 5: 全局热键
        ExpandHotkeyBox.PreviewKeyDown += (_, e) => CaptureHotkey(HotkeyKind.Expand, e);
        DotHotkeyBox.PreviewKeyDown += (_, e) => CaptureHotkey(HotkeyKind.Dot, e);

        // Page 6: 软件更新与关于页外链
        Toggle(AutoCheckUpdatesBox, _bridge.ApplyAutoCheckUpdates);
        UpdateCheckButton.Click += (_, _) => _ = RunCheckForUpdatesAsync();
        UpdateNowButton.Click += (_, _) => _ = RunDownloadAndApplyUpdateAsync();
        UpdateCancelButton.Click += (_, _) => _bridge.ApplyCancelUpdateDownload();
        UpdateSkipButton.Click += (_, _) => _bridge.ApplySkipCurrentUpdate();
        UpdatePreviewButton.Click += (_, _) => _bridge.ApplyPreviewUpdateAnimation();
        UpdateReleasePageButton.Click += (_, _) =>
        {
            if (_bridge.OpenReleasePage is not null)
                _bridge.ApplyOpenReleasePage();
            else if (!string.IsNullOrWhiteSpace(_currentUpdateSnapshot.AvailableUpdate?.ReleaseUrl))
                OpenExternalUrl(_currentUpdateSnapshot.AvailableUpdate.ReleaseUrl);
        };

        ClearClipboardButton.Click += (_, _) => HandleClearDataClick(ClearDataTarget.Clipboard);
        ClearFilesButton.Click += (_, _) => HandleClearDataClick(ClearDataTarget.Files);
        ClearRecentMediaButton.Click += (_, _) => HandleClearDataClick(ClearDataTarget.RecentMedia);
        OpenConfigFolderButton.Click += (_, _) => _bridge.OpenConfigFolder();
        ExportConfigButton.Click += (_, _) => HandleExportConfigClick(shareable: false);
        ExportShareableButton.Click += (_, _) => HandleExportConfigClick(shareable: true);
        ImportConfigButton.Click += (_, _) => HandleImportConfigClick();

        FeedbackCategorySegRoot.SizeChanged += (_, _) =>
        {
            if (PageAbout.Visibility == Visibility.Visible)
                _feedbackCategorySeg?.ApplyCurrent(animate: false);
        };
        FeedbackMessageBox.TextChanged += (_, _) =>
        {
            SyncFeedbackInputState();
            if (_lastFeedbackResult is not null)
            {
                _lastFeedbackResult = null;
                FeedbackStatusText.Visibility = Visibility.Collapsed;
            }
        };
        FeedbackMessageBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                _ = HandleSubmitFeedbackAsync();
            }
        };
        FeedbackContactBox.TextChanged += (_, _) => SyncFeedbackInputState();
        FeedbackSubmitButton.Click += (_, _) => _ = HandleSubmitFeedbackAsync();

        Button[] aboutLinks = [AboutMyRepoButton, AboutWebsiteButton, AboutLicenseButton];
        foreach (var linkButton in aboutLinks)
        {
            linkButton.Click += (_, _) =>
            {
                if (linkButton.Tag is string url && !string.IsNullOrWhiteSpace(url))
                    OpenExternalUrl(url);
            };
        }

        // 重置与窗口通用动作
        RetrySaveButton.Click += (_, _) =>
        {
            _bridge.Config.TrySave(out _);
            UpdateSaveFeedback();
        };
        ResetPageButton.Click += (_, _) => HandleResetCurrentPage();
        ResetAllButton.Click += (_, _) => ShowResetAllConfirm(show: true);
        ResetAllCancelButton.Click += (_, _) => ShowResetAllConfirm(show: false);
        ResetAllConfirmButton.Click += (_, _) => HandleResetAllConfirmed();
        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        FullScreenButton.Click += (_, _) => ToggleFullScreen();
        CloseButton.Click += (_, _) => Close();

        SidebarHeader.MouseLeftButtonDown += OnTitleBarDrag;
        PageHeader.MouseLeftButtonDown += OnTitleBarDrag;
        SizeChanged += (_, _) => UpdateShape();

        // F11 切换全屏；Esc 先收起下拉列表 / 退出全屏，否则关闭窗口。
        PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var hasMainMod = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != ModifierKeys.None;

            // 正在录热键时由录入路径接管；无主修饰键的 F11 / Esc 仍允许全屏与退出，避免焦点被锁死
            if ((ExpandHotkeyBox.IsKeyboardFocusWithin || DotHotkeyBox.IsKeyboardFocusWithin)
                && (hasMainMod || key is not (Key.F11 or Key.Escape)))
                return;

            if (key == Key.F11 && !hasMainMod)
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }

            if (key != Key.Escape || hasMainMod) return;
            if (CloseHelp(restoreFocus: true))
            {
                e.Handled = true;
                return;
            }

            if (FindOpenCombo(_pages[_activeTab]) is { } combo)
            {
                combo.IsDropDownOpen = false;
                combo.Focus();
                e.Handled = true;
                return;
            }

            if (_isFullScreen)
            {
                SetFullScreen(false);
                e.Handled = true;
                return;
            }

            // 未提交的输入由 OnClosing 统一提交（与 Alt+F4 等其他关窗途径同一条路径）
            Close();
            e.Handled = true;
        };
    }

    private static SettingsSection? SectionForTab(int tabIndex) => NavigationPages[tabIndex] switch
    {
        SettingsNavigationTarget.General => SettingsSection.General,
        SettingsNavigationTarget.Features => SettingsSection.Modules,
        SettingsNavigationTarget.Music => SettingsSection.Music,
        SettingsNavigationTarget.Shortcuts => SettingsSection.Hotkeys,
        _ => null
    };

    private void HandleResetCurrentPage()
    {
        if (SectionForTab(_activeTab) is not { } section) return;

        if (_activeTab == TabHotkeys)
        {
            _awaitingTest = null;
            _testTimeout.Stop();
        }

        _resetPageSucceeded = _bridge.ApplyResetSection(section);

        if (Loc.Current != _bridge.Config.Language)
            Loc.SetLanguage(_bridge.Config.Language);


        SyncFromBridgeCore(forceFields: true);
        ApplyLocalization(animateSegments: false);
        SnapSwitchesInTab(_activeTab);

        Status(ResetPageFeedbackText,
            _resetPageSucceeded ? Loc.Settings.ResetPageDone : Loc.Settings.ResetFailed,
            ok: _resetPageSucceeded);
        _resetPageFeedbackTimer.Stop();
        _resetPageFeedbackTimer.Start();
    }

    private void ShowResetAllConfirm(bool show)
    {
        var moveFocus = show
            ? ResetAllButton.IsKeyboardFocusWithin
            : ResetAllConfirmRow.IsKeyboardFocusWithin;
        ResetAllButton.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        ResetAllConfirmRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLoaded) return;
        if (show && moveFocus) ResetAllCancelButton.Focus();
        else if (!show && moveFocus) ResetAllButton.Focus();
    }

    private void OnSwitchPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not CheckBox box || !box.IsEnabled || e.IsRepeat) return;
        if (e.Key != Key.Space) return;

        box.IsChecked = !(box.IsChecked == true);
        e.Handled = true;
    }

    private void OnSwitchKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not CheckBox box || !box.IsEnabled || e.IsRepeat) return;
        if (e.Key != Key.Enter) return;

        box.IsChecked = !(box.IsChecked == true);
        e.Handled = true;
    }

    private void OnNavPillPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not RadioButton rb || !rb.IsEnabled || e.IsRepeat) return;
        if (e.Key != Key.Space) return;

        rb.IsChecked = true;
        e.Handled = true;
    }

    private void OnNavPillKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not RadioButton rb || !rb.IsEnabled || e.IsRepeat) return;
        if (e.Key != Key.Enter) return;

        rb.IsChecked = true;
        e.Handled = true;
    }

    private void HandleResetAllConfirmed()
    {
        _awaitingTest = null;
        _testTimeout.Stop();
        DetectStatus.Visibility = Visibility.Collapsed;
        ResetPendingClearConfirm();
        ShowResetAllConfirm(show: false);

        _resetPageFeedbackTimer.Stop();
        ResetPageFeedbackText.Visibility = Visibility.Collapsed;
        var succeeded = _bridge.ApplyResetAll();

        if (Loc.Current != _bridge.Config.Language)
            Loc.SetLanguage(_bridge.Config.Language);

        SyncFromBridgeCore(forceFields: true);
        ApplyLocalization(animateSegments: false);
        SnapSwitchesInTab(_activeTab);

        _resetAllSucceeded = succeeded;
        UpdateSaveFeedback();
        _resetAllFeedbackTimer.Stop();
        _resetAllFeedbackTimer.Start();
    }

    private void ClearResetAllFeedback()
    {
        _resetAllFeedbackTimer.Stop();
        _resetAllSucceeded = null;
        UpdateSaveFeedback();
    }

    private void OnSaveStatusChanged()
    {
        if (_isClosed || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnSaveStatusChanged);
            return;
        }
        ClearResetAllFeedback();
    }

    private void UpdateSaveFeedback()
    {
        var failed = _bridge.LastSaveError is not null;
        var readOnly = _bridge.Config.IsReadOnly;
        RetrySaveButton.Visibility = failed && !readOnly ? Visibility.Visible : Visibility.Collapsed;
        var showError = failed || _resetAllSucceeded == false;
        FooterLiveDot.Background = showError ? BadBrush : _resetAllSucceeded == true ? FeedbackOkBrush : FooterIdleDotBrush;
        FooterLiveText.Foreground = showError ? BadBrush : _resetAllSucceeded == true ? FeedbackOkBrush : FooterIdleTextBrush;
        FooterLiveText.Text = _resetAllSucceeded == false ? Loc.Settings.ResetFailed
            : failed ? (readOnly ? Loc.Settings.SaveReadOnly : Loc.Settings.SaveFailed)
            : _resetAllSucceeded == true ? Loc.Settings.ResetAllDone
            : Loc.Settings.FooterLiveBadge;
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url)
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // 无默认浏览器或策略阻止时静默忽略，防止界面异常
        }
    }

    private void Toggle(CheckBox box, Action<bool> set)
    {
        box.Checked += (_, _) => { if (!_loading) { AnimateSwitchKnob(box, turnedOn: true); set(true); } };
        box.Unchecked += (_, _) => { if (!_loading) { AnimateSwitchKnob(box, turnedOn: false); set(false); } };
    }

    /// <summary>
    /// 实时点击开关时的 FLIP 过冲弹动物理：静态落位已由模板 Trigger 立即定位到真实 ON/OFF，
    /// 此处从旧端反向偏移 ±18 DIP 滑回 0（开启时保留 +3 DIP 轻柔过冲再回稳）。
    /// </summary>
    private void AnimateSwitchKnob(CheckBox box, bool turnedOn)
    {
        if (MotionPreferences.IsReducedMotion)
        {
            SnapSwitch(box);
            return;
        }
        if (!IsLoaded) return;
        box.ApplyTemplate();
        if (box.Template?.FindName("Knob", box) is not Border knob) return;

        if (knob.RenderTransform is not TranslateTransform tt || tt.IsFrozen)
        {
            tt = new TranslateTransform();
            knob.RenderTransform = tt;
        }

        if (turnedOn)
        {
            var anim = new DoubleAnimationUsingKeyFrames();
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(-18.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(3.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130)))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(250)))
            {
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
            tt.BeginAnimation(TranslateTransform.XProperty, anim);
        }
        else
        {
            var anim = new DoubleAnimation
            {
                From = 18.0,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(160),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            tt.BeginAnimation(TranslateTransform.XProperty, anim);
        }
    }

    private void MirrorCheckBox(CheckBox target, bool value)
    {
        if (target.IsChecked == value) return;
        var prev = _loading;
        _loading = true;
        target.IsChecked = value;
        _loading = prev;
    }

    private void SnapSwitchesInTab(int tabIndex)
    {
        switch (tabIndex)
        {
            case TabGeneral:
                SnapSwitch(DotModeBox);
                SnapSwitch(HoverAutoExpandBox);
                SnapSwitch(AutoStartBox);
                SnapSwitch(StartMenuBox);
                break;

            case TabModules:
                SnapSwitch(MediaEnabledBox);
                SnapSwitch(AgyQuotaBox);
                SnapSwitch(WeatherBox);
                SnapSwitch(AirPodsModuleBox);
                SnapSwitch(ShelfModuleBox);
                foreach (var (_, _, box, _) in _providerBoxes)
                {
                    SnapSwitch(box);
                }
                foreach (var row in _toolbarRows)
                {
                    SnapSwitch(row.VisibleToggle);
                }
                break;

            case TabMusic:
                SnapSwitch(PulseBox);
                SnapSwitch(EarDetectionBox);
                SnapSwitch(IgnoreBrowserMediaBox);
                SnapSwitch(BackgroundMusicOrbBox);
                SnapSwitch(LyricsBox);
                SnapSwitch(LyricsAmllBox);
                SnapSwitch(LyricsLrclibBox);
                SnapSwitch(LyricAutoLatencyBox);
                break;

            case TabAbout:
                SnapSwitch(AutoCheckUpdatesBox);
                SnapSwitch(FeedbackIncludeEnvBox);
                break;
        }
    }

    /// <summary>
    /// 让首次显现页面上的胶囊开关直接落到真实 ON/OFF 视觉位，
    /// 既避免切页时全页开关齐刷刷向右扫，也确保无等待离屏截图准确呈现当前状态。
    /// </summary>
    private static void SnapSwitch(CheckBox box)
    {
        box.ApplyTemplate();
        if (box.Template?.FindName("Knob", box) is not Border knob)
            return;

        if (knob.RenderTransform is TranslateTransform tt && !tt.IsFrozen)
        {
            tt.BeginAnimation(TranslateTransform.XProperty, null);
            tt.X = 0;
        }
    }

    private void CommitOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitLocation();
        e.Handled = true;
    }

    private static readonly Brush LyricLatencyMatchedDotBrush = Frozen(0xFF, 0x1F, 0x9D, 0x4D);
    private static readonly Brush LyricLatencyGenericWirelessDotBrush = Frozen(0xFF, 0xB8, 0x6B, 0x09);
    private static readonly Brush LyricLatencyWiredDotBrush = Frozen(0xFF, 0x8B, 0x89, 0x81);

    private void SyncLyricActiveSource()
    {
        var enabled = _bridge.Config.MediaEnabled && _bridge.Config.LyricsEnabled;
        var source = enabled ? _bridge.CurrentLyricSource : LyricSourceKind.None;
        var status = Loc.Settings.LyricActiveSourceStatus(source, enabled);
        LyricActiveSourceText.Text = status;
        AutomationProperties.SetName(LyricActiveSourceText, status);

        LyricActiveSourceDot.Background = !enabled
            ? LyricLatencyWiredDotBrush
            : source != LyricSourceKind.None
                ? LyricLatencyMatchedDotBrush
                : LyricLatencyGenericWirelessDotBrush;
    }

    private TrackLyricOffsetTarget? _currentTrackOffsetTarget;

    private void SyncLyricAutoLatency()
    {
        var autoEnabled = _bridge.LyricAutoLatencyEnabled;
        var output = _bridge.GetCurrentAudioOutput?.Invoke();
        var manualHpMs = _bridge.Config.LyricOffsetHeadphoneMs;
        var manualSpeakerMs = _bridge.Config.LyricOffsetMs;
        var calDeltaMs = _bridge.GetPipelineCalibrationDeltaMs?.Invoke() ?? 0;
        var trackOffsetMs = _currentTrackOffsetTarget is { } curTarget
            ? _bridge.Config.GetTrackLyricOffsetMs(curTarget.TrackKey)
            : 0;
        var status = Loc.Settings.LyricAutoLatencyStatus(
            output, autoEnabled, manualHpMs, calDeltaMs, manualSpeakerMs, trackOffsetMs);
        LyricAutoLatencyText.Text = status;
        AutomationProperties.SetName(LyricAutoLatencyText, status);

        LyricAutoLatencyDot.Background = !autoEnabled
            ? LyricLatencyWiredDotBrush
            : Loc.Settings.IsMatchedAudioLatencyProfile(output)
                ? LyricLatencyMatchedDotBrush
                : output is { OutputLatencyMs: > 0 }
                    ? LyricLatencyGenericWirelessDotBrush
                    : LyricLatencyWiredDotBrush;

        var hint = autoEnabled
            ? Loc.Settings.LyricOffsetCardHint
            : Loc.Settings.LyricOffsetManualCardHint;
        LyricOffsetHintText.Text = hint;
        AutomationProperties.SetHelpText(LyricAutoLatencyText, hint);
        AutomationProperties.SetHelpText(LyricOffsetSlider, hint);
        AutomationProperties.SetHelpText(LyricOffsetBox, hint);
        AutomationProperties.SetHelpText(LyricOffsetHeadphoneSlider, hint);
        AutomationProperties.SetHelpText(LyricOffsetHeadphoneBox, hint);
    }

    private void UpdateLyricOffsetHeadphoneResetVisibility(int headphoneOffsetMs)
    {
        LyricOffsetHeadphoneResetButton.Visibility = headphoneOffsetMs != 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateLyricOffsetTrackResetVisibility(int trackOffsetMs)
    {
        LyricOffsetTrackResetButton.Visibility = _currentTrackOffsetTarget.HasValue && trackOffsetMs != 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SyncTrackLyricOffsetSavedRow()
    {
        var savedCount = _bridge.Config.TrackLyricOffsetCount;
        LyricOffsetTrackSavedRow.Visibility = savedCount > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (savedCount > 0)
        {
            var text = Loc.Settings.LyricOffsetTrackSavedCount(savedCount);
            LyricOffsetTrackSavedText.Text = text;
            AutomationProperties.SetName(LyricOffsetTrackSavedText, text);
        }
    }

    private void SyncTrackLyricOffset(bool forceFields)
    {
        var target = _bridge.CurrentTrackOffsetTarget;
        var targetChanged = _currentTrackOffsetTarget != target;
        _currentTrackOffsetTarget = target;

        if (target is { } t)
        {
            var label = string.IsNullOrWhiteSpace(t.Artist) ? t.Title : $"{t.Title} — {t.Artist}";
            LyricOffsetTrackNameText.Text = label;
            LyricOffsetTrackNameText.ToolTip = label;
            AutomationProperties.SetName(LyricOffsetTrackNameText, label);
            LyricOffsetTrackControlsGrid.IsEnabled = true;
            LyricOffsetTrackControlsGrid.Opacity = 1.0;

            var clamped = Math.Clamp(
                _bridge.Config.GetTrackLyricOffsetMs(t.TrackKey),
                AppConfig.MinTrackLyricOffsetMs,
                AppConfig.MaxTrackLyricOffsetMs);
            if (forceFields || targetChanged || !LyricOffsetTrackBox.IsKeyboardFocusWithin)
            {
                var prevSync = _syncingOffset;
                _syncingOffset = true;
                LyricOffsetTrackSlider.Value = clamped;
                LyricOffsetTrackBox.Text = clamped.ToString(CultureInfo.InvariantCulture);
                _syncingOffset = prevSync;
                UpdateLyricOffsetTrackResetVisibility(clamped);
            }
        }
        else
        {
            var idleText = Loc.Settings.LyricOffsetTrackNoTrack;
            LyricOffsetTrackNameText.Text = idleText;
            LyricOffsetTrackNameText.ToolTip = null;
            AutomationProperties.SetName(LyricOffsetTrackNameText, idleText);
            LyricOffsetTrackControlsGrid.IsEnabled = false;
            LyricOffsetTrackControlsGrid.Opacity = 0.45;

            var prevSync = _syncingOffset;
            _syncingOffset = true;
            LyricOffsetTrackSlider.Value = 0;
            LyricOffsetTrackBox.Text = "0";
            _syncingOffset = prevSync;
            UpdateLyricOffsetTrackResetVisibility(0);
        }

        SyncTrackLyricOffsetSavedRow();
    }

    private void ResetCurrentTrackLyricOffsetToZero()
    {
        if (_loading || _currentTrackOffsetTarget is not { } target) return;

        var wasFocused = LyricOffsetTrackResetButton.IsKeyboardFocusWithin;
        _syncingOffset = true;
        LyricOffsetTrackSlider.Value = 0;
        LyricOffsetTrackBox.Text = "0";
        _syncingOffset = false;
        UpdateLyricOffsetTrackResetVisibility(0);
        if (wasFocused && LyricOffsetTrackSlider.IsEnabled)
            LyricOffsetTrackSlider.Focus();

        if (_bridge.Config.GetTrackLyricOffsetMs(target.TrackKey) != 0)
            _bridge.ApplyTrackLyricOffset(target.TrackKey, 0);
        SyncTrackLyricOffsetSavedRow();
        SyncLyricAutoLatency();
    }

    private void ClearAllTrackLyricOffsets()
    {
        if (_loading) return;

        var wasFocused = LyricOffsetTrackClearAllButton.IsKeyboardFocusWithin;
        _bridge.ApplyClearTrackLyricOffsets();
        SyncTrackLyricOffset(forceFields: true);
        SyncLyricAutoLatency();
        if (wasFocused && LyricOffsetTrackSlider.IsEnabled)
            LyricOffsetTrackSlider.Focus();
    }

    private void CommitTrackLyricOffset()
    {
        if (_loading || _currentTrackOffsetTarget is not { } target) return;

        var saved = _bridge.Config.GetTrackLyricOffsetMs(target.TrackKey);
        if (TryParseLyricOffsetMs(LyricOffsetTrackBox.Text, out var ms))
        {
            ms = Math.Clamp(ms, AppConfig.MinTrackLyricOffsetMs, AppConfig.MaxTrackLyricOffsetMs);
            _syncingOffset = true;
            LyricOffsetTrackSlider.Value = ms;
            LyricOffsetTrackBox.Text = ms.ToString(CultureInfo.InvariantCulture);
            _syncingOffset = false;
            UpdateLyricOffsetTrackResetVisibility(ms);

            if (ms != saved)
                _bridge.ApplyTrackLyricOffset(target.TrackKey, ms);
            SyncTrackLyricOffsetSavedRow();
            SyncLyricAutoLatency();
        }
        else
        {
            var current = Math.Clamp(saved, AppConfig.MinTrackLyricOffsetMs, AppConfig.MaxTrackLyricOffsetMs);
            _syncingOffset = true;
            LyricOffsetTrackSlider.Value = current;
            LyricOffsetTrackBox.Text = current.ToString(CultureInfo.InvariantCulture);
            _syncingOffset = false;
            UpdateLyricOffsetTrackResetVisibility(current);
        }
    }

    private void ResetHeadphoneLyricOffsetToZero()
    {
        if (_loading) return;

        var wasFocused = LyricOffsetHeadphoneResetButton.IsKeyboardFocusWithin;
        _syncingOffset = true;
        LyricOffsetHeadphoneSlider.Value = 0;
        LyricOffsetHeadphoneBox.Text = "0";
        _syncingOffset = false;
        UpdateLyricOffsetHeadphoneResetVisibility(0);
        if (wasFocused && LyricOffsetHeadphoneSlider.IsEnabled)
            LyricOffsetHeadphoneSlider.Focus();

        if (_bridge.Config.LyricOffsetHeadphoneMs != 0)
            _bridge.SetLyricOffsetHeadphone(0);
        SyncLyricAutoLatency();
    }

    internal static bool TryParseLyricOffsetMs(string? raw, out int ms)
    {
        ms = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var normalized = raw.Trim()
            .Replace('\u2212', '-')
            .Replace('\uFF0D', '-')
            .Replace('\uFF0B', '+');
        return int.TryParse(
            normalized,
            NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out ms);
    }

    private void CommitLyricOffset(bool headphone = false)
    {
        if (_loading) return;

        var slider = headphone ? LyricOffsetHeadphoneSlider : LyricOffsetSlider;
        var box = headphone ? LyricOffsetHeadphoneBox : LyricOffsetBox;
        var saved = headphone ? _bridge.Config.LyricOffsetHeadphoneMs : _bridge.Config.LyricOffsetMs;

        if (TryParseLyricOffsetMs(box.Text, out var ms))
        {
            ms = Math.Clamp(ms, -1000, 1000);
            _syncingOffset = true;
            slider.Value = ms;
            box.Text = ms.ToString(CultureInfo.InvariantCulture);
            _syncingOffset = false;
            if (headphone) UpdateLyricOffsetHeadphoneResetVisibility(ms);

            if (ms != saved)
            {
                if (headphone) _bridge.SetLyricOffsetHeadphone(ms);
                else _bridge.SetLyricOffset(ms);
            }
            SyncLyricAutoLatency();
        }
        else
        {
            var current = Math.Clamp(saved, -1000, 1000);
            _syncingOffset = true;
            slider.Value = current;
            box.Text = current.ToString(CultureInfo.InvariantCulture);
            _syncingOffset = false;
            if (headphone) UpdateLyricOffsetHeadphoneResetVisibility(current);
        }
    }

    // ================= 分段选择器（语言 / 外观模式 / 歌词翻译） =================

    private static readonly UiLanguage[] LangSegmentItems =
    [
        UiLanguage.En,
        UiLanguage.Zh,
    ];

    private static readonly SurfaceThemeMode[] ThemeSegmentModes =
    [
        SurfaceThemeMode.Auto,
        SurfaceThemeMode.Dark,
        SurfaceThemeMode.Light,
    ];

    private static readonly MonitorTargetMode[] MonitorTargetOptions =
    [
        MonitorTargetMode.Primary,
        MonitorTargetMode.Specific,
        MonitorTargetMode.FollowCursor,
    ];

    private static readonly IslandScalePreset[] IslandScaleOptions =
    [
        IslandScalePreset.Compact,
        IslandScalePreset.Standard,
        IslandScalePreset.Large,
    ];

    private static readonly FullscreenBehavior[] FullscreenBehaviorOptions =
    [
        FullscreenBehavior.AutoHide,
        FullscreenBehavior.GamesOnly,
        FullscreenBehavior.AlwaysShow,
    ];

    private static readonly LyricTranslationMode[] SegmentModes =
    [
        LyricTranslationMode.Both,
        LyricTranslationMode.TranslationOnly,
        LyricTranslationMode.OriginalOnly,
    ];

    private static readonly ClipboardRetentionMode[] ClipRetentionOptions =
    [
        ClipboardRetentionMode.OneHour,
        ClipboardRetentionMode.FiveHours,
        ClipboardRetentionMode.TwelveHours,
        ClipboardRetentionMode.OneDay,
        ClipboardRetentionMode.SevenDays,
        ClipboardRetentionMode.Never,
        ClipboardRetentionMode.Custom,
    ];

    private static readonly FilesRetentionMode[] FilesRetentionOptions =
    [
        FilesRetentionMode.OneHour,
        FilesRetentionMode.FiveHours,
        FilesRetentionMode.TwelveHours,
        FilesRetentionMode.OneDay,
        FilesRetentionMode.ClearOnExit,
        FilesRetentionMode.Custom,
    ];

    private static readonly FeedbackCategory[] FeedbackCategoryOptions =
    [
        FeedbackCategory.Bug,
        FeedbackCategory.Feature,
        FeedbackCategory.Other,
    ];

    private const double SegFontSize = 12.5;
    private const double DisplaySegFontSize = 11.5;
    private const double CompactRetentionFontSize = 10.5;
    private static readonly Thickness DefaultSegPadding = new(14, 7, 14, 7);
    private static readonly Thickness CompactSegPadding = new(11, 6, 11, 6);
    private static readonly Thickness DisplaySegPadding = new(9, 5.5, 9, 5.5);
    private static readonly Thickness RetentionSegPadding = new(6.5, 3.5, 6.5, 3.5);

    private SlidingSegmentStrip<UiLanguage>? _langSeg;
    private SlidingSegmentStrip<SurfaceThemeMode>? _themeSeg;
    private SlidingSegmentStrip<MonitorTargetMode>? _monitorTargetSeg;
    private SlidingSegmentStrip<IslandScalePreset>? _islandScaleSeg;
    private SlidingSegmentStrip<FullscreenBehavior>? _fullscreenSeg;
    private SlidingSegmentStrip<ClipboardRetentionMode>? _clipRetSeg;
    private SlidingSegmentStrip<FilesRetentionMode>? _filesRetSeg;
    private SlidingSegmentStrip<LyricTranslationMode>? _lyricSeg;
    private SlidingSegmentStrip<FeedbackCategory>? _feedbackCategorySeg;

    private FontFamily ResolveUiFont()
        => (TryFindResource("UiFont") as FontFamily) ?? new FontFamily("Microsoft YaHei UI, Segoe UI");

    private FontFamily ResolveIconFont()
        => (TryFindResource("IconFont") as FontFamily) ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

    private static string SurfaceThemeOptionLabel(SurfaceThemeMode mode) => mode switch
    {
        SurfaceThemeMode.Dark => Loc.Settings.SurfaceDark,
        SurfaceThemeMode.Light => Loc.Settings.SurfaceLight,
        _ => Loc.Settings.SurfaceAuto,
    };

    private static string MonitorTargetOptionLabel(MonitorTargetMode mode) => mode switch
    {
        MonitorTargetMode.Specific => Loc.Settings.MonitorTargetSpecific,
        MonitorTargetMode.FollowCursor => Loc.Settings.MonitorTargetFollowCursor,
        _ => Loc.Settings.MonitorTargetPrimary,
    };

    private static string IslandScaleOptionLabel(IslandScalePreset preset) => preset switch
    {
        IslandScalePreset.Compact => Loc.Settings.IslandScaleCompact,
        IslandScalePreset.Large => Loc.Settings.IslandScaleLarge,
        _ => Loc.Settings.IslandScaleStandard,
    };

    private static string FullscreenBehaviorOptionLabel(FullscreenBehavior behavior) => behavior switch
    {
        FullscreenBehavior.GamesOnly => Loc.Settings.FullscreenGamesOnly,
        FullscreenBehavior.AlwaysShow => Loc.Settings.FullscreenAlwaysShow,
        _ => Loc.Settings.FullscreenAutoHide,
    };

    private static string FeedbackCategoryOptionLabel(FeedbackCategory category) => category switch
    {
        FeedbackCategory.Feature => Loc.Settings.FeedbackCategoryFeature,
        FeedbackCategory.Other => Loc.Settings.FeedbackCategoryOther,
        _ => Loc.Settings.FeedbackCategoryBug,
    };

    private void BuildSegmentStrips()
    {
        var uiFont = ResolveUiFont();
        var cellStyle = TryFindResource("SegmentCellStyle") as Style;

        _langSeg ??= new SlidingSegmentStrip<UiLanguage>(
            LangSegRoot,
            LangSegmentItems,
            Loc.LanguageOptionLabel,
            picked => { if (!_loading) _bridge.ApplyLanguage(picked); },
            uiFont,
            new Thickness(13, 6.5, 13, 6.5),
            cellStyle: cellStyle);

        _themeSeg ??= new SlidingSegmentStrip<SurfaceThemeMode>(
            ThemeSegRoot,
            ThemeSegmentModes,
            SurfaceThemeOptionLabel,
            picked => { if (!_loading) _bridge.ApplySurfaceTheme(picked); },
            uiFont,
            CompactSegPadding,
            cellStyle: cellStyle);

        _monitorTargetSeg ??= new SlidingSegmentStrip<MonitorTargetMode>(
            MonitorTargetSegRoot,
            MonitorTargetOptions,
            MonitorTargetOptionLabel,
            picked =>
            {
                if (_loading) return;
                _bridge.ApplyMonitorTarget(picked);
                if (picked == MonitorTargetMode.Specific
                    && string.IsNullOrWhiteSpace(_bridge.TargetMonitorDeviceName))
                {
                    var monitors = _bridge.AvailableMonitors;
                    var fallback = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
                    if (fallback is not null && !string.IsNullOrWhiteSpace(fallback.DeviceName))
                        _bridge.ApplyTargetMonitorDeviceName(fallback.DeviceName);
                }
                SyncMonitorSelector();
            },
            uiFont,
            DisplaySegPadding,
            DisplaySegFontSize,
            cellStyle: cellStyle);

        _islandScaleSeg ??= new SlidingSegmentStrip<IslandScalePreset>(
            IslandScaleSegRoot,
            IslandScaleOptions,
            IslandScaleOptionLabel,
            picked =>
            {
                if (_loading) return;
                _bridge.ApplyIslandScale(picked);
                PlayLivePreviewPulse();
            },
            uiFont,
            DisplaySegPadding,
            DisplaySegFontSize,
            cellStyle: cellStyle);

        _fullscreenSeg ??= new SlidingSegmentStrip<FullscreenBehavior>(
            FullscreenBehaviorSegRoot,
            FullscreenBehaviorOptions,
            FullscreenBehaviorOptionLabel,
            picked => { if (!_loading) _bridge.ApplyFullscreenBehavior(picked); },
            uiFont,
            DisplaySegPadding,
            DisplaySegFontSize,
            cellStyle: cellStyle);

        _clipRetSeg ??= new SlidingSegmentStrip<ClipboardRetentionMode>(
            ClipRetentionSegRoot,
            ClipRetentionOptions,
            Loc.Settings.ClipboardRetentionOptionLabel,
            picked =>
            {
                if (_loading) return;
                _bridge.ApplyClipboardRetention(picked);
                SyncCustomRetentionControls(forceText: true);
            },
            uiFont,
            RetentionSegPadding,
            CompactRetentionFontSize,
            6.5,
            cellStyle);

        _filesRetSeg ??= new SlidingSegmentStrip<FilesRetentionMode>(
            FilesRetentionSegRoot,
            FilesRetentionOptions,
            Loc.Settings.FilesRetentionOptionLabel,
            picked =>
            {
                if (_loading) return;
                _bridge.ApplyFilesRetention(picked);
                SyncCustomRetentionControls(forceText: true);
            },
            uiFont,
            RetentionSegPadding,
            CompactRetentionFontSize,
            6.5,
            cellStyle);

        _lyricSeg ??= new SlidingSegmentStrip<LyricTranslationMode>(
            SegRoot,
            SegmentModes,
            Loc.LyricTranslationLabel,
            picked => { if (!_loading) _bridge.SetLyricTranslation(picked); },
            uiFont,
            DefaultSegPadding,
            cellStyle: cellStyle);

        _feedbackCategorySeg ??= new SlidingSegmentStrip<FeedbackCategory>(
            FeedbackCategorySegRoot,
            FeedbackCategoryOptions,
            FeedbackCategoryOptionLabel,
            picked => _feedbackCategory = picked,
            uiFont,
            CompactSegPadding,
            DisplaySegFontSize,
            cellStyle: cellStyle);
    }

    /// <summary>
    /// 语言切换后立即刷新各组滑动分段条的文案与白胶囊宽度/位置，避免旧尺寸残影或错位。
    /// </summary>
    private void RefreshSegmentLabelsAndPosition(bool animate)
    {
        var generalVisible = PageGeneral.Visibility == Visibility.Visible;
        var modulesVisible = PageModules.Visibility == Visibility.Visible && ShelfRetentionPanel.Visibility == Visibility.Visible;
        var musicVisible = PageMusic.Visibility == Visibility.Visible;
        var aboutVisible = PageAbout.Visibility == Visibility.Visible;

        _langSeg?.SyncCurrentSilently(Loc.Current);
        _themeSeg?.SyncCurrentSilently(_bridge.SurfaceTheme);
        _monitorTargetSeg?.SyncCurrentSilently(_bridge.MonitorTarget);
        _islandScaleSeg?.SyncCurrentSilently(_bridge.IslandScale);
        _fullscreenSeg?.SyncCurrentSilently(_bridge.FullscreenBehavior);
        _clipRetSeg?.SyncCurrentSilently(_bridge.Config.ClipboardRetention);
        _filesRetSeg?.SyncCurrentSilently(_bridge.Config.FilesRetention);
        _feedbackCategorySeg?.SyncCurrentSilently(_feedbackCategory);

        _langSeg?.RefreshLabelsAndLayout(generalVisible, animate, Dispatcher, () => _isClosed, () => PageGeneral.Visibility == Visibility.Visible);
        _themeSeg?.RefreshLabelsAndLayout(generalVisible, animate, Dispatcher, () => _isClosed, () => PageGeneral.Visibility == Visibility.Visible);
        _monitorTargetSeg?.RefreshLabelsAndLayout(generalVisible, animate, Dispatcher, () => _isClosed, () => PageGeneral.Visibility == Visibility.Visible);
        _islandScaleSeg?.RefreshLabelsAndLayout(generalVisible, animate, Dispatcher, () => _isClosed, () => PageGeneral.Visibility == Visibility.Visible);
        _fullscreenSeg?.RefreshLabelsAndLayout(generalVisible, animate, Dispatcher, () => _isClosed, () => PageGeneral.Visibility == Visibility.Visible);
        _clipRetSeg?.RefreshLabelsAndLayout(modulesVisible, animate: false, Dispatcher, () => _isClosed, () => PageModules.Visibility == Visibility.Visible && ShelfRetentionPanel.Visibility == Visibility.Visible);
        _filesRetSeg?.RefreshLabelsAndLayout(modulesVisible, animate: false, Dispatcher, () => _isClosed, () => PageModules.Visibility == Visibility.Visible && ShelfRetentionPanel.Visibility == Visibility.Visible);
        _lyricSeg?.RefreshLabelsAndLayout(musicVisible, animate: false, Dispatcher, () => _isClosed, () => PageMusic.Visibility == Visibility.Visible);
        _feedbackCategorySeg?.RefreshLabelsAndLayout(aboutVisible, animate: false, Dispatcher, () => _isClosed, () => PageAbout.Visibility == Visibility.Visible);
    }

    private static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    // ================= 120fps 平滑滚轮与自定义留存时长 =================

    private void OnContentScrollPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isClosed || _renderingSuspended || e.Delta == 0 || MotionPreferences.IsReducedMotion) return;
        var maxScroll = ContentScroll.ScrollableHeight;
        if (maxScroll <= 0.5) return;

        if (!_smoothScrollHooked)
        {
            if (_pageSwapActive) EndPageTransition();
            _visualScrollOffset = _scrollTargetOffset = ContentScroll.VerticalOffset;
            CacheMovingSurface(_pages[_activeTab]);
            _scrollLastTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnSmoothScrollRendering;
            _smoothScrollHooked = true;
        }

        _scrollTargetOffset = Math.Clamp(_scrollTargetOffset - (e.Delta * 0.85), 0.0, maxScroll);
        // Commit one layout offset per wheel input, not one per animation frame.
        ContentScroll.ScrollToVerticalOffset(_scrollTargetOffset);
        e.Handled = true;
    }

    private void OnSmoothScrollRendering(object? sender, EventArgs e)
    {
        if (!_smoothScrollHooked) return;
        if (_isClosed || MotionPreferences.IsReducedMotion)
        {
            if (!_isClosed) ContentScroll.ScrollToVerticalOffset(_scrollTargetOffset);
            StopSmoothScroll();
            return;
        }

        var nowTicks = Stopwatch.GetTimestamp();
        var dt = _scrollLastTicks > 0
            ? Math.Clamp((nowTicks - _scrollLastTicks) / (double)Stopwatch.Frequency, 0.001, 0.05)
            : (1.0 / TargetTimelineFrameRate);
        _scrollLastTicks = nowTicks;

        var maxScroll = ContentScroll.ScrollableHeight;
        _scrollTargetOffset = Math.Clamp(_scrollTargetOffset, 0.0, maxScroll);
        var diff = _scrollTargetOffset - _visualScrollOffset;

        if (Math.Abs(diff) < 0.35 || maxScroll <= 0.5)
        {
            ContentScroll.ScrollToVerticalOffset(_scrollTargetOffset);
            StopSmoothScroll();
            return;
        }

        var alpha = 1.0 - Math.Exp(-22.0 * dt);
        _visualScrollOffset += diff * alpha;
        PageShift.Y = ContentScroll.VerticalOffset - _visualScrollOffset;
    }

    private void ScrollToLyricTimingSection()
    {
        if (_isClosed || _activeTab != TabMusic || !TimingDrawer.IsExpanded) return;
        StopSmoothScroll();
        ContentScroll.UpdateLayout();
        var targetY = TimingDrawer.TranslatePoint(new Point(0, 0), PageMusic).Y;
        var desired = Math.Clamp(targetY - 12.0, 0.0, ContentScroll.ScrollableHeight);
        if (_renderingSuspended || MotionPreferences.IsReducedMotion || ContentScroll.ScrollableHeight <= 0.5)
        {
            ContentScroll.ScrollToVerticalOffset(desired);
            return;
        }

        if (_pageSwapActive) EndPageTransition();
        _visualScrollOffset = ContentScroll.VerticalOffset;
        _scrollTargetOffset = desired;
        CacheMovingSurface(_pages[_activeTab]);
        _scrollLastTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnSmoothScrollRendering;
        _smoothScrollHooked = true;
        ContentScroll.ScrollToVerticalOffset(_scrollTargetOffset);
    }

    private void StopSmoothScroll()
    {
        if (!_smoothScrollHooked) return;
        CompositionTarget.Rendering -= OnSmoothScrollRendering;
        _smoothScrollHooked = false;
        _scrollLastTicks = 0;
        PageShift.Y = 0;
        if (!_pageSwapActive && _activeTab >= 0) _pages[_activeTab].CacheMode = null;
    }

    private void SyncCustomRetentionControls(bool forceText)
    {
        var cfg = _bridge.Config;
        var shelfOn = cfg.ShelfEnabled;
        var clipCustom = shelfOn && cfg.ClipboardRetention == ClipboardRetentionMode.Custom;
        var filesCustom = shelfOn && cfg.FilesRetention == FilesRetentionMode.Custom;

        ClipCustomRetentionRow.Visibility = clipCustom ? Visibility.Visible : Visibility.Collapsed;
        FilesCustomRetentionRow.Visibility = filesCustom ? Visibility.Visible : Visibility.Collapsed;

        _syncingRetention = true;
        try
        {
            var clipMin = AppConfig.ClampCustomRetentionMinutes(cfg.ClipboardCustomRetentionMinutes);
            if (forceText || !ClipCustomRetentionBox.IsKeyboardFocusWithin)
            {
                _clipCustomUnitIsHours = clipMin >= 60 && (clipMin % 60 == 0);
                ClipCustomRetentionBox.Text = (_clipCustomUnitIsHours ? clipMin / 60 : clipMin).ToString(CultureInfo.InvariantCulture);
            }
            UpdateRetentionUnitButton(ClipCustomUnitButton, isClipboard: true, _clipCustomUnitIsHours);

            var filesMin = AppConfig.ClampCustomRetentionMinutes(cfg.FilesCustomRetentionMinutes);
            if (forceText || !FilesCustomRetentionBox.IsKeyboardFocusWithin)
            {
                _filesCustomUnitIsHours = filesMin >= 60 && (filesMin % 60 == 0);
                FilesCustomRetentionBox.Text = (_filesCustomUnitIsHours ? filesMin / 60 : filesMin).ToString(CultureInfo.InvariantCulture);
            }
            UpdateRetentionUnitButton(FilesCustomUnitButton, isClipboard: false, _filesCustomUnitIsHours);
        }
        finally
        {
            _syncingRetention = false;
        }
    }

    private static void UpdateRetentionUnitButton(Button button, bool isClipboard, bool isHours)
    {
        var unitText = isHours ? Loc.Settings.RetentionUnitHours : Loc.Settings.RetentionUnitMinutes;
        button.Content = unitText;
        AutomationProperties.SetName(
            button,
            isClipboard
                ? Loc.Pick($"Clipboard retention unit: {unitText}", $"剪贴板留存单位：{unitText}")
                : Loc.Pick($"File shelf retention unit: {unitText}", $"文件板留存单位：{unitText}"));
        AutomationProperties.SetHelpText(button, Loc.Settings.RetentionUnitToggleTooltip);
    }

    private void ToggleCustomRetentionUnit(bool isClipboard)
    {
        if (_loading || _syncingRetention) return;

        if (isClipboard)
        {
            _clipCustomUnitIsHours = !_clipCustomUnitIsHours;
            UpdateRetentionUnitButton(ClipCustomUnitButton, isClipboard: true, _clipCustomUnitIsHours);
            CommitCustomRetention(isClipboard: true);
        }
        else
        {
            _filesCustomUnitIsHours = !_filesCustomUnitIsHours;
            UpdateRetentionUnitButton(FilesCustomUnitButton, isClipboard: false, _filesCustomUnitIsHours);
            CommitCustomRetention(isClipboard: false);
        }
    }

    private void CommitCustomRetention(bool isClipboard)
    {
        if (_loading || _syncingRetention) return;

        var box = isClipboard ? ClipCustomRetentionBox : FilesCustomRetentionBox;
        var unitBtn = isClipboard ? ClipCustomUnitButton : FilesCustomUnitButton;
        var isHours = isClipboard ? _clipCustomUnitIsHours : _filesCustomUnitIsHours;

        if (int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawVal) && rawVal > 0)
        {
            var rawMinutes = isHours
                ? (long)rawVal * 60L
                : rawVal;
            var clampedMinutes = AppConfig.ClampCustomRetentionMinutes((int)Math.Clamp(rawMinutes, AppConfig.MinCustomRetentionMinutes, AppConfig.MaxCustomRetentionMinutes));

            var displayIsHours = isHours && clampedMinutes >= 60 && (clampedMinutes % 60 == 0);
            if (isClipboard) _clipCustomUnitIsHours = displayIsHours;
            else _filesCustomUnitIsHours = displayIsHours;

            _syncingRetention = true;
            try
            {
                box.Text = (displayIsHours ? clampedMinutes / 60 : clampedMinutes).ToString(CultureInfo.InvariantCulture);
                UpdateRetentionUnitButton(unitBtn, isClipboard, displayIsHours);
            }
            finally
            {
                _syncingRetention = false;
            }

            if (isClipboard) _bridge.ApplyClipboardCustomRetentionMinutes(clampedMinutes);
            else _bridge.ApplyFilesCustomRetentionMinutes(clampedMinutes);
        }
        else
        {
            SyncCustomRetentionControls(forceText: true);
        }
    }

    private sealed class SegmentRadioButton : RadioButton
    {
        public Action? ActivateAction { get; set; }
        public Action<int>? NavigateStepAction { get; set; }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key is Key.Space or Key.Enter)
            {
                if (!e.IsRepeat)
                    ActivateAction?.Invoke();
                e.Handled = true;
                return;
            }

            if (e.Key is Key.Left or Key.Up)
            {
                NavigateStepAction?.Invoke(-1);
                e.Handled = true;
                return;
            }

            if (e.Key is Key.Right or Key.Down)
            {
                NavigateStepAction?.Invoke(+1);
                e.Handled = true;
                return;
            }

            base.OnKeyDown(e);
        }
    }

    /// <summary>
    /// 可复用横向滑动分段选择器：底层半透明文案 + 滑动白色实心胶囊 + 顶层透明 RadioButton 按钮组，
    /// 保持 Grid.Children 中唯一 Border 子节点为指示器，兼容所有离线几何与截图测试。
    /// </summary>
    private sealed class SlidingSegmentStrip<T> where T : struct, Enum
    {
        private readonly Grid _root;
        private readonly T[] _options;
        private readonly Func<T, string> _getLabel;
        private readonly Action<T> _onSelected;
        private readonly TextBlock[] _lightLabels;
        private readonly TextBlock[] _hitLabels;
        private readonly SegmentRadioButton[] _cells;
        private readonly Border _indicator;
        private readonly TextBlock _indicatorLabel;
        private readonly TranslateTransform _shift;
        private readonly StackPanel _hitRow;
        private string _groupLabel = string.Empty;

        public T Current { get; private set; }

        public SlidingSegmentStrip(
            Grid root,
            T[] options,
            Func<T, string> getLabel,
            Action<T> onSelected,
            FontFamily uiFont,
            Thickness padding,
            double fontSize = SegFontSize,
            double cornerRadius = 7.5,
            Style? cellStyle = null)
        {
            _root = root;
            _options = options;
            _getLabel = getLabel;
            _onSelected = onSelected;
            Current = options[0];

            root.Children.Clear();

            var lightRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            _lightLabels = new TextBlock[options.Length];

            _indicatorLabel = new TextBlock
            {
                Foreground = Frozen(0xFF, 0x14, 0x14, 0x13),
                FontFamily = uiFont,
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            _shift = new TranslateTransform();
            _indicator = new Border
            {
                Background = Frozen(0xFF, 0xFF, 0xFF, 0xFF),
                BorderBrush = Frozen(0x14, 0x14, 0x14, 0x13),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(cornerRadius),
                HorizontalAlignment = HorizontalAlignment.Left,
                RenderTransform = _shift,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Color.FromRgb(0x14, 0x14, 0x13),
                    BlurRadius = 6,
                    ShadowDepth = 1.5,
                    Direction = 270,
                    Opacity = 0.10,
                },
                Child = _indicatorLabel,
            };

            _hitRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
            };
            KeyboardNavigation.SetDirectionalNavigation(_hitRow, KeyboardNavigationMode.Contained);
            _hitLabels = new TextBlock[options.Length];
            _cells = new SegmentRadioButton[options.Length];

            var groupName = $"ShimaSeg_{Guid.NewGuid():N}_{root.Name}";
            var lightBrush = Frozen(0xFF, 0x69, 0x67, 0x5F);
            for (var i = 0; i < options.Length; i++)
            {
                var label = getLabel(options[i]);
                var lightTb = new TextBlock
                {
                    Text = label,
                    Foreground = lightBrush,
                    FontFamily = uiFont,
                    FontSize = fontSize,
                    Margin = padding,
                };
                _lightLabels[i] = lightTb;
                lightRow.Children.Add(lightTb);

                var hitTb = new TextBlock
                {
                    Text = label,
                    FontFamily = uiFont,
                    FontSize = fontSize,
                    Opacity = 0,
                };
                _hitLabels[i] = hitTb;

                var capturedIndex = i;
                var cell = new SegmentRadioButton
                {
                    GroupName = groupName,
                    Padding = padding,
                    Cursor = Cursors.Hand,
                    Focusable = true,
                    IsChecked = i == 0,
                    Content = hitTb,
                };
                if (cellStyle is not null)
                    cell.Style = cellStyle;
                AutomationProperties.SetName(cell, label);

                // UI Automation 的 SelectionItem.Select 只触发 Checked，不触发 Click。
                // 程序同步先更新 Current，同值不会回写。保留 Click 兼容直接路由点击。
                cell.Checked += (_, _) => CommitSelection(capturedIndex);
                cell.Click += (_, _) => ActivateIndex(capturedIndex);
                cell.ActivateAction = () => ActivateIndex(capturedIndex);
                cell.NavigateStepAction = delta => NavigateFrom(capturedIndex, delta);

                _cells[i] = cell;
                _hitRow.Children.Add(cell);
            }

            root.Children.Add(lightRow);
            root.Children.Add(_indicator);
            root.Children.Add(_hitRow);
        }

        private void ActivateIndex(int index)
        {
            if (index < 0 || index >= _options.Length) return;
            _cells[index].IsChecked = true;
        }

        private void CommitSelection(int index)
        {
            var picked = _options[index];
            if (EqualityComparer<T>.Default.Equals(Current, picked)) return;

            Select(picked, animate: _root.IsLoaded, _root.Dispatcher, () => false);
            _onSelected(picked);
        }

        private void NavigateFrom(int currentIndex, int delta)
        {
            if (_options.Length == 0) return;
            var nextIndex = (currentIndex + delta + _options.Length) % _options.Length;
            _cells[nextIndex].Focus();
            ActivateIndex(nextIndex);
        }

        public void SetAccessibility(string groupLabel, string? helpText)
        {
            _groupLabel = groupLabel;
            AutomationProperties.SetName(_root, groupLabel);
            if (!string.IsNullOrWhiteSpace(helpText))
                AutomationProperties.SetHelpText(_root, helpText);

            for (var i = 0; i < _options.Length; i++)
            {
                var label = _getLabel(_options[i]);
                AutomationProperties.SetName(_cells[i], label);
                AutomationProperties.SetHelpText(_cells[i], string.IsNullOrWhiteSpace(groupLabel) ? null : $"{groupLabel}: {label}");
            }
        }

        public void SyncCurrentSilently(T value)
        {
            Current = value;
            var index = Array.IndexOf(_options, value);
            if (index >= 0 && index < _cells.Length && _cells[index].IsChecked != true)
                _cells[index].IsChecked = true;
        }

        public void Select(T value, bool animate, Dispatcher dispatcher, Func<bool> isClosed)
        {
            Current = value;
            var index = Array.IndexOf(_options, value);
            if (index < 0) return;

            if (_cells[index].IsChecked != true)
                _cells[index].IsChecked = true;
            _indicatorLabel.Text = _getLabel(_options[index]);

            if (animate && _hitRow.Children[index] is FrameworkElement cell && cell.ActualWidth >= 1)
            {
                Apply(index, animate: true);
                return;
            }

            if (!_root.IsLoaded && _hitRow.Children[index] is FrameworkElement measured && measured.ActualWidth >= 1)
            {
                Apply(index, animate: false);
                return;
            }

            dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                () =>
                {
                    if (!isClosed() && EqualityComparer<T>.Default.Equals(Current, value)) Apply(index, animate);
                });
        }

        public void ApplyCurrent(bool animate)
        {
            var index = Array.IndexOf(_options, Current);
            if (index < 0) return;
            if (_cells[index].IsChecked != true)
                _cells[index].IsChecked = true;
            _indicatorLabel.Text = _getLabel(_options[index]);
            Apply(index, animate);
        }

        public void RefreshLabelsAndLayout(
            bool isVisibleNow,
            bool animate,
            Dispatcher dispatcher,
            Func<bool> isClosed,
            Func<bool> isPageVisible)
        {
            for (var i = 0; i < _options.Length; i++)
            {
                var label = _getLabel(_options[i]);
                _lightLabels[i].Text = label;
                _hitLabels[i].Text = label;
                AutomationProperties.SetName(_cells[i], label);
                if (string.IsNullOrWhiteSpace(_groupLabel))
                    _cells[i].ClearValue(AutomationProperties.HelpTextProperty);
                else
                    AutomationProperties.SetHelpText(_cells[i], $"{_groupLabel}: {label}");
            }

            _indicatorLabel.Text = _getLabel(Current);
            _root.InvalidateMeasure();

            if (isVisibleNow)
            {
                _root.UpdateLayout();
                ApplyCurrent(animate);
            }

            if (!animate)
            {
                dispatcher.BeginInvoke(
                    DispatcherPriority.Loaded,
                    () =>
                    {
                        if (!isClosed() && isPageVisible())
                            ApplyCurrent(animate: false);
                    });
            }
        }

        private void Apply(int index, bool animate)
        {
            if (index < 0 || index >= _hitRow.Children.Count) return;

            var cell = (FrameworkElement)_hitRow.Children[index];
            if (cell.ActualWidth < 1) return;

            var left = cell.TranslatePoint(new Point(0, 0), _hitRow).X;
            var width = cell.ActualWidth;

            _indicator.Height = cell.ActualHeight;

            if (!animate || MotionPreferences.IsReducedMotion)
            {
                _indicator.BeginAnimation(WidthProperty, null);
                _shift.BeginAnimation(TranslateTransform.XProperty, null);

                _indicator.Width = width;
                _shift.X = left;
                return;
            }

            var slide = new DoubleAnimation
            {
                To = left,
                Duration = TimeSpan.FromMilliseconds(240),
                EasingFunction = new BackEase { Amplitude = 0.18, EasingMode = EasingMode.EaseOut },
            };

            var resize = new DoubleAnimation
            {
                To = width,
                Duration = slide.Duration,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };

            _shift.BeginAnimation(TranslateTransform.XProperty, slide);
            _indicator.BeginAnimation(WidthProperty, resize);
        }
    }

    // ================= 位置 =================

    internal readonly record struct LocationCommitDecision(
        bool ShouldCommitToBridge,
        double? CommitLatitude,
        double? CommitLongitude,
        string? CommitRegion,
        string FormattedLatitude,
        string FormattedLongitude,
        string FormattedRegion);

    internal static bool HasPendingCoordinateDraft(string? latText, string? lonText)
    {
        var latValid = ParseValidLatitude(latText).HasValue;
        var lonValid = ParseValidLongitude(lonText).HasValue;
        var latBlank = string.IsNullOrWhiteSpace(latText);
        var lonBlank = string.IsNullOrWhiteSpace(lonText);
        return (latValid && lonBlank) || (lonValid && latBlank);
    }

    internal static LocationCommitDecision EvaluateLocationCommit(
        string? latText,
        string? lonText,
        string? regionText,
        double? currentConfigLat,
        double? currentConfigLon,
        string? currentConfigRegion,
        bool focusWithinCoordPair)
    {
        var lat = ParseValidLatitude(latText);
        var lon = ParseValidLongitude(lonText);
        var region = string.IsNullOrWhiteSpace(regionText) ? null : regionText.Trim();
        var regionChanged = !string.Equals(region, currentConfigRegion, StringComparison.Ordinal);

        // 1. 经纬度均有效：成对提交并规范化显示
        if (lat is not null && lon is not null)
        {
            return new LocationCommitDecision(
                ShouldCommitToBridge: true,
                CommitLatitude: lat,
                CommitLongitude: lon,
                CommitRegion: region,
                FormattedLatitude: Fmt(lat),
                FormattedLongitude: Fmt(lon),
                FormattedRegion: region ?? "");
        }

        // 2. 两项均为空或均非法：清空手动坐标回到系统定位，并保存行政区
        if (lat is null && lon is null)
        {
            return new LocationCommitDecision(
                ShouldCommitToBridge: true,
                CommitLatitude: null,
                CommitLongitude: null,
                CommitRegion: region,
                FormattedLatitude: "",
                FormattedLongitude: "",
                FormattedRegion: region ?? "");
        }

        // 3. 逐框录入中的半填草稿（仅一边有效，另一边尚未填写或输入非法）：
        //    保留刚填好的有效一侧，防止从纬度切到经度触发 LostFocus 时把纬度抹空；
        //    绝不向配置写入半个坐标，仅在焦点离开坐标对且行政区有改动时提交行政区。
        var keptLat = lat is not null ? Fmt(lat) : "";
        var keptLon = lon is not null ? Fmt(lon) : "";
        var shouldCommitRegionOnly = !focusWithinCoordPair && regionChanged;

        return new LocationCommitDecision(
            ShouldCommitToBridge: shouldCommitRegionOnly,
            CommitLatitude: currentConfigLat,
            CommitLongitude: currentConfigLon,
            CommitRegion: region,
            FormattedLatitude: keptLat,
            FormattedLongitude: keptLon,
            FormattedRegion: region ?? "");
    }

    internal void CommitLocationForTest() => CommitLocation();

    private void CommitLocation()
    {
        if (_loading) return;

        var focusWithinCoordPair = LatBox.IsKeyboardFocusWithin || LonBox.IsKeyboardFocusWithin;
        var decision = EvaluateLocationCommit(
            LatBox.Text,
            LonBox.Text,
            RegionBox.Text,
            _bridge.Config.Latitude,
            _bridge.Config.Longitude,
            _bridge.Config.WeatherRegion,
            focusWithinCoordPair);

        if (decision.ShouldCommitToBridge)
            _bridge.SetLocation(decision.CommitLatitude, decision.CommitLongitude, decision.CommitRegion);

        LatBox.Text = decision.FormattedLatitude;
        LonBox.Text = decision.FormattedLongitude;
        RegionBox.Text = decision.FormattedRegion;
    }

    private static double? ParseValidLatitude(string? text)
        => ParseCoord(text) is { } v && v is >= -90 and <= 90 ? v : null;

    private static double? ParseValidLongitude(string? text)
        => ParseCoord(text) is { } v && v is >= -180 and <= 180 ? v : null;

    private static double? ParseCoord(string? text)
        => double.TryParse(
            (text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            && double.IsFinite(v)
            ? v
            : null;

    /// <summary>
    /// 立即跑一次定位 + 反查行政区，把结果填进输入框供用户核对后保存。
    /// </summary>
    private async Task DetectLocationAsync()
    {
        if (_isClosed) return;
        CancellationToken ct;
        try { ct = _closeCts.Token; }
        catch (ObjectDisposedException) { return; }
        if (ct.IsCancellationRequested) return;

        var generation = ++_locationGeneration;
        DetectButton.IsEnabled = false;
        Status(DetectStatus, Loc.Settings.DetectInProgress, ok: true);

        try
        {
            var initial = (LatBox.Text, LonBox.Text, RegionBox.Text);
            var here = await GeoLocation.TryResolveAsync(null, null, ct);
            if (generation != _locationGeneration || initial != (LatBox.Text, LonBox.Text, RegionBox.Text)) return;
            if (_isClosed || ct.IsCancellationRequested) return;

            if (here is not { } coord)
            {
                Status(DetectStatus, Loc.Settings.DetectFailed(GeoLocation.LastError), ok: false);
                return;
            }

            var rounded = coord.Rounded();
            LatBox.Text = Fmt(rounded.Latitude);
            LonBox.Text = Fmt(rounded.Longitude);
            // 填进框里就立刻提交：输入框没拿到过焦点，LostFocus 永远不会触发，
            // 不提交的话检测结果根本不落盘，之后任何一次设置变更（NotifyChanged → 从配置回填）还会把它冲掉
            CommitLocation();

            Status(DetectStatus, Loc.Settings.DetectCoordFound(rounded.Latitude, rounded.Longitude, coord.Source), ok: true);

            if (_isClosed || ct.IsCancellationRequested) return;
            _http ??= FastHttp.CreateClient(TimeSpan.FromSeconds(12));
            var expected = (LatBox.Text, LonBox.Text, RegionBox.Text);
            var region = await GeoLocation.TryResolveRegionAsync(_http, rounded, ct);
            if (generation != _locationGeneration || expected != (LatBox.Text, LonBox.Text, RegionBox.Text)) return;
            if (_isClosed || ct.IsCancellationRequested) return;

            if (region is { } r)
            {
                RegionBox.Text = r.ToConfigText();
                CommitLocation();
                Status(DetectStatus, Loc.Settings.DetectDone(rounded.Latitude, rounded.Longitude, r.ToString()), ok: true);
            }
            else
            {
                Status(DetectStatus, Loc.Settings.DetectRegionFailed(GeoLocation.LastError), ok: false);
            }
        }
        catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
        {
            // 窗口已关闭，忽略取消异常
        }
        catch (Exception ex)
        {
            if (_isClosed || ct.IsCancellationRequested) return;
            Status(DetectStatus, Loc.Settings.DetectError(ex.GetType().Name), ok: false);
        }
        finally
        {
            if (!_isClosed && !ct.IsCancellationRequested)
                DetectButton.IsEnabled = true;
        }
    }

    // ================= 热键 =================

    private void ShowHotkey(HotkeyKind kind)
    {
        var label = _bridge.HotkeyLabel(kind);
        var box = kind == HotkeyKind.Expand ? ExpandHotkeyBox : DotHotkeyBox;
        var status = kind == HotkeyKind.Expand ? ExpandHotkeyStatus : DotHotkeyStatus;

        box.Text = label ?? Loc.Settings.HotkeyNone;

        if (label is null)
        {
            Status(status, Loc.Settings.HotkeyAllTaken, ok: false);
        }
        else
        {
            Status(status, Loc.Settings.HotkeyRegistered, ok: true);
        }
    }

    /// <summary>
    /// 捕获组合键。只在按下"非修饰键"时成组提交 ——
    /// 边按边提交的话，按 Ctrl 那一下就会先提交一个残缺组合。
    /// </summary>
    private void CaptureHotkey(HotkeyKind kind, KeyEventArgs e)
    {
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key,
        };

        var mods = Keyboard.Modifiers;
        var hasMainMod = (mods & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != ModifierKeys.None;

        // 无主修饰键的 Tab / F11 / Esc 必须放行给焦点切换与全屏/退出路径，绝不制造键盘焦点陷阱
        if (!hasMainMod && key is Key.Tab or Key.F11 or Key.Escape)
            return;

        e.Handled = true;   // 别让空格/回车之类跑去触发按钮

        // 修饰键本身不构成组合，继续等
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System)
        {
            return;
        }

        // 无修饰键、或只有 Shift 的组合一律拒绝：单个字母做全局热键会把这个键在整个系统里吞掉，
        // Shift+字母则会吞掉全局的大写输入（与 Hotkey.TryParse 的规则一致）
        if (!hasMainMod)
        {
            Status(StatusOf(kind), Loc.Settings.HotkeyNeedModifier, ok: false);
            return;
        }

        var text = Describe(mods, key);
        if (text is null)
        {
            Status(StatusOf(kind), Loc.Settings.HotkeyUnsupportedKey, ok: false);
            return;
        }

        var applied = _bridge.SetHotkey(kind, text);

        if (applied is null)
        {
            Status(StatusOf(kind), Loc.Settings.HotkeyRegisterFailed(text), ok: false);
            BoxOf(kind).Text = _bridge.HotkeyLabel(kind) ?? Loc.Settings.HotkeyNone;
            return;
        }

        BoxOf(kind).Text = applied;
        SaveHotkey(kind, applied);

        if (_awaitingTest is { } prev && prev != kind)
        {
            _awaitingTest = null;
            _testTimeout.Stop();
            ShowHotkey(prev);
        }

        _awaitingTest = kind;
        Status(StatusOf(kind), Loc.Settings.HotkeyAwaitingPress(applied), ok: true);
        _testTimeout.Stop();
        _testTimeout.Start();
    }

    private void SaveHotkey(HotkeyKind kind, string label)
    {
        if (kind == HotkeyKind.Expand) _bridge.Config.ExpandHotkey = label;
        else _bridge.Config.DotHotkey = label;

        _bridge.Config.Save();
    }

    private void OnHotkeyFired(HotkeyKind kind)
    {
        // 事件来自岛体窗口的 WndProc，不一定在 UI 线程上
        Dispatcher.BeginInvoke(() =>
        {
            if (_awaitingTest != kind) return;
            FinishTest(fired: true);
        });
    }

    private void FinishTest(bool fired)
    {
        _testTimeout.Stop();

        if (_awaitingTest is not { } kind) return;
        _awaitingTest = null;

        Status(StatusOf(kind),
            fired
                ? Loc.Settings.HotkeyTestPassed
                : Loc.Settings.HotkeyTestTimedOut,
            ok: fired);
    }

    private TextBlock StatusOf(HotkeyKind kind)
        => kind == HotkeyKind.Expand ? ExpandHotkeyStatus : DotHotkeyStatus;

    private TextBox BoxOf(HotkeyKind kind)
        => kind == HotkeyKind.Expand ? ExpandHotkeyBox : DotHotkeyBox;

    /// <summary>
    /// 把 WPF 的按键描述成 <see cref="Hotkey"/> 能解析回去的文本。
    /// 两边必须能来回转 —— 存进配置的是这个文本，重启后由 Hotkey.TryParse 读。
    /// </summary>
    private static string? Describe(ModifierKeys mods, Key key)
    {
        var name = KeyName(key);
        if (name is null) return null;

        var parts = new List<string>(4);
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(name);

        return string.Join("+", parts);
    }

    private static string? KeyName(Key key) => key switch
    {
        >= Key.A and <= Key.Z => key.ToString(),
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
        >= Key.F1 and <= Key.F24 => key.ToString(),
        Key.Space => "Space",
        Key.Enter => "Enter",
        Key.Tab => "Tab",
        Key.Escape => "Esc",
        Key.Back => "Backspace",
        Key.Insert => "Insert",
        Key.Delete => "Delete",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Up => "Up",
        Key.Down => "Down",
        Key.Left => "Left",
        Key.Right => "Right",
        _ => null,
    };

    // ================= 系统集成 =================

    private void CommitStartMenu(bool enabled)
    {
        if (_loading) return;

        if (_bridge.SetStartMenu(enabled))
        {
            AnimateSwitchKnob(StartMenuBox, enabled);
            StartMenuStatus.Visibility = Visibility.Collapsed;
            return;
        }

        _loading = true;
        StartMenuBox.IsChecked = !enabled;
        _loading = false;

        Status(StartMenuStatus, Loc.Settings.StartMenuFailed, ok: false);
    }

    private void CommitAutoStart(bool enabled)
    {
        if (_loading) return;

        if (_bridge.SetAutoStart(enabled))
        {
            AnimateSwitchKnob(AutoStartBox, enabled);
            AutoStartStatus.Visibility = Visibility.Collapsed;
            return;
        }

        _loading = true;
        AutoStartBox.IsChecked = !enabled;
        _loading = false;

        Status(AutoStartStatus, Loc.Settings.AutoStartFailed, ok: false);
    }

    /// <summary>正常状态用近白（与整页同一档），出错才上色。</summary>
    private static string GetPageEyebrow(int index)
    {
        var isZh = Loc.Current == UiLanguage.Zh;
        return index switch
        {
            TabGeneral => isZh ? "01 · 通用与外观" : "01 · GENERAL & APPEARANCE",
            TabModules => isZh ? "02 · 功能" : "02 · FEATURES",
            TabMusic => isZh ? "03 · 音乐与歌词" : "03 · SOUND & LYRICS",
            TabPlugins => isZh ? "04 · 插件" : "04 · PLUGINS",
            TabHotkeys => isZh ? "05 · 快捷键" : "05 · SHORTCUTS",
            TabAbout => isZh ? "06 · 关于与数据" : "06 · ABOUT & DATA",
            _ => "SHIMA",
        };
    }

    private void PositionNavActivePill(int index, bool animate)
    {
        if (index < 0 || index >= _navButtons.Length) return;
        const double stepY = 43.0; // NavPill Height 39 + Margin Bottom 4
        var targetY = index * stepY;

        NavActivePillShift.BeginAnimation(TranslateTransform.YProperty, null);

        if (!animate || MotionPreferences.IsReducedMotion)
        {
            _navPillY.SnapTo(targetY);
            ApplyNavPillVisuals();
            if (!_pageSwapActive)
                StopTransitionRender();
            return;
        }

        _navPillY.SetTarget(targetY);
        ApplyNavPillVisuals();
        HookTransitionRender();
    }

    // 模板保留悬停和按下时的配色。位移和缩放统一走系统动效偏好。
    public static readonly DependencyProperty ButtonMotionProperty = DependencyProperty.RegisterAttached(
        "ButtonMotion", typeof(double), typeof(SettingsWindow), new PropertyMetadata(0d, OnButtonMotionChanged));

    public static void SetButtonMotion(DependencyObject target, double value) => target.SetValue(ButtonMotionProperty, value);
    public static double GetButtonMotion(DependencyObject target) => (double)target.GetValue(ButtonMotionProperty);

    private readonly HashSet<Border> _movingButtons = [];

    private static void OnButtonMotionChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Border border || GetWindow(border) is not SettingsWindow owner
            || owner._isClosed || MotionPreferences.IsReducedMotion) return;

        var value = (double)e.NewValue;
        if (value == 0 && !owner._movingButtons.Contains(border)) return;
        owner._movingButtons.Add(border);
        var scale = border.RenderTransform is ScaleTransform;
        var animation = new DoubleAnimation
        {
            To = scale && value == 0 ? 1 : value,
            Duration = TimeSpan.FromMilliseconds(scale && value != 0 ? 80 : 150),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        if (value == 0)
        {
            animation.Completed += (_, _) =>
            {
                if (GetButtonMotion(border) == 0) owner._movingButtons.Remove(border);
            };
        }

        if (border.RenderTransform.IsFrozen)
            border.RenderTransform = border.RenderTransform.Clone();
        if (border.RenderTransform is ScaleTransform sc)
        {
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
        }
        else if (border.RenderTransform is TranslateTransform slide)
        {
            slide.BeginAnimation(TranslateTransform.YProperty, animation);
        }
    }

    private void UpdatePopupAnimation() =>
        Resources["SettingsPopupAnimation"] = MotionPreferences.IsReducedMotion
            ? System.Windows.Controls.Primitives.PopupAnimation.None
            : System.Windows.Controls.Primitives.PopupAnimation.Slide;

    private void OnSystemParametersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.UIEffects) or null or "")
        {
            if (Dispatcher.CheckAccess()) ApplyMotionPreference();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(ApplyMotionPreference);
        }
    }

    internal void ApplyMotionPreference()
    {
        if (_isClosed) return;
        UpdatePopupAnimation();
        if (MotionPreferences.IsReducedMotion) FinishMotion();
    }

    private void FinishMotion()
    {
        foreach (var button in _movingButtons)
            button.RenderTransform = button.RenderTransform is ScaleTransform ? new ScaleTransform() : new TranslateTransform();
        _movingButtons.Clear();
        if (_smoothScrollHooked && !_isClosed) ContentScroll.ScrollToVerticalOffset(_scrollTargetOffset);
        StopSmoothScroll();
        EndPageTransition();
        PositionNavActivePill(_activeTab, animate: false);
        RootGrid.BeginAnimation(OpacityProperty, null);
        foreach (var scale in new[] { WindowScale, SidebarMiniIslandScale, PreviewMiniIslandScale })
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }
        SyncLivePreviewIsland(animate: false);
        _langSeg?.ApplyCurrent(animate: false);
        _themeSeg?.ApplyCurrent(animate: false);
        _monitorTargetSeg?.ApplyCurrent(animate: false);
        _islandScaleSeg?.ApplyCurrent(animate: false);
        _fullscreenSeg?.ApplyCurrent(animate: false);
        _clipRetSeg?.ApplyCurrent(animate: false);
        _filesRetSeg?.ApplyCurrent(animate: false);
        _lyricSeg?.ApplyCurrent(animate: false);
        _feedbackCategorySeg?.ApplyCurrent(animate: false);
        SnapSwitchesInTab(_activeTab);
    }

    internal void PlayWindowEntranceAnimation()
    {
        if (_isClosed) return;
        if (MotionPreferences.IsReducedMotion)
        {
            FinishMotion();
            return;
        }
        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(165))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        var scale = new DoubleAnimation(0.972, 1.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new BackEase { Amplitude = 0.16, EasingMode = EasingMode.EaseOut },
        };
        RootGrid.BeginAnimation(OpacityProperty, fade);
        WindowScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        WindowScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);

        // 侧栏迷你岛开窗轻柔呼吸一次（播完静止 = 0% 空闲 CPU）
        var breath = new DoubleAnimationUsingKeyFrames { BeginTime = TimeSpan.FromMilliseconds(130) };
        breath.KeyFrames.Add(new EasingDoubleKeyFrame(1.08, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210)))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
        });
        breath.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(460)))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        });
        SidebarMiniIslandScale.BeginAnimation(ScaleTransform.ScaleXProperty, breath);
        SidebarMiniIslandScale.BeginAnimation(ScaleTransform.ScaleYProperty, breath);
    }

    private static void ResetPageCardsTransform(FrameworkElement page)
    {
        if (page is not Panel panel) return;
        foreach (UIElement child in panel.Children)
        {
            if (child is Border card && card.RenderTransform is TranslateTransform tt && !tt.IsFrozen)
            {
                tt.BeginAnimation(TranslateTransform.YProperty, null);
                tt.Y = 0;
            }
        }
    }

    private void SetPreviewSky(bool night, bool animate)
    {
        _previewNight = night;
        var from = NightStage.Opacity;
        var to = night ? 1.0 : 0.0;
        NightStage.BeginAnimation(OpacityProperty, null);
        NightStage.Opacity = to;
        SkyCaption.Text = night ? Loc.Pick("NIGHTFALL", "夜幕") : Loc.Pick("DAYLIGHT", "白昼");
        if (!animate || !IsLoaded || MotionPreferences.IsReducedMotion || Math.Abs(from - to) < .001) return;
        NightStage.BeginAnimation(OpacityProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(510))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    private void SyncLivePreviewIsland(bool animate)
    {
        var theme = _bridge.SurfaceTheme;
        var dotMode = _bridge.Config.DotMode;
        var isLight = theme == SurfaceThemeMode.Light;
        if (_lastPreviewTheme != theme || !animate)
        {
            SetPreviewSky(_lastPreviewTheme == theme ? _previewNight : isLight, animate);
            _lastPreviewTheme = theme;
        }

        PreviewMiniIsland.Background = isLight ? PreviewLightIslandBg : PreviewDarkIslandBg;
        PreviewMiniIsland.BorderBrush = isLight ? PreviewLightIslandBorder : PreviewDarkIslandBorder;
        PreviewMiniTitle.Foreground = isLight ? PreviewLightTitleFg : PreviewDarkTitleFg;
        PreviewMiniBadge.Foreground = isLight ? PreviewLightBadgeFg : PreviewDarkBadgeFg;
        PreviewMiniDot.Fill = dotMode ? UpdateBlueDotBrush : SyncConnectedDotBrush;
        PreviewMiniBadge.Text = theme switch
        {
            SurfaceThemeMode.Dark => Loc.Settings.SurfaceDark,
            SurfaceThemeMode.Light => Loc.Settings.SurfaceLight,
            _ => Loc.Settings.SurfaceAuto,
        };

        var targetW = dotMode ? 104.0 : 172.0;
        var targetH = dotMode ? 12.0 : 32.0;
        PreviewMiniIsland.CornerRadius = new CornerRadius(targetH * 0.5);
        PreviewMiniContent.Visibility = dotMode ? Visibility.Collapsed : Visibility.Visible;

        if (!animate || !IsLoaded || MotionPreferences.IsReducedMotion)
        {
            PreviewMiniIsland.BeginAnimation(WidthProperty, null);
            PreviewMiniIsland.BeginAnimation(HeightProperty, null);
            PreviewMiniIsland.Width = targetW;
            PreviewMiniIsland.Height = targetH;
            return;
        }

        var spring = new BackEase { Amplitude = 0.28, EasingMode = EasingMode.EaseOut };
        PreviewMiniIsland.BeginAnimation(WidthProperty, new DoubleAnimation(targetW, TimeSpan.FromMilliseconds(260)) { EasingFunction = spring });
        PreviewMiniIsland.BeginAnimation(HeightProperty, new DoubleAnimation(targetH, TimeSpan.FromMilliseconds(240)) { EasingFunction = spring });
        PlayLivePreviewPulse();
    }

    private void PlayLivePreviewPulse()
    {
        if (!IsLoaded || MotionPreferences.IsReducedMotion) return;
        var pulse = new DoubleAnimationUsingKeyFrames();
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
        });
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)))
        {
            EasingFunction = new BackEase { Amplitude = 0.30, EasingMode = EasingMode.EaseOut },
        });
        PreviewMiniIslandScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        PreviewMiniIslandScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
    }

    // ================= 多显示器目标选择器 =================

    private void SyncMonitorSelector()
    {
        var isSpecific = _bridge.MonitorTarget == MonitorTargetMode.Specific;
        MonitorSelectRow.Visibility = isSpecific ? Visibility.Visible : Visibility.Collapsed;

        var monitors = _bridge.AvailableMonitors;
        MonitorSingleDisplayHintText.Visibility = isSpecific && monitors.Count <= 1
            ? Visibility.Visible
            : Visibility.Collapsed;

        var savedDevice = _bridge.TargetMonitorDeviceName;
        var choices = new List<MonitorChoiceItem>(monitors.Count + 1);
        MonitorChoiceItem? matched = null;

        foreach (var m in monitors)
        {
            var baseName = !string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName.Trim() : m.DeviceName;
            var res = m.WidthPx > 0 && m.HeightPx > 0 ? $" ({m.WidthPx}×{m.HeightPx})" : string.Empty;
            var primary = m.IsPrimary ? $" · {Loc.Settings.MonitorPrimaryBadge}" : string.Empty;
            var choice = new MonitorChoiceItem(m.DeviceName, $"{baseName}{res}{primary}", IsDisconnected: false);
            choices.Add(choice);

            if (!string.IsNullOrWhiteSpace(savedDevice)
                && string.Equals(m.DeviceName, savedDevice, StringComparison.OrdinalIgnoreCase))
            {
                matched = choice;
            }
        }

        if (!string.IsNullOrWhiteSpace(savedDevice) && matched is null)
        {
            var disconnected = new MonitorChoiceItem(
                savedDevice,
                Loc.Settings.MonitorNotConnected(savedDevice),
                IsDisconnected: true);
            choices.Insert(0, disconnected);
            matched = disconnected;
        }

        matched ??= choices.FirstOrDefault(c => !c.IsDisconnected && monitors.Any(m => m.IsPrimary && string.Equals(m.DeviceName, c.DeviceName, StringComparison.OrdinalIgnoreCase)))
            ?? choices.FirstOrDefault();

        _syncingMonitorCombo = true;
        try
        {
            MonitorSelectCombo.ItemsSource = choices;
            MonitorSelectCombo.SelectedItem = matched;
            MonitorSelectCombo.IsEnabled = choices.Count > 0;
        }
        finally
        {
            _syncingMonitorCombo = false;
        }
    }

    private void OnMonitorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _syncingMonitorCombo) return;
        if (MonitorSelectCombo.SelectedItem is not MonitorChoiceItem item) return;
        if (string.Equals(_bridge.TargetMonitorDeviceName, item.DeviceName, StringComparison.OrdinalIgnoreCase))
            return;

        _bridge.ApplyTargetMonitorDeviceName(item.DeviceName);
    }

    // ================= 右键工具栏排序与显隐 =================

    internal IReadOnlyList<Button> GetToolbarMoveUpButtonsForTest()
        => _toolbarRows.Select(r => r.MoveUpButton).ToList();

    internal IReadOnlyList<Button> GetToolbarMoveDownButtonsForTest()
        => _toolbarRows.Select(r => r.MoveDownButton).ToList();

    internal IReadOnlyList<CheckBox> GetToolbarVisibilitySwitchesForTest()
        => _toolbarRows.Select(r => r.VisibleToggle).ToList();

    internal IReadOnlyList<string> GetToolbarRowProviderIdsForTest()
        => _toolbarRows.Select(r => r.ProviderId).ToList();

    private static string ResolveToolbarLabel(ToolbarItemOption item)
    {
        if (AppConfig.DefaultToolbarOrder.Contains(item.ProviderId, StringComparer.OrdinalIgnoreCase))
            return Loc.ToolbarItemLabel(item.ProviderId);
        return !string.IsNullOrWhiteSpace(item.Label)
            ? item.Label
            : Loc.ToolbarItemLabel(item.ProviderId);
    }

    private static string BuildToolbarOrderSignature(IReadOnlyList<ToolbarItemOption> items)
    {
        if (items.Count == 0) return string.Empty;
        var sb = new System.Text.StringBuilder(items.Count * 20);
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append('|');
            sb.Append(items[i].ProviderId).Append(':').Append(items[i].Glyph);
        }
        return sb.ToString();
    }

    private void SyncToolbarLayout(bool forceRebuild = false)
    {
        var items = _bridge.ToolbarItems;
        var orderSig = BuildToolbarOrderSignature(items);
        var allHidden = items.Count > 0 && items.All(x => !x.IsVisibleInToolbar);
        ToolbarAllHiddenNotice.Visibility = allHidden ? Visibility.Visible : Visibility.Collapsed;

        // 同序同项时原位刷新标签、徽章与开关，避免打断 120fps 胶囊开关弹动动画
        if (!forceRebuild
            && string.Equals(orderSig, _toolbarOrderSignature, StringComparison.Ordinal)
            && _toolbarRows.Count == items.Count)
        {
            _syncingToolbar = true;
            try
            {
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var row = _toolbarRows[i];
                    var itemLabel = ResolveToolbarLabel(item);
                    row.LabelText.Text = itemLabel;
                    row.ModuleOffBadge.Visibility = item.IsModuleEnabled ? Visibility.Collapsed : Visibility.Visible;
                    row.ModuleOffBadgeText.Text = Loc.Settings.ToolbarModuleOffBadge;
                    row.MoveUpButton.ToolTip = Loc.Settings.ToolbarMoveUpTooltip;
                    row.MoveDownButton.ToolTip = Loc.Settings.ToolbarMoveDownTooltip;
                    row.MoveUpButton.IsEnabled = i > 0;
                    row.MoveDownButton.IsEnabled = i < items.Count - 1;
                    row.VisibleToggle.ToolTip = Loc.Settings.ToolbarToggleVisibleTooltip;
                    SyncToolbarRowAccessibility(row.MoveUpButton, row.MoveDownButton, row.VisibleToggle, itemLabel);
                    if (row.VisibleToggle.IsChecked != item.IsVisibleInToolbar)
                        row.VisibleToggle.IsChecked = item.IsVisibleInToolbar;
                    row.ContentHost.Opacity = item.IsVisibleInToolbar ? 1.0 : 0.56;
                }
            }
            finally
            {
                _syncingToolbar = false;
            }
            return;
        }

        _toolbarOrderSignature = orderSig;
        ToolbarRowsPanel.Children.Clear();
        _toolbarRows.Clear();

        var uiFont = ResolveUiFont();
        var iconFont = ResolveIconFont();
        var monoFont = (TryFindResource("MonoFont") as FontFamily) ?? new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI");
        var moveBtnStyle = TryFindResource("ToolbarMoveButton") as Style;
        var compactSwitchStyle = TryFindResource("CompactSwitch") as Style;

        var rowBg = Frozen(0xFF, 0xF3, 0xF0, 0xE6);
        var rowBorderBrush = Frozen(0xFF, 0xE4, 0xE1, 0xD5);
        var iconBg = Frozen(0xFF, 0xFA, 0xF9, 0xF5);
        var iconFg = Frozen(0xFF, 0x3E, 0x3D, 0x39);
        var labelFg = Frozen(0xFF, 0x14, 0x14, 0x13);
        var offBadgeBg = Frozen(0xFF, 0xEC, 0xE9, 0xDF);
        var offBadgeBorder = Frozen(0xFF, 0xDC, 0xD8, 0xC9);
        var offBadgeFg = Frozen(0xFF, 0x69, 0x67, 0x5F);

        _syncingToolbar = true;
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var capturedId = item.ProviderId;

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var contentHost = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0),
                    Opacity = item.IsVisibleInToolbar ? 1.0 : 0.56,
                };

                var iconBadge = new Border
                {
                    Width = 24,
                    Height = 24,
                    CornerRadius = new CornerRadius(6.5),
                    Background = iconBg,
                    BorderBrush = rowBorderBrush,
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 0, 9, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = string.IsNullOrEmpty(item.Glyph) ? "\uE71D" : item.Glyph,
                        FontFamily = iconFont,
                        FontSize = 12,
                        Foreground = iconFg,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                contentHost.Children.Add(iconBadge);

                var itemLabel = ResolveToolbarLabel(item);
                var labelText = new TextBlock
                {
                    Text = itemLabel,
                    FontFamily = uiFont,
                    FontSize = 12.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = labelFg,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                contentHost.Children.Add(labelText);

                var offBadgeText = new TextBlock
                {
                    Text = Loc.Settings.ToolbarModuleOffBadge,
                    FontFamily = monoFont,
                    FontSize = 9.5,
                    Foreground = offBadgeFg,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var offBadge = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Background = offBadgeBg,
                    BorderBrush = offBadgeBorder,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(5.5, 1, 5.5, 1),
                    Margin = new Thickness(7, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Visibility = item.IsModuleEnabled ? Visibility.Collapsed : Visibility.Visible,
                    Child = offBadgeText,
                };
                contentHost.Children.Add(offBadge);
                Grid.SetColumn(contentHost, 0);
                grid.Children.Add(contentHost);

                var movePanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0),
                };

                var moveUpBtn = new Button
                {
                    Content = "▲",
                    Tag = capturedId,
                    IsEnabled = i > 0,
                    ToolTip = Loc.Settings.ToolbarMoveUpTooltip,
                    Margin = new Thickness(0, 0, 3, 0),
                };
                if (moveBtnStyle is not null) moveUpBtn.Style = moveBtnStyle;
                moveUpBtn.Click += (_, _) => MoveToolbarItem(capturedId, -1);

                var moveDownBtn = new Button
                {
                    Content = "▼",
                    Tag = capturedId,
                    IsEnabled = i < items.Count - 1,
                    ToolTip = Loc.Settings.ToolbarMoveDownTooltip,
                };
                if (moveBtnStyle is not null) moveDownBtn.Style = moveBtnStyle;
                moveDownBtn.Click += (_, _) => MoveToolbarItem(capturedId, +1);

                movePanel.Children.Add(moveUpBtn);
                movePanel.Children.Add(moveDownBtn);
                Grid.SetColumn(movePanel, 1);
                grid.Children.Add(movePanel);

                var visibleToggle = new CheckBox
                {
                    IsChecked = item.IsVisibleInToolbar,
                    Tag = capturedId,
                    ToolTip = Loc.Settings.ToolbarToggleVisibleTooltip,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (compactSwitchStyle is not null) visibleToggle.Style = compactSwitchStyle;
                visibleToggle.Checked += (_, _) =>
                {
                    if (_loading || _syncingToolbar) return;
                    AnimateSwitchKnob(visibleToggle, turnedOn: true);
                    contentHost.Opacity = 1.0;
                    _bridge.ApplyToolbarItemVisible(capturedId, true);
                    SyncToolbarLayout();
                };
                visibleToggle.Unchecked += (_, _) =>
                {
                    if (_loading || _syncingToolbar) return;
                    AnimateSwitchKnob(visibleToggle, turnedOn: false);
                    contentHost.Opacity = 0.56;
                    _bridge.ApplyToolbarItemVisible(capturedId, false);
                    SyncToolbarLayout();
                };
                Grid.SetColumn(visibleToggle, 2);
                grid.Children.Add(visibleToggle);
                SyncToolbarRowAccessibility(moveUpBtn, moveDownBtn, visibleToggle, itemLabel);

                var rowBorder = new Border
                {
                    CornerRadius = new CornerRadius(9),
                    Background = rowBg,
                    BorderBrush = rowBorderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 5.5, 10, 5.5),
                    Margin = i < items.Count - 1 ? new Thickness(0, 0, 0, 4) : new Thickness(0),
                    Child = grid,
                };

                ToolbarRowsPanel.Children.Add(rowBorder);
                _toolbarRows.Add(new ToolbarRowRefs(
                    capturedId,
                    rowBorder,
                    contentHost,
                    labelText,
                    offBadge,
                    offBadgeText,
                    moveUpBtn,
                    moveDownBtn,
                    visibleToggle));
            }
        }
        finally
        {
            _syncingToolbar = false;
        }
    }

    private static void SyncToolbarRowAccessibility(
        Button moveUpBtn,
        Button moveDownBtn,
        CheckBox visibleToggle,
        string itemLabel)
    {
        AutomationProperties.SetName(moveUpBtn, $"{Loc.Settings.ToolbarMoveUpTooltip} {itemLabel}");
        AutomationProperties.SetHelpText(moveUpBtn, Loc.Settings.ToolbarMoveUpTooltip);
        AutomationProperties.SetName(moveDownBtn, $"{Loc.Settings.ToolbarMoveDownTooltip} {itemLabel}");
        AutomationProperties.SetHelpText(moveDownBtn, Loc.Settings.ToolbarMoveDownTooltip);
        AutomationProperties.SetName(
            visibleToggle,
            Loc.Pick($"Show {itemLabel} in toolbar", $"在工具栏显示{itemLabel}"));
        AutomationProperties.SetHelpText(visibleToggle, Loc.Settings.ToolbarToggleVisibleTooltip);
    }

    private void MoveToolbarItem(string providerId, int delta)
    {
        if (_loading || _syncingToolbar) return;

        var items = _bridge.ToolbarItems;
        var fromIndex = -1;
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
            {
                fromIndex = i;
                break;
            }
        }

        var toIndex = fromIndex + delta;
        if (fromIndex < 0 || toIndex < 0 || toIndex >= items.Count)
            return;

        var ordered = new List<string>(items.Count);
        for (var i = 0; i < items.Count; i++)
            ordered.Add(items[i].ProviderId);

        (ordered[fromIndex], ordered[toIndex]) = (ordered[toIndex], ordered[fromIndex]);
        _bridge.ApplyToolbarOrder(ordered);
        SyncToolbarLayout(forceRebuild: true);
    }

    // ================= 本地数据隐私管理与 JSON 配置导入导出 =================

    private int _localDataVersion;
    private bool _localDataVisible;
    private bool _localDataBusy;
    private bool _localDataUnavailable;
    private LocalDataUsageSnapshot? _localUsage;

    internal void RefreshLocalDataUsageForTest() => SyncLocalDataUsage();
    internal bool LocalDataBusyForTest => _localDataBusy;

    internal ConfigTransferResult ExportConfigToPathForTest(string path, bool shareable = false)
        => ExportConfigToPath(path, shareable);

    internal ConfigTransferResult ImportConfigFromPathForTest(string path) => ImportConfigFromPath(path);

    private void SetLocalDataVisible(bool visible)
    {
        if (_isClosed || _localDataVisible == visible) return;
        _localDataVisible = visible;
        if (visible) SyncLocalDataUsage();
        else _localDataVersion++;
    }

    private void SyncLocalDataUsage()
    {
        if (_isClosed || !_localDataVisible) return;
        _localDataVersion++;
        _localUsage = null;
        _localDataUnavailable = false;
        RenderLocalDataUsage();
        if (!_localDataBusy) StartLocalDataQuery();
    }

    private void StartLocalDataQuery()
    {
        _localDataBusy = true;
        var version = _localDataVersion;
        var getUsage = _bridge.GetLocalDataUsage;
        var ct = _closeCts.Token;
        _ = Task.Run(() =>
        {
            if (ct.IsCancellationRequested) return;
            LocalDataUsageSnapshot? usage = null;
            try
            {
                usage = getUsage?.Invoke() ?? LocalDataUsageSnapshot.Empty;
            }
            catch (Exception ex)
            {
                Diag.Log($"[settings] 本地数据统计失败: {ex.GetType().Name}");
            }

            if (ct.IsCancellationRequested || Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                _localDataBusy = false;
                if (_isClosed || !_localDataVisible) return;
                // 清空、切出再切回等期间的所有刷新合并为一次。过期结果不能覆盖新状态。
                if (version != _localDataVersion)
                {
                    StartLocalDataQuery();
                    return;
                }

                _localUsage = usage;
                _localDataUnavailable = usage is null;
                RenderLocalDataUsage();
            });
        });
    }

    private void RenderLocalDataUsage()
    {
        if (_localUsage is not { } usage)
        {
            LocalDataSummaryText.Text = _localDataUnavailable ? Loc.Settings.LocalDataUnavailable : Loc.Settings.LocalDataLoading;
            return;
        }

        LocalDataSummaryText.Text = Loc.Settings.LocalDataSizeSummary(
            Loc.Settings.FormatByteSize(usage.TotalBytes),
            usage.ClipboardCount,
            usage.FilesCount,
            usage.RecentMediaCount);
    }

    private void HandleClearDataClick(ClearDataTarget target)
    {
        if (_loading) return;

        if (_pendingClearTarget != target)
        {
            _pendingClearTarget = target;
            UpdateClearButtonsVisuals();
            _clearConfirmResetTimer.Stop();
            _clearConfirmResetTimer.Start();
            return;
        }

        _pendingClearTarget = null;
        _clearConfirmResetTimer.Stop();
        UpdateClearButtonsVisuals();

        // 只有底层磁盘清空返回 true 时才显示绿色成功回执；失败时亮红提示并保持按钮可立即重试
        var cleared = target switch
        {
            ClearDataTarget.Clipboard => _bridge.ApplyTryClearClipboardHistory(),
            ClearDataTarget.Files => _bridge.ApplyTryClearFileShelf(),
            _ => _bridge.ApplyTryClearRecentMediaHistory(),
        };

        SyncLocalDataUsage();
        if (cleared)
        {
            _lastClearFailed = false;
            _lastClearedFeedbackTarget = target;
            Status(DataClearFeedbackText, ClearDoneText(target), ok: true);
        }
        else
        {
            _lastClearFailed = true;
            _lastClearedFeedbackTarget = null;
            Status(DataClearFeedbackText, Loc.Settings.ClearDataFailed, ok: false);
        }

        _dataClearFeedbackTimer.Stop();
        _dataClearFeedbackTimer.Start();
    }

    private void ResetPendingClearConfirm()
    {
        _clearConfirmResetTimer.Stop();
        if (_pendingClearTarget is null) return;
        _pendingClearTarget = null;
        UpdateClearButtonsVisuals();
    }

    private void UpdateClearButtonsVisuals()
    {
        var normalStyle = TryFindResource("CompactPillButton") as Style;
        var dangerStyle = TryFindResource("CompactDangerPillButton") as Style;

        ApplyClearButtonState(ClearClipboardButton, ClearDataTarget.Clipboard, Loc.Settings.ClearClipboardButton, normalStyle, dangerStyle);
        ApplyClearButtonState(ClearFilesButton, ClearDataTarget.Files, Loc.Settings.ClearFilesButton, normalStyle, dangerStyle);
        ApplyClearButtonState(ClearRecentMediaButton, ClearDataTarget.RecentMedia, Loc.Settings.ClearRecentMediaButton, normalStyle, dangerStyle);
    }

    private void ApplyClearButtonState(Button button, ClearDataTarget target, string defaultText, Style? normalStyle, Style? dangerStyle)
    {
        var armed = _pendingClearTarget == target;
        button.Content = armed ? Loc.Settings.ClearConfirmButton : defaultText;
        var a11yName = armed
            ? target switch
            {
                ClearDataTarget.Clipboard => Loc.Pick("Confirm clear clipboard history", "确认清空剪贴板历史"),
                ClearDataTarget.Files => Loc.Pick("Confirm clear file shelf", "确认清空文件中转站"),
                _ => Loc.Pick("Confirm clear recent media history", "确认清空最近播放记录"),
            }
            : defaultText;
        AutomationProperties.SetName(button, a11yName);
        AutomationProperties.SetHelpText(button, Loc.Settings.DataPrivacyHint);
        var style = armed ? dangerStyle : normalStyle;
        if (style is not null)
            button.Style = style;
    }

    private static string ClearDoneText(ClearDataTarget target) => target switch
    {
        ClearDataTarget.Clipboard => Loc.Settings.ClearClipboardDone,
        ClearDataTarget.Files => Loc.Settings.ClearFilesDone,
        _ => Loc.Settings.ClearRecentMediaDone,
    };

    private void HandleExportConfigClick(bool shareable)
    {
        if (_loading) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = shareable ? Loc.Settings.ExportShareableDialogTitle : Loc.Settings.ExportConfigDialogTitle,
            Filter = Loc.Settings.ConfigJsonFileFilter,
            DefaultExt = ".json",
            FileName = shareable ? "shima-settings-share.json" : "shima-config.json",
            AddExtension = true,
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        ExportConfigToPath(dialog.FileName, shareable);
    }

    private void HandleImportConfigClick()
    {
        if (_loading) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.Settings.ImportConfigDialogTitle,
            Filter = Loc.Settings.ConfigJsonFileFilter,
            DefaultExt = ".json",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        ImportConfigFromPath(dialog.FileName);
    }

    private ConfigTransferResult ExportConfigToPath(string path, bool shareable)
    {
        var result = shareable ? _bridge.ApplyExportShareableConfig(path) : _bridge.ApplyExportConfig(path);
        if (result.Success)
        {
            var fileName = System.IO.Path.GetFileName(path);
            Status(
                ConfigTransferFeedbackText,
                Loc.Settings.ExportConfigDone(string.IsNullOrWhiteSpace(fileName) ? path : fileName),
                ok: true);
        }
        else
        {
            Status(ConfigTransferFeedbackText, Loc.Settings.ExportConfigFailed(result.ErrorMessage), ok: false);
        }

        _configTransferFeedbackTimer.Interval = TimeSpan.FromSeconds(4.5);
        _configTransferFeedbackTimer.Stop();
        _configTransferFeedbackTimer.Start();
        return result;
    }

    private ConfigTransferResult ImportConfigFromPath(string path)
    {
        var result = _bridge.ApplyImportConfig(path);
        var hasWarning = result.Success && !string.IsNullOrWhiteSpace(result.WarningMessage);
        if (result.Success)
        {
            if (Loc.Current != _bridge.Config.Language)
                Loc.SetLanguage(_bridge.Config.Language);

            SyncFromBridgeCore(forceFields: true);
            ApplyLocalization(animateSegments: false);
            SnapSwitchesInTab(_activeTab);

            if (hasWarning)
            {
                // 导入配置已应用但存在非致命告警（如热键注册冲突）时，以琥珀色明确展示警告内容
                ConfigTransferFeedbackText.Text = result.WarningMessage!;
                ConfigTransferFeedbackText.Foreground = WarnBrush;
                ConfigTransferFeedbackText.Visibility = Visibility.Visible;
            }
            else
            {
                Status(ConfigTransferFeedbackText, Loc.Settings.ImportConfigDone, ok: true);
            }
        }
        else
        {
            Status(ConfigTransferFeedbackText, Loc.Settings.ImportConfigFailed(result.ErrorMessage), ok: false);
        }

        _configTransferFeedbackTimer.Interval = TimeSpan.FromSeconds(hasWarning ? 7.0 : 4.5);
        _configTransferFeedbackTimer.Stop();
        _configTransferFeedbackTimer.Start();
        return result;
    }

    private static readonly Brush OkBrush = Frozen(0xFF, 0x17, 0x6B, 0x37);
    private static readonly Brush WarnBrush = Frozen(0xFF, 0x9E, 0x5A, 0x08);
    private static readonly Brush BadBrush = Frozen(0xFF, 0xB8, 0x3B, 0x2C);

    private static void Status(TextBlock target, string text, bool ok)
    {
        target.Text = text;
        target.Foreground = ok ? OkBrush : BadBrush;
        target.Visibility = Visibility.Visible;
    }

    // ================= 意见反馈（私密投递至开发者邮箱） =================

    internal Task SubmitFeedbackForTestAsync() => HandleSubmitFeedbackAsync();

    private void SyncFeedbackInputState()
    {
        var rawMsg = FeedbackMessageBox.Text ?? string.Empty;
        var normalizedLength = rawMsg.Replace("\r\n", "\n").Replace("\r", "\n").Length;
        FeedbackCharCountText.Text = Loc.Settings.FeedbackCharCount(normalizedLength, FeedbackService.MaxMessageLength);
        FeedbackMessagePlaceholderText.Visibility = string.IsNullOrEmpty(rawMsg)
            ? Visibility.Visible
            : Visibility.Collapsed;
        FeedbackContactPlaceholderText.Visibility = string.IsNullOrEmpty(FeedbackContactBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void RenderFeedbackStatus()
    {
        if (_lastFeedbackResult is not { } result)
        {
            FeedbackStatusText.Visibility = Visibility.Collapsed;
            return;
        }

        if (result.Succeeded)
        {
            Status(FeedbackStatusText, Loc.Settings.FeedbackSentSuccess, ok: true);
            return;
        }

        var errorText = result.ErrorKind switch
        {
            FeedbackErrorKind.EmptyOrTooShort => Loc.Settings.FeedbackErrorTooShort,
            FeedbackErrorKind.TooLong => Loc.Settings.FeedbackErrorTooLong,
            FeedbackErrorKind.RateLimited => Loc.Settings.FeedbackErrorRateLimited(
                result.RetryAfterSeconds > 0 ? result.RetryAfterSeconds : 60),
            FeedbackErrorKind.NetworkError => Loc.Settings.FeedbackErrorNetwork,
            _ => Loc.Settings.FeedbackErrorServer,
        };
        Status(FeedbackStatusText, errorText, ok: false);
    }

    private void SetFeedbackBusy(bool busy)
    {
        _feedbackSubmitting = busy;
        FeedbackSubmitButton.IsEnabled = !busy;
        FeedbackSubmitButton.Content = busy
            ? Loc.Settings.FeedbackSubmittingButton
            : Loc.Settings.FeedbackSubmitButton;
        FeedbackMessageBox.IsEnabled = !busy;
        FeedbackContactBox.IsEnabled = !busy;
        FeedbackIncludeEnvBox.IsEnabled = !busy;
        FeedbackCategorySegRoot.IsEnabled = !busy;
    }

    private Task InvokeOnUiAsync(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.HasShutdownStarted
            ? Task.CompletedTask
            : Dispatcher.InvokeAsync(action).Task;
    }

    private async Task HandleSubmitFeedbackAsync()
    {
        if (_feedbackSubmitting || _isClosed) return;

        var trimmed = (FeedbackMessageBox.Text ?? string.Empty)
            .Replace("\r\n", "\n")
            .Replace("\r", "\n")
            .Trim();
        if (trimmed.Length < FeedbackService.MinMessageLength)
        {
            _lastFeedbackResult = new FeedbackSubmitResult(false, FeedbackErrorKind.EmptyOrTooShort);
            RenderFeedbackStatus();
            return;
        }

        if (trimmed.Length > FeedbackService.MaxMessageLength)
        {
            _lastFeedbackResult = new FeedbackSubmitResult(false, FeedbackErrorKind.TooLong);
            RenderFeedbackStatus();
            return;
        }

        var submission = new FeedbackSubmission(
            _feedbackCategory,
            trimmed,
            string.IsNullOrWhiteSpace(FeedbackContactBox.Text) ? null : FeedbackContactBox.Text.Trim(),
            FeedbackIncludeEnvBox.IsChecked != false);

        CancellationToken ct;
        try { ct = _closeCts.Token; }
        catch (ObjectDisposedException) { return; }

        _lastFeedbackResult = null;
        FeedbackStatusText.Visibility = Visibility.Collapsed;
        SetFeedbackBusy(true);

        try
        {
            var result = await _bridge.ApplySubmitFeedbackAsync(submission, ct);
            await InvokeOnUiAsync(() =>
            {
                if (_isClosed) return;
                _lastFeedbackResult = result;
                if (result.Succeeded)
                {
                    FeedbackMessageBox.Text = string.Empty;
                    // 清空 Text 会触发 TextChanged，重新赋值保留「发送成功」提示
                    _lastFeedbackResult = result;
                }
                RenderFeedbackStatus();
            });
        }
        catch (OperationCanceledException) when (_isClosed || ct.IsCancellationRequested)
        {
            // 窗口关闭时静默退出
        }
        catch (Exception ex)
        {
            Diag.Log($"[feedback] 提交异常: {ex.GetType().Name}: {ex.Message}");
            await InvokeOnUiAsync(() =>
            {
                if (_isClosed) return;
                _lastFeedbackResult = new FeedbackSubmitResult(false, FeedbackErrorKind.NetworkError, ex.GetType().Name);
                RenderFeedbackStatus();
            });
        }
        finally
        {
            await InvokeOnUiAsync(() =>
            {
                if (!_isClosed)
                    SetFeedbackBusy(false);
            });
        }
    }

    private void OpenNetEaseSmtcGuide()
    {
        if (_isClosed) return;

        ModalDimOverlay.Visibility = Visibility.Visible;
        try
        {
            var guide = new NetEaseSmtcGuideWindow
            {
                Owner = this,
            };
            guide.ShowDialog();
        }
        finally
        {
            if (!_isClosed)
            {
                ModalDimOverlay.Visibility = Visibility.Collapsed;
            }
        }
    }
}
