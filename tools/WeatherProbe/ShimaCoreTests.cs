using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace WeatherProbe;

internal static class ShimaCoreTests
{
    private sealed class StubFeedbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public string? LastBody { get; private set; }
        public Uri? LastUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastUri = request.RequestUri;
            LastBody = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
            return await responder(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class StubProvider(string id) : IIslandProvider
    {
        public string Id => id;
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }

    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== ShimaCore 自检（SurfaceTheme / Reset / AutoStart / ShelfClear / FreshPlayback / ClearPinIfNot / Loc）===");

        var passed = 0;
        var failed = 0;

        void RunCase(string name, Func<(bool Ok, string Detail)> body)
        {
            try
            {
                var (ok, detail) = body();
                if (ok)
                {
                    passed++;
                    Console.WriteLine($"  ✓ {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  ✗ {name} —— {detail}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  ✗ {name} —— {ex.GetType().Name}: {ex.Message}");
            }
        }

        RunCase("Start menu: preserve existing shortcut, migrate only our own legacy entry", () =>
        {
            var tmp = Directory.CreateTempSubdirectory("ShimaLink-");
            try
            {
                var old = Path.Combine(tmp.FullName, LegacyIdentity.Name + ".lnk");
                var dest = Path.Combine(tmp.FullName, "Shima.lnk");
                var exe = Environment.ProcessPath!;
                StartMenu.Write(old, exe);
                if (ShortcutIdentity.Read(StartMenu.Load(old)) != "Miruku.Shima")
                    return (false, "new shortcut has no Shima AppUserModelID");
                var before = File.ReadAllBytes(old);
                var ignored = !StartMenu.MigrateLegacyLink(tmp.FullName, exe + ".other");
                var migrated = StartMenu.MigrateLegacyLink(tmp.FullName, exe);
                var same = File.ReadAllBytes(dest).AsSpan().SequenceEqual(before);
                StartMenu.Write(old, exe);
                var conflict = !StartMenu.MigrateLegacyLink(tmp.FullName, exe) && File.Exists(old);
                return (ignored && migrated && same && conflict, $"rename={migrated}, preserved={same}, conflict={conflict}");
            }
            finally { tmp.Delete(recursive: true); }
        });

        RunCase("Start menu: upgrade existing Shima.lnk in place and preserve launch settings", () =>
        {
            var tmp = Directory.CreateTempSubdirectory("ShimaLink-");
            try
            {
                var path = Path.Combine(tmp.FullName, "Shima.lnk");
                var exe = Environment.ProcessPath!;
                const string arguments = "--profile \"demo folder\"";
                var original = (StartMenu.IShellLinkW)new StartMenu.ShellLink();
                original.SetPath(exe);
                original.SetDescription(LegacyIdentity.Name);
                original.SetArguments(arguments);
                original.SetWorkingDirectory(tmp.FullName);
                original.SetShowCmd(7);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)original).Save(path, true);

                var before = File.ReadAllBytes(path);
                if (StartMenu.MigrateLegacyLink(tmp.FullName, exe + ".other") ||
                    !File.ReadAllBytes(path).AsSpan().SequenceEqual(before))
                    return (false, "changed another app's shortcut");
                if (!StartMenu.MigrateLegacyLink(tmp.FullName, exe))
                    return (false, "skipped existing Shima link");

                var updated = StartMenu.Load(path);
                if (ShortcutIdentity.Read(updated) != "Miruku.Shima")
                    return (false, "wrong AppUserModelID");
                var buffer = new char[1024];
                updated.GetIconLocation(buffer, buffer.Length, out var iconIndex);
                if (iconIndex != 0 || !string.Equals(new string(buffer).TrimEnd('\0'), exe, StringComparison.OrdinalIgnoreCase))
                    return (false, "migrated shortcut must use this executable's updated icon");
                Array.Clear(buffer);
                updated.GetArguments(buffer, buffer.Length);
                if (new string(buffer).TrimEnd('\0') != arguments)
                    return (false, "arguments lost");
                Array.Clear(buffer);
                updated.GetWorkingDirectory(buffer, buffer.Length);
                updated.GetShowCmd(out var showCmd);
                if (new string(buffer).TrimEnd('\0') != tmp.FullName || showCmd != 7)
                    return (false, "working directory or window preference lost");
                Array.Clear(buffer);
                updated.GetDescription(buffer, buffer.Length);
                if (new string(buffer).TrimEnd('\0') != "Shima")
                    return (false, "old description retained");
                var saved = File.ReadAllBytes(path);
                var unchanged = !StartMenu.MigrateLegacyLink(tmp.FullName, exe) &&
                    File.ReadAllBytes(path).AsSpan().SequenceEqual(saved);
                return (unchanged, "rewrote migrated shortcut");
            }
            finally { tmp.Delete(recursive: true); }
        });

        RunCase("AutoStart: preserve disabled approvals and skip other installations", () =>
        {
            var home = Path.Combine(Path.GetTempPath(), "Shima Start " + Guid.NewGuid().ToString("N"));
            string exe = Path.Combine(home, "Shima.exe");
            string previous = Path.Combine(home, LegacyIdentity.Name + ".exe");
            string foreign = Path.Combine(home, "different", LegacyIdentity.Name + ".exe");
            string command = $"\"{previous}\" --autostart";
            byte[] disabled = [3, 0, 0, 0, 6, 7, 8, 9, 0, 0, 0, 0];
            byte[] enabled = [2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
            var plan = AutoStart.PlanUpgrade(exe, null, command, enabled, disabled);
            if (!plan.WriteRun || !plan.RemoveLegacy || plan.CopyApproval is null ||
                !plan.CopyApproval.AsSpan().SequenceEqual(disabled))
                return (false, "disabled state or timestamp lost");
            if (AutoStart.PlanUpgrade(exe, null, command, disabled, enabled).CopyApproval != null)
                return (false, "overrode existing disabled approval");
            if (AutoStart.PlanUpgrade(exe, foreign, command, null, null) != default ||
                AutoStart.PlanUpgrade(exe, null, foreign, null, null) != default ||
                AutoStart.PlanUpgrade(exe, null, command + " --other", null, null) != default ||
                AutoStart.PlanUpgrade(exe, null, command, null, "unknown") != default ||
                AutoStart.PlanUpgrade(exe, null, command, "unknown", disabled) != default)
                return (false, "claimed a foreign or malformed command");
            var migrated = AutoStart.PlanUpgrade(exe, $"\"{exe}\" --autostart", null, null, null);
            return (migrated == default, "repeated migration");
        });

        RunCase("Start menu: retarget previous sibling without losing custom arguments or icon", () =>
        {
            var tmp = Directory.CreateTempSubdirectory("ShimaLink-");
            try
            {
                var exe = Path.Combine(tmp.FullName, "Shima.exe");
                var previous = Path.Combine(tmp.FullName, LegacyIdentity.Name + ".exe");
                var old = Path.Combine(tmp.FullName, LegacyIdentity.Name + ".lnk");
                var dest = Path.Combine(tmp.FullName, StartMenu.LinkName);
                var customIcon = Path.Combine(tmp.FullName, "custom.ico");
                // An existing sibling belonging to another product must never be claimed.
                File.WriteAllText(previous, "unrelated executable");
                if (AutoStart.LegacyExe(exe) != null)
                    return (false, "accepted an unrelated executable");
                File.Delete(previous);
                var link = (StartMenu.IShellLinkW)new StartMenu.ShellLink();
                link.SetPath(previous);
                link.SetArguments("--autostart");
                link.SetIconLocation(customIcon, 2);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(old, true);
                if (StartMenu.MigrateLegacyLink(tmp.FullName, Path.Combine(tmp.FullName, "other", "Shima.exe")))
                    return (false, "retargeted another install");
                if (!StartMenu.MigrateLegacyLink(tmp.FullName, exe) || File.Exists(old))
                    return (false, "sibling executable rename failed");
                var migrated = StartMenu.Load(dest);
                var buffer = new char[1024];
                migrated.GetPath(buffer, buffer.Length, IntPtr.Zero, 4);
                if (!string.Equals(new string(buffer).TrimEnd('\0'), exe, StringComparison.OrdinalIgnoreCase))
                    return (false, "wrong new target");
                Array.Clear(buffer);
                migrated.GetArguments(buffer, buffer.Length);
                if (new string(buffer).TrimEnd('\0') != "--autostart") return (false, "arguments lost");
                Array.Clear(buffer);
                migrated.GetIconLocation(buffer, buffer.Length, out int index);
                if (new string(buffer).TrimEnd('\0') != customIcon || index != 2)
                    return (false, "custom icon lost");
                File.Delete(dest);
                StartMenu.Write(old, previous);
                StartMenu.MigrateLegacyLink(tmp.FullName, exe);
                Array.Clear(buffer);
                StartMenu.Load(dest).GetIconLocation(buffer, buffer.Length, out index);
                return (new string(buffer).TrimEnd('\0') == exe && index == 0, "stale executable icon");
            }
            finally { tmp.Delete(recursive: true); }
        });

        RunCase("Single instance: both launch orders and new-to-new share ownership with single wake", () =>
        {
            var desktop = "probe-" + Guid.NewGuid().ToString("N");
            string Old(string suffix) => SingleInstanceGuard.BuildScopedName(
                @"Local\" + LegacyIdentity.Name + suffix, desktop);
            SingleInstanceGuard Acquire(bool legacy) => legacy
                ? SingleInstanceGuard.AcquireOrSignal(Old(".SingleInstance.v1"), Old(".Wakeup.v1"),
                    shutdownTakeoverMs: 100, wakeAckEventName: Old(".WakeupAck.v1"), wakeAckTimeoutMs: 1000)
                : SingleInstanceGuard.AcquireCompatible(desktop, 100, 1000);
            foreach (var (firstLegacy, secondLegacy) in new[] { (true, false), (false, true), (false, false) })
            {
                using var primary = Acquire(firstLegacy);
                if (!primary.IsPrimaryInstance) return (false, $"failed to acquire isolated mutex ({firstLegacy})");
                int wakes = 0;
                primary.StartListening(() => Interlocked.Increment(ref wakes));
                // Mutex ownership is per thread. A same-thread test would acquire recursively.
                var contender = Task.Factory.StartNew(() =>
                {
                    using var secondary = Acquire(secondLegacy);
                    return secondary.IsPrimaryInstance;
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                if (!contender.Wait(5000) || contender.Result || Volatile.Read(ref wakes) != 1)
                    return (false, $"dual owner or bad wake count, pair=({firstLegacy},{secondLegacy}), wakes={wakes}");
            }
            using var takeover = Acquire(false);
            return (takeover.IsPrimaryInstance, "mutex not released after exit");
        });

        RunCase("LegacyIdentity + SecureText: roaming config/DPAPI clipboard import, existing Shima protection, marker & rollback", () =>
        {
            var root = Directory.CreateTempSubdirectory("ShimaLegacyRoaming-");
            try
            {
                // 1) Legacy DPAPI entropy decrypt + current entropy decrypt + tamper rejection
                const string clipSecret = "legacy clipboard 秘密文本 123";
                var legacyCipher = SecureText.ProtectWithLegacyEntropyForTest(clipSecret);
                var currentCipher = SecureText.Protect(clipSecret);
                if (!SecureText.TryUnprotect(legacyCipher, out var decLegacy) || decLegacy != clipSecret)
                    return (false, "failed to decrypt legacy DPAPI entropy");
                if (!SecureText.TryUnprotect(currentCipher, out var decCurrent) || decCurrent != clipSecret)
                    return (false, "failed to decrypt current DPAPI entropy");
                if (SecureText.TryUnprotect(SecureText.Prefix + "AAAA", out _))
                    return (false, "accepted malformed DPAPI ciphertext");

                // 2) First-time import (even if diag.log already exists in Shima dir)
                var case1 = Path.Combine(root.FullName, "first-import");
                var legacyDir = Path.Combine(case1, LegacyIdentity.Name);
                var shimaDir = Path.Combine(case1, "Shima");
                Directory.CreateDirectory(legacyDir);
                Directory.CreateDirectory(shimaDir);
                File.WriteAllText(Path.Combine(shimaDir, "diag.log"), "boot log");

                var legacyCfg = new AppConfig { Language = UiLanguage.Zh, SurfaceTheme = SurfaceThemeMode.Light, HasSeenWelcome = true };
                var legacyCfgPath = Path.Combine(legacyDir, "config.json");
                legacyCfg.SaveToFile(legacyCfgPath);
                var legacyCfgBytes = File.ReadAllBytes(legacyCfgPath);

                var legacyShelfJson = JsonSerializer.Serialize(new
                {
                    Clipboard = new[] { new { Text = legacyCipher, At = DateTime.UtcNow, IsTemporary = false, Order = 0 } },
                });
                var legacyShelfPath = Path.Combine(legacyDir, "shelf.json");
                File.WriteAllText(legacyShelfPath, legacyShelfJson, Encoding.UTF8);
                var legacyShelfBytes = File.ReadAllBytes(legacyShelfPath);
                File.WriteAllText(Path.Combine(legacyDir, "weather_alerts.json"), "[]", Encoding.UTF8);

                LegacyIdentity.Import(case1, local: false);

                var migratedCfg = AppConfig.LoadFromFile(Path.Combine(shimaDir, "config.json"));
                if (migratedCfg.Language != UiLanguage.Zh || migratedCfg.SurfaceTheme != SurfaceThemeMode.Light || !migratedCfg.HasSeenWelcome)
                    return (false, "migrated config values mismatch");

                using (var shelf = new ShelfStore(shimaDir))
                {
                    shelf.Load();
                    if (shelf.Clipboard.Count != 1 || shelf.Clipboard[0].Text != clipSecret)
                        return (false, $"migrated DPAPI clipboard mismatch: count={shelf.Clipboard.Count}");
                    // Mutate Shima shelf and verify legacy IslandX profile stays untouched for rollback
                    shelf.AddText("new shima clip");
                }
                if (!File.ReadAllBytes(legacyCfgPath).AsSpan().SequenceEqual(legacyCfgBytes) ||
                    !File.ReadAllBytes(legacyShelfPath).AsSpan().SequenceEqual(legacyShelfBytes))
                    return (false, "legacy profile modified (rollback broken)");

                // 3) Marker prevents re-importing after user clears shelf.json
                File.Delete(Path.Combine(shimaDir, "shelf.json"));
                LegacyIdentity.Import(case1, local: false);
                if (File.Exists(Path.Combine(shimaDir, "shelf.json")))
                    return (false, "re-imported legacy shelf after completion marker");

                // 4) Existing Shima config.json (without marker) must NEVER be overwritten or mixed with legacy shelf
                var case2 = Path.Combine(root.FullName, "existing-shima");
                var legacyDir2 = Path.Combine(case2, LegacyIdentity.Name);
                var shimaDir2 = Path.Combine(case2, "Shima");
                Directory.CreateDirectory(legacyDir2);
                Directory.CreateDirectory(shimaDir2);
                File.WriteAllText(Path.Combine(legacyDir2, "config.json"), """{"Language":"En","SurfaceTheme":"Dark"}""", Encoding.UTF8);
                File.WriteAllText(Path.Combine(legacyDir2, "shelf.json"), legacyShelfJson, Encoding.UTF8);
                var existingCfg = new AppConfig { Language = UiLanguage.Zh, SurfaceTheme = SurfaceThemeMode.Light, DotMode = true };
                var existingCfgPath = Path.Combine(shimaDir2, "config.json");
                existingCfg.SaveToFile(existingCfgPath);
                var existingCfgBefore = File.ReadAllBytes(existingCfgPath);

                LegacyIdentity.Import(case2, local: false);
                if (!File.ReadAllBytes(existingCfgPath).AsSpan().SequenceEqual(existingCfgBefore))
                    return (false, "overwrote existing Shima config.json");
                if (File.Exists(Path.Combine(shimaDir2, "shelf.json")))
                    return (false, "mixed legacy shelf.json into existing Shima profile");

                return (true, "ok");
            }
            finally { root.Delete(recursive: true); }
        });

        RunCase("LegacyIdentity + RecentMediaStore: DPAPI recent media + artwork import, non-overwrite & rollback", () =>
        {
            var root = Directory.CreateTempSubdirectory("ShimaLegacyLocal-");
            try
            {
                var case1 = Path.Combine(root.FullName, "local-import");
                var legacyDir = Path.Combine(case1, LegacyIdentity.Name);
                var legacyArtDir = Path.Combine(legacyDir, RecentMediaStore.ArtworkFolderName);
                var shimaDir = Path.Combine(case1, "Shima");
                Directory.CreateDirectory(legacyArtDir);

                var bmp = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, new byte[4 * 4 * 4], 16);
                bmp.Freeze();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using (var ms = new MemoryStream())
                {
                    encoder.Save(ms);
                    File.WriteAllBytes(Path.Combine(legacyArtDir, "cover1.png"), ms.ToArray());
                }
                File.WriteAllText(Path.Combine(legacyArtDir, "ignore.txt"), "not an image");

                var legacyRecentJson = JsonSerializer.Serialize(new
                {
                    version = 1,
                    items = new[]
                    {
                        new
                        {
                            title = SecureText.ProtectWithLegacyEntropyForTest("晴天"),
                            artist = SecureText.ProtectWithLegacyEntropyForTest("周杰伦"),
                            album = SecureText.ProtectWithLegacyEntropyForTest("叶惠美"),
                            sourceAppId = SecureText.ProtectWithLegacyEntropyForTest("cloudmusic.exe"),
                            sourceAppDisplayName = SecureText.ProtectWithLegacyEntropyForTest("NetEase Music"),
                            playedAtUtc = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero),
                            artworkFile = "cover1.png",
                            accentColorHex = "#336699",
                            sourceTrackId = SecureText.ProtectWithLegacyEntropyForTest("ncm:186016"),
                            lastPositionSeconds = 42.5,
                            durationSeconds = 269.0,
                        },
                    },
                });
                var legacyRecentPath = Path.Combine(legacyDir, RecentMediaStore.DataFileName);
                File.WriteAllText(legacyRecentPath, legacyRecentJson, Encoding.UTF8);
                var legacyBytes = File.ReadAllBytes(legacyRecentPath);

                LegacyIdentity.Import(case1, local: true);

                if (File.Exists(Path.Combine(shimaDir, RecentMediaStore.ArtworkFolderName, "ignore.txt")))
                    return (false, "copied non-image file from recent-art");

                var store = new RecentMediaStore(shimaDir);
                store.Load();
                var items = store.GetItems();
                if (items.Count != 1 || items[0].Title != "晴天" || items[0].Artist != "周杰伦" ||
                    items[0].SourceTrackId != "ncm:186016" || items[0].ArtworkPath is not { Length: > 0 } migratedArt ||
                    !migratedArt.StartsWith(Path.Combine(shimaDir, RecentMediaStore.ArtworkFolderName), StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(migratedArt))
                    return (false, $"migrated recent media mismatch: count={items.Count}, art={items.FirstOrDefault()?.ArtworkPath}");

                // Rollback check: legacy file untouched; marker prevents re-import after Clear()
                store.Clear();
                LegacyIdentity.Import(case1, local: true);
                var reloadedAfterClear = new RecentMediaStore(shimaDir);
                reloadedAfterClear.Load();
                if (reloadedAfterClear.GetItems().Count != 0)
                    return (false, "re-imported recent media after Clear()");
                if (!File.ReadAllBytes(legacyRecentPath).AsSpan().SequenceEqual(legacyBytes))
                    return (false, "legacy recent-media.json modified");

                // Existing Shima recent-media.json (without marker) must NOT be overwritten
                var case2 = Path.Combine(root.FullName, "existing-local");
                var legacyDir2 = Path.Combine(case2, LegacyIdentity.Name);
                var shimaDir2 = Path.Combine(case2, "Shima");
                Directory.CreateDirectory(legacyDir2);
                Directory.CreateDirectory(shimaDir2);
                File.WriteAllText(Path.Combine(legacyDir2, RecentMediaStore.DataFileName), legacyRecentJson, Encoding.UTF8);
                var existingLocalPath = Path.Combine(shimaDir2, RecentMediaStore.DataFileName);
                File.WriteAllText(existingLocalPath, """{"version":1,"items":[]}""", Encoding.UTF8);
                var existingLocalBefore = File.ReadAllBytes(existingLocalPath);

                LegacyIdentity.Import(case2, local: true);
                if (!File.ReadAllBytes(existingLocalPath).AsSpan().SequenceEqual(existingLocalBefore))
                    return (false, "overwrote existing Shima recent-media.json");

                return (true, "ok");
            }
            finally { root.Delete(recursive: true); }
        });

        RunCase("AutoStart & StartMenu: moved executable can re-register while foreign entries stay protected", () =>
        {
            var tmp = Directory.CreateTempSubdirectory("ShimaMoved-");
            try
            {
                var currentExe = Environment.ProcessPath!;
                var movedShima = Path.Combine(tmp.FullName, "old-dir", "Shima.exe");
                var movedLegacy = Path.Combine(tmp.FullName, "old-dir", LegacyIdentity.Name + ".exe");
                var foreignExe = Path.Combine(tmp.FullName, "other", "ForeignApp.exe");
                var unrelatedShima = Path.Combine(tmp.FullName, "third-party", "Shima.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(unrelatedShima)!);
                File.WriteAllText(unrelatedShima, "not shima");

                if (!AutoStart.IsOwnedRunEntry($"\"{movedShima}\" --autostart", currentExe) ||
                    !AutoStart.IsOwnedRunEntry($"\"{movedLegacy}\" --autostart", currentExe))
                    return (false, "rejected moved Shima/IslandX run entry");
                if (AutoStart.IsOwnedRunEntry($"\"{foreignExe}\" --autostart", currentExe) ||
                    AutoStart.IsOwnedRunEntry($"\"{unrelatedShima}\" --autostart", currentExe))
                    return (false, "accepted foreign run entry");

                // StartMenu.RegisterIn updates our own moved Shima.lnk (matching AppId)
                var programs = Path.Combine(tmp.FullName, "Programs");
                Directory.CreateDirectory(programs);
                var linkPath = Path.Combine(programs, StartMenu.LinkName);
                StartMenu.Write(linkPath, movedShima);
                if (!StartMenu.RegisterIn(programs, currentExe))
                    return (false, "failed to retarget moved Shima.lnk");
                var buf = new char[1024];
                StartMenu.Load(linkPath).GetPath(buf, buf.Length, IntPtr.Zero, 4);
                if (!string.Equals(new string(buf).TrimEnd('\0'), currentExe, StringComparison.OrdinalIgnoreCase))
                    return (false, "moved Shima.lnk target not updated");

                // Unrelated Shima.lnk (no Shima AppId) must never be overwritten
                File.Delete(linkPath);
                var foreignLink = (StartMenu.IShellLinkW)new StartMenu.ShellLink();
                foreignLink.SetPath(foreignExe);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)foreignLink).Save(linkPath, true);
                var foreignBytes = File.ReadAllBytes(linkPath);
                if (StartMenu.RegisterIn(programs, currentExe) ||
                    !File.ReadAllBytes(linkPath).AsSpan().SequenceEqual(foreignBytes))
                    return (false, "overwrote foreign Shima.lnk");

                return (true, "ok");
            }
            finally { tmp.Delete(recursive: true); }
        });

        // 1. SurfaceThemeMode round-trip & legacy AdaptiveLightSurface migration
        RunCase("AppConfig: SurfaceThemeMode 往返、旧版 AdaptiveLightSurface:false 迁移与反序列化顺序免疫", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"shima-core-cfg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                foreach (var mode in new[] { SurfaceThemeMode.Auto, SurfaceThemeMode.Dark, SurfaceThemeMode.Light })
                {
                    var p = Path.Combine(dir, $"cfg-{mode}.json");
                    var cfg = new AppConfig { SurfaceTheme = mode, HasSeenWelcome = true };
                    cfg.SaveToFile(p);

                    var reloaded = AppConfig.LoadFromFile(p);
                    if (reloaded.SurfaceTheme != mode || !reloaded.HasSeenWelcome)
                        return (false, $"mode={mode} reloaded={reloaded.SurfaceTheme} welcome={reloaded.HasSeenWelcome}");
                    if (reloaded.AdaptiveLightSurface != (mode == SurfaceThemeMode.Auto))
                        return (false, $"AdaptiveLightSurface sync failed for {mode}");
                }

                // Legacy config without SurfaceTheme: AdaptiveLightSurface: false -> Dark
                var legacyFalsePath = Path.Combine(dir, "legacy-false.json");
                File.WriteAllText(legacyFalsePath, "{ \"AdaptiveLightSurface\": false }");
                var legacyFalse = AppConfig.LoadFromFile(legacyFalsePath);
                if (legacyFalse.SurfaceTheme != SurfaceThemeMode.Dark || legacyFalse.AdaptiveLightSurface)
                    return (false, $"legacy false -> {legacyFalse.SurfaceTheme}");

                var legacyTruePath = Path.Combine(dir, "legacy-true.json");
                File.WriteAllText(legacyTruePath, "{ \"AdaptiveLightSurface\": true }");
                var legacyTrue = AppConfig.LoadFromFile(legacyTruePath);
                if (legacyTrue.SurfaceTheme != SurfaceThemeMode.Auto || !legacyTrue.AdaptiveLightSurface)
                    return (false, $"legacy true -> {legacyTrue.SurfaceTheme}");

                // Property order immunity: SurfaceTheme=Light must NOT be clobbered by AdaptiveLightSurface:false/true
                var order1Path = Path.Combine(dir, "order1.json");
                File.WriteAllText(order1Path, "{ \"SurfaceTheme\": \"Light\", \"AdaptiveLightSurface\": false }");
                var order1 = AppConfig.LoadFromFile(order1Path);
                if (order1.SurfaceTheme != SurfaceThemeMode.Light)
                    return (false, $"order1 clobbered: {order1.SurfaceTheme}");

                var order2Path = Path.Combine(dir, "order2.json");
                File.WriteAllText(order2Path, "{ \"AdaptiveLightSurface\": false, \"SurfaceTheme\": \"Light\" }");
                var order2 = AppConfig.LoadFromFile(order2Path);
                if (order2.SurfaceTheme != SurfaceThemeMode.Light)
                    return (false, $"order2 clobbered: {order2.SurfaceTheme}");

                var order3Path = Path.Combine(dir, "order3.json");
                File.WriteAllText(order3Path, "{ \"SurfaceTheme\": \"Light\", \"AdaptiveLightSurface\": true }");
                var order3 = AppConfig.LoadFromFile(order3Path);
                if (order3.SurfaceTheme != SurfaceThemeMode.Light)
                    return (false, $"order3 clobbered: {order3.SurfaceTheme}");

                // C# setter sync
                var csCfg = new AppConfig();
                csCfg.AdaptiveLightSurface = false;
                if (csCfg.SurfaceTheme != SurfaceThemeMode.Dark)
                    return (false, $"C# setter false -> {csCfg.SurfaceTheme}");
                csCfg.AdaptiveLightSurface = true;
                if (csCfg.SurfaceTheme != SurfaceThemeMode.Auto)
                    return (false, $"C# setter true -> {csCfg.SurfaceTheme}");

                return (true, "ok");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        });

        // 2. ResetSection & ResetAll preserving HasSeenWelcome
        RunCase("AppConfig: ResetSection 与 ResetAll 分区重置并保留 HasSeenWelcome", () =>
        {
            var cfg = new AppConfig
            {
                HasSeenWelcome = true,
                Language = UiLanguage.Zh,
                SurfaceTheme = SurfaceThemeMode.Light,
                DotMode = true,
                MediaEnabled = false,
                AirPodsEnabled = false,
                ShelfEnabled = false,
                WeatherEnabled = true,
                Providers = new Dictionary<string, bool> { ["volume"] = false },
                AgyAccountAliases = new Dictionary<string, string>(StringComparer.Ordinal) { ["k1"] = "Main" },
                PulseEnabled = false,
                AirPodsEarDetection = false,
                LyricsEnabled = true,
                LyricTranslation = LyricTranslationMode.OriginalOnly,
                LyricOffsetMs = 250,
                Latitude = 39.9,
                Longitude = 116.4,
                WeatherRegion = "北京市",
                ExpandHotkey = "Ctrl+Alt+I",
                DotHotkey = "Ctrl+Alt+O",
            };

            cfg.ResetSection(SettingsSection.General);
            if (cfg.Language != UiLanguage.En || cfg.SurfaceTheme != SurfaceThemeMode.Auto || cfg.DotMode || !cfg.HasSeenWelcome)
                return (false, "General reset failed");
            if (cfg.MediaEnabled || !cfg.LyricsEnabled)
                return (false, "General reset touched other sections");

            cfg.ResetSection(SettingsSection.Modules);
            if (!cfg.MediaEnabled || !cfg.AirPodsEnabled || !cfg.ShelfEnabled || cfg.WeatherEnabled
                || cfg.Providers.Count != 0 || cfg.AgyAccountAliases.Count != 0 || !cfg.HasSeenWelcome)
                return (false, "Modules reset failed");

            cfg.ResetSection(SettingsSection.Music);
            if (!cfg.PulseEnabled || !cfg.AirPodsEarDetection || cfg.LyricsEnabled
                || cfg.LyricTranslation != LyricTranslationMode.Both || cfg.LyricOffsetMs != 0)
                return (false, "Music reset failed");

            cfg.WeatherEnabled = true;
            cfg.ResetSection(SettingsSection.Weather);
            if (cfg.WeatherEnabled || cfg.Latitude is not null || cfg.Longitude is not null || cfg.WeatherRegion is not null)
                return (false, "Weather reset failed");

            cfg.ResetSection(SettingsSection.Hotkeys);
            if (cfg.ExpandHotkey is not null || cfg.DotHotkey is not null)
                return (false, "Hotkeys reset failed");

            // Full reset preserves HasSeenWelcome
            cfg.Language = UiLanguage.Zh;
            cfg.SurfaceTheme = SurfaceThemeMode.Dark;
            cfg.DotMode = true;
            cfg.WeatherEnabled = true;
            cfg.Latitude = 31.2;
            cfg.Longitude = 121.4;
            cfg.ExpandHotkey = "Ctrl+Alt+K";
            cfg.LyricsEnabled = true;
            cfg.Providers["power"] = false;
            cfg.AgyAccountAliases["k2"] = "Alt";

            cfg.ResetAll();
            var allOk = cfg.HasSeenWelcome
                && cfg.Language == UiLanguage.En
                && cfg.SurfaceTheme == SurfaceThemeMode.Auto
                && !cfg.DotMode
                && cfg.MediaEnabled && cfg.AirPodsEnabled && cfg.ShelfEnabled && !cfg.WeatherEnabled
                && cfg.Providers.Count == 0 && cfg.AgyAccountAliases.Count == 0
                && cfg.PulseEnabled && cfg.AirPodsEarDetection && !cfg.LyricsEnabled
                && cfg.LyricTranslation == LyricTranslationMode.Both && cfg.LyricOffsetMs == 0
                && cfg.Latitude is null && cfg.Longitude is null && cfg.WeatherRegion is null
                && cfg.ExpandHotkey is null && cfg.DotHotkey is null;

            return allOk ? (true, "ok") : (false, "ResetAll did not restore all fields or lost HasSeenWelcome");
        });

        // 3. AutoStart.IsAutoStartLaunch & MatchesCommandLine
        RunCase("AutoStart: IsAutoStartLaunch 大小写判定与命令行旧/新格式匹配", () =>
        {
            if (AutoStart.IsAutoStartLaunch(null)) return (false, "null should be false");
            if (AutoStart.IsAutoStartLaunch([])) return (false, "empty should be false");
            if (AutoStart.IsAutoStartLaunch(["--minimized"])) return (false, "unrelated arg should be false");
            if (AutoStart.IsAutoStartLaunch(["--autostart=1"])) return (false, "prefix match should be false");
            if (!AutoStart.IsAutoStartLaunch(["--autostart"])) return (false, "exact --autostart should be true");
            if (!AutoStart.IsAutoStartLaunch(["--foo", "--AUTOSTART"])) return (false, "case-insensitive --AUTOSTART should be true");

            const string exe = @"C:\Program Files\Shima\Shima.exe";
            if (!AutoStart.MatchesCommandLine($"\"{exe}\"", exe, out var has1) || has1)
                return (false, "legacy quoted path mismatch");
            if (!AutoStart.MatchesCommandLine($"\"{exe}\" --autostart", exe, out var has2) || !has2)
                return (false, "new quoted path with --autostart mismatch");
            if (AutoStart.MatchesCommandLine(@"C:\Other\Shima.exe --autostart", exe, out _))
                return (false, "different path should not match");
            if (AutoStart.MatchesCommandLine($"\"{exe}\" --other", exe, out _))
                return (false, "unexpected arg should not match");

            return (true, "ok");
        });

        // 4. ShelfStore.ClearFiles & ClearClipboard (never delete real user files!)
        RunCase("ShelfStore: ClearFiles 仅删临时文件绝不删真实文件，ClearClipboard 清理拖拽临时 PNG", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"shima-core-shelf-{Guid.NewGuid():N}");
            var dataDir = Path.Combine(root, "data");
            var userDir = Path.Combine(root, "user");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(userDir);

            try
            {
                using var store = new ShelfStore(dataDir);
                var changedCount = 0;
                store.Changed += () => changedCount++;

                var realUserFile = Path.Combine(userDir, "important.txt");
                var stagedTempFile = Path.Combine(store.TempDir, "staged.txt");
                var explicitTempFile = Path.Combine(userDir, "explicit-temp.txt");
                Directory.CreateDirectory(store.TempDir);
                File.WriteAllText(realUserFile, "keep me");
                File.WriteAllText(stagedTempFile, "delete staged");
                File.WriteAllText(explicitTempFile, "delete explicit");

                store.AddFiles([realUserFile, stagedTempFile]);
                store.AddFiles([explicitTempFile], isTemporary: true);

                var beforeEvents = changedCount;
                var cleared = store.ClearFiles();

                if (cleared != 3 || store.Files.Count != 0)
                    return (false, $"cleared={cleared}, remaining={store.Files.Count}");
                if (!File.Exists(realUserFile))
                    return (false, "REAL USER FILE WAS DELETED!");
                if (File.Exists(stagedTempFile))
                    return (false, "temporary files were not deleted");
                // v1.0.1：IsTemporary 标记不再能授权删除暂存目录以外的文件（防止被篡改的 shelf.json 删用户文件）
                if (!File.Exists(explicitTempFile))
                    return (false, "file outside TempDir was deleted just because IsTemporary=true");
                if (changedCount <= beforeEvents)
                    return (false, "Changed event did not fire on ClearFiles");

                // ClearClipboard deletes DragTempPath & clears Clipboard
                var bmp = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
                bmp.Freeze();
                store.AddText("hello");
                store.AddImage(bmp);
                var dragPng = store.PrepareImageForDrag(store.Clipboard[0]);
                if (string.IsNullOrEmpty(dragPng) || !File.Exists(dragPng))
                    return (false, "PrepareImageForDrag failed to create temp png");

                var beforeClipEvents = changedCount;
                store.ClearClipboard();
                if (store.Clipboard.Count != 0)
                    return (false, "Clipboard not cleared");
                if (File.Exists(dragPng))
                    return (false, "DragTempPath png not deleted on ClearClipboard");
                if (changedCount <= beforeClipEvents)
                    return (false, "Changed event did not fire on ClearClipboard");

                return (true, "ok");
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        });

        // 5. MediaSessionProvider.DetectFreshPlaybackStart
        RunCase("MediaSessionProvider: DetectFreshPlaybackStart 区分无会话开播与暂停恢复", () =>
        {
            // Idle -> Playing => true
            if (!MediaSessionProvider.DetectFreshPlaybackStart(false, nowPlaying: true, nowPaused: false, out var s1) || !s1)
                return (false, "idle->playing should fire true");

            // Playing -> Playing => false
            if (MediaSessionProvider.DetectFreshPlaybackStart(s1, nowPlaying: true, nowPaused: false, out var s2) || !s2)
                return (false, "playing->playing should be false");

            // Playing -> Paused => false, stays active/paused
            if (MediaSessionProvider.DetectFreshPlaybackStart(s2, nowPlaying: false, nowPaused: true, out var s3) || !s3)
                return (false, "playing->paused should keep state=true and return false");

            // Paused -> Playing => false (resume from pause MUST NOT trigger)
            if (MediaSessionProvider.DetectFreshPlaybackStart(s3, nowPlaying: true, nowPaused: false, out var s4) || !s4)
                return (false, "paused->playing MUST NOT trigger FreshPlaybackStarted");

            // Paused -> Stopped/Closed/NoSession => false, clears state
            if (MediaSessionProvider.DetectFreshPlaybackStart(s4, nowPlaying: false, nowPaused: false, out var s5) || s5)
                return (false, "playing->stopped should clear state to false");

            // Stopped/Idle -> Playing => true again
            if (!MediaSessionProvider.DetectFreshPlaybackStart(s5, nowPlaying: true, nowPaused: false, out var s6) || !s6)
                return (false, "stopped->playing should fire true again");

            return (true, "ok");
        });

        // 6. ActivityScheduler.ClearPinIfNot
        RunCase("ActivityScheduler: ClearPinIfNot 同 ID 保持钉住、异 ID 解除并重新仲裁", () =>
        {
            using var sched = new ActivityScheduler();
            var clock = new StubProvider("clock");
            var media = new StubProvider("media");
            sched.Register(clock);
            sched.Register(media);

            var winnerChanges = 0;
            sched.WinnerChanged += _ => winnerChanges++;

            clock.Emit(new IslandActivity
            {
                Id = "clock:now",
                ProviderId = "clock",
                Priority = ActivityPriority.Low,
                Title = "12:00",
            });
            media.Emit(new IslandActivity
            {
                Id = "media:current",
                ProviderId = "media",
                Priority = ActivityPriority.Normal,
                Title = "Track 1",
                IsPlaying = true,
            });

            // Pin to clock
            sched.Pin("clock");
            if (sched.Peek()?.ProviderId != "clock")
                return (false, $"expected clock pinned, got {sched.Peek()?.ProviderId}");

            // ClearPinIfNot("clock") should keep clock pinned
            var changesBefore = winnerChanges;
            sched.ClearPinIfNot("clock");
            if (sched.Peek()?.ProviderId != "clock" || winnerChanges != changesBefore)
                return (false, "ClearPinIfNot same provider should be no-op");

            // ClearPinIfNot("media") should unpin clock and switch to media
            sched.ClearPinIfNot("media");
            if (sched.Peek()?.ProviderId != "media")
                return (false, $"expected media after ClearPinIfNot, got {sched.Peek()?.ProviderId}");
            if (winnerChanges <= changesBefore)
                return (false, "WinnerChanged did not fire after unpin");

            // Unpinned ClearPinIfNot should be no-op
            var changesUnpinned = winnerChanges;
            sched.ClearPinIfNot("weather");
            if (winnerChanges != changesUnpinned)
                return (false, "unpinned ClearPinIfNot should not fire WinnerChanged");

            return (true, "ok");
        });

        // 7. SettingsBridge new contract & Loc Shima keys
        RunCase("SettingsBridge & Loc: 新契约与 Shima 双语词条完整有效", () =>
        {
            var prevLang = Loc.Current;
            try
            {
                var cfg = new AppConfig { SurfaceTheme = SurfaceThemeMode.Dark };
                var resetSecCalls = new List<SettingsSection>();
                var resetAllCalls = 0;
                var syncToolCalls = 0;

                var bridge = new SettingsBridge
                {
                    Config = cfg,
                    ToggleExpanded = () => { },
                    Exit = () => { },
                    SetDotMode = _ => { },
                    SetPulse = _ => { },
                    SetAirPodsEarDetection = _ => { },
                    SetLyrics = _ => { },
                    SetLyricTranslation = _ => { },
                    SetLyricOffset = _ => { },
                    SetWeather = _ => { },
                    SetLocation = (_, _, _) => { },
                    HotkeyLabel = _ => null,
                    SetHotkey = (_, _) => null,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    SetAutoStart = _ => true,
                    AutoStartEnabled = () => false,
                    SetStartMenu = _ => true,
                    StartMenuRegistered = () => false,
                    OpenConfigFolder = () => { },
                    ResetSection = s => resetSecCalls.Add(s),
                    ResetAll = () => resetAllCalls++,
                    GetAgyQuotaConnected = () => true,
                    OpenAgySyncToolUrl = () => syncToolCalls++,
                };

                if (bridge.SurfaceTheme != SurfaceThemeMode.Dark)
                    return (false, "SurfaceTheme fallback read failed");
                if (!bridge.IsAgyQuotaConnected)
                    return (false, "IsAgyQuotaConnected failed");

                bridge.ApplyResetSection(SettingsSection.Music);
                bridge.ApplyResetAll();
                bridge.ApplyOpenAgySyncToolUrl();
                if (resetSecCalls.Count != 1 || resetSecCalls[0] != SettingsSection.Music
                    || resetAllCalls != 1 || syncToolCalls != 1)
                    return (false, "SettingsBridge actions failed");

                var customTheme = SurfaceThemeMode.Auto;
                bridge.GetSurfaceTheme = () => customTheme;
                bridge.SetSurfaceTheme = m => customTheme = m;
                bridge.ApplySurfaceTheme(SurfaceThemeMode.Light);
                if (bridge.SurfaceTheme != SurfaceThemeMode.Light)
                    return (false, "ApplySurfaceTheme delegate failed");

                Loc.SetLanguage(UiLanguage.En, notify: false);
                var enOk = Loc.Settings.WindowTitle == "Shima Settings"
                    && Loc.Settings.NavAbout == "About & data"
                    && Loc.Settings.PageMeta(4).Title == "About & data"
                    && Loc.Settings.AboutAuthorCopyright == "© 2026 Miruku-H · Shima"
                    && !Loc.Settings.AboutAuthorCopyright.Contains(LegacyIdentity.Name, StringComparison.OrdinalIgnoreCase)
                    && !Loc.Settings.AboutAuthorCopyright.Contains("WinIsland", StringComparison.OrdinalIgnoreCase)
                    && Loc.Settings.AboutContributorsCredit.Contains("@the-snowpear", StringComparison.Ordinal)
                    && Loc.Settings.AboutPrivacyPromise.Contains("Submit", StringComparison.Ordinal)
                    && Loc.Settings.FeedbackSectionTitle == "Send Feedback"
                    && Loc.Settings.FeedbackSubmitButton == "Submit Feedback"
                    && Loc.Settings.FeedbackSentSuccess.Contains("thank you", StringComparison.OrdinalIgnoreCase)
                    && Loc.Settings.FeedbackErrorRateLimited(42).Contains("42", StringComparison.Ordinal)
                    && Loc.Tray.NotifyIconText == "Shima"
                    && Loc.Tray.QuitShima == "Quit Shima"
                    && Loc.Tray.AppearanceLabel == "Appearance"
                    && Loc.Island.BootGreetingMorning == "Good morning"
                    && Loc.Island.ShelfClearButton == "Clear"
                    && Loc.Island.PowerSaverTooltipOn == "Battery Saver: On";

                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var zhOk = Loc.Settings.WindowTitle == "Shima 设置"
                    && Loc.Settings.NavAbout == "关于与数据"
                    && Loc.Settings.PageMeta(4).Title == "关于与数据"
                    && Loc.Settings.AboutContributorsCredit.Contains("@the-snowpear", StringComparison.Ordinal)
                    && Loc.Settings.AboutPrivacyPromise.Contains("意见反馈", StringComparison.Ordinal)
                    && Loc.Settings.FeedbackSectionTitle == "意见反馈"
                    && Loc.Settings.FeedbackSubmitButton == "提交反馈"
                    && Loc.Settings.FeedbackSentSuccess.Contains("已发送", StringComparison.Ordinal)
                    && Loc.Settings.FeedbackErrorRateLimited(42).Contains("42", StringComparison.Ordinal)
                    && Loc.Tray.QuitShima == "退出 Shima"
                    && Loc.Tray.AppearanceLabel == "外观"
                    && Loc.Island.BootGreetingNight == "夜深了"
                    && Loc.Island.ShelfClearConfirm == "确认清空？"
                    && Loc.Island.PowerSaverTooltipOff == "省电模式：未开启";

                return (enOk && zhOk) ? (true, "ok") : (false, $"Loc check failed en={enOk}, zh={zhOk}");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
            }
        });

        RunCase("FeedbackService: offline validation, payload serialization, 429/502/network handling, and env privacy", () =>
        {
            var prevLang = Loc.Current;
            try
            {
                Loc.SetLanguage(UiLanguage.Zh, notify: false);

                // 非 HTTPS 地址必须被拒绝
                var nonHttpsRejected = false;
                try
                {
                    using var _ = new FeedbackService(new Uri("http://shima.miruku.tech/api/feedback"));
                }
                catch (ArgumentException)
                {
                    nonHttpsRejected = true;
                }

                // 脱敏环境摘要不包含本机用户名与机器名
                var envSummary = FeedbackService.BuildSafeEnvironmentSummary();
                var user = Environment.UserName;
                var machine = Environment.MachineName;
                var envSafe = envSummary.Contains("Windows", StringComparison.Ordinal)
                    && (string.IsNullOrWhiteSpace(user) || user.Length < 3 || !envSummary.Contains(user, StringComparison.OrdinalIgnoreCase))
                    && (string.IsNullOrWhiteSpace(machine) || machine.Length < 3 || !envSummary.Contains(machine, StringComparison.OrdinalIgnoreCase));

                // 1) 本地长度校验：< 5 字 / > 3000 字均不发网络请求
                var guardHandler = new StubFeedbackHandler((_, _) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
                using (var svc = new FeedbackService(new Uri("https://example.invalid/api/feedback"), guardHandler))
                {
                    var shortRes = svc.SubmitAsync(new FeedbackSubmission(FeedbackCategory.Bug, "  hi  ")).GetAwaiter().GetResult();
                    var longRes = svc.SubmitAsync(new FeedbackSubmission(FeedbackCategory.Bug, new string('a', 3001))).GetAwaiter().GetResult();
                    if (shortRes.Succeeded || shortRes.ErrorKind != FeedbackErrorKind.EmptyOrTooShort
                        || longRes.Succeeded || longRes.ErrorKind != FeedbackErrorKind.TooLong
                        || guardHandler.CallCount != 0)
                    {
                        return (false, $"local validation failed: short={shortRes.ErrorKind}, long={longRes.ErrorKind}, calls={guardHandler.CallCount}");
                    }
                }

                // 2) 200 ok + 含环境 / 不含环境载荷核对
                var okHandler = new StubFeedbackHandler((_, _) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
                    }));
                using (var svc = new FeedbackService(new Uri("https://example.invalid/api/feedback"), okHandler))
                {
                    var resWithEnv = svc.SubmitAsync(new FeedbackSubmission(
                        FeedbackCategory.Feature,
                        "第一行\r\n第二行建议",
                        "user@example.com",
                        IncludeEnvironment: true)).GetAwaiter().GetResult();
                    if (!resWithEnv.Succeeded || okHandler.LastBody is null)
                        return (false, $"expected ok with env, got {resWithEnv}");

                    using var doc1 = JsonDocument.Parse(okHandler.LastBody);
                    var r1 = doc1.RootElement;
                    var envFieldsOk = r1.GetProperty("category").GetString() == "feature"
                        && r1.GetProperty("message").GetString() == "第一行\n第二行建议"
                        && r1.GetProperty("contact").GetString() == "user@example.com"
                        && !string.IsNullOrWhiteSpace(r1.GetProperty("appVersion").GetString())
                        && !string.IsNullOrWhiteSpace(r1.GetProperty("osInfo").GetString())
                        && r1.GetProperty("language").GetString() == "Zh";
                    if (!envFieldsOk)
                        return (false, $"payload with env mismatch: {okHandler.LastBody}");

                    var resNoEnv = svc.SubmitAsync(new FeedbackSubmission(
                        FeedbackCategory.Other,
                        "不附带环境信息的反馈测试",
                        null,
                        IncludeEnvironment: false)).GetAwaiter().GetResult();
                    if (!resNoEnv.Succeeded || okHandler.LastBody is null)
                        return (false, $"expected ok without env, got {resNoEnv}");

                    using var doc2 = JsonDocument.Parse(okHandler.LastBody);
                    var r2 = doc2.RootElement;
                    var noEnvOk = r2.GetProperty("category").GetString() == "other"
                        && string.IsNullOrEmpty(r2.GetProperty("appVersion").GetString())
                        && string.IsNullOrEmpty(r2.GetProperty("osInfo").GetString())
                        && string.IsNullOrEmpty(r2.GetProperty("contact").GetString());
                    if (!noEnvOk)
                        return (false, $"payload without env mismatch: {okHandler.LastBody}");
                }

                // 3) 429 限流解析 Retry-After 与 JSON retryAfterSeconds
                var rateHandler = new StubFeedbackHandler((_, _) =>
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent("""{"ok":false,"error":"rate_limited","retryAfterSeconds":45}""", Encoding.UTF8, "application/json"),
                    };
                    resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(52));
                    return Task.FromResult(resp);
                });
                using (var svc = new FeedbackService(new Uri("https://example.invalid/api/feedback"), rateHandler))
                {
                    var res429 = svc.SubmitAsync(new FeedbackSubmission(FeedbackCategory.Bug, "触发限流测试内容")).GetAwaiter().GetResult();
                    if (res429.Succeeded || res429.ErrorKind != FeedbackErrorKind.RateLimited || res429.RetryAfterSeconds != 52)
                        return (false, $"429 handling failed: {res429}");
                }

                // 4) 502 服务端错误 + HttpRequestException 网络错误
                var errHandler = new StubFeedbackHandler((_, _) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
                    {
                        Content = new StringContent("""{"ok":false,"error":"send_failed"}""", Encoding.UTF8, "application/json"),
                    }));
                using (var svc = new FeedbackService(new Uri("https://example.invalid/api/feedback"), errHandler))
                {
                    var res502 = svc.SubmitAsync(new FeedbackSubmission(FeedbackCategory.Bug, "服务端异常测试内容")).GetAwaiter().GetResult();
                    if (res502.Succeeded || res502.ErrorKind != FeedbackErrorKind.ServerError)
                        return (false, $"502 handling failed: {res502}");
                }

                var netHandler = new StubFeedbackHandler((_, _) =>
                    throw new HttpRequestException("offline test"));
                using (var svc = new FeedbackService(new Uri("https://example.invalid/api/feedback"), netHandler))
                {
                    var resNet = svc.SubmitAsync(new FeedbackSubmission(FeedbackCategory.Bug, "断网异常测试内容")).GetAwaiter().GetResult();
                    if (resNet.Succeeded || resNet.ErrorKind != FeedbackErrorKind.NetworkError)
                        return (false, $"network error handling failed: {resNet}");
                }

                return (nonHttpsRejected && envSafe)
                    ? (true, "ok")
                    : (false, $"nonHttpsRejected={nonHttpsRejected}, envSafe={envSafe}");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
            }
        });

        Console.WriteLine();
        Console.WriteLine($"结果：{passed} 通过，{failed} 失败");
        return (passed, failed);
    }
}
