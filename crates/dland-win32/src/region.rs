//! OS-level window region builder (`SetWindowRgn`) for true cross-process click-through.
//!
//! `WM_NCHITTEST(HTTRANSPARENT)` on `WS_EX_NOREDIRECTIONBITMAP` only forwards hits within the
//! same thread, never to other processes. Building an exact G3 squircle + bridge `HRGN`
//! (with slight AA padding so Direct2D edges remain smooth) lets clicks pass straight through
//! to Chrome, VS Code, or the desktop underneath with zero raw-input background overhead.

use dland_core::annotation::RectI32;
use dland_core::squircle::{PathCmd, PointF64, RectF64, build_squircle};
use windows::Win32::Foundation::{HWND, POINT};
use windows::Win32::Graphics::Gdi::{
    ALTERNATE, CombineRgn, CreatePolygonRgn, CreateRectRgn, DeleteObject, HRGN, RGN_OR,
    SetWindowRgn,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RegionShapePx {
    Squircle { rect: RectI32, radius_px: i32 },
    Rect(RectI32),
}

/// Applies the union of `shapes` as the window's OS hit-test/clip region.
///
/// Ownership contract: on successful `SetWindowRgn` (non-zero return), Windows owns the
/// `HRGN` and we must NOT call `DeleteObject`. On failure (`0`), we delete it ourselves.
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

fn flatten_squircle_px(rect: RectI32, radius_px: f64) -> Vec<POINT> {
    let r_f64 = RectF64::from_xywh(
        rect.x as f64,
        rect.y as f64,
        rect.width as f64,
        rect.height as f64,
    );
    let cmds = build_squircle(r_f64, radius_px);
    let mut pts: Vec<POINT> = Vec::with_capacity(96);
    let mut last = PointF64::new(rect.x as f64, rect.y as f64);

    for cmd in cmds {
        match cmd {
            PathCmd::MoveTo(p) => {
                pts.push(POINT {
                    x: p.x.round() as i32,
                    y: p.y.round() as i32,
                });
                last = p;
            }
            PathCmd::LineTo(p) => {
                pts.push(POINT {
                    x: p.x.round() as i32,
                    y: p.y.round() as i32,
                });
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
    out: &mut Vec<POINT>,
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
        out.push(POINT {
            x: end.x.round() as i32,
            y: end.y.round() as i32,
        });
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
        out.push(POINT {
            x: (cx + radius * a.cos()).round() as i32,
            y: (cy + radius * a.sin()).round() as i32,
        });
    }
}
