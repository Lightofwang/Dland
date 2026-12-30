//! Precipitation timeline interpretation and region parsing ported from Shima's `Weather.cs`.

pub const WET_MM: f64 = 0.1;
pub const MIN_PROBABILITY: i32 = 50;
pub const CHART_CEILING_MM: f64 = 2.0;

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PrecipSlot {
    pub unix_secs: i64,
    pub millimeters: f64,
    pub probability: i32,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Region {
    pub province: String,
    pub locals: Vec<String>,
}

impl Region {
    pub fn is_valid(&self) -> bool {
        !self.province.trim().is_empty()
    }

    /// Concatenated format persisted in `config.json` (round-trips through [`parse_region_text`]).
    pub fn to_config_text(&self) -> String {
        let mut out = self.province.clone();
        for l in &self.locals {
            out.push_str(l);
        }
        out
    }
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct RainOutlook {
    pub raining_now: bool,
    pub starts_in_secs: Option<i64>,
    pub duration_secs: i64,
    pub duration_is_floor: bool,
    pub peak_mm: f64,
    pub episode_peak_mm: Option<f64>,
    pub bars: Vec<f64>,
    pub slot_span_secs: i64,
    pub window_secs: i64,
    pub first_wet_slot: Option<usize>,
    pub wet_slot_count: usize,
}

pub fn is_wet(slot: PrecipSlot) -> bool {
    slot.millimeters.is_finite()
        && slot.millimeters >= WET_MM
        && slot.probability >= MIN_PROBABILITY
}

pub fn read_outlook(slots: &[PrecipSlot], now_unix_secs: i64) -> RainOutlook {
    if slots.is_empty() {
        return RainOutlook::default();
    }

    let slot_span = if slots.len() >= 2 {
        (slots[1].unix_secs - slots[0].unix_secs).max(60)
    } else {
        900
    };

    let mut from = 0usize;
    while from < slots.len() && slots[from].unix_secs + slot_span <= now_unix_secs {
        from += 1;
    }
    if from >= slots.len() {
        return RainOutlook {
            slot_span_secs: slot_span,
            ..RainOutlook::default()
        };
    }

    let window = &slots[from..];
    let mut bars = Vec::with_capacity(window.len());
    let mut peak = 0.0f64;
    for s in window {
        let mm = if s.millimeters.is_finite() {
            s.millimeters.max(0.0)
        } else {
            0.0
        };
        bars.push((mm / CHART_CEILING_MM).clamp(0.0, 1.0));
        if mm > peak {
            peak = mm;
        }
    }

    let covers = slot_span * window.len() as i64;
    let raining_now = window[0].unix_secs <= now_unix_secs && is_wet(window[0]);

    let Some(first_wet) = window.iter().position(|s| is_wet(*s)) else {
        return RainOutlook {
            bars,
            peak_mm: peak,
            slot_span_secs: slot_span,
            window_secs: covers,
            ..RainOutlook::default()
        };
    };

    let mut end = first_wet;
    let mut episode_peak = window[first_wet].millimeters;
    while end + 1 < window.len()
        && is_wet(window[end + 1])
        && window[end + 1].unix_secs <= window[end].unix_secs + slot_span
    {
        end += 1;
        episode_peak = episode_peak.max(window[end].millimeters);
    }

    let start_ref = if raining_now {
        now_unix_secs
    } else {
        window[first_wet].unix_secs
    };
    let remaining = (window[end].unix_secs + slot_span - start_ref).max(0);
    let starts_in_secs = if raining_now {
        None
    } else {
        Some((window[first_wet].unix_secs - now_unix_secs).max(0))
    };

    RainOutlook {
        raining_now,
        starts_in_secs,
        duration_secs: remaining,
        duration_is_floor: end == window.len() - 1,
        peak_mm: peak,
        episode_peak_mm: Some(episode_peak),
        bars,
        slot_span_secs: slot_span,
        window_secs: covers,
        first_wet_slot: Some(first_wet),
        wet_slot_count: end - first_wet + 1,
    }
}

/// Returns inclusive bar indices `(from, to)` to highlight; `(-1, -1)` when dry.
/// Uses exact slot indices when produced by [`read_outlook`], avoiding drift
/// when `window[0].unix_secs > now_unix_secs`.
pub fn highlight_range(outlook: &RainOutlook) -> (i32, i32) {
    if outlook.bars.is_empty() || outlook.slot_span_secs <= 0 {
        return (-1, -1);
    }
    let max_idx = outlook.bars.len() as i32 - 1;
    if let Some(first_slot) = outlook.first_wet_slot {
        let count = outlook.wet_slot_count.max(1) as i32;
        let from = (first_slot as i32).clamp(0, max_idx);
        let to = (from + count - 1).clamp(from, max_idx);
        return (from, to);
    }

    let from = if outlook.raining_now {
        0
    } else if let Some(starts_in) = outlook.starts_in_secs {
        ((starts_in + outlook.slot_span_secs - 1) / outlook.slot_span_secs) as i32
    } else {
        return (-1, -1);
    };

    let count = ((outlook.duration_secs as f64) / (outlook.slot_span_secs as f64)).round() as i32;
    let from = from.clamp(0, max_idx);
    let to = (from + count.max(1) - 1).clamp(from, max_idx);
    (from, to)
}

pub fn parse_region_text(text: &str) -> Option<Region> {
    let trimmed = text.trim();
    if trimmed.is_empty() {
        return None;
    }

    let chars: Vec<(usize, char)> = trimmed.char_indices().collect();
    let mut parts: Vec<String> = Vec::new();
    let mut start_byte = 0usize;

    for idx in 0..chars.len() {
        let (byte_pos, ch) = chars[idx];
        if !is_admin_suffix(ch) {
            continue;
        }
        if let Some(&(_, next_ch)) = chars.get(idx + 1)
            && is_admin_suffix(next_ch)
            && !((ch == '市' && next_ch == '市') || (ch == '省' && next_ch == '省'))
        {
            continue;
        }
        let end_byte = byte_pos + ch.len_utf8();
        let part = trimmed[start_byte..end_byte].trim();
        if part.chars().count() <= 1 {
            continue;
        }
        parts.push(part.to_string());
        start_byte = end_byte;
    }

    if parts.is_empty() {
        return None;
    }
    let province = parts.remove(0);
    Some(Region {
        province,
        locals: parts,
    })
}

pub fn alert_severity(title: &str) -> i32 {
    let body = match title.find("发布") {
        Some(idx) => &title[idx + "发布".len()..],
        None => title,
    };
    if body.contains('红') {
        4
    } else if body.contains('橙') {
        3
    } else if body.contains('黄') {
        2
    } else if body.contains('蓝') {
        1
    } else {
        0
    }
}

pub fn is_severe_alert(title: &str) -> bool {
    alert_severity(title) >= 3
}

fn is_admin_suffix(c: char) -> bool {
    matches!(c, '省' | '市' | '区' | '县' | '旗' | '盟' | '州')
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dry_outlook_returns_no_highlight_without_panicking() {
        let outlook = read_outlook(
            &[PrecipSlot {
                unix_secs: 1000,
                millimeters: 0.0,
                probability: 10,
            }],
            1000,
        );
        assert!(!outlook.raining_now);
        assert_eq!(outlook.starts_in_secs, None);
        assert_eq!(highlight_range(&outlook), (-1, -1));
    }

    #[test]
    fn upcoming_rain_outlook_and_highlight_indices() {
        let slots = vec![
            PrecipSlot {
                unix_secs: 0,
                millimeters: 0.0,
                probability: 0,
            },
            PrecipSlot {
                unix_secs: 900,
                millimeters: 0.5,
                probability: 80,
            },
            PrecipSlot {
                unix_secs: 1800,
                millimeters: 1.0,
                probability: 90,
            },
            PrecipSlot {
                unix_secs: 2700,
                millimeters: 0.0,
                probability: 0,
            },
        ];
        let outlook = read_outlook(&slots, 300);
        assert!(!outlook.raining_now);
        assert_eq!(outlook.starts_in_secs, Some(600));
        assert_eq!(outlook.duration_secs, 1800);
        assert_eq!(highlight_range(&outlook), (1, 2));
    }

    #[test]
    fn region_round_trip_and_alert_severity() {
        let region = parse_region_text("辽宁省沈阳市浑南区").unwrap();
        assert_eq!(region.province, "辽宁省");
        assert_eq!(region.locals, vec!["沈阳市", "浑南区"]);
        assert_eq!(region.to_config_text(), "辽宁省沈阳市浑南区");

        let qingdao = parse_region_text("山东省青岛市市南区").unwrap();
        assert_eq!(qingdao.locals, vec!["青岛市", "市南区"]);

        assert_eq!(alert_severity("某市气象台发布暴雨橙色预警"), 3);
        assert!(is_severe_alert("某市气象台发布台风红色预警"));
        assert!(!is_severe_alert("某市气象台发布大风蓝色预警"));

        let future_slots = vec![
            PrecipSlot {
                unix_secs: 2000,
                millimeters: 0.0,
                probability: 0,
            },
            PrecipSlot {
                unix_secs: 2900,
                millimeters: 0.8,
                probability: 90,
            },
        ];
        let future = read_outlook(&future_slots, 100);
        assert_eq!(highlight_range(&future), (1, 1));

        let double_prov = parse_region_text("某省省直县").unwrap();
        assert_eq!(double_prov.province, "某省");
        assert_eq!(double_prov.locals, vec!["省直县"]);
    }

    #[test]
    fn read_outlook_handles_empty_expired_non_finite_and_span_clamping() {
        // Empty slice returns default.
        let empty = read_outlook(&[], 1000);
        assert_eq!(empty, RainOutlook::default());
        assert_eq!(highlight_range(&empty), (-1, -1));

        // All slots expired (unix_secs + slot_span <= now) preserves slot_span_secs and returns dry.
        let expired_slots = [
            PrecipSlot {
                unix_secs: 100,
                millimeters: 1.2,
                probability: 90,
            },
            PrecipSlot {
                unix_secs: 130, // diff 30s -> clamped to 60s
                millimeters: 0.8,
                probability: 85,
            },
        ];
        let expired = read_outlook(&expired_slots, 200);
        assert_eq!(expired.slot_span_secs, 60);
        assert!(expired.bars.is_empty());
        assert!(!expired.raining_now);
        assert_eq!(expired.first_wet_slot, None);
        assert_eq!(highlight_range(&expired), (-1, -1));

        // Non-finite and negative millimeters are safely clamped to 0.0, while > ceiling clamps bar to 1.0.
        let mixed_slots = [
            PrecipSlot {
                unix_secs: 1000,
                millimeters: f64::NAN,
                probability: 100,
            },
            PrecipSlot {
                unix_secs: 1900,
                millimeters: f64::INFINITY,
                probability: 100,
            },
            PrecipSlot {
                unix_secs: 2800,
                millimeters: -2.0,
                probability: 90,
            },
            PrecipSlot {
                unix_secs: 3700,
                millimeters: 5.0,
                probability: 20, // below MIN_PROBABILITY -> not wet, still affects bars & peak_mm
            },
        ];
        let mixed = read_outlook(&mixed_slots, 1000);
        assert!(!mixed.raining_now);
        assert_eq!(mixed.first_wet_slot, None);
        assert_eq!(mixed.bars.len(), 4);
        assert!(mixed.bars[0].abs() < 1e-6);
        assert!(mixed.bars[1].abs() < 1e-6);
        assert!(mixed.bars[2].abs() < 1e-6);
        assert!((mixed.bars[3] - 1.0).abs() < 1e-6);
        assert!((mixed.peak_mm - 5.0).abs() < 1e-6);
        assert_eq!(mixed.window_secs, 900 * 4);
    }

    #[test]
    fn read_outlook_handles_raining_now_discontinuous_episodes_and_duration_floor() {
        // Active rain episode with a later disconnected rain episode separated by a dry slot.
        let slots = [
            PrecipSlot {
                unix_secs: 1000,
                millimeters: 0.4,
                probability: 80,
            },
            PrecipSlot {
                unix_secs: 1900,
                millimeters: 1.2,
                probability: 90,
            },
            PrecipSlot {
                unix_secs: 2800,
                millimeters: 0.0,
                probability: 10,
            },
            PrecipSlot {
                unix_secs: 3700,
                millimeters: 3.0,
                probability: 95,
            },
        ];
        let outlook = read_outlook(&slots, 1300);
        assert!(outlook.raining_now);
        assert_eq!(outlook.starts_in_secs, None);
        // Episode covers slots 0..=1: ends at 1900 + 900 = 2800, remaining = 2800 - 1300 = 1500.
        assert_eq!(outlook.duration_secs, 1500);
        assert!(!outlook.duration_is_floor);
        assert_eq!(outlook.first_wet_slot, Some(0));
        assert_eq!(outlook.wet_slot_count, 2);
        assert!((outlook.episode_peak_mm.unwrap() - 1.2).abs() < 1e-6);
        assert!((outlook.peak_mm - 3.0).abs() < 1e-6);
        assert_eq!(highlight_range(&outlook), (0, 1));

        // Discontinuous timestamp gap (> slot_span) ends the first episode early.
        let gapped = [
            PrecipSlot {
                unix_secs: 1000,
                millimeters: 0.6,
                probability: 80,
            },
            PrecipSlot {
                unix_secs: 1900,
                millimeters: 0.9,
                probability: 85,
            },
            PrecipSlot {
                unix_secs: 4000, // > 1900 + 900
                millimeters: 1.8,
                probability: 95,
            },
        ];
        let gapped_outlook = read_outlook(&gapped, 900);
        assert!(!gapped_outlook.raining_now);
        assert_eq!(gapped_outlook.starts_in_secs, Some(100));
        assert_eq!(gapped_outlook.wet_slot_count, 2);
        assert!(!gapped_outlook.duration_is_floor);

        // Wet episode reaching the last slot sets duration_is_floor = true.
        let floor_slots = [
            PrecipSlot {
                unix_secs: 1000,
                millimeters: 0.0,
                probability: 0,
            },
            PrecipSlot {
                unix_secs: 1900,
                millimeters: 0.5,
                probability: 70,
            },
            PrecipSlot {
                unix_secs: 2800,
                millimeters: 0.7,
                probability: 80,
            },
        ];
        let floor_outlook = read_outlook(&floor_slots, 1000);
        assert!(floor_outlook.duration_is_floor);
        assert_eq!(floor_outlook.first_wet_slot, Some(1));
        assert_eq!(floor_outlook.wet_slot_count, 2);
    }

    #[test]
    fn highlight_range_fallback_covers_raining_now_starts_in_and_clamping() {
        // Non-positive slot_span_secs returns (-1, -1).
        let bad_span = RainOutlook {
            bars: vec![0.5, 0.5],
            slot_span_secs: 0,
            raining_now: true,
            ..RainOutlook::default()
        };
        assert_eq!(highlight_range(&bad_span), (-1, -1));

        // first_wet_slot == None, raining_now == true starts at 0 and rounds duration.
        let active_fallback = RainOutlook {
            raining_now: true,
            duration_secs: 1800,
            bars: vec![0.4, 0.6, 0.8, 0.1],
            slot_span_secs: 900,
            first_wet_slot: None,
            ..RainOutlook::default()
        };
        assert_eq!(highlight_range(&active_fallback), (0, 1));

        // first_wet_slot == None, starts_in_secs computes ceiling index and spans duration.
        let upcoming_fallback = RainOutlook {
            raining_now: false,
            starts_in_secs: Some(901), // ceil(901 / 900) = 2
            duration_secs: 1800,       // 2 slots -> (2, 3)
            bars: vec![0.0, 0.0, 0.5, 0.7, 0.0],
            slot_span_secs: 900,
            first_wet_slot: None,
            ..RainOutlook::default()
        };
        assert_eq!(highlight_range(&upcoming_fallback), (2, 3));

        // Out-of-bounds starts_in_secs and huge duration clamp to max_idx.
        let clamped_fallback = RainOutlook {
            raining_now: false,
            starts_in_secs: Some(90_000),
            duration_secs: 90_000,
            bars: vec![0.1, 0.2, 0.3],
            slot_span_secs: 900,
            first_wet_slot: None,
            ..RainOutlook::default()
        };
        assert_eq!(highlight_range(&clamped_fallback), (2, 2));

        // Zero duration still highlights at least 1 slot when raining_now.
        let min_count_fallback = RainOutlook {
            raining_now: true,
            duration_secs: 0,
            bars: vec![0.2, 0.0],
            slot_span_secs: 900,
            first_wet_slot: None,
            ..RainOutlook::default()
        };
        assert_eq!(highlight_range(&min_count_fallback), (0, 0));

        // first_wet_slot == None, not raining and no starts_in_secs returns (-1, -1).
        let dry_fallback = RainOutlook {
            raining_now: false,
            starts_in_secs: None,
            bars: vec![0.0, 0.0],
            slot_span_secs: 900,
            first_wet_slot: None,
            ..RainOutlook::default()
        };
        assert_eq!(highlight_range(&dry_fallback), (-1, -1));
    }

    #[test]
    fn region_validation_empty_parsing_and_alert_severity_variants() {
        let valid = Region {
            province: "广东省".to_string(),
            locals: vec!["深圳市".to_string()],
        };
        assert!(valid.is_valid());

        let blank = Region {
            province: "   ".to_string(),
            locals: vec![],
        };
        assert!(!blank.is_valid());

        assert!(parse_region_text("").is_none());
        assert!(parse_region_text("   ").is_none());
        assert!(parse_region_text("无后缀地名").is_none());
        assert!(parse_region_text("省").is_none());

        // Consecutive different admin suffixes (e.g. '市' followed by '区') do not split prematurely.
        let consecutive = parse_region_text("北京市区").unwrap();
        assert_eq!(consecutive.province, "北京市区");
        assert!(consecutive.locals.is_empty());

        // alert_severity without "发布" prefix, yellow, blue, and unknown levels.
        assert_eq!(alert_severity("暴雨红色预警"), 4);
        assert_eq!(alert_severity("大风橙色预警"), 3);
        assert_eq!(alert_severity("雷电黄色预警"), 2);
        assert_eq!(alert_severity("寒潮蓝色预警"), 1);
        assert_eq!(alert_severity("常规天气提示"), 0);
        assert!(!is_severe_alert("雷电黄色预警"));
        assert!(!is_severe_alert("常规天气提示"));

        // Color character before "发布" (e.g. place name "红河州") must not inflate severity.
        assert_eq!(alert_severity("红河州气象台发布大风黄色预警"), 2);
        assert!(!is_severe_alert("红河州气象台发布大风黄色预警"));
    }
}
