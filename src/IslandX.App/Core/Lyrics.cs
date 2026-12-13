using System.Globalization;
using System.Text.RegularExpressions;

namespace IslandX.Core;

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
    /// 时间标签。分钟不限位数（有些长音频超过 99 分），秒两位，
    /// 小数 1–3 位全收：网易云给 3 位（[00:12.345]），多数 .lrc 是 2 位，
    /// 偶尔也有 1 位（[00:15.5]）—— 位数由 <see cref="TryReadTime"/> 换算，
    /// 收窄成 {2,3} 会把一位小数的整行静默丢掉。
    /// </summary>
    [GeneratedRegex(@"\[(\d+):(\d{2})(?:[.:](\d{1,6}))?\]", RegexOptions.CultureInvariant)]
    private static partial Regex TimeTag();

    /// <summary>LRC 全局偏移标签（单位毫秒，正数提前、负数延后）。</summary>
    [GeneratedRegex(@"^\s*\[offset\s*:\s*([+-]?\d+)\s*\]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OffsetTag();

    /// <summary>
    /// 制作信息行。LRC 里它们和歌词混在一起、也带时间戳，
    /// 但"作词 : 某某"、"录音工程 : 某某"、"合声编写 : 某某"显示在岛体上没有任何意义，滤掉。
    /// </summary>
    [GeneratedRegex(
        @"^\s*(作词|作曲|编曲|制作|统筹|策划|监制|出品|发行|版权|声明|鸣谢|录音|混音|母带|吉他|贝斯|鼓|键盘|弦乐|合声|和声|和音|人声|声乐|词|曲|词曲|OP|SP"
        + @"|lyricist|lyrics|composer|arranger|producer|mixing|mixed\s*by|mastering|mastered\s*by|recorded\s*by|vocal|guitar|bass|drums|keyboard)"
        + @"[^:：]{0,8}\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreditLine();

    /// <summary>
    /// 网易云逐字歌词（yrc）行头：<c>[startMs,durMs]正文</c>。
    /// 仅匹配非负毫秒整数，负值或非行头格式直接跳过。
    /// </summary>
    [GeneratedRegex(@"^\[(\d+),(\d+)\](.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex YrcLineTag();

    /// <summary>网易云逐字歌词行内字级时间标签：<c>(startMs,durMs,0)</c>。</summary>
    [GeneratedRegex(@"\(\d+,\d+,\d+\)", RegexOptions.CultureInvariant)]
    private static partial Regex YrcWordTag();

    private const long MaxTimeSpanMs = long.MaxValue / TimeSpan.TicksPerMillisecond;
    private const long MaxOffsetMs = 600_000;
    private const long MaxYrcStartMs = MaxTimeSpanMs - MaxOffsetMs;

    /// <summary>逐字歌词间奏清屏阈值：上一句唱完后距下一句开唱 ≥ 5s 时插入空行清屏。</summary>
    private static readonly TimeSpan InterludeClearGap = TimeSpan.FromMilliseconds(5000);

    /// <summary>逐字歌词尾奏清屏延后：最后一句唱完后多保留 1.5s 再淡出回歌名。</summary>
    private const long OutroClearDelayMs = 1500;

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
        var result = new List<LyricLine>();

        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var matches = TimeTag().Matches(line);
            if (matches.Count == 0) continue;

            // 正文在最后一个时间标签之后
            var last = matches[^1];
            var text = line[(last.Index + last.Length)..].Trim();

            // 只有时间戳、没有正文的行（[01:23.45]）**保留成空行**：它是 LRC 里"这一句唱完了"的标记，
            // 间奏 / 尾奏靠它把岛体上的上一句清掉。丢掉的话上一句会一直挂到下一句（或歌曲结束）。
            // 显示层见 Present：空行与"前奏还没唱到"走同一条路径，回落到歌名。
            if (text.Length > 0 && CreditLine().IsMatch(text)) continue;

            foreach (Match m in matches)
            {
                if (!TryReadTime(m, out var time)) continue;

                time = ApplyOffset(time, offset);
                result.Add(text.Length == 0
                    ? new LyricLine(time, "")
                    : new LyricLine(time, text, MatchTranslation(translations, time)));
            }
        }

        // 全是空行就等于没有歌词 —— 不能让调用方以为"拿到了"而不再显示歌名之外的东西
        if (!result.Exists(l => l.Text.Length > 0)) return [];

        // 稳定排序：同一时刻既有空行又有正文时，正文排在后面（LineAt 取最后一个 ≤ position 的），
        // 不让一个空标记把同时刻的真歌词吃掉。List.Sort 不稳定，所以把"是否为空"也纳入比较。
        result.Sort((a, b) =>
        {
            var byTime = a.Time.CompareTo(b.Time);
            if (byTime != 0) return byTime;
            return (b.Text.Length == 0).CompareTo(a.Text.Length == 0);
        });
        return [.. result];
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

            var text = YrcWordTag().Replace(m.Groups[3].Value, "").Trim();
            if (text.Length == 0 || CreditLine().IsMatch(text)) continue;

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
        for (var i = 0; i < vocal.Count; i++)
        {
            var current = vocal[i];
            result.Add(current.Line);

            if (current.DurationMs <= 0
                || !TryAddMilliseconds(current.Line.Time, current.DurationMs, out var lineEnd))
            {
                continue;
            }

            if (i + 1 < vocal.Count)
            {
                if (vocal[i + 1].Line.Time - lineEnd >= InterludeClearGap)
                {
                    result.Add(new LyricLine(lineEnd, ""));
                }
            }
            else if (TryAddMilliseconds(lineEnd, OutroClearDelayMs, out var outroClear))
            {
                result.Add(new LyricLine(outroClear, ""));
            }
        }

        return [.. result];
    }

    /// <summary>
    /// 优先解析逐字歌词（<c>yrc</c> + <c>ytlrc</c>）；若未能产出任何有效正文行，则回落到传统 <c>lrc</c> + <c>tlyric</c>。
    /// </summary>
    public static LyricLine[] ParseBest(string? yrc, string? ytlrc, string? lrc, string? tlyric)
    {
        var parsedYrc = ParseYrc(yrc, ytlrc, tlyric);
        if (Array.Exists(parsedYrc, static l => l.Text.Length > 0))
        {
            return parsedYrc;
        }

        return Parse(lrc, tlyric);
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
        var result = new List<LyricLine>();

        foreach (var rawLine in translation.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var matches = TimeTag().Matches(line);
            if (matches.Count == 0) continue;

            var last = matches[^1];
            var text = line[(last.Index + last.Length)..].Trim();

            // 保留占位时间，防止 500ms 内的下一句译文被借给本句。
            if (text == "-") text = "";

            foreach (Match m in matches)
            {
                if (TryReadTime(m, out var time))
                {
                    result.Add(new LyricLine(ApplyOffset(time, offset), text));
                }
            }
        }

        result.Sort((a, b) => a.Time != b.Time
            ? a.Time.CompareTo(b.Time)
            : (b.Text.Length == 0).CompareTo(a.Text.Length == 0));
        return [.. result];
    }

    private static TimeSpan? ReadOffset(string lrc)
    {
        foreach (var rawLine in lrc.Split('\n'))
        {
            var m = OffsetTag().Match(rawLine.TrimEnd('\r'));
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
            if (Abs(next.Time - time) < delta) { candidate = next; delta = Abs(next.Time - time); }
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
        if (lines.Length == 0 || position < lines[0].Time) return null;

        int lo = 0, hi = lines.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (lines[mid].Time <= position) lo = mid;
            else hi = mid - 1;
        }

        return lines[lo];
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
