using System.IO;
using System.Windows.Threading;
using Shima.Core;

namespace Shima.Plugins;

// Wave 1 accepts one pinned, read-only sample. Nothing in AppConfig can start a source.
internal sealed class PluginHost : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _expiry;
    private readonly QuotaSample _sample;
    private PluginFileSnapshotSource? _source;
    private FileSystemWatcher? _grantWatcher, _packageWatcher;
    private PluginFreshnessTracker _tracker = new();
    private PluginSnapshot? _latest;
    private int _generation;
    private bool _disposed;
    private bool _suspended;
    public PluginStateStore Store { get; } = new();
    public SampleMode Mode { get; private set; } = SampleMode.Dual;
    public bool Enabled => _source is not null;
    public bool StorageError { get; private set; }
    public event Action? Updated;

    public PluginHost(Dispatcher dispatcher, string? root = null)
    {
        _dispatcher = dispatcher;
        _sample = new QuotaSample(root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shima"));
        _expiry = new DispatcherTimer(DispatcherPriority.Normal, dispatcher);
        _expiry.Tick += (_, _) => Publish();
        Store.RetryRequested += _ => _source?.Refresh();
        Loc.Changed += LanguageChanged;
    }

    private void LanguageChanged(UiLanguage _) => Publish();
    public void Start() => Run(() =>
    {
        if (_sample.Authorized()) Attach();
    });

    public void SetEnabled(bool enabled) => Run(() =>
    {
        if (enabled == Enabled) return;
        if (enabled)
        {
            _sample.Enable();
            Attach();
        }
        else
        {
            Stop();
            _sample.Revoke();
        }
    });

    public void ChooseRight(string? id) => Run(() =>
    {
        if (!CheckAuthorization() || (id is not null && Store.Find(id) is null)) return;
        _sample.SaveDisplay(Mode, id == QuotaSample.Id);
        Store.SetRight(id);
    });

    public void ShowSample(SampleMode mode) => Run(() =>
    {
        if (!CheckAuthorization() || !Enum.IsDefined(mode)) return;
        // Selecting a fixture explicitly switches the source baseline (including a backdated sample).
        _sample.WriteSample(mode, Store.RightId == QuotaSample.Id);
        Attach();
    });

    private void Attach()
    {
        DisconnectSource();
        if (!Directory.Exists(Path.GetDirectoryName(_sample.SnapshotPath)))
            throw new DirectoryNotFoundException("Plugin data folder is unavailable.");
        var session = _generation;
        var (mode, right) = _sample.ReadDisplay();
        Mode = mode;
        _source = new PluginFileSnapshotSource(_sample.SnapshotPath, _sample.Manifest, snapshot =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (session != _generation || snapshot.ActivityId != QuotaSample.Activity ||
                    !CheckAuthorization() || !_tracker.TryAccept(snapshot)) return;
                _latest = snapshot;
                Publish();
            }, DispatcherPriority.Background);
        });
        _grantWatcher = Watch(_sample.Root, "plugin-grants.json");
        _packageWatcher = Watch(_sample.Package, "shima-plugin.json");
        if (!CheckAuthorization()) return;
        _source.Start();
        Publish();
        Store.SetRight(right ? QuotaSample.Id : null);
    }

    private FileSystemWatcher Watch(string directory, string name)
    {
        var watcher = new FileSystemWatcher(directory, name);
        void Check() => _dispatcher.BeginInvoke(() => { CheckAuthorization(); });
        watcher.Created += (_, _) => Check();
        watcher.Changed += (_, _) => Check();
        watcher.Deleted += (_, _) => Check();
        watcher.Renamed += (_, _) => Check();
        watcher.Error += (_, _) => Check();
        try
        {
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    private bool CheckAuthorization()
    {
        if (!Enabled) return false;
        try
        {
            if (_sample.Authorized()) return true;
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { StorageError = true; }
        Stop();
        Updated?.Invoke();
        return false;
    }

    public void SetDesktopSuspended(bool suspended)
    {
        _suspended = suspended;
        _expiry.Stop();
        if (suspended || !CheckAuthorization()) return;
        _tracker.Resume();
        Publish();
        _source?.Refresh();
    }

    private void Publish()
    {
        _expiry.Stop();
        if (!Enabled) return;
        var remaining = _tracker.TimeToNextTransition;
        var state = _tracker.Freshness;
        var visible = state != PluginFreshness.Expired && _latest is not null
            ? _sample.Localize(_latest, Mode) : null;
        Store.Upsert(new PluginView(QuotaSample.Id, QuotaSample.Name, QuotaSample.Attribution,
            visible, state, _sample.Package, _latest?.ObservedAt));
        if (!_suspended && remaining.HasValue)
        {
            _expiry.Interval = remaining.Value + TimeSpan.FromMilliseconds(1);
            _expiry.Start();
        }
        Updated?.Invoke();
    }

    private void Run(Action change)
    {
        _dispatcher.VerifyAccess();
        if (_disposed) return;
        StorageError = false;
        try { change(); }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            Stop();
            StorageError = true;
            Diag.Log($"[plugins] Storage: {ex.GetType().Name}");
        }
        Updated?.Invoke();
    }

    private static bool IsStorageFailure(Exception ex) =>
        // FileSystemWatcher throws ArgumentException if its folder disappears during construction.
        ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException;

    private void DisconnectSource()
    {
        ++_generation;
        _expiry.Stop();
        _source?.Dispose();
        _grantWatcher?.Dispose();
        _packageWatcher?.Dispose();
        _source = null;
        _grantWatcher = _packageWatcher = null;
        _latest = null;
        _tracker = new PluginFreshnessTracker();
    }

    private void Stop()
    {
        DisconnectSource();
        Store.Remove(QuotaSample.Id);
    }

    public void Dispose()
    {
        _disposed = true;
        Loc.Changed -= LanguageChanged;
        Stop();
        Updated = null;
    }
}
