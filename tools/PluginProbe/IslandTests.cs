using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Plugins;

namespace PluginProbe;

internal static class IslandTests
{
    private sealed class Source(string id) : IIslandProvider
    {
        public string Id => id;
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException($"Island: {name}");
        Console.WriteLine($"PASS Island: {name}");
    }

    private static PluginView Sample(string id, long seq, double value) =>
        new(id, "Sample", "Fixture", new PluginSnapshot("demo", seq, DateTimeOffset.UtcNow, 900, "Sample",
            new PluginRightSplit($"{value:P0}", "ok", value),
            [new PluginProgress("Remaining", value, null, "ok")]), PluginFreshness.Fresh);

    private static void CaptureSample(IslandWindow island, PluginStateStore store)
    {
        var root = Directory.CreateTempSubdirectory("shima-card-");
        var original = Loc.Current;
        try
        {
            Loc.SetLanguage(UiLanguage.Zh, notify: false);
            var sample = new QuotaSample(root.FullName);
            sample.Enable();
            var snapshot = SepPayloadValidator.ParseSnapshot(File.ReadAllBytes(sample.SnapshotPath), sample.Manifest);
            store.Upsert(new PluginView(QuotaSample.Id, QuotaSample.Name, QuotaSample.Attribution,
                snapshot, PluginFreshness.Fresh, sample.Package));
            island.SetLightSurfaceForTest(false, immediate: true);
            store.SetRight(QuotaSample.Id);
            Capture("island-split", true);
            Check(island.PluginSplitShown && island.PluginSplitText.Text == "74%" &&
                island.PluginSplit.Opacity > 0.99, "real sample right split");

            island.OpenPluginCard();
            Capture("island-dual-dark", true);
            Check(island.PluginContent.Opacity > 0.99 && island.PluginContent.ActualHeight > 100,
                "measured dual window sample");
            island.SetLightSurfaceForTest(true, immediate: true);
            Capture("island-dual-light", false);
            island.Collapse();
            Capture("island-split-light", true);
        }
        finally
        {
            store.Remove(QuotaSample.Id);
            Loc.SetLanguage(original, notify: false);
            root.Delete(recursive: true);
        }

        void Capture(string name, bool transition)
        {
            var frames = 0;
            while (island.IsRenderHooked && frames < 360)
            {
                island.StepRenderFrameForTest(1d / 120);
                frames++;
            }
            island.UpdateLayout();
            Check(!island.IsRenderHooked && (!transition || frames > 0),
                $"{name}: render detached after {frames} simulated frames");
            Program.Save(island.IslandBody, name);
        }
    }

    public static void Run()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources["IconFont"] ??= new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        app.Resources["UiFont"] ??= new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
        using var scheduler = new ActivityScheduler();
        var clock = new Source("clock");
        var media = new Source("media");
        scheduler.Register(clock);
        scheduler.Register(media);
        var store = new PluginStateStore();
        var island = new IslandWindow { ShowActivated = false, Opacity = 0 };
        try
        {
            island.BindScheduler(scheduler);
            island.AttachPlugins(store);
            island.Show();
            island.SetAgyRunningForTest(false);
            island.SetDotMode(false);
            var settingsOpened = 0;
            store.SettingsRequested += () => settingsOpened++;
            island.BindViews(AppConfig.DefaultToolbarOrder.Select(id => new IslandView("X", id, id,
                () => null, id == "plugins" ? island.OpenPluginCard : null)).ToArray());
            Check(island.Toolbar.Width == 372 && island.ToolbarViewCountForTest == 8, "Actual eight-button layout");
            Check(island.ClickToolbarViewForTest("plugins") && settingsOpened == 1 && !island.PluginCardOpen,
                "No enabled plugins opens settings");

            var changes = 0;
            scheduler.WinnerChanged += _ => changes++;
            clock.Emit(new IslandActivity { Id = "time", ProviderId = "clock", Title = "10:00",
                MainSlotWeight = IslandSlotWeights.ClockFallback });
            long seq = 0;
            foreach (var state in new[] { "playing", "paused", "clock" })
            {
                media.Emit(state == "clock" ? null : new IslandActivity { Id = state, ProviderId = "media",
                    Title = state, IsPlaying = state == "playing", MainSlotWeight = state == "playing"
                        ? IslandSlotWeights.MediaPlaying : IslandSlotWeights.MediaPaused });
                island.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var before = changes;
                store.Upsert(Sample("one", ++seq, .74));
                store.SetRight("one");
                Check(island.ClickToolbarViewForTest("plugins") && island.PluginCardOpen,
                    "Toolbar opens live card");
                var card = (DeclarativeCardRenderer)island.PluginContent.Content;
                ProgressBar Bar()
                {
                    var rows = (StackPanel)((StackPanel)card.Content).Children[1];
                    return ((DeclarativeCardRenderer.ProgressRow)rows.Children[0]).Bar;
                }
                var bar = Bar();
                Check(island.PluginCardOpen && bar.Value == .74 && !island.PluginSplitShown, state + " overlay");
                store.Upsert(Sample("one", ++seq, .73));
                Check(ReferenceEquals(bar, Bar()) && bar.Value == .73 && changes == before &&
                    scheduler.Peek()?.ProviderId == (state == "clock" ? "clock" : "media"), state + " live delta; main unchanged");
                Check(!island.OfferPluginNotice("one", "self", "same"), "own notice suppressed");
                Check(island.ClickToolbarViewForTest("plugins") && !island.PluginCardOpen, "Toolbar toggles card closed");
                store.Upsert(Sample("one", ++seq, .72));
                Check(!island.PluginCardOpen && bar.Value == .73, "unsubscribe on close");
            }

            Check(island.PluginSplitShown, "fresh right split restored");
            store.Upsert(Sample("one", ++seq, .72) with { Freshness = PluginFreshness.Stale });
            Check(!island.PluginSplitShown, "stale right split hidden");
            store.Upsert(Sample("one", ++seq, .71));
            store.Upsert(Sample("two", ++seq, .6));
            island.MilestoneClockMsOverrideForTest = 50_000;
            for (var n = 1; n <= 5; n++) island.TriggerBatteryDropMilestoneForTest(n * 10);
            Check(island.MilestoneBannerQueueCount == 4 && !island.PluginSplitShown, "built-in queue full");
            Check(island.OfferPluginNotice("one", "low", "same") && island.MilestoneBannerQueueCount == 4,
                "notice isolated from built-ins");
            for (var n = 1; n <= 5; n++)
            {
                Check(island.MilestoneBannerText == Loc.Island.BatteryDropMilestone(n * 10), $"built-in #{n}");
                island.ExpireMilestoneBannerForTest();
            }
            Check(island.MilestoneBannerText == "same" && island.IsMilestoneBannerActive, "candidate follows built-ins");
            Check(island.OfferPluginNotice("two", "low", "same"), "same text other instance");
            island.ExpireMilestoneBannerForTest();
            Check(island.IsMilestoneBannerActive && island.MilestoneBannerText == "same", "distinct instance delivered");
            store.Remove("two");
            Check(!island.IsMilestoneBannerActive && island.PluginSplitShown, "disable clears notice and restores split");
            island.OpenPluginCard();
            store.Remove("one");
            Check(!island.PluginCardOpen && !island.PluginSplitShown, "disable clears card");
            CaptureSample(island, store);
        }
        finally { island.Close(); }

        var slot = new PluginNoticeSlot();
        Check(slot.Offer("a", "first", "text", 0) && slot.Take(10001, null) is null, "10s timeout");
        Check(slot.Offer("a", "n", "text", 11000) && slot.Take(11000, null) != null &&
            !slot.Offer("a", "next", "text", 25000) && !slot.Offer("a", "n", "text", 27000), "cooldown and dedup");
        Check(slot.Offer("a", "next", "text", 26000) && slot.Take(26000, null) != null &&
            slot.Offer("b", "next", "text", 26000) && slot.Take(26000, null) != null &&
            !slot.Offer("c", "fourth", "text", 30000) && slot.Offer("c", "fourth", "text", 71000), "global budget");
    }
}
