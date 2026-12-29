//! Screenshot capture, HDR tone mapping, window/UIA snap, annotation overlay,
//! pin-to-screen floating windows, OCR/QR, and scrolling capture subsystem.

use std::collections::HashMap;
use std::path::PathBuf;

use dland_core::annotation::{RectI32, Rgba};
use dland_core::centering::MonitorDescriptor;
use dland_core::config::ToolStylePreset;
use thiserror::Error;

pub mod beautify;
pub mod compositor;
pub mod export;
pub mod magnifier;
pub mod ocr;
pub mod overlay;
pub mod pin;
pub mod qr;
pub(crate) mod region_session;
pub mod scrolling;
pub mod snap;
pub mod text_input;

#[cfg(windows)]
pub mod d2d_annot;
#[cfg(windows)]
pub mod dxgi;
#[cfg(windows)]
pub mod uia_snap;

/// RAII COM apartment guard: pairs `CoUninitialize` strictly when `CoInitializeEx` returns
/// `S_OK` or `S_FALSE` (never on `RPC_E_CHANGED_MODE`), preventing COM refcount leaks.
#[cfg(windows)]
pub(crate) struct ComGuard(bool);

#[cfg(windows)]
impl ComGuard {
    pub fn init_sta() -> Self {
        use windows::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx};
        let hr = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) };
        Self(hr.is_ok())
    }

    pub fn init_mta() -> Self {
        use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoInitializeEx};
        let hr = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
        Self(hr.is_ok())
    }
}

#[cfg(windows)]
impl Drop for ComGuard {
    fn drop(&mut self) {
        if self.0 {
            unsafe {
                windows::Win32::System::Com::CoUninitialize();
            }
        }
    }
}

#[derive(Debug, Error)]
pub enum CaptureError {
    #[error("DXGI/GDI capture failed: {0}")]
    Backend(String),
    #[error("overlay window/render error: {0}")]
    Overlay(String),
    #[error("clipboard error: {0}")]
    Clipboard(String),
    #[error("export error: {0}")]
    Export(String),
    #[error("I/O error: {0}")]
    Io(String),
}

/// Raw captured desktop image in BGRA8 physical pixels (`alpha == 255`).
#[derive(Debug, Clone)]
pub struct CapturedFrame {
    pub bounds_px: RectI32,
    pub dpi_x: u32,
    pub dpi_y: u32,
    pub bgra: Vec<u8>,
    pub was_hdr_tonemapped: bool,
}

impl CapturedFrame {
    /// Returns the pixel at monitor-local `(local_x, local_y)`, or `None` if out of bounds.
    pub fn pixel_at(&self, local_x: i32, local_y: i32) -> Option<Rgba> {
        if local_x < 0
            || local_y < 0
            || local_x >= self.bounds_px.width
            || local_y >= self.bounds_px.height
        {
            return None;
        }
        let idx = ((local_y as usize) * (self.bounds_px.width as usize) + (local_x as usize)) * 4;
        if idx + 3 >= self.bgra.len() {
            return None;
        }
        Some(Rgba::rgba(
            self.bgra[idx + 2],
            self.bgra[idx + 1],
            self.bgra[idx],
            self.bgra[idx + 3],
        ))
    }

    /// Crops a virtual-screen rectangle `rect_virtual` from this monitor's captured frame.
    pub fn crop(&self, rect_virtual: RectI32) -> Option<CapturedFrame> {
        let inter = snap::intersect_rect(self.bounds_px, rect_virtual)?;
        let local_x = (inter.x - self.bounds_px.x) as usize;
        let local_y = (inter.y - self.bounds_px.y) as usize;
        let cw = inter.width as usize;
        let ch = inter.height as usize;
        let src_stride = (self.bounds_px.width as usize).checked_mul(4)?;
        let dst_stride = cw.checked_mul(4)?;
        let mut out = vec![0u8; dst_stride.checked_mul(ch)?];

        for row in 0..ch {
            let src_off = (local_y + row) * src_stride + local_x * 4;
            let dst_off = row * dst_stride;
            if src_off + dst_stride > self.bgra.len() {
                return None;
            }
            out[dst_off..dst_off + dst_stride]
                .copy_from_slice(&self.bgra[src_off..src_off + dst_stride]);
        }

        Some(CapturedFrame {
            bounds_px: inter,
            dpi_x: self.dpi_x,
            dpi_y: self.dpi_y,
            bgra: out,
            was_hdr_tonemapped: self.was_hdr_tonemapped,
        })
    }
}

/// Finds the monitor with the largest overlap against `last_region` and returns that monitor
/// along with the clamped capture rectangle (requiring at least `4×4` physical pixels).
pub fn clamp_repeat_region(
    last_region: RectI32,
    monitors: &[MonitorDescriptor],
) -> Option<(&MonitorDescriptor, RectI32)> {
    let mut best: Option<(&MonitorDescriptor, RectI32, i64)> = None;
    for mon in monitors {
        if let Some(inter) = snap::intersect_rect(mon.monitor_rect, last_region)
            && inter.width >= 4
            && inter.height >= 4
        {
            let area = (inter.width as i64) * (inter.height as i64);
            if best.is_none_or(|(_, _, a)| area > a) {
                best = Some((mon, inter, area));
            }
        }
    }
    best.map(|(m, r, _)| (m, r))
}

/// Active tool in the screenshot annotation toolbar.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ScreenshotTool {
    #[default]
    Select,
    Rect,
    Ellipse,
    Arrow,
    Line,
    Freehand,
    Highlighter,
    Mosaic,
    Text,
    StepBadge,
}

impl ScreenshotTool {
    pub const ALL: &'static [ScreenshotTool] = &[
        ScreenshotTool::Rect,
        ScreenshotTool::Ellipse,
        ScreenshotTool::Arrow,
        ScreenshotTool::Line,
        ScreenshotTool::Freehand,
        ScreenshotTool::Highlighter,
        ScreenshotTool::Mosaic,
        ScreenshotTool::Text,
        ScreenshotTool::StepBadge,
    ];

    pub fn key_name(self) -> &'static str {
        match self {
            Self::Select => "select",
            Self::Rect => "rect",
            Self::Ellipse => "ellipse",
            Self::Arrow => "arrow",
            Self::Line => "line",
            Self::Freehand => "freehand",
            Self::Highlighter => "highlighter",
            Self::Mosaic => "mosaic",
            Self::Text => "text",
            Self::StepBadge => "step_badge",
        }
    }
}

/// Final flattened capture result returned to `dland-app` for Dynamic Island capsule & drag-out.
#[derive(Debug, Clone)]
pub struct CaptureResult {
    pub selection_px: RectI32,
    pub width: u32,
    pub height: u32,
    pub bgra: Vec<u8>,
    pub png_bytes: Vec<u8>,
    pub saved_path: Option<PathBuf>,
    pub save_attempted: bool,
    pub save_failed: bool,
    pub drag_file_path: Option<PathBuf>,
    pub copy_attempted: bool,
    pub copied_to_clipboard: bool,
    pub was_hdr_tonemapped: bool,
    pub thumbnail_w: u32,
    pub thumbnail_h: u32,
    pub thumbnail_bgra: Vec<u8>,
    pub updated_tool_styles: HashMap<String, ToolStylePreset>,
}

/// Outcome of an interactive screenshot overlay session.
#[derive(Debug, Clone)]
pub enum ScreenshotOutcome {
    Completed(Box<CaptureResult>),
    Pinned {
        result: Box<CaptureResult>,
        /// Un-beautified pixels when `beautified == true`, so `PinManager` can toggle
        /// Beautify off or cycle presets reversibly without double-wrapping.
        raw_unbeautified: Option<(u32, u32, Vec<u8>)>,
        beautified: bool,
        beautify_preset: beautify::BeautifyPreset,
    },
    OcrExtracted {
        text: String,
        qr_count: usize,
        copied: bool,
    },
    ColorCopied {
        color: Rgba,
        text: String,
        copied: bool,
    },
    Cancelled,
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

/// Platform capture provider (DXGI Desktop Duplication primary, GDI fallback).
pub trait CaptureBackend {
    type Error;

    fn capture_monitor(&mut self, monitor_bounds: RectI32) -> Result<CapturedFrame, Self::Error>;
}

/// Decodes an IEEE-754 binary16 half-float (`DXGI_FORMAT_R16G16B16A16_FLOAT`) into `f32`.
pub fn f16_to_f32(bits: u16) -> f32 {
    let sign = ((bits >> 15) as u32) << 31;
    let exp = ((bits >> 10) & 0x1F) as u32;
    let mant = (bits & 0x03FF) as u32;

    let f32_bits = if exp == 0 {
        if mant == 0 {
            sign
        } else {
            // Subnormal half-float -> normalized f32
            let mut m = mant;
            let mut e = 127 - 14;
            while (m & 0x0400) == 0 {
                m <<= 1;
                e -= 1;
            }
            m &= 0x03FF;
            sign | (e << 23) | (m << 13)
        }
    } else if exp == 31 {
        // Inf or NaN
        sign | (0xFF << 23) | (mant << 13)
    } else {
        sign | ((exp + (127 - 15)) << 23) | (mant << 13)
    };
    f32::from_bits(f32_bits)
}

const FP16_LUT_THRESHOLD_PIXELS: usize = 4096;

/// Builds a 65,536-entry lookup table mapping raw IEEE-754 binary16 bit patterns (`u16`)
/// directly to tone-mapped sRGB `u8` values for the current frame parameters.
///
/// Only finite non-negative half-floats (`0x0000..0x7C00`, including positive subnormals
/// `0x0001..=0x03FF`) are populated; `+Inf` (`0x7C00`), NaNs (`0x7C01..=0x7FFF`,
/// `0xFC01..=0xFFFF`), `-Inf` (`0xFC00`), and all negative values (`0x8000..=0xFFFF`)
/// remain `0`, matching the `!linear_scrgb.is_finite() || linear_scrgb <= 0.0` guard.
fn build_fp16_tonemap_lut(sdr_white_nits: f32, peak_sdr_ratio: f32, use_shoulder: bool) -> Vec<u8> {
    let mut lut = vec![0u8; 65536];
    if use_shoulder {
        for (bits, slot) in lut.iter_mut().enumerate().take(0x7C00) {
            let linear = f16_to_f32(bits as u16);
            *slot = tonemap_scrgb_hdr_highlight(linear, sdr_white_nits, peak_sdr_ratio);
        }
    } else {
        for (bits, slot) in lut.iter_mut().enumerate().take(0x7C00) {
            let linear = f16_to_f32(bits as u16);
            *slot = tonemap_scrgb_to_srgb_u8(linear, sdr_white_nits);
        }
    }
    lut
}

/// Converts a `DXGI_FORMAT_R16G16B16A16_FLOAT` scRGB staging buffer into tightly packed BGRA8.
/// Scans peak HDR headroom first so SDR white maps to exact `255` and super-white HDR peaks
/// compress smoothly without clipping detail.
pub fn tonemap_fp16_buffer_to_bgra(
    fp16_bytes: &[u8],
    width: u32,
    height: u32,
    row_pitch: usize,
    sdr_white_nits: f32,
) -> Vec<u8> {
    let w = width as usize;
    let h = height as usize;
    if w == 0 || h == 0 || row_pitch < w.saturating_mul(8) {
        return Vec::new();
    }
    let scale = (80.0 / sdr_white_nits.max(80.0)).clamp(0.05, 1.0);

    // Quick peak scan (stride 4 pixels) to detect if HDR highlights exceed SDR white.
    let mut peak_sdr_ratio = 1.0f32;
    for y in (0..h).step_by(4) {
        let row_start = y * row_pitch;
        if row_start + w * 8 > fp16_bytes.len() {
            break;
        }
        for x in (0..w).step_by(4) {
            let off = row_start + x * 8;
            let r = f16_to_f32(u16::from_le_bytes([fp16_bytes[off], fp16_bytes[off + 1]]));
            let g = f16_to_f32(u16::from_le_bytes([
                fp16_bytes[off + 2],
                fp16_bytes[off + 3],
            ]));
            let b = f16_to_f32(u16::from_le_bytes([
                fp16_bytes[off + 4],
                fp16_bytes[off + 5],
            ]));
            let m = r.max(g).max(b);
            if m.is_finite() {
                peak_sdr_ratio = peak_sdr_ratio.max(m * scale);
            }
        }
    }

    let use_shoulder = peak_sdr_ratio > 1.05;
    let mut out = vec![0u8; w * h * 4];
    if w.saturating_mul(h) <= FP16_LUT_THRESHOLD_PIXELS {
        for y in 0..h {
            let row_start = y * row_pitch;
            if row_start + w * 8 > fp16_bytes.len() {
                break;
            }
            let dst_row = y * w * 4;
            for x in 0..w {
                let off = row_start + x * 8;
                let r = f16_to_f32(u16::from_le_bytes([fp16_bytes[off], fp16_bytes[off + 1]]));
                let g = f16_to_f32(u16::from_le_bytes([
                    fp16_bytes[off + 2],
                    fp16_bytes[off + 3],
                ]));
                let b = f16_to_f32(u16::from_le_bytes([
                    fp16_bytes[off + 4],
                    fp16_bytes[off + 5],
                ]));
                let (rb, gb, bb) = if use_shoulder {
                    (
                        tonemap_scrgb_hdr_highlight(r, sdr_white_nits, peak_sdr_ratio),
                        tonemap_scrgb_hdr_highlight(g, sdr_white_nits, peak_sdr_ratio),
                        tonemap_scrgb_hdr_highlight(b, sdr_white_nits, peak_sdr_ratio),
                    )
                } else {
                    (
                        tonemap_scrgb_to_srgb_u8(r, sdr_white_nits),
                        tonemap_scrgb_to_srgb_u8(g, sdr_white_nits),
                        tonemap_scrgb_to_srgb_u8(b, sdr_white_nits),
                    )
                };
                let dst = dst_row + x * 4;
                out[dst] = bb;
                out[dst + 1] = gb;
                out[dst + 2] = rb;
                out[dst + 3] = 255;
            }
        }
        return out;
    }

    let lut = build_fp16_tonemap_lut(sdr_white_nits, peak_sdr_ratio, use_shoulder);
    for y in 0..h {
        let row_start = y * row_pitch;
        if row_start + w * 8 > fp16_bytes.len() {
            break;
        }
        let src_row = &fp16_bytes[row_start..row_start + w * 8];
        let dst_row = &mut out[y * w * 4..(y + 1) * w * 4];
        for (src_px, dst_px) in src_row
            .as_chunks::<8>()
            .0
            .iter()
            .zip(dst_row.as_chunks_mut::<4>().0.iter_mut())
        {
            let r_bits = u16::from_le_bytes([src_px[0], src_px[1]]);
            let g_bits = u16::from_le_bytes([src_px[2], src_px[3]]);
            let b_bits = u16::from_le_bytes([src_px[4], src_px[5]]);
            dst_px[0] = lut[b_bits as usize];
            dst_px[1] = lut[g_bits as usize];
            dst_px[2] = lut[r_bits as usize];
            dst_px[3] = 255;
        }
    }
    out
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
    fn f16_decoder_and_fp16_buffer_tonemap_handle_sdr_white_and_specials() {
        assert_eq!(f16_to_f32(0x0000), 0.0);
        assert!((f16_to_f32(0x3C00) - 1.0).abs() < 1e-6); // 1.0
        assert!((f16_to_f32(0x4100) - 2.5).abs() < 1e-6); // 2.5 (200 nits / 80)
        assert!(f16_to_f32(0x7E00).is_nan());
        assert!(f16_to_f32(0x0001) > 0.0); // smallest subnormal

        // 1x1 FP16 pixel of pure SDR white at 200 nits (2.5, 2.5, 2.5, 1.0)
        let mut buf = Vec::new();
        for bits in [0x4100u16, 0x4100, 0x4100, 0x3C00] {
            buf.extend_from_slice(&bits.to_le_bytes());
        }
        let bgra = tonemap_fp16_buffer_to_bgra(&buf, 1, 1, 8, 200.0);
        assert_eq!(bgra, vec![255, 255, 255, 255]);
    }

    #[test]
    fn fp16_tonemap_lut_matches_reference_across_all_65536_bit_patterns() {
        for &sdr_white_nits in &[80.0f32, 200.0, 400.0] {
            let sdr_lut = build_fp16_tonemap_lut(sdr_white_nits, 1.0, false);
            let hdr_lut = build_fp16_tonemap_lut(sdr_white_nits, 4.0, true);
            assert_eq!(sdr_lut.len(), 65536);
            assert_eq!(hdr_lut.len(), 65536);

            for bits in 0u16..=u16::MAX {
                let linear = f16_to_f32(bits);
                let expected_sdr = tonemap_scrgb_to_srgb_u8(linear, sdr_white_nits);
                let expected_hdr = tonemap_scrgb_hdr_highlight(linear, sdr_white_nits, 4.0);
                assert_eq!(
                    sdr_lut[bits as usize], expected_sdr,
                    "SDR LUT mismatch at bits=0x{bits:04X}, sdr_white_nits={sdr_white_nits}"
                );
                assert_eq!(
                    hdr_lut[bits as usize], expected_hdr,
                    "HDR LUT mismatch at bits=0x{bits:04X}, sdr_white_nits={sdr_white_nits}"
                );
            }

            // Explicit edge-case assertions: +Inf, -Inf, NaNs, -0.0, negatives map to 0.
            for special in [
                0x7C00u16, // +Inf
                0x7C01,    // +sNaN
                0x7E00,    // +qNaN
                0x7FFF,    // +NaN
                0x8000,    // -0.0
                0x8001,    // negative subnormal
                0xBC00,    // -1.0
                0xFC00,    // -Inf
                0xFC01,    // -sNaN
                0xFE00,    // -qNaN
                0xFFFF,    // -NaN
            ] {
                assert_eq!(sdr_lut[special as usize], 0);
                assert_eq!(hdr_lut[special as usize], 0);
            }

            // Positive subnormals decode through f16_to_f32.
            for subnormal in 0x0001u16..=0x03FF {
                let expected = tonemap_scrgb_to_srgb_u8(f16_to_f32(subnormal), sdr_white_nits);
                assert_eq!(sdr_lut[subnormal as usize], expected);
            }
        }

        // Pure SDR white at 200 nits (2.5 -> 0x4100) maps to exact 255 in SDR mode.
        let sdr_lut_200 = build_fp16_tonemap_lut(200.0, 1.0, false);
        assert_eq!(sdr_lut_200[0x4100], 255);
    }

    #[test]
    fn tonemap_fp16_buffer_lut_path_matches_reference_for_sdr_and_hdr_frames() {
        // 256x256 = 65,536 pixels (> FP16_LUT_THRESHOLD_PIXELS), with 16 bytes of row padding.
        let w = 256usize;
        let h = 256usize;
        let row_pitch = w * 8 + 16;
        let sdr_white_nits = 200.0f32;
        let scale = (80.0 / sdr_white_nits.max(80.0)).clamp(0.05, 1.0);

        // Case 1: use_shoulder = false (all stride-4 sampled pixels <= SDR white, while
        // non-sampled pixels exercise every bit pattern including subnormals/NaN/Inf/negatives).
        let mut sdr_buf = vec![0xAAu8; h * row_pitch];
        for y in 0..h {
            for x in 0..w {
                let idx = y * w + x;
                let (r_bits, g_bits, b_bits) = if y % 4 == 0 && x % 4 == 0 {
                    // Keep sampled pixels at or below SDR white (2.5 = 0x4100) so use_shoulder == false.
                    (0x4100u16, 0x3C00u16, 0x0001u16)
                } else {
                    let r = idx as u16;
                    let g = (idx as u16).wrapping_add(0x4000);
                    let b = (idx as u16).wrapping_mul(3);
                    (r, g, b)
                };
                let off = y * row_pitch + x * 8;
                sdr_buf[off..off + 2].copy_from_slice(&r_bits.to_le_bytes());
                sdr_buf[off + 2..off + 4].copy_from_slice(&g_bits.to_le_bytes());
                sdr_buf[off + 4..off + 6].copy_from_slice(&b_bits.to_le_bytes());
                sdr_buf[off + 6..off + 8].copy_from_slice(&0x3C00u16.to_le_bytes());
            }
        }
        let sdr_out =
            tonemap_fp16_buffer_to_bgra(&sdr_buf, w as u32, h as u32, row_pitch, sdr_white_nits);
        assert_eq!(sdr_out.len(), w * h * 4);
        for y in 0..h {
            for x in 0..w {
                let off = y * row_pitch + x * 8;
                let r = f16_to_f32(u16::from_le_bytes([sdr_buf[off], sdr_buf[off + 1]]));
                let g = f16_to_f32(u16::from_le_bytes([sdr_buf[off + 2], sdr_buf[off + 3]]));
                let b = f16_to_f32(u16::from_le_bytes([sdr_buf[off + 4], sdr_buf[off + 5]]));
                let dst = (y * w + x) * 4;
                assert_eq!(sdr_out[dst], tonemap_scrgb_to_srgb_u8(b, sdr_white_nits));
                assert_eq!(
                    sdr_out[dst + 1],
                    tonemap_scrgb_to_srgb_u8(g, sdr_white_nits)
                );
                assert_eq!(
                    sdr_out[dst + 2],
                    tonemap_scrgb_to_srgb_u8(r, sdr_white_nits)
                );
                assert_eq!(sdr_out[dst + 3], 255);
            }
        }

        // Case 2: use_shoulder = true (all 65,536 bit patterns present; stride-4 scan finds
        // high finite HDR peaks so peak_sdr_ratio > 1.05).
        let mut hdr_buf = vec![0x55u8; h * row_pitch];
        let mut expected_peak_ratio = 1.0f32;
        for y in 0..h {
            for x in 0..w {
                let idx = (y * w + x) as u16;
                let r_bits = idx;
                let g_bits = idx.wrapping_add(0x1234);
                let b_bits = idx.wrapping_mul(5);
                let off = y * row_pitch + x * 8;
                hdr_buf[off..off + 2].copy_from_slice(&r_bits.to_le_bytes());
                hdr_buf[off + 2..off + 4].copy_from_slice(&g_bits.to_le_bytes());
                hdr_buf[off + 4..off + 6].copy_from_slice(&b_bits.to_le_bytes());
                hdr_buf[off + 6..off + 8].copy_from_slice(&0x3C00u16.to_le_bytes());
                if y % 4 == 0 && x % 4 == 0 {
                    let m = f16_to_f32(r_bits)
                        .max(f16_to_f32(g_bits))
                        .max(f16_to_f32(b_bits));
                    if m.is_finite() {
                        expected_peak_ratio = expected_peak_ratio.max(m * scale);
                    }
                }
            }
        }
        assert!(expected_peak_ratio > 1.05);
        let hdr_out =
            tonemap_fp16_buffer_to_bgra(&hdr_buf, w as u32, h as u32, row_pitch, sdr_white_nits);
        assert_eq!(hdr_out.len(), w * h * 4);
        for y in 0..h {
            for x in 0..w {
                let off = y * row_pitch + x * 8;
                let r = f16_to_f32(u16::from_le_bytes([hdr_buf[off], hdr_buf[off + 1]]));
                let g = f16_to_f32(u16::from_le_bytes([hdr_buf[off + 2], hdr_buf[off + 3]]));
                let b = f16_to_f32(u16::from_le_bytes([hdr_buf[off + 4], hdr_buf[off + 5]]));
                let dst = (y * w + x) * 4;
                assert_eq!(
                    hdr_out[dst],
                    tonemap_scrgb_hdr_highlight(b, sdr_white_nits, expected_peak_ratio)
                );
                assert_eq!(
                    hdr_out[dst + 1],
                    tonemap_scrgb_hdr_highlight(g, sdr_white_nits, expected_peak_ratio)
                );
                assert_eq!(
                    hdr_out[dst + 2],
                    tonemap_scrgb_hdr_highlight(r, sdr_white_nits, expected_peak_ratio)
                );
                assert_eq!(hdr_out[dst + 3], 255);
            }
        }
    }

    #[test]
    fn tonemap_fp16_buffer_lut_path_handles_truncated_buffer() {
        let w = 128usize;
        let h = 64usize; // 8,192 pixels (> FP16_LUT_THRESHOLD_PIXELS)
        let row_pitch = w * 8;
        let valid_rows = 32usize;
        // Truncate midway through row 32 so rows 32..64 must remain zeroed.
        let mut buf = vec![0u8; valid_rows * row_pitch + 12];
        for y in 0..valid_rows {
            for x in 0..w {
                let off = y * row_pitch + x * 8;
                for (ch, bits) in [0x4100u16, 0x3C00, 0x0000, 0x3C00].into_iter().enumerate() {
                    buf[off + ch * 2..off + ch * 2 + 2].copy_from_slice(&bits.to_le_bytes());
                }
            }
        }

        let out = tonemap_fp16_buffer_to_bgra(&buf, w as u32, h as u32, row_pitch, 200.0);
        assert_eq!(out.len(), w * h * 4);
        let expected_g = tonemap_scrgb_to_srgb_u8(1.0, 200.0);
        for y in 0..valid_rows {
            for x in 0..w {
                let dst = (y * w + x) * 4;
                assert_eq!(&out[dst..dst + 4], &[0, expected_g, 255, 255]);
            }
        }
        assert!(out[valid_rows * w * 4..].iter().all(|&b| b == 0));
    }

    #[test]
    fn crops_frame_with_negative_monitor_origin() {
        let mut bgra = vec![0u8; 4 * 4 * 4];
        // Mark local (2, 1) as blue (255, 0, 0, 255)
        let idx = (4 + 2) * 4;
        bgra[idx] = 255;
        bgra[idx + 3] = 255;
        let frame = CapturedFrame {
            bounds_px: RectI32::new(-100, 50, 4, 4),
            dpi_x: 144,
            dpi_y: 144,
            bgra,
            was_hdr_tonemapped: false,
        };
        let cropped = frame.crop(RectI32::new(-98, 51, 2, 2)).unwrap();
        assert_eq!(cropped.bounds_px, RectI32::new(-98, 51, 2, 2));
        assert_eq!(cropped.pixel_at(0, 0), Some(Rgba::rgb(0, 0, 255)));
    }

    #[test]
    fn right_click_follows_wechat_cancel_order() {
        let s = ScreenshotSessionState::Annotating.on_right_click();
        assert_eq!(s, ScreenshotSessionState::Selecting);
        assert_eq!(s.on_right_click(), ScreenshotSessionState::Cancelled);
        assert!(!ScreenshotSessionState::Cancelled.is_active());
    }

    #[test]
    fn clamp_repeat_region_selects_largest_overlapping_monitor() {
        let monitors = vec![
            MonitorDescriptor {
                device_name: "LEFT".into(),
                monitor_rect: RectI32::new(-1920, 0, 1920, 1080),
                work_rect: RectI32::new(-1920, 0, 1920, 1040),
                dpi_x: 96,
                dpi_y: 96,
                is_primary: false,
            },
            MonitorDescriptor {
                device_name: "PRIMARY".into(),
                monitor_rect: RectI32::new(0, 0, 1920, 1080),
                work_rect: RectI32::new(0, 0, 1920, 1040),
                dpi_x: 144,
                dpi_y: 144,
                is_primary: true,
            },
        ];
        // Region straddling boundary with larger overlap on LEFT monitor
        let (mon, rect) =
            clamp_repeat_region(RectI32::new(-300, 100, 400, 200), &monitors).unwrap();
        assert_eq!(mon.device_name, "LEFT");
        assert_eq!(rect, RectI32::new(-300, 100, 300, 200));

        // Completely off-screen region returns None
        assert!(clamp_repeat_region(RectI32::new(5000, 5000, 100, 100), &monitors).is_none());
    }
}
