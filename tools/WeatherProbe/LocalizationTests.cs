using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Shima.Providers;
using Shima.Settings;
using Shima.Tray;

namespace WeatherProbe;

public static class LocalizationTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 双语本地化自检（Loc / AppConfig / Providers / SettingsWindow / TrayMenuWindow）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        var prevLang = Loc.Current;
        var tempDir = Path.Combine(Path.GetTempPath(), $"shima-i18n-{Guid.NewGuid():N}");

        try
        {
            // ===== 1. 默认语言校验 =====
            Check("默认语言为 UiLanguage.En",
                Loc.Current == UiLanguage.En && !Loc.IsZh && new AppConfig().Language == UiLanguage.En,
                $"Loc.Current={Loc.Current}, IsZh={Loc.IsZh}");

            // ===== 2. config.json 往返持久化 & 非法值回落 =====
            Directory.CreateDirectory(tempDir);
            var cfgPath = Path.Combine(tempDir, "config.json");

            var cfgZh = new AppConfig { Language = UiLanguage.Zh };
            cfgZh.SaveToFile(cfgPath);
            var rawZh = File.ReadAllText(cfgPath);
            var reloadedZh = AppConfig.LoadFromFile(cfgPath);
            Check("config.json 保存并回读 UiLanguage.Zh（枚举序列化为 \"Zh\"）",
                rawZh.Contains("\"Language\": \"Zh\"", StringComparison.Ordinal)
                && reloadedZh.Language == UiLanguage.Zh,
                $"reloaded={reloadedZh.Language}");

            reloadedZh.Language = UiLanguage.En;
            reloadedZh.SaveToFile(cfgPath);
            var rawEn = File.ReadAllText(cfgPath);
            var reloadedEn = AppConfig.LoadFromFile(cfgPath);
            Check("config.json 保存并回读 UiLanguage.En（枚举序列化为 \"En\"）",
                rawEn.Contains("\"Language\": \"En\"", StringComparison.Ordinal)
                && reloadedEn.Language == UiLanguage.En,
                $"reloaded={reloadedEn.Language}");

            var invalidPath = Path.Combine(tempDir, "invalid.json");
            File.WriteAllText(invalidPath, "{ \"Language\": \"Klingon\", \"DotMode\": true }");
            var fallbackInvalidStr = AppConfig.LoadFromFile(invalidPath);
            var normalizedOutOfRange = new AppConfig { Language = (UiLanguage)99 };
            normalizedOutOfRange.Normalize();
            Check("config.json 非法 Language 值与越界枚举均安全回落 UiLanguage.En",
                fallbackInvalidStr.Language == UiLanguage.En
                && normalizedOutOfRange.Language == UiLanguage.En,
                $"str={fallbackInvalidStr.Language}, norm={normalizedOutOfRange.Language}");

            // ===== 3. Loc.SetLanguage 事件广播、同值静默与非法枚举兜底 =====
            var broadcastLog = new List<UiLanguage>();
            void OnLangChanged(UiLanguage lang) => broadcastLog.Add(lang);
            Loc.Changed += OnLangChanged;
            try
            {
                Loc.SetLanguage(UiLanguage.En); // 同值：不应触发
                Loc.SetLanguage(UiLanguage.Zh); // En -> Zh：触发 1
                Loc.SetLanguage(UiLanguage.Zh); // 同值：不应触发
                Loc.SetLanguage(UiLanguage.En, notify: false); // 静默切回：不应触发
                Loc.SetLanguage(UiLanguage.Zh); // En -> Zh：触发 2
                Loc.SetLanguage((UiLanguage)123); // 越界值回落 En：触发 3

                Check("Loc.SetLanguage 仅在真实变化且 notify=true 时广播（同值 no-op）",
                    broadcastLog.SequenceEqual([UiLanguage.Zh, UiLanguage.Zh, UiLanguage.En])
                    && Loc.Current == UiLanguage.En,
                    $"events=[{string.Join(",", broadcastLog)}] current={Loc.Current}");
            }
            finally
            {
                Loc.Changed -= OnLangChanged;
                Loc.SetLanguage(UiLanguage.En, notify: false);
            }

            // ===== 4. Loc 核心词条与专有名词保留校验 =====
            Loc.SetLanguage(UiLanguage.En, notify: false);
            var enCoreOk = Loc.Settings.WindowTitle == "Shima Settings"
                && Loc.Settings.NavGeneral == "General"
                && Loc.Settings.NavAbout == "About & data"
                && !string.IsNullOrWhiteSpace(Loc.Settings.PulseHint)
                && !string.IsNullOrWhiteSpace(Loc.Settings.LyricsHint)
                && !string.IsNullOrWhiteSpace(Loc.Settings.WeatherHint)
                && !string.IsNullOrWhiteSpace(Loc.Settings.RegionHint)
                && Loc.Settings.OpenFolderHint.Contains("config.json", StringComparison.Ordinal)
                && Loc.Settings.EarDetectionLabel.Contains("AirPods", StringComparison.Ordinal)
                && Loc.Settings.ModuleAgyQuotaLabel.Contains("AGY", StringComparison.Ordinal)
                && Loc.Tray.StatePillMode == "Pill"
                && Loc.Tray.StateDotMode == "Dot"
                && Loc.Tray.QuitShima == "Quit Shima"
                && Loc.LanguageOptionLabel(UiLanguage.En) == "English"
                && Loc.LanguageOptionLabel(UiLanguage.Zh) == "中文";

            Loc.SetLanguage(UiLanguage.Zh, notify: false);
            var zhCoreOk = Loc.Settings.WindowTitle == "Shima 设置"
                && Loc.Settings.NavGeneral == "通用"
                && Loc.Settings.NavAbout == "关于与数据"
                && !string.IsNullOrWhiteSpace(Loc.Settings.PulseHint)
                && !string.IsNullOrWhiteSpace(Loc.Settings.LyricsHint)
                && !string.IsNullOrWhiteSpace(Loc.Settings.WeatherHint)
                && !string.IsNullOrWhiteSpace(Loc.Settings.RegionHint)
                && Loc.Settings.OpenFolderHint.Contains("config.json", StringComparison.Ordinal)
                && Loc.Settings.EarDetectionLabel.Contains("AirPods", StringComparison.Ordinal)
                && Loc.Settings.ModuleAgyQuotaLabel.Contains("AGY", StringComparison.Ordinal)
                && Loc.Tray.StatePillMode == "胶囊态"
                && Loc.Tray.StateDotMode == "灵动点"
                && Loc.Tray.QuitShima == "退出 Shima"
                && Loc.LanguageOptionLabel(UiLanguage.En) == "English"
                && Loc.LanguageOptionLabel(UiLanguage.Zh) == "中文";

            Check("Loc 双语词条完整且专有名词（Shima/AirPods/AGY/config.json）原样保留",
                enCoreOk && zhCoreOk,
                $"enCoreOk={enCoreOk}, zhCoreOk={zhCoreOk}");

            // ===== 5. PowerSaverService & PowerProvider 双语联动与热刷新 =====
            Loc.SetLanguage(UiLanguage.En, notify: false);
            using var fakeSaverBackend = new FakePowerSaverBackend();
            using var saver = new PowerSaverService(fakeSaverBackend, _ => true);
            var saverEvents = new List<PowerSaverState>();
            saver.StateChanged += s => saverEvents.Add(s);
            saver.Start();

            var fakePowerStatus = new NativeMethods.SYSTEM_POWER_STATUS
            {
                ACLineStatus = 0,
                BatteryFlag = 1,
                BatteryLifePercent = 84,
                BatteryLifeTime = 7200,
            };
            using var power = new PowerProvider(
                airPods: null,
                powerStatusReader: () => (true, fakePowerStatus),
                pollInterval: TimeSpan.FromHours(1),
                powerSaver: saver);
            var powerStatusEvents = 0;
            power.StatusChanged += () => Interlocked.Increment(ref powerStatusEvents);
            power.StartAsync().GetAwaiter().GetResult();

            var enPowerPeek = power.BuildPeek();
            var enSaverHint = saver.StatusHint;

            Loc.SetLanguage(UiLanguage.Zh);
            var zhPowerPeek = power.BuildPeek();
            var zhSaverHint = saver.StatusHint;
            var eventsAfterSwitch = Volatile.Read(ref powerStatusEvents);

            power.Stop();
            saver.Stop();
            var saverCountBeforeStopSwitch = saverEvents.Count;
            Loc.SetLanguage(UiLanguage.En);
            var eventsAfterStop = Volatile.Read(ref powerStatusEvents);

            Check("PowerSaverService & PowerProvider En <-> Zh 实时刷新且 Stop 后不泄漏事件",
                enPowerPeek?.Title == "Battery 84%"
                && enPowerPeek.Subtitle == "About 2 h 0 min left"
                && enSaverHint.Contains("Energy Saver", StringComparison.Ordinal)
                && zhPowerPeek?.Title == "电池 84%"
                && zhPowerPeek.Subtitle == "约剩 2 小时 0 分钟"
                && zhSaverHint.Contains("节能模式", StringComparison.Ordinal)
                && saverEvents.Count >= 1
                && saverEvents.Count == saverCountBeforeStopSwitch
                && eventsAfterSwitch >= 1
                && eventsAfterStop == eventsAfterSwitch,
                $"en={enPowerPeek?.Title}/{enPowerPeek?.Subtitle}, zh={zhPowerPeek?.Title}/{zhPowerPeek?.Subtitle}, saverEv={saverEvents.Count}, pwrEv={eventsAfterSwitch}->{eventsAfterStop}");

            // ===== 6. RecentMediaStore 相对时间双语 =====
            var refNow = new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.FromHours(8));
            Loc.SetLanguage(UiLanguage.En, notify: false);
            var enRelOk = RecentMediaStore.FormatRelativeTime(refNow.AddSeconds(-20), refNow) == "Just now"
                && RecentMediaStore.FormatRelativeTime(refNow.AddMinutes(-5), refNow) == "5m ago"
                && RecentMediaStore.FormatRelativeTime(refNow.AddHours(-2), refNow) == "2h ago"
                && RecentMediaStore.FormatRelativeTime(refNow.AddDays(-1), refNow) == "Yesterday"
                && RecentMediaStore.FormatRelativeTime(new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.FromHours(8)), refNow) == "Nov 25"
                && RecentMediaStore.FormatRelativeTime(new DateTimeOffset(2025, 12, 20, 10, 0, 0, TimeSpan.FromHours(8)), refNow) == "Dec 20, 2025";

            Loc.SetLanguage(UiLanguage.Zh, notify: false);
            var zhRelOk = RecentMediaStore.FormatRelativeTime(refNow.AddSeconds(-20), refNow) == "刚刚"
                && RecentMediaStore.FormatRelativeTime(refNow.AddMinutes(-5), refNow) == "5分钟前"
                && RecentMediaStore.FormatRelativeTime(refNow.AddHours(-2), refNow) == "2小时前"
                && RecentMediaStore.FormatRelativeTime(refNow.AddDays(-1), refNow) == "昨天"
                && RecentMediaStore.FormatRelativeTime(new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.FromHours(8)), refNow) == "11月25日"
                && RecentMediaStore.FormatRelativeTime(new DateTimeOffset(2025, 12, 20, 10, 0, 0, TimeSpan.FromHours(8)), refNow) == "2025年12月20日";

            Check("RecentMediaStore.FormatRelativeTime En <-> Zh 精确匹配",
                enRelOk && zhRelOk,
                $"enRelOk={enRelOk}, zhRelOk={zhRelOk}");

            // ===== 7. Weather 双语 =====
            var rainNow = new RainOutlook
            {
                RainingNow = true,
                Duration = TimeSpan.FromMinutes(45),
                DurationIsFloor = true,
                PeakMm = 0.8,
                Window = TimeSpan.FromHours(2),
            };
            var dryOutlook = new RainOutlook
            {
                RainingNow = false,
                StartsIn = null,
                Window = TimeSpan.FromHours(2),
            };
            Loc.SetLanguage(UiLanguage.En, notify: false);
            var enRain = Weather.Describe(rainNow);
            var enDry = Weather.Describe(dryOutlook);
            var enCode = Weather.DescribeCode(0);
            var enAlertEmpty = Weather.SplitAlertTitle("");
            var enAlertReal = Weather.SplitAlertTitle("辽宁省沈阳市气象台发布暴雨黄色预警信号");

            Loc.SetLanguage(UiLanguage.Zh, notify: false);
            var zhRain = Weather.Describe(rainNow);
            var zhDry = Weather.Describe(dryOutlook);
            var zhCode = Weather.DescribeCode(0);
            var zhAlertEmpty = Weather.SplitAlertTitle("");

            Check("Weather DescribeCode / Describe / SplitAlertTitle En <-> Zh 正确",
                enCode == "Clear"
                && enRain.Title == "Moderate rain now"
                && enRain.Detail == "at least 45 min more"
                && enDry.Title == "No rain"
                && enAlertEmpty.Kind == "Weather Alert"
                && enAlertReal == ("暴雨黄色", "辽宁省沈阳市")
                && zhCode == "晴"
                && zhRain.Title == "正在下中雨"
                && zhRain.Detail == "至少还要 45 分钟"
                && zhDry.Title == "无降水"
                && zhAlertEmpty.Kind == "气象预警",
                $"en=({enCode},{enRain.Title},{enRain.Detail}), zh=({zhCode},{zhRain.Title},{zhRain.Detail})");

            // ===== 8. AGY Quota & Shelf & Clock 双语 =====
            const long baseMs = 1_760_000_000_000L;
            var sampleTime = new DateTime(2026, 11, 23, 11, 14, 0);
            var textEntry = new ShelfEntry { Kind = ShelfKind.Text, Text = "Hello", At = sampleTime };
            var imgEntry = new ShelfEntry { Kind = ShelfKind.Image, At = sampleTime };
            var missingFile = new ShelfEntry { Kind = ShelfKind.File, Text = Path.Combine(tempDir, "not-there.bin"), At = sampleTime };

            Loc.SetLanguage(UiLanguage.En, notify: false);
            var enAgyOk = AgyQuotaFormat.FormatCountdown(null, baseMs, isReset: true) == "Ready"
                && AgyQuotaFormat.FormatCountdown(baseMs + (4 * 60 + 27) * 60_000L, baseMs, isReset: false) == "4h 27m"
                && AgyQuotaFormat.FormatRelativeSync(null, baseMs) == "Not synced"
                && AgyQuotaFormat.FormatRelativeSync(baseMs - 120_000L, baseMs) == "2m ago"
                && AgyQuotaProvider.FormatRunningTitle(null, null) == "AGY Quota";
            var enShelfOk = textEntry.Detail == "5 chars · 11:14"
                && imgEntry.Title == "Image"
                && imgEntry.Detail == "Image · click to copy"
                && missingFile.Detail == "missing";
            var enClockSub = ClockProvider.FormatSubtitle(sampleTime);

            Loc.SetLanguage(UiLanguage.Zh, notify: false);
            var zhAgyOk = AgyQuotaFormat.FormatCountdown(null, baseMs, isReset: true) == "就绪"
                && AgyQuotaFormat.FormatCountdown(baseMs + (4 * 60 + 27) * 60_000L, baseMs, isReset: false) == "4时27分"
                && AgyQuotaFormat.FormatRelativeSync(null, baseMs) == "未同步"
                && AgyQuotaFormat.FormatRelativeSync(baseMs - 120_000L, baseMs) == "2分钟前"
                && AgyQuotaProvider.FormatRunningTitle(null, null) == "AGY 额度";
            var zhShelfOk = textEntry.Detail == "5 字 · 11:14"
                && imgEntry.Title == "图片"
                && imgEntry.Detail == "图片 · 点击复制"
                && missingFile.Detail == "文件不存在";
            var zhClockSub = ClockProvider.FormatSubtitle(sampleTime);

            // 验证 ClockProvider 监听 Loc.Changed 立即重发并在 Stop 后退订
            Loc.SetLanguage(UiLanguage.En, notify: false);
            var clockSubs = new List<string>();
            using var clockGate = new ManualResetEventSlim();
            using var clock = new ClockProvider();
            clock.ActivityChanged += act =>
            {
                if (act?.Subtitle is { } s)
                {
                    lock (clockSubs) clockSubs.Add(s);
                    clockGate.Set();
                }
            };
            clock.StartAsync().GetAwaiter().GetResult();
            clockGate.Wait(2000);
            clockGate.Reset();
            Loc.SetLanguage(UiLanguage.Zh);
            var clockReemitted = clockGate.Wait(2000);
            clock.Stop();
            int clockCountAtStop;
            lock (clockSubs) clockCountAtStop = clockSubs.Count;
            Loc.SetLanguage(UiLanguage.En);
            int clockCountAfterStop;
            lock (clockSubs) clockCountAfterStop = clockSubs.Count;

            Check("AGY Quota / ShelfStore / ClockProvider En <-> Zh 正确且 Clock 实时响应切换",
                enAgyOk && zhAgyOk && enShelfOk && zhShelfOk
                && enClockSub == "Nov 23 · Monday"
                && zhClockSub == "11月23日 · 星期一"
                && clockReemitted
                && clockCountAfterStop == clockCountAtStop,
                $"agy=({enAgyOk},{zhAgyOk}) shelf=({enShelfOk},{zhShelfOk}) clk=({enClockSub}->{zhClockSub}) reemit={clockReemitted}");

            // ===== 9. SettingsWindow & TrayMenuWindow STA 实时切换与关闭退订 =====
            var staError = (string?)null;
            var staOk = false;
            var staDetail = "";
            var sta = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                    {
                        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    }

                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    var cfg = new AppConfig
                    {
                        Language = UiLanguage.En,
                        MediaEnabled = true,
                        ShelfEnabled = true,
                        AirPodsEnabled = true,
                        DotMode = false,
                        LyricTranslation = LyricTranslationMode.Both,
                    };

                    SettingsBridge? bridgeRef = null;
                    var bridge = new SettingsBridge
                    {
                        Config = cfg,
                        ToggleExpanded = () => { },
                        Exit = () => { },
                        SetDotMode = v => { cfg.DotMode = v; bridgeRef?.NotifyChanged(); },
                        ResetPosition = () => { },
                        OpenClipboardShelf = () => { },
                        OpenFilesShelf = () => { },
                        SetMedia = v => { cfg.MediaEnabled = v; bridgeRef?.NotifyChanged(); },
                        SetAirPodsEnabled = v => { cfg.AirPodsEnabled = v; bridgeRef?.NotifyChanged(); },
                        SetShelfEnabled = v => { cfg.ShelfEnabled = v; bridgeRef?.NotifyChanged(); },
                        IsProviderEnabled = id => cfg.IsProviderEnabled(id),
                        SetProviderEnabled = (_, _) => { },
                        SetPulse = _ => { },
                        SetAirPodsEarDetection = _ => { },
                        SetLyrics = _ => { },
                        SetLyricTranslation = v => cfg.LyricTranslation = v,
                        SetLyricOffset = v => cfg.LyricOffsetMs = v,
                        SetWeather = _ => { },
                        SetLocation = (_, _, _) => { },
                        SetLanguage = lang =>
                        {
                            cfg.Language = lang;
                            Loc.SetLanguage(lang);
                            bridgeRef?.NotifyChanged();
                        },
                        HotkeyLabel = k => k == HotkeyKind.Expand ? "Ctrl+Alt+I" : "Ctrl+Alt+O",
                        SetHotkey = (_, combo) => combo,
                        SubscribeHotkeyFired = _ => { },
                        UnsubscribeHotkeyFired = _ => { },
                        SetAutoStart = _ => true,
                        AutoStartEnabled = () => false,
                        SetStartMenu = _ => true,
                        StartMenuRegistered = () => false,
                        OpenConfigFolder = () => { },
                        Providers =
                        [
                            new ProviderToggle("power", "Power", _ => { }),
                            new ProviderToggle("volume", "Volume", _ => { }),
                            new ProviderToggle("usb", "USB Drives", _ => { }),
                            new ProviderToggle("network", "Network", _ => { }),
                        ],
                    };
                    bridgeRef = bridge;

                    var settings = new SettingsWindow(bridge);
                    var tray = new TrayMenuWindow(bridge);
                    try
                    {
                        settings.SelectTabForTest(0);
                        FlushDispatcher();
                        var langIndEn = FindIndicatorWidth(settings.LangSegRoot);

                        settings.SelectTabForTest(2);
                        FlushDispatcher();
                        var segIndEn = FindIndicatorWidth(settings.SegRoot);

                        _ = tray.PrepareForRenderTest();
                        FlushDispatcher();

                        var enUiOk = settings.Title == "Shima Settings"
                            && (settings.NavGeneral.Content as string) == "General"
                            && tray.StatePillText.Text == "Pill"
                            && langIndEn > 20.0
                            && segIndEn > 40.0;

                        // 通过 bridge 实时切换到中文
                        bridge.ApplyLanguage(UiLanguage.Zh);
                        FlushDispatcher();
                        settings.SelectTabForTest(0);
                        FlushDispatcher();
                        var langIndZh = FindIndicatorWidth(settings.LangSegRoot);

                        settings.SelectTabForTest(2);
                        FlushDispatcher();
                        var segIndZh = FindIndicatorWidth(settings.SegRoot);

                        _ = tray.PrepareForRenderTest();
                        FlushDispatcher();

                        var zhUiOk = settings.Title == "Shima 设置"
                            && (settings.NavGeneral.Content as string) == "通用"
                            && tray.StatePillText.Text == "胶囊态"
                            && langIndZh > 20.0
                            && segIndZh > 40.0;

                        // 切回英文
                        bridge.ApplyLanguage(UiLanguage.En);
                        FlushDispatcher();
                        var backEnUiOk = settings.Title == "Shima Settings"
                            && tray.StatePillText.Text == "Pill";

                        staOk = enUiOk && zhUiOk && backEnUiOk;
                        staDetail = $"enUi={enUiOk}(langW={langIndEn:F1},segW={segIndEn:F1}), zhUi={zhUiOk}(langW={langIndZh:F1},segW={segIndZh:F1}), backEn={backEnUiOk}";
                    }
                    finally
                    {
                        settings.Close();
                        tray.CloseMenu();
                    }

                    // 关闭后再切换语言，验证退订干净不抛异常
                    Loc.SetLanguage(UiLanguage.Zh);
                    FlushDispatcher();
                    Loc.SetLanguage(UiLanguage.En);
                    FlushDispatcher();
                }
                catch (Exception ex)
                {
                    staError = $"{ex.GetType().Name}: {ex.Message}";
                    staOk = false;
                }
            });

            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            if (!sta.Join(20_000))
            {
                staOk = false;
                staError = "STA 线程超时";
            }

            Check("SettingsWindow & TrayMenuWindow STA 实时 En <-> Zh 切换、双分段条重算与关闭退订无异常",
                staOk && staError is null,
                staError ?? staDetail);
        }
        finally
        {
            Loc.SetLanguage(prevLang == UiLanguage.Zh ? UiLanguage.En : UiLanguage.En, notify: false);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static double FindIndicatorWidth(Grid segRoot)
    {
        foreach (UIElement child in segRoot.Children)
        {
            if (child is Border border) return border.Width;
        }
        return 0;
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private sealed class FakePowerSaverBackend : IPowerSaverBackend
    {
        public PowerSaverHardwareSnapshot ReadSnapshot() => new(
            HasSystemPower: true,
            HasBattery: true,
            IsOnAcPower: false,
            BatteryPercent: 84,
            LegacyBatterySaverFlag: false,
            WinRtEnergySaverOn: false,
            SupportsWnfEnergySaver: true,
            WnfEnergySaverOn: false,
            DcThresholdPercent: 20,
            CanWriteDcThreshold: true);

        public bool TrySetWnfEnergySaver(bool enable, out int errorCode) { errorCode = 0; return true; }
        public bool TryReadDcThreshold(out uint threshold) { threshold = 20; return true; }
        public bool TryWriteDcThreshold(uint threshold, out uint errorCode) { errorCode = 0; return true; }
        public void Subscribe(Action onChanged) { }
        public void Unsubscribe() { }
        public void Dispose() { }
    }
}
