namespace Shima.Core;

/// <summary>一个可开关的 Provider（"显示哪些事件"里的一项）。</summary>
public sealed record ProviderToggle(string Id, string Label, Action<bool> Set);

/// <summary>可供设置页选择的显示器信息快照。</summary>
public sealed record MonitorOption(
    string DeviceName,
    string DisplayName,
    bool IsPrimary,
    int WidthPx,
    int HeightPx);

/// <summary>右键工具栏单条视图的配置快照（供设置页排序与显隐管理）。</summary>
public sealed record ToolbarItemOption(
    string ProviderId,
    string Label,
    string Glyph,
    bool IsModuleEnabled,
    bool IsVisibleInToolbar);

/// <summary>本机隐私与缓存数据占用统计快照（仅本地统计，零联网）。</summary>
public sealed record LocalDataUsageSnapshot(
    long TotalBytes,
    long ConfigBytes,
    long ShelfBytes,
    long RecentMediaBytes,
    int ClipboardCount,
    int FilesCount,
    int RecentMediaCount)
{
    public static LocalDataUsageSnapshot Empty { get; } = new(0, 0, 0, 0, 0, 0, 0);
}

/// <summary>配置导入/导出操作结果。</summary>
public sealed record ConfigTransferResult(bool Success, string? ErrorMessage = null)
{
    public string? WarningMessage { get; init; }
    public static ConfigTransferResult Ok { get; } = new(true, null);
    public static ConfigTransferResult OkWithWarning(string warning) =>
        new(true, null) { WarningMessage = string.IsNullOrWhiteSpace(warning) ? null : warning };
    public static ConfigTransferResult Fail(string? error) => new(false, error);
}

/// <summary>
/// 设置的统一接线面：**托盘菜单与设置窗口共用同一个对象**。
///
/// 这一点是刻意的。两处各自接一遍的话，加一个开关就得改两处，
/// 而漏改的那一处不会有编译错误 —— 只会表现为"从设置页改了，托盘里没跟着变"。
///
/// 当前值不存快照，一律**实时从 <see cref="Config"/> 读**。
/// 原来托盘是在构造时抓一次快照的，那在只有托盘一个入口时看不出问题；
/// 有了设置页之后，从一处改完另一处的勾就会停在旧值上。
/// 所以托盘的勾选状态改成在菜单弹出时重读（见 TrayIconHost 的 Opening）。
/// </summary>
public sealed class SettingsBridge
{
    /// <summary>唯一的真值来源。所有 setter 都写它，所有读都从它来。</summary>
    public required AppConfig Config { get; init; }

    /// <summary>最近一次配置落盘失败时的错误信息（写盘成功后清空）。</summary>
    public string? LastSaveError => Config.LastSaveError;

    private bool TrySaveConfig(string operationName)
    {
        if (Config.TrySave(out var error)) return true;

        Diag.Log($"[settings-bridge] {operationName} 保存配置失败: {error}");
        return false;
    }

    // ===== 岛体动作 =====

    public required Action ToggleExpanded { get; init; }
    public required Action Exit { get; init; }
    public required Action<bool> SetDotMode { get; init; }
    private bool _islandHiddenFallback;
    public Func<bool>? GetIslandHidden { get; set; }
    public Action<bool>? SetIslandHidden { get; set; }
    public bool IsIslandHidden => GetIslandHidden?.Invoke() ?? _islandHiddenFallback;
    public void ApplyIslandHidden(bool hidden)
    {
        if (SetIslandHidden is { } custom)
        {
            custom(hidden);
            return;
        }
        _islandHiddenFallback = hidden;
        NotifyChanged();
    }
    public Action<bool>? SetHoverAutoExpand { get; set; }
    public bool HoverAutoExpand => Config.HoverAutoExpand;
    public void ApplyHoverAutoExpand(bool enabled)
    {
        if (SetHoverAutoExpand is { } custom) { custom(enabled); return; }
        Config.HoverAutoExpand = enabled;
        _ = TrySaveConfig(nameof(ApplyHoverAutoExpand));
        NotifyChanged();
    }
    public Action ResetPosition { get; init; } = () => { };
    public Action OpenClipboardShelf { get; init; } = () => { };
    public Action OpenFilesShelf { get; init; } = () => { };

    // ===== 开关。每个 setter 负责"让它立刻生效 + 写回配置" =====

    public Action<bool> SetMedia { get; init; } = _ => { };
    public Action<bool> SetAirPodsEnabled { get; init; } = _ => { };
    public Action<bool> SetShelfEnabled { get; init; } = _ => { };
    public Action<ClipboardRetentionMode>? SetClipboardRetention { get; set; }
    public Action<FilesRetentionMode>? SetFilesRetention { get; set; }
    public Action<int>? SetClipboardCustomRetentionMinutes { get; set; }
    public Action<int>? SetFilesCustomRetentionMinutes { get; set; }
    public void ApplyClipboardRetention(ClipboardRetentionMode mode)
    {
        if (SetClipboardRetention is { } custom) { custom(mode); return; }
        Config.ClipboardRetention = mode;
        _ = TrySaveConfig(nameof(ApplyClipboardRetention));
        NotifyChanged();
    }
    public void ApplyFilesRetention(FilesRetentionMode mode)
    {
        if (SetFilesRetention is { } custom) { custom(mode); return; }
        Config.FilesRetention = mode;
        _ = TrySaveConfig(nameof(ApplyFilesRetention));
        NotifyChanged();
    }
    public void ApplyClipboardCustomRetentionMinutes(int minutes)
    {
        var clamped = AppConfig.ClampCustomRetentionMinutes(minutes);
        if (SetClipboardCustomRetentionMinutes is { } custom) { custom(clamped); return; }
        Config.ClipboardCustomRetentionMinutes = clamped;
        Config.ClipboardRetention = ClipboardRetentionMode.Custom;
        _ = TrySaveConfig(nameof(ApplyClipboardCustomRetentionMinutes));
        NotifyChanged();
    }
    public void ApplyFilesCustomRetentionMinutes(int minutes)
    {
        var clamped = AppConfig.ClampCustomRetentionMinutes(minutes);
        if (SetFilesCustomRetentionMinutes is { } custom) { custom(clamped); return; }
        Config.FilesCustomRetentionMinutes = clamped;
        Config.FilesRetention = FilesRetentionMode.Custom;
        _ = TrySaveConfig(nameof(ApplyFilesCustomRetentionMinutes));
        NotifyChanged();
    }
    public Func<string, bool> IsProviderEnabled { get; init; } = _ => true;
    public Action<string, bool> SetProviderEnabled { get; init; } = (_, _) => { };

    public required Action<bool> SetPulse { get; init; }
    public required Action<bool> SetAirPodsEarDetection { get; init; }
    public required Action<bool> SetLyrics { get; init; }
    public required Action<LyricTranslationMode> SetLyricTranslation { get; init; }

    /// <summary>是否优先匹配社区 CC0 AMLL TTML 精校词库。</summary>
    public Action<bool>? SetLyricsUseAmllTtml { get; set; }

    /// <summary>是否启用 LRCLIB 开源词库。</summary>
    public Action<bool>? SetLyricsUseLrclib { get; set; }

    /// <summary>读取当前活跃歌词源（供设置页实时展示）。</summary>
    public Func<LyricSourceKind>? GetCurrentLyricSource { get; set; }

    public bool LyricsUseAmllTtml => Config.LyricsUseAmllTtml;
    public bool LyricsUseLrclib => Config.LyricsUseLrclib;
    public LyricSourceKind CurrentLyricSource => GetCurrentLyricSource?.Invoke() ?? LyricSourceKind.None;

    public void ApplyLyricsUseAmllTtml(bool enabled)
    {
        if (SetLyricsUseAmllTtml is { } custom) { custom(enabled); return; }
        Config.LyricsUseAmllTtml = enabled;
        _ = TrySaveConfig(nameof(ApplyLyricsUseAmllTtml));
        NotifyChanged();
    }

    public void ApplyLyricsUseLrclib(bool enabled)
    {
        if (SetLyricsUseLrclib is { } custom) { custom(enabled); return; }
        Config.LyricsUseLrclib = enabled;
        _ = TrySaveConfig(nameof(ApplyLyricsUseLrclib));
        NotifyChanged();
    }

    /// <summary>扬声器下的歌词偏移（毫秒）。正数延后、负数提前。</summary>
    public required Action<int> SetLyricOffset { get; init; }

    /// <summary>耳机 / AirPods 下的歌词偏移（毫秒）。正数延后、负数提前。</summary>
    public Action<int> SetLyricOffsetHeadphone { get; init; } = _ => { };

    /// <summary>同步提交尚在防抖计时器中的歌词偏移改动（供设置窗口关闭前收口落盘）。</summary>
    public Action? FlushLyricOffset { get; set; }

    public void ApplyFlushLyricOffset() => FlushLyricOffset?.Invoke();

    /// <summary>是否启用蓝牙 / 无线耳机延迟自动适配。</summary>
    public Action<bool>? SetLyricAutoLatencyEnabled { get; set; }

    public bool LyricAutoLatencyEnabled => Config.LyricAutoLatencyEnabled;

    public void ApplyLyricAutoLatencyEnabled(bool enabled)
    {
        if (SetLyricAutoLatencyEnabled is { } custom) { custom(enabled); return; }
        Config.LyricAutoLatencyEnabled = enabled;
        _ = TrySaveConfig(nameof(ApplyLyricAutoLatencyEnabled));
        NotifyChanged();
    }

    /// <summary>读取当前活跃音频输出端点与自动延迟校准状态快照（供设置页实时展示）。</summary>
    public Func<AudioOutputState?>? GetCurrentAudioOutput { get; init; }

    /// <summary>读取当前活跃播放器经 WASAPI 首帧出声实测自校准的管道延迟修正量（毫秒）。</summary>
    public Func<int>? GetPipelineCalibrationDeltaMs { get; init; }

    /// <summary>读取当前正在播放曲目的单曲歌词偏移目标标识（无播放或无歌名时返回 null）。</summary>
    public Func<TrackLyricOffsetTarget?>? GetCurrentTrackOffsetTarget { get; init; }

    /// <summary>设置或清除（0 ms）指定曲目键的单曲歌词附加偏移（毫秒）。</summary>
    public Action<string, int>? SetTrackLyricOffset { get; init; }

    /// <summary>清空全部已保存的单曲歌词偏移记忆。</summary>
    public Action? ClearTrackLyricOffsets { get; init; }

    public TrackLyricOffsetTarget? CurrentTrackOffsetTarget => GetCurrentTrackOffsetTarget?.Invoke();

    public void ApplyTrackLyricOffset(string trackKey, int offsetMs)
    {
        if (string.IsNullOrWhiteSpace(trackKey)) return;
        if (SetTrackLyricOffset is { } custom) { custom(trackKey, offsetMs); return; }
        if (Config.SetTrackLyricOffsetMs(trackKey, offsetMs))
        {
            _ = TrySaveConfig(nameof(ApplyTrackLyricOffset));
            NotifyChanged();
        }
    }

    public void ApplyClearTrackLyricOffsets()
    {
        if (ClearTrackLyricOffsets is { } custom) { custom(); return; }
        if (Config.ClearTrackLyricOffsets() > 0)
        {
            _ = TrySaveConfig(nameof(ApplyClearTrackLyricOffsets));
            NotifyChanged();
        }
    }

    public required Action<bool> SetWeather { get; init; }

    /// <summary>手填坐标与行政区。传 null 表示"清空，回到自动定位"。</summary>
    public required Action<double?, double?, string?> SetLocation { get; init; }

    // ===== 自适应亮面与 AGY 账号短别名 =====

    public Func<bool>? GetAdaptiveLightSurface { get; set; }
    public Action<bool>? SetAdaptiveLightSurface { get; set; }
    public bool AdaptiveLightSurface => GetAdaptiveLightSurface?.Invoke() ?? true;
    public void ApplyAdaptiveLightSurface(bool enabled) => SetAdaptiveLightSurface?.Invoke(enabled);

    public Func<SurfaceThemeMode>? GetSurfaceTheme { get; set; }
    public Action<SurfaceThemeMode>? SetSurfaceTheme { get; set; }
    public SurfaceThemeMode SurfaceTheme => GetSurfaceTheme?.Invoke() ?? Config.SurfaceTheme;
    public void ApplySurfaceTheme(SurfaceThemeMode mode)
    {
        if (SetSurfaceTheme is { } custom) { custom(mode); return; }
        Config.SurfaceTheme = mode;
        _ = TrySaveConfig(nameof(ApplySurfaceTheme));
        NotifyChanged();
    }

    public Action<SettingsSection>? ResetSection { get; set; }
    public Action? ResetAll { get; set; }
    public Func<SettingsSection, bool>? TryResetSection { get; set; }
    public Func<bool>? TryResetAll { get; set; }

    public bool ApplyResetSection(SettingsSection section)
    {
        if (TryResetSection is { } reset) return reset(section);
        if (ResetSection is not { } legacy) return false;
        legacy(section);
        return LastSaveError is null;
    }

    public bool ApplyResetAll()
    {
        if (TryResetAll is { } reset) return reset();
        if (ResetAll is not { } legacy) return false;
        legacy();
        return LastSaveError is null;
    }

    // ===== 多显示器、岛体缩放与全屏避让 =====

    public Func<MonitorTargetMode>? GetMonitorTarget { get; set; }
    public Action<MonitorTargetMode>? SetMonitorTarget { get; set; }
    public MonitorTargetMode MonitorTarget => GetMonitorTarget?.Invoke() ?? Config.MonitorTarget;
    public void ApplyMonitorTarget(MonitorTargetMode mode)
    {
        if (SetMonitorTarget is { } custom) { custom(mode); return; }
        Config.MonitorTarget = mode;
        _ = TrySaveConfig(nameof(ApplyMonitorTarget));
        NotifyChanged();
    }

    public Func<string?>? GetTargetMonitorDeviceName { get; set; }
    public Action<string?>? SetTargetMonitorDeviceName { get; set; }
    public string? TargetMonitorDeviceName => GetTargetMonitorDeviceName?.Invoke() ?? Config.TargetMonitorDeviceName;
    public void ApplyTargetMonitorDeviceName(string? deviceName)
    {
        var normalized = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName.Trim();
        if (SetTargetMonitorDeviceName is { } custom) { custom(normalized); return; }
        Config.TargetMonitorDeviceName = normalized;
        _ = TrySaveConfig(nameof(ApplyTargetMonitorDeviceName));
        NotifyChanged();
    }

    public Func<IReadOnlyList<MonitorOption>>? GetAvailableMonitors { get; set; }
    public IReadOnlyList<MonitorOption> AvailableMonitors => GetAvailableMonitors?.Invoke() ?? [];

    public Func<IslandScalePreset>? GetIslandScale { get; set; }
    public Action<IslandScalePreset>? SetIslandScale { get; set; }
    public IslandScalePreset IslandScale => GetIslandScale?.Invoke() ?? Config.IslandScale;
    public void ApplyIslandScale(IslandScalePreset preset)
    {
        if (SetIslandScale is { } custom) { custom(preset); return; }
        Config.IslandScale = preset;
        _ = TrySaveConfig(nameof(ApplyIslandScale));
        NotifyChanged();
    }

    public Func<FullscreenBehavior>? GetFullscreenBehavior { get; set; }
    public Action<FullscreenBehavior>? SetFullscreenBehavior { get; set; }
    public FullscreenBehavior FullscreenBehavior => GetFullscreenBehavior?.Invoke() ?? Config.FullscreenBehavior;
    public void ApplyFullscreenBehavior(FullscreenBehavior behavior)
    {
        if (SetFullscreenBehavior is { } custom) { custom(behavior); return; }
        Config.FullscreenBehavior = behavior;
        _ = TrySaveConfig(nameof(ApplyFullscreenBehavior));
        NotifyChanged();
    }

    // ===== 音乐来源过滤与后台音乐频谱圆球 =====

    public Func<bool>? GetIgnoreBrowserMedia { get; set; }
    public Action<bool>? SetIgnoreBrowserMedia { get; set; }
    public bool IgnoreBrowserMedia => GetIgnoreBrowserMedia?.Invoke() ?? Config.IgnoreBrowserMedia;
    public void ApplyIgnoreBrowserMedia(bool ignore)
    {
        if (SetIgnoreBrowserMedia is { } custom) { custom(ignore); return; }
        Config.IgnoreBrowserMedia = ignore;
        _ = TrySaveConfig(nameof(ApplyIgnoreBrowserMedia));
        NotifyChanged();
    }

    public Func<bool>? GetBackgroundMusicOrbEnabled { get; set; }
    public Action<bool>? SetBackgroundMusicOrbEnabled { get; set; }
    public bool BackgroundMusicOrbEnabled => GetBackgroundMusicOrbEnabled?.Invoke() ?? Config.BackgroundMusicOrbEnabled;
    public void ApplyBackgroundMusicOrbEnabled(bool enabled)
    {
        if (SetBackgroundMusicOrbEnabled is { } custom) { custom(enabled); return; }
        Config.BackgroundMusicOrbEnabled = enabled;
        _ = TrySaveConfig(nameof(ApplyBackgroundMusicOrbEnabled));
        NotifyChanged();
    }

    // ===== 右键工具栏排序与显隐 =====

    public Func<IReadOnlyList<ToolbarItemOption>>? GetToolbarItems { get; set; }
    public IReadOnlyList<ToolbarItemOption> ToolbarItems => GetToolbarItems?.Invoke() ?? BuildDefaultToolbarItems();

    public Action<IReadOnlyList<string>>? SetToolbarOrder { get; set; }
    public void ApplyToolbarOrder(IReadOnlyList<string> orderedIds)
    {
        if (SetToolbarOrder is { } custom) { custom(orderedIds); return; }
        Config.SetToolbarOrder(orderedIds);
        _ = TrySaveConfig(nameof(ApplyToolbarOrder));
        NotifyChanged();
    }

    public Action<string, bool>? SetToolbarItemVisible { get; set; }
    public void ApplyToolbarItemVisible(string providerId, bool visible)
    {
        if (SetToolbarItemVisible is { } custom) { custom(providerId, visible); return; }
        if (Config.SetToolbarItemVisible(providerId, visible))
        {
            _ = TrySaveConfig(nameof(ApplyToolbarItemVisible));
            NotifyChanged();
        }
    }

    public Action? ResetToolbarLayout { get; set; }
    public void ApplyResetToolbarLayout()
    {
        if (ResetToolbarLayout is { } custom) { custom(); return; }
        Config.ResetToolbarPreferences();
        _ = TrySaveConfig(nameof(ApplyResetToolbarLayout));
        NotifyChanged();
    }

    // ===== 本地数据隐私管理与 JSON 配置导入导出 =====

    /// <summary>由设置窗口在后台线程读取。委托不可访问 Dispatcher 控件。</summary>
    public Func<LocalDataUsageSnapshot>? GetLocalDataUsage { get; set; }
    public LocalDataUsageSnapshot LocalDataUsage => GetLocalDataUsage?.Invoke() ?? LocalDataUsageSnapshot.Empty;

    public Action? ClearClipboardHistory { get; set; }
    public Func<bool>? TryClearClipboardHistory { get; set; }
    public void ApplyClearClipboardHistory()
    {
        if (ClearClipboardHistory is { } clear) clear();
        else _ = TryClearClipboardHistory?.Invoke();
    }
    public bool ApplyTryClearClipboardHistory()
    {
        if (TryClearClipboardHistory is { } tryClear)
            return tryClear();
        if (ClearClipboardHistory is { } legacyClear)
        {
            legacyClear();
            return true;
        }
        return false;
    }

    public Action? ClearFileShelf { get; set; }
    public Func<bool>? TryClearFileShelf { get; set; }
    public void ApplyClearFileShelf()
    {
        if (ClearFileShelf is { } clear) clear();
        else _ = TryClearFileShelf?.Invoke();
    }
    public bool ApplyTryClearFileShelf()
    {
        if (TryClearFileShelf is { } tryClear)
            return tryClear();
        if (ClearFileShelf is { } legacyClear)
        {
            legacyClear();
            return true;
        }
        return false;
    }

    public Action? ClearRecentMediaHistory { get; set; }
    public Func<bool>? TryClearRecentMediaHistory { get; set; }
    public void ApplyClearRecentMediaHistory()
    {
        if (ClearRecentMediaHistory is { } clear) clear();
        else _ = TryClearRecentMediaHistory?.Invoke();
    }
    public bool ApplyTryClearRecentMediaHistory()
    {
        if (TryClearRecentMediaHistory is { } tryClear)
            return tryClear();
        if (ClearRecentMediaHistory is { } legacyClear)
        {
            legacyClear();
            return true;
        }
        return false;
    }

    public Func<string, ConfigTransferResult>? ExportConfig { get; set; }
    public ConfigTransferResult ApplyExportConfig(string destinationPath)
    {
        if (ExportConfig is { } custom) return custom(destinationPath);
        return Config.TryExportToFile(destinationPath, out var error)
            ? ConfigTransferResult.Ok
            : ConfigTransferResult.Fail(error);
    }

    // 分享副本必须走脱敏导出，绝不回退到完整备份委托。
    public ConfigTransferResult ApplyExportShareableConfig(string destinationPath) =>
        Config.TryExportShareableToFile(destinationPath, out var error)
            ? ConfigTransferResult.Ok
            : ConfigTransferResult.Fail(error);

    public Func<string, ConfigTransferResult>? ImportConfig { get; set; }
    public ConfigTransferResult ApplyImportConfig(string sourcePath)
    {
        if (ImportConfig is { } custom) return custom(sourcePath);

        var snapshot = Config.CaptureUserSettingsSnapshot();
        if (!Config.TryImportFromFile(sourcePath, out var error))
            return ConfigTransferResult.Fail(error);

        if (!TrySaveConfig(nameof(ApplyImportConfig)))
        {
            Config.RestoreUserSettingsSnapshot(snapshot);
            return ConfigTransferResult.Fail(Loc.Settings.ConfigSaveFailed(LastSaveError));
        }

        Loc.SetLanguage(Config.Language);
        NotifyChanged();
        return ConfigTransferResult.Ok;
    }

    private IReadOnlyList<ToolbarItemOption> BuildDefaultToolbarItems()
    {
        var orderedIds = Config.ApplyToolbarPreferences(AppConfig.DefaultToolbarOrder, includeHidden: true);
        var items = new List<ToolbarItemOption>(orderedIds.Count);
        foreach (var id in orderedIds)
        {
            var (glyph, moduleEnabled) = id switch
            {
                "media" => ("\uE8D6", Config.MediaEnabled),
                "weather" => ("\uE753", Config.WeatherEnabled),
                "clock" => ("\uE823", true),
                "power" => ("\uE83E", IsProviderEnabled("power")),
                "agy-quota" => ("\uE9D9", IsProviderEnabled("agy-quota")),
                "shelf:clipboard" => ("\uE8C8", Config.ShelfEnabled && IsProviderEnabled("clipboard")),
                "shelf:files" => ("\uE8B7", Config.ShelfEnabled),
                _ => ("\uE71D", IsProviderEnabled(id)),
            };
            items.Add(new ToolbarItemOption(
                id,
                Loc.ToolbarItemLabel(id),
                glyph,
                moduleEnabled,
                !Config.IsToolbarItemHidden(id)));
        }
        return items;
    }

    public Func<bool>? GetAgyQuotaConnected { get; set; }
    public Action? OpenAgySyncToolUrl { get; set; }
    public bool IsAgyQuotaConnected => GetAgyQuotaConnected?.Invoke() ?? false;
    public void ApplyOpenAgySyncToolUrl() => OpenAgySyncToolUrl?.Invoke();

    public Func<IReadOnlyList<(string Key, int Index, string Alias)>>? GetAgyAccountAliases { get; set; }
    public Action<string, string>? SetAgyAccountAlias { get; set; }
    public IReadOnlyList<(string Key, int Index, string Alias)> AgyAccountAliases => GetAgyAccountAliases?.Invoke() ?? Array.Empty<(string, int, string)>();
    public void ApplyAgyAccountAlias(string accountKey, string alias) => SetAgyAccountAlias?.Invoke(accountKey, alias);

    public Func<IReadOnlyList<AgySettingsAccountItem>>? GetAgyAccountItems { get; set; }
    public IReadOnlyList<AgySettingsAccountItem> AgyAccountItems => GetAgyAccountItems?.Invoke() ?? [];

    public Action<string>? HideAgyAccount { get; set; }
    public Action<string>? UnhideAgyAccount { get; set; }
    public Action? RestoreHiddenAgyAccounts { get; set; }
    public Func<int>? GetHiddenAgyAccountCount { get; set; }
    public int HiddenAgyAccountCount => GetHiddenAgyAccountCount?.Invoke() ?? Config.HiddenAgyAccountCount;
    public void ApplyHideAgyAccount(string accountKey)
    {
        if (HideAgyAccount is { } custom) { custom(accountKey); return; }
        if (Config.HideAgyAccount(accountKey))
        {
            _ = TrySaveConfig(nameof(ApplyHideAgyAccount));
            NotifyChanged();
        }
    }
    public void ApplyUnhideAgyAccount(string accountKey)
    {
        if (UnhideAgyAccount is { } custom) { custom(accountKey); return; }
        if (Config.UnhideAgyAccount(accountKey))
        {
            _ = TrySaveConfig(nameof(ApplyUnhideAgyAccount));
            NotifyChanged();
        }
    }
    public void ApplyRestoreHiddenAgyAccounts()
    {
        if (RestoreHiddenAgyAccounts is { } custom) { custom(); return; }
        if (Config.RestoreAllHiddenAgyAccounts() > 0)
        {
            _ = TrySaveConfig(nameof(ApplyRestoreHiddenAgyAccounts));
            NotifyChanged();
        }
    }

    // ===== 自动更新 =====

    public Func<bool>? GetAutoCheckUpdates { get; set; }
    public Action<bool>? SetAutoCheckUpdates { get; set; }
    public bool AutoCheckUpdates => GetAutoCheckUpdates?.Invoke() ?? Config.AutoCheckUpdates;
    public void ApplyAutoCheckUpdates(bool enabled)
    {
        if (SetAutoCheckUpdates is { } custom)
        {
            custom(enabled);
            return;
        }

        Config.AutoCheckUpdates = enabled;
        _ = TrySaveConfig(nameof(ApplyAutoCheckUpdates));
        NotifyChanged();
    }

    public Func<UpdateSnapshot>? GetUpdateSnapshot { get; set; }
    public UpdateSnapshot UpdateSnapshot => GetUpdateSnapshot?.Invoke() ?? UpdateSnapshot.CreateIdle(UpdateService.GetCurrentAppVersion());

    public event Action<UpdateSnapshot>? UpdateSnapshotChanged;
    public void NotifyUpdateSnapshotChanged(UpdateSnapshot snapshot) => UpdateSnapshotChanged?.Invoke(snapshot);

    public Func<CancellationToken, Task<UpdateSnapshot>>? CheckForUpdatesAsync { get; set; }
    public Task<UpdateSnapshot> ApplyCheckForUpdatesAsync(CancellationToken ct = default)
        => CheckForUpdatesAsync?.Invoke(ct) ?? Task.FromResult(UpdateSnapshot);

    public Func<CancellationToken, Task<UpdateSnapshot>>? DownloadAndApplyUpdateAsync { get; set; }
    public Task<UpdateSnapshot> ApplyDownloadAndApplyUpdateAsync(CancellationToken ct = default)
        => DownloadAndApplyUpdateAsync?.Invoke(ct) ?? Task.FromResult(UpdateSnapshot);

    public Action? CancelUpdateDownload { get; set; }
    public void ApplyCancelUpdateDownload() => CancelUpdateDownload?.Invoke();

    public Action? SkipCurrentUpdate { get; set; }
    public void ApplySkipCurrentUpdate() => SkipCurrentUpdate?.Invoke();

    public Action? PreviewUpdateAnimation { get; set; }
    public void ApplyPreviewUpdateAnimation() => PreviewUpdateAnimation?.Invoke();

    public Action? OpenReleasePage { get; set; }
    public void ApplyOpenReleasePage() => OpenReleasePage?.Invoke();

    public Action? OpenAboutSettings { get; set; }
    public void ApplyOpenAboutSettings() => OpenAboutSettings?.Invoke();

    private static readonly Lazy<FeedbackService> SharedFeedbackService = new(() => new FeedbackService());

    /// <summary>提交用户意见反馈（默认走 <see cref="FeedbackService"/> 匿名发往开发者邮箱，测试可注入桩实现）。</summary>
    public Func<FeedbackSubmission, CancellationToken, Task<FeedbackSubmitResult>>? SubmitFeedback { get; set; }

    public Task<FeedbackSubmitResult> ApplySubmitFeedbackAsync(
        FeedbackSubmission submission,
        CancellationToken cancellationToken = default)
    {
        if (SubmitFeedback is { } custom)
            return custom(submission, cancellationToken);
        return SharedFeedbackService.Value.SubmitAsync(submission, cancellationToken);
    }

    /// <summary>
    /// 切换界面语言（可选：不强制 required，避免宿主尚未接线时破坏编译；
    /// 未注入时由 <see cref="ApplyLanguage"/> 直接写回 Config、更新 <see cref="Loc"/> 并通知刷新）。
    /// </summary>
    public Action<UiLanguage>? SetLanguage { get; init; }

    /// <summary>统一语言切换入口：立即生效并持久化。</summary>
    public void ApplyLanguage(UiLanguage language)
    {
        if (SetLanguage is { } custom)
        {
            custom(language);
            return;
        }

        if (Config.Language != language)
        {
            Config.Language = language;
            _ = TrySaveConfig(nameof(ApplyLanguage));
        }
        Loc.SetLanguage(language);
        NotifyChanged();
    }

    // ===== 热键 =====

    /// <summary>实际生效的标签；null 表示注册全失败，此刻没有可用热键。</summary>
    public required Func<HotkeyKind, string?> HotkeyLabel { get; init; }

    /// <summary>换一组热键。返回生效的标签；返回 null 表示没换成，原来那组仍有效。</summary>
    public required Func<HotkeyKind, string, string?> SetHotkey { get; init; }

    /// <summary>
    /// 热键真被按到时触发。设置页用它做"按一下试试"——
    /// <c>RegisterHotKey</c> 报成功不代表按下去有反应（会被低级键盘钩子截走），
    /// 只有当场按一下才算验过。
    /// </summary>
    public required Action<Action<HotkeyKind>> SubscribeHotkeyFired { get; init; }
    public required Action<Action<HotkeyKind>> UnsubscribeHotkeyFired { get; init; }

    // ===== 系统 =====

    /// <summary>返回是否设置成功 —— 写注册表可能被策略挡住，失败要让 UI 回弹。</summary>
    public required Func<bool, bool> SetAutoStart { get; init; }
    public required Func<bool> AutoStartEnabled { get; init; }

    /// <summary>开始菜单注册。和自启一样返回"是否达到了期望状态" —— 可能被策略挡住。</summary>
    public required Func<bool, bool> SetStartMenu { get; init; }
    public required Func<bool> StartMenuRegistered { get; init; }

    public required Action OpenConfigFolder { get; init; }

    /// <summary>可逐项开关的 Provider。</summary>
    public IReadOnlyList<ProviderToggle> Providers { get; init; } = [];

    /// <summary>外部（如托盘菜单、全局热键）改动了配置时触发，供已打开的设置窗口刷新状态。</summary>
    public event Action? Changed;

    public void NotifyChanged() => Changed?.Invoke();
}
