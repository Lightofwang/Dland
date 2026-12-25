//! Semi-implicit Euler spring solver ported from Shima's `SpringValue.cs`.
//!
//! Key design choices preserved from `docs/DESIGN.md`:
//! - Sub-stepped integration (`MAX_SUB_STEP = 1/240s`) for stability under frame hiccups.
//! - Reversal damping (`REVERSAL_RETAIN = 0.3`) on opposing target interruptions so
//!   morphs respond promptly instead of coasting backward.
//! - Reduced-motion mode uses a stiff overdamped spring (~32ms settle, zero overshoot).

const REST_DELTA: f64 = 0.01;
const REST_SPEED: f64 = 0.05;
const MAX_SUB_STEP: f64 = 1.0 / 240.0;
const MAX_DT: f64 = 0.1;

/// Retained fraction of velocity when interrupted in the opposite direction.
pub const REVERSAL_RETAIN: f64 = 0.3;

const REDUCED_MOTION_OMEGA: f64 = 750.0;
const REDUCED_MOTION_DAMPING_RATIO: f64 = 1.01;
const REDUCED_MOTION_MAX_SUB_STEP: f64 = 1.0 / 3000.0;

/// Tuned spring parameters matching the measured overshoot/stagger profiles in `docs/DESIGN.md`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SpringParams {
    pub stiffness: f64,
    pub damping: f64,
    pub mass: f64,
}

/// Standard island transition presets for staggered fluid morphing.
pub struct IslandSpringPreset;

impl IslandSpringPreset {
    /// Dot -> Pill entry (snappy elastic pop; width leads slightly ahead of height).
    pub const DOT_TO_PILL_WIDTH: SpringParams = SpringParams {
        stiffness: 580.0,
        damping: 31.0,
        mass: 1.0,
    };
    pub const DOT_TO_PILL_HEIGHT: SpringParams = SpringParams {
        stiffness: 470.0,
        damping: 29.5,
        mass: 1.0,
    };

    /// Pill -> Expanded card (crisp ~130ms width lead with ~6.5% organic overshoot; height follows smoothly).
    pub const EXPAND_WIDTH: SpringParams = SpringParams {
        stiffness: 590.0,
        damping: 31.5,
        mass: 1.0,
    };
    pub const EXPAND_HEIGHT: SpringParams = SpringParams {
        stiffness: 465.0,
        damping: 29.5,
        mass: 1.0,
    };

    /// Expanded card -> Pill (height snaps shut first, width gathers briskly in ~165ms without sluggish tail).
    pub const COLLAPSE_WIDTH: SpringParams = SpringParams {
        stiffness: 520.0,
        damping: 37.5,
        mass: 1.0,
    };
    pub const COLLAPSE_HEIGHT: SpringParams = SpringParams {
        stiffness: 640.0,
        damping: 40.5,
        mass: 1.0,
    };

    /// Split transient circle / toolbar enter (ζ ≈ 0.58, lively elastic bounce).
    pub const SPLIT_ENTER: SpringParams = SpringParams {
        stiffness: 560.0,
        damping: 27.5,
        mass: 1.0,
    };

    /// Split transient circle / toolbar exit (ζ ≈ 0.90, clean crisp exit).
    pub const SPLIT_EXIT: SpringParams = SpringParams {
        stiffness: 640.0,
        damping: 45.5,
        mass: 1.0,
    };

    /// Critically damped opacity fade (ζ ≈ 0.99, zero overshoot).
    pub const OPACITY: SpringParams = SpringParams {
        stiffness: 560.0,
        damping: 47.0,
        mass: 1.0,
    };
}

/// Scalar spring solver tracking overshoot, reversal backtrack, and 95% settle time.
#[derive(Debug, Clone)]
pub struct SpringValue {
    current: f64,
    target: f64,
    velocity: f64,
    pub stiffness: f64,
    pub damping: f64,
    pub mass: f64,
    /// Scales rest thresholds (`0.01 * rest_scale`, `0.05 * rest_scale`).
    /// Use `~25.0` for pixel dimensions (~0.25px rest) and `1.0` for normalized opacity.
    pub rest_scale: f64,
    is_at_rest: bool,
    start: f64,
    inv_travel: f64,
    elapsed: f64,
    peak_overshoot: f64,
    peak_backtrack: f64,
    backtrack_ms: f64,
    settle_ms: f64,
}

impl SpringValue {
    pub fn new(initial: f64, stiffness: f64, damping: f64, mass: f64) -> Self {
        Self {
            current: initial,
            target: initial,
            velocity: 0.0,
            stiffness,
            damping,
            mass,
            rest_scale: 1.0,
            is_at_rest: true,
            start: initial,
            inv_travel: 0.0,
            elapsed: 0.0,
            peak_overshoot: 0.0,
            peak_backtrack: 0.0,
            backtrack_ms: 0.0,
            settle_ms: 0.0,
        }
    }

    pub fn with_preset(initial: f64, preset: SpringParams) -> Self {
        Self::new(initial, preset.stiffness, preset.damping, preset.mass)
    }

    pub fn with_rest_scale(mut self, rest_scale: f64) -> Self {
        self.rest_scale = rest_scale;
        self
    }

    pub fn configure(&mut self, preset: SpringParams) -> &mut Self {
        self.stiffness = preset.stiffness;
        self.damping = preset.damping;
        self.mass = preset.mass;
        self
    }

    pub fn current(&self) -> f64 {
        self.current
    }

    pub fn target(&self) -> f64 {
        self.target
    }

    pub fn velocity(&self) -> f64 {
        self.velocity
    }

    pub fn is_at_rest(&self) -> bool {
        self.is_at_rest
    }

    pub fn peak_overshoot(&self) -> f64 {
        self.peak_overshoot
    }

    pub fn peak_backtrack(&self) -> f64 {
        self.peak_backtrack
    }

    pub fn backtrack_ms(&self) -> f64 {
        self.backtrack_ms
    }

    pub fn settle_ms(&self) -> f64 {
        self.settle_ms
    }

    pub fn set_target(&mut self, target: f64, reduced_motion: bool) {
        if !target.is_finite() || (target - self.target).abs() < f64::EPSILON {
            return;
        }

        let travel = target - self.current;
        self.start = self.current;
        self.inv_travel = if travel.abs() > 1e-9 {
            1.0 / travel
        } else {
            0.0
        };
        self.elapsed = 0.0;
        self.peak_overshoot = 0.0;
        self.peak_backtrack = 0.0;
        self.backtrack_ms = 0.0;
        self.settle_ms = 0.0;

        if reduced_motion {
            self.velocity = 0.0;
        } else if self.velocity * travel < 0.0 {
            self.velocity *= REVERSAL_RETAIN;
        }

        self.target = target;
        self.is_at_rest = false;
    }

    pub fn snap_to(&mut self, value: f64) {
        if !value.is_finite() {
            return;
        }
        self.current = value;
        self.target = value;
        self.velocity = 0.0;
        self.start = value;
        self.inv_travel = 0.0;
        self.elapsed = 0.0;
        self.peak_overshoot = 0.0;
        self.peak_backtrack = 0.0;
        self.backtrack_ms = 0.0;
        self.settle_ms = 0.0;
        self.is_at_rest = true;
    }

    /// Applies an instantaneous velocity impulse bounded by energy conservation
    /// (`v^2 + k*dx^2/m <= v0^2`) so repeated triggers cannot amplify arbitrarily.
    pub fn impulse(&mut self, velocity: f64, reduced_motion: bool) {
        if reduced_motion || !velocity.is_finite() || velocity.abs() < f64::EPSILON {
            return;
        }

        let displacement = self.current - self.target;
        let mut max_speed = velocity.abs();
        if displacement * velocity > 0.0 {
            let remaining_sq =
                (velocity * velocity) - (self.stiffness * displacement * displacement / self.mass);
            if remaining_sq <= 0.0 {
                return;
            }
            max_speed = remaining_sq.sqrt();
        }

        let capped = max_speed.copysign(velocity);
        let needs_boost = if velocity > 0.0 {
            self.velocity < capped
        } else {
            self.velocity > capped
        };
        if !needs_boost {
            return;
        }

        self.velocity = capped;
        self.start = self.current;
        self.inv_travel = 0.0;
        self.elapsed = 0.0;
        self.peak_overshoot = 0.0;
        self.peak_backtrack = 0.0;
        self.backtrack_ms = 0.0;
        self.settle_ms = 0.0;
        self.is_at_rest = false;
    }

    /// Advances the spring simulation by `dt` seconds (clamped to `0.1s`).
    pub fn update(&mut self, dt: f64, reduced_motion: bool) {
        if self.is_at_rest || !dt.is_finite() || dt <= 0.0 {
            return;
        }

        let mut remaining = dt.min(MAX_DT);
        let mass = if self.mass > 0.0 && self.mass.is_finite() {
            self.mass
        } else {
            1.0
        };
        let rest_scale = if self.rest_scale.is_finite() {
            self.rest_scale.max(1e-6)
        } else {
            1.0
        };

        let effective_stiffness = if reduced_motion {
            REDUCED_MOTION_OMEGA * REDUCED_MOTION_OMEGA * mass
        } else if self.stiffness.is_finite() && self.stiffness >= 0.0 {
            self.stiffness
        } else {
            0.0
        };
        let effective_damping = if reduced_motion {
            2.0 * REDUCED_MOTION_DAMPING_RATIO * REDUCED_MOTION_OMEGA * mass
        } else if self.damping.is_finite() && self.damping >= 0.0 {
            self.damping
        } else {
            0.0
        };
        let max_sub_step = if reduced_motion {
            REDUCED_MOTION_MAX_SUB_STEP
        } else {
            MAX_SUB_STEP
        };

        while remaining > 0.0 {
            let step = remaining.min(max_sub_step);
            let displacement = self.current - self.target;
            let force = (-effective_stiffness * displacement) - (effective_damping * self.velocity);
            self.velocity += force / mass * step;
            self.current += self.velocity * step;
            remaining -= step;
            self.elapsed += step;

            let over = (self.current - self.target) * self.inv_travel;
            if over > self.peak_overshoot {
                self.peak_overshoot = over;
            }

            let back = (self.start - self.current) * self.inv_travel;
            if back > self.peak_backtrack {
                self.peak_backtrack = back;
                self.backtrack_ms = self.elapsed * 1000.0;
            }

            if self.settle_ms <= 0.0 && (self.current - self.start) * self.inv_travel >= 0.95 {
                self.settle_ms = self.elapsed * 1000.0;
            }
        }

        if (self.current - self.target).abs() < REST_DELTA * rest_scale
            && self.velocity.abs() < REST_SPEED * rest_scale
        {
            self.current = self.target;
            self.velocity = 0.0;
            self.is_at_rest = true;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn expand_width_leads_height_with_overshoot() {
        let mut width =
            SpringValue::with_preset(180.0, IslandSpringPreset::EXPAND_WIDTH).with_rest_scale(25.0);
        let mut height =
            SpringValue::with_preset(40.0, IslandSpringPreset::EXPAND_HEIGHT).with_rest_scale(25.0);

        width.set_target(420.0, false);
        height.set_target(140.0, false);

        for _ in 0..240 {
            width.update(1.0 / 120.0, false);
            height.update(1.0 / 120.0, false);
        }

        assert!(width.is_at_rest());
        assert!(height.is_at_rest());
        assert!(width.peak_overshoot() > 0.03, "expected width overshoot");
        assert!(
            width.settle_ms() < height.settle_ms(),
            "expected width ({:.1}ms) to lead height ({:.1}ms)",
            width.settle_ms(),
            height.settle_ms()
        );
    }

    #[test]
    fn reversal_interruption_attenuates_backtrack() {
        let mut spring = SpringValue::new(0.0, 220.0, 18.0, 1.0);
        spring.set_target(300.0, false);
        for _ in 0..7 {
            spring.update(1.0 / 120.0, false);
        }
        let vel_before = spring.velocity();
        assert!(vel_before > 100.0);

        spring.set_target(0.0, false);
        let vel_after = spring.velocity();
        assert!(
            (vel_after - vel_before * REVERSAL_RETAIN).abs() < 1e-6,
            "reversal should retain 30% velocity"
        );

        for _ in 0..20 {
            spring.update(1.0 / 120.0, false);
        }
        assert!(spring.peak_backtrack() < 0.15);
    }

    #[test]
    fn reduced_motion_settles_fast_without_overshoot() {
        let mut spring = SpringValue::with_preset(0.0, IslandSpringPreset::SPLIT_ENTER);
        spring.set_target(100.0, true);
        for _ in 0..10 {
            spring.update(1.0 / 60.0, true);
        }
        assert!(spring.is_at_rest());
        assert_eq!(spring.current(), 100.0);
        assert!(spring.peak_overshoot() < 0.001);
    }

    #[test]
    fn impulse_obeys_energy_conservation() {
        let mut spring = SpringValue::new(0.0, 200.0, 20.0, 1.0);
        spring.impulse(100.0, false);
        assert_eq!(spring.velocity(), 100.0);
        spring.update(0.01, false);
        // Repeating the same impulse in the same direction cannot exceed initial energy bound.
        spring.impulse(100.0, false);
        let energy = spring.velocity().powi(2) + spring.stiffness * spring.current().powi(2);
        assert!(energy <= 100.0_f64.powi(2) + 1.0);
    }
}
