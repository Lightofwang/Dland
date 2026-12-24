//! Opt-in Open-Meteo weather provider integrated with [`dland_core::weather`].
//!
//! Strictly privacy-off by default: zero network requests are performed unless
//! `AppConfig::weather_enabled == true`.

use std::sync::mpsc::{self, Receiver};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::{AppConfig, UiLanguage};
use dland_core::weather::{PrecipSlot, RainOutlook, parse_region_text, read_outlook};

pub const WEATHER_REFRESH_INTERVAL_SECS: i64 = 15 * 60;

#[derive(Debug, Clone, PartialEq)]
pub struct WeatherSnapshot {
    pub temperature_c: f64,
    pub apparent_temp_c: Option<f64>,
    pub humidity_pct: Option<u8>,
    pub wind_kmh: Option<f64>,
    pub weather_code: i32,
    pub condition_zh: String,
    pub condition_en: String,
    pub glyph: String,
    pub location_label: String,
    pub outlook: RainOutlook,
    pub updated_unix_secs: i64,
}

impl WeatherSnapshot {
    pub fn condition(&self, lang: UiLanguage) -> &str {
        match lang {
            UiLanguage::Zh => &self.condition_zh,
            UiLanguage::En => &self.condition_en,
        }
    }

    pub fn summary_line(&self, lang: UiLanguage) -> String {
        if self.outlook.raining_now {
            let mins = (self.outlook.duration_secs / 60).max(1);
            return match lang {
                UiLanguage::Zh => format!("正在降雨 · 预计持续约 {mins} 分钟"),
                UiLanguage::En => format!("Raining now · ~{mins}m remaining"),
            };
        }
        if let Some(starts_in) = self.outlook.starts_in_secs {
            let mins = (starts_in / 60).max(1);
            return match lang {
                UiLanguage::Zh => format!("约 {mins} 分钟后有降水"),
                UiLanguage::En => format!("Rain expected in ~{mins}m"),
            };
        }
        if let Some(hum) = self.humidity_pct {
            return match lang {
                UiLanguage::Zh => format!("{} · 湿度 {}%", self.location_label, hum),
                UiLanguage::En => format!("{} · Humidity {}%", self.location_label, hum),
            };
        }
        self.location_label.clone()
    }
}

/// Maps WMO weather interpretation code to `(zh_label, en_label, segoe_mdl2_glyph)`.
pub fn wmo_code_summary(code: i32) -> (&'static str, &'static str, &'static str) {
    match code {
        0 => ("晴", "Clear", "\u{E706}"),
        1 => ("大部晴朗", "Mainly Clear", "\u{E706}"),
        2 => ("多云", "Partly Cloudy", "\u{E753}"),
        3 => ("阴", "Overcast", "\u{E753}"),
        45 | 48 => ("雾", "Fog", "\u{E753}"),
        51 | 53 | 55 | 56 | 57 => ("毛毛雨", "Drizzle", "\u{E753}"),
        61 | 63 | 65 | 66 | 67 | 80 | 81 | 82 => ("雨", "Rain", "\u{E753}"),
        71 | 73 | 75 | 77 | 85 | 86 => ("雪", "Snow", "\u{E9CA}"),
        95 | 96 | 99 => ("雷暴", "Thunderstorm", "\u{E945}"),
        _ => ("多云", "Cloudy", "\u{E753}"),
    }
}

/// Builds an Open-Meteo forecast URL with Unix timestamps (2 days so evening queries still have full future horizon).
pub fn build_open_meteo_url(lat: f64, lon: f64) -> String {
    format!(
        "https://api.open-meteo.com/v1/forecast?latitude={lat:.4}&longitude={lon:.4}\
         &current=temperature_2m,relative_humidity_2m,apparent_temperature,weather_code,wind_speed_10m\
         &minutely_15=precipitation,precipitation_probability\
         &hourly=precipitation,precipitation_probability\
         &timeformat=unixtime&timezone=auto&forecast_days=2"
    )
}

/// Parses an Open-Meteo Geocoding API response into `(latitude, longitude, display_name)`.
pub fn parse_open_meteo_geocoding_json(json_text: &str) -> Option<(f64, f64, String)> {
    let root: serde_json::Value = serde_json::from_str(json_text).ok()?;
    let first = root.get("results")?.as_array()?.first()?;
    let lat = first
        .get("latitude")
        .and_then(serde_json::Value::as_f64)
        .filter(|v| v.is_finite() && (-90.0..=90.0).contains(v))?;
    let lon = first
        .get("longitude")
        .and_then(serde_json::Value::as_f64)
        .filter(|v| v.is_finite() && (-180.0..=180.0).contains(v))?;
    let name = first
        .get("name")
        .and_then(serde_json::Value::as_str)
        .unwrap_or("")
        .trim()
        .to_string();
    Some((lat, lon, name))
}

/// Parses an Open-Meteo JSON response into a [`WeatherSnapshot`] with [`RainOutlook`].
pub fn parse_open_meteo_json(
    json_text: &str,
    location_label: &str,
    now_unix_secs: i64,
) -> Result<WeatherSnapshot, String> {
    let root: serde_json::Value =
        serde_json::from_str(json_text).map_err(|e| format!("weather JSON: {e}"))?;
    let current = root
        .get("current")
        .and_then(serde_json::Value::as_object)
        .ok_or_else(|| "missing current block".to_string())?;

    let temperature_c = current
        .get("temperature_2m")
        .and_then(serde_json::Value::as_f64)
        .filter(|v| v.is_finite())
        .ok_or_else(|| "missing temperature_2m".to_string())?;
    let apparent_temp_c = current
        .get("apparent_temperature")
        .and_then(serde_json::Value::as_f64)
        .filter(|v| v.is_finite());
    let humidity_pct = current
        .get("relative_humidity_2m")
        .and_then(serde_json::Value::as_f64)
        .map(|v| v.round().clamp(0.0, 100.0) as u8);
    let wind_kmh = current
        .get("wind_speed_10m")
        .and_then(serde_json::Value::as_f64)
        .filter(|v| v.is_finite());
    let weather_code = current
        .get("weather_code")
        .and_then(serde_json::Value::as_i64)
        .unwrap_or(0) as i32;

    let slots = extract_precip_slots(root.get("minutely_15"))
        .filter(|s| !s.is_empty())
        .or_else(|| extract_precip_slots(root.get("hourly")))
        .unwrap_or_default();
    let mut outlook = read_outlook(&slots, now_unix_secs);
    if outlook.bars.len() > 24 {
        outlook.bars.truncate(24);
    }

    let (zh, en, glyph) = wmo_code_summary(weather_code);
    let clean_label = location_label.trim();
    let loc = if clean_label.is_empty() {
        "当前位置".to_string()
    } else if let Some(region) = parse_region_text(clean_label) {
        region.locals.last().cloned().unwrap_or(region.province)
    } else {
        clean_label.to_string()
    };

    Ok(WeatherSnapshot {
        temperature_c,
        apparent_temp_c,
        humidity_pct,
        wind_kmh,
        weather_code,
        condition_zh: zh.to_string(),
        condition_en: en.to_string(),
        glyph: glyph.to_string(),
        location_label: loc,
        outlook,
        updated_unix_secs: now_unix_secs,
    })
}

fn extract_precip_slots(section: Option<&serde_json::Value>) -> Option<Vec<PrecipSlot>> {
    let obj = section?.as_object()?;
    let times = obj.get("time")?.as_array()?;
    let precips = obj.get("precipitation")?.as_array()?;
    let probs = obj
        .get("precipitation_probability")
        .and_then(serde_json::Value::as_array);

    // Parse full 2-day horizon (up to 192 15-min slots) before `read_outlook` slices from `now`.
    let count = times.len().min(precips.len()).min(192);
    let mut out = Vec::with_capacity(count);
    for idx in 0..count {
        let Some(unix_secs) = times[idx].as_i64() else {
            continue;
        };
        let mm = precips[idx].as_f64().unwrap_or(0.0);
        let prob = probs
            .and_then(|arr| arr.get(idx))
            .and_then(serde_json::Value::as_i64)
            .unwrap_or(if mm >= 0.1 { 80 } else { 0 }) as i32;
        out.push(PrecipSlot {
            unix_secs,
            millimeters: mm,
            probability: prob,
        });
    }
    Some(out)
}

#[derive(Debug)]
pub struct WeatherProvider {
    latest: Option<WeatherSnapshot>,
    last_error: Option<String>,
    last_fetch_attempt_secs: Option<i64>,
    in_flight: Option<Receiver<Result<WeatherSnapshot, String>>>,
}

impl Default for WeatherProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl WeatherProvider {
    pub fn new() -> Self {
        Self {
            latest: None,
            last_error: None,
            last_fetch_attempt_secs: None,
            in_flight: None,
        }
    }

    pub fn latest(&self) -> Option<&WeatherSnapshot> {
        self.latest.as_ref()
    }

    pub fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }

    pub fn set_snapshot(&mut self, snap: WeatherSnapshot) {
        self.latest = Some(snap);
        self.last_error = None;
    }

    /// Clears cached weather when the user disables online weather.
    pub fn clear(&mut self) {
        self.latest = None;
        self.last_error = None;
        self.last_fetch_attempt_secs = None;
        self.in_flight = None;
    }

    pub fn last_fetch_attempt_secs(&self) -> Option<i64> {
        self.last_fetch_attempt_secs
    }

    /// Polls any finished background fetch without blocking the UI thread.
    pub fn poll_updates(&mut self) -> bool {
        let Some(rx) = &self.in_flight else {
            return false;
        };
        match rx.try_recv() {
            Ok(Ok(snap)) => {
                self.latest = Some(snap);
                self.last_error = None;
                self.in_flight = None;
                true
            }
            Ok(Err(err)) => {
                self.last_error = Some(err);
                self.in_flight = None;
                true
            }
            Err(mpsc::TryRecvError::Empty) => false,
            Err(mpsc::TryRecvError::Disconnected) => {
                self.in_flight = None;
                false
            }
        }
    }

    /// Spawns a background WinHTTP refresh if `cfg.weather_enabled` is true and interval elapsed.
    /// Does nothing (zero network activity) when `weather_enabled == false`.
    #[cfg(windows)]
    pub fn maybe_refresh(&mut self, cfg: &AppConfig, now_unix_secs: i64, force: bool) {
        if !cfg.weather_enabled {
            self.clear();
            return;
        }
        if self.in_flight.is_some() {
            return;
        }
        if !force
            && let Some(last) = self.last_fetch_attempt_secs
            && now_unix_secs.saturating_sub(last) < WEATHER_REFRESH_INTERVAL_SECS
        {
            return;
        }
        self.last_fetch_attempt_secs = Some(now_unix_secs);

        let lat = cfg.latitude;
        let lon = cfg.longitude;
        let region_label = cfg.weather_region.clone().unwrap_or_default();
        let (tx, rx) = mpsc::channel();
        self.in_flight = Some(rx);

        let _ = std::thread::Builder::new()
            .name("dland-weather".into())
            .spawn(move || {
                let res = win32::fetch_weather_blocking(lat, lon, &region_label, now_unix_secs);
                let _ = tx.send(res);
            });
    }

    #[cfg(not(windows))]
    pub fn maybe_refresh(&mut self, cfg: &AppConfig, _now_unix_secs: i64, _force: bool) {
        if !cfg.weather_enabled {
            self.clear();
        }
    }

    pub fn to_activity(&self, lang: UiLanguage) -> Option<IslandActivity> {
        let snap = self.latest.as_ref()?;
        let temp_i = snap.temperature_c.round() as i32;
        let mut act = IslandActivity::new(
            "weather:now",
            "weather",
            format!("{temp_i}° {}", snap.condition(lang)),
        );
        act.priority = if snap.outlook.raining_now || snap.outlook.starts_in_secs.is_some() {
            ActivityPriority::Normal
        } else {
            ActivityPriority::Low
        };
        act.glyph = snap.glyph.clone();
        act.subtitle = Some(snap.summary_line(lang));
        act.accent_color = Some(if snap.outlook.raining_now {
            dland_core::annotation::Rgba::rgb(0x38, 0xBD, 0xF8)
        } else {
            dland_core::annotation::Rgba::rgb(0xF5, 0x9E, 0x0B)
        });
        let (hi_from, hi_to) = dland_core::weather::highlight_range(&snap.outlook);
        act.payload = dland_core::activity::ActivityPayload::WeatherChart {
            bars: snap.outlook.bars.clone(),
            caption: Some(snap.summary_line(lang)),
            highlight_from: hi_from,
            highlight_to: hi_to,
        };
        Some(act)
    }
}

#[cfg(windows)]
pub mod win32 {
    use dland_core::weather::parse_region_text;

    use super::{
        WeatherSnapshot, build_open_meteo_url, parse_open_meteo_geocoding_json,
        parse_open_meteo_json,
    };
    use crate::http::{url_encode_component, win32::http_get_text};

    /// Fetches Open-Meteo weather using configured coords, Open-Meteo geocoding for `region_label`,
    /// or opt-in IP geolocation fallback.
    pub fn fetch_weather_blocking(
        lat: Option<f64>,
        lon: Option<f64>,
        region_label: &str,
        now_unix_secs: i64,
    ) -> Result<WeatherSnapshot, String> {
        let trimmed_region = region_label.trim();
        let (resolved_lat, resolved_lon, resolved_label) = match (lat, lon) {
            (Some(la), Some(lo)) => (la, lo, trimmed_region.to_string()),
            _ if !trimmed_region.is_empty() => resolve_region_coords(trimmed_region)
                .or_else(resolve_ip_location)
                .unwrap_or((39.9042, 116.4074, "北京".to_string())),
            _ => resolve_ip_location().unwrap_or((39.9042, 116.4074, "北京".to_string())),
        };
        let label = if !trimmed_region.is_empty() {
            trimmed_region.to_string()
        } else {
            resolved_label
        };
        let url = build_open_meteo_url(resolved_lat, resolved_lon);
        let body = http_get_text(&url, 6_000)?;
        parse_open_meteo_json(&body, &label, now_unix_secs)
    }

    fn resolve_region_coords(region_text: &str) -> Option<(f64, f64, String)> {
        let mut candidates = Vec::new();
        if let Some(parsed) = parse_region_text(region_text) {
            if let Some(last) = parsed.locals.last() {
                candidates.push(last.clone());
            }
            if let Some(first) = parsed.locals.first()
                && !candidates.contains(first)
            {
                candidates.push(first.clone());
            }
            if !candidates.contains(&parsed.province) {
                candidates.push(parsed.province);
            }
        }
        if !candidates.iter().any(|c| c == region_text) {
            candidates.insert(0, region_text.to_string());
        }
        for query in candidates {
            let enc = url_encode_component(&query);
            let url = format!(
                "https://geocoding-api.open-meteo.com/v1/search?name={enc}&count=1&language=zh&format=json"
            );
            if let Ok(body) = http_get_text(&url, 4_500)
                && let Some(hit) = parse_open_meteo_geocoding_json(&body)
            {
                return Some(hit);
            }
        }
        None
    }

    fn resolve_ip_location() -> Option<(f64, f64, String)> {
        let body = http_get_text("https://ipwho.is/", 4_500).ok()?;
        let val: serde_json::Value = serde_json::from_str(&body).ok()?;
        if val.get("success").and_then(serde_json::Value::as_bool) == Some(false) {
            return None;
        }
        let lat = val.get("latitude").and_then(serde_json::Value::as_f64)?;
        let lon = val.get("longitude").and_then(serde_json::Value::as_f64)?;
        let city = val
            .get("city")
            .and_then(serde_json::Value::as_str)
            .unwrap_or("当前位置")
            .to_string();
        Some((lat, lon, city))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_open_meteo_json_and_rain_outlook() {
        let sample = r#"{
            "current": {
                "temperature_2m": 21.6,
                "apparent_temperature": 22.1,
                "relative_humidity_2m": 64,
                "wind_speed_10m": 12.3,
                "weather_code": 61
            },
            "minutely_15": {
                "time": [1000, 1900, 2800, 3700],
                "precipitation": [0.0, 0.4, 0.8, 0.0],
                "precipitation_probability": [10, 80, 90, 20]
            }
        }"#;

        let snap = parse_open_meteo_json(sample, "辽宁省沈阳市浑南区", 1_300).unwrap();
        assert_eq!(snap.temperature_c.round() as i32, 22);
        assert_eq!(snap.humidity_pct, Some(64));
        assert_eq!(snap.condition(UiLanguage::Zh), "雨");
        assert_eq!(snap.location_label, "浑南区");
        assert!(!snap.outlook.raining_now);
        assert_eq!(snap.outlook.starts_in_secs, Some(600));

        let mut provider = WeatherProvider::new();
        provider.set_snapshot(snap);
        let act = provider.to_activity(UiLanguage::Zh).unwrap();
        assert_eq!(act.title, "22° 雨");
        assert!(act.subtitle.unwrap().contains("10 分钟后有降水"));
    }

    #[test]
    fn handles_full_96_slot_day_after_0800_and_parses_geocoding() {
        // Simulate 96 15-min slots starting at midnight (0..23:45), query at 14:30 (slot 58),
        // with rain starting at 15:00 (slot 60).
        let base = 1_700_000_000i64;
        let times: Vec<i64> = (0..96).map(|i| base + i * 900).collect();
        let precips: Vec<f64> = (0..96)
            .map(|i| if (60..=63).contains(&i) { 0.9 } else { 0.0 })
            .collect();
        let probs: Vec<i32> = (0..96)
            .map(|i| if (60..=63).contains(&i) { 85 } else { 5 })
            .collect();
        let json = serde_json::json!({
            "current": { "temperature_2m": 19.0, "weather_code": 3 },
            "minutely_15": {
                "time": times,
                "precipitation": precips,
                "precipitation_probability": probs
            }
        })
        .to_string();

        let now_1430 = base + 58 * 900;
        let snap = parse_open_meteo_json(&json, "上海市", now_1430).unwrap();
        assert!(!snap.outlook.bars.is_empty());
        assert!(snap.outlook.bars.len() <= 24);
        assert_eq!(snap.outlook.starts_in_secs, Some(1_800));
        assert_eq!(snap.outlook.duration_secs, 3_600);

        let geo = r#"{"results":[{"name":"上海市","latitude":31.2304,"longitude":121.4737}]}"#;
        let (lat, lon, name) = parse_open_meteo_geocoding_json(geo).unwrap();
        assert!((lat - 31.2304).abs() < 1e-4);
        assert!((lon - 121.4737).abs() < 1e-4);
        assert_eq!(name, "上海市");
    }

    #[test]
    fn disabled_config_clears_cached_weather() {
        let mut provider = WeatherProvider::new();
        let sample = r#"{"current":{"temperature_2m":18.0,"weather_code":0}}"#;
        provider.set_snapshot(parse_open_meteo_json(sample, "Shanghai", 100).unwrap());
        assert!(provider.latest().is_some());

        let cfg = AppConfig::default();
        assert!(!cfg.weather_enabled);
        provider.maybe_refresh(&cfg, 200, true);
        assert!(provider.latest().is_none());
    }
}
