//! Automated & manual scrolling long-screenshot stitcher.
//!
//! Pure cross-platform vertical strip alignment (`ScrollStitcher`) excludes scrollbar margins,
//! detects sticky top/bottom headers so fixed navbars are never duplicated, stops cleanly on
//! bottom-of-page duplicate frames, and caps total height at `MAX_STITCH_HEIGHT`.

use dland_core::annotation::{RectI32, Rgba};
use dland_core::config::UiLanguage;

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
const PREVIEW_STRIP_MAX_W: u32 = 256;

#[inline]
fn strip_row_src_start(strip_y: u32, src_w: u32, strip_w: u32) -> u32 {
    ((strip_y as u64 * src_w as u64) / strip_w as u64) as u32
}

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
    preview_strip_w: u32,
    preview_strip_h: u32,
    preview_strip: Vec<u8>,
    preview_x_spans: Vec<(usize, usize)>,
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
        let preview_strip_w = width.min(PREVIEW_STRIP_MAX_W);
        let preview_x_spans = if width > preview_strip_w {
            crate::compositor::compute_box_x_spans(width, preview_strip_w)
        } else {
            Vec::new()
        };
        let mut stitcher = Self {
            width,
            frame_height: height,
            stitched: frame.clone(),
            stitched_height: height,
            prev_frame: frame,
            sticky_footer_rows: 0,
            frames_merged: 1,
            preview_strip_w,
            preview_strip_h: 0,
            preview_strip: Vec::new(),
            preview_x_spans,
        };
        stitcher.rebuild_preview_strip_from(0);
        Some(stitcher)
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

    /// Generates a downscaled BGRA8 preview thumbnail fitting within `(max_w, max_h)`.
    pub fn preview_thumbnail(&self, max_w: u32, max_h: u32) -> (u32, u32, Vec<u8>) {
        if self.width > self.preview_strip_w
            && max_w <= self.preview_strip_w
            && self.preview_strip_h > 0
        {
            crate::compositor::downscale_bgra_box(
                &self.preview_strip,
                self.preview_strip_w,
                self.preview_strip_h,
                max_w,
                max_h,
            )
        } else {
            crate::compositor::downscale_bgra_box(
                &self.stitched,
                self.width,
                self.stitched_height,
                max_w,
                max_h,
            )
        }
    }

    /// Incrementally updates the fixed-width preview strip from `valid_src_rows` onward,
    /// preserving all previously computed strip rows whose entire source span lies within
    /// `[0..valid_src_rows)`.
    fn rebuild_preview_strip_from(&mut self, valid_src_rows: usize) {
        if self.width <= self.preview_strip_w || self.stitched_height == 0 {
            return;
        }
        let src_w = self.width;
        let strip_w = self.preview_strip_w;
        let new_strip_h =
            (((self.stitched_height as u64) * (strip_w as u64)).div_ceil(src_w as u64) as u32)
                .max(1);

        let mut keep_strip_rows = ((valid_src_rows as u64 * strip_w as u64) / src_w as u64) as u32;
        while strip_row_src_start(keep_strip_rows + 1, src_w, strip_w) <= valid_src_rows as u32 {
            keep_strip_rows += 1;
        }
        keep_strip_rows = keep_strip_rows.min(self.preview_strip_h).min(new_strip_h);

        let dst_row_bytes = (strip_w as usize) * 4;
        self.preview_strip
            .resize((new_strip_h as usize) * dst_row_bytes, 0);

        if keep_strip_rows < new_strip_h {
            let min_col_count = (src_w / strip_w).max(1) as usize;
            let mut row_sums = vec![[0u64; 4]; strip_w as usize];
            for strip_y in keep_strip_rows..new_strip_h {
                let sy0 = strip_row_src_start(strip_y, src_w, strip_w) as usize;
                let sy1 = strip_row_src_start(strip_y + 1, src_w, strip_w)
                    .min(self.stitched_height)
                    .max(sy0 as u32 + 1)
                    .min(self.stitched_height) as usize;
                let dst_off = (strip_y as usize) * dst_row_bytes;
                crate::compositor::downscale_bgra_row_band_into(
                    &self.stitched,
                    src_w as usize,
                    sy0,
                    sy1,
                    &self.preview_x_spans,
                    min_col_count,
                    &mut row_sums,
                    &mut self.preview_strip[dst_off..dst_off + dst_row_bytes],
                );
            }
        }
        self.preview_strip_h = new_strip_h;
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
        self.rebuild_preview_strip_from(base_rows);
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

/// Polling interval (ms) used in Manual mode to detect visually settled frames.
pub const MANUAL_SETTLE_POLL_MS: u64 = 110;
/// Width of the compact side preview HUD window (pixels).
pub const SCROLL_HUD_WIDTH: i32 = 240;
/// Height of the compact side preview HUD window (pixels).
pub const SCROLL_HUD_HEIGHT: i32 = 388;
/// Thickness of the click-through capture region border frame (pixels).
pub const SCROLL_BORDER_PX: i32 = 3;

/// Active scrolling capture control mode.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ScrollMode {
    #[default]
    Auto,
    Manual,
}

/// Lifecycle state of an event-driven scrolling capture session.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ScrollSessionStatus {
    #[default]
    Running,
    Finished,
    Cancelled,
}

/// Next platform action requested by `ScrollSessionController`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ScrollStepAction {
    None,
    SendWheelDown { notches: i32, wait_ms: u64 },
    CaptureNow { next_wait_ms: u64 },
    Finish,
    Cancel,
}

/// Read-only snapshot rendered by the side preview HUD.
#[derive(Debug, Clone)]
pub struct ScrollHudSnapshot {
    pub mode: ScrollMode,
    pub frames_merged: usize,
    pub stitched_height: u32,
    pub max_height: u32,
    pub no_overlap_warning: bool,
    pub preview_w: u32,
    pub preview_h: u32,
    pub preview_bgra: Vec<u8>,
}

/// Interactive hit targets inside the side preview HUD.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ScrollHudHit {
    AutoButton,
    ManualButton,
    FinishButton,
    CancelButton,
}

/// Localized labels displayed in the side preview HUD.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ScrollHudLabels {
    pub title: &'static str,
    pub auto_mode: &'static str,
    pub manual_mode: &'static str,
    pub finish: &'static str,
    pub cancel: &'static str,
    pub no_overlap_warning: &'static str,
    pub manual_hint: &'static str,
    pub auto_hint: &'static str,
}

impl ScrollHudLabels {
    pub fn for_language(lang: UiLanguage) -> Self {
        match lang {
            UiLanguage::Zh => Self {
                title: "滚动长截图",
                auto_mode: "自动滚动",
                manual_mode: "手动滚动",
                finish: "完成",
                cancel: "取消",
                no_overlap_warning: "滚动过快，请放慢速度",
                manual_hint: "请缓慢滚动页面，完成后点击完成",
                auto_hint: "自动滚动中，Enter 完成 / Esc 取消",
            },
            UiLanguage::En => Self {
                title: "Scroll Capture",
                auto_mode: "Auto",
                manual_mode: "Manual",
                finish: "Finish",
                cancel: "Cancel",
                no_overlap_warning: "Scrolled too fast — slow down",
                manual_hint: "Scroll slowly, then click Finish",
                auto_hint: "Auto-scrolling · Enter Finish / Esc Cancel",
            },
        }
    }
}

/// Pure cross-platform geometry for the compact side preview HUD window.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ScrollHudLayout {
    pub window_rect: RectI32,
    pub preview_rect: RectI32,
    pub progress_rect: RectI32,
    pub warning_rect: RectI32,
    pub auto_btn: RectI32,
    pub manual_btn: RectI32,
    pub finish_btn: RectI32,
    pub cancel_btn: RectI32,
}

impl ScrollHudLayout {
    /// Places the side HUD outside `capture_rect` (preferring right, then left, then clamped
    /// inside `monitor_bounds`) and computes local widget hit rectangles.
    pub fn compute(capture_rect: RectI32, monitor_bounds: RectI32) -> Self {
        let gap = 14;
        let w = SCROLL_HUD_WIDTH.min(monitor_bounds.width.max(180));
        let h = SCROLL_HUD_HEIGHT.min(monitor_bounds.height.max(260));

        let right_x = capture_rect.right() + gap;
        let left_x = capture_rect.x - gap - w;
        let wx = if right_x + w <= monitor_bounds.right() - 6 {
            right_x
        } else if left_x >= monitor_bounds.x + 6 {
            left_x
        } else {
            (monitor_bounds.right() - w - 12).max(monitor_bounds.x + 6)
        };
        let wy = capture_rect.y.clamp(
            monitor_bounds.y + 8,
            (monitor_bounds.bottom() - h - 8).max(monitor_bounds.y + 8),
        );

        let pad = 12;
        let inner_w = (w - pad * 2).max(120);
        let btn_gap = 8;
        let half_w = (inner_w - btn_gap) / 2;

        let mode_y = 66;
        let mode_h = 28;
        let auto_btn = RectI32::new(pad, mode_y, half_w, mode_h);
        let manual_btn = RectI32::new(
            pad + half_w + btn_gap,
            mode_y,
            inner_w - half_w - btn_gap,
            mode_h,
        );

        let action_h = 30;
        let action_y = h - pad - action_h;
        let cancel_btn = RectI32::new(pad, action_y, half_w, action_h);
        let finish_btn = RectI32::new(
            pad + half_w + btn_gap,
            action_y,
            inner_w - half_w - btn_gap,
            action_h,
        );

        let warning_h = 24;
        let warning_y = action_y - warning_h - 8;
        let warning_rect = RectI32::new(pad, warning_y, inner_w, warning_h);

        let progress_y = 54;
        let progress_rect = RectI32::new(pad, progress_y, inner_w, 5);

        let preview_y = mode_y + mode_h + 10;
        let preview_h = (warning_y - preview_y - 8).max(60);
        let preview_rect = RectI32::new(pad, preview_y, inner_w, preview_h);

        Self {
            window_rect: RectI32::new(wx, wy, w, h),
            preview_rect,
            progress_rect,
            warning_rect,
            auto_btn,
            manual_btn,
            finish_btn,
            cancel_btn,
        }
    }

    /// Hit-tests HUD-local `(x, y)` coordinates against interactive buttons.
    pub fn hit_test(&self, local_x: i32, local_y: i32) -> Option<ScrollHudHit> {
        if self.auto_btn.contains(local_x, local_y) {
            Some(ScrollHudHit::AutoButton)
        } else if self.manual_btn.contains(local_x, local_y) {
            Some(ScrollHudHit::ManualButton)
        } else if self.finish_btn.contains(local_x, local_y) {
            Some(ScrollHudHit::FinishButton)
        } else if self.cancel_btn.contains(local_x, local_y) {
            Some(ScrollHudHit::CancelButton)
        } else {
            None
        }
    }
}

/// Computes the outer Win32 window rectangle for the click-through capture border frame.
pub fn compute_border_window_rect(capture_rect: RectI32, border_px: i32) -> RectI32 {
    let b = border_px.max(1);
    RectI32::new(
        capture_rect.x - b,
        capture_rect.y - b,
        capture_rect.width.max(1) + b * 2,
        capture_rect.height.max(1) + b * 2,
    )
}

/// Generates a premultiplied BGRA8 buffer containing only a crisp hollow border of thickness
/// `border_px` and fully transparent interior (`alpha == 0`) for `UpdateLayeredWindow`.
pub fn build_border_frame_bgra(width: u32, height: u32, border_px: u32, color: Rgba) -> Vec<u8> {
    let w = width as usize;
    let h = height as usize;
    let b = border_px.max(1) as usize;
    if w == 0 || h == 0 {
        return Vec::new();
    }
    let mut buf = vec![0u8; w * h * 4];
    let a = color.a as u16;
    let pb = ((color.b as u16 * a + 127) / 255) as u8;
    let pg = ((color.g as u16 * a + 127) / 255) as u8;
    let pr = ((color.r as u16 * a + 127) / 255) as u8;
    let pa = color.a;

    for y in 0..h {
        let on_y_edge = y < b || y >= h.saturating_sub(b);
        for x in 0..w {
            if on_y_edge || x < b || x >= w.saturating_sub(b) {
                let off = (y * w + x) * 4;
                buf[off] = pb;
                buf[off + 1] = pg;
                buf[off + 2] = pr;
                buf[off + 3] = pa;
            }
        }
    }
    buf
}

/// Returns `true` when two BGRA8 frames of identical dimensions match within `DUPLICATE_MAD_THRESHOLD`
/// (ignoring right-side scrollbar motion), indicating the viewport has visually settled.
pub fn frames_settled(a: &[u8], b: &[u8], width: u32, height: u32) -> bool {
    let w = width as usize;
    let h = height as usize;
    let Some(expected) = w.checked_mul(h).and_then(|n| n.checked_mul(4)) else {
        return false;
    };
    if expected == 0 || a.len() < expected || b.len() < expected {
        return false;
    }
    let (x_start, x_end) = inner_x_range(w);
    let x_step = if (x_end - x_start) > 200 { 2 } else { 1 };
    region_mad(
        a,
        b,
        w,
        0,
        0,
        h,
        x_start,
        x_end,
        x_step,
        DUPLICATE_MAD_THRESHOLD,
    ) < DUPLICATE_MAD_THRESHOLD
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum AutoStepPhase {
    NeedWheel,
    WaitSettle,
}

/// Event-driven state machine coordinating Auto (`SendInput` wheel) and Manual (visual settle)
/// scrolling capture steps without blocking loops.
#[derive(Debug, Clone)]
pub struct ScrollSessionController {
    stitcher: ScrollStitcher,
    mode: ScrollMode,
    status: ScrollSessionStatus,
    notches_per_step: i32,
    settle_ms: u64,
    auto_phase: AutoStepPhase,
    auto_steps_taken: usize,
    consecutive_end: u32,
    consecutive_miss: u32,
    pending_manual_frame: Option<Vec<u8>>,
    no_overlap_warning: bool,
    any_hdr: bool,
}

impl ScrollSessionController {
    pub fn new(
        stitcher: ScrollStitcher,
        notches_per_step: i32,
        settle_ms: u64,
        initial_hdr: bool,
    ) -> Self {
        Self {
            stitcher,
            mode: ScrollMode::Auto,
            status: ScrollSessionStatus::Running,
            notches_per_step: notches_per_step.clamp(1, 8),
            settle_ms: settle_ms.clamp(120, 600),
            auto_phase: AutoStepPhase::NeedWheel,
            auto_steps_taken: 0,
            consecutive_end: 0,
            consecutive_miss: 0,
            pending_manual_frame: None,
            no_overlap_warning: false,
            any_hdr: initial_hdr,
        }
    }

    pub fn mode(&self) -> ScrollMode {
        self.mode
    }

    pub fn status(&self) -> ScrollSessionStatus {
        self.status
    }

    pub fn no_overlap_warning(&self) -> bool {
        self.no_overlap_warning
    }

    pub fn frames_merged(&self) -> usize {
        self.stitcher.frames_merged()
    }

    pub fn stitched_height(&self) -> u32 {
        self.stitcher.height()
    }

    pub fn set_mode(&mut self, mode: ScrollMode) -> bool {
        if self.mode == mode || self.status != ScrollSessionStatus::Running {
            return false;
        }
        self.mode = mode;
        self.auto_phase = AutoStepPhase::NeedWheel;
        self.consecutive_end = 0;
        self.consecutive_miss = 0;
        self.pending_manual_frame = None;
        true
    }

    pub fn toggle_mode(&mut self) -> ScrollMode {
        let next = match self.mode {
            ScrollMode::Auto => ScrollMode::Manual,
            ScrollMode::Manual => ScrollMode::Auto,
        };
        self.set_mode(next);
        self.mode
    }

    pub fn request_finish(&mut self) {
        if self.status == ScrollSessionStatus::Running {
            self.status = ScrollSessionStatus::Finished;
        }
    }

    pub fn request_cancel(&mut self) {
        if self.status == ScrollSessionStatus::Running {
            self.status = ScrollSessionStatus::Cancelled;
        }
    }

    /// Advances the session by one timer tick and returns the next platform action to execute.
    pub fn on_timer_tick(&mut self) -> ScrollStepAction {
        match self.status {
            ScrollSessionStatus::Finished => return ScrollStepAction::Finish,
            ScrollSessionStatus::Cancelled => return ScrollStepAction::Cancel,
            ScrollSessionStatus::Running => {}
        }

        match self.mode {
            ScrollMode::Auto => {
                if self.auto_steps_taken >= MAX_SCROLL_FRAMES {
                    self.status = ScrollSessionStatus::Finished;
                    return ScrollStepAction::Finish;
                }
                match self.auto_phase {
                    AutoStepPhase::NeedWheel => {
                        self.auto_phase = AutoStepPhase::WaitSettle;
                        ScrollStepAction::SendWheelDown {
                            notches: self.notches_per_step,
                            wait_ms: self.settle_ms,
                        }
                    }
                    AutoStepPhase::WaitSettle => {
                        self.auto_phase = AutoStepPhase::NeedWheel;
                        self.auto_steps_taken += 1;
                        ScrollStepAction::CaptureNow {
                            next_wait_ms: self.settle_ms,
                        }
                    }
                }
            }
            ScrollMode::Manual => ScrollStepAction::CaptureNow {
                next_wait_ms: MANUAL_SETTLE_POLL_MS,
            },
        }
    }

    /// Processes a freshly captured region frame and returns `(next_action, preview_dirty)`.
    pub fn on_captured_frame(
        &mut self,
        width: u32,
        height: u32,
        bgra: Vec<u8>,
        hdr: bool,
    ) -> (ScrollStepAction, bool) {
        if self.status != ScrollSessionStatus::Running {
            let action = match self.status {
                ScrollSessionStatus::Finished => ScrollStepAction::Finish,
                ScrollSessionStatus::Cancelled => ScrollStepAction::Cancel,
                ScrollSessionStatus::Running => ScrollStepAction::None,
            };
            return (action, false);
        }

        if width != self.stitcher.width() || height != self.stitcher.frame_height {
            self.status = ScrollSessionStatus::Finished;
            return (ScrollStepAction::Finish, false);
        }
        self.any_hdr |= hdr;

        match self.mode {
            ScrollMode::Auto => self.handle_auto_frame(&bgra),
            ScrollMode::Manual => self.handle_manual_frame(bgra),
        }
    }

    fn handle_auto_frame(&mut self, bgra: &[u8]) -> (ScrollStepAction, bool) {
        match self.stitcher.push_frame(bgra) {
            StitchOutcome::Appended { .. } => {
                self.consecutive_end = 0;
                self.consecutive_miss = 0;
                self.no_overlap_warning = false;
                if self.auto_steps_taken >= MAX_SCROLL_FRAMES {
                    self.status = ScrollSessionStatus::Finished;
                    (ScrollStepAction::Finish, true)
                } else {
                    (ScrollStepAction::None, true)
                }
            }
            StitchOutcome::EndReached => {
                self.consecutive_end += 1;
                if self.consecutive_end >= 2 {
                    self.status = ScrollSessionStatus::Finished;
                    (ScrollStepAction::Finish, false)
                } else {
                    (ScrollStepAction::None, false)
                }
            }
            StitchOutcome::HeightLimitReached => {
                self.no_overlap_warning = false;
                self.status = ScrollSessionStatus::Finished;
                (ScrollStepAction::Finish, true)
            }
            StitchOutcome::NoOverlap => {
                self.no_overlap_warning = true;
                self.consecutive_miss += 1;
                if self.consecutive_miss >= 2 {
                    self.status = ScrollSessionStatus::Finished;
                    (ScrollStepAction::Finish, false)
                } else {
                    (ScrollStepAction::None, false)
                }
            }
        }
    }

    fn handle_manual_frame(&mut self, bgra: Vec<u8>) -> (ScrollStepAction, bool) {
        let w = self.stitcher.width();
        let h = self.stitcher.frame_height;

        // Wait until two consecutive manual samples match (viewport has visually settled).
        if let Some(prev_sample) = &self.pending_manual_frame {
            if !frames_settled(prev_sample, &bgra, w, h) {
                self.pending_manual_frame = Some(bgra);
                return (ScrollStepAction::None, false);
            }
        } else {
            // If frame already differs from last stitched frame, wait one settle tick before
            // pushing so mid-scroll motion blur / smooth-scroll frames settle cleanly.
            if !frames_settled(&self.stitcher.prev_frame, &bgra, w, h) {
                self.pending_manual_frame = Some(bgra);
                return (ScrollStepAction::None, false);
            }
            return (ScrollStepAction::None, false);
        }

        // Settled! Clear pending buffer and feed into ScrollStitcher.
        self.pending_manual_frame = None;
        match self.stitcher.push_frame(&bgra) {
            StitchOutcome::Appended { .. } => {
                self.no_overlap_warning = false;
                (ScrollStepAction::None, true)
            }
            StitchOutcome::HeightLimitReached => {
                self.no_overlap_warning = false;
                self.status = ScrollSessionStatus::Finished;
                (ScrollStepAction::Finish, true)
            }
            StitchOutcome::NoOverlap => {
                // Non-blocking warning in Manual mode: keep session running so user can slow down.
                self.no_overlap_warning = true;
                (ScrollStepAction::None, false)
            }
            StitchOutcome::EndReached => (ScrollStepAction::None, false),
        }
    }

    /// Builds a HUD snapshot with an updated downscaled preview thumbnail.
    pub fn hud_snapshot(&self, preview_max_w: u32, preview_max_h: u32) -> ScrollHudSnapshot {
        let (preview_w, preview_h, preview_bgra) = self
            .stitcher
            .preview_thumbnail(preview_max_w.max(16), preview_max_h.max(16));
        ScrollHudSnapshot {
            mode: self.mode,
            frames_merged: self.stitcher.frames_merged(),
            stitched_height: self.stitcher.height(),
            max_height: MAX_STITCH_HEIGHT,
            no_overlap_warning: self.no_overlap_warning,
            preview_w,
            preview_h,
            preview_bgra,
        }
    }

    /// Consumes the controller and returns `(width, height, bgra, frames_merged, any_hdr)`.
    pub fn finish(self) -> (u32, u32, Vec<u8>, usize, bool) {
        let frames_merged = self.stitcher.frames_merged();
        let any_hdr = self.any_hdr;
        let (w, h, bgra) = self.stitcher.finish();
        (w, h, bgra, frames_merged, any_hdr)
    }
}

#[cfg(any(windows, test))]
type CapturedRegionFrame = (u32, u32, Vec<u8>, bool);

#[cfg(any(windows, test))]
trait ScrollProbeBackend {
    fn probe_frame(&mut self) -> Result<CapturedRegionFrame, crate::CaptureError>;

    /// Releases any active DXGI session once the driver switches to persistent GDI.
    fn release_session(&mut self) {}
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
                    self.probe.release_session();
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
    use std::cell::RefCell;
    use std::ffi::c_void;
    use std::rc::Rc;
    use std::sync::OnceLock;

    use dland_core::annotation::{RectI32, Rgba};
    use dland_core::centering::MonitorDescriptor;
    use dland_core::config::UiLanguage;
    use windows::Win32::Foundation::{COLORREF, HWND, LPARAM, LRESULT, POINT, SIZE, WPARAM};
    use windows::Win32::Graphics::Direct2D::Common::{
        D2D_RECT_F, D2D_SIZE_U, D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_COLOR_F, D2D1_PIXEL_FORMAT,
    };
    use windows::Win32::Graphics::Direct2D::{
        D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, D2D1_BITMAP_PROPERTIES,
        D2D1_FACTORY_TYPE_SINGLE_THREADED, D2D1_HWND_RENDER_TARGET_PROPERTIES,
        D2D1_PRESENT_OPTIONS_NONE, D2D1_RENDER_TARGET_PROPERTIES, D2D1_ROUNDED_RECT,
        D2D1CreateFactory, ID2D1Bitmap, ID2D1Factory, ID2D1HwndRenderTarget, ID2D1RenderTarget,
        ID2D1SolidColorBrush,
    };
    use windows::Win32::Graphics::DirectWrite::{
        DWRITE_FACTORY_TYPE_SHARED, DWRITE_FONT_STRETCH_NORMAL, DWRITE_FONT_STYLE_NORMAL,
        DWRITE_FONT_WEIGHT_BOLD, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_WEIGHT_SEMI_BOLD,
        DWRITE_PARAGRAPH_ALIGNMENT_CENTER, DWRITE_TEXT_ALIGNMENT_CENTER,
        DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_WORD_WRAPPING_NO_WRAP, DWriteCreateFactory,
        IDWriteFactory, IDWriteTextFormat,
    };
    use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_B8G8R8A8_UNORM;
    use windows::Win32::Graphics::Gdi::{
        AC_SRC_ALPHA, AC_SRC_OVER, BI_RGB, BITMAPINFO, BITMAPINFOHEADER, BLENDFUNCTION,
        CreateCompatibleDC, CreateDIBSection, DIB_RGB_COLORS, DeleteDC, DeleteObject, GetDC,
        InvalidateRect, ReleaseDC, SelectObject, ValidateRect,
    };
    use windows::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows::Win32::UI::Input::KeyboardAndMouse::{
        GetAsyncKeyState, INPUT, INPUT_0, INPUT_MOUSE, MOUSEEVENTF_WHEEL, MOUSEINPUT, SendInput,
        VK_ESCAPE, VK_RETURN, VK_SPACE,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GWLP_USERDATA,
        GetMessageW, GetWindowLongPtrW, IDC_ARROW, KillTimer, LoadCursorW, MA_NOACTIVATE, MSG,
        PostMessageW, PostQuitMessage, RegisterClassExW, SW_SHOWNOACTIVATE, SetCursorPos, SetTimer,
        SetWindowDisplayAffinity, SetWindowLongPtrW, ShowWindow, TranslateMessage, ULW_ALPHA,
        UpdateLayeredWindow, WDA_EXCLUDEFROMCAPTURE, WM_ERASEBKGND, WM_KEYDOWN, WM_LBUTTONUP,
        WM_MOUSEACTIVATE, WM_MOUSEMOVE, WM_NULL, WM_PAINT, WM_TIMER, WNDCLASSEXW, WS_EX_LAYERED,
        WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_EX_TRANSPARENT, WS_POPUP,
    };
    use windows::core::{Interface, w};

    use crate::CaptureError;
    use crate::dxgi::{DxgiRegionCapturer, GdiRegionCapturer};
    use crate::scrolling::{
        CapturedRegionFrame, MANUAL_SETTLE_POLL_MS, PersistentRegionCapturer, SCROLL_BORDER_PX,
        ScrollCaptureDriver, ScrollHudHit, ScrollHudLabels, ScrollHudLayout, ScrollHudSnapshot,
        ScrollMode, ScrollProbeBackend, ScrollSessionController, ScrollSessionStatus,
        ScrollStepAction, ScrollStitcher, build_border_frame_bgra, compute_border_window_rect,
    };

    const TIMER_SCROLL_STEP: usize = 711;
    const TIMER_SCROLL_HOTKEY: usize = 712;
    const HOTKEY_POLL_MS: u32 = 50;

    static BORDER_CLASS_REGISTERED: OnceLock<bool> = OnceLock::new();
    static HUD_CLASS_REGISTERED: OnceLock<bool> = OnceLock::new();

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

    struct DxgiRegionProbe<'a> {
        capturer: Option<DxgiRegionCapturer>,
        monitor: Option<&'a MonitorDescriptor>,
        region: RectI32,
    }

    impl ScrollProbeBackend for DxgiRegionProbe<'_> {
        fn probe_frame(&mut self) -> Result<CapturedRegionFrame, CaptureError> {
            let capturer = self
                .capturer
                .get_or_insert_with(|| DxgiRegionCapturer::new(self.monitor, self.region));
            capturer.capture_step()
        }

        fn release_session(&mut self) {
            self.capturer = None;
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

    struct HudFormats {
        title: IDWriteTextFormat,
        body: IDWriteTextFormat,
        btn: IDWriteTextFormat,
        small: IDWriteTextFormat,
    }

    impl HudFormats {
        fn new(dwrite: &IDWriteFactory) -> Result<Self, CaptureError> {
            let mk = |family, weight, size, align| -> Result<IDWriteTextFormat, CaptureError> {
                let fmt = unsafe {
                    dwrite.CreateTextFormat(
                        family,
                        None,
                        weight,
                        DWRITE_FONT_STYLE_NORMAL,
                        DWRITE_FONT_STRETCH_NORMAL,
                        size,
                        w!("zh-CN"),
                    )
                }
                .map_err(|e| CaptureError::Overlay(format!("Scroll HUD CreateTextFormat: {e}")))?;
                unsafe {
                    let _ = fmt.SetTextAlignment(align);
                    let _ = fmt.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
                    let _ = fmt.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
                }
                Ok(fmt)
            };
            Ok(Self {
                title: mk(
                    w!("Segoe UI"),
                    DWRITE_FONT_WEIGHT_BOLD,
                    13.0,
                    DWRITE_TEXT_ALIGNMENT_LEADING,
                )?,
                body: mk(
                    w!("Consolas"),
                    DWRITE_FONT_WEIGHT_NORMAL,
                    11.0,
                    DWRITE_TEXT_ALIGNMENT_LEADING,
                )?,
                btn: mk(
                    w!("Segoe UI"),
                    DWRITE_FONT_WEIGHT_SEMI_BOLD,
                    12.0,
                    DWRITE_TEXT_ALIGNMENT_CENTER,
                )?,
                small: mk(
                    w!("Segoe UI"),
                    DWRITE_FONT_WEIGHT_NORMAL,
                    10.5,
                    DWRITE_TEXT_ALIGNMENT_CENTER,
                )?,
            })
        }
    }

    type BoxedScrollDriver<'a> = ScrollCaptureDriver<
        DxgiRegionProbe<'a>,
        GdiRegionCapturer,
        Box<dyn FnMut() -> Result<GdiRegionCapturer, CaptureError>>,
    >;

    struct LiveScrollSession<'a> {
        controller: Option<ScrollSessionController>,
        driver: Option<BoxedScrollDriver<'a>>,
        layout: ScrollHudLayout,
        language: UiLanguage,
        hud_hwnd: HWND,
        hovered: Option<ScrollHudHit>,
        snapshot: ScrollHudSnapshot,
        preview_dirty: bool,
        step_wait_ms: u64,
        done: bool,
        cancelled: bool,
        factory: ID2D1Factory,
        formats: HudFormats,
        rt: Option<ID2D1HwndRenderTarget>,
        brush: Option<ID2D1SolidColorBrush>,
        preview_bmp: Option<ID2D1Bitmap>,
    }

    impl LiveScrollSession<'_> {
        fn ensure_d2d(&mut self) -> Result<(), CaptureError> {
            if self.rt.is_some() && self.brush.is_some() {
                return Ok(());
            }
            let w = self.layout.window_rect.width.max(1) as u32;
            let h = self.layout.window_rect.height.max(1) as u32;
            let rt_props = D2D1_RENDER_TARGET_PROPERTIES {
                pixelFormat: D2D1_PIXEL_FORMAT {
                    format: DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                },
                dpiX: 96.0,
                dpiY: 96.0,
                ..Default::default()
            };
            let hwnd_props = D2D1_HWND_RENDER_TARGET_PROPERTIES {
                hwnd: self.hud_hwnd,
                pixelSize: D2D_SIZE_U {
                    width: w,
                    height: h,
                },
                presentOptions: D2D1_PRESENT_OPTIONS_NONE,
            };
            let rt = unsafe { self.factory.CreateHwndRenderTarget(&rt_props, &hwnd_props) }
                .map_err(|e| CaptureError::Overlay(format!("HUD CreateHwndRenderTarget: {e}")))?;
            let brush = unsafe {
                rt.CreateSolidColorBrush(
                    &D2D1_COLOR_F {
                        r: 1.0,
                        g: 1.0,
                        b: 1.0,
                        a: 1.0,
                    },
                    None,
                )
            }
            .map_err(|e| CaptureError::Overlay(format!("HUD CreateSolidColorBrush: {e}")))?;
            self.rt = Some(rt);
            self.brush = Some(brush);
            self.preview_bmp = None;
            self.preview_dirty = true;
            Ok(())
        }

        fn sync_preview_bitmap(&mut self) {
            if !self.preview_dirty {
                return;
            }
            let Some(rt) = &self.rt else {
                return;
            };
            let pw = self.snapshot.preview_w;
            let ph = self.snapshot.preview_h;
            if pw == 0 || ph == 0 || self.snapshot.preview_bgra.len() < (pw * ph * 4) as usize {
                self.preview_bmp = None;
                self.preview_dirty = false;
                return;
            }
            let pitch = pw * 4;
            let reused = if let Some(bmp) = &self.preview_bmp {
                let sz = unsafe { bmp.GetPixelSize() };
                sz.width == pw
                    && sz.height == ph
                    && unsafe {
                        bmp.CopyFromMemory(None, self.snapshot.preview_bgra.as_ptr().cast(), pitch)
                    }
                    .is_ok()
            } else {
                false
            };
            if !reused {
                let props = D2D1_BITMAP_PROPERTIES {
                    pixelFormat: D2D1_PIXEL_FORMAT {
                        format: DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                    },
                    dpiX: 96.0,
                    dpiY: 96.0,
                };
                let bmp = unsafe {
                    rt.CreateBitmap(
                        D2D_SIZE_U {
                            width: pw,
                            height: ph,
                        },
                        Some(self.snapshot.preview_bgra.as_ptr().cast()),
                        pitch,
                        &props,
                    )
                };
                if let Ok(b) = bmp {
                    self.preview_bmp = Some(b);
                } else {
                    self.preview_bmp = None;
                }
            }
            self.preview_dirty = false;
        }

        fn refresh_snapshot(&mut self, refresh_preview: bool) {
            if let Some(ctrl) = &self.controller {
                if refresh_preview {
                    let max_w = (self.layout.preview_rect.width - 8).max(32) as u32;
                    let max_h = (self.layout.preview_rect.height - 8).max(32) as u32;
                    self.snapshot = ctrl.hud_snapshot(max_w, max_h);
                    self.preview_dirty = true;
                } else {
                    self.snapshot.mode = ctrl.mode();
                    self.snapshot.frames_merged = ctrl.frames_merged();
                    self.snapshot.stitched_height = ctrl.stitched_height();
                    self.snapshot.no_overlap_warning = ctrl.no_overlap_warning();
                }
            }
        }

        fn finish_now(&mut self, cancel: bool) {
            if let Some(ctrl) = &mut self.controller {
                if cancel {
                    ctrl.request_cancel();
                } else {
                    ctrl.request_finish();
                }
            }
            self.cancelled = cancel;
            self.done = true;
            let _ = unsafe { PostMessageW(Some(self.hud_hwnd), WM_NULL, WPARAM(0), LPARAM(0)) };
        }

        fn on_step_timer(&mut self) {
            if self.done {
                return;
            }
            let Some(action) = self.controller.as_mut().map(|c| c.on_timer_tick()) else {
                self.finish_now(true);
                return;
            };
            match action {
                ScrollStepAction::None => {}
                ScrollStepAction::SendWheelDown { notches, wait_ms } => {
                    send_wheel_down(notches);
                    self.reschedule_step_timer(wait_ms);
                }
                ScrollStepAction::CaptureNow { next_wait_ms } => {
                    let captured = self
                        .driver
                        .as_mut()
                        .map(|d| d.capture_next_frame())
                        .transpose();
                    match captured {
                        Ok(Some((nw, nh, nbgra, hdr))) => {
                            let (next_act, preview_dirty) =
                                if let Some(ctrl) = self.controller.as_mut() {
                                    ctrl.on_captured_frame(nw, nh, nbgra, hdr)
                                } else {
                                    (ScrollStepAction::Cancel, false)
                                };
                            self.refresh_snapshot(preview_dirty);
                            let _ = unsafe { InvalidateRect(Some(self.hud_hwnd), None, false) };
                            match next_act {
                                ScrollStepAction::Finish => self.finish_now(false),
                                ScrollStepAction::Cancel => self.finish_now(true),
                                _ => self.reschedule_step_timer(next_wait_ms),
                            }
                        }
                        _ => {
                            self.finish_now(false);
                        }
                    }
                }
                ScrollStepAction::Finish => self.finish_now(false),
                ScrollStepAction::Cancel => self.finish_now(true),
            }
        }

        fn reschedule_step_timer(&mut self, wait_ms: u64) {
            let clamped = wait_ms.clamp(40, 1000);
            if self.step_wait_ms != clamped {
                self.step_wait_ms = clamped;
                let _ = unsafe {
                    SetTimer(Some(self.hud_hwnd), TIMER_SCROLL_STEP, clamped as u32, None)
                };
            }
        }

        fn handle_hit(&mut self, hit: ScrollHudHit) {
            match hit {
                ScrollHudHit::AutoButton => {
                    if let Some(ctrl) = &mut self.controller
                        && ctrl.set_mode(ScrollMode::Auto)
                    {
                        self.refresh_snapshot(false);
                        self.reschedule_step_timer(80);
                        let _ = unsafe { InvalidateRect(Some(self.hud_hwnd), None, false) };
                    }
                }
                ScrollHudHit::ManualButton => {
                    if let Some(ctrl) = &mut self.controller
                        && ctrl.set_mode(ScrollMode::Manual)
                    {
                        self.refresh_snapshot(false);
                        self.reschedule_step_timer(MANUAL_SETTLE_POLL_MS);
                        let _ = unsafe { InvalidateRect(Some(self.hud_hwnd), None, false) };
                    }
                }
                ScrollHudHit::FinishButton => self.finish_now(false),
                ScrollHudHit::CancelButton => self.finish_now(true),
            }
        }

        fn render(&mut self) {
            if self.ensure_d2d().is_err() {
                return;
            }
            self.sync_preview_bitmap();
            let (Some(rt), Some(brush)) = (&self.rt, &self.brush) else {
                return;
            };
            let Ok(base_rt) = rt.cast::<ID2D1RenderTarget>() else {
                return;
            };
            let labels = ScrollHudLabels::for_language(self.language);
            let w = self.layout.window_rect.width as f32;
            let h = self.layout.window_rect.height as f32;

            let color_f = |c: Rgba| D2D1_COLOR_F {
                r: c.r as f32 / 255.0,
                g: c.g as f32 / 255.0,
                b: c.b as f32 / 255.0,
                a: c.a as f32 / 255.0,
            };
            let to_rect = |r: RectI32| D2D_RECT_F {
                left: r.x as f32,
                top: r.y as f32,
                right: r.right() as f32,
                bottom: r.bottom() as f32,
            };

            unsafe { base_rt.BeginDraw() };

            // Card background
            let bg_rect = D2D_RECT_F {
                left: 0.0,
                top: 0.0,
                right: w,
                bottom: h,
            };
            unsafe {
                brush.SetColor(&color_f(Rgba::rgb(0x16, 0x16, 0x1A)));
                base_rt.FillRectangle(&bg_rect, brush);
                brush.SetColor(&color_f(Rgba::rgba(0xFF, 0xFF, 0xFF, 0x28)));
                base_rt.DrawRectangle(
                    &D2D_RECT_F {
                        left: 0.5,
                        top: 0.5,
                        right: w - 0.5,
                        bottom: h - 0.5,
                    },
                    brush,
                    1.0,
                    None,
                );
            }

            // Title & metrics
            let title_w: Vec<u16> = labels.title.encode_utf16().collect();
            let stats_str = format!(
                "{}f · {} / {} px",
                self.snapshot.frames_merged,
                self.snapshot.stitched_height,
                self.snapshot.max_height
            );
            let stats_w: Vec<u16> = stats_str.encode_utf16().collect();
            unsafe {
                brush.SetColor(&color_f(Rgba::rgb(0xF5, 0xF5, 0xF7)));
                base_rt.DrawText(
                    &title_w,
                    &self.formats.title,
                    &D2D_RECT_F {
                        left: 12.0,
                        top: 8.0,
                        right: w - 12.0,
                        bottom: 28.0,
                    },
                    brush,
                    Default::default(),
                    Default::default(),
                );
                brush.SetColor(&color_f(Rgba::rgb(0xA8, 0xAE, 0xBA)));
                base_rt.DrawText(
                    &stats_w,
                    &self.formats.body,
                    &D2D_RECT_F {
                        left: 12.0,
                        top: 30.0,
                        right: w - 12.0,
                        bottom: 48.0,
                    },
                    brush,
                    Default::default(),
                    Default::default(),
                );
            }

            // Height progress bar
            let prog_r = to_rect(self.layout.progress_rect);
            let ratio = (self.snapshot.stitched_height as f32
                / self.snapshot.max_height.max(1) as f32)
                .clamp(0.0, 1.0);
            let fill_r = D2D_RECT_F {
                left: prog_r.left,
                top: prog_r.top,
                right: prog_r.left + (prog_r.right - prog_r.left) * ratio,
                bottom: prog_r.bottom,
            };
            unsafe {
                brush.SetColor(&color_f(Rgba::rgb(0x2A, 0x2B, 0x33)));
                base_rt.FillRoundedRectangle(
                    &D2D1_ROUNDED_RECT {
                        rect: prog_r,
                        radiusX: 2.5,
                        radiusY: 2.5,
                    },
                    brush,
                );
                brush.SetColor(&color_f(Rgba::rgb(0x07, 0xC1, 0x60)));
                base_rt.FillRoundedRectangle(
                    &D2D1_ROUNDED_RECT {
                        rect: fill_r,
                        radiusX: 2.5,
                        radiusY: 2.5,
                    },
                    brush,
                );
            }

            // Auto / Manual mode segmented buttons
            let draw_btn = |rect: RectI32, text: &str, bg: Rgba, fg: Rgba| {
                let rr = D2D1_ROUNDED_RECT {
                    rect: to_rect(rect),
                    radiusX: 6.0,
                    radiusY: 6.0,
                };
                let wide: Vec<u16> = text.encode_utf16().collect();
                unsafe {
                    brush.SetColor(&color_f(bg));
                    base_rt.FillRoundedRectangle(&rr, brush);
                    brush.SetColor(&color_f(fg));
                    base_rt.DrawText(
                        &wide,
                        &self.formats.btn,
                        &rr.rect,
                        brush,
                        Default::default(),
                        Default::default(),
                    );
                }
            };

            let auto_active = self.snapshot.mode == ScrollMode::Auto;
            let auto_bg = if auto_active {
                Rgba::rgb(0x07, 0xC1, 0x60)
            } else if self.hovered == Some(ScrollHudHit::AutoButton) {
                Rgba::rgb(0x32, 0x34, 0x3E)
            } else {
                Rgba::rgb(0x24, 0x25, 0x2C)
            };
            let manual_bg = if !auto_active {
                Rgba::rgb(0x07, 0xC1, 0x60)
            } else if self.hovered == Some(ScrollHudHit::ManualButton) {
                Rgba::rgb(0x32, 0x34, 0x3E)
            } else {
                Rgba::rgb(0x24, 0x25, 0x2C)
            };
            draw_btn(
                self.layout.auto_btn,
                labels.auto_mode,
                auto_bg,
                Rgba::rgb(255, 255, 255),
            );
            draw_btn(
                self.layout.manual_btn,
                labels.manual_mode,
                manual_bg,
                Rgba::rgb(255, 255, 255),
            );

            // Live stitched preview box
            let pr = to_rect(self.layout.preview_rect);
            unsafe {
                brush.SetColor(&color_f(Rgba::rgb(0x0E, 0x0E, 0x12)));
                base_rt.FillRoundedRectangle(
                    &D2D1_ROUNDED_RECT {
                        rect: pr,
                        radiusX: 6.0,
                        radiusY: 6.0,
                    },
                    brush,
                );
            }
            if let Some(bmp) = &self.preview_bmp
                && self.snapshot.preview_w > 0
                && self.snapshot.preview_h > 0
            {
                let pad = 4.0f32;
                let avail_w = (pr.right - pr.left - pad * 2.0).max(1.0);
                let avail_h = (pr.bottom - pr.top - pad * 2.0).max(1.0);
                let pw = self.snapshot.preview_w as f32;
                let ph = self.snapshot.preview_h as f32;
                let scale = (avail_w / pw).min(avail_h / ph).min(1.0);
                let dw = pw * scale;
                let dh = ph * scale;
                let dx = pr.left + (pr.right - pr.left - dw) * 0.5;
                let dy = pr.top + (pr.bottom - pr.top - dh) * 0.5;
                let dst = D2D_RECT_F {
                    left: dx,
                    top: dy,
                    right: dx + dw,
                    bottom: dy + dh,
                };
                unsafe {
                    base_rt.DrawBitmap(
                        bmp,
                        Some(&dst),
                        1.0,
                        D2D1_BITMAP_INTERPOLATION_MODE_LINEAR,
                        None,
                    );
                }
            }

            // Warning badge (when NoOverlap occurs) or mode hint
            let wr = to_rect(self.layout.warning_rect);
            if self.snapshot.no_overlap_warning {
                let warn_w: Vec<u16> = labels.no_overlap_warning.encode_utf16().collect();
                unsafe {
                    brush.SetColor(&color_f(Rgba::rgba(0xF5, 0x9E, 0x0B, 0x36)));
                    base_rt.FillRoundedRectangle(
                        &D2D1_ROUNDED_RECT {
                            rect: wr,
                            radiusX: 5.0,
                            radiusY: 5.0,
                        },
                        brush,
                    );
                    brush.SetColor(&color_f(Rgba::rgb(0xFB, 0xBF, 0x24)));
                    base_rt.DrawRoundedRectangle(
                        &D2D1_ROUNDED_RECT {
                            rect: wr,
                            radiusX: 5.0,
                            radiusY: 5.0,
                        },
                        brush,
                        1.0,
                        None,
                    );
                    base_rt.DrawText(
                        &warn_w,
                        &self.formats.small,
                        &wr,
                        brush,
                        Default::default(),
                        Default::default(),
                    );
                }
            } else {
                let hint = if auto_active {
                    labels.auto_hint
                } else {
                    labels.manual_hint
                };
                let hint_w: Vec<u16> = hint.encode_utf16().collect();
                unsafe {
                    brush.SetColor(&color_f(Rgba::rgb(0x8E, 0x94, 0xA0)));
                    base_rt.DrawText(
                        &hint_w,
                        &self.formats.small,
                        &wr,
                        brush,
                        Default::default(),
                        Default::default(),
                    );
                }
            }

            // Cancel & Finish action buttons
            let cancel_bg = if self.hovered == Some(ScrollHudHit::CancelButton) {
                Rgba::rgb(0x3A, 0x3B, 0x45)
            } else {
                Rgba::rgb(0x28, 0x29, 0x31)
            };
            let finish_bg = if self.hovered == Some(ScrollHudHit::FinishButton) {
                Rgba::rgb(0x09, 0xD6, 0x6B)
            } else {
                Rgba::rgb(0x07, 0xC1, 0x60)
            };
            draw_btn(
                self.layout.cancel_btn,
                labels.cancel,
                cancel_bg,
                Rgba::rgb(0xE5, 0xE7, 0xEB),
            );
            draw_btn(
                self.layout.finish_btn,
                labels.finish,
                finish_bg,
                Rgba::rgb(255, 255, 255),
            );

            let _ = unsafe { base_rt.EndDraw(None, None) };
        }
    }

    unsafe extern "system" fn border_wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        match msg {
            WM_ERASEBKGND => LRESULT(1),
            WM_MOUSEACTIVATE => LRESULT(MA_NOACTIVATE as isize),
            _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
        }
    }

    unsafe extern "system" fn hud_wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        let ptr = unsafe { GetWindowLongPtrW(hwnd, GWLP_USERDATA) }
            as *const Rc<RefCell<LiveScrollSession<'static>>>;
        if ptr.is_null() {
            return unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) };
        }
        let session_rc = unsafe { &*ptr };

        match msg {
            WM_ERASEBKGND => LRESULT(1),
            WM_MOUSEACTIVATE => LRESULT(MA_NOACTIVATE as isize),
            WM_PAINT => {
                if let Ok(mut st) = session_rc.try_borrow_mut() {
                    st.render();
                }
                let _ = unsafe { ValidateRect(Some(hwnd), None) };
                LRESULT(0)
            }
            WM_MOUSEMOVE => {
                let lx = (lparam.0 & 0xFFFF) as i16 as i32;
                let ly = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
                if let Ok(mut st) = session_rc.try_borrow_mut() {
                    let hit = st.layout.hit_test(lx, ly);
                    if st.hovered != hit {
                        st.hovered = hit;
                        let _ = unsafe { InvalidateRect(Some(hwnd), None, false) };
                    }
                }
                LRESULT(0)
            }
            WM_LBUTTONUP => {
                let lx = (lparam.0 & 0xFFFF) as i16 as i32;
                let ly = ((lparam.0 >> 16) & 0xFFFF) as i16 as i32;
                if let Ok(mut st) = session_rc.try_borrow_mut()
                    && let Some(hit) = st.layout.hit_test(lx, ly)
                {
                    st.handle_hit(hit);
                }
                LRESULT(0)
            }
            WM_KEYDOWN => {
                let vk = wparam.0 as u16;
                if let Ok(mut st) = session_rc.try_borrow_mut() {
                    if vk == VK_ESCAPE.0 {
                        st.finish_now(true);
                    } else if vk == VK_RETURN.0 || vk == VK_SPACE.0 {
                        st.finish_now(false);
                    } else if vk == b'M' as u16
                        && let Some(ctrl) = &mut st.controller
                    {
                        let mode = ctrl.toggle_mode();
                        st.refresh_snapshot(false);
                        st.reschedule_step_timer(match mode {
                            ScrollMode::Auto => 80,
                            ScrollMode::Manual => MANUAL_SETTLE_POLL_MS,
                        });
                        let _ = unsafe { InvalidateRect(Some(hwnd), None, false) };
                    }
                }
                LRESULT(0)
            }
            WM_TIMER => {
                if wparam.0 == TIMER_SCROLL_HOTKEY {
                    let esc =
                        (unsafe { GetAsyncKeyState(VK_ESCAPE.0 as i32) } as u16 & 0x8001) != 0;
                    let enter =
                        (unsafe { GetAsyncKeyState(VK_RETURN.0 as i32) } as u16 & 0x8001) != 0;
                    let space =
                        (unsafe { GetAsyncKeyState(VK_SPACE.0 as i32) } as u16 & 0x8001) != 0;
                    if (esc || enter || space)
                        && let Ok(mut st) = session_rc.try_borrow_mut()
                    {
                        st.finish_now(esc);
                    }
                } else if wparam.0 == TIMER_SCROLL_STEP
                    && let Ok(mut st) = session_rc.try_borrow_mut()
                {
                    st.on_step_timer();
                }
                LRESULT(0)
            }
            _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
        }
    }

    fn create_click_through_border(capture_rect: RectI32) -> Result<HWND, CaptureError> {
        let hinst = unsafe { GetModuleHandleW(None) }
            .map_err(|e| CaptureError::Overlay(format!("GetModuleHandleW: {e}")))?;
        let class_name = w!("DLAND_SCROLL_BORDER_WND");
        if BORDER_CLASS_REGISTERED.get().is_none() {
            let wc = WNDCLASSEXW {
                cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
                lpfnWndProc: Some(border_wnd_proc),
                hInstance: hinst.into(),
                lpszClassName: class_name,
                ..Default::default()
            };
            if unsafe { RegisterClassExW(&wc) } != 0 {
                let _ = BORDER_CLASS_REGISTERED.set(true);
            }
        }

        let rect = compute_border_window_rect(capture_rect, SCROLL_BORDER_PX);
        let hwnd = unsafe {
            CreateWindowExW(
                WS_EX_TOPMOST
                    | WS_EX_TOOLWINDOW
                    | WS_EX_LAYERED
                    | WS_EX_TRANSPARENT
                    | WS_EX_NOACTIVATE,
                class_name,
                w!("DLAND Scroll Border"),
                WS_POPUP,
                rect.x,
                rect.y,
                rect.width,
                rect.height,
                None,
                None,
                Some(hinst.into()),
                None,
            )
        }
        .map_err(|e| CaptureError::Overlay(format!("CreateWindowExW border: {e}")))?;

        let _ = unsafe { SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE) };

        let pixels = build_border_frame_bgra(
            rect.width as u32,
            rect.height as u32,
            SCROLL_BORDER_PX as u32,
            Rgba::rgb(0x07, 0xC1, 0x60),
        );
        update_layered_bgra(hwnd, rect, &pixels);
        let _ = unsafe { ShowWindow(hwnd, SW_SHOWNOACTIVATE) };
        Ok(hwnd)
    }

    fn update_layered_bgra(hwnd: HWND, rect: RectI32, bgra: &[u8]) {
        let w = rect.width.max(1);
        let h = rect.height.max(1);
        if bgra.len() < (w as usize) * (h as usize) * 4 {
            return;
        }
        unsafe {
            let screen_dc = GetDC(None);
            let mem_dc = CreateCompatibleDC(Some(screen_dc));
            let bmi = BITMAPINFO {
                bmiHeader: BITMAPINFOHEADER {
                    biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
                    biWidth: w,
                    biHeight: -h, // top-down DIB
                    biPlanes: 1,
                    biBitCount: 32,
                    biCompression: BI_RGB.0,
                    ..Default::default()
                },
                ..Default::default()
            };
            let mut bits: *mut c_void = std::ptr::null_mut();
            if let Ok(hbmp) =
                CreateDIBSection(Some(mem_dc), &bmi, DIB_RGB_COLORS, &mut bits, None, 0)
                && !bits.is_null()
            {
                std::ptr::copy_nonoverlapping(
                    bgra.as_ptr(),
                    bits.cast::<u8>(),
                    (w as usize) * (h as usize) * 4,
                );
                let old = SelectObject(mem_dc, hbmp.into());
                let dst_pt = POINT {
                    x: rect.x,
                    y: rect.y,
                };
                let src_pt = POINT { x: 0, y: 0 };
                let size = SIZE { cx: w, cy: h };
                let blend = BLENDFUNCTION {
                    BlendOp: AC_SRC_OVER as u8,
                    BlendFlags: 0,
                    SourceConstantAlpha: 255,
                    AlphaFormat: AC_SRC_ALPHA as u8,
                };
                let _ = UpdateLayeredWindow(
                    hwnd,
                    Some(screen_dc),
                    Some(&dst_pt),
                    Some(&size),
                    Some(mem_dc),
                    Some(&src_pt),
                    COLORREF(0),
                    Some(&blend),
                    ULW_ALPHA,
                );
                SelectObject(mem_dc, old);
                let _ = DeleteObject(hbmp.into());
            }
            let _ = DeleteDC(mem_dc);
            let _ = ReleaseDC(None, screen_dc);
        }
    }

    /// Captures a vertically scrolling region with a click-through border indicator and a
    /// topmost live preview HUD supporting Auto & Manual scroll modes.
    pub fn capture_scrolling_region(
        region: RectI32,
        monitor: Option<&MonitorDescriptor>,
        notches_per_step: i32,
        settle_ms: u64,
    ) -> Result<ScrollCaptureOutcome, CaptureError> {
        capture_scrolling_region_with_hud(
            region,
            monitor,
            notches_per_step,
            settle_ms,
            UiLanguage::En,
        )
    }

    /// Event-driven scrolling capture session with click-through border (`WDA_EXCLUDEFROMCAPTURE`)
    /// and localized Zh/En live preview side HUD (`WDA_EXCLUDEFROMCAPTURE`).
    pub fn capture_scrolling_region_with_hud(
        region: RectI32,
        monitor: Option<&MonitorDescriptor>,
        notches_per_step: i32,
        settle_ms: u64,
        language: UiLanguage,
    ) -> Result<ScrollCaptureOutcome, CaptureError> {
        if region.width < 16 || region.height < 24 {
            return Err(CaptureError::Backend(
                "scroll capture region is too small".into(),
            ));
        }

        // Clear any stale key-transition bits BEFORE starting timers so an earlier
        // Esc/Enter/Space press never aborts scrolling immediately.
        let _ = unsafe { GetAsyncKeyState(VK_ESCAPE.0 as i32) };
        let _ = unsafe { GetAsyncKeyState(VK_RETURN.0 as i32) };
        let _ = unsafe { GetAsyncKeyState(VK_SPACE.0 as i32) };

        let cx = region.x + region.width / 2;
        let cy = region.y + region.height / 2;
        let _ = unsafe { SetCursorPos(cx, cy) };

        let border_hwnd = create_click_through_border(region)?;

        let monitor_bounds = monitor.map_or(region, |m| m.work_rect);
        let layout = ScrollHudLayout::compute(region, monitor_bounds);

        let hinst = unsafe { GetModuleHandleW(None) }
            .map_err(|e| CaptureError::Overlay(format!("GetModuleHandleW: {e}")))?;
        let hud_class = w!("DLAND_SCROLL_HUD_WND");
        if HUD_CLASS_REGISTERED.get().is_none() {
            let wc = WNDCLASSEXW {
                cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
                lpfnWndProc: Some(hud_wnd_proc),
                hInstance: hinst.into(),
                hCursor: unsafe { LoadCursorW(None, IDC_ARROW) }.unwrap_or_default(),
                lpszClassName: hud_class,
                ..Default::default()
            };
            if unsafe { RegisterClassExW(&wc) } != 0 {
                let _ = HUD_CLASS_REGISTERED.set(true);
            }
        }

        let hud_hwnd = match unsafe {
            CreateWindowExW(
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                hud_class,
                w!("DLAND Scroll HUD"),
                WS_POPUP,
                layout.window_rect.x,
                layout.window_rect.y,
                layout.window_rect.width,
                layout.window_rect.height,
                None,
                None,
                Some(hinst.into()),
                None,
            )
        } {
            Ok(h) => h,
            Err(e) => {
                let _ = unsafe { DestroyWindow(border_hwnd) };
                return Err(CaptureError::Overlay(format!("CreateWindowExW HUD: {e}")));
            }
        };
        let _ = unsafe { SetWindowDisplayAffinity(hud_hwnd, WDA_EXCLUDEFROMCAPTURE) };

        let (dpi_x, dpi_y) = monitor.map_or((96, 96), |m| (m.dpi_x, m.dpi_y));
        let mut driver: BoxedScrollDriver<'_> = ScrollCaptureDriver::new(
            monitor.is_some(),
            DxgiRegionProbe {
                capturer: None,
                monitor,
                region,
            },
            Box::new(move || GdiRegionCapturer::new(region, dpi_x, dpi_y)),
        );

        let initial_frame = driver.capture_next_frame();
        let (fw, fh, fbgra, initial_hdr) = match initial_frame {
            Ok(f) => f,
            Err(e) => {
                let _ = unsafe { DestroyWindow(hud_hwnd) };
                let _ = unsafe { DestroyWindow(border_hwnd) };
                return Err(e);
            }
        };

        let Some(stitcher) = ScrollStitcher::new(fw, fh, fbgra) else {
            let _ = unsafe { DestroyWindow(hud_hwnd) };
            let _ = unsafe { DestroyWindow(border_hwnd) };
            return Err(CaptureError::Backend(
                "failed to initialize scroll stitcher".into(),
            ));
        };

        let factory: ID2D1Factory =
            match unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) } {
                Ok(f) => f,
                Err(e) => {
                    let _ = unsafe { DestroyWindow(hud_hwnd) };
                    let _ = unsafe { DestroyWindow(border_hwnd) };
                    return Err(CaptureError::Overlay(format!("D2D1CreateFactory: {e}")));
                }
            };
        let dwrite: IDWriteFactory =
            match unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) } {
                Ok(d) => d,
                Err(e) => {
                    let _ = unsafe { DestroyWindow(hud_hwnd) };
                    let _ = unsafe { DestroyWindow(border_hwnd) };
                    return Err(CaptureError::Overlay(format!("DWriteCreateFactory: {e}")));
                }
            };
        let formats = match HudFormats::new(&dwrite) {
            Ok(f) => f,
            Err(e) => {
                let _ = unsafe { DestroyWindow(hud_hwnd) };
                let _ = unsafe { DestroyWindow(border_hwnd) };
                return Err(e);
            }
        };

        let controller =
            ScrollSessionController::new(stitcher, notches_per_step, settle_ms, initial_hdr);
        let max_pw = (layout.preview_rect.width - 8).max(32) as u32;
        let max_ph = (layout.preview_rect.height - 8).max(32) as u32;
        let initial_snapshot = controller.hud_snapshot(max_pw, max_ph);

        let session = Rc::new(RefCell::new(LiveScrollSession {
            controller: Some(controller),
            driver: Some(driver),
            layout,
            language,
            hud_hwnd,
            hovered: None,
            snapshot: initial_snapshot,
            preview_dirty: true,
            step_wait_ms: 80,
            done: false,
            cancelled: false,
            factory,
            formats,
            rt: None,
            brush: None,
            preview_bmp: None,
        }));

        // SAFETY: `binding` outlives `hud_hwnd` because we clear `GWLP_USERDATA` and call
        // `DestroyWindow(hud_hwnd)` before `binding` is dropped at the end of this function.
        let binding = Box::new(Rc::clone(&session));
        let raw_ptr = &*binding as *const Rc<RefCell<LiveScrollSession<'_>>> as isize;
        unsafe {
            SetWindowLongPtrW(hud_hwnd, GWLP_USERDATA, raw_ptr);
            let _ = ShowWindow(hud_hwnd, SW_SHOWNOACTIVATE);
            let _ = InvalidateRect(Some(hud_hwnd), None, false);
            let _ = SetTimer(Some(hud_hwnd), TIMER_SCROLL_STEP, 80, None);
            let _ = SetTimer(Some(hud_hwnd), TIMER_SCROLL_HOTKEY, HOTKEY_POLL_MS, None);
        }

        let mut msg = MSG::default();
        let mut quit_code: Option<i32> = None;
        while !session.borrow().done {
            let ret = unsafe { GetMessageW(&mut msg, None, 0, 0) };
            if ret.0 == 0 {
                quit_code = Some(msg.wParam.0 as i32);
                session.borrow_mut().finish_now(true);
                break;
            }
            if ret.0 < 0 {
                session.borrow_mut().finish_now(true);
                break;
            }
            unsafe {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }

        unsafe {
            let _ = KillTimer(Some(hud_hwnd), TIMER_SCROLL_STEP);
            let _ = KillTimer(Some(hud_hwnd), TIMER_SCROLL_HOTKEY);
            SetWindowLongPtrW(hud_hwnd, GWLP_USERDATA, 0);
            let _ = DestroyWindow(hud_hwnd);
            let _ = DestroyWindow(border_hwnd);
        }
        drop(binding);

        if let Some(code) = quit_code {
            unsafe { PostQuitMessage(code) };
        }

        let mut st = session.borrow_mut();
        st.driver = None;
        let cancelled = st.cancelled;
        let controller = st.controller.take();
        drop(st);

        match controller {
            Some(ctrl) if !cancelled && ctrl.status() != ScrollSessionStatus::Cancelled => {
                let (width, height, bgra, frames_merged, was_hdr_tonemapped) = ctrl.finish();
                Ok(ScrollCaptureOutcome::Completed {
                    width,
                    height,
                    bgra,
                    frames_merged,
                    was_hdr_tonemapped,
                })
            }
            _ => Ok(ScrollCaptureOutcome::Cancelled),
        }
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

    #[test]
    fn hud_layout_places_right_left_and_clamped_and_hit_tests_all_buttons() {
        let mon = RectI32::new(0, 0, 1920, 1080);
        // Right side has plenty of space
        let cap_center = RectI32::new(400, 120, 600, 700);
        let layout_r = ScrollHudLayout::compute(cap_center, mon);
        assert!(layout_r.window_rect.x >= cap_center.right());
        assert!(layout_r.window_rect.right() <= mon.right());

        // Right side blocked -> falls back to left side
        let cap_right = RectI32::new(1400, 120, 500, 700);
        let layout_l = ScrollHudLayout::compute(cap_right, mon);
        assert!(layout_l.window_rect.right() <= cap_right.x);
        assert!(layout_l.window_rect.x >= mon.x);

        // Full-width capture -> clamps inside monitor bounds
        let cap_full = RectI32::new(0, 0, 1920, 1080);
        let layout_clamped = ScrollHudLayout::compute(cap_full, mon);
        assert!(layout_clamped.window_rect.x >= mon.x);
        assert!(layout_clamped.window_rect.right() <= mon.right());

        // Hit-test every interactive button + non-button area
        let center = |r: RectI32| (r.x + r.width / 2, r.y + r.height / 2);
        let (ax, ay) = center(layout_r.auto_btn);
        let (mx, my) = center(layout_r.manual_btn);
        let (fx, fy) = center(layout_r.finish_btn);
        let (cx, cy) = center(layout_r.cancel_btn);
        assert_eq!(layout_r.hit_test(ax, ay), Some(ScrollHudHit::AutoButton));
        assert_eq!(layout_r.hit_test(mx, my), Some(ScrollHudHit::ManualButton));
        assert_eq!(layout_r.hit_test(fx, fy), Some(ScrollHudHit::FinishButton));
        assert_eq!(layout_r.hit_test(cx, cy), Some(ScrollHudHit::CancelButton));
        assert_eq!(layout_r.hit_test(2, 2), None);

        // Localized labels (Zh & En)
        let zh = ScrollHudLabels::for_language(UiLanguage::Zh);
        let en = ScrollHudLabels::for_language(UiLanguage::En);
        assert!(!zh.title.is_empty() && !en.title.is_empty());
        assert_ne!(zh.auto_mode, en.auto_mode);
        assert_ne!(zh.manual_mode, en.manual_mode);
        assert_ne!(zh.finish, en.finish);
        assert_ne!(zh.cancel, en.cancel);
        assert_ne!(zh.no_overlap_warning, en.no_overlap_warning);
    }

    #[test]
    fn border_rect_and_premultiplied_frame_bgra_have_transparent_interior() {
        let cap = RectI32::new(100, 200, 300, 400);
        let br = compute_border_window_rect(cap, SCROLL_BORDER_PX);
        assert_eq!(br, RectI32::new(97, 197, 306, 406));

        assert!(build_border_frame_bgra(0, 10, 3, Rgba::rgb(7, 193, 96)).is_empty());
        let bgra = build_border_frame_bgra(20, 16, 2, Rgba::rgba(0x07, 0xC1, 0x60, 0xFF));
        assert_eq!(bgra.len(), 20 * 16 * 4);
        // Top-left border pixel is opaque green
        assert_eq!(&bgra[0..4], &[0x60, 0xC1, 0x07, 0xFF]);
        // Center interior pixel is completely transparent (alpha == 0)
        let center_off = (8 * 20 + 10) * 4;
        assert_eq!(&bgra[center_off..center_off + 4], &[0, 0, 0, 0]);
    }

    #[test]
    fn frames_settled_ignores_scrollbar_and_detects_content_motion() {
        let w = 140usize;
        let h = 160usize;
        let f0 = render_synthetic_viewport(w, h, 0, 16, 0);
        let f1 = render_synthetic_viewport(w, h, 50, 16, 0);
        assert!(frames_settled(&f0, &f0, w as u32, h as u32));
        assert!(!frames_settled(&f0, &f1, w as u32, h as u32));
        assert!(!frames_settled(&f0[..10], &f0, w as u32, h as u32));
        assert!(!frames_settled(&f0, &f0, 0, h as u32));
    }

    #[test]
    fn scroll_session_controller_auto_mode_and_manual_mode_settle_and_warning() {
        let w = 140usize;
        let h = 160usize;
        let f0 = render_synthetic_viewport(w, h, 0, 16, 0);
        let f1 = render_synthetic_viewport(w, h, 60, 16, 0);
        let f2 = render_synthetic_viewport(w, h, 120, 16, 0);
        let f3 = render_synthetic_viewport(w, h, 180, 16, 0);
        let unrelated = vec![77u8; w * h * 4];

        let stitcher = ScrollStitcher::new(w as u32, h as u32, f0.clone()).unwrap();
        let (pw, ph, pbgra) = stitcher.preview_thumbnail(120, 120);
        assert!(pw > 0 && ph > 0 && pbgra.len() == (pw * ph * 4) as usize);

        let mut ctrl = ScrollSessionController::new(stitcher, 3, 220, false);
        assert_eq!(ctrl.mode(), ScrollMode::Auto);
        assert_eq!(ctrl.status(), ScrollSessionStatus::Running);
        assert!(!ctrl.no_overlap_warning());

        // Auto tick 1: SendWheelDown, tick 2: CaptureNow
        assert_eq!(
            ctrl.on_timer_tick(),
            ScrollStepAction::SendWheelDown {
                notches: 3,
                wait_ms: 220
            }
        );
        assert_eq!(
            ctrl.on_timer_tick(),
            ScrollStepAction::CaptureNow { next_wait_ms: 220 }
        );
        let (act, dirty) = ctrl.on_captured_frame(w as u32, h as u32, f1.clone(), true);
        assert_eq!(act, ScrollStepAction::None);
        assert!(dirty);
        assert_eq!(ctrl.frames_merged(), 2);
        assert_eq!(ctrl.stitched_height(), 220);

        // Switch to Manual mode: never emits SendWheelDown
        assert_eq!(ctrl.toggle_mode(), ScrollMode::Manual);
        assert!(!ctrl.set_mode(ScrollMode::Manual));
        assert_eq!(
            ctrl.on_timer_tick(),
            ScrollStepAction::CaptureNow {
                next_wait_ms: MANUAL_SETTLE_POLL_MS
            }
        );

        // Stationary frame in manual mode does not finish or dirty preview
        let (act_same, dirty_same) = ctrl.on_captured_frame(w as u32, h as u32, f1.clone(), false);
        assert_eq!(act_same, ScrollStepAction::None);
        assert!(!dirty_same);
        assert_eq!(ctrl.status(), ScrollSessionStatus::Running);

        // Moving frame (sample 1 = f2, sample 2 = unrelated -> unsettled; sample 3 = unrelated -> settled NoOverlap)
        let (a1, d1) = ctrl.on_captured_frame(w as u32, h as u32, f2.clone(), false);
        assert_eq!((a1, d1), (ScrollStepAction::None, false));
        let (a2, d2) = ctrl.on_captured_frame(w as u32, h as u32, unrelated.clone(), false);
        assert_eq!((a2, d2), (ScrollStepAction::None, false));
        let (a3, d3) = ctrl.on_captured_frame(w as u32, h as u32, unrelated, false);
        // Non-blocking NoOverlap warning in Manual mode: stays Running!
        assert_eq!((a3, d3), (ScrollStepAction::None, false));
        assert!(ctrl.no_overlap_warning());
        assert_eq!(ctrl.status(), ScrollSessionStatus::Running);

        // User slows down: two consecutive settled f2 samples merge and clear warning badge
        let _ = ctrl.on_captured_frame(w as u32, h as u32, f2.clone(), false);
        let (a4, d4) = ctrl.on_captured_frame(w as u32, h as u32, f2.clone(), false);
        assert_eq!(a4, ScrollStepAction::None);
        assert!(d4);
        assert!(!ctrl.no_overlap_warning());
        assert_eq!(ctrl.frames_merged(), 3);
        assert_eq!(ctrl.stitched_height(), 280);

        // HUD snapshot reflects updated height & preview
        let snap = ctrl.hud_snapshot(140, 180);
        assert_eq!(snap.mode, ScrollMode::Manual);
        assert_eq!(snap.frames_merged, 3);
        assert_eq!(snap.stitched_height, 280);
        assert_eq!(snap.max_height, MAX_STITCH_HEIGHT);
        assert!(!snap.no_overlap_warning);
        assert!(snap.preview_w > 0 && snap.preview_h > 0);

        // Toggle back to Auto and finish on consecutive EndReached
        assert_eq!(ctrl.toggle_mode(), ScrollMode::Auto);
        let (a5, d5) = ctrl.on_captured_frame(w as u32, h as u32, f3.clone(), false);
        assert_eq!(a5, ScrollStepAction::None);
        assert!(d5);
        assert_eq!(
            ctrl.on_captured_frame(w as u32, h as u32, f3.clone(), false),
            (ScrollStepAction::None, false)
        );
        assert_eq!(
            ctrl.on_captured_frame(w as u32, h as u32, f3, false),
            (ScrollStepAction::Finish, false)
        );
        assert_eq!(ctrl.status(), ScrollSessionStatus::Finished);
        assert_eq!(ctrl.on_timer_tick(), ScrollStepAction::Finish);

        let (fw, fh, bgra, merged, any_hdr) = ctrl.finish();
        assert_eq!(fw, w as u32);
        assert_eq!(fh, 340);
        assert_eq!(merged, 4);
        assert!(any_hdr);
        assert_eq!(bgra.len(), (fw * fh * 4) as usize);
    }

    #[test]
    fn scroll_session_controller_handles_cancel_finish_mismatch_and_auto_miss() {
        let w = 140usize;
        let h = 160usize;
        let f0 = render_synthetic_viewport(w, h, 0, 16, 0);
        let unrelated = vec![42u8; w * h * 4];

        // 1. Cancel transition
        let mut c1 = ScrollSessionController::new(
            ScrollStitcher::new(w as u32, h as u32, f0.clone()).unwrap(),
            3,
            220,
            false,
        );
        c1.request_cancel();
        assert_eq!(c1.status(), ScrollSessionStatus::Cancelled);
        assert_eq!(c1.on_timer_tick(), ScrollStepAction::Cancel);
        assert_eq!(
            c1.on_captured_frame(w as u32, h as u32, f0.clone(), false),
            (ScrollStepAction::Cancel, false)
        );

        // 2. Dimension mismatch finishes cleanly
        let mut c2 = ScrollSessionController::new(
            ScrollStitcher::new(w as u32, h as u32, f0.clone()).unwrap(),
            3,
            220,
            false,
        );
        assert_eq!(
            c2.on_captured_frame(w as u32 + 4, h as u32, f0.clone(), false),
            (ScrollStepAction::Finish, false)
        );
        assert_eq!(c2.status(), ScrollSessionStatus::Finished);

        // 3. Auto mode consecutive NoOverlap sets warning and finishes on 2nd miss
        let mut c3 = ScrollSessionController::new(
            ScrollStitcher::new(w as u32, h as u32, f0.clone()).unwrap(),
            3,
            220,
            false,
        );
        assert_eq!(
            c3.on_captured_frame(w as u32, h as u32, unrelated.clone(), false),
            (ScrollStepAction::None, false)
        );
        assert!(c3.no_overlap_warning());
        assert_eq!(
            c3.on_captured_frame(w as u32, h as u32, unrelated, false),
            (ScrollStepAction::Finish, false)
        );

        // 4. Manual request_finish
        let mut c4 = ScrollSessionController::new(
            ScrollStitcher::new(w as u32, h as u32, f0).unwrap(),
            3,
            220,
            false,
        );
        c4.request_finish();
        assert_eq!(c4.on_timer_tick(), ScrollStepAction::Finish);
    }

    #[test]
    fn incremental_preview_strip_matches_fresh_rebuild_with_sticky_footer_and_wide_fallback() {
        let w = 320usize; // > PREVIEW_STRIP_MAX_W (256) so incremental strip is active
        let h = 180usize;
        let sticky_top = 16usize;
        let sticky_bot = 18usize;
        let step_dy = 53usize; // non-divisible scroll delta

        let f0 = render_synthetic_viewport(w, h, 0, sticky_top, sticky_bot);
        let f1 = render_synthetic_viewport(w, h, step_dy, sticky_top, sticky_bot);
        let f2 = render_synthetic_viewport(w, h, step_dy * 2, sticky_top, sticky_bot);
        let f3 = render_synthetic_viewport(w, h, step_dy * 3, sticky_top, sticky_bot);

        let mut stitcher = ScrollStitcher::new(w as u32, h as u32, f0).unwrap();
        assert_eq!(stitcher.preview_strip_w, PREVIEW_STRIP_MAX_W);
        assert!(stitcher.preview_strip_h > 0);

        for (step, frame) in [&f1, &f2, &f3].into_iter().enumerate() {
            let outcome = stitcher.push_frame(frame);
            assert!(
                matches!(outcome, StitchOutcome::Appended { .. }),
                "step {} expected Appended, got {:?}",
                step + 1,
                outcome
            );
            assert!(
                stitcher.sticky_footer_rows > 0,
                "step {} expected sticky footer detection",
                step + 1
            );

            // Rebuilding the preview strip from scratch on the current stitched buffer must
            // produce bit-for-bit identical strip dimensions and pixels.
            let mut fresh = stitcher.clone();
            fresh.preview_strip.clear();
            fresh.preview_strip_h = 0;
            fresh.rebuild_preview_strip_from(0);
            assert_eq!(stitcher.preview_strip_h, fresh.preview_strip_h);
            assert_eq!(stitcher.preview_strip, fresh.preview_strip);

            // Requesting max_w <= preview_strip_w uses the incremental strip.
            let (pw, ph, pbgra) = stitcher.preview_thumbnail(200, 260);
            assert!(pw > 0 && ph > 0 && pw <= 200 && ph <= 260);
            assert_eq!(pbgra.len(), (pw * ph * 4) as usize);
            let direct_from_strip = crate::compositor::downscale_bgra_box(
                &fresh.preview_strip,
                fresh.preview_strip_w,
                fresh.preview_strip_h,
                200,
                260,
            );
            assert_eq!((pw, ph, pbgra), direct_from_strip);

            // Requesting max_w > preview_strip_w falls back to full-resolution self.stitched.
            let fallback = stitcher.preview_thumbnail(300, 300);
            let direct_from_stitched = crate::compositor::downscale_bgra_box(
                &stitcher.stitched,
                stitcher.width,
                stitcher.stitched_height,
                300,
                300,
            );
            assert_eq!(fallback, direct_from_stitched);
        }
    }

    #[test]
    fn incremental_preview_strip_handles_max_stitch_height_cap() {
        let w = 320usize;
        let h = 2048usize;
        let step_dy = 1500usize;

        let f0 = render_synthetic_viewport(w, h, 0, 0, 0);
        let mut stitcher = ScrollStitcher::new(w as u32, h as u32, f0).unwrap();
        let mut hit_cap = false;
        for step in 1..=15 {
            let f = render_synthetic_viewport(w, h, step * step_dy, 0, 0);
            match stitcher.push_frame(&f) {
                StitchOutcome::Appended { .. } => {}
                StitchOutcome::HeightLimitReached => {
                    hit_cap = true;
                    break;
                }
                other => panic!("unexpected outcome at step {step}: {other:?}"),
            }
        }
        assert!(hit_cap, "expected to reach MAX_STITCH_HEIGHT");
        assert_eq!(stitcher.height(), MAX_STITCH_HEIGHT);

        let mut fresh = stitcher.clone();
        fresh.preview_strip.clear();
        fresh.preview_strip_h = 0;
        fresh.rebuild_preview_strip_from(0);
        assert_eq!(stitcher.preview_strip_h, fresh.preview_strip_h);
        assert_eq!(stitcher.preview_strip, fresh.preview_strip);

        let (pw, ph, pbgra) = stitcher.preview_thumbnail(180, 240);
        assert!(pw > 0 && ph > 0 && pw <= 180 && ph <= 240);
        assert_eq!(pbgra.len(), (pw * ph * 4) as usize);
    }
}
