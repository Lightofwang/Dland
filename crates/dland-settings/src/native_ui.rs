//! Cross-platform view model, layout geometry, click state machine, and hotkey
//! recording logic for the standalone Direct2D native Settings UI.
//!
//! This module has zero `windows` crate dependencies so every tab, control,
//! hit-target ordering rule, and parity guarantee against `assets/settings.html`
//! can be unit-tested on both Linux and Windows CI.

use dland_core::config::{
    AppConfig, ClipboardRetentionMode, FilesRetentionMode, FullscreenBehavior,
    IslandHorizontalAnchor, IslandScalePreset, LyricTranslationMode, MAX_ISLAND_OFFSET_X_DIP,
    MAX_ISLAND_OFFSET_Y_DIP, MIN_ISLAND_OFFSET_X_DIP, MIN_ISLAND_OFFSET_Y_DIP, MonitorTargetMode,
    ScreenshotFormat, SurfaceThemeMode, SystemMonitorCapsuleMetric, UiLanguage,
};
use dland_core::hotkey::{HotkeyBinding, HotkeyKind};
use dland_core::i18n::capsule_metric_label;
use dland_core::updater::{GITHUB_RELEASES_PAGE_URL, UpdateSnapshot};

use crate::SettingsRpcRequest;

/// Width of the left navigation sidebar in DIPs.
pub const SIDEBAR_W: f32 = 204.0;

/// Minimum delayed screenshot countdown in seconds (matches `shot_DelayedSeconds` in `settings.html`).
pub const MIN_DELAYED_SECONDS: u8 = 1;
/// Maximum delayed screenshot countdown in seconds (matches `shot_DelayedSeconds` in `settings.html`).
pub const MAX_DELAYED_SECONDS: u8 = 30;

/// Minimum lyric offset in milliseconds (matches `cfg_LyricOffset*` in `settings.html`).
pub const MIN_LYRIC_OFFSET_MS: i32 = -1000;
/// Maximum lyric offset in milliseconds (matches `cfg_LyricOffset*` in `settings.html`).
pub const MAX_LYRIC_OFFSET_MS: i32 = 1000;
/// Step increment for lyric offset adjustments in milliseconds (matches `step="20"` in `settings.html`).
pub const LYRIC_OFFSET_STEP_MS: i32 = 20;

/// Step increment for horizontal island offset in DIPs (matches `step="10"` in `settings.html`).
pub const ISLAND_OFFSET_X_STEP_DIP: i32 = 10;
/// Step increment for top island offset in DIPs (matches `step="4"` in `settings.html`).
pub const ISLAND_OFFSET_Y_STEP_DIP: i32 = 4;

// Platform-neutral Win32 virtual-key constants used for hotkey recording.
pub const VK_BACK: u32 = 0x08;
pub const VK_TAB: u32 = 0x09;
pub const VK_RETURN: u32 = 0x0D;
pub const VK_SHIFT: u32 = 0x10;
pub const VK_CONTROL: u32 = 0x11;
pub const VK_MENU: u32 = 0x12;
pub const VK_ESCAPE: u32 = 0x1B;
pub const VK_SPACE: u32 = 0x20;
pub const VK_PRIOR: u32 = 0x21;
pub const VK_NEXT: u32 = 0x22;
pub const VK_END: u32 = 0x23;
pub const VK_HOME: u32 = 0x24;
pub const VK_LEFT: u32 = 0x25;
pub const VK_UP: u32 = 0x26;
pub const VK_RIGHT: u32 = 0x27;
pub const VK_DOWN: u32 = 0x28;
pub const VK_SNAPSHOT: u32 = 0x2C;
pub const VK_INSERT: u32 = 0x2D;
pub const VK_DELETE: u32 = 0x2E;
pub const VK_LWIN: u32 = 0x5B;
pub const VK_RWIN: u32 = 0x5C;
pub const VK_F10: u32 = 0x79;
pub const VK_LSHIFT: u32 = 0xA0;
pub const VK_RSHIFT: u32 = 0xA1;
pub const VK_LCONTROL: u32 = 0xA2;
pub const VK_RCONTROL: u32 = 0xA3;
pub const VK_LMENU: u32 = 0xA4;
pub const VK_RMENU: u32 = 0xA5;
pub const VK_OEM_1: u32 = 0xBA;
pub const VK_OEM_PLUS: u32 = 0xBB;
pub const VK_OEM_COMMA: u32 = 0xBC;
pub const VK_OEM_MINUS: u32 = 0xBD;
pub const VK_OEM_PERIOD: u32 = 0xBE;
pub const VK_OEM_2: u32 = 0xBF;
pub const VK_OEM_3: u32 = 0xC0;
pub const VK_OEM_4: u32 = 0xDB;
pub const VK_OEM_5: u32 = 0xDC;
pub const VK_OEM_6: u32 = 0xDD;
pub const VK_OEM_7: u32 = 0xDE;

/// Platform-neutral axis-aligned rectangle in DIPs.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RectF {
    pub left: f32,
    pub top: f32,
    pub right: f32,
    pub bottom: f32,
}

impl RectF {
    pub const fn new(left: f32, top: f32, right: f32, bottom: f32) -> Self {
        Self {
            left,
            top,
            right,
            bottom,
        }
    }

    pub fn contains(self, x: f32, y: f32) -> bool {
        x >= self.left && x <= self.right && y >= self.top && y <= self.bottom
    }

    pub fn center(self) -> (f32, f32) {
        (
            (self.left + self.right) * 0.5,
            (self.top + self.bottom) * 0.5,
        )
    }
}

/// Top-level navigation tabs in the Settings window.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SettingsTab {
    Appearance,
    Screenshot,
    Hotkeys,
    Lyrics,
    ShelfWeather,
    About,
}

impl SettingsTab {
    pub const ALL: [Self; 6] = [
        Self::Appearance,
        Self::Screenshot,
        Self::Hotkeys,
        Self::Lyrics,
        Self::ShelfWeather,
        Self::About,
    ];

    pub fn title(self, lang: UiLanguage) -> &'static str {
        match (lang, self) {
            (UiLanguage::Zh, Self::Appearance) => "通用与外观",
            (UiLanguage::Zh, Self::Screenshot) => "截图与标注",
            (UiLanguage::Zh, Self::Hotkeys) => "快捷键",
            (UiLanguage::Zh, Self::Lyrics) => "音乐与歌词",
            (UiLanguage::Zh, Self::ShelfWeather) => "中转站与天气",
            (UiLanguage::Zh, Self::About) => "关于与更新",
            (UiLanguage::En, Self::Appearance) => "Appearance",
            (UiLanguage::En, Self::Screenshot) => "Screenshot",
            (UiLanguage::En, Self::Hotkeys) => "Hotkeys",
            (UiLanguage::En, Self::Lyrics) => "Media & Lyrics",
            (UiLanguage::En, Self::ShelfWeather) => "Shelf & Weather",
            (UiLanguage::En, Self::About) => "About & Updates",
        }
    }

    pub fn html_tab_id(self) -> &'static str {
        match self {
            Self::Appearance => "appearance",
            Self::Screenshot => "screenshot",
            Self::Hotkeys => "hotkeys",
            Self::Lyrics => "lyrics",
            Self::ShelfWeather => "shelf",
            Self::About => "about",
        }
    }

    pub fn reset_section_name(self) -> Option<&'static str> {
        match self {
            Self::Appearance => Some("appearance"),
            Self::Screenshot => Some("screenshot"),
            Self::Hotkeys => Some("hotkeys"),
            Self::Lyrics => Some("lyrics"),
            Self::ShelfWeather => Some("shelf_weather"),
            Self::About => None,
        }
    }
}

/// Localized display label for a global hotkey action.
pub fn hotkey_kind_title(kind: HotkeyKind, lang: UiLanguage) -> &'static str {
    match (lang, kind) {
        (UiLanguage::Zh, HotkeyKind::Expand) => "展开 / 收起灵动岛",
        (UiLanguage::Zh, HotkeyKind::Dot) => "切换圆点待机模式",
        (UiLanguage::Zh, HotkeyKind::Clipboard) => "打开剪贴板中转站",
        (UiLanguage::Zh, HotkeyKind::Files) => "打开文件中转站",
        (UiLanguage::Zh, HotkeyKind::Settings) => "打开设置中心",
        (UiLanguage::Zh, HotkeyKind::Hide) => "隐藏 / 恢复灵动岛",
        (UiLanguage::Zh, HotkeyKind::ToggleDnd) => "切换勿扰模式",
        (UiLanguage::Zh, HotkeyKind::Screenshot) => "区域截图",
        (UiLanguage::Zh, HotkeyKind::ScreenshotFullScreen) => "全屏截图",
        (UiLanguage::Zh, HotkeyKind::ScreenshotActiveWindow) => "活动窗口截图",
        (UiLanguage::Zh, HotkeyKind::ScreenshotRepeatLast) => "重复上次区域截图",
        (UiLanguage::Zh, HotkeyKind::ScreenshotDelayed) => "延迟 3 秒截图",
        (UiLanguage::Zh, HotkeyKind::ScreenshotPinClipboard) => "剪贴板图片贴图置顶",
        (UiLanguage::En, HotkeyKind::Expand) => "Toggle Island Expand",
        (UiLanguage::En, HotkeyKind::Dot) => "Toggle Dot Mode",
        (UiLanguage::En, HotkeyKind::Clipboard) => "Open Clipboard Shelf",
        (UiLanguage::En, HotkeyKind::Files) => "Open File Shelf",
        (UiLanguage::En, HotkeyKind::Settings) => "Open Settings",
        (UiLanguage::En, HotkeyKind::Hide) => "Hide / Show Island",
        (UiLanguage::En, HotkeyKind::ToggleDnd) => "Toggle Do Not Disturb",
        (UiLanguage::En, HotkeyKind::Screenshot) => "Area Screenshot",
        (UiLanguage::En, HotkeyKind::ScreenshotFullScreen) => "Full Screen Screenshot",
        (UiLanguage::En, HotkeyKind::ScreenshotActiveWindow) => "Active Window Screenshot",
        (UiLanguage::En, HotkeyKind::ScreenshotRepeatLast) => "Repeat Last Capture",
        (UiLanguage::En, HotkeyKind::ScreenshotDelayed) => "Delayed Screenshot (3s)",
        (UiLanguage::En, HotkeyKind::ScreenshotPinClipboard) => "Pin Clipboard Image",
    }
}

/// Interactive hit-target region in DIPs.
#[derive(Debug, Clone, PartialEq)]
pub struct HitRow {
    pub rect: RectF,
    pub action: NativeRowAction,
}

/// Visual and behavioral description of a single row in a Settings tab.
#[derive(Debug, Clone, PartialEq)]
pub struct NativeRowDesc {
    pub title: String,
    pub subtitle: String,
    pub value_pill: Option<String>,
    pub is_accent: bool,
    pub action: Option<NativeRowAction>,
    pub secondary_pill: Option<(String, NativeRowAction)>,
    pub tertiary_pill: Option<(String, NativeRowAction)>,
}

impl NativeRowDesc {
    pub fn simple(
        title: impl Into<String>,
        subtitle: impl Into<String>,
        value_pill: Option<String>,
        is_accent: bool,
        action: Option<NativeRowAction>,
    ) -> Self {
        Self {
            title: title.into(),
            subtitle: subtitle.into(),
            value_pill,
            is_accent,
            action,
            secondary_pill: None,
            tertiary_pill: None,
        }
    }
}

/// All interactive actions supported by the native Settings UI.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum NativeRowAction {
    SelectTab(SettingsTab),
    CycleLanguage,
    CycleTheme,
    CycleScale,
    CycleIslandAnchor,
    StepIslandOffsetX(i32),
    StepIslandOffsetY(i32),
    CycleMonitor,
    CycleFullscreen,
    ToggleHoverExpand,
    ToggleDotMode,
    ToggleDndEnabled,
    ToggleDndFollowFocusAssist,
    ToggleBluetoothBattery,
    ToggleAutoStart,
    CycleShotFormat,
    ToggleShotAutoCopy,
    ToggleShotAutoSave,
    StepDelayedSeconds(i8),
    ToggleShotBeautify,
    ToggleShotPrivacyRedact,
    ToggleShotIncludeIsland,
    TriggerScreenshot,
    RecordHotkey(HotkeyKind),
    VerifyHotkey(HotkeyKind),
    ClearHotkey(HotkeyKind),
    ToggleMediaEnabled,
    TogglePulseEnabled,
    ToggleIgnoreBrowser,
    ToggleLyricsEnabled,
    ToggleLyricsAmll,
    ToggleLyricsLrclib,
    CycleLyricTranslation,
    StepLyricOffset(i32),
    StepHeadphoneOffset(i32),
    ToggleShelfEnabled,
    CycleClipboardRetention,
    CycleFilesRetention,
    ToggleWeatherEnabled,
    EditWeatherRegion,
    ClearWeatherRegion,
    RefreshWeather,
    ToggleSystemMonitorEnabled,
    CycleSystemMonitorCapsuleMetric,
    CycleSystemMonitorInterval,
    CycleAgyMonitor,
    ResetAgySection,
    ToggleAutoCheckUpdates,
    CheckForUpdates,
    StartOrApplyUpdate,
    CancelUpdateDownload,
    SkipUpdateVersion,
    OpenReleasePage,
    ResetCurrentSection,
}

/// Snapshot of modifier keys currently held down.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct ModifierState {
    pub ctrl: bool,
    pub alt: bool,
    pub shift: bool,
    pub win: bool,
}

impl ModifierState {
    pub const fn new(ctrl: bool, alt: bool, shift: bool, win: bool) -> Self {
        Self {
            ctrl,
            alt,
            shift,
            win,
        }
    }

    pub const fn is_empty(self) -> bool {
        !self.ctrl && !self.alt && !self.shift && !self.win
    }

    pub fn labels(self) -> Vec<String> {
        let mut parts = Vec::with_capacity(4);
        if self.ctrl {
            parts.push("Ctrl".to_string());
        }
        if self.alt {
            parts.push("Alt".to_string());
        }
        if self.shift {
            parts.push("Shift".to_string());
        }
        if self.win {
            parts.push("Win".to_string());
        }
        parts
    }
}

/// Side-effect commands returned by pure state transitions for the Win32 host to execute.
#[derive(Debug, Clone, PartialEq)]
pub enum NativeHostCommand {
    /// Dispatch a typed JSON-RPC request through `handle_rpc_with_effects`.
    Rpc(SettingsRpcRequest),
    /// Open the inline Win32 EDIT control for weather city/region input.
    OpenRegionEditor,
    /// Override the status toast after preceding RPC commands finish.
    SetToast(String),
    /// Request a window repaint (`InvalidateRect`).
    Repaint,
}

/// Laid-out geometry for a single visible row inside the content card.
#[derive(Debug, Clone, PartialEq)]
pub struct LayoutRow {
    pub desc: NativeRowDesc,
    pub row_rect: RectF,
    pub divider_y: Option<f32>,
    pub title_rect: RectF,
    pub subtitle_rect: RectF,
    pub value_pill_rect: Option<RectF>,
    pub secondary_pill_rect: Option<RectF>,
    pub tertiary_pill_rect: Option<RectF>,
}

/// Complete platform-neutral layout for a native Settings frame.
#[derive(Debug, Clone, PartialEq)]
pub struct NativeLayout {
    pub width: f32,
    pub height: f32,
    pub content_l: f32,
    pub content_r: f32,
    pub sidebar_tabs: Vec<(SettingsTab, RectF)>,
    pub reset_rect: Option<RectF>,
    pub card_rect: RectF,
    pub rows: Vec<LayoutRow>,
    pub hit_rows: Vec<HitRow>,
    pub region_edit_rect_dip: Option<RectF>,
}

/// Cross-platform state machine for the native Direct2D Settings UI.
#[derive(Debug, Clone)]
pub struct NativeUiState {
    pub active_tab: SettingsTab,
    pub recording_hotkey: Option<HotkeyKind>,
    pub suppress_syskeyup: bool,
    pub region_editor_open: bool,
    pub region_edit_rect_dip: Option<RectF>,
    pub toast: Option<String>,
    pub hit_rows: Vec<HitRow>,
    pub update_state: UpdateSnapshot,
}

impl Default for NativeUiState {
    fn default() -> Self {
        Self::new()
    }
}

impl NativeUiState {
    pub fn new() -> Self {
        Self {
            active_tab: SettingsTab::Appearance,
            recording_hotkey: None,
            suppress_syskeyup: false,
            region_editor_open: false,
            region_edit_rect_dip: None,
            toast: None,
            hit_rows: Vec::new(),
            update_state: UpdateSnapshot::Idle,
        }
    }

    /// Updates `recording_hotkey` and returns a `SetHotkeyRecording` RPC request when the
    /// active/inactive transition changes so the host suspends or resumes global hotkeys.
    pub fn set_recording_hotkey(&mut self, next: Option<HotkeyKind>) -> Option<SettingsRpcRequest> {
        let was_active = self.recording_hotkey.is_some();
        let now_active = next.is_some();
        self.recording_hotkey = next;
        (was_active != now_active)
            .then_some(SettingsRpcRequest::SetHotkeyRecording { active: now_active })
    }

    /// Builds the row descriptors for the active tab.
    pub fn build_tab_rows(
        &self,
        cfg: &AppConfig,
        autostart_enabled: bool,
        app_version: &str,
        active_modifiers: ModifierState,
    ) -> Vec<NativeRowDesc> {
        build_tab_rows_with_update(
            self.active_tab,
            cfg,
            autostart_enabled,
            app_version,
            self.recording_hotkey,
            self.region_editor_open,
            active_modifiers,
            &self.update_state,
        )
    }

    /// Computes the full frame layout and caches `hit_rows` and `region_edit_rect_dip`.
    pub fn compute_layout(
        &mut self,
        width: f32,
        height: f32,
        cfg: &AppConfig,
        autostart_enabled: bool,
        app_version: &str,
        active_modifiers: ModifierState,
    ) -> NativeLayout {
        let rows = self.build_tab_rows(cfg, autostart_enabled, app_version, active_modifiers);
        let layout = compute_native_layout(width, height, self.active_tab, rows);
        self.hit_rows = layout.hit_rows.clone();
        self.region_edit_rect_dip = layout.region_edit_rect_dip;
        layout
    }

    /// Hit-tests a DIP coordinate against the most recently computed `hit_rows`.
    /// Secondary and tertiary pill targets are stored before their parent row rect, so
    /// `.find()` resolves specific pill buttons first and falls back to the row action.
    pub fn hit_test(&self, dip_x: f32, dip_y: f32) -> Option<NativeRowAction> {
        self.hit_rows
            .iter()
            .find(|r| r.rect.contains(dip_x, dip_y))
            .map(|r| r.action.clone())
    }

    /// Processes a click at `(dip_x, dip_y)` and returns host commands to execute.
    pub fn handle_click(
        &mut self,
        dip_x: f32,
        dip_y: f32,
        cfg: &AppConfig,
        autostart_enabled: bool,
    ) -> Vec<NativeHostCommand> {
        let Some(action) = self.hit_test(dip_x, dip_y) else {
            let mut cmds = Vec::new();
            if self.recording_hotkey.is_some() {
                if let Some(req) = self.set_recording_hotkey(None) {
                    cmds.push(NativeHostCommand::Rpc(req));
                }
                cmds.push(NativeHostCommand::Repaint);
            }
            return cmds;
        };
        self.handle_action(action, cfg, autostart_enabled)
    }

    /// Executes a single `NativeRowAction` as a pure state transition returning host commands.
    pub fn handle_action(
        &mut self,
        action: NativeRowAction,
        cfg: &AppConfig,
        autostart_enabled: bool,
    ) -> Vec<NativeHostCommand> {
        let mut cmds = Vec::new();
        let mut next = cfg.clone();

        match action {
            NativeRowAction::SelectTab(t) => {
                self.active_tab = t;
                if let Some(req) = self.set_recording_hotkey(None) {
                    cmds.push(NativeHostCommand::Rpc(req));
                }
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::RecordHotkey(kind) => {
                let next_rec = if self.recording_hotkey == Some(kind) {
                    None
                } else {
                    Some(kind)
                };
                if let Some(req) = self.set_recording_hotkey(next_rec) {
                    cmds.push(NativeHostCommand::Rpc(req));
                }
                let toast = if next_rec.is_some() {
                    match cfg.language {
                        UiLanguage::Zh => {
                            "录制中：请直接按下组合键或 F1-F24（Esc 取消，Backspace 清除）"
                                .to_string()
                        }
                        UiLanguage::En => {
                            "Recording: press combo or F1-F24 (Esc cancel, Backspace clear)"
                                .to_string()
                        }
                    }
                } else {
                    match cfg.language {
                        UiLanguage::Zh => "已取消录制".to_string(),
                        UiLanguage::En => "Recording cancelled".to_string(),
                    }
                };
                self.toast = Some(toast);
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::VerifyHotkey(kind) => {
                if let Some(req) = self.set_recording_hotkey(None) {
                    cmds.push(NativeHostCommand::Rpc(req));
                }
                cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::VerifyHotkey {
                    kind,
                }));
                let toast = match cfg.language {
                    UiLanguage::Zh => "已进入 6 秒快捷键实测，请按下该热键验证".to_string(),
                    UiLanguage::En => {
                        "6s hotkey verification active — press the combo now".to_string()
                    }
                };
                self.toast = Some(toast.clone());
                cmds.push(NativeHostCommand::SetToast(toast));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::ClearHotkey(kind) => {
                if let Some(req) = self.set_recording_hotkey(None) {
                    cmds.push(NativeHostCommand::Rpc(req));
                }
                cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::SetHotkey {
                    kind,
                    label: None,
                }));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::ToggleAutoStart => {
                cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::SetAutoStart {
                    enabled: !autostart_enabled,
                }));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::TriggerScreenshot => {
                cmds.push(NativeHostCommand::Rpc(
                    SettingsRpcRequest::TriggerScreenshot,
                ));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::EditWeatherRegion => {
                cmds.push(NativeHostCommand::OpenRegionEditor);
                return cmds;
            }
            NativeRowAction::ClearWeatherRegion => {
                next.weather_region = None;
                next.latitude = None;
                next.longitude = None;
            }
            NativeRowAction::RefreshWeather => {
                if !cfg.weather_enabled {
                    self.toast = Some(match cfg.language {
                        UiLanguage::Zh => "请先开启上方的「启用在线天气 (Open-Meteo)」".to_string(),
                        UiLanguage::En => {
                            "Enable Online Weather (Open-Meteo) above first".to_string()
                        }
                    });
                    cmds.push(NativeHostCommand::Repaint);
                    return cmds;
                }
                cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::RefreshWeather));
                let toast = match cfg.language {
                    UiLanguage::Zh => "已向 Open-Meteo 发起实时天气刷新".to_string(),
                    UiLanguage::En => "Requested live Open-Meteo weather refresh".to_string(),
                };
                self.toast = Some(toast.clone());
                cmds.push(NativeHostCommand::SetToast(toast));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::ResetAgySection => {
                if let Some(req) = self.set_recording_hotkey(None) {
                    cmds.push(NativeHostCommand::Rpc(req));
                }
                cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::ResetSection {
                    section: "agy".to_string(),
                }));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::ToggleAutoCheckUpdates => {
                next.auto_check_updates = !next.auto_check_updates;
            }
            NativeRowAction::CheckForUpdates => {
                cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::CheckForUpdates));
                let toast = match cfg.language {
                    UiLanguage::Zh => "正在检查 GitHub 新版本...".to_string(),
                    UiLanguage::En => "Checking GitHub Releases for updates...".to_string(),
                };
                self.toast = Some(toast.clone());
                cmds.push(NativeHostCommand::SetToast(toast));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::StartOrApplyUpdate => {
                let req = match &self.update_state {
                    UpdateSnapshot::ReadyToInstall { .. } => SettingsRpcRequest::ApplyUpdate,
                    UpdateSnapshot::Available { .. } => SettingsRpcRequest::StartUpdateDownload,
                    UpdateSnapshot::Error {
                        version: Some(_), ..
                    } => SettingsRpcRequest::StartUpdateDownload,
                    _ => SettingsRpcRequest::CheckForUpdates,
                };
                let toast = match (&req, cfg.language) {
                    (SettingsRpcRequest::ApplyUpdate, UiLanguage::Zh) => {
                        "正在启动更新程序并重启 DLAND...".to_string()
                    }
                    (SettingsRpcRequest::ApplyUpdate, UiLanguage::En) => {
                        "Launching updater & restarting DLAND...".to_string()
                    }
                    (SettingsRpcRequest::StartUpdateDownload, UiLanguage::Zh) => {
                        "已开始后台下载新版本...".to_string()
                    }
                    (SettingsRpcRequest::StartUpdateDownload, UiLanguage::En) => {
                        "Downloading update in background...".to_string()
                    }
                    (_, UiLanguage::Zh) => "正在检查 GitHub 新版本...".to_string(),
                    (_, UiLanguage::En) => "Checking GitHub Releases for updates...".to_string(),
                };
                cmds.push(NativeHostCommand::Rpc(req));
                self.toast = Some(toast.clone());
                cmds.push(NativeHostCommand::SetToast(toast));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::CancelUpdateDownload => {
                cmds.push(NativeHostCommand::Rpc(
                    SettingsRpcRequest::CancelUpdateDownload,
                ));
                let toast = match cfg.language {
                    UiLanguage::Zh => "已取消更新下载".to_string(),
                    UiLanguage::En => "Update download cancelled".to_string(),
                };
                self.toast = Some(toast.clone());
                cmds.push(NativeHostCommand::SetToast(toast));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::SkipUpdateVersion => {
                if let Some(ver) = self.update_state.available_version().map(str::to_string) {
                    cmds.push(NativeHostCommand::Rpc(
                        SettingsRpcRequest::SkipUpdateVersion { version: ver },
                    ));
                    let toast = match cfg.language {
                        UiLanguage::Zh => "已跳过此版本提醒".to_string(),
                        UiLanguage::En => {
                            "Skipped update notifications for this version".to_string()
                        }
                    };
                    self.toast = Some(toast.clone());
                    cmds.push(NativeHostCommand::SetToast(toast));
                    cmds.push(NativeHostCommand::Repaint);
                }
                return cmds;
            }
            NativeRowAction::OpenReleasePage => {
                let url = match &self.update_state {
                    UpdateSnapshot::Available { release_url, .. } => release_url.clone(),
                    UpdateSnapshot::Error {
                        release_url: Some(u),
                        ..
                    } => u.clone(),
                    _ => GITHUB_RELEASES_PAGE_URL.to_string(),
                };
                cmds.push(NativeHostCommand::Rpc(
                    SettingsRpcRequest::OpenReleasePage { url },
                ));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::ResetCurrentSection => {
                if let Some(req) = self.set_recording_hotkey(None) {
                    cmds.push(NativeHostCommand::Rpc(req));
                }
                let Some(sec) = self.active_tab.reset_section_name() else {
                    return cmds;
                };
                cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::ResetSection {
                    section: sec.to_string(),
                }));
                cmds.push(NativeHostCommand::Repaint);
                return cmds;
            }
            NativeRowAction::CycleLanguage => {
                next.language = match next.language {
                    UiLanguage::Zh => UiLanguage::En,
                    UiLanguage::En => UiLanguage::Zh,
                };
            }
            NativeRowAction::CycleTheme => {
                next.surface_theme = match next.surface_theme {
                    SurfaceThemeMode::Auto => SurfaceThemeMode::Dark,
                    SurfaceThemeMode::Dark => SurfaceThemeMode::Light,
                    SurfaceThemeMode::Light => SurfaceThemeMode::Auto,
                };
            }
            NativeRowAction::CycleScale => {
                next.island_scale = match next.island_scale {
                    IslandScalePreset::Compact => IslandScalePreset::Standard,
                    IslandScalePreset::Standard => IslandScalePreset::Large,
                    IslandScalePreset::Large => IslandScalePreset::Compact,
                };
            }
            NativeRowAction::CycleIslandAnchor => {
                next.island_anchor = match next.island_anchor {
                    IslandHorizontalAnchor::Left => IslandHorizontalAnchor::Center,
                    IslandHorizontalAnchor::Center => IslandHorizontalAnchor::Right,
                    IslandHorizontalAnchor::Right => IslandHorizontalAnchor::Left,
                };
            }
            NativeRowAction::StepIslandOffsetX(step) => {
                next.island_offset_x_dip = step_island_offset_x(next.island_offset_x_dip, step);
            }
            NativeRowAction::StepIslandOffsetY(step) => {
                next.island_offset_y_dip = step_island_offset_y(next.island_offset_y_dip, step);
            }
            NativeRowAction::CycleMonitor => {
                next.monitor_target = match next.monitor_target {
                    MonitorTargetMode::Primary => MonitorTargetMode::FollowCursor,
                    MonitorTargetMode::FollowCursor => MonitorTargetMode::Specific,
                    MonitorTargetMode::Specific => MonitorTargetMode::Primary,
                };
            }
            NativeRowAction::CycleFullscreen => {
                next.fullscreen_behavior = match next.fullscreen_behavior {
                    FullscreenBehavior::AutoHide => FullscreenBehavior::GamesOnly,
                    FullscreenBehavior::GamesOnly => FullscreenBehavior::AlwaysShow,
                    FullscreenBehavior::AlwaysShow => FullscreenBehavior::AutoHide,
                };
            }
            NativeRowAction::ToggleHoverExpand => next.hover_auto_expand = !next.hover_auto_expand,
            NativeRowAction::ToggleDotMode => next.dot_mode = !next.dot_mode,
            NativeRowAction::ToggleDndEnabled => next.dnd_enabled = !next.dnd_enabled,
            NativeRowAction::ToggleDndFollowFocusAssist => {
                next.dnd_follow_focus_assist = !next.dnd_follow_focus_assist;
            }
            NativeRowAction::ToggleBluetoothBattery => {
                next.bluetooth_battery_enabled = !next.bluetooth_battery_enabled;
            }
            NativeRowAction::CycleShotFormat => {
                next.screenshot.format = match next.screenshot.format {
                    ScreenshotFormat::Png => ScreenshotFormat::Jpeg,
                    ScreenshotFormat::Jpeg => ScreenshotFormat::WebP,
                    ScreenshotFormat::WebP => ScreenshotFormat::Png,
                };
            }
            NativeRowAction::ToggleShotAutoCopy => {
                next.screenshot.auto_copy_on_finish = !next.screenshot.auto_copy_on_finish;
            }
            NativeRowAction::ToggleShotAutoSave => {
                next.screenshot.auto_save_on_finish = !next.screenshot.auto_save_on_finish;
            }
            NativeRowAction::StepDelayedSeconds(step) => {
                next.screenshot.delayed_seconds =
                    step_delayed_seconds(next.screenshot.delayed_seconds, step);
            }
            NativeRowAction::ToggleShotBeautify => {
                next.screenshot.beautify_default = !next.screenshot.beautify_default;
            }
            NativeRowAction::ToggleShotPrivacyRedact => {
                next.screenshot.privacy_auto_redact = !next.screenshot.privacy_auto_redact;
            }
            NativeRowAction::ToggleShotIncludeIsland => {
                next.screenshot.include_island = !next.screenshot.include_island;
            }
            NativeRowAction::ToggleMediaEnabled => next.media_enabled = !next.media_enabled,
            NativeRowAction::TogglePulseEnabled => next.pulse_enabled = !next.pulse_enabled,
            NativeRowAction::ToggleIgnoreBrowser => {
                next.ignore_browser_media = !next.ignore_browser_media;
            }
            NativeRowAction::ToggleLyricsEnabled => next.lyrics_enabled = !next.lyrics_enabled,
            NativeRowAction::ToggleLyricsAmll => {
                next.lyrics_use_amll_ttml = !next.lyrics_use_amll_ttml;
            }
            NativeRowAction::ToggleLyricsLrclib => {
                next.lyrics_use_lrclib = !next.lyrics_use_lrclib;
            }
            NativeRowAction::CycleLyricTranslation => {
                next.lyric_translation = match next.lyric_translation {
                    LyricTranslationMode::Both => LyricTranslationMode::TranslationOnly,
                    LyricTranslationMode::TranslationOnly => LyricTranslationMode::OriginalOnly,
                    LyricTranslationMode::OriginalOnly => LyricTranslationMode::Both,
                };
            }
            NativeRowAction::StepLyricOffset(step) => {
                next.lyric_offset_ms = step_lyric_offset(next.lyric_offset_ms, step);
            }
            NativeRowAction::StepHeadphoneOffset(step) => {
                next.lyric_offset_headphone_ms =
                    step_lyric_offset(next.lyric_offset_headphone_ms, step);
            }
            NativeRowAction::ToggleShelfEnabled => next.shelf_enabled = !next.shelf_enabled,
            NativeRowAction::CycleClipboardRetention => {
                next.clipboard_retention = match next.clipboard_retention {
                    ClipboardRetentionMode::OneHour => ClipboardRetentionMode::FiveHours,
                    ClipboardRetentionMode::FiveHours => ClipboardRetentionMode::TwelveHours,
                    ClipboardRetentionMode::TwelveHours => ClipboardRetentionMode::OneDay,
                    ClipboardRetentionMode::OneDay => ClipboardRetentionMode::SevenDays,
                    ClipboardRetentionMode::SevenDays => ClipboardRetentionMode::Never,
                    ClipboardRetentionMode::Never => ClipboardRetentionMode::Custom,
                    ClipboardRetentionMode::Custom => ClipboardRetentionMode::OneHour,
                };
            }
            NativeRowAction::CycleFilesRetention => {
                next.files_retention = match next.files_retention {
                    FilesRetentionMode::OneHour => FilesRetentionMode::FiveHours,
                    FilesRetentionMode::FiveHours => FilesRetentionMode::TwelveHours,
                    FilesRetentionMode::TwelveHours => FilesRetentionMode::OneDay,
                    FilesRetentionMode::OneDay => FilesRetentionMode::ClearOnExit,
                    FilesRetentionMode::ClearOnExit => FilesRetentionMode::Custom,
                    FilesRetentionMode::Custom => FilesRetentionMode::OneHour,
                };
            }
            NativeRowAction::ToggleWeatherEnabled => next.weather_enabled = !next.weather_enabled,
            NativeRowAction::ToggleSystemMonitorEnabled => {
                next.system_monitor_enabled = !next.system_monitor_enabled;
            }
            NativeRowAction::CycleSystemMonitorCapsuleMetric => {
                next.system_monitor_capsule_metric = match next.system_monitor_capsule_metric {
                    SystemMonitorCapsuleMetric::Off => SystemMonitorCapsuleMetric::Cpu,
                    SystemMonitorCapsuleMetric::Cpu => SystemMonitorCapsuleMetric::Memory,
                    SystemMonitorCapsuleMetric::Memory => SystemMonitorCapsuleMetric::Network,
                    SystemMonitorCapsuleMetric::Network => SystemMonitorCapsuleMetric::Off,
                };
            }
            NativeRowAction::CycleSystemMonitorInterval => {
                next.system_monitor_capsule_interval_ms =
                    match next.system_monitor_capsule_interval_ms {
                        ..=1_249 => 1_500,
                        1_250..=1_749 => 2_000,
                        _ => 1_000,
                    };
            }
            NativeRowAction::CycleAgyMonitor => match next.providers.get("agy_quota").copied() {
                None => {
                    next.providers.insert("agy_quota".into(), true);
                }
                Some(true) => {
                    next.providers.insert("agy_quota".into(), false);
                }
                Some(false) => {
                    next.providers.remove("agy_quota");
                }
            },
        }

        cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::SaveConfig {
            config: Box::new(next),
        }));
        cmds.push(NativeHostCommand::Repaint);
        cmds
    }

    /// Processes a normalized keydown event while hotkey recording is active.
    ///
    /// Returns `(handled, commands)`. When not recording, returns `(false, vec![])`.
    pub fn handle_keydown(
        &mut self,
        vk: u32,
        modifiers: ModifierState,
        is_syskey: bool,
        cfg: &AppConfig,
    ) -> (bool, Vec<NativeHostCommand>) {
        let Some(kind) = self.recording_hotkey else {
            return (false, Vec::new());
        };

        let mut cmds = Vec::new();

        if vk == VK_ESCAPE {
            if let Some(req) = self.set_recording_hotkey(None) {
                cmds.push(NativeHostCommand::Rpc(req));
            }
            self.suppress_syskeyup = is_syskey;
            self.toast = Some(match cfg.language {
                UiLanguage::Zh => "已取消录制".to_string(),
                UiLanguage::En => "Recording cancelled".to_string(),
            });
            cmds.push(NativeHostCommand::Repaint);
            return (true, cmds);
        }

        let mods = modifiers.labels();

        if mods.is_empty() && (vk == VK_BACK || vk == VK_DELETE) {
            if let Some(req) = self.set_recording_hotkey(None) {
                cmds.push(NativeHostCommand::Rpc(req));
            }
            cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::SetHotkey {
                kind,
                label: None,
            }));
            cmds.push(NativeHostCommand::Repaint);
            return (true, cmds);
        }

        if is_modifier_vk(vk) {
            // Repaint live modifier preview pill (e.g. "Ctrl+Alt+...") while holding modifiers.
            cmds.push(NativeHostCommand::Repaint);
            return (true, cmds);
        }

        let Some(key_name) = vk_to_hotkey_name(vk) else {
            return (true, cmds);
        };

        let mut parts = mods;
        parts.push(key_name);
        let label = parts.join("+");

        if is_syskey || modifiers.alt || vk == VK_F10 {
            // Suppress trailing WM_SYSKEYUP so Alt+Key / F10 does not activate the window system menu.
            self.suppress_syskeyup = true;
        }

        if let Some(binding) = HotkeyBinding::parse(&label) {
            cmds.push(NativeHostCommand::Rpc(SettingsRpcRequest::SetHotkey {
                kind,
                label: Some(binding.label),
            }));
            if let Some(req) = self.set_recording_hotkey(None) {
                cmds.push(NativeHostCommand::Rpc(req));
            }
        } else {
            // Keep recording active so the user can immediately press a valid combo.
            self.toast = Some(match cfg.language {
                UiLanguage::Zh => format!(
                    "无效快捷键 {label}（需包含 Ctrl/Alt/Win，或单独使用 F1-F24 / PrintScreen）"
                ),
                UiLanguage::En => format!(
                    "Invalid hotkey {label} (requires Ctrl/Alt/Win, or F1-F24 / PrintScreen)"
                ),
            });
        }

        cmds.push(NativeHostCommand::Repaint);
        (true, cmds)
    }
}

/// Steps delayed screenshot countdown within `1..=30`, wrapping cleanly at both ends.
pub fn step_delayed_seconds(current: u8, step: i8) -> u8 {
    let cur = i16::from(current.clamp(MIN_DELAYED_SECONDS, MAX_DELAYED_SECONDS));
    let next = cur + i16::from(step);
    if next > i16::from(MAX_DELAYED_SECONDS) {
        MIN_DELAYED_SECONDS
    } else if next < i16::from(MIN_DELAYED_SECONDS) {
        MAX_DELAYED_SECONDS
    } else {
        next as u8
    }
}

/// Steps lyric offset within `-1000..=1000`, wrapping cleanly at both ends.
pub fn step_lyric_offset(current: i32, step: i32) -> i32 {
    let v = current + step;
    if v > MAX_LYRIC_OFFSET_MS {
        MIN_LYRIC_OFFSET_MS
    } else if v < MIN_LYRIC_OFFSET_MS {
        MAX_LYRIC_OFFSET_MS
    } else {
        v
    }
}

/// Steps the horizontal island offset within `MIN_ISLAND_OFFSET_X_DIP..=MAX_ISLAND_OFFSET_X_DIP`.
pub fn step_island_offset_x(current: i32, step: i32) -> i32 {
    current
        .saturating_add(step)
        .clamp(MIN_ISLAND_OFFSET_X_DIP, MAX_ISLAND_OFFSET_X_DIP)
}

/// Steps the top island offset within `MIN_ISLAND_OFFSET_Y_DIP..=MAX_ISLAND_OFFSET_Y_DIP`.
pub fn step_island_offset_y(current: i32, step: i32) -> i32 {
    current
        .saturating_add(step)
        .clamp(MIN_ISLAND_OFFSET_Y_DIP, MAX_ISLAND_OFFSET_Y_DIP)
}

/// Builds the row descriptors for a given tab and state snapshot.
pub fn build_tab_rows(
    tab: SettingsTab,
    cfg: &AppConfig,
    autostart_enabled: bool,
    app_version: &str,
    recording_hotkey: Option<HotkeyKind>,
    region_editor_open: bool,
    active_modifiers: ModifierState,
) -> Vec<NativeRowDesc> {
    build_tab_rows_with_update(
        tab,
        cfg,
        autostart_enabled,
        app_version,
        recording_hotkey,
        region_editor_open,
        active_modifiers,
        &UpdateSnapshot::Idle,
    )
}

/// Builds the row descriptors for a given tab, including live [`UpdateSnapshot`] state on the About tab.
#[allow(clippy::too_many_arguments)]
pub fn build_tab_rows_with_update(
    tab: SettingsTab,
    cfg: &AppConfig,
    autostart_enabled: bool,
    app_version: &str,
    recording_hotkey: Option<HotkeyKind>,
    region_editor_open: bool,
    active_modifiers: ModifierState,
    update_state: &UpdateSnapshot,
) -> Vec<NativeRowDesc> {
    let zh = cfg.language == UiLanguage::Zh;
    let t = |z: &'static str, e: &'static str| -> String { if zh { z.into() } else { e.into() } };
    let on_off = |b: bool| -> String {
        match (zh, b) {
            (true, true) => "已开启".into(),
            (true, false) => "已关闭".into(),
            (false, true) => "On".into(),
            (false, false) => "Off".into(),
        }
    };

    match tab {
        SettingsTab::Appearance => vec![
            NativeRowDesc::simple(
                t("界面语言", "Language"),
                t(
                    "点击在简体中文与 English 间切换",
                    "Click to switch between Simplified Chinese and English",
                ),
                Some(match cfg.language {
                    UiLanguage::Zh => "简体中文".into(),
                    UiLanguage::En => "English".into(),
                }),
                false,
                Some(NativeRowAction::CycleLanguage),
            ),
            NativeRowDesc::simple(
                t("表面主题", "Surface Theme"),
                t(
                    "Auto 依据顶部壁纸亮度自动翻转",
                    "Auto flips theme based on top desktop luminance",
                ),
                Some(format!("{:?}", cfg.surface_theme)),
                false,
                Some(NativeRowAction::CycleTheme),
            ),
            NativeRowDesc::simple(
                t("灵动岛缩放", "Island Scale"),
                "Compact (90%) / Standard (100%) / Large (115%)",
                Some(format!("{:?}", cfg.island_scale)),
                false,
                Some(NativeRowAction::CycleScale),
            ),
            NativeRowDesc::simple(
                t("顶部水平锚点", "Horizontal Anchor"),
                t(
                    "停靠至顶部左、中、右以避让标签页或摄像头",
                    "Dock to top-left, top-center, or top-right",
                ),
                Some(match cfg.island_anchor {
                    IslandHorizontalAnchor::Left => t("靠左", "Left"),
                    IslandHorizontalAnchor::Center => t("居中", "Center"),
                    IslandHorizontalAnchor::Right => t("靠右", "Right"),
                }),
                false,
                Some(NativeRowAction::CycleIslandAnchor),
            ),
            NativeRowDesc {
                title: t("水平位置偏移", "Horizontal Offset"),
                subtitle: t(
                    "范围 -800 至 +800 DIP（点击 +10）",
                    "Range -800 to +800 DIP (click +10)",
                ),
                value_pill: Some(format!("{} DIP", cfg.island_offset_x_dip)),
                is_accent: cfg.island_offset_x_dip != 0,
                action: Some(NativeRowAction::StepIslandOffsetX(ISLAND_OFFSET_X_STEP_DIP)),
                secondary_pill: Some((
                    "-10".into(),
                    NativeRowAction::StepIslandOffsetX(-ISLAND_OFFSET_X_STEP_DIP),
                )),
                tertiary_pill: None,
            },
            NativeRowDesc {
                title: t("顶部边距偏移", "Top Offset"),
                subtitle: t(
                    "范围 0 至 200 DIP（点击 +4）",
                    "Range 0 to 200 DIP (click +4)",
                ),
                value_pill: Some(format!("{} DIP", cfg.island_offset_y_dip)),
                is_accent: cfg.island_offset_y_dip != 0,
                action: Some(NativeRowAction::StepIslandOffsetY(ISLAND_OFFSET_Y_STEP_DIP)),
                secondary_pill: Some((
                    "-4".into(),
                    NativeRowAction::StepIslandOffsetY(-ISLAND_OFFSET_Y_STEP_DIP),
                )),
                tertiary_pill: None,
            },
            NativeRowDesc::simple(
                t("目标显示器", "Target Monitor"),
                t(
                    "主显示器、跟随光标或指定显示器",
                    "Primary, follow cursor, or specific display",
                ),
                Some(format!("{:?}", cfg.monitor_target)),
                false,
                Some(NativeRowAction::CycleMonitor),
            ),
            NativeRowDesc::simple(
                t("全屏避让策略", "Fullscreen Behavior"),
                t(
                    "全屏应用/游戏自动隐藏灵动岛",
                    "Auto-hide island when fullscreen apps or games run",
                ),
                Some(format!("{:?}", cfg.fullscreen_behavior)),
                false,
                Some(NativeRowAction::CycleFullscreen),
            ),
            NativeRowDesc::simple(
                t("悬停自动展开", "Hover Auto-Expand"),
                t(
                    "鼠标停留在胶囊上时自动展开面板",
                    "Automatically expand panel when hovering the pill",
                ),
                Some(on_off(cfg.hover_auto_expand)),
                cfg.hover_auto_expand,
                Some(NativeRowAction::ToggleHoverExpand),
            ),
            NativeRowDesc::simple(
                t("圆点待机模式", "Idle Dot Mode"),
                t(
                    "空闲时收缩为顶部极简小圆点",
                    "Shrink into a minimal top dot while idle",
                ),
                Some(on_off(cfg.dot_mode)),
                cfg.dot_mode,
                Some(NativeRowAction::ToggleDotMode),
            ),
            NativeRowDesc::simple(
                t("勿扰模式", "Do Not Disturb"),
                t(
                    "保持主胶囊常驻，静默抑制瞬态弹窗与悬停展开",
                    "Keep main pill visible while suppressing transient popups & hover expand",
                ),
                Some(on_off(cfg.dnd_enabled)),
                cfg.dnd_enabled,
                Some(NativeRowAction::ToggleDndEnabled),
            ),
            NativeRowDesc::simple(
                t("跟随专注助手", "Follow Focus Assist"),
                t(
                    "系统进入 Windows 专注助手时自动启用勿扰",
                    "Automatically enable DND during Windows Focus Assist",
                ),
                Some(on_off(cfg.dnd_follow_focus_assist)),
                cfg.dnd_follow_focus_assist,
                Some(NativeRowAction::ToggleDndFollowFocusAssist),
            ),
            NativeRowDesc::simple(
                t("显示蓝牙设备电量", "Show Bluetooth Battery"),
                t(
                    "通过 Windows 原生接口展示已连接蓝牙外设电量",
                    "Show connected Bluetooth peripheral battery via Windows PnP",
                ),
                Some(on_off(cfg.bluetooth_battery_enabled)),
                cfg.bluetooth_battery_enabled,
                Some(NativeRowAction::ToggleBluetoothBattery),
            ),
            NativeRowDesc::simple(
                t("开机自启动", "Start at Login"),
                t(
                    "写入 HKCU\\...\\Run 当前用户自启项",
                    "Register current-user startup via HKCU\\...\\Run",
                ),
                Some(on_off(autostart_enabled)),
                autostart_enabled,
                Some(NativeRowAction::ToggleAutoStart),
            ),
        ],
        SettingsTab::Screenshot => vec![
            NativeRowDesc::simple(
                t("立即启动区域截图", "Capture Area Now"),
                t(
                    "触发微信级截图、标注、贴图与 OCR",
                    "Launch WeChat-grade capture, annotation, pin & OCR",
                ),
                Some(t("开始截图", "Capture")),
                true,
                Some(NativeRowAction::TriggerScreenshot),
            ),
            NativeRowDesc::simple(
                t("导出图片格式", "Export Format"),
                t("循环切换 PNG / JPEG / WebP", "Cycle PNG / JPEG / WebP"),
                Some(format!("{:?}", cfg.screenshot.format)),
                false,
                Some(NativeRowAction::CycleShotFormat),
            ),
            NativeRowDesc::simple(
                t("完成后自动复制剪贴板", "Auto-Copy on Finish"),
                t(
                    "写入 PNG + DIBV5 兼容微信与 Office",
                    "Write PNG + DIBV5 for WeChat and Office apps",
                ),
                Some(on_off(cfg.screenshot.auto_copy_on_finish)),
                cfg.screenshot.auto_copy_on_finish,
                Some(NativeRowAction::ToggleShotAutoCopy),
            ),
            NativeRowDesc::simple(
                t("完成后自动保存", "Auto-Save on Finish"),
                t(
                    "截图完成时静默归档到默认目录，可与自动复制同时开启",
                    "Silently archive finished captures to default folder alongside auto-copy",
                ),
                Some(on_off(cfg.screenshot.auto_save_on_finish)),
                cfg.screenshot.auto_save_on_finish,
                Some(NativeRowAction::ToggleShotAutoSave),
            ),
            NativeRowDesc {
                title: t("延时截图倒计时", "Delayed Capture Countdown"),
                subtitle: t(
                    "延时模式下的等待秒数（1–30 秒，点击 +1 秒）",
                    "Wait seconds for delayed capture (1–30s, click +1s)",
                ),
                value_pill: Some(if zh {
                    format!("{} 秒", cfg.screenshot.delayed_seconds)
                } else {
                    format!("{} s", cfg.screenshot.delayed_seconds)
                }),
                is_accent: false,
                action: Some(NativeRowAction::StepDelayedSeconds(1)),
                secondary_pill: Some(("-1s".into(), NativeRowAction::StepDelayedSeconds(-1))),
                tertiary_pill: None,
            },
            NativeRowDesc::simple(
                t("默认套壳美化", "Default Beautify Frame"),
                t(
                    "自动添加渐变背景、圆角与柔和阴影",
                    "Add gradient backdrop, rounded corners, and soft shadow",
                ),
                Some(on_off(cfg.screenshot.beautify_default)),
                cfg.screenshot.beautify_default,
                Some(NativeRowAction::ToggleShotBeautify),
            ),
            NativeRowDesc::simple(
                t("自动隐私打码", "Auto Privacy Redact"),
                t(
                    "使用本地 WinRT OCR 自动打码敏感信息",
                    "Use local WinRT OCR to blur sensitive patterns",
                ),
                Some(on_off(cfg.screenshot.privacy_auto_redact)),
                cfg.screenshot.privacy_auto_redact,
                Some(NativeRowAction::ToggleShotPrivacyRedact),
            ),
            NativeRowDesc::simple(
                t("截图包含灵动岛", "Include Island in Capture"),
                t(
                    "关闭时自动隐藏灵动岛再抓取桌面",
                    "When off, temporarily hides the island before capture",
                ),
                Some(on_off(cfg.screenshot.include_island)),
                cfg.screenshot.include_island,
                Some(NativeRowAction::ToggleShotIncludeIsland),
            ),
        ],
        SettingsTab::Hotkeys => HotkeyKind::ALL
            .iter()
            .map(|&kind| {
                let bound = cfg.get_hotkey(kind).map(str::to_string);
                let is_recording = recording_hotkey == Some(kind);
                let pill = if is_recording {
                    let mods = active_modifiers.labels();
                    if mods.is_empty() {
                        t("按键中 (Esc 取消)", "Press keys (Esc)")
                    } else {
                        format!("{}+...", mods.join("+"))
                    }
                } else if let Some(ref label) = bound {
                    label.clone()
                } else {
                    t("点击录制", "Click to record")
                };
                let subtitle = if is_recording {
                    t(
                        "请按下组合键或 F1–F24 · Esc 取消 · Backspace 清除",
                        "Press combo or F1–F24 · Esc cancel · Backspace clear",
                    )
                } else if bound.is_some() {
                    t("点击修改快捷键", "Click to rebind")
                } else {
                    t("未设置 · 点击录制", "Unbound · click to record")
                };
                NativeRowDesc {
                    title: hotkey_kind_title(kind, cfg.language).into(),
                    subtitle,
                    value_pill: Some(pill),
                    is_accent: is_recording,
                    action: Some(NativeRowAction::RecordHotkey(kind)),
                    secondary_pill: bound
                        .as_ref()
                        .map(|_| (t("验证", "Test"), NativeRowAction::VerifyHotkey(kind))),
                    tertiary_pill: bound
                        .as_ref()
                        .map(|_| (t("清除", "Clear"), NativeRowAction::ClearHotkey(kind))),
                }
            })
            .collect(),
        SettingsTab::Lyrics => vec![
            NativeRowDesc::simple(
                t("启用媒体卡片 (GSMTC)", "Media Card (GSMTC)"),
                t(
                    "显示系统正在播放的歌曲封面、进度与播控",
                    "Show active system media artwork, progress & controls",
                ),
                Some(on_off(cfg.media_enabled)),
                cfg.media_enabled,
                Some(NativeRowAction::ToggleMediaEnabled),
            ),
            NativeRowDesc::simple(
                t(
                    "8 段实时频谱律动 (WASAPI FFT)",
                    "8-Band Spectrum (WASAPI FFT)",
                ),
                t(
                    "纯 Rust 1024 点 FFT，仅在播放态运行，空闲 0% CPU",
                    "Pure Rust 1024-pt FFT; runs only while playing (0% idle CPU)",
                ),
                Some(on_off(cfg.pulse_enabled)),
                cfg.pulse_enabled,
                Some(NativeRowAction::TogglePulseEnabled),
            ),
            NativeRowDesc::simple(
                t("忽略浏览器媒体", "Ignore Browser Media"),
                t(
                    "过滤 Edge / Chrome / Firefox 网页媒体会话",
                    "Filter out Edge / Chrome / Firefox browser sessions",
                ),
                Some(on_off(cfg.ignore_browser_media)),
                cfg.ignore_browser_media,
                Some(NativeRowAction::ToggleIgnoreBrowser),
            ),
            NativeRowDesc::simple(
                t("启用在线歌词 (默认关闭)", "Online Lyrics (Default Off)"),
                t(
                    "开启后通过 WinHTTP 获取 AMLL TTML / LRCLIB",
                    "Fetch synchronized lyrics over WinHTTP when opted in",
                ),
                Some(on_off(cfg.lyrics_enabled)),
                cfg.lyrics_enabled,
                Some(NativeRowAction::ToggleLyricsEnabled),
            ),
            NativeRowDesc::simple(
                t("AMLL TTML 逐字歌词源", "AMLL TTML Source"),
                t(
                    "优先从网易云/AMLL 拉取逐字与译文歌词",
                    "Prefer AMLL TTML / NetEase word-by-word lyrics",
                ),
                Some(on_off(cfg.lyrics_use_amll_ttml)),
                cfg.lyrics_use_amll_ttml,
                Some(NativeRowAction::ToggleLyricsAmll),
            ),
            NativeRowDesc::simple(
                t("LRCLIB 备用歌词源", "LRCLIB Fallback Source"),
                t(
                    "AMLL 未命中时自动回退至 LRCLIB LRC",
                    "Fallback to LRCLIB LRC when AMLL has no match",
                ),
                Some(on_off(cfg.lyrics_use_lrclib)),
                cfg.lyrics_use_lrclib,
                Some(NativeRowAction::ToggleLyricsLrclib),
            ),
            NativeRowDesc::simple(
                t("歌词译文显示模式", "Lyric Translation Mode"),
                t(
                    "双语对照 / 仅译文 / 仅原文",
                    "Both / Translation Only / Original Only",
                ),
                Some(format!("{:?}", cfg.lyric_translation)),
                false,
                Some(NativeRowAction::CycleLyricTranslation),
            ),
            NativeRowDesc {
                title: t("全局歌词偏移微调", "Global Lyric Offset"),
                subtitle: t(
                    "步进 20ms（范围 -1000ms ~ +1000ms，正值延后显示）",
                    "Step 20ms (range -1000ms..+1000ms; positive delays lyrics)",
                ),
                value_pill: Some(format!("{} ms", cfg.lyric_offset_ms)),
                is_accent: false,
                action: Some(NativeRowAction::StepLyricOffset(LYRIC_OFFSET_STEP_MS)),
                secondary_pill: Some((
                    "-20".into(),
                    NativeRowAction::StepLyricOffset(-LYRIC_OFFSET_STEP_MS),
                )),
                tertiary_pill: None,
            },
            NativeRowDesc {
                title: t("蓝牙 / 耳机歌词偏移", "Headphone / BT Lyric Offset"),
                subtitle: t(
                    "检测到耳机/蓝牙输出时生效（步进 20ms，范围 -1000ms ~ +1000ms）",
                    "Used on headphone/Bluetooth output (step 20ms, -1000ms..+1000ms)",
                ),
                value_pill: Some(format!("{} ms", cfg.lyric_offset_headphone_ms)),
                is_accent: false,
                action: Some(NativeRowAction::StepHeadphoneOffset(LYRIC_OFFSET_STEP_MS)),
                secondary_pill: Some((
                    "-20".into(),
                    NativeRowAction::StepHeadphoneOffset(-LYRIC_OFFSET_STEP_MS),
                )),
                tertiary_pill: None,
            },
        ],
        SettingsTab::ShelfWeather => vec![
            NativeRowDesc::simple(
                t("启用剪贴板与文件中转站", "Clipboard & File Shelf"),
                t(
                    "使用 Windows DPAPI 用户密钥加密持久化 shelf.bin",
                    "Encrypted shelf.bin persistence via Windows DPAPI",
                ),
                Some(on_off(cfg.shelf_enabled)),
                cfg.shelf_enabled,
                Some(NativeRowAction::ToggleShelfEnabled),
            ),
            NativeRowDesc::simple(
                t("剪贴板保留时长", "Clipboard Retention"),
                t(
                    "已置顶条目永不自动清理",
                    "Pinned entries are never auto-expired",
                ),
                Some(format!("{:?}", cfg.clipboard_retention)),
                false,
                Some(NativeRowAction::CycleClipboardRetention),
            ),
            NativeRowDesc::simple(
                t("文件中转站保留时长", "File Shelf Retention"),
                t(
                    "支持按时长或退出清空",
                    "Expire by duration or clear on exit",
                ),
                Some(format!("{:?}", cfg.files_retention)),
                false,
                Some(NativeRowAction::CycleFilesRetention),
            ),
            NativeRowDesc::simple(
                t("启用在线天气 (Open-Meteo)", "Online Weather (Open-Meteo)"),
                t(
                    "真实 Open-Meteo 实时天气与分钟级降水预报（隐私默认关闭）",
                    "Live Open-Meteo weather & precipitation (privacy default off)",
                ),
                Some(on_off(cfg.weather_enabled)),
                cfg.weather_enabled,
                Some(NativeRowAction::ToggleWeatherEnabled),
            ),
            NativeRowDesc {
                title: t("天气城市 / 地区", "Weather City / Region"),
                subtitle: t(
                    "点击输入城市名（如 上海、深圳市南山区）；留空则自动通过 IP 定位",
                    "Click to type a city name; leave empty for automatic IP location",
                ),
                value_pill: Some(
                    cfg.weather_region
                        .as_deref()
                        .filter(|s| !s.trim().is_empty())
                        .map(str::to_string)
                        .unwrap_or_else(|| t("自动定位 (IP)", "Auto (IP)")),
                ),
                is_accent: region_editor_open,
                action: Some(NativeRowAction::EditWeatherRegion),
                secondary_pill: cfg
                    .weather_region
                    .as_deref()
                    .filter(|s| !s.trim().is_empty())
                    .map(|_| (t("自动", "Auto"), NativeRowAction::ClearWeatherRegion)),
                tertiary_pill: None,
            },
            NativeRowDesc::simple(
                t("立即刷新天气预报", "Refresh Weather Now"),
                t(
                    "仅在已开启在线天气时生效，立即请求 Open-Meteo",
                    "Fetches fresh Open-Meteo data when Online Weather is enabled",
                ),
                Some(t("刷新", "Refresh")),
                cfg.weather_enabled,
                Some(NativeRowAction::RefreshWeather),
            ),
            NativeRowDesc::simple(
                t("启用系统资源监控", "Enable System Monitor"),
                t(
                    "纯本地监控 CPU、内存与实时上下行网速；隐藏或全屏时自动暂停零唤醒",
                    "Local CPU, memory & network speed monitor; zero idle wakeups when hidden",
                ),
                Some(on_off(cfg.system_monitor_enabled)),
                cfg.system_monitor_enabled,
                Some(NativeRowAction::ToggleSystemMonitorEnabled),
            ),
            NativeRowDesc::simple(
                t("胶囊常驻指标", "Capsule Metric"),
                t(
                    "循环切换 关闭 / CPU / 内存 / 实时网速",
                    "Cycle Off / CPU / Memory / Network speed in top capsule",
                ),
                Some(
                    capsule_metric_label(cfg.language, cfg.system_monitor_capsule_metric)
                        .to_string(),
                ),
                cfg.system_monitor_enabled
                    && cfg.system_monitor_capsule_metric != SystemMonitorCapsuleMetric::Off,
                Some(NativeRowAction::CycleSystemMonitorCapsuleMetric),
            ),
            NativeRowDesc::simple(
                t("胶囊采样周期", "Capsule Sampling Interval"),
                t(
                    "循环切换 1000 ms / 1500 ms / 2000 ms",
                    "Cycle 1000 ms / 1500 ms / 2000 ms capsule refresh interval",
                ),
                Some(format!("{} ms", cfg.system_monitor_capsule_interval_ms)),
                cfg.system_monitor_enabled,
                Some(NativeRowAction::CycleSystemMonitorInterval),
            ),
            NativeRowDesc::simple(
                t("Antigravity (AGY) 本地监控", "Antigravity (AGY) Monitor"),
                t(
                    "本地只读配额与会话库，零联网、零邮箱/提示词存储",
                    "Local read-only quota & SQLite monitor; zero PII",
                ),
                Some(match cfg.providers.get("agy_quota") {
                    Some(true) => t("始终启用", "Always On"),
                    Some(false) => t("已关闭", "Off"),
                    None => t("自动检测", "Auto"),
                }),
                cfg.providers.get("agy_quota") != Some(&false),
                Some(NativeRowAction::CycleAgyMonitor),
            ),
            NativeRowDesc::simple(
                t("重置 AGY 账号别名与隐藏项", "Reset AGY Aliases & Hidden"),
                t(
                    "仅清理自定义展示偏好，不影响本地数据",
                    "Clears custom AGY display preferences only",
                ),
                Some(t("重置", "Reset")),
                false,
                Some(NativeRowAction::ResetAgySection),
            ),
        ],
        SettingsTab::About => {
            let cur_ver = dland_core::version::format_display_version(app_version);
            let mut rows = vec![NativeRowDesc::simple(
                t("启动时自动检查更新", "Auto-Check Updates"),
                t(
                    "启动后延迟检查并每日低频静默检测 GitHub Releases（空闲 ~0% CPU）",
                    "Delayed startup & daily low-frequency GitHub Releases check (~0% idle CPU)",
                ),
                Some(on_off(cfg.auto_check_updates)),
                cfg.auto_check_updates,
                Some(NativeRowAction::ToggleAutoCheckUpdates),
            )];

            let update_row = match update_state {
                UpdateSnapshot::Idle => NativeRowDesc {
                    title: t("软件更新", "Software Updates"),
                    subtitle: if zh {
                        format!("当前版本 {cur_ver} · 点击检查 GitHub 最新版本")
                    } else {
                        format!("Current {cur_ver} · Check GitHub Releases for updates")
                    },
                    value_pill: Some(t("检查更新", "Check")),
                    is_accent: false,
                    action: Some(NativeRowAction::CheckForUpdates),
                    secondary_pill: Some((
                        t("发布页", "Releases"),
                        NativeRowAction::OpenReleasePage,
                    )),
                    tertiary_pill: None,
                },
                UpdateSnapshot::Checking => NativeRowDesc::simple(
                    t("软件更新", "Software Updates"),
                    t(
                        "正在连接 GitHub Releases 检查最新版本...",
                        "Checking GitHub Releases for the latest version...",
                    ),
                    Some(t("检查中...", "Checking...")),
                    true,
                    None,
                ),
                UpdateSnapshot::UpToDate { .. } => NativeRowDesc {
                    title: t("软件更新", "Software Updates"),
                    subtitle: if zh {
                        format!("当前版本 {cur_ver} 已是最新")
                    } else {
                        format!("DLAND {cur_ver} is up to date")
                    },
                    value_pill: Some(t("检查更新", "Check")),
                    is_accent: false,
                    action: Some(NativeRowAction::CheckForUpdates),
                    secondary_pill: Some((
                        t("发布页", "Releases"),
                        NativeRowAction::OpenReleasePage,
                    )),
                    tertiary_pill: None,
                },
                UpdateSnapshot::Available {
                    version,
                    asset_size,
                    has_checksum,
                    ..
                } => {
                    let next_ver = dland_core::version::format_display_version(version);
                    let mb = *asset_size as f64 / (1024.0 * 1024.0);
                    let sum_note = match (zh, *has_checksum) {
                        (true, true) => " · 含 SHA-256 校验",
                        (true, false) => "",
                        (false, true) => " · SHA-256 verified",
                        (false, false) => "",
                    };
                    NativeRowDesc {
                        title: if zh {
                            format!("发现新版本 {next_ver}")
                        } else {
                            format!("Update {next_ver} Available")
                        },
                        subtitle: if zh {
                            format!("当前 {cur_ver} → {next_ver} ({mb:.1} MB{sum_note})")
                        } else {
                            format!("Current {cur_ver} → {next_ver} ({mb:.1} MB{sum_note})")
                        },
                        value_pill: Some(t("立即更新", "Update Now")),
                        is_accent: true,
                        action: Some(NativeRowAction::StartOrApplyUpdate),
                        secondary_pill: Some((
                            t("跳过此版本", "Skip"),
                            NativeRowAction::SkipUpdateVersion,
                        )),
                        tertiary_pill: Some((
                            t("发布页", "Releases"),
                            NativeRowAction::OpenReleasePage,
                        )),
                    }
                }
                UpdateSnapshot::Downloading {
                    version,
                    downloaded_bytes,
                    total_bytes,
                } => {
                    let next_ver = dland_core::version::format_display_version(version);
                    let pct = update_state.download_percent().unwrap_or(0);
                    let dl_mb = *downloaded_bytes as f64 / (1024.0 * 1024.0);
                    let tot_mb = *total_bytes as f64 / (1024.0 * 1024.0);
                    NativeRowDesc::simple(
                        if zh {
                            format!("正在下载 {next_ver} ({pct}%)")
                        } else {
                            format!("Downloading {next_ver} ({pct}%)")
                        },
                        if *total_bytes > 0 {
                            format!("{dl_mb:.1} / {tot_mb:.1} MB")
                        } else {
                            format!("{dl_mb:.1} MB")
                        },
                        Some(t("取消", "Cancel")),
                        false,
                        Some(NativeRowAction::CancelUpdateDownload),
                    )
                }
                UpdateSnapshot::Verifying { version } => {
                    let next_ver = dland_core::version::format_display_version(version);
                    NativeRowDesc::simple(
                        if zh {
                            format!("正在校验 {next_ver}")
                        } else {
                            format!("Verifying {next_ver}")
                        },
                        t(
                            "正在校验文件大小、PE 文件头与 SHA-256 完整性...",
                            "Verifying file size, PE header & SHA-256 integrity...",
                        ),
                        Some(t("校验中...", "Verifying...")),
                        true,
                        None,
                    )
                }
                UpdateSnapshot::ReadyToInstall { version, .. } => {
                    let next_ver = dland_core::version::format_display_version(version);
                    NativeRowDesc::simple(
                        if zh {
                            format!("{next_ver} 已就绪")
                        } else {
                            format!("{next_ver} Ready to Install")
                        },
                        t(
                            "已完成完整性校验，点击安装并自动重启 DLAND",
                            "Integrity verified — click to install and restart DLAND",
                        ),
                        Some(t("安装并重启", "Install & Restart")),
                        true,
                        Some(NativeRowAction::StartOrApplyUpdate),
                    )
                }
                UpdateSnapshot::Installing { version } => {
                    let next_ver = dland_core::version::format_display_version(version);
                    NativeRowDesc::simple(
                        if zh {
                            format!("正在更新至 {next_ver}")
                        } else {
                            format!("Updating to {next_ver}")
                        },
                        t(
                            "正在启动更新流程并退出当前进程...",
                            "Launching updater and exiting current process...",
                        ),
                        Some(t("安装中...", "Installing...")),
                        true,
                        None,
                    )
                }
                UpdateSnapshot::Error { message, .. } => NativeRowDesc {
                    title: t("更新失败", "Update Failed"),
                    subtitle: message.clone(),
                    value_pill: Some(t("重试", "Retry")),
                    is_accent: true,
                    action: Some(NativeRowAction::StartOrApplyUpdate),
                    secondary_pill: Some((
                        t("发布页", "Releases"),
                        NativeRowAction::OpenReleasePage,
                    )),
                    tertiary_pill: None,
                },
            };
            rows.push(update_row);

            if let UpdateSnapshot::Available { release_notes, .. } = update_state
                && !release_notes.is_empty()
            {
                rows.push(NativeRowDesc::simple(
                    t("更新说明摘要", "Release Notes"),
                    release_notes.clone(),
                    None,
                    false,
                    None,
                ));
            }

            rows.push(NativeRowDesc::simple(
                t("DLAND 原生架构", "DLAND Native Architecture"),
                "Rust + Win32 + D3D11 + Direct2D 1.1 + DirectComposition",
                Some(cur_ver),
                true,
                None,
            ));
            rows.push(NativeRowDesc::simple(
                t("按需设置中心（方案 B）", "On-Demand Settings (Option B)"),
                t(
                    "关闭本窗口立即释放全部宿主与 WebView2 内存 (0 MB)",
                    "Closing this window releases all WebView2 memory (0 MB)",
                ),
                Some(t("已启用", "Active")),
                false,
                None,
            ));
            rows.push(NativeRowDesc::simple(
                t("隐私与精简承诺", "Privacy & Scope"),
                t(
                    "在线歌词/天气默认关闭；剪贴板 DPAPI 加密；AGY 纯本地只读无 PII；无 AirPods/彩窗/SEP",
                    "Online lyrics/weather off; DPAPI shelf; AGY local zero-PII; no AirPods/Rrharil/SEP",
                ),
                None,
                false,
                None,
            ));
            rows
        }
    }
}

/// Computes the exact DIP layout and hit-target list for a native Settings window frame.
pub fn compute_native_layout(
    width: f32,
    height: f32,
    tab: SettingsTab,
    rows: Vec<NativeRowDesc>,
) -> NativeLayout {
    let w = width.max(1.0);
    let h = height.max(1.0);
    let mut hit_rows = Vec::new();
    let mut region_edit_rect_dip = None;

    // Sidebar tabs
    let mut sidebar_tabs = Vec::with_capacity(SettingsTab::ALL.len());
    for (i, &t) in SettingsTab::ALL.iter().enumerate() {
        let y = 84.0 + i as f32 * 40.0;
        let rect = RectF::new(12.0, y, SIDEBAR_W - 12.0, y + 34.0);
        sidebar_tabs.push((t, rect));
        hit_rows.push(HitRow {
            rect,
            action: NativeRowAction::SelectTab(t),
        });
    }

    // Main heading + reset button
    let content_l = SIDEBAR_W + 24.0;
    let content_r = (w - 24.0).max(content_l + 120.0);

    let reset_rect = if tab != SettingsTab::About {
        let rect = RectF::new(content_r - 92.0, 22.0, content_r, 48.0);
        hit_rows.push(HitRow {
            rect,
            action: NativeRowAction::ResetCurrentSection,
        });
        Some(rect)
    } else {
        None
    };

    // Rows card — adapt row height so tabs with up to 14 rows fit cleanly without clipping.
    let card_top = 62.0f32;
    let max_card_h = (h - card_top - 42.0).max(120.0);
    let row_count = rows.len().max(1) as f32;
    let row_h = ((max_card_h - 8.0) / row_count).clamp(34.0, 54.0);
    let card_bot = (card_top + rows.len() as f32 * row_h + 8.0).min(h - 40.0);
    let card_rect = RectF::new(content_l, card_top, content_r, card_bot);

    let mut layout_rows = Vec::with_capacity(rows.len());
    for (i, row) in rows.into_iter().enumerate() {
        let y = card_top + 4.0 + i as f32 * row_h;
        if y + row_h > card_bot + 2.0 {
            break;
        }
        let divider_y = (i > 0).then_some(y);

        let pill_v_pad = ((row_h - 24.0) * 0.5).max(3.0);
        let mut right_edge = content_r - 14.0;
        let pill_rect = RectF::new(
            right_edge - 130.0,
            y + pill_v_pad,
            right_edge,
            y + row_h - pill_v_pad,
        );
        let value_pill_rect = if row.value_pill.is_some() {
            right_edge = pill_rect.left - 8.0;
            Some(pill_rect)
        } else {
            None
        };

        // Secondary & tertiary action pills are pushed BEFORE the full row hit target so
        // hit_test() resolves specific pill buttons first.
        let secondary_pill_rect = if let Some((_, ref sec_act)) = row.secondary_pill {
            let sec_rect = RectF::new(
                right_edge - 62.0,
                y + pill_v_pad,
                right_edge,
                y + row_h - pill_v_pad,
            );
            right_edge = sec_rect.left - 6.0;
            hit_rows.push(HitRow {
                rect: sec_rect,
                action: sec_act.clone(),
            });
            Some(sec_rect)
        } else {
            None
        };

        let tertiary_pill_rect = if let Some((_, ref ter_act)) = row.tertiary_pill {
            let ter_rect = RectF::new(
                right_edge - 62.0,
                y + pill_v_pad,
                right_edge,
                y + row_h - pill_v_pad,
            );
            right_edge = ter_rect.left - 6.0;
            hit_rows.push(HitRow {
                rect: ter_rect,
                action: ter_act.clone(),
            });
            Some(ter_rect)
        } else {
            None
        };

        let text_right = (right_edge - 6.0).max(content_l + 80.0);
        let title_h = (row_h * 0.48).clamp(18.0, 24.0);
        let title_rect = RectF::new(content_l + 16.0, y + 4.0, text_right, y + 4.0 + title_h);
        let subtitle_rect = RectF::new(
            content_l + 16.0,
            y + title_h + 2.0,
            text_right,
            y + row_h - 3.0,
        );
        let row_rect = RectF::new(content_l, y, content_r, y + row_h);

        if let Some(ref act) = row.action {
            if matches!(act, NativeRowAction::EditWeatherRegion) {
                region_edit_rect_dip = Some(RectF::new(
                    (pill_rect.left - 44.0).max(content_l + 200.0),
                    pill_rect.top,
                    pill_rect.right,
                    pill_rect.bottom,
                ));
            }
            hit_rows.push(HitRow {
                rect: row_rect,
                action: act.clone(),
            });
        }

        layout_rows.push(LayoutRow {
            desc: row,
            row_rect,
            divider_y,
            title_rect,
            subtitle_rect,
            value_pill_rect,
            secondary_pill_rect,
            tertiary_pill_rect,
        });
    }

    NativeLayout {
        width: w,
        height: h,
        content_l,
        content_r,
        sidebar_tabs,
        reset_rect,
        card_rect,
        rows: layout_rows,
        hit_rows,
        region_edit_rect_dip,
    }
}

/// Returns `true` when `vk` is a Shift, Control, Alt, or Windows modifier key.
pub fn is_modifier_vk(vk: u32) -> bool {
    matches!(
        vk,
        VK_CONTROL
            | VK_LCONTROL
            | VK_RCONTROL
            | VK_MENU
            | VK_LMENU
            | VK_RMENU
            | VK_SHIFT
            | VK_LSHIFT
            | VK_RSHIFT
            | VK_LWIN
            | VK_RWIN
    )
}

/// Maps a Win32 virtual-key code to its canonical DLAND hotkey token name.
pub fn vk_to_hotkey_name(vk: u32) -> Option<String> {
    if (0x41..=0x5A).contains(&vk) {
        return Some((vk as u8 as char).to_string());
    }
    if (0x30..=0x39).contains(&vk) {
        return Some((vk as u8 as char).to_string());
    }
    if (0x70..=0x87).contains(&vk) {
        return Some(format!("F{}", vk - 0x70 + 1));
    }
    let name = match vk {
        VK_SNAPSHOT => "PrintScreen",
        VK_SPACE => "Space",
        VK_TAB => "Tab",
        VK_RETURN => "Enter",
        VK_BACK => "Backspace",
        VK_INSERT => "Insert",
        VK_DELETE => "Delete",
        VK_HOME => "Home",
        VK_END => "End",
        VK_PRIOR => "PageUp",
        VK_NEXT => "PageDown",
        VK_UP => "Up",
        VK_DOWN => "Down",
        VK_LEFT => "Left",
        VK_RIGHT => "Right",
        VK_OEM_3 => "`",
        VK_OEM_MINUS => "-",
        VK_OEM_PLUS => "=",
        VK_OEM_4 => "[",
        VK_OEM_6 => "]",
        VK_OEM_5 => "\\",
        VK_OEM_1 => ";",
        VK_OEM_7 => "'",
        VK_OEM_COMMA => ",",
        VK_OEM_PERIOD => ".",
        VK_OEM_2 => "/",
        _ => return None,
    };
    Some(name.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{SETTINGS_HTML, SettingsSideEffect, handle_rpc_with_effects};

    /// Helper that executes all `NativeHostCommand::Rpc` items against `config` / `autostart`
    /// and collects all resulting `SettingsSideEffect`s.
    fn apply_commands(
        cmds: &[NativeHostCommand],
        cfg: &mut AppConfig,
        autostart: &mut bool,
    ) -> Vec<SettingsSideEffect> {
        let mut all_effects = Vec::new();
        for cmd in cmds {
            if let NativeHostCommand::Rpc(req) = cmd {
                let raw = serde_json::to_string(req).expect("serialize rpc request");
                let (resp, fx) =
                    handle_rpc_with_effects(&raw, cfg, autostart, dland_core::version::APP_VERSION)
                        .expect("handle rpc");
                assert!(
                    !resp.contains(r#""kind":"error""#),
                    "unexpected RPC error for {req:?}: {resp}"
                );
                all_effects.extend(fx);
            }
        }
        all_effects
    }

    #[test]
    fn all_tabs_build_non_empty_rows_in_zh_and_en() {
        let mut cfg = AppConfig {
            weather_region: Some("Shanghai".into()),
            ..Default::default()
        };
        for lang in [UiLanguage::Zh, UiLanguage::En] {
            cfg.language = lang;
            for &tab in &SettingsTab::ALL {
                assert!(!tab.title(lang).is_empty());
                let rows = build_tab_rows(
                    tab,
                    &cfg,
                    true,
                    dland_core::version::APP_VERSION,
                    None,
                    false,
                    ModifierState::default(),
                );
                assert!(
                    !rows.is_empty(),
                    "tab {tab:?} produced no rows for language {lang:?}"
                );
                for row in &rows {
                    assert!(!row.title.is_empty());
                    assert!(!row.subtitle.is_empty());
                }
            }
        }

        // Verify live modifier preview pill when recording a hotkey.
        let mut state = NativeUiState::new();
        state.active_tab = SettingsTab::Hotkeys;
        state.recording_hotkey = Some(HotkeyKind::Screenshot);
        let mods = ModifierState::new(true, true, false, false);
        let rows = state.build_tab_rows(&cfg, false, dland_core::version::APP_VERSION, mods);
        let shot_row = rows
            .iter()
            .find(|r| r.action == Some(NativeRowAction::RecordHotkey(HotkeyKind::Screenshot)))
            .expect("Screenshot hotkey row");
        assert!(shot_row.is_accent);
        assert_eq!(shot_row.value_pill.as_deref(), Some("Ctrl+Alt+..."));

        // Empty modifiers shows prompt text in both languages.
        for (lang, expected) in [
            (UiLanguage::Zh, "按键中 (Esc 取消)"),
            (UiLanguage::En, "Press keys (Esc)"),
        ] {
            cfg.language = lang;
            let rows = state.build_tab_rows(
                &cfg,
                false,
                dland_core::version::APP_VERSION,
                ModifierState::default(),
            );
            let shot_row = rows
                .iter()
                .find(|r| r.action == Some(NativeRowAction::RecordHotkey(HotkeyKind::Screenshot)))
                .unwrap();
            assert_eq!(shot_row.value_pill.as_deref(), Some(expected));
        }
    }

    #[test]
    fn layout_hit_target_ordering_prioritizes_secondary_and_tertiary_pills() {
        let cfg = AppConfig::default();
        let mut ui = NativeUiState::new();
        ui.active_tab = SettingsTab::Hotkeys;

        let layout = ui.compute_layout(
            900.0,
            640.0,
            &cfg,
            false,
            dland_core::version::APP_VERSION,
            ModifierState::default(),
        );
        assert_eq!(layout.sidebar_tabs.len(), 6);
        assert!(layout.reset_rect.is_some());
        assert_eq!(layout.rows.len(), HotkeyKind::ALL.len());

        // First hotkey row (Expand) has a default binding, so it must expose secondary (Verify)
        // and tertiary (Clear) pills whose centers resolve to their specific actions rather than
        // the underlying full-row RecordHotkey action.
        let first = &layout.rows[0];
        let sec_rect = first.secondary_pill_rect.expect("Verify pill rect");
        let ter_rect = first.tertiary_pill_rect.expect("Clear pill rect");
        let (sx, sy) = sec_rect.center();
        let (tx, ty) = ter_rect.center();
        assert_eq!(
            ui.hit_test(sx, sy),
            Some(NativeRowAction::VerifyHotkey(HotkeyKind::Expand))
        );
        assert_eq!(
            ui.hit_test(tx, ty),
            Some(NativeRowAction::ClearHotkey(HotkeyKind::Expand))
        );
        // Clicking the left title region of the same row resolves to RecordHotkey.
        let (lx, ly) = first.title_rect.center();
        assert_eq!(
            ui.hit_test(lx, ly),
            Some(NativeRowAction::RecordHotkey(HotkeyKind::Expand))
        );

        // Reset button resolves to ResetCurrentSection.
        let (rx, ry) = layout.reset_rect.unwrap().center();
        assert_eq!(
            ui.hit_test(rx, ry),
            Some(NativeRowAction::ResetCurrentSection)
        );

        // Sidebar tab 5 (About) resolves to SelectTab(About), and About has no reset button.
        let (ab_x, ab_y) = layout.sidebar_tabs[5].1.center();
        assert_eq!(
            ui.hit_test(ab_x, ab_y),
            Some(NativeRowAction::SelectTab(SettingsTab::About))
        );
        let cmds = ui.handle_click(ab_x, ab_y, &cfg, false);
        assert_eq!(ui.active_tab, SettingsTab::About);
        assert_eq!(cmds, vec![NativeHostCommand::Repaint]);

        let about_layout = ui.compute_layout(
            900.0,
            640.0,
            &cfg,
            false,
            dland_core::version::APP_VERSION,
            ModifierState::default(),
        );
        assert!(about_layout.reset_rect.is_none());

        // ShelfWeather tab computes region_edit_rect_dip.
        ui.active_tab = SettingsTab::ShelfWeather;
        let sw_layout = ui.compute_layout(
            900.0,
            640.0,
            &cfg,
            false,
            dland_core::version::APP_VERSION,
            ModifierState::default(),
        );
        assert!(sw_layout.region_edit_rect_dip.is_some());
        assert_eq!(ui.region_edit_rect_dip, sw_layout.region_edit_rect_dip);

        // Clicking outside any hit target cancels active hotkey recording.
        ui.recording_hotkey = Some(HotkeyKind::Expand);
        let miss_cmds = ui.handle_click(1.0, 1.0, &cfg, false);
        assert!(ui.recording_hotkey.is_none());
        assert_eq!(
            miss_cmds,
            vec![
                NativeHostCommand::Rpc(SettingsRpcRequest::SetHotkeyRecording { active: false }),
                NativeHostCommand::Repaint,
            ]
        );
    }

    #[test]
    fn all_native_row_actions_execute_expected_state_transitions() {
        let mut cfg = AppConfig::default();
        let mut autostart = false;
        let mut ui = NativeUiState::new();

        // SelectTab
        let cmds = ui.handle_action(
            NativeRowAction::SelectTab(SettingsTab::Appearance),
            &cfg,
            autostart,
        );
        assert_eq!(ui.active_tab, SettingsTab::Appearance);
        assert!(cmds.contains(&NativeHostCommand::Repaint));

        // CycleLanguage (Zh -> En -> Zh)
        let cmds = ui.handle_action(NativeRowAction::CycleLanguage, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.language, UiLanguage::En);
        let cmds = ui.handle_action(NativeRowAction::CycleLanguage, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.language, UiLanguage::Zh);

        // CycleTheme (Auto -> Dark -> Light -> Auto)
        for expected in [
            SurfaceThemeMode::Dark,
            SurfaceThemeMode::Light,
            SurfaceThemeMode::Auto,
        ] {
            let cmds = ui.handle_action(NativeRowAction::CycleTheme, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert_eq!(cfg.surface_theme, expected);
        }

        // CycleScale (Standard -> Large -> Compact -> Standard)
        for expected in [
            IslandScalePreset::Large,
            IslandScalePreset::Compact,
            IslandScalePreset::Standard,
        ] {
            let cmds = ui.handle_action(NativeRowAction::CycleScale, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert_eq!(cfg.island_scale, expected);
        }

        // CycleMonitor (Primary -> FollowCursor -> Specific -> Primary)
        for expected in [
            MonitorTargetMode::FollowCursor,
            MonitorTargetMode::Specific,
            MonitorTargetMode::Primary,
        ] {
            let cmds = ui.handle_action(NativeRowAction::CycleMonitor, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert_eq!(cfg.monitor_target, expected);
        }

        // CycleFullscreen (AutoHide -> GamesOnly -> AlwaysShow -> AutoHide)
        for expected in [
            FullscreenBehavior::GamesOnly,
            FullscreenBehavior::AlwaysShow,
            FullscreenBehavior::AutoHide,
        ] {
            let cmds = ui.handle_action(NativeRowAction::CycleFullscreen, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert_eq!(cfg.fullscreen_behavior, expected);
        }

        // Appearance toggles + autostart
        let cmds = ui.handle_action(NativeRowAction::ToggleHoverExpand, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(cfg.hover_auto_expand);

        let cmds = ui.handle_action(NativeRowAction::ToggleDotMode, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(cfg.dot_mode);

        let cmds = ui.handle_action(NativeRowAction::ToggleAutoStart, &cfg, autostart);
        let fx = apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(autostart);
        assert_eq!(fx, vec![SettingsSideEffect::SetAutoStart(true)]);

        // Screenshot actions
        for expected in [
            ScreenshotFormat::Jpeg,
            ScreenshotFormat::WebP,
            ScreenshotFormat::Png,
        ] {
            let cmds = ui.handle_action(NativeRowAction::CycleShotFormat, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert_eq!(cfg.screenshot.format, expected);
        }

        let cmds = ui.handle_action(NativeRowAction::ToggleShotAutoCopy, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(!cfg.screenshot.auto_copy_on_finish);

        // StepDelayedSeconds: 3 -> 4, 30 -> 1, 1 -> 30
        let cmds = ui.handle_action(NativeRowAction::StepDelayedSeconds(1), &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.screenshot.delayed_seconds, 4);
        cfg.screenshot.delayed_seconds = 30;
        let cmds = ui.handle_action(NativeRowAction::StepDelayedSeconds(1), &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.screenshot.delayed_seconds, 1);
        let cmds = ui.handle_action(NativeRowAction::StepDelayedSeconds(-1), &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.screenshot.delayed_seconds, 30);

        let cmds = ui.handle_action(NativeRowAction::ToggleShotBeautify, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(cfg.screenshot.beautify_default);

        let cmds = ui.handle_action(NativeRowAction::ToggleShotPrivacyRedact, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(cfg.screenshot.privacy_auto_redact);

        let cmds = ui.handle_action(NativeRowAction::ToggleShotIncludeIsland, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(cfg.screenshot.include_island);

        let cmds = ui.handle_action(NativeRowAction::TriggerScreenshot, &cfg, autostart);
        let fx = apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(fx, vec![SettingsSideEffect::TriggerScreenshot]);

        // Hotkey actions (Record, Verify, Clear)
        let cmds = ui.handle_action(
            NativeRowAction::RecordHotkey(HotkeyKind::Screenshot),
            &cfg,
            autostart,
        );
        let fx = apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(ui.recording_hotkey, Some(HotkeyKind::Screenshot));
        assert_eq!(fx, vec![SettingsSideEffect::SuspendHotkeys(true)]);

        // Clicking the same hotkey row again cancels recording.
        let cmds = ui.handle_action(
            NativeRowAction::RecordHotkey(HotkeyKind::Screenshot),
            &cfg,
            autostart,
        );
        let fx = apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(ui.recording_hotkey.is_none());
        assert_eq!(fx, vec![SettingsSideEffect::SuspendHotkeys(false)]);

        let cmds = ui.handle_action(
            NativeRowAction::VerifyHotkey(HotkeyKind::Screenshot),
            &cfg,
            autostart,
        );
        let fx = apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(
            fx,
            vec![SettingsSideEffect::VerifyHotkey(HotkeyKind::Screenshot)]
        );
        assert!(
            cmds.iter()
                .any(|c| matches!(c, NativeHostCommand::SetToast(_)))
        );

        let cmds = ui.handle_action(
            NativeRowAction::ClearHotkey(HotkeyKind::Screenshot),
            &cfg,
            autostart,
        );
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.get_hotkey(HotkeyKind::Screenshot), None);

        // Media & Lyrics actions
        type ConfigCheck = fn(&AppConfig) -> bool;
        let media_toggles: [(NativeRowAction, ConfigCheck); 6] = [
            (NativeRowAction::ToggleMediaEnabled, |c| !c.media_enabled),
            (NativeRowAction::TogglePulseEnabled, |c| !c.pulse_enabled),
            (NativeRowAction::ToggleIgnoreBrowser, |c| {
                c.ignore_browser_media
            }),
            (NativeRowAction::ToggleLyricsEnabled, |c| c.lyrics_enabled),
            (NativeRowAction::ToggleLyricsAmll, |c| {
                !c.lyrics_use_amll_ttml
            }),
            (NativeRowAction::ToggleLyricsLrclib, |c| {
                !c.lyrics_use_lrclib
            }),
        ];
        for (act, check) in media_toggles {
            let cmds = ui.handle_action(act, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert!(check(&cfg));
        }

        for expected in [
            LyricTranslationMode::TranslationOnly,
            LyricTranslationMode::OriginalOnly,
            LyricTranslationMode::Both,
        ] {
            let cmds = ui.handle_action(NativeRowAction::CycleLyricTranslation, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert_eq!(cfg.lyric_translation, expected);
        }

        // Lyric offsets: step 20 and wrap -1000..=1000
        let cmds = ui.handle_action(NativeRowAction::StepLyricOffset(20), &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.lyric_offset_ms, 20);
        cfg.lyric_offset_ms = 1000;
        let cmds = ui.handle_action(NativeRowAction::StepLyricOffset(20), &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.lyric_offset_ms, -1000);
        let cmds = ui.handle_action(NativeRowAction::StepLyricOffset(-20), &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.lyric_offset_ms, 1000);

        let cmds = ui.handle_action(NativeRowAction::StepHeadphoneOffset(-20), &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.lyric_offset_headphone_ms, -20);
        cfg.lyric_offset_headphone_ms = -1000;
        let cmds = ui.handle_action(NativeRowAction::StepHeadphoneOffset(-20), &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.lyric_offset_headphone_ms, 1000);

        // Shelf, Weather, and AGY actions
        let cmds = ui.handle_action(NativeRowAction::ToggleShelfEnabled, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(!cfg.shelf_enabled);

        cfg.clipboard_retention = ClipboardRetentionMode::OneHour;
        for expected in [
            ClipboardRetentionMode::FiveHours,
            ClipboardRetentionMode::TwelveHours,
            ClipboardRetentionMode::OneDay,
            ClipboardRetentionMode::SevenDays,
            ClipboardRetentionMode::Never,
            ClipboardRetentionMode::Custom,
            ClipboardRetentionMode::OneHour,
        ] {
            let cmds = ui.handle_action(NativeRowAction::CycleClipboardRetention, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert_eq!(cfg.clipboard_retention, expected);
        }

        cfg.files_retention = FilesRetentionMode::OneHour;
        for expected in [
            FilesRetentionMode::FiveHours,
            FilesRetentionMode::TwelveHours,
            FilesRetentionMode::OneDay,
            FilesRetentionMode::ClearOnExit,
            FilesRetentionMode::Custom,
            FilesRetentionMode::OneHour,
        ] {
            let cmds = ui.handle_action(NativeRowAction::CycleFilesRetention, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert_eq!(cfg.files_retention, expected);
        }

        // RefreshWeather when disabled shows toast and sends no RPC.
        let cmds = ui.handle_action(NativeRowAction::RefreshWeather, &cfg, autostart);
        assert_eq!(cmds, vec![NativeHostCommand::Repaint]);
        assert!(ui.toast.is_some());

        let cmds = ui.handle_action(NativeRowAction::ToggleWeatherEnabled, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(cfg.weather_enabled);

        let cmds = ui.handle_action(NativeRowAction::RefreshWeather, &cfg, autostart);
        let fx = apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(fx, vec![SettingsSideEffect::RefreshWeather]);

        let cmds = ui.handle_action(NativeRowAction::EditWeatherRegion, &cfg, autostart);
        assert_eq!(cmds, vec![NativeHostCommand::OpenRegionEditor]);

        cfg.weather_region = Some("Tokyo".into());
        cfg.latitude = Some(35.68);
        cfg.longitude = Some(139.76);
        let cmds = ui.handle_action(NativeRowAction::ClearWeatherRegion, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(cfg.weather_region.is_none());
        assert!(cfg.latitude.is_none());
        assert!(cfg.longitude.is_none());

        // CycleAgyMonitor: None -> Some(true) -> Some(false) -> None
        for expected in [Some(true), Some(false), None] {
            let cmds = ui.handle_action(NativeRowAction::CycleAgyMonitor, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            assert_eq!(cfg.providers.get("agy_quota").copied(), expected);
        }

        // ResetAgySection emits ResetSection { section: "agy" } and clears AGY prefs.
        cfg.providers.insert("agy_quota".into(), true);
        cfg.agy_account_aliases
            .insert("acct1".into(), "Work".into());
        cfg.hidden_agy_account_keys.push("acct2".into());
        let cmds = ui.handle_action(NativeRowAction::ResetAgySection, &cfg, autostart);
        assert!(
            cmds.contains(&NativeHostCommand::Rpc(SettingsRpcRequest::ResetSection {
                section: "agy".to_string(),
            }))
        );
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(!cfg.providers.contains_key("agy_quota"));
        assert!(cfg.agy_account_aliases.is_empty());
        assert!(cfg.hidden_agy_account_keys.is_empty());

        // ResetCurrentSection on Appearance resets appearance fields.
        ui.active_tab = SettingsTab::Appearance;
        let cmds = ui.handle_action(NativeRowAction::ResetCurrentSection, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(!cfg.dot_mode);
        assert!(!cfg.hover_auto_expand);

        // ResetCurrentSection on About is a no-op.
        ui.active_tab = SettingsTab::About;
        let cmds = ui.handle_action(NativeRowAction::ResetCurrentSection, &cfg, autostart);
        assert!(cmds.is_empty());
    }

    #[test]
    fn hotkey_recording_cancel_clear_invalid_and_commit_flows() {
        let mut cfg = AppConfig::default();
        let mut autostart = false;
        let mut ui = NativeUiState::new();

        // When not recording, keydown is not handled.
        let (handled, cmds) = ui.handle_keydown(0x41, ModifierState::default(), false, &cfg);
        assert!(!handled);
        assert!(cmds.is_empty());

        // 1. Cancel with Escape (including syskey flag propagation).
        ui.recording_hotkey = Some(HotkeyKind::Expand);
        let (handled, cmds) = ui.handle_keydown(VK_ESCAPE, ModifierState::default(), true, &cfg);
        assert!(handled);
        assert!(ui.recording_hotkey.is_none());
        assert!(ui.suppress_syskeyup);
        assert!(cmds.contains(&NativeHostCommand::Rpc(
            SettingsRpcRequest::SetHotkeyRecording { active: false }
        )));
        assert!(ui.toast.as_deref().unwrap_or_default().contains("取消"));

        // 2. Clear with Backspace (no modifiers).
        ui.recording_hotkey = Some(HotkeyKind::Expand);
        let (handled, cmds) = ui.handle_keydown(VK_BACK, ModifierState::default(), false, &cfg);
        assert!(handled);
        assert!(ui.recording_hotkey.is_none());
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.get_hotkey(HotkeyKind::Expand), None);

        // Clear with Delete (no modifiers).
        ui.recording_hotkey = Some(HotkeyKind::Screenshot);
        let (handled, cmds) = ui.handle_keydown(VK_DELETE, ModifierState::default(), false, &cfg);
        assert!(handled);
        assert!(ui.recording_hotkey.is_none());
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.get_hotkey(HotkeyKind::Screenshot), None);

        // 3. Modifier-only press keeps recording active and requests repaint.
        ui.recording_hotkey = Some(HotkeyKind::Screenshot);
        let (handled, cmds) = ui.handle_keydown(
            VK_CONTROL,
            ModifierState::new(true, false, false, false),
            false,
            &cfg,
        );
        assert!(handled);
        assert_eq!(ui.recording_hotkey, Some(HotkeyKind::Screenshot));
        assert_eq!(cmds, vec![NativeHostCommand::Repaint]);

        // Unknown VK keeps recording active without emitting RPC.
        let (handled, cmds) = ui.handle_keydown(0xFF, ModifierState::default(), false, &cfg);
        assert!(handled);
        assert_eq!(ui.recording_hotkey, Some(HotkeyKind::Screenshot));
        assert!(cmds.is_empty());

        // 4. Invalid bare letter 'A' keeps recording active with toast in Zh and En.
        for (lang, expected_substr) in [
            (UiLanguage::Zh, "无效快捷键 A"),
            (UiLanguage::En, "Invalid hotkey A"),
        ] {
            cfg.language = lang;
            let (handled, cmds) = ui.handle_keydown(0x41, ModifierState::default(), false, &cfg);
            assert!(handled);
            assert_eq!(ui.recording_hotkey, Some(HotkeyKind::Screenshot));
            assert_eq!(cmds, vec![NativeHostCommand::Repaint]);
            assert!(
                ui.toast
                    .as_deref()
                    .unwrap_or_default()
                    .contains(expected_substr),
                "unexpected toast: {:?}",
                ui.toast
            );
        }

        // 5. Valid combo (Ctrl+Alt+S) commits, stops recording, and suppresses syskeyup.
        ui.suppress_syskeyup = false;
        let (handled, cmds) = ui.handle_keydown(
            0x53, // 'S'
            ModifierState::new(true, true, false, false),
            true,
            &cfg,
        );
        assert!(handled);
        assert!(ui.recording_hotkey.is_none());
        assert!(ui.suppress_syskeyup);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.get_hotkey(HotkeyKind::Screenshot), Some("Ctrl+Alt+S"));

        // 6. Bare PrintScreen & F10 are valid without modifiers.
        ui.recording_hotkey = Some(HotkeyKind::Dot);
        let (handled, cmds) = ui.handle_keydown(VK_SNAPSHOT, ModifierState::default(), false, &cfg);
        assert!(handled);
        assert!(ui.recording_hotkey.is_none());
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.get_hotkey(HotkeyKind::Dot), Some("PrintScreen"));

        ui.suppress_syskeyup = false;
        ui.recording_hotkey = Some(HotkeyKind::Hide);
        let (handled, cmds) = ui.handle_keydown(VK_F10, ModifierState::default(), false, &cfg);
        assert!(handled);
        assert!(ui.recording_hotkey.is_none());
        assert!(ui.suppress_syskeyup);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.get_hotkey(HotkeyKind::Hide), Some("F10"));
    }

    #[test]
    fn vk_helpers_cover_modifiers_alphanumerics_function_keys_and_oem_keys() {
        for vk in [
            VK_CONTROL,
            VK_LCONTROL,
            VK_RCONTROL,
            VK_MENU,
            VK_LMENU,
            VK_RMENU,
            VK_SHIFT,
            VK_LSHIFT,
            VK_RSHIFT,
            VK_LWIN,
            VK_RWIN,
        ] {
            assert!(is_modifier_vk(vk), "expected 0x{vk:X} to be a modifier");
        }
        assert!(!is_modifier_vk(0x41));
        assert_eq!(vk_to_hotkey_name(0x41).as_deref(), Some("A"));
        assert_eq!(vk_to_hotkey_name(0x39).as_deref(), Some("9"));
        assert_eq!(vk_to_hotkey_name(0x70).as_deref(), Some("F1"));
        assert_eq!(vk_to_hotkey_name(0x87).as_deref(), Some("F24"));
        assert_eq!(vk_to_hotkey_name(VK_SPACE).as_deref(), Some("Space"));
        assert_eq!(vk_to_hotkey_name(VK_OEM_3).as_deref(), Some("`"));
        assert_eq!(vk_to_hotkey_name(VK_OEM_2).as_deref(), Some("/"));
        assert_eq!(vk_to_hotkey_name(0x00), None);
    }

    #[test]
    fn native_ui_matches_settings_html_for_all_five_parity_controls() {
        let mut cfg = AppConfig::default();
        let mut autostart = false;
        let mut ui = NativeUiState::new();

        // 1. Delayed screenshot countdown (1..=30) matches shot_DelayedSeconds.
        assert!(SETTINGS_HTML.contains(r#"id="shot_DelayedSeconds""#));
        assert!(SETTINGS_HTML.contains(r#"min="1" max="30""#));
        let shot_rows = build_tab_rows(
            SettingsTab::Screenshot,
            &cfg,
            autostart,
            dland_core::version::APP_VERSION,
            None,
            false,
            ModifierState::default(),
        );
        assert!(
            shot_rows
                .iter()
                .any(|r| r.action == Some(NativeRowAction::StepDelayedSeconds(1))),
            "Screenshot tab must expose StepDelayedSeconds control"
        );
        assert_eq!(
            step_delayed_seconds(MIN_DELAYED_SECONDS, -1),
            MAX_DELAYED_SECONDS
        );
        assert_eq!(
            step_delayed_seconds(MAX_DELAYED_SECONDS, 1),
            MIN_DELAYED_SECONDS
        );

        // 2. MonitorTargetMode::Specific matches cfg_MonitorTarget options.
        for opt in [
            r#"<option value="Primary">"#,
            r#"<option value="FollowCursor">"#,
            r#"<option value="Specific">"#,
        ] {
            assert!(SETTINGS_HTML.contains(opt), "missing monitor option {opt}");
        }
        let mut seen_monitors = Vec::new();
        for _ in 0..3 {
            let cmds = ui.handle_action(NativeRowAction::CycleMonitor, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            seen_monitors.push(cfg.monitor_target);
        }
        assert!(seen_monitors.contains(&MonitorTargetMode::Primary));
        assert!(seen_monitors.contains(&MonitorTargetMode::FollowCursor));
        assert!(seen_monitors.contains(&MonitorTargetMode::Specific));

        // 3. Lyric offsets (-1000..=1000 step 20) match cfg_LyricOffsetMs & cfg_LyricOffsetHeadphoneMs.
        assert!(SETTINGS_HTML.contains(r#"id="cfg_LyricOffsetMs""#));
        assert!(SETTINGS_HTML.contains(r#"id="cfg_LyricOffsetHeadphoneMs""#));
        assert_eq!(
            SETTINGS_HTML
                .matches(r#"min="-1000" max="1000" step="20""#)
                .count(),
            2
        );
        let lyric_rows = build_tab_rows(
            SettingsTab::Lyrics,
            &cfg,
            autostart,
            dland_core::version::APP_VERSION,
            None,
            false,
            ModifierState::default(),
        );
        assert!(
            lyric_rows
                .iter()
                .any(|r| r.action == Some(NativeRowAction::StepLyricOffset(20)))
        );
        assert!(
            lyric_rows
                .iter()
                .any(|r| r.action == Some(NativeRowAction::StepHeadphoneOffset(20)))
        );
        assert_eq!(step_lyric_offset(1000, 20), -1000);
        assert_eq!(step_lyric_offset(-1000, -20), 1000);

        // 4. Custom retention modes match cfg_ClipboardRetention and cfg_FilesRetention.
        assert_eq!(
            SETTINGS_HTML.matches(r#"<option value="Custom">"#).count(),
            2
        );
        let mut seen_clip = Vec::new();
        for _ in 0..7 {
            let cmds = ui.handle_action(NativeRowAction::CycleClipboardRetention, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            seen_clip.push(cfg.clipboard_retention);
        }
        assert!(seen_clip.contains(&ClipboardRetentionMode::Custom));

        let mut seen_files = Vec::new();
        for _ in 0..6 {
            let cmds = ui.handle_action(NativeRowAction::CycleFilesRetention, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            seen_files.push(cfg.files_retention);
        }
        assert!(seen_files.contains(&FilesRetentionMode::Custom));

        // 5. AGY reset action in ShelfWeather matches resetSection('agy').
        assert!(SETTINGS_HTML.contains(r#"onclick="resetSection('agy')""#));
        let sw_rows = build_tab_rows(
            SettingsTab::ShelfWeather,
            &cfg,
            autostart,
            dland_core::version::APP_VERSION,
            None,
            false,
            ModifierState::default(),
        );
        assert!(
            sw_rows
                .iter()
                .any(|r| r.action == Some(NativeRowAction::ResetAgySection)),
            "ShelfWeather tab must expose ResetAgySection row"
        );

        // 6. Anchor, dual-axis offsets, DND, Focus Assist, and ToggleDnd hotkey parity.
        for id in [
            r#"id="cfg_IslandAnchor""#,
            r#"id="cfg_IslandOffsetXDip""#,
            r#"id="cfg_IslandOffsetYDip""#,
            r#"id="cfg_DndEnabled""#,
            r#"id="cfg_DndFollowFocusAssist""#,
            "'ToggleDnd'",
        ] {
            assert!(
                SETTINGS_HTML.contains(id),
                "missing settings.html control {id}"
            );
        }
        assert!(SETTINGS_HTML.contains(r#"min="-800" max="800" step="10""#));
        assert!(SETTINGS_HTML.contains(r#"min="0" max="200" step="4""#));

        for lang in [UiLanguage::Zh, UiLanguage::En] {
            cfg.language = lang;
            let app_rows = build_tab_rows(
                SettingsTab::Appearance,
                &cfg,
                autostart,
                dland_core::version::APP_VERSION,
                None,
                false,
                ModifierState::default(),
            );
            assert!(
                app_rows
                    .iter()
                    .any(|r| r.action == Some(NativeRowAction::CycleIslandAnchor))
            );
            assert!(app_rows.iter().any(|r| {
                r.action == Some(NativeRowAction::StepIslandOffsetX(ISLAND_OFFSET_X_STEP_DIP))
            }));
            assert!(app_rows.iter().any(|r| {
                r.action == Some(NativeRowAction::StepIslandOffsetY(ISLAND_OFFSET_Y_STEP_DIP))
            }));
            assert!(
                app_rows
                    .iter()
                    .any(|r| r.action == Some(NativeRowAction::ToggleDndEnabled))
            );
            assert!(
                app_rows
                    .iter()
                    .any(|r| r.action == Some(NativeRowAction::ToggleDndFollowFocusAssist))
            );
            assert!(!hotkey_kind_title(HotkeyKind::ToggleDnd, lang).is_empty());
        }

        // Cycle anchor through Left/Center/Right and verify offset step clamping & DND toggles.
        let mut seen_anchors = Vec::new();
        for _ in 0..3 {
            let cmds = ui.handle_action(NativeRowAction::CycleIslandAnchor, &cfg, autostart);
            apply_commands(&cmds, &mut cfg, &mut autostart);
            seen_anchors.push(cfg.island_anchor);
        }
        assert!(seen_anchors.contains(&IslandHorizontalAnchor::Left));
        assert!(seen_anchors.contains(&IslandHorizontalAnchor::Center));
        assert!(seen_anchors.contains(&IslandHorizontalAnchor::Right));

        let cmds = ui.handle_action(
            NativeRowAction::StepIslandOffsetX(ISLAND_OFFSET_X_STEP_DIP),
            &cfg,
            autostart,
        );
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.island_offset_x_dip, 10);
        assert_eq!(
            step_island_offset_x(MAX_ISLAND_OFFSET_X_DIP, 10),
            MAX_ISLAND_OFFSET_X_DIP
        );
        assert_eq!(
            step_island_offset_x(MIN_ISLAND_OFFSET_X_DIP, -10),
            MIN_ISLAND_OFFSET_X_DIP
        );

        let cmds = ui.handle_action(
            NativeRowAction::StepIslandOffsetY(ISLAND_OFFSET_Y_STEP_DIP),
            &cfg,
            autostart,
        );
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert_eq!(cfg.island_offset_y_dip, 4);
        assert_eq!(
            step_island_offset_y(MAX_ISLAND_OFFSET_Y_DIP, 4),
            MAX_ISLAND_OFFSET_Y_DIP
        );
        assert_eq!(
            step_island_offset_y(MIN_ISLAND_OFFSET_Y_DIP, -4),
            MIN_ISLAND_OFFSET_Y_DIP
        );

        let cmds = ui.handle_action(NativeRowAction::ToggleDndEnabled, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(cfg.dnd_enabled);
        let cmds = ui.handle_action(NativeRowAction::ToggleDndFollowFocusAssist, &cfg, autostart);
        apply_commands(&cmds, &mut cfg, &mut autostart);
        assert!(!cfg.dnd_follow_focus_assist);
    }

    #[test]
    fn about_tab_renders_all_update_states_and_executes_update_actions() {
        use dland_core::updater::{InstallKind, UpdateSnapshot};

        let mut ui = NativeUiState::new();
        ui.active_tab = SettingsTab::About;
        let mut cfg = AppConfig::default();
        let autostart = false;

        let states = vec![
            UpdateSnapshot::Idle,
            UpdateSnapshot::Checking,
            UpdateSnapshot::UpToDate {
                checked_at_unix_secs: 1_700_000_000,
            },
            UpdateSnapshot::Available {
                version: "0.4.0".into(),
                release_notes: "- Fast in-app updater".into(),
                release_url: "https://github.com/Lightofwang/Dland/releases/tag/v0.4.0".into(),
                asset_name: "DLAND-0.4.0-win-x64-setup.exe".into(),
                asset_size: 2_000_000,
                install_kind: InstallKind::Installer,
                has_checksum: true,
            },
            UpdateSnapshot::Downloading {
                version: "0.4.0".into(),
                downloaded_bytes: 500_000,
                total_bytes: 2_000_000,
            },
            UpdateSnapshot::Verifying {
                version: "0.4.0".into(),
            },
            UpdateSnapshot::ReadyToInstall {
                version: "0.4.0".into(),
                staged_path: r"C:\Temp\DLAND-0.4.0-win-x64-setup.exe".into(),
                install_kind: InstallKind::Installer,
                checksum_verified: true,
            },
            UpdateSnapshot::Installing {
                version: "0.4.0".into(),
            },
            UpdateSnapshot::Error {
                message: "network timeout".into(),
                can_retry: true,
                version: Some("0.4.0".into()),
                release_url: Some(
                    "https://github.com/Lightofwang/Dland/releases/tag/v0.4.0".into(),
                ),
            },
        ];

        for lang in [UiLanguage::Zh, UiLanguage::En] {
            cfg.language = lang;
            for snap in &states {
                let rows = build_tab_rows_with_update(
                    SettingsTab::About,
                    &cfg,
                    autostart,
                    "0.3.0",
                    None,
                    false,
                    ModifierState::default(),
                    snap,
                );
                assert!(
                    rows.iter()
                        .any(|r| r.action == Some(NativeRowAction::ToggleAutoCheckUpdates)),
                    "missing auto-check toggle for {snap:?}"
                );
                assert!(rows.len() >= 4);
            }
        }

        // Toggle auto_check_updates
        let cmds = ui.handle_action(NativeRowAction::ToggleAutoCheckUpdates, &cfg, autostart);
        let mut auto = autostart;
        apply_commands(&cmds, &mut cfg, &mut auto);
        assert!(!cfg.auto_check_updates);

        // CheckForUpdates
        let cmds = ui.handle_action(NativeRowAction::CheckForUpdates, &cfg, autostart);
        assert!(matches!(
            cmds.first(),
            Some(NativeHostCommand::Rpc(SettingsRpcRequest::CheckForUpdates))
        ));

        // Available -> StartOrApplyUpdate -> StartUpdateDownload
        ui.update_state = states[3].clone();
        let cmds = ui.handle_action(NativeRowAction::StartOrApplyUpdate, &cfg, autostart);
        assert!(matches!(
            cmds.first(),
            Some(NativeHostCommand::Rpc(
                SettingsRpcRequest::StartUpdateDownload
            ))
        ));

        // Available -> SkipUpdateVersion
        let cmds = ui.handle_action(NativeRowAction::SkipUpdateVersion, &cfg, autostart);
        assert!(matches!(
            cmds.first(),
            Some(NativeHostCommand::Rpc(
                SettingsRpcRequest::SkipUpdateVersion { version }
            )) if version == "0.4.0"
        ));

        // Available -> OpenReleasePage
        let cmds = ui.handle_action(NativeRowAction::OpenReleasePage, &cfg, autostart);
        assert!(matches!(
            cmds.first(),
            Some(NativeHostCommand::Rpc(
                SettingsRpcRequest::OpenReleasePage { .. }
            ))
        ));

        // Downloading -> CancelUpdateDownload
        ui.update_state = states[4].clone();
        let cmds = ui.handle_action(NativeRowAction::CancelUpdateDownload, &cfg, autostart);
        assert!(matches!(
            cmds.first(),
            Some(NativeHostCommand::Rpc(
                SettingsRpcRequest::CancelUpdateDownload
            ))
        ));

        // ReadyToInstall -> StartOrApplyUpdate -> ApplyUpdate
        ui.update_state = states[6].clone();
        let cmds = ui.handle_action(NativeRowAction::StartOrApplyUpdate, &cfg, autostart);
        assert!(matches!(
            cmds.first(),
            Some(NativeHostCommand::Rpc(SettingsRpcRequest::ApplyUpdate))
        ));

        // Error with version -> StartOrApplyUpdate -> StartUpdateDownload
        ui.update_state = states[8].clone();
        let cmds = ui.handle_action(NativeRowAction::StartOrApplyUpdate, &cfg, autostart);
        assert!(matches!(
            cmds.first(),
            Some(NativeHostCommand::Rpc(
                SettingsRpcRequest::StartUpdateDownload
            ))
        ));

        // Error without version -> StartOrApplyUpdate -> CheckForUpdates
        ui.update_state = UpdateSnapshot::Error {
            message: "check failed".into(),
            can_retry: true,
            version: None,
            release_url: None,
        };
        let cmds = ui.handle_action(NativeRowAction::StartOrApplyUpdate, &cfg, autostart);
        assert!(matches!(
            cmds.first(),
            Some(NativeHostCommand::Rpc(SettingsRpcRequest::CheckForUpdates))
        ));

        assert_eq!(SettingsTab::About.html_tab_id(), "about");
    }
}
