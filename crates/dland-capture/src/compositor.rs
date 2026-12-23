//! Non-destructive mosaic (pixelate / Gaussian blur), software vector annotation
//! flattener, and area-averaged thumbnail downscaler for BGRA8 screenshots.

use dland_core::annotation::{
    Annotation, AnnotationKind, ArrowStyle, MosaicMode, MosaicShape, PointF32, RectI32, Rgba,
    smooth_polyline,
};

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

    for item in items {
        let AnnotationKind::Mosaic {
            mode,
            shape,
            intensity,
        } = &item.kind
        else {
            continue;
        };
        let strength = intensity.clamp(4.0, 48.0).round() as i32;
        match shape {
            MosaicShape::Rect(r) => {
                let local = RectI32::new(r.x - origin.0, r.y - origin.1, r.width, r.height);
                apply_mosaic_rect(base_bgra, &mut out, w, h, local, *mode, strength);
            }
            MosaicShape::Brush(pts) => {
                if pts.is_empty() {
                    continue;
                }
                let radius = (item.style.stroke_width * 2.5).clamp(6.0, 48.0).round() as i32;
                let mut min_x = i32::MAX;
                let mut min_y = i32::MAX;
                let mut max_x = i32::MIN;
                let mut max_y = i32::MIN;
                let local_pts: Vec<PointF32> = pts
                    .iter()
                    .map(|p| {
                        let lx = p.x - origin.0 as f32;
                        let ly = p.y - origin.1 as f32;
                        min_x = min_x.min(lx.floor() as i32 - radius);
                        min_y = min_y.min(ly.floor() as i32 - radius);
                        max_x = max_x.max(lx.ceil() as i32 + radius);
                        max_y = max_y.max(ly.ceil() as i32 + radius);
                        PointF32::new(lx, ly)
                    })
                    .collect();

                let bounds = RectI32::from_corners(
                    min_x.clamp(0, w),
                    min_y.clamp(0, h),
                    max_x.clamp(0, w),
                    max_y.clamp(0, h),
                );
                if bounds.width <= 0 || bounds.height <= 0 {
                    continue;
                }

                // Compute filtered region once, then stamp only inside the brush stroke mask.
                let mut filtered = base_bgra[..expected].to_vec();
                apply_mosaic_rect(base_bgra, &mut filtered, w, h, bounds, *mode, strength);

                let r_f = radius as f32;
                for py in bounds.y..bounds.bottom() {
                    for px in bounds.x..bounds.right() {
                        let pt = PointF32::new(px as f32 + 0.5, py as f32 + 0.5);
                        if point_near_polyline(pt, &local_pts, r_f) {
                            let idx = ((py * w + px) * 4) as usize;
                            out[idx..idx + 4].copy_from_slice(&filtered[idx..idx + 4]);
                        }
                    }
                }
            }
        }
    }

    out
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

            let mut b_sum = 0u64;
            let mut g_sum = 0u64;
            let mut r_sum = 0u64;
            let mut a_sum = 0u64;
            let mut count = 0u64;
            for sy in sy0..sy1 {
                let row = (sy as usize) * (src_w as usize) * 4;
                for sx in sx0..sx1 {
                    let idx = row + (sx as usize) * 4;
                    b_sum += src[idx] as u64;
                    g_sum += src[idx + 1] as u64;
                    r_sum += src[idx + 2] as u64;
                    a_sum += src[idx + 3] as u64;
                    count += 1;
                }
            }
            let out_idx = ((dy as usize) * (dst_w as usize) + (dx as usize)) * 4;
            let denom = count.max(1);
            dst[out_idx] = (b_sum / denom) as u8;
            dst[out_idx + 1] = (g_sum / denom) as u8;
            dst[out_idx + 2] = (r_sum / denom) as u8;
            dst[out_idx + 3] = (a_sum / denom) as u8;
        }
    }
    (dst_w, dst_h, dst)
}

fn apply_mosaic_rect(
    src: &[u8],
    dst: &mut [u8],
    w: i32,
    h: i32,
    rect: RectI32,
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

    match mode {
        MosaicMode::Pixelate => {
            let block = strength.clamp(4, 48);
            let mut by = y0;
            while by < y1 {
                let by_end = (by + block).min(y1);
                let mut bx = x0;
                while bx < x1 {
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
        }
        MosaicMode::GaussianBlur => {
            // Fast 2-pass separable box blur approximating Gaussian inside the target rectangle.
            let radius = (strength / 2).clamp(2, 20);
            let rw = (x1 - x0) as usize;
            let rh = (y1 - y0) as usize;
            let mut tmp = vec![0u8; rw * rh * 4];

            // Horizontal pass from src -> tmp.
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

            // Vertical pass from tmp -> dst.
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
    }
}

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
}
