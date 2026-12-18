using Shima.Contracts;
using Shima.Core;

namespace WeatherProbe;

public static class PauseDwellTests
{
    private sealed class MockProvider(string id) : IIslandProvider
    {
        public string Id => id;
        public event Action<IslandActivity?>? ActivityChanged;

        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }

        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }

    public static bool Run()
    {
        Console.WriteLine("=== 媒体暂停5秒回退时间与天气预警时长自检（ActivityScheduler / Dwell）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        var scheduler = new ActivityScheduler();
        var mockClock = new MockProvider("clock");
        var mockMedia = new MockProvider("media");

        scheduler.Register(mockClock);
        scheduler.Register(mockMedia);

        // 1. 只有时钟时，时钟为主体兜底常驻
        mockClock.Emit(new IslandActivity
        {
            Id = "clock:time",
            ProviderId = "clock",
            Priority = ActivityPriority.Low,
            Title = "18:45",
            Subtitle = "Tuesday",
        });

        Check("初始无媒体时主体为时钟",
            scheduler.Peek()?.ProviderId == "clock",
            $"当前为 {scheduler.Peek()?.ProviderId}");

        // 2. 媒体开播（isPlaying = true, AutoDismissAfter = null），压过时钟成为主体
        mockMedia.Emit(new IslandActivity
        {
            Id = "media:current",
            ProviderId = "media",
            Priority = ActivityPriority.Normal,
            Title = "Song A",
            Subtitle = "Artist A",
            IsPlaying = true,
            AutoDismissAfter = null,
        });

        Check("媒体播放中时占据岛体主体",
            scheduler.Peek()?.ProviderId == "media",
            $"当前为 {scheduler.Peek()?.ProviderId}");

        // 3. 媒体暂停（isPlaying = false, AutoDismissAfter = 120ms）：
        // 即刻依然显示暂停状态
        mockMedia.Emit(new IslandActivity
        {
            Id = "media:current",
            ProviderId = "media",
            Priority = ActivityPriority.Normal,
            Title = "Song A",
            Subtitle = "Artist A",
            IsPlaying = false,
            AutoDismissAfter = TimeSpan.FromMilliseconds(120),
            WantsMainSlot = true,
        });

        Check("刚暂停时依然展示媒体卡片",
            scheduler.Peek()?.ProviderId == "media" && scheduler.Peek()?.IsPlaying == false,
            "当前状态异常");

        // 4. 等待超时（> 120ms）：媒体自动撤销，主体自动恢复为时钟
        Thread.Sleep(250);

        Check("暂停超时后自动恢复为时间显示",
            scheduler.Peek()?.ProviderId == "clock",
            $"超时后未恢复时钟，当前为 {scheduler.Peek()?.ProviderId}");

        // 5. 用户重新恢复播放：即刻唤醒并再次占据岛体
        mockMedia.Emit(new IslandActivity
        {
            Id = "media:current",
            ProviderId = "media",
            Priority = ActivityPriority.Normal,
            Title = "Song A",
            Subtitle = "Artist A",
            IsPlaying = true,
            AutoDismissAfter = null,
        });

        Check("用户恢复播放即刻唤醒并接管岛体",
            scheduler.Peek()?.ProviderId == "media" && scheduler.Peek()?.IsPlaying == true,
            "恢复播放后未接管");

        // 6. 验证天气预警与降水停留时长常量
        var rainDwellField = typeof(Shima.Providers.WeatherProvider).GetField("RainDwell",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var alertDwellField = typeof(Shima.Providers.WeatherProvider).GetField("AlertDwell",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var severeDwellField = typeof(Shima.Providers.WeatherProvider).GetField("SevereAlertDwell",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

        var rainDwell = (TimeSpan?)rainDwellField?.GetValue(null);
        var alertDwell = (TimeSpan?)alertDwellField?.GetValue(null);
        var severeDwell = (TimeSpan?)severeDwellField?.GetValue(null);

        Check("普通灾害预警停留时长缩减为 5 秒 (原25秒)",
            alertDwell == TimeSpan.FromSeconds(5),
            $"当前为 {alertDwell?.TotalSeconds}s");

        Check("红色/橙色严重灾害预警停留时长缩减为 8 秒 (原45秒)",
            severeDwell == TimeSpan.FromSeconds(8),
            $"当前为 {severeDwell?.TotalSeconds}s");

        Check("降水时间线提醒停留时长缩减为 6 秒 (原12秒)",
            rainDwell == TimeSpan.FromSeconds(6),
            $"当前为 {rainDwell?.TotalSeconds}s");

        // 7. UI-11：暂停态在同一次玫瑰窗间奏内发生外部拖拽跳转（>=100ms）放行重绘通知，微小抖动与播放态不刷屏
        {
            var roseCue = new LyricCue(TimeSpan.FromSeconds(18), 0, TimeSpan.FromSeconds(30));
            var notifyCount = 0;
            scheduler.WinnerChanged += _ => notifyCount++;

            var pausedRose = new IslandActivity
            {
                Id = "media:current",
                ProviderId = "media",
                Priority = ActivityPriority.Normal,
                Title = "Nocturne",
                Subtitle = "Miruku",
                IsPlaying = false,
                Cue = roseCue,
                LyricPosition = TimeSpan.FromSeconds(20),
                WantsMainSlot = true,
            };
            mockMedia.Emit(pausedRose);
            var afterEnter = notifyCount;

            mockMedia.Emit(pausedRose with { LyricPosition = TimeSpan.FromMilliseconds(20_040) });
            var afterMicroJitter = notifyCount;

            mockMedia.Emit(pausedRose with { LyricPosition = TimeSpan.FromSeconds(26) });
            var afterPausedSeek = notifyCount;

            // 播放态同间奏内推进由渲染循环自插值，不重复发 WinnerChanged
            var playingRose = pausedRose with { IsPlaying = true, LyricPosition = TimeSpan.FromSeconds(21) };
            mockMedia.Emit(playingRose);
            var afterResume = notifyCount;
            mockMedia.Emit(playingRose with { LyricPosition = TimeSpan.FromSeconds(25) });
            var afterPlayingAdvance = notifyCount;

            Check("UI-11：暂停态玫瑰窗外部跳转(>=100ms)放行视觉通知，微小抖动与播放态推进静默不刷屏",
                afterEnter == 1
                && afterMicroJitter == 1
                && afterPausedSeek == 2
                && afterResume == 3
                && afterPlayingAdvance == 3,
                $"counts=({afterEnter},{afterMicroJitter},{afterPausedSeek},{afterResume},{afterPlayingAdvance})");
        }

        scheduler.StopAll();

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }
}
