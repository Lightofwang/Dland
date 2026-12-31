//! Cross-platform DXGI surface unpacking, SDR white-level decoding, and monitor
//! rectangle matching helpers.
//!
//! Keeping these pure calculations outside `#[cfg(windows)]` enables full Linux/CI
//! unit-test coverage of stride/length/overflow validation while `dxgi.rs` stays a
//! thin Win32/DXGI adapter.

#![cfg_attr(not(windows), allow(dead_code))]

use std::collections::HashMap;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

use dland_core::annotation::RectI32;

use crate::{CaptureError, tonemap_fp16_buffer_to_bgra};

/// Default SDR content white level in nits when Windows DisplayConfig does not report one.
pub(crate) const DEFAULT_SDR_WHITE_NITS: f32 = 200.0;

/// Default TTL for the process-level display configuration cache.
/// Explicit `WM_DISPLAYCHANGE` / `WM_DPICHANGED` invalidations clear the cache immediately;
/// this TTL is a safety net for settings changes (such as the SDR brightness slider) that
/// may not broadcast `WM_DISPLAYCHANGE`.
pub(crate) const DISPLAY_CONFIG_CACHE_TTL: Duration = Duration::from_secs(30);

/// Bit 1 (`0x2`) of `DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO.Anonymous.value` is
/// `advancedColorEnabled` in the Windows SDK (`wingdi.h`).
const ADVANCED_COLOR_ENABLED_BIT: u32 = 1 << 1;

static DISPLAY_CONFIG_GENERATION: AtomicU64 = AtomicU64::new(0);

/// Bumps the process-wide display configuration generation so the next capture refreshes
/// per-monitor HDR status and SDR white-level values from Windows DisplayConfig.
pub(crate) fn invalidate_display_config_cache() {
    DISPLAY_CONFIG_GENERATION.fetch_add(1, Ordering::AcqRel);
}

/// Returns the current process-wide display configuration cache generation.
pub(crate) fn current_display_config_generation() -> u64 {
    DISPLAY_CONFIG_GENERATION.load(Ordering::Acquire)
}

/// Platform-independent HDR state for a monitor.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub(crate) enum MonitorHdrState {
    /// Confirmed SDR (Windows Advanced Color / HDR is explicitly disabled).
    Sdr,
    /// Confirmed HDR (Windows Advanced Color / HDR is enabled or DXGI output reports HDR color space).
    Hdr,
    /// Unable to determine HDR state; callers must conservatively route to DXGI.
    #[default]
    Unknown,
}

/// Per-monitor display configuration snapshot entry.
#[derive(Debug, Clone, Copy, PartialEq)]
pub(crate) struct MonitorDisplayConfig {
    pub(crate) sdr_white_nits: f32,
    pub(crate) hdr_state: MonitorHdrState,
}

impl Default for MonitorDisplayConfig {
    fn default() -> Self {
        Self {
            sdr_white_nits: DEFAULT_SDR_WHITE_NITS,
            hdr_state: MonitorHdrState::Unknown,
        }
    }
}

/// Process-cached snapshot of per-monitor HDR states and SDR white levels keyed by
/// normalized uppercase GDI device name (e.g. `\\.\DISPLAY1`).
#[derive(Debug, Clone, Default)]
pub(crate) struct DisplayConfigSnapshot {
    monitors: HashMap<String, MonitorDisplayConfig>,
}

impl DisplayConfigSnapshot {
    pub(crate) fn new() -> Self {
        Self {
            monitors: HashMap::new(),
        }
    }

    pub(crate) fn is_empty(&self) -> bool {
        self.monitors.is_empty()
    }

    /// Inserts or merges a DisplayConfig path observation for `device_name`.
    pub(crate) fn record_display_config_path(
        &mut self,
        device_name: &str,
        sdr_white_nits: Option<f32>,
        hdr_state: MonitorHdrState,
    ) {
        let key = normalize_device_name(device_name);
        if key.is_empty() {
            return;
        }
        self.monitors
            .entry(key)
            .and_modify(|entry| {
                if let Some(nits) = sdr_white_nits {
                    entry.sdr_white_nits = nits;
                }
                entry.hdr_state = merge_display_config_hdr_state(entry.hdr_state, hdr_state);
            })
            .or_insert(MonitorDisplayConfig {
                sdr_white_nits: sdr_white_nits.unwrap_or(DEFAULT_SDR_WHITE_NITS),
                hdr_state,
            });
    }

    /// Cross-checks an existing entry (or inserts an HDR entry) using `IDXGIOutput6::GetDesc1`.
    pub(crate) fn reconcile_dxgi_output6_hdr_state(
        &mut self,
        device_name: &str,
        dxgi_hdr_state: MonitorHdrState,
    ) {
        let key = normalize_device_name(device_name);
        if key.is_empty() {
            return;
        }
        if let Some(entry) = self.monitors.get_mut(&key) {
            entry.hdr_state = reconcile_hdr_state(entry.hdr_state, Some(dxgi_hdr_state));
        } else if dxgi_hdr_state == MonitorHdrState::Hdr {
            self.monitors.insert(
                key,
                MonitorDisplayConfig {
                    sdr_white_nits: DEFAULT_SDR_WHITE_NITS,
                    hdr_state: MonitorHdrState::Hdr,
                },
            );
        }
    }

    /// Looks up the display config for `device_name` (case-insensitive).
    pub(crate) fn get(&self, device_name: &str) -> Option<MonitorDisplayConfig> {
        let key = normalize_device_name(device_name);
        self.monitors.get(&key).copied()
    }

    /// Returns the cached SDR white level in nits, falling back to `DEFAULT_SDR_WHITE_NITS`.
    pub(crate) fn sdr_white_nits(&self, device_name: &str) -> f32 {
        self.get(device_name)
            .map_or(DEFAULT_SDR_WHITE_NITS, |cfg| cfg.sdr_white_nits)
    }

    /// Returns the cached HDR state, falling back conservatively to `MonitorHdrState::Unknown`.
    pub(crate) fn hdr_state(&self, device_name: &str) -> MonitorHdrState {
        self.get(device_name)
            .map_or(MonitorHdrState::Unknown, |cfg| cfg.hdr_state)
    }
}

#[inline]
fn normalize_device_name(device_name: &str) -> String {
    device_name.to_ascii_uppercase()
}

/// Decodes `DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO.Anonymous.value` into `MonitorHdrState`.
#[inline]
pub(crate) fn decode_advanced_color_hdr_state(raw_flags: u32) -> MonitorHdrState {
    if (raw_flags & ADVANCED_COLOR_ENABLED_BIT) != 0 {
        MonitorHdrState::Hdr
    } else {
        MonitorHdrState::Sdr
    }
}

/// Merges two `MonitorHdrState` observations from DisplayConfig paths for the same device.
/// Precedence is strictly conservative: `Hdr > Unknown > Sdr`.
#[inline]
pub(crate) fn merge_display_config_hdr_state(
    existing: MonitorHdrState,
    incoming: MonitorHdrState,
) -> MonitorHdrState {
    match (existing, incoming) {
        (MonitorHdrState::Hdr, _) | (_, MonitorHdrState::Hdr) => MonitorHdrState::Hdr,
        (MonitorHdrState::Unknown, _) | (_, MonitorHdrState::Unknown) => MonitorHdrState::Unknown,
        (MonitorHdrState::Sdr, MonitorHdrState::Sdr) => MonitorHdrState::Sdr,
    }
}

/// Reconciles DisplayConfig HDR state with an optional `IDXGIOutput6::GetDesc1` color-space check.
///
/// Conservative guardrail:
/// - If either source reports `Hdr`, returns `Hdr`.
/// - Only returns `Sdr` when DisplayConfig explicitly reports `Sdr` AND `dxgi_output6` is
///   either unavailable (`None`) or agrees (`Some(Sdr)`).
/// - Any unknown/ambiguous state conservatively returns `Unknown` (routing to DXGI).
#[inline]
pub(crate) fn reconcile_hdr_state(
    display_config: MonitorHdrState,
    dxgi_output6: Option<MonitorHdrState>,
) -> MonitorHdrState {
    match (display_config, dxgi_output6) {
        (MonitorHdrState::Hdr, _) | (_, Some(MonitorHdrState::Hdr)) => MonitorHdrState::Hdr,
        (MonitorHdrState::Sdr, None | Some(MonitorHdrState::Sdr)) => MonitorHdrState::Sdr,
        _ => MonitorHdrState::Unknown,
    }
}

/// Capture routing decision for a single monitor.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum MonitorCaptureRoute {
    /// Confirmed SDR monitor: bypass DXGI/D3D11 cold init and capture directly via GDI `BitBlt`.
    GdiFastPath,
    /// HDR monitor or unknown HDR state: capture via DXGI Desktop Duplication with GDI fallback.
    DxgiWithGdiFallback,
}

/// Decides whether a monitor should take the GDI fast path or DXGI Desktop Duplication.
#[inline]
pub(crate) fn select_monitor_capture_route(
    hdr_state: MonitorHdrState,
    force_dxgi: bool,
) -> MonitorCaptureRoute {
    if force_dxgi {
        return MonitorCaptureRoute::DxgiWithGdiFallback;
    }
    match hdr_state {
        MonitorHdrState::Sdr => MonitorCaptureRoute::GdiFastPath,
        MonitorHdrState::Hdr | MonitorHdrState::Unknown => MonitorCaptureRoute::DxgiWithGdiFallback,
    }
}

/// Cached `DisplayConfigSnapshot` entry guarded by both generation number and TTL.
#[derive(Debug, Default)]
pub(crate) struct DisplayConfigCache {
    entry: Option<CachedDisplayConfigEntry>,
}

#[derive(Debug)]
struct CachedDisplayConfigEntry {
    snapshot: Arc<DisplayConfigSnapshot>,
    generation: u64,
    captured_at: Instant,
}

impl DisplayConfigCache {
    pub(crate) const fn new() -> Self {
        Self { entry: None }
    }

    /// Returns a cached snapshot if its generation matches `generation` and its age is within
    /// `ttl`; otherwise invokes `loader` and caches non-empty snapshots.
    pub(crate) fn get_or_refresh<F>(
        &mut self,
        generation: u64,
        now: Instant,
        ttl: Duration,
        loader: F,
    ) -> Arc<DisplayConfigSnapshot>
    where
        F: FnOnce() -> DisplayConfigSnapshot,
    {
        if let Some(entry) = self.entry.as_ref()
            && entry.generation == generation
            && now.saturating_duration_since(entry.captured_at) < ttl
        {
            return Arc::clone(&entry.snapshot);
        }

        let snapshot = Arc::new(loader());
        if !snapshot.is_empty() {
            self.entry = Some(CachedDisplayConfigEntry {
                snapshot: Arc::clone(&snapshot),
                generation,
                captured_at: now,
            });
        } else {
            self.entry = None;
        }
        snapshot
    }
}

/// Restores `(monitor_index, Result<T, E>)` pairs produced by concurrent worker threads into
/// exact input monitor order `0..expected_len`, returning the first error in monitor order if any
/// capture failed.
pub(crate) fn collect_ordered_results<T, E>(
    expected_len: usize,
    indexed_results: Vec<(usize, Result<T, E>)>,
    missing_error: impl Fn(usize) -> E,
) -> Result<Vec<T>, E> {
    let mut slots: Vec<Option<Result<T, E>>> = (0..expected_len).map(|_| None).collect();
    for (idx, res) in indexed_results {
        if let Some(slot) = slots.get_mut(idx) {
            *slot = Some(res);
        }
    }
    let mut ordered = Vec::with_capacity(expected_len);
    for (idx, slot) in slots.into_iter().enumerate() {
        let res = slot.unwrap_or_else(|| Err(missing_error(idx)));
        ordered.push(res?);
    }
    Ok(ordered)
}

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

    #[test]
    fn advanced_color_flag_and_reconciliation_are_strictly_conservative() {
        // Bit 1 (0x2) is advancedColorEnabled; bit 0 (advancedColorSupported) alone is still SDR.
        assert_eq!(decode_advanced_color_hdr_state(0x0), MonitorHdrState::Sdr);
        assert_eq!(decode_advanced_color_hdr_state(0x1), MonitorHdrState::Sdr);
        assert_eq!(decode_advanced_color_hdr_state(0x2), MonitorHdrState::Hdr);
        assert_eq!(decode_advanced_color_hdr_state(0x3), MonitorHdrState::Hdr);
        assert_eq!(decode_advanced_color_hdr_state(0x6), MonitorHdrState::Hdr);

        // Multi-path merge precedence: Hdr > Unknown > Sdr.
        assert_eq!(
            merge_display_config_hdr_state(MonitorHdrState::Sdr, MonitorHdrState::Sdr),
            MonitorHdrState::Sdr
        );
        assert_eq!(
            merge_display_config_hdr_state(MonitorHdrState::Sdr, MonitorHdrState::Unknown),
            MonitorHdrState::Unknown
        );
        assert_eq!(
            merge_display_config_hdr_state(MonitorHdrState::Unknown, MonitorHdrState::Sdr),
            MonitorHdrState::Unknown
        );
        assert_eq!(
            merge_display_config_hdr_state(MonitorHdrState::Sdr, MonitorHdrState::Hdr),
            MonitorHdrState::Hdr
        );
        assert_eq!(
            merge_display_config_hdr_state(MonitorHdrState::Unknown, MonitorHdrState::Hdr),
            MonitorHdrState::Hdr
        );

        // Cross-check reconciliation with IDXGIOutput6::GetDesc1 color space.
        assert_eq!(
            reconcile_hdr_state(MonitorHdrState::Sdr, None),
            MonitorHdrState::Sdr
        );
        assert_eq!(
            reconcile_hdr_state(MonitorHdrState::Sdr, Some(MonitorHdrState::Sdr)),
            MonitorHdrState::Sdr
        );
        assert_eq!(
            reconcile_hdr_state(MonitorHdrState::Sdr, Some(MonitorHdrState::Hdr)),
            MonitorHdrState::Hdr
        );
        assert_eq!(
            reconcile_hdr_state(MonitorHdrState::Sdr, Some(MonitorHdrState::Unknown)),
            MonitorHdrState::Unknown
        );
        assert_eq!(
            reconcile_hdr_state(MonitorHdrState::Hdr, Some(MonitorHdrState::Sdr)),
            MonitorHdrState::Hdr
        );
        assert_eq!(
            reconcile_hdr_state(MonitorHdrState::Unknown, Some(MonitorHdrState::Sdr)),
            MonitorHdrState::Unknown
        );
        assert_eq!(
            reconcile_hdr_state(MonitorHdrState::Unknown, Some(MonitorHdrState::Hdr)),
            MonitorHdrState::Hdr
        );
    }

    #[test]
    fn select_monitor_capture_route_routes_sdr_to_gdi_and_hdr_or_unknown_to_dxgi() {
        assert_eq!(
            select_monitor_capture_route(MonitorHdrState::Sdr, false),
            MonitorCaptureRoute::GdiFastPath
        );
        assert_eq!(
            select_monitor_capture_route(MonitorHdrState::Hdr, false),
            MonitorCaptureRoute::DxgiWithGdiFallback
        );
        assert_eq!(
            select_monitor_capture_route(MonitorHdrState::Unknown, false),
            MonitorCaptureRoute::DxgiWithGdiFallback
        );
        // Forced DXGI overrides SDR fast path.
        assert_eq!(
            select_monitor_capture_route(MonitorHdrState::Sdr, true),
            MonitorCaptureRoute::DxgiWithGdiFallback
        );
    }

    #[test]
    fn display_config_snapshot_lookup_is_case_insensitive_and_defaults_safely() {
        let mut snap = DisplayConfigSnapshot::new();
        assert!(snap.is_empty());

        // Empty device names are ignored.
        snap.record_display_config_path("", Some(240.0), MonitorHdrState::Sdr);
        assert!(snap.is_empty());

        // Record SDR monitor even when SDR white level query returned None.
        snap.record_display_config_path(r"\\.\DISPLAY1", None, MonitorHdrState::Sdr);
        assert_eq!(snap.hdr_state(r"\\.\display1"), MonitorHdrState::Sdr);
        assert_eq!(snap.sdr_white_nits(r"\\.\display1"), DEFAULT_SDR_WHITE_NITS);

        // Record HDR monitor with custom white level.
        snap.record_display_config_path(r"\\.\DISPLAY2", Some(320.0), MonitorHdrState::Hdr);
        assert_eq!(snap.hdr_state(r"\\.\DISPLAY2"), MonitorHdrState::Hdr);
        assert_eq!(snap.sdr_white_nits(r"\\.\display2"), 320.0);

        // Cross-check upgrading an SDR monitor to HDR when DXGIOutput6 reports HDR.
        snap.reconcile_dxgi_output6_hdr_state(r"\\.\display1", MonitorHdrState::Hdr);
        assert_eq!(snap.hdr_state(r"\\.\DISPLAY1"), MonitorHdrState::Hdr);

        // DXGIOutput6 reporting HDR for a monitor missing from DisplayConfig inserts it as HDR.
        snap.reconcile_dxgi_output6_hdr_state(r"\\.\DISPLAY3", MonitorHdrState::Hdr);
        assert_eq!(snap.hdr_state(r"\\.\DISPLAY3"), MonitorHdrState::Hdr);
        assert_eq!(snap.sdr_white_nits(r"\\.\DISPLAY3"), DEFAULT_SDR_WHITE_NITS);

        // Unknown monitor defaults conservatively to Unknown + DEFAULT_SDR_WHITE_NITS.
        assert_eq!(snap.hdr_state(r"\\.\DISPLAY9"), MonitorHdrState::Unknown);
        assert_eq!(snap.sdr_white_nits(r"\\.\DISPLAY9"), DEFAULT_SDR_WHITE_NITS);
    }

    #[test]
    fn display_config_cache_reuses_within_ttl_and_refreshes_on_invalidation_or_expiry() {
        let mut cache = DisplayConfigCache::new();
        let base = Instant::now();
        let ttl = Duration::from_secs(30);
        let mut loads = 0usize;

        let make_snap = |hdr: MonitorHdrState, nits: f32| {
            let mut s = DisplayConfigSnapshot::new();
            s.record_display_config_path(r"\\.\DISPLAY1", Some(nits), hdr);
            s
        };

        // Cold load populates cache.
        let g0 = current_display_config_generation();
        let snap1 = cache.get_or_refresh(g0, base, ttl, || {
            loads += 1;
            make_snap(MonitorHdrState::Sdr, 200.0)
        });
        assert_eq!(loads, 1);
        assert_eq!(snap1.hdr_state(r"\\.\DISPLAY1"), MonitorHdrState::Sdr);

        // Repeated access with same generation & within TTL reuses the exact Arc.
        let snap2 = cache.get_or_refresh(g0, base + Duration::from_secs(5), ttl, || {
            loads += 1;
            make_snap(MonitorHdrState::Hdr, 400.0)
        });
        assert_eq!(loads, 1);
        assert!(Arc::ptr_eq(&snap1, &snap2));

        // Process-wide invalidation (WM_DISPLAYCHANGE) bumps generation and forces refresh.
        crate::invalidate_display_config_cache();
        let g1 = current_display_config_generation();
        assert!(g1 > g0);
        let snap3 = cache.get_or_refresh(g1, base + Duration::from_secs(6), ttl, || {
            loads += 1;
            make_snap(MonitorHdrState::Hdr, 300.0)
        });
        assert_eq!(loads, 2);
        assert_eq!(snap3.hdr_state(r"\\.\DISPLAY1"), MonitorHdrState::Hdr);
        assert_eq!(snap3.sdr_white_nits(r"\\.\DISPLAY1"), 300.0);

        // TTL expiry also triggers a refresh even without a generation bump.
        let snap4 = cache.get_or_refresh(g1, base + Duration::from_secs(40), ttl, || {
            loads += 1;
            make_snap(MonitorHdrState::Sdr, 240.0)
        });
        assert_eq!(loads, 3);
        assert_eq!(snap4.hdr_state(r"\\.\DISPLAY1"), MonitorHdrState::Sdr);
        assert_eq!(snap4.sdr_white_nits(r"\\.\DISPLAY1"), 240.0);

        // Empty snapshot (e.g. failed QueryDisplayConfig) is not cached so next call retries.
        let empty = cache.get_or_refresh(g1 + 1, base + Duration::from_secs(41), ttl, || {
            loads += 1;
            DisplayConfigSnapshot::new()
        });
        assert!(empty.is_empty());
        assert_eq!(loads, 4);
        let recovered = cache.get_or_refresh(g1 + 1, base + Duration::from_secs(42), ttl, || {
            loads += 1;
            make_snap(MonitorHdrState::Sdr, 200.0)
        });
        assert_eq!(loads, 5);
        assert_eq!(recovered.hdr_state(r"\\.\DISPLAY1"), MonitorHdrState::Sdr);
    }

    #[test]
    fn collect_ordered_results_restores_monitor_order_from_parallel_completion() {
        use std::thread;

        type MonitorSpec = (RectI32, u32, bool);
        let monitor_specs: [MonitorSpec; 3] = [
            (RectI32::new(0, 0, 3840, 2160), 144u32, true), // slow HDR primary
            (RectI32::new(3840, 0, 1920, 1080), 96u32, false), // fast SDR secondary
            (RectI32::new(-1920, 0, 1920, 1080), 120u32, false), // fast SDR tertiary
        ];

        let indexed: Vec<(usize, Result<MonitorSpec, CaptureError>)> = thread::scope(|scope| {
            let mut handles = Vec::new();
            for (idx, &(bounds, dpi, is_hdr)) in monitor_specs.iter().enumerate() {
                handles.push(scope.spawn(move || {
                    if is_hdr {
                        thread::sleep(Duration::from_millis(15));
                    }
                    (idx, Ok((bounds, dpi, is_hdr)))
                }));
            }
            handles
                .into_iter()
                .map(|h| h.join().expect("worker thread"))
                .collect()
        });

        // Reverse order before passing to collect_ordered_results to prove ordering is independent
        // of completion / vector order.
        let reversed: Vec<_> = indexed.into_iter().rev().collect();
        let ordered = collect_ordered_results(monitor_specs.len(), reversed, |idx| {
            CaptureError::Backend(format!("missing {idx}"))
        })
        .expect("all monitors succeeded");

        assert_eq!(ordered.len(), 3);
        for (actual, expected) in ordered.iter().zip(monitor_specs.iter()) {
            assert_eq!(actual, expected);
        }

        // Propagates the first error in monitor index order.
        let with_err: Vec<(usize, Result<u32, CaptureError>)> = vec![
            (2, Err(CaptureError::Backend("mon 2 failed".into()))),
            (0, Ok(10)),
            (1, Err(CaptureError::Backend("mon 1 failed".into()))),
        ];
        let err = collect_ordered_results(3, with_err, |idx| {
            CaptureError::Backend(format!("missing {idx}"))
        })
        .expect_err("must return error");
        assert!(err.to_string().contains("mon 1 failed"));

        // Missing slot yields the missing_error callback.
        let missing: Vec<(usize, Result<u32, CaptureError>)> = vec![(0, Ok(10))];
        let err = collect_ordered_results(2, missing, |idx| {
            CaptureError::Backend(format!("missing monitor {idx}"))
        })
        .expect_err("missing slot must error");
        assert!(err.to_string().contains("missing monitor 1"));
    }
}
