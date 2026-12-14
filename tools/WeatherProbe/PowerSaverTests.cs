using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using IslandX;
using IslandX.Contracts;
using IslandX.Core;
using IslandX.Interop;
using IslandX.Providers;

namespace WeatherProbe;

public static class PowerSaverTests
{
    private static readonly Guid PlanA = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PlanB = new("22222222-2222-2222-2222-222222222222");

    private static PowerSaverService CreateService(FakePowerSaverBackend backend) =>
        new(backend, delayWait: _ => false) { PersistState = _ => true };

    public static bool Run()
    {
        Console.WriteLine("=== Windows 节能模式 / 节电模式状态机自检（PowerSaverService + PowerProvider）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ---- 1. Win11 24H2+ WNF 路径：AC 与 DC 均可切换，幂等且保留阈值 ----
        {
            var backend = new FakePowerSaverBackend
            {
                SupportsWnf = true,
                HasBattery = true,
                IsOnAc = true,
                BatteryPercent = 96,
                DcThreshold = 10,
                WnfOn = false,
            };

            using var svc = CreateService(backend);
            var events = new List<PowerSaverState>();
            svc.StateChanged += s => events.Add(s);
            svc.Start();

            var initOk = !svc.IsActive
                && svc.CanToggle
                && svc.IsOnAcPower
                && svc.CurrentState.SupportsAcToggle
                && svc.CurrentState.DcThresholdPercent == 10;

            var toggleOnOk = svc.ToggleEnergySaver(out var err1)
                && err1 is null
                && svc.IsActive
                && backend.WnfOn
                && backend.DcThreshold == 10 // WNF 路径不破坏用户 DC 阈值
                && backend.WnfSetCalls == 1
                && events.Count == 1
                && events[0].IsActive;

            // 幂等再开一次：不重复写入 WNF
            var idempOnOk = svc.TrySetEnergySaver(true, out var err2)
                && err2 is null
                && backend.WnfSetCalls == 1;

            var toggleOffOk = svc.ToggleEnergySaver(out var err3)
                && err3 is null
                && !svc.IsActive
                && !backend.WnfOn
                && backend.WnfSetCalls == 2
                && events.Count == 2
                && !events[1].IsActive;

            // 外部系统（Quick Settings 等）修改时通过订阅无轮询即时感知
            backend.WnfOn = true;
            backend.FireChanged();
            var extOk = svc.IsActive && events.Count == 3 && events[2].IsActive;

            Check("Win11 24H2+ WNF 路径支持 AC/DC 切换、幂等及外部事件同步",
                initOk && toggleOnOk && idempOnOk && toggleOffOk && extOk,
                $"init={initOk}, on={toggleOnOk}, idemp={idempOnOk}, off={toggleOffOk}, ext={extOk}");
        }

        // ---- 1b. Win11 24H2/25H2 低电量自动开启（如 10% <= 10% 阈值）：关闭须发 ForceOff(0) 且读回 0 仍保持 WNF 可切换 ----
        {
            var parse0 = PowerSaverService.TryParseWnfStateValue(0, out var on0) && !on0;
            var parse1 = PowerSaverService.TryParseWnfStateValue(1, out var on1) && on1;
            var parse2 = PowerSaverService.TryParseWnfStateValue(2, out var on2) && !on2;
            var parseInvalid = !PowerSaverService.TryParseWnfStateValue(-1, out _)
                && !PowerSaverService.TryParseWnfStateValue(3, out _);

            // 模拟真实 Win11 内核：在电池且电量 <= 阈值时，发 Auto(2) 会继续保持开启，只有 ForceOff(0) 才能关掉
            var lowBat = new FakePowerSaverBackend
            {
                SupportsWnf = true,
                SimulateAutoThreshold = true,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 10,
                DcThreshold = 10,
                WnfOn = true,
                LegacyFlag = true,
                WinRtOn = true,
                WnfStateValue = 1,
                WnfOverrideValue = 2,
            };

            using var svc = CreateService(lowBat);
            svc.Start();
            var offAt10Ok = svc.IsActive
                && svc.CanToggle
                && svc.ToggleEnergySaver(out var errOff10)
                && errOff10 is null
                && !svc.IsActive
                && svc.CanToggle
                && lowBat.DcThreshold == 10
                && lowBat.DcWriteCalls == 0
                && lowBat.WnfOverrideHistory.SequenceEqual([WnfEnergySaverOverrideMode.ForceOff]);

            // 仍处 10% 强关态（state=0, override=0）时再次点击开启：发 Auto(2) 恢复自动省电，便于插电自动退出
            var backOnAt10Ok = svc.ToggleEnergySaver(out var errOn10)
                && errOn10 is null
                && svc.IsActive
                && lowBat.WnfOverrideHistory.SequenceEqual([
                    WnfEnergySaverOverrideMode.ForceOff,
                    WnfEnergySaverOverrideMode.Auto,
                ]);

            // 阈值暂时不可读（DcThreshold=null）但内核仍在按 10% 自动保持开启：先试 Auto(2) 未关掉 -> 自动补发 ForceOff(0) 成功关闭
            var blindLowBat = new FakePowerSaverBackend
            {
                SupportsWnf = true,
                SimulateAutoThreshold = true,
                SimulatedKernelThreshold = 10,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 10,
                DcThreshold = null,
                WnfOn = true,
                LegacyFlag = true,
                WinRtOn = true,
                WnfStateValue = 1,
                WnfOverrideValue = 2,
            };
            using var blindSvc = CreateService(blindLowBat);
            var fallbackOffOk = blindSvc.TrySetEnergySaver(false, out var errFallback)
                && errFallback is null
                && !blindSvc.IsActive
                && blindLowBat.WnfOverrideHistory.SequenceEqual([
                    WnfEnergySaverOverrideMode.Auto,
                    WnfEnergySaverOverrideMode.ForceOff,
                ]);

            // 高于阈值（80% > 10%）：开用 ForceOn(1)，关用 Auto(2) 不留粘滞 ForceOff
            var highBat = new FakePowerSaverBackend
            {
                SupportsWnf = true,
                SimulateAutoThreshold = true,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 80,
                DcThreshold = 10,
                WnfOn = false,
                WnfStateValue = 2,
                WnfOverrideValue = 2,
            };
            using var highSvc = CreateService(highBat);
            var highCycleOk = highSvc.TrySetEnergySaver(true, out _)
                && highSvc.IsActive
                && highSvc.TrySetEnergySaver(false, out _)
                && !highSvc.IsActive
                && highBat.WnfOverrideHistory.SequenceEqual([
                    WnfEnergySaverOverrideMode.ForceOn,
                    WnfEnergySaverOverrideMode.Auto,
                ]);

            Check("Win11 24H2+ 低电量自动开启省电时发 ForceOff(0) 关闭、支持 0/1/2 三态读取、再开恢复 Auto(2) 及阈值不可读兜底",
                parse0 && parse1 && parse2 && parseInvalid && offAt10Ok && backOnAt10Ok && fallbackOffOk && highCycleOk,
                $"parse=({parse0},{parse1},{parse2},{parseInvalid}), off10={offAt10Ok}({string.Join(",", lowBat.WnfOverrideHistory)}), "
                + $"on10={backOnAt10Ok}, fallback={fallbackOffOk}({string.Join(",", blindLowBat.WnfOverrideHistory)}), "
                + $"high={highCycleOk}({string.Join(",", highBat.WnfOverrideHistory)})");
        }

        // ---- 2. 旧版 Windows / 无 WNF 回退：AC 受限不假装成功，DC 切换保留原有阈值 ----
        {
            var backend = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = true,
                BatteryPercent = 80,
                DcThreshold = 30,
                CanWriteDc = true,
            };

            using var svc = CreateService(backend);
            svc.Start();

            var acBlockedOk = !svc.CanToggle
                && svc.IsOnAcPower
                && !svc.IsActive
                && !svc.TrySetEnergySaver(true, out var acReason)
                && !string.IsNullOrWhiteSpace(acReason)
                && !svc.IsActive
                && backend.DcWriteCalls == 0;

            // 拔掉电源进入 DC 模式
            backend.IsOnAc = false;
            backend.FireChanged();

            var dcReadyOk = svc.CanToggle && !svc.IsOnAcPower && !svc.IsActive;

            // 开启 DC 节电：记住 30%，写入 100%，由系统旗标回读确认
            var dcOnOk = svc.ToggleEnergySaver(out var errOn)
                && errOn is null
                && svc.IsActive
                && backend.DcThreshold == 100
                && backend.DcWriteCalls == 1;

            // 幂等再开一次：不得把 _savedDcThreshold 覆盖成 100
            var dcIdempOk = svc.TrySetEnergySaver(true, out _)
                && backend.DcWriteCalls == 1;

            // 关闭 DC 节电：必须恢复为 30%，绝不能被清零成 0%
            var dcOffOk = svc.ToggleEnergySaver(out var errOff)
                && errOff is null
                && !svc.IsActive
                && backend.DcThreshold == 30
                && backend.DcWriteCalls == 2;

            Check("旧版 Windows 回退：AC 受限不伪造成功，DC 开关完整保留并恢复 30% 原阈值",
                acBlockedOk && dcReadyOk && dcOnOk && dcIdempOk && dcOffOk,
                $"acBlocked={acBlockedOk}, dcReady={dcReadyOk}, dcOn={dcOnOk}, dcIdemp={dcIdempOk}, dcOff={dcOffOk}, thresh={backend.DcThreshold}");
        }

        // ---- 3. 边界：启动时未接管的 DC=100% 不可擅自改写；原为 0% 时仍恢复 0% ----
        {
            var bStartOn = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 70,
                DcThreshold = 100,
                LegacyFlag = true,
                CanWriteDc = true,
            };

            using var svc1 = CreateService(bStartOn);
            svc1.Start();
            var offFrom100Ok = !svc1.TrySetEnergySaver(false, out var reason)
                && !string.IsNullOrWhiteSpace(reason) && !svc1.CanToggle
                && svc1.IsActive && bStartOn.DcWriteCalls == 0 && bStartOn.DcThreshold == 100;

            var bZero = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 70,
                DcThreshold = 0,
                LegacyFlag = false,
                CanWriteDc = true,
            };

            using var svc2 = CreateService(bZero);
            svc2.Start();
            var onFromZero = svc2.TrySetEnergySaver(true, out _) && svc2.IsActive && bZero.DcThreshold == 100;
            var offToZero = svc2.TrySetEnergySaver(false, out _) && !svc2.IsActive && bZero.DcThreshold == 0;

            Check("阈值边界：启动时未接管的 100% 不改写，用户原设 0% 时准确还原 0%",
                offFrom100Ok && onFromZero && offToZero,
                $"off100={offFrom100Ok}({bStartOn.DcThreshold}), on0={onFromZero}, off0={offToZero}({bZero.DcThreshold})");
        }

        // D01 系统自行开启节电时，不能用缓存或默认值覆盖用户阈值。
        foreach (var (cached, supportsWnf) in new[] { (false, false), (true, false), (true, true) })
        {
            var b = new FakePowerSaverBackend
            {
                DcThreshold = 50, BatteryPercent = 40, LegacyFlag = true,
                SupportsWnf = supportsWnf, FailWnf = true,
            };
            using var svc = CreateService(b);
            if (cached) svc.SeedSavedDcThreshold(30);
            Check($"D01 自动开启时拒绝改写 50% 阈值（缓存={cached}, 直切={supportsWnf}）",
                !svc.TrySetEnergySaver(false, out var reason) && !string.IsNullOrWhiteSpace(reason)
                    && b.DcWriteCalls == 0 && b.DcThreshold == 50 && !svc.EnabledByShima
                    && b.WnfSetCalls == (supportsWnf ? 1 : 0),
                $"dc={b.DcThreshold}, writes={b.DcWriteCalls}, wnf={b.WnfSetCalls}");
        }

        // D02 保存失败时不写。保存成功后分别注入写失败、激活失败和补偿写失败。
        {
            var b = new FakePowerSaverBackend { DcThreshold = 35 };
            using var svc = CreateService(b);
            svc.PersistState = _ => false;
            var refused = !svc.TrySetEnergySaver(true, out _) && !svc.EnabledByShima;
            svc.PersistState = null;
            Check("D02 无法持久化时禁止接管",
                refused && !svc.TrySetEnergySaver(true, out _) && b.DcWriteCalls == 0 && b.DcThreshold == 35,
                $"writes={b.DcWriteCalls}");
        }
        foreach (int failWrite in new[] { 1, 0, 2 })
        {
            var b = new FakePowerSaverBackend { DcThreshold = 35, FailWriteCall = failWrite, FailActivationCall = 1 };
            using var svc = CreateService(b);
            var records = new List<PowerSaverPersistenceState>();
            svc.PersistState = record => { records.Add(record); return true; };
            bool savedFirst = false;
            b.BeforeWrite = () =>
            {
                if (b.DcWriteCalls == 0)
                    savedFirst = records.SequenceEqual([new PowerSaverPersistenceState(35, true, 100, PlanA)]);
            };
            bool rejected = !svc.TrySetEnergySaver(true, out var reason) && !string.IsNullOrWhiteSpace(reason);
            svc.Refresh();
            bool pending = failWrite == 2;
            var tracked = svc.ManualRestorePending == pending && svc.EnabledByShima == pending
                && b.DcThreshold == (pending ? 100u : 35u) && b.DcWriteCalls == (failWrite == 1 ? 1 : 2)
                && records.Count == (pending ? 1 : 2) && records[^1].EnabledByShima == pending;
            bool recovered = !pending || (svc.TryRestoreManualPowerSaver(out _) && b.DcThreshold == 35
                && !svc.ManualRestorePending && !svc.EnabledByShima);
            Check($"D02 持久化先于写入，激活失败后补偿，补偿失败可重试（写失败序号={failWrite}）",
                savedFirst && rejected && tracked && recovered,
                $"persist={savedFirst}, rejected={rejected}, tracked={tracked}, recovered={recovered}");
        }

        // D02 模拟进程在硬件写入后中断。仅凭此前保存的记录恢复。
        {
            var b = new FakePowerSaverBackend { DcThreshold = 35 };
            PowerSaverPersistenceState disk = default;
            using (var interrupted = CreateService(b))
            {
                interrupted.PersistState = r => { disk = r; return true; };
                b.AfterWrite = () => throw new OperationCanceledException();
                try { interrupted.TrySetEnergySaver(true, out _); }
                catch (OperationCanceledException) { }
            }
            b.AfterWrite = null;
            using var restarted = CreateService(b);
            restarted.SeedPersistenceState(disk.RestoreThreshold, disk.EnabledByShima, disk.AppliedThreshold, disk.SchemeId);
            Check("D02 模拟写入后进程中断，重启可按计划恢复",
                b.DcThreshold == 100 && restarted.ReconcileStartupState().Outcome == PowerSaverReconciliationOutcome.AutoRestored
                    && b.DcThreshold == 35 && !restarted.EnabledByShima,
                $"threshold={b.DcThreshold}, owned={restarted.EnabledByShima}");
        }

        // D03 同值和异值均不能证明是同一电源计划。
        foreach (uint threshold in new uint[] { 100, 45 })
        {
            var b = new FakePowerSaverBackend { SchemeId = PlanB, DcThreshold = threshold };
            using var svc = CreateService(b);
            svc.SeedPersistenceState(35, true, 100, PlanA);
            var pending = svc.ReconcileStartupState().Outcome == PowerSaverReconciliationOutcome.ManualRestoreRequired
                && !svc.TryRestoreManualPowerSaver(out _, PlanB) && svc.CurrentState.RestoreRestriction is not null
                && b.DcWriteCalls == 0 && b.DcThreshold == threshold && svc.EnabledByShima;
            b.SchemeId = PlanA;
            b.DcThreshold = 100;
            svc.Refresh();
            Check($"D03 计划 B（{threshold}%）不得恢复计划 A 的记录，切回后可恢复",
                pending && svc.TryRestoreManualPowerSaver(out _) && b.DcThreshold == 35 && b.DcWriteCalls == 1,
                $"pending={pending}, writes={b.DcWriteCalls}, dc={b.DcThreshold}");
        }
        {
            var b = new FakePowerSaverBackend { DcThreshold = 100 };
            using var svc = CreateService(b);
            svc.SeedPersistenceState(35, true, 100);
            var pending = svc.ReconcileStartupState().Outcome == PowerSaverReconciliationOutcome.ManualRestoreRequired
                && svc.CurrentState.LegacyRestoreSchemeId == PlanA && !svc.TryRestoreManualPowerSaver(out _);
            b.SchemeId = PlanB;
            var refused = !svc.TryRestoreManualPowerSaver(out _, PlanA) && b.DcWriteCalls == 0;
            b.SchemeId = PlanA;
            Check("D03 旧记录只接受用户确认过的计划，确认后切换计划则拒绝",
                pending && refused && svc.TryRestoreManualPowerSaver(out _, PlanA) && b.DcThreshold == 35,
                $"pending={pending}, refused={refused}, dc={b.DcThreshold}");
        }
        foreach (bool before in new[] { true, false })
        {
            var b = new FakePowerSaverBackend { DcThreshold = 35 };
            using var svc = CreateService(b);
            void SwitchPlan() { b.SchemeId = PlanB; b.DcThreshold = 100; }
            if (before) b.BeforeWrite = SwitchPlan;
            else b.AfterWrite = SwitchPlan;
            Check($"D03 写入{(before ? "前" : "后")}切换计划不动 B，已写 A 保留恢复记录",
                !svc.TrySetEnergySaver(true, out _) && b.SchemeId == PlanB && b.DcThreshold == 100
                    && b.DcWriteCalls == (before ? 0 : 1) && svc.EnabledByShima == !before
                    && svc.ManualRestorePending == !before,
                $"writes={b.DcWriteCalls}, pending={svc.ManualRestorePending}, B={b.DcThreshold}");
        }

        // ---- 4. 读回校验失败绝不假装成功，且 DC 写失败/未生效时自动回滚 ----
        {
            var bUnconfirmedWnf = new FakePowerSaverBackend
            {
                SupportsWnf = true,
                HasBattery = true,
                IsOnAc = true,
                WnfOn = false,
                IgnoreWnfWrites = true,
            };

            using var svcWnf = CreateService(bUnconfirmedWnf);
            var wnfRejectOk = !svcWnf.TrySetEnergySaver(true, out var wnfErr)
                && !string.IsNullOrWhiteSpace(wnfErr)
                && !svcWnf.IsActive;

            var bUnconfirmedDc = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 85,
                DcThreshold = 25,
                CanWriteDc = true,
                IgnoreLegacyFlagUpdates = true,
            };

            using var svcDc = CreateService(bUnconfirmedDc);
            var dcRollbackOk = !svcDc.TrySetEnergySaver(true, out var dcErr)
                && !string.IsNullOrWhiteSpace(dcErr)
                && !svcDc.IsActive
                && bUnconfirmedDc.DcWriteCalls == 2 && bUnconfirmedDc.DcThreshold == 25; // 已回滚回 25%

            Check("读回未确认绝不假装成功，DC 切换未生效时自动回滚原阈值",
                wnfRejectOk && dcRollbackOk,
                $"wnfReject={wnfRejectOk}, dcRollback={dcRollbackOk}(thresh={bUnconfirmedDc.DcThreshold})");
        }

        // ---- 5. PowerProvider 集成：状态、事件、BuildPeek 文案与琥珀强调色 ----
        {
            var gate = new object();
            var rawStatus = new NativeMethods.SYSTEM_POWER_STATUS
            {
                ACLineStatus = 1,
                BatteryFlag = 8,
                BatteryLifePercent = 96,
                BatteryLifeTime = -1,
            };

            var backend = new FakePowerSaverBackend
            {
                SupportsWnf = true,
                HasBattery = true,
                IsOnAc = true,
                BatteryPercent = 96,
                DcThreshold = 10,
                WnfOn = false,
            };

            using var saver = CreateService(backend);
            using var provider = new PowerProvider(
                airPods: null,
                powerStatusReader: () => { lock (gate) return (true, rawStatus); },
                pollInterval: TimeSpan.FromHours(1),
                powerSaver: saver);

            int statusCount = 0;
            int saverCount = 0;
            provider.StatusChanged += () => Interlocked.Increment(ref statusCount);
            provider.EnergySaverChanged += _ => Interlocked.Increment(ref saverCount);

            provider.StartAsync().GetAwaiter().GetResult();

            var peekOff = provider.BuildPeek();
            var offOk = !provider.IsEnergySaverOn
                && provider.CanToggleEnergySaver
                && provider.IsOnAcPower
                && peekOff?.Title == "Battery 96%"
                && peekOff?.Subtitle == "Charging"
                && peekOff?.AccentColor is null;

            var toggled = provider.ToggleEnergySaver();
            var peekOn = provider.BuildPeek();
            var onOk = toggled
                && provider.IsEnergySaverOn
                && Volatile.Read(ref saverCount) == 1
                && Volatile.Read(ref statusCount) == 1
                && peekOn?.Title == "Battery 96%"
                && peekOn?.Subtitle is { } sub && sub.Contains("Charging") && (sub.Contains("Energy Saver") || sub.Contains("节能模式"))
                && peekOn?.AccentColor is { } c && c.R == 0xF5 && c.G == 0xB8 && c.B == 0x2E;

            provider.Stop();
            backend.WnfOn = false;
            backend.FireChanged();
            var stopOk = Volatile.Read(ref saverCount) == 1 && Volatile.Read(ref statusCount) == 1;

            Check("PowerProvider 集成：Toggle/事件/BuildPeek 副标题与琥珀强调色联动正确",
                offOk && onOk && stopOk,
                $"off={offOk}, on={onOk}({peekOn?.Subtitle}), stop={stopOk}");
        }

        // ---- 6. 实机只读探针：验证当前 Surface Pro 8 / Windows 环境可无异常读取 ----
        {
            using var live = new PowerSaverService();
            live.Start();
            var st = live.CurrentState;
            live.Stop();

            var liveOk = !string.IsNullOrWhiteSpace(st.StatusHint)
                && (!st.HasBattery || st.BatteryPercent is >= 0 and <= 100);

            Console.WriteLine(
                $"  [实机只读] IsActive={st.IsActive}, CanToggle={st.CanToggle}, OnAC={st.IsOnAcPower}, " +
                $"SupportsAcToggle={st.SupportsAcToggle}, Battery={st.BatteryPercent?.ToString() ?? "none"}%, " +
                $"DcThreshold={st.DcThresholdPercent?.ToString() ?? "n/a"}%, Hint=\"{st.StatusHint}\"");

            Check("实机只读：真实 Windows PowerSaverService 初始化与状态读取无异常",
                liveOk,
                $"hint={st.StatusHint}, battery={st.BatteryPercent}");
        }

        // ---- 7. T6 启动对账：残留 EnabledByShima=true 且 DcThreshold=100、SavedThreshold=20 → 自动恢复 20 并清标 ----
        {
            var backend = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 80,
                DcThreshold = 100,
                LegacyFlag = true,
                CanWriteDc = true,
            };

            using var svc = CreateService(backend);
            var persistenceEvents = new List<PowerSaverPersistenceState>();
            var manualEvents = new List<bool>();
            svc.PersistenceStateChanged += p => persistenceEvents.Add(p);
            svc.ManualRestorePendingChanged += m => manualEvents.Add(m);

            svc.SeedPersistenceState(savedDcThreshold: 20, enabledByShima: true, appliedThreshold: 100, schemeId: PlanA);
            var rec = svc.ReconcileStartupState();
            var second = svc.ReconcileStartupState();

            var ok = rec.Outcome == PowerSaverReconciliationOutcome.AutoRestored
                && rec.ObservedDcThreshold == 100
                && rec.RestoredThreshold == 20
                && second.Outcome == PowerSaverReconciliationOutcome.NotNeeded
                && backend.DcThreshold == 20
                && backend.DcWriteCalls == 1
                && !svc.EnabledByShima
                && svc.AppliedDcThreshold is null
                && !svc.ManualRestorePending
                && !svc.IsActive
                && persistenceEvents.Count == 1
                && !persistenceEvents[0].EnabledByShima
                && persistenceEvents[0].RestoreThreshold == 20
                && persistenceEvents[0].AppliedThreshold is null
                && manualEvents.Count == 0;

            Check("T6 启动对账：残留开启且原阈值 20% 有效时自动恢复并清除标记",
                ok,
                $"outcome={rec.Outcome}, thresh={backend.DcThreshold}, writes={backend.DcWriteCalls}, enabled={svc.EnabledByShima}, pending={svc.ManualRestorePending}, persist={persistenceEvents.Count}");
        }

        // ---- 8. T6 启动对账：用户已在系统别处改过阈值（EnabledByShima=true, DcThreshold=35）→ 不触碰系统，仅清标 ----
        {
            var backend = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 75,
                DcThreshold = 35,
                LegacyFlag = false,
                CanWriteDc = true,
            };

            using var svc = CreateService(backend);
            var persistenceEvents = new List<PowerSaverPersistenceState>();
            svc.PersistenceStateChanged += p => persistenceEvents.Add(p);

            svc.SeedPersistenceState(savedDcThreshold: 20, enabledByShima: true, appliedThreshold: 100, schemeId: PlanA);
            var rec = svc.ReconcileStartupState();

            var ok = rec.Outcome == PowerSaverReconciliationOutcome.ClearedExternallyChanged
                && rec.ObservedDcThreshold == 35
                && backend.DcThreshold == 35
                && backend.DcWriteCalls == 0
                && !svc.EnabledByShima
                && svc.AppliedDcThreshold is null
                && !svc.ManualRestorePending
                && svc.SavedDcThreshold == 35
                && persistenceEvents.Count == 1
                && !persistenceEvents[0].EnabledByShima
                && persistenceEvents[0].RestoreThreshold == 35;

            Check("T6 启动对账：用户别处改过阈值（35%）时不改写系统设置并清除残留标记",
                ok,
                $"outcome={rec.Outcome}, thresh={backend.DcThreshold}, writes={backend.DcWriteCalls}, enabled={svc.EnabledByShima}, saved={svc.SavedDcThreshold}");
        }

        // ---- 9. T6 启动对账：不确定状态（缺原阈值 / 阈值不可读 / 自动恢复写失败）→ 不擅自改系统，置挂起并支持一键恢复 ----
        {
            // 9a: EnabledByShima=true, DcThreshold=100, SavedThreshold=null
            var bNullSaved = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 70,
                DcThreshold = 100,
                LegacyFlag = true,
                CanWriteDc = true,
            };
            using var svcNull = CreateService(bNullSaved);
            var manualEventsA = new List<bool>();
            svcNull.ManualRestorePendingChanged += m => manualEventsA.Add(m);
            svcNull.SeedPersistenceState(savedDcThreshold: null, enabledByShima: true, appliedThreshold: 100, schemeId: PlanA);

            var recA = svcNull.ReconcileStartupState();
            var pendingOkA = recA.Outcome == PowerSaverReconciliationOutcome.ManualRestoreRequired
                && bNullSaved.DcThreshold == 100
                && bNullSaved.DcWriteCalls == 0
                && svcNull.EnabledByShima
                && svcNull.ManualRestorePending
                && svcNull.CurrentState.ManualRestorePending
                && manualEventsA.SequenceEqual([true]);

            var restoreOkA = svcNull.TryRestoreManualPowerSaver(out var errA)
                && errA is null
                && bNullSaved.DcThreshold == PowerSaverService.DefaultRestoreThreshold
                && bNullSaved.DcWriteCalls == 1
                && !svcNull.EnabledByShima
                && !svcNull.ManualRestorePending
                && !svcNull.CurrentState.ManualRestorePending
                && svcNull.SavedDcThreshold == PowerSaverService.DefaultRestoreThreshold
                && manualEventsA.SequenceEqual([true, false]);

            // 9b: 无法读取硬件阈值（DcThreshold=null）→ 不自动改写；写权限恢复前一键恢复报失败且不清空挂起，恢复权限后写入成功
            var bUnreadable = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = true,
                BatteryPercent = 85,
                DcThreshold = null,
                CanWriteDc = false,
            };
            using var svcUnread = CreateService(bUnreadable);
            svcUnread.SeedPersistenceState(savedDcThreshold: null, enabledByShima: true, appliedThreshold: 100, schemeId: PlanA);

            var recB = svcUnread.ReconcileStartupState();
            var pendingOkB = recB.Outcome == PowerSaverReconciliationOutcome.ManualRestoreRequired
                && bUnreadable.DcWriteCalls == 0
                && svcUnread.ManualRestorePending
                && svcUnread.EnabledByShima;

            var rejectFailWrite = !svcUnread.TryRestoreManualPowerSaver(out var writeFailReason)
                && !string.IsNullOrWhiteSpace(writeFailReason)
                && svcUnread.ManualRestorePending
                && svcUnread.EnabledByShima;

            bUnreadable.CanWriteDc = true;
            bUnreadable.DcThreshold = 100;
            var restoreOkB = svcUnread.TryRestoreManualPowerSaver(out var okReasonB)
                && okReasonB is null
                && bUnreadable.DcThreshold == PowerSaverService.DefaultRestoreThreshold
                && !svcUnread.ManualRestorePending
                && !svcUnread.EnabledByShima;

            // 9c: 自动恢复写失败（SavedThreshold=25, DcThreshold=100, CanWriteDc=false）→ 挂起并在允许写后保留原阈值 25% 一键恢复
            var bWriteFail = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = true,
                BatteryPercent = 88,
                DcThreshold = 100,
                CanWriteDc = false,
            };
            using var svcFail = CreateService(bWriteFail);
            svcFail.SeedPersistenceState(savedDcThreshold: 25, enabledByShima: true, appliedThreshold: 100, schemeId: PlanA);
            var recC = svcFail.ReconcileStartupState();
            bWriteFail.CanWriteDc = true;
            var restore25Ok = recC.Outcome == PowerSaverReconciliationOutcome.ManualRestoreRequired
                && svcFail.ManualRestorePending
                && svcFail.TryRestoreManualPowerSaver(out var errC)
                && errC is null
                && bWriteFail.DcThreshold == 25
                && !svcFail.ManualRestorePending
                && !svcFail.EnabledByShima;

            Check("T6 启动对账：不确定场景绝不擅自改动系统，挂起状态与一键恢复均闭环可靠",
                pendingOkA && restoreOkA && pendingOkB && rejectFailWrite && restoreOkB && restore25Ok,
                $"pendA={pendingOkA}, restA={restoreOkA}, pendB={pendingOkB}, rejectFail={rejectFailWrite}, restB={restoreOkB}, rest25={restore25Ok}");
        }

        // ---- 10. T6 运行时标记生命周期：DC 开启持久化、关闭或外部改写清除，WNF 不误置 ----
        {
            var dcBackend = new FakePowerSaverBackend
            {
                SupportsWnf = false,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 70,
                DcThreshold = 30,
                CanWriteDc = true,
            };
            using var dcSvc = CreateService(dcBackend);
            var dcPersist = new List<PowerSaverPersistenceState>();
            dcSvc.PersistenceStateChanged += p => dcPersist.Add(p);
            dcSvc.Start();

            var enabledOk = dcSvc.TrySetEnergySaver(true, out _)
                && dcSvc.EnabledByShima
                && dcSvc.AppliedDcThreshold == 100
                && dcSvc.SavedDcThreshold == 30
                && dcPersist.Count == 1
                && dcPersist[^1].EnabledByShima
                && dcPersist[^1].RestoreThreshold == 30
                && dcPersist[^1].AppliedThreshold == 100
                && dcPersist[^1].SchemeId == PlanA;

            var disabledOk = dcSvc.TrySetEnergySaver(false, out _)
                && !dcSvc.EnabledByShima
                && dcSvc.AppliedDcThreshold is null
                && dcBackend.DcThreshold == 30
                && dcPersist.Count == 2
                && !dcPersist[^1].EnabledByShima
                && dcPersist[^1].SchemeId is null;

            // 再次通过 DC 开启后，模拟用户在 Windows 设置里把阈值改成 40%
            var reEnabled = dcSvc.TrySetEnergySaver(true, out _) && dcSvc.EnabledByShima;
            dcBackend.DcThreshold = 40;
            dcBackend.LegacyFlag = false;
            dcBackend.FireChanged();

            var extClearedOk = reEnabled
                && !dcSvc.EnabledByShima
                && dcSvc.AppliedDcThreshold is null
                && dcSvc.SavedDcThreshold == 40
                && dcBackend.DcThreshold == 40
                && !dcPersist[^1].EnabledByShima
                && dcPersist[^1].RestoreThreshold == 40;

            var wnfBackend = new FakePowerSaverBackend
            {
                SupportsWnf = true,
                HasBattery = true,
                IsOnAc = false,
                BatteryPercent = 70,
                DcThreshold = 20,
            };
            using var wnfSvc = CreateService(wnfBackend);
            wnfSvc.Start();
            var wnfClean = wnfSvc.TrySetEnergySaver(true, out _)
                && !wnfSvc.EnabledByShima
                && wnfSvc.AppliedDcThreshold is null;

            Check("T6 运行时标记：DC 开启落盘、关闭及外部变更自动清标，WNF 路径不误置",
                enabledOk && disabledOk && extClearedOk && wnfClean,
                $"en={enabledOk}, dis={disabledOk}, ext={extClearedOk}, wnf={wnfClean}");
        }

        // ---- 11. T6 AppConfig 隔离持久化往返、Normalize 校验与只读/导入导出护栏 ----
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"islandx-t6-cfg-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                var cfgPath = Path.Combine(tempDir, "config.json");

                var cfg = new AppConfig
                {
                    PersistencePathOverride = cfgPath,
                    PowerSaverRestoreThreshold = 25,
                    PowerSaverSchemeId = PlanA,
                    PowerSaverEnabledByShima = true,
                    PowerSaverAppliedThreshold = 100,
                };
                cfg.Save();

                var loaded = AppConfig.LoadFromFile(cfgPath);
                var roundTripOk = loaded.PowerSaverEnabledByShima
                    && loaded.PowerSaverAppliedThreshold == 100
                    && loaded.PowerSaverRestoreThreshold == 25
                    && loaded.PowerSaverSchemeId == PlanA;

                // Normalize：未开启时清除 AppliedThreshold；越界值清 null
                var dirty = new AppConfig
                {
                    PowerSaverEnabledByShima = false,
                    PowerSaverAppliedThreshold = 100,
                    PowerSaverRestoreThreshold = 100,
                    PowerSaverSchemeId = PlanA,
                };
                dirty.Normalize();
                var dirtyApplied = new AppConfig
                {
                    PowerSaverEnabledByShima = true,
                    PowerSaverAppliedThreshold = 55,
                };
                dirtyApplied.Normalize();
                var normalizeOk = dirty.PowerSaverAppliedThreshold is null
                    && dirty.PowerSaverRestoreThreshold is null
                    && dirty.PowerSaverSchemeId is null
                    && dirtyApplied.PowerSaverAppliedThreshold is null;

                // IsReadOnly 护栏：只读实例调用 Save 不覆盖磁盘文件
                loaded.IsReadOnly = true;
                loaded.PowerSaverEnabledByShima = false;
                loaded.Save();
                var afterReadOnly = AppConfig.LoadFromFile(cfgPath);
                var readOnlyOk = afterReadOnly.PowerSaverEnabledByShima;

                // 导入导出：Export 不含本机残留状态，Import 不覆盖目标机器的残留状态
                var exportJson = cfg.ExportToJson();
                var importTarget = new AppConfig
                {
                    PersistencePathOverride = Path.Combine(tempDir, "import-target.json"),
                    IsReadOnly = true,
                    PowerSaverEnabledByShima = true,
                    PowerSaverAppliedThreshold = 100,
                    PowerSaverRestoreThreshold = 35,
                    PowerSaverSchemeId = PlanB,
                };
                var importOk = importTarget.TryImportFromJson(exportJson, out var impErr)
                    && impErr is null
                    && importTarget.PowerSaverEnabledByShima
                    && importTarget.PowerSaverAppliedThreshold == 100
                    && importTarget.PowerSaverRestoreThreshold == 35
                    && importTarget.PowerSaverSchemeId == PlanB
                    && !exportJson.Contains(nameof(AppConfig.PowerSaverSchemeId), StringComparison.OrdinalIgnoreCase);

                Check("T6 AppConfig：隔离路径持久化往返、Normalize 边界与只读/导入护栏",
                    roundTripOk && normalizeOk && readOnlyOk && importOk,
                    $"rt={roundTripOk}, norm={normalizeOk}, ro={readOnlyOk}, imp={importOk}");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        // ---- 12. T6 PowerProvider + IslandWindow STA 集成：双语 UI 提示与一键恢复按钮闭环 ----
        {
            var prevLang = Loc.Current;
            try
            {
                var (uiOk, uiDetail) = RunSta(() =>
                {
                    var rawStatus = new NativeMethods.SYSTEM_POWER_STATUS
                    {
                        ACLineStatus = 1, // 故意接通 AC：常规 CanToggle=false，验证一键恢复仍可用
                        BatteryFlag = 8,
                        BatteryLifePercent = 82,
                        BatteryLifeTime = -1,
                    };
                    using var backend = new FakePowerSaverBackend
                    {
                        SupportsWnf = false,
                        HasBattery = true,
                        IsOnAc = true,
                        BatteryPercent = 82,
                        DcThreshold = 100,
                        LegacyFlag = false,
                        CanWriteDc = true,
                    };
                    using var saver = CreateService(backend);
                    saver.SeedPersistenceState(savedDcThreshold: null, enabledByShima: true, appliedThreshold: 100, schemeId: PlanA);

                    using var provider = new PowerProvider(
                        airPods: null,
                        powerStatusReader: () => (true, rawStatus),
                        pollInterval: TimeSpan.FromHours(1),
                        powerSaver: saver);
                    using var sched = new ActivityScheduler();
                    sched.Register(provider);

                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    provider.StartAsync().GetAwaiter().GetResult();

                    var rec = saver.ReconcileStartupState();
                    var noticeEn = sched.Peek();
                    var peekEn = provider.BuildPeek();
                    var enNoticeOk = rec.Outcome == PowerSaverReconciliationOutcome.ManualRestoreRequired
                        && provider.ManualRestorePending
                        && noticeEn is not null
                        && noticeEn.Id == PowerProvider.ManualRestoreActivityId
                        && noticeEn.WantsMainSlot
                        && noticeEn.Title == Loc.Island.PowerSaverManualRestoreTitle
                        && noticeEn.Subtitle == Loc.Island.PowerSaverManualRestoreSubtitle(20)
                        && peekEn is not null
                        && peekEn.AccentColor is { } ac && ac.R == 0xF5 && ac.G == 0xB8 && ac.B == 0x2E
                        && peekEn.Subtitle is { } psub && psub.Contains("20%", StringComparison.Ordinal);

                    Loc.SetLanguage(UiLanguage.Zh);
                    var noticeZh = sched.Peek();
                    var zhNoticeOk = noticeZh is not null
                        && noticeZh.Id == PowerProvider.ManualRestoreActivityId
                        && noticeZh.Title == "节电模式可能仍未恢复"
                        && noticeZh.Subtitle == "点击节电图标一键恢复至 20%";

                    var win = new IslandWindow();
                    try
                    {
                        win.BindScheduler(sched);
                        win.BindPower(provider);
                        win.BindPowerSaver(provider);
                        win.SnapExpandedActivityForTest(noticeZh!);
                        win.RefreshPowerSaverUiForTest();

                        var zhTipOk = win.IsPowerSaverButtonVisible
                            && win.PowerSaverButton.Cursor == Cursors.Hand
                            && Equals(win.PowerSaverButton.ToolTip, Loc.Island.PowerSaverManualRestoreTooltip(20))
                            && win.PowerSaverGlyph.Foreground is SolidColorBrush dg && dg.Color == Color.FromRgb(0xF5, 0xB8, 0x2E);

                        win.SetLightSurfaceForTest(true, immediate: true);
                        win.RefreshPowerSaverUiForTest();
                        var lightAmberOk = win.PowerSaverGlyph.Foreground is SolidColorBrush lg && lg.Color == Color.FromRgb(0xB4, 0x53, 0x09);

                        Loc.SetLanguage(UiLanguage.En);
                        FlushUi(DispatcherPriority.Background);
                        win.RefreshPowerSaverUiForTest();
                        var enTipOk = Equals(win.PowerSaverButton.ToolTip, Loc.Island.PowerSaverManualRestoreTooltip(20));

                        var clicked = win.ClickPowerSaverButtonForTest();
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        while ((win.IsPowerSaverTogglingForTest || provider.ManualRestorePending) && sw.ElapsedMilliseconds < 5000)
                        {
                            Thread.Sleep(15);
                            FlushUi(DispatcherPriority.Background);
                        }
                        FlushUi(DispatcherPriority.Background);

                        var restoredOk = clicked
                            && !win.IsPowerSaverTogglingForTest
                            && backend.DcThreshold == 20
                            && !saver.EnabledByShima
                            && !provider.ManualRestorePending
                            && sched.CurrentOf("power") is null;

                        return (enNoticeOk && zhNoticeOk && zhTipOk && lightAmberOk && enTipOk && restoredOk,
                            $"enN={enNoticeOk}, zhN={zhNoticeOk}, zhTip={zhTipOk}, lightAmb={lightAmberOk}, enTip={enTipOk}, restored={restoredOk}(dc={backend.DcThreshold}, pending={provider.ManualRestorePending})");
                    }
                    finally
                    {
                        win.Close();
                    }
                });

                Check("T6 UI 集成：双语模糊态提示、按钮琥珀提示与界面一键恢复闭环",
                    uiOk,
                    uiDetail);
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
            }
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private sealed class FakePowerSaverBackend : IPowerSaverBackend
    {
        public Guid? SchemeId { get; set; } = PlanA;
        public bool FailWnf { get; set; }
        public int FailWriteCall { get; set; }
        public int FailActivationCall { get; set; }
        public Action? BeforeWrite { get; set; }
        public Action? AfterWrite { get; set; }
        public bool SupportsWnf { get; set; }
        public bool HasBattery { get; set; } = true;
        public bool IsOnAc { get; set; }
        public int? BatteryPercent { get; set; } = 80;
        public bool LegacyFlag { get; set; }
        public bool WinRtOn { get; set; }
        public bool WnfOn { get; set; }
        public int? WnfStateValue { get; set; }
        public int? WnfOverrideValue { get; set; }
        public bool SimulateAutoThreshold { get; set; }
        public uint? SimulatedKernelThreshold { get; set; }
        public uint? DcThreshold { get; set; } = 20;
        public bool CanWriteDc { get; set; } = true;

        public bool IgnoreWnfWrites { get; set; }
        public bool IgnoreLegacyFlagUpdates { get; set; }

        public int WnfSetCalls { get; private set; }
        public List<WnfEnergySaverOverrideMode> WnfOverrideHistory { get; } = [];
        public int DcWriteCalls { get; private set; }

        private Action? _onChanged;

        public PowerSaverHardwareSnapshot ReadSnapshot() => new(
            HasSystemPower: true,
            HasBattery: HasBattery,
            IsOnAcPower: IsOnAc,
            BatteryPercent: BatteryPercent,
            LegacyBatterySaverFlag: LegacyFlag,
            WinRtEnergySaverOn: WinRtOn,
            SupportsWnfEnergySaver: SupportsWnf,
            WnfEnergySaverOn: WnfOn,
            DcThresholdPercent: DcThreshold,
            CanWriteDcThreshold: CanWriteDc,
            SchemeId: SchemeId,
            WnfStateValue: WnfStateValue,
            WnfOverrideValue: WnfOverrideValue);

        public bool TrySetWnfEnergySaver(bool enable, out int errorCode)
            => TrySetWnfEnergySaverOverride(
                enable ? WnfEnergySaverOverrideMode.ForceOn : WnfEnergySaverOverrideMode.Auto,
                out errorCode);

        public bool TrySetWnfEnergySaverOverride(WnfEnergySaverOverrideMode mode, out int errorCode)
        {
            WnfSetCalls++;
            WnfOverrideHistory.Add(mode);
            if (!SupportsWnf || FailWnf)
            {
                errorCode = unchecked((int)0xC0000034);
                return false;
            }

            if (!IgnoreWnfWrites)
            {
                WnfOverrideValue = (int)mode;
                if (SimulateAutoThreshold)
                {
                    var kernelThresh = SimulatedKernelThreshold ?? DcThreshold ?? 0;
                    var autoActive = !IsOnAc && HasBattery && BatteryPercent is { } pct && kernelThresh > 0 && pct <= kernelThresh;
                    var nextOn = mode switch
                    {
                        WnfEnergySaverOverrideMode.ForceOff => false,
                        WnfEnergySaverOverrideMode.ForceOn => true,
                        _ => autoActive,
                    };
                    WnfOn = nextOn;
                    LegacyFlag = nextOn;
                    WinRtOn = nextOn;
                    WnfStateValue = mode == WnfEnergySaverOverrideMode.ForceOff ? 0 : (nextOn ? 1 : 2);
                }
                else
                {
                    WnfOn = mode == WnfEnergySaverOverrideMode.ForceOn;
                    WnfStateValue = WnfOn ? 1 : (int)mode;
                }
            }

            errorCode = 0;
            return true;
        }

        public bool TryWriteDcThreshold(Guid scheme, uint expected, uint threshold,
            out uint errorCode, out bool attempted)
        {
            attempted = false;
            errorCode = 5;
            BeforeWrite?.Invoke();
            if (!CanWriteDc || scheme != SchemeId || expected != DcThreshold) return false;

            attempted = true;
            if (++DcWriteCalls == FailWriteCall) return false;
            DcThreshold = threshold;
            AfterWrite?.Invoke();
            if (scheme != SchemeId || DcWriteCalls == FailActivationCall) return false;
            if (!IgnoreLegacyFlagUpdates && !IsOnAc && HasBattery)
            {
                LegacyFlag = threshold >= (uint)(BatteryPercent ?? 100) && threshold > 0;
            }

            errorCode = 0;
            return true;
        }

        public void Subscribe(Action onChanged) => _onChanged = onChanged;

        public void Unsubscribe() => _onChanged = null;

        public void FireChanged() => _onChanged?.Invoke();

        public void Dispose() => _onChanged = null;
    }

    private static void FlushUi(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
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
                result = action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(30_000))
            throw new TimeoutException("STA test thread timed out (30s)");
        if (error is not null)
            throw error;
        return result!;
    }
}
