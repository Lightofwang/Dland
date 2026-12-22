using System.IO;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Plugins;

namespace PluginProbe;

internal static class HotkeyTests
{
    public static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("shima-hotkeys-");
        var island = new IslandWindow { Opacity = 0, ShowActivated = false };
        var peer = new IslandWindow { Opacity = 0, ShowActivated = false };
        try
        {
            var kinds = Enum.GetValues<HotkeyKind>();
            var cfg = new AppConfig { PersistencePathOverride = Path.Combine(temp.FullName, "config.json") };
            island.PrepareHotkeys(cfg);
            island.Show();
            peer.Show();
            Program.Check(kinds.Length == 7 && kinds.All(k => cfg.GetHotkey(k) is null &&
                island.HotkeyLabel(k) is null && !string.IsNullOrWhiteSpace(Hotkey.DisplayName(k))),
                "no default global shortcuts");
            island.SetActivityForTest(new IslandActivity { ProviderId = "clock", Title = "10:00", Id = "time" });
            island.SetDotMode(false);
            var settings = 0;
            var plugins = 0;
            var store = new PluginStateStore();
            store.SettingsRequested += () => plugins++;
            island.AttachPlugins(store);
            island.OpenSettingsFromHotkey = () => settings++;
            ShelfMode? requested = null;
            island.CanOpenShelfFromHotkey = mode => { requested = mode; return false; };
            HotkeyKind? fired = null;
            bool? dot = null;
            island.HotkeyFired += kind => fired = kind;
            island.DotModeChanged += enabled => dot = enabled;

            // Reserve only uncommon high function keys and send no input to the desktop.
            var choices = Enumerable.Range(13, 12).Reverse().Select(n => $"Ctrl+Alt+Shift+F{n}").ToArray();
            string Register(IslandWindow target, HotkeyKind kind) =>
                choices.First(label => target.TrySetHotkey(kind, label) is not null);
            var blocked = Register(peer, HotkeyKind.Hide);
            foreach (var kind in kinds)
            {
                var text = Register(island, kind);
                cfg.SetHotkey(kind, text);
                Program.Check(island.HotkeyLabel(kind) == text &&
                    island.TrySetHotkey(kind, blocked) is null && island.HotkeyLabel(kind) == text,
                    $"registered {kind}, external conflict preserves binding");
            }

            void Fire(HotkeyKind kind)
            {
                fired = null;
                if (!Hotkey.TryParse(cfg.GetHotkey(kind), out var mods, out var key, out _))
                    throw new InvalidOperationException("Invalid fixture binding");
                var data = (IntPtr)((key << 16) | mods);
                if (!island.DispatchHotkey(0xA101 + (int)kind, data) || fired != kind)
                    throw new InvalidOperationException($"Dispatch {kind}");
            }

            Fire(HotkeyKind.Expand);
            Program.Check(island.CurrentVisualState == IslandVisualState.Expanded, "expand action");
            Fire(HotkeyKind.Expand);
            Fire(HotkeyKind.Dot);
            Program.Check(dot == true, "dot action");
            Fire(HotkeyKind.Dot);
            Fire(HotkeyKind.Settings);
            Fire(HotkeyKind.Plugins);
            Program.Check(settings == 1 && plugins == 1, "settings and empty-plugin action");
            Fire(HotkeyKind.Hide);
            Fire(HotkeyKind.Clipboard);
            Program.Check(requested == ShelfMode.Clipboard && island.IsManuallyHidden && !island.IsShelfOpen,
                "disabled clipboard does not reveal island");
            Fire(HotkeyKind.Files);
            Program.Check(requested == ShelfMode.Files && island.IsManuallyHidden && !island.IsShelfOpen,
                "disabled file shelf does not reveal island");
            Fire(HotkeyKind.Hide);
            Program.Check(!island.IsManuallyHidden, "hidden window can restore itself");
            store.Upsert(new PluginView("sample", "Sample", "Local", null, PluginFreshness.Expired));
            Fire(HotkeyKind.Hide);
            Fire(HotkeyKind.Plugins);
            Program.Check(island.PluginCardOpen && !island.IsManuallyHidden, "plugin action reveals card");
            island.Collapse();

            var imported = new AppConfig { PersistencePathOverride = cfg.PersistencePathOverride };
            foreach (var kind in kinds) imported.SetHotkey(kind, cfg.GetHotkey(kind));
            imported.SetHotkey(HotkeyKind.Files, blocked);
            imported.SetHotkey(HotkeyKind.Plugins, cfg.ExpandHotkey);
            imported.SetHotkey(HotkeyKind.Expand, cfg.DotHotkey);
            imported.SetHotkey(HotkeyKind.Dot, cfg.ExpandHotkey);
            var warning = App.ApplyImportedHotkeys(imported, cfg, island);
            Program.Check(!string.IsNullOrWhiteSpace(warning) && imported.ExpandHotkey == cfg.DotHotkey &&
                imported.DotHotkey == cfg.ExpandHotkey && imported.GetHotkey(HotkeyKind.Files) == cfg.GetHotkey(HotkeyKind.Files) &&
                imported.GetHotkey(HotkeyKind.Plugins) == cfg.GetHotkey(HotkeyKind.Plugins) &&
                kinds.All(k => island.HotkeyLabel(k) == imported.GetHotkey(k)), "swap and per-action import rollback");
            var cleared = imported.GetHotkey(HotkeyKind.Settings)!;
            Program.Check(island.TrySetHotkey(HotkeyKind.Settings, "") == "" &&
                island.HotkeyLabel(HotkeyKind.Settings) is null && peer.TrySetHotkey(HotkeyKind.Settings, cleared) == cleared,
                "cleared shortcut is released to another window");
            island.ResetHotkeysToDefault();
            imported.ResetSection(SettingsSection.Hotkeys);
            Program.Check(kinds.All(k => island.HotkeyLabel(k) is null && imported.GetHotkey(k) is null) &&
                peer.TrySetHotkey(HotkeyKind.Dot, cfg.DotHotkey) == cfg.DotHotkey, "reset releases all bindings");
        }
        finally
        {
            island.Close();
            peer.Close();
            temp.Delete(recursive: true);
        }
    }
}
