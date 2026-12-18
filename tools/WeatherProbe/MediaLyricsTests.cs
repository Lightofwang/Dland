using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace WeatherProbe;

public static class MediaLyricsTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 墙内加载与歌词精准度专项回归自检 ===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ---- 1. LRC [offset:+/-ms]、译文继承偏移、4-6 位小数秒、制作人员行过滤 ----
        var lrcPositiveOffset = """
            [offset:1200]
            [00:01.000]前奏贴零保护
            [00:05.000]合声：周杰伦
            [00:06.000]合声编写：某某
            [00:07.000]录音工程：杨瑞代
            [00:08.000]混音工程：林迈可
            [00:09.000]OP : JVR Music
            [00:10.000]When the night falls
            [00:12.3456]四位小数歌词
            """;
        var tlyricNoOffsetTag = """
            [00:10.000]当夜幕降临
            """;
        var parsedPos = Lyrics.Parse(lrcPositiveOffset, tlyricNoOffsetTag);
        Check("LRC 正数 offset 提前时间轴、译文继承偏移不丢翻译、过滤合声/录音工程且支持4位小数",
            parsedPos.Length == 3
            && parsedPos[0] is { Text: "前奏贴零保护" } && parsedPos[0].Time == TimeSpan.Zero
            && parsedPos[1] is { Text: "When the night falls", Translation: "当夜幕降临" }
            && Math.Abs((parsedPos[1].Time - TimeSpan.FromMilliseconds(8800)).TotalMilliseconds) < 1
            && parsedPos[2] is { Text: "四位小数歌词" }
            && Math.Abs((parsedPos[2].Time - TimeSpan.FromSeconds(12.3456 - 1.2)).TotalMilliseconds) < 1,
            $"count={parsedPos.Length}, items=[{string.Join(" | ", parsedPos.Select(x => $"{x.Time.TotalSeconds:F3}:{x.Text}/{x.Translation}"))}]");

        var parsedNeg = Lyrics.Parse("[offset:-450]\n[00:10.000]延后歌词\n");
        Check("LRC 负数 offset 延后时间轴",
            parsedNeg.Length == 1
            && Math.Abs((parsedNeg[0].Time - TimeSpan.FromMilliseconds(10450)).TotalMilliseconds) < 1,
            $"time={parsedNeg.FirstOrDefault().Time}");

        foreach (int gap in new[] { 400, 500, 501 })
        {
            var original = $"[00:10.000]First\n[00:10.{gap}]Second\n[00:11.000]";
            var translated = $"[00:10.000]-\n[00:10.{gap}]第二句";
            var lines = Lyrics.Parse(original, translated);
            var near = Lyrics.Parse("[00:10.000]First", $"[00:10.{gap}]译文");
            Check($"相隔 {gap}ms 的无译文占位不借用下一句，三种显示模式与间奏正常",
                lines is [{ Translation: null }, { Translation: "第二句" }, { Text: "", Translation: null }]
                && Lyrics.Present(lines[0], LyricTranslationMode.OriginalOnly) == ("First", null)
                && Lyrics.Present(lines[0], LyricTranslationMode.TranslationOnly) == ("First", null)
                && Lyrics.Present(lines[0], LyricTranslationMode.Both) == ("First", null)
                && Lyrics.Present(lines[1], LyricTranslationMode.TranslationOnly) == ("第二句", null)
                && Lyrics.Present(lines[1], LyricTranslationMode.Both) == ("Second", "第二句")
                && Lyrics.Present(lines[2], LyricTranslationMode.Both) == (null, null)
                && near.Length == 1 && near[0].Translation == (gap <= 500 ? "译文" : null),
                $"首句译文={lines.FirstOrDefault().Translation}, 近似匹配={near.FirstOrDefault().Translation}");
        }

        // ---- 2. NCM-0 毒化拦截与 NFD 假名合成归一 ----
        Check("ExtractNcmId 拦截 NCM-0 / NCM-000 并正常提取有效 ID",
            LyricsService.ExtractNcmId("NCM-0") is null
            && LyricsService.ExtractNcmId("Pop NCM-000") is null
            && LyricsService.ExtractNcmId("Rock NCM-186016") == "186016"
            && LyricsService.KeyOf("Exoplanetary Mirage", "Artist", "NCM-0") == "q:Exoplanetary Mirage\0Artist",
            $"ncm0={LyricsService.ExtractNcmId("NCM-0")}, key={LyricsService.KeyOf("Exoplanetary Mirage", "Artist", "NCM-0")}");

        var nfdKana = "好きなのて\u3099。";
        var nfcKana = "好きなので。";
        Check("Normalize 对 NFD 浊音假名做 FormKC 合成，不再丢失浊点",
            LyricsService.Normalize(nfdKana) == LyricsService.Normalize(nfcKana),
            $"nfd={LyricsService.Normalize(nfdKana)}, nfc={LyricsService.Normalize(nfcKana)}");

        // ---- 3. SelectBestCandidate 版本修饰词 / 艺人门禁 / 时长接近度评分 ----
        var slowedCandidates = new LyricsService.SearchCandidate[]
        {
            new("2061508316", "TIRED OF PROBLEMS", ["NUEKI", "TOLCHONOV"], "TIRED OF PROBLEMS", 109_268),
            new("2061508318", "TIRED OF PROBLEMS (SLOWED)", ["NUEKI", "TOLCHONOV"], "TIRED OF PROBLEMS", 129_942),
        };
        var pickedSlowed = LyricsService.SelectBestCandidate(
            slowedCandidates, "TIRED OF PROBLEMS (SLOWED)", "NUEKI / TOLCHONOV", "TIRED OF PROBLEMS", TimeSpan.FromMilliseconds(129_942));
        var pickedNormal = LyricsService.SelectBestCandidate(
            slowedCandidates.Reverse().ToArray(), "TIRED OF PROBLEMS", "NUEKI / TOLCHONOV", "TIRED OF PROBLEMS", TimeSpan.FromMilliseconds(109_268));
        Check("SelectBestCandidate 严格区分原速版与 (SLOWED) 降速版",
            pickedSlowed == "2061508318" && pickedNormal == "2061508316",
            $"slowed={pickedSlowed}, normal={pickedNormal}");

        var apologizeCandidates = new LyricsService.SearchCandidate[]
        {
            new("21803604", "Apologize", ["Timbaland", "OneRepublic"], "Compilation Hits", 192_500),
            new("5043882", "Apologize", ["Timbaland", "OneRepublic"], "Shock Value", 184_399),
        };
        var pickedApologize = LyricsService.SelectBestCandidate(
            apologizeCandidates, "Apologize", "Timbaland / OneRepublic", "Shock Value", TimeSpan.FromMilliseconds(184_399));
        Check("SelectBestCandidate 同名同艺人多版本优先命中精确时长与专辑",
            pickedApologize == "5043882",
            $"picked={pickedApologize}");

        var shishamoCandidates = new LyricsService.SearchCandidate[]
        {
            new("33735066", "好きなので。", ["翻唱投稿者"], "Cover", 117_472),
            new("38019747", "好きなので。", ["SHISHAMO"], "SHISHAMO 3", 269_013),
        };
        var pickedShishamo = LyricsService.SelectBestCandidate(
            shishamoCandidates, nfdKana, "SHISHAMO", "SHISHAMO 3", TimeSpan.FromMilliseconds(269_013));
        var rejectedWrongArtist = LyricsService.SelectBestCandidate(
            [new("999", "晴天", ["完全无关翻唱者"], "某翻唱辑", 269_000)],
            "晴天", "周杰伦", "叶惠美", TimeSpan.FromSeconds(269));
        Check("SelectBestCandidate 拒绝零交集艺人翻唱并兼容 NFD 标题匹配原唱",
            pickedShishamo == "38019747" && rejectedWrongArtist is null,
            $"shishamo={pickedShishamo}, wrongArtist={rejectedWrongArtist ?? "null"}");

        // LP-02: 硬修饰词冲突（Instrumental/Slowed/Live/Remix）与有艺人时的超长时长差硬拒绝
        var rejectInstVocal = LyricsService.SelectBestCandidate(
            [new("1001", "Faded", ["Alan Walker"], "Different World", 212_000)],
            "Faded (Instrumental)", "Alan Walker", null, TimeSpan.FromSeconds(212));
        var rejectSlowedStudio = LyricsService.SelectBestCandidate(
            [new("1002", "Song", ["Singer"], "Album", 212_000)],
            "Song (Slowed)", "Singer", null, TimeSpan.FromSeconds(232));
        var rejectExtendedDur = LyricsService.SelectBestCandidate(
            [new("1003", "Song", ["Singer"], "Album", 360_000)],
            "Song", "Singer", null, TimeSpan.FromSeconds(212));
        var rejectLiveStudio = LyricsService.SelectBestCandidate(
            [new("1004", "Song (Live)", ["Singer"], "Live Album", 215_000)],
            "Song", "Singer", null, TimeSpan.FromSeconds(212));
        Check("SelectBestCandidate 硬拒绝纯音乐/降速/现场版本冲突及有艺人时的超 15s 时长错配（LP-02）",
            rejectInstVocal is null && rejectSlowedStudio is null && rejectExtendedDur is null && rejectLiveStudio is null,
            $"inst={rejectInstVocal ?? "null"}, slowed={rejectSlowedStudio ?? "null"}, ext={rejectExtendedDur ?? "null"}, live={rejectLiveStudio ?? "null"}");

        // ---- 4. LyricsService 瞬态风控码 (-460) 不污染负缓存 & 歌词封面共享搜索 ID ----
        var (throttleOk, throttleDetail) = RunThrottleAndDedupTestsAsync().GetAwaiter().GetResult();
        Check("LyricsService 遇到 code=-460 不固化空缓存，且歌词与封面共享单次搜索请求",
            throttleOk, throttleDetail);
        foreach (var order in new[] { "正序", "倒序", "并发" })
        {
            var (ok, detail) = RunVersionedCacheTestAsync(order).GetAwaiter().GetResult();
            Check($"同名同艺人不同版本的歌词、封面和搜索请求分别缓存（{order}）", ok, detail);
        }

        // ---- 5. MediaSessionProvider.AdvanceTimelinePosition 暂停恢复零跳秒与新鲜时间轴补偿 ----
        TestTimelineStateMachine(Check);

        // ---- 6. FastHttp IPv4 优先排序 & ActivityScheduler 并发启动 ----
        var mixedIps = new[]
        {
            IPAddress.Parse("240e:1c:200::1"),
            IPAddress.Parse("2001:4860:4860::8888"),
            IPAddress.Parse("59.111.160.195"),
            IPAddress.Parse("115.236.118.33"),
        };
        var orderedIps = FastHttp.OrderAddressesIpv4First(mixedIps);
        Check("FastHttp.OrderAddressesIpv4First 将 IPv4 排在 IPv6 之前且保持同族相对顺序",
            orderedIps.Count == 4
            && orderedIps[0].Equals(IPAddress.Parse("59.111.160.195"))
            && orderedIps[1].Equals(IPAddress.Parse("115.236.118.33"))
            && orderedIps[2].Equals(IPAddress.Parse("240e:1c:200::1"))
            && orderedIps[3].Equals(IPAddress.Parse("2001:4860:4860::8888")),
            string.Join(", ", orderedIps));

        var (schedOk, schedDetail) = RunSchedulerConcurrencyTestAsync().GetAwaiter().GetResult();
        Check("ActivityScheduler.StartAllAsync 并行启动 Provider，慢组件与异常组件不阻塞兄弟组件",
            schedOk, schedDetail);

        // ---- 7. MediaSessionProvider 发布定时器重入保护与直调合并补跑 ----
        var (gateOk, gateDetail) = RunPublishGateTestsAsync().GetAwaiter().GetResult();
        Check("MediaSessionProvider 发布闸门跳过并发重入、释放后可再次进入，且直调更新合并补跑不丢失",
            gateOk, gateDetail);

        // ---- 8. F03: MediaSessionProvider 后台写队列代际屏障与清空隔离 ----
        var (genOk, genDetail) = RunRecentWriteGenerationBarrierTestAsync().GetAwaiter().GetResult();
        Check("清空拦截旧写入，停止立即返回，重开按序写入且退出排空",
            genOk, genDetail);

        // ---- 8b. Wave 2.3b: _cachedArtworkBytes 所有权释放与清空后绝不回填当前曲 ----
        var (artOwnOk, artOwnDetail) = RunArtworkBytesOwnershipAndClearNoBackfillTestAsync().GetAwaiter().GetResult();
        Check("封面字节按所有权即时释放（播完即清/暂停暂存续播补记/浏览器不留）且清空历史绝不回填",
            artOwnOk, artOwnDetail);

        // ---- 9. 歌词对时：+110ms 动画前瞻 + 网易云固定领先量 + 设备自动延迟 + 精准边界唤醒 + v1->v2 配置迁移 ----
        var leadNcm = MediaSessionProvider.SourcePipelineLeadMs("cloudmusic.exe");
        var leadOther = MediaSessionProvider.SourcePipelineLeadMs("Spotify.exe");
        var leadNull = MediaSessionProvider.SourcePipelineLeadMs(null);
        Check("歌词对时：独立动画前瞻 110ms，且仅网易云扣除实测 275ms 固定领先量",
            MediaSessionProvider.LyricAnimationLeadMs == 110
            && MediaSessionProvider.MinLyricWakeDelayMs == 15
            && leadNcm == 275 && leadOther == 0 && leadNull == 0,
            $"anim={MediaSessionProvider.LyricAnimationLeadMs}, minWake={MediaSessionProvider.MinLyricWakeDelayMs}, ncm={leadNcm}, other={leadOther}, null={leadNull}");

        var q0 = MediaSessionProvider.ComputeLyricQueryPosition(TimeSpan.FromSeconds(10), "cloudmusic.exe", 0);
        var qAirPods = MediaSessionProvider.ComputeLyricQueryPosition(TimeSpan.FromSeconds(10), "cloudmusic.exe", 50, outputLatencyMs: 184);
        var qOtherNeg = MediaSessionProvider.ComputeLyricQueryPosition(TimeSpan.FromSeconds(10), "Spotify.exe", -100, outputLatencyMs: 0);
        var qOtherBt = MediaSessionProvider.ComputeLyricQueryPosition(TimeSpan.FromSeconds(10), "Spotify.exe", 0, outputLatencyMs: 184);
        var qStart = MediaSessionProvider.ComputeLyricQueryPosition(TimeSpan.FromMilliseconds(100), "cloudmusic.exe", 0, outputLatencyMs: 0);
        var startLines = new[] { new LyricLine(TimeSpan.Zero, "第一句") };
        Check("歌词对时：查询位置 = 播放位置 + 110ms 动画前瞻 − 固定领先 − 设备自动延迟 − 用户偏移，开头负值按前奏处理",
            q0 == TimeSpan.FromMilliseconds(9835)
            && qAirPods == TimeSpan.FromMilliseconds(9601)
            && qOtherNeg == TimeSpan.FromMilliseconds(10210)
            && qOtherBt == TimeSpan.FromMilliseconds(9926)
            && qStart == TimeSpan.FromMilliseconds(-65)
            && Lyrics.LineAt(startLines, qStart) is null,
            $"q0={q0.TotalMilliseconds}, qAirPods={qAirPods.TotalMilliseconds}, qOtherNeg={qOtherNeg.TotalMilliseconds}, qOtherBt={qOtherBt.TotalMilliseconds}, qStart={qStart.TotalMilliseconds}");

        // 精准行边界唤醒 ComputeNextTickDelayMs
        var wakeLines = new[]
        {
            new LyricLine(TimeSpan.FromSeconds(5), "Line 1"),
            new LyricLine(TimeSpan.FromSeconds(10), "Line 2"),
        };
        var dPaused = MediaSessionProvider.ComputeNextTickDelayMs(false, true, wakeLines, TimeSpan.FromMilliseconds(9950), null);
        var dNoLyrics = MediaSessionProvider.ComputeNextTickDelayMs(true, false, wakeLines, TimeSpan.FromMilliseconds(9950), null);
        var dNoLines = MediaSessionProvider.ComputeNextTickDelayMs(true, true, null, null, null);
        var dHoldFar = MediaSessionProvider.ComputeNextTickDelayMs(true, true, wakeLines, TimeSpan.FromMilliseconds(9970), 1200.0);
        var dHoldNear = MediaSessionProvider.ComputeNextTickDelayMs(true, true, wakeLines, null, 42.3);
        var dHoldTiny = MediaSessionProvider.ComputeNextTickDelayMs(true, true, wakeLines, null, 5.0);
        var dHoldCap = MediaSessionProvider.ComputeNextTickDelayMs(true, true, wakeLines, null, 109.5);
        var dLineFar = MediaSessionProvider.ComputeNextTickDelayMs(true, true, wakeLines, TimeSpan.FromMilliseconds(9750), null);
        var dLineNear = MediaSessionProvider.ComputeNextTickDelayMs(true, true, wakeLines, TimeSpan.FromMilliseconds(9954.8), 0.0);
        var dLineTiny = MediaSessionProvider.ComputeNextTickDelayMs(true, true, wakeLines, TimeSpan.FromMilliseconds(9997), null);
        var dLineCap = MediaSessionProvider.ComputeNextTickDelayMs(true, true, wakeLines, TimeSpan.FromMilliseconds(9890.5), null);
        var dAfterLast = MediaSessionProvider.ComputeNextTickDelayMs(true, true, wakeLines, TimeSpan.FromMilliseconds(10500), null);
        Check("精准行边界唤醒：暂停=-1、无歌词=500、驻留/下一句<110ms 按 ceil+2 缩短并钳位到 [15,110]、>=110ms 与尾行回 110",
            dPaused == -1
            && dNoLyrics == 500
            && dNoLines == 110
            && dHoldFar == 110
            && dHoldNear == 45
            && dHoldTiny == 15
            && dHoldCap == 110
            && dLineFar == 110
            && dLineNear == 48
            && dLineTiny == 15
            && dLineCap == 110
            && dAfterLast == 110,
            $"paused={dPaused}, noLyr={dNoLyrics}, noLines={dNoLines}, hold={dHoldFar}/{dHoldNear}/{dHoldTiny}/{dHoldCap}, line={dLineFar}/{dLineNear}/{dLineTiny}/{dLineCap}/{dAfterLast}");

        // SetLyricTiming & OutputLatencyMs 单次合并发布验证（临时隔离目录，绝不碰用户数据）
        var timingDir = Path.Combine(Path.GetTempPath(), "shima-lyric-timing-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(timingDir);
            var timingProvider = new MediaSessionProvider(new RecentMediaStore(timingDir));
            try
            {
                var timingPublishes = 0;
                timingProvider.ActivityChanged += _ => Interlocked.Increment(ref timingPublishes);
                timingProvider.SetLyricTiming(0, 0);
                var p0 = timingPublishes;
                timingProvider.SetLyricTiming(30, 184);
                var p1 = timingPublishes;
                timingProvider.SetLyricTiming(30, 184);
                var p2 = timingPublishes;
                timingProvider.OutputLatencyMs = 200;
                var p3 = timingPublishes;
                timingProvider.OutputLatencyMs = 200;
                var p4 = timingPublishes;
                Check("SetLyricTiming 与 OutputLatencyMs 仅在值变化时触发一次重发",
                    p0 == 0 && p1 == 1 && p2 == 1 && p3 == 2 && p4 == 2
                    && timingProvider.LyricOffsetMs == 30 && timingProvider.OutputLatencyMs == 200,
                    $"publishes={p0}/{p1}/{p2}/{p3}/{p4}, offset={timingProvider.LyricOffsetMs}, outLat={timingProvider.OutputLatencyMs}");
            }
            finally
            {
                timingProvider.Stop();
            }
        }
        finally
        {
            try { if (Directory.Exists(timingDir)) Directory.Delete(timingDir, recursive: true); } catch { }
        }

        var offsetCfg = new AppConfig { LyricOffsetMs = 50, LyricOffsetHeadphoneMs = 300 };
        var defaultCfg = new AppConfig();
        var clampCfg = new AppConfig { LyricOffsetHeadphoneMs = -5000 };
        clampCfg.Normalize();
        var resetCfg = new AppConfig { LyricOffsetMs = 120, LyricOffsetHeadphoneMs = 640, LyricAutoLatencyEnabled = false };
        resetCfg.ResetSection(SettingsSection.Music);
        Check("歌词对时：耳机用户微调默认 0ms（v2 校准基准）、自适应延迟开关默认开启、越界钳位、音乐分区重置回 0/v2/true",
            offsetCfg.ResolveLyricOffsetMs(headphoneActive: false) == 50
            && offsetCfg.ResolveLyricOffsetMs(headphoneActive: true) == 300
            && defaultCfg.LyricAutoLatencyEnabled
            && defaultCfg.ResolveOutputLatencyMs(184) == 184
            && defaultCfg.ResolveOutputLatencyMs(-20) == 0
            && new AppConfig { LyricAutoLatencyEnabled = false }.ResolveOutputLatencyMs(184) == 0
            && defaultCfg.LyricOffsetMs == 0
            && defaultCfg.LyricOffsetHeadphoneMs == AppConfig.DefaultLyricOffsetHeadphoneMs
            && AppConfig.DefaultLyricOffsetHeadphoneMs == 0
            && AppConfig.CurrentLyricOffsetCalibrationVersion == 2
            && defaultCfg.LyricOffsetCalibrationVersion == 2
            && clampCfg.LyricOffsetHeadphoneMs == -1000
            && resetCfg.LyricOffsetMs == 0
            && resetCfg.LyricOffsetHeadphoneMs == 0
            && resetCfg.LyricOffsetCalibrationVersion == 2
            && resetCfg.LyricAutoLatencyEnabled,
            $"spk={offsetCfg.ResolveLyricOffsetMs(false)}, hp={offsetCfg.ResolveLyricOffsetMs(true)}, "
            + $"default={defaultCfg.LyricOffsetHeadphoneMs}/v{defaultCfg.LyricOffsetCalibrationVersion}/auto={defaultCfg.LyricAutoLatencyEnabled}, "
            + $"clamp={clampCfg.LyricOffsetHeadphoneMs}, reset={resetCfg.LyricOffsetMs}/{resetCfg.LyricOffsetHeadphoneMs}/v{resetCfg.LyricOffsetCalibrationVersion}/auto={resetCfg.LyricAutoLatencyEnabled}");

        var legacyDir = Path.Combine(Path.GetTempPath(), "shima-lyric-offset-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(legacyDir);

            // 旧版 v1.3（无版本号且耳机偏移为旧默认 200）-> 一次性迁移为 0
            var v1DefaultPath = Path.Combine(legacyDir, "v1-default.json");
            File.WriteAllText(v1DefaultPath, "{\"LyricsEnabled\":true,\"LyricOffsetMs\":20,\"LyricOffsetHeadphoneMs\":200}", new UTF8Encoding(false));
            var v1Default = AppConfig.LoadFromFile(v1DefaultPath);

            // 旧版 v1.3 自定义耳机偏移 260 -> 一次性迁移为 +60（避免与自动蓝牙延迟双重扣减）
            var v1CustomPath = Path.Combine(legacyDir, "v1-custom.json");
            File.WriteAllText(v1CustomPath, "{\"LyricsEnabled\":true,\"LyricOffsetHeadphoneMs\":260}", new UTF8Encoding(false));
            var v1Custom = AppConfig.LoadFromFile(v1CustomPath);

            // 更早旧版 pre-v1.3（无耳机字段）-> 保留扬声器偏移且耳机保持 0
            var preV13Path = Path.Combine(legacyDir, "pre-v13.json");
            File.WriteAllText(preV13Path, "{\"LyricsEnabled\":true,\"LyricOffsetMs\":150}", new UTF8Encoding(false));
            var preV13 = AppConfig.LoadFromFile(preV13Path);

            // v2 配置显式设置耳机偏移 200 且关闭自适应 -> 绝不二次扣减，落盘/导出/导入往返幂等
            var v2Path = Path.Combine(legacyDir, "v2.json");
            File.WriteAllText(v2Path, "{\"LyricOffsetHeadphoneMs\":200,\"LyricOffsetCalibrationVersion\":2,\"LyricAutoLatencyEnabled\":false}", new UTF8Encoding(false));
            var v2Loaded = AppConfig.LoadFromFile(v2Path);
            var v2SavedPath = Path.Combine(legacyDir, "v2-resaved.json");
            v2Loaded.SaveToFile(v2SavedPath);
            var v2Reloaded = AppConfig.LoadFromFile(v2SavedPath);

            var exportedV2 = v2Reloaded.ExportToJson();
            var importedV2Target = new AppConfig();
            var importedV2Ok = importedV2Target.TryImportFromJson(exportedV2, out _);
            var partialPreserveAutoOk = importedV2Target.TryImportFromJson("{\"LyricOffsetMs\":35}", out _);

            var importedV1Target = new AppConfig();
            var importedV1Ok = importedV1Target.TryImportFromJson("{\"LyricOffsetHeadphoneMs\":250}", out _);
            var partialImportOk = importedV1Target.TryImportFromJson("{\"LyricOffsetMs\":80}", out _);

            var roundTripPath = Path.Combine(legacyDir, "roundtrip.json");
            new AppConfig { LyricOffsetHeadphoneMs = 333, LyricAutoLatencyEnabled = false }.SaveToFile(roundTripPath);
            var roundTrip = AppConfig.LoadFromFile(roundTripPath);

            Check("AppConfig v1->v2 耳机偏移迁移与 LyricAutoLatencyEnabled 持久化/导出导入幂等性",
                v1Default.LyricOffsetMs == 20 && v1Default.LyricOffsetHeadphoneMs == 0 && v1Default.LyricOffsetCalibrationVersion == 2 && v1Default.LyricAutoLatencyEnabled
                && v1Custom.LyricOffsetHeadphoneMs == 60 && v1Custom.LyricOffsetCalibrationVersion == 2
                && preV13.LyricOffsetMs == 150 && preV13.LyricOffsetHeadphoneMs == 0 && preV13.LyricOffsetCalibrationVersion == 2
                && v2Loaded.LyricOffsetHeadphoneMs == 200 && !v2Loaded.LyricAutoLatencyEnabled
                && v2Reloaded.LyricOffsetHeadphoneMs == 200 && !v2Reloaded.LyricAutoLatencyEnabled
                && importedV2Ok && partialPreserveAutoOk && importedV2Target.LyricOffsetHeadphoneMs == 200
                && importedV2Target.LyricOffsetMs == 35 && !importedV2Target.LyricAutoLatencyEnabled && importedV2Target.LyricOffsetCalibrationVersion == 2
                && importedV1Ok && partialImportOk && importedV1Target.LyricOffsetHeadphoneMs == 50 && importedV1Target.LyricOffsetMs == 80 && importedV1Target.LyricAutoLatencyEnabled
                && roundTrip.LyricOffsetHeadphoneMs == 333 && !roundTrip.LyricAutoLatencyEnabled && roundTrip.LyricOffsetCalibrationVersion == 2,
                $"v1Def={v1Default.LyricOffsetHeadphoneMs}/v{v1Default.LyricOffsetCalibrationVersion}/auto={v1Default.LyricAutoLatencyEnabled}, "
                + $"v1Cust={v1Custom.LyricOffsetHeadphoneMs}, preV13={preV13.LyricOffsetMs}/{preV13.LyricOffsetHeadphoneMs}, "
                + $"v2={v2Loaded.LyricOffsetHeadphoneMs}/{v2Reloaded.LyricOffsetHeadphoneMs}/auto={v2Reloaded.LyricAutoLatencyEnabled}/imp={importedV2Target.LyricOffsetHeadphoneMs}/impAuto={importedV2Target.LyricAutoLatencyEnabled}, "
                + $"impV1={importedV1Target.LyricOffsetHeadphoneMs}/spk={importedV1Target.LyricOffsetMs}, rt={roundTrip.LyricOffsetHeadphoneMs}/auto={roundTrip.LyricAutoLatencyEnabled}");
        }
        finally
        {
            try { if (Directory.Exists(legacyDir)) Directory.Delete(legacyDir, recursive: true); } catch { }
        }

        // 设置页自动延迟状态文案双语验证（命中型号 / 通用蓝牙 / 有线内置 / 自适应关闭）
        var prevLang = Loc.Current;
        try
        {
            var airPodsOut = new AudioOutputState(
                "id-ap", "耳机 (MirukuのAirPods)", true, true, "id-spk", "Speaker", false,
                OutputLatencyMs: 184, LatencyProfileLabel: "AirPods (3rd Gen)", Transport: AudioTransportKind.BluetoothA2dp);
            var genericBtOut = new AudioOutputState(
                "id-bt", "Beosound Explore", false, false, null, null, false,
                OutputLatencyMs: 200, LatencyProfileLabel: "Bluetooth A2DP", Transport: AudioTransportKind.BluetoothA2dp);
            var wiredOut = new AudioOutputState(
                "id-spk", "Surface Omnisonic 扬声器", false, true, "id-ap", "AirPods", true,
                OutputLatencyMs: 0, LatencyProfileLabel: "Wired / Built-in", Transport: AudioTransportKind.WiredOrBuiltIn);

            Loc.SetLanguage(UiLanguage.En, notify: false);
            var enAp = Loc.Settings.LyricAutoLatencyStatus(airPodsOut);
            var enBt = Loc.Settings.LyricAutoLatencyStatus(genericBtOut);
            var enWired = Loc.Settings.LyricAutoLatencyStatus(wiredOut);
            var enApOff = Loc.Settings.LyricAutoLatencyStatus(airPodsOut, autoLatencyEnabled: false);
            var enNullOff = Loc.Settings.LyricAutoLatencyStatus(null, autoLatencyEnabled: false);

            Loc.SetLanguage(UiLanguage.Zh, notify: false);
            var zhAp = Loc.Settings.LyricAutoLatencyStatus(airPodsOut);
            var zhBt = Loc.Settings.LyricAutoLatencyStatus(genericBtOut);
            var zhWired = Loc.Settings.LyricAutoLatencyStatus(wiredOut);
            var zhApOff = Loc.Settings.LyricAutoLatencyStatus(airPodsOut, autoLatencyEnabled: false);
            var zhNullOff = Loc.Settings.LyricAutoLatencyStatus(null, autoLatencyEnabled: false);

            Check("设置页自动延迟状态文案在 EN/ZH 下清晰区分已收录型号、通用蓝牙、有线内置与自适应关闭状态",
                Loc.Settings.IsMatchedAudioLatencyProfile(airPodsOut)
                && !Loc.Settings.IsMatchedAudioLatencyProfile(genericBtOut)
                && !Loc.Settings.IsMatchedAudioLatencyProfile(wiredOut)
                && enAp.Contains("MirukuのAirPods") && enAp.Contains("Matched AirPods (3rd Gen)") && enAp.Contains("+184 ms")
                && enBt.Contains("Generic Bluetooth") && enBt.Contains("+200 ms")
                && enWired.Contains("Wired / Built-in") && enWired.Contains("0 ms")
                && enApOff.Contains("Matched AirPods (3rd Gen)") && enApOff.Contains("Adaptive off (0 ms)") && !enApOff.Contains("+184 ms")
                && enNullOff.Contains("Adaptive off (manual mode)")
                && zhAp.Contains("MirukuのAirPods") && zhAp.Contains("已收录型号 AirPods (3rd Gen)") && zhAp.Contains("184 ms")
                && zhBt.Contains("通用蓝牙") && zhBt.Contains("200 ms")
                && zhWired.Contains("有线 / 内置") && zhWired.Contains("0 ms")
                && zhApOff.Contains("已收录型号 AirPods (3rd Gen)") && zhApOff.Contains("已关闭自适应（0 ms）") && !zhApOff.Contains("184 ms")
                && zhNullOff.Contains("已关闭自适应（手动模式）"),
                $"en=[{enAp} | {enBt} | {enWired} | off={enApOff} | nullOff={enNullOff}], zh=[{zhAp} | {zhBt} | {zhWired} | off={zhApOff} | nullOff={zhNullOff}]");
            Loc.SetLanguage(UiLanguage.En, notify: false);
            var enCombined = Loc.Settings.LyricAutoLatencyStatus(airPodsOut, autoLatencyEnabled: true, headphoneManualOffsetMs: 184, pipelineCalibrationDeltaMs: -45);
            Loc.SetLanguage(UiLanguage.Zh, notify: false);
            var zhCombined = Loc.Settings.LyricAutoLatencyStatus(airPodsOut, autoLatencyEnabled: true, headphoneManualOffsetMs: 184, pipelineCalibrationDeltaMs: -45);

            Check("设置页自动延迟状态行显式展示叠加手动微调合计值与音频自校准修正量",
                enCombined.Contains("total 368 ms") && enCombined.Contains("Self-cal -45 ms")
                && zhCombined.Contains("合计 368 ms") && zhCombined.Contains("音频自校准 -45 ms"),
                $"en={enCombined}, zh={zhCombined}");

            // SEAM-03b: 蓝牙音箱（IsAirPodsActive=false, OutputLatencyMs=200）叠加扬声器手动微调
            Loc.SetLanguage(UiLanguage.En, notify: false);
            var enBtSpk = Loc.Settings.LyricAutoLatencyStatus(
                genericBtOut, autoLatencyEnabled: true, headphoneManualOffsetMs: 99, pipelineCalibrationDeltaMs: 0, speakerManualOffsetMs: 50);
            Loc.SetLanguage(UiLanguage.Zh, notify: false);
            var zhBtSpk = Loc.Settings.LyricAutoLatencyStatus(
                genericBtOut, autoLatencyEnabled: true, headphoneManualOffsetMs: 99, pipelineCalibrationDeltaMs: 0, speakerManualOffsetMs: -40);
            Check("蓝牙音箱输出状态行正确叠加扬声器手动微调合计值（SEAM-03b）",
                enBtSpk.Contains("+ manual +50 ms = total 250 ms") && !enBtSpk.Contains("99")
                && zhBtSpk.Contains("叠加手动 -40 ms = 合计 160 ms") && !zhBtSpk.Contains("99"),
                $"en={enBtSpk}, zh={zhBtSpk}");
        }
        finally
        {
            Loc.SetLanguage(prevLang, notify: false);
        }

        // LP-08 & LP-11c: FlushPending 保留防抖能力，FlushForShutdown 才停用；Offset 解析跨区域兼容 Unicode 负号
        {
            var tempCfgPath = Path.Combine(Path.GetTempPath(), $"shima-lp08-{Guid.NewGuid():N}.json");
            var prevCulture = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                var cfg = new AppConfig { PersistencePathOverride = tempCfgPath };
                cfg.LyricOffsetMs = 120;
                cfg.RequestSave();
                cfg.FlushPending();
                var flushedPendingWrote = File.Exists(tempCfgPath) && AppConfig.LoadFromFile(tempCfgPath).LyricOffsetMs == 120;
                var debouncePreserved = !cfg.IsFlushedForShutdownForTest;

                // FlushPending 后再次 RequestSave 仍走 400ms 防抖（不立刻同步落盘），调用 FlushForShutdown 后立刻落盘并标记退出
                cfg.LyricOffsetMs = 240;
                cfg.RequestSave();
                var stillDeferred = AppConfig.LoadFromFile(tempCfgPath).LyricOffsetMs == 120;
                cfg.FlushForShutdown();
                var shutdownWrote = AppConfig.LoadFromFile(tempCfgPath).LyricOffsetMs == 240 && cfg.IsFlushedForShutdownForTest;

                var flushHookCalled = 0;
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
                    HotkeyLabel = _ => null,
                    SetHotkey = (_, _) => null,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    SetAutoStart = _ => false,
                    AutoStartEnabled = () => false,
                    SetStartMenu = _ => false,
                    StartMenuRegistered = () => false,
                    OpenConfigFolder = () => { },
                    FlushLyricOffset = () => flushHookCalled++,
                };
                bridge.ApplyFlushLyricOffset();

                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("sv-SE");
                var parseOk = Shima.Settings.SettingsWindow.TryParseLyricOffsetMs("-150", out var p1) && p1 == -150
                    && Shima.Settings.SettingsWindow.TryParseLyricOffsetMs("\u2212200", out var p2) && p2 == -200
                    && Shima.Settings.SettingsWindow.TryParseLyricOffsetMs("＋75", out var p3) && p3 == 75
                    && !Shima.Settings.SettingsWindow.TryParseLyricOffsetMs("abc", out _);

                Check("配置 FlushPending 保留防抖且桥接落盘钩子生效，偏移输入跨区域解析负号（LP-08 / LP-11c）",
                    flushedPendingWrote && debouncePreserved && stillDeferred && shutdownWrote && flushHookCalled == 1 && parseOk,
                    $"wrote={flushedPendingWrote}, keepDebounce={debouncePreserved}, deferred={stillDeferred}, shutdown={shutdownWrote}, hook={flushHookCalled}, parse={parseOk}");
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = prevCulture;
                try { if (File.Exists(tempCfgPath)) File.Delete(tempCfgPath); } catch { }
            }
        }

        // PipelineLatencyCalibrator：过滤前奏/短暂停/异常尖峰、2 次有效中段续播生效、5 样本中位数与 ±150ms 护栏，以及彩窗 280ms 边界精准唤醒
        {
            var cal = new PipelineLatencyCalibrator();
            var dur = TimeSpan.FromSeconds(180);

            // 前奏 < 5s 续播 -> 忽略，不采样
            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(2), dur, 275, nowTickMs: 1000, lastAudioSignalTickMs: 900);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(2), dur, 275, nowTickMs: 2000, lastAudioSignalTickMs: 900);
            var introIgnored = !cal.ObserveAudioOnset(2200, out _, out _) && cal.GetSampleCount("cloudmusic.exe") == 0;

            // 暂停 < 450ms -> 忽略
            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(40), dur, 275, nowTickMs: 5000, lastAudioSignalTickMs: 4900);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(40), dur, 275, nowTickMs: 5200, lastAudioSignalTickMs: 4900);
            var shortPauseIgnored = !cal.ObserveAudioOnset(5400, out _, out _) && cal.GetSampleCount("cloudmusic.exe") == 0;

            // 第 1 次有效中段续播（实测 200ms）：暂不生效（需 >= 2 次）
            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(50), dur, 275, nowTickMs: 10_000, lastAudioSignalTickMs: 9900);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(50), dur, 275, nowTickMs: 11_000, lastAudioSignalTickMs: 9900);
            var firstSampleWait = !cal.ObserveAudioOnset(11_200, out _, out _) && cal.GetSampleCount("cloudmusic.exe") == 1
                && cal.GetCalibrationDeltaMs("cloudmusic.exe", 275) == 0;

            // 第 2 次有效中段续播（实测 210ms，中位数 205ms -> delta = -70ms）+ 第 3 次异常缓冲尖峰（500ms）+ 第 4 次正常（205ms，偶数中位数 207ms -> delta = -68ms）
            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(60), dur, 275, nowTickMs: 20_000, lastAudioSignalTickMs: 19_900);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(60), dur, 275, nowTickMs: 21_000, lastAudioSignalTickMs: 19_900);
            var secondApplied = cal.ObserveAudioOnset(21_210, out var pKey, out var d2) && pKey == "cloudmusic" && d2 == -70;

            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(70), dur, 275, nowTickMs: 30_000, lastAudioSignalTickMs: 29_900);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(70), dur, 275, nowTickMs: 31_000, lastAudioSignalTickMs: 29_900);
            cal.ObserveAudioOnset(31_500, out _, out _);

            cal.ObservePlayback("cloudmusic.exe", false, TimeSpan.FromSeconds(80), dur, 275, nowTickMs: 40_000, lastAudioSignalTickMs: 39_900);
            cal.ObservePlayback("cloudmusic.exe", true, TimeSpan.FromSeconds(80), dur, 275, nowTickMs: 41_000, lastAudioSignalTickMs: 39_900);
            cal.ObserveAudioOnset(41_205, out _, out var d4);

            var queryWithCal = MediaSessionProvider.ComputeLyricQueryPosition(
                TimeSpan.FromSeconds(10), "cloudmusic.exe", offsetMs: 0, outputLatencyMs: 184, pipelineCalibrationDeltaMs: d4);
            var expectedQueryMs = 10_000 + MediaSessionProvider.LyricAnimationLeadMs - (275 + d4) - 184;

            // 彩窗 280ms 预展开边界精准唤醒：cue.End=30.000s，preOpenAt=29.720s，当前 29.660s -> 60+2=62ms 唤醒（不再拖满 110ms）
            var roseCue = new Shima.Contracts.LyricCue(TimeSpan.FromSeconds(18), 0, TimeSpan.FromSeconds(30));
            var roseLines = new LyricLine[]
            {
                new(TimeSpan.FromSeconds(10), "Before"),
                new(TimeSpan.FromSeconds(18), ""),
                new(TimeSpan.FromSeconds(30), "After"),
            };
            var wakePreOpen = MediaSessionProvider.ComputeNextTickDelayMs(
                isPlaying: true,
                hasLyrics: true,
                lines: roseLines,
                queryPosition: TimeSpan.FromMilliseconds(29_660),
                titleHoldRemainingMs: null,
                activeCue: roseCue);

            Check("WASAPI 首帧自校准中位数护栏与彩窗 280ms 预展开精准边界唤醒",
                introIgnored && shortPauseIgnored && firstSampleWait && secondApplied
                && d4 == -68
                && Math.Abs(queryWithCal.TotalMilliseconds - expectedQueryMs) < 0.01
                && wakePreOpen == 62,
                $"intro={introIgnored}, short={shortPauseIgnored}, wait1={firstSampleWait}, apply2={secondApplied}(d2={d2}), d4={d4}, q={queryWithCal.TotalMilliseconds:F1}/{expectedQueryMs}, wake={wakePreOpen}");
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static void TestTimelineStateMachine(Action<string, bool, string> check)
    {
        var t0 = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        var dur = TimeSpan.FromSeconds(240);

        // 场景 A：播放到 80s -> 暂停 3 分钟 -> 恢复播放（播放器未刷新 LastUpdatedTime，raw 仍为 80s）
        TimeSpan lastRep = TimeSpan.MinValue;
        DateTime lastRepUtc = DateTime.MinValue;
        DateTime lastTlUtc = DateTime.MinValue;
        long lastRepTick = 0;
        bool wasPlaying = false;

        var tlStamp = t0;
        var (p1, _) = MediaSessionProvider.AdvanceTimelinePosition(
            TimeSpan.FromSeconds(80), dur, isPlaying: true, tlStamp, t0, 10_000,
            ref lastRep, ref lastRepUtc, ref lastTlUtc, ref lastRepTick, ref wasPlaying);
        // 播放推进 2s -> 82s
        var (p2, _) = MediaSessionProvider.AdvanceTimelinePosition(
            TimeSpan.FromSeconds(80), dur, isPlaying: true, tlStamp, t0.AddSeconds(2), 12_000,
            ref lastRep, ref lastRepUtc, ref lastTlUtc, ref lastRepTick, ref wasPlaying);
        // 在 82s 处暂停（播放器上报 raw=82s，tlStamp=t0+2s）
        var pauseStamp = t0.AddSeconds(2);
        var (pPause, _) = MediaSessionProvider.AdvanceTimelinePosition(
            TimeSpan.FromSeconds(82), dur, isPlaying: false, pauseStamp, t0.AddSeconds(2), 12_000,
            ref lastRep, ref lastRepUtc, ref lastTlUtc, ref lastRepTick, ref wasPlaying);
        // 暂停整整 180s 后恢复播放（raw 仍为 82s，LastUpdatedTime 仍是暂停时的 pauseStamp）
        var (pResumeLong, _) = MediaSessionProvider.AdvanceTimelinePosition(
            TimeSpan.FromSeconds(82), dur, isPlaying: true, pauseStamp, t0.AddSeconds(182), 192_000,
            ref lastRep, ref lastRepUtc, ref lastTlUtc, ref lastRepTick, ref wasPlaying);
        // 恢复后继续播 1.5s -> 83.5s
        var (pAfterResume, _) = MediaSessionProvider.AdvanceTimelinePosition(
            TimeSpan.FromSeconds(82), dur, isPlaying: true, pauseStamp, t0.AddSeconds(183.5), 193_500,
            ref lastRep, ref lastRepUtc, ref lastTlUtc, ref lastRepTick, ref wasPlaying);

        check("长暂停（3分钟）恢复播放不把暂停时长外推成跳秒",
            p1 == TimeSpan.FromSeconds(80)
            && p2 == TimeSpan.FromSeconds(82)
            && pPause == TimeSpan.FromSeconds(82)
            && pResumeLong == TimeSpan.FromSeconds(82)
            && pAfterResume == TimeSpan.FromSeconds(83.5),
            $"p1={p1}, p2={p2}, pause={pPause}, resume={pResumeLong}, after={pAfterResume}");

        // 场景 B：短暂停（1.5s < 5s 新鲜度阈值）恢复播放，LastUpdatedTime 未变，同样不得误加 1.5s
        var shortPauseTime = t0.AddSeconds(184);
        MediaSessionProvider.AdvanceTimelinePosition(
            TimeSpan.FromSeconds(84), dur, isPlaying: false, shortPauseTime, shortPauseTime, 194_000,
            ref lastRep, ref lastRepUtc, ref lastTlUtc, ref lastRepTick, ref wasPlaying);
        var (pResumeShort, _) = MediaSessionProvider.AdvanceTimelinePosition(
            TimeSpan.FromSeconds(84), dur, isPlaying: true, shortPauseTime, shortPauseTime.AddSeconds(1.5), 195_500,
            ref lastRep, ref lastRepUtc, ref lastTlUtc, ref lastRepTick, ref wasPlaying);
        check("短暂停（1.5s < 5s）恢复播放不误把暂停前时间戳当作新鲜滞后",
            pResumeShort == TimeSpan.FromSeconds(84),
            $"resumeShort={pResumeShort}");

        // 仅在曲首上报一次位置的播放器：暂停后岛回到时钟，恢复时仍是同一份 raw=0。
        var length = TimeSpan.FromMilliseconds(284_634);
        var reported = TimeSpan.MinValue;
        var reportedAt = DateTime.MinValue;
        var stamp = DateTime.MinValue;
        long tick = 0;
        bool playing = false;
        TimeSpan? position = null;
        TimeSpan? Step(int seconds, bool play, int raw = 0, int updated = 0)
        {
            var result = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.FromSeconds(raw), length, play, t0.AddSeconds(updated), t0.AddSeconds(seconds),
                100_000 + seconds * 1000, ref reported, ref reportedAt, ref stamp, ref tick, ref playing, position);
            return position = result.Position;
        }

        Step(0, true);
        Step(81, true);
        var frozen = Step(82, false);
        var stillPaused = Step(90, false);
        var resumed = Step(122, true);
        var snapshot = MediaSessionProvider.InterpolateTimelinePosition(
            TimeSpan.Zero, length, t0, true, reported, reportedAt, stamp, tick, playing,
            position, 222_000, null, 0, null, DateTime.MinValue, t0.AddSeconds(134), 234_000);
        var advanced = Step(134, true);
        check("旧时间轴停在零：暂停 40 秒后恢复，进度条和歌词从 01:22 继续，12 秒后为 01:34",
            frozen == TimeSpan.FromSeconds(82) && stillPaused == frozen && resumed == frozen
            && advanced == TimeSpan.FromSeconds(94) && snapshot == advanced,
            $"pause={frozen}, held={stillPaused}, resume={resumed}, snapshot={snapshot}, after={advanced}");

        var again = Step(135, false);
        var resumedAgain = Step(137, true);
        var restart = Step(138, true, updated: 138);
        var seek = Step(139, false, raw: 43, updated: 139);
        var seekResume = Step(150, true, raw: 43, updated: 139);
        check("重复暂停不丢进度，新时间戳回到曲首和暂停时拖动均采用播放器新位置",
            again == TimeSpan.FromSeconds(95) && resumedAgain == again && restart == TimeSpan.Zero
            && seek == TimeSpan.FromSeconds(43) && seekResume == seek,
            $"again={again}, resume={resumedAgain}, restart={restart}, seek={seek}, seekResume={seekResume}");

        // 场景 C：中途首次接入正在播放的歌曲（播放器 2.2s 前刚刷新过 raw=30s），以及非法 1601 时间戳防护
        TimeSpan freshRep = TimeSpan.MinValue, staleRep = TimeSpan.MinValue;
        DateTime freshRepUtc = DateTime.MinValue, staleRepUtc = DateTime.MinValue;
        DateTime freshTlUtc = DateTime.MinValue, staleTlUtc = DateTime.MinValue;
        long freshTick = 0, staleTick = 0;
        bool freshWas = false, staleWas = false;

        var (pMidAttach, _) = MediaSessionProvider.AdvanceTimelinePosition(
            TimeSpan.FromSeconds(30), dur, isPlaying: true, t0.AddMilliseconds(-2200), t0, 50_000,
            ref freshRep, ref freshRepUtc, ref freshTlUtc, ref freshTick, ref freshWas);
        var (pEpochAttach, _) = MediaSessionProvider.AdvanceTimelinePosition(
            TimeSpan.FromSeconds(30), dur, isPlaying: true, DateTime.MinValue, t0, 50_000,
            ref staleRep, ref staleRepUtc, ref staleTlUtc, ref staleTick, ref staleWas);
        check("首次接入新鲜时间轴自动补偿滞后（+2.2s），且忽略 1601 纪元无效时间戳",
            pMidAttach == TimeSpan.FromMilliseconds(32_200)
            && pEpochAttach == TimeSpan.FromSeconds(30),
            $"midAttach={pMidAttach}, epochAttach={pEpochAttach}");

        // 场景 D：连续播放刚跨过歌词句首 / 重复回声 / 彩窗预展开边界后，播放器推送滞后 80ms~250ms 的 SMTC 抖动样本：
        // 必须阻尼收敛且绝不倒走回退到已展示位置之前，杜绝换句/回声/彩窗退场特效重播两次。
        {
            var jitterLines = Lyrics.Parse(
                "[00:07.000]Line One\n"
                + "[00:10.500]Line Two\n"
                + "[00:14.000]Line Two\n"
                + "[00:18.000]\n"
                + "[00:30.000]After Rose\n");
            TimeSpan jRep = TimeSpan.MinValue;
            DateTime jRepUtc = DateTime.MinValue, jTlUtc = DateTime.MinValue;
            long jTick = 0;
            bool jPlay = false;
            TimeSpan? jValid = null;

            TimeSpan StepJitter(long tickMs, TimeSpan raw, DateTime tlUpdated, bool isPlaying = true)
            {
                var (pos, _) = MediaSessionProvider.AdvanceTimelinePosition(
                    raw, dur, isPlaying, tlUpdated, t0.AddMilliseconds(tickMs - 10_000), tickMs,
                    ref jRep, ref jRepUtc, ref jTlUtc, ref jTick, ref jPlay, jValid);
                var p = pos!.Value;
                jValid = p;
                return p;
            }

            // 1) 刚过 10.500s 句首 (+2ms) 后 18ms，SMTC 推送 -250ms 抖动样本 -> 绝不回跳到 Line One
            var pStart = StepJitter(10_000, TimeSpan.FromSeconds(10), t0);
            var pCross = StepJitter(10_502, TimeSpan.FromSeconds(10), t0);
            var lineAtCross = Lyrics.ResolveDisplay(jitterLines, pCross).Line?.Text;
            var pAfterDrop250 = StepJitter(10_520, TimeSpan.FromMilliseconds(10_270), t0.AddMilliseconds(520));
            var lineAfterDrop250 = Lyrics.ResolveDisplay(jitterLines, pAfterDrop250).Line?.Text;

            // 500ms 后同偏慢播放器推送新样本，时间轴在保持单调的前提下平滑收敛而非死锁
            var pMidTick = StepJitter(10_910, TimeSpan.FromMilliseconds(10_270), t0.AddMilliseconds(520));
            var pConverge = StepJitter(11_020, TimeSpan.FromMilliseconds(10_770), t0.AddMilliseconds(1020));

            // 2) 重复回声边界 14.000s：真实跳到 13.990s 后跨入 x2 (+5ms)，再遇到 -80ms 抖动 -> 保持 x2 不退回 x1
            var pBeforeRepeat = StepJitter(12_000, TimeSpan.FromMilliseconds(13_990), t0.AddMilliseconds(2000));
            var pRepeatCross = StepJitter(12_015, TimeSpan.FromMilliseconds(13_990), t0.AddMilliseconds(2000));
            var cueAtRepeat = Lyrics.ResolveDisplay(jitterLines, pRepeatCross).Cue;
            var pRepeatJitter = StepJitter(12_055, TimeSpan.FromMilliseconds(13_965), t0.AddMilliseconds(2055));
            var cueAfterRepeatJitter = Lyrics.ResolveDisplay(jitterLines, pRepeatJitter).Cue;

            // 3) 间奏彩窗 280ms 预展开边界 29.720s：真实跳到 29.000s 后跨入 pre-open (+5ms)，再遇到 -90ms 抖动 -> 不退出 pre-open
            var pRoseSeek = StepJitter(20_000, TimeSpan.FromSeconds(29), t0.AddSeconds(10));
            var pPreOpenCross = StepJitter(20_725, TimeSpan.FromSeconds(29), t0.AddSeconds(10));
            var preOpen1 = Lyrics.ResolveDisplay(jitterLines, pPreOpenCross).Cue is { End: { } e1 }
                && e1 - pPreOpenCross <= TimeSpan.FromMilliseconds(Shima.Contracts.IslandActivity.RosePreOpenLeadMs);
            var pPreOpenJitter = StepJitter(20_755, TimeSpan.FromMilliseconds(29_665), t0.AddMilliseconds(10_755));
            var preOpen2 = Lyrics.ResolveDisplay(jitterLines, pPreOpenJitter).Cue is { End: { } e2 }
                && e2 - pPreOpenJitter <= TimeSpan.FromMilliseconds(Shima.Contracts.IslandActivity.RosePreOpenLeadMs);

            var okD = pStart == TimeSpan.FromSeconds(10)
                && pCross == TimeSpan.FromMilliseconds(10_502)
                && lineAtCross == "Line Two"
                && pAfterDrop250 == TimeSpan.FromMilliseconds(10_502)
                && lineAfterDrop250 == "Line Two"
                && pMidTick == TimeSpan.FromMilliseconds(10_892)
                && pConverge >= pMidTick && pConverge < TimeSpan.FromMilliseconds(11_002)
                && pBeforeRepeat == TimeSpan.FromMilliseconds(13_990)
                && pRepeatCross == TimeSpan.FromMilliseconds(14_005)
                && cueAtRepeat?.Repeat == 2
                && pRepeatJitter >= pRepeatCross && pRepeatJitter < TimeSpan.FromMilliseconds(14_045)
                && cueAfterRepeatJitter?.Repeat == 2
                && pRoseSeek == TimeSpan.FromSeconds(29)
                && preOpen1 && preOpen2 && pPreOpenJitter >= pPreOpenCross;
            check("SMTC 小幅回跳抖动（-80ms/-250ms）阻尼收敛且绝不倒走，换句/回声/彩窗预展开不二次触发",
                okD,
                $"cross={pCross.TotalMilliseconds:F0}, drop250={pAfterDrop250.TotalMilliseconds:F0}({lineAfterDrop250}), mid={pMidTick.TotalMilliseconds:F0}, conv={pConverge.TotalMilliseconds:F0}, rep={pRepeatCross.TotalMilliseconds:F0}->{pRepeatJitter.TotalMilliseconds:F0}(x{cueAfterRepeatJitter?.Repeat}), pre={pPreOpenCross.TotalMilliseconds:F0}->{pPreOpenJitter.TotalMilliseconds:F0}({preOpen1}/{preOpen2})");
        }

        // 场景 E：小幅正向尖峰（+80ms）按阻尼平滑吸收，后续同一样本推算与暂停均严格连续、不跳变也不提前误切句
        {
            TimeSpan sRep = TimeSpan.MinValue;
            DateTime sRepUtc = DateTime.MinValue, sTlUtc = DateTime.MinValue;
            long sTick = 0;
            bool sPlay = false;
            TimeSpan? sValid = null;

            TimeSpan StepSpike(long tickMs, TimeSpan raw, DateTime tlUpdated, bool isPlaying = true)
            {
                var (pos, _) = MediaSessionProvider.AdvanceTimelinePosition(
                    raw, dur, isPlaying, tlUpdated, t0.AddMilliseconds(tickMs - 10_000), tickMs,
                    ref sRep, ref sRepUtc, ref sTlUtc, ref sTick, ref sPlay, sValid);
                var p = pos!.Value;
                sValid = p;
                return p;
            }

            var s0 = StepSpike(10_000, TimeSpan.FromSeconds(10), t0);
            var s1 = StepSpike(10_460, TimeSpan.FromSeconds(10), t0);
            // +80ms 正向尖峰（predicted=10.470s, raw=10.550s）应被阻尼至 10.498s，未提前越过 10.500s
            var sSpike = StepSpike(10_470, TimeSpan.FromMilliseconds(10_550), t0.AddMilliseconds(470));
            // 15ms 后同一样本继续外推（即便此时 nowTick < lastReportedTickMs），应平滑推进到 10.513s
            var sNext = StepSpike(10_485, TimeSpan.FromMilliseconds(10_550), t0.AddMilliseconds(470));
            // 再过 10ms 同样本下暂停，应精确冻结在 10.523s，不跳到 raw=10.550s；5s 后同样本恢复继续精确从 10.523s 起走
            var sPause = StepSpike(10_495, TimeSpan.FromMilliseconds(10_550), t0.AddMilliseconds(470), isPlaying: false);
            var sResume = StepSpike(15_495, TimeSpan.FromMilliseconds(10_550), t0.AddMilliseconds(470), isPlaying: true);
            var sResumeNext = StepSpike(15_595, TimeSpan.FromMilliseconds(10_550), t0.AddMilliseconds(470), isPlaying: true);

            var okE = s0 == TimeSpan.FromSeconds(10)
                && s1 == TimeSpan.FromMilliseconds(10_460)
                && sSpike == TimeSpan.FromMilliseconds(10_498)
                && sNext == TimeSpan.FromMilliseconds(10_513)
                && sPause == TimeSpan.FromMilliseconds(10_523)
                && sResume == TimeSpan.FromMilliseconds(10_523)
                && sResumeNext == TimeSpan.FromMilliseconds(10_623);
            check("SMTC 小幅正向尖峰（+80ms）阻尼平滑吸收，后续同样本推进与暂停恢复零跳变",
                okE,
                $"s1={s1.TotalMilliseconds:F0}, spike={sSpike.TotalMilliseconds:F0}, next={sNext.TotalMilliseconds:F0}, pause={sPause.TotalMilliseconds:F0}, resume={sResume.TotalMilliseconds:F0}->{sResumeNext.TotalMilliseconds:F0}");

            // 连续 10 轮 ±80ms 对称抖动下，时间轴严格单调不回退、无正向棘轮漂移且跨句零重复触发
            TimeSpan symRep = TimeSpan.MinValue;
            DateTime symRepUtc = DateTime.MinValue, symTlUtc = DateTime.MinValue;
            long symTick = 0;
            bool symPlay = false;
            TimeSpan? symValid = null;
            var symLines = Lyrics.Parse("[00:10.000]A\n[00:11.000]B\n[00:12.000]C\n[00:13.000]D\n[00:14.000]E\n");
            var monotonic = true;
            var maxAbsErr = 0.0;
            var transitions = 0;
            string? prevSymLine = null;
            for (var step = 0; step <= 10; step++)
            {
                var elapsedMs = step * 500;
                var noiseMs = step == 0 ? 0 : ((step & 1) == 1 ? 80 : -80);
                var rawPos = TimeSpan.FromMilliseconds(10_000 + elapsedMs + noiseMs);
                var stepTick = 30_000L + elapsedMs;
                var stampUtc = t0.AddMilliseconds(elapsedMs);
                var (pos, _) = MediaSessionProvider.AdvanceTimelinePosition(
                    rawPos, dur, isPlaying: true, stampUtc, stampUtc, stepTick,
                    ref symRep, ref symRepUtc, ref symTlUtc, ref symTick, ref symPlay, symValid);
                var p = pos!.Value;
                if (symValid is { } prev && p < prev) monotonic = false;
                symValid = p;
                var err = Math.Abs(p.TotalMilliseconds - (10_000 + elapsedMs));
                if (err > maxAbsErr) maxAbsErr = err;
                var curLine = Lyrics.ResolveDisplay(symLines, p).Line?.Text;
                if (curLine != prevSymLine)
                {
                    transitions++;
                    prevSymLine = curLine;
                }
            }
            check("连续 10 轮 ±80ms 对称抖动保持严格单调、无漂移且每句仅触发一次（共 5 句）",
                monotonic && maxAbsErr <= 45.0 && transitions == 5,
                $"monotonic={monotonic}, maxAbsErr={maxAbsErr:F1}ms, transitions={transitions}");
        }

        // 场景 F：真实进度跳转（> 600ms 回退或前进）必须立即对齐，不被抖动阻尼拖住
        {
            TimeSpan kRep = TimeSpan.MinValue;
            DateTime kRepUtc = DateTime.MinValue, kTlUtc = DateTime.MinValue;
            long kTick = 0;
            bool kPlay = false;
            TimeSpan? kValid = null;

            TimeSpan StepSeek(long tickMs, TimeSpan raw, DateTime tlUpdated)
            {
                var (pos, _) = MediaSessionProvider.AdvanceTimelinePosition(
                    raw, dur, isPlaying: true, tlUpdated, t0.AddMilliseconds(tickMs - 20_000), tickMs,
                    ref kRep, ref kRepUtc, ref kTlUtc, ref kTick, ref kPlay, kValid);
                var p = pos!.Value;
                kValid = p;
                return p;
            }

            StepSeek(20_000, TimeSpan.FromSeconds(40), t0);
            StepSeek(21_000, TimeSpan.FromSeconds(40), t0);
            var backSeek = StepSeek(21_000, TimeSpan.FromMilliseconds(39_800), t0.AddMilliseconds(1000));
            var fwdSeek = StepSeek(22_000, TimeSpan.FromMilliseconds(42_200), t0.AddMilliseconds(2000));
            check("真实进退跳转（±1200ms > 600ms）立即对齐不拖泥带水",
                backSeek == TimeSpan.FromMilliseconds(39_800)
                && fwdSeek == TimeSpan.FromMilliseconds(42_200),
                $"back={backSeek.TotalMilliseconds:F0}, fwd={fwdSeek.TotalMilliseconds:F0}");
        }
    }

    private static async Task<(bool Ok, string Detail)> RunThrottleAndDedupTestsAsync()
    {
        // 1) 测试 code=-460 不污染 _cache
        var lyricCalls = 0;
        using var throttleHandler = new MockHttpHandler(req =>
        {
            var n = Interlocked.Increment(ref lyricCalls);
            var body = n == 1
                ? """{"code":-460,"msg":"cheating"}"""
                : """{"code":200,"lrc":{"lyric":"[00:28.940]故事的小黄花\n"},"tlyric":{"lyric":""}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });

        using var svc1 = new LyricsService(throttleHandler)
        {
            EnableAmllTtml = false,
            EnableLrclib = false,
        };
        svc1.TryGet("晴天", "周杰伦", "NCM-186016", out _);

        var ready1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var poisoned = false;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2500)
        {
            await Task.Delay(20);
            if (lyricCalls >= 1)
            {
                var hit = svc1.TryGet("晴天", "周杰伦", "NCM-186016", out var checkLines, () => ready1.TrySetResult(true));
                if (hit && checkLines is null)
                {
                    poisoned = true;
                    break;
                }
                if (hit && checkLines is { Length: > 0 })
                {
                    ready1.TrySetResult(true);
                    break;
                }
                if (lyricCalls >= 2) break;
            }
        }

        if (poisoned) return (false, "code=-460 被错误写入负缓存");
        await ready1.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var ok1 = svc1.TryGet("晴天", "周杰伦", "NCM-186016", out var recoveredLines)
            && recoveredLines is [{ Text: "故事的小黄花" }];
        if (!ok1) return (false, $"重试后未恢复歌词, calls={lyricCalls}");

        // 2) 测试无 NCM-ID 时 TryGet 与 FetchAlbumArtworkBytesAsync 共享单次搜索
        var searchCalls = 0;
        using var dedupHandler = new MockHttpHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? "";
            if (url.Contains("/api/search/get", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref searchCalls);
                return Json("""{"code":200,"result":{"songs":[{"id":186016,"name":"晴天","artists":[{"name":"周杰伦"}],"album":{"name":"叶惠美"},"duration":269000}]}}""");
            }
            if (url.Contains("/api/song/lyric", StringComparison.Ordinal))
            {
                return Json("""{"code":200,"lrc":{"lyric":"[00:10.000]合声：周杰伦\n[00:28.940]故事的小黄花\n"},"tlyric":{"lyric":""}}""");
            }
            if (url.Contains("/api/song/detail", StringComparison.Ordinal))
            {
                return Json("""{"code":200,"songs":[{"id":186016,"album":{"picUrl":"http://p1.music.126.net/test.jpg"}}]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
            };

            static HttpResponseMessage Json(string s) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(s, Encoding.UTF8, "application/json"),
            };
        });

        using var svc2 = new LyricsService(dedupHandler);
        var ready2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc2.TryGet("晴天", "周杰伦", null, out _, () => ready2.TrySetResult(true), "叶惠美", TimeSpan.FromSeconds(269));
        var artTask = svc2.FetchAlbumArtworkBytesAsync("晴天", "周杰伦", null, "叶惠美", TimeSpan.FromSeconds(269));

        var artBytes = await artTask.WaitAsync(TimeSpan.FromSeconds(2));
        await ready2.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var hasLyrics = svc2.TryGet("晴天", "周杰伦", null, out var lines2, null, "叶惠美", TimeSpan.FromSeconds(269))
            && lines2 is [{ Text: "故事的小黄花" }];

        return (searchCalls == 1 && artBytes is { Length: 4 } && hasLyrics,
            $"searchCalls={searchCalls}, artLen={artBytes?.Length ?? -1}, hasLyrics={hasLyrics}");
    }

    private static async Task<(bool Ok, string Detail)> RunVersionedCacheTestAsync(string order)
    {
        int searches = 0, lyricRequests = 0, details = 0;
        var searchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (order != "并发") searchGate.SetResult();
        using var handler = new MockHttpHandler(request =>
        {
            var uri = request.RequestUri!;
            bool first = uri.Query.Contains("id=101", StringComparison.Ordinal);
            if (uri.AbsolutePath.Contains("/api/search/get", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref searches);
                return Json("""
                    {"code":200,"result":{"songs":[
                      {"id":101,"name":"Song","artists":[{"name":"Artist"}],"album":{"name":"One"},"duration":120000},
                      {"id":202,"name":"Song","artists":[{"name":"Artist"}],"album":{"name":"Two"},"duration":240000}
                    ]}}
                    """);
            }
            if (uri.AbsolutePath.Contains("/api/song/lyric", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref lyricRequests);
                return Json(first
                    ? """{"code":200,"lrc":{"lyric":"[00:01.000]One"}}"""
                    : """{"code":200,"lrc":{"lyric":"[00:01.000]Two"}}""");
            }
            if (uri.AbsolutePath.Contains("/api/song/detail", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref details);
                return Json(first
                    ? """{"code":200,"songs":[{"album":{"picUrl":"https://p1.music.126.net/One.jpg"}}]}"""
                    : """{"code":200,"songs":[{"album":{"picUrl":"https://p1.music.126.net/Two.jpg"}}]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(Path.GetFileNameWithoutExtension(uri.AbsolutePath))),
            };

            static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(value, Encoding.UTF8, "application/json"),
            };
        }, searchGate.Task);
        using var svc = new LyricsService(handler);
        var timeout = TimeSpan.FromSeconds(3);

        async Task<bool> Query(string version)
        {
            // 正序只给专辑，倒序只给时长，并发时两项均提供。
            string? album = order == "倒序" ? null : version;
            TimeSpan? duration = order == "正序" ? null : TimeSpan.FromSeconds(version == "One" ? 120 : 240);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool hit = svc.TryGet("Song", "Artist", null, out _, () => ready.TrySetResult(), album, duration);
            var artwork = svc.FetchAlbumArtworkBytesAsync("Song", "Artist", null, album, duration);
            if (!hit) await ready.Task.WaitAsync(timeout).ConfigureAwait(false);
            var bytes = await artwork.WaitAsync(timeout).ConfigureAwait(false);
            var drift = duration?.Add(TimeSpan.FromMilliseconds(100));
            var url = await svc.FetchAlbumPicUrlAsync("Song", "Artist", null, album, drift).WaitAsync(timeout).ConfigureAwait(false);
            return svc.TryGet("Song", "Artist", null, out var lines, null, album, drift)
                && lines is [{ Text: var text }] && text == version
                && url == $"https://p1.music.126.net/{version}.jpg"
                && bytes is not null && Encoding.UTF8.GetString(bytes) == version;
        }

        try
        {
            var firstQuery = Query(order == "倒序" ? "Two" : "One");
            if (order != "并发") await firstQuery.ConfigureAwait(false);
            var secondQuery = Query(order == "倒序" ? "One" : "Two");
            searchGate.TrySetResult();
            var results = await Task.WhenAll(firstQuery, secondQuery).ConfigureAwait(false);
            return (results.All(ok => ok) && searches == 2 && lyricRequests == 2 && details == 2,
                $"首版={results[0]}, 次版={results[1]}, 搜索={searches}, 歌词={lyricRequests}, 封面={details}");
        }
        catch (TimeoutException) { return (false, $"请求未完成，搜索={searches}, 歌词={lyricRequests}, 封面={details}"); }
        finally { searchGate.TrySetResult(); }
    }

    private static async Task<(bool Ok, string Detail)> RunSchedulerConcurrencyTestAsync()
    {
        using var scheduler = new ActivityScheduler();
        var fastStartedAtMs = -1L;
        var sw = Stopwatch.StartNew();

        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Register(new DelegateProvider("slow", async () => await slowGate.Task));
        scheduler.Register(new DelegateProvider("boom", () => throw new InvalidOperationException("simulated failure")));
        scheduler.Register(new DelegateProvider("fast", () =>
        {
            fastStartedAtMs = sw.ElapsedMilliseconds;
            return Task.CompletedTask;
        }));

        var startAllTask = scheduler.StartAllAsync();
        await Task.Delay(40);
        var fastRanWhileSlowBlocked = fastStartedAtMs >= 0 && !startAllTask.IsCompleted;

        slowGate.TrySetResult();
        await startAllTask.WaitAsync(TimeSpan.FromSeconds(2));

        return (fastRanWhileSlowBlocked, $"fastStartedAtMs={fastStartedAtMs}");
    }

    private static async Task<(bool Ok, string Detail)> RunPublishGateTestsAsync()
    {
        // 1) 纯逻辑并发与重入测试：验证非合并 tick 跳过并发/同步重入，释放后可再次进入
        var state = new GateTestState();
        using var entered1 = new ManualResetEventSlim(false);
        using var release1 = new ManualResetEventSlim(false);
        var active = 0;
        var maxConcurrency = 0;
        var executions = 0;
        var syncReentryEntered = true;

        var firstTick = Task.Run(() => MediaSessionProvider.RunWithPublishGate(
            ref state.Gate,
            ref state.Pending,
            coalesceIfBusy: false,
            state,
            static s => s.Aborted,
            s =>
            {
                var cur = Interlocked.Increment(ref active);
                if (cur > maxConcurrency) Interlocked.Exchange(ref maxConcurrency, cur);
                var count = Interlocked.Increment(ref executions);
                if (count == 1)
                {
                    // 同一线程内同步重入也必须立即被闸门拦截，不得递归叠加
                    syncReentryEntered = MediaSessionProvider.RunWithPublishGate(
                        ref s.Gate,
                        ref s.Pending,
                        coalesceIfBusy: false,
                        s,
                        static x => x.Aborted,
                        _ => Interlocked.Increment(ref executions));
                    entered1.Set();
                    release1.Wait(TimeSpan.FromSeconds(5));
                }
                Interlocked.Decrement(ref active);
            }));

        if (!entered1.Wait(TimeSpan.FromSeconds(5)))
            return (false, "首轮 RunWithPublishGate 未能进入执行体");

        // 持闸期间：并发非合并 tick 立即返回 false 且不阻塞
        var concurrentTickEntered = await Task.Run(() => MediaSessionProvider.RunWithPublishGate(
            ref state.Gate,
            ref state.Pending,
            coalesceIfBusy: false,
            state,
            static s => s.Aborted,
            _ => Interlocked.Increment(ref executions))).WaitAsync(TimeSpan.FromSeconds(2));

        // 持闸期间：两个并发直调更新（如封面落地 / 会话切换）立即返回 false 并合并置 pending
        var direct1Entered = await Task.Run(() => MediaSessionProvider.RunWithPublishGate(
            ref state.Gate,
            ref state.Pending,
            coalesceIfBusy: true,
            state,
            static s => s.Aborted,
            _ => Interlocked.Increment(ref executions))).WaitAsync(TimeSpan.FromSeconds(2));
        var direct2Entered = await Task.Run(() => MediaSessionProvider.RunWithPublishGate(
            ref state.Gate,
            ref state.Pending,
            coalesceIfBusy: true,
            state,
            static s => s.Aborted,
            _ => Interlocked.Increment(ref executions))).WaitAsync(TimeSpan.FromSeconds(2));

        var execWhileHeld = Volatile.Read(ref executions);
        release1.Set();
        var firstResult = await firstTick.WaitAsync(TimeSpan.FromSeconds(2));
        var execAfterCoalesce = Volatile.Read(ref executions);

        if (!firstResult || syncReentryEntered || concurrentTickEntered || direct1Entered || direct2Entered
            || execWhileHeld != 1 || execAfterCoalesce != 2 || Volatile.Read(ref state.Gate) != 0
            || Volatile.Read(ref state.Pending) != 0 || Volatile.Read(ref maxConcurrency) != 1)
        {
            return (false,
                $"纯逻辑闸门异常: first={firstResult}, syncReentry={syncReentryEntered}, " +
                $"concurrentTick={concurrentTickEntered}, d1={direct1Entered}, d2={direct2Entered}, " +
                $"heldExec={execWhileHeld}, afterCoalesce={execAfterCoalesce}, " +
                $"gate={state.Gate}, pending={state.Pending}, maxConc={maxConcurrency}");
        }

        // 释放后再次进入应成功
        var afterReleaseEntered = MediaSessionProvider.RunWithPublishGate(
            ref state.Gate,
            ref state.Pending,
            coalesceIfBusy: false,
            state,
            static s => s.Aborted,
            _ => Interlocked.Increment(ref executions));
        if (!afterReleaseEntered || Volatile.Read(ref executions) != 3)
            return (false, $"释放后未能再次进入: entered={afterReleaseEntered}, executions={executions}");

        // 异常安全与中止开关：抛异常后闸门仍必须释放，后续进入不受阻
        try
        {
            MediaSessionProvider.RunWithPublishGate(
                ref state.Gate,
                ref state.Pending,
                coalesceIfBusy: false,
                state,
                static s => s.Aborted,
                static _ => throw new InvalidOperationException("simulated publish failure"));
            return (false, "预期异常未抛出");
        }
        catch (InvalidOperationException)
        {
        }

        if (Volatile.Read(ref state.Gate) != 0)
            return (false, $"异常后未释放闸门: gate={state.Gate}");

        var afterExEntered = MediaSessionProvider.RunWithPublishGate(
            ref state.Gate,
            ref state.Pending,
            coalesceIfBusy: false,
            state,
            static s => s.Aborted,
            _ => Interlocked.Increment(ref executions));
        if (!afterExEntered || Volatile.Read(ref executions) != 4)
            return (false, $"异常恢复后进入失败: entered={afterExEntered}, executions={executions}");

        state.Aborted = true;
        var abortedEntered = MediaSessionProvider.RunWithPublishGate(
            ref state.Gate,
            ref state.Pending,
            coalesceIfBusy: true,
            state,
            static s => s.Aborted,
            _ => Interlocked.Increment(ref executions));
        if (abortedEntered || Volatile.Read(ref executions) != 4)
            return (false, $"中止态误入闸门: abortedEntered={abortedEntered}, executions={executions}");

        // 2) 真实 MediaSessionProvider 实例测试（使用临时目录隔离 RecentMediaStore，绝不触碰用户数据）
        var tempDir = Path.Combine(Path.GetTempPath(), $"shima-mediagate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var prevLyricState = MediaSessionProvider.DebugLyricState;
        using var providerEntered = new ManualResetEventSlim(false);
        using var providerRelease = new ManualResetEventSlim(false);
        MediaSessionProvider? provider = null;
        try
        {
            provider = new MediaSessionProvider(new RecentMediaStore(tempDir));
            var providerCalls = 0;
            var providerActive = 0;
            var providerMaxConc = 0;

            provider.ActivityChanged += _ =>
            {
                var cur = Interlocked.Increment(ref providerActive);
                if (cur > providerMaxConc) Interlocked.Exchange(ref providerMaxConc, cur);
                var n = Interlocked.Increment(ref providerCalls);
                if (n == 1)
                {
                    providerEntered.Set();
                    providerRelease.Wait(TimeSpan.FromSeconds(5));
                }
                Interlocked.Decrement(ref providerActive);
            };

            var slowTickTask = Task.Run(() => provider.OnPublishTimerTick());
            if (!providerEntered.Wait(TimeSpan.FromSeconds(5)))
                return (false, "MediaSessionProvider.OnPublishTimerTick 未触发 ActivityChanged");

            // 定时器重入直接跳过，直调 PublishFromCache 合并挂起
            await Task.Run(() => provider.OnPublishTimerTick()).WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Run(() => provider.PublishFromCache()).WaitAsync(TimeSpan.FromSeconds(2));
            var callsWhileBlocked = Volatile.Read(ref providerCalls);

            providerRelease.Set();
            await slowTickTask.WaitAsync(TimeSpan.FromSeconds(2));
            var callsAfterUnblock = Volatile.Read(ref providerCalls);

            // 释放后下一次定时器 tick 正常执行
            provider.OnPublishTimerTick();
            var callsAfterFollowupTick = Volatile.Read(ref providerCalls);

            var instanceOk = callsWhileBlocked == 1
                && callsAfterUnblock == 2
                && callsAfterFollowupTick == 3
                && Volatile.Read(ref providerMaxConc) == 1;
            return (instanceOk,
                $"pure=ok, blocked={callsWhileBlocked}, unblocked={callsAfterUnblock}, followup={callsAfterFollowupTick}, maxConc={providerMaxConc}");
        }
        finally
        {
            providerRelease.Set();
            provider?.Stop();
            MediaSessionProvider.DebugLyricState = prevLyricState;
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    private static async Task<(bool Ok, string Detail)> RunRecentWriteGenerationBarrierTestAsync()
    {
        var tempDir1 = Path.Combine(Path.GetTempPath(), $"shima-recent-gen1-{Guid.NewGuid():N}");
        var tempDir2 = Path.Combine(Path.GetTempPath(), $"shima-recent-gen2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir1);
        Directory.CreateDirectory(tempDir2);

        MediaSessionProvider? provider1 = null;
        MediaSessionProvider? provider2 = null;
        MediaSessionProvider? reopened = null;
        using var entered1 = new ManualResetEventSlim(false);
        using var release1 = new ManualResetEventSlim(false);
        using var entered2 = new ManualResetEventSlim(false);
        using var release2 = new ManualResetEventSlim(false);

        try
        {
            var enqueue = typeof(MediaSessionProvider).GetMethod(
                "EnqueueRecentStoreWrite",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (enqueue is null)
                return (false, "未找到 EnqueueRecentStoreWrite 私有方法（或存在重载歧义）");

            // 场景 1：先写入一条历史，再入队阻塞超过 500ms 的旧写任务与排队中的同代际任务，随后调用 TryClearRecentMedia()
            var store1 = new RecentMediaStore(tempDir1);
            store1.RecordTrack("INITIAL_BEFORE_CLEAR", "Initial Artist", null, "Spotify.exe");
            provider1 = new MediaSessionProvider(store1);

            enqueue.Invoke(provider1,
            [
                (Action)(() =>
                {
                    entered1.Set();
                    if (!release1.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("测试 release1 等待超时");
                    store1.RecordTrack("STALE_INFLIGHT_TRACK", "Stale Artist", null, "Spotify.exe");
                })
            ]);
            enqueue.Invoke(provider1,
            [
                (Action)(() => store1.RecordTrack("STALE_QUEUED_TRACK", "Stale Artist", null, "Spotify.exe"))
            ]);

            if (!entered1.Wait(TimeSpan.FromSeconds(5)))
                return (false, "场景1阻塞写任务未及时进入执行");

            var epochBeforeClear = store1.CurrentWriteEpoch;
            var sw = Stopwatch.StartNew();
            var cleared = provider1.TryClearRecentMedia();
            sw.Stop();
            var epochSteps = store1.CurrentWriteEpoch - epochBeforeClear;
            var afterClearCount = store1.Count;

            // 跨越旧 500ms 等待窗口后再放行旧任务并等待队列排空
            await Task.Delay(550);
            release1.Set();
            await provider1.FlushRecentWritesForTestAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var afterDrainCount = store1.Count;

            var reloaded = new RecentMediaStore(tempDir1);
            reloaded.Load();
            var diskAfterDrainCount = reloaded.Count;

            // 清空之后的新一代正常写入仍须正常落盘
            enqueue.Invoke(provider1,
            [
                (Action)(() => store1.RecordTrack("FRESH_AFTER_CLEAR", "Fresh Artist", null, "Spotify.exe"))
            ]);
            await provider1.FlushRecentWritesForTestAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var afterFreshItems = store1.GetItems();

            // 场景 2：停止只关闭当前写入口，旧队列继续排空。立刻重开也不能让新曲抢在前面落盘。
            var store2 = new RecentMediaStore(tempDir2);
            provider2 = new MediaSessionProvider(store2);
            enqueue.Invoke(provider2,
            [
                (Action)(() =>
                {
                    entered2.Set();
                    if (!release2.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("测试 release2 等待超时");
                    store2.RecordTrack("ACCEPTED_BEFORE_STOP", "Artist", null, "Spotify.exe");
                })
            ]);

            if (!entered2.Wait(TimeSpan.FromSeconds(5)))
                return (false, "场景2阻塞写任务未及时进入执行");

            var stop = Stopwatch.StartNew();
            provider2.Stop();
            stop.Stop();
            enqueue.Invoke(provider2, [(Action)(() => store2.RecordTrack("REJECT_AFTER_STOP", "Artist", null, "Spotify.exe"))]);
            reopened = new MediaSessionProvider(store2);
            enqueue.Invoke(reopened, [(Action)(() => store2.RecordTrack("NEW_AFTER_REOPEN", "Artist", null, "Spotify.exe"))]);
            var ordered = !reopened.FlushRecentWritesForTestAsync().IsCompleted && store2.Count == 0;
            release2.Set();
            reopened.StopForShutdown();
            var afterShutdown = new RecentMediaStore(tempDir2);
            afterShutdown.Load();
            var titles = afterShutdown.Items.Select(item => item.Title).ToArray();

            var ok = cleared
                && epochSteps == 1
                && sw.ElapsedMilliseconds < 1500
                && afterClearCount == 0
                && afterDrainCount == 0
                && diskAfterDrainCount == 0
                && afterFreshItems.Count == 1
                && afterFreshItems[0].Title == "FRESH_AFTER_CLEAR"
                && stop.ElapsedMilliseconds < 1000 && ordered
                && titles.SequenceEqual(["NEW_AFTER_REOPEN", "ACCEPTED_BEFORE_STOP"]);

            return (ok,
                $"cleared={cleared}, epochs={epochSteps}, clearMs={sw.ElapsedMilliseconds}, afterClear={afterClearCount}, " +
                $"afterDrain={afterDrainCount}, disk={diskAfterDrainCount}, fresh={afterFreshItems.Count}, " +
                $"stopMs={stop.ElapsedMilliseconds}, ordered={ordered}, shutdown={string.Join(",", titles)}");
        }
        finally
        {
            release1.Set();
            release2.Set();
            provider1?.Stop();
            provider2?.Stop();
            reopened?.Stop();
            try
            {
                if (Directory.Exists(tempDir1)) Directory.Delete(tempDir1, recursive: true);
                if (Directory.Exists(tempDir2)) Directory.Delete(tempDir2, recursive: true);
            }
            catch { }
        }
    }

    private static async Task<(bool Ok, string Detail)> RunArtworkBytesOwnershipAndClearNoBackfillTestAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"islandx-art-own-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        MediaSessionProvider? provider = null;
        try
        {
            var stride = 16 * 4;
            var pixels = new byte[stride * 16];
            for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 0x33; pixels[i + 1] = 0x66; pixels[i + 2] = 0xCC; pixels[i + 3] = 0xFF; }
            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(16, 16, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, stride);
            bmp.Freeze();
            byte[] pngBytes;
            using (var ms = new MemoryStream())
            {
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                enc.Save(ms);
                pngBytes = ms.ToArray();
            }

            var store = new RecentMediaStore(tempDir);
            provider = new MediaSessionProvider(store);

            // 1) 播放态提交带封面 -> 立刻释放 _cachedArtworkBytes，保留 UI 图，且写队列收到封面；后续补齐艺人保留磁盘封面
            provider.CommitTrackForTest("PlayingTrack", "", "Spotify.exe", isPlaying: true, artworkBytes: pngBytes, artworkImage: bmp, accent: System.Windows.Media.Colors.Coral);
            var releasedOnPlay = !provider.HasCachedArtworkBytesForTest && provider.HasCachedArtworkImageForTest;
            await provider.FlushRecentWritesForTestAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var artPathInitial = store.GetItems().FirstOrDefault()?.ArtworkPath;
            provider.CommitTrackForTest("PlayingTrack", "ArtistFill", "Spotify.exe", isPlaying: true, artworkBytes: null, artworkImage: bmp, accent: System.Windows.Media.Colors.Coral);
            await provider.FlushRecentWritesForTestAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var artistMergedPreservesArt = store.Count == 1
                && store.GetItems()[0].Artist == "ArtistFill"
                && !string.IsNullOrEmpty(artPathInitial)
                && store.GetItems()[0].ArtworkPath == artPathInitial
                && File.Exists(artPathInitial)
                && !provider.HasCachedArtworkBytesForTest;

            // 2) 清空历史 -> 不留字节、store==0、后续续播 tick 与晚到封面绝不回填；换新歌后恢复记录
            var cleared = provider.TryClearRecentTracks();
            provider.SimulateResumeTickForTest();
            provider.SimulateLateArtworkForTest(pngBytes, bmp, System.Windows.Media.Colors.Gold);
            await provider.FlushRecentWritesForTestAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var noBackfillAfterClear = cleared && store.Count == 0 && !provider.HasCachedArtworkBytesForTest;

            // 3) 暂停态切新歌 -> 暂存 _cachedArtworkBytes 等待续播；续播补记并立即释放字节
            provider.CommitTrackForTest("PausedTrack", "ArtistP", "Spotify.exe", isPlaying: false, artworkBytes: pngBytes, artworkImage: bmp, accent: System.Windows.Media.Colors.SteelBlue);
            var retainedWhilePaused = provider.HasCachedArtworkBytesForTest && store.Count == 0;
            provider.SimulateResumeTickForTest();
            var releasedOnResume = !provider.HasCachedArtworkBytesForTest;
            await provider.FlushRecentWritesForTestAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var recordedOnResumeWithArt = store.Count == 1
                && store.GetItems()[0].Title == "PausedTrack"
                && !string.IsNullOrEmpty(store.GetItems()[0].ArtworkPath)
                && File.Exists(store.GetItems()[0].ArtworkPath);

            // 4) 忽略浏览器源开启时，即使暂停态也不保留 _cachedArtworkBytes
            provider.SetIgnoreBrowserMedia(true);
            provider.CommitTrackForTest("BrowserVideo", "Channel", "Chrome.exe", isPlaying: false, artworkBytes: pngBytes, artworkImage: bmp, accent: System.Windows.Media.Colors.Red);
            var browserNeverRetains = !provider.HasCachedArtworkBytesForTest;

            var ok = releasedOnPlay && artistMergedPreservesArt && noBackfillAfterClear
                && retainedWhilePaused && releasedOnResume && recordedOnResumeWithArt && browserNeverRetains;
            return (ok,
                $"relPlay={releasedOnPlay}, mergeArt={artistMergedPreservesArt}, noBackfill={noBackfillAfterClear}, " +
                $"retPaused={retainedWhilePaused}, relResume={releasedOnResume}, recResume={recordedOnResumeWithArt}, browser={browserNeverRetains}");
        }
        finally
        {
            provider?.Stop();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class GateTestState
    {
        public int Gate;
        public int Pending;
        public bool Aborted;
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder, Task? gate = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (gate is not null) await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return responder(request);
        }
    }

    private sealed class DelegateProvider(string id, Func<Task> onStart) : IIslandProvider
    {
        public string Id { get; } = id;
        public event Action<IslandActivity?>? ActivityChanged { add { } remove { } }
        public Task StartAsync() => onStart();
        public void Stop() { }
    }
}
