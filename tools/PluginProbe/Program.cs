using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Core;
using Shima.Plugins;

namespace PluginProbe;

internal static class Program
{
    private static string? _shots;

    [STAThread]
    public static int Main(string[] args)
    {
        AppConfig.BlockDefaultPathWritesForTests = true;
        var root = Path.Combine(Path.GetTempPath(), "Shima-PluginProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
        if (args is ["--shots", var directory])
        {
            _shots = Path.GetFullPath(directory);
            Directory.CreateDirectory(_shots);
        }
        try
        {
            Loc.SetLanguage(UiLanguage.Zh);
            SepTests.Run();
            Integration(root);
            IslandTests.Run();
            HotkeyTests.Run();
            SettingsTests.Run(root);
            Console.WriteLine("PASS Wave 1 · SEP / host / island / settings");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL " + error);
            return 1;
        }
        finally
        {
            app.Shutdown();
            Directory.Delete(root, true);
        }
    }

    internal static void Save(FrameworkElement root, string name)
    {
        if (_shots is null) return;
        root.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 2),
            (int)Math.Ceiling(root.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        image.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(_shots, name + ".png"));
        png.Save(file);
    }

    internal static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    internal static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    internal static void Until(Func<bool> ready, string label, int milliseconds = 5000)
    {
        var watch = Stopwatch.StartNew();
        do
        {
            Drain();
            if (ready()) { Check(true, label); return; }
            Thread.Sleep(12);
        } while (watch.ElapsedMilliseconds < milliseconds);
        throw new TimeoutException(label);
    }

    private static void Integration(string root)
    {
        var cfg = new AppConfig
        {
            Latitude = 12.3, Longitude = 54.3, WeatherRegion = "fixture", WeatherEnabled = true,
            PersistencePathOverride = Path.Combine(root, "config.json")
        };
        var legacyFile = Path.Combine(root, "legacy.json");
        File.WriteAllText(legacyFile, """{"ToolbarHiddenItems":["power"],"ExpandHotkey":"Ctrl+Alt+H"}""");
        var legacy = AppConfig.LoadFromFile(legacyFile);
        legacy.PersistencePathOverride = legacyFile;
        Check(legacy.IsToolbarItemHidden("plugins") && legacy.IsToolbarItemHidden("power") &&
            legacy.GetHotkey(HotkeyKind.Expand) == "Ctrl+Alt+H" && legacy.GetHotkey(HotkeyKind.Dot) == null,
            "Existing profile keeps manual bindings and hidden entries, defaults plugins off");
        Check(legacy.SetToolbarItemVisible("plugins", true) && legacy.TrySave(out _), "Show plugins explicitly");
        var restored = AppConfig.LoadFromFile(legacyFile);
        Check(!restored.IsToolbarItemHidden("plugins") && restored.IsToolbarItemHidden("power"), "Explicit visibility persists");
        restored.ResetToolbarPreferences();
        Check(restored.ToolbarHiddenItems.SequenceEqual(["plugins"]), "Reset layout hides only plugins");
        var kinds = Enum.GetValues<HotkeyKind>();
        Check(kinds.Length == 7 && kinds.All(kind => cfg.GetHotkey(kind) == null), "All seven shortcuts start unassigned");
        foreach (var kind in kinds) restored.SetHotkey(kind, $"Ctrl+Alt+F{(int)kind + 1}");
        var reimported = new AppConfig();
        Check(reimported.TryImportFromJson(restored.ExportToJson(), out _) &&
            kinds.All(kind => reimported.GetHotkey(kind) == restored.GetHotkey(kind)), "Seven bindings round trip");
        Check(reimported.TryImportFromJson("""{"PluginsHotkey":null}""", out _) &&
            reimported.PluginsHotkey == null && reimported.FilesHotkey == restored.FilesHotkey, "Partial import clears only the requested binding");
        reimported.ResetSection(SettingsSection.Modules);
        Check(reimported.SettingsHotkey == restored.SettingsHotkey, "Reset switches preserves shortcuts");
        reimported.ResetSection(SettingsSection.Hotkeys);
        Check(kinds.All(kind => reimported.GetHotkey(kind) == null), "Reset shortcuts clears all seven");
        Check(restored.TryImportFromJson(reimported.ExportToJson(), out _) && kinds.All(kind => restored.GetHotkey(kind) == null),
            "Restoring an unbound profile removes existing shortcuts");
        using var host = new PluginHost(Dispatcher.CurrentDispatcher, root);
        host.Start();
        cfg.ResetSection(SettingsSection.Modules);
        Check(cfg.Latitude == 12.3 && cfg.Longitude == 54.3 && cfg.WeatherRegion == "fixture" &&
            !cfg.WeatherEnabled && !host.Enabled, "Module reset preserves location and grants nothing");
        cfg.ToolbarOrder = ["plugins", "foreign:private", "clock"];
        cfg.ToolbarHiddenItems = ["foreign:private", "plugins"];
        cfg.Providers[QuotaSample.Id] = true;
        var share = Path.Combine(root, "share.json");
        Check(cfg.TryExportShareableToFile(share, out _), "Shareable export");
        var text = File.ReadAllText(share);
        Check(!text.Contains("foreign") && !text.Contains(QuotaSample.Id) && !text.Contains("fixture") &&
            text.Split("\"plugins\"").Length == 3, "Both toolbar arrays filtered, built-ins preserved");
        cfg.Providers.Clear();
        host.SetEnabled(true);
        var store = host.Store;
        PluginView? View() => store.Find(QuotaSample.Id);
        Until(() => View()?.Snapshot?.Blocks.OfType<PluginProgress>().Count() == 2, "Double window from atomic file");
        host.ChooseRight(QuotaSample.Id);
        Check(store.RightId == QuotaSample.Id, "Explicit right selection");
        using (var second = new PluginHost(Dispatcher.CurrentDispatcher, root))
        {
            second.Start();
            Until(() => second.Store.RightId == QuotaSample.Id && second.Store.Enabled.Single().Snapshot is not null,
                "Restart restores permission and one slot");
        }
        host.SetDesktopSuspended(true);
        var observed = View()!.LastObservedAt;
        host.SetDesktopSuspended(false);
        Loc.SetLanguage(UiLanguage.En);
        Check(View()!.Snapshot!.Summary.Contains("remaining") && View()!.LastObservedAt == observed,
            "Resume / language switch do not renew lease");
        Loc.SetLanguage(UiLanguage.Zh);
        host.ShowSample(SampleMode.Single);
        Until(() => View()?.Snapshot?.Blocks.OfType<PluginProgress>().Count() == 1, "Single window");
        var single = View()!.Snapshot!;
        var file = new QuotaSample(root).SnapshotPath;
        var valid = File.ReadAllText(file);
        var changes = 0;
        store.Changed += _ => changes++;
        AtomicFile.WriteText(file, valid.Replace(single.Seq.ToString(), (single.Seq + 1).ToString()));
        Until(() => View()?.Snapshot?.Seq == single.Seq + 1, "Renew unchanged snapshot");
        Check(changes == 0, "No visual replay");
        AtomicFile.WriteText(file, valid.Replace(QuotaSample.Activity, "forged")
            .Replace(single.Seq.ToString(), (single.Seq + 2).ToString()));
        var pause = Stopwatch.StartNew();
        while (pause.ElapsedMilliseconds < 250) { Drain(); Thread.Sleep(10); }
        Check(View()!.Snapshot!.Seq == single.Seq + 1 && changes == 0, "Single activity binding");
        host.ShowSample(SampleMode.Missing);
        Until(() => View()?.Snapshot is { RightSplit: null } snapshot && !snapshot.Blocks.OfType<PluginProgress>().Any(),
            "Missing clears old percentages");
        host.ShowSample(SampleMode.Stale);
        Until(() => View() is { Freshness: PluginFreshness.Stale, Snapshot: not null }, "Stale fixture");
        var backup = Path.Combine(root, "backup.json");
        Check(cfg.TryExportToFile(backup, out _) && !File.ReadAllText(backup).Contains(QuotaSample.Id),
            "Normal backup excludes sample and grant");
        File.Delete(Path.Combine(root, "plugin-grants.json"));
        Until(() => !host.Enabled && store.RightId is null && View() is null, "Lost grant immediately stops source");
        Check(cfg.TryImportFromJson(File.ReadAllText(backup), out _) && !host.Enabled,
            "Restoring settings cannot grant permission");
        var lost = new QuotaSample(Path.Combine(root, "missing folder 目录"));
        lost.Enable();
        Directory.Delete(Path.GetDirectoryName(lost.SnapshotPath)!, recursive: true);
        using (var missing = new PluginHost(Dispatcher.CurrentDispatcher, lost.Root))
        {
            missing.Start();
            Check(!missing.Enabled && missing.StorageError && missing.Store.Enabled.Count == 0,
                "Missing data directory cannot abort startup");
            missing.SetEnabled(true);
            Until(() => missing.Store.Enabled.FirstOrDefault()?.Snapshot != null, "User can re-enable after directory loss");
        }
        host.SetEnabled(true);
        host.ShowSample(SampleMode.Single);
        host.SetEnabled(false);
        Drain();
        Check(!host.Enabled && View() is null, "Pending read cannot revive disabled sample");
    }
}
