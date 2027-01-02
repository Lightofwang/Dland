//! Opt-in Open-Meteo weather provider integrated with [`dland_core::weather`].
//!
//! Strictly privacy-off by default: zero network requests are performed unless
//! `AppConfig::weather_enabled == true`.

use std::sync::mpsc::{self, Receiver};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::{AppConfig, UiLanguage};
use dland_core::weather::{PrecipSlot, RainOutlook, parse_region_text, read_outlook};

pub const WEATHER_REFRESH_INTERVAL_SECS: i64 = 15 * 60;
pub const WEATHER_ERROR_RETRY_SECS: i64 = 60;
pub const AUTO_IP_CACHE_TTL_SECS: i64 = 6 * 3_600;
#[cfg_attr(not(windows), allow(dead_code))]
const DEFAULT_FALLBACK_COORDS: (f64, f64, &str) = (39.9042, 116.4074, "北京 (默认定位)");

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

#[derive(Debug, Clone, PartialEq)]
struct CachedWeatherLocation {
    key: WeatherLocationKey,
    lat: f64,
    lon: f64,
    resolved_label: String,
    resolved_at_secs: i64,
}

impl CachedWeatherLocation {
    #[cfg_attr(not(windows), allow(dead_code))]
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

#[cfg_attr(not(windows), allow(dead_code))]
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
}

#[cfg_attr(not(windows), allow(dead_code))]
fn execute_fetch_plan<FRegion, FIp, FHttp>(
    plan: &WeatherFetchPlan,
    now_unix_secs: i64,
    mut resolve_region: FRegion,
    mut resolve_ip: FIp,
    mut fetch_forecast_json: FHttp,
) -> WeatherFetchResult
where
    FRegion: FnMut(&str) -> Option<(f64, f64, String)>,
    FIp: FnMut() -> Option<(f64, f64, String)>,
    FHttp: FnMut(&str) -> Result<String, String>,
{
    let trimmed_region = plan.region_label.trim();
    let (resolved_lat, resolved_lon, resolved_label, newly_resolved) = match (plan.lat, plan.lon) {
        (Some(la), Some(lo)) => {
            let label = plan
                .cached_label
                .clone()
                .unwrap_or_else(|| trimmed_region.to_string());
            (la, lo, label, None)
        }
        _ if !trimmed_region.is_empty() => {
            if let Some((la, lo, name)) = resolve_region(trimmed_region) {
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
                (la, lo, name, cached)
            } else {
                return WeatherFetchResult {
                    snapshot: Err(format!("无法解析地区「{trimmed_region}」，请检查城市名称")),
                    resolved_location: None,
                };
            }
        }
        _ => {
            if let Some((la, lo, city)) = resolve_ip() {
                let cached = plan.location_key.clone().map(|key| CachedWeatherLocation {
                    key,
                    lat: la,
                    lon: lo,
                    resolved_label: city.clone(),
                    resolved_at_secs: now_unix_secs,
                });
                (la, lo, city, cached)
            } else {
                // Never cache the Beijing fallback so auto-location retries once network recovers.
                (
                    DEFAULT_FALLBACK_COORDS.0,
                    DEFAULT_FALLBACK_COORDS.1,
                    DEFAULT_FALLBACK_COORDS.2.to_string(),
                    None,
                )
            }
        }
    };

    let label = if !trimmed_region.is_empty() {
        trimmed_region.to_string()
    } else {
        resolved_label
    };
    let url = build_open_meteo_url(resolved_lat, resolved_lon);
    let snapshot = fetch_forecast_json(&url)
        .and_then(|body| parse_open_meteo_json(&body, &label, now_unix_secs));
    WeatherFetchResult {
        snapshot,
        resolved_location: newly_resolved,
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum WeatherLocationTarget {
    ExplicitCoords { lat_bits: u64, lon_bits: u64 },
    Key(WeatherLocationKey),
}

impl WeatherLocationTarget {
    fn from_config(cfg: &AppConfig) -> Self {
        if let (Some(lat), Some(lon)) = (cfg.latitude, cfg.longitude) {
            Self::ExplicitCoords {
                lat_bits: lat.to_bits(),
                lon_bits: lon.to_bits(),
            }
        } else {
            Self::Key(WeatherLocationKey::from_region(
                cfg.weather_region.as_deref(),
            ))
        }
    }

    fn matches_key(&self, key: &WeatherLocationKey) -> bool {
        matches!(self, Self::Key(expected) if expected == key)
    }
}

#[derive(Debug)]
pub struct WeatherProvider {
    latest: Option<WeatherSnapshot>,
    last_error: Option<String>,
    last_fetch_attempt_secs: Option<i64>,
    in_flight: Option<Receiver<WeatherFetchResult>>,
    resolved_location: Option<CachedWeatherLocation>,
    /// Tracks the latest desired location target (explicit coords, named region, or auto-IP).
    active_location_key: Option<WeatherLocationTarget>,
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
            resolved_location: None,
            active_location_key: None,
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

    pub fn set_last_error(&mut self, err: Option<String>) {
        self.last_error = err;
    }

    /// Clears cached weather when the user disables online weather.
    pub fn clear(&mut self) {
        self.latest = None;
        self.last_error = None;
        self.last_fetch_attempt_secs = None;
        self.in_flight = None;
        self.resolved_location = None;
        self.active_location_key = None;
    }

    pub fn last_fetch_attempt_secs(&self) -> Option<i64> {
        self.last_fetch_attempt_secs
    }

    /// Unconditionally invalidates cached coordinates, snapshot, error, and refresh cooldown
    /// for a known configuration location change, then records the new target from `cfg`.
    pub fn invalidate_for_location_change(&mut self, cfg: &AppConfig) {
        self.resolved_location = None;
        self.latest = None;
        self.last_error = None;
        self.last_fetch_attempt_secs = None;
        self.active_location_key = Some(WeatherLocationTarget::from_config(cfg));
    }

    /// Synchronizes the desired weather location target with `cfg`.
    ///
    /// Returns `true` if the location target changed from a previously tracked target,
    /// in which case stale snapshot, error, cooldown timestamp, and cached coordinates
    /// are immediately invalidated so the next refresh fetches the new location right away.
    pub fn sync_location_key(&mut self, cfg: &AppConfig) -> bool {
        let desired = WeatherLocationTarget::from_config(cfg);
        let changed = self
            .active_location_key
            .as_ref()
            .is_some_and(|prev| prev != &desired);
        if changed {
            self.resolved_location = None;
            self.latest = None;
            self.last_error = None;
            self.last_fetch_attempt_secs = None;
        } else if let Some(cached) = &self.resolved_location
            && !desired.matches_key(&cached.key)
        {
            self.resolved_location = None;
        }
        self.active_location_key = Some(desired);
        changed
    }

    #[cfg_attr(not(windows), allow(dead_code))]
    fn prepare_fetch_plan(
        &mut self,
        cfg: &AppConfig,
        now_unix_secs: i64,
        force: bool,
    ) -> WeatherFetchPlan {
        let region_label = cfg
            .weather_region
            .as_deref()
            .unwrap_or("")
            .trim()
            .to_string();
        if let (Some(lat), Some(lon)) = (cfg.latitude, cfg.longitude) {
            self.resolved_location = None;
            self.active_location_key = Some(WeatherLocationTarget::ExplicitCoords {
                lat_bits: lat.to_bits(),
                lon_bits: lon.to_bits(),
            });
            return WeatherFetchPlan {
                lat: Some(lat),
                lon: Some(lon),
                region_label,
                cached_label: None,
                location_key: None,
            };
        }

        let key = WeatherLocationKey::from_region(cfg.weather_region.as_deref());
        self.active_location_key = Some(WeatherLocationTarget::Key(key.clone()));

        if !force
            && let Some(cached) = &self.resolved_location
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
        match &self.active_location_key {
            None => true,
            Some(target) => target.matches_key(&loc.key),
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

    /// Polls any finished background fetch without blocking the UI thread.
    pub fn poll_updates(&mut self) -> bool {
        let Some(rx) = &self.in_flight else {
            return false;
        };
        match rx.try_recv() {
            Ok(WeatherFetchResult {
                snapshot,
                resolved_location,
            }) => {
                self.in_flight = None;
                if let Some(ref loc) = resolved_location
                    && !self.location_matches_active(loc)
                {
                    // Drop stale in-flight weather results from a previous city/location.
                    return true;
                }
                match snapshot {
                    Ok(snap) => {
                        self.latest = Some(snap);
                        self.last_error = None;
                    }
                    Err(err) => {
                        self.last_error = Some(err);
                    }
                }
                self.maybe_store_resolved_location(resolved_location);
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
        let location_changed = self.sync_location_key(cfg);
        let force_effective = force || location_changed;
        if !force_effective && self.in_flight.is_some() {
            return;
        }
        let interval = if self.last_error.is_some() && self.latest.is_none() {
            WEATHER_ERROR_RETRY_SECS
        } else {
            WEATHER_REFRESH_INTERVAL_SECS
        };
        if !force_effective
            && let Some(last) = self.last_fetch_attempt_secs
            && now_unix_secs.saturating_sub(last) < interval
        {
            return;
        }
        self.last_fetch_attempt_secs = Some(now_unix_secs);

        let plan = self.prepare_fetch_plan(cfg, now_unix_secs, force_effective);
        let (tx, rx) = mpsc::channel();
        self.in_flight = Some(rx);

        let _ = std::thread::Builder::new()
            .name("dland-weather".into())
            .spawn(move || {
                let res = win32::fetch_weather_plan_blocking(&plan, now_unix_secs);
                let _ = tx.send(res);
            });
    }

    #[cfg(not(windows))]
    pub fn maybe_refresh(&mut self, cfg: &AppConfig, _now_unix_secs: i64, _force: bool) {
        if !cfg.weather_enabled {
            self.clear();
            return;
        }
        let _ = self.sync_location_key(cfg);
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
    use super::{
        WeatherFetchPlan, WeatherFetchResult, WeatherSnapshot, build_geocoding_candidates,
        build_geocoding_url, execute_fetch_plan, parse_ipwho_or_ipapi_json,
        select_best_geocoding_result,
    };
    use crate::http::win32::http_get_text;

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
        fetch_weather_plan_blocking(&plan, now_unix_secs).snapshot
    }

    pub(super) fn fetch_weather_plan_blocking(
        plan: &WeatherFetchPlan,
        now_unix_secs: i64,
    ) -> WeatherFetchResult {
        execute_fetch_plan(
            plan,
            now_unix_secs,
            resolve_region_coords,
            resolve_ip_location,
            |url| http_get_text(url, 6_000),
        )
    }

    fn resolve_region_coords(region_text: &str) -> Option<(f64, f64, String)> {
        let candidates = build_geocoding_candidates(region_text);
        for query in candidates {
            let url = build_geocoding_url(&query, 5);
            if let Ok(body) = http_get_text(&url, 4_500)
                && let Some(hit) = select_best_geocoding_result(&body, region_text)
            {
                return Some(hit);
            }
        }
        None
    }

    /// Tries two independent HTTPS IP geolocation providers so auto-location works
    /// reliably over TLS without silently sticking to Beijing.
    fn resolve_ip_location() -> Option<(f64, f64, String)> {
        if let Ok(body) = http_get_text("https://ipwho.is/", 3_500)
            && let Some(hit) = parse_ipwho_or_ipapi_json(&body)
        {
            return Some(hit);
        }
        if let Ok(body) = http_get_text("https://ipapi.co/json/", 3_500)
            && let Some(hit) = parse_ipwho_or_ipapi_json(&body)
        {
            return Some(hit);
        }
        None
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

    #[test]
    fn poll_updates_handles_idle_empty_ok_err_and_disconnected_channels() {
        let mut provider = WeatherProvider::new();

        // Idle (no in-flight receiver)
        assert!(!provider.poll_updates());
        assert!(provider.latest().is_none());
        assert!(provider.last_error().is_none());

        // Empty channel keeps in_flight intact and returns false
        let (tx_ok, rx_ok) = mpsc::channel();
        provider.in_flight = Some(rx_ok);
        assert!(!provider.poll_updates());
        assert!(provider.in_flight.is_some());

        // Ok(Ok(snap)) updates latest, clears last_error and in_flight
        provider.last_error = Some("stale error".into());
        let snap = parse_open_meteo_json(
            r#"{"current":{"temperature_2m":23.0,"weather_code":0}}"#,
            "Shanghai",
            1_000,
        )
        .unwrap();
        tx_ok
            .send(WeatherFetchResult {
                snapshot: Ok(snap.clone()),
                resolved_location: None,
            })
            .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(provider.latest(), Some(&snap));
        assert!(provider.last_error().is_none());
        assert!(provider.in_flight.is_none());

        // Ok(Err(err)) stores last_error, clears in_flight, and preserves prior latest
        let (tx_err, rx_err) = mpsc::channel();
        provider.in_flight = Some(rx_err);
        tx_err
            .send(WeatherFetchResult {
                snapshot: Err("timeout".into()),
                resolved_location: None,
            })
            .unwrap();
        assert!(provider.poll_updates());
        assert_eq!(provider.last_error(), Some("timeout"));
        assert_eq!(provider.latest(), Some(&snap));
        assert!(provider.in_flight.is_none());

        // Disconnected sender returns false and clears in_flight
        let (tx_drop, rx_drop) = mpsc::channel::<WeatherFetchResult>();
        drop(tx_drop);
        provider.in_flight = Some(rx_drop);
        assert!(!provider.poll_updates());
        assert!(provider.in_flight.is_none());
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

        let mut geocode_calls = 0usize;
        let mut ip_calls = 0usize;
        let mut forecast_calls = 0usize;

        // First refresh: cache miss -> 1 geocoding resolution + 1 forecast request
        let plan1 = provider.prepare_fetch_plan(&cfg, 1_000, false);
        assert_eq!(plan1.lat, None);
        assert_eq!(plan1.lon, None);
        let res1 = execute_fetch_plan(
            &plan1,
            1_000,
            |region| {
                geocode_calls += 1;
                assert_eq!(region, "辽宁省沈阳市浑南区");
                Some((41.72, 123.45, "浑南区".into()))
            },
            || {
                ip_calls += 1;
                None
            },
            |url| {
                forecast_calls += 1;
                assert!(url.contains("latitude=41.7200&longitude=123.4500"));
                Ok(forecast_json.into())
            },
        );
        let (tx1, rx1) = mpsc::channel();
        provider.in_flight = Some(rx1);
        tx1.send(res1).unwrap();
        assert!(provider.poll_updates());
        assert_eq!(geocode_calls, 1);
        assert_eq!(ip_calls, 0);
        assert_eq!(forecast_calls, 1);
        assert_eq!(provider.latest().unwrap().location_label, "浑南区");
        assert!(provider.resolved_location.is_some());

        // Subsequent scheduled refreshes (even hours later) reuse cache with 0 geocoding calls
        for step in 1..=4 {
            let now = 1_000 + step * WEATHER_REFRESH_INTERVAL_SECS;
            let plan = provider.prepare_fetch_plan(&cfg, now, false);
            assert_eq!(plan.lat, Some(41.72));
            assert_eq!(plan.lon, Some(123.45));
            let res = execute_fetch_plan(
                &plan,
                now,
                |_| {
                    geocode_calls += 1;
                    None
                },
                || {
                    ip_calls += 1;
                    None
                },
                |url| {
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
            let (tx, rx) = mpsc::channel();
            provider.in_flight = Some(rx);
            tx.send(res).unwrap();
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

        // Start a Shanghai fetch, then before it finishes, switch config to Tokyo
        let shanghai_plan = provider.prepare_fetch_plan(&shanghai_cfg, 1_000, false);
        let shanghai_res = execute_fetch_plan(
            &shanghai_plan,
            1_000,
            |_| Some((31.2304, 121.4737, "上海市".into())),
            || None,
            |_| Ok(forecast_json.into()),
        );
        let (tx_stale, rx_stale) = mpsc::channel();
        provider.in_flight = Some(rx_stale);

        // User changes weather_region to Tokyo while Shanghai request is still in flight
        provider.sync_location_key(&tokyo_cfg);
        tx_stale.send(shanghai_res).unwrap();
        assert!(provider.poll_updates());
        // Stale Shanghai coordinates MUST NOT be cached under Tokyo config
        assert!(provider.resolved_location.is_none());

        // Now resolve Tokyo normally
        let tokyo_plan = provider.prepare_fetch_plan(&tokyo_cfg, 1_010, false);
        assert_eq!(tokyo_plan.lat, None);
        let tokyo_res = execute_fetch_plan(
            &tokyo_plan,
            1_010,
            |region| {
                assert_eq!(region, "Tokyo");
                Some((35.6762, 139.6503, "Tokyo".into()))
            },
            || None,
            |_| Ok(forecast_json.into()),
        );
        let (tx_tokyo, rx_tokyo) = mpsc::channel();
        provider.in_flight = Some(rx_tokyo);
        tx_tokyo.send(tokyo_res).unwrap();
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
        let auto_plan = provider.prepare_fetch_plan(&auto_cfg, 1_100, false);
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
        let explicit_plan = provider.prepare_fetch_plan(&explicit_cfg, 1_200, false);
        assert_eq!(explicit_plan.lat, Some(22.5431));
        assert_eq!(explicit_plan.lon, Some(114.0579));
        assert!(provider.resolved_location.is_none());
        let explicit_res = execute_fetch_plan(
            &explicit_plan,
            1_200,
            |_| panic!("explicit coords must skip geocoding"),
            || panic!("explicit coords must skip IP geolocation"),
            |url| {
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
        let unknown_plan = provider.prepare_fetch_plan(&unknown_cfg, 1_250, false);
        let unknown_res = execute_fetch_plan(
            &unknown_plan,
            1_250,
            |_| None,
            || None,
            |_| Ok(forecast_json.into()),
        );
        assert!(unknown_res.resolved_location.is_none());
        assert!(unknown_res.snapshot.unwrap_err().contains("未知火星城市"));

        // clear() also removes resolved_location and active_location_key
        provider.resolved_location = Some(CachedWeatherLocation {
            key: WeatherLocationKey::AutoIp,
            lat: 31.23,
            lon: 121.47,
            resolved_label: "Shanghai".into(),
            resolved_at_secs: 1_200,
        });
        provider.clear();
        assert!(provider.resolved_location.is_none());
        assert!(provider.active_location_key.is_none());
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

        let mut ip_calls = 0usize;
        let mut forecast_calls = 0usize;

        // 1. IP lookup fails -> falls back to Beijing default, MUST NOT cache
        let plan_fallback = provider.prepare_fetch_plan(&cfg, 10_000, false);
        let res_fallback = execute_fetch_plan(
            &plan_fallback,
            10_000,
            |_| None,
            || {
                ip_calls += 1;
                None
            },
            |url| {
                forecast_calls += 1;
                assert!(url.contains("latitude=39.9042&longitude=116.4074"));
                Ok(forecast_json.into())
            },
        );
        assert!(res_fallback.resolved_location.is_none());
        let (tx, rx) = mpsc::channel();
        provider.in_flight = Some(rx);
        tx.send(res_fallback).unwrap();
        assert!(provider.poll_updates());
        assert!(provider.resolved_location.is_none());
        assert_eq!(provider.latest().unwrap().location_label, "北京 (默认定位)");
        assert_eq!(ip_calls, 1);

        // 2. Next refresh retries IP lookup because fallback was not cached, then succeeds
        let t_resolve = 10_000 + WEATHER_REFRESH_INTERVAL_SECS;
        let plan_ok = provider.prepare_fetch_plan(&cfg, t_resolve, false);
        assert_eq!(plan_ok.lat, None);
        let res_ok = execute_fetch_plan(
            &plan_ok,
            t_resolve,
            |_| None,
            || {
                ip_calls += 1;
                Some((31.2304, 121.4737, "Shanghai".into()))
            },
            |url| {
                forecast_calls += 1;
                assert!(url.contains("latitude=31.2304&longitude=121.4737"));
                Ok(forecast_json.into())
            },
        );
        let (tx, rx) = mpsc::channel();
        provider.in_flight = Some(rx);
        tx.send(res_ok).unwrap();
        assert!(provider.poll_updates());
        assert_eq!(ip_calls, 2);
        assert_eq!(provider.latest().unwrap().location_label, "Shanghai");

        // 3. Within TTL (just before 6 hours): cache hit -> 0 IP calls, preserves "Shanghai" label
        let t_within_ttl = t_resolve + AUTO_IP_CACHE_TTL_SECS - 1;
        let plan_cached = provider.prepare_fetch_plan(&cfg, t_within_ttl, false);
        assert_eq!(plan_cached.lat, Some(31.2304));
        assert_eq!(plan_cached.lon, Some(121.4737));
        assert_eq!(plan_cached.cached_label.as_deref(), Some("Shanghai"));
        let res_cached = execute_fetch_plan(
            &plan_cached,
            t_within_ttl,
            |_| None,
            || {
                ip_calls += 1;
                None
            },
            |url| {
                forecast_calls += 1;
                assert!(url.contains("latitude=31.2304&longitude=121.4737"));
                Ok(forecast_json.into())
            },
        );
        let (tx, rx) = mpsc::channel();
        provider.in_flight = Some(rx);
        tx.send(res_cached).unwrap();
        assert!(provider.poll_updates());
        assert_eq!(ip_calls, 2);
        assert_eq!(provider.latest().unwrap().location_label, "Shanghai");

        // 4. At TTL boundary (6 hours elapsed): cache expires -> re-queries IP
        let t_expired = t_resolve + AUTO_IP_CACHE_TTL_SECS;
        let plan_expired = provider.prepare_fetch_plan(&cfg, t_expired, false);
        assert_eq!(plan_expired.lat, None);
        let res_expired = execute_fetch_plan(
            &plan_expired,
            t_expired,
            |_| None,
            || {
                ip_calls += 1;
                Some((30.2741, 120.1551, "Hangzhou".into()))
            },
            |url| {
                forecast_calls += 1;
                assert!(url.contains("latitude=30.2741&longitude=120.1551"));
                Ok(forecast_json.into())
            },
        );
        let (tx, rx) = mpsc::channel();
        provider.in_flight = Some(rx);
        tx.send(res_expired).unwrap();
        assert!(provider.poll_updates());
        assert_eq!(ip_calls, 3);
        assert_eq!(provider.latest().unwrap().location_label, "Hangzhou");

        // 5. Force refresh bypasses valid TTL cache and re-queries IP
        let t_force = t_expired + 60;
        let plan_force = provider.prepare_fetch_plan(&cfg, t_force, true);
        assert_eq!(plan_force.lat, None);
        let res_force = execute_fetch_plan(
            &plan_force,
            t_force,
            |_| None,
            || {
                ip_calls += 1;
                Some((22.5431, 114.0579, "Shenzhen".into()))
            },
            |url| {
                forecast_calls += 1;
                assert!(url.contains("latitude=22.5431&longitude=114.0579"));
                Ok(forecast_json.into())
            },
        );
        let (tx, rx) = mpsc::channel();
        provider.in_flight = Some(rx);
        tx.send(res_force).unwrap();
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

        // Prepare a stale Beijing in-flight result.
        let bj_plan = provider.prepare_fetch_plan(&beijing_cfg, 1_005, false);
        let bj_res = execute_fetch_plan(
            &bj_plan,
            1_005,
            |_| Some((39.9042, 116.4074, "北京".into())),
            || None,
            |_| Ok(forecast_json.into()),
        );
        let (tx_stale, rx_stale) = mpsc::channel();
        provider.in_flight = Some(rx_stale);

        // Switching to Shanghai immediately invalidates snapshot, error, cooldown, and cached coords.
        assert!(provider.sync_location_key(&shanghai_cfg));
        assert!(provider.latest().is_none());
        assert!(provider.last_error().is_none());
        assert!(provider.last_fetch_attempt_secs().is_none());
        assert!(provider.resolved_location.is_none());

        // When the stale Beijing in-flight fetch finishes, poll_updates drops BOTH its coords AND snapshot.
        tx_stale.send(bj_res).unwrap();
        assert!(provider.poll_updates());
        assert!(
            provider.latest().is_none(),
            "stale Beijing snapshot must not overwrite Shanghai state"
        );
        assert!(provider.resolved_location.is_none());
    }
}
