namespace Shima.Plugins;

/// <summary>One tracker per authorized source. Access from the owning dispatcher.</summary>
internal sealed class PluginFreshnessTracker(TimeProvider? time = null)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private PluginSnapshot? _last;
    private long _anchor;
    private TimeSpan _initialAge;

    public bool TryAccept(PluginSnapshot snapshot)
    {
        var age = _clock.GetUtcNow() - snapshot.ObservedAt;
        if (age < TimeSpan.FromSeconds(-5) || (_last != null &&
            (_last.ActivityId != snapshot.ActivityId || snapshot.Seq <= _last.Seq ||
             snapshot.ObservedAt < _last.ObservedAt))) return false;

        // A rewritten, equally old observation must never gain time on clock rollback.
        if (snapshot.ObservedAt == _last?.ObservedAt) age = Max(age, Age);
        _last = snapshot;
        _initialAge = Max(TimeSpan.Zero, age);
        _anchor = _clock.GetTimestamp();
        return true;
    }

    public void Resume()
    {
        if (_last == null) return;
        _initialAge = Max(Age, _clock.GetUtcNow() - _last.ObservedAt);
        _anchor = _clock.GetTimestamp();
    }

    private TimeSpan Age => _initialAge + _clock.GetElapsedTime(_anchor);
    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    public PluginFreshness Freshness => Evaluate().State;
    public TimeSpan? TimeToNextTransition => Evaluate().Remaining;

    private (PluginFreshness State, TimeSpan? Remaining) Evaluate()
    {
        if (_last == null) return (PluginFreshness.Expired, null);
        var age = Age;
        var lease = TimeSpan.FromSeconds(_last.LeaseSeconds);
        if (age < lease) return (PluginFreshness.Fresh, lease - age);
        if (age < lease + lease) return (PluginFreshness.Stale, lease + lease - age);
        return (PluginFreshness.Expired, null);
    }
}
