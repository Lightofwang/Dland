using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using Shima.Rendering;

namespace WeatherProbe;

/// <summary>
/// Regression tests for zero-plugin native Antigravity context window occupancy,
/// update_steps checklist progress, Provider growth/compaction/milestone state machine,
/// and WPF task popover / context preview card rendering (Dark &amp; Light, En &amp; Zh).
/// </summary>
internal static class AgyContextProgressTests
{
    public static void Run(Action<string, bool, string> check, long baseNow)
    {
        RunProtobufContextTests(check);
        RunChecklistJsonAndSqliteTests(check, baseNow);
        RunProviderStateMachineTests(check, baseNow);
        RunPlacementMathTests(check);
        RunStaUiAndBannerTests(check, baseNow);
    }

    private static void RunProtobufContextTests(Action<string, bool, string> check)
    {
        // 1. Full 8-category protobuf decode (ChatModel.field 9 -> field 10 -> field 1/4/3)
        var fullGenBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Gemini 4 Neon (XHigh)",
            inputTokens: 50_000,
            cacheReadTokens: 146_700,
            outputTokens: 3_000,
            usedTokens: 196_700,
            maxContextTokens: 786_432,
            categories:
            [
                ("System Prompt", true, 8_200),
                ("Tools", true, 7_400),
                ("Rules", true, 1_500),
                ("Skills", true, 4_600),
                ("Subagents", true, 2_100),
                ("Plugins", true, 900),
                ("Mcp Tools", true, 5_400),
                ("Chat Messages", false, 166_600),
            ]);

        var decodedFull = AgyUsageReader.DecodeGeneration(fullGenBytes, rowIdx: 5);
        var ctxFull = decodedFull?.ContextWindow;
        var sumCats = ctxFull?.Categories.Sum(c => c.Tokens) ?? 0;
        check(
            "Protobuf 上下文解码：完整 8 类明细精确命中、按 Token 降序排列且与服务商上报用量一致",
            decodedFull is { ModelName: "Gemini 4 Neon (XHigh)" }
            && ctxFull is { IsValid: true, UsedTokens: 196_700, MaxContextTokens: 786_432, HasBreakdown: true, Tone: AgyContextTone.Normal, IsProviderReported: true }
            && ctxFull.Categories.Count == 8
            && sumCats == 196_700
            && ctxFull.Categories[0] == new AgyContextCategorySlice(AgyContextCategoryKind.ChatMessages, false, 166_600)
            && ctxFull.Categories[1].Kind == AgyContextCategoryKind.SystemPrompt
            && ctxFull.FreeTokens == 786_432 - 196_700,
            $"used={ctxFull?.UsedTokens}, max={ctxFull?.MaxContextTokens}, cats={ctxFull?.Categories.Count}, sum={sumCats}, first={ctxFull?.Categories.FirstOrDefault()}");

        // 2. Degraded mode (no field 3 breakdown), zero/invalid max, overflow >100%, unknown category allowlist
        var noBreakdownBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Claude Opus 5.5 (High)",
            inputTokens: 30_000,
            cacheReadTokens: 400_000,
            outputTokens: 1_000,
            usedTokens: 430_000,
            maxContextTokens: 512_000,
            categories: null);
        var ctxNoBreakdown = AgyUsageReader.DecodeGeneration(noBreakdownBytes, 1)?.ContextWindow;

        var zeroMaxBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Gemini 4 Neon (XHigh)",
            inputTokens: 100,
            cacheReadTokens: 0,
            outputTokens: 10,
            usedTokens: 10_000,
            maxContextTokens: 0,
            categories: null);
        var ctxZeroMax = AgyUsageReader.DecodeGeneration(zeroMaxBytes, 2)?.ContextWindow;

        var overflowBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Gemini 4 Neon (XHigh)",
            inputTokens: 45_000,
            cacheReadTokens: 1_000_000,
            outputTokens: 10,
            usedTokens: 1_045_000,
            maxContextTokens: 1_000_000,
            categories:
            [
                ("Chat Messages", false, 1_020_000),
                ("Secret Future Instr", true, 15_000),
                ("Weird Custom Bucket", false, 10_000),
            ]);
        var ctxOverflow = AgyUsageReader.DecodeGeneration(overflowBytes, 3)?.ContextWindow;

        // Corrupt/truncated field 9 inside otherwise valid ChatModel must NOT break model/usage decode
        var corruptField9Bytes = BuildGenerationWithCorruptField9("Gemini 4 Neon (XHigh)", 12_345);
        var decodedCorrupt9 = AgyUsageReader.DecodeGeneration(corruptField9Bytes, 4);

        check(
            "Protobuf 上下文降级与边界：无明细降级总条、0 上限返回 null、溢出标 100%+、未知类别归白名单、field 9 损坏隔离不影响模型与用量",
            ctxNoBreakdown is { IsValid: true, HasBreakdown: false, Tone: AgyContextTone.Warning }
            && ctxZeroMax is null
            && ctxOverflow is { IsValid: true, IsOverflow: true, OverflowTokens: 45_000, FreeTokens: 0, Tone: AgyContextTone.Critical }
            && AgyQuotaFormat.FormatContextPercent(ctxOverflow) == "100%+"
            && ctxOverflow.Categories.Any(c => c.Kind == AgyContextCategoryKind.OtherInstructions && c.Tokens == 15_000)
            && ctxOverflow.Categories.Any(c => c.Kind == AgyContextCategoryKind.Other && c.Tokens == 10_000)
            && decodedCorrupt9 is { ModelName: "Gemini 4 Neon (XHigh)", InputTokens: 12_345, ContextWindow: null },
            $"noBreak={ctxNoBreakdown?.HasBreakdown}/{ctxNoBreakdown?.Tone}, zeroMax={ctxZeroMax is null}, over={ctxOverflow?.IsOverflow}/{ctxOverflow?.OverflowTokens}, corrupt9={decodedCorrupt9?.ModelName}/{decodedCorrupt9?.InputTokens}/{decodedCorrupt9?.ContextWindow is null}");

        // 3. Cross-category token sum overflow protection when usage AND used (field 1) are omitted
        var crossCatOverflowBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Gemini 4 Neon (XHigh)",
            inputTokens: 0,
            cacheReadTokens: 0,
            outputTokens: 10,
            usedTokens: null,
            maxContextTokens: 1_000,
            categories:
            [
                ("Chat Messages", false, long.MaxValue),
                ("System Prompt", true, long.MaxValue),
                ("Tools", true, 3),
            ]);
        var ctxCrossOverflow = AgyUsageReader.DecodeGeneration(crossCatOverflowBytes, 6)?.ContextWindow;
        check(
            "Protobuf 跨分类 token 累加溢出保护：缺失服务商统计与 used 且三类累加超 Int64.MaxValue 时饱和至溢出，不回绕为低占用",
            ctxCrossOverflow is { IsValid: true, UsedTokens: long.MaxValue, MaxContextTokens: 1_000, IsOverflow: true, Tone: AgyContextTone.Critical, IsProviderReported: false }
            && AgyQuotaFormat.FormatContextPercent(ctxCrossOverflow) == "100%+",
            $"used={ctxCrossOverflow?.UsedTokens}, max={ctxCrossOverflow?.MaxContextTokens}, over={ctxCrossOverflow?.IsOverflow}, pct={(ctxCrossOverflow is not null ? AgyQuotaFormat.FormatContextPercent(ctxCrossOverflow) : "null")}");

        // 4. Provider usage reconciliation: local tokenizer overestimate > 512K must NOT falsely show 100%+ when ~10% remains
        var falseOverflowBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Gemini Neon (XHigh)",
            inputTokens: 2_312,
            cacheReadTokens: 458_930,
            outputTokens: 110,
            usedTokens: 541_706,
            maxContextTokens: 512_000,
            categories:
            [
                ("Chat Messages", false, 507_823),
                ("Tools", true, 10_235),
                ("Skills", true, 10_119),
                ("Rules", true, 4_602),
                ("System Prompt", true, 3_613),
                ("Subagents", true, 3_536),
                ("Plugins", true, 1_619),
                ("Mcp Tools", true, 159),
            ]);
        var ctxFalseOverflow = AgyUsageReader.DecodeGeneration(falseOverflowBytes, 7)?.ContextWindow;
        var falseOverflowCatSum = ctxFalseOverflow?.Categories.Sum(c => c.Tokens) ?? 0;

        // Wire order reversed: field 9 appears BEFORE field 4 in ChatModel
        var reversedOrderBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Gemini Neon (XHigh)",
            inputTokens: 2_312,
            cacheReadTokens: 458_930,
            outputTokens: 110,
            usedTokens: 541_706,
            maxContextTokens: 512_000,
            categories:
            [
                ("Chat Messages", false, 507_823),
                ("Tools", true, 33_883),
            ],
            field9BeforeField4: true);
        var ctxReversedOrder = AgyUsageReader.DecodeGeneration(reversedOrderBytes, 8)?.ContextWindow;

        // Under-estimation catch: local est 470K (92%) while provider reported 510,242 (99.66% Critical)
        var underEstBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Gemini Neon (High)",
            inputTokens: 7_473,
            cacheReadTokens: 502_769,
            outputTokens: 433,
            usedTokens: 470_765,
            maxContextTokens: 512_000,
            categories: null);
        var ctxUnderEst = AgyUsageReader.DecodeGeneration(underEstBytes, 9)?.ContextWindow;

        // True provider overflow: provider 551,488 > 512,000 -> 100%+
        var trueOverflowBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Gemini 4 Neon (XHigh)",
            inputTokens: 551_488,
            cacheReadTokens: 0,
            outputTokens: 364,
            usedTokens: 595_844,
            maxContextTokens: 512_000,
            categories: null);
        var ctxTrueOverflow = AgyUsageReader.DecodeGeneration(trueOverflowBytes, 10)?.ContextWindow;

        // Estimate-only fallback when provider usage is absent (0 input + 0 cache)
        var estFallbackBytes = BuildGenerationWithContextProtobuf(
            modelName21: "Gemini Neon (XHigh)",
            inputTokens: 0,
            cacheReadTokens: 0,
            outputTokens: 0,
            usedTokens: 120_000,
            maxContextTokens: 512_000,
            categories: [("Chat Messages", false, 100_000), ("Tools", true, 20_000)]);
        var ctxEstFallback = AgyUsageReader.DecodeGeneration(estFallbackBytes, 11)?.ContextWindow;

        check(
            "服务商实际用量对齐：本地高估超限不误报 100%+、按最大余数精确摊分明细、低估补正、乱序字段一致、无上报回落估算",
            ctxFalseOverflow is { IsValid: true, UsedTokens: 461_242, MaxContextTokens: 512_000, IsOverflow: false, FreeTokens: 50_758, Tone: AgyContextTone.Warning, IsProviderReported: true }
            && AgyQuotaFormat.FormatContextPercent(ctxFalseOverflow) == "90%"
            && falseOverflowCatSum == 461_242
            && ctxFalseOverflow.Categories.Count == 8
            && ctxFalseOverflow.Categories[0].Kind == AgyContextCategoryKind.ChatMessages
            && ctxReversedOrder is { UsedTokens: 461_242, IsProviderReported: true }
            && ctxReversedOrder.Categories.Sum(c => c.Tokens) == 461_242
            && ctxUnderEst is { UsedTokens: 510_242, IsOverflow: false, Tone: AgyContextTone.Critical, IsProviderReported: true }
            && ctxTrueOverflow is { UsedTokens: 551_488, IsOverflow: true, OverflowTokens: 39_488, IsProviderReported: true }
            && AgyQuotaFormat.FormatContextPercent(ctxTrueOverflow) == "100%+"
            && ctxEstFallback is { UsedTokens: 120_000, IsProviderReported: false, Categories.Count: 2 },
            $"falseOver={ctxFalseOverflow?.UsedTokens}/{AgyQuotaFormat.FormatContextPercent(ctxFalseOverflow)}/sum={falseOverflowCatSum}, rev={ctxReversedOrder?.UsedTokens}, under={ctxUnderEst?.UsedTokens}/{ctxUnderEst?.Tone}, trueOver={ctxTrueOverflow?.UsedTokens}/{ctxTrueOverflow?.OverflowTokens}, estFb={ctxEstFallback?.UsedTokens}/{ctxEstFallback?.IsProviderReported}");
    }

    private static void RunChecklistJsonAndSqliteTests(Action<string, bool, string> check, long baseNow)
    {
        // 1. Streaming JSON checklist parser: normal, skipped/failed, strict 99% cap, explicit empty, unknown status
        var validJson = """
        [
          { "title": "secret@corp.internal C:\\Users\\private\\repo", "status": "done" },
          { "title": "step 2", "status": "done" },
          { "title": "step 3", "status": "in_progress" },
          { "title": "step 4", "status": "pending" },
          { "title": "step 5", "status": "skipped" },
          { "title": "step 6", "status": "failed" }
        ]
        """u8;
        var stValid = AgyUsageReader.TryParseChecklistStepsJson(validJson, 42, out var parsedValid);

        // 199/200 = 99.5% -> StrictPercent must clamp to 99, never round up to 100!
        var nearlyDone = new AgyTaskChecklistProgress(199, 1, 0, 0, 0, 200, 10);
        var allDone = new AgyTaskChecklistProgress(4, 0, 0, 0, 0, 4, 11);

        var stEmpty = AgyUsageReader.TryParseChecklistStepsJson("[]"u8, 43, out var parsedEmpty);
        var stUnknown = AgyUsageReader.TryParseChecklistStepsJson("""[{"title":"a","status":"archived"}]"""u8, 44, out var parsedUnknown);

        check(
            "Checklist 流式 JSON 解析：计数/StrictPercent 不提前进位 100%、空数组显式清空、未知状态降级",
            stValid == AgyUsageReader.ChecklistJsonParseStatus.Valid
            && parsedValid is { Done: 2, InProgress: 1, Pending: 1, Skipped: 1, Failed: 1, Total: 6, SourceStepIdx: 42 }
            && nearlyDone.StrictPercent == 99
            && allDone.StrictPercent == 100
            && stEmpty == AgyUsageReader.ChecklistJsonParseStatus.ExplicitEmpty && parsedEmpty is null
            && stUnknown == AgyUsageReader.ChecklistJsonParseStatus.InvalidOrUnsupported && parsedUnknown is null,
            $"valid={stValid}({parsedValid}), nearly={nearlyDone.StrictPercent}, empty={stEmpty}, unk={stUnknown}");

        var trailingSpace = AgyUsageReader.TryParseChecklistStepsJson("[] \r\n"u8, 45, out _);
        var trailingComment = AgyUsageReader.TryParseChecklistStepsJson("[] /* ok */"u8, 46, out _);
        var invalidSuffixes = new[] { """[{"status":"done"}] xx""", "[] []", "[] false", "[] /*" };
        var rejected = invalidSuffixes.All(json =>
            AgyUsageReader.TryParseChecklistStepsJson(Encoding.UTF8.GetBytes(json), 47, out var result)
                == AgyUsageReader.ChecklistJsonParseStatus.InvalidOrUnsupported && result is null);
        check("清单允许尾部空白和完整注释，拒绝杂字符、额外值及未结束的注释",
            trailingSpace == AgyUsageReader.ChecklistJsonParseStatus.ExplicitEmpty
            && trailingComment == AgyUsageReader.ChecklistJsonParseStatus.ExplicitEmpty && rejected,
            $"space={trailingSpace}, comment={trailingComment}, rejected={rejected}");

        // 2. End-to-end read-only WAL SQLite database probe (context + checklist + privacy + error/in-flight/empty/stale rules)
        var walNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-agy-ctx-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var dbPath = Path.Combine(tmpDir, "conv-active-1.db");
            var genBytes = BuildGenerationWithContextProtobuf(
                modelName21: "Gemini 4 Neon (XHigh)",
                inputTokens: 100_000,
                cacheReadTokens: 150_000,
                outputTokens: 4_000,
                usedTokens: 250_000,
                maxContextTokens: 1_000_000,
                categories:
                [
                    ("Chat Messages", false, 220_000),
                    ("System Prompt", true, 18_000),
                    ("Tools", true, 12_000),
                ]);

            var appliedChecklistPayload = BuildUpdateStepsPayloadProtobuf(
                """[{"title":"private@email.test D:\\secret\\plan","status":"done"},{"title":"b","status":"done"},{"title":"c","status":"in_progress"},{"title":"d","status":"pending"}]""");
            var failedChecklistPayload = BuildUpdateStepsPayloadProtobuf(
                """[{"title":"bad","status":"done"}]""");
            var inflightChecklistPayload = BuildUpdateStepsPayloadProtobuf(
                """[{"title":"inflight","status":"done"}]""");

            using (var walDb = OpenFullSchemaWalDb(dbPath, [(1, genBytes)],
            [
                // Turn 1 starts at USER_INPUT (step_type=14, status=3)
                (0, 14, 3, BuildTimestampMetadataProtobuf(walNow / 1000), null, null),
                (1, 132, 3, BuildToolMetadataProtobuf(walNow / 1000, "update_steps"), null, appliedChecklistPayload),
                // Errored update_steps must NOT overwrite step 1
                (2, 132, 3, BuildToolMetadataProtobuf(walNow / 1000, "update_steps"), Encoding.UTF8.GetBytes("err"), failedChecklistPayload),
                // In-flight update_steps (status=2) must NOT overwrite step 1
                (3, 132, 2, BuildToolMetadataProtobuf(walNow / 1000, "update_steps"), null, inflightChecklistPayload),
            ]))
            {
                var reader = new AgyUsageReader(() => true);
                var fast = reader.ProbeRunningConversations(tmpDir, walNow, isHostProcessAlive: () => true, bypassHostAliveCache: true);
                var task = fast.RunningTasks.FirstOrDefault();

                var fastOk = fast.RunningTasks.Count == 1
                    && task?.Context is { IsValid: true, UsedTokens: 250_000, MaxContextTokens: 1_000_000, HasBreakdown: true }
                    && task.Checklist is { Done: 2, InProgress: 1, Pending: 1, Total: 4, SourceStepIdx: 1 };

                // Full ReadUsage path should produce the same context + checklist
                var full = reader.ReadUsage(tmpDir, walNow, () => true);
                var fullTask = full.RunningTasks.FirstOrDefault();
                var fullOk = full.RunningTasks.Count == 1
                    && fullTask?.Context is { UsedTokens: 250_000, MaxContextTokens: 1_000_000 }
                    && fullTask.Checklist is { Done: 2, Total: 4, SourceStepIdx: 1 };

                // Same turn across 40+ generic tool steps + a queued follow-up USER_INPUT (status=11):
                // checklist MUST remain retained (no fixed 24-step or 32-row expiry).
                for (var s = 4; s <= 43; s++)
                    walDb.AppendFullStep(s, 132, 3, BuildToolMetadataProtobuf(walNow / 1000, "run_command"), null, null);
                walDb.AppendFullStep(44, 14, 11, BuildTimestampMetadataProtobuf(walNow / 1000), null, null); // QUEUED follow-up
                walDb.AppendFullStep(45, 132, 2, BuildToolMetadataProtobuf(walNow / 1000, "run_command"), null, null);
                var fastSameTurn = reader.ProbeRunningConversations(tmpDir, walNow + 500, isHostProcessAlive: () => true, bypassHostAliveCache: true);
                var sameTurnOk = fastSameTurn.RunningTasks.Count == 1
                    && fastSameTurn.RunningTasks[0].Checklist is { Done: 2, Total: 4, SourceStepIdx: 1 };

                // Appending an applied empty update_steps [] in the same turn must CLEAR checklist (not resurrect step 1!)
                walDb.AppendFullStep(46, 132, 3, BuildToolMetadataProtobuf(walNow / 1000, "update_steps"), null, BuildUpdateStepsPayloadProtobuf("[]"));
                walDb.AppendFullStep(47, 132, 2, BuildToolMetadataProtobuf(walNow / 1000, "run_command"), null, null);
                var fastCleared = reader.ProbeRunningConversations(tmpDir, walNow + 1000, isHostProcessAlive: () => true, bypassHostAliveCache: true);
                var clearedOk = fastCleared.RunningTasks.Count == 1 && fastCleared.RunningTasks[0].Checklist is null;

                // Turn 1 writes an all-done (100%) checklist at idx=99 (still active at idx=100);
                // then Turn 2 begins with USER_INPUT at idx=101 and runs idx=102..103 without calling
                // update_steps yet -> MUST return null (NOT Turn 1's 100%!).
                walDb.AppendFullStep(99, 132, 3, BuildToolMetadataProtobuf(walNow / 1000, "update_steps"), null,
                    BuildUpdateStepsPayloadProtobuf("""[{"title":"old","status":"done"},{"title":"old2","status":"done"}]"""));
                walDb.AppendFullStep(100, 132, 2, BuildToolMetadataProtobuf(walNow / 1000, "run_command"), null, null);
                var turn1AllDone = reader.ProbeRunningConversations(tmpDir, walNow + 1500, isHostProcessAlive: () => true, bypassHostAliveCache: true);
                var turn1AllDoneOk = turn1AllDone.RunningTasks.Count == 1
                    && turn1AllDone.RunningTasks[0].Checklist is { Done: 2, Total: 2, SourceStepIdx: 99 };

                walDb.ExecSql("UPDATE steps SET status = 3 WHERE idx = 100;");
                walDb.AppendFullStep(101, 14, 3, BuildTimestampMetadataProtobuf(walNow / 1000), null, null); // Turn 2 USER_INPUT
                walDb.AppendFullStep(102, 15, 3, BuildTimestampMetadataProtobuf(walNow / 1000), null, null); // Planner response
                walDb.AppendFullStep(103, 132, 2, BuildToolMetadataProtobuf(walNow / 1000, "run_command"), null, null); // Running tool
                var fastCrossTurn = reader.ProbeRunningConversations(tmpDir, walNow + 2000, isHostProcessAlive: () => true, bypassHostAliveCache: true);
                var fullCrossTurn = reader.ReadUsage(tmpDir, walNow + 2000, () => true);
                var crossTurnClearedOk = turn1AllDoneOk
                    && fastCrossTurn.RunningTasks.Count == 1
                    && fastCrossTurn.RunningTasks[0].Checklist is null
                    && fullCrossTurn.RunningTasks.Count == 1
                    && fullCrossTurn.RunningTasks[0].Checklist is null;

                // Once Turn 2 emits its own update_steps at idx=104, Turn 2's checklist is shown cleanly
                walDb.AppendFullStep(104, 132, 3, BuildToolMetadataProtobuf(walNow / 1000, "update_steps"), null,
                    BuildUpdateStepsPayloadProtobuf("""[{"title":"new1","status":"done"},{"title":"new2","status":"in_progress"},{"title":"new3","status":"pending"}]"""));
                walDb.AppendFullStep(105, 132, 2, BuildToolMetadataProtobuf(walNow / 1000, "run_command"), null, null);
                var fastNewTurnList = reader.ProbeRunningConversations(tmpDir, walNow + 2500, isHostProcessAlive: () => true, bypassHostAliveCache: true);
                var newTurnListOk = fastNewTurnList.RunningTasks.Count == 1
                    && fastNewTurnList.RunningTasks[0].Checklist is { Done: 1, InProgress: 1, Pending: 1, Total: 3, SourceStepIdx: 104 };

                // Transient lock across turn boundary must NEVER resurrect Turn 2's checklist into Turn 3
                walDb.AppendFullStep(106, 132, 3, BuildToolMetadataProtobuf(walNow / 1000, "update_steps"), null,
                    BuildUpdateStepsPayloadProtobuf("""[{"title":"done1","status":"done"},{"title":"done2","status":"done"}]"""));
                walDb.AppendFullStep(107, 132, 2, BuildToolMetadataProtobuf(walNow / 1000, "run_command"), null, null);
                // Seed cache with Turn 2's 2/2 checklist
                var seededTurn2 = reader.ProbeRunningConversations(tmpDir, walNow + 3000, isHostProcessAlive: () => true, bypassHostAliveCache: true);
                var seededFull2 = reader.ReadUsage(tmpDir, walNow + 3000, () => true);
                var seededOk = seededTurn2.RunningTasks.Count == 1
                    && seededTurn2.RunningTasks[0].Checklist is { Done: 2, Total: 2, SourceStepIdx: 106 }
                    && seededFull2.RunningTasks.Count == 1
                    && seededFull2.RunningTasks[0].Checklist is { Done: 2, Total: 2, SourceStepIdx: 106 };

                // Now simulate exclusive DB lock when Turn 3 starts (transient SQLITE_BUSY on both paths)
                walDb.ExecSql("PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE;");
                walDb.AppendFullStep(108, 14, 3, BuildTimestampMetadataProtobuf(walNow / 1000), null, null);
                walDb.AppendFullStep(109, 132, 2, BuildToolMetadataProtobuf(walNow / 1000, "run_command"), null, null);
                // Commit while keeping EXCLUSIVE lock so WAL & SHM mutate while reader hits SQLITE_BUSY
                walDb.ExecSql("COMMIT;");
                var fastBusyTurn3 = reader.ProbeRunningConversations(tmpDir, walNow + 3500, isHostProcessAlive: () => true, bypassHostAliveCache: true);
                var fullBusyTurn3 = reader.ReadUsage(tmpDir, walNow + 3500, () => true);
                walDb.ExecSql("PRAGMA locking_mode=NORMAL; SELECT 1 FROM steps LIMIT 1;");
                var transientNoLeakOk = fastBusyTurn3.RunningTasks.All(t => t.Checklist is null)
                    && fullBusyTurn3.RunningTasks.All(t => t.Checklist is null);

                // After lock releases, Turn 3 confirms no checklist (null)
                var fastTurn3Clean = reader.ProbeRunningConversations(tmpDir, walNow + 4000, isHostProcessAlive: () => true, bypassHostAliveCache: true);
                var turn3CleanOk = fastTurn3Clean.RunningTasks.Count == 1 && fastTurn3Clean.RunningTasks[0].Checklist is null;

                // Privacy check: task title email/path never present in serialized task descriptor
                var taskStr = task?.ToString() ?? string.Empty;
                var privacyOk = !taskStr.Contains("private@email.test", StringComparison.OrdinalIgnoreCase)
                    && !taskStr.Contains("secret", StringComparison.OrdinalIgnoreCase)
                    && !taskStr.Contains('@');

                check(
                    "只读 WAL SQLite 端到端清单轮次边界：同轮多步+排队消息保留、空清单清空、跨轮清除、新轮建表、瞬时锁库不带回旧清单与零隐私泄露",
                    fastOk && fullOk && sameTurnOk && clearedOk && crossTurnClearedOk && newTurnListOk && seededOk && transientNoLeakOk && turn3CleanOk && privacyOk,
                    $"fast={fastOk}, full={fullOk}, sameTurn={sameTurnOk}, cleared={clearedOk}, crossTurn={crossTurnClearedOk}, newTurn={newTurnListOk}, seeded={seededOk}, busyNoLeak={transientNoLeakOk}, turn3Clean={turn3CleanOk}, privacy={privacyOk}");
            }

            // SQLite can overwrite the mutable tail without changing its index or byte count.
            var rewriteDir = Directory.CreateDirectory(Path.Combine(tmpDir, "tail-rewrite")).FullName;
            var rewritePath = Path.Combine(rewriteDir, "rewrite.db");
            static byte[] Generation(long used, string model) => BuildGenerationWithContextProtobuf(
                model, used - 80_000, 80_000, 4_000, used, 1_000_000, [("Chat Messages", false, used)]);
            var first = Generation(250_000, "Gemini 4 Neon (XHigh)");
            var equalSize = Generation(350_000, "Gemini 5 Neon (XHigh)");
            var longer = Generation(450_000, "Gemini 5 Neon (Extended)");
            using (var liveDb = OpenFullSchemaWalDb(rewritePath, [(1, first)],
            [
                (1, 14, 3, BuildTimestampMetadataProtobuf(walNow / 1000), null, null),
                (2, 132, 2, BuildToolMetadataProtobuf(walNow / 1000, "run_command"), null, null),
            ]))
            {
                var warm = new AgyUsageReader(() => true);
                AgyUsageReader.DbReadResult? prior = null;
                var tick = walNow;
                bool Matches(long expected, int count)
                {
                    tick += 500;
                    var fast = warm.ProbeRunningConversations(rewriteDir, tick);
                    var full = warm.ReadUsage(rewriteDir, tick, () => true);
                    var fresh = new AgyUsageReader(() => true).ReadUsage(rewriteDir, tick, () => true);
                    prior = AgyUsageReader.ReadSingleDatabaseWithState(rewritePath, prior);
                    var cold = AgyUsageReader.ReadSingleDatabaseWithState(rewritePath);
                    return fast.RunningTasks.Single().Context?.UsedTokens == expected
                        && full.RunningTasks.Single().Context?.UsedTokens == expected
                        && fresh.RunningTasks.Single().Context?.UsedTokens == expected
                        && fast.RunningConversations.Single().ModelName == cold.LatestModelName
                        && prior.LatestContext?.UsedTokens == expected && prior.Events.Count == count
                        && prior.Events.SequenceEqual(cold.Events);
                }
                var seeded = Matches(250_000, 1);
                liveDb.ExecSql($"UPDATE gen_metadata SET data=X'{Convert.ToHexString(equalSize)}' WHERE idx=1;");
                var same = Matches(350_000, 1);
                liveDb.ExecSql($"UPDATE gen_metadata SET data=X'{Convert.ToHexString(longer)}' WHERE idx=1;");
                var resized = Matches(450_000, 1);
                liveDb.AppendGenRow(2, equalSize);
                var appended = Matches(350_000, 2);
                var noContext = BuildGenerationModelOnlyProtobuf("Gemini 5 Neon", 1_200, 200);
                liveDb.ExecSql($"UPDATE gen_metadata SET data=X'{Convert.ToHexString(noContext)}' WHERE idx=2;");
                var fallback = Matches(450_000, 2);
                check("WAL 末行等长覆盖、变长、追加和清除上下文时，快查、增量统计和新实例一致",
                    first.Length == equalSize.Length && longer.Length > first.Length
                    && seeded && same && resized && appended && fallback,
                    $"seed={seeded}, same={same}, resized={resized}, append={appended}, fallback={fallback}");
            }

            // 3. Fast probe vs full refresh consistency when latest 3 gen_metadata rows omit context (reader -> provider)
            var convDir2 = Path.Combine(tmpDir, "fast-probe-ctx");
            Directory.CreateDirectory(convDir2);
            var dbPath2 = Path.Combine(convDir2, "conv-fast-ctx.db");
            var genWithCtx10 = BuildGenerationWithContextProtobuf(
                modelName21: "Gemini 4 Neon (XHigh)",
                inputTokens: 50_000,
                cacheReadTokens: 200_000,
                outputTokens: 2_000,
                usedTokens: 250_000,
                maxContextTokens: 1_000_000,
                categories:
                [
                    ("Chat Messages", false, 200_000),
                    ("Tools", true, 50_000),
                ]);
            var genModelOnly = BuildGenerationModelOnlyProtobuf("Gemini 4 Neon (XHigh)", inputTokens: 1_200, outputTokens: 200);

            var provNow = walNow;
            using (var walDb2 = OpenFullSchemaWalDb(dbPath2,
            [
                (10, genWithCtx10),
                (11, genModelOnly),
                (12, genModelOnly),
                (13, genModelOnly),
            ],
            [
                (1, 14, 3, BuildTimestampMetadataProtobuf(provNow / 1000), null, null),
                (2, 132, 2, BuildToolMetadataProtobuf(provNow / 1000, "run_command"), null, null),
            ]))
            using (var provider = new AgyQuotaProvider(convDir2, convDir2, clockMs: () => provNow, isHostProcessAlive: () => true))
            {
                var fullSnap = provider.RefreshNowForTest();
                var fullCtxOk = fullSnap.RunningTasks.Count == 1
                    && fullSnap.RunningTasks[0].Context is { IsValid: true, UsedTokens: 250_000, MaxContextTokens: 1_000_000 };

                // Mutate WAL so fast probe must re-read DB (not reuse stale cache), while newest 3 gen_metadata still omit context
                walDb2.AppendFullStep(3, 132, 2, BuildToolMetadataProtobuf(provNow / 1000, "run_command"), null, null);
                provNow += 1_000;
                var fastRes = provider.FastProbeNowForTest();
                var fastCtxOk = fastRes.RunningTasks.Count == 1
                    && fastRes.RunningTasks[0].Context is { IsValid: true, UsedTokens: 250_000, MaxContextTokens: 1_000_000 }
                    && provider.CurrentSnapshot?.RunningTasks.FirstOrDefault()?.Context is { IsValid: true, UsedTokens: 250_000, MaxContextTokens: 1_000_000 };

                // Appending idx=14 WITH a newer valid context must update immediately via fast probe
                var genWithCtx14 = BuildGenerationWithContextProtobuf(
                    modelName21: "Gemini 4 Neon (XHigh)",
                    inputTokens: 60_000,
                    cacheReadTokens: 260_000,
                    outputTokens: 3_000,
                    usedTokens: 320_000,
                    maxContextTokens: 1_000_000,
                    categories:
                    [
                        ("Chat Messages", false, 260_000),
                        ("Tools", true, 60_000),
                    ]);
                walDb2.AppendGenRow(14, genWithCtx14);
                provNow += 1_000;
                var fastUpdated = provider.FastProbeNowForTest();
                var fastUpdatedOk = fastUpdated.RunningTasks.Count == 1
                    && fastUpdated.RunningTasks[0].Context is { IsValid: true, UsedTokens: 320_000, MaxContextTokens: 1_000_000 };

                // Category-only breakdown change (same total 320K, same count=2, tokens shifted 260K/60K -> 120K/200K)
                // MUST be detected by provider and emit SnapshotChanged with updated category breakdown!
                var snapEvents = new List<AgyQuotaSnapshot?>();
                provider.SnapshotChanged += s => snapEvents.Add(s);

                var genShifted15 = BuildGenerationWithContextProtobuf(
                    modelName21: "Gemini 4 Neon (XHigh)",
                    inputTokens: 60_000,
                    cacheReadTokens: 260_000,
                    outputTokens: 3_000,
                    usedTokens: 320_000,
                    maxContextTokens: 1_000_000,
                    categories:
                    [
                        ("Chat Messages", false, 120_000),
                        ("Tools", true, 200_000),
                    ]);
                walDb2.AppendGenRow(15, genShifted15);
                provNow += 1_000;
                _ = provider.FastProbeNowForTest();
                var shiftedCtx = provider.CurrentSnapshot?.RunningTasks.FirstOrDefault()?.Context;
                var catShiftCommittedOk = snapEvents.Count >= 1
                    && shiftedCtx is { UsedTokens: 320_000, Categories.Count: 2 }
                    && shiftedCtx.Categories[0] == new AgyContextCategorySlice(AgyContextCategoryKind.Tools, true, 200_000)
                    && shiftedCtx.Categories[1] == new AgyContextCategorySlice(AgyContextCategoryKind.ChatMessages, false, 120_000);

                // Appending a failed/rate-limited estimate-only attempt (0 input + 0 cache, inflated est > 1M)
                // MUST NOT overwrite landed provider-reported 320K across fast probe, full refresh, or incremental tail!
                var genFailedEst16 = BuildGenerationWithContextProtobuf(
                    modelName21: "Gemini 4 Neon (XHigh)",
                    inputTokens: 0,
                    cacheReadTokens: 0,
                    outputTokens: 0,
                    usedTokens: 1_120_000,
                    maxContextTokens: 1_000_000,
                    categories: [("Chat Messages", false, 1_120_000)]);
                walDb2.AppendGenRow(16, genFailedEst16);
                provNow += 1_000;
                var fastAfterFail = provider.FastProbeNowForTest();
                var fullAfterFail = provider.RefreshNowForTest();
                var coldAfterFail = AgyUsageReader.ReadSingleDatabaseWithState(dbPath2);
                var failedNoSpikeOk = fastAfterFail.RunningTasks.Single().Context is { UsedTokens: 320_000, IsOverflow: false, IsProviderReported: true }
                    && fullAfterFail.RunningTasks.Single().Context is { UsedTokens: 320_000, IsOverflow: false, IsProviderReported: true }
                    && coldAfterFail.LatestContext is { UsedTokens: 320_000, IsOverflow: false, IsProviderReported: true };

                // Once the next generation lands with provider usage (461,242 / 512,000 while est=541,706), all paths reconcile to 90%
                var genLanded17 = BuildGenerationWithContextProtobuf(
                    modelName21: "Gemini 4 Neon (XHigh)",
                    inputTokens: 2_312,
                    cacheReadTokens: 458_930,
                    outputTokens: 220,
                    usedTokens: 541_706,
                    maxContextTokens: 512_000,
                    categories: [("Chat Messages", false, 500_000), ("Tools", true, 41_706)]);
                walDb2.AppendGenRow(17, genLanded17);
                provNow += 1_000;
                var fastLanded = provider.FastProbeNowForTest();
                var fullLanded = provider.RefreshNowForTest();
                var landedReconcileOk = fastLanded.RunningTasks.Single().Context is { UsedTokens: 461_242, MaxContextTokens: 512_000, IsOverflow: false, IsProviderReported: true }
                    && fullLanded.RunningTasks.Single().Context is { UsedTokens: 461_242, MaxContextTokens: 512_000, IsOverflow: false, IsProviderReported: true }
                    && AgyQuotaFormat.FormatContextPercent(fastLanded.RunningTasks.Single().Context) == "90%"
                    && fastLanded.RunningTasks.Single().Context!.Categories.Sum(c => c.Tokens) == 461_242;

                check(
                    "Reader→Provider 联调：前溯上下文、分类变化提交、失败零上报行不倒退估算、落地行三路统一按服务商用量对齐",
                    fullCtxOk && fastCtxOk && fastUpdatedOk && catShiftCommittedOk && failedNoSpikeOk && landedReconcileOk,
                    $"fullCtx={fullCtxOk}, fastCtx={fastCtxOk}, fastUpd={fastUpdatedOk}, catShift={catShiftCommittedOk}(events={snapEvents.Count}, first={shiftedCtx?.Categories.FirstOrDefault()}), failNoSpike={failedNoSpikeOk}, landed={landedReconcileOk}");
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void RunProviderStateMachineTests(Action<string, bool, string> check, long baseNow)
    {
        // 1. Pure growth rate / ETA calculator boundaries (normal, too short, too slow, >12h horizon, long.MaxValue no OverflowException)
        var (rateOkVal, etaOkVal) = AgyQuotaProvider.ComputeContextGrowthEstimate(
            [(baseNow, 700_000), (baseNow + 120_000, 720_000)],
            1_000_000);
        // 20K in 2 min = 10K/min; 280K free -> 28 min ETA
        var (rateTooShort, etaTooShort) = AgyQuotaProvider.ComputeContextGrowthEstimate(
            [(baseNow, 700_000), (baseNow + 10_000, 720_000)],
            1_000_000);
        var (rateTooSlow, etaTooSlow) = AgyQuotaProvider.ComputeContextGrowthEstimate(
            [(baseNow, 700_000), (baseNow + 120_000, 700_500)],
            1_000_000);
        // Beyond 12h horizon: 2K/min with ~1.998M free -> ~16.65h > 12h -> rate kept, ETA null
        var (rateBeyondHorizon, etaBeyondHorizon) = AgyQuotaProvider.ComputeContextGrowthEstimate(
            [(0L, 0L), (60_000L, 2_000L)],
            2_000_000L);
        // Huge finite capacity (long.MaxValue): must check horizon BEFORE TimeSpan.FromSeconds (no OverflowException!)
        var (rateHugeMax, etaHugeMax) = AgyQuotaProvider.ComputeContextGrowthEstimate(
            [(0L, 0L), (60_000L, 2_000L)],
            long.MaxValue);

        check(
            "上下文增长速率与触顶 ETA：正常速率准确预测、跨度不足/过慢/超 12h/Int64.MaxValue 均安全返回无溢出异常",
            rateOkVal is > 9_900 and < 10_100
            && etaOkVal is { TotalMinutes: >= 27.9 and <= 28.1 }
            && rateTooShort is null && etaTooShort is null
            && rateTooSlow is null && etaTooSlow is null
            && rateBeyondHorizon is > 1_900 and < 2_100 && etaBeyondHorizon is null
            && rateHugeMax is > 1_900 and < 2_100 && etaHugeMax is null,
            $"rate={rateOkVal:F0}, eta={etaOkVal?.TotalMinutes:F1}m, horizon={rateBeyondHorizon:F0}/{etaBeyondHorizon}, huge={rateHugeMax:F0}/{etaHugeMax}");

        // 1b. Structured ContextSnapshotsEquivalent: same total & same count, different tokens / kind / instructions flag
        var eqSnapA = new AgyContextWindowSnapshot(10_000, 100_000,
        [
            new(AgyContextCategoryKind.ChatMessages, false, 7_000),
            new(AgyContextCategoryKind.Tools, true, 3_000),
        ], baseNow);
        var eqSnapASame = new AgyContextWindowSnapshot(10_000, 100_000,
        [
            new(AgyContextCategoryKind.ChatMessages, false, 7_000),
            new(AgyContextCategoryKind.Tools, true, 3_000),
        ], baseNow + 5_000);
        var eqSnapDiffTokens = new AgyContextWindowSnapshot(10_000, 100_000,
        [
            new(AgyContextCategoryKind.ChatMessages, false, 4_000),
            new(AgyContextCategoryKind.Tools, true, 6_000),
        ], baseNow);
        var eqSnapDiffKind = new AgyContextWindowSnapshot(10_000, 100_000,
        [
            new(AgyContextCategoryKind.ChatMessages, false, 7_000),
            new(AgyContextCategoryKind.McpTools, true, 3_000),
        ], baseNow);
        var eqSnapDiffFlag = new AgyContextWindowSnapshot(10_000, 100_000,
        [
            new(AgyContextCategoryKind.ChatMessages, false, 7_000),
            new(AgyContextCategoryKind.Tools, false, 3_000),
        ], baseNow);

        check(
            "ContextSnapshotsEquivalent 结构化分类比较：同明细判等，总量与分类数不变但分布/种类/标记变化判不等",
            AgyQuotaProvider.ContextSnapshotsEquivalent(eqSnapA, eqSnapASame)
            && !AgyQuotaProvider.ContextSnapshotsEquivalent(eqSnapA, eqSnapDiffTokens)
            && !AgyQuotaProvider.ContextSnapshotsEquivalent(eqSnapA, eqSnapDiffKind)
            && !AgyQuotaProvider.ContextSnapshotsEquivalent(eqSnapA, eqSnapDiffFlag),
            "structured category slice comparison failed");

        // 2. Context milestone state machine: cold-start suppression, 80% -> 92% -> overflow, hysteresis, compaction reset
        var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-agy-prov-ctx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var provider = new AgyQuotaProvider(tmpDir, tmpDir, clockMs: () => baseNow, isHostProcessAlive: () => true);
            var emitted = new List<AgyMilestoneEvent>();
            provider.MilestoneTriggered += ev => emitted.Add(ev);

            AgyQuotaSnapshot MakeSnap(string taskKey, long used, long max, long atMs) =>
                AgyQuotaParser.CreateEmptySnapshot(atMs) with
                {
                    RunningTasks =
                    [
                        new AgyRunningTaskInfo(
                            taskKey,
                            "Generating",
                            TimeSpan.FromSeconds(20),
                            "G4 Neon · XHigh",
                            Context: new AgyContextWindowSnapshot(used, max, [], atMs)),
                    ],
                };

            // Cold start at 85% -> baseline seeded, ZERO milestone fired
            provider.EvaluateTransitionForTest(MakeSnap("#COLD01", 850_000, 1_000_000, baseNow), baseNow);
            var coldSilentOk = emitted.Count == 0;

            // Fresh conversation starts at 50% -> crosses 80% -> bounces 78% / 81% (hysteresis) -> crosses 92% -> crosses 103% -> compacts to 18%
            provider.EvaluateTransitionForTest(MakeSnap("#LIVE01", 500_000, 1_000_000, baseNow + 1_000), baseNow + 1_000);
            provider.EvaluateTransitionForTest(MakeSnap("#LIVE01", 810_000, 1_000_000, baseNow + 61_000), baseNow + 61_000);
            provider.EvaluateTransitionForTest(MakeSnap("#LIVE01", 780_000, 1_000_000, baseNow + 70_000), baseNow + 70_000);
            provider.EvaluateTransitionForTest(MakeSnap("#LIVE01", 815_000, 1_000_000, baseNow + 80_000), baseNow + 80_000);
            provider.EvaluateTransitionForTest(MakeSnap("#LIVE01", 930_000, 1_000_000, baseNow + 120_000), baseNow + 120_000);
            provider.EvaluateTransitionForTest(MakeSnap("#LIVE01", 1_030_000, 1_000_000, baseNow + 150_000), baseNow + 150_000);
            provider.EvaluateTransitionForTest(MakeSnap("#LIVE01", 180_000, 1_000_000, baseNow + 180_000), baseNow + 180_000);

            var compactedCtx = provider.CurrentSnapshot?.RunningTasks.FirstOrDefault(t => t.TaskKey == "#LIVE01")?.Context;
            var seqOk = emitted.Count == 4
                && emitted[0].Kind == AgyMilestoneKind.ContextWarning80
                && emitted[1].Kind == AgyMilestoneKind.ContextCritical92
                && emitted[2].Kind == AgyMilestoneKind.ContextOverflow
                && emitted[3] is { Kind: AgyMilestoneKind.ContextCompacted, SavedTokens: 850_000 }
                && compactedCtx is { LastCompactedSavedTokens: 850_000 };

            // After compaction, crossing 80% again must re-arm and fire ContextWarning80 once more
            provider.EvaluateTransitionForTest(MakeSnap("#LIVE01", 820_000, 1_000_000, baseNow + 240_000), baseNow + 240_000);
            var rearmedOk = emitted.Count == 5 && emitted[4].Kind == AgyMilestoneKind.ContextWarning80;

            // Huge maxContextTokens (long.MaxValue) inside provider enrichment must NOT throw or abort refresh
            provider.EvaluateTransitionForTest(MakeSnap("#HUGE01", 0, long.MaxValue, baseNow + 300_000), baseNow + 300_000);
            provider.EvaluateTransitionForTest(MakeSnap("#HUGE01", 2_000, long.MaxValue, baseNow + 360_000), baseNow + 360_000);
            var hugeEnrichCtx = provider.CurrentSnapshot?.RunningTasks.FirstOrDefault(t => t.TaskKey == "#HUGE01")?.Context;
            var hugeEnrichOk = hugeEnrichCtx is { TokensPerMinute: > 1_900 and < 2_100, EstimatedTimeToFull: null };

            check(
                "上下文里程碑状态机：冷启动 85% 静默、80%→92%→溢出单次跨档、迟滞防抖、压缩释放 850K 重武装及超大容量 ETA 不中断刷新",
                coldSilentOk && seqOk && rearmedOk && hugeEnrichOk,
                $"coldSilent={coldSilentOk}, hugeEnrich={hugeEnrichOk}, emitted=[{string.Join(",", emitted.Select(e => $"{e.Kind}({e.Percent}%/{e.SavedTokens})"))}]");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void RunPlacementMathTests(Action<string, bool, string> check)
    {
        var workArea = new Rect(0, 0, 1920, 1040);
        var cardSize = new Size(252, 230);

        // Centered popover -> plenty of right space -> opens on right with caret on left edge
        var rightPlace = AgyContextPreviewWindow.ComputePreviewPlacement(
            new Rect(1000, 54, 272, 120),
            new Rect(1010, 82, 252, 25),
            cardSize,
            workArea);
        var rightOk = !rightPlace.CaretOnRightEdge
            && Math.Abs((rightPlace.WindowLeftDip + AgyContextPreviewWindow.PadLeftRightDip) - (1000 + 272 + 9)) < 0.1
            && rightPlace.CaretTopDip >= 14.0;

        // Popover near right screen edge -> auto-flips to left with caret on right edge
        var flipPlace = AgyContextPreviewWindow.ComputePreviewPlacement(
            new Rect(1640, 54, 272, 120),
            new Rect(1650, 82, 252, 25),
            cardSize,
            workArea);
        var flipOk = flipPlace.CaretOnRightEdge
            && Math.Abs((flipPlace.WindowLeftDip + AgyContextPreviewWindow.PadLeftRightDip) - (1640 - 9 - 252)) < 0.1;

        check(
            "悬浮上下文预览卡定位：默认右侧 9px 展开、贴屏幕右缘自动左翻且尖角纵坐标安全夹紧",
            rightOk && flipOk,
            $"right=({rightPlace.WindowLeftDip:F1}, flip={rightPlace.CaretOnRightEdge}, caret={rightPlace.CaretTopDip:F1}), flip=({flipPlace.WindowLeftDip:F1}, flip={flipPlace.CaretOnRightEdge})");
    }

    private static void RunStaUiAndBannerTests(Action<string, bool, string> check, long baseNow)
    {
        var prevLang = Loc.Current;
        var results = new List<(string Name, bool Ok, string Detail)>();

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

                // 1. AgyContextPreviewCard all 7 visual states across Dark/Light & En/Zh
                var card = new AgyContextPreviewCard();
                string CardTexts(AgyRunningTaskInfo t, bool light)
                {
                    card.Update(t, light);
                    card.Measure(new Size(AgyContextPreviewCard.CardWidthDip, 600));
                    card.Arrange(new Rect(0, 0, AgyContextPreviewCard.CardWidthDip, card.DesiredSize.Height));
                    var list = new List<string>();
                    CollectVisibleTexts(card, list);
                    return string.Join(" | ", list);
                }

                Loc.SetLanguage(UiLanguage.Zh, notify: false);
                var normalTask = new AgyRunningTaskInfo("#A1", "Generating", TimeSpan.FromSeconds(40), "G4 Neon · XHigh",
                    new AgyContextWindowSnapshot(172_381, 1_000_000,
                    [
                        new(AgyContextCategoryKind.ChatMessages, false, 147_000),
                        new(AgyContextCategoryKind.SystemPrompt, true, 12_000),
                        new(AgyContextCategoryKind.McpTools, true, 13_381),
                    ], baseNow),
                    new AgyTaskChecklistProgress(3, 1, 1, 0, 0, 5, 10));
                var zhNormal = CardTexts(normalTask, light: false);

                var warnTask = new AgyRunningTaskInfo("#A2", "Tool", TimeSpan.FromSeconds(25), "G4 Neon · XHigh",
                    new AgyContextWindowSnapshot(820_000, 1_000_000, [], baseNow, EstimatedTimeToFull: TimeSpan.FromMinutes(18)));
                var zhWarnDegraded = CardTexts(warnTask, light: true);

                var critTask = new AgyRunningTaskInfo("#A3", "Thinking", TimeSpan.FromSeconds(90), "Opus 5.5 · High",
                    new AgyContextWindowSnapshot(935_000, 1_000_000, [], baseNow, EstimatedTimeToFull: TimeSpan.FromMinutes(6)));
                var zhCrit = CardTexts(critTask, light: false);

                var overTask = new AgyRunningTaskInfo("#A4", "Generating", TimeSpan.FromSeconds(50), "G4 Neon · XHigh",
                    new AgyContextWindowSnapshot(1_042_000, 1_000_000, [], baseNow));
                var zhOver = CardTexts(overTask, light: false);

                var compactTask = new AgyRunningTaskInfo("#A5", "Generating", TimeSpan.FromSeconds(15), "G4 Neon · XHigh",
                    new AgyContextWindowSnapshot(160_000, 1_000_000, [], baseNow, LastCompactedSavedTokens: 640_000, LastCompactedAtMs: baseNow));
                var zhCompact = CardTexts(compactTask, light: true);

                var emptyTask = new AgyRunningTaskInfo("#A6", "Thinking", TimeSpan.FromSeconds(4), "G4 Neon · XHigh", Context: null);
                var zhEmpty = CardTexts(emptyTask, light: false);

                Loc.SetLanguage(UiLanguage.En, notify: false);
                var enNormal = CardTexts(normalTask, light: true);
                var barClipOk = TryFindRoundedClip(card, expectedRadius: 3.0, out var segClipDesc);
                var enEmpty = CardTexts(emptyTask, light: false);

                var cardsOk = zhNormal.Contains("上下文", StringComparison.Ordinal)
                    && zhNormal.Contains("对话消息", StringComparison.Ordinal)
                    && zhNormal.Contains("3/5", StringComparison.Ordinal)
                    && zhNormal.Contains("剩余", StringComparison.Ordinal)
                    && zhWarnDegraded.Contains("82%", StringComparison.Ordinal)
                    && zhWarnDegraded.Contains("18分", StringComparison.Ordinal)
                    && zhCrit.Contains("即将写满", StringComparison.Ordinal)
                    && zhOver.Contains("100%+", StringComparison.Ordinal)
                    && zhOver.Contains("超出窗口上限", StringComparison.Ordinal)
                    && zhCompact.Contains("已压缩上下文", StringComparison.Ordinal)
                    && zhEmpty.Contains("首次生成后开始统计", StringComparison.Ordinal)
                    && !zhEmpty.Contains("0%", StringComparison.Ordinal)
                    && enNormal.Contains("Context", StringComparison.Ordinal)
                    && enNormal.Contains("Chat Messages", StringComparison.Ordinal)
                    && enNormal.Contains("Free", StringComparison.Ordinal)
                    && enEmpty.Contains("No context usage recorded yet", StringComparison.Ordinal)
                    && barClipOk;

                results.Add((
                    "AgyContextPreviewCard STA 渲染：正常/降级80%+ETA/临界92%/溢出100%+/压缩释放/空会话与深浅双主题 En/Zh 全覆盖（含分段条圆角 Clip）",
                    cardsOk,
                    $"zhNormal={zhNormal}; zhOver={zhOver}; enNormal={enNormal}; barClip={barClipOk}({segClipDesc})"));

                // A queued provider callback and an in-flight fade must not restore a stopped session.
                var offlineDir = Directory.CreateTempSubdirectory("shima-agy-exit-");
                var overlay = new IslandWindow { ShowActivated = false };
                try
                {
                    using var offline = new AgyQuotaProvider(offlineDir.FullName, offlineDir.FullName,
                        clockMs: () => baseNow + 2_000, isHostProcessAlive: () => false);
                    var seed = AgyQuotaParser.CreateEmptySnapshot(baseNow) with { RunningTasks = [normalTask] };
                    offline.EvaluateTransitionForTest(seed, baseNow);
                    offline.EvaluateRunningDebounceForTest(true, baseNow);
                    overlay.BindAgyQuota(offline);
                    overlay.Show();
                    overlay.OpenAgyTasksPopoverForTest(animate: false);
                    var opened = overlay.OpenAgyContextPreviewWindowForTest(0);
                    overlay.CloseAgyTasksPopoverForTest(animate: true);
                    var crossed = false;
                    offline.MilestoneTriggered += ev => crossed |= ev.Kind == AgyMilestoneKind.ContextCritical92;
                    offline.EvaluateTransitionForTest(seed with
                    {
                        RunningTasks = [critTask with { TaskKey = normalTask.TaskKey }],
                    }, baseNow + 1_000);
                    _ = offline.FastProbeNowForTest();
                    overlay.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    overlay.OpenAgyTasksPopoverForTest(pinnedByClick: false);
                    var stopped = !offline.IsRunning && !overlay.IsAgyTasksPopoverOpen && !overlay.IsAgyTasksPopoverClosing
                        && !overlay.IsAgyTasksPopoverAnimating && !overlay.HasAgyContextPreviewWindow
                        && !overlay.IsAgyContextPreviewOpen && overlay.AgyTasksPopoverRows.Children.Count == 0
                        && !overlay.IsMilestoneBannerActive;

                    // Suppress the active warning and the queued compaction, retaining unrelated items in order.
                    offline.EvaluateTransitionForTest(seed, baseNow + 3_000);
                    offline.EvaluateRunningDebounceForTest(true, baseNow + 3_000);
                    overlay.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.ContextWarning80, "", "", 80, null));
                    overlay.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.ContextCompacted, "", "", 15, null));
                    overlay.TriggerBatteryDropMilestoneForTest(20);
                    var queued = overlay.IsMilestoneBannerActive && overlay.MilestoneBannerQueueCount == 2;
                    offline.Stop();
                    overlay.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    var batteryKept = queued && overlay.IsMilestoneBannerActive && overlay.MilestoneBannerQueueCount == 0
                        && overlay.MilestoneBannerText == Loc.Island.BatteryDropMilestone(20);
                    overlay.ExpireMilestoneBannerForTest();
                    results.Add(("AGY 退出时立即释放淡出中的预览、忽略滞后预警与悬停，保留电池横幅",
                        opened && crossed && stopped && batteryKept && !overlay.IsMilestoneBannerActive,
                        $"opened={opened}, crossed={crossed}, stopped={stopped}, batteryKept={batteryKept}"));
                }
                finally
                {
                    overlay.Close();
                    offlineDir.Delete(recursive: true);
                }

                // 2. IslandWindow task popover in-place refresh, 0-CPU close, and context milestone banners
                var win = new IslandWindow();
                try
                {
                    Loc.SetLanguage(UiLanguage.Zh, notify: false);
                    win.SetSurfaceThemeMode(SurfaceThemeMode.Dark);
                    var tasksV1 = new AgyRunningTaskInfo[] { normalTask, emptyTask };
                    win.SetAgyTasksPopoverOpenForTest(true, tasksV1);
                    var rebuildAfterOpen = win.AgyTaskRowRebuildCount;

                    // Update elapsed + progress + context on same TaskKeys -> MUST update in-place (0 rebuilds!)
                    var tasksV2 = new AgyRunningTaskInfo[]
                    {
                        normalTask with
                        {
                            Elapsed = TimeSpan.FromSeconds(55),
                            Checklist = new AgyTaskChecklistProgress(4, 1, 0, 0, 0, 5, 12),
                        },
                        emptyTask with { Elapsed = TimeSpan.FromSeconds(19) },
                    };
                    win.RefreshAgyTasksPopoverForTest(tasksV2);
                    var inPlaceOk = win.AgyTaskRowRebuildCount == rebuildAfterOpen
                        && win.AgyTasksPopoverRows.Children.Count == 2;

                    var previewCard = win.RenderAgyContextPreviewForTest(0);
                    var previewOpenOk = previewCard is not null && win.IsAgyContextPreviewOpen;

                    // Same TaskKey, same PoolKey ("gemini"), DIFFERENT ModelName -> must update row & preview text in-place (0 rebuilds!)
                    var modelBefore = win.GetAgyTaskRowModelTextForTest(0);
                    var tasksV3 = new AgyRunningTaskInfo[]
                    {
                        tasksV2[0] with { ModelName = "Gemini 3 Flash" },
                        tasksV2[1],
                    };
                    win.RefreshAgyTasksPopoverForTest(tasksV3);
                    var modelAfter = win.GetAgyTaskRowModelTextForTest(0);
                    var previewTextsAfterSwitch = new List<string>();
                    if (previewCard is not null)
                    {
                        previewCard.Measure(new Size(AgyContextPreviewCard.CardWidthDip, 600));
                        CollectVisibleTexts(previewCard, previewTextsAfterSwitch);
                    }
                    var samePoolSwitchOk = win.AgyTaskRowRebuildCount == rebuildAfterOpen
                        && modelBefore == "G4 Neon · XHigh"
                        && modelAfter == "G3 Flash"
                        && string.Join(" | ", previewTextsAfterSwitch).Contains("G3 Flash", StringComparison.Ordinal);

                    // Fullscreen yield & window hide lifecycle with real independent Topmost AgyContextPreviewWindow:
                    // entering fullscreen or hiding main window must hide both main window & preview window (without MouseLeave),
                    // and restoring must NOT leave an orphan or auto-reopen stale preview.
                    win.ShowActivated = false;
                    win.Show();
                    win.SetAgyTasksPopoverOpenForTest(true, tasksV3);
                    win.UpdateLayout();
                    var rowClipDesc = "no_rows";
                    var taskRowFillClipOk = win.AgyTasksPopoverRows.Children.Count > 0
                        && TryFindRoundedClip(win.AgyTasksPopoverRows.Children[0], expectedRadius: 6.0, out rowClipDesc);
                    var realPreviewShown = win.OpenAgyContextPreviewWindowForTest(0)
                        && win.IsAgyContextPreviewWindowVisible
                        && win.IsAgyContextPreviewOpen;
                    win.ApplyFullscreenYieldForTest(shouldYield: true);
                    var yieldedCleanOk = win.Visibility == Visibility.Hidden
                        && !win.IsAgyTasksPopoverOpen
                        && !win.IsAgyContextPreviewOpen
                        && !win.IsAgyContextPreviewWindowVisible;
                    win.ApplyFullscreenYieldForTest(shouldYield: false);
                    var restoredCleanOk = win.Visibility == Visibility.Visible
                        && !win.IsAgyTasksPopoverOpen
                        && !win.IsAgyContextPreviewOpen
                        && !win.IsAgyContextPreviewWindowVisible;

                    // Direct main-window Hide() (IsVisibleChanged path) must also hide independent preview window
                    win.SetAgyTasksPopoverOpenForTest(true, tasksV3);
                    var shownBeforeHide = win.OpenAgyContextPreviewWindowForTest(0) && win.IsAgyContextPreviewWindowVisible;
                    win.Hide();
                    var hiddenCleanOk = shownBeforeHide
                        && !win.IsAgyTasksPopoverOpen
                        && !win.IsAgyContextPreviewOpen
                        && !win.IsAgyContextPreviewWindowVisible;
                    win.Show();

                    // Re-open popover + real preview window, then close popover -> preview window must hide immediately
                    win.SetAgyTasksPopoverOpenForTest(true, tasksV3);
                    var reopenedPreviewOk = win.OpenAgyContextPreviewWindowForTest(0) && win.IsAgyContextPreviewWindowVisible;
                    win.SetAgyTasksPopoverOpenForTest(false);
                    var closedCleanOk = !win.IsAgyTasksPopoverOpen
                        && !win.IsAgyContextPreviewOpen
                        && !win.IsAgyContextPreviewWindowVisible
                        && !win.IsAgyTaskSheenAnimating;

                    // Context milestone banners on Clock view -> shown; on AGY view -> suppressed!
                    win.SetActivityForTest(new IslandActivity
                    {
                        Id = "clock:now",
                        ProviderId = "clock",
                        Priority = ActivityPriority.Low,
                        Glyph = "\uE823",
                        Title = "21:40",
                        Subtitle = "Mon",
                    }, agyRunningOverride: false);
                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.ContextWarning80, "", "", 80, "G4 Neon"));
                    var warnBannerShown = win.IsMilestoneBannerActive && win.MilestoneBannerText.Contains("80%", StringComparison.Ordinal);

                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.ContextCompacted, "", "", 18, "G4 Neon", SavedTokens: 420_000));
                    var compactQueued = win.MilestoneBannerQueueCount >= 1;

                    // Switch to expanded AGY quota card -> context milestone must be suppressed (do-not-disturb)
                    win.RenderAgyQuotaSnapshotForTest(AgyQuotaProvider.CreateDemoSnapshot(baseNow), baseNow);
                    var queueBeforeAgy = win.MilestoneBannerQueueCount;
                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.ContextCritical92, "", "", 92, "G4 Neon"));
                    var suppressedOnAgyOk = win.IsAgyQuotaCardVisible && win.MilestoneBannerQueueCount == queueBeforeAgy;
                    win.ToggleExpanded();
                    for (var frame = 0; frame < 240 && win.IsRenderHooked; frame++)
                        win.StepRenderFrameForTest(0.016);

                    results.Add((
                        "IslandWindow 任务浮层原地刷新、同池切换模型更新文本、任务填充圆角 Clip、全屏让位/隐藏/关闭清理独立预览窗与右侧里程碑横幅（AGY 页免打扰）",
                        inPlaceOk && previewOpenOk && samePoolSwitchOk && taskRowFillClipOk && realPreviewShown && yieldedCleanOk && restoredCleanOk && hiddenCleanOk && reopenedPreviewOk && closedCleanOk && warnBannerShown && compactQueued && suppressedOnAgyOk,
                        $"inPlace={inPlaceOk}(rebuilds={win.AgyTaskRowRebuildCount}/{rebuildAfterOpen}), samePool={samePoolSwitchOk}({modelBefore}->{modelAfter}), rowClip={taskRowFillClipOk}({rowClipDesc}), fs={realPreviewShown}/{yieldedCleanOk}/{restoredCleanOk}, hide={hiddenCleanOk}, reopenClose={reopenedPreviewOk}/{closedCleanOk}, warn={warnBannerShown}, q={compactQueued}, dnd={suppressedOnAgyOk}"));

                    // Popover open/close spring animation, mid-close reversal, opacity no-overshoot, idle unhook & ReducedMotion
                    var prevReducedMotion = MotionPreferences.ReducedMotionOverrideForTest;
                    try
                    {
                        MotionPreferences.ReducedMotionOverrideForTest = false;
                        win.SetActivityForTest(new IslandActivity
                        {
                            Id = "agy-quota:peek",
                            ProviderId = AgyQuotaProvider.ProviderKey,
                            Priority = ActivityPriority.High,
                            Glyph = "\uE9D9",
                            Title = "Gemini 4 Neon",
                            Subtitle = "G 7d 2% · 5d 1h",
                            AccentColor = Color.FromRgb(0x34, 0xC7, 0x59),
                            WantsMainSlot = true,
                        }, agyRunningOverride: true, agyRunningCountOverride: 1);
                        win.RefreshAgyTasksPopoverForTest(tasksV1);
                        for (var frame = 0; frame < 180 && win.IsRenderHooked; frame++)
                            win.StepRenderFrameForTest(0.016);

                        win.OpenAgyTasksPopoverForTest(pinnedByClick: false, animate: true, overrideTasks: tasksV1);
                        var startProgress = win.CurrentAgyTasksPopoverProgress;
                        var startScale = win.CurrentAgyTasksPopoverScale;
                        var startOpacity = win.CurrentAgyTasksPopoverOpacityForTest;
                        var startOpen = win.IsAgyTasksPopoverOpen;
                        var startAnim = win.IsAgyTasksPopoverAnimating;
                        var startHook = win.IsRenderHooked;
                        var startZeroOk = startOpen
                            && startAnim
                            && startProgress <= 0.01
                            && startScale < 0.90
                            && startOpacity <= 0.01
                            && startHook;

                        var maxScale = win.CurrentAgyTasksPopoverScale;
                        var maxOpacity = win.CurrentAgyTasksPopoverOpacityForTest;
                        for (var frame = 0; frame < 140; frame++)
                        {
                            win.StepRenderFrameForTest(0.016);
                            maxScale = Math.Max(maxScale, win.CurrentAgyTasksPopoverScale);
                            maxOpacity = Math.Max(maxOpacity, win.CurrentAgyTasksPopoverOpacityForTest);
                            if (!win.IsAgyTasksPopoverAnimating) break;
                        }
                        var settledOpenOk = !win.IsAgyTasksPopoverAnimating
                            && Math.Abs(win.CurrentAgyTasksPopoverScale - 1.0) < 0.02
                            && Math.Abs(win.CurrentAgyTasksPopoverOpacityForTest - 1.0) < 0.01
                            && maxScale > 1.001
                            && maxOpacity <= 1.0 + 1e-6;

                        // Mid-close re-open reversal: continuous interpolation without jumping back to 0
                        win.CloseAgyTasksPopoverForTest(animate: true);
                        var closingStateOk = !win.IsAgyTasksPopoverOpen
                            && win.IsAgyTasksPopoverClosing
                            && !win.IsAgyTasksPopoverHitTestVisibleForTest;
                        for (var frame = 0; frame < 4; frame++)
                            win.StepRenderFrameForTest(0.016);
                        var midProgress = win.CurrentAgyTasksPopoverProgress;
                        win.OpenAgyTasksPopoverForTest(pinnedByClick: true, animate: true);
                        var reverseSmoothOk = win.IsAgyTasksPopoverOpen
                            && midProgress > 0.10
                            && midProgress < 0.95
                            && Math.Abs(win.CurrentAgyTasksPopoverProgress - midProgress) < 0.05;
                        for (var frame = 0; frame < 140 && win.IsAgyTasksPopoverAnimating; frame++)
                            win.StepRenderFrameForTest(0.016);

                        // Close animation completes -> collapsed, hit-test disabled, and render loop unhooks when idle
                        win.CloseAgyTasksPopoverForTest(animate: true);
                        win.SetAgyRunningForTest(false);
                        for (var frame = 0; frame < 160 && win.IsRenderHooked; frame++)
                            win.StepRenderFrameForTest(0.016);
                        var closedSettledOk = !win.IsAgyTasksPopoverOpen
                            && !win.IsAgyTasksPopoverClosing
                            && !win.IsAgyTasksPopoverAnimating
                            && !win.IsRenderHooked;

                        // Preview window smooth HidePreview + mid-hide ShowForRow cancellation guard
                        win.OpenAgyTasksPopoverForTest(pinnedByClick: true, animate: false, overrideTasks: tasksV1);
                        var prevOpenOk = win.OpenAgyContextPreviewWindowForTest(0) && win.IsAgyContextPreviewWindowVisible;
                        win.HideAgyContextPreviewForTest(animate: true);
                        var resurrectedOk = win.OpenAgyContextPreviewWindowForTest(0) && win.IsAgyContextPreviewWindowVisible;
                        var pumpEnd = Environment.TickCount64 + 220;
                        while (Environment.TickCount64 < pumpEnd)
                        {
                            var waitFrame = new System.Windows.Threading.DispatcherFrame();
                            var dt = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                            dt.Tick += (_, _) => { dt.Stop(); waitFrame.Continue = false; };
                            dt.Start();
                            System.Windows.Threading.Dispatcher.PushFrame(waitFrame);
                        }
                        var survivedFadeOk = win.IsAgyContextPreviewWindowVisible;
                        win.SetAgyTasksPopoverOpenForTest(false);

                        // ReducedMotion snaps open & close without animation
                        MotionPreferences.ReducedMotionOverrideForTest = true;
                        win.OpenAgyTasksPopoverForTest(pinnedByClick: false, animate: true, overrideTasks: tasksV1);
                        var reducedOpenOk = !win.IsAgyTasksPopoverAnimating
                            && Math.Abs(win.CurrentAgyTasksPopoverProgress - 1.0) < 0.001
                            && Math.Abs(win.CurrentAgyTasksPopoverScale - 1.0) < 0.001;
                        win.CloseAgyTasksPopoverForTest(animate: true);
                        var reducedCloseOk = !win.IsAgyTasksPopoverClosing && !win.IsAgyTasksPopoverAnimating;

                        results.Add((
                            "IslandWindow 任务浮层弹出/收起物理弹簧动画（微过冲、透明度零过冲、途中反向、停稳摘循环与减少动画降级）",
                            startZeroOk && settledOpenOk && closingStateOk && reverseSmoothOk && closedSettledOk && prevOpenOk && resurrectedOk && survivedFadeOk && reducedOpenOk && reducedCloseOk,
                            $"start={startZeroOk}(p={startProgress:0.000}/s={startScale:0.000}/op={startOpacity:0.000}/open={startOpen}/anim={startAnim}/hook={startHook}), open={settledOpenOk}(maxScale={maxScale:0.000},maxOp={maxOpacity:0.000}), midClose={closingStateOk}/{reverseSmoothOk}(midP={midProgress:0.00}), idle={closedSettledOk}, prev={prevOpenOk}/{resurrectedOk}/{survivedFadeOk}, reduced={reducedOpenOk}/{reducedCloseOk}"));
                    }
                    finally
                    {
                        MotionPreferences.ReducedMotionOverrideForTest = prevReducedMotion;
                    }

                    // External context high-usage visibility:
                    // 1) AGY Pill view does NOT suppress context milestones; clicking banner opens & pins tasks popover;
                    // 2) While popover is open, context milestones are suppressed (DND);
                    // 3) Persistent right Split [tinted ring + %] micro-capsule widens cleanly for >=80% warning and >=92%/overflow critical, keeps count, and shrinks back below 80%.
                    var unitAlertNormal = IslandWindow.EvaluateRunningContextAlert([
                        new AgyRunningTaskInfo("#T_LOW", "Thinking", TimeSpan.FromSeconds(10), "gemini-2.5-flash",
                            new AgyContextWindowSnapshot(600_000, 1_000_000, [], baseNow)),
                    ]);
                    var unitAlertMulti = IslandWindow.EvaluateRunningContextAlert([
                        new AgyRunningTaskInfo("#T_WARN", "Tool", TimeSpan.FromSeconds(20), "gemini-2.5-pro",
                            new AgyContextWindowSnapshot(840_000, 1_000_000, [], baseNow)),
                        new AgyRunningTaskInfo("#T_CRIT", "Generating", TimeSpan.FromSeconds(5), "claude-opus-4-6",
                            new AgyContextWindowSnapshot(950_000, 1_000_000, [], baseNow)),
                    ]);
                    var unitAlertOverflow = IslandWindow.EvaluateRunningContextAlert([
                        new AgyRunningTaskInfo("#T_OVER", "Generating", TimeSpan.FromSeconds(5), "claude-opus-4-6",
                            new AgyContextWindowSnapshot(1_080_000, 1_000_000, [], baseNow)),
                    ]);
                    var unitEvalOk = unitAlertNormal.Tone == AgyContextTone.Unknown && unitAlertNormal.Text == ""
                        && unitAlertMulti.Tone == AgyContextTone.Critical && unitAlertMulti.Text == "95%" && unitAlertMulti.TaskKey == "#T_CRIT"
                        && unitAlertOverflow.Tone == AgyContextTone.Critical && unitAlertOverflow.Text == "100%+";

                    while (win.IsMilestoneBannerActive)
                        win.ExpireMilestoneBannerForTest();
                    for (var frame = 0; frame < 90 && win.IsRenderHooked; frame++)
                        win.StepRenderFrameForTest(0.016);

                    win.SetActivityForTest(new IslandActivity
                    {
                        Id = "agy-quota:peek",
                        ProviderId = AgyQuotaProvider.ProviderKey,
                        Priority = ActivityPriority.High,
                        Glyph = "\uE9D9",
                        Title = "High",
                        Subtitle = "G 7d 2% · 5d 1h",
                        AccentColor = Color.FromRgb(0x34, 0xC7, 0x59),
                        WantsMainSlot = true,
                    }, agyRunningOverride: true, agyRunningCountOverride: 2);

                    var warnTasks = new AgyRunningTaskInfo[]
                    {
                        new("#EXT_1", "Thinking", TimeSpan.FromSeconds(15), "gemini-2.5-flash",
                            new AgyContextWindowSnapshot(400_000, 1_000_000, [], baseNow)),
                        new("#EXT_2", "Tool", TimeSpan.FromSeconds(30), "claude-opus-4-6",
                            new AgyContextWindowSnapshot(840_000, 1_000_000, [], baseNow)),
                    };
                    var critTasks = new AgyRunningTaskInfo[]
                    {
                        warnTasks[0],
                        new("#EXT_2", "Generating", TimeSpan.FromSeconds(45), "claude-opus-4-6",
                            new AgyContextWindowSnapshot(950_000, 1_000_000, [], baseNow)),
                    };
                    var normalTasks = new AgyRunningTaskInfo[]
                    {
                        warnTasks[0],
                        new("#EXT_2", "Thinking", TimeSpan.FromSeconds(60), "claude-opus-4-6",
                            new AgyContextWindowSnapshot(220_000, 1_000_000, [], baseNow)),
                    };

                    win.RefreshAgyTasksPopoverForTest(warnTasks);
                    for (var frame = 0; frame < 180; frame++)
                    {
                        win.StepRenderFrameForTest(0.016);
                        if (!win.IsAgyTasksPopoverAnimating && Math.Abs(win.CurrentSplitWidth - win.AgyContextSplitAlertBubbleWidth) < 0.5)
                            break;
                    }
                    var warnPillOk = win.IsAgyContextSplitAlertActive
                        && win.AgyContextSplitAlertTone == AgyContextTone.Warning
                        && win.AgyContextSplitAlertText == "84%"
                        && win.AgySpinner.AlertTone == AgyContextTone.Warning
                        && win.AgySpinner.CountDisplayText == "2"
                        && win.CurrentSplitWidth > 55.0
                        && win.CurrentAgySplitContextPctOpacityForTest > 0.9
                        && win.CurrentAgySplitHitTargetWidthForTest > 55.0;

                    // Critical 95% escalation
                    win.RefreshAgyTasksPopoverForTest(critTasks);
                    for (var frame = 0; frame < 120; frame++)
                        win.StepRenderFrameForTest(0.016);
                    var critPillOk = win.AgyContextSplitAlertTone == AgyContextTone.Critical
                        && win.AgyContextSplitAlertText == "95%"
                        && win.AgySpinner.AlertTone == AgyContextTone.Critical;

                    // On AGY Pill view (popover closed), ContextCritical92 milestone MUST show (not suppressed!) and clicking it opens & pins tasks popover
                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.ContextCritical92, "", "", 95, "Opus 4.6"));
                    var pillNotSuppressedOk = win.IsMilestoneBannerActive && win.MilestoneBannerText.Contains("95%", StringComparison.Ordinal);
                    for (var frame = 0; frame < 90; frame++)
                        win.StepRenderFrameForTest(0.016);
                    var clickOpenedOk = win.ClickMilestoneBannerForTest() && win.IsAgyTasksPopoverOpen;

                    // While popover IS open, triggering another context milestone MUST be suppressed (DND)
                    var qWhilePop = win.MilestoneBannerQueueCount;
                    win.TriggerAgyMilestoneForTest(new AgyMilestoneEvent(AgyMilestoneKind.ContextWarning80, "", "", 80, "G4 Neon"));
                    var dndWhilePopoverOk = !win.IsMilestoneBannerActive && win.MilestoneBannerQueueCount == qWhilePop;
                    win.SetAgyTasksPopoverOpenForTest(false);

                    // Compaction back to 22% restores normal 32x32 white spinner ball cleanly
                    win.RefreshAgyTasksPopoverForTest(normalTasks);
                    for (var frame = 0; frame < 180; frame++)
                    {
                        win.StepRenderFrameForTest(0.016);
                        if (Math.Abs(win.CurrentSplitWidth - 32.0) < 0.3 && win.CurrentAgySplitContextPctOpacityForTest <= 0.001)
                            break;
                    }
                    var compactedRestoreOk = !win.IsAgyContextSplitAlertActive
                        && win.AgySpinner.AlertTone == AgyContextTone.Unknown
                        && Math.Abs(win.CurrentSplitWidth - 32.0) < 0.5
                        && win.CurrentAgySplitContextPctOpacityForTest <= 0.001;

                    results.Add((
                        "上下文外置可见：AGY 胶囊放行上下文横幅并支持点击直达、浮层免打扰、右侧警示色环与百分比微胶囊自动扩缩",
                        unitEvalOk && warnPillOk && critPillOk && pillNotSuppressedOk && clickOpenedOk && dndWhilePopoverOk && compactedRestoreOk,
                        $"unit={unitEvalOk}, warnPill={warnPillOk}(alert={win.IsAgyContextSplitAlertActive},txt={win.AgyContextSplitAlertText},bw={win.AgyContextSplitAlertBubbleWidth:0.#},w={win.CurrentSplitWidth:0.#},hit={win.CurrentAgySplitHitTargetWidthForTest:0.#},spin={win.IsAgySpinnerDisplayed}), crit={critPillOk}(tone={win.AgySpinner.AlertTone}), agyPillBanner={pillNotSuppressedOk}(mb={win.IsMilestoneBannerActive}:{win.MilestoneBannerText}), click={clickOpenedOk}, dndPop={dndWhilePopoverOk}, restore={compactedRestoreOk}"));

                    // Wave 2.5b: 5-min hidden idle dispose timer with generation guard
                    {
                        win.SetAgyTasksPopoverOpenForTest(true, tasksV3);
                        var defaultDelayOk = win.AgyContextPreviewIdleDisposeDelayForTest == TimeSpan.FromMinutes(5);
                        var opened1 = win.OpenAgyContextPreviewWindowForTest(0) && win.IsAgyContextPreviewWindowVisible;
                        win.HideAgyContextPreviewForTest(animate: false);
                        var keptAfterHide = win.HasAgyContextPreviewWindow
                            && !win.IsAgyContextPreviewWindowVisible
                            && win.IsAgyContextPreviewIdleDisposeArmedForTest;
                        var staleGen = win.AgyContextPreviewGenerationForTest;

                        // Re-open cancels pending idle dispose; stale generation callback must NOT dispose live window
                        var reopenedBeforeIdle = win.OpenAgyContextPreviewWindowForTest(0)
                            && win.IsAgyContextPreviewWindowVisible
                            && !win.IsAgyContextPreviewIdleDisposeArmedForTest
                            && win.AgyContextPreviewGenerationForTest != staleGen;
                        win.TriggerAgyContextPreviewIdleDisposeForTest(staleGen);
                        var survivedStaleGen = win.HasAgyContextPreviewWindow && win.IsAgyContextPreviewWindowVisible;

                        // Short test idle interval triggers real DispatcherTimer dispose cleanly, and re-open rebuilds fresh window
                        win.AgyContextPreviewIdleDisposeDelayForTest = TimeSpan.FromMilliseconds(35);
                        win.HideAgyContextPreviewForTest(animate: false);
                        var waitSw = System.Diagnostics.Stopwatch.StartNew();
                        while (win.HasAgyContextPreviewWindow && waitSw.ElapsedMilliseconds < 1500)
                        {
                            Thread.Sleep(15);
                            var pumpFrame = new System.Windows.Threading.DispatcherFrame();
                            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                                System.Windows.Threading.DispatcherPriority.Background,
                                new Action(() => pumpFrame.Continue = false));
                            System.Windows.Threading.Dispatcher.PushFrame(pumpFrame);
                        }
                        var disposedAfterIdle = !win.HasAgyContextPreviewWindow
                            && !win.IsAgyContextPreviewWindowVisible
                            && !win.IsAgyContextPreviewIdleDisposeArmedForTest;
                        win.AgyContextPreviewIdleDisposeDelayForTest = TimeSpan.FromMinutes(5);

                        var reopenedFresh = win.OpenAgyContextPreviewWindowForTest(0)
                            && win.HasAgyContextPreviewWindow
                            && win.IsAgyContextPreviewWindowVisible;
                        results.Add((
                            "Wave 2.5b：AgyContextPreviewWindow 隐藏后 5 分钟空闲自动销毁、代数护栏防竞态且重开正常重建",
                            defaultDelayOk && opened1 && keptAfterHide && reopenedBeforeIdle && survivedStaleGen && disposedAfterIdle && reopenedFresh,
                            $"default5m={defaultDelayOk}, kept={keptAfterHide}, reopened={reopenedBeforeIdle}, survivedStale={survivedStaleGen}, disposedIdle={disposedAfterIdle}, fresh={reopenedFresh}"));
                    }

                    // Re-open real preview window before Close() and verify Close() disposes it cleanly
                    win.SetAgyTasksPopoverOpenForTest(true, tasksV3);
                    var openBeforeClose = win.OpenAgyContextPreviewWindowForTest(0) && win.IsAgyContextPreviewWindowVisible;
                    win.Close();
                    var disposedOnCloseOk = openBeforeClose
                        && !win.IsAgyContextPreviewWindowVisible
                        && !win.HasAgyContextPreviewWindow;
                    results.Add((
                        "IslandWindow 关闭清理：关闭主窗同步释放独立 Topmost 上下文预览窗无残留",
                        disposedOnCloseOk,
                        $"openBeforeClose={openBeforeClose}, visibleAfter={win.IsAgyContextPreviewWindowVisible}, hasWin={win.HasAgyContextPreviewWindow}"));
                }
                finally
                {
                    if (win.HasAgyContextPreviewWindow || win.IsLoaded)
                    {
                        try { win.Close(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                results.Add(("AgyContextProgress STA UI 回归无异常", false, ex.ToString()));
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(20_000))
            results.Add(("AgyContextProgress STA 线程在 20s 内完成", false, "STA 线程超时"));

        foreach (var (name, ok, detail) in results)
            check(name, ok, detail);
    }

    private static void CollectVisibleTexts(DependencyObject root, List<string> sink)
    {
        if (root is UIElement ue && ue.Visibility != Visibility.Visible)
            return;

        if (root is TextBlock tb)
        {
            if (tb.Inlines.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (var inline in tb.Inlines)
                {
                    if (inline is System.Windows.Documents.Run run)
                        sb.Append(run.Text);
                }
                if (sb.Length > 0) sink.Add(sb.ToString());
            }
            else if (!string.IsNullOrWhiteSpace(tb.Text))
            {
                sink.Add(tb.Text);
            }
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            CollectVisibleTexts(VisualTreeHelper.GetChild(root, i), sink);
    }

    private static bool TryFindRoundedClip(DependencyObject root, double expectedRadius, out string detail)
    {
        if (root is UIElement ue
            && ue.Clip is RectangleGeometry rg
            && rg.IsFrozen
            && Math.Abs(rg.RadiusX - expectedRadius) < 0.01
            && Math.Abs(rg.RadiusY - expectedRadius) < 0.01
            && rg.Rect.Width > 0.0
            && rg.Rect.Height > 0.0)
        {
            detail = $"w={rg.Rect.Width:0.#},h={rg.Rect.Height:0.#},r={rg.RadiusX:0.#}";
            return true;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (TryFindRoundedClip(VisualTreeHelper.GetChild(root, i), expectedRadius, out detail))
                return true;
        }

        detail = $"not_found_r={expectedRadius:0.#}";
        return false;
    }

    // ===== Protobuf test builders =====

    private static byte[] BuildGenerationWithContextProtobuf(
        string modelName21,
        long inputTokens,
        long cacheReadTokens,
        long outputTokens,
        long? usedTokens,
        long maxContextTokens,
        IReadOnlyList<(string Name, bool IsInstructions, long Tokens)>? categories,
        bool field9BeforeField4 = false)
    {
        var usage = new List<byte>();
        if (inputTokens > 0)
            WriteVarintField(usage, 2, (ulong)inputTokens);
        if (outputTokens > 0)
            WriteVarintField(usage, 3, (ulong)outputTokens);
        if (cacheReadTokens > 0)
            WriteVarintField(usage, 5, (ulong)cacheReadTokens);

        var f10 = new List<byte>();
        if (usedTokens is { } u)
            WriteVarintField(f10, 1, (ulong)u);
        WriteVarintField(f10, 4, (ulong)maxContextTokens);
        if (categories is { Count: > 0 })
        {
            var f3 = new List<byte>();
            foreach (var (name, isInstr, toks) in categories)
            {
                var entry = new List<byte>();
                WriteStringField(entry, 1, name);
                if (isInstr) WriteVarintField(entry, 3, 1);
                WriteVarintField(entry, 4, (ulong)toks);
                WriteBytesField(f3, 1, entry);
            }
            WriteBytesField(f10, 3, f3);
        }

        var f9 = new List<byte>();
        WriteBytesField(f9, 10, f10);

        var chat = new List<byte>();
        if (field9BeforeField4)
        {
            WriteBytesField(chat, 9, f9);
            if (usage.Count > 0)
                WriteBytesField(chat, 4, usage);
        }
        else
        {
            if (usage.Count > 0)
                WriteBytesField(chat, 4, usage);
            WriteBytesField(chat, 9, f9);
        }
        WriteStringField(chat, 21, modelName21);

        var root = new List<byte>();
        WriteBytesField(root, 1, chat);
        WriteStringField(root, 4, "exec-ctx");
        return [.. root];
    }

    private static byte[] BuildGenerationModelOnlyProtobuf(string modelName21, long inputTokens, long outputTokens)
    {
        var usage = new List<byte>();
        WriteVarintField(usage, 2, (ulong)inputTokens);
        WriteVarintField(usage, 3, (ulong)outputTokens);

        var chat = new List<byte>();
        WriteBytesField(chat, 4, usage);
        WriteStringField(chat, 21, modelName21);

        var root = new List<byte>();
        WriteBytesField(root, 1, chat);
        WriteStringField(root, 4, "exec-model-only");
        return [.. root];
    }

    private static byte[] BuildTimestampMetadataProtobuf(long seconds)
    {
        var ts = new List<byte>();
        WriteVarintField(ts, 1, (ulong)seconds);

        var meta = new List<byte>();
        WriteBytesField(meta, 1, ts);
        return [.. meta];
    }

    private static byte[] BuildGenerationWithCorruptField9(string modelName21, long inputTokens)
    {
        var usage = new List<byte>();
        WriteVarintField(usage, 2, (ulong)inputTokens);

        var chat = new List<byte>();
        WriteBytesField(chat, 4, usage);
        // field 9 length-delimited containing invalid truncated protobuf bytes
        WriteBytesField(chat, 9, [0x52, 0x7F, 0x01]);
        WriteStringField(chat, 21, modelName21);

        var root = new List<byte>();
        WriteBytesField(root, 1, chat);
        return [.. root];
    }

    private static byte[] BuildToolMetadataProtobuf(long seconds, string toolName)
    {
        var ts = new List<byte>();
        WriteVarintField(ts, 1, (ulong)seconds);

        var toolInfo = new List<byte>();
        WriteStringField(toolInfo, 2, toolName);

        var meta = new List<byte>();
        WriteBytesField(meta, 1, ts);
        WriteBytesField(meta, 4, toolInfo);
        return [.. meta];
    }

    private static byte[] BuildUpdateStepsPayloadProtobuf(string stepsJson)
    {
        var kv = new List<byte>();
        WriteStringField(kv, 1, "steps");
        WriteStringField(kv, 2, stepsJson);

        var args = new List<byte>();
        WriteBytesField(args, 1, kv);

        var payload = new List<byte>();
        WriteBytesField(payload, 140, args);
        return [.. payload];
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

    // ===== Full-schema WAL SQLite helper (with step_type, error_details, step_payload) =====

    private sealed class FullSchemaWalDb : IDisposable
    {
        private nint _db;

        public FullSchemaWalDb(nint db) => _db = db;

        public void AppendFullStep(int idx, int stepType, int status, byte[] metadata, byte[]? errorDetails, byte[]? stepPayload)
        {
            if (_db == 0) return;
            InsertFullStepRow(_db, idx, stepType, status, metadata, errorDetails, stepPayload);
        }

        public void AppendGenRow(int idx, byte[] blob)
        {
            if (_db == 0) return;
            InsertGenRow(_db, idx, blob);
        }

        public void ExecSql(string sql)
        {
            if (_db == 0) return;
            ExecOrThrow(_db, sql);
        }

        public void Dispose()
        {
            if (_db != 0)
            {
                _ = Native.CloseV2(_db);
                _db = 0;
            }
        }
    }

    private static FullSchemaWalDb OpenFullSchemaWalDb(
        string dbPath,
        IReadOnlyList<(int Idx, byte[] Data)> genRows,
        IReadOnlyList<(int Idx, int StepType, int Status, byte[] Metadata, byte[]? ErrorDetails, byte[]? StepPayload)> stepRows)
    {
        var pathUtf8 = Encoding.UTF8.GetBytes(dbPath + "\0");
        if (Native.OpenV2(pathUtf8, out var db, 0x00000002 | 0x00000004, 0) != 0 || db == 0)
            throw new InvalidOperationException($"Failed to open WAL test DB: {dbPath}");

        try
        {
            const string sql =
                "PRAGMA journal_mode=WAL;"
                + "PRAGMA wal_autocheckpoint=0;"
                + "CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB);"
                + "CREATE TABLE steps (idx INTEGER PRIMARY KEY, step_type INTEGER, status INTEGER, metadata BLOB, error_details BLOB, step_payload BLOB);";
            ExecOrThrow(db, sql);

            foreach (var (idx, blob) in genRows)
                InsertGenRow(db, idx, blob);

            foreach (var s in stepRows)
                InsertFullStepRow(db, s.Idx, s.StepType, s.Status, s.Metadata, s.ErrorDetails, s.StepPayload);

            var handle = new FullSchemaWalDb(db);
            db = 0;
            return handle;
        }
        finally
        {
            if (db != 0) _ = Native.CloseV2(db);
        }
    }

    private static void ExecOrThrow(nint db, string sql)
    {
        var rc = Native.Exec(db, Encoding.UTF8.GetBytes(sql + "\0"), 0, 0, out var err);
        if (err != 0) Native.Free(err);
        if (rc != 0) throw new InvalidOperationException($"SQLite exec failed rc={rc}");
    }

    private static void InsertGenRow(nint db, int idx, byte[] blob)
    {
        nint stmt = 0;
        try
        {
            if (Native.PrepareV2(db, Encoding.UTF8.GetBytes("INSERT INTO gen_metadata (idx, data) VALUES (?, ?);\0"), -1, out stmt, out _) != 0)
                throw new InvalidOperationException("Prepare gen_metadata failed");
            Native.BindInt(stmt, 1, idx);
            Native.BindBlob(stmt, 2, blob, blob.Length, new nint(-1));
            if (Native.Step(stmt) != 101) throw new InvalidOperationException("Insert gen_metadata failed");
        }
        finally
        {
            if (stmt != 0) _ = Native.Finalize(stmt);
        }
    }

    private static void InsertFullStepRow(nint db, int idx, int stepType, int status, byte[] metadata, byte[]? errorDetails, byte[]? stepPayload)
    {
        nint stmt = 0;
        try
        {
            const string sql = "INSERT INTO steps (idx, step_type, status, metadata, error_details, step_payload) VALUES (?, ?, ?, ?, ?, ?);\0";
            if (Native.PrepareV2(db, Encoding.UTF8.GetBytes(sql), -1, out stmt, out _) != 0)
                throw new InvalidOperationException("Prepare steps failed");
            Native.BindInt(stmt, 1, idx);
            Native.BindInt(stmt, 2, stepType);
            Native.BindInt(stmt, 3, status);
            Native.BindBlob(stmt, 4, metadata, metadata.Length, new nint(-1));
            if (errorDetails is null) Native.BindNull(stmt, 5);
            else Native.BindBlob(stmt, 5, errorDetails, errorDetails.Length, new nint(-1));
            if (stepPayload is null) Native.BindNull(stmt, 6);
            else Native.BindBlob(stmt, 6, stepPayload, stepPayload.Length, new nint(-1));
            if (Native.Step(stmt) != 101) throw new InvalidOperationException("Insert step failed");
        }
        finally
        {
            if (stmt != 0) _ = Native.Finalize(stmt);
        }
    }

    private static class Native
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

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_null", CallingConvention = CallingConvention.Winapi)]
        internal static extern int BindNull(nint stmt, int index);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_bind_blob", CallingConvention = CallingConvention.Winapi)]
        internal static extern int BindBlob(nint stmt, int index, byte[] data, int nByte, nint destructor);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Winapi)]
        internal static extern int Step(nint stmt);

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Winapi)]
        internal static extern int Finalize(nint stmt);
    }
}
