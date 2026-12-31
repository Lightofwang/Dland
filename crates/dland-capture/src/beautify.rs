//! One-click screenshot beautification frame compositor (gradient canvas, soft drop shadow,
//! anti-aliased rounded card corners, and optional macOS-style window title bar chrome).
//!
//! Pure cross-platform BGRA8 implementation so unit tests verify pixel output on both
//! Linux and Windows with zero external image dependencies.

use dland_core::annotation::Rgba;

/// Built-in gradient backdrop presets for one-click screenshot beautification.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum BeautifyPreset {
    #[default]
    Sunset,
    Ocean,
    Lavender,
    Graphite,
}

impl BeautifyPreset {
    pub const ALL: &'static [Self] = &[Self::Sunset, Self::Ocean, Self::Lavender, Self::Graphite];

    pub fn next(self) -> Self {
        match self {
            Self::Sunset => Self::Ocean,
            Self::Ocean => Self::Lavender,
            Self::Lavender => Self::Graphite,
            Self::Graphite => Self::Sunset,
        }
    }

    pub fn gradient_stops(self) -> (Rgba, Rgba, Rgba) {
        match self {
            Self::Sunset => (
                Rgba::rgb(0xFF, 0x7A, 0x59),
                Rgba::rgb(0xD9, 0x46, 0x8F),
                Rgba::rgb(0x4F, 0x46, 0xE5),
            ),
            Self::Ocean => (
                Rgba::rgb(0x0E, 0xA5, 0xE9),
                Rgba::rgb(0x25, 0x63, 0xEB),
                Rgba::rgb(0x1E, 0x1B, 0x4B),
            ),
            Self::Lavender => (
                Rgba::rgb(0xA7, 0x8B, 0xFA),
                Rgba::rgb(0xEC, 0x48, 0x99),
                Rgba::rgb(0xFB, 0x92, 0x3C),
            ),
            Self::Graphite => (
                Rgba::rgb(0x3F, 0x3F, 0x46),
                Rgba::rgb(0x27, 0x27, 0x2A),
                Rgba::rgb(0x18, 0x18, 0x1B),
            ),
        }
    }

    pub fn label_zh(self) -> &'static str {
        match self {
            Self::Sunset => "落日渐变",
            Self::Ocean => "深海蓝",
            Self::Lavender => "暮光紫",
            Self::Graphite => "石墨黑",
        }
    }

    pub fn label_en(self) -> &'static str {
        match self {
            Self::Sunset => "Sunset",
            Self::Ocean => "Ocean",
            Self::Lavender => "Lavender",
            Self::Graphite => "Graphite",
        }
    }
}

/// Parameters controlling the beautified screenshot card framing.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct BeautifyOptions {
    pub preset: BeautifyPreset,
    pub padding_px: u32,
    pub corner_radius: f32,
    pub show_window_dots: bool,
    pub shadow_radius: u32,
    pub shadow_offset_y: i32,
    pub shadow_alpha: f32,
}

impl Default for BeautifyOptions {
    fn default() -> Self {
        Self {
            preset: BeautifyPreset::Sunset,
            padding_px: 44,
            corner_radius: 12.0,
            show_window_dots: true,
            shadow_radius: 18,
            shadow_offset_y: 12,
            shadow_alpha: 0.44,
        }
    }
}

/// Evaluates the signed distance from point `(px, py)` to a rounded rectangle `[0, w] × [0, h]`.
/// Negative inside, `0` on boundary, positive outside.
#[inline]
fn rounded_rect_sdf(px: f32, py: f32, w: f32, h: f32, radius: f32) -> f32 {
    let r = radius.min(w * 0.5).min(h * 0.5).max(0.0);
    let qx = (px - w * 0.5).abs() - (w * 0.5 - r);
    let qy = (py - h * 0.5).abs() - (h * 0.5 - r);
    let outside = (qx.max(0.0).powi(2) + qy.max(0.0).powi(2)).sqrt();
    let inside = qx.max(qy).min(0.0);
    outside + inside - r
}

#[inline]
fn lerp_u8(a: u8, b: u8, t: f32) -> u8 {
    let t = t.clamp(0.0, 1.0);
    ((a as f32) + ((b as f32) - (a as f32)) * t)
        .round()
        .clamp(0.0, 255.0) as u8
}

#[inline]
fn sample_gradient(stops: (Rgba, Rgba, Rgba), t: f32) -> Rgba {
    let t = t.clamp(0.0, 1.0);
    if t <= 0.5 {
        let u = t * 2.0;
        Rgba::rgb(
            lerp_u8(stops.0.r, stops.1.r, u),
            lerp_u8(stops.0.g, stops.1.g, u),
            lerp_u8(stops.0.b, stops.1.b, u),
        )
    } else {
        let u = (t - 0.5) * 2.0;
        Rgba::rgb(
            lerp_u8(stops.1.r, stops.2.r, u),
            lerp_u8(stops.1.g, stops.2.g, u),
            lerp_u8(stops.1.b, stops.2.b, u),
        )
    }
}

#[inline]
fn blend_over_bgra(dst: &mut [u8], r: u8, g: u8, b: u8, a: f32) {
    let a = a.clamp(0.0, 1.0);
    if a <= 0.0 {
        return;
    }
    let inv = 1.0 - a;
    dst[0] = ((b as f32) * a + (dst[0] as f32) * inv)
        .round()
        .clamp(0.0, 255.0) as u8;
    dst[1] = ((g as f32) * a + (dst[1] as f32) * inv)
        .round()
        .clamp(0.0, 255.0) as u8;
    dst[2] = ((r as f32) * a + (dst[2] as f32) * inv)
        .round()
        .clamp(0.0, 255.0) as u8;
    dst[3] = 255;
}

/// Fast separable two-pass box blur on a single-channel `f32` mask (approximates Gaussian shadow).
///
/// Reuses caller-provided `tmp` (`w * h`) and `col_acc` (`w`) scratch slices so consecutive
/// blur passes avoid repeated multi-megabyte heap allocations, and scans vertically in
/// row-major order to keep cache lines sequential.
fn blur_mask_box(
    mask: &mut [f32],
    tmp: &mut [f32],
    col_acc: &mut [f32],
    w: usize,
    h: usize,
    radius: usize,
) {
    let total = w.saturating_mul(h);
    if radius == 0
        || w == 0
        || h == 0
        || mask.len() < total
        || tmp.len() < total
        || col_acc.len() < w
    {
        return;
    }
    let r = radius.min(64);
    let inv_span = 1.0 / ((2 * r + 1) as f32);
    let r_plus_1 = (r + 1) as f32;

    // Horizontal pass (row-major, split into left/interior/right spans to remove inner clamps)
    for y in 0..h {
        let row = y * w;
        let src = &mask[row..row + w];
        let dst = &mut tmp[row..row + w];
        let mut acc = src[0] * r_plus_1;
        for dx in 1..=r {
            acc += src[dx.min(w - 1)];
        }
        if w > 2 * r + 1 {
            let first = src[0];
            let last = src[w - 1];
            let right_start = w - r - 1;
            for x in 0..=r {
                dst[x] = acc * inv_span;
                acc += src[x + r + 1] - first;
            }
            for x in (r + 1)..right_start {
                dst[x] = acc * inv_span;
                acc += src[x + r + 1] - src[x - r];
            }
            for x in right_start..w {
                dst[x] = acc * inv_span;
                acc += last - src[x - r];
            }
        } else {
            let max_x = (w - 1) as isize;
            let ri = r as isize;
            for (x, out_val) in dst.iter_mut().enumerate() {
                *out_val = acc * inv_span;
                let rem = (x as isize - ri).clamp(0, max_x) as usize;
                let add = (x as isize + ri + 1).clamp(0, max_x) as usize;
                acc += src[add] - src[rem];
            }
        }
    }

    // Vertical pass (row-major sliding accumulator over column sums)
    let col = &mut col_acc[..w];
    let first_row = &tmp[..w];
    for x in 0..w {
        col[x] = first_row[x] * r_plus_1;
    }
    for dy in 1..=r {
        let sy = dy.min(h - 1);
        let src_row = &tmp[sy * w..(sy + 1) * w];
        for x in 0..w {
            col[x] += src_row[x];
        }
    }

    let max_y = (h - 1) as isize;
    let ri = r as isize;
    for y in 0..h {
        let rem_y = (y as isize - ri).clamp(0, max_y) as usize;
        let add_y = (y as isize + ri + 1).clamp(0, max_y) as usize;
        let dst_row = &mut mask[y * w..(y + 1) * w];
        let rem_row = &tmp[rem_y * w..(rem_y + 1) * w];
        let add_row = &tmp[add_y * w..(add_y + 1) * w];
        for x in 0..w {
            let v = col[x];
            dst_row[x] = v * inv_span;
            col[x] = v + add_row[x] - rem_row[x];
        }
    }
}

/// Computes the expected output `(out_width, out_height)` of [`apply_beautify_frame`]
/// for a screenshot of `width × height` with `options`.
pub fn beautify_output_dimensions(
    width: u32,
    height: u32,
    options: &BeautifyOptions,
) -> (u32, u32) {
    if width == 0 || height == 0 {
        return (width, height);
    }
    let min_side = width.min(height);
    let pad = if min_side < 80 {
        options.padding_px.clamp(12, 20)
    } else {
        options.padding_px.clamp(12, 128)
    };
    let header_h: u32 = if options.show_window_dots && width >= 96 {
        28
    } else {
        0
    };
    let out_w = width.saturating_add(pad.saturating_mul(2));
    let out_h = height
        .saturating_add(header_h)
        .saturating_add(pad.saturating_mul(2));
    if out_w > 16_384 || out_h > 16_384 {
        return (width, height);
    }
    (out_w, out_h)
}

/// Returns the strictly interior horizontal range `[start, end)` within card row `cy`
/// where `rounded_rect_sdf <= -1.5 < -1.2`, guaranteeing `cov == 1.0` and no 1px inner stroke.
#[inline]
fn card_interior_x_range(cy: u32, card_w: u32, card_h: u32, r_ceil: u32) -> (u32, u32) {
    if cy < 1 || cy + 1 >= card_h {
        return (0, 0);
    }
    let margin = if cy < r_ceil || cy + r_ceil >= card_h {
        r_ceil
    } else {
        1
    };
    let end = card_w.saturating_sub(margin);
    if margin < end { (margin, end) } else { (0, 0) }
}

const WINDOW_DOTS: [(f32, Rgba); 3] = [
    (16.0f32, Rgba::rgb(0xFF, 0x5F, 0x56)),
    (34.0f32, Rgba::rgb(0xFF, 0xBD, 0x2E)),
    (52.0f32, Rgba::rgb(0x27, 0xC9, 0x3F)),
];
/// Maximum card-local `cx` where any traffic-light window dot (`dot_cx <= 52`, radius `5.4`)
/// can have non-zero coverage.
const WINDOW_DOTS_MAX_CX: u32 = 60;

#[inline]
#[allow(clippy::too_many_arguments)]
fn render_card_boundary_pixel(
    out: &mut [u8],
    bgra: &[u8],
    width: usize,
    ow: usize,
    card_x: u32,
    oy: usize,
    cx: u32,
    cy: u32,
    card_wf: f32,
    card_hf: f32,
    radius: f32,
    header_h: u32,
    header_bg: Rgba,
) {
    let lx = cx as f32 + 0.5;
    let ly = cy as f32 + 0.5;
    let sd = rounded_rect_sdf(lx, ly, card_wf, card_hf, radius);
    if sd >= 0.75 {
        return;
    }
    let cov = (0.75 - sd).clamp(0.0, 1.0);
    let ox = (card_x + cx) as usize;
    let dst_off = (oy * ow + ox) * 4;

    if cy < header_h {
        let mut r = header_bg.r;
        let mut g = header_bg.g;
        let mut b = header_bg.b;
        if cy + 1 == header_h {
            r = r.saturating_add(16);
            g = g.saturating_add(16);
            b = b.saturating_add(16);
        }
        blend_over_bgra(&mut out[dst_off..dst_off + 4], r, g, b, cov);

        if cx <= WINDOW_DOTS_MAX_CX {
            let dot_cy = header_h as f32 * 0.5;
            for &(dot_cx, col) in &WINDOW_DOTS {
                let dist = ((lx - dot_cx).powi(2) + (ly - dot_cy).powi(2)).sqrt();
                let dot_cov = (5.4 - dist).clamp(0.0, 1.0) * cov;
                if dot_cov > 0.01 {
                    blend_over_bgra(&mut out[dst_off..dst_off + 4], col.r, col.g, col.b, dot_cov);
                }
            }
        }
    } else {
        let sy = (cy - header_h) as usize;
        let sx = cx as usize;
        let src_off = (sy * width + sx) * 4;
        let src_a = (bgra[src_off + 3] as f32) / 255.0;
        let eff_a = cov * src_a;
        if eff_a > 0.001 {
            blend_over_bgra(
                &mut out[dst_off..dst_off + 4],
                bgra[src_off + 2],
                bgra[src_off + 1],
                bgra[src_off],
                eff_a,
            );
        }
    }

    // Subtle 1px inner highlight stroke on rounded card boundary
    if sd > -1.2 && sd < 0.35 {
        let stroke_a = (1.0 - ((sd + 0.425).abs() / 0.8)).clamp(0.0, 1.0) * 0.22;
        blend_over_bgra(&mut out[dst_off..dst_off + 4], 255, 255, 255, stroke_a);
    }
}

/// Builds a small top-left corner shadow mask patch and runs two passes of separable box blur.
///
/// The patch has dimensions `(ext_x + inner_span + 1) × (ext_y + inner_span + 1)`, where:
/// - `ext_x` / `ext_y` are the exterior margin extents (`<= 2 * pass_r + 1`),
/// - `inner_span = r_ceil + 2 * pass_r` is the distance into the card where the rounded corner
///   and two-pass blur reach their steady-state 1D straight-edge profile.
#[allow(clippy::too_many_arguments)]
fn build_shadow_corner_patch(
    ext_x: usize,
    ext_y: usize,
    inner_span: usize,
    r_ceil: usize,
    card_wf: f32,
    card_hf: f32,
    radius: f32,
    pass_r: usize,
) -> (usize, usize, Vec<f32>) {
    let pw = ext_x + inner_span + 1;
    let ph = ext_y + inner_span + 1;
    let mut patch = vec![0.0f32; pw * ph];

    for dy in 0..=inner_span {
        let py = ext_y + dy;
        let row = py * pw;
        let ly = dy as f32 + 0.5;
        let fill_start = if dy >= r_ceil { 0 } else { r_ceil };
        for dx in 0..fill_start.min(inner_span + 1) {
            let lx = dx as f32 + 0.5;
            let sd = rounded_rect_sdf(lx, ly, card_wf, card_hf, radius);
            if sd < 0.5 {
                patch[row + ext_x + dx] = (0.5 - sd).clamp(0.0, 1.0);
            }
        }
        if fill_start <= inner_span {
            patch[row + ext_x + fill_start..row + pw].fill(1.0);
        }
    }

    let mut blur_tmp = vec![0.0f32; pw * ph];
    let mut col_acc = vec![0.0f32; pw];
    blur_mask_box(&mut patch, &mut blur_tmp, &mut col_acc, pw, ph, pass_r);
    blur_mask_box(&mut patch, &mut blur_tmp, &mut col_acc, pw, ph, pass_r);
    (pw, ph, patch)
}

#[inline]
#[allow(clippy::too_many_arguments)]
fn blend_shadow_row_range(
    out: &mut [u8],
    row_idx: usize,
    x_start: usize,
    x_end: usize,
    sh_x_start: usize,
    left_mid_end: usize,
    right_mid_start: usize,
    sh_x_end: usize,
    patch_row: &[f32],
    sa: f32,
) {
    if x_start >= x_end {
        return;
    }

    // Left corner / left edge band
    let l0 = x_start.max(sh_x_start);
    let l1 = x_end.min(left_mid_end);
    for x in l0..l1 {
        let a = patch_row[x - sh_x_start] * sa;
        if a > 0.002 {
            let off = (row_idx + x) * 4;
            blend_over_bgra(&mut out[off..off + 4], 8, 10, 18, a);
        }
    }

    // Middle 1D straight-edge / interior band (constant shadow alpha across x)
    let m0 = x_start.max(left_mid_end);
    let m1 = x_end.min(right_mid_start);
    if m0 < m1 {
        let a = patch_row[patch_row.len() - 1] * sa;
        if a > 0.002 {
            for x in m0..m1 {
                let off = (row_idx + x) * 4;
                blend_over_bgra(&mut out[off..off + 4], 8, 10, 18, a);
            }
        }
    }

    // Mirrored right corner / right edge band
    let r0 = x_start.max(right_mid_start);
    let r1 = x_end.min(sh_x_end);
    for x in r0..r1 {
        let a = patch_row[sh_x_end - 1 - x] * sa;
        if a > 0.002 {
            let off = (row_idx + x) * 4;
            blend_over_bgra(&mut out[off..off + 4], 8, 10, 18, a);
        }
    }
}

/// Applies the blurred rounded-rectangle drop shadow using nine-slice symmetry when the card
/// is large enough that opposite-edge blurs cannot interact; otherwise falls back to the full
/// canvas two-pass box blur.
#[allow(clippy::too_many_arguments)]
fn apply_drop_shadow(
    out: &mut [u8],
    ow: usize,
    oh: usize,
    card_x: i32,
    card_y: i32,
    card_w: u32,
    card_h: u32,
    card_wf: f32,
    card_hf: f32,
    radius: f32,
    r_ceil: u32,
    options: &BeautifyOptions,
    opaque_skip_range: impl Fn(usize) -> (usize, usize),
) {
    let sh_y0 = card_y + options.shadow_offset_y;
    let pass_r = (options.shadow_radius as usize / 2).clamp(1, 64);
    let sa = options.shadow_alpha.clamp(0.0, 0.85);

    let blur_span = 2 * pass_r;
    let inner_span = r_ceil as usize + blur_span;
    let top_margin = sh_y0;
    let bot_margin = oh as i32 - (sh_y0 + card_h as i32);

    if top_margin >= 0
        && bot_margin >= 0
        && (card_w as usize) > 2 * inner_span
        && (card_h as usize) > 2 * inner_span
    {
        let pad_x = card_x as usize;
        let max_ext = blur_span + 1;
        let ext_x = pad_x.min(max_ext);
        let ext_top = (top_margin as usize).min(max_ext);
        let ext_bot = (bot_margin as usize).min(max_ext);

        let (pw, ph_top, top_patch) = build_shadow_corner_patch(
            ext_x,
            ext_top,
            inner_span,
            r_ceil as usize,
            card_wf,
            card_hf,
            radius,
            pass_r,
        );
        let bot_patch_owned = if ext_bot == ext_top {
            None
        } else {
            Some(
                build_shadow_corner_patch(
                    ext_x,
                    ext_bot,
                    inner_span,
                    r_ceil as usize,
                    card_wf,
                    card_hf,
                    radius,
                    pass_r,
                )
                .2,
            )
        };
        let bot_patch = bot_patch_owned.as_deref().unwrap_or(&top_patch);

        let sh_x_start = pad_x - ext_x;
        let left_mid_end = pad_x + inner_span;
        let right_mid_start = pad_x + card_w as usize - inner_span;
        let sh_x_end = pad_x + card_w as usize + ext_x;

        let sh_y_start = (sh_y0 - ext_top as i32) as usize;
        let top_mid_end = (sh_y0 + inner_span as i32) as usize;
        let bot_mid_start = (sh_y0 + card_h as i32 - inner_span as i32) as usize;
        let sh_y_end = (sh_y0 + card_h as i32 + ext_bot as i32) as usize;

        for y in sh_y_start..sh_y_end {
            let patch_row = if y < top_mid_end {
                let py = y - sh_y_start;
                &top_patch[py * pw..(py + 1) * pw]
            } else if y < bot_mid_start {
                let py = ph_top - 1;
                &top_patch[py * pw..(py + 1) * pw]
            } else {
                let py = sh_y_end - 1 - y;
                &bot_patch[py * pw..(py + 1) * pw]
            };

            let row_idx = y * ow;
            let (skip_x0, skip_x1) = opaque_skip_range(y);
            blend_shadow_row_range(
                out,
                row_idx,
                0,
                skip_x0,
                sh_x_start,
                left_mid_end,
                right_mid_start,
                sh_x_end,
                patch_row,
                sa,
            );
            blend_shadow_row_range(
                out,
                row_idx,
                skip_x1,
                ow,
                sh_x_start,
                left_mid_end,
                right_mid_start,
                sh_x_end,
                patch_row,
                sa,
            );
        }
        return;
    }

    // Fallback for small cards (opposite edges interact within blur support) or out-of-bounds offset.
    let mut shadow_mask = vec![0.0f32; ow * oh];
    let x_min = (card_x - 2).max(0) as usize;
    let x_max = (card_x + card_w as i32 + 3).clamp(0, ow as i32) as usize;
    for y in 0..oh {
        let ly_i = y as i32 - sh_y0;
        let ly = ly_i as f32 + 0.5;
        if ly < -2.0 || ly > card_hf + 2.0 {
            continue;
        }
        let row = y * ow;
        let (fill_x0, fill_x1) = if ly_i >= 0 && (ly_i as u32) < card_h {
            let (ix0, ix1) = card_interior_x_range(ly_i as u32, card_w, card_h, r_ceil);
            if ix0 < ix1 {
                let s = (card_x + ix0 as i32).clamp(x_min as i32, x_max as i32) as usize;
                let e = (card_x + ix1 as i32).clamp(s as i32, x_max as i32) as usize;
                (s, e)
            } else {
                (x_min, x_min)
            }
        } else {
            (x_min, x_min)
        };

        for x in x_min..fill_x0 {
            let lx = (x as i32 - card_x) as f32 + 0.5;
            if lx < -2.0 || lx > card_wf + 2.0 {
                continue;
            }
            let sd = rounded_rect_sdf(lx, ly, card_wf, card_hf, radius);
            if sd < 0.5 {
                shadow_mask[row + x] = (0.5 - sd).clamp(0.0, 1.0);
            }
        }
        if fill_x0 < fill_x1 {
            shadow_mask[row + fill_x0..row + fill_x1].fill(1.0);
        }
        for x in fill_x1..x_max {
            let lx = (x as i32 - card_x) as f32 + 0.5;
            if lx < -2.0 || lx > card_wf + 2.0 {
                continue;
            }
            let sd = rounded_rect_sdf(lx, ly, card_wf, card_hf, radius);
            if sd < 0.5 {
                shadow_mask[row + x] = (0.5 - sd).clamp(0.0, 1.0);
            }
        }
    }
    let mut blur_tmp = vec![0.0f32; ow * oh];
    let mut col_acc = vec![0.0f32; ow];
    blur_mask_box(
        &mut shadow_mask,
        &mut blur_tmp,
        &mut col_acc,
        ow,
        oh,
        pass_r,
    );
    blur_mask_box(
        &mut shadow_mask,
        &mut blur_tmp,
        &mut col_acc,
        ow,
        oh,
        pass_r,
    );
    for y in 0..oh {
        let row_idx = y * ow;
        let (skip_x0, skip_x1) = opaque_skip_range(y);
        for x in 0..skip_x0 {
            let a = shadow_mask[row_idx + x] * sa;
            if a > 0.002 {
                let off = (row_idx + x) * 4;
                blend_over_bgra(&mut out[off..off + 4], 8, 10, 18, a);
            }
        }
        for x in skip_x1..ow {
            let a = shadow_mask[row_idx + x] * sa;
            if a > 0.002 {
                let off = (row_idx + x) * 4;
                blend_over_bgra(&mut out[off..off + 4], 8, 10, 18, a);
            }
        }
    }
}

/// Wraps a BGRA8 screenshot in a beautified gradient canvas, soft drop shadow,
/// anti-aliased rounded corners, and optional macOS-style window title bar.
///
/// Returns `(out_width, out_height, out_bgra)`. If input dimensions are invalid or too large,
/// returns the original input untouched.
pub fn apply_beautify_frame(
    width: u32,
    height: u32,
    bgra: &[u8],
    options: &BeautifyOptions,
) -> (u32, u32, Vec<u8>) {
    let expected = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4));
    let Some(expected_len) = expected else {
        return (width, height, bgra.to_vec());
    };
    if width == 0 || height == 0 || bgra.len() < expected_len {
        return (width, height, bgra.to_vec());
    }

    // Scale padding proportionally for tiny crops so small icons don't get drowned in margins.
    let min_side = width.min(height);
    let pad = if min_side < 80 {
        options.padding_px.clamp(12, 20)
    } else {
        options.padding_px.clamp(12, 128)
    };
    let header_h: u32 = if options.show_window_dots && width >= 96 {
        28
    } else {
        0
    };

    let card_w = width;
    let card_h = height.saturating_add(header_h);
    let out_w = card_w.saturating_add(pad.saturating_mul(2));
    let out_h = card_h.saturating_add(pad.saturating_mul(2));
    if out_w > 16_384 || out_h > 16_384 {
        return (width, height, bgra.to_vec());
    }

    let ow = out_w as usize;
    let oh = out_h as usize;
    let mut out = vec![0u8; ow * oh * 4];
    let stops = options.preset.gradient_stops();

    let card_x = pad as i32;
    let card_y = pad as i32;
    let card_xu = pad;
    let card_yu = pad as usize;
    let card_wf = card_w as f32;
    let card_hf = card_h as f32;
    let radius = options.corner_radius.clamp(0.0, 32.0);
    let effective_r = radius.min(card_wf * 0.5).min(card_hf * 0.5).max(0.0);
    let r_ceil = (effective_r.ceil() as u32).max(1);

    // Only skip background gradient / shadow under the card interior when every source pixel
    // is fully opaque; semi-transparent captures must still blend over gradient + shadow.
    let src_opaque = bgra[..expected_len]
        .as_chunks::<4>()
        .0
        .iter()
        .all(|px| px[3] == 255);

    // Helper closure returning the canvas x-range `[skip_x0, skip_x1)` covered by the opaque card
    // interior for canvas row `y` (empty when `!src_opaque` or outside the card).
    let opaque_skip_range = |y: usize| -> (usize, usize) {
        if !src_opaque || y < card_yu || y >= card_yu + card_h as usize {
            return (0, 0);
        }
        let cy = (y - card_yu) as u32;
        let (ix0, ix1) = card_interior_x_range(cy, card_w, card_h, r_ceil);
        if ix0 < ix1 {
            (
                card_xu as usize + ix0 as usize,
                card_xu as usize + ix1 as usize,
            )
        } else {
            (0, 0)
        }
    };

    // 1. Diagonal gradient background spanning full [0.0, 1.0] across top-left -> bottom-right.
    let denom =
        ((ow.saturating_sub(1) as f32) * 0.65 + (oh.saturating_sub(1) as f32) * 0.35).max(1.0);
    let inv_denom = 1.0 / denom;
    for y in 0..oh {
        let row = y * ow * 4;
        let y_term = y as f32 * 0.35;
        let (skip_x0, skip_x1) = opaque_skip_range(y);
        for x in 0..skip_x0 {
            let t = (x as f32 * 0.65 + y_term) * inv_denom;
            let col = sample_gradient(stops, t);
            let off = row + x * 4;
            out[off] = col.b;
            out[off + 1] = col.g;
            out[off + 2] = col.r;
            out[off + 3] = 255;
        }
        for x in skip_x1..ow {
            let t = (x as f32 * 0.65 + y_term) * inv_denom;
            let col = sample_gradient(stops, t);
            let off = row + x * 4;
            out[off] = col.b;
            out[off + 1] = col.g;
            out[off + 2] = col.r;
            out[off + 3] = 255;
        }
    }

    // 2. Soft drop shadow via nine-slice symmetric blurred corner patch (with small-card fallback)
    if options.shadow_alpha > 0.01 && options.shadow_radius > 0 {
        apply_drop_shadow(
            &mut out,
            ow,
            oh,
            card_x,
            card_y,
            card_w,
            card_h,
            card_wf,
            card_hf,
            radius,
            r_ceil,
            options,
            opaque_skip_range,
        );
    }

    // 3. Rounded card: optional macOS title bar + original screenshot pixels + subtle border
    let header_bg = match options.preset {
        BeautifyPreset::Graphite => Rgba::rgb(0x24, 0x24, 0x28),
        _ => Rgba::rgb(0x1E, 0x1E, 0x22),
    };
    let width_usize = width as usize;

    for cy in 0..card_h {
        let oy = card_yu + cy as usize;
        let (ix0, ix1) = card_interior_x_range(cy, card_w, card_h, r_ceil);

        // Left boundary/corner band
        for cx in 0..ix0 {
            render_card_boundary_pixel(
                &mut out,
                bgra,
                width_usize,
                ow,
                card_xu,
                oy,
                cx,
                cy,
                card_wf,
                card_hf,
                radius,
                header_h,
                header_bg,
            );
        }

        // Fast path for strictly interior card span (cov == 1.0, no 1px inner stroke)
        if ix0 < ix1 {
            let dst_row_start = (oy * ow + (card_xu + ix0) as usize) * 4;
            let span_px = (ix1 - ix0) as usize;
            let dst_row_end = dst_row_start + span_px * 4;

            if cy < header_h {
                let mut r = header_bg.r;
                let mut g = header_bg.g;
                let mut b = header_bg.b;
                if cy + 1 == header_h {
                    r = r.saturating_add(16);
                    g = g.saturating_add(16);
                    b = b.saturating_add(16);
                }
                let fill_px = [b, g, r, 255];
                for px in out[dst_row_start..dst_row_end].as_chunks_mut::<4>().0 {
                    *px = fill_px;
                }

                // Restrict traffic-light window dots to cx <= 60
                let dot_end = ix1.min(WINDOW_DOTS_MAX_CX + 1);
                if ix0 < dot_end {
                    let ly = cy as f32 + 0.5;
                    let dot_cy = header_h as f32 * 0.5;
                    for cx in ix0..dot_end {
                        let lx = cx as f32 + 0.5;
                        let ox = (card_xu + cx) as usize;
                        let dst_off = (oy * ow + ox) * 4;
                        for &(dot_cx, col) in &WINDOW_DOTS {
                            let dist = ((lx - dot_cx).powi(2) + (ly - dot_cy).powi(2)).sqrt();
                            let dot_cov = (5.4 - dist).clamp(0.0, 1.0);
                            if dot_cov > 0.01 {
                                blend_over_bgra(
                                    &mut out[dst_off..dst_off + 4],
                                    col.r,
                                    col.g,
                                    col.b,
                                    dot_cov,
                                );
                            }
                        }
                    }
                }
            } else {
                let sy = (cy - header_h) as usize;
                let src_row_start = (sy * width_usize + ix0 as usize) * 4;
                let src_row_end = src_row_start + span_px * 4;
                if src_opaque {
                    out[dst_row_start..dst_row_end]
                        .copy_from_slice(&bgra[src_row_start..src_row_end]);
                } else {
                    let src_slice = &bgra[src_row_start..src_row_end];
                    let dst_slice = &mut out[dst_row_start..dst_row_end];
                    for (dst_px, src_px) in dst_slice
                        .as_chunks_mut::<4>()
                        .0
                        .iter_mut()
                        .zip(src_slice.as_chunks::<4>().0.iter())
                    {
                        let a = src_px[3];
                        if a == 255 {
                            *dst_px = *src_px;
                        } else if a > 0 {
                            blend_over_bgra(
                                dst_px,
                                src_px[2],
                                src_px[1],
                                src_px[0],
                                (a as f32) / 255.0,
                            );
                        }
                    }
                }
            }
        }

        // Right boundary/corner band (or full row when ix0 == ix1 == 0)
        for cx in ix1..card_w {
            render_card_boundary_pixel(
                &mut out,
                bgra,
                width_usize,
                ow,
                card_xu,
                oy,
                cx,
                cy,
                card_wf,
                card_hf,
                radius,
                header_h,
                header_bg,
            );
        }
    }

    (out_w, out_h, out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn beautify_adds_gradient_padding_header_and_reaches_third_gradient_stop() {
        let w = 120u32;
        let h = 80u32;
        let mut src = vec![0u8; (w * h * 4) as usize];
        // Pure green interior (B=0, G=200, R=20, A=255)
        for px in src.as_chunks_mut::<4>().0 {
            px[0] = 0;
            px[1] = 200;
            px[2] = 20;
            px[3] = 255;
        }

        let opts = BeautifyOptions {
            preset: BeautifyPreset::Ocean,
            padding_px: 32,
            corner_radius: 10.0,
            show_window_dots: true,
            shadow_radius: 12,
            shadow_offset_y: 8,
            shadow_alpha: 0.4,
        };
        let (ow, oh, out) = apply_beautify_frame(w, h, &src, &opts);
        assert_eq!(ow, w + 64);
        assert_eq!(oh, h + 28 + 64);
        assert_eq!(out.len(), (ow * oh * 4) as usize);

        // Top-left matches stops.0; bottom-right reaches stops.2.
        let stops = BeautifyPreset::Ocean.gradient_stops();
        assert_eq!(out[3], 255);
        assert_eq!((out[2], out[1], out[0]), (stops.0.r, stops.0.g, stops.0.b));
        let br = ((oh as usize - 1) * ow as usize + (ow as usize - 1)) * 4;
        assert!(out[br + 2].abs_diff(stops.2.r) <= 2);
        assert!(out[br + 1].abs_diff(stops.2.g) <= 2);
        assert!(out[br].abs_diff(stops.2.b) <= 2);

        // Center of screenshot interior (x = 32 + 60, y = 32 + 28 + 40) should match source green.
        let cx = 32 + 60;
        let cy = 32 + 28 + 40;
        let idx = (cy * ow as usize + cx) * 4;
        assert_eq!(out[idx], 0);
        assert_eq!(out[idx + 1], 200);
        assert_eq!(out[idx + 2], 20);
        assert_eq!(out[idx + 3], 255);

        // Red window dot at card-local (16, 14) -> canvas (32 + 16, 32 + 14)
        let dot_idx = ((32 + 14) * ow as usize + (32 + 16)) * 4;
        assert!(out[dot_idx + 2] > 220, "expected red macOS close dot");
    }

    #[test]
    fn beautify_honors_transparent_source_alpha_and_no_dots_option() {
        let w = 64u32;
        let h = 64u32;
        // Transparent pixels carrying bright red garbage RGB with alpha = 0
        let mut src = vec![0u8; (w * h * 4) as usize];
        for px in src.as_chunks_mut::<4>().0 {
            px[0] = 0;
            px[1] = 0;
            px[2] = 255;
            px[3] = 0;
        }
        let opts = BeautifyOptions {
            preset: BeautifyPreset::Graphite,
            padding_px: 20,
            show_window_dots: false,
            shadow_alpha: 0.0,
            ..Default::default()
        };
        let (ow, oh, out) = apply_beautify_frame(w, h, &src, &opts);
        assert_eq!(ow, 64 + 40);
        assert_eq!(oh, 64 + 40);
        let center = ((oh as usize / 2) * ow as usize + (ow as usize / 2)) * 4;
        assert!(
            out[center + 2] < 80,
            "alpha=0 source RGB leaked into beautified canvas: R={}",
            out[center + 2]
        );
    }

    #[test]
    fn preset_cycles_and_handles_degenerate_input_safely() {
        assert_eq!(BeautifyPreset::Sunset.next(), BeautifyPreset::Ocean);
        assert_eq!(BeautifyPreset::Graphite.next(), BeautifyPreset::Sunset);
        let (w, h, buf) = apply_beautify_frame(0, 0, &[], &BeautifyOptions::default());
        assert_eq!((w, h), (0, 0));
        assert!(buf.is_empty());
        assert_eq!(
            beautify_output_dimensions(0, 0, &BeautifyOptions::default()),
            (0, 0)
        );
        assert_eq!(
            beautify_output_dimensions(20_000, 100, &BeautifyOptions::default()),
            (20_000, 100)
        );
    }

    /// Unoptimized reference implementation (column-major box blur + full-canvas SDF/blend)
    /// used to verify pixel equivalence and before/after latency.
    fn reference_blur_mask_box(mask: &mut [f32], w: usize, h: usize, radius: usize) {
        if radius == 0 || w == 0 || h == 0 {
            return;
        }
        let r = radius.min(64);
        let mut tmp = vec![0.0f32; w * h];
        let inv_span = 1.0 / ((2 * r + 1) as f32);

        for y in 0..h {
            let row = y * w;
            let mut acc = 0.0f32;
            for dx in -(r as isize)..=(r as isize) {
                let sx = dx.clamp(0, (w - 1) as isize) as usize;
                acc += mask[row + sx];
            }
            for x in 0..w {
                tmp[row + x] = acc * inv_span;
                let rem = (x as isize - r as isize).clamp(0, (w - 1) as isize) as usize;
                let add = (x as isize + r as isize + 1).clamp(0, (w - 1) as isize) as usize;
                acc += mask[row + add] - mask[row + rem];
            }
        }

        for x in 0..w {
            let mut acc = 0.0f32;
            for dy in -(r as isize)..=(r as isize) {
                let sy = dy.clamp(0, (h - 1) as isize) as usize;
                acc += tmp[sy * w + x];
            }
            for y in 0..h {
                mask[y * w + x] = acc * inv_span;
                let rem = (y as isize - r as isize).clamp(0, (h - 1) as isize) as usize;
                let add = (y as isize + r as isize + 1).clamp(0, (h - 1) as isize) as usize;
                acc += tmp[add * w + x] - tmp[rem * w + x];
            }
        }
    }

    fn reference_apply_beautify_frame(
        width: u32,
        height: u32,
        bgra: &[u8],
        options: &BeautifyOptions,
    ) -> (u32, u32, Vec<u8>) {
        let expected = (width as usize)
            .checked_mul(height as usize)
            .and_then(|n| n.checked_mul(4));
        let Some(expected_len) = expected else {
            return (width, height, bgra.to_vec());
        };
        if width == 0 || height == 0 || bgra.len() < expected_len {
            return (width, height, bgra.to_vec());
        }

        let min_side = width.min(height);
        let pad = if min_side < 80 {
            options.padding_px.clamp(12, 20)
        } else {
            options.padding_px.clamp(12, 128)
        };
        let header_h: u32 = if options.show_window_dots && width >= 96 {
            28
        } else {
            0
        };

        let card_w = width;
        let card_h = height.saturating_add(header_h);
        let out_w = card_w.saturating_add(pad.saturating_mul(2));
        let out_h = card_h.saturating_add(pad.saturating_mul(2));
        if out_w > 16_384 || out_h > 16_384 {
            return (width, height, bgra.to_vec());
        }

        let ow = out_w as usize;
        let oh = out_h as usize;
        let mut out = vec![0u8; ow * oh * 4];
        let stops = options.preset.gradient_stops();

        let denom =
            ((ow.saturating_sub(1) as f32) * 0.65 + (oh.saturating_sub(1) as f32) * 0.35).max(1.0);
        for y in 0..oh {
            let row = y * ow * 4;
            for x in 0..ow {
                let t = (x as f32 * 0.65 + y as f32 * 0.35) / denom;
                let col = sample_gradient(stops, t);
                let off = row + x * 4;
                out[off] = col.b;
                out[off + 1] = col.g;
                out[off + 2] = col.r;
                out[off + 3] = 255;
            }
        }

        let card_x = pad as i32;
        let card_y = pad as i32;
        let card_wf = card_w as f32;
        let card_hf = card_h as f32;
        let radius = options.corner_radius.clamp(0.0, 32.0);

        if options.shadow_alpha > 0.01 && options.shadow_radius > 0 {
            let mut shadow_mask = vec![0.0f32; ow * oh];
            let sh_y0 = card_y + options.shadow_offset_y;
            for y in 0..oh {
                let ly = (y as i32 - sh_y0) as f32 + 0.5;
                if ly < -2.0 || ly > card_hf + 2.0 {
                    continue;
                }
                for x in 0..ow {
                    let lx = (x as i32 - card_x) as f32 + 0.5;
                    if lx < -2.0 || lx > card_wf + 2.0 {
                        continue;
                    }
                    let sd = rounded_rect_sdf(lx, ly, card_wf, card_hf, radius);
                    if sd < 0.5 {
                        shadow_mask[y * ow + x] = (0.5 - sd).clamp(0.0, 1.0);
                    }
                }
            }
            let pass_r = (options.shadow_radius as usize / 2).max(1);
            reference_blur_mask_box(&mut shadow_mask, ow, oh, pass_r);
            reference_blur_mask_box(&mut shadow_mask, ow, oh, pass_r);
            let sa = options.shadow_alpha.clamp(0.0, 0.85);
            for (idx, &m) in shadow_mask.iter().enumerate() {
                let a = m * sa;
                if a > 0.002 {
                    let off = idx * 4;
                    blend_over_bgra(&mut out[off..off + 4], 8, 10, 18, a);
                }
            }
        }

        let header_bg = match options.preset {
            BeautifyPreset::Graphite => Rgba::rgb(0x24, 0x24, 0x28),
            _ => Rgba::rgb(0x1E, 0x1E, 0x22),
        };
        for cy in 0..card_h {
            let oy = (card_y as u32 + cy) as usize;
            for cx in 0..card_w {
                let ox = (card_x as u32 + cx) as usize;
                let lx = cx as f32 + 0.5;
                let ly = cy as f32 + 0.5;
                let sd = rounded_rect_sdf(lx, ly, card_wf, card_hf, radius);
                if sd >= 0.75 {
                    continue;
                }
                let cov = (0.75 - sd).clamp(0.0, 1.0);
                let dst_off = (oy * ow + ox) * 4;

                if cy < header_h {
                    let mut r = header_bg.r;
                    let mut g = header_bg.g;
                    let mut b = header_bg.b;
                    if cy + 1 == header_h {
                        r = r.saturating_add(16);
                        g = g.saturating_add(16);
                        b = b.saturating_add(16);
                    }
                    blend_over_bgra(&mut out[dst_off..dst_off + 4], r, g, b, cov);

                    let dot_cy = header_h as f32 * 0.5;
                    for &(dot_cx, col) in &WINDOW_DOTS {
                        let dist = ((lx - dot_cx).powi(2) + (ly - dot_cy).powi(2)).sqrt();
                        let dot_cov = (5.4 - dist).clamp(0.0, 1.0) * cov;
                        if dot_cov > 0.01 {
                            blend_over_bgra(
                                &mut out[dst_off..dst_off + 4],
                                col.r,
                                col.g,
                                col.b,
                                dot_cov,
                            );
                        }
                    }
                } else {
                    let sy = (cy - header_h) as usize;
                    let sx = cx as usize;
                    let src_off = (sy * width as usize + sx) * 4;
                    let src_a = (bgra[src_off + 3] as f32) / 255.0;
                    let eff_a = cov * src_a;
                    if eff_a > 0.001 {
                        blend_over_bgra(
                            &mut out[dst_off..dst_off + 4],
                            bgra[src_off + 2],
                            bgra[src_off + 1],
                            bgra[src_off],
                            eff_a,
                        );
                    }
                }

                if sd > -1.2 && sd < 0.35 {
                    let stroke_a = (1.0 - ((sd + 0.425).abs() / 0.8)).clamp(0.0, 1.0) * 0.22;
                    blend_over_bgra(&mut out[dst_off..dst_off + 4], 255, 255, 255, stroke_a);
                }
            }
        }

        (out_w, out_h, out)
    }

    fn make_pattern_bgra(w: u32, h: u32, alpha_fn: impl Fn(u32, u32) -> u8) -> Vec<u8> {
        let mut buf = vec![0u8; (w * h * 4) as usize];
        for y in 0..h {
            for x in 0..w {
                let off = ((y * w + x) * 4) as usize;
                buf[off] = ((x * 7 + y * 3) % 256) as u8;
                buf[off + 1] = ((x * 5 + y * 11) % 256) as u8;
                buf[off + 2] = ((x * 13 + y * 2) % 256) as u8;
                buf[off + 3] = alpha_fn(x, y);
            }
        }
        buf
    }

    fn assert_matches_reference(label: &str, w: u32, h: u32, src: &[u8], opts: &BeautifyOptions) {
        let (ow, oh, opt_out) = apply_beautify_frame(w, h, src, opts);
        let (rw, rh, ref_out) = reference_apply_beautify_frame(w, h, src, opts);
        assert_eq!((ow, oh), (rw, rh), "{label}: output dimensions mismatch");
        assert_eq!(
            beautify_output_dimensions(w, h, opts),
            (ow, oh),
            "{label}: beautify_output_dimensions mismatch"
        );
        assert_eq!(
            opt_out.len(),
            ref_out.len(),
            "{label}: byte length mismatch"
        );
        let mut max_diff = 0u8;
        for (idx, (&a, &b)) in opt_out.iter().zip(ref_out.iter()).enumerate() {
            let d = a.abs_diff(b);
            if d > max_diff {
                max_diff = d;
            }
            assert!(
                d <= 1,
                "{label}: channel mismatch at byte {idx} (pixel {}, ch {}): opt={a}, ref={b}, diff={d}",
                idx / 4,
                idx % 4
            );
        }
        let _ = max_diff;
    }

    #[test]
    fn optimized_beautify_matches_reference_across_presets_alpha_sizes_shadow_and_radii() {
        // 1. Default preset on standard opaque screenshot
        let opaque = make_pattern_bgra(180, 120, |_, _| 255);
        for &preset in BeautifyPreset::ALL {
            assert_matches_reference(
                &format!("default-{preset:?}"),
                180,
                120,
                &opaque,
                &BeautifyOptions {
                    preset,
                    ..Default::default()
                },
            );
        }

        // 2. Semi-transparent source pixels (mix of alpha=0, 64, 180, 255)
        let translucent = make_pattern_bgra(140, 100, |x, y| match (x + y) % 4 {
            0 => 0,
            1 => 64,
            2 => 180,
            _ => 255,
        });
        assert_matches_reference(
            "semi-transparent",
            140,
            100,
            &translucent,
            &BeautifyOptions::default(),
        );

        // 3. Small screenshot (min_side < 80, including tiny 3x3 and 48x36)
        let small = make_pattern_bgra(48, 36, |_, _| 255);
        assert_matches_reference("small-48x36", 48, 36, &small, &BeautifyOptions::default());
        let tiny = make_pattern_bgra(3, 3, |_, _| 255);
        assert_matches_reference("tiny-3x3", 3, 3, &tiny, &BeautifyOptions::default());

        // 4. Zero shadow (alpha = 0 and radius = 0)
        assert_matches_reference(
            "zero-shadow-alpha",
            128,
            96,
            &make_pattern_bgra(128, 96, |_, _| 255),
            &BeautifyOptions {
                shadow_alpha: 0.0,
                ..Default::default()
            },
        );
        assert_matches_reference(
            "zero-shadow-radius",
            128,
            96,
            &make_pattern_bgra(128, 96, |_, _| 255),
            &BeautifyOptions {
                shadow_radius: 0,
                ..Default::default()
            },
        );

        // 5. Different corner radii (0, 4, 24, 32) and no window dots
        let sample = make_pattern_bgra(144, 108, |_, _| 255);
        for &corner_radius in &[0.0f32, 4.0, 24.0, 32.0] {
            assert_matches_reference(
                &format!("radius-{corner_radius}"),
                144,
                108,
                &sample,
                &BeautifyOptions {
                    corner_radius,
                    show_window_dots: corner_radius > 10.0,
                    ..Default::default()
                },
            );
        }
    }

    #[test]
    fn nine_slice_shadow_matches_reference_for_narrow_threshold_offsets_and_translucent() {
        // 1. Narrow horizontal & tall vertical cards (one axis triggers small-card fallback)
        let narrow_h = make_pattern_bgra(220, 36, |_, _| 255);
        assert_matches_reference(
            "narrow-220x36",
            220,
            36,
            &narrow_h,
            &BeautifyOptions::default(),
        );
        let narrow_v = make_pattern_bgra(36, 220, |_, _| 255);
        assert_matches_reference(
            "narrow-36x220",
            36,
            220,
            &narrow_v,
            &BeautifyOptions::default(),
        );

        // 2. Exact boundary around 2 * (r_ceil + 2 * pass_r) = 2 * (12 + 18) = 60
        for &side in &[59u32, 60, 61, 62, 80, 96] {
            let opaque = make_pattern_bgra(side, side, |_, _| 255);
            assert_matches_reference(
                &format!("threshold-opaque-{side}x{side}"),
                side,
                side,
                &opaque,
                &BeautifyOptions {
                    show_window_dots: false,
                    ..Default::default()
                },
            );
            let translucent = make_pattern_bgra(side, side, |x, y| ((x * 17 + y * 31) % 256) as u8);
            assert_matches_reference(
                &format!("threshold-translucent-{side}x{side}"),
                side,
                side,
                &translucent,
                &BeautifyOptions {
                    show_window_dots: false,
                    ..Default::default()
                },
            );
        }

        // 3. Different shadow_offset_y values (negative, zero, default, asymmetric near edge, overflow)
        let card = make_pattern_bgra(160, 120, |_, _| 255);
        for &(pad, offset_y) in &[
            (44u32, -16i32),
            (44, 0),
            (44, 12),
            (44, 38),
            (44, 52),
            (16, 12),
        ] {
            assert_matches_reference(
                &format!("pad-{pad}-offset-{offset_y}"),
                160,
                120,
                &card,
                &BeautifyOptions {
                    padding_px: pad,
                    shadow_offset_y: offset_y,
                    ..Default::default()
                },
            );
        }

        // 4. Translucent large card exercising nine-slice interior shadow evaluation
        let large_translucent = make_pattern_bgra(240, 160, |x, y| match (x + y) % 3 {
            0 => 0,
            1 => 120,
            _ => 255,
        });
        for &preset in BeautifyPreset::ALL {
            assert_matches_reference(
                &format!("nine-slice-translucent-{preset:?}"),
                240,
                160,
                &large_translucent,
                &BeautifyOptions {
                    preset,
                    shadow_offset_y: 16,
                    ..Default::default()
                },
            );
        }

        // 5. Verify corner patch stays tiny (<= 100 KB) even for 1080p/4K default parameters
        let opts = BeautifyOptions::default();
        let pass_r = (opts.shadow_radius as usize / 2).clamp(1, 64);
        let r_ceil = (opts.corner_radius.clamp(0.0, 32.0).ceil() as usize).max(1);
        let inner_span = r_ceil + 2 * pass_r;
        let ext = (opts.padding_px as usize).min(2 * pass_r + 1);
        let (pw, ph, patch) = build_shadow_corner_patch(
            ext,
            ext,
            inner_span,
            r_ceil,
            1920.0,
            1108.0,
            opts.corner_radius,
            pass_r,
        );
        assert_eq!(patch.len(), pw * ph);
        assert!(
            patch.len() * std::mem::size_of::<f32>() * 2 < 64 * 1024,
            "nine-slice shadow scratch must stay well under 64 KB, got {} bytes",
            patch.len() * std::mem::size_of::<f32>() * 2
        );
    }

    #[test]
    #[ignore = "run explicitly with --release -- --ignored --nocapture for 1080p/4K benchmark"]
    fn bench_1080p_beautify_before_vs_after() {
        for &(label, w, h) in &[("1080p", 1920u32, 1080u32), ("4K", 3840u32, 2160u32)] {
            let src = make_pattern_bgra(w, h, |_, _| 255);
            let opts = BeautifyOptions::default();

            // Warmup
            let _ = apply_beautify_frame(w, h, &src, &opts);

            let mut opt_ms = Vec::with_capacity(5);
            for _ in 0..5 {
                let t0 = std::time::Instant::now();
                let (_, _, out) = apply_beautify_frame(w, h, &src, &opts);
                std::hint::black_box(&out);
                opt_ms.push(t0.elapsed().as_secs_f64() * 1000.0);
            }

            let mut ref_ms = Vec::with_capacity(5);
            for _ in 0..5 {
                let t0 = std::time::Instant::now();
                let (_, _, out) = reference_apply_beautify_frame(w, h, &src, &opts);
                std::hint::black_box(&out);
                ref_ms.push(t0.elapsed().as_secs_f64() * 1000.0);
            }

            let mut opt_sorted = opt_ms.clone();
            opt_sorted.sort_by(|a, b| a.total_cmp(b));
            let mut ref_sorted = ref_ms.clone();
            ref_sorted.sort_by(|a, b| a.total_cmp(b));

            println!(
                "{label} reference 5 runs (ms): {ref_ms:.3?} | median = {:.3} ms",
                ref_sorted[2]
            );
            println!(
                "{label} optimized 5 runs (ms): {opt_ms:.3?} | median = {:.3} ms",
                opt_sorted[2]
            );
            println!(
                "{label} speedup vs local reference: {:.2}x",
                ref_sorted[2] / opt_sorted[2]
            );
        }
    }
}
