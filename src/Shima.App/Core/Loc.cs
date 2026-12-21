namespace Shima.Core;

/// <summary>
/// 全应用轻量双语本地化中心（English / 简体中文）。
///
/// 零外部资源依赖、零反射、读取仅一次 volatile 判定，支持运行时即时切换全应用文案（设置页、托盘、
/// 右键工具栏、主岛卡片及各 Provider）。专有名词（Shima、AirPods、AGY、UTC+8、WASAPI、模型名等）
/// 统一保留原文。
/// </summary>
public static class Loc
{
    private static int _current = (int)UiLanguage.En;

    /// <summary>当前生效语言，默认 English。</summary>
    public static UiLanguage Current => (UiLanguage)Volatile.Read(ref _current);

    /// <summary>当前是否为简体中文。</summary>
    public static bool IsZh => Current == UiLanguage.Zh;

    /// <summary>语言变化时触发（供设置页、托盘、主岛及各 Provider 实时重绘）。</summary>
    public static event Action<UiLanguage>? Changed;

    /// <summary>切换当前语言。值未变化时直接返回；<paramref name="notify"/> 为 false 时仅静默同步。</summary>
    public static void SetLanguage(UiLanguage language, bool notify = true)
    {
        if (!Enum.IsDefined(language)) language = UiLanguage.En;
        var prev = (UiLanguage)Interlocked.Exchange(ref _current, (int)language);
        if (notify && prev != language)
        {
            Changed?.Invoke(language);
        }
    }

    /// <summary>按当前语言选取英文或中文文案。</summary>
    public static string Pick(string en, string zh) => IsZh ? zh : en;

    /// <summary>界面语言分段选项标签（双语环境下均保持原名，便于跨语种识别）。</summary>
    public static string LanguageOptionLabel(UiLanguage language) => language switch
    {
        UiLanguage.Zh => "中文",
        _ => "English",
    };

    /// <summary>Provider 显示名称（设置页与托盘菜单共用）。</summary>
    public static string ProviderLabel(string id, string fallback) => id switch
    {
        "power" => Pick("Power", "电源"),
        "volume" => Pick("Volume", "音量"),
        "usb" => Pick("USB Drives", "U 盘插拔"),
        "network" => Pick("Network", "网络状态"),
        "clipboard" => Pick("Clipboard & Screenshots", "剪贴板 / 截图"),
        "side-alerts" => Pick("Quick Status Popups", "快捷状态轻提示"),
        "agy-quota" => Pick("AGY Quota", "AGY 额度"),
        "weather" => Pick("Weather", "天气"),
        "media" => Pick("Music", "音乐"),
        "clock" => Pick("Clock", "时钟"),
        _ => fallback,
    };

    /// <summary>歌词翻译模式标签（设置页分段条与托盘子菜单共用）。</summary>
    public static string LyricTranslationLabel(LyricTranslationMode mode) => mode switch
    {
        LyricTranslationMode.Both => Pick("Original + Translation", "原文 + 译文"),
        LyricTranslationMode.TranslationOnly => Pick("Translation only", "只显示译文"),
        LyricTranslationMode.OriginalOnly => Pick("Original only", "只显示原文"),
        _ => Pick("Original + Translation", "原文 + 译文"),
    };

    /// <summary>右键工具栏视图名称（设置页排序/显隐列表与工具栏提示共用）。</summary>
    public static string ToolbarItemLabel(string providerId) => providerId switch
    {
        "media" => Pick("Music", "音乐"),
        "weather" => Pick("Weather", "天气"),
        "clock" => Pick("Clock", "时钟"),
        "power" => Pick("Battery", "电池"),
        "agy-quota" => Pick("AGY Quota", "AGY 额度"),
        "shelf:clipboard" => Pick("Clipboard", "剪贴板"),
        "shelf:files" => Pick("File Shelf", "文件暂存"),
        _ => ProviderLabel(providerId, providerId),
    };

    /// <summary>多显示器显示策略标签。</summary>
    public static string MonitorTargetLabel(MonitorTargetMode mode) => mode switch
    {
        MonitorTargetMode.Specific => Pick("Specific", "指定屏幕"),
        MonitorTargetMode.FollowCursor => Pick("Follow cursor", "跟随鼠标"),
        _ => Pick("Primary", "主显示器"),
    };

    /// <summary>岛体缩放档位完整标签。</summary>
    public static string IslandScaleLabel(IslandScalePreset preset) => preset switch
    {
        IslandScalePreset.Compact => Pick("Compact · 90%", "紧凑 · 90%"),
        IslandScalePreset.Large => Pick("Large · 115%", "宽大 · 115%"),
        _ => Pick("Standard · 100%", "标准 · 100%"),
    };

    /// <summary>岛体缩放档位短标签。</summary>
    public static string IslandScaleShortLabel(IslandScalePreset preset) => preset switch
    {
        IslandScalePreset.Compact => Pick("Compact", "紧凑"),
        IslandScalePreset.Large => Pick("Large", "宽大"),
        _ => Pick("Standard", "标准"),
    };

    /// <summary>全屏避让行为标签。</summary>
    public static string FullscreenBehaviorLabel(FullscreenBehavior behavior) => behavior switch
    {
        FullscreenBehavior.GamesOnly => Pick("Games only", "仅游戏避让"),
        FullscreenBehavior.AlwaysShow => Pick("Always show", "始终显示"),
        _ => Pick("Auto-hide", "自动避让"),
    };

    /// <summary>应用级（启动报错等）文案。</summary>
    public static class App
    {
        public static string StartupFailedTitle => Pick("Shima Startup Failed", "Shima 启动失败");
        public static string StartupFailedMessage(string errorMessage, string crashPath) => Pick(
            $"Shima failed to start: {errorMessage}\n\nDetailed log written to:\n{crashPath}",
            $"Shima 启动失败：{errorMessage}\n\n详细日志已写入：\n{crashPath}");
        public static string UpdateRelaunchFailedTitle => Pick(
            "Update relaunch failed",
            "更新后自动重启失败");
        public static string UpdateRelaunchFailedSubtitle(string errorCode) => Pick(
            $"Recovered launch ({errorCode}) · Check Settings → About",
            $"已兜底重新拉起 ({errorCode}) · 请在设置 → 关于中查看");
        public static string UpdateRolledBackTitle => Pick(
            "Update failed & rolled back",
            "更新失败，已回滚旧版本");
        public static string UpdateRolledBackSubtitle(string errorCode) => Pick(
            $"Restored previous version ({errorCode})",
            $"已恢复先前版本 ({errorCode})");
        public static string UpdateGenericFailedTitle => Pick(
            "Last update failed",
            "上次更新未完成");
        public static string UpdateGenericFailedSubtitle(string errorCode) => Pick(
            $"Reason: {errorCode} · Check Settings → About",
            $"原因: {errorCode} · 请在设置 → 关于中查看");

        public static string UpdateFailureSummary(string errorCode, string? detail)
        {
            if (errorCode.StartsWith("relaunch_failed", StringComparison.OrdinalIgnoreCase))
            {
                return Pick(
                    $"Previous update replaced the app, but automatic relaunch failed ({errorCode}).",
                    $"上次更新已替换程序，但自动重启失败（{errorCode}）。");
            }

            if (errorCode.StartsWith("replace_failed_rolled_back", StringComparison.OrdinalIgnoreCase))
            {
                return Pick(
                    $"Could not replace executable; rolled back to previous version ({errorCode}).",
                    $"替换程序文件失败，已自动回滚至旧版本（{errorCode}）。");
            }

            return string.IsNullOrWhiteSpace(detail)
                ? Pick($"Previous update failed ({errorCode}).", $"上次更新失败（{errorCode}）。")
                : Pick($"Previous update failed ({errorCode}: {detail}).", $"上次更新失败（{errorCode}: {detail}）。");
        }
    }

    /// <summary>设置窗口全部文案（6 页双栏卡片布局）。</summary>
    public static class Settings
    {
        // 窗口 / 品牌 / 导航 / 底栏
        public static string WindowTitle => Pick("Shima Settings", "Shima 设置");
        public static string BrandSubtitle => Pick("Island Preferences", "灵动岛偏好设置");
        public static string NavGeneral => Pick("General", "通用与外观");
        public static string NavModules => Pick("Modules", "功能模块");
        public static string NavMusic => Pick("Music & Lyrics", "音乐与歌词");
        public static string NavWeather => Pick("Weather", "天气与位置");
        public static string NavHotkeys => Pick("Hotkeys", "全局热键");
        public static string NavAbout => Pick("About", "关于");

        public static (string Title, string Subtitle) PageMeta(int tabIndex) => tabIndex switch
        {
            0 => (Pick("General", "通用与外观"),
                  Pick("Island appearance, language, window position & startup",
                       "管理灵动岛外观、界面语言、窗口位置与开机启动")),
            1 => (Pick("Modules", "功能模块"),
                  Pick("Toggle modules on demand; disabled ones stop immediately.",
                       "按需启用模块，关闭后立即停止检测并从工具栏隐藏。")),
            2 => (Pick("Music & Lyrics", "音乐与歌词"),
                  Pick("Audio spectrum, AirPods ear detection, live lyrics & timing sync",
                       "音频频谱、耳机入耳联动、逐句歌词与时间同步")),
            3 => (Pick("Weather & Location", "天气与位置"),
                  Pick("Minute-level rain alerts, weather warnings & location privacy",
                       "分钟级降水提醒、气象灾害预警与定位隐私控制")),
            4 => (Pick("Global Hotkeys", "全局热键"),
                  Pick("Customize shortcuts and press right away to verify they work",
                       "自定义快捷键，录入后请当场按下验证是否生效")),
            5 => (Pick("About Shima", "关于 Shima"),
                  Pick("Version, feedback & privacy",
                       "版本信息、意见反馈与隐私承诺")),
            _ => (Pick("General", "通用与外观"), ""),
        };

        public static string CloseTooltip => Pick("Close", "关闭");
        public static string CloseTooltipWithKey => Pick("Close (Esc)", "关闭 (Esc)");
        public static string MinimizeTooltip => Pick("Minimize", "最小化");
        public static string FullScreenTooltip => Pick("Full screen (F11)", "全屏显示 (F11)");
        public static string ExitFullScreenTooltip => Pick("Exit full screen (F11)", "退出全屏 (F11)");
        public static string FooterSaved => Pick("Changes apply and save immediately", "改动即时生效并保存");
        public static string FooterLiveBadge => Pick("Changes apply live", "改动即时生效");
        public static string OpenFolderButtonShort => Pick("Config folder", "打开配置目录");
        public static string OpenFolderTooltip => Pick("Open folder containing config.json", "打开 config.json 所在目录");

        // 重置操作
        public static string ResetPageButton => Pick("Reset page", "恢复本页");
        public static string ResetPageDone => Pick("Page restored to defaults", "已恢复本页默认");
        public static string ResetAllButton => Pick("Reset all settings", "恢复全部默认");
        public static string ResetAllConfirm => Pick("Confirm reset", "确认重置");
        public static string ResetAllCancel => Pick("Cancel", "取消");
        public static string ResetAllDone => Pick("All settings restored", "已恢复全部默认");
        public static string ResetFailed => Pick("Reset failed. Try again.", "重置失败，请重试");
        public static string SaveFailed => Pick("Changes not saved", "改动未保存");
        public static string SaveReadOnly => Pick("Read-only. Not saved.", "配置只读，未保存");
        public static string RetrySave => Pick("Retry save", "重试保存");

        // Page 1: 通用与外观
        public static string SectionAppearance => Pick("Appearance", "外观");
        public static string SectionShapePosition => Pick("Appearance & Position", "岛体外观与位置");
        public static string LanguageLabel => Pick("Language", "界面语言");
        public static string LanguageHint => Pick(
            "Applies immediately across Settings, tray, and island.",
            "立即切换设置、托盘与岛体的显示语言，无需重启。");
        public static string SurfaceThemeLabel => Pick("Appearance", "外观");
        public static string SurfaceThemeHint => Pick(
            "Auto switches to light over dark backgrounds",
            "自动模式会在深色背景上切换为浅色岛");
        public static string SurfaceAuto => Pick("Auto", "自动");
        public static string SurfaceDark => Pick("Dark", "深色");
        public static string SurfaceLight => Pick("Light", "浅色");
        public static string AdaptiveLightSurfaceLabel => Pick("Adaptive light surface", "深色背景自动变白");
        public static string AdaptiveLightSurfaceHint => Pick(
            "Smoothly switches to a light island over dark backgrounds",
            "深色背景上自动切换为浅色岛体，保持清晰可见");
        public static string DotModeLabel => Pick("Dot mode", "灵动点模式");
        public static string DotModeHint => Pick(
            "Shrinks the island into a slim top bar; keep a global hotkey handy.",
            "收成顶部细横条，建议保留一个全局热键随时呼出。");
        public static string DotModeCardHint => Pick(
            "Shrinks into a slim top bar; hover to expand smoothly.",
            "收成顶部细横条，鼠标移到顶部即可平滑展开。");
        public static string HoverAutoExpandLabel => Pick("Expand on hover", "悬停自动展开");
        public static string HoverAutoExpandCardHint => Pick(
            "Immediately expands the detail card when you hover over the island and collapses right away when you move away.",
            "鼠标移入岛体立即展开详情卡，移开后立即平滑收起（仍可点击切换）。");
        public static string ResetPositionLabel => Pick("Reset window position", "窗口位置复位");
        public static string ResetPositionHint => Pick(
            "Re-centers the island at the top of your primary screen.",
            "将岛体重新居中召回主屏顶部。");
        public static string ResetPositionButton => Pick("Re-center island", "居中召回岛体");

        // Page 1: 多显示器、岛体缩放与全屏避让
        public static string SectionDisplayBehavior => Pick("Display & Behavior", "显示与行为");
        public static string MonitorTargetLabel => Pick("Display monitor", "显示位置");
        public static string MonitorTargetHint => Pick(
            "Choose which screen hosts Shima, or follow your cursor automatically.",
            "选择 Shima 停靠的显示器，或自动跟随鼠标所在屏幕。");
        public static string MonitorTargetPrimary => Pick("Primary", "主显示器");
        public static string MonitorTargetSpecific => Pick("Specific", "指定屏幕");
        public static string MonitorTargetFollowCursor => Pick("Follow cursor", "跟随鼠标");
        public static string MonitorSelectLabel => Pick("Target display", "目标显示器");
        public static string MonitorSelectHint => Pick(
            "Falls back to the primary display if disconnected.",
            "若该显示器已断开，将自动回落到主显示器。");
        public static string MonitorPrimaryBadge => Pick("Primary", "主屏");
        public static string MonitorNotConnected(string deviceName) => Pick(
            $"{deviceName} (disconnected)",
            $"{deviceName}（未连接）");
        public static string MonitorSingleDisplayHint => Pick(
            "Only one display detected right now.",
            "当前仅检测到 1 台显示器。");

        public static string IslandScaleLabel => Pick("Island scale", "岛体缩放");
        public static string IslandScaleHint => Pick(
            "Scales the pill and expanded cards uniformly.",
            "等比缩放胶囊与展开卡片，保持清晰圆角与边距。");
        public static string IslandScaleCompact => Pick("90% Compact", "90% 紧凑");
        public static string IslandScaleStandard => Pick("100% Standard", "100% 标准");
        public static string IslandScaleLarge => Pick("115% Large", "115% 宽大");

        public static string FullscreenBehaviorLabel => Pick("Fullscreen behavior", "全屏避让");
        public static string FullscreenBehaviorHint => Pick(
            "Auto-hide yields to all fullscreen apps; Games only stays visible in browser F11, IDE & video fullscreen.",
            "自动避让会在任意全屏时隐藏；仅游戏避让允许浏览器 F11、IDE 与全屏视频时保持可见。");
        public static string FullscreenAutoHide => Pick("Auto-hide", "自动避让");
        public static string FullscreenGamesOnly => Pick("Games only", "仅游戏避让");
        public static string FullscreenAlwaysShow => Pick("Always show", "始终显示");

        // Page 2: 功能模块
        public static string SectionCoreModules => Pick("Core Modules", "核心模块");
        public static string ModuleMediaLabel => Pick("Music & Media", "音乐与媒体");
        public static string ModuleMediaHint => Pick(
            "Playback controls, live lyrics, and audio spectrum; turn off if unused",
            "播放控制、逐句歌词与音频频谱；不听歌可关闭");
        public static string ModuleAgyQuotaLabel => Pick("AGY Quota Monitor", "AGY 额度监控");
        public static string ModuleAgyQuotaHint => Pick(
            "Locally tracks Antigravity quota & status; turn off if unused",
            "本地监测 Antigravity 配额与运行状态；非 AGY 用户可关闭");
        public static string AgySyncConnected => Pick("Live quota synced", "已连接实时额度");
        public static string AgySyncLocalOnly => Pick("Local activity only", "仅本地活动统计");
        public static string AgySyncToolButton => Pick("Standalone Quota Sync", "独立额度同步组件");
        public static string AgyAliasesTitle => Pick("Tracked accounts", "已识别账号");
        public static string AgyAccountsTitle(int count) => count > 0
            ? Pick($"Tracked accounts ({count})", $"已识别账号 ({count})")
            : AgyAliasesTitle;
        public static string AgyAliasesHint => Pick(
            "Aliases & remove · local only · never shows email",
            "短别名与删除 · 仅存本地 · 绝不展示邮箱");
        public static string AgyAliasesPlaceholder => Pick("e.g. Main", "如 主号");
        public static string AgyAccountActiveBadge => Pick("Active", "当前");
        public static string AgyAccountRemoveTooltip => Pick(
            "Remove this account from Shima (restorable)",
            "从 Shima 删除此账号（可随时恢复）");
        public static string AgyAccountRestoreSingleTooltip => Pick(
            "Restore this account",
            "恢复此账号");
        public static string AgyHiddenAccountsSummary(int count) => Pick(
            count == 1 ? "1 removed" : $"{count} removed",
            $"已删除 {count} 个账号");
        public static string AgyRestoreHiddenButton => Pick("Restore all", "全部恢复");
        public static string ClipboardRetentionLabel => Pick("Clipboard retention", "剪贴板留存");
        public static string FilesRetentionLabel => Pick("File shelf retention", "文件板留存");
        public static string ClipboardRetentionOptionLabel(ClipboardRetentionMode mode) => mode switch
        {
            ClipboardRetentionMode.OneHour => "1h",
            ClipboardRetentionMode.FiveHours => "5h",
            ClipboardRetentionMode.TwelveHours => "12h",
            ClipboardRetentionMode.OneDay => "24h",
            ClipboardRetentionMode.SevenDays => Pick("7d", "7天"),
            ClipboardRetentionMode.Never => Pick("Never", "永久"),
            ClipboardRetentionMode.Custom => Pick("Custom", "自定义"),
            _ => "5h",
        };
        public static string FilesRetentionOptionLabel(FilesRetentionMode mode) => mode switch
        {
            FilesRetentionMode.OneHour => "1h",
            FilesRetentionMode.FiveHours => "5h",
            FilesRetentionMode.TwelveHours => "12h",
            FilesRetentionMode.OneDay => "24h",
            FilesRetentionMode.ClearOnExit => Pick("On exit", "退出清空"),
            FilesRetentionMode.Custom => Pick("Custom", "自定义"),
            _ => "5h",
        };
        public static string RetentionUnitHours => Pick("hr", "小时");
        public static string RetentionUnitMinutes => Pick("min", "分钟");
        public static string RetentionUnitToggleTooltip => Pick("Click to switch hours / minutes", "点击切换小时 / 分钟");
        public static string CustomRetentionHint => Pick("1 min – 30 days", "支持 1 分钟 – 30 天");
        public static string ModuleWeatherLabel => Pick("Weather & Rain Alerts", "天气与降水提醒");
        public static string ModuleWeatherHint => Pick(
            "Minute-level rain forecasts and severe weather warnings",
            "分钟级降水预报与气象灾害预警");
        public static string ModuleAirPodsLabel => Pick("AirPods Bluetooth", "AirPods 蓝牙交互");
        public static string ModuleAirPodsHint => Pick(
            "Lid-open popup, battery sync, and auto-pause when removed",
            "开盖弹窗、电量联动与摘耳自动暂停");
        public static string ModuleShelfLabel => Pick("Clipboard & File Shelf", "剪贴板与文件中转站");
        public static string ModuleShelfHint => Pick(
            "Local clipboard history and temporary file stash panel",
            "本地剪贴板历史与临时文件暂存面板");
        public static string SectionSystemEvents => Pick("System Notifications", "系统状态提醒");
        public static string BadgeLocationNetwork => Pick("Location + Network", "定位 + 联网");
        public static string BadgeNetwork => Pick("Network", "需联网");

        // Page 2: 右键工具栏排序与显隐
        public static string SectionToolbarLayout => Pick("Right-Click Toolbar", "右键工具栏");
        public static string ToolbarLayoutHint => Pick(
            "Reorder or hide icons in the right-click toolbar without turning off background modules.",
            "自定义右键工具栏图标顺序与显隐；隐藏图标不会关闭对应后台模块。");
        public static string ToolbarMoveUpTooltip => Pick("Move up", "上移");
        public static string ToolbarMoveDownTooltip => Pick("Move down", "下移");
        public static string ToolbarToggleVisibleTooltip => Pick("Show or hide in toolbar", "在工具栏中显示或隐藏");
        public static string ToolbarModuleOffBadge => Pick("Module off", "模块已关");
        public static string ToolbarResetOrderButton => Pick("Reset order", "恢复默认顺序");
        public static string ToolbarAllHiddenNotice => Pick(
            "All toolbar icons are hidden — right-click toolbar will stay closed.",
            "已隐藏全部工具栏图标，右键工具栏将不会弹出。");

        // Page 3: 音乐与歌词
        public static string MediaDisabledBannerText => Pick(
            "\"Music & Media\" is turned off — enable it for these options to take effect",
            "「音乐与媒体」模块已关闭，启用后以下选项生效");
        public static string EnableNowButton => Pick("Enable now", "立即启用");
        public static string SectionPlaybackHeadphones => Pick("Playback & Headphones", "播放与耳机");
        public static string PulseLabel => Pick("Audio spectrum pulse", "频谱随音乐律动");
        public static string PulseHint => Pick(
            "Animates spectrum bars in real time to your system audio.",
            "随系统播放的声音实时驱动频谱条律动。");
        public static string PulseCardHint => Pick(
            "Animates spectrum bars in real time to your system audio.",
            "随系统播放的声音实时驱动频谱条律动。");
        public static string IgnoreBrowserMediaLabel => Pick("Ignore browser media", "忽略浏览器媒体");
        public static string IgnoreBrowserMediaHint => Pick(
            "Skips Chrome, Edge, Firefox, Brave, Opera & Vivaldi sessions so web videos don't take over the music card.",
            "过滤 Chrome、Edge、Firefox、Brave、Opera 与 Vivaldi 的网页媒体会话，避免网页视频抢占音乐卡片。");
        public static string BackgroundMusicOrbLabel => Pick("Background music orb", "后台音乐频谱圆球");
        public static string BackgroundMusicOrbHint => Pick(
            "Shows a compact audio spectrum orb beside the island when another view or alert is active.",
            "岛体显示其他视图或通知时，在右侧保留紧凑的音乐频谱圆球。");

        public static string SectionHeadphones => Pick("Headphones", "耳机");
        public static string EarDetectionLabel => Pick("Auto-pause when AirPods are removed", "摘下 AirPods 自动暂停播放");
        public static string EarDetectionShortLabel => Pick("Auto-pause on AirPods removal", "摘下 AirPods 自动暂停");
        public static string EarDetectionHint => Pick(
            "Detects in-ear status locally; pauses when removed and resumes within 60s.",
            "本地检测耳机佩戴状态，摘下自动暂停，60 秒内戴回自动恢复。");
        public static string EarDetectionCardHint => Pick(
            "Local in-ear detection; pauses on removal, resumes within 60s.",
            "本地检测佩戴状态，摘下自动暂停，60 秒内戴回恢复。");
        public static string EarDetectionNeedAirPodsHint => Pick(
            "Enable \"AirPods Bluetooth\" in Modules first for auto-pause to take effect.",
            "需先在「功能模块」中开启「AirPods 蓝牙交互」，摘耳暂停才会生效。");

        public static string SectionLyrics => Pick("Lyrics", "歌词");
        public static string SectionLyricsDisplay => Pick("Lyrics Display", "歌词显示");
        public static string LyricsLabel => Pick("Show live lyrics", "显示逐句歌词");
        public static string LyricsHint => Pick(
            "Uses network: sends the track title to fetch lyrics in memory only; nothing is saved to disk.",
            "需要联网：仅发送当前曲目名获取歌词，只驻留内存不落盘，关闭即停。");
        public static string LyricsCardHint => Pick(
            "Uses network: fetches lyrics in memory only; stops immediately when off.",
            "需联网获取逐句歌词；仅驻留内存不落盘，关闭后即停止请求。");
        public static string LyricsAmllLabel => Pick(
            "AMLL TTML DB (NetEase precision overlay)",
            "优先匹配 AMLL TTML 精校词库");
        public static string LyricsAmllHint => Pick(
            "Queries community CC0 TTML mirrors (amll-ttml-db.gbclstudio.cn / cdn.jsdelivr.net / raw.githubusercontent.com) by NetEase ID first; falls back automatically.",
            "按网易云曲目 ID 优先查询社区 CC0 精校逐字词库（amll-ttml-db.gbclstudio.cn / cdn.jsdelivr.net / raw.githubusercontent.com），未命中自动回退。");
        public static string LyricsLrclibLabel => Pick(
            "LRCLIB (Spotify / Western & fallback)",
            "启用 LRCLIB 开源词库");
        public static string LyricsLrclibHint => Pick(
            "Queries lrclib.net with duration-locked (±3s) matching for non-NetEase players and fallback, with anchor-verified NetEase translation complement.",
            "查询 lrclib.net 为非网易云播放器提供时长校核（±3 秒）同步歌词并作兜底，外语歌自动交叉校核补全网易云译文。");

        /// <summary>歌词卡片中当前生效歌词源状态行文案。</summary>
        public static string LyricActiveSourceStatus(LyricSourceKind source, bool lyricsEnabled = true)
        {
            if (!lyricsEnabled)
                return Pick("Active lyric source: Off", "当前歌词源：未开启");

            return source switch
            {
                LyricSourceKind.AmllTtml => Pick(
                    "Active lyric source: AMLL TTML (syllable-calibrated)",
                    "当前歌词源：AMLL TTML（人工精校逐字）"),
                LyricSourceKind.NetEaseYrc => Pick(
                    "Active lyric source: NetEase YRC (word-synced)",
                    "当前歌词源：网易云逐字（YRC）"),
                LyricSourceKind.NetEaseLrc => Pick(
                    "Active lyric source: NetEase LRC",
                    "当前歌词源：网易云（LRC）"),
                LyricSourceKind.Lrclib => Pick(
                    "Active lyric source: LRCLIB (duration-locked)",
                    "当前歌词源：LRCLIB（时长校核）"),
                LyricSourceKind.LrclibWithNetEaseTranslation => Pick(
                    "Active lyric source: LRCLIB + NetEase translation",
                    "当前歌词源：LRCLIB + 网易云译文"),
                _ => Pick(
                    "Active lyric source: Waiting for synced lyrics",
                    "当前歌词源：等待同步歌词"),
            };
        }

        public static string LyricTranslationLabel => Pick("Foreign lyric translation", "外语歌的翻译");
        public static string LyricTranslationShortLabel => Pick("Foreign lyric translation", "外语歌翻译");
        public static string LyricTranslationHint => Pick(
            "Automatically translates foreign tracks; Chinese songs are left untouched.",
            "外语歌自动显示译文，中文歌保持原样，不增加额外请求。");
        public static string LyricTranslationCardHint => Pick(
            "Automatically translates foreign tracks without extra requests.",
            "外语歌自动显示译文，中文歌自动跳过。");
        public static string LyricAutoLatencyLabel => Pick(
            "Adaptive headphone latency",
            "自适应耳机延迟");
        public static string LyricAutoLatencyHint => Pick(
            "Automatically calibrates Bluetooth and wireless headphone delay by model; turn off to control timing purely with the sliders below.",
            "按蓝牙与无线耳机型号及链路自动补偿音频延迟；关闭后取消自动补偿，完全由下方滑块手动控制。");
        public static string LyricTimingQuickBanner => Pick(
            "Audio & lyric latency can be fine-tuned anytime — adjust the sliders below to your most comfortable timing.",
            "音频与歌词延迟可按个人听感随时微调，下方滑块支持扬声器 / 耳机分别调成最舒服的 timing。");
        public static string LyricTimingQuickJumpButton => Pick(
            "Adjust timing ↓",
            "去调整 ↓");
        public static string LyricTimingTipTitle => Pick(
            "Tune audio latency to your most comfortable timing",
            "自由微调音频延迟 · 调成你最舒服的 Timing");
        public static string LyricTimingTipBody => Pick(
            "Every player, pair of headphones, and ear feels rhythm slightly differently. Drag the sliders below anytime (saved separately for speakers and headphones) until lyrics land on your sweet spot — slide right (+) if early, left (−) if late.",
            "不同播放器、蓝牙耳机与个人听感节奏各有差异。随时拖动下方滑块（扬声器与耳机独立记忆），把歌词偏移调成自己最舒服的同步 timing——歌词偏早向右拉（延后），偏慢向左拉（提前）。");
        public static string LyricOffsetLabel => Pick("Lyric timing offset (ms)", "歌词偏移");
        public static string LyricOffsetShortLabel => Pick("Lyric offset · Speakers", "歌词偏移 · 扬声器");
        public static string LyricOffsetHeadphoneLabel => Pick("Lyric offset · Headphones / AirPods", "歌词偏移 · 耳机 / AirPods");
        public static string LyricOffsetHeadphoneResetButton => Pick("Reset to 0", "归零");
        public static string LyricOffsetHeadphoneResetTooltip => Pick(
            "Reset headphone timing offset to 0 ms",
            "将耳机歌词偏移重置为 0 ms");
        public static string LyricOffsetTrackLabel => Pick("Lyric offset · This track (extra)", "当前曲目微调（叠加生效）");
        public static string LyricOffsetTrackNoTrack => Pick(
            "No track playing · Play a song to fine-tune and remember its offset",
            "未在播放 · 播放歌曲后可单独微调并自动记住");
        public static string LyricOffsetTrackResetTooltip => Pick(
            "Reset this track's extra timing offset to 0 ms",
            "将当前曲目的独立微调归零");
        public static string LyricOffsetTrackSavedCount(int count) => Pick(
            count == 1 ? "Saved custom timing for 1 track" : $"Saved custom timing for {count} tracks",
            $"已为 {count} 首歌记住独立偏移");
        public static string LyricOffsetTrackClearAllButton => Pick("Clear all", "清空全部");
        public static string LyricOffsetTrackClearAllTooltip => Pick(
            "Clear all saved per-track lyric offsets",
            "清除所有已保存的单曲独立歌词偏移");
        public static string LyricOffsetTrackHint => Pick(
            "Stacks on top of your speaker/headphone offset and is remembered automatically for this song.",
            "叠加在当前扬声器/耳机偏移之上，并为当前歌曲自动记住；换设备听歌也无需重调。");
        public static string LyricOffsetHint => Pick(
            "Drag right to delay lyrics, or left to show them earlier.",
            "歌词偏早向右拉（延后），偏慢向左拉（提前）。");
        public static string LyricOffsetCardHint => Pick(
            "Bluetooth & headphone latency is auto-calibrated by model; use these sliders for personal fine-tuning around 0 ms. Early → drag right (+); late → drag left (−).",
            "蓝牙与耳机延迟已按型号自动校准，滑块用于围绕 0 ms 做个人微调。歌词偏早向右拉（延后），偏慢向左拉（提前）。");
        public static string LyricOffsetManualCardHint => Pick(
            "Adaptive headphone latency is off (0 ms); sliders control the full lyric timing offset. Early → drag right (+); late → drag left (−).",
            "已关闭自适应耳机延迟（自动补偿 0 ms），滑块直接控制全部歌词偏移。歌词偏早向右拉（延后），偏慢向左拉（提前）。");

        // Page 3 底部：播放器接入指南（网易云 SMTC 3 步交互引导）
        public static string SectionPlayerSetupGuide => Pick("Player Setup Guide", "播放器接入指南");
        public static string NetEaseGuideCardTitle => Pick(
            "NetEase Cloud Music not showing tracks or lyrics?",
            "网易云音乐无法显示歌曲或歌词？");
        public static string NetEaseGuideCardHint => Pick(
            "NetEase desktop turns off Windows SMTC by default. Only needed if you use NetEase Cloud Music.",
            "网易云桌面版默认关闭系统媒体服务（SMTC），仅使用网易云时需要按 3 步开启。");
        public static string NetEaseGuideOpenButton => Pick("View Guide", "查看引导");
        public static string NetEaseGuideWindowTitle => Pick(
            "Enable SMTC in NetEase Cloud Music",
            "网易云音乐开启 SMTC 指南");
        public static string NetEaseGuideEyebrow(int step) => Pick(
            $"NETEASE CLOUD MUSIC SMTC GUIDE · STEP {step} / 3",
            $"网易云音乐 SMTC 开启指南 · 步骤 {step} / 3");
        public static string NetEaseGuideStepTitle(int step) => step switch
        {
            1 => Pick("Click the Settings gear in the top-right", "点击右上角的「设置」齿轮图标"),
            2 => Pick("Switch to the “System” tab along the top", "在顶部设置栏切换到「系统」"),
            _ => Pick("Check “Enable SMTC” to start syncing", "勾选「开启 SMTC」即刻生效"),
        };
        public static string NetEaseGuideCallout(int step) => step switch
        {
            1 => Pick("Click Settings gear", "点击右上角设置图标"),
            2 => Pick("Select System tab", "点击顶部「系统」标签"),
            _ => Pick("Check Enable SMTC", "勾选「开启 SMTC」"),
        };
        public static (string Before, string Highlight, string After) NetEaseGuideStepDesc(int step) => step switch
        {
            1 => (
                Pick("Open the NetEase Cloud Music desktop app and click the ", "打开网易云音乐电脑客户端，在窗口右上角工具栏中找到并点击 "),
                Pick("Settings gear icon", "设置（齿轮图标）"),
                Pick(" in the top-right title bar.", "。")
            ),
            2 => (
                Pick("Inside Settings, click the ", "进入设置页面后，在上方一排分组菜单中点击 "),
                Pick("System (系统)", "「系统」"),
                Pick(" tab in the top navigation row right next to General.", " 选项卡（位于「常规」右侧）。")
            ),
            _ => (
                Pick("Enable the ", "勾选 "),
                Pick("SMTC checkbox (开启SMTC)", "「开启 SMTC（开启后播放信息同步到系统菜单栏及壁纸等第三方软件）」"),
                Pick(", then skip to another track. Shima will immediately display cover art, track info, and live lyrics.", "，随后在网易云里切一首歌，Shima 灵动岛就会立即显示歌名、封面与逐句歌词。")
            ),
        };
        public static string NetEaseGuideStepTag(int step) => step switch
        {
            1 => Pick("NOTE", "提示"),
            2 => Pick("WHERE", "位置"),
            _ => Pick("PRO TIP", "进阶"),
        };
        public static string NetEaseGuideStepExtra(int step) => step switch
        {
            1 => Pick(
                "Make sure NetEase Cloud Music is updated to v3.1.x+ and is not running elevated as Administrator.",
                "若找不到 SMTC 选项，请先将网易云音乐更新至官方 3.1.x 及以上版本，并确保未以管理员身份单独运行。"),
            2 => Pick(
                "The SMTC toggle sits right beneath the Close Main Panel setting in this section.",
                "系统页面往下略微滚动即可看到「关闭主面板」与 SMTC 系统媒体同步开关。"),
            _ => Pick(
                "Native NetEase SMTC omits timeline position & track ID; install BetterNCM + InfLink-rs if you want live seekbar sync and exact AMLL TTML matching.",
                "网易云原生 SMTC 不上报进度条时间轴；如需拖拽进度条同步与 AMLL 逐字精校词库精准匹配，可选装 BetterNCM + InfLink-rs 插件。"),
        };
        public static string NetEaseGuidePrevButton => Pick("Previous", "上一步");
        public static string NetEaseGuideNextButton => Pick("Next", "下一步");
        public static string NetEaseGuideConfirmButton => Pick("Done, I enabled it", "我已开启，完成");
        public static string NetEaseGuideLoupeOn => Pick("Loupe: On", "放大镜：开");
        public static string NetEaseGuideLoupeOff => Pick("Loupe: Off", "放大镜：关");
        public static string NetEaseGuideKeyboardHint => Pick("← / → Navigate · Esc Close", "← / → 切换步骤 · Esc 关闭");

        /// <summary>判断当前音频输出是否命中了内置耳机/设备型号档案（区别于通用蓝牙/免提/有线兜底）。</summary>
        public static bool IsMatchedAudioLatencyProfile(AudioOutputState? output)
        {
            if (output is null || string.IsNullOrWhiteSpace(output.LatencyProfileLabel))
                return false;

            var label = output.LatencyProfileLabel.Trim();
            return !(label.Equals("Wired / Built-in", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Bluetooth A2DP", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Generic Bluetooth A2DP", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Generic Bluetooth", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Bluetooth (Generic)", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Bluetooth Hands-Free", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Bluetooth Hands-Free (HFP)", StringComparison.OrdinalIgnoreCase)
                || label.Equals("2.4GHz Wireless", StringComparison.OrdinalIgnoreCase)
                || label.Equals("2.4 GHz Wireless", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>歌词卡片中当前输出设备与自动延迟校准状态行文案。</summary>
        public static string LyricAutoLatencyStatus(
            AudioOutputState? output,
            bool autoLatencyEnabled = true,
            int headphoneManualOffsetMs = 0,
            int pipelineCalibrationDeltaMs = 0,
            int? speakerManualOffsetMs = null,
            int trackOffsetMs = 0)
        {
            static string FormatSigned(int v) => v > 0 ? $"+{v}" : v.ToString(System.Globalization.CultureInfo.InvariantCulture);

            string AppendExtras(string baseText, bool isHeadphoneOutput, int autoMs)
            {
                var text = baseText;
                var activeManualMs = isHeadphoneOutput
                    ? headphoneManualOffsetMs
                    : (speakerManualOffsetMs ?? 0);
                if (autoLatencyEnabled && autoMs > 0 && activeManualMs != 0)
                {
                    var total = autoMs + activeManualMs;
                    text += Pick(
                        $" · + manual {FormatSigned(activeManualMs)} ms = total {total} ms",
                        $" · 叠加手动 {FormatSigned(activeManualMs)} ms = 合计 {total} ms");
                }
                if (trackOffsetMs != 0)
                {
                    text += Pick(
                        $" · Track {FormatSigned(trackOffsetMs)} ms",
                        $" · 单曲 {FormatSigned(trackOffsetMs)} ms");
                }
                if (pipelineCalibrationDeltaMs != 0)
                {
                    text += Pick(
                        $" · Self-cal {FormatSigned(pipelineCalibrationDeltaMs)} ms",
                        $" · 音频自校准 {FormatSigned(pipelineCalibrationDeltaMs)} ms");
                }
                return text;
            }

            if (output is null || string.IsNullOrWhiteSpace(output.CurrentName))
            {
                if (!autoLatencyEnabled)
                {
                    return AppendExtras(Pick(
                        "Active output: System default · Adaptive off (manual mode)",
                        "当前输出：系统默认输出 · 已关闭自适应（手动模式）"), isHeadphoneOutput: false, autoMs: 0);
                }

                return AppendExtras(Pick(
                    "Active output: System default · Wired / Built-in · Auto 0 ms",
                    "当前输出：系统默认输出 · 有线 / 内置 · 自动补偿 0 ms"), isHeadphoneOutput: false, autoMs: 0);
            }

            var deviceName = output.CurrentName.Trim();
            var ms = Math.Max(0, output.OutputLatencyMs);
            var isHeadphone = output.IsAirPodsActive;
            var latencyEn = autoLatencyEnabled
                ? (ms > 0 ? $"Auto +{ms} ms" : "Auto 0 ms")
                : "Adaptive off (0 ms)";
            var latencyZh = autoLatencyEnabled
                ? $"自动补偿 {ms} ms"
                : "已关闭自适应（0 ms）";

            if (IsMatchedAudioLatencyProfile(output))
            {
                var model = output.LatencyProfileLabel!.Trim();
                return AppendExtras(Pick(
                    $"Active output: {deviceName} · Matched {model} · {latencyEn}",
                    $"当前输出：{deviceName} · 已收录型号 {model} · {latencyZh}"), isHeadphone, ms);
            }

            var transportEn = output.Transport switch
            {
                AudioTransportKind.BluetoothA2dp => "Generic Bluetooth",
                AudioTransportKind.BluetoothHandsFree => "Bluetooth Hands-Free",
                AudioTransportKind.Wireless24Ghz => "2.4GHz Wireless",
                _ => "Wired / Built-in",
            };
            var transportZh = output.Transport switch
            {
                AudioTransportKind.BluetoothA2dp => "通用蓝牙",
                AudioTransportKind.BluetoothHandsFree => "蓝牙免提",
                AudioTransportKind.Wireless24Ghz => "2.4GHz 无线",
                _ => "有线 / 内置",
            };

            return AppendExtras(Pick(
                $"Active output: {deviceName} · {transportEn} · {latencyEn}",
                $"当前输出：{deviceName} · {transportZh} · {latencyZh}"), isHeadphone, ms);
        }

        // Page 4: 天气与位置
        public static string SectionWeather => Pick("Weather", "天气");
        public static string SectionWeatherService => Pick("Weather Service", "气象服务");
        public static string WeatherLabel => Pick("Rain alerts & weather warnings", "降水提醒与气象灾害预警");
        public static string WeatherHint => Pick(
            "Uses location & network: sends approximate coordinates (~1 km) to fetch rain alerts and weather warnings.",
            "需定位与联网：发送模糊位置（约 1 公里）以获取降水预报和气象预警。");
        public static string WeatherCardHint => Pick(
            "Uses location & network: sends approximate coordinates (~1 km) for rain forecasts and warnings.",
            "发送模糊位置（约 1 公里）获取分钟级降水预报与气象预警。");
        public static string SectionManualLocation => Pick("Manual Location", "手动位置");
        public static string ManualLocationHint => Pick(
            "Leave blank for Windows location, or enter an approximate city area manually.",
            "留空则使用系统定位；填入大致坐标和城市即可跳过自动定位。");
        public static string LocationLabel => Pick("Location", "位置");
        public static string LocationHint => Pick(
            "Leave blank for Windows location; an approximate area works fine.",
            "留空使用系统定位；填写大致经纬度即可，无需精确住址。");
        public static string LatitudeLabel => Pick("Lat", "纬度");
        public static string LongitudeLabel => Pick("Lon", "经度");
        public static string DetectButton => Pick("Detect once", "检测一次");
        public static string DetectCurrentButton => Pick("Detect location", "检测当前位置");
        public static string RegionLabel => Pick("Region", "行政区");
        public static string RegionHint => Pick(
            "Format like \"辽宁省沈阳市\" for warning matching; filling this skips reverse lookup.",
            "形如「辽宁省沈阳市」，用于匹配气象预警，填写后不再反查地址。");
        public static string RegionCardHint => Pick(
            "Format like \"辽宁省沈阳市\" for alert matching; press Enter or click outside to save.",
            "形如「辽宁省沈阳市」，用于匹配气象预警；失焦或按回车保存。");

        public static string DetectInProgress => Pick("Detecting location…", "正在定位…");
        public static string DetectFailed(string? error) => Pick(
            $"Location failed ({error}). Check Windows Settings → Privacy & security → Location and enable \"Location services\" and \"Let desktop apps access your location\".",
            $"定位失败（{error}）。检查系统设置 → 隐私和安全性 → 位置，打开「位置服务」与「让桌面应用访问你的位置」。");
        public static string DetectCoordFound(double lat, double lon, string source) => Pick(
            $"Located {lat:F2}, {lon:F2} (source: {source}). Looking up region…",
            $"已定位到 {lat:F2}, {lon:F2}（来源 {source}）。正在查行政区…");
        public static string DetectDone(double lat, double lon, string region) => Pick(
            $"Filled {lat:F2}, {lon:F2} · {region}. Click elsewhere or press Enter to save; feel free to coarsen it.",
            $"已填入 {lat:F2}, {lon:F2} · {region}。确认后点别处或按回车保存；想模糊化可以直接改粗。");
        public static string DetectRegionFailed(string? error) => Pick(
            $"Coordinates filled, but region lookup failed ({error}). You can enter it manually (e.g. \"辽宁省沈阳市\").",
            $"坐标已填入，但行政区没查到（{error}）。可以手填，形如「辽宁省沈阳市」。");
        public static string DetectError(string errorType) => Pick(
            $"Location error: {errorType}",
            $"定位出错：{errorType}");

        // 事件
        public static string SectionEvents => Pick("Live Events", "显示哪些事件");
        public static string EventsHint => Pick(
            "Brief alerts appear for a few seconds and dismiss automatically.",
            "系统提醒会短暂浮现几秒后自动收起。");

        // Page 5: 全局热键
        public static string SectionHotkeys => Pick("Global Hotkeys", "全局热键");
        public static string SectionHotkeyBindings => Pick("Shortcut Bindings", "快捷键绑定");
        public static string HotkeysHint => Pick(
            "Click a box and press a key combo, then press it right away to verify it works.",
            "点击输入框按下组合键，录入后当场按一下即可验证是否生效。");
        public static string HotkeysCardHint => Pick(
            "Click a box and press a key combo (with Ctrl / Alt / Shift / Win), then press it to test.",
            "点击输入框按组合键（需含修饰键），录入后当场按下即可验证。");
        public static string HotkeyExpandLabel => Pick("Expand / Collapse", "展开 / 收起");
        public static string HotkeyDotLabel => Pick("Dot mode", "灵动点模式");
        public static string HotkeyBoxTooltip => Pick("Click here, then press a key combination", "点这里，然后按组合键");
        public static string HotkeyNone => Pick("(None)", "（无）");
        public static string HotkeyAllTaken => Pick("All fallback combos are in use — pick one manually", "全部候选都被占用了，请自己指定一组");
        public static string HotkeyRegistered => Pick("Registered — press it to test", "已注册，按一下试试");
        public static string HotkeyNeedModifier => Pick("Include at least one of Ctrl / Alt / Win (Shift alone would block capital letters)", "至少要带一个 Ctrl / Alt / Win（只带 Shift 会吞掉全局的大写输入）");
        public static string HotkeyUnsupportedKey => Pick("This key is not supported — try another", "这个键不支持，换一个");
        public static string HotkeyRegisterFailed(string combo) => Pick(
            $"{combo} could not be registered (likely in use); keeping the previous hotkey",
            $"{combo} 注册不上，可能已被别的程序占用；仍在用原来那组");
        public static string HotkeyAwaitingPress(string combo) => Pick(
            $"Set to {combo} — press it now to verify it fires",
            $"已设为 {combo} —— 现在按一下它，验证真的能用");
        public static string HotkeyTestPassed => Pick("✓ Received — this hotkey works", "✓ 收到了，这组热键可用");
        public static string HotkeyTestTimedOut => Pick(
            "Not received — registered, but intercepted by another app. Try another combo.",
            "没收到 —— 注册是成功的，但按键被别的程序截走了。换一组试试。");

        // 系统集成
        public static string SectionSystem => Pick("System", "系统");
        public static string SectionSystemIntegration => Pick("System Integration", "系统集成");
        public static string AutoStartLabel => Pick("Launch at startup", "开机自动启动");
        public static string AutoStartCardHint => Pick(
            "Silently launches Shima in the background when you sign in to Windows.",
            "随 Windows 登录自动在后台静默启动 Shima。");
        public static string AutoStartFailed => Pick(
            "Failed to update startup — may be blocked by policy or security software",
            "设置失败 —— 可能被组策略或安全软件挡住了");
        public static string StartMenuLabel => Pick("Add to Start Menu", "加进开始菜单");
        public static string StartMenuHint => Pick(
            "Adds a Start Menu shortcut so Windows Search can find this app.",
            "在开始菜单添加快捷方式，方便从 Windows 搜索快速打开。");
        public static string StartMenuCardHint => Pick(
            "Adds a Start Menu shortcut for quick search; re-enable if you move the app.",
            "在开始菜单添加快捷方式便于搜索；移动程序后重开即可更新路径。");
        public static string StartMenuFailed => Pick(
            "Could not write to Start Menu — may be blocked by security software",
            "写不进开始菜单 —— 可能被安全软件挡住了");
        public static string OpenFolderButton => Pick("Open config folder", "打开配置文件夹");
        public static string OpenFolderHint => Pick(
            "Contains config.json; settings save here automatically.",
            "内含 config.json；页面上的改动都会自动保存到这里。");

        // Page 6: 关于
        public static string AboutVersion => Pick($"Shima  v{AppVersion}", $"Shima  版本 {AppVersion}");
        // 版本号从程序集读取（csproj <Version>），避免与发布版本脱节
        private static readonly string AppVersion =
            System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v
                ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";
        public static string AboutAuthorCopyright => "© 2026 Miruku-H · Shima";
        public static string AboutContributorsCredit => Pick(
            "Community contributor: @the-snowpear (AGY context & checklist)",
            "社区贡献者：@the-snowpear（AGY 上下文窗口与任务清单）");
        public static string AboutPrivacyPromise => Pick(
            "Core processing stays local with zero telemetry. Anonymous update checks can be turned off above; lyrics & weather stay off by default, and feedback is sent only when you click Submit.",
            "核心数据本机处理、零遥测。仅匿名检查版本更新（可随时关闭），歌词与天气默认关闭，意见反馈仅在你主动点击提交时发送。");
        public static string AboutLinkMyRepo => Pick("GitHub Repo", "GitHub 仓库");
        public static string AboutLinkWebsite => Pick("Website", "官方网站");
        public static string AboutLinkLicense => Pick("MIT License", "MIT 许可证");

        // Page 6: 意见反馈卡片
        public static string FeedbackSectionTitle => Pick("Send Feedback", "意见反馈");
        public static string FeedbackHint => Pick(
            "Sent privately to the developer's inbox — no account required.",
            "直接私密发送至开发者邮箱，无需登录任何账号。");
        public static string FeedbackCategoryBug => Pick("Bug Report", "问题反馈");
        public static string FeedbackCategoryFeature => Pick("Suggestion", "功能建议");
        public static string FeedbackCategoryOther => Pick("Other", "其他");
        public static string FeedbackMessagePlaceholder => Pick(
            "Describe a bug, feature idea, or anything on your mind…",
            "描述你遇到的问题、期待的新功能或使用感受…");
        public static string FeedbackContactPlaceholder => Pick(
            "Contact (optional — email, WeChat, or GitHub for a reply)",
            "联系方式（选填，如邮箱 / 微信 / GitHub，方便回复你）");
        public static string FeedbackIncludeEnvLabel => Pick(
            "Include app version & OS info",
            "附带版本号与系统环境");
        public static string FeedbackIncludeEnvHint(string envPreview) => Pick(
            $"Includes {envPreview} only — no personal files or account data.",
            $"仅附带 {envPreview}，不含任何个人文件或账号信息。");
        public static string FeedbackSubmitButton => Pick("Submit Feedback", "提交反馈");
        public static string FeedbackSubmittingButton => Pick("Sending…", "正在提交…");
        public static string FeedbackSentSuccess => Pick(
            "Sent — thank you for your feedback!",
            "已发送，感谢你的反馈！");
        public static string FeedbackErrorTooShort => Pick(
            "Please enter at least 5 characters before submitting.",
            "请至少输入 5 个字再提交。");
        public static string FeedbackErrorTooLong => Pick(
            "Feedback must be 3,000 characters or fewer.",
            "反馈内容请控制在 3,000 字以内。");
        public static string FeedbackErrorRateLimited(int seconds) => Pick(
            $"Submitted too recently — please try again in about {seconds}s.",
            $"提交过于频繁，请约 {seconds} 秒后再试。");
        public static string FeedbackErrorNetwork => Pick(
            "Could not reach the feedback service. Check your network and try again.",
            "无法连接反馈服务，请检查网络后重试。");
        public static string FeedbackErrorServer => Pick(
            "Submission failed on the server. Please try again later.",
            "反馈服务暂时异常，请稍后重试。");
        public static string FeedbackCharCount(int count, int max) => $"{count} / {max}";

        // Page 6: 软件更新卡片
        public static string AboutUpdateSectionTitle => Pick("Software Update", "软件更新");
        public static string AboutAutoCheckLabel => Pick("Auto-check updates on startup", "启动时自动检查更新");
        public static string AboutAutoCheckHint => Pick(
            "Anonymously fetches the release manifest only — zero telemetry.",
            "仅匿名查询版本清单，零遥测");
        public static string AboutCheckNowButton => Pick("Check for Updates", "检查更新");
        public static string AboutCheckingButton => Pick("Checking…", "检查中…");
        public static string AboutUpdateNowButton => Pick("Update Now", "立即更新");
        public static string AboutCancelDownloadButton => Pick("Cancel", "取消");
        public static string AboutSkipVersionButton => Pick("Skip", "跳过此版本");
        public static string AboutPreviewAnimButton => Pick("Preview", "预览动画");
        public static string AboutOpenReleaseButton => Pick("Release Page", "打开下载页");
        public static string AboutUpdateCurrentLabel(string currentVer) => Pick($"Current v{currentVer}", $"当前 v{currentVer}");
        public static string AboutUpdateAvailableBadge(string currentVer, string newTag) => $"v{currentVer} → {newTag}";
        public static string AboutUpdateUpToDate(string currentVer) => Pick($"Up to date (v{currentVer})", $"已是最新版本 (v{currentVer})");
        public static string AboutUpdateChecking => Pick("Checking for updates…", "正在检查更新…");
        public static string AboutUpdateAvailableStatus => Pick("Update available", "发现新版本");
        public static string AboutUpdateSkippedStatus(string skippedTag) => Pick(
            $"Version {skippedTag} skipped",
            $"已跳过版本 {skippedTag}");
        public static string AboutUpdateDownloading(int pct, double receivedMb, double totalMb) => totalMb > 0.01
            ? Pick($"Downloading {pct}% ({receivedMb:F1} / {totalMb:F1} MB)…", $"正在下载 {pct}%（{receivedMb:F1} / {totalMb:F1} MB）…")
            : Pick($"Downloading ({receivedMb:F1} MB)…", $"正在下载（{receivedMb:F1} MB）…");
        public static string AboutUpdateVerifying => Pick("Verifying SHA-256…", "正在校验 SHA-256…");
        public static string AboutUpdateApplying => Pick("Applying update & restarting…", "正在更新并重启 Shima…");
        public static string AboutUpdateTargetNotWritable => Pick(
            "Install folder is read-only — download from Release Page.",
            "当前目录无写入权限，请前往发布页手动下载。");
        public static string AboutUpdateError(string? detail) => string.IsNullOrWhiteSpace(detail)
            ? Pick("Update check failed. Try again later.", "更新检查失败，请稍后重试。")
            : Pick($"Update failed: {detail}", $"更新失败：{detail}");
        public static string AboutUpdateSignatureFailed => Pick(
            "Update signature check failed — aborted to protect against tampering.",
            "更新清单签名校验失败，已中止更新以防篡改。");
        public static string AboutUpdatePreviewNote => Pick(
            "Preview mode — replays the update animation without replacing files.",
            "预览模式 — 仅用于体验更新动画，不会覆盖程序文件。");
        public static string AboutReleaseNotesFallback => Pick(
            "Improvements and bug fixes in this release.",
            "本次版本包含体验优化与问题修复。");
        public static string AboutUpdateIdleHint => Pick(
            "Click Check for Updates to check for a newer release.",
            "点击「检查更新」查询最新版本。");

        // 本地数据隐私管理与 JSON 配置导入导出
        public static string SectionDataPrivacy => Pick("Local Data & Config", "本地数据与配置");
        public static string DataPrivacyHint => Pick(
            "Clearing both clipboard and file history removes their shared damaged backups. Clearing recent media also removes its damaged backups.",
            "剪贴板和文件板都清空后，会删除两者共用的损坏备份。清空最近播放也会删除其损坏备份。");
        public static string LocalDataLoading => Pick("Calculating…", "正在统计…");
        public static string LocalDataUnavailable => Pick("Could not calculate local storage. Reopen this page to retry.", "暂时无法统计占用，请重新打开此页重试。");
        public static string LocalDataSizeLabel => Pick("Local data footprint", "本地数据占用");
        public static string LocalDataSizeSummary(string totalSize, int clipCount, int fileCount, int recentCount) => Pick(
            $"{totalSize} · {clipCount} clips · {fileCount} files · {recentCount} recent",
            $"{totalSize} · {clipCount} 条剪贴板 · {fileCount} 个暂存文件 · {recentCount} 首最近播放");
        public static string ClearClipboardButton => Pick("Clear clipboard", "清空剪贴板");
        public static string ClearClipboardDone => Pick("Clipboard history cleared", "已清空剪贴板历史");
        public static string ClearFilesButton => Pick("Clear file shelf", "清空文件板");
        public static string ClearFilesDone => Pick("File shelf cleared", "已清空文件中转站");
        public static string ClearRecentMediaButton => Pick("Clear recent media", "清空最近播放");
        public static string ClearRecentMediaDone => Pick("Recent media history cleared", "已清空最近播放记录");
        public static string ClearDataFailed => Pick("Some files could not be cleared. Close apps using them and try again.", "清理未完成，请关闭占用文件的程序后重试。");
        public static string ConfigReadOnlySaveFailed => Pick(
            "Configuration is in read-only mode and cannot be written to disk.",
            "当前配置处于只读会话，无法写入磁盘。");
        public static string ConfigSaveFailed(string? detail) => string.IsNullOrWhiteSpace(detail)
            ? Pick(
                "Could not save configuration to disk (file may be in use); changes were rolled back.",
                "无法将配置保存到磁盘（文件可能被占用），已回滚改动。")
            : Pick(
                $"Could not save configuration to disk ({detail}); changes were rolled back.",
                $"无法将配置保存到磁盘（{detail}），已回滚改动。");
        public static string ImportConfigEmptyObject => Pick(
            "Configuration JSON contains no settings.",
            "配置 JSON 不包含任何设置项。");
        public static string ImportConfigHotkeyConflictItem(string targetLabel, string requestedCombo, string activeCombo) => Pick(
            $"{targetLabel}: \"{requestedCombo}\" failed (keeping {activeCombo})",
            $"{targetLabel}「{requestedCombo}」注册失败（仍保留 {activeCombo}）");
        public static string ImportConfigWithHotkeyWarnings(string details) => Pick(
            $"Configuration imported, but some hotkeys could not be registered: {details}",
            $"配置已导入，但部分热键未能注册：{details}");
        public static string ClearConfirmButton => Pick("Confirm", "确认清空");
        public static string ConfigTransferLabel => Pick("Configuration backup", "配置备份与恢复");
        public static string ConfigTransferHint => Pick(
            "Full backups may contain coordinates, region, display ID, AGY aliases and hidden accounts. Export a sharing copy to omit these fields.",
            "完整备份可能包含坐标、地区、显示器标识、AGY 账号别名和隐藏项。分享前请导出不含这些信息的分享副本。");
        public static string ExportConfigButton => Pick("Full backup", "导出完整备份");
        public static string ExportShareableButton => Pick("Export for sharing", "导出分享副本");
        public static string ExportShareableDialogTitle => Pick("Save a sharing copy of Shima settings", "保存 Shima 配置分享副本");
        public static string ImportConfigButton => Pick("Import JSON", "导入 JSON");
        public static string ExportConfigDialogTitle => Pick("Save full backup including location and account preferences", "保存完整备份（含位置与账号偏好）");
        public static string ImportConfigDialogTitle => Pick("Import Shima configuration", "导入 Shima 配置");
        public static string ConfigJsonFileFilter => Pick("JSON configuration (*.json)|*.json", "JSON 配置文件 (*.json)|*.json");
        public static string ExportConfigDone(string fileName) => Pick(
            $"Exported to {fileName}",
            $"已导出至 {fileName}");
        public static string ExportConfigFailed(string? detail) => string.IsNullOrWhiteSpace(detail)
            ? Pick("Export failed.", "导出失败。")
            : Pick($"Export failed: {detail}", $"导出失败：{detail}");
        public static string ImportConfigDone => Pick(
            "Configuration imported and applied",
            "配置已导入并立即生效");
        public static string ImportConfigFailed(string? detail) => string.IsNullOrWhiteSpace(detail)
            ? Pick("Invalid configuration JSON.", "配置文件无效或格式错误。")
            : Pick($"Import failed: {detail}", $"导入失败：{detail}");
        public static string FormatByteSize(long bytes)
        {
            if (bytes <= 0) return "0 B";
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes / (1024.0 * 1024.0):F2} MB";
        }
    }

    /// <summary>系统托盘与自定义托盘菜单文案。</summary>
    public static class Tray
    {
        public static string MenuWindowTitle => Pick("Shima Menu", "Shima 菜单");
        public static string NotifyIconText => Pick("Shima", "Shima");
        public static string AppearanceLabel => Pick("Appearance", "外观");
        public static string LanguageLabel => Pick("Language", "语言");
        public static string StatePillMode => Pick("Pill", "胶囊态");
        public static string StateDotMode => Pick("Dot", "灵动点");
        public static string StateHidden => Pick("Hidden", "已隐藏");
        public static string ToggleExpand => Pick("Toggle Island", "展开 / 收起");
        public static string DotMode => Pick("Dot Mode", "灵动点模式");
        public static string HideIsland => Pick("Hide Island", "隐藏灵动岛");
        public static string ResetPosition => Pick("Re-center Island", "居中召回岛体");
        public static string SectionQuickToggles => Pick("Quick Toggles", "快捷开关");
        public static string MediaModule => Pick("Music & Media", "音乐与媒体");
        public static string LiveLyrics => Pick("Live Lyrics", "逐句歌词");
        public static string WeatherAlerts => Pick("Rain & Warnings", "降水与预警");
        public static string AgyQuotaMonitor => Pick("AGY Quota Monitor", "AGY 额度监控");
        public static string ShelfClipboard => Pick("Clipboard", "剪贴板");
        public static string ShelfFiles => Pick("File Shelf", "文件中转");
        public static string Pulse => Pick("Audio Spectrum Pulse", "频谱随音乐律动");
        public static string AirPodsEarDetection => Pick("AirPods Auto-Pause", "AirPods 摘耳自动暂停");
        public static string Lyrics => Pick("Show Lyrics (Network)", "显示歌词（需联网获取）");
        public static string LyricTranslation => Pick("Lyric Translation", "歌词翻译");
        public static string Weather => Pick("Rain Alerts (Location + Network)", "降水提醒（需定位 + 联网）");
        public static string EventsGroup => Pick("Live Events", "显示哪些事件");
        public static string AutoStart => Pick("Launch at Startup", "开机自动启动");
        public static string StartMenu => Pick("Add to Start Menu", "加进开始菜单");
        public static string UpdateAvailableItem(string versionTag) => Pick(
            $"Update {versionTag} available…",
            $"发现新版本 {versionTag}…");
        public static string SettingsItem => Pick("Settings…", "设置…");
        public static string PreferencesItem => Pick("Preferences…", "偏好设置…");
        public static string Exit => Pick("Exit", "退出");
        public static string QuitShima => Pick("Quit Shima", "退出 Shima");
        public static string ExitShima => QuitShima;
    }

    /// <summary>主岛工具栏、卡片与全部 Provider 双语词条。</summary>
    public static class Island
    {
        // 右键工具栏视图名与锁定提示
        public static string ViewMusic => Pick("Music", "音乐");
        public static string ViewNowPlaying => Pick("Now playing", "正在播放");
        public static string ViewRecentMusic => Pick("Recently played", "最近播放");
        public static string ViewWeather => Pick("Weather", "天气");
        public static string ViewRain => Pick("Rain", "天气");
        public static string ViewClock => Pick("Clock", "时钟");
        public static string ViewBattery => Pick("Battery", "电池");
        public static string ViewAgyQuota => Pick("AGY Quota", "AGY 额度");
        public static string ViewClipboard => Pick("Clipboard", "剪贴板");
        public static string ViewFiles => Pick("Files", "文件暂存");
        public static string ViewLockedTooltip(string label) => Pick(
            $"{label} · locked, click again to unlock",
            $"{label} · 已锁定，再点一次解锁");

        // 音乐 & 最近播放
        public static string UnknownTrack => Pick("Unknown track", "未知曲目");
        public static string RecentMediaHeader => Pick("Recently Played", "最近播放");
        public static string RecentMediaEmptyTitle => Pick("No recent media", "暂无最近播放");
        public static string RecentMediaEmptySubtitle => Pick("Tracks you play will appear here", "播放过的曲目会显示在这里");
        public static string RecentMediaCountHint(int totalCount) => totalCount == 1
            ? Pick("1 track · click to resume", "1 首 · 点击恢复播放")
            : Pick($"{totalCount} recent · click to play", $"最近 {totalCount} 首 · 点击播放");
        public static string RecentMediaRowTooltip(string title, string? appName) => string.IsNullOrEmpty(appName)
            ? Pick($"Click to resume \"{title}\"", $"点击恢复播放「{title}」")
            : Pick($"Click to resume or open {appName}", $"点击恢复或打开 {appName}");
        public static string RecentMediaOpeningHint(string? appName) => string.IsNullOrEmpty(appName)
            ? Pick("Resuming…", "正在恢复…")
            : Pick($"Opening {appName}…", $"正在打开 {appName}…");
        public static string RecentMediaPlayerUnavailable => Pick("Player unavailable", "无法唤起播放器");
        public static string RecentMediaResumed => Pick("Resumed", "已尝试恢复播放");
        public static string RecentMediaUnableToOpen => Pick("Unable to open player", "未能打开播放器");

        // 通用相对时间
        public static string RelativeJustNow => Pick("Just now", "刚刚");
        public static string RelativeMinutesAgo(long minutes) => Pick($"{minutes}m ago", $"{minutes}分钟前");
        public static string RelativeHoursAgo(long hours) => Pick($"{hours}h ago", $"{hours}小时前");
        public static string RelativeDaysAgo(long days) => Pick($"{days}d ago", $"{days}天前");
        public static string RelativeYesterday => Pick("Yesterday", "昨天");

        // 电池 & 省电模式
        public static string BatteryTitle(int percent) => Pick($"Battery {percent}%", $"电池 {percent}%");
        public static string BatteryCharging => Pick("Charging", "充电中");
        public static string BatteryFullyCharged => Pick("Fully charged", "已充满");
        public static string BatteryPluggedIn => Pick("Plugged in", "已接电源");
        public static string BatteryOnBattery => Pick("On battery", "使用电池");
        public static string BatteryLow => Pick("Battery low", "电量低");
        public static string BatteryCritical => Pick("Battery critical", "电量极低");
        public static string BatteryRemaining(int percent) => Pick($"{percent}% remaining", $"剩余 {percent}%");
        public static string BatteryTimeLeft(TimeSpan span) => IsZh
            ? (span.TotalHours >= 1
                ? $"约剩 {(int)span.TotalHours} 小时 {span.Minutes} 分钟"
                : $"约剩 {span.Minutes} 分钟")
            : $"About {(span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min" : $"{span.Minutes} min")} left";

        public static string EnergySaverShort => Pick("Energy Saver", "节能模式");
        public static string EnergySaverOn => Pick("Energy Saver On", "节能模式已开");
        public static string EnergySaverUnavailable => Pick("Energy Saver unavailable", "节能模式不可用");
        public static string BatterySaverOn => Pick("Battery Saver On", "省电模式已开");
        public static string BatterySaverOff => Pick("Battery Saver", "省电模式");
        public static string BatterySaverTooltip(bool on) => on
            ? Pick("Battery Saver: On (click to turn off)", "省电模式：已开启（点击关闭）")
            : Pick("Battery Saver: Off (click to turn on)", "省电模式：已关闭（点击开启）");
        public static string BatteryDropMilestone(int percent) => Pick($"Battery {percent}%", $"电量 {percent}%");
        public static string BatteryCharged80 => Pick("Charged to 80%", "已充至 80%");
        public static string BatteryCharged100 => Pick("Fully charged · 100%", "已充满 · 100%");
        public static string TapForAirPodsDetails => Pick("Tap for AirPods details", "点击查看 AirPods 详情");

        // 时钟
        public static string ClockOnTheHour => Pick("On the hour", "整点报时");

        // AirPods 卡片与入耳检测
        public static string AirPodsLidOpen => Pick("Lid Open", "已开盖");
        public static string AirPodsConnected => Pick("Connected", "已连接");
        public static string AirPodsBatteryCriticalTitle(string deviceName) => Pick(
            $"{deviceName} battery critical",
            $"{deviceName} 电量极低");
        public static string AirPodsBatteryLowSub(int percent) => Pick(
            $"Low battery ({percent}%)",
            $"低电量 ({percent}%)");
        public static string AirPodsLeftTag(int pct, bool charging) => Pick(
            $"L {pct}%{(charging ? "⚡" : "")}",
            $"左 {pct}%{(charging ? "⚡" : "")}");
        public static string AirPodsRightTag(int pct, bool charging) => Pick(
            $"R {pct}%{(charging ? "⚡" : "")}",
            $"右 {pct}%{(charging ? "⚡" : "")}");
        public static string AirPodsCaseTag(int pct, bool charging) => Pick(
            $"Case {pct}%{(charging ? "⚡" : "")}",
            $"盒 {pct}%{(charging ? "⚡" : "")}");
        public static string AirPodsRemovedTitle => Pick("AirPods removed", "AirPods 已摘下");
        public static string AirPodsPausedSub => Pick("Paused automatically", "已自动暂停");
        public static string AirPodsWornTitle => Pick("AirPods worn", "AirPods 已佩戴");
        public static string AirPodsResumedSub => Pick("Playback resumed", "已恢复播放");

        // 音频输出切换按钮提示
        public static string AudioOutputTooltip(string currentName, string? targetName, bool canSwitch) =>
            canSwitch && !string.IsNullOrWhiteSpace(targetName)
                ? Pick($"Current: {currentName}\nClick to switch to: {targetName}",
                       $"当前: {currentName}\n点击切换至: {targetName}")
                : Pick($"Current: {currentName}", $"当前: {currentName}");

        // 音量
        public static string VolumeMuted => Pick("Muted", "已静音");
        public static string VolumeTitle => Pick("Volume", "音量");

        // U 盘插拔
        public static string UsbArrivedTitle(string drivesText) => Pick($"{drivesText} connected", $"{drivesText} 已接入");
        public static string UsbEjectedTitle(string drivesText) => Pick($"{drivesText} safely ejected", $"{drivesText} 已安全弹出");
        public static string UsbExternalStorage => Pick("External storage", "外接存储");
        public static string UsbSafeToRemove => Pick("Safe to remove", "可放心拔出");
        public static string UsbFreeSpace(string freeText, string totalText) => Pick(
            $"Free {freeText} / {totalText}",
            $"可用 {freeText} / {totalText}");
        public static string UsbPartitions(int count) => Pick($"{count} partitions", $"{count} 个分区");

        // 网络状态
        public static string NetworkOfflineTitle => Pick("Network disconnected", "网络已断开");
        public static string NetworkOfflineSub => Pick("Wi-Fi or network connection lost", "Wi-Fi 或网络连接中断");
        public static string NetworkLimitedTitle => Pick("Limited network", "网络受限");
        public static string NetworkLimitedSub(string? networkName) => networkName is null
            ? Pick("Sign-in required or local only", "需要网页认证或仅局域网")
            : Pick($"{networkName} · sign-in required or limited", $"{networkName} · 需认证或受限");
        public static string NetworkOnlineTitle => Pick("Network reconnected", "网络已重连");
        public static string NetworkOnlineSub(string? networkName) => networkName is null
            ? Pick("Internet restored", "互联网已恢复")
            : Pick($"{networkName} restored", $"{networkName} 已恢复");
        public static string NetworkSwitchedTitle => Pick("Network switched", "网络已切换");
        public static string NetworkSwitchedSub(string networkName) => Pick(
            $"Connected to {networkName}",
            $"已切换至 {networkName}");

        // 天气与降水
        public static string WeatherAlertFallback => Pick("Weather Alert", "气象预警");
        public static string WeatherRainChartCaption(double hours, double slotMinutes) => Pick(
            $"Next {Math.Round(hours)} h · {slotMinutes:F0} min per bar",
            $"未来 {Math.Round(hours)} 小时 · 每格 {slotMinutes:F0} 分钟");
        public static string WeatherTempChartCaption(int hours) => Pick(
            $"Next {hours} h · 1 h per bar",
            $"未来 {hours} 小时 · 每格 1 小时");
        public static string WeatherFeelsNoRain(double feelsC) => Pick(
            $"Feels {feelsC}° · no rain",
            $"体感 {feelsC}° · 无降水");
        public static string WeatherRainAndFeels(string rainTitle, double feelsC) => Pick(
            $"{rainTitle} · feels {feelsC}°",
            $"{rainTitle} · 体感 {feelsC}°");
        public static string WeatherDisabledTitle => Pick("Weather is off", "天气尚未开启");
        public static string WeatherDisabledSubtitle => Pick(
            "Enable Weather or set a city in Settings",
            "在设置中开启天气或手动填写城市坐标");
        public static string WeatherOpenSettingsButton => Pick("Open Weather Settings", "打开天气设置");
        public static string WeatherUpdating => Pick("Updating weather...", "正在获取天气…");
        public static string WeatherLocationUnavailableTitle => Pick("Location unavailable", "未获取到定位");
        public static string WeatherLocationUnavailableSubtitle => Pick(
            "Enable location or enter coordinates in Settings",
            "请开启系统定位或在设置中手填坐标");

        // AGY 额度卡片与通知
        public static string AgyTitle => Pick("AGY Quota", "AGY 额度");
        public static string AgyNativeTitle => Pick("AGY Activity", "AGY 活动");
        public static string AgyLocalLive => Pick("Live · Local", "实时 · 本地");
        public static string AgyLocal7d => Pick("Local · 7d", "本地 · 7天");
        public static string AgyLocalMode => Pick("Local", "本地");
        public static string AgyMetricStatus => Pick("Status", "状态");
        public static string AgyMetricTokens7d => Pick("Tokens (7d)", "7 天用量");
        public static string AgyMetricRequests7d => Pick("Requests (7d)", "7 天请求");
        public static string AgyRunningCount(int count) => Pick($"{count} running", $"{count} 个运行中");
        public static string AgyPillLocalUsage(string tokens) => Pick($"{tokens} · 7d", $"{tokens} · 7天");
        public static string AgyNoActivityYet => Pick(
            "No Antigravity activity yet.\nStart a conversation to see live models & 7d usage.",
            "暂无 Antigravity 活动记录。\n开始一次对话即可查看实时模型与 7 天用量。");
        public static string AgyWaitingProvider => Pick("Waiting for quota sync", "等待额度同步组件");
        public static string AgyWaitingCache => Pick(
            "Waiting for quota sync cache...",
            "等待额度同步缓存...");
        public static string AgyWaitingSnapshot => Pick(
            "Waiting for quota sync snapshot...",
            "等待额度同步快照...");
        public static string AgyStandbyNoCache => Pick(
            "No cached quota for standby account.",
            "备用号暂无缓存额度。");
        public static string AgyModelUsage7d => Pick("Model Usage (7d)", "模型消耗 (7天)");
        public static string AgyResetLabel => Pick("Reset", "重置");
        public static string AgyReady => Pick("Ready", "就绪");
        public static string AgyIdle => Pick("Idle", "空闲");
        public static string AgyActive => Pick("Active", "运行中");
        public static string AgyStandby => Pick("Standby", "备用号");
        public static string AgyCurrent => Pick("Current", "当前号");
        public static string AgyNotSynced => Pick("Not synced", "未同步");
        public static string AgyCached => Pick("Cached", "已缓存");
        public static string AgyCachedAgo(string relSync) => Pick($"Cached · {relSync}", $"已缓存 · {relSync}");
        public static string AgyStandbyFooterNotice => Pick(
            "Standby view · Pill tracks Active",
            "备用视图 · 胶囊跟踪当前号");
        public static string AgyAccountShort(int index) => Pick($"Acct {index}", $"账号 {index}");
        public static string AgyAltNoCache => Pick("Alt: No cached quota", "备号: 暂无缓存");
        public static string AgyAltSummary5h7d(string status5h, string status7d) => Pick(
            $"Alt: 5h {status5h} · 7d {status7d}",
            $"备号: 5h {status5h} · 7d {status7d}");
        public static string AgyAltSummary5h(string status5h) => Pick($"Alt: 5h {status5h}", $"备号: 5h {status5h}");
        public static string AgyAltSummary7d(string status7d) => Pick($"Alt: 7d {status7d}", $"备号: 7d {status7d}");
        public static string AgyRequestsText(int requests) => requests == 1
            ? Pick("1 req", "1 次")
            : Pick($"{requests} reqs", $"{requests} 次");
        public static string AgyRefilledTitle(string poolShort) => Pick(
            $"{poolShort} 5h quota refilled",
            $"{poolShort} 5h 额度已恢复");
        public static string AgyRefilledSub => Pick("100% · Ready to use", "100% · 已就绪");
        public static string AgyExhaustedTitle(string poolShort, string windowKind) => Pick(
            $"{poolShort} {windowKind} quota exhausted",
            $"{poolShort} {windowKind} 额度已耗尽");
        public static string AgyLowTitle(string poolShort, string windowKind) => Pick(
            $"{poolShort} {windowKind} quota low",
            $"{poolShort} {windowKind} 额度偏低");
        public static string AgyLowSub(string poolShort, string windowKind, string pctText, string cdText) =>
            string.IsNullOrEmpty(cdText)
                ? Pick($"{poolShort} {windowKind} {pctText} left", $"{poolShort} {windowKind} 剩余 {pctText}")
                : Pick($"{poolShort} {windowKind} {pctText} left · {cdText}", $"{poolShort} {windowKind} 剩余 {pctText} · {cdText}");
        public static string AgyRunningTasksHeader => Pick("Running tasks", "进行中任务");
        public static string AgyPhaseThinking => Pick("Thinking", "思考中");
        public static string AgyPhaseTool => Pick("Tool", "调用工具");
        public static string AgyPhaseGenerating => Pick("Generating", "生成中");
        public static string AgyPhaseRunning => Pick("Running", "运行中");
        public static string AgyPhaseLabel(string? phase) => (phase ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "thinking" => AgyPhaseThinking,
            "tool" => AgyPhaseTool,
            "generating" => AgyPhaseGenerating,
            _ => AgyPhaseRunning,
        };
        public static string AgyDrainEta(string duration) => Pick($"~{duration} left", $"约 {duration} 见底");
        public static string AgyAltFiveHourReady(string accountLabel) => Pick(
            $"{accountLabel} · 5h Ready",
            $"{accountLabel} · 5h 已回满");
        public static string AgyQuotaDropMilestone(string label, int percent) => Pick(
            $"AGY {label} · {percent}%",
            $"AGY {label} · {percent}%");
        public static string AgyTasksPinned => Pick("Pinned", "已固定");
        public static string AgyTasksHoverPreview => Pick("Hover", "悬停预览");
        public static string AgyTasksMore(int max) => Pick($"Top {max} shown", $"仅列出前 {max} 项");
        public static string AgyContextTitle => Pick("Context", "上下文");
        public static string AgyContextUsedSuffix => Pick("used", "已用");
        public static string AgyContextUsedRow => Pick("Used", "已用");
        public static string AgyContextFree => Pick("Free", "剩余");
        public static string AgyContextEmpty => Pick(
            "No context usage recorded yet. Stats appear after the first generation.",
            "这个会话还没有产生上下文占用，首次生成后开始统计。");
        public static string AgyContextCategoryLabel(AgyContextCategoryKind kind) => kind switch
        {
            AgyContextCategoryKind.ChatMessages => Pick("Chat Messages", "对话消息"),
            AgyContextCategoryKind.SystemPrompt => Pick("System Prompt", "系统提示"),
            AgyContextCategoryKind.Tools => Pick("Tools", "系统工具"),
            AgyContextCategoryKind.McpTools => Pick("MCP Tools", "MCP 工具"),
            AgyContextCategoryKind.Skills => Pick("Skills", "技能"),
            AgyContextCategoryKind.Rules => Pick("Rules", "规则"),
            AgyContextCategoryKind.Subagents => Pick("Subagents", "子代理"),
            AgyContextCategoryKind.Plugins => Pick("Plugins", "插件"),
            AgyContextCategoryKind.OtherInstructions => Pick("Other Instructions", "其他指令"),
            _ => Pick("Other", "其他"),
        };
        public static string AgyContextCompactedAlert(string saved) => Pick(
            $"Context compacted · Freed {saved}",
            $"已压缩上下文 · 释放 {saved}");
        public static string AgyContextOverflowAlert(string over) => Pick(
            $"Over context limit by {over}; output may truncate.",
            $"已超出窗口上限 {over}，继续生成会被截断。");
        public static string AgyContextCriticalAlert(string? eta) => string.IsNullOrEmpty(eta)
            ? Pick("Nearly full.", "即将写满。")
            : Pick($"Nearly full, ~{eta} to limit.", $"即将写满，约 {eta} 后触顶。");
        public static string AgyContextWarningAlert(string pct, string? eta) => string.IsNullOrEmpty(eta)
            ? Pick($"{pct} used.", $"已用 {pct}。")
            : Pick($"{pct} used, ~{eta} to limit.", $"已用 {pct}，约 {eta} 后触顶。");
        public static string AgyContextMilestoneWarning(int pct) => Pick(
            $"Context {pct}%",
            $"上下文 {pct}%");
        public static string AgyContextMilestoneCritical(int pct) => Pick(
            $"Context {pct}% · Compact soon",
            $"上下文 {pct}% · 建议压缩");
        public static string AgyContextMilestoneOverflow => Pick(
            "Context overflow",
            "上下文已溢出");
        public static string AgyContextMilestoneCompacted(string saved) => Pick(
            $"Compacted · Freed {saved}",
            $"已压缩 · 释放 {saved}");

        // 中转站（剪贴板 / 文件）与剪贴板通知
        public static string ShelfClipboardTitle => Pick("Clipboard", "剪贴板");
        public static string ShelfFilesTitle => Pick("Files", "文件暂存");
        public static string ShelfEmptyClipboard => Pick("Clipboard history is empty", "剪贴板历史为空");
        public static string ShelfEmptyFiles => Pick("Drop files here to stash", "拖入文件暂存");
        public static string ShelfEmptyClipboardHint => Pick("Nothing yet. Copy some text.", "暂无记录，复制任意内容即可显示。");
        public static string ShelfEmptyFilesHint => Pick("Drop files here.", "将文件拖放到此处暂存。");
        public static string ShelfFilesCountHint(int count) => Pick(
            $"{count} {(count == 1 ? "file" : "files")} · drop to add, drag out",
            $"{count} 个文件 · 拖入暂存，拖出使用");
        public static string ShelfClipboardCountHint(int count) => Pick(
            $"{count} {(count == 1 ? "item" : "items")} · click to input",
            $"{count} 条 · 左键输入，右键复制");
        public static string ShelfClipboardDragHint => Pick(
            "Left-click paste · Right-click copy · Drag",
            "左键填充 · 右键复制 · 拖拽拖出");
        public static string ShelfCopiedToClipboard => Pick("Copied to clipboard", "已复制到剪贴板");
        public static string ShelfCopyFailed => Pick("Copy failed. The clipboard is busy.", "复制失败，剪贴板正被占用。");
        public static string ShelfTypedAtCursor => Pick("Typed at cursor", "已输入到光标处");
        public static string ShelfPathTypedAtCursor => Pick("Path typed at cursor", "已输入文件路径");
        public static string ShelfInputFailed => Pick("Input failed. The target may not accept input.", "输入失败，目标窗口可能不支持输入。");
        public static string ShelfPasting => Pick("Pasting…", "正在粘贴…");
        public static string ShelfImageTitleFallback => Pick("Image", "图片");
        public static string ShelfImageDetail => Pick("Image · click to copy", "图片 · 点击复制");
        public static string ShelfTextDetail(int length, DateTime at) => Pick(
            $"{length} chars · {at:HH:mm}",
            $"{length} 字 · {at:HH:mm}");
        public static string ShelfFileMissing => Pick("missing", "文件不存在");
        public static string ClipboardFilesCopied(int count) => count == 1
            ? Pick("File copied", "已复制文件")
            : Pick($"{count} files copied", $"已复制 {count} 个文件");
        public static string ClipboardScreenshotTaken => Pick("Screenshot taken", "已截取屏幕");
        public static string ClipboardCopied => Pick("Copied", "已复制");

        // 启动问候与发现更新动画
        public static string BootGreetingMorning => Pick("Good morning", "早上好");
        public static string BootGreetingAfternoon => Pick("Good afternoon", "下午好");
        public static string BootGreetingEvening => Pick("Good evening", "晚上好");
        public static string BootGreetingNight => Pick("Good night", "夜深了");
        public static string UpdateAvailableTitle => Pick("Update Available", "发现更新");
        public static string UpdateAvailableSubtitle(string versionTag) => Pick(
            $"{versionTag} · Click to update",
            $"{versionTag} · 点击查看更新");

        // 中转站一键清空
        public static string ShelfClearButton => Pick("Clear", "清空");
        public static string ShelfClearConfirm => Pick("Confirm?", "确认清空？");

        // 省电模式纯状态提示（非点击切换）
        public static string PowerSaverTooltipOn => Pick("Battery Saver: On", "省电模式：已开启");
        public static string PowerSaverTooltipOff => Pick("Battery Saver: Off", "省电模式：未开启");

        // 省电模式异常退出对账与一键恢复提示
        public static string PowerSaverManualRestoreTitle => Pick(
            "Battery Saver may still be on",
            "节电模式可能仍未恢复");
        public static string PowerSaverManualRestoreSubtitle(uint threshold) => Pick(
            $"Click Battery Saver button to restore {threshold}%",
            $"点击节电图标一键恢复至 {threshold}%");
        public static string PowerSaverManualRestoreShort(uint threshold) => Pick(
            $"Click icon to restore {threshold}%",
            $"点击图标恢复 {threshold}%");
        public static string PowerSaverManualRestoreHint(uint threshold) => Pick(
            $"Previous session may have left Battery Saver at 100% · Click to restore {threshold}%",
            $"上次异常退出前节电阈值可能仍为 100% · 点击恢复为 {threshold}%");
        public static string PowerSaverManualRestoreTooltip(uint threshold) => Pick(
            $"Previous session may have left Battery Saver at 100% — click to restore to {threshold}%",
            $"上次异常退出前节电阈值可能仍为 100% — 点击一键恢复为 {threshold}%");
        public static string PowerSaverRestoreFailed(uint errorCode) => Pick(
            $"Failed to restore Battery Saver threshold (0x{errorCode:X8}).",
            $"恢复节电阈值失败（错误码 0x{errorCode:X8}）。");

        // 右侧快捷状态轻提示（大写锁定 / 麦克风静音 / 屏幕亮度 / 下载完成 / 省电回执）
        public static string SideCapsLockOn => Pick("Caps Lock On", "大写锁定已开");
        public static string SideCapsLockOff => Pick("Caps Lock Off", "大写锁定已关");
        public static string SideMicMuted => Pick("Mic Muted", "麦克风已静音");
        public static string SideMicUnmuted => Pick("Mic Live", "麦克风已开启");
        public static string SideBrightness(int percent) => Pick($"Brightness {percent}%", $"亮度 {percent}%");
        public static string SideDownloadCompleted(string fileName) => Pick($"Downloaded · {fileName}", $"下载完成 · {fileName}");
        public static string SidePowerSaverOn => Pick("Energy Saver On", "已开启省电模式");
        public static string SidePowerSaverOff => Pick("Energy Saver Off", "已关闭省电模式");
    }
}
