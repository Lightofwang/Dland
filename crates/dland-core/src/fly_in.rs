//! S-curve cubic Bezier fly-in animation solver for screenshots and copied text.
//!
//! Computes a sweeping S-curve trajectory from the origin (screenshot selection rect or
//! cursor copy location) curving gracefully into the bottom center of the Dynamic Island,
//! along with tapered luminous comet trail samples, banking tilt, sparkle motes, and an
//! exact impact trigger moment so the island plays a synchronized elastic "gulp" reaction.

use crate::annotation::{RectI32, Rgba};
use crate::squircle::{PointF64, RectF64};

/// Total fly-in duration in seconds (standard motion).
pub const FLY_IN_DURATION_S: f64 = 0.58;
/// Shortened duration when Windows Reduced Motion is enabled.
pub const FLY_IN_DURATION_REDUCED_S: f64 = 0.16;
/// Normalized time `t` at which the card dives into the island and fires the gulp impulse.
pub const FLY_IN_IMPACT_T: f64 = 0.78;
/// Number of sampled points along the glowing comet ribbon behind the flying card.
pub const FLY_IN_TRAIL_SAMPLES: usize = 24;
/// Number of subtle floating sparkle motes drifting off the comet trail.
pub const FLY_IN_SPARKLE_COUNT: usize = 8;

/// Visual theme and content flavor of an in-flight card.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum FlyInKind {
    Screenshot { accent: Rgba },
    ClipboardText { preview: String, accent: Rgba },
}

impl FlyInKind {
    pub fn accent(&self) -> Rgba {
        match self {
            Self::Screenshot { accent } | Self::ClipboardText { accent, .. } => *accent,
        }
    }
}

/// One point along the glowing tapered comet ribbon.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct TrailSample {
    pub pos: PointF64,
    /// `0.0` at tail end -> `1.0` right behind the flying card head.
    pub head_factor: f64,
}

/// One subtle glowing bokeh sparkle drifting near the trajectory.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SparkleSample {
    pub pos: PointF64,
    pub radius_dip: f64,
    pub alpha: f64,
}

/// Complete per-frame visual sample produced by [`FlyInAnimation::sample`].
#[derive(Debug, Clone)]
pub struct FlyInFrame {
    pub center: PointF64,
    pub card_width: f64,
    pub card_height: f64,
    pub corner_radius: f64,
    pub rotation_deg: f64,
    pub card_alpha: f64,
    pub lift_glow: f64,
    pub target: PointF64,
    /// `0.0` before impact, `0.0..=1.0` expanding shockwave ring at island entry after impact.
    pub shockwave_progress: f64,
    pub trail: Vec<TrailSample>,
    pub sparkles: Vec<SparkleSample>,
    pub impact_ready: bool,
    pub finished: bool,
}

/// Stateful cubic Bezier S-curve fly-in trajectory & clock.
#[derive(Debug, Clone)]
pub struct FlyInAnimation {
    pub kind: FlyInKind,
    pub p0: PointF64,
    pub p1: PointF64,
    pub p2: PointF64,
    pub p3: PointF64,
    pub start_width: f64,
    pub start_height: f64,
    pub monitor_width_dip: f64,
    pub monitor_height_dip: f64,
    pub elapsed_s: f64,
    pub duration_s: f64,
    pub impact_fired: bool,
    pub reduced_motion: bool,
}

impl FlyInAnimation {
    /// Constructs a sweeping S-curve from `start_rect` into `island_entry` (both in monitor-local DIP).
    pub fn new(
        kind: FlyInKind,
        start_rect: RectF64,
        island_entry: PointF64,
        monitor_width_dip: f64,
        monitor_height_dip: f64,
        reduced_motion: bool,
    ) -> Self {
        let sx = start_rect
            .center_x()
            .clamp(40.0, (monitor_width_dip - 40.0).max(40.0));
        let sy = start_rect
            .center_y()
            .clamp(50.0, (monitor_height_dip - 40.0).max(50.0));
        let tx = island_entry.x;
        let ty = island_entry.y;

        let dx = tx - sx;
        let dy = ty - sy;
        let dist = dx.hypot(dy).max(120.0);

        // Graceful S-curve matching the user's sketch:
        // If starting on the right (sx >= tx), curve leftward & gently down first,
        // sweep wide on the opposite flank, then arc cleanly upward into the island bottom.
        let side = if sx >= tx { -1.0 } else { 1.0 };
        let swing_x = (dist * 0.44).clamp(115.0, (monitor_width_dip * 0.34).max(150.0));
        let dip_y = (dist * 0.14).clamp(32.0, 105.0);
        let entry_offset_x = (dist * 0.08).clamp(16.0, 62.0);
        let entry_pull_y = (dist * 0.44).clamp(110.0, (monitor_height_dip * 0.36).max(140.0));

        let p0 = PointF64::new(sx, sy);
        let p1 = PointF64::new(
            (sx + side * swing_x).clamp(36.0, (monitor_width_dip - 36.0).max(36.0)),
            (sy + dip_y).clamp(60.0, (monitor_height_dip - 28.0).max(60.0)),
        );
        let p2 = PointF64::new(
            (tx + side * entry_offset_x).clamp(36.0, (monitor_width_dip - 36.0).max(36.0)),
            (ty + entry_pull_y).clamp(ty + 64.0, (monitor_height_dip - 40.0).max(ty + 64.0)),
        );
        let p3 = PointF64::new(tx, ty);

        // Clamp floating card starting size so full-screen screenshots still read as a sleek flying card.
        let (start_width, start_height) = match kind {
            FlyInKind::Screenshot { .. } => {
                let rw = start_rect.width().max(48.0);
                let rh = start_rect.height().max(36.0);
                let scale = (220.0 / rw).min(148.0 / rh).min(1.0);
                ((rw * scale).max(76.0), (rh * scale).max(52.0))
            }
            FlyInKind::ClipboardText { .. } => (
                start_rect.width().clamp(140.0, 224.0),
                start_rect.height().clamp(38.0, 48.0),
            ),
        };

        Self {
            kind,
            p0,
            p1,
            p2,
            p3,
            start_width,
            start_height,
            monitor_width_dip: monitor_width_dip.max(1.0),
            monitor_height_dip: monitor_height_dip.max(1.0),
            elapsed_s: 0.0,
            duration_s: if reduced_motion {
                FLY_IN_DURATION_REDUCED_S
            } else {
                FLY_IN_DURATION_S
            },
            impact_fired: false,
            reduced_motion,
        }
    }

    /// Computes a deterministic monitor-local DIP bounding rectangle that strictly contains the
    /// entire fly-in trajectory, flying card (including peak scale, `±16°` banking rotation,
    /// lift glow, and drop shadow), comet trail, drifting sparkles, and island-entry shockwave,
    /// clipped to `[0, monitor_width_dip] × [0, monitor_height_dip]`.
    pub fn bounds_dip(&self) -> RectF64 {
        // Maximum card visual padding in local space:
        // - outer glow_pad <= 5.5 + 1.0 * 4.5 = 10.0 DIP on all sides
        // - drop shadow extends +8.0 DIP bottom / ±3.0 DIP sides (covered by 10.0 DIP)
        // - rim stroke extends +0.8 DIP (covered by 10.0 DIP)
        const CARD_EFFECT_PAD: f64 = 10.0;
        const AA_PAD: f64 = 2.0;
        // Peak anticipation pop scale from `0.90 + 0.16 * ease_out_back(x)` (~1.076001) at u=0.
        const POP_PEAK_SCALE: f64 = 1.08;
        // Peak in-flight scale during S-curve sweep (`raw_u >= 0`) with up to ±16° rotation.
        const FLIGHT_PEAK_SCALE: f64 = 1.06;
        const MAX_BANK_DEG: f64 = 16.0;
        // Comet trail outer radius <= 10.0 DIP; sparkle max normal drift (21.5) + outer glow
        // radius (3.6 * 2.4 = 8.64) = 30.14 DIP -> 31.0 DIP with AA pad.
        const TRAIL_SPARKLE_PAD: f64 = 31.0;
        // Impact shockwave around p3: max rx = 68.0, ry = 30.0, outer half-stroke <= 1.4 + AA.
        const SHOCKWAVE_PAD_X: f64 = 71.0;
        const SHOCKWAVE_PAD_Y: f64 = 33.0;

        let (mut min_x, mut max_x, mut min_y, mut max_y) = if self.reduced_motion {
            // Reduced motion travels linearly p0 -> p3 with zero rotation and no trail/sparkles.
            let p0_hx = self.start_width.max(16.0) * 0.5 + CARD_EFFECT_PAD + AA_PAD;
            let p0_hy = self.start_height.max(12.0) * 0.5 + CARD_EFFECT_PAD + AA_PAD;
            let p3_hx = (self.start_width * 0.45).max(16.0) * 0.5 + CARD_EFFECT_PAD + AA_PAD;
            let p3_hy = (self.start_height * 0.45).max(12.0) * 0.5 + CARD_EFFECT_PAD + AA_PAD;
            (
                (self.p0.x - p0_hx).min(self.p3.x - p3_hx),
                (self.p0.x + p0_hx).max(self.p3.x + p3_hx),
                (self.p0.y - p0_hy).min(self.p3.y - p3_hy),
                (self.p0.y + p0_hy).max(self.p3.y + p3_hy),
            )
        } else {
            let (c_min_x, c_max_x) =
                cubic_bezier_1d_bounds(self.p0.x, self.p1.x, self.p2.x, self.p3.x);
            let (c_min_y, c_max_y) =
                cubic_bezier_1d_bounds(self.p0.y, self.p1.y, self.p2.y, self.p3.y);

            let flight_hx =
                (self.start_width * FLIGHT_PEAK_SCALE).max(10.0) * 0.5 + CARD_EFFECT_PAD;
            let flight_hy =
                (self.start_height * FLIGHT_PEAK_SCALE).max(8.0) * 0.5 + CARD_EFFECT_PAD;
            let max_rad = MAX_BANK_DEG.to_radians();
            let card_pad_x = rotated_max_extent(flight_hx, flight_hy, max_rad) + AA_PAD;
            let card_pad_y = rotated_max_extent(flight_hy, flight_hx, max_rad) + AA_PAD;

            let curve_pad_x = card_pad_x.max(TRAIL_SPARKLE_PAD);
            let curve_pad_y = card_pad_y.max(TRAIL_SPARKLE_PAD);

            // Include unrotated anticipation pop peak at p0.
            let pop_hx =
                (self.start_width * POP_PEAK_SCALE).max(10.0) * 0.5 + CARD_EFFECT_PAD + AA_PAD;
            let pop_hy =
                (self.start_height * POP_PEAK_SCALE).max(8.0) * 0.5 + CARD_EFFECT_PAD + AA_PAD;

            (
                (c_min_x - curve_pad_x).min(self.p0.x - pop_hx),
                (c_max_x + curve_pad_x).max(self.p0.x + pop_hx),
                (c_min_y - curve_pad_y).min(self.p0.y - pop_hy),
                (c_max_y + curve_pad_y).max(self.p0.y + pop_hy),
            )
        };

        // Union with entry shockwave centered at p3 (present in both standard and reduced motion).
        min_x = min_x.min(self.p3.x - SHOCKWAVE_PAD_X);
        max_x = max_x.max(self.p3.x + SHOCKWAVE_PAD_X);
        min_y = min_y.min(self.p3.y - SHOCKWAVE_PAD_Y);
        max_y = max_y.max(self.p3.y + SHOCKWAVE_PAD_Y);

        let mon_w = self.monitor_width_dip.max(1.0);
        let mon_h = self.monitor_height_dip.max(1.0);
        let left = min_x.clamp(0.0, mon_w);
        let top = min_y.clamp(0.0, mon_h);
        let right = max_x.clamp(left, mon_w);
        let bottom = max_y.clamp(top, mon_h);
        RectF64 {
            left,
            top,
            right,
            bottom,
        }
    }

    /// Evaluates the cubic Bezier position at parameter `u` in `0.0..=1.0`.
    pub fn bezier_pos(&self, u: f64) -> PointF64 {
        let u = u.clamp(0.0, 1.0);
        let inv = 1.0 - u;
        let inv2 = inv * inv;
        let inv3 = inv2 * inv;
        let u2 = u * u;
        let u3 = u2 * u;
        PointF64::new(
            inv3 * self.p0.x
                + 3.0 * inv2 * u * self.p1.x
                + 3.0 * inv * u2 * self.p2.x
                + u3 * self.p3.x,
            inv3 * self.p0.y
                + 3.0 * inv2 * u * self.p1.y
                + 3.0 * inv * u2 * self.p2.y
                + u3 * self.p3.y,
        )
    }

    /// Evaluates the cubic Bezier derivative (tangent vector) at parameter `u`.
    pub fn bezier_tangent(&self, u: f64) -> PointF64 {
        let u = u.clamp(0.0, 1.0);
        let inv = 1.0 - u;
        let dx = 3.0 * inv * inv * (self.p1.x - self.p0.x)
            + 6.0 * inv * u * (self.p2.x - self.p1.x)
            + 3.0 * u * u * (self.p3.x - self.p2.x);
        let dy = 3.0 * inv * inv * (self.p1.y - self.p0.y)
            + 6.0 * inv * u * (self.p2.y - self.p1.y)
            + 3.0 * u * u * (self.p3.y - self.p2.y);
        PointF64::new(dx, dy)
    }

    /// Advances the animation clock by `dt` seconds (clamped to `0.05s`) and returns whether
    /// the island gulp impact fired on this tick.
    pub fn tick(&mut self, dt: f64) -> bool {
        if dt.is_finite() && dt > 0.0 {
            self.elapsed_s += dt.min(0.05);
        }
        let t = (self.elapsed_s / self.duration_s.max(0.01)).clamp(0.0, 1.0);
        if !self.impact_fired && t >= FLY_IN_IMPACT_T {
            self.impact_fired = true;
            return true;
        }
        false
    }

    pub fn is_finished(&self) -> bool {
        self.elapsed_s >= self.duration_s
    }

    /// Samples full visual geometry, glowing comet ribbon, and sparkles for the current frame.
    pub fn sample(&self) -> FlyInFrame {
        let t = (self.elapsed_s / self.duration_s.max(0.01)).clamp(0.0, 1.0);

        if self.reduced_motion {
            let fade = 1.0 - smoothstep(t, 0.55, 1.0);
            let s = 1.0 - 0.55 * ease_out_cubic(t);
            let pos = PointF64::new(
                self.p0.x + (self.p3.x - self.p0.x) * ease_out_cubic(t),
                self.p0.y + (self.p3.y - self.p0.y) * ease_out_cubic(t),
            );
            return FlyInFrame {
                center: pos,
                card_width: (self.start_width * s).max(16.0),
                card_height: (self.start_height * s).max(12.0),
                corner_radius: (12.0 * s).max(4.0),
                rotation_deg: 0.0,
                card_alpha: fade,
                lift_glow: (1.0 - t) * 0.5,
                target: self.p3,
                shockwave_progress: if t >= FLY_IN_IMPACT_T {
                    ((t - FLY_IN_IMPACT_T) / (1.0 - FLY_IN_IMPACT_T)).clamp(0.0, 1.0)
                } else {
                    0.0
                },
                trail: Vec::new(),
                sparkles: Vec::new(),
                impact_ready: t >= FLY_IN_IMPACT_T,
                finished: t >= 1.0,
            };
        }

        // Phase 1: 0.00..0.13 anticipation pop & glow lift at origin.
        // Phase 2: 0.13..0.82 graceful S-curve flight accelerating into island bottom center.
        // Phase 3: 0.82..1.00 comet tail drains into island + subtle entry shockwave bloom.
        let flight_start = 0.13;
        let flight_end = 0.82;
        let raw_u = ((t - flight_start) / (flight_end - flight_start)).clamp(0.0, 1.0);
        // Smooth S-shaped acceleration: gentle departure, brisk fluid sweep through the arc.
        let u = ease_swoop(raw_u);

        let center = self.bezier_pos(u);
        let tan = self.bezier_tangent(u);
        let tan_len = tan.x.hypot(tan.y).max(1.0);

        // Scale: brief anticipation lift 0.90 -> 1.06, then smooth perspective shrink 1.06 -> 0.14.
        let scale = if t < flight_start {
            let k = ease_out_back(t / flight_start);
            0.90 + 0.16 * k
        } else {
            let shrink = ease_in_quad(raw_u);
            (1.06 * (1.0 - 0.87 * shrink)).max(0.12)
        };

        // Velocity-aligned banking tilt (peaks mid-arc at ±16°, straightens to 0° on island entry).
        let bank_envelope = (std::f64::consts::PI * u).sin();
        let horiz_ratio = (tan.x / tan_len).clamp(-1.0, 1.0);
        let rotation_deg = horiz_ratio * 16.0 * bank_envelope;

        // Card stays crisp through the swoop, then melts smoothly right as it enters the island.
        let card_alpha = if t < 0.04 {
            t / 0.04
        } else {
            1.0 - smoothstep(t, 0.72, 0.84)
        };
        let lift_glow = if t < 0.25 {
            1.0 - (t / 0.25) * 0.45
        } else {
            (1.0 - smoothstep(t, 0.25, 0.84)) * 0.55
        };

        // Tapered glowing comet trail along the Bezier curve behind the card.
        let mut trail = Vec::with_capacity(FLY_IN_TRAIL_SAMPLES);
        let trail_head_u = if t <= flight_end { u } else { 1.0 };
        let trail_span = if t <= flight_end {
            0.34 * smoothstep(raw_u, 0.0, 0.28)
        } else {
            let drain = (t - flight_end) / (1.0 - flight_end);
            0.34 * (1.0 - ease_out_cubic(drain))
        };
        if trail_span > 0.008 {
            let tail_u = (trail_head_u - trail_span).max(0.0);
            for i in 0..FLY_IN_TRAIL_SAMPLES {
                let frac = i as f64 / (FLY_IN_TRAIL_SAMPLES - 1) as f64;
                let su = tail_u + (trail_head_u - tail_u) * frac;
                trail.push(TrailSample {
                    pos: self.bezier_pos(su),
                    head_factor: frac,
                });
            }
        }

        // Subtle drifting bokeh sparkles seeded along the active comet wake.
        let mut sparkles = Vec::with_capacity(FLY_IN_SPARKLE_COUNT);
        if trail_span > 0.04 {
            let tail_u = (trail_head_u - trail_span).max(0.0);
            for idx in 0..FLY_IN_SPARKLE_COUNT {
                let f = (idx as f64 + 0.5) / FLY_IN_SPARKLE_COUNT as f64;
                let su = tail_u + (trail_head_u - tail_u) * f;
                let base = self.bezier_pos(su);
                let st = self.bezier_tangent(su);
                let slen = st.x.hypot(st.y).max(1.0);
                // Normal perpendicular to curve
                let nx = -st.y / slen;
                let ny = st.x / slen;
                let sign = if idx % 2 == 0 { 1.0 } else { -1.0 };
                let phase = (idx as f64) * 1.73 + t * 9.0;
                let drift = sign * (6.0 + 11.0 * (1.0 - f)) + phase.sin() * 4.5;
                let twinkle = 0.55 + 0.45 * (phase * 1.4).cos();
                let tail_fade = (1.0 - smoothstep(t, 0.80, 0.98)) * f.powf(0.75);
                sparkles.push(SparkleSample {
                    pos: PointF64::new(base.x + nx * drift, base.y + ny * drift),
                    radius_dip: (1.5 + 2.1 * f) * (0.75 + 0.25 * twinkle),
                    alpha: (0.78 * tail_fade * twinkle).clamp(0.0, 1.0),
                });
            }
        }

        let shockwave_progress = if t >= FLY_IN_IMPACT_T {
            ((t - FLY_IN_IMPACT_T) / (1.0 - FLY_IN_IMPACT_T)).clamp(0.0, 1.0)
        } else {
            0.0
        };

        let base_radius = match self.kind {
            FlyInKind::Screenshot { .. } => 12.0,
            FlyInKind::ClipboardText { .. } => 18.0,
        };

        FlyInFrame {
            center,
            card_width: (self.start_width * scale).max(10.0),
            card_height: (self.start_height * scale).max(8.0),
            corner_radius: (base_radius * scale).max(3.0),
            rotation_deg,
            card_alpha: card_alpha.clamp(0.0, 1.0),
            lift_glow: lift_glow.clamp(0.0, 1.0),
            target: self.p3,
            shockwave_progress,
            trail,
            sparkles,
            impact_ready: t >= FLY_IN_IMPACT_T,
            finished: t >= 1.0,
        }
    }
}

/// Converts a monitor-local DIP bounding rectangle into a virtual-screen physical pixel
/// rectangle clamped strictly within `mon_rect`, together with the exact pixel-aligned
/// monitor-local DIP origin `(origin_x_dip, origin_y_dip)` for Direct2D translation.
pub fn compute_overlay_rect_px(
    bounds_dip: RectF64,
    mon_rect: RectI32,
    mon_scale: f64,
) -> (RectI32, (f32, f32)) {
    let scale = if mon_scale.is_finite() && mon_scale > 0.0 {
        mon_scale
    } else {
        1.0
    };
    let mon_w = mon_rect.width.max(1);
    let mon_h = mon_rect.height.max(1);

    let local_left = (bounds_dip.left * scale).floor() as i32;
    let local_top = (bounds_dip.top * scale).floor() as i32;
    let local_right = (bounds_dip.right * scale).ceil() as i32;
    let local_bottom = (bounds_dip.bottom * scale).ceil() as i32;

    let clamped_left = local_left.clamp(0, mon_w - 1);
    let clamped_top = local_top.clamp(0, mon_h - 1);
    let clamped_right = local_right.clamp(clamped_left + 1, mon_w);
    let clamped_bottom = local_bottom.clamp(clamped_top + 1, mon_h);

    let overlay_rect = RectI32::new(
        mon_rect.x + clamped_left,
        mon_rect.y + clamped_top,
        (clamped_right - clamped_left).max(1),
        (clamped_bottom - clamped_top).max(1),
    );
    let origin_dip = (
        (clamped_left as f64 / scale) as f32,
        (clamped_top as f64 / scale) as f32,
    );
    (overlay_rect, origin_dip)
}

/// Exact analytical min/max of a 1D cubic Bezier curve over `u ∈ [0, 1]`.
fn cubic_bezier_1d_bounds(v0: f64, v1: f64, v2: f64, v3: f64) -> (f64, f64) {
    let mut min_v = v0.min(v3);
    let mut max_v = v0.max(v3);

    let eval = |u: f64| {
        let inv = 1.0 - u;
        inv * inv * inv * v0 + 3.0 * inv * inv * u * v1 + 3.0 * inv * u * u * v2 + u * u * u * v3
    };

    let d0 = v1 - v0;
    let d1 = v2 - v1;
    let d2 = v3 - v2;
    let a = d0 - 2.0 * d1 + d2;
    let b = 2.0 * (d1 - d0);
    let c = d0;

    let mut check_root = |u: f64| {
        if u > 0.0 && u < 1.0 {
            let v = eval(u);
            min_v = min_v.min(v);
            max_v = max_v.max(v);
        }
    };

    if a.abs() < 1e-12 {
        if b.abs() > 1e-12 {
            check_root(-c / b);
        }
    } else {
        let disc = b * b - 4.0 * a * c;
        if disc >= 0.0 {
            let sqrt_disc = disc.sqrt();
            check_root((-b - sqrt_disc) / (2.0 * a));
            check_root((-b + sqrt_disc) / (2.0 * a));
        }
    }

    (min_v, max_v)
}

/// Exact maximum of `primary * cos(θ) + secondary * sin(θ)` for `θ ∈ [0, max_angle_rad]`.
fn rotated_max_extent(primary: f64, secondary: f64, max_angle_rad: f64) -> f64 {
    let opt = secondary.atan2(primary).min(max_angle_rad);
    primary * opt.cos() + secondary * opt.sin()
}

fn smoothstep(x: f64, e0: f64, e1: f64) -> f64 {
    let u = ((x - e0) / (e1 - e0)).clamp(0.0, 1.0);
    u * u * (3.0 - 2.0 * u)
}

fn ease_out_cubic(x: f64) -> f64 {
    let inv = 1.0 - x.clamp(0.0, 1.0);
    1.0 - inv * inv * inv
}

fn ease_in_quad(x: f64) -> f64 {
    let x = x.clamp(0.0, 1.0);
    x * x
}

fn ease_out_back(x: f64) -> f64 {
    let x = x.clamp(0.0, 1.0);
    let c1 = 1.70158;
    let c3 = c1 + 1.0;
    1.0 + c3 * (x - 1.0).powi(3) + c1 * (x - 1.0).powi(2)
}

/// Asymmetric fluid swoop curve: smooth departure, swift mid-arc acceleration, silky arrival.
fn ease_swoop(x: f64) -> f64 {
    let x = x.clamp(0.0, 1.0);
    if x < 0.5 {
        4.0 * x * x * x
    } else {
        1.0 - (-2.0 * x + 2.0).powi(3) / 2.0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn s_curve_sweeps_laterally_and_enters_island_upward() {
        let anim = FlyInAnimation::new(
            FlyInKind::Screenshot {
                accent: Rgba::rgb(0x10, 0xE8, 0x8A),
            },
            RectF64::from_xywh(1050.0, 620.0, 320.0, 220.0),
            PointF64::new(960.0, 48.0),
            1920.0,
            1080.0,
            false,
        );

        let p0 = anim.bezier_pos(0.0);
        let p_mid = anim.bezier_pos(0.45);
        let p1 = anim.bezier_pos(1.0);
        assert!((p0.x - 1210.0).abs() < 1e-6);
        assert!((p1.x - 960.0).abs() < 1e-6);
        assert!((p1.y - 48.0).abs() < 1e-6);
        // S-curve from bottom-right must bow to the left of the island center before hooking up.
        assert!(
            p_mid.x < 960.0,
            "expected S-curve belly to swing left of center, got x={}",
            p_mid.x
        );
        // Entry tangent at u=1.0 must point strictly upward (dy < 0) into the island bottom.
        let entry_tan = anim.bezier_tangent(1.0);
        assert!(
            entry_tan.y < -100.0,
            "expected upward entry tangent, got dy={}",
            entry_tan.y
        );
    }

    #[test]
    fn fly_in_fires_impact_once_emits_trail_and_finishes() {
        let mut anim = FlyInAnimation::new(
            FlyInKind::ClipboardText {
                preview: "hello world".into(),
                accent: Rgba::rgb(0x38, 0xBD, 0xF8),
            },
            RectF64::from_xywh(300.0, 500.0, 180.0, 42.0),
            PointF64::new(960.0, 48.0),
            1920.0,
            1080.0,
            false,
        );

        let mut impact_count = 0usize;
        let mut max_trail = 0usize;
        for _ in 0..80 {
            if anim.tick(1.0 / 120.0) {
                impact_count += 1;
            }
            let frame = anim.sample();
            max_trail = max_trail.max(frame.trail.len());
        }
        assert_eq!(impact_count, 1);
        assert_eq!(max_trail, FLY_IN_TRAIL_SAMPLES);
        assert!(anim.is_finished());
        assert!(anim.sample().finished);
    }

    #[test]
    fn reduced_motion_completes_quickly_without_trail() {
        let mut anim = FlyInAnimation::new(
            FlyInKind::Screenshot {
                accent: Rgba::rgb(0x10, 0xE8, 0x8A),
            },
            RectF64::from_xywh(100.0, 200.0, 120.0, 90.0),
            PointF64::new(960.0, 48.0),
            1920.0,
            1080.0,
            true,
        );
        for _ in 0..12 {
            anim.tick(0.02);
        }
        let sample = anim.sample();
        assert!(sample.finished);
        assert!(sample.trail.is_empty());
    }

    /// Asserts that `anim.bounds_dip()` stays within monitor limits and strictly contains every
    /// visual element sampled across `t ∈ [0, 1]` (rotated card + glow + shadow, trail + outer
    /// width, sparkles + glow radius, and shockwave outer ellipse + stroke), clipped to the monitor.
    fn assert_bounds_contain_full_trajectory(mut anim: FlyInAnimation) {
        let bounds = anim.bounds_dip();
        let mon_w = anim.monitor_width_dip;
        let mon_h = anim.monitor_height_dip;

        assert!(bounds.left >= 0.0 && bounds.left <= mon_w);
        assert!(bounds.top >= 0.0 && bounds.top <= mon_h);
        assert!(bounds.right >= bounds.left && bounds.right <= mon_w);
        assert!(bounds.bottom >= bounds.top && bounds.bottom <= mon_h);

        let clamp_x = |x: f64| x.clamp(0.0, mon_w);
        let clamp_y = |y: f64| y.clamp(0.0, mon_h);

        let steps = 200;
        for step in 0..=steps {
            anim.elapsed_s = anim.duration_s * (step as f64 / steps as f64);
            let frame = anim.sample();

            // 1. Rotated card + glow + shadow corners
            if frame.card_alpha > 0.02 {
                let hw = frame.card_width * 0.5;
                let hh = frame.card_height * 0.5;
                let glow_pad = 5.5 + frame.lift_glow * 4.5;
                let left_ext = (hw + glow_pad).max(hw + 3.0);
                let right_ext = (hw + glow_pad).max(hw + 3.0);
                let top_ext = hh + glow_pad;
                let bottom_ext = (hh + glow_pad).max(hh + 8.0);
                let rad = frame.rotation_deg.to_radians();
                let (sin_r, cos_r) = rad.sin_cos();
                for &(lx, ly) in &[
                    (-left_ext, -top_ext),
                    (right_ext, -top_ext),
                    (right_ext, bottom_ext),
                    (-left_ext, bottom_ext),
                ] {
                    let wx = clamp_x(frame.center.x + lx * cos_r - ly * sin_r);
                    let wy = clamp_y(frame.center.y + lx * sin_r + ly * cos_r);
                    assert!(
                        bounds.contains(wx, wy),
                        "step {step}: card corner ({wx:.2}, {wy:.2}) outside bounds {bounds:?}"
                    );
                }
            }

            // 2. Comet trail samples + outer stroke radius (max 10.0 DIP)
            for sample in &frame.trail {
                let hf = sample.head_factor;
                let r = (2.0 + 18.0 * hf * hf) * 0.5;
                for &(dx, dy) in &[(-r, 0.0), (r, 0.0), (0.0, -r), (0.0, r)] {
                    let px = clamp_x(sample.pos.x + dx);
                    let py = clamp_y(sample.pos.y + dy);
                    assert!(
                        bounds.contains(px, py),
                        "step {step}: trail point ({px:.2}, {py:.2}) outside bounds {bounds:?}"
                    );
                }
            }

            // 3. Sparkles + outer glow radius (2.4 * radius_dip)
            for sp in &frame.sparkles {
                if sp.alpha > 0.02 {
                    let r = sp.radius_dip * 2.4;
                    for &(dx, dy) in &[(-r, 0.0), (r, 0.0), (0.0, -r), (0.0, r)] {
                        let px = clamp_x(sp.pos.x + dx);
                        let py = clamp_y(sp.pos.y + dy);
                        assert!(
                            bounds.contains(px, py),
                            "step {step}: sparkle ({px:.2}, {py:.2}) outside bounds {bounds:?}"
                        );
                    }
                }
            }

            // 4. Shockwave outer ellipse + half stroke
            if frame.shockwave_progress > 0.01 && frame.shockwave_progress < 0.99 {
                let p = frame.shockwave_progress;
                let ease = 1.0 - (1.0 - p).powi(3);
                let half_stroke = 0.5 * 2.8 * (1.0 - p * 0.65);
                let rx = 14.0 + 54.0 * ease + half_stroke;
                let ry = 8.0 + 22.0 * ease + half_stroke;
                for &(dx, dy) in &[(-rx, 0.0), (rx, 0.0), (0.0, -ry), (0.0, ry)] {
                    let px = clamp_x(frame.target.x + dx);
                    let py = clamp_y(frame.target.y + dy);
                    assert!(
                        bounds.contains(px, py),
                        "step {step}: shockwave ({px:.2}, {py:.2}) outside bounds {bounds:?}"
                    );
                }
            }
        }
    }

    #[test]
    fn bounds_dip_contains_all_quadrants_edges_large_screenshots_and_reduced_motion() {
        let cases = [
            // Top-left quadrant
            (
                FlyInKind::ClipboardText {
                    preview: "top-left".into(),
                    accent: Rgba::rgb(0x38, 0xBD, 0xF8),
                },
                RectF64::from_xywh(120.0, 140.0, 180.0, 42.0),
                PointF64::new(960.0, 48.0),
                1920.0,
                1080.0,
                false,
            ),
            // Top-right quadrant
            (
                FlyInKind::ClipboardText {
                    preview: "top-right".into(),
                    accent: Rgba::rgb(0x38, 0xBD, 0xF8),
                },
                RectF64::from_xywh(1620.0, 180.0, 200.0, 44.0),
                PointF64::new(960.0, 48.0),
                1920.0,
                1080.0,
                false,
            ),
            // Bottom-left quadrant
            (
                FlyInKind::Screenshot {
                    accent: Rgba::rgb(0x10, 0xE8, 0x8A),
                },
                RectF64::from_xywh(80.0, 820.0, 320.0, 200.0),
                PointF64::new(960.0, 48.0),
                1920.0,
                1080.0,
                false,
            ),
            // Bottom-right quadrant (far corner)
            (
                FlyInKind::Screenshot {
                    accent: Rgba::rgb(0x10, 0xE8, 0x8A),
                },
                RectF64::from_xywh(1600.0, 860.0, 300.0, 200.0),
                PointF64::new(960.0, 48.0),
                1920.0,
                1080.0,
                false,
            ),
            // Screen edge origin (clamped against left/top edge)
            (
                FlyInKind::ClipboardText {
                    preview: "edge".into(),
                    accent: Rgba::rgb(0x38, 0xBD, 0xF8),
                },
                RectF64::from_xywh(0.0, 0.0, 160.0, 40.0),
                PointF64::new(960.0, 48.0),
                1920.0,
                1080.0,
                false,
            ),
            // Large full-screen 4K screenshot
            (
                FlyInKind::Screenshot {
                    accent: Rgba::rgb(0x10, 0xE8, 0x8A),
                },
                RectF64::from_xywh(0.0, 0.0, 3840.0, 2160.0),
                PointF64::new(1920.0, 48.0),
                3840.0,
                2160.0,
                false,
            ),
            // Reduced motion mode
            (
                FlyInKind::ClipboardText {
                    preview: "reduced".into(),
                    accent: Rgba::rgb(0x38, 0xBD, 0xF8),
                },
                RectF64::from_xywh(1100.0, 360.0, 180.0, 44.0),
                PointF64::new(960.0, 48.0),
                1920.0,
                1080.0,
                true,
            ),
        ];

        for (kind, start, target, mw, mh, reduced) in cases {
            let anim = FlyInAnimation::new(kind, start, target, mw, mh, reduced);
            assert_bounds_contain_full_trajectory(anim);
        }
    }

    #[test]
    fn bounds_dip_significantly_reduces_area_for_typical_local_copy() {
        // 4K monitor (3840x2160 @ 100% DPI), copying text in upper-center browser/editor area.
        let anim_4k = FlyInAnimation::new(
            FlyInKind::ClipboardText {
                preview: "copied snippet".into(),
                accent: Rgba::rgb(0x38, 0xBD, 0xF8),
            },
            RectF64::from_xywh(2000.0, 420.0, 180.0, 42.0),
            PointF64::new(1920.0, 48.0),
            3840.0,
            2160.0,
            false,
        );
        let bounds_4k = anim_4k.bounds_dip();
        let ratio_4k = (bounds_4k.width() * bounds_4k.height()) / (3840.0 * 2160.0);
        assert!(
            ratio_4k < 0.20,
            "expected cropped 4K overlay area < 20% of monitor, got {:.1}% ({bounds_4k:?})",
            ratio_4k * 100.0
        );

        // 4K monitor at 150% DPI (2560x1440 DIP), local region screenshot.
        let anim_150 = FlyInAnimation::new(
            FlyInKind::Screenshot {
                accent: Rgba::rgb(0x10, 0xE8, 0x8A),
            },
            RectF64::from_xywh(1320.0, 320.0, 260.0, 160.0),
            PointF64::new(1280.0, 48.0),
            2560.0,
            1440.0,
            false,
        );
        let bounds_150 = anim_150.bounds_dip();
        let ratio_150 = (bounds_150.width() * bounds_150.height()) / (2560.0 * 1440.0);
        assert!(
            ratio_150 < 0.25,
            "expected cropped 150% DPI overlay area < 25% of monitor, got {:.1}% ({bounds_150:?})",
            ratio_150 * 100.0
        );
    }

    #[test]
    fn compute_overlay_rect_px_aligns_dpi_and_secondary_monitor_offset() {
        // Secondary monitor positioned to the left of primary (-2560, 0), 150% DPI (scale = 1.5)
        let mon = RectI32::new(-2560, 0, 2560, 1440);
        let bounds = RectF64 {
            left: 100.3,
            top: 20.7,
            right: 500.2,
            bottom: 320.1,
        };
        let (rect, origin_dip) = compute_overlay_rect_px(bounds, mon, 1.5);
        // floor(100.3 * 1.5) = 150, floor(20.7 * 1.5) = 31
        // ceil(500.2 * 1.5) = 751, ceil(320.1 * 1.5) = 481
        assert_eq!(rect, RectI32::new(-2560 + 150, 31, 601, 450));
        assert!((origin_dip.0 - 100.0).abs() < 1e-5);
        assert!((origin_dip.1 - (31.0 / 1.5) as f32).abs() < 1e-5);

        // Out-of-range bounds clamp strictly inside monitor
        let oob = RectF64 {
            left: -50.0,
            top: -10.0,
            right: 9999.0,
            bottom: 9999.0,
        };
        let (clamped, origin_clamped) = compute_overlay_rect_px(oob, mon, 2.0);
        assert_eq!(clamped, mon);
        assert_eq!(origin_clamped, (0.0, 0.0));
    }
}
