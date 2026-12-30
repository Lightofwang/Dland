//! Normalized activity model shared by all DLAND providers and the renderer.
//!
//! AirPods, Rose Glass / Rrharil shows, and SEP plugins are intentionally excluded.

use serde::{Deserialize, Serialize};

use crate::annotation::Rgba;

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
pub enum ActivityPriority {
    Low = 0,
    Normal = 1,
    High = 2,
    Critical = 3,
}

/// Fine-grained main-slot weight tiers separating background tasks from active media.
pub struct IslandSlotWeights;

impl IslandSlotWeights {
    pub const CLOCK_FALLBACK: i32 = 100;
    pub const BACKGROUND_TASK: i32 = 200;
    pub const MEDIA_PAUSED: i32 = 250;
    pub const MEDIA_PLAYING: i32 = 300;
    pub const TRANSIENT_NOTICE: i32 = 400;
    pub const EMERGENCY_ALERT: i32 = 500;

    pub fn resolve_main_weight(activity: &IslandActivity) -> i32 {
        activity
            .main_slot_weight
            .unwrap_or(match activity.priority {
                ActivityPriority::Low => Self::CLOCK_FALLBACK,
                ActivityPriority::Normal => Self::MEDIA_PLAYING,
                ActivityPriority::High => Self::TRANSIENT_NOTICE,
                ActivityPriority::Critical => Self::EMERGENCY_ALERT,
            })
    }
}

/// Structured domain payload carried by an [`IslandActivity`].
#[derive(Debug, Clone, PartialEq)]
pub enum ActivityPayload {
    Standard,
    Media {
        has_transport_controls: bool,
        is_playing: bool,
        lyric: Option<String>,
        lyric_sub: Option<String>,
        track_position_ms: Option<u64>,
        track_duration_ms: Option<u64>,
        album_title: Option<String>,
        playback_rate: f64,
    },
    WeatherChart {
        bars: Vec<f64>,
        caption: Option<String>,
        highlight_from: i32,
        highlight_to: i32,
    },
    AgyQuota,
    ScreenshotResult {
        width: u32,
        height: u32,
        file_path: Option<String>,
        can_pin: bool,
        can_ocr: bool,
    },
    Countdown {
        total_ms: u64,
        remaining_ms: u64,
        label: String,
    },
}

/// Unified event model emitted by providers without referencing UI types.
#[derive(Debug, Clone, PartialEq)]
pub struct IslandActivity {
    pub id: String,
    pub provider_id: String,
    pub priority: ActivityPriority,
    /// Segoe Fluent Icons glyph codepoint string (e.g. `"\u{E8D6}"`).
    pub glyph: String,
    pub title: String,
    pub subtitle: Option<String>,
    /// Normalized progress in `0.0..=1.0`; `None` hides the progress bar.
    pub progress: Option<f64>,
    pub accent_color: Option<Rgba>,
    /// Optional content-addressed artwork hash so `is_same_visual` avoids cloning image bytes.
    pub artwork_key: Option<u64>,
    pub payload: ActivityPayload,
    /// Non-`None` marks a transient activity auto-dismissed by [`crate::scheduler::ActivityScheduler`].
    pub auto_dismiss_after_ms: Option<u64>,
    /// Requests the main pill slot instead of the right-hand Split circle.
    pub wants_main_slot: bool,
    pub main_slot_weight: Option<i32>,
    /// Explicitly re-claims ordering even when `id` is unchanged.
    pub reassert_main_slot: bool,
}

impl IslandActivity {
    pub fn new(
        id: impl Into<String>,
        provider_id: impl Into<String>,
        title: impl Into<String>,
    ) -> Self {
        Self {
            id: id.into(),
            provider_id: provider_id.into(),
            priority: ActivityPriority::Normal,
            glyph: "\u{E946}".to_string(),
            title: title.into(),
            subtitle: None,
            progress: None,
            accent_color: None,
            artwork_key: None,
            payload: ActivityPayload::Standard,
            auto_dismiss_after_ms: None,
            wants_main_slot: false,
            main_slot_weight: None,
            reassert_main_slot: false,
        }
    }

    pub fn wants_main(&self) -> bool {
        self.auto_dismiss_after_ms.is_none() || self.wants_main_slot
    }

    /// Compares visual equivalence, intentionally ignoring fine-grained progress ticks
    /// and media playback position drift so UI animations do not flicker every 500ms.
    pub fn is_same_visual(&self, other: &Self) -> bool {
        if self.id != other.id
            || self.provider_id != other.provider_id
            || self.title != other.title
            || self.subtitle != other.subtitle
            || self.glyph != other.glyph
            || self.accent_color != other.accent_color
            || self.artwork_key != other.artwork_key
            || self.progress.is_some() != other.progress.is_some()
            || self.wants_main_slot != other.wants_main_slot
        {
            return false;
        }

        match (&self.payload, &other.payload) {
            (ActivityPayload::Standard, ActivityPayload::Standard) => true,
            (ActivityPayload::AgyQuota, ActivityPayload::AgyQuota) => true,
            (
                ActivityPayload::Media {
                    has_transport_controls: a_ctrl,
                    is_playing: a_play,
                    lyric: a_lyr,
                    lyric_sub: a_sub,
                    album_title: a_alb,
                    ..
                },
                ActivityPayload::Media {
                    has_transport_controls: b_ctrl,
                    is_playing: b_play,
                    lyric: b_lyr,
                    lyric_sub: b_sub,
                    album_title: b_alb,
                    ..
                },
            ) => {
                a_ctrl == b_ctrl
                    && a_play == b_play
                    && a_lyr == b_lyr
                    && a_sub == b_sub
                    && a_alb == b_alb
            }
            (
                ActivityPayload::WeatherChart {
                    bars: a_bars,
                    caption: a_cap,
                    highlight_from: a_from,
                    highlight_to: a_to,
                },
                ActivityPayload::WeatherChart {
                    bars: b_bars,
                    caption: b_cap,
                    highlight_from: b_from,
                    highlight_to: b_to,
                },
            ) => a_bars == b_bars && a_cap == b_cap && a_from == b_from && a_to == b_to,
            (
                ActivityPayload::ScreenshotResult {
                    width: aw,
                    height: ah,
                    file_path: ap,
                    can_pin: apin,
                    can_ocr: aocr,
                },
                ActivityPayload::ScreenshotResult {
                    width: bw,
                    height: bh,
                    file_path: bp,
                    can_pin: bpin,
                    can_ocr: bocr,
                },
            ) => aw == bw && ah == bh && ap == bp && apin == bpin && aocr == bocr,
            (
                ActivityPayload::Countdown {
                    total_ms: at,
                    remaining_ms: ar,
                    label: al,
                },
                ActivityPayload::Countdown {
                    total_ms: bt,
                    remaining_ms: br,
                    label: bl,
                },
            ) => at == bt && ar == br && al == bl,
            _ => false,
        }
    }
}

/// Active pair rendered by the island: resident main pill + optional Split transient circle.
#[derive(Debug, Clone, Default, PartialEq)]
pub struct ActivitySet {
    pub resident: Option<IslandActivity>,
    pub transient: Option<IslandActivity>,
}

impl ActivitySet {
    pub const fn empty() -> Self {
        Self {
            resident: None,
            transient: None,
        }
    }

    pub fn main(&self) -> Option<&IslandActivity> {
        self.resident.as_ref().or(self.transient.as_ref())
    }

    pub fn is_split(&self) -> bool {
        self.resident.is_some() && self.transient.is_some()
    }

    pub fn is_empty(&self) -> bool {
        self.resident.is_none() && self.transient.is_none()
    }

    pub fn is_same_visual(&self, other: &Self) -> bool {
        same_opt_visual(self.resident.as_ref(), other.resident.as_ref())
            && same_opt_visual(self.transient.as_ref(), other.transient.as_ref())
    }
}

fn same_opt_visual(a: Option<&IslandActivity>, b: Option<&IslandActivity>) -> bool {
    match (a, b) {
        (None, None) => true,
        (Some(x), Some(y)) => x.is_same_visual(y),
        _ => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_media_activity() -> IslandActivity {
        let mut a = IslandActivity::new("media-1", "media", "Track A");
        a.subtitle = Some("Artist A".to_string());
        a.progress = Some(0.25);
        a.accent_color = Some(Rgba::rgb(0x10, 0xAE, 0xFF));
        a.artwork_key = Some(42);
        a.payload = ActivityPayload::Media {
            has_transport_controls: true,
            is_playing: true,
            lyric: Some("Line 1".to_string()),
            lyric_sub: Some("Sub 1".to_string()),
            track_position_ms: Some(12_000),
            track_duration_ms: Some(240_000),
            album_title: Some("Album A".to_string()),
            playback_rate: 1.0,
        };
        a
    }

    #[test]
    fn slot_weights_resolve_explicit_and_priority_defaults() {
        let mut a = IslandActivity::new("a", "p", "Title");

        a.priority = ActivityPriority::Low;
        assert_eq!(
            IslandSlotWeights::resolve_main_weight(&a),
            IslandSlotWeights::CLOCK_FALLBACK
        );

        a.priority = ActivityPriority::Normal;
        assert_eq!(
            IslandSlotWeights::resolve_main_weight(&a),
            IslandSlotWeights::MEDIA_PLAYING
        );

        a.priority = ActivityPriority::High;
        assert_eq!(
            IslandSlotWeights::resolve_main_weight(&a),
            IslandSlotWeights::TRANSIENT_NOTICE
        );

        a.priority = ActivityPriority::Critical;
        assert_eq!(
            IslandSlotWeights::resolve_main_weight(&a),
            IslandSlotWeights::EMERGENCY_ALERT
        );

        // Explicit main_slot_weight overrides priority default.
        a.main_slot_weight = Some(IslandSlotWeights::BACKGROUND_TASK);
        assert_eq!(
            IslandSlotWeights::resolve_main_weight(&a),
            IslandSlotWeights::BACKGROUND_TASK
        );
    }

    #[test]
    fn wants_main_respects_auto_dismiss_and_explicit_override() {
        let mut a = IslandActivity::new("a", "p", "Title");
        assert!(a.wants_main());

        a.auto_dismiss_after_ms = Some(3_000);
        assert!(!a.wants_main());

        a.wants_main_slot = true;
        assert!(a.wants_main());
    }

    #[test]
    fn is_same_visual_detects_base_fields_and_ignores_fine_progress_ticks() {
        let base = IslandActivity::new("id-1", "prov", "Hello");
        let mut other = base.clone();
        assert!(base.is_same_visual(&other));

        // Base field changes each invalidate visual equality.
        other.id = "id-2".to_string();
        assert!(!base.is_same_visual(&other));
        other = base.clone();

        other.provider_id = "prov-2".to_string();
        assert!(!base.is_same_visual(&other));
        other = base.clone();

        other.title = "World".to_string();
        assert!(!base.is_same_visual(&other));
        other = base.clone();

        other.subtitle = Some("Sub".to_string());
        assert!(!base.is_same_visual(&other));
        other = base.clone();

        other.glyph = "\u{E8D6}".to_string();
        assert!(!base.is_same_visual(&other));
        other = base.clone();

        other.accent_color = Some(Rgba::rgb(1, 2, 3));
        assert!(!base.is_same_visual(&other));
        other = base.clone();

        other.artwork_key = Some(99);
        assert!(!base.is_same_visual(&other));
        other = base.clone();

        other.wants_main_slot = true;
        assert!(!base.is_same_visual(&other));
        other = base.clone();

        // Presence vs absence of progress differs, but fine-grained value ticks are ignored.
        other.progress = Some(0.1);
        assert!(!base.is_same_visual(&other));

        let mut p1 = base.clone();
        p1.progress = Some(0.15);
        let mut p2 = base;
        p2.progress = Some(0.85);
        assert!(p1.is_same_visual(&p2));
    }

    #[test]
    fn is_same_visual_covers_all_payload_variants_and_mismatches() {
        // Standard & AgyQuota
        let std_a = IslandActivity::new("s", "p", "T");
        let mut agy_a = std_a.clone();
        agy_a.payload = ActivityPayload::AgyQuota;
        assert!(std_a.is_same_visual(&std_a));
        assert!(agy_a.is_same_visual(&agy_a));
        assert!(!std_a.is_same_visual(&agy_a));

        // Media ignores playback position/duration/rate drift, responds to visual fields.
        let media_a = sample_media_activity();
        let mut media_b = media_a.clone();
        if let ActivityPayload::Media {
            track_position_ms,
            track_duration_ms,
            playback_rate,
            ..
        } = &mut media_b.payload
        {
            *track_position_ms = Some(13_500);
            *track_duration_ms = Some(241_000);
            *playback_rate = 1.25;
        }
        assert!(media_a.is_same_visual(&media_b));

        for mutate in [
            |p: &mut ActivityPayload| {
                if let ActivityPayload::Media {
                    has_transport_controls,
                    ..
                } = p
                {
                    *has_transport_controls = false;
                }
            },
            |p: &mut ActivityPayload| {
                if let ActivityPayload::Media { is_playing, .. } = p {
                    *is_playing = false;
                }
            },
            |p: &mut ActivityPayload| {
                if let ActivityPayload::Media { lyric, .. } = p {
                    *lyric = Some("Line 2".to_string());
                }
            },
            |p: &mut ActivityPayload| {
                if let ActivityPayload::Media { lyric_sub, .. } = p {
                    *lyric_sub = None;
                }
            },
            |p: &mut ActivityPayload| {
                if let ActivityPayload::Media { album_title, .. } = p {
                    *album_title = Some("Album B".to_string());
                }
            },
        ] {
            let mut mutated = media_a.clone();
            mutate(&mut mutated.payload);
            assert!(!media_a.is_same_visual(&mutated));
        }

        // WeatherChart
        let mut weather_a = IslandActivity::new("w", "weather", "Rain");
        weather_a.payload = ActivityPayload::WeatherChart {
            bars: vec![0.2, 0.8],
            caption: Some("10m".to_string()),
            highlight_from: 0,
            highlight_to: 1,
        };
        assert!(weather_a.is_same_visual(&weather_a));
        let mut weather_b = weather_a.clone();
        weather_b.payload = ActivityPayload::WeatherChart {
            bars: vec![0.2, 0.8],
            caption: Some("15m".to_string()),
            highlight_from: 0,
            highlight_to: 1,
        };
        assert!(!weather_a.is_same_visual(&weather_b));

        // ScreenshotResult
        let mut shot_a = IslandActivity::new("sc", "capture", "Saved");
        shot_a.payload = ActivityPayload::ScreenshotResult {
            width: 1920,
            height: 1080,
            file_path: Some("a.png".to_string()),
            can_pin: true,
            can_ocr: true,
        };
        assert!(shot_a.is_same_visual(&shot_a));
        let mut shot_b = shot_a.clone();
        shot_b.payload = ActivityPayload::ScreenshotResult {
            width: 1920,
            height: 1080,
            file_path: Some("a.png".to_string()),
            can_pin: false,
            can_ocr: true,
        };
        assert!(!shot_a.is_same_visual(&shot_b));

        // Countdown
        let mut cd_a = IslandActivity::new("cd", "timer", "Timer");
        cd_a.payload = ActivityPayload::Countdown {
            total_ms: 60_000,
            remaining_ms: 30_000,
            label: "00:30".to_string(),
        };
        assert!(cd_a.is_same_visual(&cd_a));
        let mut cd_b = cd_a.clone();
        cd_b.payload = ActivityPayload::Countdown {
            total_ms: 60_000,
            remaining_ms: 29_000,
            label: "00:29".to_string(),
        };
        assert!(!cd_a.is_same_visual(&cd_b));

        // Heterogeneous variants with identical metadata return false.
        let mut same_meta_weather = media_a.clone();
        same_meta_weather.payload = ActivityPayload::WeatherChart {
            bars: vec![],
            caption: None,
            highlight_from: -1,
            highlight_to: -1,
        };
        assert!(!media_a.is_same_visual(&same_meta_weather));
    }

    #[test]
    fn activity_set_helpers_and_visual_equality() {
        let empty = ActivitySet::empty();
        assert!(empty.is_empty());
        assert!(!empty.is_split());
        assert!(empty.main().is_none());
        assert!(empty.is_same_visual(&ActivitySet::default()));

        let resident = IslandActivity::new("r", "media", "Song");
        let transient = IslandActivity::new("t", "volume", "80%");

        let only_transient = ActivitySet {
            resident: None,
            transient: Some(transient.clone()),
        };
        assert!(!only_transient.is_empty());
        assert!(!only_transient.is_split());
        assert_eq!(only_transient.main().unwrap().id, "t");
        assert!(!empty.is_same_visual(&only_transient));

        let only_resident = ActivitySet {
            resident: Some(resident.clone()),
            transient: None,
        };
        assert!(!only_resident.is_empty());
        assert!(!only_resident.is_split());
        assert_eq!(only_resident.main().unwrap().id, "r");
        assert!(!only_resident.is_same_visual(&only_transient));

        let split = ActivitySet {
            resident: Some(resident.clone()),
            transient: Some(transient),
        };
        assert!(!split.is_empty());
        assert!(split.is_split());
        assert_eq!(split.main().unwrap().id, "r");
        assert!(split.is_same_visual(&split));
        assert!(!split.is_same_visual(&only_resident));

        let mut split_changed = split.clone();
        split_changed.transient.as_mut().unwrap().title = "85%".to_string();
        assert!(!split.is_same_visual(&split_changed));
    }
}
