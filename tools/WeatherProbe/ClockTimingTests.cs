using Shima.Contracts;
using Shima.Providers;

namespace WeatherProbe;

internal static class ClockTimingTests
{
    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan Due { get; private set; }
        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Require(!Disposed && period == Timeout.InfiniteTimeSpan, "必须使用单次定时器");
            Due = dueTime;
            return true;
        }

        public void Fire() => callback(state);
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
        public override TimeZoneInfo LocalTimeZone => Zone;
        public override DateTimeOffset GetUtcNow() => Now;
        public ManualTimer Timer { get; private set; } = null!;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timer = new ManualTimer(callback, state);
            Timer.Change(dueTime, period);
            return Timer;
        }
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Run()
    {
        var midnight = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var time = new ManualTime { Now = midnight.AddTicks(-1) };
        using var clock = new ClockProvider(time);
        var fired = new List<DateTime>();
        var updates = new List<IslandActivity>();
        clock.ActivityChanged += item => updates.Add(item!);
        clock.TopOfHourReached += fired.Add;
        clock.StartAsync().GetAwaiter().GetResult();
        Require(updates.Count == 1 && updates[0].Title == "23:59" && updates[0].Progress == 3599 / 3600d
            && fired.Count == 0 && time.Timer.Due == TimeSpan.FromMilliseconds(1), "同步首帧与亚毫秒取整");

        time.Now = midnight;
        time.Timer.Fire();
        Require(updates.Count == 2 && updates[1].Title == "00:00" && updates[1].Progress == 0
            && updates[1].Subtitle != updates[0].Subtitle && time.Timer.Due == TimeSpan.FromMinutes(1)
            && fired.SequenceEqual(new[] { midnight.DateTime }), "跨年午夜");
        time.Now = midnight.AddSeconds(-5);
        clock.RefreshSystemTime();
        Require(updates[^1].Title == "23:59" && time.Timer.Due == TimeSpan.FromSeconds(5), "回拨重排");
        time.Now = midnight.AddSeconds(3.5);
        time.Timer.Fire();
        Require(fired.Count == 1 && time.Timer.Due == TimeSpan.FromMilliseconds(56500), "延迟回调去重及重对齐");
        Require(ClockProvider.HourProgress(midnight.AddSeconds(17).DateTime) == 17 / 3600d, "分钟内可见进度");

        time.Now = midnight.AddHours(4).AddSeconds(20);
        clock.RefreshSystemTime();
        Require(fired.Count == 2 && fired[^1] == midnight.AddHours(4).DateTime, "睡眠跨多小时只报当前整点");
        time.Now = midnight.AddHours(6).AddSeconds(21);
        clock.RefreshSystemTime();
        Require(fired.Count == 2 && updates[^1].Title == "06:00", "唤醒已过窗口只刷新");
        time.Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromMinutes(345), "test", "test");
        clock.RefreshSystemTime();
        Require(updates[^1].Title == "11:45" && time.Timer.Due == TimeSpan.FromSeconds(39), "时区即时生效");

        var timer = time.Timer;
        var count = updates.Count;
        clock.Stop();
        clock.RefreshSystemTime();
        clock.StartAsync().GetAwaiter().GetResult();
        timer.Fire();
        Require(timer.Disposed && updates.Count == count + 1 && fired.Count == 2, "停机后旧回调不得复活");
    }
}
