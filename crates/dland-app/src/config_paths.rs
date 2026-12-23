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

/// Loads `DLAND/config.json`, falling back read-only to legacy `Shima/config.json` on first run.
pub fn load_config_with_migration(paths: &ConfigPaths) -> (AppConfig, bool) {
    if let Ok(raw) = fs::read_to_string(&paths.primary)
        && let Ok(cfg) = AppConfig::from_json_str(&raw)
    {
        return (cfg, false);
    }

    if let Ok(raw) = fs::read_to_string(&paths.legacy_shima)
        && let Ok(cfg) = AppConfig::from_json_str(&raw)
    {
        return (cfg, true);
    }

    (AppConfig::default(), false)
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

        let (cfg, migrated) = load_config_with_migration(&paths);
        assert!(migrated);
        assert!(cfg.dot_mode);
        assert!(!paths.primary.exists(), "load should not mutate disk");
        assert_eq!(
            fs::read_to_string(&paths.legacy_shima).unwrap(),
            legacy_json
        );

        let _ = fs::remove_dir_all(&root);
    }
}
