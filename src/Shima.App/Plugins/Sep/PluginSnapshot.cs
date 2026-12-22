using System.Collections.Immutable;

namespace Shima.Plugins;

internal sealed record PluginManifest(string Id, string Version, ImmutableArray<string> Slots, ImmutableArray<string> Actions);
internal sealed record PluginSnapshot(string ActivityId, long Seq, DateTimeOffset ObservedAt, int LeaseSeconds,
    string Summary, PluginRightSplit? RightSplit, ImmutableArray<PluginBlock> Blocks);
internal sealed record PluginRightSplit(string Text, string Tone, double? RingValue);
internal abstract record PluginBlock;
internal sealed record PluginHeader(string Title, string? Subtitle, string? Icon, PluginBadge? Badge) : PluginBlock;
internal sealed record PluginBadge(string Text, string Tone);
internal sealed record PluginProgress(string Label, double Value, string? ValueText, string Tone) : PluginBlock;
internal sealed record PluginText(string Content, bool Muted) : PluginBlock;
internal sealed record PluginActions(ImmutableArray<PluginAction> Items) : PluginBlock;
internal sealed record PluginAction(string Id, string Label);
internal enum PluginFreshness { Fresh, Stale, Expired }
