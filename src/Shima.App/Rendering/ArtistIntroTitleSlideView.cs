using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Shima.Rendering;

/// <summary>
/// 艺人专属开场后（K01 绯樱星轨 / M04 青瓷折光 / AW-2 手绘墨迹）的 H1 歌名滑出视图与统一编排数学引擎：
/// 原版开场特效完整播完后，岛体宽度/高度、开场字标位移缩放与歌名位移共用同一条
/// <c>cubic-bezier(0.32, 0.72, 0, 1)</c> 曲线同步展开，歌名前方全程保持充裕空间，绝不撞边回弹；
/// 歌名藏在开场字标后方，穿过紧贴歌手名右缘移动的 16px 柔边羽化遮罩丝滑滑出定格，无分隔线、无光缝。
/// </summary>
internal sealed class ArtistIntroTitleSlideView : FrameworkElement
{
    internal const double ExtendDurationSeconds = 1.25;
    internal const double DwellAfterExtendSeconds = 1.45;
    internal const double ExitDurationSeconds = 0.48;

    internal const double LockScaleEnd = 0.86;
    internal const double TitleGap = 18.0;
    internal const double TitleStartBackOffset = 6.0;
    internal const double RevealEdgeOffset = 2.0;
    internal const double FeatherWidth = 16.0;
    internal const double LeftPadding = 24.0;
    internal const double RightPadding = 28.0;
    // 与三艺人开场胶囊高度（58px）保持严格一致，确保右滑展开与定格全程水平平行、零上下波动
    internal const double ExpandedPillHeight = 58.0;
    internal const double TitleFontSize = 16.0;

    internal const double AlanWalkerExtendStartSeconds = 2.10;
    internal const double MikuExtendStartSeconds = 2.15;
    internal const double KafExtendStartSeconds = 2.60;

    private static readonly FontFamily FallbackFontFamily = new("Segoe UI Variable, Segoe UI, Microsoft YaHei UI");

    internal readonly record struct H1FrameState(
        bool InPhase1,
        bool InExtend,
        bool InDwell,
        bool InExit,
        bool Completed,
        bool HasTitle,
        double ExtendCurve,
        double PillWidth,
        double PillHeight,
        double PillRadius,
        double LockScale,
        double LockCenterX,
        double RevealEdgeX,
        double TitleX,
        double TitleWidth,
        double TitleMaxWidth,
        double TitleAlpha,
        double IntroOverlayAlpha,
        double MediaInOpacity,
        double RightClearance);

    private string _title = "";
    private double _titleMaxWidth = 320.0;
    private Color _titleColor = Colors.White;
    private FontFamily? _fontFamily;
    private double _pixelsPerDip = 1.0;

    private double _titleX;
    private double? _nameBaselineOffset;
    private double _revealEdgeX;
    private double _slideOpacity;

    private FormattedText? _cachedText;
    private string _cachedTitle = "";
    private double _cachedMaxWidth = -1.0;
    private Color _cachedColor;
    private FontFamily? _cachedFontFamily;
    private double _cachedPpd = -1.0;

    // 字标以中心为缩放原点，歌名跟随相邻字标的基线。只有图标时仍按行高居中。
    private double GetTitleTopOffset(FormattedText text) => _nameBaselineOffset is double baseline
        ? baseline - text.Baseline
        : -text.Height * 0.5;

    internal double? TitleBaselineForTest => _cachedText is null ? null : GetTitleTopOffset(_cachedText) + _cachedText.Baseline;
    internal double TitleXForTest => _titleX;
    internal double RevealEdgeXForTest => _revealEdgeX;
    internal double SlideOpacityForTest => _slideOpacity;

    public ArtistIntroTitleSlideView()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;
    }

    internal static double GetExtendStartSeconds(IslandWindow.ArtistIntroKind kind) => kind switch
    {
        IslandWindow.ArtistIntroKind.AlanWalker => AlanWalkerExtendStartSeconds,
        IslandWindow.ArtistIntroKind.Kaf => KafExtendStartSeconds,
        IslandWindow.ArtistIntroKind.Miku => MikuExtendStartSeconds,
        _ => AlanWalkerExtendStartSeconds,
    };

    internal static double GetTotalDurationSeconds(IslandWindow.ArtistIntroKind kind)
        => GetExtendStartSeconds(kind) + ExtendDurationSeconds + DwellAfterExtendSeconds + ExitDurationSeconds;

    internal static double GetViewHoldClampSeconds(IslandWindow.ArtistIntroKind kind) => kind switch
    {
        IslandWindow.ArtistIntroKind.AlanWalker => AlanWalkerIntroView.HandoffStartSeconds - 0.01,
        IslandWindow.ArtistIntroKind.Kaf => KafIntroView.HandoffStartSeconds - 0.01,
        IslandWindow.ArtistIntroKind.Miku => MikuIntroView.HandoffStartSeconds - 0.01,
        _ => 0.0,
    };

    /// <summary>
    /// 纯函数 H1 编排求值：精确还原 <c>cubic-bezier(0.32, 0.72, 0, 1)</c> 单曲线同步展开、
    /// 随动歌手名右边缘 16px 柔边遮罩、超长歌名上限裁切与短歌名光学居中，确保歌名永不撞击岛体右缘。
    /// </summary>
    internal static H1FrameState EvaluateH1Frame(
        double elapsedSeconds,
        double extendStartSeconds,
        double introWidth,
        double introHeight,
        double startWidth,
        double startHeight,
        double maxExpandedWidth,
        double lockLeftLocal,
        double lockRightLocal,
        double rawTitleWidth,
        bool hasTitle)
    {
        var t = double.IsFinite(elapsedSeconds) ? Math.Max(0.0, elapsedSeconds) : 0.0;
        var extStart = double.IsFinite(extendStartSeconds) ? Math.Max(0.0, extendStartSeconds) : 2.10;
        var extEnd = extStart + ExtendDurationSeconds;
        var exitStart = extEnd + DwellAfterExtendSeconds;
        var totalDur = exitStart + ExitDurationSeconds;

        var safeIntroW = double.IsFinite(introWidth) && introWidth > 1.0 ? introWidth : 212.0;
        var safeIntroH = double.IsFinite(introHeight) && introHeight > 1.0 ? introHeight : 58.0;
        var safeStartW = double.IsFinite(startWidth) && startWidth > 1.0 ? startWidth : safeIntroW;
        var safeStartH = double.IsFinite(startHeight) && startHeight > 1.0 ? startHeight : safeIntroH;
        var safeMaxW = double.IsFinite(maxExpandedWidth) && maxExpandedWidth >= safeIntroW
            ? maxExpandedWidth
            : Math.Max(safeIntroW, 480.0);

        var leftLocal = double.IsFinite(lockLeftLocal) ? lockLeftLocal : -50.0;
        var rightLocal = double.IsFinite(lockRightLocal) && lockRightLocal >= leftLocal ? lockRightLocal : 50.0;
        var scaledLockW = Math.Max(0.0, (rightLocal - leftLocal) * LockScaleEnd);

        var fixedOverhead = LeftPadding + scaledLockW + TitleGap + RightPadding;
        var availableTitleW = Math.Max(36.0, safeMaxW - fixedOverhead);
        var cleanRawTitleW = hasTitle && double.IsFinite(rawTitleWidth) && rawTitleWidth > 0.5 ? rawTitleWidth : 0.0;
        var canSlideTitle = hasTitle && cleanRawTitleW > 0.5;
        var effectiveTitleW = canSlideTitle ? Math.Min(cleanRawTitleW, availableTitleW) : 0.0;

        var naturalExpandedW = canSlideTitle ? fixedOverhead + effectiveTitleW : safeIntroW;
        var expandedW = canSlideTitle
            ? Math.Clamp(Math.Max(safeIntroW, naturalExpandedW), safeIntroW, safeMaxW)
            : safeIntroW;
        var slack = Math.Max(0.0, expandedW - naturalExpandedW);
        var effectiveLeftPad = LeftPadding + (slack * 0.5);

        var extP = canSlideTitle ? InvLerp(extStart, extEnd, t) : 0.0;
        var e = canSlideTitle ? CubicBezier(extP, 0.32, 0.72, 0.0, 1.0) : 0.0;

        var exitP = InvLerp(exitStart, totalDur, t);
        var exitOverlayAlpha = 1.0 - SmoothStep(0.0, 0.56, exitP);
        var mediaIn = SmoothStep(0.36, 0.92, exitP);

        var curW = canSlideTitle ? Lerp(safeStartW, expandedW, e) : safeStartW;
        // 右滑展开阶段保持起始高度恒定平行，避免高度回缩导致视觉上跳
        var curH = safeStartH;
        var curR = curH * 0.5;
        var pillLeft = -curW * 0.5;

        var lockScale = canSlideTitle ? Lerp(1.0, LockScaleEnd, e) : 1.0;
        // 严格对照 H1：字标中心跟随当前 pillLeft 同步展开，与岛体、歌名共用同一条 cubic-bezier(.32,.72,0,1) 曲线
        var lockCenterX = canSlideTitle
            ? Lerp(0.0, pillLeft + effectiveLeftPad - (leftLocal * LockScaleEnd), e)
            : 0.0;

        var revealEdgeX = lockCenterX + (rightLocal * lockScale) + RevealEdgeOffset;
        var titleX = canSlideTitle
            ? Lerp(revealEdgeX - effectiveTitleW - TitleStartBackOffset, revealEdgeX + TitleGap, e)
            : revealEdgeX;
        var titleAlpha = canSlideTitle && extP > 0.0
            ? SmoothStep(0.0, 0.55, e) * exitOverlayAlpha
            : 0.0;

        var rightClearance = (curW * 0.5) - (titleX + effectiveTitleW);

        var inPhase1 = t < extStart;
        var inExtend = t >= extStart && t < extEnd;
        var inDwell = t >= extEnd && t < exitStart;
        var inExit = t >= exitStart && t < totalDur;
        var completed = t >= totalDur;

        // 无标题时不展开，维持完整开场居中观感
        if (!canSlideTitle)
        {
            curW = safeIntroW;
            curH = safeIntroH;
            curR = safeIntroH * 0.5;
            rightClearance = (curW * 0.5) - rightLocal;
        }

        return new H1FrameState(
            InPhase1: inPhase1,
            InExtend: inExtend,
            InDwell: inDwell,
            InExit: inExit,
            Completed: completed,
            HasTitle: canSlideTitle,
            ExtendCurve: e,
            PillWidth: curW,
            PillHeight: curH,
            PillRadius: curR,
            LockScale: lockScale,
            LockCenterX: lockCenterX,
            RevealEdgeX: revealEdgeX,
            TitleX: titleX,
            TitleWidth: effectiveTitleW,
            TitleMaxWidth: availableTitleW,
            TitleAlpha: titleAlpha,
            IntroOverlayAlpha: exitOverlayAlpha,
            MediaInOpacity: mediaIn,
            RightClearance: rightClearance);
    }

    internal static double MeasureTitleWidth(string? title, FontFamily? uiFont, double pixelsPerDip)
    {
        if (string.IsNullOrWhiteSpace(title)) return 0.0;
        var ppd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0.0 ? pixelsPerDip : 1.0;
        var tf = new Typeface(uiFont ?? FallbackFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var ft = new FormattedText(
            title.Trim(),
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            tf,
            TitleFontSize,
            Brushes.White,
            ppd)
        {
            MaxLineCount = 1,
        };
        return Math.Ceiling(ft.WidthIncludingTrailingWhitespace);
    }

    internal void UpdateVisual(
        string title,
        double titleMaxWidth,
        Color titleColor,
        FontFamily? uiFont,
        double pixelsPerDip,
        double titleX,
        double revealEdgeX,
        double opacity,
        double? nameBaselineOffset)
    {
        var cleanTitle = title?.Trim() ?? "";
        var validMaxW = double.IsFinite(titleMaxWidth) && titleMaxWidth > 16.0 ? titleMaxWidth : 320.0;
        var validPpd = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0.0 ? pixelsPerDip : 1.0;
        var clampedOpacity = double.IsFinite(opacity) ? Math.Clamp(opacity, 0.0, 1.0) : 0.0;
        var validTitleX = double.IsFinite(titleX) ? titleX : 0.0;
        var validEdgeX = double.IsFinite(revealEdgeX) ? revealEdgeX : 0.0;

        var textChanged = !string.Equals(cleanTitle, _title, StringComparison.Ordinal)
            || Math.Abs(validMaxW - _titleMaxWidth) > 0.5
            || titleColor != _titleColor
            || !ReferenceEquals(uiFont, _fontFamily)
            || Math.Abs(validPpd - _pixelsPerDip) >= 0.01;

        var geomChanged = nameBaselineOffset != _nameBaselineOffset
            || Math.Abs(validTitleX - _titleX) > 0.02
            || Math.Abs(validEdgeX - _revealEdgeX) > 0.02
            || Math.Abs(clampedOpacity - _slideOpacity) > 0.001;

        if (!textChanged && !geomChanged)
            return;

        _title = cleanTitle;
        _titleMaxWidth = validMaxW;
        _titleColor = titleColor;
        _fontFamily = uiFont;
        _pixelsPerDip = validPpd;
        _titleX = validTitleX;
        _nameBaselineOffset = nameBaselineOffset;
        _revealEdgeX = validEdgeX;
        _slideOpacity = clampedOpacity;

        if (textChanged)
            RebuildTextCache();

        InvalidateVisual();
    }

    internal void Reset()
    {
        _title = "";
        _slideOpacity = 0.0;
        _titleX = 0.0;
        _nameBaselineOffset = null;
        _revealEdgeX = 0.0;
        _cachedText = null;
        _cachedTitle = "";
        _cachedMaxWidth = -1.0;
        InvalidateVisual();
    }

    private void RebuildTextCache()
    {
        if (string.IsNullOrEmpty(_title))
        {
            _cachedText = null;
            _cachedTitle = "";
            return;
        }

        if (_cachedText is not null
            && string.Equals(_cachedTitle, _title, StringComparison.Ordinal)
            && Math.Abs(_cachedMaxWidth - _titleMaxWidth) <= 0.5
            && _cachedColor == _titleColor
            && ReferenceEquals(_cachedFontFamily, _fontFamily)
            && Math.Abs(_cachedPpd - _pixelsPerDip) < 0.01)
        {
            return;
        }

        var brush = new SolidColorBrush(_titleColor);
        brush.Freeze();
        var tf = new Typeface(_fontFamily ?? FallbackFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        _cachedText = new FormattedText(
            _title,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            tf,
            TitleFontSize,
            brush,
            _pixelsPerDip)
        {
            MaxTextWidth = _titleMaxWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        _cachedTitle = _title;
        _cachedMaxWidth = _titleMaxWidth;
        _cachedColor = _titleColor;
        _cachedFontFamily = _fontFamily;
        _cachedPpd = _pixelsPerDip;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_slideOpacity <= 0.004 || _cachedText is null)
            return;

        var w = ActualWidth > 1.0 ? ActualWidth : 560.0;
        var h = ActualHeight > 1.0 ? ActualHeight : 64.0;
        var cx = w * 0.5;
        var cy = h * 0.5;

        var edgePx = cx + _revealEdgeX;
        var titleLeftPx = cx + _titleX;
        var titleTopPx = cy + GetTitleTopOffset(_cachedText);

        // 严格对应 H1：遮挡边紧跟歌手名右边缘移动，16px 线性柔边羽化，左侧完全隐藏于字标后，右侧 100% 实显
        var featherMask = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(edgePx, 0.0),
            EndPoint = new Point(edgePx + FeatherWidth, 0.0),
            SpreadMethod = GradientSpreadMethod.Pad,
        };
        featherMask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.0));
        featherMask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 1.0));
        featherMask.Freeze();

        dc.PushOpacityMask(featherMask);
        dc.PushOpacity(_slideOpacity);
        dc.DrawText(_cachedText, new Point(titleLeftPx, titleTopPx));
        dc.Pop();
        dc.Pop();
    }

    internal static double CubicBezier(double x, double x1, double y1, double x2, double y2)
    {
        if (x <= 0.0) return 0.0;
        if (x >= 1.0) return 1.0;

        static double Sample(double u, double p1, double p2)
        {
            var inv = 1.0 - u;
            return (3.0 * inv * inv * u * p1) + (3.0 * inv * u * u * p2) + (u * u * u);
        }

        double lo = 0.0, hi = 1.0;
        for (var i = 0; i < 30; i++)
        {
            var mid = (lo + hi) * 0.5;
            if (Sample(mid, x1, x2) < x) lo = mid;
            else hi = mid;
        }

        return Sample((lo + hi) * 0.5, y1, y2);
    }

    private static double InvLerp(double a, double b, double v)
        => b <= a ? 0.0 : Math.Clamp((v - a) / (b - a), 0.0, 1.0);

    private static double Lerp(double a, double b, double t)
        => a + ((b - a) * t);

    private static double SmoothStep(double a, double b, double x)
    {
        var t = InvLerp(a, b, x);
        return t * t * (3.0 - (2.0 * t));
    }
}
