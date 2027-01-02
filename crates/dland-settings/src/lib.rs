//! Lazy-loaded WebView2 Settings host and typed JSON-RPC bridge for DLAND (Option B).
//!
//! Zero WebView2 RAM overhead while closed: the runtime environment and browser
//! window are only instantiated when the user opens Settings, and torn down on close.

use dland_core::config::AppConfig;
use dland_core::hotkey::HotkeyKind;
use dland_core::updater::{UpdateSnapshot, normalize_version_tag, validate_release_page_url};
use serde::{Deserialize, Serialize};
use thiserror::Error;

pub mod host_logic;
pub mod native_ui;

#[cfg(windows)]
pub mod webview2_host;

/// Embedded warm rice-paper settings UI shell loaded into WebView2 on demand.
pub const SETTINGS_HTML: &str = include_str!("../assets/settings.html");

const VERSION_CHIP_PLACEHOLDER: &str = r#"<span id="verLabel" class="ver-chip"></span>"#;

fn escape_html_text(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    for ch in input.chars() {
        match ch {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\'' => out.push_str("&#39;"),
            _ => out.push(ch),
        }
    }
    out
}

/// Renders [`SETTINGS_HTML`] with the initial version chip pre-populated from `app_version`,
/// avoiding any hardcoded version string in the static HTML asset or first-paint flicker.
pub fn render_settings_html(app_version: &str) -> String {
    let display = escape_html_text(&dland_core::version::format_display_version(app_version));
    SETTINGS_HTML.replacen(
        VERSION_CHIP_PLACEHOLDER,
        &format!(r#"<span id="verLabel" class="ver-chip">{display}</span>"#),
        1,
    )
}

fn is_about_blank_uri(uri: &str) -> bool {
    uri.eq_ignore_ascii_case("about:blank")
}

/// Returns `true` only for the embedded `about:blank` document loaded via `NavigateToString`.
pub fn is_allowed_settings_navigation_uri(uri: &str) -> bool {
    is_about_blank_uri(uri)
}

/// Returns `true` only when a WebView2 `WebMessageReceived` event originates from `about:blank`.
pub fn is_allowed_settings_rpc_source(source: &str) -> bool {
    is_about_blank_uri(source)
}

#[derive(Debug, Error)]
pub enum SettingsError {
    #[error("JSON-RPC error: {0}")]
    Json(#[from] serde_json::Error),
    #[error("invalid hotkey binding")]
    InvalidHotkey,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "method", content = "params", rename_all = "camelCase")]
pub enum SettingsRpcRequest {
    GetSnapshot,
    SaveConfig {
        config: Box<AppConfig>,
    },
    SetHotkey {
        kind: HotkeyKind,
        label: Option<String>,
    },
    SetHotkeyRecording {
        active: bool,
    },
    SetAutoStart {
        enabled: bool,
    },
    VerifyHotkey {
        kind: HotkeyKind,
    },
    ResetSection {
        section: String,
    },
    TriggerScreenshot,
    RefreshWeather,
    CheckForUpdates,
    StartUpdateDownload,
    CancelUpdateDownload,
    ApplyUpdate,
    SkipUpdateVersion {
        version: String,
    },
    OpenReleasePage {
        url: String,
    },
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "kind", content = "payload", rename_all = "camelCase")]
pub enum SettingsRpcResponse {
    Snapshot {
        config: Box<AppConfig>,
        app_version: String,
        #[serde(default)]
        autostart_enabled: bool,
        #[serde(default)]
        update_state: UpdateSnapshot,
    },
    UpdateState {
        state: UpdateSnapshot,
    },
    SelectTab {
        tab: String,
    },
    Ok,
    Error {
        message: String,
    },
}

/// Host-level side effect requested by a processed Settings RPC call.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SettingsSideEffect {
    ConfigChanged,
    HotkeysChanged,
    SuspendHotkeys(bool),
    SetAutoStart(bool),
    TriggerScreenshot,
    VerifyHotkey(HotkeyKind),
    RefreshWeather,
    CheckForUpdates,
    StartUpdateDownload,
    CancelUpdateDownload,
    ApplyUpdate,
    OpenReleasePage(String),
}

/// A committed settings update batch emitted by the Settings UI host.
#[derive(Debug, Clone)]
pub struct SettingsUpdate {
    pub config: AppConfig,
    pub autostart_enabled: bool,
    pub effects: Vec<SettingsSideEffect>,
}

fn validate_hotkey_opt(label: Option<&str>) -> Result<Option<String>, SettingsError> {
    let Some(text) = label else {
        return Ok(None);
    };
    if text.trim().is_empty() {
        return Ok(None);
    }
    dland_core::hotkey::HotkeyBinding::parse(text)
        .map(|b| Some(b.label))
        .ok_or(SettingsError::InvalidHotkey)
}

fn validate_and_canonicalize_hotkeys(cfg: &mut AppConfig) -> Result<(), SettingsError> {
    for &kind in HotkeyKind::ALL {
        let canonical = validate_hotkey_opt(cfg.get_hotkey(kind))?;
        cfg.set_hotkey(kind, canonical);
    }
    Ok(())
}

/// Handles a single JSON-RPC call and returns both the serialized JSON response and any host side effects.
pub fn handle_rpc_with_effects(
    raw_json: &str,
    config: &mut AppConfig,
    autostart_enabled: &mut bool,
    app_version: &str,
) -> Result<(String, Vec<SettingsSideEffect>), SettingsError> {
    handle_rpc_with_effects_and_update(
        raw_json,
        config,
        autostart_enabled,
        app_version,
        &UpdateSnapshot::Idle,
    )
}

/// Handles a single JSON-RPC call including the live [`UpdateSnapshot`] in `GetSnapshot` responses.
pub fn handle_rpc_with_effects_and_update(
    raw_json: &str,
    config: &mut AppConfig,
    autostart_enabled: &mut bool,
    app_version: &str,
    update_state: &UpdateSnapshot,
) -> Result<(String, Vec<SettingsSideEffect>), SettingsError> {
    let req: SettingsRpcRequest = serde_json::from_str(raw_json)?;
    let mut effects = Vec::new();
    let resp = match req {
        SettingsRpcRequest::GetSnapshot => SettingsRpcResponse::Snapshot {
            config: Box::new(config.clone()),
            app_version: app_version.to_string(),
            autostart_enabled: *autostart_enabled,
            update_state: update_state.clone(),
        },
        SettingsRpcRequest::SaveConfig { config: mut next } => {
            if let Err(err) = validate_and_canonicalize_hotkeys(&mut next) {
                return Ok((
                    serde_json::to_string(&SettingsRpcResponse::Error {
                        message: err.to_string(),
                    })?,
                    effects,
                ));
            }
            next.sanitize();
            let hotkeys_changed = HotkeyKind::ALL
                .iter()
                .any(|&k| config.get_hotkey(k) != next.get_hotkey(k));
            if config.weather_region != next.weather_region
                && config.latitude == next.latitude
                && config.longitude == next.longitude
            {
                next.latitude = None;
                next.longitude = None;
            }
            let weather_changed = next.weather_enabled
                && (!config.weather_enabled
                    || config.weather_region != next.weather_region
                    || config.latitude != next.latitude
                    || config.longitude != next.longitude);
            *config = *next;
            effects.push(SettingsSideEffect::ConfigChanged);
            if hotkeys_changed {
                effects.push(SettingsSideEffect::HotkeysChanged);
            }
            if weather_changed {
                effects.push(SettingsSideEffect::RefreshWeather);
            }
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::SetHotkey { kind, label } => {
            match validate_hotkey_opt(label.as_deref()) {
                Ok(canonical) => {
                    // Auto-unbind any other action holding the same combo so DLAND never conflicts with itself.
                    if let Some(ref target_label) = canonical {
                        for &other in HotkeyKind::ALL {
                            if other != kind
                                && config.get_hotkey(other) == Some(target_label.as_str())
                            {
                                config.set_hotkey(other, None);
                            }
                        }
                    }
                    config.set_hotkey(kind, canonical);
                    config.hotkeys_initialized = true;
                    effects.push(SettingsSideEffect::ConfigChanged);
                    effects.push(SettingsSideEffect::HotkeysChanged);
                    SettingsRpcResponse::Ok
                }
                Err(err) => SettingsRpcResponse::Error {
                    message: err.to_string(),
                },
            }
        }
        SettingsRpcRequest::SetHotkeyRecording { active } => {
            effects.push(SettingsSideEffect::SuspendHotkeys(active));
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::SetAutoStart { enabled } => {
            *autostart_enabled = enabled;
            effects.push(SettingsSideEffect::SetAutoStart(enabled));
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::VerifyHotkey { kind } => {
            effects.push(SettingsSideEffect::VerifyHotkey(kind));
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::ResetSection { section } => {
            let defaults = AppConfig::default();
            match section.trim().to_ascii_lowercase().as_str() {
                "appearance" => {
                    config.surface_theme = defaults.surface_theme;
                    config.island_scale = defaults.island_scale;
                    config.island_anchor = defaults.island_anchor;
                    config.island_offset_x_dip = defaults.island_offset_x_dip;
                    config.island_offset_y_dip = defaults.island_offset_y_dip;
                    config.dnd_enabled = defaults.dnd_enabled;
                    config.dnd_follow_focus_assist = defaults.dnd_follow_focus_assist;
                    config.dot_mode = defaults.dot_mode;
                    config.hover_auto_expand = defaults.hover_auto_expand;
                    config.bluetooth_battery_enabled = defaults.bluetooth_battery_enabled;
                    config.monitor_target = defaults.monitor_target;
                    config.target_monitor_device_name = defaults.target_monitor_device_name;
                    config.fullscreen_behavior = defaults.fullscreen_behavior;
                    config.toolbar_order = defaults.toolbar_order;
                    config.toolbar_hidden_items = defaults.toolbar_hidden_items;
                    effects.push(SettingsSideEffect::ConfigChanged);
                    SettingsRpcResponse::Ok
                }
                "screenshot" => {
                    config.screenshot = defaults.screenshot;
                    effects.push(SettingsSideEffect::ConfigChanged);
                    SettingsRpcResponse::Ok
                }
                "hotkeys" => {
                    config.apply_default_hotkeys();
                    effects.push(SettingsSideEffect::ConfigChanged);
                    effects.push(SettingsSideEffect::HotkeysChanged);
                    SettingsRpcResponse::Ok
                }
                "lyrics" => {
                    config.media_enabled = defaults.media_enabled;
                    config.pulse_enabled = defaults.pulse_enabled;
                    config.ignore_browser_media = defaults.ignore_browser_media;
                    config.lyrics_enabled = defaults.lyrics_enabled;
                    config.lyrics_use_amll_ttml = defaults.lyrics_use_amll_ttml;
                    config.lyrics_use_lrclib = defaults.lyrics_use_lrclib;
                    config.lyric_translation = defaults.lyric_translation;
                    config.lyric_offset_ms = defaults.lyric_offset_ms;
                    config.lyric_offset_headphone_ms = defaults.lyric_offset_headphone_ms;
                    config.lyric_auto_latency_enabled = defaults.lyric_auto_latency_enabled;
                    config.track_lyric_offsets_ms = defaults.track_lyric_offsets_ms;
                    effects.push(SettingsSideEffect::ConfigChanged);
                    SettingsRpcResponse::Ok
                }
                "weather" => {
                    config.weather_enabled = defaults.weather_enabled;
                    config.latitude = defaults.latitude;
                    config.longitude = defaults.longitude;
                    config.weather_region = defaults.weather_region;
                    effects.push(SettingsSideEffect::ConfigChanged);
                    SettingsRpcResponse::Ok
                }
                "shelf" => {
                    config.shelf_enabled = defaults.shelf_enabled;
                    config.clipboard_retention = defaults.clipboard_retention;
                    config.files_retention = defaults.files_retention;
                    config.clipboard_custom_retention_minutes =
                        defaults.clipboard_custom_retention_minutes;
                    config.files_custom_retention_minutes = defaults.files_custom_retention_minutes;
                    effects.push(SettingsSideEffect::ConfigChanged);
                    SettingsRpcResponse::Ok
                }
                "shelf_weather" => {
                    config.shelf_enabled = defaults.shelf_enabled;
                    config.clipboard_retention = defaults.clipboard_retention;
                    config.files_retention = defaults.files_retention;
                    config.clipboard_custom_retention_minutes =
                        defaults.clipboard_custom_retention_minutes;
                    config.files_custom_retention_minutes = defaults.files_custom_retention_minutes;
                    config.weather_enabled = defaults.weather_enabled;
                    config.latitude = defaults.latitude;
                    config.longitude = defaults.longitude;
                    config.weather_region = defaults.weather_region;
                    config.system_monitor_enabled = defaults.system_monitor_enabled;
                    config.system_monitor_capsule_metric = defaults.system_monitor_capsule_metric;
                    config.system_monitor_capsule_interval_ms =
                        defaults.system_monitor_capsule_interval_ms;
                    config.providers.remove("agy_quota");
                    config.agy_account_aliases.clear();
                    config.hidden_agy_account_keys.clear();
                    effects.push(SettingsSideEffect::ConfigChanged);
                    SettingsRpcResponse::Ok
                }
                "system_monitor" => {
                    config.system_monitor_enabled = defaults.system_monitor_enabled;
                    config.system_monitor_capsule_metric = defaults.system_monitor_capsule_metric;
                    config.system_monitor_capsule_interval_ms =
                        defaults.system_monitor_capsule_interval_ms;
                    effects.push(SettingsSideEffect::ConfigChanged);
                    SettingsRpcResponse::Ok
                }
                "agy" => {
                    config.providers.remove("agy_quota");
                    config.agy_account_aliases.clear();
                    config.hidden_agy_account_keys.clear();
                    effects.push(SettingsSideEffect::ConfigChanged);
                    SettingsRpcResponse::Ok
                }
                "all" => {
                    *config = defaults;
                    effects.push(SettingsSideEffect::ConfigChanged);
                    effects.push(SettingsSideEffect::HotkeysChanged);
                    SettingsRpcResponse::Ok
                }
                other => SettingsRpcResponse::Error {
                    message: format!("Unknown settings section: {other}"),
                },
            }
        }
        SettingsRpcRequest::TriggerScreenshot => {
            effects.push(SettingsSideEffect::TriggerScreenshot);
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::RefreshWeather => {
            effects.push(SettingsSideEffect::RefreshWeather);
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::CheckForUpdates => {
            effects.push(SettingsSideEffect::CheckForUpdates);
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::StartUpdateDownload => {
            effects.push(SettingsSideEffect::StartUpdateDownload);
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::CancelUpdateDownload => {
            effects.push(SettingsSideEffect::CancelUpdateDownload);
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::ApplyUpdate => {
            effects.push(SettingsSideEffect::ApplyUpdate);
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::SkipUpdateVersion { version } => {
            let Some(clean) = normalize_version_tag(&version) else {
                return Ok((
                    serde_json::to_string(&SettingsRpcResponse::Error {
                        message: format!("invalid version: {version}"),
                    })?,
                    effects,
                ));
            };
            config.skipped_version = Some(clean);
            effects.push(SettingsSideEffect::ConfigChanged);
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::OpenReleasePage { url } => {
            if validate_release_page_url(&url).is_err() {
                return Ok((
                    serde_json::to_string(&SettingsRpcResponse::Error {
                        message: "untrusted release URL".into(),
                    })?,
                    effects,
                ));
            }
            effects.push(SettingsSideEffect::OpenReleasePage(url));
            SettingsRpcResponse::Ok
        }
    };
    Ok((serde_json::to_string(&resp)?, effects))
}

/// Handles a single JSON-RPC call from the Settings WebView2 page against `config`.
pub fn handle_rpc(
    raw_json: &str,
    config: &mut AppConfig,
    app_version: &str,
) -> Result<String, SettingsError> {
    let mut autostart_dummy = false;
    let (resp, _) = handle_rpc_with_effects(raw_json, config, &mut autostart_dummy, app_version)?;
    Ok(resp)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rpc_round_trip_and_hotkey_validation() {
        let mut cfg = AppConfig::default();
        let snap = handle_rpc(
            r#"{"method":"getSnapshot"}"#,
            &mut cfg,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(snap.contains(dland_core::version::APP_VERSION));

        let bad = handle_rpc(
            r#"{"method":"setHotkey","params":{"kind":"Screenshot","label":"A"}}"#,
            &mut cfg,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(bad.contains("error"));

        let good = handle_rpc(
            r#"{"method":"setHotkey","params":{"kind":"Screenshot","label":"shift+alt+ctrl+a"}}"#,
            &mut cfg,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(good.contains("ok"));
        assert_eq!(
            cfg.get_hotkey(HotkeyKind::Screenshot),
            Some("Ctrl+Alt+Shift+A")
        );

        let mut bad_cfg = cfg.clone();
        bad_cfg.expand_hotkey = Some("Z".into());
        let save_bad_req = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(bad_cfg),
        })
        .unwrap();
        let save_bad_resp =
            handle_rpc(&save_bad_req, &mut cfg, dland_core::version::APP_VERSION).unwrap();
        assert!(save_bad_resp.contains("error"));
        assert_eq!(cfg.expand_hotkey.as_deref(), Some("Ctrl+Alt+Space"));

        // Assigning an existing combo (F1 -> Screenshot, then F1 -> Expand) auto-unbinds the old owner.
        assert!(
            handle_rpc(
                r#"{"method":"setHotkey","params":{"kind":"Screenshot","label":"F1"}}"#,
                &mut cfg,
                dland_core::version::APP_VERSION,
            )
            .unwrap()
            .contains("ok")
        );
        assert!(
            handle_rpc(
                r#"{"method":"setHotkey","params":{"kind":"Expand","label":"F1"}}"#,
                &mut cfg,
                dland_core::version::APP_VERSION,
            )
            .unwrap()
            .contains("ok")
        );
        assert_eq!(cfg.get_hotkey(HotkeyKind::Expand), Some("F1"));
        assert_eq!(cfg.get_hotkey(HotkeyKind::Screenshot), None);

        // Resetting hotkeys restores all defaults.
        assert!(
            handle_rpc(
                r#"{"method":"resetSection","params":{"section":"hotkeys"}}"#,
                &mut cfg,
                dland_core::version::APP_VERSION,
            )
            .unwrap()
            .contains("ok")
        );
        assert_eq!(cfg.get_hotkey(HotkeyKind::Screenshot), Some("Alt+A"));
        assert_eq!(cfg.get_hotkey(HotkeyKind::Expand), Some("Ctrl+Alt+Space"));

        // Recording toggle emits SuspendHotkeys(true/false).
        let mut auto = false;
        let (_, rec_on) = handle_rpc_with_effects(
            r#"{"method":"setHotkeyRecording","params":{"active":true}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert_eq!(rec_on, vec![SettingsSideEffect::SuspendHotkeys(true)]);

        cfg.dot_mode = true;
        cfg.island_anchor = dland_core::config::IslandHorizontalAnchor::Right;
        cfg.island_offset_x_dip = 120;
        cfg.island_offset_y_dip = 32;
        cfg.dnd_enabled = true;
        cfg.dnd_follow_focus_assist = false;
        cfg.weather_enabled = true;
        let reset_app = handle_rpc(
            r#"{"method":"resetSection","params":{"section":"appearance"}}"#,
            &mut cfg,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(reset_app.contains("ok"));
        assert!(!cfg.dot_mode);
        assert_eq!(
            cfg.island_anchor,
            dland_core::config::IslandHorizontalAnchor::Center
        );
        assert_eq!(cfg.island_offset_x_dip, 0);
        assert_eq!(cfg.island_offset_y_dip, 0);
        assert!(!cfg.dnd_enabled);
        assert!(cfg.dnd_follow_focus_assist);
        assert!(cfg.weather_enabled);

        let reset_bad = handle_rpc(
            r#"{"method":"resetSection","params":{"section":"nonexistent"}}"#,
            &mut cfg,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(reset_bad.contains("error"));
    }

    #[test]
    fn rpc_emits_autostart_verify_and_weather_side_effects() {
        let mut cfg = AppConfig::default();
        let mut auto = false;

        let (resp, fx) = handle_rpc_with_effects(
            r#"{"method":"setAutoStart","params":{"enabled":true}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp.contains("ok"));
        assert!(auto);
        assert_eq!(fx, vec![SettingsSideEffect::SetAutoStart(true)]);

        let (resp2, fx2) = handle_rpc_with_effects(
            r#"{"method":"verifyHotkey","params":{"kind":"Screenshot"}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp2.contains("ok"));
        assert_eq!(
            fx2,
            vec![SettingsSideEffect::VerifyHotkey(HotkeyKind::Screenshot)]
        );

        let (resp3, fx3) = handle_rpc_with_effects(
            r#"{"method":"refreshWeather"}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp3.contains("ok"));
        assert_eq!(fx3, vec![SettingsSideEffect::RefreshWeather]);
    }

    #[test]
    fn rpc_refreshes_weather_on_location_change_and_resets_shelf_weather() {
        let mut cfg = AppConfig::default();
        let mut auto = false;

        let mut next = cfg.clone();
        next.weather_enabled = true;
        next.weather_region = Some("Shanghai".into());
        let req = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(next),
        })
        .unwrap();
        let (_, fx) =
            handle_rpc_with_effects(&req, &mut cfg, &mut auto, dland_core::version::APP_VERSION)
                .unwrap();
        assert!(fx.contains(&SettingsSideEffect::RefreshWeather));

        // Changing weather_region while weather is already enabled must also trigger RefreshWeather
        // and clear stale coordinates so Open-Meteo geocoding resolves the new city.
        cfg.latitude = Some(31.23);
        cfg.longitude = Some(121.47);
        let mut next2 = cfg.clone();
        next2.weather_region = Some("Tokyo".into());
        let req2 = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(next2),
        })
        .unwrap();
        let (_, fx2) =
            handle_rpc_with_effects(&req2, &mut cfg, &mut auto, dland_core::version::APP_VERSION)
                .unwrap();
        assert!(fx2.contains(&SettingsSideEffect::RefreshWeather));
        assert!(cfg.latitude.is_none());
        assert!(cfg.longitude.is_none());

        // Resetting shelf_weather must reset BOTH shelf and weather fields.
        cfg.shelf_enabled = false;
        cfg.weather_enabled = true;
        cfg.weather_region = Some("Tokyo".into());
        let (resp, fx3) = handle_rpc_with_effects(
            r#"{"method":"resetSection","params":{"section":"shelf_weather"}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp.contains("ok"));
        assert!(fx3.contains(&SettingsSideEffect::ConfigChanged));
        assert!(cfg.shelf_enabled);
        assert!(!cfg.weather_enabled);
        assert!(cfg.weather_region.is_none());
    }

    #[test]
    fn rpc_agy_provider_toggle_alias_sanitization_and_reset() {
        let mut cfg = AppConfig::default();
        let mut auto = false;

        let mut next = cfg.clone();
        next.providers.insert("agy_quota".into(), true);
        next.agy_account_aliases
            .insert("deadbeef01234567".into(), "  Work\nAccount  ".into());
        next.hidden_agy_account_keys.push("0123456789abcdef".into());
        let req = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(next),
        })
        .unwrap();
        let (resp, fx) =
            handle_rpc_with_effects(&req, &mut cfg, &mut auto, dland_core::version::APP_VERSION)
                .unwrap();
        assert!(resp.contains("ok"));
        assert!(fx.contains(&SettingsSideEffect::ConfigChanged));
        assert_eq!(cfg.providers.get("agy_quota"), Some(&true));
        assert_eq!(
            cfg.agy_account_aliases
                .get("deadbeef01234567")
                .map(String::as_str),
            Some("WorkAc")
        );
        assert_eq!(cfg.hidden_agy_account_keys.len(), 1);

        let (resp2, fx2) = handle_rpc_with_effects(
            r#"{"method":"resetSection","params":{"section":"agy"}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp2.contains("ok"));
        assert!(fx2.contains(&SettingsSideEffect::ConfigChanged));
        assert!(!cfg.providers.contains_key("agy_quota"));
        assert!(cfg.agy_account_aliases.is_empty());
        assert!(cfg.hidden_agy_account_keys.is_empty());
    }

    #[test]
    fn rpc_save_config_sanitizes_screenshot_save_dir() {
        let mut cfg = AppConfig::default();

        // Valid local drive path survives SaveConfig (with whitespace trimmed).
        let mut valid_next = cfg.clone();
        valid_next.screenshot.save_dir = Some(r"  D:\Screenshots\DLAND 截图  ".into());
        let valid_req = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(valid_next),
        })
        .unwrap();
        let valid_resp =
            handle_rpc(&valid_req, &mut cfg, dland_core::version::APP_VERSION).unwrap();
        assert!(valid_resp.contains("ok"));
        assert_eq!(
            cfg.screenshot.save_dir.as_deref(),
            Some(r"D:\Screenshots\DLAND 截图")
        );

        // Unsafe save_dir values are cleared to None during SaveConfig.
        for raw in [
            r"\\192.0.2.1\share\shots",
            "//192.0.2.1/share/shots",
            r"\\?\C:\shots",
            r#"C:\Users\Public\shots" /select,canary"#,
            "C:\\Users\\Public\\shots\nline",
            "../escaped_shots",
            "C:relative",
        ] {
            let mut next = cfg.clone();
            next.screenshot.save_dir = Some(raw.to_string());
            let req = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
                config: Box::new(next),
            })
            .unwrap();
            let resp = handle_rpc(&req, &mut cfg, dland_core::version::APP_VERSION).unwrap();
            assert!(resp.contains("ok"));
            assert_eq!(
                cfg.screenshot.save_dir, None,
                "unsafe save_dir must be cleared via SaveConfig RPC: {raw}"
            );
        }
    }

    #[test]
    fn settings_webview_allowlist_accepts_only_about_blank() {
        for allowed in ["about:blank", "ABOUT:BLANK", "About:Blank"] {
            assert!(
                is_allowed_settings_navigation_uri(allowed),
                "expected navigation URI {allowed:?} to be allowed"
            );
            assert!(
                is_allowed_settings_rpc_source(allowed),
                "expected RPC source {allowed:?} to be allowed"
            );
        }

        for rejected in [
            "",
            " ",
            " about:blank",
            "about:blank ",
            "about:blank#hash",
            "about:blank?query=1",
            "about:srcdoc",
            "file:///C:/Users/test/evil.html",
            "http://example.com",
            "https://example.com",
            "https://about:blank",
            "javascript:alert(1)",
            "data:text/html,<h1>hi</h1>",
        ] {
            assert!(
                !is_allowed_settings_navigation_uri(rejected),
                "expected navigation URI {rejected:?} to be rejected"
            );
            assert!(
                !is_allowed_settings_rpc_source(rejected),
                "expected RPC source {rejected:?} to be rejected"
            );
        }
    }

    #[test]
    fn settings_html_defines_unified_focus_visible_tokens_and_rules() {
        assert!(SETTINGS_HTML.contains("--focus-ring: #05964b;"));
        assert!(SETTINGS_HTML.contains("--focus-ring: #34d399;"));
        assert!(SETTINGS_HTML.contains("--focus-ring-width: 2px;"));
        assert!(SETTINGS_HTML.contains("--focus-ring-offset: 2px;"));

        assert!(SETTINGS_HTML.contains(".nav button:focus-visible"));
        assert!(SETTINGS_HTML.contains(".switch input:focus-visible + .slider"));
        assert!(SETTINGS_HTML.contains("input[type=\"range\"]:focus-visible"));
        assert!(SETTINGS_HTML.contains(".btn:focus-visible"));
        assert!(SETTINGS_HTML.contains("select:focus-visible"));
        assert!(SETTINGS_HTML.contains("input[type=\"text\"]:focus-visible"));
        assert!(SETTINGS_HTML.contains("input[type=\"number\"]:focus-visible"));

        assert!(
            !SETTINGS_HTML.contains("outline: none"),
            "settings.html must not strip outlines with `outline: none` (breaks Forced Colors)"
        );
        assert!(SETTINGS_HTML.contains("outline: var(--focus-ring-width) solid transparent;"));
        assert!(SETTINGS_HTML.contains("scroll-padding-bottom:"));
    }

    #[test]
    fn settings_html_defines_wcag_control_border_tokens_and_rules() {
        fn parse_hex(hex: &str) -> (u8, u8, u8) {
            let s = hex.trim_start_matches('#');
            assert_eq!(s.len(), 6, "expected 6-digit hex color: {hex}");
            (
                u8::from_str_radix(&s[0..2], 16).unwrap(),
                u8::from_str_radix(&s[2..4], 16).unwrap(),
                u8::from_str_radix(&s[4..6], 16).unwrap(),
            )
        }
        fn rel_luminance(hex: &str) -> f64 {
            let (r, g, b) = parse_hex(hex);
            let lin = |c: u8| {
                let v = f64::from(c) / 255.0;
                if v <= 0.04045 {
                    v / 12.92
                } else {
                    ((v + 0.055) / 1.055).powf(2.4)
                }
            };
            0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b)
        }
        fn contrast_ratio(a: &str, b: &str) -> f64 {
            let la = rel_luminance(a);
            let lb = rel_luminance(b);
            let (hi, lo) = if la >= lb { (la, lb) } else { (lb, la) };
            (hi + 0.05) / (lo + 0.05)
        }

        let html = SETTINGS_HTML.replace("\r\n", "\n");

        // Light and dark opaque control border tokens.
        assert!(html.contains("--control-border: #827e76;"));
        assert!(html.contains("--control-border-hover: #5c5a55;"));
        assert!(html.contains("--control-border: #767684;"));
        assert!(html.contains("--control-border-hover: #9898a3;"));

        // Verify WCAG 2.2 SC 1.4.11 (>= 3.0:1) against adjacent surfaces in both themes.
        for (border, surfaces) in [
            ("#827e76", ["#ffffff", "#f6f4ef", "#f3f0ea", "#eeeae2"]),
            ("#5c5a55", ["#ffffff", "#f6f4ef", "#eae6de", "#eeeae2"]),
            ("#767684", ["#1f1f24", "#141416", "#292930", "#1b1b1f"]),
            ("#9898a3", ["#1f1f24", "#141416", "#32323b", "#1b1b1f"]),
        ] {
            for surface in surfaces {
                let ratio = contrast_ratio(border, surface);
                assert!(
                    ratio >= 3.0,
                    "border {border} vs surface {surface} contrast {ratio:.2}:1 < 3.0:1"
                );
            }
        }

        // Interactive form controls and buttons use the dedicated control border tokens.
        assert!(html.contains("border: 1px solid var(--control-border);"));
        assert_eq!(
            html.matches("border: 1px solid var(--control-border);")
                .count(),
            2
        );
        assert_eq!(
            html.matches("border-color: var(--control-border-hover);")
                .count(),
            2
        );

        // Disabled hover fallback and decorative dividers retain var(--line).
        assert!(html.contains(
            "select:disabled:hover,\n    input[type=\"text\"]:disabled:hover,\n    input[type=\"number\"]:disabled:hover {\n      background-color: var(--control-bg);\n      border-color: var(--line);\n    }"
        ));
        assert!(html.contains(
            ".card {\n      background: var(--card);\n      border: 1px solid var(--line);"
        ));
        assert!(html.contains("border-bottom: 1px solid var(--line);"));
    }

    #[test]
    fn settings_html_exposes_a11y_tabs_headings_live_regions_and_disabled_sync() {
        assert!(SETTINGS_HTML.contains(r#"<nav aria-label="设置分类">"#));
        assert!(SETTINGS_HTML.contains(r#"role="tablist" aria-orientation="vertical""#));
        assert_eq!(SETTINGS_HTML.matches(r#" role="tab" "#).count(), 6);
        assert_eq!(SETTINGS_HTML.matches(r#"role="tabpanel""#).count(), 6);
        for tab in [
            "appearance",
            "screenshot",
            "hotkeys",
            "lyrics",
            "shelf",
            "about",
        ] {
            assert!(
                SETTINGS_HTML.contains(&format!(r#"id="nav-tab-{tab}""#)),
                "missing tab id for {tab}"
            );
            assert!(
                SETTINGS_HTML.contains(&format!(r#"aria-controls="tab-{tab}""#)),
                "missing aria-controls for {tab}"
            );
            assert!(
                SETTINGS_HTML.contains(&format!(r#"aria-labelledby="nav-tab-{tab}""#)),
                "missing aria-labelledby for {tab}"
            );
        }

        // All 7 inline decorative SVGs (6 sidebar + 1 hotkey tip) must be hidden from AT.
        assert_eq!(SETTINGS_HTML.matches("<svg ").count(), 7);
        assert_eq!(
            SETTINGS_HTML.matches(r#"<svg aria-hidden="true""#).count(),
            7
        );

        // All 10 static section headers and the dynamic hotkey header use <h3>, never <div>.
        assert_eq!(
            SETTINGS_HTML.matches(r#"<h3 class="group-title">"#).count(),
            10
        );
        assert!(!SETTINGS_HTML.contains(r#"<div class="group-title">"#));
        assert!(SETTINGS_HTML.contains("document.createElement('h3')"));

        // Status and alert live regions.
        assert!(SETTINGS_HTML.contains(
            r#"<div id="toast" class="toast" role="status" aria-live="polite" aria-atomic="true"></div>"#
        ));
        assert!(SETTINGS_HTML.contains(
            r#"<div id="toastAlert" class="sr-only" role="alert" aria-live="assertive" aria-atomic="true"></div>"#
        ));
        assert!(SETTINGS_HTML.contains("showToast('错误：' + msg.payload.message, true);"));

        // Native disabled synchronization for dependent controls.
        assert!(SETTINGS_HTML.contains("ctrl.disabled = disabled;"));
    }

    #[test]
    fn settings_html_supports_transparent_border_baseline_and_forced_colors() {
        // Transparent border structural baseline for custom surfaces.
        assert!(SETTINGS_HTML.contains("border: 1px solid transparent;"));
        assert!(SETTINGS_HTML.contains("border: 1.5px solid transparent;"));
        assert!(SETTINGS_HTML.contains("border: 2px solid transparent;"));
        assert!(!SETTINGS_HTML.contains(".nav button {\n      border: none;"));

        // Minimal forced-colors media query with CSS system colors.
        assert!(SETTINGS_HTML.contains("@media (forced-colors: active)"));
        assert!(SETTINGS_HTML.contains("forced-color-adjust: none;"));
        assert!(SETTINGS_HTML.contains("background: SelectedItem;"));
        assert!(SETTINGS_HTML.contains("color: SelectedItemText;"));
        assert!(SETTINGS_HTML.contains("border-color: ButtonBorder;"));
        assert!(SETTINGS_HTML.contains("border: 2px solid Highlight;"));
        assert!(SETTINGS_HTML.contains("outline: 2px solid Highlight;"));
        assert!(SETTINGS_HTML.contains("color: GrayText;"));
        assert!(SETTINGS_HTML.contains("appearance: auto;"));
    }

    #[test]
    fn settings_html_defines_color_scheme_and_nav_active_contrast_tokens() {
        fn parse_hex(hex: &str) -> (u8, u8, u8) {
            let s = hex.trim_start_matches('#');
            assert_eq!(s.len(), 6, "expected 6-digit hex color: {hex}");
            (
                u8::from_str_radix(&s[0..2], 16).unwrap(),
                u8::from_str_radix(&s[2..4], 16).unwrap(),
                u8::from_str_radix(&s[4..6], 16).unwrap(),
            )
        }
        fn rel_luminance(hex: &str) -> f64 {
            let (r, g, b) = parse_hex(hex);
            let lin = |c: u8| {
                let v = f64::from(c) / 255.0;
                if v <= 0.04045 {
                    v / 12.92
                } else {
                    ((v + 0.055) / 1.055).powf(2.4)
                }
            };
            0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b)
        }
        fn contrast_ratio(a: &str, b: &str) -> f64 {
            let la = rel_luminance(a);
            let lb = rel_luminance(b);
            let (hi, lo) = if la >= lb { (la, lb) } else { (lb, la) };
            (hi + 0.05) / (lo + 0.05)
        }

        let html = SETTINGS_HTML.replace("\r\n", "\n");

        // Native color-scheme synchronization for both themes.
        assert!(html.contains(":root[data-theme=\"light\"] {\n      color-scheme: light;"));
        assert!(html.contains(":root[data-theme=\"dark\"] {\n      color-scheme: dark;"));

        // Semantic active nav border tokens and WCAG 1.4.11 (>= 3.0:1) contrast checks.
        assert!(html.contains("--nav-active-border: #827e76;"));
        assert!(html.contains("--nav-active-border: #767684;"));
        for (indicator, surfaces) in [
            ("#827e76", ["#eeeae2", "#ffffff"]),
            ("#057a3c", ["#eeeae2", "#ffffff"]),
            ("#767684", ["#1b1b1f", "#27272e"]),
            ("#10b981", ["#1b1b1f", "#27272e"]),
        ] {
            for surface in surfaces {
                let ratio = contrast_ratio(indicator, surface);
                assert!(
                    ratio >= 3.0,
                    "indicator {indicator} vs surface {surface} contrast {ratio:.2}:1 < 3.0:1"
                );
            }
        }

        // Active tab border, ::before accent indicator, and forced-colors mapping.
        assert!(html.contains(".nav button {\n      position: relative;"));
        assert!(html.contains("border-color: var(--nav-active-border);"));
        assert!(html.contains(".nav button.active::before {\n      content: \"\";"));
        assert!(html.contains("width: 3px;"));
        assert!(html.contains("background: var(--accent);"));
        assert!(html.contains(
            ".nav button.active::before {\n        background: SelectedItemText;\n      }"
        ));
    }

    #[test]
    fn rpc_reset_section_covers_screenshot_lyrics_weather_shelf_and_all() {
        use dland_core::config::{
            ClipboardRetentionMode, FilesRetentionMode, LyricTranslationMode, ScreenshotFormat,
        };

        let defaults = AppConfig::default();
        let mut auto = false;

        // 1. screenshot section resets only screenshot config
        let mut cfg = AppConfig::default();
        cfg.screenshot.format = ScreenshotFormat::WebP;
        cfg.screenshot.jpeg_quality = 72;
        cfg.screenshot.beautify_default = true;
        cfg.dot_mode = true;
        let (resp, fx) = handle_rpc_with_effects(
            r#"{"method":"resetSection","params":{"section":"screenshot"}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp.contains("ok"));
        assert_eq!(fx, vec![SettingsSideEffect::ConfigChanged]);
        assert_eq!(cfg.screenshot, defaults.screenshot);
        assert!(cfg.dot_mode, "unrelated field must not be reset");

        // 2. lyrics section resets only media/lyrics fields
        let mut cfg = AppConfig {
            media_enabled: false,
            pulse_enabled: false,
            ignore_browser_media: true,
            lyrics_enabled: true,
            lyrics_use_amll_ttml: false,
            lyrics_use_lrclib: false,
            lyric_translation: LyricTranslationMode::OriginalOnly,
            lyric_offset_ms: 250,
            lyric_offset_headphone_ms: -120,
            lyric_auto_latency_enabled: false,
            weather_enabled: true,
            ..AppConfig::default()
        };
        cfg.track_lyric_offsets_ms.insert("track-1".into(), 100);
        let (resp, fx) = handle_rpc_with_effects(
            r#"{"method":"resetSection","params":{"section":"lyrics"}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp.contains("ok"));
        assert_eq!(fx, vec![SettingsSideEffect::ConfigChanged]);
        assert_eq!(cfg.media_enabled, defaults.media_enabled);
        assert_eq!(cfg.pulse_enabled, defaults.pulse_enabled);
        assert_eq!(cfg.ignore_browser_media, defaults.ignore_browser_media);
        assert_eq!(cfg.lyrics_enabled, defaults.lyrics_enabled);
        assert_eq!(cfg.lyrics_use_amll_ttml, defaults.lyrics_use_amll_ttml);
        assert_eq!(cfg.lyrics_use_lrclib, defaults.lyrics_use_lrclib);
        assert_eq!(cfg.lyric_translation, defaults.lyric_translation);
        assert_eq!(cfg.lyric_offset_ms, defaults.lyric_offset_ms);
        assert_eq!(
            cfg.lyric_offset_headphone_ms,
            defaults.lyric_offset_headphone_ms
        );
        assert_eq!(
            cfg.lyric_auto_latency_enabled,
            defaults.lyric_auto_latency_enabled
        );
        assert_eq!(cfg.track_lyric_offsets_ms, defaults.track_lyric_offsets_ms);
        assert!(cfg.weather_enabled, "unrelated weather field must remain");

        // 3. weather section resets only weather fields
        let mut cfg = AppConfig {
            weather_enabled: true,
            latitude: Some(35.68),
            longitude: Some(139.76),
            weather_region: Some("Tokyo".into()),
            shelf_enabled: false,
            ..AppConfig::default()
        };
        let (resp, fx) = handle_rpc_with_effects(
            r#"{"method":"resetSection","params":{"section":"weather"}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp.contains("ok"));
        assert_eq!(fx, vec![SettingsSideEffect::ConfigChanged]);
        assert_eq!(cfg.weather_enabled, defaults.weather_enabled);
        assert_eq!(cfg.latitude, defaults.latitude);
        assert_eq!(cfg.longitude, defaults.longitude);
        assert_eq!(cfg.weather_region, defaults.weather_region);
        assert!(!cfg.shelf_enabled, "unrelated shelf field must remain");

        // 4. shelf section resets only shelf fields
        let mut cfg = AppConfig {
            shelf_enabled: false,
            clipboard_retention: ClipboardRetentionMode::Custom,
            files_retention: FilesRetentionMode::ClearOnExit,
            clipboard_custom_retention_minutes: 45,
            files_custom_retention_minutes: 90,
            weather_enabled: true,
            ..AppConfig::default()
        };
        let (resp, fx) = handle_rpc_with_effects(
            r#"{"method":"resetSection","params":{"section":"shelf"}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp.contains("ok"));
        assert_eq!(fx, vec![SettingsSideEffect::ConfigChanged]);
        assert_eq!(cfg.shelf_enabled, defaults.shelf_enabled);
        assert_eq!(cfg.clipboard_retention, defaults.clipboard_retention);
        assert_eq!(cfg.files_retention, defaults.files_retention);
        assert_eq!(
            cfg.clipboard_custom_retention_minutes,
            defaults.clipboard_custom_retention_minutes
        );
        assert_eq!(
            cfg.files_custom_retention_minutes,
            defaults.files_custom_retention_minutes
        );
        assert!(cfg.weather_enabled, "unrelated weather field must remain");

        // 5. all section resets entire config and emits ConfigChanged + HotkeysChanged
        let mut cfg = AppConfig {
            dot_mode: true,
            weather_enabled: true,
            shelf_enabled: false,
            ..AppConfig::default()
        };
        cfg.screenshot.format = ScreenshotFormat::Jpeg;
        cfg.set_hotkey(HotkeyKind::Screenshot, Some("F9".into()));
        let (resp, fx) = handle_rpc_with_effects(
            r#"{"method":"resetSection","params":{"section":"all"}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp.contains("ok"));
        assert_eq!(
            fx,
            vec![
                SettingsSideEffect::ConfigChanged,
                SettingsSideEffect::HotkeysChanged,
            ]
        );
        assert_eq!(cfg.dot_mode, defaults.dot_mode);
        assert_eq!(cfg.weather_enabled, defaults.weather_enabled);
        assert_eq!(cfg.shelf_enabled, defaults.shelf_enabled);
        assert_eq!(cfg.screenshot, defaults.screenshot);
        assert_eq!(
            cfg.get_hotkey(HotkeyKind::Screenshot),
            defaults.get_hotkey(HotkeyKind::Screenshot)
        );
    }

    #[test]
    fn rpc_trigger_screenshot_hotkey_unbinding_and_save_config_side_effects() {
        let mut cfg = AppConfig::default();
        let mut auto = false;

        // TriggerScreenshot emits TriggerScreenshot side effect
        let (resp, fx) = handle_rpc_with_effects(
            r#"{"method":"triggerScreenshot"}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp.contains("ok"));
        assert_eq!(fx, vec![SettingsSideEffect::TriggerScreenshot]);

        // Unbinding a hotkey with label: null clears the binding
        assert!(cfg.get_hotkey(HotkeyKind::Screenshot).is_some());
        let (resp_null, fx_null) = handle_rpc_with_effects(
            r#"{"method":"setHotkey","params":{"kind":"Screenshot","label":null}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp_null.contains("ok"));
        assert_eq!(cfg.get_hotkey(HotkeyKind::Screenshot), None);
        assert!(cfg.hotkeys_initialized);
        assert_eq!(
            fx_null,
            vec![
                SettingsSideEffect::ConfigChanged,
                SettingsSideEffect::HotkeysChanged,
            ]
        );

        // Unbinding a hotkey with blank/whitespace text clears the binding
        assert!(cfg.get_hotkey(HotkeyKind::Expand).is_some());
        let (resp_blank, fx_blank) = handle_rpc_with_effects(
            r#"{"method":"setHotkey","params":{"kind":"Expand","label":"   "}}"#,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp_blank.contains("ok"));
        assert_eq!(cfg.get_hotkey(HotkeyKind::Expand), None);
        assert_eq!(
            fx_blank,
            vec![
                SettingsSideEffect::ConfigChanged,
                SettingsSideEffect::HotkeysChanged,
            ]
        );

        // SaveConfig with unchanged hotkeys and disabled weather emits only ConfigChanged
        let mut next_no_hk = cfg.clone();
        next_no_hk.dot_mode = true;
        next_no_hk.weather_enabled = false;
        next_no_hk.weather_region = Some("Beijing".into());
        let req_no_hk = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(next_no_hk),
        })
        .unwrap();
        let (resp_no_hk, fx_no_hk) = handle_rpc_with_effects(
            &req_no_hk,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp_no_hk.contains("ok"));
        assert_eq!(fx_no_hk, vec![SettingsSideEffect::ConfigChanged]);

        // SaveConfig with changed hotkey emits ConfigChanged + HotkeysChanged (and still no RefreshWeather)
        let mut next_hk = cfg.clone();
        next_hk.set_hotkey(HotkeyKind::Screenshot, Some("alt+shift+s".into()));
        let req_hk = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(next_hk),
        })
        .unwrap();
        let (resp_hk, fx_hk) = handle_rpc_with_effects(
            &req_hk,
            &mut cfg,
            &mut auto,
            dland_core::version::APP_VERSION,
        )
        .unwrap();
        assert!(resp_hk.contains("ok"));
        assert_eq!(cfg.get_hotkey(HotkeyKind::Screenshot), Some("Alt+Shift+S"));
        assert_eq!(
            fx_hk,
            vec![
                SettingsSideEffect::ConfigChanged,
                SettingsSideEffect::HotkeysChanged,
            ]
        );
    }

    #[test]
    fn render_settings_html_injects_version_without_hardcoded_drift() {
        assert!(SETTINGS_HTML.contains(VERSION_CHIP_PLACEHOLDER));

        let rendered = render_settings_html("0.3.0");
        assert!(rendered.contains(r#"<span id="verLabel" class="ver-chip">v0.3.0</span>"#));

        let prerelease = render_settings_html("v0.4.0-rc.1");
        assert!(prerelease.contains(r#"<span id="verLabel" class="ver-chip">v0.4.0-rc.1</span>"#));

        let escaped = render_settings_html(r#"0.3.0<"&'>"#);
        assert!(escaped.contains(
            r#"<span id="verLabel" class="ver-chip">v0.3.0&lt;&quot;&amp;&#39;&gt;</span>"#
        ));
    }

    #[test]
    fn bluetooth_battery_setting_has_webview_and_native_parity_and_resets() {
        assert!(SETTINGS_HTML.contains(r#"id="cfg_BluetoothBatteryEnabled""#));
        assert!(SETTINGS_HTML.contains("BluetoothBatteryEnabled"));

        let mut cfg = AppConfig::default();
        let mut ui = native_ui::NativeUiState::new();
        let rows_zh = ui.build_tab_rows(&cfg, false, "0.3.0", native_ui::ModifierState::default());
        assert!(rows_zh.iter().any(|r| {
            r.action == Some(native_ui::NativeRowAction::ToggleBluetoothBattery)
                && r.title == "显示蓝牙设备电量"
        }));

        let cmds = ui.handle_action(
            native_ui::NativeRowAction::ToggleBluetoothBattery,
            &cfg,
            false,
        );
        let save_req = cmds
            .into_iter()
            .find_map(|c| match c {
                native_ui::NativeHostCommand::Rpc(SettingsRpcRequest::SaveConfig { config }) => {
                    Some(*config)
                }
                _ => None,
            })
            .expect("ToggleBluetoothBattery should emit SaveConfig");
        assert!(!save_req.bluetooth_battery_enabled);

        cfg.language = dland_core::config::UiLanguage::En;
        cfg.bluetooth_battery_enabled = false;
        let rows_en = ui.build_tab_rows(&cfg, false, "0.3.0", native_ui::ModifierState::default());
        assert!(rows_en.iter().any(|r| {
            r.action == Some(native_ui::NativeRowAction::ToggleBluetoothBattery)
                && r.title == "Show Bluetooth Battery"
                && r.value_pill.as_deref() == Some("Off")
        }));

        let mut auto = false;
        let reset_req = serde_json::to_string(&SettingsRpcRequest::ResetSection {
            section: "appearance".to_string(),
        })
        .unwrap();
        let (resp, _) = handle_rpc_with_effects(&reset_req, &mut cfg, &mut auto, "0.3.0").unwrap();
        assert!(resp.contains("ok"));
        assert!(cfg.bluetooth_battery_enabled);
    }

    #[test]
    fn system_monitor_settings_have_webview_and_native_parity_and_reset() {
        assert!(SETTINGS_HTML.contains(r#"id="cfg_SystemMonitorEnabled""#));
        assert!(SETTINGS_HTML.contains(r#"id="cfg_SystemMonitorCapsuleMetric""#));
        assert!(SETTINGS_HTML.contains(r#"id="cfg_SystemMonitorCapsuleIntervalMs""#));
        assert!(SETTINGS_HTML.contains("SystemMonitorEnabled"));
        assert!(SETTINGS_HTML.contains("SystemMonitorCapsuleMetric"));
        assert!(SETTINGS_HTML.contains("SystemMonitorCapsuleIntervalMs"));

        let mut cfg = AppConfig::default();
        let mut ui = native_ui::NativeUiState::new();
        ui.active_tab = native_ui::SettingsTab::ShelfWeather;
        let rows_zh = ui.build_tab_rows(&cfg, false, "0.3.0", native_ui::ModifierState::default());
        assert!(rows_zh.iter().any(|r| {
            r.action == Some(native_ui::NativeRowAction::ToggleSystemMonitorEnabled)
                && r.title == "启用系统资源监控"
        }));
        assert!(rows_zh.iter().any(|r| {
            r.action == Some(native_ui::NativeRowAction::CycleSystemMonitorCapsuleMetric)
        }));
        assert!(
            rows_zh.iter().any(|r| {
                r.action == Some(native_ui::NativeRowAction::CycleSystemMonitorInterval)
            })
        );

        // Toggle enable -> true
        let cmds = ui.handle_action(
            native_ui::NativeRowAction::ToggleSystemMonitorEnabled,
            &cfg,
            false,
        );
        let saved = cmds
            .into_iter()
            .find_map(|c| match c {
                native_ui::NativeHostCommand::Rpc(SettingsRpcRequest::SaveConfig { config }) => {
                    Some(*config)
                }
                _ => None,
            })
            .expect("ToggleSystemMonitorEnabled should emit SaveConfig");
        assert!(saved.system_monitor_enabled);
        cfg = saved;

        // Cycle capsule metric: Off -> Cpu -> Memory -> Network -> Off
        for expected in [
            dland_core::config::SystemMonitorCapsuleMetric::Cpu,
            dland_core::config::SystemMonitorCapsuleMetric::Memory,
            dland_core::config::SystemMonitorCapsuleMetric::Network,
            dland_core::config::SystemMonitorCapsuleMetric::Off,
        ] {
            let cmds = ui.handle_action(
                native_ui::NativeRowAction::CycleSystemMonitorCapsuleMetric,
                &cfg,
                false,
            );
            cfg = cmds
                .into_iter()
                .find_map(|c| match c {
                    native_ui::NativeHostCommand::Rpc(SettingsRpcRequest::SaveConfig {
                        config,
                    }) => Some(*config),
                    _ => None,
                })
                .expect("CycleSystemMonitorCapsuleMetric should emit SaveConfig");
            assert_eq!(cfg.system_monitor_capsule_metric, expected);
        }

        // Cycle interval: 1000 -> 1500 -> 2000 -> 1000
        for expected_ms in [1_500u32, 2_000, 1_000] {
            let cmds = ui.handle_action(
                native_ui::NativeRowAction::CycleSystemMonitorInterval,
                &cfg,
                false,
            );
            cfg = cmds
                .into_iter()
                .find_map(|c| match c {
                    native_ui::NativeHostCommand::Rpc(SettingsRpcRequest::SaveConfig {
                        config,
                    }) => Some(*config),
                    _ => None,
                })
                .expect("CycleSystemMonitorInterval should emit SaveConfig");
            assert_eq!(cfg.system_monitor_capsule_interval_ms, expected_ms);
        }

        // Reset section restores defaults
        cfg.system_monitor_enabled = true;
        cfg.system_monitor_capsule_metric = dland_core::config::SystemMonitorCapsuleMetric::Network;
        cfg.system_monitor_capsule_interval_ms = 2_000;
        let mut auto = false;
        let reset_req = serde_json::to_string(&SettingsRpcRequest::ResetSection {
            section: "system_monitor".to_string(),
        })
        .unwrap();
        let (resp, _) = handle_rpc_with_effects(&reset_req, &mut cfg, &mut auto, "0.3.0").unwrap();
        assert!(resp.contains("ok"));
        assert!(!cfg.system_monitor_enabled);
        assert_eq!(
            cfg.system_monitor_capsule_metric,
            dland_core::config::SystemMonitorCapsuleMetric::Off
        );
        assert_eq!(cfg.system_monitor_capsule_interval_ms, 1_000);
    }

    #[test]
    fn weather_city_setting_commits_on_enter_debounce_unload_and_clears_stale_coords() {
        let html = SETTINGS_HTML.replace("\r\n", "\n");
        assert!(html.contains("function normalizeWeatherRegionValue(raw)"));
        assert!(html.contains("function commitWeatherRegion(forceRefreshIfClean = false)"));
        assert!(html.contains("function scheduleWeatherRegionSave()"));
        assert!(html.contains("weatherRegionInput.addEventListener('keydown'"));
        assert!(html.contains("ev.key === 'Enter'"));
        assert!(html.contains("weatherRegionInput.addEventListener('compositionstart'"));
        assert!(html.contains("weatherRegionInput.addEventListener('compositionend'"));
        assert!(html.contains("weatherRegionInput.addEventListener('input'"));
        assert!(html.contains("weatherRegionInput.addEventListener('blur'"));
        assert!(html.contains("window.addEventListener('pagehide'"));
        assert!(html.contains("window.addEventListener('beforeunload'"));
        assert!(html.contains("currentCfg.Latitude = null;\n        currentCfg.Longitude = null;"));

        // RPC SaveConfig normalizes whitespace/control chars and emits RefreshWeather
        let mut cfg = AppConfig {
            weather_enabled: true,
            latitude: Some(39.9042),
            longitude: Some(116.4074),
            weather_region: Some("北京".into()),
            ..Default::default()
        };
        let mut autostart = false;

        let mut next = cfg.clone();
        next.weather_region = Some("  \t上海\r\n ".into());
        let req = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(next),
        })
        .unwrap();
        let (resp, fx) = handle_rpc_with_effects(&req, &mut cfg, &mut autostart, "0.3.0").unwrap();
        assert!(resp.contains("ok"));
        assert_eq!(cfg.weather_region.as_deref(), Some("上海"));
        assert_eq!(cfg.latitude, None);
        assert_eq!(cfg.longitude, None);
        assert!(fx.contains(&SettingsSideEffect::ConfigChanged));
        assert!(fx.contains(&SettingsSideEffect::RefreshWeather));

        // Clearing city to whitespace-only restores auto-IP (None) and refreshes weather
        let mut next_empty = cfg.clone();
        next_empty.weather_region = Some("   ".into());
        let req_empty = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(next_empty),
        })
        .unwrap();
        let (_, fx_empty) =
            handle_rpc_with_effects(&req_empty, &mut cfg, &mut autostart, "0.3.0").unwrap();
        assert_eq!(cfg.weather_region, None);
        assert!(fx_empty.contains(&SettingsSideEffect::RefreshWeather));

        // Native editor helper strips control characters as well
        let edited = host_logic::apply_region_editor_input(&cfg, " \r\n深圳\t ").unwrap();
        assert_eq!(edited.weather_region.as_deref(), Some("深圳"));
    }

    #[test]
    fn auto_save_and_direct_capture_hotkeys_have_webview_and_native_parity_and_reset() {
        let html = render_settings_html("0.3.0");
        for needle in [
            "id=\"shot_AutoSaveOnFinish\"",
            "AutoSaveOnFinish",
            "'ScreenshotFullScreen'",
            "'ScreenshotActiveWindow'",
            "'ScreenshotFullScreenHotkey'",
            "'ScreenshotActiveWindowHotkey'",
        ] {
            assert!(
                html.contains(needle),
                "settings.html missing parity token: {needle}"
            );
        }

        let mut cfg = AppConfig::default();
        assert!(!cfg.screenshot.auto_save_on_finish);

        let mut ui = native_ui::NativeUiState::new();
        ui.active_tab = native_ui::SettingsTab::Screenshot;
        let rows_zh = ui.build_tab_rows(&cfg, false, "0.3.0", native_ui::ModifierState::default());
        assert!(rows_zh.iter().any(|r| {
            r.action == Some(native_ui::NativeRowAction::ToggleShotAutoSave)
                && r.title == "完成后自动保存"
                && r.value_pill.as_deref() == Some("已关闭")
        }));

        let cmds = ui.handle_action(native_ui::NativeRowAction::ToggleShotAutoSave, &cfg, false);
        cfg = cmds
            .into_iter()
            .find_map(|c| match c {
                native_ui::NativeHostCommand::Rpc(SettingsRpcRequest::SaveConfig { config }) => {
                    Some(*config)
                }
                _ => None,
            })
            .expect("ToggleShotAutoSave should emit SaveConfig");
        assert!(cfg.screenshot.auto_save_on_finish);

        cfg.language = dland_core::config::UiLanguage::En;
        let rows_en = ui.build_tab_rows(&cfg, false, "0.3.0", native_ui::ModifierState::default());
        assert!(rows_en.iter().any(|r| {
            r.action == Some(native_ui::NativeRowAction::ToggleShotAutoSave)
                && r.title == "Auto-Save on Finish"
                && r.value_pill.as_deref() == Some("On")
        }));

        assert_eq!(
            native_ui::hotkey_kind_title(
                HotkeyKind::ScreenshotFullScreen,
                dland_core::config::UiLanguage::Zh
            ),
            "全屏截图"
        );
        assert_eq!(
            native_ui::hotkey_kind_title(
                HotkeyKind::ScreenshotFullScreen,
                dland_core::config::UiLanguage::En
            ),
            "Full Screen Screenshot"
        );
        assert_eq!(
            native_ui::hotkey_kind_title(
                HotkeyKind::ScreenshotActiveWindow,
                dland_core::config::UiLanguage::Zh
            ),
            "活动窗口截图"
        );
        assert_eq!(
            native_ui::hotkey_kind_title(
                HotkeyKind::ScreenshotActiveWindow,
                dland_core::config::UiLanguage::En
            ),
            "Active Window Screenshot"
        );

        let mut auto = false;
        let reset_req = serde_json::to_string(&SettingsRpcRequest::ResetSection {
            section: "screenshot".to_string(),
        })
        .unwrap();
        let (resp, _) = handle_rpc_with_effects(&reset_req, &mut cfg, &mut auto, "0.3.0").unwrap();
        assert!(resp.contains("ok"));
        assert!(!cfg.screenshot.auto_save_on_finish);
    }

    #[test]
    fn rpc_update_actions_and_webview_update_card_parity() {
        let mut cfg = AppConfig::default();
        let mut auto = false;
        let available = dland_core::updater::UpdateSnapshot::Available {
            version: "0.4.0".into(),
            release_notes: "- Auto updater\n- SHA-256 verification".into(),
            release_url: "https://github.com/Lightofwang/Dland/releases/tag/v0.4.0".into(),
            asset_name: "DLAND-0.4.0-win-x64-setup.exe".into(),
            asset_size: 2_400_000,
            install_kind: dland_core::updater::InstallKind::Installer,
            has_checksum: true,
        };

        // getSnapshot includes update_state
        let (snap_resp, fx) = handle_rpc_with_effects_and_update(
            r#"{"method":"getSnapshot"}"#,
            &mut cfg,
            &mut auto,
            "0.3.0",
            &available,
        )
        .unwrap();
        assert!(fx.is_empty());
        assert!(snap_resp.contains(r#""update_state""#));
        assert!(snap_resp.contains("0.4.0"));

        // checkForUpdates / startUpdateDownload / cancelUpdateDownload / applyUpdate
        let (_, fx) = handle_rpc_with_effects_and_update(
            r#"{"method":"checkForUpdates"}"#,
            &mut cfg,
            &mut auto,
            "0.3.0",
            &available,
        )
        .unwrap();
        assert_eq!(fx, vec![SettingsSideEffect::CheckForUpdates]);

        let (_, fx) = handle_rpc_with_effects_and_update(
            r#"{"method":"startUpdateDownload"}"#,
            &mut cfg,
            &mut auto,
            "0.3.0",
            &available,
        )
        .unwrap();
        assert_eq!(fx, vec![SettingsSideEffect::StartUpdateDownload]);

        let (_, fx) = handle_rpc_with_effects_and_update(
            r#"{"method":"cancelUpdateDownload"}"#,
            &mut cfg,
            &mut auto,
            "0.3.0",
            &available,
        )
        .unwrap();
        assert_eq!(fx, vec![SettingsSideEffect::CancelUpdateDownload]);

        let (_, fx) = handle_rpc_with_effects_and_update(
            r#"{"method":"applyUpdate"}"#,
            &mut cfg,
            &mut auto,
            "0.3.0",
            &available,
        )
        .unwrap();
        assert_eq!(fx, vec![SettingsSideEffect::ApplyUpdate]);

        // skipUpdateVersion normalizes and persists skipped_version
        let (skip_resp, fx) = handle_rpc_with_effects_and_update(
            r#"{"method":"skipUpdateVersion","params":{"version":"v0.4.0"}}"#,
            &mut cfg,
            &mut auto,
            "0.3.0",
            &available,
        )
        .unwrap();
        assert!(skip_resp.contains(r#""ok""#));
        assert_eq!(cfg.skipped_version.as_deref(), Some("0.4.0"));
        assert_eq!(fx, vec![SettingsSideEffect::ConfigChanged]);

        let (invalid_skip, fx) = handle_rpc_with_effects_and_update(
            r#"{"method":"skipUpdateVersion","params":{"version":"not-semver"}}"#,
            &mut cfg,
            &mut auto,
            "0.3.0",
            &available,
        )
        .unwrap();
        assert!(invalid_skip.contains(r#""kind":"error""#));
        assert!(fx.is_empty());

        // openReleasePage enforces official GitHub release page allowlist
        let (_, fx) = handle_rpc_with_effects_and_update(
            r#"{"method":"openReleasePage","params":{"url":"https://github.com/Lightofwang/Dland/releases/tag/v0.4.0"}}"#,
            &mut cfg,
            &mut auto,
            "0.3.0",
            &available,
        )
        .unwrap();
        assert_eq!(
            fx,
            vec![SettingsSideEffect::OpenReleasePage(
                "https://github.com/Lightofwang/Dland/releases/tag/v0.4.0".into()
            )]
        );

        let (evil_open, fx) = handle_rpc_with_effects_and_update(
            r#"{"method":"openReleasePage","params":{"url":"https://evil.example.com/phish"}}"#,
            &mut cfg,
            &mut auto,
            "0.3.0",
            &available,
        )
        .unwrap();
        assert!(evil_open.contains(r#""kind":"error""#));
        assert!(fx.is_empty());

        // WebView2 HTML includes update controls and message handlers
        for marker in [
            r#"id="cfg_AutoCheckUpdates""#,
            r#"id="btnCheckUpdate""#,
            r#"id="btnUpdateNow""#,
            r#"id="btnCancelUpdate""#,
            r#"id="btnSkipUpdate""#,
            r#"id="btnOpenReleases""#,
            "renderUpdateState",
            "msg.kind === 'updateState'",
            "msg.kind === 'selectTab'",
        ] {
            assert!(
                SETTINGS_HTML.contains(marker),
                "settings.html missing update UI marker: {marker}"
            );
        }
    }
}
