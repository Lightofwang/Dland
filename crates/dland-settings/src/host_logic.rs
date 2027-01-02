//! Pure cross-platform settings host logic shared by the Windows WebView2/D2D host.

use dland_core::config::{AppConfig, SurfaceThemeMode, UiLanguage};

use crate::{SettingsRpcResponse, SettingsSideEffect};

/// Resolves whether the Settings window should render in dark mode given the configured
/// [`SurfaceThemeMode`] and the current OS dark-mode preference.
pub fn resolve_settings_dark_mode_for(mode: SurfaceThemeMode, system_dark: bool) -> bool {
    match mode {
        SurfaceThemeMode::Dark => true,
        SurfaceThemeMode::Light => false,
        SurfaceThemeMode::Auto => system_dark,
    }
}

/// Applies a committed weather-region editor value to `config`.
///
/// Trims leading/trailing whitespace, converts empty text to `None`, and clears cached
/// `latitude`/`longitude` coordinates whenever `weather_region` changes. Returns `None`
/// if the normalized region matches the current value.
pub fn apply_region_editor_input(config: &AppConfig, raw_input: &str) -> Option<AppConfig> {
    let cleaned: String = raw_input.chars().filter(|ch| !ch.is_control()).collect();
    let trimmed = cleaned.trim();
    let clean = (!trimmed.is_empty()).then(|| trimmed.to_string());
    if config.weather_region == clean {
        return None;
    }
    let mut next = config.clone();
    next.weather_region = clean;
    next.latitude = None;
    next.longitude = None;
    Some(next)
}

/// Returns `true` when the emitted RPC side effects should display the "saved" toast.
/// Pure hotkey-suspension toggles and update-flow actions suppress the generic "saved" toast.
pub fn should_show_saved_toast(effects: &[SettingsSideEffect]) -> bool {
    effects.iter().any(|fx| {
        !matches!(
            fx,
            SettingsSideEffect::SuspendHotkeys(_)
                | SettingsSideEffect::CheckForUpdates
                | SettingsSideEffect::StartUpdateDownload
                | SettingsSideEffect::CancelUpdateDownload
                | SettingsSideEffect::ApplyUpdate
                | SettingsSideEffect::OpenReleasePage(_)
        )
    })
}

/// Returns the localized toast message shown after a settings change takes effect.
pub fn saved_toast_message(language: UiLanguage) -> &'static str {
    match language {
        UiLanguage::Zh => "已保存并实时生效",
        UiLanguage::En => "Saved & applied",
    }
}

/// Serializes an RPC error message into a [`SettingsRpcResponse::Error`] JSON payload,
/// falling back to a static error JSON string if serialization fails.
pub fn format_rpc_error_response(message: &str) -> String {
    serde_json::to_string(&SettingsRpcResponse::Error {
        message: message.to_string(),
    })
    .unwrap_or_else(|_| r#"{"kind":"error","payload":{"message":"rpc error"}}"#.into())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolve_settings_dark_mode_respects_mode_and_system_theme() {
        assert!(resolve_settings_dark_mode_for(
            SurfaceThemeMode::Dark,
            false
        ));
        assert!(resolve_settings_dark_mode_for(SurfaceThemeMode::Dark, true));
        assert!(!resolve_settings_dark_mode_for(
            SurfaceThemeMode::Light,
            true
        ));
        assert!(!resolve_settings_dark_mode_for(
            SurfaceThemeMode::Light,
            false
        ));
        assert!(resolve_settings_dark_mode_for(SurfaceThemeMode::Auto, true));
        assert!(!resolve_settings_dark_mode_for(
            SurfaceThemeMode::Auto,
            false
        ));
    }

    #[test]
    fn apply_region_editor_input_trims_clears_coords_and_detects_noops() {
        let cfg = AppConfig {
            weather_region: Some("Shanghai".into()),
            latitude: Some(31.23),
            longitude: Some(121.47),
            ..Default::default()
        };

        // Unchanged region after trimming produces None.
        assert!(apply_region_editor_input(&cfg, "  Shanghai  ").is_none());

        // Changing region trims whitespace and clears cached coordinates.
        let updated = apply_region_editor_input(&cfg, "  Tokyo \t ").unwrap();
        assert_eq!(updated.weather_region.as_deref(), Some("Tokyo"));
        assert_eq!(updated.latitude, None);
        assert_eq!(updated.longitude, None);

        // Clearing to empty / whitespace-only maps to None and clears cached coordinates.
        let cleared = apply_region_editor_input(&cfg, "   ").unwrap();
        assert_eq!(cleared.weather_region, None);
        assert_eq!(cleared.latitude, None);
        assert_eq!(cleared.longitude, None);

        // Submitting empty when already None is a no-op.
        assert!(apply_region_editor_input(&cleared, "").is_none());
        assert!(apply_region_editor_input(&cleared, "  ").is_none());
    }

    #[test]
    fn saved_toast_suppression_localization_and_error_json() {
        assert!(!should_show_saved_toast(&[]));
        assert!(!should_show_saved_toast(&[
            SettingsSideEffect::SuspendHotkeys(true)
        ]));
        assert!(!should_show_saved_toast(&[
            SettingsSideEffect::SuspendHotkeys(true),
            SettingsSideEffect::SuspendHotkeys(false),
        ]));
        assert!(should_show_saved_toast(&[
            SettingsSideEffect::SuspendHotkeys(true),
            SettingsSideEffect::ConfigChanged,
        ]));
        assert!(should_show_saved_toast(&[
            SettingsSideEffect::RefreshWeather
        ]));

        assert_eq!(saved_toast_message(UiLanguage::Zh), "已保存并实时生效");
        assert_eq!(saved_toast_message(UiLanguage::En), "Saved & applied");

        let json = format_rpc_error_response("invalid \"hotkey\"\nline");
        let parsed: SettingsRpcResponse = serde_json::from_str(&json).unwrap();
        match parsed {
            SettingsRpcResponse::Error { message } => {
                assert_eq!(message, "invalid \"hotkey\"\nline");
            }
            other => panic!("expected Error response, got {other:?}"),
        }
    }
}
