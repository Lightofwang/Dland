using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Shima.Core;
using Shima.Rendering;

namespace Shima;

/// <summary>
/// 首次启动三幕欢迎动画（<see cref="ShimaWelcomeView"/>）与仅开机自启时触发的时段轻问候。
/// </summary>
public partial class IslandWindow
{
    private const double BootGreetingDurationSeconds = 3.6;

    private readonly SpringValue _welcomeOpacity = new(0, 260, 32.25);
    private readonly SpringValue _bootGreetingOpacity = new(0, 260, 32.25);

    private bool _welcomeActive;
    private Action? _welcomeOnDone;

    private bool _bootGreetingActive;
    private double _bootGreetingWidth = 200.0;
    private Color _bootGreetingAccent = Color.FromRgb(0xFF, 0xD6, 0x0A);
    private DispatcherTimer? _bootGreetingTimer;

    internal bool IsWelcomeActiveForTest => _welcomeActive;
    internal bool IsBootGreetingActiveForTest => _bootGreetingActive;
    internal string BootGreetingTextForTest => BootGreetingText.Text;
    internal string BootGreetingGlyphForTest => BootGreetingGlyph.Text;

    /// <summary>
    /// 按本地小时段构建开机自启专属轻问候文案、图标与点缀色。
    /// 05..11 早晨，12..17 下午，18..21 傍晚，22..04 深夜。
    /// </summary>
    internal static (string Glyph, string Text, Color Accent) BuildBootGreeting(DateTime localNow)
    {
        return localNow.Hour switch
        {
            >= 5 and <= 11 => ("\uE706", Loc.Island.BootGreetingMorning, Color.FromRgb(0xFF, 0xD6, 0x0A)),
            >= 12 and <= 17 => ("\uE706", Loc.Island.BootGreetingAfternoon, Color.FromRgb(0xFF, 0x9F, 0x0A)),
            >= 18 and <= 21 => ("\uE708", Loc.Island.BootGreetingEvening, Color.FromRgb(0x8E, 0x9B, 0xFF)),
            _ => ("\uE708", Loc.Island.BootGreetingNight, Color.FromRgb(0xA7, 0x8B, 0xFA)),
        };
    }

    /// <summary>
    /// 播放首次启动欢迎动画：岛体从顶部细条平滑舒展为 284 × 64 胶囊，
    /// 依次呈现「你好」→ 手写草书「hello」→「Shima」与版权信息，
    /// 结束后平滑回弹至常规时钟胶囊并彻底摘除渲染循环（0% 空闲 CPU）。
    /// </summary>
    public void PlayFirstLaunchWelcome(Action? onDone = null)
    {
        if (_isClosed) return;

        DismissBootGreeting(applyState: false);
        ClearCompetingOverlaysFor(OverlayTarget.StandardActivity);
        if (_toolbarOpen) SetToolbarOpen(false);
        if (_snapshotActive) EndContentTransition();

        _expanded = false;
        _collapseTimer.Stop();
        _dotLeaveTimer.Stop();

        _welcomeActive = true;
        _welcomeOnDone = onDone;

        WelcomeView.IsLightSurface = _lightSurface.Current > 0.5;
        WelcomeView.Visibility = Visibility.Visible;
        WelcomeView.Opacity = 1.0;

        if (MotionPreferences.IsReducedMotion)
        {
            // 减少动画模式：跳过顶部细条到胶囊的弹性舒展，直接以终态尺寸与全不透明呈现
            _width.SnapTo(ShimaWelcomeView.TargetPillWidth);
            _height.SnapTo(ShimaWelcomeView.TargetPillHeight);
            _radius.SnapTo(ShimaWelcomeView.TargetPillHeight / 2.0);
            _compactOpacity.SnapTo(0);
            _expandedOpacity.SnapTo(0);
            _bootGreetingOpacity.SnapTo(0);
            _welcomeOpacity.SnapTo(1);

            ApplyState(animate: false);
            ApplyVisuals();
        }
        else
        {
            // 起点收束为顶部细条（Compact Dot），随后在 Bloom 期（0.00–0.65s）流畅展开至 284 × 64
            _width.SnapTo(DotWidth);
            _height.SnapTo(DotHeight);
            _radius.SnapTo(DotRadius);
            _compactOpacity.SnapTo(0);
            _expandedOpacity.SnapTo(0);
            _bootGreetingOpacity.SnapTo(0);
            _welcomeOpacity.SnapTo(1);

            ApplyVisuals();
            ApplyState(animate: true);
        }

        WelcomeView.Start(OnFirstLaunchWelcomeCompleted);
    }

    private void OnFirstLaunchWelcomeCompleted()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!_isClosed)
                _ = Dispatcher.BeginInvoke(OnFirstLaunchWelcomeCompleted);
            return;
        }

        var callback = _welcomeOnDone;
        _welcomeOnDone = null;

        if (!_welcomeActive)
        {
            callback?.Invoke();
            return;
        }

        _welcomeActive = false;
        WelcomeView.Stop();
        WelcomeView.Visibility = Visibility.Collapsed;

        if (!_isClosed)
            ApplyMotionAwareState();

        callback?.Invoke();
    }

    private void ApplyMotionAwareState()
    {
        if (MotionPreferences.IsReducedMotion)
        {
            ApplyState(animate: false);
            ApplyVisuals();
        }
        else
        {
            ApplyState(animate: true);
        }
    }

    private void StopFirstLaunchWelcome()
    {
        _welcomeActive = false;
        _welcomeOnDone = null;
        WelcomeView.Stop();
        WelcomeView.Visibility = Visibility.Collapsed;
        _welcomeOpacity.SnapTo(0);
    }

    /// <summary>
    /// 仅在开机自启（--autostart）且已完成首次欢迎时展示 ~3.6 秒时段问候胶囊，随后平滑淡回常规时钟。
    /// </summary>
    public void PlayBootGreeting(DateTime localNow)
    {
        if (_isClosed || _welcomeActive) return;

        ClearCompetingOverlaysFor(OverlayTarget.StandardActivity);
        if (_snapshotActive) EndContentTransition();

        _expanded = false;
        _collapseTimer.Stop();
        _dotLeaveTimer.Stop();

        var (glyph, text, accent) = BuildBootGreeting(localNow);
        _bootGreetingActive = true;
        _bootGreetingAccent = accent;

        BootGreetingGlyph.Text = glyph;
        BootGreetingText.Text = text;

        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!double.IsFinite(ppd) || ppd <= 0.0) ppd = 1.0;
        var textW = MeasureText(text, 14.5, FontWeights.Medium, ppd);
        _bootGreetingWidth = Math.Clamp(Math.Ceiling(20.0 + 26.0 + 9.0 + textW + 22.0), 176.0, 320.0);

        ApplyBootGreetingTheme();
        BootGreetingContent.Visibility = Visibility.Visible;

        _bootGreetingTimer ??= CreateBootGreetingTimer();
        _bootGreetingTimer.Stop();
        _bootGreetingTimer.Start();

        ApplyMotionAwareState();
    }

    private DispatcherTimer CreateBootGreetingTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(BootGreetingDurationSeconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_isClosed)
                DismissBootGreeting(applyState: true);
        };
        return timer;
    }

    private void DismissBootGreeting(bool applyState)
    {
        _bootGreetingTimer?.Stop();
        if (!_bootGreetingActive) return;

        _bootGreetingActive = false;
        if (applyState && !_isClosed)
            ApplyMotionAwareState();
    }

    private void MaybeCollapseBootGreetingContent()
    {
        if (_bootGreetingActive) return;
        if (!_bootGreetingOpacity.IsAtRest || _bootGreetingOpacity.Current > 0.004) return;

        if (BootGreetingContent.Visibility == Visibility.Visible)
            BootGreetingContent.Visibility = Visibility.Collapsed;
    }

    private void ApplyBootGreetingTheme()
    {
        var isLight = _lightSurface.Current > 0.5;
        var themedAccent = isLight ? AdjustAccentForLightSurface(_bootGreetingAccent) : _bootGreetingAccent;
        BootGreetingGlyph.Foreground = CreateFrozenBrush(0xFF, themedAccent.R, themedAccent.G, themedAccent.B);
        BootGreetingIconBadge.Background = CreateFrozenBrush(
            isLight ? (byte)0x20 : (byte)0x24,
            themedAccent.R,
            themedAccent.G,
            themedAccent.B);
        BootGreetingText.Foreground = ThemeCompactPrimaryBrush;
    }

    private void DisposeWelcomeAndBootGreetingTimers()
    {
        _bootGreetingTimer?.Stop();
        _bootGreetingActive = false;
        StopFirstLaunchWelcome();
    }

    internal void DismissBootGreetingForTest() => DismissBootGreeting(applyState: true);

    /// <summary>STA 截图与自检辅助：瞬切到欢迎动画的指定时刻与深/浅岛面。</summary>
    internal void SnapWelcomeForTest(double elapsedSeconds, bool lightSurface)
    {
        if (_isClosed) return;

        DismissBootGreeting(applyState: false);
        ClearCompetingOverlaysFor(OverlayTarget.StandardActivity);
        if (_toolbarOpen) SetToolbarOpenInstantForTest(false);
        if (_snapshotActive) EndContentTransition();

        SetLightSurfaceForTest(lightSurface, immediate: true);

        _expanded = false;
        _welcomeActive = true;
        WelcomeView.Stop();
        WelcomeView.IsLightSurface = lightSurface;
        WelcomeView.Visibility = Visibility.Visible;
        WelcomeView.Opacity = 1.0;

        ApplyState(animate: false);
        WelcomeView.StepToTimeForTest(elapsedSeconds);
        ApplyVisuals();
    }

    /// <summary>STA 截图与自检辅助：瞬切到开机时段问候胶囊（停用自动退场计时器以防截图竞态）。</summary>
    internal void SnapBootGreetingForTest(DateTime localNow, bool lightSurface)
    {
        if (_isClosed) return;

        StopFirstLaunchWelcome();
        SetLightSurfaceForTest(lightSurface, immediate: true);
        PlayBootGreeting(localNow);
        _bootGreetingTimer?.Stop();
        ApplyState(animate: false);
        ApplyVisuals();
    }
}
