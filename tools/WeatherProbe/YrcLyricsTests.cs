using System.Net;
using System.Net.Http;
using System.Text;
using Shima.Core;

namespace WeatherProbe;

public static class YrcLyricsTests
{
    public static bool Run()
    {
        Console.WriteLine("=== YRC 逐字歌词解析、NextLineTime 与源选择专项回归自检 ===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ---- 1. ParseYrc：字级标签剥离、JSON 头与制作人员行过滤、空行跳过、普通括号保留 ----
        var rawYrc = """
            {"t":0,"c":[{"tx":"作词: "},{"tx":"方文山"}]}
            {"t":1000,"c":[{"tx":"作曲: "},{"tx":"周杰伦"}]}
            [1200,1500](1200,400,0)作(1600,400,0)词(2000,300,0)：(2300,400,0)方文山
            [2800,1000](2800,1000,0)合声编写：某某
            [3900,800](3900,800,0)Mixed by : John
            [4800,500]
            [5500,600](5500,300,0)   (5800,300,0)  
            [10000,3200](10000,400,0)故(10400,400,0)事(10800,300,0)的(11100,500,0)小(11600,800,0)黄(12400,800,0)花
            [14000,2500](14000,500,0)When (14500,400,0)the (14900,600,0)night (15500,500,0)falls (16000,500,0)(oh yeah)
            """;
        var parsedBasic = Lyrics.ParseYrc(rawYrc);
        Check("ParseYrc 剥离字级标签、过滤 JSON 头/制作行/空行、保留正文括号并追加尾奏清屏",
            parsedBasic.Length == 3
            && parsedBasic[0] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "故事的小黄花", null)
            && parsedBasic[1] == new LyricLine(TimeSpan.FromMilliseconds(14_000), "When the night falls (oh yeah)", null)
            && parsedBasic[2] == new LyricLine(TimeSpan.FromMilliseconds(18_000), "", null),
            FormatLines(parsedBasic));

        // ---- 2. ytlrc 精确匹配、优先于 fallbackTlyric（不混用）、占位符 '-' 防借词 ----
        var yrcBilingual = """
            [10000,2000](10000,1000,0)First (11000,1000,0)line
            [12300,2000](12300,1000,0)Hey (13300,1000,0)hey
            [14500,2000](14500,1000,0)Second (15500,1000,0)line
            """;
        var ytlrcExact = """
            [00:10.000]第一句（逐字译文）
            [00:12.300]-
            [00:14.500]第二句（逐字译文）
            """;
        var tlyricLegacy = """
            [00:10.000]第一句（旧译文）
            [00:12.300]旧译文不该混入
            [00:14.500]第二句（旧译文）
            """;
        var parsedYtlrc = Lyrics.ParseYrc(yrcBilingual, ytlrcExact, tlyricLegacy);
        Check("ParseYrc 优先采用 ytlrc 且有译文时不混入 fallbackTlyric，占位符 '-' 不借用译文",
            parsedYtlrc.Length == 4
            && parsedYtlrc[0] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "First line", "第一句（逐字译文）")
            && parsedYtlrc[1] == new LyricLine(TimeSpan.FromMilliseconds(12_300), "Hey hey", null)
            && parsedYtlrc[2] == new LyricLine(TimeSpan.FromMilliseconds(14_500), "Second line", "第二句（逐字译文）")
            && parsedYtlrc[3] == new LyricLine(TimeSpan.FromMilliseconds(18_000), "", null),
            FormatLines(parsedYtlrc));

        // ---- 3. ytlrc 缺失 / 纯空白 / 无有效译文时回退到 fallbackTlyric ----
        var fallbackCases = new string?[]
        {
            null,
            "   \r\n\t",
            "[by:uploader]\n{\"t\":0,\"c\":[{\"tx\":\"meta\"}]}",
            "[00:10.000]-\n[00:14.500]   ",
        };
        var allFallbackOk = true;
        var fallbackDetail = "";
        for (var i = 0; i < fallbackCases.Length; i++)
        {
            var fb = Lyrics.ParseYrc(yrcBilingual, fallbackCases[i], tlyricLegacy);
            var ok = fb.Length == 4
                && fb[0].Translation == "第一句（旧译文）"
                && fb[1].Translation == "旧译文不该混入"
                && fb[2].Translation == "第二句（旧译文）";
            if (!ok)
            {
                allFallbackOk = false;
                fallbackDetail = $"case[{i}] => {FormatLines(fb)}";
                break;
            }
        }
        Check("ParseYrc 在 ytlrc 为 null/空白/仅元数据/全占位时回退到 fallbackTlyric",
            allFallbackOk, fallbackDetail);

        // ---- 4. [offset:+/-ms] 支持、贴零保护及译文继承偏移 ----
        var yrcPosOffset = """
            [offset:600]
            [400,2000](400,2000,0)Clamped
            [10600,2000](10600,2000,0)Shifted
            """;
        var ytlrcNoOffset = "[00:10.600]随偏移对齐";
        var parsedPosOffset = Lyrics.ParseYrc(yrcPosOffset, ytlrcNoOffset);
        var parsedNegOffset = Lyrics.ParseYrc("[offset:-350]\n[10000,1000](10000,1000,0)Delayed");
        Check("ParseYrc 支持正负 [offset] 偏移、零点钳位与译文继承偏移",
            parsedPosOffset.Length == 4
            && parsedPosOffset[0] == new LyricLine(TimeSpan.Zero, "Clamped", null)
            && parsedPosOffset[1] == new LyricLine(TimeSpan.FromMilliseconds(2_000), "", null)
            && parsedPosOffset[2] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "Shifted", "随偏移对齐")
            && parsedPosOffset[3] == new LyricLine(TimeSpan.FromMilliseconds(13_500), "", null)
            && parsedNegOffset.Length == 2
            && parsedNegOffset[0] == new LyricLine(TimeSpan.FromMilliseconds(10_350), "Delayed", null)
            && parsedNegOffset[1] == new LyricLine(TimeSpan.FromMilliseconds(12_850), "", null),
            $"pos=[{FormatLines(parsedPosOffset)}], neg=[{FormatLines(parsedNegOffset)}]");

        // ---- 5. 间奏清屏边界（<5s 不插、==5s 插入、>5s 插入、重叠不插）、尾奏（+1.5s / dur=0 不插）与乱序排序 ----
        var yrcInterlude = """
            [20000,2000](20000,2000,0)Line3
            [10000,2000](10000,2000,0)Line1
            [16999,1000](16999,1000,0)Line2
            [27000,2000](27000,2000,0)Line4
            [37000,3000](37000,3000,0)Line5
            """;
        var parsedInterlude = Lyrics.ParseYrc(yrcInterlude);
        var parsedOverlap = Lyrics.ParseYrc("[10000,5000]A\n[12000,2000]B");
        var parsedZeroDur = Lyrics.ParseYrc("[10000,0](10000,0,0)NoDuration");
        Check("ParseYrc 乱序先排序；间奏 4999ms 不清屏、5000ms/8000ms 清屏、重叠不清屏；尾奏 dur>0 延后 1.5s、dur=0 不插",
            parsedInterlude.Length == 8
            && parsedInterlude[0] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "Line1")
            && parsedInterlude[1] == new LyricLine(TimeSpan.FromMilliseconds(16_999), "Line2")
            && parsedInterlude[2] == new LyricLine(TimeSpan.FromMilliseconds(20_000), "Line3")
            && parsedInterlude[3] == new LyricLine(TimeSpan.FromMilliseconds(22_000), "")
            && parsedInterlude[4] == new LyricLine(TimeSpan.FromMilliseconds(27_000), "Line4")
            && parsedInterlude[5] == new LyricLine(TimeSpan.FromMilliseconds(29_000), "")
            && parsedInterlude[6] == new LyricLine(TimeSpan.FromMilliseconds(37_000), "Line5")
            && parsedInterlude[7] == new LyricLine(TimeSpan.FromMilliseconds(41_500), "")
            && parsedOverlap.Length == 3
            && parsedOverlap[0] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "A")
            && parsedOverlap[1] == new LyricLine(TimeSpan.FromMilliseconds(12_000), "B")
            && parsedOverlap[2] == new LyricLine(TimeSpan.FromMilliseconds(16_500), "")
            && parsedZeroDur.Length == 1
            && parsedZeroDur[0] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "NoDuration"),
            $"interlude=[{FormatLines(parsedInterlude)}], overlap=[{FormatLines(parsedOverlap)}], zeroDur=[{FormatLines(parsedZeroDur)}]");

        // ---- 6. 负数/溢出时长与纯元数据 YRC 安全防护 ----
        var yrcMalformed = """
            [1000,-500](1000,500,0)NegativeDur
            [999999999999999999999,1000]OverflowStart
            [922337203685477,1000]ExceedsMaxSafeStart
            [1000,999999999999999999999](1000,500,0)HugeDurOverflow
            [2000,922337203685477](2000,500,0)AddOverflow
            [922337203085477,599000](0,0,0)OutroAddOverflow
            """;
        var parsedMalformed = Lyrics.ParseYrc(yrcMalformed);
        var parsedEmptyOnly = Lyrics.ParseYrc("""
            {"t":0,"c":[{"tx":"作词: 某人"}]}
            [0,1000](0,1000,0)作词：某人
            [2000,500]
            """);
        Check("ParseYrc 对负时长/溢出时间戳/尾奏加法溢出零崩溃，纯元数据与制作行返回空数组",
            parsedMalformed.Length == 3
            && parsedMalformed[0] == new LyricLine(TimeSpan.FromMilliseconds(1_000), "HugeDurOverflow")
            && parsedMalformed[1] == new LyricLine(TimeSpan.FromMilliseconds(2_000), "AddOverflow")
            && parsedMalformed[2] == new LyricLine(TimeSpan.FromTicks(922_337_203_085_477L * TimeSpan.TicksPerMillisecond), "OutroAddOverflow")
            && parsedEmptyOnly.Length == 0,
            $"malformed=[{FormatLines(parsedMalformed)}], emptyOnly={parsedEmptyOnly.Length}");

        // ---- 7. ParseBest：有有效 yrc 时优先 yrc+ytlrc/tlyric，否则回落到 lrc+tlyric ----
        var sampleYrc = "[10000,2000](10000,2000,0)YrcVocal";
        var sampleYtlrc = "[00:10.000]逐字译文";
        var sampleLrc = "[00:10.600]LrcVocal";
        var sampleTlyric = "[00:10.600]传统译文";
        var sampleTlyricNearYrc = "[00:10.200]传统近似译文";

        var bestYrc = Lyrics.ParseBest(sampleYrc, sampleYtlrc, sampleLrc, sampleTlyric);
        var bestYrcFallbackT = Lyrics.ParseBest(sampleYrc, null, sampleLrc, sampleTlyricNearYrc);
        var bestFallbackNull = Lyrics.ParseBest(null, null, sampleLrc, sampleTlyric);
        var bestFallbackCredits = Lyrics.ParseBest("{\"t\":0,\"c\":[{\"tx\":\"meta\"}]}\n[0,500]作词：某人", null, sampleLrc, sampleTlyric);
        var bestAllEmpty = Lyrics.ParseBest("", "", "", "");
        Check("ParseBest 优先采用有效 YRC（含 ytlrc 与 tlyric 回落），无有效 YRC 时无缝回落到 LRC",
            bestYrc.Length == 2
            && bestYrc[0] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "YrcVocal", "逐字译文")
            && bestYrcFallbackT.Length == 2
            && bestYrcFallbackT[0] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "YrcVocal", "传统近似译文")
            && bestFallbackNull.Length == 1
            && bestFallbackNull[0] == new LyricLine(TimeSpan.FromMilliseconds(10_600), "LrcVocal", "传统译文")
            && bestFallbackCredits.Length == 1
            && bestFallbackCredits[0] == new LyricLine(TimeSpan.FromMilliseconds(10_600), "LrcVocal", "传统译文")
            && bestAllEmpty.Length == 0,
            $"yrc=[{FormatLines(bestYrc)}], fbT=[{FormatLines(bestYrcFallbackT)}], fbNull=[{FormatLines(bestFallbackNull)}], fbCred=[{FormatLines(bestFallbackCredits)}]");

        // ---- 8. NextLineTime 二分查找边界用例 ----
        var emptyLines = Array.Empty<LyricLine>();
        var singleLine = new[] { new LyricLine(TimeSpan.FromSeconds(10), "Only") };
        var multiLines = new[]
        {
            new LyricLine(TimeSpan.FromSeconds(10), "L1"),
            new LyricLine(TimeSpan.FromSeconds(20), "L2"),
            new LyricLine(TimeSpan.FromSeconds(30), "L3"),
            new LyricLine(TimeSpan.FromSeconds(45), "L4"),
        };
        var dupLines = new[]
        {
            new LyricLine(TimeSpan.FromSeconds(10), "A1"),
            new LyricLine(TimeSpan.FromSeconds(10), "A2"),
            new LyricLine(TimeSpan.FromSeconds(10), "A3"),
            new LyricLine(TimeSpan.FromSeconds(20), "B1"),
            new LyricLine(TimeSpan.FromSeconds(20), "B2"),
            new LyricLine(TimeSpan.FromSeconds(30), "C1"),
        };
        var allDupLines = new[]
        {
            new LyricLine(TimeSpan.FromSeconds(10), "X1"),
            new LyricLine(TimeSpan.FromSeconds(10), "X2"),
            new LyricLine(TimeSpan.FromSeconds(10), "X3"),
        };

        var nextOk =
            Lyrics.NextLineTime(emptyLines, TimeSpan.Zero) is null
            && Lyrics.NextLineTime(singleLine, TimeSpan.FromMilliseconds(-200)) == TimeSpan.FromSeconds(10)
            && Lyrics.NextLineTime(singleLine, TimeSpan.FromSeconds(9.999)) == TimeSpan.FromSeconds(10)
            && Lyrics.NextLineTime(singleLine, TimeSpan.FromSeconds(10)) is null
            && Lyrics.NextLineTime(singleLine, TimeSpan.FromSeconds(15)) is null
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(-1)) == TimeSpan.FromSeconds(10)
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(5)) == TimeSpan.FromSeconds(10)
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(10)) == TimeSpan.FromSeconds(20)
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(10.001)) == TimeSpan.FromSeconds(20)
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(19.999)) == TimeSpan.FromSeconds(20)
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(20)) == TimeSpan.FromSeconds(30)
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(30)) == TimeSpan.FromSeconds(45)
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(44.999)) == TimeSpan.FromSeconds(45)
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(45)) is null
            && Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(99)) is null
            && Lyrics.NextLineTime(dupLines, TimeSpan.FromSeconds(9.999)) == TimeSpan.FromSeconds(10)
            && Lyrics.NextLineTime(dupLines, TimeSpan.FromSeconds(10)) == TimeSpan.FromSeconds(20)
            && Lyrics.NextLineTime(dupLines, TimeSpan.FromSeconds(19.999)) == TimeSpan.FromSeconds(20)
            && Lyrics.NextLineTime(dupLines, TimeSpan.FromSeconds(20)) == TimeSpan.FromSeconds(30)
            && Lyrics.NextLineTime(dupLines, TimeSpan.FromSeconds(30)) is null
            && Lyrics.NextLineTime(allDupLines, TimeSpan.FromSeconds(9)) == TimeSpan.FromSeconds(10)
            && Lyrics.NextLineTime(allDupLines, TimeSpan.FromSeconds(10)) is null;
        Check("NextLineTime 覆盖空数组、单行、负位置、首行前、精确命中推进严格下一行、行间、重复时间戳与末行后",
            nextOk,
            $"single@10={Lyrics.NextLineTime(singleLine, TimeSpan.FromSeconds(10))}, "
            + $"multi@10={Lyrics.NextLineTime(multiLines, TimeSpan.FromSeconds(10))}, "
            + $"dup@10={Lyrics.NextLineTime(dupLines, TimeSpan.FromSeconds(10))}, "
            + $"dup@20={Lyrics.NextLineTime(dupLines, TimeSpan.FromSeconds(20))}");

        // 串联检查：NextLineTime 与 LineAt / Present 沿 ParseYrc 间奏与尾奏推进
        var timeline = Lyrics.ParseYrc("[10000,2000](10000,2000,0)First\n[20000,2000](20000,2000,0)Second");
        var t1 = Lyrics.NextLineTime(timeline, TimeSpan.FromSeconds(0));
        var t2 = t1 is { } v1 ? Lyrics.NextLineTime(timeline, v1) : null;
        var t3 = t2 is { } v2 ? Lyrics.NextLineTime(timeline, v2) : null;
        var t4 = t3 is { } v3 ? Lyrics.NextLineTime(timeline, v3) : null;
        var t5 = t4 is { } v4 ? Lyrics.NextLineTime(timeline, v4) : null;
        Check("NextLineTime 串联 ParseYrc 可按序命中开唱 → 间奏清屏 → 下一句 → 尾奏清屏 → null",
            t1 is { } s1 && s1 == TimeSpan.FromSeconds(10)
            && Lyrics.Present(Lyrics.LineAt(timeline, s1), LyricTranslationMode.OriginalOnly) == ("First", null)
            && t2 is { } s2 && s2 == TimeSpan.FromSeconds(12)
            && Lyrics.Present(Lyrics.LineAt(timeline, s2), LyricTranslationMode.OriginalOnly) == (null, null)
            && t3 is { } s3 && s3 == TimeSpan.FromSeconds(20)
            && Lyrics.Present(Lyrics.LineAt(timeline, s3), LyricTranslationMode.OriginalOnly) == ("Second", null)
            && t4 is { } s4 && s4 == TimeSpan.FromMilliseconds(23_500)
            && Lyrics.Present(Lyrics.LineAt(timeline, s4), LyricTranslationMode.OriginalOnly) == (null, null)
            && t5 is null,
            $"t1={t1}, t2={t2}, t3={t3}, t4={t4}, t5={t5}");

        // ---- 9. LyricsService Mock HTTP 测试：查询参数 lv=-1&tv=-1&yv=-1&ytv=-1 与 yrc/lrc 优先级 ----
        var (httpOk, httpDetail) = RunLyricsServiceYrcHttpTestsAsync().GetAwaiter().GetResult();
        Check("LyricsService 请求参数带 lv=-1&tv=-1&yv=-1&ytv=-1，优先采用 yrc+ytlrc 并在缺失或无效时回落到 lrc+tlyric",
            httpOk, httpDetail);

        // ---- 10. 回归（LP-01/05/06/07/10/11a/b）：MAD 拒配不回退、LRC 锚定标签、译文同刻占位、重叠杜绝早清、YRC 仅制作行与 BOM/词边界 ----
        {
            // LP-01: >=5 锚点且 MAD=500ms 拒配 -> 绝不回退原始 ±500ms 拼接（返回无译文 YRC）
            var madYrc = """
                [9500,2000](9500,2000,0)Line One
                [19500,2000](19500,2000,0)Line Two
                [30000,2000](30000,2000,0)Line Three
                [40500,2000](40500,2000,0)Line Four
                [50500,2000](50500,2000,0)Line Five
                """;
            var madLrc = """
                [00:10.000]Line One
                [00:20.000]Line Two
                [00:30.000]Line Three
                [00:40.000]Line Four
                [00:50.000]Line Five
                """;
            var madTlyric = """
                [00:10.000]漂移译文一
                [00:20.000]漂移译文二
                [00:30.000]漂移译文三
                [00:40.000]漂移译文四
                [00:50.000]漂移译文五
                """;
            var madRes = Lyrics.ParseYrcAligned(madYrc, null, madLrc, madTlyric);
            var lp01Ok = madRes.Length >= 5 && madRes.All(static l => l.Translation is null);

            // LP-05: 行尾结束标签、行内逐字标签与歌词中 [03:00] 字面量均不吞掉正文
            var lrcInline = """
                [00:10.00]Hello world[00:14.00]
                [00:20.00]Hello [00:21.00]beautiful [00:22.00]world
                [00:30.00]Meet me at [03:00] tonight
                """;
            var lp05Lines = Lyrics.Parse(lrcInline);
            var lp05Ok = lp05Lines.Length == 3
                && lp05Lines[0] == new LyricLine(TimeSpan.FromSeconds(10), "Hello world")
                && lp05Lines[1] == new LyricLine(TimeSpan.FromSeconds(20), "Hello beautiful world")
                && lp05Lines[2] == new LyricLine(TimeSpan.FromSeconds(30), "Meet me at [03:00] tonight");

            // LP-06: 译文同时间戳含 "-" 占位与真实译文时，从左侧逼近（9.95s < 10.00s）不丢译文；同时间戳原文稳定保序
            var lp06Lrc = "[00:05.00]First\n[00:09.95]Second\n[00:20.00]DupA\n[00:20.00]DupB\n";
            var lp06Trans = "[00:05.00]第一\n[00:10.00]-\n[00:10.00]第二\n";
            var lp06Lines = Lyrics.Parse(lp06Lrc, lp06Trans);
            var lp06Ok = lp06Lines.Length == 4
                && lp06Lines[1].Translation == "第二"
                && lp06Lines[2].Text == "DupA"
                && lp06Lines[3].Text == "DupB";

            // LP-07 (YRC): 重叠对唱 vocal[0]=(10s..30s) + vocal[1]=(12s..15s) + vocal[2]=(28s..32s) 不在 15s 插入早清屏空行
            var duetYrc = """
                [10000,20000](10000,20000,0)Lead long vocal
                [12000,3000](12000,3000,0)Short harmony
                [28000,4000](28000,4000,0)Next line
                """;
            var duetParsed = Lyrics.ParseYrc(duetYrc);
            var lp07YrcOk = duetParsed.Length == 4
                && duetParsed[0].Text == "Lead long vocal"
                && duetParsed[1].Text == "Short harmony"
                && duetParsed[2].Text == "Next line"
                && duetParsed[3] == new LyricLine(TimeSpan.FromMilliseconds(33_500), "");

            // LP-10: YRC 带字级标签的仅制作人行被准确识别
            var yrcCredits = "[0,2000](0,500,0)作(500,500,0)词(1000,500,0):某人\n[2000,2000](2000,1000,0)作曲：(3000,1000,0)某人\n";
            var lp10Ok = Lyrics.HasCreditsOnlyLyrics(yrcCredits)
                && !Lyrics.HasCreditsOnlyLyrics(yrcCredits + "[5000,2000](5000,2000,0)真实歌词\n");

            // LP-11a/b: UTF-8 BOM + [offset:500] 生效；OP/SP 词边界不误伤 Ophelia:/Space:/Open:
            var bomLrc = "\uFEFF[offset:500]\n[00:10.00]OP: Sony\n[00:11.00]SP: Warner\n[00:12.00]Ophelia: hear me\n[00:14.00]Space: oddity\n[00:16.00]Open: the door\n";
            var lp11Lines = Lyrics.Parse(bomLrc);
            var lp11Ok = lp11Lines.Length == 3
                && lp11Lines[0] == new LyricLine(TimeSpan.FromMilliseconds(11_500), "Ophelia: hear me")
                && lp11Lines[1] == new LyricLine(TimeSpan.FromMilliseconds(13_500), "Space: oddity")
                && lp11Lines[2] == new LyricLine(TimeSpan.FromMilliseconds(15_500), "Open: the door");

            Check("解析器回归（LP-01/05/06/07/10/11a/b）：MAD 拒配拦截、行首锚定、同刻译文、重叠对唱、YRC 制作行与 BOM/词边界",
                lp01Ok && lp05Ok && lp06Ok && lp07YrcOk && lp10Ok && lp11Ok,
                $"lp01={lp01Ok}, lp05={lp05Ok} [{FormatLines(lp05Lines)}], lp06={lp06Ok}, lp07={lp07YrcOk} [{FormatLines(duetParsed)}], lp10={lp10Ok}, lp11={lp11Ok} [{FormatLines(lp11Lines)}]");
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static async Task<(bool Ok, string Detail)> RunLyricsServiceYrcHttpTestsAsync()
    {
        var requestedUrls = new List<string>();
        var gate = new object();

        using var handler = new MockHttpHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? "";
            lock (gate) requestedUrls.Add(url);

            if (url.Contains("id=20001&", StringComparison.Ordinal))
            {
                return Json("""
                    {
                      "code": 200,
                      "yrc": { "lyric": "{\"t\":0,\"c\":[{\"tx\":\"作词: 某人\"}]}\n[10000,2000](10000,1000,0)Hello (11000,1000,0)world\n" },
                      "ytlrc": { "lyric": "[00:10.000]你好世界（逐字）\n" },
                      "lrc": { "lyric": "[00:10.800]Legacy line\n" },
                      "tlyric": { "lyric": "[00:10.800]旧译文\n" }
                    }
                    """);
            }

            if (url.Contains("id=20002&", StringComparison.Ordinal))
            {
                return Json("""
                    {
                      "code": 200,
                      "yrc": { "lyric": "[10000,2000](10000,2000,0)YrcOnlyTrack\n" },
                      "ytlrc": { "lyric": "" },
                      "lrc": { "lyric": "[00:10.700]OldLrc\n" },
                      "tlyric": { "lyric": "[00:10.200]回退旧译文\n" }
                    }
                    """);
            }

            if (url.Contains("id=20003&", StringComparison.Ordinal))
            {
                return Json("""
                    {
                      "code": 200,
                      "lrc": { "lyric": "[00:15.500]传统LRC行\n" },
                      "tlyric": { "lyric": "[00:15.500]传统译文\n" }
                    }
                    """);
            }

            if (url.Contains("id=20004&", StringComparison.Ordinal))
            {
                return Json("""
                    {
                      "code": 200,
                      "yrc": { "lyric": "{\"t\":0,\"c\":[{\"tx\":\"作词: 某人\"}]}\n[0,1000]作词：某人\n" },
                      "lrc": { "lyric": "[00:08.000]元数据YRC回退LRC\n" },
                      "tlyric": { "lyric": "" }
                    }
                    """);
            }

            return Json("""{"code":200}""");

            static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });

        using var svc = new LyricsService(handler)
        {
            EnableAmllTtml = false,
            EnableLrclib = false,
        };
        var timeout = TimeSpan.FromSeconds(3);

        async Task<LyricLine[]?> FetchTrackAsync(string title, string ncmId)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!svc.TryGet(title, "Artist", $"NCM-{ncmId}", out var lines, () => ready.TrySetResult()))
            {
                await ready.Task.WaitAsync(timeout).ConfigureAwait(false);
                svc.TryGet(title, "Artist", $"NCM-{ncmId}", out lines);
            }
            return lines;
        }

        var track1 = await FetchTrackAsync("Track1", "20001").ConfigureAwait(false);
        var track2 = await FetchTrackAsync("Track2", "20002").ConfigureAwait(false);
        var track3 = await FetchTrackAsync("Track3", "20003").ConfigureAwait(false);
        var track4 = await FetchTrackAsync("Track4", "20004").ConfigureAwait(false);

        List<string> snapshotUrls;
        lock (gate) snapshotUrls = [.. requestedUrls];

        var queryOk = snapshotUrls.Count == 4
            && snapshotUrls.All(static u =>
                u.Contains("/api/song/lyric?", StringComparison.Ordinal)
                && u.Contains("&lv=-1&tv=-1&yv=-1&ytv=-1", StringComparison.Ordinal)
                && !u.Contains("lv=1", StringComparison.Ordinal)
                && !u.Contains("kv=1", StringComparison.Ordinal));

        var track1Ok = track1 is { Length: 2 }
            && track1[0] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "Hello world", "你好世界（逐字）")
            && track1[1] == new LyricLine(TimeSpan.FromMilliseconds(13_500), "", null);

        var track2Ok = track2 is { Length: 2 }
            && track2[0] == new LyricLine(TimeSpan.FromMilliseconds(10_000), "YrcOnlyTrack", "回退旧译文")
            && track2[1] == new LyricLine(TimeSpan.FromMilliseconds(13_500), "", null);

        var track3Ok = track3 is { Length: 1 }
            && track3[0] == new LyricLine(TimeSpan.FromMilliseconds(15_500), "传统LRC行", "传统译文");

        var track4Ok = track4 is { Length: 1 }
            && track4[0] == new LyricLine(TimeSpan.FromMilliseconds(8_000), "元数据YRC回退LRC", null);

        return (queryOk && track1Ok && track2Ok && track3Ok && track4Ok,
            $"queryOk={queryOk} (urls=[{string.Join(" | ", snapshotUrls)}]), "
            + $"t1={track1Ok} [{FormatLines(track1)}], "
            + $"t2={track2Ok} [{FormatLines(track2)}], "
            + $"t3={track3Ok} [{FormatLines(track3)}], "
            + $"t4={track4Ok} [{FormatLines(track4)}]");
    }

    private static string FormatLines(LyricLine[]? lines)
        => lines is null
            ? "null"
            : string.Join(" | ", lines.Select(static x => $"{x.Time.TotalMilliseconds:F0}ms:{x.Text}/{x.Translation ?? "-"}"));

    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
