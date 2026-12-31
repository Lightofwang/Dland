//! Non-destructive mosaic (pixelate / Gaussian blur), software vector annotation
//! flattener, and area-averaged thumbnail downscaler for BGRA8 screenshots.

use dland_core::annotation::{
    Annotation, AnnotationKind, ArrowStyle, MosaicMode, MosaicShape, PointF32, RectI32, Rgba,
    smooth_polyline,
};

/// Computes the local bounding rectangle (clamped to `[0..width, 0..height)`) covering
/// all `AnnotationKind::Mosaic` items, or `None` if no mosaic intersects the frame.
pub fn mosaic_annotations_bounds(
    width: u32,
    height: u32,
    origin: (i32, i32),
    items: &[Annotation],
) -> Option<RectI32> {
    let w = width as i32;
    let h = height as i32;
    if w <= 0 || h <= 0 {
        return None;
    }
    let mut union: Option<RectI32> = None;
    for item in items {
        if let Some(bounds) = mosaic_item_local_bounds(item, w, h, origin) {
            union = Some(match union {
                Some(acc) => RectI32::from_corners(
                    acc.x.min(bounds.x),
                    acc.y.min(bounds.y),
                    acc.right().max(bounds.right()),
                    acc.bottom().max(bounds.bottom()),
                ),
                None => bounds,
            });
        }
    }
    union
}

/// Restores `base_bgra` inside `dirty_local` (clamped to `[0..width, 0..height)`) and
/// reapplies all intersecting `AnnotationKind::Mosaic` items in place into `out_bgra`.
/// Returns the clamped dirty rectangle that was actually updated, or `None` if empty or invalid.
pub fn update_mosaic_annotations_region(
    base_bgra: &[u8],
    out_bgra: &mut [u8],
    width: u32,
    height: u32,
    origin: (i32, i32),
    items: &[Annotation],
    dirty_local: RectI32,
) -> Option<RectI32> {
    let expected = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4))
        .unwrap_or(0);
    if expected == 0 || base_bgra.len() < expected || out_bgra.len() < expected {
        return None;
    }

    let w = width as i32;
    let h = height as i32;
    let clip = clamp_rect_to_frame(dirty_local, w, h)?;

    // Restore original un-mosaiced pixels inside the dirty rectangle.
    let stride = (w as usize) * 4;
    let row_bytes = (clip.width as usize) * 4;
    let x_off = (clip.x as usize) * 4;
    for py in clip.y..clip.bottom() {
        let off = (py as usize) * stride + x_off;
        out_bgra[off..off + row_bytes].copy_from_slice(&base_bgra[off..off + row_bytes]);
    }

    apply_mosaics_clipped(base_bgra, out_bgra, w, h, origin, items, clip);
    Some(clip)
}

/// Applies only `AnnotationKind::Mosaic` items non-destructively onto a copy of `base_bgra`.
/// Coordinates in `items` are shifted by `-origin` into local `[0..width, 0..height)`.
pub fn apply_mosaic_annotations(
    base_bgra: &[u8],
    width: u32,
    height: u32,
    origin: (i32, i32),
    items: &[Annotation],
) -> Vec<u8> {
    let expected = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4))
        .unwrap_or(0);
    if expected == 0 || base_bgra.len() < expected {
        return Vec::new();
    }

    let mut out = base_bgra[..expected].to_vec();
    let w = width as i32;
    let h = height as i32;
    let full = RectI32::new(0, 0, w, h);
    apply_mosaics_clipped(base_bgra, &mut out, w, h, origin, items, full);
    out
}

fn clamp_rect_to_frame(rect: RectI32, w: i32, h: i32) -> Option<RectI32> {
    let x0 = rect.x.clamp(0, w);
    let y0 = rect.y.clamp(0, h);
    let x1 = rect.right().clamp(0, w);
    let y1 = rect.bottom().clamp(0, h);
    if x1 <= x0 || y1 <= y0 {
        None
    } else {
        Some(RectI32::new(x0, y0, x1 - x0, y1 - y0))
    }
}

fn intersect_rect_local(a: RectI32, b: RectI32) -> Option<RectI32> {
    let x0 = a.x.max(b.x);
    let y0 = a.y.max(b.y);
    let x1 = a.right().min(b.right());
    let y1 = a.bottom().min(b.bottom());
    if x1 <= x0 || y1 <= y0 {
        None
    } else {
        Some(RectI32::new(x0, y0, x1 - x0, y1 - y0))
    }
}

pub(crate) fn brush_radius_px(stroke_width: f32) -> i32 {
    (stroke_width * 2.5).clamp(6.0, 48.0).round() as i32
}

fn mosaic_item_local_bounds(
    item: &Annotation,
    w: i32,
    h: i32,
    origin: (i32, i32),
) -> Option<RectI32> {
    let AnnotationKind::Mosaic { shape, .. } = &item.kind else {
        return None;
    };
    match shape {
        MosaicShape::Rect(r) => {
            let local = RectI32::new(r.x - origin.0, r.y - origin.1, r.width, r.height);
            clamp_rect_to_frame(local, w, h)
        }
        MosaicShape::Brush(pts) => {
            if pts.is_empty() {
                return None;
            }
            let radius = brush_radius_px(item.style.stroke_width);
            let mut min_x = i32::MAX;
            let mut min_y = i32::MAX;
            let mut max_x = i32::MIN;
            let mut max_y = i32::MIN;
            for p in pts {
                let lx = p.x - origin.0 as f32;
                let ly = p.y - origin.1 as f32;
                min_x = min_x.min(lx.floor() as i32 - radius);
                min_y = min_y.min(ly.floor() as i32 - radius);
                max_x = max_x.max(lx.ceil() as i32 + radius);
                max_y = max_y.max(ly.ceil() as i32 + radius);
            }
            let bounds = RectI32::from_corners(
                min_x.clamp(0, w),
                min_y.clamp(0, h),
                max_x.clamp(0, w),
                max_y.clamp(0, h),
            );
            if bounds.width <= 0 || bounds.height <= 0 {
                None
            } else {
                Some(bounds)
            }
        }
    }
}

fn rasterize_brush_mask(local_pts: &[PointF32], radius: i32, write_clip: RectI32) -> Vec<u8> {
    let cw = write_clip.width;
    let ch = write_clip.height;
    let mut mask = vec![0u8; (cw as usize) * (ch as usize)];
    if local_pts.is_empty() {
        return mask;
    }

    let r_f = radius as f32;
    let r_sq = r_f * r_f;
    let clip_x0 = write_clip.x;
    let clip_y0 = write_clip.y;
    let clip_x1 = write_clip.right();
    let clip_y1 = write_clip.bottom();

    let mark_circle = |mask: &mut [u8], c: PointF32| {
        let sx0 = ((c.x - r_f).floor() as i32).max(clip_x0);
        let sy0 = ((c.y - r_f).floor() as i32).max(clip_y0);
        let sx1 = ((c.x + r_f).ceil() as i32).min(clip_x1);
        let sy1 = ((c.y + r_f).ceil() as i32).min(clip_y1);
        if sx1 <= sx0 || sy1 <= sy0 {
            return;
        }
        for py in sy0..sy1 {
            let dy = py as f32 + 0.5 - c.y;
            let dy2 = dy * dy;
            let row_off = ((py - clip_y0) * cw) as usize;
            for px in sx0..sx1 {
                let m_idx = row_off + (px - clip_x0) as usize;
                if mask[m_idx] != 0 {
                    continue;
                }
                let dx = px as f32 + 0.5 - c.x;
                if dx * dx + dy2 <= r_sq {
                    mask[m_idx] = 1;
                }
            }
        }
    };

    if local_pts.len() == 1 {
        mark_circle(&mut mask, local_pts[0]);
        return mask;
    }

    for seg in local_pts.windows(2) {
        let a = seg[0];
        let b = seg[1];
        let abx = b.x - a.x;
        let aby = b.y - a.y;
        let len_sq = abx * abx + aby * aby;
        if len_sq <= 1e-6 {
            mark_circle(&mut mask, a);
            continue;
        }
        let sx0 = ((a.x.min(b.x) - r_f).floor() as i32).max(clip_x0);
        let sy0 = ((a.y.min(b.y) - r_f).floor() as i32).max(clip_y0);
        let sx1 = ((a.x.max(b.x) + r_f).ceil() as i32).min(clip_x1);
        let sy1 = ((a.y.max(b.y) + r_f).ceil() as i32).min(clip_y1);
        if sx1 <= sx0 || sy1 <= sy0 {
            continue;
        }
        for py in sy0..sy1 {
            let py_c = py as f32 + 0.5;
            let apy_aby = (py_c - a.y) * aby;
            let row_off = ((py - clip_y0) * cw) as usize;
            for px in sx0..sx1 {
                let m_idx = row_off + (px - clip_x0) as usize;
                if mask[m_idx] != 0 {
                    continue;
                }
                let px_c = px as f32 + 0.5;
                let t = (((px_c - a.x) * abx + apy_aby) / len_sq).clamp(0.0, 1.0);
                let dx = px_c - (a.x + abx * t);
                let dy = py_c - (a.y + aby * t);
                if dx * dx + dy * dy <= r_sq {
                    mask[m_idx] = 1;
                }
            }
        }
    }

    mask
}

fn apply_mosaics_clipped(
    base_bgra: &[u8],
    out: &mut [u8],
    w: i32,
    h: i32,
    origin: (i32, i32),
    items: &[Annotation],
    clip: RectI32,
) {
    for item in items {
        let AnnotationKind::Mosaic {
            mode,
            shape,
            intensity,
        } = &item.kind
        else {
            continue;
        };
        let Some(bounds) = mosaic_item_local_bounds(item, w, h, origin) else {
            continue;
        };
        let Some(write_clip) = intersect_rect_local(bounds, clip) else {
            continue;
        };
        let strength = intensity.clamp(4.0, 48.0).round() as i32;
        match shape {
            MosaicShape::Rect(_) => {
                apply_mosaic_rect_into(
                    base_bgra,
                    out,
                    w,
                    h,
                    w,
                    (0, 0),
                    bounds,
                    write_clip,
                    *mode,
                    strength,
                );
            }
            MosaicShape::Brush(pts) => {
                let radius = brush_radius_px(item.style.stroke_width);
                let local_pts: Vec<PointF32> = pts
                    .iter()
                    .map(|p| PointF32::new(p.x - origin.0 as f32, p.y - origin.1 as f32))
                    .collect();

                // Compute filtered region into a compact buffer sized strictly to `write_clip`,
                // anchored to frame coordinates so incremental dirty-rect updates stay seamless
                // and block-aligned across growing brush strokes.
                let cw = write_clip.width;
                let ch = write_clip.height;
                let mut filtered = vec![0u8; (cw as usize) * (ch as usize) * 4];
                apply_mosaic_rect_into(
                    base_bgra,
                    &mut filtered,
                    w,
                    h,
                    cw,
                    (write_clip.x, write_clip.y),
                    RectI32::new(0, 0, w, h),
                    write_clip,
                    *mode,
                    strength,
                );

                let mask = rasterize_brush_mask(&local_pts, radius, write_clip);
                let cw_usize = cw as usize;
                let w_usize = w as usize;
                for ly in 0..(ch as usize) {
                    let mask_row = &mask[ly * cw_usize..(ly + 1) * cw_usize];
                    let src_row_base = ly * cw_usize * 4;
                    let dst_row_base =
                        ((write_clip.y as usize + ly) * w_usize + write_clip.x as usize) * 4;
                    for (lx, &m) in mask_row.iter().enumerate() {
                        if m != 0 {
                            let src_idx = src_row_base + lx * 4;
                            let dst_idx = dst_row_base + lx * 4;
                            out[dst_idx..dst_idx + 4]
                                .copy_from_slice(&filtered[src_idx..src_idx + 4]);
                        }
                    }
                }
            }
        }
    }
}

/// Flattens mosaic + vector annotations onto `base_bgra` in software (used for tests and fallback).
pub fn flatten_annotations_software(
    base_bgra: &[u8],
    width: u32,
    height: u32,
    origin: (i32, i32),
    items: &[Annotation],
) -> Vec<u8> {
    let mut out = apply_mosaic_annotations(base_bgra, width, height, origin, items);
    if out.is_empty() {
        return out;
    }
    let w = width as i32;
    let h = height as i32;

    for item in items {
        let color = item.style.color;
        let stroke = item.style.stroke_width.clamp(1.0, 32.0);
        match &item.kind {
            AnnotationKind::Mosaic { .. } => {}
            AnnotationKind::Rect { rect } => {
                let r = RectI32::new(
                    rect.x - origin.0,
                    rect.y - origin.1,
                    rect.width,
                    rect.height,
                );
                if item.style.filled {
                    fill_rect(&mut out, w, h, r, color);
                } else {
                    stroke_rect(&mut out, w, h, r, stroke.round() as i32, color);
                }
            }
            AnnotationKind::Ellipse { rect } => {
                let r = RectI32::new(
                    rect.x - origin.0,
                    rect.y - origin.1,
                    rect.width,
                    rect.height,
                );
                draw_ellipse(&mut out, w, h, r, stroke, item.style.filled, color);
            }
            AnnotationKind::Line { start, end } => {
                let a = PointF32::new(start.x - origin.0 as f32, start.y - origin.1 as f32);
                let b = PointF32::new(end.x - origin.0 as f32, end.y - origin.1 as f32);
                draw_capsule_segment(&mut out, w, h, a, b, stroke * 0.5, color);
            }
            AnnotationKind::Arrow { start, end, style } => {
                let a = PointF32::new(start.x - origin.0 as f32, start.y - origin.1 as f32);
                let b = PointF32::new(end.x - origin.0 as f32, end.y - origin.1 as f32);
                draw_arrow(&mut out, w, h, a, b, stroke, *style, color);
            }
            AnnotationKind::Freehand(pts) => {
                let smoothed = smooth_polyline(pts, 1.2);
                let shifted: Vec<PointF32> = smoothed
                    .into_iter()
                    .map(|p| PointF32::new(p.x - origin.0 as f32, p.y - origin.1 as f32))
                    .collect();
                draw_polyline(&mut out, w, h, &shifted, stroke * 0.5, color);
            }
            AnnotationKind::Highlighter(pts) => {
                let shifted: Vec<PointF32> = pts
                    .iter()
                    .map(|p| PointF32::new(p.x - origin.0 as f32, p.y - origin.1 as f32))
                    .collect();
                let hi = Rgba::rgba(color.r, color.g, color.b, 96);
                draw_polyline(&mut out, w, h, &shifted, (stroke * 2.5).max(8.0), hi);
            }
            AnnotationKind::StepBadge { center, tail, .. } => {
                let c = PointF32::new(center.x - origin.0 as f32, center.y - origin.1 as f32);
                if let Some(t) = tail {
                    let lt = PointF32::new(t.x - origin.0 as f32, t.y - origin.1 as f32);
                    draw_capsule_segment(&mut out, w, h, c, lt, 2.5, color);
                }
                draw_filled_circle(&mut out, w, h, c, 13.0, color);
            }
            AnnotationKind::Text { .. } => {
                // Text rasterization with CJK font shaping is rendered by Direct2D/DirectWrite on Windows.
            }
        }
    }

    out
}

/// Exact 40-bit fixed-point reciprocal limit for box downscaling.
/// For every `count in 1..=65_536` and channel sum `s in 0..=(255 * count)`,
/// `255 * count * (count - 1) < 2^40`, so `(s * ceil(2^40 / count)) >> 40 == s / count` exactly.
const BOX_RECIP_SHIFT: u32 = 40;
const BOX_RECIP_MAX_COUNT: usize = 65_536;

/// Precomputes horizontal `(sx0, sx1)` source pixel spans for box-downscaling `src_w` to `dst_w`.
pub(crate) fn compute_box_x_spans(src_w: u32, dst_w: u32) -> Vec<(usize, usize)> {
    let mut spans = Vec::with_capacity(dst_w as usize);
    let sw = src_w as u64;
    let dw = dst_w as u64;
    for dx in 0..dw {
        let sx0 = (dx * sw) / dw;
        let sx1 = (((dx + 1) * sw) / dw).max(sx0 + 1).min(sw);
        spans.push((sx0 as usize, sx1 as usize));
    }
    spans
}

/// Accumulates source rows `[sy0..sy1)` (width `src_w`) in row-major order into one BGRA8 output
/// row of width `x_spans.len()` using precomputed horizontal spans and a reusable `row_sums` buffer.
#[allow(clippy::too_many_arguments)]
pub(crate) fn downscale_bgra_row_band_into(
    src: &[u8],
    src_w: usize,
    sy0: usize,
    sy1: usize,
    x_spans: &[(usize, usize)],
    min_col_count: usize,
    row_sums: &mut [[u64; 4]],
    dst_row: &mut [u8],
) {
    row_sums.fill([0u64; 4]);
    let src_stride = src_w * 4;
    for sy in sy0..sy1 {
        let src_row = &src[sy * src_stride..(sy + 1) * src_stride];
        for (acc, &(sx0, sx1)) in row_sums.iter_mut().zip(x_spans) {
            let mut b = 0u32;
            let mut g = 0u32;
            let mut r = 0u32;
            let mut a = 0u32;
            for px in src_row[sx0 * 4..sx1 * 4].as_chunks::<4>().0 {
                b += px[0] as u32;
                g += px[1] as u32;
                r += px[2] as u32;
                a += px[3] as u32;
            }
            acc[0] += b as u64;
            acc[1] += g as u64;
            acc[2] += r as u64;
            acc[3] += a as u64;
        }
    }

    let row_count = sy1.saturating_sub(sy0).max(1);
    let count_lo = row_count.saturating_mul(min_col_count.max(1));
    let count_hi = row_count.saturating_mul(min_col_count.max(1) + 1);
    let recip_lo = if count_lo <= BOX_RECIP_MAX_COUNT {
        (1u64 << BOX_RECIP_SHIFT).div_ceil(count_lo as u64)
    } else {
        0
    };
    let recip_hi = if count_hi <= BOX_RECIP_MAX_COUNT {
        (1u64 << BOX_RECIP_SHIFT).div_ceil(count_hi as u64)
    } else {
        0
    };

    for ((out_px, acc), &(sx0, sx1)) in dst_row
        .as_chunks_mut::<4>()
        .0
        .iter_mut()
        .zip(row_sums.iter())
        .zip(x_spans)
    {
        let count = row_count.saturating_mul(sx1.saturating_sub(sx0)).max(1);
        if count == count_lo && recip_lo != 0 {
            out_px[0] = ((acc[0] * recip_lo) >> BOX_RECIP_SHIFT) as u8;
            out_px[1] = ((acc[1] * recip_lo) >> BOX_RECIP_SHIFT) as u8;
            out_px[2] = ((acc[2] * recip_lo) >> BOX_RECIP_SHIFT) as u8;
            out_px[3] = ((acc[3] * recip_lo) >> BOX_RECIP_SHIFT) as u8;
        } else if count == count_hi && recip_hi != 0 {
            out_px[0] = ((acc[0] * recip_hi) >> BOX_RECIP_SHIFT) as u8;
            out_px[1] = ((acc[1] * recip_hi) >> BOX_RECIP_SHIFT) as u8;
            out_px[2] = ((acc[2] * recip_hi) >> BOX_RECIP_SHIFT) as u8;
            out_px[3] = ((acc[3] * recip_hi) >> BOX_RECIP_SHIFT) as u8;
        } else {
            let denom = count as u64;
            out_px[0] = (acc[0] / denom) as u8;
            out_px[1] = (acc[1] / denom) as u8;
            out_px[2] = (acc[2] / denom) as u8;
            out_px[3] = (acc[3] / denom) as u8;
        }
    }
}

/// Area-averaged aspect-preserving downscaler for Dynamic Island thumbnail previews.
pub fn downscale_bgra_box(
    src: &[u8],
    src_w: u32,
    src_h: u32,
    max_w: u32,
    max_h: u32,
) -> (u32, u32, Vec<u8>) {
    if src_w == 0 || src_h == 0 || max_w == 0 || max_h == 0 {
        return (0, 0, Vec::new());
    }
    let expected = (src_w as usize)
        .checked_mul(src_h as usize)
        .and_then(|n| n.checked_mul(4))
        .unwrap_or(0);
    if expected == 0 || src.len() < expected {
        return (0, 0, Vec::new());
    }

    let scale = (max_w as f64 / src_w as f64)
        .min(max_h as f64 / src_h as f64)
        .min(1.0);
    let dst_w = ((src_w as f64 * scale).round() as u32).max(1).min(max_w);
    let dst_h = ((src_h as f64 * scale).round() as u32).max(1).min(max_h);

    if dst_w == src_w && dst_h == src_h {
        return (dst_w, dst_h, src[..expected].to_vec());
    }

    let x_spans = compute_box_x_spans(src_w, dst_w);
    let min_col_count = (src_w / dst_w).max(1) as usize;
    let dst_row_bytes = (dst_w as usize) * 4;
    let mut dst = vec![0u8; dst_row_bytes * (dst_h as usize)];
    let mut row_sums = vec![[0u64; 4]; dst_w as usize];

    let sh = src_h as u64;
    let dh = dst_h as u64;
    for dy in 0..dh {
        let sy0 = ((dy * sh) / dh) as usize;
        let sy1 = (((dy + 1) * sh) / dh).max(sy0 as u64 + 1).min(sh) as usize;
        let dst_off = (dy as usize) * dst_row_bytes;
        downscale_bgra_row_band_into(
            src,
            src_w as usize,
            sy0,
            sy1,
            &x_spans,
            min_col_count,
            &mut row_sums,
            &mut dst[dst_off..dst_off + dst_row_bytes],
        );
    }
    (dst_w, dst_h, dst)
}

/// Exact fixed-point reciprocals `ceil(2^20 / d)` for `d in 1..=41` (max blur window `2*20 + 1`).
/// For every `d in 1..=41` and `s in 0..=(255 * d)`, `(s * RECIP_20[d]) >> 20 == s / d`.
const RECIP_20: [u32; 42] = {
    let mut tbl = [0u32; 42];
    let mut d = 1usize;
    while d < 42 {
        tbl[d] = (1u32 << 20).div_ceil(d as u32);
        d += 1;
    }
    tbl
};

#[allow(clippy::too_many_arguments)]
fn apply_mosaic_rect_into(
    src: &[u8],
    dst: &mut [u8],
    w: i32,
    h: i32,
    dst_stride_px: i32,
    dst_origin: (i32, i32),
    rect: RectI32,
    write_clip: RectI32,
    mode: MosaicMode,
    strength: i32,
) {
    let x0 = rect.x.clamp(0, w);
    let y0 = rect.y.clamp(0, h);
    let x1 = rect.right().clamp(0, w);
    let y1 = rect.bottom().clamp(0, h);
    if x1 <= x0 || y1 <= y0 {
        return;
    }

    let cx0 = x0.max(write_clip.x);
    let cy0 = y0.max(write_clip.y);
    let cx1 = x1.min(write_clip.right());
    let cy1 = y1.min(write_clip.bottom());
    if cx1 <= cx0 || cy1 <= cy0 {
        return;
    }

    match mode {
        MosaicMode::Pixelate => {
            let block = strength.clamp(4, 48);
            let first_by = y0 + ((cy0 - y0) / block) * block;
            let first_bx = x0 + ((cx0 - x0) / block) * block;
            let mut by = first_by;
            while by < cy1 {
                let by_end = (by + block).min(y1);
                let mut bx = first_bx;
                while bx < cx1 {
                    let bx_end = (bx + block).min(x1);
                    let mut sum = [0u64; 4];
                    let mut count = 0u64;
                    for py in by..by_end {
                        for px in bx..bx_end {
                            let idx = ((py * w + px) * 4) as usize;
                            sum[0] += src[idx] as u64;
                            sum[1] += src[idx + 1] as u64;
                            sum[2] += src[idx + 2] as u64;
                            sum[3] += src[idx + 3] as u64;
                            count += 1;
                        }
                    }
                    let avg = [
                        (sum[0] / count.max(1)) as u8,
                        (sum[1] / count.max(1)) as u8,
                        (sum[2] / count.max(1)) as u8,
                        (sum[3] / count.max(1)) as u8,
                    ];
                    let wy0 = by.max(cy0);
                    let wy1 = by_end.min(cy1);
                    let wx0 = bx.max(cx0);
                    let wx1 = bx_end.min(cx1);
                    for py in wy0..wy1 {
                        for px in wx0..wx1 {
                            let idx = (((py - dst_origin.1) * dst_stride_px + (px - dst_origin.0))
                                * 4) as usize;
                            dst[idx..idx + 4].copy_from_slice(&avg);
                        }
                    }
                    bx = bx_end;
                }
                by = by_end;
            }
        }
        MosaicMode::GaussianBlur => {
            // O(write_clip) 2-pass sliding-window separable box blur approximating Gaussian inside `rect`.
            let radius = (strength / 2).clamp(2, 20) as usize;
            let rw = (x1 - x0) as usize;
            let rh = (y1 - y0) as usize;
            let src_row_len = rw * 4;

            let write_lx0 = (cx0 - x0) as usize;
            let write_lx1 = (cx1 - x0) as usize;
            let write_w = write_lx1 - write_lx0;
            let tmp_row_len = write_w * 4;
            let write_ly0 = (cy0 - y0) as usize;
            let write_ly1 = (cy1 - y0) as usize;

            // Only compute horizontal rows and clipped columns needed to feed the vertical pass.
            let h_y0 = write_ly0.saturating_sub(radius);
            let h_y1_incl = (write_ly1 - 1 + radius).min(rh - 1);
            let h_rows = h_y1_incl - h_y0 + 1;
            let mut tmp = vec![0u8; h_rows * tmp_row_len];

            // Horizontal pass from src -> tmp using a 4-channel sliding window over `write_lx0..write_lx1`.
            let init_x0 = write_lx0.saturating_sub(radius);
            let init_x1 = (write_lx0 + radius).min(rw - 1);
            for sy in h_y0..=h_y1_incl {
                let py = y0 + sy as i32;
                let src_start = ((py * w + x0) * 4) as usize;
                let src_row = &src[src_start..src_start + src_row_len];
                let tmp_start = (sy - h_y0) * tmp_row_len;
                let tmp_row = &mut tmp[tmp_start..tmp_start + tmp_row_len];

                let mut sum = [0u32; 4];
                for sx in init_x0..=init_x1 {
                    let idx = sx * 4;
                    sum[0] += src_row[idx] as u32;
                    sum[1] += src_row[idx + 1] as u32;
                    sum[2] += src_row[idx + 2] as u32;
                    sum[3] += src_row[idx + 3] as u32;
                }
                let mut count = init_x1 - init_x0 + 1;
                let mul0 = RECIP_20[count];
                tmp_row[0] = ((sum[0] * mul0) >> 20) as u8;
                tmp_row[1] = ((sum[1] * mul0) >> 20) as u8;
                tmp_row[2] = ((sum[2] * mul0) >> 20) as u8;
                tmp_row[3] = ((sum[3] * mul0) >> 20) as u8;

                if rw > 2 * radius + 1 {
                    // Left ramp: window grows on the right (lx in write_lx0+1..min(write_lx1, radius+1)).
                    let left_end = write_lx1.min(radius + 1);
                    for lx in (write_lx0 + 1)..left_end {
                        let in_idx = (lx + radius) * 4;
                        sum[0] += src_row[in_idx] as u32;
                        sum[1] += src_row[in_idx + 1] as u32;
                        sum[2] += src_row[in_idx + 2] as u32;
                        sum[3] += src_row[in_idx + 3] as u32;
                        count += 1;
                        let mul = RECIP_20[count];
                        let tidx = (lx - write_lx0) * 4;
                        tmp_row[tidx] = ((sum[0] * mul) >> 20) as u8;
                        tmp_row[tidx + 1] = ((sum[1] * mul) >> 20) as u8;
                        tmp_row[tidx + 2] = ((sum[2] * mul) >> 20) as u8;
                        tmp_row[tidx + 3] = ((sum[3] * mul) >> 20) as u8;
                    }
                    // Interior: constant window width (2 * radius + 1), completely branch-free.
                    let full_mul = RECIP_20[2 * radius + 1];
                    let right_start = rw - radius;
                    let int_start = (write_lx0 + 1).max(radius + 1);
                    let int_end = write_lx1.min(right_start);
                    for lx in int_start..int_end {
                        let out_idx = (lx - radius - 1) * 4;
                        let in_idx = (lx + radius) * 4;
                        sum[0] = sum[0] + src_row[in_idx] as u32 - src_row[out_idx] as u32;
                        sum[1] = sum[1] + src_row[in_idx + 1] as u32 - src_row[out_idx + 1] as u32;
                        sum[2] = sum[2] + src_row[in_idx + 2] as u32 - src_row[out_idx + 2] as u32;
                        sum[3] = sum[3] + src_row[in_idx + 3] as u32 - src_row[out_idx + 3] as u32;
                        let tidx = (lx - write_lx0) * 4;
                        tmp_row[tidx] = ((sum[0] * full_mul) >> 20) as u8;
                        tmp_row[tidx + 1] = ((sum[1] * full_mul) >> 20) as u8;
                        tmp_row[tidx + 2] = ((sum[2] * full_mul) >> 20) as u8;
                        tmp_row[tidx + 3] = ((sum[3] * full_mul) >> 20) as u8;
                    }
                    // Right ramp: window shrinks on the left (lx in max(write_lx0+1, rw-radius)..write_lx1).
                    let ramp_right_start = (write_lx0 + 1).max(right_start);
                    for lx in ramp_right_start..write_lx1 {
                        let out_idx = (lx - radius - 1) * 4;
                        sum[0] -= src_row[out_idx] as u32;
                        sum[1] -= src_row[out_idx + 1] as u32;
                        sum[2] -= src_row[out_idx + 2] as u32;
                        sum[3] -= src_row[out_idx + 3] as u32;
                        count -= 1;
                        let mul = RECIP_20[count];
                        let tidx = (lx - write_lx0) * 4;
                        tmp_row[tidx] = ((sum[0] * mul) >> 20) as u8;
                        tmp_row[tidx + 1] = ((sum[1] * mul) >> 20) as u8;
                        tmp_row[tidx + 2] = ((sum[2] * mul) >> 20) as u8;
                        tmp_row[tidx + 3] = ((sum[3] * mul) >> 20) as u8;
                    }
                } else {
                    for lx in (write_lx0 + 1)..write_lx1 {
                        if lx > radius {
                            let out_idx = (lx - radius - 1) * 4;
                            sum[0] -= src_row[out_idx] as u32;
                            sum[1] -= src_row[out_idx + 1] as u32;
                            sum[2] -= src_row[out_idx + 2] as u32;
                            sum[3] -= src_row[out_idx + 3] as u32;
                            count -= 1;
                        }
                        if lx + radius < rw {
                            let in_idx = (lx + radius) * 4;
                            sum[0] += src_row[in_idx] as u32;
                            sum[1] += src_row[in_idx + 1] as u32;
                            sum[2] += src_row[in_idx + 2] as u32;
                            sum[3] += src_row[in_idx + 3] as u32;
                            count += 1;
                        }
                        let mul = RECIP_20[count];
                        let tidx = (lx - write_lx0) * 4;
                        tmp_row[tidx] = ((sum[0] * mul) >> 20) as u8;
                        tmp_row[tidx + 1] = ((sum[1] * mul) >> 20) as u8;
                        tmp_row[tidx + 2] = ((sum[2] * mul) >> 20) as u8;
                        tmp_row[tidx + 3] = ((sum[3] * mul) >> 20) as u8;
                    }
                }
            }

            // Vertical pass from tmp -> dst using row-major column accumulators.
            let mut col_sum = vec![0u32; tmp_row_len];
            let init_y0 = h_y0;
            let init_y1 = (write_ly0 + radius).min(rh - 1);
            for sy in init_y0..=init_y1 {
                let tmp_start = (sy - h_y0) * tmp_row_len;
                let tmp_row = &tmp[tmp_start..tmp_start + tmp_row_len];
                for (s, &p) in col_sum.iter_mut().zip(tmp_row.iter()) {
                    *s += p as u32;
                }
            }
            let mut count_y = init_y1 - init_y0 + 1;

            let dst_stride_bytes = (dst_stride_px as usize) * 4;
            let dst_x_off = ((cx0 - dst_origin.0) as usize) * 4;

            for ly in write_ly0..write_ly1 {
                if ly > write_ly0 {
                    if ly > radius {
                        let out_y = ly - radius - 1;
                        let out_start = (out_y - h_y0) * tmp_row_len;
                        let out_row = &tmp[out_start..out_start + tmp_row_len];
                        for (s, &p) in col_sum.iter_mut().zip(out_row.iter()) {
                            *s -= p as u32;
                        }
                        count_y -= 1;
                    }
                    if ly + radius < rh {
                        let in_y = ly + radius;
                        let in_start = (in_y - h_y0) * tmp_row_len;
                        let in_row = &tmp[in_start..in_start + tmp_row_len];
                        for (s, &p) in col_sum.iter_mut().zip(in_row.iter()) {
                            *s += p as u32;
                        }
                        count_y += 1;
                    }
                }
                let py = y0 + ly as i32;
                let dst_start = ((py - dst_origin.1) as usize) * dst_stride_bytes + dst_x_off;
                let dst_slice = &mut dst[dst_start..dst_start + tmp_row_len];
                let mul_y = RECIP_20[count_y];
                for (d, &s) in dst_slice.iter_mut().zip(col_sum.iter()) {
                    *d = ((s * mul_y) >> 20) as u8;
                }
            }
        }
    }
}

#[cfg(test)]
fn point_near_polyline(pt: PointF32, pts: &[PointF32], radius: f32) -> bool {
    if pts.len() == 1 {
        return pt.distance_to(pts[0]) <= radius;
    }
    pts.windows(2)
        .any(|w| point_to_seg_dist(pt, w[0], w[1]) <= radius)
}

fn point_to_seg_dist(p: PointF32, a: PointF32, b: PointF32) -> f32 {
    let abx = b.x - a.x;
    let aby = b.y - a.y;
    let len_sq = abx * abx + aby * aby;
    if len_sq <= 1e-6 {
        return p.distance_to(a);
    }
    let t = (((p.x - a.x) * abx + (p.y - a.y) * aby) / len_sq).clamp(0.0, 1.0);
    let proj = PointF32::new(a.x + abx * t, a.y + aby * t);
    p.distance_to(proj)
}

fn blend_pixel(buf: &mut [u8], w: i32, h: i32, x: i32, y: i32, color: Rgba) {
    if x < 0 || y < 0 || x >= w || y >= h || color.a == 0 {
        return;
    }
    let idx = ((y * w + x) * 4) as usize;
    if color.a == 255 {
        buf[idx] = color.b;
        buf[idx + 1] = color.g;
        buf[idx + 2] = color.r;
        buf[idx + 3] = 255;
        return;
    }
    let a = color.a as u32;
    let inv = 255 - a;
    buf[idx] = ((color.b as u32 * a + buf[idx] as u32 * inv + 127) / 255) as u8;
    buf[idx + 1] = ((color.g as u32 * a + buf[idx + 1] as u32 * inv + 127) / 255) as u8;
    buf[idx + 2] = ((color.r as u32 * a + buf[idx + 2] as u32 * inv + 127) / 255) as u8;
    buf[idx + 3] = 255;
}

fn fill_rect(buf: &mut [u8], w: i32, h: i32, rect: RectI32, color: Rgba) {
    let x0 = rect.x.clamp(0, w);
    let y0 = rect.y.clamp(0, h);
    let x1 = rect.right().clamp(0, w);
    let y1 = rect.bottom().clamp(0, h);
    for py in y0..y1 {
        for px in x0..x1 {
            blend_pixel(buf, w, h, px, py, color);
        }
    }
}

fn stroke_rect(buf: &mut [u8], w: i32, h: i32, rect: RectI32, stroke: i32, color: Rgba) {
    let t = stroke.max(1);
    fill_rect(
        buf,
        w,
        h,
        RectI32::new(rect.x, rect.y, rect.width, t),
        color,
    );
    fill_rect(
        buf,
        w,
        h,
        RectI32::new(rect.x, rect.bottom() - t, rect.width, t),
        color,
    );
    fill_rect(
        buf,
        w,
        h,
        RectI32::new(rect.x, rect.y + t, t, (rect.height - t * 2).max(0)),
        color,
    );
    fill_rect(
        buf,
        w,
        h,
        RectI32::new(
            rect.right() - t,
            rect.y + t,
            t,
            (rect.height - t * 2).max(0),
        ),
        color,
    );
}

fn draw_ellipse(
    buf: &mut [u8],
    w: i32,
    h: i32,
    rect: RectI32,
    stroke: f32,
    filled: bool,
    color: Rgba,
) {
    if rect.width <= 0 || rect.height <= 0 {
        return;
    }
    let rx = rect.width as f32 * 0.5;
    let ry = rect.height as f32 * 0.5;
    let cx = rect.x as f32 + rx;
    let cy = rect.y as f32 + ry;
    let pad = stroke.ceil() as i32 + 1;
    let x0 = (rect.x - pad).clamp(0, w);
    let y0 = (rect.y - pad).clamp(0, h);
    let x1 = (rect.right() + pad).clamp(0, w);
    let y1 = (rect.bottom() + pad).clamp(0, h);
    let half_s = stroke * 0.5;
    let orx = rx + half_s;
    let ory = ry + half_s;
    let irx = (rx - half_s).max(0.0);
    let iry = (ry - half_s).max(0.0);

    for py in y0..y1 {
        for px in x0..x1 {
            let dx = px as f32 + 0.5 - cx;
            let dy = py as f32 + 0.5 - cy;
            let outer = (dx * dx) / (orx * orx).max(1e-4) + (dy * dy) / (ory * ory).max(1e-4);
            if outer > 1.0 {
                continue;
            }
            if filled || irx <= 0.5 || iry <= 0.5 {
                blend_pixel(buf, w, h, px, py, color);
            } else {
                let inner = (dx * dx) / (irx * irx) + (dy * dy) / (iry * iry);
                if inner >= 1.0 {
                    blend_pixel(buf, w, h, px, py, color);
                }
            }
        }
    }
}

fn draw_filled_circle(buf: &mut [u8], w: i32, h: i32, c: PointF32, radius: f32, color: Rgba) {
    let r = radius.max(0.5);
    let x0 = (c.x - r).floor().max(0.0) as i32;
    let y0 = (c.y - r).floor().max(0.0) as i32;
    let x1 = ((c.x + r).ceil() as i32).min(w);
    let y1 = ((c.y + r).ceil() as i32).min(h);
    let r2 = r * r;
    for py in y0..y1 {
        for px in x0..x1 {
            let dx = px as f32 + 0.5 - c.x;
            let dy = py as f32 + 0.5 - c.y;
            if dx * dx + dy * dy <= r2 {
                blend_pixel(buf, w, h, px, py, color);
            }
        }
    }
}

fn draw_capsule_segment(
    buf: &mut [u8],
    w: i32,
    h: i32,
    a: PointF32,
    b: PointF32,
    radius: f32,
    color: Rgba,
) {
    let r = radius.max(0.75);
    let x0 = (a.x.min(b.x) - r - 1.0).floor().max(0.0) as i32;
    let y0 = (a.y.min(b.y) - r - 1.0).floor().max(0.0) as i32;
    let x1 = ((a.x.max(b.x) + r + 1.0).ceil() as i32).min(w);
    let y1 = ((a.y.max(b.y) + r + 1.0).ceil() as i32).min(h);
    for py in y0..y1 {
        for px in x0..x1 {
            let pt = PointF32::new(px as f32 + 0.5, py as f32 + 0.5);
            if point_to_seg_dist(pt, a, b) <= r {
                blend_pixel(buf, w, h, px, py, color);
            }
        }
    }
}

fn draw_polyline(buf: &mut [u8], w: i32, h: i32, pts: &[PointF32], radius: f32, color: Rgba) {
    if pts.is_empty() {
        return;
    }
    if pts.len() == 1 {
        draw_filled_circle(buf, w, h, pts[0], radius, color);
        return;
    }
    for seg in pts.windows(2) {
        draw_capsule_segment(buf, w, h, seg[0], seg[1], radius, color);
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_arrow(
    buf: &mut [u8],
    w: i32,
    h: i32,
    start: PointF32,
    end: PointF32,
    stroke: f32,
    style: ArrowStyle,
    color: Rgba,
) {
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    let len = (dx * dx + dy * dy).sqrt();
    if len <= 1.0 {
        return;
    }
    let ux = dx / len;
    let uy = dy / len;
    let px = -uy;
    let py = ux;

    let head_len = (stroke * 4.2 + 8.0).min(len * 0.45);
    let head_half_w = stroke * 2.1 + 4.0;

    draw_capsule_segment(buf, w, h, start, end, stroke * 0.5, color);

    let tip_base = PointF32::new(end.x - ux * head_len, end.y - uy * head_len);
    let left = PointF32::new(tip_base.x + px * head_half_w, tip_base.y + py * head_half_w);
    let right = PointF32::new(tip_base.x - px * head_half_w, tip_base.y - py * head_half_w);
    fill_triangle(buf, w, h, end, left, right, color);

    if matches!(style, ArrowStyle::Double) {
        let s_base = PointF32::new(start.x + ux * head_len, start.y + uy * head_len);
        let sl = PointF32::new(s_base.x + px * head_half_w, s_base.y + py * head_half_w);
        let sr = PointF32::new(s_base.x - px * head_half_w, s_base.y - py * head_half_w);
        fill_triangle(buf, w, h, start, sl, sr, color);
    }
}

fn fill_triangle(
    buf: &mut [u8],
    w: i32,
    h: i32,
    a: PointF32,
    b: PointF32,
    c: PointF32,
    color: Rgba,
) {
    let x0 = a.x.min(b.x).min(c.x).floor().max(0.0) as i32;
    let y0 = a.y.min(b.y).min(c.y).floor().max(0.0) as i32;
    let x1 = (a.x.max(b.x).max(c.x).ceil() as i32).min(w);
    let y1 = (a.y.max(b.y).max(c.y).ceil() as i32).min(h);
    let edge = |p0: PointF32, p1: PointF32, q: PointF32| {
        (q.x - p0.x) * (p1.y - p0.y) - (q.y - p0.y) * (p1.x - p0.x)
    };
    for py in y0..y1 {
        for px in x0..x1 {
            let q = PointF32::new(px as f32 + 0.5, py as f32 + 0.5);
            let e0 = edge(a, b, q);
            let e1 = edge(b, c, q);
            let e2 = edge(c, a, q);
            let same_sign =
                (e0 >= 0.0 && e1 >= 0.0 && e2 >= 0.0) || (e0 <= 0.0 && e1 <= 0.0 && e2 <= 0.0);
            if same_sign {
                blend_pixel(buf, w, h, px, py, color);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use dland_core::annotation::{AnnotationDocument, AnnotationStyle};

    use super::*;

    #[test]
    fn non_destructive_mosaic_and_vector_flatten_modify_only_targeted_region() {
        // 32x32 checkerboard: alternating pure black & pure white.
        let w = 32u32;
        let h = 32u32;
        let mut base = vec![0u8; (w * h * 4) as usize];
        for y in 0..h {
            for x in 0..w {
                let v = if (x + y) % 2 == 0 { 0u8 } else { 255u8 };
                let idx = ((y * w + x) * 4) as usize;
                base[idx] = v;
                base[idx + 1] = v;
                base[idx + 2] = v;
                base[idx + 3] = 255;
            }
        }

        let mut doc = AnnotationDocument::new();
        doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(108, 208, 16, 16)),
                intensity: 8.0,
            },
            AnnotationStyle::default(),
        );
        doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(102, 202, 6, 6),
            },
            AnnotationStyle {
                color: Rgba::rgb(250, 81, 81),
                filled: true,
                ..Default::default()
            },
        );

        let flattened = flatten_annotations_software(&base, w, h, (100, 200), doc.items());
        // Pixel (10, 10) inside mosaic averages black+white to ~127.
        let m_idx = ((10 * w + 10) * 4) as usize;
        assert!((120..=135).contains(&flattened[m_idx]));
        // Pixel (3, 3) inside red filled rect is exact WeChat Red (BGR = 81, 81, 250).
        let r_idx = ((3 * w + 3) * 4) as usize;
        assert_eq!(&flattened[r_idx..r_idx + 4], &[81, 81, 250, 255]);
        // Pixel (30, 30) outside both annotations remains untouched.
        let u_idx = ((30 * w + 30) * 4) as usize;
        assert_eq!(&flattened[u_idx..u_idx + 4], &base[u_idx..u_idx + 4]);
    }

    #[test]
    fn downscales_thumbnail_preserving_aspect_ratio() {
        let src = vec![200u8; 400 * 200 * 4];
        let (tw, th, out) = downscale_bgra_box(&src, 400, 200, 64, 64);
        assert_eq!((tw, th), (64, 32));
        assert_eq!(out.len(), 64 * 32 * 4);
        assert_eq!(out[0], 200);
    }

    #[test]
    fn gaussian_blur_and_mosaic_brush_filter_only_stroked_pixels() {
        let w = 32u32;
        let h = 32u32;
        let mut base = vec![0u8; (w * h * 4) as usize];
        for y in 0..h {
            for x in 0..w {
                let v = if x < 16 { 0u8 } else { 240u8 };
                let idx = ((y * w + x) * 4) as usize;
                base[idx] = v;
                base[idx + 1] = v;
                base[idx + 2] = v;
                base[idx + 3] = 255;
            }
        }
        let mut doc = AnnotationDocument::new();
        doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Brush(vec![
                    PointF32::new(16.0, 12.0),
                    PointF32::new(16.0, 20.0),
                ]),
                intensity: 10.0,
            },
            AnnotationStyle {
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        let out = apply_mosaic_annotations(&base, w, h, (0, 0), doc.items());
        // Pixel right on the seam (16, 16) inside brush stroke is blurred between 0 and 240.
        let seam_idx = ((16 * w + 16) * 4) as usize;
        assert!(out[seam_idx] > 40 && out[seam_idx] < 200);
        // Far corner (0, 0) outside brush remains untouched at 0.
        assert_eq!(out[0], 0);
    }

    fn make_pattern_bgra(w: u32, h: u32) -> Vec<u8> {
        let mut buf = vec![0u8; (w * h * 4) as usize];
        for y in 0..h {
            for x in 0..w {
                let idx = ((y * w + x) * 4) as usize;
                buf[idx] = ((x * 37 + y * 17) % 256) as u8;
                buf[idx + 1] = ((x * 13 + y * 53 + 71) % 256) as u8;
                buf[idx + 2] = ((x * 7 + y * 29 + 193) % 256) as u8;
                buf[idx + 3] = 255;
            }
        }
        buf
    }

    fn reference_gaussian_blur_rect(
        src: &[u8],
        dst: &mut [u8],
        w: i32,
        h: i32,
        rect: RectI32,
        strength: i32,
    ) {
        let x0 = rect.x.clamp(0, w);
        let y0 = rect.y.clamp(0, h);
        let x1 = rect.right().clamp(0, w);
        let y1 = rect.bottom().clamp(0, h);
        if x1 <= x0 || y1 <= y0 {
            return;
        }
        let radius = (strength / 2).clamp(2, 20);
        let rw = (x1 - x0) as usize;
        let rh = (y1 - y0) as usize;
        let mut tmp = vec![0u8; rw * rh * 4];

        for ly in 0..rh {
            let py = y0 + ly as i32;
            for lx in 0..rw {
                let px = x0 + lx as i32;
                let sx0 = (px - radius).max(x0);
                let sx1 = (px + radius).min(x1 - 1);
                let mut sum = [0u64; 4];
                let mut count = 0u64;
                for sx in sx0..=sx1 {
                    let idx = ((py * w + sx) * 4) as usize;
                    sum[0] += src[idx] as u64;
                    sum[1] += src[idx + 1] as u64;
                    sum[2] += src[idx + 2] as u64;
                    sum[3] += src[idx + 3] as u64;
                    count += 1;
                }
                let tidx = (ly * rw + lx) * 4;
                tmp[tidx] = (sum[0] / count.max(1)) as u8;
                tmp[tidx + 1] = (sum[1] / count.max(1)) as u8;
                tmp[tidx + 2] = (sum[2] / count.max(1)) as u8;
                tmp[tidx + 3] = (sum[3] / count.max(1)) as u8;
            }
        }

        for ly in 0..rh {
            let py = y0 + ly as i32;
            let sy0 = (ly as i32 - radius).max(0) as usize;
            let sy1 = (ly as i32 + radius).min(rh as i32 - 1) as usize;
            for lx in 0..rw {
                let px = x0 + lx as i32;
                let mut sum = [0u64; 4];
                let mut count = 0u64;
                for sy in sy0..=sy1 {
                    let tidx = (sy * rw + lx) * 4;
                    sum[0] += tmp[tidx] as u64;
                    sum[1] += tmp[tidx + 1] as u64;
                    sum[2] += tmp[tidx + 2] as u64;
                    sum[3] += tmp[tidx + 3] as u64;
                    count += 1;
                }
                let didx = ((py * w + px) * 4) as usize;
                dst[didx] = (sum[0] / count.max(1)) as u8;
                dst[didx + 1] = (sum[1] / count.max(1)) as u8;
                dst[didx + 2] = (sum[2] / count.max(1)) as u8;
                dst[didx + 3] = (sum[3] / count.max(1)) as u8;
            }
        }
    }

    #[test]
    fn sliding_window_gaussian_blur_matches_reference_bit_for_bit() {
        let w = 64u32;
        let h = 48u32;
        let base = make_pattern_bgra(w, h);
        let origin = (-100, 50);

        let rects = [
            RectI32::new(-95, 55, 40, 30),
            RectI32::new(-100, 50, 64, 48),
            // Partially out of frame on all edges (boundary clamping).
            RectI32::new(-110, 40, 25, 22),
            RectI32::new(-50, 80, 30, 30),
        ];

        for intensity in [4.0f32, 10.0, 20.0, 48.0] {
            let strength = intensity.clamp(4.0, 48.0).round() as i32;
            for rect in rects {
                let mut doc = AnnotationDocument::new();
                doc.add(
                    AnnotationKind::Mosaic {
                        mode: MosaicMode::GaussianBlur,
                        shape: MosaicShape::Rect(rect),
                        intensity,
                    },
                    AnnotationStyle::default(),
                );
                let actual = apply_mosaic_annotations(&base, w, h, origin, doc.items());
                let mut expected = base.clone();
                let local = RectI32::new(
                    rect.x - origin.0,
                    rect.y - origin.1,
                    rect.width,
                    rect.height,
                );
                reference_gaussian_blur_rect(
                    &base,
                    &mut expected,
                    w as i32,
                    h as i32,
                    local,
                    strength,
                );
                assert_eq!(
                    actual, expected,
                    "mismatch for rect={rect:?}, intensity={intensity}"
                );
            }
        }
    }

    #[test]
    fn sliding_window_gaussian_blur_handles_small_rects_smaller_than_radius() {
        let w = 24u32;
        let h = 24u32;
        let base = make_pattern_bgra(w, h);

        // With intensity = 40.0 -> strength = 40 -> radius = 20, which exceeds all rect dims below.
        let small_rects = [
            RectI32::new(5, 5, 1, 1),
            RectI32::new(3, 4, 2, 1),
            RectI32::new(3, 4, 1, 3),
            RectI32::new(2, 2, 5, 4),
            RectI32::new(0, 0, 12, 3),
            RectI32::new(10, 10, 3, 14),
        ];

        for rect in small_rects {
            let mut doc = AnnotationDocument::new();
            doc.add(
                AnnotationKind::Mosaic {
                    mode: MosaicMode::GaussianBlur,
                    shape: MosaicShape::Rect(rect),
                    intensity: 40.0,
                },
                AnnotationStyle::default(),
            );
            let actual = apply_mosaic_annotations(&base, w, h, (0, 0), doc.items());
            let mut expected = base.clone();
            reference_gaussian_blur_rect(&base, &mut expected, w as i32, h as i32, rect, 40);
            assert_eq!(actual, expected, "small rect mismatch for {rect:?}");
        }
    }

    #[test]
    fn compact_brush_buffer_matches_reference_blur_and_pixelate() {
        let w = 48u32;
        let h = 40u32;
        let base = make_pattern_bgra(w, h);
        let origin = (10, -20);
        let pts = vec![
            PointF32::new(15.0, -12.0),
            PointF32::new(35.0, 2.0),
            PointF32::new(50.0, 15.0),
        ];
        let style = AnnotationStyle {
            stroke_width: 4.0,
            ..Default::default()
        };

        let mut doc = AnnotationDocument::new();
        doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Brush(pts.clone()),
                intensity: 16.0,
            },
            style.clone(),
        );
        let actual = apply_mosaic_annotations(&base, w, h, origin, doc.items());

        // Compute reference using full-frame reference blur + brush mask.
        let bounds = mosaic_annotations_bounds(w, h, origin, doc.items()).unwrap();
        let mut ref_filtered = base.clone();
        reference_gaussian_blur_rect(&base, &mut ref_filtered, w as i32, h as i32, bounds, 16);
        let mut expected = base.clone();
        let radius = (style.stroke_width * 2.5).clamp(6.0, 48.0).round();
        let local_pts: Vec<PointF32> = pts
            .iter()
            .map(|p| PointF32::new(p.x - origin.0 as f32, p.y - origin.1 as f32))
            .collect();
        for py in bounds.y..bounds.bottom() {
            for px in bounds.x..bounds.right() {
                let pt = PointF32::new(px as f32 + 0.5, py as f32 + 0.5);
                if point_near_polyline(pt, &local_pts, radius) {
                    let idx = ((py * w as i32 + px) * 4) as usize;
                    expected[idx..idx + 4].copy_from_slice(&ref_filtered[idx..idx + 4]);
                }
            }
        }
        assert_eq!(actual, expected);
    }

    #[test]
    fn dirty_region_updates_match_full_recompute_across_drag_overlap_undo_redo_delete() {
        let w = 80u32;
        let h = 60u32;
        let base = make_pattern_bgra(w, h);
        let origin = (100, 200);

        let union_opt = |a: Option<RectI32>, b: Option<RectI32>| -> Option<RectI32> {
            match (a, b) {
                (Some(ra), Some(rb)) => Some(RectI32::from_corners(
                    ra.x.min(rb.x),
                    ra.y.min(rb.y),
                    ra.right().max(rb.right()),
                    ra.bottom().max(rb.bottom()),
                )),
                (Some(r), None) | (None, Some(r)) => Some(r),
                (None, None) => None,
            }
        };

        let mut doc = AnnotationDocument::new();
        let mut incremental = base.clone();
        let mut prev_bounds: Option<RectI32> = None;

        let sync_and_assert = |doc: &AnnotationDocument,
                               incremental: &mut [u8],
                               prev_bounds: &mut Option<RectI32>| {
            let cur_bounds = mosaic_annotations_bounds(w, h, origin, doc.items());
            if let Some(dirty) = union_opt(*prev_bounds, cur_bounds) {
                update_mosaic_annotations_region(
                    &base,
                    incremental,
                    w,
                    h,
                    origin,
                    doc.items(),
                    dirty,
                );
            }
            *prev_bounds = cur_bounds;
            let full = apply_mosaic_annotations(&base, w, h, origin, doc.items());
            assert_eq!(incremental, full.as_slice());
        };

        // 1. Add a stationary Pixelate rect mosaic.
        let pix_id = doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(110, 210, 24, 20)),
                intensity: 8.0,
            },
            AnnotationStyle::default(),
        );
        sync_and_assert(&doc, &mut incremental, &mut prev_bounds);

        // 2. Add a GaussianBlur rect mosaic overlapping the first one.
        let blur_id = doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Rect(RectI32::new(120, 215, 30, 22)),
                intensity: 14.0,
            },
            AnnotationStyle::default(),
        );
        sync_and_assert(&doc, &mut incremental, &mut prev_bounds);

        // 3. Simulate dragging the GaussianBlur mosaic across several positions.
        for (dx, dy) in [(5.0, 3.0), (8.0, -4.0), (-15.0, 10.0), (20.0, 5.0)] {
            assert!(doc.translate_live(blur_id, dx, dy));
            sync_and_assert(&doc, &mut incremental, &mut prev_bounds);
        }

        // 4. Add a Brush mosaic overlapping both, then test partial dirty rect update.
        doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Brush(vec![
                    PointF32::new(115.0, 220.0),
                    PointF32::new(145.0, 235.0),
                ]),
                intensity: 12.0,
            },
            AnnotationStyle {
                stroke_width: 3.0,
                ..Default::default()
            },
        );
        sync_and_assert(&doc, &mut incremental, &mut prev_bounds);

        // Partial dirty rect smaller than the mosaics must preserve z-order outside and inside clip.
        let partial_dirty = RectI32::new(15, 15, 20, 15);
        update_mosaic_annotations_region(
            &base,
            &mut incremental,
            w,
            h,
            origin,
            doc.items(),
            partial_dirty,
        );
        assert_eq!(
            incremental,
            apply_mosaic_annotations(&base, w, h, origin, doc.items())
        );

        // 5. Undo brush, undo blur, redo blur, delete remaining — stale pixels must be cleared.
        assert!(doc.undo());
        sync_and_assert(&doc, &mut incremental, &mut prev_bounds);
        assert!(doc.undo());
        sync_and_assert(&doc, &mut incremental, &mut prev_bounds);
        assert!(doc.redo());
        sync_and_assert(&doc, &mut incremental, &mut prev_bounds);
        assert!(doc.remove(blur_id));
        sync_and_assert(&doc, &mut incremental, &mut prev_bounds);
        assert!(doc.remove(pix_id));
        sync_and_assert(&doc, &mut incremental, &mut prev_bounds);
        assert_eq!(incremental, base);
    }

    #[test]
    fn recip_20_table_is_exact_for_all_valid_blur_sums() {
        for (d, &mul) in RECIP_20.iter().enumerate().skip(1) {
            let d32 = d as u32;
            for s in 0..=(255 * d32) {
                assert_eq!(
                    (s * mul) >> 20,
                    s / d32,
                    "reciprocal mismatch for s={s}, d={d}"
                );
            }
        }
    }

    fn solid_bgra(w: u32, h: u32, px: [u8; 4]) -> Vec<u8> {
        px.repeat((w * h) as usize)
    }

    fn pixel_at(buf: &[u8], w: u32, x: u32, y: u32) -> [u8; 4] {
        let idx = ((y * w + x) * 4) as usize;
        [buf[idx], buf[idx + 1], buf[idx + 2], buf[idx + 3]]
    }

    fn expected_blend_bgra(dst: [u8; 4], src: Rgba) -> [u8; 4] {
        let a = src.a as u32;
        let inv = 255 - a;
        [
            ((src.b as u32 * a + dst[0] as u32 * inv + 127) / 255) as u8,
            ((src.g as u32 * a + dst[1] as u32 * inv + 127) / 255) as u8,
            ((src.r as u32 * a + dst[2] as u32 * inv + 127) / 255) as u8,
            255,
        ]
    }

    #[test]
    fn stroked_rect_draws_border_only_and_respects_origin_and_clipping() {
        let bg = [10, 20, 30, 255];
        let w = 32u32;
        let h = 32u32;
        let base = solid_bgra(w, h, bg);
        let origin = (100, 200);
        let stroke_color = Rgba::rgb(250, 81, 81);
        let stroke_bgra = [81, 81, 250, 255];

        let mut doc = AnnotationDocument::new();
        // Interior rect: local (4, 6, 16, 12) with 2px stroke.
        doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(104, 206, 16, 12),
            },
            AnnotationStyle {
                color: stroke_color,
                stroke_width: 2.0,
                filled: false,
                ..Default::default()
            },
        );
        // Partially offscreen rect: local (-4, -2, 8, 8) with 2px stroke.
        doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(96, 198, 8, 8),
            },
            AnnotationStyle {
                color: Rgba::rgb(7, 193, 96),
                stroke_width: 2.0,
                filled: false,
                ..Default::default()
            },
        );

        let out = flatten_annotations_software(&base, w, h, origin, doc.items());

        // Top, bottom, left, right borders of the interior rect.
        assert_eq!(pixel_at(&out, w, 10, 6), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 10, 7), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 10, 16), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 10, 17), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 4, 12), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 5, 12), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 18, 12), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 19, 12), stroke_bgra);
        // Interior and exterior of the interior rect remain untouched.
        assert_eq!(pixel_at(&out, w, 10, 12), bg);
        assert_eq!(pixel_at(&out, w, 3, 12), bg);
        assert_eq!(pixel_at(&out, w, 20, 12), bg);
        assert_eq!(pixel_at(&out, w, 10, 5), bg);
        assert_eq!(pixel_at(&out, w, 10, 18), bg);

        // Visible clipped borders of the offscreen rect (right: x in 2..4, bottom: y in 4..6).
        let green_bgra = [96, 193, 7, 255];
        assert_eq!(pixel_at(&out, w, 3, 2), green_bgra);
        assert_eq!(pixel_at(&out, w, 1, 5), green_bgra);
        // Interior of clipped rect at (0, 0) remains background.
        assert_eq!(pixel_at(&out, w, 0, 0), bg);
    }

    #[test]
    fn ellipse_filled_and_stroked_render_expected_pixels_and_skip_degenerate() {
        let bg = [12, 24, 36, 255];
        let w = 48u32;
        let h = 48u32;
        let base = solid_bgra(w, h, bg);
        let origin = (20, 30);

        // Filled ellipse: local (4, 4, 20, 16), center (14.0, 12.0).
        let fill_color = Rgba::rgb(16, 174, 255);
        let fill_bgra = [255, 174, 16, 255];
        // Stroked ellipse: local (22, 24, 20, 16), center (32.0, 32.0), stroke 4.0.
        let stroke_color = Rgba::rgb(255, 195, 0);
        let stroke_bgra = [0, 195, 255, 255];
        // Tiny stroked ellipse where inner radius <= 0.5 fills solidly.
        let tiny_color = Rgba::rgb(124, 92, 255);
        let tiny_bgra = [255, 92, 124, 255];

        let mut doc = AnnotationDocument::new();
        doc.add(
            AnnotationKind::Ellipse {
                rect: RectI32::new(24, 34, 20, 16),
            },
            AnnotationStyle {
                color: fill_color,
                stroke_width: 2.0,
                filled: true,
                ..Default::default()
            },
        );
        doc.add(
            AnnotationKind::Ellipse {
                rect: RectI32::new(42, 54, 20, 16),
            },
            AnnotationStyle {
                color: stroke_color,
                stroke_width: 4.0,
                filled: false,
                ..Default::default()
            },
        );
        doc.add(
            AnnotationKind::Ellipse {
                rect: RectI32::new(21, 71, 2, 2),
            },
            AnnotationStyle {
                color: tiny_color,
                stroke_width: 2.0,
                filled: false,
                ..Default::default()
            },
        );

        let out = flatten_annotations_software(&base, w, h, origin, doc.items());

        // Filled ellipse: center and interior painted; bounding-box corner untouched.
        assert_eq!(pixel_at(&out, w, 14, 12), fill_bgra);
        assert_eq!(pixel_at(&out, w, 10, 12), fill_bgra);
        assert_eq!(pixel_at(&out, w, 4, 4), bg);
        assert_eq!(pixel_at(&out, w, 23, 19), bg);

        // Stroked ellipse: perimeter painted; center interior and exterior corner untouched.
        assert_eq!(pixel_at(&out, w, 32, 24), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 32, 39), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 22, 32), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 41, 32), stroke_bgra);
        assert_eq!(pixel_at(&out, w, 32, 32), bg);
        assert_eq!(pixel_at(&out, w, 22, 24), bg);

        // Tiny stroked ellipse fills center pixel cleanly.
        assert_eq!(pixel_at(&out, w, 1, 41), tiny_bgra);

        // Degenerate zero/negative dimensions must be safe no-ops.
        let mut degen_doc = AnnotationDocument::new();
        for bad_rect in [
            RectI32::new(25, 35, 0, 10),
            RectI32::new(25, 35, 10, 0),
            RectI32::new(25, 35, -5, 10),
        ] {
            degen_doc.add(
                AnnotationKind::Ellipse { rect: bad_rect },
                AnnotationStyle {
                    color: fill_color,
                    filled: true,
                    ..Default::default()
                },
            );
        }
        let degen_out = flatten_annotations_software(&base, w, h, origin, degen_doc.items());
        assert_eq!(degen_out, base);
    }

    #[test]
    fn step_badge_renders_circle_with_and_without_tail_and_text_is_noop() {
        let bg = [15, 25, 35, 255];
        let w = 64u32;
        let h = 64u32;
        let base = solid_bgra(w, h, bg);
        let origin = (10, 20);
        let badge_color = Rgba::rgb(250, 81, 81);
        let badge_bgra = [81, 81, 250, 255];

        // StepBadge without tail: local center (20.0, 20.0), radius 13.0.
        let mut no_tail_doc = AnnotationDocument::new();
        no_tail_doc.add(
            AnnotationKind::StepBadge {
                center: PointF32::new(30.0, 40.0),
                number: 1,
                tail: None,
            },
            AnnotationStyle {
                color: badge_color,
                ..Default::default()
            },
        );
        let no_tail = flatten_annotations_software(&base, w, h, origin, no_tail_doc.items());
        assert_eq!(pixel_at(&no_tail, w, 20, 20), badge_bgra);
        assert_eq!(pixel_at(&no_tail, w, 20, 30), badge_bgra);
        assert_eq!(pixel_at(&no_tail, w, 40, 20), bg);
        assert_eq!(pixel_at(&no_tail, w, 20, 45), bg);

        // StepBadge with tail: local center (20.0, 20.0), local tail (46.0, 20.0).
        let mut with_tail_doc = AnnotationDocument::new();
        with_tail_doc.add(
            AnnotationKind::StepBadge {
                center: PointF32::new(30.0, 40.0),
                number: 2,
                tail: Some(PointF32::new(56.0, 40.0)),
            },
            AnnotationStyle {
                color: badge_color,
                ..Default::default()
            },
        );
        let with_tail = flatten_annotations_software(&base, w, h, origin, with_tail_doc.items());
        assert_eq!(pixel_at(&with_tail, w, 20, 20), badge_bgra);
        assert_eq!(pixel_at(&with_tail, w, 40, 20), badge_bgra);
        assert_eq!(pixel_at(&with_tail, w, 46, 20), badge_bgra);
        assert_eq!(pixel_at(&with_tail, w, 40, 26), bg);

        // Text annotation is a safe no-op in software flattening.
        let mut text_doc = AnnotationDocument::new();
        text_doc.add(
            AnnotationKind::Text {
                pos: PointF32::new(20.0, 30.0),
                content: "DLAND 测试".to_string(),
            },
            AnnotationStyle {
                color: badge_color,
                ..Default::default()
            },
        );
        let text_out = flatten_annotations_software(&base, w, h, origin, text_doc.items());
        assert_eq!(text_out, base);
    }

    #[test]
    fn line_and_freehand_polyline_cover_empty_single_multi_and_zero_length() {
        let bg = [18, 28, 38, 255];
        let w = 48u32;
        let h = 48u32;
        let base = solid_bgra(w, h, bg);
        let origin = (5, 10);
        let color = Rgba::rgb(7, 193, 96);
        let bgra = [96, 193, 7, 255];

        // Diagonal Line + zero-length Line (exercises point_to_seg_dist len_sq <= 1e-6).
        let mut line_doc = AnnotationDocument::new();
        line_doc.add(
            AnnotationKind::Line {
                start: PointF32::new(15.0, 20.0),
                end: PointF32::new(35.0, 40.0),
            },
            AnnotationStyle {
                color,
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        line_doc.add(
            AnnotationKind::Line {
                start: PointF32::new(15.0, 45.0),
                end: PointF32::new(15.0, 45.0),
            },
            AnnotationStyle {
                color,
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        let line_out = flatten_annotations_software(&base, w, h, origin, line_doc.items());
        assert_eq!(pixel_at(&line_out, w, 10, 10), bgra);
        assert_eq!(pixel_at(&line_out, w, 20, 20), bgra);
        assert_eq!(pixel_at(&line_out, w, 30, 30), bgra);
        assert_eq!(pixel_at(&line_out, w, 10, 35), bgra);
        assert_eq!(pixel_at(&line_out, w, 30, 10), bg);

        // Empty Freehand polyline is a safe no-op.
        let mut empty_doc = AnnotationDocument::new();
        empty_doc.add(
            AnnotationKind::Freehand(vec![]),
            AnnotationStyle {
                color,
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        assert_eq!(
            flatten_annotations_software(&base, w, h, origin, empty_doc.items()),
            base
        );

        // Single-point Freehand polyline draws a filled circle at the point.
        let mut single_doc = AnnotationDocument::new();
        single_doc.add(
            AnnotationKind::Freehand(vec![PointF32::new(25.0, 30.0)]),
            AnnotationStyle {
                color,
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        let single_out = flatten_annotations_software(&base, w, h, origin, single_doc.items());
        assert_eq!(pixel_at(&single_out, w, 20, 20), bgra);
        assert_eq!(pixel_at(&single_out, w, 35, 35), bg);

        // Multi-point Freehand polyline draws connected capsule segments.
        let mut multi_doc = AnnotationDocument::new();
        multi_doc.add(
            AnnotationKind::Freehand(vec![
                PointF32::new(15.0, 20.0),
                PointF32::new(25.0, 20.0),
                PointF32::new(35.0, 30.0),
            ]),
            AnnotationStyle {
                color,
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        let multi_out = flatten_annotations_software(&base, w, h, origin, multi_doc.items());
        assert_eq!(pixel_at(&multi_out, w, 10, 10), bgra);
        assert_eq!(pixel_at(&multi_out, w, 30, 20), bgra);
        assert_eq!(pixel_at(&multi_out, w, 10, 40), bg);
    }

    #[test]
    fn arrow_renders_classic_and_double_heads_and_skips_tiny_arrows() {
        let bg = [22, 32, 42, 255];
        let w = 80u32;
        let h = 48u32;
        let base = solid_bgra(w, h, bg);
        let origin = (10, 20);
        let color = Rgba::rgb(250, 81, 81);
        let bgra = [81, 81, 250, 255];

        // Classic arrow: local (12, 24) -> (68, 24), stroke 2.0 (head_len = 16.4, head_half_w = 8.2).
        let mut classic_doc = AnnotationDocument::new();
        classic_doc.add(
            AnnotationKind::Arrow {
                start: PointF32::new(22.0, 44.0),
                end: PointF32::new(78.0, 44.0),
                style: ArrowStyle::Classic,
            },
            AnnotationStyle {
                color,
                stroke_width: 2.0,
                ..Default::default()
            },
        );
        let classic_out = flatten_annotations_software(&base, w, h, origin, classic_doc.items());
        // Shaft midpoint and arrowhead wings near `end` are painted.
        assert_eq!(pixel_at(&classic_out, w, 40, 24), bgra);
        assert_eq!(pixel_at(&classic_out, w, 54, 19), bgra);
        assert_eq!(pixel_at(&classic_out, w, 54, 29), bgra);
        // Off-axis wing positions near `start` remain untouched for Classic style.
        assert_eq!(pixel_at(&classic_out, w, 26, 19), bg);
        assert_eq!(pixel_at(&classic_out, w, 26, 29), bg);

        // Double arrow: arrowheads at both `end` and `start`.
        let mut double_doc = AnnotationDocument::new();
        double_doc.add(
            AnnotationKind::Arrow {
                start: PointF32::new(22.0, 44.0),
                end: PointF32::new(78.0, 44.0),
                style: ArrowStyle::Double,
            },
            AnnotationStyle {
                color,
                stroke_width: 2.0,
                ..Default::default()
            },
        );
        let double_out = flatten_annotations_software(&base, w, h, origin, double_doc.items());
        assert_eq!(pixel_at(&double_out, w, 40, 24), bgra);
        assert_eq!(pixel_at(&double_out, w, 54, 19), bgra);
        assert_eq!(pixel_at(&double_out, w, 54, 29), bgra);
        assert_eq!(pixel_at(&double_out, w, 26, 19), bgra);
        assert_eq!(pixel_at(&double_out, w, 26, 29), bgra);
        assert_eq!(pixel_at(&double_out, w, 40, 4), bg);

        // Arrow with length <= 1.0 must skip drawing entirely.
        let mut tiny_doc = AnnotationDocument::new();
        tiny_doc.add(
            AnnotationKind::Arrow {
                start: PointF32::new(30.0, 40.0),
                end: PointF32::new(30.6, 40.6),
                style: ArrowStyle::Double,
            },
            AnnotationStyle {
                color,
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        let tiny_out = flatten_annotations_software(&base, w, h, origin, tiny_doc.items());
        assert_eq!(tiny_out, base);
    }

    #[test]
    fn alpha_blending_matches_rounded_formula_and_skips_zero_alpha_or_oob() {
        let bg = [40, 100, 200, 255];
        let w = 40u32;
        let h = 40u32;
        let base = solid_bgra(w, h, bg);
        let origin = (10, 10);

        // 1. Highlighter renders with fixed alpha 96.
        let hi_rgb = Rgba::rgb(255, 220, 30);
        let mut hi_doc = AnnotationDocument::new();
        hi_doc.add(
            AnnotationKind::Highlighter(vec![PointF32::new(26.0, 26.0)]),
            AnnotationStyle {
                color: hi_rgb,
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        let hi_out = flatten_annotations_software(&base, w, h, origin, hi_doc.items());
        let expected_hi = expected_blend_bgra(bg, Rgba::rgba(hi_rgb.r, hi_rgb.g, hi_rgb.b, 96));
        assert_eq!(pixel_at(&hi_out, w, 16, 16), expected_hi);
        assert_eq!(pixel_at(&hi_out, w, 0, 0), bg);

        // 2. Semi-transparent filled Rect blends with exact rounded formula and alpha = 255.
        let semi = Rgba::rgba(10, 180, 240, 128);
        let mut semi_doc = AnnotationDocument::new();
        semi_doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(14, 14, 8, 8),
            },
            AnnotationStyle {
                color: semi,
                filled: true,
                ..Default::default()
            },
        );
        let semi_out = flatten_annotations_software(&base, w, h, origin, semi_doc.items());
        assert_eq!(pixel_at(&semi_out, w, 6, 6), expected_blend_bgra(bg, semi));
        assert_eq!(pixel_at(&semi_out, w, 30, 30), bg);

        // 3. Zero-alpha color leaves buffer untouched.
        let mut zero_doc = AnnotationDocument::new();
        zero_doc.add(
            AnnotationKind::Rect {
                rect: RectI32::new(10, 10, 20, 20),
            },
            AnnotationStyle {
                color: Rgba::rgba(255, 0, 0, 0),
                filled: true,
                ..Default::default()
            },
        );
        let zero_out = flatten_annotations_software(&base, w, h, origin, zero_doc.items());
        assert_eq!(zero_out, base);

        // 4. Out-of-bounds blend_pixel calls do not mutate buffer or panic.
        let mut oob_buf = base.clone();
        let opaque = Rgba::rgb(255, 255, 255);
        blend_pixel(&mut oob_buf, w as i32, h as i32, -1, 0, opaque);
        blend_pixel(&mut oob_buf, w as i32, h as i32, 0, -1, opaque);
        blend_pixel(&mut oob_buf, w as i32, h as i32, w as i32, 0, opaque);
        blend_pixel(&mut oob_buf, w as i32, h as i32, 0, h as i32, opaque);
        blend_pixel(
            &mut oob_buf,
            w as i32,
            h as i32,
            5,
            5,
            Rgba::rgba(1, 2, 3, 0),
        );
        assert_eq!(oob_buf, base);
    }

    #[test]
    fn mosaic_and_flatten_guards_handle_degenerate_buffers_empty_and_oob_shapes() {
        let w = 24u32;
        let h = 24u32;
        let base = make_pattern_bgra(w, h);

        // Zero dimensions and truncated buffers return empty / None.
        assert!(apply_mosaic_annotations(&base, 0, h, (0, 0), &[]).is_empty());
        assert!(apply_mosaic_annotations(&base, w, 0, (0, 0), &[]).is_empty());
        assert!(apply_mosaic_annotations(&base[..16], w, h, (0, 0), &[]).is_empty());
        assert!(flatten_annotations_software(&base[..16], w, h, (0, 0), &[]).is_empty());
        assert_eq!(mosaic_annotations_bounds(0, h, (0, 0), &[]), None);
        assert_eq!(mosaic_annotations_bounds(w, 0, (0, 0), &[]), None);

        let mut out = base.clone();
        let full = RectI32::new(0, 0, w as i32, h as i32);
        assert_eq!(
            update_mosaic_annotations_region(&base, &mut out, 0, h, (0, 0), &[], full),
            None
        );
        assert_eq!(
            update_mosaic_annotations_region(&base[..16], &mut out, w, h, (0, 0), &[], full),
            None
        );
        let mut short_out = vec![0u8; 16];
        assert_eq!(
            update_mosaic_annotations_region(&base, &mut short_out, w, h, (0, 0), &[], full),
            None
        );
        assert_eq!(
            update_mosaic_annotations_region(
                &base,
                &mut out,
                w,
                h,
                (0, 0),
                &[],
                RectI32::new(100, 100, 10, 10),
            ),
            None
        );
        assert_eq!(out, base);

        // Empty brush, out-of-bounds brush, and out-of-bounds rect are safe no-ops.
        let mut oob_doc = AnnotationDocument::new();
        oob_doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Brush(vec![]),
                intensity: 8.0,
            },
            AnnotationStyle::default(),
        );
        oob_doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Brush(vec![PointF32::new(200.0, 200.0)]),
                intensity: 10.0,
            },
            AnnotationStyle {
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        oob_doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Rect(RectI32::new(200, 200, 20, 20)),
                intensity: 8.0,
            },
            AnnotationStyle::default(),
        );
        assert_eq!(
            mosaic_annotations_bounds(w, h, (0, 0), oob_doc.items()),
            None
        );
        assert_eq!(
            apply_mosaic_annotations(&base, w, h, (0, 0), oob_doc.items()),
            base
        );

        // Single-point mosaic brush exercises point_near_polyline single-point path.
        let mut single_brush_doc = AnnotationDocument::new();
        single_brush_doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Brush(vec![PointF32::new(12.0, 12.0)]),
                intensity: 8.0,
            },
            AnnotationStyle {
                stroke_width: 2.0,
                ..Default::default()
            },
        );
        let single_brush_out =
            apply_mosaic_annotations(&base, w, h, (0, 0), single_brush_doc.items());
        assert_ne!(single_brush_out, base);
        assert_eq!(
            pixel_at(&single_brush_out, w, 0, 0),
            pixel_at(&base, w, 0, 0)
        );

        // Direct apply_mosaic_rect_into guards: empty clamped rect and disjoint write_clip.
        let mut dst = base.clone();
        apply_mosaic_rect_into(
            &base,
            &mut dst,
            w as i32,
            h as i32,
            w as i32,
            (0, 0),
            RectI32::new(50, 50, 10, 10),
            full,
            MosaicMode::Pixelate,
            8,
        );
        assert_eq!(dst, base);
        apply_mosaic_rect_into(
            &base,
            &mut dst,
            w as i32,
            h as i32,
            w as i32,
            (0, 0),
            RectI32::new(0, 0, 8, 8),
            RectI32::new(12, 12, 8, 8),
            MosaicMode::GaussianBlur,
            8,
        );
        assert_eq!(dst, base);
    }

    #[test]
    fn downscale_bgra_box_handles_guards_multicolor_averages_and_no_upscaling() {
        let valid_2x2 = vec![100u8; 2 * 2 * 4];
        // Degenerate zero dimensions and truncated buffers return (0, 0, empty).
        assert_eq!(
            downscale_bgra_box(&valid_2x2, 0, 2, 2, 2),
            (0, 0, Vec::new())
        );
        assert_eq!(
            downscale_bgra_box(&valid_2x2, 2, 0, 2, 2),
            (0, 0, Vec::new())
        );
        assert_eq!(
            downscale_bgra_box(&valid_2x2, 2, 2, 0, 2),
            (0, 0, Vec::new())
        );
        assert_eq!(
            downscale_bgra_box(&valid_2x2, 2, 2, 2, 0),
            (0, 0, Vec::new())
        );
        assert_eq!(
            downscale_bgra_box(&valid_2x2[..12], 2, 2, 2, 2),
            (0, 0, Vec::new())
        );

        // Multi-color 4x4 buffer downscaled to 2x2 computes exact 4-channel box averages.
        let mut src = vec![0u8; 4 * 4 * 4];
        let mut set_px = |x: u32, y: u32, px: [u8; 4]| {
            let idx = ((y * 4 + x) * 4) as usize;
            src[idx..idx + 4].copy_from_slice(&px);
        };
        // Top-left 2x2: average = [70, 80, 90, 100].
        set_px(0, 0, [10, 20, 30, 40]);
        set_px(1, 0, [50, 60, 70, 80]);
        set_px(0, 1, [90, 100, 110, 120]);
        set_px(1, 1, [130, 140, 150, 160]);
        // Top-right 2x2: solid [20, 40, 60, 255].
        for y in 0..2 {
            for x in 2..4 {
                set_px(x, y, [20, 40, 60, 255]);
            }
        }
        // Bottom-left 2x2: solid [200, 150, 100, 200].
        for y in 2..4 {
            for x in 0..2 {
                set_px(x, y, [200, 150, 100, 200]);
            }
        }
        // Bottom-right 2x2: alternating [0, 0, 0, 0] and [255, 255, 255, 255] -> average 127.
        set_px(2, 2, [0, 0, 0, 0]);
        set_px(3, 2, [255, 255, 255, 255]);
        set_px(2, 3, [255, 255, 255, 255]);
        set_px(3, 3, [0, 0, 0, 0]);

        let (dw, dh, down) = downscale_bgra_box(&src, 4, 4, 2, 2);
        assert_eq!((dw, dh), (2, 2));
        assert_eq!(pixel_at(&down, dw, 0, 0), [70, 80, 90, 100]);
        assert_eq!(pixel_at(&down, dw, 1, 0), [20, 40, 60, 255]);
        assert_eq!(pixel_at(&down, dw, 0, 1), [200, 150, 100, 200]);
        assert_eq!(pixel_at(&down, dw, 1, 1), [127, 127, 127, 127]);

        // Source fitting within max_w and max_h must not be upscaled.
        let small = make_pattern_bgra(8, 6);
        let (nw, nh, same) = downscale_bgra_box(&small, 8, 6, 64, 64);
        assert_eq!((nw, nh), (8, 6));
        assert_eq!(same, small);
    }

    fn reference_downscale_bgra_box(
        src: &[u8],
        src_w: u32,
        src_h: u32,
        max_w: u32,
        max_h: u32,
    ) -> (u32, u32, Vec<u8>) {
        let scale = (max_w as f64 / src_w as f64)
            .min(max_h as f64 / src_h as f64)
            .min(1.0);
        let dst_w = ((src_w as f64 * scale).round() as u32).max(1).min(max_w);
        let dst_h = ((src_h as f64 * scale).round() as u32).max(1).min(max_h);
        let mut dst = vec![0u8; (dst_w as usize) * (dst_h as usize) * 4];
        for dy in 0..dst_h {
            let sy0 = ((dy as u64 * src_h as u64) / dst_h as u64) as u32;
            let sy1 = (((dy as u64 + 1) * src_h as u64) / dst_h as u64)
                .max(sy0 as u64 + 1)
                .min(src_h as u64) as u32;
            for dx in 0..dst_w {
                let sx0 = ((dx as u64 * src_w as u64) / dst_w as u64) as u32;
                let sx1 = (((dx as u64 + 1) * src_w as u64) / dst_w as u64)
                    .max(sx0 as u64 + 1)
                    .min(src_w as u64) as u32;
                let mut sums = [0u64; 4];
                let mut count = 0u64;
                for sy in sy0..sy1 {
                    let row = (sy as usize) * (src_w as usize) * 4;
                    for sx in sx0..sx1 {
                        let idx = row + (sx as usize) * 4;
                        for c in 0..4 {
                            sums[c] += src[idx + c] as u64;
                        }
                        count += 1;
                    }
                }
                let out_idx = ((dy as usize) * (dst_w as usize) + (dx as usize)) * 4;
                let denom = count.max(1);
                for c in 0..4 {
                    dst[out_idx + c] = (sums[c] / denom) as u8;
                }
            }
        }
        (dst_w, dst_h, dst)
    }

    #[test]
    fn downscale_bgra_box_matches_reference_across_non_divisible_single_pixel_and_large_windows() {
        let cases: &[(u32, u32, u32, u32)] = &[
            (137, 97, 41, 29),
            (17, 13, 5, 4),
            (300, 5, 50, 1),
            (5, 300, 1, 50),
            (640, 360, 127, 73),
            (1, 1, 1, 1),
            (19, 23, 1, 1),
            (33, 19, 64, 64),
            // Large box (> BOX_RECIP_MAX_COUNT = 65_536) exercises the exact integer-division fallback.
            (257, 257, 1, 1),
        ];

        for &(sw, sh, mw, mh) in cases {
            let src = make_pattern_bgra(sw, sh);
            let actual = downscale_bgra_box(&src, sw, sh, mw, mh);
            let expected = reference_downscale_bgra_box(&src, sw, sh, mw, mh);
            assert_eq!(actual, expected, "mismatch for {sw}x{sh} -> max({mw}x{mh})");
        }
    }

    fn reference_pixelate_frame(src: &[u8], w: i32, h: i32, strength: i32) -> Vec<u8> {
        let mut dst = src.to_vec();
        let block = strength.clamp(4, 48);
        let mut by = 0;
        while by < h {
            let by_end = (by + block).min(h);
            let mut bx = 0;
            while bx < w {
                let bx_end = (bx + block).min(w);
                let mut sum = [0u64; 4];
                let mut count = 0u64;
                for py in by..by_end {
                    for px in bx..bx_end {
                        let idx = ((py * w + px) * 4) as usize;
                        sum[0] += src[idx] as u64;
                        sum[1] += src[idx + 1] as u64;
                        sum[2] += src[idx + 2] as u64;
                        sum[3] += src[idx + 3] as u64;
                        count += 1;
                    }
                }
                let avg = [
                    (sum[0] / count.max(1)) as u8,
                    (sum[1] / count.max(1)) as u8,
                    (sum[2] / count.max(1)) as u8,
                    (sum[3] / count.max(1)) as u8,
                ];
                for py in by..by_end {
                    for px in bx..bx_end {
                        let idx = ((py * w + px) * 4) as usize;
                        dst[idx..idx + 4].copy_from_slice(&avg);
                    }
                }
                bx = bx_end;
            }
            by = by_end;
        }
        dst
    }

    fn reference_apply_brush_mosaics(
        base: &[u8],
        w: u32,
        h: u32,
        origin: (i32, i32),
        items: &[Annotation],
    ) -> Vec<u8> {
        let wi = w as i32;
        let hi = h as i32;
        let full = RectI32::new(0, 0, wi, hi);
        let mut out = base.to_vec();
        for item in items {
            let AnnotationKind::Mosaic {
                mode,
                shape: MosaicShape::Brush(pts),
                intensity,
            } = &item.kind
            else {
                continue;
            };
            if pts.is_empty() {
                continue;
            }
            let strength = intensity.clamp(4.0, 48.0).round() as i32;
            let filtered = match mode {
                MosaicMode::Pixelate => reference_pixelate_frame(base, wi, hi, strength),
                MosaicMode::GaussianBlur => {
                    let mut buf = base.to_vec();
                    reference_gaussian_blur_rect(base, &mut buf, wi, hi, full, strength);
                    buf
                }
            };
            let radius = brush_radius_px(item.style.stroke_width) as f32;
            let local_pts: Vec<PointF32> = pts
                .iter()
                .map(|p| PointF32::new(p.x - origin.0 as f32, p.y - origin.1 as f32))
                .collect();
            for py in 0..hi {
                for px in 0..wi {
                    let pt = PointF32::new(px as f32 + 0.5, py as f32 + 0.5);
                    if point_near_polyline(pt, &local_pts, radius) {
                        let idx = ((py * wi + px) * 4) as usize;
                        out[idx..idx + 4].copy_from_slice(&filtered[idx..idx + 4]);
                    }
                }
            }
        }
        out
    }

    #[test]
    fn brush_segment_rasterizer_matches_reference_polyline_across_shapes_clips_and_modes() {
        let w = 96u32;
        let h = 72u32;
        let base = make_pattern_bgra(w, h);
        let origin = (-40, 25);

        let single_pt = vec![PointF32::new(8.0, 61.0)];
        let degenerate_pts = vec![
            PointF32::new(-20.0, 45.0),
            PointF32::new(-20.0, 45.0),
            PointF32::new(-20.0001, 45.0001),
            PointF32::new(10.0, 60.0),
            PointF32::new(10.0, 60.0),
        ];
        let long_polyline: Vec<PointF32> = (0..40)
            .map(|i| {
                let x = -35.0 + (i as f32) * 2.1;
                let y = 32.0 + ((i * 19) % 55) as f32;
                PointF32::new(x, y)
            })
            .collect();

        for mode in [MosaicMode::Pixelate, MosaicMode::GaussianBlur] {
            for (name, pts, stroke_width, intensity) in [
                ("single_point", single_pt.clone(), 3.0f32, 10.0f32),
                ("zero_len_degenerate", degenerate_pts.clone(), 4.0, 14.0),
                ("long_polyline", long_polyline.clone(), 5.0, 18.0),
            ] {
                let mut doc = AnnotationDocument::new();
                doc.add(
                    AnnotationKind::Mosaic {
                        mode,
                        shape: MosaicShape::Brush(pts),
                        intensity,
                    },
                    AnnotationStyle {
                        stroke_width,
                        ..Default::default()
                    },
                );
                let actual = apply_mosaic_annotations(&base, w, h, origin, doc.items());
                let expected = reference_apply_brush_mosaics(&base, w, h, origin, doc.items());
                assert_eq!(actual, expected, "full mismatch for {name} ({mode:?})");

                // Partial write_clip via update_mosaic_annotations_region must match full inside clip.
                let clip = RectI32::new(17, 13, 39, 31);
                let mut partial = base.clone();
                let clamped = update_mosaic_annotations_region(
                    &base,
                    &mut partial,
                    w,
                    h,
                    origin,
                    doc.items(),
                    clip,
                );
                assert_eq!(clamped, Some(clip));
                for py in 0..h as i32 {
                    for px in 0..w as i32 {
                        let idx = ((py * w as i32 + px) * 4) as usize;
                        if clip.contains(px, py) {
                            assert_eq!(
                                &partial[idx..idx + 4],
                                &expected[idx..idx + 4],
                                "clipped mismatch at ({px},{py}) for {name} ({mode:?})"
                            );
                        } else {
                            assert_eq!(
                                &partial[idx..idx + 4],
                                &base[idx..idx + 4],
                                "outside clip mutated at ({px},{py}) for {name} ({mode:?})"
                            );
                        }
                    }
                }
            }
        }

        // Multiple overlapping brushes mixing Pixelate and GaussianBlur.
        let mut overlap_doc = AnnotationDocument::new();
        overlap_doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Brush(long_polyline),
                intensity: 12.0,
            },
            AnnotationStyle {
                stroke_width: 4.0,
                ..Default::default()
            },
        );
        overlap_doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::GaussianBlur,
                shape: MosaicShape::Brush(degenerate_pts),
                intensity: 16.0,
            },
            AnnotationStyle {
                stroke_width: 6.0,
                ..Default::default()
            },
        );
        overlap_doc.add(
            AnnotationKind::Mosaic {
                mode: MosaicMode::Pixelate,
                shape: MosaicShape::Brush(single_pt),
                intensity: 8.0,
            },
            AnnotationStyle {
                stroke_width: 3.0,
                ..Default::default()
            },
        );
        let actual_overlap = apply_mosaic_annotations(&base, w, h, origin, overlap_doc.items());
        let expected_overlap =
            reference_apply_brush_mosaics(&base, w, h, origin, overlap_doc.items());
        assert_eq!(actual_overlap, expected_overlap);
    }

    #[test]
    fn incremental_60_step_brush_drag_matches_full_apply_for_pixelate_and_blur() {
        let w = 240u32;
        let h = 180u32;
        let base = make_pattern_bgra(w, h);
        let origin = (50, -30);

        // Spiral / zig-zag path that expands bounds in all four directions (left, up, right, down).
        let points: Vec<PointF32> = (0..60)
            .map(|i| {
                let t = i as f32 * 0.35;
                let r = 10.0 + (i as f32) * 1.1;
                PointF32::new(
                    origin.0 as f32 + 120.0 + r * t.cos(),
                    origin.1 as f32 + 90.0 + r * 0.7 * t.sin(),
                )
            })
            .collect();

        for mode in [MosaicMode::Pixelate, MosaicMode::GaussianBlur] {
            // Start with an underlying stationary mosaic rect to also verify overlap z-order preservation.
            let mut items = vec![Annotation {
                id: 1,
                kind: AnnotationKind::Mosaic {
                    mode: MosaicMode::Pixelate,
                    shape: MosaicShape::Rect(RectI32::new(origin.0 + 70, origin.1 + 50, 90, 70)),
                    intensity: 10.0,
                },
                style: AnnotationStyle::default(),
            }];

            let stroke_width = 4.0f32;
            let intensity = 14.0f32;
            let mut tracker = crate::overlay::MosaicSyncTracker::default();
            let mut incremental = base.clone();

            // Initial sync with stationary rect.
            let init_bounds = mosaic_annotations_bounds(w, h, origin, &items);
            if let Some(b) = init_bounds {
                update_mosaic_annotations_region(&base, &mut incremental, w, h, origin, &items, b);
            }
            tracker.commit(init_bounds, &items);

            // Add the active brush with the first point.
            items.push(Annotation {
                id: 2,
                kind: AnnotationKind::Mosaic {
                    mode,
                    shape: MosaicShape::Brush(vec![points[0]]),
                    intensity,
                },
                style: AnnotationStyle {
                    stroke_width,
                    ..Default::default()
                },
            });
            let b0 = mosaic_annotations_bounds(w, h, origin, &items);
            if let Some(dirty) = tracker.plan_dirty_rect(w, h, origin, &items, b0) {
                update_mosaic_annotations_region(
                    &base,
                    &mut incremental,
                    w,
                    h,
                    origin,
                    &items,
                    dirty,
                );
            }
            tracker.commit(b0, &items);

            // Append remaining 59 points one by one (total 60 points).
            for &pt in &points[1..] {
                if let AnnotationKind::Mosaic {
                    shape: MosaicShape::Brush(pts),
                    ..
                } = &mut items.last_mut().unwrap().kind
                {
                    pts.push(pt);
                }
                let cur_bounds = mosaic_annotations_bounds(w, h, origin, &items);
                let dirty = tracker.plan_dirty_rect(w, h, origin, &items, cur_bounds);
                if let Some(dirty_rect) = dirty {
                    update_mosaic_annotations_region(
                        &base,
                        &mut incremental,
                        w,
                        h,
                        origin,
                        &items,
                        dirty_rect,
                    );
                }
                tracker.commit(cur_bounds, &items);
            }

            let full = apply_mosaic_annotations(&base, w, h, origin, &items);
            assert_eq!(
                incremental, full,
                "60-step incremental drag diverged from full apply for {mode:?}"
            );
        }
    }

    #[test]
    #[ignore = "Release-mode performance benchmark for mosaic brush optimization"]
    fn bench_mosaic_brush_1080p_150pts_and_800x600_60_incremental() {
        use std::time::Instant;

        // 1. 1920x1080 150-point brush benchmark (Pixelate & GaussianBlur), 5 runs median.
        let w1 = 1920u32;
        let h1 = 1080u32;
        let base1 = make_pattern_bgra(w1, h1);
        let pts150: Vec<PointF32> = (0..150)
            .map(|i| {
                let t = i as f32 / 149.0;
                PointF32::new(
                    80.0 + t * 1760.0,
                    540.0 + (t * std::f32::consts::TAU * 3.0).sin() * 380.0,
                )
            })
            .collect();

        for mode in [MosaicMode::Pixelate, MosaicMode::GaussianBlur] {
            let items = vec![Annotation {
                id: 1,
                kind: AnnotationKind::Mosaic {
                    mode,
                    shape: MosaicShape::Brush(pts150.clone()),
                    intensity: 14.0,
                },
                style: AnnotationStyle {
                    stroke_width: 6.0,
                    ..Default::default()
                },
            }];
            let mut times_ms = Vec::with_capacity(5);
            for _ in 0..5 {
                let t0 = Instant::now();
                let out = apply_mosaic_annotations(&base1, w1, h1, (0, 0), &items);
                let dt = t0.elapsed().as_secs_f64() * 1000.0;
                assert_eq!(out.len(), base1.len());
                times_ms.push(dt);
            }
            times_ms.sort_by(|a, b| a.total_cmp(b));
            println!(
                "[BENCH] 1920x1080 150-pt brush {mode:?}: median={:.2} ms (runs={:.2?})",
                times_ms[2], times_ms
            );
        }

        // 2. 800x600 60-step incremental drag benchmark (Pixelate & GaussianBlur).
        let w2 = 800u32;
        let h2 = 600u32;
        let base2 = make_pattern_bgra(w2, h2);
        let pts60: Vec<PointF32> = (0..60)
            .map(|i| {
                let t = i as f32 / 59.0;
                PointF32::new(
                    60.0 + t * 680.0,
                    300.0 + (t * std::f32::consts::TAU * 2.0).sin() * 200.0,
                )
            })
            .collect();

        for mode in [MosaicMode::Pixelate, MosaicMode::GaussianBlur] {
            let mut items = vec![Annotation {
                id: 1,
                kind: AnnotationKind::Mosaic {
                    mode,
                    shape: MosaicShape::Brush(vec![pts60[0]]),
                    intensity: 14.0,
                },
                style: AnnotationStyle {
                    stroke_width: 6.0,
                    ..Default::default()
                },
            }];
            let mut tracker = crate::overlay::MosaicSyncTracker::default();
            let mut buf = base2.clone();
            let mut total_ms = 0.0f64;
            let mut last_frame_ms = 0.0f64;

            let t0 = Instant::now();
            let b0 = mosaic_annotations_bounds(w2, h2, (0, 0), &items);
            if let Some(dirty) = b0 {
                update_mosaic_annotations_region(&base2, &mut buf, w2, h2, (0, 0), &items, dirty);
            }
            tracker.commit(b0, &items);
            total_ms += t0.elapsed().as_secs_f64() * 1000.0;

            for &pt in &pts60[1..] {
                if let AnnotationKind::Mosaic {
                    shape: MosaicShape::Brush(pts),
                    ..
                } = &mut items[0].kind
                {
                    pts.push(pt);
                }
                let t_step = Instant::now();
                let cur_bounds = mosaic_annotations_bounds(w2, h2, (0, 0), &items);
                if let Some(dirty) = tracker.plan_dirty_rect(w2, h2, (0, 0), &items, cur_bounds) {
                    update_mosaic_annotations_region(
                        &base2,
                        &mut buf,
                        w2,
                        h2,
                        (0, 0),
                        &items,
                        dirty,
                    );
                }
                tracker.commit(cur_bounds, &items);
                let dt = t_step.elapsed().as_secs_f64() * 1000.0;
                total_ms += dt;
                last_frame_ms = dt;
            }
            let full = apply_mosaic_annotations(&base2, w2, h2, (0, 0), &items);
            assert_eq!(buf, full);
            println!(
                "[BENCH] 800x600 60-step incremental {mode:?}: total={total_ms:.2} ms, frame60={last_frame_ms:.2} ms"
            );
        }
    }
}
