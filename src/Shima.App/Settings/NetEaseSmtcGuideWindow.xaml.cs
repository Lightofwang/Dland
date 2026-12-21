using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Shima.Core;
using Shima.Rendering;

namespace Shima.Settings;

/// <summary>
/// 网易云音乐开启系统媒体服务（SMTC）的 3 步交互引导弹窗。
/// 按需解码 3 张已脱敏内嵌截图并叠加 <see cref="GuideArrowOverlay"/> 实时矢量特效箭头；
/// 窗口关闭时立刻释放图像引用并卸载高刷回调，常态零常驻内存与 0% CPU。
/// </summary>
public partial class NetEaseSmtcGuideWindow : Window
{
    private const int TotalSteps = 3;
    private const double WindowCornerRadius = 18.0;

    private static readonly string[] StepResourceNames =
    [
        "Shima.Guides.NetEaseSmtc.Step1",
        "Shima.Guides.NetEaseSmtc.Step2",
        "Shima.Guides.NetEaseSmtc.Step3",
    ];

    private static readonly SolidColorBrush DotActiveBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x13)));
    private static readonly SolidColorBrush DotVisitedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xD9, 0x8A, 0x42)));
    private static readonly SolidColorBrush DotIdleBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xC9, 0xC4, 0xB6)));
    private static readonly SolidColorBrush PrimaryInkBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x13)));
    private static readonly SolidColorBrush ConfirmGreenBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x21, 0x6E, 0x43)));
    private static readonly SolidColorBrush ConfirmGreenBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x1B, 0x5B, 0x37)));

    private readonly BitmapSource?[] _stepImages = new BitmapSource?[TotalSteps];
    private int _stepIndex;
    private bool _showLoupe = true;
    private bool _isClosed;

    /// <summary>用户是否完整走完第 3 步并点击了「我已开启，完成」。</summary>
    public bool Confirmed { get; private set; }

    internal int CurrentStepIndexForTest => _stepIndex;
    internal bool ShowLoupeForTest => _showLoupe;
    internal GuideArrowOverlay ArrowOverlayForTest => ArrowOverlay;

    public NetEaseSmtcGuideWindow()
    {
        InitializeComponent();
        FitToWorkArea();

        LoadStepImages();
        WireEvents();
        ApplyStep(0, animateSlide: false, slideDirection: 0);

        Loc.Changed += OnLanguageChanged;
        SizeChanged += (_, _) =>
        {
            UpdateWindowShape();
            UpdateStageAspectSize();
        };
        Loaded += (_, _) =>
        {
            UpdateWindowShape();
            UpdateStageAspectSize();
        };
    }

    /// <summary>验证 3 张内嵌脱敏指南截图均可正常解码且比例与 2000×1333 一致（供自检用）。</summary>
    internal static (int LoadedCount, int Width, int Height) VerifyEmbeddedGuideAssets()
    {
        var count = 0;
        var w = 0;
        var h = 0;
        foreach (var name in StepResourceNames)
        {
            var bmp = LoadEmbeddedBitmap(name);
            if (bmp is not null && bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
            {
                count++;
                w = bmp.PixelWidth;
                h = bmp.PixelHeight;
            }
        }
        return (count, w, h);
    }

    internal void JumpToStepForTest(int stepIndex, double? frozenFxSeconds = null)
    {
        ApplyStep(stepIndex, animateSlide: false, slideDirection: 0);
        ArrowOverlay.SetAnimationTimeForTest(frozenFxSeconds);
    }

    private void FitToWorkArea()
    {
        var work = SystemParameters.WorkArea;
        var maxW = Math.Max(680, work.Width - 48);
        var maxH = Math.Max(580, work.Height - 48);
        Width = Math.Min(856, maxW);
        Height = Math.Min(756, maxH);
    }

    private void UpdateStageAspectSize()
    {
        if (ScreenshotBorder.Parent is not Grid host) return;
        var availW = Math.Max(200, host.ActualWidth - 2);
        var availH = Math.Max(140, host.ActualHeight - 2);
        const double aspect = GuideArrowOverlay.DesignWidth / GuideArrowOverlay.DesignHeight;

        double targetW, targetH;
        if (availW / availH > aspect)
        {
            targetH = availH;
            targetW = targetH * aspect;
        }
        else
        {
            targetW = availW;
            targetH = targetW / aspect;
        }

        StageCanvasHost.Width = Math.Floor(targetW);
        StageCanvasHost.Height = Math.Floor(targetH);
    }

    private void UpdateWindowShape()
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        var shape = Squircle.Build(new Rect(0, 0, w, h), WindowCornerRadius);
        RootGrid.Clip = shape;
        WindowBorderStroke.Data = Squircle.Build(new Rect(0.5, 0.5, w - 1, h - 1), WindowCornerRadius - 0.5);
    }

    private void LoadStepImages()
    {
        for (var i = 0; i < StepResourceNames.Length; i++)
        {
            _stepImages[i] = LoadEmbeddedBitmap(StepResourceNames[i]);
        }
    }

    private static BitmapSource? LoadEmbeddedBitmap(string resourceName)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream(resourceName);
            if (stream is null) return null;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void WireEvents()
    {
        HeaderDragBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.OriginalSource is not Button)
            {
                try { DragMove(); } catch { }
            }
        };

        CloseGuideButton.Click += (_, _) => Close();

        LoupeToggleButton.Click += (_, _) =>
        {
            _showLoupe = !_showLoupe;
            ArrowOverlay.SetShowLoupe(_showLoupe);
            RefreshLoupeButtonLabel();
        };

        DotBtn0.Click += (_, _) => NavigateTo(0);
        DotBtn1.Click += (_, _) => NavigateTo(1);
        DotBtn2.Click += (_, _) => NavigateTo(2);

        PrevStepButton.Click += (_, _) => NavigateTo(_stepIndex - 1);
        NextStepButton.Click += (_, _) =>
        {
            if (_stepIndex < TotalSteps - 1)
            {
                NavigateTo(_stepIndex + 1);
            }
            else
            {
                Confirmed = true;
                Close();
            }
        };

        PreviewKeyDown += OnGuidePreviewKeyDown;
    }

    private void OnGuidePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Right)
        {
            e.Handled = true;
            if (_stepIndex < TotalSteps - 1) NavigateTo(_stepIndex + 1);
        }
        else if (e.Key == Key.Left)
        {
            e.Handled = true;
            if (_stepIndex > 0) NavigateTo(_stepIndex - 1);
        }
        else if (e.Key == Key.Enter && Keyboard.FocusedElement is not Button)
        {
            e.Handled = true;
            if (_stepIndex < TotalSteps - 1)
            {
                NavigateTo(_stepIndex + 1);
            }
            else
            {
                Confirmed = true;
                Close();
            }
        }
    }

    private void NavigateTo(int targetStep)
    {
        var clamped = Math.Clamp(targetStep, 0, TotalSteps - 1);
        if (clamped == _stepIndex) return;
        var dir = clamped > _stepIndex ? 1 : -1;
        ApplyStep(clamped, animateSlide: !MotionPreferences.IsReducedMotion, slideDirection: dir);
    }

    private void ApplyStep(int stepIndex, bool animateSlide, int slideDirection)
    {
        _stepIndex = Math.Clamp(stepIndex, 0, TotalSteps - 1);
        var stepNum = _stepIndex + 1;
        var img = _stepImages[_stepIndex];

        StepImage.Source = img;
        if (animateSlide)
        {
            PlaySlideTransition(slideDirection);
        }
        else
        {
            StepImage.BeginAnimation(OpacityProperty, null);
            StepImage.Opacity = 1.0;
            StepImageShift.BeginAnimation(TranslateTransform.XProperty, null);
            StepImageShift.X = 0.0;
        }

        ArrowOverlay.Configure(_stepIndex, img, Loc.Settings.NetEaseGuideCallout(stepNum), _showLoupe, restartAnimation: true);
        RefreshLocalizedText();
        RefreshStepperDots();
    }

    private void PlaySlideTransition(int direction)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        var shift = new DoubleAnimation(direction * 18.0, 0.0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease };
        StepImage.BeginAnimation(OpacityProperty, fade);
        StepImageShift.BeginAnimation(TranslateTransform.XProperty, shift);
    }

    private void OnLanguageChanged(UiLanguage _)
    {
        if (_isClosed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnLanguageChanged(_));
            return;
        }
        RefreshLocalizedText();
        ArrowOverlay.SetCalloutText(Loc.Settings.NetEaseGuideCallout(_stepIndex + 1));
    }

    private void RefreshLocalizedText()
    {
        var stepNum = _stepIndex + 1;
        Title = Loc.Settings.NetEaseGuideWindowTitle;
        StepNumText.Text = $"0{stepNum}";
        GuideEyebrowText.Text = Loc.Settings.NetEaseGuideEyebrow(stepNum);
        GuideTitleText.Text = Loc.Settings.NetEaseGuideStepTitle(stepNum);

        var (before, highlight, after) = Loc.Settings.NetEaseGuideStepDesc(stepNum);
        DescBeforeRun.Text = before;
        DescHighlightRun.Text = highlight;
        DescAfterRun.Text = after;

        GuideExtraTagText.Text = Loc.Settings.NetEaseGuideStepTag(stepNum);
        GuideExtraText.Text = Loc.Settings.NetEaseGuideStepExtra(stepNum);
        KeyboardHintText.Text = Loc.Settings.NetEaseGuideKeyboardHint;

        PrevStepButton.Content = $"← {Loc.Settings.NetEaseGuidePrevButton}";
        PrevStepButton.IsEnabled = _stepIndex > 0;

        var isLast = _stepIndex == TotalSteps - 1;
        NextStepButton.Content = isLast
            ? $"✓ {Loc.Settings.NetEaseGuideConfirmButton}"
            : $"{Loc.Settings.NetEaseGuideNextButton} →";
        NextStepButton.Background = isLast ? ConfirmGreenBrush : PrimaryInkBrush;
        NextStepButton.BorderBrush = isLast ? ConfirmGreenBorderBrush : PrimaryInkBrush;

        RefreshLoupeButtonLabel();

        AutomationProperties.SetName(PrevStepButton, Loc.Settings.NetEaseGuidePrevButton);
        AutomationProperties.SetName(NextStepButton, isLast ? Loc.Settings.NetEaseGuideConfirmButton : Loc.Settings.NetEaseGuideNextButton);
        AutomationProperties.SetName(CloseGuideButton, Loc.Pick("Close guide", "关闭引导"));
    }

    private void RefreshLoupeButtonLabel()
    {
        LoupeToggleButton.Content = _showLoupe
            ? Loc.Settings.NetEaseGuideLoupeOn
            : Loc.Settings.NetEaseGuideLoupeOff;
    }

    private void RefreshStepperDots()
    {
        Border[] visuals = [DotVisual0, DotVisual1, DotVisual2];
        for (var i = 0; i < visuals.Length; i++)
        {
            var isActive = i == _stepIndex;
            var isVisited = i < _stepIndex;
            visuals[i].Width = isActive ? 22.0 : 7.0;
            visuals[i].Background = isActive ? DotActiveBrush : (isVisited ? DotVisitedBrush : DotIdleBrush);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        Loc.Changed -= OnLanguageChanged;
        ArrowOverlay.StopAnimation();
        StepImage.Source = null;
        Array.Clear(_stepImages);
        base.OnClosed(e);
    }

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
