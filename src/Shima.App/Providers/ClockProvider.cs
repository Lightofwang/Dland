using System.Globalization;
using Shima.Contracts;
using Shima.Core;

namespace Shima.Providers;

/// <summary>
/// 兜底活动：没有任何系统事件时岛体显示时间。优先级 Low，
/// 媒体一开始播放就会被顶掉 —— 这同时是优先级仲裁的活体验证。
///
/// 图标刻意留空：收起态只有「11:14」和「Nov 23 · Monday」（中文下「11月23日 · 星期一」），
/// 左边那个 28px 的圆角方块由渲染层按 Glyph 为空自动收起。
/// </summary>
public sealed class ClockProvider : IIslandProvider, IDisposable
{
    private static readonly CultureInfo English = new("en-US");
    private static readonly CultureInfo Chinese = new("zh-CN");
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private ITimer? _timer;
    private bool _languageSubscribed;
    private DateTime? _lastHourBucket;

    public ClockProvider() : this(TimeProvider.System) { }

    internal ClockProvider(TimeProvider time) => _time = time;

    public string Id => "clock";

    public event Action<IslandActivity?>? ActivityChanged;

    /// <summary>本地时间自然跨入整点（:00，非启动瞬间）时每个整点触发一次。</summary>
    public event Action<DateTime>? TopOfHourReached;

    public Task StartAsync()
    {
        ITimer? timer = null;
        lock (_gate)
        {
            if (_timer is not null) return Task.CompletedTask;
            if (!_languageSubscribed)
            {
                Loc.Changed += OnLanguageChanged;
                _languageSubscribed = true;
            }
            timer = _time.CreateTimer(_ => Publish(timer), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer = timer;
        }

        // 同步发布首帧，后续由每次采样重新对齐墙钟。
        Publish(timer);

        return Task.CompletedTask;
    }

    public void Stop()
    {
        ITimer? timer;
        lock (_gate)
        {
            _lastHourBucket = null;
            if (_languageSubscribed)
            {
                Loc.Changed -= OnLanguageChanged;
                _languageSubscribed = false;
            }
            timer = _timer;
            _timer = null;
        }

        timer?.Dispose();
    }

    public void Dispose() => Stop();

    internal static string FormatSubtitle(DateTime now)
        => Loc.IsZh
            ? now.ToString("M月d日 · dddd", Chinese)
            : now.ToString("MMM d · dddd", English);

    internal static string FormatExpandedDate(DateTimeOffset now)
        => Loc.IsZh
            ? now.ToString("ddd M月d日", Chinese)
            : now.ToString("ddd, MMM d", English);

    internal static string FormatUtcOffset(TimeSpan offset)
    {
        var minutes = Math.Abs((int)offset.TotalMinutes);
        var sign = offset < TimeSpan.Zero ? "−" : "+";
        var hours = "UTC" + sign + (minutes / 60).ToString(CultureInfo.InvariantCulture);
        return minutes % 60 == 0 ? hours : hours + ":" + (minutes % 60).ToString("00", CultureInfo.InvariantCulture);
    }

    // 与网页保持一致，显示系统时区的代表城市或区域，不推断用户实际位置。
    internal static string FormatZoneName(TimeZoneInfo zone)
    {
        var id = zone.Id;
        if (!id.Contains('/') && TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
            id = iana;

        // Etc/GMT 的符号与 UTC 偏移相反，固定偏移区沿用系统名称。
        if (id.Contains('/') && !id.StartsWith("Etc/", StringComparison.OrdinalIgnoreCase))
        {
            var city = id[(id.LastIndexOf('/') + 1)..].Replace('_', ' ').Trim();
            if (city.Length > 0) return city;
        }

        // 不具备 ICU 映射时，Windows DisplayName 通常是 “(UTC+08:00) 城市, …”。
        var display = zone.DisplayName;
        var end = display.IndexOf(')');
        if (display.StartsWith('(') && end > 0)
            display = display[(end + 1)..].Trim();
        return string.IsNullOrWhiteSpace(display) ? zone.Id : display;
    }

    internal static bool ShouldFireTopOfHour(DateTime? lastFiredHour, DateTime now, out DateTime hourBucket)
    {
        hourBucket = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Kind);

        if (lastFiredHour is not { } prev)
            return false;

        var prevBucket = new DateTime(prev.Year, prev.Month, prev.Day, prev.Hour, 0, 0, now.Kind);
        if (hourBucket <= prevBucket)
        {
            // 保留已观察到的最晚整点。回拨后重新跨过同一小时也不能再次报时。
            hourBucket = prevBucket;
            return false;
        }

        return now.Minute == 0 && now.Second <= 20;
    }

    internal void RefreshSystemTime() => Publish();

    private void OnLanguageChanged(UiLanguage _) => Publish();

    internal static double HourProgress(DateTime now)
        => (now.Minute * 60 + now.Second) / 3600.0;

    private void Publish(ITimer? source = null)
    {
        DateTime now;
        DateTime? topOfHour = null;

        lock (_gate)
        {
            // 停机前已排队的旧回调不能重排新一轮定时器。
            if (_timer is null || (source is not null && source != _timer)) return;
            now = DateTime.SpecifyKind(_time.GetLocalNow().DateTime, DateTimeKind.Local);
            // Timer 按毫秒截断，向上取整以免在分界前不足 1ms 时反复立即触发。
            var remaining = TimeSpan.TicksPerMinute - now.Ticks % TimeSpan.TicksPerMinute;
            var dueMs = (remaining + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
            _timer.Change(TimeSpan.FromMilliseconds(dueMs), Timeout.InfiniteTimeSpan);
            if (ShouldFireTopOfHour(_lastHourBucket, now, out var bucket))
                topOfHour = bucket;
            _lastHourBucket = bucket;
        }

        ActivityChanged?.Invoke(new IslandActivity
        {
            Id = "clock:now",
            ProviderId = "clock",
            Priority = ActivityPriority.Low,
            Glyph = "",
            Title = now.ToString("HH:mm", English),
            Subtitle = FormatSubtitle(now),
            // 当前小时已过去的比例
            Progress = HourProgress(now),
        });

        if (topOfHour is { } hour)
            SafeInvokeTopOfHour(hour);
    }

    private void SafeInvokeTopOfHour(DateTime hour)
    {
        var handler = TopOfHourReached;
        if (handler is null) return;

        foreach (Action<DateTime> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(hour);
            }
            catch (Exception ex)
            {
                Diag.Log($"[Clock] TopOfHourReached 订阅者异常: {ex.GetType().Name}");
            }
        }
    }
}
