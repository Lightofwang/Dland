using System.Windows;
using System.Windows.Media;
using Shima.Contracts;
using Shima.Core;

namespace Shima.Rendering;

internal enum RoseVariant { Vesper, Polaris, Solstice, Wisteria, Lotus, Cathedral }

/// <summary>
/// Selection follows a media cue, not an animation's lifetime. Returning from a
/// notification or expanded view must not re-roll the same interlude.
/// </summary>
internal sealed class RoseSelection
{
    private readonly record struct Segment(string Id, string Title, string? Artist, TimeSpan Start, TimeSpan End);
    private static readonly RoseVariant[] Choices = Enum.GetValues<RoseVariant>();
    private Segment? _current;
    private readonly Random _random;

    internal RoseSelection(Random random) => _random = random;
    internal RoseVariant Selected { get; private set; }

    internal bool Observe(IslandActivity? activity)
    {
        if (activity is not null && activity.ProviderId != "media") return false;
        if (activity?.Cue is not { End: { } end } cue)
        {
            _current = null;
            return false;
        }

        var key = new Segment(activity.Id, activity.Title, activity.Subtitle, cue.Start, end);
        if (_current == key) return false;
        _current = key;
        Selected = Choices[_random.Next(Choices.Length)];
        return true;
    }
}

/// <summary>六款间奏彩窗共用歌曲进度、103 DIP 外框和原有退场时钟。</summary>
internal sealed class RoseWindow : FrameworkElement
{
    internal const double Diameter = 103;
    private double _exitSparkBoost = 1.0;
    internal double Progress { get; private set; }
    internal RoseVariant Variant { get; private set; }
    internal double ExitSparkBoostForTest => _exitSparkBoost;

    internal void Select(RoseVariant variant)
    {
        if (Variant == variant) return;
        Variant = variant;
        InvalidateVisual();
    }

    internal void SetProgress(double value)
    {
        var p = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        if (p == Progress || (p is > 0 and < 1 && Math.Abs(p - Progress) < .00004)) return;
        Progress = p;
        InvalidateVisual();
    }

    private readonly float[] _bands = new float[RoseSpectrum.Count];
    private bool _hasSpectrum;

    internal void SetSpectrum(ReadOnlySpan<float> values)
    {
        if (values.Length != _bands.Length)
        {
            if (!_hasSpectrum) return;
            _hasSpectrum = false;
            Array.Clear(_bands);
        }
        else
        {
            if (values.SequenceEqual(_bands)) return;
            values.CopyTo(_bands);
            _hasSpectrum = true;
        }
        InvalidateVisual();
    }

    internal void SetExitSparkBoost(double boost)
    {
        var clamped = Math.Clamp(boost, 1.0, 2.2);
        if (clamped == _exitSparkBoost || (clamped > 1 && Math.Abs(clamped - _exitSparkBoost) < .005)) return;
        _exitSparkBoost = clamped;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(ActualWidth / 2, ActualHeight / 2));
        RoseGlass.For(Variant).Draw(dc, Progress, _exitSparkBoost, _hasSpectrum ? _bands : default);
        dc.Pop();
    }
}
