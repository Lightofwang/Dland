using System.IO;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Shima.Contracts;
using Shima.Core;

namespace Shima.Providers;

/// <summary>
/// 降水提醒与灾害预警。
///
/// 两条数据链路，都**不需要 API key**，开箱即用：
///
/// - **降水**：Open-Meteo，15 分钟粒度的分钟级预报。
/// - **预警**：中国气象局（nmc.cn）。它一次给全国 1300+ 条，
///   要靠行政区名筛成本地的 —— 而系统定位只给坐标，所以中间还要一次反向地理编码。
///
/// ⚠ 会把坐标发到第三方，所以整个 Provider 默认关闭（<c>AppConfig.WeatherEnabled</c>）。
/// 坐标在发出前降到 2 位小数（见 <see cref="GeoLocation.Coordinate.Rounded"/>）。
/// </summary>
public sealed class WeatherProvider : IIslandProvider, IDisposable
{
    private const string ProviderId = "weather";

    public const string DisabledActivityId = "weather:disabled";
    public const string LoadingActivityId = "weather:loading";
    public const string SetupRequiredActivityId = "weather:setup";
    public const string UnavailableActivityId = "weather:unavailable";

    private enum WeatherIssue
    {
        None,
        LocationRequired,
        Unavailable,
    }

    /// <summary>预报刷新间隔。分钟级预报本身也就 15 分钟一格，再勤没有意义。</summary>
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(10);

    /// <summary>位置重解析间隔。人会移动，但不必每次刷天气都去问一遍系统定位。</summary>
    private static readonly TimeSpan RelocateEvery = TimeSpan.FromHours(6);

    /// <summary>预报窗口：4 小时（16 格）。再长的话柱子太细，也超出"马上要下雨"的关切范围。</summary>
    private const int ForecastSlots = 16;

    /// <summary>降水提醒在岛上停留时长（6秒）。</summary>
    internal static readonly TimeSpan RainDwell = TimeSpan.FromSeconds(6);

    /// <summary>灾害预警停留时长（5秒）。适度停留便于一眼看清，不长时间霸占主岛。</summary>
    internal static readonly TimeSpan AlertDwell = TimeSpan.FromSeconds(5);

    /// <summary>红色 / 橙色严重预警停留时长（8秒）。</summary>
    internal static readonly TimeSpan SevereAlertDwell = TimeSpan.FromSeconds(8);

    /// <summary>
    /// 中国气象局的预警接口。一次给全国 1300+ 条，pageSize 给大一点一次拉完 ——
    /// 分页要 35 次请求，反而更慢更吵；超过一页时再按 totalPage 续拉（上限 5 页）。
    /// </summary>
    private const string NmcBaseUrl = "https://www.nmc.cn";
    private const int MaxNmcPages = 5;
    private static string NmcAlarmPageUrl(int pageNo)
        => $"{NmcBaseUrl}/rest/findAlarm?pageNo={pageNo}&pageSize=2000";

    private readonly System.Threading.Timer _timer;
    private readonly Lock _stateGate = new();
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private HttpClient? _http;
    private bool _running;
    private bool _disposed;
    private bool _isFetching;
    private WeatherIssue _lastIssue;
    private string? _lastIssueDetail;
    private DateTime _lastAutoRefreshKickUtc = DateTime.MinValue;

    private GeoLocation.Coordinate? _where;
    private DateTime _locatedAt = DateTime.MinValue;

    /// <summary>
    /// 已经播报过的那场雨的开始时刻。用来去重 ——
    /// 预报每 10 分钟刷一次，而一场雨会在好几次刷新里持续存在，
    /// 不去重的话同一场雨每 10 分钟弹一次，比不提醒更烦人。
    /// </summary>
    private DateTime? _announcedRain;

    /// <summary>
    /// 最近一次拉到的降水解读与原始格子。**不下雨时也留着** —— 报不报警是一回事，
    /// 用户主动点开天气想知道的恰恰是"雨几时到 / 几时停"，
    /// 而"未来四小时都不下"同样是个答案。
    /// </summary>
    private RainOutlook? _outlook;
    private PrecipSlot[] _slots = [];

    /// <summary>当前气温（℃，来自 open-meteo 的 current.temperature_2m）。拿不到就是 null。</summary>
    private double? _temperatureC;

    /// <summary>体感温度。和气温一起取，缺了就用气温顶替。</summary>
    private double? _feelsC;

    /// <summary>WMO 天气代码（0 晴 / 2 多云 / 61 小雨 …）。</summary>
    private int? _weatherCode;

    /// <summary>未来 12 小时逐时气温，画温度条用。</summary>
    private double[] _hourlyTemps = [];

    /// <summary>把温度拼在副标题前面 —— 天气页光有"下不下雨"没有温度，等于没看天气。</summary>
    private static string WithTemp(double? temperatureC, string detail) =>
        temperatureC is { } t ? $"{Math.Round(t)}°C · {detail}" : detail;

    /// <summary>上面那份解读是什么时候拉的（UTC）。太旧就不该当成"现在的天气"。</summary>
    private DateTime _outlookAt = DateTime.MinValue;

    /// <summary>已播报过的预警 id。同一条预警会一直挂在接口上直到解除。</summary>
    private readonly HashSet<string> _announcedAlerts = [];

    /// <summary>缓存的行政区与解析时刻（UTC）。</summary>
    private Region? _region;
    private DateTime _regionAt = DateTime.MinValue;

    private string? _manualRegion;
    private double? _manualLatitude;
    private double? _manualLongitude;

    /// <summary>
    /// 手填的行政区，形如「辽宁省沈阳市」。填了就跳过反向地理编码。
    /// 用于两种情况：不愿意让坐标经过第三方地理服务，或者反查结果不准。
    /// </summary>
    public string? ManualRegion
    {
        get { lock (_stateGate) return _manualRegion; }
        set { lock (_stateGate) _manualRegion = value; }
    }

    private static readonly string AlertsCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Shima",
        "weather_alerts.json");

    private void LoadAnnouncedAlerts()
    {
        try
        {
            if (File.Exists(AlertsCachePath))
            {
                var json = File.ReadAllText(AlertsCachePath);
                var ids = JsonSerializer.Deserialize<string[]>(json);
                if (ids is not null)
                {
                    lock (_stateGate)
                    {
                        foreach (var id in ids)
                        {
                            if (!string.IsNullOrWhiteSpace(id)) _announcedAlerts.Add(id);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[weather] 读取已播报预警失败: {ex.Message}");
        }
    }

    private static readonly JsonSerializerOptions AlertJsonOptions = new();

    private void SaveAnnouncedAlertsLocked()
    {
        try
        {
            AtomicFile.WriteJson(AlertsCachePath, _announcedAlerts.ToArray(), AlertJsonOptions);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[weather] 保存已播报预警失败: {ex.Message}");
        }
    }

    internal static bool ApplyAlertDeduplication(
        HashSet<string> announced,
        IReadOnlyList<WeatherAlert> currentAlerts,
        bool partialFetch,
        out WeatherAlert[] fresh)
    {
        fresh = currentAlerts.Where(a => !announced.Contains(a.Id)).ToArray();

        // 全部标记为已播报，包括不打算显示的那几条 ——
        // 否则它们下一轮又会被当成新的，同一批预警反复弹。
        var changed = false;
        foreach (var alert in fresh)
        {
            if (announced.Add(alert.Id)) changed = true;
        }

        // 只有在多页拉取完整成功时，才从去重集合中摘掉已解除的预警；
        // 分页拉取部分失败时不能裁剪，否则未拉到页上的仍在效预警会被误删并下一轮重弹。
        if (!partialFetch)
        {
            var live = new HashSet<string>(currentAlerts.Select(a => a.Id));
            var countBefore = announced.Count;
            announced.IntersectWith(live);
            if (announced.Count != countBefore) changed = true;
        }

        return changed;
    }

    public WeatherProvider()
    {
        LoadAnnouncedAlerts();
        _timer = new System.Threading.Timer(_ =>
        {
            CancellationToken ct;
            lock (_stateGate)
            {
                if (_disposed || !_running || _cts is null) return;
                ct = _cts.Token;
            }
            _ = TickAsync(ct);
        }, null, Timeout.Infinite, Timeout.Infinite);
    }

    public string Id => ProviderId;

    public event Action<IslandActivity?>? ActivityChanged;

    /// <summary>
    /// 链路状态：位置 / 预报 / 预警 各自到哪一步了。
    ///
    /// 不加 <c>#if DEBUG</c>，理由和歌词的 <c>DebugLyricState</c> 一样：
    /// "没提醒我下雨"有六种原因（功能没开、没定到位、请求失败、判据没触发、
    /// 去重吃掉了、真的不下雨），在界面上全都表现为**什么都没发生**，
    /// 肉眼零区分度，线上也需要能问出来。
    /// </summary>
    internal static string DebugState = "off";

    /// <summary>
    /// 预警链路单列一个字段。两条链路共用一个的话，**后跑的会把先跑的覆盖掉** ——
    /// 实测预警查完立刻被降水的状态盖住，等于预警那条完全不可观测。
    /// </summary>
    internal static string DebugAlertState = "off";

#if DEBUG
    /// <summary>
    /// 调试用：<c>SHIMA_WXDEMO=&lt;秒&gt;</c> 时用**假数据**立即发一条降水提醒并停留指定秒数
    /// （0 = 不自动撤下）。
    ///
    /// 存在的理由是这个功能的触发条件**不受控**：得真的快下雨了才看得到。
    /// 而视觉这一层（柱状图的高亮区间、文案换行、展开态排版）需要反复看、反复调 ——
    /// 等一场真的雨来调 UI 是不现实的。假数据只替换"从哪来"，
    /// 走的仍是完整的 Weather.Read → 活动 → 渲染链路。
    /// </summary>
    private static readonly int DemoSeconds =
        int.TryParse(Environment.GetEnvironmentVariable("SHIMA_WXDEMO"), out var d) && d >= 0 ? d : -1;
#endif

    public async Task StartAsync()
    {
        CancellationTokenSource cts;
        CancellationToken ct;
        lock (_stateGate)
        {
            if (_disposed || _running) return;
            _running = true;
            _cts?.Dispose();
            cts = new CancellationTokenSource();
            _cts = cts;
            ct = cts.Token;
            if (_http is null)
            {
                _http = FastHttp.CreateClient(TimeSpan.FromSeconds(12));
                _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", FastHttp.UserAgent);
            }
        }

#if DEBUG
        if (DemoSeconds >= 0)
        {
            if (!ct.IsCancellationRequested) EmitDemo();
            return;
        }
#endif

        await TickAsync(ct);

        lock (_stateGate)
        {
            if (!_disposed && _running && ReferenceEquals(_cts, cts) && !ct.IsCancellationRequested)
                _timer.Change(RefreshEvery, RefreshEvery);
        }
    }

#if DEBUG
    /// <summary>
    /// 造一场雨（峰值 1.6mm → 判为大雨，连续 5 格 → 75 分钟），
    /// 之后走的是真实的 <see cref="Weather.Read"/> → 活动 → 渲染链路。
    /// </summary>
    private void EmitDemo()
    {
        var now = DateTime.Now;
        var slotSpan = TimeSpan.FromMinutes(15);

        // 对齐到 15 分钟边界，和真实数据源的格子一样 —— 不对齐的话
        // "起始时刻按时间戳算"那条路径就没被走到，等于没测
        var first = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute / 15 * 15, 0);

        var mm = new[] { 0.0, 0.0, 0.0, 0.35, 0.9, 1.6, 1.1, 0.4, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0 };
        var slots = new PrecipSlot[mm.Length];
        for (var i = 0; i < mm.Length; i++)
            slots[i] = new PrecipSlot(first + (slotSpan * i), mm[i], mm[i] > 0 ? 85 : 20);

        var outlook = Weather.Read(slots, now);
        var (title, detail) = Weather.Describe(outlook);
        var (from, to) = Weather.HighlightRange(outlook);

        double? temp;
        lock (_stateGate)
        {
            if (_disposed || !_running) return;
            temp = _temperatureC;
            DebugState = $"demo/{title}/{outlook.PeakMm:F2}mm/hl{from}-{to}";
        }

        ActivityChanged?.Invoke(new IslandActivity
        {
            Id = "weather:demo",
            ProviderId = ProviderId,
            Priority = ActivityPriority.High,
            Glyph = "\uE753",   // 云 E753
            Title = title,
            Subtitle = WithTemp(temp, detail),
            Chart = outlook.Bars,
            ChartCaption = null,
            ChartFrom = from,
            ChartTo = to,
            AutoDismissAfter = DemoSeconds > 0 ? TimeSpan.FromSeconds(DemoSeconds) : null,
            WantsMainSlot = true,
        });
    }
#endif

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_stateGate)
        {
            _running = false;
            cts = _cts;
            _cts = null;

            _announcedRain = null;
            _region = null;
            _regionAt = DateTime.MinValue;
            _isFetching = false;
            _lastIssue = WeatherIssue.None;
            _lastIssueDetail = null;
            _lastAutoRefreshKickUtc = DateTime.MinValue;
            DebugState = "off";
            DebugAlertState = "off";
        }

        try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        HttpClient? http;
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            cts = _cts;
            _cts = null;
            http = _http;
            _http = null;
            DebugState = "off";
            DebugAlertState = "off";
        }

        try { _timer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
        _timer.Dispose();

        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
        http?.Dispose();
        _tickGate.Dispose();
    }

    /// <summary>手填坐标，来自配置。为 null 时走系统定位。</summary>
    public double? ManualLatitude
    {
        get { lock (_stateGate) return _manualLatitude; }
        set { lock (_stateGate) _manualLatitude = value; }
    }

    public double? ManualLongitude
    {
        get { lock (_stateGate) return _manualLongitude; }
        set { lock (_stateGate) _manualLongitude = value; }
    }

    /// <summary>
    /// 丢掉缓存的位置与行政区，下一轮重新解析。
    ///
    /// 设置页改完位置要立刻生效。不清缓存的话得等最长 <see cref="RelocateEvery"/>
    /// （6 小时）——用户会以为设置没起作用，而这件事从界面上完全看不出来。
    /// 同时清掉已播报记录：换了地方，旧地方那条"已经提醒过了"不该再拦着新地方的提醒。
    /// </summary>
    public void InvalidateLocation()
    {
        CancellationTokenSource? stale = null;
        bool shouldRefresh;
        lock (_stateGate)
        {
            _where = null;
            _locatedAt = DateTime.MinValue;
            _region = null;
            _regionAt = DateTime.MinValue;

            _announcedRain = null;
            _announcedAlerts.Clear();

            _outlook = null;
            _slots = [];
            _temperatureC = null;
            _feelsC = null;
            _weatherCode = null;
            _hourlyTemps = [];
            _outlookAt = DateTime.MinValue;
            _lastIssue = WeatherIssue.None;
            _lastIssueDetail = null;
            _lastAutoRefreshKickUtc = DateTime.MinValue;

            try { if (File.Exists(AlertsCachePath)) File.Delete(AlertsCachePath); } catch { }

            shouldRefresh = !_disposed && _running;
            if (shouldRefresh)
            {
                stale = _cts;
                _cts = new CancellationTokenSource();
                _isFetching = false;
                // Mark this location's requests invalid before any old result can take the lock.
                if (stale is not null) _ = CancelLocationAsync(stale);
            }
        }

        if (shouldRefresh)
        {
            try { _timer.Change(TimeSpan.Zero, RefreshEvery); } catch (ObjectDisposedException) { }
        }
    }

    private static async Task CancelLocationAsync(CancellationTokenSource stale)
    {
        try { await stale.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex) { Diag.Log($"[weather] cancel location: {ex.GetType().Name}"); }
        finally { stale.Dispose(); }
    }

    /// <summary>主动触发一次后台天气刷新（仅在 Provider 已启动时生效）。</summary>
    public void RequestRefresh()
    {
        lock (_stateGate)
        {
            if (_disposed || !_running) return;
            _lastAutoRefreshKickUtc = DateTime.UtcNow;
        }

        try { _timer.Change(TimeSpan.Zero, RefreshEvery); } catch (ObjectDisposedException) { }
    }

    internal void SetIssueForTest(bool running, bool isFetching, bool locationRequired, string? reason = null)
    {
        lock (_stateGate)
        {
            _running = running;
            _isFetching = isFetching;
            _lastIssue = isFetching
                ? WeatherIssue.None
                : locationRequired
                    ? WeatherIssue.LocationRequired
                    : string.IsNullOrWhiteSpace(reason) ? WeatherIssue.None : WeatherIssue.Unavailable;
            _lastIssueDetail = reason;
            _temperatureC = null;
            _outlook = null;
            _slots = [];
            _outlookAt = DateTime.MinValue;
        }
    }

    internal void SetSnapshotForTest(
        double? temperatureC,
        double? feelsC,
        int? weatherCode,
        double[] hourlyTemps,
        PrecipSlot[] slots,
        DateTime outlookAtUtc)
    {
        var outlook = slots.Length > 0 ? Weather.Read(slots, outlookAtUtc) : null;
        lock (_stateGate)
        {
            _temperatureC = temperatureC;
            _feelsC = feelsC;
            _weatherCode = weatherCode;
            _hourlyTemps = hourlyTemps;
            _slots = slots;
            _outlook = outlook;
            _outlookAt = outlookAtUtc;
            _isFetching = false;
            _lastIssue = WeatherIssue.None;
            _lastIssueDetail = null;
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        HttpClient? http;
        lock (_stateGate)
        {
            if (_disposed || !_running || ct.IsCancellationRequested || _http is null) return;
            http = _http;
        }

        var acquired = false;
        try
        {
            await _tickGate.WaitAsync(ct);
            acquired = true;

            if (ct.IsCancellationRequested) return;
            lock (_stateGate)
            {
                if (_disposed || !_running || ct.IsCancellationRequested) return;
                _isFetching = true;
            }

            var here = await EnsureLocationAsync(ct);
            if (ct.IsCancellationRequested) return;
            if (here is null)
            {
                lock (_stateGate)
                {
                    if (_running && !ct.IsCancellationRequested)
                    {
                        DebugState = $"noloc/{GeoLocation.LastError}";
                        _lastIssue = WeatherIssue.LocationRequired;
                        _lastIssueDetail = null;
                    }
                }
                return;
            }

            // 预警发了就**不再发降水**。
            //
            // 这不是偏好，是架构约束：仲裁器的 _current 按 providerId 索引，
            // **一个 Provider 同时只能有一个活动** —— 后发的直接覆盖先发的。
            // 之前预警先发、降水后发，结果 5 条预警全被降水盖掉、压根进不了仲裁，
            // 表面看像"优先级没生效"，其实它们根本没走到那一步。
            //
            // 顺序反过来也不对（会变成降水永远被预警盖）。正确做法是让 Provider
            // 自己决定这一轮发什么：有气象预警时，"要下雨了"明显更次要，
            // 何况暴雨预警本身就含着这个信息。
            //
            // 注意这条约束管的是**发什么**，不是**取不取数据**。降水预报照常拉、
            // 照常记进 _outlook，只是有预警时不播报 —— 右键工具栏点「天气」要的
            // 就是那份数据，而"雷雨预警期间雨几时停"恰恰是最想知道的时候。
            // 原先这里是 if (!alerted) await CheckRainAsync(...)，预警一挂上
            // 天气视图就整个变灰。
            var alerted = await CheckAlertsAsync(http, here.Value, ct);
            if (ct.IsCancellationRequested) return;
            await CheckRainAsync(http, here.Value, announce: !alerted, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stop / Dispose 主动取消，静默结束
        }
        catch (ObjectDisposedException)
        {
            // Dispose 并发结束
        }
        catch (Exception ex)
        {
            // 天气拿不到不该让 Provider 崩掉，更不该影响岛体的其它功能
            lock (_stateGate)
            {
                if (_running && !ct.IsCancellationRequested)
                {
                    DebugState = $"err/{ex.GetType().Name}";
                    _lastIssue = WeatherIssue.Unavailable;
                    _lastIssueDetail = null;
                }
            }
            System.Diagnostics.Debug.WriteLine($"[weather] 刷新失败: {ex.Message}");
        }
        finally
        {
            lock (_stateGate)
            {
                if (acquired && !ct.IsCancellationRequested) _isFetching = false;
            }
            if (acquired)
            {
                try { _tickGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<GeoLocation.Coordinate?> EnsureLocationAsync(CancellationToken ct)
    {
        double? manualLat, manualLon;
        GeoLocation.Coordinate? cached;
        lock (_stateGate)
        {
            if (_where is not null && DateTime.UtcNow - _locatedAt < RelocateEvery)
                return _where;

            manualLat = _manualLatitude;
            manualLon = _manualLongitude;
            cached = _where;
        }

        var resolved = await GeoLocation.TryResolveAsync(manualLat, manualLon, ct);
        if (resolved is null) return cached;   // 解析失败时沿用旧坐标，总比什么都没有强

        var rounded = resolved.Value.Rounded();
        lock (_stateGate)
        {
            if (_disposed || !_running || ct.IsCancellationRequested) return null;
            _where = rounded;
            _locatedAt = DateTime.UtcNow;
            return _where;
        }
    }

    // ===== 降水 =====

    internal static DateTime ComputeRainEpisodeStart(DateTime now, bool rainingNow, DateTime? previousAnnounced)
    {
        if (rainingNow && previousAnnounced is { } prev)
            return prev;

        return rainingNow
            ? new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Kind)
            : now;
    }

    /// <param name="announce">
    /// false = 只更新数据不播报。有气象预警时就是这样 —— 见 <see cref="TickAsync"/>。
    /// </param>
    private async Task CheckRainAsync(HttpClient http, GeoLocation.Coordinate here, bool announce, CancellationToken ct)
    {
        var url =
            $"https://api.open-meteo.com/v1/forecast?latitude={Fmt(here.Latitude)}"
            + $"&longitude={Fmt(here.Longitude)}"
            + "&minutely_15=precipitation,precipitation_probability"
            + "&current=temperature_2m,apparent_temperature,weather_code"
            + "&hourly=temperature_2m&forecast_hours=12"
            + $"&forecast_minutely_15={ForecastSlots}&timezone=GMT";

        var json = await http.GetStringAsync(url, ct);
        if (ct.IsCancellationRequested) return;

        var current = Weather.ParseCurrent(json);
        var hourlyTemps = Weather.ParseHourlyTemps(json);
        var slots = Weather.ParseMinutely(json);

        if (slots.Length == 0)
        {
            lock (_stateGate)
            {
                if (_running && !ct.IsCancellationRequested)
                {
                    DebugState = $"{here}/noforecast";
                    _lastIssue = WeatherIssue.Unavailable;
                    _lastIssueDetail = null;
                }
            }
            return;
        }

        var now = DateTime.UtcNow;
        var outlook = Weather.Read(slots, now);

        IslandActivity? activity = null;
        lock (_stateGate)
        {
            if (_disposed || !_running || ct.IsCancellationRequested) return;

            // 全部解析成功后再原子更新快照，避免温度与 _outlook/_outlookAt 失步
            _temperatureC = current.Temperature;
            _feelsC = current.FeelsLike;
            _weatherCode = current.Code;
            _hourlyTemps = hourlyTemps;
            _slots = slots;
            _outlook = outlook;
            _outlookAt = now;
            _lastIssue = current.Temperature is null ? WeatherIssue.Unavailable : WeatherIssue.None;
            _lastIssueDetail = null;

            // 不下雨：把去重标记清掉，下一场雨才报得出来。
            // 漏了这一步的表现是"第一场雨报了，之后再也不报" —— 而那要等到第二场雨
            // 才会暴露，几乎不可能在开发期发现
            if (outlook.StartsIn is null && !outlook.RainingNow)
            {
                _announcedRain = null;
                DebugState = $"{here}/dry/{slots.Length}slot";
                return;
            }

            // 这场雨的起点。正在下且同一场雨还在继续时沿用 _announcedRain，避免跨整点重复播报
            var startAt = outlook.RainingNow
                ? ComputeRainEpisodeStart(now, rainingNow: true, _announcedRain)
                : now + outlook.StartsIn!.Value;

            // 被预警压着时到此为止：数据已经记下（工具栏的天气视图要用），但不播报。
            //
            // **不能顺手把这场雨记进 _announcedRain** —— 那是"已经报过了"的意思。
            // 记了的话，预警撤销之后这场雨就再也报不出来了，
            // 而那要等到"预警结束但雨还在下"才会显形，几乎不可能在开发期撞见
            if (!announce)
            {
                DebugState = $"{here}/rain@{startAt.ToLocalTime():HH:mm}/muted";
                return;
            }

            // 与上次播报的是同一场吗？半小时内算同一场 —— 预报会小幅漂移，
            // 严格相等的话每次刷新都会被判成新的一场
            if (_announcedRain is { } last && Math.Abs((startAt - last).TotalMinutes) < 30)
            {
                DebugState = $"{here}/dedup@{last.ToLocalTime():HH:mm}";
                return;
            }

            _announcedRain = startAt;

            var (title, detail) = Weather.Describe(outlook);
            var (from, to) = Weather.HighlightRange(outlook);

            DebugState = $"{here}/rain@{startAt.ToLocalTime():HH:mm}/{outlook.PeakMm:F2}mm";

            activity = new IslandActivity
            {
                Id = $"weather:rain:{startAt.ToLocalTime():HHmm}",
                ProviderId = ProviderId,
                // High 而不是 Normal：媒体也是 Normal，同级时按谁更新得晚决定，
                // 而媒体开着歌词是每 110ms 推一次的 —— 降水提醒会被它瞬间挤掉。
                // 语义上也说得通：临时地，"要下雨了"确实比"正在播什么歌"重要。
                Priority = ActivityPriority.High,
                Glyph = "\uE753",       // 云 E753
                Title = title,
                Subtitle = WithTemp(_temperatureC, detail),
                Chart = outlook.Bars,
                ChartCaption = null,
                ChartFrom = from,
                ChartTo = to,
                AutoDismissAfter = RainDwell,
                WantsMainSlot = true,   // 三层信息塞不进 Split 小圆
            };
        }

        if (activity is null) return;

        bool canEmit;
        lock (_stateGate)
        {
            canEmit = !_disposed && _running && !ct.IsCancellationRequested;
        }
        if (canEmit) ActivityChanged?.Invoke(activity);
    }

    /// <summary>
    /// 主动查看天气时调用（保证永远返回有意义的活动，绝不静默返回 null）：
    /// 1. 有新鲜缓存数据时返回完整天气与逐时温度卡；
    /// 2. 未启用时返回隐私说明与一键前往天气设置的引导卡；
    /// 3. 已启用但仍在首次拉取 / 刷新中时返回加载中卡片并按节流触发刷新；
    /// 4. 定位权限受限 / 缺坐标 / 网络异常时返回可操作的引导卡。
    /// </summary>
    public IslandActivity Peek()
    {
        double? temp = null;
        double? feelsC = null;
        int? weatherCode = null;
        double[] hourlyTemps = [];
        PrecipSlot[] slots = [];
        RainOutlook? cachedOutlook = null;
        bool running;
        bool isFetching;
        WeatherIssue issue;
        string? issueDetail;
        bool kickRefresh = false;
        var nowUtc = DateTime.UtcNow;

        lock (_stateGate)
        {
            running = _running;
            isFetching = _isFetching;
            issue = _lastIssue;
            issueDetail = _lastIssueDetail;

            var hasFreshData = _temperatureC is { } t
                && nowUtc - _outlookAt <= TimeSpan.FromMinutes(30);

            if (hasFreshData)
            {
                temp = _temperatureC;
                feelsC = _feelsC;
                weatherCode = _weatherCode;
                hourlyTemps = _hourlyTemps;
                slots = _slots;
                cachedOutlook = _outlook;
            }
            else if (running && !_disposed && !isFetching && issue == WeatherIssue.None
                     && nowUtc - _lastAutoRefreshKickUtc >= TimeSpan.FromSeconds(30))
            {
                _lastAutoRefreshKickUtc = nowUtc;
                kickRefresh = true;
            }
        }

        if (kickRefresh)
        {
            try { _timer.Change(TimeSpan.Zero, RefreshEvery); } catch (ObjectDisposedException) { }
        }

        if (temp is not { } validTemp)
        {
            if (!running)
                return CreateDisabledPromptActivity();

            if (isFetching || kickRefresh)
                return BuildLoadingActivity();

            return issue switch
            {
                WeatherIssue.LocationRequired => BuildSetupRequiredActivity(issueDetail),
                WeatherIssue.Unavailable => BuildUnavailableActivity(issueDetail),
                _ => BuildLoadingActivity(),
            };
        }

        var outlook = slots.Length > 0
            ? Weather.Read(slots, nowUtc)
            : cachedOutlook;

        var desc = weatherCode is { } code ? Weather.DescribeCode(code) : Loc.Island.ViewWeather;
        var feels = Math.Round(feelsC ?? validTemp);

        var hasRain = outlook is { Bars.Length: > 0 } && (outlook.RainingNow || outlook.StartsIn is not null);
        var rainTitle = hasRain ? Weather.Describe(outlook!).Title : "";

        var subtitle = !hasRain
            ? Loc.Island.WeatherFeelsNoRain(feels)
            : Loc.Island.WeatherRainAndFeels(rainTitle, feels);

        var bars = BuildTempBars(hourlyTemps);

        return new IslandActivity
        {
            Id = "weather:peek",
            ProviderId = ProviderId,
            Priority = ActivityPriority.High,
            Glyph = "\uE753",
            Title = $"{Math.Round(validTemp)}° {desc}",
            Subtitle = subtitle,
            // 温度条：未来 12 小时逐时气温，归一化到 0.12–1（移除底部注释行，保持卡片紧凑清爽）
            Chart = bars.Length > 0 ? bars : null,
            ChartCaption = null,
            WantsMainSlot = true,

            // 没有 AutoDismissAfter：主动看的东西不该自己跑掉。
            // 它由工具栏钉住、指针离开岛体时解除
        };
    }

    /// <summary>向 <see cref="IslandView"/> 兼容的视图构建委托；现在恒返回非空活动。</summary>
    public IslandActivity? BuildPeek() => Peek();

    /// <summary>判断某条天气活动是否属于需要引导用户去「天气设置」的提示卡。</summary>
    public static bool IsSettingsPromptActivity(IslandActivity? activity)
        => activity?.Id is DisabledActivityId or SetupRequiredActivityId or UnavailableActivityId;

    /// <summary>天气未启用时的隐私提示卡：告知用户因隐私默认关闭，并允许一键打开天气设置。</summary>
    public static IslandActivity CreateDisabledPromptActivity() => new()
    {
        Id = DisabledActivityId,
        ProviderId = ProviderId,
        Priority = ActivityPriority.High,
        Glyph = "\uE753",
        Title = Loc.Pick("Weather is off", "天气尚未开启"),
        Subtitle = Loc.Pick("Enable Weather or set a city in Settings", "在设置中开启天气或手动填写城市坐标"),
        WantsMainSlot = true,
    };

    /// <summary>天气已开启但首次拉取 / 刷新尚未完成时的加载态卡片。</summary>
    public static IslandActivity BuildLoadingActivity() => new()
    {
        Id = LoadingActivityId,
        ProviderId = ProviderId,
        Priority = ActivityPriority.High,
        Glyph = "\uE753",
        Title = Loc.Pick("Updating weather...", "正在获取天气…"),
        Subtitle = Loc.Pick("Fetching local forecast", "正在获取本地天气与降水预报"),
        WantsMainSlot = true,
    };

    /// <summary>系统定位受限或未填写坐标时的设置引导卡片。</summary>
    public static IslandActivity BuildSetupRequiredActivity(string? detail = null) => new()
    {
        Id = SetupRequiredActivityId,
        ProviderId = ProviderId,
        Priority = ActivityPriority.High,
        Glyph = "\uE753",
        Title = Loc.Pick("Location unavailable", "未获取到定位"),
        Subtitle = string.IsNullOrWhiteSpace(detail)
            ? Loc.Pick("Enable location or enter coordinates in Settings", "请开启系统定位或在设置中手填坐标")
            : detail,
        WantsMainSlot = true,
    };

    /// <summary>网络不可达或预报服务暂不可用时的提示卡片。</summary>
    public static IslandActivity BuildUnavailableActivity(string? reason = null) => new()
    {
        Id = UnavailableActivityId,
        ProviderId = ProviderId,
        Priority = ActivityPriority.High,
        Glyph = "\uE753",
        Title = Loc.Pick("Weather unavailable", "暂无法获取天气"),
        Subtitle = string.IsNullOrWhiteSpace(reason)
            ? Loc.Pick("Check network or set coordinates in Settings", "请检查网络或在设置中手动填写坐标")
            : reason,
        WantsMainSlot = true,
    };

    /// <summary>
    /// 逐时气温 → 0–1 的柱高。
    ///
    /// 用窗口内的**最低温当底、最高温当顶**，而不是绝对温度：12 小时里只差 3℃ 的话，
    /// 按绝对值画出来几乎一样高，趋势就看不见了。温差极小时给 0.55，让整排站住而不是贴底。
    /// </summary>
    private static double[] BuildTempBars(double[] temps)
    {
        if (temps.Length < 2) return [];

        var min = temps.Min();
        var max = temps.Max();
        var span = max - min;

        var bars = new double[temps.Length];
        for (var i = 0; i < temps.Length; i++)
        {
            bars[i] = span < 0.5
                ? 0.55
                : 0.12 + (0.88 * (temps[i] - min) / span);
        }

        return bars;
    }

    // ===== 灾害预警（中国气象局，无需 API key）=====

    /// <summary>
    /// 拉全国预警，按行政区筛成本地的。
    ///
    /// 接口一次给全国 1300+ 条（约 380KB，实测 690ms）。分页拉要 35 次请求，
    /// 一次拉完反而更省 —— 何况这是 10 分钟一次的后台刷新。
    /// </summary>
    /// <returns>是否发出了预警活动。发了的话这一轮就不再发降水提醒。</returns>
    private async Task<bool> CheckAlertsAsync(HttpClient http, GeoLocation.Coordinate here, CancellationToken ct)
    {
        var region = await EnsureRegionAsync(http, here, ct);
        if (ct.IsCancellationRequested) return false;
        if (region is not { IsValid: true } where)
        {
            lock (_stateGate)
            {
                if (_running && !ct.IsCancellationRequested)
                    DebugAlertState = $"{here}/noregion/{GeoLocation.LastError}";
            }
            return false;
        }

        string json;
        try
        {
            json = await FetchNmcPageAsync(http, 1, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_stateGate)
            {
                if (_running && !ct.IsCancellationRequested)
                    DebugAlertState = $"{here}/alertfail/{ex.GetType().Name}";
            }
            return false;
        }

        var (page1Local, provinceWide) = ParseNmc(json, out var totalPages);
        var all = page1Local;
        var partialAlerts = false;
        if (totalPages > 1)
        {
            var combined = new List<WeatherAlert>(page1Local);
            var pagesToFetch = Math.Min(totalPages, MaxNmcPages);
            for (var p = 2; p <= pagesToFetch; p++)
            {
                if (ct.IsCancellationRequested) return false;
                try
                {
                    var pageJson = await FetchNmcPageAsync(http, p, ct);
                    var (more, _) = ParseNmc(pageJson, out _);
                    combined.AddRange(more);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    partialAlerts = true;
                    break;
                }
            }
            all = [.. combined];
        }

        if (all.Length == 0 && provinceWide.Length == 0)
        {
            lock (_stateGate)
            {
                if (_running && !ct.IsCancellationRequested)
                    DebugAlertState = $"{where}/noalert";
            }
            return false;
        }

        // 市县级要求「省名 + 本地名」都命中；省级只要省名命中 —— 那种确实覆盖本地。
        // 只按省筛的话会报出几百公里外的预警：示例省内同日往往有十余条预警
        // 落在省内其它地级市
        // 预警时间是北京时间；IsStale 会把它钉到 UTC+8 再比，这里给绝对时刻即可
        var now = DateTimeOffset.UtcNow;
        var mine = Weather.MatchAlerts(all, where, now)
            .Concat(Weather.MatchAlerts(provinceWide, where, now, provinceWide: true))
            .ToArray();

        // 本轮新出现的（没播报过的）及集合更新，全部在锁内原子完成
        WeatherAlert[] fresh;
        lock (_stateGate)
        {
            if (_disposed || !_running || ct.IsCancellationRequested) return false;

            var changed = ApplyAlertDeduplication(_announcedAlerts, mine, partialAlerts, out fresh);
            if (changed) SaveAnnouncedAlertsLocked();

            if (fresh.Length == 0)
            {
                DebugAlertState = $"{where}/{mine.Length}alert(dedup)/{all.Length}nation";
                return false;
            }
        }

        // **只播报最严重的那一条**。同时挂多条预警是常事（如单一县市同时挂 4 条），
        // 逐条弹要占掉一百多秒，而其中最重的那条才是真正要人看到的。
        // 何况一个 Provider 同时只能有一个活动，逐条发也只有最后一条留得下。
        var top = fresh.OrderByDescending(a => Weather.AlertSeverity(a.Title))
                       .ThenByDescending(a => Weather.ParseIssueTimeOrMin(a.IssueTime))
                       .First();

        var (kind, _) = Weather.SplitAlertTitle(top.Title);
        var severe = Weather.IsSevere(top.Title);

        var activity = new IslandActivity
        {
            Id = $"weather:alert:{top.Id}",
            ProviderId = ProviderId,
            Priority = ActivityPriority.Critical,
            Glyph = "\uE7BA",   // 警告三角 E7BA
            Title = kind,
            Subtitle = Shorten(top.Title),
            // 红/橙停留更久 —— 后果更重，值得多占一会儿。
            // 级别的差异体现在这里，不在优先级上（优先级一律 Critical）
            AutoDismissAfter = severe ? SevereAlertDwell : AlertDwell,
            WantsMainSlot = true,
        };

        bool canEmit;
        lock (_stateGate)
        {
            canEmit = !_disposed && _running && !ct.IsCancellationRequested;
            if (canEmit)
            {
                DebugAlertState = fresh.Length > 1
                    ? $"{where}/alert:{kind}(+{fresh.Length - 1})/{mine.Length}in{all.Length}"
                    : $"{where}/alert:{kind}/{mine.Length}in{all.Length}";
            }
        }

        if (!canEmit) return false;
        ActivityChanged?.Invoke(activity);
        return true;
    }

    private static async Task<string> FetchNmcPageAsync(HttpClient http, int pageNo, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, NmcAlarmPageUrl(pageNo));

        // 这四个头缺一不可，尤其 Referer —— 缺了大概率被拒
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        request.Headers.TryAddWithoutValidation("Referer", NmcBaseUrl + "/");
        request.Headers.TryAddWithoutValidation("Accept", "application/json,text/plain,*/*");
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");

        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    /// <summary>
    /// 解析 nmc.cn 的响应。市县级在 <c>data.page.list</c>，省级单独在
    /// <c>data.provinceAlarms</c> —— 两组的筛选规则不同，所以分开返回。
    /// </summary>
    internal static (WeatherAlert[] Local, WeatherAlert[] Province) ParseNmc(string json)
        => ParseNmc(json, out _);

    internal static (WeatherAlert[] Local, WeatherAlert[] Province) ParseNmc(string json, out int totalPages)
    {
        totalPages = 1;
        if (string.IsNullOrWhiteSpace(json)) return ([], []);

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return ([], []);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
            {
                return ([], []);
            }

            WeatherAlert[] list = [];
            if (data.TryGetProperty("page", out var page)
                && page.ValueKind == JsonValueKind.Object)
            {
                if (page.TryGetProperty("totalPage", out var tp)
                    && tp.ValueKind == JsonValueKind.Number
                    && tp.TryGetInt32(out var parsedPages)
                    && parsedPages > 1)
                {
                    totalPages = parsedPages;
                }

                if (page.TryGetProperty("list", out var items))
                    list = ReadAlerts(items);
            }

            var province = data.TryGetProperty("provinceAlarms", out var pa)
                ? ReadAlerts(pa)
                : [];

            return (list, province);
        }
        catch
        {
            // 拿不到预警不该让整个 Provider 崩掉，降水提醒还得继续工作
            return ([], []);
        }

        static WeatherAlert[] ReadAlerts(JsonElement array)
        {
            if (array.ValueKind != JsonValueKind.Array) return [];

            var result = new List<WeatherAlert>(array.GetArrayLength());

            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                var id = item.TryGetProperty("alertid", out var a) && a.ValueKind == JsonValueKind.String
                    ? a.GetString() : null;
                var title = item.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() : null;
                var time = item.TryGetProperty("issuetime", out var i) && i.ValueKind == JsonValueKind.String
                    ? i.GetString() : null;

                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title)) continue;

                result.Add(new WeatherAlert(id, title, time ?? ""));
            }

            return [.. result];
        }
    }

    /// <summary>
    /// 当前行政区。手填优先；否则反查一次并缓存 —— 位置本来就 6 小时才重解析一次。
    /// </summary>
    private async Task<Region?> EnsureRegionAsync(HttpClient http, GeoLocation.Coordinate here, CancellationToken ct)
    {
        string? manualRegion;
        Region? cached;
        lock (_stateGate)
        {
            manualRegion = _manualRegion;
            cached = _region;
            if (string.IsNullOrWhiteSpace(manualRegion)
                && cached is { IsValid: true }
                && DateTime.UtcNow - _regionAt < RelocateEvery)
            {
                return cached;
            }
        }

        if (!string.IsNullOrWhiteSpace(manualRegion))
        {
            var parsed = Weather.ParseRegionText(manualRegion);
            if (parsed is not null) return parsed;
        }

        var resolved = await GeoLocation.TryResolveRegionAsync(http, here, ct);
        if (resolved is null) return cached;   // 反查失败时沿用旧值，总比没有强

        lock (_stateGate)
        {
            if (_disposed || !_running || ct.IsCancellationRequested) return null;
            _region = resolved;
            _regionAt = DateTime.UtcNow;
            return _region;
        }
    }

    /// <summary>
    /// 预警标题整条太长（「辽宁省沈阳市气象台发布暴雨黄色预警信号」），
    /// 副标题只放发布单位那一半，类型与级别已经在标题里了。
    /// </summary>
    private static string? Shorten(string title)
    {
        var (_, where) = Weather.SplitAlertTitle(title);
        if (string.IsNullOrWhiteSpace(where)) return null;

        return where.Length > 22 ? where[..22] + "…" : where;
    }

    /// <summary>坐标格式化。必须用不变文化 —— 中文环境下小数点仍是 '.'，但别赌这个。</summary>
    private static string Fmt(double value) => value.ToString("F2", CultureInfo.InvariantCulture);
}
