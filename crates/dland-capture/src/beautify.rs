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
fn blur_mask_box(mask: &mut [f32], w: usize, h: usize, radius: usize) {
    if radius == 0 || w == 0 || h == 0 {
        return;
    }
    let r = radius.min(64);
    let mut tmp = vec![0.0f32; w * h];
    let inv_span = 1.0 / ((2 * r + 1) as f32);

    // Horizontal pass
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

    // Vertical pass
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

    // 1. Diagonal gradient background spanning full [0.0, 1.0] across top-left -> bottom-right.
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

    // 2. Soft drop shadow via blurred rounded-rect alpha mask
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
        blur_mask_box(&mut shadow_mask, ow, oh, pass_r);
        blur_mask_box(&mut shadow_mask, ow, oh, pass_r);
        let sa = options.shadow_alpha.clamp(0.0, 0.85);
        for (idx, &m) in shadow_mask.iter().enumerate() {
            let a = m * sa;
            if a > 0.002 {
                let off = idx * 4;
                blend_over_bgra(&mut out[off..off + 4], 8, 10, 18, a);
            }
        }
    }

    // 3. Rounded card: optional macOS title bar + original screenshot pixels + subtle border
    let header_bg = match options.preset {
        BeautifyPreset::Graphite => Rgba::rgb(0x24, 0x24, 0x28),
        _ => Rgba::rgb(0x1E, 0x1E, 0x22),
    };
    let dots = [
        (16.0f32, Rgba::rgb(0xFF, 0x5F, 0x56)),
        (34.0f32, Rgba::rgb(0xFF, 0xBD, 0x2E)),
        (52.0f32, Rgba::rgb(0x27, 0xC9, 0x3F)),
    ];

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
                // Subtle divider line at bottom of title bar
                if cy + 1 == header_h {
                    r = r.saturating_add(16);
                    g = g.saturating_add(16);
                    b = b.saturating_add(16);
                }
                blend_over_bgra(&mut out[dst_off..dst_off + 4], r, g, b, cov);

                // Anti-aliased traffic light dots
                let dot_cy = header_h as f32 * 0.5;
                for &(dot_cx, col) in &dots {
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

            // Subtle 1px inner highlight stroke on rounded card boundary
            if sd > -1.2 && sd < 0.35 {
                let stroke_a = (1.0 - ((sd + 0.425).abs() / 0.8)).clamp(0.0, 1.0) * 0.22;
                blend_over_bgra(&mut out[dst_off..dst_off + 4], 255, 255, 255, stroke_a);
            }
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
    }
}
