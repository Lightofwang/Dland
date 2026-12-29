//! Cross-platform region-box clamping and stateful session-reuse driver for
//! scrolling DXGI capture with automatic GDI fallback.
//!
//! Keeping the box-clamping math and session state machine outside `#[cfg(windows)]`
//! allows full unit-test and benchmark coverage on both Linux and Windows while
//! `dxgi::DxgiRegionCapturer` drives the exact same logic over real Win32/DXGI APIs.

#![cfg_attr(not(windows), allow(dead_code))]

use dland_core::annotation::RectI32;

use crate::CaptureError;

/// Monitor-local source rectangle for `ID3D11DeviceContext::CopySubresourceRegion`,
/// guaranteed to satisfy `left < right <= tex_width` and `top < bottom <= tex_height`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RegionCopyBox {
    pub left: u32,
    pub top: u32,
    pub right: u32,
    pub bottom: u32,
}

impl RegionCopyBox {
    #[inline]
    pub fn width(self) -> u32 {
        self.right.saturating_sub(self.left)
    }

    #[inline]
    pub fn height(self) -> u32 {
        self.bottom.saturating_sub(self.top)
    }
}

/// Returns `true` when `region` has positive dimensions and lies completely inside
/// `monitor_bounds` in virtual-screen coordinates.
pub fn is_region_contained_in_monitor(monitor_bounds: RectI32, region: RectI32) -> bool {
    if region.width <= 0
        || region.height <= 0
        || monitor_bounds.width <= 0
        || monitor_bounds.height <= 0
    {
        return false;
    }
    let mon_right = i64::from(monitor_bounds.x) + i64::from(monitor_bounds.width);
    let mon_bottom = i64::from(monitor_bounds.y) + i64::from(monitor_bounds.height);
    let reg_right = i64::from(region.x) + i64::from(region.width);
    let reg_bottom = i64::from(region.y) + i64::from(region.height);

    i64::from(region.x) >= i64::from(monitor_bounds.x)
        && i64::from(region.y) >= i64::from(monitor_bounds.y)
        && reg_right <= mon_right
        && reg_bottom <= mon_bottom
}

/// Computes the monitor-local `RegionCopyBox` for `region` strictly clamped within
/// `[0, tex_width] × [0, tex_height]` so `CopySubresourceRegion` never reads outside
/// valid desktop texture coordinates.
///
/// Returns `None` if either rectangle has non-positive dimensions, the texture is
/// empty, or the clamped box has zero area.
pub fn compute_clamped_region_box(
    monitor_bounds: RectI32,
    region: RectI32,
    tex_width: u32,
    tex_height: u32,
) -> Option<RegionCopyBox> {
    if region.width <= 0
        || region.height <= 0
        || monitor_bounds.width <= 0
        || monitor_bounds.height <= 0
        || tex_width == 0
        || tex_height == 0
    {
        return None;
    }

    let raw_left = i64::from(region.x) - i64::from(monitor_bounds.x);
    let raw_top = i64::from(region.y) - i64::from(monitor_bounds.y);
    let raw_right = raw_left + i64::from(region.width);
    let raw_bottom = raw_top + i64::from(region.height);

    let max_x = i64::from(tex_width);
    let max_y = i64::from(tex_height);

    let left = raw_left.clamp(0, max_x) as u32;
    let top = raw_top.clamp(0, max_y) as u32;
    let right = raw_right.clamp(0, max_x) as u32;
    let bottom = raw_bottom.clamp(0, max_y) as u32;

    if right <= left || bottom <= top {
        return None;
    }

    Some(RegionCopyBox {
        left,
        top,
        right,
        bottom,
    })
}

/// Single captured region frame in tightly packed BGRA8 pixels.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RegionFrame {
    pub width: u32,
    pub height: u32,
    pub bgra: Vec<u8>,
    pub was_hdr_tonemapped: bool,
}

/// Outcome of a single DXGI region acquisition attempt.
#[derive(Debug)]
pub enum AcquireOutcome {
    /// A new presented desktop frame was copied and converted into `RegionFrame`.
    Frame(RegionFrame),
    /// `DXGI_ERROR_WAIT_TIMEOUT` (or cursor-only update with no desktop repaint).
    Timeout,
    /// `DXGI_ERROR_ACCESS_LOST` — caller should rebuild duplication once or fall back to GDI.
    AccessLost,
    /// Rotated output, unsupported surface format, dimension mismatch, or other fatal DXGI error.
    FallbackToGdi,
}

/// Platform operations backing `RegionCaptureSession`.
pub trait RegionCaptureOps {
    /// Opens DXGI factory, locates target output, creates D3D11 device/context and
    /// `IDXGIOutputDuplication`, and computes the monitor-local copy box once.
    /// Returns `true` if a DXGI session is active, `false` to fall back to GDI.
    fn init_session(&mut self) -> bool;

    /// Releases all active DXGI/D3D11 session resources (duplication, staging texture, device).
    fn reset_session(&mut self);

    /// Acquires the next frame, copies only the clamped region into the reused staging
    /// texture, and converts it to BGRA8. `is_initial` is `true` right after session
    /// creation/rebuild so cursor-only initial frames can be drained.
    fn acquire_frame(&mut self, is_initial: bool) -> AcquireOutcome;

    /// Captures the target region via GDI `BitBlt`.
    fn capture_gdi(&mut self) -> Result<RegionFrame, CaptureError>;
}

/// Stateful scrolling region capture controller shared by `dxgi::DxgiRegionCapturer`
/// and cross-platform regression tests.
pub struct RegionCaptureSession<O: RegionCaptureOps> {
    ops: O,
    session_active: bool,
    rebuilt_once: bool,
    force_gdi: bool,
    last_frame: Option<RegionFrame>,
}

impl<O: RegionCaptureOps> RegionCaptureSession<O> {
    /// Creates a new session and attempts to initialize DXGI once up front.
    pub fn new(mut ops: O) -> Self {
        let session_active = ops.init_session();
        Self {
            ops,
            session_active,
            rebuilt_once: false,
            force_gdi: !session_active,
            last_frame: None,
        }
    }

    #[cfg(test)]
    pub fn ops(&self) -> &O {
        &self.ops
    }

    /// Captures one scroll step, reusing the active DXGI session and staging texture.
    pub fn capture_step(&mut self) -> Result<RegionFrame, CaptureError> {
        if self.force_gdi || !self.session_active {
            return self.capture_via_gdi();
        }

        let is_initial = self.last_frame.is_none();
        match self.ops.acquire_frame(is_initial) {
            AcquireOutcome::Frame(frame) => {
                self.last_frame = Some(frame.clone());
                Ok(frame)
            }
            AcquireOutcome::Timeout => {
                if let Some(prev) = &self.last_frame {
                    // Desktop did not repaint after scrolling (e.g. bottom of page reached);
                    // return the cached previous frame so ScrollStitcher detects EndReached.
                    Ok(prev.clone())
                } else {
                    self.switch_to_gdi_and_capture()
                }
            }
            AcquireOutcome::AccessLost => self.handle_access_lost(),
            AcquireOutcome::FallbackToGdi => self.switch_to_gdi_and_capture(),
        }
    }

    fn handle_access_lost(&mut self) -> Result<RegionFrame, CaptureError> {
        self.ops.reset_session();
        self.session_active = false;

        if !self.rebuilt_once {
            self.rebuilt_once = true;
            if self.ops.init_session() {
                self.session_active = true;
                match self.ops.acquire_frame(true) {
                    AcquireOutcome::Frame(frame) => {
                        self.last_frame = Some(frame.clone());
                        return Ok(frame);
                    }
                    AcquireOutcome::Timeout => {
                        if let Some(prev) = &self.last_frame {
                            return Ok(prev.clone());
                        }
                    }
                    AcquireOutcome::AccessLost | AcquireOutcome::FallbackToGdi => {}
                }
            }
        }

        self.switch_to_gdi_and_capture()
    }

    fn switch_to_gdi_and_capture(&mut self) -> Result<RegionFrame, CaptureError> {
        self.ops.reset_session();
        self.session_active = false;
        self.force_gdi = true;
        self.capture_via_gdi()
    }

    fn capture_via_gdi(&mut self) -> Result<RegionFrame, CaptureError> {
        let frame = self.ops.capture_gdi()?;
        self.last_frame = Some(frame.clone());
        Ok(frame)
    }
}

impl<O: RegionCaptureOps> Drop for RegionCaptureSession<O> {
    fn drop(&mut self) {
        if self.session_active {
            self.ops.reset_session();
            self.session_active = false;
        }
    }
}

#[cfg(test)]
mod tests {
    use std::collections::VecDeque;
    use std::time::Instant;

    use super::*;
    use crate::scrolling::{MAX_SCROLL_FRAMES, ScrollStitcher, StitchOutcome};
    use crate::tonemap_fp16_buffer_to_bgra;

    #[test]
    fn region_box_clamping_handles_normal_negative_origin_and_out_of_bounds() {
        // 1. Standard primary monitor (0, 0, 1920, 1080) with contained region.
        let primary = RectI32::new(0, 0, 1920, 1080);
        let reg = RectI32::new(200, 150, 640, 480);
        assert!(is_region_contained_in_monitor(primary, reg));
        assert_eq!(
            compute_clamped_region_box(primary, reg, 1920, 1080),
            Some(RegionCopyBox {
                left: 200,
                top: 150,
                right: 840,
                bottom: 630,
            })
        );

        // 2. Left secondary monitor with negative virtual origin (-1920, -200, 1920, 1080).
        let left_mon = RectI32::new(-1920, -200, 1920, 1080);
        let left_reg = RectI32::new(-1500, -50, 500, 400);
        assert!(is_region_contained_in_monitor(left_mon, left_reg));
        let left_box = compute_clamped_region_box(left_mon, left_reg, 1920, 1080).unwrap();
        assert_eq!(
            left_box,
            RegionCopyBox {
                left: 420,
                top: 150,
                right: 920,
                bottom: 550,
            }
        );
        assert_eq!(left_box.width(), 500);
        assert_eq!(left_box.height(), 400);

        // 3. Partially out-of-bounds region is strictly clamped to texture bounds.
        let straddle = RectI32::new(-100, 900, 400, 300);
        assert!(!is_region_contained_in_monitor(primary, straddle));
        let clamped = compute_clamped_region_box(primary, straddle, 1920, 1080).unwrap();
        assert_eq!(
            clamped,
            RegionCopyBox {
                left: 0,
                top: 900,
                right: 300,
                bottom: 1080,
            }
        );
        assert!(clamped.right <= 1920 && clamped.bottom <= 1080);

        // 4. Desktop texture smaller than monitor_bounds (e.g. dynamic resolution drop).
        let shrunk = compute_clamped_region_box(primary, reg, 500, 400).unwrap();
        assert_eq!(
            shrunk,
            RegionCopyBox {
                left: 200,
                top: 150,
                right: 500,
                bottom: 400,
            }
        );

        // 5. Completely off-monitor or degenerate dimensions return None.
        assert_eq!(
            compute_clamped_region_box(primary, RectI32::new(2500, 0, 100, 100), 1920, 1080),
            None
        );
        assert_eq!(
            compute_clamped_region_box(primary, RectI32::new(100, 100, 0, 100), 1920, 1080),
            None
        );
        assert_eq!(
            compute_clamped_region_box(primary, RectI32::new(100, 100, 100, -5), 1920, 1080),
            None
        );
        assert_eq!(compute_clamped_region_box(primary, reg, 0, 1080), None);
    }

    /// Synthesizes a scrollable BGRA8 viewport with unique non-repeating rows.
    fn make_synthetic_frame(w: u32, h: u32, scroll_y: usize) -> Vec<u8> {
        let wu = w as usize;
        let hu = h as usize;
        let mut buf = vec![0u8; wu * hu * 4];
        for y in 0..hu {
            let doc_y = y + scroll_y;
            for x in 0..wu {
                let off = (y * wu + x) * 4;
                buf[off] = ((doc_y * 13 + x) % 251) as u8;
                buf[off + 1] = ((doc_y * 31 + (doc_y / 7) * 53) % 251) as u8;
                buf[off + 2] = ((doc_y * 17 + x * 3) % 251) as u8;
                buf[off + 3] = 255;
            }
        }
        buf
    }

    struct MockDxgiOps {
        init_results: VecDeque<bool>,
        acquire_outcomes: VecDeque<AcquireOutcome>,
        init_calls: usize,
        reset_calls: usize,
        acquire_calls: usize,
        gdi_calls: usize,
        staging_allocs: usize,
        has_staging: bool,
        gdi_frame: RegionFrame,
    }

    impl MockDxgiOps {
        fn new(w: u32, h: u32) -> Self {
            Self {
                init_results: VecDeque::from([true]),
                acquire_outcomes: VecDeque::new(),
                init_calls: 0,
                reset_calls: 0,
                acquire_calls: 0,
                gdi_calls: 0,
                staging_allocs: 0,
                has_staging: false,
                gdi_frame: RegionFrame {
                    width: w,
                    height: h,
                    bgra: vec![77u8; (w * h * 4) as usize],
                    was_hdr_tonemapped: false,
                },
            }
        }
    }

    impl RegionCaptureOps for MockDxgiOps {
        fn init_session(&mut self) -> bool {
            self.init_calls += 1;
            self.has_staging = false;
            self.init_results.pop_front().unwrap_or(false)
        }

        fn reset_session(&mut self) {
            self.reset_calls += 1;
            self.has_staging = false;
        }

        fn acquire_frame(&mut self, _is_initial: bool) -> AcquireOutcome {
            self.acquire_calls += 1;
            match self
                .acquire_outcomes
                .pop_front()
                .unwrap_or(AcquireOutcome::Timeout)
            {
                AcquireOutcome::Frame(f) => {
                    if !self.has_staging {
                        self.has_staging = true;
                        self.staging_allocs += 1;
                    }
                    AcquireOutcome::Frame(f)
                }
                other => other,
            }
        }

        fn capture_gdi(&mut self) -> Result<RegionFrame, CaptureError> {
            self.gdi_calls += 1;
            Ok(self.gdi_frame.clone())
        }
    }

    #[test]
    fn single_session_reused_across_40_scroll_steps_and_timeout_triggers_end_reached() {
        let w = 120u32;
        let h = 160u32;
        let mut ops = MockDxgiOps::new(w, h);

        // Initial frame + 39 scrolled frames + 2 timeout frames at bottom of page.
        for step in 0..MAX_SCROLL_FRAMES {
            ops.acquire_outcomes
                .push_back(AcquireOutcome::Frame(RegionFrame {
                    width: w,
                    height: h,
                    bgra: make_synthetic_frame(w, h, step * 40),
                    was_hdr_tonemapped: true,
                }));
        }
        ops.acquire_outcomes.push_back(AcquireOutcome::Timeout);
        ops.acquire_outcomes.push_back(AcquireOutcome::Timeout);

        let mut session = RegionCaptureSession::new(ops);
        let first = session.capture_step().unwrap();
        assert!(first.was_hdr_tonemapped);
        let mut stitcher = ScrollStitcher::new(first.width, first.height, first.bgra).unwrap();

        let mut end_count = 0usize;
        for _ in 0..MAX_SCROLL_FRAMES + 1 {
            let next = session.capture_step().unwrap();
            assert!(next.was_hdr_tonemapped);
            match stitcher.push_frame(&next.bgra) {
                StitchOutcome::Appended { .. } => end_count = 0,
                StitchOutcome::EndReached => {
                    end_count += 1;
                    if end_count >= 2 {
                        break;
                    }
                }
                other => panic!("unexpected stitch outcome: {other:?}"),
            }
        }

        assert_eq!(end_count, 2);
        assert_eq!(stitcher.frames_merged(), MAX_SCROLL_FRAMES);
        assert_eq!(
            session.ops().init_calls,
            1,
            "DXGI must initialize only once"
        );
        assert_eq!(
            session.ops().staging_allocs,
            1,
            "staging texture must be allocated lazily once and reused"
        );
        assert_eq!(session.ops().gdi_calls, 0);
    }

    #[test]
    fn access_lost_rebuilds_once_then_falls_back_to_gdi_on_repeat_loss() {
        let w = 64u32;
        let h = 64u32;
        let mut ops = MockDxgiOps::new(w, h);
        ops.init_results = VecDeque::from([true, true]);
        ops.acquire_outcomes = VecDeque::from([
            AcquireOutcome::Frame(RegionFrame {
                width: w,
                height: h,
                bgra: make_synthetic_frame(w, h, 0),
                was_hdr_tonemapped: false,
            }),
            // First AccessLost triggers one rebuild + retry -> recovers on DXGI.
            AcquireOutcome::AccessLost,
            AcquireOutcome::Frame(RegionFrame {
                width: w,
                height: h,
                bgra: make_synthetic_frame(w, h, 20),
                was_hdr_tonemapped: false,
            }),
            // Second AccessLost must not rebuild again -> falls back to GDI permanently.
            AcquireOutcome::AccessLost,
        ]);

        let mut session = RegionCaptureSession::new(ops);
        assert_eq!(session.ops().init_calls, 1);

        let f0 = session.capture_step().unwrap();
        assert_eq!(f0.bgra, make_synthetic_frame(w, h, 0));

        let f1 = session.capture_step().unwrap();
        assert_eq!(f1.bgra, make_synthetic_frame(w, h, 20));
        assert_eq!(session.ops().init_calls, 2);
        assert_eq!(session.ops().reset_calls, 1);
        assert_eq!(session.ops().gdi_calls, 0);

        let f2 = session.capture_step().unwrap();
        assert_eq!(f2.bgra, vec![77u8; (w * h * 4) as usize]);
        assert_eq!(session.ops().init_calls, 2);
        assert_eq!(session.ops().gdi_calls, 1);

        // Subsequent steps remain on GDI without retrying DXGI.
        let _f3 = session.capture_step().unwrap();
        assert_eq!(session.ops().init_calls, 2);
        assert_eq!(session.ops().gdi_calls, 2);
    }

    #[test]
    fn rotated_or_unsupported_output_falls_back_cleanly_to_gdi() {
        // Case 1: Rotated monitor / RDP fails init_session immediately.
        let mut ops_init_fail = MockDxgiOps::new(48, 48);
        ops_init_fail.init_results = VecDeque::from([false]);
        let mut s1 = RegionCaptureSession::new(ops_init_fail);
        let f = s1.capture_step().unwrap();
        assert_eq!(f.bgra, vec![77u8; 48 * 48 * 4]);
        assert!(!f.was_hdr_tonemapped);
        assert_eq!(s1.ops().init_calls, 1);
        assert_eq!(s1.ops().acquire_calls, 0);
        assert_eq!(s1.ops().gdi_calls, 1);

        // Case 2: Unsupported DXGI format mid-session falls back to GDI.
        let mut ops_fmt = MockDxgiOps::new(48, 48);
        ops_fmt.acquire_outcomes = VecDeque::from([AcquireOutcome::FallbackToGdi]);
        let mut s2 = RegionCaptureSession::new(ops_fmt);
        let f2 = s2.capture_step().unwrap();
        assert_eq!(f2.bgra, vec![77u8; 48 * 48 * 4]);
        assert_eq!(s2.ops().reset_calls, 1);
        assert_eq!(s2.ops().gdi_calls, 1);
    }

    #[test]
    fn hdr_fp16_region_copy_matches_full_monitor_crop_pixel_for_pixel_for_sdr_content() {
        // Verify that copying only the region from an FP16 surface and tonemapping produces
        // identical pixels and was_hdr_tonemapped=true for SDR-range scRGB content.
        let mon_w = 256u32;
        let mon_h = 256u32;
        let reg = RectI32::new(40, 32, 96, 80);
        let copy_box = compute_clamped_region_box(
            RectI32::new(0, 0, mon_w as i32, mon_h as i32),
            reg,
            mon_w,
            mon_h,
        )
        .unwrap();

        let full_pitch = (mon_w as usize) * 8;
        let mut full_fp16 = vec![0u8; (mon_h as usize) * full_pitch];
        // Populate with SDR-range scRGB values (<= 2.5 = 200 nits) so peak_sdr_ratio == 1.0.
        let palette: [u16; 4] = [0x0000, 0x3800, 0x3C00, 0x4100]; // 0.0, 0.5, 1.0, 2.5
        for y in 0..mon_h as usize {
            for x in 0..mon_w as usize {
                let off = y * full_pitch + x * 8;
                let r = palette[(x + y) % 4];
                let g = palette[(x * 3 + y) % 4];
                let b = palette[(x + y * 5) % 4];
                full_fp16[off..off + 2].copy_from_slice(&r.to_le_bytes());
                full_fp16[off + 2..off + 4].copy_from_slice(&g.to_le_bytes());
                full_fp16[off + 4..off + 6].copy_from_slice(&b.to_le_bytes());
                full_fp16[off + 6..off + 8].copy_from_slice(&0x3C00u16.to_le_bytes());
            }
        }

        // Baseline: full-monitor tonemap then crop.
        let full_bgra = tonemap_fp16_buffer_to_bgra(&full_fp16, mon_w, mon_h, full_pitch, 200.0);
        let full_frame = crate::CapturedFrame {
            bounds_px: RectI32::new(0, 0, mon_w as i32, mon_h as i32),
            dpi_x: 96,
            dpi_y: 96,
            bgra: full_bgra,
            was_hdr_tonemapped: true,
        };
        let baseline_cropped = full_frame.crop(reg).unwrap();

        // Post-fix: CopySubresourceRegion into region-sized staging buffer, then tonemap.
        let reg_w = copy_box.width() as usize;
        let reg_h = copy_box.height() as usize;
        let reg_pitch = reg_w * 8;
        let mut reg_fp16 = vec![0u8; reg_h * reg_pitch];
        for row in 0..reg_h {
            let src_off = (copy_box.top as usize + row) * full_pitch + (copy_box.left as usize) * 8;
            let dst_off = row * reg_pitch;
            reg_fp16[dst_off..dst_off + reg_pitch]
                .copy_from_slice(&full_fp16[src_off..src_off + reg_pitch]);
        }
        let region_bgra = tonemap_fp16_buffer_to_bgra(
            &reg_fp16,
            copy_box.width(),
            copy_box.height(),
            reg_pitch,
            200.0,
        );

        assert_eq!(region_bgra, baseline_cropped.bgra);
        assert!(baseline_cropped.was_hdr_tonemapped);
    }

    #[test]
    fn benchmark_baseline_full_monitor_vs_reused_region_readback() {
        // Instrumented comparison of pixel-transfer & conversion work on 10-step and 40-step
        // scroll sessions for a 2560x1440 monitor with a 600x800 selected region.
        let mon_w = 2560usize;
        let mon_h = 1440usize;
        let reg = RectI32::new(400, 200, 600, 800);
        let copy_box = compute_clamped_region_box(
            RectI32::new(0, 0, mon_w as i32, mon_h as i32),
            reg,
            mon_w as u32,
            mon_h as u32,
        )
        .unwrap();
        let reg_w = copy_box.width() as usize;
        let reg_h = copy_box.height() as usize;

        let desktop_surface = vec![0x7Fu8; mon_w * mon_h * 4];

        for &steps in &[10usize, 40usize] {
            // Baseline: per-step full-monitor staging allocation + CopyResource + BGRA convert + crop.
            let t0 = Instant::now();
            let mut baseline_pixels_read = 0usize;
            for _ in 0..steps {
                let mut full_staging = vec![0u8; mon_w * mon_h * 4];
                full_staging.copy_from_slice(&desktop_surface);
                for px in full_staging.as_chunks_mut::<4>().0 {
                    px[3] = 255;
                }
                baseline_pixels_read += mon_w * mon_h;
                let frame = crate::CapturedFrame {
                    bounds_px: RectI32::new(0, 0, mon_w as i32, mon_h as i32),
                    dpi_x: 96,
                    dpi_y: 96,
                    bgra: full_staging,
                    was_hdr_tonemapped: false,
                };
                let cropped = frame.crop(reg).unwrap();
                std::hint::black_box(cropped.bgra[0]);
            }
            let baseline_elapsed = t0.elapsed();

            // Post-fix: single region-sized staging buffer + CopySubresourceRegion + BGRA convert.
            let t1 = Instant::now();
            let mut region_staging = vec![0u8; reg_w * reg_h * 4];
            let mut region_pixels_read = 0usize;
            let src_stride = mon_w * 4;
            let dst_stride = reg_w * 4;
            for _ in 0..steps {
                for row in 0..reg_h {
                    let src_off =
                        (copy_box.top as usize + row) * src_stride + (copy_box.left as usize) * 4;
                    let dst_off = row * dst_stride;
                    region_staging[dst_off..dst_off + dst_stride]
                        .copy_from_slice(&desktop_surface[src_off..src_off + dst_stride]);
                }
                let mut out = region_staging.clone();
                for px in out.as_chunks_mut::<4>().0 {
                    px[3] = 255;
                }
                region_pixels_read += reg_w * reg_h;
                std::hint::black_box(out[0]);
            }
            let optimized_elapsed = t1.elapsed();

            assert_eq!(baseline_pixels_read, steps * mon_w * mon_h);
            assert_eq!(region_pixels_read, steps * reg_w * reg_h);
            assert!(
                region_pixels_read < baseline_pixels_read / 5,
                "region readback must transfer far fewer pixels than full monitor"
            );
            assert!(
                optimized_elapsed < baseline_elapsed,
                "expected region readback ({optimized_elapsed:?}) to beat full-monitor baseline ({baseline_elapsed:?}) over {steps} steps"
            );
            eprintln!(
                "[scroll-capture bench {steps} steps] baseline={:.2}ms ({:.2}ms/step, {} px/step) -> optimized={:.2}ms ({:.2}ms/step, {} px/step, {:.1}x faster)",
                baseline_elapsed.as_secs_f64() * 1000.0,
                baseline_elapsed.as_secs_f64() * 1000.0 / steps as f64,
                mon_w * mon_h,
                optimized_elapsed.as_secs_f64() * 1000.0,
                optimized_elapsed.as_secs_f64() * 1000.0 / steps as f64,
                reg_w * reg_h,
                baseline_elapsed.as_secs_f64() / optimized_elapsed.as_secs_f64().max(1e-9),
            );
        }
    }
}
