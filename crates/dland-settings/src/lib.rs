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
            next.sanitize();
            *config = *next;
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::SetHotkey { kind, label } => {
            if let Some(text) = label.as_deref()
                && !text.trim().is_empty()
                && dland_core::hotkey::HotkeyBinding::parse(text).is_none()
            {
                return Ok(serde_json::to_string(&SettingsRpcResponse::Error {
                    message: "Invalid or unsafe hotkey binding".to_string(),
                })?);
            }
            config.set_hotkey(kind, label);
            SettingsRpcResponse::Ok
        }
        SettingsRpcRequest::ResetSection { .. } | SettingsRpcRequest::TriggerScreenshot => {
            SettingsRpcResponse::Ok
        }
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
            r#"{"method":"setHotkey","params":{"kind":"Screenshot","label":"Alt+A"}}"#,
            &mut cfg,
            "0.1.0",
        )
        .unwrap();
        assert!(good.contains("ok"));
        assert_eq!(cfg.get_hotkey(HotkeyKind::Screenshot), Some("Alt+A"));
    }
}
