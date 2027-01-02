//! Opt-in Open-Meteo weather provider integrated with [`dland_core::weather`].
//!
//! Strictly privacy-off by default: zero network requests are performed unless
//! `AppConfig::weather_enabled == true`.

use std::fmt;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::{AppConfig, UiLanguage};
use dland_core::weather::{PrecipSlot, RainOutlook, parse_region_text, read_outlook};

use crate::http::CancelToken;

pub const WEATHER_REFRESH_INTERVAL_SECS: i64 = 15 * 60;
pub const WEATHER_ERROR_RETRY_SECS: i64 = 60;
pub const AUTO_IP_CACHE_TTL_SECS: i64 = 6 * 3_600;
pub const AUTO_IP_FALLBACK_COOLDOWN_SECS: i64 = 120;
const DEFAULT_FALLBACK_COORDS: (f64, f64, &str) = (39.9042, 116.4074, "北京 (默认定位)");
#[cfg_attr(not(windows), allow(dead_code))]
const IP_GEOLOCATION_URLS: [&str; 2] = ["https://ipwho.is/", "https://ipapi.co/json/"];
#[cfg_attr(not(windows), allow(dead_code))]
const IP_GEOLOCATION_TIMEOUT_MS: u64 = 3_500;
const GEOCODING_BATCH_SIZE: usize = 3;
#[cfg_attr(not(windows), allow(dead_code))]
const GEOCODING_REQUEST_TIMEOUT_MS: u64 = 3_000;
#[cfg_attr(not(windows), allow(dead_code))]
const GEOCODING_TOTAL_BUDGET_MS: u64 = 9_000;
#[cfg_attr(not(windows), allow(dead_code))]
const GEOCODING_PRIORITY_GRACE_MS: u64 = 150;
#[cfg_attr(not(windows), allow(dead_code))]
const FORECAST_TIMEOUT_MS: i32 = 6_000;

/// Refresh intent for [`WeatherProvider::maybe_refresh_with_mode`].
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WeatherRefreshMode {
    /// Scheduled periodic refresh: respects interval and reuses fresh location cache.
    Scheduled,
    /// Panel expansion refresh: bypasses interval, coalesces with any in-flight request for the
    /// same location, and preserves valid `resolved_location` cache and fallback cooldown.
    ForecastOnly,
    /// Explicit relocation refresh (e.g., from Settings): clears `resolved_location` cache and
    /// fallback cooldown, cancels any in-flight request, and forces fresh location resolution.
    ForceRelocate,
}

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
        self.summary_line_with_time(lang, None)
    }

    pub fn summary_line_with_time(&self, lang: UiLanguage, updated_hhmm: Option<&str>) -> String {
        let base = if self.outlook.raining_now {
            let mins = (self.outlook.duration_secs / 60).max(1);
            match lang {
                UiLanguage::Zh => format!("正在降雨 · 预计持续约 {mins} 分钟"),
                UiLanguage::En => format!("Raining now · ~{mins}m remaining"),
            }
        } else if let Some(starts_in) = self.outlook.starts_in_secs {
            let mins = (starts_in / 60).max(1);
            match lang {
                UiLanguage::Zh => format!("约 {mins} 分钟后有降水"),
                UiLanguage::En => format!("Rain expected in ~{mins}m"),
            }
        } else {
            let mut parts: Vec<String> = Vec::with_capacity(4);
            if let Some(app) = self.apparent_temp_c {
                let app_i = app.round() as i32;
                parts.push(match lang {
                    UiLanguage::Zh => format!("体感 {app_i}°"),
                    UiLanguage::En => format!("Feels {app_i}°"),
                });
            }
            if let Some(hum) = self.humidity_pct {
                parts.push(match lang {
                    UiLanguage::Zh => format!("湿度 {hum}%"),
                    UiLanguage::En => format!("Humidity {hum}%"),
                });
            }
            if let Some(wind) = self.wind_kmh {
                let w = wind.round() as i32;
                parts.push(match lang {
                    UiLanguage::Zh => format!("风速 {w} km/h"),
                    UiLanguage::En => format!("Wind {w} km/h"),
                });
            }
            if parts.is_empty() {
                self.location_label.clone()
            } else {
                parts.join(" · ")
            }
        };
        if let Some(hhmm) = updated_hhmm.filter(|s| !s.is_empty()) {
            match lang {
                UiLanguage::Zh => format!("{base} · {hhmm} 更新"),
                UiLanguage::En => format!("{base} · {hhmm}"),
            }
        } else {
            base
        }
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

/// Builds an Open-Meteo Geocoding API URL with RFC 3986 percent-encoding and smart language selection
/// (`language=en` for ASCII-only international cities like `Tokyo`/`New York`, `language=zh` for CJK).
pub fn build_geocoding_url(query: &str, count: usize) -> String {
    let trimmed = query.trim();
    let enc = crate::http::url_encode_component(trimmed);
    let lang = if trimmed.is_ascii() { "en" } else { "zh" };
    let clamped_count = count.clamp(1, 10);
    format!(
        "https://geocoding-api.open-meteo.com/v1/search?name={enc}&count={clamped_count}&language={lang}&format=json"
    )
}

/// Parses an Open-Meteo Geocoding API response into `(latitude, longitude, display_name)`.
pub fn parse_open_meteo_geocoding_json(json_text: &str) -> Option<(f64, f64, String)> {
    select_best_geocoding_result(json_text, "")
}

/// Selects the best Open-Meteo Geocoding result for `region_text` by scoring administrative
/// hierarchy fields (`admin1`..`admin4`, `country`, `country_code`, `name`) against context
/// hints extracted from `region_text`. Falls back to the first valid result on ties.
pub fn select_best_geocoding_result(
    json_text: &str,
    region_text: &str,
) -> Option<(f64, f64, String)> {
    let root: serde_json::Value = serde_json::from_str(json_text).ok()?;
    let results = root.get("results")?.as_array()?;
    let hints = build_geocoding_context_hints(region_text);

    let mut best: Option<(usize, (f64, f64, String))> = None;
    for entry in results {
        let Some(lat) = entry
            .get("latitude")
            .and_then(serde_json::Value::as_f64)
            .filter(|v| v.is_finite() && (-90.0..=90.0).contains(v))
        else {
            continue;
        };
        let Some(lon) = entry
            .get("longitude")
            .and_then(serde_json::Value::as_f64)
            .filter(|v| v.is_finite() && (-180.0..=180.0).contains(v))
        else {
            continue;
        };
        let name = entry
            .get("name")
            .and_then(serde_json::Value::as_str)
            .unwrap_or("")
            .trim()
            .to_string();

        let mut score = 0usize;
        if !hints.is_empty() {
            let admin_fields: Vec<String> = [
                "admin1",
                "admin2",
                "admin3",
                "admin4",
                "country",
                "country_code",
            ]
            .iter()
            .filter_map(|k| entry.get(*k).and_then(serde_json::Value::as_str))
            .map(|s| s.trim().to_ascii_lowercase())
            .filter(|s| !s.is_empty())
            .collect();
            let name_lower = name.to_ascii_lowercase();
            for hint in &hints {
                if admin_fields
                    .iter()
                    .any(|f| f == hint || f.contains(hint.as_str()))
                {
                    score += 2;
                } else if name_lower == *hint || name_lower.contains(hint.as_str()) {
                    score += 1;
                }
            }
        }

        match &best {
            None => best = Some((score, (lat, lon, name))),
            Some((best_score, _)) if score > *best_score => {
                best = Some((score, (lat, lon, name)));
            }
            _ => {}
        }
    }
    best.map(|(_, hit)| hit)
}

fn build_geocoding_context_hints(region_text: &str) -> Vec<String> {
    let trimmed = region_text.trim();
    if trimmed.is_empty() {
        return Vec::new();
    }
    let mut hints = Vec::new();
    let mut push_hint = |s: &str| {
        let low = s.trim().to_ascii_lowercase();
        if low.chars().count() >= 2 && !hints.iter().any(|h| h == &low) {
            hints.push(low);
        }
    };
    if let Some(parsed) = parse_region_text(trimmed) {
        push_hint(&parsed.province);
        push_hint(parsed.province.trim_end_matches(['省', '市']));
        for local in &parsed.locals {
            push_hint(local);
            push_hint(local.trim_end_matches(['市', '区', '县', '旗']));
        }
    }
    for seg in trimmed.split([',', '，', '/', '、']) {
        push_hint(seg);
        push_hint(seg.trim().trim_end_matches(['省', '市', '区', '县']));
    }
    if !trimmed.is_ascii() {
        for seg in trimmed.split_whitespace() {
            push_hint(seg);
            push_hint(seg.trim_end_matches(['省', '市', '区', '县']));
        }
    }
    hints
}

/// Parses `https://ipwho.is/` or `https://ipapi.co/json/` response into `(lat, lon, city)`.
pub fn parse_ipwho_or_ipapi_json(json_text: &str) -> Option<(f64, f64, String)> {
    let val: serde_json::Value = serde_json::from_str(json_text).ok()?;
    if val.get("success").and_then(serde_json::Value::as_bool) == Some(false) {
        return None;
    }
    if val.get("error").and_then(serde_json::Value::as_bool) == Some(true) {
        return None;
    }
    let lat = val
        .get("latitude")
        .and_then(serde_json::Value::as_f64)
        .filter(|v| v.is_finite() && (-90.0..=90.0).contains(v))?;
    let lon = val
        .get("longitude")
        .and_then(serde_json::Value::as_f64)
        .filter(|v| v.is_finite() && (-180.0..=180.0).contains(v))?;
    let city = val
        .get("city")
        .and_then(serde_json::Value::as_str)
        .filter(|s| !s.trim().is_empty())
        .or_else(|| {
            val.get("region")
                .and_then(serde_json::Value::as_str)
                .filter(|s| !s.trim().is_empty())
        })
        .unwrap_or("当前位置")
        .trim()
        .to_string();
    Some((lat, lon, city))
}

/// Builds deduplicated Open-Meteo geocoding query candidates for Chinese and international regions.
pub fn build_geocoding_candidates(region_text: &str) -> Vec<String> {
    let trimmed = region_text.trim();
    if trimmed.is_empty() {
        return Vec::new();
    }
    let mut candidates = Vec::new();
    let mut push_unique = |s: String| {
        let t = s.trim();
        if !t.is_empty() && !candidates.iter().any(|c: &String| c == t) {
            candidates.push(t.to_string());
        }
    };
    if let Some(parsed) = parse_region_text(trimmed) {
        if let Some(last) = parsed.locals.last() {
            push_unique(last.clone());
            let stripped = last.trim_end_matches(['市', '区', '县', '旗']);
            if stripped.chars().count() >= 2 {
                push_unique(stripped.to_string());
            }
        }
        if let Some(first) = parsed.locals.first() {
            push_unique(first.clone());
            let stripped = first.trim_end_matches(['市', '区', '县']);
            if stripped.chars().count() >= 2 {
                push_unique(stripped.to_string());
            }
        }
        push_unique(parsed.province.clone());
        let stripped_prov = parsed.province.trim_end_matches(['省', '市']);
        if stripped_prov.chars().count() >= 2 {
            push_unique(stripped_prov.to_string());
        }
    }
    push_unique(trimmed.to_string());
    let stripped_raw = trimmed.trim_end_matches(['市', '区', '县']);
    if stripped_raw.chars().count() >= 2 {
        push_unique(stripped_raw.to_string());
    }
    if trimmed.contains([',', '，', '/', '、']) {
        for seg in trimmed.split([',', '，', '/', '、']) {
            let s = seg.trim();
            if s.chars().count() >= 2 {
                push_unique(s.to_string());
                let stripped = s.trim_end_matches(['省', '市', '区', '县']);
                if stripped.chars().count() >= 2 {
                    push_unique(stripped.to_string());
                }
            }
        }
    }
    if !trimmed.is_ascii() {
        let tokens: Vec<&str> = trimmed.split_whitespace().collect();
        if tokens.len() >= 2 {
            for &tok in tokens.iter().rev() {
                if tok.chars().count() >= 2 {
                    push_unique(tok.to_string());
                    let stripped = tok.trim_end_matches(['省', '市', '区', '县']);
                    if stripped.chars().count() >= 2 {
                        push_unique(stripped.to_string());
                    }
                }
            }
        }
    }
    candidates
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

#[derive(Debug, Clone, PartialEq, Eq)]
enum WeatherLocationKey {
    Region(String),
    AutoIp,
}

impl WeatherLocationKey {
    fn from_region(region: Option<&str>) -> Self {
        let trimmed = region.unwrap_or("").trim();
        if trimmed.is_empty() {
            Self::AutoIp
        } else {
            Self::Region(trimmed.to_string())
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum WeatherTargetKey {
    Explicit {
        lat_bits: u64,
        lon_bits: u64,
        region_label: String,
    },
    Resolved(WeatherLocationKey),
}

impl WeatherTargetKey {
    fn from_config(cfg: &AppConfig) -> Self {
        let region_label = cfg
            .weather_region
            .as_deref()
            .unwrap_or("")
            .trim()
            .to_string();
        if let (Some(lat), Some(lon)) = (cfg.latitude, cfg.longitude) {
            Self::Explicit {
                lat_bits: lat.to_bits(),
                lon_bits: lon.to_bits(),
                region_label,
            }
        } else {
            Self::Resolved(WeatherLocationKey::from_region(
                cfg.weather_region.as_deref(),
            ))
        }
    }

    fn resolved_key(&self) -> Option<&WeatherLocationKey> {
        match self {
            Self::Explicit { .. } => None,
            Self::Resolved(key) => Some(key),
        }
    }
}

#[derive(Debug, Clone, PartialEq)]
struct CachedWeatherLocation {
    key: WeatherLocationKey,
    lat: f64,
    lon: f64,
    resolved_label: String,
    resolved_at_secs: i64,
}

impl CachedWeatherLocation {
    fn is_fresh_for(&self, key: &WeatherLocationKey, now_unix_secs: i64) -> bool {
        if &self.key != key {
            return false;
        }
        match self.key {
            WeatherLocationKey::Region(_) => true,
            WeatherLocationKey::AutoIp => {
                now_unix_secs.saturating_sub(self.resolved_at_secs) < AUTO_IP_CACHE_TTL_SECS
            }
        }
    }
}

#[derive(Debug, Clone, PartialEq)]
struct WeatherFetchPlan {
    lat: Option<f64>,
    lon: Option<f64>,
    region_label: String,
    cached_label: Option<String>,
    /// `None` when explicit `(lat, lon)` are configured in `AppConfig`.
    location_key: Option<WeatherLocationKey>,
}

#[derive(Debug, Clone, PartialEq)]
struct WeatherFetchResult {
    snapshot: Result<WeatherSnapshot, String>,
    resolved_location: Option<CachedWeatherLocation>,
    used_ip_fallback: bool,
    executed_at_secs: i64,
}

#[cfg_attr(not(windows), allow(dead_code))]
fn execute_fetch_plan<FRegion, FIp, FHttp>(
    plan: &WeatherFetchPlan,
    now_unix_secs: i64,
    cancel: &CancelToken,
    mut resolve_region: FRegion,
    mut resolve_ip: FIp,
    mut fetch_forecast_json: FHttp,
) -> WeatherFetchResult
where
    FRegion: FnMut(&str, &CancelToken) -> Option<(f64, f64, String)>,
    FIp: FnMut(&CancelToken) -> Option<(f64, f64, String)>,
    FHttp: FnMut(&str, &CancelToken) -> Result<String, String>,
{
    if cancel.is_cancelled() {
        return WeatherFetchResult {
            snapshot: Err("cancelled".into()),
            resolved_location: None,
            used_ip_fallback: false,
            executed_at_secs: now_unix_secs,
        };
    }

    let trimmed_region = plan.region_label.trim();
    let (resolved_lat, resolved_lon, resolved_label, newly_resolved, used_ip_fallback) =
        match (plan.lat, plan.lon) {
            (Some(la), Some(lo)) => {
                let label = plan
                    .cached_label
                    .clone()
                    .unwrap_or_else(|| trimmed_region.to_string());
                (la, lo, label, None, false)
            }
            _ if !trimmed_region.is_empty() => {
                if let Some((la, lo, name)) = resolve_region(trimmed_region, cancel) {
                    let cached = plan.location_key.clone().map(|key| CachedWeatherLocation {
                        key,
                        lat: la,
                        lon: lo,
                        resolved_label: if name.is_empty() {
                            trimmed_region.to_string()
                        } else {
                            name.clone()
                        },
                        resolved_at_secs: now_unix_secs,
                    });
                    (la, lo, name, cached, false)
                } else if cancel.is_cancelled() {
                    return WeatherFetchResult {
                        snapshot: Err("cancelled".into()),
                        resolved_location: None,
                        used_ip_fallback: false,
                        executed_at_secs: now_unix_secs,
                    };
                } else {
                    return WeatherFetchResult {
                        snapshot: Err(format!("无法解析地区「{trimmed_region}」，请检查城市名称")),
                        resolved_location: None,
                        used_ip_fallback: false,
                        executed_at_secs: now_unix_secs,
                    };
                }
            }
            _ => {
                if let Some((la, lo, city)) = resolve_ip(cancel) {
                    let cached = plan.location_key.clone().map(|key| CachedWeatherLocation {
                        key,
                        lat: la,
                        lon: lo,
                        resolved_label: city.clone(),
                        resolved_at_secs: now_unix_secs,
                    });
                    (la, lo, city, cached, false)
                } else if cancel.is_cancelled() {
                    return WeatherFetchResult {
                        snapshot: Err("cancelled".into()),
                        resolved_location: None,
                        used_ip_fallback: false,
                        executed_at_secs: now_unix_secs,
                    };
                } else {
                    // Never cache the Beijing fallback so auto-location retries once network recovers.
                    (
                        DEFAULT_FALLBACK_COORDS.0,
                        DEFAULT_FALLBACK_COORDS.1,
                        DEFAULT_FALLBACK_COORDS.2.to_string(),
                        None,
                        true,
                    )
                }
            }
        };

    if cancel.is_cancelled() {
        return WeatherFetchResult {
            snapshot: Err("cancelled".into()),
            resolved_location: None,
            used_ip_fallback: false,
            executed_at_secs: now_unix_secs,
        };
    }

    let label = if !trimmed_region.is_empty() {
        trimmed_region.to_string()
    } else {
        resolved_label
    };
    let url = build_open_meteo_url(resolved_lat, resolved_lon);
    let snapshot = fetch_forecast_json(&url, cancel)
        .and_then(|body| parse_open_meteo_json(&body, &label, now_unix_secs));
    WeatherFetchResult {
        snapshot,
        resolved_location: newly_resolved,
        used_ip_fallback,
        executed_at_secs: now_unix_secs,
    }
}

/// Queries IP geolocation endpoints concurrently, returning the first valid coordinate pair and
/// immediately signalling cancellation for the sibling request.
#[cfg_attr(not(windows), allow(dead_code))]
fn resolve_ip_location_hedged<F>(
    urls: &[&'static str],
    total_budget: Duration,
    cancel: &CancelToken,
    fetch: F,
) -> Option<(f64, f64, String)>
where
    F: Fn(&str, Duration, &CancelToken) -> Result<String, String> + Send + Sync + 'static,
{
    if urls.is_empty() || cancel.is_cancelled() {
        return None;
    }

    let race_cancel = cancel.child();
    let (tx, rx) = mpsc::channel::<Option<(f64, f64, String)>>();
    let fetch = Arc::new(fetch);
    let mut spawned = 0usize;

    for &url in urls {
        let tx_clone = tx.clone();
        let fetch_clone = Arc::clone(&fetch);
        let token = race_cancel.clone();
        if thread::Builder::new()
            .name("dland-weather-ip".into())
            .spawn(move || {
                if token.is_cancelled() {
                    let _ = tx_clone.send(None);
                    return;
                }
                let hit = fetch_clone(url, total_budget, &token)
                    .ok()
                    .and_then(|body| parse_ipwho_or_ipapi_json(&body));
                let _ = tx_clone.send(hit);
            })
            .is_ok()
        {
            spawned += 1;
        }
    }
    drop(tx);

    let deadline = Instant::now() + total_budget;
    let mut remaining = spawned;
    while remaining > 0 {
        if cancel.is_cancelled() {
            race_cancel.cancel();
            return None;
        }
        let wait = deadline.saturating_duration_since(Instant::now());
        if wait.is_zero() {
            race_cancel.cancel();
            return None;
        }
        match rx.recv_timeout(wait.min(Duration::from_millis(25))) {
            Ok(Some(hit)) => {
                race_cancel.cancel();
                return Some(hit);
            }
            Ok(None) => {
                remaining -= 1;
            }
            Err(RecvTimeoutError::Timeout) => continue,
            Err(RecvTimeoutError::Disconnected) => break,
        }
    }

    race_cancel.cancel();
    None
}

type GeoHit = (f64, f64, String);

#[cfg_attr(not(windows), allow(dead_code))]
fn highest_ready_hit(results: &[Option<Option<GeoHit>>]) -> Option<GeoHit> {
    for entry in results {
        match entry {
            Some(Some(hit)) => return Some(hit.clone()),
            Some(None) => continue,
            None => return None,
        }
    }
    None
}

#[cfg_attr(not(windows), allow(dead_code))]
fn first_available_hit(results: &[Option<Option<GeoHit>>]) -> Option<GeoHit> {
    for entry in results {
        if let Some(Some(hit)) = entry {
            return Some(hit.clone());
        }
    }
    None
}

/// Resolves geocoding candidates in priority-ordered bounded batches (at most 3 concurrent
/// requests per batch). Within a batch, higher-priority candidates are preferred; once a valid
/// hit is selected, remaining in-batch requests are cancelled and subsequent batches are skipped.
#[cfg_attr(not(windows), allow(dead_code))]
#[allow(clippy::too_many_arguments)]
fn resolve_region_coords_batched<F>(
    region_text: &str,
    candidates: &[String],
    batch_size: usize,
    per_request_timeout: Duration,
    total_budget: Duration,
    priority_grace: Duration,
    cancel: &CancelToken,
    fetch: F,
) -> Option<(f64, f64, String)>
where
    F: Fn(&str, Duration, &CancelToken) -> Result<String, String> + Send + Sync + 'static,
{
    if candidates.is_empty() || cancel.is_cancelled() {
        return None;
    }

    let bounded_batch = batch_size.clamp(1, GEOCODING_BATCH_SIZE);
    let total_deadline = Instant::now() + total_budget;
    let fetch = Arc::new(fetch);
    let region_context = Arc::<str>::from(region_text);

    for chunk in candidates.chunks(bounded_batch) {
        if cancel.is_cancelled() {
            return None;
        }
        let remaining_total = total_deadline.saturating_duration_since(Instant::now());
        if remaining_total.is_zero() {
            return None;
        }
        let batch_timeout = per_request_timeout.min(remaining_total);
        let batch_deadline = Instant::now() + batch_timeout;
        let batch_cancel = cancel.child();
        let (tx, rx) = mpsc::channel::<(usize, Option<(f64, f64, String)>)>();
        let mut spawned = 0usize;

        for (idx, query) in chunk.iter().enumerate() {
            let url = build_geocoding_url(query, 5);
            let tx_clone = tx.clone();
            let fetch_clone = Arc::clone(&fetch);
            let region_clone = Arc::clone(&region_context);
            let token = batch_cancel.clone();
            if thread::Builder::new()
                .name("dland-weather-geo".into())
                .spawn(move || {
                    if token.is_cancelled() {
                        let _ = tx_clone.send((idx, None));
                        return;
                    }
                    let hit = fetch_clone(&url, batch_timeout, &token)
                        .ok()
                        .and_then(|body| select_best_geocoding_result(&body, &region_clone));
                    let _ = tx_clone.send((idx, hit));
                })
                .is_ok()
            {
                spawned += 1;
            }
        }
        drop(tx);

        let mut results: Vec<Option<Option<(f64, f64, String)>>> = vec![None; chunk.len()];
        let mut finished = 0usize;
        let mut grace_deadline: Option<Instant> = None;

        while finished < spawned {
            if cancel.is_cancelled() {
                batch_cancel.cancel();
                return None;
            }
            if let Some(best_ready) = highest_ready_hit(&results) {
                batch_cancel.cancel();
                return Some(best_ready);
            }
            let now = Instant::now();
            if let Some(gd) = grace_deadline
                && now >= gd
                && let Some(best_any) = first_available_hit(&results)
            {
                batch_cancel.cancel();
                return Some(best_any);
            }
            let effective_deadline = grace_deadline
                .map(|gd| gd.min(batch_deadline))
                .unwrap_or(batch_deadline);
            if now >= effective_deadline {
                batch_cancel.cancel();
                if let Some(best_any) = first_available_hit(&results) {
                    return Some(best_any);
                }
                break;
            }
            let wait = effective_deadline
                .saturating_duration_since(now)
                .min(Duration::from_millis(25));
            match rx.recv_timeout(wait) {
                Ok((idx, hit)) => {
                    finished += 1;
                    let got_hit = hit.is_some();
                    if idx < results.len() {
                        results[idx] = Some(hit);
                    }
                    if got_hit && grace_deadline.is_none() {
                        grace_deadline = Some(Instant::now() + priority_grace);
                    }
                }
                Err(RecvTimeoutError::Timeout) => continue,
                Err(RecvTimeoutError::Disconnected) => break,
            }
        }

        batch_cancel.cancel();
        if let Some(best_any) = first_available_hit(&results) {
            return Some(best_any);
        }
    }

    None
}

type WeatherExecutor =
    Arc<dyn Fn(&WeatherFetchPlan, i64, &CancelToken) -> WeatherFetchResult + Send + Sync>;

struct WeatherWorkerTask {
    generation: u64,
    plan: WeatherFetchPlan,
    now_unix_secs: i64,
    cancel: CancelToken,
}

struct WeatherWorkerResponse {
    generation: u64,
    result: WeatherFetchResult,
}

struct WorkerSlotState {
    pending_task: Option<WeatherWorkerTask>,
    active_cancel: Option<CancelToken>,
    shutdown: bool,
}

struct WorkerShared {
    active_generation: AtomicU64,
    state: Mutex<WorkerSlotState>,
    cv: Condvar,
}

struct WeatherWorker {
    shared: Arc<WorkerShared>,
    result_rx: Receiver<WeatherWorkerResponse>,
    join_handle: Option<JoinHandle<()>>,
}

impl WeatherWorker {
    fn spawn(executor: WeatherExecutor, initial_generation: u64) -> Option<Self> {
        let shared = Arc::new(WorkerShared {
            active_generation: AtomicU64::new(initial_generation),
            state: Mutex::new(WorkerSlotState {
                pending_task: None,
                active_cancel: None,
                shutdown: false,
            }),
            cv: Condvar::new(),
        });
        let (result_tx, result_rx) = mpsc::channel();
        let worker_shared = Arc::clone(&shared);
        let join_handle = thread::Builder::new()
            .name("dland-weather".into())
            .spawn(move || {
                loop {
                    let task = {
                        let mut guard = match worker_shared.state.lock() {
                            Ok(g) => g,
                            Err(poisoned) => poisoned.into_inner(),
                        };
                        while !guard.shutdown && guard.pending_task.is_none() {
                            guard = match worker_shared.cv.wait(guard) {
                                Ok(g) => g,
                                Err(poisoned) => poisoned.into_inner(),
                            };
                        }
                        if guard.shutdown {
                            break;
                        }
                        let Some(task) = guard.pending_task.take() else {
                            continue;
                        };
                        if task.generation
                            != worker_shared.active_generation.load(Ordering::Acquire)
                            || task.cancel.is_cancelled()
                        {
                            continue;
                        }
                        guard.active_cancel = Some(task.cancel.clone());
                        task
                    };

                    let result = executor(&task.plan, task.now_unix_secs, &task.cancel);

                    {
                        let mut guard = match worker_shared.state.lock() {
                            Ok(g) => g,
                            Err(poisoned) => poisoned.into_inner(),
                        };
                        guard.active_cancel = None;
                    }

                    if task.generation == worker_shared.active_generation.load(Ordering::Acquire)
                        && !task.cancel.is_cancelled()
                    {
                        let _ = result_tx.send(WeatherWorkerResponse {
                            generation: task.generation,
                            result,
                        });
                    }
                }
            })
            .ok()?;

        Some(Self {
            shared,
            result_rx,
            join_handle: Some(join_handle),
        })
    }

    fn cancel_in_flight(&self, new_generation: u64) {
        self.shared
            .active_generation
            .store(new_generation, Ordering::Release);
        let mut guard = match self.shared.state.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        if let Some(pending) = guard.pending_task.take() {
            pending.cancel.cancel();
        }
        if let Some(active) = &guard.active_cancel {
            active.cancel();
        }
    }

    fn submit(&self, generation: u64, plan: WeatherFetchPlan, now_unix_secs: i64) {
        self.shared
            .active_generation
            .store(generation, Ordering::Release);
        let mut guard = match self.shared.state.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        if let Some(pending) = guard.pending_task.take() {
            pending.cancel.cancel();
        }
        if let Some(active) = &guard.active_cancel {
            active.cancel();
        }
        guard.pending_task = Some(WeatherWorkerTask {
            generation,
            plan,
            now_unix_secs,
            cancel: CancelToken::new(),
        });
        self.shared.cv.notify_one();
    }

    fn shutdown_and_join(mut self, next_generation: u64) {
        self.shared
            .active_generation
            .store(next_generation, Ordering::Release);
        {
            let mut guard = match self.shared.state.lock() {
                Ok(g) => g,
                Err(poisoned) => poisoned.into_inner(),
            };
            guard.shutdown = true;
            if let Some(pending) = guard.pending_task.take() {
                pending.cancel.cancel();
            }
            if let Some(active) = guard.active_cancel.take() {
                active.cancel();
            }
            self.shared.cv.notify_all();
        }
        if let Some(handle) = self.join_handle.take() {
            let _ = handle.join();
        }
    }
}

pub struct WeatherProvider {
    latest: Option<WeatherSnapshot>,
    last_error: Option<String>,
    last_fetch_attempt_secs: Option<i64>,
    in_flight_generation: Option<u64>,
    in_flight_target: Option<WeatherTargetKey>,
    resolved_location: Option<CachedWeatherLocation>,
    active_target: Option<WeatherTargetKey>,
    ip_fallback_cooldown_until_secs: Option<i64>,
    next_generation: u64,
    worker: Option<WeatherWorker>,
    executor: Option<WeatherExecutor>,
}

impl fmt::Debug for WeatherProvider {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("WeatherProvider")
            .field("latest", &self.latest)
            .field("last_error", &self.last_error)
            .field("last_fetch_attempt_secs", &self.last_fetch_attempt_secs)
            .field("in_flight_generation", &self.in_flight_generation)
            .field("in_flight_target", &self.in_flight_target)
            .field("resolved_location", &self.resolved_location)
            .field("active_target", &self.active_target)
            .field(
                "ip_fallback_cooldown_until_secs",
                &self.ip_fallback_cooldown_until_secs,
            )
            .field("worker_running", &self.worker.is_some())
            .finish()
    }
}

impl Drop for WeatherProvider {
    fn drop(&mut self) {
        self.stop_worker();
    }
}

impl Default for WeatherProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl WeatherProvider {
    pub fn new() -> Self {
        #[cfg(windows)]
        let executor: Option<WeatherExecutor> = Some(Arc::new(win32::fetch_weather_plan_blocking));
        #[cfg(not(windows))]
        let executor: Option<WeatherExecutor> = None;

        Self {
            latest: None,
            last_error: None,
            last_fetch_attempt_secs: None,
            in_flight_generation: None,
            in_flight_target: None,
            resolved_location: None,
            active_target: None,
            ip_fallback_cooldown_until_secs: None,
            next_generation: 0,
            worker: None,
            executor,
        }
    }

    #[cfg(test)]
    fn with_executor<F>(executor: F) -> Self
    where
        F: Fn(&WeatherFetchPlan, i64, &CancelToken) -> WeatherFetchResult + Send + Sync + 'static,
    {
        let mut provider = Self::new();
        provider.executor = Some(Arc::new(executor));
        provider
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

    pub fn set_last_error(&mut self, err: Option<String>) {
        self.last_error = err;
    }

    fn bump_generation(&mut self) -> u64 {
        self.next_generation = self.next_generation.wrapping_add(1).max(1);
        self.next_generation
    }

    fn stop_worker(&mut self) {
        let generation = self.bump_generation();
        self.in_flight_generation = None;
        self.in_flight_target = None;
        if let Some(worker) = self.worker.take() {
            worker.shutdown_and_join(generation);
        }
    }

    /// Clears cached weather and stops the resident worker thread when the user disables online
    /// weather.
    pub fn clear(&mut self) {
        self.stop_worker();
        self.latest = None;
        self.last_error = None;
        self.last_fetch_attempt_secs = None;
        self.resolved_location = None;
        self.active_target = None;
        self.ip_fallback_cooldown_until_secs = None;
    }

    pub fn last_fetch_attempt_secs(&self) -> Option<i64> {
        self.last_fetch_attempt_secs
    }

    /// Unconditionally invalidates cached coordinates, snapshot, error, refresh cooldown, and any
    /// stale in-flight task for a known configuration location change, then records the new target
    /// from `cfg`.
    pub fn invalidate_for_location_change(&mut self, cfg: &AppConfig) {
        self.resolved_location = None;
        self.latest = None;
        self.last_error = None;
        self.last_fetch_attempt_secs = None;
        self.ip_fallback_cooldown_until_secs = None;
        let generation = self.bump_generation();
        self.in_flight_generation = None;
        self.in_flight_target = None;
        if let Some(worker) = &self.worker {
            worker.cancel_in_flight(generation);
        }
        self.active_target = Some(WeatherTargetKey::from_config(cfg));
    }

    /// Synchronizes desired target location with `cfg`.
    ///
    /// Returns `true` if the location target changed from a previously tracked target,
    /// in which case stale snapshot, error, cooldown timestamp, cached coordinates, and any
    /// in-flight task are immediately invalidated so the next refresh fetches the new location
    /// right away.
    pub fn sync_location_key(&mut self, cfg: &AppConfig) -> bool {
        let desired = WeatherTargetKey::from_config(cfg);
        let changed = self
            .active_target
            .as_ref()
            .is_some_and(|prev| prev != &desired);

        if changed {
            self.resolved_location = None;
            self.latest = None;
            self.last_error = None;
            self.last_fetch_attempt_secs = None;
            self.ip_fallback_cooldown_until_secs = None;
            let generation = self.bump_generation();
            self.in_flight_generation = None;
            self.in_flight_target = None;
            if let Some(worker) = &self.worker {
                worker.cancel_in_flight(generation);
            }
        } else if let Some(cached) = &self.resolved_location
            && desired.resolved_key() != Some(&cached.key)
        {
            self.resolved_location = None;
        }

        self.active_target = Some(desired);
        changed
    }

    fn prepare_fetch_plan(
        &mut self,
        cfg: &AppConfig,
        now_unix_secs: i64,
        mode: WeatherRefreshMode,
    ) -> WeatherFetchPlan {
        let region_label = cfg
            .weather_region
            .as_deref()
            .unwrap_or("")
            .trim()
            .to_string();
        let target = WeatherTargetKey::from_config(cfg);
        self.active_target = Some(target);

        if let (Some(lat), Some(lon)) = (cfg.latitude, cfg.longitude) {
            self.resolved_location = None;
            self.ip_fallback_cooldown_until_secs = None;
            return WeatherFetchPlan {
                lat: Some(lat),
                lon: Some(lon),
                region_label,
                cached_label: None,
                location_key: None,
            };
        }

        let key = WeatherLocationKey::from_region(cfg.weather_region.as_deref());

        if mode != WeatherRefreshMode::ForceRelocate {
            if let Some(cached) = &self.resolved_location
                && cached.is_fresh_for(&key, now_unix_secs)
            {
                return WeatherFetchPlan {
                    lat: Some(cached.lat),
                    lon: Some(cached.lon),
                    region_label,
                    cached_label: Some(cached.resolved_label.clone()),
                    location_key: Some(key),
                };
            }

            if key == WeatherLocationKey::AutoIp
                && self
                    .ip_fallback_cooldown_until_secs
                    .is_some_and(|until| now_unix_secs < until)
            {
                return WeatherFetchPlan {
                    lat: Some(DEFAULT_FALLBACK_COORDS.0),
                    lon: Some(DEFAULT_FALLBACK_COORDS.1),
                    region_label,
                    cached_label: Some(DEFAULT_FALLBACK_COORDS.2.to_string()),
                    location_key: Some(key),
                };
            }
        } else {
            self.ip_fallback_cooldown_until_secs = None;
        }

        self.resolved_location = None;
        WeatherFetchPlan {
            lat: None,
            lon: None,
            region_label,
            cached_label: None,
            location_key: Some(key),
        }
    }

    fn location_matches_active(&self, loc: &CachedWeatherLocation) -> bool {
        match &self.active_target {
            None => true,
            Some(target) => target.resolved_key() == Some(&loc.key),
        }
    }

    fn maybe_store_resolved_location(&mut self, resolved: Option<CachedWeatherLocation>) {
        let Some(loc) = resolved else {
            return;
        };
        if self.location_matches_active(&loc) {
            self.resolved_location = Some(loc);
        }
    }

    fn apply_fetch_result(&mut self, res: WeatherFetchResult) {
        if let Some(ref loc) = res.resolved_location
            && !self.location_matches_active(loc)
        {
            // Drop stale in-flight weather results from a previous city/location.
            return;
        }
        if res.used_ip_fallback {
            self.ip_fallback_cooldown_until_secs = Some(
                res.executed_at_secs
                    .saturating_add(AUTO_IP_FALLBACK_COOLDOWN_SECS),
            );
        } else if res.resolved_location.is_some() {
            self.ip_fallback_cooldown_until_secs = None;
        }
        match res.snapshot {
            Ok(snap) => {
                self.latest = Some(snap);
                self.last_error = None;
            }
            Err(err) => {
                self.last_error = Some(err);
            }
        }
        self.maybe_store_resolved_location(res.resolved_location);
    }

    /// Polls any finished background fetch without blocking the UI thread.
    pub fn poll_updates(&mut self) -> bool {
        let mut received = Vec::new();
        let mut disconnected = false;
        if let Some(worker) = &self.worker {
            loop {
                match worker.result_rx.try_recv() {
                    Ok(msg) => received.push(msg),
                    Err(mpsc::TryRecvError::Empty) => break,
                    Err(mpsc::TryRecvError::Disconnected) => {
                        disconnected = true;
                        break;
                    }
                }
            }
        } else {
            return false;
        }

        let mut updated = false;
        for WeatherWorkerResponse { generation, result } in received {
            if self.in_flight_generation != Some(generation) {
                continue;
            }
            self.in_flight_generation = None;
            self.in_flight_target = None;
            self.apply_fetch_result(result);
            updated = true;
        }

        if disconnected {
            self.in_flight_generation = None;
            self.in_flight_target = None;
            self.worker = None;
        }

        updated
    }

    fn dispatch_to_worker(&mut self, plan: WeatherFetchPlan, now_unix_secs: i64) {
        let Some(executor) = self.executor.clone() else {
            return;
        };
        let generation = self.bump_generation();
        if self.worker.is_none() {
            self.worker = WeatherWorker::spawn(executor, generation);
        }
        if let Some(worker) = &self.worker {
            self.in_flight_generation = Some(generation);
            self.in_flight_target = self.active_target.clone();
            worker.submit(generation, plan, now_unix_secs);
        }
    }

    /// Triggers a background weather refresh according to [`WeatherRefreshMode`].
    /// Does nothing (zero threads, zero network activity) when `cfg.weather_enabled == false`.
    pub fn maybe_refresh_with_mode(
        &mut self,
        cfg: &AppConfig,
        now_unix_secs: i64,
        mode: WeatherRefreshMode,
    ) {
        if !cfg.weather_enabled {
            self.clear();
            return;
        }
        let target_changed = self.sync_location_key(cfg);

        // Coalesce repeated scheduled or panel-expansion refreshes while a request for the same
        // target location is already in flight.
        if mode != WeatherRefreshMode::ForceRelocate
            && self.in_flight_generation.is_some()
            && self.in_flight_target == self.active_target
        {
            return;
        }

        if mode == WeatherRefreshMode::Scheduled && !target_changed {
            let interval = if self.last_error.is_some() && self.latest.is_none() {
                WEATHER_ERROR_RETRY_SECS
            } else {
                WEATHER_REFRESH_INTERVAL_SECS
            };
            if let Some(last) = self.last_fetch_attempt_secs
                && now_unix_secs.saturating_sub(last) < interval
            {
                return;
            }
        }

        if self.executor.is_none() {
            return;
        }

        self.last_fetch_attempt_secs = Some(now_unix_secs);
        let plan = self.prepare_fetch_plan(cfg, now_unix_secs, mode);
        self.dispatch_to_worker(plan, now_unix_secs);
    }

    /// Spawns or reuses the resident weather worker if `cfg.weather_enabled` is true and interval
    /// elapsed (or `force == true`). Does nothing (zero threads & zero network activity) when
    /// `weather_enabled == false`.
    pub fn maybe_refresh(&mut self, cfg: &AppConfig, now_unix_secs: i64, force: bool) {
        let mode = if force {
            WeatherRefreshMode::ForceRelocate
        } else {
            WeatherRefreshMode::Scheduled
        };
        self.maybe_refresh_with_mode(cfg, now_unix_secs, mode);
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
    use std::time::Duration;

    use super::{
        FORECAST_TIMEOUT_MS, GEOCODING_BATCH_SIZE, GEOCODING_PRIORITY_GRACE_MS,
        GEOCODING_REQUEST_TIMEOUT_MS, GEOCODING_TOTAL_BUDGET_MS, IP_GEOLOCATION_TIMEOUT_MS,
        IP_GEOLOCATION_URLS, WeatherFetchPlan, WeatherFetchResult, WeatherSnapshot,
        build_geocoding_candidates, execute_fetch_plan, resolve_ip_location_hedged,
        resolve_region_coords_batched,
    };
    use crate::http::{CancelToken, win32::http_get_text_cancellable};

    /// Fetches live Open-Meteo weather using configured coords, Open-Meteo geocoding for
    /// `region_label`, or multi-provider IP geolocation fallback.
    pub fn fetch_weather_blocking(
        lat: Option<f64>,
        lon: Option<f64>,
        region_label: &str,
        now_unix_secs: i64,
    ) -> Result<WeatherSnapshot, String> {
        let plan = WeatherFetchPlan {
            lat,
            lon,
            region_label: region_label.trim().to_string(),
            cached_label: None,
            location_key: None,
        };
        let cancel = CancelToken::new();
        fetch_weather_plan_blocking(&plan, now_unix_secs, &cancel).snapshot
    }

    pub(super) fn fetch_weather_plan_blocking(
        plan: &WeatherFetchPlan,
        now_unix_secs: i64,
        cancel: &CancelToken,
    ) -> WeatherFetchResult {
        execute_fetch_plan(
            plan,
            now_unix_secs,
            cancel,
            resolve_region_coords,
            resolve_ip_location,
            |url, token| http_get_text_cancellable(url, FORECAST_TIMEOUT_MS, None, Some(token)),
        )
    }

    fn resolve_region_coords(
        region_text: &str,
        cancel: &CancelToken,
    ) -> Option<(f64, f64, String)> {
        let candidates = build_geocoding_candidates(region_text);
        resolve_region_coords_batched(
            region_text,
            &candidates,
            GEOCODING_BATCH_SIZE,
            Duration::from_millis(GEOCODING_REQUEST_TIMEOUT_MS),
            Duration::from_millis(GEOCODING_TOTAL_BUDGET_MS),
            Duration::from_millis(GEOCODING_PRIORITY_GRACE_MS),
            cancel,
            |url, budget, token| {
                let timeout_ms = budget.as_millis().clamp(200, i32::MAX as u128) as i32;
                http_get_text_cancellable(url, timeout_ms, None, Some(token))
            },
        )
    }

    /// Queries two independent HTTPS IP geolocation providers in parallel and returns the first
    /// valid coordinate pair while cancelling the sibling request.
    fn resolve_ip_location(cancel: &CancelToken) -> Option<(f64, f64, String)> {
        resolve_ip_location_hedged(
            &IP_GEOLOCATION_URLS,
            Duration::from_millis(IP_GEOLOCATION_TIMEOUT_MS),
            cancel,
            |url, budget, token| {
                let timeout_ms = budget.as_millis().clamp(200, i32::MAX as u128) as i32;
                http_get_text_cancellable(url, timeout_ms, None, Some(token))
            },
        )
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
    fn parses_ip_geolocation_providers_and_geocoding_candidates() {
        let ipwho = r#"{"success":true,"latitude":31.2304,"longitude":121.4737,"city":"Shanghai"}"#;
        let (la, lo, city) = parse_ipwho_or_ipapi_json(ipwho).unwrap();
        assert!((la - 31.2304).abs() < 1e-4);
        assert!((lo - 121.4737).abs() < 1e-4);
        assert_eq!(city, "Shanghai");

        let ipapi_region_fallback =
            r#"{"latitude":22.5431,"longitude":114.0579,"city":"","region":"Guangdong"}"#;
        let (la2, lo2, city2) = parse_ipwho_or_ipapi_json(ipapi_region_fallback).unwrap();
        assert!((la2 - 22.5431).abs() < 1e-4);
        assert!((lo2 - 114.0579).abs() < 1e-4);
        assert_eq!(city2, "Guangdong");

        assert!(parse_ipwho_or_ipapi_json(r#"{"success":false}"#).is_none());
        assert!(parse_ipwho_or_ipapi_json(r#"{"error":true}"#).is_none());

        let cands = build_geocoding_candidates("北京市海淀区");
        assert!(cands.iter().any(|c| c == "海淀区"));
        assert!(cands.iter().any(|c| c == "海淀"));
        assert!(cands.iter().any(|c| c == "北京市"));
        assert!(cands.iter().any(|c| c == "北京"));

        let dry = parse_open_meteo_json(
            r#"{"current":{"temperature_2m":18.4,"apparent_temperature":17.2,"relative_humidity_2m":52,"wind_speed_10m":11.4,"weather_code":0}}"#,
            "杭州",
            1_000,
        )
        .unwrap();
        let line = dry.summary_line_with_time(UiLanguage::Zh, Some("15:24"));
        assert!(line.contains("体感 17°"));
        assert!(line.contains("湿度 52%"));
        assert!(line.contains("风速 11 km/h"));
        assert!(line.contains("15:24 更新"));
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

    fn attach_mock_channel(
        provider: &mut WeatherProvider,
        generation: u64,
    ) -> mpsc::Sender<WeatherWorkerResponse> {
        let (tx, rx) = mpsc::channel();
        let shared = Arc::new(WorkerShared {
            active_generation: AtomicU64::new(generation),
            state: Mutex::new(WorkerSlotState {
                pending_task: None,
                active_cancel: None,
                shutdown: false,
            }),
            cv: Condvar::new(),
        });
        provider.worker = Some(WeatherWorker {
            shared,
            result_rx: rx,
            join_handle: None,
        });
        provider.in_flight_generation = Some(generation);
        provider.next_generation = provider.next_generation.max(generation);
        tx
    }

    fn wait_for_poll_update(provider: &mut WeatherProvider, timeout: Duration) -> bool {
        let deadline = Instant::now() + timeout;
        while Instant::now() < deadline {
            if provider.poll_updates() {
                return true;
            }
            thread::sleep(Duration::from_millis(5));
        }
        provider.poll_updates()
    }

    #[test]
    fn poll_updates_handles_idle_empty_ok_err_and_disconnected_channels() {
        let mut provider = WeatherProvider::new();

        // Idle (no worker)
        assert!(!provider.poll_updates());
        assert!(provider.latest().is_none());
        assert!(provider.last_error().is_none());

        // Empty channel keeps in_flight intact and returns false
        let tx_ok = attach_mock_channel(&mut provider, 1);
        assert!(!provider.poll_updates());
        assert_eq!(provider.in_flight_generation, Some(1));

        // Ok(Ok(snap)) updates latest, clears last_error and in_flight
        provider.last_error = Some("stale error".into());
        let snap = parse_open_meteo_json(
            r#"{"current":{"temperature_2m":23.0,"weather_code":0}}"#,
            "Shanghai",
            1_000,
        )
        .unwrap();
        tx_ok
            .send(WeatherWorkerResponse {
                generation: 1,
                result: WeatherFetchResult {
                    snapshot: Ok(snap.clone()),
                    resolved_location: None,
                    used_ip_fallback: false,
                    executed_at_secs: 1_000,
                },
            })
            .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(provider.latest(), Some(&snap));
        assert!(provider.last_error().is_none());
        assert!(provider.in_flight_generation.is_none());

        // Ok(Err(err)) stores last_error, clears in_flight, and preserves prior latest
        let tx_err = attach_mock_channel(&mut provider, 2);
        tx_err
            .send(WeatherWorkerResponse {
                generation: 2,
                result: WeatherFetchResult {
                    snapshot: Err("timeout".into()),
                    resolved_location: None,
                    used_ip_fallback: false,
                    executed_at_secs: 1_010,
                },
            })
            .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(provider.last_error(), Some("timeout"));
        assert_eq!(provider.latest(), Some(&snap));
        assert!(provider.in_flight_generation.is_none());

        // Disconnected sender returns false and clears in_flight and worker
        let tx_drop = attach_mock_channel(&mut provider, 3);
        drop(tx_drop);
        assert!(!provider.poll_updates());
        assert!(provider.in_flight_generation.is_none());
        assert!(provider.worker.is_none());
    }

    #[test]
    fn region_mode_caches_resolved_coords_across_refreshes_and_forecast_retries() {
        let mut provider = WeatherProvider::new();
        let cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some(" 辽宁省沈阳市浑南区 ".into()),
            latitude: None,
            longitude: None,
            ..AppConfig::default()
        };
        let forecast_json = r#"{"current":{"temperature_2m":20.5,"weather_code":1}}"#;
        let cancel = CancelToken::new();

        let mut geocode_calls = 0usize;
        let mut ip_calls = 0usize;
        let mut forecast_calls = 0usize;

        // First refresh: cache miss -> 1 geocoding resolution + 1 forecast request
        let plan1 = provider.prepare_fetch_plan(&cfg, 1_000, WeatherRefreshMode::Scheduled);
        assert_eq!(plan1.lat, None);
        assert_eq!(plan1.lon, None);
        let res1 = execute_fetch_plan(
            &plan1,
            1_000,
            &cancel,
            |region, _| {
                geocode_calls += 1;
                assert_eq!(region, "辽宁省沈阳市浑南区");
                Some((41.72, 123.45, "浑南区".into()))
            },
            |_| {
                ip_calls += 1;
                None
            },
            |url, _| {
                forecast_calls += 1;
                assert!(url.contains("latitude=41.7200&longitude=123.4500"));
                Ok(forecast_json.into())
            },
        );
        let tx1 = attach_mock_channel(&mut provider, 1);
        tx1.send(WeatherWorkerResponse {
            generation: 1,
            result: res1,
        })
        .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(geocode_calls, 1);
        assert_eq!(ip_calls, 0);
        assert_eq!(forecast_calls, 1);
        assert_eq!(provider.latest().unwrap().location_label, "浑南区");
        assert!(provider.resolved_location.is_some());

        // Subsequent scheduled refreshes (even hours later) reuse cache with 0 geocoding calls
        for step in 1..=4 {
            let now = 1_000 + step * WEATHER_REFRESH_INTERVAL_SECS;
            let plan = provider.prepare_fetch_plan(&cfg, now, WeatherRefreshMode::Scheduled);
            assert_eq!(plan.lat, Some(41.72));
            assert_eq!(plan.lon, Some(123.45));
            let res = execute_fetch_plan(
                &plan,
                now,
                &cancel,
                |_, _| {
                    geocode_calls += 1;
                    None
                },
                |_| {
                    ip_calls += 1;
                    None
                },
                |url, _| {
                    forecast_calls += 1;
                    assert!(url.contains("latitude=41.7200&longitude=123.4500"));
                    // Simulate forecast failure on step 2, then recovery on step 3
                    if step == 2 {
                        Err("forecast timeout".into())
                    } else {
                        Ok(forecast_json.into())
                    }
                },
            );
            let generation = (step + 1) as u64;
            let tx = attach_mock_channel(&mut provider, generation);
            tx.send(WeatherWorkerResponse {
                generation,
                result: res,
            })
            .unwrap();
            assert!(provider.poll_updates());
        }

        assert_eq!(geocode_calls, 1);
        assert_eq!(ip_calls, 0);
        assert_eq!(forecast_calls, 5);
        assert_eq!(provider.latest().unwrap().location_label, "浑南区");
        assert!(provider.last_error().is_none());
    }

    #[test]
    fn region_change_and_explicit_coords_invalidate_cache_and_drop_stale_in_flight_coords() {
        let mut provider = WeatherProvider::new();
        let shanghai_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("上海市".into()),
            latitude: None,
            longitude: None,
            ..AppConfig::default()
        };
        let tokyo_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("Tokyo".into()),
            latitude: None,
            longitude: None,
            ..AppConfig::default()
        };
        let forecast_json = r#"{"current":{"temperature_2m":24.0,"weather_code":0}}"#;
        let cancel = CancelToken::new();

        // Start a Shanghai fetch, then before it finishes, switch config to Tokyo
        let shanghai_plan =
            provider.prepare_fetch_plan(&shanghai_cfg, 1_000, WeatherRefreshMode::Scheduled);
        let shanghai_res = execute_fetch_plan(
            &shanghai_plan,
            1_000,
            &cancel,
            |_, _| Some((31.2304, 121.4737, "上海市".into())),
            |_| None,
            |_, _| Ok(forecast_json.into()),
        );
        let tx_stale = attach_mock_channel(&mut provider, 1);

        // User changes weather_region to Tokyo while Shanghai request is still in flight
        assert!(provider.sync_location_key(&tokyo_cfg));
        tx_stale
            .send(WeatherWorkerResponse {
                generation: 1,
                result: shanghai_res,
            })
            .unwrap();
        // Stale generation is discarded completely (neither latest nor resolved_location updated)
        assert!(!provider.poll_updates());
        assert!(provider.latest().is_none());
        assert!(provider.resolved_location.is_none());

        // Now resolve Tokyo normally
        let tokyo_plan =
            provider.prepare_fetch_plan(&tokyo_cfg, 1_010, WeatherRefreshMode::Scheduled);
        assert_eq!(tokyo_plan.lat, None);
        let tokyo_res = execute_fetch_plan(
            &tokyo_plan,
            1_010,
            &cancel,
            |region, _| {
                assert_eq!(region, "Tokyo");
                Some((35.6762, 139.6503, "Tokyo".into()))
            },
            |_| None,
            |_, _| Ok(forecast_json.into()),
        );
        let tx_tokyo = attach_mock_channel(&mut provider, 2);
        tx_tokyo
            .send(WeatherWorkerResponse {
                generation: 2,
                result: tokyo_res,
            })
            .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(
            provider.resolved_location.as_ref().unwrap().key,
            WeatherLocationKey::Region("Tokyo".into())
        );

        // Switching to empty region (AutoIp) immediately invalidates Tokyo cache
        let auto_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("   ".into()),
            latitude: None,
            longitude: None,
            ..AppConfig::default()
        };
        let auto_plan =
            provider.prepare_fetch_plan(&auto_cfg, 1_100, WeatherRefreshMode::Scheduled);
        assert_eq!(auto_plan.lat, None);
        assert_eq!(auto_plan.lon, None);
        assert!(provider.resolved_location.is_none());

        // Explicit coordinates in config bypass and clear any cached location
        provider.resolved_location = Some(CachedWeatherLocation {
            key: WeatherLocationKey::AutoIp,
            lat: 31.23,
            lon: 121.47,
            resolved_label: "Shanghai".into(),
            resolved_at_secs: 1_100,
        });
        let explicit_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("Custom".into()),
            latitude: Some(22.5431),
            longitude: Some(114.0579),
            ..AppConfig::default()
        };
        let explicit_plan =
            provider.prepare_fetch_plan(&explicit_cfg, 1_200, WeatherRefreshMode::Scheduled);
        assert_eq!(explicit_plan.lat, Some(22.5431));
        assert_eq!(explicit_plan.lon, Some(114.0579));
        assert!(provider.resolved_location.is_none());
        let explicit_res = execute_fetch_plan(
            &explicit_plan,
            1_200,
            &cancel,
            |_, _| panic!("explicit coords must skip geocoding"),
            |_| panic!("explicit coords must skip IP geolocation"),
            |url, _| {
                assert!(url.contains("latitude=22.5431&longitude=114.0579"));
                Ok(forecast_json.into())
            },
        );
        assert!(explicit_res.resolved_location.is_none());
        assert_eq!(explicit_res.snapshot.unwrap().location_label, "Custom");
        // Stale auto-resolved location is also ignored when explicit coords are active
        provider.maybe_store_resolved_location(Some(CachedWeatherLocation {
            key: WeatherLocationKey::AutoIp,
            lat: 31.23,
            lon: 121.47,
            resolved_label: "Shanghai".into(),
            resolved_at_secs: 1_200,
        }));
        assert!(provider.resolved_location.is_none());

        // Geocoding failure returns an error and caches nothing
        let unknown_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("未知火星城市".into()),
            latitude: None,
            longitude: None,
            ..AppConfig::default()
        };
        let unknown_plan =
            provider.prepare_fetch_plan(&unknown_cfg, 1_250, WeatherRefreshMode::Scheduled);
        let unknown_res = execute_fetch_plan(
            &unknown_plan,
            1_250,
            &cancel,
            |_, _| None,
            |_| None,
            |_, _| Ok(forecast_json.into()),
        );
        assert!(unknown_res.resolved_location.is_none());
        assert!(unknown_res.snapshot.unwrap_err().contains("未知火星城市"));

        // clear() also removes resolved_location and active_target
        provider.resolved_location = Some(CachedWeatherLocation {
            key: WeatherLocationKey::AutoIp,
            lat: 31.23,
            lon: 121.47,
            resolved_label: "Shanghai".into(),
            resolved_at_secs: 1_200,
        });
        provider.clear();
        assert!(provider.resolved_location.is_none());
        assert!(provider.active_target.is_none());
    }

    #[test]
    fn auto_ip_mode_caches_within_ttl_refreshes_on_expiry_or_force_and_never_caches_fallback() {
        let mut provider = WeatherProvider::new();
        let cfg = AppConfig {
            weather_enabled: true,
            weather_region: None,
            latitude: None,
            longitude: None,
            ..AppConfig::default()
        };
        let forecast_json = r#"{"current":{"temperature_2m":19.0,"weather_code":2}}"#;
        let cancel = CancelToken::new();

        let mut ip_calls = 0usize;
        let mut forecast_calls = 0usize;

        // 1. IP lookup fails -> falls back to Beijing default, MUST NOT cache
        let plan_fallback =
            provider.prepare_fetch_plan(&cfg, 10_000, WeatherRefreshMode::Scheduled);
        let res_fallback = execute_fetch_plan(
            &plan_fallback,
            10_000,
            &cancel,
            |_, _| None,
            |_| {
                ip_calls += 1;
                None
            },
            |url, _| {
                forecast_calls += 1;
                assert!(url.contains("latitude=39.9042&longitude=116.4074"));
                Ok(forecast_json.into())
            },
        );
        assert!(res_fallback.resolved_location.is_none());
        assert!(res_fallback.used_ip_fallback);
        let tx = attach_mock_channel(&mut provider, 1);
        tx.send(WeatherWorkerResponse {
            generation: 1,
            result: res_fallback,
        })
        .unwrap();
        assert!(provider.poll_updates());
        assert!(provider.resolved_location.is_none());
        assert_eq!(provider.latest().unwrap().location_label, "北京 (默认定位)");
        assert_eq!(ip_calls, 1);

        // 1b. Within short fallback cooldown: panel expansion skips IP waterfall
        let plan_cooldown = provider.prepare_fetch_plan(
            &cfg,
            10_000 + AUTO_IP_FALLBACK_COOLDOWN_SECS - 1,
            WeatherRefreshMode::ForecastOnly,
        );
        assert_eq!(plan_cooldown.lat, Some(DEFAULT_FALLBACK_COORDS.0));
        assert_eq!(plan_cooldown.lon, Some(DEFAULT_FALLBACK_COORDS.1));

        // 2. Next refresh after cooldown retries IP lookup because fallback was not cached, then succeeds
        let t_resolve = 10_000 + WEATHER_REFRESH_INTERVAL_SECS;
        let plan_ok = provider.prepare_fetch_plan(&cfg, t_resolve, WeatherRefreshMode::Scheduled);
        assert_eq!(plan_ok.lat, None);
        let res_ok = execute_fetch_plan(
            &plan_ok,
            t_resolve,
            &cancel,
            |_, _| None,
            |_| {
                ip_calls += 1;
                Some((31.2304, 121.4737, "Shanghai".into()))
            },
            |url, _| {
                forecast_calls += 1;
                assert!(url.contains("latitude=31.2304&longitude=121.4737"));
                Ok(forecast_json.into())
            },
        );
        let tx = attach_mock_channel(&mut provider, 2);
        tx.send(WeatherWorkerResponse {
            generation: 2,
            result: res_ok,
        })
        .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(ip_calls, 2);
        assert_eq!(provider.latest().unwrap().location_label, "Shanghai");
        assert!(provider.ip_fallback_cooldown_until_secs.is_none());

        // 3. Within TTL (just before 6 hours): ForecastOnly cache hit -> 0 IP calls, preserves "Shanghai"
        let t_within_ttl = t_resolve + AUTO_IP_CACHE_TTL_SECS - 1;
        let plan_cached =
            provider.prepare_fetch_plan(&cfg, t_within_ttl, WeatherRefreshMode::ForecastOnly);
        assert_eq!(plan_cached.lat, Some(31.2304));
        assert_eq!(plan_cached.lon, Some(121.4737));
        assert_eq!(plan_cached.cached_label.as_deref(), Some("Shanghai"));
        let res_cached = execute_fetch_plan(
            &plan_cached,
            t_within_ttl,
            &cancel,
            |_, _| None,
            |_| {
                ip_calls += 1;
                None
            },
            |url, _| {
                forecast_calls += 1;
                assert!(url.contains("latitude=31.2304&longitude=121.4737"));
                Ok(forecast_json.into())
            },
        );
        let tx = attach_mock_channel(&mut provider, 3);
        tx.send(WeatherWorkerResponse {
            generation: 3,
            result: res_cached,
        })
        .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(ip_calls, 2);
        assert_eq!(provider.latest().unwrap().location_label, "Shanghai");

        // 4. At TTL boundary (6 hours elapsed): cache expires -> re-queries IP
        let t_expired = t_resolve + AUTO_IP_CACHE_TTL_SECS;
        let plan_expired =
            provider.prepare_fetch_plan(&cfg, t_expired, WeatherRefreshMode::Scheduled);
        assert_eq!(plan_expired.lat, None);
        let res_expired = execute_fetch_plan(
            &plan_expired,
            t_expired,
            &cancel,
            |_, _| None,
            |_| {
                ip_calls += 1;
                Some((30.2741, 120.1551, "Hangzhou".into()))
            },
            |url, _| {
                forecast_calls += 1;
                assert!(url.contains("latitude=30.2741&longitude=120.1551"));
                Ok(forecast_json.into())
            },
        );
        let tx = attach_mock_channel(&mut provider, 4);
        tx.send(WeatherWorkerResponse {
            generation: 4,
            result: res_expired,
        })
        .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(ip_calls, 3);
        assert_eq!(provider.latest().unwrap().location_label, "Hangzhou");

        // 5. Explicit ForceRelocate bypasses valid TTL cache and re-queries IP
        let t_force = t_expired + 60;
        let plan_force =
            provider.prepare_fetch_plan(&cfg, t_force, WeatherRefreshMode::ForceRelocate);
        assert_eq!(plan_force.lat, None);
        let res_force = execute_fetch_plan(
            &plan_force,
            t_force,
            &cancel,
            |_, _| None,
            |_| {
                ip_calls += 1;
                Some((22.5431, 114.0579, "Shenzhen".into()))
            },
            |url, _| {
                forecast_calls += 1;
                assert!(url.contains("latitude=22.5431&longitude=114.0579"));
                Ok(forecast_json.into())
            },
        );
        let tx = attach_mock_channel(&mut provider, 5);
        tx.send(WeatherWorkerResponse {
            generation: 5,
            result: res_force,
        })
        .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(ip_calls, 4);
        assert_eq!(forecast_calls, 5);
        assert_eq!(provider.latest().unwrap().location_label, "Shenzhen");
    }

    #[test]
    fn parse_open_meteo_json_and_geocoding_cover_error_and_fallback_paths() {
        // Malformed JSON
        let bad_json = parse_open_meteo_json("{not valid", "Shanghai", 100);
        assert!(bad_json.is_err());
        assert!(bad_json.unwrap_err().contains("weather JSON"));

        // Missing current block
        let no_current = parse_open_meteo_json(r#"{"hourly":{}}"#, "Shanghai", 100);
        assert_eq!(no_current.unwrap_err(), "missing current block");

        // Missing temperature_2m
        let no_temp = parse_open_meteo_json(r#"{"current":{"weather_code":0}}"#, "Shanghai", 100);
        assert_eq!(no_temp.unwrap_err(), "missing temperature_2m");

        // Fallback to hourly when minutely_15 is absent, and blank location_label -> "当前位置"
        let hourly_only = r#"{
            "current": { "temperature_2m": 15.0, "weather_code": 61 },
            "hourly": {
                "time": [1000, 4600, 8200],
                "precipitation": [0.5, 0.2, 0.0],
                "precipitation_probability": [70, 50, 10]
            }
        }"#;
        let snap = parse_open_meteo_json(hourly_only, "   ", 1_000).unwrap();
        assert_eq!(snap.location_label, "当前位置");
        assert!(snap.outlook.raining_now);

        // Geocoding error and boundary paths
        assert!(parse_open_meteo_geocoding_json("{bad").is_none());
        assert!(parse_open_meteo_geocoding_json(r#"{}"#).is_none());
        assert!(parse_open_meteo_geocoding_json(r#"{"results":[]}"#).is_none());
        assert!(
            parse_open_meteo_geocoding_json(
                r#"{"results":[{"name":"Nowhere","latitude":95.0,"longitude":10.0}]}"#
            )
            .is_none()
        );
        assert!(
            parse_open_meteo_geocoding_json(
                r#"{"results":[{"name":"Nowhere","latitude":10.0,"longitude":-185.0}]}"#
            )
            .is_none()
        );
        assert!(parse_open_meteo_geocoding_json(r#"{"results":[{"name":"NoCoords"}]}"#).is_none());

        // Missing name defaults to empty string
        let (lat, lon, name) = parse_open_meteo_geocoding_json(
            r#"{"results":[{"latitude":-33.8688,"longitude":151.2093}]}"#,
        )
        .unwrap();
        assert!((lat - (-33.8688)).abs() < 1e-4);
        assert!((lon - 151.2093).abs() < 1e-4);
        assert_eq!(name, "");
    }

    #[test]
    fn build_open_meteo_url_formats_coordinates_and_query_params() {
        let url = build_open_meteo_url(39.90421, -116.40749);
        assert!(url.starts_with("https://api.open-meteo.com/v1/forecast?"));
        assert!(url.contains("latitude=39.9042&longitude=-116.4075"));
        assert!(url.contains(
            "&current=temperature_2m,relative_humidity_2m,apparent_temperature,weather_code,wind_speed_10m"
        ));
        assert!(url.contains("&minutely_15=precipitation,precipitation_probability"));
        assert!(url.contains("&hourly=precipitation,precipitation_probability"));
        assert!(url.contains("&timeformat=unixtime&timezone=auto&forecast_days=2"));
    }

    #[test]
    fn wmo_code_summary_covers_all_ten_groups_and_unknown_default() {
        let cases: &[(i32, (&str, &str, &str))] = &[
            (0, ("晴", "Clear", "\u{E706}")),
            (1, ("大部晴朗", "Mainly Clear", "\u{E706}")),
            (2, ("多云", "Partly Cloudy", "\u{E753}")),
            (3, ("阴", "Overcast", "\u{E753}")),
            (45, ("雾", "Fog", "\u{E753}")),
            (48, ("雾", "Fog", "\u{E753}")),
            (51, ("毛毛雨", "Drizzle", "\u{E753}")),
            (57, ("毛毛雨", "Drizzle", "\u{E753}")),
            (61, ("雨", "Rain", "\u{E753}")),
            (82, ("雨", "Rain", "\u{E753}")),
            (71, ("雪", "Snow", "\u{E9CA}")),
            (86, ("雪", "Snow", "\u{E9CA}")),
            (95, ("雷暴", "Thunderstorm", "\u{E945}")),
            (99, ("雷暴", "Thunderstorm", "\u{E945}")),
            (-1, ("多云", "Cloudy", "\u{E753}")),
            (100, ("多云", "Cloudy", "\u{E753}")),
        ];

        for &(code, expected) in cases {
            assert_eq!(wmo_code_summary(code), expected, "wmo code {code}");
        }
    }

    #[test]
    fn summary_line_with_time_covers_raining_upcoming_metrics_fallback_and_languages() {
        let make_snap = |raining_now: bool,
                         duration_secs: i64,
                         starts_in_secs: Option<i64>,
                         apparent: Option<f64>,
                         humidity: Option<u8>,
                         wind: Option<f64>| WeatherSnapshot {
            temperature_c: 20.0,
            apparent_temp_c: apparent,
            humidity_pct: humidity,
            wind_kmh: wind,
            weather_code: 0,
            condition_zh: "晴".into(),
            condition_en: "Clear".into(),
            glyph: "\u{E706}".into(),
            location_label: "上海".into(),
            outlook: RainOutlook {
                raining_now,
                starts_in_secs,
                duration_secs,
                ..Default::default()
            },
            updated_unix_secs: 1_000,
        };

        // 1. Raining now (with < 60s clamped to 1m) in Zh and En, with and without timestamp.
        let raining_short = make_snap(true, 30, None, None, None, None);
        assert_eq!(
            raining_short.summary_line(UiLanguage::Zh),
            "正在降雨 · 预计持续约 1 分钟"
        );
        assert_eq!(
            raining_short.summary_line(UiLanguage::En),
            "Raining now · ~1m remaining"
        );
        let raining_long = make_snap(true, 1_800, None, None, None, None);
        assert_eq!(
            raining_long.summary_line_with_time(UiLanguage::Zh, Some("08:30")),
            "正在降雨 · 预计持续约 30 分钟 · 08:30 更新"
        );
        assert_eq!(
            raining_long.summary_line_with_time(UiLanguage::En, Some("08:30")),
            "Raining now · ~30m remaining · 08:30"
        );

        // 2. Upcoming precipitation in Zh and En (including < 60s clamp to 1m).
        let upcoming = make_snap(false, 0, Some(900), None, None, None);
        assert_eq!(upcoming.summary_line(UiLanguage::Zh), "约 15 分钟后有降水");
        assert_eq!(
            upcoming.summary_line(UiLanguage::En),
            "Rain expected in ~15m"
        );
        let upcoming_soon = make_snap(false, 0, Some(20), None, None, None);
        assert_eq!(
            upcoming_soon.summary_line_with_time(UiLanguage::En, Some("")),
            "Rain expected in ~1m"
        );

        // 3. Complete metrics in Zh and En.
        let full = make_snap(false, 0, None, Some(21.6), Some(58), Some(14.4));
        assert_eq!(
            full.summary_line_with_time(UiLanguage::Zh, Some("12:00")),
            "体感 22° · 湿度 58% · 风速 14 km/h · 12:00 更新"
        );
        assert_eq!(
            full.summary_line_with_time(UiLanguage::En, Some("12:00")),
            "Feels 22° · Humidity 58% · Wind 14 km/h · 12:00"
        );

        // 4. Missing all metrics falls back to location_label.
        let bare = make_snap(false, 0, None, None, None, None);
        assert_eq!(bare.summary_line(UiLanguage::Zh), "上海");
        assert_eq!(
            bare.summary_line_with_time(UiLanguage::En, Some("09:15")),
            "上海 · 09:15"
        );
    }

    #[test]
    fn panel_expand_forecast_only_reuses_region_and_auto_ip_cache_with_zero_location_calls() {
        use std::sync::atomic::AtomicUsize;

        let geocode_calls = Arc::new(AtomicUsize::new(0));
        let ip_calls = Arc::new(AtomicUsize::new(0));
        let forecast_calls = Arc::new(AtomicUsize::new(0));

        let g = Arc::clone(&geocode_calls);
        let ip = Arc::clone(&ip_calls);
        let f = Arc::clone(&forecast_calls);

        let mut provider = WeatherProvider::with_executor(move |plan, now_unix_secs, cancel| {
            let g2 = Arc::clone(&g);
            let ip2 = Arc::clone(&ip);
            let f2 = Arc::clone(&f);
            execute_fetch_plan(
                plan,
                now_unix_secs,
                cancel,
                move |_, _| {
                    g2.fetch_add(1, Ordering::SeqCst);
                    Some((41.72, 123.45, "浑南区".into()))
                },
                move |_| {
                    ip2.fetch_add(1, Ordering::SeqCst);
                    Some((31.2304, 121.4737, "Shanghai".into()))
                },
                move |_, _| {
                    f2.fetch_add(1, Ordering::SeqCst);
                    Ok(r#"{"current":{"temperature_2m":21.0,"weather_code":0}}"#.into())
                },
            )
        });

        let region_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("辽宁省沈阳市浑南区".into()),
            ..AppConfig::default()
        };
        provider.maybe_refresh_with_mode(&region_cfg, 1_000, WeatherRefreshMode::Scheduled);
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));
        assert_eq!(geocode_calls.load(Ordering::SeqCst), 1);
        assert_eq!(forecast_calls.load(Ordering::SeqCst), 1);

        // Panel expansion (ForecastOnly) reuses cached region coords: 0 geocoding calls, +1 forecast
        provider.maybe_refresh_with_mode(&region_cfg, 1_010, WeatherRefreshMode::ForecastOnly);
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));
        assert_eq!(geocode_calls.load(Ordering::SeqCst), 1);
        assert_eq!(forecast_calls.load(Ordering::SeqCst), 2);

        // Switch to AutoIp: initial fetch resolves IP once, panel expansion reuses valid TTL cache
        let auto_cfg = AppConfig {
            weather_enabled: true,
            weather_region: None,
            ..AppConfig::default()
        };
        provider.maybe_refresh_with_mode(&auto_cfg, 2_000, WeatherRefreshMode::Scheduled);
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));
        assert_eq!(ip_calls.load(Ordering::SeqCst), 1);
        assert_eq!(forecast_calls.load(Ordering::SeqCst), 3);

        provider.maybe_refresh_with_mode(&auto_cfg, 2_030, WeatherRefreshMode::ForecastOnly);
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));
        assert_eq!(ip_calls.load(Ordering::SeqCst), 1);
        assert_eq!(forecast_calls.load(Ordering::SeqCst), 4);
    }

    #[test]
    fn single_flight_coalesces_same_location_and_discards_stale_generation_on_switch() {
        use std::sync::atomic::AtomicUsize;

        let exec_calls = Arc::new(AtomicUsize::new(0));
        let (entered_tx, entered_rx) = mpsc::channel::<String>();
        let gate = Arc::new((Mutex::new(false), Condvar::new()));

        let exec_calls_c = Arc::clone(&exec_calls);
        let gate_c = Arc::clone(&gate);
        let entered_tx = Mutex::new(entered_tx);

        let mut provider = WeatherProvider::with_executor(move |plan, now_unix_secs, _cancel| {
            let count = exec_calls_c.fetch_add(1, Ordering::SeqCst);
            let region = plan.region_label.clone();
            if let Ok(tx) = entered_tx.lock() {
                let _ = tx.send(region.clone());
            }
            if count == 0 {
                let (lock, cv) = &*gate_c;
                let mut released = lock.lock().unwrap();
                while !*released {
                    released = cv.wait(released).unwrap();
                }
            }
            let (lat, lon, label) = if region == "Tokyo" {
                (35.6762, 139.6503, "Tokyo".to_string())
            } else {
                (31.2304, 121.4737, "上海市".to_string())
            };
            let snap = parse_open_meteo_json(
                r#"{"current":{"temperature_2m":25.0,"weather_code":0}}"#,
                &label,
                now_unix_secs,
            );
            WeatherFetchResult {
                snapshot: snap,
                resolved_location: plan.location_key.clone().map(|key| CachedWeatherLocation {
                    key,
                    lat,
                    lon,
                    resolved_label: label,
                    resolved_at_secs: now_unix_secs,
                }),
                used_ip_fallback: false,
                executed_at_secs: now_unix_secs,
            }
        });

        let shanghai_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("上海市".into()),
            ..AppConfig::default()
        };
        provider.maybe_refresh_with_mode(&shanghai_cfg, 1_000, WeatherRefreshMode::Scheduled);
        assert_eq!(
            entered_rx.recv_timeout(Duration::from_secs(2)).unwrap(),
            "上海市"
        );

        // Repeated panel-expand & scheduled refreshes while same location is in flight MUST coalesce
        provider.maybe_refresh_with_mode(&shanghai_cfg, 1_001, WeatherRefreshMode::ForecastOnly);
        provider.maybe_refresh_with_mode(&shanghai_cfg, 1_002, WeatherRefreshMode::ForecastOnly);
        provider.maybe_refresh_with_mode(&shanghai_cfg, 1_003, WeatherRefreshMode::Scheduled);
        assert_eq!(exec_calls.load(Ordering::SeqCst), 1);

        // Switch region to Tokyo while Shanghai is still blocked
        let tokyo_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("Tokyo".into()),
            ..AppConfig::default()
        };
        provider.maybe_refresh_with_mode(&tokyo_cfg, 1_010, WeatherRefreshMode::ForecastOnly);

        // Release Shanghai; worker must discard stale Shanghai result and run Tokyo next
        {
            let (lock, cv) = &*gate;
            *lock.lock().unwrap() = true;
            cv.notify_all();
        }
        assert_eq!(
            entered_rx.recv_timeout(Duration::from_secs(2)).unwrap(),
            "Tokyo"
        );
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));
        assert_eq!(exec_calls.load(Ordering::SeqCst), 2);
        assert_eq!(provider.latest().unwrap().location_label, "Tokyo");
        assert_eq!(
            provider.resolved_location.as_ref().unwrap().key,
            WeatherLocationKey::Region("Tokyo".into())
        );
    }

    #[test]
    fn hedged_ip_geolocation_uses_fast_backup_without_stacking_slow_primary_timeout() {
        use std::sync::atomic::AtomicBool;

        let primary_saw_cancel = Arc::new(AtomicBool::new(false));
        let primary_saw_cancel_c = Arc::clone(&primary_saw_cancel);
        let cancel = CancelToken::new();

        let started = Instant::now();
        let hit = resolve_ip_location_hedged(
            &IP_GEOLOCATION_URLS,
            Duration::from_millis(800),
            &cancel,
            move |url, _budget, token| {
                if url.contains("ipwho.is") {
                    for _ in 0..40 {
                        if token.is_cancelled() {
                            primary_saw_cancel_c.store(true, Ordering::SeqCst);
                            return Err("cancelled".into());
                        }
                        thread::sleep(Duration::from_millis(20));
                    }
                    Err("timeout".into())
                } else {
                    thread::sleep(Duration::from_millis(30));
                    Ok(
                        r#"{"latitude":31.2304,"longitude":121.4737,"city":"Shanghai"}"#
                            .to_string(),
                    )
                }
            },
        );
        let elapsed = started.elapsed();

        let (lat, lon, city) = hit.expect("backup IP source should succeed");
        assert!((lat - 31.2304).abs() < 1e-4);
        assert!((lon - 121.4737).abs() < 1e-4);
        assert_eq!(city, "Shanghai");
        assert!(
            elapsed < Duration::from_millis(350),
            "hedged IP lookup should finish near backup latency, took {elapsed:?}"
        );

        // Give the cancelled primary thread a brief moment to observe the cancel flag
        let wait_deadline = Instant::now() + Duration::from_millis(200);
        while !primary_saw_cancel.load(Ordering::SeqCst) && Instant::now() < wait_deadline {
            thread::sleep(Duration::from_millis(5));
        }
        assert!(primary_saw_cancel.load(Ordering::SeqCst));
    }

    #[test]
    fn bounded_geocoding_respects_concurrency_limit_priority_and_skips_later_batches() {
        use std::sync::atomic::AtomicUsize;

        let candidates: Vec<String> = (0..8).map(|i| format!("cand{i}")).collect();
        let active_now = Arc::new(AtomicUsize::new(0));
        let max_concurrent = Arc::new(AtomicUsize::new(0));
        let total_started = Arc::new(AtomicUsize::new(0));
        let batch2_started = Arc::new(AtomicUsize::new(0));

        let active_c = Arc::clone(&active_now);
        let max_c = Arc::clone(&max_concurrent);
        let total_c = Arc::clone(&total_started);
        let batch2_c = Arc::clone(&batch2_started);
        let cancel = CancelToken::new();

        // Scenario 1: cand0 is slow/hanging, cand1 hits quickly -> returns cand1 after short grace
        // and skips batch 2 & 3 completely.
        let started = Instant::now();
        let hit = resolve_region_coords_batched(
            "",
            &candidates,
            GEOCODING_BATCH_SIZE,
            Duration::from_millis(600),
            Duration::from_millis(1_800),
            Duration::from_millis(60),
            &cancel,
            move |url, _budget, token| {
                total_c.fetch_add(1, Ordering::SeqCst);
                let cur = active_c.fetch_add(1, Ordering::SeqCst) + 1;
                max_c.fetch_max(cur, Ordering::SeqCst);
                struct Guard(Arc<AtomicUsize>);
                impl Drop for Guard {
                    fn drop(&mut self) {
                        self.0.fetch_sub(1, Ordering::SeqCst);
                    }
                }
                let _g = Guard(Arc::clone(&active_c));

                if url.contains("cand3")
                    || url.contains("cand4")
                    || url.contains("cand5")
                    || url.contains("cand6")
                    || url.contains("cand7")
                {
                    batch2_c.fetch_add(1, Ordering::SeqCst);
                }

                if url.contains("cand0") {
                    for _ in 0..30 {
                        if token.is_cancelled() {
                            return Err("cancelled".into());
                        }
                        thread::sleep(Duration::from_millis(20));
                    }
                    Err("timeout".into())
                } else if url.contains("cand1") {
                    thread::sleep(Duration::from_millis(20));
                    Ok(
                        r#"{"results":[{"name":"Cand1Hit","latitude":30.0,"longitude":120.0}]}"#
                            .to_string(),
                    )
                } else {
                    thread::sleep(Duration::from_millis(15));
                    Ok(r#"{"results":[]}"#.to_string())
                }
            },
        );
        let elapsed = started.elapsed();

        let (lat, lon, name) = hit.expect("cand1 should resolve");
        assert!((lat - 30.0).abs() < 1e-4);
        assert!((lon - 120.0).abs() < 1e-4);
        assert_eq!(name, "Cand1Hit");
        assert!(max_concurrent.load(Ordering::SeqCst) <= GEOCODING_BATCH_SIZE);
        assert_eq!(batch2_started.load(Ordering::SeqCst), 0);
        assert!(
            elapsed < Duration::from_millis(350),
            "bounded geocoding should not wait for hung cand0, took {elapsed:?}"
        );

        // Scenario 2: cand1 returns first (10ms), but higher-priority cand0 returns within grace (30ms) -> cand0 wins!
        let hit_priority = resolve_region_coords_batched(
            "",
            &candidates[..3],
            GEOCODING_BATCH_SIZE,
            Duration::from_millis(500),
            Duration::from_millis(1_500),
            Duration::from_millis(120),
            &cancel,
            |url, _budget, _token| {
                if url.contains("cand0") {
                    thread::sleep(Duration::from_millis(30));
                    Ok(
                        r#"{"results":[{"name":"HighPriority","latitude":41.7,"longitude":123.4}]}"#
                            .to_string(),
                    )
                } else if url.contains("cand1") {
                    thread::sleep(Duration::from_millis(10));
                    Ok(
                        r#"{"results":[{"name":"LowerPriority","latitude":31.2,"longitude":121.4}]}"#
                            .to_string(),
                    )
                } else {
                    Ok(r#"{"results":[]}"#.to_string())
                }
            },
        );
        assert_eq!(hit_priority.unwrap().2, "HighPriority");
    }

    #[test]
    fn worker_lifecycle_is_lazy_reuses_resident_thread_and_shuts_down_on_clear_or_drop() {
        let thread_ids = Arc::new(Mutex::new(Vec::<(thread::ThreadId, Option<String>)>::new()));
        let ids_c = Arc::clone(&thread_ids);

        let mut provider = WeatherProvider::with_executor(move |plan, now_unix_secs, cancel| {
            let cur = thread::current();
            ids_c
                .lock()
                .unwrap()
                .push((cur.id(), cur.name().map(ToOwned::to_owned)));
            execute_fetch_plan(
                plan,
                now_unix_secs,
                cancel,
                |_, _| Some((31.2304, 121.4737, "上海市".into())),
                |_| None,
                |_, _| Ok(r#"{"current":{"temperature_2m":20.0,"weather_code":0}}"#.into()),
            )
        });

        // weather_enabled == false MUST NOT spawn a worker thread
        let disabled_cfg = AppConfig::default();
        provider.maybe_refresh_with_mode(&disabled_cfg, 1_000, WeatherRefreshMode::ForecastOnly);
        assert!(provider.worker.is_none());
        assert!(thread_ids.lock().unwrap().is_empty());

        // First enabled refresh lazily starts one resident "dland-weather" worker thread
        let enabled_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("上海市".into()),
            ..AppConfig::default()
        };
        provider.maybe_refresh_with_mode(&enabled_cfg, 1_000, WeatherRefreshMode::Scheduled);
        assert!(provider.worker.is_some());
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));

        // Subsequent refreshes reuse the exact same resident worker thread
        provider.maybe_refresh_with_mode(&enabled_cfg, 1_010, WeatherRefreshMode::ForecastOnly);
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));

        {
            let recorded = thread_ids.lock().unwrap();
            assert_eq!(recorded.len(), 2);
            assert_eq!(recorded[0].0, recorded[1].0);
            assert_eq!(recorded[0].1.as_deref(), Some("dland-weather"));
        }

        // clear() stops and joins the worker cleanly
        provider.clear();
        assert!(provider.worker.is_none());
        assert!(provider.in_flight_generation.is_none());

        // Re-enabling starts a fresh worker, and Drop stops & joins it cleanly
        provider.maybe_refresh_with_mode(&enabled_cfg, 2_000, WeatherRefreshMode::ForecastOnly);
        assert!(provider.worker.is_some());
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));
        assert!(format!("{provider:?}").contains("WeatherProvider"));
        drop(provider);
    }

    #[test]
    fn covers_cancellation_throttling_explicit_coord_switch_and_multibatch_fallthrough() {
        use std::sync::atomic::AtomicUsize;

        // 1. Pre-cancelled and mid-flight cancelled execute_fetch_plan paths
        let cancelled = CancelToken::new();
        cancelled.cancel();
        let dummy_plan = WeatherFetchPlan {
            lat: None,
            lon: None,
            region_label: "上海".into(),
            cached_label: None,
            location_key: Some(WeatherLocationKey::Region("上海".into())),
        };
        let res_pre = execute_fetch_plan(
            &dummy_plan,
            1_000,
            &cancelled,
            |_, _| panic!("must not resolve when pre-cancelled"),
            |_| panic!("must not resolve IP when pre-cancelled"),
            |_, _| panic!("must not fetch forecast when pre-cancelled"),
        );
        assert_eq!(res_pre.snapshot.unwrap_err(), "cancelled");

        let mid_cancel = CancelToken::new();
        let res_region_cancel = execute_fetch_plan(
            &dummy_plan,
            1_000,
            &mid_cancel,
            |_, tok| {
                tok.cancel();
                None
            },
            |_| None,
            |_, _| panic!("must not fetch forecast after cancel"),
        );
        assert_eq!(res_region_cancel.snapshot.unwrap_err(), "cancelled");

        let ip_plan = WeatherFetchPlan {
            lat: None,
            lon: None,
            region_label: String::new(),
            cached_label: None,
            location_key: Some(WeatherLocationKey::AutoIp),
        };
        let mid_cancel_ip = CancelToken::new();
        let res_ip_cancel = execute_fetch_plan(
            &ip_plan,
            1_000,
            &mid_cancel_ip,
            |_, _| None,
            |tok| {
                tok.cancel();
                None
            },
            |_, _| panic!("must not fetch forecast after IP cancel"),
        );
        assert_eq!(res_ip_cancel.snapshot.unwrap_err(), "cancelled");

        // 2. Hedged IP: empty/cancelled/both-fail
        assert!(
            resolve_ip_location_hedged(
                &[],
                Duration::from_millis(50),
                &CancelToken::new(),
                |_, _, _| Ok(String::new())
            )
            .is_none()
        );
        assert!(
            resolve_ip_location_hedged(
                &IP_GEOLOCATION_URLS,
                Duration::from_millis(50),
                &cancelled,
                |_, _, _| Ok(String::new())
            )
            .is_none()
        );
        assert!(
            resolve_ip_location_hedged(
                &IP_GEOLOCATION_URLS,
                Duration::from_millis(100),
                &CancelToken::new(),
                |_, _, _| Err("down".into())
            )
            .is_none()
        );

        // 3. Batched geocoding: empty/cancelled/batch-1-miss-batch-2-hit/all-fail
        assert!(
            resolve_region_coords_batched(
                "",
                &[],
                3,
                Duration::from_millis(50),
                Duration::from_millis(100),
                Duration::from_millis(20),
                &CancelToken::new(),
                |_, _, _| Ok(String::new())
            )
            .is_none()
        );
        let cands: Vec<String> = (0..5).map(|i| format!("c{i}")).collect();
        assert!(
            resolve_region_coords_batched(
                "",
                &cands,
                3,
                Duration::from_millis(50),
                Duration::from_millis(100),
                Duration::from_millis(20),
                &cancelled,
                |_, _, _| Ok(String::new())
            )
            .is_none()
        );
        let hit_b2 = resolve_region_coords_batched(
            "",
            &cands,
            3,
            Duration::from_millis(200),
            Duration::from_millis(600),
            Duration::from_millis(30),
            &CancelToken::new(),
            |url, _, _| {
                if url.contains("c4") {
                    Ok(
                        r#"{"results":[{"name":"Batch2Hit","latitude":22.5,"longitude":114.0}]}"#
                            .to_string(),
                    )
                } else {
                    Ok(r#"{"results":[]}"#.to_string())
                }
            },
        );
        assert_eq!(hit_b2.unwrap().2, "Batch2Hit");
        assert!(
            resolve_region_coords_batched(
                "",
                &cands,
                3,
                Duration::from_millis(80),
                Duration::from_millis(200),
                Duration::from_millis(20),
                &CancelToken::new(),
                |_, _, _| Ok(r#"{"results":[]}"#.to_string())
            )
            .is_none()
        );

        // 4. Scheduled interval throttling + explicit coordinate change
        let calls = Arc::new(AtomicUsize::new(0));
        let calls_c = Arc::clone(&calls);
        let mut provider = WeatherProvider::with_executor(move |plan, now_unix_secs, cancel| {
            calls_c.fetch_add(1, Ordering::SeqCst);
            execute_fetch_plan(
                plan,
                now_unix_secs,
                cancel,
                |_, _| None,
                |_| None,
                |_, _| Ok(r#"{"current":{"temperature_2m":18.0,"weather_code":0}}"#.into()),
            )
        });
        let cfg1 = AppConfig {
            weather_enabled: true,
            latitude: Some(31.23),
            longitude: Some(121.47),
            ..AppConfig::default()
        };
        provider.maybe_refresh(&cfg1, 1_000, false);
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));
        assert_eq!(calls.load(Ordering::SeqCst), 1);

        // Within refresh interval -> throttled
        provider.maybe_refresh(&cfg1, 1_060, false);
        assert!(provider.in_flight_generation.is_none());
        assert_eq!(calls.load(Ordering::SeqCst), 1);

        // Changing explicit coordinates bypasses interval and triggers refresh
        let cfg2 = AppConfig {
            weather_enabled: true,
            latitude: Some(35.67),
            longitude: Some(139.65),
            ..AppConfig::default()
        };
        provider.maybe_refresh(&cfg2, 1_061, false);
        assert!(wait_for_poll_update(&mut provider, Duration::from_secs(2)));
        assert_eq!(calls.load(Ordering::SeqCst), 2);
    }

    #[test]
    fn builds_geocoding_urls_and_candidates_for_chinese_and_english_cities() {
        let bj = build_geocoding_url("北京", 5);
        assert!(bj.contains("name=%E5%8C%97%E4%BA%AC"));
        assert!(bj.contains("&count=5&language=zh&format=json"));

        let sh = build_geocoding_url("  上海 ", 5);
        assert!(sh.contains("name=%E4%B8%8A%E6%B5%B7"));
        assert!(sh.contains("&language=zh&"));

        let sz = build_geocoding_url("深圳", 5);
        assert!(sz.contains("name=%E6%B7%B1%E5%9C%B3"));
        assert!(sz.contains("&language=zh&"));

        let tokyo = build_geocoding_url("Tokyo", 5);
        assert!(tokyo.contains("name=Tokyo&count=5&language=en&format=json"));

        let ny = build_geocoding_url("New York", 99);
        assert!(ny.contains("name=New%20York&count=10&language=en&format=json"));

        let ny_us = build_geocoding_candidates("New York, US");
        assert_eq!(ny_us.first().map(String::as_str), Some("New York, US"));
        assert!(ny_us.iter().any(|c| c == "New York"));

        let gd_sz = build_geocoding_candidates("广东 深圳");
        assert!(gd_sz.iter().any(|c| c == "深圳"));
        assert!(gd_sz.iter().any(|c| c == "广东"));
    }

    #[test]
    fn select_best_geocoding_result_disambiguates_by_admin_context() {
        // Two districts named 南山区: Heilongjiang appears first, Guangdong/Shenzhen second.
        let ambiguous_zh = serde_json::json!({
            "results": [
                {
                    "name": "南山区",
                    "latitude": 47.314,
                    "longitude": 130.278,
                    "country_code": "CN",
                    "admin1": "黑龙江省",
                    "admin2": "鹤岗市"
                },
                {
                    "name": "南山区",
                    "latitude": 22.533,
                    "longitude": 113.930,
                    "country_code": "CN",
                    "admin1": "广东省",
                    "admin2": "深圳市"
                }
            ]
        })
        .to_string();

        let (lat, lon, name) = select_best_geocoding_result(&ambiguous_zh, "深圳市南山区").unwrap();
        assert!((lat - 22.533).abs() < 1e-3);
        assert!((lon - 113.930).abs() < 1e-3);
        assert_eq!(name, "南山区");

        // International city with country hint ("New York, US")
        let ambiguous_en = serde_json::json!({
            "results": [
                {
                    "name": "New York",
                    "latitude": 53.078,
                    "longitude": -0.140,
                    "country_code": "GB",
                    "admin1": "England"
                },
                {
                    "name": "New York",
                    "latitude": 40.714,
                    "longitude": -74.006,
                    "country_code": "US",
                    "admin1": "New York"
                }
            ]
        })
        .to_string();
        let (ny_lat, ny_lon, ny_name) =
            select_best_geocoding_result(&ambiguous_en, "New York, US").unwrap();
        assert!((ny_lat - 40.714).abs() < 1e-3);
        assert!((ny_lon - (-74.006)).abs() < 1e-3);
        assert_eq!(ny_name, "New York");
    }

    #[test]
    fn sync_location_key_invalidates_stale_snapshot_error_cooldown_and_rejects_stale_inflight() {
        let mut provider = WeatherProvider::new();
        let beijing_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("北京".into()),
            ..AppConfig::default()
        };
        let shanghai_cfg = AppConfig {
            weather_enabled: true,
            weather_region: Some("上海".into()),
            ..AppConfig::default()
        };
        let forecast_json = r#"{"current":{"temperature_2m":15.0,"weather_code":0}}"#;

        // First sync initializes active target without reporting a change.
        assert!(!provider.sync_location_key(&beijing_cfg));
        provider.set_snapshot(parse_open_meteo_json(forecast_json, "北京", 1_000).unwrap());
        provider.set_last_error(Some("old err".into()));
        provider.last_fetch_attempt_secs = Some(1_000);

        // Same city is a no-op and preserves snapshot/cooldown.
        assert!(!provider.sync_location_key(&beijing_cfg));
        assert!(provider.latest().is_some());
        assert_eq!(provider.last_fetch_attempt_secs(), Some(1_000));

        // Prepare a stale Beijing fetch result.
        let bj_plan =
            provider.prepare_fetch_plan(&beijing_cfg, 1_005, WeatherRefreshMode::Scheduled);
        let cancel = CancelToken::new();
        let bj_res = execute_fetch_plan(
            &bj_plan,
            1_005,
            &cancel,
            |_, _| Some((39.9042, 116.4074, "北京".into())),
            |_| None,
            |_, _| Ok(forecast_json.into()),
        );

        // Switching to Shanghai immediately invalidates snapshot, error, cooldown, and cached coords.
        assert!(provider.sync_location_key(&shanghai_cfg));
        assert!(provider.latest().is_none());
        assert!(provider.last_error().is_none());
        assert!(provider.last_fetch_attempt_secs().is_none());
        assert!(provider.resolved_location.is_none());

        // Applying a stale Beijing result after switching to Shanghai drops BOTH its coords AND snapshot.
        provider.apply_fetch_result(bj_res);
        assert!(
            provider.latest().is_none(),
            "stale Beijing snapshot must not overwrite Shanghai state"
        );
        assert!(provider.resolved_location.is_none());
    }
}
