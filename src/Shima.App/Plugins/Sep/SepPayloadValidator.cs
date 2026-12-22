using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Shima.Plugins;

internal static class SepPayloadValidator
{
    internal const int MaxBytes = 64 * 1024;

    public static PluginManifest ParseManifest(byte[] data) => Parse(data, root =>
    {
        Require(root.GetProperty("schemaVersion").GetInt32() == 1);
        var id = Text(root, "id", 32);
        Require(Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9-]{1,31}\z"));
        var version = Text(root, "version", 32);
        Require(Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+\z"));
        var runtime = root.GetProperty("runtime");
        Require(Text(runtime, "kind") == "file-snapshot" && runtime.GetProperty("dataVersion").GetInt32() == 1);
        foreach (var key in new[] { "zh", "en" })
        {
            Text(root.GetProperty("name"), key, 64);
            Text(root.GetProperty("summary"), key);
        }
        var slots = Strings(root.GetProperty("slots"));
        Require(!slots.IsEmpty && slots.All(s => s is "expanded_card" or "right_split" or "transient_notice"));
        var actions = Strings(root.GetProperty("permissions").GetProperty("actions"));
        // File snapshots are read-only. A manifest cannot grant itself actions.
        Require(actions.IsEmpty);
        return new PluginManifest(id, version, slots, actions);
    });

    public static PluginSnapshot ParseSnapshot(byte[] data, PluginManifest manifest) => Parse(data, root =>
    {
        Require(!root.TryGetProperty("compact", out _) && !root.TryGetProperty("notice", out _));
        if (root.TryGetProperty("dataVersion", out var version)) Require(version.GetInt32() == 1);
        var seq = root.GetProperty("seq").GetInt64();
        Require(seq >= 0);
        var date = Text(root, "observedAt", 40);
        Require(Regex.IsMatch(date, @"T.*(?:Z|[+-][0-9]{2}:[0-9]{2})\z"));
        var observed = root.GetProperty("observedAt").GetDateTimeOffset();
        var lease = Math.Clamp(root.GetProperty("leaseSeconds").GetInt32(), 30, 3600);
        PluginRightSplit? right = null;
        if (root.TryGetProperty("rightSplit", out var split))
        {
            Require(manifest.Slots.Contains("right_split"));
            right = new PluginRightSplit(Text(split, "text", 16), Tone(split),
                split.TryGetProperty("ringValue", out var ring) ? Fraction(ring) : null);
        }

        var blocks = ImmutableArray.CreateBuilder<PluginBlock>();
        if (root.TryGetProperty("card", out var card))
        {
            Require(manifest.Slots.Contains("expanded_card"));
            var items = card.GetProperty("blocks");
            Require(items.GetArrayLength() <= 6);
            foreach (var item in items.EnumerateArray())
            {
                Require(!item.TryGetProperty("blocks", out _));
                switch (Text(item, "type", 64))
                {
                    case "header":
                        var icon = Optional(item, "icon", 128);
                        if (icon is not (null or "gauge" or "info" or "clock") && !PluginIconLoader.IsPngPath(icon))
                            icon = null;
                        blocks.Add(new PluginHeader(Text(item, "title", 80), Optional(item, "subtitle"), icon,
                            item.TryGetProperty("badge", out var badge) ? new PluginBadge(Text(badge, "text", 24), Tone(badge)) : null));
                        break;
                    case "progress_bar":
                        blocks.Add(new PluginProgress(Text(item, "label", 80), Fraction(item.GetProperty("value")),
                            Optional(item, "valueText"), Tone(item)));
                        break;
                    case "text":
                        blocks.Add(new PluginText(Text(item, "content"),
                            item.TryGetProperty("muted", out var muted) && muted.GetBoolean()));
                        break;
                    case "actions":
                        if (manifest.Actions.Contains("invoke"))
                        {
                            foreach (var action in item.GetProperty("items").EnumerateArray())
                            {
                                if (action.ValueKind != JsonValueKind.Object ||
                                    !action.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
                                    !kind.ValueEquals("invoke") || !action.TryGetProperty("id", out var key) ||
                                    key.ValueKind != JsonValueKind.String || !key.ValueEquals("refresh")) continue;
                                blocks.Add(new PluginActions([new PluginAction("refresh", Text(action, "label", 32))]));
                                break;
                            }
                        }
                        break;
                }
            }
        }

        return new PluginSnapshot(Text(root, "activityId", 64), seq, observed, lease,
            Text(root, "summary"), right, blocks.ToImmutable());
    });

    private static T Parse<T>(byte[] data, Func<JsonElement, T> parse)
    {
        Require(data.Length is > 0 and <= MaxBytes);
        try
        {
            using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            Require(root.ValueKind == JsonValueKind.Object);
            Inspect(root);
            return parse(root);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        {
            throw new JsonException("Invalid SEP v1 field.", ex);
        }
    }

    private static void Inspect(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in node.EnumerateObject())
                {
                    Require(prop.Name.Length <= 128);
                    Inspect(prop.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray()) Inspect(item);
                break;
            case JsonValueKind.String:
                Require(node.GetString()!.Length <= 1024);
                break;
            case JsonValueKind.Number:
                Require(double.IsFinite(node.GetDouble()));
                break;
        }
    }

    private static ImmutableArray<string> Strings(JsonElement array)
    {
        var items = array.EnumerateArray().Select(item => item.GetString() ?? throw new JsonException()).ToImmutableArray();
        Require(items.Distinct().Count() == items.Length);
        return items;
    }

    private static string Text(JsonElement node, string key, int limit = 256)
    {
        var value = node.GetProperty(key).GetString() ?? throw new JsonException();
        Require(value.Length <= limit && !string.IsNullOrWhiteSpace(value) &&
            !value.Any(c => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'));
        return value;
    }

    private static string? Optional(JsonElement node, string key, int limit = 256) =>
        node.TryGetProperty(key, out _) ? Text(node, key, limit) : null;

    private static string Tone(JsonElement node) => Optional(node, "tone", 24) switch
    {
        "ok" => "ok", "warning" => "warning", "danger" => "danger", _ => "neutral"
    };

    private static double Fraction(JsonElement node)
    {
        var value = node.GetDouble();
        Require(value is >= 0 and <= 1);
        return value;
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new JsonException("Invalid SEP v1 payload.");
    }
}
