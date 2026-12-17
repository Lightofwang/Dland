using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Shima.Core;
using Shima.Interop;

namespace Shima.Rendering;

/// <summary>
/// Single-instance reusable transparent overlay window hosting <see cref="AgyContextPreviewCard"/>
/// alongside <c>AgyTasksPopover</c>. Keeps <c>IslandWindow</c> at its fixed 880 DIP DWM surface width,
/// steals zero keyboard focus (<c>WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW</c>), opens to the right of the
/// tasks popover with a matching diamond caret, and flips left automatically near screen right edge.
/// </summary>
internal sealed class AgyContextPreviewWindow : Window
{
    internal const double HorizontalGapDip = 9.0;
    internal const double EdgeMarginDip = 8.0;
    internal const double CaretSizeDip = 9.0;
    internal const double PadLeftRightDip = 10.0;
    internal const double PadTopDip = 8.0;
    internal const double PadBottomDip = 12.0;

    internal readonly record struct PreviewPlacement(
        double WindowLeftDip,
        double WindowTopDip,
        double CaretTopDip,
        bool CaretOnRightEdge);

    private readonly Grid _hostGrid;
    private readonly AgyContextPreviewCard _card;
    private readonly Border _caret;
    private readonly TranslateTransform _caretShift = new();
    private readonly TranslateTransform _popShift = new();
    private readonly ScaleTransform _popScale = new(1, 1);

    private bool _lightSurface;
    private bool _isDisposing;
    private bool _isHidingAnimation;
    private bool _caretOnRightEdge;
    private int _animationGeneration;

    internal AgyContextPreviewCard Card => _card;
    internal event Action? HiddenCompleted;

    public AgyContextPreviewWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);

        _card = new AgyContextPreviewCard
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(PadLeftRightDip, PadTopDip, PadLeftRightDip, PadBottomDip),
        };

        _caret = new Border
        {
            Width = CaretSizeDip,
            Height = CaretSizeDip,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new TransformGroup
            {
                Children =
                {
                    new RotateTransform(45.0),
                    _caretShift,
                },
            },
        };

        _hostGrid = new Grid
        {
            RenderTransformOrigin = new Point(0.0, 0.5),
            RenderTransform = new TransformGroup
            {
                Children =
                {
                    _popScale,
                    _popShift,
                },
            },
        };
        _hostGrid.Children.Add(_card);
        _hostGrid.Children.Add(_caret);

        Content = _hostGrid;

        SourceInitialized += (_, _) => WindowInterop.MakeOverlay(this);
        Closing += (_, e) =>
        {
            if (!_isDisposing)
            {
                e.Cancel = true;
                HidePreview();
            }
        };
    }

    /// <summary>
    /// Pure deterministic placement calculator: prefers opening to the right of <paramref name="popoverScreenDip"/>
    /// with a 9 DIP gap, auto-flips to the left when right work-area lacks room, and clamps Y + caret cleanly.
    /// </summary>
    internal static PreviewPlacement ComputePreviewPlacement(
        Rect popoverScreenDip,
        Rect rowScreenDip,
        Size cardSizeDip,
        Rect workAreaDip)
    {
        var cardW = Math.Max(AgyContextPreviewCard.CardWidthDip, cardSizeDip.Width);
        var cardH = Math.Max(64.0, cardSizeDip.Height);

        var rightCardLeft = popoverScreenDip.Right + HorizontalGapDip;
        var leftCardLeft = popoverScreenDip.Left - HorizontalGapDip - cardW;

        var rightFits = rightCardLeft + cardW <= workAreaDip.Right - EdgeMarginDip;
        var leftHasMoreRoom = leftCardLeft >= workAreaDip.Left + EdgeMarginDip
            || (popoverScreenDip.Left - workAreaDip.Left) > (workAreaDip.Right - popoverScreenDip.Right);

        bool flipLeft = !rightFits && leftHasMoreRoom;
        double cardLeft = flipLeft
            ? Math.Clamp(leftCardLeft, workAreaDip.Left + EdgeMarginDip, Math.Max(workAreaDip.Left + EdgeMarginDip, workAreaDip.Right - cardW - EdgeMarginDip))
            : Math.Clamp(rightCardLeft, workAreaDip.Left + EdgeMarginDip, Math.Max(workAreaDip.Left + EdgeMarginDip, workAreaDip.Right - cardW - EdgeMarginDip));

        var desiredCardTop = rowScreenDip.Top - 12.0;
        var minCardTop = workAreaDip.Top + 6.0;
        var maxCardTop = Math.Max(minCardTop, workAreaDip.Bottom - cardH - 6.0);
        var cardTop = Math.Clamp(desiredCardTop, minCardTop, maxCardTop);

        var rowCenterY = rowScreenDip.Top + (rowScreenDip.Height * 0.5);
        var caretTop = Math.Clamp(rowCenterY - cardTop - (CaretSizeDip * 0.5), 14.0, Math.Max(14.0, cardH - 22.0));

        return new PreviewPlacement(
            WindowLeftDip: cardLeft - PadLeftRightDip,
            WindowTopDip: cardTop - PadTopDip,
            CaretTopDip: caretTop,
            CaretOnRightEdge: flipLeft);
    }

    internal void ApplyTheme(bool lightSurface)
    {
        _lightSurface = lightSurface;
        _card.ApplyShellTheme(lightSurface);
        UpdateCaretTheme(caretOnRightEdge: _caret.BorderThickness.Right > 0);
    }

    internal void ShowForRow(
        AgyRunningTaskInfo task,
        Rect popoverScreenDip,
        Rect rowScreenDip,
        Rect workAreaDip,
        bool lightSurface,
        FontFamily? uiFont,
        bool animate = true)
    {
        if (_isDisposing) return;

        var wasVisible = IsVisible;
        var wasHiding = _isHidingAnimation;
        _isHidingAnimation = false;
        _animationGeneration++;
        IsHitTestVisible = true;
        _lightSurface = lightSurface;
        _card.Update(task, lightSurface, uiFont);

        _card.Measure(new Size(AgyContextPreviewCard.CardWidthDip, 520.0));
        var cardSize = new Size(AgyContextPreviewCard.CardWidthDip, Math.Max(64.0, _card.DesiredSize.Height));
        var placement = ComputePreviewPlacement(popoverScreenDip, rowScreenDip, cardSize, workAreaDip);
        _caretOnRightEdge = placement.CaretOnRightEdge;

        UpdateCaretGeometry(placement, cardSize.Width);
        Left = placement.WindowLeftDip;
        Top = placement.WindowTopDip;

        var canAnimate = animate && !MotionPreferences.IsReducedMotion;
        if (!wasVisible || wasHiding)
        {
            _hostGrid.BeginAnimation(OpacityProperty, null);
            _popShift.BeginAnimation(TranslateTransform.XProperty, null);
            _popScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _popScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            _hostGrid.RenderTransformOrigin = placement.CaretOnRightEdge ? new Point(1.0, 0.5) : new Point(0.0, 0.5);
            if (canAnimate)
            {
                if (!wasVisible)
                {
                    _hostGrid.Opacity = 0.0;
                    _popShift.X = placement.CaretOnRightEdge ? 6.0 : -6.0;
                    _popScale.ScaleX = 0.96;
                    _popScale.ScaleY = 0.96;
                }
            }
            else
            {
                _hostGrid.Opacity = 1.0;
                _popShift.X = 0.0;
                _popScale.ScaleX = 1.0;
                _popScale.ScaleY = 1.0;
            }

            if (!wasVisible) Show();
            WindowInterop.ReassertTopmost(this);

            if (canAnimate)
            {
                var scaleEase = new BackEase { Amplitude = 0.25, EasingMode = EasingMode.EaseOut };
                var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };
                _hostGrid.BeginAnimation(OpacityProperty, new DoubleAnimation(_hostGrid.Opacity, 1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = fadeEase });
                _popShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(_popShift.X, 0.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = scaleEase });
                _popScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(_popScale.ScaleX, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = scaleEase });
                _popScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(_popScale.ScaleY, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = scaleEase });
            }
        }
        else
        {
            WindowInterop.ReassertTopmost(this);
        }
    }

    internal void HidePreview(bool animate = false)
    {
        if (!IsVisible)
        {
            if (!_isDisposing)
                HiddenCompleted?.Invoke();
            return;
        }

        var gen = ++_animationGeneration;
        _hostGrid.BeginAnimation(OpacityProperty, null);
        _popShift.BeginAnimation(TranslateTransform.XProperty, null);
        _popScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _popScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        if (animate && !MotionPreferences.IsReducedMotion)
        {
            _isHidingAnimation = true;
            IsHitTestVisible = false;
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var targetShiftX = _caretOnRightEdge ? 5.0 : -5.0;
            var fade = new DoubleAnimation(_hostGrid.Opacity, 0.0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            {
                if (_isDisposing || gen != _animationGeneration || !_isHidingAnimation) return;
                _isHidingAnimation = false;
                _hostGrid.Opacity = 0.0;
                Hide();
                if (!_isDisposing)
                    HiddenCompleted?.Invoke();
            };
            _hostGrid.BeginAnimation(OpacityProperty, fade);
            _popShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(_popShift.X, targetShiftX, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
            _popScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(_popScale.ScaleX, 0.96, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
            _popScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(_popScale.ScaleY, 0.96, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
            return;
        }

        _isHidingAnimation = false;
        IsHitTestVisible = true;
        _hostGrid.Opacity = 0.0;
        Hide();
        if (!_isDisposing)
            HiddenCompleted?.Invoke();
    }

    internal void ForceDisposeClose()
    {
        if (_isDisposing) return;
        _isDisposing = true;
        HidePreview(animate: false);
        try { Close(); }
        catch { }
    }

    private void UpdateCaretGeometry(PreviewPlacement placement, double cardWidth)
    {
        UpdateCaretTheme(placement.CaretOnRightEdge);
        _caretShift.X = placement.CaretOnRightEdge
            ? PadLeftRightDip + cardWidth - (CaretSizeDip * 0.5)
            : PadLeftRightDip - (CaretSizeDip * 0.5);
        _caretShift.Y = PadTopDip + placement.CaretTopDip;
    }

    private void UpdateCaretTheme(bool caretOnRightEdge)
    {
        _caret.Background = AgyContextPreviewCard.ShellBackground(_lightSurface);
        _caret.BorderBrush = AgyContextPreviewCard.ShellBorder(_lightSurface);
        // Rotated 45° clockwise: Left+Bottom edges point Left; Top+Right edges point Right.
        _caret.BorderThickness = caretOnRightEdge
            ? new Thickness(0, 1, 1, 0)
            : new Thickness(1, 0, 0, 1);
    }
}
