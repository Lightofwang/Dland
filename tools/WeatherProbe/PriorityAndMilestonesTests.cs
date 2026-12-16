using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace WeatherProbe;

internal static class PriorityAndMilestonesTests
{
    private sealed class StubProvider(string id) : IIslandProvider
    {
        public string Id => id;
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }

    public static bool Run()
    {
        Console.WriteLine("=== 主位权重 / 跳转防抖 / 额度 10% 提醒与遮挡延后计时自检 ===");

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

        // 1. 听歌（连续换歌词）+ AGY 运行（连续更新余量/倒计时/子代理数）交替推送：主位始终为 media，0 次跳变
        RunCase("权重与防抖: 听歌换歌词与 AGY 刷新交替推送，主位始终稳居音乐 0 次跳变", () =>
        {
            long nowMs = 1_000;
            using var scheduler = new ActivityScheduler(() => nowMs);
            var clock = new StubProvider("clock");
            var media = new StubProvider("media");
            var agy = new StubProvider(AgyQuotaProvider.ProviderKey);
            scheduler.Register(clock);
            scheduler.Register(media);
            scheduler.Register(agy);

            var winnerProviderHistory = new List<string?>();
            scheduler.WinnerChanged += set => winnerProviderHistory.Add(set.Main?.ProviderId);

            clock.Emit(new IslandActivity
            {
                Id = "clock:now",
                ProviderId = "clock",
                Priority = ActivityPriority.Low,
                Title = "19:40",
                Subtitle = "Mon",
            });
            media.Emit(new IslandActivity
            {
                Id = "media:current",
                ProviderId = "media",
                Priority = ActivityPriority.Normal,
                MainSlotWeight = IslandSlotWeights.MediaPlaying,
                Glyph = "\uE8D6",
                Title = "Track A",
                Subtitle = "Artist A",
                Lyric = "Lyric 0",
                IsPlaying = true,
                HasTransportControls = true,
                WantsMainSlot = true,
            });
            agy.Emit(new IslandActivity
            {
                Id = "agy-quota:peek",
                ProviderId = AgyQuotaProvider.ProviderKey,
                Priority = ActivityPriority.Normal,
                MainSlotWeight = IslandSlotWeights.BackgroundTask,
                Glyph = "\uE9D9",
                Title = "G4 Neon · XHigh",
                Subtitle = "G 5h 72% · 3h10m",
                WantsMainSlot = true,
            });

            var historyStart = winnerProviderHistory.Count;
            for (var i = 1; i <= 20; i++)
            {
                nowMs += 400;
                media.Emit(new IslandActivity
                {
                    Id = "media:current",
                    ProviderId = "media",
                    Priority = ActivityPriority.Normal,
                    MainSlotWeight = IslandSlotWeights.MediaPlaying,
                    Glyph = "\uE8D6",
                    Title = "Track A",
                    Subtitle = "Artist A",
                    Lyric = $"Lyric {i}",
                    IsPlaying = true,
                    HasTransportControls = true,
                    WantsMainSlot = true,
                });

                nowMs += 400;
                agy.Emit(new IslandActivity
                {
                    Id = "agy-quota:peek",
                    ProviderId = AgyQuotaProvider.ProviderKey,
                    Priority = ActivityPriority.Normal,
                    MainSlotWeight = IslandSlotWeights.BackgroundTask,
                    Glyph = "\uE9D9",
                    Title = i % 2 == 0 ? "G4 Neon · XHigh ×2" : "G4 Neon · XHigh",
                    Subtitle = $"G 5h {72 - i}% · {3 - (i / 15)}h{(60 - i):D2}m",
                    WantsMainSlot = true,
                });
            }

            var bounces = winnerProviderHistory.Skip(historyStart).Count(p => p != "media");
            var finalMain = scheduler.Peek()?.ProviderId;
            return (bounces == 0 && finalMain == "media", $"bounces={bounces}, finalMain={finalMain}");
        });

        // 2. 完整生命周期：时钟 -> AGY 启动 -> 音乐开播 -> 音乐暂停5s缓冲 -> 超时交给AGY -> AGY停机回时钟
        RunCase("生命周期: 时钟 → AGY → 听歌 → 暂停保持 → 超时交还 AGY → AGY 停机过防抖回时钟", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"shima-prio-life-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                var simNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                using var scheduler = new ActivityScheduler();
                var clock = new StubProvider("clock");
                var media = new StubProvider("media");
                var agy = new AgyQuotaProvider(dir, dir, clockMs: () => simNow);
                scheduler.Register(clock);
                scheduler.Register(media);
                scheduler.Register(agy);

                AgyPoolWindow Win(string bucket, string kind, double frac, long resetMs) =>
                    new(bucket, kind, frac, frac, resetMs, simNow - 1_000, false, AgyQuotaFormat.ClassifyTone(frac), 100, 1);

                AgyQuotaSnapshot MakeSnap(long ts, bool running)
                {
                    var g5 = Win("gemini-5h", "5h", 0.65, ts + 14_400_000);
                    var gw = Win("gemini-weekly", "weekly", 0.70, ts + 432_000_000);
                    var pools = new AgyPoolGroup[] { new("gemini", "Gemini", "Gemini", g5, gw) };
                    var accts = new AgyAccountQuota[] { new(1, "Account 1", true, pools, ts - 1_000, AccountKey: "k1") };
                    var runList = running
                        ? new AgyRunningConversation[] { new("c1", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "generating") }
                        : [];
                    return new AgyQuotaSnapshot(
                        Pools: pools,
                        LowestWindow: g5,
                        LowestPoolShortName: "Gemini",
                        OverallTone: AgyQuotaTone.Ok,
                        ActiveModelName: "Gemini 4 Neon (XHigh)",
                        ActiveModelShortName: "G4 Neon · XHigh",
                        TopModels: [],
                        LastQuotaSyncMs: ts - 1_000,
                        BuiltAtMs: ts,
                        HasQuotaData: true,
                        Running: runList,
                        Accounts: accts);
                }

                // 0) 时钟兜底
                clock.Emit(new IslandActivity
                {
                    Id = "clock:now",
                    ProviderId = "clock",
                    Priority = ActivityPriority.Low,
                    Title = "19:45",
                    Subtitle = "Mon",
                });
                var s0 = scheduler.Peek()?.ProviderId;

                // 1) AGY 启动（验证真 AgyQuotaProvider 发出 MainSlotWeight = BackgroundTask）
                _ = agy.EvaluateTransitionForTest(MakeSnap(simNow, running: false), simNow);
                _ = agy.EvaluateRunningDebounceForTest(rawRunning: true, simNow);
                var s1Act = scheduler.Peek();
                var s1Ok = s1Act?.ProviderId == AgyQuotaProvider.ProviderKey
                    && s1Act.Priority == ActivityPriority.Normal
                    && s1Act.MainSlotWeight == IslandSlotWeights.BackgroundTask;

                // 2) 音乐开播接管
                media.Emit(new IslandActivity
                {
                    Id = "media:current",
                    ProviderId = "media",
                    Priority = ActivityPriority.Normal,
                    MainSlotWeight = IslandSlotWeights.MediaPlaying,
                    Title = "Song 1",
                    IsPlaying = true,
                    WantsMainSlot = true,
                });
                var s2 = scheduler.Peek()?.ProviderId;

                // 3) 音乐暂停（250 > 200，暂时保持音乐）
                media.Emit(new IslandActivity
                {
                    Id = "media:current",
                    ProviderId = "media",
                    Priority = ActivityPriority.Normal,
                    MainSlotWeight = IslandSlotWeights.MediaPaused,
                    Title = "Song 1",
                    IsPlaying = false,
                    AutoDismissAfter = TimeSpan.FromMilliseconds(120),
                    WantsMainSlot = true,
                });
                var s3Immediate = scheduler.Peek()?.ProviderId;

                // 4) 暂停超时自动撤下，主位无缝交还 AGY
                Thread.Sleep(240);
                var s4AfterPause = scheduler.Peek()?.ProviderId;

                // 5) AGY 停机：4s 去抖内保持 AGY，过 4s 后回到时钟
                simNow += 1_000;
                _ = agy.EvaluateRunningDebounceForTest(rawRunning: false, simNow);
                var s5DuringDebounce = scheduler.Peek()?.ProviderId;

                simNow += 4_500;
                _ = agy.EvaluateRunningDebounceForTest(rawRunning: false, simNow);
                var s6AfterAgyStop = scheduler.Peek()?.ProviderId;

                var ok = s0 == "clock"
                    && s1Ok
                    && s2 == "media"
                    && s3Immediate == "media"
                    && s4AfterPause == AgyQuotaProvider.ProviderKey
                    && s5DuringDebounce == AgyQuotaProvider.ProviderKey
                    && s6AfterAgyStop == "clock";
                return (ok, $"s0={s0}, s1Ok={s1Ok}, s2={s2}, s3={s3Immediate}, s4={s4AfterPause}, s5={s5DuringDebounce}, s6={s6AfterAgyStop}");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        });

        // 3. 听歌期间 AGY 5h 回满（L4=400）临时借主位，到期无缝归还音乐且不乒乓
        RunCase("L4 借位: 听歌期间 AGY 5h 回满短暂借用主位，到期归还音乐不跳回 AGY 常驻", () =>
        {
            using var scheduler = new ActivityScheduler();
            var media = new StubProvider("media");
            var agy = new StubProvider(AgyQuotaProvider.ProviderKey);
            scheduler.Register(media);
            scheduler.Register(agy);

            media.Emit(new IslandActivity
            {
                Id = "media:current",
                ProviderId = "media",
                Priority = ActivityPriority.Normal,
                MainSlotWeight = IslandSlotWeights.MediaPlaying,
                Title = "Song A",
                IsPlaying = true,
                WantsMainSlot = true,
            });
            agy.Emit(new IslandActivity
            {
                Id = "agy-quota:peek",
                ProviderId = AgyQuotaProvider.ProviderKey,
                Priority = ActivityPriority.Normal,
                MainSlotWeight = IslandSlotWeights.BackgroundTask,
                Title = "G4 Neon",
                WantsMainSlot = true,
            });

            // 5h 回满临时借主位 (High -> 400)
            agy.Emit(new IslandActivity
            {
                Id = "agy-quota:refilled:gemini-5h:123",
                ProviderId = AgyQuotaProvider.ProviderKey,
                Priority = ActivityPriority.High,
                Title = "Gemini 5h quota refilled",
                AutoDismissAfter = TimeSpan.FromMilliseconds(120),
                WantsMainSlot = true,
            });
            var duringRefill = scheduler.Peek()?.Id;

            Thread.Sleep(240);
            var afterDismiss = scheduler.Peek()?.ProviderId;

            // 到期后 AGY 恢复发常驻活动 (200)，音乐 (300) 仍稳坐主位
            agy.Emit(new IslandActivity
            {
                Id = "agy-quota:peek",
                ProviderId = AgyQuotaProvider.ProviderKey,
                Priority = ActivityPriority.Normal,
                MainSlotWeight = IslandSlotWeights.BackgroundTask,
                Title = "G4 Neon",
                WantsMainSlot = true,
            });
            var afterAgyRestore = scheduler.Peek()?.ProviderId;

            var ok = duringRefill == "agy-quota:refilled:gemini-5h:123"
                && afterDismiss == "media"
                && afterAgyRestore == "media";
            return (ok, $"during={duringRefill}, afterDismiss={afterDismiss}, afterRestore={afterAgyRestore}");
        });

        // 4. 同权解耦与 2.5s 在位冷却防抖
        RunCase("同权解耦与冷却: 2.5s 内同权新事件不打断在位者，常规刷新不互抢，过冷却后显式跃迁可切", () =>
        {
            long nowMs = 0;
            using var scheduler = new ActivityScheduler(() => nowMs);
            var p1 = new StubProvider("p1");
            var p2 = new StubProvider("p2");
            scheduler.Register(p1);
            scheduler.Register(p2);

            p1.Emit(new IslandActivity { Id = "p1:e1", ProviderId = "p1", Priority = ActivityPriority.Normal, Title = "P1-1", WantsMainSlot = true });
            var at0 = scheduler.Peek()?.ProviderId;

            // 500ms < 2500ms：p2 新上线也受 2.5s 在位保护，不打断 p1
            nowMs = 500;
            p2.Emit(new IslandActivity { Id = "p2:e1", ProviderId = "p2", Priority = ActivityPriority.Normal, Title = "P2-1", WantsMainSlot = true });
            var at500 = scheduler.Peek()?.ProviderId;

            // 1500ms：各自刷新文本但同 Id -> p1 依然稳坐
            nowMs = 1_500;
            p2.Emit(new IslandActivity { Id = "p2:e1", ProviderId = "p2", Priority = ActivityPriority.Normal, Title = "P2-refresh", WantsMainSlot = true });
            p1.Emit(new IslandActivity { Id = "p1:e1", ProviderId = "p1", Priority = ActivityPriority.Normal, Title = "P1-refresh", WantsMainSlot = true });
            var at1500 = scheduler.Peek()?.ProviderId;

            // 2600ms >= 2500ms：p2 发生真正新事件跃迁 (新 Id)，单次平稳切到 p2
            nowMs = 2_600;
            p2.Emit(new IslandActivity { Id = "p2:e2", ProviderId = "p2", Priority = ActivityPriority.Normal, Title = "P2-2", WantsMainSlot = true });
            var at2600 = scheduler.Peek()?.ProviderId;

            // 5500ms：p1 仅同 Id 常规刷新，绝不抢回主位
            nowMs = 5_500;
            p1.Emit(new IslandActivity { Id = "p1:e1", ProviderId = "p1", Priority = ActivityPriority.Normal, Title = "P1-refresh2", WantsMainSlot = true });
            var at5500 = scheduler.Peek()?.ProviderId;

            // 5600ms：p1 显式声明 ReassertMainSlot，且 p2 已过 2.5s 冷却 -> 平稳切回 p1
            nowMs = 5_600;
            p1.Emit(new IslandActivity { Id = "p1:e1", ProviderId = "p1", Priority = ActivityPriority.Normal, Title = "P1-reassert", WantsMainSlot = true, ReassertMainSlot = true });
            var at5600 = scheduler.Peek()?.ProviderId;

            var ok = at0 == "p1" && at500 == "p1" && at1500 == "p1" && at2600 == "p2" && at5500 == "p2" && at5600 == "p1";
            return (ok, $"0={at0}, 500={at500}, 1500={at1500}, 2600={at2600}, 5500={at5500}, 5600={at5600}");
        });

        // 5. AgyQuotaProvider 掉 10% 全边界 + 多池覆盖 + 震荡抑制
        RunCase("AGY 掉 10% 全边界: 100→90 / 21→20 / 11→10 / 11→9 / 20.57→5.14 / 9→0 及非主模型池 3P 均准确触发", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"shima-prio-m-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                const long HourMs = 3_600_000L;
                const long DayMs = 24L * HourMs;
                long simNow = 1_796_640_000_000L;
                long cycleResetAt = simNow + (2 * HourMs);
                using var provider = new AgyQuotaProvider(dir, dir, clockMs: () => simNow);
                var milestones = new List<AgyMilestoneEvent>();
                provider.MilestoneTriggered += ev => milestones.Add(ev);

                AgyQuotaSnapshot BuildSnap(long now, double gemFrac, double tpFrac, long resetAt)
                {
                    var gw5 = new AgyPoolWindow("gemini-5h", "5h", gemFrac, gemFrac, resetAt, now - 500, false, AgyQuotaFormat.ClassifyTone(gemFrac), 100, 1);
                    var gww = new AgyPoolWindow("gemini-weekly", "weekly", 0.90, 0.90, cycleResetAt + (5 * DayMs), now - 500, false, AgyQuotaTone.Ok, 100, 1);
                    var tw5 = new AgyPoolWindow("3p-5h", "5h", tpFrac, tpFrac, resetAt, now - 500, false, AgyQuotaFormat.ClassifyTone(tpFrac), 50, 1);
                    var tww = new AgyPoolWindow("3p-weekly", "weekly", 0.90, 0.90, cycleResetAt + (5 * DayMs), now - 500, false, AgyQuotaTone.Ok, 50, 1);
                    var pools = new AgyPoolGroup[]
                    {
                        new("gemini", "Gemini", "Gemini", gw5, gww),
                        new("3p", "Claude", "3P", tw5, tww),
                    };
                    return new AgyQuotaSnapshot(
                        Pools: pools,
                        LowestWindow: gemFrac <= tpFrac ? gw5 : tw5,
                        LowestPoolShortName: gemFrac <= tpFrac ? "Gemini" : "3P",
                        OverallTone: AgyQuotaFormat.ClassifyTone(Math.Min(gemFrac, tpFrac)),
                        ActiveModelName: "Gemini 4 Neon (XHigh)",
                        ActiveModelShortName: "G4 Neon · XHigh",
                        TopModels: [],
                        LastQuotaSyncMs: now - 500,
                        BuiltAtMs: now,
                        HasQuotaData: true,
                        Accounts: [new(1, "Account 1", true, pools, now - 500, AccountKey: "acct-main")]);
                }

                // 5a) 100% -> 90% -> 91.5% -> 89% -> 21% -> 20% -> 11% -> 10% -> 9% -> 0%
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 1.0, 1.0, cycleResetAt), simNow);
                var atStart = milestones.Count;

                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.90, 1.0, cycleResetAt), simNow); // 100->90 => 90
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.915, 1.0, cycleResetAt), simNow); // bounce up => 0
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.89, 1.0, cycleResetAt), simNow); // 89 still bucket 9 => 0
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.21, 1.0, cycleResetAt), simNow); // 21 => bucket 3 => trigger 21
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.20, 1.0, cycleResetAt), simNow); // 21->20 => bucket 2 => trigger 20
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.11, 1.0, cycleResetAt), simNow); // 11 => still bucket 2 => 0
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.10, 1.0, cycleResetAt), simNow); // 11->10 => bucket 1 => trigger 10
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.09, 1.0, cycleResetAt), simNow); // 9 => still bucket 1 => 0
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.0, 1.0, cycleResetAt), simNow); // 9->0 => bucket 0 => trigger 0

                // 非主模型池 3P 从 95% 跌至 88% 也应触发
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.0, 0.95, cycleResetAt), simNow); // still 10
                simNow += 10_000;
                _ = provider.EvaluateTransitionForTest(BuildSnap(simNow, 0.0, 0.88, cycleResetAt), simNow); // 3P 10->9 => trigger 88

                var gemDrops = milestones.Where(m => m.PoolLabel == "Gemini 5h").Select(m => m.Percent).ToArray();
                var tpDrops = milestones.Where(m => m.PoolLabel == "Claude 5h").Select(m => m.Percent).ToArray();

                // 5b) 独立验证实机路径: 20.57% -> 5.14% 与 11% -> 9%（含 +2000ms resetTimeMs 抖动）均必触发
                using var jumpProv = new AgyQuotaProvider(dir, dir, clockMs: () => simNow);
                var jumpDrops = new List<int>();
                jumpProv.MilestoneTriggered += ev => { if (ev.Kind == AgyMilestoneKind.QuotaDrop10) jumpDrops.Add(ev.Percent); };

                var cycle1Reset = simNow + (2 * HourMs);
                _ = jumpProv.EvaluateTransitionForTest(BuildSnap(simNow, 0.2057, 1.0, cycle1Reset), simNow);
                simNow += 10_000;
                _ = jumpProv.EvaluateTransitionForTest(BuildSnap(simNow, 0.0514, 1.0, cycle1Reset + 1_500), simNow); // 20.57% -> 5.14% => 5
                simNow += 10_000;
                // 真正进入下一 5h 周期（+5h > 60s）
                var cycle2Reset = cycle1Reset + (5 * HourMs);
                _ = jumpProv.EvaluateTransitionForTest(BuildSnap(simNow, 1.0, 1.0, cycle2Reset), simNow);
                simNow += 10_000;
                _ = jumpProv.EvaluateTransitionForTest(BuildSnap(simNow, 0.11, 1.0, cycle2Reset), simNow);
                simNow += 10_000;
                _ = jumpProv.EvaluateTransitionForTest(BuildSnap(simNow, 0.09, 1.0, cycle2Reset + 2_000), simNow); // 11% -> 9% + 2s 抖动 => 9

                var ok = atStart == 0
                    && gemDrops.SequenceEqual([90, 21, 20, 10, 0])
                    && tpDrops.SequenceEqual([88])
                    && jumpDrops.SequenceEqual([5, 11, 9]);
                return (ok, $"gem=[{string.Join(",", gemDrops)}], tp=[{string.Join(",", tpDrops)}], jump=[{string.Join(",", jumpDrops)}]");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        });

        // 6. IslandWindow STA：收起态 AGY 不吞提醒 + 瞬时圆遮挡暂停计时器 + 45s 过期丢弃 + 小球解锁不冻歌词
        RunCase("IslandWindow STA: 收起 AGY 不屏蔽提醒、11→9 遮挡暂停横幅计时器、45s 过期丢弃、小球切回歌词持续更新", () =>
        {
            return RunSta(() =>
            {
                using var scheduler = new ActivityScheduler();
                var mediaProv = new StubProvider("media");
                var agyProv = new StubProvider(AgyQuotaProvider.ProviderKey);
                var powerProv = new StubProvider("power");
                scheduler.Register(mediaProv);
                scheduler.Register(agyProv);
                scheduler.Register(powerProv);

                var win = new IslandWindow();
                try
                {
                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    win.BindScheduler(scheduler);

                    var views = new List<IslandView>
                    {
                        new("\uE8D6", "Music", "media", () => null),
                        new("\uE83E", "Battery", "power", () => new IslandActivity
                        {
                            Id = "power:peek",
                            ProviderId = "power",
                            Priority = ActivityPriority.High,
                            Glyph = "\uE83E",
                            Title = "Battery 88%",
                            Subtitle = "On battery",
                            WantsMainSlot = true,
                        }),
                    };
                    win.BindViews(views);

                    // (a) 收起态 AGY 胶囊不抑制 QuotaDrop10 与 AltFiveHourReady；仅展开完整 AGY 卡片才抑制
                    agyProv.Emit(new IslandActivity
                    {
                        Id = "agy-quota:peek",
                        ProviderId = AgyQuotaProvider.ProviderKey,
                        Priority = ActivityPriority.Normal,
                        MainSlotWeight = IslandSlotWeights.BackgroundTask,
                        Glyph = "\uE9D9",
                        Title = "G4 Neon",
                        Subtitle = "G 5h 50%",
                        WantsMainSlot = true,
                    });
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 30);

                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.QuotaDrop10, "Main", "Gemini 5h", 50, null));
                    var pillAgyAllowsDrop = win.IsMilestoneBannerActive && win.MilestoneBannerText == Loc.Island.AgyQuotaDropMilestone("Gemini 5h", 50);
                    win.ExpireMilestoneBannerForTest();

                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.AltFiveHourReady, "Alt", "Gemini", 100, null));
                    var pillAgyAllowsAlt = win.IsMilestoneBannerActive && win.MilestoneBannerText == Loc.Island.AgyAltFiveHourReady("Alt");
                    win.ExpireMilestoneBannerForTest();
                    StepUntilSettled(win, 160);

                    // 展开完整 AGY 卡片 -> 抑制
                    win.RenderAgyQuotaSnapshotForTest(AgyQuotaProvider.CreateDemoSnapshot(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    StepFrames(win, 20);
                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.QuotaDrop10, "Main", "Gemini 5h", 40, null));
                    var cardAgySuppresses = win.IsAgyQuotaCardVisible && !win.IsMilestoneBannerActive;

                    // 退出 AGY 演示卡，确保回到收起态 Pill
                    win.ToggleExpanded();
                    StepUntilSettled(win, 160);
                    var backToPillAfterDemo = win.CurrentVisualState == IslandVisualState.Pill && !win.IsAgyQuotaCardVisible;

                    // (b) 11% -> 9% 同时触发 criticalHit 右侧瞬时圆与 QuotaDrop10 横幅：
                    //     瞬时圆在位期间横幅计时器保持未武装/暂停，瞬时圆撤下后才启动计时器并完整显现
                    win.MilestoneClockMsOverrideForTest = 10_000L;
                    mediaProv.Emit(new IslandActivity
                    {
                        Id = "media:current",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        MainSlotWeight = IslandSlotWeights.MediaPlaying,
                        Glyph = "\uE8D6",
                        Title = "Song Live",
                        Subtitle = "Artist",
                        Lyric = "Verse 1",
                        IsPlaying = true,
                        HasTransportControls = true,
                        WantsMainSlot = true,
                    });
                    agyProv.Emit(new IslandActivity
                    {
                        Id = "agy-quota:critical:gemini-5h:999",
                        ProviderId = AgyQuotaProvider.ProviderKey,
                        Priority = ActivityPriority.High,
                        Glyph = "\uE9D9",
                        Title = "Gemini 5h low",
                        Subtitle = "9%",
                        AutoDismissAfter = TimeSpan.FromMilliseconds(200),
                        WantsMainSlot = false,
                    });
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 40);

                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.QuotaDrop10, "Main", "Gemini 5h", 9, null));
                    StepFrames(win, 40);
                    var pausedWhileTransient = win.IsMilestoneBannerActive
                        && !win.IsMilestoneBannerTimerRunningForTest
                        && win.MilestoneSplitBannerHost.Opacity < 0.05;

                    Thread.Sleep(320);
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 60);
                    var revealedAfterTransient = win.IsMilestoneBannerActive
                        && win.IsMilestoneBannerTimerRunningForTest
                        && win.MilestoneSplitBannerHost.Opacity > 0.9
                        && win.MilestoneBannerText == Loc.Island.AgyQuotaDropMilestone("Gemini 5h", 9);

                    win.ExpireMilestoneBannerForTest();
                    StepUntilSettled(win, 160);

                    // (c) 遮挡超过 45s 后恢复：陈旧横幅自动丢弃不误弹
                    win.MilestoneClockMsOverrideForTest = 20_000L;
                    win.ToggleExpanded();
                    StepFrames(win, 20);
                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.QuotaDrop10, "Main", "Gemini 5h", 80, null));
                    var queuedWhileExpanded = win.IsMilestoneBannerActive && !win.IsMilestoneBannerTimerRunningForTest;

                    win.MilestoneClockMsOverrideForTest = 70_000L; // +50s > 45s
                    win.ToggleExpanded(); // 收回胶囊，露出时检查到已超时自动清除
                    StepFrames(win, 40);
                    var staleDiscarded = !win.IsMilestoneBannerActive && !win.IsMilestoneBannerTimerRunningForTest;
                    win.MilestoneClockMsOverrideForTest = null;

                    // (d) 锁定到非音乐视图后点击后台音乐小球切回音乐，后续新歌词实时刷新绝不冻结
                    win.SetPeekForTest(views[1]); // lock power
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 75);
                    var orbReady = win.IsMediaPulseOrbDisplayed;

                    win.ClickMediaPulseOrbForTest();
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 40);
                    var unlockedToMedia = win.LockedViewIdForTest is null
                        && scheduler.Peek()?.ProviderId == "media"
                        && (win.LyricA.Text == "Verse 1" || win.LyricB.Text == "Verse 1");

                    mediaProv.Emit(new IslandActivity
                    {
                        Id = "media:current",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        MainSlotWeight = IslandSlotWeights.MediaPlaying,
                        Glyph = "\uE8D6",
                        Title = "Song Live",
                        Subtitle = "Artist",
                        Lyric = "Verse 2 Updated",
                        IsPlaying = true,
                        HasTransportControls = true,
                        WantsMainSlot = true,
                    });
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 40);
                    var lyricNotFrozen = win.LyricA.Text == "Verse 2 Updated" || win.LyricB.Text == "Verse 2 Updated";

                    var ok = pillAgyAllowsDrop && pillAgyAllowsAlt && cardAgySuppresses
                        && backToPillAfterDemo
                        && pausedWhileTransient && revealedAfterTransient
                        && queuedWhileExpanded && staleDiscarded
                        && orbReady && unlockedToMedia && lyricNotFrozen;
                    return (ok, $"pillDrop={pillAgyAllowsDrop}, pillAlt={pillAgyAllowsAlt}, cardDnd={cardAgySuppresses}, pillBack={backToPillAfterDemo}, paused={pausedWhileTransient}, revealed={revealedAfterTransient}, expQ={queuedWhileExpanded}, staleDrop={staleDiscarded}, orb={orbReady}, unlk={unlockedToMedia}, lyric={lyricNotFrozen}");
                }
                finally
                {
                    win.Close();
                }
            });
        });

        Console.WriteLine();
        Console.WriteLine($"结果：{passed} 通过，{failed} 失败");
        return failed == 0;
    }

    private static void FlushUi(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void StepFrames(IslandWindow win, int frames, double dt = 0.016)
    {
        for (var i = 0; i < frames; i++)
            win.StepRenderFrameForTest(dt);
    }

    private static void StepUntilSettled(IslandWindow win, int maxFrames = 240, double dt = 0.016)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
            win.StepRenderFrameForTest(dt);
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
                else
                {
                    Application.Current.Resources["IconFont"] ??= new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    Application.Current.Resources["UiFont"] ??= new FontFamily("Microsoft YaHei UI, Segoe UI");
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
        if (!sta.Join(45_000))
            throw new TimeoutException("STA test thread timed out (45s)");
        if (error is not null)
            throw error;
        return result!;
    }
}
