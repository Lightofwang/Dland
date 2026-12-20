namespace Shima.Core;

/// <summary>One half of the rose dial. Reuse AudioPulse's Hann-windowed FFT, only while a dial requests frames.</summary>
internal sealed class RoseSpectrum
{
    internal const int Count = 36;
    private readonly float[][] _frames = [new float[Count], new float[Count], new float[Count]];
    private readonly double[] _average = new double[Count];
    private int _index;
    private long _requestedUntil;
    private long _publishedAt;

    internal ReadOnlySpan<float> Read()
    {
        var now = Environment.TickCount64;
        Volatile.Write(ref _requestedUntil, now + 400);
        // A stopped capture or a disconnected endpoint must never leave a frozen peak on the dial.
        return now - Volatile.Read(ref _publishedAt) <= 150
            ? _frames[Volatile.Read(ref _index)] : default;
    }

    internal void Reset()
    {
        Volatile.Write(ref _publishedAt, -1000);
        Array.Clear(_average);
        foreach (var frame in _frames) Array.Clear(frame);
    }

    internal void Update(ReadOnlySpan<double> real, ReadOnlySpan<double> imag, int sampleRate)
    {
        var now = Environment.TickCount64;
        if (now > Volatile.Read(ref _requestedUntil)) return;
        if (now - _publishedAt > 150) Reset();

        var previous = _frames[_index];
        var next = (_index + 1) % _frames.Length;
        var values = _frames[next];
        double dt = (double)real.Length / sampleRate;
        double rise = 1 - Math.Exp(-dt / .023), fall = 1 - Math.Exp(-dt / .113);
        double follow = 1 - Math.Exp(-dt / .36);
        double hz = 36, width = 27;
        int last = real.Length / 2 - 1;
        for (int i = 0; i < Count; i++)
        {
            int start = Math.Max(1, (int)(hz * dt));
            hz += width;
            width *= 1.12;
            int end = Math.Min(last, (int)(hz * dt));
            double energy = 0;
            for (int bin = start; bin <= end; bin++)
            {
                var power = real[bin] * real[bin] + imag[bin] * imag[bin];
                energy += power;
            }
            var mean = energy / Math.Max(1, end - start + 1) / (real.Length * real.Length);
            double level = 0;
            if (mean > 0 && double.IsFinite(mean))
            {
                var db = Math.Clamp((10 * Math.Log10(mean) + 88) / 76, 0, 1);
                level = Math.Clamp((db - (.31 - .007 * i)) * 1.92, 0, 1);
            }
            _average[i] += (level - _average[i]) * follow;
            double target = Math.Min(1, .64 * level + 1.18 * Math.Max(0, level - _average[i]));
            values[i] = (float)(previous[i] + (target - previous[i]) * (target > previous[i] ? rise : fall));
        }
        Volatile.Write(ref _index, next);
        Volatile.Write(ref _publishedAt, now);
    }
}
