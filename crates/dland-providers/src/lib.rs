//! System data providers for DLAND.
//!
//! Includes Clock, GSMTC Media + multi-source Lyrics + WASAPI 1024-pt FFT, DPAPI Clipboard & File
//! Shelf, Power/Energy Saver, Volume & Audio Output switching, Privacy Dots, Opt-in Weather,
//! USB/Network/SideAlerts, and **AGY Monitor**.
//! AirPods and SEP plugins are permanently excluded.

use dland_core::activity::{ActivityPriority, IslandActivity};

pub mod agy_monitor;
pub mod bluetooth_battery;
pub mod clipboard;
pub mod clock;
pub mod http;
pub mod media;
pub mod network;
pub mod power;
pub mod privacy;
pub mod side_alerts;
pub mod system_monitor;
pub mod updater;
pub mod usb;
pub mod volume;
pub mod weather;

/// Uniform interface implemented by every event source feeding [`dland_core::scheduler::ActivityScheduler`].
pub trait IslandProvider {
    fn id(&self) -> &'static str;
    fn start(&mut self);
    fn stop(&mut self);
    fn peek(&self) -> Option<IslandActivity>;
}

/// Helper building a low-priority resident fallback activity.
pub fn fallback_clock_activity(
    time_text: impl Into<String>,
    date_subtitle: impl Into<String>,
) -> IslandActivity {
    let mut act = IslandActivity::new("clock:now", "clock", time_text);
    act.priority = ActivityPriority::Low;
    act.glyph = "\u{E823}".to_string();
    act.subtitle = Some(date_subtitle.into());
    act
}
