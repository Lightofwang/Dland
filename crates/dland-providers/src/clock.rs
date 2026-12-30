//! Fallback rolling clock provider and pure date/UTC-offset formatters.

use dland_core::activity::IslandActivity;
use dland_core::config::UiLanguage;

use crate::{IslandProvider, fallback_clock_activity};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ClockSnapshot {
    pub hm: String,
    pub hms: String,
    pub subtitle: String,
    pub expanded_date: String,
    pub utc_offset: String,
    pub zone_name: String,
    pub second: u8,
}

#[derive(Debug, Default)]
pub struct ClockProvider {
    running: bool,
    last_snapshot: Option<ClockSnapshot>,
}

impl ClockProvider {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn format_hm(hour: u8, minute: u8) -> String {
        format!("{:02}:{:02}", hour % 24, minute % 60)
    }

    pub fn format_hms(hour: u8, minute: u8, second: u8) -> String {
        format!("{:02}:{:02}:{:02}", hour % 24, minute % 60, second % 60)
    }

    /// Formats UTC offset minutes (east-positive, e.g. `+480` -> `"UTC+8"`, `-300` -> `"UTC−5"`).
    pub fn format_utc_offset(offset_minutes: i32) -> String {
        let sign = if offset_minutes < 0 { '−' } else { '+' };
        let abs = offset_minutes.abs();
        let h = abs / 60;
        let m = abs % 60;
        if m == 0 {
            format!("UTC{sign}{h}")
        } else {
            format!("UTC{sign}{h}:{m:02}")
        }
    }

    /// `day_of_week`: `0 = Sunday .. 6 = Saturday` (matches Win32 `SYSTEMTIME::wDayOfWeek`).
    pub fn format_subtitle(month: u8, day: u8, day_of_week: u8, lang: UiLanguage) -> String {
        match lang {
            UiLanguage::Zh => {
                let wd = match day_of_week % 7 {
                    0 => "星期日",
                    1 => "星期一",
                    2 => "星期二",
                    3 => "星期三",
                    4 => "星期四",
                    5 => "星期五",
                    _ => "星期六",
                };
                format!("{month}月{day}日 · {wd}")
            }
            UiLanguage::En => {
                let mon = month_short(month);
                let wd = weekday_long_en(day_of_week);
                format!("{mon} {day} · {wd}")
            }
        }
    }

    pub fn format_expanded_date(month: u8, day: u8, day_of_week: u8, lang: UiLanguage) -> String {
        match lang {
            UiLanguage::Zh => {
                let wd = match day_of_week % 7 {
                    0 => "周日",
                    1 => "周一",
                    2 => "周二",
                    3 => "周三",
                    4 => "周四",
                    5 => "周五",
                    _ => "周六",
                };
                format!("{wd} {month}月{day}日")
            }
            UiLanguage::En => {
                let mon = month_short(month);
                let wd = match day_of_week % 7 {
                    0 => "Sun",
                    1 => "Mon",
                    2 => "Tue",
                    3 => "Wed",
                    4 => "Thu",
                    5 => "Fri",
                    _ => "Sat",
                };
                format!("{wd}, {mon} {day}")
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn build_snapshot(
        hour: u8,
        minute: u8,
        second: u8,
        month: u8,
        day: u8,
        day_of_week: u8,
        utc_offset_minutes: i32,
        zone_name: impl Into<String>,
        lang: UiLanguage,
    ) -> ClockSnapshot {
        ClockSnapshot {
            hm: Self::format_hm(hour, minute),
            hms: Self::format_hms(hour, minute, second),
            subtitle: Self::format_subtitle(month, day, day_of_week, lang),
            expanded_date: Self::format_expanded_date(month, day, day_of_week, lang),
            utc_offset: Self::format_utc_offset(utc_offset_minutes),
            zone_name: zone_name.into(),
            second,
        }
    }

    pub fn set_sample(&mut self, hour: u8, minute: u8, date_label: impl Into<String>) {
        self.last_snapshot = Some(ClockSnapshot {
            hm: Self::format_hm(hour, minute),
            hms: Self::format_hms(hour, minute, 0),
            subtitle: date_label.into(),
            expanded_date: String::new(),
            utc_offset: "UTC+0".to_string(),
            zone_name: "Local".to_string(),
            second: 0,
        });
    }

    pub fn set_snapshot(&mut self, snapshot: ClockSnapshot) {
        self.last_snapshot = Some(snapshot);
    }

    pub fn snapshot(&self) -> Option<&ClockSnapshot> {
        self.last_snapshot.as_ref()
    }
}

/// Samples local wall time and system timezone on Windows without external date crates.
#[cfg(windows)]
pub fn sample_local_clock(lang: UiLanguage) -> ClockSnapshot {
    use windows::Win32::System::SystemInformation::GetLocalTime;
    use windows::Win32::System::Time::{GetTimeZoneInformation, TIME_ZONE_INFORMATION};

    const TIME_ZONE_ID_DAYLIGHT: u32 = 2;

    let st = unsafe { GetLocalTime() };
    let mut tzi = TIME_ZONE_INFORMATION::default();
    let tz_id = unsafe { GetTimeZoneInformation(&mut tzi) };
    // Win32 Bias is UTC = local + bias, so east-positive offset = -(Bias + activeBias).
    let active_bias = if tz_id == TIME_ZONE_ID_DAYLIGHT {
        tzi.DaylightBias
    } else {
        tzi.StandardBias
    };
    let offset_minutes = -(tzi.Bias + active_bias);
    let raw_name = if tz_id == TIME_ZONE_ID_DAYLIGHT {
        &tzi.DaylightName
    } else {
        &tzi.StandardName
    };
    let end = raw_name
        .iter()
        .position(|&c| c == 0)
        .unwrap_or(raw_name.len());
    let zone_name = String::from_utf16_lossy(&raw_name[..end]);

    ClockProvider::build_snapshot(
        st.wHour as u8,
        st.wMinute as u8,
        st.wSecond as u8,
        st.wMonth as u8,
        st.wDay as u8,
        st.wDayOfWeek as u8,
        offset_minutes,
        zone_name,
        lang,
    )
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
        if !self.running {
            return None;
        }
        let snap = self.last_snapshot.as_ref()?;
        let mut act = fallback_clock_activity(snap.hm.clone(), snap.subtitle.clone());
        // Leave glyph empty for clock pill matching Shima's compact optical centering.
        act.glyph.clear();
        Some(act)
    }
}

fn month_short(month: u8) -> &'static str {
    match month {
        1 => "Jan",
        2 => "Feb",
        3 => "Mar",
        4 => "Apr",
        5 => "May",
        6 => "Jun",
        7 => "Jul",
        8 => "Aug",
        9 => "Sep",
        10 => "Oct",
        11 => "Nov",
        _ => "Dec",
    }
}

fn weekday_long_en(dow: u8) -> &'static str {
    match dow % 7 {
        0 => "Sunday",
        1 => "Monday",
        2 => "Tuesday",
        3 => "Wednesday",
        4 => "Thursday",
        5 => "Friday",
        _ => "Saturday",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn formats_zh_en_dates_and_utc_offsets() {
        assert_eq!(ClockProvider::format_utc_offset(480), "UTC+8");
        assert_eq!(ClockProvider::format_utc_offset(-300), "UTC−5");
        assert_eq!(ClockProvider::format_utc_offset(330), "UTC+5:30");

        let zh = ClockProvider::build_snapshot(9, 5, 42, 11, 23, 1, 480, "CST", UiLanguage::Zh);
        assert_eq!(zh.hm, "09:05");
        assert_eq!(zh.hms, "09:05:42");
        assert_eq!(zh.subtitle, "11月23日 · 星期一");
        assert_eq!(zh.expanded_date, "周一 11月23日");

        let en = ClockProvider::build_snapshot(9, 5, 42, 11, 23, 1, -300, "EST", UiLanguage::En);
        assert_eq!(en.subtitle, "Nov 23 · Monday");
        assert_eq!(en.expanded_date, "Mon, Nov 23");
    }

    #[test]
    fn clock_provider_emits_low_priority_fallback() {
        let mut clock = ClockProvider::new();
        clock.set_sample(9, 5, "UTC+8");
        assert!(clock.peek().is_none());
        clock.start();
        let act = clock.peek().unwrap();
        assert_eq!(act.title, "09:05");
        assert_eq!(act.provider_id, "clock");
        assert!(act.glyph.is_empty());
    }

    #[test]
    fn month_short_and_weekday_formatters_cover_all_enum_values_and_out_of_range() {
        let expected_months = [
            (1, "Jan"),
            (2, "Feb"),
            (3, "Mar"),
            (4, "Apr"),
            (5, "May"),
            (6, "Jun"),
            (7, "Jul"),
            (8, "Aug"),
            (9, "Sep"),
            (10, "Oct"),
            (11, "Nov"),
            (12, "Dec"),
            (0, "Dec"),
            (13, "Dec"),
            (255, "Dec"),
        ];
        for (month, short) in expected_months {
            assert_eq!(month_short(month), short, "month={month}");
        }

        let weekdays = [
            (0, "星期日", "周日", "Sunday", "Sun"),
            (1, "星期一", "周一", "Monday", "Mon"),
            (2, "星期二", "周二", "Tuesday", "Tue"),
            (3, "星期三", "周三", "Wednesday", "Wed"),
            (4, "星期四", "周四", "Thursday", "Thu"),
            (5, "星期五", "周五", "Friday", "Fri"),
            (6, "星期六", "周六", "Saturday", "Sat"),
            (7, "星期日", "周日", "Sunday", "Sun"),
        ];
        for (dow, zh_long, zh_short, en_long, en_short) in weekdays {
            assert_eq!(weekday_long_en(dow), en_long, "dow={dow}");
            assert_eq!(
                ClockProvider::format_subtitle(3, 15, dow, UiLanguage::Zh),
                format!("3月15日 · {zh_long}")
            );
            assert_eq!(
                ClockProvider::format_subtitle(3, 15, dow, UiLanguage::En),
                format!("Mar 15 · {en_long}")
            );
            assert_eq!(
                ClockProvider::format_expanded_date(3, 15, dow, UiLanguage::Zh),
                format!("{zh_short} 3月15日")
            );
            assert_eq!(
                ClockProvider::format_expanded_date(3, 15, dow, UiLanguage::En),
                format!("{en_short}, Mar 15")
            );
        }

        assert_eq!(ClockProvider::format_utc_offset(0), "UTC+0");
        assert_eq!(ClockProvider::format_utc_offset(-330), "UTC−5:30");
    }

    #[test]
    fn clock_provider_lifecycle_start_stop_peek_and_snapshot_updates() {
        let mut clock = ClockProvider::new();
        assert_eq!(clock.id(), "clock");
        assert!(clock.snapshot().is_none());

        // Running without a snapshot still yields None.
        clock.start();
        assert!(clock.peek().is_none());

        // set_sample populates snapshot and peek emits it while running.
        clock.set_sample(7, 30, "7月4日 · 星期六");
        let sample_snap = clock.snapshot().unwrap();
        assert_eq!(sample_snap.hm, "07:30");
        assert_eq!(sample_snap.hms, "07:30:00");
        assert_eq!(sample_snap.utc_offset, "UTC+0");
        assert_eq!(sample_snap.zone_name, "Local");
        let act1 = clock.peek().unwrap();
        assert_eq!(act1.title, "07:30");
        assert_eq!(act1.subtitle.as_deref(), Some("7月4日 · 星期六"));

        // set_snapshot replaces the active snapshot.
        let full_snap =
            ClockProvider::build_snapshot(23, 59, 58, 12, 31, 4, 480, "CST", UiLanguage::En);
        clock.set_snapshot(full_snap.clone());
        assert_eq!(clock.snapshot(), Some(&full_snap));
        let act2 = clock.peek().unwrap();
        assert_eq!(act2.title, "23:59");
        assert_eq!(act2.subtitle.as_deref(), Some("Dec 31 · Thursday"));

        // stop suppresses peek while preserving the stored snapshot.
        clock.stop();
        assert!(clock.peek().is_none());
        assert_eq!(clock.snapshot(), Some(&full_snap));
    }
}
