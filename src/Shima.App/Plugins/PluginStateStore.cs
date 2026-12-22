namespace Shima.Plugins;

internal sealed record PluginView(string Id, string Name, string Source, PluginSnapshot? Snapshot,
    PluginFreshness Freshness, string? PackageDirectory = null, DateTimeOffset? LastObservedAt = null);

// Owned by the UI dispatcher. Only this projection is exposed to the island.
// A plugin never gets an IIslandProvider, scheduler weight, pin or fallback position.
internal sealed class PluginStateStore
{
    private readonly List<PluginView> _enabled = [];
    public IReadOnlyList<PluginView> Enabled => _enabled.AsReadOnly();
    public string? RightId { get; private set; }
    public PluginView? Find(string id) => _enabled.Find(view => view.Id == id);
    public event Action<string>? Changed;
    public event Action<string>? RetryRequested;
    public event Action? SettingsRequested;
    public void OpenSettings() => SettingsRequested?.Invoke();
    public void Retry(string id)
    {
        if (Find(id) is not null) RetryRequested?.Invoke(id);
    }

    public void Upsert(PluginView view)
    {
        var index = _enabled.FindIndex(item => item.Id == view.Id);
        if (index < 0) _enabled.Add(view);
        else
        {
            var old = _enabled[index];
            _enabled[index] = view;
            if (SameVisual(old, view)) return;
        }
        Changed?.Invoke(view.Id);
    }

    private static bool SameVisual(PluginView a, PluginView b)
    {
        if (a.Name != b.Name || a.Source != b.Source || a.Freshness != b.Freshness ||
            a.PackageDirectory != b.PackageDirectory) return false;
        if (a.Freshness != PluginFreshness.Fresh && a.LastObservedAt != b.LastObservedAt) return false;
        if (a.Snapshot is not { } x || b.Snapshot is not { } y) return a.Snapshot == b.Snapshot;
        return x.Summary == y.Summary && x.RightSplit == y.RightSplit && x.Blocks.SequenceEqual(y.Blocks);
    }

    public void Remove(string id)
    {
        if (_enabled.RemoveAll(view => view.Id == id) == 0) return;
        if (RightId == id) RightId = null;
        Changed?.Invoke(id);
    }

    public void SetRight(string? id)
    {
        if (id == RightId || (id is not null && Find(id) is null)) return;
        var previous = RightId;
        RightId = id;
        Changed?.Invoke((id ?? previous)!);
    }

    public void Select(string id)
    {
        if (Find(id) is not { } view || _enabled[0] == view) return;
        _enabled.Remove(view);
        _enabled.Insert(0, view);
    }
}
