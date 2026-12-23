//! Config file path resolution with read-only first-run import from legacy `Shima/config.json`.

use std::fs;
use std::path::{Path, PathBuf};

use dland_core::config::AppConfig;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ConfigPaths {
    pub primary: PathBuf,
    pub legacy_shima: PathBuf,
}

pub fn resolve_config_paths(appdata: &Path) -> ConfigPaths {
    ConfigPaths {
        primary: appdata.join("DLAND").join("config.json"),
        legacy_shima: appdata.join("Shima").join("config.json"),
    }
}

pub fn default_config_paths() -> Option<ConfigPaths> {
    #[cfg(windows)]
    {
        std::env::var_os("APPDATA").map(|dir| resolve_config_paths(Path::new(&dir)))
    }
    #[cfg(not(windows))]
    {
        std::env::var_os("XDG_CONFIG_HOME")
            .map(PathBuf::from)
            .or_else(|| std::env::var_os("HOME").map(|h| PathBuf::from(h).join(".config")))
            .map(|dir| resolve_config_paths(&dir))
    }
}

#[derive(Debug, Clone)]
pub struct ConfigLoadOutcome {
    #[cfg_attr(not(windows), allow(dead_code))]
    pub config: AppConfig,
    #[allow(dead_code)]
    pub migrated_from_shima: bool,
    #[cfg_attr(not(windows), allow(dead_code))]
    pub is_read_only: bool,
}

/// Loads `DLAND/config.json`, falling back read-only to legacy `Shima/config.json` on first run.
/// If `DLAND/config.json` exists but fails to read or parse, marks `is_read_only = true` so
/// subsequent runtime toggles never overwrite the user's damaged or locked config file.
pub fn load_config_with_migration(paths: &ConfigPaths) -> ConfigLoadOutcome {
    if paths.primary.exists() {
        return match fs::read_to_string(&paths.primary) {
            Ok(raw) => match AppConfig::from_json_str(&raw) {
                Ok(cfg) => ConfigLoadOutcome {
                    config: cfg,
                    migrated_from_shima: false,
                    is_read_only: false,
                },
                Err(_) => ConfigLoadOutcome {
                    config: AppConfig::default(),
                    migrated_from_shima: false,
                    is_read_only: true,
                },
            },
            Err(_) => ConfigLoadOutcome {
                config: AppConfig::default(),
                migrated_from_shima: false,
                is_read_only: true,
            },
        };
    }

    if let Ok(raw) = fs::read_to_string(&paths.legacy_shima)
        && let Ok(cfg) = AppConfig::from_json_str(&raw)
    {
        return ConfigLoadOutcome {
            config: cfg,
            migrated_from_shima: true,
            is_read_only: false,
        };
    }

    ConfigLoadOutcome {
        config: AppConfig::default(),
        migrated_from_shima: false,
        is_read_only: false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolves_primary_and_legacy_paths_and_migrates_without_mutating_shima() {
        let root = std::env::temp_dir().join(format!("dland_paths_test_{}", std::process::id()));
        let paths = resolve_config_paths(&root);
        assert!(
            paths
                .primary
                .ends_with(Path::new("DLAND").join("config.json"))
        );
        assert!(
            paths
                .legacy_shima
                .ends_with(Path::new("Shima").join("config.json"))
        );

        fs::create_dir_all(paths.legacy_shima.parent().unwrap()).unwrap();
        let legacy_json = r#"{"Language":"En","AirPodsEnabled":true,"DotMode":true}"#;
        fs::write(&paths.legacy_shima, legacy_json).unwrap();

        let outcome = load_config_with_migration(&paths);
        assert!(outcome.migrated_from_shima);
        assert!(!outcome.is_read_only);
        assert!(outcome.config.dot_mode);
        assert!(!paths.primary.exists(), "load should not mutate disk");
        assert_eq!(
            fs::read_to_string(&paths.legacy_shima).unwrap(),
            legacy_json
        );

        // Corrupted primary config must flip is_read_only to protect user file from overwrite.
        fs::create_dir_all(paths.primary.parent().unwrap()).unwrap();
        fs::write(&paths.primary, "{broken json").unwrap();
        let corrupt = load_config_with_migration(&paths);
        assert!(corrupt.is_read_only);
        assert!(!corrupt.migrated_from_shima);

        let _ = fs::remove_dir_all(&root);
    }
}
