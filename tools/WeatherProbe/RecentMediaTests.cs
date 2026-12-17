using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shima.Core;
using Shima.Providers;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace WeatherProbe;

/// <summary>
/// 最近播放媒体持久化与启动解析离线隔离单元测试（RecentMediaStore + MediaSessionProvider）。
/// 覆盖：JSON 往返与 UTF-8 编码、MRU 去重顶置、上限淘汰、异步封面更新与孤立封面清理、
/// 损坏 JSON 容错、相对时间格式化、线程安全、元数据过滤及播放器启动路径解析。
/// </summary>
public static class RecentMediaTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 最近播放媒体持久化与恢复链路自检（RecentMediaStore / MediaSessionProvider，离线隔离）===");

        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok)
            {
                pass++;
                Console.WriteLine($"  ✓ {name}");
            }
            else
            {
                fail++;
                Console.WriteLine($"  ✗ {name} —— {detail}");
            }
        }

        var pngRed = CreateSolidPngBytes(Colors.Crimson, 32, 32);
        var pngBlue = CreateSolidPngBytes(Colors.RoyalBlue, 32, 32);
        var pngLargeGreen = CreateSolidPngBytes(Colors.SeaGreen, 320, 320);

        // 1. 持久化往返（含中文/日文/emoji 元数据、封面缓存、AccentHex 与 UTF-8 无 BOM）
        {
            var dir = CreateTempDir("RoundTrip");
            try
            {
                var changedCount = 0;
                var store = new RecentMediaStore(dir);
                store.Changed += () => Interlocked.Increment(ref changedCount);

                var t1 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
                var t2 = t1.AddMinutes(4);
                store.RecordTrack(
                    "晴天", "周杰伦", "叶惠美",
                    "{6D809377-6AF0-444B-8957-A3773F02200E}\\NetEase\\CloudMusic\\cloudmusic.exe",
                    t1, pngRed, "#DC143C");
                store.RecordTrack(
                    "好きなので。", "SHISHAMO", "SHISHAMO 3",
                    "Spotify.exe",
                    t2, pngBlue, "4169e1");

                var jsonExists = File.Exists(store.DataPath);
                var jsonText = File.ReadAllText(store.DataPath, Encoding.UTF8);
                var hasCipherPrefix = jsonText.Contains(SecureText.Prefix, StringComparison.Ordinal);
                var noPlaintextLeak = !jsonText.Contains("晴天", StringComparison.Ordinal)
                    && !jsonText.Contains("周杰伦", StringComparison.Ordinal)
                    && !jsonText.Contains("叶惠美", StringComparison.Ordinal)
                    && !jsonText.Contains("好きなので。", StringComparison.Ordinal)
                    && !jsonText.Contains("SHISHAMO", StringComparison.Ordinal)
                    && !jsonText.Contains("cloudmusic.exe", StringComparison.OrdinalIgnoreCase)
                    && !jsonText.Contains("Spotify", StringComparison.OrdinalIgnoreCase)
                    && !jsonText.Contains("NetEase Music", StringComparison.OrdinalIgnoreCase);

                var reloaded = new RecentMediaStore(dir);
                reloaded.Load();
                var items = reloaded.GetItems();

                var ok = jsonExists
                    && changedCount == 2
                    && hasCipherPrefix
                    && noPlaintextLeak
                    && items.Count == 2
                    && items[0].Title == "好きなので。"
                    && items[0].Artist == "SHISHAMO"
                    && items[0].Album == "SHISHAMO 3"
                    && items[0].SourceAppDisplayName == "Spotify"
                    && items[0].AccentColorHex == "#4169E1"
                    && items[0].PlayedAtUtc == t2
                    && !string.IsNullOrEmpty(items[0].ArtworkPath) && File.Exists(items[0].ArtworkPath)
                    && items[1].Title == "晴天"
                    && items[1].Artist == "周杰伦"
                    && items[1].Album == "叶惠美"
                    && items[1].SourceAppDisplayName == "NetEase Music"
                    && items[1].AccentColorHex == "#DC143C"
                    && !string.IsNullOrEmpty(items[1].ArtworkPath) && File.Exists(items[1].ArtworkPath)
                    && RecentMediaStore.LoadArtwork(items[0].ArtworkPath) is not null;

                Check("持久化 JSON DPAPI 加密落盘、UTF-8 中文往返保真、封面落盘与重启重载", ok,
                    $"count={items.Count}, cipher={hasCipherPrefix}, noLeak={noPlaintextLeak}, t0={items.FirstOrDefault()?.Title}, app0={items.FirstOrDefault()?.SourceAppDisplayName}, art0={items.FirstOrDefault()?.ArtworkPath}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 2. 规范化去重与 MRU 重播顶置（忽略空白/大小写/全半角差异，保留已有封面并刷新时间戳）
        {
            var dir = CreateTempDir("DedupeMru");
            try
            {
                var store = new RecentMediaStore(dir);
                var t0 = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

                store.RecordTrack("Cruel Summer", "Taylor Swift", "Lover", "Spotify.exe", t0, pngRed, "#FF2E63");
                store.RecordTrack("夜曲", "周杰伦", "十一月的萧邦", "cloudmusic.exe", t0.AddMinutes(3), pngBlue, "#224488");
                // 重播第一首（带多余空格、不同大小写、无封面字节）-> 应合并顶置、保留原封面和强调色、更新时间戳
                store.RecordTrack("  ｃｒｕｅｌ   summer ", "taylor   swift ", "", "Spotify.exe", t0.AddMinutes(10));

                var items = store.GetItems();
                var ok = items.Count == 2
                    && items[0].Title == "ｃｒｕｅｌ   summer"
                    && items[0].PlayedAtUtc == t0.AddMinutes(10)
                    && items[0].Album == "Lover"
                    && items[0].AccentColorHex == "#FF2E63"
                    && !string.IsNullOrEmpty(items[0].ArtworkPath) && File.Exists(items[0].ArtworkPath)
                    && items[1].Title == "夜曲";

                Check("规范化 Title+Artist 去重、重播顶置 MRU 且保留既有封面/专辑", ok,
                    $"count={items.Count}, head={items.FirstOrDefault()?.Title}, playedAt={items.FirstOrDefault()?.PlayedAtUtc}, art={items.FirstOrDefault()?.ArtworkPath}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 3. 上限淘汰（MaxItems）+ 孤立封面自动清理 + 大图缩略压缩
        {
            var dir = CreateTempDir("MaxPrune");
            try
            {
                var store = new RecentMediaStore(dir, maxItems: 3);
                var t0 = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

                var item1 = store.RecordTrack("Track 1", "Artist A", "", "Spotify.exe", t0, pngLargeGreen, "#2E8B57");
                store.RecordTrack("Track 2", "Artist B", "", "Spotify.exe", t0.AddMinutes(1), pngRed);
                store.RecordTrack("Track 3", "Artist C", "", "Spotify.exe", t0.AddMinutes(2), pngBlue);
                // 写入第 4 条独特曲目（不带封面）-> Track 1 被淘汰，对应的绿色大图缩略图应被自动删除
                store.RecordTrack("Track 4", "Artist D", "", "Spotify.exe", t0.AddMinutes(3));

                var items = store.GetItems();
                var artFiles = Directory.Exists(store.ArtworkDir) ? Directory.GetFiles(store.ArtworkDir) : [];
                var removedArtDeleted = item1?.ArtworkPath is not null && !File.Exists(item1.ArtworkPath);
                var largeThumbResized = RecentMediaStore.LoadArtwork(item1?.ArtworkPath) is null;

                var ok = items.Count == 3
                    && items.Select(x => x.Title).SequenceEqual(["Track 4", "Track 3", "Track 2"])
                    && removedArtDeleted
                    && largeThumbResized
                    && artFiles.Length == 2;

                Check("超过上限自动淘汰最旧条目并清理对应孤立封面文件", ok,
                    $"titles=[{string.Join(",", items.Select(x => x.Title))}], removedArtDeleted={removedArtDeleted}, artFiles={artFiles.Length}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 4. 异步封面延迟更新 + 替换旧封面后清理孤立文件
        {
            var dir = CreateTempDir("AsyncArtUpdate");
            try
            {
                var store = new RecentMediaStore(dir);
                var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
                store.RecordTrack("七里香", "周杰伦", "七里香", "cloudmusic.exe", t0, pngRed, "#AA1122");
                var oldArt = store.GetItems()[0].ArtworkPath;

                var tArt = t0.AddSeconds(2);
                var updated = store.UpdateArtwork("七里香", "周杰伦", pngBlue, "#1144CC", tArt);
                var head = store.GetItems()[0];
                var artFiles = Directory.GetFiles(store.ArtworkDir);

                var ok = updated
                    && head.ArtworkPath != oldArt
                    && !string.IsNullOrEmpty(head.ArtworkPath) && File.Exists(head.ArtworkPath)
                    && oldArt is not null && !File.Exists(oldArt)
                    && head.AccentColorHex == "#1144CC"
                    && head.PlayedAtUtc == tArt
                    && artFiles.Length == 1;

                Check("异步封面更新原地回填路径/强调色/时间戳并删除旧孤立封面", ok,
                    $"updated={updated}, newArt={head.ArtworkPath}, oldExists={(oldArt is not null && File.Exists(oldArt))}, files={artFiles.Length}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 5. 损坏 JSON 容错（备份 .corrupt + 清理全部无引用孤立封面，不抛异常）
        {
            var dir = CreateTempDir("CorruptJson");
            try
            {
                Directory.CreateDirectory(dir);
                var artDir = Path.Combine(dir, RecentMediaStore.ArtworkFolderName);
                Directory.CreateDirectory(artDir);
                var orphan = Path.Combine(artDir, "deadbeef.png");
                File.WriteAllBytes(orphan, pngRed);
                File.WriteAllText(Path.Combine(dir, RecentMediaStore.DataFileName), "{broken-json!!![", Encoding.UTF8);

                var store = new RecentMediaStore(dir);
                store.Load();

                var corruptBackupExists = File.Exists(store.DataPath + ".corrupt");
                var orphanPruned = !File.Exists(orphan);
                var ok = store.GetItems().Count == 0 && corruptBackupExists && orphanPruned;

                Check("损坏 JSON 自动备份 .corrupt 并回落空列表，同时清理无引用封面", ok,
                    $"count={store.GetItems().Count}, backup={corruptBackupExists}, orphanPruned={orphanPruned}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 6. 相对时间格式化 & 来源应用展示名映射
        {
            var now = new DateTimeOffset(2026, 12, 1, 18, 30, 0, TimeSpan.FromHours(8));
            var fJustNow = RecentMediaStore.FormatRelativeTime(now.AddSeconds(-40), now);
            var fMinutes = RecentMediaStore.FormatRelativeTime(now.AddMinutes(-5), now);
            var fHours = RecentMediaStore.FormatRelativeTime(now.AddHours(-2), now);
            var fYesterday = RecentMediaStore.FormatRelativeTime(now.AddDays(-1).AddHours(-1), now);
            var fMonthDay = RecentMediaStore.FormatRelativeTime(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.FromHours(8)), now);
            var fCrossYear = RecentMediaStore.FormatRelativeTime(new DateTimeOffset(2025, 12, 20, 12, 0, 0, TimeSpan.FromHours(8)), now);

            var appNetEase = RecentMediaStore.ResolveSourceAppDisplayName("{6D809377-6AF0-444B-8957-A3773F02200E}\\NetEase\\CloudMusic\\cloudmusic.exe");
            var appZune = RecentMediaStore.ResolveSourceAppDisplayName("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic");
            var appEdge = RecentMediaStore.ResolveSourceAppDisplayName("MSEdge");
            var appSpotify = RecentMediaStore.ResolveSourceAppDisplayName("Spotify.exe");

            var ok = fJustNow == "Just now"
                && fMinutes == "5m ago"
                && fHours == "2h ago"
                && fYesterday == "Yesterday"
                && fMonthDay == "Nov 25"
                && fCrossYear == "Dec 20, 2025"
                && appNetEase == "NetEase Music"
                && appZune == "Media Player"
                && appEdge == "Edge"
                && appSpotify == "Spotify";

            Check("英文相对时间格式化（Just now / Xm ago / Xh ago / Yesterday / MMM d）与应用名解析", ok,
                $"times=[{fJustNow}, {fMinutes}, {fHours}, {fYesterday}, {fMonthDay}, {fCrossYear}], apps=[{appNetEase}, {appZune}, {appEdge}, {appSpotify}]");
        }

        // 7. MediaSessionProvider 元数据卫生规则、启动路径解析与异步串行写入稳定性
        {
            var dir = CreateTempDir("ProviderRules");
            try
            {
                // 卫生规则：拒绝空白/占位标题、拒绝暂停态首次写入；放行冷启动正在播、切歌、同曲补齐艺人
                var rejectFake = !MediaSessionProvider.ShouldRecordRecentTrack(
                    hasRealTitle: false, isPlaying: true, currentTrackRecorded: false, "", "", "", false, "未知曲目", "");
                var rejectPaused = !MediaSessionProvider.ShouldRecordRecentTrack(
                    hasRealTitle: true, isPlaying: false, currentTrackRecorded: false, "", "", "", false, "晴天", "周杰伦");
                var acceptStartupPlaying = MediaSessionProvider.ShouldRecordRecentTrack(
                    hasRealTitle: true, isPlaying: true, currentTrackRecorded: false, "", "", "", false, "晴天", "周杰伦");
                var rejectRepeat = !MediaSessionProvider.ShouldRecordRecentTrack(
                    hasRealTitle: true, isPlaying: true, currentTrackRecorded: true,
                    RecentMediaStore.BuildTrackKey("晴天", "周杰伦"),
                    "晴天", "周杰伦", true, "晴天", "周杰伦");
                var acceptArtistFill = MediaSessionProvider.ShouldRecordRecentTrack(
                    hasRealTitle: true, isPlaying: true, currentTrackRecorded: true,
                    RecentMediaStore.BuildTrackKey("晴天", ""),
                    "晴天", "", true, "晴天", "周杰伦");

                // 启动方案解析：KnownFolder GUID / UWP AUMID / 绝对路径 / 注入拦截
                var knownPlan = MediaSessionProvider.ResolveLaunchPlan(
                    "{6D809377-6AF0-444B-8957-A3773F02200E}\\NetEase\\CloudMusic\\cloudmusic.exe",
                    fileExists: p => p.Equals(@"C:\Program Files\NetEase\CloudMusic\cloudmusic.exe", StringComparison.OrdinalIgnoreCase),
                    resolveKnownFolder: _ => @"C:\Program Files");
                var uwpPlan = MediaSessionProvider.ResolveLaunchPlan(
                    "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic");
                var badInjectionPlan = MediaSessionProvider.ResolveLaunchPlan(
                    "Bad.App!Id && calc.exe");

                // Store 并发写入压力测试（确保线程安全无文件锁冲突）
                var store = new RecentMediaStore(dir, maxItems: 8);
                var tasks = Enumerable.Range(0, 16)
                    .Select(i => System.Threading.Tasks.Task.Run(() =>
                        store.RecordTrack($"Song {i % 6}", "Artist", "", "Spotify.exe",
                            DateTimeOffset.UtcNow.AddSeconds(i), i % 2 == 0 ? pngRed : pngBlue)))
                    .ToArray();
                System.Threading.Tasks.Task.WaitAll(tasks);

                var eventsFired = 0;
                var provider = new MediaSessionProvider(store);
                provider.RecentTracksChanged += () => Interlocked.Increment(ref eventsFired);
                var recentCount = provider.RecentTracks.Count;
                var hasActive = provider.HasActiveMedia;

                var firstItem = provider.RecentTracks[0];
                var removedOk = provider.RemoveRecentTrack(firstItem);
                var afterRemoveCount = provider.RecentTracks.Count;

                // 无活跃会话且来源不可解析时 TryResumeOrLaunchAsync 安全返回 false 不抛异常
                var resumeUnknownOk = !provider.TryResumeOrLaunchAsync(new RecentMediaItem
                {
                    Title = "Ghost Track",
                    Artist = "Ghost",
                    SourceAppId = "NonExistent_Player_XYZ_12345.exe",
                    PlayedAtUtc = DateTimeOffset.UtcNow,
                }).GetAwaiter().GetResult();

                provider.ClearRecentTracks();
                var afterClearCount = provider.RecentTracks.Count;
                var resumeEmptyOk = !provider.TryResumeOrLaunchAsync().GetAwaiter().GetResult();

                var matchInfLink = MediaSessionProvider.MatchesSessionForResume(
                    "InfLink.App",
                    "{6D809377-6AF0-444B-8957-A3773F02200E}\\NetEase\\CloudMusic\\cloudmusic.exe");
                var mismatchApps = !MediaSessionProvider.MatchesSessionForResume("Spotify.exe", "cloudmusic.exe");

                provider.Stop();

                var ok = rejectFake && rejectPaused && acceptStartupPlaying && rejectRepeat && acceptArtistFill
                    && knownPlan is { FileName: @"C:\Program Files\NetEase\CloudMusic\cloudmusic.exe", UseShellExecute: true }
                    && uwpPlan is { FileName: "explorer.exe", Argument: @"shell:AppsFolder\Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", UseShellExecute: false }
                    && badInjectionPlan is null
                    && recentCount == 6
                    && !hasActive
                    && removedOk && afterRemoveCount == 5
                    && afterClearCount == 0
                    && eventsFired >= 2
                    && resumeUnknownOk && resumeEmptyOk
                    && matchInfLink && mismatchApps
                    && File.Exists(store.DataPath);

                Check("MediaSessionProvider 元数据卫生判据、Safe LaunchPlan 解析、事件与安全恢复兜底", ok,
                    $"rules=({rejectFake},{rejectPaused},{acceptStartupPlaying},{rejectRepeat},{acceptArtistFill}), known={knownPlan?.FileName}, uwp={uwpPlan?.Argument}, count={recentCount}, events={eventsFired}, match={matchInfLink}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 8. 补充测试：RecordTrack 对"先标题无艺人、数秒后补艺人"的原地合并去重
        {
            var dir = CreateTempDir("ArtistMerge");
            try
            {
                var store = new RecentMediaStore(dir);
                var t0 = new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero);
                store.RecordTrack("稻香", "", "", "cloudmusic.exe", t0);
                store.RecordTrack("稻香", "周杰伦", "魔杰座", "cloudmusic.exe", t0.AddSeconds(2), pngRed, "#33AA44");

                var items = store.GetItems();
                var ok = items.Count == 1
                    && items[0].Title == "稻香"
                    && items[0].Artist == "周杰伦"
                    && items[0].Album == "魔杰座"
                    && items[0].AccentColorHex == "#33AA44"
                    && !string.IsNullOrEmpty(items[0].ArtworkPath);

                Check("同曲先到无艺人、随后补齐艺人时原地合并而不产生重复行", ok,
                    $"count={items.Count}, artist={items.FirstOrDefault()?.Artist}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 12. 曲目 ID / 上次播放进度持久化、音乐播放器优先挑选与网易云 playingList 本地 ID 反查及 orpheus:// 协议构造
        {
            var dir = CreateTempDir("IdlePlayerAndNcm");
            try
            {
                var store = new RecentMediaStore(dir);
                var t0 = new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero);
                store.RecordTrack(
                    "Colors (feat. Shion)", "Kirara Magic / Shion", "Colors",
                    "cloudmusic.exe", t0, pngBlue, "#DDB87D",
                    sourceTrackId: "ncm:1419449691", lastPositionSeconds: 161, durationSeconds: 229);
                store.RecordTrack(
                    "Random Short Video", "Someone", "",
                    "Chrome.U45L23M3UC6LVQMGS2EGC5FH7U", t0.AddMinutes(5));

                store.UpdatePlaybackProgress("Colors (feat. Shion)", "Kirara Magic / Shion", 165.0, 229.0);

                var reloaded = new RecentMediaStore(dir);
                reloaded.Load();
                var items = reloaded.GetItems();
                var prefIdx = RecentMediaStore.PickPreferredIdleTrackIndex(items);

                var fakePlayingList = Path.Combine(dir, "playingList");
                File.WriteAllText(fakePlayingList, """
                {
                  "list": [
                    { "id": "1853327677", "track": { "id": 1853327677, "name": "In My Room (feat. KMNZ LIZ)", "artists": [{ "name": "キツネDJ" }, { "name": "KMNZ" }] } },
                    { "id": "1419449691", "track": { "id": 1419449691, "name": "Colors (feat. Shion)", "artists": [{ "name": "Kirara Magic" }] } }
                  ]
                }
                """, Encoding.UTF8);

                var directId = MediaSessionProvider.ResolveNetEaseSongId(items[1], fakePlayingList);
                var fallbackItem = new RecentMediaItem
                {
                    Title = "In My Room (feat. KMNZ LIZ)",
                    Artist = "キツネDJ / KMNZ",
                    SourceAppId = "cloudmusic.exe",
                    SourceAppDisplayName = "NetEase Music",
                    PlayedAtUtc = t0,
                };
                var fallbackId = MediaSessionProvider.ResolveNetEaseSongId(fallbackItem, fakePlayingList);
                var playUri = MediaSessionProvider.BuildNetEasePlayUri(fallbackId);
                var rejectBadUri = MediaSessionProvider.BuildNetEasePlayUri("123;calc.exe") is null;

                var ok = items.Count == 2
                    && prefIdx == 1
                    && items[1].SourceTrackId == "ncm:1419449691"
                    && items[1].LastPositionSeconds == 165.0
                    && items[1].DurationSeconds == 229.0
                    && directId == "1419449691"
                    && fallbackId == "1853327677"
                    && playUri == "orpheus://song/1853327677/?autoplay=1"
                    && rejectBadUri;

                Check("曲目 ID/上次进度持久化、空闲音乐优先挑专用播放器、网易云 playingList 反查与 orpheus:// 校验", ok,
                    $"prefIdx={prefIdx}, direct={directId}, fb={fallbackId}, uri={playUri}, pos={items.ElementAtOrDefault(1)?.LastPositionSeconds}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 13. 旧版明文 JSON 自动迁移为 DPAPI 密文 + 全敏感字段加密往返
        {
            var dir = CreateTempDir("DpapiMigration");
            try
            {
                var artDir = Path.Combine(dir, RecentMediaStore.ArtworkFolderName);
                Directory.CreateDirectory(artDir);
                var coverPath = Path.Combine(artDir, "legacy-cover.png");
                File.WriteAllBytes(coverPath, pngRed);

                var legacyJson = """
                {
                  "version": 1,
                  "items": [
                    {
                      "title": "秘密の夜",
                      "artist": "東京事変",
                      "album": "大人",
                      "sourceAppId": "cloudmusic.exe",
                      "sourceAppDisplayName": "NetEase Music",
                      "playedAtUtc": "2026-12-01T10:00:00+00:00",
                      "artworkFile": "legacy-cover.png",
                      "accentColorHex": "#AA2244",
                      "sourceTrackId": "ncm:987654321",
                      "lastPositionSeconds": 42.5,
                      "durationSeconds": 210.0
                    }
                  ]
                }
                """;
                var dataPath = Path.Combine(dir, RecentMediaStore.DataFileName);
                File.WriteAllText(dataPath, legacyJson, new UTF8Encoding(false));

                var store = new RecentMediaStore(dir);
                store.Load();
                var loadedItems = store.GetItems();
                var upgradedJson = File.ReadAllText(dataPath, Encoding.UTF8);

                using var doc = JsonDocument.Parse(upgradedJson);
                var diskItem = doc.RootElement.GetProperty("items")[0];
                var allTextEncryptedOnDisk =
                    SecureText.IsProtected(diskItem.GetProperty("title").GetString())
                    && SecureText.IsProtected(diskItem.GetProperty("artist").GetString())
                    && SecureText.IsProtected(diskItem.GetProperty("album").GetString())
                    && SecureText.IsProtected(diskItem.GetProperty("sourceAppId").GetString())
                    && SecureText.IsProtected(diskItem.GetProperty("sourceAppDisplayName").GetString())
                    && SecureText.IsProtected(diskItem.GetProperty("sourceTrackId").GetString())
                    && diskItem.GetProperty("artworkFile").GetString() == "legacy-cover.png";

                var noPlaintextOnDisk = !upgradedJson.Contains("秘密の夜", StringComparison.Ordinal)
                    && !upgradedJson.Contains("東京事変", StringComparison.Ordinal)
                    && !upgradedJson.Contains("大人", StringComparison.Ordinal)
                    && !upgradedJson.Contains("cloudmusic.exe", StringComparison.OrdinalIgnoreCase)
                    && !upgradedJson.Contains("NetEase Music", StringComparison.Ordinal)
                    && !upgradedJson.Contains("ncm:987654321", StringComparison.Ordinal);

                var reloaded = new RecentMediaStore(dir);
                reloaded.Load();
                var roundTripItems = reloaded.GetItems();

                var ok = loadedItems.Count == 1
                    && roundTripItems.Count == 1
                    && allTextEncryptedOnDisk
                    && noPlaintextOnDisk
                    && roundTripItems[0].Title == "秘密の夜"
                    && roundTripItems[0].Artist == "東京事変"
                    && roundTripItems[0].Album == "大人"
                    && roundTripItems[0].SourceAppId == "cloudmusic.exe"
                    && roundTripItems[0].SourceAppDisplayName == "NetEase Music"
                    && roundTripItems[0].SourceTrackId == "ncm:987654321"
                    && roundTripItems[0].AccentColorHex == "#AA2244"
                    && roundTripItems[0].LastPositionSeconds == 42.5
                    && roundTripItems[0].DurationSeconds == 210.0
                    && !string.IsNullOrEmpty(roundTripItems[0].ArtworkPath)
                    && File.Exists(roundTripItems[0].ArtworkPath);

                Check("旧版明文 JSON 自动加载并升级重写为 DPAPI 密文，全文本字段加密往返无明文残留", ok,
                    $"count={roundTripItems.Count}, allEnc={allTextEncryptedOnDisk}, noPlain={noPlaintextOnDisk}, title={roundTripItems.FirstOrDefault()?.Title}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 14. 跨用户/损坏 DPAPI 密文安全丢弃（不抛异常、不误备份 .corrupt、保留同文件内本用户有效条目）
        {
            var dir = CreateTempDir("DpapiUndecryptable");
            try
            {
                var artDir = Path.Combine(dir, RecentMediaStore.ArtworkFolderName);
                Directory.CreateDirectory(artDir);
                var foreignArt = Path.Combine(artDir, "foreign-user-art.png");
                File.WriteAllBytes(foreignArt, pngBlue);

                var foreignCipher = SecureText.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes("other-windows-user-dpapi-blob-0123456789"));
                var malformedCipher = SecureText.Prefix + "not-valid-base64!!!";
                var validTitle = SecureText.Protect("Current User Song");
                var validArtist = SecureText.Protect("Current User Artist");
                var validSource = SecureText.Protect("Spotify.exe");
                var validSourceName = SecureText.Protect("Spotify");

                var mixedJson = $$"""
                {
                  "version": 1,
                  "items": [
                    {
                      "title": "{{foreignCipher}}",
                      "artist": "{{foreignCipher}}",
                      "playedAtUtc": "2026-12-01T11:00:00+00:00",
                      "artworkFile": "foreign-user-art.png"
                    },
                    {
                      "title": "{{validTitle}}",
                      "artist": "{{foreignCipher}}",
                      "playedAtUtc": "2026-12-01T11:05:00+00:00"
                    },
                    {
                      "title": "{{validTitle}}",
                      "artist": "{{validArtist}}",
                      "sourceAppId": "{{validSource}}",
                      "sourceAppDisplayName": "{{validSourceName}}",
                      "sourceTrackId": "{{malformedCipher}}",
                      "playedAtUtc": "2026-12-01T11:10:00+00:00"
                    },
                    {
                      "title": "{{validTitle}}",
                      "artist": "{{validArtist}}",
                      "sourceAppId": "{{validSource}}",
                      "sourceAppDisplayName": "{{validSourceName}}",
                      "playedAtUtc": "2026-12-01T11:15:00+00:00"
                    }
                  ]
                }
                """;
                var dataPath = Path.Combine(dir, RecentMediaStore.DataFileName);
                File.WriteAllText(dataPath, mixedJson, new UTF8Encoding(false));

                var store = new RecentMediaStore(dir);
                store.Load();
                var mixedItems = store.GetItems();
                var corruptBackupAfterMixed = File.Exists(dataPath + ".corrupt");
                var foreignArtPruned = !File.Exists(foreignArt);

                var allForeignJson = $$"""
                {
                  "version": 1,
                  "items": [
                    {
                      "title": "{{foreignCipher}}",
                      "artist": "{{foreignCipher}}",
                      "playedAtUtc": "2026-12-01T12:00:00+00:00"
                    }
                  ]
                }
                """;
                File.WriteAllText(dataPath, allForeignJson, new UTF8Encoding(false));
                var storeAllForeign = new RecentMediaStore(dir);
                storeAllForeign.Load();
                var emptyAfterForeign = storeAllForeign.GetItems().Count == 0;
                var corruptBackupAfterForeign = File.Exists(dataPath + ".corrupt");

                var ok = mixedItems.Count == 1
                    && mixedItems[0].Title == "Current User Song"
                    && mixedItems[0].Artist == "Current User Artist"
                    && mixedItems[0].SourceAppDisplayName == "Spotify"
                    && !corruptBackupAfterMixed
                    && foreignArtPruned
                    && emptyAfterForeign
                    && !corruptBackupAfterForeign;

                Check("跨用户/损坏 DPAPI 密文安全丢弃而不抛异常，保留有效条目并清理孤立封面", ok,
                    $"mixedCount={mixedItems.Count}, title={mixedItems.FirstOrDefault()?.Title}, corrupt={corruptBackupAfterMixed}/{corruptBackupAfterForeign}, pruned={foreignArtPruned}, emptyForeign={emptyAfterForeign}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 15. F01: recent-art / 数据目录联接点（mklink /J）与文件符号链接防护（不删写外部哨兵、不统计外部字节）
        {
            var dir = CreateTempDir("F01_ArtJunction");
            var externalDir = CreateTempDir("F01_ExternalArt");
            var dataLinkParent = CreateTempDir("F01_DataLinkParent");
            var externalDataDir = CreateTempDir("F01_ExternalData");
            var artJunction = Path.Combine(dir, RecentMediaStore.ArtworkFolderName);
            var dataJunction = Path.Combine(dataLinkParent, "data-junction");
            try
            {
                var sentinel = Path.Combine(externalDir, "synthetic-user-file.txt");
                File.WriteAllText(sentinel, "SYNTHETIC_ONLY", Encoding.UTF8);
                CreateJunction(artJunction, externalDir);

                var store = new RecentMediaStore(dir);
                var bytesBeforeRecord = store.GetStorageSizeBytes();
                store.Load();
                var sentinelAfterLoad = File.Exists(sentinel);

                var clearBlocked = !store.TryClear();
                var sentinelAfterClear = File.Exists(sentinel);

                store.Clear();
                var sentinelAfterVoidClear = File.Exists(sentinel);

                var rec = store.RecordTrack("Junction Track", "Artist", null, "Spotify.exe",
                    DateTimeOffset.UtcNow, pngRed, "#DC143C");
                var externalFilesAfterRecord = Directory.GetFiles(externalDir);

                // 数据目录自身是 junction 时同样拒绝加载、清空、写盘与字节统计
                var externalDataArtDir = Path.Combine(externalDataDir, RecentMediaStore.ArtworkFolderName);
                Directory.CreateDirectory(externalDataArtDir);
                var dataSentinel = Path.Combine(externalDataArtDir, "data-sentinel.txt");
                File.WriteAllText(dataSentinel, "SYNTHETIC_DATA_ONLY", Encoding.UTF8);
                CreateJunction(dataJunction, externalDataDir);

                var dataLinkStore = new RecentMediaStore(dataJunction);
                dataLinkStore.Load();
                var dataClearBlocked = !dataLinkStore.TryClear();
                var dataSentinelIntact = File.Exists(dataSentinel);
                var dataLinkStorageBytes = dataLinkStore.GetStorageSizeBytes();

                var ok = bytesBeforeRecord == 0
                    && sentinelAfterLoad
                    && clearBlocked && sentinelAfterClear && sentinelAfterVoidClear
                    && rec is not null && rec.ArtworkPath is null
                    && externalFilesAfterRecord.Length == 1 && File.Exists(sentinel)
                    && dataClearBlocked && dataSentinelIntact && dataLinkStorageBytes == 0;

                Check("F01: 目录联接点（recent-art 与数据根目录）被拒绝，Load/TryClear/RecordTrack 均不删写或统计外部哨兵", ok,
                    $"bytesBefore={bytesBeforeRecord}, load={sentinelAfterLoad}, clearBlocked={clearBlocked}, " +
                    $"clearKeep={sentinelAfterClear}/{sentinelAfterVoidClear}, artPath={rec?.ArtworkPath ?? "null"}, " +
                    $"extFiles={externalFilesAfterRecord.Length}, dataLink={dataClearBlocked}/{dataSentinelIntact}/{dataLinkStorageBytes}");
            }
            finally
            {
                CleanupJunction(artJunction);
                CleanupJunction(dataJunction);
                CleanupTempDir(dir);
                CleanupTempDir(externalDir);
                CleanupTempDir(dataLinkParent);
                CleanupTempDir(externalDataDir);
            }
        }

        // 16. F06: 临时读取失败（文件独占锁）保留内存记录与有效封面、不生成 .corrupt 备份，解锁后可恢复
        {
            var dir = CreateTempDir("F06_TransientLock");
            try
            {
                var store = new RecentMediaStore(dir);
                var recorded = store.RecordTrack(
                    "Locked Valid Song", "Valid Artist", "Album", "Spotify.exe",
                    DateTimeOffset.UtcNow, pngRed, "#DC143C");
                var artPath = recorded?.ArtworkPath;
                store.Load();

                var preCount = store.Count;
                var preArtExists = !string.IsNullOrEmpty(artPath) && File.Exists(artPath);

                int countAfterLockedLoad;
                bool artAfterLockedLoad;
                bool corruptDuringLock;
                int coldCountDuringLock;
                bool artAfterColdLockedLoad;

                using (var held = new FileStream(store.DataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    store.Load();
                    countAfterLockedLoad = store.Count;
                    artAfterLockedLoad = !string.IsNullOrEmpty(artPath) && File.Exists(artPath);
                    corruptDuringLock = File.Exists(store.DataPath + ".corrupt");

                    var coldStore = new RecentMediaStore(dir);
                    coldStore.Load();
                    coldCountDuringLock = coldStore.Count;
                    artAfterColdLockedLoad = !string.IsNullOrEmpty(artPath) && File.Exists(artPath);
                }

                var recovered = new RecentMediaStore(dir);
                recovered.Load();
                var recoveredItems = recovered.GetItems();

                var ok = preCount == 1 && preArtExists
                    && countAfterLockedLoad == 1
                    && store.GetItems()[0].Title == "Locked Valid Song"
                    && artAfterLockedLoad
                    && !corruptDuringLock
                    && coldCountDuringLock == 0
                    && artAfterColdLockedLoad
                    && recoveredItems.Count == 1
                    && recoveredItems[0].Title == "Locked Valid Song"
                    && recoveredItems[0].ArtworkPath == artPath;

                Check("F06: recent-media.json 被独占锁定时 Load() 保留内存记录与有效封面、不误写 .corrupt，解锁后正常恢复", ok,
                    $"pre={preCount}/{preArtExists}, locked={countAfterLockedLoad}/{artAfterLockedLoad}, " +
                    $"corrupt={corruptDuringLock}, cold={coldCountDuringLock}/{artAfterColdLockedLoad}, recovered={recoveredItems.Count}");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        // 17. F02: recent-media.json 被锁定导致持久化失败时 TryClear() 诚实返回 false，解锁重试后返回 true 且不复活
        {
            var dir = CreateTempDir("F02_ClearFailureHonesty");
            try
            {
                var store = new RecentMediaStore(dir);
                var recorded = store.RecordTrack(
                    "Locked Clear Song", "Artist", "Album", "Spotify.exe",
                    DateTimeOffset.UtcNow, pngBlue, "#4169E1");
                var artPath = recorded?.ArtworkPath;
                var bytesBefore = File.ReadAllBytes(store.DataPath);

                bool clearWhileLocked;
                int countWhileLocked;
                bool diskUnchangedWhileLocked;
                bool artIntactWhileLocked;
                int reloadWhileLocked;

                using (var held = new FileStream(store.DataPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    clearWhileLocked = store.TryClear();
                    countWhileLocked = store.Count;
                    diskUnchangedWhileLocked = bytesBefore.SequenceEqual(File.ReadAllBytes(store.DataPath));
                    artIntactWhileLocked = !string.IsNullOrEmpty(artPath) && File.Exists(artPath);

                    var checkReload = new RecentMediaStore(dir);
                    checkReload.Load();
                    reloadWhileLocked = checkReload.Count;
                }

                var clearAfterUnlock = store.TryClear();
                var countAfterUnlock = store.Count;
                var artDeletedAfterUnlock = !string.IsNullOrEmpty(artPath) && !File.Exists(artPath);
                var reloadAfterUnlock = new RecentMediaStore(dir);
                reloadAfterUnlock.Load();

                var ok = !clearWhileLocked
                    && countWhileLocked == 1
                    && diskUnchangedWhileLocked
                    && artIntactWhileLocked
                    && reloadWhileLocked == 1
                    && clearAfterUnlock
                    && countAfterUnlock == 0
                    && artDeletedAfterUnlock
                    && reloadAfterUnlock.Count == 0;

                Check("F02: recent-media.json 锁定时 TryClear() 诚实返回 false 并保持状态一致，解锁重试后清空且重启不复活", ok,
                    $"locked=({clearWhileLocked},{countWhileLocked},{diskUnchangedWhileLocked},{artIntactWhileLocked},{reloadWhileLocked}), " +
                    $"unlock=({clearAfterUnlock},{countAfterUnlock},{artDeletedAfterUnlock},{reloadAfterUnlock.Count})");
            }
            finally
            {
                CleanupTempDir(dir);
            }
        }

        TestArtworkThumbnails(Check);
        TestVersionIsolation(Check, pngRed);
        TestColdLoadRecovery(Check, pngRed, pngBlue);
        TestResumeFallback(Check);
        string[] browsers = [@"C:\Test\Chrome.exe", "Chrome.Beta", "msedge.dev", "Mozilla.Firefox_example!App",
            "Chrome.U45L23M3UC6LVQMGS2EGC5FH7U", "opera.exe"];
        string[] players = ["OperaMusic.exe", "BravePlayer.exe", "MyChrome.exe", "Arcade.exe", "FirefoxRadio.exe"];
        Check("浏览器按进程名、应用包与渠道匹配，过滤开关不误伤独立播放器",
            browsers.All(id => MediaSessionProvider.ShouldIgnoreSessionSource(id, true)
                && !MediaSessionProvider.ShouldIgnoreSessionSource(id, false))
            && players.All(id => !MediaSessionProvider.ShouldIgnoreSessionSource(id, true))
            && !RecentMediaStore.IsBrowserSource("OperaMusic.exe", "Opera"),
            "浏览器标识或独立播放器分类错误");

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static void TestArtworkThumbnails(Action<string, bool, string> check)
    {
        static BitmapFrame Decode(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }

        static byte[] Encode(BitmapSource bmp, BitmapEncoder encoder)
        {
            using var ms = new MemoryStream();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            encoder.Save(ms);
            return ms.ToArray();
        }

        static BitmapSource MakeNoiseBitmap(int width, int height, int seed)
        {
            var stride = width * 4;
            var pixels = new byte[stride * height];
            var rng = new Random(seed);
            rng.NextBytes(pixels);
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            bmp.Freeze();
            return bmp;
        }

        foreach (var (width, height) in new[] { (640, 320), (320, 640), (320, 320) })
        {
            var raw = CreateSolidPngBytes(Colors.Crimson, width, height);
            var result = RecentMediaStore.PrepareThumbnailBytes(raw);
            var frame = Decode(result?.Bytes ?? raw);
            int divisor = Math.Max(width, height) / 160;
            check($"封面按长边等比缩放 {width}×{height}",
                result?.Ext == ".jpg" && frame.PixelWidth == width / divisor && frame.PixelHeight == height / divisor,
                $"{result?.Ext} {frame.PixelWidth}×{frame.PixelHeight}");
            if (result is { } jpeg)
                check("小 JPEG 原样复用", ReferenceEquals(RecentMediaStore.PrepareThumbnailBytes(jpeg.Bytes)?.Bytes, jpeg.Bytes),
                    "重复编码");
        }

        // 大 JPEG 缩放至 160×120
        {
            var largeJpg = Encode(MakeNoiseBitmap(640, 480, 7), new JpegBitmapEncoder { QualityLevel = 90 });
            var res = RecentMediaStore.PrepareThumbnailBytes(largeJpg);
            var f = res is not null ? Decode(res.Value.Bytes) : null;
            check("大 JPEG 按长边缩放 640×480 → 160×120",
                res?.Ext == ".jpg" && f?.PixelWidth == 160 && f?.PixelHeight == 120,
                $"{res?.Ext} {f?.PixelWidth}×{f?.PixelHeight}");
        }

        // 小 PNG (<= 48 KiB) 原样复用，超过 48 KiB 的 160×160 PNG 保持 .png 重编码
        var small = CreateSolidPngBytes(Colors.Blue, 160, 80);
        check("160px 小 PNG 原样复用", ReferenceEquals(RecentMediaStore.PrepareThumbnailBytes(small)?.Bytes, small), "重复编码");
        {
            var heavySmallPng = Encode(MakeNoiseBitmap(160, 160, 42), new PngBitmapEncoder());
            var res = RecentMediaStore.PrepareThumbnailBytes(heavySmallPng);
            var f = res is not null ? Decode(res.Value.Bytes) : null;
            check("160×160 超过 48 KiB 的 PNG 重编码保持 .png 且尺寸不变",
                heavySmallPng.Length > 48 * 1024
                && res is { Ext: ".png" }
                && !ReferenceEquals(res.Value.Bytes, heavySmallPng)
                && f?.PixelWidth == 160 && f?.PixelHeight == 160,
                $"inLen={heavySmallPng.Length}, ext={res?.Ext}, dims={f?.PixelWidth}×{f?.PixelHeight}");
        }

        // 非 PNG/JPEG 格式（小 BMP/GIF 与大 BMP）统一转 .jpg 并按长边缩放
        {
            var smallBmp = Encode(MakeNoiseBitmap(80, 80, 11), new BmpBitmapEncoder());
            var smallGif = Encode(MakeNoiseBitmap(80, 80, 13), new GifBitmapEncoder());
            var largeBmp = Encode(MakeNoiseBitmap(320, 160, 17), new BmpBitmapEncoder());
            var rBmp = RecentMediaStore.PrepareThumbnailBytes(smallBmp);
            var rGif = RecentMediaStore.PrepareThumbnailBytes(smallGif);
            var rLargeBmp = RecentMediaStore.PrepareThumbnailBytes(largeBmp);
            var fLarge = rLargeBmp is not null ? Decode(rLargeBmp.Value.Bytes) : null;
            check("非 PNG/JPEG 格式（BMP/GIF）转 .jpg 并按长边缩放",
                rBmp?.Ext == ".jpg" && rGif?.Ext == ".jpg" && rLargeBmp?.Ext == ".jpg"
                && fLarge?.PixelWidth == 160 && fLarge?.PixelHeight == 80,
                $"bmp={rBmp?.Ext}, gif={rGif?.Ext}, largeBmp={rLargeBmp?.Ext} {fLarge?.PixelWidth}×{fLarge?.PixelHeight}");
        }

        // 奇数与极端宽高比边界（防 0px 崩溃）
        {
            var extremesOk = true;
            var detail = "";
            foreach (var (w, h) in new[] { (1000, 333), (333, 1000), (161, 160), (160, 161), (1000, 1) })
            {
                var raw = CreateSolidPngBytes(Colors.Teal, w, h);
                var res = RecentMediaStore.PrepareThumbnailBytes(raw);
                var f = res is not null ? Decode(res.Value.Bytes) : null;
                var ok = res?.Ext == ".jpg" && f is not null
                    && f.PixelWidth >= 1 && f.PixelHeight >= 1
                    && Math.Max(f.PixelWidth, f.PixelHeight) == 160;
                if (!ok)
                {
                    extremesOk = false;
                    detail = $"failed at {w}×{h}: {res?.Ext} {f?.PixelWidth}×{f?.PixelHeight}";
                    break;
                }
            }
            check("奇数与极端宽高比（1000×333 / 161×160 / 1000×1）安全缩放无 0px 异常", extremesOk, detail);
        }

        // 损坏封面与空字节边界（含 PNG 与 JPEG 头）
        var brokenPng = new byte[512 * 1024];
        small.AsSpan(0, 8).CopyTo(brokenPng);
        var brokenJpg = new byte[1024];
        brokenJpg[0] = 0xFF;
        brokenJpg[1] = 0xD8;
        brokenJpg[2] = 0xFF;
        var brokenJpgTooBig = new byte[512 * 1024 + 1];
        brokenJpg.AsSpan(0, 3).CopyTo(brokenJpgTooBig);
        check("损坏封面只回退有已知 PNG/JPEG 头且不超过 512 KiB 的数据，空数组返回 null",
            ReferenceEquals(RecentMediaStore.PrepareThumbnailBytes(brokenPng)?.Bytes, brokenPng)
            && ReferenceEquals(RecentMediaStore.PrepareThumbnailBytes(brokenJpg)?.Bytes, brokenJpg)
            && RecentMediaStore.PrepareThumbnailBytes([.. brokenPng, 0]) is null
            && RecentMediaStore.PrepareThumbnailBytes(brokenJpgTooBig) is null
            && RecentMediaStore.PrepareThumbnailBytes([1, 2, 3]) is null
            && RecentMediaStore.PrepareThumbnailBytes([]) is null,
            "损坏封面或空输入回退边界错误");
    }

    private static void TestVersionIsolation(Action<string, bool, string> check, byte[] art)
    {
        var dir = CreateTempDir("TrackVersion");
        try
        {
            var store = new RecentMediaStore(dir);
            const string cloud = "cloudmusic.exe";
            const string spotify = "Spotify.exe";
            void Seed() => store.RecordTrack("Song", "Artist", "One", cloud, artworkBytes: art,
                accentColorHex: "#FF1234", sourceTrackId: "ncm:101", lastPositionSeconds: 98, durationSeconds: 120);
            Seed();
            store.RecordTrack("Song", "Artist", "Two", spotify, durationSeconds: 240);
            bool lateProgress = store.UpdatePlaybackProgress("Song", "Artist", 99, 120, "ncm:101", cloud, "One");
            bool lateArt = store.UpdateArtwork("Song", "Artist", art, sourceAppId: cloud, album: "One");
            var reloaded = new RecentMediaStore(dir);
            reloaded.Load();
            var tracks = reloaded.GetItems();
            var fakeList = Path.Combine(dir, "playingList");
            var staleId = new RecentMediaItem { Title = "Song", SourceAppId = spotify,
                SourceAppDisplayName = "NetEase Music", SourceTrackId = "ncm:101" };
            check("跨播放器同名曲不继承旧曲号、封面或进度，重载与延迟回写也保持隔离",
                !lateProgress && !lateArt && tracks is [{ SourceAppId: spotify, Album: "Two", DurationSeconds: 240,
                    LastPositionSeconds: null, SourceTrackId: null, AccentColorHex: null, ArtworkPath: null }]
                && MediaSessionProvider.ResolveNetEaseSongId(staleId, fakeList) is null
                && MediaSessionProvider.ExtractSourceTrackId(spotify, "NCM-101") is null,
                $"count={tracks.Count}, lateProgress={lateProgress}, lateArt={lateArt}");

            foreach (var (app, album, duration, id) in new[]
            {
                (spotify, "One", 120, (string?)null), (cloud, "Two", 120, null),
                (cloud, "One", 240, null), (cloud, "One", 120, "ncm:202")
            })
            {
                Seed();
                var item = store.RecordTrack("Song", "Artist", album, app, sourceTrackId: id, durationSeconds: duration);
                check($"独立版本变化清理旧字段，拒绝旧进度与封面（{app} / {album} / {duration} / {id}）",
                    item is { LastPositionSeconds: null, ArtworkPath: null, AccentColorHex: null }
                    && item.SourceTrackId == id
                    && !store.UpdatePlaybackProgress("Song", "Artist", 100, 120, "ncm:101", cloud, "One")
                    && !store.UpdateArtwork("Song", "Artist", art, sourceAppId: cloud, album: "One",
                        sourceTrackId: "ncm:101", durationSeconds: 120),
                    $"position={item?.LastPositionSeconds}, id={item?.SourceTrackId}");
            }
            Seed();
            var same = store.RecordTrack("Song", "Artist", "One", cloud, durationSeconds: 120.1);
            check("同一版本时长轻微漂移保留曲号、进度和封面",
                same is { SourceTrackId: "ncm:101", LastPositionSeconds: 98, ArtworkPath: not null },
                "同一首歌的恢复信息被清空");

            File.WriteAllText(fakeList, """
                {"list":[
                  {"track":{"id":101,"name":"Song","artists":[{"name":"Artist"}],"album":{"name":"One"},"duration":120000}},
                  {"track":{"id":202,"name":"Song","artists":[{"name":"Artist"}],"album":{"name":"Two"},"duration":240000}}
                ]}
                """);
            var target = new RecentMediaItem { Title = "Song", Artist = "Artist", SourceAppId = cloud, Album = "Two" };
            check("本地曲库反查按专辑和时长排除同名旧版本",
                MediaSessionProvider.ResolveNetEaseSongId(target, fakeList) == "202"
                && MediaSessionProvider.ResolveNetEaseSongId(target with { Album = "", DurationSeconds = 240 }, fakeList) == "202"
                && MediaSessionProvider.ResolveNetEaseSongId(target with { Album = "Three" }, fakeList) is null,
                "误用不同专辑或时长的曲号");
        }
        finally { CleanupTempDir(dir); }
    }

    private static void TestColdLoadRecovery(Action<string, bool, string> check, byte[] art1, byte[] art2)
    {
        var dir = CreateTempDir("ColdHistoryLock");
        try
        {
            RecentMediaStore Reload()
            {
                var store = new RecentMediaStore(dir);
                store.Load();
                return store;
            }
            var seed = new RecentMediaStore(dir);
            var old = seed.RecordTrack("A", "Artist", "", "Spotify.exe", artworkBytes: art1);
            seed.RecordTrack("B", "Artist", "", "Spotify.exe");
            RecentMediaStore cold;
            using (File.Open(seed.DataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                cold = Reload();
            cold.RecordTrack("C", "Artist", "", "Spotify.exe");
            check("首次读取独占锁解除后再记录歌曲，旧历史仍可重载",
                Reload().Items.Select(i => i.Title).SequenceEqual(["C", "B", "A"]) && File.Exists(old?.ArtworkPath),
                "新记录覆盖了原历史或封面");

            using (File.Open(seed.DataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                cold = Reload();
                cold.RecordTrack("D", "Artist", "", "Spotify.exe", artworkBytes: art2);
                cold.UpdatePlaybackProgress("D", "Artist", 30, 120);
                cold.RetryPendingSave();
                check("首次读取仍被锁定时暂存新歌与进度，保留未读历史封面",
                    cold.HasPendingSave && cold.Items is [{ Title: "D", LastPositionSeconds: 30 }]
                    && File.Exists(old?.ArtworkPath) && !File.Exists(seed.DataPath + ".corrupt"),
                    $"count={cold.Count}, pending={cold.HasPendingSave}");
            }
            cold.RetryPendingSave();
            var merged = Reload().Items;
            check("解锁重试合并新旧记录，无需再切一首歌",
                !cold.HasPendingSave && merged.Select(i => i.Title).SequenceEqual(["D", "C", "B", "A"])
                && merged[0].LastPositionSeconds == 30 && File.Exists(merged[0].ArtworkPath) && File.Exists(old?.ArtworkPath),
                $"count={merged.Count}, pending={cold.HasPendingSave}");

            using (File.Open(seed.DataPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                cold.RecordTrack("E", "Artist", "", "Spotify.exe");
                check("单独写锁不丢内存新曲，也不改动已保存的历史",
                    cold.HasPendingSave && cold.Count == 5 && Reload().Count == 4,
                    $"count={cold.Count}, pending={cold.HasPendingSave}");
            }
            cold.RetryPendingSave();
            check("写锁解除后重试保存新记录", !cold.HasPendingSave && Reload().Count == 5, "写锁恢复失败");

            using (File.Open(seed.DataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                cold = Reload();
                cold.RecordTrack("F", "Artist", "", "Spotify.exe");
            }
            var cleared = cold.TryClear();
            cold.RetryPendingSave();
            check("主动清空同时撤销首次加载失败期间暂存的新曲",
                cleared && !cold.HasPendingSave && Reload().Count == 0 && !File.Exists(old?.ArtworkPath),
                $"cleared={cleared}, pending={cold.HasPendingSave}");
        }
        finally { CleanupTempDir(dir); }
    }

    private static void TestResumeFallback(Action<string, bool, string> check)
    {
        foreach (var (latest, current, expected, toggles) in new[]
        {
            (PlaybackStatus.Playing, true, true, 0), (PlaybackStatus.Paused, false, false, 0),
            (PlaybackStatus.Closed, true, false, 0), (PlaybackStatus.Paused, true, true, 1)
        })
        {
            var status = PlaybackStatus.Paused;
            var active = true;
            int attempts = 0, toggled = 0;
            var play = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = MediaSessionProvider.TryResumePlaybackAsync(() => status,
                () => { attempts++; return play.Task; },
                () => { toggled++; return Task.FromResult(true); }, () => active);
            status = latest;
            active = current;
            play.SetResult(false);
            var result = pending.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            check($"恢复播放请求返回失败后核对会话与最新状态（{latest}, current={current}）",
                attempts == 1 && result == expected && toggled == toggles,
                $"attempts={attempts}, result={result}, toggled={toggled}");
        }
    }

    private static byte[] CreateSolidPngBytes(Color color, int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = color.A;
        }

        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();

        using var ms = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static string CreateTempDir(string suffix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Shima_RecentMediaTest_{suffix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CreateJunction(string linkPath, string targetPath)
    {
        using var cmd = Process.Start(new ProcessStartInfo(
            "cmd.exe",
            $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (cmd is null)
            throw new InvalidOperationException("无法启动 mklink 进程");
        cmd.WaitForExit();
        if (cmd.ExitCode != 0)
            throw new InvalidOperationException($"mklink /J 失败 (exit={cmd.ExitCode}): {cmd.StandardError.ReadToEnd()}");
    }

    private static void CleanupJunction(string linkPath)
    {
        try
        {
            if (Directory.Exists(linkPath) || (File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0)
            {
                // 仅移除联接点本身，绝不递归清理目标目录内容
                Directory.Delete(linkPath, recursive: false);
            }
        }
        catch { }
    }

    private static void CleanupTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }
}
