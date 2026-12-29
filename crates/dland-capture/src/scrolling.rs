//! Automated & manual scrolling long-screenshot stitcher.
//!
//! Pure cross-platform vertical strip alignment (`ScrollStitcher`) excludes scrollbar margins,
//! detects sticky top/bottom headers so fixed navbars are never duplicated, stops cleanly on
//! bottom-of-page duplicate frames, and caps total height at `MAX_STITCH_HEIGHT`.

/// Hard cap on stitched long-screenshot height (pixels) to bound memory & WIC export time.
pub const MAX_STITCH_HEIGHT: u32 = 16_384;
/// Maximum number of wheel-scroll steps captured in one automatic session.
pub const MAX_SCROLL_FRAMES: usize = 40;

const LEFT_MARGIN_PX: usize = 6;
const SCROLLBAR_RIGHT_MARGIN_PX: usize = 20;
const DUPLICATE_MAD_THRESHOLD: f32 = 1.8;
const STICKY_ROW_MAD_THRESHOLD: f32 = 2.0;
const MATCH_MAD_THRESHOLD: f32 = 11.0;
const SIG_BUCKETS: usize = 8;
const SIG_PRUNE_MARGIN: f32 = 1e-2;
const REGION_MAD_EPSILON: f32 = 1e-3;

type RowSignature = [[u32; 3]; SIG_BUCKETS];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StitchOutcome {
    Appended { added_rows: u32, total_height: u32 },
    EndReached,
    HeightLimitReached,
    NoOverlap,
}

/// Stateful vertical scrolling image stitcher operating on 32-bit BGRA8 frames.
#[derive(Debug, Clone)]
pub struct ScrollStitcher {
    width: u32,
    frame_height: u32,
    stitched: Vec<u8>,
    stitched_height: u32,
    prev_frame: Vec<u8>,
    sticky_footer_rows: usize,
    frames_merged: usize,
}

impl ScrollStitcher {
    /// Initializes a stitcher with the first captured BGRA8 frame (`width × height`).
    pub fn new(width: u32, height: u32, first_frame: Vec<u8>) -> Option<Self> {
        let expected = (width as usize)
            .checked_mul(height as usize)
            .and_then(|n| n.checked_mul(4))?;
        if width < 16 || height < 24 || first_frame.len() < expected {
            return None;
        }
        let mut frame = first_frame;
        frame.truncate(expected);
        Some(Self {
            width,
            frame_height: height,
            stitched: frame.clone(),
            stitched_height: height,
            prev_frame: frame,
            sticky_footer_rows: 0,
            frames_merged: 1,
        })
    }

    pub fn width(&self) -> u32 {
        self.width
    }

    pub fn height(&self) -> u32 {
        self.stitched_height
    }

    pub fn frames_merged(&self) -> usize {
        self.frames_merged
    }

    /// Consumes the stitcher and returns `(width, height, bgra_bytes)`.
    pub fn finish(self) -> (u32, u32, Vec<u8>) {
        (self.width, self.stitched_height, self.stitched)
    }

    /// Aligns and appends the next downward-scrolled BGRA8 frame of identical dimensions.
    pub fn push_frame(&mut self, next_frame: &[u8]) -> StitchOutcome {
        let w = self.width as usize;
        let h = self.frame_height as usize;
        let row_bytes = w * 4;
        let expected = row_bytes * h;
        if next_frame.len() < expected {
            return StitchOutcome::NoOverlap;
        }
        if self.stitched_height >= MAX_STITCH_HEIGHT {
            return StitchOutcome::HeightLimitReached;
        }

        let (x_start, x_end) = inner_x_range(w);
        let x_step = if (x_end - x_start) > 200 { 2 } else { 1 };

        // 1. Detect duplicate frame (bottom of scrollable page reached).
        let whole_mad = region_mad(
            &self.prev_frame,
            next_frame,
            w,
            0,
            0,
            h,
            x_start,
            x_end,
            x_step,
            DUPLICATE_MAD_THRESHOLD,
        );
        if whole_mad < DUPLICATE_MAD_THRESHOLD {
            return StitchOutcome::EndReached;
        }

        // 2. Detect sticky top header and sticky bottom footer that stayed stationary.
        let max_sticky_top = h / 3;
        let mut sticky_top = 0usize;
        while sticky_top < max_sticky_top
            && row_mad(
                &self.prev_frame,
                next_frame,
                w,
                sticky_top,
                sticky_top,
                x_start,
                x_end,
                x_step,
            ) < STICKY_ROW_MAD_THRESHOLD
        {
            sticky_top += 1;
        }

        let max_sticky_bot = h / 4;
        let mut sticky_bot = 0usize;
        while sticky_bot < max_sticky_bot
            && (h - 1 - sticky_bot) > sticky_top + 16
            && row_mad(
                &self.prev_frame,
                next_frame,
                w,
                h - 1 - sticky_bot,
                h - 1 - sticky_bot,
                x_start,
                x_end,
                x_step,
            ) < STICKY_ROW_MAD_THRESHOLD
        {
            sticky_bot += 1;
        }

        let content_top = sticky_top;
        let content_bottom = h - sticky_bot;
        let content_h = content_bottom.saturating_sub(content_top);
        if content_h < 20 {
            return StitchOutcome::EndReached;
        }

        // 3. Pick a textured horizontal probe band inside `prev_frame`'s scrollable region.
        let probe_h = (content_h / 4).clamp(14, 48).min(content_h / 2);
        let probe_prev_y = choose_probe_y(
            &self.prev_frame,
            w,
            content_top,
            content_bottom,
            probe_h,
            x_start,
            x_end,
            x_step,
        );

        // 4. Search upward in `next_frame` for the best match (`dy = probe_prev_y - cand_y >= 4`).
        let max_cand_y = probe_prev_y.saturating_sub(4);
        if max_cand_y < content_top {
            return StitchOutcome::NoOverlap;
        }

        let (best_dy, best_mad) = find_best_alignment(
            &self.prev_frame,
            next_frame,
            w,
            probe_prev_y,
            content_top,
            max_cand_y,
            probe_h,
            x_start,
            x_end,
            x_step,
        );

        if best_dy == 0 || best_mad > MATCH_MAD_THRESHOLD {
            return StitchOutcome::NoOverlap;
        }

        // 5. Append newly scrolled rows (excluding sticky header; replacing previous sticky footer).
        // On frame 1 (frames_merged == 1), frame 0 originally contained the sticky footer rows,
        // so truncate `sticky_bot` from frame 0 before appending new content and the fresh footer.
        let prev_footer = if self.frames_merged == 1 {
            sticky_bot
        } else {
            self.sticky_footer_rows
        }
        .min(self.stitched_height as usize);
        let cap = MAX_STITCH_HEIGHT as usize;
        let base_rows = (self.stitched_height as usize)
            .saturating_sub(prev_footer)
            .min(cap);
        self.stitched.truncate(base_rows * row_bytes);

        let src_new_start = content_bottom.saturating_sub(best_dy).max(content_top);
        let avail_new_rows = content_bottom.saturating_sub(src_new_start);
        let max_total_content = cap.saturating_sub(sticky_bot);
        let room_rows = max_total_content.saturating_sub(base_rows);
        let append_rows = avail_new_rows.min(room_rows);
        let footer_rows = sticky_bot.min(cap.saturating_sub(base_rows + append_rows));

        if append_rows > 0 {
            let src_start = src_new_start * row_bytes;
            let src_end = (src_new_start + append_rows) * row_bytes;
            self.stitched
                .extend_from_slice(&next_frame[src_start..src_end]);
        }
        if footer_rows > 0 {
            let f_start = (h - footer_rows) * row_bytes;
            let f_end = h * row_bytes;
            self.stitched.extend_from_slice(&next_frame[f_start..f_end]);
        }

        self.sticky_footer_rows = footer_rows;
        self.stitched_height = (base_rows + append_rows + footer_rows) as u32;
        self.prev_frame.copy_from_slice(&next_frame[..expected]);
        self.frames_merged += 1;

        if self.stitched_height >= MAX_STITCH_HEIGHT {
            StitchOutcome::HeightLimitReached
        } else {
            StitchOutcome::Appended {
                added_rows: append_rows as u32,
                total_height: self.stitched_height,
            }
        }
    }
}

#[inline]
fn inner_x_range(w: usize) -> (usize, usize) {
    if w > LEFT_MARGIN_PX + SCROLLBAR_RIGHT_MARGIN_PX + 12 {
        (LEFT_MARGIN_PX, w - SCROLLBAR_RIGHT_MARGIN_PX)
    } else {
        (0, w)
    }
}

#[allow(clippy::too_many_arguments)]
fn row_mad(
    a: &[u8],
    b: &[u8],
    w: usize,
    ya: usize,
    yb: usize,
    x_start: usize,
    x_end: usize,
    x_step: usize,
) -> f32 {
    let off_a = ya * w * 4;
    let off_b = yb * w * 4;
    let mut sum = 0u64;
    let mut count = 0u64;
    for x in (x_start..x_end).step_by(x_step) {
        let ia = off_a + x * 4;
        let ib = off_b + x * 4;
        sum += a[ia].abs_diff(b[ib]) as u64
            + a[ia + 1].abs_diff(b[ib + 1]) as u64
            + a[ia + 2].abs_diff(b[ib + 2]) as u64;
        count += 3;
    }
    if count == 0 {
        0.0
    } else {
        sum as f32 / count as f32
    }
}

fn build_bucket_ranges(
    x_start: usize,
    x_end: usize,
    x_step: usize,
) -> Option<([(usize, usize); SIG_BUCKETS], usize)> {
    let span = x_end.checked_sub(x_start)?;
    if span == 0 || x_step == 0 {
        return None;
    }
    let sample_count = span.div_ceil(x_step);
    if sample_count < SIG_BUCKETS {
        return None;
    }
    let mut ranges = [(0usize, 0usize); SIG_BUCKETS];
    for (k, slot) in ranges.iter_mut().enumerate() {
        let s0 = k * sample_count / SIG_BUCKETS;
        let s1 = (k + 1) * sample_count / SIG_BUCKETS;
        let bx_start = x_start + s0 * x_step;
        let bx_end = (x_start + s1 * x_step).min(x_end);
        *slot = (bx_start, bx_end);
    }
    Some((ranges, sample_count))
}

fn compute_row_signature(
    frame: &[u8],
    w: usize,
    y: usize,
    ranges: &[(usize, usize); SIG_BUCKETS],
    x_step: usize,
) -> RowSignature {
    let row_off = y * w * 4;
    let mut sig = [[0u32; 3]; SIG_BUCKETS];
    for (bucket, &(bx_start, bx_end)) in sig.iter_mut().zip(ranges.iter()) {
        let mut b0 = 0u32;
        let mut b1 = 0u32;
        let mut b2 = 0u32;
        for x in (bx_start..bx_end).step_by(x_step) {
            let i = row_off + x * 4;
            b0 += frame[i] as u32;
            b1 += frame[i + 1] as u32;
            b2 += frame[i + 2] as u32;
        }
        *bucket = [b0, b1, b2];
    }
    sig
}

#[inline]
fn sig_row_diff(a: &RowSignature, b: &RowSignature) -> u64 {
    let mut sum = 0u64;
    for (ba, bb) in a.iter().zip(b.iter()) {
        sum += ba[0].abs_diff(bb[0]) as u64
            + ba[1].abs_diff(bb[1]) as u64
            + ba[2].abs_diff(bb[2]) as u64;
    }
    sum
}

#[allow(clippy::too_many_arguments)]
fn find_best_alignment(
    prev_frame: &[u8],
    next_frame: &[u8],
    w: usize,
    probe_prev_y: usize,
    content_top: usize,
    max_cand_y: usize,
    probe_h: usize,
    x_start: usize,
    x_end: usize,
    x_step: usize,
) -> (usize, f32) {
    if probe_h == 0 || max_cand_y < content_top {
        return (0, f32::INFINITY);
    }

    let Some((ranges, sample_count)) = build_bucket_ranges(x_start, x_end, x_step) else {
        // Narrow viewport fallback: bounded region_mad scan in ascending cand_y order.
        let mut best_dy = 0usize;
        let mut best_mad = f32::INFINITY;
        for cand_y in content_top..=max_cand_y {
            let limit = best_mad.min(MATCH_MAD_THRESHOLD);
            let mad = region_mad(
                prev_frame,
                next_frame,
                w,
                probe_prev_y,
                cand_y,
                probe_h,
                x_start,
                x_end,
                x_step,
                limit,
            );
            if mad.is_finite() && mad < best_mad {
                best_mad = mad;
                best_dy = probe_prev_y - cand_y;
            }
        }
        return (best_dy, best_mad);
    };

    let prev_sigs: Vec<RowSignature> = (0..probe_h)
        .map(|r| compute_row_signature(prev_frame, w, probe_prev_y + r, &ranges, x_step))
        .collect();
    let next_sig_rows = max_cand_y + probe_h - content_top;
    let next_sigs: Vec<RowSignature> = (0..next_sig_rows)
        .map(|r| compute_row_signature(next_frame, w, content_top + r, &ranges, x_step))
        .collect();

    let total_channels = (probe_h * sample_count * 3) as u64;
    let sig_match_limit =
        ((MATCH_MAD_THRESHOLD + SIG_PRUNE_MARGIN) as f64 * total_channels as f64).ceil() as u64;

    let mut candidates: Vec<(u64, usize)> = Vec::with_capacity(max_cand_y - content_top + 1);
    for cand_y in content_top..=max_cand_y {
        let base = cand_y - content_top;
        let mut sig_sum = 0u64;
        for r in 0..probe_h {
            sig_sum += sig_row_diff(&prev_sigs[r], &next_sigs[base + r]);
            if sig_sum > sig_match_limit {
                break;
            }
        }
        if sig_sum <= sig_match_limit {
            candidates.push((sig_sum, cand_y));
        }
    }
    candidates.sort_unstable();

    let mut best_dy = 0usize;
    let mut best_cand_y = usize::MAX;
    let mut best_mad = f32::INFINITY;
    let inv_total_channels = 1.0f64 / (total_channels as f64);

    for (sig_sum, cand_y) in candidates {
        if best_mad == 0.0 && sig_sum > 0 {
            break;
        }
        let limit = best_mad.min(MATCH_MAD_THRESHOLD);
        let coarse_mad = (sig_sum as f64 * inv_total_channels) as f32;
        if coarse_mad > limit + SIG_PRUNE_MARGIN {
            break;
        }
        let mad = region_mad(
            prev_frame,
            next_frame,
            w,
            probe_prev_y,
            cand_y,
            probe_h,
            x_start,
            x_end,
            x_step,
            limit,
        );
        if mad.is_finite() && (mad < best_mad || (mad == best_mad && cand_y < best_cand_y)) {
            best_mad = mad;
            best_cand_y = cand_y;
            best_dy = probe_prev_y - cand_y;
        }
    }

    (best_dy, best_mad)
}

#[allow(clippy::too_many_arguments)]
fn region_mad(
    a: &[u8],
    b: &[u8],
    w: usize,
    ya0: usize,
    yb0: usize,
    rows: usize,
    x_start: usize,
    x_end: usize,
    x_step: usize,
    max_mad: f32,
) -> f32 {
    if rows == 0 {
        return 0.0;
    }
    let y_step = if rows > 64 { 2 } else { 1 };
    let sample_rows = rows.div_ceil(y_step);
    let max_sum = if max_mad.is_finite() {
        (max_mad + REGION_MAD_EPSILON) * (sample_rows as f32)
    } else {
        f32::INFINITY
    };
    let mut sum = 0.0f32;
    let mut n = 0usize;
    for r in (0..rows).step_by(y_step) {
        sum += row_mad(a, b, w, ya0 + r, yb0 + r, x_start, x_end, x_step);
        if sum > max_sum {
            return f32::INFINITY;
        }
        n += 1;
    }
    sum / (n.max(1) as f32)
}

#[allow(clippy::too_many_arguments)]
fn choose_probe_y(
    frame: &[u8],
    w: usize,
    content_top: usize,
    content_bottom: usize,
    probe_h: usize,
    x_start: usize,
    x_end: usize,
    x_step: usize,
) -> usize {
    let default_y = content_bottom.saturating_sub(probe_h);
    let mut best_y = default_y;
    let mut best_energy = 0u64;

    // Prefer a band near the bottom (maximizes trackable scroll distance) with real vertical
    // edge contrast so uniform whitespace never causes spurious matches.
    let mut y = default_y;
    let min_y = content_top + (content_bottom - content_top) / 3;
    while y >= min_y {
        let energy = band_vertical_energy(frame, w, y, probe_h, x_start, x_end, x_step);
        if energy > best_energy {
            best_energy = energy;
            best_y = y;
        }
        if energy > 4_000 {
            return y;
        }
        if y < probe_h / 2 {
            break;
        }
        y -= (probe_h / 2).max(1);
    }
    best_y
}

fn band_vertical_energy(
    frame: &[u8],
    w: usize,
    y0: usize,
    rows: usize,
    x_start: usize,
    x_end: usize,
    x_step: usize,
) -> u64 {
    let mut energy = 0u64;
    for r in 0..rows.saturating_sub(1) {
        let o0 = (y0 + r) * w * 4;
        let o1 = (y0 + r + 1) * w * 4;
        for x in (x_start..x_end).step_by(x_step.max(1) * 2) {
            let i0 = o0 + x * 4;
            let i1 = o1 + x * 4;
            energy += frame[i0].abs_diff(frame[i1]) as u64
                + frame[i0 + 1].abs_diff(frame[i1 + 1]) as u64
                + frame[i0 + 2].abs_diff(frame[i1 + 2]) as u64;
        }
    }
    energy
}

#[cfg(any(windows, test))]
type CapturedRegionFrame = (u32, u32, Vec<u8>, bool);

#[cfg(any(windows, test))]
trait ScrollProbeBackend {
    fn probe_frame(&mut self) -> Result<CapturedRegionFrame, crate::CaptureError>;
}

#[cfg(any(windows, test))]
trait PersistentRegionCapturer {
    fn capture_next(&mut self) -> Result<(u32, u32, Vec<u8>), crate::CaptureError>;
}

#[cfg(any(windows, test))]
enum ScrollCapturePath<G> {
    /// Before the first frame is captured.
    Initial,
    /// First DXGI probe confirmed SDR; allocate one persistent GDI capturer on the next step.
    PendingGdi,
    /// SDR session actively reusing a single persistent GDI region capturer.
    PersistentGdi(G),
    /// HDR session (or fallback if GDI init failed): keep using DXGI per step.
    DxgiPerStep,
}

/// Session-level frame capture dispatcher for scrolling screenshots.
///
/// When a `MonitorDescriptor` is present (`has_monitor == true`), probes the first frame with
/// DXGI. If `was_hdr_tonemapped` is `false`, switches all remaining steps to a single reused
/// `PersistentRegionCapturer` (`GdiRegionCapturer`). If `was_hdr_tonemapped` is `true`, keeps
/// using DXGI so linear scRGB FP16 tone mapping remains active.
#[cfg(any(windows, test))]
struct ScrollCaptureDriver<P, G, F> {
    has_monitor: bool,
    probe: P,
    create_gdi: F,
    path: ScrollCapturePath<G>,
}

#[cfg(any(windows, test))]
impl<P, G, F> ScrollCaptureDriver<P, G, F>
where
    P: ScrollProbeBackend,
    G: PersistentRegionCapturer,
    F: FnMut() -> Result<G, crate::CaptureError>,
{
    fn new(has_monitor: bool, probe: P, create_gdi: F) -> Self {
        Self {
            has_monitor,
            probe,
            create_gdi,
            path: ScrollCapturePath::Initial,
        }
    }

    fn capture_next_frame(&mut self) -> Result<CapturedRegionFrame, crate::CaptureError> {
        match &mut self.path {
            ScrollCapturePath::Initial => {
                if self.has_monitor {
                    let frame = self.probe.probe_frame()?;
                    self.path = if frame.3 {
                        ScrollCapturePath::DxgiPerStep
                    } else {
                        ScrollCapturePath::PendingGdi
                    };
                    Ok(frame)
                } else {
                    let mut gdi = (self.create_gdi)()?;
                    let (w, h, bgra) = gdi.capture_next()?;
                    self.path = ScrollCapturePath::PersistentGdi(gdi);
                    Ok((w, h, bgra, false))
                }
            }
            ScrollCapturePath::PendingGdi => match (self.create_gdi)() {
                Ok(mut gdi) => {
                    let res = gdi.capture_next();
                    self.path = ScrollCapturePath::PersistentGdi(gdi);
                    let (w, h, bgra) = res?;
                    Ok((w, h, bgra, false))
                }
                Err(_) => {
                    self.path = ScrollCapturePath::DxgiPerStep;
                    self.probe.probe_frame()
                }
            },
            ScrollCapturePath::PersistentGdi(gdi) => {
                let (w, h, bgra) = gdi.capture_next()?;
                Ok((w, h, bgra, false))
            }
            ScrollCapturePath::DxgiPerStep => self.probe.probe_frame(),
        }
    }
}

#[cfg(windows)]
pub mod win32 {
    use std::time::{Duration, Instant};

    use dland_core::annotation::RectI32;
    use dland_core::centering::MonitorDescriptor;
    use windows::Win32::UI::Input::KeyboardAndMouse::{
        GetAsyncKeyState, INPUT, INPUT_0, INPUT_MOUSE, MOUSEEVENTF_WHEEL, MOUSEINPUT, SendInput,
        VK_ESCAPE, VK_RETURN, VK_SPACE,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        DispatchMessageW, MSG, PM_REMOVE, PeekMessageW, PostQuitMessage, SetCursorPos,
        TranslateMessage, WM_QUIT,
    };

    use crate::CaptureError;
    use crate::dxgi::{DxgiCaptureBackend, GdiRegionCapturer, capture_monitor_gdi};
    use crate::scrolling::{
        CapturedRegionFrame, MAX_SCROLL_FRAMES, PersistentRegionCapturer, ScrollCaptureDriver,
        ScrollProbeBackend, ScrollStitcher, StitchOutcome,
    };

    /// Result of an interactive Windows scrolling capture pass.
    #[derive(Debug)]
    pub enum ScrollCaptureOutcome {
        Completed {
            width: u32,
            height: u32,
            bgra: Vec<u8>,
            frames_merged: usize,
            was_hdr_tonemapped: bool,
        },
        Cancelled,
    }

    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    enum WaitStop {
        Continue,
        FinishEarly,
        Cancel,
    }

    fn capture_region_frame(
        backend: &mut DxgiCaptureBackend,
        monitor: Option<&MonitorDescriptor>,
        region: RectI32,
    ) -> Result<CapturedRegionFrame, CaptureError> {
        if let Some(mon) = monitor
            && let Ok(full) = backend.capture_monitor_descriptor(mon)
            && let Some(cropped) = full.crop(region)
            && cropped.bounds_px.width == region.width
            && cropped.bounds_px.height == region.height
        {
            return Ok((
                cropped.bounds_px.width as u32,
                cropped.bounds_px.height as u32,
                cropped.bgra,
                cropped.was_hdr_tonemapped,
            ));
        }
        let gdi = capture_monitor_gdi(region, 96, 96)?;
        Ok((
            gdi.bounds_px.width as u32,
            gdi.bounds_px.height as u32,
            gdi.bgra,
            gdi.was_hdr_tonemapped,
        ))
    }

    struct DxgiRegionProbe<'a> {
        backend: Option<DxgiCaptureBackend>,
        monitor: Option<&'a MonitorDescriptor>,
        region: RectI32,
    }

    impl ScrollProbeBackend for DxgiRegionProbe<'_> {
        fn probe_frame(&mut self) -> Result<CapturedRegionFrame, CaptureError> {
            let backend = self.backend.get_or_insert_with(DxgiCaptureBackend::new);
            capture_region_frame(backend, self.monitor, self.region)
        }
    }

    impl PersistentRegionCapturer for GdiRegionCapturer {
        fn capture_next(&mut self) -> Result<(u32, u32, Vec<u8>), CaptureError> {
            let frame = self.capture_frame()?;
            Ok((
                frame.bounds_px.width as u32,
                frame.bounds_px.height as u32,
                frame.bgra,
            ))
        }
    }

    /// Captures a vertically scrolling region by dispatching wheel ticks at the center of
    /// `region` and stitching each frame until bottom-of-page, `MAX_STITCH_HEIGHT`, early finish
    /// (`Enter` / `Space`), or cancel (`Esc`). Pumps pending Win32 messages between ticks so the
    /// UI thread never ghosts as "Not Responding". Caller must hide any topmost overlays first.
    pub fn capture_scrolling_region(
        region: RectI32,
        monitor: Option<&MonitorDescriptor>,
        notches_per_step: i32,
        settle_ms: u64,
    ) -> Result<ScrollCaptureOutcome, CaptureError> {
        if region.width < 16 || region.height < 24 {
            return Err(CaptureError::Backend(
                "scroll capture region is too small".into(),
            ));
        }

        // Clear any stale key-transition bits BEFORE the first wait_and_pump call so an
        // earlier Esc/Enter/Space press in another window never aborts scrolling immediately.
        let _ = unsafe { GetAsyncKeyState(VK_ESCAPE.0 as i32) };
        let _ = unsafe { GetAsyncKeyState(VK_RETURN.0 as i32) };
        let _ = unsafe { GetAsyncKeyState(VK_SPACE.0 as i32) };

        let cx = region.x + region.width / 2;
        let cy = region.y + region.height / 2;
        let _ = unsafe { SetCursorPos(cx, cy) };
        if wait_and_pump(Duration::from_millis(60)) == WaitStop::Cancel {
            return Ok(ScrollCaptureOutcome::Cancelled);
        }

        let (dpi_x, dpi_y) = monitor.map_or((96, 96), |m| (m.dpi_x, m.dpi_y));
        let mut driver = ScrollCaptureDriver::new(
            monitor.is_some(),
            DxgiRegionProbe {
                backend: None,
                monitor,
                region,
            },
            move || GdiRegionCapturer::new(region, dpi_x, dpi_y),
        );

        let (fw, fh, fbgra, mut any_hdr) = driver.capture_next_frame()?;
        let mut stitcher = ScrollStitcher::new(fw, fh, fbgra)
            .ok_or_else(|| CaptureError::Backend("failed to initialize scroll stitcher".into()))?;

        let notches = notches_per_step.clamp(1, 8);
        let settle = Duration::from_millis(settle_ms.clamp(120, 600));
        let mut consecutive_end = 0u32;
        let mut consecutive_miss = 0u32;

        for _ in 0..MAX_SCROLL_FRAMES {
            send_wheel_down(notches);
            match wait_and_pump(settle) {
                WaitStop::Continue => {}
                WaitStop::FinishEarly => break,
                WaitStop::Cancel => return Ok(ScrollCaptureOutcome::Cancelled),
            }
            let (nw, nh, nbgra, hdr) = match driver.capture_next_frame() {
                Ok(f) => f,
                Err(_) => break,
            };
            if nw != fw || nh != fh {
                break;
            }
            any_hdr |= hdr;
            match stitcher.push_frame(&nbgra) {
                StitchOutcome::Appended { .. } => {
                    consecutive_end = 0;
                    consecutive_miss = 0;
                }
                StitchOutcome::EndReached => {
                    consecutive_end += 1;
                    if consecutive_end >= 2 {
                        break;
                    }
                }
                StitchOutcome::HeightLimitReached => break,
                StitchOutcome::NoOverlap => {
                    consecutive_miss += 1;
                    if consecutive_miss >= 2 {
                        break;
                    }
                }
            }
        }

        let frames_merged = stitcher.frames_merged();
        let (width, height, bgra) = stitcher.finish();
        Ok(ScrollCaptureOutcome::Completed {
            width,
            height,
            bgra,
            frames_merged,
            was_hdr_tonemapped: any_hdr,
        })
    }

    fn send_wheel_down(notches: i32) {
        let delta = (-120i32).saturating_mul(notches);
        let input = INPUT {
            r#type: INPUT_MOUSE,
            Anonymous: INPUT_0 {
                mi: MOUSEINPUT {
                    dx: 0,
                    dy: 0,
                    mouseData: delta as u32,
                    dwFlags: MOUSEEVENTF_WHEEL,
                    time: 0,
                    dwExtraInfo: 0,
                },
            },
        };
        let _ = unsafe { SendInput(&[input], std::mem::size_of::<INPUT>() as i32) };
    }

    fn wait_and_pump(duration: Duration) -> WaitStop {
        let deadline = Instant::now() + duration;
        let mut msg = MSG::default();
        while Instant::now() < deadline {
            while unsafe { PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE) }.as_bool() {
                if msg.message == WM_QUIT {
                    unsafe { PostQuitMessage(msg.wParam.0 as i32) };
                    return WaitStop::Cancel;
                }
                unsafe {
                    let _ = TranslateMessage(&msg);
                    DispatchMessageW(&msg);
                }
            }
            let esc = (unsafe { GetAsyncKeyState(VK_ESCAPE.0 as i32) } as u16 & 0x8001) != 0;
            if esc {
                return WaitStop::Cancel;
            }
            let enter = (unsafe { GetAsyncKeyState(VK_RETURN.0 as i32) } as u16 & 0x8001) != 0;
            let space = (unsafe { GetAsyncKeyState(VK_SPACE.0 as i32) } as u16 & 0x8001) != 0;
            if enter || space {
                return WaitStop::FinishEarly;
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        WaitStop::Continue
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Synthesizes a tall scrollable document with distinct horizontal stripes, a sticky
    /// top header, an optional sticky bottom footer, and a moving right-side scrollbar thumb.
    fn render_synthetic_viewport(
        w: usize,
        h: usize,
        scroll_y: usize,
        sticky_header: usize,
        sticky_footer: usize,
    ) -> Vec<u8> {
        let mut buf = vec![0u8; w * h * 4];
        let content_end = h.saturating_sub(sticky_footer);
        for y in 0..h {
            for x in 0..w {
                let off = (y * w + x) * 4;
                if x >= w - 14 {
                    // Moving right-hand scrollbar thumb (should be ignored by alignment!)
                    let thumb_y = 20 + (scroll_y / 3) % (h.saturating_sub(40).max(1));
                    let v = if y >= thumb_y && y < thumb_y + 24 {
                        90
                    } else {
                        230
                    };
                    buf[off] = v;
                    buf[off + 1] = v;
                    buf[off + 2] = v;
                    buf[off + 3] = 255;
                } else if y < sticky_header {
                    // Fixed sticky header
                    buf[off] = 40;
                    buf[off + 1] = 36;
                    buf[off + 2] = 32;
                    buf[off + 3] = 255;
                } else if y >= content_end {
                    // Fixed sticky bottom footer bar (distinct bright cyan signature)
                    buf[off] = 240;
                    buf[off + 1] = 200;
                    buf[off + 2] = 12;
                    buf[off + 3] = 255;
                } else {
                    // Unique non-repeating row content indexed by virtual document Y
                    let doc_y = (y - sticky_header) + scroll_y;
                    let r = ((doc_y * 17 + x * 3) % 251) as u8;
                    let g = ((doc_y * 31 + (doc_y / 7) * 53) % 251) as u8;
                    let b = ((doc_y * 13 + x) % 251) as u8;
                    buf[off] = b;
                    buf[off + 1] = g;
                    buf[off + 2] = r;
                    buf[off + 3] = 255;
                }
            }
        }
        buf
    }

    #[test]
    fn stitches_scrolling_frames_with_sticky_header_and_moving_scrollbar() {
        let w = 140usize;
        let h = 160usize;
        let sticky = 20usize;

        let f0 = render_synthetic_viewport(w, h, 0, sticky, 0);
        let f1 = render_synthetic_viewport(w, h, 60, sticky, 0);
        let f2 = render_synthetic_viewport(w, h, 120, sticky, 0);

        let mut stitcher = ScrollStitcher::new(w as u32, h as u32, f0).unwrap();
        assert_eq!(
            stitcher.push_frame(&f1),
            StitchOutcome::Appended {
                added_rows: 60,
                total_height: 220
            }
        );
        assert_eq!(
            stitcher.push_frame(&f2),
            StitchOutcome::Appended {
                added_rows: 60,
                total_height: 280
            }
        );
        // Repeating the last frame signals bottom of page cleanly.
        assert_eq!(stitcher.push_frame(&f2), StitchOutcome::EndReached);

        let (sw, sh, stitched) = stitcher.finish();
        assert_eq!(sw, w as u32);
        assert_eq!(sh, 280);
        // Verify row at stitched y = sticky + 200 matches virtual document row doc_y = 200.
        let check_x = 30;
        let check_y = sticky + 200;
        let off = (check_y * w + check_x) * 4;
        let expected_r = ((200 * 17 + check_x * 3) % 251) as u8;
        let expected_g = ((200 * 31 + (200 / 7) * 53) % 251) as u8;
        assert_eq!(stitched[off + 2], expected_r);
        assert_eq!(stitched[off + 1], expected_g);
    }

    #[test]
    fn deduplicates_frame_zero_sticky_footer_and_enforces_height_cap() {
        let w = 120usize;
        let h = 180usize;
        let sticky_top = 16usize;
        let sticky_bot = 20usize;

        let f0 = render_synthetic_viewport(w, h, 0, sticky_top, sticky_bot);
        let f1 = render_synthetic_viewport(w, h, 50, sticky_top, sticky_bot);
        let f2 = render_synthetic_viewport(w, h, 100, sticky_top, sticky_bot);

        let mut stitcher = ScrollStitcher::new(w as u32, h as u32, f0).unwrap();
        assert_eq!(
            stitcher.push_frame(&f1),
            StitchOutcome::Appended {
                added_rows: 50,
                total_height: 230
            }
        );
        assert_eq!(
            stitcher.push_frame(&f2),
            StitchOutcome::Appended {
                added_rows: 50,
                total_height: 280
            }
        );
        let (_, sh, stitched) = stitcher.finish();
        assert_eq!(sh, 280);

        // Row y = h - sticky_bot (= 160) was Frame 0's sticky footer; it MUST now contain
        // scrolled document content (doc_y = 144), NOT the cyan footer (B=240, G=200, R=12)!
        let seam_off = ((h - sticky_bot) * w + 30) * 4;
        assert_ne!(
            (
                stitched[seam_off],
                stitched[seam_off + 1],
                stitched[seam_off + 2]
            ),
            (240, 200, 12),
            "Frame 0 sticky footer must not be duplicated in the middle of the stitched image"
        );
        // Final row must still be the sticky footer.
        let tail_off = ((sh as usize - 1) * w + 30) * 4;
        assert_eq!(
            (
                stitched[tail_off],
                stitched[tail_off + 1],
                stitched[tail_off + 2]
            ),
            (240, 200, 12)
        );

        // Verify NoOverlap on completely unrelated frame and degenerate dimension rejection.
        assert!(ScrollStitcher::new(12, 24, vec![0; 12 * 24 * 4]).is_none());
        let mut st2 =
            ScrollStitcher::new(w as u32, h as u32, render_synthetic_viewport(w, h, 0, 0, 0))
                .unwrap();
        let unrelated = vec![123u8; w * h * 4];
        assert_eq!(st2.push_frame(&unrelated), StitchOutcome::NoOverlap);

        // Stress height cap with sticky footer: total height must NEVER exceed MAX_STITCH_HEIGHT.
        let tall_h = 200usize;
        let mut capped = ScrollStitcher::new(
            64,
            tall_h as u32,
            render_synthetic_viewport(64, tall_h, 0, 0, 20),
        )
        .unwrap();
        let mut hit_cap = false;
        for step in 1..200 {
            let f = render_synthetic_viewport(64, tall_h, step * 100, 0, 20);
            if capped.push_frame(&f) == StitchOutcome::HeightLimitReached {
                hit_cap = true;
                break;
            }
        }
        assert!(hit_cap);
        assert!(capped.height() <= MAX_STITCH_HEIGHT);
        let (_, final_h, _) = capped.finish();
        assert_eq!(final_h, MAX_STITCH_HEIGHT);
    }

    #[allow(clippy::too_many_arguments)]
    fn brute_force_alignment(
        prev_frame: &[u8],
        next_frame: &[u8],
        w: usize,
        probe_prev_y: usize,
        content_top: usize,
        max_cand_y: usize,
        probe_h: usize,
        x_start: usize,
        x_end: usize,
        x_step: usize,
    ) -> (usize, f32) {
        let mut best_dy = 0usize;
        let mut best_mad = f32::INFINITY;
        for cand_y in content_top..=max_cand_y {
            let mad = region_mad(
                prev_frame,
                next_frame,
                w,
                probe_prev_y,
                cand_y,
                probe_h,
                x_start,
                x_end,
                x_step,
                f32::INFINITY,
            );
            if mad < best_mad {
                best_mad = mad;
                best_dy = probe_prev_y - cand_y;
            }
        }
        (best_dy, best_mad)
    }

    #[test]
    fn alignment_matches_brute_force_across_offsets_noise_and_sticky_bars() {
        let w = 260usize;
        let h = 220usize;
        let (x_start, x_end) = inner_x_range(w);
        let x_step = if (x_end - x_start) > 200 { 2 } else { 1 };

        for &(sticky_top, sticky_bot, dy) in &[
            (0usize, 0usize, 8usize),
            (0, 0, 57),
            (24, 0, 73),
            (20, 22, 64),
            (30, 26, 95),
        ] {
            let f0 = render_synthetic_viewport(w, h, 0, sticky_top, sticky_bot);
            let mut f1 = render_synthetic_viewport(w, h, dy, sticky_top, sticky_bot);
            // Add mild deterministic pixel noise (< MATCH_MAD_THRESHOLD) so best_mad > 0.
            for (i, byte) in f1.iter_mut().enumerate() {
                if i % 4 != 3 {
                    let delta = ((i * 7) % 5) as i16 - 2;
                    *byte = (*byte as i16 + delta).clamp(0, 255) as u8;
                }
            }

            let content_top = sticky_top;
            let content_bottom = h - sticky_bot;
            let content_h = content_bottom - content_top;
            let probe_h = (content_h / 4).clamp(14, 48).min(content_h / 2);
            let probe_prev_y = choose_probe_y(
                &f0,
                w,
                content_top,
                content_bottom,
                probe_h,
                x_start,
                x_end,
                x_step,
            );
            let max_cand_y = probe_prev_y.saturating_sub(4);

            let (ref_dy, ref_mad) = brute_force_alignment(
                &f0,
                &f1,
                w,
                probe_prev_y,
                content_top,
                max_cand_y,
                probe_h,
                x_start,
                x_end,
                x_step,
            );
            let (opt_dy, opt_mad) = find_best_alignment(
                &f0,
                &f1,
                w,
                probe_prev_y,
                content_top,
                max_cand_y,
                probe_h,
                x_start,
                x_end,
                x_step,
            );

            assert_eq!(opt_dy, ref_dy, "dy mismatch for dy={dy}");
            assert_eq!(opt_dy, dy);
            assert!(
                (opt_mad - ref_mad).abs() <= 1e-6,
                "mad mismatch for dy={dy}: opt={opt_mad} ref={ref_mad}"
            );
        }
    }

    #[test]
    fn alignment_tie_breaking_prefers_smaller_cand_y_even_when_evaluated_later() {
        let w = 128usize;
        let h = 140usize;
        let x_start = 0usize;
        let x_end = w;
        let x_step = 1usize;
        let probe_h = 16usize;
        let probe_prev_y = 100usize;
        let content_top = 10usize;
        let max_cand_y = probe_prev_y - 4;

        // `prev_frame` probe band is uniform 100 across RGB.
        let prev = vec![100u8; w * h * 4];
        // `next_frame` background is far away (220) so non-matching rows are pruned.
        let mut next = vec![220u8; w * h * 4];

        // At cand_y = 60 (larger cand_y): alternate 104 / 96 per pixel -> bucket sum equals 100*N
        // (sig_sum == 0, evaluated FIRST), while exact row_mad == 4.0.
        for r in 0..probe_h {
            let y = 60 + r;
            for x in 0..w {
                let v = if x % 2 == 0 { 104u8 } else { 96u8 };
                let off = (y * w + x) * 4;
                next[off] = v;
                next[off + 1] = v;
                next[off + 2] = v;
                next[off + 3] = 255;
            }
        }
        // At cand_y = 24 (smaller cand_y): uniform 104 -> sig_sum > 0 (evaluated AFTER cand_y=60),
        // while exact row_mad == 4.0 (exact tie with cand_y=60).
        for r in 0..probe_h {
            let y = 24 + r;
            for x in 0..w {
                let off = (y * w + x) * 4;
                next[off] = 104;
                next[off + 1] = 104;
                next[off + 2] = 104;
                next[off + 3] = 255;
            }
        }

        let (ref_dy, ref_mad) = brute_force_alignment(
            &prev,
            &next,
            w,
            probe_prev_y,
            content_top,
            max_cand_y,
            probe_h,
            x_start,
            x_end,
            x_step,
        );
        let (opt_dy, opt_mad) = find_best_alignment(
            &prev,
            &next,
            w,
            probe_prev_y,
            content_top,
            max_cand_y,
            probe_h,
            x_start,
            x_end,
            x_step,
        );

        assert_eq!(ref_dy, probe_prev_y - 24);
        assert_eq!(opt_dy, ref_dy);
        assert_eq!(opt_mad, ref_mad);
    }

    #[test]
    fn alignment_handles_narrow_viewports_and_no_overlap_parity() {
        // 1. Sub-bucket x-range triggers fallback path (`sample_count < SIG_BUCKETS`).
        let w = 24usize;
        let h = 100usize;
        let f0 = render_synthetic_viewport(w, h, 0, 0, 0);
        let f1 = render_synthetic_viewport(w, h, 28, 0, 0);
        let probe_h = 16usize;
        let probe_prev_y = 80usize;
        let x_start = 2usize;
        let x_end = 7usize; // 5 pixels < SIG_BUCKETS (8)
        assert!(build_bucket_ranges(x_start, x_end, 1).is_none());

        let (ref_dy, ref_mad) = brute_force_alignment(
            &f0,
            &f1,
            w,
            probe_prev_y,
            0,
            probe_prev_y - 4,
            probe_h,
            x_start,
            x_end,
            1,
        );
        let (opt_dy, opt_mad) = find_best_alignment(
            &f0,
            &f1,
            w,
            probe_prev_y,
            0,
            probe_prev_y - 4,
            probe_h,
            x_start,
            x_end,
            1,
        );
        assert_eq!(opt_dy, ref_dy);
        assert_eq!(opt_mad, ref_mad);

        // 2. Minimum-dimension ScrollStitcher (16x48) end-to-end without a 14px synthetic scrollbar.
        let render_narrow = |scroll_y: usize| -> Vec<u8> {
            let mut buf = vec![0u8; 16 * 48 * 4];
            for y in 0..48 {
                let doc_y = y + scroll_y;
                for x in 0..16 {
                    let off = (y * 16 + x) * 4;
                    buf[off] = ((doc_y * 13 + x * 5) % 251) as u8;
                    buf[off + 1] = ((doc_y * 31 + x * 7) % 251) as u8;
                    buf[off + 2] = ((doc_y * 17 + x * 3) % 251) as u8;
                    buf[off + 3] = 255;
                }
            }
            buf
        };
        let min_f0 = render_narrow(0);
        let min_f1 = render_narrow(12);
        let mut st_min = ScrollStitcher::new(16, 48, min_f0).unwrap();
        assert_eq!(
            st_min.push_frame(&min_f1),
            StitchOutcome::Appended {
                added_rows: 12,
                total_height: 60
            }
        );

        // 3. NoOverlap parity: completely unrelated frames must be rejected by both paths.
        let nw = 240usize;
        let nh = 180usize;
        let base = render_synthetic_viewport(nw, nh, 0, 12, 0);
        let unrelated = vec![42u8; nw * nh * 4];
        let (nx_start, nx_end) = inner_x_range(nw);
        let nx_step = if (nx_end - nx_start) > 200 { 2 } else { 1 };
        let (_, ref_no_mad) = brute_force_alignment(
            &base, &unrelated, nw, 120, 12, 116, 36, nx_start, nx_end, nx_step,
        );
        let (_, opt_no_mad) = find_best_alignment(
            &base, &unrelated, nw, 120, 12, 116, 36, nx_start, nx_end, nx_step,
        );
        assert!(ref_no_mad > MATCH_MAD_THRESHOLD);
        assert!(opt_no_mad > MATCH_MAD_THRESHOLD);

        let mut st_no = ScrollStitcher::new(nw as u32, nh as u32, base).unwrap();
        assert_eq!(st_no.push_frame(&unrelated), StitchOutcome::NoOverlap);
    }

    #[test]
    fn region_mad_early_exit_matches_exact_below_bound_and_aborts_above() {
        let w = 120usize;
        let h = 140usize;
        let a = render_synthetic_viewport(w, h, 0, 0, 0);
        let b = render_synthetic_viewport(w, h, 35, 0, 0);

        // Rows > 64 (y_step = 2) and rows <= 64 (y_step = 1).
        for &(rows, ya, yb) in &[(h, 0usize, 0usize), (32, 60, 25), (32, 60, 10)] {
            let exact = region_mad(&a, &b, w, ya, yb, rows, 6, w - 20, 1, f32::INFINITY);
            let within = region_mad(&a, &b, w, ya, yb, rows, 6, w - 20, 1, exact);
            assert!(
                (within - exact).abs() <= 1e-6,
                "expected exact match when max_mad == exact ({exact}), got {within}"
            );
            if exact > 2.0 {
                let aborted = region_mad(&a, &b, w, ya, yb, rows, 6, w - 20, 1, 1.0);
                assert!(
                    aborted > 1.0,
                    "expected bounded region_mad to exceed 1.0 when exact={exact}, got {aborted}"
                );
            }
        }
    }

    mod dispatch_tests {
        use std::cell::Cell;
        use std::rc::Rc;

        use super::*;
        use crate::CaptureError;

        struct MockProbe {
            width: u32,
            height: u32,
            is_hdr: bool,
            calls: Rc<Cell<usize>>,
            step: usize,
        }

        impl ScrollProbeBackend for MockProbe {
            fn probe_frame(&mut self) -> Result<CapturedRegionFrame, CaptureError> {
                self.calls.set(self.calls.get() + 1);
                let scroll_y = self.step * 40;
                self.step += 1;
                let bgra = render_synthetic_viewport(
                    self.width as usize,
                    self.height as usize,
                    scroll_y,
                    16,
                    0,
                );
                Ok((self.width, self.height, bgra, self.is_hdr))
            }
        }

        struct MockGdiCapturer {
            width: u32,
            height: u32,
            captures: Rc<Cell<usize>>,
            drops: Rc<Cell<usize>>,
            step: usize,
            fail_on_capture: Option<usize>,
        }

        impl PersistentRegionCapturer for MockGdiCapturer {
            fn capture_next(&mut self) -> Result<(u32, u32, Vec<u8>), CaptureError> {
                let call_idx = self.captures.get();
                if self.fail_on_capture == Some(call_idx) {
                    return Err(CaptureError::Backend("simulated BitBlt failure".into()));
                }
                self.captures.set(call_idx + 1);
                let scroll_y = self.step * 40;
                self.step += 1;
                let bgra = render_synthetic_viewport(
                    self.width as usize,
                    self.height as usize,
                    scroll_y,
                    16,
                    0,
                );
                Ok((self.width, self.height, bgra))
            }
        }

        impl Drop for MockGdiCapturer {
            fn drop(&mut self) {
                self.drops.set(self.drops.get() + 1);
            }
        }

        #[test]
        fn scroll_driver_switches_to_reused_gdi_after_single_sdr_probe() {
            let w = 140u32;
            let h = 160u32;
            let dxgi_calls = Rc::new(Cell::new(0usize));
            let gdi_allocs = Rc::new(Cell::new(0usize));
            let gdi_captures = Rc::new(Cell::new(0usize));
            let gdi_drops = Rc::new(Cell::new(0usize));

            {
                let gdi_allocs_c = Rc::clone(&gdi_allocs);
                let gdi_captures_c = Rc::clone(&gdi_captures);
                let gdi_drops_c = Rc::clone(&gdi_drops);
                let mut driver = ScrollCaptureDriver::new(
                    true,
                    MockProbe {
                        width: w,
                        height: h,
                        is_hdr: false,
                        calls: Rc::clone(&dxgi_calls),
                        step: 0,
                    },
                    move || {
                        gdi_allocs_c.set(gdi_allocs_c.get() + 1);
                        Ok(MockGdiCapturer {
                            width: w,
                            height: h,
                            captures: Rc::clone(&gdi_captures_c),
                            drops: Rc::clone(&gdi_drops_c),
                            step: 1,
                            fail_on_capture: None,
                        })
                    },
                );

                let (fw, fh, f0, mut any_hdr) = driver.capture_next_frame().unwrap();
                assert!(!any_hdr);
                assert_eq!(dxgi_calls.get(), 1);
                assert_eq!(gdi_allocs.get(), 0);

                let mut stitcher = ScrollStitcher::new(fw, fh, f0).unwrap();
                for _ in 0..MAX_SCROLL_FRAMES {
                    let (nw, nh, bgra, hdr) = driver.capture_next_frame().unwrap();
                    assert_eq!((nw, nh), (fw, fh));
                    any_hdr |= hdr;
                    assert!(matches!(
                        stitcher.push_frame(&bgra),
                        StitchOutcome::Appended { added_rows: 40, .. }
                    ));
                }

                assert!(!any_hdr);
                assert_eq!(stitcher.frames_merged(), MAX_SCROLL_FRAMES + 1);
                assert_eq!(stitcher.height(), h + (MAX_SCROLL_FRAMES as u32) * 40);
                // Strictly one DXGI probe and one persistent GDI capturer reused for all 40 steps.
                assert_eq!(dxgi_calls.get(), 1);
                assert_eq!(gdi_allocs.get(), 1);
                assert_eq!(gdi_captures.get(), MAX_SCROLL_FRAMES);
                assert_eq!(gdi_drops.get(), 0);
            }

            // GDI resources must be released deterministically when the session ends.
            assert_eq!(gdi_drops.get(), 1);
        }

        #[test]
        fn scroll_driver_keeps_dxgi_for_hdr_monitor_without_gdi_allocation() {
            let w = 140u32;
            let h = 160u32;
            let dxgi_calls = Rc::new(Cell::new(0usize));
            let gdi_allocs = Rc::new(Cell::new(0usize));
            let gdi_captures = Rc::new(Cell::new(0usize));
            let gdi_drops = Rc::new(Cell::new(0usize));

            let gdi_allocs_c = Rc::clone(&gdi_allocs);
            let gdi_captures_c = Rc::clone(&gdi_captures);
            let gdi_drops_c = Rc::clone(&gdi_drops);
            let mut driver = ScrollCaptureDriver::new(
                true,
                MockProbe {
                    width: w,
                    height: h,
                    is_hdr: true,
                    calls: Rc::clone(&dxgi_calls),
                    step: 0,
                },
                move || {
                    gdi_allocs_c.set(gdi_allocs_c.get() + 1);
                    Ok(MockGdiCapturer {
                        width: w,
                        height: h,
                        captures: Rc::clone(&gdi_captures_c),
                        drops: Rc::clone(&gdi_drops_c),
                        step: 1,
                        fail_on_capture: None,
                    })
                },
            );

            let steps = 5usize;
            let mut any_hdr = false;
            for step in 0..=steps {
                let (_, _, bgra, hdr) = driver.capture_next_frame().unwrap();
                assert!(hdr, "HDR flag must remain true on step {step}");
                any_hdr |= hdr;
                let expected = render_synthetic_viewport(w as usize, h as usize, step * 40, 16, 0);
                assert_eq!(bgra, expected);
            }

            assert!(any_hdr);
            assert_eq!(dxgi_calls.get(), steps + 1);
            assert_eq!(gdi_allocs.get(), 0);
            assert_eq!(gdi_captures.get(), 0);
            assert_eq!(gdi_drops.get(), 0);
        }

        #[test]
        fn scroll_driver_skips_dxgi_probe_when_no_monitor_descriptor() {
            let w = 140u32;
            let h = 160u32;
            let dxgi_calls = Rc::new(Cell::new(0usize));
            let gdi_allocs = Rc::new(Cell::new(0usize));
            let gdi_captures = Rc::new(Cell::new(0usize));
            let gdi_drops = Rc::new(Cell::new(0usize));

            {
                let gdi_allocs_c = Rc::clone(&gdi_allocs);
                let gdi_captures_c = Rc::clone(&gdi_captures);
                let gdi_drops_c = Rc::clone(&gdi_drops);
                let mut driver = ScrollCaptureDriver::new(
                    false,
                    MockProbe {
                        width: w,
                        height: h,
                        is_hdr: false,
                        calls: Rc::clone(&dxgi_calls),
                        step: 0,
                    },
                    move || {
                        gdi_allocs_c.set(gdi_allocs_c.get() + 1);
                        Ok(MockGdiCapturer {
                            width: w,
                            height: h,
                            captures: Rc::clone(&gdi_captures_c),
                            drops: Rc::clone(&gdi_drops_c),
                            step: 0,
                            fail_on_capture: None,
                        })
                    },
                );

                for _ in 0..6 {
                    let (_, _, _, hdr) = driver.capture_next_frame().unwrap();
                    assert!(!hdr);
                }

                assert_eq!(dxgi_calls.get(), 0);
                assert_eq!(gdi_allocs.get(), 1);
                assert_eq!(gdi_captures.get(), 6);
            }

            assert_eq!(gdi_drops.get(), 1);
        }

        #[test]
        fn scroll_driver_releases_gdi_deterministically_on_cancel_error_and_init_fallback() {
            let w = 140u32;
            let h = 160u32;

            // 1. Early cancel / error after GDI capture starts must drop the allocated capturer.
            let gdi_allocs = Rc::new(Cell::new(0usize));
            let gdi_captures = Rc::new(Cell::new(0usize));
            let gdi_drops = Rc::new(Cell::new(0usize));
            {
                let gdi_allocs_c = Rc::clone(&gdi_allocs);
                let gdi_captures_c = Rc::clone(&gdi_captures);
                let gdi_drops_c = Rc::clone(&gdi_drops);
                let mut driver = ScrollCaptureDriver::new(
                    true,
                    MockProbe {
                        width: w,
                        height: h,
                        is_hdr: false,
                        calls: Rc::new(Cell::new(0)),
                        step: 0,
                    },
                    move || {
                        gdi_allocs_c.set(gdi_allocs_c.get() + 1);
                        Ok(MockGdiCapturer {
                            width: w,
                            height: h,
                            captures: Rc::clone(&gdi_captures_c),
                            drops: Rc::clone(&gdi_drops_c),
                            step: 1,
                            fail_on_capture: Some(1),
                        })
                    },
                );
                assert!(driver.capture_next_frame().is_ok()); // DXGI probe
                assert!(driver.capture_next_frame().is_ok()); // GDI capture #0
                assert!(driver.capture_next_frame().is_err()); // GDI capture #1 fails -> early exit
            }
            assert_eq!(gdi_allocs.get(), 1);
            assert_eq!(gdi_drops.get(), 1);

            // 2. If GDI initialization fails on SDR, driver falls back cleanly to DXGI per step.
            let dxgi_calls = Rc::new(Cell::new(0usize));
            let mut fallback_driver = ScrollCaptureDriver::<_, MockGdiCapturer, _>::new(
                true,
                MockProbe {
                    width: w,
                    height: h,
                    is_hdr: false,
                    calls: Rc::clone(&dxgi_calls),
                    step: 0,
                },
                || Err(CaptureError::Backend("GDI handle limit".into())),
            );
            assert!(fallback_driver.capture_next_frame().is_ok()); // DXGI probe
            assert!(fallback_driver.capture_next_frame().is_ok()); // GDI init fails -> DXGI fallback
            assert!(fallback_driver.capture_next_frame().is_ok()); // stays on DXGI
            assert_eq!(dxgi_calls.get(), 3);
        }
    }
}
