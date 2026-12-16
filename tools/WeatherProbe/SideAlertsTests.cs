using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace WeatherProbe;

internal static class SideAlertsTests
{
    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== 右侧快捷状态轻提示回归测试（#1 大写/麦静音 · #3 亮度 · #7 下载完成 · #8 省电）===");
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
                Console.WriteLine($"  ✗ {name} —— 抛出异常 {ex.GetType().Name}: {ex.Message}");
            }
        }

        RunCase("1. ToggleEdgeFilter / BrightnessEdgeFilter 基线静默与翻转去重", () =>
        {
            var tf = new SideAlertsProvider.ToggleEdgeFilter();
            tf.Seed(false);
            var tDup = tf.TryAccept(false);
            var tFlip1 = tf.TryAccept(true);
            var tDup2 = tf.TryAccept(true);
            var tFlip2 = tf.TryAccept(false);

            var bf = new SideAlertsProvider.BrightnessEdgeFilter();
            var bBase = bf.TryAccept(50, out _);
            var bDup = bf.TryAccept(50, out _);
            var bStep = bf.TryAccept(75, out var bVal1);
            var bClamp = bf.TryAccept(140, out var bVal2);

            var ok = !tDup && tFlip1 && !tDup2 && tFlip2
                && !bBase && !bDup && bStep && bVal1 == 75 && bClamp && bVal2 == 100;
            return (ok, $"t=({tDup},{tFlip1},{tDup2},{tFlip2}), b=({bBase},{bDup},{bStep}:{bVal1},{bClamp}:{bVal2})");
        });

        RunCase("2. TryReadPowerBroadcastBrightness 正确解析 Win32 POWERBROADCAST_SETTING 负载", () =>
        {
            var ptr = Marshal.AllocHGlobal(24);
            try
            {
                Marshal.WriteInt32(ptr, 16, 4);
                Marshal.WriteInt32(ptr, 20, 68);
                var ok4 = SideAlertsProvider.TryReadPowerBroadcastBrightness(ptr, out var pct4) && pct4 == 68;

                Marshal.WriteInt32(ptr, 16, 1);
                Marshal.WriteByte(ptr, 20, 95);
                var ok1 = SideAlertsProvider.TryReadPowerBroadcastBrightness(ptr, out var pct1) && pct1 == 95;

                Marshal.WriteInt32(ptr, 16, 4);
                Marshal.WriteInt32(ptr, 20, 180);
                var rejectOutOfRange = !SideAlertsProvider.TryReadPowerBroadcastBrightness(ptr, out _);

                return (ok4 && ok1 && rejectOutOfRange, $"ok4={ok4}({pct4}), ok1={ok1}({pct1}), rej={rejectOutOfRange}");
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        });

        RunCase("3. 仅下载临时文件转正可立即提示，过滤目录、普通改名和 2.5 秒内的重复事件", () =>
        {
            using var temp = new TempDownloads();
            var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
            var filter = new SideAlertsProvider.DownloadCompletionFilter(() => now);
            foreach (var name in new[] { "report.pdf.crdownload", "video.mp4.part", "Shima.exe.backup-20261202-120000", "desktop.ini" })
            {
                var ignored = Path.Combine(temp.Root, name);
                File.WriteAllText(ignored, "partial");
                if (filter.TryAcceptCreated(ignored, out _)) return (false, $"误报临时文件 {name}");
            }

            var path = Path.Combine(temp.Root, "notes.zip");
            var part = path + ".CRDOWNLOAD";
            var directory = Directory.CreateDirectory(Path.Combine(temp.Root, "folder")).FullName;
            var invalid = !filter.TryAcceptCreated(path, out _) && !filter.TryAcceptRename(part, path, out _)
                && !filter.TryAcceptCreated(directory, out _) && !filter.TryAcceptRename(part, directory, out _);
            File.WriteAllText(part, "payload");
            File.Move(part, path);
            var manual = !filter.TryAcceptRename(path + ".txt", path, out _)
                && !filter.TryAcceptRename(path + ".tmp", path, out _);
            var renamed = filter.TryAcceptRename(part, path, out var ev1)
                && ev1 is { FileName: "notes.zip", IsDirectFile: false };
            now = now.AddMilliseconds(2499);
            var dedup = !filter.TryAcceptCreated(path, out _);
            now = now.AddMilliseconds(1);
            var after = filter.TryAcceptCreated(path, out var ev2) && ev2.IsDirectFile;
            return (invalid && manual && renamed && dedup && after,
                $"invalid={invalid}, manual={manual}, ren={renamed}, dedup={dedup}, after={after}");
        });

        RunCase("4. FileSystemWatcher 捕获浏览器转正，直写文件等到大小稳定且写入句柄释放", () =>
        {
            using var temp = new TempDownloads();
            using var done = new AutoResetEvent(false);
            DownloadCompletedEvent? captured = null;
            using var provider = new SideAlertsProvider(null, temp.Root, null, enableNativeHooks: false);
            provider.DownloadCompleted += ev =>
            {
                captured = ev;
                done.Set();
            };
            provider.StartAsync().GetAwaiter().GetResult();
            var finalPath = Path.Combine(temp.Root, "archive.tar.gz");
            TempDownloads.CompleteBrowserDownload(finalPath);
            var browser = done.WaitOne(3000) && captured is { FileName: "archive.tar.gz", IsDirectFile: false };

            var directPath = Path.Combine(temp.Root, "copy.bin");
            var filter = new SideAlertsProvider.DownloadCompletionFilter();
            bool locked, silent;
            using (var writer = new FileStream(directPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
            {
                // 预分配后长度不再变化，且允许别人读。写入未结束时仍不能报告完成。
                writer.SetLength(4 * 1024 * 1024);
                locked = !filter.TryAcceptCreated(directPath, out _, out var busy) && busy;
                silent = !done.WaitOne(1100);
                writer.WriteByte(1);
            }
            var direct = done.WaitOne(5000) && captured is { FileName: "copy.bin", IsDirectFile: true };
            return (browser && locked && silent && direct,
                $"browser={browser}, locked={locked}, silent={silent}, direct={direct}");
        });

        RunCase("4a. 已知文件夹优先于旧下载目录，迁移时取消旧目录待定事件，目标暂时离线后可重绑", () =>
        {
            using var temp = new TempDownloads();
            var old = Directory.CreateDirectory(Path.Combine(temp.Root, "Downloads")).FullName;
            var moved = Directory.CreateDirectory(Path.Combine(temp.Root, "Moved")).FullName;
            var location = old;
            var overrideWins = SideAlertsProvider.ResolveDownloadsDirectory(old, () => moved) == old;
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var fallback = SideAlertsProvider.ResolveDownloadsDirectory(null, () => null)
                == (string.IsNullOrWhiteSpace(profile) ? null : Path.Combine(profile, "Downloads"));
            using var done = new AutoResetEvent(false);
            var files = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var provider = new SideAlertsProvider(null, null, null, enableNativeHooks: false,
                native: null, downloadsResolver: () => location);
            provider.DownloadCompleted += ev => { files.Enqueue(ev.FileName); done.Set(); };
            provider.StartAsync().GetAwaiter().GetResult();
            TempDownloads.CompleteBrowserDownload(Path.Combine(old, "before.zip"));
            var before = done.WaitOne(3000);
            File.WriteAllText(Path.Combine(old, "pending.bin"), "pending");
            location = moved;
            provider.RefreshDownloadsWatcher();
            TempDownloads.CompleteBrowserDownload(Path.Combine(old, "ignored.zip"));
            TempDownloads.CompleteBrowserDownload(Path.Combine(moved, "after.zip"));
            var rebound = done.WaitOne(3000) && !done.WaitOne(1000);
            Directory.Delete(old, recursive: true);
            location = Path.Combine(temp.Root, "Reconnected");
            provider.RefreshDownloadsWatcher();
            TempDownloads.CompleteBrowserDownload(Path.Combine(moved, "stale.zip"));
            Directory.CreateDirectory(location);
            provider.RefreshDownloadsWatcher();
            TempDownloads.CompleteBrowserDownload(Path.Combine(location, "online.zip"));
            var online = done.WaitOne(3000);
            provider.Stop();
            var expected = files.SequenceEqual(new[] { "before.zip", "after.zip", "online.zip" });
            return (overrideWins && fallback && before && rebound && online && expected,
                $"override={overrideWins}, fallback={fallback}, before={before}, rebound={rebound}, online={online}, files={string.Join(",", files)}");
        });

        RunCase("5. STA UI：快捷侧边弹窗（就地替换 / 可点击下载 / 电池页免打扰 / 隐私让路 / 双语 / 0 CPU 收起）", () =>
        {
            return RunSta(() =>
            {
                var win = new IslandWindow();
                var prevLang = Loc.Current;
                try
                {
                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    win.SetLightSurfaceForTest(false, immediate: true);
                    win.SetActivityForTest(new IslandActivity
                    {
                        ProviderId = "clock",
                        Id = "clock",
                        Priority = ActivityPriority.Low,
                        Title = "20:05",
                        Subtitle = "Wed, Dec 2",
                    }, agyRunningOverride: false);
                    StepUntilSettled(win, 140);

                    // 1) CapsLock & Brightness 就地平滑替换不堆队列
                    win.TriggerCapsLockForTest(true);
                    StepFrames(win, 30);
                    var capsOnOk = win.IsMilestoneBannerActive && win.MilestoneBannerText == Loc.Island.SideCapsLockOn;
                    win.TriggerCapsLockForTest(false);
                    var capsReplaced = win.MilestoneBannerText == Loc.Island.SideCapsLockOff && win.MilestoneBannerQueueCount == 0;
                    win.ExpireMilestoneBannerForTest();
                    StepUntilSettled(win, 140);

                    win.TriggerBrightnessForTest(40);
                    StepFrames(win, 20);
                    win.TriggerBrightnessForTest(65);
                    win.TriggerBrightnessForTest(80);
                    var brightInPlace = win.IsMilestoneBannerActive
                        && win.MilestoneBannerText == Loc.Island.SideBrightness(80)
                        && win.MilestoneBannerQueueCount == 0;
                    win.ExpireMilestoneBannerForTest();
                    StepUntilSettled(win, 140);

                    // 2) MicMute 中英双语切换准确
                    Loc.SetLanguage(UiLanguage.Zh, notify: false);
                    win.TriggerMicMuteForTest(true);
                    StepFrames(win, 30);
                    var micZhOk = win.MilestoneBannerText == "麦克风已静音";
                    win.ExpireMilestoneBannerForTest();
                    StepUntilSettled(win, 140);

                    // 3) DownloadComplete 支持点击回调并自动关闭
                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    var clicked = false;
                    win.TriggerDownloadCompletedForTest(@"C:\Downloads\demo.zip", "demo.zip", () => clicked = true);
                    StepFrames(win, 80);
                    var dlHitOk = win.MilestoneSplitBannerHost.IsHitTestVisible
                        && win.MilestoneBannerText == Loc.Island.SideDownloadCompleted("demo.zip");
                    var invoked = win.ClickMilestoneBannerForTest();
                    StepUntilSettled(win, 140);
                    var dlCleared = clicked && invoked && !win.IsMilestoneBannerActive && !win.MilestoneSplitBannerHost.IsHitTestVisible;

                    // 4) Energy Saver 在电池页当前视图下免打扰；在时钟页下正常弹出
                    win.SetActivityForTest(new IslandActivity
                    {
                        ProviderId = "power",
                        Id = "power",
                        Priority = ActivityPriority.High,
                        Title = "Battery 60%",
                        Subtitle = "On battery",
                        Glyph = "\uE83E",
                    }, agyRunningOverride: false);
                    StepUntilSettled(win, 120);
                    win.TriggerPowerSaverToggledForTest(true);
                    var powerDndOk = !win.IsMilestoneBannerActive;

                    win.SetActivityForTest(new IslandActivity
                    {
                        ProviderId = "clock",
                        Id = "clock",
                        Priority = ActivityPriority.Low,
                        Title = "20:06",
                        Subtitle = "Wed, Dec 2",
                    }, agyRunningOverride: false);
                    StepUntilSettled(win, 120);
                    win.TriggerPowerSaverToggledForTest(true);
                    StepFrames(win, 40);
                    var powerPopupOk = win.IsMilestoneBannerActive && win.MilestoneBannerText == Loc.Island.SidePowerSaverOn;
                    win.ExpireMilestoneBannerForTest();
                    StepUntilSettled(win, 140);

                    // 5) 省电横幅遇到隐私点立刻让路，结束后严格 0 CPU 停稳
                    win.TriggerPowerSaverToggledForTest(false);
                    StepFrames(win, 60);
                    var powerOffOk = win.IsMilestoneBannerActive && win.MilestoneBannerText == Loc.Island.SidePowerSaverOff;

                    win.SetPrivacyDemoOverride(new PrivacyStatus(CameraActive: true, MicrophoneActive: false, LocationActive: false));
                    StepFrames(win, 90);
                    var privacyWins = win.PrivacySplitPanel.Opacity > 0.95 && win.MilestoneSplitBannerHost.Opacity < 0.05;
                    win.SetPrivacyDemoOverride(default(PrivacyStatus));
                    win.ExpireMilestoneBannerForTest();
                    StepUntilSettled(win, 180);
                    var idleZeroCpu = !win.IsMilestoneBannerActive && !win.IsRenderHooked;

                    var ok = capsOnOk && capsReplaced && brightInPlace && micZhOk
                        && dlHitOk && dlCleared && powerDndOk && powerPopupOk
                        && powerOffOk && privacyWins && idleZeroCpu;
                    return (ok, $"caps=({capsOnOk},{capsReplaced}), br={brightInPlace}, micZh={micZhOk}, dl=({dlHitOk},{dlCleared}), pwr=({powerDndOk},{powerPopupOk},{powerOffOk}), priv={privacyWins}, idle={idleZeroCpu}");
                }
                finally
                {
                    Loc.SetLanguage(prevLang, notify: false);
                    win.Close();
                }
            });
        });

        Console.WriteLine($"  {passed} 项通过，{failed} 项失败");
        return (passed, failed);
    }

    private sealed class TempDownloads : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("shima-dltest-").FullName;

        public static void CompleteBrowserDownload(string path)
        {
            File.WriteAllText(path + ".crdownload", "payload");
            File.Move(path + ".crdownload", path);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static (bool Ok, string Detail) RunSta(Func<(bool Ok, string Detail)> body)
    {
        (bool Ok, string Detail) result = (false, "STA 未执行");
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources["IconFont"] = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    app.Resources["UiFont"] = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                result = body();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(20_000))
            return (false, "STA 超时");

        return error is not null ? (false, $"{error.GetType().Name}: {error.Message}") : result;
    }

    private static void StepFrames(IslandWindow win, int frames)
    {
        for (var i = 0; i < frames; i++)
            win.StepRenderFrameForTest(0.016);
    }

    private static void StepUntilSettled(IslandWindow win, int maxFrames)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
            win.StepRenderFrameForTest(0.016);
        win.StepRenderFrameForTest(0.0);
    }
}
