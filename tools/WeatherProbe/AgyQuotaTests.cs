using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using Shima.Rendering;

namespace WeatherProbe;

public static class AgyQuotaTests
{
    private static void TestHostProbe(Action<string, bool, string> check)
    {
        long tick = 1;
        int pid = 1, scans = 0, wakes = 0;
        var exits = new List<Action>();
        var handles = new List<MemoryStream>();
        using var probe = new AgyUsageReader.HostProbe(
            () => { scans++; return (pid > 0, pid); },
            (_, exit) =>
            {
                exits.Add(exit);
                handles.Add(new MemoryStream());
                return handles[^1];
            },
            () => wakes++, () => tick);
        var first = probe.Check(false);
        tick += 14_999;
        var cached = probe.Check(false) && scans == 1;
        tick++;
        check("宿主阳性缓存到期重查，同 PID 沿用监听", first && cached && probe.Check(false)
            && scans == 2 && exits.Count == 1, $"scans={scans}");
        pid = 2;
        exits[0]();
        var otherAlive = probe.Check(false);
        exits[0]();
        check("其它宿主仍活跃，旧回调不会误撤卡", otherAlive && wakes == 1 && exits.Count == 2
            && !handles[0].CanWrite, $"wakes={wakes}");
        pid = 0;
        exits[1]();
        var stopped = !probe.Check(false);
        pid = 3;
        check("最后宿主退出即失效，WAL 绕过离线与在线缓存",
            stopped && wakes == 2 && !probe.Check(false) && probe.Check(true)
            && probe.Check(true) && scans == 6 && exits.Count == 3, $"scans={scans}");
        probe.Dispose();
        exits[2]();
        check("停止后不再响应退出通知", !probe.Check(true) && wakes == 2 && !handles[2].CanWrite, $"wakes={wakes}");

        scans = 0;
        using var fallback = new AgyUsageReader.HostProbe(
            () => (++scans == 1, 1), (_, _) => null, () => wakes++, () => tick);
        check("监听失败退回每轮检查", fallback.Check(false) && !fallback.Check(false) && scans == 2, $"scans={scans}");

        scans = 0;
        using var concurrent = new AgyUsageReader.HostProbe(
            () => { scans++; return (true, 1); }, (_, _) => new MemoryStream(), null, () => tick);
        Parallel.For(0, 32, i => concurrent.Check(false));
        check("并发宿主探测共用快照", scans == 1, $"scans={scans}");
    }

    public static bool Run()
    {
        Console.WriteLine("=== AGY Quota v2 本地数据引擎 / 活动环 / 多账号卡片自检（零网络 / 零凭据 / winsqlite3 / 隐私校验）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        const long BaseNow = 1_795_760_000_000L;
        const long HourMs = 3_600_000L;
        const long DayMs = 86_400_000L;

        // ---- 1. 多账号解析 + 多周期按最大 lastAt 去重 + timeline 顺序稳定性 ----
        var multiAccountJson = $$"""
        [
          {
            "id": "bob.private@corp.test::gemini-5h",
            "resetTimeMs": {{BaseNow + 9 * HourMs}},
            "active": true,
            "lastAt": {{BaseNow - 6 * HourMs}},
            "checkpoints": [
              { "atMs": {{BaseNow - 6 * HourMs}}, "fraction": 0.40, "observedTokens": 100, "observedRequests": 1 }
            ]
          },
          {
            "id": "bob.private@corp.test::gemini-5h",
            "resetTimeMs": {{BaseNow - 2 * HourMs}},
            "active": true,
            "lastAt": {{BaseNow - 3 * HourMs}},
            "checkpoints": [
              { "atMs": {{BaseNow - 3 * HourMs}}, "fraction": 0.49, "observedTokens": 200, "observedRequests": 2 }
            ]
          },
          {
            "id": "bob.private@corp.test::gemini-weekly",
            "resetTimeMs": {{BaseNow + 3 * DayMs + 13 * HourMs}},
            "active": true,
            "lastAt": {{BaseNow - 3 * HourMs}},
            "checkpoints": [
              { "atMs": {{BaseNow - 3 * HourMs}}, "fraction": 0.11, "observedTokens": 800, "observedRequests": 8 }
            ]
          },
          {
            "id": "alice.secret@example.com::gemini-5h",
            "resetTimeMs": {{BaseNow + 8 * HourMs}},
            "active": true,
            "lastAt": {{BaseNow - 3 * HourMs}},
            "checkpoints": [
              { "atMs": {{BaseNow - 3 * HourMs}}, "fraction": 0.005291, "observedTokens": 36758880, "observedRequests": 194 }
            ]
          },
          {
            "id": "alice.secret@example.com::gemini-5h",
            "resetTimeMs": {{BaseNow + 4 * HourMs + 27 * 60_000}},
            "active": true,
            "lastAt": {{BaseNow - 60_000}},
            "checkpoints": [
              { "atMs": {{BaseNow - 180_000}}, "fraction": 0.61, "observedTokens": 14000000, "observedRequests": 80 },
              { "atMs": {{BaseNow - 90_000}}, "fraction": 0.589, "observedTokens": 14949719, "observedRequests": 90 }
            ]
          },
          {
            "id": "alice.secret@example.com::gemini-weekly",
            "resetTimeMs": {{BaseNow + 6 * DayMs + 7 * HourMs}},
            "active": true,
            "lastAt": {{BaseNow - 60_000}},
            "checkpoints": [
              { "atMs": {{BaseNow - 90_000}}, "fraction": 0.6266, "observedTokens": 52453732, "observedRequests": 289 }
            ]
          },
          {
            "id": "alice.secret@example.com::3p-5h",
            "resetTimeMs": {{BaseNow + HourMs + 5 * 60_000}},
            "active": true,
            "lastAt": {{BaseNow - 60_000}},
            "checkpoints": [
              { "atMs": {{BaseNow - 600_000}}, "fraction": 0.0, "observedTokens": 425203, "observedRequests": 7 }
            ]
          },
          {
            "id": "alice.secret@example.com::3p-weekly",
            "resetTimeMs": {{BaseNow + 5 * DayMs}},
            "active": true,
            "lastAt": {{BaseNow - 60_000}},
            "checkpoints": [
              { "atMs": {{BaseNow - 600_000}}, "fraction": 0.5, "observedTokens": 425203, "observedRequests": 7 }
            ]
          }
        ]
        """;

        var timelineJson = """
        [
          { "email": "bob.private@corp.test", "sinceMs": 1000 },
          { "email": "alice.secret@example.com", "sinceMs": 5000 }
        ]
        """;

        var snap2 = AgyQuotaParser.ParseQuotaSamples(multiAccountJson, timelineJson, BaseNow);
        var acct1 = snap2.Accounts.ElementAtOrDefault(0);
        var acct2 = snap2.Accounts.ElementAtOrDefault(1);
        var acct1Gem5h = acct1?.Pools.FirstOrDefault(p => p.Key == "gemini")?.Window5h;
        Check("多账号解析：按账号与桶取最大 lastAt、timeline 最新为活跃、1-based 稳定排序且备号过期归位 Ready",
            snap2.HasQuotaData
            && snap2.Accounts.Count == 2
            && acct1 is { Index: 1, Label: "Account 1", IsActive: false }
            && acct2 is { Index: 2, Label: "Account 2", IsActive: true }
            && acct1Gem5h is { IsReset: true, EffectiveFraction: 1.0, RawFraction: 0.49, Tone: AgyQuotaTone.Ok }
            && snap2.Pools.Count == 2
            && snap2.Pools[0].Key == "gemini"
            && snap2.Pools[1].Key == "3p"
            && snap2.Pools[0].Window5h is { } g5
            && Math.Abs(g5.EffectiveFraction - 0.589) < 1e-6
            && g5.ObservedRequests == 90
            && snap2.LowestWindow is { BucketId: "3p-5h", EffectiveFraction: 0.0, Tone: AgyQuotaTone.Critical }
            && snap2.LowestPoolShortName == "3P"
            && snap2.OverallTone == AgyQuotaTone.Critical,
            $"accts={snap2.Accounts.Count}, a1=({acct1?.Index},{acct1?.Label},{acct1?.IsActive},{acct1Gem5h?.IsReset}/{acct1Gem5h?.RawFraction}), a2=({acct2?.Index},{acct2?.Label},{acct2?.IsActive}), gem5h={snap2.Pools.FirstOrDefault()?.Window5h?.EffectiveFraction}");

        // 切回旧号时，Account 1/2 索引顺序保持稳定（按首次 sinceMs 升序），仅 IsActive 切换
        var timelineSwitchBackJson = """
        [
          { "email": "bob.private@corp.test", "sinceMs": 1000 },
          { "email": "alice.secret@example.com", "sinceMs": 5000 },
          { "email": "bob.private@corp.test", "sinceMs": 9000 }
        ]
        """;
        var snapSwitchBack = AgyQuotaParser.ParseQuotaSamples(multiAccountJson, timelineSwitchBackJson, BaseNow);
        Check("账号来回切换后 1-based 索引保持稳定且 IsActive 与顶层 Pools 跟随 timeline 最新项",
            snapSwitchBack.Accounts.Count == 2
            && snapSwitchBack.Accounts[0] is { Index: 1, Label: "Account 1", IsActive: true }
            && snapSwitchBack.Accounts[1] is { Index: 2, Label: "Account 2", IsActive: false }
            && snapSwitchBack.Pools.Count == 1
            && snapSwitchBack.Pools[0].Window5h is { IsReset: true, EffectiveFraction: 1.0 },
            $"a1={snapSwitchBack.Accounts.ElementAtOrDefault(0)?.IsActive}, a2={snapSwitchBack.Accounts.ElementAtOrDefault(1)?.IsActive}, pools={snapSwitchBack.Pools.Count}");

        // ---- 1b. 换号登出间隙产生的无前缀过渡样本不得变成第 3 个幽灵账号 ----
        var withOrphanJson = $$"""
        [
          {
            "id": "bob.private@corp.test::gemini-5h",
            "resetTimeMs": {{BaseNow + (2L * HourMs)}},
            "active": true,
            "lastAt": {{BaseNow - 10_000}},
            "checkpoints": [{ "atMs": {{BaseNow - 10_000}}, "fraction": 0.65, "observedTokens": 500, "observedRequests": 1 }]
          },
          {
            "id": "alice.secret@example.com::gemini-5h",
            "resetTimeMs": {{BaseNow + (3L * HourMs)}},
            "active": true,
            "lastAt": {{BaseNow - 5_000}},
            "checkpoints": [{ "atMs": {{BaseNow - 5_000}}, "fraction": 0.85, "observedTokens": 800, "observedRequests": 2 }]
          },
          {
            "id": "gemini-weekly",
            "resetTimeMs": {{BaseNow + (4L * DayMs)}},
            "active": true,
            "lastAt": {{BaseNow - 2_000}},
            "checkpoints": [{ "atMs": {{BaseNow - 2_000}}, "fraction": 0.40, "observedTokens": 0, "observedRequests": 0 }]
          },
          {
            "id": "3p-weekly",
            "resetTimeMs": {{BaseNow + (5L * DayMs)}},
            "active": true,
            "lastAt": {{BaseNow - 2_000}},
            "checkpoints": [{ "atMs": {{BaseNow - 2_000}}, "fraction": 0.0, "observedTokens": 0, "observedRequests": 0 }]
          }
        ]
        """;
        var snapNoOrphan = AgyQuotaParser.ParseQuotaSamples(withOrphanJson, timelineJson, BaseNow);
        var legacyUnscopedOnlyJson = $$"""
        [
          {
            "id": "gemini-5h",
            "resetTimeMs": {{BaseNow + (2L * HourMs)}},
            "active": true,
            "lastAt": {{BaseNow - 2_000}},
            "checkpoints": [{ "atMs": {{BaseNow - 2_000}}, "fraction": 0.72, "observedTokens": 300, "observedRequests": 1 }]
          }
        ]
        """;
        var snapLegacyUnscoped = AgyQuotaParser.ParseQuotaSamples(legacyUnscopedOnlyJson, null, BaseNow);
        Check("存在真实账号时自动过滤换号间隙无前缀样本（不生成第 3 幽灵号），纯旧版无前缀文件仍向后兼容",
            snapNoOrphan.Accounts.Count == 2
            && snapNoOrphan.Accounts[0].Label == "Account 1"
            && snapNoOrphan.Accounts[1].Label == "Account 2"
            && snapLegacyUnscoped.Accounts.Count == 1
            && snapLegacyUnscoped.HasQuotaData,
            $"filteredAccts={snapNoOrphan.Accounts.Count}, legacyAccts={snapLegacyUnscoped.Accounts.Count}");

        // ---- 2. 邮箱隐私零泄露校验 ----
        var leaked2 = FindAnyEmailLeak(snap2, peek: null, ["alice", "bob", "example.com", "corp.test"]);
        Check("AgyQuotaSnapshot（含 Accounts/Pools/Running）零邮箱字符串与 '@' 泄露",
            leaked2 is null,
            $"泄露命中: {leaked2}");

        // ---- 2b. 顶层实时 fraction 优先于旧 checkpoint（捕获 < 0.5% 的细微额度消耗）----
        var subHalfPctJson = $$"""
        [
          {
            "id": "acct@example.com::gemini-5h",
            "resetTimeMs": {{BaseNow + 3 * HourMs}},
            "active": true,
            "lastAt": {{BaseNow - 1_000}},
            "fraction": 0.586,
            "checkpoints": [
              { "atMs": {{BaseNow - 20_000}}, "fraction": 0.589, "observedTokens": 5000, "observedRequests": 5 }
            ]
          }
        ]
        """;
        var snapSubHalf = AgyQuotaParser.ParseQuotaSamples(subHalfPctJson, null, BaseNow);
        Check("顶层实时 fraction（lastAt >= checkpoint.atMs）优先于旧 checkpoint，即时体现 <0.5% 变化",
            snapSubHalf.Pools.Count == 1
            && snapSubHalf.Pools[0].Window5h is { } subW
            && Math.Abs(subW.EffectiveFraction - 0.586) < 1e-6
            && subW.ObservedRequests == 5,
            $"eff={snapSubHalf.Pools.FirstOrDefault()?.Window5h?.EffectiveFraction}, reqs={snapSubHalf.Pools.FirstOrDefault()?.Window5h?.ObservedRequests}");

        // ---- 3. resetTimeMs <= now 自动归位 100% + Ready 与已同步后不误判重置 ----
        var resetJson = $$"""
        [
          {
            "id": "acct@example.com::gemini-5h",
            "resetTimeMs": {{BaseNow - 60_000}},
            "active": true,
            "lastAt": {{BaseNow - 120_000}},
            "checkpoints": [
              { "atMs": {{BaseNow - 120_000}}, "fraction": 0.12, "observedTokens": 5000, "observedRequests": 5 }
            ]
          },
          {
            "id": "acct@example.com::3p-5h",
            "resetTimeMs": {{BaseNow - 60_000}},
            "active": true,
            "lastAt": {{BaseNow - 10_000}},
            "checkpoints": [
              { "atMs": {{BaseNow - 10_000}}, "fraction": 0.20, "observedTokens": 2000, "observedRequests": 2 }
            ]
          }
        ]
        """;
        var resetSnap = AgyQuotaParser.ParseQuotaSamples(resetJson, null, BaseNow);
        var gemReset = resetSnap.Pools.FirstOrDefault(p => p.Key == "gemini")?.Window5h;
        var tpNotReset = resetSnap.Pools.FirstOrDefault(p => p.Key == "3p")?.Window5h;
        Check("过期 resetTimeMs（采样早于重置）归位 100% + IsReset=true + 格式化为 Ready；重置后采样不误归位",
            gemReset is { IsReset: true, EffectiveFraction: 1.0, RawFraction: 0.12, Tone: AgyQuotaTone.Ok }
            && AgyQuotaFormat.FormatCountdown(gemReset.ResetTimeMs, BaseNow, gemReset.IsReset) == "Ready"
            && tpNotReset is { IsReset: false, EffectiveFraction: 0.20, Tone: AgyQuotaTone.Warning },
            $"gem={gemReset?.IsReset}/{gemReset?.EffectiveFraction}/{AgyQuotaFormat.FormatCountdown(gemReset?.ResetTimeMs, BaseNow, gemReset?.IsReset ?? false)}, 3p={tpNotReset?.IsReset}/{tpNotReset?.EffectiveFraction}");

        // ---- 4. 3 池（含 Argon）排序 + 最低桶 5h 同值优先 tie-break ----
        var threePoolJson = $$"""
        [
          {
            "id": "u@test.local::argon-5h",
            "resetTimeMs": {{BaseNow + 2 * HourMs}},
            "active": true,
            "lastAt": {{BaseNow - 1000}},
            "checkpoints": [{ "atMs": {{BaseNow - 1000}}, "fraction": 0.75, "observedTokens": 100, "observedRequests": 1 }]
          },
          {
            "id": "u@test.local::3p-weekly",
            "resetTimeMs": {{BaseNow + 4 * DayMs}},
            "active": true,
            "lastAt": {{BaseNow - 1000}},
            "checkpoints": [{ "atMs": {{BaseNow - 1000}}, "fraction": 0.20, "observedTokens": 500, "observedRequests": 3 }]
          },
          {
            "id": "u@test.local::gemini-weekly",
            "resetTimeMs": {{BaseNow + 6 * DayMs}},
            "active": true,
            "lastAt": {{BaseNow - 1000}},
            "checkpoints": [{ "atMs": {{BaseNow - 1000}}, "fraction": 0.20, "observedTokens": 900, "observedRequests": 9 }]
          },
          {
            "id": "u@test.local::3p-5h",
            "resetTimeMs": {{BaseNow + 3 * HourMs}},
            "active": true,
            "lastAt": {{BaseNow - 1000}},
            "checkpoints": [{ "atMs": {{BaseNow - 1000}}, "fraction": 0.20, "observedTokens": 400, "observedRequests": 2 }]
          }
        ]
        """;
        var snap3 = AgyQuotaParser.ParseQuotaSamples(threePoolJson, null, BaseNow);
        Check("三池（Gemini / 3P / Argon）顺序正确且最低桶同值时 5h 优先于 weekly",
            snap3.Pools.Count == 3
            && snap3.Pools[0] is { Key: "gemini", DisplayName: "Gemini", ShortName: "Gemini" }
            && snap3.Pools[1] is { Key: "3p", DisplayName: "Claude", ShortName: "3P" }
            && snap3.Pools[2] is { Key: "argon", DisplayName: "Argon", ShortName: "Argon" }
            && snap3.LowestWindow is { BucketId: "3p-5h", WindowKind: "5h" }
            && snap3.LowestPoolShortName == "3P",
            $"order=[{string.Join(",", snap3.Pools.Select(p => p.Key))}], lowest={snap3.LowestWindow?.BucketId}");

        // ---- 5. 格式化工具与模型短名 / 池分类 ----
        Check("AgyQuotaFormat 百分比、倒计时(含 Ready)、同步相对时间与 Token 格式化精确匹配规格",
            AgyQuotaFormat.FormatPercent(0.589) == "58.9%"
            && AgyQuotaFormat.FormatPercent(0.0) == "0%"
            && AgyQuotaFormat.FormatPercent(1.0) == "100%"
            && AgyQuotaFormat.FormatPercent(0.5) == "50%"
            && AgyQuotaFormat.FormatCompactPercent(0.589) == "59%"
            && AgyQuotaFormat.FormatCompactPercent(0.0) == "0%"
            && AgyQuotaFormat.FormatCompactPercent(1.0) == "100%"
            && AgyQuotaFormat.FormatCountdown(BaseNow + 6 * DayMs + 7 * HourMs, BaseNow, false) == "6d 7h"
            && AgyQuotaFormat.FormatCountdown(BaseNow + 4 * HourMs + 27 * 60_000, BaseNow, false) == "4h 27m"
            && AgyQuotaFormat.FormatCountdown(BaseNow + 15 * 60_000, BaseNow, false) == "15m"
            && AgyQuotaFormat.FormatCountdown(BaseNow - 1000, BaseNow, false) == ""
            && AgyQuotaFormat.FormatCountdown(null, BaseNow, false) == ""
            && AgyQuotaFormat.FormatCountdown(BaseNow - 1000, BaseNow, true) == "Ready"
            && AgyQuotaFormat.FormatRelativeSync(BaseNow - 20_000, BaseNow) == "Just now"
            && AgyQuotaFormat.FormatRelativeSync(BaseNow - 120_000, BaseNow) == "2m ago"
            && AgyQuotaFormat.FormatRelativeSync(BaseNow - 3_600_000, BaseNow) == "1h ago"
            && AgyQuotaFormat.FormatRelativeSync(BaseNow - 86_400_000, BaseNow) == "1d ago"
            && AgyQuotaFormat.FormatRelativeSync(null, BaseNow) == "Not synced"
            && AgyQuotaFormat.FormatTokens(107_669_456) == "108M"
            && AgyQuotaFormat.FormatTokens(24_600_000) == "24.6M"
            && AgyQuotaFormat.FormatTokens(425_203) == "425K"
            && AgyQuotaFormat.FormatTokens(8_200) == "8.2K"
            && AgyQuotaFormat.FormatTokens(512) == "512",
            "格式化输出与预期不符");

        Check("ShortenModelName 与 ClassifyModelPool 覆盖全系模型名",
            AgyQuotaFormat.ShortenModelName("Gemini 4 Hydrogen (High)") == "G4 Hydrogen · High"
            && AgyQuotaFormat.ShortenModelName("Gemini 3.8 Flash (High)") == "G3.8 Flash · High"
            && AgyQuotaFormat.ShortenModelName("Claude Sonnet 5.5 (Medium)") == "Sonnet 5.5 · Med"
            && AgyQuotaFormat.ShortenModelName("Claude Opus 5.5 (High)") == "Opus 5.5 · High"
            && AgyQuotaFormat.ShortenModelName("GPT-OSS 120B (Medium)") == "GPT-OSS 120B"
            && AgyQuotaFormat.ShortenModelName("gemini-3.8-flash-tiered") == "G3.8 Flash · Tiered"
            && AgyQuotaFormat.ClassifyModelPool("Argon 1.0") == "argon"
            && AgyQuotaFormat.ClassifyModelPool("Claude Sonnet 5.5 (Medium)") == "3p"
            && AgyQuotaFormat.ClassifyModelPool("GPT-OSS 120B (Medium)") == "3p"
            && AgyQuotaFormat.ClassifyModelPool("Gemini 4 Neon (XHigh)") == "gemini",
            $"slug={AgyQuotaFormat.ShortenModelName("gemini-3.8-flash-tiered")}");

        // ---- 6. 多会话标题格式化（AgyQuotaProvider.FormatRunningTitle）----
        {
            var neon = new AgyRunningConversation("c1", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "generating");
            var neon2 = new AgyRunningConversation("c2", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "tool");
            var neonHigh = new AgyRunningConversation("c2b", "Gemini 4 Neon (High)", "G4 Neon · High", "gemini", "generating");
            var opus = new AgyRunningConversation("c3", "Claude Opus 5.5 (High)", "Opus 5.5 · High", "3p", "generating");
            var sonnet = new AgyRunningConversation("c4", "Claude Sonnet 5.5 (Medium)", "Sonnet 5.5 · Med", "3p", "tool");
            var hydro = new AgyRunningConversation("c5", "Gemini 4 Hydrogen (High)", "G4 Hydrogen · High", "gemini", "generating");

            var tSingle = AgyQuotaProvider.FormatRunningTitle([neon], "Fallback");
            var tSame2 = AgyQuotaProvider.FormatRunningTitle([neon, neon2], "Fallback");
            var tTwo = AgyQuotaProvider.FormatRunningTitle([neon, opus], "Fallback");
            var tTwoCount = AgyQuotaProvider.FormatRunningTitle([neon, neon2, opus], "Fallback");
            var tSameBase = AgyQuotaProvider.FormatRunningTitle([neon, neonHigh], "Fallback");
            var tThree = AgyQuotaProvider.FormatRunningTitle([neon, opus, sonnet], "Fallback");
            var tFour = AgyQuotaProvider.FormatRunningTitle([neon, opus, sonnet, hydro], "Fallback");
            var tIdleModel = AgyQuotaProvider.FormatRunningTitle([], "G4 Neon · XHigh");
            var tIdleNone = AgyQuotaProvider.FormatRunningTitle([], null);

            Check("多会话胶囊标题格式化：单模型 / 同模型×2 / 2 异模型 / 3+ 异模型 / 同名不同档 / 空闲回落",
                tSingle == "G4 Neon · XHigh"
                && tSame2 == "G4 Neon · XHigh ×2"
                && tTwo == "G4 Neon + Opus 5.5"
                && tTwoCount == "G4 Neon ×2 + Opus 5.5"
                && tSameBase == "G4 Neon · XHigh + G4 Neon · High"
                && tThree == "G4 Neon + Opus 5.5 +1"
                && tFour == "G4 Neon + Opus 5.5 +2"
                && tIdleModel == "G4 Neon · XHigh"
                && tIdleNone == "AGY Quota",
                $"single='{tSingle}', same2='{tSame2}', two='{tTwo}', twoCnt='{tTwoCount}', sameBase='{tSameBase}', three='{tThree}', four='{tFour}', idle='{tIdleModel}'/'{tIdleNone}'");
        }

        // ---- 7. 池隔离与多池并发选择（BuildPeek）----
        {
            var dummyDir = Path.Combine(Path.GetTempPath(), $"shima-pool-iso-{Guid.NewGuid():N}");
            using var isoProvider = new AgyQuotaProvider(dummyDir, dummyDir, () => BaseNow);

            AgyQuotaSnapshot BuildPoolTestSnap(
                double gem5h,
                double gemWeekly,
                double tp5h,
                double tpWeekly,
                double? argon5h,
                string? activeModel,
                IReadOnlyList<AgyRunningConversation> running)
            {
                var pools = new List<AgyPoolGroup>
                {
                    new(
                        "gemini", "Gemini", "Gemini",
                        new AgyPoolWindow("gemini-5h", "5h", gem5h, gem5h, BaseNow + 4 * HourMs, BaseNow - 10_000, false, AgyQuotaFormat.ClassifyTone(gem5h), 1000, 2),
                        new AgyPoolWindow("gemini-weekly", "weekly", gemWeekly, gemWeekly, BaseNow + 6 * DayMs, BaseNow - 10_000, false, AgyQuotaFormat.ClassifyTone(gemWeekly), 5000, 10)),
                    new(
                        "3p", "Claude", "3P",
                        new AgyPoolWindow("3p-5h", "5h", tp5h, tp5h, BaseNow + 2 * HourMs, BaseNow - 10_000, false, AgyQuotaFormat.ClassifyTone(tp5h), 500, 1),
                        new AgyPoolWindow("3p-weekly", "weekly", tpWeekly, tpWeekly, BaseNow + 5 * DayMs, BaseNow - 10_000, false, AgyQuotaFormat.ClassifyTone(tpWeekly), 2000, 4)),
                };
                if (argon5h is { } a5)
                {
                    pools.Add(new AgyPoolGroup(
                        "argon", "Argon", "Argon",
                        new AgyPoolWindow("argon-5h", "5h", a5, a5, BaseNow + HourMs, BaseNow - 10_000, false, AgyQuotaFormat.ClassifyTone(a5), 100, 1),
                        null));
                }

                return new AgyQuotaSnapshot(
                    Pools: pools,
                    LowestWindow: pools[1].Window5h,
                    LowestPoolShortName: "3P",
                    OverallTone: AgyQuotaTone.Warning,
                    ActiveModelName: activeModel,
                    ActiveModelShortName: activeModel is null ? null : AgyQuotaFormat.ShortenModelName(activeModel),
                    TopModels: [],
                    LastQuotaSyncMs: BaseNow - 10_000,
                    BuiltAtMs: BaseNow,
                    HasQuotaData: true,
                    Running: running,
                    Accounts: [new AgyAccountQuota(1, "Account 1", true, pools, BaseNow - 10_000)]);
            }

            var runGem = new AgyRunningConversation("g1", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "generating");
            var run3p = new AgyRunningConversation("c1", "Claude Opus 5.5 (High)", "Opus 5.5 · High", "3p", "generating");

            // (a) 池隔离：Gemini 运行（5h 72% 绿），3P 5h 处于 20% 警告 -> 胶囊不得变黄，必须用 Gemini 绿色与 G 5h 前缀
            _ = isoProvider.EvaluateTransitionForTest(
                BuildPoolTestSnap(gem5h: 0.72, gemWeekly: 0.80, tp5h: 0.20, tpWeekly: 0.50, argon5h: 0.05, activeModel: "Gemini 4 Neon (XHigh)", running: [runGem]),
                BaseNow);
            var peekGemOnly = isoProvider.BuildPeek();
            Check("池隔离：Gemini 运行而 3P 5h=20% 警告时，胶囊保持绿色且取 Gemini 窗口（G 5h）",
                peekGemOnly is { Title: "G4 Neon · XHigh" }
                && peekGemOnly.Progress is { } pGem && Math.Abs(pGem - 0.72) < 1e-6
                && peekGemOnly.AccentColor == Color.FromRgb(0x34, 0xC7, 0x59)
                && peekGemOnly.Subtitle is not null
                && peekGemOnly.Subtitle.StartsWith("G 5h 72%", StringComparison.Ordinal),
                $"title='{peekGemOnly?.Title}', sub='{peekGemOnly?.Subtitle}', prog={peekGemOnly?.Progress}, color={peekGemOnly?.AccentColor}");

            // (b) 多池并发：Gemini (72%) + 3P (20%) 同跑，而未运行的 Argon 5% 临界 -> 仅在运行池间取最紧的 3P 5h 20% 黄色，忽略未运行的 Argon
            _ = isoProvider.EvaluateTransitionForTest(
                BuildPoolTestSnap(gem5h: 0.72, gemWeekly: 0.80, tp5h: 0.20, tpWeekly: 0.50, argon5h: 0.05, activeModel: "Gemini 4 Neon (XHigh)", running: [runGem, run3p]),
                BaseNow);
            var peekBoth3pTight = isoProvider.BuildPeek();

            // 反向验证：Gemini (18%) + 3P (60%) 同跑 -> 取 G 5h 18% 黄色
            _ = isoProvider.EvaluateTransitionForTest(
                BuildPoolTestSnap(gem5h: 0.18, gemWeekly: 0.80, tp5h: 0.60, tpWeekly: 0.50, argon5h: 0.05, activeModel: "Claude Opus 5.5 (High)", running: [runGem, run3p]),
                BaseNow);
            var peekBothGemTight = isoProvider.BuildPeek();

            // (c) 空闲回落：无运行会话时回落到 ActiveModelName 所属池（3P），无 ActiveModel 时回落全局最紧池（Argon）
            _ = isoProvider.EvaluateTransitionForTest(
                BuildPoolTestSnap(gem5h: 0.18, gemWeekly: 0.80, tp5h: 0.60, tpWeekly: 0.50, argon5h: 0.05, activeModel: "Claude Opus 5.5 (High)", running: []),
                BaseNow);
            var peekIdleActive = isoProvider.BuildPeek();

            _ = isoProvider.EvaluateTransitionForTest(
                BuildPoolTestSnap(gem5h: 0.72, gemWeekly: 0.80, tp5h: 0.60, tpWeekly: 0.50, argon5h: 0.05, activeModel: null, running: []),
                BaseNow);
            var peekIdleGlobal = isoProvider.BuildPeek();

            Check("多池并发仅在运行池间取最紧窗口（G 5h / 3P 5h），空闲回落至活跃模型所属池或全局最紧池",
                peekBoth3pTight is { Title: "G4 Neon + Opus 5.5" }
                && peekBoth3pTight.Subtitle is not null && peekBoth3pTight.Subtitle.StartsWith("3P 5h 20%", StringComparison.Ordinal)
                && peekBoth3pTight.AccentColor == Color.FromRgb(0xFF, 0xD6, 0x0A)
                && peekBothGemTight is { Title: "G4 Neon + Opus 5.5" }
                && peekBothGemTight.Subtitle is not null && peekBothGemTight.Subtitle.StartsWith("G 5h 18%", StringComparison.Ordinal)
                && peekBothGemTight.AccentColor == Color.FromRgb(0xFF, 0xD6, 0x0A)
                && peekIdleActive is { Title: "Opus 5.5 · High" }
                && peekIdleActive.Subtitle is not null && peekIdleActive.Subtitle.StartsWith("3P 7d 50%", StringComparison.Ordinal)
                && peekIdleActive.AccentColor == Color.FromRgb(0x34, 0xC7, 0x59)
                && peekIdleGlobal is { Title: "AGY Quota" }
                && peekIdleGlobal.Subtitle is not null && peekIdleGlobal.Subtitle.StartsWith("Argon 5h 5%", StringComparison.Ordinal)
                && peekIdleGlobal.AccentColor == Color.FromRgb(0xFF, 0x45, 0x3A),
                $"both3p='{peekBoth3pTight?.Title}|{peekBoth3pTight?.Subtitle}', bothGem='{peekBothGemTight?.Title}|{peekBothGemTight?.Subtitle}', idleAct='{peekIdleActive?.Title}|{peekIdleActive?.Subtitle}', idleGlob='{peekIdleGlobal?.Title}|{peekIdleGlobal?.Subtitle}'");
        }

        // ---- 8. Stop 防抖状态机（running -> stopped 保持 4s；stopped -> running 立即生效）----
        {
            var debDir = Path.Combine(Path.GetTempPath(), $"shima-debounce-{Guid.NewGuid():N}");
            using var debProvider = new AgyQuotaProvider(debDir, debDir, () => BaseNow);
            var snapshotFired = 0;
            debProvider.SnapshotChanged += _ => snapshotFired++;

            var s0 = debProvider.IsRunning;                                                // initial false
            var s1 = debProvider.EvaluateRunningDebounceForTest(true, BaseNow);            // immediate true (fire #1)
            var s2 = debProvider.EvaluateRunningDebounceForTest(false, BaseNow + 1_000);   // stop starts -> still true
            var s3 = debProvider.EvaluateRunningDebounceForTest(false, BaseNow + 4_999);   // 3999ms elapsed -> still true
            var s4 = debProvider.EvaluateRunningDebounceForTest(true, BaseNow + 4_999);    // resumed before 4s -> cancels hold
            var s5 = debProvider.EvaluateRunningDebounceForTest(false, BaseNow + 5_000);   // new stop starts at +5000 -> still true
            var s6 = debProvider.EvaluateRunningDebounceForTest(false, BaseNow + 8_999);   // 3999ms elapsed -> still true
            var s7 = debProvider.EvaluateRunningDebounceForTest(false, BaseNow + 9_000);   // 4000ms elapsed -> clears false (fire #2)
            var s8 = debProvider.EvaluateRunningDebounceForTest(true, BaseNow + 9_010);    // stopped->running immediate true (fire #3)

            Check("停止防抖：stopped->running 立即翻转，running->stopped 保持满 4s 才清除并触发 SnapshotChanged",
                !s0 && s1 && s2 && s3 && s4 && s5 && s6 && !s7 && s8 && debProvider.IsRunning && snapshotFired == 3,
                $"seq=[{s0},{s1},{s2},{s3},{s4},{s5},{s6},{s7},{s8}], isRun={debProvider.IsRunning}, fires={snapshotFired}");
        }

        // ---- 9. Protobuf wire 解码（packed stepIndices / varint stepIndices / field 19 回落 / 损坏容错）----
        var packedGenBytes = BuildGenerationProtobuf(
            modelName21: "Gemini 4 Neon (XHigh)",
            modelName19: "fallback-ignored",
            inputTokens: 120_000,
            cacheReadTokens: 800_000,
            outputTokens: 4_500,
            requestId: "req-packed-001",
            executionId: "exec-1",
            stepIndices: [3, 5, 130],
            packedSteps: true);

        var decodedPacked = AgyUsageReader.DecodeGeneration(packedGenBytes, rowIdx: 7);
        Check("Protobuf wire 解码支持 packed stepIndices、field 21 优先、usage token 与 request_id",
            decodedPacked is { ModelName: "Gemini 4 Neon (XHigh)", RequestId: "req-packed-001", ExecutionId: "exec-1" }
            && decodedPacked.InputTokens == 120_000
            && decodedPacked.CacheReadTokens == 800_000
            && decodedPacked.OutputTokens == 4_500
            && decodedPacked.StepIndices.SequenceEqual([3, 5, 130]),
            $"decoded={decodedPacked}");

        var varintGenBytes = BuildGenerationProtobuf(
            modelName21: null,
            modelName19: "Claude Sonnet 5.5 (Medium)",
            inputTokens: 10_000,
            cacheReadTokens: 20_000,
            outputTokens: 1_500,
            requestId: null,
            executionId: "exec-2",
            stepIndices: [1, 2],
            packedSteps: false);
        var decodedVarint = AgyUsageReader.DecodeGeneration(varintGenBytes, rowIdx: 2);
        var stepMetaBytes = BuildStepMetadataProtobuf(seconds: BaseNow / 1000L, nanos: 456_000_000);
        var decodedStepMs = AgyUsageReader.DecodeStepCreatedMs(stepMetaBytes);
        var corruptDecoded = AgyUsageReader.DecodeGeneration([0x0A, 0x7F, 0x01], rowIdx: 0);

        Check("Protobuf 解码支持非打包 varint stepIndices、field 19 回落、Timestamp 毫秒与截断容错",
            decodedVarint is { ModelName: "Claude Sonnet 5.5 (Medium)", RequestId: "", ExecutionId: "exec-2" }
            && decodedVarint.StepIndices.SequenceEqual([1, 2])
            && decodedStepMs == (BaseNow / 1000L) * 1000L + 456
            && corruptDecoded is null,
            $"varint={decodedVarint?.ModelName}, stepMs={decodedStepMs}, corrupt={corruptDecoded is not null}");

        // ---- 10. winsqlite3.dll 真实临时 DB 读写 + WAL 运行态检测四条件全覆盖 ----
        var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-agy-test-{Guid.NewGuid():N}");
        try
        {
            var convDir = Path.Combine(tmpDir, "conversations");
            var pluginDir = Path.Combine(tmpDir, "plugin_data");
            Directory.CreateDirectory(convDir);
            Directory.CreateDirectory(pluginDir);

            var dbPath = Path.Combine(convDir, "conv-a.db");
            var tsRecent = BaseNow - 60_000;
            var tsMid = BaseNow - 3 * HourMs;
            var tsOld = BaseNow - 10 * DayMs;

            var created = CreateTempSqliteConversationDb(
                dbPath,
                genRows:
                [
                    (0, BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 100_000, 400_000, 5_000, "dup-req", "ex1", [10], packedSteps: true)),
                    (1, BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 100_000, 400_000, 5_000, "dup-req", "ex1", [10], packedSteps: true)),
                    (2, BuildGenerationProtobuf("Claude Sonnet 5.5 (Medium)", null, 50_000, 150_000, 2_000, "req-2", "ex1", [11], packedSteps: false)),
                    (3, BuildGenerationProtobuf("Gemini 3.8 Flash (High)", null, 999_000, 0, 1_000, "req-old", "ex1", [12], packedSteps: true)),
                ],
                stepRows:
                [
                    (10, BuildStepMetadataProtobuf(tsRecent / 1000L, 0), 3),
                    (11, BuildStepMetadataProtobuf(tsMid / 1000L, 0), 3),
                    (12, BuildStepMetadataProtobuf(tsOld / 1000L, 0), 3),
                ]);

            File.WriteAllText(Path.Combine(convDir, "corrupt.db"), "not-a-sqlite-file");

            var reader = new AgyUsageReader(() => true);
            var summary1 = reader.ReadUsage(convDir, BaseNow);
            var summary2 = reader.ReadUsage(convDir, BaseNow);

            Check("winsqlite3.dll 往返读取、request_id 去重、7天过滤、缓存命中与损坏 DB 容错",
                created
                && summary1.ActiveModelName == "Gemini 4 Neon (XHigh)"
                && summary1.ActiveModelShortName == "G4 Neon · XHigh"
                && summary1.TopModels.Count == 2
                && summary1.TopModels[0] is { ModelName: "Gemini 4 Neon (XHigh)", Requests: 1, TotalTokens: 505_000, IsActive: true }
                && summary1.TopModels[1] is { ModelName: "Claude Sonnet 5.5 (Medium)", Requests: 1, TotalTokens: 202_000, IsActive: false }
                && summary1.RunningConversations.Count == 0
                && summary2.CacheHits >= 1
                && summary2.ScannedDatabases == 0,
                $"created={created}, active={summary1.ActiveModelName}, count={summary1.TopModels.Count}, run={summary1.RunningConversations.Count}, hits={summary2.CacheHits}, scan2={summary2.ScannedDatabases}");

            // ---- 10b. 真实 SQLite WAL 运行态四条件全覆盖 ----
            var runDir = Path.Combine(tmpDir, "run-detect");
            Directory.CreateDirectory(runDir);
            var runNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var runNowUtc = DateTimeOffset.FromUnixTimeMilliseconds(runNow).UtcDateTime;

            // (1) Stale status 2 / 6 / 7 with wal == 0 (no wal or 0-byte wal) -> NOT running
            var stale2Path = Path.Combine(runDir, "stale-status2.db");
            var stale6Path = Path.Combine(runDir, "stale-status6.db");
            var stale7Path = Path.Combine(runDir, "stale-status7.db");
            var s2Ok = CreateTempSqliteConversationDb(
                stale2Path,
                [(0, BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 10_000, 0, 500, "r-s2", "ex", [1], true))],
                [(1, BuildStepMetadataProtobuf(runNow / 1000L, 0), 2)]);
            File.WriteAllBytes(stale2Path + "-wal", []); // 0-byte WAL
            File.SetLastWriteTimeUtc(stale2Path + "-wal", runNowUtc.AddSeconds(-5));

            var s6Ok = CreateTempSqliteConversationDb(
                stale6Path,
                [(0, BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 10_000, 0, 500, "r-s6", "ex", [1], true))],
                [(1, BuildStepMetadataProtobuf(runNow / 1000L, 0), 6)]);
            var s7Ok = CreateTempSqliteConversationDb(
                stale7Path,
                [(0, BuildGenerationProtobuf("Claude Opus 5.5 (High)", null, 10_000, 0, 500, "r-s7", "ex", [1], true))],
                [(1, BuildStepMetadataProtobuf(runNow / 1000L, 0), 7)]);

            var runReader = new AgyUsageReader(() => true);
            var staleSum = runReader.ReadUsage(runDir, runNow);
            Check("运行检测 (a): 残留 status 2/6/7 且 wal=0 绝不误报运行",
                s2Ok && s6Ok && s7Ok && staleSum.RunningConversations.Count == 0,
                $"created=({s2Ok},{s6Ok},{s7Ok}), running={staleSum.RunningConversations.Count}");

            // (2) Fresh wal > 0 (<=90s) + last step status = 8 (generating) & status = 2 (tool) + status = 6/7 (not running) + host alive
            var genDbPath = Path.Combine(runDir, "live-gen.db");
            var toolDbPath = Path.Combine(runDir, "live-tool.db");
            var errWalDbPath = Path.Combine(runDir, "live-err-wal.db");
            var oldWalDbPath = Path.Combine(runDir, "old-wal.db");

            using var genWriter = OpenLiveWalConversationDb(
                genDbPath,
                [(0, BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 40_000, 100_000, 2_000, "r-gen", "ex", [1], true))],
                [(1, BuildStepMetadataProtobuf(runNow / 1000L, 0), 3), (2, BuildStepMetadataProtobuf(runNow / 1000L, 0), 8)]);

            using var toolWriter = OpenLiveWalConversationDb(
                toolDbPath,
                [(0, BuildGenerationProtobuf("Claude Opus 5.5 (High)", null, 20_000, 80_000, 1_000, "r-tool", "ex", [1], true))],
                [(1, BuildStepMetadataProtobuf(runNow / 1000L, 0), 2)]);

            using var errWalWriter = OpenLiveWalConversationDb(
                errWalDbPath,
                [(0, BuildGenerationProtobuf("Claude Sonnet 5.5 (Medium)", null, 5_000, 0, 100, "r-err", "ex", [1], true))],
                [(1, BuildStepMetadataProtobuf(runNow / 1000L, 0), 6)]);

            using var oldWalWriter = OpenLiveWalConversationDb(
                oldWalDbPath,
                [(0, BuildGenerationProtobuf("Gemini 4 Hydrogen (High)", null, 5_000, 0, 100, "r-oldwal", "ex", [1], true))],
                [(1, BuildStepMetadataProtobuf(runNow / 1000L, 0), 8)]);

            var genWalLen = new FileInfo(genDbPath + "-wal").Length;
            var toolWalLen = new FileInfo(toolDbPath + "-wal").Length;
            var oldWalLen = new FileInfo(oldWalDbPath + "-wal").Length;

            File.SetLastWriteTimeUtc(genDbPath + "-wal", runNowUtc.AddSeconds(-10));
            File.SetLastWriteTimeUtc(toolDbPath + "-wal", runNowUtc.AddSeconds(-20));
            File.SetLastWriteTimeUtc(errWalDbPath + "-wal", runNowUtc.AddSeconds(-5));
            File.SetLastWriteTimeUtc(oldWalDbPath + "-wal", runNowUtc.AddSeconds(-95)); // >90s stale WAL

            var liveSum = runReader.ReadUsage(runDir, runNow, () => true);
            var genConv = liveSum.RunningConversations.FirstOrDefault(c => c.ConversationId == "live-gen");
            var toolConv = liveSum.RunningConversations.FirstOrDefault(c => c.ConversationId == "live-tool");
            var errConv = liveSum.RunningConversations.FirstOrDefault(c => c.ConversationId == "live-err-wal");
            var oldWalConv = liveSum.RunningConversations.FirstOrDefault(c => c.ConversationId == "old-wal");

            Check("运行检测 (b)(c): 新鲜 wal>0 + status=8/2 识别为 generating/tool，status=6 与超 90s WAL 不判运行",
                genWalLen > 0 && toolWalLen > 0 && oldWalLen > 0
                && liveSum.RunningConversations.Count == 2
                && genConv is { ModelName: "Gemini 4 Neon (XHigh)", ShortName: "G4 Neon · XHigh", PoolKey: "gemini", Phase: "generating" }
                && toolConv is { ModelName: "Claude Opus 5.5 (High)", ShortName: "Opus 5.5 · High", PoolKey: "3p", Phase: "tool" }
                && errConv is null
                && oldWalConv is null,
                $"walLens=({genWalLen},{toolWalLen},{oldWalLen}), count={liveSum.RunningConversations.Count}, gen={genConv}, tool={toolConv}, err={errConv}, old={oldWalConv}");

            Check("宿主判定仅接受 Antigravity 和独立 agy CLI，不接受残留语言服务",
                AgyUsageReader.IsHostProcessName("Antigravity.exe")
                && AgyUsageReader.IsHostProcessName("AGY.EXE")
                && !AgyUsageReader.IsHostProcessName("language_server.exe")
                && !AgyUsageReader.IsHostProcessName("agy-helper.exe"),
                "Desktop + CLI only");

            TestHostProbe(Check);

            // (3) Host process not alive -> NOT running even with fresh WAL & status=8
            var deadHostSum = runReader.ReadUsage(runDir, runNow, () => false);
            Check("运行检测 (d): 宿主进程未存活时即使 WAL 新鲜且 status=8 也不判运行",
                deadHostSum.RunningConversations.Count == 0,
                $"running={deadHostSum.RunningConversations.Count}");

            // (4) FileStamp detects WAL change: live-gen appends status=3 step -> re-scans & stops running
            var appended = genWriter.AppendStep(3, BuildStepMetadataProtobuf(runNow / 1000L, 0), status: 3);
            File.SetLastWriteTimeUtc(genDbPath + "-wal", runNowUtc.AddSeconds(-1));
            var afterDoneSum = runReader.ReadUsage(runDir, runNow, () => true);
            Check("运行检测 (e): WAL 追加完成态 status=3 后 FileStamp 立即失效重扫并退出运行列表",
                appended
                && afterDoneSum.RunningConversations.Count == 1
                && afterDoneSum.RunningConversations[0].ConversationId == "live-tool",
                $"appended={appended}, remaining=[{string.Join(",", afterDoneSum.RunningConversations.Select(c => c.ConversationId))}]");

            // ---- 10c. 快速探测：WAL 大小与过期 mtime 均不变，仅 .db-shm 48B 头变化即刻检出 status=2 ----
            {
                var shmDir = Path.Combine(tmpDir, "fast-shm");
                Directory.CreateDirectory(shmDir);
                var shmDbPath = Path.Combine(shmDir, "conv-shm.db");
                var shmWalPath = shmDbPath + "-wal";
                var shmNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var frozenOldWalUtc = DateTimeOffset.FromUnixTimeMilliseconds(shmNow - 120_000L).UtcDateTime;

                var padMeta = new byte[12_000];
                var validMeta = BuildStepMetadataProtobuf(shmNow / 1000L, 0);
                Array.Copy(validMeta, padMeta, validMeta.Length);

                using var shmWriter = OpenLiveWalConversationDb(
                    shmDbPath,
                    [(0, BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 12_000, 0, 500, "r-shm-1", "ex", [1], true))],
                    [(1, padMeta, 3), (2, padMeta, 3), (3, validMeta, 3)]);

                // Checkpoint with RESTART so SQLite keeps the pre-allocated .db-wal file size intact
                // and overwrites frame 1 in place on the next commit (identical to Antigravity's 32MB WAL).
                shmWriter.CheckpointRestart();
                _ = shmWriter.AppendStep(4, validMeta, status: 3);
                File.SetLastWriteTimeUtc(shmWalPath, frozenOldWalUtc);

                var walLenBefore = new FileInfo(shmWalPath).Length;
                var walTicksBefore = new FileInfo(shmWalPath).LastWriteTimeUtc.Ticks;
                var shmBefore = AgyUsageReader.ReadShmStamp(shmDbPath);

                var fastReader = new AgyUsageReader(() => true);
                var p1Baseline = fastReader.ProbeRunningConversations(shmDir, shmNow);

                // Commit status=2 in place without changing .db-wal file size and freeze WAL mtime at -120s
                var appendedRun = shmWriter.AppendStep(5, validMeta, status: 2);
                File.SetLastWriteTimeUtc(shmWalPath, frozenOldWalUtc);

                var walLenAfter = new FileInfo(shmWalPath).Length;
                var walTicksAfter = new FileInfo(shmWalPath).LastWriteTimeUtc.Ticks;
                var shmAfter = AgyUsageReader.ReadShmStamp(shmDbPath);

                var p2Detect = fastReader.ProbeRunningConversations(shmDir, shmNow + 500L);
                var p3Cached = fastReader.ProbeRunningConversations(shmDir, shmNow + 1_000L);
                var p4Expired = fastReader.ProbeRunningConversations(shmDir, shmNow + 95_000L);

                Check("快速探测 (a): WAL 体积与过期 mtime(-120s) 完全不变时，.db-shm 头变化立即穿透缓存检出 status=2 且稳态命中缓存、90s 后过期",
                    appendedRun
                    && walLenBefore > 0
                    && walLenBefore == walLenAfter
                    && walTicksBefore == walTicksAfter
                    && shmBefore.Present && shmAfter.Present && shmBefore != shmAfter
                    && p1Baseline.RunningConversations.Count == 0
                    && p2Detect.RunningConversations.Count == 1
                    && p2Detect.RunningConversations[0] is { ConversationId: "conv-shm", ModelName: "Gemini 4 Neon (XHigh)", Phase: "tool" }
                    && p2Detect.ProbedDatabases == 1 && p2Detect.CacheHits == 0
                    && p3Cached.RunningConversations.Count == 1
                    && p3Cached.ProbedDatabases == 0 && p3Cached.CacheHits == 1
                    && p4Expired.RunningConversations.Count == 0,
                    $"walLen={walLenBefore}->{walLenAfter}, ticksSame={walTicksBefore == walTicksAfter}, shmChanged={shmBefore != shmAfter}, "
                    + $"p1={p1Baseline.RunningConversations.Count}, p2={p2Detect.RunningConversations.Count}(probe={p2Detect.ProbedDatabases},hit={p2Detect.CacheHits}), "
                    + $"p3={p3Cached.RunningConversations.Count}(probe={p3Cached.ProbedDatabases},hit={p3Cached.CacheHits}), p4={p4Expired.RunningConversations.Count}");
            }

            // ---- 10d. Turn-1 全新会话（gen_metadata 为空 + steps 尾行 status=2）回落模型名校验 ----
            {
                var t1Dir = Path.Combine(tmpDir, "turn1-empty-gen");
                Directory.CreateDirectory(t1Dir);
                var t1DbPath = Path.Combine(t1Dir, "conv-turn1.db");
                var t1Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var t1NowUtc = DateTimeOffset.FromUnixTimeMilliseconds(t1Now).UtcDateTime;

                using var t1Writer = OpenLiveWalConversationDb(
                    t1DbPath,
                    genRows: [],
                    stepRows: [(1, BuildStepMetadataProtobuf(t1Now / 1000L, 0), 2)]);
                File.SetLastWriteTimeUtc(t1DbPath + "-wal", t1NowUtc.AddSeconds(-2));

                var t1Reader = new AgyUsageReader(() => true);
                var probeNoFallback = t1Reader.ProbeRunningConversations(t1Dir, t1Now, fallbackModelName: null);
                var probeWithFallback = t1Reader.ProbeRunningConversations(t1Dir, t1Now + 100L, fallbackModelName: "Gemini 4 Neon (XHigh)");
                var fullReadTurn1 = t1Reader.ReadUsage(t1Dir, t1Now + 200L, () => true);

                Check("快速探测 (b): Turn-1 全新会话（gen_metadata=0 行 + steps 尾行 status=2）仍触发运行态并回落至已知模型或 AGY，且不污染 ActiveModelName",
                    probeNoFallback.RunningConversations.Count == 1
                    && probeNoFallback.RunningConversations[0] is { ConversationId: "conv-turn1", ModelName: AgyUsageReader.FallbackRunningModelName, ShortName: "AGY", Phase: "tool" }
                    && probeWithFallback.RunningConversations.Count == 1
                    && probeWithFallback.RunningConversations[0] is { ConversationId: "conv-turn1", ModelName: "Gemini 4 Neon (XHigh)", ShortName: "G4 Neon · XHigh", Phase: "tool" }
                    && fullReadTurn1.RunningConversations.Count == 1
                    && fullReadTurn1.RunningConversations[0].Phase == "tool"
                    && fullReadTurn1.ActiveModelName is null,
                    $"noFb={probeNoFallback.RunningConversations.FirstOrDefault()}, withFb={probeWithFallback.RunningConversations.FirstOrDefault()}, fullRun={fullReadTurn1.RunningConversations.Count}, active={fullReadTurn1.ActiveModelName ?? "null"}");
            }

            // ---- 10e. AgyQuotaProvider 快速通道状态转换（0ms 启动 / 4s 停机防抖 / 零稳态抖动 / Dispose 干净释放）----
            {
                var fpDir = Path.Combine(tmpDir, "fast-provider");
                var fpPlugin = Path.Combine(fpDir, "plugin");
                var fpConv = Path.Combine(fpDir, "convs");
                Directory.CreateDirectory(fpPlugin);
                Directory.CreateDirectory(fpConv);

                var fpNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var fpNowUtc = DateTimeOffset.FromUnixTimeMilliseconds(fpNow).UtcDateTime;
                WriteQuotaSampleFile(
                    Path.Combine(fpPlugin, "quota-samples.json"),
                    "fp.user@example.com",
                    gem5h: 0.78, gemReset: fpNow + (4L * HourMs),
                    tp5h: 0.40, tpReset: fpNow + (2L * HourMs),
                    lastAt: fpNow - 5_000L);

                var fpDbPath = Path.Combine(fpConv, "conv-fp.db");
                var fpStepMeta = BuildStepMetadataProtobuf(fpNow / 1000L, 0);
                using var fpWriter = OpenLiveWalConversationDb(
                    fpDbPath,
                    [(0, BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 8_000, 0, 400, "r-fp-1", "ex", [1], true))],
                    [(1, fpStepMeta, 3)]);
                File.SetLastWriteTimeUtc(fpDbPath + "-wal", fpNowUtc.AddSeconds(-2));

                var snapEvents = 0;
                var actEvents = new List<IslandActivity?>();
                var fpProvider = new AgyQuotaProvider(fpPlugin, fpConv, () => fpNow, () => true);
                fpProvider.SnapshotChanged += _ => Interlocked.Increment(ref snapEvents);
                fpProvider.ActivityChanged += act => { lock (actEvents) actEvents.Add(act); };

                _ = fpProvider.RefreshNowForTest();
                var idleBefore = !fpProvider.IsRunning;
                var snapAfterInit = Volatile.Read(ref snapEvents);
                int actAfterInit;
                lock (actEvents) actAfterInit = actEvents.Count;

                // stopped -> running: flips immediately on FastProbeNowForTest
                _ = fpWriter.AppendStep(2, fpStepMeta, status: 2);
                File.SetLastWriteTimeUtc(fpDbPath + "-wal", fpNowUtc.AddSeconds(-1));
                fpNow += 200L;
                var fpStart = fpProvider.FastProbeNowForTest();
                var startedImmediately = fpProvider.IsRunning
                    && fpStart.RunningConversations.Count == 1
                    && fpProvider.CurrentSnapshot?.Running.Count == 1;
                var snapAfterStart = Volatile.Read(ref snapEvents);
                IslandActivity? lastActStart;
                int actAfterStart;
                lock (actEvents)
                {
                    actAfterStart = actEvents.Count;
                    lastActStart = actEvents.LastOrDefault();
                }

                // Steady-state re-probe: zero redundant SnapshotChanged / ActivityChanged churn
                fpNow += 1_500L;
                var fpSteady = fpProvider.FastProbeNowForTest();
                var snapAfterSteady = Volatile.Read(ref snapEvents);
                int actAfterSteady;
                lock (actEvents) actAfterSteady = actEvents.Count;
                var zeroSteadyChurn = fpSteady.CacheHits == 1 && fpSteady.ProbedDatabases == 0
                    && snapAfterSteady == snapAfterStart && actAfterSteady == actAfterStart;

                // running -> stopped: obeys StopDebounceMs (4000ms)
                _ = fpWriter.AppendStep(3, fpStepMeta, status: 3);
                File.SetLastWriteTimeUtc(fpDbPath + "-wal", fpNowUtc);
                fpNow += 500L;
                var fpStop0 = fpProvider.FastProbeNowForTest();
                var holdAt0 = fpStop0.RunningConversations.Count == 0 && fpProvider.IsRunning;

                fpNow += AgyQuotaProvider.StopDebounceMs - 1L;
                _ = fpProvider.FastProbeNowForTest();
                var holdBefore4s = fpProvider.IsRunning;

                fpNow += 2L;
                _ = fpProvider.FastProbeNowForTest();
                var stoppedAt4s = !fpProvider.IsRunning;
                IslandActivity? lastActStop;
                lock (actEvents) lastActStop = actEvents.LastOrDefault();

                // StartAsync + Dispose cleanly stops all timers without throwing or firing post-dispose callbacks
                fpProvider.StartAsync().GetAwaiter().GetResult();
                var intervalOk = AgyQuotaProvider.FastProbeInterval == TimeSpan.FromMilliseconds(1_500);
                fpProvider.Dispose();
                var snapAtDispose = Volatile.Read(ref snapEvents);
                int actAtDispose;
                lock (actEvents) actAtDispose = actEvents.Count;

                var postDisposeClean = true;
                try
                {
                    fpProvider.Stop();
                    fpProvider.Dispose();
                    fpProvider.RequestRefresh();
                    _ = fpProvider.FastProbeNowForTest();
                }
                catch
                {
                    postDisposeClean = false;
                }
                Thread.Sleep(80);
                var snapPostDispose = Volatile.Read(ref snapEvents);
                int actPostDispose;
                lock (actEvents) actPostDispose = actEvents.Count;
                var noPostDisposeCallbacks = snapPostDispose == snapAtDispose && actPostDispose == actAtDispose;

                Check("AgyQuotaProvider 快速通道：stopped->running 即时翻转、稳态零事件抖动、running->stopped 严守 4s 防抖且 Dispose 干净停表",
                    idleBefore && startedImmediately
                    && snapAfterStart == snapAfterInit + 1
                    && actAfterStart == actAfterInit + 1
                    && lastActStart is { ProviderId: AgyQuotaProvider.ProviderKey, Priority: ActivityPriority.Normal }
                    && zeroSteadyChurn
                    && holdAt0 && holdBefore4s && stoppedAt4s && lastActStop is null
                    && intervalOk && postDisposeClean && noPostDisposeCallbacks,
                    $"idle={idleBefore}, start={startedImmediately}, snaps=({snapAfterInit}->{snapAfterStart}->{snapAfterSteady}), "
                    + $"acts=({actAfterInit}->{actAfterStart}->{actAfterSteady}), steady=(hit:{fpSteady.CacheHits},probe:{fpSteady.ProbedDatabases}), "
                    + $"hold=({holdAt0},{holdBefore4s}), stop4s={stoppedAt4s}, lastStop={lastActStop?.Id ?? "null"}, disp=({postDisposeClean},{noPostDisposeCallbacks})");
            }

            // ---- 11. AgyQuotaProvider 生命周期、优雅回落、池隔离 Peek 与临界告警 ----
            var nowBox = BaseNow;
            var alerts = new List<IslandActivity>();
            using var provider = new AgyQuotaProvider(pluginDir, convDir, () => nowBox, () => true);
            provider.ActivityChanged += act => { if (act is not null) alerts.Add(act); };

            // 11a. 无 quota-samples.json 但 SQLite 有模型 -> 纯本体模式优雅回落 Peek（不提示等待第三方插件，展示活跃模型与 7 天用量）
            var fallbackSnap = provider.RefreshNowForTest();
            var fallbackPeek = provider.BuildPeek();
            Check("缺少 quota-samples.json 但 SQLite 有模型时 BuildPeek 返回纯本体模型与 7 天用量回落且不弹告警",
                !fallbackSnap.HasQuotaData
                && fallbackPeek is { Id: "agy-quota:peek", Title: "G4 Neon · XHigh" }
                && fallbackPeek.Subtitle is not null
                && fallbackPeek.Subtitle.EndsWith("· 7d", StringComparison.Ordinal)
                && !fallbackPeek.Subtitle.Contains("powertools", StringComparison.OrdinalIgnoreCase)
                && !ContainsCjk(fallbackPeek.Title)
                && !ContainsCjk(fallbackPeek.Subtitle)
                && alerts.Count == 0,
                $"peek={fallbackPeek?.Title}/{fallbackPeek?.Subtitle}, alerts={alerts.Count}");

            // 11b. 首次读到 quota-samples.json（含已在 5% 临界桶）建立基线，启动绝不弹告警；
            //      且活跃模型为 Gemini -> BuildPeek 按池隔离展示 G 5h 20% Warning，不被 3P 5% 染红
            var qsPath = Path.Combine(pluginDir, "quota-samples.json");
            var atPath = Path.Combine(pluginDir, "account-timeline.json");
            File.WriteAllText(atPath, timelineJson, Encoding.UTF8);
            WriteQuotaSampleFile(qsPath, "alice.secret@example.com", gem5h: 0.20, gemReset: BaseNow + 4 * HourMs, tp5h: 0.05, tpReset: BaseNow + HourMs, lastAt: BaseNow - 5000);
            _ = provider.RefreshNowForTest();
            var livePeek = provider.BuildPeek();
            var peekLeak = FindAnyEmailLeak(provider.CurrentSnapshot!, livePeek, ["alice", "bob", "example.com", "corp.test"]);
            Check("首次加载即使有临界桶也不弹告警，Peek 按活跃模型池隔离显示 G 5h 20% 且零邮箱泄露",
                alerts.Count == 0
                && livePeek is { Id: "agy-quota:peek", ProviderId: AgyQuotaProvider.ProviderKey, Title: "G4 Neon · XHigh" }
                && livePeek.Subtitle is not null && livePeek.Subtitle.StartsWith("G 5h 20%", StringComparison.Ordinal)
                && livePeek.AccentColor == Color.FromRgb(0xFF, 0xD6, 0x0A)
                && peekLeak is null,
                $"alerts={alerts.Count}, peek={livePeek?.Title}|{livePeek?.Subtitle}, color={livePeek?.AccentColor}, leak={peekLeak}");

            // 11c. gemini-5h 从 20% 跨到 8% -> 弹 1 次瞬时告警（5s, High, WantsMainSlot=false）
            WriteQuotaSampleFile(qsPath, "alice.secret@example.com", gem5h: 0.08, gemReset: BaseNow + 4 * HourMs, tp5h: 0.05, tpReset: BaseNow + HourMs, lastAt: BaseNow);
            _ = provider.RefreshNowForTest();
            WriteQuotaSampleFile(qsPath, "alice.secret@example.com", gem5h: 0.0, gemReset: BaseNow + 4 * HourMs, tp5h: 0.05, tpReset: BaseNow + HourMs, lastAt: BaseNow + 10_000);
            _ = provider.RefreshNowForTest();
            Check("运行期桶首次跨过 10% 触发单次非侵入告警，同周期内不再重复弹窗",
                alerts.Count == 1
                && alerts[0].Priority == ActivityPriority.High
                && alerts[0].AutoDismissAfter == TimeSpan.FromSeconds(5)
                && !alerts[0].WantsMainSlot
                && alerts[0].Title == "Gemini 5h quota low"
                && !ContainsCjk(alerts[0].Title)
                && !ContainsCjk(alerts[0].Subtitle)
                && FindAnyEmailLeak(null, alerts[0], ["alice", "example.com"]) is null,
                $"alerts={alerts.Count}, title={alerts.FirstOrDefault()?.Title}, dwell={alerts.FirstOrDefault()?.AutoDismissAfter}, main={alerts.FirstOrDefault()?.WantsMainSlot}");

            // 11d. 空白目录（无 quota 无 SQLite）-> BuildPeek 返回 null
            var emptyDir = Path.Combine(tmpDir, "empty");
            Directory.CreateDirectory(emptyDir);
            using var emptyProvider = new AgyQuotaProvider(emptyDir, emptyDir, () => BaseNow, () => false);
            _ = emptyProvider.RefreshNowForTest();
            Check("无 quota 且无 SQLite 模型时 BuildPeek 返回 null",
                emptyProvider.BuildPeek() is null,
                "预期 null");
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        // ---- 12. 5h 池回满 100% 四秒提醒状态机 + 精准定时延迟校验 ----
        {
            var emptyRefillDir = Path.Combine(Path.GetTempPath(), $"shima-refill-{Guid.NewGuid():N}");
            using var refillProvider = new AgyQuotaProvider(emptyRefillDir, emptyRefillDir, () => BaseNow);

            static AgyQuotaSnapshot MakeRefillSnap(
                long now,
                AgyPoolWindow? tp5h,
                AgyPoolWindow? tpWeekly = null,
                AgyPoolWindow? gem5h = null)
            {
                var pools = new List<AgyPoolGroup>();
                if (gem5h is not null)
                    pools.Add(new AgyPoolGroup("gemini", "Gemini", "Gemini", gem5h, null));
                if (tp5h is not null || tpWeekly is not null)
                    pools.Add(new AgyPoolGroup("3p", "Claude", "3P", tp5h, tpWeekly));
                var lowest = tp5h ?? gem5h ?? tpWeekly;
                return new AgyQuotaSnapshot(
                    Pools: pools,
                    LowestWindow: lowest,
                    LowestPoolShortName: pools.FirstOrDefault()?.ShortName,
                    OverallTone: lowest?.Tone ?? AgyQuotaTone.Unknown,
                    ActiveModelName: null,
                    ActiveModelShortName: null,
                    TopModels: [],
                    LastQuotaSyncMs: now,
                    BuiltAtMs: now,
                    HasQuotaData: pools.Count > 0);
            }

            var coldResetResetAt = BaseNow - 30_000;
            var coldResetSnap = MakeRefillSnap(
                BaseNow,
                tp5h: new AgyPoolWindow("3p-5h", "5h", 0.0, 1.0, coldResetResetAt, BaseNow - 60_000, IsReset: true, AgyQuotaTone.Ok, 0, 0));
            var coldToast = refillProvider.EvaluateTransitionForTest(coldResetSnap, BaseNow);
            Check("5h 回满提醒 (a): 冷启动已重置桶静默建立基线，不弹通知",
                coldToast is null,
                $"意外弹出: {coldToast?.Id}");

            using var refillProviderB = new AgyQuotaProvider(emptyRefillDir, emptyRefillDir, () => BaseNow);
            var resetBoundary = BaseNow + HourMs;
            var depletedSnap = MakeRefillSnap(
                BaseNow,
                tp5h: new AgyPoolWindow("3p-5h", "5h", 0.0, 0.0, resetBoundary, BaseNow - 10_000, IsReset: false, AgyQuotaTone.Critical, 425_000, 7),
                gem5h: new AgyPoolWindow("gemini-5h", "5h", 1.0, 1.0, BaseNow + 30 * 60_000, BaseNow - 10_000, IsReset: false, AgyQuotaTone.Ok, 0, 0),
                tpWeekly: new AgyPoolWindow("3p-weekly", "weekly", 0.2, 0.2, resetBoundary, BaseNow - 10_000, IsReset: false, AgyQuotaTone.Warning, 425_000, 7));

            var nextDelay = AgyQuotaProvider.ComputeNext5hResetDelayMs(depletedSnap, BaseNow);
            Check("5h 精准定时器瞄准最近未满 5h 桶 ResetTimeMs + 1000ms 且忽略已 100% 桶",
                nextDelay == HourMs + 1_000L,
                $"delay={nextDelay}, expected={HourMs + 1_000L}");

            var seedToast = refillProviderB.EvaluateTransitionForTest(depletedSnap, BaseNow);
            var afterResetNow = resetBoundary + 1_000L;
            var clockResetSnap = MakeRefillSnap(
                afterResetNow,
                tp5h: new AgyPoolWindow("3p-5h", "5h", 0.0, 1.0, resetBoundary, BaseNow - 10_000, IsReset: true, AgyQuotaTone.Ok, 425_000, 7),
                gem5h: new AgyPoolWindow("gemini-5h", "5h", 1.0, 1.0, BaseNow + 30 * 60_000, BaseNow - 10_000, IsReset: false, AgyQuotaTone.Ok, 0, 0),
                tpWeekly: new AgyPoolWindow("3p-weekly", "weekly", 0.2, 1.0, resetBoundary, BaseNow - 10_000, IsReset: true, AgyQuotaTone.Ok, 425_000, 7));
            var refillToast = refillProviderB.EvaluateTransitionForTest(clockResetSnap, afterResetNow);

            Check("5h 回满提醒 (b): 耗尽 3P 5h 跨过 resetTimeMs 弹出 4s 主位绿色回满提示",
                seedToast is null
                && refillToast is
                {
                    ProviderId: AgyQuotaProvider.ProviderKey,
                    Priority: ActivityPriority.High,
                    Glyph: "\uE9D9",
                    Title: "3P 5h quota refilled",
                    Subtitle: "100% · Ready to use",
                    Progress: 1.0,
                    WantsMainSlot: true,
                }
                && refillToast.Id == $"agy-quota:refilled:3p-5h:{resetBoundary}"
                && refillToast.AutoDismissAfter == TimeSpan.FromSeconds(4)
                && refillToast.AccentColor == Color.FromRgb(0x34, 0xC7, 0x59)
                && !ContainsCjk(refillToast.Title)
                && !ContainsCjk(refillToast.Subtitle),
                $"toast={refillToast?.Id}|{refillToast?.Title}|{refillToast?.Subtitle}|{refillToast?.AutoDismissAfter}");

            var repeatTickToast = refillProviderB.EvaluateTransitionForTest(clockResetSnap, afterResetNow + 30_000L);
            var newCycleSnap = MakeRefillSnap(
                afterResetNow + 60_000L,
                tp5h: new AgyPoolWindow("3p-5h", "5h", 1.0, 1.0, resetBoundary + 5 * HourMs, afterResetNow + 60_000L, IsReset: false, AgyQuotaTone.Ok, 0, 0),
                gem5h: new AgyPoolWindow("gemini-5h", "5h", 1.0, 1.0, BaseNow + 5 * HourMs, afterResetNow + 60_000L, IsReset: false, AgyQuotaTone.Ok, 0, 0));
            var newCycleToast = refillProviderB.EvaluateTransitionForTest(newCycleSnap, afterResetNow + 60_000L);
            Check("5h 回满提醒 (c): 重复 tick 与后续新周期同步写入不重复弹窗",
                repeatTickToast is null && newCycleToast is null,
                $"repeat={repeatTickToast?.Id}, newCycle={newCycleToast?.Id}");

            using var refillProviderDE = new AgyQuotaProvider(emptyRefillDir, emptyRefillDir, () => BaseNow);
            var full5hAndDepletedWeekly = MakeRefillSnap(
                BaseNow,
                tp5h: new AgyPoolWindow("3p-5h", "5h", 1.0, 1.0, resetBoundary, BaseNow - 5_000, IsReset: false, AgyQuotaTone.Ok, 0, 0),
                tpWeekly: new AgyPoolWindow("3p-weekly", "weekly", 0.15, 0.15, resetBoundary, BaseNow - 5_000, IsReset: false, AgyQuotaTone.Warning, 500_000, 12));
            _ = refillProviderDE.EvaluateTransitionForTest(full5hAndDepletedWeekly, BaseNow);

            var afterBothCross = MakeRefillSnap(
                afterResetNow,
                tp5h: new AgyPoolWindow("3p-5h", "5h", 1.0, 1.0, resetBoundary + 5 * HourMs, afterResetNow, IsReset: false, AgyQuotaTone.Ok, 0, 0),
                tpWeekly: new AgyPoolWindow("3p-weekly", "weekly", 0.15, 1.0, resetBoundary, BaseNow - 5_000, IsReset: true, AgyQuotaTone.Ok, 500_000, 12));
            var spuriousToast = refillProviderDE.EvaluateTransitionForTest(afterBothCross, afterResetNow);
            Check("5h 回满提醒 (d)(e): weekly 重置与本就 100% 的 5h 池均不触发误报",
                spuriousToast is null,
                $"意外弹出: {spuriousToast?.Id}|{spuriousToast?.Title}");

            using var refillProviderF = new AgyQuotaProvider(emptyRefillDir, emptyRefillDir, () => BaseNow);
            var gemDepleted = MakeRefillSnap(
                BaseNow,
                tp5h: null,
                gem5h: new AgyPoolWindow("gemini-5h", "5h", 0.35, 0.35, resetBoundary, BaseNow - 5_000, IsReset: false, AgyQuotaTone.Ok, 1000, 3));
            _ = refillProviderF.EvaluateTransitionForTest(gemDepleted, BaseNow);

            var gemDirectNewCycle = MakeRefillSnap(
                afterResetNow,
                tp5h: null,
                gem5h: new AgyPoolWindow("gemini-5h", "5h", 1.0, 1.0, resetBoundary + 5 * HourMs, afterResetNow, IsReset: false, AgyQuotaTone.Ok, 0, 0));
            var gemRefillToast = refillProviderF.EvaluateTransitionForTest(gemDirectNewCycle, afterResetNow);
            var gemRepeatToast = refillProviderF.EvaluateTransitionForTest(gemDirectNewCycle, afterResetNow + 10_000L);
            Check("5h 回满提醒 (f): 直接写入新周期 100% 样本时弹出 1 次且后续不重复",
                gemRefillToast is { Title: "Gemini 5h quota refilled", Progress: 1.0, WantsMainSlot: true }
                && !ContainsCjk(gemRefillToast.Title)
                && !ContainsCjk(gemRefillToast.Subtitle)
                && gemRefillToast.Id == $"agy-quota:refilled:gemini-5h:{resetBoundary}"
                && gemRepeatToast is null,
                $"toast={gemRefillToast?.Id}|{gemRefillToast?.Title}, repeat={gemRepeatToast?.Id}");
        }

        // ---- 13. CreateDemoSnapshot v2 非 PII 与完整性校验 ----
        var demo = AgyQuotaProvider.CreateDemoSnapshot(BaseNow);
        Check("CreateDemoSnapshot v2 含双账号、多运行会话、双池与 4 模型且零 PII",
            demo.HasQuotaData
            && demo.Pools.Count == 2
            && demo.Accounts.Count == 2
            && demo.Running.Count == 3
            && demo.TopModels.Count == 4
            && !string.IsNullOrEmpty(demo.ActiveModelShortName)
            && FindAnyEmailLeak(demo, null, ["@", "example.com"]) is null,
            $"pools={demo.Pools.Count}, accts={demo.Accounts.Count}, run={demo.Running.Count}, models={demo.TopModels.Count}");

        // ---- 14. 本机真实数据源只读冒烟校验（严禁打印邮箱；仅在 SHIMA_TEST_REAL_AGY=1 时启用）----
        var enableRealAgy = string.Equals(
            Environment.GetEnvironmentVariable("SHIMA_TEST_REAL_AGY"),
            "1",
            StringComparison.Ordinal);

        if (enableRealAgy)
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var realPluginDir = Path.Combine(userProfile, ".gemini", "antigravity", "plugin_data", "agy-powertools");
            var realConvDir = Path.Combine(userProfile, ".gemini", "antigravity", "conversations");
            var realQuotaPath = Path.Combine(realPluginDir, "quota-samples.json");
            var realTimelinePath = Path.Combine(realPluginDir, "account-timeline.json");

            if (File.Exists(realQuotaPath) || Directory.Exists(realConvDir))
            {
                var realNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var swQuota = Stopwatch.StartNew();
                var realQuota = AgyQuotaParser.ParseFromFiles(realQuotaPath, realTimelinePath, realNow);
                swQuota.Stop();

                var liveReader = new AgyUsageReader();
                var realUsageCold = liveReader.ReadUsage(realConvDir, realNow);
                var realUsageWarm = liveReader.ReadUsage(realConvDir, realNow);

                var realMerged = AgyQuotaParser.MergeUsage(realQuota, realUsageCold, realNow);
                using var liveProvider = new AgyQuotaProvider(realPluginDir, realConvDir);
                _ = liveProvider.RefreshNowForTest();
                var realPeek = liveProvider.BuildPeek();

                var realLeak = FindAnyEmailLeak(realMerged, realPeek, []);

                Console.WriteLine(
                    $"  [实机只读] quota-samples 解析: {swQuota.ElapsedMilliseconds}ms, 账号数={realMerged.Accounts.Count}, "
                    + $"池数={realMerged.Pools.Count}, 运行会话={realMerged.Running.Count}, Overall={realMerged.OverallTone}");
                foreach (var acct in realMerged.Accounts)
                {
                    Console.WriteLine($"    · acct#{acct.Index} ({acct.Label}, active={acct.IsActive}, pools={acct.Pools.Count}, sync={AgyQuotaFormat.FormatRelativeSync(acct.LastSampleAtMs, realNow)})");
                }
                foreach (var p in realMerged.Pools)
                {
                    var w5 = p.Window5h is { } a ? $"5h={AgyQuotaFormat.FormatPercent(a.EffectiveFraction)}({AgyQuotaFormat.FormatCountdown(a.ResetTimeMs, realNow, a.IsReset)})" : "5h=-";
                    var ww = p.WindowWeekly is { } b ? $"weekly={AgyQuotaFormat.FormatPercent(b.EffectiveFraction)}({AgyQuotaFormat.FormatCountdown(b.ResetTimeMs, realNow, b.IsReset)})" : "weekly=-";
                    Console.WriteLine($"    · {p.DisplayName} [{p.ShortName}]: {w5} | {ww}");
                }

                Console.WriteLine(
                    $"  [实机只读] SQLite 冷读={realUsageCold.ElapsedMs}ms (scan={realUsageCold.ScannedDatabases}), "
                    + $"热读(缓存)={realUsageWarm.ElapsedMs}ms (hits={realUsageWarm.CacheHits}, scan={realUsageWarm.ScannedDatabases}), "
                    + $"当前模型={realMerged.ActiveModelShortName ?? "(none)"}");
                foreach (var m in realMerged.TopModels.Take(4))
                {
                    Console.WriteLine(
                        $"    · {(m.IsActive ? "*" : " ")} {m.ShortName} [{m.PoolKey}] {AgyQuotaFormat.FormatTokens(m.TotalTokens)} tokens / {m.Requests} reqs");
                }
                if (realPeek is not null)
                    Console.WriteLine($"  [实机只读] Peek: {realPeek.Title} | {realPeek.Subtitle}");

                var quotaOk = !File.Exists(realQuotaPath) || (realMerged.HasQuotaData && realMerged.Pools.Count >= 1 && realMerged.Accounts.Count >= 1 && realMerged.LowestWindow is not null);
                var usageOk = !Directory.Exists(realConvDir) || (realMerged.TopModels.Count >= 1 && !string.IsNullOrWhiteSpace(realMerged.ActiveModelName));
                var warmCacheOk = realUsageCold.ScannedDatabases == 0
                    || (realUsageWarm.CacheHits > 0 && realUsageWarm.CacheHits >= realUsageCold.ScannedDatabases / 2);

                Check("本机真实 quota-samples.json 与 conversations/*.db 只读解析成功且零邮箱泄露",
                    quotaOk && usageOk && realLeak is null && warmCacheOk
                    && (realPeek is null || (!ContainsCjk(realPeek.Title) && !ContainsCjk(realPeek.Subtitle))),
                    $"quotaOk={quotaOk}, usageOk={usageOk}, leak={realLeak}, peek={realPeek?.Title}|{realPeek?.Subtitle}, coldScan={realUsageCold.ScannedDatabases}, warmHits={realUsageWarm.CacheHits}, warmScan={realUsageWarm.ScannedDatabases}");

                if (Directory.Exists(realConvDir))
                {
                    var fpBenchReader = new AgyUsageReader();
                    var swCold = Stopwatch.StartNew();
                    var fpCold = fpBenchReader.ProbeRunningConversations(realConvDir, realNow);
                    swCold.Stop();

                    const int warmRuns = 5;
                    var warmTotalMs = 0.0;
                    AgyFastProbeResult fpWarmLast = fpCold;
                    for (var i = 0; i < warmRuns; i++)
                    {
                        var swWarm = Stopwatch.StartNew();
                        fpWarmLast = fpBenchReader.ProbeRunningConversations(realConvDir, realNow + (i + 1) * 50L);
                        swWarm.Stop();
                        warmTotalMs += swWarm.Elapsed.TotalMilliseconds;
                    }
                    var warmAvgMs = warmTotalMs / warmRuns;
                    var fpLeak = fpWarmLast.RunningConversations
                        .SelectMany(c => new[] { c.ConversationId, c.ModelName, c.ShortName, c.PoolKey, c.Phase })
                        .FirstOrDefault(s => !string.IsNullOrEmpty(s) && s.Contains('@'));

                    Console.WriteLine(
                        $"  [实机只读] FastProbe: cold={swCold.Elapsed.TotalMilliseconds:F2}ms (wals={fpCold.ActiveWalFiles}, probed={fpCold.ProbedDatabases}, run={fpCold.RunningConversations.Count}), "
                        + $"warmAvg={warmAvgMs:F2}ms (x{warmRuns}, probed={fpWarmLast.ProbedDatabases}, hits={fpWarmLast.CacheHits}, hostAlive={fpWarmLast.HostAlive})");

                    Check("本机真实 conversations\\ FastProbe 暖态耗时 < 50ms、无异常且零邮箱泄露",
                        warmAvgMs < 50.0 && fpLeak is null,
                        $"coldMs={swCold.Elapsed.TotalMilliseconds:F2}, warmAvgMs={warmAvgMs:F2}, wals={fpWarmLast.ActiveWalFiles}, probed={fpWarmLast.ProbedDatabases}, hits={fpWarmLast.CacheHits}, leak={fpLeak ?? "none"}");
                }
            }
        }

        // ---- 14b. 默认时钟自动切入 AGY 与停机切回时钟（ActivityScheduler + ClockProvider 联合验收） ----
        {
            var autoDir = Path.Combine(Path.GetTempPath(), $"shima-agy-autoswitch-{Guid.NewGuid():N}");
            Directory.CreateDirectory(autoDir);
            try
            {
                var pluginDir = Path.Combine(autoDir, "plugin");
                var convDir = Path.Combine(autoDir, "convs");
                Directory.CreateDirectory(pluginDir);
                Directory.CreateDirectory(convDir);

                var simNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                WriteQuotaSampleFile(
                    Path.Combine(pluginDir, "quota-samples.json"),
                    email: "auto.switch@example.com",
                    gem5h: 0.82, gemReset: simNow + (4L * HourMs),
                    tp5h: 0.15, tpReset: simNow + (2L * HourMs),
                    lastAt: simNow - 5_000L);

                var dbPath = Path.Combine(convDir, "conv-auto-run.db");
                var genBlob = BuildGenerationProtobuf(
                    modelName21: "Gemini 4 Neon (XHigh)",
                    modelName19: null,
                    inputTokens: 1200,
                    cacheReadTokens: 0,
                    outputTokens: 300,
                    requestId: "req-auto-1",
                    executionId: "exec-auto-1",
                    stepIndices: [1, 2],
                    packedSteps: true);
                var stepMeta = BuildStepMetadataProtobuf((simNow - 1_000L) / 1000L, 0);

                using var liveWal = OpenLiveWalConversationDb(
                    dbPath,
                    genRows: [(1, genBlob)],
                    stepRows: [(1, stepMeta, 3), (2, stepMeta, 8)]);

                using var scheduler = new ActivityScheduler();
                var clock = new ClockProvider();
                var isAlive = false;
                using var provider = new AgyQuotaProvider(pluginDir, convDir, clockMs: () => simNow, isHostProcessAlive: () => isAlive);
                scheduler.Register(clock);
                scheduler.Register(provider);

                // 默认空闲：先起时钟，再刷一次 AGY（未运行），主位必须是时钟
                clock.StartAsync().GetAwaiter().GetResult();
                _ = provider.RefreshNowForTest();
                var idleWinner = scheduler.Peek();

                // AGY 开始运行：自动切入 AGY（Priority.Normal、无自动撤下、颜色对应 Gemini 绿池）
                isAlive = true;
                _ = provider.RefreshNowForTest();
                var runningWinner = scheduler.Peek();

                // 明确退出不经过步骤间防抖。近期的运行中 WAL 不能在重启后自行恢复。
                isAlive = false;
                simNow += 1_000L;
                var stopped = provider.RefreshNowForTest();
                var fullStopped = !provider.IsRunning && scheduler.Peek()?.ProviderId == clock.Id
                    && stopped.RunningTasks.Count == 0 && stopped.Running.Count == 0;
                var cachedPeek = stopped.HasQuotaData && provider.BuildPeek()?.ProviderId == AgyQuotaProvider.ProviderKey;

                isAlive = true;
                simNow += 2_000L;
                var staleFast = provider.FastProbeNowForTest();
                var staleFull = provider.RefreshNowForTest();
                var ignoredOldWal = !provider.IsRunning && staleFast.RunningTasks.Count == 0
                    && staleFull.RunningTasks.Count == 0 && scheduler.Peek()?.ProviderId == clock.Id;

                liveWal.AppendStep(3, stepMeta, status: 8);
                File.SetLastWriteTimeUtc(dbPath + "-wal", DateTimeOffset.FromUnixTimeMilliseconds(simNow).UtcDateTime);
                var resumed = provider.FastProbeNowForTest().RunningTasks.Count == 1 && provider.IsRunning;
                isAlive = false;
                simNow += 200L;
                var exited = provider.FastProbeNowForTest();
                var fastStopped = !exited.HostAlive && !provider.IsRunning && scheduler.Peek()?.ProviderId == clock.Id
                    && provider.GetLiveRunningTasks().Count == 0 && provider.BuildPeek() is not null;

                clock.Stop();

                Check("AGY 宿主退出立即回时钟、保留手动额度，重启后仅新写入恢复活动",
                    idleWinner?.ProviderId == clock.Id
                    && runningWinner?.ProviderId == AgyQuotaProvider.ProviderKey
                    && runningWinner.Priority == ActivityPriority.Normal
                    && runningWinner.AutoDismissAfter is null
                    && runningWinner.AccentColor == Color.FromRgb(0x34, 0xC7, 0x59)
                    && fullStopped && cachedPeek && ignoredOldWal && resumed && fastStopped,
                    $"idle={idleWinner?.ProviderId}, run={runningWinner?.ProviderId}, fullStop={fullStopped}, peek={cachedPeek}, stale={ignoredOldWal}, resume={resumed}, fastStop={fastStopped}");
            }
            finally
            {
                try { Directory.Delete(autoDir, recursive: true); } catch { }
            }
        }

        // ---- 14c. 跨账号切换不触发误报回满/危急提醒 ----
        {
            var switchDir = Path.Combine(Path.GetTempPath(), $"shima-agy-acctswitch-{Guid.NewGuid():N}");
            Directory.CreateDirectory(switchDir);
            try
            {
                using var provider = new AgyQuotaProvider(switchDir, switchDir, clockMs: () => BaseNow);

                AgyPoolWindow Win(string bucket, string kind, double frac, long resetMs, bool isReset, long sampleMs) =>
                    new(bucket, kind, frac, frac, resetMs, sampleMs, isReset, AgyQuotaFormat.ClassifyTone(frac), 1000, 2);

                var acct2Gem5 = Win("gemini-5h", "5h", 0.0, BaseNow + HourMs, false, BaseNow - 2_000);
                var acct2GemW = Win("gemini-weekly", "weekly", 0.51, BaseNow + (5L * DayMs), false, BaseNow - 2_000);
                var acct2Tp5 = Win("3p-5h", "5h", 0.28, BaseNow + HourMs, false, BaseNow - 2_000);
                var acct2TpW = Win("3p-weekly", "weekly", 0.24, BaseNow + (5L * DayMs), false, BaseNow - 2_000);

                var acct2Active = new AgyQuotaSnapshot(
                    Pools:
                    [
                        new("gemini", "Gemini", "Gemini", acct2Gem5, acct2GemW),
                        new("3p", "Claude", "3P", acct2Tp5, acct2TpW),
                    ],
                    LowestWindow: acct2Gem5,
                    LowestPoolShortName: "Gemini",
                    OverallTone: AgyQuotaTone.Critical,
                    ActiveModelName: "Gemini 4 Neon (XHigh)",
                    ActiveModelShortName: "G4 Neon · XHigh",
                    TopModels: [],
                    LastQuotaSyncMs: BaseNow - 2_000,
                    BuiltAtMs: BaseNow,
                    HasQuotaData: true,
                    Accounts:
                    [
                        new(1, "Account 1", IsActive: false, [], BaseNow - 2_000),
                        new(2, "Account 2", IsActive: true, [], BaseNow - 2_000),
                    ]);

                // 建立基线（Account 2）
                var seedAct = provider.EvaluateTransitionForTest(acct2Active, BaseNow);

                // 切到 Account 1：gemini-5h 变为 100% 且新周期、3p-weekly 从 24% 变为 0%，绝不能误弹回满或危急提醒
                var acct1Gem5 = Win("gemini-5h", "5h", 1.0, BaseNow + (4L * HourMs), true, BaseNow + 1_000);
                var acct1GemW = Win("gemini-weekly", "weekly", 0.06, BaseNow + (3L * DayMs), false, BaseNow + 1_000);
                var acct1Tp5 = Win("3p-5h", "5h", 1.0, BaseNow + (4L * HourMs), true, BaseNow + 1_000);
                var acct1TpW = Win("3p-weekly", "weekly", 0.0, BaseNow + (4L * DayMs), false, BaseNow + 1_000);

                var acct1Switched = new AgyQuotaSnapshot(
                    Pools:
                    [
                        new("gemini", "Gemini", "Gemini", acct1Gem5, acct1GemW),
                        new("3p", "Claude", "3P", acct1Tp5, acct1TpW),
                    ],
                    LowestWindow: acct1TpW,
                    LowestPoolShortName: "3P",
                    OverallTone: AgyQuotaTone.Critical,
                    ActiveModelName: "Gemini 4 Neon (XHigh)",
                    ActiveModelShortName: "G4 Neon · XHigh",
                    TopModels: [],
                    LastQuotaSyncMs: BaseNow + 1_000,
                    BuiltAtMs: BaseNow + 1_000,
                    HasQuotaData: true,
                    Accounts:
                    [
                        new(1, "Account 1", IsActive: true, [], BaseNow + 1_000),
                        new(2, "Account 2", IsActive: false, [], BaseNow - 2_000),
                    ]);

                var switchAct = provider.EvaluateTransitionForTest(acct1Switched, BaseNow + 1_000);
                Check("切换主号时自动重建基线，不误弹跨账号 5h 回满或低额度提醒",
                    seedAct is null && switchAct is null,
                    $"seed={seedAct?.Title ?? "null"}, afterSwitch={switchAct?.Title ?? "null"}");
            }
            finally
            {
                try { Directory.Delete(switchDir, recursive: true); } catch { }
            }
        }

        void RunCase(string name, Func<(bool Ok, string Detail)> body)
        {
            try
            {
                var (ok, detail) = body();
                Check(name, ok, detail);
            }
            catch (Exception ex)
            {
                Check(name, false, $"exception={ex.GetType().Name}: {ex.Message}");
            }
        }

        RunCase("两个账号共享重置时间时，低额度和回满各自只提醒一次", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"shima-alerts-{Guid.NewGuid():N}");
            using var provider = new AgyQuotaProvider(dir, dir, () => BaseNow, () => false);
            var now = BaseNow;
            string? Transition(string account, double fraction, long reset)
            {
                var json = System.Text.Json.JsonSerializer.Serialize(new[]
                {
                    new { id = account + "::gemini-5h", lastAt = now, resetTimeMs = reset, fraction }
                });
                var snap = AgyQuotaParser.ParseQuotaSamples(json, null, now);
                var id = provider.EvaluateTransitionForTest(snap, now)?.Id;
                now += 1000;
                return id;
            }
            var reset = BaseNow + HourMs;
            bool Alerts(string account, bool expected)
            {
                var seed = Transition(account, 0.50, reset);
                var low = Transition(account, 0.08, reset);
                var zero = Transition(account, 0.0, reset);
                var full = Transition(account, 1.0, reset + 5 * HourMs);
                return seed is null && zero is null
                    && (expected
                        ? low?.StartsWith("agy-quota:critical:", StringComparison.Ordinal) == true
                            && full?.StartsWith("agy-quota:refilled:", StringComparison.Ordinal) == true
                        : low is null && full is null);
            }
            var a = Alerts("A", true);
            var b = Alerts("B", true);
            var repeat = Alerts("A", false);
            return (a && b && repeat, $"first={a}, second={b}, repeat={repeat}");
        });

        RunCase("额度停用不读账号，清空别名、隐藏与恢复后同步时间和缓存标记正确", () =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"shima-accounts-{Guid.NewGuid():N}"));
            try
            {
                File.WriteAllText(Path.Combine(dir.FullName, "quota-samples.json"), $$"""
                    [
                      {"id":"A::gemini-5h","resetTimeMs":{{BaseNow + HourMs}},"lastAt":{{BaseNow}},"fraction":0.72},
                      {"id":"B::gemini-5h","resetTimeMs":{{BaseNow + HourMs}},"lastAt":{{BaseNow - 2 * HourMs}},"fraction":0.10}
                    ]
                    """);
                using var provider = new AgyQuotaProvider(dir.FullName, dir.FullName, () => BaseNow, () => false);
                var cold = provider.GetSettingsAccountItems().Count == 0 && provider.GetAccountAliasList().Count == 0;
                string? alias = "First";
                provider.SetAliasResolver(_ => alias);
                var initial = provider.RefreshNowForTest();
                var active = initial.Accounts.Single(a => a.IsActive);
                alias = null;
                provider.NotifyAliasesChanged();
                var cleared = active.Alias == "First" && provider.CurrentSnapshot!.Accounts.All(a => a.Alias is null)
                    && provider.GetSettingsAccountItems().All(a => string.IsNullOrEmpty(a.Alias))
                    && provider.GetAccountAliasList().All(a => string.IsNullOrEmpty(a.Alias));
                provider.SetHiddenAccountFilter(key => key == active.AccountKey);
                var promoted = provider.CurrentSnapshot!;
                var cached = promoted.Accounts.Single() is { IsActive: true, IsCachedStandby: true }
                    && promoted.LastQuotaSyncMs == BaseNow - 2 * HourMs;
                provider.SetHiddenAccountFilter(_ => true);
                var hidden = provider.CurrentSnapshot is { HasQuotaData: false, LastQuotaSyncMs: null, Accounts.Count: 0 }
                    && provider.GetSettingsAccountItems().Count == 2;
                provider.SetHiddenAccountFilter(null);
                var restored = provider.CurrentSnapshot!.LastQuotaSyncMs == BaseNow
                    && provider.CurrentSnapshot.Accounts.Single(a => a.IsActive).IsCachedStandby == false;
                provider.Stop();
                var publishes = 0;
                provider.SnapshotChanged += _ => publishes++;
                provider.SetAliasResolver(_ => "New");
                provider.SetHiddenAccountFilter(_ => false);
                provider.NotifyAliasesChanged();
                provider.NotifyHiddenAccountsChanged();
                var stopped = publishes == 0 && provider.CurrentSnapshot is null
                    && provider.GetSettingsAccountItems().Count == 0 && provider.GetAccountAliasList().Count == 0;
                return (cold && cleared && cached && hidden && restored && stopped,
                    $"cold={cold}, cleared={cleared}, cached={cached}, hidden={hidden}, restored={restored}, stopped={stopped}");
            }
            finally { dir.Delete(recursive: true); }
        });

        RunCase("写入中保留最近成功的额度，连续失败有上限，空数组和删除立即清空", () =>
        {
            var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"shima-partial-{Guid.NewGuid():N}"));
            try
            {
                var now = BaseNow;
                var file = Path.Combine(dir.FullName, "quota-samples.json");
                using var provider = new AgyQuotaProvider(dir.FullName, dir.FullName, () => now, () => false);
                AgyQuotaSnapshot Refresh(string json)
                {
                    now += 1000;
                    File.WriteAllText(file, json);
                    return provider.RefreshNowForTest();
                }
                string Sample() => $$"""[{"id":"A::gemini-5h","resetTimeMs":{{BaseNow + HourMs}},"lastAt":{{now}},"fraction":0.72}]""";
                var first = Refresh(Sample());
                var partial = Refresh("[{");
                var recovered = Refresh(Sample());
                var retained = first.HasQuotaData && partial.HasQuotaData && first.LastQuotaSyncMs == partial.LastQuotaSyncMs
                    && recovered.LastQuotaSyncMs > first.LastQuotaSyncMs;
                var expires = Refresh("").HasQuotaData && Refresh("[{").HasQuotaData && !Refresh("[{").HasQuotaData;
                var cleared = Refresh(Sample()).HasQuotaData && !Refresh("[]").HasQuotaData;
                var beforeDelete = Refresh(Sample());
                File.Delete(file);
                var deleted = beforeDelete.HasQuotaData && !provider.RefreshNowForTest().HasQuotaData;
                return (retained && expires && cleared && deleted,
                    $"retained={retained}, expires={expires}, cleared={cleared}, deleted={deleted}");
            }
            finally { dir.Delete(recursive: true); }
        });

        // ---- 14d. 单条目异常隔离 + 截断 JSON 容错 ----
        RunCase("单条目畸形 JSON 隔离容错：坏条目被跳过而合法条目正常解析，截断 JSON 安全回落空快照", () =>
        {
            var acctKeyA = string.Concat("acct", "A", "@", "local.invalid");
            var acctKeyB = string.Concat("acct", "B", "@", "local.invalid");
            var mixedJson = $$"""
            [
              null,
              "corrupt-entry",
              { "id": 12345 },
              { "id": "{{acctKeyA}}::gemini-5h", "resetTimeMs": "not-a-number", "fraction": 0.5 },
              { "id": "{{acctKeyA}}::3p-5h", "resetTimeMs": 99999999999999999999, "fraction": 0.5 },
              { "id": "bad/path::gemini-5h", "resetTimeMs": {{BaseNow + 2 * HourMs}}, "fraction": 0.5 },
              { "id": "{{acctKeyA}}::bad/bucket", "resetTimeMs": {{BaseNow + 2 * HourMs}}, "fraction": 0.5 },
              {
                "id": "{{acctKeyB}}::gemini-5h",
                "resetTimeMs": {{BaseNow + 2 * HourMs}},
                "lastAt": {{BaseNow - 10_000}},
                "checkpoints": [
                  "bad-cp",
                  { "fraction": "not-float" },
                  { "atMs": {{BaseNow - 10_000}}, "fraction": 0.65, "observedTokens": 900, "observedRequests": 3 }
                ]
              }
            ]
            """;

            var parsed = AgyQuotaParser.ParseQuotaSamples(mixedJson, null, BaseNow);
            var truncated = AgyQuotaParser.ParseQuotaSamples("[{\"id\": \"truncated", null, BaseNow);
            var nonArray = AgyQuotaParser.ParseQuotaSamples("{\"unexpected\": 1}", null, BaseNow);
            var leak = FindAnyEmailLeak(parsed, null, ["acctA", "acctB", "local.invalid"]);

            var ok = parsed.HasQuotaData
                && parsed.Pools.Count == 1
                && parsed.Pools[0].Window5h is { } w5
                && Math.Abs(w5.EffectiveFraction - 0.65) < 1e-6
                && w5.ObservedRequests == 3
                && !truncated.HasQuotaData
                && !nonArray.HasQuotaData
                && leak is null;

            return (ok, $"has={parsed.HasQuotaData}, pools={parsed.Pools.Count}, frac={parsed.Pools.FirstOrDefault()?.Window5h?.EffectiveFraction}, trunc={truncated.HasQuotaData}, nonArr={nonArray.HasQuotaData}, leak={leak ?? "none"}");
        });

        // ---- 14e. 局部短别名校验与零邮箱硬隔离 ----
        RunCase("本地短别名严格拒收 '@' 与路径、裁剪至 <=6 字符并回落 Acct N，模型/快照零邮箱泄露", () =>
        {
            var atRejected = AgyQuotaProvider.SanitizeAlias(string.Concat("user", "@", "local"));
            var slashRejected = AgyQuotaProvider.SanitizeAlias("C:/Users/demo");
            var trimmedOk = AgyQuotaProvider.SanitizeAlias("  Main  ");
            var clampedEn = AgyQuotaProvider.SanitizeAlias("PrimaryAccount");
            var clampedZh = AgyQuotaProvider.SanitizeAlias("  主号一二三四五  ");

            var aliasDir = Path.Combine(Path.GetTempPath(), $"shima-alias-{Guid.NewGuid():N}");
            Directory.CreateDirectory(aliasDir);
            try
            {
                var hash1 = AgyQuotaParser.HashOpaqueAccountKey(string.Concat("one", "@", "local.invalid"));
                var hash2 = AgyQuotaParser.HashOpaqueAccountKey(string.Concat("two", "@", "local.invalid"));
                var aliasMap = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [hash1] = "PrimaryLongName",
                    [hash2] = string.Concat("bad", "@", "host"),
                };

                using var aliasProvider = new AgyQuotaProvider(aliasDir, aliasDir, () => BaseNow);
                aliasProvider.SetAliasResolver(k => aliasMap.TryGetValue(k, out var v) ? v : null);

                var w5 = new AgyPoolWindow("gemini-5h", "5h", 0.70, 0.70, BaseNow + 3 * HourMs, BaseNow - 10_000, false, AgyQuotaTone.Ok, 100, 1);
                var pools = new AgyPoolGroup[] { new("gemini", "Gemini", "Gemini", w5, null) };
                var snap = new AgyQuotaSnapshot(
                    Pools: pools,
                    LowestWindow: w5,
                    LowestPoolShortName: "Gemini",
                    OverallTone: AgyQuotaTone.Ok,
                    ActiveModelName: "Gemini 4 Neon (XHigh)",
                    ActiveModelShortName: "G4 Neon · XHigh",
                    TopModels: [],
                    LastQuotaSyncMs: BaseNow - 10_000,
                    BuiltAtMs: BaseNow,
                    HasQuotaData: true,
                    Accounts:
                    [
                        new(1, "Account 1", IsActive: true, pools, BaseNow - 10_000, AccountKey: hash1),
                        new(2, "Account 2", IsActive: false, pools, BaseNow - 10_000, AccountKey: hash2),
                    ]);

                _ = aliasProvider.EvaluateTransitionForTest(snap, BaseNow);
                var current = aliasProvider.CurrentSnapshot!;
                var aliasList = aliasProvider.GetAccountAliasList();
                var label1 = aliasProvider.ResolveAccountLabel(current.Accounts[0]);
                var label2 = aliasProvider.ResolveAccountLabel(current.Accounts[1]);
                var leak = FindAnyEmailLeak(current, null, ["PrimaryLongName", "bad", "local.invalid"]);

                var ok = atRejected == ""
                    && slashRejected == ""
                    && trimmedOk == "Main"
                    && clampedEn == "Primar"
                    && clampedZh == "主号一二三四"
                    && current.Accounts[0].Alias == "Primar"
                    && current.Accounts[1].Alias is null
                    && label1 == "Primar"
                    && label2 == "Acct 2"
                    && aliasList.Count == 2
                    && aliasList[0] == (hash1, 1, "Primar")
                    && aliasList[1] == (hash2, 2, "")
                    && leak is null;

                return (ok, $"san=({atRejected},{slashRejected},{trimmedOk},{clampedEn},{clampedZh}), labels=({label1},{label2}), listCount={aliasList.Count}, leak={leak ?? "none"}");
            }
            finally
            {
                try { Directory.Delete(aliasDir, recursive: true); } catch { }
            }
        });

        // ---- 14f. 运行任务 Phase (Thinking/Tool/Generating/Running) 与 Elapsed 跨轮询计时及空闲清理 ----
        RunCase("RunningTasks 准确映射 Phase、跨轮询累加 Elapsed、完成即清理且 TaskKey 不泄露文件名或路径", () =>
        {
            var taskDir = Path.Combine(Path.GetTempPath(), $"shima-tasks-{Guid.NewGuid():N}");
            Directory.CreateDirectory(taskDir);
            try
            {
                var taskNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var taskNowUtc = DateTimeOffset.FromUnixTimeMilliseconds(taskNow).UtcDateTime;

                var dbThinkPath = Path.Combine(taskDir, "secret-title-think.db");
                var dbToolPath = Path.Combine(taskDir, "secret-title-tool.db");
                var dbGenPath = Path.Combine(taskDir, "secret-title-gen.db");
                var meta = BuildStepMetadataProtobuf(taskNow / 1000L, 0);

                using var wThink = OpenLiveWalConversationDb(
                    dbThinkPath,
                    [(0, BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 1000, 0, 100, "rt1", "ex1", [1], true))],
                    [(1, meta, 1)]);
                using var wTool = OpenLiveWalConversationDb(
                    dbToolPath,
                    [(0, BuildGenerationProtobuf("Claude Opus 5.5 (High)", null, 1000, 0, 100, "rt2", "ex2", [1], true))],
                    [(1, meta, 2)]);
                using var wGen = OpenLiveWalConversationDb(
                    dbGenPath,
                    [(0, BuildGenerationProtobuf("Gemini 4 Hydrogen (XHigh)", null, 1000, 0, 100, "rt3", "ex3", [1], true))],
                    [(1, meta, 8)]);

                File.SetLastWriteTimeUtc(dbThinkPath + "-wal", taskNowUtc.AddSeconds(-1));
                File.SetLastWriteTimeUtc(dbToolPath + "-wal", taskNowUtc.AddSeconds(-2));
                File.SetLastWriteTimeUtc(dbGenPath + "-wal", taskNowUtc.AddSeconds(-3));

                var reader = new AgyUsageReader(() => true);
                var p1 = reader.ProbeRunningConversations(taskDir, taskNow);
                var p2 = reader.ProbeRunningConversations(taskDir, taskNow + 25_000L);
                var summary = reader.ReadUsage(taskDir, taskNow + 40_000L);

                var phasesP1 = p1.RunningTasks.Select(t => t.Phase).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                var noLeaks = p2.RunningTasks.All(t =>
                    t.TaskKey.StartsWith('#')
                    && !t.TaskKey.Contains("secret", StringComparison.OrdinalIgnoreCase)
                    && !t.TaskKey.Contains(taskDir, StringComparison.OrdinalIgnoreCase)
                    && (t.ModelName is null || !t.ModelName.Contains('@')));

                var elapsed25s = p2.RunningTasks.Count == 3
                    && p2.RunningTasks.All(t => t.Elapsed == TimeSpan.FromSeconds(25));
                var elapsed40s = summary.RunningTasks.Count == 3
                    && summary.RunningTasks.All(t => t.Elapsed == TimeSpan.FromSeconds(40));

                // Complete all 3 tasks -> cleared on next probe; restart one -> Elapsed resets to 0
                wThink.AppendStep(2, meta, 3);
                wTool.AppendStep(2, meta, 3);
                wGen.AppendStep(2, meta, 3);
                File.SetLastWriteTimeUtc(dbThinkPath + "-wal", taskNowUtc.AddSeconds(41));
                File.SetLastWriteTimeUtc(dbToolPath + "-wal", taskNowUtc.AddSeconds(41));
                File.SetLastWriteTimeUtc(dbGenPath + "-wal", taskNowUtc.AddSeconds(41));

                var pCleared = reader.ProbeRunningConversations(taskDir, taskNow + 42_000L);
                wGen.AppendStep(3, meta, 8);
                File.SetLastWriteTimeUtc(dbGenPath + "-wal", taskNowUtc.AddSeconds(43));
                var pRestarted = reader.ProbeRunningConversations(taskDir, taskNow + 45_000L);
                var fallbackPhase = AgyUsageReader.MapTaskPhase(null);

                var ok = phasesP1.SequenceEqual(["Generating", "Thinking", "Tool"])
                    && noLeaks
                    && elapsed25s
                    && elapsed40s
                    && pCleared.RunningTasks.Count == 0
                    && pRestarted.RunningTasks.Count == 1
                    && pRestarted.RunningTasks[0] is { Phase: "Generating", ModelName: "G4 Hydrogen · XHigh" }
                    && pRestarted.RunningTasks[0].Elapsed == TimeSpan.Zero
                    && fallbackPhase == "Running";

                return (ok, $"phases=[{string.Join(",", phasesP1)}], e25={elapsed25s}, e40={elapsed40s}, cleared={pCleared.RunningTasks.Count}, restart={pRestarted.RunningTasks.FirstOrDefault()}, fb={fallbackPhase}");
            }
            finally
            {
                try { Directory.Delete(taskDir, recursive: true); } catch { }
            }
        });

        // ---- 14g. 5h 池快速消耗见底 ETA 计算与端到端窗口跟踪 ----
        RunCase("ComputeDepletionEstimate 快速消耗返回精准 ETA，缓慢消耗/微小波动/晚于重置/超4h 返回 null", () =>
        {
            var t0 = DateTimeOffset.FromUnixTimeMilliseconds(BaseNow);

            // Fast drain: 50% -> 35% in 15m => 60%/h => 35/60h = 35m (< 3h reset)
            var fastEta = AgyQuotaProvider.ComputeDepletionEstimate(
                [(t0, 50.0), (t0.AddMinutes(15), 35.0)],
                resetIn: TimeSpan.FromHours(3));

            // Slow drain: 80% -> 76% in 60m => 4%/h < 8%/h => null
            var slowEta = AgyQuotaProvider.ComputeDepletionEstimate(
                [(t0, 80.0), (t0.AddMinutes(60), 76.0)],
                resetIn: TimeSpan.FromHours(3));

            // Tiny drop: 80% -> 78% in 5m => drop 2% < 3% => null
            var tinyDropEta = AgyQuotaProvider.ComputeDepletionEstimate(
                [(t0, 80.0), (t0.AddMinutes(5), 78.0)],
                resetIn: TimeSpan.FromHours(3));

            // Depletes AFTER reset: 40% -> 35% in 15m => 20%/h => 105m >= resetIn 60m => null
            var afterResetEta = AgyQuotaProvider.ComputeDepletionEstimate(
                [(t0, 40.0), (t0.AddMinutes(15), 35.0)],
                resetIn: TimeSpan.FromMinutes(60));

            // Predicted >= 4h: 95% -> 90% in 30m => 10%/h => 9h >= 4h => null
            var over4hEta = AgyQuotaProvider.ComputeDepletionEstimate(
                [(t0, 95.0), (t0.AddMinutes(30), 90.0)],
                resetIn: TimeSpan.FromHours(10));

            // End-to-end provider sliding window
            var etaDir = Path.Combine(Path.GetTempPath(), $"shima-eta-{Guid.NewGuid():N}");
            using var etaProvider = new AgyQuotaProvider(etaDir, etaDir, () => BaseNow);

            static AgyQuotaSnapshot MakeDrainSnap(long nowMs, double gemFrac, long resetAtMs)
            {
                var w = new AgyPoolWindow("gemini-5h", "5h", gemFrac, gemFrac, resetAtMs, nowMs, false, AgyQuotaFormat.ClassifyTone(gemFrac), 1000, 5);
                var pools = new AgyPoolGroup[] { new("gemini", "Gemini", "Gemini", w, null) };
                return new AgyQuotaSnapshot(
                    Pools: pools,
                    LowestWindow: w,
                    LowestPoolShortName: "Gemini",
                    OverallTone: w.Tone,
                    ActiveModelName: "Gemini 4 Neon (XHigh)",
                    ActiveModelShortName: "G4 Neon · XHigh",
                    TopModels: [],
                    LastQuotaSyncMs: nowMs,
                    BuiltAtMs: nowMs,
                    HasQuotaData: true,
                    Accounts: [new(1, "Account 1", true, pools, nowMs, AccountKey: "acct-eta-1")]);
            }

            var resetAt = BaseNow + (3L * HourMs);
            _ = etaProvider.EvaluateTransitionForTest(MakeDrainSnap(BaseNow, 0.50, resetAt), BaseNow);
            _ = etaProvider.EvaluateTransitionForTest(MakeDrainSnap(BaseNow + (5 * 60_000L), 0.45, resetAt), BaseNow + (5 * 60_000L));
            _ = etaProvider.EvaluateTransitionForTest(MakeDrainSnap(BaseNow + (15 * 60_000L), 0.35, resetAt), BaseNow + (15 * 60_000L));
            var snapEta = etaProvider.CurrentSnapshot?.FiveHourEstimatedDepletion;
            var poolEta = etaProvider.CurrentSnapshot?.Pools[0].FiveHourEstimatedDepletion;

            var ok = fastEta == TimeSpan.FromMinutes(35)
                && slowEta is null
                && tinyDropEta is null
                && afterResetEta is null
                && over4hEta is null
                && snapEta == TimeSpan.FromMinutes(35)
                && poolEta == TimeSpan.FromMinutes(35);

            return (ok, $"fast={fastEta}, slow={slowEta}, tiny={tinyDropEta}, afterReset={afterResetEta}, over4h={over4hEta}, snapEta={snapEta}");
        });

        // ---- 14h & 14i. 备号 5h Ready 单次触发 + 主号每 -10% 阈值里程碑（启动静默/防抖/切号/重置）----
        RunCase("MilestoneTriggered：备号 5h Ready 单次边沿触发 + 主号每 -10% 阶梯触发（启动/振荡/回升/切号/重置均不误报）", () =>
        {
            var msDir = Path.Combine(Path.GetTempPath(), $"shima-milestone-{Guid.NewGuid():N}");
            using var provider = new AgyQuotaProvider(msDir, msDir, () => BaseNow);
            provider.SetAliasResolver(key => key switch
            {
                "k-main" => "Main",
                "k-alt2" => "Backup",
                _ => null,
            });

            var events = new List<AgyMilestoneEvent>();
            provider.MilestoneTriggered += ev => events.Add(ev);

            static AgyQuotaSnapshot MakeMultiSnap(
                long nowMs,
                int activeIndex,
                double mainGemFrac,
                long mainResetMs,
                bool mainReset,
                double altReadyFrac,
                bool alt1Reset,
                double alt2Frac,
                long alt2ResetMs,
                bool alt2Reset)
            {
                var mainW = new AgyPoolWindow("gemini-5h", "5h", mainGemFrac, mainReset ? 1.0 : mainGemFrac, mainResetMs, nowMs, mainReset, AgyQuotaFormat.ClassifyTone(mainGemFrac), 100, 1);
                var mainPools = new AgyPoolGroup[] { new("gemini", "Gemini", "Gemini", mainW, null) };

                var alt1W = new AgyPoolWindow("gemini-5h", "5h", altReadyFrac, alt1Reset ? 1.0 : altReadyFrac, nowMs - 10_000, nowMs - 20_000, alt1Reset, AgyQuotaTone.Ok, 100, 1);
                var alt1Pools = new AgyPoolGroup[] { new("gemini", "Gemini", "Gemini", alt1W, null) };

                var alt2W = new AgyPoolWindow("3p-5h", "5h", alt2Frac, alt2Reset ? 1.0 : alt2Frac, alt2ResetMs, nowMs - 5_000, alt2Reset, AgyQuotaFormat.ClassifyTone(alt2Frac), 100, 1);
                var alt2Pools = new AgyPoolGroup[] { new("3p", "Claude", "3P", alt2W, null) };

                var accts = new AgyAccountQuota[]
                {
                    new(1, "Account 1", IsActive: activeIndex == 1, mainPools, nowMs, AccountKey: "k-main"),
                    new(2, "Account 2", IsActive: activeIndex == 2, alt2Pools, nowMs, AccountKey: "k-alt2"),
                    new(3, "Account 3", IsActive: activeIndex == 3, alt1Pools, nowMs, AccountKey: "k-alt3"),
                };
                var activePools = activeIndex == 1 ? mainPools : activeIndex == 2 ? alt2Pools : alt1Pools;

                return new AgyQuotaSnapshot(
                    Pools: activePools,
                    LowestWindow: activePools[0].Window5h,
                    LowestPoolShortName: activePools[0].ShortName,
                    OverallTone: activePools[0].Window5h!.Tone,
                    ActiveModelName: "Gemini 4 Neon (XHigh)",
                    ActiveModelShortName: "G4 Neon · XHigh",
                    TopModels: [],
                    LastQuotaSyncMs: nowMs,
                    BuiltAtMs: nowMs,
                    HasQuotaData: true,
                    Accounts: accts);
            }

            var mainResetAt = BaseNow + 4 * HourMs;
            var alt2ResetAt = BaseNow + 30 * 60_000L;

            // 1) Startup baseline: main=94%, alt2=40% (not ready), alt3=100% (already ready) -> 0 events
            _ = provider.EvaluateTransitionForTest(MakeMultiSnap(BaseNow, 1, 0.94, mainResetAt, false, 1.0, true, 0.40, alt2ResetAt, false), BaseNow);
            var afterStartup = events.Count;

            // 2) Small drop 94% -> 91% (same 90s bucket), alt2 still 40% -> 0 events
            _ = provider.EvaluateTransitionForTest(MakeMultiSnap(BaseNow + 60_000, 1, 0.91, mainResetAt, false, 1.0, true, 0.40, alt2ResetAt, false), BaseNow + 60_000);
            var afterSmallDrop = events.Count;

            // 3) Cross 90% (91% -> 88%) + alt2 transitions 40% -> Ready -> 2 events (QuotaDrop10 88% + AltFiveHourReady Backup)
            _ = provider.EvaluateTransitionForTest(MakeMultiSnap(BaseNow + 120_000, 1, 0.88, mainResetAt, false, 1.0, true, 1.0, alt2ResetAt, true), BaseNow + 120_000);
            var afterFirstCross = events.ToArray();

            // 4) Oscillation 88% -> 90.2% -> 88.5%, alt2 stays Ready -> 0 new events!
            _ = provider.EvaluateTransitionForTest(MakeMultiSnap(BaseNow + 180_000, 1, 0.902, mainResetAt, false, 1.0, true, 1.0, alt2ResetAt, true), BaseNow + 180_000);
            _ = provider.EvaluateTransitionForTest(MakeMultiSnap(BaseNow + 240_000, 1, 0.885, mainResetAt, false, 1.0, true, 1.0, alt2ResetAt, true), BaseNow + 240_000);
            var afterOscillation = events.Count;

            // 5) Step down 88.5% -> 79% -> 69% -> 59% -> 49% -> 39% -> 29% -> 19% -> 9% -> 8 more QuotaDrop10 events
            var dropCountBeforeSteps = events.Count;
            double[] steps = [0.79, 0.69, 0.59, 0.49, 0.39, 0.29, 0.19, 0.09];
            for (var s = 0; s < steps.Length; s++)
            {
                var ts = BaseNow + (300_000L + (s * 60_000L));
                _ = provider.EvaluateTransitionForTest(MakeMultiSnap(ts, 1, steps[s], mainResetAt, false, 1.0, true, 1.0, alt2ResetAt, true), ts);
            }
            var stepEvents = events.Skip(dropCountBeforeSteps).ToArray();

            // 6) Upward recovery 9% -> 15% (same cycle) and full reset 15% -> 100% -> 0 events, and re-arms new cycle
            var countBeforeRecover = events.Count;
            _ = provider.EvaluateTransitionForTest(MakeMultiSnap(BaseNow + 900_000, 1, 0.15, mainResetAt, false, 1.0, true, 1.0, alt2ResetAt, true), BaseNow + 900_000);
            _ = provider.EvaluateTransitionForTest(MakeMultiSnap(BaseNow + 960_000, 1, 1.0, mainResetAt + 5 * HourMs, true, 1.0, true, 1.0, alt2ResetAt, true), BaseNow + 960_000);
            var afterResetCount = events.Count;

            // 7) Account switch (Acct 1 -> Acct 2) -> 0 events
            _ = provider.EvaluateTransitionForTest(MakeMultiSnap(BaseNow + 1_020_000, 2, 0.95, mainResetAt + 5 * HourMs, false, 1.0, true, 0.85, alt2ResetAt + 5 * HourMs, false), BaseNow + 1_020_000);
            var afterSwitchCount = events.Count;

            var ok = afterStartup == 0
                && afterSmallDrop == 0
                && afterFirstCross.Length == 2
                && afterFirstCross.Any(e => e is { Kind: AgyMilestoneKind.AltFiveHourReady, AccountLabel: "Backup", PoolLabel: "Claude 5h", Percent: 100 })
                && afterFirstCross.Any(e => e is { Kind: AgyMilestoneKind.QuotaDrop10, AccountLabel: "Main", PoolLabel: "Gemini 5h", Percent: 88, ActiveModel: "G4 Neon · XHigh" })
                && afterOscillation == 2
                && stepEvents.Length == 8
                && stepEvents.Select(e => e.Percent).SequenceEqual([79, 69, 59, 49, 39, 29, 19, 9])
                && afterResetCount == countBeforeRecover
                && afterSwitchCount == countBeforeRecover;

            return (ok, $"startup={afterStartup}, small={afterSmallDrop}, first2={afterFirstCross.Length}, osc={afterOscillation}, steps=[{string.Join(",", stepEvents.Select(e => e.Percent))}], resetDiff={afterResetCount - countBeforeRecover}, switchDiff={afterSwitchCount - countBeforeRecover}");
        });

        // ---- 14j. agy-powertools 2.19.8+ pendingCheckpoint 优先解析 ----
        RunCase("14j. pendingCheckpoint 较新于 checkpoints 时优先采用", () =>
        {
            var json = $$"""
            [
              {
                "id": "acct@example.com::gemini-5h",
                "resetTimeMs": {{BaseNow + 3 * HourMs}},
                "active": true,
                "lastAt": {{BaseNow - 10_000}},
                "checkpoints": [
                  { "atMs": {{BaseNow - 120_000}}, "fraction": 0.987, "observedTokens": 1000, "observedRequests": 2 }
                ],
                "pendingCheckpoint": {
                  "atMs": {{BaseNow - 10_000}},
                  "fraction": 0.983,
                  "observedTokens": 2400,
                  "observedRequests": 5
                }
              }
            ]
            """;

            var snap = AgyQuotaParser.ParseQuotaSamples(json, null, BaseNow);
            var w = snap.Pools.FirstOrDefault(p => p.Key == "gemini")?.Window5h;
            var ok = w is not null
                && Math.Abs(w.EffectiveFraction - 0.983) < 1e-6
                && w.ObservedTokens == 2400
                && w.ObservedRequests == 5
                && FindAnyEmailLeak(snap, null, ["acct@example.com"]) is null;
            return (ok, $"frac={w?.EffectiveFraction:F4}, tok={w?.ObservedTokens}, req={w?.ObservedRequests}");
        });

        // ---- 14k. 本地 JSON 4 MB 读取上限保护（超限文件安全拒绝且不抛异常，恰好 4 MB 仍正常解析）----
        RunCase("14k. AgyQuotaParser 拒绝超过 4 MB 的本地 JSON 且不抛异常，恰好 4 MB 仍正常解析", () =>
        {
            var sizeDir = Path.Combine(Path.GetTempPath(), $"shima-agy-size-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(sizeDir);
                var validSamplesJson = $$"""
                [
                  {
                    "id": "limit@local.invalid::gemini-5h",
                    "resetTimeMs": {{BaseNow + 2 * HourMs}},
                    "active": true,
                    "lastAt": {{BaseNow - 10_000}},
                    "checkpoints": [
                      { "atMs": {{BaseNow - 10_000}}, "fraction": 0.64, "observedTokens": 1200, "observedRequests": 3 }
                    ]
                  }
                ]
                """;
                var validTimelineJson = """
                [
                  { "email": "limit@local.invalid", "sinceMs": 1000 }
                ]
                """;

                static void WritePaddedJsonFile(string targetPath, string prefixJson, long targetBytes)
                {
                    var prefixBytes = Encoding.UTF8.GetBytes(prefixJson);
                    using var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    fs.Write(prefixBytes, 0, prefixBytes.Length);
                    var remaining = targetBytes - prefixBytes.Length;
                    if (remaining > 0)
                    {
                        var padBlock = new byte[64 * 1024];
                        Array.Fill(padBlock, (byte)' ');
                        while (remaining > 0)
                        {
                            var chunk = (int)Math.Min(padBlock.Length, remaining);
                            fs.Write(padBlock, 0, chunk);
                            remaining -= chunk;
                        }
                    }
                }

                var exactSamplesPath = Path.Combine(sizeDir, "exact-4mb-samples.json");
                var overSamplesPath = Path.Combine(sizeDir, "over-4mb-samples.json");
                var normalSamplesPath = Path.Combine(sizeDir, "normal-samples.json");
                var overTimelinePath = Path.Combine(sizeDir, "over-4mb-timeline.json");

                File.WriteAllText(normalSamplesPath, validSamplesJson, new UTF8Encoding(false));
                WritePaddedJsonFile(exactSamplesPath, validSamplesJson, AgyQuotaParser.MaxJsonFileBytes);
                WritePaddedJsonFile(overSamplesPath, validSamplesJson, (long)AgyQuotaParser.MaxJsonFileBytes + 1);
                WritePaddedJsonFile(overTimelinePath, validTimelineJson, (long)AgyQuotaParser.MaxJsonFileBytes + 1);

                var exactSnap = AgyQuotaParser.ParseFromFiles(exactSamplesPath, null, BaseNow);
                var overSamplesSnap = AgyQuotaParser.ParseFromFiles(overSamplesPath, null, BaseNow);
                var overTimelineSnap = AgyQuotaParser.ParseFromFiles(normalSamplesPath, overTimelinePath, BaseNow);
                var multiWithOverSnap = AgyQuotaParser.ParseFromMultipleFiles(
                    [(overSamplesPath, null), (normalSamplesPath, overTimelinePath)],
                    BaseNow);

                var exactOk = exactSnap.HasQuotaData
                    && exactSnap.Pools.FirstOrDefault(p => p.Key == "gemini")?.Window5h is { EffectiveFraction: >= 0.639 and <= 0.641 };
                var overRejected = !overSamplesSnap.HasQuotaData && overSamplesSnap.Accounts.Count == 0;
                var overTimelineSafe = overTimelineSnap.HasQuotaData && overTimelineSnap.Accounts.Count == 1;
                var multiSafe = multiWithOverSnap.HasQuotaData && multiWithOverSnap.Accounts.Count == 1;

                var ok = exactOk && overRejected && overTimelineSafe && multiSafe;
                return (ok, $"exactOk={exactOk}, overRejected={overRejected}, overTimelineSafe={overTimelineSafe}, multiSafe={multiSafe}");
            }
            finally
            {
                try { if (Directory.Exists(sizeDir)) Directory.Delete(sizeDir, recursive: true); } catch { }
            }
        });

        // ---- 14l. 覆盖索引快探（idx_steps_status + step_type）+ 模型重读 + ReadUsage 增量读取等价性 ----
        RunCase("14l. 覆盖索引快探与增量 ReadUsage 读写等价性验证", () =>
        {
            var optDir = Path.Combine(Path.GetTempPath(), $"shima-agy-opt-{Guid.NewGuid():N}");
            Directory.CreateDirectory(optDir);
            try
            {
                var nowMs = BaseNow;
                var nowUtc = DateTimeOffset.FromUnixTimeMilliseconds(nowMs).UtcDateTime;
                var dbPath = Path.Combine(optDir, "conv-covering.db");
                var stepMeta1 = BuildStepMetadataProtobuf((nowMs - 30_000L) / 1000L, 0);
                var stepMeta2 = BuildStepMetadataProtobuf((nowMs - 5_000L) / 1000L, 0);

                var pathUtf8 = Encoding.UTF8.GetBytes(dbPath + "\0");
                nint db = 0;
                if (SqliteTestNative.OpenV2(pathUtf8, out db, 0x00000002 | 0x00000004, 0) != 0 || db == 0)
                    return (false, "open db failed");

                try
                {
                    ExecOrThrow(db,
                        "PRAGMA journal_mode=WAL;"
                        + "PRAGMA wal_autocheckpoint=0;"
                        + "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB);"
                        + "CREATE TABLE steps (idx INTEGER PRIMARY KEY, step_type INTEGER NOT NULL DEFAULT 0, status INTEGER NOT NULL DEFAULT 0, metadata BLOB);"
                        + "CREATE INDEX idx_steps_status ON steps(status);");

                    var gen1 = BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 1_000, 500, 200, "req-opt-1", "ex-opt", [1], true);
                    InsertBlobRows(db, "INSERT INTO gen_metadata (idx, data) VALUES (?, ?);", [(1, gen1)]);
                    InsertStepRows(db, [(1, stepMeta1, 2), (2, stepMeta1, 3)]);
                    File.SetLastWriteTimeUtc(dbPath + "-wal", nowUtc);

                    var reader = new AgyUsageReader(() => true);

                    // 1) 并行运行态：尾部 idx=2 为 status=3，前一行 idx=1 为 status=2（20 行滑窗内）→ 覆盖索引应检出 Tool
                    var probeParallel = reader.ProbeRunningConversations(optDir, nowMs + 100L);
                    var parallelOk = probeParallel.RunningConversations.Count == 1
                        && probeParallel.RunningConversations[0].Phase == "tool"
                        && probeParallel.RunningConversations[0].ModelName == "Gemini 4 Neon (XHigh)";

                    // 2) 全部完成（超过 20 行）：追加 25 个 status=3 行，验证旧 status=2 越出 20 行滑窗后正确判停
                    var tailDoneRows = Enumerable.Range(3, 25).Select(i => (i, stepMeta1, 3)).ToArray();
                    InsertStepRows(db, tailDoneRows);
                    File.SetLastWriteTimeUtc(dbPath + "-wal", nowUtc.AddSeconds(1));
                    var probeDone = reader.ProbeRunningConversations(optDir, nowMs + 1_100L);
                    var doneOk = probeDone.RunningConversations.Count == 0;

                    // 3) 增量 ReadUsage 等价性：先基线全量读，再追加第 2 代 + step，比对缓存增量读与全新 Reader 全量读
                    var baseSummary = reader.ReadUsage(optDir, nowMs + 1_500L, () => true);
                    var gen2 = BuildGenerationProtobuf("Claude Opus 5.5 (High)", null, 3_000, 0, 500, "req-opt-2", "ex-opt", [28], true);
                    InsertBlobRows(db, "INSERT INTO gen_metadata (idx, data) VALUES (?, ?);", [(2, gen2)]);
                    InsertStepRows(db, [(28, stepMeta2, 8)]);
                    File.SetLastWriteTimeUtc(dbPath + "-wal", nowUtc.AddSeconds(2));

                    var incrSummary = reader.ReadUsage(optDir, nowMs + 2_000L, () => true);
                    var freshReader = new AgyUsageReader(() => true);
                    var freshSummary = freshReader.ReadUsage(optDir, nowMs + 2_000L, () => true);

                    // 验证同代重读能返回最新模型名
                    var fastCached = AgyUsageReader.ReadFastProbeState(dbPath);
                    var fastReuseOk = fastCached.LastStepStatus == 8 && fastCached.LatestModelName == "Claude Opus 5.5 (High)";

                    var tokensIncr = incrSummary.TopModels.Sum(m => m.TotalTokens);
                    var tokensFresh = freshSummary.TopModels.Sum(m => m.TotalTokens);
                    var incrOk = baseSummary.TopModels.Sum(m => m.TotalTokens) == 1_700
                        && tokensIncr == 5_200
                        && tokensIncr == tokensFresh
                        && incrSummary.ActiveModelName == freshSummary.ActiveModelName
                        && incrSummary.RunningConversations.Count == 1
                        && incrSummary.RunningConversations[0].Phase == "generating";

                    var ok = parallelOk && doneOk && incrOk && fastReuseOk;
                    return (ok, $"parallel={parallelOk}, done={doneOk}, incr={incrOk}({tokensIncr}/{tokensFresh}), fastReuse={fastReuseOk}");
                }
                finally
                {
                    if (db != 0) _ = SqliteTestNative.CloseV2(db);
                }
            }
            finally
            {
                try { if (Directory.Exists(optDir)) Directory.Delete(optDir, recursive: true); } catch { }
            }
        });

        // ---- 14m. Wave 2.4b：PrefixTailList 零拷贝前缀共享、不嵌套、同代/跨代增量与全量逐元素等价 ----
        RunCase("14m. Wave 2.4b：AgyUsageReader PrefixTailList 同代零拷贝共享前缀、跨代扁平化且与全量扫描逐元素等价", () =>
        {
            var ptDir = Path.Combine(Path.GetTempPath(), $"islandx_agy_pt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(ptDir);
            try
            {
                var dbPath = Path.Combine(ptDir, "prefix-tail.db");
                var nowMs = BaseNow;
                var step1 = BuildStepMetadataProtobuf((nowMs - 30_000L) / 1000L, 0);
                var step2 = BuildStepMetadataProtobuf((nowMs - 20_000L) / 1000L, 0);
                var step3 = BuildStepMetadataProtobuf((nowMs - 10_000L) / 1000L, 0);
                var step4 = BuildStepMetadataProtobuf((nowMs - 2_000L) / 1000L, 0);

                var pathUtf8 = Encoding.UTF8.GetBytes(dbPath + "\0");
                nint db = 0;
                try
                {
                    var rc = SqliteTestNative.OpenV2(pathUtf8, out db, 0x00000002 | 0x00000004, 0);
                    if (rc != 0 || db == 0) return (false, $"OpenV2 failed rc={rc}");

                    ExecOrThrow(db,
                        "PRAGMA journal_mode=WAL;"
                        + "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB);"
                        + "CREATE TABLE steps (idx INTEGER PRIMARY KEY, step_type INTEGER NOT NULL DEFAULT 0, status INTEGER NOT NULL DEFAULT 0, metadata BLOB);");

                    var g1 = BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 1_000, 100, 50, "req-pt-1", "ex-pt", [1], true);
                    var g2 = BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 2_000, 200, 80, "req-pt-2", "ex-pt", [2], true);
                    var g3a = BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 3_000, 0, 100, "req-pt-3", "ex-pt", [3], true);
                    InsertBlobRows(db, "INSERT INTO gen_metadata (idx, data) VALUES (?, ?);", [(1, g1), (2, g2), (3, g3a)]);
                    InsertStepRows(db, [(1, step1, 3), (2, step2, 3), (3, step3, 8)]);

                    // 1) 初次全量读取：ImmutableEvents 为数组(2)，Events 为 PrefixTailList(3)
                    var state1 = AgyUsageReader.ReadSingleDatabaseWithState(dbPath, null);
                    var initialShapeOk = state1.ImmutableEvents is AgyUsageReader.UsageEvent[] imm1 && imm1.Length == 2
                        && state1.Events is AgyUsageReader.PrefixTailList<AgyUsageReader.UsageEvent>
                        && state1.Events.Count == 3
                        && state1.Events.SequenceEqual(state1.Events.ToList());

                    // 2) 同代就地更新 gen=3：增量读取必须零拷贝复用 state1.ImmutableEvents 引用，并与全量扫描完全一致
                    var g3b = BuildGenerationProtobuf("Gemini 4 Neon (XHigh)", null, 3_500, 150, 220, "req-pt-3", "ex-pt", [3], true);
                    InsertBlobRows(db, "INSERT OR REPLACE INTO gen_metadata (idx, data) VALUES (?, ?);", [(3, g3b)]);
                    var state2Incr = AgyUsageReader.ReadSingleDatabaseWithState(dbPath, state1);
                    var state2Full = AgyUsageReader.ReadSingleDatabaseWithState(dbPath, null);
                    var sameGenZeroCopy = ReferenceEquals(state1.ImmutableEvents, state2Incr.ImmutableEvents);
                    var sameGenEqual = state2Incr.Events.SequenceEqual(state2Full.Events)
                        && state2Incr.ImmutableEvents!.SequenceEqual(state2Full.ImmutableEvents!)
                        && state2Incr.LatestModelName == state2Full.LatestModelName
                        && state2Incr.LastStepStatus == state2Full.LastStepStatus
                        && state2Incr.LatestContext == state2Full.LatestContext;

                    // 3) 追加新代 gen=4：ImmutableEvents 扁平化为 UsageEvent[](3)（绝不嵌套 PrefixTailList），并与全量一致
                    var g4 = BuildGenerationProtobuf("Claude Opus 5.5 (High)", null, 4_000, 500, 300, "req-pt-4", "ex-pt", [4], true);
                    InsertBlobRows(db, "INSERT INTO gen_metadata (idx, data) VALUES (?, ?);", [(4, g4)]);
                    InsertStepRows(db, [(4, step4, 2)]);
                    var state3Incr = AgyUsageReader.ReadSingleDatabaseWithState(dbPath, state2Incr);
                    var state3Full = AgyUsageReader.ReadSingleDatabaseWithState(dbPath, null);
                    var flatImmutable = state3Incr.ImmutableEvents is AgyUsageReader.UsageEvent[] imm3 && imm3.Length == 3;
                    var nextGenEqual = state3Incr.Events.SequenceEqual(state3Full.Events)
                        && state3Incr.ImmutableEvents!.SequenceEqual(state3Full.ImmutableEvents!)
                        && state3Incr.LatestModelName == state3Full.LatestModelName
                        && state3Incr.LastStepStatus == state3Full.LastStepStatus
                        && state3Incr.LatestContext == state3Full.LatestContext;

                    // 4) 越界索引保护
                    var oobThrew = false;
                    try { _ = state3Incr.Events[state3Incr.Events.Count]; }
                    catch (ArgumentOutOfRangeException) { oobThrew = true; }

                    var ok = initialShapeOk && sameGenZeroCopy && sameGenEqual && flatImmutable && nextGenEqual && oobThrew;
                    return (ok, $"shape={initialShapeOk}, zeroCopy={sameGenZeroCopy}, sameEq={sameGenEqual}, flat={flatImmutable}, nextEq={nextGenEqual}, oob={oobThrew}");
                }
                finally
                {
                    if (db != 0) _ = SqliteTestNative.CloseV2(db);
                }
            }
            finally
            {
                try { if (Directory.Exists(ptDir)) Directory.Delete(ptDir, recursive: true); } catch { }
            }
        });

        // ---- 15. STA WPF：原图标复原 + 右侧白色旋转小球空闲摘除（0 CPU）+ 卡片 UI 全项核验 + 可选真图导出 ----
        {
            var shotDir = Environment.GetEnvironmentVariable("SHIMA_AGY_SHOT_DIR");
            var staResults = RunWpfStaVerification(BaseNow, shotDir);
            foreach (var (name, ok, detail) in staResults)
                Check(name, ok, detail);
        }

        AgyContextProgressTests.Run(Check, BaseNow);

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static List<(string Name, bool Ok, string Detail)> RunWpfStaVerification(long baseNow, string? shotDir)
    {
        var results = new List<(string Name, bool Ok, string Detail)>();

        var sta = new Thread(() =>
        {
            try
            {
                EnsureWpfApplication();

                // --- 15a. AgySplitSpinner 独立旋转生命周期 + 并发数字格式化 ---
                var spinner = new AgySplitSpinner();
                var idleBeforeSpin = !spinner.IsAnimating && spinner.AngleDegrees == 0.0 && spinner.RunningCount == 0 && spinner.CountDisplayText == "";
                spinner.SetSpinning(true);
                var spinningActive = spinner.IsAnimating;
                for (var i = 0; i < 25; i++) spinner.Step(0.02);
                var angleAfterSpin = spinner.AngleDegrees;
                spinner.SetSpinning(false);
                spinner.Step(0.05);
                var stoppedCleanly = !spinner.IsAnimating && Math.Abs(spinner.AngleDegrees - angleAfterSpin) < 1e-6;

                var countFormatOk = AgySplitSpinner.FormatCountText(-1) == ""
                    && AgySplitSpinner.FormatCountText(0) == ""
                    && AgySplitSpinner.FormatCountText(1) == ""
                    && AgySplitSpinner.FormatCountText(2) == "2"
                    && AgySplitSpinner.FormatCountText(3) == "3"
                    && AgySplitSpinner.FormatCountText(12) == "12"
                    && AgySplitSpinner.FormatCountText(99) == "99"
                    && AgySplitSpinner.FormatCountText(100) == "99+";
                spinner.SetRunningCount(1);
                var count1Hidden = spinner.RunningCount == 1 && spinner.CountDisplayText == "";
                spinner.SetRunningCount(2);
                var count2Shown = spinner.RunningCount == 2 && spinner.CountDisplayText == "2";
                spinner.SetRunningCount(12);
                var count12Shown = spinner.RunningCount == 12 && spinner.CountDisplayText == "12";
                spinner.SetRunningCount(105);
                var countCapShown = spinner.RunningCount == 105 && spinner.CountDisplayText == "99+";
                spinner.Reset();
                var countResetClean = spinner.RunningCount == 0 && spinner.CountDisplayText == "";

                results.Add((
                    "AgySplitSpinner 白色旋转指示器启停受控、角度平滑推进且并发 ≥ 2 正确显示数字",
                    idleBeforeSpin && spinningActive && angleAfterSpin > 120.0 && stoppedCleanly
                        && countFormatOk && count1Hidden && count2Shown && count12Shown && countCapShown && countResetClean,
                    $"idle={idleBeforeSpin}, active={spinningActive}, angle={angleAfterSpin:F1}, stopped={stoppedCleanly}, "
                    + $"fmt={countFormatOk}, c1={count1Hidden}, c2={count2Shown}, c12={count12Shown}, cap={countCapShown}, reset={countResetClean}"));

                // --- 15b. IslandWindow 左侧原字形复原 + 右侧白色旋转小球弹出/与定位共存/空闲 0 CPU 摘除 ---
                var win = new Shima.IslandWindow();
                try
                {
                    var toneGreen = Color.FromRgb(0x34, 0xC7, 0x59);
                    var agyRunningPeek = new IslandActivity
                    {
                        Id = "agy-quota:peek",
                        ProviderId = AgyQuotaProvider.ProviderKey,
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE9D9",
                        Title = "G4 Neon · XHigh",
                        Subtitle = "G 5h 83% · 4h 57m",
                        Progress = 0.83,
                        AccentColor = toneGreen,
                        WantsMainSlot = true,
                    };

                    win.SetActivityForTest(agyRunningPeek, agyRunningOverride: true);
                    for (var i = 0; i < 90; i++) win.StepRenderFrameForTest(0.016);

                    var oldGlyphRestored = win.CompactGlyph.Visibility == Visibility.Visible
                        && win.CompactGlyph.Text == "\uE9D9"
                        && win.CompactArtBackdrop.Visibility == Visibility.Visible
                        && win.CompactGlyph.Foreground is SolidColorBrush scb
                        && scb.Color == toneGreen;
                    var orbRunning = win.IsAgySpinnerDisplayed
                        && win.AgySpinner.IsAnimating
                        && win.AgySpinner.Opacity > 0.95
                        && win.AgySpinner.AngleDegrees > 60.0
                        && win.IsAgyAnimating
                        && win.IsRenderHooked;

                    // Optional screenshot #1: collapsed pill with restored left icon + right detached white spinner orb
                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        var pillPath = Path.Combine(shotDir, "agy-v3-pill-running-orb.png");
                        var (pillOk, pillInfo) = RenderIslandToPng(win.IslandBody, pillPath, canvasW: 640, canvasH: 140, cropW: 480, cropH: 84, scale: 2.0);
                        results.Add(("截图 1 渲染并验证非纯色（原图标 + 右侧白色旋转小球）", pillOk, pillInfo));
                    }

                    // Privacy indicator (Location) takes priority while active, then hands back seamlessly to white spinner orb
                    win.SetPrivacyDemoOverride(new PrivacyStatus(CameraActive: false, MicrophoneActive: false, LocationActive: true));
                    for (var i = 0; i < 90; i++) win.StepRenderFrameForTest(0.016);
                    var privacyWon = win.PrivacySplitPanel.Opacity > 0.95
                        && win.AgySpinner.Opacity == 0.0
                        && !win.IsAgyAnimating
                        && !win.IsRenderHooked;

                    win.SetPrivacyDemoOverride(default(PrivacyStatus));
                    for (var i = 0; i < 90; i++) win.StepRenderFrameForTest(0.016);
                    var spinnerResumedAfterPrivacy = win.IsAgySpinnerDisplayed
                        && win.AgySpinner.IsAnimating
                        && win.AgySpinner.Opacity > 0.95
                        && win.IsAgyAnimating
                        && win.IsRenderHooked;

                    // Stop running -> right orb smoothly retracts -> automatic UnhookRender() (0 idle CPU)
                    win.SetAgyRunningForTest(false);
                    for (var i = 0; i < 200 && win.IsRenderHooked; i++)
                        win.StepRenderFrameForTest(0.016);

                    var unhookedOnIdle = !win.IsAgySpinnerDisplayed
                        && !win.AgySpinner.IsAnimating
                        && win.AgySpinner.Opacity == 0.0
                        && !win.IsAgyAnimating
                        && !win.IsRenderHooked;

                    // Switch back to Clock -> default glyph brush restored and stays unhooked
                    win.SetActivityForTest(new IslandActivity
                    {
                        Id = "clock:now",
                        ProviderId = "clock",
                        Priority = ActivityPriority.Low,
                        Glyph = "\uE823",
                        Title = "12:00",
                        Subtitle = "Mon",
                    }, agyRunningOverride: false);
                    for (var i = 0; i < 160 && win.IsRenderHooked; i++)
                        win.StepRenderFrameForTest(0.016);
                    var clockRestored = win.CompactGlyph.Visibility == Visibility.Visible
                        && win.CompactGlyph.Foreground is SolidColorBrush clockBrush
                        && clockBrush.Color != toneGreen
                        && !win.IsAgyAnimating
                        && !win.IsRenderHooked;

                    results.Add((
                        "IslandWindow 左侧原图标复原 + 右侧白色旋转小球弹出/让位定位/停稳自动 UnhookRender（0 空闲 CPU）",
                        oldGlyphRestored && orbRunning && privacyWon && spinnerResumedAfterPrivacy && unhookedOnIdle && clockRestored,
                        $"oldGlyph={oldGlyphRestored}, orbRun={orbRunning}, privWon={privacyWon}, resumed={spinnerResumedAfterPrivacy}, unhookIdle={unhookedOnIdle}, clock={clockRestored}"));

                    // --- 15c. 展开卡片 UI 控件树全项校验（Active / Standby / Idle / Wrap 无裁切） ---
                    // Re-pin collapsed pill text before expanding so we can prove account switch never mutates pill
                    win.SetActivityForTest(agyRunningPeek, agyRunningOverride: true);
                    for (var i = 0; i < 20; i++) win.StepRenderFrameForTest(0.016);
                    var pillTitleBefore = win.CompactTitle.Text;
                    var pillSubBefore = win.CompactSubtitle.Text;

                    var demoSnap = AgyQuotaProvider.CreateDemoSnapshot(baseNow);
                    win.RenderAgyQuotaSnapshotForTest(demoSnap, baseNow, resetSelectedAccount: true);
                    win.AgyQuotaContent.UpdateLayout();

                    var activeTexts = new List<string>();
                    CollectVisibleTexts(win.AgyQuotaContent, activeTexts);
                    var activeCjk = activeTexts.FirstOrDefault(ContainsCjk);
                    var activeEmail = activeTexts.FirstOrDefault(t => t.Contains('@'));
                    var activeDesiredH = win.AgyQuotaBody.DesiredSize.Height;
                    var activeFits = activeDesiredH > 0
                        && (activeDesiredH + (2 * win.AgyQuotaVerticalPadding)) <= win.AgyQuotaTargetHeight + 1.0;

                    var activeOk = activeCjk is null
                        && activeEmail is null
                        && win.SelectedAgyQuotaAccountIndex == 2
                        && win.AgyQuotaActiveBadge.Visibility == Visibility.Visible
                        && win.AgyQuotaActiveBadge.Children.Count == 2
                        && activeTexts.Contains("AGY Quota")
                        && activeTexts.Contains("G4 Neon · XHigh ×2")
                        && activeTexts.Contains("Opus 5.5 · High")
                        && activeTexts.Contains("Model Usage (7d)")
                        && activeTexts.Contains("Active")
                        && activeTexts.Contains("Acct 1")
                        && activeTexts.Contains("Acct 2")
                        && activeTexts.Any(t => t.StartsWith("Alt: 5h Ready · 7d ", StringComparison.Ordinal))
                        && win.AgyQuotaModelsSection.Visibility == Visibility.Visible
                        && activeFits;

                    results.Add((
                        "展开卡片 Active 视图：零中文/零邮箱、多胶囊合并 ×N、双号分段栏、Alt 备号摘要且无底边裁切",
                        activeOk,
                        $"idx={win.SelectedAgyQuotaAccountIndex}, badges={win.AgyQuotaActiveBadge.Children.Count}, cjk={activeCjk ?? "none"}, email={activeEmail ?? "none"}, desiredH={activeDesiredH:F1}, targetH={win.AgyQuotaTargetHeight:F1}, footer='{win.AgyQuotaFooterSummary.Text}', texts=[{string.Join(" | ", activeTexts.Take(20))}]"));

                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        var canvasH = Math.Max(140.0, win.IslandBody.Height > 0 && double.IsFinite(win.IslandBody.Height) ? win.IslandBody.Height : Math.Ceiling(win.AgyQuotaTargetHeight) + 48.0);
                        var activeCardPath = Path.Combine(shotDir, "agy-v2-card-active.png");
                        var (aOk, aInfo) = RenderIslandToPng(win.IslandBody, activeCardPath, canvasW: 640, canvasH: canvasH, cropW: 484, cropH: (int)Math.Ceiling(win.AgyQuotaTargetHeight) + 32, scale: 2.0);
                        results.Add(("截图 2 渲染并验证非纯色（展开卡片 Active 多胶囊+双号切换+Alt 摘要）", aOk, aInfo));
                    }

                    // Switch to Standby account (Account 1) -> pure local card view switch
                    var switched = win.SelectAgyQuotaAccountForTest(1, baseNow);
                    win.AgyQuotaContent.UpdateLayout();

                    var standbyTexts = new List<string>();
                    CollectVisibleTexts(win.AgyQuotaContent, standbyTexts);
                    var standbyCjk = standbyTexts.FirstOrDefault(ContainsCjk);
                    var standbyEmail = standbyTexts.FirstOrDefault(t => t.Contains('@'));
                    var standbyDesiredH = win.AgyQuotaBody.DesiredSize.Height;
                    var standbyFits = standbyDesiredH > 0
                        && (standbyDesiredH + (2 * win.AgyQuotaVerticalPadding)) <= win.AgyQuotaTargetHeight + 1.0;
                    var pillUntouched = win.CompactTitle.Text == pillTitleBefore
                        && win.CompactSubtitle.Text == pillSubBefore;

                    var standbyOk = switched
                        && win.SelectedAgyQuotaAccountIndex == 1
                        && standbyCjk is null
                        && standbyEmail is null
                        && win.AgyQuotaSyncText.Text.StartsWith("Cached · ", StringComparison.Ordinal)
                        && standbyTexts.Contains("100%")
                        && standbyTexts.Contains("Ready")
                        && win.AgyQuotaModelsSection.Visibility == Visibility.Collapsed
                        && win.AgyQuotaFooterSummary.Text == "Standby view · Pill tracks Active"
                        && pillUntouched
                        && standbyFits;

                    results.Add((
                        "展开卡片 Standby 视图：方案 2A 切换显示 Cached/100%·Ready、隐藏本地消耗、不动收起胶囊且零中文无裁切",
                        standbyOk,
                        $"switched={switched}, idx={win.SelectedAgyQuotaAccountIndex}, sync='{win.AgyQuotaSyncText.Text}', footer='{win.AgyQuotaFooterSummary.Text}', modelsVis={win.AgyQuotaModelsSection.Visibility}, pillSame={pillUntouched}, desiredH={standbyDesiredH:F1}, targetH={win.AgyQuotaTargetHeight:F1}, cjk={standbyCjk ?? "none"}"));

                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        var canvasH = Math.Max(140.0, win.IslandBody.Height > 0 && double.IsFinite(win.IslandBody.Height) ? win.IslandBody.Height : Math.Ceiling(win.AgyQuotaTargetHeight) + 48.0);
                        var standbyCardPath = Path.Combine(shotDir, "agy-v2-card-standby.png");
                        var (sOk, sInfo) = RenderIslandToPng(win.IslandBody, standbyCardPath, canvasW: 640, canvasH: canvasH, cropW: 484, cropH: (int)Math.Ceiling(win.AgyQuotaTargetHeight) + 32, scale: 2.0);
                        results.Add(("截图 3 渲染并验证非纯色（展开卡片 Standby 视图 Cached + 100% Ready）", sOk, sInfo));
                    }

                    // Idle single-capsule fallback + multi-line wrap no-clipping stress test
                    var idleSnap = demoSnap with { Running = [] };
                    win.RenderAgyQuotaSnapshotForTest(idleSnap, baseNow, resetSelectedAccount: true);
                    win.AgyQuotaContent.UpdateLayout();
                    var idleBadgeTexts = new List<string>();
                    CollectVisibleTexts(win.AgyQuotaActiveBadge, idleBadgeTexts);
                    var idleCapsuleOk = win.AgyQuotaActiveBadge.Visibility == Visibility.Visible
                        && win.AgyQuotaActiveBadge.Children.Count == 1
                        && idleBadgeTexts.SequenceEqual(["G4 Neon · XHigh"]);

                    var wrappedRunning = new AgyRunningConversation[]
                    {
                        new("w1", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "generating"),
                        new("w2", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "tool"),
                        new("w3", "Claude Opus 5.5 (High)", "Opus 5.5 · High", "3p", "generating"),
                        new("w4", "Gemini 4 Hydrogen (XHigh)", "G4 Hydrogen · XHigh", "gemini", "generating"),
                        new("w5", "Claude Sonnet 5.5 (Medium)", "Sonnet 5.5 · Med", "3p", "tool"),
                    };
                    var wrapSnap = demoSnap with { Running = wrappedRunning };
                    win.RenderAgyQuotaSnapshotForTest(wrapSnap, baseNow, resetSelectedAccount: true);
                    win.AgyQuotaContent.UpdateLayout();
                    var wrapDesiredH = win.AgyQuotaBody.DesiredSize.Height;
                    var wrapFits = wrapDesiredH > 0
                        && (wrapDesiredH + (2 * win.AgyQuotaVerticalPadding)) <= win.AgyQuotaTargetHeight + 1.0
                        && win.AgyQuotaActiveBadge.Children.Count == 4;

                    results.Add((
                        "多胶囊空闲回落单枚低对比胶囊，且 4 模型多行换行时卡片动态增高不裁切底边",
                        idleCapsuleOk && wrapFits,
                        $"idleOk={idleCapsuleOk} ([{string.Join(",", idleBadgeTexts)}]), wrapDesiredH={wrapDesiredH:F1}, wrapTargetH={win.AgyQuotaTargetHeight:F1}, wrapBadges={win.AgyQuotaActiveBadge.Children.Count}"));

                    // Silky animated account-switch test: top-anchored (zero header jump), snapshot cross-fade, smooth non-bouncy height glide, clean unhook on rest
                    win.RenderAgyQuotaSnapshotForTest(demoSnap, baseNow, resetSelectedAccount: true);
                    win.AgyQuotaContent.UpdateLayout();
                    var activeScreenTop = win.AgyQuotaShift.Y + win.LayoutShift.Y;

                    var animToStandby = win.SelectAgyQuotaAccountAnimatedForTest(1, baseNow);
                    var swapStarted = win.IsAgySwitchTransitionActive && win.IsRenderHooked;
                    var maxTopDrift = 0.0;
                    var midFadeBodyOp = -1.0;
                    for (var i = 0; i < 160 && win.IsRenderHooked; i++)
                    {
                        win.StepRenderFrameForTest(0.016);
                        var screenTop = win.AgyQuotaShift.Y + win.LayoutShift.Y;
                        var drift = Math.Abs(screenTop - activeScreenTop);
                        if (drift > maxTopDrift) maxTopDrift = drift;
                        if (i == 6) midFadeBodyOp = win.AgyQuotaBody.Opacity;
                    }
                    var settledStandby = !win.IsAgySwitchTransitionActive
                        && !win.IsRenderHooked
                        && win.AgyQuotaSwapSnapshot.Visibility == Visibility.Collapsed
                        && win.AgyQuotaBody.Opacity == 1.0;

                    var animToActive = win.SelectAgyQuotaAccountAnimatedForTest(2, baseNow);
                    var swapBackStarted = win.IsAgySwitchTransitionActive && win.IsRenderHooked;
                    for (var i = 0; i < 160 && win.IsRenderHooked; i++)
                    {
                        win.StepRenderFrameForTest(0.016);
                        var screenTop = win.AgyQuotaShift.Y + win.LayoutShift.Y;
                        var drift = Math.Abs(screenTop - activeScreenTop);
                        if (drift > maxTopDrift) maxTopDrift = drift;
                    }
                    var settledBack = !win.IsAgySwitchTransitionActive
                        && !win.IsRenderHooked
                        && win.AgyQuotaBody.Opacity == 1.0;

                    results.Add((
                        "切号动画顶边全程稳固（零垂直跳移）、触发快照交叉淡化且停稳后自动释放快照并 UnhookRender",
                        animToStandby && swapStarted && midFadeBodyOp is > 0.0 and < 1.0 && settledStandby
                        && animToActive && swapBackStarted && settledBack && maxTopDrift < 0.2,
                        $"start=({swapStarted},{swapBackStarted}), midOp={midFadeBodyOp:F2}, settled=({settledStandby},{settledBack}), maxTopDrift={maxTopDrift:F3}px"));

                    // 15c-2: 卡片展开期间数据刷新过渡动画验证（同值静默 / 仅时间微变不抖整卡 / 数据变化柔和交叉淡化零重影 / 变高顶边零漂移）
                    var syncBeforeNoop = win.AgyQuotaSyncText.Text;
                    var noopRefreshed = win.RefreshAgyQuotaSnapshotAnimatedForTest(demoSnap, baseNow);
                    var noopOk = !noopRefreshed && !win.IsAgySwitchTransitionActive && !win.IsRenderHooked;

                    var syncOnlySnap = demoSnap with { LastQuotaSyncMs = baseNow - (3 * 60_000L) };
                    var syncOnlyRefreshed = win.RefreshAgyQuotaSnapshotAnimatedForTest(syncOnlySnap, baseNow);
                    var syncOnlyOk = !syncOnlyRefreshed
                        && !win.IsAgySwitchTransitionActive
                        && !win.IsRenderHooked
                        && win.AgyQuotaSyncText.Text != syncBeforeNoop
                        && win.AgyQuotaSyncText.Text.Contains("3m ago", StringComparison.Ordinal);

                    // 实质数据变化（同高度：首个配额池 5h 余量降至 18% Warning）
                    var updatedGem5h = demoSnap.Pools[0].Window5h! with
                    {
                        EffectiveFraction = 0.18,
                        RawFraction = 0.18,
                        Tone = AgyQuotaTone.Warning,
                    };
                    var updatedPools = demoSnap.Pools
                        .Select((p, idx) => idx == 0 ? p with { Window5h = updatedGem5h } : p)
                        .ToList();
                    var updatedAccounts = demoSnap.Accounts
                        .Select(a => a.IsActive ? a with { Pools = updatedPools } : a)
                        .ToList();
                    var dataChangedSnap = demoSnap with
                    {
                        Pools = updatedPools,
                        Accounts = updatedAccounts,
                        LastQuotaSyncMs = baseNow,
                    };
                    var dataRefreshStarted = win.RefreshAgyQuotaSnapshotAnimatedForTest(dataChangedSnap, baseNow);
                    var startNoGhost = dataRefreshStarted
                        && win.IsAgySwitchTransitionActive
                        && win.IsRenderHooked
                        && win.AgyQuotaBody.Opacity == 0.0
                        && win.AgyQuotaSwapSnapshot.Visibility == Visibility.Visible
                        && win.AgyQuotaSwapSnapshot.Opacity == 1.0;

                    var refreshMidOp = -1.0;
                    var refreshMaxDrift = 0.0;
                    for (var i = 0; i < 160 && win.IsRenderHooked; i++)
                    {
                        win.StepRenderFrameForTest(0.016);
                        var screenTop = win.AgyQuotaShift.Y + win.LayoutShift.Y;
                        var drift = Math.Abs(screenTop - activeScreenTop);
                        if (drift > refreshMaxDrift) refreshMaxDrift = drift;
                        if (i == 6) refreshMidOp = win.AgyQuotaBody.Opacity;
                    }
                    var dataRefreshSettled = !win.IsAgySwitchTransitionActive
                        && !win.IsRenderHooked
                        && win.AgyQuotaSwapSnapshot.Visibility == Visibility.Collapsed
                        && win.AgyQuotaSwapSnapshot.Source is null
                        && win.AgyQuotaBody.Opacity == 1.0;

                    // 变高度实质刷新：清空运行模型队列（胶囊行收缩，卡片变矮），同时交叉淡化且顶边锚定零跳动
                    var prevHBeforeShrink = win.AgyQuotaTargetHeight;
                    var idleRefreshSnap = dataChangedSnap with
                    {
                        Running = [],
                        ActiveModelShortName = null,
                    };
                    var heightRefreshStarted = win.RefreshAgyQuotaSnapshotAnimatedForTest(idleRefreshSnap, baseNow);
                    var heightShrank = win.AgyQuotaTargetHeight < prevHBeforeShrink - 1.0;
                    for (var i = 0; i < 160 && win.IsRenderHooked; i++)
                    {
                        win.StepRenderFrameForTest(0.016);
                        var screenTop = win.AgyQuotaShift.Y + win.LayoutShift.Y;
                        var drift = Math.Abs(screenTop - activeScreenTop);
                        if (drift > refreshMaxDrift) refreshMaxDrift = drift;
                    }
                    var heightRefreshSettled = heightRefreshStarted
                        && heightShrank
                        && !win.IsAgySwitchTransitionActive
                        && !win.IsRenderHooked
                        && win.AgyQuotaBody.Opacity == 1.0
                        && refreshMaxDrift < 0.2;

                    results.Add((
                        "额度刷新过渡动画：同值静默、仅时间微变原位更新、数据变更柔和交叉淡化零重影且变高顶边零漂移",
                        noopOk && syncOnlyOk && startNoGhost && refreshMidOp is > 0.0 and < 1.0
                        && dataRefreshSettled && heightRefreshSettled,
                        $"noop={noopOk}, syncOnly={syncOnlyOk}('{win.AgyQuotaSyncText.Text}'), startNoGhost={startNoGhost}, "
                        + $"midOp={refreshMidOp:F2}, settled={dataRefreshSettled}, heightRefresh={heightRefreshSettled}(h:{prevHBeforeShrink:F0}->{win.AgyQuotaTargetHeight:F0},drift={refreshMaxDrift:F3}px)"));
                }
                finally
                {
                    win.Close();
                }

                // --- 15c-bis. Wave 2.5a：AgySplitSpinner 按需调色板（冷启动 0 预建、跨主题/告警/1x+2x DPI 实绘与计数色守恒）---
                {
                    AgySplitSpinner.ClearPaletteCacheForTest();
                    var lazySpinner = new AgySplitSpinner();
                    var zeroOnCtor = AgySplitSpinner.BuiltPaletteCountForTest == 0;

                    static int RenderAndCountAlpha(AgySplitSpinner sp, int px, double dpi)
                    {
                        sp.Measure(new Size(AgySplitSpinner.CanvasSize, AgySplitSpinner.CanvasSize));
                        sp.Arrange(new Rect(0, 0, AgySplitSpinner.CanvasSize, AgySplitSpinner.CanvasSize));
                        sp.UpdateLayout();
                        var rtb = new RenderTargetBitmap(px, px, dpi, dpi, PixelFormats.Pbgra32);
                        rtb.Render(sp);
                        var buf = new byte[px * px * 4];
                        rtb.CopyPixels(buf, px * 4, 0);
                        var nz = 0;
                        for (var idx = 3; idx < buf.Length; idx += 4)
                            if (buf[idx] > 0) nz++;
                        return nz;
                    }

                    lazySpinner.SetRunningCount(3);
                    var dark1xNz = RenderAndCountAlpha(lazySpinner, 24, 96.0);
                    var countAfterDark = AgySplitSpinner.BuiltPaletteCountForTest;

                    lazySpinner.SetLightSurface(true);
                    lazySpinner.SetAlertTone(AgyContextTone.Warning);
                    var lightWarn2xNz = RenderAndCountAlpha(lazySpinner, 48, 192.0);
                    var countAfterWarn = AgySplitSpinner.BuiltPaletteCountForTest;

                    lazySpinner.SetAlertTone(AgyContextTone.Critical);
                    var lightCrit2xNz = RenderAndCountAlpha(lazySpinner, 48, 192.0);
                    var countAfterCrit = AgySplitSpinner.BuiltPaletteCountForTest;

                    var countColorsOk = AgySplitSpinner.GetCountBrushColorForTest(false) == Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF)
                        && AgySplitSpinner.GetCountBrushColorForTest(true) == Color.FromArgb(0xFA, 0x1D, 0x1D, 0x1F);

                    var ok = zeroOnCtor
                        && countAfterDark == 1 && countAfterWarn == 2 && countAfterCrit == 3
                        && dark1xNz > 40 && lightWarn2xNz > 160 && lightCrit2xNz > 160
                        && countColorsOk;
                    results.Add((
                        "Wave 2.5a：AgySplitSpinner 按需构建 (Light,Tone) 调色板、支持 1x/2x DPI 实绘且计数色恒定",
                        ok,
                        $"zeroCtor={zeroOnCtor}, palettes={countAfterDark}->{countAfterWarn}->{countAfterCrit}, px={dark1xNz}/{lightWarn2xNz}/{lightCrit2xNz}, countColors={countColorsOk}"));
                }

                // --- 15d. 长卡片（AGY Quota + Shelf）展开顺序与收起零闪烁原子回收回归校验 ---
                var flashWin = new Shima.IslandWindow();
                var shelfTmpDir = Path.Combine(Path.GetTempPath(), $"shima-shelf-flash-{Guid.NewGuid():N}");
                var winHeightDesc = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
                    FrameworkElement.HeightProperty, typeof(Shima.IslandWindow));
                var bodyHeightDesc = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
                    FrameworkElement.HeightProperty, typeof(Grid));
                var resizeLog = new List<(string Which, double WinH, double BodyH)>();
                var inStepFrame = false;
                var windowShrunkDuringStep = false;
                var prevWinH = flashWin.Height;

                EventHandler onWinHeightChanged = (_, _) =>
                {
                    var curH = flashWin.Height;
                    resizeLog.Add(("Window", curH, flashWin.IslandBody.Height));
                    if (inStepFrame && curH < prevWinH - 0.5)
                        windowShrunkDuringStep = true;
                    prevWinH = curH;
                };
                EventHandler onBodyHeightChanged = (_, _) =>
                {
                    resizeLog.Add(("Body", flashWin.Height, flashWin.IslandBody.Height));
                };

                winHeightDesc?.AddValueChanged(flashWin, onWinHeightChanged);
                bodyHeightDesc?.AddValueChanged(flashWin.IslandBody, onBodyHeightChanged);

                try
                {
                    var clockActivity = new IslandActivity
                    {
                        Id = "clock:now",
                        ProviderId = "clock",
                        Priority = ActivityPriority.Low,
                        Glyph = "\uE823",
                        Title = "12:00",
                        Subtitle = "Mon",
                    };
                    flashWin.SetActivityForTest(clockActivity, agyRunningOverride: false);
                    for (var i = 0; i < 160 && flashWin.IsRenderHooked; i++)
                        flashWin.StepRenderFrameForTest(0.016);
                    FlushDispatcher(DispatcherPriority.Background);

                    // 15d-1: AGY Quota expand grow order (Window.Height grows BEFORE IslandBody.Height)
                    resizeLog.Clear();
                    prevWinH = flashWin.Height;
                    var flashDemoSnap = AgyQuotaProvider.CreateDemoSnapshot(baseNow);
                    flashWin.RenderAgyQuotaSnapshotForTest(flashDemoSnap, baseNow, resetSelectedAccount: true);
                    flashWin.AgyQuotaContent.UpdateLayout();

                    var agyWinGrowIdx = resizeLog.FindIndex(e => e.Which == "Window" && e.WinH > flashWin.IdleWindowHeight + 0.5);
                    var agyBodyGrowIdx = resizeLog.FindIndex(e => e.Which == "Body" && e.BodyH > flashWin.DefaultCanvasHeight + 0.5);
                    var agyGrowOrderOk = agyWinGrowIdx >= 0
                        && agyBodyGrowIdx > agyWinGrowIdx
                        && Math.Abs(resizeLog[agyWinGrowIdx].BodyH - flashWin.DefaultCanvasHeight) < 0.5
                        && flashWin.CanvasHeight > flashWin.DefaultCanvasHeight + 0.5
                        && ((int)Math.Round(flashWin.CanvasHeight) & 1) == 0
                        && Math.Abs(flashWin.LayoutShift.Y - (-((flashWin.CanvasHeight - flashWin.CurrentHeight) / 2.0))) < 0.02;

                    // 15d-2: AGY Quota collapse zero-flash & atomic canvas shrink + deferred Window.Height shrink
                    resizeLog.Clear();
                    windowShrunkDuringStep = false;
                    prevWinH = flashWin.Height;
                    var maxAgyCollapseMismatch = 0.0;
                    var agyBodySyncedAllFrames = true;
                    var agyObservedCanvasShrink = false;
                    var agyShrinkFrameWinStillTall = false;
                    var agyShrinkFrameContentCollapsed = false;
                    var agyShrinkFrameDeferredPending = false;
                    var prevCanvasH = flashWin.CanvasHeight;

                    flashWin.ToggleExpanded();
                    for (var i = 0; i < 300 && flashWin.IsRenderHooked; i++)
                    {
                        inStepFrame = true;
                        flashWin.StepRenderFrameForTest(0.016);
                        inStepFrame = false;

                        var expectedShift = -((flashWin.CanvasHeight - flashWin.CurrentHeight) / 2.0);
                        var mismatch = Math.Abs(flashWin.LayoutShift.Y - expectedShift);
                        if (mismatch > maxAgyCollapseMismatch) maxAgyCollapseMismatch = mismatch;
                        if (Math.Abs(flashWin.IslandBody.Height - flashWin.CanvasHeight) > 0.02)
                            agyBodySyncedAllFrames = false;

                        if (prevCanvasH > flashWin.DefaultCanvasHeight + 0.5 && flashWin.CanvasHeight <= flashWin.DefaultCanvasHeight + 0.5)
                        {
                            agyObservedCanvasShrink = true;
                            agyShrinkFrameWinStillTall = flashWin.Height > flashWin.IdleWindowHeight + 0.5;
                            agyShrinkFrameContentCollapsed = flashWin.AgyQuotaContent.Visibility == Visibility.Collapsed;
                            agyShrinkFrameDeferredPending = flashWin.IsWindowHeightUpdatePending;
                        }
                        prevCanvasH = flashWin.CanvasHeight;
                    }

                    var agyUnhookedBeforeFlush = !flashWin.IsRenderHooked
                        && Math.Abs(flashWin.CanvasHeight - flashWin.DefaultCanvasHeight) < 0.5
                        && flashWin.Height > flashWin.IdleWindowHeight + 0.5
                        && flashWin.IsWindowHeightUpdatePending;

                    FlushDispatcher(DispatcherPriority.Background);

                    var agyWinRestoredAfterFlush = Math.Abs(flashWin.Height - flashWin.IdleWindowHeight) < 0.5
                        && !flashWin.IsWindowHeightUpdatePending
                        && !flashWin.IsRenderHooked
                        && Math.Abs(flashWin.LayoutShift.Y - (-((flashWin.CanvasHeight - flashWin.CurrentHeight) / 2.0))) < 0.02;

                    results.Add((
                        "AGY 长卡片展开先扩 Window 后扩画布，收起全程 LayoutShift 零错位、画布原子回收、延后缩窗且空闲 UnhookRender",
                        agyGrowOrderOk
                        && !windowShrunkDuringStep
                        && maxAgyCollapseMismatch < 0.02
                        && agyBodySyncedAllFrames
                        && agyObservedCanvasShrink
                        && agyShrinkFrameWinStillTall
                        && agyShrinkFrameContentCollapsed
                        && agyShrinkFrameDeferredPending
                        && agyUnhookedBeforeFlush
                        && agyWinRestoredAfterFlush,
                        $"growOk={agyGrowOrderOk}(winIdx={agyWinGrowIdx},bodyIdx={agyBodyGrowIdx}), syncShrink={windowShrunkDuringStep}, "
                        + $"maxShiftErr={maxAgyCollapseMismatch:F4}, bodySync={agyBodySyncedAllFrames}, shrank=({agyObservedCanvasShrink},{agyShrinkFrameWinStillTall},{agyShrinkFrameContentCollapsed},{agyShrinkFrameDeferredPending}), "
                        + $"preFlush={agyUnhookedBeforeFlush}, postFlush={agyWinRestoredAfterFlush}(winH={flashWin.Height:F1}/{flashWin.IdleWindowHeight:F1})"));

                    // 15d-3: Rapid re-expand before Background shrink runs -> deferred shrink must NOT clobber tall window
                    flashWin.RenderAgyQuotaSnapshotForTest(flashDemoSnap, baseNow, resetSelectedAccount: true);
                    flashWin.ToggleExpanded();
                    for (var i = 0; i < 300 && flashWin.IsRenderHooked; i++)
                        flashWin.StepRenderFrameForTest(0.016);
                    var pendingBeforeReexpand = flashWin.IsWindowHeightUpdatePending;
                    flashWin.RenderAgyQuotaSnapshotForTest(flashDemoSnap, baseNow, resetSelectedAccount: true);
                    var tallWinBeforeFlush = flashWin.Height;
                    FlushDispatcher(DispatcherPriority.Background);
                    var rapidReexpandRaceFree = pendingBeforeReexpand
                        && tallWinBeforeFlush > flashWin.IdleWindowHeight + 0.5
                        && Math.Abs(flashWin.Height - tallWinBeforeFlush) < 0.5
                        && flashWin.CanvasHeight > flashWin.DefaultCanvasHeight + 0.5;

                    // Collapse and settle cleanly before testing Shelf
                    flashWin.ToggleExpanded();
                    for (var i = 0; i < 300 && flashWin.IsRenderHooked; i++)
                        flashWin.StepRenderFrameForTest(0.016);
                    FlushDispatcher(DispatcherPriority.Background);

                    // 15d-4: Shelf tall-card (6 rows > 140px) expand grow order & collapse zero-flash path
                    Directory.CreateDirectory(shelfTmpDir);
                    using var shelfStore = new ShelfStore(shelfTmpDir);
                    for (var r = 1; r <= 6; r++)
                        shelfStore.AddText($"Shelf regression item #{r}");
                    flashWin.BindShelf(shelfStore);

                    resizeLog.Clear();
                    prevWinH = flashWin.Height;
                    flashWin.OpenShelf(ShelfMode.Clipboard);
                    var shelfWinGrowIdx = resizeLog.FindIndex(e => e.Which == "Window" && e.WinH > flashWin.IdleWindowHeight + 0.5);
                    var shelfBodyGrowIdx = resizeLog.FindIndex(e => e.Which == "Body" && e.BodyH > flashWin.DefaultCanvasHeight + 0.5);
                    var shelfGrowOk = shelfWinGrowIdx >= 0
                        && shelfBodyGrowIdx > shelfWinGrowIdx
                        && Math.Abs(resizeLog[shelfWinGrowIdx].BodyH - flashWin.DefaultCanvasHeight) < 0.5
                        && flashWin.CanvasHeight > flashWin.DefaultCanvasHeight + 0.5
                        && ((int)Math.Round(flashWin.CanvasHeight) & 1) == 0;

                    for (var i = 0; i < 200 && flashWin.IsRenderHooked; i++)
                        flashWin.StepRenderFrameForTest(0.016);

                    windowShrunkDuringStep = false;
                    prevWinH = flashWin.Height;
                    var maxShelfCollapseMismatch = 0.0;
                    var shelfObservedShrink = false;
                    var shelfShrinkCollapsed = false;
                    var shelfShrinkDeferred = false;
                    prevCanvasH = flashWin.CanvasHeight;

                    flashWin.CloseShelf();
                    for (var i = 0; i < 300 && flashWin.IsRenderHooked; i++)
                    {
                        inStepFrame = true;
                        flashWin.StepRenderFrameForTest(0.016);
                        inStepFrame = false;

                        var expectedShift = -((flashWin.CanvasHeight - flashWin.CurrentHeight) / 2.0);
                        var mismatch = Math.Abs(flashWin.LayoutShift.Y - expectedShift);
                        if (mismatch > maxShelfCollapseMismatch) maxShelfCollapseMismatch = mismatch;

                        if (prevCanvasH > flashWin.DefaultCanvasHeight + 0.5 && flashWin.CanvasHeight <= flashWin.DefaultCanvasHeight + 0.5)
                        {
                            shelfObservedShrink = true;
                            shelfShrinkCollapsed = flashWin.ShelfContent.Visibility == Visibility.Collapsed;
                            shelfShrinkDeferred = flashWin.IsWindowHeightUpdatePending && flashWin.Height > flashWin.IdleWindowHeight + 0.5;
                        }
                        prevCanvasH = flashWin.CanvasHeight;
                    }

                    var shelfUnhookedPreFlush = !flashWin.IsRenderHooked && flashWin.IsWindowHeightUpdatePending;
                    FlushDispatcher(DispatcherPriority.Background);
                    var shelfRestoredPostFlush = Math.Abs(flashWin.Height - flashWin.IdleWindowHeight) < 0.5
                        && !flashWin.IsWindowHeightUpdatePending
                        && !flashWin.IsRenderHooked;

                    results.Add((
                        "快速重展开防竞态 + Shelf 6 行长卡片展开/收起零闪烁原子回收与延后缩窗",
                        rapidReexpandRaceFree
                        && shelfGrowOk
                        && !windowShrunkDuringStep
                        && maxShelfCollapseMismatch < 0.02
                        && shelfObservedShrink && shelfShrinkCollapsed && shelfShrinkDeferred
                        && shelfUnhookedPreFlush && shelfRestoredPostFlush,
                        $"reexpandOk={rapidReexpandRaceFree}, shelfGrow={shelfGrowOk}(winIdx={shelfWinGrowIdx},bodyIdx={shelfBodyGrowIdx}), "
                        + $"syncShrink={windowShrunkDuringStep}, maxErr={maxShelfCollapseMismatch:F4}, "
                        + $"shrank=({shelfObservedShrink},{shelfShrinkCollapsed},{shelfShrinkDeferred}), pre={shelfUnhookedPreFlush}, post={shelfRestoredPostFlush}"));
                }
                finally
                {
                    winHeightDesc?.RemoveValueChanged(flashWin, onWinHeightChanged);
                    bodyHeightDesc?.RemoveValueChanged(flashWin.IslandBody, onBodyHeightChanged);
                    flashWin.Close();
                    try { if (Directory.Exists(shelfTmpDir)) Directory.Delete(shelfTmpDir, recursive: true); } catch { }
                }

                // --- 15e. 右侧 Split 模型名胶囊横幅完整生命周期（弹出 2.2s -> 收缩旋转小球 -> 新模型再弹 -> 子集不重弹 -> AGY 回落升级 -> 停止清零） ---
                var bannerWin = new Shima.IslandWindow();
                try
                {
                    var toneGreen = Color.FromRgb(0x34, 0xC7, 0x59);
                    var geminiDotColor = Color.FromRgb(0x60, 0xA5, 0xFA);
                    var threePDotColor = Color.FromRgb(0xC0, 0x84, 0xFC);

                    var agyPillActivity = new IslandActivity
                    {
                        Id = "agy-quota:peek",
                        ProviderId = AgyQuotaProvider.ProviderKey,
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE9D9",
                        Title = "G4 Neon · XHigh",
                        Subtitle = "G 5h 83% · 4h 57m",
                        Progress = 0.83,
                        AccentColor = toneGreen,
                        WantsMainSlot = true,
                    };

                    var baseDemo = AgyQuotaProvider.CreateDemoSnapshot(baseNow);
                    AgyQuotaSnapshot MakeBannerSnap(params AgyRunningConversation[] running) =>
                        baseDemo with { Running = running };

                    var convGem = new AgyRunningConversation("b-gem-1", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "generating");
                    var convOpus = new AgyRunningConversation("b-3p-1", "Claude Opus 5.5 (High)", "Opus 5.5 · High", "3p", "generating");
                    var convFallback = new AgyRunningConversation("b-t1-1", AgyUsageReader.FallbackRunningModelName, AgyUsageReader.FallbackRunningModelName, "gemini", "tool");

                    // 0) Establish idle pill baseline width so we can prove banner does NOT squeeze main pill
                    bannerWin.SetActivityForTest(agyPillActivity, agyRunningOverride: false);
                    for (var i = 0; i < 160 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var basePillWidth = bannerWin.CurrentWidth;
                    var winWidthOk = Math.Abs(bannerWin.Width - 880.0) < 0.5;

                    // 1) stopped -> running with "Gemini 4 Neon (XHigh)"
                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(convGem), isRunning: true);
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);

                    var gemDotOk = bannerWin.AgySplitBannerDot.Background is SolidColorBrush gemDotBrush
                        && gemDotBrush.Color == geminiDotColor;
                    var gemBannerRightEdge = (bannerWin.Width / 2.0) + (bannerWin.CurrentWidth / 2.0) + 10.0 + bannerWin.CurrentSplitWidth;
                    var gemBannerOk = winWidthOk
                        && bannerWin.IsAgyBannerActive
                        && bannerWin.IsAgyBannerDisplayed
                        && bannerWin.AgyBannerText == "Gemini 4 Neon (XHigh)"
                        && gemDotOk
                        && bannerWin.AgyBannerBubbleWidth > 120.0
                        && bannerWin.AgyBannerBubbleWidth <= 250.0
                        && Math.Abs(bannerWin.CurrentSplitWidth - bannerWin.AgyBannerBubbleWidth) < 0.5
                        && bannerWin.AgySplitBannerHost.Opacity > 0.95
                        && bannerWin.AgySpinner.Opacity == 0.0
                        && !bannerWin.AgySpinner.IsAnimating
                        && !bannerWin.IsAgyAnimating
                        && !bannerWin.IsRenderHooked
                        && Math.Abs(bannerWin.CurrentWidth - basePillWidth) < 0.5
                        && gemBannerRightEdge <= bannerWin.Width - 8.0 + 0.5;

                    results.Add((
                        "AGY 横幅 (1): stopped->running 弹出完整模型名与蓝点、不挤压主胶囊、不越 880 窗缘且静态停留 0 CPU",
                        gemBannerOk,
                        $"winW={bannerWin.Width:F0}, active={bannerWin.IsAgyBannerActive}, disp={bannerWin.IsAgyBannerDisplayed}, text='{bannerWin.AgyBannerText}', dot={gemDotOk}, "
                        + $"splitW={bannerWin.CurrentSplitWidth:F1}/{bannerWin.AgyBannerBubbleWidth:F1}, bannerOp={bannerWin.AgySplitBannerHost.Opacity:F2}, spinOp={bannerWin.AgySpinner.Opacity:F2}, "
                        + $"anim={bannerWin.IsAgyAnimating}, hooked={bannerWin.IsRenderHooked}, pillW={bannerWin.CurrentWidth:F1}/{basePillWidth:F1}, right={gemBannerRightEdge:F1}/{bannerWin.Width:F0}"));

                    // 2) Screenshot: crisp full pill + right-side model-name capsule (canvasW: 880)
                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        var groupW = bannerWin.CurrentWidth + 10.0 + bannerWin.CurrentSplitWidth;
                        var bannerCropW = Math.Min(880, (int)Math.Ceiling(groupW + 88.0));
                        var bannerCropOffsetX = (10.0 + bannerWin.CurrentSplitWidth) / 2.0;
                        var bannerShotPath = Path.Combine(shotDir, "agy-v4-pill-model-banner.png");
                        var (bOk, bInfo) = RenderIslandToPng(
                            bannerWin.IslandBody,
                            bannerShotPath,
                            canvasW: 880,
                            canvasH: 140,
                            cropW: bannerCropW,
                            cropH: 84,
                            scale: 2.0,
                            cropOffsetX: bannerCropOffsetX);
                        results.Add(("截图 4 渲染并验证非纯色（主胶囊 + 右侧完整模型名蓝点横幅，canvasW=880）", bOk, bInfo));
                    }

                    // 3) Expire banner -> smooth morph back to 32x32 white spinner orb with clip never overflowing border
                    bannerWin.ExpireAgyBannerForTest();
                    var clipNeverOverflowed = true;
                    var sawBannerFadedBeforeCircle = false;
                    for (var i = 0; i < 160; i++)
                    {
                        bannerWin.StepRenderFrameForTest(0.016);
                        if (bannerWin.AgySplitBannerHost.Opacity > 0.001
                            && bannerWin.AgySplitBannerHost.Clip is RectangleGeometry clipGeo)
                        {
                            if (clipGeo.Rect.Width > bannerWin.CurrentSplitWidth + 0.1)
                                clipNeverOverflowed = false;
                        }
                        if (bannerWin.CurrentSplitWidth > 42.0 && bannerWin.AgySplitBannerHost.Opacity < 0.05)
                            sawBannerFadedBeforeCircle = true;
                    }

                    var morphedToSpinnerOk = !bannerWin.IsAgyBannerActive
                        && !bannerWin.IsAgyBannerDisplayed
                        && bannerWin.AgySplitBannerHost.Opacity == 0.0
                        && bannerWin.AgySplitBannerHost.Clip is null
                        && clipNeverOverflowed
                        && sawBannerFadedBeforeCircle
                        && Math.Abs(bannerWin.CurrentSplitWidth - 32.0) < 0.5
                        && bannerWin.IsAgySpinnerDisplayed
                        && bannerWin.AgySpinner.Opacity > 0.95
                        && bannerWin.AgySpinner.IsAnimating
                        && bannerWin.AgySpinner.AngleDegrees > 30.0
                        && bannerWin.IsAgyAnimating
                        && bannerWin.IsRenderHooked;

                    results.Add((
                        "AGY 横幅 (2): 2.2s 到期后文字先裁切淡出再丝滑收缩为 32×32 白色旋转小球",
                        morphedToSpinnerOk,
                        $"active={bannerWin.IsAgyBannerActive}, disp={bannerWin.IsAgyBannerDisplayed}, bOp={bannerWin.AgySplitBannerHost.Opacity:F2}, clipNull={bannerWin.AgySplitBannerHost.Clip is null}, "
                        + $"clipOk={clipNeverOverflowed}, fadedEarly={sawBannerFadedBeforeCircle}, splitW={bannerWin.CurrentSplitWidth:F1}, spinDisp={bannerWin.IsAgySpinnerDisplayed}, "
                        + $"spinOp={bannerWin.AgySpinner.Opacity:F2}, spinAnim={bannerWin.AgySpinner.IsAnimating}, deg={bannerWin.AgySpinner.AngleDegrees:F1}, hooked={bannerWin.IsRenderHooked}"));

                    // 4) Mid-run new model "Claude Opus 5.5 (High)" joins -> expands back to banner with purple 3P dot -> expires back to 32px spinner
                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(convGem, convOpus), isRunning: true);
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);

                    var opusDotOk = bannerWin.AgySplitBannerDot.Background is SolidColorBrush opusDotBrush
                        && opusDotBrush.Color == threePDotColor;
                    var opusBannerOk = bannerWin.IsAgyBannerActive
                        && bannerWin.IsAgyBannerDisplayed
                        && bannerWin.AgyBannerText == "Claude Opus 5.5 (High)"
                        && opusDotOk
                        && bannerWin.AgyBannerBubbleWidth > 120.0
                        && Math.Abs(bannerWin.CurrentSplitWidth - bannerWin.AgyBannerBubbleWidth) < 0.5
                        && bannerWin.AgySplitBannerHost.Opacity > 0.95
                        && bannerWin.AgySpinner.Opacity == 0.0
                        && !bannerWin.IsAgyAnimating
                        && !bannerWin.IsRenderHooked;

                    // Privacy priority check while banner is active: Privacy > AGY Banner, then hands back seamlessly
                    bannerWin.SetPrivacyDemoOverride(new PrivacyStatus(CameraActive: false, MicrophoneActive: false, LocationActive: true));
                    for (var i = 0; i < 160 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var privacyBeatBanner = bannerWin.PrivacySplitPanel.Opacity > 0.95
                        && bannerWin.AgySplitBannerHost.Opacity == 0.0
                        && Math.Abs(bannerWin.CurrentSplitWidth - 32.0) < 0.5
                        && !bannerWin.IsRenderHooked;

                    bannerWin.SetPrivacyDemoOverride(default(PrivacyStatus));
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var bannerResumedAfterPrivacy = bannerWin.IsAgyBannerActive
                        && bannerWin.AgySplitBannerHost.Opacity > 0.95
                        && Math.Abs(bannerWin.CurrentSplitWidth - bannerWin.AgyBannerBubbleWidth) < 0.5
                        && !bannerWin.IsRenderHooked;

                    bannerWin.ExpireAgyBannerForTest();
                    for (var i = 0; i < 160; i++)
                        bannerWin.StepRenderFrameForTest(0.016);

                    var opusBackToSpinnerOk = !bannerWin.IsAgyBannerActive
                        && !bannerWin.IsAgyBannerDisplayed
                        && Math.Abs(bannerWin.CurrentSplitWidth - 32.0) < 0.5
                        && bannerWin.IsAgySpinnerDisplayed
                        && bannerWin.AgySpinner.Opacity > 0.95
                        && bannerWin.AgySpinner.RunningCount == 2
                        && bannerWin.AgySpinner.CountDisplayText == "2"
                        && bannerWin.IsAgyAnimating
                        && bannerWin.IsRenderHooked;

                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        var orb2Path = Path.Combine(shotDir, "agy-v3-pill-running-orb-2.png");
                        var (orb2Ok, orb2Info) = RenderIslandToPng(bannerWin.IslandBody, orb2Path, canvasW: 640, canvasH: 140, cropW: 480, cropH: 84, scale: 2.0);
                        results.Add(("截图 2 渲染并验证非纯色（2 并发时右侧圈圈居中显示数字 2）", orb2Ok, orb2Info));
                    }

                    // Adding a 3rd running conversation with an existing model updates the spinner badge live to "3" without re-popping banner
                    var convGem2 = new AgyRunningConversation("conv-gem-2", "Gemini 4 Neon (XHigh)", "G4 Neon · XHigh", "gemini", "tool");
                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(convGem, convGem2, convOpus), isRunning: true);
                    for (var i = 0; i < 20; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var count3LiveOk = !bannerWin.IsAgyBannerActive
                        && bannerWin.IsAgySpinnerDisplayed
                        && bannerWin.AgySpinner.RunningCount == 3
                        && bannerWin.AgySpinner.CountDisplayText == "3";

                    // 5) Removing extra conversations back down to 1 ([convGem]) clears the number while keeping spinner active and does NOT re-pop banner
                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(convGem), isRunning: true);
                    for (var i = 0; i < 40; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var subsetNoRepopOk = !bannerWin.IsAgyBannerActive
                        && !bannerWin.IsAgyBannerDisplayed
                        && Math.Abs(bannerWin.CurrentSplitWidth - 32.0) < 0.5
                        && bannerWin.IsAgySpinnerDisplayed
                        && bannerWin.AgySpinner.RunningCount == 1
                        && bannerWin.AgySpinner.CountDisplayText == ""
                        && bannerWin.IsAgyAnimating
                        && bannerWin.IsRenderHooked;

                    results.Add((
                        "AGY 横幅 (3): 中途新模型紫点再弹、让位隐私后无缝交回、到期缩回小球带并发数字 2→3→隐藏且子集退场不重弹",
                        opusBannerOk && privacyBeatBanner && bannerResumedAfterPrivacy && opusBackToSpinnerOk && count3LiveOk && subsetNoRepopOk,
                        $"opus={opusBannerOk}(text='{bannerWin.AgyBannerText}',dot={opusDotOk}), privBeat={privacyBeatBanner}, resumed={bannerResumedAfterPrivacy}, "
                        + $"backSpin2={opusBackToSpinnerOk}(txt='{bannerWin.AgySpinner.CountDisplayText}'), live3={count3LiveOk}, subsetNoRepop={subsetNoRepopOk}"));

                    // 6) Stop first to reset, then Turn-1 "AGY" fallback goes straight to spinner, then concrete model upgrades to banner
                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(), isRunning: false);
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);

                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(convFallback), isRunning: true);
                    for (var i = 0; i < 120; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var fallbackSkippedBannerOk = !bannerWin.IsAgyBannerActive
                        && !bannerWin.IsAgyBannerDisplayed
                        && Math.Abs(bannerWin.CurrentSplitWidth - 32.0) < 0.5
                        && bannerWin.IsAgySpinnerDisplayed
                        && bannerWin.AgySpinner.Opacity > 0.95
                        && bannerWin.IsAgyAnimating
                        && bannerWin.IsRenderHooked;

                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(convGem), isRunning: true);
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var upgradeTriggeredBannerOk = bannerWin.IsAgyBannerActive
                        && bannerWin.IsAgyBannerDisplayed
                        && bannerWin.AgyBannerText == "Gemini 4 Neon (XHigh)"
                        && Math.Abs(bannerWin.CurrentSplitWidth - bannerWin.AgyBannerBubbleWidth) < 0.5
                        && bannerWin.AgySplitBannerHost.Opacity > 0.95
                        && !bannerWin.IsAgyAnimating
                        && !bannerWin.IsRenderHooked;

                    // 7) Stopping AGY clears banner & spinner, shrinks Split to 0, and unhooks render (0 CPU)
                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(), isRunning: false);
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);

                    var stoppedCleanOk = !bannerWin.IsAgyBannerActive
                        && !bannerWin.IsAgyBannerDisplayed
                        && !bannerWin.IsAgySpinnerDisplayed
                        && bannerWin.AgySplitBannerHost.Opacity == 0.0
                        && bannerWin.AgySplitBannerHost.Clip is null
                        && bannerWin.AgySpinner.Opacity == 0.0
                        && !bannerWin.AgySpinner.IsAnimating
                        && bannerWin.AgySpinner.RunningCount == 0
                        && bannerWin.AgySpinner.CountDisplayText == ""
                        && !bannerWin.IsAgyAnimating
                        && !bannerWin.IsRenderHooked;

                    results.Add((
                        "AGY 横幅 (4): Turn-1 \"AGY\" 回落直入小球、真实模型到达触发横幅、停机彻底清零且 UnhookRender",
                        fallbackSkippedBannerOk && upgradeTriggeredBannerOk && stoppedCleanOk,
                        $"fallbackSpin={fallbackSkippedBannerOk}, upgradeBanner={upgradeTriggeredBannerOk}, stoppedClean={stoppedCleanOk}, hooked={bannerWin.IsRenderHooked}"));

                    // --- 15e. 后台切歌右侧歌名气泡 + 120fps 逐帧推进验证 ---
                    var trackNotifyPureOk =
                        !MediaSessionProvider.ShouldNotifyTrackChange(false, true, "", "", false, "晴天", "周杰伦")
                        && !MediaSessionProvider.ShouldNotifyTrackChange(true, false, "晴天", "周杰伦", true, "未知曲目", "")
                        && MediaSessionProvider.ShouldNotifyTrackChange(true, true, "", "", false, "晴天", "周杰伦")
                        && MediaSessionProvider.ShouldNotifyTrackChange(true, true, "晴天", "周杰伦", true, "夜曲", "周杰伦")
                        && !MediaSessionProvider.ShouldNotifyTrackChange(true, true, "晴天", "", true, "晴天", "周杰伦")
                        && MediaSessionProvider.ShouldNotifyTrackChange(true, true, "晴天", "周杰伦", true, "晴天", "林俊杰")
                        && !MediaSessionProvider.ShouldNotifyTrackChange(true, true, "晴天", "周杰伦", true, "晴天", "周杰伦");

                    // 1) AGY 页面 + 2 并发转圈中，验证 120fps (8.33ms) 每一帧都推进角度（无 60fps 跳过）
                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(convGem, convOpus), isRunning: true);
                    bannerWin.ExpireAgyBannerForTest();
                    for (var i = 0; i < 160; i++)
                        bannerWin.StepRenderFrameForTest(0.016);

                    var angleBefore120 = bannerWin.AgySpinner.AngleDegrees;
                    bannerWin.StepRenderFrameForTest(1.0 / 120.0);
                    var angleAfterOne120Frame = bannerWin.AgySpinner.AngleDegrees;
                    var delta120 = (angleAfterOne120Frame - angleBefore120 + 360.0) % 360.0;
                    var fps120EveryFrameOk = delta120 > 2.5 && delta120 < 4.5
                        && bannerWin.AgySpinner.CountDisplayText == "2";

                    // 2) 非歌曲页（AGY 视图）后台切歌 "晴天" -> 右侧从 32px 旋转球展开为歌名胶囊，稳态停帧 0 CPU
                    bannerWin.NotifyMediaTrackChangedForTest(new MediaTrackBannerInfo("晴天", "周杰伦", null, null));
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);

                    var mediaBannerShownOk = bannerWin.IsMediaBannerActive
                        && bannerWin.IsMediaBannerDisplayed
                        && bannerWin.MediaBannerText == "晴天"
                        && bannerWin.MediaBannerBubbleWidth >= 68.0
                        && Math.Abs(bannerWin.CurrentSplitWidth - bannerWin.MediaBannerBubbleWidth) < 0.5
                        && bannerWin.MediaSplitBannerHost.Opacity > 0.95
                        && bannerWin.AgySpinner.Opacity == 0.0
                        && !bannerWin.IsAgyAnimating
                        && !bannerWin.IsRenderHooked;
                    var agyPopDiag = $"act={bannerWin.IsMediaBannerActive},disp={bannerWin.IsMediaBannerDisplayed},w={bannerWin.MediaBannerBubbleWidth:F1},curW={bannerWin.CurrentSplitWidth:F1},op={bannerWin.MediaSplitBannerHost.Opacity:F2},spinOp={bannerWin.AgySpinner.Opacity:F2},spinAnim={bannerWin.IsAgyAnimating},hook={bannerWin.IsRenderHooked}";

                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        var mediaBannerShot = Path.Combine(shotDir, "agy-v5-pill-media-banner.png");
                        var (mbOk, mbInfo) = RenderIslandToPng(bannerWin.IslandBody, mediaBannerShot, canvasW: 880, canvasH: 140, cropW: 560, cropH: 84, scale: 2.0);
                        results.Add(("截图 5 渲染并验证非纯色（非歌曲页切歌右侧弹出歌名胶囊）", mbOk, mbInfo));
                    }

                    // 连切长歌名 "反方向的钟" -> 横幅无缝平滑扩宽并更新歌名，稳态仍 0 CPU
                    bannerWin.NotifyMediaTrackChangedForTest(new MediaTrackBannerInfo("反方向的钟", "周杰伦", null, null));
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var mediaBannerSwitchLongOk = bannerWin.IsMediaBannerActive
                        && bannerWin.MediaBannerText == "反方向的钟"
                        && bannerWin.MediaBannerBubbleWidth > 90.0
                        && Math.Abs(bannerWin.CurrentSplitWidth - bannerWin.MediaBannerBubbleWidth) < 0.5
                        && bannerWin.MediaSplitBannerHost.Opacity > 0.95
                        && !bannerWin.IsRenderHooked;

                    // 3) 2.8s 到期 -> 丝滑变回 32px 白色转圈，且圆心并发数字 "2" 完整恢复
                    bannerWin.ExpireMediaBannerForTest();
                    for (var i = 0; i < 160; i++)
                        bannerWin.StepRenderFrameForTest(0.016);

                    var mediaReturnedToSpinner2Ok = !bannerWin.IsMediaBannerActive
                        && !bannerWin.IsMediaBannerDisplayed
                        && bannerWin.MediaSplitBannerHost.Opacity == 0.0
                        && bannerWin.MediaSplitBannerHost.Clip is null
                        && Math.Abs(bannerWin.CurrentSplitWidth - 32.0) < 0.5
                        && bannerWin.IsAgySpinnerDisplayed
                        && bannerWin.AgySpinner.Opacity > 0.95
                        && bannerWin.AgySpinner.RunningCount == 2
                        && bannerWin.AgySpinner.CountDisplayText == "2"
                        && bannerWin.IsAgyAnimating
                        && bannerWin.IsRenderHooked;

                    // 4) 时钟页（无 AGY 运行）切歌 "稻香" -> 弹出后自动彻底收起且 0 CPU
                    bannerWin.ApplyAgySnapshotForBannerTest(MakeBannerSnap(), isRunning: false);
                    bannerWin.SetActivityForTest(new IslandActivity
                    {
                        Id = "clock:now",
                        ProviderId = "clock",
                        Priority = ActivityPriority.Low,
                        Glyph = "\uE823",
                        Title = "19:10",
                        Subtitle = "Mon",
                    }, agyRunningOverride: false);
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);

                    bannerWin.NotifyMediaTrackChangedForTest(new MediaTrackBannerInfo("稻香", "周杰伦", null, null));
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var clockMediaPopOk = bannerWin.IsMediaBannerActive
                        && bannerWin.MediaBannerText == "稻香"
                        && bannerWin.MediaSplitBannerHost.Opacity > 0.95
                        && !bannerWin.IsRenderHooked;

                    bannerWin.ExpireMediaBannerForTest();
                    for (var i = 0; i < 200 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    var clockMediaRetractOk = !bannerWin.IsMediaBannerActive
                        && !bannerWin.IsMediaBannerDisplayed
                        && bannerWin.MediaSplitBannerHost.Opacity == 0.0
                        && bannerWin.MediaSplitBannerHost.Clip is null
                        && !bannerWin.IsRenderHooked;

                    // 5) 处于歌曲页（ProviderId == "media"）时切歌不重复在右侧弹出
                    bannerWin.SetActivityForTest(new IslandActivity
                    {
                        Id = "media:current",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE8D6",
                        Title = "七里香",
                        Subtitle = "周杰伦",
                        IsPlaying = true,
                    }, agyRunningOverride: false);
                    for (var i = 0; i < 160 && bannerWin.IsRenderHooked; i++)
                        bannerWin.StepRenderFrameForTest(0.016);
                    bannerWin.NotifyMediaTrackChangedForTest(new MediaTrackBannerInfo("兰亭序", "周杰伦", null, null));
                    var suppressedOnMediaViewOk = !bannerWin.IsMediaBannerActive && !bannerWin.IsMediaBannerDisplayed;

                    results.Add((
                        "后台切歌右侧歌名横幅 + 120fps 逐帧推进：非歌曲页弹出→连切扩宽→变回带数字转圈/彻底收起，歌曲页静默不重弹",
                        trackNotifyPureOk && fps120EveryFrameOk && mediaBannerShownOk && mediaBannerSwitchLongOk && mediaReturnedToSpinner2Ok
                            && clockMediaPopOk && clockMediaRetractOk && suppressedOnMediaViewOk,
                        $"pure={trackNotifyPureOk}, fps120={fps120EveryFrameOk}(d={delta120:F2}°), agyPop={mediaBannerShownOk}({agyPopDiag}), longSwitch={mediaBannerSwitchLongOk}, "
                        + $"backSpin2={mediaReturnedToSpinner2Ok}, clockPop={clockMediaPopOk}, clockRetract={clockMediaRetractOk}, suppressMedia={suppressedOnMediaViewOk}"));
                }
                finally
                {
                    bannerWin.Close();
                }
            }
            catch (Exception ex)
            {
                results.Add(("STA WPF 验证与渲染执行无异常", false, ex.ToString()));
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(30_000))
            results.Add(("STA WPF 验证在 30s 内完成", false, "STA 线程超时"));

        return results;
    }

    private static void FlushDispatcher(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void EnsureWpfApplication()
    {
        if (Application.Current is null)
        {
            var app = new Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown,
            };
            app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
        }
        else
        {
            Application.Current.Resources["IconFont"] ??= new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            Application.Current.Resources["UiFont"] ??= new FontFamily("Microsoft YaHei UI, Segoe UI");
        }
    }

    private static (bool Ok, string Info) RenderIslandToPng(
        FrameworkElement islandBody,
        string outputPath,
        double canvasW,
        double canvasH,
        int cropW,
        int cropH,
        double scale,
        double cropOffsetX = 0.0)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // Layout IslandBody directly at its exact canvas size (Window.Measure is a no-op before Show).
        islandBody.Measure(new Size(canvasW, canvasH));
        islandBody.Arrange(new Rect(0, 0, canvasW, canvasH));
        islandBody.UpdateLayout();

        var fullPxW = Math.Max(1, (int)Math.Ceiling(canvasW * scale));
        var fullPxH = Math.Max(1, (int)Math.Ceiling(canvasH * scale));
        var elemRtb = new RenderTargetBitmap(fullPxW, fullPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        elemRtb.Render(islandBody);
        elemRtb.Freeze();

        // Programmatic anti-solid-color check directly on the rendered island pixels (before compositing backdrop)
        var rawStride = fullPxW * 4;
        var rawPixels = new byte[rawStride * fullPxH];
        elemRtb.CopyPixels(rawPixels, rawStride, 0);

        var distinctColors = new HashSet<uint>();
        double sumLuma = 0;
        double sumLumaSq = 0;
        var opaqueCount = 0;

        for (var y = 0; y < fullPxH; y += 2)
        {
            var rowOff = y * rawStride;
            for (var x = 0; x < fullPxW; x += 2)
            {
                var p = rowOff + (x * 4);
                var a = rawPixels[p + 3];
                if (a < 20) continue;
                var b = rawPixels[p];
                var g = rawPixels[p + 1];
                var r = rawPixels[p + 2];
                var rgb = ((uint)(r >> 2) << 12) | ((uint)(g >> 2) << 6) | (uint)(b >> 2);
                distinctColors.Add(rgb);
                var luma = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
                sumLuma += luma;
                sumLumaSq += luma * luma;
                opaqueCount++;
            }
        }

        var mean = opaqueCount > 0 ? sumLuma / opaqueCount : 0;
        var variance = opaqueCount > 0 ? Math.Max(0.0, (sumLumaSq / opaqueCount) - (mean * mean)) : 0;
        var stdDev = Math.Sqrt(variance);

        // Composite the centered island body onto a crisp subtle dark desktop backdrop
        var outPxW = Math.Max(1, (int)Math.Ceiling(cropW * scale));
        var outPxH = Math.Max(1, (int)Math.Ceiling(cropH * scale));
        var srcX = Math.Clamp(((canvasW - cropW) / 2.0) + cropOffsetX, 0.0, Math.Max(0.0, canvasW - cropW));
        var srcY = (canvasH - cropH) / 2.0;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb(0x1E, 0x24, 0x33),
                Color.FromRgb(0x11, 0x14, 0x1D),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, cropW, cropH));
            dc.DrawImage(elemRtb, new Rect(-srcX, -srcY, canvasW, canvasH));
        }

        var outRtb = new RenderTargetBitmap(outPxW, outPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        outRtb.Render(dv);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(outRtb));
        using (var fs = File.Create(outputPath))
            encoder.Save(fs);

        var bytes = new FileInfo(outputPath).Length;
        var ok = bytes > 4096 && opaqueCount > 500 && distinctColors.Count >= 40 && stdDev >= 12.0;
        var info = $"{outputPath} ({outPxW}x{outPxH}, {bytes}B, opaqueSamples={opaqueCount}, distinctColors={distinctColors.Count}, lumaStdDev={stdDev:F2})";
        Console.WriteLine($"  [SHOT] {info}");
        return (ok, info);
    }

    private static bool ContainsCjk(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
        {
            if (ch is >= '\u4E00' and <= '\u9FFF' or >= '\u3400' and <= '\u4DBF' or >= '\u3000' and <= '\u303F' or >= '\uFF00' and <= '\uFFEF')
                return true;
        }
        return false;
    }

    private static void CollectVisibleTexts(DependencyObject root, List<string> sink)
    {
        if (root is UIElement ue && ue.Visibility != Visibility.Visible)
            return;

        if (root is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
            sink.Add(tb.Text);

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            CollectVisibleTexts(VisualTreeHelper.GetChild(root, i), sink);
    }

    private static string? FindAnyEmailLeak(AgyQuotaSnapshot? snapshot, IslandActivity? peek, string[] extraForbidden)
    {
        var strings = new List<string>();
        if (snapshot is not null)
        {
            if (snapshot.LowestPoolShortName is not null) strings.Add(snapshot.LowestPoolShortName);
            if (snapshot.ActiveModelName is not null) strings.Add(snapshot.ActiveModelName);
            if (snapshot.ActiveModelShortName is not null) strings.Add(snapshot.ActiveModelShortName);
            foreach (var p in snapshot.Pools)
            {
                strings.Add(p.Key);
                strings.Add(p.DisplayName);
                strings.Add(p.ShortName);
                if (p.Window5h is not null) strings.Add(p.Window5h.BucketId);
                if (p.WindowWeekly is not null) strings.Add(p.WindowWeekly.BucketId);
            }
            foreach (var m in snapshot.TopModels)
            {
                strings.Add(m.ModelName);
                strings.Add(m.ShortName);
                strings.Add(m.PoolKey);
            }
            foreach (var r in snapshot.Running)
            {
                strings.Add(r.ConversationId);
                strings.Add(r.ModelName);
                strings.Add(r.ShortName);
                strings.Add(r.PoolKey);
                strings.Add(r.Phase);
            }
            foreach (var t in snapshot.RunningTasks)
            {
                strings.Add(t.TaskKey);
                strings.Add(t.Phase);
                if (t.ModelName is not null) strings.Add(t.ModelName);
            }
            foreach (var a in snapshot.Accounts)
            {
                strings.Add(a.Label);
                strings.Add(a.AccountKey);
                if (a.Alias is not null) strings.Add(a.Alias);
                foreach (var p in a.Pools)
                {
                    strings.Add(p.Key);
                    strings.Add(p.DisplayName);
                    strings.Add(p.ShortName);
                    if (p.Window5h is not null) strings.Add(p.Window5h.BucketId);
                    if (p.WindowWeekly is not null) strings.Add(p.WindowWeekly.BucketId);
                }
            }
        }

        if (peek is not null)
        {
            strings.Add(peek.Id);
            strings.Add(peek.ProviderId);
            strings.Add(peek.Title);
            if (peek.Subtitle is not null) strings.Add(peek.Subtitle);
        }

        foreach (var s in strings)
        {
            if (s.Contains('@')) return s;
            foreach (var bad in extraForbidden)
            {
                if (!string.IsNullOrEmpty(bad) && s.Contains(bad, StringComparison.OrdinalIgnoreCase))
                    return s;
            }
        }

        return null;
    }

    private static void WriteQuotaSampleFile(
        string path,
        string email,
        double gem5h,
        long gemReset,
        double tp5h,
        long tpReset,
        long lastAt)
    {
        var json = $$"""
        [
          {
            "id": "{{email}}::gemini-5h",
            "resetTimeMs": {{gemReset}},
            "active": true,
            "lastAt": {{lastAt}},
            "checkpoints": [{ "atMs": {{lastAt}}, "fraction": {{gem5h.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "observedTokens": 1000, "observedRequests": 2 }]
          },
          {
            "id": "{{email}}::3p-5h",
            "resetTimeMs": {{tpReset}},
            "active": true,
            "lastAt": {{lastAt}},
            "checkpoints": [{ "atMs": {{lastAt}}, "fraction": {{tp5h.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, "observedTokens": 500, "observedRequests": 1 }]
          }
        ]
        """;
        File.WriteAllText(path, json, Encoding.UTF8);
    }

    // ===== Protobuf test encoders =====

    private static byte[] BuildGenerationProtobuf(
        string? modelName21,
        string? modelName19,
        long inputTokens,
        long cacheReadTokens,
        long outputTokens,
        string? requestId,
        string executionId,
        int[] stepIndices,
        bool packedSteps)
    {
        var usage = new List<byte>();
        WriteVarintField(usage, 2, (ulong)inputTokens);
        WriteVarintField(usage, 3, (ulong)outputTokens);
        WriteVarintField(usage, 5, (ulong)cacheReadTokens);

        var chat = new List<byte>();
        WriteBytesField(chat, 4, usage);
        if (!string.IsNullOrEmpty(modelName19)) WriteStringField(chat, 19, modelName19);
        if (!string.IsNullOrEmpty(modelName21)) WriteStringField(chat, 21, modelName21);
        if (!string.IsNullOrEmpty(requestId))
        {
            var entry = new List<byte>();
            WriteStringField(entry, 1, "request_id");
            WriteStringField(entry, 2, requestId);
            WriteBytesField(chat, 20, entry);
        }

        var root = new List<byte>();
        WriteBytesField(root, 1, chat);
        if (packedSteps)
        {
            var packed = new List<byte>();
            foreach (var idx in stepIndices) WriteVarint(packed, (ulong)idx);
            WriteBytesField(root, 2, packed);
        }
        else
        {
            foreach (var idx in stepIndices) WriteVarintField(root, 2, (ulong)idx);
        }
        WriteStringField(root, 4, executionId);
        return [.. root];
    }

    private static byte[] BuildStepMetadataProtobuf(long seconds, long nanos)
    {
        var ts = new List<byte>();
        WriteVarintField(ts, 1, (ulong)seconds);
        WriteVarintField(ts, 2, (ulong)nanos);

        var meta = new List<byte>();
        WriteBytesField(meta, 1, ts);
        return [.. meta];
    }

    private static void WriteVarint(List<byte> buf, ulong value)
    {
        while (value >= 0x80)
        {
            buf.Add((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        buf.Add((byte)value);
    }

    private static void WriteVarintField(List<byte> buf, int fieldNumber, ulong value)
    {
        WriteVarint(buf, (ulong)((fieldNumber << 3) | 0));
        WriteVarint(buf, value);
    }

    private static void WriteBytesField(List<byte> buf, int fieldNumber, List<byte> payload)
    {
        WriteVarint(buf, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(buf, (ulong)payload.Count);
        buf.AddRange(payload);
    }

    private static void WriteStringField(List<byte> buf, int fieldNumber, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        WriteVarint(buf, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(buf, (ulong)bytes.Length);
        buf.AddRange(bytes);
    }

    // ===== Test-only temp SQLite DB builder via built-in winsqlite3.dll =====

    private sealed class LiveWalDbHandle : IDisposable
    {
        private nint _db;

        public LiveWalDbHandle(nint db) => _db = db;

        public bool AppendStep(int idx, byte[] metadata, int status) =>
            _db != 0 && InsertStepRows(_db, [(idx, metadata, status)]);

        public void CheckpointRestart()
        {
            if (_db != 0) ExecOrThrow(_db, "PRAGMA wal_checkpoint(RESTART);");
        }

        public void Dispose()
        {
            if (_db != 0)
            {
                _ = SqliteTestNative.CloseV2(_db);
                _db = 0;
            }
        }
    }

    private static LiveWalDbHandle OpenLiveWalConversationDb(
        string dbPath,
        IReadOnlyList<(int Idx, byte[] Data)> genRows,
        IReadOnlyList<(int Idx, byte[] Metadata, int Status)> stepRows)
    {
        nint db = 0;
        var pathUtf8 = Encoding.UTF8.GetBytes(dbPath + "\0");
        if (SqliteTestNative.OpenV2(pathUtf8, out db, 0x00000002 | 0x00000004, 0) != 0 || db == 0)
            throw new InvalidOperationException($"Failed to open temp WAL SQLite DB: {dbPath}");

        try
        {
            const string initSql =
                "PRAGMA journal_mode=WAL;"
                + "PRAGMA wal_autocheckpoint=0;"
                + "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB);"
                + "CREATE TABLE steps (idx INTEGER PRIMARY KEY, metadata BLOB, status INTEGER);";
            ExecOrThrow(db, initSql);

            if (!InsertBlobRows(db, "INSERT INTO gen_metadata (idx, data) VALUES (?, ?);", genRows))
                throw new InvalidOperationException("Failed to insert gen_metadata rows into WAL DB");
            if (!InsertStepRows(db, stepRows))
                throw new InvalidOperationException("Failed to insert steps rows into WAL DB");

            var handle = new LiveWalDbHandle(db);
            db = 0;
            return handle;
        }
        finally
        {
            if (db != 0) _ = SqliteTestNative.CloseV2(db);
        }
    }

    private static bool CreateTempSqliteConversationDb(
        string dbPath,
        IReadOnlyList<(int Idx, byte[] Data)> genRows,
        IReadOnlyList<(int Idx, byte[] Metadata, int Status)> stepRows)
    {
        nint db = 0;
        try
        {
            var pathUtf8 = Encoding.UTF8.GetBytes(dbPath + "\0");
            if (SqliteTestNative.OpenV2(pathUtf8, out db, 0x00000002 | 0x00000004, 0) != 0 || db == 0)
                return false;

            const string schemaSql =
                "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB);"
                + "CREATE TABLE steps (idx INTEGER PRIMARY KEY, metadata BLOB, status INTEGER);";
            var schemaUtf8 = Encoding.UTF8.GetBytes(schemaSql + "\0");
            if (SqliteTestNative.Exec(db, schemaUtf8, 0, 0, out var err) != 0)
            {
                if (err != 0) SqliteTestNative.Free(err);
                return false;
            }
            if (err != 0) SqliteTestNative.Free(err);

            if (!InsertBlobRows(db, "INSERT INTO gen_metadata (idx, data) VALUES (?, ?);", genRows))
                return false;
            if (!InsertStepRows(db, stepRows))
                return false;

            return true;
        }
        finally
        {
            if (db != 0) _ = SqliteTestNative.CloseV2(db);
        }
    }

    private static void ExecOrThrow(nint db, string sql)
    {
        var sqlUtf8 = Encoding.UTF8.GetBytes(sql + "\0");
        var rc = SqliteTestNative.Exec(db, sqlUtf8, 0, 0, out var err);
        if (err != 0) SqliteTestNative.Free(err);
        if (rc != 0) throw new InvalidOperationException($"SQLite exec failed rc={rc}: {sql}");
    }

    private static bool InsertBlobRows(nint db, string sql, IReadOnlyList<(int Idx, byte[] Blob)> rows)
    {
        nint stmt = 0;
        try
        {
            var sqlUtf8 = Encoding.UTF8.GetBytes(sql + "\0");
            if (SqliteTestNative.PrepareV2(db, sqlUtf8, -1, out stmt, out _) != 0 || stmt == 0)
                return false;

            foreach (var (idx, blob) in rows)
            {
                SqliteTestNative.Reset(stmt);
                SqliteTestNative.BindInt(stmt, 1, idx);
                SqliteTestNative.BindBlob(stmt, 2, blob, blob.Length, new nint(-1));
                if (SqliteTestNative.Step(stmt) != 101)
                    return false;
            }

            return true;
        }
        finally
        {
            if (stmt != 0) _ = SqliteTestNative.Finalize(stmt);
        }
    }

    private static bool InsertStepRows(nint db, IReadOnlyList<(int Idx, byte[] Metadata, int Status)> rows)
    {
        nint stmt = 0;
        try
        {
            var sqlUtf8 = Encoding.UTF8.GetBytes("INSERT INTO steps (idx, metadata, status) VALUES (?, ?, ?);\0");
            if (SqliteTestNative.PrepareV2(db, sqlUtf8, -1, out stmt, out _) != 0 || stmt == 0)
                return false;

            foreach (var (idx, blob, status) in rows)
            {
                SqliteTestNative.Reset(stmt);
                SqliteTestNative.BindInt(stmt, 1, idx);
                SqliteTestNative.BindBlob(stmt, 2, blob, blob.Length, new nint(-1));
                SqliteTestNative.BindInt(stmt, 3, status);
                if (SqliteTestNative.Step(stmt) != 101)
                    return false;
            }

            return true;
        }
        finally
        {
            if (stmt != 0) _ = SqliteTestNative.Finalize(stmt);
        }
    }

    private static class SqliteTestNative
    {
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Winapi)]
        internal static extern int OpenV2(byte[] filenameUtf8, out nint db, int flags, nint zVfs);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Winapi)]
        internal static extern int CloseV2(nint db);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Winapi)]
        internal static extern int Exec(nint db, byte[] sqlUtf8, nint callback, nint arg, out nint errMsg);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_free", CallingConvention = CallingConvention.Winapi)]
        internal static extern void Free(nint ptr);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Winapi)]
        internal static extern int PrepareV2(nint db, byte[] sqlUtf8, int nByte, out nint stmt, out nint tail);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_int", CallingConvention = CallingConvention.Winapi)]
        internal static extern int BindInt(nint stmt, int index, int value);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_blob", CallingConvention = CallingConvention.Winapi)]
        internal static extern int BindBlob(nint stmt, int index, byte[] data, int nByte, nint destructor);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Winapi)]
        internal static extern int Step(nint stmt);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_reset", CallingConvention = CallingConvention.Winapi)]
        internal static extern int Reset(nint stmt);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Winapi)]
        internal static extern int Finalize(nint stmt);
    }
}
