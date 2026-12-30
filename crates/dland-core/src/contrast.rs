//! Adaptive backdrop contrast sampling geometry and hysteresis state machine.
//!
//! Ported from Shima's `BackdropContrastSampler.cs`:
//! - Samples only three thin strips strictly *outside* the island bounding box
//!   (left, right, bottom) separated by `STRIP_GAP_PX`, preventing self-feedback flicker.
//! - Uses hysteresis thresholds (`0.22` / `0.34`) and consecutive-sample debouncing.

use crate::annotation::RectI32;

pub const STRIP_GAP_PX: i32 = 3;
pub const STRIP_THICKNESS_PX: i32 = 4;
pub const DARK_THRESHOLD: f64 = 0.22;
pub const LIGHT_THRESHOLD: f64 = 0.34;
pub const DEFAULT_DEBOUNCE_SAMPLES: usize = 2;

/// Hysteresis + debounce state machine mapping background luminance to island surface theme.
///
/// When background luminance is dark (`<= 0.22`), the island switches to a **light** surface
/// so it stays visually separated from dark titlebars/wallpapers.
#[derive(Debug, Clone)]
pub struct ContrastHysteresisState {
    debounce_count: usize,
    has_sampled: bool,
    consecutive_dark: usize,
    consecutive_light: usize,
    is_light_surface: bool,
}

impl ContrastHysteresisState {
    pub fn new(debounce_samples: usize, initial_light_surface: bool) -> Self {
        Self {
            debounce_count: debounce_samples.max(1),
            has_sampled: false,
            consecutive_dark: 0,
            consecutive_light: 0,
            is_light_surface: initial_light_surface,
        }
    }

    pub fn is_light_surface(&self) -> bool {
        self.is_light_surface
    }

    /// True after a sample crossed the opposite threshold and awaits debounce confirmation.
    pub fn has_pending_flip(&self) -> bool {
        self.consecutive_dark > 0 || self.consecutive_light > 0
    }

    pub fn update(&mut self, luminance: f64) -> bool {
        if !luminance.is_finite() {
            return self.is_light_surface;
        }
        let luma = luminance.clamp(0.0, 1.0);

        if !self.has_sampled {
            self.has_sampled = true;
            if luma <= DARK_THRESHOLD {
                self.is_light_surface = true;
            } else if luma >= LIGHT_THRESHOLD {
                self.is_light_surface = false;
            }
            self.consecutive_dark = 0;
            self.consecutive_light = 0;
            return self.is_light_surface;
        }

        if !self.is_light_surface {
            if luma <= DARK_THRESHOLD {
                self.consecutive_light = 0;
                self.consecutive_dark += 1;
                if self.consecutive_dark >= self.debounce_count {
                    self.is_light_surface = true;
                    self.consecutive_dark = 0;
                }
            } else {
                self.consecutive_dark = 0;
            }
        } else if luma >= LIGHT_THRESHOLD {
            self.consecutive_dark = 0;
            self.consecutive_light += 1;
            if self.consecutive_light >= self.debounce_count {
                self.is_light_surface = false;
                self.consecutive_light = 0;
            }
        } else {
            self.consecutive_light = 0;
        }

        self.is_light_surface
    }

    pub fn reset(&mut self, initial_light_surface: bool) {
        self.has_sampled = false;
        self.consecutive_dark = 0;
        self.consecutive_light = 0;
        self.is_light_surface = initial_light_surface;
    }
}

/// Computes `[left, right, bottom]` sampling strips strictly outside `island_rect_px`
/// clipped to `monitor_rect_px`. Never overlaps `island_rect_px`.
pub fn compute_outer_strips(
    island_rect_px: RectI32,
    monitor_rect_px: RectI32,
) -> [Option<RectI32>; 3] {
    if island_rect_px.width <= 0 || island_rect_px.height <= 0 {
        return [None, None, None];
    }

    let left = clip_rect(
        RectI32::new(
            island_rect_px.x - STRIP_GAP_PX - STRIP_THICKNESS_PX,
            island_rect_px.y,
            STRIP_THICKNESS_PX,
            island_rect_px.height,
        ),
        monitor_rect_px,
    );

    let right = clip_rect(
        RectI32::new(
            island_rect_px.right() + STRIP_GAP_PX,
            island_rect_px.y,
            STRIP_THICKNESS_PX,
            island_rect_px.height,
        ),
        monitor_rect_px,
    );

    let bottom = clip_rect(
        RectI32::new(
            island_rect_px.x,
            island_rect_px.bottom() + STRIP_GAP_PX,
            island_rect_px.width,
            STRIP_THICKNESS_PX,
        ),
        monitor_rect_px,
    );

    [left, right, bottom]
}

fn clip_rect(rect: RectI32, bounds: RectI32) -> Option<RectI32> {
    let x0 = rect.x.max(bounds.x);
    let y0 = rect.y.max(bounds.y);
    let x1 = rect.right().min(bounds.right());
    let y1 = rect.bottom().min(bounds.bottom());
    if x1 <= x0 || y1 <= y0 {
        None
    } else {
        Some(RectI32::new(x0, y0, x1 - x0, y1 - y0))
    }
}

/// Computes Rec. 709 average relative luminance (`0.0..=1.0`) from packed BGRA8 pixels.
pub fn average_bgra_luminance(bgra: &[u8], sample_step_px: usize) -> Option<f64> {
    let step = sample_step_px.max(1);
    let pixel_count = bgra.len() / 4;
    if pixel_count == 0 {
        return None;
    }

    let mut sum = 0.0f64;
    let mut count = 0usize;
    let mut i = 0usize;
    while i < pixel_count {
        let base = i * 4;
        let b = bgra[base] as f64 / 255.0;
        let g = bgra[base + 1] as f64 / 255.0;
        let r = bgra[base + 2] as f64 / 255.0;
        sum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
        count += 1;
        i += step;
    }

    if count == 0 {
        None
    } else {
        Some((sum / count as f64).clamp(0.0, 1.0))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn first_sample_applies_immediately_and_subsequent_flips_debounce() {
        let mut state = ContrastHysteresisState::new(DEFAULT_DEBOUNCE_SAMPLES, false);
        assert!(state.update(0.10));
        assert!(!state.has_pending_flip());

        // Deadband preserves current light surface.
        assert!(state.update(0.28));
        assert!(!state.has_pending_flip());

        // First bright sample arms debounce without flipping yet.
        assert!(state.update(0.50));
        assert!(state.has_pending_flip());

        // Second consecutive bright sample flips back to dark surface.
        assert!(!state.update(0.45));
        assert!(!state.has_pending_flip());

        // NaN is ignored safely.
        assert!(!state.update(f64::NAN));
    }

    #[test]
    fn outer_strips_never_overlap_island_rect() {
        let monitor = RectI32::new(0, 0, 1920, 1080);
        let island = RectI32::new(800, 8, 220, 40);
        let [left, right, bottom] = compute_outer_strips(island, monitor);

        let l = left.unwrap();
        let r = right.unwrap();
        let b = bottom.unwrap();

        assert!(l.right() <= island.x - STRIP_GAP_PX);
        assert!(r.x >= island.right() + STRIP_GAP_PX);
        assert!(b.y >= island.bottom() + STRIP_GAP_PX);
    }

    #[test]
    fn outer_strips_clip_at_monitor_edges() {
        let monitor = RectI32::new(0, 0, 400, 300);
        let island = RectI32::new(0, 0, 400, 40);
        let [left, right, bottom] = compute_outer_strips(island, monitor);
        assert!(left.is_none());
        assert!(right.is_none());
        assert!(bottom.is_some());
    }

    #[test]
    fn average_bgra_luminance_matches_rec709() {
        let white = [255u8, 255, 255, 255, 255, 255, 255, 255];
        let black = [0u8, 0, 0, 255];
        let pure_green = [0u8, 255, 0, 255];
        assert!((average_bgra_luminance(&white, 1).unwrap() - 1.0).abs() < 1e-6);
        assert!(average_bgra_luminance(&black, 1).unwrap().abs() < 1e-6);
        assert!((average_bgra_luminance(&pure_green, 1).unwrap() - 0.7152).abs() < 1e-6);
        assert!(average_bgra_luminance(&[], 1).is_none());
    }

    #[test]
    fn first_light_sample_deadband_dark_to_light_debounce_and_reset() {
        // First bright sample immediately switches an initially light surface to dark surface.
        let mut state = ContrastHysteresisState::new(DEFAULT_DEBOUNCE_SAMPLES, true);
        assert!(state.is_light_surface());
        assert!(!state.update(0.80));
        assert!(!state.is_light_surface());
        assert!(!state.has_pending_flip());

        // Non-finite samples do not arm debounce or flip state.
        assert!(!state.update(f64::INFINITY));
        assert!(!state.update(f64::NEG_INFINITY));
        assert!(!state.has_pending_flip());

        // Deadband preserves dark surface.
        assert!(!state.update(0.28));
        assert!(!state.has_pending_flip());

        // Dark-to-light-surface debounce: one dark sample arms pending flip without flipping.
        assert!(!state.update(0.10));
        assert!(state.has_pending_flip());

        // Interruption by a deadband or bright sample resets the dark debounce counter.
        assert!(!state.update(0.28));
        assert!(!state.has_pending_flip());

        // Two consecutive dark samples (including clamped negative luminance) flip to light surface.
        assert!(!state.update(-0.5));
        assert!(state.has_pending_flip());
        assert!(state.update(DARK_THRESHOLD));
        assert!(state.is_light_surface());
        assert!(!state.has_pending_flip());

        // Light-to-dark-surface debounce interrupted by deadband resets pending flip.
        assert!(state.update(1.5));
        assert!(state.has_pending_flip());
        assert!(state.update(0.28));
        assert!(!state.has_pending_flip());

        // Reset restores initial surface, clears pending debounce, and makes next sample immediate.
        assert!(state.update(0.60));
        assert!(state.has_pending_flip());
        state.reset(false);
        assert!(!state.is_light_surface());
        assert!(!state.has_pending_flip());

        // First sample after reset in deadband keeps the reset surface without arming debounce.
        assert!(!state.update(0.28));
        assert!(!state.is_light_surface());
        assert!(!state.has_pending_flip());

        // Reset again and confirm first dark sample applies immediately (no debounce needed).
        state.reset(false);
        assert!(state.update(0.05));
        assert!(state.is_light_surface());
        assert!(!state.has_pending_flip());

        // Zero debounce_samples is clamped to 1.
        let mut instant = ContrastHysteresisState::new(0, true);
        assert!(!instant.update(0.90));
        assert!(instant.update(0.10));
        assert!(!instant.has_pending_flip());
    }

    #[test]
    fn outer_strips_reject_non_positive_island_dimensions_and_clip_bottom() {
        let monitor = RectI32::new(0, 0, 1920, 1080);
        assert_eq!(
            compute_outer_strips(RectI32::new(100, 100, 0, 40), monitor),
            [None, None, None]
        );
        assert_eq!(
            compute_outer_strips(RectI32::new(100, 100, 200, 0), monitor),
            [None, None, None]
        );
        assert_eq!(
            compute_outer_strips(RectI32::new(100, 100, -10, 40), monitor),
            [None, None, None]
        );

        let bottom_island = RectI32::new(800, 1040, 200, 40);
        let [left, right, bottom] = compute_outer_strips(bottom_island, monitor);
        assert!(left.is_some());
        assert!(right.is_some());
        assert!(bottom.is_none());
    }

    #[test]
    fn average_bgra_luminance_supports_strided_sampling_and_short_buffers() {
        // Fewer than 4 bytes yields None.
        assert!(average_bgra_luminance(&[255, 255, 255], 1).is_none());

        // Alternating white and black pixels: step 1 averages to 0.5, step 2 samples only white (1.0).
        let alternating = [
            255u8, 255, 255, 255, // pixel 0: white
            0, 0, 0, 255, // pixel 1: black
            255, 255, 255, 255, // pixel 2: white
            0, 0, 0, 255, // pixel 3: black
        ];
        assert!((average_bgra_luminance(&alternating, 0).unwrap() - 0.5).abs() < 1e-6);
        assert!((average_bgra_luminance(&alternating, 1).unwrap() - 0.5).abs() < 1e-6);
        assert!((average_bgra_luminance(&alternating, 2).unwrap() - 1.0).abs() < 1e-6);

        // Step 3 samples pixel 0 (white) and pixel 3 (black) -> 0.5.
        assert!((average_bgra_luminance(&alternating, 3).unwrap() - 0.5).abs() < 1e-6);

        // Pure red and pure blue Rec. 709 coefficients.
        let pure_red = [0u8, 0, 255, 255];
        let pure_blue = [255u8, 0, 0, 255];
        assert!((average_bgra_luminance(&pure_red, 1).unwrap() - 0.2126).abs() < 1e-6);
        assert!((average_bgra_luminance(&pure_blue, 1).unwrap() - 0.0722).abs() < 1e-6);
    }
}
