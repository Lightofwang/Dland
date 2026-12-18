using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Shima.Contracts;

namespace Shima.Core;

/// <summary>
/// 当前歌词采用的单一主数据源。多源路由按优先级选定唯一主源，
/// 绝不混合平均不同主源的时间轴。
/// </summary>
public enum LyricSourceKind
{
    None,
    AmllTtml,
    NetEaseYrc,
    NetEaseLrc,
    Lrclib,
    LrclibWithNetEaseTranslation,
}

/// <summary>
/// 一行带时间戳的歌词。<paramref name="Translation"/> 为 null 表示这一句没有译文
/// （中文歌整首都没有；外语歌的纯感叹句也可能单独缺）。
/// </summary>
public readonly record struct LyricLine(TimeSpan Time, string Text, string? Translation = null);

/// <summary>
/// LRC 解析与按播放位置定位当前行。
///
/// 刻意做成纯函数：歌词这套东西最容易出错的地方是"时间戳算错半拍"，
/// 而那在界面上看只是"歌词跟不上"，分不清是解析、定位、还是播放器的进度不准。
/// 拆成纯函数就能单独喂样本断言。
/// </summary>
public static partial class Lyrics
{
    /// <summary>
    /// 行首连续时间标签（使用 \G 锚定从行首起连续匹配，避免行尾结束标签、行内逐字标签或歌词中的 [03:00] 字面量吞掉正文）。
    /// 分钟不限位数（有些长音频超过 99 分），秒两位，小数 1–6 位全收。
    /// </summary>
    [GeneratedRegex(@"\G\s*\[(\d+):(\d{2})(?:[.:](\d{1,6}))?\]", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingTimeTag();

    /// <summary>行内/行尾携带小数位的 LRC 逐字或结束时间标签（剥离时不误伤歌词中无小数位的 [03:00] 等时刻字面量）。</summary>
    [GeneratedRegex(@"\[\d+:\d{2}[.:]\d{1,6}\]", RegexOptions.CultureInvariant)]
    private static partial Regex InlineTimeTag();

    /// <summary>LRC 全局偏移标签（单位毫秒，正数提前、负数延后）。</summary>
    [GeneratedRegex(@"^\s*\[offset\s*:\s*([+-]?\d+)\s*\]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OffsetTag();

    /// <summary>
    /// 制作信息行。LRC 里它们和歌词混在一起、也带时间戳，
    /// 但"作词 : 某某"、"录音工程 : 某某"、"合声编写 : 某某"显示在岛体上没有任何意义，滤掉。
    /// 英文关键词强制右侧词边界 \b，避免误伤 "Ophelia:"、"Space:"、"Open:" 等真实歌词。
    /// </summary>
    [GeneratedRegex(
        @"^\s*(?:(?:作词|作曲|编曲|制作|统筹|策划|监制|出品|发行|版权|声明|鸣谢|录音|混音|母带|吉他|贝斯|鼓|键盘|弦乐|合声|和声|和音|人声|声乐|词|曲|词曲)"
        + @"|(?:OP|SP|lyricist|lyrics|composer|arranger|producer|mixing|mixed\s*by|mastering|mastered\s*by|recorded\s*by|vocals?|guitars?|bass|drums?|keyboards?)\b)"
        + @"[^:：]{0,8}\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreditLine();

    /// <summary>
    /// 欧美与社区词库里常见的歌曲段落结构标记（如 [Verse 1]、[Verse 2]、[Pre-Chorus]、[Chorus]、[Bridge]、[Intro]、[Outro] 等）。
    /// 这类标签并非实际演唱歌词，保留会在间奏结束瞬间闪出干扰行，解析时统一过滤（不误伤普通括号伴唱如 "(oh yeah)"）。
    /// </summary>
    [GeneratedRegex(
        @"^\s*[\[\(【（]\s*(?:intro|outro|verse|pre[\s\-]?chorus|post[\s\-]?chorus|chorus|bridge|hook|refrain|interlude|instrumental|break|breakdown|solo|drop|coda|rap|spoken|part|主歌|副歌|前奏|间奏|尾奏|桥段|过门)(?:\s*(?:(?:\d+|[ivx]+)(?:\s*[:：\-]\s*[^\]\)】）]{1,24})?|[:：\-]\s*[^\]\)】）]{1,24}))?\s*[\]\)】）]\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SectionTagLine();

    internal static bool IsNonSungMetadataLine(string text)
        => CreditLine().IsMatch(text) || SectionTagLine().IsMatch(text);

    /// <summary>
    /// 网易云逐字歌词（yrc）行头：<c>[startMs,durMs]正文</c>。
    /// 仅匹配非负毫秒整数，负值或非行头格式直接跳过。
    /// </summary>
    [GeneratedRegex(@"^\[(\d+),(\d+)\](.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex YrcLineTag();

    /// <summary>网易云逐字歌词行内字级时间标签：<c>(startMs,durMs,0)</c>。</summary>
    [GeneratedRegex(@"\((\d+),(\d+),\d+\)", RegexOptions.CultureInvariant)]
    private static partial Regex YrcWordTag();

    /// <summary>
    /// 网易云 / QQ 音乐等平台在纯音乐曲目里填入的中文占位提示行
    /// （如「纯音乐，请欣赏」「純音樂，請欣賞」「此歌曲为没有填词的纯音乐，请您欣赏」等）。
    /// </summary>
    [GeneratedRegex(
        @"^\s*(?:此(?:歌曲|曲目)?(?:为|為)?(?:没有|沒有)?(?:填词|填詞)?(?:的)?)?(?:纯音乐|純音樂)(?:[\s,，、·:：—\-]*(?:(?:敬)?(?:请|請)(?:您)?(?:欣赏|欣賞)|(?:无|無)(?:歌词|歌詞)))?[\s。.~～!！]*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex InstrumentalNoticeLine();

    internal const string InstrumentalNoticeEnglish = "Instrumental, please enjoy";

    internal static bool IsInstrumentalNotice(string? text)
        => !string.IsNullOrWhiteSpace(text)
        && (InstrumentalNoticeLine().IsMatch(text)
            || string.Equals(text.Trim(), InstrumentalNoticeEnglish, StringComparison.OrdinalIgnoreCase));

    /// <summary>生成单条规范纯音乐条目，供无显式「纯音乐，请欣赏」文案但已确认为纯音乐的曲目统一触发圣殿光棱与展开流光。</summary>
    internal static LyricLine[] CreateSyntheticInstrumentalLines()
        => [new(TimeSpan.Zero, InstrumentalNoticeEnglish)];

    [GeneratedRegex(
        @"(?:[\(\[【（]\s*(?:inst\.?|instrumental|off\s*[-]?\s*vocal|karaoke|bgm|伴奏|纯音乐|純音樂|消音|无人声|無人聲)(?:\s+(?:ver\.?|version|mix|edit))?\s*[\)\]】）]|(?:\s[-—–]\s|\s)(?:instrumental|off\s*[-]?\s*vocal|伴奏|纯音乐|純音樂)\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitInstrumentalTitlePattern();

    /// <summary>判断曲名本身是否显式标注了纯音乐/伴奏/Off Vocal 修饰词（排除 Instinct/Instrument 等普通单词）。</summary>
    internal static bool HasExplicitInstrumentalTitle(string? title)
        => !string.IsNullOrWhiteSpace(title) && ExplicitInstrumentalTitlePattern().IsMatch(title);

    /// <summary>
    /// 检测网易云原始 LRC/YRC 文本是否「非空、包含至少一条真实制作人行（作词/作曲/编曲等），且过滤元数据后 0 句歌词」
    /// （如 DREAMS - KREZUS 返回仅含作词/作曲行的纯音乐场景）。
    /// </summary>
    internal static bool HasCreditsOnlyLyrics(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var creditCount = 0;
        foreach (var rawLine in raw.Split('\n'))
        {
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;

            // 剥离行首一个或多个时间标签（含 [00:00.00-1] 异常负尾标）或 YRC [start,dur] 标签
            var rest = line;
            while (rest.StartsWith('[') && rest.IndexOf(']') is int close && close > 0)
            {
                var tag = rest[1..close];
                if (tag.StartsWith("ti:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("ar:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("al:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("by:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("offset:", StringComparison.OrdinalIgnoreCase))
                {
                    rest = string.Empty;
                    break;
                }
                rest = rest[(close + 1)..].TrimStart();
            }

            if (rest.Length == 0) continue;
            // 跳过 JSON 元数据头（如 YRC 的 {"t":0,"c":[...]}）
            if (rest.StartsWith('{') && rest.EndsWith('}')) continue;

            // 剥离 YRC 行内字级标签 (startMs,durMs,0)，还原完整正文后再判断制作人行
            rest = YrcWordTag().Replace(rest, "").Trim();
            if (rest.Length == 0) continue;

            if (CreditLine().IsMatch(rest))
            {
                creditCount++;
                continue;
            }
            if (SectionTagLine().IsMatch(rest)) continue;

            // 出现任意一条非制作人/非段落标记的正文文本 -> 不是仅制作人行
            return false;
        }

        return creditCount > 0;
    }

    private const long MaxTimeSpanMs = long.MaxValue / TimeSpan.TicksPerMillisecond;
    private const long MaxOffsetMs = 600_000;
    private const long MaxYrcStartMs = MaxTimeSpanMs - MaxOffsetMs;

    /// <summary>逐字歌词间奏清屏阈值：上一句唱完后距下一句开唱 ≥ 5s 时插入空行清屏。</summary>
    private static readonly TimeSpan InterludeClearGap = TimeSpan.FromMilliseconds(5000);

    /// <summary>逐字歌词尾奏清屏延后：最后一句唱完后多保留 1.5s 再淡出回歌名。</summary>
    private const long OutroClearDelayMs = 1500;

    /// <summary>TTML 文档体积上限（字符数），防止异常大文档消耗过多内存。</summary>
    private const long MaxTtmlDocumentChars = 4 * 1024 * 1024;

    /// <summary>跨源译文补全：锚点行初配最大时间窗口（毫秒）。</summary>
    private const double AlignmentAnchorWindowMs = 5000.0;

    /// <summary>跨源译文补全：最少匹配锚点行数。</summary>
    private const int AlignmentMinAnchors = 5;

    /// <summary>跨源译文补全：允许的最大全局常偏移绝对值（毫秒）。</summary>
    private const double AlignmentMaxMedianDeltaMs = 3000.0;

    /// <summary>跨源译文补全：允许的最大偏移中位绝对偏差 MAD（毫秒）。</summary>
    private const double AlignmentMaxMadMs = 300.0;

    /// <summary>
    /// 解析 LRC 文本。按时间升序返回；无有效时间戳则返回空数组。
    ///
    /// 一行可能挂多个时间戳（副歌复用同一句），要展开成多行 ——
    /// 只取第一个的话副歌第二次出现就没词了。
    ///
    /// <paramref name="translation"/> 是同一首歌的译文 LRC（网易云的 <c>tlyric</c>），
    /// 按时间戳与原文配对。
    ///
    /// **语言判断不在这里做**，也不需要做：数据源只对外语歌提供译文，
    /// 中文歌的 tlyric 直接是空的（实测周杰伦《晴天》长度 0，
    /// 而英/日/韩三首分别有 55/42/62 行实质译文）。所以"非简体中文才翻译"
    /// 这件事是数据源的判断，我们只管有就用。
    /// </summary>
    public static LyricLine[] Parse(string? lrc, string? translation = null)
    {
        if (string.IsNullOrWhiteSpace(lrc)) return [];

        var offset = ReadOffset(lrc) ?? TimeSpan.Zero;
        var translations = ParseTranslations(translation, offset);
        var result = new List<(LyricLine Line, int Order)>();

        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').TrimStart('\uFEFF');
            var matches = LeadingTimeTag().Matches(line);
            if (matches.Count == 0) continue;

            // 正文在行首连续时间标签之后；若正文内混有带小数位的行内/行尾时间标签（如逐字增强 LRC），一并剥离并折叠空白
            var last = matches[^1];
            var rawBody = line[(last.Index + last.Length)..];
            var text = StripInlineTimeTags(rawBody);

            // 只有时间戳、没有正文的行（[01:23.45]）**保留成空行**：它是 LRC 里"这一句唱完了"的标记，
            // 间奏 / 尾奏靠它把岛体上的上一句清掉。丢掉的话上一句会一直挂到下一句（或歌曲结束）。
            // 显示层见 Present：空行与"前奏还没唱到"走同一条路径，回落到歌名。
            if (text.Length > 0 && IsNonSungMetadataLine(text)) continue;

            foreach (Match m in matches)
            {
                if (!TryReadTime(m, out var time)) continue;

                time = ApplyOffset(time, offset);
                var parsedLine = text.Length == 0
                    ? new LyricLine(time, "")
                    : new LyricLine(time, text, MatchTranslation(translations, time));
                result.Add((parsedLine, result.Count));
            }
        }

        // 全是空行就等于没有歌词 —— 不能让调用方以为"拿到了"而不再显示歌名之外的东西
        if (!result.Exists(static x => x.Line.Text.Length > 0)) return [];

        // 稳定排序：同一时刻既有空行又有正文时，正文排在后面（LineAt 取最后一个 ≤ position 的），
        // 两条非空同时间戳行则按原始 Order 稳定保序，避免 List.Sort (IntroSort) 随机换位。
        result.Sort(static (a, b) =>
        {
            var byTime = a.Line.Time.CompareTo(b.Line.Time);
            if (byTime != 0) return byTime;
            var byEmpty = (b.Line.Text.Length == 0).CompareTo(a.Line.Text.Length == 0);
            if (byEmpty != 0) return byEmpty;
            return a.Order.CompareTo(b.Order);
        });

        var output = new LyricLine[result.Count];
        for (var i = 0; i < result.Count; i++) output[i] = result[i].Line;
        return output;
    }

    private static string StripInlineTimeTags(string rawBody)
    {
        if (rawBody.Length == 0) return "";
        if (!rawBody.Contains('[')) return rawBody.Trim();

        var cleaned = InlineTimeTag().Replace(rawBody, "");
        if (cleaned.Length == rawBody.Length) return rawBody.Trim();
        return CollapseInlineWhitespace(cleaned);
    }

    /// <summary>
    /// 解析网易云逐字歌词（<c>yrc</c>）。按时间升序返回；无有效正文行则返回空数组。
    ///
    /// 与传统 LRC 的差异：
    /// 1. 每行自带起始毫秒与持续毫秒（<c>[startMs,durMs]</c>），行内穿插字级标签 <c>(t,d,0)</c>；
    /// 2. 顶部常混有 JSON 元数据行（<c>{"t":0,"c":[...]}</c>）及带字级标签的制作人员行，全部滤掉；
    /// 3. 译文优先取与逐字时间轴对齐的 <paramref name="ytlrc"/>，仅在缺失或无有效译文时回落到 <paramref name="fallbackTlyric"/>；
    /// 4. 依据每行持续时长在长间奏（≥ 5s）与尾奏（+1.5s）自动插入空行清屏标记，让岛体及时回到歌名。
    /// </summary>
    public static LyricLine[] ParseYrc(string? yrc, string? ytlrc = null, string? fallbackTlyric = null)
    {
        if (string.IsNullOrWhiteSpace(yrc)) return [];

        var offset = ReadOffset(yrc) ?? TimeSpan.Zero;
        var translations = ParseTranslations(ytlrc, offset);
        if (!Array.Exists(translations, static t => t.Text.Length > 0))
        {
            translations = ParseTranslations(fallbackTlyric, offset);
        }

        var vocal = new List<(LyricLine Line, long DurationMs, int Order)>();

        foreach (var rawLine in yrc.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length > 0 && line[0] == '\uFEFF') line = line[1..];
            if (line.Length == 0 || line[0] == '{') continue;

            var m = YrcLineTag().Match(line);
            if (!m.Success) continue;

            if (!long.TryParse(m.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var startMs)
                || startMs > MaxYrcStartMs)
            {
                continue;
            }

            if (!long.TryParse(m.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var durMs)
                || durMs <= 0
                || durMs > MaxTimeSpanMs)
            {
                durMs = 0;
            }

            var rawBody = m.Groups[3].Value;
            var text = YrcWordTag().Replace(rawBody, "").Trim();
            if (text.Length == 0 || IsNonSungMetadataLine(text)) continue;

            if (durMs > 0)
            {
                durMs = ComputeYrcEffectiveDurationMs(rawBody, startMs, durMs);
            }

            var time = ApplyOffset(TimeSpan.FromTicks(startMs * TimeSpan.TicksPerMillisecond), offset);
            vocal.Add((new LyricLine(time, text, MatchTranslation(translations, time)), durMs, vocal.Count));
        }

        if (vocal.Count == 0) return [];

        vocal.Sort((a, b) =>
        {
            var byTime = a.Line.Time.CompareTo(b.Line.Time);
            return byTime != 0 ? byTime : a.Order.CompareTo(b.Order);
        });

        var result = new List<LyricLine>(vocal.Count + 4);
        TimeSpan? runningMaxEnd = null;
        for (var i = 0; i < vocal.Count; i++)
        {
            var current = vocal[i];
            result.Add(current.Line);

            if (current.DurationMs > 0
                && TryAddMilliseconds(current.Line.Time, current.DurationMs, out var lineEnd)
                && (runningMaxEnd is null || lineEnd > runningMaxEnd.Value))
            {
                runningMaxEnd = lineEnd;
            }

            if (runningMaxEnd is not { } effectiveEnd || effectiveEnd <= current.Line.Time)
            {
                continue;
            }

            if (i + 1 < vocal.Count)
            {
                if (vocal[i + 1].Line.Time - effectiveEnd >= InterludeClearGap)
                {
                    result.Add(new LyricLine(effectiveEnd, ""));
                }
            }
            else if (TryAddMilliseconds(effectiveEnd, OutroClearDelayMs, out var outroClear))
            {
                result.Add(new LyricLine(outroClear, ""));
            }
        }

        return [.. result];
    }

    /// <summary>
    /// 计算网易云逐字歌词行的真实人声结束时长：
    /// 网易云 yrc 常在句尾附加超长空白占位词（如 <c>(51920,14490,0) </c>）把行头 durMs 一直拉到下一句开唱，
    /// 导致 14s 真实间奏被误判为 0s 间隔。取最后一个非空白词的结束时刻即可还原真实人声尾点。
    /// </summary>
    private static long ComputeYrcEffectiveDurationMs(string rawBody, long startMs, long headerDurMs)
    {
        if (startMs > MaxTimeSpanMs - headerDurMs) return headerDurMs;

        var matches = YrcWordTag().Matches(rawBody);
        if (matches.Count == 0) return headerDurMs;

        var headerEndMs = startMs + headerDurMs;
        var lastVocalEndMs = -1L;

        for (var i = 0; i < matches.Count; i++)
        {
            var cur = matches[i];
            var segStart = cur.Index + cur.Length;
            var segEnd = i + 1 < matches.Count ? matches[i + 1].Index : rawBody.Length;
            if (segEnd <= segStart) continue;

            var hasNonWs = false;
            for (var c = segStart; c < segEnd; c++)
            {
                if (!char.IsWhiteSpace(rawBody[c]))
                {
                    hasNonWs = true;
                    break;
                }
            }
            if (!hasNonWs) continue;

            if (!long.TryParse(cur.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var wStart)
                || !long.TryParse(cur.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var wDur)
                || wStart < startMs
                || wDur < 0
                || wStart > MaxTimeSpanMs - wDur)
            {
                continue;
            }

            var wEnd = wStart + wDur;
            if (wEnd > lastVocalEndMs)
                lastVocalEndMs = wEnd;
        }

        if (lastVocalEndMs > startMs && lastVocalEndMs < headerEndMs)
            return lastVocalEndMs - startMs;

        return headerDurMs;
    }

    /// <summary>
    /// 解析逐字歌词并在缺失 <paramref name="ytlrc"/> 时借助 <paramref name="lrc"/> + <paramref name="tlyric"/>
    /// 做 MAD 锚点时间轴平移对齐（不改动逐字主时间轴）；若无 <paramref name="lrc"/> 可作锚点，再回落到直接按时间戳匹配。
    /// </summary>
    internal static LyricLine[] ParseYrcAligned(string? yrc, string? ytlrc, string? lrc, string? tlyric)
    {
        if (string.IsNullOrWhiteSpace(yrc)) return [];

        var offset = ReadOffset(yrc) ?? TimeSpan.Zero;
        var hasYtlrc = Array.Exists(ParseTranslations(ytlrc, offset), static t => t.Text.Length > 0);
        if (hasYtlrc || string.IsNullOrWhiteSpace(tlyric))
        {
            return ParseYrc(yrc, ytlrc, null);
        }

        if (!string.IsNullOrWhiteSpace(lrc))
        {
            var yrcRaw = ParseYrc(yrc, null, null);
            if (Array.Exists(yrcRaw, static l => l.Text.Length > 0))
            {
                var lrcWithTrans = Parse(lrc, tlyric);
                if (Array.Exists(lrcWithTrans, static l => !string.IsNullOrWhiteSpace(l.Translation)))
                {
                    var aligned = AttachAlignedTranslationsDetailed(yrcRaw, lrcWithTrans, out var outcome);
                    if (outcome == TranslationAlignmentOutcome.Attached) return aligned;
                    // 锚点数量充足但 MAD / 常偏移门禁明确拒绝时，绝不回落到未校验的原始 ±500ms 拼接
                    if (outcome == TranslationAlignmentOutcome.RejectedByGate) return yrcRaw;
                }
            }
        }

        return ParseYrc(yrc, null, tlyric);
    }

    /// <summary>
    /// 优先解析逐字歌词（<c>yrc</c> + <c>ytlrc</c>）；若未能产出任何有效正文行，则回落到传统 <c>lrc</c> + <c>tlyric</c>。
    /// </summary>
    public static LyricLine[] ParseBest(string? yrc, string? ytlrc, string? lrc, string? tlyric)
    {
        var parsedYrc = ParseYrcAligned(yrc, ytlrc, lrc, tlyric);
        if (Array.Exists(parsedYrc, static l => l.Text.Length > 0))
        {
            return parsedYrc;
        }

        return Parse(lrc, tlyric);
    }

    /// <summary>
    /// 解析 TTML 歌词（如 AMLL TTML DB 的社区精校逐字词库）。
    ///
    /// 安全约束：强制禁用 DTD（<see cref="DtdProcessing.Prohibit"/>）与外部解析器（<c>XmlResolver = null</c>），
    /// 遇任何非法 XML 或异常一律返回空数组，绝不抛出。
    ///
    /// 解析规则：
    /// 1. 匹配任意命名空间下的 <c>&lt;p begin="..." end="..."&gt;</c>；
    /// 2. 主人声正文跳过 <c>role</c> 为 <c>x-translation</c>、<c>x-roman</c>、<c>x-bg</c> 的子元素；
    /// 3. 译文取首个非空 <c>role="x-translation"</c> 子元素；
    /// 4. 过滤制作信息行与空正文，按时间排序，并在长间奏（≥ 5s）与尾奏（+1.5s）插入清屏空行。
    /// </summary>
    public static LyricLine[] ParseTtml(string? ttml)
    {
        if (string.IsNullOrWhiteSpace(ttml)) return [];

        var trimmed = ttml.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.Length == 0 || trimmed[0] != '<') return [];

        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersInDocument = MaxTtmlDocumentChars,
            };

            using var sr = new StringReader(trimmed);
            using var reader = XmlReader.Create(sr, settings);
            doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch
        {
            return [];
        }

        var vocal = new List<(LyricLine Line, TimeSpan? End, int Order)>();
        var mainBuilder = new StringBuilder();

        foreach (var p in doc.Descendants())
        {
            if (!string.Equals(p.Name.LocalName, "p", StringComparison.Ordinal)) continue;

            var pRole = GetAttributeValue(p, "role")?.Trim();
            if (IsExcludedTtmlRole(pRole)) continue;

            var hasBegin = TryParseTtmlTime(GetAttributeValue(p, "begin"), out var begin);
            var hasEnd = TryParseTtmlTime(GetAttributeValue(p, "end"), out var parsedEnd);

            mainBuilder.Clear();
            string? translation = null;
            var pendingIndentBreak = false;
            var hasUntimedLeadingText = false;
            TimeSpan? firstVocalBegin = null;
            TimeSpan? lastVocalEnd = null;
            ExtractTtmlParagraph(
                p,
                mainBuilder,
                ref translation,
                ref pendingIndentBreak,
                inTimedSpan: false,
                ref hasUntimedLeadingText,
                ref firstVocalBegin,
                ref lastVocalEnd);

            var text = mainBuilder.ToString().Trim();
            if (text.Length == 0 || IsNonSungMetadataLine(text)) continue;

            if (!hasBegin)
            {
                if (firstVocalBegin is not { } fb) continue;
                begin = fb;
            }
            else if (!hasUntimedLeadingText && firstVocalBegin is { } fb && fb > begin)
            {
                begin = fb;
            }

            TimeSpan? end = null;
            if (hasEnd && parsedEnd > begin)
            {
                end = parsedEnd;
            }

            if (lastVocalEnd is { } vocalEnd && vocalEnd > begin && (end is null || vocalEnd < end.Value))
            {
                end = vocalEnd;
            }

            vocal.Add((new LyricLine(begin, text, translation), end, vocal.Count));
        }

        if (vocal.Count == 0) return [];

        vocal.Sort((a, b) =>
        {
            var byTime = a.Line.Time.CompareTo(b.Line.Time);
            return byTime != 0 ? byTime : a.Order.CompareTo(b.Order);
        });

        var result = new List<LyricLine>(vocal.Count + 4);
        TimeSpan? runningMaxEnd = null;
        for (var i = 0; i < vocal.Count; i++)
        {
            var current = vocal[i];
            result.Add(current.Line);

            if (current.End is { } lineEnd
                && lineEnd > current.Line.Time
                && (runningMaxEnd is null || lineEnd > runningMaxEnd.Value))
            {
                runningMaxEnd = lineEnd;
            }

            if (runningMaxEnd is not { } effectiveEnd || effectiveEnd <= current.Line.Time)
            {
                continue;
            }

            if (i + 1 < vocal.Count)
            {
                if (vocal[i + 1].Line.Time - effectiveEnd >= InterludeClearGap)
                {
                    result.Add(new LyricLine(effectiveEnd, ""));
                }
            }
            else if (TryAddMilliseconds(effectiveEnd, OutroClearDelayMs, out var outroClear))
            {
                result.Add(new LyricLine(outroClear, ""));
            }
        }

        return [.. result];
    }

    internal enum TranslationAlignmentOutcome
    {
        Attached,
        NoWork,
        InsufficientAnchors,
        RejectedByGate,
    }

    /// <summary>
    /// 安全的跨源译文补全：以 <paramref name="primaryLines"/> 为唯一主时间轴（绝不修改主源时间戳），
    /// 通过原文锚点统计中位偏移（medianDelta）与离散度（MAD），仅在版本一致性通过门禁时，
    /// 将 <paramref name="referenceLines"/> 的译文平移后补全到主源缺失译文的行。
    ///
    /// 门禁条件：匹配锚点 ≥ 5、|medianDelta| ≤ 3000ms、MAD ≤ 300ms；任一不满足立即原样返回。
    /// </summary>
    public static LyricLine[] AttachAlignedTranslations(
        LyricLine[] primaryLines,
        LyricLine[] referenceLines,
        out bool attached)
    {
        var result = AttachAlignedTranslationsDetailed(primaryLines, referenceLines, out var outcome);
        attached = outcome == TranslationAlignmentOutcome.Attached;
        return result;
    }

    internal static LyricLine[] AttachAlignedTranslationsDetailed(
        LyricLine[] primaryLines,
        LyricLine[] referenceLines,
        out TranslationAlignmentOutcome outcome)
    {
        outcome = TranslationAlignmentOutcome.NoWork;
        if (primaryLines is not { Length: > 0 } || referenceLines is not { Length: > 0 })
        {
            return primaryLines ?? [];
        }

        var refAnchors = new List<(TimeSpan Time, string NormText)>();
        var refEntries = new List<(LyricLine Line, int Order)>();
        var hasAnyTranslation = false;

        foreach (var r in referenceLines)
        {
            var hasText = !string.IsNullOrWhiteSpace(r.Text);
            var tr = r.Translation?.Trim() ?? "";
            if (tr == "-") tr = "";

            if (tr.Length > 0)
            {
                hasAnyTranslation = true;
                refEntries.Add((new LyricLine(r.Time, tr), refEntries.Count));
            }
            else if (hasText)
            {
                // 保留无译文/占位符原文行的时间戳作为空哨兵，防止 500ms 内的相邻译文被借给本句
                refEntries.Add((new LyricLine(r.Time, ""), refEntries.Count));
            }

            if (hasText && tr.Length > 0)
            {
                var norm = NormalizeText(r.Text);
                if (norm.Length > 0)
                {
                    refAnchors.Add((r.Time, norm));
                }
            }
        }

        if (!hasAnyTranslation)
        {
            return primaryLines;
        }

        if (refAnchors.Count < AlignmentMinAnchors)
        {
            outcome = TranslationAlignmentOutcome.InsufficientAnchors;
            return primaryLines;
        }

        var usedRef = new bool[refAnchors.Count];
        var deltas = new List<double>();

        foreach (var p in primaryLines)
        {
            if (string.IsNullOrWhiteSpace(p.Text)) continue;
            var normP = NormalizeText(p.Text);
            if (normP.Length == 0) continue;

            // 选取时间差绝对值最小的未占用同名锚点，避免重复副歌句被前一次出现贪心抢配导致整首错位
            var bestIndex = -1;
            var bestAbsDelta = double.PositiveInfinity;
            var bestDelta = 0.0;

            for (var j = 0; j < refAnchors.Count; j++)
            {
                if (usedRef[j]) continue;
                var deltaMs = (p.Time - refAnchors[j].Time).TotalMilliseconds;
                var absDeltaMs = Math.Abs(deltaMs);
                if (absDeltaMs > AlignmentAnchorWindowMs || absDeltaMs >= bestAbsDelta) continue;

                if (string.Equals(normP, refAnchors[j].NormText, StringComparison.Ordinal))
                {
                    bestIndex = j;
                    bestAbsDelta = absDeltaMs;
                    bestDelta = deltaMs;
                }
            }

            if (bestIndex >= 0)
            {
                usedRef[bestIndex] = true;
                deltas.Add(bestDelta);
            }
        }

        if (deltas.Count < AlignmentMinAnchors)
        {
            outcome = TranslationAlignmentOutcome.InsufficientAnchors;
            return primaryLines;
        }

        var medianDeltaMs = ComputeMedian(deltas);
        if (Math.Abs(medianDeltaMs) > AlignmentMaxMedianDeltaMs)
        {
            outcome = TranslationAlignmentOutcome.RejectedByGate;
            return primaryLines;
        }

        var deviations = new List<double>(deltas.Count);
        foreach (var d in deltas)
        {
            deviations.Add(Math.Abs(d - medianDeltaMs));
        }

        var madMs = ComputeMedian(deviations);
        if (madMs > AlignmentMaxMadMs)
        {
            outcome = TranslationAlignmentOutcome.RejectedByGate;
            return primaryLines;
        }

        var shift = TimeSpan.FromTicks((long)Math.Round(medianDeltaMs * TimeSpan.TicksPerMillisecond));
        var shiftedList = new List<(LyricLine Line, int Order)>(refEntries.Count);
        for (var i = 0; i < refEntries.Count; i++)
        {
            var entry = refEntries[i];
            shiftedList.Add((new LyricLine(entry.Line.Time + shift, entry.Line.Text), entry.Order));
        }

        var shiftedRefs = SortAndDeduplicateTranslations(shiftedList);

        var result = new LyricLine[primaryLines.Length];
        var attachedCount = 0;

        for (var i = 0; i < primaryLines.Length; i++)
        {
            var p = primaryLines[i];
            if (!string.IsNullOrWhiteSpace(p.Text) && string.IsNullOrWhiteSpace(p.Translation))
            {
                var matched = MatchTranslation(shiftedRefs, p.Time);
                if (matched is not null)
                {
                    result[i] = p with { Translation = matched };
                    attachedCount++;
                    continue;
                }
            }

            result[i] = p;
        }

        if (attachedCount == 0)
        {
            return primaryLines;
        }

        outcome = TranslationAlignmentOutcome.Attached;
        return result;
    }

    /// <summary>
    /// 歌词/元数据文本规范化：FormKC 归一、仅保留小写字母/数字、繁体统一到简体。
    /// </summary>
    internal static string NormalizeText(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";

        var kc = value.Normalize(NormalizationForm.FormKC);
        var buffer = new char[kc.Length];
        var len = 0;

        foreach (var c in kc)
        {
            if (char.IsLetterOrDigit(c)) buffer[len++] = char.ToLowerInvariant(c);
        }

        return ChineseText.ToSimplified(new string(buffer, 0, len));
    }

    private static double ComputeMedian(List<double> values)
    {
        values.Sort();
        var n = values.Count;
        var mid = n / 2;
        return (n & 1) == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2.0;
    }

    private static string? GetAttributeValue(XElement element, string localName)
    {
        var direct = element.Attribute(localName);
        if (direct is not null) return direct.Value;

        foreach (var attr in element.Attributes())
        {
            if (string.Equals(attr.Name.LocalName, localName, StringComparison.Ordinal))
            {
                return attr.Value;
            }
        }

        return null;
    }

    private static void ExtractTtmlParagraph(
        XElement element,
        StringBuilder mainText,
        ref string? translation,
        ref bool pendingIndentBreak,
        bool inTimedSpan,
        ref bool hasUntimedLeadingText,
        ref TimeSpan? firstVocalBegin,
        ref TimeSpan? lastVocalEnd)
    {
        foreach (var node in element.Nodes())
        {
            if (node is XText textNode)
            {
                var lenBefore = mainText.Length;
                AppendTtmlText(mainText, textNode.Value, ref pendingIndentBreak);
                if (!inTimedSpan && firstVocalBegin is null && HasNonWhitespaceInRange(mainText, lenBefore))
                {
                    hasUntimedLeadingText = true;
                }
            }
            else if (node is XElement child)
            {
                if (string.Equals(child.Name.LocalName, "br", StringComparison.Ordinal))
                {
                    if (mainText.Length > 0 && mainText[^1] != ' ')
                    {
                        mainText.Append(' ');
                    }
                    pendingIndentBreak = false;
                    continue;
                }

                var role = GetAttributeValue(child, "role")?.Trim();
                if (IsExcludedTtmlRole(role))
                {
                    if (translation is null && string.Equals(role, "x-translation", StringComparison.OrdinalIgnoreCase))
                    {
                        var tr = CollapseInlineWhitespace(child.Value);
                        if (tr.Length > 0 && tr != "-")
                        {
                            translation = tr;
                        }
                    }

                    continue;
                }

                var hasSpanBegin = TryParseTtmlTime(GetAttributeValue(child, "begin"), out var spanBegin);
                var lenBefore = mainText.Length;
                ExtractTtmlParagraph(
                    child,
                    mainText,
                    ref translation,
                    ref pendingIndentBreak,
                    inTimedSpan || hasSpanBegin,
                    ref hasUntimedLeadingText,
                    ref firstVocalBegin,
                    ref lastVocalEnd);
                if (HasNonWhitespaceInRange(mainText, lenBefore))
                {
                    if (hasSpanBegin && (firstVocalBegin is null || spanBegin < firstVocalBegin.Value))
                    {
                        firstVocalBegin = spanBegin;
                    }
                    if (TryParseTtmlTime(GetAttributeValue(child, "end"), out var spanEnd)
                        && (lastVocalEnd is null || spanEnd > lastVocalEnd.Value))
                    {
                        lastVocalEnd = spanEnd;
                    }
                }
            }
        }
    }

    private static bool HasNonWhitespaceInRange(StringBuilder sb, int startIndex)
    {
        for (var i = startIndex; i < sb.Length; i++)
        {
            if (!char.IsWhiteSpace(sb[i])) return true;
        }
        return false;
    }

    private static bool IsExcludedTtmlRole(string? role)
        => !string.IsNullOrEmpty(role)
        && (string.Equals(role, "x-translation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, "x-roman", StringComparison.OrdinalIgnoreCase)
            || string.Equals(role, "x-bg", StringComparison.OrdinalIgnoreCase));

    private static void AppendTtmlText(StringBuilder sb, string value, ref bool pendingIndentBreak)
    {
        if (string.IsNullOrEmpty(value)) return;

        var hasNonWs = false;
        var hasNewLine = false;
        var firstNonWs = '\0';
        foreach (var ch in value)
        {
            if (ch is '\r' or '\n') hasNewLine = true;
            if (!char.IsWhiteSpace(ch))
            {
                hasNonWs = true;
                firstNonWs = ch;
                break;
            }
        }

        if (!hasNonWs)
        {
            if (hasNewLine)
            {
                pendingIndentBreak = true;
            }
            else if (sb.Length > 0 && sb[^1] != ' ')
            {
                sb.Append(' ');
                pendingIndentBreak = false;
            }

            return;
        }

        if (pendingIndentBreak && sb.Length > 0 && sb[^1] != ' ')
        {
            if (NeedsSpaceBetween(sb[^1], firstNonWs))
            {
                sb.Append(' ');
            }
        }
        pendingIndentBreak = false;

        var inWs = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inWs && sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }
                inWs = true;
            }
            else
            {
                sb.Append(ch);
                inWs = false;
            }
        }
    }

    private static bool NeedsSpaceBetween(char left, char right)
        => !IsCjkOrKana(left) && !IsCjkOrKana(right);

    private static bool IsCjkOrKana(char c)
        => (c is >= '\u4E00' and <= '\u9FFF')
        || (c is >= '\u3400' and <= '\u4DBF')
        || (c is >= '\u3040' and <= '\u30FF')
        || (c is >= '\u3000' and <= '\u303F')
        || (c is >= '\uAC00' and <= '\uD7AF')
        || (c is >= '\u1100' and <= '\u11FF')
        || (c is >= '\u3130' and <= '\u318F')
        || (c is >= '\uFF00' and <= '\uFFEF');

    private static string CollapseInlineWhitespace(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var sb = new StringBuilder(value.Length);
        var inWs = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inWs && sb.Length > 0) sb.Append(' ');
                inWs = true;
            }
            else
            {
                sb.Append(ch);
                inWs = false;
            }
        }

        return sb.ToString().TrimEnd();
    }

    internal static bool TryParseTtmlTime(string? raw, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var span = raw.AsSpan().Trim();
        if (span.Length == 0) return false;

        // 度量后缀形式：1234ms / 12.345s
        if (span.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            var body = span[..^2];
            if (!TryParseFractionalNumber(body, out var wholeMs, out var fracTicksPerUnit)) return false;
            var subMsTicks = fracTicksPerUnit / 1000;
            var maxWholeMs = (TimeSpan.MaxValue.Ticks - subMsTicks) / TimeSpan.TicksPerMillisecond;
            if (wholeMs > maxWholeMs) return false;
            time = TimeSpan.FromTicks((wholeMs * TimeSpan.TicksPerMillisecond) + subMsTicks);
            return true;
        }

        if (span[^1] is 's' or 'S')
        {
            var body = span[..^1];
            if (!TryParseFractionalNumber(body, out var wholeSec, out var fracTicks)) return false;
            return TryComposeSeconds(wholeSec, fracTicks, out time);
        }

        var firstColon = span.IndexOf(':');
        if (firstColon < 0)
        {
            // 纯秒数形式：SS / SS.fff
            if (!TryParseFractionalNumber(span, out var wholeSec, out var fracTicks)) return false;
            return TryComposeSeconds(wholeSec, fracTicks, out time);
        }

        var afterFirst = span[(firstColon + 1)..];
        var secondColon = afterFirst.IndexOf(':');
        if (secondColon < 0)
        {
            // MM:SS[.fff]
            if (!long.TryParse(span[..firstColon], NumberStyles.None, CultureInfo.InvariantCulture, out var mins))
                return false;
            if (!TryParseFractionalNumber(afterFirst, out var secs, out var fracTicks))
                return false;
            if (mins > (long.MaxValue - secs) / 60) return false;
            return TryComposeSeconds((mins * 60) + secs, fracTicks, out time);
        }

        var afterSecond = afterFirst[(secondColon + 1)..];
        if (afterSecond.IndexOf(':') >= 0) return false;

        // HH:MM:SS[.fff]
        if (!long.TryParse(span[..firstColon], NumberStyles.None, CultureInfo.InvariantCulture, out var hours))
            return false;
        if (!long.TryParse(afterFirst[..secondColon], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
            return false;
        if (!TryParseFractionalNumber(afterSecond, out var seconds, out var secFracTicks))
            return false;

        const long maxSeconds = long.MaxValue / TimeSpan.TicksPerSecond;
        if (hours > maxSeconds / 3600) return false;
        var hSec = hours * 3600;
        if (minutes > (maxSeconds - hSec) / 60) return false;
        var hmSec = hSec + (minutes * 60);
        if (seconds > maxSeconds - hmSec) return false;
        return TryComposeSeconds(hmSec + seconds, secFracTicks, out time);
    }

    private static bool TryComposeSeconds(long wholeSeconds, long fracTicks, out TimeSpan time)
    {
        time = default;
        if (wholeSeconds < 0 || fracTicks < 0 || fracTicks >= TimeSpan.TicksPerSecond) return false;
        var maxWhole = (TimeSpan.MaxValue.Ticks - fracTicks) / TimeSpan.TicksPerSecond;
        if (wholeSeconds > maxWhole) return false;
        time = TimeSpan.FromTicks((wholeSeconds * TimeSpan.TicksPerSecond) + fracTicks);
        return true;
    }

    private static bool TryParseFractionalNumber(ReadOnlySpan<char> span, out long whole, out long fracTicks)
    {
        whole = 0;
        fracTicks = 0;
        if (span.Length == 0) return false;

        var dot = span.IndexOf('.');
        if (dot < 0)
        {
            return long.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out whole);
        }

        var wholeSpan = span[..dot];
        var fracSpan = span[(dot + 1)..];
        if (fracSpan.Length == 0) return false;

        if (wholeSpan.Length > 0 && !long.TryParse(wholeSpan, NumberStyles.None, CultureInfo.InvariantCulture, out whole))
        {
            return false;
        }

        long scaled = 0;
        for (var i = 0; i < fracSpan.Length; i++)
        {
            var c = fracSpan[i];
            if (!char.IsAsciiDigit(c)) return false;
            if (i < 7)
            {
                scaled = (scaled * 10) + (c - '0');
            }
        }

        for (var i = fracSpan.Length; i < 7; i++)
        {
            scaled *= 10;
        }

        fracTicks = scaled;
        return true;
    }

    private static bool TryAddMilliseconds(TimeSpan baseTime, long addMs, out TimeSpan result)
    {
        result = default;
        if (addMs < 0 || baseTime < TimeSpan.Zero) return false;
        var remainingTicks = TimeSpan.MaxValue.Ticks - baseTime.Ticks;
        if (addMs > remainingTicks / TimeSpan.TicksPerMillisecond) return false;
        result = TimeSpan.FromTicks(baseTime.Ticks + (addMs * TimeSpan.TicksPerMillisecond));
        return true;
    }

    /// <summary>
    /// 译文时间戳与原文对齐的容差。
    ///
    /// 实测两边完全一致（都是 <c>[00:07.410]</c>），但不能赌这一点 ——
    /// 译文常由另一个投稿者上传，差几十毫秒就会让整首歌一行都配不上，
    /// 而那表现为"这首歌没有翻译"，与真的没有翻译无法区分。
    /// </summary>
    private static readonly TimeSpan MatchTolerance = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 解析译文 LRC，按时间排好序备查。
    /// 译文里的 <c>-</c> 是占位符（那一句不需要翻译，比如 "Hey Hey Hey"），当作没有。
    /// </summary>
    private static LyricLine[] ParseTranslations(string? translation, TimeSpan fallbackOffset)
    {
        if (string.IsNullOrWhiteSpace(translation)) return [];

        var offset = ReadOffset(translation) ?? fallbackOffset;
        var result = new List<(LyricLine Line, int Order)>();

        foreach (var rawLine in translation.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').TrimStart('\uFEFF');
            var matches = LeadingTimeTag().Matches(line);
            if (matches.Count == 0) continue;

            var last = matches[^1];
            var text = StripInlineTimeTags(line[(last.Index + last.Length)..]);

            // 保留占位时间，防止 500ms 内的下一句译文被借给本句。
            if (text == "-") text = "";

            foreach (Match m in matches)
            {
                if (TryReadTime(m, out var time))
                {
                    result.Add((new LyricLine(ApplyOffset(time, offset), text), result.Count));
                }
            }
        }

        return SortAndDeduplicateTranslations(result);
    }

    /// <summary>
    /// 按时间升序稳定排序并合并同时间戳译文条目：同一时刻既有空占位又有真实译文时保留非空译文，
    /// 避免 <see cref="MatchTranslation"/> 从左侧（time &lt; T）逼近时命中共同时刻的空占位而丢失译文。
    /// </summary>
    private static LyricLine[] SortAndDeduplicateTranslations(List<(LyricLine Line, int Order)> items)
    {
        if (items.Count == 0) return [];

        items.Sort(static (a, b) =>
        {
            var byTime = a.Line.Time.CompareTo(b.Line.Time);
            if (byTime != 0) return byTime;
            var byEmpty = (b.Line.Text.Length == 0).CompareTo(a.Line.Text.Length == 0);
            if (byEmpty != 0) return byEmpty;
            return a.Order.CompareTo(b.Order);
        });

        var deduped = new List<LyricLine>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var line = items[i].Line;
            if (deduped.Count > 0 && deduped[^1].Time == line.Time)
            {
                // 同时间戳已按「空行在前、非空在后、顺序递增」排好，用后者覆盖前者即可保真
                deduped[^1] = line;
            }
            else
            {
                deduped.Add(line);
            }
        }

        return [.. deduped];
    }

    private static TimeSpan? ReadOffset(string lrc)
    {
        foreach (var rawLine in lrc.Split('\n'))
        {
            var m = OffsetTag().Match(rawLine.TrimEnd('\r').TrimStart('\uFEFF'));
            if (m.Success && int.TryParse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture, out var ms))
            {
                return TimeSpan.FromMilliseconds(Math.Clamp(ms, -600_000, 600_000));
            }
        }
        return null;
    }

    private static TimeSpan ApplyOffset(TimeSpan time, TimeSpan offset)
    {
        // LRC 规范：offset > 0 表示歌词整体提前，即从标签时间中减去 offset
        var adjusted = time - offset;
        return adjusted < TimeSpan.Zero ? TimeSpan.Zero : adjusted;
    }

    /// <summary>找与 <paramref name="time"/> 最接近的译文，超出容差则没有。</summary>
    private static string? MatchTranslation(LyricLine[] translations, TimeSpan time)
    {
        if (translations.Length == 0) return null;

        // 二分找插入点，再比较左右两个候选 —— 逐个扫在长歌词上是 O(n²)
        int lo = 0, hi = translations.Length - 1, best = 0;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (translations[mid].Time <= time) { best = mid; lo = mid + 1; }
            else hi = mid - 1;
        }

        var candidate = translations[best];
        var delta = Abs(candidate.Time - time);

        if (best + 1 < translations.Length)
        {
            var next = translations[best + 1];
            var nextDelta = Abs(next.Time - time);
            if (nextDelta < delta || (nextDelta == delta && candidate.Text.Length == 0 && next.Text.Length > 0))
            {
                candidate = next;
                delta = nextDelta;
            }
        }

        return delta <= MatchTolerance && candidate.Text.Length > 0 ? candidate.Text : null;

        static TimeSpan Abs(TimeSpan value) => value < TimeSpan.Zero ? -value : value;
    }

    private static bool TryReadTime(Match m, out TimeSpan time)
    {
        time = default;

        if (!int.TryParse(m.Groups[1].ValueSpan, out var minutes)) return false;
        if (!int.TryParse(m.Groups[2].ValueSpan, out var seconds)) return false;

        var fraction = 0.0;
        if (m.Groups[3].Success)
        {
            var digits = m.Groups[3].ValueSpan;
            if (int.TryParse(digits, out var raw))
            {
                // 2 位是厘秒、3 位是毫秒，按位数定权重而不是硬编码除以 100
                fraction = raw / Math.Pow(10, digits.Length);
            }
        }

        time = TimeSpan.FromSeconds(((long)minutes * 60) + seconds + fraction);
        return true;
    }

    /// <summary>
    /// 定位 <paramref name="position"/> 时刻该显示的行。
    /// 返回最后一个时间 ≤ position 的行；还没到第一行时返回 null。
    ///
    /// 用二分而不是线性扫：这个函数每帧都可能被调，而长歌词有几百行。
    /// </summary>
    public static LyricLine? LineAt(LyricLine[] lines, TimeSpan position)
    {
        var index = IndexAt(lines, position);
        return index < 0 ? null : lines[index];
    }

    private static int IndexAt(LyricLine[] lines, TimeSpan position)
    {
        if (lines.Length == 0 || position < lines[0].Time) return -1;

        int lo = 0, hi = lines.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (lines[mid].Time <= position) lo = mid;
            else hi = mid - 1;
        }

        return lo;
    }

    private static readonly TimeSpan RoseGap = TimeSpan.FromSeconds(10);
    // 无显式空行（如常规 LRC / LRCLIB）遇到超长纯音乐间奏（两句起始间隔 >= 18s）：
    // 保留上一句展示 6s 后，剩余 >= 12s 仍自动进入 B1 玫瑰窗，避免整段 20-45s 间奏死挂上一句。
    private static readonly TimeSpan ImplicitInterludeGap = TimeSpan.FromSeconds(18);
    private static readonly TimeSpan ImplicitVocalHold = TimeSpan.FromSeconds(6);

    internal static (LyricLine? Line, LyricCue? Cue) ResolveDisplay(LyricLine[] lines, TimeSpan position)
    {
        var index = IndexAt(lines, position);
        if (index < 0) return default;
        if (string.IsNullOrWhiteSpace(lines[index].Text))
        {
            var next = index + 1;
            while (next < lines.Length && string.IsNullOrWhiteSpace(lines[next].Text)) next++;
            while (index >= 0 && string.IsNullOrWhiteSpace(lines[index].Text)) index--;
            if (index < 0 || next == lines.Length) return default; // intro / outro
            var start = lines[index + 1].Time;
            if (lines[next].Time - start >= RoseGap)
                return (null, new LyricCue(start, 0, lines[next].Time));
        }

        var current = lines[index];

        // 隐式超长间奏兜底（无显式空行的纯 LRC / LRCLIB，如电音 drop / 吉他独奏）：
        // 若与下一句非空歌词间隔 >= 18s，且已播放超过当前句 6s，自动进入玫瑰窗直至下一句开唱。
        if (!IsInstrumentalNotice(current.Text))
        {
            var nextIdx = index + 1;
            while (nextIdx < lines.Length && lines[nextIdx].Time == current.Time) nextIdx++;
            if (nextIdx < lines.Length
                && !string.IsNullOrWhiteSpace(lines[nextIdx].Text)
                && lines[nextIdx].Time - current.Time >= ImplicitInterludeGap)
            {
                var implicitStart = current.Time + ImplicitVocalHold;
                if (position >= implicitStart && lines[nextIdx].Time - implicitStart >= RoseGap)
                    return (null, new LyricCue(implicitStart, 0, lines[nextIdx].Time));
            }
        }

        // Derive the run from the master timeline. A seek, pause, late translation or
        // a second timestamp at the same instant must not increment a mutable counter.
        var count = 1;
        while (index > 0)
        {
            var time = lines[index].Time;
            while (index >= 0 && lines[index].Time == time) index--;
            if (index < 0) break;
            if (string.IsNullOrWhiteSpace(lines[index].Text))
            {
                while (index >= 0 && string.IsNullOrWhiteSpace(lines[index].Text)) index--;
                if (index < 0 || time - lines[index + 1].Time >= RoseGap) break;
            }
            else if (time - lines[index].Time >= ImplicitInterludeGap)
            {
                break;
            }
            if (!string.Equals(lines[index].Text, current.Text, StringComparison.Ordinal)) break;
            count++;
        }
        return (current, new LyricCue(current.Time, count));
    }

    /// <summary>
    /// 返回 <paramref name="lines"/> 中第一个严格大于 <paramref name="position"/> 的时间戳；
    /// 若数组为空或 <paramref name="position"/> 已到达/超过最后一行，则返回 null。
    ///
    /// 使用 O(log N) 二分查找，供播放调度器在即将换句前精确唤醒。
    /// </summary>
    public static TimeSpan? NextLineTime(LyricLine[] lines, TimeSpan position)
    {
        if (lines is not { Length: > 0 } || position >= lines[^1].Time) return null;

        int lo = 0, hi = lines.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (lines[mid].Time <= position) lo = mid + 1;
            else hi = mid;
        }

        return lines[lo].Time;
    }

    /// <summary>
    /// 按显示模式把一行歌词摊成岛体要画的两行。
    /// <c>Main</c> 是主行，<c>Sub</c> 为 null 表示单行。
    ///
    /// 单独摘成纯函数，是因为这里唯一真正会出错的地方 ——
    /// 「只显示译文」遇上没有译文的中文歌 —— 在界面上表现为**歌词整个空掉**，
    /// 和"前奏还没唱到"、"歌词没拉到"长得一模一样，事后根本分不出是哪一种。
    /// 摊成函数就能直接喂样本断言（见 WeatherProbe --lyrics）。
    ///
    /// 渲染层因此完全不知道有"翻译"这回事：它只画第一行和可选的第二行。
    /// </summary>
    public static (string? Main, string? Sub) Present(LyricLine? line, LyricTranslationMode mode)
    {
        if (line is not { } hit) return (null, null);

        // 空行（间奏 / 尾奏的清屏标记）：和"还没唱到第一句"一样返回 null，岛体淡出歌词、回到歌名
        if (string.IsNullOrWhiteSpace(hit.Text)) return (null, null);

        // 纯音乐中文提示行（如网易云「纯音乐，请欣赏」）自动统一展示为简洁英文单行
        if (IsInstrumentalNotice(hit.Text)) return (InstrumentalNoticeEnglish, null);

        return mode switch
        {
            LyricTranslationMode.OriginalOnly => (hit.Text, null),
            // 没有译文就回落到原文，而不是留空
            LyricTranslationMode.TranslationOnly => (hit.Translation ?? hit.Text, null),
            // 双行：译文为 null 时自动退化成单行，不必特判
            _ => (hit.Text, hit.Translation),
        };
    }
}
