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

/// Converts a single scRGB linear HDR pixel (`1.0 == 80 nits`) to sRGB `u8`
/// using extended Reinhard tone mapping scaled by the display's SDR white level.
///
/// Prevents washed-out / overexposed screenshots on Windows HDR monitors.
pub fn tonemap_scrgb_to_srgb_u8(linear_scrgb: f32, sdr_white_nits: f32) -> u8 {
    if !linear_scrgb.is_finite() || linear_scrgb <= 0.0 {
        return 0;
    }
    let scale = (80.0 / sdr_white_nits.max(80.0)).clamp(0.05, 1.0);
    let x = linear_scrgb * scale;
    // Extended Reinhard curve (soft shoulder preserves bright UI whites cleanly).
    let white_pt = 4.0f32;
    let mapped = (x * (1.0 + x / (white_pt * white_pt))) / (1.0 + x);
    let clamped = mapped.clamp(0.0, 1.0);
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
    fn hdr_tonemap_handles_black_white_and_highlights() {
        assert_eq!(tonemap_scrgb_to_srgb_u8(0.0, 200.0), 0);
        assert_eq!(tonemap_scrgb_to_srgb_u8(-0.5, 200.0), 0);
        assert_eq!(tonemap_scrgb_to_srgb_u8(f32::NAN, 200.0), 0);
        let mid = tonemap_scrgb_to_srgb_u8(1.25, 200.0);
        let bright = tonemap_scrgb_to_srgb_u8(10.0, 200.0);
        assert!(mid > 100 && mid < 240, "mid={mid}");
        assert!(bright > mid);
    }

    #[test]
    fn right_click_follows_wechat_cancel_order() {
        let s = ScreenshotSessionState::Annotating.on_right_click();
        assert_eq!(s, ScreenshotSessionState::Selecting);
        assert_eq!(s.on_right_click(), ScreenshotSessionState::Cancelled);
        assert!(!ScreenshotSessionState::Cancelled.is_active());
    }
}
