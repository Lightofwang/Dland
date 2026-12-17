using System.Diagnostics;
using System.Windows;
using Shima;
using Shima.Contracts;
using Shima.Core;

namespace WeatherProbe;

public static class PrivacyIndicatorTests
{
    public static bool Run()
    {
        Console.WriteLine("=== Windows 11 隐私指示器检测自检（PrivacyIndicatorService）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        var retry = new PrivacyIndicatorService.WatchRetry();
        long clock = 100;
        bool backoffOk = retry.RemainingMs(clock) == 0;
        foreach (int delay in new[] { 1000, 2000, 4000, 8000, 10000, 10000 })
        {
            retry.Fail(clock, 1000, true);
            backoffOk &= retry.RemainingMs(clock) == delay
                && retry.RemainingMs(clock + delay - 1) == 1
                && retry.RemainingMs(clock + delay) == 0;
            clock += delay;
        }
        Check("缺失键按独立截止点退避，额外唤醒不延后重试", backoffOk, "退避时间错误");
        retry.Fail(clock, 1000, false);
        Check("父键也不可访问时最迟 4 秒重新探测", retry.RemainingMs(clock) == 4000, "等待过长");
        Check("定位保持期优先于缺失键退避",
            PrivacyIndicatorService.ComputeWaitTimeoutMs(TimeSpan.FromMilliseconds(175), retry.RemainingMs(clock)) == 200,
            "保持期应加 25ms 余量");
        retry.Reset();
        Check("新建或权限通知可立即解除退避", retry.RemainingMs(clock) == 0, "仍处于退避");

        // 统一构造确定性 UTC FILETIME 基准（2026-11-28T12:00:00Z）
        long nowFt = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
        const long sec = TimeSpan.TicksPerSecond;
        const long ms = TimeSpan.TicksPerMillisecond;
        long uptimeMs = 3_600_000L; // 开机 1 小时
        long bootFloor = PrivacyIndicatorService.ComputeBootFileTimeUtc(nowFt, uptimeMs);

        // ---- 1. PrivacyStatus 值契约：AnyActive 与 ActiveCount 覆盖全 8 种组合 ----
        var allCombosOk = true;
        for (int mask = 0; mask < 8; mask++)
        {
            bool c = (mask & 1) != 0;
            bool m = (mask & 2) != 0;
            bool l = (mask & 4) != 0;
            var st = new PrivacyStatus(c, m, l);
            int expectedCount = (c ? 1 : 0) + (m ? 1 : 0) + (l ? 1 : 0);
            if (st.AnyActive != (expectedCount > 0) || st.ActiveCount != expectedCount)
            {
                allCombosOk = false;
                break;
            }
        }
        Check("PrivacyStatus 全 8 种组合 AnyActive 与 ActiveCount 精确一致",
            allCombosOk,
            "组合断言存在不匹配");

        // ---- 2. ComputeBootFileTimeUtc 与 5 秒时钟偏移容差 ----
        long expectedBootFloor = nowFt - (uptimeMs * ms) - (5 * sec);
        Check("ComputeBootFileTimeUtc 精确应用 bootFt - 5s 时钟偏移容差",
            bootFloor == expectedBootFloor,
            $"actual={bootFloor}, expected={expectedBootFloor}");

        Check("ComputeBootFileTimeUtc 安全处理零/负开机时长与极大溢出值",
            PrivacyIndicatorService.ComputeBootFileTimeUtc(nowFt, 0) == nowFt - (5 * sec)
            && PrivacyIndicatorService.ComputeBootFileTimeUtc(nowFt, -100) == nowFt - (5 * sec)
            && PrivacyIndicatorService.ComputeBootFileTimeUtc(nowFt, long.MaxValue) == 0
            && PrivacyIndicatorService.ComputeBootFileTimeUtc(0, 1000) == 0,
            "边界输入未安全收敛");

        // ---- 3. 摄像头（webcam，recentHold = 0）----
        var camActive = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [new PrivacyUsageEntry(nowFt - 10 * sec, 0)],
            bootFloor, nowFt, TimeSpan.Zero);
        var camExactBootBoundary = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [new PrivacyUsageEntry(bootFloor, 0)],
            bootFloor, nowFt, TimeSpan.Zero);
        Check("摄像头：本次开机后 Start >= bootFloor 且 Stop == 0 判定活跃（含精确边界）",
            camActive && camExactBootBoundary,
            $"active={camActive}, exactBoundary={camExactBootBoundary}");

        var camPreBootStale = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [
                new PrivacyUsageEntry(bootFloor - 1, 0),
                new PrivacyUsageEntry(bootFloor - 3600 * sec, 0),
            ],
            bootFloor, nowFt, TimeSpan.Zero);
        Check("摄像头：拒判开机前遗留的 Stop == 0 僵尸条目",
            !camPreBootStale,
            "开机前遗留条目被误判为活跃");

        var camStopped = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [new PrivacyUsageEntry(nowFt - 10 * sec, nowFt - 1 * ms)],
            bootFloor, nowFt, TimeSpan.Zero);
        Check("摄像头：Stop > 0（哪怕仅 1ms 前停止）立即判定非活跃",
            !camStopped,
            "已停止条目被误判为活跃");

        // ---- 4. 麦克风（microphone，recentHold = 0）----
        var micRegActive = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [new PrivacyUsageEntry(nowFt - 2 * sec, 0)],
            bootFloor, nowFt, TimeSpan.Zero);
        var micRegStopped = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [new PrivacyUsageEntry(nowFt - 5 * sec, nowFt - 1 * sec)],
            bootFloor, nowFt, TimeSpan.Zero);
        var micPreBootStale = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [new PrivacyUsageEntry(bootFloor - 1, 0)],
            bootFloor, nowFt, TimeSpan.Zero);
        Check("麦克风注册表：仅当开机后 Start >= bootFloor 且 Stop == 0 判定活跃",
            micRegActive && !micRegStopped && !micPreBootStale,
            $"active={micRegActive}, stopped={micRegStopped}, preBoot={micPreBootStale}");

        // ---- 5. 定位（location，默认 5s 近期保持窗口）----
        var locHold = PrivacyIndicatorService.LocationRecentHold;
        var locOpen = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
            [new PrivacyUsageEntry(nowFt - 3 * sec, 0)],
            bootFloor, nowFt, locHold);
        Check("定位：持续占用中（Stop == 0）活跃且无需保持倒计时",
            locOpen.IsActive && locOpen.HoldRemaining is null,
            $"isActive={locOpen.IsActive}, holdRemaining={locOpen.HoldRemaining}");

        var loc1sAgo = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
            [new PrivacyUsageEntry(nowFt - 2 * sec, nowFt - 1 * sec)],
            bootFloor, nowFt, locHold);
        Check("定位 5s 保持：1.0s 前停止仍活跃且剩余保持 4.0s",
            loc1sAgo.IsActive && loc1sAgo.HoldRemaining == TimeSpan.FromSeconds(4),
            $"isActive={loc1sAgo.IsActive}, holdRemaining={loc1sAgo.HoldRemaining}");

        var loc4_9sAgo = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
            [new PrivacyUsageEntry(nowFt - 6 * sec, nowFt - (4900 * ms))],
            bootFloor, nowFt, locHold);
        Check("定位 5s 保持：4.9s 前停止仍活跃且剩余保持 0.1s",
            loc4_9sAgo.IsActive && loc4_9sAgo.HoldRemaining == TimeSpan.FromMilliseconds(100),
            $"isActive={loc4_9sAgo.IsActive}, holdRemaining={loc4_9sAgo.HoldRemaining}");

        var locExact5sAgo = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
            [new PrivacyUsageEntry(nowFt - 6 * sec, nowFt - (5000 * ms))],
            bootFloor, nowFt, locHold);
        var loc5_1sAgo = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
            [new PrivacyUsageEntry(nowFt - 6 * sec, nowFt - (5100 * ms))],
            bootFloor, nowFt, locHold);
        Check("定位 5s 保持：5.0s 精确边界活跃，5.1s 超窗立即清除",
            locExact5sAgo.IsActive && locExact5sAgo.HoldRemaining == TimeSpan.Zero && !loc5_1sAgo.IsActive,
            $"at5s={locExact5sAgo}, at5.1s={loc5_1sAgo}");

        // 刚开机 2 秒时，即使上次关机前的 Stop 距离现在 <= 5s，仍须因 < bootFloor 被拒绝
        long tightBootFloor = nowFt - (2 * sec);
        var locPreBootStop = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [new PrivacyUsageEntry(tightBootFloor - 2 * sec, tightBootFloor - 1)],
            tightBootFloor, nowFt, locHold);
        Check("定位 5s 保持：拒判开机前的旧 Stop 时间戳",
            !locPreBootStop,
            "开机前旧 Stop 被误判为近期定位");

        var locFutureStop = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [
                new PrivacyUsageEntry(nowFt - 1 * sec, nowFt + 1),
                new PrivacyUsageEntry(nowFt - 1 * sec, nowFt + 10 * sec),
            ],
            bootFloor, nowFt, locHold);
        Check("定位 5s 保持：拒判未来 Stop（Stop > now）异常值",
            !locFutureStop,
            "未来 Stop 时间戳被误判为活跃");

        var locMultiHold = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
            [
                new PrivacyUsageEntry(nowFt - 5 * sec, nowFt - 4 * sec), // 剩余 1s
                new PrivacyUsageEntry(nowFt - 3 * sec, nowFt - 1 * sec), // 剩余 4s
            ],
            bootFloor, nowFt, locHold);
        var locHoldPlusOpen = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
            [
                new PrivacyUsageEntry(nowFt - 5 * sec, nowFt - 4 * sec),
                new PrivacyUsageEntry(nowFt - 1 * sec, 0),
            ],
            bootFloor, nowFt, locHold);
        Check("定位多条目聚合：取最长剩余保持，若存在持续打开条目则 HoldRemaining 为 null",
            locMultiHold.IsActive && locMultiHold.HoldRemaining == TimeSpan.FromSeconds(4)
            && locHoldPlusOpen.IsActive && locHoldPlusOpen.HoldRemaining is null,
            $"multi={locMultiHold}, withOpen={locHoldPlusOpen}");

        // ---- 5b. 定位短时瞬时探针过滤（< 250ms 已结束查询不触发 5s 保活；>= 250ms 或持续占用仍即时生效）----
        {
            PrivacyUsageEntry[] probeEntries = [new PrivacyUsageEntry(nowFt - (1005 * ms), nowFt - (1000 * ms))]; // 5ms 瞬时探针
            PrivacyUsageEntry[] subThresholdEntries = [new PrivacyUsageEntry(nowFt - (1249 * ms), nowFt - (1000 * ms))]; // 249ms
            PrivacyUsageEntry[] exactThresholdEntries = [new PrivacyUsageEntry(nowFt - (1250 * ms), nowFt - (1000 * ms))]; // 250ms
            PrivacyUsageEntry[] openShortEntries = [new PrivacyUsageEntry(nowFt - (5 * ms), 0)]; // 持续占用中
            PrivacyUsageEntry[] currentLocEntries = probeEntries;

            using var locFilterSvc = new PrivacyIndicatorService(
                capabilityReader: kind => kind == PrivacyIndicatorService.CapabilityKind.Location ? currentLocEntries : [],
                audioMicReader: () => false,
                nowFileTimeUtcProvider: () => nowFt,
                tickCount64Provider: () => uptimeMs,
                locationRecentHold: locHold,
                fallbackPollIntervalMs: 5000,
                enableRegistryWatch: false);

            locFilterSvc.Start();
            var probeIgnored = !locFilterSvc.CurrentStatus.LocationActive;

            currentLocEntries = subThresholdEntries;
            locFilterSvc.RefreshNowForTest();
            var subThresholdIgnored = !locFilterSvc.CurrentStatus.LocationActive;

            currentLocEntries = exactThresholdEntries;
            locFilterSvc.RefreshNowForTest();
            var exactThresholdActive = locFilterSvc.CurrentStatus.LocationActive;

            currentLocEntries = openShortEntries;
            locFilterSvc.RefreshNowForTest();
            var openShortActive = locFilterSvc.CurrentStatus.LocationActive;

            locFilterSvc.Stop();

            Check("定位瞬时探针过滤：已结束且耗时 < 250ms 不触发 5s 保活，>= 250ms 与持续占用均正常触发",
                probeIgnored && subThresholdIgnored && exactThresholdActive && openShortActive,
                $"probeIgnored={probeIgnored}, sub249Ignored={subThresholdIgnored}, exact250Active={exactThresholdActive}, openActive={openShortActive}");

            var minDur = PrivacyIndicatorService.LocationMinCompletedDurationForHold;
            var missingStartRejected = !PrivacyIndicatorService.EvaluateCapabilityEntries(
                [new PrivacyUsageEntry(0, nowFt - (1000 * ms))],
                bootFloor, nowFt, locHold, minDur);
            var mixedHold = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
                [
                    new PrivacyUsageEntry(nowFt - (505 * ms), nowFt - (500 * ms)), // 5ms 瞬时探针，0.5s 前结束，须忽略
                    new PrivacyUsageEntry(nowFt - (3600 * ms), nowFt - (3000 * ms)), // 600ms 真实查询，3s 前结束，剩余 2s
                ],
                bootFloor, nowFt, locHold, minDur);
            Check("定位瞬时探针边界：缺省 Start 拒判，且短探针不会拉长真实定位查询的剩余保活时长",
                minDur == TimeSpan.FromMilliseconds(250)
                && missingStartRejected
                && mixedHold.IsActive
                && mixedHold.HoldRemaining == TimeSpan.FromSeconds(2),
                $"minDur={minDur.TotalMilliseconds}ms, missingStartRejected={missingStartRejected}, mixed={mixedHold}");

            var scopes = PrivacyIndicatorService.GetMonitoredRegistryScopes();
            var scopesOk = PrivacyIndicatorService.ShouldReadLocalMachine(PrivacyIndicatorService.CapabilityKind.Webcam)
                && PrivacyIndicatorService.ShouldReadLocalMachine(PrivacyIndicatorService.CapabilityKind.Microphone)
                && !PrivacyIndicatorService.ShouldReadLocalMachine(PrivacyIndicatorService.CapabilityKind.Location)
                && scopes.Length == 5
                && scopes.Contains((PrivacyIndicatorService.CapabilityKind.Webcam, "HKCU"))
                && scopes.Contains((PrivacyIndicatorService.CapabilityKind.Webcam, "HKLM"))
                && scopes.Contains((PrivacyIndicatorService.CapabilityKind.Microphone, "HKCU"))
                && scopes.Contains((PrivacyIndicatorService.CapabilityKind.Microphone, "HKLM"))
                && scopes.Contains((PrivacyIndicatorService.CapabilityKind.Location, "HKCU"))
                && !scopes.Contains((PrivacyIndicatorService.CapabilityKind.Location, "HKLM"));
            Check("注册表监听范围：摄像头与麦克风覆盖 HKCU+HKLM，定位仅看当前用户 HKCU（屏蔽 HKLM 系统服务）",
                scopesOk,
                $"count={scopes.Length}, scopes=[{string.Join(", ", scopes)}]");
        }

        // ---- 6. 损坏/非法时间戳防御 ----
        var corruptOnly = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [
                new PrivacyUsageEntry(-1, 0),
                new PrivacyUsageEntry(nowFt - 1 * sec, -5),
                new PrivacyUsageEntry(0, 0),
                new PrivacyUsageEntry(long.MaxValue, 0),
                new PrivacyUsageEntry(nowFt + 60 * sec, 0),
            ],
            bootFloor, nowFt, locHold);
        var corruptPlusValid = PrivacyIndicatorService.EvaluateCapabilityEntries(
            [
                new PrivacyUsageEntry(-1, 0),
                new PrivacyUsageEntry(long.MaxValue, 0),
                new PrivacyUsageEntry(nowFt - 1 * sec, 0),
            ],
            bootFloor, nowFt, TimeSpan.Zero);
        var emptyAndNull = !PrivacyIndicatorService.EvaluateCapabilityEntries([], bootFloor, nowFt, locHold)
            && !PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(null, bootFloor, nowFt, locHold).IsActive;
        Check("损坏/负值/极大溢出/空列表安全跳过且不影响同批有效条目",
            !corruptOnly && corruptPlusValid && emptyAndNull,
            $"corruptOnly={corruptOnly}, corruptPlusValid={corruptPlusValid}, emptyAndNull={emptyAndNull}");

        // ---- 7. CoreAudio + 注册表麦克风并集（四态完整覆盖）----
        var u00 = PrivacyIndicatorService.CombineStatus(cameraReg: false, micReg: false, audioMicInUse: false, locationReg: false);
        var u10 = PrivacyIndicatorService.CombineStatus(cameraReg: false, micReg: true, audioMicInUse: false, locationReg: false);
        var u01 = PrivacyIndicatorService.CombineStatus(cameraReg: false, micReg: false, audioMicInUse: true, locationReg: false);
        var u11 = PrivacyIndicatorService.CombineStatus(cameraReg: true, micReg: true, audioMicInUse: true, locationReg: true);
        Check("CoreAudio 与 ConsentStore 麦克风取并集（双关/仅注册表/仅CoreAudio/全开）",
            !u00.MicrophoneActive && !u00.AnyActive
            && u10.MicrophoneActive && u10.ActiveCount == 1
            && u01.MicrophoneActive && u01.ActiveCount == 1
            && u11.CameraActive && u11.MicrophoneActive && u11.LocationActive && u11.ActiveCount == 3,
            $"u00={u00}, u10={u10}, u01={u01}, u11={u11}");

        // ---- 8. ParseDemoOverride 全量单选 / 组合 / 非法输入 ----
        Check("ParseDemoOverride 单项与 all 解析（大小写不敏感与空白修剪）",
            PrivacyIndicatorService.ParseDemoOverride("mic") == new PrivacyStatus(false, true, false)
            && PrivacyIndicatorService.ParseDemoOverride("MICROPHONE") == new PrivacyStatus(false, true, false)
            && PrivacyIndicatorService.ParseDemoOverride(" cam ") == new PrivacyStatus(true, false, false)
            && PrivacyIndicatorService.ParseDemoOverride("Camera") == new PrivacyStatus(true, false, false)
            && PrivacyIndicatorService.ParseDemoOverride("loc") == new PrivacyStatus(false, false, true)
            && PrivacyIndicatorService.ParseDemoOverride("Location") == new PrivacyStatus(false, false, true)
            && PrivacyIndicatorService.ParseDemoOverride("ALL") == new PrivacyStatus(true, true, true),
            "单项或 all 解析不匹配");

        Check("ParseDemoOverride + / , 分隔多组合解析",
            PrivacyIndicatorService.ParseDemoOverride("cam+mic") == new PrivacyStatus(true, true, false)
            && PrivacyIndicatorService.ParseDemoOverride("cam,mic") == new PrivacyStatus(true, true, false)
            && PrivacyIndicatorService.ParseDemoOverride("cam+loc") == new PrivacyStatus(true, false, true)
            && PrivacyIndicatorService.ParseDemoOverride("mic+loc") == new PrivacyStatus(false, true, true)
            && PrivacyIndicatorService.ParseDemoOverride("cam+mic+loc") == new PrivacyStatus(true, true, true)
            && PrivacyIndicatorService.ParseDemoOverride("Camera + Microphone, Location") == new PrivacyStatus(true, true, true),
            "组合解析不匹配");

        Check("ParseDemoOverride 空值/空白/未知词/残缺分隔符一律返回 null",
            PrivacyIndicatorService.ParseDemoOverride(null) is null
            && PrivacyIndicatorService.ParseDemoOverride("") is null
            && PrivacyIndicatorService.ParseDemoOverride("   ") is null
            && PrivacyIndicatorService.ParseDemoOverride("unknown") is null
            && PrivacyIndicatorService.ParseDemoOverride("none") is null
            && PrivacyIndicatorService.ParseDemoOverride("cam+unknown") is null
            && PrivacyIndicatorService.ParseDemoOverride("+") is null
            && PrivacyIndicatorService.ParseDemoOverride(",") is null
            && PrivacyIndicatorService.ParseDemoOverride("cam+") is null
            && PrivacyIndicatorService.ParseDemoOverride(",mic") is null,
            "非法输入未返回 null");

        // ---- 9. StatusChanged 去重 + CoreAudio/注册表麦克风联动生命周期 ----
        var fakeReg = new FakeRegSnapshot(Cam: false, Mic: false, Loc: false);
        bool fakeAudioMic = false;
        var observed = new List<PrivacyStatus>();

        using (var svc = new PrivacyIndicatorService(
            capabilityReader: kind =>
            {
                var snap = Volatile.Read(ref fakeReg);
                return kind switch
                {
                    PrivacyIndicatorService.CapabilityKind.Webcam => snap.Cam ? [new PrivacyUsageEntry(nowFt - sec, 0)] : [],
                    PrivacyIndicatorService.CapabilityKind.Microphone => snap.Mic ? [new PrivacyUsageEntry(nowFt - sec, 0)] : [],
                    PrivacyIndicatorService.CapabilityKind.Location => snap.Loc ? [new PrivacyUsageEntry(nowFt - sec, 0)] : [],
                    _ => [],
                };
            },
            audioMicReader: () => Volatile.Read(ref fakeAudioMic),
            nowFileTimeUtcProvider: () => nowFt,
            tickCount64Provider: () => uptimeMs,
            locationRecentHold: locHold,
            fallbackPollIntervalMs: 5000,
            enableRegistryWatch: false))
        {
            svc.StatusChanged += s => { lock (observed) observed.Add(s); };
            svc.Start();

            // 初始全关且与默认一致，不应触发；重复刷新同状态也应零触发
            svc.RefreshNowForTest();
            svc.RefreshNowForTest();

            // CoreAudio 麦克风开启 -> 应即时触发一次 (false, true, false)
            Volatile.Write(ref fakeAudioMic, true);
            svc.NotifyAudioMicChangedForTest(true);
            svc.NotifyAudioMicChangedForTest(true); // 重复通知应去重

            // 注册表麦克风也开启（此时总状态仍为 Mic=true），应去重不重复触发
            Volatile.Write(ref fakeReg, new FakeRegSnapshot(Cam: false, Mic: true, Loc: false));
            svc.RefreshNowForTest();

            // CoreAudio 释放，但注册表麦克风仍在用 -> Mic 仍为 true，不应触发关闭
            Volatile.Write(ref fakeAudioMic, false);
            svc.NotifyAudioMicChangedForTest(false);

            // 原子叠加摄像头与定位开启 -> 触发一次全亮 (true, true, true)
            Volatile.Write(ref fakeReg, new FakeRegSnapshot(Cam: true, Mic: true, Loc: true));
            svc.RefreshNowForTest();
            svc.RefreshNowForTest(); // 同状态去重

            // 原子全部关闭 -> 触发一次全灭 (false, false, false)
            Volatile.Write(ref fakeReg, new FakeRegSnapshot(Cam: false, Mic: false, Loc: false));
            svc.RefreshNowForTest();

            // Stop 后不再触发任何变更事件
            svc.Stop();
            Volatile.Write(ref fakeReg, new FakeRegSnapshot(Cam: true, Mic: true, Loc: true));
            svc.NotifyAudioMicChangedForTest(true);
            svc.RefreshNowForTest();
        }

        PrivacyStatus[] snapshotEvents;
        lock (observed) snapshotEvents = observed.ToArray();

        var dedupOk = snapshotEvents.Length == 3
            && snapshotEvents[0] == new PrivacyStatus(false, true, false)
            && snapshotEvents[1] == new PrivacyStatus(true, true, true)
            && snapshotEvents[2] == new PrivacyStatus(false, false, false);
        Check("StatusChanged 严格去重、CoreAudio/注册表麦克风并集联动且 Stop 后零漏发",
            dedupOk,
            $"count={snapshotEvents.Length}, events=[{string.Join(" -> ", snapshotEvents)}]");

        // ---- 10. 定位近期保持单次精确过期（远早于 5000ms 兜底周期自动清除）----
        var holdClearedGate = new ManualResetEventSlim(false);
        long holdClearedMs = -1;
        bool holdInitialActive = false;
        long holdStopFt = DateTime.UtcNow.ToFileTimeUtc() - (20 * ms); // 20ms 前刚停止
        var holdSw = Stopwatch.StartNew();

        using (var holdSvc = new PrivacyIndicatorService(
            capabilityReader: kind => kind == PrivacyIndicatorService.CapabilityKind.Location
                ? [new PrivacyUsageEntry(holdStopFt - 500 * ms, holdStopFt)]
                : [],
            audioMicReader: () => false,
            nowFileTimeUtcProvider: () => DateTime.UtcNow.ToFileTimeUtc(),
            tickCount64Provider: () => Environment.TickCount64,
            locationRecentHold: TimeSpan.FromMilliseconds(220),
            fallbackPollIntervalMs: 5000,
            enableRegistryWatch: false))
        {
            holdSvc.StatusChanged += s =>
            {
                if (!s.LocationActive && !holdClearedGate.IsSet)
                {
                    holdClearedMs = holdSw.ElapsedMilliseconds;
                    holdClearedGate.Set();
                }
            };

            holdSvc.Start();
            holdInitialActive = holdSvc.CurrentStatus.LocationActive;
            bool clearedPromptly = holdClearedGate.Wait(1500);
            bool finalInactive = !holdSvc.CurrentStatus.LocationActive;
            holdSvc.Stop();

            Check("定位近期保持窗口到期后自动单次复检清除（无需新写入、远早于 5s 兜底）",
                holdInitialActive && clearedPromptly && finalInactive && holdClearedMs is >= 80 and < 1500,
                $"initialActive={holdInitialActive}, cleared={clearedPromptly}, finalInactive={finalInactive}, elapsedMs={holdClearedMs}");
        }

        // ---- 10b. start > stop > 0 新轮占用立即判活跃（已停止且 stop >= start 不误判）----
        var activeOverlap = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
            [new PrivacyUsageEntry(nowFt - 10 * ms, nowFt - 500 * ms)],
            bootFloor, nowFt, TimeSpan.Zero);
        var stoppedNormal = PrivacyIndicatorService.EvaluateCapabilityEntriesDetailed(
            [new PrivacyUsageEntry(nowFt - 500 * ms, nowFt - 10 * ms)],
            bootFloor, nowFt, TimeSpan.Zero);
        Check("start > stop > 0（新轮写入尚未更新 stop）判定活跃且 stop >= start 时不误判",
            activeOverlap.IsActive && activeOverlap.HoldRemaining is null && !stoppedNormal.IsActive,
            $"overlap={activeOverlap}, stopped={stoppedNormal}");

        // ---- 10c. 摄像头/麦克风默认 1.5s 短时保持窗口与自动过期清除 ----
        var mediaHoldClearedGate = new ManualResetEventSlim(false);
        long mediaHoldClearedMs = -1;
        bool mediaHoldInitialActive = false;
        long mediaHoldStopFt = DateTime.UtcNow.ToFileTimeUtc() - (20 * ms);
        var mediaHoldSw = Stopwatch.StartNew();

        using (var mediaHoldSvc = new PrivacyIndicatorService(
            capabilityReader: kind => kind == PrivacyIndicatorService.CapabilityKind.Webcam
                ? [new PrivacyUsageEntry(mediaHoldStopFt - 500 * ms, mediaHoldStopFt)]
                : [],
            audioMicReader: () => false,
            nowFileTimeUtcProvider: () => DateTime.UtcNow.ToFileTimeUtc(),
            tickCount64Provider: () => Environment.TickCount64,
            locationRecentHold: locHold,
            mediaSensorRecentHold: TimeSpan.FromMilliseconds(220),
            fallbackPollIntervalMs: 5000,
            enableRegistryWatch: false))
        {
            mediaHoldSvc.StatusChanged += s =>
            {
                if (!s.CameraActive && !mediaHoldClearedGate.IsSet)
                {
                    mediaHoldClearedMs = mediaHoldSw.ElapsedMilliseconds;
                    mediaHoldClearedGate.Set();
                }
            };

            mediaHoldSvc.Start();
            mediaHoldInitialActive = mediaHoldSvc.CurrentStatus.CameraActive;
            bool mediaCleared = mediaHoldClearedGate.Wait(1500);
            bool mediaFinalInactive = !mediaHoldSvc.CurrentStatus.CameraActive;
            mediaHoldSvc.Stop();

            Check("摄像头/麦克风默认 1.5s 短时保持与到期自动单次清除（防闪现漏显）",
                PrivacyIndicatorService.MediaSensorRecentHold == TimeSpan.FromMilliseconds(1500)
                && mediaHoldInitialActive && mediaCleared && mediaFinalInactive
                && mediaHoldClearedMs is >= 80 and < 1500,
                $"defaultHold={PrivacyIndicatorService.MediaSensorRecentHold.TotalMilliseconds}ms, init={mediaHoldInitialActive}, cleared={mediaCleared}, final={mediaFinalInactive}, elapsedMs={mediaHoldClearedMs}");
        }

        // ---- 10d. STA WPF：Pill / Expanded / Dot 三态保留隐私点显示与无顶边裁切 ----
        {
            string? staError = null;
            bool pillOk = false, expandedOk = false, dotOk = false, retractedOk = false;
            string staDetail = "";

            var sta = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                    {
                        var app = new Application
                        {
                            ShutdownMode = ShutdownMode.OnExplicitShutdown,
                        };
                        app.Resources["IconFont"] = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                        app.Resources["UiFont"] = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                    }

                    var win = new IslandWindow();
                    try
                    {
                        win.SetActivityForTest(new IslandActivity
                        {
                            Id = "media:test",
                            ProviderId = "media",
                            Priority = ActivityPriority.Normal,
                            Glyph = "\uE8D6",
                            Title = "Test Track",
                            Subtitle = "Artist",
                            WantsMainSlot = true,
                        });

                        win.SetPrivacyDemoOverride(new PrivacyStatus(CameraActive: true, MicrophoneActive: true, LocationActive: false));
                        for (int i = 0; i < 90; i++) win.StepRenderFrameForTest(0.016);
                        pillOk = win.PrivacySplitPanel.Opacity > 0.95
                            && win.PrivacyCamDot.Visibility == Visibility.Visible
                            && win.PrivacyMicDot.Visibility == Visibility.Visible
                            && win.PrivacyLocDot.Visibility == Visibility.Collapsed
                            && win.PrivacySplitShift.Y >= 0.0;
                        var pillY = win.PrivacySplitShift.Y;

                        // Expanded 态仍保留隐私指示器
                        win.ToggleExpanded();
                        for (int i = 0; i < 90; i++) win.StepRenderFrameForTest(0.016);
                        expandedOk = win.PrivacySplitPanel.Opacity > 0.95
                            && win.PrivacyCamDot.Visibility == Visibility.Visible
                            && win.PrivacyMicDot.Visibility == Visibility.Visible
                            && win.PrivacySplitShift.Y >= 0.0;
                        var expY = win.PrivacySplitShift.Y;

                        // Dot 态仍保留隐私指示器且顶缘对齐不越界
                        win.ToggleExpanded();
                        win.SetDotMode(true);
                        for (int i = 0; i < 90; i++) win.StepRenderFrameForTest(0.016);
                        dotOk = win.PrivacySplitPanel.Opacity > 0.95
                            && win.PrivacyCamDot.Visibility == Visibility.Visible
                            && win.PrivacyMicDot.Visibility == Visibility.Visible
                            && win.PrivacySplitShift.Y >= 0.0;
                        var dotY = win.PrivacySplitShift.Y;

                        // 清除隐私占用 -> 平滑收拢并自动摘除渲染循环
                        win.SetPrivacyDemoOverride(default(PrivacyStatus));
                        for (int i = 0; i < 220 && win.IsRenderHooked; i++)
                            win.StepRenderFrameForTest(0.016);
                        retractedOk = !win.IsRenderHooked && win.PrivacySplitPanel.Opacity == 0.0;

                        staDetail = $"pill={pillOk}(y={pillY:F1}), exp={expandedOk}(y={expY:F1}), dot={dotOk}(y={dotY:F1}), retract={retractedOk}, hooked={win.IsRenderHooked}, op={win.PrivacySplitPanel.Opacity:F2}";
                    }
                    finally
                    {
                        win.Close();
                    }
                }
                catch (Exception ex)
                {
                    staError = ex.ToString();
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            if (!sta.Join(15_000))
                staError = "STA 线程超时";

            Check("STA UI：收起胶囊 / 展开卡片 / 灵动点三态均正常显示隐私点且退场自动摘除渲染",
                staError is null && pillOk && expandedOk && dotOk && retractedOk,
                staError ?? staDetail);
        }

        // ---- 11. Windows 11 实机只读冒烟测试（零应用名/路径输出）----
        bool liveOk = false;
        string liveDetail = "";
        try
        {
            using var audio = new AudioDeviceService();
            using var live = new PrivacyIndicatorService(audio);

            live.Start();
            var status1 = live.CurrentStatus;
            Thread.Sleep(60);
            var status2 = live.CurrentStatus;

            var stopSw = Stopwatch.StartNew();
            live.Stop();
            live.Dispose();
            stopSw.Stop();

            // 仅输出聚合布尔与计数，严禁输出任何应用名称或路径
            Console.WriteLine(
                $"    [Live ReadOnly] cam={status2.CameraActive}, mic={status2.MicrophoneActive}, " +
                $"loc={status2.LocationActive}, activeCount={status2.ActiveCount}, stopMs={stopSw.ElapsedMilliseconds}");

            liveOk = status1.ActiveCount is >= 0 and <= 3
                && status2.ActiveCount is >= 0 and <= 3
                && stopSw.ElapsedMilliseconds < 1000;
            liveDetail = $"activeCount={status2.ActiveCount}, stopMs={stopSw.ElapsedMilliseconds}";
        }
        catch (Exception ex)
        {
            liveDetail = $"{ex.GetType().Name}: 0x{ex.HResult:X8}";
        }

        Check("Windows 11 实机只读 Start / CurrentStatus / Stop / Dispose 冒烟通过且秒级退出",
            liveOk,
            liveDetail);

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private sealed record FakeRegSnapshot(bool Cam, bool Mic, bool Loc);
}
