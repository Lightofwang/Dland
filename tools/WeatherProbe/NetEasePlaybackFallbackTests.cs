using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace WeatherProbe;

/// <summary>
/// 网易云 SMTC 持续 Opened 音频证据兜底与最近播放卡片接管专项回归套件（100% 离线隔离，不触碰用户历史或真实音频会话）：
/// 覆盖：
/// 1. NetEasePlaybackEvidence 准入、分类（排除他程序/系统静音/无效值）、3.5s 静音桥接与 Reset；
/// 2. 网易云 Opened + 真实标题 + 自身音频信号连续播放超过 5 秒不消失、不伪造进度与歌词、点音乐图标不误弹旧视频历史；
/// 3. 旧 B 站视频历史展开时，实时歌曲到达立即抢回已展开卡片；空闲后仍完整保留最近播放；
/// 4. 正常暂停（SMTC Paused 与 Opened 停声）5 秒回退且轮询不冲刷 AutoDismissAfter，恢复后重新接管；
/// 5. 停止、静音、切歌、关闭、换设备（NotifyAudioOutputChanged）与 InfLink 恢复后正确退出兜底；
/// 6. 其他程序出声、非网易云 Opened 与无真实标题均不触发兜底，不误抢历史卡片。
/// </summary>
public static class NetEasePlaybackFallbackTests
{
    private sealed class StubClockProvider : IIslandProvider
    {
        public string Id => "clock";
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Emit(string time = "20:30", string date = "Wed, Dec 16") => ActivityChanged?.Invoke(new IslandActivity
        {
            Id = "clock:time",
            ProviderId = "clock",
            Priority = ActivityPriority.Low,
            Glyph = "\uE823",
            Title = time,
            Subtitle = date,
        });
    }

    public static bool Run()
    {
        Console.WriteLine("=== 网易云 Opened 音频证据兜底与音乐卡片回归自检（离线隔离）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok)
            {
                pass++;
                Console.WriteLine($"  ✓ {name}");
            }
            else
            {
                fail++;
                Console.WriteLine($"  ✗ {name} —— {detail}");
            }
        }

        TestEvidenceCoreRules(Check);
        TestExitTriggersAndInfLinkRecovery(Check);
        TestOtherAppsAndNonNetEaseRejected(Check);
        TestEndToEndCardTakeoverAndOverFiveSeconds(Check);

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static void TestEvidenceCoreRules(Action<string, bool, string> check)
    {
        var applicableOk = NetEasePlaybackEvidence.Applicable("cloudmusic.exe", true, PlaybackStatus.Opened)
            && NetEasePlaybackEvidence.Applicable(@"C:\Program Files\NetEase\CloudMusic\cloudmusic.exe", true, PlaybackStatus.Opened)
            && NetEasePlaybackEvidence.Applicable("\"{6D809377-6AF0-444B-8957-A3773F02200E}\\NetEase\\CloudMusic\\cloudmusic.exe\"", true, PlaybackStatus.Opened)
            && NetEasePlaybackEvidence.Applicable("cloudmusic", true, PlaybackStatus.Opened)
            && !NetEasePlaybackEvidence.Applicable("cloudmusic.exe", false, PlaybackStatus.Opened)
            && !NetEasePlaybackEvidence.Applicable("cloudmusic.exe", true, PlaybackStatus.Playing)
            && !NetEasePlaybackEvidence.Applicable("cloudmusic.exe", true, PlaybackStatus.Paused)
            && !NetEasePlaybackEvidence.Applicable("cloudmusic.exe", true, PlaybackStatus.Stopped)
            && !NetEasePlaybackEvidence.Applicable("cloudmusic.exe", true, PlaybackStatus.Closed)
            && !NetEasePlaybackEvidence.Applicable("cloudmusic.exe", true, PlaybackStatus.Changing)
            && !NetEasePlaybackEvidence.Applicable("cloudmusic.exe", true, null)
            && !NetEasePlaybackEvidence.Applicable("msedge.exe", true, PlaybackStatus.Opened)
            && !NetEasePlaybackEvidence.Applicable("chrome.exe", true, PlaybackStatus.Opened)
            && !NetEasePlaybackEvidence.Applicable("Spotify.exe", true, PlaybackStatus.Opened)
            && !NetEasePlaybackEvidence.Applicable("bilibili.exe", true, PlaybackStatus.Opened);

        check("NetEasePlaybackEvidence.Applicable 严格限定 cloudmusic + 真实标题 + Opened",
            applicableOk,
            "准入条件存在误判");

        var classifyOk = NetEasePlaybackEvidence.Classify(active: true, ownProcess: true, muted: false, gain: 0.8f, peak: 0.12f) == NetEasePlaybackEvidence.Signal.Audible
            && NetEasePlaybackEvidence.Classify(active: true, ownProcess: true, muted: false, gain: 0.8f, peak: 0f) == NetEasePlaybackEvidence.Signal.Quiet
            && NetEasePlaybackEvidence.Classify(active: true, ownProcess: true, muted: true, gain: 0.8f, peak: 0.5f) == NetEasePlaybackEvidence.Signal.Muted
            && NetEasePlaybackEvidence.Classify(active: true, ownProcess: true, muted: false, gain: 0f, peak: 0.5f) == NetEasePlaybackEvidence.Signal.Muted
            && NetEasePlaybackEvidence.Classify(active: true, ownProcess: false, muted: false, gain: 1f, peak: 0.9f) == NetEasePlaybackEvidence.Signal.Idle
            && NetEasePlaybackEvidence.Classify(active: false, ownProcess: true, muted: false, gain: 1f, peak: 0.9f) == NetEasePlaybackEvidence.Signal.Idle
            && NetEasePlaybackEvidence.Classify(active: true, ownProcess: true, muted: false, gain: float.NaN, peak: 0.2f) == NetEasePlaybackEvidence.Signal.Unknown
            && NetEasePlaybackEvidence.Classify(active: true, ownProcess: true, muted: false, gain: 1.5f, peak: 0.2f) == NetEasePlaybackEvidence.Signal.Unknown
            && NetEasePlaybackEvidence.Classify(active: true, ownProcess: true, muted: false, gain: 0.5f, peak: -0.1f) == NetEasePlaybackEvidence.Signal.Unknown;

        check("NetEasePlaybackEvidence.Classify 仅采信自身活跃未静音会话，严格忽略其他程序与异常电平",
            classifyOk,
            "信号分类结果不符合预期");

        var ev = new NetEasePlaybackEvidence();
        var dueInitial = ev.Due(0);
        var c0 = ev.Observe(NetEasePlaybackEvidence.Signal.Audible, 1000);
        var notDueSoon = !ev.Due(1500);
        var dueActive = ev.Due(1860);
        var cQuietBridge = ev.Observe(NetEasePlaybackEvidence.Signal.Quiet, 4499);
        var cQuietExpire = ev.Observe(NetEasePlaybackEvidence.Signal.Quiet, 4500);
        var cReconfirm = ev.Observe(NetEasePlaybackEvidence.Signal.Audible, 5000);
        var cMutedImmediate = ev.Observe(NetEasePlaybackEvidence.Signal.Muted, 5200);
        var cReconfirm2 = ev.Observe(NetEasePlaybackEvidence.Signal.Audible, 6000);
        var cIdleImmediate = ev.Observe(NetEasePlaybackEvidence.Signal.Idle, 6200);
        var cReconfirm3 = ev.Observe(NetEasePlaybackEvidence.Signal.Audible, 7000);
        ev.Reset();
        var afterReset = !ev.Confirmed && ev.Due(7050) && !ev.Observe(NetEasePlaybackEvidence.Signal.Quiet, 7050);

        check("NetEasePlaybackEvidence.Observe 短暂静音桥接 <3.5s，超时/Idle/Muted/Reset 立即退出",
            dueInitial && c0 && notDueSoon && dueActive && cQuietBridge && !cQuietExpire
                && cReconfirm && !cMutedImmediate && cReconfirm2 && !cIdleImmediate && cReconfirm3 && afterReset,
            $"init={dueInitial}, c0={c0}, bridge={cQuietBridge}, expire={cQuietExpire}, mute={cMutedImmediate}, idle={cIdleImmediate}, reset={afterReset}");

        NetEasePlaybackEvidence.Signal staSignal = NetEasePlaybackEvidence.Signal.Audible;
        var staProbe = new Thread(() => staSignal = NetEasePlaybackEvidence.Measure());
        staProbe.SetApartmentState(ApartmentState.STA);
        staProbe.Start();
        staProbe.Join();

        NetEasePlaybackEvidence.Signal mtaSignal = (NetEasePlaybackEvidence.Signal)(-1);
        Exception? mtaError = null;
        var mtaProbe = new Thread(() =>
        {
            try { mtaSignal = NetEasePlaybackEvidence.Measure(); }
            catch (Exception ex) { mtaError = ex; }
        });
        mtaProbe.SetApartmentState(ApartmentState.MTA);
        mtaProbe.Start();
        mtaProbe.Join();

        check("NetEasePlaybackEvidence.Measure 遵守 MTA 护栏（STA 返回 Unknown，MTA 只读 COM 枚举无异常）",
            staSignal == NetEasePlaybackEvidence.Signal.Unknown && mtaError is null && Enum.IsDefined(mtaSignal),
            $"sta={staSignal}, mta={mtaSignal}, err={mtaError?.Message}");
    }

    private static void TestExitTriggersAndInfLinkRecovery(Action<string, bool, string> check)
    {
        var tmpDir = CreateTempDir("Exits");
        try
        {
            var store = new RecentMediaStore(tmpDir);
            var signal = NetEasePlaybackEvidence.Signal.Audible;
            long now = 10_000;
            var emitted = new List<IslandActivity?>();
            var freshCount = 0;

            var provider = new MediaSessionProvider(store, () => signal, () => now);
            provider.SetLyricsEnabled(true); // 即使开了歌词，兜底期间也绝不能伪造歌词
            provider.ActivityChanged += a => emitted.Add(a);
            provider.FreshPlaybackStarted += () => freshCount++;

            try
            {
                // 1) 进入兜底：即使 SMTC 给了一个静止不动的时间轴，也不伪造进度和歌词
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "晴天", "周杰伦", "叶惠美", trackDuration: TimeSpan.FromSeconds(240));
                provider.PublishSyntheticStateForTest(
                    PlaybackStatus.Opened,
                    timelineRaw: TimeSpan.Zero,
                    timelineDuration: TimeSpan.FromSeconds(240),
                    timelineUpdatedUtc: DateTime.UtcNow.AddMinutes(-2));

                var first = emitted.LastOrDefault();
                var snapFallback = provider.GetTimelineSnapshot();
                var enteredOk = provider.IsNetEaseAudioFallbackConfirmed
                    && first is { IsPlaying: true, AutoDismissAfter: null, Progress: null, Lyric: null, LyricSub: null, Title: "晴天" }
                    && snapFallback is { Duration: { Ticks: 0 }, CanSeek: false, IsPlaying: true }
                    && provider.LastScheduledTickDelayMsForTest == NetEasePlaybackEvidence.ActiveCheckMs
                    && freshCount == 1;

                check("网易云 Opened 有声进入兜底：IsPlaying=true、无 5s 撤下、不伪造进度与歌词",
                    enteredOk,
                    $"confirmed={provider.IsNetEaseAudioFallbackConfirmed}, act={first?.Title}/{first?.IsPlaying}/ttl={first?.AutoDismissAfter}/prog={first?.Progress}/lyr={first?.Lyric}, snap={snapFallback}");

                // 2) 静音：立刻退出兜底并清掉播放卡（不等 3.5s 静音桥接）
                now += 1000;
                signal = NetEasePlaybackEvidence.Signal.Muted;
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var mutedExited = !provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault() is null
                    && provider.LastScheduledTickDelayMsForTest == NetEasePlaybackEvidence.IdleCheckMs;

                // 静音后持续轮询不重复刷屏 ActivityChanged
                var emitCountAfterMute = emitted.Count;
                now += 2600;
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var mutedNoSpam = emitted.Count == emitCountAfterMute;

                check("静音（Muted）立即退出兜底并清卡，后续空闲轮询不刷屏",
                    mutedExited && mutedNoSpam,
                    $"mutedExited={mutedExited}, noSpam={mutedNoSpam}");

                // 取消静音恢复
                now += 2600;
                signal = NetEasePlaybackEvidence.Signal.Audible;
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var unmutedRecovered = provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault() is { IsPlaying: true, AutoDismissAfter: null };

                // 3) 切歌到无声曲目：不得继承上一首的 3.5s 静音宽限，必须立刻退出兜底
                now += 300;
                signal = NetEasePlaybackEvidence.Signal.Quiet;
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "稻香", "周杰伦", "魔杰座");
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var trackSwitchSilentExited = !provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault() is { Title: "稻香", IsPlaying: false, AutoDismissAfter: { TotalSeconds: 5 } };

                // 切歌到有声曲目：立刻重新确认
                now += 300;
                signal = NetEasePlaybackEvidence.Signal.Audible;
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "七里香", "周杰伦", "七里香");
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var trackSwitchAudibleOk = provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault() is { Title: "七里香", IsPlaying: true, AutoDismissAfter: null, Progress: null };

                check("切歌重置音频证据：新歌无声不继承旧歌宽限立即退出，新歌有声立即恢复",
                    unmutedRecovered && trackSwitchSilentExited && trackSwitchAudibleOk,
                    $"unmute={unmutedRecovered}, switchSilent={trackSwitchSilentExited}, switchAudible={trackSwitchAudibleOk}");

                // 4) 换设备：NotifyAudioOutputChanged 清空旧设备证据；新设备无声立刻退出，新设备有声无缝保持
                now += 300;
                signal = NetEasePlaybackEvidence.Signal.Quiet;
                provider.NotifyAudioOutputChanged();
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var deviceSwitchSilentExited = !provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault() is { IsPlaying: false, AutoDismissAfter: { TotalSeconds: 5 } };

                now += 300;
                signal = NetEasePlaybackEvidence.Signal.Audible;
                provider.NotifyAudioOutputChanged();
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var deviceSwitchAudibleOk = provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault() is { IsPlaying: true, AutoDismissAfter: null };

                check("换设备（NotifyAudioOutputChanged）立即失效旧设备宽限，新设备无声退出、有声保持",
                    deviceSwitchSilentExited && deviceSwitchAudibleOk,
                    $"devSilent={deviceSwitchSilentExited}, devAudible={deviceSwitchAudibleOk}");

                // 5) 正常暂停（SMTC Paused）、停止（Stopped）、关闭（Closed）均正确退出兜底
                provider.PublishSyntheticStateForTest(PlaybackStatus.Paused);
                var pausedExited = !provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault() is { IsPlaying: false, AutoDismissAfter: { TotalSeconds: 5 } }
                    && provider.LastScheduledTickDelayMsForTest == -1;

                now += 3000;
                signal = NetEasePlaybackEvidence.Signal.Audible;
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var reenteredForStop = provider.IsNetEaseAudioFallbackConfirmed;

                provider.PublishSyntheticStateForTest(PlaybackStatus.Stopped);
                var stoppedExited = !provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault() is null
                    && provider.LastScheduledTickDelayMsForTest == -1;

                now += 3000;
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var reenteredForClose = provider.IsNetEaseAudioFallbackConfirmed;

                provider.PublishSyntheticStateForTest(PlaybackStatus.Closed);
                var closedExited = !provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault() is null
                    && provider.LastScheduledTickDelayMsForTest == -1;

                check("正常暂停（Paused）、停止（Stopped）与关闭（Closed）正确退出兜底并停表",
                    pausedExited && reenteredForStop && stoppedExited && reenteredForClose && closedExited,
                    $"paused={pausedExited}, stopped={stoppedExited}, closed={closedExited}");

                // 6) InfLink 恢复（SMTC 回到 Playing 且提供真实时间轴）：立刻退出兜底，恢复真实进度与可拖动快照
                now += 3000;
                signal = NetEasePlaybackEvidence.Signal.Audible;
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                var inFallbackBeforeInfLink = provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.LastOrDefault()?.Progress is null;

                now += 1000;
                provider.PublishSyntheticStateForTest(
                    PlaybackStatus.Playing,
                    timelineRaw: TimeSpan.FromSeconds(60),
                    timelineDuration: TimeSpan.FromSeconds(240),
                    timelineUpdatedUtc: DateTime.UtcNow,
                    canSeekControl: true);

                var infLinkAct = emitted.LastOrDefault();
                var infLinkSnap = provider.GetTimelineSnapshot();
                var infLinkRecovered = inFallbackBeforeInfLink
                    && !provider.IsNetEaseAudioFallbackConfirmed
                    && infLinkAct is { IsPlaying: true, AutoDismissAfter: null, Progress: >= 0.24 and <= 0.26 }
                    && infLinkSnap.Duration == TimeSpan.FromSeconds(240)
                    && infLinkSnap.CanSeek
                    && infLinkSnap.IsPlaying;

                check("InfLink 恢复（Playing + 真实时间轴）后正确退出兜底并恢复真实进度",
                    infLinkRecovered,
                    $"before={inFallbackBeforeInfLink}, fallbackAfter={provider.IsNetEaseAudioFallbackConfirmed}, prog={infLinkAct?.Progress}, snap={infLinkSnap}");
            }
            finally
            {
                provider.Stop();
            }
        }
        finally
        {
            CleanupTempDir(tmpDir);
        }
    }

    private static void TestOtherAppsAndNonNetEaseRejected(Action<string, bool, string> check)
    {
        var tmpDir = CreateTempDir("OtherApps");
        try
        {
            var store = new RecentMediaStore(tmpDir);
            long now = 20_000;
            // 模拟其他程序（如浏览器 B 站视频）在大声播放：Classify(ownProcess: false) 产出 Signal.Idle
            var otherAppSignal = NetEasePlaybackEvidence.Classify(
                active: true, ownProcess: false, muted: false, gain: 1.0f, peak: 0.92f);
            var emitted = new List<IslandActivity?>();

            var provider = new MediaSessionProvider(store, () => otherAppSignal, () => now);
            provider.ActivityChanged += a => emitted.Add(a);
            try
            {
                provider.SetSyntheticTrackForTest("cloudmusic.exe", "晴天", "周杰伦");
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                now += 2600;
                provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);

                var ignoredOtherAppSound = otherAppSignal == NetEasePlaybackEvidence.Signal.Idle
                    && !provider.IsNetEaseAudioFallbackConfirmed
                    && emitted.Count == 0;

                // 非网易云应用即使探针返回 Audible 也绝不启用兜底
                var audibleProbe = NetEasePlaybackEvidence.Signal.Audible;
                var nonNetEaseEmitted = new List<IslandActivity?>();
                var nonNetEaseProvider = new MediaSessionProvider(store, () => audibleProbe, () => now);
                nonNetEaseProvider.ActivityChanged += a => nonNetEaseEmitted.Add(a);
                try
                {
                    nonNetEaseProvider.SetSyntheticTrackForTest("msedge.exe", "B 站视频", "UP 主");
                    nonNetEaseProvider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                    var edgeRejected = !nonNetEaseProvider.IsNetEaseAudioFallbackConfirmed
                        && nonNetEaseEmitted.LastOrDefault()?.IsPlaying == false;

                    // 网易云无真实标题也不启用兜底
                    nonNetEaseProvider.SetSyntheticTrackForTest("cloudmusic.exe", "", "", hasRealTitle: false);
                    nonNetEaseProvider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                    var untitledRejected = !nonNetEaseProvider.IsNetEaseAudioFallbackConfirmed
                        && nonNetEaseEmitted.LastOrDefault()?.IsPlaying == false;

                    check("其他程序出声、浏览器 Opened 与无真实标题均不触发网易云播放兜底",
                        ignoredOtherAppSound && edgeRejected && untitledRejected,
                        $"otherApp={ignoredOtherAppSound}(emitted={emitted.Count}), edge={edgeRejected}, untitled={untitledRejected}");
                }
                finally
                {
                    nonNetEaseProvider.Stop();
                }
            }
            finally
            {
                provider.Stop();
            }
        }
        finally
        {
            CleanupTempDir(tmpDir);
        }
    }

    private static void TestEndToEndCardTakeoverAndOverFiveSeconds(Action<string, bool, string> check)
    {
        var results = new List<(string Name, bool Ok, string Detail)>();

        var sta = new Thread(() =>
        {
            var tmpDir = CreateTempDir("E2E");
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

                Loc.SetLanguage(UiLanguage.Zh, notify: false);

                // 隔离临时历史库：预先写入一条已关掉的 B 站视频（绝不触碰真实用户的 recent-media.json）
                var store = new RecentMediaStore(tmpDir);
                store.RecordTrack(
                    "已关掉的 B 站视频",
                    "测试 UP 主",
                    "",
                    "msedge.exe",
                    DateTimeOffset.UtcNow.AddMinutes(-20));

                var signal = NetEasePlaybackEvidence.Signal.Idle;
                long fakeNow = 100_000;
                var provider = new MediaSessionProvider(store, () => signal, () => fakeNow);
                provider.SetLyricsEnabled(true);

                using var scheduler = new ActivityScheduler();
                var clock = new StubClockProvider();
                scheduler.Register(clock);
                scheduler.Register(provider);

                var win = new IslandWindow();
                try
                {
                    win.BindScheduler(scheduler);
                    win.BindMedia(provider);
                    win.BindRecentMedia(provider);
                    provider.FreshPlaybackStarted += () =>
                        win.Dispatcher.InvokeAsync(() => win.SwitchToMusicOnFreshPlayback());

                    var views = new List<IslandView>
                    {
                        new("\uE8D6", "正在播放", "media", () => null),
                        new("\uE823", "时钟", "clock", () => null),
                    };
                    win.BindViews(views);

                    clock.Emit();
                    FlushUi(DispatcherPriority.Background);

                    // ---- 阶段 A：空闲 + 其他程序出声（网易云无声 Opened）→ 不抢占，点音乐图标正常打开旧视频历史 ----
                    provider.SetSyntheticTrackForTest("cloudmusic.exe", "晴天", "周杰伦");
                    provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                    FlushUi(DispatcherPriority.Background);

                    var clickedIdle = win.ClickToolbarViewForTest("media");
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 80);

                    var idleShowsOldVideo = clickedIdle
                        && scheduler.CurrentOf("media") is null
                        && win.IsRecentMediaActive
                        && win.CurrentVisualState == IslandVisualState.Expanded
                        && win.RecentPlayerTitle.Text == "已关掉的 B 站视频";

                    results.Add((
                        "空闲且仅他程序出声时：网易云无声 Opened 不误触发，点音乐图标显示最近播放（旧 B 站视频）",
                        idleShowsOldVideo,
                        $"clicked={clickedIdle}, live={scheduler.CurrentOf("media") is not null}, recent={win.IsRecentMediaActive}, title='{win.RecentPlayerTitle.Text}'"));

                    // ---- 阶段 B：实时歌曲开播（网易云 Opened + 有声）→ 立即抢回已展开的历史卡片，不伪造进度与歌词 ----
                    fakeNow += 2600;
                    signal = NetEasePlaybackEvidence.Signal.Audible;
                    provider.PublishSyntheticStateForTest(
                        PlaybackStatus.Opened,
                        timelineRaw: TimeSpan.Zero,
                        timelineDuration: TimeSpan.FromSeconds(269),
                        timelineUpdatedUtc: DateTime.UtcNow.AddMinutes(-1));
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 140);
                    FlushUi(DispatcherPriority.Background);

                    var liveTookOverCard = provider.IsNetEaseAudioFallbackConfirmed
                        && !win.IsRecentMediaActive
                        && win.RecentMediaContent.Visibility == Visibility.Collapsed
                        && win.CurrentVisualState == IslandVisualState.Expanded
                        && win.ExpandedTitle.Text == "晴天"
                        && win.ProgressArea.Visibility == Visibility.Collapsed
                        && scheduler.CurrentOf("media") is { IsPlaying: true, AutoDismissAfter: null, Progress: null, Lyric: null };

                    results.Add((
                        "实时歌曲（网易云 Opened 有声）立即抢回已展开的旧视频历史卡片，保持展开且不伪造进度与歌词",
                        liveTookOverCard,
                        $"confirmed={provider.IsNetEaseAudioFallbackConfirmed}, recent={win.IsRecentMediaActive}, state={win.CurrentVisualState}, title='{win.ExpandedTitle.Text}', progVis={win.ProgressArea.Visibility}"));

                    // ---- 阶段 C：连续播放超过 5 秒（真实时间 >5.4s）→ 活动不消失，点击工具栏不误退回旧视频 ----
                    var survivedOver5s = true;
                    for (var i = 0; i < 6; i++)
                    {
                        Thread.Sleep(920);
                        fakeNow += 920;
                        provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                        FlushUi(DispatcherPriority.Background);
                        if (scheduler.CurrentOf("media") is not { IsPlaying: true, Title: "晴天" })
                        {
                            survivedOver5s = false;
                            break;
                        }
                    }

                    // 切到时钟再点回音乐图标，确认 IslandToolbar.SetPeek 找到实时活动而不是打开旧视频
                    win.SetPeekForTest(views[1]); // Clock
                    FlushUi(DispatcherPriority.Background);
                    win.SetPeekForTest(views[0]); // Media
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 60);

                    var peekShowsLiveAfter5s = survivedOver5s
                        && !win.IsRecentMediaActive
                        && scheduler.CurrentOf("media") is { IsPlaying: true, Title: "晴天" }
                        && win.ExpandedTitle.Text == "晴天";

                    results.Add((
                        "连续播放超过 5 秒（实测 >5.4s）活动持续存在，SetPeek 命中实时歌曲不再打开旧 B 站视频",
                        peekShowsLiveAfter5s,
                        $"survived={survivedOver5s}, recent={win.IsRecentMediaActive}, live={scheduler.CurrentOf("media")?.Title ?? "null"}, uiTitle='{win.ExpandedTitle.Text}'"));

                    // ---- 阶段 D：暂停（Opened 停声）→ 5 秒回退且 2.5s 空闲轮询不冲刷计时器 → 空闲保留历史 → 恢复再抢回 ----
                    var emitDuringPause = 0;
                    void CountPauseEmits(IslandActivity? _) => emitDuringPause++;
                    provider.ActivityChanged += CountPauseEmits;

                    fakeNow += 950;
                    signal = NetEasePlaybackEvidence.Signal.Idle;
                    provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                    FlushUi(DispatcherPriority.Background);
                    var pausedOnce = !provider.IsNetEaseAudioFallbackConfirmed
                        && emitDuringPause == 1
                        && scheduler.CurrentOf("media") is { IsPlaying: false, AutoDismissAfter: { TotalSeconds: 5 } };

                    // 2.6 秒时触发一次空闲轮询：绝不能重复发 ActivityChanged 冲刷 5 秒 AutoDismissAfter
                    Thread.Sleep(2600);
                    fakeNow += 2600;
                    provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                    FlushUi(DispatcherPriority.Background);
                    var noDwellReset = emitDuringPause == 1;

                    // 再等 2.8 秒（总计 5.4 秒 > 5 秒）：ActivityScheduler 自动撤下媒体，恢复空闲
                    Thread.Sleep(2800);
                    FlushUi(DispatcherPriority.Background);
                    provider.ActivityChanged -= CountPauseEmits;

                    var dismissedToIdle = scheduler.CurrentOf("media") is null;

                    // 空闲时解锁再点音乐图标：仍保留最近播放历史（非空且不清空旧历史）
                    win.SetPeekForTest(null);
                    FlushUi(DispatcherPriority.Background);
                    var reopenRecentOk = win.ClickToolbarViewForTest("media");
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 80);
                    provider.FlushRecentWritesForTestAsync().Wait(TimeSpan.FromSeconds(2));
                    var idleKeepsHistory = dismissedToIdle
                        && reopenRecentOk
                        && win.IsRecentMediaActive
                        && store.GetItems().Any(x => x.Title == "已关掉的 B 站视频");

                    // 再次恢复出声（仍为 Opened）：立刻重新确认并抢回已展开的最近播放卡片
                    fakeNow += 2600;
                    signal = NetEasePlaybackEvidence.Signal.Audible;
                    provider.PublishSyntheticStateForTest(PlaybackStatus.Opened);
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 120);
                    FlushUi(DispatcherPriority.Background);

                    var resumedTakeover = provider.IsNetEaseAudioFallbackConfirmed
                        && !win.IsRecentMediaActive
                        && win.CurrentVisualState == IslandVisualState.Expanded
                        && win.ExpandedTitle.Text == "晴天"
                        && scheduler.CurrentOf("media") is { IsPlaying: true, Title: "晴天" };

                    results.Add((
                        "暂停 5 秒回退且轮询不重置撤下计时，空闲保留最近播放历史，恢复出声后重新抢回卡片",
                        pausedOnce && noDwellReset && idleKeepsHistory && resumedTakeover,
                        $"pausedOnce={pausedOnce}(emits={emitDuringPause}), noReset={noDwellReset}, idleHistory={idleKeepsHistory}, resumed={resumedTakeover}"));

                    // ---- 阶段 E：关闭播放器（ClearSyntheticSessionForTest）→ 立刻退出兜底，空闲仍保留最近播放 ----
                    provider.ClearSyntheticSessionForTest();
                    FlushUi(DispatcherPriority.Background);
                    win.SetPeekForTest(null);
                    FlushUi(DispatcherPriority.Background);
                    var closedOpenRecent = win.ClickToolbarViewForTest("media");
                    FlushUi(DispatcherPriority.Background);
                    StepFrames(win, 80);

                    var closedCleanOk = !provider.IsNetEaseAudioFallbackConfirmed
                        && scheduler.CurrentOf("media") is null
                        && closedOpenRecent
                        && win.IsRecentMediaActive
                        && store.Count >= 1;

                    results.Add((
                        "关闭网易云后立即退出兜底并清掉实时活动，空闲态仍完整保留最近播放",
                        closedCleanOk,
                        $"confirmed={provider.IsNetEaseAudioFallbackConfirmed}, live={scheduler.CurrentOf("media") is not null}, recent={win.IsRecentMediaActive}, storeCount={store.Count}"));
                }
                finally
                {
                    win.Close();
                    provider.Stop();
                }
            }
            catch (Exception ex)
            {
                results.Add(("端到端 STA UI 回归异常", false, ex.ToString()));
            }
            finally
            {
                CleanupTempDir(tmpDir);
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        foreach (var (name, ok, detail) in results)
            check(name, ok, detail);
    }

    private static void StepFrames(IslandWindow win, int maxFrames)
    {
        for (var i = 0; i < maxFrames && win.IsRenderHooked; i++)
            win.StepRenderFrameForTest(0.016);
    }

    private static void FlushUi(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static string CreateTempDir(string suffix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Shima_NetEaseFallbackTest_{suffix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }
}
