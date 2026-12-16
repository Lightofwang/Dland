using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using Microsoft.Win32;
using IslandX.Core;
using IslandX.Interop;
using WinForms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;

namespace IslandX.Tray;

/// <summary>
/// 托盘驻留入口。
///
/// 左键单击直接切换岛体展开态；右键弹出自定义 WPF 菜单
/// （<see cref="TrayMenuWindow"/>），复用同一窗口实例与 HWND，不再挂载旧版 WinForms <c>ContextMenuStrip</c>。
/// </summary>
public sealed class TrayIconHost : IDisposable
{
    /// <summary>
    /// 防止"右键再次点击托盘图标以关闭菜单"时因 MouseDown 先触发 Deactivated 隐藏、
    /// 随后 MouseUp 立即把菜单重新弹开的防抖窗口（毫秒）。
    /// </summary>
    private const long ReopenBounceGuardMs = 180;
    private static readonly TimeSpan PopupIdleReleaseDelay = TimeSpan.FromMinutes(10);

    private readonly SettingsBridge _bridge;
    private WinForms.NotifyIcon? _notifyIcon;
    private Icon? _trayIcon;
    private TrayMenuWindow? _popup;
    private ContextMenu? _fallbackMenu;
    private System.Windows.Threading.DispatcherTimer? _popupReleaseTimer;
    private bool _releasingStalePopup;

    private int _iconSizePx;
    private long _lastDeactivatedCloseTick;
    private bool _disposed;

    public TrayIconHost(SettingsBridge bridge)
    {
        _bridge = bridge;

        try
        {
            _iconSizePx = GetTraySmallIconSize();
            _trayIcon = CreateIcon(_iconSizePx);
            _notifyIcon = new WinForms.NotifyIcon
            {
                Icon = _trayIcon,
                Text = Loc.Tray.NotifyIconText,
                Visible = true,
            };

            Loc.Changed += OnLanguageChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

            // 左键单击直接切换展开态（异步脱离 WinForms NotifyIcon 回调帧，避免消息嵌套重入）
            _notifyIcon.MouseClick += (_, e) =>
            {
                if (_disposed || e.Button != WinForms.MouseButtons.Left) return;
                PostOnUiThread(() => _bridge.ToggleExpanded());
            };

            // 右键抬起弹出/收起自定义 WPF 弹层菜单（异步脱离 WinForms 回调，避免 Window.Show 重入）
            _notifyIcon.MouseUp += (_, e) =>
            {
                if (_disposed || e.Button != WinForms.MouseButtons.Right) return;
                var cursor = WinForms.Cursor.Position;
                PostOnUiThread(() => ToggleMenuAt(cursor));
            };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void RefreshMenuState()
    {
        if (_disposed) return;
        InvokeOnUiThread(() =>
        {
            if (_disposed) return;
            if (_notifyIcon is not null)
                _notifyIcon.Text = Loc.Tray.NotifyIconText;
            _popup?.RefreshState();
        });
    }

    private void OnLanguageChanged(UiLanguage _) => RefreshMenuState();

    private void ToggleMenuAt(Point cursorScreenPx)
    {
        if (_disposed) return;

        if (_fallbackMenu is { IsOpen: true })
        {
            _fallbackMenu.IsOpen = false;
            return;
        }

        // 菜单正在执行 Show 流程时忽略重复右键，防止 WPF CreateSourceWindow 重入
        if (_popup is { IsShowing: true })
            return;

        // 菜单当前正开着：本次右键视为收起（仅隐藏，保留 HWND 复用）
        if (_popup is { IsVisible: true })
        {
            HidePopup();
            return;
        }

        // 刚在极短时间内因失焦（右键按下落在托盘图标上）收起过：吞掉本次抬起，避免瞬间重弹
        if (ShouldSuppressReopen(_lastDeactivatedCloseTick, Environment.TickCount64, ReopenBounceGuardMs))
        {
            _lastDeactivatedCloseTick = 0;
            return;
        }

        _popupReleaseTimer?.Stop();

        if (_popup is { CanReuse: false } broken)
        {
            DiscardPopup(broken);
        }

        void Show()
        {
            if (!_disposed) (_popup ??= CreatePopup()).ShowAtCursor(cursorScreenPx);
        }

        void Discard()
        {
            if (_popup is { } popup) DiscardPopup(popup);
        }

        if (!TryShowPopup(Show, Discard) && !_disposed)
        {
            ShowFallbackMenu();
        }
    }

    // 创建窗口和 Show 都可能失败。仅旧窗口状态损坏时重建一次，缺失的组件不会因重试而恢复。
    internal static bool TryShowPopup(Action show, Action discard)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                show();
                return true;
            }
            catch (Exception ex) when (IsRecoverablePopupShowException(ex))
            {
                discard();
                Diag.Log($"[tray] Menu unavailable: {ex.GetType().Name} / {ex.GetBaseException().GetType().Name}");
                if (attempt != 0 || IsPopupLoadFailure(ex)) return false;
            }
        }
    }

    // 不解析应用 XAML，确保菜单资源无法加载时仍能控制和正常退出驻留实例。
    private void ShowFallbackMenu()
    {
        try
        {
            _fallbackMenu = CreateFallbackMenu(_bridge);
            _fallbackMenu.IsOpen = true;
        }
        catch (Exception ex) when (IsRecoverablePopupShowException(ex))
        {
            Diag.Log($"[tray] Fallback unavailable: {ex.GetBaseException().GetType().Name}");
        }
    }

    internal static ContextMenu CreateFallbackMenu(SettingsBridge bridge)
    {
        var menu = new ContextMenu();
        var toggle = new MenuItem { Header = Loc.Tray.ToggleExpand };
        var exit = new MenuItem { Header = Loc.Tray.QuitShima };
        toggle.Click += (_, _) => PostOnUiThread(bridge.ToggleExpanded);
        exit.Click += (_, _) => PostOnUiThread(bridge.Exit);
        menu.Items.Add(toggle);
        menu.Items.Add(exit);
        return menu;
    }

    private void DiscardPopup(TrayMenuWindow popup)
    {
        if (ReferenceEquals(_popup, popup))
            _popup = null;

        _releasingStalePopup = true;
        try { popup.ForceDisposeClose(); }
        catch { }
        finally { _releasingStalePopup = false; }
    }

    internal static bool IsRecoverablePopupShowException(Exception ex) =>
        !App.IsFatalException(ex) && (ex is ArgumentException or InvalidOperationException || IsPopupLoadFailure(ex));

    private static bool IsPopupLoadFailure(Exception ex) =>
        ex is System.Windows.Markup.XamlParseException ||
        ex.GetBaseException() is FileNotFoundException or FileLoadException;

    private TrayMenuWindow CreatePopup()
    {
        var popup = new TrayMenuWindow(_bridge);

        popup.MenuHidden += (_, _) =>
        {
            if (popup.ClosedByDeactivate)
                _lastDeactivatedCloseTick = Environment.TickCount64;
            SchedulePopupIdleRelease();
        };

        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_popup, popup))
                _popup = null;

            if (!_releasingStalePopup && popup.ClosedByDeactivate)
                _lastDeactivatedCloseTick = Environment.TickCount64;
        };

        return popup;
    }

    private void SchedulePopupIdleRelease()
    {
        if (_disposed) return;
        _popupReleaseTimer ??= CreatePopupReleaseTimer();
        _popupReleaseTimer.Stop();
        _popupReleaseTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer CreatePopupReleaseTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = PopupIdleReleaseDelay,
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_disposed) return;
            if (_popup is { IsVisible: false } stale)
            {
                _popup = null;
                _releasingStalePopup = true;
                try { stale.ForceDisposeClose(); }
                catch { }
                finally { _releasingStalePopup = false; }
            }
        };
        return timer;
    }

    internal static bool ShouldSuppressReopen(long lastDeactivatedTick, long nowTick, long guardMs = ReopenBounceGuardMs)
    {
        if (lastDeactivatedTick <= 0) return false;
        var elapsed = nowTick - lastDeactivatedTick;
        return elapsed >= 0 && elapsed <= guardMs;
    }

    private void HidePopup()
    {
        _popup?.HideMenu(fromDeactivate: false);
    }

    private static void PostOnUiThread(Action action)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        _ = dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, action);
    }

    private static void InvokeOnUiThread(Action action)
    {
        var dispatcher = WpfApplication.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        if (dispatcher.CheckAccess())
            action();
        else
            _ = dispatcher.BeginInvoke(action);
    }

    // ===== 图标 =====

    private const int SM_CXSMICON = 49;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;
    private const int MDT_EFFECTIVE_DPI = 0;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(System.Drawing.Point pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>
    /// 托盘所在（主）显示器当前 DPI 下的系统小图标尺寸（100% 为 16px，150% 为 24px …），
    /// 按实际像素绘制，避免 32px 位图被系统缩放后发糊。
    /// </summary>
    private static int GetTraySmallIconSize()
    {
        uint dpi = 0;
        try
        {
            // 主显示器有效 DPI 会随缩放设置实时变化；GetDpiForSystem 在进程生命周期内固定，仅作兜底
            var monitor = MonitorFromPoint(new System.Drawing.Point(0, 0), MONITOR_DEFAULTTOPRIMARY);
            if (monitor == IntPtr.Zero || GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out dpi, out _) != 0)
                dpi = 0;
        }
        catch
        {
            dpi = 0;
        }

        try
        {
            if (dpi == 0) dpi = GetDpiForSystem();
            if (dpi == 0) dpi = 96;
            var size = GetSystemMetricsForDpi(SM_CXSMICON, dpi);
            if (size > 0) return Math.Clamp(size, 16, 256);
            return Math.Clamp((int)Math.Round(16.0 * dpi / 96.0), 16, 256);
        }
        catch
        {
            return 16;
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        // SystemEvents 可能在其专用线程上回调，统一回到 UI 线程重建图标
        InvokeOnUiThread(RegenerateIconIfNeeded);
    }

    private void RegenerateIconIfNeeded()
    {
        if (_disposed || _notifyIcon is null) return;

        var size = GetTraySmallIconSize();
        if (size == _iconSizePx) return;

        var oldIcon = _trayIcon;

        _trayIcon = CreateIcon(size);
        _iconSizePx = size;
        _notifyIcon.Icon = _trayIcon;

        oldIcon?.Dispose();
    }

    // The embedded ICO contains a native frame for each common tray DPI.
    private static Icon CreateIcon(int sizePx)
    {
        using var stream = typeof(TrayIconHost).Assembly.GetManifestResourceStream("Shima.AppIcon")
            ?? throw new InvalidOperationException("Shima icon resource missing.");
        using var icon = new Icon(stream, sizePx, sizePx);
        return (Icon)icon.Clone();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loc.Changed -= OnLanguageChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        if (_fallbackMenu is { } fallback)
        {
            _fallbackMenu = null;
            InvokeOnUiThread(() => fallback.IsOpen = false);
        }

        var releaseTimer = _popupReleaseTimer;
        _popupReleaseTimer = null;
        if (releaseTimer is not null)
        {
            InvokeOnUiThread(() => releaseTimer.Stop());
        }

        var popup = _popup;
        _popup = null;
        if (popup is not null)
        {
            InvokeOnUiThread(() => popup.ForceDisposeClose());
        }

        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _trayIcon?.Dispose();
        _trayIcon = null;

    }
}
