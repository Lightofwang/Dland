//! Lazy-loaded WebView2 Settings host and typed JSON-RPC bridge for DLAND (Option B).
//!
//! Zero WebView2 RAM overhead while closed: the runtime environment and browser
//! window are only instantiated when the user opens Settings, and torn down on close.

use dland_core::config::AppConfig;
use dland_core::hotkey::HotkeyKind;
use serde::{Deserialize, Serialize};
use thiserror::Error;

#[cfg(windows)]
pub mod webview2_host;

/// Embedded warm rice-paper settings UI shell loaded into WebView2 on demand.
pub const SETTINGS_HTML: &str = include_str!("../assets/settings.html");

#[derive(Debug, Error)]
pub enum SettingsError {
    #[error("JSON-RPC error: {0}")]
    Json(#[from] serde_json::Error),
    #[error("invalid hotkey binding")]
    InvalidHotkey,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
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
    ResetSection {
        section: String,
    },
    TriggerScreenshot,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "kind", content = "payload", rename_all = "camelCase")]
pub enum SettingsRpcResponse {
    Snapshot {
        config: Box<AppConfig>,
        app_version: String,
    },
    Ok,
    Error {
        message: String,
    },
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

/// Handles a single JSON-RPC call from the Settings WebView2 page against `config`.
pub fn handle_rpc(
    raw_json: &str,
    config: &mut AppConfig,
    app_version: &str,
) -> Result<String, SettingsError> {
    let req: SettingsRpcRequest = serde_json::from_str(raw_json)?;
    let resp = match req {
        SettingsRpcRequest::GetSnapshot => SettingsRpcResponse::Snapshot {
            config: Box::new(config.clone()),
            app_version: app_version.to_string(),
        },
        SettingsRpcRequest::SaveConfig { config: mut next } => {
            if let Err(err) = validate_and_canonicalize_hotkeys(&mut next) {
                return Ok(serde_json::to_string(&SettingsRpcResponse::Error {
                    message: err.to_string(),
                })?);
            }
            next.sanitize();
            *config = *next;
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::SetHotkey { kind, label } => {
            match validate_hotkey_opt(label.as_deref()) {
                Ok(canonical) => {
                    config.set_hotkey(kind, canonical);
                    SettingsRpcResponse::Ok
                }
                Err(err) => SettingsRpcResponse::Error {
                    message: err.to_string(),
                },
            }
        }
        SettingsRpcRequest::ResetSection { section } => {
            let defaults = AppConfig::default();
            match section.trim().to_ascii_lowercase().as_str() {
                "appearance" => {
                    config.surface_theme = defaults.surface_theme;
                    config.island_scale = defaults.island_scale;
                    config.dot_mode = defaults.dot_mode;
                    config.hover_auto_expand = defaults.hover_auto_expand;
                    config.monitor_target = defaults.monitor_target;
                    config.target_monitor_device_name = defaults.target_monitor_device_name;
                    config.fullscreen_behavior = defaults.fullscreen_behavior;
                    config.toolbar_order = defaults.toolbar_order;
                    config.toolbar_hidden_items = defaults.toolbar_hidden_items;
                    SettingsRpcResponse::Ok
                }
                "screenshot" => {
                    config.screenshot = defaults.screenshot;
                    SettingsRpcResponse::Ok
                }
                "hotkeys" => {
                    for &kind in HotkeyKind::ALL {
                        config.set_hotkey(kind, None);
                    }
                    SettingsRpcResponse::Ok
                }
                "lyrics" => {
                    config.lyrics_enabled = defaults.lyrics_enabled;
                    config.lyrics_use_amll_ttml = defaults.lyrics_use_amll_ttml;
                    config.lyrics_use_lrclib = defaults.lyrics_use_lrclib;
                    config.lyric_translation = defaults.lyric_translation;
                    config.lyric_offset_ms = defaults.lyric_offset_ms;
                    config.lyric_offset_headphone_ms = defaults.lyric_offset_headphone_ms;
                    config.lyric_auto_latency_enabled = defaults.lyric_auto_latency_enabled;
                    config.track_lyric_offsets_ms = defaults.track_lyric_offsets_ms;
                    SettingsRpcResponse::Ok
                }
                "weather" => {
                    config.weather_enabled = defaults.weather_enabled;
                    config.latitude = defaults.latitude;
                    config.longitude = defaults.longitude;
                    config.weather_region = defaults.weather_region;
                    SettingsRpcResponse::Ok
                }
                "shelf" => {
                    config.shelf_enabled = defaults.shelf_enabled;
                    config.clipboard_retention = defaults.clipboard_retention;
                    config.files_retention = defaults.files_retention;
                    config.clipboard_custom_retention_minutes =
                        defaults.clipboard_custom_retention_minutes;
                    config.files_custom_retention_minutes = defaults.files_custom_retention_minutes;
                    SettingsRpcResponse::Ok
                }
                "all" => {
                    *config = defaults;
                    SettingsRpcResponse::Ok
                }
                other => SettingsRpcResponse::Error {
                    message: format!("Unknown settings section: {other}"),
                },
            }
        }
        SettingsRpcRequest::TriggerScreenshot => SettingsRpcResponse::Ok,
    };
    Ok(serde_json::to_string(&resp)?)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rpc_round_trip_and_hotkey_validation() {
        let mut cfg = AppConfig::default();
        let snap = handle_rpc(r#"{"method":"getSnapshot"}"#, &mut cfg, "0.1.0").unwrap();
        assert!(snap.contains("0.1.0"));

        let bad = handle_rpc(
            r#"{"method":"setHotkey","params":{"kind":"Screenshot","label":"A"}}"#,
            &mut cfg,
            "0.1.0",
        )
        .unwrap();
        assert!(bad.contains("error"));

        let good = handle_rpc(
            r#"{"method":"setHotkey","params":{"kind":"Screenshot","label":"shift+alt+ctrl+a"}}"#,
            &mut cfg,
            "0.1.0",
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
        let save_bad_resp = handle_rpc(&save_bad_req, &mut cfg, "0.1.0").unwrap();
        assert!(save_bad_resp.contains("error"));
        assert_eq!(cfg.expand_hotkey, None);

        cfg.dot_mode = true;
        cfg.weather_enabled = true;
        let reset_app = handle_rpc(
            r#"{"method":"resetSection","params":{"section":"appearance"}}"#,
            &mut cfg,
            "0.1.0",
        )
        .unwrap();
        assert!(reset_app.contains("ok"));
        assert!(!cfg.dot_mode);
        assert!(cfg.weather_enabled);

        let reset_bad = handle_rpc(
            r#"{"method":"resetSection","params":{"section":"nonexistent"}}"#,
            &mut cfg,
            "0.1.0",
        )
        .unwrap();
        assert!(reset_bad.contains("error"));
    }
}
