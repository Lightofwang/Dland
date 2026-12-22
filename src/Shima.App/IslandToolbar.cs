using Shima.Contracts;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Shima.Core;

namespace Shima;

/// <summary>
/// 岛体的右键工具栏 —— **视图切换器**，不是设置面板。
///
/// 点一下把岛体**临时**切到那个视图（想知道雨几时到就点天气），
/// 指针离开岛体与工具栏就还原成正常仲裁的结果。
/// 改"以后怎样"的开关在托盘菜单和设置窗口里，不在这条上。
///
/// **来源说明**：样式参照为 <c>WinIsland</c>，但该项目里
/// **没有右键工具栏** —— 它岛体上的右键是"拖动岛体改位置"
/// （<c>src/window/app/input.rs:36-76</c>，4px 阈值，设置里叫「右键长按移动」），
/// 全仓 <c>WM_CONTEXTMENU</c> / <c>TrackPopupMenu</c> 零命中，
/// 唯一的菜单是托盘的**系统原生**菜单，没有现成的工具栏样式参数。
///
/// 所以这里的做法是：**外观参数参考（独立实现），动效走本项目的规矩**，两处出处均标在常量上。
/// 外观尺寸与透明度参数参考其自绘设置下拉菜单（<c>window/settings/renderer.rs:445-480</c>）
/// 与组件卡片（<c>ui/widget/expanded/mod.rs:87-113</c>）。
/// 动效不沿用 —— 它那个下拉是纯 opacity 指数淡入（<c>settings/input.rs:26</c>，speed 0.3），
/// 紧挨着弹簧驱动的岛体会很出戏。
/// </summary>
public partial class IslandWindow
{
    // ===== 几何参数（独立实现，数值参考 WinIsland） =====

    /// <summary>卡片边长。WinIsland 的设置组件卡片是 50×50，这里的岛体比它小，按比例收到 40。</summary>
    private const double ToolbarButtonSize = 40;

    /// <summary>卡片间距。WinIsland 组件网格是 7（<c>expanded/mod.rs:73</c>），这里少一列、收到 6。</summary>
    private const double ToolbarGap = 6;

    /// <summary>外壳内边距。<c>POPUP_MENU_PAD = 5.0</c>（<c>utils/settings_ui/items.rs:25</c>）。</summary>
    private const double ToolbarPad = 5;

    /// <summary>卡片圆角。<c>widget_corner_radius = min(12, 短边/2)</c>（<c>expanded/mod.rs:111-113</c>）。</summary>
    private const double ToolbarButtonRadius = 12;

    /// <summary>
    /// 外壳圆角。**这一项未沿用** —— WinIsland 的 <c>POPUP_MENU_R</c> 是 10，
    /// 但它的下拉菜单里装的是文字行，不是圆角卡片；这里要在外壳里嵌卡片，
    /// 10 会让卡片比外壳还圆，看着像卡片顶破了外壳。
    ///
    /// 同心圆角的规矩是**外圆角 = 内圆角 + 内边距**，于是 12 + 5 = 17。
    /// </summary>
    private const double ToolbarShellRadius = ToolbarButtonRadius + ToolbarPad;

    /// <summary>工具栏顶边与岛体底边的间距。</summary>
    private const double ToolbarOffsetY = 8;

    /// <summary>图标占卡片短边的比例。<c>ui/widget/expanded/settings.rs:17</c> 的 <c>0.38</c>。</summary>
    private const double ToolbarGlyphRatio = 0.38;

    // ===== 配色参数（独立实现，数值参考 WinIsland） =====

    /// <summary>卡片底色。<c>argb(α·0.05, 28,28,30)</c> → α=255 时 0x0D。</summary>
    private static readonly Brush ToolbarCardFill = Frozen(0x0D, 0x1C, 0x1C, 0x1E);

    /// <summary>卡片描边。<c>argb(α·0.16, 255,255,255)</c> → α=255 时 0x29。</summary>
    private static readonly Brush ToolbarCardStroke = Frozen(0x29, 0xFF, 0xFF, 0xFF);

    /// <summary>图标不透明度 0.72（<c>settings.rs:19</c>）→ 0xB8。</summary>
    private static readonly Brush ToolbarGlyphIdle = Frozen(0xB8, 0xFF, 0xFF, 0xFF);

    // 开启态与悬停态是**本项目的增量** —— WinIsland 的组件卡片没有开关状态，
    // 而这排按钮一半是开关，看不出开没开的话这个工具栏就没有意义。
    private static readonly Brush ToolbarCardFillOn = Frozen(0x1F, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ToolbarCardStrokeOn = Frozen(0x66, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ToolbarCardFillHover = Frozen(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ToolbarGlyphOn = Frozen(0xF2, 0xFF, 0xFF, 0xFF);

    /// <summary>没内容可看时的图标色。比常态更暗，和"能点但没开"区分得开。</summary>
    private static readonly Brush ToolbarGlyphDisabled = Frozen(0x3D, 0xFF, 0xFF, 0xFF);

    // 亮面（Adaptive White Island）工具栏配色
    private static readonly Brush LightToolbarCardFill = Frozen(0x0A, 0x00, 0x00, 0x00);
    private static readonly Brush LightToolbarCardStroke = Frozen(0x1F, 0x00, 0x00, 0x00);
    private static readonly Brush LightToolbarGlyphIdle = Frozen(0xB3, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightToolbarCardFillOn = Frozen(0x18, 0x00, 0x00, 0x00);
    private static readonly Brush LightToolbarCardStrokeOn = Frozen(0x4D, 0x00, 0x00, 0x00);
    private static readonly Brush LightToolbarCardFillHover = Frozen(0x1F, 0x00, 0x00, 0x00);
    private static readonly Brush LightToolbarGlyphOn = Frozen(0xF5, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightToolbarGlyphDisabled = Frozen(0x47, 0x1D, 0x1D, 0x1F);

    private static SolidColorBrush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    // ===== 状态 =====

    private sealed class ToolbarButton
    {
        public required Border Card { get; init; }
        public required TextBlock Glyph { get; init; }
        public required IslandView View { get; init; }

        public bool Hovering { get; set; }

        /// <summary>此刻有没有东西可看。没有就置灰 —— 点开一条空的比点不动更糟。</summary>
        public bool Usable { get; set; } = true;
    }

    private readonly List<ToolbarButton> _toolbarButtons = [];
    private IReadOnlyList<IslandView> _views = [];
    private bool _toolbarOpen;

    /// <summary>此刻钉住的是哪个 Provider。null = 没在看任何视图。</summary>
    private string? _peeking;

    /// <summary>
    /// 被"锁住"的视图。非 null 时工具栏收起也不还原 —— 用户点某个图标是为了**一直看**，
    /// 而不是把指针挪开就变回时钟。再点同一个图标解锁。
    /// </summary>
    private const int ToolbarAutoCloseDelayMs = 2000;
    private const int ToolbarClosePollIntervalMs = 200;

    private string? _lockedView;
    private DispatcherTimer? _toolbarCloseTimer;
    private long? _toolbarUnhoveredSinceMs;

    /// <summary>工具栏关着时的窗口高度，来自 XAML。撑高之后要能还原回去。</summary>
    private double _windowHeightIdle;

    private bool _toolbarWired;

    internal int ToolbarAutoCloseDelayMsForTest { get; set; } = ToolbarAutoCloseDelayMs;
    internal bool IsToolbarCloseTimerEnabledForTest => _toolbarCloseTimer is { IsEnabled: true };
    internal bool IsToolbarOpenForTest => _toolbarOpen;
    internal IReadOnlyList<string> ToolbarViewIdsForTest => _views.Select(v => v.ProviderId).ToList();

    /// <summary>
    /// 接入可切换的视图。顺序即左到右的排列顺序。
    /// 由 App 组装 —— 视图要拿各个 Provider 的数据，而 App 本来就是那个持有它们的地方。
    /// </summary>
    public void BindViews(IReadOnlyList<IslandView> views)
    {
        _views = views ?? [];
        if (_windowHeightIdle <= 0) _windowHeightIdle = BaseWindowHeightIdle;

        // 模块被关闭并从工具栏移除时，若当前正好锁住或预览该模块，立刻解锁回到正常仲裁
        var lockedMissing = _lockedView is not null && !ContainsView(_views, _lockedView);
        var peekingMissing = _peeking is not null && !ContainsView(_views, _peeking);
        if (lockedMissing || peekingMissing)
        {
            _lockedView = null;
            SetPeek(null);
        }

        BuildToolbar();

        if (_views.Count == 0)
        {
            if (_toolbarOpen)
            {
                SetToolbarOpen(false);
            }
            else if (Toolbar.Visibility == Visibility.Visible)
            {
                Toolbar.BeginAnimation(OpacityProperty, null);
                Toolbar.Opacity = 0;
                Toolbar.Visibility = Visibility.Collapsed;
                Toolbar.IsHitTestVisible = false;
                RequestMinWindowHeight(ToolbarHeightSource, 0.0);
                UpdateWindowHeight();
            }
        }
        else if (_toolbarOpen)
        {
            UpdateToolbarPosition(_height.Current);
        }
    }

    private static string LocalizeViewLabel(IslandView view) => App.ToolbarCatalog.LocalizedTitle(view);

    private static bool ContainsView(IReadOnlyList<IslandView> views, string providerId)
    {
        for (var i = 0; i < views.Count; i++)
        {
            if (string.Equals(views[i].ProviderId, providerId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void BuildToolbar()
    {
        _toolbarButtons.Clear();
        ToolbarItems.Children.Clear();

        for (var i = 0; i < _views.Count; i++)
        {
            var view = _views[i];

            var glyph = new TextBlock
            {
                Text = view.Glyph,
                FontFamily = ResolveIconFont(),
                FontSize = ToolbarButtonSize * ToolbarGlyphRatio,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };

            var card = new Border
            {
                Width = ToolbarButtonSize,
                Height = ToolbarButtonSize,
                // 40px 上 G3 与普通圆角肉眼无差，而 WinIsland 的卡片本身用的也是
                // draw_round_rect（普通圆角）—— 外壳那块大的才走 Squircle
                CornerRadius = new CornerRadius(ToolbarButtonRadius),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Child = glyph,
                ToolTip = LocalizeViewLabel(view),
                Margin = new Thickness(i == 0 ? 0 : ToolbarGap, 0, 0, 0),
            };
            ToolTipService.SetInitialShowDelay(card, 320);
            ToolTipService.SetBetweenShowDelay(card, 0);
            ToolTipService.SetShowDuration(card, 4000);
            ToolTipService.SetPlacement(card, System.Windows.Controls.Primitives.PlacementMode.Bottom);

            var button = new ToolbarButton { Card = card, Glyph = glyph, View = view };

            card.MouseEnter += (_, _) =>
            {
                foreach (var other in _toolbarButtons)
                    other.Hovering = ReferenceEquals(other, button);
                RefreshToolbarStates();
            };
            card.MouseLeave += (_, _) =>
            {
                button.Hovering = false;
                RefreshToolbarStates();
            };

            card.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                HandleToolbarButtonClick(button);
            };

            // 右键落在按钮上也要能收起工具栏，否则这一排就成了"右键死区"
            card.MouseRightButtonUp += (_, e) => { e.Handled = true; SetToolbarOpen(false); };

            _toolbarButtons.Add(button);
            ToolbarItems.Children.Add(card);
        }

        SizeToolbar(_views.Count);

        // 只管起停计时器，不再记"指针在不在里面" —— 那个缓存标志在
        // 工具栏会自己移动的前提下不可靠，判定统一走 PointerStillInside 的几何实测
        if (!_toolbarWired)
        {
            _toolbarWired = true;
            Toolbar.MouseEnter += (_, _) =>
            {
                _toolbarUnhoveredSinceMs = null;
                // 工具栏展开期间不停止轮询计时器，防止跨窗口移出丢失 MouseLeave 后永远滞留
                if (_toolbarOpen)
                    ScheduleToolbarClose();
                _collapseTimer.Stop();
                _dotLeaveTimer.Stop();
            };
            Toolbar.MouseLeave += (_, _) =>
            {
                ScheduleToolbarClose();
                if (_expanded && !_hovering && !_isMusicSeeking && _draggingVolume is null && _shelfMode is null)
                    ScheduleAutoCollapse(LeaveCollapseDelay);
            };
        }

        RefreshToolbarStates();
    }

    // ================= 临时切视图 =================

    private bool HandleToolbarButtonClick(ToolbarButton button)
    {
        // 点击工具栏任意组件时，确保灵动点模式不会在点击中途被离场计时器弹回 8px 细条
        _dotLeaveTimer.Stop();
        _collapseTimer.Stop();
        if (_dotMode)
        {
            _dotHoverEngaged = true;
            _dotCollapseStartedMs = null;
        }

        CloseAgyTasksPopover();

        // 有 Activate 的是"打开面板"类视图（剪贴板 / 文件），不参与岛体内容仲裁。
        if (button.View.Activate is { } activate)
        {
            var target = button.View.ProviderId == "plugins" ? OverlayTarget.PluginCard : OverlayTarget.Shelf;
            if (target == OverlayTarget.PluginCard && PluginCardOpen)
            {
                ClosePluginCard();
            }
            else if (target == OverlayTarget.Shelf && IsShelfPageOpen(button.View.ProviderId))
            {
                CloseShelf();
            }
            else
            {
                ClearCompetingOverlaysFor(target);
                activate();
            }

            RefreshToolbarStates();
            return true;
        }

        if (!button.Usable) return false;

        if (IsShelfOpen)
        {
            ShowViewOverShelf(button);
            return true;
        }

        TogglePeek(button);
        return true;
    }

    /// <summary>
    /// 点一下切过去，再点一下切回来。
    ///
    /// 切过去之后**工具栏不关** —— 用户点天气就是为了看那条内容，
    /// 而这一排就在岛体正下方，关掉反而要重新右键才能换下一个视图。
    /// 真正的结束条件是指针离开（见 <see cref="ScheduleToolbarClose"/>）。
    /// </summary>
    private void TogglePeek(ToolbarButton button)
    {
        if (!button.Usable) return;

        var id = button.View.ProviderId;

        // AirPods 弹窗或其他独立覆盖层盖在上方时，点击任意视图都应切到该视图而不是被当成解锁
        var coveredByOverlay = _airpodsActive || PluginCardOpen;
        if (coveredByOverlay)
            ClearCompetingOverlaysFor(OverlayTarget.StandardActivity);

        // 再点同一个 = 解锁，回到正常的优先级仲裁
        if (!coveredByOverlay && _lockedView == id)
        {
            _lockedView = null;
            SetPeek(null);
            return;
        }

        // 点哪个锁哪个：工具栏收起、指针离开都不再还原
        _lockedView = id;
        SetPeek(button.View, fromToolbarClick: true);
        if (coveredByOverlay) ApplyState(animate: true);
    }

    /// <summary>中转卡、天气与音乐对应的视图 Id。必须和 App.xaml.cs 里组装 IslandView 时写的一致。</summary>
    private const string MediaViewId = "media";
    private const string WeatherViewId = "weather";
    private const string ShelfClipboardViewId = "shelf:clipboard";
    private const string ShelfFilesViewId = "shelf:files";

    /// <summary>这个视图对应的中转页，此刻是不是正开着。</summary>
    private bool IsShelfPageOpen(string providerId) => _shelfMode switch
    {
        ShelfMode.Clipboard => providerId == ShelfClipboardViewId,
        ShelfMode.Files => providerId == ShelfFilesViewId,
        _ => false,
    };

    /// <summary>
    /// 中转卡开着时点了一个普通视图：钉住它，再把卡片收掉。
    ///
    /// **顺序是 先 SetPeek、后 CloseShelf**，不能反过来。SetPeek 会换活动，
    /// 而 <c>CaptureContentSnapshot</c> 靠 <c>_shelfMode is not null</c> 判断“此刻卡里是列表、
    /// 不能拍快照”。先收卡的话 _shelfMode 已经是 null，快照会把一层空白（卡里当前
    /// 可见的内容）当成“旧内容”盖上去，新内容还要等它淡完才出来 —— 就是那一下闪。
    ///
    /// 这个视图本来就被锁着时（天气钉在底下、上面叠了列表）只需要收卡，
    /// 不能走 <see cref="TogglePeek"/>，那会被当成“再点一次 = 解锁”。
    /// </summary>
    private void ShowViewOverShelf(ToolbarButton button)
    {
        if (!button.Usable) return;

        var id = button.View.ProviderId;

        if (_lockedView != id || string.Equals(id, MediaViewId, StringComparison.Ordinal))
        {
            _lockedView = id;
            SetPeek(button.View, fromToolbarClick: true);
        }
        else if (_dotMode)
        {
            _dotHoverEngaged = true;
            _dotCollapseStartedMs = null;
            _expanded = true;
        }

        CloseShelf();
        RefreshToolbarStates();
    }

    private void SetPeek(IslandView? view, bool fromToolbarClick = false)
    {
        Diag.Log($"toolbar: SetPeek({view?.ProviderId ?? "null"})");

        _peeking = view?.ProviderId;

        if (view is not null)
        {
            if (_airpodsActive)
                CloseAirPodsCard();
            if (!string.Equals(_peeking, Providers.AgyQuotaProvider.ProviderKey, StringComparison.Ordinal))
                _agyQuotaDemoActive = false;
            else
                _agyQuota?.RequestRefresh();
        }
        else
        {
            _agyQuotaDemoActive = false;
        }

        SyncPowerPeekTimer();

        var isMedia = string.Equals(_peeking, MediaViewId, StringComparison.Ordinal);
        var isWeather = string.Equals(_peeking, WeatherViewId, StringComparison.Ordinal);
        var hasLiveMedia = isMedia && _scheduler?.CurrentOf(MediaViewId) is not null;

        // Build() 出来的那条**优先**：它才是"我现在想知道什么"的答案。
        // 天气视图永不返回 null：未启用或尚未就绪时降级为可点击引导卡，保证新机首次点击必能弹出卡片。
        var peek = view is null
            ? null
            : SafeBuild(view) ?? (isWeather ? Providers.WeatherProvider.CreateDisabledPromptActivity() : null);

        if (isMedia && !hasLiveMedia)
        {
            OpenRecentMediaCardFromToolbar();
        }
        else if (_recentMediaActive)
        {
            var wasFromPill = _recentMediaOpenedFromPill;
            _recentMediaActive = false;
            _recentMediaOpenedFromPill = false;
            if (view is null && wasFromPill && !IsLiveMediaActivity)
                _expanded = false;
            ApplyState(animate: true);
        }

        // 灵动点模式下点击任意工具栏组件，或点击天气引导/加载卡时，直接流畅展开完整卡片（绝不忽略点击或回弹缩回细条）
        var shouldForceExpand = view is not null && (
            (fromToolbarClick && _dotMode)
            || (isWeather && peek is not null && (
                Providers.WeatherProvider.IsSettingsPromptActivity(peek)
                || string.Equals(peek.Id, Providers.WeatherProvider.LoadingActivityId, StringComparison.Ordinal))));

        if (shouldForceExpand)
        {
            _dotLeaveTimer.Stop();
            _collapseTimer.Stop();
            if (_dotMode)
            {
                _dotHoverEngaged = true;
                _dotCollapseStartedMs = null;
            }
            _expanded = true;
        }

        Diag.Timed($"Pin({_peeking})", () => _scheduler?.Pin(_peeking, peek));

        // 视图直接切到当前活跃项（或无调度器更新）时同步应用展开态
        if (shouldForceExpand)
            ApplyState(animate: true);

        // 切入对应视图时立即静默撤下该视图自身的侧边提醒横幅（免打扰）
        DismissMilestoneIfViewingCurrent();

        Diag.Timed("SetPeek 后刷新状态", RefreshToolbarStates);
    }

    /// <summary>当设置中开关天气或更新定位时，若当前正停在天气视图则立刻刷新卡片内容。</summary>
    internal void RefreshPinnedWeatherPeek()
    {
        if (_isClosed || _scheduler is null) return;
        if (!string.Equals(_peeking, WeatherViewId, StringComparison.Ordinal)) return;

        for (var i = 0; i < _views.Count; i++)
        {
            var view = _views[i];
            if (!string.Equals(view.ProviderId, WeatherViewId, StringComparison.Ordinal)) continue;
            var rebuilt = SafeBuild(view) ?? Providers.WeatherProvider.CreateDisabledPromptActivity();
            _scheduler.Pin(WeatherViewId, rebuilt);
            break;
        }
    }

    internal void SetPeekForTest(IslandView? view)
    {
        _lockedView = view?.ProviderId;
        SetPeek(view);
    }

    internal string? PeekingProviderIdForTest => _peeking;
    internal string? LockedViewIdForTest => _lockedView;
    internal int ToolbarViewCountForTest => _toolbarButtons.Count;

    internal string? GetToolbarTooltipForTest(string providerId)
    {
        RefreshToolbarStates();
        foreach (var button in _toolbarButtons)
        {
            if (string.Equals(button.View.ProviderId, providerId, StringComparison.Ordinal))
                return button.Card.ToolTip as string;
        }
        return null;
    }

    internal bool IsToolbarViewUsableForTest(string providerId)
    {
        RefreshToolbarStates();
        foreach (var button in _toolbarButtons)
        {
            if (string.Equals(button.View.ProviderId, providerId, StringComparison.Ordinal))
                return button.Usable;
        }
        return false;
    }

    internal bool ClickToolbarViewForTest(string providerId)
    {
        RefreshToolbarStates();
        foreach (var button in _toolbarButtons)
        {
            if (!string.Equals(button.View.ProviderId, providerId, StringComparison.Ordinal))
                continue;

            return HandleToolbarButtonClick(button);
        }
        return false;
    }

    internal void SetToolbarOpenInstantForTest(bool open)
    {
        if (_views.Count == 0) return;

        _toolbarOpen = open;
        _toolbarUnhoveredSinceMs = null;
        _toolbarCloseTimer?.Stop();
        Toolbar.IsHitTestVisible = open;

        ToolbarScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ToolbarScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        Toolbar.BeginAnimation(OpacityProperty, null);

        if (open)
        {
            RefreshToolbarStates();
            Toolbar.Visibility = Visibility.Visible;
            Toolbar.Opacity = 1;
            ToolbarScale.ScaleX = 1;
            ToolbarScale.ScaleY = 1;
            UpdateToolbarPosition(_height.Current);
            UpdateWindowHeight();
        }
        else
        {
            Toolbar.Opacity = 0;
            Toolbar.Visibility = Visibility.Collapsed;
            RequestMinWindowHeight(ToolbarHeightSource, 0.0);
            UpdateWindowHeight();
        }
    }

    /// <summary>
    /// 合成一条视图活动，**出错不外抛**。
    ///
    /// 这是个跨越边界的调用：工具栏在**UI 线程**上调各个 Provider 的代码。
    /// 那边抛出来的异常会一路冒到 WPF 的输入处理里，成为 UI 线程的未处理异常 ——
    /// 表现不是"这个按钮不好用"，而是**整个岛体卡死**。
    ///
    /// 这个坑已经踩过一次：<c>WeatherProvider.HighlightRange</c> 隐含
    /// "只在下雨时调用"的前提，主动查看破了这个前提，于是**天晴时右键必卡**。
    /// 那次是真有 bug，但代价与 bug 的严重程度完全不成比例 ——
    /// 一个可空值判断，赔上整个应用。
    ///
    /// 所以这里兜住：一个视图坏掉就只是那一个按钮置灰，日志里留下证据。
    /// 全局的未处理异常钩子只记不吞（吞掉会把真 bug 变成"莫名其妙不工作"），
    /// 该兜的是这种**已知会调到外部代码**的具体边界。
    /// </summary>
    private static IslandActivity? SafeBuild(IslandView view)
    {
        try
        {
            IslandActivity? built = null;
            Diag.Timed($"Build({view.ProviderId})", () => built = view.Build());
            return built;
        }
        catch (Exception ex)
        {
            Diag.Log($"!!! 视图 {view.ProviderId} 的 Build 抛了: {ex}");
            System.Diagnostics.Debug.WriteLine($"[toolbar] {view.ProviderId} Build 失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 按按钮数量把外壳尺寸**算死**，再据此建轮廓。
    ///
    /// 这里最初挂在 <c>SizeChanged</c> 上、按 <c>ActualWidth</c> 建几何，那是个反馈环：
    /// 阴影的几何比容器**大 2px**（外观参数参考 WinIsland 的 <c>w+2, h+2</c>，独立实现），
    /// Path 把它报成自己的期望尺寸 → Grid 跟着长大 → 再次 SizeChanged → 每轮涨 2px，
    /// 一直涨到撞上窗口边界。**容器的尺寸不能由它自己的装饰层决定。**
    ///
    /// 所以改成从按钮数量正算，并显式写死 Width/Height ——
    /// 之后 Path 报多大都不再影响布局。
    /// </summary>
    private void SizeToolbar(int buttonCount)
    {
        if (buttonCount <= 0)
        {
            Toolbar.Width = 0;
            Toolbar.Height = 0;
            ToolbarBackdrop.Data = null;
            ToolbarShadow.Data = null;
            return;
        }

        var w = (buttonCount * ToolbarButtonSize)
            + (Math.Max(0, buttonCount - 1) * ToolbarGap)
            + (ToolbarPad * 2);

        var h = ToolbarButtonSize + (ToolbarPad * 2);

        Toolbar.Width = w;
        Toolbar.Height = h;

        // 描边 0.5px：内缩 0.25 让线落在像素上而不是跨在两个像素之间
        ToolbarBackdrop.Data = Rendering.Squircle.Build(
            new Rect(0.25, 0.25, w - 0.5, h - 0.5), ToolbarShellRadius);

        // 对称居中、左右各内缩 1px 的贴合接触投影：底部延伸 2px 至 y=h+2，消除左右下角灰耳
        ToolbarShadow.Data = Rendering.Squircle.Build(
            new Rect(1, 2, Math.Max(0, w - 2), h), ToolbarShellRadius);
    }

    /// <summary>
    /// 刷新每个按钮的亮暗：亮起 = 正在看这个视图，置灰 = 此刻没内容可看。
    ///
    /// "有没有内容"每次都重新问，不缓存 —— 天气会随预报更新、电量会随插拔变化，
    /// 缓存下来的话按钮会一直停在打开工具栏那一刻的状态。
    /// 各个 Build 都很便宜（读缓存的解读 / 一次系统调用）。
    /// </summary>
    private void RefreshToolbarStates()
    {
        var light = _lightSurface.Current > 0.5;
        var cardFill = light ? LightToolbarCardFill : ToolbarCardFill;
        var cardStroke = light ? LightToolbarCardStroke : ToolbarCardStroke;
        var glyphIdle = light ? LightToolbarGlyphIdle : ToolbarGlyphIdle;
        var cardFillOn = light ? LightToolbarCardFillOn : ToolbarCardFillOn;
        var cardStrokeOn = light ? LightToolbarCardStrokeOn : ToolbarCardStrokeOn;
        var cardFillHover = light ? LightToolbarCardFillHover : ToolbarCardFillHover;
        var glyphOn = light ? LightToolbarGlyphOn : ToolbarGlyphOn;
        var glyphDisabled = light ? LightToolbarGlyphDisabled : ToolbarGlyphDisabled;

        foreach (var button in _toolbarButtons)
        {
            var id = button.View.ProviderId;

            // CurrentOf 要拿仲裁器的锁，Build 可能走系统调用 ——
            // 两者都是这条路径上可能卡住的地方，各自计时
            var live = false;
            Diag.Timed($"CurrentOf({id})", () => live = _scheduler?.CurrentOf(id) is not null);

            var isMedia = string.Equals(id, MediaViewId, StringComparison.Ordinal);
            var isWeather = string.Equals(id, WeatherViewId, StringComparison.Ordinal);

            // 音乐与天气按钮始终可点：音乐在空闲时切「最近播放」，天气在未启用/无定位时展示可点击引导卡
            button.Usable = button.View.Activate is not null
                || live
                || isMedia
                || isWeather
                || SafeBuild(button.View) is not null;

            // 中转卡、AirPods 或最近播放卡开着时它盖在最上层：亮的只能是当前真实展示的那一颗
            var on = PluginCardOpen ? id == "plugins" : IsShelfOpen
                ? IsShelfPageOpen(id)
                : _airpodsActive
                    ? false
                    : _recentMediaActive
                        ? isMedia
                        : _peeking == id;

            // 锁住的那颗按钮把提示写清楚，否则用户不知道再点一下能解锁；
            // 仅在提示文本真正变化时写回 ToolTip，避免 MouseEnter 重复覆写导致 WPF PopupControlService 串页
            var label = isMedia
                ? (live ? Loc.Island.ViewNowPlaying : Loc.Island.ViewRecentMusic)
                : LocalizeViewLabel(button.View);
            var nextTip = _lockedView == id
                ? Loc.Island.ViewLockedTooltip(label)
                : label;
            if (!string.Equals(button.Card.ToolTip as string, nextTip, StringComparison.Ordinal))
                button.Card.ToolTip = nextTip;

            if (!button.Usable)
            {
                button.Card.Background = cardFill;
                button.Card.BorderBrush = cardStroke;
                button.Glyph.Foreground = glyphDisabled;
                button.Card.Cursor = Cursors.Arrow;
                continue;
            }

            button.Card.Cursor = Cursors.Hand;

            button.Card.Background = button.Hovering ? cardFillHover
                : on ? cardFillOn
                : cardFill;

            button.Card.BorderBrush = on ? cardStrokeOn : cardStroke;
            button.Glyph.Foreground = on || button.Hovering ? glyphOn : glyphIdle;
        }
    }

#if DEBUG
    /// <summary>
    /// 探针：每个按钮一位 —— <c>*</c> 正在看、<c>1</c> 有内容可看、<c>0</c> 置灰。
    /// 后面跟当前钉住的 Provider Id。
    /// </summary>
    private string ToolbarStateProbe()
    {
        // 关着的时候 Usable 是上一次打开时算的，早就过期了。
        // 报一串陈旧值比不报更糟 —— 那会让人拿旧尺子去量新东西。
        // 这里不能就地重算：探针每帧都跑，而重算要走一次系统调用 + 一遍成绩表
        if (!_toolbarOpen) return new string('-', _toolbarButtons.Count) + "@-";

        return string.Concat(_toolbarButtons.Select(b =>
                   _peeking == b.View.ProviderId ? "*" : b.Usable ? "1" : "0"))
               + "@" + (_peeking ?? "-");
    }
#endif

    // ================= 开合 =================

    private void ToggleToolbar() => SetToolbarOpen(!_toolbarOpen);

    internal void SetToolbarOpen(bool open)
    {
        if (open && _views.Count == 0) return;   // 没接线就没有按钮，弹出来是个空壳
        if (_toolbarOpen == open) return;

        // 以前这里“开工具栏就先把列表收掉”，因为列表会把岛体撑成一屏、和工具栏抢窗口高度。
        // 现在中转卡和天气卡同高（140），两者不再互相挤：右键只管工具栏，不动卡片。

        Diag.Log($"toolbar: SetToolbarOpen({open}) 开始");

        _toolbarOpen = open;
        Toolbar.IsHitTestVisible = open;
        _toolbarUnhoveredSinceMs = null;
        _toolbarCloseTimer?.Stop();

        if (open)
        {
            CloseAgyTasksPopover();
            // 先撑高窗口，再让工具栏出场 —— 顺序反了的话，展开态下
            // 工具栏会先被窗口边界硬切一帧，然后才补上
            //
            // 分层窗口改尺寸要重建整个表面，是这条路径上最贵的一步 —— 单独计时
            // 走统一出口：中转卡正在收回时画布可能还比默认高，不能直接写死工具栏高度
            Diag.Timed("改窗口高度", UpdateWindowHeight);

            Diag.Timed("刷新按钮状态", RefreshToolbarStates);

            Toolbar.Visibility = Visibility.Visible;
            UpdateToolbarPosition(_height.Current);

            // 打开即启动离场轮询计时器：即使指针从未进入或跨应用丢失 MouseLeave，无悬停超时后也能自动收回
            _toolbarCloseTimer ??= CreateToolbarCloseTimer();
            _toolbarCloseTimer.Stop();
            _toolbarCloseTimer.Start();

            // 进场要弹，对应岛体那条 ζ≈0.58、约 11% 过冲的规矩。
            //
            // Amplitude 到过冲不是线性的，**也不等于 Amplitude 本身**：
            // WPF 的 BackEase 是 f(t)=t³−t·a·sin(πt)，EaseOut 取 1−f(1−t)，
            // 数值解出来 a=0.18→1.7%、0.35→6.9%、0.45→11%、0.6→17.7%。
            // 这里要 11%，所以是 0.45。（第一版凭感觉写了 0.35 并在注释里断言"约 11%"，
            // 连拍实测只有 5.8% —— 数值关系不能靠估。）
            //
            // From 必须写死：上一次退场停在 0.94，不写的话第二次弹得比第一次弱
            var pop = new DoubleAnimation
            {
                From = 0.86,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(340),
                EasingFunction = new BackEase { Amplitude = 0.45, EasingMode = EasingMode.EaseOut },
            };

            ToolbarScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            ToolbarScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);

            // 不透明度**不过冲** —— 亮度回弹会被看成闪烁，这条规矩全项目一致
            Toolbar.BeginAnimation(OpacityProperty, new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(150),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        }
        else
        {
            foreach (var button in _toolbarButtons)
                button.Hovering = false;

            // 没锁视图时，工具栏收起就还原（指针离开 = 这次临时查看结束）；
            // 锁住了就保持不动 —— 否则"锁定"和"临时看一眼"没有区别
            if (_lockedView is null) SetPeek(null);

            if (_expanded && !IsInteractionPreventingAutoCollapse())
                HandleLeaveAutoCollapse();

            // 退场不回弹，而且更快 —— 要走的东西没必要挽留
            var shrink = new DoubleAnimation
            {
                To = 0.94,
                Duration = TimeSpan.FromMilliseconds(150),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            };

            ToolbarScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
            ToolbarScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);

            var fade = new DoubleAnimation
            {
                To = 0,
                Duration = TimeSpan.FromMilliseconds(140),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            };

            // 收完要真的 Collapsed：opacity=0 的元素照样参与命中测试，
            // 留着它会在岛体下方压出一片看不见的"点不动"的区域
            fade.Completed += (_, _) =>
            {
                if (_toolbarOpen) return;

                Toolbar.Visibility = Visibility.Collapsed;
                RequestMinWindowHeight(ToolbarHeightSource, 0.0);

                // 收完立刻把窗口还原。多出来的那块是**每帧**都要推给 DWM 的
                // 分层表面，不能因为"工具栏偶尔会用到"就一直占着
                //
                // 走统一出口而不是写死 _windowHeightIdle：从工具栏点开中转卡时，
                // 这个回调在卡片已经长高之后才到 —— 原先这里把窗口砍回 168，
                // 卡片下半截就透出桌面（交接文档里"高度与形状不同步"的根因）
                UpdateWindowHeight();
            };

            Toolbar.BeginAnimation(OpacityProperty, fade);
        }

        Diag.Log($"toolbar: SetToolbarOpen({open}) 结束");
    }

    /// <summary>
    /// 指针离开后延时收起。给宽限期是因为工具栏与岛体是**两块分离的矩形**，
    /// 中间那 8px 空隙里指针不在任何一块上 —— 不给宽限期的话，
    /// 从岛体往按钮上移的过程中它自己就先关了。
    /// </summary>
    private void ScheduleToolbarClose()
    {
        if (!_toolbarOpen) return;

        _toolbarCloseTimer ??= CreateToolbarCloseTimer();
        if (!_toolbarCloseTimer.IsEnabled)
            _toolbarCloseTimer.Start();
    }

    private DispatcherTimer CreateToolbarCloseTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ToolbarClosePollIntervalMs) };

        timer.Tick += (_, _) =>
        {
            if (!_toolbarOpen)
            {
                _toolbarUnhoveredSinceMs = null;
                timer.Stop();
                return;
            }

            if (PointerStillInside())
            {
                _toolbarUnhoveredSinceMs = null;
                return;
            }

            var nowMs = NowMs();
            if (_toolbarUnhoveredSinceMs is null)
            {
                _toolbarUnhoveredSinceMs = nowMs;
                return;
            }

            if (nowMs - _toolbarUnhoveredSinceMs.Value >= ToolbarAutoCloseDelayMsForTest)
            {
                _toolbarUnhoveredSinceMs = null;
                timer.Stop();
                SetToolbarOpen(false);
            }
        };

        return timer;
    }

    /// <summary>
    /// 工具栏打开期间窗口要多高。
    ///
    /// 窗口平时是 640×168，而这个尺寸是**算过账的**：分层窗口每帧要把整个表面
    /// 推给 DWM，面积直接就是钱，所以它只比"形状可能到达的最大范围"大一圈
    /// （见 <see cref="BodyCanvasWidth"/> 的注释）。
    ///
    /// 展开态下工具栏要落到 y=154…204，168 装不下 —— 实测会被硬切成一条。
    /// 但为此把窗口永久加高 48，等于让**每一帧**都多付近三成表面，
    /// 只为一个偶尔弹一下的工具栏。所以只在它打开期间撑高，收起就还原。
    ///
    /// 高度里算进了展开入场的首摆过冲（约 9%）—— 工具栏开着时左键展开岛体是
    /// 允许的，那一下岛体会冲到 140 以上，工具栏跟着被推得更低。
    ///
    /// **中转卡开着时必须按卡片高度算**：卡片可以长到 300+，工具栏挂在卡片底边下方，
    /// 窗口还按展开态 140 算的话，工具栏下半截会被窗口底边切掉
    /// （用户截图实锤：卡片下面那排图标被页面任务栏盖住一半）。
    /// 所以岛体高度取 max(展开态, 当前卡片高度)。
    /// </summary>
    private double ToolbarWindowHeight
    {
        get
        {
            var activeCard = PluginCardOpen ? _pluginCardHeight : _shelfMode is not null
                ? Math.Max(ExpandedHeight, _shelfHeight)
                : IsAgyQuotaCardVisible
                    ? Math.Max(ExpandedHeight, _agyQuotaHeight)
                    : IsRecentMediaCardVisible
                        ? Math.Max(ExpandedHeight, _recentMediaHeight)
                        : ExpandedHeight;

            // 同时计入正在动画中的目标/当前高度（例如刚从长卡片切到较矮视图尚未收完），
            // 避免工具栏跟随岛体底边下滑期间被提前缩小的窗口硬切。
            var island = Math.Max(activeCard, Math.Max(_height.Target, _height.Current));

            // 过冲余量：展开入场 ζ≈0.60（约 9.5%）；中转卡 / AGY 额度卡从胶囊长上去按 ShelfCanvasFor 的 10% 留
            var overshoot = 0.09 * (ExpandedHeight - DotHeight);
            if (island > ExpandedHeight) overshoot += 0.10 * (island - ExpandedHeight);

            // 工具栏自身弹入有 BackEase 约 11% 纵向过冲，另加硬阴影下探 4px
            var toolbarSpan = Math.Ceiling(Toolbar.Height * 1.12) + 10;

            return IslandLayout.Margin.Top + island + overshoot + ToolbarOffsetY + toolbarSpan;
        }
    }

    /// <summary>
    /// 指针是不是还在岛体或工具栏上。
    ///
    /// 工具栏那一半**按当前几何实测**，不信 MouseEnter/Leave 的缓存标志：
    /// 工具栏会跟着岛体高度滑动，指针一动不动它却从指针底下挪走了 ——
    /// 那一刻 Leave 会触发、缓存说"不在里面"，但指针可能正落在它移动后的新位置上。
    /// 元素自己会动的时候，缓存的悬停状态就是不可靠的。
    /// </summary>
    private bool PointerStillInside()
    {
        if (TryGetCursorInWindowDip() is { } p)
        {
            var centerX = CurrentWindowWidth / 2.0;
            var effectiveW = Math.Max(_width.Current, _width.Target);
            var effectiveH = Math.Max(_height.Current, _height.Target);
            var rightExtra = CurrentRightSplitExtra();

            var bodyLeft = centerX - (effectiveW / 2.0) - 6.0;
            var bodyRight = centerX + (effectiveW / 2.0) + rightExtra + 6.0;
            var bodyTop = IslandLayout.Margin.Top - 4.0;
            var bodyBottom = IslandLayout.Margin.Top + effectiveH + 4.0;

            var insideBody = p.X >= bodyLeft
                && p.X <= bodyRight
                && p.Y >= bodyTop
                && p.Y <= bodyBottom;

            var insideToolbar = Toolbar.IsVisible
                && Toolbar.Width > 0.0
                && Toolbar.Height > 0.0
                && p.X >= centerX - (Toolbar.Width / 2.0) - 6.0
                && p.X <= centerX + (Toolbar.Width / 2.0) + 6.0
                && p.Y >= ToolbarShift.Y - ToolbarOffsetY - 2.0
                && p.Y <= ToolbarShift.Y + Toolbar.Height + 6.0;

            if (insideBody || insideToolbar)
                return true;

            // 光标实测已离开岛体与工具栏：清除因跨应用移出丢失 MouseLeave 而滞留的悬停标志
            var hadStaleHover = _bodyHover || _zoneHover;
            _bodyHover = false;
            _zoneHover = false;
            if (hadStaleHover && !_isClosed)
                ApplyState(animate: true);
            return false;
        }

        return _hovering || (Toolbar.IsVisible && Toolbar.IsMouseOver);
    }

    /// <summary>
    /// 把工具栏推到岛体底边下方。岛体高度是弹簧驱动、每帧在变的，
    /// 所以这里要跟着走 —— 展开／收起岛体时工具栏会**跟着滑**，而不是跳一下。
    /// </summary>
    private const string ToolbarHeightSource = "toolbar";

    internal void UpdateToolbarPosition(double islandHeight)
    {
        // 岛体形状的顶边恒贴在 IslandLayout 的上边距处（见 ApplyVisuals 里
        // LayoutShift 的注释），所以底边就是"上边距 + 当前高度"。
        //
        // 上边距直接从 XAML 读，不在这里复制一个 6 —— 两处各写一份的话，
        // 改了 XAML 而漏改这里不会有编译错误，只会表现为工具栏与岛体差着几像素
        ToolbarShift.Y = IslandLayout.Margin.Top + islandHeight + ToolbarOffsetY;

        // 兜底防裁切：无论何种卡片或弹簧过冲把工具栏推到更低位置，窗口高度都必须完整包住工具栏、弹入过冲与硬阴影
        if (_toolbarOpen && Toolbar.Height > 0)
        {
            RequestMinWindowHeight(ToolbarHeightSource, Math.Ceiling(ToolbarShift.Y + (Toolbar.Height * 1.12) + 8));
        }
    }
}
