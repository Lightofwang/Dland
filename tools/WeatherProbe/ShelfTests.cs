using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shima.Core;

namespace WeatherProbe;

/// <summary>
/// 中转站剪贴板与临时物理文件 5 小时 TTL 自动销毁单元测试套件（R3 / R4 / v2-shelf）。
/// 覆盖：5h 精确边界 TTL、ISO-8601 持久化、旧版数据向下兼容、损坏备份(.corrupt)、
/// 图片自复制双回声去重、拖拽 PNG 懒物化与物理清理、Files vs ClipboardFiles 加载语义、多线程自复制并发安全。
/// </summary>
public static class ShelfTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 中转站 5 小时 TTL、图片去重、拖出与物理清理自检（ShelfStore，离线隔离）===");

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

        void RunCase(string name, Action body)
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                fail++;
                Console.WriteLine($"  ✗ {name} —— 未预期异常: {ex.GetType().Name}: {ex.Message}");
            }
        }

        var jsonOptions = new JsonSerializerOptions
        {
            Converters = { new ShelfStore.PersistedItemConverter() },
        };

        // 1. TTL 常量定义等于 5 小时
        RunCase("TTL 常量定义等于 5 小时", () =>
        {
            bool ttlOk = ShelfEntry.Ttl == TimeSpan.FromHours(5) && ShelfStore.Ttl == TimeSpan.FromHours(5);
            Check("TTL 常量定义等于 5 小时", ttlOk,
                $"ShelfEntry.Ttl={ShelfEntry.Ttl}, ShelfStore.Ttl={ShelfStore.Ttl}");
        });

        // 2. IsTemporary 默认值与 IsExpired 时间戳判定
        RunCase("IsTemporary 默认值与 IsExpired 时间戳判定", () =>
        {
            var freshEntry = new ShelfEntry { Kind = ShelfKind.Text, Text = "fresh", At = DateTime.Now - TimeSpan.FromHours(4.9) };
            var expiredEntry = new ShelfEntry { Kind = ShelfKind.Text, Text = "expired", At = DateTime.Now - TimeSpan.FromHours(5.1) };
            var utcExpiredEntry = new ShelfEntry { Kind = ShelfKind.Text, Text = "utc_expired", At = DateTime.UtcNow - TimeSpan.FromHours(5.5) };
            var tempFileEntry = new ShelfEntry { Kind = ShelfKind.File, Text = "C:\\test.tmp", IsTemporary = true };

            bool expOk = !freshEntry.IsExpired()
                      && expiredEntry.IsExpired()
                      && utcExpiredEntry.IsExpired()
                      && !freshEntry.IsTemporary
                      && tempFileEntry.IsTemporary;
            Check("IsTemporary 默认值与 IsExpired 时间戳判定", expOk,
                $"FreshExp={freshEntry.IsExpired()}, ExpiredExp={expiredEntry.IsExpired()}, UtcExp={utcExpiredEntry.IsExpired()}, FreshIsTemp={freshEntry.IsTemporary}, TempIsTemp={tempFileEntry.IsTemporary}");
        });

        // 3. PersistedItem ISO-8601 往返序列化
        RunCase("PersistedItem ISO-8601 往返序列化", () =>
        {
            var originalItem = new ShelfStore.PersistedItem
            {
                Text = "roundtrip payload",
                At = new DateTime(2026, 11, 24, 9, 30, 0, DateTimeKind.Local),
                IsTemporary = true,
            };
            var serializedJson = JsonSerializer.Serialize(originalItem, jsonOptions);
            var deserializedItem = JsonSerializer.Deserialize<ShelfStore.PersistedItem>(serializedJson, jsonOptions);

            bool roundtripOk = deserializedItem is not null
                            && deserializedItem.Text == "roundtrip payload"
                            && deserializedItem.IsTemporary
                            && deserializedItem.At.Kind == DateTimeKind.Utc
                            && Math.Abs((deserializedItem.At - originalItem.At.ToUniversalTime()).TotalSeconds) < 2
                            && serializedJson.Contains("roundtrip payload")
                            && serializedJson.Contains("IsTemporary");
            Check("PersistedItem ISO-8601 往返序列化", roundtripOk,
                $"Json={serializedJson}, DeserializedText={deserializedItem?.Text}, DeserializedTemp={deserializedItem?.IsTemporary}");
        });

        // 4. 旧版纯字符串数组向下兼容解析
        RunCase("旧版纯字符串数组向下兼容解析", () =>
        {
            const string legacyItemJson = "\"legacy string item\"";
            var legacyItem = JsonSerializer.Deserialize<ShelfStore.PersistedItem>(legacyItemJson, jsonOptions);
            bool legacyOk = legacyItem is not null
                         && legacyItem.Text == "legacy string item"
                         && !legacyItem.IsTemporary
                         && Math.Abs((DateTime.UtcNow - legacyItem.At.ToUniversalTime()).TotalSeconds) < 10;
            Check("旧版纯字符串数组向下兼容解析", legacyOk,
                $"Text={legacyItem?.Text}, IsTemporary={legacyItem?.IsTemporary}, At={legacyItem?.At}");
        });

        // 5. ShelfStore.Load() 读取旧版 shelf.json
        RunCase("ShelfStore.Load() 读取旧版 shelf.json", () =>
        {
            var testDir5 = CreateTempDir("5");
            try
            {
                var legacyStoreJson = """
                {
                  "Clipboard": ["old clip text 1", "old clip text 2"],
                  "ClipboardFiles": [],
                  "Files": []
                }
                """;
                File.WriteAllText(Path.Combine(testDir5, "shelf.json"), legacyStoreJson);

                using var store5 = new ShelfStore(testDir5);
                store5.Load();

                bool loadLegacyOk = store5.Clipboard.Count == 2
                                 && store5.Clipboard[0].Text == "old clip text 1"
                                 && store5.Clipboard[1].Text == "old clip text 2";
                Check("ShelfStore.Load() 读取旧版 shelf.json", loadLegacyOk,
                    $"Count={store5.Clipboard.Count}, Item0={store5.Clipboard.FirstOrDefault()?.Text}");
            }
            finally
            {
                CleanupTempDir(testDir5);
            }
        });

        // 6. EvictExpired() 文本条目淘汰与 Changed 事件触发
        RunCase("EvictExpired() 文本条目淘汰与 Changed 事件触发", () =>
        {
            var testDir6 = CreateTempDir("6");
            try
            {
                using var store6 = new ShelfStore(testDir6);
                store6.AddText("active clip");
                store6.Clipboard.Add(new ShelfEntry
                {
                    Kind = ShelfKind.Text,
                    Text = "expired clip",
                    At = DateTime.Now - TimeSpan.FromHours(6),
                });

                bool changedFired = false;
                store6.Changed += () => changedFired = true;

                int evicted = store6.EvictExpired();
                bool evictOk = evicted == 1
                            && store6.Clipboard.Count == 1
                            && store6.Clipboard[0].Text == "active clip"
                            && changedFired;
                Check("EvictExpired() 文本条目淘汰与 Changed 事件触发", evictOk,
                    $"Evicted={evicted}, Remaining={store6.Clipboard.Count}, ChangedFired={changedFired}");
            }
            finally
            {
                CleanupTempDir(testDir6);
            }
        });

        // 7. IsTemporary = true 的临时物理文件超期删除
        RunCase("IsTemporary = true 的临时物理文件超期删除", () =>
        {
            var testDir7 = CreateTempDir("7");
            try
            {
                using var store7 = new ShelfStore(testDir7);
                // v1.0.1：物理删除只允许发生在应用自己的 Temp/Staging 目录内
                Directory.CreateDirectory(Path.Combine(testDir7, "Temp"));
                var tempFile = Path.Combine(testDir7, "Temp", "temp_upload.tmp");
                File.WriteAllText(tempFile, "temporary staged data");

                store7.Files.Add(new ShelfEntry
                {
                    Kind = ShelfKind.File,
                    Text = tempFile,
                    At = DateTime.Now - TimeSpan.FromHours(6),
                    IsTemporary = true,
                });

                store7.EvictExpired();

                bool tempDeleted = !File.Exists(tempFile) && store7.Files.Count == 0;
                Check("IsTemporary = true 的临时物理文件超期删除", tempDeleted,
                    $"FileExists={File.Exists(tempFile)}, FilesCount={store7.Files.Count}");
            }
            finally
            {
                CleanupTempDir(testDir7);
            }
        });

        // 8. 非临时用户文档超期仅淘汰列表，保留磁盘物理文件
        RunCase("非临时用户文档超期仅淘汰列表，保留磁盘物理文件", () =>
        {
            var testDir8 = CreateTempDir("8");
            var userDocDir = Path.Combine(AppContext.BaseDirectory, "user_docs_test_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(userDocDir);
                using var store8 = new ShelfStore(testDir8);
                var userDoc = Path.Combine(userDocDir, "important_user_doc.txt");
                File.WriteAllText(userDoc, "irreplaceable user content");

                store8.Files.Add(new ShelfEntry
                {
                    Kind = ShelfKind.File,
                    Text = userDoc,
                    At = DateTime.Now - TimeSpan.FromHours(6),
                    IsTemporary = false,
                });

                store8.EvictExpired();

                bool userPreserved = File.Exists(userDoc) && store8.Files.Count == 0;
                Check("非临时用户文档超期仅淘汰列表，保留磁盘物理文件", userPreserved,
                    $"FileExists={File.Exists(userDoc)}, FilesCount={store8.Files.Count}");
            }
            finally
            {
                CleanupTempDir(testDir8);
                CleanupTempDir(userDocDir);
            }
        });

        // 9. 暂存目录 (Staging) 内文件即便未标 IsTemporary 也自动物理清理
        RunCase("暂存目录 (Staging) 内文件即便未标 IsTemporary 也自动物理清理", () =>
        {
            var testDir9 = CreateTempDir("9");
            try
            {
                using var store9 = new ShelfStore(testDir9);
                var stagingDir = Path.Combine(testDir9, "Staging");
                Directory.CreateDirectory(stagingDir);
                var stagedFile = Path.Combine(stagingDir, "cached_capture.png");
                File.WriteAllText(stagedFile, "image binary");

                store9.Files.Add(new ShelfEntry
                {
                    Kind = ShelfKind.File,
                    Text = stagedFile,
                    At = DateTime.Now - TimeSpan.FromHours(6),
                    IsTemporary = false,
                });

                store9.EvictExpired();

                bool stagedDeleted = !File.Exists(stagedFile) && store9.Files.Count == 0;
                Check("暂存目录 (Staging) 内文件即便未标 IsTemporary 也自动物理清理", stagedDeleted,
                    $"FileExists={File.Exists(stagedFile)}, FilesCount={store9.Files.Count}");
            }
            finally
            {
                CleanupTempDir(testDir9);
            }
        });

        // 10. AddText() 写入新内容时主动触发超期淘汰
        RunCase("AddText() 写入新内容时主动触发超期淘汰", () =>
        {
            var testDir10 = CreateTempDir("10");
            try
            {
                using var store10 = new ShelfStore(testDir10);
                store10.Clipboard.Add(new ShelfEntry
                {
                    Kind = ShelfKind.Text,
                    Text = "old expired before add",
                    At = DateTime.Now - TimeSpan.FromHours(6),
                });

                store10.AddText("fresh newly copied text");

                bool addEvictOk = store10.Clipboard.Count == 1 && store10.Clipboard[0].Text == "fresh newly copied text";
                Check("AddText() 写入新内容时主动触发超期淘汰", addEvictOk,
                    $"Count={store10.Clipboard.Count}, First={store10.Clipboard.FirstOrDefault()?.Text}");
            }
            finally
            {
                CleanupTempDir(testDir10);
            }
        });

        // 11. 手动 Remove(entry) 同步清理临时物理文件
        RunCase("手动 Remove(entry) 同步清理临时物理文件", () =>
        {
            var testDir11 = CreateTempDir("11");
            try
            {
                using var store11 = new ShelfStore(testDir11);
                Directory.CreateDirectory(Path.Combine(testDir11, "Temp"));
                var tempFile = Path.Combine(testDir11, "Temp", "manual_drop.tmp");
                File.WriteAllText(tempFile, "manual drag-drop scratch");

                var entry = new ShelfEntry
                {
                    Kind = ShelfKind.File,
                    Text = tempFile,
                    At = DateTime.Now,
                    IsTemporary = true,
                };
                store11.Files.Add(entry);

                store11.Remove(entry);

                bool manualDeleted = !File.Exists(tempFile) && store11.Files.Count == 0;
                Check("手动 Remove(entry) 同步清理临时物理文件", manualDeleted,
                    $"FileExists={File.Exists(tempFile)}, FilesCount={store11.Files.Count}");
            }
            finally
            {
                CleanupTempDir(testDir11);
            }
        });

        // 12. Load() 主动清理超期条目并重写磁盘 shelf.json
        RunCase("Load() 主动清理超期条目并重写磁盘 shelf.json", () =>
        {
            var testDir12 = CreateTempDir("12");
            try
            {
                var shelfPath12 = Path.Combine(testDir12, "shelf.json");
                var diskJson = $$"""
                {
                  "Clipboard": [
                    { "Text": "still active item", "At": "{{DateTime.Now:o}}", "IsTemporary": false },
                    { "Text": "stale expired item", "At": "{{(DateTime.Now - TimeSpan.FromHours(7)):o}}", "IsTemporary": false }
                  ],
                  "ClipboardFiles": [],
                  "Files": []
                }
                """;
                File.WriteAllText(shelfPath12, diskJson);

                using var store12 = new ShelfStore(testDir12);
                store12.Load();

                var rewrittenJson = File.ReadAllText(shelfPath12);

                bool loadEvictOk = store12.Clipboard.Count == 1
                                && store12.Clipboard[0].Text == "still active item"
                                // v1.0.1：剪贴板文本以 DPAPI 密文落盘，明文不应出现在文件中
                                && rewrittenJson.Contains("dpapi:v1:")
                                && !rewrittenJson.Contains("still active item")
                                && !rewrittenJson.Contains("stale expired item");
                Check("Load() 主动清理超期条目并重写磁盘 shelf.json", loadEvictOk,
                    $"Count={store12.Clipboard.Count}, Encrypted={rewrittenJson.Contains("dpapi:v1:")}, HasPlainActive={rewrittenJson.Contains("still active item")}, HasStale={rewrittenJson.Contains("stale expired item")}");
            }
            finally
            {
                CleanupTempDir(testDir12);
            }
        });

        // 13. 注入确定性时钟验证 5h 精确边界（4h59m59s 保留 vs 5h00m00s 淘汰）
        RunCase("确定性时钟 5h 精确边界（4h59m59s 保留 vs 5h00m00s 淘汰）", () =>
        {
            var testDir13 = CreateTempDir("13");
            try
            {
                var now = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Local);
                using var store13 = new ShelfStore(testDir13, () => now);
                store13.AddText("boundary clip");

                now = now.AddHours(4).AddMinutes(59).AddSeconds(59);
                var evictedJustBefore = store13.EvictExpired();
                var keptAt45959 = store13.Clipboard.Count == 1 && evictedJustBefore == 0;

                now = now.AddSeconds(1); // 恰好 5h 00m 00s
                var evictedAtExact5h = store13.EvictExpired();
                var removedAt50000 = store13.Clipboard.Count == 0 && evictedAtExact5h == 1;

                Check("确定性时钟 5h 精确边界（4h59m59s 保留 vs 5h00m00s 淘汰）",
                    keptAt45959 && removedAt50000,
                    $"Kept45959={keptAt45959} (evicted={evictedJustBefore}), Removed50000={removedAt50000} (evicted={evictedAtExact5h})");
            }
            finally
            {
                CleanupTempDir(testDir13);
            }
        });

        // 14. 图片复制自复制与指纹去重：CF_DIB 格式/DPI/Alpha 变化 + 双次 WM_CLIPBOARDUPDATE 回声零重复行
        RunCase("图片复制自复制双回声与跨格式指纹去重", () =>
        {
            var testDir14 = CreateTempDir("14");
            try
            {
                var now = new DateTime(2026, 12, 2, 11, 0, 0, DateTimeKind.Local);
                using var store14 = new ShelfStore(testDir14, () => now);

                // 原图 A（Pbgra32，96 DPI），后入一张图 B（处于索引 0，原图 A 处于索引 1）
                var imgAOriginal = CreateSolidBitmap(16, 16, 20, 120, 220, 255, PixelFormats.Pbgra32, 96);
                var imgB = CreateSolidBitmap(16, 16, 200, 40, 60, 255, PixelFormats.Pbgra32, 96);

                store14.AddImage(imgAOriginal);
                store14.AddImage(imgB);
                var entryA = store14.Clipboard[1];

                // 点击复制历史里的图片 A：模拟 Windows 剪贴板往返为 Bgr32 / 144 DPI 且触发两次 WM_CLIPBOARDUPDATE
                store14.MarkSelfCopy(entryA);
                var imgAEcho1 = CreateSolidBitmap(16, 16, 20, 120, 220, 0, PixelFormats.Bgr32, 144);
                var imgAEcho2 = CreateSolidBitmap(16, 16, 20, 120, 220, 255, PixelFormats.Bgra32, 120);

                var echo1Added = store14.TryAddImage(imgAEcho1);
                var echo2Added = store14.TryAddImage(imgAEcho2);

                bool noDupAfterEcho = !echo1Added
                                   && !echo2Added
                                   && store14.Clipboard.Count == 2
                                   && ReferenceEquals(store14.Clipboard[1], entryA);

                // 冷却窗内用户紧接着截了一张完全不同的图 C：必须正常放行入库
                var imgC = CreateSolidBitmap(16, 16, 10, 200, 90, 255, PixelFormats.Pbgra32, 96);
                var cAdded = store14.TryAddImage(imgC);
                bool differentCaptureAccepted = cAdded && store14.Clipboard.Count == 3;

                // 冷却窗外外部再次复制同图 A：置顶刷新而不新增重复行
                now = now.AddSeconds(5);
                var imgAExternal = CreateSolidBitmap(16, 16, 20, 120, 220, 255, PixelFormats.Bgra32, 96);
                var extAdded = store14.TryAddImage(imgAExternal);
                bool promotedWithoutDup = extAdded
                                       && store14.Clipboard.Count == 3
                                       && store14.Clipboard[0].ImageFingerprint == entryA.ImageFingerprint;

                Check("图片复制自复制双回声与跨格式指纹去重",
                    noDupAfterEcho && differentCaptureAccepted && promotedWithoutDup,
                    $"NoDupEcho={noDupAfterEcho}, DiffAccepted={differentCaptureAccepted}, Promoted={promotedWithoutDup}, Count={store14.Clipboard.Count}");
            }
            finally
            {
                CleanupTempDir(testDir14);
            }
        });

        // 15. 剪贴板图片/文本/文件拖出支撑（PrepareImageForDrag 复用 + 淘汰/移除/Dispose 物理清理）
        RunCase("PrepareImageForDrag PNG 复用与移除/5h淘汰/Dispose 物理清理", () =>
        {
            var testDir15 = CreateTempDir("15");
            try
            {
                var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Local);
                using var store15 = new ShelfStore(testDir15, () => now);

                store15.AddText("drag text payload");
                var textEntry = store15.Clipboard[0];
                var dragText = store15.GetDragText(textEntry);

                var bmp = CreateSolidBitmap(24, 18, 30, 140, 240, 255, PixelFormats.Pbgra32, 96);
                store15.AddImage(bmp);
                var imgEntry = store15.Clipboard[0];

                var pngPath1 = store15.PrepareImageForDrag(imgEntry);
                var pngPath2 = store15.PrepareImageForDrag(imgEntry);
                var dragFiles = store15.GetDragFiles(imgEntry);

                bool validPng = !string.IsNullOrEmpty(pngPath1)
                             && pngPath1 == pngPath2
                             && File.Exists(pngPath1)
                             && pngPath1.StartsWith(store15.TempDir, StringComparison.OrdinalIgnoreCase)
                             && dragFiles is { Length: 1 }
                             && dragFiles[0] == pngPath1;

                if (validPng && pngPath1 is not null)
                {
                    using var fs = File.OpenRead(pngPath1);
                    var decoder = new PngBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    validPng = decoder.Frames.Count == 1
                            && decoder.Frames[0].PixelWidth == 24
                            && decoder.Frames[0].PixelHeight == 18;
                }

                // 5h 淘汰物理删除
                now = now.AddHours(5);
                var evicted = store15.EvictExpired();
                bool deletedOnTtl = evicted == 2 && pngPath1 is not null && !File.Exists(pngPath1);

                // 手动 Remove 物理删除
                var bmp2 = CreateSolidBitmap(12, 12, 90, 90, 90, 255, PixelFormats.Bgra32, 96);
                store15.AddImage(bmp2);
                var imgEntry2 = store15.Clipboard[0];
                var pngPathRemove = store15.PrepareImageForDrag(imgEntry2);
                store15.Remove(imgEntry2);
                bool deletedOnRemove = pngPathRemove is not null && !File.Exists(pngPathRemove);

                // Dispose 清理当前会话残余拖拽 PNG 与超期孤儿 clip-*.png
                var bmp3 = CreateSolidBitmap(10, 10, 50, 60, 70, 255, PixelFormats.Bgra32, 96);
                store15.AddImage(bmp3);
                var pngPathDispose = store15.PrepareImageForDrag(store15.Clipboard[0]);
                var orphanStalePng = Path.Combine(store15.TempDir, "clip-staleorphan.png");
                File.WriteAllBytes(orphanStalePng, [1, 2, 3, 4]);
                File.SetLastWriteTimeUtc(orphanStalePng, now.ToUniversalTime().AddHours(-6));
                store15.Dispose();

                bool deletedOnDispose = pngPathDispose is not null
                                     && !File.Exists(pngPathDispose)
                                     && !File.Exists(orphanStalePng);

                Check("PrepareImageForDrag PNG 复用与移除/5h淘汰/Dispose 物理清理",
                    dragText == "drag text payload" && validPng && deletedOnTtl && deletedOnRemove && deletedOnDispose,
                    $"DragText={dragText}, ValidPng={validPng}, DeletedTtl={deletedOnTtl}, DeletedRemove={deletedOnRemove}, DeletedDispose={deletedOnDispose}");
            }
            finally
            {
                CleanupTempDir(testDir15);
            }
        });

        // 16. 损坏 shelf.json 在 Load() 时自动备份为 .corrupt 并平滑回落
        RunCase("损坏 shelf.json 在 Load() 时创建 .corrupt 备份并回落", () =>
        {
            var testDir16 = CreateTempDir("16");
            try
            {
                var shelfPath = Path.Combine(testDir16, "shelf.json");
                File.WriteAllText(shelfPath, "{ broken json ::: not valid");

                using var store16 = new ShelfStore(testDir16);
                store16.Load();

                var corruptBackup = Path.Combine(testDir16, "shelf.json.corrupt");
                bool ok = File.Exists(corruptBackup)
                       && store16.Clipboard.Count == 0
                       && store16.Files.Count == 0;
                Check("损坏 shelf.json 在 Load() 时创建 .corrupt 备份并回落", ok,
                    $"BackupExists={File.Exists(corruptBackup)}, ClipCount={store16.Clipboard.Count}, FilesCount={store16.Files.Count}");
            }
            finally
            {
                CleanupTempDir(testDir16);
            }
        });

        // 17. Load() 对 ClipboardFiles（失踪剪枝、UNC 保留）与 Files（失踪保留并提示 missing）的设计语义验证
        RunCase("Load() 对 ClipboardFiles 与 Files 的存在性检查语义", () =>
        {
            var testDir17 = CreateTempDir("17");
            try
            {
                var existingClipFile = Path.Combine(testDir17, "clip-exists.txt");
                File.WriteAllText(existingClipFile, "ok");
                var missingClipFile = Path.Combine(testDir17, "clip-gone.txt");
                const string uncClipFile = @"\\server\share\remote.txt";
                var missingDropFile = Path.Combine(testDir17, "drop-gone.txt");

                var nowStr = DateTime.Now.ToString("o");
                var json = JsonSerializer.Serialize(new
                {
                    Clipboard = Array.Empty<object>(),
                    ClipboardFiles = new[]
                    {
                        new { Text = existingClipFile, At = nowStr, IsTemporary = false },
                        new { Text = missingClipFile, At = nowStr, IsTemporary = false },
                        new { Text = uncClipFile, At = nowStr, IsTemporary = false },
                    },
                    Files = new[]
                    {
                        new { Text = missingDropFile, At = nowStr, IsTemporary = false },
                    }
                });
                File.WriteAllText(Path.Combine(testDir17, "shelf.json"), json);

                using var store17 = new ShelfStore(testDir17);
                store17.Load();

                bool clipFilesOk = store17.Clipboard.Count == 2
                                && store17.Clipboard.Any(e => e.Text == existingClipFile)
                                && store17.Clipboard.Any(e => e.Text == uncClipFile)
                                && !store17.Clipboard.Any(e => e.Text == missingClipFile);
                bool dropFilesOk = store17.Files.Count == 1
                                && store17.Files[0].Text == missingDropFile
                                && store17.Files[0].Detail == Loc.Island.ShelfFileMissing;

                Check("Load() 对 ClipboardFiles 与 Files 的存在性检查语义",
                    clipFilesOk && dropFilesOk,
                    $"ClipFilesOk={clipFilesOk} (count={store17.Clipboard.Count}), DropFilesOk={dropFilesOk} (detail={store17.Files.FirstOrDefault()?.Detail})");
            }
            finally
            {
                CleanupTempDir(testDir17);
            }
        });

        // 18. MarkSelfCopy / ConsumeSelfCopy 多线程压力测试（零撕裂、零异常）
        RunCase("MarkSelfCopy / ConsumeSelfCopy 多线程压力测试", () =>
        {
            var testDir18 = CreateTempDir("18");
            try
            {
                var baseNow = new DateTime(2026, 12, 2, 13, 0, 0, DateTimeKind.Local);
                using var store18 = new ShelfStore(testDir18, () => baseNow);

                var bmpA = CreateSolidBitmap(8, 8, 10, 20, 30, 255, PixelFormats.Pbgra32, 96);
                var fpA = ShelfStore.ComputeImageFingerprint(bmpA)!;
                var textEntry = new ShelfEntry { Kind = ShelfKind.Text, Text = "SAFE_TEXT" };
                var imgEntry = new ShelfEntry { Kind = ShelfKind.Image, Image = bmpA, ImageFingerprint = fpA };
                var fileEntry = new ShelfEntry { Kind = ShelfKind.File, Text = @"C:\safe\file.bin" };

                var tornOrError = 0;

                var writer = Task.Run(() =>
                {
                    for (var i = 0; i < 1500; i++)
                    {
                        switch (i % 3)
                        {
                            case 0: store18.MarkSelfCopy(textEntry); break;
                            case 1: store18.MarkSelfCopy(imgEntry); break;
                            default: store18.MarkSelfCopy(fileEntry); break;
                        }
                    }
                });

                var readers = Enumerable.Range(0, 3).Select(r => Task.Run(() =>
                {
                    for (var i = 0; i < 1500; i++)
                    {
                        // 这些“错误值”在原子读写下绝不能被误判为自复制命中
                        if (store18.ConsumeSelfCopy("WRONG_TEXT", image: false))
                            System.Threading.Interlocked.Increment(ref tornOrError);
                        if (store18.ConsumeSelfCopy(null, image: true, imageFingerprint: "WRONG_FINGERPRINT"))
                            System.Threading.Interlocked.Increment(ref tornOrError);
                        if (store18.ConsumeSelfCopy(null, image: false, files: [@"C:\wrong\file.bin"]))
                            System.Threading.Interlocked.Increment(ref tornOrError);
                    }
                })).ToArray();

                Task.WaitAll([writer, .. readers]);

                Check("MarkSelfCopy / ConsumeSelfCopy 多线程压力测试",
                    tornOrError == 0,
                    $"TornOrError={tornOrError}");
            }
            finally
            {
                CleanupTempDir(testDir18);
            }
        });

        // 19. 剪贴板按类型分别限额：图片不挤掉文字，文字也不让图片无限堆积
        RunCase("剪贴板按类型分别限额（文字 30 / 图片 10）", () =>
        {
            var testDir19 = CreateTempDir("19");
            try
            {
                using var store19 = new ShelfStore(testDir19);
                for (var i = 0; i < 25; i++) store19.AddText($"text {i}");
                for (var i = 0; i < 12; i++)
                {
                    store19.AddImage(CreateSolidBitmap(4, 4, (byte)(i * 10), (byte)(255 - i), 7, 255, PixelFormats.Pbgra32, 96));
                }
                var textsAfterImages = store19.Clipboard.Count(e => e.Kind == ShelfKind.Text);
                var imagesAfterImages = store19.Clipboard.Count(e => e.Kind == ShelfKind.Image);
                for (var i = 25; i < 40; i++) store19.AddText($"text {i}");
                var texts = store19.Clipboard.Count(e => e.Kind == ShelfKind.Text);
                var images = store19.Clipboard.Count(e => e.Kind == ShelfKind.Image);
                var newestKept = store19.Clipboard.Any(e => e.Text == "text 39") && !store19.Clipboard.Any(e => e.Text == "text 9");

                Check("剪贴板按类型分别限额（文字 30 / 图片 10）",
                    textsAfterImages == 25 && imagesAfterImages == 10 && texts == 30 && images == 10 && newestKept,
                    $"TextsAfterImages={textsAfterImages}, ImagesAfterImages={imagesAfterImages}, Texts={texts}, Images={images}, NewestKept={newestKept}");
            }
            finally
            {
                CleanupTempDir(testDir19);
            }
        });

        // 20. 文字 / 文件交错的剪贴板历史重启后顺序不变，时间戳以 UTC 落盘
        RunCase("剪贴板历史重启后顺序稳定 + UTC 落盘", () =>
        {
            var testDir20 = CreateTempDir("20");
            try
            {
                var fileA = Path.Combine(testDir20, "a.txt");
                File.WriteAllText(fileA, "a");
                var now = DateTime.UtcNow;
                using (var store = new ShelfStore(testDir20, () => now))
                {
                    store.AddText("first");
                    now = now.AddSeconds(1);
                    store.AddClipboardFiles([fileA]);
                    now = now.AddSeconds(1);
                    store.AddText("third");
                    store.Save();
                }

                var json = File.ReadAllText(Path.Combine(testDir20, "shelf.json"));
                using var reloaded = new ShelfStore(testDir20);
                reloaded.Load();
                var order = string.Join("|", reloaded.Clipboard.Select(e => e.Kind == ShelfKind.File ? "FILE" : e.Text));
                var allUtc = reloaded.Clipboard.All(e => e.At.Kind == DateTimeKind.Utc);

                Check("剪贴板历史重启后顺序稳定 + UTC 落盘",
                    order == "third|FILE|first" && allUtc && json.Contains("Z\""),
                    $"Order={order}, AllUtc={allUtc}");
            }
            finally
            {
                CleanupTempDir(testDir20);
            }
        });

        // 21. 剪贴板图片内存 PNG 无损压缩 + 独立缩略图 + 按需回放与拖拽导出
        RunCase("剪贴板图片内存 PNG 无损压缩与按需解码", () =>
        {
            var testDir21 = CreateTempDir("21");
            try
            {
                using var store21 = new ShelfStore(testDir21);
                var raw512 = CreateSolidBitmap(512, 512, 32, 128, 224, 255, PixelFormats.Pbgra32, 96);
                var expectedFp = ShelfStore.ComputeImageFingerprint(raw512);

                var added = store21.TryAddImage(raw512, out var returnedThumb);
                var entry = store21.Clipboard.Single();
                var pngSize = entry.ImagePngBytes?.Length ?? 0;
                var rawBytes = 512 * 512 * 4;
                var titleOk = entry.Title == "512 × 512";
                var thumbOk = entry.Thumbnail is not null
                    && ReferenceEquals(entry.Thumbnail, returnedThumb)
                    && entry.Thumbnail.IsFrozen
                    && entry.Thumbnail.PixelWidth <= 96
                    && entry.Thumbnail.PixelHeight <= 96;
                var decoded = entry.Image;
                var decodedFp = ShelfStore.ComputeImageFingerprint(decoded);
                var dragPath = store21.PrepareImageForDrag(entry);
                var dragOk = !string.IsNullOrEmpty(dragPath)
                    && File.Exists(dragPath)
                    && new FileInfo(dragPath).Length == pngSize;

                Check("剪贴板图片内存 PNG 无损压缩与按需解码",
                    added
                    && entry.HasImage
                    && pngSize > 0
                    && pngSize < rawBytes / 8
                    && titleOk
                    && thumbOk
                    && decoded is not null
                    && string.Equals(decodedFp, expectedFp, StringComparison.Ordinal)
                    && dragOk,
                    $"Added={added}, PngSize={pngSize}, Raw={rawBytes}, Title={entry.Title}, Thumb={(entry.Thumbnail is null ? "null" : $"{entry.Thumbnail.PixelWidth}x{entry.Thumbnail.PixelHeight}")}, FpMatch={decodedFp == expectedFp}, DragOk={dragOk}");
            }
            finally
            {
                CleanupTempDir(testDir21);
            }
        });

        // 22. F02：shelf.json 被锁时 TryClear* 诚实返回 false，解锁重试后彻底清空且不被防抖写盘覆盖
        RunCase("TryClear* 遇文件锁诚实失败且解锁重试后彻底清空（F02）", () =>
        {
            var testDir22 = CreateTempDir("22");
            var userDir22 = CreateTempDir("22_user");
            try
            {
                var userFile = Path.Combine(userDir22, "user-keep.txt");
                File.WriteAllText(userFile, "do not delete user file");

                using var store22 = new ShelfStore(testDir22);
                store22.AddText("ISOLATED_SYNTHETIC_HISTORY");
                store22.AddFiles([userFile]);
                store22.Flush();

                var diskBefore = File.ReadAllBytes(store22.DataPath);
                bool clipLockedOk;
                bool filesLockedOk;
                bool allLockedOk;
                bool diskUnchangedWhileLocked;
                int clipWhileLocked;
                int filesWhileLocked;

                using (var locked = new FileStream(store22.DataPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    clipLockedOk = store22.TryClearClipboard();
                    filesLockedOk = store22.TryClearFiles();
                    allLockedOk = store22.TryClearAll();
                    diskUnchangedWhileLocked = diskBefore.SequenceEqual(File.ReadAllBytes(store22.DataPath));
                    clipWhileLocked = store22.ClipboardCount;
                    filesWhileLocked = store22.FilesCount;
                }

                var clipRetryOk = store22.TryClearClipboard();
                var clipAfterClipClear = store22.ClipboardCount;
                var filesAfterClipClear = store22.FilesCount;
                var filesRetryOk = store22.TryClearFiles();

                using var reopened22 = new ShelfStore(testDir22);
                reopened22.Load();

                // 验证防抖待写任务在 TryClearAll() 后不会在 300ms 到期时回写旧历史
                store22.AddText("queued_before_clear");
                store22.AddFiles([userFile]);
                var clearAllOk = store22.TryClearAll();
                System.Threading.Thread.Sleep(450);

                using var reopenedAfterDebounce = new ShelfStore(testDir22);
                reopenedAfterDebounce.Load();

                var ok = !clipLockedOk
                    && !filesLockedOk
                    && !allLockedOk
                    && diskUnchangedWhileLocked
                    && clipWhileLocked == 1
                    && filesWhileLocked == 1
                    && clipRetryOk
                    && clipAfterClipClear == 0
                    && filesAfterClipClear == 1
                    && filesRetryOk
                    && store22.ClipboardCount == 0
                    && store22.FilesCount == 0
                    && reopened22.ClipboardCount == 0
                    && reopened22.FilesCount == 0
                    && clearAllOk
                    && reopenedAfterDebounce.ClipboardCount == 0
                    && reopenedAfterDebounce.FilesCount == 0
                    && File.Exists(userFile);

                Check("TryClear* 遇文件锁诚实失败且解锁重试后彻底清空（F02）", ok,
                    $"Locked=({clipLockedOk},{filesLockedOk},{allLockedOk}), DiskUnchanged={diskUnchangedWhileLocked}, Retry=({clipRetryOk},{filesRetryOk}), Reopened=({reopened22.ClipboardCount},{reopened22.FilesCount}), DebounceReopened=({reopenedAfterDebounce.ClipboardCount},{reopenedAfterDebounce.FilesCount}), UserFileIntact={File.Exists(userFile)}");
            }
            finally
            {
                CleanupTempDir(testDir22);
                CleanupTempDir(userDir22);
            }
        });

        // 23. F11：Load() 强制执行容量上限、重复 Load() 幂等且临时读锁不清空实时集合
        RunCase("Load() 强制容量上限与幂等性及临时读锁保护（F11）", () =>
        {
            var testDir23 = CreateTempDir("23");
            try
            {
                var nowUtc = DateTime.UtcNow;
                using var store23 = new ShelfStore(testDir23);
                var payload = new
                {
                    Clipboard = Enumerable.Range(0, 45).Select(i => new
                    {
                        Text = $"clip-{i}",
                        At = nowUtc,
                        IsTemporary = false,
                        Order = i,
                    }).ToArray(),
                    ClipboardFiles = Array.Empty<object>(),
                    Files = Enumerable.Range(0, 150).Select(i => new
                    {
                        Text = Path.Combine(testDir23, $"missing-{i}.dat"),
                        At = nowUtc,
                        IsTemporary = false,
                        Order = i,
                    }).ToArray(),
                };
                File.WriteAllText(store23.DataPath, JsonSerializer.Serialize(payload));

                store23.Load();
                var filesAfterFirst = store23.FilesCount;
                var clipAfterFirst = store23.ClipboardCount;
                var firstFile = store23.Files.FirstOrDefault()?.Text;
                var lastFile = store23.Files.LastOrDefault()?.Text;
                var firstClip = store23.Clipboard.FirstOrDefault()?.Text;
                var lastClip = store23.Clipboard.LastOrDefault()?.Text;

                // 第二次 Load() 必须幂等，不重复追加条目
                store23.Load();
                var filesAfterSecond = store23.FilesCount;
                var clipAfterSecond = store23.ClipboardCount;

                // 临时独占读锁不得清空已有内存或生成 .corrupt 备份
                using (var locked = new FileStream(store23.DataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    store23.Load();
                }
                var filesAfterLockedLoad = store23.FilesCount;
                var clipAfterLockedLoad = store23.ClipboardCount;
                var corruptExists = File.Exists(store23.DataPath + ".corrupt");

                using var reopened23 = new ShelfStore(testDir23);
                reopened23.Load();

                var ok = filesAfterFirst == ShelfStore.MaxFiles
                    && clipAfterFirst == ShelfStore.MaxClipboardText
                    && filesAfterSecond == ShelfStore.MaxFiles
                    && clipAfterSecond == ShelfStore.MaxClipboardText
                    && filesAfterLockedLoad == ShelfStore.MaxFiles
                    && clipAfterLockedLoad == ShelfStore.MaxClipboardText
                    && !corruptExists
                    && reopened23.FilesCount == ShelfStore.MaxFiles
                    && reopened23.ClipboardCount == ShelfStore.MaxClipboardText
                    && string.Equals(firstFile, Path.Combine(testDir23, "missing-0.dat"), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(lastFile, Path.Combine(testDir23, "missing-99.dat"), StringComparison.OrdinalIgnoreCase)
                    && firstClip == "clip-0"
                    && lastClip == "clip-29";

                Check("Load() 强制容量上限与幂等性及临时读锁保护（F11）", ok,
                    $"First=({clipAfterFirst},{filesAfterFirst}), Second=({clipAfterSecond},{filesAfterSecond}), Locked=({clipAfterLockedLoad},{filesAfterLockedLoad}), Corrupt={corruptExists}, Reopened=({reopened23.ClipboardCount},{reopened23.FilesCount})");
            }
            finally
            {
                CleanupTempDir(testDir23);
            }
        });

        // 24. F12：GetStorageSizeBytes() 跳过 Temp\child-link 子目录联接点，不统计外部哨兵字节
        RunCase("GetStorageSizeBytes() 跳过子目录联接点（F12）", () =>
        {
            var testDir24 = CreateTempDir("24");
            var externalDir24 = CreateTempDir("24_outside");
            var linkPath = "";
            var sentinelPath = Path.Combine(externalDir24, "sentinel.bin");
            try
            {
                File.WriteAllBytes(sentinelPath, new byte[12345]);

                using var store24 = new ShelfStore(testDir24);
                Directory.CreateDirectory(store24.TempDir);

                linkPath = Path.Combine(store24.TempDir, "child-link");
                using (var cmd = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "cmd.exe",
                    $"/c mklink /J \"{linkPath}\" \"{externalDir24}\"")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                }))
                {
                    if (cmd is null) throw new InvalidOperationException("无法启动 cmd.exe 创建测试联接点");
                    cmd.WaitForExit();
                    if (cmd.ExitCode != 0)
                        throw new InvalidOperationException("创建联接点失败: " + cmd.StandardError.ReadToEnd());
                }

                var bytesOnlyJunction = store24.GetStorageSizeBytes();

                var localFile = Path.Combine(store24.TempDir, "local.bin");
                File.WriteAllBytes(localFile, new byte[100]);
                var bytesWithLocalFile = store24.GetStorageSizeBytes();

                var ok = bytesOnlyJunction == 0
                    && bytesWithLocalFile == 100
                    && File.Exists(sentinelPath);

                Check("GetStorageSizeBytes() 跳过子目录联接点（F12）", ok,
                    $"BytesOnlyJunction={bytesOnlyJunction}, BytesWithLocalFile={bytesWithLocalFile}, SentinelExists={File.Exists(sentinelPath)}");
            }
            finally
            {
                // 先安全移除联接点本身，再清理测试临时目录，确保外部目录哨兵绝不受连带删除
                try
                {
                    if (!string.IsNullOrEmpty(linkPath) && Directory.Exists(linkPath))
                        Directory.Delete(linkPath, recursive: false);
                }
                catch { }
                CleanupTempDir(testDir24);
                CleanupTempDir(externalDir24);
            }
        });

        RunCase("S03 图片历史保留透明度，自复制允许透明度变化", () =>
        {
            var dir = CreateTempDir("alpha");
            try
            {
                using var store = new ShelfStore(dir);
                var opaque = CreateSolidBitmap(1, 1, 0, 0, 0, 255, PixelFormats.Bgra32, 96);
                var padded = CreateSolidBitmap(1, 1, 0, 0, 0, 17, PixelFormats.Bgr32, 120);
                var transparent = CreateSolidBitmap(1, 1, 0, 0, 0, 0, PixelFormats.Bgra32, 96);
                var half = CreateSolidBitmap(1, 1, 0, 0, 0, 128, PixelFormats.Bgra32, 96);
                store.AddImage(opaque);
                store.AddImage(padded);
                store.AddImage(transparent);
                store.AddImage(half);

                var historyOk = store.ClipboardCount == 3
                    && store.Clipboard.All(e => e.ImagePngBytes is { Length: > 0 })
                    && store.Clipboard.Select(e => ShelfStore.ComputeImageFingerprint(e.Image))
                        .SequenceEqual(new[] { half, transparent, opaque }.Select(i => ShelfStore.ComputeImageFingerprint(i)));
                store.MarkSelfCopy(store.Clipboard[0]);
                var echoOk = !store.TryAddImage(padded) && !store.TryAddImage(opaque);
                Check("S03 历史保留透明和半透明 PNG，Bgr32 填充字节不影响回声过滤",
                    historyOk && echoOk, $"Count={store.ClipboardCount}, History={historyOk}, Echo={echoOk}");
            }
            finally { CleanupTempDir(dir); }
        });

        RunCase("S10 首次读取被锁，恢复后合并增量并保存", () =>
        {
            var dir = CreateTempDir("cold-lock");
            try
            {
                var folder = Directory.CreateDirectory(Path.Combine(dir, "folder")).FullName;
                using (var original = new ShelfStore(dir))
                {
                    original.AddText("original");
                    original.AddText("repeat");
                    original.AddFiles([folder]);
                    original.AddClipboardFiles([folder]);
                    original.Flush();
                }

                using var store = new ShelfStore(dir);
                var bytes = File.ReadAllBytes(store.DataPath);
                using (File.Open(store.DataPath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    store.Load();
                    store.AddText("repeat");
                    store.AddText("pending");
                    store.Flush();
                    Check("S10 首次锁读期间拒绝清空，保留内存增量",
                        !store.TryClearClipboard() && store.ClipboardCount == 2, "锁读期间误删增量");
                }
                // 允许重读但仍不允许替换，第二次 Flush 须重试原快照，不能重复加密。
                using (File.Open(store.DataPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    store.Flush();
                    Check("S10 首次落盘失败不改原文件，不误判损坏",
                        File.ReadAllBytes(store.DataPath).SequenceEqual(bytes) && store.GetCorruptBackupSizeBytes() == 0,
                        "读取失败破坏原文件");
                }
                store.Flush();
                using var reopened = new ShelfStore(dir);
                reopened.Load();
                Check("S10 解锁重启后合并两页历史、去重并保留顺序",
                    reopened.Clipboard.Select(e => e.Text).SequenceEqual(new[] { "pending", "repeat", folder, "original" })
                    && reopened.Files.Single().Text == folder,
                    $"Clip={reopened.ClipboardCount}, Files={reopened.FilesCount}");
            }
            finally { CleanupTempDir(dir); }
        });

        RunCase("S10 冷启动锁解除后直接清空单页", () =>
        {
            var dir = CreateTempDir("cold-clear");
            try
            {
                using var original = new ShelfStore(dir);
                original.AddText("old");
                original.AddFiles([dir]);
                original.Flush();
                using var store = new ShelfStore(dir);
                using (File.Open(original.DataPath, FileMode.Open, FileAccess.Read, FileShare.None))
                    store.Load();
                store.AddText("new");
                var cleared = store.TryClearClipboard();
                store.Flush();
                using var reopened = new ShelfStore(dir);
                reopened.Load();
                Check("S10 解锁后清空剪贴板不丢文件引用，不回写已清空的增量",
                    cleared && reopened.ClipboardCount == 0 && reopened.Files.Single().Text == dir,
                    $"Cleared={cleared}, Clip={reopened.ClipboardCount}, Files={reopened.FilesCount}");
            }
            finally { CleanupTempDir(dir); }
        });

        RunCase("S11 被占用的受管副本可跨重启重试，外部源文件保留", () =>
        {
            var dir = CreateTempDir("managed");
            var outside = CreateTempDir("source");
            try
            {
                using var store = new ShelfStore(dir);
                var held = Path.Combine(Directory.CreateDirectory(store.TempDir).FullName, "held.bin");
                var free = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "Staging")).FullName, "free.bin");
                var source = Path.Combine(outside, "source.bin");
                foreach (var path in new[] { held, free, source }) File.WriteAllText(path, "sentinel");
                store.AddFiles([held, free], isTemporary: false);
                store.AddFiles([source], isTemporary: true);
                store.AddText("keep");
                store.Flush();
                using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var failed = !store.TryClearFiles() && !store.TryClearFiles();
                    Check("S11 仅余被占用的副本，重复清空仍报告失败",
                        failed && store.LastClearFailureCount == 1 && store.Files.Single().Text == held
                            && !File.Exists(free) && File.Exists(held) && File.Exists(source),
                        $"Failed={failed}, Files={store.FilesCount}, Failures={store.LastClearFailureCount}");
                }
                using var retry = new ShelfStore(dir);
                retry.Load();
                Check("S11 解锁后重启重试，保留另一页及伪标临时的外部源文件",
                    retry.Files.Single().Text == held && retry.TryClearFiles() && retry.LastClearFailureCount == 0
                        && retry.FilesCount == 0 && !File.Exists(held) && retry.Clipboard.Single().Text == "keep"
                        && File.ReadAllText(source) == "sentinel",
                    $"Held={File.Exists(held)}, Source={File.Exists(source)}");
            }
            finally
            {
                CleanupTempDir(dir);
                CleanupTempDir(outside);
            }
        });

        RunCase("S11 图片拖出副本与跨页共享路径", () =>
        {
            var dir = CreateTempDir("drag-lock");
            try
            {
                using var store = new ShelfStore(dir);
                store.AddImage(CreateSolidBitmap(1, 1, 0, 0, 0, 128, PixelFormats.Bgra32, 96));
                var image = store.Clipboard.Single();
                var path = store.PrepareImageForDrag(image)!;
                store.AddFiles([path]);
                var shared = store.TryClearFiles() && File.Exists(path);
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Check("S11 清空共享引用不删除另一页副本，图片被锁时保留路径",
                        shared && !store.TryClearAll() && store.LastClearFailureCount == 1
                            && store.Clipboard.Single().DragTempPath == path, $"Shared={shared}");
                }
                Check("S11 重试删除拖出图片", store.TryClearClipboard() && !File.Exists(path), "副本仍在");
            }
            finally { CleanupTempDir(dir); }
        });

        RunCase("S12 损坏备份占用、分类清空和重试", () =>
        {
            var dir = CreateTempDir("corrupt-backups");
            try
            {
                using var store = new ShelfStore(dir);
                File.WriteAllText(store.DataPath, "{");
                store.Load();
                var first = store.DataPath + ".corrupt";
                var second = store.DataPath + ".20261212010203123.corrupt";
                var third = store.DataPath + ".20261212010203123." + Guid.NewGuid().ToString("N") + ".corrupt";
                var unrelated = store.DataPath + ".unrelated.corrupt";
                File.WriteAllBytes(second, new byte[30]);
                File.WriteAllBytes(third, new byte[40]);
                File.WriteAllBytes(unrelated, new byte[50]);
                Check("S12 按准确名称统计多份损坏备份",
                    store.GetCorruptBackupSizeBytes() == 71 && store.GetStorageSizeBytes() == 72,
                    $"Backups={store.GetCorruptBackupSizeBytes()}, Total={store.GetStorageSizeBytes()}");
                store.AddText("clear-first");
                store.AddFiles([dir]);
                var kept = store.TryClearClipboard() && store.GetCorruptBackupSizeBytes() == 71;
                using (File.Open(second, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Check("S12 保留另一页时不删备份，两页清空后报告锁定备份",
                        kept && !store.TryClearFiles() && store.LastClearFailureCount == 1
                            && !File.Exists(first) && !File.Exists(third) && File.Exists(second),
                        $"Kept={kept}, Failures={store.LastClearFailureCount}");
                }
                Check("S12 空列表可重试，已有无关文件不受影响",
                    store.TryClearFiles() && !File.Exists(second) && store.GetCorruptBackupSizeBytes() == 0
                        && store.TryClearAll() && File.Exists(unrelated), "重试失败或误删");
                File.WriteAllBytes(first, new byte[10]);
                Check("S12 全部清空直接删除损坏备份",
                    store.TryClearAll() && !File.Exists(first) && File.Exists(unrelated), "全部清空未清除备份");
            }
            finally { CleanupTempDir(dir); }
        });

        RunCase("S17 文件夹、移动后的路径与普通文件详情", () =>
        {
            var dir = CreateTempDir("folder-detail");
            try
            {
                using var store = new ShelfStore(dir);
                var folder = Directory.CreateDirectory(Path.Combine(dir, "folder")).FullName;
                var file = Path.Combine(folder, "held.bin");
                File.WriteAllBytes(file, new byte[1024]);
                store.AddFiles([file, folder]);
                var entry = store.Files[0];
                bool detailsOk;
                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    detailsOk = entry.Detail == $"{Loc.Pick("Folder", "文件夹")} · {entry.LocalAt:HH:mm}"
                        && store.Files[1].Detail.StartsWith("1 KB", StringComparison.Ordinal);
                }
                Directory.Move(folder, Path.Combine(dir, "moved"));
                Check("S17 文件夹显示类型与时间，移走后提示缺失，普通文件显示大小",
                    detailsOk && entry.Detail == Loc.Island.ShelfFileMissing,
                    $"Details={detailsOk}, Missing={entry.Detail == Loc.Island.ShelfFileMissing}");
            }
            finally { CleanupTempDir(dir); }
        });

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static BitmapSource CreateSolidBitmap(
        int width,
        int height,
        byte b,
        byte g,
        byte r,
        byte a,
        PixelFormat format,
        double dpi)
    {
        var bpp = format.BitsPerPixel / 8;
        var stride = width * bpp;
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i += bpp)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            if (bpp == 4) pixels[i + 3] = a;
        }

        var bmp = BitmapSource.Create(width, height, dpi, dpi, format, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"Shima_ShelfTest_{tag}_{Guid.NewGuid():N}");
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
