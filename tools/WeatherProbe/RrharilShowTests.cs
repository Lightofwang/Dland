using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Rendering;

namespace WeatherProbe;

internal static class RrharilShowTests
{
    internal static bool Run(string? shotDir = null)
    {
        var passed = 0;
        var failed = 0;

        void Check(string name, bool ok, string detail = "")
        {
            if (ok)
            {
                passed++;
                Console.WriteLine($"  [PASS] {name}" + (string.IsNullOrEmpty(detail) ? "" : $" ({detail})"));
            }
            else
            {
                failed++;
                Console.WriteLine($"  [FAIL] {name}" + (string.IsNullOrEmpty(detail) ? "" : $" ({detail})"));
            }
        }

        Console.WriteLine("=== RrharilShowTests (Phigros 单曲五幕彩蛋 + 展开徽章) ===");

        // 1. 全平台 Phigros 版本严格匹配与非游戏版排除
        var matchPositive =
            RrharilTrackMatcher.IsPhigrosRrharil("Rrhar'il", "Team Grimoire", "Rrhar'il", TimeSpan.FromSeconds(132.63))
            && RrharilTrackMatcher.IsPhigrosRrharil("Rrhar’il", "Team Grimoire", null, TimeSpan.FromSeconds(132.0))
            && RrharilTrackMatcher.IsPhigrosRrharil("[Official] Team Grimoire - Rrhar'il (game ver.)[from Phigros]", "YouTube Channel", null, TimeSpan.FromSeconds(133.0))
            && RrharilTrackMatcher.IsPhigrosRrharil("Rrhar'il (game ver.)", "Team Grimoire", "Phigros", null)
            && RrharilTrackMatcher.IsPhigrosRrharil("Rrhar'il [Phigros]", "Team Grimoire", null, null);

        var matchNegative =
            !RrharilTrackMatcher.IsPhigrosRrharil("Rrhar'il", "Team Grimoire", "Rrhar'il", TimeSpan.FromSeconds(252.0))
            && !RrharilTrackMatcher.IsPhigrosRrharil("Rrhar'il (Extended ver.)", "Team Grimoire", null, TimeSpan.FromSeconds(132.6))
            && !RrharilTrackMatcher.IsPhigrosRrharil("Rrhar'il (Original)", "Team Grimoire", null, TimeSpan.FromSeconds(132.6))
            && !RrharilTrackMatcher.IsPhigrosRrharil("Rrhar'il (Piano Cover)", "Team Grimoire", null, TimeSpan.FromSeconds(132.6))
            && !RrharilTrackMatcher.IsPhigrosRrharil("Rrhar'il", "Team Grimoire", "Rrhar'il", null)
            && !RrharilTrackMatcher.IsPhigrosRrharil("Rrhar'il", "Random Artist", null, TimeSpan.FromSeconds(132.6))
            && !RrharilTrackMatcher.IsPhigrosRrharil("Igallta", "Se-U-Ra", "Phigros", TimeSpan.FromSeconds(132.6));

        Check("全平台 Phigros 版本匹配与原曲/加长版/翻唱严格排除", matchPositive && matchNegative,
            $"pos={matchPositive}, neg={matchNegative}");

        // 2. 五幕时间轴、右滑严格平行与 02:10.105 敲钟 φ 精确卡点
        var fClock = RrharilTrackMatcher.EvaluateFrame(2.4);
        var fTitle = RrharilTrackMatcher.EvaluateFrame(7.2);
        var fAtMid = RrharilTrackMatcher.EvaluateFrame(9.1);
        var fPhrase = RrharilTrackMatcher.EvaluateFrame(15.5);
        var fNormal = RrharilTrackMatcher.EvaluateFrame(60.0);
        var fBeforeBell = RrharilTrackMatcher.EvaluateFrame(130.05);
        var fAtBell = RrharilTrackMatcher.EvaluateFrame(130.11);

        var slideParallel = true;
        for (var i = 0; i <= 50; i++)
        {
            var ts = RrharilChoreography.ExtendAtSeconds + (RrharilChoreography.ExtendDurationSeconds * (i / 50.0));
            var fs = RrharilTrackMatcher.EvaluateFrame(ts);
            if (Math.Abs(fs.PillHeight - 54.0) > 1e-4) slideParallel = false;
        }

        var beatPulseOk = RrharilTrackMatcher.EvaluateBeatScale(1.263 + 0.044) > RrharilTrackMatcher.EvaluateBeatScale(1.263) + 0.015;
        var phasesOk = fClock.Phase == RrharilPhase.Clock
            && fTitle.Phase == RrharilPhase.Title
            && fAtMid.Phase == RrharilPhase.At
            && fPhrase.Phase == RrharilPhase.Phrase && Math.Abs(fPhrase.PillWidth - 346.0) < 0.1 && Math.Abs(fPhrase.PillHeight - 74.0) < 0.1
            && fNormal.Phase == RrharilPhase.Normal && !fNormal.IsOverrideActive
            && fBeforeBell.Phase == RrharilPhase.Normal
            && fAtBell.Phase == RrharilPhase.Phi && Math.Abs(fAtBell.PillHeight - 59.0) < 0.1;

        Check("五幕时间轴、右滑恒高平行（54px 零波动）、重拍缩放与 02:10.105 敲钟 φ",
            phasesOk && slideParallel && beatPulseOk,
            $"phases={phasesOk}, parallel={slideParallel}, beat={beatPulseOk}");

        // 2b. 听感时间轴口径统一（含耳机手动偏移、动画前瞻与管道自校准夹紧）+ 先发新曲时间轴不误杀 2 秒 + 已知时长首帧兜底
        {
            var rawPos = TimeSpan.FromSeconds(14.0);
            var audiblePos = Shima.Providers.MediaSessionProvider.ComputeAudibleTrackPosition(
                rawPos,
                sourceAppId: "cloudmusic.exe",
                offsetMs: -323,
                outputLatencyMs: 188,
                pipelineCalibrationDeltaMs: 40,
                genreTag: "NCM-1890892652");
            var lyricPos = Shima.Providers.MediaSessionProvider.ComputeLyricQueryPosition(
                rawPos,
                sourceAppId: "cloudmusic.exe",
                offsetMs: -323,
                outputLatencyMs: 188,
                pipelineCalibrationDeltaMs: 40,
                genreTag: "NCM-1890892652");
            var syncExactOk = Math.Abs((audiblePos - lyricPos).TotalMilliseconds) < 0.01
                && audiblePos > TimeSpan.FromSeconds(13.89);

            var tSwitch = new DateTime(2026, 12, 19, 8, 0, 10, DateTimeKind.Utc);
            var earlyNewTimelineUtc = tSwitch.AddMilliseconds(-60);
            var staleOldTimelineUtc = tSwitch.AddSeconds(-5);
            // 播放器先推新曲时间轴（pos=0.1s, dur=132.6s）再推新曲名：不得误判为上一首旧时间轴而封杀 2 秒
            var earlyNewAllowed = !Shima.Providers.MediaSessionProvider.IsStalePreSwitchTimeline(
                switchedFromPreviousTrack: true,
                trackChangedUtc: tSwitch,
                trackChangedTickMs: 100_000,
                prevTrackTimelineUpdatedUtc: earlyNewTimelineUtc,
                sampleUpdatedUtc: earlyNewTimelineUtc,
                nowTick: 100_060,
                sampleRaw: TimeSpan.FromMilliseconds(100),
                prevTrackDuration: TimeSpan.FromSeconds(240),
                sampleDuration: TimeSpan.FromSeconds(132.6));
            // 真正的上一首陈旧时间轴（pos=165s, dur=240s, 5s 前更新）仍必须拦截
            var genuineStaleBlocked = Shima.Providers.MediaSessionProvider.IsStalePreSwitchTimeline(
                switchedFromPreviousTrack: true,
                trackChangedUtc: tSwitch,
                trackChangedTickMs: 100_000,
                prevTrackTimelineUpdatedUtc: staleOldTimelineUtc,
                sampleUpdatedUtc: staleOldTimelineUtc,
                nowTick: 100_060,
                sampleRaw: TimeSpan.FromSeconds(165),
                prevTrackDuration: TimeSpan.FromSeconds(240),
                sampleDuration: TimeSpan.FromSeconds(240));

            // RecentMediaStore 同版本已知时长零 I/O 兜底（不同 NCM-ID 不串时长）
            var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-rr-dur-{Guid.NewGuid():N}");
            var storeLookupOk = false;
            try
            {
                var store = new RecentMediaStore(tmpDir);
                store.RecordTrack("Rrhar'il", "Team Grimoire", "Rrhar'il", "cloudmusic.exe",
                    sourceTrackId: "ncm:1890892652", durationSeconds: 132.6);
                var hit = store.TryLookupKnownDuration("Rrhar'il", "Team Grimoire", "cloudmusic.exe", "Rrhar'il", "ncm:1890892652");
                var missDiffId = store.TryLookupKnownDuration("Rrhar'il", "Team Grimoire", "cloudmusic.exe", "Rrhar'il", "ncm:999999");
                storeLookupOk = hit is { } d && Math.Abs(d.TotalSeconds - 132.6) < 0.05 && missDiffId is null;
            }
            finally
            {
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }

            Check("听感时间轴含耳机偏移/前瞻与歌词零偏差、先发新时间轴不误杀、历史已知时长首帧精准兜底",
                syncExactOk && earlyNewAllowed && genuineStaleBlocked && storeLookupOk,
                $"sync={syncExactOk}({audiblePos.TotalSeconds:F3}s vs {lyricPos.TotalSeconds:F3}s), earlyNew={earlyNewAllowed}, staleBlk={genuineStaleBlocked}, store={storeLookupOk}");
        }

        // 3. 内嵌贴图、SimHei 字形与 20fps 视频帧包加载与释放（STA 线程）
        var staOk = RunOnSta(() =>
        {
            var flick = RrharilAssets.GetFlickSprite();
            var phi = RrharilAssets.GetPhiSprite();
            var glyphs = RrharilAssets.GetPhraseGeometry();
            var frame0 = RrharilAssets.GetVideoFrameAt(0.25);
            var frame3 = RrharilAssets.GetVideoFrameAt(3.0);
            RrharilAssets.ReleaseVideoFrames();
            var frameReload = RrharilAssets.GetVideoFrameAt(5.0);

            var assetsOk = flick is { PixelWidth: 989, PixelHeight: 200 }
                && phi is { PixelWidth: 256, PixelHeight: 256 }
                && glyphs.Children.Count == 11
                && frame0 is { PixelWidth: 240, PixelHeight: 160 }
                && frame3 is { PixelWidth: 240, PixelHeight: 160 }
                && frameReload is { PixelWidth: 240, PixelHeight: 160 };
            Check("内嵌资源加载（Phigros 原版滑键 / 黄色 φ / 11 字黑体轮廓 / 200 帧动态视频与释放重载）", assetsOk,
                $"flick={flick?.PixelWidth}x{flick?.PixelHeight}, phi={phi?.PixelWidth}x{phi?.PixelHeight}, glyphs={glyphs.Children.Count}, vid={frame3?.PixelWidth}x{frame3?.PixelHeight}");

            // 4. ActivityScheduler SongShowPhase 唤醒与真窗口渲染（深浅双主题 + 展开 φ 徽章）
            var provider = new FakeMediaProvider();
            using var scheduler = new ActivityScheduler();
            scheduler.Register(provider);
            var wakeCount = 0;
            scheduler.WinnerChanged += _ => Interlocked.Increment(ref wakeCount);

            var baseAct = new IslandActivity
            {
                Id = "media:current",
                ProviderId = "media",
                Title = "Rrhar'il",
                Subtitle = "Team Grimoire",
                AlbumTitle = "Rrhar'il",
                TrackDuration = TimeSpan.FromSeconds(132.63),
                TrackPosition = TimeSpan.FromSeconds(60.0),
                Progress = 60.0 / 132.63,
                Artwork = CreateCoverBitmap(),
                HasTransportControls = true,
                IsPlaying = true,
                IsInstrumental = true,
                WantsMainSlot = true,
            };
            provider.Push(baseAct);
            var wakesBeforeBell = wakeCount;
            provider.Push(baseAct with { TrackPosition = TimeSpan.FromSeconds(130.15) });
            var bellWokeScheduler = wakeCount > wakesBeforeBell
                && (scheduler.Peek()?.SongShowPhase == RrharilPhase.Phi);
            Check("ActivityScheduler 在 02:10.105 Normal→Phi 跃迁必唤醒 UI", bellWokeScheduler,
                $"wakes={wakesBeforeBell}->{wakeCount}, phase={scheduler.Peek()?.SongShowPhase}");

            long nowMs = 1_000_000;
            var win = new IslandWindow();
            try
            {
                win.ClockMsOverrideForTest = () => nowMs;
                win.Width = 880;
                win.Height = 200;

                // 4a. 切歌淡入兼容：从常规曲目（40px 高）切入 Rrhar'il 时，首帧必须弹簧平滑展开 + 交叉淡入，绝不一帧 SnapTo 硬切
                var normalPrevTrack = baseAct with
                {
                    Title = "Previous Normal Track",
                    Subtitle = "Other Artist",
                    AlbumTitle = "Other Album",
                    TrackDuration = TimeSpan.FromSeconds(210),
                    TrackPosition = TimeSpan.FromSeconds(50),
                    Progress = 50.0 / 210.0,
                    IsInstrumental = false,
                };
                win.SetActivityForTest(normalPrevTrack);
                StepFrames(win, ref nowMs, 35);
                var prevH = win.RrharilCurrentPillHeightForTest;

                win.SetActivityForTest(baseAct with { TrackPosition = TimeSpan.FromSeconds(0.25), Progress = 0.25 / 132.63 });
                StepFrames(win, ref nowMs, 1);
                var hFrame1 = win.RrharilCurrentPillHeightForTest;
                var enterFrame1 = win.RrharilEnterProgressForTest;
                var rrOpFrame1 = win.RrharilShow.Opacity;
                var artOpFrame1 = win.CompactArt.Opacity;

                StepFrames(win, ref nowMs, 30);
                var hSettled = win.RrharilCurrentPillHeightForTest;
                var enterSettled = win.RrharilEnterProgressForTest;
                var artOpSettled = win.CompactArt.Opacity;

                var smoothEntryOk = prevH < 45.0
                    && hFrame1 > prevH && hFrame1 < 61.0
                    && enterFrame1 > 0.01 && enterFrame1 < 0.35
                    && rrOpFrame1 < 0.5 && artOpFrame1 > 0.5
                    && hSettled > 62.5 && enterSettled >= 0.99 && artOpSettled < 0.05;
                Check("切歌进场弹簧平滑展开（40→64px 不硬切）且与常规胶囊交叉淡入淡出", smoothEntryOk,
                    $"h={prevH:F1}->{hFrame1:F1}->{hSettled:F1}, enter={enterFrame1:F2}->{enterSettled:F2}, rrOp1={rrOpFrame1:F2}, artOp={artOpFrame1:F2}->{artOpSettled:F2}");

                // 4b. At 阶段后台预加载 frames.bin，消除 13.895s 当拍 UI 线程冷加载阻塞
                RrharilAssets.ReleaseVideoFrames();
                var releasedBeforePreload = !RrharilAssets.IsVideoFramePackLoadedForTest;
                win.ForceRrharilTimeForTest(9.5);
                StepFrames(win, ref nowMs, 2);
                var swPreload = System.Diagnostics.Stopwatch.StartNew();
                while (!RrharilAssets.IsVideoFramePackLoadedForTest && swPreload.ElapsedMilliseconds < 2000)
                    Thread.Sleep(15);
                var preloadedInAt = releasedBeforePreload && RrharilAssets.IsVideoFramePackLoadedForTest;
                Check("At 阶段后台静默预加载 1.5MB 动态帧包（第 4 幕 13.895s 当拍零阻塞）", preloadedInAt,
                    $"released={releasedBeforePreload}, loaded={RrharilAssets.IsVideoFramePackLoadedForTest}, waitMs={swPreload.ElapsedMilliseconds}");

                win.SetActivityForTest(baseAct with { TrackPosition = TimeSpan.FromSeconds(2.4) });
                win.ForceRrharilTimeForTest(2.4);
                StepFrames(win, ref nowMs, 4);
                var clockActive = win.IsRrharilShowActiveForTest && win.RrharilFrameForTest.Phase == RrharilPhase.Clock;

                if (!string.IsNullOrEmpty(shotDir))
                {
                    Directory.CreateDirectory(shotDir);
                    SaveShot(win, Path.Combine(shotDir, "rrharil_clock_dark.png"), Color.FromRgb(0x18, 0x16, 0x22));
                }

                // 开场 0..1.28s 往上的判定线（L1/L5/L6）必须完整贯穿 310px 胶囊左右，绝不在胶囊中部截断
                win.ForceRrharilTimeForTest(96.0 * RrharilChoreography.TickUnitSeconds);
                StepFrames(win, ref nowMs, 4);
                if (!string.IsNullOrEmpty(shotDir))
                    SaveShot(win, Path.Combine(shotDir, "rrharil_opening_lines_dark.png"), Color.FromRgb(0x18, 0x16, 0x22));

                var openingLinesFullSpanOk = VerifyOpeningLinesNotTruncated(win, out var openingDetail);
                Check("开场向上扫动判定线（L1/L5/L6）完整贯穿整个胶囊左右，零截断", openingLinesFullSpanOk, openingDetail);

                win.ForceRrharilTimeForTest(10.5);
                StepFrames(win, ref nowMs, 4);
                var atActive = win.IsRrharilShowActiveForTest
                    && win.RrharilFrameForTest.Phase == RrharilPhase.At
                    && Math.Abs(win.RrharilFrameForTest.PillHeight - 54.0) < 0.05;

                win.ForceRrharilTimeForTest(16.9);
                StepFrames(win, ref nowMs, 4);
                var phraseActive = win.IsRrharilShowActiveForTest
                    && win.RrharilFrameForTest.Phase == RrharilPhase.Phrase
                    && win.RrharilGlowOverlay.Visibility == Visibility.Visible;

                if (!string.IsNullOrEmpty(shotDir))
                    SaveShot(win, Path.Combine(shotDir, "rrharil_phrase_dark.png"), Color.FromRgb(0x18, 0x16, 0x22));

                win.ForceRrharilTimeForTest(130.55);
                StepFrames(win, ref nowMs, 4);
                var phiActive = win.IsRrharilShowActiveForTest
                    && win.RrharilFrameForTest.Phase == RrharilPhase.Phi
                    && win.RrharilGlowOverlay.Visibility == Visibility.Collapsed;

                if (!string.IsNullOrEmpty(shotDir))
                    SaveShot(win, Path.Combine(shotDir, "rrharil_phi_dark.png"), Color.FromRgb(0x18, 0x16, 0x22));

                // 切换浅色主题截屏验收 Clock / AT 17 / Phrase / Expanded Emblem
                win.SetLightSurfaceForTest(light: true, immediate: true);
                StepFrames(win, ref nowMs, 4);

                if (!string.IsNullOrEmpty(shotDir))
                {
                    win.ForceRrharilTimeForTest(2.4);
                    StepFrames(win, ref nowMs, 4);
                    SaveShot(win, Path.Combine(shotDir, "rrharil_clock_light.png"), Color.FromRgb(0xF1, 0xEE, 0xE6));

                    win.ForceRrharilTimeForTest(10.5);
                    StepFrames(win, ref nowMs, 4);
                    SaveShot(win, Path.Combine(shotDir, "rrharil_at_light.png"), Color.FromRgb(0xF1, 0xEE, 0xE6));

                    win.ForceRrharilTimeForTest(16.9);
                    StepFrames(win, ref nowMs, 4);
                    SaveShot(win, Path.Combine(shotDir, "rrharil_phrase_light.png"), Color.FromRgb(0xF1, 0xEE, 0xE6));
                }

                // 展开音乐卡片应让位关闭演出并展示右上角专属 φ 徽章
                win.ToggleExpanded();
                StepFrames(win, ref nowMs, 40);
                var expandedEmblemOk = !win.IsRrharilShowActiveForTest
                    && win.ExpandedArtistEmblem.Visibility == Visibility.Visible
                    && win.ExpandedArtistEmblem.CurrentKindForTest == IslandWindow.ArtistIntroKind.Rrharil;

                if (!string.IsNullOrEmpty(shotDir))
                    SaveExpandedShot(win, Path.Combine(shotDir, "rrharil_expanded_light.png"), Color.FromRgb(0xF1, 0xEE, 0xE6));

                Check("IslandWindow 真窗口五幕接管、岛外光晕联动与展开卡右上角 φ 徽章",
                    clockActive && atActive && phraseActive && phiActive && expandedEmblemOk,
                    $"clock={clockActive}, at={atActive}, phrase={phraseActive}, phi={phiActive}, emblem={expandedEmblemOk}");
            }
            finally
            {
                win.Close();
                RrharilAssets.ReleaseVideoFrames();
            }
        });

        Check("STA 真窗口集成测试无未捕获异常", staOk);
        Console.WriteLine($"RrharilShowTests: {passed} passed, {failed} failed.");
        return failed == 0;
    }

    private static bool RunOnSta(Action action)
    {
        Exception? caught = null;
        var t = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    Application.Current!.Resources["IconFont"] ??= new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    Application.Current!.Resources["UiFont"] ??= new FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (caught is not null)
        {
            Console.WriteLine($"  [ERR] {caught}");
            return false;
        }
        return true;
    }

    private static void StepFrames(IslandWindow win, ref long nowMs, int count)
    {
        for (var i = 0; i < count; i++)
        {
            nowMs += 16;
            win.StepRenderFrameForTest(0.016);
        }
    }

    private static BitmapSource CreateCoverBitmap()
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var g = new LinearGradientBrush(Color.FromRgb(0xFF, 0x7A, 0x59), Color.FromRgb(0xA4, 0x6B, 0xFF), 45);
            g.Freeze();
            dc.DrawRectangle(g, null, new Rect(0, 0, 64, 64));
        }
        var rtb = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void SaveShot(IslandWindow win, string path, Color bgColor)
    {
        var w = 680.0;
        var h = 168.0;
        win.IslandBody.Measure(new Size(w, h));
        win.IslandBody.Arrange(new Rect(0, 0, w, h));
        win.IslandBody.UpdateLayout();

        var rtb = new RenderTargetBitmap((int)w * 2, (int)h * 2, 192, 192, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new SolidColorBrush(bgColor);
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
            var vb = new VisualBrush(win.IslandBody) { Stretch = Stretch.None, AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center };
            dc.DrawRectangle(vb, null, new Rect(0, 0, w, h));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static void SaveExpandedShot(IslandWindow win, string path, Color bgColor)
    {
        var bw = 560.0;
        var bh = Math.Max(184.0, win.CanvasHeight);
        win.IslandBody.Measure(new Size(bw, bh));
        win.IslandBody.Arrange(new Rect(0, 0, bw, bh));
        win.IslandBody.UpdateLayout();

        const int shotW = 470;
        const int shotH = 212;
        var cropX = (bw - shotW) * 0.5;
        var cropY = (bh - shotH) * 0.5;
        var rtb = new RenderTargetBitmap(shotW * 2, shotH * 2, 192, 192, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new SolidColorBrush(bgColor);
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, shotW, shotH));
            var vb = new VisualBrush(win.IslandBody)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(cropX, cropY, shotW, shotH),
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, shotW, shotH));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static bool VerifyOpeningLinesNotTruncated(IslandWindow win, out string detail)
    {
        var w = 310;
        var h = 64;
        var view = new RrharilShowView { Width = w, Height = h };
        var frame = RrharilTrackMatcher.EvaluateFrame(96.0 * RrharilChoreography.TickUnitSeconds, 132.63);
        view.UpdateState(frame, lightSurface: 0.0, pixelsPerDip: 1.0, artwork: null);
        view.Measure(new Size(w, h));
        view.Arrange(new Rect(0, 0, w, h));
        view.UpdateLayout();

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(view);
        var stride = w * 4;
        var pixels = new byte[stride * h];
        rtb.CopyPixels(pixels, stride, 0);

        // tick=96 时向上移动的三条线 L1(py=-10.1), L5(py=-8.5), L6(py=-7.2) 位于上半胶囊 y ∈ [16, 28]（相对中心 cy=32）
        // 若线半长仅 175，L5/L6 在 x = 155 + 49 = 204 处截断，导致左区 [40..130] 只有 1 条线、右区 [220..290] 有 3 条线
        static int CountInk(byte[] buf, int stride, int x0, int x1, int y0, int y1)
        {
            var count = 0;
            for (var y = y0; y <= y1; y++)
            {
                for (var x = x0; x <= x1; x++)
                {
                    if (buf[(y * stride) + (x * 4) + 3] >= 40) count++;
                }
            }
            return count;
        }

        // 归一化为每列平均像素数（左区宽 70 列 vs 右区宽 70 列）
        var leftInk = CountInk(pixels, stride, 45, 114, 16, 28);
        var rightInk = CountInk(pixels, stride, 220, 289, 16, 28);
        var farRightInk = CountInk(pixels, stride, 295, 308, 16, 28);
        var ratio = rightInk > 0 ? (double)leftInk / rightInk : 0.0;
        var ok = leftInk > 100 && rightInk > 100 && farRightInk > 20 && ratio >= 0.90 && ratio <= 1.12;
        detail = $"leftInk={leftInk}, rightInk={rightInk}, farRightInk={farRightInk}, ratio={ratio:F2}";
        return ok;
    }

    private sealed class FakeMediaProvider : IIslandProvider
    {
        public string Id => "media";
        public event Action<IslandActivity?>? ActivityChanged;
        public System.Threading.Tasks.Task StartAsync() => System.Threading.Tasks.Task.CompletedTask;
        public void Stop() { }
        public void Push(IslandActivity? act) => ActivityChanged?.Invoke(act);
    }
}
