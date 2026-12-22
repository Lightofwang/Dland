using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shima;
using Shima.Core;
using Shima.Interop;
using Shima.Contracts;
using Shima.Providers;
using Shima.Settings;

namespace WeatherProbe;

/// <summary>
/// Wave 3 独立验证套件：全面回归 5 项新特性（多显示器目标、岛体缩放预设、全屏避让策略、
/// 浏览器媒体过滤 & 后台音乐圆球开关、右键工具栏排序与显隐、本地数据清理与 JSON 配置导入导出），
/// 并提供 2× DPI 设置页离屏截图渲染入口。
/// </summary>
public static class Wave3FeaturesTests
{
    public static (int Passed, int Failed) Run()
    {
        Console.WriteLine("=== Wave 3 五项新特性全链路回归自检（核心 / 互操作 / IslandWindow / SettingsWindow）===");
        var passed = 0;
        var failed = 0;

        void RunCase(string name, Func<(bool Ok, string Detail)> body)
        {
            try
            {
                var (ok, detail) = body();
                if (ok)
                {
                    passed++;
                    Console.WriteLine($"  ✓ {name}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"  ✗ {name} —— {detail}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  ✗ {name} —— 抛出异常 {ex.GetType().Name}: {ex.Message}");
            }
        }

        // 1. AppConfig 新字段、Toolbar 偏好、ResetSection 与安全 JSON 导入导出
        RunCase("AppConfig: 新字段默认值/缩放系数、Toolbar 排序显隐、ResetSection 与安全 JSON 往返/拒绝非法输入/保留本机字段与写盘护栏", () =>
        {
            var dir = CreateTempDir("wave3-config");
            try
            {
                var cfgPath = Path.Combine(dir, "config.json");
                var exportPath = Path.Combine(dir, "backup.json");

                var cfg = new AppConfig
                {
                    PersistencePathOverride = cfgPath,
                    HasSeenWelcome = true,
                    LastLaunchedVersion = "1.2.9",
                    LastUpdateCheckUtc = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc),
                    PowerSaverRestoreThreshold = 35,
                };

                // 默认值与缩放系数
                if (cfg.MonitorTarget != MonitorTargetMode.Primary
                    || cfg.TargetMonitorDeviceName is not null
                    || cfg.IslandScale != IslandScalePreset.Standard
                    || Math.Abs(cfg.EffectiveIslandScaleFactor - 1.00) > 1e-6
                    || Math.Abs(AppConfig.GetIslandScaleFactor(IslandScalePreset.Compact) - 0.90) > 1e-6
                    || Math.Abs(AppConfig.GetIslandScaleFactor(IslandScalePreset.Large) - 1.15) > 1e-6
                    || cfg.FullscreenBehavior != FullscreenBehavior.AutoHide
                    || cfg.IgnoreBrowserMedia
                    || !cfg.BackgroundMusicOrbEnabled
                    || cfg.ToolbarOrder.Count != 0
                    || !cfg.ToolbarHiddenItems.SequenceEqual(["plugins"]))
                {
                    return (false, "默认字段值或缩放系数不符合契约");
                }

                // 修改全部新字段与工具栏偏好（含重复/空白清洗）
                cfg.Language = UiLanguage.Zh;
                cfg.MonitorTarget = MonitorTargetMode.Specific;
                cfg.TargetMonitorDeviceName = @"  \\.\DISPLAY2  ";
                cfg.IslandScale = IslandScalePreset.Large;
                cfg.FullscreenBehavior = FullscreenBehavior.GamesOnly;
                cfg.IgnoreBrowserMedia = true;
                cfg.BackgroundMusicOrbEnabled = false;
                cfg.SetToolbarOrder(["clock", "media", "clock", "  ", "bad id", "weather"]);
                var hidPower = cfg.SetToolbarItemVisible("power", false);
                var hidDup = cfg.SetToolbarItemVisible("power", false);
                var hidWeather = cfg.SetToolbarItemVisible("weather", false);

                if (!hidPower || hidDup || !hidWeather || !cfg.IsToolbarItemHidden("power") || cfg.IsToolbarItemHidden("clock"))
                    return (false, "SetToolbarItemVisible / IsToolbarItemHidden 状态异常");

                var appliedVisible = cfg.ApplyToolbarPreferences(AppConfig.DefaultToolbarOrder, includeHidden: false);
                var appliedAll = cfg.ApplyToolbarPreferences(AppConfig.DefaultToolbarOrder, includeHidden: true);
                if (!appliedVisible.SequenceEqual(["clock", "media", "agy-quota", "shelf:clipboard", "shelf:files"])
                    || !appliedAll.SequenceEqual(["clock", "media", "weather", "power", "agy-quota", "shelf:clipboard", "shelf:files", "plugins"]))
                {
                    return (false, $"ApplyToolbarPreferences 结果不符: vis=[{string.Join(',', appliedVisible)}] all=[{string.Join(',', appliedAll)}]");
                }

                // 写盘护栏：测试模式下禁止 TryExportToFile 写入真实用户默认 config.json
                var blockedDefaultExport = false;
                try
                {
                    _ = cfg.TryExportToFile(AppConfig.DefaultFilePath, out _);
                }
                catch (InvalidOperationException)
                {
                    blockedDefaultExport = true;
                }
                if (!blockedDefaultExport)
                    return (false, "TryExportToFile 未触发默认路径写盘护栏");

                // 导出到隔离文件并往返导入到另一个实例
                var json = cfg.ExportToJson();
                if (string.IsNullOrWhiteSpace(json) || !json.Contains("GamesOnly", StringComparison.Ordinal))
                    return (false, "ExportToJson 内容异常");

                if (!cfg.TryExportToFile(exportPath, out var expErr) || !File.Exists(exportPath))
                    return (false, $"TryExportToFile 失败: {expErr}");

                var target = new AppConfig
                {
                    PersistencePathOverride = Path.Combine(dir, "target.json"),
                    IsReadOnly = true,
                    HasSeenWelcome = true,
                    LastLaunchedVersion = "1.2.10-local",
                    LastUpdateCheckUtc = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc),
                    PowerSaverRestoreThreshold = 42,
                };
                var originalSalt = target.AgyAccountKeySalt;

                if (!target.TryImportFromFile(exportPath, out var impErr))
                    return (false, $"TryImportFromFile 有效文件失败: {impErr}");

                if (target.MonitorTarget != MonitorTargetMode.Specific
                    || target.TargetMonitorDeviceName != @"\\.\DISPLAY2"
                    || target.IslandScale != IslandScalePreset.Large
                    || target.FullscreenBehavior != FullscreenBehavior.GamesOnly
                    || !target.IgnoreBrowserMedia
                    || target.BackgroundMusicOrbEnabled
                    || !target.IsToolbarItemHidden("power")
                    || !target.ToolbarOrder.SequenceEqual(["clock", "media", "weather"])
                    || !target.IsReadOnly
                    || !target.HasSeenWelcome
                    || target.LastLaunchedVersion != "1.2.10-local"
                    || target.LastUpdateCheckUtc != new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc)
                    || target.PowerSaverRestoreThreshold != 42
                    || target.PersistencePathOverride != Path.Combine(dir, "target.json"))
                {
                    return (false, "导入后用户配置未生效或本机会话/只读护栏字段被意外改写");
                }

                // 导入不含 AgyAccountKeySalt 的 JSON 时保留本机 salt
                var noSaltTarget = new AppConfig { PersistencePathOverride = Path.Combine(dir, "nosalt.json") };
                _ = noSaltTarget.GetAgyAccountKeySaltBytes();
                var keepSalt = noSaltTarget.AgyAccountKeySalt;
                if (string.IsNullOrWhiteSpace(keepSalt))
                    return (false, "初始化本机 AgyAccountKeySalt 失败");
                if (!noSaltTarget.TryImportFromJson("""{"MonitorTarget":"FollowCursor","IslandScale":"Compact","IgnoreBrowserMedia":true}""", out var noSaltErr))
                    return (false, $"局部 JSON 导入失败: {noSaltErr}");
                if (noSaltTarget.AgyAccountKeySalt != keepSalt
                    || noSaltTarget.MonitorTarget != MonitorTargetMode.FollowCursor
                    || noSaltTarget.IslandScale != IslandScalePreset.Compact
                    || !noSaltTarget.IgnoreBrowserMedia)
                {
                    return (false, $"省略 AgyAccountKeySalt 的导入未保留本机盐值或未应用字段: keep={keepSalt} got={noSaltTarget.AgyAccountKeySalt}");
                }

                // 非法与超大输入必须拒绝且不破坏现有配置
                var snapshotBeforeReject = noSaltTarget.ExportToJson();
                var rejectEmpty = !noSaltTarget.TryImportFromJson("   ", out _);
                var rejectSyntax = !noSaltTarget.TryImportFromJson("{not-json", out _);
                var rejectArray = !noSaltTarget.TryImportFromJson("[1,2,3]", out _);
                var rejectUnknown = !noSaltTarget.TryImportFromJson("""{"unrelatedKey":123}""", out _);
                var rejectMissing = !noSaltTarget.TryImportFromFile(Path.Combine(dir, "does-not-exist.json"), out _);

                var oversizeJson = "{\"WeatherRegion\":\"" + new string('x', AppConfig.MaxImportFileBytes + 32) + "\"}";
                var rejectOversizeStr = !noSaltTarget.TryImportFromJson(oversizeJson, out _);
                var oversizePath = Path.Combine(dir, "oversize.json");
                File.WriteAllText(oversizePath, oversizeJson, Encoding.UTF8);
                var rejectOversizeFile = !noSaltTarget.TryImportFromFile(oversizePath, out _);

                var untouchedAfterReject = string.Equals(snapshotBeforeReject, noSaltTarget.ExportToJson(), StringComparison.Ordinal);
                if (!rejectEmpty || !rejectSyntax || !rejectArray || !rejectUnknown || !rejectMissing
                    || !rejectOversizeStr || !rejectOversizeFile || !untouchedAfterReject)
                {
                    return (false, $"非法输入拦截不完整: empty={rejectEmpty} syntax={rejectSyntax} arr={rejectArray} unk={rejectUnknown} miss={rejectMissing} bigStr={rejectOversizeStr} bigFile={rejectOversizeFile} untouched={untouchedAfterReject}");
                }

                // ResetSection 逐页恢复默认
                cfg.ResetSection(SettingsSection.General);
                if (cfg.MonitorTarget != MonitorTargetMode.Primary
                    || cfg.TargetMonitorDeviceName is not null
                    || cfg.IslandScale != IslandScalePreset.Standard
                    || cfg.FullscreenBehavior != FullscreenBehavior.AutoHide
                    || !cfg.HasSeenWelcome)
                {
                    return (false, "ResetSection(General) 未正确重置新字段或误清 HasSeenWelcome");
                }

                cfg.ResetSection(SettingsSection.Modules);
                if (cfg.ToolbarOrder.Count != 0 || !cfg.ToolbarHiddenItems.SequenceEqual(["plugins"]))
                    return (false, "ResetSection(Modules) 未恢复工具栏默认布局");

                cfg.ResetSection(SettingsSection.Music);
                if (cfg.IgnoreBrowserMedia || !cfg.BackgroundMusicOrbEnabled)
                    return (false, "ResetSection(Music) 未重置 IgnoreBrowserMedia / BackgroundMusicOrbEnabled");

                return (true, "ok");
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 2. WindowCentering 多显示器选择与混合 DPI 物理居中坐标计算
        RunCase("WindowCentering: ResolveMonitorSelection (Primary/Specific/断线回落/FollowCursor) 与混合 DPI CalculatePhysicalTopCentered", () =>
        {
            var monitors = new List<MonitorOption>
            {
                new(@"\\.\DISPLAY2", "Display 2", IsPrimary: false, 1920, 1080),
                new(@"\\.\DISPLAY1", "Display 1", IsPrimary: true, 2880, 1920),
                new(@"\\.\DISPLAY3", "Display 3", IsPrimary: false, 3840, 2160),
            };

            var pickPrimary = WindowCentering.ResolveMonitorSelection(monitors, MonitorTargetMode.Primary, @"\\.\DISPLAY3");
            var pickSpecific = WindowCentering.ResolveMonitorSelection(monitors, MonitorTargetMode.Specific, @"  \\.\display3 ");
            var savedUnplugged = @"\\.\DISPLAY9";
            var pickFallback = WindowCentering.ResolveMonitorSelection(monitors, MonitorTargetMode.Specific, savedUnplugged);
            var pickFollow = WindowCentering.ResolveMonitorSelection(monitors, MonitorTargetMode.FollowCursor, @"\\.\DISPLAY2");
            var pickEmpty = WindowCentering.ResolveMonitorSelection([], MonitorTargetMode.Primary, null);

            if (pickPrimary?.DeviceName != @"\\.\DISPLAY1"
                || pickSpecific?.DeviceName != @"\\.\DISPLAY3"
                || pickFallback?.DeviceName != @"\\.\DISPLAY1"
                || savedUnplugged != @"\\.\DISPLAY9"
                || pickFollow?.DeviceName != @"\\.\DISPLAY1"
                || pickEmpty is not null)
            {
                return (false, $"ResolveMonitorSelection 异常: pri={pickPrimary?.DeviceName} spec={pickSpecific?.DeviceName} fb={pickFallback?.DeviceName} fc={pickFollow?.DeviceName}");
            }

            // 混合 DPI：200% 主屏 (0..2880) -> 100% 副屏 (2880..4800, 1920×1040 工作区)
            var secondary100 = new WindowCentering.MonitorWorkArea(2880, 0, 4800, 1040);
            var (leftStd, topStd) = WindowCentering.CalculatePhysicalTopCentered(secondary100, 880.0, 1.0);
            var (leftCompact, _) = WindowCentering.CalculatePhysicalTopCentered(secondary100, 792.0, 1.0);
            var (leftLarge, _) = WindowCentering.CalculatePhysicalTopCentered(secondary100, 1012.0, 1.0);

            // 150% 4K 副屏 + 顶部 60px 任务栏 (X=4800..8640, Y=60..2160)
            var monitor4k150 = new WindowCentering.MonitorWorkArea(4800, 60, 8640, 2160);
            var (left4k, top4k) = WindowCentering.CalculatePhysicalTopCentered(monitor4k150, 880.0, 1.5);
            // 880 * 1.5 = 1320px -> 4800 + (3840 - 1320) / 2 = 6060
            var (leftFallbackInvalid, topFallbackInvalid) = WindowCentering.CalculatePhysicalTopCentered(secondary100, double.NaN, -1.0);

            if (leftStd != 3400 || topStd != 0
                || leftCompact != 3444
                || leftLarge != 3334
                || left4k != 6060 || top4k != 60
                || leftFallbackInvalid != 3400 || topFallbackInvalid != 0)
            {
                return (false, $"CalculatePhysicalTopCentered 异常: std=({leftStd},{topStd}) cmp={leftCompact} lrg={leftLarge} 4k=({left4k},{top4k}) inv=({leftFallbackInvalid},{topFallbackInvalid})");
            }

            return (true, "ok");
        });

        // 3. WindowInterop.EvaluateFullscreenYield 全屏避让三模式（含多屏契约）决策矩阵
        RunCase("WindowInterop: EvaluateFullscreenYield (AutoHide / AlwaysShow / GamesOnly 多屏避让、游戏、浏览器、IDE、播放器、截屏覆层)", () =>
        {
            const NativeMethods.UserNotificationState Normal = NativeMethods.UserNotificationState.AcceptsNotifications;
            const NativeMethods.UserNotificationState Busy = NativeMethods.UserNotificationState.Busy;
            const NativeMethods.UserNotificationState D3d = NativeMethods.UserNotificationState.RunningD3dFullScreen;
            const NativeMethods.UserNotificationState Pres = NativeMethods.UserNotificationState.PresentationMode;

            // AlwaysShow：全场景永不隐藏
            var alwaysOk = !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AlwaysShow, D3d, false, true, "eldenring", "UnrealWindow", true)
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AlwaysShow, Busy, false, true, "chrome", "Chrome_WidgetWin_1")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AlwaysShow, Pres, false, true, "powerpnt", "PPTFrameClass");

            // AutoHide：同屏全屏/Busy/D3D 与系统级 PresentationMode 避让；
            // 副屏（isCoveringSameMonitor: false）Busy/D3D/无边框全屏保持可见；截屏覆层始终豁免
            var autoHideOk = !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, D3d, false, false, null, null)
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, Busy, false, false, null, null)
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, D3d, false, false, "eldenring", "UnrealWindow")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, Normal, false, false, "chrome", "Chrome_WidgetWin_1")
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, D3d, false, true, null, null)
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, Busy, false, true, null, null)
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, Normal, false, true, "chrome", "Chrome_WidgetWin_1")
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, Pres, false, false, null, null)
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, Pres, false, true, "powerpnt", "PPTFrameClass")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, D3d, isScreenshotOverlay: true, true, "ScreenClippingHost", null)
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.AutoHide, Pres, isScreenshotOverlay: true, true, "ScreenClippingHost", null);

            // GamesOnly：同屏独占 D3D / 同屏已知游戏引擎类 / 同屏反作弊 AccessDenied / 同屏未知无边框全屏 -> 避让；
            // 副屏全屏（含跨屏 D3D / Busy / 游戏）/ 同屏浏览器 F11 / IDE / 终端 / 播放器 / 截屏覆层 -> 保持显示
            var gamesYield = WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, D3d, false, true, null, null)
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Busy, false, true, "GenshinImpact", "UnityWndClass")
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, "GenshinImpact", "UnityWndClass")
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, "Palworld", "UnrealWindow")
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, null, "CustomWnd", fgProcessAccessDenied: true)
                && WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, "SomeIndieGame", "CustomGLWindow");

            var gamesKeepVisible = !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, D3d, isScreenshotOverlay: true, true, "ScreenClippingHost", null)
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, D3d, false, false, null, null)
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, D3d, false, false, "eldenring", "UnrealWindow")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, D3d, false, false, null, "CustomWnd", fgProcessAccessDenied: true)
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Busy, false, false, "chrome", "Chrome_WidgetWin_1")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Busy, false, false, "GenshinImpact", "UnityWndClass")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, false, "Palworld", "UnrealWindow")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Busy, false, true, "chrome", "Chrome_WidgetWin_1")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, "chrome.exe", "Chrome_WidgetWin_1")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, @"C:\Program Files\Microsoft\Edge\Application\msedge.exe", "Chrome_WidgetWin_1")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, "Code", "Chrome_WidgetWin_1")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, "devenv", "HwndWrapper")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, "PotPlayerMini64.exe", "PotPlayer64")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, "vlc", "Qt5QWindowIcon")
                && !WindowInterop.EvaluateFullscreenYield(FullscreenBehavior.GamesOnly, Normal, false, true, "WindowsTerminal", "CASCADIA_HOSTING_WINDOW_CLASS");

            if (!alwaysOk || !autoHideOk || !gamesYield || !gamesKeepVisible)
                return (false, $"always={alwaysOk} autoHide={autoHideOk} gamesYield={gamesYield} gamesKeep={gamesKeepVisible}");

            return (true, "ok");
        });

        // 4. MediaSessionProvider 浏览器过滤 + RecentMediaStore / ShelfStore 存储统计与安全清空
        RunCase("MediaSessionProvider / RecentMediaStore / ShelfStore: 浏览器源过滤、字节统计与安全清空（绝不误删用户原文件）", () =>
        {
            // 浏览器识别精确性（不误杀普通音乐播放器或含 edge/arc 子串的非浏览器）
            string[] browserIds =
            [
                "chrome.exe",
                "msedge.exe",
                "MSEdge!App",
                "firefox.exe",
                @"C:\Users\u\AppData\Local\BraveSoftware\Brave-Browser\Application\brave.exe",
                "opera.exe",
                "vivaldi.exe",
                "TheBrowserCompany.Arc_12345!App",
                "zen.exe",
                "QQBrowser.exe",
            ];
            string[] musicPlayerIds =
            [
                "Spotify.exe",
                "cloudmusic.exe",
                "QQMusic.exe",
                "foobar2000.exe",
                "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App",
                "KnowledgeBase.exe",
                "ArchivePlayer.exe",
                "PotPlayerMini64.exe",
            ];

            foreach (var b in browserIds)
            {
                if (!MediaSessionProvider.IsBrowserSource(b)
                    || !MediaSessionProvider.ShouldIgnoreSessionSource(b, ignoreBrowserMedia: true)
                    || MediaSessionProvider.ShouldIgnoreSessionSource(b, ignoreBrowserMedia: false))
                {
                    return (false, $"浏览器源识别失败: {b}");
                }
            }

            foreach (var m in musicPlayerIds)
            {
                if (MediaSessionProvider.IsBrowserSource(m)
                    || MediaSessionProvider.ShouldIgnoreSessionSource(m, ignoreBrowserMedia: true))
                {
                    return (false, $"非浏览器播放器被误判为浏览器: {m}");
                }
            }

            var dir = CreateTempDir("wave3-stores");
            try
            {
                // RecentMediaStore: 写入曲目+真实 PNG 封面 -> 体积含封面与 JSON -> Clear 后归零且封面被清理
                var recentDir = Path.Combine(dir, "recent");
                var recentStore = new RecentMediaStore(recentDir);
                var validPng = CreateSolidTestPngBytes();
                recentStore.RecordTrack(
                    title: "Nightcall",
                    artist: "Kavinsky",
                    album: "OutRun",
                    sourceAppId: "Spotify.exe",
                    artworkBytes: validPng,
                    accentColorHex: "#CC4488",
                    sourceAppDisplayName: "Spotify",
                    durationSeconds: 240);
                var recentCountBefore = recentStore.Count;
                var recentBytesBefore = recentStore.GetStorageSizeBytes();
                var artDir = Path.Combine(recentDir, "recent-art");
                var artFilesBefore = Directory.Exists(artDir) ? Directory.GetFiles(artDir).Length : 0;
                recentStore.Clear();
                var recentCountAfter = recentStore.Count;
                var recentBytesAfter = recentStore.GetStorageSizeBytes();
                var artFilesAfter = Directory.Exists(artDir) ? Directory.GetFiles(artDir).Length : 0;

                if (recentCountBefore != 1 || recentBytesBefore <= validPng.Length || artFilesBefore < 1
                    || recentCountAfter != 0 || recentBytesAfter >= recentBytesBefore || artFilesAfter != 0)
                {
                    return (false, $"RecentMediaStore 清理异常: count {recentCountBefore}->{recentCountAfter}, bytes {recentBytesBefore}->{recentBytesAfter}, art {artFilesBefore}->{artFilesAfter}");
                }

                // ShelfStore: 剪贴板文本 + 真实用户大文件（在 Shelf 目录之外） -> 统计只算本机缓存，Clear 后归零且绝不删用户原文件
                var shelfDir = Path.Combine(dir, "shelf");
                var userExternalFile = Path.Combine(dir, "user-important-doc.bin");
                File.WriteAllBytes(userExternalFile, new byte[64 * 1024]);

                var (shelfOk, shelfDetail) = RunSta(() =>
                {
                    using var shelf = new ShelfStore(shelfDir);
                    shelf.AddText("hello shima clipboard payload");
                    shelf.AddFiles([userExternalFile]);
                    shelf.Flush();

                    var clipBefore = shelf.ClipboardCount;
                    var filesBefore = shelf.FilesCount;
                    var bytesBefore = shelf.GetStorageSizeBytes();

                    // 用户原文件 64KB 绝不可计入 ShelfStore 自身磁盘体积
                    if (clipBefore != 1 || filesBefore != 1 || bytesBefore <= 0 || bytesBefore >= 32 * 1024)
                        return (false, $"ShelfStore 初始统计异常: clip={clipBefore} files={filesBefore} bytes={bytesBefore}");

                    var snap = App.ComputeLocalDataUsageForPaths(null, shelf, recentStore);
                    if (snap.ClipboardCount != 1 || snap.FilesCount != 1 || snap.ShelfBytes != bytesBefore)
                        return (false, $"ComputeLocalDataUsageForPaths 不匹配: {snap}");

                    shelf.ClearClipboard();
                    var clearedFiles = shelf.ClearFiles();
                    var clipAfter = shelf.ClipboardCount;
                    var filesAfter = shelf.FilesCount;
                    var userFileStillIntact = File.Exists(userExternalFile) && new FileInfo(userExternalFile).Length == 64 * 1024;

                    if (clearedFiles != 1 || clipAfter != 0 || filesAfter != 0 || !userFileStillIntact)
                        return (false, $"ShelfStore 清空异常: cleared={clearedFiles} clip={clipAfter} files={filesAfter} userFileIntact={userFileStillIntact}");

                    return (true, "ok");
                });

                return (shelfOk, shelfDetail);
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 5. IslandWindow STA：缩放预设、坐标逆映射/采样区、多屏目标与 FollowCursor 定时器/防跳、全屏策略、音乐圆球开关与 0% 空闲摘除、工具栏重排/空态安全
        RunCase("IslandWindow STA: 缩放预设(90/100/115%)、FollowCursor 定时与防跳、全屏策略、后台音乐圆球摘除渲染、工具栏动态重排与全隐安全", () =>
        {
            return RunSta(() =>
            {
                var scheduler = new ActivityScheduler();
                var mediaProv = new StubActivityProvider("media");
                var agyProv = new StubActivityProvider(AgyQuotaProvider.ProviderKey);
                scheduler.Register(mediaProv);
                scheduler.Register(agyProv);

                var win = new IslandWindow
                {
                    ShowActivated = false,
                    Opacity = 0.0,
                };
                try
                {
                    // The foreground application on the developer's desktop can change during this
                    // test. Exercise policy switching below, then drive orb animation in visible mode.
                    win.SetFullscreenBehavior(FullscreenBehavior.AlwaysShow);
                    win.SetLightSurfaceForTest(false);
                    win.BindScheduler(scheduler);
                    win.Show();
                    FlushDispatcher();

                    // (a) 缩放预设尺寸、WindowDipToLogicalRoot 逆映射、ComputeBackdropSampleRectWindowDip
                    win.SetIslandScalePreset(IslandScalePreset.Standard);
                    var stdW = win.Width;
                    var stdH = win.Height;
                    var stdPt = win.WindowDipToLogicalRoot(new Point(440, 20));

                    win.SetIslandScalePreset(IslandScalePreset.Compact);
                    var cmpW = win.Width;
                    var cmpH = win.Height;
                    var cmpRect = win.ComputeBackdropSampleRectWindowDip();
                    var cmpLogical = win.WindowDipToLogicalRoot(new Point(440 * 0.90, 20 * 0.90));

                    win.SetIslandScalePreset(IslandScalePreset.Large);
                    var lrgW = win.Width;
                    var lrgH = win.Height;
                    var lrgRect = win.ComputeBackdropSampleRectWindowDip();
                    var lrgLogical = win.WindowDipToLogicalRoot(new Point(440 * 1.15, 20 * 1.15));

                    if (Math.Abs(stdW - 880.0) > 0.5 || Math.Abs(stdH - 168.0) > 0.5
                        || Math.Abs(stdPt.X - 440.0) > 0.5 || Math.Abs(stdPt.Y - 20.0) > 0.5
                        || Math.Abs(cmpW - 792.0) > 0.5 || Math.Abs(cmpH - 152.0) > 0.5
                        || Math.Abs(cmpLogical.X - 440.0) > 1.0 || Math.Abs(cmpLogical.Y - 20.0) > 1.0
                        || Math.Abs(lrgW - 1012.0) > 0.5 || Math.Abs(lrgH - 194.0) > 0.5
                        || Math.Abs(lrgLogical.X - 440.0) > 1.0 || Math.Abs(lrgLogical.Y - 20.0) > 1.0
                        || lrgRect.Width <= cmpRect.Width || lrgRect.Height <= cmpRect.Height
                        || Math.Abs((lrgRect.Left + (lrgRect.Width / 2.0)) - (lrgW / 2.0)) > 1.0)
                    {
                        return (false, $"缩放维度/映射异常: std={stdW}x{stdH} cmp={cmpW}x{cmpH} lrg={lrgW}x{lrgH} cmpLog={cmpLogical} lrgLog={lrgLogical} cmpRect={cmpRect} lrgRect={lrgRect}");
                    }

                    win.SetIslandScalePreset(IslandScalePreset.Standard);

                    // (b) 多显示器目标 & FollowCursor 定时器严控（仅 FollowCursor 运行）& 交互期 CanFollowCursorJumpNow == false
                    win.SetMonitorTarget(MonitorTargetMode.Primary, null);
                    var timerPrimary = win.IsFollowCursorTimerRunningForTest;
                    win.SetMonitorTarget(MonitorTargetMode.Specific, @"\\.\DISPLAY2");
                    var timerSpecific = win.IsFollowCursorTimerRunningForTest;
                    win.SetMonitorTarget(MonitorTargetMode.FollowCursor, @"\\.\DISPLAY2");
                    var timerFollow = win.IsFollowCursorTimerRunningForTest;

                    var canJumpIdle = win.CanFollowCursorJumpNow();

                    // 绑定视图并打开工具栏 -> 严禁跨屏跳走
                    static IslandView MakeView(string id) => new(
                        id,
                        "\uE823",
                        id,
                        () => new IslandActivity
                        {
                            Id = $"{id}:peek",
                            ProviderId = id,
                            Priority = ActivityPriority.Normal,
                            Glyph = "\uE823",
                            Title = id,
                            WantsMainSlot = true,
                        });

                    win.BindViews([MakeView("media"), MakeView("weather"), MakeView("clock")]);
                    win.SetToolbarOpenInstantForTest(true);
                    var canJumpToolbarOpen = win.CanFollowCursorJumpNow();
                    win.SetToolbarOpenInstantForTest(false);

                    // 悬停 -> 严禁跳屏
                    win.SimulatePointerEnterForTest(fromZone: false);
                    var canJumpHover = win.CanFollowCursorJumpNow();
                    win.SimulatePointerLeaveForTest(fromZone: false);

                    // 展开 -> 严禁跳屏（同步经 scheduler 发布活动，避免全屏切回 AlwaysShow 恢复时被空调度集清空）
                    var agyActivity = new IslandActivity
                    {
                        Id = "agy:live",
                        ProviderId = AgyQuotaProvider.ProviderKey,
                        Priority = ActivityPriority.Normal,
                        Glyph = "\uE9D9",
                        Title = "G4",
                        Subtitle = "100%",
                        WantsMainSlot = true,
                    };
                    agyProv.Emit(agyActivity);
                    win.SetActivityForTest(agyActivity, agyRunningOverride: false, agyRunningCountOverride: 0);
                    win.ToggleExpanded();
                    var canJumpExpanded = win.CanFollowCursorJumpNow();
                    win.ToggleExpanded();

                    // 切回 Primary -> 立即停表 (0% 空闲开销)
                    win.SetMonitorTarget(MonitorTargetMode.Primary, null);
                    var timerAfterPrimary = win.IsFollowCursorTimerRunningForTest;

                    if (timerPrimary || timerSpecific || !timerFollow || timerAfterPrimary
                        || !canJumpIdle || canJumpToolbarOpen || canJumpHover || canJumpExpanded)
                    {
                        return (false, $"FollowCursor 定时或防跳异常: tPri={timerPrimary} tSpec={timerSpecific} tFol={timerFollow} tBack={timerAfterPrimary} jump(idle={canJumpIdle},tb={canJumpToolbarOpen},hov={canJumpHover},exp={canJumpExpanded})");
                    }

                    // (c) 全屏避让策略切换
                    win.SetFullscreenBehavior(FullscreenBehavior.GamesOnly);
                    var fsGames = win.CurrentFullscreenBehaviorForTest == FullscreenBehavior.GamesOnly;
                    win.SetFullscreenBehavior(FullscreenBehavior.AlwaysShow);
                    var fsAlways = win.CurrentFullscreenBehaviorForTest == FullscreenBehavior.AlwaysShow;
                    win.SetFullscreenBehavior(FullscreenBehavior.AutoHide);
                    var fsAuto = win.CurrentFullscreenBehaviorForTest == FullscreenBehavior.AutoHide;
                    if (!fsGames || !fsAlways || !fsAuto)
                        return (false, "SetFullscreenBehavior 状态切换异常");

                    win.SetFullscreenBehavior(FullscreenBehavior.AlwaysShow);
                    FlushDispatcher();
                    if (win.IsVisualSuspended)
                        return (false, "切回始终显示后未恢复视觉循环");

                    // (d) 后台音乐频谱圆球开关：开启显示 -> 关闭隐藏并彻底摘除渲染循环 (0% CPU) -> 再开恢复
                    win.SetBackgroundMusicOrbEnabled(true);
                    win.SetBackgroundMediaPulseForTest(
                        playing: true,
                        accent: Color.FromRgb(0xD8, 0xB0, 0x7A),
                        spectrum: [0.85f, 0.45f, 0.62f, 0.38f, 0.70f, 0.30f]);
                    StepFrames(win, 75);
                    FlushDispatcher();
                    var orbOn = win.IsMediaPulseOrbDisplayed && win.MediaSplitSpectrumBars.Opacity > 0.9;

                    win.SetBackgroundMusicOrbEnabled(false);
                    StepFrames(win, 120);
                    FlushDispatcher();
                    var orbOff = !win.IsMediaPulseOrbDisplayed && win.MediaSplitSpectrumBars.Opacity < 0.02;
                    var renderUnhookedWhenOff = !win.IsRenderHooked;

                    win.SetBackgroundMusicOrbEnabled(true);
                    StepFrames(win, 75);
                    FlushDispatcher();
                    var orbRestored = win.IsMediaPulseOrbDisplayed && win.MediaSplitSpectrumBars.Opacity > 0.9;

                    if (!orbOn || !orbOff || !renderUnhookedWhenOff || !orbRestored)
                        return (false, $"后台音乐圆球开关异常: on={orbOn} off={orbOff} unhooked={renderUnhookedWhenOff} restored={orbRestored} suspended={win.IsVisualSuspended} visible={win.IsVisible} op={win.MediaSplitSpectrumBars.Opacity}");

                    // (e) 工具栏动态重排、部分隐藏与全部隐藏空态安全
                    win.BindViews([MakeView("clock"), MakeView("media")]);
                    var reorderedOk = win.ToolbarViewIdsForTest.SequenceEqual(["clock", "media"]) && win.ToolbarViewCountForTest == 2;
                    win.SetToolbarOpenInstantForTest(true);
                    var openBeforeEmpty = win.IsToolbarOpenForTest;

                    win.BindViews([]);
                    var closedOnEmpty = !win.IsToolbarOpenForTest && win.ToolbarViewCountForTest == 0;
                    win.SetToolbarOpen(true);
                    var staysClosedOnEmpty = !win.IsToolbarOpenForTest;

                    if (!reorderedOk || !openBeforeEmpty || !closedOnEmpty || !staysClosedOnEmpty)
                        return (false, $"工具栏重排/空态安全异常: reorder={reorderedOk} openBefore={openBeforeEmpty} closedEmpty={closedOnEmpty} staysClosed={staysClosedOnEmpty}");

                    return (true, "ok");
                }
                finally
                {
                    win.Close();
                }
            });
        });

        // 6. SettingsWindow STA (ZH & EN)：Tab 0 / Tab 1 / Tab 2 / Tab 4 全量控件与交互回归
        RunCase("SettingsWindow STA (ZH & EN): Tab 0 三分段条+指定屏下拉 / Tab 1 工具栏重排显隐重置+4系统事件 / Tab 2 音乐双开关 / Tab 4 数据清理两步确认与 JSON 导入导出", () =>
        {
            var dir = CreateTempDir("wave3-settings");
            try
            {
                return RunSta(() =>
                {
                    var prevLang = Loc.Current;
                    var cfgPath = Path.Combine(dir, "config.json");
                    var exportPath = Path.Combine(dir, "exported.json");
                    var badJsonPath = Path.Combine(dir, "bad.json");
                    File.WriteAllText(badJsonPath, """{"notShima":true}""", Encoding.UTF8);

                    var cfg = new AppConfig
                    {
                        PersistencePathOverride = cfgPath,
                        Language = UiLanguage.En,
                        MediaEnabled = true,
                        ShelfEnabled = true,
                        WeatherEnabled = true,
                        MonitorTarget = MonitorTargetMode.Primary,
                        IslandScale = IslandScalePreset.Standard,
                        FullscreenBehavior = FullscreenBehavior.AutoHide,
                        IgnoreBrowserMedia = false,
                        BackgroundMusicOrbEnabled = true,
                    };

                    var monitors = new List<MonitorOption>
                    {
                        new(@"\\.\DISPLAY1", "Display 1", IsPrimary: true, 2880, 1920),
                        new(@"\\.\DISPLAY2", "Display 2", IsPrimary: false, 1920, 1080),
                    };

                    var clipCount = 12;
                    var fileCount = 3;
                    var recentCount = 5;
                    var totalBytes = 42_500L;
                    var clearClipCalls = 0;
                    var clearFilesCalls = 0;
                    var clearRecentCalls = 0;

                    var bridge = CreateSettingsTestBridge(
                        cfg,
                        () => monitors,
                        () => new LocalDataUsageSnapshot(totalBytes, 2_500, 18_000, 22_000, clipCount, fileCount, recentCount),
                        () => { clearClipCalls++; clipCount = 0; totalBytes -= 10_000; },
                        () => { clearFilesCalls++; fileCount = 0; totalBytes -= 8_000; },
                        () => { clearRecentCalls++; recentCount = 0; totalBytes -= 22_000; });

                    Loc.SetLanguage(UiLanguage.En, notify: false);
                    var win = new SettingsWindow(bridge);
                    try
                    {
                        // ---- Tab 0 (General) EN & ZH ----
                        win.SelectTabForTest(0);
                        FlushDispatcher();

                        var monIndW = win.MonitorTargetSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0;
                        var scaleIndW = win.IslandScaleSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0;
                        var fsIndW = win.FullscreenBehaviorSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0;
                        var tab0HorizEn = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5;
                        var pickerHiddenPrimary = win.MonitorSelectRow.Visibility == Visibility.Collapsed;

                        if (monIndW < 20 || scaleIndW < 20 || fsIndW < 20 || !tab0HorizEn || !pickerHiddenPrimary)
                            return (false, $"Tab 0 EN 初始异常: ind=({monIndW:F1},{scaleIndW:F1},{fsIndW:F1}) horiz={tab0HorizEn} pickerHidden={pickerHiddenPrimary}");

                        // 切换 Specific -> 显示下拉框并填充 2 个显示器；改选 Display 2
                        bridge.ApplyMonitorTarget(MonitorTargetMode.Specific);
                        FlushDispatcher();
                        var pickerShownSpecific = win.MonitorSelectRow.Visibility == Visibility.Visible
                            && win.MonitorSelectCombo.Items.Count == 2
                            && win.MonitorSingleDisplayHintText.Visibility == Visibility.Collapsed;
                        win.MonitorSelectCombo.SelectedIndex = 1;
                        FlushDispatcher();
                        var selectedDisplay2 = string.Equals(cfg.TargetMonitorDeviceName, @"\\.\DISPLAY2", StringComparison.OrdinalIgnoreCase);

                        // 单显示器提示 + 断线设备保留显示
                        monitors = [new(@"\\.\DISPLAY1", "Display 1", IsPrimary: true, 2880, 1920)];
                        bridge.NotifyChanged();
                        FlushDispatcher();
                        var singleHintShown = win.MonitorSingleDisplayHintText.Visibility == Visibility.Visible
                            && win.MonitorSelectCombo.Items.Count == 2; // 含未连接的 DISPLAY2 + DISPLAY1

                        // 恢复 2 显示器并切回 FollowCursor -> 折叠下拉行
                        monitors =
                        [
                            new(@"\\.\DISPLAY1", "Display 1", IsPrimary: true, 2880, 1920),
                            new(@"\\.\DISPLAY2", "Display 2", IsPrimary: false, 1920, 1080),
                        ];
                        bridge.ApplyMonitorTarget(MonitorTargetMode.FollowCursor);
                        bridge.ApplyIslandScale(IslandScalePreset.Large);
                        bridge.ApplyFullscreenBehavior(FullscreenBehavior.GamesOnly);
                        FlushDispatcher();
                        var pickerCollapsedFollow = win.MonitorSelectRow.Visibility == Visibility.Collapsed;

                        if (!pickerShownSpecific || !selectedDisplay2 || !singleHintShown || !pickerCollapsedFollow)
                            return (false, $"Tab 0 MonitorSelectRow 交互异常: shown={pickerShownSpecific} sel2={selectedDisplay2} single={singleHintShown} collapsed={pickerCollapsedFollow}");

                        // ---- Tab 1 (Modules) EN ----
                        win.SelectTabForTest(1);
                        win.ToolbarDrawer.IsExpanded = true;
                        FlushDispatcher();

                        var providerCountOk = win.ProviderList.Children.Count == 4;
                        var initialOrder = win.GetToolbarRowProviderIdsForTest();
                        var tab1HorizEn = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5;
                        if (!providerCountOk || initialOrder.Count != 8 || initialOrder[^1] != "plugins" || initialOrder[0] != "media" || initialOrder[1] != "weather" || !tab1HorizEn)
                            return (false, $"Tab 1 初始异常: prov={win.ProviderList.Children.Count} rows={initialOrder.Count} horiz={tab1HorizEn}");

                        // 下移第 0 项 ("media") -> 移至索引 1；再上移回到索引 0
                        var downBtns = win.GetToolbarMoveDownButtonsForTest();
                        var upBtns = win.GetToolbarMoveUpButtonsForTest();
                        if (upBtns[0].IsEnabled || downBtns[^1].IsEnabled)
                            return (false, "首项 ▲ 或末项 ▼ 按钮未禁用");

                        downBtns[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        FlushDispatcher();
                        var afterDown = win.GetToolbarRowProviderIdsForTest();
                        if (afterDown[0] != "weather" || afterDown[1] != "media")
                            return (false, $"工具栏下移未生效: [{string.Join(',', afterDown)}]");

                        win.GetToolbarMoveUpButtonsForTest()[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        FlushDispatcher();
                        var afterUp = win.GetToolbarRowProviderIdsForTest();
                        if (afterUp[0] != "media" || afterUp[1] != "weather")
                            return (false, $"工具栏上移未生效: [{string.Join(',', afterUp)}]");

                        // 全部隐藏 -> 显示 ToolbarAllHiddenNotice 且后台模块开关保持启用
                        var toggles = win.GetToolbarVisibilitySwitchesForTest();
                        for (var i = 0; i < toggles.Count; i++)
                        {
                            toggles[i].IsChecked = false;
                            FlushDispatcher();
                        }
                        var allHiddenBannerShown = win.ToolbarAllHiddenNotice.Visibility == Visibility.Visible
                            && cfg.MediaEnabled && cfg.WeatherEnabled && cfg.ShelfEnabled;

                        // 点击重置顺序 -> 恢复默认顺序、仅隐藏插件、隐藏提示收起
                        win.ToolbarResetOrderButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        FlushDispatcher();
                        var resetToolbarOk = win.ToolbarAllHiddenNotice.Visibility == Visibility.Collapsed
                            && win.GetToolbarRowProviderIdsForTest().SequenceEqual(AppConfig.DefaultToolbarOrder)
                            && win.GetToolbarVisibilitySwitchesForTest().Select(t => t.IsChecked == true)
                                .SequenceEqual(AppConfig.DefaultToolbarOrder.Select(id => id != "plugins"));

                        if (!allHiddenBannerShown || !resetToolbarOk)
                            return (false, $"工具栏全隐/重置异常: allHidden={allHiddenBannerShown} reset={resetToolbarOk}");

                        // ---- Tab 2 (Music) EN ----
                        win.SelectTabForTest(2);
                        win.SourcesDrawer.IsExpanded = true;
                        FlushDispatcher();
                        var tab2HorizEn = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5;
                        var musicInitOk = win.IgnoreBrowserMediaBox.IsChecked == false && win.BackgroundMusicOrbBox.IsChecked == true;
                        win.IgnoreBrowserMediaBox.IsChecked = true;
                        win.BackgroundMusicOrbBox.IsChecked = false;
                        FlushDispatcher();
                        var musicToggleOk = cfg.IgnoreBrowserMedia && !cfg.BackgroundMusicOrbEnabled;
                        if (!tab2HorizEn || !musicInitOk || !musicToggleOk)
                            return (false, $"Tab 2 音乐开关异常: horiz={tab2HorizEn} init={musicInitOk} toggle={musicToggleOk}");

                        // ---- Tab 4 (About) EN ----
                        win.SelectTabForTest(4);
                        win.DataDrawer.IsExpanded = true;
                        WaitForLocalDataSummary(win);
                        var tab5HorizEn = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5;
                        var summaryBefore = win.LocalDataSummaryText.Text;
                        if (!tab5HorizEn || !summaryBefore.Contains("12 clips", StringComparison.Ordinal) || !summaryBefore.Contains("5 recent", StringComparison.Ordinal))
                            return (false, $"Tab 4 EN 本地数据摘要异常: horiz={tab5HorizEn} text='{summaryBefore}'");

                        // 两步确认：第一次点击只武装确认态不清空；第二次点击才执行清空并刷新摘要与反馈
                        win.ClearClipboardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        FlushDispatcher();
                        var armedOk = clearClipCalls == 0
                            && string.Equals(win.ClearClipboardButton.Content as string, Loc.Settings.ClearConfirmButton, StringComparison.Ordinal);

                        win.ClearClipboardButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        WaitForLocalDataSummary(win);
                        var clearedClipOk = clearClipCalls == 1
                            && win.LocalDataSummaryText.Text.Contains("0 clips", StringComparison.Ordinal)
                            && win.DataClearFeedbackText.Visibility == Visibility.Visible;

                        // 文件板与最近播放同理两步确认
                        win.ClearFilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        win.ClearFilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        win.ClearRecentMediaButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        win.ClearRecentMediaButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        WaitForLocalDataSummary(win);
                        var clearedAllOk = clearFilesCalls == 1 && clearRecentCalls == 1
                            && win.LocalDataSummaryText.Text.Contains("0 files", StringComparison.Ordinal)
                            && win.LocalDataSummaryText.Text.Contains("0 recent", StringComparison.Ordinal);

                        if (!armedOk || !clearedClipOk || !clearedAllOk)
                            return (false, $"Tab 4 两步清空异常: armed={armedOk} clip={clearedClipOk} all={clearedAllOk} text='{win.LocalDataSummaryText.Text}'");

                        // JSON 导出 -> 修改状态 -> 拒绝无效导入 -> 导入有效备份并还原全部配置与语言
                        var expRes = win.ExportConfigToPathForTest(exportPath);
                        if (!expRes.Success || !File.Exists(exportPath) || win.ConfigTransferFeedbackText.Visibility != Visibility.Visible)
                            return (false, $"Tab 4 JSON 导出失败: {expRes.ErrorMessage}");

                        cfg.IslandScale = IslandScalePreset.Compact;
                        cfg.IgnoreBrowserMedia = false;
                        cfg.BackgroundMusicOrbEnabled = true;

                        var badRes = win.ImportConfigFromPathForTest(badJsonPath);
                        if (badRes.Success || cfg.IslandScale != IslandScalePreset.Compact)
                            return (false, "Tab 4 无效 JSON 未被拦截或污染了配置");

                        var impRes = win.ImportConfigFromPathForTest(exportPath);
                        FlushDispatcher();
                        if (!impRes.Success
                            || cfg.IslandScale != IslandScalePreset.Large
                            || cfg.FullscreenBehavior != FullscreenBehavior.GamesOnly
                            || !cfg.IgnoreBrowserMedia
                            || cfg.BackgroundMusicOrbEnabled
                            || win.IgnoreBrowserMediaBox.IsChecked != true
                            || win.BackgroundMusicOrbBox.IsChecked != false)
                        {
                            return (false, $"Tab 4 JSON 导入往返失败: ok={impRes.Success} err={impRes.ErrorMessage} scale={cfg.IslandScale}");
                        }

                        // ---- 切到中文 (ZH) 校验全部 4 个更新分页的文案、分段胶囊与零水平裁切 ----
                        Loc.SetLanguage(UiLanguage.Zh);
                        FlushDispatcher();

                        win.SelectTabForTest(0);
                        FlushDispatcher();
                        var zh0Ok = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                            && (win.MonitorTargetSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0) > 20
                            && (win.IslandScaleSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0) > 20
                            && (win.FullscreenBehaviorSegRoot.Children.OfType<Border>().FirstOrDefault()?.Width ?? 0) > 20;

                        win.SelectTabForTest(1);
                        win.ToolbarDrawer.IsExpanded = true;
                        FlushDispatcher();
                        var zh1Ok = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                            && win.ProviderList.Children.Count == 4
                            && win.GetToolbarRowProviderIdsForTest().Count == 8;

                        win.SelectTabForTest(2);
                        win.SourcesDrawer.IsExpanded = true;
                        FlushDispatcher();
                        var zh2Ok = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                            && string.Equals(win.IgnoreBrowserMediaBox.Content as string, Loc.Settings.IgnoreBrowserMediaLabel, StringComparison.Ordinal)
                            && string.Equals(win.BackgroundMusicOrbBox.Content as string, Loc.Settings.BackgroundMusicOrbLabel, StringComparison.Ordinal);

                        win.SelectTabForTest(4);
                        win.DataDrawer.IsExpanded = true;
                        WaitForLocalDataSummary(win);
                        var zh5Ok = win.ContentScroll.ExtentWidth <= win.ContentScroll.ViewportWidth + 0.5
                            && win.LocalDataSummaryText.Text.Contains("条剪贴板", StringComparison.Ordinal)
                            && string.Equals(win.ExportConfigButton.Content as string, Loc.Settings.ExportConfigButton, StringComparison.Ordinal);

                        if (!zh0Ok || !zh1Ok || !zh2Ok || !zh5Ok)
                            return (false, $"ZH 双语/布局校验失败: tab0={zh0Ok} tab1={zh1Ok} tab2={zh2Ok} tab5={zh5Ok}");

                        return (true, "ok");
                    }
                    finally
                    {
                        win.Close();
                        Loc.SetLanguage(prevLang, notify: false);
                    }
                });
            }
            finally
            {
                TryDeleteDir(dir);
            }
        });

        // 7. F07：空对象 {} 拒绝 & 局部 JSON 导入保留未出现字段
        RunCase("AppConfig (F07): 拒绝空对象 {} / 无有效配置项 JSON，局部导入仅更新显式字段并保留其余字段", () =>
        {
            var cfg = new AppConfig
            {
                MediaEnabled = false,
                WeatherEnabled = true,
                LyricsEnabled = true,
                IgnoreBrowserMedia = true,
                SkippedVersion = "99.1.0",
                Latitude = 39.9,
                Longitude = 116.4,
                WeatherRegion = "北京市",
                ExpandHotkey = "Ctrl+Shift+F9",
                Providers = new Dictionary<string, bool>(StringComparer.Ordinal) { ["volume"] = false },
            };

            // 先固定本机 salt，确保后续比较 ExportToJson() 快照具有确定性
            _ = cfg.GetAgyAccountKeySaltBytes();
            var snapshotBefore = cfg.ExportToJson();

            // 空对象、仅注释空对象、仅本机会话字段均必须拒绝且保持原配置分毫未动
            var rejectEmptyObj = !cfg.TryImportFromJson("{}", out var errEmptyObj) && !string.IsNullOrWhiteSpace(errEmptyObj);
            var rejectCommentObj = !cfg.TryImportFromJson("{ /* comment */ }", out var errComment) && !string.IsNullOrWhiteSpace(errComment);
            var rejectSessionOnly = !cfg.TryImportFromJson("""{"HasSeenWelcome":true}""", out var errSession) && !string.IsNullOrWhiteSpace(errSession);
            var intactAfterReject = string.Equals(snapshotBefore, cfg.ExportToJson(), StringComparison.Ordinal);

            if (!rejectEmptyObj || !rejectCommentObj || !rejectSessionOnly || !intactAfterReject)
            {
                return (false, $"空/无效对象拦截失败: empty={rejectEmptyObj}({errEmptyObj}) comment={rejectCommentObj}({errComment}) session={rejectSessionOnly}({errSession}) intact={intactAfterReject}");
            }

            // 局部导入 {"DotMode":true} 必须只改 DotMode，其余缺席字段全部保留
            if (!cfg.TryImportFromJson("""{"DotMode":true}""", out var partialErr))
                return (false, $"局部导入 {{\"DotMode\":true}} 失败: {partialErr}");

            if (!cfg.DotMode
                || cfg.MediaEnabled
                || !cfg.WeatherEnabled
                || !cfg.LyricsEnabled
                || !cfg.IgnoreBrowserMedia
                || cfg.SkippedVersion != "99.1.0"
                || cfg.Latitude != 39.9
                || cfg.Longitude != 116.4
                || cfg.WeatherRegion != "北京市"
                || cfg.ExpandHotkey != "Ctrl+Shift+F9"
                || cfg.IsProviderEnabled("volume"))
            {
                return (false, $"局部导入误改了缺席字段: dot={cfg.DotMode} media={cfg.MediaEnabled} weather={cfg.WeatherEnabled} lyrics={cfg.LyricsEnabled} skip={cfg.SkippedVersion} lat={cfg.Latitude} lon={cfg.Longitude}");
            }

            // 局部更新单侧 Latitude 时保留已有的配对 Longitude；旧版 AdaptiveLightSurface 同样保留未提及字段
            if (!cfg.TryImportFromJson("""{"Latitude":31.2,"AdaptiveLightSurface":false}""", out var latErr))
                return (false, $"局部更新 Latitude/AdaptiveLightSurface 失败: {latErr}");
            if (Math.Abs((cfg.Latitude ?? 0) - 31.2) > 1e-6
                || Math.Abs((cfg.Longitude ?? 0) - 116.4) > 1e-6
                || cfg.SurfaceTheme != SurfaceThemeMode.Dark
                || !cfg.DotMode
                || cfg.MediaEnabled
                || !cfg.LyricsEnabled)
            {
                return (false, $"局部合并不完整: lat={cfg.Latitude} lon={cfg.Longitude} theme={cfg.SurfaceTheme} dot={cfg.DotMode}");
            }

            return (true, "ok");
        });

        // 8. F04 & F08：TrySave 诚实写盘失败、Import 回滚磁盘/内存、General 实时应用保留 SkippedVersion
        RunCase("AppConfig / App / SettingsBridge (F04 & F08): 锁盘时 TrySave==false 且导入失败回滚；General 实时应用保留 SkippedVersion", () =>
        {
            var dir = CreateTempDir("wave3-f04-f08");
            var prevLang = Loc.Current;
            try
            {
                var cfgPath = Path.Combine(dir, "config.json");
                var cfg = new AppConfig
                {
                    PersistencePathOverride = cfgPath,
                    MediaEnabled = false,
                    AirPodsEnabled = false,
                    ShelfEnabled = false,
                    DotMode = false,
                    SkippedVersion = "1.2.3",
                };
                cfg.SetAgyAccountAlias("acct0", "Main");
                if (!cfg.TrySave(out var initErr))
                    return (false, $"初始 TrySave 失败: {initErr}");

                var keepSalt = cfg.AgyAccountKeySalt;
                var initialBytes = File.ReadAllBytes(cfgPath);

                // (a) 锁住 config.json 后 TrySave 必须返回 false 且磁盘不变；解锁后重试成功
                string? lockedSaveErr;
                bool lockedTrySave;
                bool diskUnchangedAfterTrySave;
                using (var held = new FileStream(cfgPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    cfg.MediaEnabled = true;
                    lockedTrySave = cfg.TrySave(out lockedSaveErr);
                    diskUnchangedAfterTrySave = initialBytes.SequenceEqual(File.ReadAllBytes(cfgPath));
                }

                if (lockedTrySave || string.IsNullOrWhiteSpace(lockedSaveErr) || !diskUnchangedAfterTrySave)
                    return (false, $"锁盘 TrySave 未诚实失败: ok={lockedTrySave} err={lockedSaveErr} diskUnchanged={diskUnchangedAfterTrySave}");

                cfg.MediaEnabled = false;
                if (!cfg.TrySave(out var retrySaveErr) || retrySaveErr is not null)
                    return (false, $"解锁后重试 TrySave 失败: {retrySaveErr}");

                // 只读实例与测试拦截默认路径也必须返回 false（且 bare.Save() 仍抛异常护栏）
                var roCfg = new AppConfig { IsReadOnly = true };
                if (roCfg.TrySave(out var roErr) || string.IsNullOrWhiteSpace(roErr))
                    return (false, $"只读 AppConfig.TrySave 应返回 false: err={roErr}");
                var bareCfg = new AppConfig();
                if (bareCfg.TrySave(out var bareErr) || string.IsNullOrWhiteSpace(bareErr))
                    return (false, $"测试拦截默认路径 TrySave 应返回 false: err={bareErr}");

                // (b) 锁住 config.json 后 App.ImportConfigFromFileCore 与 SettingsBridge.ApplyImportConfig 必须返回失败并完整回滚内存与磁盘
                var importFile = Path.Combine(dir, "import.json");
                File.WriteAllText(importFile,
                    """{"MediaEnabled":true,"AirPodsEnabled":true,"ShelfEnabled":true,"DotMode":true,"SkippedVersion":"99.1.0","AgyAccountAliases":{"acct1":"Alt"}}""",
                    Encoding.UTF8);

                var bytesBeforeLockedImport = File.ReadAllBytes(cfgPath);
                ConfigTransferResult appLockedRes;
                ConfigTransferResult bridgeLockedRes;
                bool diskUnchangedAfterImports;

                var testBridge = CreateSettingsTestBridge(cfg, () => [], () => LocalDataUsageSnapshot.Empty, () => { }, () => { }, () => { });
                using (var held = new FileStream(cfgPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    appLockedRes = App.ImportConfigFromFileCore(cfg, importFile, island: null, s =>
                    {
                        if (s == SettingsSection.General) App.ApplyGeneralSectionLive(cfg, null);
                    });
                    if (appLockedRes.Success || cfg.DotMode || cfg.MediaEnabled || cfg.SkippedVersion != "1.2.3"
                        || !cfg.TryGetAgyAccountAlias("acct0", out var aliasAfterAppFail) || aliasAfterAppFail != "Main"
                        || cfg.TryGetAgyAccountAlias("acct1", out _) || cfg.AgyAccountKeySalt != keepSalt)
                    {
                        return (false, $"App 锁盘导入未失败或未回滚内存: ok={appLockedRes.Success} dot={cfg.DotMode} media={cfg.MediaEnabled} skip={cfg.SkippedVersion}");
                    }

                    bridgeLockedRes = testBridge.ApplyImportConfig(importFile);
                    diskUnchangedAfterImports = bytesBeforeLockedImport.SequenceEqual(File.ReadAllBytes(cfgPath));
                }

                if (bridgeLockedRes.Success || string.IsNullOrWhiteSpace(bridgeLockedRes.ErrorMessage)
                    || string.IsNullOrWhiteSpace(testBridge.LastSaveError)
                    || !diskUnchangedAfterImports
                    || cfg.DotMode || cfg.MediaEnabled || cfg.SkippedVersion != "1.2.3"
                    || !cfg.TryGetAgyAccountAlias("acct0", out var aliasAfterBridgeFail) || aliasAfterBridgeFail != "Main"
                    || cfg.TryGetAgyAccountAlias("acct1", out _) || cfg.AgyAccountKeySalt != keepSalt)
                {
                    return (false, $"SettingsBridge 锁盘导入未失败或未回滚: ok={bridgeLockedRes.Success} err={bridgeLockedRes.ErrorMessage} lastSave={testBridge.LastSaveError} diskUnchanged={diskUnchangedAfterImports} dot={cfg.DotMode}");
                }

                // (c) 解锁后导入成功且 ApplyGeneralSectionLive 不抹除导入的 SkippedVersion (F08)
                var unlockedRes = App.ImportConfigFromFileCore(cfg, importFile, island: null, s =>
                {
                    if (s == SettingsSection.General) App.ApplyGeneralSectionLive(cfg, null);
                });
                App.ApplyGeneralSectionLive(cfg, null);
                var reloadedAfterImport = AppConfig.LoadFromFile(cfgPath);
                if (!unlockedRes.Success
                    || !cfg.DotMode
                    || cfg.SkippedVersion != "99.1.0"
                    || reloadedAfterImport.SkippedVersion != "99.1.0")
                {
                    return (false, $"F08 解锁导入或 General 实时应用破坏了 SkippedVersion: ok={unlockedRes.Success} memSkip={cfg.SkippedVersion} diskSkip={reloadedAfterImport.SkippedVersion}");
                }

                // 显式 ResetSection(General) 仍应重置 SkippedVersion
                cfg.ResetSection(SettingsSection.General);
                if (cfg.SkippedVersion is not null)
                    return (false, $"ResetSection(General) 应清空 SkippedVersion，实得 {cfg.SkippedVersion}");

                return (true, "ok");
            }
            finally
            {
                AgyQuotaParser.SetAccountKeySalt(null);
                Loc.SetLanguage(prevLang, notify: false);
                TryDeleteDir(dir);
            }
        });

        // 9. F13 & F02-Bridge：导入热键冲突双语告警（保留可用热键）+ SettingsBridge/App 诚实清空契约
        RunCase("App / SettingsBridge (F13 & F02-Bridge): 导入热键冲突保留可用热键并告警；清空历史返回真实落盘结果", () =>
        {
            var dir = CreateTempDir("wave3-f13-f02");
            var prevLang = Loc.Current;
            try
            {
                // (a) ConfigTransferResult 与 SettingsBridge.ApplyTryClear* 契约
                var warnRes = ConfigTransferResult.OkWithWarning("hotkey warning");
                if (!ConfigTransferResult.Ok.Success || ConfigTransferResult.Ok.WarningMessage is not null
                    || ConfigTransferResult.Fail("boom").Success || ConfigTransferResult.Fail("boom").ErrorMessage != "boom"
                    || !warnRes.Success || warnRes.ErrorMessage is not null || warnRes.WarningMessage != "hotkey warning")
                {
                    return (false, "ConfigTransferResult 契约异常");
                }

                var bareBridge = CreateSettingsTestBridge(
                    new AppConfig { IsReadOnly = true },
                    () => [],
                    () => LocalDataUsageSnapshot.Empty,
                    () => { },
                    () => { },
                    () => { });
                bareBridge.TryClearClipboardHistory = () => false;
                bareBridge.TryClearFileShelf = () => false;
                bareBridge.TryClearRecentMediaHistory = () => false;
                if (bareBridge.ApplyTryClearClipboardHistory()
                    || bareBridge.ApplyTryClearFileShelf()
                    || bareBridge.ApplyTryClearRecentMediaHistory())
                {
                    return (false, "SettingsBridge.ApplyTryClear* 在 TryClear 返回 false 时未透传 false");
                }

                // 仅设置传统 Action 委托时保持向后兼容返回 true
                var legacyClipHit = 0;
                var legacyOnlyBridge = CreateSettingsTestBridge(
                    new AppConfig { IsReadOnly = true },
                    () => [],
                    () => LocalDataUsageSnapshot.Empty,
                    () => legacyClipHit++,
                    () => { },
                    () => { });
                if (!legacyOnlyBridge.ApplyTryClearClipboardHistory() || legacyClipHit != 1)
                    return (false, "SettingsBridge.ApplyTryClearClipboardHistory 未兼容旧版 Action 委托");

                // (b) App.Clear*Core 对隔离 ShelfStore / RecentMediaStore 锁盘失败返回 false，解锁后返回 true
                var shelfDir = Path.Combine(dir, "shelf");
                var recentDir = Path.Combine(dir, "recent");
                var recentStore = new RecentMediaStore(recentDir);
                recentStore.RecordTrack("F02 Track", "Artist", null, "TestApp");
                var recentJsonPath = Path.Combine(recentDir, RecentMediaStore.DataFileName);

                var shelfLockedAndRetryOk = RunSta(() =>
                {
                    using var shelf = new ShelfStore(shelfDir);
                    shelf.AddText("locked-clip");
                    var tempFile = Path.Combine(shelf.TempDir, "temp.txt");
                    Directory.CreateDirectory(shelf.TempDir);
                    File.WriteAllText(tempFile, "temp", Encoding.UTF8);
                    shelf.AddFiles([tempFile]);
                    shelf.Flush();

                    bool clipFail, filesFail, recentFail;
                    using (var lockShelf = new FileStream(shelf.DataPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var lockRecent = new FileStream(recentJsonPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        clipFail = App.ClearClipboardHistoryCore(shelf, null, bareBridge);
                        filesFail = App.ClearFileShelfCore(shelf, null, bareBridge);
                        recentFail = App.ClearRecentMediaHistoryCore(null, recentStore, bareBridge);
                    }

                    var clipRetry = App.ClearClipboardHistoryCore(shelf, null, bareBridge);
                    var filesRetry = App.ClearFileShelfCore(shelf, null, bareBridge);
                    var recentRetry = App.ClearRecentMediaHistoryCore(null, recentStore, bareBridge);

                    var ok = !clipFail && !filesFail && !recentFail
                        && clipRetry && filesRetry && recentRetry
                        && shelf.ClipboardCount == 0 && shelf.FilesCount == 0 && recentStore.Count == 0;
                    return (ok, $"fail=({clipFail},{filesFail},{recentFail}) retry=({clipRetry},{filesRetry},{recentRetry}) counts=({shelf.ClipboardCount},{shelf.FilesCount},{recentStore.Count})");
                });
                if (!shelfLockedAndRetryOk.Ok)
                    return (false, $"F02-Bridge App.Clear*Core 失败: {shelfLockedAndRetryOk.Detail}");

                // (c) F13：IslandWindow 热键冲突与无效语法导入在 EN / ZH 下返回 OkWithWarning 并保留可用热键
                var f13Sta = RunSta(() =>
                {
                    var cfgPath = Path.Combine(dir, "f13-config.json");
                    var importConflictPath = Path.Combine(dir, "f13-conflict.json");
                    var importValidPath = Path.Combine(dir, "f13-valid.json");
                    var cfg = new AppConfig { PersistencePathOverride = cfgPath };
                    cfg.Save();

                    var scheduler = new ActivityScheduler();
                    var win = new IslandWindow { ShowActivated = false, Opacity = 0.0 };
                    var blocker = new System.Windows.Interop.HwndSource(
                        new System.Windows.Interop.HwndSourceParameters("ShimaF13HotkeyBlocker")
                        {
                            WindowStyle = 0,
                            ParentWindow = new IntPtr(-3),
                        });
                    string? registeredBlockerCombo = null;
                    const int blockerId = 0x5F13;

                    try
                    {
                        win.BindScheduler(scheduler);
                        win.Show();
                        FlushDispatcher();

                        foreach (var cand in new[] { "Ctrl+Alt+Shift+F9", "Ctrl+Alt+Shift+F10", "Ctrl+Alt+Shift+F8", "Ctrl+Alt+Shift+F7" })
                        {
                            if (Hotkey.TryParse(cand, out var mod, out var vk, out _)
                                && NativeMethods.RegisterHotKey(blocker.Handle, blockerId, mod, vk))
                            {
                                registeredBlockerCombo = cand;
                                break;
                            }
                        }

                        if (registeredBlockerCombo is not { } occupiedCombo)
                            return (false, "Failed to reserve a key for conflict testing");
                        if (win.ExpandHotkeyLabel != null || win.DotHotkeyLabel != null)
                            return (false, "Unexpected default hotkey");
                        // Explicitly bind two free keys before testing preservation across a failed import.
                        foreach (var candidate in new[] { "Ctrl+Alt+Shift+F3", "Ctrl+Alt+Shift+F4", "Ctrl+Alt+Shift+F5", "Ctrl+Alt+Shift+F6" })
                        {
                            if (cfg.ExpandHotkey is null)
                                cfg.ExpandHotkey = win.TrySetHotkey(HotkeyKind.Expand, candidate);
                            else if (cfg.DotHotkey is null)
                                cfg.DotHotkey = win.TrySetHotkey(HotkeyKind.Dot, candidate);
                        }
                        if (cfg.ExpandHotkey is not { } priorExpand || cfg.DotHotkey is not { } priorDot)
                            return (false, "Cannot bind previous hotkeys");
                        cfg.Save();
                        File.WriteAllText(importConflictPath,
                            $$"""{"ExpandHotkey":"{{occupiedCombo}}","DotHotkey":"Shift+A"}""",
                            Encoding.UTF8);

                        Loc.SetLanguage(UiLanguage.En, notify: false);
                        var enRes = App.ImportConfigFromFileCore(cfg, importConflictPath, win, s =>
                        {
                            if (s == SettingsSection.General) App.ApplyGeneralSectionLive(cfg, win);
                        });
                        var enOk = enRes.Success
                            && !string.IsNullOrWhiteSpace(enRes.WarningMessage)
                            && enRes.WarningMessage.Contains(occupiedCombo, StringComparison.Ordinal)
                            && enRes.WarningMessage.Contains("Shift+A", StringComparison.Ordinal)
                            && win.ExpandHotkeyLabel == priorExpand && win.DotHotkeyLabel == priorDot;

                        File.WriteAllText(importConflictPath,
                            $$"""{"Language":"Zh","ExpandHotkey":"{{occupiedCombo}}","DotHotkey":"Shift+A"}""",
                            Encoding.UTF8);
                        var zhRes = App.ImportConfigFromFileCore(cfg, importConflictPath, win, s =>
                        {
                            if (s == SettingsSection.General) App.ApplyGeneralSectionLive(cfg, win);
                        });
                        var zhOk = zhRes.Success
                            && !string.IsNullOrWhiteSpace(zhRes.WarningMessage)
                            && zhRes.WarningMessage.Contains("部分热键", StringComparison.Ordinal)
                            && zhRes.WarningMessage.Contains(occupiedCombo, StringComparison.Ordinal)
                            && win.ExpandHotkeyLabel == priorExpand && win.DotHotkeyLabel == priorDot;

                        // 失败热键不应残留到配置中：后续局部导入或显式置 null 均应无告警且落盘一致
                        File.WriteAllText(importValidPath, """{"Language":"En","DotMode":false}""", Encoding.UTF8);
                        var partialAfterFailRes = App.ImportConfigFromFileCore(cfg, importValidPath, win, s =>
                        {
                            if (s == SettingsSection.General) App.ApplyGeneralSectionLive(cfg, win);
                        });
                        File.WriteAllText(importValidPath, """{"Language":"En","DotMode":false,"ExpandHotkey":null,"DotHotkey":null}""", Encoding.UTF8);
                        var cleanRes = App.ImportConfigFromFileCore(cfg, importValidPath, win, s =>
                        {
                            if (s == SettingsSection.General) App.ApplyGeneralSectionLive(cfg, win);
                        });
                        var reloadedF13 = AppConfig.LoadFromFile(cfgPath);
                        var cleanOk = partialAfterFailRes.Success && partialAfterFailRes.WarningMessage is null
                            && cleanRes.Success && cleanRes.WarningMessage is null
                            && win.ExpandHotkeyLabel is null && win.DotHotkeyLabel is null
                            && cfg.ExpandHotkey is null && cfg.DotHotkey is null
                            && reloadedF13.ExpandHotkey is null && reloadedF13.DotHotkey is null;

                        return (enOk && zhOk && cleanOk,
                            $"en={enOk}({enRes.WarningMessage}) zh={zhOk}({zhRes.WarningMessage}) partialAfter={partialAfterFailRes.WarningMessage} clean={cleanOk} expand={win.ExpandHotkeyLabel} dot={win.DotHotkeyLabel}");
                    }
                    finally
                    {
                        if (registeredBlockerCombo is not null)
                            NativeMethods.UnregisterHotKey(blocker.Handle, blockerId);
                        blocker.Dispose();
                        win.Close();
                    }
                });

                return f13Sta;
            }
            finally
            {
                AgyQuotaParser.SetAccountKeySalt(null);
                Loc.SetLanguage(prevLang, notify: false);
                TryDeleteDir(dir);
            }
        });

        Console.WriteLine($"Wave3FeaturesTests 汇总：{passed} 通过，{failed} 失败");
        return (passed, failed);
    }

    /// <summary>
    /// 2× DPI（192 DPI）离屏渲染更新后的 4 个设置页（Tab 0 通用 / Tab 1 模块 / Tab 2 音乐 / Tab 4 关于）
    /// 完整暖米色设置窗口截图，供人工/视觉逐张检视排版与对齐。
    /// </summary>
    public static bool RenderScreenshots(string outDir)
    {
        Console.WriteLine($"=== Wave 3 设置页 2× DPI 离屏截图渲染 → {outDir} ===");
        Directory.CreateDirectory(outDir);

        var (ok, detail) = RunSta(() =>
        {
            var prevLang = Loc.Current;
            try
            {
                var rendered = new List<string>();

                void RenderPack(UiLanguage lang, string suffix)
                {
                    Loc.SetLanguage(lang, notify: false);
                    var cfg = new AppConfig
                    {
                        IsReadOnly = true,
                        Language = lang,
                        SurfaceTheme = SurfaceThemeMode.Auto,
                        MediaEnabled = true,
                        AirPodsEnabled = true,
                        ShelfEnabled = true,
                        WeatherEnabled = true,
                        PulseEnabled = true,
                        AirPodsEarDetection = true,
                        IgnoreBrowserMedia = true,
                        BackgroundMusicOrbEnabled = true,
                        LyricsEnabled = true,
                        LyricTranslation = LyricTranslationMode.Both,
                        MonitorTarget = MonitorTargetMode.Specific,
                        TargetMonitorDeviceName = @"\\.\DISPLAY2",
                        IslandScale = IslandScalePreset.Standard,
                        FullscreenBehavior = FullscreenBehavior.GamesOnly,
                    };
                    cfg.SetToolbarItemVisible("power", false);

                    var monitors = new List<MonitorOption>
                    {
                        new(@"\\.\DISPLAY1", lang == UiLanguage.Zh ? "显示器 1" : "Display 1", IsPrimary: true, 2880, 1920),
                        new(@"\\.\DISPLAY2", lang == UiLanguage.Zh ? "显示器 2" : "Display 2", IsPrimary: false, 2560, 1440),
                    };

                    var bridge = CreateSettingsTestBridge(
                        cfg,
                        () => monitors,
                        () => new LocalDataUsageSnapshot(186_420, 3_420, 94_000, 89_000, 14, 3, 9),
                        () => { },
                        () => { },
                        () => { });

                    var win = new SettingsWindow(bridge);
                    try
                    {
                        // Tab 0 General: 滚动至底部使 Display & Behavior（含 Specific 下拉、缩放与全屏避让）完整入镜
                        win.SelectTabForTest(0);
                        FlushDispatcher();
                        win.ContentScroll.ScrollToBottom();
                        FlushDispatcher();
                        var p0 = Path.Combine(outDir, $"wave3-tab0-general-{suffix}.png");
                        RenderElementToPng(win.RenderRoot, p0, win.Width, win.Height);
                        rendered.Add(p0);

                        // Tab 1 Modules: 滚动至底部使 Right-Click Toolbar（含排序按钮、开关与重置按钮）完整入镜
                        win.SelectTabForTest(1);
                        win.ToolbarDrawer.IsExpanded = true;
                        FlushDispatcher();
                        win.ContentScroll.ScrollToBottom();
                        FlushDispatcher();
                        var p1 = Path.Combine(outDir, $"wave3-tab1-modules-{suffix}.png");
                        RenderElementToPng(win.RenderRoot, p1, win.Width, win.Height);
                        rendered.Add(p1);

                        // Tab 2 Music: 整页展示 Ignore browser media + Background music orb + Lyrics Display
                        win.SelectTabForTest(2);
                        win.SourcesDrawer.IsExpanded = true;
                        FlushDispatcher();
                        win.ContentScroll.ScrollToBottom();
                        FlushDispatcher();
                        var p2 = Path.Combine(outDir, $"wave3-tab2-music-{suffix}.png");
                        RenderElementToPng(win.RenderRoot, p2, win.Width, win.Height);
                        rendered.Add(p2);

                        // Tab 4 About: 滚动至底部使 Local Data & Config 与 2×2 底部链接卡片完整入镜
                        win.SelectTabForTest(4);
                        win.DataDrawer.IsExpanded = true;
                        FlushDispatcher();
                        win.ContentScroll.ScrollToBottom();
                        FlushDispatcher();
                        var p5 = Path.Combine(outDir, $"wave3-tab5-about-{suffix}.png");
                        RenderElementToPng(win.RenderRoot, p5, win.Width, win.Height);
                        rendered.Add(p5);
                    }
                    finally
                    {
                        win.Close();
                    }
                }

                RenderPack(UiLanguage.En, "en");
                RenderPack(UiLanguage.Zh, "zh");
                return (true, $"{rendered.Count} screenshots rendered");
            }
            finally
            {
                Loc.SetLanguage(prevLang, notify: false);
            }
        });

        Console.WriteLine(ok ? $"✓ Wave 3 截图渲染完成：{outDir} ({detail})" : $"✗ Wave 3 截图渲染失败：{detail}");
        return ok;
    }

    private static SettingsBridge CreateSettingsTestBridge(
        AppConfig cfg,
        Func<IReadOnlyList<MonitorOption>> getMonitors,
        Func<LocalDataUsageSnapshot> getUsage,
        Action clearClip,
        Action clearFiles,
        Action clearRecent)
    {
        var providerStates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["power"] = true,
            ["volume"] = true,
            ["usb"] = true,
            ["network"] = true,
            ["clipboard"] = true,
            ["agy-quota"] = true,
        };

        SettingsBridge? bridgeRef = null;
        var bridge = new SettingsBridge
        {
            Config = cfg,
            ToggleExpanded = () => { },
            Exit = () => { },
            ResetPosition = () => { },
            OpenClipboardShelf = () => { },
            OpenFilesShelf = () => { },
            SetDotMode = v => { cfg.DotMode = v; bridgeRef?.NotifyChanged(); },
            SetMedia = v => { cfg.MediaEnabled = v; bridgeRef?.NotifyChanged(); },
            SetAirPodsEnabled = v => { cfg.AirPodsEnabled = v; bridgeRef?.NotifyChanged(); },
            SetShelfEnabled = v => { cfg.ShelfEnabled = v; bridgeRef?.NotifyChanged(); },
            IsProviderEnabled = id => providerStates.TryGetValue(id, out var on) ? on : true,
            SetProviderEnabled = (id, v) => { providerStates[id] = v; bridgeRef?.NotifyChanged(); },
            SetPulse = v => cfg.PulseEnabled = v,
            SetAirPodsEarDetection = v => cfg.AirPodsEarDetection = v,
            SetLyrics = v => cfg.LyricsEnabled = v,
            SetLyricTranslation = v => cfg.LyricTranslation = v,
            SetLyricOffset = v => cfg.LyricOffsetMs = v,
            SetWeather = v => cfg.WeatherEnabled = v,
            SetLocation = (lat, lon, reg) => { cfg.Latitude = lat; cfg.Longitude = lon; cfg.WeatherRegion = reg; },
            HotkeyLabel = k => k == HotkeyKind.Expand ? "Ctrl+Shift+Space" : "Ctrl+Shift+D",
            SetHotkey = (_, spec) => spec,
            SubscribeHotkeyFired = _ => { },
            UnsubscribeHotkeyFired = _ => { },
            SetAutoStart = _ => true,
            AutoStartEnabled = () => true,
            SetStartMenu = _ => true,
            StartMenuRegistered = () => true,
            OpenConfigFolder = () => { },
            GetSurfaceTheme = () => cfg.SurfaceTheme,
            SetSurfaceTheme = m => { cfg.SurfaceTheme = m; bridgeRef?.NotifyChanged(); },
            GetAvailableMonitors = getMonitors,
            GetLocalDataUsage = getUsage,
            ClearClipboardHistory = () => { clearClip(); bridgeRef?.NotifyChanged(); },
            ClearFileShelf = () => { clearFiles(); bridgeRef?.NotifyChanged(); },
            ClearRecentMediaHistory = () => { clearRecent(); bridgeRef?.NotifyChanged(); },
            Providers =
            [
                new ProviderToggle("power", "电源", v => providerStates["power"] = v),
                new ProviderToggle("volume", "音量", v => providerStates["volume"] = v),
                new ProviderToggle("usb", "U 盘插拔", v => providerStates["usb"] = v),
                new ProviderToggle("network", "网络状态", v => providerStates["network"] = v),
            ],
        };
        bridgeRef = bridge;
        return bridge;
    }

    private static void RenderElementToPng(FrameworkElement element, string path, double elemW, double elemH)
    {
        const double scale = 2.0;
        const double pad = 12.0;

        element.Measure(new Size(elemW, elemH));
        element.Arrange(new Rect(0, 0, elemW, elemH));
        element.UpdateLayout();

        var elemPxW = Math.Max(1, (int)Math.Ceiling(elemW * scale));
        var elemPxH = Math.Max(1, (int)Math.Ceiling(elemH * scale));
        var elemRtb = new RenderTargetBitmap(elemPxW, elemPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        elemRtb.Render(element);
        elemRtb.Freeze();

        var outW = elemW + (pad * 2);
        var outH = elemH + (pad * 2);
        var outPxW = Math.Max(1, (int)Math.Ceiling(outW * scale));
        var outPxH = Math.Max(1, (int)Math.Ceiling(outH * scale));

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb(0x28, 0x30, 0x42),
                Color.FromRgb(0x18, 0x1D, 0x2A),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, outW, outH));
            dc.DrawImage(elemRtb, new Rect(pad, pad, elemW, elemH));
        }

        var outRtb = new RenderTargetBitmap(outPxW, outPxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
        outRtb.Render(dv);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(outRtb));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private static byte[] CreateSolidTestPngBytes()
    {
        const int w = 32;
        const int h = 32;
        var pixels = new byte[w * h * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0x88;     // B
            pixels[i + 1] = 0x44; // G
            pixels[i + 2] = 0xCC; // R
            pixels[i + 3] = 0xFF; // A
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static void StepFrames(IslandWindow win, int frames, double dt = 1.0 / 60.0)
    {
        for (var i = 0; i < frames; i++)
            win.StepRenderFrameForTest(dt);
    }

    private static (bool Ok, string Detail) RunSta(Func<(bool Ok, string Detail)> body)
    {
        (bool Ok, string Detail) result = (false, "STA 未返回");
        Exception? captured = null;

        var sta = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.Resources["IconFont"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
                    app.Resources["UiFont"] = new FontFamily("Microsoft YaHei UI, Segoe UI");
                }
                result = body();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                FlushDispatcher();
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        if (!sta.Join(TimeSpan.FromSeconds(45)))
            return (false, "STA 线程超时");

        if (captured is not null)
            return (false, $"STA 异常 {captured.GetType().Name}: {captured.Message}");

        return result;
    }

    private static void WaitForLocalDataSummary(SettingsWindow win, int timeoutMs = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        FlushDispatcher();
        while (string.Equals(win.LocalDataSummaryText.Text, Loc.Settings.LocalDataLoading, StringComparison.Ordinal)
            && sw.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(5);
            FlushDispatcher();
        }
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private sealed class StubActivityProvider(string id) : IIslandProvider
    {
        public string Id { get; } = id;
        public event Action<IslandActivity?>? ActivityChanged;
        public Task StartAsync() => Task.CompletedTask;
        public void Stop() { }
        public void Dispose() { }
        public void Emit(IslandActivity? activity) => ActivityChanged?.Invoke(activity);
    }
}
