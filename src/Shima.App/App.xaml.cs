using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Shima.Contracts;
using Shima.Core;
using Shima.Providers;
using Shima.Tray;

namespace Shima;

public partial class App : Application
{
    static App()
    {
        ShortcutIdentity.SetForProcess();
        Settings.SettingsWindow.EnsureHighFrameRateTimelines();
    }

    private const string MediaProviderId = "media";
    private const string AgySyncToolRepoUrl = "https://github.com/Miruku-H/shima-quota-sync";
    private const int AutoUpdateCheckDelayMs = 8_000;
    private const int PreviewUpdateCheckDelayMs = 1_500;

    private SingleInstanceGuard? _singleInstance;
    private IslandWindow? _island;
    private TrayIconHost? _tray;
    private ActivityScheduler? _scheduler;
    private ClockProvider? _clock;
    private MediaSessionProvider? _media;
    private Action? _mediaFresh;
    private Action<IslandActivity?>? _mediaActivity;
    private Action<LyricSourceKind>? _mediaLyricSource;
    private Action? _mediaTrackChanged;
    private bool _mediaStarted;
    private WeatherProvider? _weather;
    private PowerProvider? _power;
    private ClipboardProvider? _clipboard;
    private SideAlertsProvider? _sideAlerts;
    private AgyQuotaProvider? _agyQuota;
    private UsbDeviceProvider? _usb;
    private NetworkStatusProvider? _network;
    private AirPodsService? _airPods;
    private AirPodsEarDetectionProvider? _earDetection;
    private AudioDeviceService? _audioDevice;
    private PrivacyIndicatorService? _privacy;
    private AudioPulse? _audio;
    private ShelfStore? _shelf;
    private AppConfig? _config;
    private UpdateService? _updateService;
    private SettingsBridge? _bridge;
    private bool _isAutoStartLaunch;
    private bool _justUpdatedLaunch;
    private readonly CancellationTokenSource _shutdownCts = new();

    /// <summary>歌词偏移滑块的提交防抖（落盘 + 通知设置页），见 <see cref="ScheduleLyricOffsetCommit"/>。</summary>
    private DispatcherTimer? _lyricOffsetCommitTimer;
    private const int LyricOffsetCommitDebounceMs = 300;
    private DispatcherTimer? _audioIdleSuspendTimer;
    private const int AudioIdleSuspendDelaySeconds = 5;
    private bool _wantAudioPulseRunning;
    private readonly Lock _audioPulseSyncGate = new();
    private volatile bool _isExiting;
    private long? _firstFrameMs;
    private long? _fullInitMs;
    private bool _benchWritten;

    /// <summary>可运行时开关的 Provider，按 Id 索引。常驻的时钟与媒体不在其中。</summary>
    private readonly Dictionary<string, IIslandProvider> _toggleable = [];

    /// <summary>Provider 在托盘菜单里的显示名。</summary>
    private readonly Dictionary<string, string> _providerLabels = [];

    protected override void OnStartup(StartupEventArgs e)
    {
        var startupSw = Stopwatch.StartNew();
        base.OnStartup(e);

        // 诊断日志（SHIMA_DIAG=1 才开，见 tools/diag.ps1）。
        // 尽可能早 —— 卡死也可能发生在启动阶段
        Diag.Start();

        // 零脚本自动更新自替换（--apply-update）与暂存清理（--cleanup-update）：
        // 必须在单实例锁与任意 WPF 窗口之前处理，避免旧实例锁冲突或阻塞替换。
        if (UpdateService.TryHandleUpdateCliArgs(e.Args, out var updateExitCode))
        {
            Shutdown(updateExitCode);
            return;
        }

        // 卡住时 UI 线程自己写不了日志，只有别的线程能。看门狗补的就是这个缺口
        Diag.StartWatchdog(Dispatcher);

        DispatcherUnhandledException += (_, args) =>
        {
            Diag.Log($"!!! UI 未处理异常: {args.Exception}");
            Diag.WriteCrash("UI", args.Exception);

            // 非致命异常吞掉继续运行：一条坏数据不该让整个岛体退出。
            // 致命异常（内存耗尽、栈溢出、访问冲突、SEH）以及短时间内反复出错（崩溃循环）
            // 仍然放行让进程崩溃 —— 那种状态下硬撑只会变成"莫名其妙的卡住"，更难查
            if (!IsFatalException(args.Exception) && !IsUiCrashLoop())
            {
                args.Handled = true;
            }
            else
            {
                Diag.Log("!!! UI 异常为致命或进入崩溃循环，放行崩溃");
            }
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Diag.Log($"!!! 后台未处理异常: {args.ExceptionObject}");
            Diag.WriteCrash("AppDomain", args.ExceptionObject);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
            Diag.Log($"!!! 未观察的 Task 异常: {args.Exception}");

        if (!DesktopSession.ShouldAllowProcessStartup())
        {
            Diag.Log($"[startup] 检测到非交互主桌面 ({DesktopSession.GetCurrentDesktopName() ?? "?"})，退出以免后台幽灵锁死单实例。");
            Shutdown(0);
            return;
        }

        try
        {
            _singleInstance = SingleInstanceGuard.AcquireOrSignal();
            if (!_singleInstance.IsPrimaryInstance)
            {
                // 已唤醒后台运行中的主实例，本进程直接退出
                _singleInstance.Dispose();
                _singleInstance = null;
                Shutdown();
                return;
            }

            _singleInstance.StartListeningForAcceptance(() =>
            {
                if (_isExiting || Dispatcher.HasShutdownStarted || _island is null) return false;
                // 立即向 UI 线程高优派发唤醒并立刻 ACK，避免次实例阻塞等待完整布局/渲染
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                {
                    if (!_isExiting && !Dispatcher.HasShutdownStarted)
                        _island?.RevealFromActivation();
                });
                return true;
            });

            LegacyIdentity.ImportProfile();
            _isAutoStartLaunch = AutoStart.IsAutoStartLaunch(e.Args);
            var justUpdated = UpdateService.TryGetJustUpdatedFromVersion(e.Args, out _);
            InitializePrimaryInstance(startupSw, _isAutoStartLaunch, justUpdated);
        }
        catch (Exception ex)
        {
            Diag.Log($"!!! 启动失败: {ex}");
            var crashPath = Diag.WriteCrash("Startup", ex);
            _singleInstance?.Dispose();
            _singleInstance = null;

            try
            {
                MessageBox.Show(
                    Loc.App.StartupFailedMessage(ex.Message, crashPath),
                    Loc.App.StartupFailedTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch { }

            Shutdown(1);
        }
    }

    private const int UiCrashLoopMaxHandled = 5;
    private static readonly TimeSpan UiCrashLoopWindow = TimeSpan.FromSeconds(10);
    private readonly Queue<long> _handledUiExceptionTicks = new();

    internal static bool IsFatalException(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is OutOfMemoryException
                or InsufficientExecutionStackException
                or StackOverflowException
                or AccessViolationException
                or System.Runtime.InteropServices.SEHException
                or BadImageFormatException
                or InvalidProgramException)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>10 秒内吞掉超过 5 次即视为崩溃循环（只在 UI 线程调用）。</summary>
    private bool IsUiCrashLoop()
    {
        var now = Environment.TickCount64;
        var windowMs = (long)UiCrashLoopWindow.TotalMilliseconds;
        while (_handledUiExceptionTicks.Count > 0 && now - _handledUiExceptionTicks.Peek() > windowMs)
            _handledUiExceptionTicks.Dequeue();

        _handledUiExceptionTicks.Enqueue(now);
        return _handledUiExceptionTicks.Count > UiCrashLoopMaxHandled;
    }

    /// <summary>
    /// 第一阶段（同步极速首帧）：仅加载轻量配置、创建岛体窗口与兜底时钟并立即 Show()，
    /// 不在首帧前阻塞等待蓝牙 WinRT、WASAPI、WinForms GDI+ 托盘或中转站磁盘 I/O。
    /// </summary>
    private void InitializePrimaryInstance(Stopwatch startupSw, bool isAutoStartLaunch, bool justUpdatedLaunch = false)
    {
        _justUpdatedLaunch = justUpdatedLaunch;

        // 提前在后台预热最近播放存储（磁盘读取 + DPAPI 解密）与快捷方式迁移，绝不在首帧 Show() 前阻塞 UI 线程
        var recentStoreWarmup = Task.Run(() =>
        {
            try { _ = MediaSessionProvider.DefaultRecentStore; } catch { }
        });

        var config = AppConfig.Load();
        _config = config;

        // AGY 账号键改用带本机盐的 HMAC：必须在 AgyQuotaProvider 开始解析之前设置
        AgyQuotaParser.SetAccountKeySalt(config.GetAgyAccountKeySaltBytes());

        var island = new IslandWindow
        {
            // 必须在 SourceInitialized 之前设好 —— 热键就是在那里注册的
            PreferredExpandHotkey = config.ExpandHotkey,
            PreferredDotHotkey = config.DotHotkey,
        };
        _island = island;
        island.VisualSuspensionChanged += OnVisualSuspensionChanged;
        island.AudioDemandChanged += OnAudioDemandChanged;
        island.DesktopSuspensionChanged += Settings.SettingsWindowHost.SetDesktopSuspended;

        island.OnPrevious = () => _media?.SkipPreviousAsync() ?? Task.CompletedTask;
        island.OnTogglePlay = () => _media?.TogglePlayPauseAsync() ?? Task.CompletedTask;
        island.OnNext = () => _media?.SkipNextAsync() ?? Task.CompletedTask;
        island.DotModeChanged += enabled =>
        {
            if (_config is not null)
            {
                _config.DotMode = enabled;
                _config.Save();
            }
            _bridge?.NotifyChanged();
        };
        island.ManuallyHiddenChanged += _ => _bridge?.NotifyChanged();

        var scheduler = new ActivityScheduler();
        var clock = new ClockProvider();
        _scheduler = scheduler;
        _clock = clock;
        scheduler.Register(clock);
        island.BindScheduler(scheduler);
        island.BindClock(clock);
        island.SetSurfaceThemeMode(config.SurfaceTheme);
        island.SetMonitorTarget(config.MonitorTarget, config.TargetMonitorDeviceName);
        island.SetIslandScalePreset(config.IslandScale);
        island.SetFullscreenBehavior(config.FullscreenBehavior);
        island.SetBackgroundMusicOrbEnabled(config.BackgroundMusicOrbEnabled);
        island.OnOpenWeatherSettings = () =>
        {
            if (_bridge is { } b)
                Settings.SettingsWindowHost.Show(b, 3);
        };
        island.OnOpenAboutSettings = () =>
        {
            if (_bridge is { } b)
                Settings.SettingsWindowHost.Show(b, 5);
        };

        // 同步预热兜底时钟，让首帧即具备时间活动数据
        _ = clock.StartAsync();

        if (config.DotMode) island.SetDotMode(true);
        island.SetHoverAutoExpand(config.HoverAutoExpand);

        var deferredStarted = 0;
        void TriggerDeferred()
        {
            if (Interlocked.Exchange(ref deferredStarted, 1) != 0 || _isExiting) return;
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                () => InitializeDeferredServicesAsync(startupSw, recentStoreWarmup));
        }

        island.ContentRendered += (_, _) =>
        {
            var ms = startupSw.ElapsedMilliseconds;
            _firstFrameMs ??= ms;
            Diag.Log($"[startup] 首帧渲染完成: {ms}ms");
            TryWriteStartupBenchFile();
            TriggerDeferred();
        };

        island.Show();

        // 兜底：若极端无头环境未触发 ContentRendered，120ms 后同样启动后台挂载
        _ = Task.Delay(120, _shutdownCts.Token).ContinueWith(
            t => { if (!t.IsCanceled) TriggerDeferred(); },
            TaskScheduler.Default);

        var currentAppVersion = UpdateService.GetCurrentAppVersion();
        var previewWelcomeVer = Environment.GetEnvironmentVariable(UpdateService.PreviewWelcomeVersionEnvVar)?.Trim();
        var upgradedFromPrevious = !config.IsReadOnly
            && !string.IsNullOrWhiteSpace(config.LastLaunchedVersion)
            && UpdateService.IsNewerVersion(currentAppVersion, config.LastLaunchedVersion);

        // 只读会话（config.json 被占用读不到）拿到的是默认值，HasSeenWelcome 恒为 false —— 不能据此重放欢迎引导
        if (!config.HasSeenWelcome && !config.IsReadOnly)
        {
            config.HasSeenWelcome = true;
            config.LastLaunchedVersion = currentAppVersion;
            config.Save();
            island.PlayFirstLaunchWelcome();
        }
        else if (!string.IsNullOrWhiteSpace(previewWelcomeVer))
        {
            island.PlayVersionWelcomeAnimation(previewWelcomeVer);
        }
        else if (justUpdatedLaunch || upgradedFromPrevious)
        {
            if (!config.IsReadOnly)
            {
                config.LastLaunchedVersion = currentAppVersion;
                config.Save();
            }
            island.PlayVersionWelcomeAnimation(currentAppVersion);
        }
        else
        {
            if (!config.IsReadOnly && !string.Equals(config.LastLaunchedVersion, currentAppVersion, StringComparison.Ordinal))
            {
                config.LastLaunchedVersion = currentAppVersion;
                config.Save();
            }
            if (isAutoStartLaunch)
            {
                island.PlayBootGreeting(DateTime.Now);
            }
        }
    }

    /// <summary>
    /// 第二阶段（首帧渲染让位后分片异步挂载）：把磁盘 I/O、DPAPI 解密、CoreAudio COM、
    /// WinRT 蓝牙监听、注册表隐私扫描与节电对账全部卸载到后台线程，UI 接线按微片让出帧边界，
    /// 确保开机问候与岛体入场全程维持 120fps 零掉帧。
    /// </summary>
    private async void InitializeDeferredServicesAsync(Stopwatch startupSw, Task recentStoreWarmup)
    {
        try
        {
            await InitializeDeferredServicesCoreAsync(startupSw, recentStoreWarmup);
        }
        catch (Exception ex)
        {
            // 第二阶段跑在 Dispatcher 回调里，OnStartup 的 try/catch 罩不住它。
            // 这里不兜底的话，异常只会被 DispatcherUnhandledException 吞掉：岛体在、托盘没有，
            // 用户连退出的入口都找不到。
            Diag.Log($"!!! 后台服务挂载失败: {ex}");
            var crashPath = Diag.WriteCrash("StartupDeferred", ex);
            EnsureExitPathAfterDeferredFailure(ex, crashPath);
        }
    }

    /// <summary>
    /// 第二阶段失败后保证用户至少还有一条退出路径：
    /// 托盘已建好就照常运行（部分模块缺失）；桥已建好但托盘没起来就补建托盘；
    /// 都不行就弹错误框并退出，绝不留一个关不掉的岛体。
    /// </summary>
    private void EnsureExitPathAfterDeferredFailure(Exception error, string crashPath)
    {
        if (_isExiting || _tray is not null) return;

        if (_bridge is { } bridge)
        {
            try
            {
                _tray = new TrayIconHost(bridge);
                return;
            }
            catch (Exception trayEx)
            {
                Diag.Log($"!!! 兜底创建托盘失败: {trayEx}");
            }
        }

        try
        {
            MessageBox.Show(
                Loc.App.StartupFailedMessage(error.Message, crashPath),
                Loc.App.StartupFailedTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch { }

        Shutdown(1);
    }

    private async Task InitializeDeferredServicesCoreAsync(Stopwatch startupSw, Task recentStoreWarmup)
    {
        if (_isExiting || _island is not { } island || _scheduler is not { } scheduler || _config is not { } config)
            return;

        // 切片 1：等待后台完成 RecentMediaStore 磁盘+DPAPI 预热后再绑定媒体（0ms UI 阻塞）
        if (config.MediaEnabled)
        {
            await recentStoreWarmup;
            if (_isExiting) return;
            CreateAndBindMedia(config);
            _mediaStarted = true;
        }

        // 音频能量源：让频谱条随音乐律动。采集失败不影响其余功能；无音乐播放 5s 后自动挂起释放 WASAPI 环回
        var audio = new AudioPulse();
        _audio = audio;
        island.BindAudio(audio);
        _media?.BindAudioPulse(audio);
        if (config.MediaEnabled && config.PulseEnabled)
        {
            SetAudioPulsePowerState(true);
            ScheduleAudioPulseIdleSuspend();
        }

        await Dispatcher.Yield(DispatcherPriority.Background);
        if (_isExiting) return;

        // 切片 2：AirPods BLE / CoreAudio 输出枚举 / 隐私注册表扫描均卸载到后台线程池启动，不卡 UI 动画帧
        var airPods = new AirPodsService();
        _airPods = airPods;
        island.BindAirPodsService(airPods);
        airPods.LidOpenedOrConnected += status =>
            Dispatcher.InvokeAsync(() =>
            {
                if (!_isExiting && _config?.AirPodsEnabled == true)
                    _island?.HandleAirPodsStatusUpdate(status, isInitialConnection: !_island.IsVisualSuspended);
            });
        airPods.StatusChanged += status =>
            Dispatcher.InvokeAsync(() =>
            {
                if (!_isExiting && _config?.AirPodsEnabled == true)
                    _island?.HandleAirPodsStatusUpdate(status, isInitialConnection: false);
            });
        airPods.Disconnected += () =>
            Dispatcher.InvokeAsync(() =>
            {
                if (!_isExiting) _island?.HandleAirPodsDisconnected();
            });
        if (config.AirPodsEnabled)
        {
            _ = Task.Run(() =>
            {
                if (!_isExiting)
                {
                    try { airPods.Start(); }
                    catch (Exception ex) { Diag.Log($"[startup] AirPods 启动异常: {ex.Message}"); }
                }
            });
        }

        // 音频输出一键切换（扬声器 ↔ AirPods）与实时麦克风占用检测（零 NuGet CoreAudio）
        var audioDevice = new AudioDeviceService(airPods);
        _audioDevice = audioDevice;
        // 扬声器 ↔ 耳机切换时歌词偏移与自动设备延迟跟着换，并重查网易云 Opened 音频证据，通知已打开的设置页刷新状态行
        audioDevice.OutputChanged += state =>
        {
            _media?.NotifyAudioOutputChanged(state.CurrentId);
            Dispatcher.InvokeAsync(() =>
            {
                if (_isExiting) return;
                ApplyActiveLyricOffset();
                _bridge?.NotifyChanged();
            });
        };
        island.BindAudioDevice(audioDevice);
        _ = Task.Run(() =>
        {
            if (_isExiting) return;
            try
            {
                audioDevice.Start();
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (_isExiting) return;
                    ApplyActiveLyricOffset();
                    _bridge?.NotifyChanged();
                });
            }
            catch (Exception ex) { Diag.Log($"[startup] AudioDevice 启动异常: {ex.Message}"); }
        });

        // 独立右侧 Split 隐私指示气泡（摄像头 / 麦克风 / 位置，后台线程首轮注册表扫描，零 UI 卡顿）
        var privacy = new PrivacyIndicatorService(audioDevice);
        _privacy = privacy;
        island.BindPrivacyIndicator(privacy);
        _ = Task.Run(() =>
        {
            if (_isExiting) return;
            try { privacy.Start(); }
            catch (Exception ex) { Diag.Log($"[startup] Privacy 启动异常: {ex.Message}"); }
        });

        var privacyDemo = PrivacyIndicatorService.ParseDemoOverride(
            Environment.GetEnvironmentVariable("SHIMA_PRIVACY_DEMO"));
        if (privacyDemo is { } demoStatus)
        {
            if (demoStatus.AnyActive) island.SetDotMode(false);
            island.SetPrivacyDemoOverride(demoStatus);
        }

        // AirPods 入耳检测：摘下自动暂停、60 秒内重戴自动恢复（挂在第二阶段，不影响首帧）
        var earDetection = new AirPodsEarDetectionProvider(airPods, mediaProvider: () => _media, audioDevice: audioDevice)
        {
            Enabled = config.MediaEnabled && config.AirPodsEnabled && config.AirPodsEarDetection,
        };
        _earDetection = earDetection;
        scheduler.Register(earDetection);

        await Dispatcher.Yield(DispatcherPriority.Background);
        if (_isExiting) return;

        // 切片 3：电源 / 音量 / USB / 网络 / 剪贴板中转站（中转站磁盘解密与节电对账卸载后台）
        var power = new PowerProvider(airPods);
        _power = power;
        RegisterToggleable(power, Loc.ProviderLabel(power.Id, "Power"));
        if (power.PowerSaver is { } powerSaver)
        {
            // 开启节电前的原阈值与"由 Shima 开启"标记落盘：崩溃或被杀重启后可据此对账并安全恢复
            powerSaver.SeedPersistenceState(
                config.PowerSaverRestoreThreshold,
                config.PowerSaverEnabledByShima,
                config.PowerSaverAppliedThreshold, config.PowerSaverSchemeId);
            powerSaver.PersistState = ps => !_isExiting && !Dispatcher.HasShutdownStarted &&
                (Dispatcher.CheckAccess() ? PersistPowerSaverState(ps) : Dispatcher.Invoke(() => PersistPowerSaverState(ps)));
            _ = Task.Run(() =>
            {
                if (_isExiting) return;
                try
                {
                    _ = powerSaver.ReconcileStartupState();
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isExiting) HandleStartupPowerSaverManualRestoreNotice(power, island);
                    });
                }
                catch (Exception ex) { Diag.Log($"[startup] 节电对账异常: {ex.Message}"); }
            });
        }
        island.BindPower(power);
        island.BindPowerSaver(power);
        var volume = new VolumeProvider();
        RegisterToggleable(volume, Loc.ProviderLabel(volume.Id, "Volume"));

        var usb = new UsbDeviceProvider();
        _usb = usb;
        RegisterToggleable(usb, Loc.ProviderLabel(usb.Id, "USB Drives"));
        island.BindUsbDevice(usb);

        var network = new NetworkStatusProvider();
        _network = network;
        RegisterToggleable(network, Loc.ProviderLabel(network.Id, "Network"));

        // 剪贴板历史与文件中转站：只在本机，不联网（磁盘读取与 DPAPI 解密放到后台线程，零 UI 卡顿）
        var shelf = new ShelfStore();
        _shelf = shelf;
        shelf.SetRetention(
            config.EffectiveClipboardRetentionTtl,
            config.EffectiveFilesRetentionTtl);
        island.BindShelf(shelf);
        island.SetShelfDropEnabled(_config?.ShelfEnabled ?? true);
        _ = Task.Run(() =>
        {
            if (_isExiting) return;
            try { shelf.Load(); }
            catch (Exception ex) { Diag.Log($"[startup] ShelfStore 加载异常: {ex.Message}"); }
        });
        var clipboard = new ClipboardProvider(shelf);
        _clipboard = clipboard;
        RegisterToggleable(clipboard, Loc.ProviderLabel(clipboard.Id, "Clipboard & Screenshots"));

        await Dispatcher.Yield(DispatcherPriority.Background);
        if (_isExiting) return;

        // 切片 4：右侧快捷提示 / AGY 配额 / 天气 / 更新服务 / 桥接与托盘
        var sideAlerts = new SideAlertsProvider(power);
        _sideAlerts = sideAlerts;
        RegisterToggleable(sideAlerts, Loc.ProviderLabel(sideAlerts.Id, "Quick Status Popups"));
        island.BindSideAlerts(sideAlerts);

        // AGY 本地配额监控（纯只读本地缓存，0 网络 / 0 CDP / 0 凭据）
        var agyQuota = new AgyQuotaProvider();
        _agyQuota = agyQuota;
        // 解析器在 AgyQuotaProvider 的后台线程上调用：只读 AppConfig 的不可变别名快照，
        // 绝不碰 UI 线程会改动的那个字典
        agyQuota.SetAliasResolver(ResolveAgyAlias);
        agyQuota.SetHiddenAccountFilter(IsAgyAccountHidden);
        RegisterToggleable(agyQuota, Loc.ProviderLabel(agyQuota.Id, "AGY Quota"));
        island.BindAgyQuota(agyQuota);

        // 天气不进 _toggleable：它要定位 + 联网，属于该由用户显式开启的那一类，
        // 和其余"显示哪些事件"的开关不是一回事（那些默认全开）。
        // 它的开关是 WeatherEnabled，默认 false，和歌词一样兼作隐私开关。
        var weather = new WeatherProvider
        {
            ManualLatitude = config.Latitude,
            ManualLongitude = config.Longitude,
            ManualRegion = config.WeatherRegion,
        };
        _weather = weather;
        scheduler.Register(weather);

        var updateService = new UpdateService(
            config,
            requestShutdown: () => Dispatcher.BeginInvoke(() => Shutdown(0)),
            isAutoStartLaunch: _isAutoStartLaunch);
        updateService.SnapshotChanged += OnUpdateSnapshotChanged;
        _updateService = updateService;

        // 托盘与设置窗口共用这一个对象。两处各接一遍的话，加一个开关就得改两处，
        // 而漏改的那处不会有编译错误 —— 只会表现为"从一处改了、另一处没跟着变"
        var bridge = new SettingsBridge
        {
            Config = config,

            ToggleExpanded = () =>
            {
                if (_island is null) return;
                if (_island.IsManuallyHidden)
                {
                    _island.SetManuallyHidden(false);
                    return;
                }
                _island.ToggleExpanded();
            },
            Exit = Shutdown,
            ResetPosition = () => _island?.RevealFromActivation(),
            GetIslandHidden = () => _island?.IsManuallyHidden ?? false,
            SetIslandHidden = hidden =>
            {
                if (_island is { } isl) isl.SetManuallyHidden(hidden);
                else _bridge?.NotifyChanged();
            },
            OpenClipboardShelf = () => { if (IsEffectiveProviderEnabled("clipboard")) _island?.OpenShelf(ShelfMode.Clipboard); },
            OpenFilesShelf = () => { if (_config?.ShelfEnabled == true) _island?.OpenShelf(ShelfMode.Files); },

            SetMedia = SetMedia,
            SetAirPodsEnabled = SetAirPodsEnabled,
            SetShelfEnabled = SetShelfEnabled,
            SetClipboardRetention = mode => ChangeRetention(config, c => c.ClipboardRetention = mode),
            SetFilesRetention = mode => ChangeRetention(config, c => c.FilesRetention = mode),
            SetClipboardCustomRetentionMinutes = minutes => ChangeRetention(config, c =>
            {
                c.ClipboardCustomRetentionMinutes = AppConfig.ClampCustomRetentionMinutes(minutes);
                c.ClipboardRetention = ClipboardRetentionMode.Custom;
            }),
            SetFilesCustomRetentionMinutes = minutes => ChangeRetention(config, c =>
            {
                c.FilesCustomRetentionMinutes = AppConfig.ClampCustomRetentionMinutes(minutes);
                c.FilesRetention = FilesRetentionMode.Custom;
            }),
            SetLanguage = SetLanguage,
            IsProviderEnabled = IsEffectiveProviderEnabled,
            SetProviderEnabled = SetProviderEnabled,

            SetDotMode = enabled =>
            {
                _island?.SetDotMode(enabled);
                if (_config is not null)
                {
                    _config.DotMode = enabled;
                    _config.Save();
                }
                _bridge?.NotifyChanged();
            },

            SetHoverAutoExpand = enabled =>
            {
                _island?.SetHoverAutoExpand(enabled);
                if (_config is not null)
                {
                    _config.HoverAutoExpand = enabled;
                    _config.Save();
                }
                _bridge?.NotifyChanged();
            },

            SetPulse = enabled =>
            {
                if (_config is not null)
                {
                    _config.PulseEnabled = enabled;
                    _config.Save();
                }
                SyncAudioPulse();
                _bridge?.NotifyChanged();
            },

            SetAirPodsEarDetection = enabled =>
            {
                if (_config is not null)
                {
                    _config.AirPodsEarDetection = enabled;
                    _config.Save();
                }
                SyncEarDetection();
                _bridge?.NotifyChanged();
            },

            SetLyrics = enabled =>
            {
                if (_config is not null)
                {
                    _config.LyricsEnabled = enabled;
                    _config.Save();
                }
                if (_config?.MediaEnabled == true)
                {
                    if (_media is { } liveMedia)
                    {
                        liveMedia.SetLyricSources(_config.LyricsUseAmllTtml, _config.LyricsUseLrclib);
                        liveMedia.SetLyricsEnabled(enabled);
                        OnAudioDemandChanged();
                    }
                }
                _bridge?.NotifyChanged();
            },

            SetLyricsUseAmllTtml = enabled =>
            {
                if (_config is not null)
                {
                    _config.LyricsUseAmllTtml = enabled;
                    _config.Save();
                }
                if (_media is not null)
                    _media.LyricsUseAmllTtml = enabled;
                _bridge?.NotifyChanged();
            },

            SetLyricsUseLrclib = enabled =>
            {
                if (_config is not null)
                {
                    _config.LyricsUseLrclib = enabled;
                    _config.Save();
                }
                if (_media is not null)
                    _media.LyricsUseLrclib = enabled;
                _bridge?.NotifyChanged();
            },

            GetCurrentLyricSource = () =>
                _config is { MediaEnabled: true, LyricsEnabled: true }
                    ? (_media?.CurrentLyricSource ?? LyricSourceKind.None)
                    : LyricSourceKind.None,

            SetLyricTranslation = mode =>
            {
                if (_media is not null) _media.TranslationMode = mode;   // setter 会立刻重发，不用等下一句
                if (_config is not null)
                {
                    _config.LyricTranslation = mode;
                    _config.Save();
                }
                _bridge?.NotifyChanged();
            },

            SetLyricOffset = ms =>
            {
                // 滑块拖动时每个刻度都会进来。内存里的值（配置 + 媒体）立刻改，歌词实时跟着动；
                // 写盘与"通知设置页/托盘全量刷新"防抖到拖动停下 —— 逐刻度 NotifyChanged
                // 会让设置窗口每一格都整页重同步一遍。
                if (_config is not null) _config.LyricOffsetMs = ms;
                ApplyActiveLyricOffset();   // 立刻生效，不用等下一首
                ScheduleLyricOffsetCommit();
            },

            SetLyricOffsetHeadphone = ms =>
            {
                if (_config is not null) _config.LyricOffsetHeadphoneMs = ms;
                ApplyActiveLyricOffset();
                ScheduleLyricOffsetCommit();
            },
            FlushLyricOffset = () => FlushPendingLyricOffsetCommit(notifyBridge: false),
            SetLyricAutoLatencyEnabled = enabled =>
            {
                if (_config is not null)
                {
                    _config.LyricAutoLatencyEnabled = enabled;
                    _config.Save();
                }
                ApplyActiveLyricOffset();
                _bridge?.NotifyChanged();
            },
            GetCurrentAudioOutput = () => _audioDevice?.CurrentOutput,
            GetPipelineCalibrationDeltaMs = () => _media?.CurrentPipelineCalibrationDeltaMs ?? 0,
            GetCurrentTrackOffsetTarget = () => _media?.GetCurrentTrackOffsetTarget(),
            SetTrackLyricOffset = (trackKey, ms) =>
            {
                if (_config is not null && _config.SetTrackLyricOffsetMs(trackKey, ms))
                {
                    _media?.RefreshTrackLyricOffset();
                    ScheduleLyricOffsetCommit();
                }
            },
            ClearTrackLyricOffsets = () =>
            {
                if (_config is not null && _config.ClearTrackLyricOffsets() > 0)
                {
                    _config.Save();
                    _media?.RefreshTrackLyricOffset();
                    _bridge?.NotifyChanged();
                }
            },

            SetWeather = enabled =>
            {
                if (_config is not null)
                {
                    _config.WeatherEnabled = enabled;
                    _config.Save();
                }

                if (_weather is { } wx)
                {
                    if (enabled)
                    {
                        wx.StartAsync().SafeFireAndForget("Weather.Start");
                    }
                    else
                    {
                        wx.Stop();
                        // Stop 只是不再发新活动，正在显示的那条要单独撤掉
                        _scheduler?.Clear(wx.Id);
                    }
                }

                RebuildToolbarViews();
                _island?.RefreshPinnedWeatherPeek();
                _bridge?.NotifyChanged();
            },

            GetSurfaceTheme = () => _config?.SurfaceTheme ?? SurfaceThemeMode.Auto,
            SetSurfaceTheme = SetSurfaceTheme,
            GetAdaptiveLightSurface = () => _config?.AdaptiveLightSurface ?? true,
            SetAdaptiveLightSurface = enabled => SetSurfaceTheme(enabled ? SurfaceThemeMode.Auto : SurfaceThemeMode.Dark),

            GetAvailableMonitors = WindowCentering.EnumerateMonitors,
            GetMonitorTarget = () => _config?.MonitorTarget ?? MonitorTargetMode.Primary,
            SetMonitorTarget = mode =>
            {
                if (_config is not null)
                {
                    _config.MonitorTarget = mode;
                    _config.Save();
                }
                _island?.SetMonitorTarget(mode, _config?.TargetMonitorDeviceName);
                _bridge?.NotifyChanged();
            },
            GetTargetMonitorDeviceName = () => _config?.TargetMonitorDeviceName,
            SetTargetMonitorDeviceName = deviceName =>
            {
                var normalized = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName.Trim();
                if (_config is not null)
                {
                    _config.TargetMonitorDeviceName = normalized;
                    _config.Save();
                }
                _island?.SetMonitorTarget(_config?.MonitorTarget ?? MonitorTargetMode.Primary, normalized);
                _bridge?.NotifyChanged();
            },
            GetIslandScale = () => _config?.IslandScale ?? IslandScalePreset.Standard,
            SetIslandScale = preset =>
            {
                if (_config is not null)
                {
                    _config.IslandScale = preset;
                    _config.Save();
                }
                _island?.SetIslandScalePreset(preset);
                _bridge?.NotifyChanged();
            },
            GetFullscreenBehavior = () => _config?.FullscreenBehavior ?? FullscreenBehavior.AutoHide,
            SetFullscreenBehavior = behavior =>
            {
                if (_config is not null)
                {
                    _config.FullscreenBehavior = behavior;
                    _config.Save();
                }
                _island?.SetFullscreenBehavior(behavior);
                _bridge?.NotifyChanged();
            },
            GetIgnoreBrowserMedia = () => _config?.IgnoreBrowserMedia ?? false,
            SetIgnoreBrowserMedia = ignore =>
            {
                if (_config is not null)
                {
                    _config.IgnoreBrowserMedia = ignore;
                    _config.Save();
                }
                _media?.SetIgnoreBrowserMedia(ignore);
                _bridge?.NotifyChanged();
            },
            GetBackgroundMusicOrbEnabled = () => _config?.BackgroundMusicOrbEnabled ?? true,
            SetBackgroundMusicOrbEnabled = enabled =>
            {
                if (_config is not null)
                {
                    _config.BackgroundMusicOrbEnabled = enabled;
                    _config.Save();
                }
                _island?.SetBackgroundMusicOrbEnabled(enabled);
                _bridge?.NotifyChanged();
            },
            GetToolbarItems = BuildToolbarItemOptions,
            SetToolbarOrder = orderedIds =>
            {
                if (_config is not null)
                {
                    _config.SetToolbarOrder(orderedIds);
                    _config.Save();
                }
                RebuildToolbarViews();
                _bridge?.NotifyChanged();
            },
            SetToolbarItemVisible = (providerId, visible) =>
            {
                if (_config is not null && _config.SetToolbarItemVisible(providerId, visible))
                {
                    _config.Save();
                    RebuildToolbarViews();
                    _bridge?.NotifyChanged();
                }
            },
            ResetToolbarLayout = () =>
            {
                if (_config is not null)
                {
                    _config.ResetToolbarPreferences();
                    _config.Save();
                }
                RebuildToolbarViews();
                _bridge?.NotifyChanged();
            },
            GetLocalDataUsage = ComputeLocalDataUsage,
            ClearClipboardHistory = () => _ = ClearClipboardHistoryLive(),
            ClearFileShelf = () => _ = ClearFileShelfLive(),
            ClearRecentMediaHistory = () => _ = ClearRecentMediaHistoryLive(),
            TryClearClipboardHistory = ClearClipboardHistoryLive,
            TryClearFileShelf = ClearFileShelfLive,
            TryClearRecentMediaHistory = ClearRecentMediaHistoryLive,
            ExportConfig = ExportConfigToFile,
            ImportConfig = ImportConfigFromFile,

            TryResetSection = ResetSettingsSection,
            TryResetAll = ResetAllSettings,

            GetAgyQuotaConnected = () => _agyQuota?.CurrentSnapshot?.HasQuotaData == true,
            OpenAgySyncToolUrl = OpenAgySyncToolUrl,

            GetAgyAccountAliases = () => _agyQuota?.GetAccountAliasList() ?? [],
            GetAgyAccountItems = () => _agyQuota?.GetSettingsAccountItems() ?? [],
            SetAgyAccountAlias = (accountKey, rawAlias) =>
            {
                if (_config is not null && !string.IsNullOrWhiteSpace(accountKey))
                {
                    // 同时清掉旧版无盐哈希键下的同账号别名，避免它在查找回落时"复活"
                    AgyQuotaParser.TryGetLegacyAccountKey(accountKey, out var legacyKey);
                    _config.SetAgyAccountAlias(accountKey, rawAlias, legacyKey);
                    _config.Save();
                }

                _agyQuota?.NotifyAliasesChanged();
                _bridge?.NotifyChanged();
            },

            GetHiddenAgyAccountCount = () => _config?.HiddenAgyAccountCount ?? 0,
            HideAgyAccount = accountKey =>
            {
                if (_config is not null && !string.IsNullOrWhiteSpace(accountKey))
                {
                    AgyQuotaParser.TryGetLegacyAccountKey(accountKey, out var legacyKey);
                    _config.HideAgyAccount(accountKey, legacyKey);
                    _config.Save();
                }

                _agyQuota?.NotifyHiddenAccountsChanged();
                _bridge?.NotifyChanged();
            },
            UnhideAgyAccount = accountKey =>
            {
                if (_config is not null && !string.IsNullOrWhiteSpace(accountKey))
                {
                    AgyQuotaParser.TryGetLegacyAccountKey(accountKey, out var legacyKey);
                    _config.UnhideAgyAccount(accountKey, legacyKey);
                    _config.Save();
                }

                _agyQuota?.NotifyHiddenAccountsChanged();
                _bridge?.NotifyChanged();
            },
            RestoreHiddenAgyAccounts = () =>
            {
                if (_config is not null && _config.RestoreAllHiddenAgyAccounts() > 0)
                {
                    _config.Save();
                }

                _agyQuota?.NotifyHiddenAccountsChanged();
                _bridge?.NotifyChanged();
            },

            GetAutoCheckUpdates = () => _config?.AutoCheckUpdates ?? true,
            SetAutoCheckUpdates = enabled =>
            {
                if (_config is not null)
                {
                    _config.AutoCheckUpdates = enabled;
                    _config.Save();
                }
                _bridge?.NotifyChanged();
            },
            GetUpdateSnapshot = () => _updateService?.CurrentSnapshot
                ?? UpdateSnapshot.CreateIdle(UpdateService.GetCurrentAppVersion()),
            CheckForUpdatesAsync = ct => _updateService?.CheckForUpdatesAsync(force: true, ct)
                ?? Task.FromResult(UpdateSnapshot.CreateIdle(UpdateService.GetCurrentAppVersion())),
            DownloadAndApplyUpdateAsync = ct => _updateService?.DownloadAndApplyUpdateAsync(ct)
                ?? Task.FromResult(UpdateSnapshot.CreateIdle(UpdateService.GetCurrentAppVersion())),
            CancelUpdateDownload = () => _updateService?.CancelDownload(),
            SkipCurrentUpdate = () =>
            {
                _updateService?.SkipCurrentUpdate();
                _tray?.RefreshMenuState();
                _bridge?.NotifyChanged();
            },
            PreviewUpdateAnimation = () =>
            {
                var info = _updateService?.CurrentSnapshot.AvailableUpdate
                    ?? UpdateService.CreatePreviewUpdateInfo();
                _island?.PlayUpdateAvailableAnimation(info);
            },
            OpenReleasePage = () => _updateService?.OpenReleasePage(),
            OpenAboutSettings = () =>
            {
                if (_bridge is { } b)
                    Settings.SettingsWindowHost.Show(b, 5);
            },

            SetLocation = (lat, lon, region) =>
            {
                if (_config is not null)
                {
                    _config.Latitude = lat;
                    _config.Longitude = lon;
                    _config.WeatherRegion = region;
                    _config.Save();
                }

                // 位置换了要立刻重新定位，否则得等最长 6 小时的重定位周期
                if (_weather is { } wx)
                {
                    wx.ManualLatitude = lat;
                    wx.ManualLongitude = lon;
                    wx.ManualRegion = region;
                    wx.InvalidateLocation();
                }
                _island?.RefreshPinnedWeatherPeek();
                _bridge?.NotifyChanged();
            },

            HotkeyLabel = kind => kind == HotkeyKind.Expand
                ? _island?.ExpandHotkeyLabel
                : _island?.DotHotkeyLabel,

            SetHotkey = (kind, text) =>
            {
                var applied = _island?.TrySetHotkey(kind, text);
                _bridge?.NotifyChanged();
                return applied;
            },
            SubscribeHotkeyFired = handler => { if (_island is not null) _island.HotkeyFired += handler; },
            UnsubscribeHotkeyFired = handler => { if (_island is not null) _island.HotkeyFired -= handler; },

            SetAutoStart = AutoStart.Set,
            AutoStartEnabled = () => AutoStart.IsEnabled,

            SetStartMenu = StartMenu.Set,
            StartMenuRegistered = () => StartMenu.IsRegistered,

            OpenConfigFolder = OpenConfigFolder,
            Providers = BuildProviderToggles(),
        };
        _bridge = bridge;

        await Dispatcher.Yield(DispatcherPriority.Background);
        if (_isExiting) return;

        _tray = new TrayIconHost(bridge);

        // 岛体右键工具栏能切换的视图（按已启用模块动态组装，关闭模块立即隐藏入口）。
        var clockId = _clock?.Id ?? "clock";
        RebuildToolbarViews();

        // 调试入口：SHIMA_SHELF=clipboard|files 时直接把面板拉起来，
        // 省得为了看一眼布局每次都要右键点工具栏（自动化点击打不进 NOACTIVATE 窗口）。
        var shelfDemo = Environment.GetEnvironmentVariable("SHIMA_SHELF");
        if (!string.IsNullOrEmpty(shelfDemo))
        {
            try
            {
                _island?.OpenShelf(
                    shelfDemo.Equals("files", StringComparison.OrdinalIgnoreCase)
                        ? ShelfMode.Files
                        : ShelfMode.Clipboard);
            }
            catch (Exception ex)
            {
                Diag.Log($"!!! 打开中转面板失败: {ex}");
            }
        }

        // 调试入口：SHIMA_AIRPODS_DEMO=1 时启动 1 秒后注入一次模拟 AirPods 开盖广播
        var airPodsDemo = Environment.GetEnvironmentVariable("SHIMA_AIRPODS_DEMO");
        if (!string.IsNullOrEmpty(airPodsDemo))
        {
            var token = _shutdownCts.Token;
            _ = Task.Delay(1000, token).ContinueWith(t =>
            {
                if (t.IsCanceled || token.IsCancellationRequested || _isExiting) return;

                Dispatcher.InvokeAsync(() =>
                {
                    if (_isExiting || token.IsCancellationRequested || _airPods is null) return;
                    var demoBytes = Convert.FromHexString("071901142055887805000000000000000000000000000000000000");
                    _airPods.InjectAdvertisement(AppleBleParser.AppleCompanyId, demoBytes, -55);
                });
            }, TaskScheduler.Default);
        }

#if DEBUG
        // 开发用：SHIMA_SETTINGS=1 时启动就把设置窗口打开。
        // Win11 的托盘是 XAML 岛，脚本点不到那个菜单项（试过，读不到按钮矩形），
        // 而设置页的每一次改动都得看图确认 —— 没这个钩子就只能手点。
        if (Environment.GetEnvironmentVariable("SHIMA_SETTINGS") == "1")
        {
            Settings.SettingsWindowHost.Show(bridge);

            // 顺手置顶。外部脚本用 SetWindowPos(HWND_TOPMOST) 抢不过别的置顶窗口
            // （QQ、壁纸引擎之类），而每改一处外观都要截图确认 ——
            // 让它自己置顶比在外面反复争 z-order 可靠得多。仅开发钩子路径生效。
            foreach (Window w in Windows)
            {
                if (w is Settings.SettingsWindow) w.Topmost = true;
            }
        }
#endif

        // Provider 启动可能等待系统服务，不阻塞 UI 线程。
        // 被用户关掉的模块压根不启动；时钟已在第一阶段预热启动（且自身幂等），此处跳过避免重复调度。
        _ = scheduler.StartAllAsync(id =>
            id != clockId && (
                id == weather.Id ? config.WeatherEnabled
                : id == MediaProviderId ? config.MediaEnabled
                : id == earDetection.Id ? (config.MediaEnabled && config.AirPodsEnabled && config.AirPodsEarDetection)
                : !_toggleable.ContainsKey(id) || IsEffectiveProviderEnabled(id)));

        // 调试/验收入口：SHIMA_AGY_QUOTA_DEMO=1（演示快照）或 live（实时本机缓存）直接钉住并展开 AGY 额度卡
        var agyQuotaDemo = Environment.GetEnvironmentVariable("SHIMA_AGY_QUOTA_DEMO");
        if (!string.IsNullOrEmpty(agyQuotaDemo) && !agyQuotaDemo.Equals("0", StringComparison.OrdinalIgnoreCase))
        {
            var useLive = agyQuotaDemo.Equals("live", StringComparison.OrdinalIgnoreCase);
            _island?.ShowAgyQuotaDemo(useLive);
        }

        // 启动延迟更新检查：仅匿名读取静态版本清单（零遥测），开启自动检查或设置 SHIMA_PREVIEW_UPDATE 时触发
        var hasPreviewEnv = UpdateService.TryCreatePreviewUpdateFromEnvironment() is not null;
        if (config.AutoCheckUpdates || hasPreviewEnv)
        {
            ScheduleDeferredUpdateCheck(hasPreviewEnv ? PreviewUpdateCheckDelayMs : AutoUpdateCheckDelayMs, hasPreviewEnv);
        }

        // 启动早期后台清扫过期（>7 天）且不属于当前进程的更新暂存文件，不阻塞首帧
        _ = Task.Run(() => UpdateService.SweepStaleStagingFiles());

        // 仅在主实例首帧渲染后消费并提示上次更新故障（--just-updated 成功启动时静默清掉残留标记）
        HandleStartupUpdateFailureNotice(updateService, scheduler, island);

        // 自启命令行升级 + 开始菜单快捷方式迁移与状态缓存放到低优后台 STA 线程延迟执行，零 UI / 动画干扰
        _ = Task.Delay(800, _shutdownCts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || _isExiting) return;
            var bgSta = new Thread(() =>
            {
                try
                {
                    if (_isExiting) return;
                    AutoStart.UpgradeCommandLineIfNeeded();
                    StartMenu.MigrateLegacyLink();
                }
                catch { }
            })
            {
                IsBackground = true,
                Name = "Shima.ShellShortcuts",
            };
            bgSta.SetApartmentState(ApartmentState.STA);
            bgSta.Start();
        }, TaskScheduler.Default);

        var fullMs = startupSw.ElapsedMilliseconds;
        _fullInitMs = fullMs;
        Diag.Log($"[startup] 后台服务挂载完成: {fullMs}ms");
        TryWriteStartupBenchFile();
    }

    private void TryWriteStartupBenchFile()
    {
        if (_benchWritten || _firstFrameMs is not { } firstMs || _fullInitMs is not { } fullMs)
            return;

        _benchWritten = true;
        if (!_isExiting) UpdateService.ConfirmUpdateStartup(Environment.GetCommandLineArgs());
        var benchPath = Environment.GetEnvironmentVariable("SHIMA_STARTUP_BENCH_FILE");
        if (string.IsNullOrWhiteSpace(benchPath)) return;

        try
        {
            var dir = Path.GetDirectoryName(benchPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var tmp = benchPath + ".tmp";
            File.WriteAllText(tmp, $"firstFrameMs={firstMs}\nfullInitMs={fullMs}\n");
            File.Move(tmp, benchPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Diag.Log($"[startup] 写入启动基准文件失败: {ex.Message}");
        }
    }

    private void SyncMediaVisualSuspension(bool suspended)
    {
        _media?.SetVisualsSuspended(suspended);
        _audioIdleSuspendTimer?.Stop();
        SetAudioPulsePowerState(!suspended && _media?.CachedPlaybackActive == true);
    }

    private void OnAudioDemandChanged()
    {
        if (_isExiting || _audio is null) return;
        if (_media?.CachedPlaybackActive == true) SetAudioPulsePowerState(true);
    }

    internal static bool NeedsAudioCapture(bool enabled, bool suspended, bool main, bool background, bool calibrating)
        => enabled && !suspended && (main || background || calibrating);

    private void OnVisualSuspensionChanged(bool suspended)
    {
        if (_isExiting) return;
        SyncMediaVisualSuspension(suspended);
        if (suspended) return;

        // Enumerating CoreAudio endpoints can block. Reacquire independently of
        // STA rendering and allow OutputChanged to refresh the latency offset.
        if (_audioDevice is { } device)
            Task.Run(device.RefreshNow).SafeFireAndForget("AudioDevice.Resume");
        _agyQuota?.RequestRefresh();
    }

    private MediaSessionProvider CreateAndBindMedia(AppConfig config)
    {
        var media = new MediaSessionProvider
        {
            TranslationMode = config.LyricTranslation,
            LyricOffsetMs = ResolveActiveLyricOffset(config),
            OutputLatencyMs = ResolveActiveOutputLatency(config),
            TrackLyricOffsetResolver = key => _config?.GetTrackLyricOffsetMs(key) ?? 0,
        };
        media.SetIgnoreBrowserMedia(config.IgnoreBrowserMedia);
        media.SetLyricSources(config.LyricsUseAmllTtml, config.LyricsUseLrclib);
        if (config.LyricsEnabled) media.SetLyricsEnabled(true);
        if (_audio is { } existingAudio) media.BindAudioPulse(existingAudio);
        if (_audioDevice?.CurrentOutput.CurrentId is { Length: > 0 } initOutId)
            media.SetAudioOutputDeviceId(initOutId);
        media.PipelineCalibrationChanged += _ => Dispatcher.BeginInvoke(() =>
        {
            if (!_isExiting) _bridge?.NotifyChanged();
        });
        _mediaFresh = () => OnMediaFreshPlaybackStarted(media);
        _mediaActivity = activity => OnMediaActivityChangedForAudioPulse(media, activity);
        _mediaLyricSource = _ => OnMediaLyricSourceChanged(media);
        _mediaTrackChanged = () => OnMediaTrackChanged(media);
        media.FreshPlaybackStarted += _mediaFresh;
        media.ActivityChanged += _mediaActivity;
        media.LyricSourceChanged += _mediaLyricSource;
        media.CurrentTrackChanged += _mediaTrackChanged;
        _media = media;
        if (_island?.IsVisualSuspended == true) SyncMediaVisualSuspension(true);
        _scheduler?.Register(media);
        _island?.BindMedia(media);
        _island?.BindRecentMedia(media);
        return media;
    }

    private void OnMediaLyricSourceChanged(MediaSessionProvider sender)
    {
        if (_isExiting) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_isExiting || !ReferenceEquals(_media, sender)) return;
            _bridge?.NotifyChanged();
        });
    }

    private void OnMediaTrackChanged(MediaSessionProvider sender)
    {
        if (_isExiting) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_isExiting || !ReferenceEquals(_media, sender)) return;
            _bridge?.NotifyChanged();
        });
    }

    private void OnMediaFreshPlaybackStarted(MediaSessionProvider sender)
    {
        if (_isExiting) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_isExiting || !ReferenceEquals(_media, sender)) return;
            UpdateAudioPulseForPlayback(isPlaying: true);
            _island?.SwitchToMusicOnFreshPlayback();
        });
    }

    private void OnMediaActivityChangedForAudioPulse(MediaSessionProvider sender, IslandActivity? activity)
    {
        if (_isExiting) return;
        var isPlaying = activity is { HasTransportControls: true, IsPlaying: true };
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_isExiting && ReferenceEquals(sender, _media)) UpdateAudioPulseForPlayback(isPlaying);
        });
    }

    private void UpdateAudioPulseForPlayback(bool isPlaying)
    {
        if (_config is not { MediaEnabled: true, PulseEnabled: true } || _island?.IsVisualSuspended == true)
        {
            _audioIdleSuspendTimer?.Stop();
            SetAudioPulsePowerState(false);
            return;
        }

        if (isPlaying)
        {
            _audioIdleSuspendTimer?.Stop();
            SetAudioPulsePowerState(true);
        }
        else
        {
            ScheduleAudioPulseIdleSuspend();
        }
    }

    private void ScheduleAudioPulseIdleSuspend()
    {
        if (_isExiting) return;
        if (_audioIdleSuspendTimer is null)
        {
            _audioIdleSuspendTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(AudioIdleSuspendDelaySeconds),
            };
            _audioIdleSuspendTimer.Tick += (_, _) =>
            {
                _audioIdleSuspendTimer?.Stop();
                if (_isExiting) return;
                if (_config is { MediaEnabled: true, PulseEnabled: true } && _media?.CachedPlaybackActive == true)
                    return;
                SetAudioPulsePowerState(false);
            };
        }

        if (!_audioIdleSuspendTimer.IsEnabled)
            _audioIdleSuspendTimer.Start();
    }

    private void SetAudioPulsePowerState(bool shouldRun)
    {
        if (_audio is null) return;
        // Keep onset detection alive for lyrics independently of the endpoint
        // level, including the silence immediately preceding a mid-track resume.
        var island = _island;
        shouldRun &= NeedsAudioCapture(
            _config is { MediaEnabled: true, PulseEnabled: true },
            island?.IsVisualSuspended != false,
            island?.NeedsMainSpectrum == true, island?.NeedsBackgroundSpectrum == true,
            _config?.LyricsEnabled == true);
        if (Volatile.Read(ref _wantAudioPulseRunning) == shouldRun) return;
        Volatile.Write(ref _wantAudioPulseRunning, shouldRun);

        // AudioPulse.Stop() 最多会 Join 1.5s，绝不在 UI 线程同步阻塞
        Task.Run(() =>
        {
            lock (_audioPulseSyncGate)
            {
                if (_isExiting || _audio is not { } audio) return;
                var want = Volatile.Read(ref _wantAudioPulseRunning)
                    && _config is { MediaEnabled: true, PulseEnabled: true };
                if (want) audio.Start();
                else audio.Stop();
            }
        }).SafeFireAndForget("AudioPulse.PowerState");
    }

    private bool IsEffectiveProviderEnabled(string id)
        => _config is { } config && ResolveEffectiveProviderEnabled(config, id, AgyQuotaProvider.HasLocalInstall());

    internal static bool ResolveEffectiveProviderEnabled(AppConfig config, string id, bool hasLocalAgyInstall)
    {
        if (string.Equals(id, AgyQuotaProvider.ProviderKey, StringComparison.Ordinal))
            return config.IsProviderEnabled(id, defaultEnabled: hasLocalAgyInstall);

        if (string.Equals(id, "clipboard", StringComparison.Ordinal))
            return config.ShelfEnabled && config.IsProviderEnabled(id);

        return config.IsProviderEnabled(id);
    }

    private void SyncAudioPulse()
    {
        if (_config is not { } config) return;
        var active = config.MediaEnabled && config.PulseEnabled;
        _island?.SetMediaPulseEnabled(active);
        if (_audio is null) return;
        if (!active)
        {
            _audioIdleSuspendTimer?.Stop();
            SetAudioPulsePowerState(false);
            return;
        }

        if (_media?.CachedPlaybackActive == true)
        {
            _audioIdleSuspendTimer?.Stop();
            SetAudioPulsePowerState(true);
        }
        else
        {
            SetAudioPulsePowerState(true);
            ScheduleAudioPulseIdleSuspend();
        }
    }

    private void SyncEarDetection()
    {
        if (_config is not { } config || _earDetection is not { } ear) return;
        var effective = config.MediaEnabled && config.AirPodsEnabled && config.AirPodsEarDetection;
        ear.Enabled = effective;
        if (effective)
        {
            _ = ear.StartAsync();
        }
        else
        {
            ear.Stop();
            _scheduler?.Clear(ear.Id);
        }
    }

    private void SetLanguage(UiLanguage language)
    {
        if (_config is not null)
        {
            _config.Language = language;
            _config.Save();
        }

        Loc.SetLanguage(language);
        RebuildToolbarViews();
        _bridge?.NotifyChanged();
    }

    private void SetMedia(bool enabled)
    {
        if (_config is not { } config) return;
        config.MediaEnabled = enabled;
        config.Save();

        if (enabled)
        {
            if (!_mediaStarted)
            {
                var media = CreateAndBindMedia(config);
                _mediaStarted = true;
                _ = media.StartAsync();
            }
        }
        else
        {
            _mediaStarted = false;
            var oldMedia = _media;
            _media = null;
            _island?.BindMedia(null);
            _island?.BindRecentMedia(null);
            if (oldMedia is not null)
            {
                oldMedia.FreshPlaybackStarted -= _mediaFresh;
                oldMedia.ActivityChanged -= _mediaActivity;
                oldMedia.LyricSourceChanged -= _mediaLyricSource;
                oldMedia.CurrentTrackChanged -= _mediaTrackChanged;
                _scheduler?.Unregister(oldMedia);
                oldMedia.Stop();
            }
            _scheduler?.Clear(MediaProviderId);
        }

        SyncAudioPulse();
        SyncEarDetection();
        RebuildToolbarViews();
        _bridge?.NotifyChanged();
    }

    private void SetAirPodsEnabled(bool enabled)
    {
        if (_config is not null)
        {
            _config.AirPodsEnabled = enabled;
            _config.Save();
        }

        if (enabled)
        {
            _airPods?.Start();
        }
        else
        {
            _airPods?.Stop();
            _island?.HandleAirPodsDisconnected();
            _island?.CloseAirPodsCard();
        }

        SyncEarDetection();
        _bridge?.NotifyChanged();
    }

    internal static void ApplyRetention(AppConfig config, ShelfStore? shelf)
        => shelf?.SetRetention(config.EffectiveClipboardRetentionTtl, config.EffectiveFilesRetentionTtl);

    private void ChangeRetention(AppConfig config, Action<AppConfig> change)
    {
        // A null duration is intentional for unlimited / until-exit retention.
        change(config);
        if (config.TrySave(out _)) ApplyRetention(config, _shelf);
        _bridge?.NotifyChanged();
    }

    private void SetShelfEnabled(bool enabled)
    {
        if (_config is not null)
        {
            _config.ShelfEnabled = enabled;
            _config.Save();
        }

        _island?.SetShelfDropEnabled(enabled);
        if (enabled)
        {
            if (_config?.IsProviderEnabled("clipboard") == true)
                _ = _clipboard?.StartAsync();
        }
        else
        {
            _island?.CloseShelf();
            _clipboard?.Stop();
            _scheduler?.Clear("clipboard");
        }

        RebuildToolbarViews();
        _bridge?.NotifyChanged();
    }

    /// <summary>
    /// 计算底部工具栏应显示的视图 ID 列表（顺序即左到右排列）。
    /// 规则：凡在设置中关闭的模块/功能，一律不出现在底栏中；时钟作为兜底始终保留。
    /// </summary>
    internal static IReadOnlyList<string> ResolveToolbarViewIds(AppConfig config, bool hasLocalAgyInstall)
    {
        var ids = new List<string>(7);

        if (config.MediaEnabled)
            ids.Add(MediaProviderId);

        if (config.WeatherEnabled)
            ids.Add("weather");

        ids.Add("clock");

        if (ResolveEffectiveProviderEnabled(config, "power", hasLocalAgyInstall))
            ids.Add("power");

        if (ResolveEffectiveProviderEnabled(config, AgyQuotaProvider.ProviderKey, hasLocalAgyInstall))
            ids.Add(AgyQuotaProvider.ProviderKey);

        if (config.ShelfEnabled)
        {
            if (ResolveEffectiveProviderEnabled(config, "clipboard", hasLocalAgyInstall))
                ids.Add("shelf:clipboard");
            ids.Add("shelf:files");
        }

        return config.ApplyToolbarPreferences(ids, includeHidden: false);
    }

    private IReadOnlyList<ToolbarItemOption> BuildToolbarItemOptions()
    {
        if (_config is not { } config) return [];

        var hasLocalAgy = AgyQuotaProvider.HasLocalInstall();
        var orderedIds = config.ApplyToolbarPreferences(AppConfig.DefaultToolbarOrder, includeHidden: true);
        var items = new List<ToolbarItemOption>(orderedIds.Count);

        foreach (var id in orderedIds)
        {
            var (glyph, moduleEnabled) = id switch
            {
                MediaProviderId => ("\uE8D6", config.MediaEnabled),
                "weather" => ("\uE753", config.WeatherEnabled),
                "clock" => ("\uE823", true),
                "power" => ("\uE83E", ResolveEffectiveProviderEnabled(config, "power", hasLocalAgy)),
                AgyQuotaProvider.ProviderKey => ("\uE9D9", ResolveEffectiveProviderEnabled(config, AgyQuotaProvider.ProviderKey, hasLocalAgy)),
                "shelf:clipboard" => ("\uE8C8", config.ShelfEnabled && ResolveEffectiveProviderEnabled(config, "clipboard", hasLocalAgy)),
                "shelf:files" => ("\uE8B7", config.ShelfEnabled),
                _ => ("\uE71D", ResolveEffectiveProviderEnabled(config, id, hasLocalAgy)),
            };

            items.Add(new ToolbarItemOption(
                id,
                Loc.ToolbarItemLabel(id),
                glyph,
                moduleEnabled,
                !config.IsToolbarItemHidden(id)));
        }

        return items;
    }

    private void RebuildToolbarViews()
    {
        if (_island is not { } island || _config is not { } config) return;

        // 这一排是"看"，不是"设"：只保留当前已启用的模块入口，按使用频次排布。
        // 图标码位全部渲染字形对照表看过（探针 --glyphs），不是凭记忆挑的。
        var clockId = _clock?.Id ?? "clock";
        var enabledIds = ResolveToolbarViewIds(config, AgyQuotaProvider.HasLocalInstall());
        var views = new List<IslandView>(enabledIds.Count);

        foreach (var id in enabledIds)
        {
            switch (id)
            {
                case MediaProviderId:
                    views.Add(new IslandView("\uE8D6", Loc.Island.ViewNowPlaying, _media?.Id ?? MediaProviderId, () => null));
                    break;
                case "weather" when _weather is { } weather:
                    views.Add(new IslandView("\uE753", Loc.Island.ViewRain, weather.Id, weather.Peek));
                    break;
                case "clock":
                    views.Add(new IslandView("\uE823", Loc.Island.ViewClock, clockId, () => null));
                    break;
                case "power" when _power is { } power:
                    views.Add(new IslandView("\uE83E", Loc.Island.ViewBattery, power.Id, power.BuildPeek));
                    break;
                case AgyQuotaProvider.ProviderKey when _agyQuota is { } agyQuota:
                    views.Add(new IslandView("\uE9D9", Loc.Island.ViewAgyQuota, agyQuota.Id, agyQuota.BuildPeek));
                    break;
                case "shelf:clipboard":
                    views.Add(new IslandView("\uE8C8", Loc.Island.ViewClipboard, "shelf:clipboard", () => null, () => _island?.OpenShelf(ShelfMode.Clipboard)));
                    break;
                case "shelf:files":
                    views.Add(new IslandView("\uE8B7", Loc.Island.ViewFiles, "shelf:files", () => null, () => _island?.OpenShelf(ShelfMode.Files)));
                    break;
            }
        }

        island.BindViews(views);
    }

    private void RegisterToggleable(IIslandProvider provider, string label)
    {
        _toggleable[provider.Id] = provider;
        _providerLabels[provider.Id] = label;
        _scheduler?.Register(provider);
    }

    private List<ProviderToggle> BuildProviderToggles()
    {
        var list = new List<ProviderToggle>();

        foreach (var (id, provider) in _toggleable)
        {
            // 不再带"当前值"——当前值一律实时从 AppConfig 读（见 SettingsBridge 的注释）
            list.Add(new ProviderToggle(
                id,
                _providerLabels.GetValueOrDefault(id, id),
                enabled => SetProviderEnabled(provider, enabled)));
        }

        return list;
    }

    private void SetProviderEnabled(string id, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(id)) return;

        if (_weather is { } wx && string.Equals(id, wx.Id, StringComparison.Ordinal))
        {
            _bridge?.SetWeather(enabled);
            return;
        }

        if (_toggleable.TryGetValue(id, out var provider))
        {
            SetProviderEnabled(provider, enabled);
            return;
        }

        _config?.SetProviderEnabled(id, enabled);
        RebuildToolbarViews();
        _bridge?.NotifyChanged();
    }

    private void SetProviderEnabled(IIslandProvider provider, bool enabled)
    {
        _config?.SetProviderEnabled(provider.Id, enabled);

        var effectiveEnabled = IsEffectiveProviderEnabled(provider.Id);
        try
        {
            if (effectiveEnabled)
            {
                provider.StartAsync().SafeFireAndForget($"Provider.Start:{provider.Id}");
            }
            else
            {
                provider.Stop();
                // Stop 只是不再发新活动，正在显示的那条要单独撤掉
                _scheduler?.Clear(provider.Id);
                if (string.Equals(provider.Id, "clipboard", StringComparison.Ordinal))
                    _island?.CloseShelf();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[app] 切换 {provider.Id} 失败: {ex.Message}");
        }

        RebuildToolbarViews();
        _bridge?.NotifyChanged();
    }

    private void SetSurfaceTheme(SurfaceThemeMode mode)
    {
        if (_config is not null)
        {
            _config.SurfaceTheme = mode;
            _config.Save();
        }

        _island?.SetSurfaceThemeMode(mode);
        _bridge?.NotifyChanged();
    }

    private void ApplyMediaEnabledLive(bool enabled)
    {
        if (_config is not { } config) return;

        if (enabled)
        {
            if (!_mediaStarted)
            {
                var media = CreateAndBindMedia(config);
                _mediaStarted = true;
                _ = media.StartAsync();
            }
            else if (_media is { } liveMedia)
            {
                liveMedia.SetIgnoreBrowserMedia(config.IgnoreBrowserMedia);
                liveMedia.SetLyricSources(config.LyricsUseAmllTtml, config.LyricsUseLrclib);
                liveMedia.SetLyricsEnabled(config.LyricsEnabled);
                liveMedia.TranslationMode = config.LyricTranslation;
                liveMedia.SetLyricTiming(
                    ResolveActiveLyricOffset(config),
                    ResolveActiveOutputLatency(config));
            }
        }
        else
        {
            _mediaStarted = false;
            var oldMedia = _media;
            _media = null;
            _island?.BindMedia(null);
            _island?.BindRecentMedia(null);
            if (oldMedia is not null)
            {
                oldMedia.FreshPlaybackStarted -= _mediaFresh;
                oldMedia.ActivityChanged -= _mediaActivity;
                oldMedia.LyricSourceChanged -= _mediaLyricSource;
                oldMedia.CurrentTrackChanged -= _mediaTrackChanged;
                _scheduler?.Unregister(oldMedia);
                oldMedia.Stop();
            }
            _scheduler?.Clear(MediaProviderId);
        }

        SyncAudioPulse();
        SyncEarDetection();
    }

    private void ApplyAirPodsEnabledLive(bool enabled)
    {
        if (enabled)
        {
            _airPods?.Start();
        }
        else
        {
            _airPods?.Stop();
            _island?.HandleAirPodsDisconnected();
            _island?.CloseAirPodsCard();
        }

        SyncEarDetection();
    }

    private void ApplyShelfEnabledLive(bool enabled)
    {
        _island?.SetShelfDropEnabled(enabled);
        if (enabled)
        {
            if (_config?.IsProviderEnabled("clipboard") == true)
                _ = _clipboard?.StartAsync();
        }
        else
        {
            _island?.CloseShelf();
            _clipboard?.Stop();
            _scheduler?.Clear("clipboard");
        }
    }

    private void ApplyWeatherEnabledLive(bool enabled)
    {
        if (_weather is { } wx)
        {
            if (enabled)
            {
                wx.StartAsync().SafeFireAndForget("Weather.Start");
            }
            else
            {
                wx.Stop();
                _scheduler?.Clear(wx.Id);
            }
        }
    }

    private void ApplyToggleableProvidersLive()
    {
        foreach (var (id, provider) in _toggleable)
        {
            var effectiveEnabled = IsEffectiveProviderEnabled(id);
            try
            {
                if (effectiveEnabled)
                {
                    provider.StartAsync().SafeFireAndForget($"Provider.Start:{id}");
                }
                else
                {
                    provider.Stop();
                    _scheduler?.Clear(id);
                    if (string.Equals(id, "clipboard", StringComparison.Ordinal))
                        _island?.CloseShelf();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[app] 重置同步 {id} 失败: {ex.Message}");
            }
        }
    }

    internal static void ApplyGeneralSectionLive(AppConfig config, IslandWindow? island)
    {
        // 只把配置同步到语言与岛体视觉/窗口策略，绝不顺手抹掉用户或导入配置里的 SkippedVersion
        Loc.SetLanguage(config.Language);
        island?.SetSurfaceThemeMode(config.SurfaceTheme);
        island?.SetDotMode(config.DotMode);
        island?.SetHoverAutoExpand(config.HoverAutoExpand);
        island?.SetMonitorTarget(config.MonitorTarget, config.TargetMonitorDeviceName);
        island?.SetIslandScalePreset(config.IslandScale);
        island?.SetFullscreenBehavior(config.FullscreenBehavior);
    }

    private void ApplySectionLive(SettingsSection section)
    {
        if (_config is not { } config) return;

        switch (section)
        {
            case SettingsSection.General:
                ApplyGeneralSectionLive(config, _island);
                break;

            case SettingsSection.Modules:
                ApplyMediaEnabledLive(config.MediaEnabled);
                ApplyAirPodsEnabledLive(config.AirPodsEnabled);
                ApplyShelfEnabledLive(config.ShelfEnabled);
                ApplyWeatherEnabledLive(config.WeatherEnabled);
                ApplyToggleableProvidersLive();
                _shelf?.SetRetention(
                    config.EffectiveClipboardRetentionTtl,
                    config.EffectiveFilesRetentionTtl);
                _agyQuota?.NotifyAliasesChanged();
                _agyQuota?.NotifyHiddenAccountsChanged();
                _island?.RefreshPinnedWeatherPeek();
                break;

            case SettingsSection.Music:
                SyncAudioPulse();
                SyncEarDetection();
                _island?.SetBackgroundMusicOrbEnabled(config.BackgroundMusicOrbEnabled);
                if (_media is { } media)
                {
                    media.SetIgnoreBrowserMedia(config.IgnoreBrowserMedia);
                    media.SetLyricSources(config.LyricsUseAmllTtml, config.LyricsUseLrclib);
                    if (config.MediaEnabled)
                        media.SetLyricsEnabled(config.LyricsEnabled);
                    media.TranslationMode = config.LyricTranslation;
                    media.SetLyricTiming(
                        ResolveActiveLyricOffset(config),
                        ResolveActiveOutputLatency(config));
                }
                break;

            case SettingsSection.Weather:
                ApplyWeatherEnabledLive(config.WeatherEnabled);
                if (_weather is { } wx)
                {
                    wx.ManualLatitude = config.Latitude;
                    wx.ManualLongitude = config.Longitude;
                    wx.ManualRegion = config.WeatherRegion;
                    wx.InvalidateLocation();
                }
                _island?.RefreshPinnedWeatherPeek();
                break;

            case SettingsSection.Hotkeys:
                _island?.ResetHotkeysToDefault();
                break;
        }
    }

    private LocalDataUsageSnapshot ComputeLocalDataUsage()
    {
        var configPath = string.IsNullOrWhiteSpace(_config?.PersistencePathOverride)
            ? AppConfig.DefaultFilePath
            : _config.PersistencePathOverride;

        if (_media is { } liveMedia)
        {
            var cfgBytes = SafeLocalFileLength(configPath);
            var shelfBytes = _shelf?.GetStorageSizeBytes() ?? 0;
            var recentBytes = liveMedia.GetRecentMediaStorageSizeBytes();
            var totalBytes = cfgBytes + shelfBytes + recentBytes;
            return new LocalDataUsageSnapshot(
                totalBytes,
                cfgBytes,
                shelfBytes,
                recentBytes,
                _shelf?.ClipboardCount ?? 0,
                _shelf?.FilesCount ?? 0,
                liveMedia.RecentMediaCount);
        }

        var fallbackStore = MediaSessionProvider.DefaultRecentStore;
        return ComputeLocalDataUsageForPaths(configPath, _shelf, fallbackStore);
    }

    internal static LocalDataUsageSnapshot ComputeLocalDataUsageForPaths(
        string? configPath,
        ShelfStore? shelf,
        RecentMediaStore? recentStore)
    {
        var cfgBytes = SafeLocalFileLength(configPath);
        var shelfBytes = shelf?.GetStorageSizeBytes() ?? 0;
        var recentBytes = recentStore?.GetStorageSizeBytes() ?? 0;
        var totalBytes = cfgBytes + shelfBytes + recentBytes;
        return new LocalDataUsageSnapshot(
            totalBytes,
            cfgBytes,
            shelfBytes,
            recentBytes,
            shelf?.ClipboardCount ?? 0,
            shelf?.FilesCount ?? 0,
            recentStore?.Count ?? 0);
    }

    private static long SafeLocalFileLength(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return 0;
            return Math.Max(0L, info.Length);
        }
        catch
        {
            return 0;
        }
    }

    private bool ClearClipboardHistoryLive()
        => ClearClipboardHistoryCore(_shelf, Dispatcher, _bridge);

    internal static bool ClearClipboardHistoryCore(
        ShelfStore? shelf,
        Dispatcher? dispatcher,
        SettingsBridge? bridge)
    {
        var cleared = false;
        if (shelf is not null)
        {
            cleared = dispatcher is null || dispatcher.CheckAccess()
                ? shelf.TryClearClipboard()
                : dispatcher.Invoke(shelf.TryClearClipboard);
        }
        bridge?.NotifyChanged();
        return cleared;
    }

    private bool ClearFileShelfLive()
        => ClearFileShelfCore(_shelf, Dispatcher, _bridge);

    internal static bool ClearFileShelfCore(
        ShelfStore? shelf,
        Dispatcher? dispatcher,
        SettingsBridge? bridge)
    {
        var cleared = false;
        if (shelf is not null)
        {
            cleared = dispatcher is null || dispatcher.CheckAccess()
                ? shelf.TryClearFiles()
                : dispatcher.Invoke(shelf.TryClearFiles);
        }
        bridge?.NotifyChanged();
        return cleared;
    }

    private bool ClearRecentMediaHistoryLive()
        => ClearRecentMediaHistoryCore(_media, fallbackStore: null, _bridge);

    internal static bool ClearRecentMediaHistoryCore(
        MediaSessionProvider? media,
        RecentMediaStore? fallbackStore,
        SettingsBridge? bridge)
    {
        bool cleared;
        if (media is not null)
        {
            cleared = media.TryClearRecentMedia();
        }
        else
        {
            var store = fallbackStore ?? MediaSessionProvider.DefaultRecentStore;
            cleared = store.TryClear();
        }
        bridge?.NotifyChanged();
        return cleared;
    }

    private ConfigTransferResult ExportConfigToFile(string destinationPath)
    {
        if (_config is not { } config)
            return ConfigTransferResult.Fail(Loc.Pick("Configuration is not ready.", "配置尚未就绪。"));

        return config.TryExportToFile(destinationPath, out var error)
            ? ConfigTransferResult.Ok
            : ConfigTransferResult.Fail(error);
    }

    private ConfigTransferResult ImportConfigFromFile(string sourcePath)
    {
        if (_config is not { } config)
            return ConfigTransferResult.Fail(Loc.Pick("Configuration is not ready.", "配置尚未就绪。"));

        return ImportConfigFromFileCore(
            config,
            sourcePath,
            _island,
            ApplySectionLive,
            () =>
            {
                RebuildToolbarViews();
                _agyQuota?.NotifyAliasesChanged();
                _agyQuota?.NotifyHiddenAccountsChanged();
                _tray?.RefreshMenuState();
                _bridge?.NotifyChanged();
            });
    }

    internal static ConfigTransferResult ImportConfigFromFileCore(
        AppConfig config,
        string sourcePath,
        IslandWindow? island,
        Action<SettingsSection> applySectionLive,
        Action? onApplied = null)
    {
        // 导入前先拍快照：一旦后续写盘失败，立刻回滚内存，避免出现"运行中看似已改、磁盘未变"的假象
        var snapshot = config.CaptureUserSettingsSnapshot();
        if (!config.TryImportFromFile(sourcePath, out var error))
            return ConfigTransferResult.Fail(error);

        if (!config.TrySave(out var saveError))
        {
            config.RestoreUserSettingsSnapshot(snapshot);
            Diag.Log($"[config] 导入配置后写盘失败，已回滚内存更改: {saveError}");
            return ConfigTransferResult.Fail(Loc.Settings.ConfigSaveFailed(saveError));
        }

        AgyQuotaParser.SetAccountKeySalt(config.GetAgyAccountKeySaltBytes());

        applySectionLive(SettingsSection.General);
        applySectionLive(SettingsSection.Modules);
        applySectionLive(SettingsSection.Music);
        applySectionLive(SettingsSection.Weather);

        var hotkeyWarning = ApplyImportedHotkeys(config, snapshot, island);

        onApplied?.Invoke();
        return string.IsNullOrWhiteSpace(hotkeyWarning)
            ? ConfigTransferResult.Ok
            : ConfigTransferResult.OkWithWarning(hotkeyWarning);
    }

    private static string? ApplyImportedHotkeys(
        AppConfig config,
        AppConfig preImportSnapshot,
        IslandWindow? island)
    {
        if (island is null) return null;

        var expandHotkey = config.ExpandHotkey;
        var dotHotkey = config.DotHotkey;
        var prevExpand = island.ExpandHotkeyLabel;
        var prevDot = island.DotHotkeyLabel;
        var hasHwnd = new System.Windows.Interop.WindowInteropHelper(island).Handle != IntPtr.Zero;

        island.ResetHotkeysToDefault();
        island.PreferredExpandHotkey = expandHotkey;
        island.PreferredDotHotkey = dotHotkey;

        var expandFailed = false;
        var dotFailed = false;

        if (!string.IsNullOrWhiteSpace(expandHotkey))
        {
            expandFailed = hasHwnd
                ? island.TrySetHotkey(HotkeyKind.Expand, expandHotkey) is null
                : !Core.Hotkey.TryParse(expandHotkey, out _, out _, out _);
        }

        if (!string.IsNullOrWhiteSpace(dotHotkey))
        {
            dotFailed = hasHwnd
                ? island.TrySetHotkey(HotkeyKind.Dot, dotHotkey) is null
                : !Core.Hotkey.TryParse(dotHotkey, out _, out _, out _);
        }

        // 若 Expand 仅因与默认 Dot 候选撞车而失败，在 Dot 切换后再复试一次
        if (expandFailed && hasHwnd && !string.IsNullOrWhiteSpace(expandHotkey)
            && island.TrySetHotkey(HotkeyKind.Expand, expandHotkey) is not null)
        {
            expandFailed = false;
        }

        var configAdjusted = false;
        var warnings = new List<string>(2);
        if (expandFailed)
        {
            var restoredPrev = false;
            if (hasHwnd && !string.IsNullOrWhiteSpace(prevExpand))
                restoredPrev = island.TrySetHotkey(HotkeyKind.Expand, prevExpand) is not null;

            // 回退配置值与实际生效热键保持一致，避免失败的热键残留在配置里影响后续局部导入或重启
            var revertedConfig = ResolveRevertedHotkeyConfig(
                preImportSnapshot.ExpandHotkey, prevExpand, restoredPrev, hasHwnd);
            if (!string.Equals(config.ExpandHotkey, revertedConfig, StringComparison.Ordinal))
            {
                config.ExpandHotkey = revertedConfig;
                configAdjusted = true;
            }
            island.PreferredExpandHotkey = config.ExpandHotkey;

            var active = island.ExpandHotkeyLabel ?? Loc.Settings.HotkeyNone;
            warnings.Add(Loc.Settings.ImportConfigHotkeyConflictItem(
                Loc.Settings.HotkeyExpandLabel,
                expandHotkey!.Trim(),
                active));
            Diag.Log($"[hotkey] 导入展开热键「{expandHotkey}」注册失败，当前保留 {active}");
        }

        if (dotFailed)
        {
            var restoredPrev = false;
            if (hasHwnd && !string.IsNullOrWhiteSpace(prevDot))
                restoredPrev = island.TrySetHotkey(HotkeyKind.Dot, prevDot) is not null;

            var revertedConfig = ResolveRevertedHotkeyConfig(
                preImportSnapshot.DotHotkey, prevDot, restoredPrev, hasHwnd);
            if (!string.Equals(config.DotHotkey, revertedConfig, StringComparison.Ordinal))
            {
                config.DotHotkey = revertedConfig;
                configAdjusted = true;
            }
            island.PreferredDotHotkey = config.DotHotkey;

            var active = island.DotHotkeyLabel ?? Loc.Settings.HotkeyNone;
            warnings.Add(Loc.Settings.ImportConfigHotkeyConflictItem(
                Loc.Settings.HotkeyDotLabel,
                dotHotkey!.Trim(),
                active));
            Diag.Log($"[hotkey] 导入灵动点热键「{dotHotkey}」注册失败，当前保留 {active}");
        }

        if (configAdjusted)
            _ = config.TrySave(out _);

        return warnings.Count > 0
            ? Loc.Settings.ImportConfigWithHotkeyWarnings(string.Join("; ", warnings))
            : null;
    }

    private static string? ResolveRevertedHotkeyConfig(
        string? preImportHotkey,
        string? prevActiveLabel,
        bool restoredPrev,
        bool hasHwnd)
    {
        if (string.IsNullOrWhiteSpace(preImportHotkey)) return null;
        if (!Core.Hotkey.TryParse(preImportHotkey, out _, out _, out var parsedLabel)) return null;
        if (!hasHwnd) return preImportHotkey;
        return restoredPrev && string.Equals(parsedLabel, prevActiveLabel, StringComparison.OrdinalIgnoreCase)
            ? preImportHotkey
            : null;
    }

    internal static bool TryResetSettingsCore(AppConfig config, SettingsSection? section)
        => config.TryCommitEdit(() =>
        {
            if (section is { } page) config.ResetSection(page);
            else config.ResetAll();
        });

    private bool ResetSettingsSection(SettingsSection section)
    {
        if (_config is not { } config || !TryResetSettingsCore(config, section)) return false;

        ApplySectionLive(section);
        if (section == SettingsSection.General)
            _updateService?.ClearSkippedVersion();
        RebuildToolbarViews();
        _bridge?.NotifyChanged();
        return true;
    }

    private bool ResetAllSettings()
    {
        if (_config is not { } config || !TryResetSettingsCore(config, null)) return false;

        ApplySectionLive(SettingsSection.General);
        _updateService?.ClearSkippedVersion();
        ApplySectionLive(SettingsSection.Modules);
        ApplySectionLive(SettingsSection.Music);
        ApplySectionLive(SettingsSection.Weather);
        ApplySectionLive(SettingsSection.Hotkeys);

        RebuildToolbarViews();
        _agyQuota?.NotifyAliasesChanged();
        _bridge?.NotifyChanged();
        return true;
    }

    /// <summary>
    /// AGY 别名解析（AgyQuotaProvider 后台线程调用）。只读不可变快照；
    /// 查不到时回落到旧版无盐哈希键，并把迁移动作投递回 UI 线程完成。
    /// </summary>
    private string? ResolveAgyAlias(string key)
    {
        if (_config is not { } config || string.IsNullOrEmpty(key)) return null;
        if (config.TryGetAgyAccountAlias(key, out var alias)) return alias;

        if (AgyQuotaParser.TryGetLegacyAccountKey(key, out var legacyKey)
            && config.TryGetAgyAccountAlias(legacyKey, out alias))
        {
            if (!_isExiting)
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (_isExiting || _config is not { } c) return;
                    if (c.MigrateAgyAccountAlias(legacyKey, key)) c.RequestSave();
                });
            }
            return alias;
        }

        return null;
    }

    private bool IsAgyAccountHidden(string key)
    {
        if (_config is not { } config || string.IsNullOrEmpty(key)) return false;
        if (config.IsAgyAccountHidden(key)) return true;

        if (AgyQuotaParser.TryGetLegacyAccountKey(key, out var legacyKey)
            && config.IsAgyAccountHidden(legacyKey))
        {
            if (!_isExiting)
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (_isExiting || _config is not { } c) return;
                    if (c.MigrateHiddenAgyAccountKey(legacyKey, key)) c.RequestSave();
                });
            }
            return true;
        }

        return false;
    }

    private void OnUpdateSnapshotChanged(UpdateSnapshot snapshot)
    {
        if (_isExiting) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_isExiting) return;
            _bridge?.NotifyUpdateSnapshotChanged(snapshot);
            _tray?.RefreshMenuState();
        });
    }

    private void ScheduleDeferredUpdateCheck(int delayMs, bool preview = false)
    {
        var token = _shutdownCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (_isExiting || token.IsCancellationRequested || _updateService is not { } svc)
                    return;

                if (!preview && _config?.AutoCheckUpdates != true) return;
                var snap = await svc.CheckForUpdatesAsync(force: false, token).ConfigureAwait(false);
                if (_isExiting || token.IsCancellationRequested)
                    return;

                if ((preview || _config?.AutoCheckUpdates == true) && snap.HasUpdate && snap.AvailableUpdate is { } info)
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_isExiting) return;
                        _island?.PlayUpdateAvailableAnimation(info);
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出取消
            }
            catch (Exception ex)
            {
                Diag.Log($"[update] 启动后台检查异常: {ex.GetType().Name}");
            }
        }, token);
    }

    private void HandleStartupUpdateFailureNotice(
        UpdateService updateService,
        ActivityScheduler scheduler,
        IslandWindow island)
    {
        if (_justUpdatedLaunch) return;

        if (UpdateService.ConsumeUpdateFailureNotice() is not { } failureNotice)
            return;

        Diag.Log($"[update] 启动检测到上次更新失败记录 ({failureNotice.ErrorCode}): {failureNotice.Detail}");
        updateService.ApplyStartupFailureNotice(failureNotice);

        var noticeProvider = new UpdateFailureNoticeProvider(failureNotice);
        scheduler.Register(noticeProvider);

        // 避免与首次欢迎 / 版本欢迎 / 开机问候动画在同一时刻争抢岛体展示位
        var hasStartupBanner = island.IsWelcomeActiveForTest
            || island.IsUpdateBannerActiveForTest
            || island.IsBootGreetingActiveForTest;

        if (!hasStartupBanner)
        {
            noticeProvider.Publish();
            return;
        }

        var token = _shutdownCts.Token;
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(4_200, token).ConfigureAwait(false);
                if (_isExiting || token.IsCancellationRequested) return;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_isExiting && !token.IsCancellationRequested)
                        noticeProvider.Publish();
                });
            }
            catch (OperationCanceledException)
            {
                // 正常退出取消
            }
        }, token).SafeFireAndForget("Startup.UpdateFailureNoticeDelay");
    }

    private bool PersistPowerSaverState(PowerSaverPersistenceState ps)
    {
        if (_isExiting || _config is not { } cfg) return false;
        var previous = (cfg.PowerSaverRestoreThreshold, cfg.PowerSaverEnabledByShima,
            cfg.PowerSaverAppliedThreshold, cfg.PowerSaverSchemeId);
        cfg.PowerSaverRestoreThreshold = ps.RestoreThreshold;
        cfg.PowerSaverEnabledByShima = ps.EnabledByShima;
        cfg.PowerSaverAppliedThreshold = ps.AppliedThreshold;
        cfg.PowerSaverSchemeId = ps.SchemeId;
        if (cfg.TrySave(out _)) return true;
        (cfg.PowerSaverRestoreThreshold, cfg.PowerSaverEnabledByShima,
            cfg.PowerSaverAppliedThreshold, cfg.PowerSaverSchemeId) = previous;
        return false;
    }

    private void HandleStartupPowerSaverManualRestoreNotice(PowerProvider power, IslandWindow island)
    {
        if (!power.ManualRestorePending) return;

        var hasStartupBanner = island.IsWelcomeActiveForTest
            || island.IsUpdateBannerActiveForTest
            || island.IsBootGreetingActiveForTest;

        if (!hasStartupBanner)
        {
            power.PublishManualRestoreNotice();
            return;
        }

        var token = _shutdownCts.Token;
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(4_200, token).ConfigureAwait(false);
                if (_isExiting || token.IsCancellationRequested) return;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_isExiting && !token.IsCancellationRequested && power.ManualRestorePending)
                        power.PublishManualRestoreNotice();
                });
            }
            catch (OperationCanceledException)
            {
                // 正常退出取消
            }
        }, token).SafeFireAndForget("Startup.PowerSaverNoticeDelay");
    }

    private static void OpenAgySyncToolUrl()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AgySyncToolRepoUrl) { UseShellExecute = true });
        }
        catch { /* 浏览器无法唤起时静默忽略 */ }
    }

    private static void OpenConfigFolder()
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Shima");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch { /* 打不开就算了，不值得为此弹错误框 */ }
    }

    /// <summary>当前输出设备下生效的歌词偏移：耳机 / AirPods 与扬声器各用各的值。</summary>
    private int ResolveActiveLyricOffset(AppConfig config) =>
        config.ResolveLyricOffsetMs(_audioDevice?.CurrentOutput.IsAirPodsActive ?? false);

    /// <summary>当前生效的输出设备自动延迟（关闭自适应时返回 0 ms）。</summary>
    private int ResolveActiveOutputLatency(AppConfig config) =>
        config.ResolveOutputLatencyMs(_audioDevice?.CurrentOutput.OutputLatencyMs ?? 0);

    private void ApplyActiveLyricOffset()
    {
        if (_config is { } config && _media is { } media)
        {
            media.SetLyricTiming(
                ResolveActiveLyricOffset(config),
                ResolveActiveOutputLatency(config));
        }
    }

    /// <summary>
    /// 歌词偏移的"提交"：停手 <see cref="LyricOffsetCommitDebounceMs"/> 毫秒后才保存配置并广播变更。
    /// 运行在 UI 线程（SetLyricOffset 由设置页的滑块/输入框在 UI 线程调用）。
    /// </summary>
    private void ScheduleLyricOffsetCommit()
    {
        if (_isExiting)
        {
            _config?.RequestSave();
            return;
        }

        if (_lyricOffsetCommitTimer is null)
        {
            _lyricOffsetCommitTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(LyricOffsetCommitDebounceMs),
            };
            _lyricOffsetCommitTimer.Tick += (_, _) =>
            {
                _lyricOffsetCommitTimer?.Stop();
                if (_isExiting) return;
                _config?.RequestSave();
                _bridge?.NotifyChanged();
            };
        }

        // 重新计时：拖动过程中一直往后推
        _lyricOffsetCommitTimer.Stop();
        _lyricOffsetCommitTimer.Start();
    }

    private void FlushPendingLyricOffsetCommit(bool notifyBridge)
    {
        if (_lyricOffsetCommitTimer is { IsEnabled: true } pendingOffset)
        {
            pendingOffset.Stop();
            _config?.RequestSave();
            if (notifyBridge && !_isExiting)
            {
                _bridge?.NotifyChanged();
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isExiting = true;
        if (_island is { } island)
        {
            island.VisualSuspensionChanged -= OnVisualSuspensionChanged;
            island.AudioDemandChanged -= OnAudioDemandChanged;
            island.DesktopSuspensionChanged -= Settings.SettingsWindowHost.SetDesktopSuspended;
        }
        _audioIdleSuspendTimer?.Stop();

        // 还没到点的偏移提交：直接落盘（配置里已是最新值），不再广播
        FlushPendingLyricOffsetCommit(notifyBridge: false);

        // 单实例互斥锁**不能**一上来就释放：那样新实例会在本进程还在写 config / 中转站文件时
        // 起来并读到半截状态。改为在配置落盘、中转站与各 Provider 释放之后立即释放（见下方）

        _shutdownCts.Cancel();
        _shutdownCts.Dispose();

        if (_updateService is not null)
        {
            _updateService.SnapshotChanged -= OnUpdateSnapshotChanged;
            _updateService.Dispose();
            _updateService = null;
        }

        _earDetection?.Dispose();
        _earDetection = null;

        _privacy?.Dispose();
        _privacy = null;

        _audioDevice?.Dispose();
        _audioDevice = null;

        _airPods?.Dispose();
        _airPods = null;

        _scheduler?.StopAll();
        (_scheduler as IDisposable)?.Dispose();
        _scheduler = null;

        if (_media is not null)
        {
            _media.FreshPlaybackStarted -= _mediaFresh;
            _media.ActivityChanged -= _mediaActivity;
            _media.LyricSourceChanged -= _mediaLyricSource;
            _media.StopForShutdown();
            _media = null;
        }
        else MediaSessionProvider.FlushDefaultRecentWritesForShutdown();

        (_weather as IDisposable)?.Dispose();
        _weather = null;

        (_clipboard as IDisposable)?.Dispose();
        _clipboard = null;

        _sideAlerts?.Dispose();
        _sideAlerts = null;

        _agyQuota?.Dispose();
        _agyQuota = null;

        _usb?.Dispose();
        _usb = null;

        _network?.Dispose();
        _network = null;

        (_clock as IDisposable)?.Dispose();
        _clock = null;

        foreach (var provider in _toggleable.Values)
            (provider as IDisposable)?.Dispose();
        _toggleable.Clear();
        _power = null;

        if (_config?.FilesRetention == FilesRetentionMode.ClearOnExit)
        {
            _shelf?.ClearFiles();
        }

        _shelf?.Dispose();
        _shelf = null;

        // 待写的防抖保存立即落盘，之后的写入一律同步
        _config?.FlushForShutdown();

        // 所有会写盘的对象都已收尾：此刻释放单实例锁，剩下的频谱 / 托盘 / 窗口清理不再挡住新实例
        _singleInstance?.Dispose();
        _singleInstance = null;

        if (_audio is { } closingAudio)
        {
            _audio = null;
            Task.Run(() =>
            {
                lock (_audioPulseSyncGate) closingAudio.Dispose();
            }).SafeFireAndForget("AudioPulse.Shutdown");
        }

        _tray?.Dispose();
        _tray = null;

        _island?.Close();
        _island = null;
        _bridge = null;

        base.OnExit(e);
    }
}
