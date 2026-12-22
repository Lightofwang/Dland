using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shima.Core;

namespace Shima.Plugins;

internal enum SampleMode { Single, Dual, Missing, Stale }

// The embedded manifest is the entire, version-pinned package. Data and UI choices
// are stored separately. Only the host's explicit sample controls produce fixtures.
internal sealed class QuotaSample
{
    public const string Id = "codex-quota-sample";
    public const string Origin = "builtin:shima/codex-quota-sample";
    public const string Activity = "codex-main";
    public static string Name => Loc.Pick("Codex quota sample", "Codex 额度只读样例");
    public static string Attribution => Loc.Pick("Shima · Offline sample", "Shima · 离线样例");
    public PluginManifest Manifest { get; }
    public string Root { get; }
    public string Package { get; }
    public string SnapshotPath => Path.Combine(_data, "snapshot.json");
    private string ManifestPath => Path.Combine(Package, "shima-plugin.json");
    private string PreferencesPath => Path.Combine(_data, "display.json");
    private readonly string _data;
    private readonly byte[] _bytes;
    private readonly string _digest;
    private readonly PluginGrantStore _grants;

    public QuotaSample(string root)
    {
        Root = Path.GetFullPath(root);
        using var embedded = typeof(QuotaSample).Assembly.GetManifestResourceStream("Shima.Plugins.Sample")!;
        using var memory = new MemoryStream();
        embedded.CopyTo(memory);
        _bytes = memory.ToArray();
        Manifest = SepPayloadValidator.ParseManifest(_bytes);
        if (Manifest.Id != Id || Manifest.Version != "1.0.0") throw new InvalidDataException();
        _digest = Convert.ToHexString(SHA256.HashData(_bytes));
        _grants = new PluginGrantStore(Root);
        _data = Path.Combine(Root, "plugin-data", Id);
        Package = Path.Combine(Root, "plugins", Id, Manifest.Version);
    }

    public bool Authorized()
    {
        if (!_grants.IsGranted(Id, Origin, _digest)) return false;
        CheckPaths();
        using var file = new FileStream(ManifestPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return file.Length == _bytes.Length && Convert.ToHexString(SHA256.HashData(file)) == _digest;
    }

    private void CheckPaths()
    {
        foreach (var target in new[] { ManifestPath, SnapshotPath, PreferencesPath, Path.Combine(Root, "plugin-grants.json") })
            PluginLocalPath.Check(target);
    }

    public void Enable()
    {
        CheckPaths();
        AtomicFile.WriteText(ManifestPath, Encoding.UTF8.GetString(_bytes));
        WriteSample(SampleMode.Dual, false);
        _grants.SetGranted(Id, Origin, _digest, true);
    }

    public void Revoke() => _grants.SetGranted(Id, Origin, _digest, false);

    private sealed record Display(SampleMode Mode, bool Right);
    public (SampleMode Mode, bool Right) ReadDisplay()
    {
        if (File.Exists(PreferencesPath) && new FileInfo(PreferencesPath).Length <= 512)
        {
            try
            {
                if (JsonSerializer.Deserialize<Display>(File.ReadAllBytes(PreferencesPath)) is { } value &&
                    Enum.IsDefined(value.Mode)) return (value.Mode, value.Right);
            }
            catch (JsonException) { /* No selection is the safe default. */ }
        }
        return (SampleMode.Dual, false);
    }

    public void SaveDisplay(SampleMode mode, bool right)
    {
        CheckPaths();
        AtomicFile.WriteText(PreferencesPath, JsonSerializer.Serialize(new Display(mode, right)));
    }

    public void WriteSample(SampleMode mode, bool right)
    {
        CheckPaths();
        var now = DateTimeOffset.UtcNow;
        var observed = mode == SampleMode.Stale ? now.AddSeconds(-960) : now;
        AtomicFile.WriteText(SnapshotPath, Create(mode, now.UtcTicks, observed, Loc.IsZh));
        SaveDisplay(mode, right);
    }

    public PluginSnapshot Localize(PluginSnapshot snapshot, SampleMode mode)
    {
        // Only translate our own unmodified fixtures. A new language never renews the lease.
        PluginSnapshot Build(bool zh) => SepPayloadValidator.ParseSnapshot(
            Encoding.UTF8.GetBytes(Create(mode, snapshot.Seq, snapshot.ObservedAt, zh)), Manifest);
        var other = Build(!Loc.IsZh);
        return snapshot with { Blocks = other.Blocks } == other && snapshot.Blocks.SequenceEqual(other.Blocks)
            ? Build(Loc.IsZh) : snapshot;
    }

    private static string Create(SampleMode mode, long seq, DateTimeOffset observedAt, bool zh)
    {
        string T(string en, string cn) => zh ? cn : en;
        bool missing = mode == SampleMode.Missing;
        bool dual = mode is SampleMode.Dual or SampleMode.Stale;
        var blocks = new List<object>
        {
            new { type = "header", icon = "gauge", title = T("Codex quota", "Codex 额度"),
                subtitle = T("Read-only sample", "只读样例"),
                badge = new { text = missing ? T("Unknown", "缺失") : T("Available", "充裕"), tone = missing ? "neutral" : "ok" } }
        };
        var summary = T("5h remaining 74%", "5 小时额度剩余 74%");
        if (missing)
        {
            summary = T("No quota data", "暂无额度数据");
            blocks.Add(new { type = "text", content = summary });
        }
        else
        {
            blocks.Add(new { type = "progress_bar", label = T("5h remaining", "5 小时剩余"), value = .74,
                valueText = T("74% · Resets in 2h 18m", "74% · 2 小时 18 分后重置"), tone = "ok" });
            if (dual)
            {
                summary += T(" · 7d remaining 61%", " · 7 天剩余 61%");
                blocks.Add(new { type = "progress_bar", label = T("7d remaining", "7 天剩余"), value = .61,
                    valueText = T("61% · Mon 08:00", "61% · 周一 08:00 重置"), tone = "neutral" });
            }
        }
        blocks.Add(new { type = "text", content = T("Sample data only. No account access.", "仅展示虚构数据，未连接账户。"), muted = true });
        var payload = new Dictionary<string, object>
        {
            ["activityId"] = Activity, ["seq"] = seq, ["observedAt"] = observedAt, ["leaseSeconds"] = 900,
            ["summary"] = summary, ["card"] = new { blocks }
        };
        if (!missing) payload["rightSplit"] = new { text = "74%", tone = "ok", ringValue = .74 };
        return JsonSerializer.Serialize(payload);
    }
}
