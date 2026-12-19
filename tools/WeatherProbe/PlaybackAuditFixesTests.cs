using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;

namespace WeatherProbe;

/// <summary>
/// Shima 播放页审查全量实锤修复回归测试套件：
/// 覆盖同源播放态权重、旧封面追查基线、跨应用清缓存、纯时长变化解耦、未知标题跳过搜词、
/// 中途接入 >5s 时间轴补偿、空艺人严格匹配、10s 时长分桶缓存、切歌取消在途请求、主机级 -460 退避、
/// yrc->tlyric MAD 译文对齐，以及全部 IslandWindow UI 判据。
/// </summary>
public static class PlaybackAuditFixesTests
{
    public static bool Run()
    {
        Console.WriteLine("=== Shima 播放页审查问题修复专项回归自检 ===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        {
            var tmp = Path.Combine(Path.GetTempPath(), $"islandx-media-pause-{Guid.NewGuid():N}");
            var provider = new MediaSessionProvider(new RecentMediaStore(tmp));
            try
            {
                int publications = 0;
                provider.ActivityChanged += _ => publications++;
                for (int i = 0; i < 20; i++)
                {
                    provider.SetVisualsSuspended(true);
                    provider.SetVisualsSuspended(true);
                    provider.OnPublishTimerTick();
                    provider.SetVisualsSuspended(false);
                    provider.SetVisualsSuspended(false);
                }
                Check("暂停期间丢弃排队的 UI tick，每次恢复仅刷新一次", publications == 20, $"count={publications}");
                provider.ActivityChanged += _ =>
                {
                    if (publications != 21) return;
                    provider.SetVisualsSuspended(true);
                    provider.PublishFromCache();
                };
                provider.OnPublishTimerTick();
                Check("持闸期间的挂起不会漏掉并发会话直调", publications == 22, $"count={publications}");
            }
            finally
            {
                provider.Stop();
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            }
        }

        // ---- 1. MediaSessionPick：同 AppId 内播放态优先于信息全但已暂停的会话，且保持网易云原生+InfLink 同态优选 ----
        {
            var browserSessions = new[]
            {
                new MediaSessionInfo(0, "msedge.exe", HasTimeline: true, HasGenre: true, HasTitle: true, IsPlaying: false),
                new MediaSessionInfo(1, "msedge.exe", HasTimeline: false, HasGenre: false, HasTitle: true, IsPlaying: true),
            };
            var pickedBrowser = MediaSessionPick.Choose(browserSessions, currentIndex: 0);

            var ncmSessions = new[]
            {
                new MediaSessionInfo(0, "cloudmusic.exe", HasTimeline: false, HasGenre: false, HasTitle: true, IsPlaying: true),
                new MediaSessionInfo(1, "cloudmusic.exe", HasTimeline: true, HasGenre: true, HasTitle: true, IsPlaying: true),
            };
            var pickedNcm = MediaSessionPick.Choose(ncmSessions, currentIndex: 0);

            Check("MediaSessionPick 同 AppId 播放态优先压过已暂停会话，同态下仍优先 InfLink 时间轴会话",
                pickedBrowser == 1 && pickedNcm == 1,
                $"browser={pickedBrowser}, ncm={pickedNcm}");
        }

        // ---- 2. 纯时长变化不判作切歌；旧封面基线在切歌/追查期保持不归零；跨应用切换清缓存 ----
        {
            var sameTrack = !MediaSessionProvider.IsTrackIdentityChanged(
                "Song", "Artist", "Artist", "Album", "cloudmusic.exe", "NCM-100",
                "Song", "Artist", "Artist", "Album", "cloudmusic.exe", "NCM-100");
            var diffNcm = MediaSessionProvider.IsTrackIdentityChanged(
                "Song", "Artist", "Artist", "Album", "cloudmusic.exe", "NCM-100",
                "Song", "Artist", "Artist", "Album", "cloudmusic.exe", "NCM-200");
            var baselineKeep = MediaSessionProvider.ResolveArtworkBaselineHash("HASH_OLD", "") == "HASH_OLD"
                && MediaSessionProvider.ResolveArtworkBaselineHash("", "HASH_STALE") == "HASH_STALE";
            var crossAppClear = MediaSessionProvider.ShouldClearCachedTrackOnAttach("Spotify.exe", "msedge.exe")
                && !MediaSessionProvider.ShouldClearCachedTrackOnAttach("cloudmusic.exe", "cloudmusic.exe")
                && !MediaSessionProvider.ShouldClearCachedTrackOnAttach("", "cloudmusic.exe");

            Check("曲目身份与时长解耦、切歌封面基线保留防旧图误采信、跨应用切换立即清缓存",
                sameTrack && diffNcm && baselineKeep && crossAppClear,
                $"same={sameTrack}, diffNcm={diffNcm}, base={baselineKeep}, crossApp={crossAppClear}");
        }

        // ---- 3. 中途接入正在播放曲目（LastUpdatedTime > 5s）按曲目窗口准确外推，拒绝超长陈旧时间戳 ----
        {
            var t0 = new DateTime(2026, 12, 14, 1, 0, 0, DateTimeKind.Utc);
            var dur = TimeSpan.FromSeconds(240);

            TimeSpan rep1 = TimeSpan.MinValue;
            DateTime repUtc1 = DateTime.MinValue, tlUtc1 = DateTime.MinValue;
            long tick1 = 0;
            bool was1 = false;
            var (mid45s, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.FromSeconds(10), dur, isPlaying: true, t0.AddSeconds(-45), t0, 100_000,
                ref rep1, ref repUtc1, ref tlUtc1, ref tick1, ref was1);

            TimeSpan rep2 = TimeSpan.MinValue;
            DateTime repUtc2 = DateTime.MinValue, tlUtc2 = DateTime.MinValue;
            long tick2 = 0;
            bool was2 = false;
            var (stale3h, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.FromSeconds(10), dur, isPlaying: true, t0.AddHours(-3), t0, 100_000,
                ref rep2, ref repUtc2, ref tlUtc2, ref tick2, ref was2);

            Check("中途接入 >5s 滞后（45s）在时长窗口内准确外推至 55s，3 小时陈旧时间戳被拒",
                mid45s == TimeSpan.FromSeconds(55) && stale3h == TimeSpan.FromSeconds(10),
                $"mid45s={mid45s}, stale3h={stale3h}");
        }

        // ---- 4. RecentMediaStore.UpdateDuration 原地更新时长不重复记录、不改 MRU 顺序、钳位进度 ----
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"shima-recent-dur-{Guid.NewGuid():N}");
            try
            {
                var store = new RecentMediaStore(tmpDir);
                store.RecordTrack("First", "ArtistA", "AlbumA", "cloudmusic.exe", sourceTrackId: "101", lastPositionSeconds: 120, durationSeconds: 200);
                store.RecordTrack("Second", "ArtistB", "AlbumB", "cloudmusic.exe", sourceTrackId: "202", lastPositionSeconds: 50, durationSeconds: 180);

                var updated = store.UpdateDuration("First", "ArtistA", 100, "101", "cloudmusic.exe", "AlbumA");
                var rejectedWrongApp = store.UpdateDuration("First", "ArtistA", 250, "101", "Spotify.exe", "AlbumA");
                var items = store.GetItems();
                var ok = updated && !rejectedWrongApp
                    && items.Count == 2
                    && items[0].Title == "Second"
                    && items[1].Title == "First"
                    && items[1].DurationSeconds == 100
                    && items[1].LastPositionSeconds == 100; // 原 120s 钳位至新总时长 100s

                Check("RecentMediaStore.UpdateDuration 原地更新不重复写入且钳位进度",
                    ok,
                    $"updated={updated}, rej={rejectedWrongApp}, count={items.Count}, first={items[0].Title}, dur={items[1].DurationSeconds}, pos={items[1].LastPositionSeconds}");
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        // ---- 5. yrc 无 ytlrc 时通过 lrc+tlyric MAD 锚点对齐译文（突破 ±500ms 窗口） ----
        {
            var yrc = """
                [10000,2000](10000,1000,0)Line One
                [14000,2000](14000,1000,0)Line Two
                [18000,2000](18000,1000,0)Line Three
                [22000,2000](22000,1000,0)Line Four
                [26000,2000](26000,1000,0)Line Five
                """;
            // lrc + tlyric 整体相对 yrc 晚 1200ms（超出直接匹配 ±500ms 容差）
            var lrc = """
                [00:11.20]Line One
                [00:15.20]Line Two
                [00:19.20]Line Three
                [00:23.20]Line Four
                [00:27.20]Line Five
                """;
            var tlyric = """
                [00:11.20]第一句
                [00:15.20]第二句
                [00:19.20]第三句
                [00:23.20]第四句
                [00:27.20]第五句
                """;
            var aligned = Lyrics.ParseBest(yrc, ytlrc: null, lrc, tlyric);
            var ok = aligned.Length >= 5
                && aligned[0].Time == TimeSpan.FromSeconds(10) && aligned[0].Translation == "第一句"
                && aligned[4].Time == TimeSpan.FromSeconds(26) && aligned[4].Translation == "第五句";
            Check("ParseBest 在 yrc 缺 ytlrc 时通过 lrc+tlyric MAD 锚点对齐偏移 1200ms 的译文",
                ok,
                $"len={aligned.Length}, first={(aligned.Length > 0 ? $"{aligned[0].Time}/{aligned[0].Translation}" : "-")}");

            // ---- 5b. 纯音乐中文提示行自动翻译为英文单行，不误伤普通歌词 ----
            var instSamples = new[]
            {
                "纯音乐，请欣赏",
                "纯音乐, 请欣赏。",
                "纯音乐 请欣赏~",
                "纯音乐，敬请欣赏！",
                "純音樂，請欣賞",
                "此歌曲为没有填词的纯音乐，请您欣赏",
                "纯音乐，无歌词",
            };
            var allInstTranslated = true;
            foreach (var sample in instSamples)
            {
                var line = new LyricLine(TimeSpan.Zero, sample, "冗余译文");
                var pBoth = Lyrics.Present(line, LyricTranslationMode.Both);
                var pOrig = Lyrics.Present(line, LyricTranslationMode.OriginalOnly);
                var pTrans = Lyrics.Present(line, LyricTranslationMode.TranslationOnly);
                if (pBoth != (Lyrics.InstrumentalNoticeEnglish, null)
                    || pOrig != (Lyrics.InstrumentalNoticeEnglish, null)
                    || pTrans != (Lyrics.InstrumentalNoticeEnglish, null))
                {
                    allInstTranslated = false;
                    break;
                }
            }
            var normalNotTouched = Lyrics.Present(new LyricLine(TimeSpan.Zero, "这是一段关于纯音乐的回忆"), LyricTranslationMode.Both)
                == ("这是一段关于纯音乐的回忆", null)
                && Lyrics.Present(new LyricLine(TimeSpan.Zero, "请欣赏今夜的星光"), LyricTranslationMode.Both)
                == ("请欣赏今夜的星光", null);
            Check("「纯音乐，请欣赏」及其繁简/标点变体在全部模式下自动显示为英文单行，且不误伤普通歌词",
                allInstTranslated && normalNotTouched,
                $"inst={allInstTranslated}, normal={normalNotTouched}");

            // ---- 5c. 过滤 [Verse 2] / [Pre-Chorus] / [Chorus] / [Bridge] 等段落结构标记，不误伤正常括号伴唱 ----
            var sectionLrc = """
                [00:05.00][Intro]
                [00:10.00][Verse 1: Alan Walker]
                [00:12.00]The end of time
                [00:15.00]
                [00:26.00][Verse 2]
                [00:27.00][Pre-Chorus]
                [00:28.00]When we look back (oh yeah)
                [00:32.00][Chorus]
                [00:33.00](Break it down)
                [00:36.00][Outro]
                """;
            var parsedSections = Lyrics.Parse(sectionLrc);
            var sectionFilteredOk = parsedSections.Length == 4
                && parsedSections[0].Text == "The end of time"
                && parsedSections[1].Text == ""
                && parsedSections[2].Text == "When we look back (oh yeah)"
                && parsedSections[3].Text == "(Break it down)";
            // 过滤掉 [Verse 2] / [Pre-Chorus] 后，00:15 -> 00:28 的 13s 间奏自然衔接玫瑰窗
            var roseOverSection = Lyrics.ResolveDisplay(parsedSections, TimeSpan.FromSeconds(26.5));
            var roseContinuousOk = roseOverSection.Line is null
                && roseOverSection.Cue == new Shima.Contracts.LyricCue(TimeSpan.FromSeconds(15), 0, TimeSpan.FromSeconds(28));
            Check("过滤 [Verse 2]/[Pre-Chorus]/[Chorus]/[Outro] 等段落标签并保留真实括号歌词，不打断间奏",
                sectionFilteredOk && roseContinuousOk,
                $"len={parsedSections.Length}, texts={string.Join("|", Array.ConvertAll(parsedSections, l => l.Text))}, rose={roseOverSection.Cue}");
        }

        // ---- 6. LyricsService：空艺人拒绝子串误配、占位符标题零请求、10s 时长分桶防重搜 ----
        {
            var cands = new List<LyricsService.SearchCandidate>
            {
                new("1", "Love Story", ["Taylor Swift"], "Fearless", 235_000),
                new("2", "Love", ["Keyshia Cole"], "The Way It Is", 255_000),
            };
            var rejectSubstring = LyricsService.SelectBestCandidate(
                [new LyricsService.SearchCandidate("1", "Love Story", ["Taylor Swift"], "Fearless", 235_000)],
                wantedTitle: "Love",
                wantedArtist: "",
                wantedDuration: TimeSpan.FromSeconds(255));
            var acceptExact = LyricsService.SelectBestCandidate(
                cands,
                wantedTitle: "Love",
                wantedArtist: "",
                wantedDuration: TimeSpan.FromSeconds(254));
            var rejectDurMismatch = LyricsService.SelectBestCandidate(
                [new LyricsService.SearchCandidate("2", "Love", ["Keyshia Cole"], "The Way It Is", 255_000)],
                wantedTitle: "Love",
                wantedArtist: "",
                wantedDuration: TimeSpan.FromSeconds(180));

            var placeholderBlocked = LyricsService.IsPlaceholderOrUnsearchableTitle("未知曲目")
                && LyricsService.IsPlaceholderOrUnsearchableTitle("Unknown Track")
                && LyricsService.IsPlaceholderOrUnsearchableTitle("https://example.com/stream")
                && LyricsService.IsPlaceholderOrUnsearchableTitle(@"C:\Music\track.mp3")
                && !LyricsService.IsPlaceholderOrUnsearchableTitle("晴天");

            var keyJitterSame = LyricsService.KeyOf("晴天", "周杰伦", null, "叶惠美", TimeSpan.FromSeconds(268))
                == LyricsService.KeyOf("晴天", "周杰伦", null, "叶惠美", TimeSpan.FromSeconds(271));
            var keyVersionDiff = LyricsService.KeyOf("Song", "Artist", null, null, TimeSpan.FromSeconds(120))
                != LyricsService.KeyOf("Song", "Artist", null, null, TimeSpan.FromSeconds(240));

            Check("空艺人拒绝子串/超 10s 时长误配、拦截占位符/URL/路径标题、10s 时长分桶防抖动重搜",
                rejectSubstring is null && acceptExact == "2" && rejectDurMismatch is null
                && placeholderBlocked && keyJitterSame && keyVersionDiff,
                $"sub={rejectSubstring}, exact={acceptExact}, durMis={rejectDurMismatch}, ph={placeholderBlocked}, jitter={keyJitterSame}, verDiff={keyVersionDiff}");
        }

        // ---- 7. LyricsService：取消在途请求不污染负缓存 + 主机级 -460 冷却不阻塞 LRCLIB ----
        {
            var (asyncOk, asyncDetail) = RunLyricsAsyncChecks().GetAwaiter().GetResult();
            Check("切歌取消在途搜词零缓存污染，主机级 -460 冷却拦截后续网易云请求但放行 LRCLIB",
                asyncOk, asyncDetail);
        }

        // ---- 8. IslandWindow UI 修复纯判据验证 ----
        {
            var hiddenNoScroll = !IslandWindow.ShouldScrollCompactLyric(1.0, true, true, compactOpacityCurrent: 0.0, isCompactPillActive: true)
                && !IslandWindow.ShouldScrollCompactLyric(1.0, true, true, compactOpacityCurrent: 1.0, isCompactPillActive: false)
                && IslandWindow.ShouldScrollCompactLyric(1.0, true, true, compactOpacityCurrent: 1.0, isCompactPillActive: true);

            var rapidSwapOpacity = Math.Abs(IslandWindow.ComputeLyricOutStartOpacity("上一句", 0.35) - 0.35) < 1e-6
                && IslandWindow.ComputeLyricOutStartOpacity("", 0.35) == 0.0;

            var slotShrink = IslandWindow.ComputeCompactTextSlotWidth(344, leftInset: 48, rightInset: 48) == 248
                && IslandWindow.ComputeCompactTextSlotWidth(460, leftInset: 48, rightInset: 48) == 340;

            var seekArtistBackfill = IslandWindow.IsSameTrackIdentity("media", "media:current", "晴天", "", "media", "media:current", "晴天", "周杰伦")
                && !IslandWindow.IsSameTrackIdentity("media", "media:current", "晴天", "周杰伦", "media", "media:current", "七里香", "周杰伦")
                && !IslandWindow.IsSameTrackIdentity("media", "media:current", "晴天", "周杰伦", "media", "media:current", "晴天", "翻唱者");

            var collapsedNoPoll = !IslandWindow.ShouldPollProgressTimer(expanded: false, expandedOpacityCurrent: 0.0, isMusicSeeking: false, isWeatherLoadingPeek: false)
                && IslandWindow.ShouldPollProgressTimer(expanded: true, expandedOpacityCurrent: 0.0, isMusicSeeking: false, isWeatherLoadingPeek: false);

            var bannerMatch = IslandWindow.MatchesMediaBannerTrack("晴天", "", "晴天", "周杰伦")
                && IslandWindow.MatchesMediaBannerTrack("晴天", "周杰伦", "晴天", "周杰伦")
                && !IslandWindow.MatchesMediaBannerTrack("晴天", "周杰伦", "晴天", "其他艺人")
                && !IslandWindow.MatchesMediaBannerTrack("晴天", "周杰伦", "夜曲", "周杰伦");

            var itemA = new RecentMediaItem { Title = "SongA", Artist = "ArtA", SourceAppId = "cloudmusic.exe", SourceTrackId = "1" };
            var itemB = new RecentMediaItem { Title = "SongB", Artist = "ArtB", SourceAppId = "cloudmusic.exe", SourceTrackId = "2" };
            var keyA = IslandWindow.BuildRecentSelectionKey(itemA);
            var reorderedIdx = IslandWindow.ResolveRecentSelectionIndex([itemB, itemA], keyA, fallbackIndex: 0);

            var midColor = IslandWindow.LerpTransitionColor(
                Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0xE6, 0x1D, 0x1D, 0x1F),
                0.5);
            var smoothMidColor = midColor.R is > 100 and < 180;

            Check("IslandWindow UI 判据（隐藏停滚、连切透明度、宽横幅缩槽、拖进补艺人、收起停轮询、横幅双匹配、最近播放按身份、明暗渐变中点）",
                hiddenNoScroll && rapidSwapOpacity && slotShrink && seekArtistBackfill
                && collapsedNoPoll && bannerMatch && reorderedIdx == 1 && smoothMidColor,
                $"scroll={hiddenNoScroll}, swap={rapidSwapOpacity}, slot={slotShrink}, seek={seekArtistBackfill}, poll={collapsedNoPoll}, banner={bannerMatch}, recentIdx={reorderedIdx}, midR={midColor.R}");

            // ---- 8b. Wave 1.6b：天气加载 2s 显式截止时间 & 进度定时器按需启停（静止态停表）----
            long nextWxMs = 0;
            var wxInit = !IslandWindow.ShouldRefreshWeatherLoading(1_000, ref nextWxMs);
            var wxBurstBeforeDeadline = true;
            for (var i = 0; i < 6; i++)
                wxBurstBeforeDeadline &= !IslandWindow.ShouldRefreshWeatherLoading(1_000 + 300 * i, ref nextWxMs);
            var wxAt1999 = !IslandWindow.ShouldRefreshWeatherLoading(2_999, ref nextWxMs);
            var wxAt2000 = IslandWindow.ShouldRefreshWeatherLoading(3_000, ref nextWxMs) && nextWxMs == 5_000;
            var wxAfterJump = IslandWindow.ShouldRefreshWeatherLoading(20_000, ref nextWxMs)
                && !IslandWindow.ShouldRefreshWeatherLoading(20_001, ref nextWxMs)
                && nextWxMs == 22_000;
            Check("天气加载刷新按显式 2s 截止时间触发（非拍数计数，长跳不追赶）",
                wxInit && wxBurstBeforeDeadline && wxAt1999 && wxAt2000 && wxAfterJump,
                $"init={wxInit}, burst={wxBurstBeforeDeadline}, at1999={wxAt1999}, at2000={wxAt2000}, jump={wxAfterJump}, next={nextWxMs}");

            string? staProgressErr = null;
            bool idleStopped = false, expandedStarted = false, collapsedStopped = false,
                suspendedStopped = false, resumedExpanded = false, resumedCollapsed = false;
            var progressSta = new Thread(() =>
            {
                try
                {
                    if (System.Windows.Application.Current is null)
                    {
                        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                        app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                        app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
                    }

                    var win = new IslandWindow { ShowActivated = false, Opacity = 0.0 };
                    try
                    {
                        win.SetFullscreenBehavior(FullscreenBehavior.AlwaysShow);
                        win.SetLightSurfaceForTest(false);
                        win.Show();
                        var frame = new System.Windows.Threading.DispatcherFrame();
                        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Background,
                            new Action(() => frame.Continue = false));
                        System.Windows.Threading.Dispatcher.PushFrame(frame);

                        win.SetActivityForTest(new IslandActivity
                        {
                            Id = "media:progress-timer-test",
                            ProviderId = "media",
                            Priority = ActivityPriority.Normal,
                            Glyph = "\uE8D6",
                            Title = "Track",
                            Subtitle = "Artist",
                            Progress = 0.25,
                            WantsMainSlot = true,
                        });
                        for (var i = 0; i < 120 && win.IsRenderHooked; i++)
                            win.StepRenderFrameForTest(0.016);

                        idleStopped = !win.IsProgressTimerRunningForTest;

                        win.ToggleExpanded();
                        expandedStarted = win.IsProgressTimerRunningForTest;

                        // 挂起必停表，展开态恢复后重新启动
                        win.SetVisualPauseForTest(VisualPauseReason.Locked, true);
                        suspendedStopped = !win.IsProgressTimerRunningForTest;
                        win.SetVisualPauseForTest(VisualPauseReason.Locked, false);
                        resumedExpanded = win.IsProgressTimerRunningForTest;

                        // 收起并跑完过渡帧后自动停表
                        win.ToggleExpanded();
                        for (var i = 0; i < 180; i++)
                            win.StepRenderFrameForTest(0.016);
                        collapsedStopped = !win.IsProgressTimerRunningForTest;

                        // 收起态挂起再恢复保持停表
                        win.SetVisualPauseForTest(VisualPauseReason.Locked, true);
                        win.SetVisualPauseForTest(VisualPauseReason.Locked, false);
                        resumedCollapsed = !win.IsProgressTimerRunningForTest;
                    }
                    finally
                    {
                        win.Close();
                    }
                }
                catch (Exception ex)
                {
                    staProgressErr = ex.ToString();
                }
            });
            progressSta.SetApartmentState(ApartmentState.STA);
            progressSta.Start();
            if (!progressSta.Join(15_000)) staProgressErr = "STA 线程超时";
            Check("进度定时器静止态停表，展开/恢复按需启停，收起稳定后自动停表",
                staProgressErr is null && idleStopped && expandedStarted && suspendedStopped
                && resumedExpanded && collapsedStopped && resumedCollapsed,
                staProgressErr ?? $"idle={idleStopped}, exp={expandedStarted}, susp={suspendedStopped}, resExp={resumedExpanded}, col={collapsedStopped}, resCol={resumedCollapsed}");
        }

        // ---- 9. 启动时不自动弹出 AirPods 耳机电量卡（静默同步状态），运行期新连接/开盖仍正常弹出 ----
        {
            using var apSvc = new AirPodsService();
            var startupPopups = 0;
            var startupStatuses = 0;
            apSvc.LidOpenedOrConnected += _ => startupPopups++;
            apSvc.StatusChanged += _ => startupStatuses++;

            var nowUtc = DateTime.UtcNow;
            apSvc.SetStartupUtcForTest(nowUtc);

            // 启动静默窗口内：系统蓝牙连接与 BLE 广播仅静默更新电量状态，不触发 LidOpenedOrConnected 弹窗
            const string btId = "Bluetooth#Bluetooth001122334455-aabbccddeeff";
            apSvc.SimulateSystemBluetoothEventForTest(btId, "Miruku AirPods", isPaired: true, isConnected: true, isEnumerationComplete: true, resolvedModelName: "AirPods (3rd Gen)", pnpResolved: true);
            var pBle = Convert.FromHexString("071901132055887805000000000000000000000000000000000000");
            apSvc.ProcessAdvertisementAtForTest(0x0200000000E1UL, AppleBleParser.AppleCompanyId, pBle, -55, nowUtc.AddSeconds(2), overrideHasPaired: true);
            var silentOk = startupPopups == 0 && startupStatuses >= 1 && apSvc.IsConnected && apSvc.CurrentStatus?.LeftPct == 85;

            // 过完启动静默窗口后（> 8s）断开再重连：正常触发运行时弹窗
            apSvc.SetStartupUtcForTest(nowUtc.AddSeconds(-20));
            apSvc.SimulateSystemBluetoothEventForTest(btId, "Miruku AirPods", isPaired: true, isConnected: false, isEnumerationComplete: true);
            apSvc.SimulateSystemBluetoothEventForTest(btId, "Miruku AirPods", isPaired: true, isConnected: true, isEnumerationComplete: true, resolvedModelName: "AirPods (3rd Gen)", pnpResolved: true);
            var runtimePopupOk = startupPopups == 1;

            // IslandWindow.HandleAirPodsStatusUpdate：isInitialConnection=false 即使首次连接也不弹卡片，isInitialConnection=true 正常弹卡
            var uiSilentOk = false;
            var uiPopupOk = false;
            var sta = new Thread(() =>
            {
                if (System.Windows.Application.Current is null)
                {
                    var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                else
                {
                    System.Windows.Application.Current.Resources["IconFont"] ??= new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    System.Windows.Application.Current.Resources["UiFont"] ??= new FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                var win = new IslandWindow();
                try
                {
                    var sample = new AirPodsStatus("Miruku AirPods", 90, 95, 80, false, false, false, IsLidOpen: false, IsConnected: true, ModelName: "AirPods (3rd Gen)", IsOsBluetoothConnected: true);
                    win.HandleAirPodsStatusUpdate(sample, isInitialConnection: false);
                    uiSilentOk = !win.IsAirPodsCardActive;
                    win.HandleAirPodsStatusUpdate(sample, isInitialConnection: true);
                    uiPopupOk = win.IsAirPodsCardActive;
                }
                finally
                {
                    win.Close();
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join(15_000);

            Check("启动静默窗口内不自动弹 AirPods 电量卡（仍静默同步电量），运行期重连/开盖正常弹出",
                silentOk && runtimePopupOk && uiSilentOk && uiPopupOk,
                $"silent={silentOk}(pop={startupPopups},st={startupStatuses},left={apSvc.CurrentStatus?.LeftPct}), runtime={runtimePopupOk}(pop={startupPopups}), uiSilent={uiSilentOk}, uiPopup={uiPopupOk}");
        }

        // ---- 12. TL-01：视觉挂起 >30s（机器未休眠）不误回拨时间轴；真实 OS 休眠仍扣除休眠时长 ----
        {
            var awakeGapZero = MediaSessionProvider.ComputeOsSleepGapMs(45_000, 45_000) == 0;
            var sleepGapDeducted = MediaSessionProvider.ComputeOsSleepGapMs(120_000, 200) == 119_800;

            var tmp = Path.Combine(Path.GetTempPath(), $"shima-tl01-{Guid.NewGuid():N}");
            long tick = 100_000;
            long unbiased = 100_000;
            var provider = new MediaSessionProvider(
                new RecentMediaStore(tmp),
                netEaseSignalProbe: null,
                clockMs: () => tick,
                unbiasedClockMs: () => unbiased);
            try
            {
                var t0 = DateTime.UtcNow;
                var dur = TimeSpan.FromSeconds(240);
                provider.SetSyntheticTrackForTest("Spotify.exe", "AwakeTrack", "Artist", trackDuration: dur, isPlayingNow: true);
                provider.PublishSyntheticStateForTest(
                    Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                    timelineRaw: TimeSpan.FromSeconds(10),
                    timelineDuration: dur,
                    timelineUpdatedUtc: t0);

                // 全屏隐藏/视觉挂起 45 秒（机器保持唤醒：tick 与 unbiased 同幅前进）
                provider.SetVisualsSuspended(true);
                tick += 45_000;
                unbiased += 45_000;
                provider.SetVisualsSuspended(false);
                provider.PublishSyntheticStateForTest(
                    Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                    timelineRaw: TimeSpan.FromSeconds(10),
                    timelineDuration: dur,
                    timelineUpdatedUtc: t0);
                var posAfterAwakeSuspend = provider.GetTimelineSnapshot().Position;

                // 真实 OS 休眠 119.8 秒（tick 走 120s，unbiased 仅走 200ms）
                tick += 120_000;
                unbiased += 200;
                provider.PublishSyntheticStateForTest(
                    Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                    timelineRaw: TimeSpan.FromSeconds(10),
                    timelineDuration: dur,
                    timelineUpdatedUtc: t0);
                var posAfterRealSleep = provider.GetTimelineSnapshot().Position;

                var ok = awakeGapZero && sleepGapDeducted
                    && Math.Abs((posAfterAwakeSuspend - TimeSpan.FromSeconds(55)).TotalMilliseconds) <= 50
                    && Math.Abs((posAfterRealSleep - TimeSpan.FromSeconds(55.2)).TotalMilliseconds) <= 100;
                Check("TL-01 视觉挂起 >30s 唤醒播放不回拨，真实 OS 休眠按无偏时钟准确扣除",
                    ok,
                    $"awakePos={posAfterAwakeSuspend}, sleepPos={posAfterRealSleep}");
            }
            finally
            {
                provider.Stop();
                try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            }
        }

        // ---- 13. TL-02：起播 raw=0 复位、seek 后旁路、显式回拖、单次事件直通与对称抖动零正向棘轮 ----
        {
            var t0 = new DateTime(2026, 12, 18, 2, 0, 0, DateTimeKind.Utc);
            var dur = TimeSpan.FromSeconds(240);

            // (a) 起播缓冲在 +480ms 重报 raw=0 -> 立刻回贴 00:00
            TimeSpan repA = TimeSpan.MinValue;
            DateTime repUtcA = DateTime.MinValue, tlUtcA = DateTime.MinValue;
            long tickA = 0, lastSampleA = 0;
            bool wasA = false;
            double blockedA = 0;
            var (pA1, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.Zero, dur, true, t0, t0, 10_000,
                ref repA, ref repUtcA, ref tlUtcA, ref tickA, ref wasA, ref blockedA, ref lastSampleA, null);
            var (pA2, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.Zero, dur, true, t0.AddMilliseconds(480), t0.AddMilliseconds(480), 10_480,
                ref repA, ref repUtcA, ref tlUtcA, ref tickA, ref wasA, ref blockedA, ref lastSampleA, pA1);
            var startupResetOk = pA2 == TimeSpan.Zero;

            // (b) bypassJitterDamping=true 贴齐 -450ms 关键帧 + 显式回拖 -200ms 直通 + 单次 >2500ms 更新直通
            TimeSpan repB = TimeSpan.FromSeconds(60);
            DateTime repUtcB = t0, tlUtcB = t0;
            long tickB = 20_000, lastSampleB = 20_000;
            bool wasB = true;
            double blockedB = 0;
            var (pBypass, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.FromMilliseconds(59_750), dur, true, t0.AddMilliseconds(200), t0.AddMilliseconds(200), 20_200,
                ref repB, ref repUtcB, ref tlUtcB, ref tickB, ref wasB, ref blockedB, ref lastSampleB,
                TimeSpan.FromMilliseconds(60_200), bypassJitterDamping: true);
            var bypassOk = pBypass == TimeSpan.FromMilliseconds(59_750);

            TimeSpan repC = TimeSpan.FromSeconds(60);
            DateTime repUtcC = t0, tlUtcC = t0;
            long tickC = 30_000, lastSampleC = 30_000;
            bool wasC = true;
            double blockedC = 0;
            var (pBackSeek, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.FromMilliseconds(59_800), dur, true, t0.AddMilliseconds(100), t0.AddMilliseconds(100), 30_100,
                ref repC, ref repUtcC, ref tlUtcC, ref tickC, ref wasC, ref blockedC, ref lastSampleC,
                TimeSpan.FromMilliseconds(60_100));
            var explicitBackOk = pBackSeek == TimeSpan.FromMilliseconds(59_800);

            TimeSpan repD = TimeSpan.FromSeconds(60);
            DateTime repUtcD = t0, tlUtcD = t0;
            long tickD = 40_000, lastSampleD = 40_000;
            bool wasD = true;
            double blockedD = 0;
            var (pOneShot, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.FromMilliseconds(63_200), dur, true, t0.AddMilliseconds(3000), t0.AddMilliseconds(3000), 43_000,
                ref repD, ref repUtcD, ref tlUtcD, ref tickD, ref wasD, ref blockedD, ref lastSampleD,
                TimeSpan.FromMilliseconds(63_000));
            var oneShotOk = pOneShot == TimeSpan.FromMilliseconds(63_200);

            // (c) 连续 10 轮对称 ±150ms 抖动（含中间 110ms 推演帧）不得产生正向棘轮漂移
            TimeSpan repR = TimeSpan.FromSeconds(50);
            DateTime repUtcR = t0, tlUtcR = t0;
            long tickR = 50_000, lastSampleR = 50_000;
            bool wasR = true;
            double blockedR = 0;
            TimeSpan? lastValidR = TimeSpan.FromSeconds(50);
            long simElapsedMs = 0;
            for (int cycle = 0; cycle < 10; cycle++)
            {
                // 中间 110ms 推演
                simElapsedMs += 110;
                (lastValidR, _) = MediaSessionProvider.AdvanceTimelinePosition(
                    repR, dur, true, tlUtcR, t0.AddMilliseconds(simElapsedMs), 50_000 + simElapsedMs,
                    ref repR, ref repUtcR, ref tlUtcR, ref tickR, ref wasR, ref blockedR, ref lastSampleR, lastValidR);

                // 正向 +120ms 抖动
                simElapsedMs += 390;
                var trueMs = 50_000 + simElapsedMs;
                var jitterPlus = TimeSpan.FromMilliseconds(trueMs + 120);
                (lastValidR, _) = MediaSessionProvider.AdvanceTimelinePosition(
                    jitterPlus, dur, true, t0.AddMilliseconds(simElapsedMs), t0.AddMilliseconds(simElapsedMs), 50_000 + simElapsedMs,
                    ref repR, ref repUtcR, ref tlUtcR, ref tickR, ref wasR, ref blockedR, ref lastSampleR, lastValidR);

                // 负向 -120ms 抖动（回撤幅度 < ExplicitBackwardRawSeekMs，验证 blockedNegativeMs 抵消棘轮）
                simElapsedMs += 500;
                trueMs = 50_000 + simElapsedMs;
                var jitterMinus = TimeSpan.FromMilliseconds(trueMs - 120);
                (lastValidR, _) = MediaSessionProvider.AdvanceTimelinePosition(
                    jitterMinus, dur, true, t0.AddMilliseconds(simElapsedMs), t0.AddMilliseconds(simElapsedMs), 50_000 + simElapsedMs,
                    ref repR, ref repUtcR, ref tlUtcR, ref tickR, ref wasR, ref blockedR, ref lastSampleR, lastValidR);
            }
            var expectedTrueMs = 50_000 + simElapsedMs;
            var driftMs = lastValidR!.Value.TotalMilliseconds - expectedTrueMs;
            var zeroRatchetOk = Math.Abs(driftMs) <= 60;

            Check("TL-02 起播 raw=0 复位、seek 旁路、显式回拖/单次事件直通，对称抖动零正向棘轮漂移",
                startupResetOk && bypassOk && explicitBackOk && oneShotOk && zeroRatchetOk,
                $"start={pA2}, bypass={pBypass}, back={pBackSeek}, oneShot={pOneShot}, driftMs={driftMs:F1}");
        }

        // ---- 14. TL-03 & TL-08：PlaybackRate 倍速外推/不跳变/唤醒缩放 + 无效 LastUpdatedTime 单曲循环复位 ----
        {
            var t0 = new DateTime(2026, 12, 18, 3, 0, 0, DateTimeKind.Utc);
            var dur = TimeSpan.FromSeconds(240);
            TimeSpan rep = TimeSpan.FromSeconds(30);
            DateTime repUtc = t0, tlUtc = t0;
            long tick = 10_000, lastSample = 10_000;
            bool was = true;
            double blocked = 0;

            // 1.5x 播放 2 秒 -> 33s
            var (p15x, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.FromSeconds(30), dur, true, t0, t0.AddSeconds(2), 12_000,
                ref rep, ref repUtc, ref tlUtc, ref tick, ref was, ref blocked, ref lastSample,
                TimeSpan.FromSeconds(30), playbackRate: 1.5, prevPlaybackRate: 1.5);
            // 同样本中途从 1.5x 切到 2.0x（不跳回 34s，从 33s 锚点以 2.0x 起算）
            var (pSwitch, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.FromSeconds(30), dur, true, t0, t0.AddSeconds(2), 12_000,
                ref rep, ref repUtc, ref tlUtc, ref tick, ref was, ref blocked, ref lastSample,
                p15x, playbackRate: 2.0, prevPlaybackRate: 1.5);
            var (p20x, _) = MediaSessionProvider.AdvanceTimelinePosition(
                TimeSpan.FromSeconds(30), dur, true, t0, t0.AddSeconds(3), 13_000,
                ref rep, ref repUtc, ref tlUtc, ref tick, ref was, ref blocked, ref lastSample,
                pSwitch, playbackRate: 2.0, prevPlaybackRate: 2.0);

            var rateWake = MediaSessionProvider.ComputeNextTickDelayMs(
                isPlaying: true,
                hasLyrics: true,
                lines: [new LyricLine(TimeSpan.FromSeconds(10), "A"), new LyricLine(TimeSpan.FromMilliseconds(10_150), "B")],
                queryPosition: TimeSpan.FromSeconds(10),
                titleHoldRemainingMs: null,
                activeCue: null,
                playbackRate: 2.0);

            // TL-08 + IslandActivity.PlaybackRate 透传
            var tmp = Path.Combine(Path.GetTempPath(), $"shima-tl0308-{Guid.NewGuid():N}");
            long clk = 100_000;
            var provider = new MediaSessionProvider(new RecentMediaStore(tmp), null, () => clk, () => clk);
            try
            {
                IslandActivity? lastAct = null;
                provider.ActivityChanged += a => lastAct = a;
                provider.SetSyntheticTrackForTest("Spotify.exe", "LoopSong", "Artist", trackDuration: dur, isPlayingNow: true);
                provider.PublishSyntheticStateForTest(
                    Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                    timelineRaw: TimeSpan.FromSeconds(210),
                    timelineDuration: dur,
                    timelineUpdatedUtc: DateTime.MinValue,
                    playbackRate: 1.5);
                var ratePropOk = lastAct is { PlaybackRate: 1.5 };

                // 单曲循环回到 00:00（LastUpdatedTime 无效，仅靠 freshTimelineEvent=true 触发复位）
                clk += 200;
                provider.PublishSyntheticStateForTest(
                    Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                    timelineRaw: TimeSpan.Zero,
                    timelineDuration: dur,
                    timelineUpdatedUtc: DateTime.MinValue,
                    playbackRate: 1.0,
                    freshTimelineEvent: true);
                var repeatPos = provider.GetTimelineSnapshot().Position;

                var ok = p15x == TimeSpan.FromSeconds(33)
                    && pSwitch == TimeSpan.FromSeconds(33)
                    && p20x == TimeSpan.FromSeconds(35)
                    && rateWake == 77
                    && ratePropOk
                    && repeatPos == TimeSpan.Zero;
                Check("TL-03 & TL-08 倍速外推/无跳变切换/唤醒缩放、PlaybackRate 透传及无效时间戳单曲循环复位",
                    ok,
                    $"p15={p15x}, pSw={pSwitch}, p20={p20x}, wake={rateWake}, rateProp={lastAct?.PlaybackRate}, repeatPos={repeatPos}");
            }
            finally
            {
                provider.Stop();
                try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            }
        }

        // ---- 15. TL-06 & SEAM-01：切歌陈旧时间轴拦截、非 NCM 时长变更失效旧词、取消旧请求不误杀新曲 ----
        {
            var (seamOk, seamDetail) = RunTrackSwitchAndSeam01Checks().GetAwaiter().GetResult();
            Check("TL-06 & SEAM-01 切歌过滤陈旧时间轴、非 NCM 时长修正失效旧词、先取消再提交绝不误杀新曲拉取",
                seamOk,
                seamDetail);
        }

        // ---- 16. TL-09 & TL-07 & TL-11b：迟到 NCM-ID 不重切、并发 Seek 令牌防覆盖、耳检连续播放与极速摘戴恢复 ----
        {
            // TL-09b 纯判据
            var lateNcmNotTrackChange = !MediaSessionProvider.IsTrackIdentityChanged(
                "晴天", "周杰伦", "周杰伦", "叶惠美", "cloudmusic.exe", "",
                "晴天", "周杰伦", "周杰伦", "叶惠美", "cloudmusic.exe", "NCM-186016");
            var lateNcmEnriched = MediaSessionProvider.IsNcmIdEnriched("", "NCM-186016");
            var diffNcmStillTrackChange = MediaSessionProvider.IsTrackIdentityChanged(
                "晴天", "周杰伦", "周杰伦", "叶惠美", "cloudmusic.exe", "NCM-100",
                "晴天", "周杰伦", "周杰伦", "叶惠美", "cloudmusic.exe", "NCM-200");
            var nonNcmGenreNoEnrich = !MediaSessionProvider.IsNcmIdEnriched("Pop", "Rock");

            // TL-11b 纯判据
            var posDurOk = MediaSessionProvider.HasPositiveTimelineDuration(TimeSpan.Zero, TimeSpan.FromSeconds(10))
                && !MediaSessionProvider.HasPositiveTimelineDuration(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10))
                && !MediaSessionProvider.HasPositiveTimelineDuration(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));

            // TL-09a + TL-07 连续播放切歌与迟到 NCM-ID 代次
            var tmp = Path.Combine(Path.GetTempPath(), $"shima-tl0709-{Guid.NewGuid():N}");
            long clk = 100_000;
            var provider = new MediaSessionProvider(new RecentMediaStore(tmp), null, () => clk, () => clk);
            bool seekGuardOk, earSwitchOk, lateNcmGenOk;
            try
            {
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "TrackA", "Artist", trackDuration: TimeSpan.FromSeconds(240), isPlayingNow: true);
                var (earGenA, earPlayingA) = provider.GetEarStateForTest();
                provider.PublishSyntheticStateForTest(
                    Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                    timelineRaw: TimeSpan.FromSeconds(30),
                    timelineDuration: TimeSpan.FromSeconds(240),
                    timelineUpdatedUtc: DateTime.UtcNow);
                var (earGenAfterPublish, earPlayingAfterPublish) = provider.GetEarStateForTest();

                // 连续播放切到 TrackB：只递增一次代次，且保持 playing=true；紧接着首次发布不得二次递增代次
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "TrackB", "Artist", trackDuration: TimeSpan.FromSeconds(240), isPlayingNow: true);
                var (earGenB1, earPlayingB1) = provider.GetEarStateForTest();
                provider.PublishSyntheticStateForTest(
                    Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                    timelineRaw: TimeSpan.Zero,
                    timelineDuration: TimeSpan.FromSeconds(240),
                    timelineUpdatedUtc: DateTime.UtcNow);
                var (earGenB2, _) = provider.GetEarStateForTest();
                earSwitchOk = earPlayingA && earPlayingAfterPublish && earGenA == earGenAfterPublish
                    && earPlayingB1 && earGenB1 == earGenA + 1 && earGenB2 == earGenB1;

                // 同歌补全 NCM-ID：不递增耳检代次，但递增歌词配置代次
                var lyricGenBefore = provider.GetTrackLyricStateForTest().LyricConfigGeneration;
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "TrackB", "Artist", genre: "NCM-186016", trackDuration: TimeSpan.FromSeconds(240), isPlayingNow: true);
                var (earGenAfterNcm, _) = provider.GetEarStateForTest();
                var lyricGenAfter = provider.GetTrackLyricStateForTest().LyricConfigGeneration;
                lateNcmGenOk = earGenAfterNcm == earGenB2 && lyricGenAfter > lyricGenBefore;

                // TL-09a：Token1 晚于 Token2 返回不得覆盖 Token2 的 150s 基线
                var (g1, tok1) = provider.BeginSeekTokenForTest(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(240));
                var (g2, tok2) = provider.BeginSeekTokenForTest(TimeSpan.FromSeconds(150), TimeSpan.FromSeconds(240));
                var commit2 = provider.TryCommitSeekBaselineForTest(g2, tok2, TimeSpan.FromSeconds(150), TimeSpan.FromSeconds(240));
                var commit1Stale = provider.TryCommitSeekBaselineForTest(g1, tok1, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(240));
                seekGuardOk = commit2 && !commit1Stale && provider.GetTimelineSnapshot().Position == TimeSpan.FromSeconds(150);
            }
            finally
            {
                provider.Stop();
                try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            }

            // TL-07 极速摘戴恢复：SendEarCommandAsync 等待异步 Playing->Paused 后恢复；仍为 Playing 绝不走 Toggle；失活立即退出
            var (earCmdOk, earCmdDetail) = RunEarCommandResumeChecks().GetAwaiter().GetResult();

            Check("TL-09/TL-07/TL-11b 迟到 NCM-ID、并发 Seek 令牌防覆盖、耳检连续播放与极速摘戴恢复、正时长校验",
                lateNcmNotTrackChange && lateNcmEnriched && diffNcmStillTrackChange && nonNcmGenreNoEnrich
                && posDurOk && earSwitchOk && lateNcmGenOk && seekGuardOk && earCmdOk,
                $"ncm=({lateNcmNotTrackChange},{lateNcmEnriched},{diffNcmStillTrackChange},{nonNcmGenreNoEnrich}), dur={posDurOk}, earSw={earSwitchOk}, ncmGen={lateNcmGenOk}, seek={seekGuardOk}, earCmd={earCmdOk}({earCmdDetail})");
        }

        // ---- 12. 展开音乐卡切歌后迟到时间轴必须唤醒 UI 恢复进度条与展开高度（Progress: null <-> non-null） ----
        {
            var fake = new FakeMediaProviderForProgressWake();
            using var sched = new ActivityScheduler();
            sched.Register(fake);
            var wakes = 0;
            IslandActivity? lastMain = null;
            sched.WinnerChanged += set =>
            {
                Interlocked.Increment(ref wakes);
                lastMain = set.Main;
            };

            var trackA = new IslandActivity
            {
                Id = "media:current",
                ProviderId = "media",
                Title = "Rain travel in the MineCraft",
                Subtitle = "Little End",
                Progress = 0.23,
                TrackDuration = TimeSpan.FromSeconds(187),
                HasTransportControls = true,
                IsPlaying = true,
                IsInstrumental = true,
                WantsMainSlot = true,
            };
            fake.Push(trackA);
            var wakesAfterA = wakes;

            // 切到下一首 Journey：首帧因 SMTC 旧时间轴被过滤，先下发 Progress = null
            var trackBNoProgress = new IslandActivity
            {
                Id = "media:current",
                ProviderId = "media",
                Title = "Journey",
                Subtitle = "Little End",
                Progress = null,
                TrackDuration = null,
                HasTransportControls = true,
                IsPlaying = true,
                IsInstrumental = false,
                WantsMainSlot = true,
            };
            fake.Push(trackBNoProgress);
            var wakesAfterBNull = wakes;

            // 新曲真实时间轴落地：Progress 从 null 变为 0.02（其余字段全不变）—— 必须唤醒 UI！
            fake.Push(trackBNoProgress with { Progress = 0.02, TrackDuration = TimeSpan.FromSeconds(210) });
            var wakesAfterBReady = wakes;
            var wokeOnProgressAppear = wakesAfterBReady == wakesAfterBNull + 1 && lastMain?.Progress is > 0.0;

            // 正常播放步进（0.02 -> 0.03）：不得触发多余 WinnerChanged
            fake.Push(trackBNoProgress with { Progress = 0.03, TrackDuration = TimeSpan.FromSeconds(210) });
            var wakesAfterTick = wakes;
            var silentOnNumericTick = wakesAfterTick == wakesAfterBReady;

            // 进度条再次消失（non-null -> null）：必须唤醒 UI 折叠
            fake.Push(trackBNoProgress with { Progress = null, TrackDuration = null });
            var wakesAfterDisappear = wakes;
            var wokeOnProgressDisappear = wakesAfterDisappear == wakesAfterTick + 1 && lastMain?.Progress is null;

            // 真窗口 STA 核验：展开态切歌先 Progress=null 再恢复 Progress=0.04 时，ProgressArea 与时间行均恢复 Visible
            var uiRecovered = false;
            var uiDetail = "";
            var sta = new Thread(() =>
            {
                if (System.Windows.Application.Current is null)
                {
                    _ = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                    System.Windows.Application.Current!.Resources["IconFont"] ??= new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    System.Windows.Application.Current!.Resources["UiFont"] ??= new FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                long nowMs = 2_000_000;
                var win = new IslandWindow();
                try
                {
                    win.ClockMsOverrideForTest = () => nowMs;
                    win.TimelineSnapshotOverrideForTest = () =>
                        new MediaTimelineSnapshot(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(210), CanSeek: true, IsPlaying: true);
                    win.Width = 880;
                    win.Height = 200;

                    var uiFake = new FakeMediaProviderForProgressWake();
                    using var uiSched = new ActivityScheduler();
                    uiSched.Register(uiFake);
                    IslandActivity? pushed = null;
                    uiSched.WinnerChanged += s => pushed = s.Main;

                    uiFake.Push(trackA);
                    win.SetActivityForTest(pushed);
                    win.ToggleExpanded();
                    for (var i = 0; i < 30; i++) { nowMs += 16; win.StepRenderFrameForTest(0.016); }

                    var prevWakes = 0;
                    uiSched.WinnerChanged += _ => prevWakes++;

                    // 切到下一首：先 Progress=null
                    uiFake.Push(trackBNoProgress);
                    win.SetActivityForTest(pushed);
                    for (var i = 0; i < 6; i++) { nowMs += 16; win.StepRenderFrameForTest(0.016); }
                    var collapsedInitially = win.ProgressArea.Visibility == System.Windows.Visibility.Collapsed;

                    // 随后新曲时间轴落地：Progress=0.04（仅当 WinnerChanged 确实触发才送进 SetActivity）
                    var wakesBefore = prevWakes;
                    uiFake.Push(trackBNoProgress with { Progress = 0.04, TrackDuration = TimeSpan.FromSeconds(210) });
                    if (prevWakes > wakesBefore)
                        win.SetActivityForTest(pushed);
                    for (var i = 0; i < 10; i++) { nowMs += 16; win.StepRenderFrameForTest(0.016); }

                    var restoredArea = win.ProgressArea.Visibility == System.Windows.Visibility.Visible;
                    var restoredLabels = win.MediaTimelineLabels.Visibility == System.Windows.Visibility.Visible;
                    uiRecovered = collapsedInitially && prevWakes > wakesBefore && restoredArea && restoredLabels;
                    uiDetail = $"initCol={collapsedInitially}, woke={prevWakes > wakesBefore}, area={win.ProgressArea.Visibility}, labels={win.MediaTimelineLabels.Visibility}";
                }
                finally
                {
                    win.Close();
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();

            Check("展开音乐卡切歌后迟到时间轴（Progress null→non-null）必唤醒 UI 恢复进度条与时间行",
                wokeOnProgressAppear && silentOnNumericTick && wokeOnProgressDisappear && uiRecovered,
                $"appear={wokeOnProgressAppear}({wakesAfterBNull}->{wakesAfterBReady}), tickSilent={silentOnNumericTick}, disappear={wokeOnProgressDisappear}, ui={uiRecovered}({uiDetail})");
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private sealed class FakeMediaProviderForProgressWake : IIslandProvider
    {
        public string Id => "media";
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Push(IslandActivity? act) => ActivityChanged?.Invoke(act);
    }

    private static async Task<(bool Ok, string Detail)> RunTrackSwitchAndSeam01Checks()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"shima-seam01-{Guid.NewGuid():N}");
        long clk = 100_000;
        var provider = new MediaSessionProvider(new RecentMediaStore(tmp), null, () => clk, () => clk);
        try
        {
            var t0 = DateTime.UtcNow;
            var trackAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var trackACanceled = 0;
            var trackBStarted = 0;
            var trackBCanceled = 0;
            var trackBCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var handler = new DelegateHandler(async (req, ct) =>
            {
                var url = req.RequestUri?.ToString() ?? "";
                if (url.Contains("TrackA", StringComparison.OrdinalIgnoreCase)
                    || url.Contains("id=111", StringComparison.OrdinalIgnoreCase))
                {
                    trackAStarted.TrySetResult();
                    try { await Task.Delay(5000, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { Interlocked.Increment(ref trackACanceled); throw; }
                }
                if (url.Contains("id=222", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref trackBStarted);
                    try
                    {
                        await Task.Delay(40, ct).ConfigureAwait(false);
                        trackBCompleted.TrySetResult();
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"code":200,"lrc":{"lyric":"[00:05.00]TrackB Lyric"}}""", Encoding.UTF8, "application/json"),
                        };
                    }
                    catch (OperationCanceledException) { Interlocked.Increment(ref trackBCanceled); throw; }
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"code":200,"lrc":{"lyric":""}}""", Encoding.UTF8, "application/json"),
                };
            });
            using var lyrics = new LyricsService(handler) { EnableAmllTtml = false, EnableLrclib = false };
            provider.SetLyricsServiceForTest(lyrics);

            // 1) 播 TrackA (180s, NCM-111) 并启动在途歌词请求
            provider.SetSyntheticTrackForTest("cloudmusic.exe", "TrackA", "ArtistA", genre: "NCM-111", trackDuration: TimeSpan.FromSeconds(180), isPlayingNow: true, trackChangedUtc: t0);
            provider.PublishSyntheticStateForTest(
                Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                timelineRaw: TimeSpan.FromSeconds(165),
                timelineDuration: TimeSpan.FromSeconds(180),
                timelineUpdatedUtc: t0);
            await trackAStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            // 2) 5 秒后切到 TrackB (NCM-222)，SMTC 仍带着 TrackA 的旧时间轴 (t0) 和旧时长 (180s)；
            //    同时在取消窗口中模拟并发 Publish，验证 _lyricFetchSuspendDepth 拦截提前发起 TrackB 请求
            clk += 5_000;
            var tSwitch = t0.AddSeconds(5);
            var trackBStartsDuringCancel = -1;
            provider.SetSyntheticTrackForTest(
                "cloudmusic.exe", "TrackB", "ArtistB", genre: "NCM-222",
                trackDuration: TimeSpan.FromSeconds(180),
                isPlayingNow: true,
                timelineUpdatedUtc: t0,
                trackChangedUtc: tSwitch,
                onBeforeCancelLyrics: () =>
                {
                    provider.PublishSyntheticStateForTest(
                        Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                        timelineRaw: TimeSpan.FromSeconds(165),
                        timelineDuration: TimeSpan.FromSeconds(180),
                        timelineUpdatedUtc: t0);
                    trackBStartsDuringCancel = Volatile.Read(ref trackBStarted);
                });

            // 切歌瞬间不应继承 TrackA 的陈旧 180s 时长，也不应外推 TrackA 的 165s 位置
            var durRightAfterSwitch = provider.GetTrackLyricStateForTest().CachedDuration;
            provider.PublishSyntheticStateForTest(
                Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                timelineRaw: TimeSpan.FromSeconds(165),
                timelineDuration: TimeSpan.FromSeconds(180),
                timelineUpdatedUtc: t0);
            var posWhileStale = provider.GetTimelineSnapshot().Position;

            // TrackB 歌词拉取应顺利完成且不被 TrackA 的取消误杀
            await trackBCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await Task.Delay(50).ConfigureAwait(false);

            // 新曲真实时间轴落地（tSwitch + 100ms, 240s, pos=0）应立即被接受
            clk += 100;
            provider.PublishSyntheticStateForTest(
                Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                timelineRaw: TimeSpan.Zero,
                timelineDuration: TimeSpan.FromSeconds(240),
                timelineUpdatedUtc: tSwitch.AddMilliseconds(100));
            var snapFresh = provider.GetTimelineSnapshot();

            // 3) TL-06a：非 NCM 曲目总时长从 180s 修正为 240s -> 失效歌词缓存并递增配置代次；NCM-ID 曲目不受影响
            var ncmImmune = !MediaSessionProvider.ShouldInvalidateLyricsOnDurationChange(
                TimeSpan.FromSeconds(180), TimeSpan.FromSeconds(240), "NCM-222");
            provider.SetSyntheticTrackForTest("Spotify.exe", "NonNcmSong", "ArtistC", genre: "", trackDuration: TimeSpan.FromSeconds(180), isPlayingNow: true, trackChangedUtc: tSwitch.AddSeconds(1));
            var genBeforeDur = provider.GetTrackLyricStateForTest().LyricConfigGeneration;
            provider.ApplyTimelineUpdateForTest(TimeSpan.FromSeconds(240), tSwitch.AddSeconds(1.2));
            var stAfterDur = provider.GetTrackLyricStateForTest();

            var ok = trackACanceled == 1
                && trackBStartsDuringCancel == 0
                && trackBStarted >= 1
                && trackBCanceled == 0
                && durRightAfterSwitch is null
                && posWhileStale < TimeSpan.FromSeconds(5)
                && snapFresh.Duration == TimeSpan.FromSeconds(240)
                && snapFresh.Position == TimeSpan.Zero
                && ncmImmune
                && stAfterDur.CommittedDuration == TimeSpan.FromSeconds(240)
                && stAfterDur.CachedLines is null
                && stAfterDur.LyricConfigGeneration > genBeforeDur;
            return (ok, $"aCancel={trackACanceled}, bDuring={trackBStartsDuringCancel}, bStart={trackBStarted}, bCancel={trackBCanceled}, durSw={durRightAfterSwitch}, stalePos={posWhileStale}, fresh={snapFresh.Position}/{snapFresh.Duration}, durGen={genBeforeDur}->{stAfterDur.LyricConfigGeneration}");
        }
        finally
        {
            provider.Stop();
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        }
    }

    private static async Task<(bool Ok, string Detail)> RunEarCommandResumeChecks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        // 1) 极速摘戴：起初仍为 Playing，3 次轮询后异步落入 Paused -> 调 TryPlayAsync 成功且不走 Toggle
        int polls1 = 0, play1 = 0, toggle1 = 0;
        var res1 = await MediaSessionProvider.SendEarCommandAsync(
            pause: false,
            getStatus: () => ++polls1 < 3
                ? Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                : Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused,
            isCurrent: () => true,
            tryPauseAsync: _ => Task.FromResult(true),
            tryPlayAsync: _ => { play1++; return Task.FromResult(true); },
            tryToggleAsync: _ => { toggle1++; return Task.FromResult(true); },
            cts.Token,
            resumeWaitMaxMs: 200,
            resumePollMs: 10).ConfigureAwait(false);

        // 2) 超时后仍为 Playing：仅发幂等 TryPlayAsync，绝不调 TryTogglePlayPauseAsync（防止把在播状态反向暂停）
        int play2 = 0, toggle2 = 0;
        var res2 = await MediaSessionProvider.SendEarCommandAsync(
            pause: false,
            getStatus: () => Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
            isCurrent: () => true,
            tryPauseAsync: _ => Task.FromResult(true),
            tryPlayAsync: _ => { play2++; return Task.FromResult(false); },
            tryToggleAsync: _ => { toggle2++; return Task.FromResult(true); },
            cts.Token,
            resumeWaitMaxMs: 30,
            resumePollMs: 10).ConfigureAwait(false);

        // 3) 轮询期间会话失活（如切歌/用户手动操作）：立即放弃且零控制指令
        int polls3 = 0, play3 = 0, toggle3 = 0;
        var res3 = await MediaSessionProvider.SendEarCommandAsync(
            pause: false,
            getStatus: () => Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
            isCurrent: () => ++polls3 < 2,
            tryPauseAsync: _ => Task.FromResult(true),
            tryPlayAsync: _ => { play3++; return Task.FromResult(true); },
            tryToggleAsync: _ => { toggle3++; return Task.FromResult(true); },
            cts.Token,
            resumeWaitMaxMs: 200,
            resumePollMs: 10).ConfigureAwait(false);

        // 4) AirPodsEarDetectionProvider：ManualResumeGrace (2s) 内即使 mediaIsPlaying 暂未翻转也允许戴回恢复
        var t = new DateTime(2026, 12, 18, 4, 0, 0, DateTimeKind.Utc);
        using var apSvc = new AirPodsService();
        using var earSm = new AirPodsEarDetectionProvider(
            apSvc, () => false, () => Task.FromResult(true), () => Task.FromResult(true), () => t);
        static AirPodsStatus EarStatus(bool left, bool right) =>
            new("AirPods Pro 2", 85, 85, null, false, false, false, false, true, "AirPods Pro 2",
                LeftInEar: left, RightInEar: right, HasEarDetection: true, IsOsBluetoothConnected: true);
        _ = earSm.ProcessStatus(EarStatus(true, true), mediaIsPlaying: true, t);
        var actPause = earSm.ProcessStatus(EarStatus(false, true), mediaIsPlaying: true, t.AddMilliseconds(500));
        var actQuickRewear = earSm.ProcessStatus(EarStatus(true, true), mediaIsPlaying: true, t.AddMilliseconds(900));

        var ok = res1 && play1 == 1 && toggle1 == 0
            && !res2 && play2 == 1 && toggle2 == 0
            && !res3 && play3 == 0 && toggle3 == 0
            && actPause == EarDetectionAction.Pause && actQuickRewear == EarDetectionAction.Resume;
        return (ok, $"c1=({res1},{play1},{toggle1}), c2=({res2},{play2},{toggle2}), c3=({res3},{play3},{toggle3}), sm=({actPause},{actQuickRewear})");
    }

    private static async Task<(bool Ok, string Detail)> RunLyricsAsyncChecks()
    {
        // (a) 占位符标题零 HTTP 请求
        var placeholderHits = 0;
        using (var phHandler = new DelegateHandler(_ =>
        {
            Interlocked.Increment(ref placeholderHits);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }))
        using (var phSvc = new LyricsService(phHandler))
        {
            var done = phSvc.TryGet("未知曲目", "", null, out var lines);
            if (!done || lines is not null || placeholderHits != 0)
                return (false, $"placeholderHits={placeholderHits}, done={done}");
        }

        // (b) 切歌取消在途请求：不写入负缓存、不增加 Misses、不触发退避
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceledCount = 0;
        var attempt = 0;
        using (var cancelHandler = new DelegateHandler(async (req, ct) =>
        {
            var n = Interlocked.Increment(ref attempt);
            if (n == 1)
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref canceledCount);
                    throw;
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":200,"lrc":{"lyric":"[00:05.00]恢复成功"}}""", Encoding.UTF8, "application/json"),
            };
        }))
        using (var svc = new LyricsService(cancelHandler) { EnableAmllTtml = false, EnableLrclib = false })
        {
            svc.TryGet("SongA", "ArtistA", "NCM-555", out _);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            svc.CancelPendingLyricFetches();
            await Task.Delay(120).ConfigureAwait(false);

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var immediateHit = svc.TryGet("SongA", "ArtistA", "NCM-555", out var cachedAfterCancel, () => ready.TrySetResult());
            if (immediateHit && cachedAfterCancel is null)
                return (false, "取消后的请求错误写入了 null 负缓存");
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var hit2 = svc.TryGet("SongA", "ArtistA", "NCM-555", out var recovered);
            if (canceledCount != 1 || !hit2 || recovered is not [{ Text: "恢复成功" }])
                return (false, $"cancel={canceledCount}, hit2={hit2}, misses={svc.Misses}");
        }

        // (c) 主机级 -460 冷却：Track1 命中 -460 后，Track2 零网易云请求且直接回退 LRCLIB 成功
        var netEaseHits = 0;
        var lrclibHits = 0;
        using (var rlHandler = new DelegateHandler((req, _) =>
        {
            var url = req.RequestUri?.ToString() ?? "";
            if (url.Contains("music.163.com", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref netEaseHits);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"code":-460,"msg":"cheating"}""", Encoding.UTF8, "application/json"),
                });
            }
            if (url.Contains("lrclib.net", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref lrclibHits);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"instrumental":false,"duration":200,"syncedLyrics":"[00:10.00]LRCLIB Fallback OK"}""", Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }))
        using (var rlSvc = new LyricsService(rlHandler) { EnableAmllTtml = false, EnableLrclib = true })
        {
            var r1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Track1（网易云精确 ID，先请求网易云触发 -460，再回退 LRCLIB 拿到词）
            rlSvc.TryGetWithSource("TrackOne", "ArtistOne", "NCM-1001", "cloudmusic.exe", false, out _, out _, () => r1.TrySetResult(), null, TimeSpan.FromSeconds(200));
            await r1.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            var hitsAfterTrack1 = netEaseHits;
            var coolingDown = rlSvc.IsNetEaseCoolingDown;

            // Track2（不同网易云歌曲）：应直接因主机级冷却跳过网易云（netEaseHits 不增加），并正常走 LRCLIB 拿到歌词
            var r2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rlSvc.TryGetWithSource("TrackTwo", "ArtistTwo", "NCM-1002", "cloudmusic.exe", false, out _, out _, () => r2.TrySetResult(), null, TimeSpan.FromSeconds(200));
            await r2.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            var hit2 = rlSvc.TryGetWithSource("TrackTwo", "ArtistTwo", "NCM-1002", "cloudmusic.exe", false, out var lines2, out var src2, null, null, TimeSpan.FromSeconds(200));
            var ok = coolingDown && hitsAfterTrack1 == 1 && netEaseHits == 1 && lrclibHits >= 2
                && hit2 && src2 == LyricSourceKind.Lrclib && lines2 is [{ Text: "LRCLIB Fallback OK" }];
            return (ok, $"cool={coolingDown}, ncm1={hitsAfterTrack1}, ncmAll={netEaseHits}, lrclib={lrclibHits}, src2={src2}");
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        public DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn)
            : this((req, _) => fn(req)) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }
}
