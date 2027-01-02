//! Platform-independent layout and style threshold calculations extracted from `d2d_draw.rs`.
//!
//! All geometry and threshold formulas preserve exact `f32`/`f64` parity with Direct2D drawing.

use std::borrow::Cow;

use dland_core::agy::AgyAgentState;
use dland_core::annotation::Rgba;
use dland_core::rolling_clock::RollingChar;
use dland_core::squircle::RectF64;

use crate::{
    AgyChecklistRender, AgyContextSliceRender, PowerRenderView, PrivacyDotsView, ThemePalette,
};

/// Lightweight `f32` rectangle matching `D2D_RECT_F` without Windows dependencies.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct RectF32 {
    pub left: f32,
    pub top: f32,
    pub right: f32,
    pub bottom: f32,
}

impl RectF32 {
    pub(crate) const fn from_ltrb(left: f32, top: f32, right: f32, bottom: f32) -> Self {
        Self {
            left,
            top,
            right,
            bottom,
        }
    }

    #[cfg(test)]
    pub(crate) fn width(self) -> f32 {
        self.right - self.left
    }

    #[cfg(test)]
    pub(crate) fn height(self) -> f32 {
        self.bottom - self.top
    }
}

/// Lightweight `f32` rounded rectangle matching `D2D1_ROUNDED_RECT`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct RoundedRectF32 {
    pub rect: RectF32,
    pub radius_x: f32,
    pub radius_y: f32,
}

/// Draw descriptor for a single privacy indicator dot (camera green / mic orange).
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct PrivacyDotDraw {
    pub cx: f32,
    pub cy: f32,
    pub radius: f32,
    pub color: Rgba,
}

/// Computes active privacy indicator dot positions and colors inside `body`.
pub(crate) fn compute_privacy_dots_layout(
    body: RectF64,
    dots: PrivacyDotsView,
    expanded: bool,
) -> Vec<PrivacyDotDraw> {
    let radius = 3.2f32;
    let cy = if expanded {
        (body.top + 14.0) as f32
    } else {
        body.center_y() as f32
    };
    let mut cx = (body.right - 12.0) as f32;
    let mut result = Vec::with_capacity(dots.count());

    if dots.cam_active {
        result.push(PrivacyDotDraw {
            cx,
            cy,
            radius,
            color: Rgba::rgb(0x34, 0xC7, 0x59),
        });
        cx -= 9.5;
    }
    if dots.mic_active {
        result.push(PrivacyDotDraw {
            cx,
            cy,
            radius,
            color: Rgba::rgb(0xFF, 0x95, 0x00),
        });
    }
    result
}

/// Computes 8 centered rounded-bar rectangles for the real-time FFT spectrum visualizer.
pub(crate) fn compute_spectrum_bars_layout(rect: RectF64, bars: &[f32; 8]) -> [RoundedRectF32; 8] {
    let count = bars.len() as f32;
    let gap = 2.0f32;
    let avail_w = (rect.width() as f32 - gap * (count - 1.0)).max(8.0);
    let bar_w = (avail_w / count).clamp(1.6, 4.0);
    let total_w = bar_w * count + gap * (count - 1.0);
    let start_x = rect.left as f32 + ((rect.width() as f32 - total_w) * 0.5).max(0.0);
    let max_h = rect.height() as f32;
    let center_y = rect.center_y() as f32;

    std::array::from_fn(|idx| {
        let v = bars[idx];
        let energy = if v.is_nan() { 0.08 } else { v.clamp(0.08, 1.0) };
        let h = (max_h * energy).max(2.5);
        let x = start_x + idx as f32 * (bar_w + gap);
        RoundedRectF32 {
            rect: RectF32::from_ltrb(x, center_y - h * 0.5, x + bar_w, center_y + h * 0.5),
            radius_x: bar_w * 0.5,
            radius_y: bar_w * 0.5,
        }
    })
}

/// Computes right-edge horizontal space reserved for active privacy dots in pill mode.
pub(crate) fn compute_privacy_dots_reserve(dots: PrivacyDotsView) -> f64 {
    if dots.any() {
        (dots.count() as f64) * 10.5 + 6.0
    } else {
        0.0
    }
}

/// Draw descriptor for a single glyph in the rolling pill clock.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct RollingClockGlyphDraw {
    pub ch: char,
    pub rect: RectF32,
    pub alpha: f32,
}

/// Layout output for the rolling pill clock (digit glyphs + optional subtitle rect).
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct RollingClockLayout {
    pub glyphs: Vec<RollingClockGlyphDraw>,
    pub subtitle_rect: Option<RectF32>,
}

/// Computes vertical slide positions, opacities, and subtitle bounds for the rolling clock pill.
pub(crate) fn compute_rolling_clock_layout(
    body: RectF64,
    chars: &[RollingChar],
    advances: &[f32],
    sub_width: f32,
    has_subtitle: bool,
    dots_reserve: f64,
    alpha: f32,
) -> RollingClockLayout {
    let time_w: f32 = advances.iter().copied().sum();
    let gap = if has_subtitle { 10.0 } else { 0.0 };
    let total_w = time_w + gap + sub_width;
    let start_x = (body.center_x() - dots_reserve * 0.4) as f32 - total_w * 0.5;

    let mut cx = start_x;
    let top = body.top as f32;
    let bot = body.bottom as f32;
    let slide_h = 16.0f32;

    let mut glyphs = Vec::with_capacity(chars.len() * 2);
    for (ch, &adv) in chars.iter().zip(advances.iter()) {
        if ch.is_rolling() {
            let p = ch.eased_progress() as f32;
            glyphs.push(RollingClockGlyphDraw {
                ch: ch.prev,
                rect: RectF32::from_ltrb(cx, top - slide_h * p, cx + adv + 4.0, bot - slide_h * p),
                alpha: alpha * (1.0 - p),
            });
            glyphs.push(RollingClockGlyphDraw {
                ch: ch.next,
                rect: RectF32::from_ltrb(
                    cx,
                    top + slide_h * (1.0 - p),
                    cx + adv + 4.0,
                    bot + slide_h * (1.0 - p),
                ),
                alpha: alpha * p,
            });
        } else {
            glyphs.push(RollingClockGlyphDraw {
                ch: ch.next,
                rect: RectF32::from_ltrb(cx, top, cx + adv + 4.0, bot),
                alpha,
            });
        }
        cx += adv;
    }

    let subtitle_rect = if has_subtitle {
        Some(RectF32::from_ltrb(
            start_x + time_w + gap,
            top,
            (body.right - 14.0 - dots_reserve) as f32,
            bot,
        ))
    } else {
        None
    };

    RollingClockLayout {
        glyphs,
        subtitle_rect,
    }
}

/// Leading visual slot in a non-clock pill.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) enum PillLeadSlot {
    None,
    ScreenshotThumb(RectF64),
    MediaCover(RectF64),
    Glyph(RectF32),
}

/// Track and optional fill bar for a pill's bottom progress indicator.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct PillProgressBarLayout {
    pub track: RoundedRectF32,
    pub fill: Option<RoundedRectF32>,
}

/// Complete layout for a generic / screenshot / media pill body.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct PillContentLayout {
    pub lead_slot: PillLeadSlot,
    pub spectrum_rect: Option<RectF64>,
    pub text_rect: RectF32,
    pub progress_bar: Option<PillProgressBarLayout>,
}

/// Formats pill title + optional non-empty subtitle using the standard middle-dot separator.
pub(crate) fn format_pill_label<'a>(title: &'a str, subtitle: Option<&str>) -> Cow<'a, str> {
    match subtitle.filter(|s| !s.is_empty()) {
        Some(sub) => Cow::Owned(format!("{title}  ·  {sub}")),
        None => Cow::Borrowed(title),
    }
}

/// Computes lead slot, spectrum rect, text bounds, and progress bar geometry for a pill.
#[allow(clippy::too_many_arguments)]
pub(crate) fn compute_pill_content_layout(
    body: RectF64,
    provider_id: &str,
    has_thumb: bool,
    has_cover: bool,
    has_glyph: bool,
    media_is_playing: bool,
    dots: PrivacyDotsView,
    progress: Option<f64>,
) -> PillContentLayout {
    let dots_reserve = compute_privacy_dots_reserve(dots);
    let left_pad = 14.0;

    let (lead_slot, lead_w) = if provider_id == "screenshot" && has_thumb {
        let thumb_h = (body.height() - 12.0).clamp(18.0, 26.0);
        let thumb_w = (thumb_h * 1.35).min(34.0);
        let container = RectF64::from_xywh(
            body.left + left_pad - 2.0,
            body.center_y() - thumb_h * 0.5,
            thumb_w,
            thumb_h,
        );
        (PillLeadSlot::ScreenshotThumb(container), thumb_w + 8.0)
    } else if provider_id == "media" && has_cover {
        let side = (body.height() - 10.0).clamp(20.0, 26.0);
        let container = RectF64::from_xywh(
            body.left + left_pad - 3.0,
            body.center_y() - side * 0.5,
            side,
            side,
        );
        (PillLeadSlot::MediaCover(container), side + 8.0)
    } else if has_glyph {
        let g_rect = RectF32::from_ltrb(
            (body.left + left_pad - 4.0) as f32,
            body.top as f32,
            (body.left + left_pad + 20.0) as f32,
            body.bottom as f32,
        );
        (PillLeadSlot::Glyph(g_rect), 26.0)
    } else {
        (PillLeadSlot::None, 0.0)
    };

    let mut right_reserve = 16.0 + dots_reserve;
    let spectrum_rect = if provider_id == "media" && media_is_playing {
        let spec_w = 34.0;
        let rect = RectF64::from_xywh(
            body.right - right_reserve - spec_w,
            body.center_y() - 8.0,
            spec_w,
            16.0,
        );
        right_reserve += spec_w + 8.0;
        Some(rect)
    } else {
        None
    };

    let text_left = (body.left + left_pad + lead_w) as f32;
    let text_right = (body.right - right_reserve).max(body.left + left_pad + lead_w + 20.0) as f32;
    let text_top = if progress.is_some() {
        (body.top - 2.0) as f32
    } else {
        body.top as f32
    };
    let text_bottom = if progress.is_some() {
        (body.bottom - 4.0) as f32
    } else {
        body.bottom as f32
    };

    let progress_bar = if let Some(p) = progress
        && body.width() > 48.0
    {
        let bar_left = (body.left + 16.0) as f32;
        let bar_right = (body.right - 16.0) as f32;
        let track = RoundedRectF32 {
            rect: RectF32::from_ltrb(
                bar_left,
                (body.bottom - 5.5) as f32,
                bar_right,
                (body.bottom - 3.0) as f32,
            ),
            radius_x: 1.25,
            radius_y: 1.25,
        };
        let clamped_p = if p.is_nan() { 0.0 } else { p.clamp(0.0, 1.0) };
        let fill_w = (bar_right - bar_left).max(0.0) * clamped_p as f32;
        let fill = if fill_w > 0.5 {
            Some(RoundedRectF32 {
                rect: RectF32 {
                    right: bar_left + fill_w,
                    ..track.rect
                },
                ..track
            })
        } else {
            None
        };
        Some(PillProgressBarLayout { track, fill })
    } else {
        None
    };

    PillContentLayout {
        lead_slot,
        spectrum_rect,
        text_rect: RectF32::from_ltrb(text_left, text_top, text_right, text_bottom),
        progress_bar,
    }
}

/// Draw descriptor for a single precipitation bar in the expanded Weather panel.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct WeatherBarDraw {
    pub rounded_rect: RoundedRectF32,
    pub highlighted: bool,
}

/// Computes the centered, horizontally clamped tooltip pill rectangle below a hovered toolbar button.
pub(crate) fn compute_toolbar_tooltip_rect(
    shell_rect: RectF64,
    btn_rect: RectF64,
    text_width: f32,
) -> RectF64 {
    const PILL_H: f64 = 22.0;
    const GAP_Y: f64 = 6.0;
    const PAD_X: f64 = 10.0;
    const MIN_W: f64 = 44.0;

    let max_w = shell_rect.width().max(MIN_W);
    let measured = if text_width.is_finite() {
        f64::from(text_width.max(0.0))
    } else {
        0.0
    };
    let pill_w = (measured + PAD_X * 2.0).clamp(MIN_W, max_w);
    let raw_left = btn_rect.center_x() - pill_w * 0.5;
    let max_left = (shell_rect.right - pill_w).max(shell_rect.left);
    let left = raw_left.clamp(shell_rect.left, max_left);
    let top = shell_rect.bottom + GAP_Y;
    RectF64::from_xywh(left, top, pill_w, PILL_H)
}

/// Computes precipitation mini-bar chart geometry and highlight flags (up to 16 bars).
pub(crate) fn compute_weather_precip_bars(
    body: RectF64,
    bars: &[f64],
    highlight_from: i32,
    highlight_to: i32,
) -> Vec<WeatherBarDraw> {
    if bars.is_empty() {
        return Vec::new();
    }
    let Some(chart) = crate::compute_weather_panel_layout(body, true).precip_chart else {
        return Vec::new();
    };
    let chart_left = chart.left as f32;
    let chart_w = (chart.width() as f32).max(40.0);
    let chart_bot = chart.bottom as f32;
    let chart_h = (chart.height() as f32).max(12.0);
    let count = bars.len().min(16);
    let step = chart_w / count as f32;
    let bw = (step - 3.0).clamp(3.0, 10.0);

    bars.iter()
        .take(count)
        .enumerate()
        .map(|(i, &val)| {
            let highlighted =
                highlight_from >= 0 && (i as i32) >= highlight_from && (i as i32) <= highlight_to;
            let clamped = if val.is_nan() {
                0.0
            } else {
                val.clamp(0.0, 1.0)
            };
            let bar_h = (clamped as f32 * chart_h).max(3.0);
            let x = chart_left + i as f32 * step;
            WeatherBarDraw {
                rounded_rect: RoundedRectF32 {
                    rect: RectF32::from_ltrb(x, chart_bot - bar_h, x + bw, chart_bot),
                    radius_x: 2.0,
                    radius_y: 2.0,
                },
                highlighted,
            }
        })
        .collect()
}

/// Visual state and geometry for a single Bluetooth device battery row.
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct BluetoothBatteryRowVisual {
    pub glyph_rect: RectF32,
    pub name_rect: RectF32,
    pub bar_track: RoundedRectF32,
    pub bar_fill: Option<RoundedRectF32>,
    pub percent_rect: RectF32,
    pub fill_color: Rgba,
    pub percent_label: String,
}

/// Visual state and geometry for the expanded Power panel.
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct PowerPanelVisual {
    pub big_label: String,
    pub battery_track: Option<RoundedRectF32>,
    pub battery_fill: Option<RoundedRectF32>,
    pub fill_color: Rgba,
    pub divider_rect: Option<RectF32>,
    pub bt_header_rect: Option<RectF32>,
    pub bt_overflow_rect: Option<RectF32>,
    pub bt_rows: Vec<BluetoothBatteryRowVisual>,
}

/// Computes battery percentage label, progress track/fill, state color thresholds,
/// and optional connected Bluetooth device battery rows.
pub(crate) fn compute_power_panel_visual(
    body: RectF64,
    power: &PowerRenderView,
) -> PowerPanelVisual {
    let left_x = (body.left + 26.0) as f32;
    let right_x = (body.right - 26.0) as f32;
    let has_bt = !power.bluetooth_devices.is_empty();
    let big_label = if power.has_battery {
        format!("{}%", power.percent)
    } else {
        "AC".to_string()
    };

    let fill_color = if power.energy_saver {
        Rgba::rgb(0xFF, 0x9F, 0x0A)
    } else if power.ac_online || power.percent > 20 {
        Rgba::rgb(0x34, 0xC7, 0x59)
    } else {
        Rgba::rgb(0xFF, 0x45, 0x3A)
    };

    let (battery_track, battery_fill) = if power.has_battery {
        let (track_top, track_bottom, radius) = if has_bt {
            ((body.top + 80.0) as f32, (body.top + 90.0) as f32, 5.0f32)
        } else {
            (
                (body.bottom - 34.0) as f32,
                (body.bottom - 22.0) as f32,
                6.0f32,
            )
        };
        let track = RoundedRectF32 {
            rect: RectF32::from_ltrb(left_x, track_top, right_x, track_bottom),
            radius_x: radius,
            radius_y: radius,
        };
        let fill_w = (right_x - left_x).max(0.0) * (f32::from(power.percent.min(100)) / 100.0);
        let fill = if fill_w > 2.0 {
            Some(RoundedRectF32 {
                rect: RectF32 {
                    right: left_x + fill_w,
                    ..track.rect
                },
                ..track
            })
        } else {
            None
        };
        (Some(track), fill)
    } else {
        (None, None)
    };

    if !has_bt {
        return PowerPanelVisual {
            big_label,
            battery_track,
            battery_fill,
            fill_color,
            divider_rect: None,
            bt_header_rect: None,
            bt_overflow_rect: None,
            bt_rows: Vec::new(),
        };
    }

    let effective_pages = power
        .bluetooth_page_count
        .max(if power.bluetooth_overflow_count > 0 {
            2
        } else {
            1
        });
    let layout = crate::compute_power_panel_layout(body, power.has_battery, true, effective_pages);
    let divider_rect = layout
        .divider_rect
        .map(|r| RectF32::from_ltrb(r.left as f32, r.top as f32, r.right as f32, r.bottom as f32));
    let bt_header_rect = layout
        .bt_header_rect
        .map(|r| RectF32::from_ltrb(r.left as f32, r.top as f32, r.right as f32, r.bottom as f32));
    let bt_overflow_rect = layout
        .bt_page_badge
        .map(|r| RectF32::from_ltrb(r.left as f32, r.top as f32, r.right as f32, r.bottom as f32));
    let header_bottom = bt_header_rect
        .map(|r| r.bottom)
        .unwrap_or((body.top + 120.0) as f32);

    let visible_count = power
        .bluetooth_devices
        .len()
        .min(crate::POWER_BLUETOOTH_MAX_VISIBLE_ROWS);
    let mut bt_rows = Vec::with_capacity(visible_count);
    let row_h = 24.0f32;
    let row_gap = 4.0f32;
    let start_y = header_bottom + 4.0;

    let pct_w = 36.0f32;
    let bar_w = 52.0f32;
    let bar_h = 7.0f32;
    let bar_right = (right_x - pct_w - 8.0).max(left_x + 40.0);
    let bar_left = (bar_right - bar_w).max(left_x + 36.0);
    let glyph_right = left_x + 20.0;
    let name_left = glyph_right + 4.0;
    let name_right = (bar_left - 10.0).max(name_left);

    for (idx, dev) in power
        .bluetooth_devices
        .iter()
        .take(visible_count)
        .enumerate()
    {
        let top = start_y + idx as f32 * (row_h + row_gap);
        let bottom = top + row_h;
        let cy = (top + bottom) * 0.5;

        let bar_track = RoundedRectF32 {
            rect: RectF32::from_ltrb(bar_left, cy - bar_h * 0.5, bar_right, cy + bar_h * 0.5),
            radius_x: bar_h * 0.5,
            radius_y: bar_h * 0.5,
        };
        let dev_pct = dev.percent.min(100);
        let dev_fill_w = (bar_right - bar_left).max(0.0) * (f32::from(dev_pct) / 100.0);
        let bar_fill = if dev_fill_w > 1.5 {
            Some(RoundedRectF32 {
                rect: RectF32 {
                    right: bar_left + dev_fill_w,
                    ..bar_track.rect
                },
                ..bar_track
            })
        } else {
            None
        };
        let dev_color = if dev.is_critical || dev_pct <= 10 {
            Rgba::rgb(0xFF, 0x45, 0x3A)
        } else if dev.is_low || dev_pct <= 20 {
            Rgba::rgb(0xFF, 0x9F, 0x0A)
        } else {
            Rgba::rgb(0x34, 0xC7, 0x59)
        };

        bt_rows.push(BluetoothBatteryRowVisual {
            glyph_rect: RectF32::from_ltrb(left_x, top, glyph_right, bottom),
            name_rect: RectF32::from_ltrb(name_left, top, name_right, bottom),
            bar_track,
            bar_fill,
            percent_rect: RectF32::from_ltrb(right_x - pct_w, top, right_x, bottom),
            fill_color: dev_color,
            percent_label: format!("{dev_pct}%"),
        });
    }

    PowerPanelVisual {
        big_label,
        battery_track,
        battery_fill,
        fill_color,
        divider_rect,
        bt_header_rect,
        bt_overflow_rect,
        bt_rows,
    }
}

/// Resolved colors for the AGY header status pill.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct AgyStatusPillStyle {
    pub fill: Rgba,
    pub stroke: Rgba,
    pub text: Rgba,
}

/// Computes theme-aware fill, stroke, and text colors for the AGY agent state pill.
pub(crate) fn compute_agy_status_pill_style(
    agent_state: AgyAgentState,
    palette: &ThemePalette,
) -> AgyStatusPillStyle {
    match agent_state {
        AgyAgentState::Running => {
            let accent = if palette.is_light {
                Rgba::rgb(0x02, 0x84, 0xC7)
            } else {
                Rgba::rgb(0x38, 0xBD, 0xF8)
            };
            AgyStatusPillStyle {
                fill: Rgba::rgba(accent.r, accent.g, accent.b, 48),
                stroke: Rgba::rgba(accent.r, accent.g, accent.b, 180),
                text: accent,
            }
        }
        AgyAgentState::WaitingForUser => {
            let accent = if palette.is_light {
                Rgba::rgb(0xD9, 0x77, 0x06)
            } else {
                Rgba::rgb(0xFF, 0xD6, 0x0A)
            };
            AgyStatusPillStyle {
                fill: Rgba::rgba(accent.r, accent.g, accent.b, 46),
                stroke: Rgba::rgba(accent.r, accent.g, accent.b, 180),
                text: accent,
            }
        }
        AgyAgentState::Idle => AgyStatusPillStyle {
            fill: palette.toolbar_card_fill_active,
            stroke: palette.toolbar_card_stroke,
            text: palette.text_secondary,
        },
    }
}

/// Formats the AGY header title with an optional model badge suffix.
pub(crate) fn format_agy_header_text(title: &str, model_badge: &str) -> String {
    if model_badge.is_empty() {
        title.to_string()
    } else {
        format!("{title} · {model_badge}")
    }
}

/// Layout for the checklist sub-section inside the AGY secondary strip.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct AgyChecklistStripLayout {
    pub bar_track: RoundedRectF32,
    pub bar_fill: Option<RoundedRectF32>,
    pub fill_color: Rgba,
    pub label_rect: RectF32,
    pub label_color: Rgba,
}

/// Layout for the secondary strip (checklist + optional quota or activity summary).
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct AgySecondaryStripLayout {
    pub checklist: Option<AgyChecklistStripLayout>,
    pub quota_rect: Option<RectF32>,
    pub quota_uses_right_aligned_caption: bool,
    pub activity_rect: Option<RectF32>,
}

/// Computes non-overlapping geometry for the AGY secondary strip.
pub(crate) fn compute_agy_secondary_strip_layout(
    strip: RectF64,
    checklist: Option<&AgyChecklistRender>,
    has_quota: bool,
    has_activity: bool,
    palette: &ThemePalette,
) -> AgySecondaryStripLayout {
    let strip_l = strip.left as f32;
    let strip_r = strip.right as f32;
    let strip_t = strip.top as f32;
    let strip_b = strip.bottom as f32;
    let has_checklist = checklist.is_some();

    let checklist_layout = checklist.map(|cl| {
        let cl_right = if has_quota {
            strip_l + (strip_r - strip_l) * 0.54
        } else {
            strip_r
        };
        let bar_w = 34.0f32.min(((cl_right - strip_l) * 0.28).max(0.0));
        let bar_t = strip_t + 7.0;
        let bar_rect = RectF32::from_ltrb(strip_l, bar_t, strip_l + bar_w, bar_t + 6.0);
        let bar_track = RoundedRectF32 {
            rect: bar_rect,
            radius_x: 3.0,
            radius_y: 3.0,
        };
        let fill_color = if cl.has_issues {
            if palette.is_light {
                Rgba::rgb(0xD9, 0x77, 0x06)
            } else {
                Rgba::rgb(0xFF, 0xD6, 0x0A)
            }
        } else {
            Rgba::rgb(0x07, 0xC1, 0x60)
        };
        let progress = if cl.progress.is_nan() {
            0.0
        } else {
            cl.progress.clamp(0.0, 1.0)
        };
        let fw = (bar_w * progress).max(0.0);
        let bar_fill = if fw > 1.5 {
            Some(RoundedRectF32 {
                rect: RectF32 {
                    right: (bar_rect.left + fw).min(bar_rect.right),
                    ..bar_rect
                },
                ..bar_track
            })
        } else {
            None
        };
        let label_rect = RectF32::from_ltrb(bar_rect.right + 6.0, strip_t, cl_right, strip_b);
        let label_color = if cl.has_issues {
            fill_color
        } else {
            palette.text_secondary
        };
        AgyChecklistStripLayout {
            bar_track,
            bar_fill,
            fill_color,
            label_rect,
            label_color,
        }
    });

    let (quota_rect, activity_rect) = if has_quota {
        let q_left = if has_checklist {
            strip_l + (strip_r - strip_l) * 0.56
        } else {
            strip_l
        };
        (
            Some(RectF32::from_ltrb(q_left, strip_t, strip_r, strip_b)),
            None,
        )
    } else if !has_checklist && has_activity {
        (
            None,
            Some(RectF32::from_ltrb(strip_l, strip_t, strip_r, strip_b)),
        )
    } else {
        (None, None)
    };

    AgySecondaryStripLayout {
        checklist: checklist_layout,
        quota_rect,
        quota_uses_right_aligned_caption: has_checklist,
        activity_rect,
    }
}

/// Draw descriptor for a single colored segment of the AGY context-window bar.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct AgyContextBarSegment {
    pub rounded_rect: RoundedRectF32,
    pub color: Rgba,
}

/// Track and colored segments for the AGY bottom context-window bar.
#[derive(Debug, Clone, PartialEq)]
pub(crate) struct AgyContextBarLayout {
    pub track: RoundedRectF32,
    pub segments: Vec<AgyContextBarSegment>,
}

/// Computes segmented context-window bar stepping, clamping, and end-cap vs inner corner radii.
pub(crate) fn compute_agy_context_bar_layout(
    context_bar: RectF64,
    fraction: f32,
    tone_color: Rgba,
    slices: &[AgyContextSliceRender],
) -> AgyContextBarLayout {
    let track_rect = RectF32::from_ltrb(
        context_bar.left as f32,
        context_bar.top as f32,
        context_bar.right as f32,
        context_bar.bottom as f32,
    );
    let bar_w = (track_rect.right - track_rect.left).max(1.0);
    let track = RoundedRectF32 {
        rect: track_rect,
        radius_x: 4.0,
        radius_y: 4.0,
    };

    let clamped_frac = if fraction.is_nan() {
        0.0
    } else {
        fraction.clamp(0.0, 1.0)
    };
    let used_w = bar_w * clamped_frac;
    let mut segments = Vec::new();

    if slices.is_empty() {
        if used_w > 1.5 {
            segments.push(AgyContextBarSegment {
                rounded_rect: RoundedRectF32 {
                    rect: RectF32 {
                        right: (track_rect.left + used_w).min(track_rect.right),
                        ..track_rect
                    },
                    ..track
                },
                color: tone_color,
            });
        }
    } else if used_w > 1.5 {
        let mut cursor_x = track_rect.left;
        let max_x = (track_rect.left + used_w).min(track_rect.right);
        for (i, sl) in slices.iter().enumerate() {
            let sl_frac = if sl.fraction.is_nan() {
                0.0
            } else {
                sl.fraction.clamp(0.0, 1.0)
            };
            let seg_w = (used_w * sl_frac).max(1.5);
            let next_x = if i + 1 == slices.len() {
                max_x
            } else {
                (cursor_x + seg_w).min(max_x)
            };
            if next_x <= cursor_x {
                continue;
            }
            segments.push(AgyContextBarSegment {
                rounded_rect: RoundedRectF32 {
                    rect: RectF32::from_ltrb(cursor_x, track_rect.top, next_x, track_rect.bottom),
                    radius_x: if i == 0 || i + 1 == slices.len() {
                        3.5
                    } else {
                        1.0
                    },
                    radius_y: 3.5,
                },
                color: sl.color,
            });
            cursor_x = (next_x + 1.0).min(max_x);
        }
    }

    AgyContextBarLayout { track, segments }
}

/// Computes `(x, y)` polyline vertices inside `chart` for a 0..=`max_value` sample series
/// (newest sample anchored on the right edge, oldest on the left).
pub(crate) fn compute_trend_polyline_points(
    chart: RectF64,
    values: &[f32],
    max_value: f32,
) -> Vec<(f32, f32)> {
    if values.len() < 2 || !max_value.is_finite() || max_value <= 0.0 {
        return Vec::new();
    }
    let pad_x = 4.0f32;
    let pad_y = 4.0f32;
    let inner_l = chart.left as f32 + pad_x;
    let inner_r = (chart.right as f32 - pad_x).max(inner_l + 1.0);
    let inner_t = chart.top as f32 + pad_y;
    let inner_b = (chart.bottom as f32 - pad_y).max(inner_t + 1.0);
    let inner_w = inner_r - inner_l;
    let inner_h = inner_b - inner_t;
    let step_x = inner_w / (values.len() - 1) as f32;

    values
        .iter()
        .enumerate()
        .map(|(i, &raw)| {
            let norm = if raw.is_finite() {
                (raw / max_value).clamp(0.0, 1.0)
            } else {
                0.0
            };
            let x = inner_l + (i as f32) * step_x;
            let y = inner_b - norm * inner_h;
            (x, y)
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn privacy_dots_layout_handles_none_single_both_and_expanded_mode() {
        let body = RectF64::from_xywh(100.0, 10.0, 220.0, 36.0);

        assert!(compute_privacy_dots_layout(body, PrivacyDotsView::default(), false).is_empty());
        assert_eq!(
            compute_privacy_dots_reserve(PrivacyDotsView::default()),
            0.0
        );

        let both = PrivacyDotsView {
            cam_active: true,
            mic_active: true,
        };
        let pill_dots = compute_privacy_dots_layout(body, both, false);
        assert_eq!(pill_dots.len(), 2);
        assert_eq!(pill_dots[0].cx, 308.0);
        assert_eq!(pill_dots[0].cy, 28.0);
        assert_eq!(pill_dots[0].color, Rgba::rgb(0x34, 0xC7, 0x59));
        assert_eq!(pill_dots[1].cx, 298.5);
        assert_eq!(pill_dots[1].cy, 28.0);
        assert_eq!(pill_dots[1].color, Rgba::rgb(0xFF, 0x95, 0x00));
        assert!((compute_privacy_dots_reserve(both) - 27.0).abs() < 1e-6);

        let expanded_mic = compute_privacy_dots_layout(
            body,
            PrivacyDotsView {
                cam_active: false,
                mic_active: true,
            },
            true,
        );
        assert_eq!(expanded_mic.len(), 1);
        assert_eq!(expanded_mic[0].cx, 308.0);
        assert_eq!(expanded_mic[0].cy, 24.0);
        assert_eq!(expanded_mic[0].color, Rgba::rgb(0xFF, 0x95, 0x00));
    }

    #[test]
    fn spectrum_bars_layout_centers_clamps_and_handles_edge_energies() {
        let rect = RectF64::from_xywh(200.0, 10.0, 34.0, 16.0);
        let energies = [0.0, -0.5, f32::NAN, 0.25, 0.5, 1.0, 2.5, f32::INFINITY];
        let bars = compute_spectrum_bars_layout(rect, &energies);

        // avail_w = (34 - 14).max(8) = 20 -> bar_w = 2.5
        for bar in &bars {
            assert!((bar.rect.width() - 2.5).abs() < 1e-5);
            assert!((bar.radius_x - 1.25).abs() < 1e-5);
            assert!((bar.rect.top + bar.rect.bottom - 36.0).abs() < 1e-4);
        }
        // Zero, negative, and NaN all clamp to minimum height 2.5
        assert!((bars[0].rect.height() - 2.5).abs() < 1e-5);
        assert!((bars[1].rect.height() - 2.5).abs() < 1e-5);
        assert!((bars[2].rect.height() - 2.5).abs() < 1e-5);
        // 0.5 energy -> 8.0 height; 1.0 / >1.0 / +inf -> 16.0 height
        assert!((bars[4].rect.height() - 8.0).abs() < 1e-5);
        assert!((bars[5].rect.height() - 16.0).abs() < 1e-5);
        assert!((bars[6].rect.height() - 16.0).abs() < 1e-5);
        assert!((bars[7].rect.height() - 16.0).abs() < 1e-5);

        // Very narrow container clamps bar_w to >= 1.6, very wide clamps to <= 4.0
        let tiny = compute_spectrum_bars_layout(RectF64::from_xywh(0.0, 0.0, 4.0, 10.0), &[0.5; 8]);
        assert!((tiny[0].rect.width() - 1.6).abs() < 1e-5);
        let wide =
            compute_spectrum_bars_layout(RectF64::from_xywh(0.0, 0.0, 200.0, 20.0), &[0.5; 8]);
        assert!((wide[0].rect.width() - 4.0).abs() < 1e-5);
        // Centered horizontally inside 200px container: total_w = 8*4 + 7*2 = 46 -> start_x = 77
        assert!((wide[0].rect.left - 77.0).abs() < 1e-5);
    }

    #[test]
    fn rolling_clock_layout_computes_slide_offsets_alphas_and_subtitle() {
        let body = RectF64::from_xywh(100.0, 10.0, 220.0, 36.0);
        let chars = [
            RollingChar {
                prev: '1',
                next: '1',
                progress: 1.0,
            },
            RollingChar {
                prev: '2',
                next: '3',
                progress: 0.5,
            },
        ];
        let advances = [10.0f32, 10.0f32];
        let layout = compute_rolling_clock_layout(body, &chars, &advances, 40.0, true, 16.5, 0.8);

        // Static char emits 1 glyph; rolling char emits 2 glyphs (prev + next)
        assert_eq!(layout.glyphs.len(), 3);
        assert_eq!(layout.glyphs[0].ch, '1');
        assert!((layout.glyphs[0].alpha - 0.8).abs() < 1e-5);
        assert_eq!(layout.glyphs[0].rect.top, 10.0);

        let p = chars[1].eased_progress() as f32;
        assert_eq!(layout.glyphs[1].ch, '2');
        assert!((layout.glyphs[1].rect.top - (10.0 - 16.0 * p)).abs() < 1e-5);
        assert!((layout.glyphs[1].alpha - 0.8 * (1.0 - p)).abs() < 1e-5);

        assert_eq!(layout.glyphs[2].ch, '3');
        assert!((layout.glyphs[2].rect.top - (10.0 + 16.0 * (1.0 - p))).abs() < 1e-5);
        assert!((layout.glyphs[2].alpha - 0.8 * p).abs() < 1e-5);

        let sub = layout.subtitle_rect.expect("subtitle rect");
        assert!(sub.right > sub.left);
        assert!((sub.right - (320.0 - 14.0 - 16.5)).abs() < 1e-4);

        let no_sub =
            compute_rolling_clock_layout(body, &chars[..1], &advances[..1], 0.0, false, 0.0, 1.0);
        assert!(no_sub.subtitle_rect.is_none());
    }

    #[test]
    fn pill_content_layout_covers_slots_spectrum_text_bounds_and_progress_bar() {
        let body = RectF64::from_xywh(100.0, 10.0, 260.0, 36.0);
        let dots = PrivacyDotsView {
            cam_active: true,
            mic_active: false,
        };

        // Media with cover + playing spectrum + progress
        let media =
            compute_pill_content_layout(body, "media", false, true, true, true, dots, Some(0.5));
        assert!(matches!(media.lead_slot, PillLeadSlot::MediaCover(_)));
        let spec = media.spectrum_rect.expect("spectrum rect");
        assert_eq!(spec.width(), 34.0);
        assert_eq!(spec.height(), 16.0);
        assert!(media.text_rect.right >= media.text_rect.left + 20.0);
        assert_eq!(media.text_rect.top, 8.0);
        assert_eq!(media.text_rect.bottom, 42.0);
        let bar = media.progress_bar.expect("progress bar");
        let fill = bar.fill.expect("progress fill");
        assert!((fill.rect.width() - bar.track.rect.width() * 0.5).abs() < 1e-4);

        // Screenshot thumb
        let shot = compute_pill_content_layout(
            body,
            "screenshot",
            true,
            false,
            true,
            false,
            PrivacyDotsView::default(),
            None,
        );
        assert!(matches!(shot.lead_slot, PillLeadSlot::ScreenshotThumb(_)));
        assert!(shot.spectrum_rect.is_none());
        assert!(shot.progress_bar.is_none());

        // Glyph slot
        let glyph = compute_pill_content_layout(
            body,
            "power",
            false,
            false,
            true,
            false,
            PrivacyDotsView::default(),
            Some(f64::NAN),
        );
        assert!(matches!(glyph.lead_slot, PillLeadSlot::Glyph(_)));
        // NaN progress -> track exists, fill is None
        assert!(glyph.progress_bar.expect("track").fill.is_none());

        // Tiny pill (width <= 48) omits progress bar and clamps text_right >= text_left + 20
        let tiny = compute_pill_content_layout(
            RectF64::from_xywh(0.0, 0.0, 40.0, 24.0),
            "custom",
            false,
            false,
            false,
            false,
            dots,
            Some(0.8),
        );
        assert_eq!(tiny.lead_slot, PillLeadSlot::None);
        assert!(tiny.progress_bar.is_none());
        assert!((tiny.text_rect.width() - 20.0).abs() < 1e-5);

        assert_eq!(format_pill_label("A", None), "A");
        assert_eq!(format_pill_label("A", Some("")), "A");
        assert_eq!(format_pill_label("A", Some("B")), "A  ·  B");
    }

    #[test]
    fn weather_precip_bars_clamps_count_width_height_and_highlights() {
        let body = RectF64::from_xywh(0.0, 0.0, 380.0, 140.0);
        assert!(compute_weather_precip_bars(body, &[], 0, 2).is_empty());

        let values = [0.0, 0.5, 1.0, 2.0, -1.0, f64::NAN];
        let bars = compute_weather_precip_bars(body, &values, 1, 3);
        assert_eq!(bars.len(), 6);
        assert!(!bars[0].highlighted);
        assert!(bars[1].highlighted);
        assert!(bars[2].highlighted);
        assert!(bars[3].highlighted);
        assert!(!bars[4].highlighted);
        assert!((bars[0].rounded_rect.rect.height() - 3.0).abs() < 1e-5);
        assert!((bars[1].rounded_rect.rect.height() - 19.0).abs() < 1e-5);
        assert!((bars[2].rounded_rect.rect.height() - 38.0).abs() < 1e-5);
        assert!((bars[3].rounded_rect.rect.height() - 38.0).abs() < 1e-5);
        assert!((bars[4].rounded_rect.rect.height() - 3.0).abs() < 1e-5);
        assert!((bars[5].rounded_rect.rect.height() - 3.0).abs() < 1e-5);

        // More than 16 bars are truncated to 16 and narrow container clamps bar width >= 3.0
        let many = vec![0.4; 24];
        let narrow =
            compute_weather_precip_bars(RectF64::from_xywh(0.0, 0.0, 120.0, 100.0), &many, -1, 5);
        assert_eq!(narrow.len(), 16);
        assert!(narrow.iter().all(|b| !b.highlighted));
        assert!((narrow[0].rounded_rect.rect.width() - 3.0).abs() < 1e-5);
    }

    #[test]
    fn power_panel_visual_covers_label_fill_and_color_thresholds() {
        let body = RectF64::from_xywh(0.0, 0.0, 360.0, 130.0);
        let base = PowerRenderView {
            percent: 15,
            has_battery: true,
            ac_online: false,
            energy_saver: false,
            status_line: String::new(),
            detail_line: String::new(),
            bluetooth_section_title: String::new(),
            bluetooth_devices: Vec::new(),
            bluetooth_overflow_count: 0,
            bluetooth_page_index: 0,
            bluetooth_page_count: 1,
        };

        // Low battery (<=20%, no AC, no saver) -> red
        let low = compute_power_panel_visual(body, &base);
        assert_eq!(low.big_label, "15%");
        assert_eq!(low.fill_color, Rgba::rgb(0xFF, 0x45, 0x3A));
        assert!(low.battery_track.is_some());
        assert!(low.battery_fill.is_some());

        // Energy saver overrides color -> amber
        let saver = compute_power_panel_visual(
            body,
            &PowerRenderView {
                energy_saver: true,
                ac_online: true,
                percent: 80,
                ..base.clone()
            },
        );
        assert_eq!(saver.fill_color, Rgba::rgb(0xFF, 0x9F, 0x0A));

        // Charging even at <=20% -> green
        let charging = compute_power_panel_visual(
            body,
            &PowerRenderView {
                ac_online: true,
                percent: 10,
                ..base.clone()
            },
        );
        assert_eq!(charging.fill_color, Rgba::rgb(0x34, 0xC7, 0x59));

        // Healthy battery (>20%) -> green, percent > 100 clamps fill to track right
        let overflow = compute_power_panel_visual(
            body,
            &PowerRenderView {
                percent: 150,
                ..base.clone()
            },
        );
        assert_eq!(overflow.fill_color, Rgba::rgb(0x34, 0xC7, 0x59));
        assert_eq!(
            overflow.battery_fill.unwrap().rect.right,
            overflow.battery_track.unwrap().rect.right
        );

        // 0% battery omits fill (fill_w <= 2.0)
        let zero = compute_power_panel_visual(
            body,
            &PowerRenderView {
                percent: 0,
                ..base.clone()
            },
        );
        assert!(zero.battery_track.is_some());
        assert!(zero.battery_fill.is_none());

        // Desktop AC without battery
        let ac = compute_power_panel_visual(
            body,
            &PowerRenderView {
                has_battery: false,
                ..base.clone()
            },
        );
        assert_eq!(ac.big_label, "AC");
        assert!(ac.battery_track.is_none());
        assert!(ac.battery_fill.is_none());
        assert!(ac.bt_rows.is_empty());

        // Connected Bluetooth devices layout (healthy, low, critical + overflow badge)
        let bt_body = RectF64::from_xywh(0.0, 0.0, 420.0, 238.0);
        let with_bt = compute_power_panel_visual(
            bt_body,
            &PowerRenderView {
                percent: 82,
                has_battery: true,
                ac_online: true,
                bluetooth_section_title: "蓝牙设备电量 · 4".into(),
                bluetooth_overflow_count: 1,
                bluetooth_page_index: 0,
                bluetooth_page_count: 2,
                bluetooth_devices: vec![
                    crate::BluetoothBatteryRowRender {
                        glyph: "\u{E7FC}".into(),
                        name: "Xbox Controller".into(),
                        percent: 8,
                        is_low: true,
                        is_critical: true,
                    },
                    crate::BluetoothBatteryRowRender {
                        glyph: "\u{E962}".into(),
                        name: "MX Master 3S".into(),
                        percent: 18,
                        is_low: true,
                        is_critical: false,
                    },
                    crate::BluetoothBatteryRowRender {
                        glyph: "\u{E7F6}".into(),
                        name: "Sony WH-1000XM5".into(),
                        percent: 90,
                        is_low: false,
                        is_critical: false,
                    },
                    crate::BluetoothBatteryRowRender {
                        glyph: "\u{E765}".into(),
                        name: "Keychron K3".into(),
                        percent: 95,
                        is_low: false,
                        is_critical: false,
                    },
                ],
                ..base.clone()
            },
        );
        assert!(with_bt.divider_rect.is_some());
        assert!(with_bt.bt_header_rect.is_some());
        assert!(with_bt.bt_overflow_rect.is_some());
        assert_eq!(with_bt.bt_rows.len(), 3);
        assert_eq!(with_bt.bt_rows[0].fill_color, Rgba::rgb(0xFF, 0x45, 0x3A));
        assert_eq!(with_bt.bt_rows[0].percent_label, "8%");
        assert_eq!(with_bt.bt_rows[1].fill_color, Rgba::rgb(0xFF, 0x9F, 0x0A));
        assert_eq!(with_bt.bt_rows[1].percent_label, "18%");
        assert_eq!(with_bt.bt_rows[2].fill_color, Rgba::rgb(0x34, 0xC7, 0x59));
        assert_eq!(with_bt.bt_rows[2].percent_label, "90%");
        assert!(with_bt.bt_rows[2].bar_fill.is_some());

        // Desktop AC + 0% Bluetooth device (omits mini bar fill, divider moves up)
        let ac_bt = compute_power_panel_visual(
            RectF64::from_xywh(0.0, 0.0, 420.0, 178.0),
            &PowerRenderView {
                has_battery: false,
                bluetooth_section_title: "Bluetooth Battery · 1".into(),
                bluetooth_devices: vec![crate::BluetoothBatteryRowRender {
                    glyph: "\u{E702}".into(),
                    name: "Empty Device".into(),
                    percent: 0,
                    is_low: true,
                    is_critical: true,
                }],
                ..base
            },
        );
        assert_eq!(ac_bt.bt_rows.len(), 1);
        assert!(ac_bt.bt_rows[0].bar_fill.is_none());
        assert!(ac_bt.bt_overflow_rect.is_none());
        assert_eq!(crate::power_panel_expanded_height(0), 140.0);
        assert_eq!(crate::power_panel_expanded_height(1), 178.0);
        assert_eq!(crate::power_panel_expanded_height(2), 208.0);
        assert_eq!(crate::power_panel_expanded_height(3), 238.0);
        assert_eq!(crate::power_panel_expanded_height(9), 238.0);
    }

    #[test]
    fn agy_styles_secondary_strip_and_context_bar_segments() {
        let dark = ThemePalette::DARK;
        let light = ThemePalette::LIGHT;

        assert_eq!(
            compute_agy_status_pill_style(AgyAgentState::Running, &dark).text,
            Rgba::rgb(0x38, 0xBD, 0xF8)
        );
        assert_eq!(
            compute_agy_status_pill_style(AgyAgentState::Running, &light).text,
            Rgba::rgb(0x02, 0x84, 0xC7)
        );
        assert_eq!(
            compute_agy_status_pill_style(AgyAgentState::WaitingForUser, &dark).text,
            Rgba::rgb(0xFF, 0xD6, 0x0A)
        );
        assert_eq!(
            compute_agy_status_pill_style(AgyAgentState::WaitingForUser, &light).text,
            Rgba::rgb(0xD9, 0x77, 0x06)
        );
        assert_eq!(
            compute_agy_status_pill_style(AgyAgentState::Idle, &dark).text,
            dark.text_secondary
        );

        assert_eq!(format_agy_header_text("AGY", ""), "AGY");
        assert_eq!(format_agy_header_text("AGY", "Opus"), "AGY · Opus");

        // Secondary strip with checklist + quota
        let strip = RectF64::from_xywh(18.0, 91.0, 340.0, 20.0);
        let cl = AgyChecklistRender {
            label: "3/4".to_string(),
            progress: 0.75,
            has_issues: true,
        };
        let both = compute_agy_secondary_strip_layout(strip, Some(&cl), true, true, &dark);
        let cl_l = both.checklist.expect("checklist");
        assert!(cl_l.bar_fill.is_some());
        assert_eq!(cl_l.label_color, Rgba::rgb(0xFF, 0xD6, 0x0A));
        assert!(both.quota_rect.is_some());
        assert!(both.quota_uses_right_aligned_caption);
        assert!(both.activity_rect.is_none());

        // Secondary strip with activity fallback only
        let act_only = compute_agy_secondary_strip_layout(strip, None, false, true, &light);
        assert!(act_only.checklist.is_none());
        assert!(act_only.quota_rect.is_none());
        assert!(act_only.activity_rect.is_some());

        // Context bar: single tone fill, tiny/zero/NaN, and multi-slice stepping
        let bar = RectF64::from_xywh(18.0, 138.0, 300.0, 9.0);
        let tone = Rgba::rgb(0x38, 0xBD, 0xF8);
        assert!(
            compute_agy_context_bar_layout(bar, 0.0, tone, &[])
                .segments
                .is_empty()
        );
        assert!(
            compute_agy_context_bar_layout(bar, f32::NAN, tone, &[])
                .segments
                .is_empty()
        );
        let single = compute_agy_context_bar_layout(bar, 0.5, tone, &[]);
        assert_eq!(single.segments.len(), 1);
        assert!((single.segments[0].rounded_rect.rect.width() - 150.0).abs() < 1e-4);

        let slices = vec![
            AgyContextSliceRender {
                fraction: 0.5,
                color: Rgba::rgb(0x38, 0xBD, 0xF8),
            },
            AgyContextSliceRender {
                fraction: 0.3,
                color: Rgba::rgb(0x34, 0xC7, 0x59),
            },
            AgyContextSliceRender {
                fraction: 0.2,
                color: Rgba::rgb(0xFF, 0x9F, 0x0A),
            },
        ];
        let multi = compute_agy_context_bar_layout(bar, 0.8, tone, &slices);
        assert_eq!(multi.segments.len(), 3);
        assert_eq!(multi.segments[0].rounded_rect.radius_x, 3.5);
        assert_eq!(multi.segments[1].rounded_rect.radius_x, 1.0);
        assert_eq!(multi.segments[2].rounded_rect.radius_x, 3.5);
        assert!((multi.segments[2].rounded_rect.rect.right - (18.0 + 240.0)).abs() < 1e-4);
        assert!(
            multi.segments[1].rounded_rect.rect.left > multi.segments[0].rounded_rect.rect.right
        );
    }

    #[test]
    fn trend_polyline_points_stay_within_chart_bounds_and_handle_edges() {
        let chart = RectF64::from_xywh(18.0, 120.0, 300.0, 40.0);
        assert!(compute_trend_polyline_points(chart, &[], 100.0).is_empty());
        assert!(compute_trend_polyline_points(chart, &[50.0], 100.0).is_empty());
        assert!(compute_trend_polyline_points(chart, &[10.0, 20.0], 0.0).is_empty());

        let pts = compute_trend_polyline_points(chart, &[0.0, 50.0, 100.0, f32::NAN, 150.0], 100.0);
        assert_eq!(pts.len(), 5);
        for (x, y) in &pts {
            assert!(*x >= chart.left as f32 && *x <= chart.right as f32);
            assert!(*y >= chart.top as f32 && *y <= chart.bottom as f32);
        }
        // Higher values appear higher (smaller y).
        assert!(pts[2].1 < pts[1].1);
        assert!(pts[1].1 < pts[0].1);
        // Rightmost point reaches the right edge of the chart.
        assert!((pts.last().unwrap().0 - (chart.right as f32 - 4.0)).abs() < 1e-3);
    }

    #[test]
    fn toolbar_tooltip_rect_centers_and_clamps_within_shell() {
        let shell = RectF64::from_xywh(200.0, 156.0, 420.0, 50.0);
        // Middle button -> centered directly below button and shell.
        let mid_btn = RectF64::from_xywh(390.0, 161.0, 40.0, 40.0);
        let mid_tip = compute_toolbar_tooltip_rect(shell, mid_btn, 48.0);
        assert!((mid_tip.top - (shell.bottom + 6.0)).abs() < 1e-6);
        assert!((mid_tip.height() - 22.0).abs() < 1e-6);
        assert!((mid_tip.center_x() - mid_btn.center_x()).abs() < 1e-6);
        assert!(mid_tip.left >= shell.left && mid_tip.right <= shell.right);

        // Leftmost button with wide label -> clamped to shell.left.
        let left_btn = RectF64::from_xywh(205.0, 161.0, 40.0, 40.0);
        let left_tip = compute_toolbar_tooltip_rect(shell, left_btn, 90.0);
        assert!((left_tip.left - shell.left).abs() < 1e-6);
        assert!(left_tip.right <= shell.right);

        // Rightmost button with wide label -> clamped to shell.right.
        let right_btn = RectF64::from_xywh(575.0, 161.0, 40.0, 40.0);
        let right_tip = compute_toolbar_tooltip_rect(shell, right_btn, 90.0);
        assert!((right_tip.right - shell.right).abs() < 1e-6);
        assert!(right_tip.left >= shell.left);
    }
}
