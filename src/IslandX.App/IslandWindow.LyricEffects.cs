using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using IslandX.Core;
using IslandX.Rendering;

namespace IslandX;

public partial class IslandWindow
{
    private readonly SpringValue _roseMix = new(0, 255, 31);
    private readonly BlurEffect _echoBlur = new() { RenderingBias = RenderingBias.Performance };
    private bool _echoActive;
    private double _echoAge;
    private int _litWingPairs = -1;
    private Contracts.LyricCue? _roseClockCue;
    private TimeSpan _roseClockBasePos;
    private long _roseClockBaseMs;
    private bool LyricFxMoving => _echoActive || (_roseMix.Target > .5 && _activity?.IsPlaying == true);

    private void StartEcho(string line, string? sub, int repeat, double ppd)
    {
        _echoAge = 0;
        _echoActive = true;
        LyricIn.SetRepeat(repeat, 0);
        LyricEcho.SetText(line, sub, LyricFontSize, ppd);
        LyricEcho.SetScrollTimeForTest(LyricIn.ScrollTime);
        LyricEcho.Effect = Skip("blur") ? null : _echoBlur;
        StepEcho(0);
    }

    private void FinishEcho()
    {
        if (!_echoActive) return;
        _echoActive = false;
        LyricEcho.Opacity = 0;
        LyricEcho.Effect = null;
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
        LyricEcho.Opacity = .55 * (1 - p);
        EchoScale.ScaleX = EchoScale.ScaleY = 1 + .28 * p;
        _echoBlur.Radius = 3 * p;
        LyricEcho.AdvanceScroll(dt);
        LyricIn.SetRepeat(LyricIn.RepeatCount, Ease(_echoAge / .45, .3, 1.6, .5));
    }

    private void ApplyRose(double width, double compact)
    {
        var mix = Math.Clamp(_roseMix.Current, 0, 1);
        if (mix == 0 && InterludeRose.Opacity == 0 && RoseWings.Opacity == 0 && CompactTextSlot.Opacity == 1) return;
        static double Ramp(double value, double start, double end) => Math.Clamp((value - start) / (end - start), 0, 1);
        // Peek carries the latest latency-corrected sample even when no visual change
        // warranted a scheduler notification. Smoothly extrapolate between 110 ms provider ticks
        // so the rose dial rotates at native display refresh rate, snapping cleanly on pause/seek.
        var sample = _scheduler?.Peek() ?? _activity;
        if (sample?.Cue is { End: { } end } cue && cue == _activity?.Cue)
        {
            var nowMs = NowMs();
            if (_roseClockCue != cue || _roseClockBasePos != sample.LyricPosition || sample.IsPlaying != true)
            {
                _roseClockCue = cue;
                _roseClockBasePos = sample.LyricPosition;
                _roseClockBaseMs = nowMs;
            }
            var extraMs = sample.IsPlaying ? Math.Clamp(nowMs - _roseClockBaseMs, 0L, 400L) : 0L;
            var smoothPos = _roseClockBasePos + TimeSpan.FromMilliseconds(extraMs);
            if (smoothPos > end) smoothPos = end;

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
        ResetLyricsForActivityChange(GetPixelsPerDip());
        LyricA.Opacity = 0;
        LyricB.Opacity = 0;
        _lyricSwap.SnapTo(1);
        _lyricDirty = false;
    }
}
