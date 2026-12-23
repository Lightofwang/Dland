#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

//! Entrypoint for **DLAND** — Rust-native Windows Dynamic Island & WeChat-grade Screenshot tool.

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

    let _config = AppConfig::default();
    let mut scheduler = ActivityScheduler::new();
    let mut clock = ClockProvider::new();
    clock.start();
    if let Some(act) = clock.peek() {
        scheduler.upsert(clock.id(), act, 0);
    }

    // M1 will launch the DirectComposition Dynamic Island window loop on Windows.
    #[cfg(not(windows))]
    {
        eprintln!(
            "DLAND {APP_VERSION} (M0 workspace ready). Run `--selftest` for diagnostics or build on Windows for the live overlay."
        );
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
