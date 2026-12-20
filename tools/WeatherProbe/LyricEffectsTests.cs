using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using Shima.Rendering;

namespace WeatherProbe;

/// <summary>
/// B1「玫瑰之心」间奏与 R1「回声」重复歌词的纯逻辑 + 真实 WPF STA 渲染/过渡自检套件。
/// 支持可选导出关键帧 2x PNG（用于目视验收重唱回声、玫瑰彩窗与交接帧）。
/// </summary>
public static class LyricEffectsTests
{
    public static bool Run(string? shotDir = null)
    {
        Console.WriteLine("=== B1 玫瑰窗间奏与 R1 重复歌词回声自检 ===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ---- 1. Lyrics.ResolveDisplay：前奏 / 短间隔保留 / ≥10s 玫瑰窗 / 尾奏 / 重复计数 ----
        var lines = new LyricLine[]
        {
            new(TimeSpan.FromSeconds(5), "Say you'll stay", "说你会留下"),
            new(TimeSpan.FromSeconds(8), "Say you'll stay", "说你会留下"),
            new(TimeSpan.FromSeconds(11), ""), // 4s 短间隔（< 10s）：保留上一句，不切歌名、不进玫瑰窗
            new(TimeSpan.FromSeconds(15), "Say you'll stay", "说你会留下"),
            new(TimeSpan.FromSeconds(18), ""), // 12s 已知间奏（>= 10s）：进入 B1 玫瑰窗
            new(TimeSpan.FromSeconds(30), "Say you'll stay", "说你会留下"), // 跨 ≥10s 间奏后重唱计数清零回 x1
            new(TimeSpan.FromSeconds(34), "Don't go away", "别离开"),
            new(TimeSpan.FromSeconds(38), ""), // 尾奏空行：回归歌名
        };

        var intro = Lyrics.ResolveDisplay(lines, TimeSpan.FromSeconds(2));
        Check("前奏（首句前）返回空歌词与空 Cue（显示歌名）",
            intro.Line is null && intro.Cue is null,
            $"line={intro.Line?.Text}, cue={intro.Cue}");

        var first = Lyrics.ResolveDisplay(lines, TimeSpan.FromSeconds(6));
        var second = Lyrics.ResolveDisplay(lines, TimeSpan.FromSeconds(9));
        var shortGap = Lyrics.ResolveDisplay(lines, TimeSpan.FromSeconds(12.5));
        var third = Lyrics.ResolveDisplay(lines, TimeSpan.FromSeconds(16));
        Check("连续重复歌词正确累计 Repeat（x1 -> x2 -> 短间隔保留 x2 -> x3）",
            first.Line?.Text == "Say you'll stay" && first.Cue == new LyricCue(TimeSpan.FromSeconds(5), 1)
            && second.Line?.Text == "Say you'll stay" && second.Cue == new LyricCue(TimeSpan.FromSeconds(8), 2)
            && shortGap.Line?.Text == "Say you'll stay" && shortGap.Cue == new LyricCue(TimeSpan.FromSeconds(8), 2)
            && third.Line?.Text == "Say you'll stay" && third.Cue == new LyricCue(TimeSpan.FromSeconds(15), 3),
            $"1st={first.Cue}, 2nd={second.Cue}, gap={shortGap.Line?.Text}/{shortGap.Cue}, 3rd={third.Cue}");

        var rose = Lyrics.ResolveDisplay(lines, TimeSpan.FromSeconds(22));
        Check("已知间奏 >= 10s 进入 B1 玫瑰窗 Cue（Start=18s, End=30s）",
            rose.Line is null && rose.Cue == new LyricCue(TimeSpan.FromSeconds(18), 0, TimeSpan.FromSeconds(30)),
            $"line={rose.Line?.Text}, cue={rose.Cue}");

        var afterRose = Lyrics.ResolveDisplay(lines, TimeSpan.FromSeconds(31));
        var nextDistinct = Lyrics.ResolveDisplay(lines, TimeSpan.FromSeconds(35));
        var outro = Lyrics.ResolveDisplay(lines, TimeSpan.FromSeconds(39));
        Check("跨 >= 10s 间奏后重唱计数重置为 x1，不同句重置，尾奏回归歌名",
            afterRose.Line?.Text == "Say you'll stay" && afterRose.Cue == new LyricCue(TimeSpan.FromSeconds(30), 1)
            && nextDistinct.Line?.Text == "Don't go away" && nextDistinct.Cue == new LyricCue(TimeSpan.FromSeconds(34), 1)
            && outro.Line is null && outro.Cue is null,
            $"afterRose={afterRose.Cue}, next={nextDistinct.Cue}, outro={outro.Line?.Text}/{outro.Cue}");

        // ---- 2. YRC / TTML 逐字歌词长间奏空行自动衔接 B1 玫瑰窗 ----
        var yrcInterlude = """
            [5000,3000](5000,1500,0)First (6500,1500,0)line
            [20000,3000](20000,1500,0)Second (21500,1500,0)line
            """;
        var parsedYrc = Lyrics.ParseYrc(yrcInterlude);
        var yrcRose = Lyrics.ResolveDisplay(parsedYrc, TimeSpan.FromSeconds(12));
        Check("YRC 逐字歌词 >= 10s 间奏自动触发 B1 玫瑰窗（Start=8s, End=20s）",
            yrcRose.Line is null && yrcRose.Cue == new LyricCue(TimeSpan.FromSeconds(8), 0, TimeSpan.FromSeconds(20)),
            $"yrcRose={yrcRose.Line?.Text}/{yrcRose.Cue}");

        // 2b. 网易云 YRC 句尾超长空白占位（实测 Better Off (Alone, Pt. III) 真实样本）+ TTML 尾部空白 span + 无空行 LRC 超长间奏兜底
        var betterOffYrc = """
            [45140,21270](45140,270,0)I (45410,300,0)think (45710,120,0)you (45830,900,0)better (46730,840,0)come (47570,1710,0)along (49280,30,0) (49310,330,0)Can (49640,90,0)you (49730,330,0)make (50060,150,0)me (50210,480,0)feel (50690,1230,0)better(51920,14490,0) 
            [66410,6240](66410,450,0)This (66860,240,0)could (67100,450,0)be (67640,330,0)a (67970,510,0)good (68480,480,0)night
            """;
        var parsedBetterOff = Lyrics.ParseYrc(betterOffYrc);
        var boDuringVocal = Lyrics.ResolveDisplay(parsedBetterOff, TimeSpan.FromSeconds(50));
        var boDuringDrop = Lyrics.ResolveDisplay(parsedBetterOff, TimeSpan.FromSeconds(58));

        var paddedTtml = """
            <tt xmlns="http://www.w3.org/ns/ttml"><body><div>
              <p begin="00:10.000" end="00:30.000"><span begin="00:10.000" end="00:12.000">Hello </span><span begin="00:12.000" end="00:14.000">world</span><span begin="00:14.000" end="00:30.000">   </span></p>
              <p begin="00:30.000" end="00:34.000"><span begin="00:30.000" end="00:34.000">Next line</span></p>
            </div></body></tt>
            """;
        var parsedPaddedTtml = Lyrics.ParseTtml(paddedTtml);
        var ttmlRose = Lyrics.ResolveDisplay(parsedPaddedTtml, TimeSpan.FromSeconds(20));

        var noBlankLrc = Lyrics.Parse("""
            [00:10.00]Short gap line
            [00:22.00]Still normal twelve sec gap
            [01:02.00]Sing me to sleep now
            [01:28.00]Remember me now
            """);
        var lrcShortGapStays = Lyrics.ResolveDisplay(noBlankLrc, TimeSpan.FromSeconds(19));
        var lrcLongVocalHold = Lyrics.ResolveDisplay(noBlankLrc, TimeSpan.FromSeconds(65));
        var lrcLongImplicitRose = Lyrics.ResolveDisplay(noBlankLrc, TimeSpan.FromSeconds(72));

        Check("YRC 句尾超长空白裁剪、TTML 尾部空白 span 裁剪与无空行 LRC >=18s 隐式间奏均正确触发玫瑰窗",
            boDuringVocal.Line?.Text.Contains("better come along") == true
            && boDuringDrop.Line is null
            && boDuringDrop.Cue == new LyricCue(TimeSpan.FromMilliseconds(51920), 0, TimeSpan.FromMilliseconds(66410))
            && ttmlRose.Line is null
            && ttmlRose.Cue == new LyricCue(TimeSpan.FromSeconds(14), 0, TimeSpan.FromSeconds(30))
            && lrcShortGapStays.Line?.Text == "Short gap line" && lrcShortGapStays.Cue?.End is null
            && lrcLongVocalHold.Line?.Text == "Sing me to sleep now" && lrcLongVocalHold.Cue?.End is null
            && lrcLongImplicitRose.Line is null
            && lrcLongImplicitRose.Cue == new LyricCue(TimeSpan.FromSeconds(68), 0, TimeSpan.FromSeconds(88)),
            $"bo={boDuringDrop.Cue}, ttml={ttmlRose.Cue}, lrcShort={lrcShortGapStays.Cue}, lrcHold={lrcLongVocalHold.Cue}, lrcRose={lrcLongImplicitRose.Cue}");

        // 2c. V7-A 字母磁吸重组纯配对算法：多重合直飞 / 零重合领航字翻面 / 单重合补足领航字
        static KineticTitleLyricView.GlyphSlot[] MakeSlots(string s)
        {
            var list = new List<KineticTitleLyricView.GlyphSlot>();
            var en = System.Globalization.StringInfo.GetTextElementEnumerator(s);
            var idx = 0;
            while (en.MoveNext())
            {
                var g = en.GetTextElement();
                list.Add(new KineticTitleLyricView.GlyphSlot(g, idx * 10.0, 10.0, idx));
                idx++;
            }
            return [.. list];
        }

        var planEn = KineticTitleLyricView.ComputePlan(
            MakeSlots("Sing Me to Sleep"),
            MakeSlots("Wait a second, let me catch my breath"));
        var planZero = KineticTitleLyricView.ComputePlan(
            MakeSlots("Lemon"),
            MakeSlots("夢ならばどれほどよかったでしょう"));
        var planOne = KineticTitleLyricView.ComputePlan(
            MakeSlots("夜に駆ける"),
            MakeSlots("沈むように溶けてゆくように"));

        Check("V7-A ComputePlan：英文多重合纯直飞、英→日零重合启用 3–5 枚领航字翻面、少重合自动补齐且字数守恒",
            planEn.ExactMatchCount >= 5 && planEn.MorphFlipCount == 0
            && planZero.ExactMatchCount == 0 && planZero.MorphFlipCount is >= 3 and <= 5
            && planZero.Flights.Count + planZero.Falling.Count == "Lemon".Length
            && planZero.Flights.Count + planZero.Incoming.Count == "夢ならばどれほどよかったでしょう".Length
            && planOne.ExactMatchCount == 2 && planOne.MorphFlipCount == 1
            && planOne.Flights.Count == planOne.ExactMatchCount + planOne.MorphFlipCount,
            $"en=({planEn.ExactMatchCount}/{planEn.MorphFlipCount}), zero=({planZero.ExactMatchCount}/{planZero.MorphFlipCount}, src={planZero.Flights.Count + planZero.Falling.Count}, dst={planZero.Flights.Count + planZero.Incoming.Count}), one=({planOne.ExactMatchCount}/{planOne.MorphFlipCount})");

        // 2c-bis. Wave 3.4a：EvaluateOrganicSheen O(1) 单调游标逐 bit 等价性（0/边界/30m/2h/cap4095/回退/换种子）+ 原地复用流光画刷 0 差异
        {
            const uint seedA = 0x51A7BEEFu;
            const uint seedB = 0x51A7BEEFu ^ 0xA5A5A5A5u;
            InstrumentalPrism.OrganicSheenCursor cursor = default;
            var exactOk = true;
            var exactDetail = "";

            void AssertBitExact(double t, uint seed, string tag)
            {
                if (!exactOk) return;
                var expected = InstrumentalPrism.EvaluateOrganicSheen(t, seed);
                var actual = InstrumentalPrism.EvaluateOrganicSheen(t, seed, ref cursor);
                if (BitConverter.DoubleToInt64Bits(expected.Center) != BitConverter.DoubleToInt64Bits(actual.Center)
                    || BitConverter.DoubleToInt64Bits(expected.HalfWidth) != BitConverter.DoubleToInt64Bits(actual.HalfWidth)
                    || BitConverter.DoubleToInt64Bits(expected.Intensity) != BitConverter.DoubleToInt64Bits(actual.Intensity)
                    || BitConverter.DoubleToInt64Bits(expected.Tilt) != BitConverter.DoubleToInt64Bits(actual.Tilt)
                    || BitConverter.DoubleToInt64Bits(expected.Warmth) != BitConverter.DoubleToInt64Bits(actual.Warmth)
                    || expected.PassIndex != actual.PassIndex)
                {
                    exactOk = false;
                    exactDetail = $"mismatch at {tag} t={t}: exp={expected}, act={actual}";
                }
            }

            AssertBitExact(-1.0, seedA, "neg");
            AssertBitExact(double.NaN, seedA, "nan");
            AssertBitExact(double.PositiveInfinity, seedA, "inf");
            AssertBitExact(0.0, seedA, "zero");

            // 单调推进涵盖 0..10s 密集段边界、30 分钟 (1800s)、2 小时 (7200s) 与超上限 (30000s, pass==4095)
            for (var i = 0; i <= 200; i++)
                AssertBitExact(i * 0.13, seedA, $"dense-{i}");
            AssertBitExact(1800.0, seedA, "30m");
            AssertBitExact(1800.5, seedA, "30m+0.5");
            AssertBitExact(7200.0, seedA, "2h");
            AssertBitExact(7201.25, seedA, "2h+1.25");
            AssertBitExact(30_000.0, seedA, "cap4095");
            var hitCap = cursor.Pass == 4095;
            // 回退与换种子后必须重算并与无状态版本逐 bit 一致
            AssertBitExact(10.0, seedA, "rewind-10s");
            AssertBitExact(7200.0, seedA, "forward-2h-again");
            AssertBitExact(1800.0, seedB, "seedB-30m");
            AssertBitExact(1800.0, seedA, "seedA-30m");

            // 原地复用 LinearGradientBrush 与冻结 BuildInstrumentalGoldSheenBrush 完全同参且同一引用
            System.Windows.Media.LinearGradientBrush? reusable = null;
            var brushExact = true;
            foreach (var (light, track, age) in new[] { (0.0, false, 1.7), (1.0, false, 3.2), (0.0, true, 5.4), (1.0, true, 9.1) })
            {
                var sample = InstrumentalPrism.EvaluateOrganicSheen(age, seedA, ref cursor);
                var expectedBrush = IslandWindow.BuildInstrumentalGoldSheenBrush(light, sample, track);
                var prevRef = reusable;
                var actualBrush = IslandWindow.UpdateInstrumentalGoldSheenBrush(ref reusable, light, sample, track);
                if (prevRef is not null && !ReferenceEquals(prevRef, actualBrush)) brushExact = false;
                if (actualBrush.StartPoint != expectedBrush.StartPoint
                    || actualBrush.EndPoint != expectedBrush.EndPoint
                    || actualBrush.GradientStops.Count != expectedBrush.GradientStops.Count)
                {
                    brushExact = false;
                }
                else
                {
                    for (var s = 0; s < expectedBrush.GradientStops.Count; s++)
                    {
                        if (actualBrush.GradientStops[s].Color != expectedBrush.GradientStops[s].Color
                            || actualBrush.GradientStops[s].Offset != expectedBrush.GradientStops[s].Offset)
                        {
                            brushExact = false;
                        }
                    }
                }
            }

            Check("Wave 3.4a：EvaluateOrganicSheen O(1) 游标逐 bit 等价（0/30m/2h/cap4095/回退/换种子）且原地复用流光画刷零差异",
                exactOk && hitCap && brushExact,
                exactOk ? $"hitCap={hitCap}, brushExact={brushExact}" : exactDetail);
        }

        // 2d. Alan Walker AW-2 曲目识别、单曲去重键与极简墨迹时间轴纯函数核验
        var awMatches = AlanWalkerIntroView.IsAlanWalkerTrack("Sing Me to Sleep", "Alan Walker / Iselin Solheim")
            && AlanWalkerIntroView.IsAlanWalkerTrack("Better Off (Alone, Pt. III)", "Alan Walker / Dash Berlin / Vikkstar")
            && AlanWalkerIntroView.IsAlanWalkerTrack("Play", "K-391, Alan Walker, Tungevaag, Mangoo")
            && AlanWalkerIntroView.IsAlanWalkerTrack("Hymn for the Weekend (Alan Walker Remix)", "Coldplay")
            && AlanWalkerIntroView.IsAlanWalkerTrack("Faded", "艾伦·沃克")
            && !AlanWalkerIntroView.IsAlanWalkerTrack("See You Again", "Paul Walker")
            && !AlanWalkerIntroView.IsAlanWalkerTrack("Eye in the Sky", "Alan Parsons")
            && !AlanWalkerIntroView.IsAlanWalkerTrack("Test", "Alan Walkers")
            && !AlanWalkerIntroView.IsAlanWalkerTrack("Nocturne", "Miruku");

        var awDedupSame = AlanWalkerIntroView.BuildTrackDedupKey("Sing Me to Sleep", "Alan Walker")
            == AlanWalkerIntroView.BuildTrackDedupKey(" sing me to sleep ", "Alan Walker / Iselin Solheim");

        var f0 = AlanWalkerIntroView.EvaluateFrame(0.0);
        var fDrawA = AlanWalkerIntroView.EvaluateFrame(0.45);
        var fPause = AlanWalkerIntroView.EvaluateFrame(0.75);
        var fDrawW = AlanWalkerIntroView.EvaluateFrame(1.25);
        var fDwell = AlanWalkerIntroView.EvaluateFrame(1.85);
        var fHand = AlanWalkerIntroView.EvaluateFrame(2.34);
        var fDone = AlanWalkerIntroView.EvaluateFrame(2.60);

        Check("AW-2 曲目匹配（含合作/Remix/中文且拒误配）、去重键与手绘停顿/呼吸弧/交接时间轴精确一致",
            awMatches && awDedupSame
            && f0.StrokeAProgress == 0 && f0.StrokeWProgress == 0 && f0.ArcProgress == 0 && f0.AwAlpha == 1 && f0.MediaInOpacity == 0 && !f0.InHandoff
            && fDrawA.StrokeAProgress is > 0.2 and < 0.85 && fDrawA.StrokeWProgress == 0 && fDrawA.ArcProgress == 0
            && fPause.StrokeAProgress >= 0.999 && fPause.StrokeWProgress == 0
            && fDrawW.StrokeAProgress >= 0.999 && fDrawW.StrokeWProgress is > 0.4 and < 0.95 && fDrawW.ArcProgress > 0.1
            && fDwell.StrokeAProgress >= 0.999 && fDwell.StrokeWProgress >= 0.999 && fDwell.ArcProgress >= 0.999 && fDwell.AwAlpha == 1 && fDwell.MediaInOpacity == 0 && !fDwell.InHandoff
            && fHand.InHandoff && fHand.AwAlpha < 0.2 && fHand.MediaInOpacity > 0.1
            && fDone.Completed && fDone.AwAlpha == 0 && fDone.MediaInOpacity == 1,
            $"match={awMatches}, dedup={awDedupSame}, drawA=({fDrawA.StrokeAProgress:F2},{fDrawA.StrokeWProgress:F2}), pause=({fPause.StrokeAProgress:F2},{fPause.StrokeWProgress:F2}), drawW=({fDrawW.StrokeWProgress:F2},{fDrawW.ArcProgress:F2}), hand=({fHand.AwAlpha:F2},{fHand.MediaInOpacity:F2}), done={fDone.Completed}");

        // 2e. 花譜（KAF）K01 绯樱星轨多语种（中/英/日）曲目匹配、艺人优先仲裁与花瓣/回旋/花心/文字时间轴核验
        var kafPositive = KafIntroView.IsKafTrack("不可解", "花谱")
            && KafIntroView.IsKafTrack("過去を喰らう", "花譜")
            && KafIntroView.IsKafTrack("過去を喰らう", "虚拟歌手花谱")
            && KafIntroView.IsKafTrack("【花谱】糸", "Various Artists")
            && KafIntroView.IsKafTrack("トウキョウ・シャンディ・ランデヴ (feat. 花譜, ツミキ)", "MAISONdes")
            && KafIntroView.IsKafTrack("魔女", "花譜×理芽")
            && KafIntroView.IsKafTrack("Past-Eating", "KAF")
            && KafIntroView.IsKafTrack("Answer", "Kaf")
            && KafIntroView.IsKafTrack("Deep Love", "kaf / Tsumiki")
            && KafIntroView.IsKafTrack("過去を喰らう", "花譜 -KAF-")
            && KafIntroView.IsKafTrack("Heart", "ＫＡＦ")
            && KafIntroView.IsKafTrack("Tokyo Shandy Rendez-vous (feat. KAF)", "MAISONdes")
            && KafIntroView.IsKafTrack("糸", "かふ")
            && KafIntroView.IsKafTrack("糸", "カフ")
            && KafIntroView.IsKafTrack("魔女", "かふ・理芽")
            && KafIntroView.IsKafTrack("糸", "花譜 (かふ)")
            && KafIntroView.IsKafTrack("糸 (feat. かふ)", "カンザキイオリ")
            && KafIntroView.IsKafTrack("糸 (feat. カフ)", "カンザキイオリ");

        var kafNegative = !KafIntroView.IsKafTrack("フォニイ", "ツミキ feat. KAFU")
            && !KafIntroView.IsKafTrack("Phony", "Tsumiki feat. 可不")
            && !KafIntroView.IsKafTrack("Metamorphosis", "Franz Kafka")
            && !KafIntroView.IsKafTrack("Kaffee", "Skaf")
            && !KafIntroView.IsKafTrack("カフェで聴く音楽", "Lo-Fi Girl")
            && !KafIntroView.IsKafTrack("カフカ", "シシド・カフカ")
            && !KafIntroView.IsKafTrack("カフスボタン", "Other Artist")
            && !KafIntroView.IsKafTrack("かふんしょう", "Other Artist")
            && !KafIntroView.IsKafTrack("かふう", "たかふみ")
            && !KafIntroView.IsKafTrack("カフー", "沖縄三線")
            && !KafIntroView.IsKafTrack("百花谱", "国风堂")
            && !KafIntroView.IsKafTrack("梅花譜", "古筝名曲")
            && !KafIntroView.IsKafTrack("Nocturne", "Miruku");

        var artistPriorityOk = IslandWindow.ResolveArtistIntroKind("Faded (Alan Walker Cover)", "花譜") == IslandWindow.ArtistIntroKind.Kaf
            && IslandWindow.ResolveArtistIntroKind("過去を喰らう (KAF Remix)", "Alan Walker") == IslandWindow.ArtistIntroKind.AlanWalker
            && IslandWindow.ResolveArtistIntroKind("Hymn for the Weekend (Alan Walker Remix)", "Coldplay") == IslandWindow.ArtistIntroKind.AlanWalker
            && IslandWindow.ResolveArtistIntroKind("トウキョウ・シャンディ・ランデヴ (feat. 花譜, ツミキ)", "MAISONdes") == IslandWindow.ArtistIntroKind.Kaf;

        var k0 = KafIntroView.EvaluateFrame(0.0);
        var kBloom = KafIntroView.EvaluateFrame(0.35);
        var kOvershoot = KafIntroView.EvaluateFrame(0.42);
        var kCore = KafIntroView.EvaluateFrame(1.05);
        var kTextMid = KafIntroView.EvaluateFrame(1.45);
        var kTextDone = KafIntroView.EvaluateFrame(1.95);
        var kDwell = KafIntroView.EvaluateFrame(2.75);
        var kHand = KafIntroView.EvaluateFrame(3.64);
        var kDone = KafIntroView.EvaluateFrame(3.90);

        Check("花譜 K01 多语种（中/英/日）匹配与防误伤、艺人优先仲裁及花开/回旋/花心/去模糊文字时间轴精确一致",
            kafPositive && kafNegative && artistPriorityOk
            && k0.Petal0Opacity == 0 && k0.Petal4Opacity == 0 && Math.Abs(k0.FlowerRotationDeg + 60.0) < 0.01 && k0.CoreOpacity == 0 && k0.TextOpacity == 0 && k0.LogoAlpha == 1 && k0.MediaInOpacity == 0 && !k0.InHandoff
            && kBloom.Petal0Opacity > 0.6 && kBloom.Petal1Opacity > 0.2 && kBloom.Petal3Opacity == 0 && kBloom.Petal4Opacity == 0 && kBloom.FlowerRotationDeg is > -60.0 and < 0.0
            && kOvershoot.Petal0Scale > 1.01
            && kCore.CoreOpacity is > 0.1 and < 0.95 && kCore.TextOpacity == 0
            && kTextMid.Petal4Scale >= 0.999 && kTextMid.CoreOpacity >= 0.999 && kTextMid.TextOpacity is > 0.3 and < 0.98 && kTextMid.TextOffsetX is > -10.0 and < 0.0 && kTextMid.TextBlurRadius > 0.1
            && kTextDone.TextOpacity >= 0.999 && Math.Abs(kTextDone.TextOffsetX) < 0.01 && kTextDone.TextBlurRadius == 0 && kTextDone.FlowerRotationDeg is > -6.0 and < -0.05
            && Math.Abs(kDwell.FlowerRotationDeg) < 0.01 && kDwell.LogoAlpha == 1 && kDwell.MediaInOpacity == 0 && !kDwell.InHandoff
            && kHand.InHandoff && kHand.LogoAlpha < 0.2 && kHand.LogoScale < 0.99 && kHand.MediaInOpacity > 0.1
            && kDone.Completed && kDone.LogoAlpha == 0 && kDone.MediaInOpacity == 1,
            $"pos={kafPositive}, neg={kafNegative}, prio={artistPriorityOk}, bloom=({kBloom.Petal0Opacity:F2},{kBloom.Petal3Opacity:F2}), over={kOvershoot.Petal0Scale:F3}, core={kCore.CoreOpacity:F2}, textMid=({kTextMid.TextOpacity:F2},{kTextMid.TextOffsetX:F2},{kTextMid.TextBlurRadius:F2}), rot195={kTextDone.FlowerRotationDeg:F2}, hand=({kHand.LogoAlpha:F2},{kHand.MediaInOpacity:F2}), done={kDone.Completed}");

        // 2f. V1 光虹展幕（Prismatic Unfurl）彩窗退场时间轴纯函数核验
        var v1ZeroOverlap = true;
        for (var ms = 0; ms <= 760; ms += 5)
        {
            var sf = RoseExitPrismView.EvaluateFrame(ms / 1000.0);
            if (sf.RoseOpacity > 0.001 && sf.SlotOpacity > 0.001)
                v1ZeroOverlap = false;
        }
        var r0 = RoseExitPrismView.EvaluateFrame(0.0);
        var rGather = RoseExitPrismView.EvaluateFrame(0.15);
        var rPreOpen = RoseExitPrismView.EvaluateFrame(0.28);
        var rBeamPeak = RoseExitPrismView.EvaluateFrame(0.42);
        var rDone = RoseExitPrismView.EvaluateFrame(0.74);

        Check("V1 光虹展幕彩窗退场：全程零重影、顺旋凝光、光棱波前展幕、封面同色余晖与 0.74s 完播归零",
            v1ZeroOverlap
            && r0.RoseOpacity == 1.0 && r0.RoseScale == 1.0 && r0.RoseRotationDeg == 0.0 && r0.SlotOpacity == 0.0 && r0.BeamAlpha == 0.0
            && rGather.RoseOpacity is > 0.2 and < 0.9 && rGather.RoseRotationDeg is > 10.0 and < 26.0 && rGather.RoseSparkBoost > 1.4 && rGather.BeamAlpha > 0.1 && rGather.SlotOpacity == 0.0
            && rPreOpen.RoseOpacity == 0.0 && rPreOpen.SlotOpacity >= 0.999 && rPreOpen.BeamAlpha > 0.5
            && rBeamPeak.BeamAlpha > 0.6 && rBeamPeak.BeamSpanFraction > 0.9 && rBeamPeak.ArtGoldRimOpacity > 0.3 && rBeamPeak.LyricRevealFraction is > 0.4 and < 1.0
            && rDone.Completed && rDone.BeamAlpha == 0.0 && rDone.ArtGoldRimOpacity == 0.0 && rDone.ArtOpacity == 1.0 && rDone.SlotOpacity == 1.0 && rDone.SpectrumOpacity == 1.0,
            $"zeroOverlap={v1ZeroOverlap}, gather=(op={rGather.RoseOpacity:F2},rot={rGather.RoseRotationDeg:F1},spark={rGather.RoseSparkBoost:F2},beam={rGather.BeamAlpha:F2}), preOpen=(rose={rPreOpen.RoseOpacity:F2},slot={rPreOpen.SlotOpacity:F2}), peak=(beam={rBeamPeak.BeamAlpha:F2},rim={rBeamPeak.ArtGoldRimOpacity:F2}), done={rDone.Completed}");

        // 2g. 初音未来（Hatsune Miku）M04 青瓷折光多语种（中/日/英）曲目匹配、三艺人优先仲裁与双翼/折面/星芒/玫红细边时间轴核验
        var mikuPositive = MikuIntroView.IsMikuTrack("千本樱", "初音未来")
            && MikuIntroView.IsMikuTrack("千本櫻", "初音未來")
            && MikuIntroView.IsMikuTrack("ワールドイズマイン", "初音ミク")
            && MikuIntroView.IsMikuTrack("メルト", "はつねみく")
            && MikuIntroView.IsMikuTrack("消失", "ハツネミク")
            && MikuIntroView.IsMikuTrack("ゴーストルール", "DECO*27 / ミク")
            && MikuIntroView.IsMikuTrack("マトリョシカ", "ミク・GUMI")
            && MikuIntroView.IsMikuTrack("Tell Your World", "livetune feat. Hatsune Miku")
            && MikuIntroView.IsMikuTrack("World Is Mine", "Miku Hatsune")
            && MikuIntroView.IsMikuTrack("Senbonzakura", "ＭＩＫＵ")
            && MikuIntroView.IsMikuTrack("Vampire", "DECO*27, Miku")
            && MikuIntroView.IsMikuTrack("Melt", "Miku V4X")
            && MikuIntroView.IsMikuTrack("Tell Your World (feat. 初音未来)", "livetune")
            && MikuIntroView.IsMikuTrack("Sand Planet (feat. Hatsune Miku)", "Hachi")
            && MikuIntroView.IsMikuTrack("Miku", "Anamanaguchi");

        var mikuNegative = !MikuIntroView.IsMikuTrack("Shocking Blue", "Miku Ito")
            && !MikuIntroView.IsMikuTrack("Plunderer", "Miku Itou")
            && !MikuIntroView.IsMikuTrack("Colorful", "Miku Sawai")
            && !MikuIntroView.IsMikuTrack("Asphyxia", "Miku Nakamura")
            && !MikuIntroView.IsMikuTrack("God Knows", "Mikuru Asahina")
            && !MikuIntroView.IsMikuTrack("Arcade", "Komiku")
            && !MikuIntroView.IsMikuTrack("Test", "Mikuo")
            && !MikuIntroView.IsMikuTrack("コミックソング", "Other Artist")
            && !MikuIntroView.IsMikuTrack("ダイナミクス", "ミクサー")
            && !MikuIntroView.IsMikuTrack("Nocturne", "Miruku");

        var mikuPrioOk = IslandWindow.ResolveArtistIntroKind("千本桜 (feat. 初音ミク Cover)", "花譜") == IslandWindow.ArtistIntroKind.Kaf
            && IslandWindow.ResolveArtistIntroKind("Faded (Alan Walker Cover)", "初音ミク") == IslandWindow.ArtistIntroKind.Miku
            && IslandWindow.ResolveArtistIntroKind("過去を喰らう (KAF Cover)", "Hatsune Miku") == IslandWindow.ArtistIntroKind.Miku
            && IslandWindow.ResolveArtistIntroKind("Tell Your World (feat. 初音未来)", "livetune") == IslandWindow.ArtistIntroKind.Miku;

        var m0 = MikuIntroView.EvaluateFrame(0.0);
        var mFold = MikuIntroView.EvaluateFrame(0.50);
        var mMid = MikuIntroView.EvaluateFrame(1.25);
        var mDwell = MikuIntroView.EvaluateFrame(2.20);
        var mHand = MikuIntroView.EvaluateFrame(3.34);
        var mDone = MikuIntroView.EvaluateFrame(3.60);

        Check("初音未来 M04 青瓷折光：中/日/英匹配与防误伤、三艺人优先仲裁及双翼/折面/星芒/玫红/文字时间轴精确一致",
            mikuPositive && mikuNegative && mikuPrioOk
            && m0.UnfoldProgress == 0 && m0.FacetProgress == 0 && m0.StarProgress == 0 && m0.AccentProgress == 0 && m0.TextOpacity == 0 && m0.LogoAlpha == 1 && m0.MediaInOpacity == 0 && !m0.InHandoff
            && mFold.UnfoldProgress is > 0.5 and < 1.0 && mFold.FacetProgress is > 0.05 and < 0.6 && mFold.StarProgress == 0 && mFold.TextOpacity == 0
            && mMid.UnfoldProgress >= 0.999 && mMid.FacetProgress is > 0.7 and < 1.0 && mMid.StarProgress is > 0.7 and < 1.0 && mMid.AccentProgress > 0.5 && mMid.TextOpacity is > 0.3 and < 0.98 && mMid.TextBlurRadius > 0.1
            && mDwell.UnfoldProgress >= 0.999 && mDwell.FacetProgress >= 0.999 && mDwell.StarProgress >= 0.999 && mDwell.AccentProgress >= 0.999 && mDwell.TextOpacity >= 0.999 && mDwell.TextBlurRadius == 0 && mDwell.LogoAlpha == 1 && mDwell.MediaInOpacity == 0 && !mDwell.InHandoff
            && mHand.InHandoff && mHand.LogoAlpha < 0.2 && mHand.LogoScale < 0.99 && mHand.MediaInOpacity > 0.1
            && mDone.Completed && mDone.LogoAlpha == 0 && mDone.MediaInOpacity == 1,
            $"pos={mikuPositive}, neg={mikuNegative}, prio={mikuPrioOk}, fold=({mFold.UnfoldProgress:F2},{mFold.FacetProgress:F2}), mid=(star={mMid.StarProgress:F2},accent={mMid.AccentProgress:F2},txt={mMid.TextOpacity:F2},blur={mMid.TextBlurRadius:F2}), hand=({mHand.LogoAlpha:F2},{mHand.MediaInOpacity:F2}), done={mDone.Completed}");

        // ---- 2e. H1 开场后歌名滑出统一曲线数学校验（单曲线防撞边、16px 柔边出清、短/中/超长标题与空标题） ----
        {
            var curveMonotonic = true;
            var prevE = -1.0;
            for (var i = 0; i <= 50; i++)
            {
                var u = i / 50.0;
                var e = ArtistIntroTitleSlideView.CubicBezier(u, 0.32, 0.72, 0.0, 1.0);
                if (!double.IsFinite(e) || e < prevE - 1e-9 || e < 0.0 || e > 1.0)
                    curveMonotonic = false;
                prevE = e;
            }

            var noBumpAll = true;
            var minClearanceSeen = double.PositiveInfinity;
            var scenarios = new (double ExtStart, double IntroW, double Left, double Right, double TitleW)[]
            {
                (ArtistIntroTitleSlideView.KafExtendStartSeconds, KafIntroView.TargetPillWidth, -62.0, 62.0, 96.0),
                (ArtistIntroTitleSlideView.KafExtendStartSeconds, KafIntroView.TargetPillWidth, -62.0, 62.0, 18.0),
                (ArtistIntroTitleSlideView.KafExtendStartSeconds, KafIntroView.TargetPillWidth, -62.0, 62.0, 420.0),
                (ArtistIntroTitleSlideView.MikuExtendStartSeconds, MikuIntroView.TargetPillWidth, -80.0, 80.0, 52.0),
                (ArtistIntroTitleSlideView.MikuExtendStartSeconds, MikuIntroView.TargetPillWidth, -80.0, 80.0, 380.0),
                (ArtistIntroTitleSlideView.AlanWalkerExtendStartSeconds, AlanWalkerIntroView.TargetPillWidth, -24.5, 24.5, 46.0),
                (ArtistIntroTitleSlideView.AlanWalkerExtendStartSeconds, AlanWalkerIntroView.TargetPillWidth, -24.5, 24.5, 160.0),
            };
            foreach (var s in scenarios)
            {
                for (var step = 0; step <= 50; step++)
                {
                    var tSample = s.ExtStart + (ArtistIntroTitleSlideView.ExtendDurationSeconds * (step / 50.0));
                    var f = ArtistIntroTitleSlideView.EvaluateH1Frame(
                        tSample, s.ExtStart, s.IntroW, 58.0, s.IntroW, 58.0, 480.0,
                        s.Left, s.Right, s.TitleW, hasTitle: true);
                    minClearanceSeen = Math.Min(minClearanceSeen, f.RightClearance);
                    if (f.RightClearance <= 0.5 || f.PillWidth > 480.01 || Math.Abs(f.PillHeight - 58.0) > 1e-4)
                        noBumpAll = false;
                }
            }

            var kafSettled = ArtistIntroTitleSlideView.EvaluateH1Frame(
                ArtistIntroTitleSlideView.KafExtendStartSeconds + ArtistIntroTitleSlideView.ExtendDurationSeconds + 0.2,
                ArtistIntroTitleSlideView.KafExtendStartSeconds,
                KafIntroView.TargetPillWidth, 58.0, KafIntroView.TargetPillWidth, 58.0, 480.0,
                -62.0, 62.0, 96.0, hasTitle: true);
            var settledClean = kafSettled.InDwell
                && Math.Abs(kafSettled.LockScale - ArtistIntroTitleSlideView.LockScaleEnd) < 1e-4
                && Math.Abs(kafSettled.PillHeight - ArtistIntroTitleSlideView.ExpandedPillHeight) < 1e-4
                && kafSettled.TitleX >= kafSettled.RevealEdgeX + ArtistIntroTitleSlideView.FeatherWidth + 1.5
                && kafSettled.RightClearance >= 24.0
                && kafSettled.TitleAlpha >= 0.999;

            var emptyTitle = ArtistIntroTitleSlideView.EvaluateH1Frame(
                ArtistIntroTitleSlideView.KafExtendStartSeconds + 0.8,
                ArtistIntroTitleSlideView.KafExtendStartSeconds,
                KafIntroView.TargetPillWidth, 58.0, KafIntroView.TargetPillWidth, 58.0, 480.0,
                -62.0, 62.0, 0.0, hasTitle: false);
            var emptySafe = !emptyTitle.HasTitle
                && Math.Abs(emptyTitle.PillWidth - KafIntroView.TargetPillWidth) < 1e-4
                && emptyTitle.TitleAlpha == 0.0
                && emptyTitle.LockCenterX == 0.0;

            Check("H1 统一曲线歌名滑出数学：bezier 单调、全场景全程右侧余量 > 0 不撞边、定格完整越过 16px 柔边且空标题静默居中",
                curveMonotonic && noBumpAll && settledClean && emptySafe,
                $"mono={curveMonotonic}, noBump={noBumpAll}(minClear={minClearanceSeen:F1}), settled={settledClean}(dx={kafSettled.TitleX - kafSettled.RevealEdgeX:F1},clr={kafSettled.RightClearance:F1}), empty={emptySafe}");
        }

        // ---- 3. OpeningAfterInterlude & ActivityScheduler 视觉去重不吞 Cue / Pre-open ----
        var roseMidAct = new IslandActivity
        {
            Id = "media:current",
            ProviderId = "media",
            Title = "Nocturne",
            Subtitle = "Miruku",
            IsPlaying = true,
            Cue = new LyricCue(TimeSpan.FromSeconds(18), 0, TimeSpan.FromSeconds(30)),
            LyricPosition = TimeSpan.FromMilliseconds(25_000),
            WantsMainSlot = true,
        };
        var selection = CheckRoseSelection(roseMidAct);
        Check("六款彩窗按间奏独立抽取，暂停、拖动及通知覆盖不重抽，切歌和再次进入重新抽取", selection.ok, selection.detail);
        var roseOpenAct = roseMidAct with { LyricPosition = TimeSpan.FromMilliseconds(29_750) };
        Check("OpeningAfterInterlude 仅在间奏结束前 <= 280ms 亮起",
            !roseMidAct.OpeningAfterInterlude && roseOpenAct.OpeningAfterInterlude,
            $"mid={roseMidAct.OpeningAfterInterlude}, open={roseOpenAct.OpeningAfterInterlude}");

        using (var sched = new ActivityScheduler())
        {
            var fake = new FakeMediaProvider();
            sched.Register(fake);
            var notifyCount = 0;
            sched.WinnerChanged += _ => Interlocked.Increment(ref notifyCount);

            var repeat1 = roseMidAct with
            {
                Lyric = "Say you'll stay",
                LyricSub = "说你会留下",
                Cue = new LyricCue(TimeSpan.FromSeconds(5), 1),
                LyricPosition = TimeSpan.FromSeconds(5.1),
            };
            var repeat2 = repeat1 with
            {
                Cue = new LyricCue(TimeSpan.FromSeconds(8), 2),
                LyricPosition = TimeSpan.FromSeconds(8.1),
            };
            fake.Push(repeat1);
            fake.Push(repeat1 with { LyricPosition = TimeSpan.FromSeconds(5.5) }); // 同 Cue 只走时间不重发
            var afterSameCue = notifyCount;
            fake.Push(repeat2); // 同文案但 Cue Repeat 变为 2 必须重发
            var afterRepeat2 = notifyCount;
            fake.Push(roseMidAct);
            var afterRoseStart = notifyCount;
            fake.Push(roseMidAct with { LyricPosition = TimeSpan.FromMilliseconds(25_500) }); // 间奏中途只更新 Peek 不重发视觉通知
            var afterRoseTick = notifyCount;
            var peekedPos = sched.Peek()?.LyricPosition;
            fake.Push(roseOpenAct); // 临近结束 <= 230ms 触发 OpeningAfterInterlude 通知
            var afterRoseOpen = notifyCount;

            Check("ActivityScheduler 准确区分同句重唱/间奏预展开通知与间奏内静默 Peek 更新",
                afterSameCue == 1
                && afterRepeat2 == 2
                && afterRoseStart == 3
                && afterRoseTick == 3
                && peekedPos == TimeSpan.FromMilliseconds(25_500)
                && afterRoseOpen == 4,
                $"counts=({afterSameCue},{afterRepeat2},{afterRoseStart},{afterRoseTick},{afterRoseOpen}), peek={peekedPos}");
        }

        // ---- 4. 真实 WPF STA 渲染与交接帧验证（重唱回声 -> 玫瑰窗 -> 下一句 -> 暂停/切歌） ----
        var staResults = RunStaUiChecks(shotDir);
        foreach (var (name, ok, detail) in staResults)
            Check(name, ok, detail);

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static List<(string Name, bool Ok, string Detail)> RunStaUiChecks(string? shotDir)
    {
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
                else
                {
                    Application.Current.Resources["IconFont"] ??= new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    Application.Current.Resources["UiFont"] ??= new FontFamily("Microsoft YaHei UI, Segoe UI");
                }

                if (!string.IsNullOrWhiteSpace(shotDir))
                    Directory.CreateDirectory(shotDir);

                var response = CheckRoseSpectrum(shotDir);
                results.Add(("真实 FFT 驱动六款彩窗，只有点亮的刻度向内伸缩", response.ok, response.detail));
                var arrival = CheckRoseArrival();
                results.Add(("教堂彩窗从十二点整瓣渐亮，另五款逐瓣伸展到位，主瓣不补闪，瓣间珠到点渐亮，两翼圆点平滑长大", arrival.ok, arrival.detail));
                var exits = CheckRoseExitColors(shotDir);
                results.Add(("六款彩窗退场光晕与封面同色，切换深浅主题保留窗格色", exits.ok, exits.detail));
                var glass = CheckRoseGlass(shotDir);
                results.Add(("六款彩窗 2× 渲染，每款五个进度、满窗亮度和回拖复现", glass.ok, glass.detail));

                var win = new IslandWindow();
                try
                {
                    var nowMs = 100_000L;
                    win.ClockMsOverrideForTest = () => nowMs;
                    win.Width = 880;
                    win.Height = 200;

                    var cover = CreateCoverBitmap();
                    var baseAct = new IslandActivity
                    {
                        Id = "media:current",
                        ProviderId = "media",
                        Priority = ActivityPriority.Normal,
                        Title = "Nocturne",
                        Subtitle = "Miruku",
                        Artwork = cover,
                        IsPlaying = true,
                        HasTransportControls = true,
                        WantsMainSlot = true,
                    };

                    // 4a. 首句 -> 重唱 x2（触发 R1 回声 + 弹性角标）-> 回声自然结束
                    var line1 = baseAct with
                    {
                        Lyric = "Say you'll stay",
                        LyricSub = "说你会留下",
                        Cue = new LyricCue(TimeSpan.FromSeconds(5), 1),
                        LyricPosition = TimeSpan.FromSeconds(5.05),
                    };
                    win.SetActivityForTest(line1);
                    LayoutWindow(win);
                    StepFrames(win, ref nowMs, 90);

                    var line2 = baseAct with
                    {
                        Lyric = "Say you'll stay",
                        LyricSub = "说你会留下",
                        Cue = new LyricCue(TimeSpan.FromSeconds(8), 2),
                        LyricPosition = TimeSpan.FromSeconds(8.05),
                    };
                    win.SetActivityForTest(line2);
                    StepFrames(win, ref nowMs, 15); // ~240ms: 回声正扩散，角标正弹出

                    var echoMidOpacity = win.LyricEcho.Opacity;
                    var echoMidScale = win.EchoScale.ScaleX;
                    var badgeRepeat2 = Math.Max(win.LyricA.RepeatCount, win.LyricB.RepeatCount);
                    if (!string.IsNullOrWhiteSpace(shotDir))
                        SaveShot(win, Path.Combine(shotDir, "01-r1-echo-x2.png"));

                    StepFrames(win, ref nowMs, 60); // 越过 900ms：回声彻底清零，角标留存 ×2
                    var echoEndedOpacity = win.LyricEcho.Opacity;

                    results.Add((
                        "STA 4a. R1 回声重唱：x2 弹出扩散残影并在 900ms 后干净归零且保留角标",
                        echoMidOpacity > 0.05 && echoMidOpacity < 0.55
                        && echoMidScale > 1.05 && echoMidScale < 1.28
                        && badgeRepeat2 == 2
                        && echoEndedOpacity == 0,
                        $"midOp={echoMidOpacity:F3}, midScale={echoMidScale:F3}, repeat={badgeRepeat2}, endOp={echoEndedOpacity:F3}"));

                    // 4b. 重唱 x2 直接进入 12s 间奏 B1 玫瑰窗（含平滑外推进度 + 双翼光点 + 预展开零重影零闪回上一句）
                    var roseCue = new LyricCue(TimeSpan.FromSeconds(18), 0, TimeSpan.FromSeconds(30));
                    var roseStart = baseAct with
                    {
                        Lyric = null,
                        LyricSub = null,
                        Cue = roseCue,
                        LyricPosition = TimeSpan.FromSeconds(24),
                    };
                    win.SetActivityForTest(roseStart);
                    var anyOverlapDuringTransition = false;
                    for (var i = 0; i < 55; i++)
                    {
                        nowMs += 16;
                        win.StepRenderFrameForTest(0.016);
                        if (win.InterludeRose.Opacity > 0.01 && win.CompactTextSlot.Opacity > 0.01)
                            anyOverlapDuringTransition = true;
                    }

                    var roseOpacityMid = win.InterludeRose.Opacity;
                    var roseProg1 = win.InterludeRose.Progress;
                    var textSlotHidden = win.CompactTextSlot.Opacity < 0.05;
                    var roseWingsVisible = win.RoseWings.Opacity > 0.5;
                    var oldLyricErasedBehindRose = win.LyricA.TextWidth == 0 && win.LyricB.TextWidth == 0
                        && win.LyricA.RepeatCount == 1 && win.LyricB.RepeatCount == 1;
                    if (!string.IsNullOrWhiteSpace(shotDir))
                        SaveShot(win, Path.Combine(shotDir, "02-b1-rose-dark.png"));

                    // 验证 60fps 平滑外推：推送新样本后不推新 Activity，在 110ms 周期内推进 5 帧 (+80ms) 进度平滑递增
                    var roseNextTick = roseStart with { LyricPosition = TimeSpan.FromSeconds(25) };
                    win.SetActivityForTest(roseNextTick);
                    StepFrames(win, ref nowMs, 1);
                    var roseProgTick0 = win.InterludeRose.Progress;
                    StepFrames(win, ref nowMs, 5);
                    var roseProgTick5 = win.InterludeRose.Progress;

                    // Simulate a sleeping dispatcher during pause, then an identical
                    // first media timestamp on resume. Wall time must not advance the dial.
                    win.SetActivityForTest(roseNextTick with { IsPlaying = false });
                    StepFrames(win, ref nowMs, 2);
                    var pausedAt = win.InterludeRose.Progress;
                    nowMs += 2_500;
                    win.SetActivityForTest(roseNextTick);
                    StepFrames(win, ref nowMs, 1);
                    var resumedAt = win.InterludeRose.Progress;
                    StepFrames(win, ref nowMs, 5);
                    var movedBy = win.InterludeRose.Progress - resumedAt;
                    results.Add(("暂停后以相同媒体时间戳恢复，指针无跳变并在 80ms 内继续前进",
                        Math.Abs(resumedAt - pausedAt) < .002 && Math.Abs(movedBy - .08 / 11) < .001,
                        $"paused={pausedAt:F5}, resumed={resumedAt:F5}, delta={movedBy:F5}"));

                    // 浅色主题下再采一张确认玫瑰窗对比清晰
                    if (!string.IsNullOrWhiteSpace(shotDir))
                    {
                        win.SetLightSurfaceForTest(light: true, immediate: true);
                        StepFrames(win, ref nowMs, 2);
                        SaveShot(win, Path.Combine(shotDir, "03-b1-rose-light.png"));
                        win.SetLightSurfaceForTest(light: false, immediate: true);
                        StepFrames(win, ref nowMs, 2);
                    }

                    // 预展开阶段（结束前 <= 280ms）：玫瑰窗提前利落淡出、胶囊展开，且期间既不闪上一句歌词也不闪歌名、零重影
                    var rosePreOpen = roseStart with { LyricPosition = TimeSpan.FromMilliseconds(29_740) };
                    win.SetActivityForTest(rosePreOpen);
                    var flashedOldLyricOrTitle = false;
                    for (var i = 0; i < 18; i++) // 288ms 覆盖整个预展开窗口
                    {
                        nowMs += 16;
                        win.StepRenderFrameForTest(0.016);
                        if (win.InterludeRose.Opacity > 0.01 && win.CompactTextSlot.Opacity > 0.01)
                            anyOverlapDuringTransition = true;
                        if (win.LyricA.TextWidth > 0 || win.LyricB.TextWidth > 0 || win.TitleGroup.Opacity > 0.01)
                            flashedOldLyricOrTitle = true;
                    }
                    var preOpenReadyForLyric = win.InterludeRose.Opacity <= 0.01 && win.CompactTextSlot.Opacity > 0.95;

                    // 间奏后接下一句：旧角标彻底清空，玫瑰窗退净，新歌词干净滑入
                    var afterRose = baseAct with
                    {
                        Lyric = "Don't go away",
                        LyricSub = "别离开",
                        Cue = new LyricCue(TimeSpan.FromSeconds(30), 1),
                        LyricPosition = TimeSpan.FromSeconds(30.05),
                    };
                    win.SetActivityForTest(afterRose);
                    for (var i = 0; i < 60; i++)
                    {
                        nowMs += 16;
                        win.StepRenderFrameForTest(0.016);
                        if (win.InterludeRose.Opacity > 0.01 && win.CompactTextSlot.Opacity > 0.01)
                            anyOverlapDuringTransition = true;
                    }

                    var roseCleared = win.InterludeRose.Opacity == 0
                        && win.RoseWings.Opacity == 0
                        && win.CompactTextSlot.Opacity > 0.99
                        && win.CompactArt.Opacity > 0.99
                        && win.LyricA.RepeatCount == 1
                        && win.LyricB.RepeatCount == 1;
                    if (!string.IsNullOrWhiteSpace(shotDir))
                        SaveShot(win, Path.Combine(shotDir, "04-after-rose-next-line.png"));

                    results.Add((
                        "STA 4b. B1 玫瑰窗间奏：平滑收圆、幕后清空旧词、预展开淡出零重影零闪回且接下一句干净",
                        roseOpacityMid > 0.9
                        && roseProg1 > 0.35 && roseProgTick5 > roseProgTick0
                        && textSlotHidden
                        && roseWingsVisible
                        && oldLyricErasedBehindRose
                        && !anyOverlapDuringTransition
                        && !flashedOldLyricOrTitle
                        && preOpenReadyForLyric
                        && roseCleared,
                        $"op={roseOpacityMid:F2}, prog1={roseProg1:F3}, tick0={roseProgTick0:F4}, tick5={roseProgTick5:F4}, erased={oldLyricErasedBehindRose}, overlap={anyOverlapDuringTransition}, flash={flashedOldLyricOrTitle}, preOpen={preOpenReadyForLyric}(rose={win.InterludeRose.Opacity:F2},slot={win.CompactTextSlot.Opacity:F2}), cleared={roseCleared}"));

                    // 4c. 间奏中途切歌（contentChanged）：立即复位玫瑰窗与回声，不残留
                    win.SetActivityForTest(roseStart);
                    StepFrames(win, ref nowMs, 40);
                    var switchedTrack = baseAct with
                    {
                        Title = "Another Song",
                        Subtitle = "Other Artist",
                        Lyric = null,
                        LyricSub = null,
                        Cue = null,
                        LyricPosition = TimeSpan.Zero,
                    };
                    win.SetActivityForTest(switchedTrack);
                    StepFrames(win, ref nowMs, 35);
                    var switchClean = win.InterludeRose.Opacity == 0
                        && win.RoseWings.Opacity == 0
                        && win.CompactTextSlot.Opacity > 0.99
                        && win.LyricEcho.Opacity == 0;

                    results.Add((
                        "STA 4c. 间奏中途切歌：玫瑰窗、两翼与回声立即清零，不残留到新歌",
                        switchClean,
                        $"roseOp={win.InterludeRose.Opacity:F2}, wingsOp={win.RoseWings.Opacity:F2}, slotOp={win.CompactTextSlot.Opacity:F2}, echoOp={win.LyricEcho.Opacity:F2}"));

                    // 4d. 回归复现：间奏玫瑰窗 + 右侧 AGY 运行旋转小球同时在线时点击展开与收回，绝不触发 ApplyState<->RefreshProgress 递归栈溢出
                    win.SetAgyRunningForTest(running: true, runningCount: 2);
                    var roseWithProgress = roseStart with { Progress = 0.45 };
                    win.SetActivityForTest(roseWithProgress, agyRunningOverride: true, agyRunningCountOverride: 2);
                    StepFrames(win, ref nowMs, 45);
                    var heldDesign = win.InterludeRose.Variant;
                    var roseBeforeClick = win.InterludeRose.Opacity > 0.9;

                    win.ToggleExpanded();
                    StepFrames(win, ref nowMs, 65);
                    var expandedClean = win.InterludeRose.Opacity == 0
                        && win.RoseWings.Opacity == 0
                        && win.ExpandedContent.Opacity > 0.95;

                    win.ToggleExpanded();
                    StepFrames(win, ref nowMs, 65);
                    var collapsedBackToRose = win.InterludeRose.Variant == heldDesign
                        && win.InterludeRose.Opacity > 0.9
                        && win.ExpandedContent.Opacity < 0.05;

                    win.SetAgyRunningForTest(running: false);

                    results.Add((
                        "STA 4d. 间奏玫瑰窗 + 右侧 AGY 旋转球并存时点击展开与收回：零递归崩溃、平滑切卡并可收回玫瑰窗",
                        roseBeforeClick && expandedClean && collapsedBackToRose,
                        $"before={roseBeforeClick}, expanded={expandedClean}(expOp={win.ExpandedContent.Opacity:F2},roseOp={win.InterludeRose.Opacity:F2}), back={collapsedBackToRose}"));

                    // 4e. 长歌词滚动态 + ×N 连续递增（×1 -> ×2 -> ×3 -> ×7）：
                    //     回声共享徽章预留宽度与裁切边界、与主层零相位漂移、收紧横向缩放避免冲进徽章区，
                    //     递增 ×2->×3 时徽章全程满不透明绝不闪灭且脉冲放大，同位数徽章宽零抖动
                    const string longLine = "I scream, you scream, we all scream for ice cream, every single day";
                    const string longSub = "我尖叫，你尖叫，我们都为冰淇淋尖叫。";
                    var scrollAct1 = baseAct with
                    {
                        Title = "Ice Cream",
                        Subtitle = "Test",
                        Lyric = longLine,
                        LyricSub = longSub,
                        Cue = new LyricCue(TimeSpan.FromSeconds(40), 1),
                        LyricPosition = TimeSpan.FromSeconds(40.05),
                    };
                    win.SetActivityForTest(scrollAct1);
                    LayoutWindow(win);
                    StepFrames(win, ref nowMs, 95); // 越过 0.8s 句首停留，确保已进入实际滚动态

                    var activeLayer = win.LyricA.Text == longLine ? win.LyricA : win.LyricB;
                    var scrollingBeforeRepeat = activeLayer.IsScrolling && activeLayer.ScrollTime > 0.9;

                    var scrollAct2 = scrollAct1 with
                    {
                        Cue = new LyricCue(TimeSpan.FromSeconds(43), 2),
                        LyricPosition = TimeSpan.FromSeconds(43.05),
                    };
                    win.SetActivityForTest(scrollAct2);
                    StepFrames(win, ref nowMs, 60); // 让 ×2 落稳，记录稳定态徽章预留宽
                    var reserveAt2 = activeLayer.EffectiveBadgeReserve;

                    // 触发 ×2 -> ×3 递增，在脉冲高峰期（~160ms）采样检查不闪灭、脉冲放大、回声对齐且克制横向缩放
                    var scrollAct3 = scrollAct1 with
                    {
                        Cue = new LyricCue(TimeSpan.FromSeconds(46), 3),
                        LyricPosition = TimeSpan.FromSeconds(46.05),
                    };
                    win.SetActivityForTest(scrollAct3);
                    var minIncBadgeOpacity = 1.0;
                    var peakIncBadgeScale = 1.0;
                    var peakIncBadgeGlow = 0.0;
                    for (var i = 0; i < 10; i++)
                    {
                        nowMs += 16;
                        win.StepRenderFrameForTest(0.016);
                        minIncBadgeOpacity = Math.Min(minIncBadgeOpacity, activeLayer.BadgeOpacityForTest);
                        peakIncBadgeScale = Math.Max(peakIncBadgeScale, activeLayer.BadgeScaleForTest);
                        peakIncBadgeGlow = Math.Max(peakIncBadgeGlow, activeLayer.BadgeGlowForTest);
                    }
                    var reserveAt3 = activeLayer.EffectiveBadgeReserve;
                    var echoReserveMatches = Math.Abs(win.LyricEcho.EffectiveBadgeReserve - reserveAt3) < 0.01 && reserveAt3 > 0;
                    var echoScrollSynced = Math.Abs(win.LyricEcho.ScrollTime - activeLayer.ScrollTime) < 0.001;
                    var echoScaleRestrained = win.EchoScale.ScaleX > 1.0 && win.EchoScale.ScaleX <= 1.05
                        && win.EchoScale.ScaleY > win.EchoScale.ScaleX;
                    if (!string.IsNullOrWhiteSpace(shotDir))
                        SaveShot(win, Path.Combine(shotDir, "04-r1-scroll-x3.png"));

                    // 验证继续增到 ×7 时徽章预留宽与 ×2/×3 完全一致（零横向抖动），且结束后回声彻底归零
                    var scrollAct7 = scrollAct1 with
                    {
                        Cue = new LyricCue(TimeSpan.FromSeconds(52), 7),
                        LyricPosition = TimeSpan.FromSeconds(52.05),
                    };
                    win.SetActivityForTest(scrollAct7);
                    StepFrames(win, ref nowMs, 60);
                    var reserveAt7 = activeLayer.EffectiveBadgeReserve;
                    var reserveStableAcrossDigits = Math.Abs(reserveAt2 - reserveAt3) < 0.01
                        && Math.Abs(reserveAt3 - reserveAt7) < 0.01;
                    var scrollEchoFinishedClean = win.LyricEcho.Opacity == 0
                        && win.LyricEcho.EffectiveBadgeReserve == 0
                        && Math.Abs(win.EchoScale.ScaleX - 1.0) < 0.001
                        && Math.Abs(win.EchoScale.ScaleY - 1.0) < 0.001
                        && Math.Abs(activeLayer.BadgeScaleForTest - 1.0) < 0.001
                        && Math.Abs(activeLayer.BadgeOpacityForTest - 1.0) < 0.001
                        && activeLayer.RepeatCount == 7;

                    results.Add((
                        "STA 4e. 滚动态长歌词 ×2->×3->×7：徽章不闪灭脉冲放大、回声共享裁切且零相位漂移、同位数零抖动",
                        scrollingBeforeRepeat && minIncBadgeOpacity >= 0.999 && peakIncBadgeScale > 1.05 && peakIncBadgeGlow > 0.05
                        && echoReserveMatches && echoScrollSynced && echoScaleRestrained
                        && reserveStableAcrossDigits && scrollEchoFinishedClean,
                        $"scroll={scrollingBeforeRepeat}, minOp={minIncBadgeOpacity:F2}, peakScale={peakIncBadgeScale:F2}, peakGlow={peakIncBadgeGlow:F2}, "
                        + $"res=({reserveAt2:F1}/{reserveAt3:F1}/{reserveAt7:F1}), echoRes={win.LyricEcho.EffectiveBadgeReserve:F1}, "
                        + $"sync={echoScrollSynced}, scale=({win.EchoScale.ScaleX:F3},{win.EchoScale.ScaleY:F3}), clean={scrollEchoFinishedClean}"));

                    // 4f. 纯音乐「圣殿光棱 / 琉璃圣光」(EN-3 / ZH-3)：标题驻留 -> 平滑过渡 -> 中英双语(纯音乐 · 请欣赏) + 深浅主题 + 切歌清零
                    var prevLang = Loc.Current;
                    try
                    {
                        Loc.SetLanguage(UiLanguage.En, notify: false);
                        var instTitle = baseAct with
                        {
                            Title = "Sea Memories",
                            Subtitle = "TTM",
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(instTitle);
                        StepFrames(win, ref nowMs, 35);
                        var titleVisibleBefore = win.TitleGroup.Opacity > 0.95 && win.InstrumentalPrism.Opacity == 0;

                        var instActive = instTitle with { Lyric = Lyrics.InstrumentalNoticeEnglish, IsInstrumental = true };
                        win.SetActivityForTest(instActive);
                        StepFrames(win, ref nowMs, 65);
                        var enPrismActive = win.InstrumentalPrism.Opacity > 0.95
                            && win.InstrumentalPrism.Mix > 0.95
                            && win.InstrumentalPrism.CurrentInscription == InstrumentalPrism.EnglishInscription
                            && win.TitleGroup.Opacity == 0
                            && win.LyricGroup.Opacity == 0
                            && win.CompactArtGoldRim.Opacity > 0.5;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                            SaveShot(win, Path.Combine(shotDir, "05-inst-en3-dark.png"));

                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            win.SetLightSurfaceForTest(light: true, immediate: true);
                            StepFrames(win, ref nowMs, 2);
                            SaveShot(win, Path.Combine(shotDir, "06-inst-en3-light.png"));
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            StepFrames(win, ref nowMs, 2);
                        }

                        // 实时切换中文：显示「纯音乐 · 请欣赏」
                        Loc.SetLanguage(UiLanguage.Zh, notify: false);
                        win.RefreshLocalization();
                        StepFrames(win, ref nowMs, 10);
                        var zhPrismActive = win.InstrumentalPrism.CurrentInscription == InstrumentalPrism.ChineseInscription
                            && win.InstrumentalPrism.Mix > 0.95;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            SaveShot(win, Path.Combine(shotDir, "07-inst-zh3-dark.png"));
                            win.SetLightSurfaceForTest(light: true, immediate: true);
                            StepFrames(win, ref nowMs, 2);
                            SaveShot(win, Path.Combine(shotDir, "08-inst-zh3-light.png"));
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            StepFrames(win, ref nowMs, 2);
                        }

                        // 切到普通新歌：纯音乐棱镜与封面金晕立刻清零，标题恢复可见
                        var nextNormal = baseAct with
                        {
                            Title = "Normal Song",
                            Subtitle = "Singer",
                            Lyric = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(nextNormal);
                        StepFrames(win, ref nowMs, 35);
                        var instClearedOnSwitch = win.InstrumentalPrism.Opacity == 0
                            && win.CompactArtGoldRim.Opacity == 0
                            && win.TitleGroup.Opacity > 0.95;

                        results.Add((
                            "STA 4f. 纯音乐圣殿光棱 (EN-3 / ZH-3)：标题平滑过渡、中英文案(纯音乐 · 请欣赏)、封面金晕且切歌零残留",
                            titleVisibleBefore && enPrismActive && zhPrismActive && instClearedOnSwitch,
                            $"before={titleVisibleBefore}, en={enPrismActive}(op={win.InstrumentalPrism.Opacity:F2},mix={win.InstrumentalPrism.Mix:F2}), zh={zhPrismActive}, cleared={instClearedOnSwitch}"));
                    }
                    finally
                    {
                        Loc.SetLanguage(prevLang, notify: false);
                    }

                    // 4g. V7-A 字母磁吸重组（标题 -> 首句歌词）：跨语种零重合启用领航字翻面、接管文本槽零重影、完播无缝交接、支持中途打断与减少动画退化
                    {
                        var lemonTitle = baseAct with
                        {
                            Title = "Lemon",
                            Subtitle = "米津玄師",
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(lemonTitle);
                        LayoutWindow(win);
                        StepFrames(win, ref nowMs, 35);
                        var readyFromTitle = win.TitleGroup.Opacity > 0.95 && !win.IsKineticTitleToLyricActiveForTest;

                        var lemonFirst = lemonTitle with
                        {
                            Lyric = "夢ならばどれほどよかったでしょう",
                            LyricSub = "如果这一切都是梦境该有多好",
                            Cue = new LyricCue(TimeSpan.FromSeconds(12), 1),
                            LyricPosition = TimeSpan.FromSeconds(12.05),
                        };
                        win.SetActivityForTest(lemonFirst);
                        StepFrames(win, ref nowMs, 28); // ~448ms: 弧顶翻面中段
                        var midKineticActive = win.IsKineticTitleToLyricActiveForTest
                            && win.KineticTitleLyric.Opacity == 1
                            && win.KineticTitleLyric.Visibility == Visibility.Visible
                            && win.KineticTitleLyric.MorphFlipCountForTest >= 3
                            && win.TitleGroup.Opacity == 0
                            && win.LyricGroup.Opacity == 0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                            SaveShot(win, Path.Combine(shotDir, "05-v7a-kinetic-mid.png"));

                        StepFrames(win, ref nowMs, 42); // 越过 0.92s：完播自动释放并无缝切回 LyricGroup
                        var handoffClean = !win.IsKineticTitleToLyricActiveForTest
                            && win.KineticTitleLyric.Opacity == 0
                            && win.KineticTitleLyric.Visibility == Visibility.Collapsed
                            && win.LyricGroup.Opacity > 0.99
                            && win.TitleGroup.Opacity == 0;

                        // 验证 Alan Walker 曲目完整链路：AW-2 开场手绘 + H1 歌名滑出结束后自然停在歌名，随后首句无缝衔接 V7-A，快速切第二句干净打断（零重影）
                        var smtsTitle = baseAct with
                        {
                            Title = "Sing Me to Sleep",
                            Subtitle = "Alan Walker",
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(smtsTitle);
                        StepFrames(win, ref nowMs, 350); // 越过 5.28s AW-2 + H1 开场并交接至歌名胶囊
                        var smtsLine1 = smtsTitle with
                        {
                            Lyric = "Wait a second, let me catch my breath",
                            LyricSub = "等一等，让我喘口气",
                            Cue = new LyricCue(TimeSpan.FromSeconds(10), 1),
                            LyricPosition = TimeSpan.FromSeconds(10.05),
                        };
                        win.SetActivityForTest(smtsLine1);
                        StepFrames(win, ref nowMs, 10);
                        var enExactActive = win.IsKineticTitleToLyricActiveForTest
                            && win.KineticTitleLyric.ExactMatchCountForTest >= 5
                            && win.KineticTitleLyric.MorphFlipCountForTest == 0;

                        var smtsLine2 = smtsTitle with
                        {
                            Lyric = "Remind me how it feels to hear your voice",
                            LyricSub = "让我再次忆起聆听你声音的感受",
                            Cue = new LyricCue(TimeSpan.FromSeconds(10.3), 1),
                            LyricPosition = TimeSpan.FromSeconds(10.35),
                        };
                        win.SetActivityForTest(smtsLine2);
                        StepFrames(win, ref nowMs, 5);
                        var interruptedClean = !win.IsKineticTitleToLyricActiveForTest
                            && win.KineticTitleLyric.Opacity == 0
                            && win.LyricGroup.Opacity > 0.9;

                        // 减少动画模式下静默跳过 V7-A
                        var prevReduced = MotionPreferences.ReducedMotionOverrideForTest;
                        var reducedSkipped = false;
                        try
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = true;
                            win.SetActivityForTest(lemonTitle);
                            StepFrames(win, ref nowMs, 25);
                            win.SetActivityForTest(lemonFirst);
                            reducedSkipped = !win.IsKineticTitleToLyricActiveForTest
                                && win.KineticTitleLyric.Opacity == 0;
                        }
                        finally
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = prevReduced;
                        }

                        results.Add((
                            "STA 4g. V7-A 字母磁吸重组：跨语种领航字翻面、英文同字直飞、0.92s 完播零重影交接、切句打断与减少动画降级",
                            readyFromTitle && midKineticActive && handoffClean && enExactActive && interruptedClean && reducedSkipped,
                            $"ready={readyFromTitle}, mid={midKineticActive}(morph={win.KineticTitleLyric.MorphFlipCountForTest}), handoff={handoffClean}, enExact={enExactActive}, interrupt={interruptedClean}, reduced={reducedSkipped}"));
                    }

                    // 4h. Alan Walker AW-2 极简手绘开场：切歌自动触发、先 A 后 W + 呼吸圆弧、双主题渲染、平滑交接歌名、暂停续播/副标微调不重播、点击展开即刻让位与减少动画跳过
                    {
                        var nonAw = baseAct with
                        {
                            Title = "Ordinary Day",
                            Subtitle = "Other Artist",
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(nonAw);
                        StepFrames(win, ref nowMs, 20);

                        var faded = baseAct with
                        {
                            Title = "Faded",
                            Subtitle = "Alan Walker",
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(faded);
                        var startedAw = win.IsAlanWalkerIntroActiveForTest
                            && win.AlanWalkerIntro.Visibility == Visibility.Visible
                            && win.CompactTextSlot.Opacity == 0
                            && win.CompactArt.Opacity == 0;

                        StepFrames(win, ref nowMs, 30); // ~0.48s: 正在写 A，尚未落笔 W
                        var midDrawingA = win.IsAlanWalkerIntroActiveForTest
                            && win.AlanWalkerIntro.StrokeAProgressForTest is > 0.2 and < 1.0
                            && win.AlanWalkerIntro.StrokeWProgressForTest == 0;

                        StepFrames(win, ref nowMs, 86); // ~1.86s: A/W 与外围呼吸圆弧均绘制完成进入定格
                        var dwellFull = win.IsAlanWalkerIntroActiveForTest
                            && win.AlanWalkerIntro.StrokeAProgressForTest >= 0.999
                            && win.AlanWalkerIntro.StrokeWProgressForTest >= 0.999
                            && win.AlanWalkerIntro.ArcProgressForTest >= 0.999
                            && win.AlanWalkerIntro.Opacity > 0.99
                            && win.CompactTextSlot.Opacity == 0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            SaveShot(win, Path.Combine(shotDir, "09-aw2-sketch-dark.png"));
                            win.SetLightSurfaceForTest(light: true, immediate: true);
                            StepFrames(win, ref nowMs, 2);
                            SaveShot(win, Path.Combine(shotDir, "10-aw2-sketch-light.png"));
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            StepFrames(win, ref nowMs, 2);
                        }

                        StepFrames(win, ref nowMs, 42); // ~2.58s: 进入 H1 展开中段，AW 左移、歌名从右缘柔边滑出
                        var awMidH1 = win.IsAlanWalkerIntroActiveForTest
                            && win.IsArtistIntroExpandingForTest
                            && win.ArtistIntroTitleSlide.Visibility == Visibility.Visible
                            && win.ArtistIntroLockupShift.X < -2.0
                            && win.ArtistIntroH1FrameForTest.ExtendCurve is > 0.2 and < 0.99
                            && win.ArtistIntroH1FrameForTest.RightClearance > 10.0;

                        StepFrames(win, ref nowMs, 70); // ~3.70s: H1 定格态
                        var awSettledH1 = win.IsAlanWalkerIntroActiveForTest
                            && win.ArtistIntroH1FrameForTest.InDwell
                            && win.ArtistIntroTitleSlide.Visibility == Visibility.Visible
                            && win.ArtistIntroTitleSlide.SlideOpacityForTest >= 0.99
                            && Math.Abs(win.ArtistIntroLockupScale.ScaleX - ArtistIntroTitleSlideView.LockScaleEnd) < 0.01;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            SaveShot(win, Path.Combine(shotDir, "26-aw2-h1-settled-dark.png"));
                            win.SetLightSurfaceForTest(light: true, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                            SaveShot(win, Path.Combine(shotDir, "27-aw2-h1-settled-light.png"));
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                        }

                        StepFrames(win, ref nowMs, 130); // 越过 5.28s 完播并完全交接给歌名胶囊
                        var awHandoffDone = !win.IsAlanWalkerIntroActiveForTest
                            && win.AlanWalkerIntro.Visibility == Visibility.Collapsed
                            && win.AlanWalkerIntro.Opacity == 0
                            && win.ArtistIntroTitleSlide.Visibility == Visibility.Collapsed
                            && Math.Abs(win.ArtistIntroLockupShift.X) < 0.01
                            && Math.Abs(win.ArtistIntroLockupScale.ScaleX - 1.0) < 0.001
                            && win.CompactArt.Opacity > 0.99
                            && win.CompactTextSlot.Opacity > 0.99
                            && win.TitleGroup.Opacity > 0.95;

                        // 同曲暂停→续播、同曲艺人串补充均绝不重复触发
                        win.SetActivityForTest(faded with { IsPlaying = false });
                        StepFrames(win, ref nowMs, 5);
                        win.SetActivityForTest(faded with { IsPlaying = true });
                        var noRetriggerOnResume = !win.IsAlanWalkerIntroActiveForTest;
                        win.SetActivityForTest(faded with { Subtitle = "Alan Walker / Iselin Solheim", IsPlaying = true });
                        var noRetriggerOnSubtitleRefine = !win.IsAlanWalkerIntroActiveForTest;

                        // 切到另一首 Alan Walker 新歌再次触发，且点击展开卡片立即打断让位不卡死
                        var alone = faded with { Title = "Alone", Subtitle = "Alan Walker" };
                        win.SetActivityForTest(alone);
                        StepFrames(win, ref nowMs, 15);
                        var secondTrackStarted = win.IsAlanWalkerIntroActiveForTest;
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 55);
                        var expandInterruptClean = !win.IsAlanWalkerIntroActiveForTest
                            && win.AlanWalkerIntro.Visibility == Visibility.Collapsed
                            && win.ExpandedContent.Opacity > 0.9;
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 45);

                        // 减少动画模式下静默跳过 AW-2
                        var prevReducedAw = MotionPreferences.ReducedMotionOverrideForTest;
                        var awReducedSkipped = false;
                        try
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = true;
                            win.SetActivityForTest(faded with { Title = "The Spectre", Subtitle = "Alan Walker" });
                            StepFrames(win, ref nowMs, 15);
                            awReducedSkipped = !win.IsAlanWalkerIntroActiveForTest
                                && win.AlanWalkerIntro.Visibility == Visibility.Collapsed
                                && win.CompactTextSlot.Opacity > 0.99;
                        }
                        finally
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = prevReducedAw;
                        }

                        results.Add((
                            "STA 4h. Alan Walker AW-2 极简手绘开场 + H1 歌名滑出：逐笔 A→W→呼吸弧、同步展开定格、平滑交接、同曲不重播、展开即让位与减少动画跳过",
                            startedAw && midDrawingA && dwellFull && awMidH1 && awSettledH1 && awHandoffDone
                            && noRetriggerOnResume && noRetriggerOnSubtitleRefine
                            && secondTrackStarted && expandInterruptClean && awReducedSkipped,
                            $"start={startedAw}, drawA={midDrawingA}, dwell={dwellFull}, h1Mid={awMidH1}, h1Settle={awSettledH1}, done={awHandoffDone}, noResume={noRetriggerOnResume}, noSub={noRetriggerOnSubtitleRefine}, second={secondTrackStarted}, expand={expandInterruptClean}, reduced={awReducedSkipped}"));
                    }

                    // 4i. 花譜（KAF）K01 绯樱星轨开场：中/英/日多语种触发、五瓣错峰绽开、双主题渲染、平滑交接歌名、同曲不重播、跨艺人无缝切换、展开即让位与减少动画跳过
                    {
                        var nonKaf = baseAct with
                        {
                            Title = "Ordinary Day",
                            Subtitle = "Other Artist",
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(nonKaf);
                        StepFrames(win, ref nowMs, 20);

                        var kafCn = baseAct with
                        {
                            Title = "不可解",
                            Subtitle = "花谱",
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(kafCn);
                        var startedKaf = win.IsKafIntroActiveForTest
                            && !win.IsAlanWalkerIntroActiveForTest
                            && win.KafIntro.Visibility == Visibility.Visible
                            && win.AlanWalkerIntro.Visibility == Visibility.Collapsed
                            && win.CompactTextSlot.Opacity == 0
                            && win.CompactArt.Opacity == 0;

                        StepFrames(win, ref nowMs, 36); // ~0.58s: 前几片花瓣依次绽开，文字尚未浮现
                        var midFrame = win.KafIntro.CurrentFrameForTest;
                        var midBlooming = win.IsKafIntroActiveForTest
                            && midFrame.Petal0Opacity > 0.9
                            && midFrame.Petal4Opacity < 0.7
                            && midFrame.TextOpacity == 0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            SaveShot(win, Path.Combine(shotDir, "11-kaf-k1-bloom-dark.png"));
                        }

                        StepFrames(win, ref nowMs, 122); // ~2.53s: 五瓣、花心、回旋与「花譜 KAF」均已完全定格（尚在 H1 展开前）
                        var kafDwellFull = win.IsKafIntroActiveForTest
                            && win.KafIntro.CurrentFrameForTest.Petal4Scale >= 0.999
                            && win.KafIntro.CoreOpacityForTest >= 0.999
                            && win.KafIntro.TextOpacityForTest >= 0.999
                            && win.KafIntro.TextBlurRadiusForTest == 0
                            && Math.Abs(win.KafIntro.FlowerRotationDegForTest) < 0.08
                            && win.KafIntro.Opacity > 0.99
                            && win.CompactTextSlot.Opacity == 0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            SaveShot(win, Path.Combine(shotDir, "12-kaf-k1-dark.png"));
                            win.SetLightSurfaceForTest(light: true, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                            SaveShot(win, Path.Combine(shotDir, "13-kaf-k1-light.png"));
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                        }

                        StepFrames(win, ref nowMs, 26); // ~2.98s: H1 展开中段，花譜字标同步左舒展、樱花粉歌名从 KAF 右边缘柔边滑出
                        var kafMidH1 = win.IsKafIntroActiveForTest
                            && win.ArtistIntroTitleSlide.TitleBaselineForTest is double kafMidH1Baseline
                            && Math.Abs(kafMidH1Baseline - KafIntroView.LatinBaselineOffset * win.ArtistIntroLockupScale.ScaleY) < 0.01
                            && win.IsArtistIntroExpandingForTest
                            && win.ArtistIntroTitleSlide.Visibility == Visibility.Visible
                            && win.ArtistIntroLockupShift.X < -2.0
                            && win.ArtistIntroH1FrameForTest.ExtendCurve is > 0.2 and < 0.99
                            && win.ArtistIntroH1FrameForTest.RightClearance > 10.0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                            SaveShot(win, Path.Combine(shotDir, "28-kaf-h1-mid-dark.png"));

                        StepFrames(win, ref nowMs, 75); // ~4.18s: H1 定格态（岛体已丝滑展开、花譜 KAF + 不可解稳居正中轴）
                        var kafSettledH1 = win.IsKafIntroActiveForTest
                            && win.ArtistIntroTitleSlide.TitleBaselineForTest is double kafSettledH1Baseline
                            && Math.Abs(kafSettledH1Baseline - KafIntroView.LatinBaselineOffset * win.ArtistIntroLockupScale.ScaleY) < 0.01
                            && win.ArtistIntroH1FrameForTest.InDwell
                            && win.ArtistIntroTitleSlide.Visibility == Visibility.Visible
                            && win.ArtistIntroTitleSlide.SlideOpacityForTest >= 0.99
                            && Math.Abs(win.ArtistIntroLockupScale.ScaleX - ArtistIntroTitleSlideView.LockScaleEnd) < 0.01
                            && win.ArtistIntroH1FrameForTest.RightClearance >= 24.0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            SaveShot(win, Path.Combine(shotDir, "29-kaf-h1-settled-dark.png"));
                            win.SetLightSurfaceForTest(light: true, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                            SaveShot(win, Path.Combine(shotDir, "30-kaf-h1-settled-light.png"));
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                        }

                        StepFrames(win, ref nowMs, 130); // 越过 5.78s 完播并完全交接给歌名胶囊
                        var kafHandoffDone = !win.IsKafIntroActiveForTest
                            && win.KafIntro.Visibility == Visibility.Collapsed
                            && win.KafIntro.Opacity == 0
                            && win.ArtistIntroTitleSlide.Visibility == Visibility.Collapsed
                            && Math.Abs(win.ArtistIntroLockupShift.X) < 0.01
                            && Math.Abs(win.ArtistIntroLockupScale.ScaleX - 1.0) < 0.001
                            && win.CompactArt.Opacity > 0.99
                            && win.CompactTextSlot.Opacity > 0.99
                            && win.TitleGroup.Opacity > 0.95;

                        // 同曲暂停→续播、同曲艺人串补充均绝不重复触发
                        win.SetActivityForTest(kafCn with { IsPlaying = false });
                        StepFrames(win, ref nowMs, 5);
                        win.SetActivityForTest(kafCn with { IsPlaying = true });
                        var noRetriggerOnResume = !win.IsKafIntroActiveForTest;
                        win.SetActivityForTest(kafCn with { Subtitle = "花譜 / KAF", IsPlaying = true });
                        var noRetriggerOnSubtitleRefine = !win.IsKafIntroActiveForTest;

                        // 切到英文 KAF 与日文 かふ 新歌均可再次触发
                        win.SetActivityForTest(kafCn with { Title = "Past-Eating", Subtitle = "KAF" });
                        StepFrames(win, ref nowMs, 10);
                        var enTriggered = win.IsKafIntroActiveForTest;

                        win.SetActivityForTest(kafCn with { Title = "糸", Subtitle = "かふ" });
                        StepFrames(win, ref nowMs, 10);
                        var jpTriggered = win.IsKafIntroActiveForTest;

                        // KAF 播放中直接切至 Alan Walker 曲目时无重叠切换至 AW-2
                        win.SetActivityForTest(kafCn with { Title = "Darkside", Subtitle = "Alan Walker" });
                        StepFrames(win, ref nowMs, 10);
                        var crossArtistClean = win.IsAlanWalkerIntroActiveForTest
                            && !win.IsKafIntroActiveForTest
                            && win.KafIntro.Visibility == Visibility.Collapsed
                            && win.AlanWalkerIntro.Visibility == Visibility.Visible;

                        // 切回花譜并立即点击展开，必须瞬时打断让位不卡死
                        win.SetActivityForTest(kafCn with { Title = "魔女", Subtitle = "花譜" });
                        StepFrames(win, ref nowMs, 10);
                        var beforeExpandActive = win.IsKafIntroActiveForTest;
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 55);
                        var expandInterruptClean = !win.IsKafIntroActiveForTest
                            && win.KafIntro.Visibility == Visibility.Collapsed
                            && win.ExpandedContent.Opacity > 0.9;
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 45);

                        // 减少动画模式下静默跳过 K01 绯樱星轨
                        var prevReducedKaf = MotionPreferences.ReducedMotionOverrideForTest;
                        var kafReducedSkipped = false;
                        try
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = true;
                            win.SetActivityForTest(kafCn with { Title = "心臓と絡繰", Subtitle = "花譜" });
                            StepFrames(win, ref nowMs, 15);
                            kafReducedSkipped = !win.IsKafIntroActiveForTest
                                && win.KafIntro.Visibility == Visibility.Collapsed
                                && win.CompactTextSlot.Opacity > 0.99;
                        }
                        finally
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = prevReducedKaf;
                        }

                        results.Add((
                            "STA 4i. 花譜 K01 绯樱星轨开场 + H1 樱花粉歌名滑出：多语种触发、五瓣绽开、同步展开定格、平滑交接、跨艺人切换、展开让位与减少动画跳过",
                            startedKaf && midBlooming && kafDwellFull && kafMidH1 && kafSettledH1 && kafHandoffDone
                            && noRetriggerOnResume && noRetriggerOnSubtitleRefine
                            && enTriggered && jpTriggered && crossArtistClean
                            && beforeExpandActive && expandInterruptClean && kafReducedSkipped,
                            $"start={startedKaf}, bloom={midBlooming}, dwell={kafDwellFull}, h1Mid={kafMidH1}, h1Settle={kafSettledH1}, done={kafHandoffDone}, noResume={noRetriggerOnResume}, noSub={noRetriggerOnSubtitleRefine}, en={enTriggered}, jp={jpTriggered}, cross={crossArtistClean}, exp={beforeExpandActive}/{expandInterruptClean}, reduced={kafReducedSkipped}"));
                    }

                    // 4j. V1 光虹展幕彩窗退场：彩窗顺旋凝光、水平彩玻光棱双主题展幕、封面同色余晖、完播彻底清理与减少动画降级
                    {
                        var v1Cue = new LyricCue(TimeSpan.FromSeconds(18), 0, TimeSpan.FromSeconds(30));
                        var v1RoseAct = baseAct with
                        {
                            Title = "Lemon",
                            Subtitle = "米津玄師",
                            Lyric = null,
                            LyricSub = null,
                            Cue = v1Cue,
                            LyricPosition = TimeSpan.FromSeconds(28.5),
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(v1RoseAct);
                        StepFrames(win, ref nowMs, 50);

                        var exitPalette = RoseGlass.For(win.InterludeRose.Variant).ExitPalette;
                        // 触发 280ms 预展开进入 V1 光虹展幕
                        win.SetActivityForTest(v1RoseAct with { LyricPosition = TimeSpan.FromMilliseconds(29_750) });
                        StepFrames(win, ref nowMs, 9); // ~0.144s: 彩窗顺旋凝光、中央星芒增亮、光棱初绽
                        var gatherOk = win.IsRoseExitActiveForTest
                            && win.RoseExitPrism.Visibility == Visibility.Visible
                            && win.RoseRotate.Angle > 8.0
                            && win.InterludeRose.ExitSparkBoostForTest > 1.3
                            && win.CompactTextSlot.Opacity == 0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                            SaveShot(win, Path.Combine(shotDir, "14-rose-exit-v1-gather-dark.png"));

                        StepFrames(win, ref nowMs, 9); // 到达 ~0.288s，新双语歌词落位
                        var v1AfterLyric = v1RoseAct with
                        {
                            Lyric = "夢ならばどれほどよかったでしょう",
                            LyricSub = "如果这一切都是梦境该有多好",
                            Cue = new LyricCue(TimeSpan.FromSeconds(30), 1),
                            LyricPosition = TimeSpan.FromSeconds(30.05),
                        };
                        win.SetActivityForTest(v1AfterLyric);
                        StepFrames(win, ref nowMs, 8); // ~0.416s: 光棱满幅横扫 + 双语歌词展幕 + 封面同色余晖
                        var beamMidOk = win.IsRoseExitActiveForTest
                            && win.RoseExitPrism.Visibility == Visibility.Visible
                            && win.InterludeRose.Opacity == 0
                            && win.CompactTextSlot.Opacity > 0.99
                            && win.CompactArtGoldRim.Opacity > 0.25
                            && ReferenceEquals(win.CompactArtGoldRim.BorderBrush, win.RoseExitPrism.RimBrush)
                            && win.RoseExitPrism.RimBrush.Color.R == exitPalette.Accent.R
                            && win.RoseExitPrism.RimBrush.Color.G == exitPalette.Accent.G
                            && win.RoseExitPrism.RimBrush.Color.B == exitPalette.Accent.B;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            SaveShot(win, Path.Combine(shotDir, "15-rose-exit-v1-beam-dark.png"));
                            win.SetLightSurfaceForTest(light: true, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                            SaveShot(win, Path.Combine(shotDir, "16-rose-exit-v1-beam-light.png"));
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                        }

                        StepFrames(win, ref nowMs, 35); // 越过 0.74s 完播并彻底归零释放
                        var cleanupOk = !win.IsRoseExitActiveForTest
                            && win.RoseExitPrism.Visibility == Visibility.Collapsed
                            && win.RoseExitPrism.Opacity == 0
                            && win.CompactArtGoldRim.Opacity == 0
                            && win.RoseRotate.Angle == 0
                            && win.InterludeRose.Effect is null
                            && win.LyricGroup.Clip is null
                            && win.LyricGroup.Effect is null
                            && Math.Abs(win.CompactArtScale.ScaleX - 1.0) < 0.001
                            && Math.Abs(win.LyricGroupScale.ScaleX - 1.0) < 0.001
                            && Math.Abs(win.SpectrumScale.ScaleY - 1.0) < 0.001
                            && win.CompactArt.Opacity > 0.99
                            && win.CompactTextSlot.Opacity > 0.99
                            && win.Spectrum.Opacity > 0.99;

                        // 减少动画模式下退场跳过 V1 光虹展幕
                        var prevReducedV1 = MotionPreferences.ReducedMotionOverrideForTest;
                        var v1ReducedSkipped = false;
                        try
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = true;
                            win.SetActivityForTest(v1RoseAct);
                            StepFrames(win, ref nowMs, 40);
                            win.SetActivityForTest(v1AfterLyric);
                            StepFrames(win, ref nowMs, 8);
                            v1ReducedSkipped = !win.IsRoseExitActiveForTest
                                && win.RoseExitPrism.Visibility == Visibility.Collapsed;
                        }
                        finally
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = prevReducedV1;
                        }

                        results.Add((
                            "STA 4j. V1 光虹展幕彩窗退场：顺旋凝光、双主题水平彩色光棱展幕、封面同色余晖、完播彻底清理与减少动画降级",
                            gatherOk && beamMidOk && cleanupOk && v1ReducedSkipped,
                            $"gather={gatherOk}(rot={win.RoseRotate.Angle:F1}), beamMid={beamMidOk}, cleanup={cleanupOk}, reduced={v1ReducedSkipped}"));
                    }

                    // 4k. 初音未来（Hatsune Miku）M04 青瓷折光开场：中/日/英多语种触发、青瓷折面与星芒、双主题 2x 截图、平滑交接、同曲不重播、跨艺人无缝切换、展开让位与减少动画跳过
                    {
                        var nonMiku = baseAct with
                        {
                            Title = "Ordinary Day",
                            Subtitle = "Other Artist",
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(nonMiku);
                        StepFrames(win, ref nowMs, 20);

                        var mikuCn = baseAct with
                        {
                            Title = "千本樱",
                            Subtitle = "初音未来",
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            IsInstrumental = false,
                        };
                        win.SetActivityForTest(mikuCn);
                        var startedMiku = win.IsMikuIntroActiveForTest
                            && !win.IsAlanWalkerIntroActiveForTest
                            && !win.IsKafIntroActiveForTest
                            && win.MikuIntro.Visibility == Visibility.Visible
                            && win.AlanWalkerIntro.Visibility == Visibility.Collapsed
                            && win.KafIntro.Visibility == Visibility.Collapsed
                            && win.CompactTextSlot.Opacity == 0
                            && win.CompactArt.Opacity == 0;

                        StepFrames(win, ref nowMs, 35); // ~0.56s: 双翼展开、折面显色、文字尚未出现
                        var midFoldOk = win.IsMikuIntroActiveForTest
                            && win.MikuIntro.UnfoldProgressForTest > 0.5
                            && win.MikuIntro.FacetProgressForTest > 0.05
                            && win.MikuIntro.TextOpacityForTest == 0;

                        StepFrames(win, ref nowMs, 90); // ~2.00s: 双翼/折面/星芒/玫红点与「初音ミク / HATSUNE MIKU」完全定格（尚在 H1 展开前）
                        var dwellFull = win.IsMikuIntroActiveForTest
                            && win.MikuIntro.UnfoldProgressForTest >= 0.999
                            && win.MikuIntro.FacetProgressForTest >= 0.999
                            && win.MikuIntro.StarProgressForTest >= 0.999
                            && win.MikuIntro.AccentProgressForTest >= 0.999
                            && win.MikuIntro.TextOpacityForTest >= 0.999
                            && win.MikuIntro.TextBlurRadiusForTest == 0
                            && win.MikuIntro.Opacity > 0.99
                            && win.CompactTextSlot.Opacity == 0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            SaveShot(win, Path.Combine(shotDir, "17-miku-h2-dark.png"));
                            win.SetLightSurfaceForTest(light: true, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                            SaveShot(win, Path.Combine(shotDir, "18-miku-h2-light.png"));
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                        }

                        StepFrames(win, ref nowMs, 36); // ~2.60s: H1 展开中段，初音星环左舒展、冰蓝歌名从字标右边缘滑出
                        var mikuMidH1 = win.IsMikuIntroActiveForTest
                            && win.ArtistIntroTitleSlide.TitleBaselineForTest is double mikuMidH1Baseline
                            && Math.Abs(mikuMidH1Baseline - MikuIntroView.NameBaselineOffset * win.ArtistIntroLockupScale.ScaleY) < 0.01
                            && win.IsArtistIntroExpandingForTest
                            && win.ArtistIntroTitleSlide.Visibility == Visibility.Visible
                            && win.ArtistIntroLockupShift.X < -2.0
                            && win.ArtistIntroH1FrameForTest.ExtendCurve is > 0.2 and < 0.99
                            && win.ArtistIntroH1FrameForTest.RightClearance > 10.0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                            SaveShot(win, Path.Combine(shotDir, "31-miku-h1-mid-dark.png"));

                        StepFrames(win, ref nowMs, 75); // ~3.80s: H1 定格态
                        var mikuSettledH1 = win.IsMikuIntroActiveForTest
                            && win.ArtistIntroTitleSlide.TitleBaselineForTest is double mikuSettledH1Baseline
                            && Math.Abs(mikuSettledH1Baseline - MikuIntroView.NameBaselineOffset * win.ArtistIntroLockupScale.ScaleY) < 0.01
                            && win.ArtistIntroH1FrameForTest.InDwell
                            && win.ArtistIntroTitleSlide.Visibility == Visibility.Visible
                            && win.ArtistIntroTitleSlide.SlideOpacityForTest >= 0.99
                            && Math.Abs(win.ArtistIntroLockupScale.ScaleX - ArtistIntroTitleSlideView.LockScaleEnd) < 0.01
                            && win.ArtistIntroH1FrameForTest.RightClearance >= 24.0;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            SaveShot(win, Path.Combine(shotDir, "32-miku-h1-settled-dark.png"));
                            win.SetLightSurfaceForTest(light: true, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                            SaveShot(win, Path.Combine(shotDir, "33-miku-h1-settled-light.png"));
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            StepFrames(win, ref nowMs, 1);
                        }

                        StepFrames(win, ref nowMs, 125); // 越过 5.33s 完播并完全交接给歌名胶囊
                        var handoffDone = !win.IsMikuIntroActiveForTest
                            && win.MikuIntro.Visibility == Visibility.Collapsed
                            && win.MikuIntro.Opacity == 0
                            && win.ArtistIntroTitleSlide.Visibility == Visibility.Collapsed
                            && Math.Abs(win.ArtistIntroLockupShift.X) < 0.01
                            && Math.Abs(win.ArtistIntroLockupScale.ScaleX - 1.0) < 0.001
                            && win.CompactArt.Opacity > 0.99
                            && win.CompactTextSlot.Opacity > 0.99
                            && win.TitleGroup.Opacity > 0.95;

                        // 同曲暂停→续播、同曲艺人串微调绝不重播
                        win.SetActivityForTest(mikuCn with { IsPlaying = false });
                        StepFrames(win, ref nowMs, 5);
                        win.SetActivityForTest(mikuCn with { IsPlaying = true });
                        var noRetriggerResume = !win.IsMikuIntroActiveForTest;
                        win.SetActivityForTest(mikuCn with { Subtitle = "初音ミク / Hatsune Miku", IsPlaying = true });
                        var noRetriggerSub = !win.IsMikuIntroActiveForTest;

                        // 切到英文 Hatsune Miku 与日文 初音ミク 新歌均可触发
                        win.SetActivityForTest(mikuCn with { Title = "Tell Your World", Subtitle = "livetune feat. Hatsune Miku" });
                        StepFrames(win, ref nowMs, 10);
                        var enOk = win.IsMikuIntroActiveForTest;

                        win.SetActivityForTest(mikuCn with { Title = "ワールドイズマイン", Subtitle = "初音ミク" });
                        StepFrames(win, ref nowMs, 10);
                        var jpOk = win.IsMikuIntroActiveForTest;

                        // Miku 播放中直接切至花譜曲目无缝切换不重叠
                        win.SetActivityForTest(mikuCn with { Title = "不可解", Subtitle = "花譜" });
                        StepFrames(win, ref nowMs, 10);
                        var crossKafClean = win.IsKafIntroActiveForTest
                            && !win.IsMikuIntroActiveForTest
                            && win.MikuIntro.Visibility == Visibility.Collapsed
                            && win.KafIntro.Visibility == Visibility.Visible;

                        // 切回初音并点击展开卡片即刻让位
                        win.SetActivityForTest(mikuCn with { Title = "メルト", Subtitle = "初音ミク" });
                        StepFrames(win, ref nowMs, 10);
                        var beforeExpand = win.IsMikuIntroActiveForTest;
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 55);
                        var expandClean = !win.IsMikuIntroActiveForTest
                            && win.MikuIntro.Visibility == Visibility.Collapsed
                            && win.ExpandedContent.Opacity > 0.9;
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 45);

                        // 减少动画模式下静默跳过 M04
                        var prevReducedMiku = MotionPreferences.ReducedMotionOverrideForTest;
                        var reducedSkipped = false;
                        try
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = true;
                            win.SetActivityForTest(mikuCn with { Title = "ゴーストルール", Subtitle = "DECO*27 / 初音ミク" });
                            StepFrames(win, ref nowMs, 15);
                            reducedSkipped = !win.IsMikuIntroActiveForTest
                                && win.MikuIntro.Visibility == Visibility.Collapsed
                                && win.CompactTextSlot.Opacity > 0.99;
                        }
                        finally
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = prevReducedMiku;
                        }

                        results.Add((
                            "STA 4k. 初音未来 M04 青瓷折光开场 + H1 冰蓝歌名滑出：多语种触发、青瓷折面与星芒、同步展开定格、平滑交接、跨艺人切换、展开让位与减少动画跳过",
                            startedMiku && midFoldOk && dwellFull && mikuMidH1 && mikuSettledH1 && handoffDone
                            && noRetriggerResume && noRetriggerSub
                            && enOk && jpOk && crossKafClean
                            && beforeExpand && expandClean && reducedSkipped,
                            $"start={startedMiku}, fold={midFoldOk}, dwell={dwellFull}, h1Mid={mikuMidH1}, h1Settle={mikuSettledH1}, done={handoffDone}, noResume={noRetriggerResume}, noSub={noRetriggerSub}, en={enOk}, jp={jpOk}, cross={crossKafClean}, exp={beforeExpand}/{expandClean}, reduced={reducedSkipped}"));
                    }

                    // 4l. 花譜樱花粉 / 初音冰蓝全链路主题色（歌词、两处律动条、展开音乐卡）+ 纯音乐展开卡圣殿金色流光与零空闲 CPU
                    {
                        // 纯函数调色板核验
                        var (kafDarkMain, kafDarkSub) = IslandWindow.ResolveLyricPaletteColors(IslandWindow.ArtistIntroKind.Kaf, 0.0);
                        var (kafLightMain, _) = IslandWindow.ResolveLyricPaletteColors(IslandWindow.ArtistIntroKind.Kaf, 1.0);
                        var (mikuDarkMain, mikuDarkSub) = IslandWindow.ResolveLyricPaletteColors(IslandWindow.ArtistIntroKind.Miku, 0.0);
                        var (mikuLightMain, _) = IslandWindow.ResolveLyricPaletteColors(IslandWindow.ArtistIntroKind.Miku, 1.0);
                        var (awDarkMain, _) = IslandWindow.ResolveLyricPaletteColors(IslandWindow.ArtistIntroKind.AlanWalker, 0.0);
                        var (defDarkMain, _) = IslandWindow.ResolveLyricPaletteColors(IslandWindow.ArtistIntroKind.None, 0.0);
                        var kafSpec = IslandWindow.ResolveArtistSpectrumAccent(IslandWindow.ArtistIntroKind.Kaf, 0.0);
                        var mikuSpec = IslandWindow.ResolveArtistSpectrumAccent(IslandWindow.ArtistIntroKind.Miku, 0.0);
                        var awSpec = IslandWindow.ResolveArtistSpectrumAccent(IslandWindow.ArtistIntroKind.AlanWalker, 0.0);
                        var goldBrushA = IslandWindow.BuildInstrumentalGoldSheenBrush(0.0, 0.25);
                        var goldBrushB = IslandWindow.BuildInstrumentalGoldSheenBrush(0.0, 0.72);
                        var org0 = InstrumentalPrism.EvaluateOrganicSheen(0.0, 12345u);
                        var orgStart2 = InstrumentalPrism.EvaluateOrganicSheen(0.0, 67890u);
                        var orgMidA = InstrumentalPrism.EvaluateOrganicSheen(1.4, 12345u);
                        var orgMidB = InstrumentalPrism.EvaluateOrganicSheen(1.4, 67890u);
                        var orgDiff = Math.Abs(orgMidA.Center - orgMidB.Center) > 0.005
                            || Math.Abs(orgMidA.HalfWidth - orgMidB.HalfWidth) > 0.005
                            || Math.Abs(orgMidA.Tilt - orgMidB.Tilt) > 0.005;
                        var organicZeroSeamOk = org0.Intensity == 0.0
                            && orgStart2.Intensity == 0.0
                            && orgMidA.Intensity > 0.2
                            && orgDiff;

                        var palettePureOk = kafDarkMain.R > kafDarkMain.G && kafDarkMain.R > 240
                            && kafLightMain.R > kafLightMain.G && kafLightMain.G < 90
                            && kafDarkSub.A < kafDarkMain.A
                            && mikuDarkMain.B > mikuDarkMain.R && mikuDarkMain.B > 240
                            && mikuLightMain.B > mikuLightMain.R && mikuLightMain.R < 50
                            && mikuDarkSub.A < mikuDarkMain.A
                            && awDarkMain == defDarkMain
                            && kafSpec is { R: > 240 }
                            && mikuSpec is { B: > 240 }
                            && awSpec is null
                            && goldBrushA.GradientStops.Count == 5
                            && Math.Abs(goldBrushA.GradientStops[2].Offset - goldBrushB.GradientStops[2].Offset) > 0.2
                            && organicZeroSeamOk;

                        // STA：花譜樱花粉（歌词 + 频谱 + 展开卡片 + 黑/白双岛）
                        win.SetLightSurfaceForTest(light: false, immediate: true);
                        var kafTrack = baseAct with
                        {
                            Title = "過去を喰らう",
                            Subtitle = "花譜",
                            IsPlaying = true,
                            IsInstrumental = false,
                            HasTransportControls = true,
                            Progress = 0.46,
                            Lyric = "どうせいつかは終わる命なら",
                            LyricSub = "既然终有一天生命会走向尽头",
                            Cue = new LyricCue(TimeSpan.FromSeconds(100), 1),
                            LyricPosition = TimeSpan.FromSeconds(102),
                        };
                        win.SetActivityForTest(kafTrack);
                        StepFrames(win, ref nowMs, 260); // 越过 K01 开场，稳定落在粉色歌词胶囊
                        var kafLyricColor = (win.LyricA.Foreground as SolidColorBrush)?.Color;
                        var kafCompactTitleColor = (win.CompactAgyMarquee.Foreground as SolidColorBrush)?.Color;
                        var kafExpandedTitleColor = (win.ExpandedTitle.Foreground as SolidColorBrush)?.Color;
                        var kafProgressColor = (win.ProgressFill.Background as SolidColorBrush)?.Color;
                        var kafDarkOk = kafLyricColor == kafDarkMain
                            && kafCompactTitleColor == kafDarkMain
                            && kafExpandedTitleColor == kafDarkMain
                            && kafProgressColor == kafDarkMain
                            && win.ExpandedArtistEmblem.Visibility == Visibility.Visible
                            && win.ExpandedArtistEmblem.CurrentKindForTest == IslandWindow.ArtistIntroKind.Kaf;

                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            win.Spectrum.SetValues([0.85f, 0.72f, 0.92f, 0.64f, 0.78f, 0.52f]);
                            SaveShot(win, Path.Combine(shotDir, "10-kaf-pink-lyric-dark.png"));
                        }

                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 45);
                        if (!string.IsNullOrWhiteSpace(shotDir))
                            SaveExpandedShot(win, Path.Combine(shotDir, "11-kaf-pink-expanded-dark.png"), Color.FromRgb(0xF1, 0xEE, 0xE6));
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 40);

                        // STA：初音未来冰蓝色（歌词 + 频谱 + 展开卡片 + 黑/白双岛）
                        var mikuTrack = baseAct with
                        {
                            Title = "メルト",
                            Subtitle = "初音ミク",
                            IsPlaying = true,
                            IsInstrumental = false,
                            HasTransportControls = true,
                            Progress = 0.52,
                            Lyric = "メルト 溶けてしまいそう",
                            LyricSub = "Melt 仿佛就要融化一般",
                            Cue = new LyricCue(TimeSpan.FromSeconds(126), 1),
                            LyricPosition = TimeSpan.FromSeconds(128),
                        };
                        win.SetActivityForTest(mikuTrack);
                        StepFrames(win, ref nowMs, 220); // 越过 M04 开场，稳定落在蓝色歌词胶囊
                        var mikuLyricDark = (win.LyricA.Foreground as SolidColorBrush)?.Color;
                        var mikuCompactTitleDark = (win.CompactAgyMarquee.Foreground as SolidColorBrush)?.Color;
                        var mikuExpandedDark = (win.ExpandedTitle.Foreground as SolidColorBrush)?.Color;
                        var mikuDarkOk = mikuLyricDark == mikuDarkMain
                            && mikuCompactTitleDark == mikuDarkMain
                            && mikuExpandedDark == mikuDarkMain
                            && win.ExpandedArtistEmblem.Visibility == Visibility.Visible
                            && win.ExpandedArtistEmblem.CurrentKindForTest == IslandWindow.ArtistIntroKind.Miku;

                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            win.Spectrum.SetValues([0.88f, 0.74f, 0.95f, 0.68f, 0.80f, 0.56f]);
                            SaveShot(win, Path.Combine(shotDir, "12-miku-blue-lyric-dark.png"));
                        }

                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 45);
                        if (!string.IsNullOrWhiteSpace(shotDir))
                            SaveExpandedShot(win, Path.Combine(shotDir, "13-miku-blue-expanded-dark.png"), Color.FromRgb(0xF1, 0xEE, 0xE6));
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 40);

                        win.SetLightSurfaceForTest(light: true, immediate: true);
                        StepFrames(win, ref nowMs, 5);
                        var mikuLightOk = (win.LyricA.Foreground as SolidColorBrush)?.Color == mikuLightMain
                            && (win.ExpandedTitle.Foreground as SolidColorBrush)?.Color == mikuLightMain;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                        {
                            win.Spectrum.SetValues([0.84f, 0.70f, 0.90f, 0.62f, 0.75f, 0.48f]);
                            SaveShot(win, Path.Combine(shotDir, "14-miku-blue-lyric-light.png"));
                        }

                        // STA：纯音乐展开卡片圣殿金色流光（动态流光波峰推进 + G3 金框 + 白/黑双岛 + 暂停/收起归零 0% CPU）
                        win.SetLightSurfaceForTest(light: false, immediate: true);
                        var instTrack = baseAct with
                        {
                            Title = "ウィンドガーデン",
                            Subtitle = "横田真人",
                            IsPlaying = true,
                            IsInstrumental = true,
                            HasTransportControls = true,
                            Progress = 0.44,
                            Lyric = null,
                            LyricSub = null,
                            Cue = null,
                            LyricPosition = TimeSpan.FromSeconds(97),
                        };
                        win.SetActivityForTest(instTrack);
                        StepFrames(win, ref nowMs, 25);
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 45);
                        var instExpandedActive = win.IsExpandedInstrumentalSheenActiveForTest
                            && win.ExpandedTitle.Foreground is LinearGradientBrush
                            && win.ProgressFill.Background is LinearGradientBrush
                            && win.ExpandedArtGoldRim.Opacity > 0.5;
                        var peakOffset1 = (win.ExpandedTitle.Foreground as LinearGradientBrush)?.GradientStops[2].Offset ?? -1;
                        StepFrames(win, ref nowMs, 35); // 推进 ~560ms，验证流光波峰平滑移动
                        var peakOffset2 = (win.ExpandedTitle.Foreground as LinearGradientBrush)?.GradientStops[2].Offset ?? -1;
                        var instSheenMoved = Math.Abs(peakOffset2 - peakOffset1) > 0.08;

                        if (!string.IsNullOrWhiteSpace(shotDir))
                            SaveExpandedShot(win, Path.Combine(shotDir, "15-instrumental-gold-expanded-dark.png"), Color.FromRgb(0xF1, 0xEE, 0xE6));

                        win.SetLightSurfaceForTest(light: true, immediate: true);
                        StepFrames(win, ref nowMs, 10);
                        var instLightGoldOk = win.ExpandedTitle.Foreground is LinearGradientBrush
                            && win.ProgressFill.Background is LinearGradientBrush
                            && win.ExpandedArtGoldRim.Opacity > 0.5;
                        if (!string.IsNullOrWhiteSpace(shotDir))
                            SaveExpandedShot(win, Path.Combine(shotDir, "16-instrumental-gold-expanded-light.png"), Color.FromRgb(0x16, 0x18, 0x22));

                        // 固定时点截图后再跑长序列，避免改变截图的流光相位。
                        MarqueeText[] marquees = [win.CompactAgyMarquee, win.CompactSubtitleMarquee,
                            win.ExpandedTitleMarquee, win.ExpandedSubtitleMarquee, win.BatteryAirPodsLinkMarquee];
                        foreach (var marquee in marquees) marquee.MeasureTextWidthForTest();
                        int beforeFull = marquees.Sum(m => m.TextLayoutsForTest);
                        int beforeEmpty = marquees.Sum(m => m.EmptyLayoutsForTest);
                        var subtitleBrush = win.ExpandedSubtitle.Foreground;
                        var thumbBrush = win.ProgressThumb.Fill;
                        var initialSheen = win.ExpandedTitle.Foreground as LinearGradientBrush;
                        var initialSheenState = initialSheen is not null && initialSheen.GradientStops.Count >= 3
                            ? (initialSheen.StartPoint, initialSheen.EndPoint, initialSheen.GradientStops[1].Offset, initialSheen.GradientStops[2].Offset, initialSheen.GradientStops[2].Color)
                            : default;
                        var compactBrush = win.CompactAgyMarquee.Foreground;
                        StepFrames(win, ref nowMs, 1200);
                        var fullBuilds = marquees.Sum(m => m.TextLayoutsForTest) - beforeFull;
                        var emptyBuilds = marquees.Sum(m => m.EmptyLayoutsForTest) - beforeEmpty;
                        var finalSheen = win.ExpandedTitle.Foreground as LinearGradientBrush;
                        var finalSheenState = finalSheen is not null && finalSheen.GradientStops.Count >= 3
                            ? (finalSheen.StartPoint, finalSheen.EndPoint, finalSheen.GradientStops[1].Offset, finalSheen.GradientStops[2].Offset, finalSheen.GradientStops[2].Color)
                            : default;
                        var sheenReusedAndAnimated = initialSheen is not null
                            && ReferenceEquals(initialSheen, finalSheen)
                            && finalSheenState != initialSheenState;
                        var stableBrushes = ReferenceEquals(subtitleBrush, win.ExpandedSubtitle.Foreground)
                            && ReferenceEquals(thumbBrush, win.ProgressThumb.Fill)
                            && ReferenceEquals(compactBrush, win.CompactAgyMarquee.Foreground)
                            && sheenReusedAndAnimated;
                        results.Add(("STA 4l.1 纯音乐展开 1,200 帧复用排版、固定色与流光画刷，五个跑马灯不独挂渲染",
                            fullBuilds == 0 && emptyBuilds == 0 && stableBrushes
                            && marquees.Any(m => string.IsNullOrEmpty(m.Text)) && marquees.Any(m => !string.IsNullOrEmpty(m.Text))
                            && marquees.All(m => m.DrivenExternally && !m.IsRenderHookedForTest),
                            $"text={fullBuilds}, empty={emptyBuilds}, stable={stableBrushes}, sheenReused={sheenReusedAndAnimated}"));

                        // 暂停纯音乐展开卡后静态保留鎏金且渲染循环停转（0% CPU）
                        win.SetLightSurfaceForTest(light: false, immediate: true);
                        win.SetActivityForTest(instTrack with { IsPlaying = false });
                        StepFrames(win, ref nowMs, 60);
                        var instPausedZeroCpu = win.ExpandedTitle.Foreground is LinearGradientBrush
                            && win.ExpandedArtGoldRim.Opacity > 0.5
                            && !win.IsRenderHooked;

                        // 收起并切回普通曲目：金色流光细框归零，歌词与展开标题恢复默认纯白
                        win.ToggleExpanded();
                        StepFrames(win, ref nowMs, 1);
                        results.Add(("STA 4l.2 收起首帧同步紧凑层与展开层的当前静态画刷",
                            win.CompactAgyMarquee.Foreground is SolidColorBrush
                            && ReferenceEquals(win.CompactAgyMarquee.Foreground, win.ExpandedTitle.Foreground)
                            && ReferenceEquals(win.CompactSubtitleMarquee.Foreground, win.ExpandedSubtitle.Foreground),
                            $"compact={win.CompactContent.Opacity:F3}, expanded={win.ExpandedContent.Opacity:F3}"));
                        StepFrames(win, ref nowMs, 44);
                        win.SetActivityForTest(baseAct with
                        {
                            Title = "Normal Song",
                            Subtitle = "Ordinary Artist",
                            IsPlaying = false,
                            IsInstrumental = false,
                            Lyric = "Back to default white",
                            LyricSub = null,
                            Cue = new LyricCue(TimeSpan.FromSeconds(10), 1),
                        });
                        StepFrames(win, ref nowMs, 25);
                        var restoredDefaultOk = win.ExpandedArtGoldRim.Opacity == 0
                            && (win.LyricA.Foreground as SolidColorBrush)?.Color == defDarkMain
                            && win.ExpandedTitle.Foreground is SolidColorBrush
                            && win.ExpandedArtistEmblem.Visibility == Visibility.Collapsed;

                        results.Add((
                            "STA 4l. 花譜樱花粉/初音冰蓝全链路主题色（歌词+律动条+展开卡）与纯音乐展开卡金色流光（双主题+流光推进+暂停 0% CPU+切歌复原）",
                            palettePureOk && kafDarkOk && mikuDarkOk && mikuLightOk
                            && instExpandedActive && instSheenMoved && instLightGoldOk
                            && instPausedZeroCpu && restoredDefaultOk,
                            $"pure={palettePureOk}, kaf={kafDarkOk}, mikuD={mikuDarkOk}, mikuL={mikuLightOk}, instExp={instExpandedActive}, sheenMove={instSheenMoved}({peakOffset1:F2}->{peakOffset2:F2}), instL={instLightGoldOk}, pause0={instPausedZeroCpu}, restore={restoredDefaultOk}"));

                        // 4l.3 纯音乐多词歌名流光必须作为整体单一扫光（BrushMappingMode.Absolute），绝不按单词各自独立跑进度
                        {
                            var multiWordTrack = instTrack with
                            {
                                Title = "Rain travel in the MineCraft",
                                Subtitle = "Little End",
                                IsPlaying = true,
                                IsInstrumental = true,
                            };
                            win.SetLightSurfaceForTest(light: false, immediate: true);
                            win.SetActivityForTest(multiWordTrack);
                            win.ToggleExpanded();
                            StepFrames(win, ref nowMs, 35);
                            LayoutWindow(win);
                            StepFrames(win, ref nowMs, 5);

                            var titleBrush = win.ExpandedTitle.Foreground as LinearGradientBrush;
                            var usesAbsoluteMode = titleBrush is not null
                                && titleBrush.MappingMode == BrushMappingMode.Absolute
                                && titleBrush.EndPoint.X > 80.0;

                            // 真实 WPF TextBlock 像素亮度核验：白光停在左端 (center=0.14) 时左词显著亮于右词；
                            // 白光停在右端 (center=0.86) 时右词显著亮于左词（RelativeToBoundingBox 会逐词重复导致左右差值趋近 0）
                            var spanW = titleBrush is not null && titleBrush.MappingMode == BrushMappingMode.Absolute
                                ? titleBrush.EndPoint.X
                                : 0.0;
                            static (double LeftAvg, double RightAvg) MeasureTitleHalfLuminance(LinearGradientBrush fg)
                            {
                                var tb = new System.Windows.Controls.TextBlock
                                {
                                    Text = "Rain travel in the MineCraft",
                                    FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                                    FontSize = 15,
                                    FontWeight = FontWeights.SemiBold,
                                    TextWrapping = TextWrapping.Wrap,
                                    TextTrimming = TextTrimming.CharacterEllipsis,
                                    LineHeight = 21,
                                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                                    Foreground = fg,
                                    Width = 260,
                                    Height = 24,
                                };
                                tb.Measure(new Size(260, 24));
                                tb.Arrange(new Rect(0, 0, 260, 24));
                                tb.UpdateLayout();

                                var rtb = new RenderTargetBitmap(260, 24, 96, 96, PixelFormats.Pbgra32);
                                rtb.Render(tb);
                                var stride = 260 * 4;
                                var pixels = new byte[stride * 24];
                                rtb.CopyPixels(pixels, stride, 0);

                                // 统计左 35%（"Rain..."）与右 35%（"...MineCraft"）中不透明文字像素的平均亮度
                                double leftSum = 0, rightSum = 0;
                                int leftCnt = 0, rightCnt = 0;
                                int minX = 260, maxX = 0;
                                for (var y = 0; y < 24; y++)
                                {
                                    for (var x = 0; x < 260; x++)
                                    {
                                        var idx = (y * stride) + (x * 4);
                                        if (pixels[idx + 3] >= 180)
                                        {
                                            if (x < minX) minX = x;
                                            if (x > maxX) maxX = x;
                                        }
                                    }
                                }
                                var inkSpan = Math.Max(1, maxX - minX);
                                var leftCut = minX + (inkSpan * 0.32);
                                var rightCut = minX + (inkSpan * 0.68);
                                for (var y = 0; y < 24; y++)
                                {
                                    for (var x = minX; x <= maxX; x++)
                                    {
                                        var idx = (y * stride) + (x * 4);
                                        var a = pixels[idx + 3];
                                        if (a < 220) continue;
                                        var lum = (0.299 * pixels[idx + 2]) + (0.587 * pixels[idx + 1]) + (0.114 * pixels[idx]);
                                        if (x <= leftCut) { leftSum += lum; leftCnt++; }
                                        else if (x >= rightCut) { rightSum += lum; rightCnt++; }
                                    }
                                }
                                return (leftCnt > 0 ? leftSum / leftCnt : 0, rightCnt > 0 ? rightSum / rightCnt : 0);
                            }

                            var leftSample = new InstrumentalPrism.OrganicSheenSample(0.14, 0.20, 1.0, 0.16, 1.0, 0);
                            var rightSample = new InstrumentalPrism.OrganicSheenSample(0.86, 0.20, 1.0, 0.16, 1.0, 0);
                            var brushLeft = usesAbsoluteMode
                                ? IslandWindow.BuildInstrumentalGoldSheenBrush(0.0, leftSample, forProgressTrack: false)
                                : IslandWindow.BuildInstrumentalGoldSheenBrush(0.0, leftSample, forProgressTrack: false);
                            var brushRight = IslandWindow.BuildInstrumentalGoldSheenBrush(0.0, rightSample, forProgressTrack: false);
                            if (titleBrush is not null && titleBrush.MappingMode == BrushMappingMode.Absolute)
                            {
                                // 直接验证窗口真实赋给 ExpandedTitle 的画刷在绝对坐标下的整行亮度分布
                                var leftClone = titleBrush.Clone();
                                leftClone.GradientStops[1].Offset = 0.0;
                                leftClone.GradientStops[2].Offset = 0.14;
                                leftClone.GradientStops[3].Offset = 0.34;
                                leftClone.GradientStops[2].Color = Color.FromRgb(0xFF, 0xFD, 0xF2);
                                leftClone.Freeze();

                                var rightClone = titleBrush.Clone();
                                rightClone.GradientStops[1].Offset = 0.66;
                                rightClone.GradientStops[2].Offset = 0.86;
                                rightClone.GradientStops[3].Offset = 1.0;
                                rightClone.GradientStops[2].Color = Color.FromRgb(0xFF, 0xFD, 0xF2);
                                rightClone.Freeze();

                                brushLeft = leftClone;
                                brushRight = rightClone;
                            }
                            var (l1, r1) = MeasureTitleHalfLuminance(brushLeft);
                            var (l2, r2) = MeasureTitleHalfLuminance(brushRight);
                            var singleSweepOk = usesAbsoluteMode && (l1 - r1) > 10.0 && (r2 - l2) > 10.0;

                            if (!string.IsNullOrWhiteSpace(shotDir))
                                SaveExpandedShot(win, Path.Combine(shotDir, "17-instrumental-multiword-sheen-dark.png"), Color.FromRgb(0xF1, 0xEE, 0xE6));

                            // 收回以免影响后续 4m 测试初始态
                            win.ToggleExpanded();
                            StepFrames(win, ref nowMs, 35);

                            results.Add((
                                "STA 4l.3 纯音乐多词歌名流光使用绝对坐标整体单一扫光（消除逐词独立进度）",
                                singleSweepOk,
                                $"abs={usesAbsoluteMode}, spanW={spanW:F1}, leftPeak=({l1:F1} vs {r1:F1}), rightPeak=({l2:F1} vs {r2:F1})"));
                        }
                    }

                    // 4m. Wave 3.4b：KineticTitleLyricView BuildHighlightGeometry 字素/字偶距测算等价 + MatrixTransform 渲染核验
                    {
                        string[] samples =
                        [
                            "AVATAR",
                            "To We Wave",
                            "花譜 · 不可解",
                            "初音ミク Tell Your World",
                            "🎵✨👨‍👩‍👧‍👦 OK",
                            "Cafe\u0301 Naive\u0308",
                        ];
                        var measureOk = true;
                        var maxDelta = 0.0;
                        var measureDetail = "";
                        foreach (var text in samples)
                        {
                            var fast = KineticTitleLyricView.MeasureGlyphSlotsForTest(text, 15.0, FontWeights.Medium, 1.5, 12.0, 400.0);
                            var prefix = KineticTitleLyricView.MeasureGlyphSlotsByPrefixForTest(text, 15.0, FontWeights.Medium, 1.5, 12.0, 400.0);
                            if (fast.Count != prefix.Count)
                            {
                                measureOk = false;
                                measureDetail = $"count mismatch for '{text}': fast={fast.Count}, prefix={prefix.Count}";
                                break;
                            }
                            for (var i = 0; i < fast.Count; i++)
                            {
                                if (!string.Equals(fast[i].Glyph, prefix[i].Glyph, StringComparison.Ordinal))
                                {
                                    measureOk = false;
                                    measureDetail = $"glyph mismatch for '{text}'[{i}]: '{fast[i].Glyph}' vs '{prefix[i].Glyph}'";
                                    break;
                                }
                                var delta = Math.Abs(fast[i].CenterX - prefix[i].CenterX);
                                if (delta > maxDelta) maxDelta = delta;
                                if (delta >= 0.5)
                                {
                                    measureOk = false;
                                    measureDetail = $"centerX delta={delta:F3} for '{text}'[{i}] ('{fast[i].Glyph}')";
                                    break;
                                }
                            }
                            if (!measureOk) break;
                        }

                        var kineticView = new KineticTitleLyricView { Width = 340, Height = 40 };
                        kineticView.Measure(new Size(340, 40));
                        kineticView.Arrange(new Rect(0, 0, 340, 40));
                        var configured = kineticView.Configure(
                            "花譜 · 不可解",
                            "KAF",
                            "AVATAR To We 🎵✨👨‍👩‍👧‍👦 这是一句故意超长用来触发右缘羽化裁切复用的歌词文本",
                            "Translated subtitle",
                            340,
                            1.5,
                            isLightSurface: false);
                        var renderOk = configured && kineticView.FlightCountForTest > 0;
                        var rtb = new RenderTargetBitmap(340, 40, 96, 96, PixelFormats.Pbgra32);
                        var pixels = new byte[340 * 40 * 4];
                        var frameHashes = new List<string>();
                        var nonZeroAlpha = 0;
                        foreach (var prog in new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
                        {
                            kineticView.SetProgress(prog);
                            kineticView.UpdateLayout();
                            rtb.Clear();
                            rtb.Render(kineticView);
                            rtb.CopyPixels(pixels, 340 * 4, 0);
                            var nz = 0;
                            for (var pIdx = 3; pIdx < pixels.Length; pIdx += 4)
                                if (pixels[pIdx] > 0) nz++;
                            if (prog == 0.5) nonZeroAlpha = nz;
                            renderOk &= nz > 50;
                            frameHashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels)));
                        }
                        var distinctFrames = frameHashes.Distinct(StringComparer.Ordinal).Count();
                        renderOk &= distinctFrames >= 4;

                        results.Add((
                            "STA 4m. Wave 3.4b：KineticTitleLyricView 字素高亮盒测算等价（<0.5px）且 MatrixTransform 复用实绘非空",
                            measureOk && renderOk,
                            measureOk ? $"maxDelta={maxDelta:F4}px, flights={kineticView.FlightCountForTest}, nonZeroAlpha={nonZeroAlpha}, distinctFrames={distinctFrames}" : measureDetail));
                    }

                    // 4n. UI-01 进度条与时间轴单一真源（防松手回弹）+ UI-09 不可定位媒体禁悬停/滑块/气泡交互
                    {
                        var seekWin = new IslandWindow { Width = 880, Height = 200 };
                        try
                        {
                            var seekNow = 200_000L;
                            seekWin.ClockMsOverrideForTest = () => seekNow;
                            var timelinePos = TimeSpan.FromSeconds(40);
                            var timelineDur = TimeSpan.FromSeconds(200);
                            var canSeek = true;
                            seekWin.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                                timelinePos, timelineDur, canSeek, IsPlaying: true);
                            seekWin.SeekOverrideForTest = pos =>
                            {
                                timelinePos = pos;
                                return Task.FromResult(true);
                            };

                            var staleAct = baseAct with
                            {
                                Title = "Seek Unified Track",
                                Subtitle = "Artist",
                                Progress = 0.20,
                                Lyric = null,
                                Cue = null,
                            };
                            seekWin.SnapExpandedActivityForTest(staleAct);
                            LayoutWindow(seekWin);
                            seekWin.RefreshProgressForTest();

                            // 拖拽至 0.70 并停稳，再松手提交（activity.Progress 仍停留在旧值 0.20，模拟 WinRT IPC 未回传）
                            var dragStartOk = seekWin.SimulateProgressSeekDragForTest(0.70, commit: false).GetAwaiter().GetResult();
                            StepFrames(seekWin, ref seekNow, 75);
                            var settledDrag = !seekWin.IsProgressAnimating && Math.Abs(seekWin.CurrentProgressRatio - 0.70) < 0.005;
                            var commitOk = seekWin.SimulateProgressSeekDragForTest(0.70, commit: true).GetAwaiter().GetResult();
                            seekWin.RefreshProgressForTest(); // 模拟 500ms 定时器或 ApplyState 刷新
                            var noSnapback = Math.Abs(seekWin.CurrentProgressRatio - 0.70) < 0.005
                                && !seekWin.IsProgressAnimating
                                && seekWin.MediaElapsedText.Text == "02:20";

                            // UI-09：不可定位媒体（CanSeek=false）悬停不增厚、不显滑块/幽灵条/预览气泡/柔光，但保留已播/剩余时间
                            canSeek = false;
                            timelinePos = TimeSpan.FromSeconds(80);
                            seekWin.SimulateProgressHoverForTest(true, immediate: true, fraction: 0.6);
                            seekWin.RefreshProgressForTest();
                            var unseekableClean = Math.Abs(seekWin.CurrentProgressTrackHeight - 4.0) < 0.05
                                && seekWin.ProgressThumb.Opacity == 0
                                && seekWin.ProgressGhost.Opacity == 0
                                && seekWin.ProgressTip.Opacity == 0
                                && seekWin.CurrentProgressGlowOpacity == 0
                                && seekWin.MediaTimelineLabels.Visibility == Visibility.Visible;

                            results.Add((
                                "STA 4n. UI-01/UI-09：进度条统一读 GetActiveMediaTimeline 松手零回弹，CanSeek=false 禁悬停滑块气泡",
                                dragStartOk && settledDrag && commitOk && noSnapback && unseekableClean,
                                $"drag={dragStartOk}, settled={settledDrag}, commit={commitOk}, noSnap={noSnapback}(ratio={seekWin.CurrentProgressRatio:F3},elapsed='{seekWin.MediaElapsedText.Text}'), unseek={unseekableClean}(h={seekWin.CurrentProgressTrackHeight:F2},thumb={seekWin.ProgressThumb.Opacity:F2},ghost={seekWin.ProgressGhost.Opacity:F2},tip={seekWin.ProgressTip.Opacity:F2})"));
                        }
                        finally
                        {
                            seekWin.Close();
                        }
                    }

                    // 4o. UI-02 A→B→A 复用层滚屏重置 + UI-03 非玫瑰窗空句清旧词与 V7-A 恢复 + UI-05 同曲纯音乐→歌词恢复 LyricGroup
                    {
                        // UI-02：A -> B -> A 复用同一 LyricLayer 时，preserveScroll=false 必须归零 _scrollTime 与 PeakBlur
                        const string lineA = "I scream, you scream, we all scream for ice cream, every single day";
                        var actA = baseAct with
                        {
                            Title = "Marquee Reset Song",
                            Subtitle = "Ordinary Artist",
                            IsInstrumental = false,
                            Lyric = lineA,
                            LyricSub = null,
                            Cue = new LyricCue(TimeSpan.FromSeconds(10), 1),
                            LyricPosition = TimeSpan.FromSeconds(10.05),
                        };
                        win.SetActivityForTest(actA);
                        LayoutWindow(win);
                        StepFrames(win, ref nowMs, 95);
                        var layerA = win.LyricA.Text == lineA ? win.LyricA : win.LyricB;
                        var scrolledA = layerA.IsScrolling && layerA.ScrollTime > 0.9;

                        var actB = actA with
                        {
                            Lyric = "Short bridge line",
                            Cue = new LyricCue(TimeSpan.FromSeconds(14), 1),
                            LyricPosition = TimeSpan.FromSeconds(14.05),
                        };
                        win.SetActivityForTest(actB);
                        StepFrames(win, ref nowMs, 25);

                        win.SetActivityForTest(actA with
                        {
                            Cue = new LyricCue(TimeSpan.FromSeconds(18), 1),
                            LyricPosition = TimeSpan.FromSeconds(18.05),
                        });
                        // 单独校验 LyricLayer.SetText 同文本早退分支在 preserveScroll=false 时归零 _scrollTime 与 PeakBlur
                        var directLayer = new LyricLayer { MaxTextWidth = 200 };
                        directLayer.SetText(lineA, null, 13.0, 1.0);
                        directLayer.AdvanceScroll(1.5);
                        directLayer.SetBlur(5.0);
                        var directBefore = directLayer.ScrollTime > 1.0 && directLayer.PeakBlur > 4.0;
                        directLayer.SetText(lineA, null, 13.0, 1.0, preserveScroll: true);
                        var directPreserved = directLayer.ScrollTime > 1.0;
                        directLayer.SetText(lineA, null, 13.0, 1.0, preserveScroll: false);
                        var directReset = directBefore && directPreserved && directLayer.ScrollTime == 0 && directLayer.PeakBlur == 0;
                        var resetOnReuse = scrolledA && layerA.ScrollTime == 0 && directReset;

                        // UI-03：非玫瑰窗空句（Lyric -> null）落稳后清空旧词、恢复 V7-A 且无旧句闪回；减少动画模式快速清零并停渲染
                        var actWide = actA with
                        {
                            Title = "Gap Clear Track",
                            Lyric = "A very long lyric line before returning to title",
                            Cue = new LyricCue(TimeSpan.FromSeconds(22), 1),
                            LyricPosition = TimeSpan.FromSeconds(22.05),
                        };
                        win.SetActivityForTest(actWide);
                        StepFrames(win, ref nowMs, 40);
                        win.SetActivityForTest(actWide with { Lyric = null, LyricSub = null, Cue = null });
                        StepFrames(win, ref nowMs, 55);
                        var clearedAfterGap = win.TitleGroup.Opacity > 0.99
                            && win.LyricA.Text == "" && win.LyricB.Text == ""
                            && win.LyricA.TextWidth == 0 && win.LyricB.TextWidth == 0;

                        win.SetActivityForTest(actWide with
                        {
                            Lyric = "Fresh lyric after intro gap",
                            Cue = new LyricCue(TimeSpan.FromSeconds(28), 1),
                            LyricPosition = TimeSpan.FromSeconds(28.05),
                        });
                        var kineticRecovered = win.IsKineticTitleToLyricActiveForTest;
                        StepFrames(win, ref nowMs, 70);

                        var prevReduced03 = MotionPreferences.ReducedMotionOverrideForTest;
                        var reducedClearedImmediate = false;
                        try
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = true;
                            win.SetActivityForTest(actWide with { IsPlaying = false, Lyric = null, LyricSub = null, Cue = null });
                            StepFrames(win, ref nowMs, 6); // 减少动画弹簧在 ~32ms (2-3 帧) 内无过冲收敛
                            reducedClearedImmediate = win.LyricA.Text == "" && win.LyricB.Text == "" && !win.IsRenderHooked;
                        }
                        finally
                        {
                            MotionPreferences.ReducedMotionOverrideForTest = prevReduced03;
                        }

                        // UI-05：同曲 IsInstrumental true -> false 切回有歌词时，LyricGroup.Opacity 必须恢复为 1（绝不卡死在 0）
                        var sameTrackInst = baseAct with
                        {
                            Title = "Same Track Inst To Vocal",
                            Subtitle = "Ordinary Composer",
                            IsInstrumental = true,
                            Lyric = Lyrics.InstrumentalNoticeEnglish,
                            LyricSub = null,
                            Cue = null,
                            LyricPosition = TimeSpan.FromSeconds(5),
                        };
                        win.SetActivityForTest(sameTrackInst);
                        StepFrames(win, ref nowMs, 60);
                        var wasInstHidden = win.InstrumentalPrism.Mix > 0.95 && win.LyricGroup.Opacity == 0;

                        win.SetActivityForTest(sameTrackInst with
                        {
                            IsInstrumental = false,
                            Lyric = "Vocals enter on the same track",
                            Cue = new LyricCue(TimeSpan.FromSeconds(30), 1),
                            LyricPosition = TimeSpan.FromSeconds(30.05),
                        });
                        StepFrames(win, ref nowMs, 70);
                        var vocalVisibleAfterInst = wasInstHidden
                            && win.InstrumentalPrism.Opacity == 0
                            && win.TitleGroup.Opacity < 0.01
                            && win.LyricGroup.Opacity > 0.99;

                        results.Add((
                            "STA 4o. UI-02/UI-03/UI-05：A→B→A 滚动归零、非玫瑰窗空句清旧词复原 V7-A、同曲纯音乐→歌词显露 LyricGroup",
                            resetOnReuse && clearedAfterGap && kineticRecovered && reducedClearedImmediate && vocalVisibleAfterInst,
                            $"u02={resetOnReuse}(scroll={layerA.ScrollTime:F2}), u03=(clear={clearedAfterGap},v7a={kineticRecovered},rm={reducedClearedImmediate}), u05={vocalVisibleAfterInst}(lg={win.LyricGroup.Opacity:F2},tg={win.TitleGroup.Opacity:F2},ip={win.InstrumentalPrism.Opacity:F2})"));
                    }

                    // 4p. UI-04 艺人开场三项修复：时钟冷启动中段禁误触、PulseEnabled=false 去重不重播、H1 Dwell 遇真实人声提前退场
                    {
                        var coldWin = new IslandWindow { Width = 880, Height = 200 };
                        var coldOk = false;
                        var dedupOk = false;
                        var dwellAdvanceOk = false;
                        var detail04 = "";
                        try
                        {
                            var t04 = 300_000L;
                            coldWin.ClockMsOverrideForTest = () => t04;
                            var clockAct = new IslandActivity
                            {
                                Id = "clock:time",
                                ProviderId = "clock",
                                Priority = ActivityPriority.Low,
                                Title = "13:20",
                                Subtitle = "Fri",
                                WantsMainSlot = true,
                            };
                            // Part 1: Clock -> mid-song KAF (TitleHoldMs 期间 LyricPosition=0 但真实 timeline=45s) 不应误触发开场
                            coldWin.SetActivityForTest(clockAct);
                            coldWin.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                                TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(200), true, true);
                            var midKaf = baseAct with
                            {
                                Title = "過去を喰らう",
                                Subtitle = "花譜",
                                Progress = 0.225,
                                Lyric = null,
                                Cue = null,
                                LyricPosition = TimeSpan.Zero,
                            };
                            coldWin.SetActivityForTest(midKaf);
                            var skippedColdMid = !coldWin.IsKafIntroActiveForTest;

                            // 切到另一首 KAF 曲首（2s）仍正常触发
                            coldWin.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(200), true, true);
                            coldWin.SetActivityForTest(midKaf with { Title = "糸", Progress = 0.01 });
                            coldOk = skippedColdMid && coldWin.IsKafIntroActiveForTest;

                            // Part 3: H1 InDwell 期间，纯音乐占位不提前截断，真实人声歌词一到即平滑切入 InExit
                            StepFrames(coldWin, ref t04, 248); // ~3.97s -> KAF InDwell [3.85s, 5.30s]
                            var enteredDwell = coldWin.IsKafIntroActiveForTest && coldWin.ArtistIntroH1FrameForTest.InDwell;
                            coldWin.SetActivityForTest(midKaf with
                            {
                                Title = "糸",
                                Progress = 0.02,
                                IsInstrumental = true,
                                Lyric = Lyrics.InstrumentalNoticeEnglish,
                            });
                            StepFrames(coldWin, ref t04, 2);
                            var instStillDwell = coldWin.IsKafIntroActiveForTest && coldWin.ArtistIntroH1FrameForTest.InDwell;

                            coldWin.SetActivityForTest(midKaf with
                            {
                                Title = "糸",
                                Progress = 0.03,
                                IsInstrumental = false,
                                Lyric = "最初のフレーズ",
                                Cue = new LyricCue(TimeSpan.FromSeconds(4), 1),
                                LyricPosition = TimeSpan.FromSeconds(4.05),
                            });
                            StepFrames(coldWin, ref t04, 2);
                            var enteredExitEarly = coldWin.IsKafIntroActiveForTest && coldWin.ArtistIntroH1FrameForTest.InExit;
                            StepFrames(coldWin, ref t04, 35); // ~0.56s 走完 0.48s InExit
                            var finishedIntoLyrics = !coldWin.IsKafIntroActiveForTest && coldWin.LyricGroup.Opacity > 0.99;
                            dwellAdvanceOk = enteredDwell && instStillDwell && enteredExitEarly && finishedIntoLyrics;
                            detail04 = $"cold={coldOk}(skip={skippedColdMid}), dwell=({enteredDwell}/{instStillDwell}/{enteredExitEarly}/{finishedIntoLyrics})";
                        }
                        finally
                        {
                            coldWin.Close();
                        }

                        // Part 2: PulseEnabled=false 时，切到其他视图再切回同一首仍在播的 Alan Walker 绝不重播开场
                        using (var dedupSched = new ActivityScheduler())
                        {
                            var fakeMedia = new FakeMediaProvider("media");
                            var fakeNotice = new FakeMediaProvider("weather");
                            dedupSched.Register(fakeMedia);
                            dedupSched.Register(fakeNotice);
                            var dedupWin = new IslandWindow { Width = 880, Height = 200 };
                            try
                            {
                                var tDedup = 350_000L;
                                dedupWin.ClockMsOverrideForTest = () => tDedup;
                                dedupWin.TimelineSnapshotOverrideForTest = () => new MediaTimelineSnapshot(
                                    TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(200), true, true);
                                dedupWin.BindScheduler(dedupSched);
                                dedupWin.SetMediaPulseEnabled(false);

                                var awFaded = baseAct with
                                {
                                    Title = "Faded",
                                    Subtitle = "Alan Walker",
                                    Progress = 0.005,
                                    Lyric = null,
                                    Cue = null,
                                };
                                fakeMedia.Push(awFaded);
                                dedupWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                                var startedOnce = dedupWin.IsAlanWalkerIntroActiveForTest;
                                StepFrames(dedupWin, ref tDedup, 360); // 播完整个 AW-2 + H1
                                var finishedOnce = !dedupWin.IsAlanWalkerIntroActiveForTest;

                                // 临时高优通知顶掉媒体视图（媒体仍在后台播放），撤下通知回到同曲不应重播
                                fakeNotice.Push(new IslandActivity
                                {
                                    Id = "weather:alert",
                                    ProviderId = "weather",
                                    Priority = ActivityPriority.High,
                                    Title = "Rain in 10 min",
                                    WantsMainSlot = true,
                                });
                                dedupWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                                fakeNotice.Push(null);
                                dedupWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                                dedupOk = startedOnce && finishedOnce && !dedupWin.IsAlanWalkerIntroActiveForTest;
                                detail04 += $", dedup={dedupOk}(start={startedOnce},fin={finishedOnce},replayed={dedupWin.IsAlanWalkerIntroActiveForTest})";
                            }
                            finally
                            {
                                dedupWin.Close();
                            }
                        }

                        results.Add((
                            "STA 4p. UI-04：时钟冷启动中段禁误触、PulseEnabled=false 切页不重播、H1 Dwell 遇人声平滑提前退场",
                            coldOk && dedupOk && dwellAdvanceOk,
                            detail04));
                    }

                    // 4q. UI-06 挂起清理瞬态特效 + UI-07 纯音乐收起态停跑马灯 0 CPU + UI-10 后台球关闭不误报需求
                    {
                        var fxWin = new IslandWindow { Width = 880, Height = 200 };
                        try
                        {
                            var t06 = 400_000L;
                            fxWin.ClockMsOverrideForTest = () => t06;
                            LayoutWindow(fxWin);

                            // UI-06a: ArtistIntro 中途挂起并恢复 -> 立即清理且同曲不重放
                            var awAct = baseAct with { Title = "Spectre", Subtitle = "Alan Walker", Lyric = null, Cue = null };
                            fxWin.SetActivityForTest(awAct);
                            StepFrames(fxWin, ref t06, 20);
                            var awBefore = fxWin.IsAlanWalkerIntroActiveForTest;
                            fxWin.ApplyFullscreenYieldForTest(true);
                            var awCleared = awBefore && !fxWin.IsAlanWalkerIntroActiveForTest
                                && fxWin.AlanWalkerIntro.Visibility == Visibility.Collapsed
                                && !fxWin.IsRenderHooked;
                            fxWin.ApplyFullscreenYieldForTest(false);
                            var awNoReplay = !fxWin.IsAlanWalkerIntroActiveForTest;

                            // UI-06b: RoseExitPrism 中途挂起 -> 立即清理并还原紧凑视觉层
                            var rc = new LyricCue(TimeSpan.FromSeconds(18), 0, TimeSpan.FromSeconds(30));
                            var roseAct = baseAct with { Title = "Suspend Rose", Subtitle = "Artist", Lyric = null, Cue = rc, LyricPosition = TimeSpan.FromSeconds(26) };
                            fxWin.SetActivityForTest(roseAct);
                            StepFrames(fxWin, ref t06, 50);
                            fxWin.SetActivityForTest(roseAct with { LyricPosition = TimeSpan.FromMilliseconds(29_750) });
                            StepFrames(fxWin, ref t06, 6);
                            var roseExitBefore = fxWin.IsRoseExitActiveForTest;
                            fxWin.ApplyFullscreenYieldForTest(true);
                            var roseExitCleared = roseExitBefore && !fxWin.IsRoseExitActiveForTest
                                && fxWin.RoseExitPrism.Visibility == Visibility.Collapsed
                                && fxWin.CompactTextSlot.Opacity > 0.99;
                            fxWin.ApplyFullscreenYieldForTest(false);

                            // UI-06c: V7-A 与 R1 Echo 中途挂起 -> 立即清理
                            var kinTitle = baseAct with { Title = "Lemon", Subtitle = "Yonezu", Lyric = null, Cue = null };
                            fxWin.SetActivityForTest(kinTitle);
                            StepFrames(fxWin, ref t06, 35);
                            var kinLine1 = kinTitle with { Lyric = "夢ならばどれほどよかったでしょう", Cue = new LyricCue(TimeSpan.FromSeconds(5), 1), LyricPosition = TimeSpan.FromSeconds(5.05) };
                            fxWin.SetActivityForTest(kinLine1);
                            StepFrames(fxWin, ref t06, 8);
                            var kinBefore = fxWin.IsKineticTitleToLyricActiveForTest;
                            fxWin.ApplyFullscreenYieldForTest(true);
                            var kinCleared = kinBefore && !fxWin.IsKineticTitleToLyricActiveForTest
                                && fxWin.KineticTitleLyric.Visibility == Visibility.Collapsed;
                            fxWin.ApplyFullscreenYieldForTest(false);

                            StepFrames(fxWin, ref t06, 10);
                            fxWin.SetActivityForTest(kinLine1 with { Cue = new LyricCue(TimeSpan.FromSeconds(8), 2), LyricPosition = TimeSpan.FromSeconds(8.05) });
                            StepFrames(fxWin, ref t06, 6);
                            var echoBefore = fxWin.LyricEcho.Opacity > 0.05;
                            fxWin.ApplyFullscreenYieldForTest(true);
                            var echoCleared = echoBefore && fxWin.LyricEcho.Opacity == 0;
                            fxWin.ApplyFullscreenYieldForTest(false);

                            // UI-07: 收起态纯音乐长歌名暂停后，隐藏的紧凑跑马灯必须停转（0% 空闲 CPU）
                            var longInst = baseAct with
                            {
                                Title = "A Very Long Symphonic Instrumental Track Title That Overflows Compact Pill Width Easily",
                                Subtitle = "Symphony Orchestra With A Very Long Artist Name That Overflows Compact Slot",
                                IsInstrumental = true,
                                IsPlaying = false,
                                Lyric = null,
                                Cue = null,
                            };
                            fxWin.SetActivityForTest(longInst);
                            LayoutWindow(fxWin);
                            StepFrames(fxWin, ref t06, 70);
                            var instMarqueeStopped = !fxWin.CompactAgyMarquee.IsScrolling
                                && !fxWin.CompactSubtitleMarquee.IsScrolling
                                && !fxWin.IsRenderHooked;

                            // UI-10: 后台音乐小球关闭时，ShouldWantMediaPulseNow 必须返回 false
                            fxWin.SetActivityForTest(new IslandActivity
                            {
                                Id = "clock:time",
                                ProviderId = "clock",
                                Priority = ActivityPriority.Low,
                                Title = "13:25",
                                WantsMainSlot = true,
                            });
                            fxWin.SetBackgroundMusicOrbEnabled(false);
                            fxWin.SetBackgroundMediaPulseForTest(playing: true);
                            StepFrames(fxWin, ref t06, 30);
                            var orbSuppressed = !fxWin.ShouldWantMediaPulseNowForTest
                                && !fxWin.IsMediaPulseOrbDisplayed
                                && !fxWin.IsRenderHooked;

                            results.Add((
                                "STA 4q. UI-06/UI-07/UI-10：挂起清理四类瞬态特效、纯音乐停隐形跑马灯 0 CPU、关闭后台球判据归假",
                                awCleared && awNoReplay && roseExitCleared && kinCleared && echoCleared && instMarqueeStopped && orbSuppressed,
                                $"aw={awCleared}/{awNoReplay}, roseExit={roseExitCleared}, kin={kinCleared}, echo={echoCleared}, inst0Cpu={instMarqueeStopped}(m1={fxWin.CompactAgyMarquee.IsScrolling},m2={fxWin.CompactSubtitleMarquee.IsScrolling},hook={fxWin.IsRenderHooked}), orb={orbSuppressed}"));
                        }
                        finally
                        {
                            fxWin.Close();
                        }
                    }

                    // 4r. UI-08 预展开窗口内暂停保玫瑰窗 + UI-11 暂停态外部拖拽重绘表盘 + SEAM-02 去除二次防倒走并按 PlaybackRate 缩放
                    {
                        using var roseSched = new ActivityScheduler();
                        var fakeRoseMedia = new FakeMediaProvider("media");
                        roseSched.Register(fakeRoseMedia);
                        var roseWin = new IslandWindow { Width = 880, Height = 200 };
                        try
                        {
                            var tRose = 500_000L;
                            roseWin.ClockMsOverrideForTest = () => tRose;
                            roseWin.BindScheduler(roseSched);
                            LayoutWindow(roseWin);

                            var cue = new LyricCue(TimeSpan.FromSeconds(18), 0, TimeSpan.FromSeconds(30));
                            var roseBase = baseAct with
                            {
                                Title = "Rose Regression",
                                Subtitle = "Artist",
                                Lyric = null,
                                LyricSub = null,
                                Cue = cue,
                                LyricPosition = TimeSpan.FromSeconds(25),
                                IsPlaying = true,
                                PlaybackRate = 1.0,
                            };

                            // SEAM-02a: 播放中收到向后 -400ms 偏移/回拖样本，必须立刻回退而非被 ±600ms 地板锁死
                            fakeRoseMedia.Push(roseBase);
                            roseWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                            StepFrames(roseWin, ref tRose, 50);
                            var progAt25 = roseWin.InterludeRose.Progress;
                            fakeRoseMedia.Push(roseBase with { LyricPosition = TimeSpan.FromMilliseconds(24_600) });
                            roseWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                            StepFrames(roseWin, ref tRose, 1);
                            var progAt246 = roseWin.InterludeRose.Progress;
                            var backwardImmediate = progAt246 < progAt25 - 0.02;

                            // SEAM-02b: PlaybackRate=2.0 与 0.5 按倍速缩放 60fps 外推步长
                            fakeRoseMedia.Push(roseBase with { LyricPosition = TimeSpan.FromSeconds(22), PlaybackRate = 2.0 });
                            roseWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                            StepFrames(roseWin, ref tRose, 1);
                            var fast0 = roseWin.InterludeRose.Progress;
                            StepFrames(roseWin, ref tRose, 5); // +80ms 墙钟 -> +160ms 媒体时间
                            var fastDelta = roseWin.InterludeRose.Progress - fast0;
                            var fastRateOk = Math.Abs(fastDelta - (0.16 / 11.0)) < 0.0015;

                            fakeRoseMedia.Push(roseBase with { LyricPosition = TimeSpan.FromSeconds(24), PlaybackRate = 0.5 });
                            roseWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                            StepFrames(roseWin, ref tRose, 1);
                            var slow0 = roseWin.InterludeRose.Progress;
                            StepFrames(roseWin, ref tRose, 5); // +80ms 墙钟 -> +40ms 媒体时间
                            var slowDelta = roseWin.InterludeRose.Progress - slow0;
                            var slowRateOk = Math.Abs(slowDelta - (0.04 / 11.0)) < 0.001;

                            // UI-08: 进入 280ms 预展开窗口后立刻暂停，应中止退场并保留完整玫瑰窗而非空胶囊
                            fakeRoseMedia.Push(roseBase with { LyricPosition = TimeSpan.FromMilliseconds(29_750), IsPlaying = true });
                            roseWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                            StepFrames(roseWin, ref tRose, 5);
                            var startedPreOpen = roseWin.IsRoseExitActiveForTest;
                            fakeRoseMedia.Push(roseBase with { LyricPosition = TimeSpan.FromMilliseconds(29_750), IsPlaying = false });
                            roseWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                            StepFrames(roseWin, ref tRose, 65);
                            var pausedKeepsRose = startedPreOpen
                                && !roseWin.IsRoseExitActiveForTest
                                && roseWin.InterludeRose.Opacity > 0.9
                                && roseWin.TitleGroup.Opacity < 0.05;

                            // UI-11: 暂停收起且渲染停转时，外部拖拽至同间奏另一位置必须立即重绘表盘且保持 0 CPU
                            fakeRoseMedia.Push(roseBase with { LyricPosition = TimeSpan.FromSeconds(20), IsPlaying = false });
                            roseWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                            StepFrames(roseWin, ref tRose, 20);
                            var pausedIdle20 = !roseWin.IsRenderHooked;
                            var progPaused20 = roseWin.InterludeRose.Progress;
                            fakeRoseMedia.Push(roseBase with { LyricPosition = TimeSpan.FromSeconds(26), IsPlaying = false });
                            roseWin.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                            var pausedSeekRepainted = pausedIdle20
                                && roseWin.InterludeRose.Progress > progPaused20 + 0.35
                                && !roseWin.IsRenderHooked;

                            results.Add((
                                "STA 4r. UI-08/UI-11/SEAM-02：预展开暂停保彩窗、暂停外拖重绘表盘 0 CPU、向后偏移即刻响应且倍速缩放外推",
                                backwardImmediate && fastRateOk && slowRateOk && pausedKeepsRose && pausedSeekRepainted,
                                $"back={backwardImmediate}({progAt25:F3}->{progAt246:F3}), rate2x={fastRateOk}({fastDelta:F5}), rate0.5x={slowRateOk}({slowDelta:F5}), u08={pausedKeepsRose}(op={roseWin.InterludeRose.Opacity:F2}), u11={pausedSeekRepainted}({progPaused20:F3}->{roseWin.InterludeRose.Progress:F3},hook={roseWin.IsRenderHooked})"));
                        }
                        finally
                        {
                            roseWin.Close();
                        }
                    }
                }
                finally
                {
                    win.Close();
                }
            }
            catch (Exception ex)
            {
                results.Add(("LyricEffectsTests STA 执行无异常", false, ex.ToString()));
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(30_000))
            results.Add(("LyricEffectsTests STA 在 30s 内完成", false, "STA 线程超时"));

        return results;
    }

    private static (bool ok, string detail) CheckRoseSelection(IslandActivity sample)
    {
        // A second seeded generator makes the exact draw sequence observable,
        // including intentional consecutive repeats. The live UI uses Random.Shared.
        var expected = new Random(1705);
        var picks = new RoseSelection(new Random(1705));
        var counts = new int[6];
        var boundaryOk = true;
        var held = true;
        var repeats = 0;
        for (var i = 0; i < 600; i++)
        {
            var start = TimeSpan.FromSeconds(18 + i * 30);
            var activity = sample with
            {
                Cue = new LyricCue(start, 0, start + TimeSpan.FromSeconds(18)),
                LyricPosition = start + TimeSpan.FromSeconds(4),
            };
            var old = picks.Selected;
            var chosen = expected.Next(counts.Length);
            boundaryOk &= picks.Observe(activity) && (int)picks.Selected == chosen;
            if (i != 0 && picks.Selected == old) repeats++;
            counts[(int)picks.Selected]++;
            held &= !picks.Observe(activity with { IsPlaying = false })
                && !picks.Observe(activity with { LyricPosition = start + TimeSpan.FromSeconds(1) })
                && !picks.Observe(activity with { ProviderId = "clock", Cue = null })
                && !picks.Observe(activity with { LyricPosition = start + TimeSpan.FromSeconds(17.89) })
                && (int)picks.Selected == chosen;
            sample = activity;
        }
        boundaryOk &= picks.Observe(sample with { Title = "New Song" })
            && !picks.Observe(sample with { Cue = null })
            && picks.Observe(sample with { Title = "New Song" })
            && !picks.Observe(null)
            && picks.Observe(sample with { Title = "New Song" });
        return (boundaryOk && held && repeats > 0 && Array.TrueForAll(counts, x => x > 0),
            $"boundaries={boundaryOk}, stable={held}, repeats={repeats}, counts={string.Join(',', counts)}");
    }

    private static (bool ok, string detail) CheckRoseSpectrum(string? shotDir)
    {
        // Test the production FFT with two separated tones, then digital silence.
        using var audio = new AudioPulse();
        var samples = new float[1024];
        int Peak(int hz)
        {
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (float)(.6 * Math.Sin(Math.Tau * hz * i / 48000));
            for (int frame = 0; frame < 28; frame++)
            {
                _ = audio.ReadRoseSpectrum();
                audio.ProcessFloatSamplesForTest(samples);
            }
            var data = audio.ReadRoseSpectrum();
            if (data.IsEmpty) return -2;
            int peak = 0;
            for (var i = 1; i < data.Length; i++)
                if (data[i] > data[peak]) peak = i;
            return data[peak] > .04 ? peak : -1;
        }
        int low = Peak(94), high = Peak(8100), silent = Peak(0);
        if (low is < 0 or > 5 || high < 24 || silent != -1)
            return (false, $"FFT peaks {low}, {high}, {silent}");

        var full = new float[RoseSpectrum.Count];
        Array.Fill(full, 1f);
        const int size = 206;
        var before = new int[size * size];
        var after = new int[size * size];
        foreach (var design in Enum.GetValues<RoseVariant>())
        {
            var rose = new RoseWindow { Width = 103, Height = 103 };
            rose.Select(design);
            rose.Measure(new Size(103, 103));
            rose.Arrange(new Rect(0, 0, 103, 103));
            RenderTargetBitmap Capture(int[] pixels)
            {
                rose.UpdateLayout();
                var image = new RenderTargetBitmap(size, size, 192, 192, PixelFormats.Pbgra32);
                image.Render(rose);
                image.CopyPixels(pixels, size * 4, 0);
                return image;
            }
            foreach (double progress in new[] { 0, .5, 1, .25 })
            {
                rose.SetProgress(progress);
                rose.SetSpectrum(default);
                Capture(before);
                rose.SetSpectrum(full);
                var image = Capture(after);
                int changed = 0;
                for (int i = 0; i < after.Length; i++)
                {
                    if (before[i] == after[i]) continue;
                    double x = (i % size + .5) / 2 - 51.5, y = (i / size + .5) / 2 - 51.5;
                    double radius = Math.Sqrt(x * x + y * y);
                    int tick = ((int)Math.Round(Math.Atan2(x, -y) * 72 / Math.Tau) + 72) % 72;
                    bool lit = design == RoseVariant.Cathedral
                        ? tick < progress * 72 : (tick == 0 ? 72 : tick) <= progress * 72;
                    if (!lit || radius < 35.8 || radius > 44.7)
                        return (false, $"{design} p={progress} tick={tick} radius={radius:F2}");
                    changed++;
                }
                if (progress > 0 && changed < 30) return (false, $"{design} missed tick response");
                if (shotDir is not null && progress == .5)
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(image));
                    using var stream = File.Create(Path.Combine(shotDir, $"tick-{design}.png"));
                    encoder.Save(stream);
                }
            }
        }
        return (true, $"FFT {low}/{high}, silence, 6 designs × 4 progress samples");
    }

    private static (bool ok, string detail) CheckRoseArrival()
    {
        // Forward and reverse samples include the final petal at twelve o'clock.
        for (var n = 1; n <= 12; n++)
        {
            var index = n % 12;
            var start = new RoseTiming((n - 1) / 12d);
            var half = new RoseTiming((n - .5) / 12d);
            var end = new RoseTiming(n / 12d);
            var almost = new RoseTiming((n - .01) / 12d);
            if (start.Main(index) != 0 || Math.Abs(half.Main(index) - .5) > 1e-9
                || end.Main(index) != 1 || almost.Main(index) >= 1
                || half.Accent(n - 1) != 1 || start.Accent(n - 1) != 0
                || half.SideBeadLight(n - 1) > 1e-9 || end.SideBeadLight(n - 1) != 1
                || end.Completed != n || almost.Completed != n - 1)
                return (false, $"pane {n} did not meet the hand");
        }
        // Sample both ramps across the entire dial, including the last pair at 100%.
        for (var i = 0; i < 17; i++)
        {
            var wing = i >= 12;
            var index = wing ? i - 12 : i;
            var start = wing ? (index + 1) * 12 / 5d - .32 : index + .5;
            var previous = 0d;
            for (var k = -1; k <= 33; k++)
            {
                var frame = new RoseTiming((start + k * .01) / 12);
                var light = wing ? frame.WingLight(index) : frame.SideBeadLight(index);
                if (light < previous || light - previous > .05 || (k <= 0 && light > 1e-9)
                    || (k >= 32 && light < 1 - 1e-9))
                    return (false, $"light {i}, step {k}: {previous} -> {light}");
                previous = light;
            }
        }
        for (var tick = 1; tick <= 72; tick++)
        {
            var p = tick / 72d;
            if (new RoseTiming(p - .00001).Ticks != tick - 1 || new RoseTiming(p).Ticks != tick)
                return (false, $"early or late tick {tick}");
        }

        // Sample each destination ray in the real 2x drawing. At halfway only
        // the inner glass is lit. At contact the outer tip must already be lit.
        const int size = 206;
        var pixels = new byte[size * size * 4];
        int Light(double n, int from, int to)
        {
            var total = 0;
            for (var offset = -3; offset <= 3; offset++)
            {
                var a = n * Math.Tau / 12 + offset * Math.PI / 180;
                for (var r = from * 2; r <= to * 2; r++)
                {
                    var x = (int)(size / 2 + Math.Sin(a) * r);
                    var y = (int)(size / 2 - Math.Cos(a) * r);
                    var b = (y * size + x) * 4;
                    total += pixels[b] + pixels[b + 1] + pixels[b + 2];
                }
            }
            return total;
        }

        var checkedRays = 0;
        var cathedralPanes = 0;
        foreach (var design in Enum.GetValues<RoseVariant>())
        {
            var rose = new RoseWindow { Width = 103, Height = 103 };
            rose.Select(design);
            rose.Measure(new Size(103, 103));
            rose.Arrange(new Rect(0, 0, 103, 103));
            void Render(double p)
            {
                rose.SetProgress(p);
                rose.UpdateLayout();
                var frame = new RenderTargetBitmap(size, size, 192, 192, PixelFormats.Pbgra32);
                frame.Render(rose);
                frame.CopyPixels(pixels, size * 4, 0);
            }

            for (var n = 1; n <= 12; n++)
            {
                if (design == RoseVariant.Cathedral)
                {
                    // B1 lights the whole pane in place, starting at 12 o'clock.
                    Render((n - 1) / 12d);
                    var dark = Light(n - 1, 23, 35);
                    var adjacent = Light(n % 12, 23, 35);
                    Render((n - .5) / 12d);
                    var middle = Light(n - 1, 23, 35);
                    Render(n / 12d);
                    var lit = Light(n - 1, 23, 35);
                    if (middle <= dark * 1.2 || lit <= middle * 1.1 || Light(n % 12, 23, 35) != adjacent)
                        return (false, $"B1 pane {n}: {dark}/{middle}/{lit}, adjacent {adjacent}/{Light(n % 12, 23, 35)}");
                    cathedralPanes++;
                    continue;
                }
                Render((n - 1) / 12d);
                var inner = Light(n, 21, 24);
                Render((n - .5) / 12d);
                var growing = Light(n, 21, 24);
                var tipBefore = Light(n, 33, 37);
                if (design is RoseVariant.Vesper or RoseVariant.Lotus)
                {
                    // The bead stays dim until contact, then brightens in place.
                    var side = design == RoseVariant.Vesper ? 35 : 34;
                    int Bead() => Light(n - .5, side - 1, side + 1);
                    var contact = Bead();
                    Render((n - .501) / 12d);
                    var beforeContact = Bead();
                    Render((n - .34) / 12d);
                    var midway = Bead();
                    Render((n - .18) / 12d);
                    var full = Bead();
                    if (Math.Abs(contact - beforeContact) > .05 * contact || full < 1.25 * contact
                        || midway <= contact || midway >= full)
                        return (false, $"{design} bead {n}: {beforeContact}/{contact}/{midway}/{full}");
                }

                // The glass behind the tip must not flash a second time on arrival.
                var radius = design == RoseVariant.Lotus ? 31 : 34;
                Render((n - .001) / 12d);
                var before = Light(n, radius - 1, radius + 1);
                Render(n / 12d);
                if (Light(n, radius - 1, radius + 1) > 1.1 * before)
                    return (false, $"{design} pane {n}h flashed on arrival");
                var tipAt = Light(n, 33, 37);
                if (growing <= inner * 1.2 || tipAt <= tipBefore * 1.25)
                    return (false, $"{design} {n}h inner={inner}/{growing} tip={tipBefore}/{tipAt}");
                checkedRays++;
            }
        }
        return (checkedRays == 60 && cathedralPanes == 12, $"verified {checkedRays} arrival angles and {cathedralPanes} cathedral panes");
    }

    private static (bool ok, string detail) CheckRoseExitColors(string? shotDir)
    {
        const int width = 240, height = 50;
        var beam = new RoseExitPrismView { Width = width, Height = height };
        beam.Measure(new Size(width, height));
        beam.Arrange(new Rect(0, 0, width, height));
        var sheet = new DrawingVisual();
        var colors = new HashSet<Color>();
        var pixel = new byte[4];
        using (var dc = sheet.RenderOpen())
        {
            foreach (var design in Enum.GetValues<RoseVariant>())
            {
                var glass = RoseGlass.For(design);
                beam.Begin(glass.ExitPalette);
                var y = (int)design * 110;
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, y, 110, 110));
                dc.PushTransform(new TranslateTransform(55, y + 55));
                glass.Draw(dc, 1, RoseExitPrismView.EvaluateFrame(.125).RoseSparkBoost);
                dc.Pop();
                foreach (var light in new[] { 0d, .5, 1d })
                {
                    beam.UpdateState(.4, width, light);
                    beam.UpdateLayout();
                    var frame = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
                    frame.Render(beam);
                    // Sample the halo away from the white-hot line in premultiplied BGRA.
                    frame.CopyPixels(new Int32Rect(width, height + 5, 1, 1), pixel, 4, 0);
                    var rim = beam.RimBrush.Color;
                    bool Matches(byte component, int index) => Math.Abs(component * pixel[3] / 255d - pixel[index]) < 3;
                    if (pixel[3] < 20 || !Matches(rim.R, 2) || !Matches(rim.G, 1) || !Matches(rim.B, 0))
                        return (false, $"{design} light={light} halo differs from rim");
                    if (light == .5) continue;
                    colors.Add(rim);
                    var bounds = new Rect(110 + width * light, y, width, 110);
                    dc.DrawRectangle(light == 0 ? Brushes.Black : Brushes.White, null, bounds);
                    dc.DrawImage(frame, new Rect(bounds.X, y + 30, width, height));
                }
            }
        }
        if (shotDir is not null)
        {
            var gallery = new RenderTargetBitmap(1180, 220 * Enum.GetValues<RoseVariant>().Length, 192, 192, PixelFormats.Pbgra32);
            gallery.Render(sheet);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(gallery));
            using var file = File.Create(Path.Combine(shotDir, "rose-exit-palettes.png"));
            encoder.Save(file);
        }
        return (colors.Count == 12, $"unique theme colors={colors.Count}/12");
    }

    private static (bool ok, string detail) CheckRoseGlass(string? shotDir)
    {
        const int px = 206;
        var pixels = new byte[px * px * 4];
        var panel = new DrawingVisual();
        var signatures = new HashSet<string>();
        var brightened = 0;
        var stable = true;
        var steps = new[] { 0d, .25, .5, .75, 1d, .5 };
        using (var gallery = panel.RenderOpen())
        {
            foreach (var design in Enum.GetValues<RoseVariant>())
            {
                var rose = new RoseWindow { Width = 103, Height = 103 };
                rose.Select(design);
                rose.Measure(new Size(103, 103));
                rose.Arrange(new Rect(0, 0, 103, 103));
                long first = 0;
                string? half = null;
                for (int j = 0; j < steps.Length; j++)
                {
                    rose.SetProgress(steps[j]);
                    rose.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(px, px, 192, 192, PixelFormats.Pbgra32);
                    bitmap.Render(rose);
                    bitmap.CopyPixels(pixels, px * 4, 0);
                    var signature = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels));
                    if (j == 5)
                    {
                        stable &= half == signature;
                        continue;
                    }
                    if (j == 2) half = signature;
                    signatures.Add(signature);
                    long light = 0;
                    for (var b = 0; b < pixels.Length; b += 4) light += pixels[b] + pixels[b + 1] + pixels[b + 2];
                    if (j == 0) first = light;
                    if (j == 4 && light > first * 1.15) brightened++;
                    if (shotDir is not null)
                    {
                        bitmap.Freeze();
                        var bounds = new Rect(j * 112, (int)design * 112, 103, 103);
                        gallery.DrawEllipse(Brushes.Black, null, new(bounds.X + 51.5, bounds.Y + 51.5), 51.5, 51.5);
                        gallery.DrawImage(bitmap, bounds);
                    }
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(shotDir))
        {
            var sheet = new RenderTargetBitmap(1102, 224 * Enum.GetValues<RoseVariant>().Length - 18, 192, 192, PixelFormats.Pbgra32);
            sheet.Render(panel);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(sheet));
            using var file = File.Create(Path.Combine(shotDir, "rose-five-phases.png"));
            encoder.Save(file);
        }
        return (signatures.Count == 30 && brightened == 6 && stable,
            $"distinct={signatures.Count}/30, brightened={brightened}/6, seekStable={stable}");
    }


    private static void StepFrames(IslandWindow win, ref long nowMs, int count)
    {
        for (var i = 0; i < count; i++)
        {
            nowMs += 16;
            win.StepRenderFrameForTest(0.016);
        }
    }

    private static void LayoutWindow(IslandWindow win)
    {
        var w = !double.IsNaN(win.Width) && win.Width > 0 ? win.Width : 880.0;
        var h = Math.Max(168.0, win.CanvasHeight + 28.0);
        win.IslandBody.Measure(new Size(w, h));
        win.IslandBody.Arrange(new Rect(0, 0, w, h));
        win.IslandBody.UpdateLayout();
    }

    private static BitmapSource CreateCoverBitmap()
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var g = new LinearGradientBrush(Color.FromRgb(0xFF, 0x7A, 0x59), Color.FromRgb(0xA4, 0x6B, 0xFF), 45);
            g.Freeze();
            dc.DrawRectangle(g, null, new Rect(0, 0, 64, 64));
        }
        var rtb = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void SaveShot(IslandWindow win, string path)
    {
        LayoutWindow(win);
        var w = 880;
        var h = 160;
        var rtb = new RenderTargetBitmap(w * 2, h * 2, 192, 192, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new SolidColorBrush(Color.FromRgb(0xF1, 0xEE, 0xE6));
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
            var vb = new VisualBrush(win.IslandBody) { Stretch = Stretch.None, AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Top };
            dc.DrawRectangle(vb, null, new Rect(0, 12, w, h - 12));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static void SaveExpandedShot(IslandWindow win, string path, Color backdropColor)
    {
        var bw = 560.0;
        var bh = Math.Max(184.0, win.CanvasHeight);
        win.IslandBody.Measure(new Size(bw, bh));
        win.IslandBody.Arrange(new Rect(0, 0, bw, bh));
        win.IslandBody.UpdateLayout();

        const int shotW = 470;
        const int shotH = 212;
        var cropX = (bw - shotW) * 0.5;
        var cropY = (bh - shotH) * 0.5;
        var rtb = new RenderTargetBitmap(shotW * 2, shotH * 2, 192, 192, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new SolidColorBrush(backdropColor);
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, shotW, shotH));
            var vb = new VisualBrush(win.IslandBody)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(cropX, cropY, shotW, shotH),
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, shotW, shotH));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private sealed class FakeMediaProvider(string id = "media") : IIslandProvider
    {
        public string Id => id;
        public event Action<IslandActivity?>? ActivityChanged;
        public System.Threading.Tasks.Task StartAsync() => System.Threading.Tasks.Task.CompletedTask;
        public void Stop() { }
        public void Push(IslandActivity? act) => ActivityChanged?.Invoke(act);
    }
}
