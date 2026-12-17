using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using Shima.Core;
using Shima.Providers;

namespace Shima;

public partial class IslandWindow
{
    private DispatcherTimer? _expandedClockTimer;
    private (DateTime Date, TimeSpan Offset, TimeZoneInfo Zone, UiLanguage Language)? _clockDetails;

    // 离屏渲染与回归共用同一套本地时间转换，无需改系统时间或时区。
    internal Func<(DateTimeOffset UtcNow, TimeZoneInfo Zone)>? ExpandedClockSourceForTest { get; set; }
    internal bool IsExpandedClockRunningForTest => _expandedClockTimer?.IsEnabled == true;

    private void OnSystemTimeChanged()
    {
        if (_isClosed) return;
        // Windows 改时区后，不能继续使用 .NET 缓存的旧 Local。
        TimeZoneInfo.ClearCachedData();
        _clockProvider?.RefreshSystemTime();
        SyncExpandedClock();
    }

    private void SyncExpandedClock()
    {
        if (_isClosed) return;
        var isClock = _activity?.ProviderId == "clock";
        ExpandedClockLayout.Visibility = isClock ? Visibility.Visible : Visibility.Collapsed;
        ExpandedLayout.Visibility = isClock ? Visibility.Collapsed : Visibility.Visible;

        // 收起动画沿用最后一帧。隐藏、切卡或弹层盖住时不保留秒级唤醒。
        if (_renderingSuspended || !isClock || _expandedOpacity.Target <= 0 || (!IsVisible && ExpandedClockSourceForTest is null))
        {
            StopExpandedClock();
            return;
        }

        if (_expandedClockTimer is null)
        {
            _expandedClockTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
            _expandedClockTimer.Tick += (_, _) => SyncExpandedClock();
        }

        var (utcNow, zone) = ExpandedClockSourceForTest?.Invoke() ?? (DateTimeOffset.UtcNow, TimeZoneInfo.Local);
        var local = TimeZoneInfo.ConvertTime(utcNow, zone);
        ExpandedRollingClock.SetText(local.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            animate: _expandedClockTimer.IsEnabled);

        var details = (local.Date, local.Offset, zone, Loc.Current);
        if (_clockDetails != details)
        {
            ExpandedClockDate.Text = ClockProvider.FormatExpandedDate(local);
            ExpandedClockOffset.Text = Loc.Pick("Local time · ", "本地时间 · ") + ClockProvider.FormatUtcOffset(local.Offset);
            ExpandedClockZone.Text = ClockProvider.FormatZoneName(zone);
            _clockDetails = details;
        }

        // 每次按实时时间重新对齐下一个秒边界，不累加调度延迟。
        _expandedClockTimer.Interval = TimeSpan.FromMilliseconds(1000 - local.Millisecond);
        _expandedClockTimer.Start();
    }

    private void StopExpandedClock() => _expandedClockTimer?.Stop();
}
