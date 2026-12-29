//! OS-level window region builder (`SetWindowRgn`) for true cross-process click-through.
//!
//! `WM_NCHITTEST(HTTRANSPARENT)` on `WS_EX_NOREDIRECTIONBITMAP` only forwards hits within the
//! same thread, never to other processes. Building an exact G3 squircle + bridge `HRGN`
//! (with slight AA padding so Direct2D edges remain smooth) lets clicks pass straight through
//! to Chrome, VS Code, or the desktop underneath with zero raw-input background overhead.

use dland_core::annotation::RectI32;
use dland_core::squircle::{PathCmd, PointF64, RectF64, build_squircle};
#[cfg(windows)]
use windows::Win32::Foundation::{HWND, POINT};
#[cfg(windows)]
use windows::Win32::Graphics::Gdi::{
    ALTERNATE, CombineRgn, CreatePolygonRgn, CreateRectRgn, DeleteObject, HRGN, RGN_OR,
    SetWindowRgn,
};

pub use crate::RegionShapePx;

/// Applies the union of `shapes` as the window's OS hit-test/clip region.
///
/// Ownership contract: on successful `SetWindowRgn` (non-zero return), Windows owns the
/// `HRGN` and we must NOT call `DeleteObject`. On failure (`0`), we delete it ourselves.
#[cfg(windows)]
pub fn apply_window_region(hwnd: HWND, shapes: &[RegionShapePx]) -> bool {
    let mut acc: Option<HRGN> = None;

    for shape in shapes {
        let part = match *shape {
            RegionShapePx::Rect(r) => {
                if r.width <= 0 || r.height <= 0 {
                    continue;
                }
                unsafe { CreateRectRgn(r.x, r.y, r.right(), r.bottom()) }
            }
            RegionShapePx::Squircle { rect, radius_px } => {
                if rect.width <= 0 || rect.height <= 0 {
                    continue;
                }
                let pts = flatten_squircle_px(rect, radius_px.max(0) as f64);
                if pts.len() < 3 {
                    unsafe { CreateRectRgn(rect.x, rect.y, rect.right(), rect.bottom()) }
                } else {
                    unsafe { CreatePolygonRgn(&pts, ALTERNATE) }
                }
            }
        };

        if part.is_invalid() {
            continue;
        }

        if let Some(existing) = acc {
            let _ = unsafe { CombineRgn(Some(existing), Some(existing), Some(part), RGN_OR) };
            let _ = unsafe { DeleteObject(part.into()) };
        } else {
            acc = Some(part);
        }
    }

    let final_rgn = match acc {
        Some(r) => r,
        None => unsafe { CreateRectRgn(0, 0, 0, 0) },
    };
    if final_rgn.is_invalid() {
        return false;
    }

    let rc = unsafe { SetWindowRgn(hwnd, Some(final_rgn), false) };
    if rc == 0 {
        let _ = unsafe { DeleteObject(final_rgn.into()) };
        false
    } else {
        true
    }
}

#[cfg(windows)]
fn flatten_squircle_px(rect: RectI32, radius_px: f64) -> Vec<POINT> {
    flatten_squircle_points(rect, radius_px)
        .into_iter()
        .map(|(x, y)| POINT { x, y })
        .collect()
}

/// Flattens a G3 squircle into integer pixel polygon vertices suitable for OS region construction.
pub fn flatten_squircle_points(rect: RectI32, radius_px: f64) -> Vec<(i32, i32)> {
    let r_f64 = RectF64::from_xywh(
        rect.x as f64,
        rect.y as f64,
        rect.width as f64,
        rect.height as f64,
    );
    let cmds = build_squircle(r_f64, radius_px);
    let mut pts: Vec<(i32, i32)> = Vec::with_capacity(96);
    let mut last = PointF64::new(rect.x as f64, rect.y as f64);

    for cmd in cmds {
        match cmd {
            PathCmd::MoveTo(p) => {
                pts.push((p.x.round() as i32, p.y.round() as i32));
                last = p;
            }
            PathCmd::LineTo(p) => {
                pts.push((p.x.round() as i32, p.y.round() as i32));
                last = p;
            }
            PathCmd::ArcTo {
                end,
                radius,
                clockwise,
                ..
            } => {
                append_arc_chord_points(&mut pts, last, end, radius, clockwise, 6);
                last = end;
            }
            PathCmd::Close => {}
        }
    }
    pts
}

fn append_arc_chord_points(
    out: &mut Vec<(i32, i32)>,
    start: PointF64,
    end: PointF64,
    radius: f64,
    clockwise: bool,
    segments: usize,
) {
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    let d_sq = dx * dx + dy * dy;
    let d = d_sq.sqrt();
    if d <= 1e-4 || radius <= 1e-4 || d >= 2.0 * radius {
        out.push((end.x.round() as i32, end.y.round() as i32));
        return;
    }

    let mid_x = (start.x + end.x) * 0.5;
    let mid_y = (start.y + end.y) * 0.5;
    let h = (radius * radius - (d * 0.5) * (d * 0.5)).max(0.0).sqrt();
    // In screen coords (Y down), a clockwise small arc center lies to the right of start->end.
    let sign = if clockwise { 1.0 } else { -1.0 };
    let nx = -dy / d * sign;
    let ny = dx / d * sign;
    let cx = mid_x + nx * h;
    let cy = mid_y + ny * h;

    let a0 = (start.y - cy).atan2(start.x - cx);
    let mut a1 = (end.y - cy).atan2(end.x - cx);
    if clockwise {
        while a1 < a0 {
            a1 += std::f64::consts::TAU;
        }
    } else {
        while a1 > a0 {
            a1 -= std::f64::consts::TAU;
        }
    }

    for i in 1..=segments {
        let t = i as f64 / segments as f64;
        let a = a0 + (a1 - a0) * t;
        out.push((
            (cx + radius * a.cos()).round() as i32,
            (cy + radius * a.sin()).round() as i32,
        ));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn flatten_squircle_stays_within_bounds_and_rounds_corners() {
        let rect = RectI32 {
            x: 10,
            y: 20,
            width: 200,
            height: 60,
        };
        let pts = flatten_squircle_points(rect, 20.0);
        assert!(pts.len() >= 16, "expected curved polygon vertices");
        for &(x, y) in &pts {
            assert!(
                (rect.x - 1..=rect.right() + 1).contains(&x),
                "x={x} outside [{}, {}]",
                rect.x,
                rect.right()
            );
            assert!(
                (rect.y - 1..=rect.bottom() + 1).contains(&y),
                "y={y} outside [{}, {}]",
                rect.y,
                rect.bottom()
            );
        }
        assert!(
            !pts.contains(&(rect.x, rect.y)),
            "rounded squircle should not include sharp top-left corner"
        );
    }

    #[test]
    fn flatten_squircle_handles_zero_and_oversized_radius() {
        let rect = RectI32 {
            x: 0,
            y: 0,
            width: 100,
            height: 40,
        };
        let sharp = flatten_squircle_points(rect, 0.0);
        assert_eq!(sharp, vec![(0, 0), (100, 0), (100, 40), (0, 40)]);

        let pill = flatten_squircle_points(rect, 500.0);
        assert!(pill.len() >= 16);
        assert!(
            pill.iter()
                .all(|&(x, y)| (-1..=101).contains(&x) && (-1..=41).contains(&y))
        );
    }

    #[test]
    fn append_arc_chord_points_handles_cw_ccw_and_degenerate_arcs() {
        let start = PointF64::new(0.0, 0.0);
        let end = PointF64::new(100.0, 0.0);

        let mut cw = Vec::new();
        append_arc_chord_points(&mut cw, start, end, 100.0, true, 4);
        assert_eq!(cw.len(), 4);
        assert_eq!(*cw.last().unwrap(), (100, 0));
        // In screen coordinates (Y down), a CW arc from left to right bows upward (y < 0).
        assert!(cw[1].1 < 0, "expected CW arc midpoint above chord: {cw:?}");

        let mut ccw = Vec::new();
        append_arc_chord_points(&mut ccw, start, end, 100.0, false, 4);
        assert_eq!(ccw.len(), 4);
        assert_eq!(*ccw.last().unwrap(), (100, 0));
        // CCW arc bows downward (y > 0).
        assert!(
            ccw[1].1 > 0,
            "expected CCW arc midpoint below chord: {ccw:?}"
        );

        // Degenerate cases: zero distance, zero radius, chord >= 2*radius.
        let mut degen = Vec::new();
        append_arc_chord_points(&mut degen, start, start, 10.0, true, 6);
        append_arc_chord_points(&mut degen, start, end, 0.0, true, 6);
        append_arc_chord_points(&mut degen, start, end, 40.0, true, 6);
        assert_eq!(degen, vec![(0, 0), (100, 0), (100, 0)]);
    }
}
