using System.IO;
using System.Text.Json;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Shima.Providers;

namespace WeatherProbe;

internal static class ArchV2Tests
{
    private sealed class StubProvider(string id) : IIslandProvider
    {
        public string Id { get; } = id;
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public Action<IslandActivity?> Capture() => ActivityChanged!;
        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }

    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== Arch v2 核心架构与 Provider 里程碑自检（AtomicFile / AppConfig / Scheduler / Weather / Clock / Power）===");
        var pass = 0;
        var fail = 0;

        void RunCase(string name, Action body)
        {
            try
            {
                body();
                pass++;
                Console.WriteLine($"  ✓ {name}");
            }
            catch (Exception ex)
            {
                fail++;
                Console.WriteLine($"  ✗ {name} —— {ex.Message}");
            }
        }

        static void AssertTrue(bool cond, string message)
        {
            if (!cond) throw new InvalidOperationException(message);
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), $"shima-archv2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // 1. AtomicFile.WriteText & WriteJson
            RunCase("AtomicFile.WriteText 与 WriteJson 原子写入且无残留 .tmp", () =>
            {
                var nestedDir = Path.Combine(tempRoot, "nested");
                var textPath = Path.Combine(nestedDir, "sample.txt");

                AtomicFile.WriteText(textPath, "hello-v1");
                AtomicFile.WriteText(textPath, "hello-v2-中文");
                AssertTrue(File.ReadAllText(textPath) == "hello-v2-中文", "WriteText 覆盖失败");

                var jsonPath = Path.Combine(nestedDir, "sample.json");
                var opts = new JsonSerializerOptions { WriteIndented = true };
                AtomicFile.WriteJson(jsonPath, new Dictionary<string, int> { ["a"] = 42 }, opts);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(jsonPath), opts);
                AssertTrue(loaded is not null && loaded["a"] == 42, "WriteJson 序列化/回读失败");

                var leftovers = Directory.GetFiles(nestedDir, "*.tmp");
                AssertTrue(leftovers.Length == 0, $"存在残留临时文件: {leftovers.Length}");
            });

            // 2. AtomicFile.BackupCorrupt
            RunCase("AtomicFile.BackupCorrupt 首次创建 .corrupt，二次追加时间戳且不抛异常", () =>
            {
                var missing = Path.Combine(tempRoot, "missing.json");
                AssertTrue(AtomicFile.BackupCorrupt(missing) is null, "不存在文件应返回 null");
                AssertTrue(AtomicFile.BackupCorrupt("   ") is null, "空白路径应返回 null");

                var file = Path.Combine(tempRoot, "bad.json");
                File.WriteAllText(file, "{bad1");
                var b1 = AtomicFile.BackupCorrupt(file);
                AssertTrue(b1 == file + ".corrupt" && File.Exists(b1), $"首次备份路径异常: {b1}");

                File.WriteAllText(file, "{bad2");
                var b2 = AtomicFile.BackupCorrupt(file);
                AssertTrue(b1 is not null && b2 is not null && b2 != b1 && File.Exists(b2) && File.ReadAllText(b1) == "{bad1",
                    $"二次备份应使用时间戳且不覆盖首个备份: b1={b1}, b2={b2}");
            });

            // 3. AppConfig 新字段、SanitizeAgyAlias 与损坏配置备份
            RunCase("AppConfig AdaptiveLightSurface 默认开启、AgyAccountAliases 严格脱敏与原子持久化", () =>
            {
                var fresh = new AppConfig();
                AssertTrue(fresh.AdaptiveLightSurface, "AdaptiveLightSurface 默认应为 true");
                AssertTrue(fresh.AgyAccountAliases.Count == 0, "AgyAccountAliases 默认应为空");

                AssertTrue(AppConfig.SanitizeAgyAlias(null) == string.Empty, "null 应返回空");
                AssertTrue(AppConfig.SanitizeAgyAlias("   ") == string.Empty, "空白应返回空");
                AssertTrue(AppConfig.SanitizeAgyAlias("user@example.com") == string.Empty, "含 @ 邮箱必须被拒绝");
                AssertTrue(AppConfig.SanitizeAgyAlias("  Main  ") == "Main", "应去除首尾空白");
                AssertTrue(AppConfig.SanitizeAgyAlias("PrimaryAccount") == "Primar", "超过 6 字符应截断");
                AssertTrue(AppConfig.SanitizeAgyAlias("一二三四五六七八") == "一二三四五六", "中文应按最多 6 字截断");

                var cfgPath = Path.Combine(tempRoot, "cfg", "config.json");
                fresh.AdaptiveLightSurface = false;
                fresh.AgyAccountAliases = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["hash_ok"] = "  WorkAccount ",
                    ["hash_email"] = "leak@corp.test",
                    ["bad@key"] = "Main",
                    ["  "] = "Main",
                    ["hash_empty"] = "   ",
                    ["hash_zh"] = "主账号测试别名",
                };
                fresh.SaveToFile(cfgPath);

                var loaded = AppConfig.LoadFromFile(cfgPath);
                AssertTrue(!loaded.AdaptiveLightSurface, "AdaptiveLightSurface=false 未持久化");
                AssertTrue(loaded.AgyAccountAliases.Count == 2, $"应只保留 2 个有效别名，实际 {loaded.AgyAccountAliases.Count}");
                AssertTrue(loaded.AgyAccountAliases["hash_ok"] == "WorkAc", $"截断错误: {loaded.AgyAccountAliases["hash_ok"]}");
                AssertTrue(loaded.AgyAccountAliases["hash_zh"] == "主账号测试别", $"中文截断错误: {loaded.AgyAccountAliases["hash_zh"]}");

                // 损坏 JSON 应自动备份 .corrupt 并回落默认值
                File.WriteAllText(cfgPath, "{broken_json");
                var fallback = AppConfig.LoadFromFile(cfgPath);
                AssertTrue(fallback.AdaptiveLightSurface, "损坏回落后 AdaptiveLightSurface 应回到默认 true");
                AssertTrue(File.Exists(cfgPath + ".corrupt"), "损坏 config.json 未生成 .corrupt 备份");
            });

            // 4. SettingsBridge 新委托契约
            RunCase("SettingsBridge 自适应亮面与 AGY 别名委托默认回落及接线", () =>
            {
                var cfg = new AppConfig();
                var emptyBridge = new SettingsBridge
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
                };
                AssertTrue(emptyBridge.AdaptiveLightSurface, "未接线时 AdaptiveLightSurface 应默认 true");
                AssertTrue(emptyBridge.AgyAccountAliases.Count == 0, "未接线时 AgyAccountAliases 应为空");

                bool lightState = false;
                var updatedAlias = "";
                emptyBridge.GetAdaptiveLightSurface = () => lightState;
                emptyBridge.SetAdaptiveLightSurface = v => lightState = v;
                emptyBridge.GetAgyAccountAliases = () => [("k1", 1, "Main")];
                emptyBridge.SetAgyAccountAlias = (k, a) => updatedAlias = $"{k}:{a}";

                emptyBridge.ApplyAdaptiveLightSurface(true);
                emptyBridge.ApplyAgyAccountAlias("k1", "Work");
                AssertTrue(emptyBridge.AdaptiveLightSurface, "ApplyAdaptiveLightSurface 未生效");
                AssertTrue(emptyBridge.AgyAccountAliases.Count == 1 && emptyBridge.AgyAccountAliases[0].Alias == "Main", "AgyAccountAliases 读取异常");
                AssertTrue(updatedAlias == "k1:Work", $"ApplyAgyAccountAlias 异常: {updatedAlias}");
            });

            RunCase("Unregistered activity cannot overwrite a replacement, including a re-registered object", () =>
            {
                using var sched = new ActivityScheduler();
                var old = new StubProvider("media");
                var next = new StubProvider("media");
                sched.Register(old);
                var late = old.Capture();
                sched.Unregister(old);
                sched.Register(next);
                var fresh = new IslandActivity { Id = "new", ProviderId = "media", Title = "new" };
                next.Emit(fresh);
                late(fresh with { Title = "old" });
                AssertTrue(sched.Peek()?.Title == "new", "old event overwrote new");
                sched.Unregister(next);
                sched.Register(old);
                old.Emit(fresh);
                late(null);
                AssertTrue(sched.Peek()?.Title == "new", "late clear after re-register");
            });

            RunCase("Rain severity and remaining time follow the first wet episode", () =>
            {
                var t = new DateTime(2026, 12, 12, 10, 0, 0);
                PrecipSlot[] rain = [new(t, 0.2, 80), new(t.AddMinutes(15), 0, 0), new(t.AddMinutes(30), 2.3, 10)];
                var r = Weather.Read(rain, t.AddMinutes(14));
                AssertTrue(r.RainingNow && r.Duration.TotalMinutes == 1 && r.EpisodePeakMm == 0.2 && r.PeakMm == 2.3, "different rain episode or stale duration");
                AssertTrue(!Weather.Read(rain, t.AddMinutes(-1)).RainingNow, "future slot");
            });

            RunCase("Changing one retention never converts the other unlimited mode to 5 hours", () =>
            {
                var tmp = Directory.CreateTempSubdirectory("Shima-retention-");
                try
                {
                    var t = DateTime.UtcNow;
                    using var store = new ShelfStore(tmp.FullName, () => t);
                    var cfg = new AppConfig { ClipboardRetention = ClipboardRetentionMode.Never,
                        FilesRetention = FilesRetentionMode.ClearOnExit };
                    Shima.App.ApplyRetention(cfg, store);
                    store.AddText("sample");
                    store.AddFiles([Path.Combine(tmp.FullName, "example.txt")]);
                    t = t.AddHours(6);
                    cfg.FilesRetention = FilesRetentionMode.TwelveHours;
                    Shima.App.ApplyRetention(cfg, store);
                    cfg.FilesRetention = FilesRetentionMode.ClearOnExit;
                    cfg.ClipboardRetention = ClipboardRetentionMode.Custom;
                    cfg.ClipboardCustomRetentionMinutes = 720;
                    Shima.App.ApplyRetention(cfg, store);
                    AssertTrue(store.ClipboardCount == 1 && store.FilesCount == 1, "unrelated history removed");
                }
                finally { tmp.Delete(recursive: true); }
            });

            RunCase("A rejected wake must allow takeover during shutdown", () =>
            {
                var key = "Shima-Wake-" + Guid.NewGuid().ToString("N");
                using var first = SingleInstanceGuard.AcquireOrSignal(key, key + "-event");
                using var requested = new ManualResetEventSlim();
                first.StartListeningForAcceptance(() => { requested.Set(); return false; });
                var second = Task.Run(() =>
                {
                    using var next = SingleInstanceGuard.AcquireOrSignal(key, key + "-event", 1500);
                    return next.IsPrimaryInstance;
                });
                AssertTrue(requested.Wait(3000), "wake not delivered");
                Thread.Sleep(50);
                first.Dispose();
                AssertTrue(second.Wait(3000) && second.Result, "request incorrectly acknowledged");
            });

            // 5. ActivityScheduler.Unregister
            RunCase("ActivityScheduler.Unregister 解绑事件、清除活动/钉住状态并重仲裁", () =>
            {
                using var sched = new ActivityScheduler();
                var clock = new StubProvider("clock");
                var p1 = new StubProvider("p1");
                var changes = 0;
                sched.WinnerChanged += _ => changes++;

                sched.Register(clock);
                sched.Register(p1);

                clock.Emit(new IslandActivity { Id = "c1", ProviderId = "clock", Title = "10:00", Priority = ActivityPriority.Low });
                p1.Emit(new IslandActivity
                {
                    Id = "a1",
                    ProviderId = "p1",
                    Title = "P1 Active",
                    Priority = ActivityPriority.High,
                    AutoDismissAfter = TimeSpan.FromSeconds(30),
                    WantsMainSlot = true,
                });

                sched.Pin("p1", new IslandActivity { Id = "p1:peek", ProviderId = "p1", Title = "Peek", Priority = ActivityPriority.High });
                AssertTrue(sched.Peek()?.Id == "p1:peek", "Pin 后 Peek 应为 p1:peek");

                var removed = sched.Unregister(p1);
                AssertTrue(removed, "首次 Unregister 应返回 true");
                AssertTrue(!sched.Unregister(p1), "重复 Unregister 应返回 false");
                AssertTrue(sched.CurrentOf("p1") is null, "Unregister 后残留活动应被清除");
                AssertTrue(sched.Peek()?.Id == "c1", $"Unregister 应解除钉住并回落到 clock，实际 {sched.Peek()?.Id}");

                var countAfterUnregister = changes;
                p1.Emit(new IslandActivity { Id = "a2", ProviderId = "p1", Title = "Ghost", Priority = ActivityPriority.Critical });
                AssertTrue(changes == countAfterUnregister && sched.CurrentOf("p1") is null, "注销后不应再接收该 Provider 事件");
            });

            // 6. WeatherProvider 永不返回 null 的 Peek 与引导状态
            RunCase("WeatherProvider.Peek 在关闭/加载中/缺定位/不可用/有缓存时均返回有效卡片", () =>
            {
                var disabled = WeatherProvider.CreateDisabledPromptActivity();
                AssertTrue(disabled.Id == WeatherProvider.DisabledActivityId && WeatherProvider.IsSettingsPromptActivity(disabled),
                    "CreateDisabledPromptActivity 应返回设置引导卡片");

                using var wx = new WeatherProvider();
                AssertTrue(wx.Peek().Id == WeatherProvider.DisabledActivityId, "未启动时 Peek 应返回禁用提示");

                wx.SetIssueForTest(running: true, isFetching: true, locationRequired: false);
                AssertTrue(wx.Peek().Id == WeatherProvider.LoadingActivityId && !WeatherProvider.IsSettingsPromptActivity(wx.Peek()),
                    "拉取中应返回 loading 卡片");

                wx.SetIssueForTest(running: true, isFetching: false, locationRequired: true);
                AssertTrue(wx.Peek().Id == WeatherProvider.SetupRequiredActivityId && WeatherProvider.IsSettingsPromptActivity(wx.Peek()),
                    "缺定位应返回 setup 卡片");

                wx.SetIssueForTest(running: true, isFetching: false, locationRequired: false, reason: "Network error");
                var unavail = wx.Peek();
                AssertTrue(unavail.Id == WeatherProvider.UnavailableActivityId && unavail.Subtitle == "Network error",
                    "网络异常应返回 unavailable 卡片");

                var nowUtc = DateTime.UtcNow;
                wx.SetSnapshotForTest(
                    temperatureC: 18.4,
                    feelsC: 17.0,
                    weatherCode: 1,
                    hourlyTemps: [18, 19, 20, 19],
                    slots: [new PrecipSlot(nowUtc, 0, 10), new PrecipSlot(nowUtc.AddMinutes(15), 0, 10)],
                    outlookAtUtc: nowUtc);
                var live = wx.Peek();
                AssertTrue(live.Id == "weather:peek" && live.Title.Contains("18°") && !WeatherProvider.IsSettingsPromptActivity(live),
                    $"有缓存时应返回 weather:peek，实际 {live.Id} / {live.Title}");
                AssertTrue(wx.BuildPeek()?.Id == "weather:peek", "BuildPeek 应与 Peek 一致且非空");
            });

            RunCase("ClockProvider: 同步首帧、分钟对齐、改时、跨日、休眠恢复与停机", ClockTimingTests.Run);

            // 7. ClockProvider 整点状态机
            RunCase("ClockProvider.ShouldFireTopOfHour 启动不误报、自然跨整点单次触发、跨日有效", () =>
            {
                var tStartAtTop = new DateTime(2026, 12, 2, 10, 0, 5);
                AssertTrue(!ClockProvider.ShouldFireTopOfHour(null, tStartAtTop, out var b0) && b0 == new DateTime(2026, 12, 2, 10, 0, 0),
                    "启动落在 10:00:05 时绝不能立即触发整点事件");

                var prev0959 = new DateTime(2026, 12, 2, 9, 59, 55);
                AssertTrue(!ClockProvider.ShouldFireTopOfHour(null, prev0959, out var b09), "09:59 启动基线不应触发");
                AssertTrue(ClockProvider.ShouldFireTopOfHour(b09, new DateTime(2026, 12, 2, 10, 0, 2), out var b10)
                           && b10 == new DateTime(2026, 12, 2, 10, 0, 0),
                    "09:59 -> 10:00:02 应触发一次");
                AssertTrue(!ClockProvider.ShouldFireTopOfHour(b10, new DateTime(2026, 12, 2, 10, 0, 8), out _),
                    "同一整点 10:00:08 不得重复触发");
                AssertTrue(!ClockProvider.ShouldFireTopOfHour(b09, new DateTime(2026, 12, 2, 10, 0, 25), out _),
                    "超过 20 秒窗口不应补报");
                AssertTrue(!ClockProvider.ShouldFireTopOfHour(b09, new DateTime(2026, 12, 2, 10, 35, 0), out _),
                    "休眠唤醒落在 10:35 不应触发整点");
                AssertTrue(ClockProvider.ShouldFireTopOfHour(new DateTime(2026, 12, 2, 23, 0, 0), new DateTime(2026, 12, 3, 0, 0, 4), out var b00)
                           && b00 == new DateTime(2026, 12, 3, 0, 0, 0),
                    "23:59 -> 00:00 跨日整点应正常触发");
                AssertTrue(!ClockProvider.ShouldFireTopOfHour(b10, new DateTime(2026, 12, 2, 9, 0, 2), out _),
                    "系统时间回拨不应触发");
            });

            // 8. PowerProvider -10% 掉电与 80%/100% 充电里程碑
            RunCase("PowerProvider.BatteryMilestoneState 掉电滞回与单次充电 80%/100% 里程碑状态机", () =>
            {
                var sm = new PowerProvider.BatteryMilestoneState();

                // 启动在 85% 用电池：不触发
                AssertTrue(sm.Update(onAc: false, 85) == (null, null), "启动 85% 不应触发");
                // 85 -> 81 -> 80：触发 80
                AssertTrue(sm.Update(onAc: false, 81) == (null, null), "81% 不应触发");
                AssertTrue(sm.Update(onAc: false, 80) == (80, null), "81->80 应触发 80");
                // 抖动 80 -> 81 -> 80 -> 82 -> 80：滞回保护不重触发
                AssertTrue(sm.Update(onAc: false, 81) == (null, null), "抖动 81 不应触发");
                AssertTrue(sm.Update(onAc: false, 80) == (null, null), "抖动回落 80 不应重触发");
                AssertTrue(sm.Update(onAc: false, 82) == (null, null), "未过 83% 滞回线不应重武装");
                AssertTrue(sm.Update(onAc: false, 80) == (null, null), "82->80 不应重触发");

                // 插电充到 85%（超过 80+3 滞回），拔电再掉到 79%：重新触发 80
                AssertTrue(sm.Update(onAc: true, 82) == (null, null), "82% 插电不应触发 80 充电线");
                AssertTrue(sm.Update(onAc: true, 85) == (null, null), "85% 仅重武装下降里程碑，不触发充电 80");
                AssertTrue(sm.Update(onAc: false, 85) == (null, null), "拔电在 85% 不触发");
                AssertTrue(sm.Update(onAc: false, 79) == (80, null), "85->79 应重新触发 80");

                // 充电会话 80% 与 100%
                var chargeSm = new PowerProvider.BatteryMilestoneState();
                AssertTrue(chargeSm.Update(onAc: true, 100) == (null, null), "启动已在 100% 充电不误报");

                chargeSm.Reset();
                AssertTrue(chargeSm.Update(onAc: true, 78) == (null, null), "78% 启动不触发");
                AssertTrue(chargeSm.Update(onAc: true, 80) == (null, 80), "78->80 触发 80 充电阈值");
                AssertTrue(chargeSm.Update(onAc: true, 78) == (null, null), "未跌破 75% 不重置 80");
                AssertTrue(chargeSm.Update(onAc: true, 80) == (null, null), "78->80 不应重复触发 80");
                AssertTrue(chargeSm.Update(onAc: true, 74) == (null, null), "跌破 75% 重置 80");
                AssertTrue(chargeSm.Update(onAc: true, 80) == (null, 80), "跌破 75% 后再次充到 80 应触发");
                AssertTrue(chargeSm.Update(onAc: true, 100) == (null, 100), "充至 100 触发 100");
                AssertTrue(chargeSm.Update(onAc: true, 96) == (null, null), "未跌破 95% 不重置 100");
                AssertTrue(chargeSm.Update(onAc: true, 100) == (null, null), "96->100 不应重触发 100");
                AssertTrue(chargeSm.Update(onAc: true, 94) == (null, null), "跌破 95% 重置 100");
                AssertTrue(chargeSm.Update(onAc: true, 100) == (null, 100), "跌破 95% 后充至 100 应触发");
            });

            // 9. PowerProvider 端到端事件集成
            RunCase("PowerProvider 端到端 PollNowForTest 正确触发 BatteryDropMilestone 与 ChargeThresholdReached", () =>
            {
                var status = new NativeMethods.SYSTEM_POWER_STATUS
                {
                    ACLineStatus = 0,
                    BatteryFlag = 1,
                    BatteryLifePercent = 82,
                    BatteryLifeTime = 3600,
                };
                var drops = new List<int>();
                var charges = new List<int>();

                using var power = new PowerProvider(
                    airPods: null,
                    powerStatusReader: () => (true, status),
                    pollInterval: TimeSpan.FromHours(1));
                power.BatteryDropMilestone += m => drops.Add(m);
                power.ChargeThresholdReached += m => charges.Add(m);

                power.StartAsync().GetAwaiter().GetResult();
                AssertTrue(drops.Count == 0 && charges.Count == 0, "启动瞬间不应触发任何里程碑");

                status.BatteryLifePercent = 79;
                power.PollNowForTest();
                AssertTrue(drops.SequenceEqual([80]), $"82->79 应触发 [80]，实际 [{string.Join(',', drops)}]");

                status.ACLineStatus = 1;
                status.BatteryLifePercent = 78;
                power.PollNowForTest();
                status.BatteryLifePercent = 80;
                power.PollNowForTest();
                status.BatteryLifePercent = 100;
                power.PollNowForTest();
                AssertTrue(charges.SequenceEqual([80, 100]), $"应依次触发 [80,100]，实际 [{string.Join(',', charges)}]");

                power.Stop();
                status.ACLineStatus = 0;
                status.BatteryLifePercent = 70;
                power.PollNowForTest();
                AssertTrue(drops.Count == 1, "Stop 后不应再触发事件");
            });
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }

        Console.WriteLine($"ArchV2Tests 结果：{pass} 通过，{fail} 失败");
        return (pass, fail);
    }
}
