using System.IO;
using System.Windows;
using System.Windows.Threading;
using Shima;
using Shima.Contracts;
using Shima.Core;
using Shima.Interop;
using Shima.Providers;

namespace WeatherProbe;

public static class ModuleToggleTests
{
    public static bool Run()
    {
        Console.WriteLine("=== 模块开关与动态工具栏自检（AppConfig + AgyQuotaProvider + IslandToolbar）===");
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine($"  ✓ {name}"); }
            else { fail++; Console.WriteLine($"  ✗ {name} —— {detail}"); }
        }

        // ---- 1. AppConfig 默认值与旧版 config.json 向后兼容 ----
        {
            var fresh = new AppConfig();
            var defaultsOk = fresh.MediaEnabled && fresh.AirPodsEnabled && fresh.ShelfEnabled;

            var tmpDir = Path.Combine(Path.GetTempPath(), "shima-modtest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tmpDir);
                var legacyPath = Path.Combine(tmpDir, "legacy.json");
                File.WriteAllText(legacyPath, """{"DotMode":true,"PulseEnabled":false,"WeatherEnabled":true}""");
                var loadedLegacy = AppConfig.LoadFromFile(legacyPath);
                var legacyOk = loadedLegacy.DotMode
                    && !loadedLegacy.PulseEnabled
                    && loadedLegacy.WeatherEnabled
                    && loadedLegacy.MediaEnabled
                    && loadedLegacy.AirPodsEnabled
                    && loadedLegacy.ShelfEnabled;

                Check("AppConfig 模块开关默认全开且兼容无新字段的旧版 config.json",
                    defaultsOk && legacyOk,
                    $"defaults=({fresh.MediaEnabled},{fresh.AirPodsEnabled},{fresh.ShelfEnabled}), legacy=({loadedLegacy.MediaEnabled},{loadedLegacy.AirPodsEnabled},{loadedLegacy.ShelfEnabled})");
            }
            finally
            {
                TryDeleteDirectory(tmpDir);
            }
        }

        // ---- 2. AppConfig JSON 持久化往返（隔离临时文件，不碰真实 %APPDATA%）----
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), "shima-modtest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tmpDir);
                var cfgPath = Path.Combine(tmpDir, "config.json");

                var cfg = new AppConfig
                {
                    MediaEnabled = false,
                    AirPodsEnabled = false,
                    ShelfEnabled = false,
                    WeatherEnabled = true,
                };
                cfg.Providers[AgyQuotaProvider.ProviderKey] = false;
                cfg.Providers["power"] = false;
                cfg.Providers["volume"] = true;
                cfg.SaveToFile(cfgPath);

                var reloaded = AppConfig.LoadFromFile(cfgPath);
                var roundTripOk = !reloaded.MediaEnabled
                    && !reloaded.AirPodsEnabled
                    && !reloaded.ShelfEnabled
                    && reloaded.WeatherEnabled
                    && !reloaded.IsProviderEnabled(AgyQuotaProvider.ProviderKey, defaultEnabled: true)
                    && !reloaded.IsProviderEnabled("power")
                    && reloaded.IsProviderEnabled("volume");

                Check("AppConfig 模块开关与 Providers 覆盖项 JSON 往返持久化准确",
                    roundTripOk,
                    $"media={reloaded.MediaEnabled}, airpods={reloaded.AirPodsEnabled}, shelf={reloaded.ShelfEnabled}, agy={reloaded.IsProviderEnabled(AgyQuotaProvider.ProviderKey, true)}, power={reloaded.IsProviderEnabled("power")}");
            }
            finally
            {
                TryDeleteDirectory(tmpDir);
            }
        }

        // ---- 3. IsProviderEnabled(id, defaultEnabled) 智能默认与显式覆盖 ----
        {
            var cfg = new AppConfig();
            var missingDefaultFalse = !cfg.IsProviderEnabled(AgyQuotaProvider.ProviderKey, defaultEnabled: false);
            var missingDefaultTrue = cfg.IsProviderEnabled(AgyQuotaProvider.ProviderKey, defaultEnabled: true);
            var missingSingleArg = cfg.IsProviderEnabled(AgyQuotaProvider.ProviderKey);

            var smartOffWithoutInstall = !Shima.App.ResolveEffectiveProviderEnabled(cfg, AgyQuotaProvider.ProviderKey, hasLocalAgyInstall: false);
            var smartOnWithInstall = Shima.App.ResolveEffectiveProviderEnabled(cfg, AgyQuotaProvider.ProviderKey, hasLocalAgyInstall: true);

            // 显式开启应压过 defaultEnabled: false
            cfg.Providers[AgyQuotaProvider.ProviderKey] = true;
            var explicitOnOverridesFalse = cfg.IsProviderEnabled(AgyQuotaProvider.ProviderKey, defaultEnabled: false)
                && Shima.App.ResolveEffectiveProviderEnabled(cfg, AgyQuotaProvider.ProviderKey, hasLocalAgyInstall: false);

            // 显式关闭应压过 defaultEnabled: true
            cfg.Providers[AgyQuotaProvider.ProviderKey] = false;
            var explicitOffOverridesTrue = !cfg.IsProviderEnabled(AgyQuotaProvider.ProviderKey, defaultEnabled: true)
                && !Shima.App.ResolveEffectiveProviderEnabled(cfg, AgyQuotaProvider.ProviderKey, hasLocalAgyInstall: true);

            // clipboard 同时受 ShelfEnabled 门控
            var clipWhenShelfOn = Shima.App.ResolveEffectiveProviderEnabled(cfg, "clipboard", hasLocalAgyInstall: false);
            cfg.ShelfEnabled = false;
            var clipWhenShelfOff = !Shima.App.ResolveEffectiveProviderEnabled(cfg, "clipboard", hasLocalAgyInstall: false);

            Check("IsProviderEnabled(id, defaultEnabled) 智能默认值与显式用户覆盖优先序正确",
                missingDefaultFalse && missingDefaultTrue && missingSingleArg
                && smartOffWithoutInstall && smartOnWithInstall
                && explicitOnOverridesFalse && explicitOffOverridesTrue
                && clipWhenShelfOn && clipWhenShelfOff,
                $"defF={missingDefaultFalse}, defT={missingDefaultTrue}, 1arg={missingSingleArg}, smartOff={smartOffWithoutInstall}, smartOn={smartOnWithInstall}, expOn={explicitOnOverridesFalse}, expOff={explicitOffOverridesTrue}, clipOn={clipWhenShelfOn}, clipOff={clipWhenShelfOff}");
        }

        // ---- 4. AgyQuotaProvider.HasLocalInstall() 无异常且目录探测准确 ----
        {
            Exception? liveEx = null;
            try
            {
                _ = AgyQuotaProvider.HasLocalInstall();
            }
            catch (Exception ex)
            {
                liveEx = ex;
            }

            var tmpProfile = Path.Combine(Path.GetTempPath(), "shima-agyinstall-" + Guid.NewGuid().ToString("N"));
            bool emptyFalse = false, rootTrue = false, powertoolsTrue = false, invalidFalse = false;
            try
            {
                Directory.CreateDirectory(tmpProfile);
                emptyFalse = !AgyQuotaProvider.HasLocalInstallIn(tmpProfile);

                var agyRoot = Path.Combine(tmpProfile, ".gemini", "antigravity");
                Directory.CreateDirectory(agyRoot);
                rootTrue = AgyQuotaProvider.HasLocalInstallIn(tmpProfile);

                var powertoolsDir = Path.Combine(agyRoot, "plugin_data", "agy-powertools");
                Directory.CreateDirectory(powertoolsDir);
                powertoolsTrue = AgyQuotaProvider.HasLocalInstallIn(tmpProfile);

                invalidFalse = !AgyQuotaProvider.HasLocalInstallIn(null)
                    && !AgyQuotaProvider.HasLocalInstallIn("")
                    && !AgyQuotaProvider.HasLocalInstallIn("\0invalid");
            }
            finally
            {
                TryDeleteDirectory(tmpProfile);
            }

            Check("AgyQuotaProvider.HasLocalInstall() 不抛异常且准确探测本机 AGY 目录",
                liveEx is null && emptyFalse && rootTrue && powertoolsTrue && invalidFalse,
                $"liveEx={liveEx?.Message ?? "none"}, empty={emptyFalse}, root={rootTrue}, pt={powertoolsTrue}, invalid={invalidFalse}");
        }

        // ---- 5. SettingsBridge 向后兼容：只填旧 required 字段可构造且新委托默认安全 ----
        {
            Exception? bridgeEx = null;
            bool defaultProviderTrue = false;
            try
            {
                var bridge = new SettingsBridge
                {
                    Config = new AppConfig(),
                    ToggleExpanded = () => { },
                    Exit = () => { },
                    SetDotMode = _ => { },
                    SetPulse = _ => { },
                    SetAirPodsEarDetection = _ => { },
                    SetLyrics = _ => { },
                    SetLyricTranslation = _ => { },
                    SetLyricOffset = _ => { },
                    SetWeather = _ => { },
                    SetLocation = (_, _, _) => { },
                    HotkeyLabel = _ => null,
                    SetHotkey = (_, _) => null,
                    SubscribeHotkeyFired = _ => { },
                    UnsubscribeHotkeyFired = _ => { },
                    SetAutoStart = _ => false,
                    AutoStartEnabled = () => false,
                    SetStartMenu = _ => false,
                    StartMenuRegistered = () => false,
                    OpenConfigFolder = () => { },
                };

                bridge.SetMedia(false);
                bridge.SetAirPodsEnabled(false);
                bridge.SetShelfEnabled(false);
                defaultProviderTrue = bridge.IsProviderEnabled("power");
                bridge.SetProviderEnabled("agy-quota", false);
                bridge.ResetPosition();
                bridge.OpenClipboardShelf();
                bridge.OpenFilesShelf();
            }
            catch (Exception ex)
            {
                bridgeEx = ex;
            }

            Check("SettingsBridge 新增属性具备安全默认委托且保持向后兼容",
                bridgeEx is null && defaultProviderTrue,
                $"ex={bridgeEx?.Message ?? "none"}, defaultProvider={defaultProviderTrue}");
        }

        // ---- 6. STA WPF：IslandToolbar.BindViews 移除已锁定模块时立刻解锁并恢复正常仲裁 ----
        {
            string? staError = null;
            bool initialOk = false, lockedAgyOk = false, unpinnedOnRemoveOk = false,
                keptWhenOtherRemovedOk = false, unpinnedPowerOk = false;
            string detail = "";

            var sta = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                    {
                        var app = new Application
                        {
                            ShutdownMode = ShutdownMode.OnExplicitShutdown,
                        };
                        app.Resources["IconFont"] = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                        app.Resources["UiFont"] = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
                    }

                    var rawPower = new NativeMethods.SYSTEM_POWER_STATUS
                    {
                        ACLineStatus = 1,
                        BatteryFlag = 8,
                        BatteryLifePercent = 82,
                        BatteryLifeTime = -1,
                    };

                    using var scheduler = new ActivityScheduler();
                    var clock = new ClockProvider();
                    using var power = new PowerProvider(
                        airPods: null,
                        powerStatusReader: () => (true, rawPower),
                        pollInterval: TimeSpan.FromHours(1));

                    scheduler.Register(clock);
                    scheduler.Register(power);
                    clock.StartAsync().GetAwaiter().GetResult();
                    power.StartAsync().GetAwaiter().GetResult();

                    var agyPeek = new IslandActivity
                    {
                        Id = "agy-quota:test-peek",
                        ProviderId = AgyQuotaProvider.ProviderKey,
                        Priority = ActivityPriority.High,
                        Glyph = "\uE9D9",
                        Title = "G4 Neon",
                        Subtitle = "G 5h 72%",
                        WantsMainSlot = true,
                    };

                    var clockView = new IslandView("\uE823", "Clock", clock.Id, () => null);
                    var batteryView = new IslandView("\uE83E", "Battery", power.Id, power.BuildPeek);
                    var agyView = new IslandView("\uE9D9", "AGY Quota", AgyQuotaProvider.ProviderKey, () => agyPeek);

                    var win = new IslandWindow();
                    try
                    {
                        win.BindScheduler(scheduler);
                        win.BindPower(power);

                        // 初始绑定 3 个视图
                        win.BindViews([clockView, batteryView, agyView]);
                        FlushDispatcher(DispatcherPriority.Background);
                        initialOk = win.ToolbarViewCountForTest == 3
                            && win.LockedViewIdForTest is null
                            && win.PeekingProviderIdForTest is null;

                        // 钉住 AGY Quota 视图
                        win.SetPeekForTest(agyView);
                        FlushDispatcher(DispatcherPriority.Background);
                        lockedAgyOk = string.Equals(win.LockedViewIdForTest, AgyQuotaProvider.ProviderKey, StringComparison.Ordinal)
                            && string.Equals(win.PeekingProviderIdForTest, AgyQuotaProvider.ProviderKey, StringComparison.Ordinal)
                            && string.Equals(scheduler.Peek()?.ProviderId, AgyQuotaProvider.ProviderKey, StringComparison.Ordinal);

                        // 动态关闭 AGY 模块：从 BindViews 移除后必须立刻解锁并切回 Clock 正常仲裁
                        win.BindViews([clockView, batteryView]);
                        FlushDispatcher(DispatcherPriority.Background);
                        unpinnedOnRemoveOk = win.ToolbarViewCountForTest == 2
                            && win.LockedViewIdForTest is null
                            && win.PeekingProviderIdForTest is null
                            && string.Equals(scheduler.Peek()?.ProviderId, clock.Id, StringComparison.Ordinal);

                        // 钉住 Battery 后，仅重新增删其他无关视图时 Battery 锁定应保持不变
                        win.SetPeekForTest(batteryView);
                        FlushDispatcher(DispatcherPriority.Background);
                        win.BindViews([clockView, batteryView, agyView]);
                        FlushDispatcher(DispatcherPriority.Background);
                        keptWhenOtherRemovedOk = win.ToolbarViewCountForTest == 3
                            && string.Equals(win.LockedViewIdForTest, power.Id, StringComparison.Ordinal)
                            && string.Equals(win.PeekingProviderIdForTest, power.Id, StringComparison.Ordinal)
                            && string.Equals(scheduler.Peek()?.ProviderId, power.Id, StringComparison.Ordinal);

                        // 再把 Battery 也移除：立即解锁回到 Clock
                        win.BindViews([clockView]);
                        FlushDispatcher(DispatcherPriority.Background);
                        unpinnedPowerOk = win.ToolbarViewCountForTest == 1
                            && win.LockedViewIdForTest is null
                            && win.PeekingProviderIdForTest is null
                            && string.Equals(scheduler.Peek()?.ProviderId, clock.Id, StringComparison.Ordinal);

                        detail = $"init={initialOk}, lockAgy={lockedAgyOk}, unpinAgy={unpinnedOnRemoveOk}, keepBat={keptWhenOtherRemovedOk}, unpinBat={unpinnedPowerOk}, winner={scheduler.Peek()?.ProviderId ?? "null"}";
                    }
                    finally
                    {
                        win.Close();
                        clock.Stop();
                    }
                }
                catch (Exception ex)
                {
                    staError = ex.ToString();
                }
            });

            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            if (!sta.Join(15_000))
                staError = "STA 线程超时";

            Check("STA UI：IslandToolbar.BindViews 移除已锁定模块时干净解锁回正常仲裁，无关变动不误解锁",
                staError is null && initialOk && lockedAgyOk && unpinnedOnRemoveOk && keptWhenOtherRemovedOk && unpinnedPowerOk,
                staError ?? detail);
        }

        // ---- 7. App.ResolveToolbarViewIds：凡在设置中关闭的模块一律不出现在底栏 ----
        {
            var allOn = new AppConfig
            {
                MediaEnabled = true,
                WeatherEnabled = true,
                ShelfEnabled = true,
            };
            var fullIds = Shima.App.ResolveToolbarViewIds(allOn, hasLocalAgyInstall: true);
            var fullOk = fullIds.SequenceEqual(["media", "weather", "clock", "power", AgyQuotaProvider.ProviderKey, "shelf:clipboard", "shelf:files"])
                && allOn.SetToolbarItemVisible("plugins", true)
                && Shima.App.ResolveToolbarViewIds(allOn, hasLocalAgyInstall: true).SequenceEqual([.. fullIds, "plugins"]);

            var weatherOff = new AppConfig { MediaEnabled = true, WeatherEnabled = false, ShelfEnabled = true };
            var weatherOffOk = !Shima.App.ResolveToolbarViewIds(weatherOff, hasLocalAgyInstall: true).Contains("weather");

            var clipOff = new AppConfig { MediaEnabled = true, WeatherEnabled = true, ShelfEnabled = true };
            clipOff.Providers["clipboard"] = false;
            var clipOffIds = Shima.App.ResolveToolbarViewIds(clipOff, hasLocalAgyInstall: true);
            var clipOffOk = !clipOffIds.Contains("shelf:clipboard") && clipOffIds.Contains("shelf:files");

            var shelfOff = new AppConfig { MediaEnabled = true, WeatherEnabled = true, ShelfEnabled = false };
            var shelfOffIds = Shima.App.ResolveToolbarViewIds(shelfOff, hasLocalAgyInstall: true);
            var shelfOffOk = !shelfOffIds.Contains("shelf:clipboard") && !shelfOffIds.Contains("shelf:files");

            var agyOff = new AppConfig { MediaEnabled = true, WeatherEnabled = true, ShelfEnabled = true };
            agyOff.Providers[AgyQuotaProvider.ProviderKey] = false;
            var agyOffOk = !Shima.App.ResolveToolbarViewIds(agyOff, hasLocalAgyInstall: true).Contains(AgyQuotaProvider.ProviderKey);

            var allOff = new AppConfig { MediaEnabled = false, WeatherEnabled = false, ShelfEnabled = false };
            allOff.Providers["power"] = false;
            allOff.Providers[AgyQuotaProvider.ProviderKey] = false;
            allOff.Providers["clipboard"] = false;
            var allOffIds = Shima.App.ResolveToolbarViewIds(allOff, hasLocalAgyInstall: true);
            var allOffOk = allOffIds.SequenceEqual(["clock"]);

            Check("App.ResolveToolbarViewIds：设置关闭天气/媒体/电量/AGY/剪贴板/中转站后底栏立即隐藏对应入口",
                fullOk && weatherOffOk && clipOffOk && shelfOffOk && agyOffOk && allOffOk,
                $"full={fullOk}, wxOff={weatherOffOk}, clipOff={clipOffOk}, shelfOff={shelfOffOk}, agyOff={agyOffOk}, allOff=[{string.Join(",", allOffIds)}]");
        }

        Console.WriteLine($"  {pass} 项通过，{fail} 项失败");
        return fail == 0;
    }

    private static void FlushDispatcher(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
