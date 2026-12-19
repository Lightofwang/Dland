using System;
using System.Windows;
using Shima.Contracts;
using Shima.Core;
using Shima.Rendering;

namespace Shima;

public partial class IslandWindow
{
    private bool _rrharilTrackMatched;
    private RrharilFrameState _rrharilLastFrame;
    private TimeSpan _rrharilClockBasePos;
    private TimeSpan _rrharilClockLastSamplePos;
    private TimeSpan _rrharilDisplayedPos;
    private long _rrharilClockBaseMs;
    private bool _rrharilClockInitialized;
    private double? _rrharilTestTimeSeconds;
    private double _rrharilEnterProgress;
    private bool _rrharilNeedsEntrySpring;

    private const double RrharilEnterFadeSeconds = 0.24;

    internal static bool IsRrharilShowTrack(IslandActivity? activity)
        => activity is not null
            && string.Equals(activity.ProviderId, MediaViewId, StringComparison.Ordinal)
            && RrharilTrackMatcher.IsPhigrosRrharil(
                activity.Title,
                activity.Subtitle,
                activity.AlbumTitle,
                activity.TrackDuration);

    private bool CanDisplayRrharilShowNow()
        => _rrharilTrackMatched
            && !_isClosed
            && !MotionPreferences.IsReducedMotion
            && !_expanded
            && !_welcomeActive
            && !_updateBannerActive
            && !_bootGreetingActive
            && _shelfMode is null
            && !_airpodsActive
            && !IsAgyQuotaCardVisible
            && !IsRecentMediaCardVisible
            && ComputeState() == IslandVisualState.Pill;

    internal bool IsRrharilShowOverrideActive => CanDisplayRrharilShowNow() && _rrharilLastFrame.IsOverrideActive;
    private bool IsRrharilShowAnimating => IsRrharilShowOverrideActive
        && (_activity?.IsPlaying == true || _rrharilTestTimeSeconds.HasValue || _rrharilEnterProgress < 0.999);

    internal bool IsRrharilShowActiveForTest => IsRrharilShowOverrideActive;
    internal RrharilFrameState RrharilFrameForTest => _rrharilLastFrame;
    internal double RrharilEnterProgressForTest => _rrharilEnterProgress;
    internal double RrharilCurrentPillHeightForTest => _height.Current;

    internal void ForceRrharilTimeForTest(double? songSeconds)
    {
        _rrharilTestTimeSeconds = songSeconds;
        if (songSeconds is { } t && _rrharilTrackMatched)
        {
            _rrharilDisplayedPos = TimeSpan.FromSeconds(Math.Max(0.0, t));
            _rrharilClockBasePos = _rrharilDisplayedPos;
            _rrharilClockInitialized = true;
            _rrharilEnterProgress = 1.0;
            _rrharilNeedsEntrySpring = false;
            _rrharilLastFrame = RrharilTrackMatcher.EvaluateFrame(t, _activity?.TrackDuration?.TotalSeconds);
            ApplyState(animate: false);
            ApplyRrharilShow(1.0);
        }
        else if (songSeconds is null)
        {
            HandleRrharilOnActivity(_activity);
            ApplyState(animate: false);
        }
    }

    private (double Width, double Height, double Radius) GetActiveRrharilPillSize()
    {
        var f = _rrharilLastFrame;
        if (!f.IsOverrideActive) return (PillMinWidth, PillHeight, PillRadius);
        var scale = f.Phase == RrharilPhase.Phrase ? f.BeatScale : 1.0;
        return (f.PillWidth * scale, f.PillHeight * scale, f.PillRadius * scale);
    }

    private void HandleRrharilOnActivity(IslandActivity? activity)
    {
        var matched = IsRrharilShowTrack(activity);
        if (!matched)
        {
            if (_rrharilTrackMatched)
            {
                _rrharilTrackMatched = false;
                _rrharilClockInitialized = false;
                _rrharilTestTimeSeconds = null;
                FinishRrharilShow(releaseFrames: true);
            }
            return;
        }

        var newlyMatched = !_rrharilTrackMatched;
        _rrharilTrackMatched = true;
        SyncRrharilClockFromSample(activity!, forceSnap: !_rrharilClockInitialized);
        var songSec = _rrharilTestTimeSeconds ?? _rrharilDisplayedPos.TotalSeconds;
        var frame = RrharilTrackMatcher.EvaluateFrame(songSec, activity!.TrackDuration?.TotalSeconds);
        var wasOverride = _rrharilLastFrame.IsOverrideActive;
        _rrharilLastFrame = frame;

        if (CanDisplayRrharilShowNow() && frame.IsOverrideActive)
        {
            if (newlyMatched || !wasOverride)
            {
                // 初次切入或由常规胶囊接管时，走平滑弹簧展开与 0.24s 交叉淡入，兼容切歌转场、零硬切闪黑
                _rrharilEnterProgress = _rrharilTestTimeSeconds.HasValue ? 1.0 : 0.0;
                _rrharilNeedsEntrySpring = !_rrharilTestTimeSeconds.HasValue;
            }
            if (frame.Phase is RrharilPhase.Title or RrharilPhase.At)
                RrharilAssets.PreloadVideoFramesAsync();

            FinishArtistIntro(reapplyState: false);
            FinishEcho();
            FinishKineticTitleToLyric();
            FinishRoseExit(restoreCompactVisuals: false);
            _roseMix.SnapTo(0);
            _instrumentalMix.SnapTo(0);
            HookRender();
        }
        else if (wasOverride)
        {
            FinishRrharilShow(releaseFrames: frame.Phase is RrharilPhase.Normal or RrharilPhase.Phi);
        }
    }

    private void SyncRrharilClockFromSample(IslandActivity sample, bool forceSnap)
    {
        if (_rrharilTestTimeSeconds.HasValue) return;
        var pos = sample.TrackPosition ?? sample.LyricPosition;
        var nowMs = NowMs();
        var rate = double.IsFinite(sample.PlaybackRate) ? Math.Clamp(sample.PlaybackRate, 0.25, 4.0) : 1.0;

        if (forceSnap || !_rrharilClockInitialized || !sample.IsPlaying)
        {
            _rrharilClockInitialized = true;
            _rrharilClockBasePos = pos;
            _rrharilClockLastSamplePos = pos;
            _rrharilDisplayedPos = pos;
            _rrharilClockBaseMs = nowMs;
            return;
        }

        if (_rrharilClockLastSamplePos != pos)
        {
            var predExtra = Math.Clamp(nowMs - _rrharilClockBaseMs, 0L, 450L);
            var predicted = _rrharilClockBasePos + TimeSpan.FromMilliseconds(predExtra * rate);
            var driftMs = (pos - predicted).TotalMilliseconds;
            if (Math.Abs(driftMs) > 300.0)
            {
                _rrharilClockBasePos = pos;
                _rrharilDisplayedPos = pos;
            }
            else
            {
                var blended = predicted + TimeSpan.FromMilliseconds(driftMs * 0.65);
                if (blended < _rrharilDisplayedPos) blended = _rrharilDisplayedPos;
                _rrharilClockBasePos = blended;
            }
            _rrharilClockLastSamplePos = pos;
            _rrharilClockBaseMs = nowMs;
        }
    }

    private void StepRrharilShow(double dt)
    {
        if (!_rrharilTrackMatched) return;

        var sample = _scheduler?.Peek() ?? _activity;
        if (sample is null || !IsRrharilShowTrack(sample))
        {
            _rrharilTrackMatched = false;
            _rrharilClockInitialized = false;
            FinishRrharilShow(releaseFrames: true);
            return;
        }

        if (!CanDisplayRrharilShowNow())
        {
            if (RrharilShow.Visibility == Visibility.Visible || RrharilGlowOverlay.Visibility == Visibility.Visible)
                FinishRrharilShow(releaseFrames: false);
            return;
        }

        SyncRrharilClockFromSample(sample, forceSnap: false);

        double songSec;
        if (_rrharilTestTimeSeconds is { } forcedSec)
        {
            songSec = forcedSec;
        }
        else if (sample.IsPlaying)
        {
            var rate = double.IsFinite(sample.PlaybackRate) ? Math.Clamp(sample.PlaybackRate, 0.25, 4.0) : 1.0;
            var extraMs = Math.Clamp(NowMs() - _rrharilClockBaseMs, 0L, 650L);
            var smooth = _rrharilClockBasePos + TimeSpan.FromMilliseconds(extraMs * rate);
            if (smooth < _rrharilDisplayedPos) smooth = _rrharilDisplayedPos;
            _rrharilDisplayedPos = smooth;
            songSec = smooth.TotalSeconds;
        }
        else
        {
            songSec = _rrharilDisplayedPos.TotalSeconds;
        }

        var prevPhase = _rrharilLastFrame.Phase;
        var prevOverride = _rrharilLastFrame.IsOverrideActive;
        var frame = RrharilTrackMatcher.EvaluateFrame(songSec, sample.TrackDuration?.TotalSeconds);
        _rrharilLastFrame = frame;

        if (!frame.IsOverrideActive)
        {
            if (prevOverride)
            {
                FinishRrharilShow(releaseFrames: true);
                ApplyState(animate: true);
            }
            return;
        }

        if (!prevOverride)
        {
            _rrharilEnterProgress = _rrharilTestTimeSeconds.HasValue ? 1.0 : 0.0;
            _rrharilNeedsEntrySpring = !_rrharilTestTimeSeconds.HasValue;
        }

        if (frame.Phase is RrharilPhase.Title or RrharilPhase.At)
            RrharilAssets.PreloadVideoFramesAsync();

        if (!prevOverride || prevPhase != frame.Phase)
        {
            if (prevPhase == RrharilPhase.Phrase && frame.Phase != RrharilPhase.Phrase)
                RrharilAssets.ReleaseVideoFrames();
            ApplyState(animate: true);
        }

        if (!_rrharilTestTimeSeconds.HasValue && _rrharilEnterProgress < 1.0 && dt > 0.0)
            _rrharilEnterProgress = Math.Min(1.0, _rrharilEnterProgress + (dt / RrharilEnterFadeSeconds));

        var (tw, th, tr) = GetActiveRrharilPillSize();
        var maxCap = PillMaxWidth;
        if (_split.Target > 0.01)
        {
            var winHalf = (CurrentWindowWidth / 2.0) - 8.0;
            maxCap = Math.Min(maxCap, Math.Max(PillMinWidth, (winHalf - SplitGap - Math.Max(SplitDotSize, _splitWidth.Target)) * 2.0));
        }
        var clampedW = Math.Min(tw, maxCap);

        // 进场阶段（Clock / Phi 从常规 40px 胶囊展开时）保留弹簧平滑过渡，不再首帧 SnapTo 硬撑导致切歌快照悬空；
        // 进入精确曲线阶段（Title/At 右滑平行与 Phrase 32 拍律动）且进场弹簧收敛后，再逐帧锁定曲线尺寸。
        var isCurveDrivenPhase = frame.Phase is RrharilPhase.Title or RrharilPhase.At or RrharilPhase.Phrase;
        if (_rrharilNeedsEntrySpring)
        {
            _width.SetTarget(clampedW);
            _height.SetTarget(th);
            _radius.SetTarget(tr);
            if (Math.Abs(_width.Current - clampedW) < 1.0
                && Math.Abs(_height.Current - th) < 0.8
                && Math.Abs(_radius.Current - tr) < 0.8)
            {
                _rrharilNeedsEntrySpring = false;
            }
        }
        else if (isCurveDrivenPhase || _rrharilTestTimeSeconds.HasValue)
        {
            _width.SnapTo(clampedW);
            _height.SnapTo(th);
            _radius.SnapTo(tr);
        }
        else
        {
            _width.SetTarget(clampedW);
            _height.SetTarget(th);
            _radius.SetTarget(tr);
        }
    }

    private void ApplyRrharilShow(double compact)
    {
        if (!IsRrharilShowOverrideActive || compact <= 0.01)
        {
            if (RrharilShow.Visibility == Visibility.Visible)
            {
                RrharilShow.Opacity = 0;
                RrharilShow.Visibility = Visibility.Collapsed;
                RrharilShow.Reset();
            }
            if (RrharilGlowOverlay.Visibility == Visibility.Visible)
            {
                RrharilGlowOverlay.Opacity = 0;
                RrharilGlowOverlay.Visibility = Visibility.Collapsed;
                RrharilGlowOverlay.Reset();
            }
            if (RrharilShowScale.ScaleX != 1.0) RrharilShowScale.ScaleX = 1.0;
            if (RrharilShowScale.ScaleY != 1.0) RrharilShowScale.ScaleY = 1.0;
            return;
        }

        var f = _rrharilLastFrame;
        var enterAlpha = RrharilTrackMatcher.SmoothStep(_rrharilEnterProgress);
        if (RrharilShow.Visibility != Visibility.Visible)
            RrharilShow.Visibility = Visibility.Visible;
        SetOpacityIfChanged(RrharilShow, compact * enterAlpha);

        var sc = f.Phase == RrharilPhase.Phrase ? f.BeatScale : 1.0;
        if (Math.Abs(RrharilShowScale.ScaleX - sc) > 1e-4)
        {
            RrharilShowScale.ScaleX = sc;
            RrharilShowScale.ScaleY = sc;
        }

        RrharilShow.UpdateState(f, _lightSurface.Current, GetPixelsPerDip(), _activity?.Artwork);

        if (f.Phase == RrharilPhase.Phrase)
        {
            if (RrharilGlowOverlay.Visibility != Visibility.Visible)
                RrharilGlowOverlay.Visibility = Visibility.Visible;
            var splitHide = 1.0 - Math.Clamp(_split.Current * 4.0, 0.0, 1.0);
            SetOpacityIfChanged(RrharilGlowOverlay, compact * enterAlpha * ContentLayers.Opacity * splitHide);
            RrharilGlowOverlay.UpdateState(f.PhraseAge, f.BeatScale, 0.0);
        }
        else if (RrharilGlowOverlay.Visibility == Visibility.Visible)
        {
            RrharilGlowOverlay.Opacity = 0;
            RrharilGlowOverlay.Visibility = Visibility.Collapsed;
            RrharilGlowOverlay.Reset();
        }

        // 进场期常规胶囊元素与 RrharilShow 交叉淡出；发光台词末尾 0.55s（9.45..10.0s）平滑淡入回常规态
        var exitNormal = f.Phase == RrharilPhase.Phrase ? f.NormalFadeIn : 0.0;
        var normalOpacity = Math.Max(1.0 - enterAlpha, exitNormal);
        SetOpacityIfChanged(CompactArt, normalOpacity);
        SetOpacityIfChanged(CompactTextSlot, normalOpacity);
        SetOpacityIfChanged(Spectrum, normalOpacity);
    }

    private void FinishRrharilShow(bool releaseFrames)
    {
        _rrharilLastFrame = default;
        _rrharilEnterProgress = 0.0;
        _rrharilNeedsEntrySpring = false;
        if (RrharilShow.Visibility == Visibility.Visible)
        {
            RrharilShow.Opacity = 0;
            RrharilShow.Visibility = Visibility.Collapsed;
            RrharilShow.Reset();
        }
        if (RrharilGlowOverlay.Visibility == Visibility.Visible)
        {
            RrharilGlowOverlay.Opacity = 0;
            RrharilGlowOverlay.Visibility = Visibility.Collapsed;
            RrharilGlowOverlay.Reset();
        }
        if (RrharilShowScale.ScaleX != 1.0) RrharilShowScale.ScaleX = 1.0;
        if (RrharilShowScale.ScaleY != 1.0) RrharilShowScale.ScaleY = 1.0;

        if (!IsArtistIntroActive && _roseMix.Current <= 0.001 && _roseMix.Target <= 0.001)
        {
            SetOpacityIfChanged(CompactArt, 1.0);
            SetOpacityIfChanged(CompactTextSlot, 1.0);
            SetOpacityIfChanged(Spectrum, 1.0);
        }

        if (releaseFrames)
            RrharilAssets.ReleaseVideoFrames();
    }
}
