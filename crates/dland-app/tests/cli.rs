//! Integration tests for the compiled `DLAND` CLI binary.

use std::fs;
use std::path::PathBuf;
use std::process::Command;
use std::sync::atomic::{AtomicU64, Ordering};

const BIN_PATH: &str = env!("CARGO_BIN_EXE_DLAND");
const APP_VERSION: &str = dland_core::version::APP_VERSION;

static TEMP_COUNTER: AtomicU64 = AtomicU64::new(0);

struct TempDir {
    path: PathBuf,
}

impl TempDir {
    fn new(label: &str) -> Self {
        let id = TEMP_COUNTER.fetch_add(1, Ordering::Relaxed);
        let path = std::env::temp_dir().join(format!(
            "dland_cli_test_{label}_{}_{id}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).expect("should create isolated temp directory");
        Self { path }
    }
}

impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.path);
    }
}

fn isolated_command(temp: &TempDir) -> Command {
    let mut cmd = Command::new(BIN_PATH);
    cmd.env("XDG_CONFIG_HOME", &temp.path)
        .env("HOME", &temp.path)
        .env("APPDATA", &temp.path);
    cmd
}

#[test]
fn version_long_flag_prints_package_version() {
    let temp = TempDir::new("version_long");
    let output = isolated_command(&temp)
        .arg("--version")
        .output()
        .expect("DLAND --version should execute");

    assert!(output.status.success(), "expected exit 0 for --version");
    let stdout = String::from_utf8_lossy(&output.stdout);
    assert_eq!(stdout.trim(), format!("DLAND {APP_VERSION}"));
}

#[test]
fn version_short_flag_prints_package_version() {
    let temp = TempDir::new("version_short");
    let output = isolated_command(&temp)
        .arg("-V")
        .output()
        .expect("DLAND -V should execute");

    assert!(output.status.success(), "expected exit 0 for -V");
    let stdout = String::from_utf8_lossy(&output.stdout);
    assert_eq!(stdout.trim(), format!("DLAND {APP_VERSION}"));
}

#[test]
fn selftest_flag_succeeds_with_expected_diagnostics() {
    let temp = TempDir::new("selftest");
    let output = isolated_command(&temp)
        .arg("--selftest")
        .output()
        .expect("DLAND --selftest should execute");

    assert!(
        output.status.success(),
        "expected exit 0 for --selftest, stderr: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    let stdout = String::from_utf8_lossy(&output.stdout);
    assert!(
        stdout.contains(&format!("DLAND {APP_VERSION} selftest OK")),
        "missing selftest OK banner in stdout: {stdout}"
    );
    assert!(stdout.contains("toolbar entries:"));
    assert!(stdout.contains("default language:"));
    assert!(stdout.contains("settings shell bytes:"));
}

#[cfg(not(windows))]
#[test]
fn non_windows_default_startup_handles_clean_corrupt_legacy_and_unset_env() {
    // 1. Clean first-run with isolated XDG_CONFIG_HOME.
    let clean_dir = TempDir::new("clean_start");
    let clean_out = isolated_command(&clean_dir)
        .output()
        .expect("DLAND default execution should run on non-Windows");
    assert!(clean_out.status.success());
    let clean_err = String::from_utf8_lossy(&clean_out.stderr);
    assert!(
        clean_err.contains(&format!("DLAND {APP_VERSION}")),
        "expected version banner on stderr, got: {clean_err}"
    );
    assert!(clean_err.contains("--selftest"));
    assert!(
        !clean_dir.path.join("DLAND").join("config.json").exists(),
        "non-Windows startup must not write config.json"
    );

    // 2. Corrupt primary config must not crash or overwrite the file.
    let corrupt_dir = TempDir::new("corrupt_start");
    let primary_path = corrupt_dir.path.join("DLAND").join("config.json");
    fs::create_dir_all(primary_path.parent().unwrap()).unwrap();
    fs::write(&primary_path, "{corrupt json").unwrap();
    let corrupt_out = isolated_command(&corrupt_dir)
        .output()
        .expect("DLAND should tolerate corrupt config on non-Windows");
    assert!(corrupt_out.status.success());
    assert_eq!(
        fs::read_to_string(&primary_path).unwrap(),
        "{corrupt json",
        "corrupt config must remain untouched"
    );

    // 3. Legacy Shima config must be read without mutating disk.
    let legacy_dir = TempDir::new("legacy_start");
    let legacy_path = legacy_dir.path.join("Shima").join("config.json");
    fs::create_dir_all(legacy_path.parent().unwrap()).unwrap();
    let legacy_json = r#"{"Language":"En","DotMode":true}"#;
    fs::write(&legacy_path, legacy_json).unwrap();
    let legacy_out = isolated_command(&legacy_dir)
        .output()
        .expect("DLAND should handle legacy Shima config on non-Windows");
    assert!(legacy_out.status.success());
    assert!(!legacy_dir.path.join("DLAND").join("config.json").exists());
    assert_eq!(fs::read_to_string(&legacy_path).unwrap(), legacy_json);

    // 4. Unset XDG_CONFIG_HOME and HOME must exit cleanly.
    let unset_out = Command::new(BIN_PATH)
        .env_remove("XDG_CONFIG_HOME")
        .env_remove("HOME")
        .output()
        .expect("DLAND should handle unset config env vars on non-Windows");
    assert!(unset_out.status.success());
    let unset_err = String::from_utf8_lossy(&unset_out.stderr);
    assert!(unset_err.contains(&format!("DLAND {APP_VERSION}")));
}
