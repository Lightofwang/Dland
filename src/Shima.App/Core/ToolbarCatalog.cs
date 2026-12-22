using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace Shima;

public partial class App
{
    // One list controls the island, settings (including preview bridges), and shareable IDs.
    internal static class ToolbarCatalog
    {
        private sealed record Entry(string Id, string Glyph, Func<AppConfig, Func<string, bool>, bool> Enabled,
            Func<string> Title, Func<App, IslandWindow, Func<IslandActivity?>?> Build,
            Func<IslandWindow, Action>? Panel = null);

        private static readonly Entry[] Items =
        [
            new(MediaProviderId, "\uE8D6", (c, _) => c.MediaEnabled,
                () => Loc.Island.ViewNowPlaying, (_, _) => () => null),
            new("weather", "\uE753", (c, _) => c.WeatherEnabled,
                () => Loc.Island.ViewRain, (app, _) => app._weather is { } w ? w.Peek : null),
            new("clock", "\uE823", (_, _) => true, () => Loc.Island.ViewClock, (_, _) => () => null),
            new("power", "\uE83E", (_, enabled) => enabled("power"),
                () => Loc.Island.ViewBattery, (app, _) => app._power is { } p ? p.BuildPeek : null),
            new(AgyQuotaProvider.ProviderKey, "\uE9D9", (_, enabled) => enabled(AgyQuotaProvider.ProviderKey),
                () => Loc.Island.ViewAgyQuota, (app, _) => app._agyQuota is { } a ? a.BuildPeek : null),
            new("shelf:clipboard", "\uE8C8", (c, enabled) => c.ShelfEnabled && enabled("clipboard"),
                () => Loc.Island.ViewClipboard, (_, _) => () => null, w => () => w.OpenShelf(ShelfMode.Clipboard)),
            new("shelf:files", "\uE8B7", (c, _) => c.ShelfEnabled,
                () => Loc.Island.ViewFiles, (_, _) => () => null, w => () => w.OpenShelf(ShelfMode.Files)),
            new("plugins", "\uE74C", (_, _) => true, () => Loc.ToolbarItemLabel("plugins"),
                (_, _) => () => null, w => w.OpenPluginCard),
        ];

        internal static readonly IReadOnlyList<string> Ids = Array.AsReadOnly(Items.Select(item => item.Id).ToArray());
        private static readonly Dictionary<string, Entry> ById = Items.ToDictionary(item => item.Id);

        internal static string LocalizedTitle(IslandView view) =>
            ById.TryGetValue(view.ProviderId, out var item) ? item.Title() : view.Label;

        internal static IReadOnlyList<string> Visible(AppConfig config, Func<string, bool> enabled) =>
            config.ApplyToolbarPreferences(Items.Where(i => i.Enabled(config, enabled)).Select(i => i.Id).ToArray());

        internal static IReadOnlyList<ToolbarItemOption> Options(AppConfig config, Func<string, bool> enabled) =>
            config.ApplyToolbarPreferences(Ids, includeHidden: true)
                .Select(id => new ToolbarItemOption(id, Loc.ToolbarItemLabel(id), ById[id].Glyph,
                    ById[id].Enabled(config, enabled), !config.IsToolbarItemHidden(id))).ToArray();

        internal static IReadOnlyList<IslandView> Views(App app, IslandWindow island, IReadOnlyList<string> ids)
        {
            var views = new List<IslandView>(ids.Count);
            foreach (var id in ids)
            {
                var item = ById[id];
                if (item.Build(app, island) is { } build)
                    views.Add(new IslandView(item.Glyph, item.Title(), id, build, item.Panel?.Invoke(island)));
            }
            return views;
        }
    }
}
