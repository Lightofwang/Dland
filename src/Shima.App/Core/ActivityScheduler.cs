using Shima.Contracts;

namespace Shima.Core;

/// <summary>
/// 活动仲裁器：决定此刻哪个活动占据岛体。
/// 逻辑刻意保持为纯粹的"输入 → 输出"，方便后续补单元测试。
/// </summary>
public sealed class ActivityScheduler : IDisposable
{
    internal const long EqualWeightSwitchCooldownMs = 2_500L;

    private readonly Func<long> _clockMs;
    private readonly List<IIslandProvider> _providers = [];
    private readonly Dictionary<IIslandProvider, Action<IslandActivity?>> _subscriptions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, IslandActivity> _current = [];
    private readonly Dictionary<string, long> _updateOrder = [];

    /// <summary>瞬时活动的自动撤下计时器，每个 Provider 至多一个。</summary>
    private readonly Dictionary<string, Timer> _dismissTimers = [];

    /// <summary>
    /// 每个 Provider 当前有效的撤下"代号"。Timer.Change / Dispose 都取消不了**已经在跑**的回调，
    /// 所以回调在锁内核对代号：不是最新那一代就说明期间又发过新活动（或已取消），直接作废。
    /// 代号取自全局递增序列，条目被移除后再建也不会和旧回调撞号。
    /// </summary>
    private readonly Dictionary<string, long> _dismissGeneration = [];
    private long _dismissGenerationSeq;

    private long _sequence;

    /// <summary>当前非钉住主位在位者及其登台时刻（单调毫秒），用于同级切换防抖。</summary>
    private string? _mainWinnerProviderId;
    private long _mainWinnerSinceMs;

    private volatile ActivitySet _winner = ActivitySet.Empty;
    private volatile bool _stopped;

    /// <summary>被钉住的 Provider Id。非 null 时压过正常仲裁。</summary>
    private string? _pinnedProvider;

    /// <summary>主动查看时现合成的那条活动。有它就用它 —— 它才是"用户问的问题"的答案。</summary>
    private IslandActivity? _pinnedPeek;

    /// <summary>当前占据岛体的活动发生变化。可能在后台线程触发，UI 侧需自行 marshal。</summary>
    public event Action<ActivitySet>? WinnerChanged;

    public ActivityScheduler() : this(null) { }

    internal ActivityScheduler(Func<long>? clockMs)
    {
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    public void Register(IIslandProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        Action<IslandActivity?>? handler = null;
        handler = activity => UpdateActivity(provider.Id, activity, unpinIfMatched: false,
            sender: provider, subscription: handler);
        lock (_current)
        {
            if (_stopped || _subscriptions.ContainsKey(provider)) return;
            _providers.Add(provider);
            _subscriptions[provider] = handler;
        }

        provider.ActivityChanged += handler;
        // Registration may have raced Unregister or shutdown while invoking the event accessor.
        lock (_current)
        {
            if (_subscriptions.TryGetValue(provider, out var live) && ReferenceEquals(live, handler)) return;
        }
        provider.ActivityChanged -= handler;
    }

    /// <summary>
    /// 注销一个 Provider：解除事件订阅、移除列表、清理其残留活动与自动撤下计时器；
    /// 若当前正钉住该 Provider 则解除钉住，并重新仲裁通知 UI。
    /// </summary>
    public bool Unregister(IIslandProvider provider)
    {
        if (provider is null) return false;

        Action<IslandActivity?>? handler;
        bool notify = false;
        ActivitySet toNotify = ActivitySet.Empty;

        lock (_current)
        {
            if (!_subscriptions.Remove(provider, out handler))
                return false;

            _providers.Remove(provider);

            var providerId = provider.Id;
            var stillHasSameId = false;
            for (var i = 0; i < _providers.Count; i++)
            {
                if (string.Equals(_providers[i].Id, providerId, StringComparison.Ordinal))
                {
                    stillHasSameId = true;
                    break;
                }
            }

            if (!stillHasSameId)
            {
                _current.Remove(providerId);
                _updateOrder.Remove(providerId);
                if (string.Equals(_mainWinnerProviderId, providerId, StringComparison.Ordinal))
                    _mainWinnerProviderId = null;
                if (_dismissTimers.Remove(providerId, out var stale))
                    stale.Dispose();
                _dismissGeneration.Remove(providerId);

                if (_pinnedProvider == providerId)
                {
                    _pinnedProvider = null;
                    _pinnedPeek = null;
                }

                if (!_stopped)
                {
                    var next = Arbitrate();
                    if (!IsSameVisual(_winner.Resident, next.Resident)
                        || !IsSameVisual(_winner.Transient, next.Transient))
                    {
                        toNotify = _winner = next;
                        notify = true;
                    }
                    else
                    {
                        _winner = next;
                    }
                }
            }
        }

        provider.ActivityChanged -= handler;

        if (notify && !_stopped)
            WinnerChanged?.Invoke(toNotify);

        return true;
    }

    /// <param name="shouldStart">
    /// 按 Provider Id 决定是否启动；null 表示全部启动。
    /// 用于让被用户关掉的 Provider 压根不要启动，而不是"启动完再停一遍"。
    /// </param>
    public Task StartAllAsync(Func<string, bool>? shouldStart = null)
    {
        IIslandProvider[] snapshot;
        lock (_current)
        {
            if (_stopped) return Task.CompletedTask;
            snapshot = [.. _providers];
        }

        var tasks = new List<Task>(snapshot.Length);
        foreach (var provider in snapshot)
        {
            if (shouldStart is not null && !shouldStart(provider.Id)) continue;
            tasks.Add(StartOneSafeAsync(provider));
        }

        return tasks.Count == 0 ? Task.CompletedTask : Task.WhenAll(tasks);
    }

    private static async Task StartOneSafeAsync(IIslandProvider provider)
    {
        try
        {
            await provider.StartAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[scheduler] {provider.Id} 启动失败: {ex.Message}");
        }
    }

    public void StopAll()
    {
        KeyValuePair<IIslandProvider, Action<IslandActivity?>>[] subsSnapshot;
        IIslandProvider[] providersSnapshot;
        lock (_current)
        {
            if (_stopped) return;
            _stopped = true;
            foreach (var timer in _dismissTimers.Values) timer.Dispose();
            _dismissTimers.Clear();
            _dismissGeneration.Clear();
            subsSnapshot = [.. _subscriptions];
            providersSnapshot = [.. _providers];
            _subscriptions.Clear();
            _providers.Clear();
        }

        foreach (var (provider, handler) in subsSnapshot)
        {
            try { provider.ActivityChanged -= handler; } catch { /* 退出路径不抛异常 */ }
        }

        foreach (var provider in providersSnapshot)
        {
            try { provider.Stop(); } catch { /* 退出路径不抛异常 */ }
        }
    }

    public void Dispose() => StopAll();

    /// <summary>
    /// 手动撤下某个 Provider 的活动。运行时禁用 Provider 时用 ——
    /// <c>Stop()</c> 只是让它不再发新活动，已经在显示的那条还得单独清掉。
    /// </summary>
    public void Clear(string providerId) => UpdateActivity(providerId, null, unpinIfMatched: true);



    /// <summary>自动撤下计时器到期。<paramref name="generation"/> 不是当前代号时作废。</summary>
    private void OnDismissTimer(string providerId, long generation)
        => UpdateActivity(providerId, null, unpinIfMatched: false, dismissGeneration: generation);

    private void UpdateActivity(string providerId, IslandActivity? activity, bool unpinIfMatched, long? dismissGeneration = null,
        IIslandProvider? sender = null, Action<IslandActivity?>? subscription = null)
    {
        // 只在**明显等了**才记。媒体开着歌词每 110ms 推一次，
        // 每次都记会把日志刷成噪音，而锁竞争恰恰是卡死最经典的诱因 ——
        // 平时 0ms，一旦有人长时间持锁这里就会跳出来
        var wait = System.Diagnostics.Stopwatch.StartNew();
        ActivitySet toNotify;

        lock (_current)
        {
            if (_stopped) return;

            if (sender is not null && (!_subscriptions.TryGetValue(sender, out var live)
                || !ReferenceEquals(live, subscription))) return;
            if (wait.ElapsedMilliseconds >= 40)
                Diag.Log($"sched: {providerId} 等 _current 锁 {wait.ElapsedMilliseconds}ms");

            // 过期的撤下回调：等锁期间该 Provider 又发了新活动（续期 / 取消），不能把新活动清掉
            if (dismissGeneration is { } gen
                && (!_dismissGeneration.TryGetValue(providerId, out var currentGen) || currentGen != gen))
            {
                return;
            }

            if (activity is null)
            {
                _current.Remove(providerId);
                _updateOrder.Remove(providerId);
                if (string.Equals(_mainWinnerProviderId, providerId, StringComparison.Ordinal))
                    _mainWinnerProviderId = null;
                if (unpinIfMatched && _pinnedProvider == providerId)
                {
                    _pinnedProvider = null;
                    _pinnedPeek = null;
                }
            }
            else
            {
                // 把"画面内容更新"与"争夺主位顺序"解耦：
                // 主位活动仅在真正状态跃迁（新上线、新事件 Id、显式声明、或权重升级）时刷新序号；
                // 歌词换行、倒计时走字、余量微调、封面晚到等常规刷新绝不刷新顺序号，防止同级互抢乒乓。
                var existed = _current.TryGetValue(providerId, out var prev);
                var wantsMain = activity.AutoDismissAfter is null || activity.WantsMainSlot;
                var shouldRefreshOrder = wantsMain
                    ? (!existed
                        || !(prev!.AutoDismissAfter is null || prev.WantsMainSlot)
                        || !string.Equals(prev.Id, activity.Id, StringComparison.Ordinal)
                        || activity.ReassertMainSlot
                        || IslandSlotWeights.ResolveMainWeight(activity) > IslandSlotWeights.ResolveMainWeight(prev))
                    : (!existed || !IsSameVisual(prev, activity));

                _current[providerId] = activity;
                if (shouldRefreshOrder) _updateOrder[providerId] = ++_sequence;
            }

            ScheduleDismiss(providerId, activity?.AutoDismissAfter);

            var next = Arbitrate();

            // 只有"实质变化"才通知 UI，否则进度每 500ms 刷新会导致无谓的视觉抖动
            if (IsSameVisual(_winner.Resident, next.Resident)
                && IsSameVisual(_winner.Transient, next.Transient))
            {
                _winner = next;   // 仍要更新引用，保证进度值是最新的
                return;
            }

            toNotify = _winner = next;
        }

        if (_stopped) return;
        WinnerChanged?.Invoke(toNotify);
    }

    /// <summary>
    /// 安排（或续期、或取消）某个 Provider 的自动撤下。调用方必须已持有 _current 锁。
    ///
    /// 续期语义：连续调音量会连着发好几次活动，只有最后一次的计时器有效 ——
    /// 旧计时器被释放，即便它的回调已经在跑，也会因代号不符被作废，不会撤掉还在显示的活动。
    /// </summary>
    private void ScheduleDismiss(string providerId, TimeSpan? ttl)
    {
        // 无论续期、新建还是取消，都换一代：已在途的旧回调一律作废
        if (_dismissTimers.Remove(providerId, out var stale)) stale.Dispose();

        if (ttl is not { } delay)
        {
            _dismissGeneration.Remove(providerId);
            return;
        }

        // 每一代一个新计时器，回调捕获自己的代号。
        // （原来复用同一个 Timer 再 Change，回调无法区分自己属于哪一次续期）
        var generation = ++_dismissGenerationSeq;
        _dismissGeneration[providerId] = generation;
        _dismissTimers[providerId] = new Timer(
            _ => OnDismissTimer(providerId, generation),
            null,
            delay,
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// 常驻与瞬时各选一个赢家，两者都有则并列（Split）。
    ///
    /// 常驻一路刻意**排除 Low 优先级**（也就是兜底时钟）：时钟和"刚插上充电器"
    /// 并列显示没有意义，该让位就让位。所以只有真正的常驻活动（媒体）才配得上 Split。
    /// </summary>
    private ActivitySet Arbitrate()
    {
        // 钉住优先。瞬时那一路也一并压掉 —— 用户点开的是"给我看这个"，
        // 这时右边再滑出一个音量小圆只会分散注意
        if (_pinnedProvider is { } pinned)
        {
            var shown = _pinnedPeek ?? _current.GetValueOrDefault(pinned);
            if (shown is not null) return new ActivitySet(shown, null);
        }

        var nowMs = _clockMs();
        var stickyEligible = _mainWinnerProviderId is not null
            && nowMs >= _mainWinnerSinceMs
            && (nowMs - _mainWinnerSinceMs) < EqualWeightSwitchCooldownMs;

        IslandActivity? resident = null, transient = null;
        string? residentProviderId = null;
        long residentOrder = -1, transientOrder = -1;
        int residentWeight = int.MinValue;
        bool residentIsSticky = false;

        foreach (var (providerId, activity) in _current)
        {
            var order = _updateOrder.GetValueOrDefault(providerId);

            // 瞬时活动通常去右侧小圆，但**可以要求占主位**（WantsMainSlot）——
            // 降水提醒有标题、时长、柱状图三层信息，塞进 32px 的圆里等于没显示。
            // 这类活动照样带 AutoDismissAfter，几秒后自动撤下、主位还给媒体。
            var wantsMain = activity.AutoDismissAfter is null || activity.WantsMainSlot;

            if (wantsMain)
            {
                if (activity.Priority <= ActivityPriority.Low) continue;

                var weight = IslandSlotWeights.ResolveMainWeight(activity);
                var isSticky = stickyEligible
                    && string.Equals(providerId, _mainWinnerProviderId, StringComparison.Ordinal);

                if (BeatsMain(weight, isSticky, order, resident, residentWeight, residentIsSticky, residentOrder))
                {
                    resident = activity;
                    residentProviderId = providerId;
                    residentWeight = weight;
                    residentIsSticky = isSticky;
                    residentOrder = order;
                }
            }
            else if (Beats(activity, order, transient, transientOrder))
            {
                transient = activity;
                transientOrder = order;
            }
        }

        if (resident is not null)
        {
            if (!string.Equals(_mainWinnerProviderId, residentProviderId, StringComparison.Ordinal))
            {
                _mainWinnerProviderId = residentProviderId;
                _mainWinnerSinceMs = nowMs;
            }
        }
        else
        {
            // 一个常驻的都没有（只剩时钟）时清空主位在位计时，让时钟顶上主体位置
            _mainWinnerProviderId = null;
            resident = FallbackResident();
        }

        return new ActivitySet(resident, transient);
    }

    private static bool BeatsMain(
        int candidateWeight,
        bool candidateSticky,
        long candidateOrder,
        IslandActivity? best,
        int bestWeight,
        bool bestSticky,
        long bestOrder)
    {
        if (best is null) return true;
        if (candidateWeight != bestWeight) return candidateWeight > bestWeight;
        if (candidateSticky != bestSticky) return candidateSticky;
        return candidateOrder > bestOrder;
    }

    private static bool Beats(IslandActivity candidate, long order, IslandActivity? best, long bestOrder)
        => best is null
        || candidate.Priority > best.Priority
        || (candidate.Priority == best.Priority && order > bestOrder);

    /// <summary>兜底：优先级最低的那一路（时钟）。仅在没有任何正经常驻活动时启用。</summary>
    private IslandActivity? FallbackResident()
    {
        IslandActivity? best = null;
        long bestOrder = -1;

        foreach (var (providerId, activity) in _current)
        {
            if (activity.AutoDismissAfter is not null) continue;

            var order = _updateOrder.GetValueOrDefault(providerId);
            if (!Beats(activity, order, best, bestOrder)) continue;

            best = activity;
            bestOrder = order;
        }

        return best;
    }

    /// <summary>
    /// 判断两个活动在视觉上是否等价。进度条独立于此单独更新，
    /// 所以进度差异不算变化 —— 否则媒体每 500ms 一次刷新会不停重播内容转场。
    /// </summary>
    private static bool IsSameVisual(IslandActivity? a, IslandActivity? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        return a.Id == b.Id
            && a.Title == b.Title
            && a.Subtitle == b.Subtitle
            && a.Glyph == b.Glyph
            && a.AccentColor == b.AccentColor
            && a.HasTransportControls == b.HasTransportControls
            && a.IsPlaying == b.IsPlaying
            // 进度条有无跃迁（null <-> non-null）直接决定展开卡片高度、进度条与时间行可见性，
            // 切歌瞬间过滤旧时间轴后新曲时间轴落地时必须唤醒 UI；正常播放的数值步进仍保持静默防抖。
            && (a.Progress is not null) == (b.Progress is not null)
            && a.WantsMainSlot == b.WantsMainSlot
            // 歌词每几秒换一句，必须算进来 —— 不然"只有歌词变了"会被判成视觉无变化，
            // 更新压根传不到 UI，歌词就永远停在第一句
            && a.Lyric == b.Lyric
            // 第二行（译文）同样要算 —— 漏了的话"只有译文变了"会被判成视觉无变化，
            // 双行模式下译文就永远停在第一句
            && a.LyricSub == b.LyricSub
            && a.Cue == b.Cue
            && a.IsInstrumental == b.IsInstrumental
            && a.OpeningAfterInterlude == b.OpeningAfterInterlude
            // 暂停态在同一次玫瑰窗间奏内发生外部拖拽跳转时，需要推一次视觉更新重绘指针位置
            && (a.IsPlaying || b.IsPlaying || a.Cue?.End is null || b.Cue?.End is null
                || Math.Abs((a.LyricPosition - b.LyricPosition).TotalMilliseconds) < 100.0)
            && a.SongShowPhase == b.SongShowPhase
            && ReferenceEquals(a.Artwork, b.Artwork)
            // 柱状图按引用比。Provider 每次拉取都产生新数组，但它只在"值得提醒"时
            // 才发活动，所以这里不会造成无谓的重播
            && ReferenceEquals(a.Chart, b.Chart)
            && a.ChartCaption == b.ChartCaption
            && a.ChartFrom == b.ChartFrom
            && a.ChartTo == b.ChartTo;
    }

    /// <summary>
    /// 临时钉住某个 Provider 的活动，压过正常仲裁。<paramref name="providerId"/> 传 null 解除。
    ///
    /// 之所以钉 **Provider Id** 而不是钉一条具体活动：媒体正在播歌词时每 110ms 推一次，
    /// 钉死一条活动的话歌词会当场冻住。按 Id 查的是**实时**那条，钉住期间照常走字。
    ///
    /// <paramref name="peek"/> 是**主动查看时现合成**的那条活动，有它就优先用它。
    ///
    /// 顺序是 peek 优先、实时活动兜底，**不能反过来**：天气那一路的实时活动是
    /// 气象预警（它自己会弹出来），而用户点开天气想知道的是"雨几时到 / 几时停"——
    /// 那份降水预报不主动问就看不到。反过来的话，一挂预警天气视图就只剩预警，
    /// 而雷雨预警期间恰恰是最想看降水时间线的时候。
    ///
    /// 媒体、时钟这类没有合成器的传 null，于是用实时那条（歌词照常走字）。
    /// </summary>
    public void Pin(string? providerId, IslandActivity? peek = null)
    {
        // Pin 是**在 UI 线程上**拿这把锁的，而 Provider 们在后台线程上拿它。
        // UI 线程等一把后台线程持有的锁 —— 这是"右键就卡住"最可能的形状
        var wait = System.Diagnostics.Stopwatch.StartNew();
        Diag.Log($"sched: Pin({providerId ?? "null"}) 要锁");

        ActivitySet toNotify;
        lock (_current)
        {
            if (_stopped) return;
            Diag.Log($"sched: Pin 拿到锁，等了 {wait.ElapsedMilliseconds}ms");

            if (_pinnedProvider == providerId && ReferenceEquals(_pinnedPeek, peek)) return;

            _pinnedProvider = providerId;
            _pinnedPeek = peek;
            toNotify = _winner = Arbitrate();
        }

        if (_stopped) return;
        Diag.Log("sched: Pin 放锁，开始通知 UI");
        WinnerChanged?.Invoke(toNotify);
        Diag.Log("sched: Pin 通知完毕");
    }

    /// <summary>
    /// 若当前钉住的不是指定的 <paramref name="providerId"/>，则解除钉住并重新仲裁。
    /// </summary>
    public void ClearPinIfNot(string providerId)
    {
        ActivitySet toNotify;
        lock (_current)
        {
            if (_stopped) return;
            if (_pinnedProvider is null || string.Equals(_pinnedProvider, providerId, StringComparison.Ordinal))
                return;

            _pinnedProvider = null;
            _pinnedPeek = null;
            var next = Arbitrate();
            if (IsSameVisual(_winner.Resident, next.Resident)
                && IsSameVisual(_winner.Transient, next.Transient))
            {
                _winner = next;
                return;
            }

            toNotify = _winner = next;
        }

        if (_stopped) return;
        WinnerChanged?.Invoke(toNotify);
    }

    /// <summary>某个 Provider 此刻的活动，没有则 null。</summary>
    public IslandActivity? CurrentOf(string providerId)
    {
        lock (_current) return _current.GetValueOrDefault(providerId);
    }

    /// <summary>取当前主体活动的最新快照（含实时进度）。</summary>
    public IslandActivity? Peek()
    {
        lock (_current) return _winner.Main;
    }

    /// <summary>取当前的完整活动组合。</summary>
    public ActivitySet PeekSet()
    {
        lock (_current) return _winner;
    }
}
