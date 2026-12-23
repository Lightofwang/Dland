//! Screenshot capture, HDR tone mapping, window/UIA snap, annotation overlay,
//! pin-to-screen floating windows, OCR/QR, and scrolling capture subsystem.

use dland_core::annotation::RectI32;

#[cfg(windows)]
pub mod dxgi;
#[cfg(windows)]
pub mod ocr;
#[cfg(windows)]
pub mod overlay;
#[cfg(windows)]
pub mod pin;
#[cfg(windows)]
pub mod scrolling;
#[cfg(windows)]
pub mod uia_snap;

/// Raw captured desktop image in premultiplied or straight BGRA8 physical pixels.
#[derive(Debug, Clone)]
pub struct CapturedFrame {
    pub bounds_px: RectI32,
    pub dpi_x: u32,
    pub dpi_y: u32,
    pub bgra: Vec<u8>,
    pub was_hdr_tonemapped: bool,
}

/// High-level screenshot interaction state machine.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ScreenshotSessionState {
    #[default]
    Idle,
    Countdown {
        remaining_ms: u64,
    },
    Selecting,
    Annotating,
    Completed,
    Cancelled,
}

impl ScreenshotSessionState {
    /// Right-click follows WeChat muscle memory: cancel selection before exiting overlay.
    pub fn on_right_click(self) -> Self {
        match self {
            Self::Annotating => Self::Selecting,
            Self::Selecting => Self::Cancelled,
            Self::Countdown { .. } => Self::Cancelled,
            other => other,
        }
    }

    pub fn is_active(self) -> bool {
        !matches!(self, Self::Idle | Self::Completed | Self::Cancelled)
    }
}

/// Platform capture provider (DXGI Desktop Duplication primary, WGC/GDI fallback in M2).
pub trait CaptureBackend {
    type Error;

    fn capture_monitor(&mut self, monitor_bounds: RectI32) -> Result<CapturedFrame, Self::Error>;
}

/// Converts a single scRGB linear HDR pixel (`1.0 == 80 nits`) to sRGB `u8`.
///
/// Maps SDR `[0.0, sdr_white_nits / 80.0]` strictly as identity before applying
/// the sRGB OETF so pure SDR white (`#FFFFFF`) always maps to exact `255`
/// instead of dimming to gray.
pub fn tonemap_scrgb_to_srgb_u8(linear_scrgb: f32, sdr_white_nits: f32) -> u8 {
    if !linear_scrgb.is_finite() || linear_scrgb <= 0.0 {
        return 0;
    }
    let scale = (80.0 / sdr_white_nits.max(80.0)).clamp(0.05, 1.0);
    let x = (linear_scrgb * scale).clamp(0.0, 1.0);
    linear_to_srgb_u8(x)
}

/// Converts an scRGB linear HDR pixel while smoothly compressing super-white
/// highlights above `0.85 * SDR` when `peak_sdr_ratio > 1.0`.
pub fn tonemap_scrgb_hdr_highlight(
    linear_scrgb: f32,
    sdr_white_nits: f32,
    peak_sdr_ratio: f32,
) -> u8 {
    if !linear_scrgb.is_finite() || linear_scrgb <= 0.0 {
        return 0;
    }
    let scale = (80.0 / sdr_white_nits.max(80.0)).clamp(0.05, 1.0);
    let x = linear_scrgb * scale;
    let mapped = if !peak_sdr_ratio.is_finite() || peak_sdr_ratio <= 1.0 || x <= 0.85 {
        x.clamp(0.0, 1.0)
    } else {
        let excess = (x - 0.85).max(0.0);
        let peak_excess = (peak_sdr_ratio - 0.85).max(1e-3);
        let t = (excess / peak_excess).clamp(0.0, 1.0);
        // Monotonic smooth shoulder mapping [0.85, peak_sdr_ratio] -> [0.85, 1.0].
        0.85 + 0.15 * (t * (2.0 - t))
    };
    linear_to_srgb_u8(mapped.clamp(0.0, 1.0))
}

fn linear_to_srgb_u8(linear: f32) -> u8 {
    let clamped = linear.clamp(0.0, 1.0);
    let srgb = if clamped <= 0.003_130_8 {
        clamped * 12.92
    } else {
        1.055 * clamped.powf(1.0 / 2.4) - 0.055
    };
    (srgb * 255.0).round().clamp(0.0, 255.0) as u8
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hdr_tonemap_preserves_exact_sdr_white_and_compresses_highlights() {
        assert_eq!(tonemap_scrgb_to_srgb_u8(0.0, 200.0), 0);
        assert_eq!(tonemap_scrgb_to_srgb_u8(-0.5, 200.0), 0);
        assert_eq!(tonemap_scrgb_to_srgb_u8(f32::NAN, 200.0), 0);
        assert_eq!(tonemap_scrgb_to_srgb_u8(1.0, 80.0), 255);
        assert_eq!(tonemap_scrgb_to_srgb_u8(200.0 / 80.0, 200.0), 255);
        assert_eq!(tonemap_scrgb_to_srgb_u8(0.5, 80.0), 188);

        let sdr_hi = tonemap_scrgb_hdr_highlight(0.8 * 2.5, 200.0, 4.0);
        let hdr_mid = tonemap_scrgb_hdr_highlight(2.0 * 2.5, 200.0, 4.0);
        let hdr_peak = tonemap_scrgb_hdr_highlight(4.0 * 2.5, 200.0, 4.0);
        assert_eq!(sdr_hi, tonemap_scrgb_to_srgb_u8(0.8 * 2.5, 200.0));
        assert!(hdr_mid > sdr_hi && hdr_mid < hdr_peak);
        assert_eq!(hdr_peak, 255);
    }

    #[test]
    fn right_click_follows_wechat_cancel_order() {
        let s = ScreenshotSessionState::Annotating.on_right_click();
        assert_eq!(s, ScreenshotSessionState::Selecting);
        assert_eq!(s.on_right_click(), ScreenshotSessionState::Cancelled);
        assert!(!ScreenshotSessionState::Cancelled.is_active());
    }
}
