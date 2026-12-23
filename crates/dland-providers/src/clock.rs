//! Fallback rolling clock formatter provider.

use dland_core::activity::IslandActivity;

use crate::{IslandProvider, fallback_clock_activity};

#[derive(Debug, Default)]
pub struct ClockProvider {
    running: bool,
    last_time: String,
    last_date: String,
}

impl ClockProvider {
    pub fn new() -> Self {
        Self::default()
    }

    /// Formats `hour:minute` (`00`..`23`, `00`..`59`) cleanly.
    pub fn format_hm(hour: u8, minute: u8) -> String {
        format!("{:02}:{:02}", hour % 24, minute % 60)
    }

    pub fn set_sample(&mut self, hour: u8, minute: u8, date_label: impl Into<String>) {
        self.last_time = Self::format_hm(hour, minute);
        self.last_date = date_label.into();
    }
}

impl IslandProvider for ClockProvider {
    fn id(&self) -> &'static str {
        "clock"
    }

    fn start(&mut self) {
        self.running = true;
    }

    fn stop(&mut self) {
        self.running = false;
    }

    fn peek(&self) -> Option<IslandActivity> {
        if !self.running || self.last_time.is_empty() {
            return None;
        }
        Some(fallback_clock_activity(
            self.last_time.clone(),
            self.last_date.clone(),
        ))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn clock_provider_emits_low_priority_fallback() {
        let mut clock = ClockProvider::new();
        clock.set_sample(9, 5, "UTC+8");
        assert!(clock.peek().is_none());
        clock.start();
        let act = clock.peek().unwrap();
        assert_eq!(act.title, "09:05");
        assert_eq!(act.provider_id, "clock");
    }
}
