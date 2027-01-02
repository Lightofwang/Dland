//! Application configuration, atomic persistence, and legacy Shima migration.
//!
//! Unknown keys from legacy `Shima/config.json` (such as `AirPodsEnabled`,
//! `AirPodsEarDetection`, or `PluginsHotkey`) are silently dropped during load
//! while user preferences, lyric offsets, hotkeys, and AGY aliases migrate cleanly.

use std::collections::HashMap;
use std::fs;
use std::io::Write;
use std::path::Path;

use serde::{Deserialize, Deserializer, Serialize};
use thiserror::Error;

use crate::annotation::RectI32;
use crate::hotkey::HotkeyKind;
use crate::toolbar::sanitize_toolbar_ids;

pub const CURRENT_LYRIC_OFFSET_CALIBRATION_VERSION: i32 = 2;
const LEGACY_DEFAULT_LYRIC_OFFSET_HEADPHONE_MS: i32 = 200;
pub const MIN_TRACK_LYRIC_OFFSET_MS: i32 = -1000;
pub const MAX_TRACK_LYRIC_OFFSET_MS: i32 = 1000;
pub const MAX_TRACK_LYRIC_OFFSETS: usize = 200;
pub const MIN_ISLAND_OFFSET_X_DIP: i32 = -800;
pub const MAX_ISLAND_OFFSET_X_DIP: i32 = 800;
pub const MIN_ISLAND_OFFSET_Y_DIP: i32 = 0;
pub const MAX_ISLAND_OFFSET_Y_DIP: i32 = 200;
pub const MIN_SYSTEM_MONITOR_INTERVAL_MS: u32 = 1_000;
pub const MAX_SYSTEM_MONITOR_INTERVAL_MS: u32 = 2_000;
pub const DEFAULT_SYSTEM_MONITOR_INTERVAL_MS: u32 = 1_000;

#[derive(Debug, Error)]
pub enum ConfigError {
    #[error("failed to parse config JSON: {0}")]
    Parse(#[from] serde_json::Error),
    #[error("I/O error persisting config: {0}")]
    Io(#[from] std::io::Error),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum UiLanguage {
    En,
    #[default]
    Zh,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum LyricTranslationMode {
    #[default]
    Both,
    TranslationOnly,
    OriginalOnly,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum SurfaceThemeMode {
    #[default]
    Auto,
    Dark,
    Light,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum ClipboardRetentionMode {
    OneHour,
    #[default]
    FiveHours,
    TwelveHours,
    OneDay,
    SevenDays,
    Never,
    Custom,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum FilesRetentionMode {
    OneHour,
    #[default]
    FiveHours,
    TwelveHours,
    OneDay,
    ClearOnExit,
    Custom,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum MonitorTargetMode {
    #[default]
    Primary,
    Specific,
    FollowCursor,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum IslandScalePreset {
    Compact,
    #[default]
    Standard,
    Large,
}

impl IslandScalePreset {
    pub fn factor(self) -> f64 {
        match self {
            Self::Compact => 0.90,
            Self::Standard => 1.00,
            Self::Large => 1.15,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum IslandHorizontalAnchor {
    Left,
    #[default]
    Center,
    Right,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum FullscreenBehavior {
    #[default]
    AutoHide,
    GamesOnly,
    AlwaysShow,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum ScreenshotFormat {
    #[default]
    Png,
    Jpeg,
    WebP,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
pub enum SystemMonitorCapsuleMetric {
    #[default]
    Off,
    Cpu,
    Memory,
    Network,
}

fn deserialize_null_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
where
    T: Default + Deserialize<'de>,
    D: Deserializer<'de>,
{
    Ok(Option::<T>::deserialize(deserializer)?.unwrap_or_default())
}

macro_rules! lenient_enum_deserialize {
    ($ty:ty, $default:expr, $( $( $pat:literal )|+ => $variant:expr ),* $(,)?) => {
        impl<'de> Deserialize<'de> for $ty {
            fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
                let value = serde_json::Value::deserialize(deserializer)?;
                let Some(s) = value.as_str() else {
                    return Ok($default);
                };
                Ok(match s.trim().to_ascii_lowercase().as_str() {
                    $( $( $pat )|+ => $variant, )*
                    _ => $default,
                })
            }
        }
    };
}

lenient_enum_deserialize!(UiLanguage, UiLanguage::Zh, "en" => UiLanguage::En, "zh" => UiLanguage::Zh);
lenient_enum_deserialize!(
    LyricTranslationMode,
    LyricTranslationMode::Both,
    "both" => LyricTranslationMode::Both,
    "translationonly" => LyricTranslationMode::TranslationOnly,
    "originalonly" => LyricTranslationMode::OriginalOnly,
);
lenient_enum_deserialize!(
    SurfaceThemeMode,
    SurfaceThemeMode::Auto,
    "auto" => SurfaceThemeMode::Auto,
    "dark" => SurfaceThemeMode::Dark,
    "light" => SurfaceThemeMode::Light,
);
lenient_enum_deserialize!(
    ClipboardRetentionMode,
    ClipboardRetentionMode::FiveHours,
    "onehour" => ClipboardRetentionMode::OneHour,
    "fivehours" => ClipboardRetentionMode::FiveHours,
    "twelvehours" => ClipboardRetentionMode::TwelveHours,
    "oneday" => ClipboardRetentionMode::OneDay,
    "sevendays" => ClipboardRetentionMode::SevenDays,
    "never" => ClipboardRetentionMode::Never,
    "custom" => ClipboardRetentionMode::Custom,
);
lenient_enum_deserialize!(
    FilesRetentionMode,
    FilesRetentionMode::FiveHours,
    "onehour" => FilesRetentionMode::OneHour,
    "fivehours" => FilesRetentionMode::FiveHours,
    "twelvehours" => FilesRetentionMode::TwelveHours,
    "oneday" => FilesRetentionMode::OneDay,
    "clearonexit" => FilesRetentionMode::ClearOnExit,
    "custom" => FilesRetentionMode::Custom,
);
lenient_enum_deserialize!(
    MonitorTargetMode,
    MonitorTargetMode::Primary,
    "primary" => MonitorTargetMode::Primary,
    "specific" => MonitorTargetMode::Specific,
    "followcursor" => MonitorTargetMode::FollowCursor,
);
lenient_enum_deserialize!(
    IslandScalePreset,
    IslandScalePreset::Standard,
    "compact" => IslandScalePreset::Compact,
    "standard" => IslandScalePreset::Standard,
    "large" => IslandScalePreset::Large,
);
lenient_enum_deserialize!(
    IslandHorizontalAnchor,
    IslandHorizontalAnchor::Center,
    "left" => IslandHorizontalAnchor::Left,
    "center" => IslandHorizontalAnchor::Center,
    "right" => IslandHorizontalAnchor::Right,
);
lenient_enum_deserialize!(
    FullscreenBehavior,
    FullscreenBehavior::AutoHide,
    "autohide" => FullscreenBehavior::AutoHide,
    "gamesonly" => FullscreenBehavior::GamesOnly,
    "alwaysshow" => FullscreenBehavior::AlwaysShow,
);
lenient_enum_deserialize!(
    ScreenshotFormat,
    ScreenshotFormat::Png,
    "png" => ScreenshotFormat::Png,
    "jpeg" | "jpg" => ScreenshotFormat::Jpeg,
    "webp" => ScreenshotFormat::WebP,
);
lenient_enum_deserialize!(
    SystemMonitorCapsuleMetric,
    SystemMonitorCapsuleMetric::Off,
    "off" | "none" => SystemMonitorCapsuleMetric::Off,
    "cpu" => SystemMonitorCapsuleMetric::Cpu,
    "memory" | "mem" | "ram" => SystemMonitorCapsuleMetric::Memory,
    "network" | "net" => SystemMonitorCapsuleMetric::Network,
);

/// Per-tool remembered annotation color/width.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct ToolStylePreset {
    pub color_hex: String,
    pub stroke_width: f32,
}

impl Default for ToolStylePreset {
    fn default() -> Self {
        Self {
            color_hex: "#FA5151".to_string(),
            stroke_width: 3.0,
        }
    }
}

/// Configuration for the built-in WeChat-grade screenshot and annotation suite.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct ScreenshotConfig {
    pub enabled: bool,
    pub save_dir: Option<String>,
    pub filename_template: String,
    pub format: ScreenshotFormat,
    pub jpeg_quality: u8,
    pub include_island: bool,
    pub auto_copy_on_finish: bool,
    pub auto_save_on_finish: bool,
    pub beautify_default: bool,
    pub delayed_seconds: u8,
    pub privacy_auto_redact: bool,
    pub default_color_hex: String,
    pub default_stroke_width: f32,
    #[serde(deserialize_with = "deserialize_null_default")]
    pub tool_styles: HashMap<String, ToolStylePreset>,
    pub last_region: Option<RectI32>,
}

impl Default for ScreenshotConfig {
    fn default() -> Self {
        Self {
            enabled: true,
            save_dir: None,
            filename_template: "DLAND_{yyyyMMdd}_{HHmmss}".to_string(),
            format: ScreenshotFormat::Png,
            jpeg_quality: 92,
            include_island: false,
            auto_copy_on_finish: true,
            auto_save_on_finish: false,
            beautify_default: false,
            delayed_seconds: 3,
            privacy_auto_redact: false,
            default_color_hex: "#FA5151".to_string(),
            default_stroke_width: 3.0,
            tool_styles: HashMap::new(),
            last_region: None,
        }
    }
}

/// Validates and normalizes a user-configured screenshot save directory.
///
/// Rejects empty strings, control/NUL characters, quotes, invalid Windows
/// filename characters (`<`, `>`, `|`, `?`, `*`), UNC/device/root-relative
/// prefixes (`\\`, `//`, `\\?\`, `\\.\`, `\`, `/`), parent traversal
/// components (`..`), drive-relative paths (`C:relative`), NTFS alternate data
/// stream colons, and non-absolute paths. Valid local drive paths (including
/// spaces and Unicode directory names) are trimmed and preserved.
pub fn sanitize_save_dir(raw: &str) -> Option<String> {
    if raw.chars().any(char::is_control) {
        return None;
    }
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return None;
    }
    if trimmed.starts_with('\\') || trimmed.starts_with('/') {
        return None;
    }
    if trimmed
        .chars()
        .any(|c| matches!(c, '"' | '<' | '>' | '|' | '?' | '*'))
    {
        return None;
    }
    let bytes = trimmed.as_bytes();
    if bytes.len() < 3
        || !bytes[0].is_ascii_alphabetic()
        || bytes[1] != b':'
        || !matches!(bytes[2], b'\\' | b'/')
    {
        return None;
    }
    let rest = &trimmed[3..];
    if rest.contains(':') {
        return None;
    }
    if rest
        .split(['\\', '/'])
        .any(|seg| seg == ".." || seg.trim() == "..")
    {
        return None;
    }
    Some(trimmed.to_string())
}

impl ScreenshotConfig {
    pub fn sanitize(&mut self) {
        self.save_dir = self.save_dir.as_deref().and_then(sanitize_save_dir);
        self.jpeg_quality = self.jpeg_quality.clamp(50, 100);
        self.delayed_seconds = self.delayed_seconds.clamp(1, 30);
        if self.filename_template.trim().is_empty() {
            self.filename_template = "DLAND_{yyyyMMdd}_{HHmmss}".to_string();
        }
        if crate::annotation::Rgba::from_hex(&self.default_color_hex).is_none() {
            self.default_color_hex = "#FA5151".to_string();
        }
        if !self.default_stroke_width.is_finite() {
            self.default_stroke_width = 3.0;
        } else {
            self.default_stroke_width = self.default_stroke_width.clamp(1.0, 32.0);
        }
        for preset in self.tool_styles.values_mut() {
            if crate::annotation::Rgba::from_hex(&preset.color_hex).is_none() {
                preset.color_hex = "#FA5151".to_string();
            }
            if !preset.stroke_width.is_finite() {
                preset.stroke_width = 3.0;
            } else {
                preset.stroke_width = preset.stroke_width.clamp(1.0, 32.0);
            }
        }
    }
}

/// Root persisted user configuration (`%APPDATA%\DLAND\config.json`).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct AppConfig {
    #[serde(deserialize_with = "deserialize_null_default")]
    pub providers: HashMap<String, bool>,
    pub language: UiLanguage,
    pub media_enabled: bool,
    pub shelf_enabled: bool,
    pub clipboard_retention: ClipboardRetentionMode,
    pub files_retention: FilesRetentionMode,
    pub clipboard_custom_retention_minutes: i32,
    pub files_custom_retention_minutes: i32,
    pub pulse_enabled: bool,
    pub ignore_browser_media: bool,
    pub background_music_orb_enabled: bool,

    // Privacy-off-by-default network features
    pub lyrics_enabled: bool,
    pub lyrics_use_amll_ttml: bool,
    pub lyrics_use_lrclib: bool,
    pub weather_enabled: bool,
    pub latitude: Option<f64>,
    pub longitude: Option<f64>,
    pub weather_region: Option<String>,

    pub lyric_translation: LyricTranslationMode,
    pub lyric_offset_ms: i32,
    pub lyric_offset_headphone_ms: i32,
    pub lyric_offset_calibration_version: i32,
    pub lyric_auto_latency_enabled: bool,
    #[serde(deserialize_with = "deserialize_null_default")]
    pub track_lyric_offsets_ms: HashMap<String, i32>,

    pub dot_mode: bool,
    pub hover_auto_expand: bool,
    pub bluetooth_battery_enabled: bool,
    pub system_monitor_enabled: bool,
    pub system_monitor_capsule_metric: SystemMonitorCapsuleMetric,
    pub system_monitor_capsule_interval_ms: u32,
    pub monitor_target: MonitorTargetMode,
    pub target_monitor_device_name: Option<String>,
    pub island_scale: IslandScalePreset,
    pub island_anchor: IslandHorizontalAnchor,
    pub island_offset_x_dip: i32,
    pub island_offset_y_dip: i32,
    pub dnd_enabled: bool,
    pub dnd_follow_focus_assist: bool,
    pub fullscreen_behavior: FullscreenBehavior,
    #[serde(deserialize_with = "deserialize_null_default")]
    pub toolbar_order: Vec<String>,
    #[serde(deserialize_with = "deserialize_null_default")]
    pub toolbar_hidden_items: Vec<String>,
    pub surface_theme: SurfaceThemeMode,
    pub has_seen_welcome: bool,
    pub auto_check_updates: bool,
    #[serde(alias = "SkippedUpdateVersion")]
    pub skipped_version: Option<String>,

    // AGY monitor state (retained per user choice; never stores email)
    #[serde(deserialize_with = "deserialize_null_default")]
    pub agy_account_aliases: HashMap<String, String>,
    #[serde(deserialize_with = "deserialize_null_default")]
    pub hidden_agy_account_keys: Vec<String>,
    pub agy_account_key_salt: Option<String>,

    // Global hotkeys (no PluginsHotkey)
    pub hotkeys_initialized: bool,
    pub expand_hotkey: Option<String>,
    pub dot_hotkey: Option<String>,
    pub clipboard_hotkey: Option<String>,
    pub files_hotkey: Option<String>,
    pub settings_hotkey: Option<String>,
    pub hide_hotkey: Option<String>,
    pub toggle_dnd_hotkey: Option<String>,
    pub screenshot_hotkey: Option<String>,
    pub screenshot_full_screen_hotkey: Option<String>,
    pub screenshot_active_window_hotkey: Option<String>,
    pub screenshot_repeat_last_hotkey: Option<String>,
    pub screenshot_delayed_hotkey: Option<String>,
    pub screenshot_pin_clipboard_hotkey: Option<String>,

    // Built-in screenshot suite settings
    pub screenshot: ScreenshotConfig,
}

impl Default for AppConfig {
    fn default() -> Self {
        use crate::hotkey::default_hotkey_for;
        Self {
            providers: HashMap::new(),
            language: UiLanguage::Zh,
            media_enabled: true,
            shelf_enabled: true,
            clipboard_retention: ClipboardRetentionMode::FiveHours,
            files_retention: FilesRetentionMode::FiveHours,
            clipboard_custom_retention_minutes: 180,
            files_custom_retention_minutes: 180,
            pulse_enabled: true,
            ignore_browser_media: false,
            background_music_orb_enabled: true,
            lyrics_enabled: false,
            lyrics_use_amll_ttml: true,
            lyrics_use_lrclib: true,
            weather_enabled: false,
            latitude: None,
            longitude: None,
            weather_region: None,
            lyric_translation: LyricTranslationMode::Both,
            lyric_offset_ms: 0,
            lyric_offset_headphone_ms: 0,
            lyric_offset_calibration_version: CURRENT_LYRIC_OFFSET_CALIBRATION_VERSION,
            lyric_auto_latency_enabled: true,
            track_lyric_offsets_ms: HashMap::new(),
            dot_mode: false,
            hover_auto_expand: false,
            bluetooth_battery_enabled: true,
            system_monitor_enabled: false,
            system_monitor_capsule_metric: SystemMonitorCapsuleMetric::Off,
            system_monitor_capsule_interval_ms: DEFAULT_SYSTEM_MONITOR_INTERVAL_MS,
            monitor_target: MonitorTargetMode::Primary,
            target_monitor_device_name: None,
            island_scale: IslandScalePreset::Standard,
            island_anchor: IslandHorizontalAnchor::Center,
            island_offset_x_dip: 0,
            island_offset_y_dip: 0,
            dnd_enabled: false,
            dnd_follow_focus_assist: true,
            fullscreen_behavior: FullscreenBehavior::AutoHide,
            toolbar_order: Vec::new(),
            toolbar_hidden_items: Vec::new(),
            surface_theme: SurfaceThemeMode::Auto,
            has_seen_welcome: false,
            auto_check_updates: true,
            skipped_version: None,
            agy_account_aliases: HashMap::new(),
            hidden_agy_account_keys: Vec::new(),
            agy_account_key_salt: None,
            hotkeys_initialized: true,
            expand_hotkey: Some(default_hotkey_for(HotkeyKind::Expand).to_string()),
            dot_hotkey: Some(default_hotkey_for(HotkeyKind::Dot).to_string()),
            clipboard_hotkey: Some(default_hotkey_for(HotkeyKind::Clipboard).to_string()),
            files_hotkey: Some(default_hotkey_for(HotkeyKind::Files).to_string()),
            settings_hotkey: Some(default_hotkey_for(HotkeyKind::Settings).to_string()),
            hide_hotkey: Some(default_hotkey_for(HotkeyKind::Hide).to_string()),
            toggle_dnd_hotkey: Some(default_hotkey_for(HotkeyKind::ToggleDnd).to_string()),
            screenshot_hotkey: Some(default_hotkey_for(HotkeyKind::Screenshot).to_string()),
            screenshot_full_screen_hotkey: Some(
                default_hotkey_for(HotkeyKind::ScreenshotFullScreen).to_string(),
            ),
            screenshot_active_window_hotkey: Some(
                default_hotkey_for(HotkeyKind::ScreenshotActiveWindow).to_string(),
            ),
            screenshot_repeat_last_hotkey: Some(
                default_hotkey_for(HotkeyKind::ScreenshotRepeatLast).to_string(),
            ),
            screenshot_delayed_hotkey: Some(
                default_hotkey_for(HotkeyKind::ScreenshotDelayed).to_string(),
            ),
            screenshot_pin_clipboard_hotkey: Some(
                default_hotkey_for(HotkeyKind::ScreenshotPinClipboard).to_string(),
            ),
            screenshot: ScreenshotConfig::default(),
        }
    }
}

impl AppConfig {
    /// Parses JSON (including legacy `Shima/config.json`) and applies migrations:
    /// - Drops removed keys (`AirPods*`, `Plugins*`).
    /// - Maps legacy `AdaptiveLightSurface` when `SurfaceTheme` is absent.
    /// - Runs v1 -> v2 headphone lyric offset migration (`-200ms` once).
    /// - Seeds out-of-the-box default hotkeys once for configs saved before defaults existed.
    pub fn from_json_str(raw: &str) -> Result<Self, ConfigError> {
        let raw = raw.trim_start_matches('\u{FEFF}');
        let mut value: serde_json::Value = serde_json::from_str(raw)?;
        let has_surface_theme = value.get("SurfaceTheme").is_some();
        let has_hotkeys_initialized = value.get("HotkeysInitialized").is_some();
        let has_toggle_dnd_hotkey = value.get("ToggleDndHotkey").is_some();
        let has_screenshot_full_screen_hotkey = value.get("ScreenshotFullScreenHotkey").is_some();
        let has_screenshot_active_window_hotkey =
            value.get("ScreenshotActiveWindowHotkey").is_some();
        let legacy_adaptive = value
            .get("AdaptiveLightSurface")
            .and_then(serde_json::Value::as_bool);
        let old_cal_ver = value
            .get("LyricOffsetCalibrationVersion")
            .and_then(serde_json::Value::as_i64);
        let explicit_old_hp = value
            .get("LyricOffsetHeadphoneMs")
            .and_then(serde_json::Value::as_i64);

        if let Some(obj) = value.as_object_mut() {
            for key in ["LyricOffsetMs", "LyricOffsetHeadphoneMs"] {
                if let Some(v) = obj.get(key).and_then(serde_json::Value::as_i64) {
                    let clamped = v.clamp(
                        MIN_TRACK_LYRIC_OFFSET_MS as i64,
                        MAX_TRACK_LYRIC_OFFSET_MS as i64,
                    );
                    obj.insert(key.to_string(), serde_json::Value::from(clamped));
                }
            }
            for (key, min_v, max_v) in [
                (
                    "IslandOffsetXDip",
                    MIN_ISLAND_OFFSET_X_DIP as i64,
                    MAX_ISLAND_OFFSET_X_DIP as i64,
                ),
                (
                    "IslandOffsetYDip",
                    MIN_ISLAND_OFFSET_Y_DIP as i64,
                    MAX_ISLAND_OFFSET_Y_DIP as i64,
                ),
            ] {
                if let Some(v) = obj.get(key).and_then(serde_json::Value::as_i64) {
                    obj.insert(
                        key.to_string(),
                        serde_json::Value::from(v.clamp(min_v, max_v)),
                    );
                }
            }
            if let Some(v) = obj
                .get("SystemMonitorCapsuleIntervalMs")
                .and_then(serde_json::Value::as_i64)
            {
                let clamped = v.clamp(
                    MIN_SYSTEM_MONITOR_INTERVAL_MS as i64,
                    MAX_SYSTEM_MONITOR_INTERVAL_MS as i64,
                );
                obj.insert(
                    "SystemMonitorCapsuleIntervalMs".to_string(),
                    serde_json::Value::from(clamped),
                );
            }
        }

        let mut cfg: AppConfig = serde_json::from_value(value)?;

        if !has_surface_theme && let Some(adaptive) = legacy_adaptive {
            cfg.surface_theme = if adaptive {
                SurfaceThemeMode::Auto
            } else {
                SurfaceThemeMode::Dark
            };
        }

        if old_cal_ver.is_none_or(|v| v < CURRENT_LYRIC_OFFSET_CALIBRATION_VERSION as i64)
            && let Some(old_hp) = explicit_old_hp
        {
            cfg.lyric_offset_headphone_ms = old_hp
                .saturating_sub(LEGACY_DEFAULT_LYRIC_OFFSET_HEADPHONE_MS as i64)
                .clamp(
                    MIN_TRACK_LYRIC_OFFSET_MS as i64,
                    MAX_TRACK_LYRIC_OFFSET_MS as i64,
                ) as i32;
        }
        cfg.lyric_offset_calibration_version = CURRENT_LYRIC_OFFSET_CALIBRATION_VERSION;

        // Older DLAND builds serialized all hotkeys as `null` without `HotkeysInitialized`.
        // Seed the default bindings once so upgrading users get working shortcuts immediately,
        // while still honoring an explicit user clear once `HotkeysInitialized: true` is saved.
        let all_legacy_hotkeys_none = HotkeyKind::ALL.iter().all(|&k| {
            (k == HotkeyKind::ToggleDnd && !has_toggle_dnd_hotkey)
                || (k == HotkeyKind::ScreenshotFullScreen && !has_screenshot_full_screen_hotkey)
                || (k == HotkeyKind::ScreenshotActiveWindow && !has_screenshot_active_window_hotkey)
                || cfg.get_hotkey(k).is_none()
        });
        if !has_hotkeys_initialized && all_legacy_hotkeys_none {
            cfg.apply_default_hotkeys();
        }
        cfg.hotkeys_initialized = true;

        cfg.sanitize();
        Ok(cfg)
    }

    /// Restores all 10 global hotkeys to DLAND's out-of-the-box defaults.
    pub fn apply_default_hotkeys(&mut self) {
        for &kind in HotkeyKind::ALL {
            self.set_hotkey(
                kind,
                Some(crate::hotkey::default_hotkey_for(kind).to_string()),
            );
        }
        self.hotkeys_initialized = true;
    }

    pub fn sanitize(&mut self) {
        self.clipboard_custom_retention_minutes =
            self.clipboard_custom_retention_minutes.clamp(1, 43_200);
        self.files_custom_retention_minutes = self.files_custom_retention_minutes.clamp(1, 43_200);
        self.lyric_offset_ms = self
            .lyric_offset_ms
            .clamp(MIN_TRACK_LYRIC_OFFSET_MS, MAX_TRACK_LYRIC_OFFSET_MS);
        self.lyric_offset_headphone_ms = self
            .lyric_offset_headphone_ms
            .clamp(MIN_TRACK_LYRIC_OFFSET_MS, MAX_TRACK_LYRIC_OFFSET_MS);
        self.island_offset_x_dip = self
            .island_offset_x_dip
            .clamp(MIN_ISLAND_OFFSET_X_DIP, MAX_ISLAND_OFFSET_X_DIP);
        self.island_offset_y_dip = self
            .island_offset_y_dip
            .clamp(MIN_ISLAND_OFFSET_Y_DIP, MAX_ISLAND_OFFSET_Y_DIP);
        self.system_monitor_capsule_interval_ms = self.system_monitor_capsule_interval_ms.clamp(
            MIN_SYSTEM_MONITOR_INTERVAL_MS,
            MAX_SYSTEM_MONITOR_INTERVAL_MS,
        );
        self.latitude = self
            .latitude
            .filter(|v| v.is_finite() && (-90.0..=90.0).contains(v));
        self.longitude = self
            .longitude
            .filter(|v| v.is_finite() && (-180.0..=180.0).contains(v));
        self.weather_region = self.weather_region.take().and_then(|raw| {
            let cleaned: String = raw.chars().filter(|ch| !ch.is_control()).collect();
            let trimmed = cleaned.trim();
            (!trimmed.is_empty()).then(|| trimmed.to_string())
        });
        self.toolbar_order = sanitize_toolbar_ids(&self.toolbar_order);
        self.toolbar_hidden_items = sanitize_toolbar_ids(&self.toolbar_hidden_items);
        self.track_lyric_offsets_ms
            .retain(|k, v| !k.trim().is_empty() && !k.chars().any(char::is_control) && *v != 0);
        for v in self.track_lyric_offsets_ms.values_mut() {
            *v = (*v).clamp(MIN_TRACK_LYRIC_OFFSET_MS, MAX_TRACK_LYRIC_OFFSET_MS);
        }
        if self.track_lyric_offsets_ms.len() > MAX_TRACK_LYRIC_OFFSETS {
            let mut keys: Vec<String> = self.track_lyric_offsets_ms.keys().cloned().collect();
            keys.sort();
            for key in keys.into_iter().skip(MAX_TRACK_LYRIC_OFFSETS) {
                self.track_lyric_offsets_ms.remove(&key);
            }
        }
        self.agy_account_aliases
            .retain(|k, v| !k.trim().is_empty() && crate::agy::sanitize_alias(v).is_some());
        for v in self.agy_account_aliases.values_mut() {
            if let Some(clean) = crate::agy::sanitize_alias(v) {
                *v = clean;
            }
        }
        self.skipped_version = self
            .skipped_version
            .as_deref()
            .and_then(crate::updater::normalize_version_tag);
        self.screenshot.sanitize();
    }

    pub fn to_json_pretty(&self) -> Result<String, ConfigError> {
        Ok(serde_json::to_string_pretty(self)?)
    }

    /// Atomically persists config to disk via sibling temp file + sync + rename.
    pub fn save_atomic(&self, path: &Path) -> Result<(), ConfigError> {
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent)?;
        }
        let payload = self.to_json_pretty()?;
        let tmp_name = format!(
            ".{}.tmp",
            path.file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("config.json")
        );
        let tmp_path = path.with_file_name(tmp_name);
        {
            let mut file = fs::File::create(&tmp_path)?;
            file.write_all(payload.as_bytes())?;
            file.sync_all()?;
        }
        fs::rename(&tmp_path, path)?;
        Ok(())
    }

    pub fn is_provider_enabled(&self, id: &str, default_enabled: bool) -> bool {
        if id.is_empty() {
            return default_enabled;
        }
        self.providers.get(id).copied().unwrap_or(default_enabled)
    }

    pub fn get_hotkey(&self, kind: HotkeyKind) -> Option<&str> {
        match kind {
            HotkeyKind::Expand => self.expand_hotkey.as_deref(),
            HotkeyKind::Dot => self.dot_hotkey.as_deref(),
            HotkeyKind::Clipboard => self.clipboard_hotkey.as_deref(),
            HotkeyKind::Files => self.files_hotkey.as_deref(),
            HotkeyKind::Settings => self.settings_hotkey.as_deref(),
            HotkeyKind::Hide => self.hide_hotkey.as_deref(),
            HotkeyKind::ToggleDnd => self.toggle_dnd_hotkey.as_deref(),
            HotkeyKind::Screenshot => self.screenshot_hotkey.as_deref(),
            HotkeyKind::ScreenshotFullScreen => self.screenshot_full_screen_hotkey.as_deref(),
            HotkeyKind::ScreenshotActiveWindow => self.screenshot_active_window_hotkey.as_deref(),
            HotkeyKind::ScreenshotRepeatLast => self.screenshot_repeat_last_hotkey.as_deref(),
            HotkeyKind::ScreenshotDelayed => self.screenshot_delayed_hotkey.as_deref(),
            HotkeyKind::ScreenshotPinClipboard => self.screenshot_pin_clipboard_hotkey.as_deref(),
        }
    }

    pub fn set_hotkey(&mut self, kind: HotkeyKind, label: Option<String>) {
        let clean = label.and_then(|s| {
            let t = s.trim();
            if t.is_empty() {
                None
            } else {
                Some(t.to_string())
            }
        });
        match kind {
            HotkeyKind::Expand => self.expand_hotkey = clean,
            HotkeyKind::Dot => self.dot_hotkey = clean,
            HotkeyKind::Clipboard => self.clipboard_hotkey = clean,
            HotkeyKind::Files => self.files_hotkey = clean,
            HotkeyKind::Settings => self.settings_hotkey = clean,
            HotkeyKind::Hide => self.hide_hotkey = clean,
            HotkeyKind::ToggleDnd => self.toggle_dnd_hotkey = clean,
            HotkeyKind::Screenshot => self.screenshot_hotkey = clean,
            HotkeyKind::ScreenshotFullScreen => self.screenshot_full_screen_hotkey = clean,
            HotkeyKind::ScreenshotActiveWindow => self.screenshot_active_window_hotkey = clean,
            HotkeyKind::ScreenshotRepeatLast => self.screenshot_repeat_last_hotkey = clean,
            HotkeyKind::ScreenshotDelayed => self.screenshot_delayed_hotkey = clean,
            HotkeyKind::ScreenshotPinClipboard => self.screenshot_pin_clipboard_hotkey = clean,
        }
    }
}

/// Builds a stable per-track lyric offset key (`id:<sourceTrackId>` or `t:<title>|<artist>`).
pub fn build_track_lyric_offset_key(
    title: Option<&str>,
    artist: Option<&str>,
    source_track_id: Option<&str>,
) -> Option<String> {
    if let Some(id) = source_track_id.and_then(|s| normalize_key_part(s, 120)) {
        return Some(format!("id:{id}"));
    }
    let norm_title = title.and_then(|s| normalize_key_part(s, 110))?;
    match artist.and_then(|s| normalize_key_part(s, 70)) {
        Some(norm_artist) => Some(format!("t:{norm_title}|{norm_artist}")),
        None => Some(format!("t:{norm_title}")),
    }
}

fn normalize_key_part(raw: &str, max_len: usize) -> Option<String> {
    let mut out = String::new();
    let mut pending_space = false;
    for ch in raw.trim().chars() {
        if ch.is_control() {
            continue;
        }
        if ch.is_whitespace() {
            if !out.is_empty() {
                pending_space = true;
            }
            continue;
        }
        if pending_space {
            if out.chars().count() + 1 >= max_len {
                break;
            }
            out.push(' ');
            pending_space = false;
        }
        if out.chars().count() >= max_len {
            break;
        }
        for lower in ch.to_lowercase() {
            out.push(lower);
        }
    }
    let trimmed = out.trim();
    if trimmed.is_empty() {
        None
    } else {
        Some(trimmed.to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn migrates_legacy_shima_config_and_drops_airpods_and_plugins() {
        let legacy = r#"{
            "Language": "Zh",
            "AirPodsEnabled": true,
            "AirPodsEarDetection": true,
            "PluginsHotkey": "Ctrl+Alt+P",
            "AdaptiveLightSurface": false,
            "LyricOffsetHeadphoneMs": 260,
            "ToolbarOrder": ["media", "plugins", "clock"],
            "AgyAccountAliases": { "abc123": " Work ", "bad": "a@b.com" },
            "UnknownFutureEnum": "Alien",
            "FullscreenBehavior": "SuperFutureMode"
        }"#;

        let cfg = AppConfig::from_json_str(legacy).unwrap();
        assert_eq!(cfg.language, UiLanguage::Zh);
        assert_eq!(cfg.surface_theme, SurfaceThemeMode::Dark);
        assert_eq!(cfg.lyric_offset_headphone_ms, 60);
        assert_eq!(
            cfg.lyric_offset_calibration_version,
            CURRENT_LYRIC_OFFSET_CALIBRATION_VERSION
        );
        assert_eq!(cfg.toolbar_order, vec!["media", "clock"]);
        assert_eq!(
            cfg.agy_account_aliases.get("abc123").map(String::as_str),
            Some("Work")
        );
        assert!(!cfg.agy_account_aliases.contains_key("bad"));
        assert_eq!(cfg.fullscreen_behavior, FullscreenBehavior::AutoHide);

        let serialized = cfg.to_json_pretty().unwrap();
        assert!(!serialized.contains("AirPods"));
        assert!(!serialized.contains("PluginsHotkey"));
    }

    #[test]
    fn atomic_save_and_track_key_builder() {
        let dir = std::env::temp_dir().join(format!("dland_cfg_test_{}", std::process::id()));
        let path = dir.join("config.json");
        let mut cfg = AppConfig::default();
        cfg.set_hotkey(HotkeyKind::Screenshot, Some(" Alt+A ".into()));
        cfg.save_atomic(&path).unwrap();

        let reloaded = AppConfig::from_json_str(&fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(reloaded.get_hotkey(HotkeyKind::Screenshot), Some("Alt+A"));
        let _ = fs::remove_dir_all(&dir);

        assert_eq!(
            build_track_lyric_offset_key(Some("Song"), Some("Artist"), Some("NCM:123")),
            Some("id:ncm:123".into())
        );
        assert_eq!(
            build_track_lyric_offset_key(Some("  My   Song "), Some("Artist"), None),
            Some("t:my song|artist".into())
        );
    }

    #[test]
    fn handles_bom_null_collections_invalid_enums_and_sanitizes_limits() {
        assert_eq!(UiLanguage::default(), UiLanguage::Zh);
        let bom_json = "\u{FEFF}{\
            \"Language\": 123,\
            \"Providers\": null,\
            \"ToolbarOrder\": null,\
            \"ToolbarHiddenItems\": null,\
            \"AgyAccountAliases\": null,\
            \"HiddenAgyAccountKeys\": null,\
            \"TrackLyricOffsetsMs\": null,\
            \"LyricOffsetMs\": 9999,\
            \"LyricOffsetHeadphoneMs\": 999999999999,\
            \"Latitude\": 120.0,\
            \"Longitude\": -200.0,\
            \"Screenshot\": {\
                \"DefaultColorHex\": \"你好\",\
                \"DefaultStrokeWidth\": 999.0,\
                \"ToolStyles\": null\
            }\
        }";
        let mut cfg = AppConfig::from_json_str(bom_json).unwrap();
        assert_eq!(cfg.language, UiLanguage::Zh);
        assert_eq!(cfg.lyric_offset_ms, MAX_TRACK_LYRIC_OFFSET_MS);
        assert_eq!(cfg.lyric_offset_headphone_ms, MAX_TRACK_LYRIC_OFFSET_MS);
        assert_eq!(cfg.latitude, None);
        assert_eq!(cfg.longitude, None);
        assert_eq!(cfg.screenshot.default_color_hex, "#FA5151");
        assert_eq!(cfg.screenshot.default_stroke_width, 32.0);

        for i in 0..250 {
            cfg.track_lyric_offsets_ms.insert(format!("t:{i}"), 50);
        }
        cfg.sanitize();
        assert_eq!(cfg.track_lyric_offsets_ms.len(), MAX_TRACK_LYRIC_OFFSETS);
    }

    #[test]
    fn seeds_default_hotkeys_once_and_respects_explicit_clear() {
        // Legacy DLAND config saved when all hotkeys defaulted to null (no HotkeysInitialized key).
        let legacy_nulls = r#"{
            "Language": "Zh",
            "ScreenshotHotkey": null,
            "ExpandHotkey": null,
            "DotHotkey": null,
            "ClipboardHotkey": null,
            "FilesHotkey": null,
            "SettingsHotkey": null,
            "HideHotkey": null,
            "ScreenshotRepeatLastHotkey": null,
            "ScreenshotDelayedHotkey": null,
            "ScreenshotPinClipboardHotkey": null
        }"#;
        let migrated = AppConfig::from_json_str(legacy_nulls).unwrap();
        assert!(migrated.hotkeys_initialized);
        assert_eq!(migrated.get_hotkey(HotkeyKind::Screenshot), Some("Alt+A"));
        assert_eq!(
            migrated.get_hotkey(HotkeyKind::Expand),
            Some("Ctrl+Alt+Space")
        );

        // Once initialized, explicitly clearing all hotkeys persists cleanly across reloads.
        let mut cleared = migrated;
        for &kind in HotkeyKind::ALL {
            cleared.set_hotkey(kind, None);
        }
        let saved = cleared.to_json_pretty().unwrap();
        let reloaded = AppConfig::from_json_str(&saved).unwrap();
        assert!(reloaded.hotkeys_initialized);
        assert!(
            HotkeyKind::ALL
                .iter()
                .all(|&k| reloaded.get_hotkey(k).is_none())
        );
    }

    #[test]
    fn sanitizes_screenshot_save_dir_and_rejects_unsafe_paths() {
        // Valid local absolute Windows drive paths (including Unicode, spaces, forward slashes,
        // drive roots, and surrounding whitespace) survive sanitization.
        for (raw, expected) in [
            (r"D:\Screenshots\DLAND", r"D:\Screenshots\DLAND"),
            (
                r"  C:\Users\Alice\My Shots\截图  ",
                r"C:\Users\Alice\My Shots\截图",
            ),
            ("C:/Users/Public/DLAND", "C:/Users/Public/DLAND"),
            (r"E:\", r"E:\"),
        ] {
            let json = format!(
                r#"{{"Screenshot":{{"SaveDir":{}}}}}"#,
                serde_json::to_string(raw).unwrap()
            );
            let cfg = AppConfig::from_json_str(&json).unwrap();
            assert_eq!(
                cfg.screenshot.save_dir.as_deref(),
                Some(expected),
                "valid save_dir must be preserved: {raw}"
            );
        }

        // Unsafe paths must be cleared to None.
        for raw in [
            "",
            "   ",
            r"\\192.0.2.1\share\shots",
            "//192.0.2.1/share/shots",
            r"\\?\C:\shots",
            r"\\.\PhysicalDrive0",
            r#"C:\Users\Public\shots" /select,canary"#,
            "C:\\Users\\Public\\shots\nline",
            "C:\\Users\\Public\\shots\n",
            "C:\\Users\\Public\\shots\0nul",
            "../escaped_shots",
            r"C:\Users\Public\..\escaped",
            r"C:\Users\Public\.. \escaped",
            "C:relative",
            "relative/shots",
            "/unix/like/path",
            r"\root_relative",
            r"C:\Users\Public\shots<1>",
            r"C:\Users\Public\shots|pipe",
            r"C:\Users\Public\shots?q",
            r"C:\Users\Public\shots*star",
            r"C:\Users\Public\shots:ads",
        ] {
            let json = format!(
                r#"{{"Screenshot":{{"SaveDir":{}}}}}"#,
                serde_json::to_string(raw).unwrap()
            );
            let cfg = AppConfig::from_json_str(&json).unwrap();
            assert_eq!(
                cfg.screenshot.save_dir, None,
                "unsafe save_dir must be cleared: {raw:?}"
            );
        }
    }

    #[test]
    fn bluetooth_battery_enabled_defaults_true_and_round_trips() {
        let def = AppConfig::default();
        assert!(def.bluetooth_battery_enabled);

        let omitted = AppConfig::from_json_str("{}").unwrap();
        assert!(omitted.bluetooth_battery_enabled);

        let mut disabled = def.clone();
        disabled.bluetooth_battery_enabled = false;
        let json = disabled.to_json_pretty().unwrap();
        assert!(json.contains("\"BluetoothBatteryEnabled\": false"));
        let parsed = AppConfig::from_json_str(&json).unwrap();
        assert!(!parsed.bluetooth_battery_enabled);
    }

    #[test]
    fn anchor_offset_and_dnd_defaults_clamp_and_backward_compat() {
        let def = AppConfig::default();
        assert_eq!(def.island_anchor, IslandHorizontalAnchor::Center);
        assert_eq!(def.island_offset_x_dip, 0);
        assert_eq!(def.island_offset_y_dip, 0);
        assert!(!def.dnd_enabled);
        assert!(def.dnd_follow_focus_assist);
        assert_eq!(def.get_hotkey(HotkeyKind::ToggleDnd), Some("Ctrl+Alt+N"));

        // Older config JSON omitting new fields deserializes cleanly with defaults.
        let omitted = AppConfig::from_json_str(r#"{"Language":"En"}"#).unwrap();
        assert_eq!(omitted.island_anchor, IslandHorizontalAnchor::Center);
        assert_eq!(omitted.island_offset_x_dip, 0);
        assert_eq!(omitted.island_offset_y_dip, 0);
        assert!(!omitted.dnd_enabled);
        assert!(omitted.dnd_follow_focus_assist);
        assert_eq!(
            omitted.get_hotkey(HotkeyKind::ToggleDnd),
            Some("Ctrl+Alt+N")
        );

        // Extreme values and unknown enum variants are sanitized cleanly.
        let extreme = r#"{
            "IslandAnchor": "UnknownSide",
            "IslandOffsetXDip": -99999999999,
            "IslandOffsetYDip": 99999999999,
            "DndEnabled": true,
            "DndFollowFocusAssist": false,
            "ToggleDndHotkey": "Ctrl+Alt+M"
        }"#;
        let mut parsed = AppConfig::from_json_str(extreme).unwrap();
        assert_eq!(parsed.island_anchor, IslandHorizontalAnchor::Center);
        assert_eq!(parsed.island_offset_x_dip, MIN_ISLAND_OFFSET_X_DIP);
        assert_eq!(parsed.island_offset_y_dip, MAX_ISLAND_OFFSET_Y_DIP);
        assert!(parsed.dnd_enabled);
        assert!(!parsed.dnd_follow_focus_assist);
        assert_eq!(parsed.get_hotkey(HotkeyKind::ToggleDnd), Some("Ctrl+Alt+M"));

        parsed.island_anchor = IslandHorizontalAnchor::Right;
        parsed.island_offset_x_dip = 5000;
        parsed.island_offset_y_dip = -40;
        parsed.sanitize();
        assert_eq!(parsed.island_offset_x_dip, MAX_ISLAND_OFFSET_X_DIP);
        assert_eq!(parsed.island_offset_y_dip, MIN_ISLAND_OFFSET_Y_DIP);

        let serialized = parsed.to_json_pretty().unwrap();
        assert!(serialized.contains("\"IslandAnchor\": \"Right\""));
        let round = AppConfig::from_json_str(&serialized).unwrap();
        assert_eq!(round.island_anchor, IslandHorizontalAnchor::Right);
        assert_eq!(round.island_offset_x_dip, MAX_ISLAND_OFFSET_X_DIP);
        assert_eq!(round.island_offset_y_dip, MIN_ISLAND_OFFSET_Y_DIP);
        assert!(round.dnd_enabled);
        assert!(!round.dnd_follow_focus_assist);
    }

    #[test]
    fn system_monitor_defaults_clamp_and_backward_compat() {
        let def = AppConfig::default();
        assert!(!def.system_monitor_enabled);
        assert_eq!(
            def.system_monitor_capsule_metric,
            SystemMonitorCapsuleMetric::Off
        );
        assert_eq!(
            def.system_monitor_capsule_interval_ms,
            DEFAULT_SYSTEM_MONITOR_INTERVAL_MS
        );

        // Older config JSON omitting system monitor fields deserializes cleanly.
        let legacy = AppConfig::from_json_str(r#"{"Language":"Zh"}"#).unwrap();
        assert!(!legacy.system_monitor_enabled);
        assert_eq!(
            legacy.system_monitor_capsule_metric,
            SystemMonitorCapsuleMetric::Off
        );
        assert_eq!(
            legacy.system_monitor_capsule_interval_ms,
            DEFAULT_SYSTEM_MONITOR_INTERVAL_MS
        );

        // Extreme interval and enum variants sanitize cleanly.
        let raw = r#"{
            "SystemMonitorEnabled": true,
            "SystemMonitorCapsuleMetric": "network",
            "SystemMonitorCapsuleIntervalMs": 999999
        }"#;
        let mut parsed = AppConfig::from_json_str(raw).unwrap();
        assert!(parsed.system_monitor_enabled);
        assert_eq!(
            parsed.system_monitor_capsule_metric,
            SystemMonitorCapsuleMetric::Network
        );
        assert_eq!(
            parsed.system_monitor_capsule_interval_ms,
            MAX_SYSTEM_MONITOR_INTERVAL_MS
        );

        parsed.system_monitor_capsule_interval_ms = 250;
        parsed.sanitize();
        assert_eq!(
            parsed.system_monitor_capsule_interval_ms,
            MIN_SYSTEM_MONITOR_INTERVAL_MS
        );

        let unknown = AppConfig::from_json_str(
            r#"{"SystemMonitorCapsuleMetric":"Bogus","SystemMonitorCapsuleIntervalMs":-5}"#,
        )
        .unwrap();
        assert_eq!(
            unknown.system_monitor_capsule_metric,
            SystemMonitorCapsuleMetric::Off
        );
        assert_eq!(
            unknown.system_monitor_capsule_interval_ms,
            MIN_SYSTEM_MONITOR_INTERVAL_MS
        );

        let serialized = parsed.to_json_pretty().unwrap();
        assert!(serialized.contains("\"SystemMonitorEnabled\": true"));
        assert!(serialized.contains("\"SystemMonitorCapsuleMetric\": \"Network\""));
        let round = AppConfig::from_json_str(&serialized).unwrap();
        assert_eq!(round.system_monitor_enabled, parsed.system_monitor_enabled);
        assert_eq!(
            round.system_monitor_capsule_metric,
            SystemMonitorCapsuleMetric::Network
        );
        assert_eq!(
            round.system_monitor_capsule_interval_ms,
            MIN_SYSTEM_MONITOR_INTERVAL_MS
        );
    }

    #[test]
    fn sanitize_normalizes_weather_region_whitespace_and_control_chars() {
        let mut cfg = AppConfig::from_json_str(r#"{"WeatherRegion":"  \t上海\r\n  "}"#).unwrap();
        assert_eq!(cfg.weather_region.as_deref(), Some("上海"));

        cfg.weather_region = Some("   \t\n ".into());
        cfg.sanitize();
        assert_eq!(cfg.weather_region, None);

        let empty = AppConfig::from_json_str(r#"{"WeatherRegion":""}"#).unwrap();
        assert_eq!(empty.weather_region, None);

        let en = AppConfig::from_json_str(r#"{"WeatherRegion":"  New York  "}"#).unwrap();
        assert_eq!(en.weather_region.as_deref(), Some("New York"));
    }

    #[test]
    fn screenshot_auto_save_and_direct_capture_hotkeys_backward_compat() {
        let def = AppConfig::default();
        assert!(!def.screenshot.auto_save_on_finish);
        assert!(def.screenshot.auto_copy_on_finish);
        assert_eq!(
            def.get_hotkey(HotkeyKind::ScreenshotFullScreen),
            Some("Ctrl+Alt+Shift+F")
        );
        assert_eq!(
            def.get_hotkey(HotkeyKind::ScreenshotActiveWindow),
            Some("Ctrl+Alt+W")
        );
        assert_eq!(
            crate::i18n::hotkey_label(UiLanguage::Zh, HotkeyKind::ScreenshotFullScreen),
            "全屏截图"
        );
        assert_eq!(
            crate::i18n::hotkey_label(UiLanguage::En, HotkeyKind::ScreenshotActiveWindow),
            "Active Window Screenshot"
        );

        // Legacy JSON omitting AutoSaveOnFinish and new hotkey keys preserves backward compatibility.
        let legacy =
            AppConfig::from_json_str(r#"{"Screenshot":{"AutoCopyOnFinish":true}}"#).unwrap();
        assert!(!legacy.screenshot.auto_save_on_finish);
        assert!(legacy.screenshot.auto_copy_on_finish);
        assert_eq!(
            legacy.get_hotkey(HotkeyKind::ScreenshotFullScreen),
            Some("Ctrl+Alt+Shift+F")
        );
        assert_eq!(
            legacy.get_hotkey(HotkeyKind::ScreenshotActiveWindow),
            Some("Ctrl+Alt+W")
        );

        // Explicit AutoSaveOnFinish: true and custom hotkey overrides round-trip cleanly.
        let mut custom = def;
        custom.screenshot.auto_save_on_finish = true;
        custom.set_hotkey(
            HotkeyKind::ScreenshotFullScreen,
            Some("Ctrl+Shift+F9".to_string()),
        );
        custom.set_hotkey(HotkeyKind::ScreenshotActiveWindow, None);
        let json = custom.to_json_pretty().unwrap();
        assert!(json.contains("\"AutoSaveOnFinish\": true"));
        let round = AppConfig::from_json_str(&json).unwrap();
        assert!(round.screenshot.auto_save_on_finish);
        assert_eq!(
            round.get_hotkey(HotkeyKind::ScreenshotFullScreen),
            Some("Ctrl+Shift+F9")
        );
        assert_eq!(round.get_hotkey(HotkeyKind::ScreenshotActiveWindow), None);
    }
}
