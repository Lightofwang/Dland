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
    use std::ffi::OsString;
    use std::sync::Mutex;
    use std::sync::atomic::{AtomicU64, Ordering};

    use super::*;

    static TEMP_COUNTER: AtomicU64 = AtomicU64::new(0);
    static ENV_LOCK: Mutex<()> = Mutex::new(());

    struct TempDir {
        path: PathBuf,
    }

    impl TempDir {
        fn new(label: &str) -> Self {
            let id = TEMP_COUNTER.fetch_add(1, Ordering::Relaxed);
            let path = std::env::temp_dir().join(format!(
                "dland_paths_test_{label}_{}_{id}",
                std::process::id()
            ));
            let _ = fs::remove_dir_all(&path);
            fs::create_dir_all(&path).unwrap();
            Self { path }
        }
    }

    impl Drop for TempDir {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.path);
        }
    }

    struct EnvVarGuard {
        key: &'static str,
        previous: Option<OsString>,
    }

    impl EnvVarGuard {
        fn set(key: &'static str, value: &Path) -> Self {
            let previous = std::env::var_os(key);
            // SAFETY: Callers hold `ENV_LOCK` for the full lifetime of every `EnvVarGuard`.
            unsafe {
                std::env::set_var(key, value);
            }
            Self { key, previous }
        }

        fn remove(key: &'static str) -> Self {
            let previous = std::env::var_os(key);
            // SAFETY: Callers hold `ENV_LOCK` for the full lifetime of every `EnvVarGuard`.
            unsafe {
                std::env::remove_var(key);
            }
            Self { key, previous }
        }
    }

    impl Drop for EnvVarGuard {
        fn drop(&mut self) {
            // SAFETY: Restoring under the same serialized `ENV_LOCK` scope.
            unsafe {
                match &self.previous {
                    Some(val) => std::env::set_var(self.key, val),
                    None => std::env::remove_var(self.key),
                }
            }
        }
    }

    #[test]
    fn resolves_primary_and_legacy_paths_and_migrates_without_mutating_shima() {
        let root = TempDir::new("migrate");
        let paths = resolve_config_paths(&root.path);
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

        // Valid primary config takes precedence over legacy Shima config.
        fs::create_dir_all(paths.primary.parent().unwrap()).unwrap();
        let primary_cfg = AppConfig {
            dot_mode: false,
            ..AppConfig::default()
        };
        fs::write(&paths.primary, primary_cfg.to_json_pretty().unwrap()).unwrap();
        let primary_ok = load_config_with_migration(&paths);
        assert!(!primary_ok.migrated_from_shima);
        assert!(!primary_ok.is_read_only);
        assert!(!primary_ok.config.dot_mode);

        // Corrupted primary config must flip is_read_only to protect user file from overwrite.
        fs::write(&paths.primary, "{broken json").unwrap();
        let corrupt = load_config_with_migration(&paths);
        assert!(corrupt.is_read_only);
        assert!(!corrupt.migrated_from_shima);
    }

    #[test]
    fn unreadable_primary_config_returns_read_only_default() {
        let root = TempDir::new("unreadable_primary");
        let paths = resolve_config_paths(&root.path);
        // Create primary path as a directory so `exists()` is true while `read_to_string` fails
        // deterministically on Linux (even as root) and Windows.
        fs::create_dir_all(&paths.primary).unwrap();

        let outcome = load_config_with_migration(&paths);
        assert!(outcome.is_read_only);
        assert!(!outcome.migrated_from_shima);
        assert_eq!(outcome.config.language, AppConfig::default().language);
    }

    #[test]
    fn corrupt_legacy_shima_config_falls_back_to_writable_defaults() {
        let root = TempDir::new("corrupt_legacy");
        let paths = resolve_config_paths(&root.path);
        fs::create_dir_all(paths.legacy_shima.parent().unwrap()).unwrap();
        fs::write(&paths.legacy_shima, "{not valid json").unwrap();

        let outcome = load_config_with_migration(&paths);
        assert!(!outcome.migrated_from_shima);
        assert!(!outcome.is_read_only);
        assert_eq!(outcome.config.language, AppConfig::default().language);
        assert!(!paths.primary.exists());
    }

    #[test]
    fn clean_first_run_returns_writable_defaults() {
        let root = TempDir::new("clean_first_run");
        let paths = resolve_config_paths(&root.path);

        let outcome = load_config_with_migration(&paths);
        assert!(!outcome.migrated_from_shima);
        assert!(!outcome.is_read_only);
        assert_eq!(outcome.config.language, AppConfig::default().language);
    }

    #[cfg(not(windows))]
    #[test]
    fn default_config_paths_respects_xdg_home_and_unset_env() {
        let _lock = ENV_LOCK.lock().unwrap();
        let xdg_dir = TempDir::new("xdg_env");
        let home_dir = TempDir::new("home_env");

        // 1. XDG_CONFIG_HOME takes precedence over HOME.
        {
            let _xdg = EnvVarGuard::set("XDG_CONFIG_HOME", &xdg_dir.path);
            let _home = EnvVarGuard::set("HOME", &home_dir.path);
            let paths = default_config_paths().expect("should resolve from XDG_CONFIG_HOME");
            assert_eq!(paths, resolve_config_paths(&xdg_dir.path));
        }

        // 2. Falls back to HOME/.config when XDG_CONFIG_HOME is unset.
        {
            let _xdg = EnvVarGuard::remove("XDG_CONFIG_HOME");
            let _home = EnvVarGuard::set("HOME", &home_dir.path);
            let paths = default_config_paths().expect("should resolve from HOME/.config");
            assert_eq!(paths, resolve_config_paths(&home_dir.path.join(".config")));
        }

        // 3. Returns None when both XDG_CONFIG_HOME and HOME are unset.
        {
            let _xdg = EnvVarGuard::remove("XDG_CONFIG_HOME");
            let _home = EnvVarGuard::remove("HOME");
            assert_eq!(default_config_paths(), None);
        }
    }

    #[cfg(windows)]
    #[test]
    fn default_config_paths_respects_appdata_env() {
        let _lock = ENV_LOCK.lock().unwrap();
        let appdata_dir = TempDir::new("appdata_env");

        {
            let _appdata = EnvVarGuard::set("APPDATA", &appdata_dir.path);
            let paths = default_config_paths().expect("should resolve from APPDATA");
            assert_eq!(paths, resolve_config_paths(&appdata_dir.path));
        }

        {
            let _appdata = EnvVarGuard::remove("APPDATA");
            assert_eq!(default_config_paths(), None);
        }
    }
}
