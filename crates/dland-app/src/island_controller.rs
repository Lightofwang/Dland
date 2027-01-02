//! Pure, cross-platform Dynamic Island UX state machine and deferred side-effect buffer.
//!
//! Owns all platform-neutral Dynamic Island state (`AppConfig`, `ActivityScheduler`,
//! `IslandAnimator`, `ExpandedPanel`, `ShelfStore`, visibility flags, countdown fields, and
//! provider snapshots) and executes deterministic state transitions with explicit timestamps
//! (`now_ms`, `now_unix_secs`, `now_unix_ms`) and zero Win32 handles, clock queries, or file I/O.
//!
//! All OS/Win32 side effects are accumulated into [`PendingActions`] and executed by
//! `IslandHost::execute_actions` on Windows.

#![cfg_attr(not(windows), allow(dead_code))]

use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::Arc;

use dland_capture::beautify::BeautifyPreset;
use dland_capture::{CaptureResult, ScreenshotOutcome};
use dland_core::activity::{ActivityPriority, ActivitySet, IslandActivity};
use dland_core::agy::{
    AgyAgentState, AgyContextCategoryKind, AgyContextTone, AgyQuotaTone, context_category_label,
    format_burn_rate, format_eta_short, format_recency, format_tokens, shorten_model_name,
};
use dland_core::annotation::{RectI32, Rgba};
use dland_core::config::{
    AppConfig, DEFAULT_SYSTEM_MONITOR_INTERVAL_MS, MAX_SYSTEM_MONITOR_INTERVAL_MS,
    MIN_SYSTEM_MONITOR_INTERVAL_MS, SurfaceThemeMode, SystemMonitorCapsuleMetric, UiLanguage,
};
use dland_core::contrast::{ContrastHysteresisState, DEFAULT_DEBOUNCE_SAMPLES};
use dland_core::hotkey::HotkeyKind;
use dland_core::i18n::system_monitor_label;
use dland_core::island_state::{
    DOT_WIDTH, EXPANDED_HEIGHT, EXPANDED_HEIGHT_AGY, EXPANDED_HEIGHT_SYSTEM_MONITOR,
    IslandAnimator, IslandHitRegion, IslandVisualState, PILL_MIN_WIDTH,
};
use dland_core::rolling_clock::RollingClockState;
use dland_core::scheduler::ActivityScheduler;
use dland_core::storage_pager::{
    StoragePager, StoragePanelKind, StoragePanelPagers, WheelAxis,
    should_route_wheel_to_storage_panel,
};
use dland_core::toolbar::resolve_visible;
use dland_core::updater::{InstallKind, UpdateSnapshot, should_auto_check, should_notify_island};
use dland_providers::IslandProvider;
use dland_providers::agy_monitor::{AgyMonitorProvider, format_reset_countdown};
use dland_providers::bluetooth_battery::{
    BluetoothBatteryDevice, BluetoothBatteryProvider, format_bluetooth_section_title,
    truncate_device_name,
};
use dland_providers::clipboard::ShelfStore;
use dland_providers::clock::ClockProvider;
use dland_providers::media::{MediaCommand, MediaPlaybackState, MediaProvider};
use dland_providers::network::{NetworkConnectivity, NetworkProvider};
use dland_providers::power::{PowerProvider, PowerSnapshot};
use dland_providers::privacy::PrivacyProvider;
use dland_providers::side_alerts::{LockKeySnapshot, SideAlertsProvider};
use dland_providers::system_monitor::{
    SystemMonitorProvider, SystemMonitorSampleMask, format_capsule_metric, format_memory_gb,
    format_rate_compact,
};
use dland_providers::updater::{
    DownloadPlan, UpdateWorkerEvent, format_up_to_date_notice, format_update_error_notice,
    format_update_notice_title, snapshot_from_plan,
};
use dland_providers::usb::UsbProvider;
use dland_providers::volume::{
    AudioOutputDevice, VolumeProvider, VolumeSnapshot, is_headphone_device_name,
};
use dland_providers::weather::WeatherProvider;
use dland_render::{
    AgyChecklistRender, AgyContextLegendItem, AgyContextSliceRender, AgyMetricCardRender,
    AgyPoolRenderRow, AgyRenderView, BluetoothBatteryRowRender, MediaRenderView,
    POWER_BLUETOOTH_MAX_VISIBLE_ROWS, PowerRenderView, SCREENSHOT_GALLERY_VISIBLE_CARDS,
    SHELF_VISIBLE_ROWS, ScreenshotGalleryItem, ScreenshotGalleryView, ShelfRenderItem,
    ShelfRenderView, SystemMonitorRenderView, ThemePalette, ThumbnailPreview, WeatherRenderView,
    compute_agy_context_slice_fractions, compute_agy_panel_layout, compute_media_controls_layout,
    compute_power_panel_layout, compute_screenshot_gallery_layout, compute_shelf_panel_layout,
    compute_system_monitor_panel_layout, compute_weather_panel_layout, power_panel_expanded_height,
};
use dland_settings::native_ui::SettingsTab;
use dland_settings::{SettingsSideEffect, SettingsUpdate};
use dland_win32::RegionShapePx;

use crate::poll_worker::{ProviderPollRequest, ProviderPollResult};

pub const TIMER_SHOT_COUNTDOWN: usize = 8;
pub const UPDATE_NOTICE_ID: &str = "update:available";
pub const EXPANDED_DEFAULT_WIDTH_DIP: f64 = 420.0;
/// Grace window keeping a clicked non-panel transient activity pinned in the main pill.
pub const SPLIT_PIN_INSPECTION_MS: u64 = 5_000;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ExpandedPanel {
    #[default]
    Auto,
    Clock,
    Media,
    Screenshots,
    ShelfClipboard,
    ShelfFiles,
    Weather,
    Power,
    SystemMonitor,
    AgyQuota,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PendingClickAction {
    ToggleExpand,
    CopyScreenshot(PathBuf),
    OpenFile(PathBuf),
}

/// Action returned by [`IslandController::handle_screenshot_outcome`] so the Windows adapter can
/// perform zero-copy `PinManager` ownership transfer and GPU fly-in without cloning full BGRA
/// pixel buffers.
#[derive(Debug)]
pub enum ScreenshotOutcomeAction {
    /// Screenshot completed normally; persist gallery entry, update capsule, and launch fly-in.
    PresentCapsule {
        result: Box<CaptureResult>,
        pinned: bool,
        pin_failed: bool,
    },
    /// Screenshot should be pinned to screen first (moving raw/beautified BGRA buffers with zero
    /// copy into `PinManager`), then presented as a pinned capsule.
    PinAndPresent {
        result: Box<CaptureResult>,
        raw_unbeautified: Option<(u32, u32, Arc<Vec<u8>>)>,
        beautified: bool,
        beautify_preset: BeautifyPreset,
    },
    /// Outcome was completely handled inside `IslandController` (OCR, color copy, or cancelled).
    Handled,
}

/// Local Windows system utilities / Settings pages launched via `ShellExecuteW`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SystemLaunchTarget {
    TaskManager,
    BluetoothSettings,
    PowerSettings,
}

impl SystemLaunchTarget {
    pub const fn shell_target(self) -> &'static str {
        match self {
            Self::TaskManager => "taskmgr.exe",
            Self::BluetoothSettings => "ms-settings:bluetooth",
            Self::PowerSettings => "ms-settings:powersleep",
        }
    }
}

/// Deferred side-effect intents accumulated by pure [`IslandController`] transitions and
/// executed against Win32 / OS handles by `IslandHost::execute_actions`.
#[derive(Default)]
pub struct PendingActions {
    // Low-level Win32 window & input actions
    pub move_pos: Option<RectI32>,
    pub raise_topmost: bool,
    pub show_window: Option<bool>,
    pub region: Option<Vec<RegionShapePx>>,
    pub destroy_window: bool,
    pub open_tray_menu: Option<(AppConfig, bool, bool, usize)>,
    pub open_settings: bool,
    pub open_settings_tab: Option<SettingsTab>,
    pub check_for_updates: Option<bool>,
    pub start_update_download: Option<DownloadPlan>,
    pub cancel_update_download: bool,
    pub apply_staged_update: Option<(PathBuf, InstallKind)>,
    pub open_release_page: Option<String>,
    pub push_update_state_to_settings: bool,
    pub launch_screenshot: bool,
    pub launch_fullscreen_screenshot: bool,
    pub launch_active_window_screenshot: bool,
    pub launch_repeat_screenshot: Option<RectI32>,
    pub pin_clipboard: bool,
    pub set_capture: bool,
    pub release_capture: bool,
    pub start_drag_file: Option<PathBuf>,
    pub copy_screenshot_file: Option<PathBuf>,
    pub open_file_in_shell: Option<PathBuf>,
    pub reveal_file_in_explorer: Option<PathBuf>,
    pub launch_system_target: Option<SystemLaunchTarget>,
    pub clipboard_fly_in_preview: Option<String>,
    pub timers_to_set: Vec<(usize, u32)>,
    pub timers_to_kill: Vec<usize>,

    // Deferred persistence, OS integration, provider, and render intents
    pub save_config: bool,
    pub save_shelf: bool,
    pub unregister_hotkeys: bool,
    pub sync_hotkeys: bool,
    pub check_hotkey_conflicts: bool,
    pub verify_hotkeys: Vec<HotkeyKind>,
    pub set_autostart: Option<bool>,
    pub provider_poll_request: Option<ProviderPollRequest>,
    pub media_commands: Vec<MediaCommand>,
    pub set_media_loopback_active: Option<bool>,
    pub refresh_weather_forecast: bool,
    pub refresh_weather_force: bool,
    pub refresh_agy_force: bool,
    pub ensure_gallery_thumbs: bool,
    pub write_clipboard_text: Option<String>,
    pub refresh_clock: bool,
    pub reposition_and_resize: bool,
    pub check_fullscreen: bool,
    pub refresh_focus_assist: bool,
    pub update_visibility: bool,
    pub sync_scheduler_geometry: Option<bool>,
    pub sync_poll_timers: bool,
    pub sync_privacy_watcher: bool,
    pub sync_volume_watcher: bool,
    pub sync_network_watcher: bool,
    pub sync_bluetooth_watcher: bool,
    pub refresh_bluetooth_battery: bool,
    pub sync_expiry_timer: bool,
    pub sync_shelf_expiry_timer: bool,
    pub notify_visual_change: bool,
    pub render_now: bool,
}

impl PendingActions {
    pub fn queue_provider_poll(&mut self, req: ProviderPollRequest) {
        if req.is_empty() {
            return;
        }
        match self.provider_poll_request.as_mut() {
            Some(existing) => {
                existing.merge(req);
                if existing.is_empty() {
                    self.provider_poll_request = None;
                }
            }
            None => self.provider_poll_request = Some(req),
        }
    }

    pub fn request_sync_scheduler_geometry(&mut self, wake_from_dot: bool) {
        self.sync_scheduler_geometry = match self.sync_scheduler_geometry {
            Some(existing) => Some(existing || wake_from_dot),
            None => Some(wake_from_dot),
        };
    }
}

/// Pure, cross-platform Dynamic Island state machine.
/// Metadata retained for the currently active asynchronous screenshot export capsule so
/// Phase 2 completion and delayed `WM_TIMER` clipboard retries can refresh its subtitle cleanly.
#[derive(Debug, Clone)]
pub struct ActiveExportCapsuleMeta {
    pub export_id: u64,
    pub width: u32,
    pub height: u32,
    pub pinned: bool,
    pub pin_failed: bool,
    pub save_attempted: bool,
    pub save_failed: bool,
    pub saved: bool,
    pub copy_attempted: bool,
}

/// Phase-2 payload passed to [`IslandController::apply_screenshot_export_completion`] once
/// `dland-io-worker` finishes encoding, thumbnailing, and disk persistence.
#[derive(Debug, Clone)]
pub struct ScreenshotExportCompletion {
    pub export_id: u64,
    pub width: u32,
    pub height: u32,
    pub thumbnail: Option<(u32, u32, Vec<u8>)>,
    pub saved_path: Option<PathBuf>,
    pub save_attempted: bool,
    pub save_failed: bool,
    pub gallery_path: Option<PathBuf>,
    pub copy_attempted: bool,
    pub copied_to_clipboard: bool,
    pub copy_in_progress: bool,
    pub pinned: bool,
    pub pin_failed: bool,
}

#[allow(clippy::too_many_arguments)]
fn format_screenshot_capsule_subtitle(
    lang: UiLanguage,
    pinned: bool,
    pin_failed: bool,
    save_attempted: bool,
    save_failed: bool,
    saved: bool,
    copied: bool,
    copy_failed: bool,
    has_drag: bool,
) -> &'static str {
    if pinned {
        match (lang, pin_failed, has_drag) {
            (UiLanguage::Zh, true, _) => "置顶贴图失败",
            (UiLanguage::Zh, false, true) => "已置顶贴图 · 拖拽分享",
            (UiLanguage::Zh, false, false) => "已置顶贴图",
            (UiLanguage::En, true, _) => "Pin window failed",
            (UiLanguage::En, false, true) => "Pinned · Drag out",
            (UiLanguage::En, false, false) => "Pinned to screen",
        }
    } else {
        match (
            lang,
            save_attempted && save_failed,
            saved,
            copied,
            copy_failed,
            has_drag,
        ) {
            (UiLanguage::Zh, true, _, true, _, _) => "保存失败 · 已复制",
            (UiLanguage::Zh, true, _, false, true, _) => "保存与复制均失败",
            (UiLanguage::Zh, true, _, false, false, true) => "保存失败 · 拖拽分享",
            (UiLanguage::Zh, true, _, false, false, false) => "保存文件失败",
            (UiLanguage::Zh, false, true, _, _, true) => "已保存 · 拖拽分享",
            (UiLanguage::Zh, false, true, _, _, false) => "已保存文件",
            (UiLanguage::Zh, false, false, true, _, true) => "已复制 · 拖拽分享",
            (UiLanguage::Zh, false, false, true, _, false) => "已复制到剪贴板",
            (UiLanguage::Zh, false, false, false, _, true) => "复制失败 · 拖拽分享",
            (UiLanguage::Zh, false, false, false, _, false) => "剪贴板写入失败",
            (UiLanguage::En, true, _, true, _, _) => "Save failed · Copied",
            (UiLanguage::En, true, _, false, true, _) => "Save & copy failed",
            (UiLanguage::En, true, _, false, false, true) => "Save failed · Drag out",
            (UiLanguage::En, true, _, false, false, false) => "Save to file failed",
            (UiLanguage::En, false, true, _, _, true) => "Saved · Drag out",
            (UiLanguage::En, false, true, _, _, false) => "Saved to file",
            (UiLanguage::En, false, false, true, _, true) => "Copied · Drag out",
            (UiLanguage::En, false, false, true, _, false) => "Copied to clipboard",
            (UiLanguage::En, false, false, false, _, true) => "Copy failed · Drag out",
            (UiLanguage::En, false, false, false, _, false) => "Clipboard copy failed",
        }
    }
}

pub struct IslandController {
    pub config: AppConfig,
    pub scheduler: ActivityScheduler,
    pub clock: ClockProvider,
    pub rolling_clock: RollingClockState,
    pub animator: IslandAnimator,
    pub contrast: ContrastHysteresisState,
    pub reduced_motion: bool,
    pub is_hidden: bool,
    pub is_yielding_fullscreen: bool,
    pub system_focus_assist_active: bool,
    pub expanded_by_hover: bool,
    pub pre_drop_state: Option<IslandVisualState>,
    pub hovered_toolbar_idx: Option<usize>,
    pub hovered_split: bool,
    pub split_pin_deadline_ms: Option<u64>,
    last_now_ms: u64,
    pub toolbar_ids: Vec<String>,
    pub is_capturing: bool,
    pub hotkeys_suspended: bool,
    pub pending_hotkey_conflict_check: bool,
    pub screenshot_rev: u64,
    pub screenshot_thumb: Option<ThumbnailPreview>,
    pub screenshot_drag_file: Option<PathBuf>,
    pub active_export_meta: Option<ActiveExportCapsuleMeta>,
    pub gallery_thumbs: HashMap<u64, ThumbnailPreview>,
    pub pending_drag_start: Option<(i32, i32)>,
    pub pending_drag_file: Option<PathBuf>,
    pub pending_click_action: Option<PendingClickAction>,
    pub countdown_remaining_s: Option<u8>,
    pub countdown_total_s: u8,
    pub media: MediaProvider,
    pub cover_rev: u64,
    pub cover_key: String,
    pub cover_thumb: Option<ThumbnailPreview>,
    pub shelf: ShelfStore,
    pub power: PowerProvider,
    pub bluetooth_battery: BluetoothBatteryProvider,
    pub system_monitor: SystemMonitorProvider,
    pub volume: VolumeProvider,
    pub audio_devices: Vec<AudioOutputDevice>,
    pub privacy: PrivacyProvider,
    pub usb: UsbProvider,
    pub network: NetworkProvider,
    pub network_fallback_polling: bool,
    pub side_alerts: SideAlertsProvider,
    pub weather: WeatherProvider,
    pub agy: AgyMonitorProvider,
    pub active_panel: ExpandedPanel,
    pub last_expanded_panel: ExpandedPanel,
    pub storage_pagers: StoragePanelPagers,
    pub bluetooth_pager: StoragePager,
    pub last_media_lyric_pair: (Option<String>, Option<String>),
    pub m4_poll_tick: u64,
    pub update_state: UpdateSnapshot,
    pub pending_download_plan: Option<DownloadPlan>,
    pub staged_update: Option<(PathBuf, InstallKind)>,
    pub last_update_check_unix_secs: Option<i64>,
    pub deferred_auto_update_check: bool,
}

impl IslandController {
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        config: AppConfig,
        scheduler: ActivityScheduler,
        clock: ClockProvider,
        rolling_clock: RollingClockState,
        animator: IslandAnimator,
        reduced_motion: bool,
        shelf: ShelfStore,
        media: MediaProvider,
        power: PowerProvider,
        side_alerts: SideAlertsProvider,
        agy: AgyMonitorProvider,
    ) -> Self {
        let mut ctrl = Self {
            config,
            scheduler,
            clock,
            rolling_clock,
            animator,
            contrast: ContrastHysteresisState::new(DEFAULT_DEBOUNCE_SAMPLES, false),
            reduced_motion,
            is_hidden: false,
            is_yielding_fullscreen: false,
            system_focus_assist_active: false,
            expanded_by_hover: false,
            pre_drop_state: None,
            hovered_toolbar_idx: None,
            hovered_split: false,
            split_pin_deadline_ms: None,
            last_now_ms: 0,
            toolbar_ids: Vec::new(),
            is_capturing: false,
            hotkeys_suspended: false,
            pending_hotkey_conflict_check: false,
            screenshot_rev: 0,
            screenshot_thumb: None,
            screenshot_drag_file: None,
            active_export_meta: None,
            gallery_thumbs: HashMap::new(),
            pending_drag_start: None,
            pending_drag_file: None,
            pending_click_action: None,
            countdown_remaining_s: None,
            countdown_total_s: 3,
            media,
            cover_rev: 0,
            cover_key: String::new(),
            cover_thumb: None,
            shelf,
            power,
            bluetooth_battery: BluetoothBatteryProvider::new(),
            system_monitor: SystemMonitorProvider::new(),
            volume: VolumeProvider::new(),
            audio_devices: Vec::new(),
            privacy: PrivacyProvider::new(),
            usb: UsbProvider::new(),
            network: NetworkProvider::new(),
            network_fallback_polling: false,
            side_alerts,
            weather: WeatherProvider::new(),
            agy,
            active_panel: ExpandedPanel::Auto,
            last_expanded_panel: ExpandedPanel::Clock,
            storage_pagers: StoragePanelPagers::new(),
            bluetooth_pager: StoragePager::new(),
            last_media_lyric_pair: (None, None),
            m4_poll_tick: 0,
            update_state: UpdateSnapshot::Idle,
            pending_download_plan: None,
            staged_update: None,
            last_update_check_unix_secs: None,
            deferred_auto_update_check: false,
        };
        ctrl.toolbar_ids = ctrl.compute_toolbar_ids();
        let initial_dnd = ctrl.effective_dnd();
        let _ = ctrl.scheduler.set_dnd(initial_dnd, 0);
        ctrl
    }

    /// Combines manual DND preference and Windows Focus Assist linkage into the effective DND flag.
    pub fn effective_dnd(&self) -> bool {
        self.config.dnd_enabled
            || (self.config.dnd_follow_focus_assist && self.system_focus_assist_active)
    }

    /// Synchronizes Focus Assist status (when provided) and updates [`ActivityScheduler`] DND state.
    pub fn sync_dnd_state(
        &mut self,
        focus_assist_active: Option<bool>,
        now_ms: u64,
        out: &mut PendingActions,
    ) -> bool {
        if let Some(active) = focus_assist_active {
            self.system_focus_assist_active = active;
        }
        let effective = self.effective_dnd();
        if self.scheduler.set_dnd(effective, now_ms).is_some() {
            out.request_sync_scheduler_geometry(false);
            out.sync_expiry_timer = true;
            out.notify_visual_change = true;
        }
        effective
    }

    /// Returns `true` when pointer hover over the collapsed pill should auto-expand the island.
    /// Suppressed whenever Do Not Disturb is active, without blocking explicit clicks or hotkeys.
    pub fn should_hover_auto_expand(&self) -> bool {
        self.config.hover_auto_expand
            && !self.effective_dnd()
            && self.animator.visual_state() == IslandVisualState::Pill
    }

    /// Toggles the manual Do Not Disturb preference without mutating `is_hidden`.
    pub fn toggle_manual_dnd(&mut self, now_ms: u64, out: &mut PendingActions) {
        self.config.dnd_enabled = !self.config.dnd_enabled;
        out.save_config = true;
        self.sync_dnd_state(None, now_ms, out);
        out.refresh_focus_assist = true;
    }

    pub fn current_palette(&self) -> ThemePalette {
        match self.config.surface_theme {
            SurfaceThemeMode::Dark => ThemePalette::DARK,
            SurfaceThemeMode::Light => ThemePalette::LIGHT,
            SurfaceThemeMode::Auto => {
                if self.contrast.is_light_surface() {
                    ThemePalette::LIGHT
                } else {
                    ThemePalette::DARK
                }
            }
        }
    }

    pub fn compute_toolbar_ids(&self) -> Vec<String> {
        resolve_visible(
            &self.config.toolbar_order,
            &self.config.toolbar_hidden_items,
            |id| match id {
                "media" => self.config.media_enabled,
                "screenshot" => self.config.screenshot.enabled,
                "weather" => self.config.weather_enabled,
                "clock" => true,
                "power" => self.config.is_provider_enabled("power", true),
                "system_monitor" => self.config.system_monitor_enabled,
                "agy_quota" => self
                    .config
                    .is_provider_enabled("agy_quota", self.agy.has_local_install()),
                "shelf:clipboard" | "shelf:files" => self.config.shelf_enabled,
                _ => false,
            },
        )
    }

    pub fn toolbar_glyph(id: &str) -> &'static str {
        match id {
            "media" => "\u{E8D6}",
            "screenshot" => "\u{EB9F}",
            "weather" => "\u{E753}",
            "clock" => "\u{E823}",
            "power" => "\u{E83E}",
            "system_monitor" => "\u{E9D2}",
            "agy_quota" => "\u{E9D9}",
            "shelf:clipboard" => "\u{E8C8}",
            "shelf:files" => "\u{E8B7}",
            _ => "\u{E946}",
        }
    }

    pub fn toolbar_label(id: &str, lang: UiLanguage) -> &'static str {
        match (id, lang) {
            ("media", UiLanguage::Zh) => "媒体",
            ("media", UiLanguage::En) => "Media",
            ("screenshot", UiLanguage::Zh) => "截图",
            ("screenshot", UiLanguage::En) => "Screenshots",
            ("weather", UiLanguage::Zh) => "天气",
            ("weather", UiLanguage::En) => "Weather",
            ("clock", UiLanguage::Zh) => "时钟",
            ("clock", UiLanguage::En) => "Clock",
            ("power", UiLanguage::Zh) => "电源",
            ("power", UiLanguage::En) => "Power",
            ("system_monitor", UiLanguage::Zh) => "系统监控",
            ("system_monitor", UiLanguage::En) => "Monitor",
            ("agy_quota", UiLanguage::Zh) => "AGY 配额",
            ("agy_quota", UiLanguage::En) => "AGY Quota",
            ("shelf:clipboard", UiLanguage::Zh) => "剪贴板",
            ("shelf:clipboard", UiLanguage::En) => "Clipboard",
            ("shelf:files", UiLanguage::Zh) => "文件架",
            ("shelf:files", UiLanguage::En) => "File Shelf",
            _ => "",
        }
    }

    pub fn set_system_monitor_capsule_metric(
        &mut self,
        metric: SystemMonitorCapsuleMetric,
        now_ms: u64,
        out: &mut PendingActions,
    ) {
        let prev = self.config.system_monitor_capsule_metric;
        if prev == metric {
            return;
        }
        let prev_mask = self.system_monitor_poll_plan().0;
        self.config.system_monitor_capsule_metric = metric;
        if metric == SystemMonitorCapsuleMetric::Off {
            let _ = self.scheduler.clear("system_monitor", now_ms);
        } else if self.config.system_monitor_enabled {
            let (next_mask, _) = self.system_monitor_poll_plan();
            let added = next_mask.newly_enabled(prev_mask);
            if !added.is_empty() && !self.config.dot_mode {
                self.system_monitor.reset_baseline_for_mask(added);
            }
            if self.system_monitor.snapshot().is_some() {
                let act = self.build_system_monitor_pill_activity();
                let _ = self.scheduler.upsert("system_monitor", act, now_ms);
            } else if !next_mask.is_empty() && !self.config.dot_mode {
                out.queue_provider_poll(ProviderPollRequest {
                    system_monitor_mask: next_mask,
                    ..Default::default()
                });
            }
        }
        out.save_config = true;
        out.sync_poll_timers = true;
        out.request_sync_scheduler_geometry(false);
        out.notify_visual_change = true;
        out.render_now = true;
    }

    pub fn wake_from_dot_if_needed(&mut self, out: &mut PendingActions) {
        if self.config.dot_mode {
            self.config.dot_mode = false;
            out.save_config = true;
        }
    }

    /// Computes `(sample_mask, interval_ms)` for [`crate::poll_worker::PollTimerInputs`] so system
    /// resource sampling runs strictly on demand with the minimal set of OS counters required by
    /// the current UI state (full counters when the expanded SystemMonitor panel is open,
    /// capsule-specific counters when collapsed in Pill mode, and empty mask when disabled, Dot,
    /// or viewing another expanded panel).
    pub fn system_monitor_poll_plan(&self) -> (SystemMonitorSampleMask, u32) {
        if !self.config.system_monitor_enabled {
            return (
                SystemMonitorSampleMask::NONE,
                DEFAULT_SYSTEM_MONITOR_INTERVAL_MS,
            );
        }
        let visual_state = self.animator.visual_state();
        if visual_state == IslandVisualState::Expanded {
            if self.resolve_expanded_panel() == ExpandedPanel::SystemMonitor {
                return (SystemMonitorSampleMask::ALL, MIN_SYSTEM_MONITOR_INTERVAL_MS);
            }
            return (
                SystemMonitorSampleMask::NONE,
                DEFAULT_SYSTEM_MONITOR_INTERVAL_MS,
            );
        }
        if visual_state == IslandVisualState::Dot {
            return (
                SystemMonitorSampleMask::NONE,
                DEFAULT_SYSTEM_MONITOR_INTERVAL_MS,
            );
        }
        let mask =
            SystemMonitorSampleMask::for_capsule_metric(self.config.system_monitor_capsule_metric);
        if !mask.is_empty() {
            return (
                mask,
                self.config.system_monitor_capsule_interval_ms.clamp(
                    MIN_SYSTEM_MONITOR_INTERVAL_MS,
                    MAX_SYSTEM_MONITOR_INTERVAL_MS,
                ),
            );
        }
        (
            SystemMonitorSampleMask::NONE,
            DEFAULT_SYSTEM_MONITOR_INTERVAL_MS,
        )
    }

    fn build_system_monitor_pill_activity(&self) -> IslandActivity {
        let lang = self.config.language;
        let metric = if self.config.system_monitor_capsule_metric == SystemMonitorCapsuleMetric::Off
        {
            SystemMonitorCapsuleMetric::Cpu
        } else {
            self.config.system_monitor_capsule_metric
        };
        let (title, subtitle) = format_capsule_metric(self.system_monitor.snapshot(), metric, lang);
        let mut act = IslandActivity::new("pin:system_monitor", "system_monitor", title);
        act.glyph = "\u{E9D2}".into();
        act.subtitle = subtitle;
        act
    }

    /// Resolves the Pill's active ActivitySet honoring the user's sticky selected panel
    /// (so collapsing from Music/Weather/Screenshots/etc. stays on that module instead of
    /// reverting to Clock/Date), while allowing short-lived transient alerts to pop through.
    pub fn effective_pill_activities(&self, now_unix_secs: i64, now_unix_ms: i64) -> ActivitySet {
        let base = self.scheduler.peek_set().clone();
        if self.scheduler.is_pinned() {
            return base;
        }
        if self.active_panel == ExpandedPanel::Auto {
            if self.config.system_monitor_enabled
                && self.config.system_monitor_capsule_metric != SystemMonitorCapsuleMetric::Off
                && base
                    .main()
                    .is_none_or(|m| m.provider_id.as_str() == "clock")
            {
                return ActivitySet {
                    resident: Some(self.build_system_monitor_pill_activity()),
                    transient: base.transient,
                };
            }
            return base;
        }
        // Let active transient alerts / countdowns / fresh screenshot banners appear momentarily.
        if let Some(m) = base.main()
            && matches!(
                m.provider_id.as_str(),
                "notice"
                    | "countdown"
                    | "volume"
                    | "usb"
                    | "network"
                    | "side_alerts"
                    | "agy_alert"
                    | "privacy"
            )
        {
            return base;
        }

        let lang = self.config.language;
        let pinned_resident = match self.active_panel {
            ExpandedPanel::Auto => return base,
            ExpandedPanel::Clock => self.clock.peek(),
            ExpandedPanel::Media => self
                .scheduler
                .current_of("media")
                .cloned()
                .or_else(|| self.clock.peek()),
            ExpandedPanel::Screenshots => {
                if self.shelf.screenshots.is_empty() {
                    self.clock.peek()
                } else {
                    let count = self.shelf.screenshots.len();
                    let mut act = IslandActivity::new(
                        "pin:screenshots",
                        "screenshot",
                        match lang {
                            UiLanguage::Zh => format!("截图 ({count})"),
                            UiLanguage::En => format!("Shots ({count})"),
                        },
                    );
                    act.glyph = "\u{EB9F}".into();
                    act.subtitle = self
                        .shelf
                        .screenshots
                        .first()
                        .map(|s| format!("{}×{}", s.width, s.height));
                    Some(act)
                }
            }
            ExpandedPanel::Weather => self.scheduler.current_of("weather").cloned().or_else(|| {
                let w = self.build_weather_render_view(now_unix_secs);
                if !w.enabled {
                    return self.clock.peek();
                }
                let mut act = IslandActivity::new(
                    "pin:weather",
                    "weather",
                    format!("{} {}", w.temp_text, w.condition),
                );
                act.glyph = "\u{E753}".into();
                if !w.location.is_empty() {
                    act.subtitle = Some(w.location);
                }
                Some(act)
            }),
            ExpandedPanel::Power => {
                let p = self.build_power_render_view();
                let title = if p.has_battery {
                    format!("{}%", p.percent)
                } else {
                    match lang {
                        UiLanguage::Zh => "AC 电源".into(),
                        UiLanguage::En => "AC Power".into(),
                    }
                };
                let mut act = IslandActivity::new("pin:power", "power", title);
                act.glyph = "\u{E83E}".into();
                act.subtitle = Some(p.status_line);
                Some(act)
            }
            ExpandedPanel::SystemMonitor => {
                if self.config.system_monitor_enabled {
                    Some(self.build_system_monitor_pill_activity())
                } else {
                    self.clock.peek()
                }
            }
            ExpandedPanel::AgyQuota => {
                self.scheduler.current_of("agy_quota").cloned().or_else(|| {
                    let agy = self.build_agy_render_view(now_unix_ms);
                    let mut act = IslandActivity::new("pin:agy", "agy_quota", agy.title);
                    act.glyph = "\u{E9D9}".into();
                    if !agy.model_badge.is_empty() {
                        act.subtitle = Some(agy.model_badge);
                    } else if !agy.status_pill.is_empty() {
                        act.subtitle = Some(agy.status_pill);
                    }
                    Some(act)
                })
            }
            ExpandedPanel::ShelfClipboard => {
                if let Some(first) = self.shelf.clipboard.first() {
                    let count = self.shelf.clipboard.len();
                    let mut act = IslandActivity::new(
                        "pin:clipboard",
                        "clipboard",
                        match lang {
                            UiLanguage::Zh => format!("剪贴板 ({count})"),
                            UiLanguage::En => format!("Clipboard ({count})"),
                        },
                    );
                    act.glyph = "\u{E8C8}".into();
                    let short: String = first.preview.chars().take(18).collect();
                    act.subtitle = Some(short);
                    Some(act)
                } else {
                    self.clock.peek()
                }
            }
            ExpandedPanel::ShelfFiles => {
                if let Some(first) = self.shelf.files.first() {
                    let count = self.shelf.files.len();
                    let mut act = IslandActivity::new(
                        "pin:files",
                        "files",
                        match lang {
                            UiLanguage::Zh => format!("中转站 ({count})"),
                            UiLanguage::En => format!("File Shelf ({count})"),
                        },
                    );
                    act.glyph = "\u{E8B7}".into();
                    let short: String = first.display_name.chars().take(18).collect();
                    act.subtitle = Some(short);
                    Some(act)
                } else {
                    self.clock.peek()
                }
            }
        };

        ActivitySet {
            resident: pinned_resident.or(base.resident),
            transient: base.transient,
        }
    }

    pub fn pill_target_width_with<F>(&self, now_unix_secs: i64, now_unix_ms: i64, measure: F) -> f64
    where
        F: FnOnce(&IslandActivity, Option<&str>) -> f64,
    {
        let effective = self.effective_pill_activities(now_unix_secs, now_unix_ms);
        let Some(main) = effective.main() else {
            return PILL_MIN_WIDTH;
        };
        let rolling_time = if main.provider_id == "clock" {
            self.clock.snapshot().map(|s| s.hm.as_str())
        } else {
            None
        };
        measure(main, rolling_time)
    }

    pub fn resolve_expanded_panel(&self) -> ExpandedPanel {
        if self.active_panel != ExpandedPanel::Auto {
            return self.active_panel;
        }
        match self.scheduler.peek_main().map(|a| a.provider_id.as_str()) {
            Some("screenshot") if self.config.screenshot.enabled => ExpandedPanel::Screenshots,
            Some("media") if self.config.media_enabled => ExpandedPanel::Media,
            Some("weather") if self.config.weather_enabled => ExpandedPanel::Weather,
            Some("power" | "bluetooth_battery")
                if self.config.is_provider_enabled("power", true) =>
            {
                ExpandedPanel::Power
            }
            Some("system_monitor") if self.config.system_monitor_enabled => {
                ExpandedPanel::SystemMonitor
            }
            Some("agy_quota" | "agy_alert")
                if self
                    .config
                    .is_provider_enabled("agy_quota", self.agy.has_local_install()) =>
            {
                ExpandedPanel::AgyQuota
            }
            _ => ExpandedPanel::Clock,
        }
    }

    pub fn active_storage_panel(&self) -> Option<StoragePanelKind> {
        match self.resolve_expanded_panel() {
            ExpandedPanel::ShelfClipboard => Some(StoragePanelKind::Clipboard),
            ExpandedPanel::ShelfFiles => Some(StoragePanelKind::Files),
            ExpandedPanel::Screenshots => Some(StoragePanelKind::Screenshots),
            _ => None,
        }
    }

    pub fn visible_bluetooth_device_count(&self) -> usize {
        if self.config.bluetooth_battery_enabled && self.config.is_provider_enabled("power", true) {
            self.bluetooth_battery.devices().len()
        } else {
            0
        }
    }

    pub fn reset_all_pagers(&mut self) {
        self.storage_pagers.reset_all();
        self.bluetooth_pager.reset();
    }

    pub fn clamp_storage_pagers(&mut self) {
        self.storage_pagers
            .clipboard
            .clamp(self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS);
        self.storage_pagers
            .files
            .clamp(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
        self.storage_pagers.screenshots.clamp(
            self.shelf.screenshots.len(),
            SCREENSHOT_GALLERY_VISIBLE_CARDS,
        );
        self.bluetooth_pager.clamp(
            self.visible_bluetooth_device_count(),
            POWER_BLUETOOTH_MAX_VISIBLE_ROWS,
        );
    }

    pub fn current_output_is_headphone(&self) -> bool {
        if let Some(snap) = self.volume.snapshot()
            && !snap.device_name.is_empty()
        {
            return snap.is_headphone;
        }
        self.audio_devices
            .iter()
            .find(|d| d.is_default)
            .is_some_and(|d| d.is_headphone || is_headphone_device_name(&d.name))
    }

    pub fn current_output_device_name(&self) -> Option<String> {
        if let Some(snap) = self.volume.snapshot()
            && !snap.device_name.is_empty()
        {
            return Some(snap.device_name.clone());
        }
        self.audio_devices
            .iter()
            .find(|d| d.is_default)
            .map(|d| d.name.clone())
    }

    pub fn build_media_render_view(
        &self,
        force_when_empty: bool,
        now_unix_ms: i64,
    ) -> Option<MediaRenderView> {
        if !self.config.media_enabled {
            return None;
        }
        let out_dev = self.current_output_device_name();

        if let Some(snap) = self.media.latest()
            && !(self.config.ignore_browser_media && snap.is_browser_source())
            && (snap.playback != MediaPlaybackState::Stopped || force_when_empty)
        {
            let (lyric, lyric_sub) = if snap.playback == MediaPlaybackState::Playing {
                self.media.current_lyric_pair(&self.config, now_unix_ms)
            } else {
                (None, None)
            };
            let pos = snap.interpolated_position_ms(now_unix_ms);
            let accent_u32 = snap.cover.as_ref().map_or(0xFF38BDF8, |c| c.accent_argb);
            let accent = Rgba::rgb(
                ((accent_u32 >> 16) & 0xFF) as u8,
                ((accent_u32 >> 8) & 0xFF) as u8,
                (accent_u32 & 0xFF) as u8,
            );
            return Some(MediaRenderView {
                title: if snap.title.is_empty() {
                    match self.config.language {
                        UiLanguage::Zh => "暂无正在播放的媒体".into(),
                        UiLanguage::En => "Nothing playing".into(),
                    }
                } else {
                    snap.title.clone()
                },
                artist: snap.artist.clone(),
                lyric,
                lyric_sub,
                is_playing: snap.playback == MediaPlaybackState::Playing,
                progress: snap.progress_ratio(now_unix_ms).map(f64::from),
                position_label: format_mm_ss(pos),
                duration_label: format_mm_ss(snap.duration_ms),
                accent,
                spectrum_bars: self.media.spectrum_bars(),
                output_device_name: out_dev,
                cover: self.cover_thumb.clone(),
            });
        }

        if force_when_empty {
            return Some(MediaRenderView {
                title: match self.config.language {
                    UiLanguage::Zh => "暂无正在播放的媒体".into(),
                    UiLanguage::En => "No active media session".into(),
                },
                artist: match self.config.language {
                    UiLanguage::Zh => "开始播放音乐后将自动显示封面、歌词与频谱".into(),
                    UiLanguage::En => "Play audio to see cover art, lyrics, and spectrum".into(),
                },
                lyric: None,
                lyric_sub: None,
                is_playing: false,
                progress: None,
                position_label: "00:00".into(),
                duration_label: "00:00".into(),
                accent: Rgba::rgb(0x38, 0xBD, 0xF8),
                spectrum_bars: [0.0; 8],
                output_device_name: out_dev,
                cover: None,
            });
        }
        None
    }

    pub fn build_screenshot_gallery_view(&self) -> ScreenshotGalleryView {
        let lang = self.config.language;
        let total = self.shelf.screenshots.len();
        let range = self
            .storage_pagers
            .screenshots
            .visible_range(total, SCREENSHOT_GALLERY_VISIBLE_CARDS);
        let page_index = self
            .storage_pagers
            .screenshots
            .current_page(total, SCREENSHOT_GALLERY_VISIBLE_CARDS);
        let page_count = StoragePager::page_count(total, SCREENSHOT_GALLERY_VISIBLE_CARDS);
        let items = self.shelf.screenshots[range]
            .iter()
            .map(|s| ScreenshotGalleryItem {
                id: s.id,
                size_label: format!("{}×{}", s.width, s.height),
                file_name: s.display_name.clone(),
                pinned: s.pinned,
                thumb: self.gallery_thumbs.get(&s.id).cloned(),
            })
            .collect();
        ScreenshotGalleryView {
            title: match lang {
                UiLanguage::Zh => format!("截图库 ({total})"),
                UiLanguage::En => format!("Screenshots ({total})"),
            },
            empty_hint: match lang {
                UiLanguage::Zh => "使用快捷键截图后将自动收纳于此（点击复制 · 拖拽分享）".into(),
                UiLanguage::En => {
                    "Captured screenshots appear here (click to copy · drag out)".into()
                }
            },
            clear_label: match lang {
                UiLanguage::Zh => "清空".into(),
                UiLanguage::En => "Clear".into(),
            },
            page_index,
            page_count,
            items,
        }
    }

    pub fn build_shelf_render_view(&self, is_files: bool) -> ShelfRenderView {
        let lang = self.config.language;
        let clear_label = match lang {
            UiLanguage::Zh => "清空".into(),
            UiLanguage::En => "Clear".into(),
        };
        if is_files {
            let total = self.shelf.files.len();
            let range = self
                .storage_pagers
                .files
                .visible_range(total, SHELF_VISIBLE_ROWS);
            let page_index = self
                .storage_pagers
                .files
                .current_page(total, SHELF_VISIBLE_ROWS);
            let page_count = StoragePager::page_count(total, SHELF_VISIBLE_ROWS);
            let items = self.shelf.files[range]
                .iter()
                .map(|f| ShelfRenderItem {
                    id: f.id,
                    label: f.display_name.clone(),
                    meta: f.path.clone(),
                    pinned: f.pinned,
                    is_dir: f.is_dir,
                })
                .collect();
            ShelfRenderView {
                is_files: true,
                title: match lang {
                    UiLanguage::Zh => format!("文件中转站 ({total})"),
                    UiLanguage::En => format!("File Shelf ({total})"),
                },
                empty_hint: match lang {
                    UiLanguage::Zh => {
                        "将文件或文件夹拖入灵动岛即可收纳（点击打开 · 拖拽传出）".into()
                    }
                    UiLanguage::En => {
                        "Drag & drop files onto the island to stash (click to open · drag out)"
                            .into()
                    }
                },
                clear_label,
                page_index,
                page_count,
                items,
            }
        } else {
            let total = self.shelf.clipboard.len();
            let range = self
                .storage_pagers
                .clipboard
                .visible_range(total, SHELF_VISIBLE_ROWS);
            let page_index = self
                .storage_pagers
                .clipboard
                .current_page(total, SHELF_VISIBLE_ROWS);
            let page_count = StoragePager::page_count(total, SHELF_VISIBLE_ROWS);
            let items = self.shelf.clipboard[range]
                .iter()
                .map(|c| ShelfRenderItem {
                    id: c.id,
                    label: c.preview.clone(),
                    meta: String::new(),
                    pinned: c.pinned,
                    is_dir: false,
                })
                .collect();
            ShelfRenderView {
                is_files: false,
                title: match lang {
                    UiLanguage::Zh => format!("剪贴板历史 ({total})"),
                    UiLanguage::En => format!("Clipboard History ({total})"),
                },
                empty_hint: match lang {
                    UiLanguage::Zh => "复制文本后自动记录，点击条目一键恢复".into(),
                    UiLanguage::En => "Copied text appears here; click to restore".into(),
                },
                clear_label,
                page_index,
                page_count,
                items,
            }
        }
    }

    pub fn build_weather_render_view(&self, now_unix_secs: i64) -> WeatherRenderView {
        let lang = self.config.language;
        let open_settings_label = match lang {
            UiLanguage::Zh => "打开天气设置".into(),
            UiLanguage::En => "Weather Settings".into(),
        };
        if !self.config.weather_enabled {
            return WeatherRenderView {
                temp_text: "--°".into(),
                condition: match lang {
                    UiLanguage::Zh => "在线天气已关闭".into(),
                    UiLanguage::En => "Online weather is disabled".into(),
                },
                location: String::new(),
                summary: match lang {
                    UiLanguage::Zh => "可在设置中心开启 Open-Meteo 实时天气与降水预报".into(),
                    UiLanguage::En => {
                        "Enable Open-Meteo weather in Settings to fetch forecasts".into()
                    }
                },
                open_settings_label,
                bars: Vec::new(),
                highlight_from: -1,
                highlight_to: -1,
                enabled: false,
            };
        }
        if let Some(snap) = self.weather.latest() {
            let (hi_from, hi_to) = dland_core::weather::highlight_range(&snap.outlook);
            let age_secs = now_unix_secs.saturating_sub(snap.updated_unix_secs);
            let age_tag = if age_secs < 60 {
                match lang {
                    UiLanguage::Zh => "刚刚".to_string(),
                    UiLanguage::En => "Just now".to_string(),
                }
            } else {
                let mins = (age_secs / 60).max(1);
                match lang {
                    UiLanguage::Zh => format!("{mins}分钟前"),
                    UiLanguage::En => format!("{mins}m ago"),
                }
            };
            return WeatherRenderView {
                temp_text: format!("{}°", snap.temperature_c.round() as i32),
                condition: snap.condition(lang).to_string(),
                location: snap.location_label.clone(),
                summary: snap.summary_line_with_time(lang, Some(&age_tag)),
                open_settings_label,
                bars: snap.outlook.bars.clone(),
                highlight_from: hi_from,
                highlight_to: hi_to,
                enabled: true,
            };
        }
        let has_err = self.weather.last_error().is_some();
        WeatherRenderView {
            temp_text: "--°".into(),
            condition: if has_err {
                match lang {
                    UiLanguage::Zh => "天气获取失败".into(),
                    UiLanguage::En => "Weather fetch failed".into(),
                }
            } else {
                match lang {
                    UiLanguage::Zh => "正在获取天气…".into(),
                    UiLanguage::En => "Fetching weather…".into(),
                }
            },
            location: self
                .config
                .weather_region
                .clone()
                .unwrap_or_else(|| match lang {
                    UiLanguage::Zh => "自动定位".into(),
                    UiLanguage::En => "Auto".into(),
                }),
            summary: self
                .weather
                .last_error()
                .map(ToString::to_string)
                .unwrap_or_else(|| match lang {
                    UiLanguage::Zh => "Open-Meteo 实时天气请求中".into(),
                    UiLanguage::En => "Contacting Open-Meteo".into(),
                }),
            open_settings_label,
            bars: Vec::new(),
            highlight_from: -1,
            highlight_to: -1,
            enabled: true,
        }
    }

    pub fn build_power_render_view(&self) -> PowerRenderView {
        let lang = self.config.language;
        let bt_enabled =
            self.config.bluetooth_battery_enabled && self.config.is_provider_enabled("power", true);
        let bt_all = if bt_enabled {
            self.bluetooth_battery.devices()
        } else {
            &[]
        };
        let bluetooth_section_title = if bt_all.is_empty() {
            String::new()
        } else {
            format_bluetooth_section_title(bt_all.len(), lang)
        };
        let bt_range = self
            .bluetooth_pager
            .visible_range(bt_all.len(), POWER_BLUETOOTH_MAX_VISIBLE_ROWS);
        let bluetooth_page_index = self
            .bluetooth_pager
            .current_page(bt_all.len(), POWER_BLUETOOTH_MAX_VISIBLE_ROWS);
        let bluetooth_page_count =
            StoragePager::page_count(bt_all.len(), POWER_BLUETOOTH_MAX_VISIBLE_ROWS);
        let bluetooth_devices: Vec<BluetoothBatteryRowRender> = bt_all[bt_range]
            .iter()
            .map(|dev| BluetoothBatteryRowRender {
                glyph: dev.kind.glyph().to_string(),
                name: truncate_device_name(&dev.name, 22),
                percent: dev.battery_percent,
                is_low: dev.is_low(),
                is_critical: dev.is_critical(),
            })
            .collect();
        let bluetooth_overflow_count = bt_all
            .len()
            .saturating_sub(POWER_BLUETOOTH_MAX_VISIBLE_ROWS);

        if let Some(snap) = self.power.snapshot() {
            let status_line = if !snap.has_battery {
                match lang {
                    UiLanguage::Zh => "台式机电源供电".into(),
                    UiLanguage::En => "Desktop AC Power".into(),
                }
            } else if snap.energy_saver {
                match lang {
                    UiLanguage::Zh => "Win11 节能模式已开启".into(),
                    UiLanguage::En => "Energy Saver Active".into(),
                }
            } else if snap.on_ac {
                match lang {
                    UiLanguage::Zh => "正在充电".into(),
                    UiLanguage::En => "Charging on AC".into(),
                }
            } else {
                match lang {
                    UiLanguage::Zh => "正在使用电池".into(),
                    UiLanguage::En => "On Battery".into(),
                }
            };
            let detail_line = snap.summary_subtitle(lang).unwrap_or_else(|| match lang {
                UiLanguage::Zh => "电源状态正常".into(),
                UiLanguage::En => "Power nominal".into(),
            });
            PowerRenderView {
                percent: snap.percent,
                has_battery: snap.has_battery,
                ac_online: snap.on_ac,
                energy_saver: snap.energy_saver,
                status_line,
                detail_line,
                bluetooth_section_title,
                bluetooth_devices,
                bluetooth_overflow_count,
                bluetooth_page_index,
                bluetooth_page_count,
            }
        } else {
            PowerRenderView {
                percent: 100,
                has_battery: false,
                ac_online: true,
                energy_saver: false,
                status_line: match lang {
                    UiLanguage::Zh => "电源状态检测中".into(),
                    UiLanguage::En => "Checking power status".into(),
                },
                detail_line: String::new(),
                bluetooth_section_title,
                bluetooth_devices,
                bluetooth_overflow_count,
                bluetooth_page_index,
                bluetooth_page_count,
            }
        }
    }

    pub fn build_agy_render_view(&self, now_unix_ms: i64) -> AgyRenderView {
        let lang = self.config.language;
        let snap = self.agy.snapshot();
        let is_light = self.current_palette().is_light;
        let agent_state = snap.effective_agent_state();

        let tone_rgba = |tone: AgyQuotaTone| match tone {
            AgyQuotaTone::Ok => Rgba::rgb(0x07, 0xC1, 0x60),
            AgyQuotaTone::Warning if is_light => Rgba::rgb(0xD9, 0x77, 0x06),
            AgyQuotaTone::Warning => Rgba::rgb(0xFF, 0xD6, 0x0A),
            AgyQuotaTone::Critical => Rgba::rgb(0xFF, 0x45, 0x3A),
            AgyQuotaTone::Unknown => Rgba::rgb(0x8E, 0x8E, 0x93),
        };
        let ctx_tone_rgba = |tone: AgyContextTone| match tone {
            AgyContextTone::Critical => Rgba::rgb(0xFF, 0x45, 0x3A),
            AgyContextTone::Warning if is_light => Rgba::rgb(0xD9, 0x77, 0x06),
            AgyContextTone::Warning => Rgba::rgb(0xFF, 0xD6, 0x0A),
            AgyContextTone::Normal if is_light => Rgba::rgb(0x02, 0x84, 0xC7),
            AgyContextTone::Normal => Rgba::rgb(0x38, 0xBD, 0xF8),
            AgyContextTone::Unknown => Rgba::rgb(0x8E, 0x8E, 0x93),
        };
        let category_rgba = |kind: AgyContextCategoryKind| match kind {
            AgyContextCategoryKind::ChatMessages => Rgba::rgb(0x38, 0xBD, 0xF8),
            AgyContextCategoryKind::SystemPrompt => Rgba::rgb(0xA7, 0x8B, 0xFA),
            AgyContextCategoryKind::Tools | AgyContextCategoryKind::McpTools => {
                Rgba::rgb(0x2D, 0xD4, 0xBF)
            }
            AgyContextCategoryKind::Skills | AgyContextCategoryKind::Rules => {
                Rgba::rgb(0xFB, 0xBF, 0x24)
            }
            AgyContextCategoryKind::Subagents | AgyContextCategoryKind::Plugins => {
                Rgba::rgb(0xF4, 0x72, 0xB6)
            }
            AgyContextCategoryKind::OtherInstructions | AgyContextCategoryKind::Other => {
                Rgba::rgb(0x94, 0xA3, 0xB8)
            }
        };

        let active_acc = snap.active_account();
        let model_badge = snap
            .active_model_name
            .as_deref()
            .map(shorten_model_name)
            .unwrap_or_default();

        let title = active_acc
            .map(|a| {
                let name = a.alias.as_deref().unwrap_or(a.label.as_str());
                if snap.accounts.len() > 1 {
                    format!("AGY · {name} (+{})", snap.accounts.len() - 1)
                } else {
                    format!("AGY · {name}")
                }
            })
            .unwrap_or_else(|| {
                if model_badge.is_empty() {
                    "Antigravity (AGY)".into()
                } else {
                    "Antigravity".into()
                }
            });

        let pools: Vec<AgyPoolRenderRow> = active_acc
            .map(|acc| {
                acc.pools
                    .iter()
                    .take(3)
                    .map(|p| {
                        let (pct_5h, reset_5h, tone_5h) = match &p.window_5h {
                            Some(w) => (
                                Some((w.effective_fraction.clamp(0.0, 1.0) * 100.0).round() as u8),
                                format_reset_countdown(
                                    w.reset_time_ms,
                                    w.is_reset,
                                    now_unix_ms,
                                    lang,
                                ),
                                tone_rgba(w.tone),
                            ),
                            None => (None, String::new(), Rgba::rgb(0x8E, 0x8E, 0x93)),
                        };
                        let (pct_weekly, reset_weekly, tone_weekly) = match &p.window_weekly {
                            Some(w) => (
                                Some((w.effective_fraction.clamp(0.0, 1.0) * 100.0).round() as u8),
                                format_reset_countdown(
                                    w.reset_time_ms,
                                    w.is_reset,
                                    now_unix_ms,
                                    lang,
                                ),
                                tone_rgba(w.tone),
                            ),
                            None => (None, String::new(), Rgba::rgb(0x8E, 0x8E, 0x93)),
                        };
                        AgyPoolRenderRow {
                            name: p.short_name.clone(),
                            pct_5h,
                            reset_5h,
                            tone_5h,
                            pct_weekly,
                            reset_weekly,
                            tone_weekly,
                        }
                    })
                    .collect()
            })
            .unwrap_or_default();

        // Compact optional inline quota summary (strictly secondary when quota-samples.json exists)
        let quota_summary = if pools.is_empty() {
            String::new()
        } else {
            let parts: Vec<String> = pools
                .iter()
                .filter_map(|p| {
                    if let Some(p5) = p.pct_5h {
                        Some(format!("{} {p5}% ({})", p.name, p.reset_5h))
                    } else {
                        p.pct_weekly
                            .map(|pw| format!("{} {pw}% ({})", p.name, p.reset_weekly))
                    }
                })
                .collect();
            if parts.is_empty() {
                String::new()
            } else {
                let prefix = match lang {
                    UiLanguage::Zh => "配额",
                    UiLanguage::En => "Quota",
                };
                format!("{prefix} {}", parts.join(" · "))
            }
        };

        // Context window label + burn rate / ETA / compaction (all shown without overwriting each other)
        let (
            context_label,
            context_meta_right,
            context_fraction,
            context_tone_color,
            context_slices,
            context_legend,
        ) = if let Some(ctx) = snap.context_window.as_ref().filter(|c| c.is_valid()) {
            let frac = ctx.usage_fraction();
            let pct = (frac * 100.0).round() as i32;
            let mut label = format!(
                "{} / {} ({pct}%)",
                format_tokens(ctx.used_tokens),
                format_tokens(ctx.max_context_tokens)
            );
            if let Some(lg) = &snap.latest_generation {
                let src_tag = match (lg.is_provider_reported, lang) {
                    (true, UiLanguage::Zh) => " · 实测",
                    (false, UiLanguage::Zh) => " · 估算",
                    (true, UiLanguage::En) => " · Exact",
                    (false, UiLanguage::En) => " · Est.",
                };
                label.push_str(src_tag);
            }

            let mut meta_parts: Vec<String> = Vec::new();
            if let Some(tpm) = ctx.tokens_per_minute {
                let rate = format_burn_rate(tpm);
                if !rate.is_empty() {
                    meta_parts.push(rate);
                }
            }
            if let Some(eta_s) = ctx.estimated_time_to_full_secs {
                meta_parts.push(format_eta_short(eta_s));
            }
            if let Some(saved) = ctx.last_compacted_saved_tokens.filter(|&s| s > 0) {
                meta_parts.push(match lang {
                    UiLanguage::Zh => format!("压缩 -{}", format_tokens(saved)),
                    UiLanguage::En => format!("Compact -{}", format_tokens(saved)),
                });
            }
            let meta_right = meta_parts.join(" · ");

            let mut positive_cats: Vec<_> =
                ctx.categories.iter().filter(|c| c.tokens > 0).collect();
            positive_cats.sort_by(|a, b| {
                b.tokens
                    .cmp(&a.tokens)
                    .then_with(|| (a.kind as u8).cmp(&(b.kind as u8)))
            });
            let token_counts: Vec<i64> = positive_cats.iter().map(|c| c.tokens).collect();
            let fractions = compute_agy_context_slice_fractions(&token_counts);
            let slices: Vec<AgyContextSliceRender> = positive_cats
                .iter()
                .zip(fractions)
                .map(|(c, fraction)| AgyContextSliceRender {
                    fraction,
                    color: category_rgba(c.kind),
                })
                .collect();
            let legend: Vec<AgyContextLegendItem> = positive_cats
                .iter()
                .take(4)
                .map(|c| AgyContextLegendItem {
                    label: context_category_label(c.kind, lang).into(),
                    value: format_tokens(c.tokens),
                    color: category_rgba(c.kind),
                })
                .collect();
            (
                label,
                meta_right,
                Some(frac.clamp(0.0, 1.0) as f32),
                ctx_tone_rgba(ctx.tone()),
                slices,
                legend,
            )
        } else {
            (
                String::new(),
                String::new(),
                None,
                Rgba::rgb(0x38, 0xBD, 0xF8),
                Vec::new(),
                Vec::new(),
            )
        };

        // Persisted task checklist row (retained even when idle)
        let checklist = snap.checklist.filter(|c| c.has_valid_progress()).map(|cl| {
            let pct = cl.strict_percent();
            let mut text = match lang {
                UiLanguage::Zh => format!("任务 {}/{} ({pct}%)", cl.done, cl.total),
                UiLanguage::En => format!("Tasks {}/{} ({pct}%)", cl.done, cl.total),
            };
            if cl.failed > 0 {
                text.push_str(&match lang {
                    UiLanguage::Zh => format!(" · {} 失败", cl.failed),
                    UiLanguage::En => format!(" · {} failed", cl.failed),
                });
            }
            if cl.skipped > 0 {
                text.push_str(&match lang {
                    UiLanguage::Zh => format!(" · {} 跳过", cl.skipped),
                    UiLanguage::En => format!(" · {} skipped", cl.skipped),
                });
            }
            AgyChecklistRender {
                label: text,
                progress: (pct as f32 / 100.0).clamp(0.0, 1.0),
                has_issues: cl.failed > 0,
            }
        });

        // Recency & concurrent active sessions summary
        let recency_str = snap
            .last_activity_ms
            .filter(|&ms| ms > 0)
            .map(|ms| format_recency(ms, now_unix_ms, lang));
        let mut activity_parts: Vec<String> = Vec::new();
        if let Some(rec) = &recency_str {
            activity_parts.push(match lang {
                UiLanguage::Zh => format!("最近活跃 {rec}"),
                UiLanguage::En => format!("Active {rec}"),
            });
        }
        if snap.active_session_count > 1 {
            activity_parts.push(match lang {
                UiLanguage::Zh => format!("{} 个会话运行中", snap.active_session_count),
                UiLanguage::En => format!("{} active", snap.active_session_count),
            });
        }
        let activity_summary = activity_parts.join(" · ");

        let has_data = context_fraction.is_some()
            || snap.session_stats.as_ref().is_some_and(|s| s.has_any())
            || snap
                .latest_generation
                .as_ref()
                .is_some_and(|g| g.has_usage())
            || checklist.is_some()
            || !model_badge.is_empty()
            || !pools.is_empty();

        let status_pill = match agent_state {
            AgyAgentState::Running => {
                if snap.active_session_count > 1 {
                    match lang {
                        UiLanguage::Zh => format!("运行中 · {}", snap.active_session_count),
                        UiLanguage::En => format!("Running · {}", snap.active_session_count),
                    }
                } else {
                    match lang {
                        UiLanguage::Zh => "运行中".into(),
                        UiLanguage::En => "Running".into(),
                    }
                }
            }
            AgyAgentState::WaitingForUser => match lang {
                UiLanguage::Zh => "待你确认".into(),
                UiLanguage::En => "Waiting".into(),
            },
            AgyAgentState::Idle => {
                if has_data {
                    match lang {
                        UiLanguage::Zh => "空闲".into(),
                        UiLanguage::En => "Idle".into(),
                    }
                } else {
                    String::new()
                }
            }
        };

        // Middle 3 pure-local telemetry cards (always populated when has_data is true)
        let metrics = if has_data {
            let warn_col = if is_light {
                Rgba::rgb(0xD9, 0x77, 0x06)
            } else {
                Rgba::rgb(0xFF, 0xD6, 0x0A)
            };
            let good_col = Rgba::rgb(0x07, 0xC1, 0x60);

            // Card 1: Session Activity (turns, steps, errors, recency / concurrent sessions)
            let (sess_val, sess_detail, sess_accent) = if let Some(st) = &snap.session_stats {
                let val = match lang {
                    UiLanguage::Zh => format!("{} 轮 · {} 步", st.total_turns, st.total_steps),
                    UiLanguage::En => format!("{}t · {} steps", st.total_turns, st.total_steps),
                };
                let mut det_parts: Vec<String> = Vec::new();
                if st.error_steps > 0 {
                    det_parts.push(match lang {
                        UiLanguage::Zh => format!("{} 错误", st.error_steps),
                        UiLanguage::En => format!("{} err", st.error_steps),
                    });
                }
                if snap.active_session_count > 1 {
                    det_parts.push(match lang {
                        UiLanguage::Zh => format!("{} 会话", snap.active_session_count),
                        UiLanguage::En => format!("{} active", snap.active_session_count),
                    });
                } else if let Some(rec) = &recency_str {
                    det_parts.push(rec.clone());
                }
                let acc = (st.error_steps > 0).then_some(warn_col);
                (val, det_parts.join(" · "), acc)
            } else {
                ("--".into(), recency_str.clone().unwrap_or_default(), None)
            };

            // Card 2: Prompt Cache Hit Rate (latest + session average + Exact/Est)
            let latest_rate = snap
                .latest_generation
                .as_ref()
                .and_then(|g| g.cache_hit_rate());
            let avg_rate = snap
                .session_stats
                .as_ref()
                .and_then(|s| s.avg_cache_hit_rate());
            let primary_rate = latest_rate.or(avg_rate);
            let cache_val = primary_rate
                .map(|r| format!("{}%", (r * 100.0).round() as i32))
                .unwrap_or_else(|| "--".into());
            let mut cache_det_parts: Vec<String> = Vec::new();
            if let Some(avg) = avg_rate {
                let avg_pct = (avg * 100.0).round() as i32;
                cache_det_parts.push(match lang {
                    UiLanguage::Zh => format!("均值 {avg_pct}%"),
                    UiLanguage::En => format!("Avg {avg_pct}%"),
                });
            }
            if let Some(lg) = &snap.latest_generation {
                cache_det_parts.push(match (lg.is_provider_reported, lang) {
                    (true, UiLanguage::Zh) => "实测".into(),
                    (false, UiLanguage::Zh) => "估算".into(),
                    (true, UiLanguage::En) => "Exact".into(),
                    (false, UiLanguage::En) => "Est.".into(),
                });
            }
            let cache_accent =
                primary_rate.and_then(|r| if r >= 0.70 { Some(good_col) } else { None });

            // Card 3: Output Tokens (latest turn + cumulative session total)
            let latest_out = snap
                .latest_generation
                .as_ref()
                .map(|g| g.output_tokens)
                .filter(|&v| v > 0);
            let total_out = snap
                .session_stats
                .as_ref()
                .map(|s| s.cumulative_output_tokens)
                .filter(|&v| v > 0);
            let out_val = latest_out
                .or(total_out)
                .map(format_tokens)
                .unwrap_or_else(|| "--".into());
            let out_detail = match total_out {
                Some(tot) => match lang {
                    UiLanguage::Zh => format!("累计 {}", format_tokens(tot)),
                    UiLanguage::En => format!("Total {}", format_tokens(tot)),
                },
                None => String::new(),
            };

            vec![
                AgyMetricCardRender {
                    label: match lang {
                        UiLanguage::Zh => "会话统计".into(),
                        UiLanguage::En => "Session".into(),
                    },
                    value: sess_val,
                    detail: sess_detail,
                    accent: sess_accent,
                },
                AgyMetricCardRender {
                    label: match lang {
                        UiLanguage::Zh => "缓存命中".into(),
                        UiLanguage::En => "Cache Hit".into(),
                    },
                    value: cache_val,
                    detail: cache_det_parts.join(" · "),
                    accent: cache_accent,
                },
                AgyMetricCardRender {
                    label: match lang {
                        UiLanguage::Zh => "输出 Token".into(),
                        UiLanguage::En => "Output".into(),
                    },
                    value: out_val,
                    detail: out_detail,
                    accent: None,
                },
            ]
        } else {
            Vec::new()
        };

        let empty_hint = if !snap.has_local_install {
            match lang {
                UiLanguage::Zh => {
                    "未检测到本地 Antigravity 目录 (~/.gemini/antigravity)；完全本地只读监测".into()
                }
                UiLanguage::En => {
                    "Antigravity not detected (~/.gemini/antigravity); local read-only monitor"
                        .into()
                }
            }
        } else {
            match lang {
                UiLanguage::Zh => "暂未发现本地会话数据，运行 Antigravity 后自动同步".into(),
                UiLanguage::En => {
                    "No local Antigravity conversation data yet; updates automatically".into()
                }
            }
        };

        AgyRenderView {
            title,
            model_badge,
            status_pill,
            is_running: agent_state == AgyAgentState::Running,
            agent_state,
            has_data,
            empty_hint,
            metrics,
            checklist,
            activity_summary,
            quota_summary,
            pools,
            context_label,
            context_meta_right,
            context_fraction,
            context_tone_color,
            context_slices,
            context_legend,
        }
    }

    /// Builds the expanded System Resource Monitor render view.
    pub fn build_system_monitor_render_view(&self) -> SystemMonitorRenderView {
        let lang = self.config.language;
        let snap = self.system_monitor.snapshot();
        let (cpu_pct, cpu_value, mem_pct, mem_value, mem_detail, down_text, up_text, badge) =
            if let Some(s) = snap {
                let badge = if s.has_valid_delta {
                    system_monitor_label(lang, "live")
                } else {
                    system_monitor_label(lang, "sampling")
                };
                (
                    s.cpu_percent,
                    format!("{:.0}%", s.cpu_percent.clamp(0.0, 100.0)),
                    s.memory_percent,
                    format!("{:.0}%", s.memory_percent.clamp(0.0, 100.0)),
                    format!(
                        "{} / {}",
                        format_memory_gb(s.memory_used_bytes),
                        format_memory_gb(s.memory_total_bytes)
                    ),
                    format!("↓ {}", format_rate_compact(s.net_rx_bytes_per_sec)),
                    format!("↑ {}", format_rate_compact(s.net_tx_bytes_per_sec)),
                    badge.to_string(),
                )
            } else {
                (
                    0.0,
                    "--%".to_string(),
                    0.0,
                    "--%".to_string(),
                    "-- / --".to_string(),
                    "↓ --".to_string(),
                    "↑ --".to_string(),
                    system_monitor_label(lang, "sampling").to_string(),
                )
            };
        let active_capsule_metric = self.config.system_monitor_capsule_metric;
        let capsule_toggle_label = match (active_capsule_metric, lang) {
            (SystemMonitorCapsuleMetric::Off, UiLanguage::Zh) => "胶囊: 关",
            (SystemMonitorCapsuleMetric::Off, UiLanguage::En) => "Pill: Off",
            (SystemMonitorCapsuleMetric::Cpu, UiLanguage::Zh) => "胶囊: CPU",
            (SystemMonitorCapsuleMetric::Cpu, UiLanguage::En) => "Pill: CPU",
            (SystemMonitorCapsuleMetric::Memory, UiLanguage::Zh) => "胶囊: 内存",
            (SystemMonitorCapsuleMetric::Memory, UiLanguage::En) => "Pill: RAM",
            (SystemMonitorCapsuleMetric::Network, UiLanguage::Zh) => "胶囊: 网络",
            (SystemMonitorCapsuleMetric::Network, UiLanguage::En) => "Pill: Net",
        }
        .to_string();
        SystemMonitorRenderView {
            title: system_monitor_label(lang, "title").to_string(),
            status_badge: badge,
            active_capsule_metric,
            capsule_toggle_label,
            cpu_label: system_monitor_label(lang, "cpu").to_string(),
            cpu_percent: cpu_pct,
            cpu_value_text: cpu_value,
            memory_label: system_monitor_label(lang, "memory").to_string(),
            memory_percent: mem_pct,
            memory_value_text: mem_value,
            memory_detail_text: mem_detail,
            network_label: system_monitor_label(lang, "network").to_string(),
            net_down_text: down_text,
            net_up_text: up_text,
            trend_label: system_monitor_label(lang, "trend").to_string(),
            cpu_history: self.system_monitor.cpu_history(),
            memory_history: self.system_monitor.memory_history(),
        }
    }

    /// Returns the target expanded body height (DIP) for the currently resolved panel.
    pub fn expanded_target_height(&self) -> f64 {
        match self.resolve_expanded_panel() {
            ExpandedPanel::AgyQuota => EXPANDED_HEIGHT_AGY,
            ExpandedPanel::SystemMonitor => EXPANDED_HEIGHT_SYSTEM_MONITOR,
            ExpandedPanel::Power
                if self.config.bluetooth_battery_enabled
                    && self.config.is_provider_enabled("power", true) =>
            {
                power_panel_expanded_height(self.bluetooth_battery.devices().len())
            }
            _ => EXPANDED_HEIGHT,
        }
    }

    /// Syncs `IslandAnimator`'s expanded panel height with the active panel.
    pub fn sync_expanded_height(&mut self) {
        let target_h = self.expanded_target_height();
        self.animator
            .set_expanded_height(target_h, self.reduced_motion);
    }

    #[allow(clippy::too_many_arguments)]
    pub fn show_transient_notice<F>(
        &mut self,
        id: &str,
        glyph: &str,
        title: &str,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.show_transient_notice_for(
            id,
            glyph,
            title,
            2_200,
            now_ms,
            now_unix_secs,
            now_unix_ms,
            out,
            measure_pill_width,
        );
    }

    #[allow(clippy::too_many_arguments)]
    pub fn show_transient_notice_for<F>(
        &mut self,
        id: &str,
        glyph: &str,
        title: &str,
        duration_ms: u64,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        let mut act = IslandActivity::new(id, "notice", title);
        act.priority = ActivityPriority::High;
        act.glyph = glyph.to_string();
        act.wants_main_slot = true;
        act.auto_dismiss_after_ms = Some(duration_ms);
        if self.scheduler.upsert("notice", act, now_ms).is_some() {
            if matches!(
                self.animator.visual_state(),
                IslandVisualState::Dot | IslandVisualState::Pill
            ) {
                let target_w =
                    self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
                self.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    self.reduced_motion,
                );
            }
            out.sync_expiry_timer = true;
            out.notify_visual_change = true;
        }
    }

    pub fn handle_hotkey<F>(
        &mut self,
        kind: HotkeyKind,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.last_now_ms = now_ms;
        match kind {
            HotkeyKind::Expand => {
                let next = match self.animator.visual_state() {
                    IslandVisualState::Expanded => IslandVisualState::Pill,
                    _ => IslandVisualState::Expanded,
                };
                if next == IslandVisualState::Pill {
                    self.clear_split_pin(now_ms, out);
                }
                self.is_hidden = false;
                self.expanded_by_hover = false;
                self.wake_from_dot_if_needed(out);
                if next == IslandVisualState::Expanded
                    && self.resolve_expanded_panel() == ExpandedPanel::Screenshots
                {
                    out.ensure_gallery_thumbs = true;
                }
                let target_w = if next == IslandVisualState::Expanded {
                    EXPANDED_DEFAULT_WIDTH_DIP
                } else {
                    self.pill_target_width_with(now_unix_secs, now_unix_ms, &measure_pill_width)
                };
                self.animator
                    .set_visual_state(next, target_w, false, self.reduced_motion);
                out.update_visibility = true;
                out.notify_visual_change = true;
            }
            HotkeyKind::Dot => {
                self.clear_split_pin(now_ms, out);
                self.config.dot_mode = !self.config.dot_mode;
                out.save_config = true;
                self.expanded_by_hover = false;
                let next = if self.config.dot_mode {
                    IslandVisualState::Dot
                } else {
                    IslandVisualState::Pill
                };
                let target_w =
                    self.pill_target_width_with(now_unix_secs, now_unix_ms, &measure_pill_width);
                self.animator
                    .set_visual_state(next, target_w, false, self.reduced_motion);
                out.notify_visual_change = true;
            }
            HotkeyKind::Hide => {
                self.clear_split_pin(now_ms, out);
                self.is_hidden = !self.is_hidden;
                out.update_visibility = true;
            }
            HotkeyKind::ToggleDnd => {
                self.toggle_manual_dnd(now_ms, out);
            }
            HotkeyKind::Screenshot => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        &measure_pill_width,
                    );
                } else if !self.is_capturing {
                    if self.countdown_remaining_s.is_some() {
                        self.cancel_countdown(
                            false,
                            now_ms,
                            now_unix_secs,
                            now_unix_ms,
                            out,
                            &measure_pill_width,
                        );
                    }
                    out.launch_screenshot = true;
                }
            }
            HotkeyKind::ScreenshotFullScreen => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        &measure_pill_width,
                    );
                } else if !self.is_capturing {
                    if self.countdown_remaining_s.is_some() {
                        self.cancel_countdown(
                            false,
                            now_ms,
                            now_unix_secs,
                            now_unix_ms,
                            out,
                            &measure_pill_width,
                        );
                    }
                    out.launch_fullscreen_screenshot = true;
                }
            }
            HotkeyKind::ScreenshotActiveWindow => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        &measure_pill_width,
                    );
                } else if !self.is_capturing {
                    if self.countdown_remaining_s.is_some() {
                        self.cancel_countdown(
                            false,
                            now_ms,
                            now_unix_secs,
                            now_unix_ms,
                            out,
                            &measure_pill_width,
                        );
                    }
                    out.launch_active_window_screenshot = true;
                }
            }
            HotkeyKind::ScreenshotRepeatLast => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        &measure_pill_width,
                    );
                } else if let Some(last_region) = self.config.screenshot.last_region {
                    if !self.is_capturing {
                        if self.countdown_remaining_s.is_some() {
                            self.cancel_countdown(
                                false,
                                now_ms,
                                now_unix_secs,
                                now_unix_ms,
                                out,
                                &measure_pill_width,
                            );
                        }
                        out.launch_repeat_screenshot = Some(last_region);
                    }
                } else {
                    if self.is_hidden {
                        self.is_hidden = false;
                        out.update_visibility = true;
                    }
                    let msg = match self.config.language {
                        UiLanguage::Zh => "尚无上次截图区域",
                        UiLanguage::En => "No previous screenshot region",
                    };
                    self.show_transient_notice(
                        "shot:repeat:none",
                        "\u{F406}",
                        msg,
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        &measure_pill_width,
                    );
                }
            }
            HotkeyKind::ScreenshotDelayed => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        &measure_pill_width,
                    );
                } else if self.countdown_remaining_s.is_some() {
                    self.cancel_countdown(
                        true,
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        &measure_pill_width,
                    );
                } else if !self.is_capturing {
                    let secs = self.config.screenshot.delayed_seconds.clamp(1, 15);
                    self.countdown_total_s = secs;
                    self.countdown_remaining_s = Some(secs);
                    out.timers_to_set.push((TIMER_SHOT_COUNTDOWN, 1_000));
                    self.update_countdown_activity(
                        secs,
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        &measure_pill_width,
                    );
                }
            }
            HotkeyKind::ScreenshotPinClipboard => {
                if !self.config.screenshot.enabled {
                    self.show_screenshot_disabled_notice(
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        &measure_pill_width,
                    );
                } else if !self.is_capturing {
                    if self.countdown_remaining_s.is_some() {
                        self.cancel_countdown(
                            false,
                            now_ms,
                            now_unix_secs,
                            now_unix_ms,
                            out,
                            &measure_pill_width,
                        );
                    }
                    out.pin_clipboard = true;
                }
            }
            HotkeyKind::Settings => {
                out.open_settings = true;
            }
            HotkeyKind::Clipboard => {
                self.open_or_toggle_panel(
                    ExpandedPanel::ShelfClipboard,
                    now_unix_secs,
                    now_unix_ms,
                    out,
                    &measure_pill_width,
                );
            }
            HotkeyKind::Files => {
                self.open_or_toggle_panel(
                    ExpandedPanel::ShelfFiles,
                    now_unix_secs,
                    now_unix_ms,
                    out,
                    &measure_pill_width,
                );
            }
        }
    }

    pub fn show_screenshot_disabled_notice<F>(
        &mut self,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        if self.is_hidden {
            self.is_hidden = false;
            out.update_visibility = true;
        }
        let msg = match self.config.language {
            UiLanguage::Zh => "截图功能已在配置中禁用",
            UiLanguage::En => "Screenshot is disabled in config",
        };
        self.show_transient_notice(
            "shot:disabled",
            "\u{E7BA}",
            msg,
            now_ms,
            now_unix_secs,
            now_unix_ms,
            out,
            measure_pill_width,
        );
    }

    pub fn update_countdown_activity<F>(
        &mut self,
        remaining_s: u8,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        if self.is_hidden {
            self.is_hidden = false;
            out.update_visibility = true;
        }
        let title = match self.config.language {
            UiLanguage::Zh => format!("{remaining_s}s 后截图"),
            UiLanguage::En => format!("Capture in {remaining_s}s"),
        };
        let sub = match self.config.language {
            UiLanguage::Zh => "再按快捷键可取消",
            UiLanguage::En => "Press again to cancel",
        };
        let total = self.countdown_total_s.max(1) as f64;
        let done = (total - remaining_s as f64).clamp(0.0, total);
        let mut act = IslandActivity::new("shot:countdown", "countdown", title);
        act.priority = ActivityPriority::High;
        act.glyph = "\u{E916}".to_string();
        act.subtitle = Some(sub.to_string());
        act.progress = Some((done / total).clamp(0.0, 1.0));
        act.wants_main_slot = true;

        if self.scheduler.upsert("countdown", act, now_ms).is_some() {
            if matches!(
                self.animator.visual_state(),
                IslandVisualState::Dot | IslandVisualState::Pill
            ) {
                let target_w =
                    self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
                self.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    self.reduced_motion,
                );
            }
            out.notify_visual_change = true;
        }
    }

    pub fn cancel_countdown<F>(
        &mut self,
        notify: bool,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.countdown_remaining_s = None;
        out.timers_to_kill.push(TIMER_SHOT_COUNTDOWN);
        let _ = self.scheduler.clear("countdown", now_ms);
        if notify {
            let msg = match self.config.language {
                UiLanguage::Zh => "已取消延时截图",
                UiLanguage::En => "Delayed screenshot cancelled",
            };
            self.show_transient_notice(
                "shot:countdown:cancel",
                "\u{E711}",
                msg,
                now_ms,
                now_unix_secs,
                now_unix_ms,
                out,
                measure_pill_width,
            );
        } else {
            if self.config.dot_mode
                && !self.scheduler.peek_set().is_split()
                && self
                    .scheduler
                    .peek_main()
                    .is_some_and(|m| m.provider_id == "clock")
                && self.animator.visual_state() == IslandVisualState::Pill
            {
                self.animator.set_visual_state(
                    IslandVisualState::Dot,
                    DOT_WIDTH,
                    false,
                    self.reduced_motion,
                );
            } else if self.animator.visual_state() == IslandVisualState::Pill {
                let target_w =
                    self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
                self.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    self.reduced_motion,
                );
            }
            out.notify_visual_change = true;
        }
    }

    pub fn tick_screenshot_countdown<F>(
        &mut self,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        if let Some(rem) = self.countdown_remaining_s {
            if rem <= 1 {
                self.cancel_countdown(
                    false,
                    now_ms,
                    now_unix_secs,
                    now_unix_ms,
                    out,
                    measure_pill_width,
                );
                out.launch_screenshot = true;
            } else {
                let next_rem = rem - 1;
                self.countdown_remaining_s = Some(next_rem);
                self.update_countdown_activity(
                    next_rem,
                    now_ms,
                    now_unix_secs,
                    now_unix_ms,
                    out,
                    measure_pill_width,
                );
            }
        } else {
            out.timers_to_kill.push(TIMER_SHOT_COUNTDOWN);
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_screenshot_capsule<F>(
        &mut self,
        res: CaptureResult,
        gallery_path: Option<PathBuf>,
        pinned: bool,
        pin_failed: bool,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        let selection_px = res.selection_px;
        self.config.screenshot.last_region = Some(selection_px);
        if !res.updated_tool_styles.is_empty() {
            self.config.screenshot.tool_styles = res.updated_tool_styles;
        }
        out.save_config = true;

        self.screenshot_rev = self.screenshot_rev.saturating_add(1);
        self.screenshot_thumb = if res.thumbnail_w > 0 && res.thumbnail_h > 0 {
            Some(ThumbnailPreview {
                revision: self.screenshot_rev,
                width: res.thumbnail_w,
                height: res.thumbnail_h,
                bgra: Arc::from(res.thumbnail_bgra),
            })
        } else {
            None
        };

        self.screenshot_drag_file = res.drag_file_path.or_else(|| gallery_path.clone());

        if let Some(ref gp) = gallery_path
            && let Some(entry_id) = self.shelf.push_screenshot(
                &gp.to_string_lossy(),
                res.width,
                res.height,
                now_unix_secs,
            )
        {
            if let Some(thumb) = self.screenshot_thumb.clone() {
                self.gallery_thumbs.insert(entry_id, thumb);
            }
            let valid_ids: Vec<u64> = self.shelf.screenshots.iter().map(|s| s.id).collect();
            self.gallery_thumbs.retain(|k, _| valid_ids.contains(k));
            self.storage_pagers
                .reset_panel(StoragePanelKind::Screenshots);
            out.save_shelf = true;
        }

        self.active_export_meta = None;
        let title = match self.config.language {
            UiLanguage::Zh => format!("截图 {}×{}", res.width, res.height),
            UiLanguage::En => format!("Shot {}×{}", res.width, res.height),
        };
        let saved = res.saved_path.is_some();
        let copied = res.copied_to_clipboard;
        let copy_failed = res.copy_attempted && !copied;
        let has_drag = self.screenshot_drag_file.is_some();
        let subtitle = format_screenshot_capsule_subtitle(
            self.config.language,
            pinned,
            pin_failed,
            res.save_attempted,
            res.save_failed,
            saved,
            copied,
            copy_failed,
            has_drag,
        );

        self.present_screenshot_activity(
            title,
            subtitle,
            now_ms,
            now_unix_secs,
            now_unix_ms,
            out,
            measure_pill_width,
        );
    }

    /// Phase 1 of two-phase async screenshot capsule presentation: immediately updates
    /// `last_region`, `tool_styles`, planned drag path, and shows a transitional capsule so the
    /// overlay can exit in <4ms while `dland-io-worker` encodes, thumbnails, and persists.
    #[allow(clippy::too_many_arguments)]
    pub fn apply_screenshot_capsule_pending<F>(
        &mut self,
        export_id: u64,
        selection_px: RectI32,
        width: u32,
        height: u32,
        updated_tool_styles: HashMap<String, dland_core::config::ToolStylePreset>,
        planned_drag_path: Option<PathBuf>,
        copy_attempted: bool,
        save_attempted: bool,
        pinned: bool,
        pin_failed: bool,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.config.screenshot.last_region = Some(selection_px);
        if !updated_tool_styles.is_empty() {
            self.config.screenshot.tool_styles = updated_tool_styles;
        }
        out.save_config = true;

        self.screenshot_rev = self.screenshot_rev.saturating_add(1);
        self.screenshot_thumb = None;
        self.screenshot_drag_file = planned_drag_path;
        self.active_export_meta = Some(ActiveExportCapsuleMeta {
            export_id,
            width,
            height,
            pinned,
            pin_failed,
            save_attempted,
            save_failed: false,
            saved: false,
            copy_attempted,
        });

        let title = match self.config.language {
            UiLanguage::Zh => format!("截图 {width}×{height}"),
            UiLanguage::En => format!("Shot {width}×{height}"),
        };
        let subtitle = if pinned {
            match (self.config.language, pin_failed) {
                (UiLanguage::Zh, true) => "置顶贴图失败",
                (UiLanguage::Zh, false) => "已置顶贴图 · 处理中…",
                (UiLanguage::En, true) => "Pin window failed",
                (UiLanguage::En, false) => "Pinned · Exporting…",
            }
        } else {
            match self.config.language {
                UiLanguage::Zh => "正在导出…",
                UiLanguage::En => "Exporting…",
            }
        };

        self.present_screenshot_activity(
            title,
            subtitle,
            now_ms,
            now_unix_secs,
            now_unix_ms,
            out,
            measure_pill_width,
        );
    }

    /// Phase 2 of two-phase async screenshot capsule presentation: records the persisted gallery
    /// entry and thumbnail, and if `completion.export_id` is still the active capsule, upgrades
    /// its thumbnail, drag path, and final subtitle.
    #[allow(clippy::too_many_arguments)]
    pub fn apply_screenshot_export_completion<F>(
        &mut self,
        completion: ScreenshotExportCompletion,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.screenshot_rev = self.screenshot_rev.saturating_add(1);
        let thumb_preview = completion.thumbnail.and_then(|(tw, th, tbgra)| {
            (tw > 0 && th > 0).then(|| ThumbnailPreview {
                revision: self.screenshot_rev,
                width: tw,
                height: th,
                bgra: Arc::from(tbgra),
            })
        });

        let resolved_drag = completion
            .saved_path
            .clone()
            .or_else(|| completion.gallery_path.clone());

        if let Some(ref gp) = completion.gallery_path
            && let Some(entry_id) = self.shelf.push_screenshot(
                &gp.to_string_lossy(),
                completion.width,
                completion.height,
                now_unix_secs,
            )
        {
            if let Some(thumb) = thumb_preview.clone() {
                self.gallery_thumbs.insert(entry_id, thumb);
            }
            let valid_ids: Vec<u64> = self.shelf.screenshots.iter().map(|s| s.id).collect();
            self.gallery_thumbs.retain(|k, _| valid_ids.contains(k));
            self.storage_pagers
                .reset_panel(StoragePanelKind::Screenshots);
            out.save_shelf = true;
        }

        let is_active = self
            .active_export_meta
            .as_ref()
            .is_some_and(|m| m.export_id == completion.export_id);
        if !is_active {
            return;
        }

        self.screenshot_thumb = thumb_preview;
        self.screenshot_drag_file = resolved_drag;
        let saved = completion.saved_path.is_some();
        if let Some(meta) = self.active_export_meta.as_mut() {
            meta.save_failed = completion.save_failed;
            meta.saved = saved;
        }

        let title = match self.config.language {
            UiLanguage::Zh => format!("截图 {}×{}", completion.width, completion.height),
            UiLanguage::En => format!("Shot {}×{}", completion.width, completion.height),
        };
        let has_drag = self.screenshot_drag_file.is_some();
        let subtitle = if completion.copy_in_progress && !completion.pinned && !saved {
            match self.config.language {
                UiLanguage::Zh => "正在写入剪贴板…",
                UiLanguage::En => "Copying to clipboard…",
            }
        } else {
            let copy_failed = completion.copy_attempted && !completion.copied_to_clipboard;
            format_screenshot_capsule_subtitle(
                self.config.language,
                completion.pinned,
                completion.pin_failed,
                completion.save_attempted,
                completion.save_failed,
                saved,
                completion.copied_to_clipboard,
                copy_failed,
                has_drag,
            )
        };

        self.present_screenshot_activity(
            title,
            subtitle,
            now_ms,
            now_unix_secs,
            now_unix_ms,
            out,
            measure_pill_width,
        );
    }

    /// Updates the active screenshot capsule subtitle when a deferred `WM_TIMER` clipboard retry
    /// finishes (committed or failed).
    #[allow(clippy::too_many_arguments)]
    pub fn update_screenshot_export_copy_status<F>(
        &mut self,
        export_id: u64,
        copied: bool,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        let Some(meta) = self.active_export_meta.clone() else {
            return;
        };
        if meta.export_id != export_id {
            return;
        }
        let title = match self.config.language {
            UiLanguage::Zh => format!("截图 {}×{}", meta.width, meta.height),
            UiLanguage::En => format!("Shot {}×{}", meta.width, meta.height),
        };
        let has_drag = self.screenshot_drag_file.is_some();
        let copy_failed = meta.copy_attempted && !copied;
        let subtitle = format_screenshot_capsule_subtitle(
            self.config.language,
            meta.pinned,
            meta.pin_failed,
            meta.save_attempted,
            meta.save_failed,
            meta.saved,
            copied,
            copy_failed,
            has_drag,
        );
        self.present_screenshot_activity(
            title,
            subtitle,
            now_ms,
            now_unix_secs,
            now_unix_ms,
            out,
            measure_pill_width,
        );
    }

    #[allow(clippy::too_many_arguments)]
    fn present_screenshot_activity<F>(
        &mut self,
        title: String,
        subtitle: &str,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        let mut act =
            IslandActivity::new(format!("shot:{}", self.screenshot_rev), "screenshot", title);
        act.priority = ActivityPriority::High;
        act.glyph = "\u{EB9F}".to_string();
        act.subtitle = Some(subtitle.to_string());
        act.wants_main_slot = true;
        act.auto_dismiss_after_ms = Some(12_000);

        if self.is_hidden {
            self.is_hidden = false;
            out.update_visibility = true;
        }
        // Automatically switch active module to Screenshots whenever a new screenshot lands.
        if self.config.screenshot.enabled {
            self.active_panel = ExpandedPanel::Screenshots;
        }
        if self.scheduler.upsert("screenshot", act, now_ms).is_some() {
            if matches!(
                self.animator.visual_state(),
                IslandVisualState::Dot | IslandVisualState::Pill
            ) {
                let target_w =
                    self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
                self.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    self.reduced_motion,
                );
            }
            out.sync_expiry_timer = true;
            out.notify_visual_change = true;
        }
        out.raise_topmost = true;
    }

    pub fn open_or_toggle_panel<F>(
        &mut self,
        panel: ExpandedPanel,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.clear_split_pin(self.last_now_ms, out);
        if self.is_hidden {
            self.is_hidden = false;
            out.update_visibility = true;
        }
        let rm = self.reduced_motion;
        let already_showing = self.animator.visual_state() == IslandVisualState::Expanded
            && self.resolve_expanded_panel() == panel;
        // Keep `active_panel` sticky on collapse so the Pill stays on the user's selected view
        // (e.g. Music, Weather, Screenshots, Clipboard, Files, AGY) instead of jumping back to Date.
        self.active_panel = panel;
        if already_showing {
            self.expanded_by_hover = false;
            let target_w =
                self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
            self.animator
                .set_visual_state(IslandVisualState::Pill, target_w, false, rm);
        } else {
            self.expanded_by_hover = false;
            self.wake_from_dot_if_needed(out);
            if panel == ExpandedPanel::Weather {
                out.refresh_weather_forecast = true;
            } else if panel == ExpandedPanel::Media {
                out.queue_provider_poll(ProviderPollRequest {
                    poll_audio_devices: true,
                    ..Default::default()
                });
            } else if panel == ExpandedPanel::Power
                && self.config.bluetooth_battery_enabled
                && self.config.is_provider_enabled("power", true)
            {
                out.refresh_bluetooth_battery = true;
            } else if panel == ExpandedPanel::SystemMonitor && self.config.system_monitor_enabled {
                let prev_mask = self.system_monitor_poll_plan().0;
                let added = SystemMonitorSampleMask::ALL.newly_enabled(prev_mask);
                self.system_monitor.reset_baseline_for_mask(added);
                out.queue_provider_poll(ProviderPollRequest {
                    system_monitor_mask: SystemMonitorSampleMask::ALL,
                    ..Default::default()
                });
            } else if panel == ExpandedPanel::AgyQuota {
                out.refresh_agy_force = true;
            } else if panel == ExpandedPanel::Screenshots {
                self.storage_pagers
                    .reset_panel(StoragePanelKind::Screenshots);
                out.ensure_gallery_thumbs = true;
            } else if panel == ExpandedPanel::ShelfClipboard {
                self.storage_pagers.reset_panel(StoragePanelKind::Clipboard);
            } else if panel == ExpandedPanel::ShelfFiles {
                self.storage_pagers.reset_panel(StoragePanelKind::Files);
            }
            self.sync_expanded_height();
            self.animator.set_visual_state(
                IslandVisualState::Expanded,
                EXPANDED_DEFAULT_WIDTH_DIP,
                false,
                rm,
            );
        }
        out.sync_poll_timers = true;
        out.notify_visual_change = true;
    }

    pub fn sync_media_cover_cache(&mut self) {
        let Some(snap) = self.media.latest() else {
            self.cover_thumb = None;
            self.cover_key.clear();
            return;
        };
        let key = format!("{}|{}|{}", snap.source_app_id, snap.title, snap.artist);
        if key == self.cover_key && self.cover_thumb.is_some() == snap.cover.is_some() {
            return;
        }
        self.cover_key = key;
        if let Some(cover) = &snap.cover {
            self.cover_rev = self.cover_rev.saturating_add(1);
            self.cover_thumb = Some(ThumbnailPreview {
                revision: self.cover_rev,
                width: cover.width,
                height: cover.height,
                bgra: Arc::from(cover.bgra_premul.clone()),
            });
        } else {
            self.cover_thumb = None;
        }
    }

    /// Reconciles media playback handoff (switching from screenshots/idle to Media on Play),
    /// cover cache synchronization, scheduler upsert/clear, and sticky panel auto-reset when
    /// media stops while collapsed. Returns `true` if visual state became dirty.
    pub fn reconcile_media_state(
        &mut self,
        was_playing: bool,
        media_changed: bool,
        now_ms: u64,
        now_unix_ms: i64,
    ) -> bool {
        let mut visual_dirty = false;
        let now_playing = self
            .media
            .latest()
            .is_some_and(|s| s.playback == MediaPlaybackState::Playing);
        if !was_playing && now_playing && self.config.media_enabled {
            let _ = self.scheduler.clear("screenshot", now_ms);
            self.active_panel = ExpandedPanel::Media;
            visual_dirty = true;
        }
        let cover_mismatch = self
            .media
            .latest()
            .is_some_and(|s| s.cover.is_some() != self.cover_thumb.is_some());
        if media_changed || cover_mismatch {
            self.sync_media_cover_cache();
        }
        self.last_media_lyric_pair = self.media.current_lyric_pair(&self.config, now_unix_ms);
        if let Some(media_act) = self.media.to_activity(&self.config, now_unix_ms) {
            if self.scheduler.upsert("media", media_act, now_ms).is_some() {
                visual_dirty = true;
            }
        } else if self.scheduler.clear("media", now_ms).is_some() {
            if self.active_panel == ExpandedPanel::Media
                && self.animator.visual_state() != IslandVisualState::Expanded
            {
                self.active_panel = ExpandedPanel::Auto;
            }
            visual_dirty = true;
        }
        visual_dirty
    }

    /// Handles clicks on interactive controls inside expanded Media, Screenshot Gallery, or Shelf cards.
    /// Returns `true` if a sub-control consumed the click (so the island stays expanded).
    #[allow(clippy::too_many_arguments)]
    pub fn handle_expanded_body_click<F>(
        &mut self,
        x_px: i32,
        y_px: i32,
        xd: f64,
        yd: f64,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) -> bool
    where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        if self.animator.visual_state() != IslandVisualState::Expanded {
            return false;
        }
        let body = self.animator.body_rect();
        match self.resolve_expanded_panel() {
            ExpandedPanel::Media => {
                let mc = compute_media_controls_layout(body);
                if mc.prev.contains(xd, yd) {
                    out.media_commands.push(MediaCommand::Previous);
                    return true;
                }
                if mc.play_pause.contains(xd, yd) {
                    out.media_commands.push(MediaCommand::PlayPause);
                    return true;
                }
                if mc.next.contains(xd, yd) {
                    out.media_commands.push(MediaCommand::Next);
                    return true;
                }
                if mc.output_pill.contains(xd, yd) {
                    self.cycle_audio_output_device(
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        measure_pill_width,
                    );
                    return true;
                }
                false
            }
            ExpandedPanel::Screenshots => {
                let range = self.storage_pagers.screenshots.visible_range(
                    self.shelf.screenshots.len(),
                    SCREENSHOT_GALLERY_VISIBLE_CARDS,
                );
                let layout = compute_screenshot_gallery_layout(body, range.len());
                if layout.clear_btn.contains(xd, yd) {
                    if self.shelf.clear_unpinned_screenshots() {
                        let keep: Vec<u64> = self.shelf.screenshots.iter().map(|s| s.id).collect();
                        self.gallery_thumbs.retain(|k, _| keep.contains(k));
                        if self.shelf.screenshots.is_empty() {
                            let _ = self.scheduler.clear("screenshot", now_ms);
                        }
                        self.storage_pagers.screenshots.clamp(
                            self.shelf.screenshots.len(),
                            SCREENSHOT_GALLERY_VISIBLE_CARDS,
                        );
                        out.ensure_gallery_thumbs = true;
                        out.save_shelf = true;
                        out.render_now = true;
                    }
                    return true;
                }
                for (idx, card) in layout.cards.iter().enumerate() {
                    let Some(entry) = self.shelf.screenshots.get(range.start + idx).cloned() else {
                        continue;
                    };
                    if card.pin_btn.contains(xd, yd) {
                        self.shelf.toggle_pin_screenshot(entry.id);
                        out.save_shelf = true;
                        out.render_now = true;
                        return true;
                    }
                    if card.del_btn.contains(xd, yd) {
                        self.shelf.delete_screenshot(entry.id);
                        self.gallery_thumbs.remove(&entry.id);
                        if self.shelf.screenshots.is_empty() {
                            let _ = self.scheduler.clear("screenshot", now_ms);
                        }
                        self.storage_pagers.screenshots.clamp(
                            self.shelf.screenshots.len(),
                            SCREENSHOT_GALLERY_VISIBLE_CARDS,
                        );
                        out.ensure_gallery_thumbs = true;
                        out.save_shelf = true;
                        out.render_now = true;
                        return true;
                    }
                    if card.card.contains(xd, yd) {
                        let path = PathBuf::from(&entry.path);
                        self.pending_drag_start = Some((x_px, y_px));
                        self.pending_drag_file = Some(path.clone());
                        self.pending_click_action = Some(PendingClickAction::CopyScreenshot(path));
                        out.set_capture = true;
                        return true;
                    }
                }
                false
            }
            ExpandedPanel::ShelfClipboard => {
                let range = self
                    .storage_pagers
                    .clipboard
                    .visible_range(self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS);
                let layout = compute_shelf_panel_layout(body, range.len());
                if layout.clear_btn.contains(xd, yd) {
                    if self.shelf.clear_unpinned_clipboard() {
                        self.storage_pagers
                            .clipboard
                            .clamp(self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS);
                        out.save_shelf = true;
                        out.sync_shelf_expiry_timer = true;
                        out.render_now = true;
                    }
                    return true;
                }
                for (idx, row) in layout.rows.iter().enumerate() {
                    let Some(entry) = self.shelf.clipboard.get(range.start + idx).cloned() else {
                        continue;
                    };
                    if row.pin_btn.contains(xd, yd) {
                        let was_pinned = entry.pinned;
                        self.shelf.toggle_pin_clipboard(entry.id);
                        if !was_pinned {
                            self.storage_pagers.clipboard.reset();
                        } else {
                            self.storage_pagers
                                .clipboard
                                .clamp(self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS);
                        }
                        out.save_shelf = true;
                        out.sync_shelf_expiry_timer = true;
                        out.render_now = true;
                        return true;
                    }
                    if row.del_btn.contains(xd, yd) {
                        self.shelf.delete_clipboard(entry.id);
                        self.storage_pagers
                            .clipboard
                            .clamp(self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS);
                        out.save_shelf = true;
                        out.sync_shelf_expiry_timer = true;
                        out.render_now = true;
                        return true;
                    }
                    if row.row.contains(xd, yd) {
                        out.write_clipboard_text = Some(entry.text);
                        return true;
                    }
                }
                false
            }
            ExpandedPanel::ShelfFiles => {
                let range = self
                    .storage_pagers
                    .files
                    .visible_range(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
                let layout = compute_shelf_panel_layout(body, range.len());
                if layout.clear_btn.contains(xd, yd) {
                    if self.shelf.clear_unpinned_files() {
                        self.storage_pagers
                            .files
                            .clamp(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
                        out.save_shelf = true;
                        out.sync_shelf_expiry_timer = true;
                        out.render_now = true;
                    }
                    return true;
                }
                for (idx, row) in layout.rows.iter().enumerate() {
                    let Some(entry) = self.shelf.files.get(range.start + idx).cloned() else {
                        continue;
                    };
                    if row.pin_btn.contains(xd, yd) {
                        self.shelf.toggle_pin_file(entry.id);
                        out.save_shelf = true;
                        out.sync_shelf_expiry_timer = true;
                        out.render_now = true;
                        return true;
                    }
                    if row.del_btn.contains(xd, yd) {
                        self.shelf.delete_file(entry.id);
                        self.storage_pagers
                            .files
                            .clamp(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
                        out.save_shelf = true;
                        out.sync_shelf_expiry_timer = true;
                        out.render_now = true;
                        return true;
                    }
                    if row.row.contains(xd, yd) {
                        let path = PathBuf::from(&entry.path);
                        self.pending_drag_start = Some((x_px, y_px));
                        self.pending_drag_file = Some(path.clone());
                        self.pending_click_action = Some(PendingClickAction::OpenFile(path));
                        out.set_capture = true;
                        return true;
                    }
                }
                false
            }
            ExpandedPanel::Power => {
                let bt_total = self.visible_bluetooth_device_count();
                let has_battery = self.power.snapshot().is_some_and(|s| s.has_battery);
                let page_count =
                    StoragePager::page_count(bt_total, POWER_BLUETOOTH_MAX_VISIBLE_ROWS);
                let layout =
                    compute_power_panel_layout(body, has_battery, bt_total > 0, page_count);
                if layout.refresh_btn.contains(xd, yd) {
                    out.refresh_bluetooth_battery = true;
                    out.render_now = true;
                    return true;
                }
                if layout.settings_btn.contains(xd, yd) {
                    out.launch_system_target = Some(if bt_total > 0 {
                        SystemLaunchTarget::BluetoothSettings
                    } else {
                        SystemLaunchTarget::PowerSettings
                    });
                    return true;
                }
                if layout.bt_page_badge.is_some_and(|r| r.contains(xd, yd)) {
                    if self
                        .bluetooth_pager
                        .next_page_wrap(bt_total, POWER_BLUETOOTH_MAX_VISIBLE_ROWS)
                    {
                        out.render_now = true;
                    }
                    return true;
                }
                false
            }
            ExpandedPanel::SystemMonitor => {
                let layout = compute_system_monitor_panel_layout(body);
                if layout.task_manager_btn.contains(xd, yd) {
                    out.launch_system_target = Some(SystemLaunchTarget::TaskManager);
                    return true;
                }
                if layout.capsule_toggle_btn.contains(xd, yd) {
                    let next = match self.config.system_monitor_capsule_metric {
                        SystemMonitorCapsuleMetric::Off => SystemMonitorCapsuleMetric::Cpu,
                        SystemMonitorCapsuleMetric::Cpu => SystemMonitorCapsuleMetric::Memory,
                        SystemMonitorCapsuleMetric::Memory => SystemMonitorCapsuleMetric::Network,
                        SystemMonitorCapsuleMetric::Network => SystemMonitorCapsuleMetric::Off,
                    };
                    self.set_system_monitor_capsule_metric(next, now_ms, out);
                    return true;
                }
                let card_metric = if layout.cpu_card.contains(xd, yd) {
                    Some(SystemMonitorCapsuleMetric::Cpu)
                } else if layout.memory_card.contains(xd, yd) {
                    Some(SystemMonitorCapsuleMetric::Memory)
                } else if layout.network_card.contains(xd, yd) {
                    Some(SystemMonitorCapsuleMetric::Network)
                } else {
                    None
                };
                if let Some(target_metric) = card_metric {
                    let next = if self.config.system_monitor_capsule_metric == target_metric {
                        SystemMonitorCapsuleMetric::Off
                    } else {
                        target_metric
                    };
                    self.set_system_monitor_capsule_metric(next, now_ms, out);
                    return true;
                }
                false
            }
            ExpandedPanel::Weather => {
                let layout = compute_weather_panel_layout(body, self.config.weather_enabled);
                if !self.config.weather_enabled {
                    if layout.open_settings_btn.is_some_and(|r| r.contains(xd, yd)) {
                        out.open_settings = true;
                        out.open_settings_tab = Some(SettingsTab::ShelfWeather);
                        return true;
                    }
                    return false;
                }
                if layout.refresh_btn.is_some_and(|r| r.contains(xd, yd)) {
                    out.refresh_weather_force = true;
                    out.render_now = true;
                    return true;
                }
                if layout.settings_btn.is_some_and(|r| r.contains(xd, yd)) {
                    out.open_settings = true;
                    out.open_settings_tab = Some(SettingsTab::ShelfWeather);
                    return true;
                }
                false
            }
            ExpandedPanel::AgyQuota => {
                let layout = compute_agy_panel_layout(body, 0, true, false, 0);
                if layout.refresh_btn.contains(xd, yd) {
                    out.refresh_agy_force = true;
                    out.render_now = true;
                    return true;
                }
                if layout.settings_btn.contains(xd, yd) {
                    out.open_settings = true;
                    out.open_settings_tab = Some(SettingsTab::Appearance);
                    return true;
                }
                false
            }
            _ => false,
        }
    }

    pub fn cycle_audio_output_device<F>(
        &mut self,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        if self.audio_devices.len() < 2 {
            out.queue_provider_poll(ProviderPollRequest {
                poll_audio_devices: true,
                ..Default::default()
            });
            let msg = match self.config.language {
                UiLanguage::Zh => "仅检测到 1 个音频输出设备",
                UiLanguage::En => "Only 1 audio output device available",
            };
            self.show_transient_notice(
                "vol:out:one",
                "\u{E7F5}",
                msg,
                now_ms,
                now_unix_secs,
                now_unix_ms,
                out,
                measure_pill_width,
            );
            return;
        }
        let cur_idx = self
            .audio_devices
            .iter()
            .position(|d| d.is_default)
            .unwrap_or(0);
        let next_idx = (cur_idx + 1) % self.audio_devices.len();
        let next_id = self.audio_devices[next_idx].id.clone();
        out.queue_provider_poll(ProviderPollRequest {
            switch_audio_output_id: Some(next_id),
            ..Default::default()
        });
    }

    /// Surfaces a transient conflict notice when one or more global hotkeys could not be registered.
    pub fn report_hotkey_conflicts<F>(
        &mut self,
        failed: &[(HotkeyKind, String)],
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        if let Some((_, label)) = failed.first() {
            let msg = match self.config.language {
                UiLanguage::Zh => format!("热键 {label} 已被其他程序占用，请更换"),
                UiLanguage::En => format!("Hotkey {label} is held by another app"),
            };
            self.show_transient_notice_for(
                "hk:conflict",
                "\u{E7BA}",
                &msg,
                3_200,
                now_ms,
                now_unix_secs,
                now_unix_ms,
                out,
                measure_pill_width,
            );
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_settings_updates<F>(
        &mut self,
        updates: Vec<SettingsUpdate>,
        settings_is_open: bool,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        if updates.is_empty() {
            // Safety net: if Settings closed unexpectedly while recording, always restore hotkeys.
            if self.hotkeys_suspended && !settings_is_open {
                self.hotkeys_suspended = false;
                self.pending_hotkey_conflict_check = false;
                out.unregister_hotkeys = false;
                out.sync_hotkeys = true;
            }
            return;
        }

        for upd in updates {
            let mut config_changed = false;
            let mut hotkeys_changed = false;
            let mut suspend_hotkeys: Option<bool> = None;
            let mut verify_kinds: Vec<HotkeyKind> = Vec::new();
            let mut trigger_shot = false;
            let mut refresh_weather = false;
            let mut check_updates = false;
            let mut start_download = false;
            let mut cancel_download = false;
            let mut apply_update = false;
            let mut open_release_url: Option<String> = None;
            for fx in upd.effects {
                match fx {
                    SettingsSideEffect::ConfigChanged => config_changed = true,
                    SettingsSideEffect::HotkeysChanged => hotkeys_changed = true,
                    SettingsSideEffect::SuspendHotkeys(active) => suspend_hotkeys = Some(active),
                    SettingsSideEffect::SetAutoStart(en) => {
                        out.set_autostart = Some(en);
                    }
                    SettingsSideEffect::TriggerScreenshot => trigger_shot = true,
                    SettingsSideEffect::VerifyHotkey(kind) => verify_kinds.push(kind),
                    SettingsSideEffect::RefreshWeather => refresh_weather = true,
                    SettingsSideEffect::CheckForUpdates => check_updates = true,
                    SettingsSideEffect::StartUpdateDownload => start_download = true,
                    SettingsSideEffect::CancelUpdateDownload => cancel_download = true,
                    SettingsSideEffect::ApplyUpdate => apply_update = true,
                    SettingsSideEffect::OpenReleasePage(url) => open_release_url = Some(url),
                }
            }
            if let Some(active) = suspend_hotkeys {
                self.hotkeys_suspended = active;
                if active {
                    out.unregister_hotkeys = true;
                    out.sync_hotkeys = false;
                } else {
                    out.unregister_hotkeys = false;
                    out.sync_hotkeys = true;
                    if self.pending_hotkey_conflict_check {
                        out.check_hotkey_conflicts = true;
                    }
                    self.pending_hotkey_conflict_check = false;
                }
            }
            if config_changed {
                let scale_changed = self.config.island_scale != upd.config.island_scale
                    || self.config.island_anchor != upd.config.island_anchor
                    || self.config.island_offset_x_dip != upd.config.island_offset_x_dip
                    || self.config.island_offset_y_dip != upd.config.island_offset_y_dip
                    || self.config.monitor_target != upd.config.monitor_target
                    || self.config.target_monitor_device_name
                        != upd.config.target_monitor_device_name;
                let dnd_changed = self.config.dnd_enabled != upd.config.dnd_enabled
                    || self.config.dnd_follow_focus_assist != upd.config.dnd_follow_focus_assist;
                let lang_changed = self.config.language != upd.config.language;
                let dot_mode_changed = self.config.dot_mode != upd.config.dot_mode;
                let fullscreen_changed =
                    self.config.fullscreen_behavior != upd.config.fullscreen_behavior;
                let agy_changed = self.config.providers.get("agy_quota")
                    != upd.config.providers.get("agy_quota")
                    || self.config.agy_account_aliases != upd.config.agy_account_aliases
                    || self.config.hidden_agy_account_keys != upd.config.hidden_agy_account_keys;
                let prev_privacy_enabled = self.config.is_provider_enabled("privacy", true);
                let prev_volume_enabled = self.config.is_provider_enabled("volume", true);
                let prev_network_enabled = self.config.is_provider_enabled("network", true);
                let prev_bt_battery_enabled = self.config.bluetooth_battery_enabled
                    && self.config.is_provider_enabled("power", true);
                let prev_sysmon_enabled = self.config.system_monitor_enabled;
                let prev_sysmon_capsule = self.config.system_monitor_capsule_metric;
                let prev_sysmon_mask = self.system_monitor_poll_plan().0;
                let prev_weather_enabled = self.config.weather_enabled;
                let weather_location_changed = self.config.weather_region
                    != upd.config.weather_region
                    || self.config.latitude != upd.config.latitude
                    || self.config.longitude != upd.config.longitude;
                self.config = upd.config;
                out.save_config = true;
                let next_privacy_enabled = self.config.is_provider_enabled("privacy", true);
                if !next_privacy_enabled {
                    self.privacy.clear();
                    let _ = self.scheduler.clear("privacy", now_ms);
                }
                if prev_privacy_enabled != next_privacy_enabled {
                    out.sync_privacy_watcher = true;
                }
                let next_volume_enabled = self.config.is_provider_enabled("volume", true);
                if !next_volume_enabled {
                    self.volume.clear();
                    let _ = self.scheduler.clear("volume", now_ms);
                }
                if prev_volume_enabled != next_volume_enabled {
                    out.sync_volume_watcher = true;
                }
                let next_network_enabled = self.config.is_provider_enabled("network", true);
                if !next_network_enabled {
                    self.network.clear();
                    let _ = self.scheduler.clear("network", now_ms);
                }
                if prev_network_enabled != next_network_enabled {
                    out.sync_network_watcher = true;
                }
                let next_bt_battery_enabled = self.config.bluetooth_battery_enabled
                    && self.config.is_provider_enabled("power", true);
                if !next_bt_battery_enabled {
                    self.bluetooth_battery.clear();
                    let _ = self.scheduler.clear("bluetooth_battery", now_ms);
                }
                if prev_bt_battery_enabled != next_bt_battery_enabled {
                    out.sync_bluetooth_watcher = true;
                }
                if !self.config.system_monitor_enabled {
                    self.system_monitor.clear();
                    let _ = self.scheduler.clear("system_monitor", now_ms);
                } else if !prev_sysmon_enabled
                    || prev_sysmon_capsule != self.config.system_monitor_capsule_metric
                {
                    let (next_mask, _) = self.system_monitor_poll_plan();
                    let added = next_mask.newly_enabled(prev_sysmon_mask);
                    if !added.is_empty() && !self.config.dot_mode {
                        self.system_monitor.reset_baseline_for_mask(added);
                        out.queue_provider_poll(ProviderPollRequest {
                            system_monitor_mask: next_mask,
                            ..Default::default()
                        });
                    }
                }
                if agy_changed {
                    out.refresh_agy_force = true;
                }
                self.toolbar_ids = self.compute_toolbar_ids();
                if hotkeys_changed {
                    if self.hotkeys_suspended {
                        self.pending_hotkey_conflict_check = true;
                    } else {
                        out.unregister_hotkeys = false;
                        out.sync_hotkeys = true;
                        out.check_hotkey_conflicts = true;
                    }
                }
                if !self.config.weather_enabled {
                    self.weather.clear();
                    let _ = self.scheduler.clear("weather", now_ms);
                } else if weather_location_changed {
                    self.weather.invalidate_for_location_change(&self.config);
                    let _ = self.scheduler.clear("weather", now_ms);
                    refresh_weather = true;
                } else if !prev_weather_enabled {
                    let _ = self.weather.sync_location_key(&self.config);
                    refresh_weather = true;
                }
                let agy_enabled = self
                    .config
                    .is_provider_enabled("agy_quota", self.agy.has_local_install());
                if !agy_enabled {
                    self.agy.clear();
                    let _ = self.scheduler.clear("agy_quota", now_ms);
                    let _ = self.scheduler.clear("agy_alert", now_ms);
                } else if agy_changed {
                    out.refresh_agy_force = true;
                }
                if !self.config.media_enabled {
                    let _ = self.scheduler.clear("media", now_ms);
                    self.cover_thumb = None;
                    self.cover_key.clear();
                    self.last_media_lyric_pair = (None, None);
                }
                if !self.config.media_enabled || !self.config.pulse_enabled {
                    out.set_media_loopback_active = Some(false);
                }
                let panel_disabled = match self.active_panel {
                    ExpandedPanel::Media => !self.config.media_enabled,
                    ExpandedPanel::Screenshots => !self.config.screenshot.enabled,
                    ExpandedPanel::Weather => !self.config.weather_enabled,
                    ExpandedPanel::ShelfClipboard | ExpandedPanel::ShelfFiles => {
                        !self.config.shelf_enabled
                    }
                    ExpandedPanel::Power => !self.config.is_provider_enabled("power", true),
                    ExpandedPanel::SystemMonitor => !self.config.system_monitor_enabled,
                    ExpandedPanel::AgyQuota => !agy_enabled,
                    _ => false,
                };
                if panel_disabled {
                    self.active_panel = ExpandedPanel::Auto;
                }
                self.sync_expanded_height();
                if dot_mode_changed && self.animator.visual_state() != IslandVisualState::Expanded {
                    let rm = self.reduced_motion;
                    if self.config.dot_mode {
                        self.animator.set_visual_state(
                            IslandVisualState::Dot,
                            DOT_WIDTH,
                            false,
                            rm,
                        );
                    } else {
                        let target_w = self.pill_target_width_with(
                            now_unix_secs,
                            now_unix_ms,
                            &measure_pill_width,
                        );
                        self.animator.set_visual_state(
                            IslandVisualState::Pill,
                            target_w,
                            false,
                            rm,
                        );
                    }
                }
                if lang_changed {
                    out.refresh_clock = true;
                }
                if scale_changed {
                    out.reposition_and_resize = true;
                }
                if fullscreen_changed {
                    out.check_fullscreen = true;
                }
                self.sync_dnd_state(None, now_ms, out);
                if dnd_changed || self.config.dnd_follow_focus_assist {
                    out.refresh_focus_assist = true;
                }
                out.sync_scheduler_geometry = Some(false);
                out.sync_poll_timers = true;
                out.sync_shelf_expiry_timer = true;
                out.notify_visual_change = true;
            }
            if refresh_weather {
                out.refresh_weather_force = true;
            }
            for kind in verify_kinds {
                if self.hotkeys_suspended {
                    self.hotkeys_suspended = false;
                    out.unregister_hotkeys = false;
                    out.sync_hotkeys = true;
                }
                out.verify_hotkeys.push(kind);
            }
            if trigger_shot {
                self.handle_hotkey(
                    HotkeyKind::Screenshot,
                    now_ms,
                    now_unix_secs,
                    now_unix_ms,
                    out,
                    &measure_pill_width,
                );
            }
            if check_updates {
                self.trigger_update_check(true, now_unix_secs, out);
            }
            if start_download {
                if let Some(plan) = self.pending_download_plan.clone() {
                    self.update_state = UpdateSnapshot::Downloading {
                        version: plan.version.clone(),
                        downloaded_bytes: 0,
                        total_bytes: plan.binary_asset.size,
                    };
                    out.push_update_state_to_settings = true;
                    out.start_update_download = Some(plan);
                } else if let Some((path, kind)) = self.staged_update.clone() {
                    self.request_apply_staged_update(path, kind, out);
                }
            }
            if cancel_download {
                out.cancel_update_download = true;
            }
            if apply_update && let Some((path, kind)) = self.staged_update.clone() {
                self.request_apply_staged_update(path, kind, out);
            }
            if let Some(url) = open_release_url {
                out.open_release_page = Some(url);
            }
        }
    }

    /// Starts a manual or automatic update check against GitHub Releases.
    pub fn trigger_update_check(
        &mut self,
        manual: bool,
        now_unix_secs: i64,
        out: &mut PendingActions,
    ) {
        if self.update_state.is_busy() {
            return;
        }
        self.deferred_auto_update_check = false;
        self.last_update_check_unix_secs = Some(now_unix_secs);
        self.update_state = UpdateSnapshot::Checking;
        out.check_for_updates = Some(manual);
        out.push_update_state_to_settings = true;
    }

    /// Handles the periodic auto-update check timer without waking the island when hidden or
    /// yielding to fullscreen.
    pub fn on_update_check_timer(&mut self, now_unix_secs: i64, out: &mut PendingActions) -> bool {
        if self.is_hidden || self.is_yielding_fullscreen || self.is_capturing {
            if self.config.auto_check_updates {
                self.deferred_auto_update_check = true;
            }
            return false;
        }
        if !should_auto_check(
            &self.config,
            self.last_update_check_unix_secs,
            now_unix_secs,
            self.is_hidden,
            self.is_yielding_fullscreen,
            self.update_state.is_busy(),
        ) {
            return false;
        }
        self.trigger_update_check(false, now_unix_secs, out);
        true
    }

    /// Runs a deferred automatic update check once the island becomes visible again.
    pub fn maybe_run_deferred_update_check(
        &mut self,
        now_unix_secs: i64,
        out: &mut PendingActions,
    ) -> bool {
        if !self.deferred_auto_update_check {
            return false;
        }
        self.on_update_check_timer(now_unix_secs, out)
    }

    fn request_apply_staged_update(
        &mut self,
        path: PathBuf,
        kind: InstallKind,
        out: &mut PendingActions,
    ) {
        let version = self
            .pending_download_plan
            .as_ref()
            .map(|p| p.version.clone())
            .or_else(|| self.update_state.available_version().map(str::to_string))
            .unwrap_or_else(|| dland_core::version::APP_VERSION.to_string());
        self.update_state = UpdateSnapshot::Installing { version };
        out.push_update_state_to_settings = true;
        out.apply_staged_update = Some((path, kind));
    }

    /// Records a launch failure when executing the staged update script.
    pub fn on_apply_update_failed(&mut self, message: String, out: &mut PendingActions) {
        let version = self
            .pending_download_plan
            .as_ref()
            .map(|p| p.version.clone());
        let release_url = Some(
            self.pending_download_plan
                .as_ref()
                .map(|p| p.release_url.clone())
                .unwrap_or_else(|| dland_core::updater::GITHUB_RELEASES_PAGE_URL.to_string()),
        );
        self.update_state = UpdateSnapshot::Error {
            message,
            can_retry: true,
            version,
            release_url,
        };
        out.push_update_state_to_settings = true;
    }

    /// Applies an asynchronous [`UpdateWorkerEvent`] from the background updater service.
    #[allow(clippy::too_many_arguments)]
    pub fn on_update_event<F>(
        &mut self,
        event: UpdateWorkerEvent,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        match event {
            UpdateWorkerEvent::CheckUpToDate {
                manual,
                checked_at_unix_secs,
            } => {
                self.last_update_check_unix_secs = Some(checked_at_unix_secs);
                self.pending_download_plan = None;
                self.staged_update = None;
                self.update_state = UpdateSnapshot::UpToDate {
                    checked_at_unix_secs,
                };
                out.push_update_state_to_settings = true;
                if manual {
                    let msg = format_up_to_date_notice(
                        self.config.language,
                        dland_core::version::APP_VERSION,
                    );
                    self.show_transient_notice(
                        "update:uptodate",
                        "\u{E896}",
                        &msg,
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        measure_pill_width,
                    );
                }
            }
            UpdateWorkerEvent::CheckAvailable { manual, plan } => {
                self.last_update_check_unix_secs = Some(now_unix_secs);
                let version = plan.version.clone();
                self.update_state = snapshot_from_plan(&plan);
                self.pending_download_plan = Some(plan);
                self.staged_update = None;
                out.push_update_state_to_settings = true;
                if should_notify_island(&self.config, &version, manual) {
                    let title = format_update_notice_title(self.config.language, &version);
                    self.show_transient_notice_for(
                        UPDATE_NOTICE_ID,
                        "\u{E896}",
                        &title,
                        8_000,
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        measure_pill_width,
                    );
                }
            }
            UpdateWorkerEvent::CheckFailed { manual, message } => {
                self.update_state = UpdateSnapshot::Error {
                    message,
                    can_retry: true,
                    version: None,
                    release_url: Some(dland_core::updater::GITHUB_RELEASES_PAGE_URL.to_string()),
                };
                out.push_update_state_to_settings = true;
                if manual {
                    let msg = format_update_error_notice(self.config.language);
                    self.show_transient_notice(
                        "update:error",
                        "\u{E783}",
                        msg,
                        now_ms,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        measure_pill_width,
                    );
                }
            }
            UpdateWorkerEvent::DownloadProgress {
                version,
                downloaded_bytes,
                total_bytes,
            } => {
                self.update_state = UpdateSnapshot::Downloading {
                    version,
                    downloaded_bytes,
                    total_bytes,
                };
                out.push_update_state_to_settings = true;
            }
            UpdateWorkerEvent::Verifying { version } => {
                self.update_state = UpdateSnapshot::Verifying { version };
                out.push_update_state_to_settings = true;
            }
            UpdateWorkerEvent::DownloadReady {
                version,
                staged_path,
                install_kind,
                checksum_verified,
            } => {
                self.staged_update = Some((staged_path.clone(), install_kind));
                self.update_state = UpdateSnapshot::ReadyToInstall {
                    version,
                    staged_path: staged_path.to_string_lossy().into_owned(),
                    install_kind,
                    checksum_verified,
                };
                out.push_update_state_to_settings = true;
                // Automatically launch the staged installer / portable swap when download & verification finish.
                self.request_apply_staged_update(staged_path, install_kind, out);
            }
            UpdateWorkerEvent::DownloadCancelled { .. } => {
                self.staged_update = None;
                self.update_state = self
                    .pending_download_plan
                    .as_ref()
                    .map(snapshot_from_plan)
                    .unwrap_or(UpdateSnapshot::Idle);
                out.push_update_state_to_settings = true;
            }
            UpdateWorkerEvent::DownloadFailed { version, message } => {
                self.staged_update = None;
                let release_url = Some(
                    self.pending_download_plan
                        .as_ref()
                        .map(|p| p.release_url.clone())
                        .unwrap_or_else(|| {
                            dland_core::updater::GITHUB_RELEASES_PAGE_URL.to_string()
                        }),
                );
                self.update_state = UpdateSnapshot::Error {
                    message,
                    can_retry: true,
                    version: Some(version),
                    release_url,
                };
                out.push_update_state_to_settings = true;
            }
        }
    }

    /// Maps a toolbar item identifier to its corresponding [`ExpandedPanel`].
    pub fn toolbar_id_to_panel(id: &str) -> Option<ExpandedPanel> {
        match id {
            // Toolbar "screenshot" opens the Screenshot Storage Gallery (not a new capture).
            "screenshot" => Some(ExpandedPanel::Screenshots),
            "clock" => Some(ExpandedPanel::Clock),
            "media" => Some(ExpandedPanel::Media),
            "weather" => Some(ExpandedPanel::Weather),
            "power" => Some(ExpandedPanel::Power),
            "system_monitor" => Some(ExpandedPanel::SystemMonitor),
            "agy_quota" => Some(ExpandedPanel::AgyQuota),
            "shelf:clipboard" => Some(ExpandedPanel::ShelfClipboard),
            "shelf:files" => Some(ExpandedPanel::ShelfFiles),
            _ => None,
        }
    }

    /// Applies completed background provider poll snapshots (audio devices, output switch notice,
    /// network connectivity, and master volume) to the state machine.
    #[allow(clippy::too_many_arguments)]
    pub fn apply_worker_provider_results<F>(
        &mut self,
        res: ProviderPollResult,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        let lang = self.config.language;
        let mut visual_dirty = false;
        let mut wake_from_dot = false;
        let mut switched_notice: Option<String> = None;

        if let Some(devices) = res.audio_devices
            && self.audio_devices != devices
        {
            self.audio_devices = devices;
            visual_dirty = true;
        }

        if let Some(switched_name) = res.switched_audio_device_name {
            self.media.notify_audio_device_changed();
            switched_notice = Some(switched_name);
            visual_dirty = true;
        }

        if let Some(net_opt) = res.network
            && let Some(net_state) = net_opt
        {
            let (net_dirty, net_wake) = self.apply_network_connectivity_inner(net_state, now_ms);
            visual_dirty |= net_dirty;
            wake_from_dot |= net_wake;
        }

        if let Some(raw_sysmon) = res.system_monitor
            && self.config.system_monitor_enabled
        {
            let metric = self.config.system_monitor_capsule_metric;
            let prev_capsule_text =
                format_capsule_metric(self.system_monitor.snapshot(), metric, lang);
            let (_snap, sample_updated) = self
                .system_monitor
                .update_raw_sample_with_change(raw_sysmon, metric, lang);
            let visual_state = self.animator.visual_state();
            if visual_state == IslandVisualState::Expanded
                && self.resolve_expanded_panel() == ExpandedPanel::SystemMonitor
            {
                if sample_updated {
                    visual_dirty = true;
                }
            } else if visual_state == IslandVisualState::Pill {
                let next_capsule_text =
                    format_capsule_metric(self.system_monitor.snapshot(), metric, lang);
                if next_capsule_text != prev_capsule_text {
                    let pill = self.effective_pill_activities(now_unix_secs, now_unix_ms);
                    if pill
                        .main()
                        .is_some_and(|m| m.provider_id == "system_monitor")
                    {
                        visual_dirty = true;
                    }
                }
            }
        }

        if let Some(vol_opt) = res.volume
            && let Some(vol_snap) = vol_opt
        {
            let (vol_dirty, vol_wake) =
                self.apply_volume_snapshot_inner(vol_snap, now_ms, switched_notice.is_some(), out);
            visual_dirty |= vol_dirty;
            wake_from_dot |= vol_wake;
        }

        if let Some(name) = switched_notice {
            let msg = match lang {
                UiLanguage::Zh => format!("已切换输出: {name}"),
                UiLanguage::En => format!("Output: {name}"),
            };
            self.show_transient_notice(
                "vol:out:sw",
                "\u{E7F5}",
                &msg,
                now_ms,
                now_unix_secs,
                now_unix_ms,
                out,
                measure_pill_width,
            );
        }

        out.sync_expiry_timer = true;
        if visual_dirty {
            out.request_sync_scheduler_geometry(wake_from_dot);
            out.notify_visual_change = true;
        }
    }

    fn apply_volume_snapshot_inner(
        &mut self,
        vol_snap: VolumeSnapshot,
        now_ms: u64,
        suppress_device_poll: bool,
        out: &mut PendingActions,
    ) -> (bool, bool) {
        if !self.config.is_provider_enabled("volume", true) {
            return (false, false);
        }
        let lang = self.config.language;
        let mut visual_dirty = false;
        let mut wake_from_dot = false;
        let prev_dev = self
            .volume
            .snapshot()
            .map(|s| s.device_name.clone())
            .unwrap_or_default();
        let next_dev = vol_snap.device_name.clone();
        let device_switched = !prev_dev.is_empty() && !next_dev.is_empty() && prev_dev != next_dev;
        if let Some(act) = self.volume.update_sample(vol_snap, lang)
            && self.scheduler.upsert("volume", act, now_ms).is_some()
        {
            visual_dirty = true;
            wake_from_dot = true;
        }
        if device_switched && !suppress_device_poll {
            out.queue_provider_poll(ProviderPollRequest {
                poll_audio_devices: true,
                ..Default::default()
            });
            self.media.notify_audio_device_changed();
            visual_dirty = true;
        }
        (visual_dirty, wake_from_dot)
    }

    /// Applies an event-driven CoreAudio volume snapshot delivered via `WM_WORKER_VOLUME`,
    /// preserving device-switch detection (`poll_audio_devices` + `media.notify_audio_device_changed`).
    pub fn apply_volume_snapshot(
        &mut self,
        vol_snap: VolumeSnapshot,
        now_ms: u64,
        out: &mut PendingActions,
    ) {
        let (visual_dirty, wake_from_dot) =
            self.apply_volume_snapshot_inner(vol_snap, now_ms, false, out);
        out.sync_expiry_timer = true;
        if visual_dirty {
            out.request_sync_scheduler_geometry(wake_from_dot);
            out.notify_visual_change = true;
        }
    }

    /// Applies an event-driven Bluetooth battery snapshot delivered via `WM_WORKER_BLUETOOTH`.
    pub fn apply_bluetooth_battery_snapshot(
        &mut self,
        bt_devices: Vec<BluetoothBatteryDevice>,
        now_ms: u64,
        out: &mut PendingActions,
    ) {
        if !(self.config.bluetooth_battery_enabled
            && self.config.is_provider_enabled("power", true))
        {
            return;
        }
        let lang = self.config.language;
        let mut visual_dirty = false;
        let mut wake_from_dot = false;
        let (changed, ev_opt) = self.bluetooth_battery.update_sample(bt_devices, lang);
        if let Some((_ev, act)) = ev_opt
            && self
                .scheduler
                .upsert("bluetooth_battery", act, now_ms)
                .is_some()
        {
            visual_dirty = true;
            wake_from_dot = true;
        }
        if changed
            && self.animator.visual_state() == IslandVisualState::Expanded
            && self.resolve_expanded_panel() == ExpandedPanel::Power
        {
            self.sync_expanded_height();
            visual_dirty = true;
        }
        out.sync_expiry_timer = true;
        if visual_dirty {
            out.request_sync_scheduler_geometry(wake_from_dot);
            out.notify_visual_change = true;
        }
    }

    fn apply_network_connectivity_inner(
        &mut self,
        state: NetworkConnectivity,
        now_ms: u64,
    ) -> (bool, bool) {
        if !self.config.is_provider_enabled("network", true) {
            return (false, false);
        }
        let lang = self.config.language;
        let act = self.network.update_sample(state, lang);
        // Preserve visibility gating: always update the provider baseline above, but never wake
        // or show a transient capsule while the island is hidden or yielding to fullscreen.
        if self.is_hidden || self.is_yielding_fullscreen {
            return (false, false);
        }
        if let Some(act) = act
            && self.scheduler.upsert("network", act, now_ms).is_some()
        {
            (true, true)
        } else {
            (false, false)
        }
    }

    /// Applies an event-driven network connectivity update delivered via `WM_WORKER_NETWORK`
    /// (`NotifyNetworkConnectivityHintChange`).
    pub fn apply_network_connectivity(
        &mut self,
        state: NetworkConnectivity,
        now_ms: u64,
        out: &mut PendingActions,
    ) {
        let (visual_dirty, wake_from_dot) = self.apply_network_connectivity_inner(state, now_ms);
        if visual_dirty {
            out.sync_expiry_timer = true;
            out.request_sync_scheduler_geometry(wake_from_dot);
            out.notify_visual_change = true;
        }
    }

    /// Periodic 1-second provider orchestrator covering power, privacy/volume/network/bluetooth
    /// gates, lock-key side alerts, media, weather, and local AGY monitor.
    #[allow(clippy::too_many_arguments)]
    pub fn poll_m4_providers(
        &mut self,
        power_sample: Option<PowerSnapshot>,
        lock_sample: Option<LockKeySnapshot>,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
    ) {
        self.m4_poll_tick = self.m4_poll_tick.wrapping_add(1);
        let lang = self.config.language;
        let mut visual_dirty = false;
        let mut wake_from_dot = false;
        let mut media_changed = false;

        let visible = !self.is_hidden && !self.is_yielding_fullscreen;
        if visible {
            // 1. Power / Battery / Win11 Energy Saver
            if self.config.is_provider_enabled("power", true) {
                if let Some(snap) = power_sample
                    && let Some((_ev, act)) = self.power.update_sample(snap, lang)
                    && self.scheduler.upsert("power", act, now_ms).is_some()
                {
                    visual_dirty = true;
                    wake_from_dot = true;
                }
            } else if self.scheduler.clear("power", now_ms).is_some() {
                visual_dirty = true;
            }

            // 2-3. Privacy (`RegNotifyChangeKeyValue`), Volume (`IAudioEndpointVolumeCallback`),
            // Network (`NotifyNetworkConnectivityHintChange`), and Bluetooth battery
            // (`CM_Register_Notification` on `dland-bt-watcher`) are all event-driven with zero
            // idle polling. Network only falls back to low-frequency background polling when
            // `NotifyNetworkConnectivityHintChange` is unavailable (e.g. Windows 10 < 2004).
            let mut bg_req = ProviderPollRequest::default();
            if !self.config.is_provider_enabled("privacy", true)
                && self.scheduler.clear("privacy", now_ms).is_some()
            {
                visual_dirty = true;
            }

            if self.config.is_provider_enabled("network", true) {
                if self.network_fallback_polling && self.m4_poll_tick % 10 == 1 {
                    bg_req.poll_network = true;
                }
            } else if self.scheduler.clear("network", now_ms).is_some() {
                visual_dirty = true;
            }

            if !self.config.is_provider_enabled("volume", true)
                && self.scheduler.clear("volume", now_ms).is_some()
            {
                visual_dirty = true;
            }

            if !(self.config.bluetooth_battery_enabled
                && self.config.is_provider_enabled("power", true))
            {
                self.bluetooth_battery.clear();
                if self.scheduler.clear("bluetooth_battery", now_ms).is_some() {
                    visual_dirty = true;
                }
            }

            if !bg_req.is_empty() {
                out.queue_provider_poll(bg_req);
            }

            // 5. CapsLock / NumLock side alerts
            if self.config.is_provider_enabled("side_alerts", true) {
                if let Some(lock_snap) = lock_sample
                    && let Some(act) = self.side_alerts.update_sample(lock_snap, lang)
                    && self.scheduler.upsert("side_alerts", act, now_ms).is_some()
                {
                    visual_dirty = true;
                    wake_from_dot = true;
                }
            } else if self.scheduler.clear("side_alerts", now_ms).is_some() {
                visual_dirty = true;
            }

            // 6. Media (GSMTC + opt-in Lyrics + playback-only WASAPI FFT)
            let was_playing = self
                .media
                .latest()
                .is_some_and(|s| s.playback == MediaPlaybackState::Playing);
            let is_headphone = self.current_output_is_headphone();
            media_changed = self.media.poll_updates(&self.config, is_headphone);
            if self.reconcile_media_state(was_playing, media_changed, now_ms, now_unix_ms) {
                visual_dirty = true;
            }

            // 7. Opt-in Open-Meteo Weather (0 requests when weather_enabled == false)
            self.weather
                .maybe_refresh(&self.config, now_unix_secs, false);
            if self.weather.poll_updates() {
                visual_dirty = true;
            }
            if self.config.weather_enabled {
                if let Some(w_act) = self.weather.to_activity(lang)
                    && self.scheduler.upsert("weather", w_act, now_ms).is_some()
                {
                    visual_dirty = true;
                }
            } else if self.scheduler.clear("weather", now_ms).is_some() {
                visual_dirty = true;
            }

            // 8. Local Read-Only Antigravity (AGY) Quota / Context / Checklist Monitor
            if !self.config.providers.contains_key("agy_quota")
                && self.agy.refresh_local_install_if_due(now_unix_secs, false)
            {
                self.toolbar_ids = self.compute_toolbar_ids();
                visual_dirty = true;
            }
            let agy_enabled = self
                .config
                .is_provider_enabled("agy_quota", self.agy.has_local_install());
            if agy_enabled {
                self.agy.maybe_refresh(&self.config, now_unix_secs, false);
                if self.agy.poll_updates() {
                    self.toolbar_ids = self.compute_toolbar_ids();
                    visual_dirty = true;
                }
                if let Some(run_act) = self.agy.to_running_activity(lang) {
                    if self
                        .scheduler
                        .upsert("agy_quota", run_act, now_ms)
                        .is_some()
                    {
                        visual_dirty = true;
                    }
                } else if self.scheduler.clear("agy_quota", now_ms).is_some() {
                    visual_dirty = true;
                }
                if let Some(alert_act) = self.agy.take_critical_alert(lang)
                    && self
                        .scheduler
                        .upsert("agy_alert", alert_act, now_ms)
                        .is_some()
                {
                    visual_dirty = true;
                    wake_from_dot = true;
                }
            } else {
                self.agy.clear();
                if self.scheduler.clear("agy_quota", now_ms).is_some() {
                    visual_dirty = true;
                }
                if self.scheduler.clear("agy_alert", now_ms).is_some() {
                    visual_dirty = true;
                }
            }
        } else {
            out.set_media_loopback_active = Some(false);
        }

        out.sync_poll_timers = true;
        out.sync_expiry_timer = true;

        if visual_dirty || media_changed {
            out.request_sync_scheduler_geometry(wake_from_dot);
            out.notify_visual_change = true;
        }
    }

    /// Dispatches a completed screenshot overlay outcome. OCR and color-picker results are handled
    /// directly via transient notices; completed and pinned screenshots return ownership of pixel
    /// buffers in [`ScreenshotOutcomeAction`] without cloning.
    #[allow(clippy::too_many_arguments)]
    pub fn handle_screenshot_outcome<F>(
        &mut self,
        outcome: ScreenshotOutcome,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) -> ScreenshotOutcomeAction
    where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        match outcome {
            ScreenshotOutcome::Completed(result) => ScreenshotOutcomeAction::PresentCapsule {
                result,
                pinned: false,
                pin_failed: false,
            },
            ScreenshotOutcome::Pinned {
                result,
                raw_unbeautified,
                beautified,
                beautify_preset,
            } => ScreenshotOutcomeAction::PinAndPresent {
                result,
                raw_unbeautified,
                beautified,
                beautify_preset,
            },
            ScreenshotOutcome::OcrExtracted {
                text,
                qr_count,
                copied,
            } => {
                if self.is_hidden {
                    self.is_hidden = false;
                    out.update_visibility = true;
                }
                let chars = text.chars().count();
                let (glyph, msg) = match (self.config.language, copied, qr_count > 0) {
                    (UiLanguage::Zh, true, true) => (
                        "\u{E8C8}",
                        format!("已复制 {chars} 字（含 {qr_count} 个二维码）"),
                    ),
                    (UiLanguage::Zh, true, false) => ("\u{E8C8}", format!("OCR 已复制 {chars} 字")),
                    (UiLanguage::Zh, false, _) => ("\u{E7BA}", "OCR 文本写入剪贴板失败".into()),
                    (UiLanguage::En, true, true) => {
                        ("\u{E8C8}", format!("Copied {chars} chars ({qr_count} QR)"))
                    }
                    (UiLanguage::En, true, false) => {
                        ("\u{E8C8}", format!("OCR copied {chars} chars"))
                    }
                    (UiLanguage::En, false, _) => ("\u{E7BA}", "OCR clipboard copy failed".into()),
                };
                self.show_transient_notice(
                    "shot:ocr",
                    glyph,
                    &msg,
                    now_ms,
                    now_unix_secs,
                    now_unix_ms,
                    out,
                    measure_pill_width,
                );
                ScreenshotOutcomeAction::Handled
            }
            ScreenshotOutcome::ColorCopied { text, copied, .. } => {
                if self.is_hidden {
                    self.is_hidden = false;
                    out.update_visibility = true;
                }
                let (glyph, msg) = match (self.config.language, copied) {
                    (UiLanguage::Zh, true) => ("\u{EF3C}", format!("已取色 {text}")),
                    (UiLanguage::Zh, false) => ("\u{E7BA}", format!("取色复制失败 {text}")),
                    (UiLanguage::En, true) => ("\u{EF3C}", format!("Copied {text}")),
                    (UiLanguage::En, false) => ("\u{E7BA}", format!("Copy failed ({text})")),
                };
                self.show_transient_notice(
                    "shot:color",
                    glyph,
                    &msg,
                    now_ms,
                    now_unix_secs,
                    now_unix_ms,
                    out,
                    measure_pill_width,
                );
                ScreenshotOutcomeAction::Handled
            }
            ScreenshotOutcome::Cancelled => ScreenshotOutcomeAction::Handled,
        }
    }

    /// Processes a system clipboard update: checks feature/capture gates, filters self-writes by
    /// sequence number, lazily reads text via `read_text`, prunes expired entries, resets the
    /// clipboard pager, queues fly-in when visible, and switches the active panel to Clipboard.
    /// Returns `true` if a new clipboard text entry was accepted.
    #[allow(clippy::too_many_arguments)]
    pub fn on_clipboard_update<R, F>(
        &mut self,
        seq: u32,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        read_text: R,
        measure_pill_width: F,
    ) -> bool
    where
        R: FnOnce() -> Option<String>,
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        if !self.config.shelf_enabled || self.is_capturing {
            return false;
        }
        if self.shelf.consume_self_write(seq) {
            return false;
        }
        let Some(text) = read_text() else {
            return false;
        };
        let Some(preview) = self
            .shelf
            .push_text_with_preview(&text, now_unix_secs)
            .map(|p| p.chars().take(34).collect::<String>())
        else {
            return false;
        };

        self.shelf.prune_expired(&self.config, now_unix_secs);
        self.storage_pagers.reset_panel(StoragePanelKind::Clipboard);
        out.save_shelf = true;
        out.sync_shelf_expiry_timer = true;

        if !self.is_hidden && !self.is_yielding_fullscreen {
            out.clipboard_fly_in_preview = Some(preview);
            out.raise_topmost = true;
        }

        // Automatically switch active module to Clipboard History so the island immediately
        // reflects the freshly copied text (both in Pill and Expanded states).
        let _ = self.scheduler.clear("screenshot", now_ms);
        self.active_panel = ExpandedPanel::ShelfClipboard;
        if self.animator.visual_state() != IslandVisualState::Expanded {
            let target_w =
                self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
            self.animator.set_visual_state(
                IslandVisualState::Pill,
                target_w,
                false,
                self.reduced_motion,
            );
        }
        out.notify_visual_change = true;
        true
    }

    /// Routes mouse wheel input to storage panel pagination when hovering an expanded storage
    /// panel, or falls back to master volume stepping on vertical scroll.
    /// Returns `true` if the wheel message was consumed.
    pub fn on_mouse_wheel(
        &mut self,
        delta: i16,
        axis: WheelAxis,
        cursor_dip: (f64, f64),
        out: &mut PendingActions,
    ) -> bool {
        if let Some(panel) = should_route_wheel_to_storage_panel(
            self.animator.visual_state(),
            self.active_storage_panel(),
            self.animator.body_rect(),
            cursor_dip,
            self.pending_drag_start.is_some(),
        ) {
            let (total, page_size) = match panel {
                StoragePanelKind::Clipboard => (self.shelf.clipboard.len(), SHELF_VISIBLE_ROWS),
                StoragePanelKind::Files => (self.shelf.files.len(), SHELF_VISIBLE_ROWS),
                StoragePanelKind::Screenshots => (
                    self.shelf.screenshots.len(),
                    SCREENSHOT_GALLERY_VISIBLE_CARDS,
                ),
            };
            if self
                .storage_pagers
                .pager_mut(panel)
                .apply_wheel(delta, axis, total, page_size)
            {
                if panel == StoragePanelKind::Screenshots {
                    out.ensure_gallery_thumbs = true;
                }
                out.render_now = true;
            }
            return true;
        }

        if self.animator.visual_state() == IslandVisualState::Expanded
            && self.pending_drag_start.is_none()
            && self.resolve_expanded_panel() == ExpandedPanel::Power
            && self
                .animator
                .body_rect()
                .contains(cursor_dip.0, cursor_dip.1)
        {
            let bt_total = self.visible_bluetooth_device_count();
            if bt_total > POWER_BLUETOOTH_MAX_VISIBLE_ROWS {
                if self.bluetooth_pager.apply_wheel(
                    delta,
                    axis,
                    bt_total,
                    POWER_BLUETOOTH_MAX_VISIBLE_ROWS,
                ) {
                    out.render_now = true;
                }
                return true;
            }
        }

        if axis != WheelAxis::Vertical {
            return false;
        }
        if !self.config.is_provider_enabled("volume", true) {
            return true;
        }
        out.queue_provider_poll(ProviderPollRequest {
            volume_step_delta: Some(if delta > 0 { 0.04 } else { -0.04 }),
            ..Default::default()
        });
        true
    }

    /// Right-clicking a File Shelf row or Screenshot Gallery card queues revealing the file in
    /// Explorer instead of toggling the quick-launch toolbar.
    pub fn handle_expanded_right_click(&self, xd: f64, yd: f64, out: &mut PendingActions) -> bool {
        if self.animator.visual_state() != IslandVisualState::Expanded {
            return false;
        }
        let body = self.animator.body_rect();
        match self.resolve_expanded_panel() {
            ExpandedPanel::ShelfFiles => {
                let range = self
                    .storage_pagers
                    .files
                    .visible_range(self.shelf.files.len(), SHELF_VISIBLE_ROWS);
                let layout = compute_shelf_panel_layout(body, range.len());
                for (idx, row) in layout.rows.iter().enumerate() {
                    if row.row.contains(xd, yd)
                        && let Some(entry) = self.shelf.files.get(range.start + idx)
                    {
                        out.reveal_file_in_explorer = Some(PathBuf::from(&entry.path));
                        return true;
                    }
                }
                false
            }
            ExpandedPanel::Screenshots => {
                let range = self.storage_pagers.screenshots.visible_range(
                    self.shelf.screenshots.len(),
                    SCREENSHOT_GALLERY_VISIBLE_CARDS,
                );
                let layout = compute_screenshot_gallery_layout(body, range.len());
                for (idx, card) in layout.cards.iter().enumerate() {
                    if card.card.contains(xd, yd)
                        && let Some(entry) = self.shelf.screenshots.get(range.start + idx)
                    {
                        out.reveal_file_in_explorer = Some(PathBuf::from(&entry.path));
                        return true;
                    }
                }
                false
            }
            _ => false,
        }
    }

    /// Maps a split-slot transient provider ID to its dedicated [`ExpandedPanel`], if one exists.
    pub fn split_provider_to_panel(provider_id: &str) -> Option<ExpandedPanel> {
        match provider_id {
            "agy_alert" | "agy_quota" => Some(ExpandedPanel::AgyQuota),
            "power" | "bluetooth_battery" => Some(ExpandedPanel::Power),
            "weather" => Some(ExpandedPanel::Weather),
            "screenshot" => Some(ExpandedPanel::Screenshots),
            "media" => Some(ExpandedPanel::Media),
            _ => None,
        }
    }

    /// Earliest upcoming expiry deadline across scheduler auto-dismiss entries and split-pin
    /// inspection timeouts, driving `TIMER_EXPIRY` without extra polling timers.
    pub fn next_expiry_deadline_ms(&self) -> Option<u64> {
        match (
            self.scheduler.next_deadline_ms(),
            self.split_pin_deadline_ms,
        ) {
            (Some(a), Some(b)) => Some(a.min(b)),
            (Some(a), None) => Some(a),
            (None, Some(b)) => Some(b),
            (None, None) => None,
        }
    }

    /// Clears any active split-capsule scheduler pin and its inspection grace deadline.
    pub fn clear_split_pin(&mut self, now_ms: u64, out: &mut PendingActions) -> bool {
        self.last_now_ms = now_ms;
        let had_deadline = self.split_pin_deadline_ms.take().is_some();
        let unpinned = self.scheduler.unpin(now_ms).is_some();
        if had_deadline || unpinned {
            let is_split = self.scheduler.peek_set().is_split();
            self.animator
                .set_split_active(is_split, self.reduced_motion);
            if !is_split {
                self.hovered_split = false;
            }
            out.sync_expiry_timer = true;
            out.notify_visual_change = true;
            true
        } else {
            false
        }
    }

    /// Handles a left-click on `IslandHitRegion::SplitCircle`:
    /// - Panel-backed transient providers (`agy_alert`/`agy_quota`, `power`, `weather`,
    ///   `screenshot`, `media`) expand directly to their matching [`ExpandedPanel`].
    /// - Non-panel transient providers (`usb`, `network`, `volume`, `privacy`, `side_alerts`,
    ///   `notice`, etc.) are pinned into the main pill via [`ActivityScheduler::pin`] with an
    ///   inspection grace timeout armed on `TIMER_EXPIRY`.
    pub fn handle_split_circle_click<F>(
        &mut self,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) -> bool
    where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.last_now_ms = now_ms;
        self.hovered_split = false;
        let Some(transient) = self.scheduler.peek_set().transient.clone() else {
            return false;
        };

        if transient.id == UPDATE_NOTICE_ID {
            let _ = self.scheduler.clear("notice", now_ms);
            out.open_settings = true;
            out.open_settings_tab = Some(SettingsTab::About);
            out.request_sync_scheduler_geometry(false);
            out.sync_expiry_timer = true;
            out.notify_visual_change = true;
            return true;
        }

        if let Some(panel) = Self::split_provider_to_panel(&transient.provider_id) {
            self.clear_split_pin(now_ms, out);
            self.open_or_toggle_panel(panel, now_unix_secs, now_unix_ms, out, measure_pill_width);
            return true;
        }

        self.scheduler
            .pin(&transient.provider_id, Some(transient.clone()), now_ms);
        self.split_pin_deadline_ms = Some(now_ms.saturating_add(SPLIT_PIN_INSPECTION_MS));
        self.animator.set_split_active(false, self.reduced_motion);
        self.expanded_by_hover = false;
        self.wake_from_dot_if_needed(out);
        let target_w = self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
        self.animator.set_visual_state(
            IslandVisualState::Pill,
            target_w,
            false,
            self.reduced_motion,
        );
        out.sync_expiry_timer = true;
        out.notify_visual_change = true;
        true
    }

    /// Processes `TIMER_EXPIRY`: unpins expired split-capsule inspections and expires due
    /// scheduler transient entries, updating split/pill/dot geometry when anything changed.
    pub fn tick_expiry<F>(
        &mut self,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) -> bool
    where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.last_now_ms = now_ms;
        let mut changed = false;
        if self
            .split_pin_deadline_ms
            .is_some_and(|deadline| deadline <= now_ms)
        {
            self.split_pin_deadline_ms = None;
            if self.scheduler.unpin(now_ms).is_some() {
                changed = true;
            }
        }
        if self.scheduler.expire_due(now_ms).is_some() {
            changed = true;
        }
        if changed {
            let next_set = self.scheduler.peek_set().clone();
            let rm = self.reduced_motion;
            self.animator.set_split_active(next_set.is_split(), rm);
            if !next_set.is_split() {
                self.hovered_split = false;
            }
            if self.config.dot_mode
                && !next_set.is_split()
                && next_set.main().is_some_and(|m| m.provider_id == "clock")
                && self.animator.visual_state() == IslandVisualState::Pill
            {
                self.animator
                    .set_visual_state(IslandVisualState::Dot, DOT_WIDTH, false, rm);
            } else if self.animator.visual_state() == IslandVisualState::Pill {
                let target_w =
                    self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
                self.animator
                    .set_visual_state(IslandVisualState::Pill, target_w, false, rm);
            }
            out.notify_visual_change = true;
        }
        out.sync_expiry_timer = true;
        changed
    }

    fn toggle_expand_visual_state<F>(
        &mut self,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        let next = match self.animator.visual_state() {
            IslandVisualState::Expanded => IslandVisualState::Pill,
            _ => IslandVisualState::Expanded,
        };
        if next == IslandVisualState::Pill {
            self.clear_split_pin(self.last_now_ms, out);
        }
        self.expanded_by_hover = false;
        self.wake_from_dot_if_needed(out);
        if next == IslandVisualState::Expanded
            && self.resolve_expanded_panel() == ExpandedPanel::Screenshots
        {
            out.ensure_gallery_thumbs = true;
        }
        let target_w = if next == IslandVisualState::Expanded {
            self.sync_expanded_height();
            EXPANDED_DEFAULT_WIDTH_DIP
        } else {
            self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width)
        };
        self.animator
            .set_visual_state(next, target_w, false, self.reduced_motion);
        out.notify_visual_change = true;
    }

    /// Handles `WM_LBUTTONDOWN` hit-testing, toolbar routing, dot-sensor wake, expanded body
    /// sub-controls, and drag-vs-click disambiguation arming.
    #[allow(clippy::too_many_arguments)]
    pub fn on_left_button_down<F>(
        &mut self,
        x_px: i32,
        y_px: i32,
        xd: f64,
        yd: f64,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.last_now_ms = now_ms;
        match self.animator.hit_test(xd, yd, self.toolbar_ids.len()) {
            IslandHitRegion::ToolbarButton(idx) => {
                if let Some(id) = self.toolbar_ids.get(idx).cloned()
                    && let Some(panel) = Self::toolbar_id_to_panel(&id)
                {
                    self.open_or_toggle_panel(
                        panel,
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        measure_pill_width,
                    );
                }
            }
            IslandHitRegion::DotSensor => {
                self.wake_from_dot_if_needed(out);
                self.expanded_by_hover = false;
                let target_w =
                    self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
                self.animator.set_visual_state(
                    IslandVisualState::Pill,
                    target_w,
                    false,
                    self.reduced_motion,
                );
                out.notify_visual_change = true;
            }
            IslandHitRegion::SplitCircle => {
                self.handle_split_circle_click(
                    now_ms,
                    now_unix_secs,
                    now_unix_ms,
                    out,
                    measure_pill_width,
                );
            }
            IslandHitRegion::Body => {
                if self
                    .scheduler
                    .peek_main()
                    .is_some_and(|m| m.id == UPDATE_NOTICE_ID)
                {
                    let _ = self.scheduler.clear("notice", now_ms);
                    out.open_settings = true;
                    out.open_settings_tab = Some(SettingsTab::About);
                    out.request_sync_scheduler_geometry(false);
                    out.sync_expiry_timer = true;
                    out.notify_visual_change = true;
                } else if self.animator.visual_state() == IslandVisualState::Pill
                    && self.scheduler.is_pinned()
                {
                    self.clear_split_pin(now_ms, out);
                    let target_w =
                        self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
                    self.animator.set_visual_state(
                        IslandVisualState::Pill,
                        target_w,
                        false,
                        self.reduced_motion,
                    );
                } else if self.handle_expanded_body_click(
                    x_px,
                    y_px,
                    xd,
                    yd,
                    now_ms,
                    now_unix_secs,
                    now_unix_ms,
                    out,
                    &measure_pill_width,
                ) {
                    // Consumed by media transport / screenshot gallery / shelf row controls.
                } else {
                    let draggable_shot = self
                        .scheduler
                        .peek_main()
                        .is_some_and(|m| m.provider_id == "screenshot")
                        && self.active_panel == ExpandedPanel::Auto
                        && self.screenshot_drag_file.is_some();
                    if draggable_shot {
                        self.pending_drag_start = Some((x_px, y_px));
                        self.pending_drag_file = self.screenshot_drag_file.clone();
                        self.pending_click_action = Some(PendingClickAction::ToggleExpand);
                        out.set_capture = true;
                    } else {
                        self.toggle_expand_visual_state(
                            now_unix_secs,
                            now_unix_ms,
                            out,
                            measure_pill_width,
                        );
                    }
                }
            }
            IslandHitRegion::HoverBridge | IslandHitRegion::Outside => {}
        }
    }

    /// Handles `WM_LBUTTONUP`: settles any pending drag-vs-click action if the drag threshold was
    /// not exceeded before release.
    pub fn on_left_button_up<F>(
        &mut self,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        if self.pending_drag_start.take().is_some() {
            self.pending_drag_file = None;
            out.release_capture = true;
            match self.pending_click_action.take() {
                Some(PendingClickAction::CopyScreenshot(path)) => {
                    out.copy_screenshot_file = Some(path);
                }
                Some(PendingClickAction::OpenFile(path)) => {
                    out.open_file_in_shell = Some(path);
                }
                Some(PendingClickAction::ToggleExpand) | None => {
                    self.toggle_expand_visual_state(
                        now_unix_secs,
                        now_unix_ms,
                        out,
                        measure_pill_width,
                    );
                }
            }
        }
    }

    /// Handles `WM_RBUTTONUP`: reveals a hit File Shelf row or Screenshot card in Explorer when
    /// expanded, clears any active split pin when right-clicking the split circle, otherwise
    /// toggles the quick-launch toolbar.
    pub fn on_right_button_up(&mut self, xd: f64, yd: f64, out: &mut PendingActions) {
        if self.handle_expanded_right_click(xd, yd, out) {
            return;
        }
        let hit = self.animator.hit_test(xd, yd, self.toolbar_ids.len());
        if hit == IslandHitRegion::SplitCircle {
            if self.clear_split_pin(self.last_now_ms, out) {
                out.request_sync_scheduler_geometry(false);
                return;
            }
        } else if self.scheduler.is_pinned() && self.clear_split_pin(self.last_now_ms, out) {
            out.request_sync_scheduler_geometry(false);
        }
        let next_open = !self.animator.is_toolbar_open();
        self.toolbar_ids = self.compute_toolbar_ids();
        self.animator
            .set_toolbar_open(next_open, self.reduced_motion);
        out.reposition_and_resize = true;
        out.notify_visual_change = true;
    }

    /// Processes `TIMER_LEAVE_GRACE`: clears hover state, closes the quick toolbar, and collapses
    /// any expanded panel (whether opened by hover, pill click, toolbar click, or split-capsule
    /// click) back to `Pill` once the cursor has left the island / toolbar / hover-bridge region,
    /// unless a drag-out or screenshot capture is currently in progress.
    pub fn on_mouse_leave_grace<F>(
        &mut self,
        still_inside: bool,
        now_ms: u64,
        now_unix_secs: i64,
        now_unix_ms: i64,
        out: &mut PendingActions,
        measure_pill_width: F,
    ) -> bool
    where
        F: Fn(&IslandActivity, Option<&str>) -> f64,
    {
        self.last_now_ms = now_ms;
        if still_inside {
            return false;
        }
        let rm = self.reduced_motion;
        self.hovered_toolbar_idx = None;
        self.hovered_split = false;
        self.animator.set_hovering(false, rm);
        if self.animator.is_toolbar_open() {
            self.animator.set_toolbar_open(false, rm);
        }
        if self.animator.visual_state() == IslandVisualState::Expanded
            && self.pending_drag_start.is_none()
            && !self.is_capturing
        {
            self.expanded_by_hover = false;
            self.clear_split_pin(now_ms, out);
            let target_w =
                self.pill_target_width_with(now_unix_secs, now_unix_ms, measure_pill_width);
            self.animator
                .set_visual_state(IslandVisualState::Pill, target_w, false, rm);
        }
        out.notify_visual_change = true;
        true
    }
}

pub fn format_mm_ss(ms: i64) -> String {
    let total_secs = (ms.max(0) / 1000) as u64;
    let mins = total_secs / 60;
    let secs = total_secs % 60;
    format!("{mins:02}:{secs:02}")
}

#[cfg(test)]
mod tests {
    use std::collections::HashMap;
    use std::path::PathBuf;

    use dland_capture::CaptureResult;
    use dland_core::activity::{ActivityPriority, IslandActivity};
    use dland_core::annotation::RectI32;
    use dland_core::config::{AppConfig, IslandScalePreset, ToolStylePreset, UiLanguage};
    use dland_core::hotkey::HotkeyKind;
    use dland_core::island_state::{IslandAnimator, IslandVisualState, PILL_MIN_WIDTH};
    use dland_core::rolling_clock::RollingClockState;
    use dland_core::scheduler::ActivityScheduler;
    use dland_providers::IslandProvider;
    use dland_providers::agy_monitor::AgyMonitorProvider;
    use dland_providers::clipboard::ShelfStore;
    use dland_providers::clock::ClockProvider;
    use dland_providers::media::{
        MediaCommand, MediaCoverImage, MediaPlaybackState, MediaProvider, MediaSnapshot,
    };
    use dland_providers::power::{PowerProvider, PowerSnapshot};
    use dland_providers::side_alerts::SideAlertsProvider;
    use dland_providers::volume::AudioOutputDevice;
    use dland_render::{
        compute_media_controls_layout, compute_screenshot_gallery_layout,
        compute_shelf_panel_layout,
    };
    use dland_settings::{SettingsSideEffect, SettingsUpdate};

    use super::*;

    fn test_measure(_act: &IslandActivity, _rolling: Option<&str>) -> f64 {
        PILL_MIN_WIDTH
    }

    fn make_controller(config: AppConfig) -> IslandController {
        let mut clock = ClockProvider::new();
        clock.set_sample(14, 30, "UTC+8");
        clock.start();

        let mut scheduler = ActivityScheduler::new();
        if let Some(act) = clock.peek() {
            let _ = scheduler.upsert("clock", act, 0);
        }

        let init_state = if config.dot_mode {
            IslandVisualState::Dot
        } else {
            IslandVisualState::Pill
        };
        let init_w = if config.dot_mode {
            DOT_WIDTH
        } else {
            PILL_MIN_WIDTH
        };
        let animator = IslandAnimator::new(init_state, init_w);
        let rolling_clock = RollingClockState::new("14:30");

        IslandController::new(
            config,
            scheduler,
            clock,
            rolling_clock,
            animator,
            true,
            ShelfStore::new(),
            MediaProvider::new(),
            PowerProvider::new(),
            SideAlertsProvider::new(),
            AgyMonitorProvider::new(),
        )
    }

    fn sample_media_snapshot(playback: MediaPlaybackState, title: &str) -> MediaSnapshot {
        MediaSnapshot {
            title: title.into(),
            artist: "Artist".into(),
            album: "Album".into(),
            source_app_id: "Spotify.exe".into(),
            playback,
            position_ms: 15_000,
            duration_ms: 180_000,
            captured_unix_ms: 100_000,
            cover: Some(Arc::new(MediaCoverImage {
                width: 2,
                height: 2,
                bgra_premul: vec![0xFF; 16],
                accent_argb: 0xFF38BDF8,
            })),
        }
    }

    fn sample_capture_result(saved_path: Option<PathBuf>, copied: bool) -> CaptureResult {
        CaptureResult {
            selection_px: RectI32::new(100, 120, 400, 300),
            width: 400,
            height: 300,
            bgra: Arc::new(Vec::new()),
            png_bytes: Vec::new(),
            saved_path,
            save_attempted: false,
            save_failed: false,
            drag_file_path: None,
            copy_attempted: true,
            copied_to_clipboard: copied,
            was_hdr_tonemapped: false,
            thumbnail_w: 4,
            thumbnail_h: 3,
            thumbnail_bgra: vec![0xAA; 4 * 3 * 4],
            updated_tool_styles: HashMap::new(),
            export_pending: false,
            save_as_target: None,
        }
    }

    // 1. Sticky panel retention & Clock fallback when empty/disabled
    #[test]
    fn sticky_panel_retained_on_collapse_and_falls_back_to_clock_when_empty() {
        let cfg = AppConfig {
            language: UiLanguage::En,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg);
        let mut out = PendingActions::default();

        // Open Screenshots panel, then toggle again to collapse -> active_panel stays sticky.
        ctrl.open_or_toggle_panel(
            ExpandedPanel::Screenshots,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
        assert_eq!(ctrl.active_panel, ExpandedPanel::Screenshots);
        assert!(out.ensure_gallery_thumbs);

        let mut out2 = PendingActions::default();
        ctrl.open_or_toggle_panel(
            ExpandedPanel::Screenshots,
            1_000,
            1_000_000,
            &mut out2,
            test_measure,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
        assert_eq!(ctrl.active_panel, ExpandedPanel::Screenshots);

        // Empty screenshots -> Clock fallback in Pill mode.
        let eff_empty = ctrl.effective_pill_activities(1_000, 1_000_000);
        assert_eq!(
            eff_empty.main().map(|a| a.provider_id.as_str()),
            Some("clock")
        );

        // Non-empty screenshots -> sticky screenshot summary in Pill mode.
        ctrl.shelf
            .push_screenshot("/tmp/shot1.png", 1280, 720, 1_000);
        let eff_shot = ctrl.effective_pill_activities(1_000, 1_000_000);
        let main = eff_shot.main().expect("sticky screenshot activity");
        assert_eq!(main.provider_id, "screenshot");
        assert_eq!(main.title, "Shots (1)");
        assert_eq!(main.subtitle.as_deref(), Some("1280×720"));

        // Empty clipboard -> Clock fallback; populated clipboard -> sticky clipboard summary.
        ctrl.active_panel = ExpandedPanel::ShelfClipboard;
        assert_eq!(
            ctrl.effective_pill_activities(1_000, 1_000_000)
                .main()
                .map(|a| a.provider_id.as_str()),
            Some("clock")
        );
        ctrl.shelf.push_text("hello world", 1_000);
        let eff_cb = ctrl.effective_pill_activities(1_000, 1_000_000);
        assert_eq!(
            eff_cb.main().map(|a| a.provider_id.as_str()),
            Some("clipboard")
        );
        assert_eq!(
            eff_cb.main().and_then(|a| a.subtitle.as_deref()),
            Some("hello world")
        );

        // Empty file shelf -> Clock fallback; populated file shelf -> sticky file summary.
        ctrl.active_panel = ExpandedPanel::ShelfFiles;
        assert_eq!(
            ctrl.effective_pill_activities(1_000, 1_000_000)
                .main()
                .map(|a| a.provider_id.as_str()),
            Some("clock")
        );
        ctrl.shelf
            .push_files(&["/tmp/report.pdf".to_string()], 1_000);
        let eff_files = ctrl.effective_pill_activities(1_000, 1_000_000);
        assert_eq!(
            eff_files.main().map(|a| a.provider_id.as_str()),
            Some("files")
        );

        // Disabled weather -> Clock fallback; Power panel -> renders power summary.
        ctrl.active_panel = ExpandedPanel::Weather;
        assert_eq!(
            ctrl.effective_pill_activities(1_000, 1_000_000)
                .main()
                .map(|a| a.provider_id.as_str()),
            Some("clock")
        );

        ctrl.power.update_sample(
            PowerSnapshot {
                has_battery: true,
                on_ac: false,
                charging: false,
                percent: 64,
                energy_saver: false,
                remaining_seconds: None,
            },
            UiLanguage::En,
        );
        ctrl.active_panel = ExpandedPanel::Power;
        let eff_power = ctrl.effective_pill_activities(1_000, 1_000_000);
        assert_eq!(
            eff_power.main().map(|a| a.provider_id.as_str()),
            Some("power")
        );
        assert_eq!(eff_power.main().map(|a| a.title.as_str()), Some("64%"));
    }

    // 2. Transient alert preemption over sticky panel
    #[test]
    fn transient_alerts_preempt_sticky_panel_until_cleared() {
        let mut ctrl = make_controller(AppConfig::default());
        ctrl.shelf.push_text("copied snippet", 1_000);
        ctrl.active_panel = ExpandedPanel::ShelfClipboard;

        assert_eq!(
            ctrl.effective_pill_activities(1_000, 1_000_000)
                .main()
                .map(|a| a.provider_id.as_str()),
            Some("clipboard")
        );

        let mut out = PendingActions::default();
        ctrl.show_transient_notice(
            "n1",
            "\u{E7BA}",
            "Alert!",
            500,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert_eq!(
            ctrl.effective_pill_activities(1_000, 1_000_000)
                .main()
                .map(|a| a.provider_id.as_str()),
            Some("notice")
        );

        // Once the transient notice expires, sticky Clipboard panel returns.
        let _ = ctrl.scheduler.expire_due(500 + 2_500);
        assert_eq!(
            ctrl.effective_pill_activities(1_000, 1_000_000)
                .main()
                .map(|a| a.provider_id.as_str()),
            Some("clipboard")
        );
    }

    // 3. resolve_expanded_panel auto-routing and config gating
    #[test]
    fn resolve_expanded_panel_honors_sticky_and_config_gates() {
        let cfg = AppConfig {
            weather_enabled: false,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg);

        // Default clock activity -> ExpandedPanel::Clock.
        assert_eq!(ctrl.resolve_expanded_panel(), ExpandedPanel::Clock);

        // Weather activity while weather_enabled == false -> still Clock.
        let mut w_act = IslandActivity::new("w1", "weather", "22°");
        w_act.priority = ActivityPriority::High;
        w_act.wants_main_slot = true;
        ctrl.scheduler.upsert("weather", w_act, 100);
        assert_eq!(ctrl.resolve_expanded_panel(), ExpandedPanel::Clock);

        // Enable weather -> resolves to Weather.
        ctrl.config.weather_enabled = true;
        assert_eq!(ctrl.resolve_expanded_panel(), ExpandedPanel::Weather);

        // Explicit sticky panel overrides Auto.
        ctrl.active_panel = ExpandedPanel::ShelfFiles;
        assert_eq!(ctrl.resolve_expanded_panel(), ExpandedPanel::ShelfFiles);
    }

    // 4. Hotkey expand, dot, hide, repeat-last, and delayed countdown flows
    #[test]
    fn hotkeys_drive_expand_dot_hide_and_countdown_state_machines() {
        let mut cfg = AppConfig {
            language: UiLanguage::En,
            dot_mode: true,
            ..Default::default()
        };
        cfg.screenshot.delayed_seconds = 3;
        let mut ctrl = make_controller(cfg);
        ctrl.is_hidden = true;

        // Expand wakes from Dot, unhides, and transitions to Expanded.
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Expand,
            100,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(!ctrl.is_hidden);
        assert!(!ctrl.config.dot_mode);
        assert!(out.save_config);
        assert!(out.update_visibility);
        assert!(out.notify_visual_change);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);

        // Second Expand collapses back to Pill.
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Expand,
            200,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);

        // Dot toggles dot_mode and saves config.
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Dot,
            300,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(ctrl.config.dot_mode);
        assert!(out.save_config);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Dot);

        // Hide toggles is_hidden and requests update_visibility.
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Hide,
            400,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(ctrl.is_hidden);
        assert!(out.update_visibility);

        // Delayed screenshot starts 3s countdown, unhides, arms TIMER_SHOT_COUNTDOWN, and wakes to Pill.
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotDelayed,
            500,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(!ctrl.is_hidden);
        assert_eq!(ctrl.countdown_remaining_s, Some(3));
        assert!(out.timers_to_set.contains(&(TIMER_SHOT_COUNTDOWN, 1_000)));
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.provider_id.as_str()),
            Some("countdown")
        );

        // Tick 3 -> 2 -> 1 -> launch!
        let mut out = PendingActions::default();
        ctrl.tick_screenshot_countdown(1_500, 1_001, 1_001_000, &mut out, test_measure);
        assert_eq!(ctrl.countdown_remaining_s, Some(2));
        assert!(!out.launch_screenshot);

        let mut out = PendingActions::default();
        ctrl.tick_screenshot_countdown(2_500, 1_002, 1_002_000, &mut out, test_measure);
        assert_eq!(ctrl.countdown_remaining_s, Some(1));
        assert!(!out.launch_screenshot);

        let mut out = PendingActions::default();
        ctrl.tick_screenshot_countdown(3_500, 1_003, 1_003_000, &mut out, test_measure);
        assert_eq!(ctrl.countdown_remaining_s, None);
        assert!(out.launch_screenshot);
        assert!(out.timers_to_kill.contains(&TIMER_SHOT_COUNTDOWN));

        // Pressing ScreenshotDelayed twice cancels with a transient notice.
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotDelayed,
            4_000,
            1_004,
            1_004_000,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.countdown_remaining_s, Some(3));
        let mut cancel_out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotDelayed,
            4_200,
            1_004,
            1_004_200,
            &mut cancel_out,
            test_measure,
        );
        assert_eq!(ctrl.countdown_remaining_s, None);
        assert!(cancel_out.timers_to_kill.contains(&TIMER_SHOT_COUNTDOWN));
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.id.as_str()),
            Some("shot:countdown:cancel")
        );

        // Repeat last without prior region shows notice; with region sets launch_repeat_screenshot.
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotRepeatLast,
            5_000,
            1_005,
            1_005_000,
            &mut out,
            test_measure,
        );
        assert!(out.launch_repeat_screenshot.is_none());
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.id.as_str()),
            Some("shot:repeat:none")
        );

        let region = RectI32::new(10, 20, 300, 200);
        ctrl.config.screenshot.last_region = Some(region);
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotRepeatLast,
            5_100,
            1_005,
            1_005_100,
            &mut out,
            test_measure,
        );
        assert_eq!(out.launch_repeat_screenshot, Some(region));
    }

    // 5. Media playback handoff and auto-reset
    #[test]
    fn media_playback_handoff_clears_screenshot_and_auto_resets_when_stopped() {
        let mut ctrl = make_controller(AppConfig::default());
        let mut out = PendingActions::default();

        // Land a screenshot first so active_panel == Screenshots and scheduler has "screenshot".
        let res = sample_capture_result(Some(PathBuf::from("/tmp/s.png")), true);
        ctrl.apply_screenshot_capsule(
            res,
            Some(PathBuf::from("/tmp/s.png")),
            false,
            false,
            100,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.active_panel, ExpandedPanel::Screenshots);
        assert!(ctrl.scheduler.current_of("screenshot").is_some());

        // Start playing media -> clears screenshot activity, switches active_panel to Media, caches cover.
        ctrl.media.set_snapshot(Some(sample_media_snapshot(
            MediaPlaybackState::Playing,
            "Moonlight",
        )));
        let dirty = ctrl.reconcile_media_state(false, true, 200, 100_000);
        assert!(dirty);
        assert_eq!(ctrl.active_panel, ExpandedPanel::Media);
        assert!(ctrl.scheduler.current_of("screenshot").is_none());
        assert!(ctrl.scheduler.current_of("media").is_some());
        assert!(ctrl.cover_thumb.is_some());

        // Stopping media while collapsed (Pill) auto-resets active_panel back to Auto.
        ctrl.media.set_snapshot(Some(sample_media_snapshot(
            MediaPlaybackState::Stopped,
            "Moonlight",
        )));
        let dirty = ctrl.reconcile_media_state(true, true, 300, 101_000);
        assert!(dirty);
        assert!(ctrl.scheduler.current_of("media").is_none());
        assert_eq!(ctrl.active_panel, ExpandedPanel::Auto);

        // Stopping media while Expanded keeps active_panel == Media so user isn't yanked away.
        ctrl.media.set_snapshot(Some(sample_media_snapshot(
            MediaPlaybackState::Playing,
            "Track 2",
        )));
        let _ = ctrl.reconcile_media_state(false, true, 400, 102_000);
        ctrl.animator.set_visual_state(
            IslandVisualState::Expanded,
            EXPANDED_DEFAULT_WIDTH_DIP,
            false,
            true,
        );
        ctrl.media.set_snapshot(None);
        let _ = ctrl.reconcile_media_state(true, true, 500, 103_000);
        assert_eq!(ctrl.active_panel, ExpandedPanel::Media);
    }

    // 6. Screenshot gallery capsule state updates
    #[test]
    fn screenshot_capsule_updates_config_gallery_thumbs_and_subtitles() {
        let cfg = AppConfig {
            language: UiLanguage::En,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg);
        ctrl.is_hidden = true;

        let mut res = sample_capture_result(Some(PathBuf::from("/tmp/shot_a.png")), false);
        res.updated_tool_styles
            .insert("rect".into(), ToolStylePreset::default());

        let mut out = PendingActions::default();
        ctrl.apply_screenshot_capsule(
            res,
            Some(PathBuf::from("/tmp/shot_a.png")),
            false,
            false,
            1_000,
            2_000,
            2_000_000,
            &mut out,
            test_measure,
        );

        assert!(!ctrl.is_hidden);
        assert!(out.update_visibility);
        assert!(out.save_config);
        assert!(out.save_shelf);
        assert!(out.sync_expiry_timer);
        assert!(out.notify_visual_change);
        assert!(out.raise_topmost);
        assert_eq!(
            ctrl.config.screenshot.last_region,
            Some(RectI32::new(100, 120, 400, 300))
        );
        assert!(ctrl.config.screenshot.tool_styles.contains_key("rect"));
        assert_eq!(ctrl.active_panel, ExpandedPanel::Screenshots);
        assert_eq!(ctrl.shelf.screenshots.len(), 1);
        let id = ctrl.shelf.screenshots[0].id;
        assert!(ctrl.gallery_thumbs.contains_key(&id));
        let main = ctrl.scheduler.peek_main().expect("screenshot activity");
        assert_eq!(main.title, "Shot 400×300");
        assert_eq!(main.subtitle.as_deref(), Some("Saved · Drag out"));
        assert_eq!(main.auto_dismiss_after_ms, Some(12_000));
    }

    // 7. Expanded body click routing (Media, Screenshots, ShelfClipboard, ShelfFiles)
    #[test]
    fn expanded_body_clicks_route_media_screenshots_and_shelf_controls() {
        let cfg = AppConfig {
            language: UiLanguage::En,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg);

        // When collapsed, expanded body click returns false.
        let mut out = PendingActions::default();
        assert!(!ctrl.handle_expanded_body_click(
            0,
            0,
            100.0,
            20.0,
            100,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));

        // Expand to Media panel and click Prev / PlayPause / Next / Output Pill.
        ctrl.open_or_toggle_panel(
            ExpandedPanel::Media,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        // Settle the animator so body_rect() reflects the full expanded 420x160 geometry.
        for _ in 0..10 {
            ctrl.animator.tick(0.1, true);
        }
        let body = ctrl.animator.body_rect();
        let mc = compute_media_controls_layout(body);

        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            mc.prev.center_x(),
            mc.prev.center_y(),
            200,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            mc.play_pause.center_x(),
            mc.play_pause.center_y(),
            201,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            mc.next.center_x(),
            mc.next.center_y(),
            202,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert_eq!(
            out.media_commands,
            vec![
                MediaCommand::Previous,
                MediaCommand::PlayPause,
                MediaCommand::Next
            ]
        );

        // Output pill with 1 device -> notice + audio device poll request.
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            mc.output_pill.center_x(),
            mc.output_pill.center_y(),
            210,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert!(
            out.provider_poll_request
                .as_ref()
                .is_some_and(|r| r.poll_audio_devices)
        );
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.id.as_str()),
            Some("vol:out:one")
        );

        // Output pill with 2 devices -> requests switching to the second device.
        ctrl.audio_devices = vec![
            AudioOutputDevice {
                id: "dev-1".into(),
                name: "Speakers".into(),
                is_default: true,
                is_headphone: false,
            },
            AudioOutputDevice {
                id: "dev-2".into(),
                name: "Headphones".into(),
                is_default: false,
                is_headphone: true,
            },
        ];
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            mc.output_pill.center_x(),
            mc.output_pill.center_y(),
            220,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert_eq!(
            out.provider_poll_request
                .and_then(|r| r.switch_audio_output_id),
            Some("dev-2".into())
        );

        // Screenshots panel: pin, card click (drag+copy), delete.
        ctrl.shelf.push_screenshot("/tmp/s1.png", 800, 600, 1_000);
        ctrl.active_panel = ExpandedPanel::Screenshots;
        let sg = compute_screenshot_gallery_layout(body, 1);

        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            10,
            20,
            sg.cards[0].pin_btn.center_x(),
            sg.cards[0].pin_btn.center_y(),
            300,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert!(ctrl.shelf.screenshots[0].pinned);
        assert!(out.save_shelf && out.render_now);

        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            15,
            25,
            sg.cards[0].card.center_x(),
            sg.cards[0].card.center_y(),
            310,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert!(out.set_capture);
        assert_eq!(
            ctrl.pending_click_action,
            Some(PendingClickAction::CopyScreenshot(PathBuf::from(
                "/tmp/s1.png"
            )))
        );

        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sg.cards[0].del_btn.center_x(),
            sg.cards[0].del_btn.center_y(),
            320,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert!(ctrl.shelf.screenshots.is_empty());
        assert!(out.save_shelf && out.ensure_gallery_thumbs && out.render_now);

        // ShelfClipboard: row click queues write_clipboard_text; clear removes unpinned.
        ctrl.shelf.push_text("secret clip", 1_000);
        ctrl.active_panel = ExpandedPanel::ShelfClipboard;
        let sl = compute_shelf_panel_layout(body, 1);

        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sl.rows[0].row.center_x(),
            sl.rows[0].row.center_y(),
            400,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert_eq!(out.write_clipboard_text.as_deref(), Some("secret clip"));

        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sl.clear_btn.center_x(),
            sl.clear_btn.center_y(),
            410,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert!(ctrl.shelf.clipboard.is_empty());
        assert!(out.save_shelf && out.sync_shelf_expiry_timer && out.render_now);

        // ShelfFiles: row click sets OpenFile pending action and set_capture.
        ctrl.shelf.push_files(&["/tmp/doc.txt".into()], 1_000);
        ctrl.active_panel = ExpandedPanel::ShelfFiles;
        let fl = compute_shelf_panel_layout(body, 1);

        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            30,
            40,
            fl.rows[0].row.center_x(),
            fl.rows[0].row.center_y(),
            500,
            1_000,
            1_000_000,
            &mut out,
            test_measure
        ));
        assert!(out.set_capture);
        assert_eq!(
            ctrl.pending_click_action,
            Some(PendingClickAction::OpenFile(PathBuf::from("/tmp/doc.txt")))
        );
    }

    // 8. Settings sync, panel auto-reset, suspend/resume safety net, and hotkey conflict notices
    #[test]
    fn settings_updates_sync_config_reset_disabled_panel_and_surface_hotkey_conflicts() {
        let cfg = AppConfig {
            language: UiLanguage::En,
            weather_enabled: true,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg.clone());
        ctrl.active_panel = ExpandedPanel::Weather;

        // 1) Suspend hotkeys while recording, then change hotkeys -> defers conflict check.
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![
                SettingsUpdate {
                    config: cfg.clone(),
                    autostart_enabled: false,
                    effects: vec![SettingsSideEffect::SuspendHotkeys(true)],
                },
                SettingsUpdate {
                    config: cfg.clone(),
                    autostart_enabled: false,
                    effects: vec![
                        SettingsSideEffect::ConfigChanged,
                        SettingsSideEffect::HotkeysChanged,
                    ],
                },
            ],
            true,
            100,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(ctrl.hotkeys_suspended);
        assert!(ctrl.pending_hotkey_conflict_check);
        assert!(out.unregister_hotkeys);
        assert!(!out.sync_hotkeys);

        // 2) Resume hotkeys -> sync_hotkeys + check_hotkey_conflicts enabled; reporting conflict shows notice.
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg.clone(),
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::SuspendHotkeys(false)],
            }],
            true,
            200,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(!ctrl.hotkeys_suspended);
        assert!(!ctrl.pending_hotkey_conflict_check);
        assert!(out.sync_hotkeys);
        assert!(out.check_hotkey_conflicts);

        let mut conflict_out = PendingActions::default();
        ctrl.report_hotkey_conflicts(
            &[(HotkeyKind::Screenshot, "Ctrl+Shift+A".into())],
            210,
            1_000,
            1_000_000,
            &mut conflict_out,
            test_measure,
        );
        let notice = ctrl.scheduler.peek_main().expect("conflict notice");
        assert_eq!(notice.id, "hk:conflict");
        assert!(notice.title.contains("Ctrl+Shift+A"));
        assert!(conflict_out.sync_expiry_timer && conflict_out.notify_visual_change);

        // 3) Disabling Weather + Media + changing scale/lang/dot_mode resets active_panel to Auto
        //    and emits all corresponding deferred intents.
        let mut next_cfg = cfg.clone();
        next_cfg.weather_enabled = false;
        next_cfg.media_enabled = false;
        next_cfg.language = UiLanguage::Zh;
        next_cfg.dot_mode = true;
        next_cfg.island_scale = IslandScalePreset::Large;
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: next_cfg,
                autostart_enabled: true,
                effects: vec![
                    SettingsSideEffect::ConfigChanged,
                    SettingsSideEffect::SetAutoStart(true),
                    SettingsSideEffect::RefreshWeather,
                ],
            }],
            true,
            300,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.active_panel, ExpandedPanel::Auto);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Dot);
        assert_eq!(out.set_autostart, Some(true));
        assert_eq!(out.set_media_loopback_active, Some(false));
        assert!(out.save_config);
        assert!(out.refresh_clock);
        assert!(out.reposition_and_resize);
        assert!(out.refresh_weather_force);
        assert!(out.sync_poll_timers);
        assert!(out.sync_shelf_expiry_timer);
        assert!(out.notify_visual_change);

        // 4) Safety net: if Settings closes while hotkeys are suspended, empty update restores hotkeys.
        ctrl.hotkeys_suspended = true;
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            Vec::new(),
            false,
            400,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(!ctrl.hotkeys_suspended);
        assert!(out.sync_hotkeys);
    }

    #[test]
    fn settings_toggle_privacy_provider_syncs_watcher_and_clears_state() {
        let mut cfg = AppConfig::default();
        let mut ctrl = make_controller(cfg.clone());
        let act = ctrl
            .privacy
            .update_sample(
                dland_providers::privacy::PrivacySnapshot {
                    mic_active: true,
                    cam_active: false,
                    mic_apps: vec!["Zoom".into()],
                    cam_apps: Vec::new(),
                },
                UiLanguage::En,
            )
            .expect("privacy notice");
        let _ = ctrl.scheduler.upsert("privacy", act, 100);
        assert!(ctrl.privacy.snapshot().mic_active);
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.provider_id.as_str()),
            Some("privacy")
        );

        // Disabling privacy clears cached privacy snapshot, scheduler entry, and requests watcher sync.
        cfg.providers.insert("privacy".into(), false);
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg.clone(),
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            200,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(out.sync_privacy_watcher);
        assert!(!ctrl.privacy.snapshot().any_active());
        assert_ne!(
            ctrl.scheduler.peek_main().map(|a| a.provider_id.as_str()),
            Some("privacy")
        );

        // Re-enabling privacy requests watcher sync again.
        cfg.providers.insert("privacy".into(), true);
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg,
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            300,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(out.sync_privacy_watcher);
    }

    #[test]
    fn disabling_and_reenabling_volume_requests_watcher_sync_and_clears_state() {
        use dland_providers::volume::VolumeSnapshot;

        let mut cfg = AppConfig::default();
        cfg.providers.insert("volume".into(), true);
        let mut ctrl = make_controller(cfg.clone());

        // Seed and trigger a volume HUD activity.
        let mut out_seed = PendingActions::default();
        ctrl.apply_volume_snapshot(
            VolumeSnapshot {
                level: 0.4,
                muted: false,
                device_name: "Speakers".into(),
                is_headphone: false,
            },
            100,
            &mut out_seed,
        );
        let mut out_chg = PendingActions::default();
        ctrl.apply_volume_snapshot(
            VolumeSnapshot {
                level: 0.65,
                muted: false,
                device_name: "Speakers".into(),
                is_headphone: false,
            },
            150,
            &mut out_chg,
        );
        assert!(ctrl.scheduler.current_of("volume").is_some());
        assert!(ctrl.volume.snapshot().is_some());

        // Disabling volume clears cached volume snapshot, scheduler entry, and requests watcher sync.
        cfg.providers.insert("volume".into(), false);
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg.clone(),
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            200,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(out.sync_volume_watcher);
        assert!(ctrl.volume.snapshot().is_none());
        assert!(ctrl.scheduler.current_of("volume").is_none());

        // Re-enabling volume requests watcher sync again.
        cfg.providers.insert("volume".into(), true);
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg,
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            300,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(out.sync_volume_watcher);
    }

    #[test]
    fn settings_network_toggle_syncs_watcher_and_clears_state() {
        let mut cfg = AppConfig {
            language: UiLanguage::En,
            ..Default::default()
        };
        cfg.providers.insert("network".into(), true);
        let mut ctrl = make_controller(cfg.clone());

        // Seed baseline and trigger a transition notice so network state & scheduler are populated.
        let mut out_seed = PendingActions::default();
        ctrl.apply_network_connectivity(NetworkConnectivity::Internet, 100, &mut out_seed);
        assert!(!out_seed.notify_visual_change);
        let mut out_drop = PendingActions::default();
        ctrl.apply_network_connectivity(NetworkConnectivity::Disconnected, 150, &mut out_drop);
        assert!(out_drop.notify_visual_change);
        assert!(out_drop.sync_expiry_timer);
        assert_eq!(out_drop.sync_scheduler_geometry, Some(true));
        assert!(ctrl.scheduler.current_of("network").is_some());
        assert_eq!(
            ctrl.network.connectivity(),
            Some(NetworkConnectivity::Disconnected)
        );

        // Disabling network clears cached baseline, scheduler entry, and requests watcher sync.
        cfg.providers.insert("network".into(), false);
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg.clone(),
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            200,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(out.sync_network_watcher);
        assert_eq!(ctrl.network.connectivity(), None);
        assert!(ctrl.scheduler.current_of("network").is_none());

        // Re-enabling network requests watcher sync again.
        cfg.providers.insert("network".into(), true);
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg,
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            300,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(out.sync_network_watcher);
    }

    #[test]
    fn apply_network_connectivity_respects_disabled_and_visibility_gates() {
        let mut cfg = AppConfig {
            language: UiLanguage::En,
            ..Default::default()
        };
        cfg.providers.insert("network".into(), true);
        let mut ctrl = make_controller(cfg);

        // Initial sample seeds baseline without emitting a capsule.
        let mut out1 = PendingActions::default();
        ctrl.apply_network_connectivity(NetworkConnectivity::Internet, 1_000, &mut out1);
        assert!(!out1.notify_visual_change);
        assert!(ctrl.scheduler.current_of("network").is_none());
        assert_eq!(
            ctrl.network.connectivity(),
            Some(NetworkConnectivity::Internet)
        );

        // While hidden, connectivity event updates baseline but does NOT wake or notify UI.
        ctrl.is_hidden = true;
        let mut out_hidden = PendingActions::default();
        ctrl.apply_network_connectivity(NetworkConnectivity::Disconnected, 2_000, &mut out_hidden);
        assert_eq!(
            ctrl.network.connectivity(),
            Some(NetworkConnectivity::Disconnected)
        );
        assert!(!out_hidden.notify_visual_change);
        assert!(out_hidden.sync_scheduler_geometry.is_none());
        assert!(ctrl.scheduler.current_of("network").is_none());

        // While yielding to fullscreen, connectivity event updates baseline without waking UI.
        ctrl.is_hidden = false;
        ctrl.is_yielding_fullscreen = true;
        let mut out_fs = PendingActions::default();
        ctrl.apply_network_connectivity(NetworkConnectivity::LocalOnly, 3_000, &mut out_fs);
        assert_eq!(
            ctrl.network.connectivity(),
            Some(NetworkConnectivity::LocalOnly)
        );
        assert!(!out_fs.notify_visual_change);
        assert!(ctrl.scheduler.current_of("network").is_none());

        // Visible transition back to Internet emits the capsule normally.
        ctrl.is_yielding_fullscreen = false;
        let mut out_vis = PendingActions::default();
        ctrl.apply_network_connectivity(NetworkConnectivity::Internet, 4_000, &mut out_vis);
        assert!(out_vis.notify_visual_change);
        assert!(out_vis.sync_expiry_timer);
        assert_eq!(out_vis.sync_scheduler_geometry, Some(true));
        let act = ctrl
            .scheduler
            .current_of("network")
            .expect("visible transition should upsert network activity");
        assert_eq!(act.title, "Back Online");

        // Disabled provider ignores incoming events completely.
        ctrl.config.providers.insert("network".into(), false);
        let mut out_dis = PendingActions::default();
        ctrl.apply_network_connectivity(NetworkConnectivity::Disconnected, 5_000, &mut out_dis);
        assert!(!out_dis.notify_visual_change);
        assert_eq!(
            ctrl.network.connectivity(),
            Some(NetworkConnectivity::Internet)
        );
    }

    #[test]
    fn poll_m4_providers_uses_controlled_network_fallback_only_when_enabled() {
        let mut ctrl = make_controller(AppConfig::default());
        ctrl.network_fallback_polling = true;

        // Tick 1 (1 % 10 == 1) polls network in fallback mode.
        let mut out1 = PendingActions::default();
        ctrl.poll_m4_providers(None, None, 1_000, 1_000, 1_000_000, &mut out1);
        assert!(
            out1.provider_poll_request
                .as_ref()
                .is_some_and(|r| r.poll_network)
        );

        // Ticks 2..10 do not poll network.
        for tick in 2..=10u64 {
            let mut out_t = PendingActions::default();
            ctrl.poll_m4_providers(
                None,
                None,
                tick * 1_000,
                tick as i64 * 1_000,
                tick as i64 * 1_000_000,
                &mut out_t,
            );
            assert!(
                out_t
                    .provider_poll_request
                    .as_ref()
                    .is_none_or(|r| !r.poll_network),
                "fallback tick {tick} should not poll network"
            );
        }

        // Tick 11 (11 % 10 == 1) polls network again in fallback mode.
        let mut out11 = PendingActions::default();
        ctrl.poll_m4_providers(None, None, 11_000, 11_000, 11_000_000, &mut out11);
        assert!(
            out11
                .provider_poll_request
                .as_ref()
                .is_some_and(|r| r.poll_network)
        );
    }

    #[test]
    fn apply_volume_snapshot_updates_hud_detects_device_switch_and_respects_disabled_gate() {
        use dland_providers::volume::VolumeSnapshot;

        let mut cfg = AppConfig {
            language: UiLanguage::En,
            ..Default::default()
        };
        cfg.providers.insert("volume".into(), true);
        let mut ctrl = make_controller(cfg);

        // 1) Initial snapshot seeds state without popping HUD or polling audio devices.
        let mut out1 = PendingActions::default();
        ctrl.apply_volume_snapshot(
            VolumeSnapshot {
                level: 0.40,
                muted: false,
                device_name: "Speakers".into(),
                is_headphone: false,
            },
            1_000,
            &mut out1,
        );
        assert!(out1.sync_expiry_timer);
        assert!(!out1.notify_visual_change);
        assert!(out1.provider_poll_request.is_none());
        assert!(ctrl.scheduler.current_of("volume").is_none());

        // 2) Same-device volume change upserts HUD without polling audio devices.
        let mut out2 = PendingActions::default();
        ctrl.apply_volume_snapshot(
            VolumeSnapshot {
                level: 0.65,
                muted: false,
                device_name: "Speakers".into(),
                is_headphone: false,
            },
            1_010,
            &mut out2,
        );
        assert!(out2.notify_visual_change);
        assert_eq!(out2.sync_scheduler_geometry, Some(true));
        assert!(out2.provider_poll_request.is_none());
        assert_eq!(
            ctrl.scheduler
                .current_of("volume")
                .map(|a| a.title.as_str()),
            Some("Volume 65%")
        );

        // 3) Device switch updates HUD and queues poll_audio_devices.
        let mut out3 = PendingActions::default();
        ctrl.apply_volume_snapshot(
            VolumeSnapshot {
                level: 0.65,
                muted: false,
                device_name: "WH-1000XM5 Headphones".into(),
                is_headphone: true,
            },
            1_020,
            &mut out3,
        );
        assert!(out3.notify_visual_change);
        assert_eq!(out3.sync_scheduler_geometry, Some(true));
        assert!(
            out3.provider_poll_request
                .as_ref()
                .is_some_and(|r| r.poll_audio_devices && !r.poll_volume)
        );

        // 4) Disabled volume gate ignores incoming snapshots.
        ctrl.config.providers.insert("volume".into(), false);
        let _ = ctrl.scheduler.clear("volume", 1_030);
        let mut out4 = PendingActions::default();
        ctrl.apply_volume_snapshot(
            VolumeSnapshot {
                level: 0.90,
                muted: true,
                device_name: "DAC".into(),
                is_headphone: false,
            },
            1_040,
            &mut out4,
        );
        assert!(!out4.notify_visual_change);
        assert!(out4.provider_poll_request.is_none());
        assert!(ctrl.scheduler.current_of("volume").is_none());
    }

    #[test]
    fn clipboard_pin_reorders_ui_view_resets_pager_and_targets_correct_rows() {
        let mut ctrl = make_controller(AppConfig::default());
        ctrl.animator
            .set_visual_state(IslandVisualState::Expanded, 0.0, false, true);
        ctrl.active_panel = ExpandedPanel::ShelfClipboard;

        ctrl.shelf.push_text("clip-1", 100);
        ctrl.shelf.push_text("clip-2", 200);
        ctrl.shelf.push_text("clip-3", 300);
        ctrl.shelf.push_text("clip-4", 400);

        let body = ctrl.animator.body_rect();

        // Advance to page 2 (contains only "clip-1" at row 0).
        assert!(ctrl.storage_pagers.clipboard.apply_wheel(
            -120,
            dland_core::storage_pager::WheelAxis::Vertical,
            ctrl.shelf.clipboard.len(),
            SHELF_VISIBLE_ROWS
        ));
        let page2_view = ctrl.build_shelf_render_view(false);
        assert_eq!(page2_view.page_index, 1);
        assert_eq!(page2_view.items.len(), 1);
        assert_eq!(page2_view.items[0].label, "clip-1");

        // Clicking pin on page 2 pins "clip-1", moves it to index 0, and resets pager to page 0.
        let sl_page2 = compute_shelf_panel_layout(body, page2_view.items.len());
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sl_page2.rows[0].pin_btn.center_x(),
            sl_page2.rows[0].pin_btn.center_y(),
            100,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        ));
        assert!(out.save_shelf && out.sync_shelf_expiry_timer && out.render_now);

        let view = ctrl.build_shelf_render_view(false);
        assert_eq!(view.page_index, 0);
        let labels: Vec<&str> = view.items.iter().map(|i| i.label.as_str()).collect();
        assert_eq!(labels, vec!["clip-1", "clip-4", "clip-3"]);
        assert!(view.items[0].pinned);
        assert!(!view.items[1].pinned);

        // Clicking row 0 copies the pinned item ("clip-1"); clicking row 1 copies "clip-4".
        let sl = compute_shelf_panel_layout(body, view.items.len());
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sl.rows[0].row.center_x(),
            sl.rows[0].row.center_y(),
            110,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        ));
        assert_eq!(out.write_clipboard_text.as_deref(), Some("clip-1"));

        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sl.rows[1].row.center_x(),
            sl.rows[1].row.center_y(),
            120,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        ));
        assert_eq!(out.write_clipboard_text.as_deref(), Some("clip-4"));

        // Deleting row 2 deletes "clip-3" while keeping "clip-1" pinned at the top.
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sl.rows[2].del_btn.center_x(),
            sl.rows[2].del_btn.center_y(),
            130,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        ));
        let view = ctrl.build_shelf_render_view(false);
        let labels: Vec<&str> = view.items.iter().map(|i| i.label.as_str()).collect();
        assert_eq!(labels, vec!["clip-1", "clip-4", "clip-2"]);

        // Unpinning row 0 restores "clip-1" below newer unpinned items.
        let sl = compute_shelf_panel_layout(body, view.items.len());
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sl.rows[0].pin_btn.center_x(),
            sl.rows[0].pin_btn.center_y(),
            140,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        ));
        let view = ctrl.build_shelf_render_view(false);
        let labels: Vec<&str> = view.items.iter().map(|i| i.label.as_str()).collect();
        assert_eq!(labels, vec!["clip-4", "clip-2", "clip-1"]);
        assert!(view.items.iter().all(|i| !i.pinned));
    }

    #[test]
    fn agy_render_view_works_plugin_free_in_zh_and_en_with_full_local_telemetry() {
        use dland_core::agy::{
            AgyContextCategorySlice, AgyContextWindowSnapshot, AgyLatestGenerationStats,
            AgySessionStats, AgyTaskChecklistProgress,
        };
        use dland_providers::agy_monitor::AgyMonitorSnapshot;

        let now_ms = 1_750_000_000_000i64;
        let mut ctrl = make_controller(AppConfig {
            language: UiLanguage::Zh,
            ..AppConfig::default()
        });
        ctrl.agy.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            is_running: false,
            agent_state: AgyAgentState::WaitingForUser,
            active_model_name: Some("gemini-2.5-pro-high".into()),
            conversation_key: Some("opaque-conv-1".into()),
            context_window: Some(AgyContextWindowSnapshot {
                used_tokens: 128_000,
                max_context_tokens: 200_000,
                categories: vec![
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::ChatMessages,
                        is_instructions_and_tools: false,
                        tokens: 90_000,
                    },
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::Tools,
                        is_instructions_and_tools: true,
                        tokens: 24_000,
                    },
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::SystemPrompt,
                        is_instructions_and_tools: true,
                        tokens: 8_000,
                    },
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::McpTools,
                        is_instructions_and_tools: true,
                        tokens: 4_000,
                    },
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::Rules,
                        is_instructions_and_tools: true,
                        tokens: 2_000,
                    },
                ],
                sampled_at_ms: now_ms,
                tokens_per_minute: Some(3_200.0),
                estimated_time_to_full_secs: Some(22 * 60),
                last_compacted_saved_tokens: Some(42_000),
            }),
            latest_generation: Some(AgyLatestGenerationStats {
                input_tokens: 2_000,
                cache_read_tokens: 8_000,
                output_tokens: 1_800,
                is_provider_reported: true,
            }),
            session_stats: Some(AgySessionStats {
                total_turns: 12,
                total_steps: 48,
                error_steps: 2,
                cumulative_input_tokens: 24_000,
                cumulative_cache_read_tokens: 76_000,
                cumulative_output_tokens: 24_500,
            }),
            checklist: Some(AgyTaskChecklistProgress {
                done: 3,
                in_progress: 0,
                pending: 0,
                skipped: 1,
                failed: 1,
                total: 5,
                source_step_idx: 44,
            }),
            last_activity_ms: Some(now_ms - 3 * 60_000),
            active_session_count: 2,
            sampled_at_ms: now_ms,
            ..Default::default()
        });

        let zh = ctrl.build_agy_render_view(now_ms);
        assert!(zh.has_data);
        assert!(zh.pools.is_empty());
        assert!(zh.quota_summary.is_empty());
        assert_eq!(zh.agent_state, AgyAgentState::WaitingForUser);
        assert_eq!(zh.status_pill, "待你确认");
        assert_eq!(zh.metrics.len(), 3);
        assert_eq!(zh.metrics[0].value, "12 轮 · 48 步");
        assert!(zh.metrics[0].detail.contains("2 错误"));
        assert_eq!(zh.metrics[1].value, "80%");
        assert!(zh.metrics[1].detail.contains("均值 76%"));
        assert!(zh.metrics[1].detail.contains("实测"));
        assert_eq!(zh.metrics[2].value, "1.8K");
        assert!(zh.metrics[2].detail.contains("24.5K"));

        // Persisted checklist with failed & skipped counts even when not running.
        let cl = zh.checklist.expect("persisted checklist");
        assert!(cl.has_issues);
        assert!(cl.label.contains("3/5"));
        assert!(cl.label.contains("1 失败"));
        assert!(cl.label.contains("1 跳过"));

        // Burn rate, ETA, and compaction all appear together without overwriting.
        assert!(zh.context_label.contains("128K / 200K (64%)"));
        assert!(zh.context_label.contains("实测"));
        assert!(zh.context_meta_right.contains("+3.2K/min"));
        assert!(zh.context_meta_right.contains("~22m"));
        assert!(zh.context_meta_right.contains("压缩 -42K"));

        // Top 4 categories in legend with localized ZH labels.
        assert_eq!(zh.context_legend.len(), 4);
        assert_eq!(zh.context_legend[0].label, "对话");
        assert_eq!(zh.context_legend[1].label, "工具");
        assert_eq!(zh.context_legend[2].label, "系统");
        assert_eq!(zh.context_legend[3].label, "MCP");

        // Switch to English and verify localization.
        ctrl.config.language = UiLanguage::En;
        let en = ctrl.build_agy_render_view(now_ms);
        assert_eq!(en.status_pill, "Waiting");
        assert!(en.context_label.contains("Exact"));
        assert!(en.context_meta_right.contains("+3.2K/min"));
        assert!(en.context_meta_right.contains("~22m"));
        assert!(en.context_meta_right.contains("Compact -42K"));
        assert_eq!(en.context_legend[0].label, "Chat");
        assert_eq!(en.context_legend[1].label, "Tools");
        let en_cl = en.checklist.expect("en checklist");
        assert!(en_cl.label.contains("1 failed"));
        assert!(en_cl.label.contains("1 skipped"));

        // Opening AGY panel switches expanded height to EXPANDED_HEIGHT_AGY; switching to Clock restores EXPANDED_HEIGHT.
        let mut out = PendingActions::default();
        ctrl.open_or_toggle_panel(
            ExpandedPanel::AgyQuota,
            now_ms / 1_000,
            now_ms,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.animator.expanded_height_dip(), EXPANDED_HEIGHT_AGY);
        ctrl.open_or_toggle_panel(
            ExpandedPanel::Clock,
            now_ms / 1_000,
            now_ms,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.animator.expanded_height_dip(), EXPANDED_HEIGHT);
    }

    // 11. Background worker provider results: audio devices, output switch, network & volume
    #[test]
    fn apply_worker_provider_results_updates_audio_devices_network_volume_and_switch_notices() {
        use dland_providers::network::NetworkConnectivity;
        use dland_providers::volume::VolumeSnapshot;

        let mut cfg = AppConfig {
            language: UiLanguage::Zh,
            ..Default::default()
        };
        cfg.providers.insert("network".into(), true);
        cfg.providers.insert("volume".into(), true);
        let mut ctrl = make_controller(cfg);

        // 1) Initial audio devices + network baseline (Internet) + volume baseline (Speakers).
        let devices = vec![
            AudioOutputDevice {
                id: "spk".into(),
                name: "Speakers".into(),
                is_default: true,
                is_headphone: false,
            },
            AudioOutputDevice {
                id: "hp".into(),
                name: "Headphones".into(),
                is_default: false,
                is_headphone: true,
            },
        ];
        let mut out = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                audio_devices: Some(devices.clone()),
                network: Some(Some(NetworkConnectivity::Internet)),
                volume: Some(Some(VolumeSnapshot {
                    level: 0.4,
                    muted: false,
                    device_name: "Speakers".into(),
                    is_headphone: false,
                })),
                switched_audio_device_name: None,
                ..Default::default()
            },
            1_000,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.audio_devices, devices);
        assert!(out.sync_expiry_timer);
        assert!(out.notify_visual_change);
        assert_eq!(out.sync_scheduler_geometry, Some(false));
        assert!(out.provider_poll_request.is_none());

        // 2) Implicit audio output switch via volume snapshot + network transition to Disconnected.
        let mut out2 = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                audio_devices: None,
                network: Some(Some(NetworkConnectivity::Disconnected)),
                volume: Some(Some(VolumeSnapshot {
                    level: 0.65,
                    muted: false,
                    device_name: "Headphones".into(),
                    is_headphone: true,
                })),
                switched_audio_device_name: None,
                ..Default::default()
            },
            2_000,
            2_000,
            2_000_000,
            &mut out2,
            test_measure,
        );
        assert!(
            out2.provider_poll_request
                .as_ref()
                .is_some_and(|r| r.poll_audio_devices),
            "implicit audio device switch should re-poll audio devices"
        );
        assert_eq!(out2.sync_scheduler_geometry, Some(true));
        assert!(ctrl.scheduler.current_of("network").is_some());
        assert!(ctrl.scheduler.current_of("volume").is_some());

        // 3) Explicit switched_audio_device_name emits localized ZH notice and suppresses duplicate device poll.
        let mut out3 = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                audio_devices: None,
                network: None,
                volume: Some(Some(VolumeSnapshot {
                    level: 0.65,
                    muted: false,
                    device_name: "Speakers".into(),
                    is_headphone: false,
                })),
                switched_audio_device_name: Some("Speakers".into()),
                ..Default::default()
            },
            3_000,
            3_000,
            3_000_000,
            &mut out3,
            test_measure,
        );
        assert!(out3.provider_poll_request.is_none());
        let notice = ctrl
            .scheduler
            .current_of("notice")
            .expect("switch notice should be upserted");
        assert_eq!(notice.id, "vol:out:sw");
        assert_eq!(notice.title, "已切换输出: Speakers");

        // 4) EN switch notice + disabled network/volume gates ignore incoming snapshots.
        ctrl.config.language = UiLanguage::En;
        ctrl.config.providers.insert("network".into(), false);
        ctrl.config.providers.insert("volume".into(), false);
        let _ = ctrl.scheduler.clear("network", 3_500);
        let _ = ctrl.scheduler.clear("volume", 3_500);

        let mut out4 = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                audio_devices: None,
                network: Some(Some(NetworkConnectivity::Internet)),
                volume: Some(Some(VolumeSnapshot {
                    level: 0.9,
                    muted: false,
                    device_name: "DAC".into(),
                    is_headphone: true,
                })),
                switched_audio_device_name: Some("DAC".into()),
                ..Default::default()
            },
            4_000,
            4_000,
            4_000_000,
            &mut out4,
            test_measure,
        );
        assert!(ctrl.scheduler.current_of("network").is_none());
        assert!(ctrl.scheduler.current_of("volume").is_none());
        assert_eq!(
            ctrl.scheduler
                .current_of("notice")
                .map(|a| a.title.as_str()),
            Some("Output: DAC")
        );
    }

    // 12. Periodic M4 provider polling: 8 providers, 3-tick network throttle, disabled gates, fullscreen yield
    #[test]
    fn poll_m4_providers_orchestrates_all_eight_providers_throttling_gates_and_fullscreen_yield() {
        use dland_providers::agy_monitor::AgyMonitorSnapshot;
        use dland_providers::side_alerts::LockKeySnapshot;
        use dland_providers::weather::parse_open_meteo_json;

        let mut cfg = AppConfig {
            language: UiLanguage::En,
            weather_enabled: true,
            media_enabled: true,
            ..Default::default()
        };
        cfg.providers.insert("agy_quota".into(), true);
        let mut ctrl = make_controller(cfg);

        // Seed initial baselines for power & side_alerts so next sample triggers a transition.
        let _ = ctrl.power.update_sample(
            PowerSnapshot {
                has_battery: true,
                on_ac: false,
                charging: false,
                percent: 50,
                energy_saver: false,
                remaining_seconds: None,
            },
            UiLanguage::En,
        );
        let _ = ctrl.side_alerts.update_sample(
            LockKeySnapshot {
                caps_lock: false,
                num_lock: true,
            },
            UiLanguage::En,
        );
        // Seed media, weather, and AGY running snapshot.
        ctrl.media.set_snapshot(Some(sample_media_snapshot(
            MediaPlaybackState::Playing,
            "Song",
        )));
        let weather_snap = parse_open_meteo_json(
            r#"{"current":{"temperature_2m":22.0,"weather_code":0}}"#,
            "Seattle",
            1_000,
        )
        .expect("weather JSON should parse");
        ctrl.weather.set_snapshot(weather_snap);
        ctrl.agy.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            is_running: true,
            agent_state: AgyAgentState::Running,
            sampled_at_ms: 1_000_000,
            ..Default::default()
        });

        // Tick 1: m4_poll_tick == 1 -> network and volume are event-driven (not polled),
        // power/locks/media/weather/agy upserted.
        let mut out1 = PendingActions::default();
        ctrl.poll_m4_providers(
            Some(PowerSnapshot {
                has_battery: true,
                on_ac: true,
                charging: true,
                percent: 51,
                energy_saver: false,
                remaining_seconds: None,
            }),
            Some(LockKeySnapshot {
                caps_lock: true,
                num_lock: true,
            }),
            1_000,
            1_000,
            1_000_000,
            &mut out1,
        );
        assert_eq!(ctrl.m4_poll_tick, 1);
        assert!(
            out1.provider_poll_request
                .as_ref()
                .is_none_or(|r| !r.poll_network && !r.poll_volume)
        );
        assert!(out1.sync_poll_timers);
        assert!(out1.sync_expiry_timer);
        assert!(out1.notify_visual_change);
        assert_eq!(out1.sync_scheduler_geometry, Some(true));
        assert!(ctrl.scheduler.current_of("power").is_some());
        assert!(ctrl.scheduler.current_of("side_alerts").is_some());
        assert!(ctrl.scheduler.current_of("media").is_some());
        assert!(ctrl.scheduler.current_of("weather").is_some());
        assert!(ctrl.scheduler.current_of("agy_quota").is_some());

        // Tick 2..4: network and volume remain unpolled across consecutive ticks.
        for tick in 2..=4u64 {
            let mut out_t = PendingActions::default();
            ctrl.poll_m4_providers(
                None,
                None,
                tick * 1_000,
                tick as i64 * 1_000,
                tick as i64 * 1_000_000,
                &mut out_t,
            );
            assert_eq!(ctrl.m4_poll_tick, tick);
            assert!(
                out_t
                    .provider_poll_request
                    .as_ref()
                    .is_none_or(|r| !r.poll_network && !r.poll_volume),
                "tick {tick} must not poll network or volume in event-driven mode"
            );
        }

        // Fullscreen yield suppresses all provider polling and disables media loopback.
        ctrl.is_yielding_fullscreen = true;
        let mut out_fs = PendingActions::default();
        ctrl.poll_m4_providers(None, None, 5_000, 5_000, 5_000_000, &mut out_fs);
        assert_eq!(out_fs.set_media_loopback_active, Some(false));
        assert!(out_fs.provider_poll_request.is_none());
        assert!(out_fs.sync_poll_timers);
        assert!(out_fs.sync_expiry_timer);
        assert!(!out_fs.notify_visual_change);

        // Restore visibility and disable all optional providers -> scheduler entries cleared cleanly.
        ctrl.is_yielding_fullscreen = false;
        let _ = ctrl.scheduler.upsert(
            "privacy",
            IslandActivity::new("priv:1", "privacy", "Mic active"),
            5_500,
        );
        let _ = ctrl.scheduler.upsert(
            "network",
            IslandActivity::new("net:1", "network", "Offline"),
            5_500,
        );
        let _ = ctrl.scheduler.upsert(
            "volume",
            IslandActivity::new("vol:1", "volume", "50%"),
            5_500,
        );
        let _ = ctrl.scheduler.upsert(
            "agy_alert",
            IslandActivity::new("agy:alert", "agy_alert", "Quota low"),
            5_500,
        );
        for key in [
            "power",
            "privacy",
            "network",
            "volume",
            "side_alerts",
            "agy_quota",
        ] {
            ctrl.config.providers.insert(key.into(), false);
        }
        ctrl.config.weather_enabled = false;

        let mut out_dis = PendingActions::default();
        ctrl.poll_m4_providers(None, None, 6_000, 6_000, 6_000_000, &mut out_dis);
        assert!(out_dis.provider_poll_request.is_none());
        assert!(out_dis.notify_visual_change);
        for key in [
            "power",
            "privacy",
            "network",
            "volume",
            "side_alerts",
            "weather",
            "agy_quota",
            "agy_alert",
        ] {
            assert!(
                ctrl.scheduler.current_of(key).is_none(),
                "disabled provider `{key}` should be cleared from scheduler"
            );
        }
    }

    // 13. Screenshot outcome dispatch: Completed, Pinned (zero-copy), OCR, Color, Cancelled
    #[test]
    fn handle_screenshot_outcome_dispatches_completed_pinned_ocr_color_and_cancelled() {
        let mut ctrl = make_controller(AppConfig {
            language: UiLanguage::Zh,
            ..Default::default()
        });

        // Completed -> PresentCapsule
        let mut out = PendingActions::default();
        let act = ctrl.handle_screenshot_outcome(
            ScreenshotOutcome::Completed(Box::new(sample_capture_result(None, true))),
            1_000,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(matches!(
            act,
            ScreenshotOutcomeAction::PresentCapsule {
                pinned: false,
                pin_failed: false,
                ..
            }
        ));

        // Pinned -> PinAndPresent preserving raw pixel buffer without cloning
        let raw_buf: Arc<Vec<u8>> = Arc::new(vec![1u8, 2, 3, 4]);
        let raw_ptr = raw_buf.as_ptr();
        let mut out = PendingActions::default();
        let act = ctrl.handle_screenshot_outcome(
            ScreenshotOutcome::Pinned {
                result: Box::new(sample_capture_result(None, true)),
                raw_unbeautified: Some((1, 1, raw_buf)),
                beautified: true,
                beautify_preset: BeautifyPreset::Sunset,
            },
            1_100,
            1_100,
            1_100_000,
            &mut out,
            test_measure,
        );
        match act {
            ScreenshotOutcomeAction::PinAndPresent {
                raw_unbeautified: Some((w, h, moved_buf)),
                beautified: true,
                beautify_preset: BeautifyPreset::Sunset,
                ..
            } => {
                assert_eq!((w, h), (1, 1));
                assert_eq!(
                    moved_buf.as_ptr(),
                    raw_ptr,
                    "raw BGRA buffer must be moved with zero copy"
                );
            }
            other => panic!("unexpected action: {other:?}"),
        }

        // OCR copied with QR while hidden -> unhides and posts ZH notice
        ctrl.is_hidden = true;
        let mut out = PendingActions::default();
        let act = ctrl.handle_screenshot_outcome(
            ScreenshotOutcome::OcrExtracted {
                text: "你好世界".into(),
                qr_count: 2,
                copied: true,
            },
            2_000,
            2_000,
            2_000_000,
            &mut out,
            test_measure,
        );
        assert!(matches!(act, ScreenshotOutcomeAction::Handled));
        assert!(!ctrl.is_hidden);
        assert!(out.update_visibility);
        assert_eq!(
            ctrl.scheduler
                .current_of("notice")
                .map(|a| a.title.as_str()),
            Some("已复制 4 字（含 2 个二维码）")
        );

        // OCR copy failure in EN
        ctrl.config.language = UiLanguage::En;
        let mut out = PendingActions::default();
        let _ = ctrl.handle_screenshot_outcome(
            ScreenshotOutcome::OcrExtracted {
                text: "hello".into(),
                qr_count: 0,
                copied: false,
            },
            3_000,
            3_000,
            3_000_000,
            &mut out,
            test_measure,
        );
        assert_eq!(
            ctrl.scheduler
                .current_of("notice")
                .map(|a| a.title.as_str()),
            Some("OCR clipboard copy failed")
        );

        // ColorCopied success (EN) & failure (ZH) while hidden
        ctrl.is_hidden = true;
        let mut out = PendingActions::default();
        let _ = ctrl.handle_screenshot_outcome(
            ScreenshotOutcome::ColorCopied {
                color: Rgba::rgb(0xFF, 0x00, 0xAA),
                text: "#FF00AA".into(),
                copied: true,
            },
            4_000,
            4_000,
            4_000_000,
            &mut out,
            test_measure,
        );
        assert!(!ctrl.is_hidden);
        assert!(out.update_visibility);
        assert_eq!(
            ctrl.scheduler
                .current_of("notice")
                .map(|a| a.title.as_str()),
            Some("Copied #FF00AA")
        );

        ctrl.config.language = UiLanguage::Zh;
        let mut out = PendingActions::default();
        let _ = ctrl.handle_screenshot_outcome(
            ScreenshotOutcome::ColorCopied {
                color: Rgba::rgb(0x11, 0x22, 0x33),
                text: "#112233".into(),
                copied: false,
            },
            5_000,
            5_000,
            5_000_000,
            &mut out,
            test_measure,
        );
        assert_eq!(
            ctrl.scheduler
                .current_of("notice")
                .map(|a| a.title.as_str()),
            Some("取色复制失败 #112233")
        );

        // Cancelled -> Handled with no side effects
        let mut out = PendingActions::default();
        let act = ctrl.handle_screenshot_outcome(
            ScreenshotOutcome::Cancelled,
            6_000,
            6_000,
            6_000_000,
            &mut out,
            test_measure,
        );
        assert!(matches!(act, ScreenshotOutcomeAction::Handled));
        assert!(!out.notify_visual_change);
    }

    // 14. Clipboard update: gates, self-write filter, pruning, fly-in, screenshot clear & panel switch
    #[test]
    fn on_clipboard_update_handles_gates_self_write_filter_pruning_fly_in_and_panel_switch() {
        let mut ctrl = make_controller(AppConfig::default());

        // Disabled shelf -> ignores without reading clipboard
        ctrl.config.shelf_enabled = false;
        let mut read_called = false;
        let mut out = PendingActions::default();
        assert!(!ctrl.on_clipboard_update(
            10,
            1_000,
            1_000,
            1_000_000,
            &mut out,
            || {
                read_called = true;
                Some("ignored".into())
            },
            test_measure,
        ));
        assert!(!read_called);

        // Capturing -> ignores without reading clipboard
        ctrl.config.shelf_enabled = true;
        ctrl.is_capturing = true;
        assert!(!ctrl.on_clipboard_update(
            11,
            1_100,
            1_100,
            1_100_000,
            &mut out,
            || {
                read_called = true;
                Some("ignored".into())
            },
            test_measure,
        ));
        assert!(!read_called);
        ctrl.is_capturing = false;

        // Self-write sequence number -> filtered without reading clipboard
        ctrl.shelf.record_self_write_sequence(42);
        assert!(!ctrl.on_clipboard_update(
            42,
            1_200,
            1_200,
            1_200_000,
            &mut out,
            || {
                read_called = true;
                Some("self".into())
            },
            test_measure,
        ));
        assert!(!read_called);

        // Seed an active screenshot activity and non-zero clipboard page offset
        let _ = ctrl.scheduler.upsert(
            "screenshot",
            IslandActivity::new("shot:1", "screenshot", "Shot"),
            1_500,
        );
        for i in 0..5 {
            ctrl.shelf.push_text(&format!("older_{i}"), 1_000 + i);
        }
        assert!(ctrl.storage_pagers.clipboard.apply_wheel(
            -120,
            WheelAxis::Vertical,
            ctrl.shelf.clipboard.len(),
            SHELF_VISIBLE_ROWS,
        ));
        assert_eq!(
            ctrl.storage_pagers
                .clipboard
                .current_page(ctrl.shelf.clipboard.len(), SHELF_VISIBLE_ROWS),
            1
        );
        ctrl.active_panel = ExpandedPanel::Screenshots;

        // Valid long text copied while visible -> accepted, preview truncated to 34 chars, fly-in queued, screenshot cleared, panel switched
        let long_text = "abcdefghijklmnopqrstuvwxyz0123456789EXTRA";
        let mut out_ok = PendingActions::default();
        assert!(ctrl.on_clipboard_update(
            43,
            2_000,
            2_000,
            2_000_000,
            &mut out_ok,
            || Some(long_text.into()),
            test_measure,
        ));
        assert_eq!(ctrl.shelf.clipboard.len(), 6);
        assert_eq!(
            ctrl.storage_pagers
                .clipboard
                .current_page(ctrl.shelf.clipboard.len(), SHELF_VISIBLE_ROWS),
            0
        );
        assert!(out_ok.save_shelf);
        assert!(out_ok.sync_shelf_expiry_timer);
        assert!(out_ok.raise_topmost);
        assert!(out_ok.notify_visual_change);
        assert_eq!(
            out_ok.clipboard_fly_in_preview.as_deref(),
            Some("abcdefghijklmnopqrstuvwxyz01234567")
        );
        assert!(ctrl.scheduler.current_of("screenshot").is_none());
        assert_eq!(ctrl.active_panel, ExpandedPanel::ShelfClipboard);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);

        // When yielding fullscreen, text is still recorded but fly-in overlay & raise_topmost are suppressed
        ctrl.is_yielding_fullscreen = true;
        let mut out_fs = PendingActions::default();
        assert!(ctrl.on_clipboard_update(
            44,
            3_000,
            3_000,
            3_000_000,
            &mut out_fs,
            || Some("second clip".into()),
            test_measure,
        ));
        assert_eq!(ctrl.shelf.clipboard.len(), 7);
        assert!(out_fs.clipboard_fly_in_preview.is_none());
        assert!(!out_fs.raise_topmost);
        assert!(out_fs.save_shelf);
    }

    // 15. Mouse wheel routing: storage panel pagination vs master volume stepping
    #[test]
    fn on_mouse_wheel_routes_storage_pagers_and_volume_stepping_with_guards() {
        use dland_providers::volume::VolumeSnapshot;

        let mut ctrl = make_controller(AppConfig::default());
        for i in 0..6 {
            ctrl.shelf
                .push_screenshot(&format!("/tmp/s{i}.png"), 100, 100, 1_000 + i);
        }
        let mut out = PendingActions::default();
        ctrl.open_or_toggle_panel(
            ExpandedPanel::Screenshots,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        let body = ctrl.animator.body_rect();
        let center = (
            (body.left + body.right) * 0.5,
            (body.top + body.bottom) * 0.5,
        );

        // Scroll down inside expanded Screenshots body -> advances page, loads gallery thumbs, renders
        let mut out_w1 = PendingActions::default();
        assert!(ctrl.on_mouse_wheel(-120, WheelAxis::Vertical, center, &mut out_w1));
        assert_eq!(
            ctrl.storage_pagers.screenshots.current_page(
                ctrl.shelf.screenshots.len(),
                SCREENSHOT_GALLERY_VISIBLE_CARDS
            ),
            1
        );
        assert!(out_w1.ensure_gallery_thumbs);
        assert!(out_w1.render_now);
        assert!(out_w1.provider_poll_request.is_none());

        // While dragging, wheel does NOT page storage panel; falls through to async volume step
        ctrl.pending_drag_start = Some((10, 10));
        let mut out_drag = PendingActions::default();
        assert!(ctrl.on_mouse_wheel(120, WheelAxis::Vertical, center, &mut out_drag));
        assert_eq!(
            ctrl.storage_pagers.screenshots.current_page(
                ctrl.shelf.screenshots.len(),
                SCREENSHOT_GALLERY_VISIBLE_CARDS
            ),
            1
        );
        assert_eq!(
            out_drag
                .provider_poll_request
                .as_ref()
                .and_then(|r| r.volume_step_delta),
            Some(0.04)
        );
        ctrl.pending_drag_start = None;

        // Horizontal wheel outside storage panel -> returns false (let DefWindowProcW handle)
        let mut out_h = PendingActions::default();
        assert!(!ctrl.on_mouse_wheel(120, WheelAxis::Horizontal, (0.0, 0.0), &mut out_h));
        assert!(out_h.provider_poll_request.is_none());

        // Vertical wheel outside storage panel with volume enabled -> queues async volume step down
        let mut out_v = PendingActions::default();
        assert!(ctrl.on_mouse_wheel(-120, WheelAxis::Vertical, (0.0, 0.0), &mut out_v));
        assert_eq!(
            out_v
                .provider_poll_request
                .as_ref()
                .and_then(|r| r.volume_step_delta),
            Some(-0.04)
        );

        // Seed baseline volume sample so subsequent worker volume result emits a volume HUD activity
        let _ = ctrl.volume.update_sample(
            VolumeSnapshot {
                level: 0.50,
                muted: false,
                device_name: "Speakers".into(),
                is_headphone: false,
            },
            ctrl.config.language,
        );

        // Returning stepped volume snapshot via ProviderPollResult updates HUD & requests geometry/expiry/visual sync
        let mut out_snap = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                volume: Some(Some(VolumeSnapshot {
                    level: 0.46,
                    muted: false,
                    device_name: "Speakers".into(),
                    is_headphone: false,
                })),
                ..Default::default()
            },
            2_000,
            2_000,
            2_000_000,
            &mut out_snap,
            test_measure,
        );
        assert!(ctrl.scheduler.current_of("volume").is_some());
        assert_eq!(out_snap.sync_scheduler_geometry, Some(true));
        assert!(out_snap.sync_expiry_timer);
        assert!(out_snap.notify_visual_change);

        // Disabled volume provider -> consumes vertical wheel silently without queuing volume step
        ctrl.config.providers.insert("volume".into(), false);
        let mut out_dis = PendingActions::default();
        assert!(ctrl.on_mouse_wheel(120, WheelAxis::Vertical, (0.0, 0.0), &mut out_dis));
        assert!(out_dis.provider_poll_request.is_none());
    }

    // 16. Expanded right-click file/screenshot reveal vs toolbar toggle
    #[test]
    fn expanded_right_click_and_right_button_up_reveal_files_or_toggle_toolbar() {
        let mut ctrl = make_controller(AppConfig::default());
        for i in 0..5 {
            ctrl.shelf
                .push_files(&[format!("/tmp/file_{i}.txt")], 1_000 + i);
            ctrl.shelf
                .push_screenshot(&format!("/tmp/shot_{i}.png"), 320, 200, 1_000 + i);
        }

        // In Pill mode, right-click toggles toolbar open and requests reposition + visual update
        assert!(!ctrl.animator.is_toolbar_open());
        let mut out_pill = PendingActions::default();
        ctrl.on_right_button_up(100.0, 20.0, &mut out_pill);
        assert!(ctrl.animator.is_toolbar_open());
        assert!(out_pill.reposition_and_resize);
        assert!(out_pill.notify_visual_change);
        assert!(out_pill.reveal_file_in_explorer.is_none());

        // Expand File Shelf and advance to page 1 -> right-clicking row 0 reveals paged entry
        let mut out_open = PendingActions::default();
        ctrl.open_or_toggle_panel(
            ExpandedPanel::ShelfFiles,
            2_000,
            2_000_000,
            &mut out_open,
            test_measure,
        );
        assert!(ctrl.storage_pagers.files.apply_wheel(
            -120,
            WheelAxis::Vertical,
            ctrl.shelf.files.len(),
            SHELF_VISIBLE_ROWS,
        ));
        let range = ctrl
            .storage_pagers
            .files
            .visible_range(ctrl.shelf.files.len(), SHELF_VISIBLE_ROWS);
        let layout = compute_shelf_panel_layout(ctrl.animator.body_rect(), range.len());
        let r0 = layout.rows[0].row;
        let mut out_file = PendingActions::default();
        ctrl.on_right_button_up(
            (r0.left + r0.right) * 0.5,
            (r0.top + r0.bottom) * 0.5,
            &mut out_file,
        );
        assert_eq!(
            out_file.reveal_file_in_explorer,
            Some(PathBuf::from(&ctrl.shelf.files[range.start].path))
        );
        assert!(!out_file.reposition_and_resize);

        // Expand Screenshots -> right-clicking card 0 reveals screenshot path in Explorer
        let mut out_shots = PendingActions::default();
        ctrl.open_or_toggle_panel(
            ExpandedPanel::Screenshots,
            2_100,
            2_100_000,
            &mut out_shots,
            test_measure,
        );
        let s_range = ctrl.storage_pagers.screenshots.visible_range(
            ctrl.shelf.screenshots.len(),
            SCREENSHOT_GALLERY_VISIBLE_CARDS,
        );
        let s_layout = compute_screenshot_gallery_layout(ctrl.animator.body_rect(), s_range.len());
        let c0 = s_layout.cards[0].card;
        let mut out_card = PendingActions::default();
        ctrl.on_right_button_up(
            (c0.left + c0.right) * 0.5,
            (c0.top + c0.bottom) * 0.5,
            &mut out_card,
        );
        assert_eq!(
            out_card.reveal_file_in_explorer,
            Some(PathBuf::from(&ctrl.shelf.screenshots[0].path))
        );

        // Right-clicking empty area outside cards while expanded toggles toolbar
        let was_open = ctrl.animator.is_toolbar_open();
        let mut out_miss = PendingActions::default();
        ctrl.on_right_button_up(0.0, 0.0, &mut out_miss);
        assert!(out_miss.reveal_file_in_explorer.is_none());
        assert_eq!(ctrl.animator.is_toolbar_open(), !was_open);
        assert!(out_miss.reposition_and_resize);
    }

    // 17. Left button down/up: toolbar mapping, DotSensor wake, drag-vs-click disambiguation
    #[test]
    fn left_button_down_and_up_route_toolbar_dot_wake_and_drag_click_disambiguation() {
        // Verify all 8 toolbar ID mappings
        assert_eq!(
            IslandController::toolbar_id_to_panel("screenshot"),
            Some(ExpandedPanel::Screenshots)
        );
        assert_eq!(
            IslandController::toolbar_id_to_panel("clock"),
            Some(ExpandedPanel::Clock)
        );
        assert_eq!(
            IslandController::toolbar_id_to_panel("media"),
            Some(ExpandedPanel::Media)
        );
        assert_eq!(
            IslandController::toolbar_id_to_panel("weather"),
            Some(ExpandedPanel::Weather)
        );
        assert_eq!(
            IslandController::toolbar_id_to_panel("power"),
            Some(ExpandedPanel::Power)
        );
        assert_eq!(
            IslandController::toolbar_id_to_panel("agy_quota"),
            Some(ExpandedPanel::AgyQuota)
        );
        assert_eq!(
            IslandController::toolbar_id_to_panel("shelf:clipboard"),
            Some(ExpandedPanel::ShelfClipboard)
        );
        assert_eq!(
            IslandController::toolbar_id_to_panel("shelf:files"),
            Some(ExpandedPanel::ShelfFiles)
        );
        assert_eq!(IslandController::toolbar_id_to_panel("unknown"), None);

        // 1) DotSensor click wakes from dot_mode and transitions to Pill
        let mut ctrl = make_controller(AppConfig {
            dot_mode: true,
            ..Default::default()
        });
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Dot);
        let body = ctrl.animator.body_rect();
        let dot_pt = (
            (body.left + body.right) * 0.5,
            (body.top + body.bottom) * 0.5,
        );
        let mut out_dot = PendingActions::default();
        ctrl.on_left_button_down(
            100,
            20,
            dot_pt.0,
            dot_pt.1,
            1_000,
            1_000,
            1_000_000,
            &mut out_dot,
            test_measure,
        );
        assert!(!ctrl.config.dot_mode);
        assert!(out_dot.save_config);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
        assert!(out_dot.notify_visual_change);

        // 2) Body click with draggable screenshot arms capture & ToggleExpand; mouse-up settles toggle
        let _ = ctrl.scheduler.upsert(
            "screenshot",
            IslandActivity::new("shot:1", "screenshot", "Shot"),
            1_500,
        );
        ctrl.active_panel = ExpandedPanel::Auto;
        ctrl.screenshot_drag_file = Some(PathBuf::from("/tmp/drag_shot.png"));
        let pill_body = ctrl.animator.body_rect();
        let pill_pt = (
            (pill_body.left + pill_body.right) * 0.5,
            (pill_body.top + pill_body.bottom) * 0.5,
        );
        let mut out_arm = PendingActions::default();
        ctrl.on_left_button_down(
            120,
            24,
            pill_pt.0,
            pill_pt.1,
            1_600,
            1_600,
            1_600_000,
            &mut out_arm,
            test_measure,
        );
        assert!(out_arm.set_capture);
        assert_eq!(ctrl.pending_drag_start, Some((120, 24)));
        assert_eq!(
            ctrl.pending_drag_file,
            Some(PathBuf::from("/tmp/drag_shot.png"))
        );
        assert_eq!(
            ctrl.pending_click_action,
            Some(PendingClickAction::ToggleExpand)
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);

        let mut out_up = PendingActions::default();
        ctrl.on_left_button_up(1_700, 1_700_000, &mut out_up, test_measure);
        assert!(out_up.release_capture);
        assert!(ctrl.pending_drag_start.is_none());
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
        assert!(out_up.ensure_gallery_thumbs);
        assert!(out_up.notify_visual_change);

        // 3) Toolbar button click switches active panel directly
        let tb_layout = ctrl
            .animator
            .toolbar_layout(ctrl.toolbar_ids.len())
            .expect("toolbar should be open when expanded");
        let clock_idx = ctrl
            .toolbar_ids
            .iter()
            .position(|id| id == "clock")
            .expect("clock toolbar button");
        let btn = tb_layout.button_rects[clock_idx];
        let mut out_tb = PendingActions::default();
        ctrl.on_left_button_down(
            200,
            180,
            (btn.left + btn.right) * 0.5,
            (btn.top + btn.bottom) * 0.5,
            1_800,
            1_800,
            1_800_000,
            &mut out_tb,
            test_measure,
        );
        assert_eq!(ctrl.active_panel, ExpandedPanel::Clock);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);

        // 4) Pending CopyScreenshot and OpenFile actions settle cleanly on left button up
        ctrl.pending_drag_start = Some((10, 10));
        ctrl.pending_drag_file = Some(PathBuf::from("/tmp/c.png"));
        ctrl.pending_click_action = Some(PendingClickAction::CopyScreenshot(PathBuf::from(
            "/tmp/c.png",
        )));
        let mut out_copy = PendingActions::default();
        ctrl.on_left_button_up(1_900, 1_900_000, &mut out_copy, test_measure);
        assert!(out_copy.release_capture);
        assert_eq!(
            out_copy.copy_screenshot_file,
            Some(PathBuf::from("/tmp/c.png"))
        );

        ctrl.pending_drag_start = Some((20, 20));
        ctrl.pending_drag_file = Some(PathBuf::from("/tmp/doc.pdf"));
        ctrl.pending_click_action =
            Some(PendingClickAction::OpenFile(PathBuf::from("/tmp/doc.pdf")));
        let mut out_open = PendingActions::default();
        ctrl.on_left_button_up(2_000, 2_000_000, &mut out_open, test_measure);
        assert!(out_open.release_capture);
        assert_eq!(
            out_open.open_file_in_shell,
            Some(PathBuf::from("/tmp/doc.pdf"))
        );
    }

    #[test]
    fn current_palette_storage_pagers_and_audio_output_helpers() {
        use dland_core::storage_pager::WheelAxis;
        use dland_providers::volume::VolumeSnapshot;

        let mut ctrl = make_controller(AppConfig::default());

        // current_palette: Dark, Light, and Auto with light/dark surface contrast.
        ctrl.config.surface_theme = SurfaceThemeMode::Dark;
        assert!(!ctrl.current_palette().is_light);
        ctrl.config.surface_theme = SurfaceThemeMode::Light;
        assert!(ctrl.current_palette().is_light);
        ctrl.config.surface_theme = SurfaceThemeMode::Auto;
        ctrl.contrast.reset(true);
        assert!(ctrl.current_palette().is_light);
        ctrl.contrast.reset(false);
        assert!(!ctrl.current_palette().is_light);

        // active_storage_panel mapping across all ExpandedPanel variants.
        ctrl.active_panel = ExpandedPanel::ShelfClipboard;
        assert_eq!(
            ctrl.active_storage_panel(),
            Some(StoragePanelKind::Clipboard)
        );
        ctrl.active_panel = ExpandedPanel::ShelfFiles;
        assert_eq!(ctrl.active_storage_panel(), Some(StoragePanelKind::Files));
        ctrl.active_panel = ExpandedPanel::Screenshots;
        assert_eq!(
            ctrl.active_storage_panel(),
            Some(StoragePanelKind::Screenshots)
        );
        for non_storage in [
            ExpandedPanel::Clock,
            ExpandedPanel::Media,
            ExpandedPanel::Weather,
            ExpandedPanel::Power,
            ExpandedPanel::AgyQuota,
        ] {
            ctrl.active_panel = non_storage;
            assert_eq!(ctrl.active_storage_panel(), None);
        }

        // clamp_storage_pagers clamps out-of-range page indices after shrinking items.
        for i in 0..8 {
            ctrl.shelf.push_text(&format!("clip-{i}"), 1_000 + i);
            ctrl.shelf
                .push_files(&[format!("/tmp/file-{i}.txt")], 2_000 + i);
            ctrl.shelf
                .push_screenshot(&format!("/tmp/shot-{i}.png"), 800, 600, 3_000 + i);
        }
        assert!(ctrl.storage_pagers.clipboard.apply_wheel(
            -120,
            WheelAxis::Vertical,
            ctrl.shelf.clipboard.len(),
            SHELF_VISIBLE_ROWS,
        ));
        assert!(ctrl.storage_pagers.files.apply_wheel(
            -120,
            WheelAxis::Vertical,
            ctrl.shelf.files.len(),
            SHELF_VISIBLE_ROWS,
        ));
        assert!(ctrl.storage_pagers.screenshots.apply_wheel(
            120,
            WheelAxis::Horizontal,
            ctrl.shelf.screenshots.len(),
            SCREENSHOT_GALLERY_VISIBLE_CARDS,
        ));
        assert_eq!(
            ctrl.storage_pagers
                .clipboard
                .current_page(ctrl.shelf.clipboard.len(), SHELF_VISIBLE_ROWS),
            1
        );
        assert_eq!(
            ctrl.storage_pagers
                .files
                .current_page(ctrl.shelf.files.len(), SHELF_VISIBLE_ROWS),
            1
        );
        assert_eq!(
            ctrl.storage_pagers.screenshots.current_page(
                ctrl.shelf.screenshots.len(),
                SCREENSHOT_GALLERY_VISIBLE_CARDS
            ),
            1
        );

        ctrl.shelf.clipboard.truncate(1);
        ctrl.shelf.files.truncate(1);
        ctrl.shelf.screenshots.truncate(1);
        ctrl.clamp_storage_pagers();
        assert_eq!(
            ctrl.storage_pagers
                .clipboard
                .current_page(ctrl.shelf.clipboard.len(), SHELF_VISIBLE_ROWS),
            0
        );
        assert_eq!(
            ctrl.storage_pagers
                .files
                .current_page(ctrl.shelf.files.len(), SHELF_VISIBLE_ROWS),
            0
        );
        assert_eq!(
            ctrl.storage_pagers.screenshots.current_page(
                ctrl.shelf.screenshots.len(),
                SCREENSHOT_GALLERY_VISIBLE_CARDS
            ),
            0
        );

        // current_output_is_headphone & current_output_device_name: empty -> audio_devices fallback -> volume priority.
        assert!(!ctrl.current_output_is_headphone());
        assert_eq!(ctrl.current_output_device_name(), None);

        // Default audio device fallback using name heuristic (is_headphone = false, name contains "Headphones").
        ctrl.audio_devices = vec![
            AudioOutputDevice {
                id: "spk".into(),
                name: "Desktop Speakers".into(),
                is_default: false,
                is_headphone: false,
            },
            AudioOutputDevice {
                id: "hp".into(),
                name: "Studio Headphones".into(),
                is_default: true,
                is_headphone: false,
            },
        ];
        assert!(ctrl.current_output_is_headphone());
        assert_eq!(
            ctrl.current_output_device_name().as_deref(),
            Some("Studio Headphones")
        );

        // Empty device_name in volume snapshot still falls back to audio_devices.
        let _ = ctrl.volume.update_sample(
            VolumeSnapshot {
                level: 0.6,
                muted: false,
                device_name: String::new(),
                is_headphone: false,
            },
            UiLanguage::En,
        );
        assert!(ctrl.current_output_is_headphone());
        assert_eq!(
            ctrl.current_output_device_name().as_deref(),
            Some("Studio Headphones")
        );

        // Non-empty device_name in volume snapshot takes priority over audio_devices.
        let _ = ctrl.volume.update_sample(
            VolumeSnapshot {
                level: 0.7,
                muted: false,
                device_name: "USB DAC Speakers".into(),
                is_headphone: false,
            },
            UiLanguage::En,
        );
        assert!(!ctrl.current_output_is_headphone());
        assert_eq!(
            ctrl.current_output_device_name().as_deref(),
            Some("USB DAC Speakers")
        );

        let _ = ctrl.volume.update_sample(
            VolumeSnapshot {
                level: 0.75,
                muted: false,
                device_name: "Sony WH-1000XM5".into(),
                is_headphone: true,
            },
            UiLanguage::En,
        );
        assert!(ctrl.current_output_is_headphone());
        assert_eq!(
            ctrl.current_output_device_name().as_deref(),
            Some("Sony WH-1000XM5")
        );
    }

    #[test]
    fn build_media_render_view_covers_disabled_browser_filter_lyrics_and_empty_fallbacks() {
        use dland_core::lyrics::{LyricLine, LyricSourceKind};
        use dland_providers::media::LyricsBundle;
        use dland_providers::volume::VolumeSnapshot;

        let mut cfg = AppConfig {
            media_enabled: false,
            lyrics_enabled: true,
            ignore_browser_media: true,
            language: UiLanguage::En,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg.clone());
        assert!(ctrl.build_media_render_view(true, 100_000).is_none());

        // Enable media and attach an output device name.
        cfg.media_enabled = true;
        ctrl.config = cfg;
        let _ = ctrl.volume.update_sample(
            VolumeSnapshot {
                level: 0.5,
                muted: false,
                device_name: "Desk Speakers".into(),
                is_headphone: false,
            },
            UiLanguage::En,
        );

        // No snapshot: force_when_empty = false -> None; force_when_empty = true -> localized empty state.
        assert!(ctrl.build_media_render_view(false, 100_000).is_none());
        let empty_en = ctrl
            .build_media_render_view(true, 100_000)
            .expect("empty en view");
        assert_eq!(empty_en.title, "No active media session");
        assert!(!empty_en.is_playing);
        assert_eq!(empty_en.position_label, "00:00");
        assert_eq!(empty_en.duration_label, "00:00");
        assert_eq!(empty_en.accent, Rgba::rgb(0x38, 0xBD, 0xF8));
        assert_eq!(
            empty_en.output_device_name.as_deref(),
            Some("Desk Speakers")
        );

        ctrl.config.language = UiLanguage::Zh;
        let empty_zh = ctrl
            .build_media_render_view(true, 100_000)
            .expect("empty zh view");
        assert_eq!(empty_zh.title, "暂无正在播放的媒体");
        assert!(empty_zh.artist.contains("封面"));

        // Browser media is filtered out when ignore_browser_media == true.
        let mut browser_snap = sample_media_snapshot(MediaPlaybackState::Playing, "YouTube Video");
        browser_snap.source_app_id = "msedge.exe".into();
        ctrl.media.set_snapshot(Some(browser_snap));
        assert!(ctrl.build_media_render_view(false, 100_000).is_none());
        let forced_browser = ctrl
            .build_media_render_view(true, 100_000)
            .expect("forced empty fallback when browser ignored");
        assert_eq!(forced_browser.title, "暂无正在播放的媒体");

        // Active Playing media with lyrics and custom cover accent color.
        let mut snap = sample_media_snapshot(MediaPlaybackState::Playing, "Starlight");
        snap.cover = Some(Arc::new(MediaCoverImage {
            width: 2,
            height: 2,
            bgra_premul: vec![0xFF; 16],
            accent_argb: 0xFF12_3456,
        }));
        let track_key = snap.track_key().expect("track key");
        ctrl.media.set_snapshot(Some(snap.clone()));
        ctrl.media.set_lyrics_bundle(LyricsBundle {
            track_key,
            source: LyricSourceKind::Lrclib,
            lines: vec![
                LyricLine {
                    time_ms: 10_000,
                    text: "Hold you in my arms".into(),
                    translation: Some("将你拥入怀中".into()),
                },
                LyricLine {
                    time_ms: 30_000,
                    text: "Far away".into(),
                    translation: None,
                },
            ],
        });
        ctrl.sync_media_cover_cache();

        let playing = ctrl
            .build_media_render_view(false, 102_000)
            .expect("playing view");
        assert_eq!(playing.title, "Starlight");
        assert!(playing.is_playing);
        assert_eq!(playing.lyric.as_deref(), Some("Hold you in my arms"));
        assert_eq!(playing.lyric_sub.as_deref(), Some("将你拥入怀中"));
        assert_eq!(playing.accent, Rgba::rgb(0x12, 0x34, 0x56));
        assert_eq!(playing.position_label, "00:17");
        assert_eq!(playing.duration_label, "03:00");
        assert!(playing.progress.is_some());
        assert!(playing.cover.is_some());

        // Paused state suppresses live lyrics while keeping track metadata.
        let mut paused_snap = snap.clone();
        paused_snap.playback = MediaPlaybackState::Paused;
        ctrl.media.set_snapshot(Some(paused_snap));
        let paused = ctrl
            .build_media_render_view(false, 102_000)
            .expect("paused view");
        assert!(!paused.is_playing);
        assert!(paused.lyric.is_none());
        assert!(paused.lyric_sub.is_none());

        // Empty title on an active snapshot falls back to localized placeholder.
        let mut untitled_snap = snap;
        untitled_snap.title.clear();
        ctrl.media.set_snapshot(Some(untitled_snap));
        assert_eq!(
            ctrl.build_media_render_view(false, 102_000)
                .expect("zh untitled")
                .title,
            "暂无正在播放的媒体"
        );
        ctrl.config.language = UiLanguage::En;
        assert_eq!(
            ctrl.build_media_render_view(false, 102_000)
                .expect("en untitled")
                .title,
            "Nothing playing"
        );
    }

    #[test]
    fn build_screenshot_gallery_and_file_shelf_views_paginate_and_localize() {
        use dland_core::storage_pager::WheelAxis;

        let mut ctrl = make_controller(AppConfig {
            language: UiLanguage::Zh,
            ..Default::default()
        });

        // Empty views in Zh & En.
        let empty_sg_zh = ctrl.build_screenshot_gallery_view();
        assert_eq!(empty_sg_zh.title, "截图库 (0)");
        assert_eq!(empty_sg_zh.clear_label, "清空");
        assert!(empty_sg_zh.items.is_empty());

        let empty_files_zh = ctrl.build_shelf_render_view(true);
        assert!(empty_files_zh.is_files);
        assert_eq!(empty_files_zh.title, "文件中转站 (0)");
        assert_eq!(empty_files_zh.clear_label, "清空");
        assert!(empty_files_zh.empty_hint.contains("拖入灵动岛"));

        // Populate 5 screenshots and attach a thumbnail to the newest entry.
        let mut last_id = 0;
        for i in 1..=5 {
            last_id = ctrl
                .shelf
                .push_screenshot(
                    &format!("/tmp/cap_{i}.png"),
                    100 * i,
                    50 * i,
                    1_000 + i64::from(i),
                )
                .expect("screenshot id");
        }
        ctrl.gallery_thumbs.insert(
            last_id,
            ThumbnailPreview {
                revision: 7,
                width: 2,
                height: 2,
                bgra: Arc::from(vec![0xFF; 16]),
            },
        );

        let sg_page0 = ctrl.build_screenshot_gallery_view();
        assert_eq!(sg_page0.title, "截图库 (5)");
        assert_eq!(sg_page0.page_index, 0);
        assert_eq!(sg_page0.page_count, 2);
        assert_eq!(sg_page0.items.len(), SCREENSHOT_GALLERY_VISIBLE_CARDS);
        assert_eq!(sg_page0.items[0].id, last_id);
        assert_eq!(sg_page0.items[0].size_label, "500×250");
        assert!(sg_page0.items[0].thumb.is_some());
        assert!(sg_page0.items[1].thumb.is_none());

        assert!(ctrl.storage_pagers.screenshots.apply_wheel(
            120,
            WheelAxis::Horizontal,
            ctrl.shelf.screenshots.len(),
            SCREENSHOT_GALLERY_VISIBLE_CARDS,
        ));
        ctrl.config.language = UiLanguage::En;
        let sg_page1 = ctrl.build_screenshot_gallery_view();
        assert_eq!(sg_page1.title, "Screenshots (5)");
        assert_eq!(sg_page1.clear_label, "Clear");
        assert_eq!(sg_page1.page_index, 1);
        assert_eq!(sg_page1.items.len(), 2);

        // Populate 5 files and verify File Shelf pagination and En localization.
        for i in 1..=5 {
            ctrl.shelf
                .push_files(&[format!("/tmp/doc_{i}.pdf")], 2_000 + i);
        }
        let files_page0 = ctrl.build_shelf_render_view(true);
        assert!(files_page0.is_files);
        assert_eq!(files_page0.title, "File Shelf (5)");
        assert_eq!(files_page0.clear_label, "Clear");
        assert!(files_page0.empty_hint.contains("Drag & drop"));
        assert_eq!(files_page0.page_index, 0);
        assert_eq!(files_page0.page_count, 2);
        assert_eq!(files_page0.items.len(), SHELF_VISIBLE_ROWS);
        assert_eq!(files_page0.items[0].meta, "/tmp/doc_5.pdf");

        assert!(ctrl.storage_pagers.files.apply_wheel(
            -120,
            WheelAxis::Vertical,
            ctrl.shelf.files.len(),
            SHELF_VISIBLE_ROWS,
        ));
        let files_page1 = ctrl.build_shelf_render_view(true);
        assert_eq!(files_page1.page_index, 1);
        assert_eq!(files_page1.items.len(), 2);
    }

    #[test]
    fn build_power_render_view_covers_all_power_states_in_zh_and_en() {
        let mut ctrl = make_controller(AppConfig {
            language: UiLanguage::Zh,
            ..Default::default()
        });

        // No snapshot yet.
        let none_zh = ctrl.build_power_render_view();
        assert_eq!(none_zh.percent, 100);
        assert!(!none_zh.has_battery);
        assert!(none_zh.ac_online);
        assert_eq!(none_zh.status_line, "电源状态检测中");
        assert!(none_zh.detail_line.is_empty());

        ctrl.config.language = UiLanguage::En;
        assert_eq!(
            ctrl.build_power_render_view().status_line,
            "Checking power status"
        );

        // Desktop AC (no battery).
        let desktop_ac = PowerSnapshot {
            has_battery: false,
            on_ac: true,
            charging: false,
            percent: 100,
            energy_saver: false,
            remaining_seconds: None,
        };
        ctrl.power.update_sample(desktop_ac, UiLanguage::En);
        let en_ac = ctrl.build_power_render_view();
        assert_eq!(en_ac.status_line, "Desktop AC Power");
        assert_eq!(en_ac.detail_line, "No battery detected");
        ctrl.config.language = UiLanguage::Zh;
        let zh_ac = ctrl.build_power_render_view();
        assert_eq!(zh_ac.status_line, "台式机电源供电");
        assert_eq!(zh_ac.detail_line, "未检测到电池");

        // Win11 Energy Saver.
        let saver = PowerSnapshot {
            has_battery: true,
            on_ac: false,
            charging: false,
            percent: 45,
            energy_saver: true,
            remaining_seconds: Some(7_200),
        };
        ctrl.power.update_sample(saver, UiLanguage::Zh);
        assert_eq!(
            ctrl.build_power_render_view().status_line,
            "Win11 节能模式已开启"
        );
        ctrl.config.language = UiLanguage::En;
        assert_eq!(
            ctrl.build_power_render_view().status_line,
            "Energy Saver Active"
        );

        // Charging on AC (summary_subtitle is None -> exercises "Power nominal" / "电源状态正常" fallback).
        let charging = PowerSnapshot {
            has_battery: true,
            on_ac: true,
            charging: true,
            percent: 78,
            energy_saver: false,
            remaining_seconds: None,
        };
        ctrl.power.update_sample(charging, UiLanguage::En);
        let en_chg = ctrl.build_power_render_view();
        assert_eq!(en_chg.status_line, "Charging on AC");
        assert_eq!(en_chg.detail_line, "Power nominal");
        ctrl.config.language = UiLanguage::Zh;
        let zh_chg = ctrl.build_power_render_view();
        assert_eq!(zh_chg.status_line, "正在充电");
        assert_eq!(zh_chg.detail_line, "电源状态正常");

        // On Battery.
        let on_battery = PowerSnapshot {
            has_battery: true,
            on_ac: false,
            charging: false,
            percent: 52,
            energy_saver: false,
            remaining_seconds: Some(5_400),
        };
        ctrl.power.update_sample(on_battery, UiLanguage::Zh);
        let zh_bat = ctrl.build_power_render_view();
        assert_eq!(zh_bat.status_line, "正在使用电池");
        assert_eq!(zh_bat.percent, 52);
        assert!(zh_bat.has_battery && !zh_bat.ac_online);
        ctrl.config.language = UiLanguage::En;
        assert_eq!(ctrl.build_power_render_view().status_line, "On Battery");
    }

    #[test]
    fn build_weather_render_view_covers_disabled_snapshot_fetching_and_error_states() {
        use dland_core::weather::RainOutlook;
        use dland_providers::weather::WeatherSnapshot;

        let now_secs = 1_750_000_000i64;
        let mut ctrl = make_controller(AppConfig {
            weather_enabled: false,
            language: UiLanguage::Zh,
            ..Default::default()
        });

        // Disabled state in Zh & En.
        let dis_zh = ctrl.build_weather_render_view(now_secs);
        assert!(!dis_zh.enabled);
        assert_eq!(dis_zh.temp_text, "--°");
        assert_eq!(dis_zh.condition, "在线天气已关闭");
        ctrl.config.language = UiLanguage::En;
        let dis_en = ctrl.build_weather_render_view(now_secs);
        assert!(!dis_en.enabled);
        assert_eq!(dis_en.condition, "Online weather is disabled");

        // Enabled + fetching (no snapshot, no error) with Auto location and custom region.
        ctrl.config.weather_enabled = true;
        ctrl.config.weather_region = None;
        let fetch_en = ctrl.build_weather_render_view(now_secs);
        assert!(fetch_en.enabled);
        assert_eq!(fetch_en.condition, "Fetching weather…");
        assert_eq!(fetch_en.location, "Auto");
        assert_eq!(fetch_en.summary, "Contacting Open-Meteo");

        ctrl.config.language = UiLanguage::Zh;
        let fetch_zh = ctrl.build_weather_render_view(now_secs);
        assert_eq!(fetch_zh.condition, "正在获取天气…");
        assert_eq!(fetch_zh.location, "自动定位");
        assert_eq!(fetch_zh.summary, "Open-Meteo 实时天气请求中");

        // Error state injected via set_last_error without any network I/O.
        ctrl.config.weather_region = Some("Shanghai".into());
        ctrl.weather.set_last_error(Some("HTTP 503 timeout".into()));
        let err_zh = ctrl.build_weather_render_view(now_secs);
        assert!(err_zh.enabled);
        assert_eq!(err_zh.condition, "天气获取失败");
        assert_eq!(err_zh.location, "Shanghai");
        assert_eq!(err_zh.summary, "HTTP 503 timeout");

        ctrl.config.language = UiLanguage::En;
        let err_en = ctrl.build_weather_render_view(now_secs);
        assert_eq!(err_en.condition, "Weather fetch failed");
        assert_eq!(err_en.summary, "HTTP 503 timeout");

        // Valid snapshot: <60s ("Just now" / "刚刚") and >=60s ("5m ago" / "5分钟前").
        ctrl.weather.set_snapshot(WeatherSnapshot {
            temperature_c: 23.6,
            apparent_temp_c: Some(24.0),
            humidity_pct: Some(55),
            wind_kmh: Some(12.0),
            weather_code: 0,
            condition_zh: "晴".into(),
            condition_en: "Clear".into(),
            glyph: "\u{E706}".into(),
            location_label: "Shanghai".into(),
            outlook: RainOutlook {
                bars: vec![0.0, 0.2, 0.5],
                ..Default::default()
            },
            updated_unix_secs: now_secs - 20,
        });

        let fresh_en = ctrl.build_weather_render_view(now_secs);
        assert!(fresh_en.enabled);
        assert_eq!(fresh_en.temp_text, "24°");
        assert_eq!(fresh_en.condition, "Clear");
        assert_eq!(fresh_en.location, "Shanghai");
        assert!(fresh_en.summary.contains("Just now"));
        assert_eq!(fresh_en.bars, vec![0.0, 0.2, 0.5]);

        let stale_en = ctrl.build_weather_render_view(now_secs + 280);
        assert!(stale_en.summary.contains("5m ago"));

        ctrl.config.language = UiLanguage::Zh;
        let fresh_zh = ctrl.build_weather_render_view(now_secs);
        assert_eq!(fresh_zh.condition, "晴");
        assert!(fresh_zh.summary.contains("刚刚"));

        let stale_zh = ctrl.build_weather_render_view(now_secs + 280);
        assert!(stale_zh.summary.contains("5分钟前"));
    }

    #[test]
    fn build_agy_render_view_covers_accounts_pools_themes_and_empty_hints() {
        use dland_core::agy::{
            AgyAccountQuota, AgyContextCategorySlice, AgyContextWindowSnapshot,
            AgyLatestGenerationStats, AgyPoolGroup, AgyPoolWindow,
        };
        use dland_providers::agy_monitor::AgyMonitorSnapshot;

        let now_ms = 1_750_000_000_000i64;
        let mut ctrl = make_controller(AppConfig {
            language: UiLanguage::Zh,
            surface_theme: SurfaceThemeMode::Dark,
            ..Default::default()
        });

        // 1) Uninstalled empty state (Zh & En).
        ctrl.agy.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: false,
            ..Default::default()
        });
        let uninst_zh = ctrl.build_agy_render_view(now_ms);
        assert!(!uninst_zh.has_data);
        assert_eq!(uninst_zh.title, "Antigravity (AGY)");
        assert!(uninst_zh.status_pill.is_empty());
        assert!(
            uninst_zh
                .empty_hint
                .contains("未检测到本地 Antigravity 目录")
        );

        ctrl.config.language = UiLanguage::En;
        let uninst_en = ctrl.build_agy_render_view(now_ms);
        assert!(uninst_en.empty_hint.contains("Antigravity not detected"));

        // 2) Installed but no conversation data yet (Zh & En).
        ctrl.agy.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            ..Default::default()
        });
        assert!(
            ctrl.build_agy_render_view(now_ms)
                .empty_hint
                .contains("No local Antigravity conversation data yet")
        );
        ctrl.config.language = UiLanguage::Zh;
        assert!(
            ctrl.build_agy_render_view(now_ms)
                .empty_hint
                .contains("暂未发现本地会话数据")
        );

        // 3) Multi-account snapshot with 5h + weekly pools, Running multi-session, all tones & categories.
        let make_window = |frac: f64, tone: AgyQuotaTone, reset_offset_ms: i64| AgyPoolWindow {
            bucket_id: "b".into(),
            window_kind: "5h".into(),
            raw_fraction: frac,
            effective_fraction: frac,
            reset_time_ms: Some(now_ms + reset_offset_ms),
            last_sample_at_ms: now_ms,
            is_reset: false,
            tone,
            observed_tokens: 1_000,
            observed_requests: 5,
        };
        let multi_snap = AgyMonitorSnapshot {
            has_local_install: true,
            is_running: true,
            agent_state: AgyAgentState::Running,
            active_session_count: 3,
            active_model_name: Some("claude-sonnet-4".into()),
            active_account_key: Some("acc-1".into()),
            accounts: vec![
                AgyAccountQuota {
                    index: 0,
                    label: "Account 1".into(),
                    is_active: true,
                    account_key: "acc-1".into(),
                    alias: Some("Work".into()),
                    last_sample_at_ms: Some(now_ms),
                    pools: vec![
                        AgyPoolGroup {
                            key: "pro".into(),
                            display_name: "Pro".into(),
                            short_name: "Pro".into(),
                            window_5h: Some(make_window(0.20, AgyQuotaTone::Warning, 45 * 60_000)),
                            window_weekly: Some(make_window(
                                0.80,
                                AgyQuotaTone::Ok,
                                24 * 3_600_000,
                            )),
                        },
                        AgyPoolGroup {
                            key: "flash".into(),
                            display_name: "Flash".into(),
                            short_name: "Flash".into(),
                            window_5h: None,
                            window_weekly: Some(make_window(
                                0.05,
                                AgyQuotaTone::Critical,
                                3_600_000,
                            )),
                        },
                        AgyPoolGroup {
                            key: "misc".into(),
                            display_name: "Misc".into(),
                            short_name: "Misc".into(),
                            window_5h: Some(make_window(0.50, AgyQuotaTone::Unknown, 60_000)),
                            window_weekly: None,
                        },
                    ],
                },
                AgyAccountQuota {
                    index: 1,
                    label: "Account 2".into(),
                    is_active: false,
                    account_key: "acc-2".into(),
                    alias: None,
                    last_sample_at_ms: Some(now_ms),
                    pools: Vec::new(),
                },
            ],
            context_window: Some(AgyContextWindowSnapshot {
                used_tokens: 170_000,
                max_context_tokens: 200_000, // 85% -> Warning tone
                categories: vec![
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::Skills,
                        is_instructions_and_tools: true,
                        tokens: 50_000,
                    },
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::Subagents,
                        is_instructions_and_tools: true,
                        tokens: 40_000,
                    },
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::Plugins,
                        is_instructions_and_tools: true,
                        tokens: 30_000,
                    },
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::OtherInstructions,
                        is_instructions_and_tools: true,
                        tokens: 25_000,
                    },
                    AgyContextCategorySlice {
                        kind: AgyContextCategoryKind::Other,
                        is_instructions_and_tools: false,
                        tokens: 25_000,
                    },
                ],
                sampled_at_ms: now_ms,
                tokens_per_minute: None,
                estimated_time_to_full_secs: None,
                last_compacted_saved_tokens: None,
            }),
            latest_generation: Some(AgyLatestGenerationStats {
                input_tokens: 6_000,
                cache_read_tokens: 4_000, // 40% (< 70%, no green accent)
                output_tokens: 900,
                is_provider_reported: false,
            }),
            session_stats: None,
            last_activity_ms: Some(now_ms - 30_000),
            sampled_at_ms: now_ms,
            ..Default::default()
        };
        ctrl.agy.apply_snapshot(multi_snap.clone());

        let dark_zh = ctrl.build_agy_render_view(now_ms);
        assert_eq!(dark_zh.title, "AGY · Work (+1)");
        assert!(dark_zh.is_running);
        assert_eq!(dark_zh.status_pill, "运行中 · 3");
        assert_eq!(dark_zh.pools.len(), 3);
        assert_eq!(dark_zh.pools[0].pct_5h, Some(20));
        assert_eq!(dark_zh.pools[0].tone_5h, Rgba::rgb(0xFF, 0xD6, 0x0A));
        assert_eq!(dark_zh.pools[0].tone_weekly, Rgba::rgb(0x07, 0xC1, 0x60));
        assert_eq!(dark_zh.pools[1].pct_5h, None);
        assert_eq!(dark_zh.pools[1].pct_weekly, Some(5));
        assert_eq!(dark_zh.pools[1].tone_weekly, Rgba::rgb(0xFF, 0x45, 0x3A));
        assert_eq!(dark_zh.pools[2].tone_5h, Rgba::rgb(0x8E, 0x8E, 0x93));
        assert!(dark_zh.quota_summary.starts_with("配额 Pro 20%"));
        assert!(dark_zh.quota_summary.contains("Flash 5%"));
        assert_eq!(dark_zh.context_tone_color, Rgba::rgb(0xFF, 0xD6, 0x0A));
        assert!(dark_zh.context_label.contains("估算"));
        assert_eq!(dark_zh.context_slices.len(), 5);
        assert_eq!(dark_zh.metrics[0].value, "--");
        assert!(dark_zh.metrics[1].accent.is_none());

        // Switch to Light theme + English: Warning tones become amber (#D97706) and labels localize.
        ctrl.config.surface_theme = SurfaceThemeMode::Light;
        ctrl.config.language = UiLanguage::En;
        let light_en = ctrl.build_agy_render_view(now_ms);
        assert_eq!(light_en.status_pill, "Running · 3");
        assert_eq!(light_en.pools[0].tone_5h, Rgba::rgb(0xD9, 0x77, 0x06));
        assert_eq!(light_en.context_tone_color, Rgba::rgb(0xD9, 0x77, 0x06));
        assert!(light_en.quota_summary.starts_with("Quota Pro 20%"));
        assert!(light_en.context_label.contains("Est."));

        // Single account without alias + Idle with data + Normal/Critical context tones in Light/Dark.
        let mut single_snap = multi_snap;
        single_snap.accounts.truncate(1);
        single_snap.accounts[0].alias = None;
        single_snap.is_running = false;
        single_snap.agent_state = AgyAgentState::Idle;
        single_snap.active_session_count = 1;
        if let Some(ctx) = single_snap.context_window.as_mut() {
            ctx.used_tokens = 100_000; // 50% -> Normal
        }
        ctrl.agy.apply_snapshot(single_snap.clone());
        let light_normal = ctrl.build_agy_render_view(now_ms);
        assert_eq!(light_normal.title, "AGY · Account 1");
        assert_eq!(light_normal.status_pill, "Idle");
        assert_eq!(light_normal.context_tone_color, Rgba::rgb(0x02, 0x84, 0xC7));

        ctrl.config.surface_theme = SurfaceThemeMode::Dark;
        if let Some(ctx) = single_snap.context_window.as_mut() {
            ctx.used_tokens = 190_000; // 95% -> Critical
        }
        ctrl.agy.apply_snapshot(single_snap);
        let dark_crit = ctrl.build_agy_render_view(now_ms);
        assert_eq!(dark_crit.context_tone_color, Rgba::rgb(0xFF, 0x45, 0x3A));
    }

    #[test]
    fn hotkeys_dispatch_disabled_notices_countdown_cancel_and_panel_toggles() {
        let mut cfg = AppConfig {
            language: UiLanguage::Zh,
            ..Default::default()
        };
        cfg.screenshot.enabled = false;
        let mut ctrl = make_controller(cfg);

        // All four screenshot hotkeys show disabled notice & unhide when screenshot is disabled.
        for kind in [
            HotkeyKind::Screenshot,
            HotkeyKind::ScreenshotRepeatLast,
            HotkeyKind::ScreenshotDelayed,
            HotkeyKind::ScreenshotPinClipboard,
        ] {
            ctrl.is_hidden = true;
            let mut out = PendingActions::default();
            ctrl.handle_hotkey(kind, 100, 1_000, 1_000_000, &mut out, test_measure);
            assert!(!ctrl.is_hidden);
            assert!(out.update_visibility);
            let main = ctrl.scheduler.peek_main().expect("disabled notice");
            assert_eq!(main.id, "shot:disabled");
            assert_eq!(main.title, "截图功能已在配置中禁用");
        }

        // English disabled notice.
        ctrl.config.language = UiLanguage::En;
        let mut out = PendingActions::default();
        ctrl.show_screenshot_disabled_notice(110, 1_000, 1_000_000, &mut out, test_measure);
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.title.as_str()),
            Some("Screenshot is disabled in config")
        );

        // Enable screenshot: triggering Screenshot / RepeatLast / PinClipboard cancels active countdown first.
        ctrl.config.screenshot.enabled = true;
        ctrl.config.screenshot.last_region = Some(RectI32::new(10, 20, 100, 80));

        ctrl.countdown_remaining_s = Some(2);
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Screenshot,
            200,
            1_001,
            1_001_000,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.countdown_remaining_s, None);
        assert!(out.timers_to_kill.contains(&TIMER_SHOT_COUNTDOWN));
        assert!(out.launch_screenshot);

        ctrl.countdown_remaining_s = Some(2);
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotRepeatLast,
            210,
            1_001,
            1_001_100,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.countdown_remaining_s, None);
        assert!(out.timers_to_kill.contains(&TIMER_SHOT_COUNTDOWN));
        assert_eq!(
            out.launch_repeat_screenshot,
            Some(RectI32::new(10, 20, 100, 80))
        );

        ctrl.countdown_remaining_s = Some(2);
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotPinClipboard,
            220,
            1_001,
            1_001_200,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.countdown_remaining_s, None);
        assert!(out.timers_to_kill.contains(&TIMER_SHOT_COUNTDOWN));
        assert!(out.pin_clipboard);

        // While already capturing, Screenshot / PinClipboard are ignored.
        ctrl.is_capturing = true;
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Screenshot,
            230,
            1_001,
            1_001_300,
            &mut out,
            test_measure,
        );
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotPinClipboard,
            231,
            1_001,
            1_001_310,
            &mut out,
            test_measure,
        );
        assert!(!out.launch_screenshot);
        assert!(!out.pin_clipboard);
        ctrl.is_capturing = false;

        // RepeatLast without last_region while hidden unhides and shows Zh notice.
        ctrl.config.screenshot.last_region = None;
        ctrl.config.language = UiLanguage::Zh;
        ctrl.is_hidden = true;
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotRepeatLast,
            240,
            1_001,
            1_001_400,
            &mut out,
            test_measure,
        );
        assert!(!ctrl.is_hidden);
        assert!(out.update_visibility);
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.title.as_str()),
            Some("尚无上次截图区域")
        );

        // Settings, Clipboard, Files hotkeys.
        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Settings,
            300,
            1_002,
            1_002_000,
            &mut out,
            test_measure,
        );
        assert!(out.open_settings);

        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Clipboard,
            310,
            1_002,
            1_002_100,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.active_panel, ExpandedPanel::ShelfClipboard);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);

        let mut out = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Files,
            320,
            1_002,
            1_002_200,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.active_panel, ExpandedPanel::ShelfFiles);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
    }

    #[test]
    fn apply_screenshot_capsule_covers_zero_thumb_drag_fallback_and_subtitle_matrix() {
        let mut ctrl = make_controller(AppConfig::default());

        // Zero-size thumbnail falls back to None, and drag_file_path falls back to gallery_path.
        let mut zero_res = sample_capture_result(None, true);
        zero_res.thumbnail_w = 0;
        zero_res.thumbnail_h = 0;
        zero_res.thumbnail_bgra.clear();
        let mut out = PendingActions::default();
        ctrl.apply_screenshot_capsule(
            zero_res,
            Some(PathBuf::from("/tmp/gallery_fallback.png")),
            false,
            false,
            100,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(ctrl.screenshot_thumb.is_none());
        assert_eq!(
            ctrl.screenshot_drag_file,
            Some(PathBuf::from("/tmp/gallery_fallback.png"))
        );

        // Subtitle matrix across Zh & En for pinned, save failures, saved, copied, and copy failures.
        struct Case {
            lang: UiLanguage,
            pinned: bool,
            pin_failed: bool,
            save_attempted: bool,
            save_failed: bool,
            saved: bool,
            copy_attempted: bool,
            copied: bool,
            has_drag: bool,
            expected: &'static str,
        }
        let cases = [
            // Pinned matrix (Zh / En)
            Case {
                lang: UiLanguage::Zh,
                pinned: true,
                pin_failed: true,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: true,
                expected: "置顶贴图失败",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: true,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: true,
                expected: "已置顶贴图 · 拖拽分享",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: true,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: false,
                expected: "已置顶贴图",
            },
            Case {
                lang: UiLanguage::En,
                pinned: true,
                pin_failed: true,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: true,
                expected: "Pin window failed",
            },
            Case {
                lang: UiLanguage::En,
                pinned: true,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: true,
                expected: "Pinned · Drag out",
            },
            Case {
                lang: UiLanguage::En,
                pinned: true,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: false,
                expected: "Pinned to screen",
            },
            // Save failed matrix (Zh / En)
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: true,
                saved: false,
                copy_attempted: true,
                copied: true,
                has_drag: false,
                expected: "保存失败 · 已复制",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: true,
                saved: false,
                copy_attempted: true,
                copied: false,
                has_drag: false,
                expected: "保存与复制均失败",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: true,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: true,
                expected: "保存失败 · 拖拽分享",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: true,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: false,
                expected: "保存文件失败",
            },
            Case {
                lang: UiLanguage::En,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: true,
                saved: false,
                copy_attempted: true,
                copied: true,
                has_drag: false,
                expected: "Save failed · Copied",
            },
            Case {
                lang: UiLanguage::En,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: true,
                saved: false,
                copy_attempted: true,
                copied: false,
                has_drag: false,
                expected: "Save & copy failed",
            },
            Case {
                lang: UiLanguage::En,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: true,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: true,
                expected: "Save failed · Drag out",
            },
            Case {
                lang: UiLanguage::En,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: true,
                saved: false,
                copy_attempted: false,
                copied: false,
                has_drag: false,
                expected: "Save to file failed",
            },
            // Saved / Copied / Copy failed matrix (Zh / En)
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: false,
                saved: true,
                copy_attempted: false,
                copied: false,
                has_drag: true,
                expected: "已保存 · 拖拽分享",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: false,
                saved: true,
                copy_attempted: false,
                copied: false,
                has_drag: false,
                expected: "已保存文件",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: true,
                copied: true,
                has_drag: true,
                expected: "已复制 · 拖拽分享",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: true,
                copied: true,
                has_drag: false,
                expected: "已复制到剪贴板",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: true,
                copied: false,
                has_drag: true,
                expected: "复制失败 · 拖拽分享",
            },
            Case {
                lang: UiLanguage::Zh,
                pinned: false,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: true,
                copied: false,
                has_drag: false,
                expected: "剪贴板写入失败",
            },
            Case {
                lang: UiLanguage::En,
                pinned: false,
                pin_failed: false,
                save_attempted: true,
                save_failed: false,
                saved: true,
                copy_attempted: false,
                copied: false,
                has_drag: false,
                expected: "Saved to file",
            },
            Case {
                lang: UiLanguage::En,
                pinned: false,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: true,
                copied: true,
                has_drag: true,
                expected: "Copied · Drag out",
            },
            Case {
                lang: UiLanguage::En,
                pinned: false,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: true,
                copied: true,
                has_drag: false,
                expected: "Copied to clipboard",
            },
            Case {
                lang: UiLanguage::En,
                pinned: false,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: true,
                copied: false,
                has_drag: true,
                expected: "Copy failed · Drag out",
            },
            Case {
                lang: UiLanguage::En,
                pinned: false,
                pin_failed: false,
                save_attempted: false,
                save_failed: false,
                saved: false,
                copy_attempted: true,
                copied: false,
                has_drag: false,
                expected: "Clipboard copy failed",
            },
        ];

        for (idx, c) in cases.iter().enumerate() {
            ctrl.config.language = c.lang;
            let mut res =
                sample_capture_result(c.saved.then(|| PathBuf::from("/tmp/saved.png")), c.copied);
            res.save_attempted = c.save_attempted;
            res.save_failed = c.save_failed;
            res.copy_attempted = c.copy_attempted;
            res.drag_file_path = c.has_drag.then(|| PathBuf::from("/tmp/drag.png"));

            let mut out = PendingActions::default();
            ctrl.apply_screenshot_capsule(
                res,
                None,
                c.pinned,
                c.pin_failed,
                1_000 + idx as u64,
                2_000 + idx as i64,
                2_000_000 + idx as i64,
                &mut out,
                test_measure,
            );
            let main = ctrl.scheduler.peek_main().expect("capsule activity");
            assert_eq!(
                main.subtitle.as_deref(),
                Some(c.expected),
                "case #{idx} subtitle mismatch"
            );
        }
    }

    #[test]
    fn expanded_body_clicks_clear_screenshots_and_manage_shelf_files() {
        let mut ctrl = make_controller(AppConfig {
            language: UiLanguage::En,
            ..Default::default()
        });
        ctrl.animator.set_visual_state(
            IslandVisualState::Expanded,
            EXPANDED_DEFAULT_WIDTH_DIP,
            false,
            true,
        );
        for _ in 0..5 {
            ctrl.animator.tick(0.1, true);
        }
        let body = ctrl.animator.body_rect();

        // Screenshots: clear_btn keeps pinned item, drops unpinned item + its thumb;
        // once unpinned and cleared again, queue empties and scheduler "screenshot" is cleared.
        let id_pinned = ctrl
            .shelf
            .push_screenshot("/tmp/s_pinned.png", 800, 600, 1_000)
            .expect("pinned shot id");
        let id_temp = ctrl
            .shelf
            .push_screenshot("/tmp/s_temp.png", 640, 480, 1_001)
            .expect("temp shot id");
        ctrl.shelf.toggle_pin_screenshot(id_pinned);
        let dummy_thumb = ThumbnailPreview {
            revision: 1,
            width: 2,
            height: 2,
            bgra: Arc::from(vec![0xFF; 16]),
        };
        ctrl.gallery_thumbs.insert(id_pinned, dummy_thumb.clone());
        ctrl.gallery_thumbs.insert(id_temp, dummy_thumb);
        let mut shot_act = IslandActivity::new("shot:1", "screenshot", "Shot");
        shot_act.priority = ActivityPriority::High;
        shot_act.wants_main_slot = true;
        ctrl.scheduler.upsert("screenshot", shot_act, 100);

        ctrl.active_panel = ExpandedPanel::Screenshots;
        let sg = compute_screenshot_gallery_layout(body, 2);
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sg.clear_btn.center_x(),
            sg.clear_btn.center_y(),
            200,
            1_002,
            1_002_000,
            &mut out,
            test_measure,
        ));
        assert_eq!(ctrl.shelf.screenshots.len(), 1);
        assert_eq!(ctrl.shelf.screenshots[0].id, id_pinned);
        assert!(ctrl.gallery_thumbs.contains_key(&id_pinned));
        assert!(!ctrl.gallery_thumbs.contains_key(&id_temp));
        assert!(ctrl.scheduler.current_of("screenshot").is_some());
        assert!(out.ensure_gallery_thumbs && out.save_shelf && out.render_now);

        // Unpin remaining screenshot and clear again -> gallery empties and scheduler entry clears.
        ctrl.shelf.toggle_pin_screenshot(id_pinned);
        let sg1 = compute_screenshot_gallery_layout(body, 1);
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sg1.clear_btn.center_x(),
            sg1.clear_btn.center_y(),
            210,
            1_003,
            1_003_000,
            &mut out,
            test_measure,
        ));
        assert!(ctrl.shelf.screenshots.is_empty());
        assert!(ctrl.gallery_thumbs.is_empty());
        assert!(ctrl.scheduler.current_of("screenshot").is_none());

        // ShelfFiles: pin_btn, clear_btn, row click (OpenFile + set_capture), and del_btn.
        ctrl.shelf
            .push_files(&["/tmp/keep.txt".into(), "/tmp/drop.txt".into()], 2_000);
        ctrl.active_panel = ExpandedPanel::ShelfFiles;
        let fl2 = compute_shelf_panel_layout(body, 2);

        // Pin row 0.
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            fl2.rows[0].pin_btn.center_x(),
            fl2.rows[0].pin_btn.center_y(),
            300,
            2_001,
            2_001_000,
            &mut out,
            test_measure,
        ));
        assert!(ctrl.shelf.files[0].pinned);
        assert!(out.save_shelf && out.sync_shelf_expiry_timer && out.render_now);

        // Clear unpinned files -> only the pinned file remains.
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            fl2.clear_btn.center_x(),
            fl2.clear_btn.center_y(),
            310,
            2_002,
            2_002_000,
            &mut out,
            test_measure,
        ));
        assert_eq!(ctrl.shelf.files.len(), 1);
        let remaining_path = ctrl.shelf.files[0].path.clone();
        assert!(out.save_shelf && out.sync_shelf_expiry_timer && out.render_now);

        // Click row 0 -> OpenFile + set_capture.
        let fl1 = compute_shelf_panel_layout(body, 1);
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            42,
            84,
            fl1.rows[0].row.center_x(),
            fl1.rows[0].row.center_y(),
            320,
            2_003,
            2_003_000,
            &mut out,
            test_measure,
        ));
        assert!(out.set_capture);
        assert_eq!(ctrl.pending_drag_start, Some((42, 84)));
        assert_eq!(
            ctrl.pending_click_action,
            Some(PendingClickAction::OpenFile(PathBuf::from(remaining_path)))
        );

        // Delete row 0 -> shelf empties.
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            fl1.rows[0].del_btn.center_x(),
            fl1.rows[0].del_btn.center_y(),
            330,
            2_004,
            2_004_000,
            &mut out,
            test_measure,
        ));
        assert!(ctrl.shelf.files.is_empty());
        assert!(out.save_shelf && out.sync_shelf_expiry_timer && out.render_now);
    }

    #[test]
    fn settings_updates_verify_hotkey_trigger_screenshot_agy_and_panel_resets() {
        use dland_core::config::FullscreenBehavior;
        use dland_providers::agy_monitor::AgyMonitorSnapshot;

        let cfg = AppConfig {
            language: UiLanguage::En,
            dot_mode: true,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg.clone());
        ctrl.hotkeys_suspended = true;

        // 1) VerifyHotkey restores suspended hotkeys and queues verification; TriggerScreenshot launches screenshot.
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg.clone(),
                autostart_enabled: false,
                effects: vec![
                    SettingsSideEffect::VerifyHotkey(HotkeyKind::Expand),
                    SettingsSideEffect::TriggerScreenshot,
                ],
            }],
            true,
            100,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert!(!ctrl.hotkeys_suspended);
        assert!(out.sync_hotkeys);
        assert_eq!(out.verify_hotkeys, vec![HotkeyKind::Expand]);
        assert!(out.launch_screenshot);

        // 2) AGY alias change triggers refresh_agy_force; dot_mode true -> false wakes Pill;
        //    fullscreen_behavior change sets check_fullscreen.
        let mut agy_cfg = cfg.clone();
        agy_cfg.providers.insert("agy_quota".into(), true);
        agy_cfg
            .agy_account_aliases
            .insert("acc-1".into(), "Primary".into());
        agy_cfg.dot_mode = false;
        agy_cfg.fullscreen_behavior = FullscreenBehavior::AlwaysShow;
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: agy_cfg.clone(),
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            200,
            1_001,
            1_001_000,
            &mut out,
            test_measure,
        );
        assert!(out.refresh_agy_force);
        assert!(out.check_fullscreen);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);

        // 3) Disabling active panels resets active_panel to Auto for Screenshots, ShelfClipboard, ShelfFiles, Power, and AgyQuota.
        type DisablePanelFn = fn(&mut AppConfig);
        let panel_disable_cases: [(ExpandedPanel, DisablePanelFn); 5] = [
            (ExpandedPanel::Screenshots, |c| c.screenshot.enabled = false),
            (ExpandedPanel::ShelfClipboard, |c| c.shelf_enabled = false),
            (ExpandedPanel::ShelfFiles, |c| c.shelf_enabled = false),
            (ExpandedPanel::Power, |c| {
                c.providers.insert("power".into(), false);
            }),
            (ExpandedPanel::AgyQuota, |c| {
                c.providers.insert("agy_quota".into(), false);
            }),
        ];

        for (panel, disable_fn) in panel_disable_cases {
            let mut base_cfg = AppConfig::default();
            base_cfg.providers.insert("agy_quota".into(), true);
            let mut c = make_controller(base_cfg.clone());
            c.agy.apply_snapshot(AgyMonitorSnapshot {
                has_local_install: true,
                active_model_name: Some("gemini-2.5-pro".into()),
                ..Default::default()
            });
            c.active_panel = panel;

            let mut next = base_cfg;
            disable_fn(&mut next);
            let mut out = PendingActions::default();
            c.apply_settings_updates(
                vec![SettingsUpdate {
                    config: next,
                    autostart_enabled: false,
                    effects: vec![SettingsSideEffect::ConfigChanged],
                }],
                true,
                300,
                1_002,
                1_002_000,
                &mut out,
                test_measure,
            );
            assert_eq!(
                c.active_panel,
                ExpandedPanel::Auto,
                "disabling {panel:?} should reset active_panel to Auto"
            );
        }
    }

    #[test]
    fn effective_pill_activities_covers_weather_agy_ac_power_and_zh_titles() {
        use dland_core::weather::RainOutlook;
        use dland_providers::agy_monitor::AgyMonitorSnapshot;
        use dland_providers::weather::WeatherSnapshot;

        let now_secs = 1_750_000_000i64;
        let now_ms = now_secs * 1_000;
        let mut ctrl = make_controller(AppConfig {
            language: UiLanguage::Zh,
            weather_enabled: true,
            ..Default::default()
        });

        // Weather sticky pill from snapshot (without scheduler entry).
        ctrl.weather.set_snapshot(WeatherSnapshot {
            temperature_c: 19.0,
            apparent_temp_c: None,
            humidity_pct: None,
            wind_kmh: None,
            weather_code: 0,
            condition_zh: "晴".into(),
            condition_en: "Clear".into(),
            glyph: "\u{E706}".into(),
            location_label: "杭州".into(),
            outlook: RainOutlook::default(),
            updated_unix_secs: now_secs,
        });
        ctrl.active_panel = ExpandedPanel::Weather;
        let eff_w = ctrl.effective_pill_activities(now_secs, now_ms);
        let wm = eff_w.main().expect("sticky weather");
        assert_eq!(wm.provider_id, "weather");
        assert_eq!(wm.title, "19° 晴");
        assert_eq!(wm.subtitle.as_deref(), Some("杭州"));

        // AGY sticky pill: model_badge subtitle, then status_pill fallback when no model_badge.
        ctrl.agy.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            active_model_name: Some("gemini-2.5-pro".into()),
            agent_state: AgyAgentState::Running,
            ..Default::default()
        });
        ctrl.active_panel = ExpandedPanel::AgyQuota;
        let eff_agy = ctrl.effective_pill_activities(now_secs, now_ms);
        let am = eff_agy.main().expect("sticky agy");
        assert_eq!(am.provider_id, "agy_quota");
        assert!(!am.subtitle.as_deref().unwrap_or("").is_empty());

        ctrl.agy.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            active_model_name: None,
            agent_state: AgyAgentState::Running,
            ..Default::default()
        });
        let eff_agy_status = ctrl.effective_pill_activities(now_secs, now_ms);
        assert_eq!(
            eff_agy_status.main().and_then(|a| a.subtitle.as_deref()),
            Some("运行中")
        );

        // Power without battery (Desktop AC) in Zh & En.
        ctrl.power.update_sample(
            PowerSnapshot {
                has_battery: false,
                on_ac: true,
                charging: false,
                percent: 100,
                energy_saver: false,
                remaining_seconds: None,
            },
            UiLanguage::Zh,
        );
        ctrl.active_panel = ExpandedPanel::Power;
        assert_eq!(
            ctrl.effective_pill_activities(now_secs, now_ms)
                .main()
                .map(|a| a.title.as_str()),
            Some("AC 电源")
        );
        ctrl.config.language = UiLanguage::En;
        assert_eq!(
            ctrl.effective_pill_activities(now_secs, now_ms)
                .main()
                .map(|a| a.title.as_str()),
            Some("AC Power")
        );

        // Chinese sticky titles for Screenshots, Clipboard, and File Shelf.
        ctrl.config.language = UiLanguage::Zh;
        ctrl.shelf
            .push_screenshot("/tmp/zh_shot.png", 1920, 1080, now_secs);
        ctrl.active_panel = ExpandedPanel::Screenshots;
        assert_eq!(
            ctrl.effective_pill_activities(now_secs, now_ms)
                .main()
                .map(|a| a.title.as_str()),
            Some("截图 (1)")
        );

        ctrl.shelf.push_text("中文剪贴板条目", now_secs);
        ctrl.active_panel = ExpandedPanel::ShelfClipboard;
        assert_eq!(
            ctrl.effective_pill_activities(now_secs, now_ms)
                .main()
                .map(|a| a.title.as_str()),
            Some("剪贴板 (1)")
        );

        ctrl.shelf
            .push_files(&["/tmp/报告.pdf".to_string()], now_secs);
        ctrl.active_panel = ExpandedPanel::ShelfFiles;
        assert_eq!(
            ctrl.effective_pill_activities(now_secs, now_ms)
                .main()
                .map(|a| a.title.as_str()),
            Some("中转站 (1)")
        );
    }

    #[test]
    fn split_circle_click_expands_panel_backed_transient_providers() {
        let cases = [
            ("agy_alert", ExpandedPanel::AgyQuota, true, false),
            ("agy_quota", ExpandedPanel::AgyQuota, true, false),
            ("power", ExpandedPanel::Power, false, false),
            ("weather", ExpandedPanel::Weather, false, true),
            ("screenshot", ExpandedPanel::Screenshots, false, false),
            ("media", ExpandedPanel::Media, false, false),
        ];

        for (provider_id, expected_panel, expect_agy_refresh, expect_weather_refresh) in cases {
            let mut ctrl = make_controller(AppConfig::default());
            ctrl.reduced_motion = true;
            // Resident media occupies the main pill while a transient occupies the split slot.
            let mut media = IslandActivity::new("song-1", "media", "Playing Track");
            media.priority = ActivityPriority::High;
            media.wants_main_slot = true;
            let _ = ctrl.scheduler.upsert("media", media, 100);
            ctrl.active_panel = ExpandedPanel::Media;

            let mut transient =
                IslandActivity::new(format!("tr-{provider_id}"), provider_id, "Alert");
            transient.priority = ActivityPriority::Low;
            transient.wants_main_slot = false;
            transient.auto_dismiss_after_ms = Some(4_000);
            let _ = ctrl.scheduler.upsert(provider_id, transient, 200);
            ctrl.animator.set_split_active(true, true);
            for _ in 0..15 {
                ctrl.animator.tick(1.0 / 60.0, true);
            }
            ctrl.hovered_split = true;

            let split = ctrl
                .animator
                .split_circle_rect()
                .expect("split circle should be active");
            let mut out = PendingActions::default();
            ctrl.on_left_button_down(
                0,
                0,
                split.center_x(),
                split.center_y(),
                300,
                1_000,
                1_000_000,
                &mut out,
                |_, _| 210.0,
            );

            assert_eq!(ctrl.active_panel, expected_panel, "provider={provider_id}");
            assert_eq!(
                ctrl.animator.visual_state(),
                IslandVisualState::Expanded,
                "provider={provider_id}"
            );
            assert!(
                ctrl.animator.is_toolbar_open(),
                "expanding from split click must preserve toolbar auto-open for {provider_id}"
            );
            assert!(!ctrl.hovered_split);
            assert!(!ctrl.scheduler.is_pinned());
            assert_eq!(out.refresh_agy_force, expect_agy_refresh);
            assert_eq!(out.refresh_weather_forecast, expect_weather_refresh);
            assert!(!out.refresh_weather_force);
            assert!(out.notify_visual_change);
        }
    }

    #[test]
    fn split_circle_click_pins_non_panel_transient_and_unpins_on_expiry_or_reclick() {
        for provider_id in [
            "usb",
            "network",
            "volume",
            "privacy",
            "side_alerts",
            "notice",
        ] {
            let mut ctrl = make_controller(AppConfig::default());
            ctrl.reduced_motion = true;

            let mut media = IslandActivity::new("song-2", "media", "Resident Song");
            media.priority = ActivityPriority::High;
            media.wants_main_slot = true;
            let _ = ctrl.scheduler.upsert("media", media, 100);
            ctrl.active_panel = ExpandedPanel::Media;

            let mut transient = IslandActivity::new(
                format!("tr-{provider_id}"),
                provider_id,
                format!("{provider_id} connected"),
            );
            transient.subtitle = Some("Full detail text".into());
            transient.priority = ActivityPriority::Low;
            transient.wants_main_slot = false;
            transient.auto_dismiss_after_ms = Some(1_000);
            let _ = ctrl.scheduler.upsert(provider_id, transient, 200);
            ctrl.animator.set_split_active(true, true);
            for _ in 0..15 {
                ctrl.animator.tick(1.0 / 60.0, true);
            }

            let split = ctrl.animator.split_circle_rect().unwrap();
            let mut out = PendingActions::default();
            ctrl.on_left_button_down(
                0,
                0,
                split.center_x(),
                split.center_y(),
                500,
                1_000,
                1_000_000,
                &mut out,
                |_, _| 240.0,
            );

            assert!(ctrl.scheduler.is_pinned(), "provider={provider_id}");
            assert_eq!(
                ctrl.split_pin_deadline_ms,
                Some(500 + SPLIT_PIN_INSPECTION_MS)
            );
            assert!(out.sync_expiry_timer);
            assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
            assert_eq!(
                ctrl.effective_pill_activities(1_000, 1_000_000)
                    .main()
                    .map(|a| a.provider_id.as_str()),
                Some(provider_id),
                "pinned transient must display in main pill even with sticky active_panel"
            );

            // Earlier underlying transient expiry (1200ms) keeps pinned snapshot readable until inspection grace expires.
            let mut out_mid = PendingActions::default();
            let _ = ctrl.tick_expiry(1_200, 1_001, 1_001_000, &mut out_mid, |_, _| 240.0);
            assert!(ctrl.scheduler.is_pinned());
            assert_eq!(
                ctrl.next_expiry_deadline_ms(),
                Some(500 + SPLIT_PIN_INSPECTION_MS)
            );

            // When inspection grace expires, scheduler unpins and restores resident media.
            let mut out_exp = PendingActions::default();
            let changed = ctrl.tick_expiry(
                500 + SPLIT_PIN_INSPECTION_MS,
                1_006,
                1_006_000,
                &mut out_exp,
                |_, _| 200.0,
            );
            assert!(changed);
            assert!(!ctrl.scheduler.is_pinned());
            assert!(ctrl.split_pin_deadline_ms.is_none());
            assert!(ctrl.next_expiry_deadline_ms().is_none());
            assert_eq!(
                ctrl.effective_pill_activities(1_006, 1_006_000)
                    .main()
                    .map(|a| a.provider_id.as_str()),
                Some("media")
            );
        }
    }

    #[test]
    fn split_pin_unpins_on_body_reclick_collapse_toolbar_switch_and_split_right_click() {
        // 1. Clicking pill body while a split notice is pinned unpins and restores resident without expanding.
        let mut ctrl = make_controller(AppConfig::default());
        ctrl.reduced_motion = true;
        let mut media = IslandActivity::new("m1", "media", "Song");
        media.priority = ActivityPriority::High;
        let _ = ctrl.scheduler.upsert("media", media, 0);
        let mut usb = IslandActivity::new("u1", "usb", "USB Drive");
        usb.priority = ActivityPriority::Low;
        usb.wants_main_slot = false;
        usb.auto_dismiss_after_ms = Some(10_000);
        let _ = ctrl.scheduler.upsert("usb", usb, 100);
        ctrl.animator.set_split_active(true, true);
        for _ in 0..15 {
            ctrl.animator.tick(1.0 / 60.0, true);
        }

        let split = ctrl.animator.split_circle_rect().unwrap();
        let mut out = PendingActions::default();
        ctrl.on_left_button_down(
            0,
            0,
            split.center_x(),
            split.center_y(),
            200,
            1_000,
            1_000_000,
            &mut out,
            |_, _| 220.0,
        );
        assert!(ctrl.scheduler.is_pinned());

        let body = ctrl.animator.body_rect();
        let mut out_reclick = PendingActions::default();
        ctrl.on_left_button_down(
            0,
            0,
            body.center_x(),
            body.center_y(),
            300,
            1_000,
            1_000_000,
            &mut out_reclick,
            |_, _| 200.0,
        );
        assert!(!ctrl.scheduler.is_pinned());
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.provider_id.as_str()),
            Some("media")
        );

        // Normal body click (not pinned) still toggles expand unchanged.
        let mut out_expand = PendingActions::default();
        ctrl.on_left_button_down(
            0,
            0,
            body.center_x(),
            body.center_y(),
            400,
            1_000,
            1_000_000,
            &mut out_expand,
            |_, _| 200.0,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);

        // 2. Switching panel via open_or_toggle_panel clears any active pin.
        let mut net = IslandActivity::new("n1", "network", "Wi-Fi Connected");
        net.priority = ActivityPriority::Low;
        net.wants_main_slot = false;
        let _ = ctrl.scheduler.pin("network", Some(net.clone()), 450);
        ctrl.split_pin_deadline_ms = Some(5_450);
        let mut out_tb = PendingActions::default();
        ctrl.open_or_toggle_panel(
            ExpandedPanel::Power,
            1_000,
            1_000_000,
            &mut out_tb,
            |_, _| 200.0,
        );
        assert!(!ctrl.scheduler.is_pinned());
        assert!(ctrl.split_pin_deadline_ms.is_none());

        // 3. Collapsing via hotkey clears any active pin.
        let _ = ctrl.scheduler.pin("network", Some(net.clone()), 500);
        ctrl.split_pin_deadline_ms = Some(5_500);
        let mut out_hk = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Expand,
            600,
            1_000,
            1_000_000,
            &mut out_hk,
            |_, _| 200.0,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
        assert!(!ctrl.scheduler.is_pinned());
        assert!(ctrl.split_pin_deadline_ms.is_none());

        // 4. Right-clicking SplitCircle clears any active pin without toggling toolbar.
        ctrl.animator.set_split_active(true, true);
        for _ in 0..15 {
            ctrl.animator.tick(1.0 / 60.0, true);
        }
        let split_r = ctrl.animator.split_circle_rect().unwrap();
        let _ = ctrl.scheduler.pin("network", Some(net), 700);
        ctrl.split_pin_deadline_ms = Some(5_700);
        let toolbar_before = ctrl.animator.is_toolbar_open();
        let mut out_rc = PendingActions::default();
        ctrl.on_right_button_up(split_r.center_x(), split_r.center_y(), &mut out_rc);
        assert!(!ctrl.scheduler.is_pinned());
        assert!(ctrl.split_pin_deadline_ms.is_none());
        assert_eq!(ctrl.animator.is_toolbar_open(), toolbar_before);
        assert!(out_rc.sync_scheduler_geometry.is_some());

        // 5. Clicking SplitCircle when transient is absent is a safe no-op.
        let mut ctrl_empty = make_controller(AppConfig::default());
        ctrl_empty.reduced_motion = true;
        ctrl_empty.animator.set_split_active(true, true);
        let mut out_empty = PendingActions::default();
        assert!(!ctrl_empty.handle_split_circle_click(
            100,
            1_000,
            1_000_000,
            &mut out_empty,
            |_, _| 200.0
        ));
    }

    #[test]
    fn bluetooth_battery_polling_power_panel_and_settings_toggle() {
        use dland_providers::bluetooth_battery::{BluetoothBatteryDevice, BluetoothDeviceKind};

        let mut ctrl = make_controller(AppConfig::default());
        ctrl.reduced_motion = true;

        // Periodic poll_m4_providers ticks NEVER trigger background bluetooth polling anymore
        // (handled by dedicated event-driven `dland-bt-watcher`).
        for tick in 1..=30u64 {
            let mut out = PendingActions::default();
            ctrl.poll_m4_providers(
                None,
                None,
                tick * 1_000,
                tick as i64,
                (tick * 1_000) as i64,
                &mut out,
            );
            assert!(!out.refresh_bluetooth_battery);
            assert!(!out.sync_bluetooth_watcher);
        }

        // Initial Bluetooth device sample delivered via WM_WORKER_BLUETOOTH seeds silently.
        let hp = BluetoothBatteryDevice {
            dedup_key: "cid:hp".into(),
            name: "Sony WH-1000XM5".into(),
            kind: BluetoothDeviceKind::Headphones,
            battery_percent: 84,
        };
        let mut out_seed = PendingActions::default();
        ctrl.apply_bluetooth_battery_snapshot(vec![hp.clone()], 31_000, &mut out_seed);
        assert!(!out_seed.notify_visual_change);
        assert!(ctrl.scheduler.current_of("bluetooth_battery").is_none());

        // Expanding Power panel shows the Bluetooth device, expands height, and requests on-demand refresh.
        let mut out_open = PendingActions::default();
        ctrl.open_or_toggle_panel(
            ExpandedPanel::Power,
            31_500,
            31_500_000,
            &mut out_open,
            test_measure,
        );
        assert!(out_open.refresh_bluetooth_battery);
        assert!(out_open.provider_poll_request.is_none());
        assert_eq!(
            ctrl.expanded_target_height(),
            power_panel_expanded_height(1)
        );
        let pv = ctrl.build_power_render_view();
        assert_eq!(pv.bluetooth_devices.len(), 1);
        assert_eq!(pv.bluetooth_devices[0].name, "Sony WH-1000XM5");
        assert_eq!(pv.bluetooth_devices[0].percent, 84);
        assert_eq!(pv.bluetooth_section_title, "蓝牙设备电量 · 1");

        // Second device connects -> emits transient activity and updates expanded Power panel height.
        let mouse = BluetoothBatteryDevice {
            dedup_key: "cid:mouse".into(),
            name: "MX Master 3S".into(),
            kind: BluetoothDeviceKind::Mouse,
            battery_percent: 16,
        };
        let mut out_conn = PendingActions::default();
        ctrl.apply_bluetooth_battery_snapshot(vec![mouse, hp], 32_000, &mut out_conn);
        assert!(out_conn.notify_visual_change);
        assert!(ctrl.scheduler.current_of("bluetooth_battery").is_some());
        assert_eq!(
            ctrl.expanded_target_height(),
            power_panel_expanded_height(2)
        );
        assert_eq!(
            IslandController::split_provider_to_panel("bluetooth_battery"),
            Some(ExpandedPanel::Power)
        );

        // Disabling bluetooth_battery_enabled via settings stops watcher, clears state & restores standard height.
        let mut next_cfg = ctrl.config.clone();
        next_cfg.bluetooth_battery_enabled = false;
        let mut out_off = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: next_cfg.clone(),
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            33_000,
            33_000,
            33_000_000,
            &mut out_off,
            test_measure,
        );
        assert!(out_off.sync_bluetooth_watcher);
        assert!(ctrl.bluetooth_battery.devices().is_empty());
        assert!(ctrl.scheduler.current_of("bluetooth_battery").is_none());
        assert_eq!(ctrl.expanded_target_height(), EXPANDED_HEIGHT);
        assert!(ctrl.build_power_render_view().bluetooth_devices.is_empty());

        // Re-enabling bluetooth_battery_enabled triggers sync_bluetooth_watcher to respawn watcher.
        next_cfg.bluetooth_battery_enabled = true;
        let mut out_on = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: next_cfg,
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            34_000,
            34_000,
            34_000_000,
            &mut out_on,
            test_measure,
        );
        assert!(out_on.sync_bluetooth_watcher);
    }

    #[test]
    fn dnd_combines_manual_and_focus_assist_blocks_hover_and_is_independent_of_hidden() {
        let cfg = AppConfig {
            hover_auto_expand: true,
            dnd_enabled: false,
            dnd_follow_focus_assist: true,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg);

        // Baseline: hover auto-expand allowed when DND is off.
        assert!(!ctrl.effective_dnd());
        assert!(ctrl.should_hover_auto_expand());

        // Focus Assist activates DND without mutating manual flag or is_hidden.
        let mut out = PendingActions::default();
        assert!(ctrl.sync_dnd_state(Some(true), 100, &mut out));
        assert!(ctrl.effective_dnd());
        assert!(!ctrl.config.dnd_enabled);
        assert!(!ctrl.is_hidden);
        assert!(ctrl.scheduler.is_dnd());
        assert!(!ctrl.should_hover_auto_expand());

        // Disabling dnd_follow_focus_assist clears effective DND when manual flag is false.
        let mut next_cfg = ctrl.config.clone();
        next_cfg.dnd_follow_focus_assist = false;
        next_cfg.island_anchor = dland_core::config::IslandHorizontalAnchor::Right;
        next_cfg.island_offset_x_dip = -40;
        next_cfg.island_offset_y_dip = 16;
        let mut out_settings = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: next_cfg,
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            200,
            200,
            200_000,
            &mut out_settings,
            test_measure,
        );
        assert!(out_settings.reposition_and_resize);
        assert!(out_settings.refresh_focus_assist);
        assert!(!ctrl.effective_dnd());
        assert!(!ctrl.scheduler.is_dnd());
        assert!(ctrl.should_hover_auto_expand());

        // Hotkey ToggleDnd turns on manual DND without touching is_hidden.
        let mut out_hk = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ToggleDnd,
            300,
            300,
            300_000,
            &mut out_hk,
            test_measure,
        );
        assert!(ctrl.config.dnd_enabled);
        assert!(ctrl.effective_dnd());
        assert!(ctrl.scheduler.is_dnd());
        assert!(!ctrl.is_hidden);
        assert!(!ctrl.should_hover_auto_expand());
        assert!(out_hk.save_config);
        assert!(out_hk.refresh_focus_assist);

        // Explicit Expand hotkey still works while DND is active and does NOT reset DND.
        let mut out_expand = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Expand,
            350,
            350,
            350_000,
            &mut out_expand,
            test_measure,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
        assert!(ctrl.config.dnd_enabled);
        assert!(ctrl.effective_dnd());

        // Screenshot disabled notice / transient notice must not reset DND state or surface in Split.
        ctrl.config.screenshot.enabled = false;
        let mut out_shot = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Screenshot,
            400,
            400,
            400_000,
            &mut out_shot,
            test_measure,
        );
        assert!(ctrl.config.dnd_enabled);
        assert!(ctrl.effective_dnd());
        assert!(ctrl.scheduler.peek_set().transient.is_none());

        // Hiding and showing via Hide hotkey does not alter DND state.
        let mut out_hide = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::Hide,
            450,
            450,
            450_000,
            &mut out_hide,
            test_measure,
        );
        assert!(ctrl.is_hidden);
        assert!(ctrl.config.dnd_enabled);
        assert!(ctrl.effective_dnd());
    }

    #[test]
    fn system_monitor_panel_capsule_poll_gating_and_settings_disable() {
        use dland_providers::system_monitor::{
            RawCpuTimes, RawMemoryInfo, RawNetCounters, RawSystemSample,
        };

        let mut cfg = AppConfig::default();
        assert!(!cfg.system_monitor_enabled);
        let mut ctrl = make_controller(cfg.clone());
        // Disabled by default -> not in toolbar, timer not wanted.
        assert!(!ctrl.toolbar_ids.contains(&"system_monitor".to_string()));
        assert!(ctrl.system_monitor_poll_plan().0.is_empty());

        // Enable module with capsule Off -> appears in toolbar, still idle (no timer) when collapsed.
        cfg.system_monitor_enabled = true;
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg.clone(),
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            100,
            100,
            100_000,
            &mut out,
            test_measure,
        );
        assert!(ctrl.toolbar_ids.contains(&"system_monitor".to_string()));
        assert!(ctrl.system_monitor_poll_plan().0.is_empty());
        assert!(out.sync_poll_timers);

        // Click toolbar "system_monitor" -> expands panel, wants 1000ms timer, queues immediate poll.
        let panel = IslandController::toolbar_id_to_panel("system_monitor")
            .expect("system_monitor toolbar panel");
        let mut out_click = PendingActions::default();
        ctrl.open_or_toggle_panel(panel, 200, 200_000, &mut out_click, test_measure);
        assert_eq!(ctrl.resolve_expanded_panel(), ExpandedPanel::SystemMonitor);
        assert_eq!(
            ctrl.expanded_target_height(),
            EXPANDED_HEIGHT_SYSTEM_MONITOR
        );
        assert_eq!(
            ctrl.system_monitor_poll_plan(),
            (SystemMonitorSampleMask::ALL, 1_000)
        );
        assert!(
            out_click
                .provider_poll_request
                .as_ref()
                .is_some_and(|r| r.system_monitor_mask == SystemMonitorSampleMask::ALL)
        );
        assert!(out_click.sync_poll_timers);

        // Feed two raw samples through apply_worker_provider_results -> populates view & history.
        let mut out_r1 = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 1_000,
                        kernel: 2_000,
                        user: 1_000,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: 16 * 1024 * 1024 * 1024,
                        avail_bytes: 8 * 1024 * 1024 * 1024,
                        memory_load_percent: 50,
                    }),
                    net: Some(RawNetCounters {
                        rx_bytes: 10_000,
                        tx_bytes: 5_000,
                    }),
                    sampled_at_ms: 1_000,
                }),
                ..Default::default()
            },
            300,
            300,
            300_000,
            &mut out_r1,
            test_measure,
        );
        let mut out_r2 = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 1_500,
                        kernel: 2_750,
                        user: 1_250,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: 16 * 1024 * 1024 * 1024,
                        avail_bytes: 8 * 1024 * 1024 * 1024,
                        memory_load_percent: 50,
                    }),
                    net: Some(RawNetCounters {
                        rx_bytes: 20_000,
                        tx_bytes: 9_000,
                    }),
                    sampled_at_ms: 2_000,
                }),
                ..Default::default()
            },
            400,
            400,
            400_000,
            &mut out_r2,
            test_measure,
        );
        assert!(out_r2.notify_visual_change);
        let view = ctrl.build_system_monitor_render_view();
        assert_eq!(view.cpu_value_text, "50%");
        assert_eq!(view.memory_value_text, "50%");
        assert_eq!(view.cpu_history.len(), 1);

        // Collapse while capsule metric is Off -> timer immediately stops.
        let mut out_collapse = PendingActions::default();
        ctrl.open_or_toggle_panel(panel, 500, 500_000, &mut out_collapse, test_measure);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
        assert!(ctrl.system_monitor_poll_plan().0.is_empty());
        assert!(out_collapse.sync_poll_timers);

        // Enable Network capsule metric at 1500ms -> pill shows network speed and timer uses 1500ms.
        cfg.system_monitor_capsule_metric = SystemMonitorCapsuleMetric::Network;
        cfg.system_monitor_capsule_interval_ms = 1_500;
        ctrl.active_panel = ExpandedPanel::Auto;
        let mut out_cap = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg.clone(),
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            600,
            600,
            600_000,
            &mut out_cap,
            test_measure,
        );
        assert_eq!(
            ctrl.system_monitor_poll_plan(),
            (SystemMonitorSampleMask::NETWORK_ONLY, 1_500)
        );
        let pill = ctrl.effective_pill_activities(600, 600_000);
        let main = pill.main().expect("capsule metric activity");
        assert_eq!(main.provider_id, "system_monitor");
        assert!(main.title.starts_with('↓'));

        // Disabling system monitor clears history and resets active panel.
        cfg.system_monitor_enabled = false;
        ctrl.active_panel = ExpandedPanel::SystemMonitor;
        let mut out_off = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: cfg,
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            700,
            700,
            700_000,
            &mut out_off,
            test_measure,
        );
        assert_eq!(ctrl.active_panel, ExpandedPanel::Auto);
        assert!(ctrl.system_monitor_poll_plan().0.is_empty());
        assert!(ctrl.system_monitor.snapshot().is_none());
    }

    #[test]
    fn system_monitor_poll_plan_returns_exact_masks_for_all_modes_and_visual_states() {
        let cfg = AppConfig {
            system_monitor_enabled: true,
            system_monitor_capsule_metric: SystemMonitorCapsuleMetric::Cpu,
            system_monitor_capsule_interval_ms: 1_200,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg);

        // Pill mode: Cpu -> CPU_AND_MEMORY (never network).
        assert_eq!(
            ctrl.system_monitor_poll_plan(),
            (SystemMonitorSampleMask::CPU_AND_MEMORY, 1_200)
        );

        // Pill mode: Memory -> MEMORY_ONLY (neither CPU nor network).
        ctrl.config.system_monitor_capsule_metric = SystemMonitorCapsuleMetric::Memory;
        assert_eq!(
            ctrl.system_monitor_poll_plan(),
            (SystemMonitorSampleMask::MEMORY_ONLY, 1_200)
        );

        // Pill mode: Network -> NETWORK_ONLY.
        ctrl.config.system_monitor_capsule_metric = SystemMonitorCapsuleMetric::Network;
        assert_eq!(
            ctrl.system_monitor_poll_plan(),
            (SystemMonitorSampleMask::NETWORK_ONLY, 1_200)
        );

        // Dot mode pauses polling even when capsule metric is configured.
        ctrl.animator
            .set_visual_state(IslandVisualState::Dot, DOT_WIDTH, false, true);
        assert!(ctrl.system_monitor_poll_plan().0.is_empty());

        // Expanded on another panel (Clock) pauses polling.
        ctrl.active_panel = ExpandedPanel::Clock;
        ctrl.animator.set_visual_state(
            IslandVisualState::Expanded,
            EXPANDED_DEFAULT_WIDTH_DIP,
            false,
            true,
        );
        assert!(ctrl.system_monitor_poll_plan().0.is_empty());

        // Expanded on SystemMonitor -> ALL at MIN_SYSTEM_MONITOR_INTERVAL_MS.
        ctrl.active_panel = ExpandedPanel::SystemMonitor;
        assert_eq!(
            ctrl.system_monitor_poll_plan(),
            (
                SystemMonitorSampleMask::ALL,
                dland_core::config::MIN_SYSTEM_MONITOR_INTERVAL_MS
            )
        );

        // Switching from Cpu to Network in Pill via settings queues a NETWORK_ONLY immediate poll.
        ctrl.active_panel = ExpandedPanel::Auto;
        ctrl.animator
            .set_visual_state(IslandVisualState::Pill, PILL_MIN_WIDTH, false, true);
        ctrl.config.system_monitor_capsule_metric = SystemMonitorCapsuleMetric::Cpu;
        let mut next_cfg = ctrl.config.clone();
        next_cfg.system_monitor_capsule_metric = SystemMonitorCapsuleMetric::Network;
        let mut out = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: next_cfg,
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            1_000,
            1_000,
            1_000_000,
            &mut out,
            test_measure,
        );
        assert_eq!(
            out.provider_poll_request
                .as_ref()
                .map(|r| r.system_monitor_mask),
            Some(SystemMonitorSampleMask::NETWORK_ONLY)
        );
    }

    #[test]
    fn system_monitor_redraw_gating_skips_unchanged_text_occluded_pill_and_dot_mode() {
        use dland_providers::system_monitor::{RawCpuTimes, RawMemoryInfo, RawSystemSample};

        let cfg = AppConfig {
            system_monitor_enabled: true,
            system_monitor_capsule_metric: SystemMonitorCapsuleMetric::Cpu,
            language: UiLanguage::En,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg);
        let total_mem = 16 * 1024 * 1024 * 1024u64;
        let avail_50 = 8 * 1024 * 1024 * 1024u64;

        // 1. First sample: transitions from "Sampling..." -> "CPU 0% / Memory 50%" -> redraws.
        let mut out1 = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 1_000,
                        kernel: 2_000,
                        user: 1_000,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: total_mem,
                        avail_bytes: avail_50,
                        memory_load_percent: 50,
                    }),
                    net: None,
                    sampled_at_ms: 1_000,
                }),
                ..Default::default()
            },
            1_000,
            1_000,
            1_000_000,
            &mut out1,
            test_measure,
        );
        assert!(out1.notify_visual_change);
        assert_eq!(out1.sync_scheduler_geometry, Some(false));

        // 2. Second sample: CPU becomes 40%, Memory still 50% -> text changes -> redraws.
        let mut out2 = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 1_600,
                        kernel: 2_800,
                        user: 1_200,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: total_mem,
                        avail_bytes: avail_50,
                        memory_load_percent: 50,
                    }),
                    net: None,
                    sampled_at_ms: 2_000,
                }),
                ..Default::default()
            },
            2_000,
            2_000,
            2_000_000,
            &mut out2,
            test_measure,
        );
        assert!(out2.notify_visual_change);
        assert_eq!(out2.sync_scheduler_geometry, Some(false));

        // 3. Third sample: CPU stays 40.3% (rounds to 40%), Memory stays 50% -> unchanged text -> NO redraw.
        let mut out3 = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 2_197,
                        kernel: 3_600,
                        user: 1_400,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: total_mem,
                        avail_bytes: avail_50,
                        memory_load_percent: 50,
                    }),
                    net: None,
                    sampled_at_ms: 3_000,
                }),
                ..Default::default()
            },
            3_000,
            3_000,
            3_000_000,
            &mut out3,
            test_measure,
        );
        assert!(!out3.notify_visual_change);
        assert_eq!(out3.sync_scheduler_geometry, None);

        // 4. Occluded by Media activity -> even when CPU jumps to 80%, NO redraw.
        let mut media_act = IslandActivity::new("media:track", "media", "Song");
        media_act.priority = dland_core::activity::ActivityPriority::Normal;
        let _ = ctrl.scheduler.upsert("media", media_act, 3_500);
        let mut out_media = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 2_397,
                        kernel: 4_400,
                        user: 1_600,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: total_mem,
                        avail_bytes: avail_50,
                        memory_load_percent: 50,
                    }),
                    net: None,
                    sampled_at_ms: 4_000,
                }),
                ..Default::default()
            },
            4_000,
            4_000,
            4_000_000,
            &mut out_media,
            test_measure,
        );
        assert!(!out_media.notify_visual_change);
        assert_eq!(out_media.sync_scheduler_geometry, None);
        let _ = ctrl.scheduler.clear("media", 4_100);

        // 5. Occluded by transient Volume / Privacy alert (even with sticky SystemMonitor panel) -> NO redraw.
        ctrl.active_panel = ExpandedPanel::SystemMonitor;
        let mut vol_act = IslandActivity::new("vol:master", "volume", "60%");
        vol_act.priority = dland_core::activity::ActivityPriority::High;
        let _ = ctrl.scheduler.upsert("volume", vol_act, 4_500);
        let mut out_vol = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 3_297,
                        kernel: 5_200,
                        user: 1_800,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: total_mem,
                        avail_bytes: avail_50,
                        memory_load_percent: 50,
                    }),
                    net: None,
                    sampled_at_ms: 5_000,
                }),
                ..Default::default()
            },
            5_000,
            5_000,
            5_000_000,
            &mut out_vol,
            test_measure,
        );
        assert!(!out_vol.notify_visual_change);
        assert_eq!(out_vol.sync_scheduler_geometry, None);
        let _ = ctrl.scheduler.clear("volume", 5_100);

        let mut priv_act = IslandActivity::new("privacy:mic", "privacy", "Mic");
        priv_act.priority = dland_core::activity::ActivityPriority::High;
        let _ = ctrl.scheduler.upsert("privacy", priv_act, 5_200);
        let mut out_priv = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 3_597,
                        kernel: 6_000,
                        user: 2_000,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: total_mem,
                        avail_bytes: avail_50,
                        memory_load_percent: 50,
                    }),
                    net: None,
                    sampled_at_ms: 6_000,
                }),
                ..Default::default()
            },
            6_000,
            6_000,
            6_000_000,
            &mut out_priv,
            test_measure,
        );
        assert!(!out_priv.notify_visual_change);
        assert_eq!(out_priv.sync_scheduler_geometry, None);
        let _ = ctrl.scheduler.clear("privacy", 6_100);

        // 6. Dot mode -> even with no occlusion and dramatic metric change, NO redraw.
        ctrl.active_panel = ExpandedPanel::Auto;
        ctrl.animator
            .set_visual_state(IslandVisualState::Dot, DOT_WIDTH, false, true);
        let mut out_dot = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 3_697,
                        kernel: 6_800,
                        user: 2_200,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: total_mem,
                        avail_bytes: 2 * 1024 * 1024 * 1024,
                        memory_load_percent: 87,
                    }),
                    net: None,
                    sampled_at_ms: 7_000,
                }),
                ..Default::default()
            },
            7_000,
            7_000,
            7_000_000,
            &mut out_dot,
            test_measure,
        );
        assert!(!out_dot.notify_visual_change);
        assert_eq!(out_dot.sync_scheduler_geometry, None);

        // 7. Expanded SystemMonitor panel: real update triggers redraw, no-op empty sample does not.
        ctrl.active_panel = ExpandedPanel::SystemMonitor;
        ctrl.animator.set_visual_state(
            IslandVisualState::Expanded,
            EXPANDED_DEFAULT_WIDTH_DIP,
            false,
            true,
        );
        let mut out_exp_noop = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: None,
                    memory: None,
                    net: None,
                    sampled_at_ms: 7_500,
                }),
                ..Default::default()
            },
            7_500,
            7_500,
            7_500_000,
            &mut out_exp_noop,
            test_measure,
        );
        assert!(!out_exp_noop.notify_visual_change);
        assert_eq!(out_exp_noop.sync_scheduler_geometry, None);

        let mut out_exp_real = PendingActions::default();
        ctrl.apply_worker_provider_results(
            ProviderPollResult {
                system_monitor: Some(RawSystemSample {
                    cpu: Some(RawCpuTimes {
                        idle: 4_197,
                        kernel: 7_600,
                        user: 2_400,
                    }),
                    memory: Some(RawMemoryInfo {
                        total_bytes: total_mem,
                        avail_bytes: avail_50,
                        memory_load_percent: 50,
                    }),
                    net: None,
                    sampled_at_ms: 8_000,
                }),
                ..Default::default()
            },
            8_000,
            8_000,
            8_000_000,
            &mut out_exp_real,
            test_measure,
        );
        assert!(out_exp_real.notify_visual_change);
        assert_eq!(out_exp_real.sync_scheduler_geometry, Some(false));
    }

    #[test]
    fn direct_capture_hotkeys_respect_enabled_guard_countdown_and_capturing_lock() {
        let mut cfg = AppConfig::default();
        cfg.screenshot.enabled = false;
        let mut ctrl = make_controller(cfg);

        // Disabled screenshot shows notice and does not launch.
        for kind in [
            HotkeyKind::ScreenshotFullScreen,
            HotkeyKind::ScreenshotActiveWindow,
        ] {
            let mut out = PendingActions::default();
            ctrl.handle_hotkey(kind, 100, 100, 100_000, &mut out, test_measure);
            assert!(!out.launch_fullscreen_screenshot);
            assert!(!out.launch_active_window_screenshot);
        }

        // Enabled screenshot cancels an active countdown and sets the corresponding launch flag.
        ctrl.config.screenshot.enabled = true;
        ctrl.countdown_remaining_s = Some(3);
        let mut out_fs = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotFullScreen,
            200,
            200,
            200_000,
            &mut out_fs,
            test_measure,
        );
        assert!(out_fs.launch_fullscreen_screenshot);
        assert!(!out_fs.launch_active_window_screenshot);
        assert!(ctrl.countdown_remaining_s.is_none());

        ctrl.countdown_remaining_s = Some(2);
        let mut out_win = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotActiveWindow,
            300,
            300,
            300_000,
            &mut out_win,
            test_measure,
        );
        assert!(!out_win.launch_fullscreen_screenshot);
        assert!(out_win.launch_active_window_screenshot);
        assert!(ctrl.countdown_remaining_s.is_none());

        // Active capture mutex suppresses re-entry.
        ctrl.is_capturing = true;
        let mut out_busy = PendingActions::default();
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotFullScreen,
            400,
            400,
            400_000,
            &mut out_busy,
            test_measure,
        );
        ctrl.handle_hotkey(
            HotkeyKind::ScreenshotActiveWindow,
            410,
            410,
            410_000,
            &mut out_busy,
            test_measure,
        );
        assert!(!out_busy.launch_fullscreen_screenshot);
        assert!(!out_busy.launch_active_window_screenshot);
    }

    #[test]
    fn auto_update_lifecycle_gating_island_notice_and_click_navigation() {
        use dland_core::updater::{AUTO_UPDATE_CHECK_INTERVAL_SECS, InstallKind, ReleaseAsset};

        let cfg = AppConfig {
            auto_check_updates: true,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg);

        // Hidden / fullscreen defers auto-check without firing network check.
        ctrl.is_yielding_fullscreen = true;
        let mut out = PendingActions::default();
        assert!(!ctrl.on_update_check_timer(1_000, &mut out));
        assert!(ctrl.deferred_auto_update_check);
        assert!(out.check_for_updates.is_none());

        // Returning to visible runs the deferred check.
        ctrl.is_yielding_fullscreen = false;
        let mut out = PendingActions::default();
        assert!(ctrl.maybe_run_deferred_update_check(1_005, &mut out));
        assert_eq!(out.check_for_updates, Some(false));
        assert_eq!(ctrl.update_state, UpdateSnapshot::Checking);
        assert!(out.push_update_state_to_settings);

        // Within 24h interval, another auto-check timer does nothing.
        let plan = DownloadPlan {
            version: "0.4.0".into(),
            release_url: "https://github.com/Lightofwang/Dland/releases/tag/v0.4.0".into(),
            release_notes: "- Auto updater".into(),
            binary_asset: ReleaseAsset {
                name: "DLAND-0.4.0-win-x64-setup.exe".into(),
                download_url: "https://github.com/Lightofwang/Dland/releases/download/v0.4.0/DLAND-0.4.0-win-x64-setup.exe".into(),
                size: 2_000_000,
            },
            expected_sha256: Some("a".repeat(64)),
            install_kind: InstallKind::Installer,
        };
        let mut out = PendingActions::default();
        ctrl.on_update_event(
            UpdateWorkerEvent::CheckAvailable {
                manual: false,
                plan: plan.clone(),
            },
            100,
            1_010,
            1_010_000,
            &mut out,
            test_measure,
        );
        assert!(matches!(
            ctrl.update_state,
            UpdateSnapshot::Available { .. }
        ));
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.id.as_str()),
            Some(UPDATE_NOTICE_ID)
        );

        let mut out_early = PendingActions::default();
        assert!(
            !ctrl
                .on_update_check_timer(1_010 + AUTO_UPDATE_CHECK_INTERVAL_SECS - 1, &mut out_early)
        );

        // Clicking the update notice on the island body dismisses it and opens Settings -> About.
        let body = ctrl.animator.body_rect();
        let cx = (body.left + body.right) * 0.5;
        let cy = (body.top + body.bottom) * 0.5;
        let mut out_click = PendingActions::default();
        ctrl.on_left_button_down(
            cx as i32,
            cy as i32,
            cx,
            cy,
            200,
            1_020,
            1_020_000,
            &mut out_click,
            test_measure,
        );
        assert!(out_click.open_settings);
        assert_eq!(out_click.open_settings_tab, Some(SettingsTab::About));
        assert!(
            ctrl.scheduler
                .peek_main()
                .is_none_or(|a| a.id != UPDATE_NOTICE_ID)
        );

        // Skipped version suppresses auto-check island notice, but manual check still notifies.
        ctrl.config.skipped_version = Some("0.4.0".into());
        let mut out_auto_skip = PendingActions::default();
        ctrl.on_update_event(
            UpdateWorkerEvent::CheckAvailable {
                manual: false,
                plan: plan.clone(),
            },
            300,
            1_030,
            1_030_000,
            &mut out_auto_skip,
            test_measure,
        );
        assert!(
            ctrl.scheduler
                .peek_main()
                .is_none_or(|a| a.id != UPDATE_NOTICE_ID)
        );

        let mut out_manual = PendingActions::default();
        ctrl.on_update_event(
            UpdateWorkerEvent::CheckAvailable { manual: true, plan },
            400,
            1_040,
            1_040_000,
            &mut out_manual,
            test_measure,
        );
        assert_eq!(
            ctrl.scheduler.peek_main().map(|a| a.id.as_str()),
            Some(UPDATE_NOTICE_ID)
        );

        // SettingsSideEffect::StartUpdateDownload -> Downloading -> Verifying -> DownloadReady -> Installing
        let mut out_dl = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: ctrl.config.clone(),
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::StartUpdateDownload],
            }],
            true,
            500,
            1_050,
            1_050_000,
            &mut out_dl,
            test_measure,
        );
        assert!(out_dl.start_update_download.is_some());
        assert!(matches!(
            ctrl.update_state,
            UpdateSnapshot::Downloading { .. }
        ));

        let mut out_prog = PendingActions::default();
        ctrl.on_update_event(
            UpdateWorkerEvent::DownloadProgress {
                version: "0.4.0".into(),
                downloaded_bytes: 1_000_000,
                total_bytes: 2_000_000,
            },
            600,
            1_060,
            1_060_000,
            &mut out_prog,
            test_measure,
        );
        assert_eq!(ctrl.update_state.download_percent(), Some(50));

        let mut out_ver = PendingActions::default();
        ctrl.on_update_event(
            UpdateWorkerEvent::Verifying {
                version: "0.4.0".into(),
            },
            650,
            1_065,
            1_065_000,
            &mut out_ver,
            test_measure,
        );
        assert!(matches!(
            ctrl.update_state,
            UpdateSnapshot::Verifying { .. }
        ));

        let mut out_ready = PendingActions::default();
        ctrl.on_update_event(
            UpdateWorkerEvent::DownloadReady {
                version: "0.4.0".into(),
                staged_path: PathBuf::from(r"C:\Temp\DLAND-0.4.0-win-x64-setup.exe"),
                install_kind: InstallKind::Installer,
                checksum_verified: true,
            },
            700,
            1_070,
            1_070_000,
            &mut out_ready,
            test_measure,
        );
        assert!(out_ready.apply_staged_update.is_some());
        assert!(matches!(
            ctrl.update_state,
            UpdateSnapshot::Installing { .. }
        ));

        // Launch failure transitions cleanly to Error with release URL.
        let mut out_err = PendingActions::default();
        ctrl.on_apply_update_failed("spawn failed".into(), &mut out_err);
        assert!(matches!(ctrl.update_state, UpdateSnapshot::Error { .. }));
        assert!(out_err.push_update_state_to_settings);

        // Cancel & OpenReleasePage & CheckUpToDate & CheckFailed
        let mut out_fx = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: ctrl.config.clone(),
                autostart_enabled: false,
                effects: vec![
                    SettingsSideEffect::CancelUpdateDownload,
                    SettingsSideEffect::OpenReleasePage(
                        "https://github.com/Lightofwang/Dland/releases/tag/v0.4.0".into(),
                    ),
                ],
            }],
            true,
            800,
            1_080,
            1_080_000,
            &mut out_fx,
            test_measure,
        );
        assert!(out_fx.cancel_update_download);
        assert!(out_fx.open_release_page.is_some());

        let mut out_cancel = PendingActions::default();
        ctrl.on_update_event(
            UpdateWorkerEvent::DownloadCancelled {
                version: "0.4.0".into(),
            },
            850,
            1_085,
            1_085_000,
            &mut out_cancel,
            test_measure,
        );
        assert!(matches!(
            ctrl.update_state,
            UpdateSnapshot::Available { .. }
        ));

        let mut out_up = PendingActions::default();
        ctrl.on_update_event(
            UpdateWorkerEvent::CheckUpToDate {
                manual: true,
                checked_at_unix_secs: 1_090,
            },
            900,
            1_090,
            1_090_000,
            &mut out_up,
            test_measure,
        );
        assert!(matches!(ctrl.update_state, UpdateSnapshot::UpToDate { .. }));

        let mut out_fail = PendingActions::default();
        ctrl.on_update_event(
            UpdateWorkerEvent::CheckFailed {
                manual: true,
                message: "offline".into(),
            },
            950,
            1_095,
            1_095_000,
            &mut out_fail,
            test_measure,
        );
        assert!(matches!(ctrl.update_state, UpdateSnapshot::Error { .. }));
    }

    #[test]
    fn mouse_leave_after_pill_click_expand_collapses_island_and_toolbar() {
        let mut ctrl = make_controller(AppConfig::default());
        let body = ctrl.animator.body_rect();
        let cx = body.center_x();
        let cy = body.center_y();

        // Left-click the main pill body to expand (sets expanded_by_hover = false).
        let mut out_click = PendingActions::default();
        ctrl.on_left_button_down(
            cx as i32,
            cy as i32,
            cx,
            cy,
            100,
            100,
            100_000,
            &mut out_click,
            test_measure,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
        assert!(ctrl.animator.is_toolbar_open());
        assert!(!ctrl.expanded_by_hover);

        // Cursor leaves the island -> both expanded panel and toolbar collapse cleanly.
        ctrl.animator.set_hovering(true, true);
        ctrl.hovered_toolbar_idx = Some(0);
        let mut out_leave = PendingActions::default();
        let collapsed =
            ctrl.on_mouse_leave_grace(false, 350, 101, 101_000, &mut out_leave, test_measure);
        assert!(collapsed);
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
        assert!(!ctrl.animator.is_toolbar_open());
        assert!(!ctrl.animator.is_hovering());
        assert_eq!(ctrl.hovered_toolbar_idx, None);
        assert!(!ctrl.hovered_split);
        assert!(out_leave.notify_visual_change);
    }

    #[test]
    fn mouse_leave_after_right_click_toolbar_expand_respects_still_inside() {
        let mut ctrl = make_controller(AppConfig::default());
        let body = ctrl.animator.body_rect();
        let cx = body.center_x();
        let cy = body.center_y();

        // Right-click opens quick toolbar.
        let mut out_rc = PendingActions::default();
        ctrl.on_right_button_up(cx, cy, &mut out_rc);
        assert!(ctrl.animator.is_toolbar_open());
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);

        // Click a toolbar button to expand that panel.
        let layout = ctrl
            .animator
            .toolbar_layout(ctrl.toolbar_ids.len())
            .expect("toolbar layout");
        let btn = layout.button_rects[0];
        let mut out_btn = PendingActions::default();
        ctrl.on_left_button_down(
            btn.center_x() as i32,
            btn.center_y() as i32,
            btn.center_x(),
            btn.center_y(),
            200,
            200,
            200_000,
            &mut out_btn,
            test_measure,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
        assert!(ctrl.animator.is_toolbar_open());
        assert!(!ctrl.expanded_by_hover);

        // While cursor is still inside island/toolbar/hover-bridge, grace timer must not collapse.
        let mut out_inside = PendingActions::default();
        assert!(!ctrl.on_mouse_leave_grace(true, 400, 201, 201_000, &mut out_inside, test_measure));
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
        assert!(ctrl.animator.is_toolbar_open());
        assert!(!out_inside.notify_visual_change);

        // Once cursor moves outside, both toolbar and expanded panel collapse.
        let mut out_leave = PendingActions::default();
        assert!(ctrl.on_mouse_leave_grace(false, 600, 202, 202_000, &mut out_leave, test_measure));
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
        assert!(!ctrl.animator.is_toolbar_open());
        assert!(out_leave.notify_visual_change);
    }

    #[test]
    fn mouse_leave_after_split_circle_click_expand_collapses_and_clears_split_pin() {
        let mut ctrl = make_controller(AppConfig::default());
        let mut media_act = IslandActivity::new("media:track", "media", "Song");
        media_act.priority = ActivityPriority::High;
        media_act.wants_main_slot = true;
        let _ = ctrl.scheduler.upsert("media", media_act, 100);

        let mut power_act = IslandActivity::new("power:low", "power", "15%");
        power_act.priority = ActivityPriority::Low;
        power_act.wants_main_slot = false;
        power_act.auto_dismiss_after_ms = Some(4_000);
        let _ = ctrl.scheduler.upsert("power", power_act.clone(), 150);
        ctrl.animator.set_split_active(true, true);
        ctrl.animator.tick(1.0 / 60.0, true);

        let split = ctrl
            .animator
            .split_circle_rect()
            .expect("split circle rect");

        // Click split circle to expand the Power panel.
        let mut out_click = PendingActions::default();
        ctrl.on_left_button_down(
            split.center_x() as i32,
            split.center_y() as i32,
            split.center_x(),
            split.center_y(),
            200,
            200,
            200_000,
            &mut out_click,
            test_measure,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
        assert_eq!(ctrl.resolve_expanded_panel(), ExpandedPanel::Power);

        // Simulate an active split pin present before leaving to verify cleanup.
        ctrl.scheduler.pin("power", Some(power_act), 250);
        ctrl.split_pin_deadline_ms = Some(5_250);
        ctrl.hovered_split = true;

        let mut out_leave = PendingActions::default();
        assert!(ctrl.on_mouse_leave_grace(false, 400, 201, 201_000, &mut out_leave, test_measure));
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
        assert!(!ctrl.animator.is_toolbar_open());
        assert!(!ctrl.scheduler.is_pinned());
        assert_eq!(ctrl.split_pin_deadline_ms, None);
        assert!(!ctrl.hovered_split);
        assert!(out_leave.sync_expiry_timer);
        assert!(out_leave.notify_visual_change);
    }

    #[test]
    fn mouse_leave_after_hover_auto_expand_collapses_to_pill() {
        let mut ctrl = make_controller(AppConfig {
            hover_auto_expand: true,
            ..AppConfig::default()
        });
        assert!(ctrl.should_hover_auto_expand());
        ctrl.expanded_by_hover = true;
        ctrl.animator.set_hovering(true, true);
        ctrl.animator.set_visual_state(
            IslandVisualState::Expanded,
            EXPANDED_DEFAULT_WIDTH_DIP,
            false,
            true,
        );
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
        assert!(ctrl.animator.is_toolbar_open());

        let mut out_leave = PendingActions::default();
        assert!(ctrl.on_mouse_leave_grace(false, 500, 100, 100_000, &mut out_leave, test_measure));
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Pill);
        assert!(!ctrl.animator.is_toolbar_open());
        assert!(!ctrl.expanded_by_hover);
        assert!(out_leave.notify_visual_change);
    }

    #[test]
    fn mouse_leave_does_not_collapse_while_drag_out_or_capture_is_active() {
        let mut ctrl = make_controller(AppConfig::default());
        ctrl.animator.set_visual_state(
            IslandVisualState::Expanded,
            EXPANDED_DEFAULT_WIDTH_DIP,
            false,
            true,
        );
        ctrl.pending_drag_start = Some((120, 48));

        // While dragging a file/screenshot out, leaving must not collapse the expanded panel.
        let mut out_drag = PendingActions::default();
        assert!(ctrl.on_mouse_leave_grace(false, 500, 100, 100_000, &mut out_drag, test_measure));
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
        assert!(out_drag.notify_visual_change);

        // Likewise, active screenshot capture prevents collapsing.
        ctrl.pending_drag_start = None;
        ctrl.is_capturing = true;
        let mut out_cap = PendingActions::default();
        assert!(ctrl.on_mouse_leave_grace(false, 600, 101, 101_000, &mut out_cap, test_measure));
        assert_eq!(ctrl.animator.visual_state(), IslandVisualState::Expanded);
    }

    #[test]
    fn weather_region_hot_reload_invalidates_stale_snapshot_clears_pill_and_forces_refresh() {
        use dland_core::weather::RainOutlook;
        use dland_providers::weather::WeatherSnapshot;

        let mut ctrl = make_controller(AppConfig {
            weather_enabled: true,
            weather_region: None,
            ..AppConfig::default()
        });
        let now_secs = 1_700_000_000i64;
        let make_snap = |city: &str, temp: f64| WeatherSnapshot {
            temperature_c: temp,
            apparent_temp_c: None,
            humidity_pct: Some(50),
            wind_kmh: None,
            weather_code: 0,
            condition_zh: "晴".into(),
            condition_en: "Clear".into(),
            glyph: "\u{E706}".into(),
            location_label: city.into(),
            outlook: RainOutlook::default(),
            updated_unix_secs: now_secs,
        };

        // Seed existing Auto-IP weather snapshot ("北京") and scheduler activity.
        ctrl.weather
            .set_snapshot(make_snap("北京 (默认定位)", 12.0));
        let act = ctrl.weather.to_activity(UiLanguage::Zh).unwrap();
        ctrl.scheduler.upsert("weather", act, 100);
        assert!(ctrl.weather.latest().is_some());
        assert!(ctrl.scheduler.current_of("weather").is_some());

        // 1. User changes weather_region from None (auto) -> "上海" (even if only ConfigChanged is emitted).
        let mut next_sh = ctrl.config.clone();
        next_sh.weather_region = Some("上海".into());
        let mut out1 = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: next_sh,
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            200,
            now_secs + 1,
            (now_secs + 1) * 1_000,
            &mut out1,
            test_measure,
        );
        assert!(out1.refresh_weather_force);
        assert!(
            ctrl.weather.latest().is_none(),
            "stale snapshot must be cleared immediately on city change"
        );
        assert!(ctrl.weather.last_error().is_none());
        assert!(
            ctrl.scheduler.current_of("weather").is_none(),
            "stale weather pill activity must be cleared on city change"
        );
        let view_sh = ctrl.build_weather_render_view(now_secs + 1);
        assert_eq!(view_sh.location, "上海");
        assert_eq!(view_sh.condition, "正在获取天气…");

        // 2. Simulate Shanghai snapshot arriving, then switch "上海" -> "Tokyo".
        ctrl.weather.set_snapshot(make_snap("上海", 23.0));
        let mut next_tyo = ctrl.config.clone();
        next_tyo.weather_region = Some("Tokyo".into());
        let mut out2 = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: next_tyo,
                autostart_enabled: false,
                effects: vec![
                    SettingsSideEffect::ConfigChanged,
                    SettingsSideEffect::RefreshWeather,
                ],
            }],
            true,
            300,
            now_secs + 2,
            (now_secs + 2) * 1_000,
            &mut out2,
            test_measure,
        );
        assert!(out2.refresh_weather_force);
        assert!(ctrl.weather.latest().is_none());
        let view_tyo = ctrl.build_weather_render_view(now_secs + 2);
        assert_eq!(view_tyo.location, "Tokyo");
        assert_eq!(view_tyo.condition, "正在获取天气…");

        // 3. Clearing weather_region back to None restores auto-location and forces refresh.
        ctrl.weather.set_snapshot(make_snap("Tokyo", 18.0));
        let mut next_auto = ctrl.config.clone();
        next_auto.weather_region = None;
        let mut out3 = PendingActions::default();
        ctrl.apply_settings_updates(
            vec![SettingsUpdate {
                config: next_auto,
                autostart_enabled: false,
                effects: vec![SettingsSideEffect::ConfigChanged],
            }],
            true,
            400,
            now_secs + 3,
            (now_secs + 3) * 1_000,
            &mut out3,
            test_measure,
        );
        assert!(out3.refresh_weather_force);
        assert!(ctrl.weather.latest().is_none());
        let view_auto = ctrl.build_weather_render_view(now_secs + 3);
        assert_eq!(view_auto.location, "自动定位");
    }

    #[test]
    fn two_phase_async_screenshot_capsule_updates_pending_completion_and_late_clipboard_retry() {
        let cfg = AppConfig {
            language: UiLanguage::En,
            ..Default::default()
        };
        let mut ctrl = make_controller(cfg);
        let mut out = PendingActions::default();
        let region = RectI32::new(100, 200, 1920, 1080);
        let planned_gallery = PathBuf::from("/tmp/DLAND_shot_1700000000123.png");

        // Phase 1: overlay exits immediately and shows transitional capsule with planned drag path.
        ctrl.apply_screenshot_capsule_pending(
            42,
            region,
            1920,
            1080,
            HashMap::new(),
            Some(planned_gallery.clone()),
            true,  // copy_attempted
            false, // save_attempted (copy-only)
            false, // pinned
            false, // pin_failed
            1_000,
            1_700_000_000,
            1_700_000_000_123,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.config.screenshot.last_region, Some(region));
        assert_eq!(ctrl.screenshot_drag_file, Some(planned_gallery.clone()));
        assert!(ctrl.shelf.screenshots.is_empty());
        let main_p1 = ctrl.scheduler.peek_main().expect("phase 1 activity");
        assert_eq!(main_p1.title, "Shot 1920×1080");
        assert!(
            main_p1
                .subtitle
                .as_deref()
                .unwrap_or("")
                .contains("Exporting"),
            "unexpected phase 1 subtitle: {:?}",
            main_p1.subtitle
        );

        // Phase 2: worker finishes encoding & single gallery write; clipboard is still retrying.
        let thumb_bytes = vec![0x99u8; 4 * 4 * 4];
        ctrl.apply_screenshot_export_completion(
            ScreenshotExportCompletion {
                export_id: 42,
                width: 1920,
                height: 1080,
                thumbnail: Some((4, 4, thumb_bytes)),
                saved_path: None,
                save_attempted: false,
                save_failed: false,
                gallery_path: Some(planned_gallery.clone()),
                copy_attempted: true,
                copied_to_clipboard: false,
                copy_in_progress: true,
                pinned: false,
                pin_failed: false,
            },
            1_020,
            1_700_000_000,
            1_700_000_000_143,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.shelf.screenshots.len(), 1);
        let shot_id = ctrl.shelf.screenshots[0].id;
        assert_eq!(
            ctrl.shelf.screenshots[0].path,
            planned_gallery.to_string_lossy()
        );
        assert!(ctrl.gallery_thumbs.contains_key(&shot_id));
        let main_p2 = ctrl.scheduler.peek_main().expect("phase 2 activity");
        assert_eq!(main_p2.title, "Shot 1920×1080");

        // Late WM_TIMER clipboard retry completes for matching export_id -> updates subtitle.
        ctrl.update_screenshot_export_copy_status(
            42,
            true,
            1_040,
            1_700_000_000,
            1_700_000_000_163,
            &mut out,
            test_measure,
        );
        let main_copied = ctrl.scheduler.peek_main().expect("copied activity");
        assert!(
            main_copied
                .subtitle
                .as_deref()
                .unwrap_or("")
                .contains("Copied"),
            "expected Copied subtitle after retry commit, got {:?}",
            main_copied.subtitle
        );

        // Stale export_id must be ignored for active capsule copy status update.
        ctrl.update_screenshot_export_copy_status(
            41,
            false,
            1_050,
            1_700_000_000,
            1_700_000_000_173,
            &mut out,
            test_measure,
        );
        let main_still_copied = ctrl.scheduler.peek_main().expect("unchanged activity");
        assert!(
            main_still_copied
                .subtitle
                .as_deref()
                .unwrap_or("")
                .contains("Copied")
        );

        // Stale export_id in Phase 2 still records gallery entry without clobbering active capsule.
        let stale_gallery = PathBuf::from("/tmp/DLAND_shot_stale.png");
        ctrl.apply_screenshot_export_completion(
            ScreenshotExportCompletion {
                export_id: 41,
                width: 800,
                height: 600,
                thumbnail: None,
                saved_path: None,
                save_attempted: false,
                save_failed: false,
                gallery_path: Some(stale_gallery),
                copy_attempted: true,
                copied_to_clipboard: false,
                copy_in_progress: false,
                pinned: false,
                pin_failed: false,
            },
            1_060,
            1_700_000_001,
            1_700_000_001_000,
            &mut out,
            test_measure,
        );
        assert_eq!(ctrl.shelf.screenshots.len(), 2);
        let main_after_stale = ctrl
            .scheduler
            .peek_main()
            .expect("active capsule preserved");
        assert_eq!(main_after_stale.title, "Shot 1920×1080");
    }

    #[test]
    fn toolbar_label_covers_all_default_toolbar_entries_in_zh_and_en() {
        for &id in dland_core::toolbar::DEFAULT_TOOLBAR_ORDER {
            let zh = IslandController::toolbar_label(id, UiLanguage::Zh);
            let en = IslandController::toolbar_label(id, UiLanguage::En);
            assert!(!zh.is_empty(), "missing Zh label for toolbar item {id}");
            assert!(!en.is_empty(), "missing En label for toolbar item {id}");
            assert_ne!(zh, en, "expected distinct Zh/En labels for {id}");
        }
        assert_eq!(
            IslandController::toolbar_label("unknown", UiLanguage::Zh),
            ""
        );
        assert_eq!(
            SystemLaunchTarget::TaskManager.shell_target(),
            "taskmgr.exe"
        );
        assert_eq!(
            SystemLaunchTarget::BluetoothSettings.shell_target(),
            "ms-settings:bluetooth"
        );
        assert_eq!(
            SystemLaunchTarget::PowerSettings.shell_target(),
            "ms-settings:powersleep"
        );
    }

    #[test]
    fn expanded_power_card_supports_bt_pagination_refresh_settings_and_wheel() {
        let mut ctrl = make_controller(AppConfig::default());
        ctrl.config.bluetooth_battery_enabled = true;
        ctrl.active_panel = ExpandedPanel::Power;
        let bt_devices: Vec<dland_providers::bluetooth_battery::BluetoothBatteryDevice> = (0..5)
            .map(
                |i| dland_providers::bluetooth_battery::BluetoothBatteryDevice {
                    dedup_key: format!("bt-{i}"),
                    name: format!("Device {i}"),
                    kind: dland_providers::bluetooth_battery::BluetoothDeviceKind::Headphones,
                    battery_percent: 90 - (i as u8 * 10),
                },
            )
            .collect();
        let _ = ctrl
            .bluetooth_battery
            .update_sample(bt_devices, UiLanguage::Zh);
        ctrl.sync_expanded_height();
        ctrl.animator
            .set_visual_state(IslandVisualState::Expanded, 440.0, false, true);
        for _ in 0..30 {
            ctrl.animator.tick(1.0 / 60.0, true);
        }

        let body = ctrl.animator.body_rect();
        let layout = compute_power_panel_layout(body, false, true, 2);

        // Initial page 0 shows first 3 devices.
        let view0 = ctrl.build_power_render_view();
        assert_eq!(view0.bluetooth_page_index, 0);
        assert_eq!(view0.bluetooth_page_count, 2);
        assert_eq!(view0.bluetooth_devices.len(), 3);
        assert_eq!(view0.bluetooth_devices[0].name, "Device 0");

        // Clicking BT page badge advances to page 1 and keeps island expanded.
        let badge = layout.bt_page_badge.unwrap();
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            badge.center_x(),
            badge.center_y(),
            100,
            1_700_000_000,
            1_700_000_000_000,
            &mut out,
            test_measure,
        ));
        assert!(out.render_now);
        let view1 = ctrl.build_power_render_view();
        assert_eq!(view1.bluetooth_page_index, 1);
        assert_eq!(view1.bluetooth_devices.len(), 2);
        assert_eq!(view1.bluetooth_devices[0].name, "Device 3");

        // Mouse wheel scroll up on Power card returns to page 0 without stepping system volume.
        let mut wheel_out = PendingActions::default();
        assert!(ctrl.on_mouse_wheel(
            120,
            WheelAxis::Vertical,
            (body.center_x(), body.center_y()),
            &mut wheel_out,
        ));
        assert!(wheel_out.render_now);
        assert!(wheel_out.provider_poll_request.is_none());
        assert_eq!(ctrl.build_power_render_view().bluetooth_page_index, 0);

        // Clicking Refresh triggers an on-demand Bluetooth battery watcher refresh.
        let mut ref_out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            layout.refresh_btn.center_x(),
            layout.refresh_btn.center_y(),
            200,
            1_700_000_001,
            1_700_000_001_000,
            &mut ref_out,
            test_measure,
        ));
        assert!(ref_out.refresh_bluetooth_battery);
        assert!(ref_out.provider_poll_request.is_none());

        // Clicking Settings opens Bluetooth settings when BT devices are present.
        let mut set_out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            layout.settings_btn.center_x(),
            layout.settings_btn.center_y(),
            300,
            1_700_000_002,
            1_700_000_002_000,
            &mut set_out,
            test_measure,
        ));
        assert_eq!(
            set_out.launch_system_target,
            Some(SystemLaunchTarget::BluetoothSettings)
        );

        // Clicking empty margin returns false (allows natural collapse).
        let mut margin_out = PendingActions::default();
        assert!(!ctrl.handle_expanded_body_click(
            0,
            0,
            body.left + 4.0,
            body.top + 4.0,
            400,
            1_700_000_003,
            1_700_000_003_000,
            &mut margin_out,
            test_measure,
        ));

        // Resetting pagers returns Bluetooth pager to page 0.
        assert!(ctrl.bluetooth_pager.next_page_wrap(5, 3));
        ctrl.reset_all_pagers();
        assert_eq!(ctrl.build_power_render_view().bluetooth_page_index, 0);
    }

    #[test]
    fn expanded_system_monitor_weather_and_agy_card_clicks_route_actions() {
        let mut ctrl = make_controller(AppConfig::default());
        ctrl.config.system_monitor_enabled = true;
        ctrl.active_panel = ExpandedPanel::SystemMonitor;
        ctrl.sync_expanded_height();
        ctrl.animator
            .set_visual_state(IslandVisualState::Expanded, 440.0, false, true);
        for _ in 0..30 {
            ctrl.animator.tick(1.0 / 60.0, true);
        }

        // 1. System Monitor: task manager + capsule metric toggle & metric card clicks.
        let sm_body = ctrl.animator.body_rect();
        let sm_layout = compute_system_monitor_panel_layout(sm_body);
        let mut out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sm_layout.task_manager_btn.center_x(),
            sm_layout.task_manager_btn.center_y(),
            100,
            1_700_000_000,
            1_700_000_000_000,
            &mut out,
            test_measure,
        ));
        assert_eq!(
            out.launch_system_target,
            Some(SystemLaunchTarget::TaskManager)
        );

        // Clicking CPU card pins CPU to capsule and saves config + syncs poll timers.
        let mut cpu_out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sm_layout.cpu_card.center_x(),
            sm_layout.cpu_card.center_y(),
            110,
            1_700_000_001,
            1_700_000_001_000,
            &mut cpu_out,
            test_measure,
        ));
        assert_eq!(
            ctrl.config.system_monitor_capsule_metric,
            SystemMonitorCapsuleMetric::Cpu
        );
        assert!(cpu_out.save_config);
        assert!(cpu_out.sync_poll_timers);

        // Clicking header capsule toggle cycles Cpu -> Memory -> Network -> Off.
        let mut tog_out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sm_layout.capsule_toggle_btn.center_x(),
            sm_layout.capsule_toggle_btn.center_y(),
            120,
            1_700_000_002,
            1_700_000_002_000,
            &mut tog_out,
            test_measure,
        ));
        assert_eq!(
            ctrl.config.system_monitor_capsule_metric,
            SystemMonitorCapsuleMetric::Memory
        );
        assert_eq!(
            ctrl.build_system_monitor_render_view().capsule_toggle_label,
            "胶囊: 内存"
        );

        // Clicking Memory card again toggles it back to Off.
        let mut off_out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            sm_layout.memory_card.center_x(),
            sm_layout.memory_card.center_y(),
            130,
            1_700_000_003,
            1_700_000_003_000,
            &mut off_out,
            test_measure,
        ));
        assert_eq!(
            ctrl.config.system_monitor_capsule_metric,
            SystemMonitorCapsuleMetric::Off
        );

        // 2. Weather disabled state -> open settings button.
        ctrl.config.weather_enabled = false;
        ctrl.active_panel = ExpandedPanel::Weather;
        ctrl.sync_expanded_height();
        for _ in 0..30 {
            ctrl.animator.tick(1.0 / 60.0, true);
        }
        let w_body = ctrl.animator.body_rect();
        let w_disabled = compute_weather_panel_layout(w_body, false);
        let open_btn = w_disabled.open_settings_btn.unwrap();
        let mut w_out = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            open_btn.center_x(),
            open_btn.center_y(),
            200,
            1_700_000_004,
            1_700_000_004_000,
            &mut w_out,
            test_measure,
        ));
        assert!(w_out.open_settings);
        assert_eq!(w_out.open_settings_tab, Some(SettingsTab::ShelfWeather));

        // 3. Weather enabled state -> refresh and settings buttons.
        ctrl.config.weather_enabled = true;
        let w_enabled = compute_weather_panel_layout(w_body, true);
        let mut w_ref = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            w_enabled.refresh_btn.unwrap().center_x(),
            w_enabled.refresh_btn.unwrap().center_y(),
            210,
            1_700_000_005,
            1_700_000_005_000,
            &mut w_ref,
            test_measure,
        ));
        assert!(w_ref.refresh_weather_force);

        let mut w_set = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            w_enabled.settings_btn.unwrap().center_x(),
            w_enabled.settings_btn.unwrap().center_y(),
            220,
            1_700_000_006,
            1_700_000_006_000,
            &mut w_set,
            test_measure,
        ));
        assert!(w_set.open_settings);
        assert_eq!(w_set.open_settings_tab, Some(SettingsTab::ShelfWeather));

        // 4. AGY card -> refresh and settings buttons.
        ctrl.active_panel = ExpandedPanel::AgyQuota;
        ctrl.sync_expanded_height();
        for _ in 0..30 {
            ctrl.animator.tick(1.0 / 60.0, true);
        }
        let agy_body = ctrl.animator.body_rect();
        let agy_layout = compute_agy_panel_layout(agy_body, 0, true, false, 0);
        let mut agy_ref = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            agy_layout.refresh_btn.center_x(),
            agy_layout.refresh_btn.center_y(),
            300,
            1_700_000_007,
            1_700_000_007_000,
            &mut agy_ref,
            test_measure,
        ));
        assert!(agy_ref.refresh_agy_force);

        let mut agy_set = PendingActions::default();
        assert!(ctrl.handle_expanded_body_click(
            0,
            0,
            agy_layout.settings_btn.center_x(),
            agy_layout.settings_btn.center_y(),
            310,
            1_700_000_008,
            1_700_000_008_000,
            &mut agy_set,
            test_measure,
        ));
        assert!(agy_set.open_settings);
        assert_eq!(agy_set.open_settings_tab, Some(SettingsTab::Appearance));
    }
}
