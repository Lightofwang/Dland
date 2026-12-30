//! Cross-platform DXGI surface unpacking, SDR white-level decoding, and monitor
//! rectangle matching helpers.
//!
//! Keeping these pure calculations outside `#[cfg(windows)]` enables full Linux/CI
//! unit-test coverage of stride/length/overflow validation while `dxgi.rs` stays a
//! thin Win32/DXGI adapter.

#![cfg_attr(not(windows), allow(dead_code))]

use dland_core::annotation::RectI32;

use crate::{CaptureError, tonemap_fp16_buffer_to_bgra};

/// Platform-independent pixel format for mapped DXGI staging surfaces.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum SurfacePixelFormat {
    /// 8-bit per channel BGRA (`DXGI_FORMAT_B8G8R8A8_UNORM`).
    Bgra8Unorm,
    /// 16-bit floating-point linear scRGB RGBA (`DXGI_FORMAT_R16G16B16A16_FLOAT`).
    Rgba16Float,
}

/// Converts a Windows `DISPLAYCONFIG_SDR_WHITE_LEVEL.SDRWhiteLevel` raw value
/// (encoded as `(nits / 80.0) * 1000`) into nits clamped to `[80.0, 1000.0]`.
///
/// Returns `None` when `raw_sdr_white_level == 0`.
pub(crate) fn decode_sdr_white_level_nits(raw_sdr_white_level: u32) -> Option<f32> {
    if raw_sdr_white_level == 0 {
        return None;
    }
    let nits = (raw_sdr_white_level as f32 / 1000.0) * 80.0;
    Some(nits.clamp(80.0, 1000.0))
}

/// Constructs a `RectI32` from Win32-style `(left, top, right, bottom)` desktop coordinates.
#[inline]
pub(crate) fn desktop_rect_from_ltrb(left: i32, top: i32, right: i32, bottom: i32) -> RectI32 {
    RectI32::new(left, top, right - left, bottom - top)
}

/// Returns `true` when two monitor rectangles have identical origin and extent.
#[inline]
pub(crate) fn monitor_rect_matches(output_rect: RectI32, target_bounds: RectI32) -> bool {
    output_rect == target_bounds
}

/// Matches a DXGI output against target monitor bounds or (as fallback) case-insensitive
/// GDI device name (e.g. `\\.\DISPLAY1`).
pub(crate) fn monitor_output_matches(
    output_rect: RectI32,
    output_name: &str,
    target_bounds: RectI32,
    target_device_name: Option<&str>,
) -> bool {
    monitor_rect_matches(output_rect, target_bounds)
        || target_device_name.is_some_and(|n| n.eq_ignore_ascii_case(output_name))
}

/// Unpacks a mapped DXGI staging surface into tightly packed opaque BGRA8 pixels
/// (`alpha == 255`), returning `(bgra_bytes, was_hdr_tonemapped)`.
///
/// Validates non-zero dimensions, minimum row pitch, checked byte-size arithmetic,
/// and source slice length `(height - 1) * row_pitch + src_row_bytes` before reading
/// any pixel data so malformed driver surfaces return `CaptureError::Backend` instead
/// of panicking.
pub(crate) fn unpack_mapped_surface_to_bgra(
    src_slice: &[u8],
    width: u32,
    height: u32,
    row_pitch: usize,
    format: SurfacePixelFormat,
    sdr_white_nits: f32,
) -> Result<(Vec<u8>, bool), CaptureError> {
    if width == 0 || height == 0 {
        return Err(CaptureError::Backend(
            "empty DXGI surface dimensions".into(),
        ));
    }

    let w_usize = width as usize;
    let h_usize = height as usize;
    let dst_row_bytes = w_usize
        .checked_mul(4)
        .ok_or_else(|| CaptureError::Backend("BGRA row byte size overflow".into()))?;
    let dst_total_bytes = dst_row_bytes
        .checked_mul(h_usize)
        .ok_or_else(|| CaptureError::Backend("BGRA output buffer size overflow".into()))?;

    match format {
        SurfacePixelFormat::Rgba16Float => {
            let src_row_bytes = w_usize
                .checked_mul(8)
                .ok_or_else(|| CaptureError::Backend("FP16 row byte size overflow".into()))?;
            if row_pitch < src_row_bytes {
                return Err(CaptureError::Backend("invalid FP16 row pitch".into()));
            }
            let required_src_bytes = (h_usize - 1)
                .checked_mul(row_pitch)
                .and_then(|off| off.checked_add(src_row_bytes))
                .ok_or_else(|| CaptureError::Backend("FP16 source buffer size overflow".into()))?;
            if src_slice.len() < required_src_bytes {
                return Err(CaptureError::Backend("truncated FP16 source buffer".into()));
            }
            Ok((
                tonemap_fp16_buffer_to_bgra(src_slice, width, height, row_pitch, sdr_white_nits),
                true,
            ))
        }
        SurfacePixelFormat::Bgra8Unorm => {
            if row_pitch < dst_row_bytes {
                return Err(CaptureError::Backend("invalid BGRA row pitch".into()));
            }
            let required_src_bytes = (h_usize - 1)
                .checked_mul(row_pitch)
                .and_then(|off| off.checked_add(dst_row_bytes))
                .ok_or_else(|| CaptureError::Backend("BGRA source buffer size overflow".into()))?;
            if src_slice.len() < required_src_bytes {
                return Err(CaptureError::Backend("truncated BGRA source buffer".into()));
            }

            let mut out = vec![0u8; dst_total_bytes];
            for y in 0..h_usize {
                let src_off = y * row_pitch;
                let dst_off = y * dst_row_bytes;
                out[dst_off..dst_off + dst_row_bytes]
                    .copy_from_slice(&src_slice[src_off..src_off + dst_row_bytes]);
                // Ensure desktop pixels are opaque (alpha = 255).
                for px in out[dst_off..dst_off + dst_row_bytes].as_chunks_mut::<4>().0 {
                    px[3] = 255;
                }
            }
            Ok((out, false))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unpack_bgra8_handles_compact_and_strided_rows_and_forces_opaque_alpha() {
        // 2x2 image with row_pitch = 12 (4 bytes padding per row), last row only needs 8 bytes.
        // Minimum required bytes = (2 - 1) * 12 + 8 = 20.
        let src: Vec<u8> = vec![
            // Row 0: (10,20,30,0), (40,50,60,128) + 4 bytes padding
            10, 20, 30, 0, 40, 50, 60, 128, 0xAA, 0xBB, 0xCC, 0xDD,
            // Row 1: (70,80,90,1), (100,110,120,254) (no trailing padding required on final row)
            70, 80, 90, 1, 100, 110, 120, 254,
        ];
        assert_eq!(src.len(), 20);

        let (bgra, is_hdr) =
            unpack_mapped_surface_to_bgra(&src, 2, 2, 12, SurfacePixelFormat::Bgra8Unorm, 200.0)
                .expect("exact required_src_bytes must succeed");
        assert!(!is_hdr);
        assert_eq!(
            bgra,
            vec![
                10, 20, 30, 255, 40, 50, 60, 255, 70, 80, 90, 255, 100, 110, 120, 255
            ]
        );
    }

    #[test]
    fn unpack_bgra8_rejects_truncated_buffer_invalid_pitch_zero_dims_and_overflow() {
        // Truncated by 1 byte: required = (2 - 1) * 12 + 8 = 20, len = 19.
        let truncated = vec![0u8; 19];
        assert!(matches!(
            unpack_mapped_surface_to_bgra(
                &truncated,
                2,
                2,
                12,
                SurfacePixelFormat::Bgra8Unorm,
                200.0
            ),
            Err(CaptureError::Backend(_))
        ));

        // row_pitch < width * 4
        let buf = vec![0u8; 64];
        assert!(matches!(
            unpack_mapped_surface_to_bgra(&buf, 4, 2, 15, SurfacePixelFormat::Bgra8Unorm, 200.0),
            Err(CaptureError::Backend(_))
        ));

        // Zero width or zero height
        assert!(matches!(
            unpack_mapped_surface_to_bgra(&buf, 0, 2, 16, SurfacePixelFormat::Bgra8Unorm, 200.0),
            Err(CaptureError::Backend(_))
        ));
        assert!(matches!(
            unpack_mapped_surface_to_bgra(&buf, 2, 0, 16, SurfacePixelFormat::Bgra8Unorm, 200.0),
            Err(CaptureError::Backend(_))
        ));

        // Multiplication / addition overflow in (h - 1) * row_pitch + dst_row_bytes
        assert!(matches!(
            unpack_mapped_surface_to_bgra(
                &buf,
                2,
                2,
                usize::MAX,
                SurfacePixelFormat::Bgra8Unorm,
                200.0
            ),
            Err(CaptureError::Backend(_))
        ));
        assert!(matches!(
            unpack_mapped_surface_to_bgra(
                &buf,
                u32::MAX,
                u32::MAX,
                (u32::MAX as usize).saturating_mul(4),
                SurfacePixelFormat::Bgra8Unorm,
                200.0
            ),
            Err(CaptureError::Backend(_))
        ));
    }

    #[test]
    fn unpack_rgba16_float_dispatches_tonemap_and_validates_bounds() {
        // 1x1 pure SDR white at 200 nits: (2.5, 2.5, 2.5, 1.0) -> (0x4100, 0x4100, 0x4100, 0x3C00)
        let mut src = Vec::new();
        for bits in [0x4100u16, 0x4100, 0x4100, 0x3C00] {
            src.extend_from_slice(&bits.to_le_bytes());
        }
        let (bgra, is_hdr) =
            unpack_mapped_surface_to_bgra(&src, 1, 1, 8, SurfacePixelFormat::Rgba16Float, 200.0)
                .expect("valid FP16 surface");
        assert!(is_hdr);
        assert_eq!(bgra, vec![255, 255, 255, 255]);

        // Truncated FP16 buffer (7 bytes < 8)
        assert!(matches!(
            unpack_mapped_surface_to_bgra(
                &src[..7],
                1,
                1,
                8,
                SurfacePixelFormat::Rgba16Float,
                200.0
            ),
            Err(CaptureError::Backend(_))
        ));

        // Invalid FP16 pitch (< width * 8)
        assert!(matches!(
            unpack_mapped_surface_to_bgra(&src, 1, 1, 4, SurfacePixelFormat::Rgba16Float, 200.0),
            Err(CaptureError::Backend(_))
        ));

        // FP16 overflow pitch
        assert!(matches!(
            unpack_mapped_surface_to_bgra(
                &src,
                2,
                2,
                usize::MAX,
                SurfacePixelFormat::Rgba16Float,
                200.0
            ),
            Err(CaptureError::Backend(_))
        ));
    }

    #[test]
    fn decode_sdr_white_level_nits_converts_and_clamps_expected_range() {
        assert_eq!(decode_sdr_white_level_nits(0), None);
        // Below 80 nits clamps to 80.0
        assert_eq!(decode_sdr_white_level_nits(500), Some(80.0));
        // 1000 -> 80 nits, 2500 -> 200 nits, 3000 -> 240 nits
        assert_eq!(decode_sdr_white_level_nits(1000), Some(80.0));
        assert_eq!(decode_sdr_white_level_nits(2500), Some(200.0));
        assert_eq!(decode_sdr_white_level_nits(3000), Some(240.0));
        // Above 1000 nits clamps to 1000.0
        assert_eq!(decode_sdr_white_level_nits(12_500), Some(1000.0));
        assert_eq!(decode_sdr_white_level_nits(50_000), Some(1000.0));
    }

    #[test]
    fn monitor_rect_and_output_matching_handles_negative_origins_and_device_names() {
        let left_monitor = desktop_rect_from_ltrb(-1920, 0, 0, 1080);
        assert_eq!(left_monitor, RectI32::new(-1920, 0, 1920, 1080));
        assert!(monitor_rect_matches(
            left_monitor,
            RectI32::new(-1920, 0, 1920, 1080)
        ));
        assert!(!monitor_rect_matches(
            left_monitor,
            RectI32::new(0, 0, 1920, 1080)
        ));

        // Exact rect match without device name
        assert!(monitor_output_matches(
            left_monitor,
            r"\\.\DISPLAY2",
            RectI32::new(-1920, 0, 1920, 1080),
            None
        ));
        // Case-insensitive device name fallback when rect differs
        assert!(monitor_output_matches(
            left_monitor,
            r"\\.\DISPLAY2",
            RectI32::new(0, 0, 2560, 1440),
            Some(r"\\.\display2")
        ));
        // Neither rect nor device name matches
        assert!(!monitor_output_matches(
            left_monitor,
            r"\\.\DISPLAY2",
            RectI32::new(0, 0, 1920, 1080),
            Some(r"\\.\DISPLAY1")
        ));
    }
}
