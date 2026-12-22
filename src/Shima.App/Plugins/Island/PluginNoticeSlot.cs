namespace Shima.Plugins;

/// <summary>One replaceable candidate. Charge cooldowns at display time, never when queued.</summary>
internal sealed class PluginNoticeSlot
{
    internal sealed record Notice(string InstanceId, string NoticeId, string Text, long OfferedAt);

    private Notice? _pending;
    private readonly Dictionary<string, long> _lastShown = new();
    private readonly HashSet<(string Instance, string Notice)> _seen = new();
    private readonly Queue<long> _minute = new();

    public bool Offer(string id, string noticeId, string text, long now)
    {
        if (string.IsNullOrWhiteSpace(noticeId) || string.IsNullOrWhiteSpace(text) ||
            noticeId.Length > 128 || text.Length > 256 || !Available(id, now) ||
            !_seen.Add((id, noticeId))) return false;
        _pending = new(id, noticeId, text, now);
        return true;
    }

    public Notice? Take(long now, string? viewing)
    {
        if (_pending is not { } next) return null;
        _pending = null;
        if (now - next.OfferedAt > 10_000 || next.InstanceId == viewing || !Available(next.InstanceId, now)) return null;
        _lastShown[next.InstanceId] = now;
        _minute.Enqueue(now);
        return next;
    }

    private bool Available(string id, long now)
    {
        while (_minute.TryPeek(out var oldest) && now - oldest >= 60_000) _minute.Dequeue();
        return _minute.Count < 3 && (!_lastShown.TryGetValue(id, out var last) || now - last >= 15_000);
    }

    public void ClearPending() => _pending = null;
    public void Remove(string id)
    {
        if (_pending?.InstanceId == id) ClearPending();
        _seen.RemoveWhere(key => key.Instance == id);
    }
}
