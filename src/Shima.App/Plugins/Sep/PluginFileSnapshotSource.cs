using System.IO;
using System.Text.Json;

namespace Shima.Plugins;

internal sealed class PluginFileSnapshotSource : IDisposable
{
    private readonly string _path;
    private readonly PluginManifest _manifest;
    private readonly Action<PluginSnapshot> _onSnapshot;
    private readonly FileSystemWatcher _watcher;
    private readonly System.Threading.Timer _timer;
    private readonly object _sync = new();
    private bool _disposed;
    private bool _reading;
    private bool _dirty;

    public PluginFileSnapshotSource(string path, PluginManifest manifest, Action<PluginSnapshot> onSnapshot)
    {
        _path = Path.GetFullPath(path);
        PluginLocalPath.Check(_path);
        _manifest = manifest;
        _onSnapshot = onSnapshot;
        _watcher = new FileSystemWatcher(Path.GetDirectoryName(_path)!, Path.GetFileName(_path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };
        _timer = new System.Threading.Timer(_ => ReadOnce());
        _watcher.Created += Changed;
        _watcher.Changed += Changed;
        _watcher.Renamed += Changed;
        _watcher.Error += (_, _) => Refresh();
    }

    public void Start()
    {
        _watcher.EnableRaisingEvents = true;
        Refresh();
    }

    public void Refresh() => Schedule(0);
    private void Changed(object sender, FileSystemEventArgs args) => Schedule(75);

    private void Schedule(int delay)
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_reading) _dirty = true;
            else _timer.Change(delay, Timeout.Infinite);
        }
    }

    private void ReadOnce()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_reading)
            {
                _dirty = true;
                return;
            }
            _reading = true;
        }

        try
        {
            PluginLocalPath.Check(_path);
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > SepPayloadValidator.MaxBytes) return;
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1) return;
            var snapshot = SepPayloadValidator.ParseSnapshot(data, _manifest);
            lock (_sync)
            {
                if (_disposed) return;
            }
            _onSnapshot(snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Missing, locked, incomplete or invalid: no delivery and no lease renewal.
        }
        finally
        {
            lock (_sync)
            {
                _reading = false;
                if (!_disposed && _dirty) _timer.Change(75, Timeout.Infinite);
                _dirty = false;
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _watcher.Dispose();
        _timer.Dispose();
    }
}
