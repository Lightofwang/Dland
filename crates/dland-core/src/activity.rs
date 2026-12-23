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
