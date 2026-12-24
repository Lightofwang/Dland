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

        let mut best_dy = 0usize;
        let mut best_mad = f32::INFINITY;
        for cand_y in content_top..=max_cand_y {
            let mad = region_mad(
                &self.prev_frame,
                next_frame,
                w,
                probe_prev_y,
                cand_y,
                probe_h,
                x_start,
                x_end,
                x_step,
            );
            if mad < best_mad {
                best_mad = mad;
                best_dy = probe_prev_y - cand_y;
            }
        }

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
) -> f32 {
    if rows == 0 {
        return 0.0;
    }
    let y_step = if rows > 64 { 2 } else { 1 };
    let mut sum = 0.0f32;
    let mut n = 0usize;
    for r in (0..rows).step_by(y_step) {
        sum += row_mad(a, b, w, ya0 + r, yb0 + r, x_start, x_end, x_step);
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
    use crate::dxgi::{DxgiCaptureBackend, capture_monitor_gdi};
    use crate::scrolling::{MAX_SCROLL_FRAMES, ScrollStitcher, StitchOutcome};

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
    ) -> Result<(u32, u32, Vec<u8>, bool), CaptureError> {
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

        let mut backend = DxgiCaptureBackend::new();
        let (fw, fh, fbgra, mut any_hdr) = capture_region_frame(&mut backend, monitor, region)?;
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
            let (nw, nh, nbgra, hdr) = match capture_region_frame(&mut backend, monitor, region) {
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
}
