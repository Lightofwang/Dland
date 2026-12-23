#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

//! Entrypoint for **DLAND** — Rust-native Windows Dynamic Island & WeChat-grade Screenshot tool.

mod config_paths;
#[cfg(windows)]
mod island_window;

use dland_core::config::AppConfig;
use dland_core::scheduler::ActivityScheduler;
use dland_core::toolbar::DEFAULT_TOOLBAR_ORDER;
use dland_providers::IslandProvider;
use dland_providers::clock::ClockProvider;

const APP_VERSION: &str = env!("CARGO_PKG_VERSION");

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
            "DLAND {APP_VERSION} (M2 screenshot & island ready). Run `--selftest` for diagnostics or build on Windows for the live DirectComposition island."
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
fn run_windows_app() {
    use dland_win32::single_instance::SingleInstanceGuard;
    use windows::Win32::System::Ole::{OleInitialize, OleUninitialize};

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
    let config = AppConfig::default();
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
    assert!(
        dland_capture::export::build_dibv5_payload(1, 1, &[0, 0, 255, 255])
            .is_some_and(|v| v.len() == dland_capture::export::BITMAPV5HEADER_SIZE + 4)
    );
    assert!(dland_core::annotation::Rgba::from_hex("你好").is_none());
    assert_eq!(dland_core::agy::shorten_model_name("中文模型"), "中文模型");
    let bom_migrated =
        AppConfig::from_json_str("\u{FEFF}{\"AirPodsEnabled\":true,\"Providers\":null}")
            .expect("BOM legacy config should migrate");
    assert_eq!(bom_migrated.language, dland_core::config::UiLanguage::Zh);
    let _palette = dland_render::ThemePalette::DARK;

    println!("DLAND {APP_VERSION} selftest OK");
    println!("  toolbar entries: {}", DEFAULT_TOOLBAR_ORDER.len());
    println!("  default language: {:?}", round_tripped.language);
    println!(
        "  settings shell bytes: {}",
        dland_settings::SETTINGS_HTML.len()
    );
}
