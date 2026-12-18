using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace WeatherProbe;

internal static class MediaSeekTests
{
    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== 媒体进度条定位与生命周期并发自检（MediaSessionProvider）===");

        var passed = 0;
        var failed = 0;

        void RunCase(string name, Action body)
        {
            try
            {
                body();
                passed++;
                Console.WriteLine($"  ✓ {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  ✗ {name} —— {ex.Message}");
            }
        }

        RunCase("ComputeSeekPosition 覆盖边界值、负值/超界钳位与零时长", () =>
        {
            var dur = TimeSpan.FromSeconds(228); // 03:48

            Assert(MediaSessionProvider.ComputeSeekPosition(0.0, dur) == TimeSpan.Zero, "0.0 应为 0");
            Assert(MediaSessionProvider.ComputeSeekPosition(0.5, dur) == TimeSpan.FromSeconds(114), "0.5 应为 114s");
            Assert(MediaSessionProvider.ComputeSeekPosition(1.0, dur) == dur, "1.0 应为总时长");
            Assert(MediaSessionProvider.ComputeSeekPosition(-0.25, dur) == TimeSpan.Zero, "负比例应钳位到 0");
            Assert(MediaSessionProvider.ComputeSeekPosition(1.75, dur) == dur, ">1 比例应钳位到总时长");
            Assert(MediaSessionProvider.ComputeSeekPosition(double.NaN, dur) == TimeSpan.Zero, "NaN 应安全归零");
            Assert(MediaSessionProvider.ComputeSeekPosition(double.PositiveInfinity, dur) == dur, "+Inf 应钳位到总时长");
            Assert(MediaSessionProvider.ComputeSeekPosition(double.NegativeInfinity, dur) == TimeSpan.Zero, "-Inf 应钳位到 0");
            Assert(MediaSessionProvider.ComputeSeekPosition(0.5, TimeSpan.Zero) == TimeSpan.Zero, "零时长应返回 0");
            Assert(MediaSessionProvider.ComputeSeekPosition(0.5, TimeSpan.FromSeconds(-10)) == TimeSpan.Zero, "负时长应返回 0");
        });

        RunCase("FormatTrackTime 格式化 00:00 / 01:24 / 03:48 / 1:02:05 与负数钳位", () =>
        {
            Assert(MediaSessionProvider.FormatTrackTime(TimeSpan.Zero) == "00:00", $"got={MediaSessionProvider.FormatTrackTime(TimeSpan.Zero)}");
            Assert(MediaSessionProvider.FormatTrackTime(TimeSpan.FromSeconds(84)) == "01:24", $"got={MediaSessionProvider.FormatTrackTime(TimeSpan.FromSeconds(84))}");
            Assert(MediaSessionProvider.FormatTrackTime(TimeSpan.FromSeconds(228)) == "03:48", $"got={MediaSessionProvider.FormatTrackTime(TimeSpan.FromSeconds(228))}");
            Assert(MediaSessionProvider.FormatTrackTime(new TimeSpan(1, 2, 5)) == "1:02:05", $"got={MediaSessionProvider.FormatTrackTime(new TimeSpan(1, 2, 5))}");
            Assert(MediaSessionProvider.FormatTrackTime(TimeSpan.FromSeconds(-12)) == "00:00", $"got={MediaSessionProvider.FormatTrackTime(TimeSpan.FromSeconds(-12))}");
        });

        RunCase("时间轴插值：播放中平滑外推与时长钳位、暂停冻结、乐观跳转锚点防回弹", () =>
        {
            var t0 = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
            var dur = TimeSpan.FromSeconds(240);

            // 1) 播放中：80s 基线 + 2.5s -> 82.5s
            var pPlaying = MediaSessionProvider.InterpolateTimelinePosition(
                timelineRaw: TimeSpan.FromSeconds(80),
                duration: dur,
                timelineUpdatedUtc: t0,
                isPlaying: true,
                lastReportedPosition: TimeSpan.FromSeconds(80),
                lastReportedAtUtc: t0,
                lastTimelineUpdatedUtc: t0,
                lastReportedTickMs: 10_000,
                wasPlaying: true,
                lastValidPosition: TimeSpan.FromSeconds(80),
                lastValidPositionTickMs: 10_000,
                optimisticSeekPosition: null,
                optimisticSeekTickMs: 0,
                optimisticSeekBaseRaw: null,
                optimisticSeekBaseUpdatedUtc: DateTime.MinValue,
                nowUtc: t0.AddSeconds(2.5),
                nowTick: 12_500);
            Assert(pPlaying == TimeSpan.FromSeconds(82.5), $"playing got={pPlaying}");

            // 2) 播放中超界钳位到 dur
            var pClamped = MediaSessionProvider.InterpolateTimelinePosition(
                timelineRaw: TimeSpan.FromSeconds(235),
                duration: dur,
                timelineUpdatedUtc: t0,
                isPlaying: true,
                lastReportedPosition: TimeSpan.FromSeconds(235),
                lastReportedAtUtc: t0,
                lastTimelineUpdatedUtc: t0,
                lastReportedTickMs: 10_000,
                wasPlaying: true,
                lastValidPosition: TimeSpan.FromSeconds(235),
                lastValidPositionTickMs: 10_000,
                optimisticSeekPosition: null,
                optimisticSeekTickMs: 0,
                optimisticSeekBaseRaw: null,
                optimisticSeekBaseUpdatedUtc: DateTime.MinValue,
                nowUtc: t0.AddSeconds(12),
                nowTick: 22_000);
            Assert(pClamped == dur, $"clamped got={pClamped}");

            // 3) 暂停态保持固定不外推
            var pPaused = MediaSessionProvider.InterpolateTimelinePosition(
                timelineRaw: TimeSpan.FromSeconds(82),
                duration: dur,
                timelineUpdatedUtc: t0,
                isPlaying: false,
                lastReportedPosition: TimeSpan.FromSeconds(82),
                lastReportedAtUtc: t0,
                lastTimelineUpdatedUtc: t0,
                lastReportedTickMs: 10_000,
                wasPlaying: false,
                lastValidPosition: TimeSpan.FromSeconds(82),
                lastValidPositionTickMs: 10_000,
                optimisticSeekPosition: null,
                optimisticSeekTickMs: 0,
                optimisticSeekBaseRaw: null,
                optimisticSeekBaseUpdatedUtc: DateTime.MinValue,
                nowUtc: t0.AddSeconds(30),
                nowTick: 40_000);
            Assert(pPaused == TimeSpan.FromSeconds(82), $"paused got={pPaused}");

            // 4) 乐观 seek 锚点：从 30s 跳到 90s，GSMTC 仍推旧值 30s 时不回弹
            var seekTick = 50_000L;
            var pOptPlaying = MediaSessionProvider.InterpolateTimelinePosition(
                timelineRaw: TimeSpan.FromSeconds(30),
                duration: dur,
                timelineUpdatedUtc: t0,
                isPlaying: true,
                lastReportedPosition: TimeSpan.FromSeconds(90),
                lastReportedAtUtc: t0,
                lastTimelineUpdatedUtc: t0,
                lastReportedTickMs: seekTick,
                wasPlaying: true,
                lastValidPosition: TimeSpan.FromSeconds(90),
                lastValidPositionTickMs: seekTick,
                optimisticSeekPosition: TimeSpan.FromSeconds(90),
                optimisticSeekTickMs: seekTick,
                optimisticSeekBaseRaw: TimeSpan.FromSeconds(30),
                optimisticSeekBaseUpdatedUtc: t0,
                nowUtc: t0.AddMilliseconds(400),
                nowTick: seekTick + 400);
            Assert(pOptPlaying == TimeSpan.FromSeconds(90.4), $"optimistic playing got={pOptPlaying}");

            var pOptPaused = MediaSessionProvider.InterpolateTimelinePosition(
                timelineRaw: TimeSpan.FromSeconds(30),
                duration: dur,
                timelineUpdatedUtc: t0,
                isPlaying: false,
                lastReportedPosition: TimeSpan.FromSeconds(90),
                lastReportedAtUtc: t0,
                lastTimelineUpdatedUtc: t0,
                lastReportedTickMs: seekTick,
                wasPlaying: false,
                lastValidPosition: TimeSpan.FromSeconds(90),
                lastValidPositionTickMs: seekTick,
                optimisticSeekPosition: TimeSpan.FromSeconds(90),
                optimisticSeekTickMs: seekTick,
                optimisticSeekBaseRaw: TimeSpan.FromSeconds(30),
                optimisticSeekBaseUpdatedUtc: t0,
                nowUtc: t0.AddMilliseconds(400),
                nowTick: seekTick + 400);
            Assert(pOptPaused == TimeSpan.FromSeconds(90), $"optimistic paused got={pOptPaused}");

            // 5) GSMTC 追上新时间轴或窗口到期时，退出乐观锚点
            var supersededByGsmtc = MediaSessionProvider.IsOptimisticSeekSuperseded(
                raw: TimeSpan.FromSeconds(90),
                timelineUpdatedUtc: t0.AddMilliseconds(500),
                optimisticTarget: TimeSpan.FromSeconds(90),
                optimisticTickMs: seekTick,
                baseRaw: TimeSpan.FromSeconds(30),
                baseUpdatedUtc: t0,
                nowTick: seekTick + 500);
            Assert(supersededByGsmtc, "GSMTC 上报新位置后应退出乐观锚点");

            var supersededByExpiry = MediaSessionProvider.IsOptimisticSeekSuperseded(
                raw: TimeSpan.FromSeconds(30),
                timelineUpdatedUtc: t0,
                optimisticTarget: TimeSpan.FromSeconds(90),
                optimisticTickMs: seekTick,
                baseRaw: TimeSpan.FromSeconds(30),
                baseUpdatedUtc: t0,
                nowTick: seekTick + 2000);
            Assert(supersededByExpiry, "超时窗口后应退出乐观锚点");

            // 6) TL-03：InterpolateTimelinePosition 倍速外推（1.5x / 0.5x / 乐观锚点 1.5x / 3s 宽限 2.0x）
            var p15 = MediaSessionProvider.InterpolateTimelinePosition(
                timelineRaw: TimeSpan.FromSeconds(80),
                duration: dur,
                timelineUpdatedUtc: t0,
                isPlaying: true,
                lastReportedPosition: TimeSpan.FromSeconds(80),
                lastReportedAtUtc: t0,
                lastTimelineUpdatedUtc: t0,
                lastReportedTickMs: 10_000,
                wasPlaying: true,
                lastValidPosition: TimeSpan.FromSeconds(80),
                lastValidPositionTickMs: 10_000,
                optimisticSeekPosition: null,
                optimisticSeekTickMs: 0,
                optimisticSeekBaseRaw: null,
                optimisticSeekBaseUpdatedUtc: DateTime.MinValue,
                nowUtc: t0.AddSeconds(2),
                nowTick: 12_000,
                playbackRate: 1.5);
            Assert(p15 == TimeSpan.FromSeconds(83), $"1.5x got={p15}");

            var p05 = MediaSessionProvider.InterpolateTimelinePosition(
                timelineRaw: TimeSpan.FromSeconds(80),
                duration: dur,
                timelineUpdatedUtc: t0,
                isPlaying: true,
                lastReportedPosition: TimeSpan.FromSeconds(80),
                lastReportedAtUtc: t0,
                lastTimelineUpdatedUtc: t0,
                lastReportedTickMs: 10_000,
                wasPlaying: true,
                lastValidPosition: TimeSpan.FromSeconds(80),
                lastValidPositionTickMs: 10_000,
                optimisticSeekPosition: null,
                optimisticSeekTickMs: 0,
                optimisticSeekBaseRaw: null,
                optimisticSeekBaseUpdatedUtc: DateTime.MinValue,
                nowUtc: t0.AddSeconds(2),
                nowTick: 12_000,
                playbackRate: 0.5);
            Assert(p05 == TimeSpan.FromSeconds(81), $"0.5x got={p05}");

            var pOpt15 = MediaSessionProvider.InterpolateTimelinePosition(
                timelineRaw: TimeSpan.FromSeconds(30),
                duration: dur,
                timelineUpdatedUtc: t0,
                isPlaying: true,
                lastReportedPosition: TimeSpan.FromSeconds(90),
                lastReportedAtUtc: t0,
                lastTimelineUpdatedUtc: t0,
                lastReportedTickMs: seekTick,
                wasPlaying: true,
                lastValidPosition: TimeSpan.FromSeconds(90),
                lastValidPositionTickMs: seekTick,
                optimisticSeekPosition: TimeSpan.FromSeconds(90),
                optimisticSeekTickMs: seekTick,
                optimisticSeekBaseRaw: TimeSpan.FromSeconds(30),
                optimisticSeekBaseUpdatedUtc: t0,
                nowUtc: t0.AddMilliseconds(400),
                nowTick: seekTick + 400,
                playbackRate: 1.5);
            Assert(pOpt15 == TimeSpan.FromSeconds(90.6), $"optimistic 1.5x got={pOpt15}");

            var pGrace20 = MediaSessionProvider.InterpolateTimelinePosition(
                timelineRaw: null,
                duration: dur,
                timelineUpdatedUtc: DateTime.MinValue,
                isPlaying: true,
                lastReportedPosition: TimeSpan.FromSeconds(100),
                lastReportedAtUtc: t0,
                lastTimelineUpdatedUtc: t0,
                lastReportedTickMs: 10_000,
                wasPlaying: true,
                lastValidPosition: TimeSpan.FromSeconds(100),
                lastValidPositionTickMs: 10_000,
                optimisticSeekPosition: null,
                optimisticSeekTickMs: 0,
                optimisticSeekBaseRaw: null,
                optimisticSeekBaseUpdatedUtc: DateTime.MinValue,
                nowUtc: t0.AddSeconds(1),
                nowTick: 11_000,
                playbackRate: 2.0);
            Assert(pGrace20 == TimeSpan.FromSeconds(102), $"grace 2.0x got={pGrace20}");
        });

        RunCase("无活跃会话时 GetTimelineSnapshot 返回空快照且 TrySeekAsync 安全返回 false", () =>
        {
            var tempDir = CreateTempDir("NoSession");
            try
            {
                var provider = new MediaSessionProvider(new RecentMediaStore(tempDir));
                var snap = provider.GetTimelineSnapshot();
                Assert(
                    snap.Position == TimeSpan.Zero
                    && snap.Duration == TimeSpan.Zero
                    && !snap.CanSeek
                    && !snap.IsPlaying,
                    $"snapshot={snap}");

                var seekPosOk = provider.TrySeekAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                var seekNegOk = provider.TrySeekAsync(TimeSpan.FromSeconds(-5)).GetAwaiter().GetResult();
                Assert(!seekPosOk && !seekNegOk, $"seekPosOk={seekPosOk}, seekNegOk={seekNegOk}");

                provider.Stop();
                Assert(provider.IsDisposed, "Stop 后 IsDisposed 应为 true");
            }
            finally
            {
                CleanupTempDir(tempDir);
            }
        });

        RunCase("Stop 幂等且与 StartAsync 并发调用不抛异常、保持 IsDisposed == true", () =>
        {
            var tempDir = CreateTempDir("LifecycleRace");
            try
            {
                // 1) StartAsync 之前先 Stop，再重复 Stop 与调用 StartAsync / TrySeekAsync
                var p1 = new MediaSessionProvider(new RecentMediaStore(tempDir));
                p1.Stop();
                p1.Stop();
                Assert(p1.IsDisposed, "重复 Stop 后 IsDisposed 应为 true");

                p1.StartAsync().GetAwaiter().GetResult();
                Assert(p1.IsDisposed, "Stop 后再 StartAsync 仍应保持 IsDisposed == true");

                var snapAfterStop = p1.GetTimelineSnapshot();
                var seekAfterStop = p1.TrySeekAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                Assert(!snapAfterStop.CanSeek && !seekAfterStop, "Stop 后不应可定位");

                // 2) StartAsync 与 Stop 并发竞态多轮压测
                for (var i = 0; i < 5; i++)
                {
                    var p2 = new MediaSessionProvider(new RecentMediaStore(tempDir));
                    var startTask = p2.StartAsync();
                    var stopTask = Task.Run(() => p2.Stop());
                    Task.WhenAll(startTask, stopTask).GetAwaiter().GetResult();
                    p2.Stop();
                    Assert(p2.IsDisposed, $"第 {i + 1} 轮并发 Stop 后 IsDisposed 应为 true");
                }
            }
            finally
            {
                CleanupTempDir(tempDir);
            }
        });

        RunCase("离屏岛窗切歌、换会话、解绑重绑和全屏让位", RunIslandRegressionTests);

        Console.WriteLine($"  {passed} 项通过，{failed} 项失败");
        return (passed, failed);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // 只构造离屏 WPF 树，不 Show 窗口、不启动真实媒体会话。
    internal static void RunIslandRegressionTests()
    {
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                VerifySeekTarget();
                VerifyBannerAndRendering();
            }
            catch (Exception ex) { failed = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failed is not null) throw new InvalidOperationException(failed.Message, failed);
    }

    private static IslandActivity Track(string title) => new()
    {
        Id = "media:current", ProviderId = "media", Priority = ActivityPriority.Normal,
        Title = title, Subtitle = "Demo", Glyph = "", WantsMainSlot = true,
        HasTransportControls = true, IsPlaying = true, Progress = 0.1
    };

    private static void VerifySeekTarget()
    {
        var dir = CreateTempDir("SeekTarget");
        var provider = new MediaSessionProvider(new RecentMediaStore(dir));
        var win = new IslandWindow();
        try
        {
            win.BindMedia(provider);
            var duration = 120;
            var sends = 0;
            var requested = TimeSpan.Zero;
            win.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(duration), true, true);
            win.SeekOverrideForTest = position =>
            {
                sends++;
                requested = position;
                return Task.FromResult(true);
            };
            win.SnapExpandedActivityForTest(Track("A"));
            bool Drag(bool commit) => win.SimulateProgressSeekDragForTest(0.8, commit).GetAwaiter().GetResult();

            Assert(Drag(false), "无法开始拖动");
            duration = 300;
            win.SetActivityForTest(Track("B"), false);
            Assert(!win.IsMusicSeekingForTest && sends == 0, "切歌后仍在拖动或发送了跳转");

            Assert(Drag(false), "切歌后新手势未恢复");
            win.SetActivityForTest(Track("B") with { Progress = 0.4 }, false);
            Assert(win.IsMusicSeekingForTest && Drag(true) && sends == 1 && requested == TimeSpan.FromSeconds(240),
                "同曲目的普通进度刷新误取消了手势");

            Assert(Drag(false), "换会话前无法拖动");
            var before = provider.SeekGeneration;
            provider.Stop();
            Assert(provider.SeekGeneration != before && !Drag(true) && !win.IsMusicSeekingForTest && sends == 1,
                "会话变更后仍向同名曲目提交了旧手势");
        }
        finally
        {
            win.Close();
            provider.Stop();
            CleanupTempDir(dir);
        }
    }

    private static void VerifyBannerAndRendering()
    {
        var dir = CreateTempDir("Banner");
        var provider = new MediaSessionProvider(new RecentMediaStore(dir));
        var win = new IslandWindow();
        try
        {
            win.BindMedia(provider);
            win.SetActivityForTest(new IslandActivity
            {
                Id = "clock:now", ProviderId = "clock", Priority = ActivityPriority.Normal,
                Title = "12:00", Subtitle = "Demo", Glyph = "", WantsMainSlot = true
            }, false);
            win.IslandBody.Measure(new Size(560, win.CanvasHeight));
            win.IslandBody.Arrange(new Rect(0, 0, 560, win.CanvasHeight));
            var first = new MediaTrackBannerInfo("A", "Demo", null, null);
            var second = new MediaTrackBannerInfo("B", "Demo", null, null);
            win.NotifyMediaTrackChangedForTest(first);
            for (var i = 0; i < 180 && win.IsRenderHooked; i++) win.StepRenderFrameForTest(1.0 / 60);
            Assert(win.IsMediaBannerDisplayed && win.MediaSplitBannerHost.Opacity > 0.9, "横幅未显示");
            var cover = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
            win.NotifyMediaTrackArtworkUpdatedForTest(first with { Artwork = cover });
            Assert(win.IsMediaBannerArtFadeActive, "未启动封面淡入");
            win.QueueMediaTrackChangedForTest(second);
            win.BindMedia(null);
            Assert(!win.IsMediaBannerActive && !win.IsMediaBannerDisplayed && win.MediaBannerText == ""
                && !win.IsMediaBannerArtFadeActive && !win.IsMediaBannerSwapActive
                && win.MediaSplitBannerHost.Opacity == 0 && win.MediaSplitBannerArt.Source is null
                && win.MediaSplitBannerArtPrev.Source is null && win.MediaSplitBannerSwapSnapshot.Source is null,
                "解绑后保留了横幅、动画或图片");

            win.BindMedia(provider);
            win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert(!win.IsMediaBannerActive, "解绑前排队的旧回调污染新绑定");
            win.QueueMediaTrackChangedForTest(first);
            win.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert(win.IsMediaBannerActive && win.MediaBannerText == "A" && win.IsRenderHooked,
                "重新绑定后新回调未生效");

            win.ApplyFullscreenYieldForTest(true);
            Assert(!win.IsRenderHooked, "隐藏未摘下渲染订阅");
            win.NotifyMediaTrackChangedForTest(second);
            Assert(!win.IsRenderHooked, "隐藏期间切歌重新挂载了渲染");
            win.ApplyFullscreenYieldForTest(false);
            Assert(win.IsRenderHooked, "恢复时未启动仍有动画的渲染");
            for (var i = 0; i < 180 && win.IsRenderHooked; i++) win.StepRenderFrameForTest(1.0 / 60);
            Assert(win.MediaBannerText == "B" && win.MediaSplitBannerHost.Opacity > 0.9,
                "恢复后显示的是过期内容");
        }
        finally
        {
            win.Close();
            provider.Stop();
            CleanupTempDir(dir);
        }
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"shima-mediaseek-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }
}
