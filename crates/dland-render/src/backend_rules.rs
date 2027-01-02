//! Platform-independent backend rules extracted from `dcomp_backend.rs`:
//! dynamic pill width calculation, swap-chain resize/DPI normalization,
//! and DXGI/D2D HRESULT device-lost classification.

use dland_core::activity::IslandActivity;
use dland_core::island_state::{PILL_MAX_WIDTH, PILL_MIN_WIDTH};

use crate::RenderError;

/// Fallback DPI used when an incoming DPI value is non-finite (`NaN` or `±inf`).
pub(crate) const DEFAULT_DPI: f32 = 96.0;
/// Lower bound for effective DPI to prevent degenerate scaling.
pub(crate) const MIN_DPI: f32 = 48.0;
/// Minimum DPI delta treated as a real DPI change.
pub(crate) const DPI_CHANGE_EPSILON: f32 = 0.01;

/// Raw `HRESULT` value for `D2DERR_RECREATE_TARGET` (`0x8899000C`).
pub(crate) const HR_D2DERR_RECREATE_TARGET: i32 = 0x8899_000Cu32 as i32;
/// Raw `HRESULT` value for `DXGI_ERROR_DEVICE_REMOVED` (`0x887A0005`).
pub(crate) const HR_DXGI_ERROR_DEVICE_REMOVED: i32 = 0x887A_0005u32 as i32;
/// Raw `HRESULT` value for `DXGI_ERROR_DEVICE_RESET` (`0x887A0007`).
pub(crate) const HR_DXGI_ERROR_DEVICE_RESET: i32 = 0x887A_0007u32 as i32;

/// Text style role passed to a text-width measurement callback when sizing a pill.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum PillTextRole {
    Title,
    Subtitle,
}

/// Computes dynamic pill width (DIP) clamped to `[PILL_MIN_WIDTH, PILL_MAX_WIDTH]`
/// using a caller-supplied text width measurement callback.
pub(crate) fn compute_pill_width<F>(
    main: &IslandActivity,
    rolling_time: Option<&str>,
    mut measure_text: F,
) -> f64
where
    F: FnMut(&str, PillTextRole) -> f64,
{
    let mut w = 36.0; // left + right capsule padding
    if main.provider_id == "clock"
        && let Some(time_text) = rolling_time
    {
        w += measure_text(time_text, PillTextRole::Title) + 12.0;
        if let Some(sub) = main.subtitle.as_deref().filter(|s| !s.is_empty()) {
            w += 10.0 + measure_text(sub, PillTextRole::Subtitle);
        }
        return clamp_pill_width(w);
    }

    if main.provider_id == "screenshot" {
        w += 42.0;
    } else if main.provider_id == "media" {
        w += 72.0; // cover thumbnail + 8-bar FFT spectrum
    } else if !main.glyph.is_empty() {
        w += 26.0;
    }

    let label = match main.subtitle.as_deref().filter(|s| !s.is_empty()) {
        Some(sub) => format!("{}  ·  {}", main.title, sub),
        None => main.title.clone(),
    };
    w += measure_text(&label, PillTextRole::Title);
    clamp_pill_width(w)
}

fn clamp_pill_width(width: f64) -> f64 {
    if width.is_nan() {
        PILL_MIN_WIDTH
    } else {
        width.clamp(PILL_MIN_WIDTH, PILL_MAX_WIDTH)
    }
}

/// Normalizes an incoming DPI value: non-finite values fall back to `96.0`,
/// and finite values are clamped to `>= 48.0`.
pub(crate) fn normalize_dpi(effective_dpi: f32) -> f32 {
    if effective_dpi.is_finite() {
        effective_dpi.max(MIN_DPI)
    } else {
        DEFAULT_DPI
    }
}

/// Returns `true` when `next_dpi` differs from `current_dpi` by at least `0.01`.
pub(crate) fn dpi_changed(current_dpi: f32, next_dpi: f32) -> bool {
    (current_dpi - next_dpi).abs() >= DPI_CHANGE_EPSILON
}

/// Cache invalidation policy for a successful swap-chain resize.
///
/// Swap-chain `ResizeBuffers` only requires releasing the back-buffer target bitmap.
/// Non-backbuffer GPU caches (`squircle_cache`, bitmap brushes, offscreen blurred cover)
/// remain valid across normal resizes. DirectWrite text layouts and precomputed clock
/// glyph widths only need to be invalidated once when DPI changes.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct ResizeCachePolicy {
    pub clear_gpu_caches: bool,
    pub clear_text_layout_cache: bool,
    pub recompute_clock_widths: bool,
}

/// Normalized target dimensions and DPI for a swap-chain resize.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct ResizePlan {
    pub width_px: u32,
    pub height_px: u32,
    pub effective_dpi: f32,
    pub dpi_changed: bool,
}

impl ResizePlan {
    /// Returns the cache invalidation policy for a successful resize.
    pub(crate) const fn cache_policy(&self) -> ResizeCachePolicy {
        ResizeCachePolicy {
            clear_gpu_caches: false,
            clear_text_layout_cache: self.dpi_changed,
            recompute_clock_widths: self.dpi_changed,
        }
    }
}

/// Computes a normalized resize plan or returns `None` when dimensions and DPI are unchanged.
pub(crate) fn plan_resize(
    current_width: u32,
    current_height: u32,
    current_dpi: f32,
    width_px: u32,
    height_px: u32,
    effective_dpi: f32,
) -> Option<ResizePlan> {
    let width = width_px.max(1);
    let height = height_px.max(1);
    let dpi = normalize_dpi(effective_dpi);
    let dpi_diff = dpi_changed(current_dpi, dpi);

    if current_width == width && current_height == height && !dpi_diff {
        return None;
    }

    Some(ResizePlan {
        width_px: width,
        height_px: height,
        effective_dpi: dpi,
        dpi_changed: dpi_diff,
    })
}

/// Returns `true` if a raw Win32 `HRESULT` indicates a lost/reset graphics device.
pub(crate) fn is_device_lost_hresult(hr: i32) -> bool {
    matches!(
        hr,
        HR_D2DERR_RECREATE_TARGET | HR_DXGI_ERROR_DEVICE_REMOVED | HR_DXGI_ERROR_DEVICE_RESET
    )
}

/// Maps a raw Win32 `HRESULT` into either [`RenderError::DeviceLost`] or [`RenderError::Api`].
pub(crate) fn map_dxgi_error(op: &str, hr: i32, detail: &str) -> RenderError {
    if is_device_lost_hresult(hr) {
        RenderError::DeviceLost(format!("{op}: {detail}"))
    } else {
        RenderError::Api(format!("{op}: {detail}"))
    }
}

/// Returns `true` when a graphics error requires clearing all cached GPU and DirectWrite
/// resources (i.e. device-lost / recreate-target recovery).
pub(crate) fn should_clear_caches_on_error(err: &RenderError) -> bool {
    matches!(err, RenderError::DeviceLost(_))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_activity(
        provider_id: &str,
        title: &str,
        subtitle: Option<&str>,
        glyph: &str,
    ) -> IslandActivity {
        let mut act = IslandActivity::new("test-id", provider_id, title);
        act.subtitle = subtitle.map(str::to_string);
        act.glyph = glyph.to_string();
        act
    }

    #[test]
    fn compute_pill_width_handles_clock_with_and_without_subtitle() {
        let mut calls = Vec::new();
        let clock = make_activity("clock", "12:34", Some("Tue 29"), "");
        let w = compute_pill_width(&clock, Some("12:34"), |text, role| {
            calls.push((text.to_string(), role));
            match role {
                PillTextRole::Title => 60.0,
                PillTextRole::Subtitle => 45.0,
            }
        });
        assert_eq!(
            calls,
            vec![
                ("12:34".to_string(), PillTextRole::Title),
                ("Tue 29".to_string(), PillTextRole::Subtitle),
            ]
        );
        // 36 + (60 + 12) + (10 + 45) = 163 -> clamped to PILL_MIN_WIDTH if smaller
        let expected = (36.0 + 72.0 + 55.0_f64).clamp(PILL_MIN_WIDTH, PILL_MAX_WIDTH);
        assert!((w - expected).abs() < 1e-6);

        // Empty subtitle is ignored for clock
        let clock_empty_sub = make_activity("clock", "12:34", Some(""), "");
        let mut sub_called = false;
        let w_no_sub = compute_pill_width(&clock_empty_sub, Some("12:34"), |_, role| {
            if role == PillTextRole::Subtitle {
                sub_called = true;
            }
            180.0
        });
        assert!(!sub_called);
        assert!((w_no_sub - (36.0 + 192.0)).abs() < 1e-6);

        // Clock without rolling_time falls back to generic path
        let mut seen = String::new();
        let w_fallback = compute_pill_width(&clock, None, |text, role| {
            assert_eq!(role, PillTextRole::Title);
            seen = text.to_string();
            170.0
        });
        assert_eq!(seen, "12:34  ·  Tue 29");
        assert!((w_fallback - (36.0 + 170.0)).abs() < 1e-6);
    }

    #[test]
    fn compute_pill_width_applies_provider_slots_and_subtitle_joining() {
        let shot = make_activity("screenshot", "Saved", Some("1920x1080"), "\u{E722}");
        let mut shot_label = String::new();
        let w_shot = compute_pill_width(&shot, None, |text, role| {
            assert_eq!(role, PillTextRole::Title);
            shot_label = text.to_string();
            160.0
        });
        assert_eq!(shot_label, "Saved  ·  1920x1080");
        assert!((w_shot - (36.0 + 42.0 + 160.0)).abs() < 1e-6);

        let media = make_activity("media", "Song", Some("Artist"), "\u{E8D6}");
        let w_media = compute_pill_width(&media, None, |_, _| 140.0);
        assert!((w_media - (36.0 + 72.0 + 140.0)).abs() < 1e-6);

        let glyph_act = make_activity("power", "85%", None, "\u{E83F}");
        let mut glyph_label = String::new();
        let w_glyph = compute_pill_width(&glyph_act, None, |text, _| {
            glyph_label = text.to_string();
            150.0
        });
        assert_eq!(glyph_label, "85%");
        assert!((w_glyph - (36.0 + 26.0 + 150.0)).abs() < 1e-6);

        let plain = make_activity("custom", "Notice", Some(""), "");
        let w_plain = compute_pill_width(&plain, None, |text, _| {
            assert_eq!(text, "Notice");
            180.0
        });
        assert!((w_plain - (36.0 + 180.0)).abs() < 1e-6);
    }

    #[test]
    fn compute_pill_width_clamps_bounds_and_handles_nan_negative_overflow() {
        let act = make_activity("custom", "X", None, "");
        assert_eq!(compute_pill_width(&act, None, |_, _| 0.0), PILL_MIN_WIDTH);
        assert_eq!(
            compute_pill_width(&act, None, |_, _| -500.0),
            PILL_MIN_WIDTH
        );
        assert_eq!(
            compute_pill_width(&act, None, |_, _| f64::NAN),
            PILL_MIN_WIDTH
        );
        assert_eq!(
            compute_pill_width(&act, None, |_, _| 10_000.0),
            PILL_MAX_WIDTH
        );
        assert_eq!(
            compute_pill_width(&act, None, |_, _| f64::INFINITY),
            PILL_MAX_WIDTH
        );
    }

    #[test]
    fn normalize_dpi_and_plan_resize_handle_clamping_non_finite_and_noop() {
        assert_eq!(normalize_dpi(96.0), 96.0);
        assert_eq!(normalize_dpi(144.0), 144.0);
        assert_eq!(normalize_dpi(12.0), MIN_DPI);
        assert_eq!(normalize_dpi(0.0), MIN_DPI);
        assert_eq!(normalize_dpi(-120.0), MIN_DPI);
        assert_eq!(normalize_dpi(f32::NAN), DEFAULT_DPI);
        assert_eq!(normalize_dpi(f32::INFINITY), DEFAULT_DPI);
        assert_eq!(normalize_dpi(f32::NEG_INFINITY), DEFAULT_DPI);

        // No-op when width, height, and DPI are within epsilon
        assert_eq!(plan_resize(400, 120, 96.0, 400, 120, 96.005), None);

        // Zero dimensions clamp to 1x1
        let clamped = plan_resize(400, 120, 96.0, 0, 0, f32::NAN).expect("should resize");
        assert_eq!(
            clamped,
            ResizePlan {
                width_px: 1,
                height_px: 1,
                effective_dpi: 96.0,
                dpi_changed: false,
            }
        );

        // No-op when already 1x1 and requesting 0x0 with same DPI
        assert_eq!(plan_resize(1, 1, 96.0, 0, 0, f32::NAN), None);

        // DPI-only change triggers resize plan with dpi_changed = true
        let dpi_only = plan_resize(400, 120, 96.0, 400, 120, 144.0).expect("dpi changed");
        assert_eq!(
            dpi_only,
            ResizePlan {
                width_px: 400,
                height_px: 120,
                effective_dpi: 144.0,
                dpi_changed: true,
            }
        );

        // Low DPI clamps to 48.0
        let low_dpi = plan_resize(400, 120, 96.0, 400, 120, 10.0).expect("dpi clamped");
        assert_eq!(low_dpi.effective_dpi, 48.0);
        assert!(low_dpi.dpi_changed);
    }

    #[test]
    fn hresult_classification_and_error_mapping() {
        assert!(is_device_lost_hresult(HR_D2DERR_RECREATE_TARGET));
        assert!(is_device_lost_hresult(HR_DXGI_ERROR_DEVICE_REMOVED));
        assert!(is_device_lost_hresult(HR_DXGI_ERROR_DEVICE_RESET));
        assert!(!is_device_lost_hresult(0)); // S_OK
        assert!(!is_device_lost_hresult(0x8007_0057u32 as i32)); // E_INVALIDARG

        match map_dxgi_error("Present", HR_DXGI_ERROR_DEVICE_REMOVED, "removed") {
            RenderError::DeviceLost(msg) => assert_eq!(msg, "Present: removed"),
            other => panic!("expected DeviceLost, got {other:?}"),
        }
        match map_dxgi_error("EndDraw", HR_D2DERR_RECREATE_TARGET, "recreate") {
            RenderError::DeviceLost(msg) => assert_eq!(msg, "EndDraw: recreate"),
            other => panic!("expected DeviceLost, got {other:?}"),
        }
        match map_dxgi_error("ResizeBuffers", 0x8000_4005u32 as i32, "E_FAIL") {
            RenderError::Api(msg) => assert_eq!(msg, "ResizeBuffers: E_FAIL"),
            other => panic!("expected Api error, got {other:?}"),
        }
    }

    #[test]
    fn resize_cache_policy_preserves_gpu_caches_and_invalidates_text_only_on_dpi_change() {
        // Pure size change (same DPI): keep all GPU and DirectWrite caches intact.
        let size_only = plan_resize(400, 168, 96.0, 400, 222, 96.0).expect("height changed");
        assert!(!size_only.dpi_changed);
        assert_eq!(
            size_only.cache_policy(),
            ResizeCachePolicy {
                clear_gpu_caches: false,
                clear_text_layout_cache: false,
                recompute_clock_widths: false,
            }
        );

        // DPI-only change: keep GPU caches, invalidate text layout cache & clock widths once.
        let dpi_only = plan_resize(400, 168, 96.0, 400, 168, 144.0).expect("dpi changed");
        assert!(dpi_only.dpi_changed);
        assert_eq!(
            dpi_only.cache_policy(),
            ResizeCachePolicy {
                clear_gpu_caches: false,
                clear_text_layout_cache: true,
                recompute_clock_widths: true,
            }
        );

        // Combined size + DPI change: still keep GPU caches, invalidate text caches once.
        let both = plan_resize(400, 168, 96.0, 600, 252, 144.0).expect("size and dpi changed");
        assert!(both.dpi_changed);
        assert_eq!(
            both.cache_policy(),
            ResizeCachePolicy {
                clear_gpu_caches: false,
                clear_text_layout_cache: true,
                recompute_clock_widths: true,
            }
        );
    }

    #[test]
    fn should_clear_caches_on_error_only_clears_on_device_lost() {
        let device_removed = map_dxgi_error("ResizeBuffers", HR_DXGI_ERROR_DEVICE_REMOVED, "lost");
        let device_reset = map_dxgi_error("ResizeBuffers", HR_DXGI_ERROR_DEVICE_RESET, "reset");
        let recreate_target = map_dxgi_error("GetBuffer(0)", HR_D2DERR_RECREATE_TARGET, "recreate");
        let transient_api = map_dxgi_error("ResizeBuffers", 0x8000_4005u32 as i32, "E_FAIL");

        assert!(should_clear_caches_on_error(&device_removed));
        assert!(should_clear_caches_on_error(&device_reset));
        assert!(should_clear_caches_on_error(&recreate_target));
        assert!(!should_clear_caches_on_error(&transient_api));
    }
}
