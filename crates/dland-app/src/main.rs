#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

//! Entrypoint for **DLAND** — Rust-native Windows Dynamic Island & WeChat-grade Screenshot tool.

mod config_paths;
#[cfg(windows)]
mod drop_target;
mod io_worker;
mod island_controller;
#[cfg(windows)]
mod island_window;
mod poll_worker;

use dland_core::config::AppConfig;
use dland_core::scheduler::ActivityScheduler;
use dland_core::toolbar::DEFAULT_TOOLBAR_ORDER;
use dland_core::version::APP_VERSION;
use dland_providers::IslandProvider;
use dland_providers::clock::ClockProvider;

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();

    if args.iter().any(|a| a == "--version" || a == "-V") {
        attach_parent_console_if_windows();
        println!("DLAND {APP_VERSION}");
        return;
    }

    if args.iter().any(|a| a == "--selftest") {
        attach_parent_console_if_windows();
        run_selftest();
        return;
    }

    #[cfg(windows)]
    {
        run_windows_app();
    }

    #[cfg(not(windows))]
    {
        let _outcome = config_paths::default_config_paths()
            .map(|p| config_paths::load_config_with_migration(&p));
        eprintln!(
            "DLAND {APP_VERSION} (M4 classic modules, lazy WebView2 settings & screenshot suite ready). Run `--selftest` for diagnostics or build on Windows for the live DirectComposition island."
        );
    }
}

#[cfg(windows)]
fn attach_parent_console_if_windows() {
    use windows::Win32::System::Console::{ATTACH_PARENT_PROCESS, AttachConsole};
    unsafe {
        let _ = AttachConsole(ATTACH_PARENT_PROCESS);
    }
}

#[cfg(not(windows))]
fn attach_parent_console_if_windows() {}

#[cfg(windows)]
fn harden_dll_search_order() {
    use windows::Win32::System::LibraryLoader::{
        LOAD_LIBRARY_SEARCH_SYSTEM32, SetDefaultDllDirectories, SetDllDirectoryW,
    };
    use windows::core::w;

    unsafe {
        if SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32).is_err() {
            // Fallback for environments where SetDefaultDllDirectories is unavailable:
            // remove the current working directory from the default DLL search order.
            let _ = SetDllDirectoryW(w!(""));
        }
    }
}

#[cfg(windows)]
fn run_windows_app() {
    use dland_win32::single_instance::SingleInstanceGuard;
    use windows::Win32::System::Ole::{OleInitialize, OleUninitialize};

    harden_dll_search_order();

    let Ok(guard) = SingleInstanceGuard::acquire_or_signal(island_window::ISLAND_WINDOW_CLASS)
    else {
        return;
    };
    let Some(_guard) = guard else {
        // Primary instance was signaled to reveal itself.
        return;
    };

    let ole_ok = unsafe { OleInitialize(None) }.is_ok();

    let paths = config_paths::default_config_paths();
    let outcome = paths
        .as_ref()
        .map(config_paths::load_config_with_migration)
        .unwrap_or(config_paths::ConfigLoadOutcome {
            config: AppConfig::default(),
            migrated_from_shima: false,
            is_read_only: false,
        });
    let primary_path = paths.map(|p| p.primary);

    let _ = island_window::run(outcome.config, primary_path, outcome.is_read_only);

    if ole_ok {
        unsafe {
            OleUninitialize();
        }
    }
}

fn run_selftest() {
    let mut config = AppConfig::default();
    let mut clock = ClockProvider::new();
    clock.set_sample(12, 0, "Local");
    clock.start();

    let mut scheduler = ActivityScheduler::new();
    if let Some(act) = clock.peek() {
        scheduler.upsert(clock.id(), act, 0);
    }

    let json = config
        .to_json_pretty()
        .expect("default config should serialize");
    let round_tripped = AppConfig::from_json_str(&json).expect("config should round-trip");
    assert_eq!(round_tripped.screenshot.default_color_hex, "#FA5151");
    assert!(scheduler.peek_main().is_some());
    assert!(dland_win32::is_screenshot_overlay_process("DLAND.exe"));
    assert_eq!(dland_capture::tonemap_scrgb_to_srgb_u8(1.0, 80.0), 255);
    assert_eq!(
        dland_capture::tonemap_scrgb_to_srgb_u8(200.0 / 80.0, 200.0),
        255
    );
    assert!((dland_capture::f16_to_f32(0x3C00) - 1.0).abs() < 1e-6);
    let dib = dland_capture::export::build_dibv5_payload(1, 1, &[0, 0, 255, 255])
        .expect("DIBV5 build should succeed");
    assert_eq!(dib.len(), dland_capture::export::BITMAPV5HEADER_SIZE + 4);
    assert_eq!(
        dland_capture::export::decode_dib_to_bgra(&dib),
        Some((1, 1, vec![0, 0, 255, 255]))
    );
    let (bw, bh, _) = dland_capture::beautify::apply_beautify_frame(
        32,
        24,
        &vec![255u8; 32 * 24 * 4],
        &dland_capture::beautify::BeautifyOptions::default(),
    );
    assert!(bw > 32 && bh > 24);
    assert_eq!(
        dland_capture::pin::PinWindowState::default()
            .scaled_size_px(600, 8000)
            .1,
        4096
    );
    assert_eq!(
        dland_capture::pin::premultiply_bgra(&[200, 100, 50, 0]),
        vec![0, 0, 0, 0]
    );
    assert!(
        dland_capture::scrolling::ScrollStitcher::new(32, 32, vec![128u8; 32 * 32 * 4]).is_some()
    );
    assert!(dland_core::annotation::Rgba::from_hex("你好").is_none());
    assert_eq!(dland_core::agy::shorten_model_name("中文模型"), "中文模型");
    let bom_migrated =
        AppConfig::from_json_str("\u{FEFF}{\"AirPodsEnabled\":true,\"Providers\":null}")
            .expect("BOM legacy config should migrate");
    assert_eq!(bom_migrated.language, dland_core::config::UiLanguage::Zh);

    // M4 smoke checks: 1024-pt FFT, ShelfStore, Weather parser, Settings RPC.
    let fft_silence = dland_providers::media::compute_spectrum_bars_1024(
        &[0.0; dland_providers::media::FFT_SIZE],
        48_000,
    );
    assert!(fft_silence.iter().all(|&v| v < 0.01));
    let mut shelf = dland_providers::clipboard::ShelfStore::new();
    assert!(shelf.push_text("DLAND M4 selftest", 1_000));
    assert_eq!(shelf.clipboard.len(), 1);
    let weather_snap = dland_providers::weather::parse_open_meteo_json(
        r#"{"current":{"temperature_2m":23.0,"weather_code":0}}"#,
        "北京市海淀区",
        1_000,
    )
    .expect("open-meteo JSON should parse");
    assert_eq!(weather_snap.location_label, "海淀区");
    let rpc_snap =
        dland_settings::handle_rpc(r#"{"method":"getSnapshot"}"#, &mut config, APP_VERSION)
            .expect("settings RPC snapshot should succeed");
    assert!(rpc_snap.contains(APP_VERSION));
    assert!(dland_core::updater::is_newer_version(APP_VERSION, "99.0.0"));
    assert!(
        dland_core::updater::validate_release_api_url(
            dland_core::updater::GITHUB_LATEST_RELEASE_API_URL
        )
        .is_ok()
    );
    assert_eq!(
        dland_core::updater::Sha256::digest_hex(b""),
        "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
    );
    assert!(round_tripped.bluetooth_battery_enabled);
    let bt_devices = dland_providers::bluetooth_battery::normalize_bluetooth_devices(&[
        dland_providers::bluetooth_battery::RawBluetoothNode {
            container_id: Some("11111111-2222-3333-4444-555555555555".into()),
            instance_id: r"BTHENUM\DEV_AABBCCDDEEFF\8&1".into(),
            friendly_name: Some("Selftest Headphones Hands-Free AG".into()),
            class_of_device: Some(0x240404),
            is_connected: Some(true),
            is_present: true,
            is_started: true,
            battery_percent: Some(72),
            ..Default::default()
        },
    ]);
    assert_eq!(bt_devices.len(), 1);
    assert_eq!(bt_devices[0].name, "Selftest Headphones");
    assert_eq!(bt_devices[0].battery_percent, 72);
    let _palette = dland_render::ThemePalette::DARK;

    println!("DLAND {APP_VERSION} selftest OK");
    println!("  toolbar entries: {}", DEFAULT_TOOLBAR_ORDER.len());
    println!("  default language: {:?}", round_tripped.language);
    println!(
        "  settings shell bytes: {}",
        dland_settings::SETTINGS_HTML.len()
    );
}

#[cfg(test)]
mod tests {
    use std::fs;
    use std::path::Path;

    fn collect_rs_files(dir: &Path, out: &mut Vec<std::path::PathBuf>) {
        let entries = fs::read_dir(dir).expect("should read source directory");
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_dir() {
                collect_rs_files(&path, out);
            } else if path.extension().and_then(|e| e.to_str()) == Some("rs") {
                out.push(path);
            }
        }
    }

    #[test]
    fn no_unqualified_load_library_calls_in_crates() {
        let crates_dir = Path::new(env!("CARGO_MANIFEST_DIR"))
            .parent()
            .expect("dland-app should be inside crates/");
        let mut rs_files = Vec::new();
        collect_rs_files(crates_dir, &mut rs_files);
        assert!(
            !rs_files.is_empty(),
            "expected Rust source files under {}",
            crates_dir.display()
        );

        let forbidden = [concat!("LoadLibrary", "W"), concat!("LoadLibrary", "A")];
        let mut violations = Vec::new();

        for file in rs_files {
            let content = fs::read_to_string(&file).expect("should read Rust source file");
            for (line_idx, line) in content.lines().enumerate() {
                let code = line.split("//").next().unwrap_or("");
                for pat in forbidden {
                    if code.contains(pat) {
                        violations.push(format!("{}:{}: {}", file.display(), line_idx + 1, line));
                    }
                }
            }
        }

        assert!(
            violations.is_empty(),
            "Found unqualified LoadLibrary calls (use LoadLibraryExW with explicit LOAD_LIBRARY_SEARCH_* flags):\n{}",
            violations.join("\n")
        );
    }

    #[test]
    fn island_window_never_calls_blocking_backdrop_or_provider_polls_directly() {
        let island_window = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("src")
            .join("island_window.rs");
        let content = fs::read_to_string(&island_window)
            .expect("should read crates/dland-app/src/island_window.rs");
        let forbidden = [
            "BackdropSampler",
            "sample_luminance(",
            "sample_master_volume(",
            "list_audio_output_devices(",
            "sample_privacy_status(",
            "sample_connectivity(",
        ];
        let mut violations = Vec::new();
        for (line_idx, line) in content.lines().enumerate() {
            let code = line.split("//").next().unwrap_or("");
            for pat in forbidden {
                if code.contains(pat) {
                    violations.push(format!(
                        "island_window.rs:{}: {}",
                        line_idx + 1,
                        line.trim()
                    ));
                }
            }
        }
        assert!(
            violations.is_empty(),
            "Blocking backdrop/provider calls must run on BackgroundWorker instead of island_window.rs:\n{}",
            violations.join("\n")
        );
    }

    #[test]
    fn privacy_monitoring_is_decoupled_from_poll_worker_and_periodic_timers() {
        let src_dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("src");
        let poll_worker = fs::read_to_string(src_dir.join("poll_worker.rs"))
            .expect("should read crates/dland-app/src/poll_worker.rs");
        let island_window = fs::read_to_string(src_dir.join("island_window.rs"))
            .expect("should read crates/dland-app/src/island_window.rs");

        for (line_idx, line) in poll_worker.lines().enumerate() {
            let code = line.split("//").next().unwrap_or("");
            assert!(
                !code.contains("sample_privacy_status(") && !code.contains("poll_privacy"),
                "poll_worker.rs:{} must not poll privacy synchronously: {}",
                line_idx + 1,
                line.trim()
            );
        }

        for (line_idx, line) in island_window.lines().enumerate() {
            let code = line.split("//").next().unwrap_or("");
            assert!(
                !code.contains("poll_privacy"),
                "island_window.rs:{} must not dispatch periodic poll_privacy requests: {}",
                line_idx + 1,
                line.trim()
            );
        }
    }

    #[test]
    fn runtime_crates_use_canonical_app_version_instead_of_cargo_pkg_version() {
        let crates_dir = Path::new(env!("CARGO_MANIFEST_DIR"))
            .parent()
            .expect("dland-app should be inside crates/");
        let mut rs_files = Vec::new();
        collect_rs_files(crates_dir, &mut rs_files);

        let forbidden = concat!("CARGO_PKG_", "VERSION");
        let mut violations = Vec::new();
        for file in rs_files {
            // Allow build scripts and dland-core's canonical version module to read the Cargo package version.
            let norm = file.to_string_lossy().replace('\\', "/");
            if norm.ends_with("/build.rs") || norm.ends_with("/dland-core/src/version.rs") {
                continue;
            }
            let content = fs::read_to_string(&file).expect("should read Rust source file");
            for (line_idx, line) in content.lines().enumerate() {
                let code = line.split("//").next().unwrap_or("");
                if code.contains(forbidden) {
                    violations.push(format!("{}:{}: {}", file.display(), line_idx + 1, line));
                }
            }
        }

        assert!(
            violations.is_empty(),
            "Use dland_core::version::APP_VERSION instead of reading {forbidden} directly:\n{}",
            violations.join("\n")
        );
    }
}
