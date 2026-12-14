using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using IslandX.Core;
using IslandX.Rendering;

namespace IslandX;

public partial class IslandWindow
{
    private readonly SpringValue _roseMix = new(0, 255, 31);
    private readonly SpringValue _instrumentalMix = new(0, 220, 29);
    private readonly BlurEffect _echoBlur = new() { RenderingBias = RenderingBias.Performance };
    private readonly BlurEffect _roseExitBlur = new() { RenderingBias = RenderingBias.Performance };
    private readonly BlurEffect _lyricUnfurlBlur = new() { RenderingBias = RenderingBias.Performance };
    private readonly RectangleGeometry _lyricUnfurlClip = new();
    private bool _echoActive;
    private bool _echoIncremental;
    private bool _echoScrolling;
    private double _echoAge;
    private bool _kineticActive;
    private double _kineticAge;
    private string _kineticTitle = "";
    private string? _kineticArtist;
    private string _kineticLyric = "";
    private string? _kineticSub;
    private bool _kineticIsLight;
    private bool _roseExitActive;
    private double _roseExitAge;
    internal enum ArtistIntroKind
    {
        None,
        AlanWalker,
        Kaf,
        Miku,
    }

    private ArtistIntroKind _artistIntroKind;
    private bool _artistIntroInHandoff;
    private double _artistIntroAge;
    private string? _lastArtistIntroTrackKey;
    private double _instrumentalAge;
    private int _litWingPairs = -1;
    private Contracts.LyricCue? _roseClockCue;
    private TimeSpan _roseClockBasePos;
    private TimeSpan _roseClockLastSamplePos;
    private TimeSpan _roseDisplayedPos;
    private long _roseClockBaseMs;
    private bool IsArtistIntroActive => _artistIntroKind != ArtistIntroKind.None;
    private bool LyricFxMoving => _echoActive
        || _kineticActive
        || IsArtistIntroActive
        || _roseExitActive
        || (_roseMix.Target > .5 && _activity?.IsPlaying == true)
        || (_instrumentalMix.Target > .5 && _activity?.IsPlaying == true && !MotionPreferences.IsReducedMotion && IsCompactLyricViewActive);

    internal bool IsKineticTitleToLyricActiveForTest => _kineticActive;
    internal bool IsAlanWalkerIntroActiveForTest => _artistIntroKind == ArtistIntroKind.AlanWalker;
    internal bool IsKafIntroActiveForTest => _artistIntroKind == ArtistIntroKind.Kaf;
    internal bool IsMikuIntroActiveForTest => _artistIntroKind == ArtistIntroKind.Miku;
    internal bool IsRoseExitActiveForTest => _roseExitActive;

    internal static ArtistIntroKind ResolveArtistIntroKind(string? title, string? subtitle)
    {
        // 先按歌手（subtitle）匹配，再回落曲名（title），避免翻唱/Remix 曲名带另一位艺人名时误抢开场
        if (AlanWalkerIntroView.ContainsAlanWalkerToken(subtitle)) return ArtistIntroKind.AlanWalker;
        if (KafIntroView.ContainsKafToken(subtitle, isArtistField: true)) return ArtistIntroKind.Kaf;
        if (MikuIntroView.ContainsMikuToken(subtitle, isArtistField: true)) return ArtistIntroKind.Miku;
        if (AlanWalkerIntroView.ContainsAlanWalkerToken(title)) return ArtistIntroKind.AlanWalker;
        if (KafIntroView.ContainsKafToken(title, isArtistField: false)) return ArtistIntroKind.Kaf;
        if (MikuIntroView.ContainsMikuToken(title, isArtistField: false)) return ArtistIntroKind.Miku;
        return ArtistIntroKind.None;
    }

    private (double Width, double Height) GetActiveArtistIntroPillSize() => _artistIntroKind switch
    {
        ArtistIntroKind.AlanWalker => (AlanWalkerIntroView.TargetPillWidth, AlanWalkerIntroView.TargetPillHeight),
        ArtistIntroKind.Kaf => (KafIntroView.TargetPillWidth, KafIntroView.TargetPillHeight),
        ArtistIntroKind.Miku => (MikuIntroView.TargetPillWidth, MikuIntroView.TargetPillHeight),
        _ => (PillMinWidth, PillHeight),
    };

    private void HandleArtistIntroOnActivity(
        Contracts.IslandActivity? activity,
        Contracts.IslandActivity? prevActivity)
    {
        if (activity is null || !string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal))
        {
            FinishArtistIntro(reapplyState: false);
            if (activity is null || !ResolveBackgroundMediaPlaying())
                _lastArtistIntroTrackKey = null;
            return;
        }

        var kind = ResolveArtistIntroKind(activity.Title, activity.Subtitle);
        if (kind == ArtistIntroKind.None)
        {
            _lastArtistIntroTrackKey = null;
            FinishArtistIntro(reapplyState: false);
            return;
        }

        var trackKey = $"{kind}:{AlanWalkerIntroView.BuildTrackDedupKey(activity.Title, activity.Subtitle)}";
        if (string.Equals(trackKey, _lastArtistIntroTrackKey, StringComparison.Ordinal))
        {
            if (!activity.IsPlaying && IsArtistIntroActive)
                FinishArtistIntro(reapplyState: false);
            return;
        }

        if (IsArtistIntroActive)
            FinishArtistIntro(reapplyState: false);

        if (!activity.IsPlaying)
            return;

        _lastArtistIntroTrackKey = trackKey;
        var coldStartMidSong = prevActivity is null && activity.LyricPosition > TimeSpan.FromSeconds(15);
        if (coldStartMidSong)
            return;

        TryStartArtistIntro(activity, kind);
    }

    private bool TryStartArtistIntro(Contracts.IslandActivity activity, ArtistIntroKind kind)
    {
        if (kind == ArtistIntroKind.None
            || _isClosed
            || MotionPreferences.IsReducedMotion
            || _expanded
            || _welcomeActive
            || _updateBannerActive
            || _bootGreetingActive
            || _shelfMode is not null
            || _airpodsActive
            || IsAgyQuotaCardVisible
            || IsRecentMediaCardVisible
            || activity.Cue?.End is not null
            || ComputeState() != IslandVisualState.Pill)
        {
            return false;
        }

        FinishEcho();
        FinishKineticTitleToLyric();
        FinishRoseExit(restoreCompactVisuals: false);
        _roseMix.SnapTo(0);
        _instrumentalMix.SnapTo(0);
        _instrumentalAge = 0;

        _artistIntroKind = kind;
        _artistIntroInHandoff = false;
        _artistIntroAge = 0.0;

        AlanWalkerIntro.Opacity = 0;
        AlanWalkerIntro.Visibility = Visibility.Collapsed;
        AlanWalkerIntro.Reset();

        KafIntro.Opacity = 0;
        KafIntro.Visibility = Visibility.Collapsed;
        KafIntro.Reset();

        MikuIntro.Opacity = 0;
        MikuIntro.Visibility = Visibility.Collapsed;
        MikuIntro.Reset();

        switch (kind)
        {
            case ArtistIntroKind.AlanWalker:
                AlanWalkerIntro.Visibility = Visibility.Visible;
                AlanWalkerIntro.UpdateState(0.0, _lightSurface.Current);
                break;
            case ArtistIntroKind.Kaf:
                KafIntro.Visibility = Visibility.Visible;
                KafIntro.UpdateState(0.0, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
                break;
            case ArtistIntroKind.Miku:
                MikuIntro.Visibility = Visibility.Visible;
                MikuIntro.UpdateState(0.0, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
                break;
        }

        ApplyArtistIntro();
        HookRender();
        return true;
    }

    private void FinishArtistIntro(bool reapplyState)
    {
        if (!IsArtistIntroActive) return;
        _artistIntroKind = ArtistIntroKind.None;
        _artistIntroInHandoff = false;
        _artistIntroAge = 0.0;

        AlanWalkerIntro.Opacity = 0;
        AlanWalkerIntro.Visibility = Visibility.Collapsed;
        AlanWalkerIntro.Reset();

        KafIntro.Opacity = 0;
        KafIntro.Visibility = Visibility.Collapsed;
        KafIntro.Reset();

        MikuIntro.Opacity = 0;
        MikuIntro.Visibility = Visibility.Collapsed;
        MikuIntro.Reset();

        if (_roseMix.Current <= 0.001 && _roseMix.Target <= 0.001)
        {
            SetOpacityIfChanged(CompactArt, 1.0);
            SetOpacityIfChanged(CompactTextSlot, 1.0);
            SetOpacityIfChanged(Spectrum, 1.0);
        }

        if (reapplyState && !_isClosed)
            ApplyState(animate: true);
    }

    private void StepArtistIntro(double dt)
    {
        if (!IsArtistIntroActive) return;

        if (_activity is null
            || !_activity.IsPlaying
            || !string.Equals(_activity.ProviderId, MediaViewId, StringComparison.Ordinal)
            || _expanded
            || _welcomeActive
            || _updateBannerActive
            || _bootGreetingActive
            || _shelfMode is not null
            || _airpodsActive
            || IsAgyQuotaCardVisible
            || IsRecentMediaCardVisible
            || MotionPreferences.IsReducedMotion
            || ComputeState() != IslandVisualState.Pill)
        {
            FinishArtistIntro(reapplyState: true);
            return;
        }

        _artistIntroAge += dt;

        bool completed;
        bool inHandoff;
        switch (_artistIntroKind)
        {
            case ArtistIntroKind.AlanWalker:
            {
                var frame = AlanWalkerIntroView.EvaluateFrame(_artistIntroAge);
                completed = frame.Completed;
                inHandoff = frame.InHandoff;
                break;
            }
            case ArtistIntroKind.Kaf:
            {
                var frame = KafIntroView.EvaluateFrame(_artistIntroAge);
                completed = frame.Completed;
                inHandoff = frame.InHandoff;
                break;
            }
            case ArtistIntroKind.Miku:
            {
                var frame = MikuIntroView.EvaluateFrame(_artistIntroAge);
                completed = frame.Completed;
                inHandoff = frame.InHandoff;
                break;
            }
            default:
                FinishArtistIntro(reapplyState: true);
                return;
        }

        if (completed)
        {
            FinishArtistIntro(reapplyState: true);
            return;
        }

        if (inHandoff && !_artistIntroInHandoff)
        {
            _artistIntroInHandoff = true;
            ApplyState(animate: true);
        }

        if (_artistIntroKind == ArtistIntroKind.AlanWalker)
            AlanWalkerIntro.UpdateState(_artistIntroAge, _lightSurface.Current);
        else if (_artistIntroKind == ArtistIntroKind.Kaf)
            KafIntro.UpdateState(_artistIntroAge, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
        else if (_artistIntroKind == ArtistIntroKind.Miku)
            MikuIntro.UpdateState(_artistIntroAge, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
    }

    private void ApplyArtistIntro()
    {
        if (!IsArtistIntroActive)
        {
            HideArtistIntroElement(AlanWalkerIntro);
            HideArtistIntroElement(KafIntro);
            HideArtistIntroElement(MikuIntro);
            return;
        }

        if (_artistIntroKind == ArtistIntroKind.AlanWalker)
        {
            HideArtistIntroElement(KafIntro);
            HideArtistIntroElement(MikuIntro);

            var frame = AlanWalkerIntroView.EvaluateFrame(_artistIntroAge);
            AlanWalkerIntro.UpdateState(_artistIntroAge, _lightSurface.Current);
            SetOpacityIfChanged(AlanWalkerIntro, frame.AwAlpha);
            SetOpacityIfChanged(CompactArt, frame.MediaInOpacity);
            SetOpacityIfChanged(CompactTextSlot, frame.MediaInOpacity);
            SetOpacityIfChanged(Spectrum, frame.MediaInOpacity);
        }
        else if (_artistIntroKind == ArtistIntroKind.Kaf)
        {
            HideArtistIntroElement(AlanWalkerIntro);
            HideArtistIntroElement(MikuIntro);

            var frame = KafIntroView.EvaluateFrame(_artistIntroAge);
            KafIntro.UpdateState(_artistIntroAge, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
            SetOpacityIfChanged(KafIntro, frame.LogoAlpha);
            SetOpacityIfChanged(CompactArt, frame.MediaInOpacity);
            SetOpacityIfChanged(CompactTextSlot, frame.MediaInOpacity);
            SetOpacityIfChanged(Spectrum, frame.MediaInOpacity);
        }
        else if (_artistIntroKind == ArtistIntroKind.Miku)
        {
            HideArtistIntroElement(AlanWalkerIntro);
            HideArtistIntroElement(KafIntro);

            var frame = MikuIntroView.EvaluateFrame(_artistIntroAge);
            MikuIntro.UpdateState(_artistIntroAge, _lightSurface.Current, GetPixelsPerDip(), Skip("blur"));
            SetOpacityIfChanged(MikuIntro, frame.LogoAlpha);
            SetOpacityIfChanged(CompactArt, frame.MediaInOpacity);
            SetOpacityIfChanged(CompactTextSlot, frame.MediaInOpacity);
            SetOpacityIfChanged(Spectrum, frame.MediaInOpacity);
        }
    }

    private static void HideArtistIntroElement(UIElement el)
    {
        if (el.Visibility == Visibility.Visible)
            el.Visibility = Visibility.Collapsed;
        if (el.Opacity > 0)
            el.Opacity = 0;
    }

    private bool TryStartKineticTitleToLyric(
        string title,
        string? artist,
        string lyric,
        string? sub,
        double ppd)
    {
        if (MotionPreferences.IsReducedMotion
            || _expanded
            || _roseExitActive
            || !IsCompactLyricViewActive
            || string.IsNullOrWhiteSpace(title)
            || string.IsNullOrWhiteSpace(lyric))
        {
            return false;
        }

        var isLight = _lightSurface.Current > 0.5;
        var uiFont = TryFindResource("UiFont") as FontFamily;
        if (!KineticTitleLyric.Configure(title, artist, lyric, sub, _compactTextSlotWidth, ppd, isLight, uiFont))
            return false;

        _kineticActive = true;
        _kineticAge = 0;
        _kineticTitle = title;
        _kineticArtist = artist;
        _kineticLyric = lyric;
        _kineticSub = sub;
        _kineticIsLight = isLight;

        KineticTitleLyric.Visibility = Visibility.Visible;
        KineticTitleLyric.Opacity = 1;
        KineticTitleLyric.SetProgress(0);
        TitleGroup.Opacity = 0;
        LyricGroup.Opacity = 0;
        return true;
    }

    private void FinishKineticTitleToLyric()
    {
        if (!_kineticActive) return;
        _kineticActive = false;
        _kineticAge = 0;
        KineticTitleLyric.Opacity = 0;
        KineticTitleLyric.Visibility = Visibility.Collapsed;
        KineticTitleLyric.Clear();
        _lyricDirty = true;
        ApplyLyricVisuals();
    }

    private void StepKineticTitleToLyric(double dt)
    {
        if (!_kineticActive) return;
        if (_activity?.IsPlaying != true
            || _expanded
            || !IsCompactLyricViewActive
            || MotionPreferences.IsReducedMotion
            || _roseMix.Target > 0.5
            || _instrumentalMix.Target > 0.5)
        {
            FinishKineticTitleToLyric();
            return;
        }

        var nowLight = _lightSurface.Current > 0.5;
        if (nowLight != _kineticIsLight)
        {
            var curP = Math.Clamp(_kineticAge / KineticTitleLyricView.DurationSeconds, 0.0, 1.0);
            var uiFont = TryFindResource("UiFont") as FontFamily;
            if (KineticTitleLyric.Configure(_kineticTitle, _kineticArtist, _kineticLyric, _kineticSub, _compactTextSlotWidth, GetPixelsPerDip(), nowLight, uiFont))
            {
                _kineticIsLight = nowLight;
                KineticTitleLyric.SetProgress(curP);
            }
        }

        _kineticAge += dt;
        var p = _kineticAge / KineticTitleLyricView.DurationSeconds;
        if (p >= 1.0)
        {
            FinishKineticTitleToLyric();
            return;
        }

        KineticTitleLyric.SetProgress(p);
    }

    private void StartEcho(string line, string? sub, int repeat, double ppd)
    {
        var prevRepeat = LyricIn.RepeatCount;
        _echoIncremental = prevRepeat > 1;
        _echoAge = 0;
        _echoActive = true;

        if (_echoIncremental)
            LyricIn.SetRepeatVisual(repeat, scale: 1.0, opacity: 1.0, glow: 0.0);
        else
            LyricIn.SetRepeatVisual(repeat, scale: 0.4, opacity: 0.0, glow: 0.0);

        _echoScrolling = LyricIn.IsScrolling;
        var reserve = LyricIn.EffectiveBadgeReserve;
        LyricEcho.SetExternalBadgeReserve(reserve);
        LyricEcho.SetText(line, sub, LyricFontSize, ppd);
        LyricEcho.SyncScrollTime(LyricIn.ScrollTime);

        var slotW = LyricEcho.ActualWidth > 1 ? LyricEcho.ActualWidth : LyricEcho.MaxTextWidth;
        var originX = _echoScrolling && slotW > 1 && reserve > 0
            ? Math.Clamp((slotW - reserve) / (2.0 * slotW), 0.25, 0.5)
            : 0.5;
        LyricEcho.RenderTransformOrigin = new Point(originX, 0.5);
        LyricEcho.Effect = Skip("blur") ? null : _echoBlur;
        StepEcho(0);
    }

    private void FinishEcho()
    {
        if (!_echoActive) return;
        _echoActive = false;
        _echoIncremental = false;
        _echoScrolling = false;
        LyricEcho.Opacity = 0;
        LyricEcho.Effect = null;
        LyricEcho.SetExternalBadgeReserve(0);
        LyricEcho.RenderTransformOrigin = new Point(0.5, 0.5);
        EchoScale.ScaleX = 1;
        EchoScale.ScaleY = 1;
        LyricIn.SetRepeat(LyricIn.RepeatCount);
    }

    private void StepEcho(double dt)
    {
        if (!_echoActive) return;
        _echoAge += dt;
        if (_echoAge >= .9 || _activity?.IsPlaying != true || _expanded || !IsCompactLyricViewActive || MotionPreferences.IsReducedMotion)
        {
            FinishEcho();
            return;
        }

        // CSS cubic-bezier: x is time, y can overshoot for the 450 ms badge pop.
        static double Ease(double x, double x1, double y1, double x2)
        {
            if (x <= 0 || x >= 1) return Math.Clamp(x, 0, 1);
            static double Curve(double t, double a, double b) =>
                3 * (1 - t) * t * ((1 - t) * a + t * b) + t * t * t;
            double lo = 0, hi = 1;
            for (int i = 0; i < 14; i++)
            {
                var mid = (lo + hi) / 2;
                if (Curve(mid, x1, x2) < x) lo = mid; else hi = mid;
            }
            return Curve((lo + hi) / 2, y1, 1);
        }

        var p = Ease(_echoAge / .9, .2, .7, .2);
        if (_echoScrolling)
        {
            // 长句滚动态：使用受裁切约束的轻柔竖向呼吸回声，避免水平 1.28× 溢出徽章区或与跑马灯打架
            LyricEcho.Opacity = .38 * (1 - p);
            EchoScale.ScaleX = 1 + .04 * p;
            EchoScale.ScaleY = 1 + .14 * p;
            _echoBlur.Radius = 2.4 * p;
        }
        else
        {
            LyricEcho.Opacity = .55 * (1 - p);
            EchoScale.ScaleX = EchoScale.ScaleY = 1 + .28 * p;
            _echoBlur.Radius = 3 * p;
        }
        LyricEcho.SyncScrollTime(LyricIn.ScrollTime);

        if (_echoIncremental)
        {
            // ×2 -> ×3..×7 递增：保持徽章全程满不透明（绝不闪灭），给一次利落弹性脉冲 + 轻柔高光
            var u = Math.Clamp(_echoAge / .42, 0, 1);
            var bump = Math.Sin(u * Math.PI) * Math.Pow(1 - 0.45 * u, 1.2);
            LyricIn.SetRepeatVisual(LyricIn.RepeatCount, 1.0 + .24 * bump, opacity: 1.0, glow: .45 * bump);
        }
        else
        {
            var pop = Ease(_echoAge / .45, .3, 1.6, .5);
            var glow = Math.Sin(Math.Clamp(_echoAge / .45, 0, 1) * Math.PI) * .30;
            LyricIn.SetRepeatVisual(LyricIn.RepeatCount, .4 + .6 * pop, Math.Clamp(pop, 0, 1), glow);
        }
    }

    private void TryStartRoseExit()
    {
        if (_isClosed || MotionPreferences.IsReducedMotion) return;

        _roseExitActive = true;
        _roseExitAge = 0.0;
        _roseMix.SnapTo(0);
        _roseClockCue = null;

        RoseExitPrism.Reset();
        RoseExitPrism.Visibility = Visibility.Visible;
        RoseExitPrism.Opacity = 1.0;
        HookRender();
    }

    private void StepRoseExit(double dt)
    {
        if (!_roseExitActive) return;

        if (_isClosed
            || MotionPreferences.IsReducedMotion
            || _expanded
            || _welcomeActive
            || _updateBannerActive
            || _bootGreetingActive
            || _shelfMode is not null
            || _airpodsActive
            || IsAgyQuotaCardVisible
            || IsRecentMediaCardVisible
            || IsArtistIntroActive
            || ComputeState() != IslandVisualState.Pill)
        {
            FinishRoseExit(restoreCompactVisuals: true);
            return;
        }

        _roseExitAge += dt;
        var frame = RoseExitPrismView.EvaluateFrame(_roseExitAge);
        if (frame.Completed)
        {
            FinishRoseExit(restoreCompactVisuals: true);
        }
    }

    private void FinishRoseExit(bool restoreCompactVisuals)
    {
        if (!_roseExitActive && RoseExitPrism.Visibility != Visibility.Visible)
        {
            ResetRoseExitTransforms();
            return;
        }

        _roseExitActive = false;
        _roseExitAge = 0.0;

        RoseExitPrism.Opacity = 0;
        RoseExitPrism.Visibility = Visibility.Collapsed;
        RoseExitPrism.Reset();
        ResetRoseExitTransforms();

        if (_instrumentalMix.Current <= 0.001 && _instrumentalMix.Target <= 0.001 && CompactArtGoldRim.Opacity > 0)
            CompactArtGoldRim.Opacity = 0;

        if (restoreCompactVisuals && !IsArtistIntroActive && _roseMix.Current <= 0.001 && _roseMix.Target <= 0.001)
        {
            SetOpacityIfChanged(InterludeRose, 0.0);
            SetOpacityIfChanged(RoseWings, 0.0);
            SetOpacityIfChanged(CompactArt, 1.0);
            SetOpacityIfChanged(CompactTextSlot, 1.0);
            SetOpacityIfChanged(Spectrum, 1.0);
        }
    }

    private void ResetRoseExitTransforms()
    {
        if (RoseRotate.Angle != 0.0) RoseRotate.Angle = 0.0;
        if (RoseWingsScale.ScaleX != 1.0) RoseWingsScale.ScaleX = 1.0;
        if (RoseWingsScale.ScaleY != 1.0) RoseWingsScale.ScaleY = 1.0;
        InterludeRose.SetExitSparkBoost(1.0);
        if (InterludeRose.Effect is not null) InterludeRose.Effect = null;

        if (CompactArtScale.ScaleX != 1.0) CompactArtScale.ScaleX = 1.0;
        if (CompactArtScale.ScaleY != 1.0) CompactArtScale.ScaleY = 1.0;

        if (LyricGroupScale.ScaleX != 1.0) LyricGroupScale.ScaleX = 1.0;
        if (LyricGroupScale.ScaleY != 1.0) LyricGroupScale.ScaleY = 1.0;
        if (LyricGroup.Clip is not null) LyricGroup.Clip = null;
        if (LyricGroup.Effect is not null) LyricGroup.Effect = null;

        if (SpectrumScale.ScaleX != 1.0) SpectrumScale.ScaleX = 1.0;
        if (SpectrumScale.ScaleY != 1.0) SpectrumScale.ScaleY = 1.0;
    }

    private void ApplyRose(double width, double compact)
    {
        if (_roseExitActive)
        {
            var f = RoseExitPrismView.EvaluateFrame(_roseExitAge);
            if (RoseExitPrism.Visibility != Visibility.Visible)
                RoseExitPrism.Visibility = Visibility.Visible;
            SetOpacityIfChanged(RoseExitPrism, compact);
            RoseExitPrism.UpdateState(_roseExitAge, width, _lightSurface.Current);

            // 1. 彩窗顺旋凝光并柔和散焦消隐（0.00–0.23s）
            SetOpacityIfChanged(InterludeRose, f.RoseOpacity);
            RoseScale.ScaleX = RoseScale.ScaleY = f.RoseScale;
            RoseRotate.Angle = f.RoseRotationDeg;
            InterludeRose.SetExitSparkBoost(f.RoseSparkBoost);
            if (!Skip("blur") && f.RoseOpacity > 0.004 && f.RoseBlurRadius > 0.05)
            {
                _roseExitBlur.Radius = f.RoseBlurRadius;
                if (!ReferenceEquals(InterludeRose.Effect, _roseExitBlur))
                    InterludeRose.Effect = _roseExitBlur;
            }
            else if (InterludeRose.Effect is not null)
            {
                InterludeRose.Effect = null;
            }

            // 2. 双翼星光柔和内收淡隐（0.00–0.20s）
            var splitHide = 1 - Math.Clamp(_split.Current * 4, 0, 1);
            SetOpacityIfChanged(RoseWings, compact * f.WingsOpacity * ContentLayers.Opacity * splitHide);
            RoseWingsScale.ScaleX = f.WingsScaleX;
            RoseWingsScale.ScaleY = 1.0;

            // 3. 封面随光棱抵边点亮并泛起一瞬教堂金环余晖
            SetTranslateXIfChanged(CompactArtShift, CompactArtShift.X + f.ArtOffsetX);
            SetOpacityIfChanged(CompactArt, f.ArtOpacity);
            CompactArtScale.ScaleX = CompactArtScale.ScaleY = f.ArtScale;
            if (f.ArtGoldRimOpacity > 0.005)
            {
                var gold = InstrumentalPrism.ResolveGoldForTheme(_lightSurface.Current);
                var rimBrush = new SolidColorBrush(Color.FromArgb(0xD0, gold.R, gold.G, gold.B));
                rimBrush.Freeze();
                CompactArtGoldRim.BorderBrush = rimBrush;
                SetOpacityIfChanged(CompactArtGoldRim, f.ArtGoldRimOpacity * compact);
            }
            else if (_instrumentalMix.Current <= 0.001 && CompactArtGoldRim.Opacity > 0)
            {
                CompactArtGoldRim.Opacity = 0;
            }

            // 4. 文本槽严守零重影接棒，歌词随光棱波前中心向两侧展幕 + 微缩收锐，且严格裁切在封面与频谱安全槽内
            SetOpacityIfChanged(CompactTextSlot, f.SlotOpacity);
            LyricGroupScale.ScaleX = LyricGroupScale.ScaleY = f.LyricScale;
            var (safeLeft, safeRight) = _activity is not null ? CompactSides(_activity) : (0.0, 0.0);
            var innerClearHalf = Math.Max(0.0, (width - safeLeft - safeRight - 4.0) * 0.5);
            if (f.LyricRevealFraction > 0.001 && (f.LyricRevealFraction < 0.995 || innerClearHalf < _compactTextSlotWidth * 0.49))
            {
                var slotW = LyricGroup.ActualWidth > 1.0 ? LyricGroup.ActualWidth : _compactTextSlotWidth;
                var slotH = LyricGroup.ActualHeight > 1.0 ? LyricGroup.ActualHeight : 44.0;
                var targetHalf = Math.Max(22.0, (slotW * 0.54) * f.LyricRevealFraction);
                var halfReveal = innerClearHalf > 12.0 ? Math.Min(targetHalf, innerClearHalf) : targetHalf;
                _lyricUnfurlClip.Rect = new Rect((slotW * 0.5) - halfReveal, -6.0, halfReveal * 2.0, slotH + 12.0);
                if (!ReferenceEquals(LyricGroup.Clip, _lyricUnfurlClip))
                    LyricGroup.Clip = _lyricUnfurlClip;
            }
            else if (LyricGroup.Clip is not null)
            {
                LyricGroup.Clip = null;
            }

            if (!Skip("blur") && f.SlotOpacity > 0.004 && f.LyricBlurRadius > 0.05)
            {
                _lyricUnfurlBlur.Radius = f.LyricBlurRadius;
                if (!ReferenceEquals(LyricGroup.Effect, _lyricUnfurlBlur))
                    LyricGroup.Effect = _lyricUnfurlBlur;
            }
            else if (LyricGroup.Effect is not null)
            {
                LyricGroup.Effect = null;
            }

            // 5. 右侧频谱随光棱抵右端同步起跳
            SetOpacityIfChanged(Spectrum, f.SpectrumOpacity);
            SpectrumScale.ScaleX = 1.0;
            SpectrumScale.ScaleY = f.SpectrumScaleY;
            return;
        }

        if (RoseExitPrism.Visibility == Visibility.Visible)
        {
            RoseExitPrism.Opacity = 0;
            RoseExitPrism.Visibility = Visibility.Collapsed;
            RoseExitPrism.Reset();
        }
        ResetRoseExitTransforms();

        var mix = Math.Clamp(_roseMix.Current, 0, 1);
        if (IsArtistIntroActive && mix == 0 && InterludeRose.Opacity == 0 && RoseWings.Opacity == 0) return;
        if (mix == 0 && InterludeRose.Opacity == 0 && RoseWings.Opacity == 0 && CompactTextSlot.Opacity == 1) return;
        static double Ramp(double value, double start, double end) => Math.Clamp((value - start) / (end - start), 0, 1);
        // Peek carries the latest latency-corrected sample even when no visual change
        // warranted a scheduler notification. Smoothly extrapolate between 110 ms provider ticks
        // so the rose dial rotates at native display refresh rate, snapping cleanly on pause/seek.
        var sample = _scheduler?.Peek() ?? _activity;
        if (sample?.Cue is { End: { } end } cue && cue == _activity?.Cue)
        {
            var nowMs = NowMs();
            if (_roseClockCue != cue || sample.IsPlaying != true)
            {
                _roseClockCue = cue;
                _roseClockBasePos = sample.LyricPosition;
                _roseClockLastSamplePos = sample.LyricPosition;
                _roseDisplayedPos = sample.LyricPosition;
                _roseClockBaseMs = nowMs;
            }
            else if (_roseClockLastSamplePos != sample.LyricPosition)
            {
                // 彩窗时钟锚点自校准：仅在新 SMTC 样本到达时触发；真实跳转（>600ms）立即对齐，小幅抖动（±200ms）阻尼收敛且绝不倒走回弹
                var predExtra = Math.Clamp(nowMs - _roseClockBaseMs, 0L, 400L);
                var predicted = _roseClockBasePos + TimeSpan.FromMilliseconds(predExtra);
                var driftMs = (sample.LyricPosition - predicted).TotalMilliseconds;
                if (Math.Abs(driftMs) > 600.0)
                {
                    _roseClockBasePos = sample.LyricPosition;
                    _roseDisplayedPos = sample.LyricPosition;
                }
                else
                {
                    var blended = predicted + TimeSpan.FromMilliseconds(driftMs * 0.35);
                    if (blended < _roseDisplayedPos) blended = _roseDisplayedPos;
                    _roseClockBasePos = blended;
                }
                _roseClockLastSamplePos = sample.LyricPosition;
                _roseClockBaseMs = nowMs;
            }
            var extraMs = sample.IsPlaying ? Math.Clamp(nowMs - _roseClockBaseMs, 0L, 400L) : 0L;
            var smoothPos = _roseClockBasePos + TimeSpan.FromMilliseconds(extraMs);
            if (smoothPos > end) smoothPos = end;
            if (sample.IsPlaying && smoothPos < _roseDisplayedPos) smoothPos = _roseDisplayedPos;
            _roseDisplayedPos = smoothPos;

            var span = (end - cue.Start).TotalSeconds;
            var elapsed = (smoothPos - cue.Start).TotalSeconds;
            var progress = span > 1.0 ? Ramp(elapsed, .45, span - .55) : Ramp(elapsed, 0, Math.Max(0.001, span));
            InterludeRose.SetProgress(MotionPreferences.IsReducedMotion ? Math.Floor(progress * 12) / 12 : progress);
            var pairs = (int)(progress * 5);
            if (pairs != _litWingPairs)
            {
                var dots = new GeometryGroup();
                for (var j = 0; j < 5; j++)
                {
                    var r = j < pairs ? 1.65 : .65;
                    dots.Children.Add(new EllipseGeometry(new Point(64 - 11 * j, 10), r, r));
                    dots.Children.Add(new EllipseGeometry(new Point(196 + 11 * j, 10), r, r));
                }
                dots.Freeze();
                RoseWingLights.Data = dots;
                _litWingPairs = pairs;
            }
        }
        else
        {
            _roseClockCue = null;
        }

        // 玫瑰窗盖过文本槽后立即清掉间奏前残留的旧歌词，杜绝淡出/展开/收回时闪回上一句
        if (mix >= .42 && _activity?.Cue?.End is not null && (_lyricText.Length > 0 || LyricA.RepeatCount > 1 || LyricB.RepeatCount > 1))
        {
            ClearLyricsBehindRose();
        }

        var aperture = Math.Clamp(_height.Current / RoseWindow.Diameter, .12, 1);
        var art = Ramp(mix, 0, .75);
        SetTranslateXIfChanged(CompactArtShift, CompactArtShift.X * (1 - art));
        SetOpacityIfChanged(CompactArt, 1 - Ramp(mix, .25, .75));
        SetOpacityIfChanged(Spectrum, 1 - Ramp(mix, .10, .55));
        // 严格错峰防重影：文本槽在 mix >= 0.40 时已彻底归零，玫瑰窗在 mix <= 0.44 时已彻底归零，二者永不同帧重叠
        SetOpacityIfChanged(CompactTextSlot, 1 - Ramp(mix, .00, .40));
        SetOpacityIfChanged(InterludeRose, Ramp(mix, .44, .92));
        RoseScale.ScaleX = RoseScale.ScaleY = aperture * (.5 + .5 * mix);
        var wings = Ramp(mix, .84, 1) * (1 - Ramp(width, 104, 126)) * (1 - Math.Clamp(_split.Current * 4, 0, 1));
        SetOpacityIfChanged(RoseWings, compact * wings * ContentLayers.Opacity);
    }

    private void ClearLyricsBehindRose()
    {
        FinishEcho();
        FinishKineticTitleToLyric();
        ResetLyricsForActivityChange(GetPixelsPerDip());
        LyricA.Opacity = 0;
        LyricB.Opacity = 0;
        _lyricSwap.SnapTo(1);
        _lyricDirty = false;
    }

    private void StepInstrumental(double dt)
    {
        if (_instrumentalMix.Current <= 0.001 && _instrumentalMix.Target <= 0.001) return;
        if (_activity?.IsPlaying == true && !MotionPreferences.IsReducedMotion && IsCompactLyricViewActive)
        {
            _instrumentalAge += dt;
        }
    }

    private void ApplyInstrumental(double width, double compact)
    {
        var mix = Math.Clamp(_instrumentalMix.Current, 0.0, 1.0);
        if (mix <= 0.001)
        {
            if (InstrumentalPrism.Opacity > 0)
            {
                InstrumentalPrism.Opacity = 0;
                InstrumentalPrism.UpdateState(0, 0, _compactTextSlotWidth, _lightSurface.Current, Loc.Current == UiLanguage.Zh, _activity?.AccentColor, MotionPreferences.IsReducedMotion, GetPixelsPerDip());
            }
            if (!_roseExitActive && CompactArtGoldRim.Opacity > 0)
                CompactArtGoldRim.Opacity = 0;
            // 从纯音乐退回标题或歌词态时，还原 TitleGroup 不透明度（V7-A 磁吸重组进行中时由其接管）
            if (!_kineticActive)
            {
                var hold = Math.Clamp(_titleHold.Current, 0.0, 1.0);
                SetOpacityIfChanged(TitleGroup, 1.0 - hold);
            }
            return;
        }

        static double Ramp(double value, double start, double end) => Math.Clamp((value - start) / (end - start), 0.0, 1.0);
        static double Smooth(double t) => t * t * (3.0 - (2.0 * t));

        // 标题在过渡前 36% 柔和淡出，为鎏金光轴与铭文腾出干净舞台；普通歌词层保持隐藏
        var titleOut = 1.0 - Ramp(mix, 0.0, 0.36);
        var holdNormal = Math.Clamp(_titleHold.Current, 0.0, 1.0);
        SetOpacityIfChanged(TitleGroup, (1.0 - holdNormal) * titleOut);
        SetOpacityIfChanged(LyricGroup, 0.0);

        // 封面边缘同步泛起温润教堂金晕（随深浅主题自适应）
        var beamIn = Smooth(Ramp(mix, 0.16, 0.72));
        var lightAmt = Math.Clamp(_lightSurface.Current, 0.0, 1.0);
        var gold = InstrumentalPrism.ResolveGoldForTheme(lightAmt);
        var rimBrush = new SolidColorBrush(Color.FromArgb(0xB8, gold.R, gold.G, gold.B));
        rimBrush.Freeze();
        CompactArtGoldRim.BorderBrush = rimBrush;
        SetOpacityIfChanged(CompactArtGoldRim, 0.72 * beamIn * compact);

        var availSpan = _compactTextSlotWidth;
        if (_activity is not null)
        {
            var (left, right) = CompactSides(_activity);
            availSpan = Math.Clamp(width - left - right, 80.0, _compactTextSlotWidth);
        }

        SetOpacityIfChanged(InstrumentalPrism, 1.0);
        InstrumentalPrism.UpdateState(
            mix,
            _instrumentalAge,
            availSpan,
            lightAmt,
            Loc.Current == UiLanguage.Zh,
            _activity?.AccentColor,
            MotionPreferences.IsReducedMotion,
            GetPixelsPerDip());
    }
}
