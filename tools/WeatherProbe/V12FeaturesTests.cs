using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using Shima.Settings;

namespace WeatherProbe;

/// <summary>
/// v1.2.0 新增 3 项特性离线自检与 2× DPI 离屏截图：
/// 1) AppConfig 剪贴板/文件板留存枚举与 AGY 隐藏账号键持久化、脱敏与分区重置；
/// 2) ShelfStore 独立动态留存时长（1h / 5h / 7d / 永不过期 / 退出清空）与启动 Load 校验；
/// 3) AgyQuotaProvider 5 账号移除、活跃号自动补位、全移除安全退化与一键恢复；
/// 4) IslandWindow 后台听歌右侧 32×32 律动小球显隐、让位给 AGY 旋转球、恢复与点击切回音乐；
/// 5) SettingsWindow 模块页 5 账号删除/恢复条与双留存滑动条（中英切换 + 零溢出）。
/// </summary>
internal static class V12FeaturesTests
{
    private sealed class StubActivityProvider(string id) : IIslandProvider
    {
        public string Id { get; } = id;
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }

    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== v1.2.0 新特性自检（右侧音乐律动小球 / 中转站留存 / AGY 账号移出与恢复）===");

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

        // 1. AppConfig 留存时长 + HiddenAgyAccountKeys 持久化、脱敏与 ResetSection(Modules)
        RunCase("AppConfig: 剪贴板/文件板留存档位与隐藏 AGY 账号键往返持久化、拒绝邮箱键、ResetSection(Modules) 恢复", () =>
        {
            var dir = CreateTempDir("v12-cfg");
            try
            {
                var cfgPath = Path.Combine(dir, "config.json");
                var cfg = new AppConfig
                {
                    PersistencePathOverride = cfgPath,
                    ClipboardRetention = ClipboardRetentionMode.SevenDays,
                    FilesRetention = FilesRetentionMode.ClearOnExit,
                };

                if (cfg.HideAgyAccount("user@example.com"))
                    return (false, "包含 @ 的邮箱字符串不应被接受为隐藏账号键");
                if (cfg.HideAgyAccount("dir/evil"))
                    return (false, "包含路径分隔符的字符串不应被接受");
                if (!cfg.HideAgyAccount("k-acct-2") || !cfg.HideAgyAccount("k-acct-5"))
                    return (false, "正常不透明账号键隐藏失败");
                if (cfg.HideAgyAccount("k-acct-2"))
                    return (false, "重复隐藏同账号键不应返回 changed=true");

                cfg.Save();
                var loaded = AppConfig.LoadFromFile(cfgPath);
                if (loaded.ClipboardRetention != ClipboardRetentionMode.SevenDays
                    || loaded.FilesRetention != FilesRetentionMode.ClearOnExit)
                {
                    return (false, $"留存档位回读异常: clip={loaded.ClipboardRetention} files={loaded.FilesRetention}");
                }
                if (loaded.HiddenAgyAccountCount != 2
                    || !loaded.IsAgyAccountHidden("k-acct-2")
                    || !loaded.IsAgyAccountHidden("k-acct-5")
                    || loaded.IsAgyAccountHidden("k-acct-1"))
                {
                    return (false, $"隐藏账号键回读异常: count={loaded.HiddenAgyAccountCount}");
                }

                // 迁移旧版无盐隐藏键
                if (!loaded.MigrateHiddenAgyAccountKey("k-acct-2", "k-acct-2-salted")
                    || loaded.IsAgyAccountHidden("k-acct-2")
                    || !loaded.IsAgyAccountHidden("k-acct-2-salted"))
                {
                    return (false, "MigrateHiddenAgyAccountKey 迁移失败");
                }

                // ResetSection(Modules) 恢复 5h 默认并清空隐藏账号
                loaded.ResetSection(SettingsSection.Modules);
                if (loaded.ClipboardRetention != ClipboardRetentionMode.FiveHours
                    || loaded.FilesRetention != FilesRetentionMode.FiveHours
                    || loaded.HiddenAgyAccountCount != 0)
                {
                    return (false, $"ResetSection(Modules) 未重置: clip={loaded.ClipboardRetention} files={loaded.FilesRetention} hidden={loaded.HiddenAgyAccountCount}");
                }

                // TTL 折算校验
                if (AppConfig.GetClipboardRetentionTtl(ClipboardRetentionMode.Never) is not null
                    || AppConfig.GetClipboardRetentionTtl(ClipboardRetentionMode.SevenDays) != TimeSpan.FromDays(7)
                    || AppConfig.GetFilesRetentionTtl(FilesRetentionMode.ClearOnExit) is not null
                    || AppConfig.GetFilesRetentionTtl(FilesRetentionMode.OneHour) != TimeSpan.FromHours(1))
                {
                    return (false, "TTL 折算不符合预期");
                }

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 2. ShelfStore 独立动态留存时长（立即淘汰 + 长留存/永不过期重启保留）
        RunCase("ShelfStore: 剪贴板与文件板独立动态留存时长（1h 立即淘汰、7d/永久重启保留、退出清空文件）", () =>
        {
            var dir = CreateTempDir("v12-shelf");
            try
            {
                var t0 = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
                var now = t0;
                var fakeFile = Path.Combine(dir, "sample.txt");
                File.WriteAllText(fakeFile, "hello");

                using (var store = new ShelfStore(dir, () => now))
                {
                    store.AddText("clip-item");
                    store.AddFiles([fakeFile]);

                    // 2 小时后：默认 5h 下两者都在；将剪贴板调为 1h，文件保持 5h -> 仅剪贴板立刻淘汰
                    now = t0.AddHours(2);
                    var evicted = store.SetRetention(TimeSpan.FromHours(1), TimeSpan.FromHours(5));
                    if (evicted != 1 || store.Clipboard.Count != 0 || store.Files.Count != 1)
                        return (false, $"剪贴板缩为 1h 后状态异常: evicted={evicted} clip={store.Clipboard.Count} files={store.Files.Count}");

                    // 补写一条剪贴板并切成永不过期 + 退出清空（filesTtl=null）
                    store.AddText("forever-clip");
                    store.SetRetention(null, null);
                    store.Save();
                    store.Flush();
                }

                // 30 小时后重新加载：先 SetRetention(null, null) 再 Load -> 两条都必须保留
                now = t0.AddHours(30);
                using (var reloaded = new ShelfStore(dir, () => now))
                {
                    reloaded.SetRetention(null, null);
                    reloaded.Load();
                    if (reloaded.Clipboard.Count != 1 || reloaded.Files.Count != 1)
                        return (false, $"30h 后永不过期/退出清空加载异常: clip={reloaded.Clipboard.Count} files={reloaded.Files.Count}");

                    // 模拟 ClearOnExit 退出清空文件，保留剪贴板
                    reloaded.ClearFiles();
                    reloaded.Flush();
                }

                using (var afterExit = new ShelfStore(dir, () => now))
                {
                    afterExit.SetRetention(null, null);
                    afterExit.Load();
                    if (afterExit.Clipboard.Count != 1 || afterExit.Files.Count != 0)
                        return (false, $"ClearOnExit 后回读异常: clip={afterExit.Clipboard.Count} files={afterExit.Files.Count}");
                }

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 3. AgyQuotaProvider 5 账号隐藏过滤、活跃号补位、全隐藏退化与一键恢复
        RunCase("AgyQuotaProvider: 5 账号移除活跃/备号立即过滤补位、全移除安全退化、恢复后 5 账号即刻回显", () =>
        {
            var dir = CreateTempDir("v12-agy-hide");
            try
            {
                const long NowMs = 1_795_760_000_000L;
                var syncDir = Path.Combine(dir, "sync");
                var convDir = Path.Combine(dir, "conv");
                Directory.CreateDirectory(syncDir);
                Directory.CreateDirectory(convDir);

                var samplesJson = $$"""
                [
                  { "id": "u1@t.local::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 1_000}}, "remainingFraction": 0.43 },
                  { "id": "u2@t.local::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 2_000}}, "remainingFraction": 0.85 },
                  { "id": "u3@t.local::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 5_000}}, "remainingFraction": 0.60 },
                  { "id": "u4@t.local::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 8_000}}, "remainingFraction": 0.20 },
                  { "id": "u5@t.local::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 12_000}}, "remainingFraction": 0.95 }
                ]
                """;
                File.WriteAllText(Path.Combine(syncDir, "quota-samples.json"), samplesJson);

                var hidden = new HashSet<string>(StringComparer.Ordinal);
                using var provider = new AgyQuotaProvider([syncDir], convDir, clockMs: () => NowMs, isHostProcessAlive: () => false);
                provider.SetHiddenAccountFilter(k => hidden.Contains(k));

                var snap5 = provider.RefreshNowForTest();
                if (snap5.Accounts.Count != 5)
                    return (false, $"初始应有 5 个账号，实得 {snap5.Accounts.Count}");

                var activeKey = snap5.Accounts.First(a => a.IsActive).AccountKey;
                var standbyKey = snap5.Accounts.Last(a => !a.IsActive).AccountKey;

                // 移除当前活跃号 + 1 个备号 -> 剩 3 个，自动补位新活跃号并更新顶层 Pools
                hidden.Add(activeKey);
                hidden.Add(standbyKey);
                provider.NotifyHiddenAccountsChanged();

                var snap3 = provider.CurrentSnapshot;
                if (snap3 is null || snap3.Accounts.Count != 3 || !snap3.HasQuotaData)
                    return (false, $"移除 2 个后应剩 3 个且 HasQuotaData=true，实得 count={snap3?.Accounts.Count} has={snap3?.HasQuotaData}");
                if (snap3.Accounts.Any(a => a.AccountKey == activeKey || a.AccountKey == standbyKey))
                    return (false, "已移出的账号仍出现在 Accounts 中");
                if (snap3.Accounts.Count(a => a.IsActive) != 1)
                    return (false, "移除活跃号后未自动补位唯一活跃号");
                if (provider.GetAccountAliasList().Count != 3)
                    return (false, $"GetAccountAliasList 应返回 3，实得 {provider.GetAccountAliasList().Count}");

                // 全部 5 个账号都移除 -> 安全退化为空态不崩溃
                foreach (var a in snap5.Accounts) hidden.Add(a.AccountKey);
                provider.NotifyHiddenAccountsChanged();
                var snap0 = provider.CurrentSnapshot;
                if (snap0 is null || snap0.Accounts.Count != 0 || snap0.HasQuotaData || snap0.Pools.Count != 0)
                    return (false, $"全部移除后未安全退化: accts={snap0?.Accounts.Count} has={snap0?.HasQuotaData}");

                // 一键恢复全部 -> 5 个账号立刻回来
                hidden.Clear();
                provider.NotifyHiddenAccountsChanged();
                var snapRestored = provider.CurrentSnapshot;
                if (snapRestored is null || snapRestored.Accounts.Count != 5 || !snapRestored.HasQuotaData)
                    return (false, $"恢复后应回到 5 个账号，实得 {snapRestored?.Accounts.Count}");

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 4. IslandWindow 右侧后台听歌律动小球状态机 + 让位 + 点击切回
        RunCase("IslandWindow: 不在音乐页且侧边空闲时弹出右侧律动小球，AGY 运行时自动让位，停止后回显，点击切回音乐", () =>
        {
            return RunSta(() =>
            {
                var scheduler = new ActivityScheduler();
                var mediaProv = new StubActivityProvider("media");
                var agyProv = new StubActivityProvider(AgyQuotaProvider.ProviderKey);
                scheduler.Register(mediaProv);
                scheduler.Register(agyProv);

                var win = new IslandWindow();
                try
                {
                    win.BindScheduler(scheduler);
                    var mediaAct = new IslandActivity
                    {
                        Id = "media:current",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE8D6",
                        Title = "Better Not",
                        Subtitle = "Louis The Child",
                        AccentColor = Color.FromRgb(0xD8, 0xB0, 0x7A),
                        IsPlaying = true,
                        HasTransportControls = true,
                        WantsMainSlot = true,
                    };
                    var agyAct = new IslandActivity
                    {
                        Id = "agy:live",
                        ProviderId = AgyQuotaProvider.ProviderKey,
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE9D9",
                        Title = "G4 Neon · XHigh",
                        Subtitle = "G 5h 43% · 3h 2m (23:05)",
                        AccentColor = Color.FromRgb(0x34, 0xC7, 0x59),
                        WantsMainSlot = true,
                    };

                    mediaProv.Emit(mediaAct);
                    agyProv.Emit(agyAct);
                    scheduler.Pin(AgyQuotaProvider.ProviderKey, agyAct);
                    win.SetActivityForTest(agyAct, agyRunningOverride: false, agyRunningCountOverride: 0);
                    win.SetBackgroundMediaPulseForTest(
                        playing: true,
                        accent: Color.FromRgb(0xD8, 0xB0, 0x7A),
                        spectrum: [0.86f, 0.44f, 0.56f, 0.42f, 0.64f, 0.30f]);
                    StepFrames(win, 60);
                    FlushDispatcher();

                    var orbShown = win.IsMediaPulseOrbDisplayed && win.MediaSplitSpectrumBars.Opacity > 0.9;
                    if (!orbShown)
                        return (false, $"右侧律动小球未弹出: disp={win.IsMediaPulseOrbDisplayed} op={win.MediaSplitSpectrumBars.Opacity:F2}");

                    // AGY 开始运行 -> 右侧槽位让给 AGY 旋转小球
                    win.SetAgyRunningForTest(true, 1);
                    StepFrames(win, 60);
                    FlushDispatcher();
                    var yieldedToAgy = win.IsAgySpinnerDisplayed && win.MediaSplitSpectrumBars.Opacity < 0.05;
                    if (!yieldedToAgy)
                        return (false, $"AGY 运行时律动小球未让位: agySpin={win.IsAgySpinnerDisplayed} pulseOp={win.MediaSplitSpectrumBars.Opacity:F2}");

                    // AGY 结束运行 -> 右侧槽位丝滑回显音乐律动小球
                    win.SetAgyRunningForTest(false, 0);
                    StepFrames(win, 60);
                    FlushDispatcher();
                    var restoredOrb = win.IsMediaPulseOrbDisplayed && win.MediaSplitSpectrumBars.Opacity > 0.9;
                    if (!restoredOrb)
                        return (false, $"AGY 停止后律动小球未回显: disp={win.IsMediaPulseOrbDisplayed} op={win.MediaSplitSpectrumBars.Opacity:F2}");

                    // 单击律动小球 -> 切回音乐页且小球收回
                    win.ClickMediaPulseOrbForTest();
                    FlushDispatcher();
                    StepFrames(win, 60);
                    FlushDispatcher();
                    var backToMedia = string.Equals(scheduler.Peek()?.ProviderId, "media", StringComparison.Ordinal);
                    var orbHiddenOnMedia = !win.IsMediaPulseOrbDisplayed && win.MediaSplitSpectrumBars.Opacity < 0.05;
                    if (!backToMedia || !orbHiddenOnMedia)
                        return (false, $"点击小球未切回音乐或未收起: main={scheduler.Peek()?.ProviderId} disp={win.IsMediaPulseOrbDisplayed} op={win.MediaSplitSpectrumBars.Opacity:F2}");

                    return (true, "ok");
                }
                finally
                {
                    win.Close();
                    scheduler.Dispose();
                }
            });
        });

        // 5. SettingsWindow 模块页：5 账号删除/恢复 + 双留存分段条 + 零溢出（中英双语）
        RunCase("SettingsWindow: 模块页 5 账号逐项移出与一键恢复、剪贴板/文件板双留存滑动条生效且中英零溢出", () =>
        {
            return RunSta(() =>
            {
                var prevLang = Loc.Current;
                Loc.SetLanguage(UiLanguage.Zh, notify: false);

                var cfg = new AppConfig
                {
                    IsReadOnly = true,
                    Language = UiLanguage.Zh,
                    ShelfEnabled = true,
                    ClipboardRetention = ClipboardRetentionMode.FiveHours,
                    FilesRetention = FilesRetentionMode.FiveHours,
                };
                var allAccounts = new List<(string Key, int Index, string Alias)>
                {
                    ("k1", 1, "主号"),
                    ("k2", 2, "副号"),
                    ("k3", 3, ""),
                    ("k4", 4, "测试"),
                    ("k5", 5, ""),
                };
                var hidden = new HashSet<string>(StringComparer.Ordinal);
                SettingsBridge? bridgeRef = null;
                var bridge = new SettingsBridge
                {
                    Config = cfg,
                    ToggleExpanded = () => { },
                    Exit = () => { },
                    SetDotMode = v => cfg.DotMode = v,
                    SetShelfEnabled = v => { cfg.ShelfEnabled = v; bridgeRef?.NotifyChanged(); },
                    SetClipboardRetention = m => { cfg.ClipboardRetention = m; bridgeRef?.NotifyChanged(); },
                    SetFilesRetention = m => { cfg.FilesRetention = m; bridgeRef?.NotifyChanged(); },
                    SetPulse = _ => { },
                    SetAirPodsEarDetection = _ => { },
                    SetLyrics = _ => { },
                    SetLyricTranslation = _ => { },
                    SetLyricOffset = _ => { },
                    SetWeather = _ => { },
                    SetLocation = (_, _, _) => { },
                    HotkeyLabel = _ => "Ctrl+Alt+I",
                    SetHotkey = (_, c) => c,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    SetAutoStart = _ => true,
                    AutoStartEnabled = () => false,
                    SetStartMenu = _ => true,
                    StartMenuRegistered = () => false,
                    OpenConfigFolder = () => { },
                    IsProviderEnabled = _ => true,
                    GetAgyAccountAliases = () => allAccounts.Where(a => !hidden.Contains(a.Key)).ToList(),
                    SetAgyAccountAlias = (k, a) =>
                    {
                        var idx = allAccounts.FindIndex(x => x.Key == k);
                        if (idx >= 0) allAccounts[idx] = (k, allAccounts[idx].Index, a);
                    },
                    GetHiddenAgyAccountCount = () => hidden.Count,
                    HideAgyAccount = k => { hidden.Add(k); bridgeRef?.NotifyChanged(); },
                    RestoreHiddenAgyAccounts = () => { hidden.Clear(); bridgeRef?.NotifyChanged(); },
                    Providers =
                    [
                        new("power", "电源", _ => { }),
                        new("volume", "音量", _ => { }),
                        new("usb", "U 盘插拔", _ => { }),
                        new("network", "网络状态", _ => { }),
                    ],
                };
                bridgeRef = bridge;

                var win = new SettingsWindow(bridge);
                try
                {
                    win.SelectTabForTest(1);
                    FlushDispatcher();

                    var clipIndW = win.ClipRetentionSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0;
                    var filesIndW = win.FilesRetentionSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0;
                    if (clipIndW < 18 || filesIndW < 18)
                        return (false, $"留存滑动胶囊宽度异常: clip={clipIndW:F1} files={filesIndW:F1}");

                    var rmBtns = win.GetAgyRemoveButtonsForTest();
                    if (rmBtns.Count != 5)
                        return (false, $"5 个真实账号应渲染 5 个移出按钮，实得 {rmBtns.Count}");

                    // 移出第 4、第 5 个账号
                    rmBtns[4].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    FlushDispatcher();
                    rmBtns = win.GetAgyRemoveButtonsForTest();
                    rmBtns[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    FlushDispatcher();

                    if (win.GetAgyAliasBoxesForTest().Count != 3 || win.AgyHiddenRestoreRow.Visibility != Visibility.Visible)
                        return (false, $"移出 2 个后 UI 未更新: boxes={win.GetAgyAliasBoxesForTest().Count} restoreVis={win.AgyHiddenRestoreRow.Visibility}");

                    var noOverflowZh = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                        && double.IsFinite(win.ContentScroll.ExtentHeight) && win.ContentScroll.ExtentHeight > 0
                        && double.IsFinite(win.ContentScroll.ViewportHeight) && win.ContentScroll.ViewportHeight > 0;

                    // 切英文校验双语、零水平裁切与有效布局
                    Loc.SetLanguage(UiLanguage.En);
                    FlushDispatcher();
                    var noOverflowEn = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                        && double.IsFinite(win.ContentScroll.ExtentHeight) && win.ContentScroll.ExtentHeight > 0
                        && double.IsFinite(win.ContentScroll.ViewportHeight) && win.ContentScroll.ViewportHeight > 0;

                    // 一键恢复全部 5 个账号
                    win.AgyRestoreHiddenButtonForTest.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    FlushDispatcher();
                    if (win.GetAgyAliasBoxesForTest().Count != 5 || win.AgyHiddenRestoreRow.Visibility != Visibility.Collapsed)
                        return (false, $"全部恢复后 UI 未回到 5 账号: boxes={win.GetAgyAliasBoxesForTest().Count} restoreVis={win.AgyHiddenRestoreRow.Visibility}");

                    // 切换留存档位通过 bridge 实时同步
                    bridge.ApplyClipboardRetention(ClipboardRetentionMode.Never);
                    bridge.ApplyFilesRetention(FilesRetentionMode.ClearOnExit);
                    FlushDispatcher();
                    if (cfg.ClipboardRetention != ClipboardRetentionMode.Never || cfg.FilesRetention != FilesRetentionMode.ClearOnExit)
                        return (false, "留存档位写入未生效");

                    return (noOverflowZh && noOverflowEn, $"overflow(zh={noOverflowZh}, en={noOverflowEn}, ext={win.ContentScroll.ExtentHeight:F1}, vp={win.ContentScroll.ViewportHeight:F1})");
                }
                finally
                {
                    win.Close();
                    Loc.SetLanguage(prevLang, notify: false);
                }
            });
        });

        // 6. 双源合并（shima-quota-sync 2 号 SHA-16 + agy-powertools 4 号原始邮箱）去重合并、零邮箱泄露与设置项清单
        RunCase("AgyQuotaProvider: 双源合并 4 账号规范去重（shima 覆盖热号 + agy 保留冷号）且 GetSettingsAccountItems 完整零泄露", () =>
        {
            var dir = CreateTempDir("v12-agy-dual-merge");
            try
            {
                const long NowMs = 1_796_601_900_000L;
                var syncDir = Path.Combine(dir, "shima-quota-sync");
                var legacyDir = Path.Combine(dir, "agy-powertools");
                var convDir = Path.Combine(dir, "conv");
                Directory.CreateDirectory(syncDir);
                Directory.CreateDirectory(legacyDir);
                Directory.CreateDirectory(convDir);

                static string Sha16(string email)
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant());
                    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes), 0, 8).ToLowerInvariant();
                }

                var e1 = string.Concat("acct1", "@", "merge.invalid");
                var e2 = string.Concat("acct2", "@", "merge.invalid");
                var e3 = string.Concat("acct3", "@", "merge.invalid");
                var e4 = string.Concat("acct4", "@", "merge.invalid");
                var h1 = Sha16(e1);
                var h2 = Sha16(e2);

                // shima-quota-sync 仅见过 2 个号（使用 16 位小写 SHA-256 前缀，更新更鲜活）
                File.WriteAllText(Path.Combine(syncDir, "account-timeline.json"), $$"""
                [
                  { "email": "{{h1}}", "sinceMs": {{NowMs - 80_000}} },
                  { "email": "{{h2}}", "sinceMs": {{NowMs - 20_000}} },
                  { "email": "{{h1}}", "sinceMs": {{NowMs - 5_000}} }
                ]
                """);
                File.WriteAllText(Path.Combine(syncDir, "quota-samples.json"), $$"""
                [
                  { "id": "{{h1}}::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 1_000}}, "fraction": 0.91 },
                  { "id": "{{h1}}::3p-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 1_000}}, "fraction": 0.00 },
                  { "id": "{{h2}}::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 15_000}}, "fraction": 0.98 }
                ]
                """);

                // agy-powertools 保留了全部 4 个历史号（使用原始邮箱，时间戳较旧）
                File.WriteAllText(Path.Combine(legacyDir, "account-timeline.json"), $$"""
                [
                  { "email": "{{e3}}", "sinceMs": {{NowMs - 500_000}} },
                  { "email": "{{e4}}", "sinceMs": {{NowMs - 400_000}} },
                  { "email": "{{e2}}", "sinceMs": {{NowMs - 300_000}} },
                  { "email": "{{e1}}", "sinceMs": {{NowMs - 200_000}} }
                ]
                """);
                File.WriteAllText(Path.Combine(legacyDir, "quota-samples.json"), $$"""
                [
                  { "id": "{{e1}}::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 100_000}}, "fraction": 0.40 },
                  { "id": "{{e2}}::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 100_000}}, "fraction": 0.50 },
                  { "id": "{{e3}}::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 100_000}}, "fraction": 0.72 },
                  { "id": "{{e4}}::gemini-5h", "resetTimeMs": {{NowMs + 3_600_000}}, "lastAt": {{NowMs - 100_000}}, "fraction": 0.65 }
                ]
                """);

                var hidden = new HashSet<string>(StringComparer.Ordinal);
                using var provider = new AgyQuotaProvider([syncDir, legacyDir], convDir, clockMs: () => NowMs, isHostProcessAlive: () => false);
                provider.SetHiddenAccountFilter(k => hidden.Contains(k));

                var snap = provider.RefreshNowForTest();
                if (snap.Accounts.Count != 4)
                    return (false, $"双源合并去重后应为 4 个账号，实得 {snap.Accounts.Count}");

                var active = snap.Accounts.FirstOrDefault(a => a.IsActive);
                var activeGem = active?.Pools.FirstOrDefault(p => p.Key == "gemini")?.Window5h?.EffectiveFraction;
                if (active is null || activeGem is null || Math.Abs(activeGem.Value - 0.91) > 0.001)
                    return (false, $"活跃号应命中 shima 最新样本 (0.91)，实得 {activeGem}");

                // 验证 e2 也命中了 shima 最新 0.98 而非旧 0.50
                var hasFreshE2 = snap.Accounts.Any(a =>
                    a.Pools.Any(p => p.Key == "gemini" && p.Window5h is { } w && Math.Abs(w.EffectiveFraction - 0.98) < 0.001));
                var hasLegacyE3 = snap.Accounts.Any(a =>
                    a.Pools.Any(p => p.Key == "gemini" && p.Window5h is { } w && Math.Abs(w.EffectiveFraction - 0.72) < 0.001));
                var hasLegacyE4 = snap.Accounts.Any(a =>
                    a.Pools.Any(p => p.Key == "gemini" && p.Window5h is { } w && Math.Abs(w.EffectiveFraction - 0.65) < 0.001));
                if (!hasFreshE2 || !hasLegacyE3 || !hasLegacyE4)
                    return (false, $"合并数据不完整: e2={hasFreshE2} e3={hasLegacyE3} e4={hasLegacyE4}");

                // 验证 SettingsAccountItems 包含全部 4 项、零 '@' 泄露且隐藏后仍可单独恢复
                var items4 = provider.GetSettingsAccountItems();
                if (items4.Count != 4 || items4.Any(i => i.Key.Contains('@') || i.QuotaSummary.Contains('@')))
                    return (false, $"GetSettingsAccountItems 异常或含 @: count={items4.Count}");
                if (!items4.Any(i => i.IsActive && i.QuotaSummary.Contains("91%")))
                    return (false, $"活跃账号摘要未包含 91%: {string.Join(" | ", items4.Select(i => i.QuotaSummary))}");

                hidden.Add(items4[2].Key);
                hidden.Add(items4[3].Key);
                provider.NotifyHiddenAccountsChanged();
                var itemsAfterHide = provider.GetSettingsAccountItems();
                if (provider.CurrentSnapshot?.Accounts.Count != 2
                    || itemsAfterHide.Count(i => !i.IsHidden) != 2
                    || itemsAfterHide.Count(i => i.IsHidden) != 2)
                {
                    return (false, $"隐藏 2 号后状态异常: snap={provider.CurrentSnapshot?.Accounts.Count} vis={itemsAfterHide.Count(i => !i.IsHidden)} hid={itemsAfterHide.Count(i => i.IsHidden)}");
                }

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 7. SettingsWindow 账号管理卡片（逐个删除 + 单项恢复 + 全部恢复）与设置页全屏切换/复原
        RunCase("SettingsWindow: AGY 账号卡片逐个删除与单项/全部恢复，及全屏模式切换与尺寸轮廓复原", () =>
        {
            return RunSta(() =>
            {
                var prevLang = Loc.Current;
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var cfg = new AppConfig { IsReadOnly = true, Language = UiLanguage.Zh, ShelfEnabled = true };
                var hidden = new HashSet<string>(StringComparer.Ordinal);
                var allItems = new List<AgySettingsAccountItem>
                {
                    new("k1", 1, "主号", true, false, "G 5h 91% · C 5h 0%", 1_796_601_900_000L),
                    new("k2", 2, "副号", false, false, "G 5h 98% · C 5h 100%", 1_796_600_900_000L),
                    new("k3", 3, "", false, false, "G 7d 100%", 1_796_535_000_000L),
                    new("k4", 4, "工作", false, false, "G 5h 100% · C 5h 98%", 1_796_535_000_000L),
                };

                SettingsBridge? bridgeRef = null;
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
                    HotkeyLabel = _ => "Ctrl+Alt+I",
                    SetHotkey = (_, c) => c,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    SetAutoStart = _ => true,
                    AutoStartEnabled = () => false,
                    SetStartMenu = _ => true,
                    StartMenuRegistered = () => false,
                    OpenConfigFolder = () => { },
                    IsProviderEnabled = _ => true,
                    GetAgyQuotaConnected = () => true,
                    GetAgyAccountItems = () => allItems.Select(x => x with { IsHidden = hidden.Contains(x.Key) }).ToList(),
                    SetAgyAccountAlias = (k, a) =>
                    {
                        var idx = allItems.FindIndex(x => x.Key == k);
                        if (idx >= 0) allItems[idx] = allItems[idx] with { Alias = a };
                    },
                    GetHiddenAgyAccountCount = () => hidden.Count,
                    HideAgyAccount = k => { hidden.Add(k); bridgeRef?.NotifyChanged(); },
                    UnhideAgyAccount = k => { hidden.Remove(k); bridgeRef?.NotifyChanged(); },
                    RestoreHiddenAgyAccounts = () => { hidden.Clear(); bridgeRef?.NotifyChanged(); },
                    Providers =
                    [
                        new("power", "电源", _ => { }),
                        new("volume", "音量", _ => { }),
                        new("usb", "U 盘插拔", _ => { }),
                        new("network", "网络状态", _ => { }),
                    ],
                };
                bridgeRef = bridge;

                var win = new SettingsWindow(bridge);
                try
                {
                    win.SelectTabForTest(1);
                    FlushDispatcher();

                    var rmBtns = win.GetAgyRemoveButtonsForTest();
                    if (rmBtns.Count != 4)
                        return (false, $"4 个富信息账号应渲染 4 个删除按钮，实得 {rmBtns.Count}");

                    // 删除第 3、第 4 个账号
                    rmBtns[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    FlushDispatcher();
                    rmBtns = win.GetAgyRemoveButtonsForTest();
                    rmBtns[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    FlushDispatcher();

                    var singleRestoreBtns = win.GetAgyRestoreSingleButtonsForTest();
                    if (win.GetAgyAliasBoxesForTest().Count != 2 || singleRestoreBtns.Count != 2)
                        return (false, $"删 2 个后应剩 2 显 + 2 单项恢复胶囊，实得 vis={win.GetAgyAliasBoxesForTest().Count} chips={singleRestoreBtns.Count}");

                    // 点击第 1 个单项恢复胶囊 -> 恢复为 3 显 + 1 隐
                    singleRestoreBtns[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    FlushDispatcher();
                    if (win.GetAgyAliasBoxesForTest().Count != 3 || win.GetAgyRestoreSingleButtonsForTest().Count != 1)
                        return (false, $"单项恢复后应为 3 显 + 1 隐，实得 vis={win.GetAgyAliasBoxesForTest().Count} chips={win.GetAgyRestoreSingleButtonsForTest().Count}");

                    // 最小化按钮（图标、双语提示与点击触发 WindowState.Minimized）
                    Loc.SetLanguage(UiLanguage.Zh);
                    FlushDispatcher();
                    if (!string.Equals(win.MinimizeButtonForTest.Content as string, "\uE921", StringComparison.Ordinal)
                        || !string.Equals(win.MinimizeButtonForTest.ToolTip as string, "最小化", StringComparison.Ordinal)
                        || !string.Equals(System.Windows.Automation.AutomationProperties.GetName(win.MinimizeButtonForTest), "最小化", StringComparison.Ordinal))
                    {
                        return (false, $"最小化按钮中文态异常: content='{win.MinimizeButtonForTest.Content}' tip='{win.MinimizeButtonForTest.ToolTip}'");
                    }

                    Loc.SetLanguage(UiLanguage.En);
                    FlushDispatcher();
                    if (!string.Equals(win.MinimizeButtonForTest.ToolTip as string, "Minimize", StringComparison.Ordinal)
                        || !string.Equals(System.Windows.Automation.AutomationProperties.GetName(win.MinimizeButtonForTest), "Minimize", StringComparison.Ordinal))
                    {
                        return (false, $"最小化按钮英文态异常: tip='{win.MinimizeButtonForTest.ToolTip}'");
                    }

                    win.MinimizeButtonForTest.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    FlushDispatcher();
                    if (win.WindowState != WindowState.Minimized)
                    {
                        return (false, $"点击最小化按钮未切换 WindowState.Minimized，实得 {win.WindowState}");
                    }
                    win.WindowState = WindowState.Normal;
                    FlushDispatcher();

                    // 全屏切换与复原
                    var origW = win.Width;
                    var origH = win.Height;
                    win.SetFullScreenForTest(true, new Rect(0, 0, 1440, 900));
                    FlushDispatcher();
                    if (!win.IsFullScreen
                        || Math.Abs(win.Width - 1440) > 0.5
                        || Math.Abs(win.Height - 900) > 0.5
                        || win.BackdropStroke.Visibility != Visibility.Collapsed
                        || win.ContentShell.Margin != new Thickness(0)
                        || !string.Equals(win.FullScreenButtonForTest.Content as string, "\uE73F", StringComparison.Ordinal))
                    {
                        return (false, $"进入全屏状态异常: fs={win.IsFullScreen} {win.Width}x{win.Height} stroke={win.BackdropStroke.Visibility}");
                    }

                    win.SetFullScreenForTest(false);
                    FlushDispatcher();
                    if (win.IsFullScreen
                        || Math.Abs(win.Width - origW) > 0.5
                        || Math.Abs(win.Height - origH) > 0.5
                        || win.BackdropStroke.Visibility != Visibility.Visible
                        || win.ContentShell.Margin != new Thickness(1)
                        || !string.Equals(win.FullScreenButtonForTest.Content as string, "\uE740", StringComparison.Ordinal))
                    {
                        return (false, $"退出全屏未复原: fs={win.IsFullScreen} {win.Width}x{win.Height} stroke={win.BackdropStroke.Visibility}");
                    }

                    return (true, "ok");
                }
                finally
                {
                    win.Close();
                    Loc.SetLanguage(prevLang, notify: false);
                }
            });
        });

        // 8. v1.2.1 新增回归：自定义留存时长 / 截屏豁免 / 托盘版本号与语言快切 / 120fps / AGY 尾部 20 步活跃态扫描
        RunCase("v1.2.1: 自定义留存时长(分/时)、截屏进程豁免、120fps 帧率元数据与托盘版本号/语言快切", () =>
        {
            // (a) AppConfig 自定义留存与越界夹紧 + ShelfStore 生效
            var dir = CreateTempDir("v121-custom-ret");
            try
            {
                var cfgPath = Path.Combine(dir, "config.json");
                var cfg = new AppConfig
                {
                    PersistencePathOverride = cfgPath,
                    ClipboardRetention = ClipboardRetentionMode.Custom,
                    ClipboardCustomRetentionMinutes = 45,
                    FilesRetention = FilesRetentionMode.Custom,
                    FilesCustomRetentionMinutes = 99_999, // 超上限应夹紧至 43200
                };
                cfg.Save();
                var loaded = AppConfig.LoadFromFile(cfgPath);
                if (loaded.ClipboardRetention != ClipboardRetentionMode.Custom
                    || loaded.EffectiveClipboardRetentionTtl != TimeSpan.FromMinutes(45)
                    || loaded.FilesCustomRetentionMinutes != AppConfig.MaxCustomRetentionMinutes
                    || loaded.EffectiveFilesRetentionTtl != TimeSpan.FromMinutes(AppConfig.MaxCustomRetentionMinutes))
                {
                    return (false, $"自定义留存回读异常: clip={loaded.EffectiveClipboardRetentionTtl} filesMin={loaded.FilesCustomRetentionMinutes}");
                }

                // ShelfStore 45 分钟自定义 TTL 精确淘汰
                var t0 = new DateTime(2026, 12, 7, 8, 0, 0, DateTimeKind.Utc);
                var now = t0;
                using (var store = new ShelfStore(dir, () => now))
                {
                    store.SetRetention(TimeSpan.FromMinutes(45), TimeSpan.FromMinutes(120));
                    store.AddText("short-lived");
                    now = t0.AddMinutes(30);
                    if (store.EvictExpired() != 0 || store.Clipboard.Count != 1)
                        return (false, "30 分钟时不应淘汰 45 分钟自定义剪贴板条目");
                    now = t0.AddMinutes(46);
                    if (store.EvictExpired() != 1 || store.Clipboard.Count != 0)
                        return (false, "46 分钟时应淘汰 45 分钟自定义剪贴板条目");
                }

                loaded.ResetSection(SettingsSection.Modules);
                if (loaded.ClipboardRetention != ClipboardRetentionMode.FiveHours
                    || loaded.ClipboardCustomRetentionMinutes != AppConfig.DefaultCustomRetentionMinutes)
                {
                    return (false, "ResetSection(Modules) 未重置自定义留存时长");
                }

                // (b) 截屏工具进程名豁免判定
                var snipOk = Shima.Interop.WindowInterop.IsScreenshotOverlayProcessName("ScreenClippingHost")
                    && Shima.Interop.WindowInterop.IsScreenshotOverlayProcessName("SnippingTool.exe")
                    && Shima.Interop.WindowInterop.IsScreenshotOverlayProcessName("Snipaste")
                    && !Shima.Interop.WindowInterop.IsScreenshotOverlayProcessName("chrome")
                    && !Shima.Interop.WindowInterop.IsScreenshotOverlayProcessName("Antigravity");
                if (!snipOk)
                    return (false, "截屏进程名豁免判定异常");

                // (c) STA 验证：120fps 默认帧率元数据、TrayMenuWindow 版本号与语言快切、SettingsWindow 自定义留存行展开
                return RunSta(() =>
                {
                    var prevLang = Loc.Current;
                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    var uiCfg = new AppConfig { IsReadOnly = true, Language = UiLanguage.En, ShelfEnabled = true };
                    var bridge = new SettingsBridge
                    {
                        Config = uiCfg,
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
                        HotkeyLabel = _ => "Ctrl+Alt+I",
                        SetHotkey = (_, c) => c,
                        SubscribeHotkeyFired = _ => { },
                        UnsubscribeHotkeyFired = _ => { },
                        SetAutoStart = _ => true,
                        AutoStartEnabled = () => false,
                        SetStartMenu = _ => true,
                        StartMenuRegistered = () => false,
                        OpenConfigFolder = () => { },
                        IsProviderEnabled = _ => true,
                    };

                    var tray = new Shima.Tray.TrayMenuWindow(bridge);
                    var sw = new SettingsWindow(bridge);
                    try
                    {
                        // 120fps 元数据检查
                        var defaultFps = System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty
                            .GetMetadata(typeof(System.Windows.Media.Animation.Timeline))?.DefaultValue as int?;
                        if (defaultFps != SettingsWindow.TargetTimelineFrameRate)
                            return (false, $"WPF Timeline 默认帧率应为 120，实得 {defaultFps}");

                        // 托盘版本号 + EN/中文快切
                        tray.PrepareForRenderTest();
                        var expectedVer = $"v{UpdateService.GetCurrentAppVersion()}";
                        if (!string.Equals(tray.VersionBadgeText.Text, expectedVer, StringComparison.Ordinal))
                            return (false, $"托盘版本号异常: expected={expectedVer}, actual={tray.VersionBadgeText.Text}");

                        tray.LangZhButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        FlushDispatcher();
                        if (Loc.Current != UiLanguage.Zh || uiCfg.Language != UiLanguage.Zh)
                            return (false, $"托盘切中文未生效: loc={Loc.Current} cfg={uiCfg.Language}");

                        tray.LangEnButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        FlushDispatcher();
                        if (Loc.Current != UiLanguage.En || uiCfg.Language != UiLanguage.En)
                            return (false, $"托盘切英文未生效: loc={Loc.Current} cfg={uiCfg.Language}");

                        // 设置页切换自定义留存展开输入框并提交
                        sw.SelectTabForTest(1);
                        bridge.ApplyClipboardRetention(ClipboardRetentionMode.Custom);
                        bridge.ApplyFilesRetention(FilesRetentionMode.Custom);
                        FlushDispatcher();
                        if (sw.ClipCustomRetentionRow.Visibility != Visibility.Visible
                            || sw.FilesCustomRetentionRow.Visibility != Visibility.Visible)
                        {
                            return (false, $"选中自定义后输入框未展开: clip={sw.ClipCustomRetentionRow.Visibility} files={sw.FilesCustomRetentionRow.Visibility}");
                        }

                        bridge.ApplyClipboardCustomRetentionMinutes(90);
                        FlushDispatcher();
                        if (uiCfg.ClipboardCustomRetentionMinutes != 90 || sw.ClipCustomRetentionBox.Text != "90")
                            return (false, $"自定义 90 分钟同步异常: cfg={uiCfg.ClipboardCustomRetentionMinutes} box={sw.ClipCustomRetentionBox.Text}");

                        return (true, "ok");
                    }
                    finally
                    {
                        tray.ForceDisposeClose();
                        sw.Close();
                        Loc.SetLanguage(prevLang, notify: false);
                    }
                });
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 9. SettingsWindow 灵动岛同款切页转场（SpringValue 弹簧 + 视觉层交叉淡化 + 正反向错位滑移 + 快切打断 + 静止退订 0% CPU）
        RunCase("SettingsWindow: 灵动岛同款切页弹簧视觉层交叉淡化、正反向错位滑移、快切打断防重影、全屏中断与静止 0% CPU 退订", () =>
        {
            return RunSta(() =>
            {
                var prevLang = Loc.Current;
                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var cfg = new AppConfig { IsReadOnly = true, Language = UiLanguage.Zh, ShelfEnabled = true };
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
                    HotkeyLabel = _ => "Ctrl+Alt+I",
                    SetHotkey = (_, c) => c,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    SetAutoStart = _ => true,
                    AutoStartEnabled = () => false,
                    SetStartMenu = _ => true,
                    StartMenuRegistered = () => false,
                    OpenConfigFolder = () => { },
                    IsProviderEnabled = _ => true,
                };
                var sw = new SettingsWindow(bridge);
                try
                {
                    // 先完成首次离屏布局，使 ContentScroll / PageHeaderTitleStack 拿到有效 ActualWidth/ActualHeight
                    sw.SelectTabForTest(0);
                    if (sw.IsPageSwapTransitionActive || sw.IsTransitionRenderHookedForTest)
                        return (false, "无动画初始化切页后不应残留转场或渲染循环订阅");

                    // 1) 向下切页（0 -> 2）：应拍下旧页视觉层并启动灵动岛弹簧交叉淡化
                    sw.SelectTabAnimatedForTest(2);
                    if (!sw.IsPageSwapTransitionActive || !sw.IsTransitionRenderHookedForTest)
                        return (false, "动画切页后未激活弹簧转场或渲染循环");
                    if (!sw.HasOutgoingPageForTest || sw.VisiblePageCountForTest != 2)
                        return (false, "动画切页未捕获旧页视觉层");

                    // 推进约 75ms 到中点窗口 [0.32, 0.68]（480/36 弹簧此时约在 0.45–0.60）
                    for (var i = 0; i < 9; i++)
                        sw.StepTransitionForTest(1.0 / 120.0);

                    var midSwap = sw.PageSwapProgressForTest;
                    var midOutOp = sw.PageTransitionOpacityForTest;
                    var midInOp = sw.ContentScrollOpacityForTest;
                    var midOutY = sw.PageTransitionShiftYForTest;
                    var midInY = sw.ContentScrollShiftYForTest;
                    var midPillY = sw.NavPillYForTest;
                    if (midSwap <= 0.32 || midSwap >= 0.85)
                        return (false, $"切页中点弹簧进度异常: swap={midSwap:F3}");
                    if (midOutOp <= 0.05 || midInOp <= 0.05)
                        return (false, $"中点双层交叉淡化存在空档: outOp={midOutOp:F3}, inOp={midInOp:F3}");
                    if (midOutY >= 0 || midInY <= 0)
                        return (false, $"向下切页应为旧页上移(<0)/新页自下入场(>0): outY={midOutY:F2}, inY={midInY:F2}");
                    if (midPillY <= 1.0 || midPillY >= 86.0)
                        return (false, $"侧栏弹簧胶囊未平滑过渡: navPillY={midPillY:F2}");

                    // 推进至完全静止（~1.0s），应自动清视觉层、归位并退订 CompositionTarget.Rendering
                    for (var i = 0; i < 120; i++)
                        sw.StepTransitionForTest(1.0 / 120.0);

                    if (sw.IsPageSwapTransitionActive || sw.HasOutgoingPageForTest || sw.IsTransitionRenderHookedForTest)
                        return (false, $"转场静止后未自动退订或清理视觉层: active={sw.IsPageSwapTransitionActive}, snap={sw.HasOutgoingPageForTest}, hooked={sw.IsTransitionRenderHookedForTest}");
                    if (Math.Abs(sw.ContentScrollOpacityForTest - 1.0) > 1e-6 || Math.Abs(sw.ContentScrollShiftYForTest) > 1e-6)
                        return (false, $"转场静止后主视口未归位: op={sw.ContentScrollOpacityForTest:F3}, y={sw.ContentScrollShiftYForTest:F3}");
                    if (Math.Abs(sw.NavPillYForTest - 86.0) > 0.3)
                        return (false, $"侧栏胶囊未停稳在 Tab 2 (86px): {sw.NavPillYForTest:F2}");

                    // 2) 向上切页（2 -> 0）：方向应反转（旧页下移 >0，新页自上入场 <0）
                    sw.SelectTabAnimatedForTest(0);
                    for (var i = 0; i < 9; i++)
                        sw.StepTransitionForTest(1.0 / 120.0);
                    if (sw.PageTransitionShiftYForTest <= 0 || sw.ContentScrollShiftYForTest >= 0)
                        return (false, $"向上切页方向未反转: outY={sw.PageTransitionShiftYForTest:F2}, inY={sw.ContentScrollShiftYForTest:F2}");

                    // 3) 转场中途快速连切（0 -> 4）：不叠加陈旧视觉层防重影，并平稳收敛到 Tab 4 (172px)
                    sw.SelectTabAnimatedForTest(4);
                    if (sw.HasOutgoingPageForTest || sw.VisiblePageCountForTest != 1)
                        return (false, "连切打断时不应叠加旧视觉层导致重影");
                    if (sw.PageSwapProgressForTest < 0.30)
                        return (false, $"无旧视觉层快切应从 0.32 立即淡入避免空档，实得 {sw.PageSwapProgressForTest:F3}");

                    for (var i = 0; i < 120; i++)
                        sw.StepTransitionForTest(1.0 / 120.0);
                    if (sw.IsPageSwapTransitionActive || sw.IsTransitionRenderHookedForTest || Math.Abs(sw.NavPillYForTest - 172.0) > 0.3)
                        return (false, $"连切后未平稳收敛到 Tab 4: active={sw.IsPageSwapTransitionActive}, hooked={sw.IsTransitionRenderHookedForTest}, pillY={sw.NavPillYForTest:F2}");

                    // 4) 转场中途切换全屏：立刻结束视觉层转场，避免旧尺寸位图残留
                    sw.SelectTabAnimatedForTest(1);
                    sw.SetFullScreenForTest(true, new Rect(0, 0, 1440, 900));
                    if (sw.IsPageSwapTransitionActive || sw.HasOutgoingPageForTest || Math.Abs(sw.ContentScrollOpacityForTest - 1.0) > 1e-6)
                        return (false, "切换全屏后未立刻清理进行中的切页视觉层");

                    return (true, "ok");
                }
                finally
                {
                    sw.Close();
                    Loc.SetLanguage(prevLang, notify: false);
                }
            });
        });

        Console.WriteLine($"V12FeaturesTests 汇总：{passed} 通过，{failed} 失败");
        return (passed, failed);
    }

    /// <summary>导出 v1.2.0 三项新特性的 2× DPI 离屏截图供人工目视验收。</summary>
    public static bool RenderScreenshots(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var (ok, detail) = RunSta(() =>
        {
            var prevLang = Loc.Current;
            try
            {
                // 1) 右侧后台听歌律动小球（深色岛 & 浅色岛）
                RenderMusicOrbShot(Path.Combine(outDir, "v12-music-orb-dark.png"), lightSurface: false);
                RenderMusicOrbShot(Path.Combine(outDir, "v12-music-orb-light.png"), lightSurface: true);

                // 2) SettingsWindow 模块页：5 账号含移出按钮 + 留存滑动条（中文）、移出 2 个显示恢复条（中文 & 英文）
                RenderModulesSettingsShot(Path.Combine(outDir, "v12-modules-5accts-zh.png"), UiLanguage.Zh, hiddenCount: 0);
                RenderModulesSettingsShot(Path.Combine(outDir, "v12-modules-hidden-zh.png"), UiLanguage.Zh, hiddenCount: 2);
                RenderModulesSettingsShot(Path.Combine(outDir, "v12-modules-hidden-en.png"), UiLanguage.En, hiddenCount: 2);
                RenderRichAccountsSettingsShot(Path.Combine(outDir, "v12-modules-4rich-zh.png"), fullScreen: false);
                RenderRichAccountsSettingsShot(Path.Combine(outDir, "v12-modules-fullscreen-zh.png"), fullScreen: true);
                RenderTrayMenuV121Shot(Path.Combine(outDir, "v12-tray-v121-zh.png"), UiLanguage.Zh);
                RenderTrayMenuV121Shot(Path.Combine(outDir, "v12-tray-v121-en.png"), UiLanguage.En);
                RenderIdleMusicPlayerShot(Path.Combine(outDir, "v12-idle-player-dark.png"), lightSurface: false);
                RenderIdleMusicPlayerShot(Path.Combine(outDir, "v12-idle-player-light.png"), lightSurface: true);
                return (true, "11 screenshots rendered");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
            }
        });

        Console.WriteLine(ok ? $"✓ v1.2.0 截图导出完成：{outDir} ({detail})" : $"✗ v1.2.0 截图导出失败：{detail}");
        return ok;
    }

    private static void RenderMusicOrbShot(string path, bool lightSurface)
    {
        var win = new IslandWindow();
        try
        {
            win.SetSurfaceThemeMode(lightSurface ? SurfaceThemeMode.Light : SurfaceThemeMode.Dark);
            win.SetLightSurfaceForTest(lightSurface, immediate: true);
            var agyAct = new IslandActivity
            {
                Id = "agy:live",
                ProviderId = AgyQuotaProvider.ProviderKey,
                Priority = ActivityPriority.Normal,
                Glyph = "\uE9D9",
                Title = "G4 Neon · XHigh",
                Subtitle = "G 5h 43% · 3h 2m (23:05)",
                AccentColor = Color.FromRgb(0x34, 0xC7, 0x59),
                WantsMainSlot = true,
            };
            win.SetActivityForTest(agyAct, agyRunningOverride: false, agyRunningCountOverride: 0);
            win.SetBackgroundMediaPulseForTest(
                playing: true,
                accent: Color.FromRgb(0xD8, 0xB0, 0x7A),
                spectrum: [0.90f, 0.42f, 0.54f, 0.40f, 0.68f, 0.28f]);
            StepFrames(win, 75);
            FlushDispatcher();

            var root = (FrameworkElement)win.Content;
            var w = win.Width > 0 ? win.Width : 880;
            var h = 96.0;
            root.Measure(new Size(w, win.Height > 0 ? win.Height : 200));
            root.Arrange(new Rect(0, 0, w, win.Height > 0 ? win.Height : 200));
            root.UpdateLayout();

            // 居中裁剪包含主胶囊 + 右侧 32×32 律动小球的干净画幅
            var cropW = 540;
            var cropH = (int)h;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var bg = lightSurface
                    ? new SolidColorBrush(Color.FromRgb(0x19, 0x1A, 0x1E))
                    : new SolidColorBrush(Color.FromRgb(0xF6, 0xF4, 0xEC));
                dc.DrawRectangle(bg, null, new Rect(0, 0, cropW, cropH));
                var vb = new VisualBrush(root)
                {
                    Stretch = Stretch.None,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect((w - cropW) / 2.0, 0, cropW, cropH),
                };
                dc.DrawRectangle(vb, null, new Rect(0, 0, cropW, cropH));
            }

            SaveVisualPng(dv, cropW, cropH, path);
        }
        finally
        {
            win.Close();
        }
    }

    private static void RenderModulesSettingsShot(string path, UiLanguage lang, int hiddenCount)
    {
        Loc.SetLanguage(lang, notify: false);
        var cfg = new AppConfig
        {
            IsReadOnly = true,
            Language = lang,
            ShelfEnabled = true,
            ClipboardRetention = ClipboardRetentionMode.FiveHours,
            FilesRetention = FilesRetentionMode.ClearOnExit,
        };
        var all = new List<(string Key, int Index, string Alias)>
        {
            ("k1", 1, lang == UiLanguage.Zh ? "主号" : "Main"),
            ("k2", 2, lang == UiLanguage.Zh ? "副号" : "Alt"),
            ("k3", 3, ""),
            ("k4", 4, lang == UiLanguage.Zh ? "工作" : "Work"),
            ("k5", 5, ""),
        };
        var visible = all.Take(Math.Max(0, all.Count - hiddenCount)).ToList();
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
            HotkeyLabel = _ => "Ctrl+Alt+I",
            SetHotkey = (_, c) => c,
            SubscribeHotkeyFired = _ => { },
            UnsubscribeHotkeyFired = _ => { },
            SetAutoStart = _ => true,
            AutoStartEnabled = () => true,
            SetStartMenu = _ => true,
            StartMenuRegistered = () => true,
            OpenConfigFolder = () => { },
            IsProviderEnabled = _ => true,
            GetAgyQuotaConnected = () => true,
            GetAgyAccountAliases = () => visible,
            SetAgyAccountAlias = (_, _) => { },
            GetHiddenAgyAccountCount = () => hiddenCount,
            Providers =
            [
                new("power", Loc.ProviderLabel("power", "Power"), _ => { }),
                new("volume", Loc.ProviderLabel("volume", "Volume"), _ => { }),
                new("usb", Loc.ProviderLabel("usb", "USB Drives"), _ => { }),
                new("network", Loc.ProviderLabel("network", "Network"), _ => { }),
            ],
        };

        var win = new SettingsWindow(bridge);
        try
        {
            win.SelectTabForTest(1);
            FlushDispatcher();
            var root = (FrameworkElement)win.Content;
            var w = (int)Math.Ceiling(win.Width);
            var h = (int)Math.Ceiling(win.Height);
            root.Measure(new Size(w, h));
            root.Arrange(new Rect(0, 0, w, h));
            root.UpdateLayout();

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x18, 0x1A, 0x20)), null, new Rect(0, 0, w + 40, h + 40));
                dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, new Rect(20, 20, w, h));
            }
            SaveVisualPng(dv, w + 40, h + 40, path);
        }
        finally
        {
            win.Close();
        }
    }

    private static void RenderRichAccountsSettingsShot(string path, bool fullScreen)
    {
        Loc.SetLanguage(UiLanguage.Zh, notify: false);
        var cfg = new AppConfig
        {
            IsReadOnly = true,
            Language = UiLanguage.Zh,
            ShelfEnabled = true,
            ClipboardRetention = fullScreen ? ClipboardRetentionMode.Custom : ClipboardRetentionMode.FiveHours,
            ClipboardCustomRetentionMinutes = 90,
            FilesRetention = fullScreen ? FilesRetentionMode.Custom : FilesRetentionMode.ClearOnExit,
            FilesCustomRetentionMinutes = 360,
        };
        var items = new List<AgySettingsAccountItem>
        {
            new("k1", 1, "主号", true, false, "G 5h 91% · C 5h 0%", 1_796_601_900_000L),
            new("k2", 2, "副号", false, false, "G 5h 98% · C 5h 100%", 1_796_600_900_000L),
            new("k3", 3, "", false, false, "G 7d 100%", 1_796_535_000_000L),
            new("k4", 4, "备号", false, !fullScreen, "G 5h 100% · C 5h 98%", 1_796_535_000_000L),
        };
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
            HotkeyLabel = _ => "Ctrl+Alt+I",
            SetHotkey = (_, c) => c,
            SubscribeHotkeyFired = _ => { },
            UnsubscribeHotkeyFired = _ => { },
            SetAutoStart = _ => true,
            AutoStartEnabled = () => true,
            SetStartMenu = _ => true,
            StartMenuRegistered = () => true,
            OpenConfigFolder = () => { },
            IsProviderEnabled = _ => true,
            GetAgyQuotaConnected = () => true,
            GetAgyAccountItems = () => items,
            SetAgyAccountAlias = (_, _) => { },
            GetHiddenAgyAccountCount = () => items.Count(x => x.IsHidden),
            Providers =
            [
                new("power", Loc.ProviderLabel("power", "Power"), _ => { }),
                new("volume", Loc.ProviderLabel("volume", "Volume"), _ => { }),
                new("usb", Loc.ProviderLabel("usb", "USB Drives"), _ => { }),
                new("network", Loc.ProviderLabel("network", "Network"), _ => { }),
            ],
        };

        var win = new SettingsWindow(bridge);
        try
        {
            win.SelectTabForTest(1);
            if (fullScreen)
                win.SetFullScreenForTest(true, new Rect(0, 0, 1440, 900));
            FlushDispatcher();

            var root = (FrameworkElement)win.Content;
            var w = (int)Math.Ceiling(win.Width);
            var h = (int)Math.Ceiling(win.Height);
            root.Measure(new Size(w, h));
            root.Arrange(new Rect(0, 0, w, h));
            root.UpdateLayout();

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                if (fullScreen)
                {
                    dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, new Rect(0, 0, w, h));
                }
                else
                {
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x18, 0x1A, 0x20)), null, new Rect(0, 0, w + 40, h + 40));
                    dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, new Rect(20, 20, w, h));
                }
            }
            SaveVisualPng(dv, fullScreen ? w : w + 40, fullScreen ? h : h + 40, path);
        }
        finally
        {
            win.Close();
        }
    }

    private static void RenderTrayMenuV121Shot(string path, UiLanguage lang)
    {
        Loc.SetLanguage(lang, notify: false);
        var cfg = new AppConfig { IsReadOnly = true, Language = lang, ShelfEnabled = true };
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
            HotkeyLabel = _ => "Ctrl+Alt+I",
            SetHotkey = (_, c) => c,
            SubscribeHotkeyFired = _ => { },
            UnsubscribeHotkeyFired = _ => { },
            SetAutoStart = _ => true,
            AutoStartEnabled = () => true,
            SetStartMenu = _ => true,
            StartMenuRegistered = () => true,
            OpenConfigFolder = () => { },
            IsProviderEnabled = _ => true,
        };
        var tray = new Shima.Tray.TrayMenuWindow(bridge);
        try
        {
            var size = tray.PrepareForRenderTest();
            var w = (int)Math.Ceiling(size.Width);
            var h = (int)Math.Ceiling(size.Height);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x18, 0x1A, 0x20)), null, new Rect(0, 0, w + 24, h + 24));
                dc.DrawRectangle(new VisualBrush(tray.RenderRoot) { Stretch = Stretch.None }, null, new Rect(12, 12, w, h));
            }
            SaveVisualPng(dv, w + 24, h + 24, path);
        }
        finally
        {
            tray.ForceDisposeClose();
        }
    }

    private static void RenderIdleMusicPlayerShot(string path, bool lightSurface)
    {
        var win = new IslandWindow();
        try
        {
            win.SetSurfaceThemeMode(lightSurface ? SurfaceThemeMode.Light : SurfaceThemeMode.Dark);
            win.SetLightSurfaceForTest(lightSurface, immediate: true);

            var sample = new RecentMediaItem[]
            {
                new()
                {
                    Title = "Colors (feat. Shion)",
                    Artist = "Kirara Magic / Shion",
                    Album = "Colors (feat. Shion)",
                    SourceAppId = "cloudmusic.exe",
                    SourceAppDisplayName = "NetEase Music",
                    PlayedAtUtc = new DateTimeOffset(2026, 12, 7, 0, 52, 0, TimeSpan.Zero),
                    AccentColorHex = "#DDB87D",
                    SourceTrackId = "ncm:1419449691",
                    LastPositionSeconds = 161,
                    DurationSeconds = 229,
                },
                new()
                {
                    Title = "In My Room (feat. KMNZ LIZ)",
                    Artist = "キツネDJ / KMNZ",
                    SourceAppId = "cloudmusic.exe",
                    SourceAppDisplayName = "NetEase Music",
                    PlayedAtUtc = new DateTimeOffset(2026, 12, 7, 0, 48, 0, TimeSpan.Zero),
                    AccentColorHex = "#D88D7A",
                    LastPositionSeconds = 85,
                    DurationSeconds = 212,
                },
            };

            win.RenderRecentMediaForTest(sample, new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero));
            StepFrames(win, 60);
            FlushDispatcher();

            var root = (FrameworkElement)win.Content;
            var w = win.Width > 0 ? win.Width : 880;
            var h = win.Height > 0 ? win.Height : 280;
            root.Measure(new Size(w, h));
            root.Arrange(new Rect(0, 0, w, h));
            root.UpdateLayout();

            var cropW = 480;
            var cropH = 220;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var bg = lightSurface
                    ? new SolidColorBrush(Color.FromRgb(0x19, 0x1A, 0x1E))
                    : new SolidColorBrush(Color.FromRgb(0xF6, 0xF4, 0xEC));
                dc.DrawRectangle(bg, null, new Rect(0, 0, cropW, cropH));
                var vb = new VisualBrush(root)
                {
                    Stretch = Stretch.None,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect((w - cropW) / 2.0, 0, cropW, cropH),
                };
                dc.DrawRectangle(vb, null, new Rect(0, 0, cropW, cropH));
            }
            SaveVisualPng(dv, cropW, cropH, path);
        }
        finally
        {
            win.Close();
        }
    }

    private static void SaveVisualPng(Visual visual, int widthDip, int heightDip, string path)
    {
        const double scale = 2.0;
        var rtb = new RenderTargetBitmap(
            (int)Math.Round(widthDip * scale),
            (int)Math.Round(heightDip * scale),
            96 * scale,
            96 * scale,
            PixelFormats.Pbgra32);
        rtb.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static (bool Ok, string Detail) RunSta(Func<(bool Ok, string Detail)> body)
    {
        (bool Ok, string Detail) result = (false, "STA 未返回");
        Exception? captured = null;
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
                result = body();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (captured is not null)
            return (false, $"{captured.GetType().Name}: {captured.Message}");
        return result;
    }

    private static void StepFrames(IslandWindow win, int frames)
    {
        for (var i = 0; i < frames; i++)
            win.StepRenderFrameForTest(1.0 / 60.0);
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new DispatcherOperationCallback(_ => { frame.Continue = false; return null; }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { }
    }
}
