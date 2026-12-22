using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using Shima.Rendering;
using Shima.Settings;
using Shima.Tray;

namespace WeatherProbe;

/// <summary>
/// 导出 Shima v1.5.0 公开展示用 2x HiDPI 高清截图与设计工艺图（严格遵守彩蛋防剧透约定）。
/// 全程使用离屏 RenderTargetBitmap 与 ProbeWindowIsolation，不干扰桌面且零污染用户配置。
/// </summary>
internal static class ShowcaseShotsExporter
{
    private const double Scale = 2.0;

    public static bool Run(string outDir, string repoRoot)
    {
        Directory.CreateDirectory(outDir);
        Console.WriteLine($"=== 导出 Shima v1.5.0 高清展示图 -> {outDir} ===");

        AppConfig.BlockDefaultPathWritesForTests = true;
        var prevLang = Loc.Current;

        return RunSta(() =>
        {
            var results = new List<(string Name, bool Ok, string Info)>();
            var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-showcase-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);

            var dayArt = LoadCroppedArtwork(Path.Combine(repoRoot, "site", "shima-hero-day.jpg"), 0.27, 0.08, 0.46, 0.82);
            var nightArt = LoadCroppedArtwork(Path.Combine(repoRoot, "site", "shima-hero-night.jpg"), 0.25, 0.06, 0.48, 0.84);
            var appIcon = LoadImage(Path.Combine(repoRoot, "site", "apple-touch-icon.png"));

            var win = new IslandWindow();
            ShelfStore? shelfStore = null;
            using var audioPulse = new AudioPulse();
            using var powerSaverSvc = new PowerSaverService(new DemoPowerSaverBackend());
            using var powerProvider = new PowerProvider(null, powerSaverSvc);

            try
            {
                win.SetSurfaceThemeMode(SurfaceThemeMode.Auto);
                win.SetDotMode(false);
                // Match the playback layout without opening a WASAPI session (as in V2IslandTests).
                // SetValues alone leaves Spectrum collapsed and removes the right inset.
                typeof(AudioPulse).GetProperty(nameof(AudioPulse.IsAvailable))!.SetValue(audioPulse, true);
                win.BindAudio(audioPulse);
                win.BindPower(powerProvider);
                win.BindPowerSaver(powerProvider);
                win.Show();
                FlushUi(DispatcherPriority.Loaded);

                var rootGrid = (FrameworkElement)win.Content;
                var nowMs = new DateTimeOffset(2026, 12, 17, 10, 42, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
                var agyPeek = MakeAgyPeekActivity();
                var weatherPeek = MakeRainWeatherActivity();
                var batteryPeek = MakeBatteryActivity();
                win.BindViews(BuildSampleViews(win, agyPeek, weatherPeek, batteryPeek));

                using var simulatedDevice = new AudioDeviceService(
                    () => (false, null, null),
                    new AudioOutputState(
                        "demo-spk",
                        "Speakers",
                        IsAirPodsActive: false,
                        CanSwitch: true,
                        TargetId: "demo-ap",
                        TargetName: "AirPods Pro",
                        TargetIsAirPods: true,
                        OutputLatencyMs: 0,
                        LatencyProfileLabel: "Built-in Speakers",
                        Transport: AudioTransportKind.WiredOrBuiltIn),
                    volumeOverride: (_, _) => new MusicVolumeState(68, false));

                void Record(string name, (bool Ok, string Info) r)
                {
                    results.Add((name, r.Ok, r.Info));
                    Console.WriteLine($"  [{(r.Ok ? "OK" : "FAIL")}] {name,-28} ({r.Info})");
                }

                // ---------------------------------------------------------------
                // 1. Adaptive White Clock Capsule + Bottom Dock Toolbar (v1.5.0 optically centered)
                // ---------------------------------------------------------------
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SetLightSurfaceForTest(true, immediate: true);
                win.SetActivityForTest(MakeClockActivity("10:42", "Thu, Dec 17"), agyRunningOverride: false);
                SnapAndRender(win);
                win.SetToolbarOpenInstantForTest(true);
                SnapAndRender(win);
                Record("capsule-white-dock.png",
                    RenderIslandPng(rootGrid, win, Path.Combine(outDir, "capsule-white-dock.png"),
                        880, Math.Max(180, Math.Ceiling(win.Height)), 460, 134, darkBackdrop: true, alignTop: true));
                var whiteDockElem = CaptureElementBitmap(rootGrid, 880, Math.Max(180, Math.Ceiling(win.Height)));
                win.SetToolbarOpenInstantForTest(false);
                SnapAndRender(win);

                // ---------------------------------------------------------------
                // 2. Expanded Music Cards (Dark & Light) — clean Sunset Cathedral cover, volume + output
                // ---------------------------------------------------------------
                win.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                    Position: TimeSpan.FromSeconds(86),
                    Duration: TimeSpan.FromSeconds(228),
                    CanSeek: true,
                    IsPlaying: true);

                var musicAct = MakeMediaActivity(
                    "Cathedral of Light",
                    "Miruku Ensemble",
                    86.0 / 228.0,
                    dayArt,
                    Color.FromRgb(0x63, 0xA8, 0xF2));

                win.SetLightSurfaceForTest(false, immediate: true);
                win.SnapExpandedActivityForTest(musicAct);
                ForceLayout(win.IslandBody, 560, 140);
                win.BindAudioDevice(simulatedDevice);
                WaitForVolumeReady(win);
                win.SimulateProgressHoverForTest(false, immediate: true);
                ForceLayout(win.IslandBody, 560, win.CanvasHeight);
                Record("music-dark.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "music-dark.png"),
                        560, win.CanvasHeight, 480, 224, darkBackdrop: false, refreshProgress: true));
                var darkMusicElem = CaptureElementBitmap(win.IslandBody, 560, win.CanvasHeight);

                win.SetLightSurfaceForTest(true, immediate: true);
                win.SimulateProgressHoverForTest(false, immediate: true);
                ForceLayout(win.IslandBody, 560, win.CanvasHeight);
                Record("music-white.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "music-white.png"),
                        560, win.CanvasHeight, 480, 224, darkBackdrop: true, refreshProgress: true));

                // ---------------------------------------------------------------
                // 3. Compact Bilingual Lyrics + 120fps Spectrum Pill (Dark) — spoiler-free public lyrics
                // ---------------------------------------------------------------
                win.ToggleExpanded();
                SnapAndRender(win);
                win.SetLightSurfaceForTest(false, immediate: true);
                var lyricAct = MakeMediaActivity(
                    "Harbor at Dusk",
                    "Miruku Quartet",
                    86.0 / 228.0,
                    nightArt,
                    Color.FromRgb(0x74, 0xB9, 0xFF),
                    lyric: "Across the quiet harbor light",
                    lyricSub: "穿过静谧海湾的微光");
                win.SetActivityForTest(lyricAct, agyRunningOverride: false);
                StepFrames(win, 220); // let title hold transition cleanly into live bilingual lyrics
                FlushUi(DispatcherPriority.Render);
                PrepareCompactMusic(win);
                var darkLyricElem = CaptureElementBitmap(win.IslandBody, 560, 140);
                Record("music-lyrics-dark.png",
                    FrameIsland(darkLyricElem, Path.Combine(outDir, "music-lyrics-dark.png"), 440, 96, darkBackdrop: false));
                // Use this very same frame in the interactive interlude, including artwork and spectrum.
                Record("music-lyrics-overlay.png",
                    SaveBitmapPng(TrimTransparent(darkLyricElem, padPx: 0), Path.Combine(outDir, "music-lyrics-overlay.png")));
                win.SetLightSurfaceForTest(true, immediate: true);
                PrepareCompactMusic(win);
                Record("music-lyrics-light.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "music-lyrics-light.png"),
                        560, 140, 440, 96, darkBackdrop: true));

                // ---------------------------------------------------------------
                // 3b. Interlude Rose Stained-Glass Window & V1 Prismatic Unfurl Exit Transition
                // ---------------------------------------------------------------
                var interludeCue = new LyricCue(TimeSpan.FromSeconds(18), 0, TimeSpan.FromSeconds(30));
                var roseAct = MakeMediaActivity(
                    "Harbor at Dusk",
                    "Miruku Quartet",
                    0.48,
                    nightArt,
                    Color.FromRgb(0x74, 0xB9, 0xFF)) with
                {
                    Lyric = null,
                    LyricSub = null,
                    Cue = interludeCue,
                    LyricPosition = TimeSpan.FromSeconds(27.2),
                    IsInstrumental = false,
                };
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SetActivityForTest(roseAct, agyRunningOverride: false);
                StepFrames(win, 65, 0.016);
                FlushUi(DispatcherPriority.Render);
                Record("music-interlude-rose.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "music-interlude-rose.png"),
                        560, 140, 340, 118, darkBackdrop: false));

                // Trigger 280ms pre-open into V1 Prismatic Unfurl exit transition unveiling the next lyric
                win.SetActivityForTest(roseAct with { LyricPosition = TimeSpan.FromMilliseconds(29_750) }, agyRunningOverride: false);
                StepFrames(win, 18, 0.016); // ~0.288s
                var afterRoseAct = roseAct with
                {
                    Lyric = "Across the quiet harbor light",
                    LyricSub = "穿过静谧海湾的微光",
                    Cue = new LyricCue(TimeSpan.FromSeconds(30), 1),
                    LyricPosition = TimeSpan.FromSeconds(30.05),
                };
                win.SetActivityForTest(afterRoseAct, agyRunningOverride: false);
                StepFrames(win, 18, 0.016); // Capture after the curtain has cleared both ends of the line.
                FlushUi(DispatcherPriority.Render);
                win.Spectrum.SetValues([0.42f, 0.86f, 0.64f, 0.96f, 0.56f, 0.38f]);
                Record("music-interlude-exit.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "music-interlude-exit.png"),
                        560, 140, 440, 96, darkBackdrop: false));
                StepFrames(win, 45, 0.016); // let exit animation finish cleanly before next shot

                // ---------------------------------------------------------------
                // 4. Adaptive White Clock + 32x32 Detached Background Music Dancing Orb
                // ---------------------------------------------------------------
                win.SetLightSurfaceForTest(true, immediate: true);
                win.SetActivityForTest(MakeClockActivity("10:42", "Thu, Dec 17"), agyRunningOverride: false);
                win.SetBackgroundMediaPulseForTest(
                    playing: true,
                    accent: Color.FromRgb(0xE0, 0x8E, 0x52),
                    spectrum: [0.46f, 0.88f, 0.62f, 0.94f, 0.58f, 0.40f]);
                SnapAndRender(win);
                win.MediaSplitSpectrumBars.SetAccent(Color.FromRgb(0xE0, 0x8E, 0x52));
                win.MediaSplitSpectrumBars.SetValues([0.46f, 0.88f, 0.62f, 0.94f, 0.58f, 0.40f]);
                FlushUi(DispatcherPriority.Render);
                Record("music-orb-light.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "music-orb-light.png"),
                        560, 140, 400, 92, darkBackdrop: true));
                var whiteOrbElem = CaptureElementBitmap(win.IslandBody, 560, 140);
                var clockWidth = win.TargetWidthForTest;
                win.SetBackgroundMediaPulseForTest(playing: false);
                SnapAndRender(win);

                // ---------------------------------------------------------------
                // 5. Morph Expand Strip — 4 REAL WPF Spring Expansion Frames (replaces ugly OmniDock shot)
                // ---------------------------------------------------------------
                Record("morph-expand.png",
                    RenderRealMorphStrip(win, dayArt, Path.Combine(outDir, "morph-expand.png")));

                // ---------------------------------------------------------------
                // 6. Expanded Clock Card (Seconds + Local Date + UTC+8 + System Timezone)
                // ---------------------------------------------------------------
                var tz = TimeZoneInfo.CreateCustomTimeZone("Asia/Shanghai", TimeSpan.FromHours(8), "China Standard Time", "CST");
                win.ExpandedClockSourceForTest = () => (new DateTimeOffset(2026, 12, 17, 2, 42, 36, TimeSpan.Zero), tz);
                Loc.SetLanguage(UiLanguage.En, notify: false);
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SnapExpandedActivityForTest(MakeClockActivity("10:42", "Thu, Dec 17"));
                Record("clock-expanded-dark.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "clock-expanded-dark.png"),
                        560, 160, 460, 184, darkBackdrop: false));
                win.ExpandedClockSourceForTest = null;

                // ---------------------------------------------------------------
                // 7. AirPods Open-Case 3-Column Battery Card (Dark)
                // ---------------------------------------------------------------
                var apStatus = new AirPodsStatus(
                    DeviceName: "AirPods Pro",
                    LeftPct: 92,
                    RightPct: 88,
                    CasePct: 74,
                    LeftCharging: false,
                    RightCharging: true,
                    CaseCharging: false,
                    IsLidOpen: true,
                    IsConnected: true,
                    ModelName: "AirPods Pro 2",
                    LeftInEar: true,
                    RightInEar: true,
                    HasEarDetection: true,
                    IsOsBluetoothConnected: true);
                win.SetAirPodsStatusForTest(apStatus);
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SnapExpandedActivityForTest(MakeBatteryActivity());
                win.ClickBatteryAirPodsLinkForTest();
                StepUntilSettled(win, 180);
                Record("airpods-dark.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "airpods-dark.png"),
                        560, 160, 476, 180, darkBackdrop: false));
                var airpodsElem = CaptureElementBitmap(win.IslandBody, 560, 160);
                win.CloseAirPodsCard();
                StepUntilSettled(win, 140);

                // ---------------------------------------------------------------
                // 8. Battery + Win11 Energy Saver Card (Dark)
                // ---------------------------------------------------------------
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SnapExpandedActivityForTest(MakeBatteryActivity());
                win.RefreshPowerSaverUiForTest();
                Record("battery-powersaver.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "battery-powersaver.png"),
                        560, 180, 480, 196, darkBackdrop: false, refreshProgress: true));

                // ---------------------------------------------------------------
                // 9. Weather + Rainfall Chart Card (Consistent rain data)
                // ---------------------------------------------------------------
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SnapExpandedActivityForTest(weatherPeek);
                Record("weather-chart.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "weather-chart.png"),
                        560, 160, 480, 192, darkBackdrop: false));

                // ---------------------------------------------------------------
                // 10. Privacy 3-Color Dots (Camera Green + Mic Orange + Location Blue)
                // ---------------------------------------------------------------
                win.ToggleExpanded(); // collapse from weather card back to compact pill!
                SnapAndRender(win);
                win.SetLightSurfaceForTest(false, immediate: true);
                win.SetActivityForTest(MakeClockActivity("10:42", "Thu, Dec 17"), agyRunningOverride: false);
                SnapAndRender(win);
                win.SetPrivacyDemoOverride(new PrivacyStatus(CameraActive: true, MicrophoneActive: true, LocationActive: true));
                StepUntilSettled(win, 180);
                Record("privacy-dots.png",
                    RenderIslandPng(win.IslandBody, win, Path.Combine(outDir, "privacy-dots.png"),
                        560, 140, 410, 90, darkBackdrop: false));
                win.SetPrivacyDemoOverride(default(PrivacyStatus));
                StepUntilSettled(win, 140);

                foreach (var light in new[] { false, true })
                {
                    var name = light ? "agy-context-light.png" : "agy-context-dark.png";
                    Record(name, RenderContextWindows(agyPeek, nowMs, light, Path.Combine(outDir, name)));
                }

                // ---------------------------------------------------------------
                // 11. AGY Dual-Pool Quota Card (Modern Gemini 4 + Opus 5.5 models)
                // ---------------------------------------------------------------
                var agySnap = MakeModernAgySnapshot(nowMs);
                win.SetLightSurfaceForTest(false, immediate: true);
                win.RenderAgyQuotaSnapshotForTest(agySnap, nowMs);
                var agyCropH = (int)Math.Ceiling(win.AgyQuotaTargetHeight + 48);
                Record("agy-quota-dark.png",
                    RenderIslandPng(rootGrid, win, Path.Combine(outDir, "agy-quota-dark.png"),
                        880, Math.Ceiling(win.Height), 496, agyCropH, darkBackdrop: false, alignTop: true));
                var agyQuotaElem = CaptureElementBitmap(rootGrid, 880, Math.Ceiling(win.Height));

                // ---------------------------------------------------------------
                // 12. Clipboard History (Light) & File Shelf (Dark) — realistic clean items
                // ---------------------------------------------------------------
                shelfStore = new ShelfStore(tmpDir);
                shelfStore.AddText("https://github.com/Miruku-H/Shima");
                shelfStore.AddImage(dayArt);

                var sampleFilesDir = Path.Combine(tmpDir, "files");
                Directory.CreateDirectory(sampleFilesDir);
                var f1 = Path.Combine(sampleFilesDir, "Shima-Design-Notes.pdf");
                var f2 = Path.Combine(sampleFilesDir, "sunset-bay-mark.png");
                File.WriteAllBytes(f1, new byte[1_468_006]); // 1.4 MB
                File.WriteAllBytes(f2, new byte[253_952]);   // 248 KB
                shelfStore.AddFiles([f1, f2], isTemporary: false);

                win.BindShelf(shelfStore);

                win.SetLightSurfaceForTest(true, immediate: true);
                win.OpenShelf(ShelfMode.Clipboard);
                StepUntilSettled(win, 160);
                Record("clipboard-white.png",
                    RenderIslandPng(rootGrid, win, Path.Combine(outDir, "clipboard-white.png"),
                        880, Math.Max(220, Math.Ceiling(win.Height)), 480, 214, darkBackdrop: true, alignTop: true));

                win.SetLightSurfaceForTest(false, immediate: true);
                win.OpenShelf(ShelfMode.Files);
                StepUntilSettled(win, 160);
                Record("files-shelf.png",
                    RenderIslandPng(rootGrid, win, Path.Combine(outDir, "files-shelf.png"),
                        880, Math.Max(220, Math.Ceiling(win.Height)), 480, 214, darkBackdrop: false, alignTop: true));

                // ---------------------------------------------------------------
                // 13. Settings Center (General / Music & Lyrics / About) in ZH & EN + Tray Menu
                // ---------------------------------------------------------------
                RenderSettingsAndTrayShots(outDir, Record);

                // ---------------------------------------------------------------
                // 14. Studio Craft Graphic: G3 Corner Macro Comparison (replaces blurry BOSE crop)
                // ---------------------------------------------------------------
                Record("g3-corner-4x.png",
                    RenderG3CornerGraphic(dayArt, Path.Combine(outDir, "g3-corner-4x.png")));

                // ---------------------------------------------------------------
                // 15. Seamless Open Graph Card (1200x630, unified warm-cream paper, zero seams)
                // ---------------------------------------------------------------
                Record("og-card.png",
                    RenderOgCard(appIcon, darkLyricElem, airpodsElem, agyQuotaElem, agyCropH, Path.Combine(outDir, "og-card.png")));

                // ---------------------------------------------------------------
                // 16. GitHub README Hero Split Showcase Banner (Light/Dark Adaptive)
                // ---------------------------------------------------------------
                Record("readme-hero.png",
                    RenderReadmeHeroBanner(darkLyricElem, darkMusicElem, whiteOrbElem, whiteDockElem, clockWidth, Path.Combine(outDir, "readme-hero.png")));

                var allOk = results.All(x => x.Ok);
                Console.WriteLine($"=== 完成：{results.Count(x => x.Ok)}/{results.Count} 张成功 ===");
                return allOk;
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
                win.Close();
                shelfStore?.Dispose();
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });
    }

    private static (bool Ok, string Info) RenderContextWindows(IslandActivity activity, long nowMs, bool light, string path)
    {
        var previous = Loc.Current;
        Loc.SetLanguage(light ? UiLanguage.En : UiLanguage.Zh, notify: false);
        var island = new IslandWindow();
        var preview = new AgyContextPreviewWindow();
        try
        {
            AgyContextCategorySlice[] breakdown =
            [
                new(AgyContextCategoryKind.ChatMessages, false, 312_000),
                new(AgyContextCategoryKind.SystemPrompt, true, 32_000),
                new(AgyContextCategoryKind.Tools, true, 26_000),
                new(AgyContextCategoryKind.McpTools, true, 21_000),
                new(AgyContextCategoryKind.Rules, true, 16_000),
                new(AgyContextCategoryKind.Skills, true, 12_000),
                new(AgyContextCategoryKind.Subagents, true, 7_000),
                new(AgyContextCategoryKind.Plugins, true, 4_080),
            ];
            AgyRunningTaskInfo[] tasks =
            [
                new("demo-1", "Generating", TimeSpan.FromSeconds(65), activity.Title, new(220_000, 1_000_000, [], nowMs)),
                new("demo-2", "Tool", TimeSpan.FromSeconds(122), "Opus 5.5 · High",
                    new(breakdown.Sum(s => s.Tokens), 512_000, breakdown, nowMs, EstimatedTimeToFull: TimeSpan.FromMinutes(18)),
                    new(3, 1, 1, 0, 0, 5, 10)),
                new("demo-3", "Thinking", TimeSpan.FromSeconds(78), "G4 Hydrogen · High", new(410_000, 1_000_000, [], nowMs)),
            ];
            island.Show();
            island.SetDotMode(false);
            island.SetLightSurfaceForTest(light, immediate: true);
            island.SetActivityForTest(activity, agyRunningOverride: true);
            SnapAndRender(island);
            island.SetAgyTasksPopoverOpenForTest(true, tasks);
            SnapAndRender(island);
            var root = (FrameworkElement)island.Content;
            var main = CaptureElementBitmap(root, island.Width, island.Height);
            // The context preview is a separate native window. Let Shima place its caret
            // against the actual selected row in the same virtual desktop coordinates.
            Rect Bounds(UIElement e) => e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
            preview.ShowForRow(tasks[1], Bounds(island.AgyTasksPopover), Bounds(island.AgyTasksPopoverRows.Children[1]),
                new Rect(0, 0, 1920, 1080), light, IslandWindow.ResolveUiFont(), animate: false);
            FlushUi(DispatcherPriority.Loaded);
            var panel = CaptureElementBitmap((FrameworkElement)preview.Content, preview.ActualWidth, preview.ActualHeight);
            var composite = new DrawingVisual();
            using (var dc = composite.RenderOpen())
            {
                dc.DrawImage(main, new Rect(0, 0, main.Width, main.Height));
                dc.DrawImage(panel, new Rect(preview.Left, preview.Top, panel.Width, panel.Height));
            }
            var desktop = new RenderTargetBitmap((int)Math.Ceiling(Math.Max(main.Width, preview.Left + panel.Width) * Scale),
                (int)Math.Ceiling(Math.Max(main.Height, preview.Top + panel.Height) * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
            desktop.Render(composite);
            return FrameIsland(desktop, path, 0, 0, light);
        }
        finally
        {
            preview.ForceDisposeClose();
            island.Close();
            Loc.SetLanguage(previous, notify: false);
        }
    }

    private static void RenderSettingsAndTrayShots(string outDir, Action<string, (bool Ok, string Info)> record)
    {
        foreach (var lang in new[] { UiLanguage.Zh, UiLanguage.En })
        {
            var suf = lang == UiLanguage.Zh ? "zh" : "en";
            Loc.SetLanguage(lang, notify: false);

            var cfg = new AppConfig
            {
                IsReadOnly = true,
                Language = lang,
                AdaptiveLightSurface = true,
                SurfaceTheme = SurfaceThemeMode.Auto,
                MediaEnabled = true,
                ShelfEnabled = true,
                WeatherEnabled = true,
                LyricsEnabled = true,
                LyricsUseAmllTtml = true,
                LyricsUseLrclib = true,
                LyricTranslation = LyricTranslationMode.Both,
                LyricAutoLatencyEnabled = true,
                LyricOffsetMs = 0,
                LyricOffsetHeadphoneMs = 20,
                PulseEnabled = true,
                AirPodsEnabled = true,
                AirPodsEarDetection = true,
                AutoCheckUpdates = true,
                AgyAccountAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["acct-1"] = lang == UiLanguage.Zh ? "主号" : "Main",
                    ["acct-2"] = lang == UiLanguage.Zh ? "副号" : "Alt",
                },
            };

            var latestSnap = new UpdateSnapshot(
                Status: UpdateStatus.UpToDate,
                CurrentVersion: "1.5.0",
                AvailableUpdate: null,
                BytesReceived: 0,
                TotalBytes: 0,
                Progress: null,
                ErrorCode: null,
                ErrorDetail: null,
                LastCheckedAt: DateTimeOffset.UtcNow,
                IsSkipped: false);

            var bridge = new SettingsBridge
            {
                Config = cfg,
                ToggleExpanded = () => { },
                Exit = () => { },
                ResetPosition = () => { },
                OpenClipboardShelf = () => { },
                OpenFilesShelf = () => { },
                SetDotMode = v => cfg.DotMode = v,
                GetAdaptiveLightSurface = () => cfg.AdaptiveLightSurface,
                SetAdaptiveLightSurface = v => cfg.AdaptiveLightSurface = v,
                SetPulse = v => cfg.PulseEnabled = v,
                SetLyrics = v => cfg.LyricsEnabled = v,
                SetLyricTranslation = v => cfg.LyricTranslation = v,
                SetLyricOffset = v => cfg.LyricOffsetMs = v,
                SetLyricOffsetHeadphone = v => cfg.LyricOffsetHeadphoneMs = v,
                GetCurrentLyricSource = () => LyricSourceKind.AmllTtml,
                GetCurrentAudioOutput = () => new AudioOutputState(
                    "ap-pro-2",
                    "AirPods Pro 2",
                    IsAirPodsActive: true,
                    CanSwitch: true,
                    TargetId: "spk",
                    TargetName: "Speakers",
                    TargetIsAirPods: false,
                    OutputLatencyMs: 145,
                    LatencyProfileLabel: "AirPods Pro 2 (AAC)",
                    Transport: AudioTransportKind.BluetoothA2dp),
                GetPipelineCalibrationDeltaMs = () => -18,
                SetWeather = v => cfg.WeatherEnabled = v,
                SetLocation = (lat, lon, region) => { cfg.Latitude = lat; cfg.Longitude = lon; cfg.WeatherRegion = region; },
                SetMedia = v => cfg.MediaEnabled = v,
                SetShelfEnabled = v => cfg.ShelfEnabled = v,
                SetAirPodsEnabled = v => cfg.AirPodsEnabled = v,
                SetAirPodsEarDetection = v => cfg.AirPodsEarDetection = v,
                SetProviderEnabled = (_, _) => { },
                IsProviderEnabled = _ => true,
                GetAgyQuotaConnected = () => true,
                GetUpdateSnapshot = () => latestSnap,
                HotkeyLabel = k => k == HotkeyKind.Expand ? "Ctrl+Alt+I" : "Ctrl+Alt+D",
                SetHotkey = (_, spec) => spec,
                SubscribeHotkeyFired = _ => { },
                UnsubscribeHotkeyFired = _ => { },
                SetAutoStart = _ => true,
                AutoStartEnabled = () => true,
                SetStartMenu = _ => true,
                StartMenuRegistered = () => true,
                OpenConfigFolder = () => { },
                Providers =
                [
                    new ProviderToggle("agy-quota", "AGY Quota", _ => { }),
                    new ProviderToggle("volume", "Volume", _ => { }),
                    new ProviderToggle("usb", "USB Drives", _ => { }),
                    new ProviderToggle("network", "Network", _ => { }),
                ],
            };

            var sw = new SettingsWindow(bridge);
            try
            {
                // Tab 0: General & Appearance
                sw.SelectTabForTest(0);
                FlushUi(DispatcherPriority.Loaded);
                sw.SelectTabForTest(0);
                record($"settings-general-{suf}.png",
                    RenderControlToPng(sw.RenderRoot, Path.Combine(outDir, $"settings-general-{suf}.png"), sw.Width, sw.Height, pad: 18, darkBackdrop: true));

                // Tab 2: Music & Lyrics (AMLL / LRCLIB + Adaptive Headphone Latency + Timing Banner)
                sw.SelectTabForTest(2);
                FlushUi(DispatcherPriority.Loaded);
                sw.SelectTabForTest(2);
                record($"settings-music-{suf}.png",
                    RenderControlToPng(sw.RenderRoot, Path.Combine(outDir, $"settings-music-{suf}.png"), sw.Width, sw.Height, pad: 18, darkBackdrop: true));

                // Tab 4: About & Private Feedback
                sw.SelectTabForTest(4);
                FlushUi(DispatcherPriority.Loaded);
                sw.SyncUpdateSnapshotForTest(latestSnap);
                sw.SelectTabForTest(4);
                record($"settings-about-{suf}.png",
                    RenderControlToPng(sw.RenderRoot, Path.Combine(outDir, $"settings-about-{suf}.png"), sw.Width, sw.Height, pad: 18, darkBackdrop: true));
            }
            finally
            {
                sw.Close();
            }

            // Warm-cream Xuan-paper Tray Menu
            var tray = new TrayMenuWindow(bridge);
            try
            {
                var sz = tray.PrepareForRenderTest();
                record($"tray-menu-{suf}.png",
                    RenderControlToPng(tray.RenderRoot, Path.Combine(outDir, $"tray-menu-{suf}.png"), sz.Width, sz.Height, pad: 22, darkBackdrop: true));
            }
            finally
            {
                tray.ForceDisposeClose();
            }
        }
    }

    private static void PrepareCompactMusic(IslandWindow win)
    {
        win.Spectrum.SetValues([0.42f, 0.86f, 0.64f, 0.96f, 0.56f, 0.38f]);
        ForceLayout(win.IslandBody, 560, 140);
        double X(FrameworkElement e, double x) => e.TranslatePoint(new Point(x, 0), win.CompactContent).X;
        var left = X(win.CompactArt, win.CompactArt.ActualWidth);
        var right = X(win.Spectrum, 0);
        var center = X(win.CompactTextSlot, win.CompactTextSlot.ActualWidth / 2);
        if (!win.Spectrum.IsVisible || win.Spectrum.ActualWidth <= 0 || right <= left
            || Math.Abs(center - (left + right) / 2) > 0.5)
            throw new InvalidOperationException("Compact music must be centered between artwork and visible spectrum.");
    }

    private static (bool Ok, string Info) RenderRealMorphStrip(IslandWindow win, BitmapSource art, string outputPath)
    {
        Loc.SetLanguage(UiLanguage.En, notify: false);
        win.SetLightSurfaceForTest(false, immediate: true);
        var act = MakeMediaActivity(
            "Cathedral of Light",
            "Miruku Ensemble",
            86.0 / 228.0,
            art,
            Color.FromRgb(0x63, 0xA8, 0xF2));

        win.SetActivityForTest(act, agyRunningOverride: false);
        SnapAndRender(win);
        FlushUi(DispatcherPriority.Render);
        PrepareCompactMusic(win);

        // Sample either side of the title/cover crossfade; settlement is not a fixed timestamp.
        var frames = new List<(string Label, string SizeNote, BitmapSource Shot, double CropH)>();

        BitmapSource Grab()
        {
            ForceLayout(win.IslandBody, 560, Math.Max(140, win.CanvasHeight));
            win.RefreshProgressForTest();
            win.IslandBody.UpdateLayout();
            return TrimTransparent(CaptureElementBitmap(win.IslandBody, 560, Math.Max(140, win.CanvasHeight)));
        }

        frames.Add(("+0 ms", "Compact pill", Grab(), 68));

        win.ToggleExpanded();
        StepFrames(win, 2, 0.016);
        frames.Add(("+32 ms", "Width leads", Grab(), 96));

        StepFrames(win, 11, 0.016);
        frames.Add(("+208 ms", "Height follows", Grab(), 180));

        StepUntilSettled(win, 180, 0.016); // settled expanded card
        WaitForVolumeReady(win);
        frames.Add(("Settled", "Expanded card", Grab(), 196));

        // Reset back to compact
        win.ToggleExpanded();
        SnapAndRender(win);

        const double outW = 540;
        const double padX = 24;
        const double padTop = 22;
        const double gap = 14;
        var outH = padTop + frames.Sum(f => f.CropH + gap) + 12;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb(0xF6, 0xF4, 0xEC),
                Color.FromRgb(0xEE, 0xEA, 0xDF),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, outW, outH));

            var mono = new Typeface(new FontFamily("Consolas, Cascadia Mono, Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
            var ui = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var tagBg = new SolidColorBrush(Color.FromRgb(0xE8, 0xE4, 0xD8));
            var tagBorder = new Pen(new SolidColorBrush(Color.FromArgb(0x28, 0x14, 0x14, 0x13)), 1.0);
            var ink = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x13));
            var muted = new SolidColorBrush(Color.FromRgb(0x6E, 0x6A, 0x61));
            var guide = new Pen(new SolidColorBrush(Color.FromArgb(0x14, 0x14, 0x14, 0x13)), 1.0);

            var y = padTop;
            for (var i = 0; i < frames.Count; i++)
            {
                var (label, note, shot, rowH) = frames[i];
                if (i > 0)
                    dc.DrawLine(guide, new Point(padX, y - (gap / 2.0)), new Point(outW - padX, y - (gap / 2.0)));

                // Subtle monospace badge on the left
                var pillRect = new Rect(padX, y + (rowH / 2.0) - 20, 74, 22);
                dc.DrawRoundedRectangle(tagBg, tagBorder, pillRect, 11, 11);

                var ft = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 11, ink, Scale);
                dc.DrawText(ft, new Point(pillRect.Left + ((pillRect.Width - ft.Width) / 2.0), pillRect.Top + ((pillRect.Height - ft.Height) / 2.0)));

                var fn = new FormattedText(note, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, ui, 10.5, muted, Scale);
                dc.DrawText(fn, new Point(padX + 2, pillRect.Bottom + 5));

                // Draw real WPF island centered horizontally in the right showcase lane
                var laneLeft = 104.0;
                var laneW = outW - laneLeft - 14.0;
                var shotDipW = shot.PixelWidth / Scale;
                var shotDipH = shot.PixelHeight / Scale;
                var drawScale = Math.Min(1.0, Math.Min((laneW - 12.0) / shotDipW, (rowH - 4) / shotDipH));
                var drawW = shotDipW * drawScale;
                var drawH = shotDipH * drawScale;
                var drawX = laneLeft + ((laneW - drawW) / 2.0);
                var drawY = y + ((rowH - drawH) / 2.0);

                dc.PushClip(new RectangleGeometry(new Rect(laneLeft - 6, y - 4, laneW + 12, rowH + 8)));
                dc.DrawImage(shot, new Rect(drawX, drawY, drawW, drawH));
                dc.Pop();

                y += rowH + gap;
            }
        }

        return SaveVisualPng(dv, outW, outH, outputPath);
    }

    private static (bool Ok, string Info) RenderG3CornerGraphic(BitmapSource art, string outputPath)
    {
        const double w = 440;
        const double h = 330;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // Refined dark-slate drafting surface
            var bg = new LinearGradientBrush(
                Color.FromRgb(0x14, 0x15, 0x18),
                Color.FromRgb(0x1C, 0x1E, 0x24),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));

            // Subtle drafting grid
            var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF)), 0.75);
            for (var gx = 28.0; gx < w; gx += 28)
                dc.DrawLine(gridPen, new Point(gx, 0), new Point(gx, h));
            for (var gy = 28.0; gy < h; gy += 28)
                dc.DrawLine(gridPen, new Point(0, gy), new Point(w, gy));

            // Macro zoomed top-left corner of Shima outer shell (real Squircle.Build!)
            var outerRect = new Rect(46, 46, 560, 440);
            var outerRadius = 152.0;
            var outerSquircle = Squircle.Build(outerRect, outerRadius);

            dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x09, 0x09, 0x0B)), null, outerSquircle);
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)), 2.0), outerSquircle);

            // Plain G1 circular arc reference overlaid in warm terracotta dashed stroke
            var plainCircle = new RectangleGeometry(outerRect, outerRadius, outerRadius);
            var plainPen = new Pen(new SolidColorBrush(Color.FromArgb(0xC8, 0xD9, 0x77, 0x57)), 1.6)
            {
                DashStyle = new DashStyle([5, 4], 0),
            };
            dc.DrawGeometry(null, plainPen, plainCircle);

            // Concentric inner G3 artwork card (using real Sunset Cathedral art!)
            const double inset = 54.0;
            var innerRect = new Rect(outerRect.Left + inset, outerRect.Top + inset, 420, 320);
            var innerRadius = outerRadius - inset; // concentric radius
            var innerSquircle = Squircle.Build(innerRect, innerRadius);

            dc.PushClip(innerSquircle);
            dc.DrawImage(art, new Rect(innerRect.Left, innerRect.Top, 360, 360));
            dc.Pop();
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1.25), innerSquircle);

            // Highlight blend-to-arc join nodes on the outer G3 curve
            var accentDot = new SolidColorBrush(Color.FromRgb(0xF6, 0xF4, 0xEC));
            var accentRing = new Pen(new SolidColorBrush(Color.FromRgb(0x63, 0xA8, 0xF2)), 2.0);
            var joinTop = new Point(outerRect.Left + (outerRadius * 0.56), outerRect.Top + (outerRadius * 0.095));
            var joinLeft = new Point(outerRect.Left + (outerRadius * 0.095), outerRect.Top + (outerRadius * 0.56));
            dc.DrawEllipse(accentDot, accentRing, joinTop, 4.0, 4.0);
            dc.DrawEllipse(accentDot, accentRing, joinLeft, 4.0, 4.0);

            // Clean legend pills at top-right
            var mono = new Typeface(new FontFamily("Consolas, Cascadia Mono, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            var white = new SolidColorBrush(Color.FromRgb(0xF6, 0xF4, 0xEC));
            var terra = new SolidColorBrush(Color.FromRgb(0xE8, 0x91, 0x73));

            var legendBg = new SolidColorBrush(Color.FromArgb(0xCC, 0x14, 0x15, 0x18));
            var legendPen = new Pen(new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)), 1.0);
            dc.DrawRoundedRectangle(legendBg, legendPen, new Rect(228, 16, 196, 56), 10, 10);

            dc.DrawLine(new Pen(white, 2.0), new Point(242, 33), new Point(264, 33));
            var t1 = new FormattedText("G3 Squircle (30% blend)", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 10.5, white, Scale);
            dc.DrawText(t1, new Point(272, 26));

            dc.DrawLine(plainPen, new Point(242, 54), new Point(264, 54));
            var t2 = new FormattedText("G1 Circular Arc", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 10.5, terra, Scale);
            dc.DrawText(t2, new Point(272, 47));
        }

        return SaveVisualPng(dv, w, h, outputPath);
    }

    private static (bool Ok, string Info) RenderOgCard(
        BitmapSource appIcon,
        BitmapSource darkLyricElem,
        BitmapSource airpodsElem,
        BitmapSource agyQuotaElem,
        int agyCropH,
        string outputPath)
    {
        // Standard 1200x630 Open Graph (rendered at 1x = 1200x630 crisp, or 2x down? Standard OG is 1200x630)
        const double w = 1200;
        const double h = 630;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // Single unified warm-cream paper canvas — zero seams!
            var bg = new LinearGradientBrush(
                Color.FromRgb(0xF6, 0xF4, 0xEC),
                Color.FromRgb(0xEE, 0xE9, 0xDC),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));

            var framePen = new Pen(new SolidColorBrush(Color.FromArgb(0x18, 0x14, 0x14, 0x13)), 1.2);
            dc.DrawRoundedRectangle(null, framePen, new Rect(24, 24, w - 48, h - 48), 26, 26);

            // Right showcase card panel
            var panelBg = new SolidColorBrush(Color.FromArgb(0x88, 0xFA, 0xF9, 0xF5));
            dc.DrawRoundedRectangle(panelBg, framePen, new Rect(640, 48, 512, 534), 24, 24);

            // Left column: Sunset Bay icon + Shima branding
            var iconRect = new Rect(64, 72, 64, 64);
            dc.PushClip(Squircle.Build(iconRect, 16));
            dc.DrawImage(appIcon, iconRect);
            dc.Pop();

            var mono = new Typeface(new FontFamily("Consolas, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            var serif = new Typeface(new FontFamily("Georgia, SimSun, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var uiBold = new Typeface(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            var ui = new Typeface(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

            var ink = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x13));
            var muted = new SolidColorBrush(Color.FromRgb(0x5E, 0x5A, 0x52));
            var gold = new SolidColorBrush(Color.FromRgb(0xC9, 0x9B, 0x45));

            dc.DrawEllipse(gold, null, new Point(148, 104), 5, 5);
            var ey = new FormattedText("MIT OPEN SOURCE · WINDOWS 10 / 11 · v1.5.0", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 14, muted, 1.0);
            dc.DrawText(ey, new Point(162, 95));

            var title = new FormattedText("Shima 島", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, serif, 76, ink, 1.0);
            dc.DrawText(title, new Point(62, 160));

            var subEn = new FormattedText("Open-Source Dynamic Island for Windows", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, uiBold, 24, ink, 1.0);
            dc.DrawText(subEn, new Point(64, 260));

            var subZh = new FormattedText("开源 Windows 灵动岛 · 全岛 120fps+ 流体形态\nAntigravity 额度 · AirPods 原生电量 · 多源精准歌词", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, ui, 19, muted, 1.0)
            {
                LineHeight = 30,
            };
            dc.DrawText(subZh, new Point(64, 304));

            // Chips
            string[] chips = ["Antigravity (AGY)", "AirPods BLE", "120fps+ · ~0% Idle", "100% Local · Zero Telemetry"];
            double cx = 64, cy = 398;
            var chipBg = new SolidColorBrush(Color.FromRgb(0xFA, 0xF9, 0xF5));
            var chipPen = new Pen(new SolidColorBrush(Color.FromArgb(0x22, 0x14, 0x14, 0x13)), 1.0);
            foreach (var c in chips)
            {
                var ct = new FormattedText(c, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 13.5, muted, 1.0);
                var cw = ct.Width + 28;
                if (cx + cw > 600) { cx = 64; cy += 44; }
                dc.DrawRoundedRectangle(chipBg, chipPen, new Rect(cx, cy, cw, 34), 17, 17);
                dc.DrawText(ct, new Point(cx + 14, cy + 8));
                cx += cw + 12;
            }

            dc.DrawLine(framePen, new Point(64, 520), new Point(600, 520));
            var ft1 = new FormattedText("shima.miruku.tech", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 15, muted, 1.0);
            var ft2 = new FormattedText("github.com/Miruku-H/Shima", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 15, muted, 1.0);
            dc.DrawText(ft1, new Point(64, 540));
            dc.DrawText(ft2, new Point(600 - ft2.Width, 540));

            // Right column: transparent-composited REAL Shima islands centered by exact alpha bounds (ZERO clipping, ZERO seams!)
            var lyricTrim = TrimTransparent(darkLyricElem, padPx: 4);
            var airpodsTrim = TrimTransparent(airpodsElem, padPx: 4);
            var agyTrim = TrimTransparent(agyQuotaElem, padPx: 4);

            double DrawTrimmedCentered(BitmapSource src, double centerX, double topY, double maxW, double maxH)
            {
                var dipW = src.PixelWidth / Scale;
                var dipH = src.PixelHeight / Scale;
                var s = Math.Min(1.0, Math.Min(maxW / dipW, maxH / dipH));
                var dw = dipW * s;
                var dh = dipH * s;
                dc.DrawImage(src, new Rect(centerX - (dw / 2.0), topY, dw, dh));
                return dh;
            }

            // Generous vertical layout strictly inside right panel (x: 640..1152, y: 48..582, centerX = 896)
            var h1 = DrawTrimmedCentered(lyricTrim, 896, 66, 436, 56);
            var h2 = DrawTrimmedCentered(airpodsTrim, 896, 66 + h1 + 16, 404, 130);
            _ = DrawTrimmedCentered(agyTrim, 896, 66 + h1 + 16 + h2 + 16, 416, 276);
        }

        // Render at 1x = 1200x630 exact OG specification
        var rtb = new RenderTargetBitmap(1200, 630, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(outputPath))
            enc.Save(fs);

        var bytes = new FileInfo(outputPath).Length;
        return (bytes > 8192, $"1200x630, {bytes}B");
    }

    private static (bool Ok, string Info) RenderReadmeHeroBanner(
        BitmapSource darkLyricElem,
        BitmapSource darkMusicElem,
        BitmapSource whiteOrbElem,
        BitmapSource whiteDockElem,
        double clockWidth,
        string outputPath)
    {
        const double w = 960;
        const double h = 340;
        const double mid = w / 2.0;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // Left half: Warm-cream light desktop (shows Dark Shima islands)
            var leftBg = new LinearGradientBrush(
                Color.FromRgb(0xF6, 0xF4, 0xEC),
                Color.FromRgb(0xEB, 0xE6, 0xD9),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(leftBg, null, new Rect(0, 0, mid, h));

            // Right half: Deep midnight desktop (shows Adaptive White Shima islands)
            var rightBg = new LinearGradientBrush(
                Color.FromRgb(0x13, 0x15, 0x19),
                Color.FromRgb(0x1D, 0x21, 0x28),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(rightBg, null, new Rect(mid, 0, mid, h));

            // Subtle divider line
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(0x26, 0x80, 0x80, 0x80)), 1.0), new Point(mid, 0), new Point(mid, h));

            var mono = new Typeface(new FontFamily("Consolas, Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
            var leftCap = new FormattedText("LIGHT DESKTOP  ·  DARK ISLAND", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 10.5, new SolidColorBrush(Color.FromRgb(0x6C, 0x67, 0x5D)), Scale);
            var rightCap = new FormattedText("DARK DESKTOP  ·  ADAPTIVE WHITE ISLAND", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 10.5, new SolidColorBrush(Color.FromRgb(0x98, 0xA0, 0xAE)), Scale);
            dc.DrawText(leftCap, new Point(24, 18));
            dc.DrawText(rightCap, new Point(mid + 24, 18));

            // The detached orb extends only the right edge of the top clock capture.
            var lyricTrim = TrimTransparent(darkLyricElem, padPx: 6);
            var musicTrim = TrimTransparent(darkMusicElem, padPx: 6);
            var orbTrim = TrimTransparent(whiteOrbElem, padPx: 0);
            var dockTrim = TrimTransparent(whiteDockElem, padPx: 6);

            double DrawTrimmed(BitmapSource src, double centerX, double topY, double drawScale)
            {
                var dw = (src.PixelWidth / Scale) * drawScale;
                var dh = (src.PixelHeight / Scale) * drawScale;
                dc.DrawImage(src, new Rect(centerX - (dw / 2.0), topY, dw, dh));
                return dh;
            }

            // Left half: exact centerX = mid / 2.0 = 240, generous vertical spacing with zero clipping
            var leftTopH = DrawTrimmed(lyricTrim, mid / 2.0, 62, 0.95);
            var leftBottomH = DrawTrimmed(musicTrim, mid / 2.0, 62 + leftTopH + 22, 0.92);

            // Both clocks use native scale and the same axis. The toolbar is symmetric;
            // anchor the upper frame by the clock alone, leaving the orb outside that axis.
            var clockAxis = mid + mid / 2;
            var orbCenter = clockAxis + (orbTrim.Width - clockWidth) / 2;
            static double Snap(double y) => Math.Round(y * Scale) / Scale;
            _ = DrawTrimmed(orbTrim, orbCenter, Snap(62 + (leftTopH - orbTrim.Height) / 2), 1.0);
            _ = DrawTrimmed(dockTrim, clockAxis, Snap(62 + leftTopH + 22 + (leftBottomH - dockTrim.Height) / 2), 1.0);
        }

        return SaveVisualPng(dv, w, h, outputPath);
    }

    // ===== Snapshot Builders =====

    private static BitmapSource LoadCroppedArtwork(string path, double rx, double ry, double rw, double rh)
    {
        var src = LoadImage(path);
        var x = (int)(src.PixelWidth * rx);
        var y = (int)(src.PixelHeight * ry);
        var side = Math.Min((int)(src.PixelWidth * rw), (int)(src.PixelHeight * rh));
        side = Math.Min(side, Math.Min(src.PixelWidth - x, src.PixelHeight - y));
        var cropped = new CroppedBitmap(src, new Int32Rect(x, y, side, side));
        cropped.Freeze();
        return cropped;
    }

    private static BitmapSource LoadImage(string path)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(path, UriKind.Absolute);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static IslandActivity MakeClockActivity(string time, string date) => new()
    {
        Id = $"clock:{time}",
        ProviderId = "clock",
        Priority = ActivityPriority.Low,
        Glyph = "",
        Title = time,
        Subtitle = date,
        WantsMainSlot = true,
    };

    private static IslandActivity MakeMediaActivity(
        string title,
        string artist,
        double progress,
        ImageSource art,
        Color accent,
        string? lyric = null,
        string? lyricSub = null) => new()
    {
        Id = $"media:{title}",
        ProviderId = "media",
        Priority = ActivityPriority.Normal,
        Glyph = "\uE8D6",
        Title = title,
        Subtitle = artist,
        Artwork = art,
        AccentColor = accent,
        Progress = progress,
        HasTransportControls = true,
        IsPlaying = true,
        Lyric = lyric,
        LyricSub = lyricSub,
        Cue = lyric is not null ? new LyricCue(TimeSpan.FromSeconds(42), 1) : null,
        LyricPosition = TimeSpan.FromSeconds(44),
        WantsMainSlot = true,
    };

    private static IslandActivity MakeBatteryActivity() => new()
    {
        Id = "power:peek",
        ProviderId = "power",
        Priority = ActivityPriority.Low,
        Glyph = "\uE83E",
        Title = "Battery 92%",
        Subtitle = "Charging · Energy Saver · L 92% R 88%",
        AccentColor = Color.FromRgb(0xF5, 0xB8, 0x2E),
        Progress = 0.92,
        WantsMainSlot = true,
    };

    private sealed class DemoPowerSaverBackend : IPowerSaverBackend
    {
        public PowerSaverHardwareSnapshot ReadSnapshot() => new(
            HasSystemPower: true,
            HasBattery: true,
            IsOnAcPower: true,
            BatteryPercent: 92,
            LegacyBatterySaverFlag: false,
            WinRtEnergySaverOn: true,
            SupportsWnfEnergySaver: true,
            WnfEnergySaverOn: true,
            DcThresholdPercent: 20,
            CanWriteDcThreshold: false,
            SchemeId: null,
            WnfStateValue: 1,
            WnfOverrideValue: 1);

        public bool TrySetWnfEnergySaver(bool enable, out int errorCode) { errorCode = 0; return true; }
        public void Subscribe(Action onChanged) { }
        public void Unsubscribe() { }
        public void Dispose() { }
    }

    private static IslandActivity MakeRainWeatherActivity() => new()
    {
        Id = "weather:forecast",
        ProviderId = "weather",
        Priority = ActivityPriority.Low,
        Glyph = "\uE753",
        Title = "18° · Light rain",
        Subtitle = "Feels 17° · rain in 15m, easing in 2h",
        Chart = [0.18, 0.34, 0.56, 0.78, 0.92, 0.84, 0.62, 0.42, 0.24, 0.14, 0.08, 0.06],
        ChartCaption = "Next 3 h · 15 min per bar",
        ChartFrom = 1,
        ChartTo = 7,
        WantsMainSlot = true,
    };

    private static IslandActivity MakeAgyPeekActivity() => new()
    {
        Id = "agy-quota:peek",
        ProviderId = AgyQuotaProvider.ProviderKey,
        Priority = ActivityPriority.Low,
        Glyph = "\uE9D9",
        Title = "G4 Neon · High",
        Subtitle = "Gemini 5h 68% · 4h 12m",
        AccentColor = Color.FromRgb(0x34, 0xC7, 0x59),
        WantsMainSlot = true,
    };

    private static AgyQuotaSnapshot MakeModernAgySnapshot(long nowMs)
    {
        var baseSnap = AgyQuotaProvider.CreateDemoSnapshot(nowMs);
        var updatedPools = new List<AgyPoolGroup>();
        for (var i = 0; i < baseSnap.Pools.Count; i++)
        {
            var p = baseSnap.Pools[i];
            updatedPools.Add(i == 0
                ? p with { FiveHourEstimatedDepletion = TimeSpan.FromMinutes(48) }
                : p);
        }

        var updatedAccounts = new List<AgyAccountQuota>();
        foreach (var acct in baseSnap.Accounts)
        {
            var alias = acct.Index == 1 ? "Alt" : "Main";
            var pools = acct.IsActive ? updatedPools : acct.Pools;
            updatedAccounts.Add(acct with
            {
                AccountKey = $"acct-{acct.Index}",
                Alias = alias,
                Pools = pools,
            });
        }

        var modernModels = new AgyModelUsage[]
        {
            new("Gemini 4 Neon (High)", AgyQuotaFormat.ShortenModelName("Gemini 4 Neon (High)"), "gemini", 428, 86_400_000, nowMs - 30_000, true),
            new("Gemini 4 Hydrogen (XHigh)", AgyQuotaFormat.ShortenModelName("Gemini 4 Hydrogen (XHigh)"), "gemini", 312, 64_200_000, nowMs - (4L * 60 * 1000), false),
            new("Gemini 4 Flash (Medium)", AgyQuotaFormat.ShortenModelName("Gemini 4 Flash (Medium)"), "gemini", 694, 41_850_000, nowMs - (12L * 60 * 1000), false),
            new("Claude Opus 5.5 (High)", AgyQuotaFormat.ShortenModelName("Claude Opus 5.5 (High)"), "3p", 26, 2_140_000, nowMs - (25L * 60 * 1000), false),
        };

        return baseSnap with
        {
            Pools = updatedPools,
            Accounts = updatedAccounts,
            TopModels = modernModels,
            ActiveModelName = "Gemini 4 Neon (High)",
            ActiveModelShortName = "G4 Neon · High",
            FiveHourEstimatedDepletion = TimeSpan.FromMinutes(48),
            Running =
            [
                new("demo-conv-1", "Gemini 4 Neon (High)", "G4 Neon · High", "gemini", "generating"),
                new("demo-conv-2", "Gemini 4 Neon (High)", "G4 Neon · High", "gemini", "tool"),
                new("demo-conv-3", "Claude Opus 5.5 (High)", "Opus 5.5 · High", "3p", "generating"),
            ],
        };
    }

    private static List<IslandView> BuildSampleViews(
        IslandWindow win,
        IslandActivity agyPeek,
        IslandActivity weatherPeek,
        IslandActivity batteryPeek) =>
    [
        new("\uE8D6", Loc.Island.ViewMusic, "media", () => null),
        new("\uE753", Loc.Island.ViewWeather, "weather", () => weatherPeek),
        new("\uE823", Loc.Island.ViewClock, "clock", () => MakeClockActivity("10:42", "Thu, Dec 17")),
        new("\uE83E", Loc.Island.ViewBattery, "power", () => batteryPeek),
        new("\uE9D9", Loc.Island.ViewAgyQuota, AgyQuotaProvider.ProviderKey, () => agyPeek),
        new("\uE8C8", Loc.Island.ViewClipboard, "shelf:clipboard", () => null, () => win.OpenShelf(ShelfMode.Clipboard)),
        new("\uE8B7", Loc.Island.ViewFiles, "shelf:files", () => null, () => win.OpenShelf(ShelfMode.Files)),
    ];

    // ===== WPF Offscreen Rendering Helpers =====

    private static BitmapSource TrimTransparent(BitmapSource src, int padPx = 4)
    {
        var w = src.PixelWidth;
        var h = src.PixelHeight;
        var stride = w * 4;
        var pixels = new byte[stride * h];
        src.CopyPixels(pixels, stride, 0);

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (var y = 0; y < h; y++)
        {
            var row = y * stride;
            for (var x = 0; x < w; x++)
            {
                if (pixels[row + (x * 4) + 3] > 6)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY) return src;
        minX = Math.Max(0, minX - padPx);
        minY = Math.Max(0, minY - padPx);
        maxX = Math.Min(w - 1, maxX + padPx);
        maxY = Math.Min(h - 1, maxY + padPx);

        var crop = new CroppedBitmap(src, new Int32Rect(minX, minY, maxX - minX + 1, maxY - minY + 1));
        crop.Freeze();
        return crop;
    }

    private static BitmapSource CaptureElementBitmap(FrameworkElement element, double canvasW, double canvasH)
    {
        ForceLayout(element, canvasW, canvasH);
        var pxW = Math.Max(1, (int)Math.Ceiling(canvasW * Scale));
        var pxH = Math.Max(1, (int)Math.Ceiling(canvasH * Scale));
        var rtb = new RenderTargetBitmap(pxW, pxH, 96.0 * Scale, 96.0 * Scale, PixelFormats.Pbgra32);
        rtb.Render(element);
        rtb.Freeze();
        return rtb;
    }

    private static (bool Ok, string Info) RenderIslandPng(
        FrameworkElement element,
        IslandWindow win,
        string outputPath,
        double canvasW,
        double canvasH,
        int cropW,
        int cropH,
        bool darkBackdrop,
        bool refreshProgress = false,
        bool alignTop = false)
    {
        ForceLayout(element, canvasW, canvasH);
        if (refreshProgress)
        {
            win.RefreshProgressForTest();
            element.UpdateLayout();
        }

        return FrameIsland(CaptureElementBitmap(element, canvasW, canvasH), outputPath, cropW, cropH, darkBackdrop);
    }

    private static (bool Ok, string Info) FrameIsland(BitmapSource elemRtb, string outputPath, int cropW, int cropH, bool darkBackdrop)
    {
        var trimmed = TrimTransparent(elemRtb, padPx: 6);
        var trimDipW = trimmed.PixelWidth / Scale;
        var trimDipH = trimmed.PixelHeight / Scale;

        // Guarantee generous padding around the real rendered island so zero borders/shadows are clipped
        var finalW = Math.Max(cropW, (int)Math.Ceiling(trimDipW + 44));
        var finalH = Math.Max(cropH, (int)Math.Ceiling(trimDipH + 36));
        var drawX = (finalW - trimDipW) / 2.0;
        var drawY = (finalH - trimDipH) / 2.0;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            Brush bg = darkBackdrop
                ? new LinearGradientBrush(Color.FromRgb(0x14, 0x16, 0x1A), Color.FromRgb(0x1E, 0x22, 0x29), new Point(0, 0), new Point(1, 1))
                : new LinearGradientBrush(Color.FromRgb(0xF6, 0xF4, 0xEC), Color.FromRgb(0xEB, 0xE7, 0xDC), new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, finalW, finalH));
            dc.DrawImage(trimmed, new Rect(drawX, drawY, trimDipW, trimDipH));
        }

        return SaveVisualPng(dv, finalW, finalH, outputPath);
    }

    private static (bool Ok, string Info) RenderControlToPng(
        FrameworkElement element,
        string outputPath,
        double width,
        double height,
        double pad,
        bool darkBackdrop)
    {
        ForceLayout(element, width, height);
        var elemRtb = CaptureElementBitmap(element, width, height);

        var totalW = width + (pad * 2);
        var totalH = height + (pad * 2);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            Brush bg = darkBackdrop
                ? new LinearGradientBrush(Color.FromRgb(0x16, 0x19, 0x20), Color.FromRgb(0x20, 0x24, 0x2E), new Point(0, 0), new Point(1, 1))
                : new LinearGradientBrush(Color.FromRgb(0xF6, 0xF4, 0xEC), Color.FromRgb(0xE9, 0xE5, 0xDA), new Point(0, 0), new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, totalW, totalH));
            dc.DrawImage(elemRtb, new Rect(pad, pad, width, height));
        }

        return SaveVisualPng(dv, totalW, totalH, outputPath);
    }

    private static (bool Ok, string Info) SaveVisualPng(Visual dv, double widthDip, double heightDip, string outputPath)
    {
        var pxW = Math.Max(1, (int)Math.Ceiling(widthDip * Scale));
        var pxH = Math.Max(1, (int)Math.Ceiling(heightDip * Scale));
        var rtb = new RenderTargetBitmap(pxW, pxH, 96.0 * Scale, 96.0 * Scale, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return SaveBitmapPng(rtb, outputPath);
    }

    private static (bool Ok, string Info) SaveBitmapPng(BitmapSource rtb, string outputPath)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(outputPath))
            enc.Save(fs);

        var bytes = new FileInfo(outputPath).Length;
        return (bytes > 2048, $"{rtb.PixelWidth}x{rtb.PixelHeight}, {bytes}B");
    }

    private static void WaitForVolumeReady(IslandWindow win)
    {
        var slider = win.MusicVolume.Template?.FindName("Level", win.MusicVolume) as Slider;
        for (var i = 0; i < 60; i++)
        {
            FlushUi(DispatcherPriority.Background);
            slider ??= win.MusicVolume.Template?.FindName("Level", win.MusicVolume) as Slider;
            if (slider is { IsEnabled: true }) break;
            Thread.Sleep(5);
        }
    }

    private static void ForceLayout(FrameworkElement elem, double w, double h)
    {
        elem.Measure(new Size(w, h));
        elem.Arrange(new Rect(0, 0, w, h));
        elem.UpdateLayout();
    }

    private static void StepFrames(IslandWindow win, int count, double dt = 0.016)
    {
        for (var i = 0; i < count; i++)
            win.StepRenderFrameForTest(dt);
    }

    private static void StepUntilSettled(IslandWindow win, int maxFrames = 200, double dt = 0.016)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
            win.StepRenderFrameForTest(dt);
        win.StepRenderFrameForTest(0.0);
    }

    private static void SnapAndRender(IslandWindow win)
    {
        StepUntilSettled(win, 200);
        FlushUi(DispatcherPriority.Background);
    }

    private static void FlushUi(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static T RunSta<T>(Func<T> action)
    {
        T? result = default;
        Exception? error = null;
        var sta = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(60_000))
            throw new TimeoutException("STA thread timed out (60s)");
        if (error is not null)
            throw error;
        return result!;
    }
}
