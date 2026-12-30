//! Platform-independent animation geometry, easing, and visibility calculations
//! extracted from `fly_in_overlay.rs`.

use dland_core::fly_in::{FlyInFrame, SparkleSample, TrailSample};
use dland_core::squircle::RectF64;

use crate::draw_layout::{RectF32, RoundedRectF32};

/// Precomputed 3-layer luminous comet ribbon segment between two adjacent trail samples.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct TrailSegmentDraw {
    pub p0: (f32, f32),
    pub p1: (f32, f32),
    pub outer_alpha: f32,
    pub outer_width: f32,
    pub mid_alpha: f32,
    pub mid_width: f32,
    pub core_alpha: f32,
    pub core_width: f32,
}

/// Computes tapered 3-layer comet trail segments with quadratic head-factor decay.
pub(crate) fn compute_comet_trail_segments(trail: &[TrailSample]) -> Vec<TrailSegmentDraw> {
    if trail.len() < 2 {
        return Vec::new();
    }
    trail
        .windows(2)
        .map(|pair| {
            let a = pair[0];
            let b = pair[1];
            let hf = (0.5 * (a.head_factor + b.head_factor)) as f32;
            let curve_fade = hf * hf;
            TrailSegmentDraw {
                p0: (a.pos.x as f32, a.pos.y as f32),
                p1: (b.pos.x as f32, b.pos.y as f32),
                outer_alpha: 0.20 * curve_fade,
                outer_width: 2.0 + 18.0 * curve_fade,
                mid_alpha: 0.62 * curve_fade,
                mid_width: 1.0 + 6.8 * curve_fade,
                core_alpha: 0.88 * curve_fade,
                core_width: 0.5 + 2.4 * curve_fade,
            }
        })
        .collect()
}

/// Precomputed bokeh sparkle glow + core draw parameters.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct SparkleDraw {
    pub x: f32,
    pub y: f32,
    pub glow_radius: f32,
    pub glow_alpha: f32,
    pub core_radius: f32,
    pub core_alpha: f32,
}

/// Filters visible sparkles (`alpha > 0.02`) and computes their outer glow & core radii.
pub(crate) fn compute_sparkle_draws(sparkles: &[SparkleSample]) -> Vec<SparkleDraw> {
    sparkles
        .iter()
        .filter_map(|sp| {
            let sa = sp.alpha as f32;
            if !sa.is_finite() || sa <= 0.02 {
                return None;
            }
            let r = sp.radius_dip as f32;
            Some(SparkleDraw {
                x: sp.pos.x as f32,
                y: sp.pos.y as f32,
                glow_radius: r * 2.4,
                glow_alpha: sa * 0.35,
                core_radius: r,
                core_alpha: sa,
            })
        })
        .collect()
}

/// Precomputed impact shockwave rings and filled energy ellipse at island entry.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct ShockwaveDraw {
    pub cx: f32,
    pub cy: f32,
    pub fill_rx: f32,
    pub fill_ry: f32,
    pub fill_alpha: f32,
    pub outer_rx: f32,
    pub outer_ry: f32,
    pub outer_alpha: f32,
    pub outer_stroke: f32,
    pub inner_rx: f32,
    pub inner_ry: f32,
    pub inner_alpha: f32,
    pub inner_stroke: f32,
}

/// Computes the expanding shockwave cubic ease-out curve and ellipse geometry when `progress ∈ (0.01, 0.99)`.
pub(crate) fn compute_shockwave_draw(
    progress: f64,
    target_x: f64,
    target_y: f64,
) -> Option<ShockwaveDraw> {
    if !progress.is_finite() || progress <= 0.01 || progress >= 0.99 {
        return None;
    }
    let p = progress as f32;
    let ease = 1.0 - (1.0 - p).powi(3);
    let ring_alpha = (1.0 - p).powi(2);
    let rx = 14.0 + 54.0 * ease;
    let ry = 8.0 + 22.0 * ease;

    Some(ShockwaveDraw {
        cx: target_x as f32,
        cy: target_y as f32,
        fill_rx: rx * 0.72,
        fill_ry: ry * 0.72,
        fill_alpha: 0.30 * ring_alpha,
        outer_rx: rx,
        outer_ry: ry,
        outer_alpha: 0.78 * ring_alpha,
        outer_stroke: 2.8 * (1.0 - p * 0.65),
        inner_rx: rx * 0.84,
        inner_ry: ry * 0.84,
        inner_alpha: 0.72 * ring_alpha,
        inner_stroke: 1.2,
    })
}

/// Visibility-gated badge and preview text rectangles for a `ClipboardText` flying card.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct ClipboardCardContentLayout {
    pub badge_rect: RectF32,
    pub badge_radius: f32,
    pub text_rect: Option<RectF32>,
}

/// Complete geometry for the flying card (elevation shadow, lift glow, screenshot inner rect, clipboard layout).
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct FlyInCardLayout {
    pub cx: f32,
    pub cy: f32,
    pub card_alpha: f32,
    pub card_rr: RoundedRectF32,
    pub shadow_rr: RoundedRectF32,
    pub glow_rr: RoundedRectF32,
    pub glow_alpha: f32,
    pub screenshot_inner_rect: RectF64,
    pub screenshot_inner_radius: f32,
    pub clipboard_content: Option<ClipboardCardContentLayout>,
}

/// Computes card shadow, glow padding, inner thumbnail bounds, and clipboard content thresholds.
/// Returns `None` when `card_alpha <= 0.02` or non-finite.
pub(crate) fn compute_fly_in_card_layout(frame: &FlyInFrame) -> Option<FlyInCardLayout> {
    let card_alpha = frame.card_alpha as f32;
    if !card_alpha.is_finite() || card_alpha <= 0.02 {
        return None;
    }

    let cx = frame.center.x as f32;
    let cy = frame.center.y as f32;
    let hw = (frame.card_width * 0.5) as f32;
    let hh = (frame.card_height * 0.5) as f32;
    let radius = (frame.corner_radius as f32).min(hw).min(hh);

    let card_rect = RectF32::from_ltrb(cx - hw, cy - hh, cx + hw, cy + hh);
    let card_rr = RoundedRectF32 {
        rect: card_rect,
        radius_x: radius,
        radius_y: radius,
    };
    let shadow_rr = RoundedRectF32 {
        rect: RectF32::from_ltrb(
            card_rect.left - 3.0,
            card_rect.top + 4.0,
            card_rect.right + 3.0,
            card_rect.bottom + 8.0,
        ),
        radius_x: radius + 3.0,
        radius_y: radius + 3.0,
    };
    let glow_pad = 5.5 + (frame.lift_glow as f32) * 4.5;
    let glow_rr = RoundedRectF32 {
        rect: RectF32::from_ltrb(
            card_rect.left - glow_pad,
            card_rect.top - glow_pad,
            card_rect.right + glow_pad,
            card_rect.bottom + glow_pad,
        ),
        radius_x: radius + glow_pad,
        radius_y: radius + glow_pad,
    };
    let glow_alpha = card_alpha * (0.24 + 0.24 * frame.lift_glow as f32);

    let screenshot_inner_rect = RectF64::from_xywh(
        (card_rect.left + 2.0) as f64,
        (card_rect.top + 2.0) as f64,
        (frame.card_width - 4.0).max(4.0),
        (frame.card_height - 4.0).max(4.0),
    );
    let screenshot_inner_radius = (radius - 1.5).max(2.0);

    let clipboard_content = if frame.card_width > 56.0 && frame.card_height > 20.0 {
        let badge_size = (frame.card_height - 12.0).clamp(12.0, 24.0) as f32;
        let badge_rect = RectF32::from_ltrb(
            card_rect.left + 8.0,
            cy - badge_size * 0.5,
            card_rect.left + 8.0 + badge_size,
            cy + badge_size * 0.5,
        );
        let text_raw = RectF32::from_ltrb(
            badge_rect.right + 7.0,
            card_rect.top + 3.0,
            card_rect.right - 10.0,
            card_rect.bottom - 3.0,
        );
        let text_rect = if text_raw.right > text_raw.left + 12.0 {
            Some(text_raw)
        } else {
            None
        };
        Some(ClipboardCardContentLayout {
            badge_rect,
            badge_radius: badge_size * 0.35,
            text_rect,
        })
    } else {
        None
    };

    Some(FlyInCardLayout {
        cx,
        cy,
        card_alpha,
        card_rr,
        shadow_rr,
        glow_rr,
        glow_alpha,
        screenshot_inner_rect,
        screenshot_inner_radius,
        clipboard_content,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use dland_core::squircle::PointF64;

    fn sample_frame(width: f64, height: f64, alpha: f64) -> FlyInFrame {
        FlyInFrame {
            center: PointF64::new(300.0, 200.0),
            card_width: width,
            card_height: height,
            corner_radius: 16.0,
            rotation_deg: 5.0,
            card_alpha: alpha,
            lift_glow: 0.5,
            target: PointF64::new(500.0, 40.0),
            shockwave_progress: 0.5,
            trail: Vec::new(),
            sparkles: Vec::new(),
            impact_ready: false,
            finished: false,
        }
    }

    #[test]
    fn comet_trail_segments_decay_quadratically_across_three_layers() {
        assert!(compute_comet_trail_segments(&[]).is_empty());
        let single = [TrailSample {
            pos: PointF64::new(10.0, 20.0),
            head_factor: 1.0,
        }];
        assert!(compute_comet_trail_segments(&single).is_empty());

        let trail = [
            TrailSample {
                pos: PointF64::new(0.0, 0.0),
                head_factor: 0.0,
            },
            TrailSample {
                pos: PointF64::new(10.0, 10.0),
                head_factor: 0.5,
            },
            TrailSample {
                pos: PointF64::new(20.0, 20.0),
                head_factor: 1.0,
            },
        ];
        let segs = compute_comet_trail_segments(&trail);
        assert_eq!(segs.len(), 2);

        // Segment 0: hf = 0.25 -> curve_fade = 0.0625
        let f0 = 0.0625f32;
        assert!((segs[0].outer_alpha - 0.20 * f0).abs() < 1e-6);
        assert!((segs[0].outer_width - (2.0 + 18.0 * f0)).abs() < 1e-5);
        assert!((segs[0].mid_alpha - 0.62 * f0).abs() < 1e-6);
        assert!((segs[0].mid_width - (1.0 + 6.8 * f0)).abs() < 1e-5);
        assert!((segs[0].core_alpha - 0.88 * f0).abs() < 1e-6);
        assert!((segs[0].core_width - (0.5 + 2.4 * f0)).abs() < 1e-5);

        // Segment 1 (closer to head) is strictly wider and brighter than segment 0
        assert!(segs[1].outer_width > segs[0].outer_width);
        assert!(segs[1].mid_alpha > segs[0].mid_alpha);
        assert!(segs[1].core_alpha > segs[0].core_alpha);
    }

    #[test]
    fn sparkle_draws_filter_sub_threshold_and_non_finite_alphas() {
        let sparkles = [
            SparkleSample {
                pos: PointF64::new(1.0, 2.0),
                radius_dip: 2.0,
                alpha: 0.02, // exactly at cutoff -> skipped
            },
            SparkleSample {
                pos: PointF64::new(3.0, 4.0),
                radius_dip: 2.0,
                alpha: f64::NAN,
            },
            SparkleSample {
                pos: PointF64::new(5.0, 6.0),
                radius_dip: 3.0,
                alpha: 0.5,
            },
        ];
        let draws = compute_sparkle_draws(&sparkles);
        assert_eq!(draws.len(), 1);
        assert_eq!(draws[0].x, 5.0);
        assert_eq!(draws[0].y, 6.0);
        assert!((draws[0].glow_radius - 7.2).abs() < 1e-5);
        assert!((draws[0].glow_alpha - 0.175).abs() < 1e-5);
        assert!((draws[0].core_radius - 3.0).abs() < 1e-5);
        assert!((draws[0].core_alpha - 0.5).abs() < 1e-5);
    }

    #[test]
    fn shockwave_draw_respects_active_window_and_cubic_ease() {
        assert!(compute_shockwave_draw(0.0, 100.0, 50.0).is_none());
        assert!(compute_shockwave_draw(0.01, 100.0, 50.0).is_none());
        assert!(compute_shockwave_draw(0.99, 100.0, 50.0).is_none());
        assert!(compute_shockwave_draw(1.0, 100.0, 50.0).is_none());
        assert!(compute_shockwave_draw(-0.2, 100.0, 50.0).is_none());
        assert!(compute_shockwave_draw(f64::NAN, 100.0, 50.0).is_none());

        let mid = compute_shockwave_draw(0.5, 500.0, 40.0).expect("active at 0.5");
        let ease = 1.0 - 0.5f32.powi(3); // 0.875
        let ring_alpha = 0.25f32;
        let expected_rx = 14.0 + 54.0 * ease;
        let expected_ry = 8.0 + 22.0 * ease;
        assert!((mid.outer_rx - expected_rx).abs() < 1e-5);
        assert!((mid.outer_ry - expected_ry).abs() < 1e-5);
        assert!((mid.fill_rx - expected_rx * 0.72).abs() < 1e-5);
        assert!((mid.inner_rx - expected_rx * 0.84).abs() < 1e-5);
        assert!((mid.outer_alpha - 0.78 * ring_alpha).abs() < 1e-5);
        assert!((mid.outer_stroke - 2.8 * (1.0 - 0.5 * 0.65)).abs() < 1e-5);
        assert_eq!(mid.inner_stroke, 1.2);
    }

    #[test]
    fn fly_in_card_layout_computes_shadow_glow_and_clipboard_thresholds() {
        // Hidden when alpha <= 0.02 or NaN
        assert!(compute_fly_in_card_layout(&sample_frame(140.0, 44.0, 0.02)).is_none());
        assert!(compute_fly_in_card_layout(&sample_frame(140.0, 44.0, f64::NAN)).is_none());

        // Full-size clipboard card shows both badge and preview text
        let full = compute_fly_in_card_layout(&sample_frame(160.0, 44.0, 0.9)).expect("visible");
        assert_eq!(full.card_rr.radius_x, 16.0);
        // glow_pad = 5.5 + 0.5 * 4.5 = 7.75
        assert!((full.glow_rr.radius_x - 23.75).abs() < 1e-5);
        assert!((full.shadow_rr.rect.bottom - (full.card_rr.rect.bottom + 8.0)).abs() < 1e-5);
        assert!((full.glow_alpha - 0.9 * (0.24 + 0.12)).abs() < 1e-5);
        let clip = full.clipboard_content.expect("clipboard badge");
        assert!((clip.badge_rect.width() - 24.0).abs() < 1e-5);
        assert!(clip.text_rect.is_some());

        // Narrow card (>56 width, >20 height, but text area <= 12) shows badge without text
        let narrow =
            compute_fly_in_card_layout(&sample_frame(57.0, 40.0, 0.8)).expect("narrow visible");
        let narrow_clip = narrow.clipboard_content.expect("badge visible");
        assert!(narrow_clip.text_rect.is_none());

        // Tiny card (<=56 width or <=20 height) hides clipboard content and clamps radius & inner rect
        let tiny = compute_fly_in_card_layout(&sample_frame(6.0, 6.0, 0.8)).expect("tiny visible");
        assert!(tiny.clipboard_content.is_none());
        assert_eq!(tiny.card_rr.radius_x, 3.0);
        assert_eq!(tiny.screenshot_inner_rect.width(), 4.0);
        assert_eq!(tiny.screenshot_inner_rect.height(), 4.0);
        assert_eq!(tiny.screenshot_inner_radius, 2.0);
    }
}
