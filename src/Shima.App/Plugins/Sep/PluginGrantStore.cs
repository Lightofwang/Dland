using System.IO;
using System.Text.Json;
using Shima.Core;

namespace Shima.Plugins;

internal sealed class PluginGrantStore(string? root = null)
{
    private static readonly object Sync = new();
    private readonly string _path = Path.Combine(root ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shima"), "plugin-grants.json");
    private sealed record Grant(string Source, string PackageDigest);

    public bool IsGranted(string instanceId, string source, string packageDigest)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || string.IsNullOrWhiteSpace(source) ||
            string.IsNullOrWhiteSpace(packageDigest)) return false;
        lock (Sync)
            return Read().TryGetValue(instanceId, out var grant) && grant == new Grant(source, packageDigest);
    }

    public void SetGranted(string instanceId, string source, string packageDigest, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageDigest);
        lock (Sync)
        {
            PluginLocalPath.Check(_path);
            var grants = Read();
            if (enabled) grants[instanceId] = new Grant(source, packageDigest);
            else grants.Remove(instanceId);
            AtomicFile.WriteText(_path, JsonSerializer.Serialize(grants));
        }
    }

    private Dictionary<string, Grant> Read()
    {
        try
        {
            PluginLocalPath.Check(_path);
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 64 * 1024) return [];
            return JsonSerializer.Deserialize<Dictionary<string, Grant>>(file,
                new JsonSerializerOptions { AllowDuplicateProperties = false, MaxDepth = 3 }) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
