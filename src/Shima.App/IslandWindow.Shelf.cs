using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima.Core;
using Shima.Interop;

namespace Shima;

/// <summary>
/// 剪贴板历史 / 文件中转站 —— **岛内**的一张卡片，与天气展开卡同一套版式。
///
/// 几何约定（与 IslandWindow.xaml.cs 的 ApplyVisuals 配合）：
///
/// - 形状在画布里**居中**，ShelfContent 也在画布里**居中**，所以两者中心永远重合，
///   内容上下留白恒等于 <see cref="ShelfPadV"/>。画布变高这个等式照样成立 ——
///   以前出问题不是因为画布变高，而是画布变了、LayoutShift 却没在同一帧更新
///   （形状脏检查里没有画布高度），于是有一帧整块岛体往下跳。现在画布高度进了脏检查，
///   而且每次改画布都当场调一次 ApplyVisuals。
/// - 现在卡片恒为 ExpandedHeight（140），<see cref="ShelfCanvasFor"/> 因此总是返回默认画布高度，
///   画布和窗口都不会因为开合列表而改尺寸 —— 下面两条是卡片以后若再要变高时的约定，目前不触发。
/// - 列表开着时画布**只长不缩**：行数变少时不改画布，只让 _height 弹簧收回去。
///   画布 / 窗口改尺寸要重建分层表面，是这条路径上最贵的一步，没必要每删一条就来一次。
///   关闭后等形状真正缩回 140 以内，才在渲染帧里把画布还原（MaybeShrinkShelfCanvas）。
/// - 窗口高度只经 <see cref="UpdateWindowHeight"/> 一个口子改。原先工具栏退场动画的
///   Completed 会把窗口还原成 168 —— 而列表正是从工具栏打开的，于是打开约 140ms 后
///   窗口被砍回 168，卡片下半截就"透明、能看见桌面"。这是透明缺口的根因。
///
/// 数据全在本机：<see cref="ShelfStore"/> 只读写 %APPDATA%\Shima\shelf.json，
/// 图片只在内存。这里没有任何网络调用。
/// </summary>
public partial class IslandWindow
{
    // ===== 版式（照天气卡：左右 20 内边距、17/12/11 字号）=====
    private const double ShelfWidth = 420;            // = 天气卡 _expandedWidth 的默认值
    private const double ShelfContentWidth = 380;     // 420 − 2×20
    private const double ShelfPadV = 20;              // 上下留白，与天气卡视觉上一致
    // 卡片 140 高：标题行 ≈23 + 间距 6 + 两行列表 74 = 103，上下各剩约 18。
    // 原先行高 40 / 间距 4，加上标题两行共约 138，几乎顶满卡片，四个圆角还会把第二行的边角切掉
    private const double ShelfRowHeight = 36;
    private const double ShelfRowGap = 2;
    private const double ShelfRowPitch = ShelfRowHeight + ShelfRowGap;
    // 条目多时卡片跟着长高（2→6 行），超过 6 行才滚动。
    // 上限 6 是有意的：再高就回到"占半屏"的老问题，用户明确不要那样。
    private const int ShelfMaxRows = 6;
    private const double ShelfEdgeFade = 14;          // 可滚动时上下边缘的渐隐带

    /// <summary>旧内容与列表交叉时的门控系数：一方还剩 1/1.6 以上时另一方完全不显示。</summary>
    private const double ShelfCrossGate = 1.6;

    // ===== 滚动手感（像素 / 秒）=====
    // 指数减速：v(t) = v0·e^(−kt)，滑行总距离 = v0 / k。
    // k = 6 时，一格滚轮（120）给 360 px/s → 滑 60px（约 1.4 行），约 0.6s 停稳。
    // 想更"滑"就调小 k（iOS 默认减速率约等于 k = 2，桌面滚轮用会显得拖沓）。
    private const double ScrollDecay = 6.0;
    private const double WheelVelocityPerDelta = 3.0;
    private const double ScrollMaxVelocity = 5000;
    private const double HighResWheelFactor = 0.5;    // 触控板 / 高精度滚轮：直接跟手

    private static readonly Brush ShelfRowRest = Brushes.Transparent;
    private static readonly Brush ShelfRowHover = FrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ShelfTileFill = FrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ShelfRemoveHover = FrozenBrush(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ShelfTitleBrush = FrozenBrush(0xF2, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ShelfGlyphBrush = FrozenBrush(0xB3, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ShelfDetailBrush = FrozenBrush(0x8F, 0xFF, 0xFF, 0xFF);

    // 亮面（Adaptive White Island）中转站配色
    private static readonly Brush LightShelfRowHover = FrozenBrush(0x12, 0x00, 0x00, 0x00);
    private static readonly Brush LightShelfTileFill = FrozenBrush(0x10, 0x00, 0x00, 0x00);
    private static readonly Brush LightShelfRemoveHover = FrozenBrush(0x1E, 0x00, 0x00, 0x00);
    private static readonly Brush LightShelfTitleBrush = FrozenBrush(0xF2, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightShelfGlyphBrush = FrozenBrush(0xB3, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightShelfDetailBrush = CreateFrozenBrush(0x94, 0x1D, 0x1D, 0x1F);

    // 清空按钮（常态 / 二次确认红底）深浅岛体双配色
    private static readonly Brush ShelfClearBg = FrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ShelfClearHoverBg = FrozenBrush(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ShelfClearBorder = FrozenBrush(0x1F, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ShelfClearFg = FrozenBrush(0xCC, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ShelfClearArmedBg = FrozenBrush(0x33, 0xFF, 0x45, 0x3A);
    private static readonly Brush ShelfClearArmedHoverBg = FrozenBrush(0x47, 0xFF, 0x45, 0x3A);
    private static readonly Brush ShelfClearArmedBorder = FrozenBrush(0x88, 0xFF, 0x45, 0x3A);
    private static readonly Brush ShelfClearArmedFg = FrozenBrush(0xFF, 0xFF, 0x69, 0x61);

    private static readonly Brush LightShelfClearBg = FrozenBrush(0x0E, 0x00, 0x00, 0x00);
    private static readonly Brush LightShelfClearHoverBg = FrozenBrush(0x1A, 0x00, 0x00, 0x00);
    private static readonly Brush LightShelfClearBorder = FrozenBrush(0x1A, 0x00, 0x00, 0x00);
    private static readonly Brush LightShelfClearFg = FrozenBrush(0xCC, 0x1D, 0x1D, 0x1F);
    private static readonly Brush LightShelfClearArmedBg = FrozenBrush(0x24, 0xD7, 0x00, 0x15);
    private static readonly Brush LightShelfClearArmedHoverBg = FrozenBrush(0x36, 0xD7, 0x00, 0x15);
    private static readonly Brush LightShelfClearArmedBorder = FrozenBrush(0x70, 0xD7, 0x00, 0x15);
    private static readonly Brush LightShelfClearArmedFg = FrozenBrush(0xFF, 0xD7, 0x00, 0x15);

    /// <summary>
    /// 列表层自己的透明度弹簧。不再借用 _expandedOpacity ——
    /// 从天气卡打开列表时 _expandedOpacity 已经是 1，借用它就是"旧的瞬间消失、新的瞬间出现"的硬切。
    /// 在 IslandWindow 构造函数里加进 _allSprings。
    /// </summary>
    private readonly SpringValue _shelfOpacity = new(0, 150, 24.5);

    /// <summary>
    /// 中转卡内页签切换（Clipboard ↔ Files）与实时数据变更时的快照交叉淡化弹簧（ζ≈1.0，零过冲闪烁）。
    /// 与 AgyQuota 的 _agySwitchSwap 同架构，在 IslandWindow 构造函数中注册至 _allSprings。
    /// </summary>
    private readonly SpringValue _shelfSwap = new(1, 260, 32.25);
    private bool _shelfSwapActive;
    private const double ShelfSwitchOutShift = 4.0;
    private const double ShelfSwitchInShift = 5.0;
    private const double ShelfRefreshOutShift = 2.0;
    private const double ShelfRefreshInShift = 2.5;
    private double _shelfSwapOutShiftPx = ShelfSwitchOutShift;
    private double _shelfSwapInShiftPx = ShelfSwitchInShift;
    private string? _lastShelfFingerprint;

    private ShelfStore? _shelfStore;
    private ShelfMode? _shelfMode;
    private bool _shelfWired;

    private double _shelfHeight = ExpandedHeight;
    private int _shelfRowCount;

    /// <summary>供单元测试检查中转卡内切页或实时刷新交叉淡化是否正在运行。</summary>
    internal bool IsShelfSwapTransitionActive => _shelfSwapActive;

    /// <summary>供单元测试读取中转卡计算出的目标高度（DIP）。</summary>
    internal double ShelfTargetHeight => _shelfHeight;

    // 滚动
    private double _scrollPos;
    private double _scrollVelocity;
    private bool _scrollHooked;
    private readonly Stopwatch _scrollClock = new();
    private LinearGradientBrush? _shelfMask;

    // 点击 / 拖出
    private Point? _dragOrigin;
    private ShelfEntry? _dragEntry;
    private bool _pressStoppedScroll;
    private bool _draggingOut;
    private bool _dragDispatchedForPress;

    internal Func<ShelfEntry, DataObject, bool>? ShelfDragOutOverrideForTest { get; set; }
    internal Action<ShelfEntry>? ShelfCopyOverrideForTest { get; set; }
    internal Action? SendPasteOverrideForTest { get; set; }
    internal bool IsShelfDraggingOutForTest => _draggingOut;
    internal bool IsPasteTimerPendingForTest => _pasteTimer?.IsEnabled == true;
    internal void SimulateShelfRowRightClickForTest(ShelfEntry entry) => CopyShelfEntry(entry);
    internal void FlushPendingPasteForTest()
    {
        if (_pasteTimer?.IsEnabled == true)
            OnPasteTick(null, EventArgs.Empty);
    }

    // 按下时固定目标。松开、写剪贴板和等待定时器期间都不再改投其他窗口。
    private ShelfPasteTarget _previousForeground;

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetClipboardOwner();

    // 说明行的临时提示（"Copied"），不被列表重建冲掉
    private string? _shelfHintFlash;
    private DispatcherTimer? _shelfHintTimer;

    // 手动一键清空按钮二次确认（3 秒内再次点击即清空当前标签页条目，不弹窗、不删用户硬盘真实文件）
    private bool _shelfClearArmed;
    private bool _shelfClearHovering;
    private bool _shelfClearPressed;
    private DispatcherTimer? _shelfClearArmTimer;

    internal bool IsShelfClearButtonVisible => ShelfClearButton.Visibility == Visibility.Visible;
    internal bool IsShelfClearArmedForTest => _shelfClearArmed;
    internal string ShelfClearButtonLabelForTest => ShelfClearButtonText.Text;
    internal void ClickShelfClearButtonForTest() => HandleShelfClearClick();
    internal void ExpireShelfClearConfirmForTest() => OnShelfClearArmTimeout(null, EventArgs.Empty);

    // 写完剪贴板稍等一拍再发 Ctrl+V：SetText 返回不代表别的进程已经读得到
    private DispatcherTimer? _pasteTimer;
    private Func<bool>? _pendingPaste;

    // 静默自动收起：打开后 10 秒不碰就收卡片（工具栏不跟着关）
    private const double ShelfIdleCloseSeconds = 10;
    private DispatcherTimer? _shelfIdleTimer;

    // 单行短文逐字打的长度上限；更长/多行走粘贴 —— 逐字打多行会把聊天框直接发出去
    private const int MaxTypedChars = 240;

    /// <summary>由 App 在启动时注入 —— 岛体自己不造数据源。</summary>
    public void BindShelf(ShelfStore store)
    {
        _shelfStore = store;
        WireShelf();
    }

    public bool IsShelfOpen => _shelfMode is not null;

    // 设置里关掉"文件中转站"后，拖放必须一起失效：否则文件拖到岛上仍会打开 Files 页并被记下来。
    private bool _shelfDropEnabled = true;

    internal bool IsShelfDropEnabledForTest => _shelfDropEnabled;

    /// <summary>由 App 按 <c>ShelfEnabled</c> 设置同步：关闭时拒收拖放（AllowDrop=false，效果 None，不落盘）。</summary>
    public void SetShelfDropEnabled(bool enabled)
    {
        _shelfDropEnabled = enabled;
        if (_shelfWired) AllowDrop = enabled;
    }

    private void WireShelf()
    {
        if (_shelfWired || _shelfStore is null) return;
        _shelfWired = true;

        _shelfStore.Changed += OnShelfStoreChanged;

        // 拖放在绑定时就接上：列表收着时把文件拖到岛上，也能直接打开 Files 页
        AllowDrop = _shelfDropEnabled;
        DragEnter += OnShelfDragOver;
        DragOver += OnShelfDragOver;
        Drop += OnShelfDrop;

        // 滚轮挂在整座岛上而不是行上：行与行之间、标题区域滚轮也要有效
        IslandBody.PreviewMouseWheel += OnShelfWheel;

        // 指针回到岛体/工具栏上 = 还在使用，静默倒计时重来
        IslandBody.MouseEnter += (_, _) => RestartShelfIdle();
        Toolbar.MouseEnter += (_, _) => RestartShelfIdle();

        // 标题行一键清空按钮：阻止事件冒泡到岛体，两步内联确认防误触
        ShelfClearButton.MouseEnter += (_, _) =>
        {
            _shelfClearHovering = true;
            UpdateShelfClearButtonVisuals();
        };
        ShelfClearButton.MouseLeave += (_, _) =>
        {
            _shelfClearHovering = false;
            _shelfClearPressed = false;
            UpdateShelfClearButtonVisuals();
        };
        ShelfClearButton.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _shelfClearPressed = true;
            UpdateShelfClearButtonVisuals();
        };
        ShelfClearButton.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var wasPressed = _shelfClearPressed;
            _shelfClearPressed = false;
            UpdateShelfClearButtonVisuals();
            if (wasPressed) HandleShelfClearClick();
        };
    }

    /// <summary>打开（或切换）岛内的中转区域。</summary>
    public void OpenShelf(ShelfMode mode)
    {
        if (_shelfStore is null) return;
        WireShelf();
        if (_shelfMode is null) _previousForeground = default;
        CapturePreviousForegroundWindow();
        ClearCompetingOverlaysFor(OverlayTarget.Shelf);

        var switching = _shelfMode is not null && _shelfMode != mode;
        if (switching || _shelfMode is null)
            ResetShelfClearConfirm(updateVisuals: false);

        // 不关工具栏：点一下只是把卡片换成列表，下面那排模块要留着 ——
        // 和点天气一样，随手还能切到别的视图。卡片也不再长高，没有互相挤的问题。

        // 切歌转场的快照层画在列表之上，开列表时直接收尾
        if (_snapshotActive) EndContentTransition();

        var preCaptured = false;
        if (switching)
        {
            var shouldCrossFade = _shelfOpacity.Current > 0.5 && _lastShelfFingerprint is not null;
            if (shouldCrossFade)
            {
                CaptureShelfSwapSnapshot();
                preCaptured = ShelfSwapSnapshot.Source is not null;
            }
            else
            {
                EndShelfSwapTransition();
            }
        }
        else if (_shelfMode is null)
        {
            EndShelfSwapTransition();
            _lastShelfFingerprint = null;
        }

        _shelfMode = mode;

        if (ShelfContent.Visibility != Visibility.Visible)
            ShelfContent.Visibility = Visibility.Visible;

        if (switching || _shelfOpacity.Current < 0.01)
        {
            _scrollPos = 0;
            _scrollVelocity = 0;
            ShelfScrollShift.Y = 0;
        }

        // RebuildShelfInternal 里算指纹、交叉淡化、高度、长画布、ApplyState —— 一条路径，不在这里重复
        RebuildShelfInternal(isTabSwitch: switching, preCapturedSnapshot: preCaptured);

        // 打开（或切页）都重新计时：10 秒静默才收
        StartShelfIdleTimer();

        // 工具栏上“哪一颗亮着”跟着开了哪一页走（从拖入文件等路径打开时也要同步）
        if (_toolbarOpen) RefreshToolbarStates();
    }

    public void CloseShelf()
    {
        if (_shelfMode is null) return;

        _shelfMode = null;
        _lastShelfFingerprint = null;
        _shelfHintFlash = null;
        _shelfHintTimer?.Stop();
        ResetShelfClearConfirm(updateVisuals: false);
        EndShelfSwapTransition();
        StopScroll();
        StopShelfIdleTimer();
        _dragOrigin = null;
        _dragEntry = null;

        // 画布不在这里缩：形状还在收，立刻缩会把下半截裁掉。
        // 由渲染帧在形状进了 140 以内之后再还原（MaybeShrinkShelfCanvas）
        ApplyState(animate: true);

        if (_toolbarOpen) RefreshToolbarStates();
    }

    // ================= 尺寸 =================

    /// <summary>
    /// 卡片高度 = 内容实测高度 + 上下留白。
    /// 列表视口高度由行数直接算（行高固定），其余部分（标题两行、说明行）交给 Measure，
    /// 这样字号或字体变了也不会对不上。
    /// </summary>
    private void RefreshShelfHeight()
    {
        var visibleRows = Math.Clamp(_shelfRowCount, 1, ShelfMaxRows);
        ShelfViewport.Height = (visibleRows * ShelfRowPitch) - ShelfRowGap;

        // 卡片高度跟着条目数长：1–2 条 ≈ 天气卡（140），再多每条多一行，最多 6 行。
        // 画布 / 窗口同步由 RebuildShelf 里的 SetCanvasHeight 走 ShelfCanvasFor，
        // 形状与 ContentHost.Clip 同帧更新（_geoCanvas 进脏检查），不会透出桌面。
        var content = 26 /*标题行*/ + 6 /*间距*/ + ShelfViewport.Height + (2 * ShelfPadV);
        _shelfHeight = Math.Max(ExpandedHeight, Math.Ceiling(content));
    }

    /// <summary>
    /// 画布至少要装得下弹簧的首摆过冲，否则形状会探出画布。
    /// 普通长高 ζ≈0.76（约 3%）；从灵动点入场 ζ≈0.60（约 9.5%），按大的留。
    /// </summary>
    private double ShelfCanvasFor(double cardHeight)
    {
        // 卡片不超过展开态高度时，画布就是默认的 140 —— 不长高，窗口也不动
        if (cardHeight <= ExpandedHeight + 0.5) return BodyCanvasHeight;

        var from = Math.Min(_height.Current, cardHeight);
        var overshoot = 0.10 * Math.Max(0, cardHeight - from);
        // 向上取偶数：确保 (_canvasHeight - h) / 2 在偶高度胶囊/卡片下无 0.5px 布局舍入抖动
        var raw = Math.Ceiling(cardHeight + overshoot + 8);
        return ((int)raw & 1) != 0 ? raw + 1 : raw;
    }

    private int _windowHeightUpdateScheduled;

    /// <summary>当前画布高度（DIP），供测试断言每帧与 LayoutShift / IslandBody.Height 原子同步。</summary>
    internal double CanvasHeight => _canvasHeight;

    /// <summary>当前弹簧驱动的岛体高度（DIP），供测试校验每帧 LayoutShift.Y 不变量。</summary>
    internal double CurrentHeight => _height.Current;

    /// <summary>默认画布高度（140 DIP）。</summary>
    internal double DefaultCanvasHeight => BodyCanvasHeight;

    /// <summary>窗口空闲高度（逻辑 DIP，未乘岛体缩放倍率）。</summary>
    internal double IdleWindowHeight => _windowHeightIdle > 0 ? _windowHeightIdle : BaseWindowHeightIdle;

    /// <summary>是否已排入延后窗口高度同步回调（Background 优先级）。</summary>
    internal bool IsWindowHeightUpdatePending => Volatile.Read(ref _windowHeightUpdateScheduled) != 0;

    /// <summary>
    /// 改画布高度（不碰视觉）。调用方负责紧接着同步视觉（或在 ApplyVisuals 算 offsetY 之前调用）：
    /// - 变高（target &gt; _canvasHeight）：先扩 Window.Height（IslandLayout 顶对齐，底边透明区增高
    ///   对顶部像素 0px 位移），再改 _canvasHeight 与 IslandBody.Height，防止同步 WM_SIZE 读到新画布配旧偏移；
    /// - 变矮（target &lt; _canvasHeight）：只改 _canvasHeight 与 IslandBody.Height，绝不同步缩 Window.Height，
    ///   让本帧 ApplyVisuals 原子刷新 LayoutShift / BodyShape / ContentHost.Clip，再经 Background 延后收缩窗口，
    ///   彻底消除收起末帧一帧闪烁。
    /// </summary>
    private void SetCanvasHeight(double target)
    {
        if (Math.Abs(_canvasHeight - target) < 0.5) return;

        if (target > _canvasHeight)
        {
            ApplyRequiredWindowHeight(ComputeRequiredWindowHeight(target));

            _canvasHeight = target;
            IslandBody.Height = target;
        }
        else
        {
            _canvasHeight = target;
            IslandBody.Height = target;
            ScheduleDeferredWindowHeightUpdate();
        }
    }

    private double ComputeRequiredWindowHeight(double canvasHeight)
    {
        var idle = IdleWindowHeight;
        var need = Math.Max(idle, canvasHeight + (idle - BodyCanvasHeight));
        if (_toolbarOpen) need = Math.Max(need, ToolbarWindowHeight);
        if (_agyTasksPopoverOpen || AgyTasksPopover.Visibility == Visibility.Visible)
        {
            var popH = Math.Max(48.0, AgyTasksPopover.DesiredSize.Height);
            need = Math.Max(need, Math.Ceiling(_agyTasksPopoverTargetY + popH + 12.0));
        }
        foreach (var min in _minWindowHeights.Values)
            need = Math.Max(need, min);
        return need;
    }

    /// <summary>各来源（工具栏弹入过冲、AGY 任务浮层等）登记的窗口最小高度，参与 <see cref="ComputeRequiredWindowHeight"/>。</summary>
    private readonly Dictionary<string, double> _minWindowHeights = new(StringComparer.Ordinal);

    /// <summary>
    /// 统一登记某来源要求的窗口最小高度：比当前窗口高则立即撑高（防裁切）；
    /// 变小或清除（h &lt;= 0）不在此处收缩，由调用方随后的 <see cref="UpdateWindowHeight"/> / 延后同步统一回收。
    /// </summary>
    internal void RequestMinWindowHeight(string source, double h)
    {
        if (!double.IsFinite(h) || h <= 0.0)
        {
            _minWindowHeights.Remove(source);
            return;
        }

        _minWindowHeights[source] = h;
        var scaled = ScaleWindowDimension(h);
        if (Height < scaled - 0.5)
            Height = scaled;
    }

    /// <summary>窗口高度"立即撑高、延后收缩"的统一出口（入参为未缩放逻辑 DIP）。</summary>
    private void ApplyRequiredWindowHeight(double need)
    {
        var scaled = ScaleWindowDimension(need);
        if (scaled > Height + 0.5)
            Height = scaled;
        else if (Height > scaled + 0.5)
            ScheduleDeferredWindowHeightUpdate();
    }

    /// <summary>
    /// 窗口高度的唯一出口。平时 168（按岛体缩放倍率换算）；列表/长卡片开着时 = 画布 + 与平时相同的余量；
    /// 工具栏开着时再与它要的高度取大。
    /// </summary>
    private void UpdateWindowHeight()
    {
        var scaled = ScaleWindowDimension(ComputeRequiredWindowHeight(_canvasHeight));
        if (Math.Abs(Height - scaled) > 0.5) Height = scaled;
    }

    /// <summary>
    /// 合并调度延后的窗口高度同步（Background 优先级，严格晚于 Render 布局与提交）。
    /// 执行时按最新 _canvasHeight 与 _toolbarOpen 动态重算，防收起后立即重展开的竞态。
    /// </summary>
    private void ScheduleDeferredWindowHeightUpdate()
    {
        if (_isClosed) return;
        if (Interlocked.Exchange(ref _windowHeightUpdateScheduled, 1) != 0) return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _windowHeightUpdateScheduled, 0);
            if (_isClosed) return;
            UpdateWindowHeight();
        });
    }

    /// <summary>
    /// 列表关闭、淡出且高度弹簧停稳后再将 ShelfContent 切回 Collapsed，
    /// 避免在形变动画中途触发 AffectsMeasure 布局传递。
    /// </summary>
    private void MaybeCollapseShelfContent()
    {
        if (_shelfMode is not null) return;
        if (!_height.IsAtRest) return;
        if (!_shelfOpacity.IsAtRest || _shelfOpacity.Current > 0.004) return;

        if (_shelfSwapActive) EndShelfSwapTransition();

        if (ShelfContent.Visibility == Visibility.Visible)
            ShelfContent.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 由 ApplyVisuals 每帧在算偏移之前调用：中转卡与 AGY 额度卡均已关、淡出完毕，
    /// 且高度弹簧彻底停稳在默认画布以内后，才原子回收画布并延后收缩窗口高度。
    /// </summary>
    private void MaybeShrinkShelfCanvas()
    {
        if (_shelfMode is not null || IsAgyQuotaCardVisible) return;
        if (_canvasHeight <= BodyCanvasHeight + 0.5) return;
        if (!_height.IsAtRest) return;
        if (!_shelfOpacity.IsAtRest || _shelfOpacity.Current > 0.004) return;
        if (!_agyQuotaOpacity.IsAtRest || _agyQuotaOpacity.Current > 0.004) return;
        if (_height.Target > BodyCanvasHeight + 0.5 || _height.Current > BodyCanvasHeight + 0.5) return;

        SetCanvasHeight(BodyCanvasHeight);
    }

    // ================= 渲染与快照交叉淡化 =================

    private void OnShelfStoreChanged()
    {
        if (_isClosed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnShelfStoreChanged);
            return;
        }
        if (_shelfMode is null || _shelfStore is null) return;
        RebuildShelfInternal(isTabSwitch: false, preCapturedSnapshot: false);
    }

    private string ComputeShelfFingerprint(ShelfMode mode, IReadOnlyList<ShelfEntry> source)
    {
        var sb = new StringBuilder(128 + (source.Count * 48));
        sb.Append(Loc.IsZh ? "Zh|" : "En|");
        sb.Append(mode == ShelfMode.Files ? 'F' : 'C').Append('|').Append(source.Count).Append('|');
        for (var i = 0; i < source.Count; i++)
        {
            var entry = source[i];
            sb.Append((int)entry.Kind).Append(':')
              .Append(entry.At.Ticks).Append(':')
              .Append(entry.IsTemporary ? '1' : '0').Append(':');
            if (entry.Kind == ShelfKind.Image && entry.HasImage)
            {
                var w = entry.ImagePixelWidth > 0 ? entry.ImagePixelWidth : (entry.RawImage?.PixelWidth ?? 0);
                var h = entry.ImagePixelHeight > 0 ? entry.ImagePixelHeight : (entry.RawImage?.PixelHeight ?? 0);
                sb.Append(RuntimeHelpers.GetHashCode(entry)).Append('x')
                  .Append(w).Append('x').Append(h);
            }
            else
            {
                sb.Append(entry.Text);
            }
            sb.Append('|');
        }
        return sb.ToString();
    }

    private void CaptureShelfSwapSnapshot()
    {
        if (_shelfSwapActive)
            EndShelfSwapTransition();

        try
        {
            var dipW = ShelfBody.ActualWidth > 1 ? ShelfBody.ActualWidth : ShelfContentWidth;
            if (ShelfBody.ActualHeight <= 1 && ShelfBody.DesiredSize.Height <= 1)
                ShelfBody.Measure(new Size(ShelfContentWidth, double.PositiveInfinity));

            var dipH = ShelfBody.ActualHeight > 1
                ? ShelfBody.ActualHeight
                : (ShelfBody.DesiredSize.Height > 1
                    ? ShelfBody.DesiredSize.Height
                    : Math.Max(1.0, _shelfHeight - (2 * ShelfPadV)));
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

            rtb.Render(ShelfBody);
            rtb.Freeze();

            ShelfSwapSnapshot.Source = rtb;
            ShelfSwapSnapshot.Visibility = Visibility.Visible;
            ShelfSwapSnapshot.Opacity = 1;
            ShelfSwapOutShift.Y = 0;
        }
        catch
        {
            ShelfSwapSnapshot.Source = null;
            ShelfSwapSnapshot.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyShelfSwapVisuals()
    {
        var swap = Math.Clamp(_shelfSwap.Current, 0, 1);
        var fadeOut = Math.Clamp(1.0 - (swap * 1.55), 0, 1);
        var fadeIn = Math.Clamp((swap - 0.10) / 0.72, 0, 1);

        if (ShelfSwapSnapshot.Source is not null)
        {
            ShelfSwapSnapshot.Opacity = fadeOut;
            ShelfSwapOutShift.Y = (1.0 - fadeOut) * -_shelfSwapOutShiftPx;
        }

        ShelfBody.Opacity = fadeIn;
        ShelfSwapInShift.Y = (1.0 - fadeIn) * _shelfSwapInShiftPx;
    }

    private void EndShelfSwapTransition()
    {
        _shelfSwapActive = false;
        _shelfSwap.SnapTo(1);
        ShelfSwapSnapshot.Visibility = Visibility.Collapsed;
        ShelfSwapSnapshot.Source = null;
        ShelfSwapSnapshot.Opacity = 0;
        ShelfSwapOutShift.Y = 0;
        ShelfBody.Opacity = 1;
        ShelfSwapInShift.Y = 0;
    }

    private void RebuildShelfInternal(bool isTabSwitch, bool preCapturedSnapshot)
    {
        if (_isClosed || _shelfMode is not { } mode || _shelfStore is null) return;

        var files = mode == ShelfMode.Files;
        var source = files ? _shelfStore.Files : _shelfStore.Clipboard;
        var fingerprint = ComputeShelfFingerprint(mode, source);

        // 内容完全未变（如 Files 页打开期间后台剪贴板触发 Changed）：静默跳过、不重建、不拍快照、不挂渲染循环
        if (!isTabSwitch
            && _lastShelfFingerprint is not null
            && string.Equals(fingerprint, _lastShelfFingerprint, StringComparison.Ordinal))
        {
            return;
        }

        var shouldCrossFade = preCapturedSnapshot;
        if (!preCapturedSnapshot)
        {
            shouldCrossFade = !isTabSwitch
                && _shelfOpacity.Current > 0.5
                && _lastShelfFingerprint is not null;

            if (shouldCrossFade)
                CaptureShelfSwapSnapshot();
            else
                EndShelfSwapTransition();
        }

        ShelfHeader.Text = files ? Loc.Island.ShelfFilesTitle : Loc.Island.ShelfClipboardTitle;
        RefreshShelfHint();
        if (source.Count == 0 && _shelfClearArmed)
            ResetShelfClearConfirm(updateVisuals: false);
        UpdateShelfClearButtonVisuals();

        ShelfRows.Children.Clear();

        var light = _lightSurface.Current > 0.5;
        var detailBrush = light ? LightShelfDetailBrush : ShelfDetailBrush;

        if (source.Count == 0)
        {
            _shelfRowCount = 1;
            ShelfRows.Children.Add(new TextBlock
            {
                Text = files ? Loc.Island.ShelfEmptyFilesHint : Loc.Island.ShelfEmptyClipboardHint,
                FontFamily = ResolveUiFont(),
                Foreground = detailBrush,
                FontSize = 12,
                Height = ShelfRowHeight,
                Padding = new Thickness(0, 10, 0, 0),
            });
        }
        else
        {
            _shelfRowCount = source.Count;
            for (var i = 0; i < source.Count; i++)
                ShelfRows.Children.Add(BuildShelfRow(source[i], last: i == source.Count - 1));
        }

        RefreshShelfHeight();
        _lastShelfFingerprint = fingerprint;

        var transitioned = shouldCrossFade && ShelfSwapSnapshot.Source is not null;
        if (transitioned)
        {
            _shelfSwapOutShiftPx = isTabSwitch ? ShelfSwitchOutShift : ShelfRefreshOutShift;
            _shelfSwapInShiftPx = isTabSwitch ? ShelfSwitchInShift : ShelfRefreshInShift;
            _shelfSwap.Configure(isTabSwitch ? 260 : 220, isTabSwitch ? 32.25 : 29.7); // ζ≈1.0，平滑无过冲
            _shelfSwapActive = true;
            _shelfSwap.SnapTo(0);
            _shelfSwap.SetTarget(1);
            ApplyShelfSwapVisuals();
        }
        else if (shouldCrossFade)
        {
            EndShelfSwapTransition();
        }

        // 画布只长不缩（见类注释）。长了就先撑高窗口再改画布并当场同步视觉；
        // 即便画布先前已被撑高、本次无需扩画布，仍须重算窗口高度，避免工具栏在更高卡片下方被底边裁切。
        var canvas = Math.Max(_canvasHeight, ShelfCanvasFor(_shelfHeight));
        if (canvas > _canvasHeight + 0.5)
        {
            SetCanvasHeight(canvas);
            ApplyVisuals();
        }
        else
        {
            ApplyRequiredWindowHeight(ComputeRequiredWindowHeight(_canvasHeight));
        }

        // 行数变了，岛体目标高度也要跟着走；若高度不变但触发了交叉淡化，ApplyState 内会按 AnyAnimationActive 挂接渲染循环
        ApplyState(animate: true);

        // 条目变少时把位置收回来，别停在空白处
        _scrollPos = Math.Clamp(_scrollPos, 0, MaxScroll());
        if (Math.Abs(_scrollVelocity) > 0) ProjectLanding();
        ApplyScrollVisual(atRest: !_scrollHooked);
    }

    private void ApplyShelfTheme(bool rebuildRowsIfVisible = false)
    {
        ShelfHeader.Foreground = ThemeExpandedPrimaryBrush;
        ShelfSub.Foreground = ThemeSecondaryBrush;
        UpdateShelfClearButtonVisuals();
        if (rebuildRowsIfVisible && _shelfMode is not null && _shelfStore is not null)
        {
            _lastShelfFingerprint = null;
            RebuildShelfInternal(isTabSwitch: false, preCapturedSnapshot: false);
        }
    }

    private int CurrentShelfItemCount() => _shelfMode switch
    {
        ShelfMode.Files => _shelfStore?.Files.Count ?? 0,
        ShelfMode.Clipboard => _shelfStore?.Clipboard.Count ?? 0,
        _ => 0,
    };

    private void UpdateShelfClearButtonVisuals()
    {
        var count = CurrentShelfItemCount();
        var visible = _shelfMode is not null && count > 0;
        ShelfClearButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            ShelfClearButton.Opacity = 1.0;
            return;
        }

        ShelfClearButtonText.Text = _shelfClearArmed
            ? Loc.Island.ShelfClearConfirm
            : Loc.Island.ShelfClearButton;

        var light = _lightSurface.Current > 0.5;
        if (_shelfClearArmed)
        {
            ShelfClearButton.Background = _shelfClearHovering
                ? (light ? LightShelfClearArmedHoverBg : ShelfClearArmedHoverBg)
                : (light ? LightShelfClearArmedBg : ShelfClearArmedBg);
            ShelfClearButton.BorderBrush = light ? LightShelfClearArmedBorder : ShelfClearArmedBorder;
            ShelfClearButtonText.Foreground = light ? LightShelfClearArmedFg : ShelfClearArmedFg;
        }
        else
        {
            ShelfClearButton.Background = _shelfClearHovering
                ? (light ? LightShelfClearHoverBg : ShelfClearHoverBg)
                : (light ? LightShelfClearBg : ShelfClearBg);
            ShelfClearButton.BorderBrush = light ? LightShelfClearBorder : ShelfClearBorder;
            ShelfClearButtonText.Foreground = light ? LightShelfClearFg : ShelfClearFg;
        }

        ShelfClearButton.Opacity = _shelfClearPressed ? 0.78 : 1.0;
    }

    private void HandleShelfClearClick()
    {
        if (_isClosed || _shelfMode is not { } mode || _shelfStore is null) return;
        if (CurrentShelfItemCount() <= 0)
        {
            ResetShelfClearConfirm(updateVisuals: true);
            return;
        }

        RestartShelfIdle();

        if (!_shelfClearArmed)
        {
            _shelfClearArmed = true;
            _shelfClearArmTimer ??= CreateShelfClearArmTimer();
            _shelfClearArmTimer.Stop();
            _shelfClearArmTimer.Start();
            UpdateShelfClearButtonVisuals();
            return;
        }

        ResetShelfClearConfirm(updateVisuals: false);
        if (mode == ShelfMode.Files)
            _ = _shelfStore.ClearFiles();
        else
            _shelfStore.ClearClipboard();

        UpdateShelfClearButtonVisuals();
    }

    private DispatcherTimer CreateShelfClearArmTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += OnShelfClearArmTimeout;
        return timer;
    }

    private void OnShelfClearArmTimeout(object? sender, EventArgs e)
    {
        _shelfClearArmTimer?.Stop();
        if (_isClosed) return;
        ResetShelfClearConfirm(updateVisuals: true);
    }

    private void ResetShelfClearConfirm(bool updateVisuals)
    {
        _shelfClearArmTimer?.Stop();
        _shelfClearArmed = false;
        _shelfClearPressed = false;
        if (updateVisuals && !_isClosed)
            UpdateShelfClearButtonVisuals();
    }

    private Border BuildShelfRow(ShelfEntry entry, bool last)
    {
        var light = _lightSurface.Current > 0.5;
        var rowHover = light ? LightShelfRowHover : ShelfRowHover;
        var tileFill = light ? LightShelfTileFill : ShelfTileFill;
        var removeHover = light ? LightShelfRemoveHover : ShelfRemoveHover;
        var titleBrush = light ? LightShelfTitleBrush : ShelfTitleBrush;
        var glyphBrush = light ? LightShelfGlyphBrush : ShelfGlyphBrush;
        var detailBrush = light ? LightShelfDetailBrush : ShelfDetailBrush;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 左侧 28×28 小方块：图片优先用轻量化缩略图，文字 / 文件给字形。与标题区 40×40 的图标块同一种语言
        Border tile;
        var previewBitmap = entry.Thumbnail ?? entry.RawImage;
        if (previewBitmap is { } bitmap)
        {
            var brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            tile = new Border { Background = brush };
            RenderOptions.SetBitmapScalingMode(tile, BitmapScalingMode.HighQuality);
        }
        else
        {
            tile = new Border
            {
                Background = tileFill,
                Child = new TextBlock
                {
                    Text = entry.Kind == ShelfKind.File ? "\uE8A5" : "\uE8C8",
                    FontFamily = ResolveIconFont(),
                    FontSize = 13,
                    Foreground = glyphBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
        }

        tile.Width = 24;
        tile.Height = 24;
        tile.CornerRadius = new CornerRadius(6);
        tile.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(tile, 0);
        grid.Children.Add(tile);

        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 8, 0),
        };
        text.Children.Add(new TextBlock
        {
            Text = entry.Title,
            FontFamily = ResolveUiFont(),
            Foreground = titleBrush,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Left,
        });
        text.Children.Add(new TextBlock
        {
            Text = entry.Detail,
            FontFamily = ResolveUiFont(),
            Foreground = detailBrush,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Left,
            Margin = new Thickness(0, 1, 0, 0),
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        // 删除：用 Border 而不是 Button —— Button 的默认模板悬停时会画系统蓝底，和岛体格格不入。
        // 平时隐藏，悬停到行上才出现，版面更干净
        var remove = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = Brushes.Transparent,
            Opacity = 0,
            IsHitTestVisible = false,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "\uE711",
                FontFamily = ResolveIconFont(),
                FontSize = 9,
                Foreground = detailBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        remove.MouseEnter += (_, _) => remove.Background = removeHover;
        remove.MouseLeave += (_, _) => remove.Background = Brushes.Transparent;
        remove.MouseLeftButtonDown += (_, e) => e.Handled = true;
        remove.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _shelfStore?.Remove(entry);
        };
        Grid.SetColumn(remove, 2);
        grid.Children.Add(remove);

        var row = new Border
        {
            Child = grid,
            Height = ShelfRowHeight,
            CornerRadius = new CornerRadius(10),
            Background = ShelfRowRest,
            // 视口比内容区左右各宽 6（XAML 里 Margin=-6），悬停底色因此比文字宽一圈，文字仍与标题左对齐
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(0, 0, 0, last ? 0 : ShelfRowGap),
            Cursor = Cursors.Hand,
        };

        row.MouseEnter += (_, _) =>
        {
            row.Background = rowHover;
            remove.Opacity = 1;
            remove.IsHitTestVisible = true;
        };
        row.MouseLeave += (_, _) =>
        {
            row.Background = ShelfRowRest;
            remove.Opacity = 0;
            remove.IsHitTestVisible = false;
            if (Mouse.LeftButton != MouseButtonState.Pressed)
            {
                _dragOrigin = null;
                _dragEntry = null;
                _pressStoppedScroll = false;
                _dragDispatchedForPress = false;
            }
        };

        row.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            BeginShelfRowPress(entry, e.GetPosition(this));
        };

        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;   // 不让它冒泡到岛体去把卡片收起
            CompleteShelfRowRelease(entry);
        };

        // 右键 = 仅复制到剪贴板（吞掉 Down/Up 绝不冒泡呼出工具栏，也不粘贴）
        row.MouseRightButtonDown += (_, e) => e.Handled = true;
        row.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            CopyShelfEntry(entry);
        };

        row.PreviewMouseMove += OnShelfRowMove;

        return row;
    }

    private void BeginShelfRowPress(ShelfEntry entry, Point position)
    {
        CapturePreviousForegroundWindow();

        // iOS 的规矩：滑动中点一下是"停住"，不是"点中那一行"
        _pressStoppedScroll = Math.Abs(_scrollVelocity) > 20;
        if (_pressStoppedScroll)
        {
            StopScroll();
            return;
        }

        RestartShelfIdle();
        _dragOrigin = position;
        _dragEntry = entry;
        _dragDispatchedForPress = false;
    }

    private bool CompleteShelfRowRelease(ShelfEntry entry)
    {
        var wasPress = _dragEntry == entry && !_pressStoppedScroll && !_dragDispatchedForPress;
        _dragOrigin = null;
        _dragEntry = null;
        _pressStoppedScroll = false;
        _dragDispatchedForPress = false;

        if (!wasPress) return false;

        RestartShelfIdle();
        if (_shelfMode == ShelfMode.Clipboard)
            FillClipboardEntry(entry);
        else
            InputShelfEntry(entry);
        return true;
    }

    // ================= 说明行 =================

    /// <summary>副标题：平时显示条数与操作提示，复制成功等反馈会临时占用它 1.6 秒。</summary>
    private void RefreshShelfHint()
    {
        if (_shelfHintFlash is { } flash)
        {
            ShelfSub.Text = flash;
            return;
        }

        var files = _shelfMode == ShelfMode.Files;
        var count = files
            ? _shelfStore?.Files.Count ?? 0
            : _shelfStore?.Clipboard.Count ?? 0;

        ShelfSub.Text = files
            ? Loc.Island.ShelfFilesCountHint(count)
            : count > 0
                ? $"{count} · {Loc.Island.ShelfClipboardDragHint}"
                : Loc.Island.ShelfClipboardDragHint;
    }

    private void FlashShelfHint(string text)
    {
        _shelfHintFlash = text;
        RefreshShelfHint();

        _shelfHintTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _shelfHintTimer.Stop();
        _shelfHintTimer.Tick -= OnShelfHintTimeout;
        _shelfHintTimer.Tick += OnShelfHintTimeout;
        _shelfHintTimer.Start();
    }

    private void OnShelfHintTimeout(object? sender, EventArgs e)
    {
        _shelfHintTimer?.Stop();
        if (_isClosed) return;
        _shelfHintFlash = null;
        RefreshShelfHint();
    }

    // ================= 复制 / 拖出 / 拖入 =================

    private void CopyShelfEntry(ShelfEntry entry)
    {
        try
        {
            WriteEntryToClipboard(entry);
            FlashShelfHint(Loc.Island.ShelfCopiedToClipboard);
        }
        catch
        {
            FlashShelfHint(Loc.Island.ShelfCopyFailed);
        }
    }

    /// <summary>
    /// 左键点击 = 把内容送进当前焦点输入框，而不是只复制。
    ///
    /// 岛体是 WS_EX_NOACTIVATE：点击不抢焦点，焦点还停在用户正在打字的框上，
    /// 所以对"当前焦点"发货就行。
    ///
    /// - 单行短文字 / 文件路径：逐字 SendInput，不碰剪贴板（路径没有换行，不会误发消息）；
    /// - 多行 / 长文字、图片：写剪贴板 + 模拟 Ctrl+V —— 逐字打多行会把聊天框直接发出去。
    /// </summary>
    private void InputShelfEntry(ShelfEntry entry)
    {
        try
        {
            switch (entry.Kind)
            {
                case ShelfKind.Text when entry.Text.Contains('\n') || entry.Text.Length > MaxTypedChars:
                    PasteEntry(entry);
                    break;

                case ShelfKind.Text:
                    NativeMethods.SendUnicodeString(entry.Text);
                    FlashShelfHint(Loc.Island.ShelfTypedAtCursor);
                    break;

                case ShelfKind.Image when entry.HasImage:
                    PasteEntry(entry);
                    break;

                case ShelfKind.File:
                    // 文件条目打进完整路径；要把文件本体丢给聊天/资源管理器，拖出去
                    NativeMethods.SendUnicodeString(entry.Text);
                    FlashShelfHint(Loc.Island.ShelfPathTypedAtCursor);
                    break;
            }
        }
        catch
        {
            FlashShelfHint(Loc.Island.ShelfInputFailed);
        }
    }

    /// <summary>
    /// 剪贴板页和文件页共用同一套延迟投递检查。剪贴板页复制成功后收起。
    /// </summary>
    private void FillClipboardEntry(ShelfEntry entry)
    {
        try
        {
            PasteEntry(entry, closeShelf: true);
        }
        catch
        {
            FlashShelfHint(Loc.Island.ShelfCopyFailed);
        }
    }

    private void CapturePreviousForegroundWindow()
    {
        var self = new WindowInteropHelper(this).Handle;
        if (self == 0 || ShelfCopyOverrideForTest is not null)
        {
            _previousForeground = default;
            return;
        }

        var foreground = GetForegroundWindow();
        if (foreground != self) _previousForeground = ResolvePasteTarget(foreground);
    }

    private static ShelfPasteTarget ResolvePasteTarget(nint window)
    {
        if (window == 0 || !IsWindow(window)) return default;
        var thread = NativeMethods.GetWindowThreadProcessId(window, out var process);
        return thread == 0 || process == 0 || process == Environment.ProcessId
            ? default : new(window, thread, process);
    }

    private void PasteEntry(ShelfEntry entry, bool closeShelf = false)
    {
        var target = _previousForeground;
        var simulated = ShelfCopyOverrideForTest is not null;
        WriteEntryToClipboard(entry);
        var sequence = simulated ? 0 : Providers.ClipboardProvider.GetClipboardSequenceNumber();
        if (closeShelf) CloseShelf();
        else FlashShelfHint(Loc.Island.ShelfPasting);

        if (simulated)
        {
            // 注入的复制路径绝不读系统剪贴板、切前台或发真实按键。
            if (SendPasteOverrideForTest is { } send) SchedulePasteCtrlV(() => { send(); return true; });
            return;
        }

        // 如果别的进程抢在取序号前写入，不能把对方的序号当成自己的。
        var owner = GetClipboardOwner();
        var self = new WindowInteropHelper(this).Handle;
        if (_isClosed || sequence == 0 || owner == 0
            || NativeMethods.GetWindowThreadProcessId(owner, out var process) == 0
            || process != Environment.ProcessId
            || !target.TryPrepare(self, GetForegroundWindow, ResolvePasteTarget, SetForegroundWindow))
        {
            NotifyPasteCancelled();
            return;
        }

        SchedulePasteCtrlV(() => target.TrySend(sequence, GetForegroundWindow, ResolvePasteTarget,
            Providers.ClipboardProvider.GetClipboardSequenceNumber, SendPasteOverrideForTest ?? NativeMethods.SendCtrlV));
    }

    private void SchedulePasteCtrlV(Func<bool> trySend)
    {
        _pendingPaste = trySend;
        _pasteTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
        _pasteTimer.Stop();
        _pasteTimer.Tick -= OnPasteTick;
        _pasteTimer.Tick += OnPasteTick;
        _pasteTimer.Start();
    }

    private void OnPasteTick(object? sender, EventArgs e)
    {
        _pasteTimer?.Stop();
        var trySend = _pendingPaste;
        _pendingPaste = null;
        if (!_isClosed && trySend is not null && !trySend()) NotifyPasteCancelled();
    }

    private void NotifyPasteCancelled()
    {
        var text = Loc.Pick("Paste cancelled. Check clipboard first.", "自动粘贴已取消，请核对后手动粘贴");
        if (IsShelfOpen) FlashShelfHint(text);
        else TryEnqueueMilestoneBanner(new SideBannerItem(
            Kind: SideBannerKind.ClipboardPasteCancelled,
            OwnerProviderId: string.Empty,
            Text: text,
            Glyph: "\uE77F",
            UseDot: false,
            DarkAccent: Color.FromRgb(0xFF, 0xD6, 0x0A),
            LightAccent: Color.FromRgb(0xB2, 0x50, 0x00),
            ReplaceActiveSameKind: true));
    }

    /// <summary>把条目写进剪贴板。自己写的那一份由 MarkSelfCopy 记下，监听器不会重复入库。</summary>
    private void WriteEntryToClipboard(ShelfEntry entry)
    {
        // 新复制（包括右键）立即撤销旧定时器，避免 OLE 读写重入时发送上一次按键。
        _pasteTimer?.Stop();
        _pendingPaste = null;
        // 告诉数据层"接下来这次剪贴板变化是我自己写的"，
        // 否则 ClipboardProvider 会把它当新内容再记一条，列表在指针底下重排
        var decodedImage = entry.Kind == ShelfKind.Image ? entry.Image : null;
        _shelfStore?.MarkSelfCopy(entry, decodedImage);
        if (ShelfCopyOverrideForTest is { } copy)
        {
            copy(entry);
            return;
        }

        switch (entry.Kind)
        {
            case ShelfKind.Text:
                Clipboard.SetText(entry.Text);
                break;

            case ShelfKind.Image when decodedImage is { } img:
                Clipboard.SetImage(img);
                break;

            case ShelfKind.File:
                Clipboard.SetFileDropList(new StringCollection { entry.Text });
                break;
            default:
                throw new InvalidOperationException("No clipboard payload.");
        }
    }

    // ================= 静默自动收起 =================
    //
    // 打开后 10 秒不碰（指针不在岛体/工具栏上、没滚轮、没点击、没拖拽）就收卡片，
    // 恢复到岛体正常形态。工具栏**不**跟着关 —— 用户要"下面那排模块一直可见"。

    private void StartShelfIdleTimer()
    {
        _shelfIdleTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(ShelfIdleCloseSeconds) };
        _shelfIdleTimer.Stop();
        _shelfIdleTimer.Tick -= OnShelfIdleTimeout;
        _shelfIdleTimer.Tick += OnShelfIdleTimeout;
        _shelfIdleTimer.Start();
    }

    private void StopShelfIdleTimer() => _shelfIdleTimer?.Stop();

    /// <summary>有任何交互就重置倒计时。</summary>
    private void RestartShelfIdle()
    {
        if (_shelfMode is null) return;
        StartShelfIdleTimer();
    }

    private void OnShelfIdleTimeout(object? sender, EventArgs e)
    {
        _shelfIdleTimer?.Stop();
        if (_isClosed) return;

        // 拖出文件是模态循环，收卡片会把行从指针底下拆掉 —— 拖着就接着等
        if (_draggingOut)
        {
            StartShelfIdleTimer();
            return;
        }

        // 指针还停在岛体或工具栏上就不算"静默"：接着等，不收
        if (PointerStillInside())
        {
            StartShelfIdleTimer();
            return;
        }

        CloseShelf();
    }

    internal static bool ExceedsShelfDragThreshold(Point origin, Point current)
    {
        var minX = Math.Max(6.0, SystemParameters.MinimumHorizontalDragDistance);
        var minY = Math.Max(6.0, SystemParameters.MinimumVerticalDragDistance);
        return Math.Abs(current.X - origin.X) >= minX || Math.Abs(current.Y - origin.Y) >= minY;
    }

    internal DataObject? BuildShelfDragDataObject(ShelfEntry entry)
    {
        if (_shelfStore is null) return null;

        var files = _shelfStore.GetDragFiles(entry);
        if (files is { Length: > 0 })
        {
            var data = new DataObject();
            data.SetData(DataFormats.FileDrop, files);
            if (entry.Kind == ShelfKind.File && !string.IsNullOrEmpty(entry.Text))
                data.SetData(DataFormats.UnicodeText, entry.Text);
            return data;
        }

        var text = _shelfStore.GetDragText(entry);
        if (!string.IsNullOrEmpty(text))
        {
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, text);
            data.SetData(DataFormats.Text, text);
            return data;
        }

        return null;
    }

    private bool TryDispatchShelfRowDrag(DependencyObject? dragSource, Point currentPos)
    {
        if (_dragOrigin is not { } origin || _dragEntry is not { } entry) return false;
        if (!ExceedsShelfDragThreshold(origin, currentPos)) return false;

        var data = BuildShelfDragDataObject(entry);
        if (data is null) return false;

        _dragDispatchedForPress = true;
        _dragOrigin = null;
        _dragEntry = null;

        try
        {
            // 拖出期间保持岛体与中转卡打开，且拖过自己身上不能算"拖入"
            RestartShelfIdle();
            _collapseTimer.Stop();
            _dotLeaveTimer.Stop();
            _toolbarCloseTimer?.Stop();
            _draggingOut = true;

            if (ShelfDragOutOverrideForTest is { } dragOverride)
                return dragOverride(entry, data);

            if (dragSource is not null)
                DragDrop.DoDragDrop(dragSource, data, DragDropEffects.Copy);
            return true;
        }
        catch
        {
            // 源文件被删 / 路径失效，拖不动就算了
            return false;
        }
        finally
        {
            _draggingOut = false;
            RestartShelfIdle();
        }
    }

    internal (bool Dragged, bool Copied) SimulateShelfRowDragOrClickForTest(
        ShelfEntry entry,
        Point downPos,
        Point movePos,
        bool release = true)
    {
        BeginShelfRowPress(entry, downPos);
        var dragged = TryDispatchShelfRowDrag(dragSource: null, movePos);
        var copied = release && CompleteShelfRowRelease(entry);
        return (dragged, copied);
    }

    /// <summary>按住剪贴板（文字 / 图片 / 文件）或文件暂存行往外拖 —— 直接落到聊天框、桌面或资源管理器，零点击冲突。</summary>
    private void OnShelfRowMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        _ = TryDispatchShelfRowDrag(sender as DependencyObject, e.GetPosition(this));
    }

    private void OnShelfDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;

        if (!_shelfDropEnabled || _shelfStore is null || _draggingOut || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Copy;

        // 列表没开（或开的是剪贴板）时，文件一拖上来就切到 Files 页，落点一目了然
        if (_shelfMode != ShelfMode.Files) OpenShelf(ShelfMode.Files);
        else RestartShelfIdle();
    }

    private void OnShelfDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_shelfDropEnabled || _shelfStore is null || _draggingOut || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            // 中转站已关闭：拒收，不打开 Files 页，也不保存任何路径
            e.Effects = DragDropEffects.None;
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            if (_shelfMode != ShelfMode.Files) OpenShelf(ShelfMode.Files);
            _shelfStore?.AddFiles(paths);   // Changed → RebuildShelf
            RestartShelfIdle();
        }
    }

    // ================= 惯性滚动 =================
    //
    // 模型：v(t) = v0·e^(−kt)。对它**精确积分**而不是逐帧 pos += v·dt：
    //   Δpos = v·(1 − e^(−k·dt)) / k，   v ← v·e^(−k·dt)
    // 这样无论 60Hz、144Hz 还是分频掉帧，总滑行距离都严格等于 v0/k，可以提前算出落点。
    //
    // 落点会越界时，直接把速度改成"恰好停在边上"的那个值（v = 剩余距离 × k）：
    // 于是到底是**减速滑进去、停住**，既不回弹，也不是撞墙急停。

    private void OnShelfWheel(object sender, MouseWheelEventArgs e)
    {
        if (_shelfMode is null) return;
        e.Handled = true;
        RestartShelfIdle();

        var max = MaxScroll();
        if (max <= 0) return;

        if (e.Delta % Mouse.MouseWheelDeltaForOneLine != 0)
        {
            // 触控板 / 无级滚轮：系统自己会发惯性尾巴，再叠一层惯性就"滑两次"。直接跟手
            StopScroll();
            _scrollPos = Math.Clamp(_scrollPos - (e.Delta * HighResWheelFactor), 0, max);
            ApplyScrollVisual(atRest: true);
            return;
        }

        // 反向滚动先抵消掉原来的速度，手感才"听话"
        var impulse = -e.Delta * WheelVelocityPerDelta;
        if (Math.Sign(impulse) != Math.Sign(_scrollVelocity)) _scrollVelocity = 0;

        _scrollVelocity = Math.Clamp(_scrollVelocity + impulse, -ScrollMaxVelocity, ScrollMaxVelocity);
        ProjectLanding();

        if (Math.Abs(_scrollVelocity) < 1) return;   // 已在边上还往外滚
        HookSmoothScroll();
    }

    /// <summary>行高固定，可滚距离直接由行数算 —— 不依赖可能还没刷新的 ActualHeight。</summary>
    private double MaxScroll()
        => Math.Max(0, (_shelfRowCount - ShelfMaxRows) * ShelfRowPitch);

    /// <summary>预测落点；会越界就把速度改成恰好停在边界上的值。</summary>
    private void ProjectLanding()
    {
        var max = MaxScroll();
        var landing = _scrollPos + (_scrollVelocity / ScrollDecay);

        if (landing > max) _scrollVelocity = (max - _scrollPos) * ScrollDecay;
        else if (landing < 0) _scrollVelocity = -_scrollPos * ScrollDecay;
    }

    /// <summary>惯性滚动是否还在进行 —— 渲染循环据此决定要不要继续出帧。</summary>
    private bool IsScrolling => _scrollHooked;

    private void HookSmoothScroll()
    {
        if (_scrollHooked) return;

        _scrollHooked = true;
        _scrollClock.Restart();

        // 不自己挂 CompositionTarget.Rendering：滚动和形变、频谱共用同一条渲染循环，
        // 少一套开关就少一处"忘了摘回调、空闲还在烧 CPU"的可能
        HookRender();
    }

    private void StopScroll()
    {
        _scrollVelocity = 0;
        if (!_scrollHooked) return;

        _scrollHooked = false;
        _scrollClock.Stop();
        ApplyScrollVisual(atRest: true);
    }

    /// <summary>每帧推进一次惯性滚动。由主渲染循环调用（见 OnRendering）。</summary>
    private void StepShelfScroll(double dt)
    {
        if (!_scrollHooked || dt <= 0) return;

        var decay = Math.Exp(-ScrollDecay * dt);
        _scrollPos += _scrollVelocity * (1 - decay) / ScrollDecay;
        _scrollVelocity *= decay;

        var max = MaxScroll();
        _scrollPos = Math.Clamp(_scrollPos, 0, max);

        // 速度低于 4 px/s（剩余滑行 < 0.7px）就收工，空闲 CPU 归零
        if (Math.Abs(_scrollVelocity) < 4)
        {
            _scrollPos = Math.Round(_scrollPos + (_scrollVelocity / ScrollDecay));
            _scrollPos = Math.Clamp(_scrollPos, 0, max);
            StopScroll();

            // 内容在静止的指针底下移动过，WPF 不会自己更新悬停状态
            Mouse.Synchronize();
            return;
        }

        ApplyScrollVisual(atRest: false);
    }

    /// <summary>把位置铺到变换上；静止时对齐到物理像素，文字不发虚。</summary>
    private void ApplyScrollVisual(bool atRest)
    {
        var y = _scrollPos;

        if (atRest)
        {
            var scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
            y = Math.Round(y * scale) / scale;
        }

        ShelfScrollShift.Y = -y;
        UpdateShelfEdgeFade();
    }

    /// <summary>
    /// 可滚动时，上下边缘各一条渐隐带：顶部在滚动后才出现，底部在到底后消失。
    /// 告诉人"下面还有"，又不用滚动条（滚动条会破坏圆角版面）。
    /// </summary>
    private void UpdateShelfEdgeFade()
    {
        var max = MaxScroll();
        if (max <= 0)
        {
            if (ShelfViewport.OpacityMask is not null) ShelfViewport.OpacityMask = null;
            return;
        }

        if (_shelfMask is null)
        {
            _shelfMask = new LinearGradientBrush
            {
                // 绝对坐标：Canvas 的"包围盒"是滚出去的整列行，按相对坐标算渐隐带会跟着内容跑
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(0, 0),
            };
            for (var i = 0; i < 4; i++) _shelfMask.GradientStops.Add(new GradientStop(Colors.Black, 0));
        }

        var height = Math.Max(1, ShelfViewport.Height);
        var band = ShelfEdgeFade / height;
        var top = Math.Clamp(_scrollPos / ShelfEdgeFade, 0, 1);            // 0 = 顶部不渐隐
        var bottom = Math.Clamp((max - _scrollPos) / ShelfEdgeFade, 0, 1); // 0 = 底部不渐隐

        _shelfMask.EndPoint = new Point(0, height);
        var stops = _shelfMask.GradientStops;
        stops[0].Color = Color.FromArgb((byte)(255 * (1 - top)), 0, 0, 0);
        stops[0].Offset = 0;
        stops[1].Color = Colors.Black;
        stops[1].Offset = band;
        stops[2].Color = Colors.Black;
        stops[2].Offset = 1 - band;
        stops[3].Color = Color.FromArgb((byte)(255 * (1 - bottom)), 0, 0, 0);
        stops[3].Offset = 1;

        if (!ReferenceEquals(ShelfViewport.OpacityMask, _shelfMask)) ShelfViewport.OpacityMask = _shelfMask;
    }

    // ================= 工具栏 =================

    /// <summary>不等退场动画，工具栏当场消失。窗口高度随后由 UpdateWindowHeight 统一决定。</summary>
    private void HideToolbarNow()
    {
        Toolbar.BeginAnimation(OpacityProperty, null);
        ToolbarScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ToolbarScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        Toolbar.Opacity = 0;
        Toolbar.Visibility = Visibility.Collapsed;
        Toolbar.IsHitTestVisible = false;
        UpdateWindowHeight();
    }

    private static Brush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>捕获窗口及其线程、进程，防止窗口被销毁后同一 HWND 已被别的进程复用。</summary>
internal readonly record struct ShelfPasteTarget(nint Window, uint Thread, uint Process)
{
    internal bool TryPrepare(nint self, Func<nint> foreground, Func<nint, ShelfPasteTarget> resolve,
        Func<nint, bool> restore)
    {
        if (self == 0 || Window == 0 || Window == self || resolve(Window) != this) return false;
        var current = foreground();
        if (current == Window) return true;
        // 仅当岛体自己拿到前台时允许还原一次，之后的焦点切换都视为取消。
        return current == self && restore(Window) && foreground() == Window;
    }

    internal bool TrySend(uint expectedSequence, Func<nint> foreground, Func<nint, ShelfPasteTarget> resolve,
        Func<uint> sequence, Action send)
    {
        if (Window == 0 || expectedSequence == 0 || resolve(Window) != this
            || sequence() != expectedSequence || foreground() != Window) return false;
        send();
        return true;
    }
}
