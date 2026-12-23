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
        println!("DLAND {APP_VERSION}");
        return;
    }

    if args.iter().any(|a| a == "--selftest") {
        run_selftest();
        return;
    }

    #[cfg(windows)]
    {
        run_windows_app();
    }

    #[cfg(not(windows))]
    {
        let _config = config_paths::default_config_paths()
            .map(|p| config_paths::load_config_with_migration(&p).0)
            .unwrap_or_default();
        eprintln!(
            "DLAND {APP_VERSION} (M1 ready). Run `--selftest` for diagnostics or build on Windows for the live DirectComposition island."
        );
    }
}

#[cfg(windows)]
fn run_windows_app() {
    use dland_win32::single_instance::SingleInstanceGuard;
    use windows::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize};

    let Ok(guard) = SingleInstanceGuard::acquire_or_signal(island_window::ISLAND_WINDOW_CLASS)
    else {
        return;
    };
    let Some(_guard) = guard else {
        // Primary instance was signaled to reveal itself.
        return;
    };

    unsafe {
        let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
    }

    let paths = config_paths::default_config_paths();
    let config = paths
        .as_ref()
        .map(|p| config_paths::load_config_with_migration(p).0)
        .unwrap_or_default();
    let primary_path = paths.map(|p| p.primary);

    let _ = island_window::run(config, primary_path);

    unsafe {
        CoUninitialize();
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
    assert!(dland_capture::tonemap_scrgb_to_srgb_u8(1.0, 200.0) > 100);
    let _palette = dland_render::ThemePalette::DARK;

    println!("DLAND {APP_VERSION} selftest OK");
    println!("  toolbar entries: {}", DEFAULT_TOOLBAR_ORDER.len());
    println!("  default language: {:?}", round_tripped.language);
    println!(
        "  settings shell bytes: {}",
        dland_settings::SETTINGS_HTML.len()
    );
}
