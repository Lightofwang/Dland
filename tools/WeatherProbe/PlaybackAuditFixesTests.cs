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

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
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
