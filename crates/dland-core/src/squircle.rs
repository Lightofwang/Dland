//! G3 continuous-curvature rounded rectangle (squircle) geometry and hit-testing.
//!
//! Ported from Shima's `Squircle.cs`: each corner uses a 7th-degree polynomial
//! blend curve (30% extent) into a true circular arc (55°) and its mirror,
//! eliminating the curvature discontinuity visible in ordinary circular arcs.

use std::sync::OnceLock;

/// Proportion of a corner radius occupied by each polynomial blend segment.
pub const BLEND_EXTENT: f64 = 0.3;

/// Number of polyline segments approximating each blend curve.
pub const BLEND_SEGMENTS: usize = 6;

/// Sensor hit zone dimensions for Dot mode (`150×22`, per `docs/DESIGN.md`).
pub const DOT_SENSOR_WIDTH: f64 = 150.0;
pub const DOT_SENSOR_HEIGHT: f64 = 22.0;

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PointF64 {
    pub x: f64,
    pub y: f64,
}

impl PointF64 {
    pub const fn new(x: f64, y: f64) -> Self {
        Self { x, y }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RectF64 {
    pub left: f64,
    pub top: f64,
    pub right: f64,
    pub bottom: f64,
}

impl RectF64 {
    pub const fn from_xywh(x: f64, y: f64, width: f64, height: f64) -> Self {
        Self {
            left: x,
            top: y,
            right: x + width,
            bottom: y + height,
        }
    }

    pub fn width(&self) -> f64 {
        (self.right - self.left).max(0.0)
    }

    pub fn height(&self) -> f64 {
        (self.bottom - self.top).max(0.0)
    }

    pub fn center_x(&self) -> f64 {
        (self.left + self.right) * 0.5
    }

    pub fn center_y(&self) -> f64 {
        (self.top + self.bottom) * 0.5
    }

    pub fn contains(&self, x: f64, y: f64) -> bool {
        x >= self.left && x <= self.right && y >= self.top && y <= self.bottom
    }
}

/// Platform-neutral vector path commands consumable by Direct2D `ID2D1GeometrySink`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum PathCmd {
    MoveTo(PointF64),
    LineTo(PointF64),
    ArcTo {
        end: PointF64,
        radius: f64,
        large_arc: bool,
        clockwise: bool,
    },
    Close,
}

struct SquircleLut {
    coeffs: [f64; 4],
    blend_points: [PointF64; BLEND_SEGMENTS],
    arc_end: PointF64,
    arc_sweep_deg: f64,
    circle_root: f64,
}

fn lut() -> &'static SquircleLut {
    static LUT: OnceLock<SquircleLut> = OnceLock::new();
    LUT.get_or_init(|| {
        let extent = BLEND_EXTENT;
        let circle_root = (1.0 - extent * extent).sqrt();
        let position = 1.0 - circle_root;
        let slope = extent * extent / circle_root;
        let curvature = extent * extent / circle_root.powi(3);
        let curvature_rate = 3.0 * extent.powi(4) / circle_root.powi(5);

        let coeffs = solve_blend_coefficients(position, slope, curvature, curvature_rate);

        let mut blend_points = [PointF64::new(0.0, 0.0); BLEND_SEGMENTS];
        for (i, slot) in blend_points.iter_mut().enumerate() {
            let x = extent * (i + 1) as f64 / BLEND_SEGMENTS as f64;
            *slot = PointF64::new(x, eval_blend_with(&coeffs, x));
        }

        let arc_sweep = std::f64::consts::FRAC_PI_2 - 2.0 * extent.asin();
        SquircleLut {
            coeffs,
            blend_points,
            arc_end: PointF64::new(circle_root, 1.0 - extent),
            arc_sweep_deg: arc_sweep.to_degrees(),
            circle_root,
        }
    })
}

/// Solves coefficients for `t^4 * (a4 + a5*t + a6*t^2 + a7*t^3)` enforcing G3 continuity.
pub fn solve_blend_coefficients(
    position: f64,
    slope: f64,
    curvature: f64,
    curvature_rate: f64,
) -> [f64; 4] {
    [
        (35.0 * position) - (15.0 * slope) + (2.5 * curvature) - (curvature_rate / 6.0),
        (-84.0 * position) + (39.0 * slope) - (7.0 * curvature) + (curvature_rate / 2.0),
        (70.0 * position) - (34.0 * slope) + (6.5 * curvature) - (curvature_rate / 2.0),
        (-20.0 * position) + (10.0 * slope) - (2.0 * curvature) + (curvature_rate / 6.0),
    ]
}

fn eval_blend_with(coeffs: &[f64; 4], x: f64) -> f64 {
    let t = (x / BLEND_EXTENT).clamp(0.0, 1.0);
    let t2 = t * t;
    t2 * t2 * (coeffs[0] + t * (coeffs[1] + t * (coeffs[2] + t * coeffs[3])))
}

/// Builds a closed clockwise G3 squircle path. `radius` is clamped to `min(w/2, h/2)`.
pub fn build_squircle(rect: RectF64, radius: f64) -> Vec<PathCmd> {
    if !rect.left.is_finite()
        || !rect.top.is_finite()
        || !rect.right.is_finite()
        || !rect.bottom.is_finite()
        || !radius.is_finite()
    {
        return Vec::new();
    }
    let w = rect.width();
    let h = rect.height();
    if w <= 0.0 || h <= 0.0 {
        return Vec::new();
    }

    let r = radius.clamp(0.0, (w * 0.5).min(h * 0.5));
    let RectF64 {
        left,
        top,
        right,
        bottom,
    } = rect;

    if r <= 0.0 {
        return vec![
            PathCmd::MoveTo(PointF64::new(left, top)),
            PathCmd::LineTo(PointF64::new(right, top)),
            PathCmd::LineTo(PointF64::new(right, bottom)),
            PathCmd::LineTo(PointF64::new(left, bottom)),
            PathCmd::Close,
        ];
    }

    let mut cmds = Vec::with_capacity(64);
    cmds.push(PathCmd::MoveTo(PointF64::new(left + r, top)));

    cmds.push(PathCmd::LineTo(PointF64::new(right - r, top)));
    append_corner(&mut cmds, r, right - r, top, 1.0, 1.0, false);

    cmds.push(PathCmd::LineTo(PointF64::new(right, bottom - r)));
    append_corner(&mut cmds, r, right, bottom - r, -1.0, 1.0, true);

    cmds.push(PathCmd::LineTo(PointF64::new(left + r, bottom)));
    append_corner(&mut cmds, r, left + r, bottom, -1.0, -1.0, false);

    cmds.push(PathCmd::LineTo(PointF64::new(left, top + r)));
    append_corner(&mut cmds, r, left, top + r, 1.0, -1.0, true);

    cmds.push(PathCmd::Close);
    cmds
}

fn append_corner(
    cmds: &mut Vec<PathCmd>,
    radius: f64,
    origin_x: f64,
    origin_y: f64,
    sign_x: f64,
    sign_y: f64,
    swap_axes: bool,
) {
    let table = lut();
    let map = |x: f64, y: f64| {
        if swap_axes {
            PointF64::new(
                origin_x + sign_x * radius * y,
                origin_y + sign_y * radius * x,
            )
        } else {
            PointF64::new(
                origin_x + sign_x * radius * x,
                origin_y + sign_y * radius * y,
            )
        }
    };

    for p in table.blend_points {
        cmds.push(PathCmd::LineTo(map(p.x, p.y)));
    }

    cmds.push(PathCmd::ArcTo {
        end: map(table.arc_end.x, table.arc_end.y),
        radius,
        large_arc: table.arc_sweep_deg > 180.0,
        clockwise: true,
    });

    for p in table.blend_points.iter().rev() {
        if p.x >= BLEND_EXTENT {
            continue;
        }
        cmds.push(PathCmd::LineTo(map(1.0 - p.y, 1.0 - p.x)));
    }
    cmds.push(PathCmd::LineTo(map(1.0, 1.0)));
}

/// Exact mathematical point-in-G3-squircle test for DirectComposition `WM_NCHITTEST`
/// click-through so transparent pixels outside the capsule pass straight to windows below.
pub fn contains_point(rect: RectF64, radius: f64, x: f64, y: f64) -> bool {
    if !rect.left.is_finite()
        || !rect.top.is_finite()
        || !rect.right.is_finite()
        || !rect.bottom.is_finite()
        || !radius.is_finite()
        || !x.is_finite()
        || !y.is_finite()
    {
        return false;
    }
    if !rect.contains(x, y) {
        return false;
    }

    let w = rect.width();
    let h = rect.height();
    if w <= 0.0 || h <= 0.0 {
        return false;
    }

    let r = radius.clamp(0.0, (w * 0.5).min(h * 0.5));
    if r <= 0.0 {
        return true;
    }

    // Map point into local corner coordinates (u, v) in [0, r]^2 where (0, 0) is the
    // inner tangent corner and (r, r) is the sharp bounding-box corner.
    let u = if x < rect.left + r {
        (rect.left + r) - x
    } else if x > rect.right - r {
        x - (rect.right - r)
    } else {
        0.0
    };

    let v = if y < rect.top + r {
        (rect.top + r) - y
    } else if y > rect.bottom - r {
        y - (rect.bottom - r)
    } else {
        0.0
    };

    if u == 0.0 || v == 0.0 {
        return true;
    }

    // Normalize to the unit corner frame matching `build_squircle`:
    // xn in [0, 1] along the horizontal edge, yn in [0, 1] inward from the outer edge.
    let xn = u / r;
    let yn_from_outer = 1.0 - (v / r);
    let table = lut();

    if xn <= BLEND_EXTENT {
        return yn_from_outer >= eval_blend_with(&table.coeffs, xn);
    }

    if xn <= table.circle_root {
        // Middle circular arc centered at (0, 1) with radius 1.
        let dy = 1.0 - yn_from_outer;
        return xn * xn + dy * dy <= 1.0 + 1e-12;
    }

    // Mirror exit blend: swap axes (x' = 1 - yn, y' = 1 - xn).
    let y_mirror = v / r;
    if y_mirror <= BLEND_EXTENT {
        let x_mirror = 1.0 - xn;
        return x_mirror >= eval_blend_with(&table.coeffs, y_mirror);
    }

    false
}

/// Returns the generous `150×22` invisible hover/hit sensor rectangle centered over Dot mode.
pub fn dot_sensor_rect(dot_rect: RectF64) -> RectF64 {
    let cx = dot_rect.center_x();
    let cy = dot_rect.center_y();
    RectF64::from_xywh(
        cx - DOT_SENSOR_WIDTH * 0.5,
        cy - DOT_SENSOR_HEIGHT * 0.5,
        DOT_SENSOR_WIDTH,
        DOT_SENSOR_HEIGHT,
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn blend_curve_starts_and_joins_circle_smoothly() {
        let table = lut();
        let y0 = eval_blend_with(&table.coeffs, 0.0);
        let y_end = eval_blend_with(&table.coeffs, BLEND_EXTENT);
        let expected_end = 1.0 - (1.0 - BLEND_EXTENT * BLEND_EXTENT).sqrt();
        assert!(y0.abs() < 1e-12);
        assert!((y_end - expected_end).abs() < 1e-9);
    }

    #[test]
    fn build_squircle_produces_closed_path() {
        let cmds = build_squircle(RectF64::from_xywh(0.0, 0.0, 220.0, 40.0), 20.0);
        assert!(matches!(cmds.first(), Some(PathCmd::MoveTo(_))));
        assert!(matches!(cmds.last(), Some(PathCmd::Close)));
        let arc_count = cmds
            .iter()
            .filter(|c| matches!(c, PathCmd::ArcTo { .. }))
            .count();
        assert_eq!(arc_count, 4);
    }

    #[test]
    fn contains_point_matches_capsule_interior_and_corner_cutout() {
        let rect = RectF64::from_xywh(0.0, 0.0, 200.0, 40.0);
        assert!(contains_point(rect, 20.0, 100.0, 20.0));
        assert!(contains_point(rect, 20.0, 20.0, 0.5));
        assert!(contains_point(rect, 20.0, 1.0, 20.0));
        // Bounding-box corners outside the G3 capsule must pass through.
        assert!(!contains_point(rect, 20.0, 0.5, 0.5));
        assert!(!contains_point(rect, 20.0, 199.5, 39.5));
        assert!(!contains_point(rect, 20.0, -1.0, 20.0));
    }

    #[test]
    fn contains_point_is_symmetric_across_all_corners() {
        let rect = RectF64::from_xywh(10.0, 20.0, 120.0, 80.0);
        let r = 24.0;
        let dx = 4.0;
        let dy = 4.0;
        assert_eq!(
            contains_point(rect, r, rect.left + dx, rect.top + dy),
            contains_point(rect, r, rect.right - dx, rect.top + dy)
        );
        assert_eq!(
            contains_point(rect, r, rect.left + dx, rect.top + dy),
            contains_point(rect, r, rect.right - dx, rect.bottom - dy)
        );
        assert_eq!(
            contains_point(rect, r, rect.left + dx, rect.top + dy),
            contains_point(rect, r, rect.left + dx, rect.bottom - dy)
        );
    }

    #[test]
    fn dot_sensor_rect_is_centered_150x22() {
        let dot = RectF64::from_xywh(200.0, 8.0, 68.0, 8.0);
        let sensor = dot_sensor_rect(dot);
        assert_eq!(sensor.width(), DOT_SENSOR_WIDTH);
        assert_eq!(sensor.height(), DOT_SENSOR_HEIGHT);
        assert!((sensor.center_x() - dot.center_x()).abs() < 1e-9);
        assert!((sensor.center_y() - dot.center_y()).abs() < 1e-9);
    }
}
