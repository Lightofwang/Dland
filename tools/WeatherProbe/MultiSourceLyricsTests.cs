using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Shima.Core;

namespace WeatherProbe;

public static class MultiSourceLyricsTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 多源单一主轴歌词引擎与跨源译文校核回归自检 ===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ---- 1. ParseTtml：逐字 span、x-translation、排除 x-roman/x-bg、多时间格式、制作行、间奏/尾奏 ----
        var sampleTtml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata">
              <body>
                <div xmlns="">
                  <p begin="00:01.000" end="00:03.000"><span>作词：方文山</span></p>
                  <p begin="00:04.000" end="00:05.000"><span>Mixed by : John</span></p>
                  <p begin="00:05.500" end="00:06.500"><span>   </span></p>
                  <p begin="00:17.292" end="00:21.042"><span begin="00:17.292" end="00:18.000">故</span><span begin="00:18.000" end="00:19.000">事</span><span begin="00:19.000" end="00:21.042">开始</span><span ttm:role="x-roman">gu shi kai shi</span><span ttm:role="x-bg"><span>(和声)</span><span ttm:role="x-translation">背景译文不应采信</span></span><span ttm:role="x-translation">Story begins</span></p>
                  <p begin="26.042s" end="28.000s"><span begin="26.042s" end="27.000s">Hello</span> <span begin="27.000s" end="28.000s">world</span><span ttm:role="x-translation">你好世界</span></p>
                  <p begin="32.999" end="35.000">No Interlude Before This</p>
                  <p begin="01:02:03.456" end="01:02:06.000">Final Hour Line</p>
                </div>
              </body>
            </tt>
            """;

        var parsedTtml = Lyrics.ParseTtml(sampleTtml);
        // 期望序列：
        // [0] 17292ms: 故事开始 / Story begins (end=21042ms, next=26042ms, gap=5000ms -> 插入清屏)
        // [1] 21042ms: "" (间奏清屏)
        // [2] 26042ms: Hello world / 你好世界 (end=28000ms, next=32999ms, gap=4999ms -> 不插清屏)
        // [3] 32999ms: No Interlude Before This (end=35000ms, next=3723456ms -> 插入清屏)
        // [4] 35000ms: "" (间奏清屏)
        // [5] 3723456ms: Final Hour Line (end=3726000ms -> 尾奏 +1500ms = 3727500ms)
        // [6] 3727500ms: "" (尾奏清屏)
        Check("ParseTtml 解析逐字 span、x-translation、跳过 x-roman/x-bg/制作行、支持多时间格式及间奏/尾奏清屏",
            parsedTtml.Length == 7
            && parsedTtml[0] == new LyricLine(TimeSpan.FromMilliseconds(17_292), "故事开始", "Story begins")
            && parsedTtml[1] == new LyricLine(TimeSpan.FromMilliseconds(21_042), "", null)
            && parsedTtml[2] == new LyricLine(TimeSpan.FromMilliseconds(26_042), "Hello world", "你好世界")
            && parsedTtml[3] == new LyricLine(TimeSpan.FromMilliseconds(32_999), "No Interlude Before This", null)
            && parsedTtml[4] == new LyricLine(TimeSpan.FromMilliseconds(35_000), "", null)
            && parsedTtml[5] == new LyricLine(TimeSpan.FromMilliseconds(3_723_456), "Final Hour Line", null)
            && parsedTtml[6] == new LyricLine(TimeSpan.FromMilliseconds(3_727_500), "", null),
            FormatLines(parsedTtml));

        // ---- 2. ParseTtml：畸形 XML 与 XXE DOCTYPE 严格拒绝（永不抛异常） ----
        var xxePayload = """
            <?xml version="1.0"?>
            <!DOCTYPE tt [
              <!ENTITY xxe SYSTEM "file:///C:/Windows/win.ini">
            ]>
            <tt><body><div><p begin="00:01.000" end="00:02.000">&xxe;</p></div></body></tt>
            """;
        var malformedXml = "<tt><body><p begin=\"00:01.000\">unclosed";
        var nonXmlJson = """{"code":200}""";
        var xxeRes = Lyrics.ParseTtml(xxePayload);
        var malformedRes = Lyrics.ParseTtml(malformedXml);
        var jsonRes = Lyrics.ParseTtml(nonXmlJson);
        var nullRes = Lyrics.ParseTtml(null);
        Check("ParseTtml 严格拒绝 XXE DOCTYPE、畸形 XML、非 XML 响应且不抛异常",
            xxeRes.Length == 0 && malformedRes.Length == 0 && jsonRes.Length == 0 && nullRes.Length == 0,
            $"xxe={xxeRes.Length}, malformed={malformedRes.Length}, json={jsonRes.Length}, null={nullRes.Length}");

        // ---- 3. AttachAlignedTranslations：1.2s 常偏移 + MAD=40ms 通过，严格保护主时间轴 ----
        // deltas (primary - reference) = [1160, 1200, 1240, 1160, 1200, 1240]
        // median = 1200ms, |d - median| = [0, 0, 40, 40, 40, 40] -> MAD = 40ms <= 300ms
        var primaryGood = new LyricLine[]
        {
            new(TimeSpan.FromMilliseconds(11_160), "Line One, yeah!"),
            new(TimeSpan.FromMilliseconds(21_200), "Line Two", "保留主源已有译文"),
            new(TimeSpan.FromMilliseconds(31_240), "Line Three"),
            new(TimeSpan.FromMilliseconds(35_000), ""),
            new(TimeSpan.FromMilliseconds(41_160), "Line Four"),
            new(TimeSpan.FromMilliseconds(51_200), "Line Five"),
            new(TimeSpan.FromMilliseconds(61_240), "Line Six"),
        };
        var refGood = new LyricLine[]
        {
            new(TimeSpan.FromMilliseconds(10_000), "line one yeah", "第一句"),
            new(TimeSpan.FromMilliseconds(20_000), "Line Two", "第二句（不应覆盖）"),
            new(TimeSpan.FromMilliseconds(30_000), "Line Three", "第三句"),
            new(TimeSpan.FromMilliseconds(40_000), "Line Four", "第四句"),
            new(TimeSpan.FromMilliseconds(50_000), "Line Five", "第五句"),
            new(TimeSpan.FromMilliseconds(60_000), "Line Six", "第六句"),
        };
        var alignedGood = Lyrics.AttachAlignedTranslations(primaryGood, refGood, out var attachedGood);
        var timestampsPreserved = alignedGood.Length == primaryGood.Length
            && Enumerable.Range(0, primaryGood.Length).All(i => alignedGood[i].Time == primaryGood[i].Time);
        Check("AttachAlignedTranslations 在 +1.2s 常偏移 / MAD=40ms 下通过门禁，补全译文且绝不改动主时间轴",
            attachedGood
            && timestampsPreserved
            && alignedGood[0].Translation == "第一句"
            && alignedGood[1].Translation == "保留主源已有译文"
            && alignedGood[2].Translation == "第三句"
            && alignedGood[3] == new LyricLine(TimeSpan.FromMilliseconds(35_000), "", null)
            && alignedGood[4].Translation == "第四句"
            && alignedGood[5].Translation == "第五句"
            && alignedGood[6].Translation == "第六句",
            $"attached={attachedGood}, tsOk={timestampsPreserved}, lines=[{FormatLines(alignedGood)}]");

        // ---- 4. AttachAlignedTranslations 门禁拒绝：MAD=500ms / <5 锚点 / >3s 偏移 ----
        // MAD=500ms: deltas = [-500, -500, 0, 500, 500] -> median=0, devs=[0, 500, 500, 500, 500] -> MAD=500 > 300
        var primaryHighMad = new LyricLine[]
        {
            new(TimeSpan.FromMilliseconds(9_500), "A1"),
            new(TimeSpan.FromMilliseconds(19_500), "A2"),
            new(TimeSpan.FromMilliseconds(30_000), "A3"),
            new(TimeSpan.FromMilliseconds(40_500), "A4"),
            new(TimeSpan.FromMilliseconds(50_500), "A5"),
        };
        var refBase5 = new LyricLine[]
        {
            new(TimeSpan.FromMilliseconds(10_000), "A1", "T1"),
            new(TimeSpan.FromMilliseconds(20_000), "A2", "T2"),
            new(TimeSpan.FromMilliseconds(30_000), "A3", "T3"),
            new(TimeSpan.FromMilliseconds(40_000), "A4", "T4"),
            new(TimeSpan.FromMilliseconds(50_000), "A5", "T5"),
        };
        var resHighMad = Lyrics.AttachAlignedTranslations(primaryHighMad, refBase5, out var attHighMad);

        // <5 锚点（仅 4 句匹配）
        var primaryFour = refBase5[..4].Select(static l => l with { Translation = null }).ToArray();
        var resFour = Lyrics.AttachAlignedTranslations(primaryFour, refBase5[..4], out var attFour);

        // >3s 偏移（3.5s）
        var primaryHugeShift = refBase5
            .Select(static l => new LyricLine(l.Time + TimeSpan.FromMilliseconds(3_500), l.Text))
            .ToArray();
        var resHugeShift = Lyrics.AttachAlignedTranslations(primaryHugeShift, refBase5, out var attHugeShift);

        Check("AttachAlignedTranslations 严格拦截 MAD=500ms、锚点<5 与偏移>3s（原样返回）",
            !attHighMad && ReferenceEquals(resHighMad, primaryHighMad)
            && !attFour && ReferenceEquals(resFour, primaryFour)
            && !attHugeShift && ReferenceEquals(resHugeShift, primaryHugeShift),
            $"highMad={attHighMad}, four={attFour}, hugeShift={attHugeShift}");

        // ---- 5. LyricsService Mock HTTP 多源路由与防护全量测试 ----
        var (svcOk, svcDetail) = RunLyricsServiceMultiSourceTestsAsync().GetAwaiter().GetResult();
        Check("LyricsService 多源路由：AMLL优先 / 404负缓存回落YRC / Spotify走LRCLIB+译文补全 / 时长与纯音乐拦截 / 429冷却 / 开关隔离",
            svcOk, svcDetail);

        // ---- 6. Wave 2.4a：FastHttp 共享惰性 Handler 与 LyricsService 惰性 HttpClient 隔离测试 ----
        var (httpOk, httpDetail) = RunLazySharedHttpPoolTestsAsync().GetAwaiter().GetResult();
        Check("Wave 2.4a：LyricsService 构造/销毁零 HttpClient，Dispose 跨实例不误伤 FastHttp 共享连接池，释放后拒绝新请求",
            httpOk, httpDetail);

        // ---- 7. 回归（LP-03 / LP-07 TTML）：重复副歌最近邻锚点、无译文哨兵、TTML 前置伴唱/对唱/韩文间距 ----
        {
            // LP-03a: 重复副歌中首句文本微差时，后续句仍按最小时间差配对（+200ms 而非 +2200ms 级联偏移）
            var primaryChorus = new LyricLine[]
            {
                new(TimeSpan.FromMilliseconds(10_200), "Oh never let you go"),
                new(TimeSpan.FromMilliseconds(12_200), "Never let you go"),
                new(TimeSpan.FromMilliseconds(14_200), "Never let you go"),
                new(TimeSpan.FromMilliseconds(16_200), "Never let you go"),
                new(TimeSpan.FromMilliseconds(20_200), "Unique bridge A"),
                new(TimeSpan.FromMilliseconds(24_200), "Unique bridge B"),
                new(TimeSpan.FromMilliseconds(28_200), "Unique bridge C"),
            };
            var refChorus = new LyricLine[]
            {
                new(TimeSpan.FromMilliseconds(10_000), "Never let you go", "副歌1"),
                new(TimeSpan.FromMilliseconds(12_000), "Never let you go", "副歌2"),
                new(TimeSpan.FromMilliseconds(14_000), "Never let you go", "副歌3"),
                new(TimeSpan.FromMilliseconds(16_000), "Never let you go", "副歌4"),
                new(TimeSpan.FromMilliseconds(20_000), "Unique bridge A", "桥段A"),
                new(TimeSpan.FromMilliseconds(24_000), "Unique bridge B", "桥段B"),
                new(TimeSpan.FromMilliseconds(28_000), "Unique bridge C", "桥段C"),
            };
            var alignedChorus = Lyrics.AttachAlignedTranslations(primaryChorus, refChorus, out var attachedChorus);
            var lp03AnchorOk = attachedChorus
                && alignedChorus[1].Translation == "副歌2"
                && alignedChorus[4].Translation == "桥段A"
                && alignedChorus[6].Translation == "桥段C";

            // LP-03b: 无译文/"-" 占位原文行作为空哨兵，防止 400ms 内的下一句译文被偷借
            var primarySentinel = new LyricLine[]
            {
                new(TimeSpan.FromMilliseconds(10_000), "Hey!"),
                new(TimeSpan.FromMilliseconds(10_400), "I love you"),
                new(TimeSpan.FromMilliseconds(20_000), "Anchor Two"),
                new(TimeSpan.FromMilliseconds(30_000), "Anchor Three"),
                new(TimeSpan.FromMilliseconds(40_000), "Anchor Four"),
                new(TimeSpan.FromMilliseconds(50_000), "Anchor Five"),
            };
            var refSentinel = new LyricLine[]
            {
                new(TimeSpan.FromMilliseconds(10_000), "Hey!", null),
                new(TimeSpan.FromMilliseconds(10_400), "I love you", "我爱你"),
                new(TimeSpan.FromMilliseconds(20_000), "Anchor Two", "锚二"),
                new(TimeSpan.FromMilliseconds(30_000), "Anchor Three", "锚三"),
                new(TimeSpan.FromMilliseconds(40_000), "Anchor Four", "锚四"),
                new(TimeSpan.FromMilliseconds(50_000), "Anchor Five", "锚五"),
            };
            var alignedSentinel = Lyrics.AttachAlignedTranslations(primarySentinel, refSentinel, out var attachedSentinel);
            var lp03SentinelOk = attachedSentinel
                && alignedSentinel[0].Translation is null
                && alignedSentinel[1].Translation == "我爱你";

            // LP-07 (TTML): 前置 x-bg 不提前触发主句、跳过 <p role="x-bg">、无 <p begin> 回退首 span、重叠对唱用 runningMaxEnd、韩文不插空格
            var ttmlReg = """
                <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata">
                  <body><div>
                    <p begin="00:05.000" end="00:08.000" ttm:role="x-bg"><span>(ignored bg p)</span></p>
                    <p begin="00:10.000" end="00:30.000"><span ttm:role="x-bg" begin="00:10.000" end="00:12.000">(yeah)</span><span begin="00:12.500" end="00:30.000">Lead long</span></p>
                    <p begin="00:14.000" end="00:16.000"><span begin="00:14.000" end="00:16.000">Short duet</span></p>
                    <p end="00:34.000"><span begin="00:31.000" end="00:32.500">사</span>
                      <span begin="00:32.500" end="00:34.000">랑</span></p>
                  </div></body>
                </tt>
                """;
            var parsedTtmlReg = Lyrics.ParseTtml(ttmlReg);
            var lp07TtmlOk = parsedTtmlReg.Length == 4
                && parsedTtmlReg[0] == new LyricLine(TimeSpan.FromMilliseconds(12_500), "Lead long")
                && parsedTtmlReg[1] == new LyricLine(TimeSpan.FromMilliseconds(14_000), "Short duet")
                && parsedTtmlReg[2] == new LyricLine(TimeSpan.FromMilliseconds(31_000), "사랑")
                && parsedTtmlReg[3] == new LyricLine(TimeSpan.FromMilliseconds(35_500), "");

            Check("跨源译文对齐与 TTML 回归（LP-03 / LP-07）：重复副歌最近邻、哨兵防偷借、前置 x-bg、对唱 runningMaxEnd 与韩文直连",
                lp03AnchorOk && lp03SentinelOk && lp07TtmlOk,
                $"anchor={lp03AnchorOk} [{FormatLines(alignedChorus)}], sentinel={lp03SentinelOk} [{FormatLines(alignedSentinel)}], ttml={lp07TtmlOk} [{FormatLines(parsedTtmlReg)}]");
        }

        // ---- 8. 回归（LP-02 / LP-04 / LP-09）：LRCLIB 纯音乐不被网易云人声覆盖、共享搜索取消不毒化缓存、A->B->A 重试、LRCLIB 400/HTML/缺时长 ----
        var (regOk, regDetail) = RunAuditHardeningRegressionsAsync().GetAwaiter().GetResult();
        Check("多源缓存与路由回归（LP-02 / LP-04 / LP-09）：LRCLIB 纯音乐硬保护、共享搜索取消零毒化、A→B→A 恢复与 400/HTML/缺时长分类",
            regOk, regDetail);

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static async Task<(bool Ok, string Detail)> RunAuditHardeningRegressionsAsync()
    {
        var timeout = TimeSpan.FromSeconds(3);

        // (1) LP-02: 非网易云播放器 LRCLIB 返回 instrumental:true 时，即使网易云有同名真人声也不得覆盖，也不发网易云请求
        {
            var ncmCalls = 0;
            using var handler = new MockHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.StartsWith("https://lrclib.net/api/get?", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"duration":212,"instrumental":true,"syncedLyrics":null}""", Encoding.UTF8, "application/json"),
                    };
                }
                if (url.Contains("music.163.com", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref ncmCalls);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"code":200,"result":{"songs":[{"id":1,"name":"Faded","artists":[{"name":"Alan Walker"}],"duration":212000}]}}""", Encoding.UTF8, "application/json"),
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var svc = new LyricsService(handler) { EnableAmllTtml = false, EnableLrclib = true };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!svc.TryGetWithSource("Faded (Instrumental)", "Alan Walker", null, "Spotify.exe", false, out var lines, out var src, () => ready.TrySetResult(), null, TimeSpan.FromSeconds(212)))
            {
                await ready.Task.WaitAsync(timeout).ConfigureAwait(false);
                svc.TryGetWithSource("Faded (Instrumental)", "Alan Walker", null, "Spotify.exe", false, out lines, out src, null, null, TimeSpan.FromSeconds(212));
            }
            if (ncmCalls != 0 || src != LyricSourceKind.Lrclib || lines is not [{ Text: var txt }] || !Lyrics.IsInstrumentalNotice(txt))
                return (false, $"(1) LP-02 LRCLIB instrumental guard failed: ncm={ncmCalls}, src={src}, lines=[{FormatLines(lines)}]");
        }

        // (2) LP-04a: Track A 搜词途中被切歌取消，共享 _idInFlight 的封面请求不得失败或写 null 负缓存；后续重切回 A 正常拉回歌词
        {
            var searchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var searchCalls = 0;
            using var handler = new AsyncMockHttpHandler(async (req, ct) =>
            {
                var url = req.RequestUri!.ToString();
                if (url.Contains("/api/search/get", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref searchCalls);
                    searchEntered.TrySetResult();
                    await releaseSearch.Task.WaitAsync(ct).ConfigureAwait(false);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"code":200,"result":{"songs":[{"id":5050,"name":"SharedTrack","artists":[{"name":"Singer"}],"duration":180000}]}}""", Encoding.UTF8, "application/json"),
                    };
                }
                if (url.Contains("/api/song/detail", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"code":200,"songs":[{"album":{"picUrl":"https://p1.music.126.net/ok.jpg"}}]}""", Encoding.UTF8, "application/json"),
                    };
                }
                if (url.Contains("/api/song/lyric?id=5050", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"code":200,"lrc":{"lyric":"[00:05.00]Shared OK"}}""", Encoding.UTF8, "application/json"),
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var svc = new LyricsService(handler) { EnableAmllTtml = false, EnableLrclib = false };
            svc.TryGetWithSource("SharedTrack", "Singer", null, "Spotify.exe", false, out _, out _, null, null, TimeSpan.FromSeconds(180));
            await searchEntered.Task.WaitAsync(timeout).ConfigureAwait(false);

            // 封面调用方加入同一个 _idInFlight
            var picTask = svc.FetchAlbumPicUrlAsync("SharedTrack", "Singer", null, null, TimeSpan.FromSeconds(180));
            // 此时切歌取消歌词请求，再迅速切回 A（LP-04b：取消中的旧 A 不应阻塞新 A 发起与回调）
            svc.CancelPendingLyricFetches();
            var readyBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.TryGetWithSource("SharedTrack", "Singer", null, "Spotify.exe", false, out _, out _, () => readyBack.TrySetResult(), null, TimeSpan.FromSeconds(180));

            releaseSearch.TrySetResult();
            var picUrl = await picTask.WaitAsync(timeout).ConfigureAwait(false);
            await readyBack.Task.WaitAsync(timeout).ConfigureAwait(false);
            var hitBack = svc.TryGetWithSource("SharedTrack", "Singer", null, "Spotify.exe", false, out var backLines, out _, null, null, TimeSpan.FromSeconds(180));

            if (picUrl != "https://p1.music.126.net/ok.jpg" || !hitBack || backLines is not [{ Text: "Shared OK" }] || searchCalls != 1)
                return (false, $"(2) LP-04 shared _idInFlight/ABA failed: pic={picUrl}, hit={hitBack}, lines=[{FormatLines(backLines)}], searchCalls={searchCalls}");
        }

        // (3) LP-09: LRCLIB 400 非瞬态不阻断纯音乐兜底；HTML 200 视作瞬态不永久毒化；缺 duration 字段被 ±3s 门禁拒收
        {
            var htmlAttempt = 0;
            using var handler = new MockHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.StartsWith("https://lrclib.net/api/get?", StringComparison.Ordinal))
                {
                    if (url.Contains("BadReqInst", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.BadRequest);
                    if (url.Contains("PortalHtml", StringComparison.Ordinal))
                    {
                        var n = Interlocked.Increment(ref htmlAttempt);
                        return n == 1
                            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>captive portal</html>", Encoding.UTF8, "text/html") }
                            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"duration":200,"instrumental":false,"syncedLyrics":"[00:08.00]PortalRecovered"}""", Encoding.UTF8, "application/json") };
                    }
                    if (url.Contains("MissingDur", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"instrumental":false,"syncedLyrics":"[00:05.00]NoDurShouldReject"}""", Encoding.UTF8, "application/json") };
                }
                if (url.Contains("/api/search/get", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"code":200,"result":{"songs":[]}}""", Encoding.UTF8, "application/json"),
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var svc = new LyricsService(handler) { EnableAmllTtml = false, EnableLrclib = true };

            // 400 Bad Request + 显式 Instrumental 标题 -> 非瞬态，合成纯音乐生效
            var r400 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.TryGetWithSource("BadReqInst (Instrumental)", "", null, "Spotify.exe", false, out _, out _, () => r400.TrySetResult(), null, TimeSpan.FromSeconds(180));
            await r400.Task.WaitAsync(timeout).ConfigureAwait(false);
            var hit400 = svc.TryGetWithSource("BadReqInst (Instrumental)", "", null, "Spotify.exe", false, out var lines400, out _, null, null, TimeSpan.FromSeconds(180));
            var ok400 = hit400 && lines400 is [{ Text: var t400 }] && Lyrics.IsInstrumentalNotice(t400);

            // Captive portal HTML 200 -> 视为瞬态错误，绝不写入 null 正式缓存
            var rHtml = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.TryGetWithSource("PortalHtml", "Art", null, "Spotify.exe", false, out _, out _, () => rHtml.TrySetResult(), null, TimeSpan.FromSeconds(200));
            await rHtml.Task.WaitAsync(timeout).ConfigureAwait(false);
            var cachedHtmlPoisoned = svc.TryGetWithSource("PortalHtml", "Art", null, "Spotify.exe", false, out _, out _, null, null, TimeSpan.FromSeconds(200));

            // 响应缺少 duration 字段（已知 playingDur=200s）-> 拒收
            var rNoDur = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.TryGetWithSource("MissingDur", "Art", null, "Spotify.exe", false, out _, out _, () => rNoDur.TrySetResult(), null, TimeSpan.FromSeconds(200));
            await rNoDur.Task.WaitAsync(timeout).ConfigureAwait(false);
            var hitNoDur = svc.TryGetWithSource("MissingDur", "Art", null, "Spotify.exe", false, out var linesNoDur, out _, null, null, TimeSpan.FromSeconds(200));
            var okNoDur = hitNoDur && linesNoDur is null;

            if (!ok400 || cachedHtmlPoisoned || !okNoDur)
                return (false, $"(3) LP-09 failed: ok400={ok400}, htmlPoisoned={cachedHtmlPoisoned}, okNoDur={okNoDur}");
        }

        return (true, "LP-02/LP-04/LP-09 regressions passed");
    }

    private sealed class AsyncMockHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    private static async Task<(bool Ok, string Detail)> RunLazySharedHttpPoolTestsAsync()
    {
        var hadDirectBefore = FastHttp.HasCreatedDirectHandlerForTest;
        var hadProxyBefore = FastHttp.HasCreatedProxyHandlerForTest;

        // 1) 构造并立即 Dispose：创建 0 个 HttpClient，也不触发 FastHttp 共享 handler 初始化
        int zeroCount;
        using (var idle = new LyricsService())
        {
            zeroCount = idle.CreatedClientCountForTest;
        }
        var noEagerHandlers = FastHttp.HasCreatedDirectHandlerForTest == hadDirectBefore
            && FastHttp.HasCreatedProxyHandlerForTest == hadProxyBefore;
        if (zeroCount != 0 || !noEagerHandlers)
            return (false, $"eager alloc: zeroCount={zeroCount}, noEagerHandlers={noEagerHandlers}");

        // 2) 创建 svcA 仅获取 direct，Dispose 后应抛 ObjectDisposedException 且不泄漏新 client
        var svcA = new LyricsService();
        var directA = svcA.GetDirectHttpForTest();
        var headersOk = directA.DefaultRequestHeaders.Contains("Referer")
            && directA.DefaultRequestHeaders.Contains("User-Agent");
        var countBeforeDispose = svcA.CreatedClientCountForTest;
        svcA.Dispose();
        svcA.Dispose(); // 幂等

        var threwDisposed = false;
        try
        {
            _ = svcA.GetDirectHttpForTest();
        }
        catch (ObjectDisposedException)
        {
            threwDisposed = true;
        }
        var countAfterDispose = svcA.CreatedClientCountForTest;
        if (!headersOk || countBeforeDispose != 1 || !threwDisposed || countAfterDispose != 1)
            return (false, $"dispose guard failed: headers={headersOk}, count={countBeforeDispose}->{countAfterDispose}, threw={threwDisposed}");

        // 3) 本地回环验证：svcA.Dispose() 不影响 svcB 复用 FastHttp 共享直连 SocketsHttpHandler
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            using var stream = socket.GetStream();
            var buf = new byte[1024];
            _ = await stream.ReadAsync(buf).ConfigureAwait(false);
            var respBytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
            await stream.WriteAsync(respBytes).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        });

        string body;
        using (var svcB = new LyricsService())
        {
            body = await svcB.GetDirectHttpForTest().GetStringAsync($"http://127.0.0.1:{port}/ping").ConfigureAwait(false);
        }
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        if (!string.Equals(body, "OK", StringComparison.Ordinal))
            return (false, $"loopback body mismatch: '{body}'");

        return (true, $"zeroCount={zeroCount}, count={countBeforeDispose}, threwDisposed={threwDisposed}, body={body}");
    }

    private static async Task<(bool Ok, string Detail)> RunLyricsServiceMultiSourceTestsAsync()
    {
        static async Task<(LyricLine[]? Lines, LyricSourceKind Source)> FetchWithSourceAsync(
            LyricsService svc,
            string title,
            string artist,
            string? genreTag,
            string? sourceAppId,
            bool wantTranslation,
            string? album = null,
            TimeSpan? duration = null)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!svc.TryGetWithSource(
                title, artist, genreTag, sourceAppId, wantTranslation,
                out var lines, out var source, () => ready.TrySetResult(), album, duration))
            {
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                svc.TryGetWithSource(
                    title, artist, genreTag, sourceAppId, wantTranslation,
                    out lines, out source, null, album, duration);
            }
            return (lines, source);
        }

        // (a) NCM 精确 ID 优先命中 AMLL TTML -> AmllTtml，绝不打 NetEase 或 LRCLIB
        {
            var urls = new List<string>();
            using var handler = new MockHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                lock (urls) urls.Add(url);

                if (url == "https://amll-ttml-db.gbclstudio.cn/ncm-lyrics/186016.ttml")
                {
                    return Text("""
                        <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata">
                          <body><div>
                            <p begin="00:10.000" end="00:13.000"><span>晴</span><span>天</span><span ttm:role="x-translation">Sunny</span></p>
                          </div></body>
                        </tt>
                        """, "application/xml");
                }

                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            });

            using var svc = new LyricsService(handler);
            var (lines, src) = await FetchWithSourceAsync(
                svc, "晴天", "周杰伦", "NCM-186016", "cloudmusic.exe", true).ConfigureAwait(false);

            var ok = src == LyricSourceKind.AmllTtml
                && lines is [{ Text: "晴天", Translation: "Sunny" }, { Text: "" }]
                && urls.Count == 1
                && urls[0].Contains("amll-ttml-db.gbclstudio.cn/ncm-lyrics/186016.ttml", StringComparison.Ordinal);
            if (!ok) return (false, $"(a) AMLL优先失败: src={src}, urls=[{string.Join(" | ", urls)}], lines=[{FormatLines(lines)}]");
        }

        // (b) AMLL 404 负缓存：首个镜像 404 立即止损回落 NCM YRC，不再打镜像 2/3，且同曲换标志不复查 AMLL；ClearLyricCache 后恢复探测
        {
            var amllCalls = 0;
            var ncmLyricCalls = 0;
            using var handler = new MockHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.Contains("/ncm-lyrics/20009.ttml", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref amllCalls);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                if (url.Contains("/api/song/lyric?id=20009", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref ncmLyricCalls);
                    return Json("""
                        {
                          "code": 200,
                          "yrc": { "lyric": "[10000,2000](10000,2000,0)YrcMaster\n" },
                          "ytlrc": { "lyric": "[00:10.000]逐字主源\n" }
                        }
                        """);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var svc = new LyricsService(handler);
            var (lines1, src1) = await FetchWithSourceAsync(
                svc, "SongYrc", "Artist", "NCM-20009", "cloudmusic.exe", wantTranslation: true).ConfigureAwait(false);
            // 改 wantTranslation 触发不同 cacheKey，验证 _amllNotFound 负缓存阻止再次请求 AMLL
            var (lines2, src2) = await FetchWithSourceAsync(
                svc, "SongYrc", "Artist", "NCM-20009", "cloudmusic.exe", wantTranslation: false).ConfigureAwait(false);
            var amllBeforeClear = Volatile.Read(ref amllCalls);

            // ClearLyricCache 清空 _amllNotFound 后会重新探测 AMLL
            svc.ClearLyricCache();
            var (_, src3) = await FetchWithSourceAsync(
                svc, "SongYrc", "Artist", "NCM-20009", "cloudmusic.exe", wantTranslation: true).ConfigureAwait(false);
            var amllAfterClear = Volatile.Read(ref amllCalls);

            var ok = src1 == LyricSourceKind.NetEaseYrc
                && src2 == LyricSourceKind.NetEaseYrc
                && src3 == LyricSourceKind.NetEaseYrc
                && lines1 is [{ Text: "YrcMaster", Translation: "逐字主源" }, { Text: "" }]
                && lines2 is [{ Text: "YrcMaster", Translation: "逐字主源" }, { Text: "" }]
                && amllBeforeClear == 1
                && amllAfterClear == 2
                && Volatile.Read(ref ncmLyricCalls) == 3;
            if (!ok)
                return (false, $"(b) AMLL 404负缓存失败: src={src1}/{src2}/{src3}, amll={amllBeforeClear}->{amllAfterClear}, ncm={ncmLyricCalls}");
        }

        // (c) Spotify 走 LRCLIB 主源；wantTranslation=false 不补全网易云；wantTranslation=true 自动交叉校核补全译文且保持主时间轴不变
        {
            var ncmCalls = 0;
            string? capturedLrclibUa = null;
            using var handler = new MockHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.StartsWith("https://lrclib.net/api/get?", StringComparison.Ordinal))
                {
                    capturedLrclibUa = req.Headers.UserAgent.ToString();
                    return Json("""
                        {
                          "id": 99,
                          "duration": 215.2,
                          "instrumental": false,
                          "syncedLyrics": "[00:11.160]Hello world one\n[00:21.200]Hello world two\n[00:31.240]Hello world three\n[00:41.160]Hello world four\n[00:51.200]Hello world five\n"
                        }
                        """);
                }
                if (url.Contains("/api/search/get", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref ncmCalls);
                    return Json("""
                        {
                          "code": 200,
                          "result": {
                            "songs": [
                              { "id": 55501, "name": "Foreign Song", "artists": [{ "name": "Band" }], "album": { "name": "AlbumX" }, "duration": 215000 }
                            ]
                          }
                        }
                        """);
                }
                if (url.Contains("/api/song/lyric?id=55501", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref ncmCalls);
                    return Json("""
                        {
                          "code": 200,
                          "lrc": { "lyric": "[00:10.000]Hello world one\n[00:20.000]Hello world two\n[00:30.000]Hello world three\n[00:40.000]Hello world four\n[00:50.000]Hello world five\n" },
                          "tlyric": { "lyric": "[00:10.000]你好一\n[00:20.000]你好二\n[00:30.000]你好三\n[00:40.000]你好四\n[00:50.000]你好五\n" }
                        }
                        """);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var svc = new LyricsService(handler);
            var dur = TimeSpan.FromSeconds(215);

            var (plainLines, plainSrc) = await FetchWithSourceAsync(
                svc, "Foreign Song", "Band", null, "Spotify.exe", wantTranslation: false, "AlbumX", dur).ConfigureAwait(false);
            var ncmAfterPlain = Volatile.Read(ref ncmCalls);

            var (trLines, trSrc) = await FetchWithSourceAsync(
                svc, "Foreign Song", "Band", null, "Spotify.exe", wantTranslation: true, "AlbumX", dur).ConfigureAwait(false);

            var ok = plainSrc == LyricSourceKind.Lrclib
                && ncmAfterPlain == 0
                && plainLines is { Length: 5 } && plainLines[0].Translation is null
                && trSrc == LyricSourceKind.LrclibWithNetEaseTranslation
                && trLines is { Length: 5 }
                && trLines[0] == new LyricLine(TimeSpan.FromMilliseconds(11_160), "Hello world one", "你好一")
                && trLines[4] == new LyricLine(TimeSpan.FromMilliseconds(51_200), "Hello world five", "你好五")
                && (capturedLrclibUa?.Contains("Shima/1.3", StringComparison.Ordinal) ?? false);
            if (!ok)
                return (false, $"(c) Spotify LRCLIB+译文补全失败: plain={plainSrc}(ncm={ncmAfterPlain}), tr={trSrc}, ua={capturedLrclibUa}, lines=[{FormatLines(trLines)}]");
        }

        // (d) LRCLIB 硬拦截：时长差 > 3s、instrumental:true、429 Retry-After 服务级冷却
        {
            var lrclibHits = 0;
            using var handler = new MockHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.StartsWith("https://lrclib.net/api/get?", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref lrclibHits);
                    if (url.Contains("BadDur", StringComparison.Ordinal))
                    {
                        return Json("""{"duration":210,"instrumental":false,"syncedLyrics":"[00:05.000]WrongVersion\n"}""");
                    }
                    if (url.Contains("InstTrack", StringComparison.Ordinal))
                    {
                        return Json("""{"duration":180,"instrumental":true,"syncedLyrics":"[00:05.000]ShouldReject\n"}""");
                    }
                    if (url.Contains("RateLimited", StringComparison.Ordinal) || url.Contains("AfterCooldown", StringComparison.Ordinal))
                    {
                        var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                        resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
                        return resp;
                    }
                }
                if (url.Contains("/api/search/get", StringComparison.Ordinal))
                {
                    if (url.Contains("BadDur", StringComparison.Ordinal))
                    {
                        return Json("""{"code":200,"result":{"songs":[{"id":7701,"name":"BadDur","artists":[{"name":"Art"}],"duration":200000}]}}""");
                    }
                    return Json("""{"code":200,"result":{"songs":[]}}""");
                }
                if (url.Contains("/api/song/lyric?id=7701", StringComparison.Ordinal))
                {
                    return Json("""{"code":200,"lrc":{"lyric":"[00:06.000]NetEaseFallback\n"}}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var svc = new LyricsService(handler);

            // 时长差 10s > 3s -> 拒绝 LRCLIB 并回退 NetEase
            var (durLines, durSrc) = await FetchWithSourceAsync(
                svc, "BadDur", "Art", null, "Spotify.exe", false, null, TimeSpan.FromSeconds(200)).ConfigureAwait(false);

            // instrumental:true -> 拒绝伴随的无效歌词正文 "ShouldReject"，并输出规范合成纯音乐条目
            var (instLines, instSrc) = await FetchWithSourceAsync(
                svc, "InstTrack", "Art", null, "Spotify.exe", false, null, TimeSpan.FromSeconds(180)).ConfigureAwait(false);

            // 429 Retry-After: 60 -> 记录服务级冷却，下一首直接跳过 LRCLIB 不再发请求
            var (_, rlSrc) = await FetchWithSourceAsync(
                svc, "RateLimited", "Art", null, "Spotify.exe", false, null, TimeSpan.FromSeconds(180)).ConfigureAwait(false);
            var hitsAfter429 = Volatile.Read(ref lrclibHits);

            var (_, coolSrc) = await FetchWithSourceAsync(
                svc, "AfterCooldown", "Art", null, "Spotify.exe", false, null, TimeSpan.FromSeconds(180)).ConfigureAwait(false);
            var hitsAfterCooldownTrack = Volatile.Read(ref lrclibHits);

            var ok = durSrc == LyricSourceKind.NetEaseLrc
                && durLines is [{ Text: "NetEaseFallback" }]
                && instLines is [{ Text: var instText }] && Lyrics.IsInstrumentalNotice(instText)
                && instSrc == LyricSourceKind.Lrclib
                && rlSrc == LyricSourceKind.None
                && coolSrc == LyricSourceKind.None
                && hitsAfter429 == 3
                && hitsAfterCooldownTrack == 3;
            if (!ok)
                return (false, $"(d) LRCLIB拦截与冷却失败: dur={durSrc}, inst={instSrc}/{instLines?.Length}, hits={hitsAfter429}->{hitsAfterCooldownTrack}");
        }

        // (f) 无标签纯音乐识别（如 DREAMS · KREZUS 仅制作人行、pureMusic/nolyric、显式纯音乐曲名；且 LRCLIB 真人声与 uncollected 绝不误判）
        {
            using var handler = new MockHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.Contains("/api/song/lyric?id=2036987639", StringComparison.Ordinal))
                {
                    return Json("""{"sgc":true,"sfy":true,"qfy":true,"needDesc":true,"lrc":{"version":1,"lyric":"[00:00.00-1] 作词 : Christian Almendarez Alvarado\n[00:00.00-1] 作曲 : Christian Almendarez Alvarado\n"},"code":200}""");
                }
                if (url.Contains("/api/song/lyric?id=9901", StringComparison.Ordinal))
                {
                    return Json("""{"code":200,"nolyric":true,"lrc":{"lyric":""}}""");
                }
                if (url.Contains("/api/song/lyric?id=9902", StringComparison.Ordinal))
                {
                    return Json("""{"code":200,"lrc":{"lyric":"[00:00.00] 作曲 : Artist\n"}}""");
                }
                if (url.Contains("/api/song/lyric?id=9903", StringComparison.Ordinal))
                {
                    return Json("""{"code":200,"uncollected":true,"lrc":{"lyric":"[00:00.00] 作曲 : Artist\n"}}""");
                }
                if (url.Contains("/api/search/get", StringComparison.Ordinal))
                {
                    return Json("""{"code":200,"result":{"songs":[]}}""");
                }
                if (url.StartsWith("https://lrclib.net/api/get?", StringComparison.Ordinal))
                {
                    if (url.Contains("VocalWithStub", StringComparison.Ordinal))
                        return Json("""{"duration":180,"instrumental":false,"syncedLyrics":"[00:10.000]Real vocal lyric\n"}""");
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var svc = new LyricsService(handler) { EnableAmllTtml = false, EnableLrclib = true };

            var (dreamsLines, _) = await FetchWithSourceAsync(
                svc, "DREAMS", "KREZUS", "NCM-2036987639", "cloudmusic.exe", true, "DREAMS", TimeSpan.FromSeconds(162)).ConfigureAwait(false);
            var (noLyricLines, _) = await FetchWithSourceAsync(
                svc, "SilentBGM", "Composer", "NCM-9901", "cloudmusic.exe", true, null, TimeSpan.FromSeconds(180)).ConfigureAwait(false);
            var (vocalStubLines, vocalStubSrc) = await FetchWithSourceAsync(
                svc, "VocalWithStub", "Artist", "NCM-9902", "cloudmusic.exe", true, null, TimeSpan.FromSeconds(180)).ConfigureAwait(false);
            var (uncollectedLines, _) = await FetchWithSourceAsync(
                svc, "UncollectedTrack", "Artist", "NCM-9903", "cloudmusic.exe", true, null, TimeSpan.FromSeconds(180)).ConfigureAwait(false);
            var (titleInstLines, _) = await FetchWithSourceAsync(
                svc, "Faded (Instrumental)", "Alan Walker", null, "Spotify.exe", false, null, TimeSpan.FromSeconds(210)).ConfigureAwait(false);
            var (falseWordLines, _) = await FetchWithSourceAsync(
                svc, "Instinct", "Some Artist", null, "Spotify.exe", false, null, TimeSpan.FromSeconds(200)).ConfigureAwait(false);

            var ok = dreamsLines is [{ Text: var dTxt }] && Lyrics.IsInstrumentalNotice(dTxt)
                && noLyricLines is [{ Text: var nTxt }] && Lyrics.IsInstrumentalNotice(nTxt)
                && vocalStubSrc == LyricSourceKind.Lrclib && vocalStubLines is [{ Text: "Real vocal lyric" }]
                && uncollectedLines is null
                && titleInstLines is [{ Text: var tTxt }] && Lyrics.IsInstrumentalNotice(tTxt)
                && falseWordLines is null
                && Lyrics.HasExplicitInstrumentalTitle("過去を喰らう (Off Vocal)")
                && Lyrics.HasExplicitInstrumentalTitle("月光 (纯音乐)")
                && !Lyrics.HasExplicitInstrumentalTitle("Instrument of Peace");
            if (!ok)
                return (false, $"(f) 无标签纯音乐识别失败: dreams={dreamsLines?.Length}, nolyric={noLyricLines?.Length}, vocalStub={vocalStubSrc}, uncollected={uncollectedLines?.Length}, titleInst={titleInstLines?.Length}, falseWord={falseWordLines?.Length}");
        }

        // (e) 关闭 EnableAmllTtml / EnableLrclib 后完全不请求 AMLL 与 LRCLIB 主机
        {
            var hosts = new List<string>();
            using var handler = new MockHttpHandler(req =>
            {
                var host = req.RequestUri!.Host;
                lock (hosts) hosts.Add(host);

                var url = req.RequestUri!.ToString();
                if (url.Contains("/api/search/get", StringComparison.Ordinal))
                {
                    return Json("""{"code":200,"result":{"songs":[{"id":8801,"name":"LocalOnly","artists":[{"name":"Art"}],"duration":180000}]}}""");
                }
                if (url.Contains("/api/song/lyric?", StringComparison.Ordinal))
                {
                    return Json("""{"code":200,"lrc":{"lyric":"[00:02.000]DirectNcm\n"}}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            using var svc = new LyricsService(handler)
            {
                EnableAmllTtml = false,
                EnableLrclib = false,
            };

            var (ncmLines, ncmSrc) = await FetchWithSourceAsync(
                svc, "NcmSong", "Art", "NCM-8802", "cloudmusic.exe", true).ConfigureAwait(false);
            var (spLines, spSrc) = await FetchWithSourceAsync(
                svc, "LocalOnly", "Art", null, "Spotify.exe", false, null, TimeSpan.FromSeconds(180)).ConfigureAwait(false);

            List<string> snapshotHosts;
            lock (hosts) snapshotHosts = [.. hosts];

            var ok = ncmSrc == LyricSourceKind.NetEaseLrc
                && spSrc == LyricSourceKind.NetEaseLrc
                && ncmLines is [{ Text: "DirectNcm" }]
                && spLines is [{ Text: "DirectNcm" }]
                && snapshotHosts.Count > 0
                && snapshotHosts.All(static h => h == "music.163.com");
            if (!ok)
                return (false, $"(e) 开关隔离失败: ncmSrc={ncmSrc}, spSrc={spSrc}, hosts=[{string.Join(", ", snapshotHosts)}]");
        }

        return (true, "all 5 multi-source LyricsService mock scenarios passed");

        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        static HttpResponseMessage Text(string body, string mediaType) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType),
        };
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
