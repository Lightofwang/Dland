//! Dynamic Island geometry constants, spring-driven animator, toolbar layout,
//! and exact G3 squircle hit-testing (shared between event loop and Direct2D renderer).

use crate::annotation::Rgba;
use crate::spring::{IslandSpringPreset, SpringValue};
use crate::squircle::{self, RectF64};

// ===== Geometry constants (DIP) matching Shima's IslandWindow & IslandToolbar =====
pub const DOT_WIDTH: f64 = 68.0;
pub const DOT_HEIGHT: f64 = 8.0;
pub const DOT_RADIUS: f64 = 4.0;

pub const PILL_HEIGHT: f64 = 40.0;
pub const PILL_RADIUS: f64 = 20.0;
pub const PILL_HEIGHT_TWO_LINE: f64 = 54.0;
pub const PILL_RADIUS_TWO_LINE: f64 = 27.0;

pub const EXPANDED_HEIGHT: f64 = 140.0;
pub const EXPANDED_HEIGHT_SYSTEM_MONITOR: f64 = 176.0;
pub const EXPANDED_HEIGHT_AGY: f64 = 186.0;
pub const EXPANDED_MAX_HEIGHT: f64 = 240.0;
pub const EXPANDED_RADIUS: f64 = 26.0;
pub const PEEK_SCALE: f64 = 1.06;

pub const PILL_MIN_WIDTH: f64 = 190.0;
pub const PILL_MAX_WIDTH: f64 = 480.0;
pub const EXPANDED_MIN_WIDTH: f64 = 380.0;
pub const EXPANDED_MAX_WIDTH: f64 = 560.0;

pub const WINDOW_WIDTH_BASE: f64 = 880.0;
pub const WINDOW_HEIGHT_IDLE: f64 = 168.0;
pub const WINDOW_HEIGHT_TOOLBAR: f64 = 248.0;
pub const TOP_MARGIN_DIP: f64 = 8.0;

pub const SPLIT_CIRCLE_SIZE: f64 = 32.0;
pub const SPLIT_GAP: f64 = 10.0;

pub const TOOLBAR_BUTTON_SIZE: f64 = 40.0;
pub const TOOLBAR_GAP: f64 = 6.0;
pub const TOOLBAR_PAD: f64 = 5.0;
pub const TOOLBAR_BUTTON_RADIUS: f64 = 12.0;
pub const TOOLBAR_SHELL_RADIUS: f64 = TOOLBAR_BUTTON_RADIUS + TOOLBAR_PAD; // 17.0 concentric
pub const TOOLBAR_OFFSET_Y: f64 = 8.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IslandVisualState {
    Dot,
    Pill,
    Expanded,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum IslandHitRegion {
    Outside,
    Body,
    DotSensor,
    SplitCircle,
    ToolbarButton(usize),
    HoverBridge,
}

#[derive(Debug, Clone, PartialEq)]
pub struct ToolbarLayout {
    pub shell_rect: RectF64,
    pub button_rects: Vec<RectF64>,
}

/// Coordinates all staggered spring animations and hit-testing in window-local DIP space.
#[derive(Debug, Clone)]
pub struct IslandAnimator {
    visual_state: IslandVisualState,
    hovering: bool,
    split_active: bool,
    toolbar_open: bool,
    drop_hover: bool,
    expanded_height_dip: f64,
    pub width: SpringValue,
    pub height: SpringValue,
    pub radius: SpringValue,
    pub hover_scale: SpringValue,
    pub split_scale: SpringValue,
    pub content_opacity: SpringValue,
    pub toolbar_scale: SpringValue,
    pub toolbar_opacity: SpringValue,
    pub drop_hover_glow: SpringValue,
    pub absorption_pulse: f64,
    pub absorption_color: Rgba,
}

impl Default for IslandAnimator {
    fn default() -> Self {
        Self::new(IslandVisualState::Pill, PILL_MIN_WIDTH)
    }
}

impl IslandAnimator {
    pub fn new(initial_state: IslandVisualState, initial_width: f64) -> Self {
        let (w, h, r) = match initial_state {
            IslandVisualState::Dot => (DOT_WIDTH, DOT_HEIGHT, DOT_RADIUS),
            IslandVisualState::Pill => (
                initial_width.clamp(PILL_MIN_WIDTH, PILL_MAX_WIDTH),
                PILL_HEIGHT,
                PILL_RADIUS,
            ),
            IslandVisualState::Expanded => (
                initial_width.clamp(EXPANDED_MIN_WIDTH, EXPANDED_MAX_WIDTH),
                EXPANDED_HEIGHT,
                EXPANDED_RADIUS,
            ),
        };

        Self {
            visual_state: initial_state,
            hovering: false,
            split_active: false,
            toolbar_open: false,
            drop_hover: false,
            expanded_height_dip: EXPANDED_HEIGHT,
            width: SpringValue::with_preset(w, IslandSpringPreset::DOT_TO_PILL_WIDTH)
                .with_rest_scale(25.0),
            height: SpringValue::with_preset(h, IslandSpringPreset::DOT_TO_PILL_HEIGHT)
                .with_rest_scale(25.0),
            radius: SpringValue::with_preset(r, IslandSpringPreset::DOT_TO_PILL_HEIGHT)
                .with_rest_scale(25.0),
            hover_scale: SpringValue::with_preset(1.0, IslandSpringPreset::SPLIT_ENTER)
                .with_rest_scale(0.5),
            split_scale: SpringValue::with_preset(0.0, IslandSpringPreset::SPLIT_ENTER)
                .with_rest_scale(0.5),
            content_opacity: SpringValue::with_preset(
                if initial_state == IslandVisualState::Dot {
                    0.0
                } else {
                    1.0
                },
                IslandSpringPreset::OPACITY,
            )
            .with_rest_scale(1.0),
            toolbar_scale: SpringValue::with_preset(0.86, IslandSpringPreset::SPLIT_ENTER)
                .with_rest_scale(0.5),
            toolbar_opacity: SpringValue::with_preset(0.0, IslandSpringPreset::OPACITY)
                .with_rest_scale(1.0),
            drop_hover_glow: SpringValue::with_preset(0.0, IslandSpringPreset::OPACITY)
                .with_rest_scale(1.0),
            absorption_pulse: 0.0,
            absorption_color: Rgba::rgb(0x10, 0xAE, 0xFF),
        }
    }

    pub fn visual_state(&self) -> IslandVisualState {
        self.visual_state
    }

    pub fn is_hovering(&self) -> bool {
        self.hovering
    }

    pub fn is_split_active(&self) -> bool {
        self.split_active
    }

    pub fn is_toolbar_open(&self) -> bool {
        self.toolbar_open
    }

    pub fn is_drop_hover(&self) -> bool {
        self.drop_hover
    }

    pub fn expanded_height_dip(&self) -> f64 {
        self.expanded_height_dip
    }

    /// Sets the target expanded body height for the active panel (e.g. `EXPANDED_HEIGHT_AGY`
    /// for the rich AGY telemetry panel, or `EXPANDED_HEIGHT` for standard panels).
    pub fn set_expanded_height(&mut self, height_dip: f64, reduced_motion: bool) {
        let clamped = if height_dip.is_finite() {
            height_dip.clamp(EXPANDED_HEIGHT, EXPANDED_MAX_HEIGHT)
        } else {
            EXPANDED_HEIGHT
        };
        if (self.expanded_height_dip - clamped).abs() < 1e-6 {
            return;
        }
        self.expanded_height_dip = clamped;
        if self.visual_state == IslandVisualState::Expanded {
            self.height
                .configure(IslandSpringPreset::EXPAND_HEIGHT)
                .set_target(clamped, reduced_motion);
        }
    }

    /// Lights up the drop-zone aura while files are dragged over the Dynamic Island.
    pub fn set_drop_hover(&mut self, active: bool, reduced_motion: bool) {
        self.drop_hover = active;
        self.drop_hover_glow
            .set_target(if active { 1.0 } else { 0.0 }, reduced_motion);
    }

    /// Triggers an elastic physical "gulp" impulse and luminous rim absorption glow
    /// when a screenshot, copied text card, or dropped file lands inside the island.
    pub fn trigger_absorption(&mut self, color: Rgba, reduced_motion: bool) {
        self.absorption_color = color;
        self.absorption_pulse = 1.0;
        if !reduced_motion {
            self.width.impulse(290.0, false);
            self.height.impulse(185.0, false);
        }
    }

    /// Normalized instantaneous morph velocity in `0.0..=1.0` for liquid-glass rim sheen.
    pub fn morph_velocity_energy(&self) -> f64 {
        let speed = self.width.velocity().hypot(self.height.velocity());
        (speed / 900.0).clamp(0.0, 1.0)
    }

    pub fn set_visual_state(
        &mut self,
        next: IslandVisualState,
        content_w_dip: f64,
        two_line: bool,
        reduced_motion: bool,
    ) {
        let prev = self.visual_state;
        self.visual_state = next;

        let (tw, th, tr, topacity) = match next {
            IslandVisualState::Dot => (DOT_WIDTH, DOT_HEIGHT, DOT_RADIUS, 0.0),
            IslandVisualState::Pill => {
                let h = if two_line {
                    PILL_HEIGHT_TWO_LINE
                } else {
                    PILL_HEIGHT
                };
                let r = if two_line {
                    PILL_RADIUS_TWO_LINE
                } else {
                    PILL_RADIUS
                };
                (
                    content_w_dip.clamp(PILL_MIN_WIDTH, PILL_MAX_WIDTH),
                    h,
                    r,
                    1.0,
                )
            }
            IslandVisualState::Expanded => (
                content_w_dip.clamp(EXPANDED_MIN_WIDTH, EXPANDED_MAX_WIDTH),
                self.expanded_height_dip,
                EXPANDED_RADIUS,
                1.0,
            ),
        };

        let (wp, hp) = match (prev, next) {
            (IslandVisualState::Dot, IslandVisualState::Pill)
            | (IslandVisualState::Dot, IslandVisualState::Expanded) => (
                IslandSpringPreset::DOT_TO_PILL_WIDTH,
                IslandSpringPreset::DOT_TO_PILL_HEIGHT,
            ),
            (_, IslandVisualState::Expanded) => (
                IslandSpringPreset::EXPAND_WIDTH,
                IslandSpringPreset::EXPAND_HEIGHT,
            ),
            (IslandVisualState::Expanded, _) => (
                IslandSpringPreset::COLLAPSE_WIDTH,
                IslandSpringPreset::COLLAPSE_HEIGHT,
            ),
            _ => (
                IslandSpringPreset::DOT_TO_PILL_WIDTH,
                IslandSpringPreset::DOT_TO_PILL_HEIGHT,
            ),
        };

        self.width.configure(wp).set_target(tw, reduced_motion);
        self.height.configure(hp).set_target(th, reduced_motion);
        self.radius.configure(hp).set_target(tr, reduced_motion);
        self.content_opacity.set_target(topacity, reduced_motion);

        // Hover breathe only applies to Pill state.
        let target_hover = if self.hovering && next == IslandVisualState::Pill {
            PEEK_SCALE
        } else {
            1.0
        };
        self.hover_scale.set_target(target_hover, reduced_motion);

        // Automatically open the module toolbar whenever the island expands, and close it
        // cleanly when collapsing back to Pill / Dot (while preserving manual Pill right-click toggles).
        if next == IslandVisualState::Expanded {
            if !self.toolbar_open {
                self.set_toolbar_open(true, reduced_motion);
            }
        } else if prev == IslandVisualState::Expanded && self.toolbar_open {
            self.set_toolbar_open(false, reduced_motion);
        }
    }

    pub fn set_hovering(&mut self, hovering: bool, reduced_motion: bool) {
        self.hovering = hovering;
        let target = if hovering && self.visual_state == IslandVisualState::Pill {
            PEEK_SCALE
        } else {
            1.0
        };
        self.hover_scale.set_target(target, reduced_motion);
    }

    pub fn set_split_active(&mut self, active: bool, reduced_motion: bool) {
        self.split_active = active;
        let preset = if active {
            IslandSpringPreset::SPLIT_ENTER
        } else {
            IslandSpringPreset::SPLIT_EXIT
        };
        self.split_scale
            .configure(preset)
            .set_target(if active { 1.0 } else { 0.0 }, reduced_motion);
    }

    pub fn set_toolbar_open(&mut self, open: bool, reduced_motion: bool) {
        self.toolbar_open = open;
        let preset = if open {
            IslandSpringPreset::SPLIT_ENTER
        } else {
            IslandSpringPreset::SPLIT_EXIT
        };
        self.toolbar_scale
            .configure(preset)
            .set_target(if open { 1.0 } else { 0.86 }, reduced_motion);
        self.toolbar_opacity
            .set_target(if open { 1.0 } else { 0.0 }, reduced_motion);
    }

    /// Advances all active springs by `dt` seconds.
    /// Returns `true` when another frame should be scheduled; `false` when fully idle (~0% CPU).
    pub fn tick(&mut self, dt: f64, reduced_motion: bool) -> bool {
        self.width.update(dt, reduced_motion);
        self.height.update(dt, reduced_motion);
        self.radius.update(dt, reduced_motion);
        self.hover_scale.update(dt, reduced_motion);
        self.split_scale.update(dt, reduced_motion);
        self.content_opacity.update(dt, reduced_motion);
        self.toolbar_scale.update(dt, reduced_motion);
        self.toolbar_opacity.update(dt, reduced_motion);
        self.drop_hover_glow.update(dt, reduced_motion);
        if self.absorption_pulse > 0.0 && dt.is_finite() && dt > 0.0 {
            let decay_rate = if reduced_motion { 7.5 } else { 2.35 };
            self.absorption_pulse = (self.absorption_pulse - dt.min(0.1) * decay_rate).max(0.0);
            if self.absorption_pulse < 0.005 {
                self.absorption_pulse = 0.0;
            }
        }
        self.is_animating()
    }

    pub fn is_animating(&self) -> bool {
        !self.width.is_at_rest()
            || !self.height.is_at_rest()
            || !self.radius.is_at_rest()
            || !self.hover_scale.is_at_rest()
            || !self.split_scale.is_at_rest()
            || !self.content_opacity.is_at_rest()
            || !self.toolbar_scale.is_at_rest()
            || !self.toolbar_opacity.is_at_rest()
            || !self.drop_hover_glow.is_at_rest()
            || self.absorption_pulse > 0.0
    }

    /// Dynamically expands overlay surface height for the toolbar and any taller expanded panel.
    pub fn window_height_dip(&self) -> f64 {
        let extra_h = (self.height.target().max(self.height.current()) - EXPANDED_HEIGHT).max(0.0);
        let base = if self.toolbar_open || self.toolbar_opacity.current() > 0.01 {
            WINDOW_HEIGHT_TOOLBAR
        } else {
            WINDOW_HEIGHT_IDLE
        };
        base + extra_h.ceil()
    }

    /// Current animated G3 capsule/card rectangle centered inside `WINDOW_WIDTH_BASE`.
    pub fn body_rect(&self) -> RectF64 {
        let scale = self.hover_scale.current().max(0.5);
        let w = self.width.current().max(1.0) * scale;
        let h = self.height.current().max(1.0) * scale;
        let x = (WINDOW_WIDTH_BASE - w) * 0.5;
        RectF64::from_xywh(x, TOP_MARGIN_DIP, w, h)
    }

    pub fn corner_radius(&self) -> f64 {
        let scale = self.hover_scale.current().max(0.5);
        self.radius.current().max(0.0) * scale
    }

    /// Continuous normalized expansion progress in `0.0..=1.0` (`0.0` at Pill height, `1.0` at
    /// Expanded height), used to crossfade and gently scale content without abrupt frame-0 pops.
    pub fn expand_progress(&self) -> f64 {
        let span = (EXPANDED_HEIGHT - PILL_HEIGHT).max(1.0);
        ((self.height.current() - PILL_HEIGHT) / span).clamp(0.0, 1.0)
    }

    /// Optional right-hand Split transient circle rectangle when visible (Pill state only).
    pub fn split_circle_rect(&self) -> Option<RectF64> {
        if self.visual_state != IslandVisualState::Pill {
            return None;
        }
        let s = self.split_scale.current();
        if s <= 0.01 {
            return None;
        }
        let body = self.body_rect();
        let size = SPLIT_CIRCLE_SIZE * s.max(0.0);
        let cx = body.right + SPLIT_GAP + SPLIT_CIRCLE_SIZE * 0.5;
        let cy = body.center_y();
        Some(RectF64::from_xywh(
            cx - size * 0.5,
            cy - size * 0.5,
            size,
            size,
        ))
    }

    /// Computes toolbar shell and button rects anchored right underneath `body_rect()`.
    pub fn toolbar_layout(&self, button_count: usize) -> Option<ToolbarLayout> {
        if button_count == 0 || (!self.toolbar_open && self.toolbar_opacity.current() <= 0.01) {
            return None;
        }
        let count = button_count as f64;
        let shell_w = TOOLBAR_PAD * 2.0 + count * TOOLBAR_BUTTON_SIZE + (count - 1.0) * TOOLBAR_GAP;
        let shell_h = TOOLBAR_PAD * 2.0 + TOOLBAR_BUTTON_SIZE;
        let body = self.body_rect();
        let shell_x = (WINDOW_WIDTH_BASE - shell_w) * 0.5;
        let shell_y = body.bottom + TOOLBAR_OFFSET_Y;

        let mut button_rects = Vec::with_capacity(button_count);
        for i in 0..button_count {
            let bx = shell_x + TOOLBAR_PAD + i as f64 * (TOOLBAR_BUTTON_SIZE + TOOLBAR_GAP);
            let by = shell_y + TOOLBAR_PAD;
            button_rects.push(RectF64::from_xywh(
                bx,
                by,
                TOOLBAR_BUTTON_SIZE,
                TOOLBAR_BUTTON_SIZE,
            ));
        }

        Some(ToolbarLayout {
            shell_rect: RectF64::from_xywh(shell_x, shell_y, shell_w, shell_h),
            button_rects,
        })
    }

    /// Invisible bridge filling the vertical gap between `body_rect()` and the open toolbar shell.
    pub fn toolbar_bridge_rect(&self, button_count: usize) -> Option<RectF64> {
        let tb = self.toolbar_layout(button_count)?;
        let body = self.body_rect();
        let left = body.left.min(tb.shell_rect.left);
        let right = body.right.max(tb.shell_rect.right);
        let top = (body.bottom - 1.0).min(tb.shell_rect.top);
        let bottom = tb.shell_rect.top + 1.0;
        if bottom <= top {
            None
        } else {
            Some(RectF64 {
                left,
                top,
                right,
                bottom,
            })
        }
    }

    /// Invisible bridge filling the horizontal gap between `body_rect()` and the Split circle.
    pub fn split_bridge_rect(&self) -> Option<RectF64> {
        let split = self.split_circle_rect()?;
        let body = self.body_rect();
        let left = (body.right - 1.0).min(split.left);
        let right = split.left + 1.0;
        if right <= left {
            None
        } else {
            Some(RectF64 {
                left,
                top: split.top,
                right,
                bottom: split.bottom,
            })
        }
    }

    /// Exact hit-test in window-local DIP space driving `WM_NCHITTEST` and `SetWindowRgn`.
    pub fn hit_test(&self, x_dip: f64, y_dip: f64, button_count: usize) -> IslandHitRegion {
        if let Some(tb) = self.toolbar_layout(button_count) {
            for (idx, rect) in tb.button_rects.iter().enumerate() {
                if squircle::contains_point(*rect, TOOLBAR_BUTTON_RADIUS, x_dip, y_dip) {
                    return IslandHitRegion::ToolbarButton(idx);
                }
            }
            if squircle::contains_point(tb.shell_rect, TOOLBAR_SHELL_RADIUS, x_dip, y_dip) {
                return IslandHitRegion::Body;
            }
        }

        if let Some(split) = self.split_circle_rect()
            && squircle::contains_point(split, split.width() * 0.5, x_dip, y_dip)
        {
            return IslandHitRegion::SplitCircle;
        }

        let body = self.body_rect();
        if self.visual_state == IslandVisualState::Dot {
            let sensor = squircle::dot_sensor_rect(body);
            if sensor.contains(x_dip, y_dip) {
                return IslandHitRegion::DotSensor;
            }
            return IslandHitRegion::Outside;
        }

        if squircle::contains_point(body, self.corner_radius(), x_dip, y_dip) {
            return IslandHitRegion::Body;
        }

        if self
            .toolbar_bridge_rect(button_count)
            .is_some_and(|r| r.contains(x_dip, y_dip))
            || self
                .split_bridge_rect()
                .is_some_and(|r| r.contains(x_dip, y_dip))
        {
            return IslandHitRegion::HoverBridge;
        }

        IslandHitRegion::Outside
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn morphs_dot_pill_expanded_and_settles_to_idle() {
        let mut anim = IslandAnimator::new(IslandVisualState::Dot, DOT_WIDTH);
        assert!(!anim.is_animating());

        anim.set_visual_state(IslandVisualState::Pill, 220.0, false, false);
        assert!(anim.is_animating());
        for _ in 0..240 {
            anim.tick(1.0 / 120.0, false);
        }
        assert!(!anim.is_animating());
        assert!((anim.body_rect().width() - 220.0).abs() < 0.5);

        anim.set_visual_state(IslandVisualState::Expanded, 420.0, false, false);
        for _ in 0..240 {
            anim.tick(1.0 / 120.0, false);
        }
        assert!(!anim.is_animating());
        assert!((anim.body_rect().height() - EXPANDED_HEIGHT).abs() < 0.5);
    }

    #[test]
    fn hit_test_passes_through_corners_and_covers_dot_sensor() {
        let anim = IslandAnimator::new(IslandVisualState::Pill, 220.0);
        let body = anim.body_rect();
        assert_eq!(
            anim.hit_test(body.center_x(), body.center_y(), 0),
            IslandHitRegion::Body
        );
        // Transparent outer corner of bounding box must pass through.
        assert_eq!(
            anim.hit_test(body.left + 0.5, body.top + 0.5, 0),
            IslandHitRegion::Outside
        );

        let dot_anim = IslandAnimator::new(IslandVisualState::Dot, DOT_WIDTH);
        let dot_body = dot_anim.body_rect();
        assert_eq!(
            dot_anim.hit_test(dot_body.center_x() + 60.0, dot_body.center_y(), 0),
            IslandHitRegion::DotSensor
        );
        assert_eq!(dot_anim.hit_test(10.0, 10.0, 0), IslandHitRegion::Outside);
    }

    #[test]
    fn toolbar_dynamically_expands_window_height_and_hits_buttons() {
        let mut anim = IslandAnimator::new(IslandVisualState::Pill, 220.0);
        assert_eq!(anim.window_height_dip(), WINDOW_HEIGHT_IDLE);

        anim.set_toolbar_open(true, false);
        assert_eq!(anim.window_height_dip(), WINDOW_HEIGHT_TOOLBAR);
        for _ in 0..120 {
            anim.tick(1.0 / 120.0, false);
        }
        let layout = anim.toolbar_layout(4).unwrap();
        assert_eq!(layout.button_rects.len(), 4);
        let b2 = layout.button_rects[2];
        assert_eq!(
            anim.hit_test(b2.center_x(), b2.center_y(), 4),
            IslandHitRegion::ToolbarButton(2)
        );
        // Gap between body bottom and toolbar shell must hit HoverBridge, not Outside.
        let body = anim.body_rect();
        assert_eq!(
            anim.hit_test(
                body.center_x(),
                (body.bottom + layout.shell_rect.top) * 0.5,
                4
            ),
            IslandHitRegion::HoverBridge
        );
        anim.set_toolbar_open(false, false);
        assert!((anim.toolbar_scale.target() - 0.86).abs() < 1e-9);

        // Expanding automatically opens the toolbar; collapsing from Expanded closes it.
        anim.set_visual_state(IslandVisualState::Expanded, 420.0, false, false);
        assert!(anim.is_toolbar_open());
        assert_eq!(anim.window_height_dip(), WINDOW_HEIGHT_TOOLBAR);
        anim.set_visual_state(IslandVisualState::Pill, 220.0, false, false);
        assert!(!anim.is_toolbar_open());
    }

    #[test]
    fn split_bridge_keeps_hover_across_gap() {
        let mut anim = IslandAnimator::new(IslandVisualState::Pill, 220.0);
        anim.set_split_active(true, false);
        for _ in 0..120 {
            anim.tick(1.0 / 120.0, false);
        }
        let body = anim.body_rect();
        let split = anim.split_circle_rect().unwrap();
        let gap_x = (body.right + split.left) * 0.5;
        assert_eq!(
            anim.hit_test(gap_x, split.center_y(), 0),
            IslandHitRegion::HoverBridge
        );
    }

    #[test]
    fn absorption_pulse_gulps_and_decays_to_idle() {
        let mut anim = IslandAnimator::new(IslandVisualState::Pill, 220.0);
        assert!(!anim.is_animating());

        anim.trigger_absorption(Rgba::rgb(0x10, 0xE8, 0x8A), false);
        assert!(anim.is_animating());
        assert!((anim.absorption_pulse - 1.0).abs() < 1e-6);
        assert!(anim.morph_velocity_energy() > 0.2);

        for _ in 0..120 {
            anim.tick(1.0 / 120.0, false);
        }
        assert!(!anim.is_animating());
        assert_eq!(anim.absorption_pulse, 0.0);
    }

    #[test]
    fn per_panel_expanded_height_grows_body_and_window_surface() {
        let mut anim = IslandAnimator::new(IslandVisualState::Pill, 220.0);
        assert_eq!(anim.expanded_height_dip(), EXPANDED_HEIGHT);
        assert_eq!(anim.window_height_dip(), WINDOW_HEIGHT_IDLE);

        anim.set_expanded_height(EXPANDED_HEIGHT_AGY, false);
        anim.set_visual_state(IslandVisualState::Expanded, 420.0, false, false);
        let expected_extra = (EXPANDED_HEIGHT_AGY - EXPANDED_HEIGHT).ceil();
        assert_eq!(
            anim.window_height_dip(),
            WINDOW_HEIGHT_TOOLBAR + expected_extra
        );

        for _ in 0..240 {
            anim.tick(1.0 / 120.0, false);
        }
        assert!(!anim.is_animating());
        assert!((anim.body_rect().height() - EXPANDED_HEIGHT_AGY).abs() < 0.5);
        let tb = anim.toolbar_layout(5).unwrap();
        assert!(tb.shell_rect.bottom < anim.window_height_dip());

        // Switching back to a standard panel shrinks height back to EXPANDED_HEIGHT.
        anim.set_expanded_height(EXPANDED_HEIGHT, true);
        for _ in 0..120 {
            anim.tick(1.0 / 120.0, true);
        }
        assert!(!anim.is_animating());
        assert!((anim.body_rect().height() - EXPANDED_HEIGHT).abs() < 0.5);
        assert_eq!(anim.window_height_dip(), WINDOW_HEIGHT_TOOLBAR);
    }

    #[test]
    fn drop_hover_toggles_glow_and_settles_under_reduced_motion() {
        let mut anim = IslandAnimator::default();
        assert_eq!(anim.visual_state(), IslandVisualState::Pill);
        assert!(!anim.is_drop_hover());
        assert!(!anim.is_animating());

        anim.set_drop_hover(true, false);
        assert!(anim.is_drop_hover());
        assert!((anim.drop_hover_glow.target() - 1.0).abs() < 1e-6);
        assert!(anim.is_animating());

        for _ in 0..180 {
            anim.tick(1.0 / 120.0, false);
        }
        assert!(!anim.is_animating());
        assert!((anim.drop_hover_glow.current() - 1.0).abs() < 1e-3);

        anim.set_drop_hover(false, true);
        assert!(!anim.is_drop_hover());
        assert!((anim.drop_hover_glow.target() - 0.0).abs() < 1e-6);
        for _ in 0..15 {
            anim.tick(1.0 / 60.0, true);
        }
        assert!(!anim.is_animating());
        assert!(anim.drop_hover_glow.current().abs() < 1e-3);
    }

    #[test]
    fn hovering_applies_peek_scale_only_in_pill_and_updates_across_state_transitions() {
        let mut anim = IslandAnimator::new(IslandVisualState::Pill, 240.0);
        assert!(!anim.is_hovering());

        // Hovering in Pill applies PEEK_SCALE.
        anim.set_hovering(true, false);
        assert!(anim.is_hovering());
        assert!((anim.hover_scale.target() - PEEK_SCALE).abs() < 1e-6);
        for _ in 0..180 {
            anim.tick(1.0 / 120.0, false);
        }
        assert!((anim.body_rect().width() - 240.0 * PEEK_SCALE).abs() < 0.5);
        assert!((anim.corner_radius() - PILL_RADIUS * PEEK_SCALE).abs() < 0.5);

        // Transitioning to Expanded while still hovering resets hover_scale target to 1.0.
        anim.set_visual_state(IslandVisualState::Expanded, 420.0, false, false);
        assert!(anim.is_hovering());
        assert!((anim.hover_scale.target() - 1.0).abs() < 1e-6);

        // Calling set_hovering(true) in Expanded keeps hover_scale target at 1.0.
        anim.set_hovering(true, false);
        assert!((anim.hover_scale.target() - 1.0).abs() < 1e-6);

        // Transitioning back to Pill while hovering re-engages PEEK_SCALE.
        anim.set_visual_state(IslandVisualState::Pill, 240.0, false, false);
        assert!((anim.hover_scale.target() - PEEK_SCALE).abs() < 1e-6);

        // Transitioning to Dot resets hover_scale target to 1.0.
        anim.set_visual_state(IslandVisualState::Dot, DOT_WIDTH, false, false);
        assert!((anim.hover_scale.target() - 1.0).abs() < 1e-6);

        // Calling set_hovering(true) in Dot does not engage PEEK_SCALE.
        anim.set_hovering(true, false);
        assert!((anim.hover_scale.target() - 1.0).abs() < 1e-6);

        // Leaving hover resets hovering flag and keeps hover_scale target at 1.0.
        anim.set_hovering(false, false);
        assert!(!anim.is_hovering());
        assert!((anim.hover_scale.target() - 1.0).abs() < 1e-6);
    }

    #[test]
    fn visual_state_covers_dot_two_line_pill_and_expanded_height_guards() {
        let mut anim = IslandAnimator::new(IslandVisualState::Expanded, 999.0);
        assert_eq!(anim.visual_state(), IslandVisualState::Expanded);
        assert!((anim.width.current() - EXPANDED_MAX_WIDTH).abs() < 1e-6);

        // Switch to two-line Pill and verify height/radius targets and width clamping.
        anim.set_visual_state(IslandVisualState::Pill, 50.0, true, true);
        assert_eq!(anim.visual_state(), IslandVisualState::Pill);
        assert!((anim.width.target() - PILL_MIN_WIDTH).abs() < 1e-6);
        assert!((anim.height.target() - PILL_HEIGHT_TWO_LINE).abs() < 1e-6);
        assert!((anim.radius.target() - PILL_RADIUS_TWO_LINE).abs() < 1e-6);
        assert!((anim.content_opacity.target() - 1.0).abs() < 1e-6);

        // Pill -> Pill transition updates back to single-line Pill.
        anim.set_visual_state(IslandVisualState::Pill, 300.0, false, true);
        assert!((anim.width.target() - 300.0).abs() < 1e-6);
        assert!((anim.height.target() - PILL_HEIGHT).abs() < 1e-6);
        assert!((anim.radius.target() - PILL_RADIUS).abs() < 1e-6);

        // Switch back to Dot.
        anim.set_visual_state(IslandVisualState::Dot, 0.0, false, true);
        assert_eq!(anim.visual_state(), IslandVisualState::Dot);
        assert!((anim.width.target() - DOT_WIDTH).abs() < 1e-6);
        assert!((anim.height.target() - DOT_HEIGHT).abs() < 1e-6);
        assert!((anim.radius.target() - DOT_RADIUS).abs() < 1e-6);
        assert!((anim.content_opacity.target() - 0.0).abs() < 1e-6);

        // Non-finite expanded height falls back to EXPANDED_HEIGHT; out-of-range clamps.
        anim.set_expanded_height(500.0, true);
        assert!((anim.expanded_height_dip() - EXPANDED_MAX_HEIGHT).abs() < 1e-6);
        anim.set_expanded_height(f64::NAN, true);
        assert!((anim.expanded_height_dip() - EXPANDED_HEIGHT).abs() < 1e-6);
        // Same value is a no-op.
        anim.set_expanded_height(EXPANDED_HEIGHT, true);
        assert!((anim.expanded_height_dip() - EXPANDED_HEIGHT).abs() < 1e-6);
    }

    #[test]
    fn expand_progress_clamps_across_dot_pill_intermediate_and_expanded() {
        let mut anim = IslandAnimator::new(IslandVisualState::Dot, DOT_WIDTH);
        // Dot height (8.0) < PILL_HEIGHT (40.0) clamps to 0.0.
        assert!((anim.expand_progress() - 0.0).abs() < 1e-6);

        let mut pill = IslandAnimator::new(IslandVisualState::Pill, 220.0);
        assert!((pill.expand_progress() - 0.0).abs() < 1e-6);

        // Mid-transition from Pill to Expanded produces 0.0 < progress < 1.0.
        pill.set_visual_state(IslandVisualState::Expanded, 420.0, false, false);
        for _ in 0..8 {
            pill.tick(1.0 / 120.0, false);
        }
        let mid = pill.expand_progress();
        assert!(
            mid > 0.0 && mid < 1.0,
            "expected intermediate progress, got {mid}"
        );

        // Settled Expanded (and taller AGY height) clamps to 1.0.
        pill.set_expanded_height(EXPANDED_HEIGHT_AGY, false);
        for _ in 0..240 {
            pill.tick(1.0 / 120.0, false);
        }
        assert!((pill.expand_progress() - 1.0).abs() < 1e-6);

        // Explicit snap check at exact midpoint height.
        anim.height.snap_to((PILL_HEIGHT + EXPANDED_HEIGHT) * 0.5);
        assert!((anim.expand_progress() - 0.5).abs() < 1e-6);
    }

    #[test]
    fn reduced_motion_absorption_skips_impulse_and_decays_faster() {
        let mut anim = IslandAnimator::new(IslandVisualState::Pill, 220.0);
        let color = Rgba::rgb(0xFF, 0x88, 0x22);

        anim.trigger_absorption(color, true);
        assert_eq!(anim.absorption_color, color);
        assert!((anim.absorption_pulse - 1.0).abs() < 1e-6);
        assert!((anim.width.velocity() - 0.0).abs() < 1e-6);
        assert!((anim.height.velocity() - 0.0).abs() < 1e-6);
        assert!((anim.morph_velocity_energy() - 0.0).abs() < 1e-6);
        assert!(anim.is_animating());

        // Non-positive and non-finite dt do not decay absorption_pulse.
        assert!(anim.tick(0.0, true));
        assert!(anim.tick(-0.01, true));
        assert!(anim.tick(f64::NAN, true));
        assert!((anim.absorption_pulse - 1.0).abs() < 1e-6);

        // Reduced-motion decay rate is 7.5/s (vs 2.35/s normal), so 0.1s drops by 0.75.
        assert!(anim.tick(0.1, true));
        assert!((anim.absorption_pulse - 0.25).abs() < 1e-6);

        // Another 0.05s clears pulse to 0.0 and returns to idle.
        assert!(!anim.tick(0.05, true));
        assert_eq!(anim.absorption_pulse, 0.0);
        assert!(!anim.is_animating());
    }

    #[test]
    fn split_circle_and_toolbar_shell_hit_testing() {
        let mut anim = IslandAnimator::new(IslandVisualState::Pill, 220.0);
        assert!(!anim.is_split_active());
        assert!(anim.split_circle_rect().is_none());

        anim.set_split_active(true, true);
        assert!(anim.is_split_active());
        for _ in 0..15 {
            anim.tick(1.0 / 60.0, true);
        }
        let split = anim.split_circle_rect().unwrap();
        assert_eq!(
            anim.hit_test(split.center_x(), split.center_y(), 0),
            IslandHitRegion::SplitCircle
        );

        // Turning off split exits cleanly.
        anim.set_split_active(false, true);
        assert!(!anim.is_split_active());
        for _ in 0..15 {
            anim.tick(1.0 / 60.0, true);
        }
        assert!(anim.split_circle_rect().is_none());

        // In Expanded state, split_circle_rect is always None even if split_active is true.
        anim.set_split_active(true, true);
        anim.set_visual_state(IslandVisualState::Expanded, 420.0, false, true);
        for _ in 0..15 {
            anim.tick(1.0 / 60.0, true);
        }
        assert!(anim.split_circle_rect().is_none());

        // Point inside toolbar shell padding/gap (not inside a button) hits Body.
        let layout = anim.toolbar_layout(2).unwrap();
        let gap_x = (layout.button_rects[0].right + layout.button_rects[1].left) * 0.5;
        assert_eq!(
            anim.hit_test(gap_x, layout.shell_rect.center_y(), 2),
            IslandHitRegion::Body
        );
    }

    #[test]
    fn toolbar_window_height_leaves_tooltip_headroom_and_preserves_click_through() {
        assert_eq!(WINDOW_HEIGHT_TOOLBAR, 248.0);
        // Check default (140), System Monitor (176), AGY (186), and Power 3-row BT (238) heights.
        for expanded_h in [
            EXPANDED_HEIGHT,
            EXPANDED_HEIGHT_SYSTEM_MONITOR,
            EXPANDED_HEIGHT_AGY,
            238.0,
        ] {
            let mut anim = IslandAnimator::new(IslandVisualState::Pill, 220.0);
            anim.set_expanded_height(expanded_h, true);
            anim.set_visual_state(IslandVisualState::Expanded, 460.0, false, true);
            for _ in 0..30 {
                anim.tick(1.0 / 60.0, true);
            }
            let tb = anim.toolbar_layout(9).unwrap();
            let win_h = anim.window_height_dip();
            // 6 DIP gap + 22 DIP tooltip pill + shadow headroom (>= 32 DIP below toolbar shell).
            let headroom = win_h - tb.shell_rect.bottom;
            assert!(
                headroom >= 32.0,
                "expanded_h={expanded_h}: expected >=32 DIP tooltip headroom, got {headroom}"
            );
            // Area below toolbar shell (where the hover tooltip renders) must stay click-through.
            assert_eq!(
                anim.hit_test(tb.shell_rect.center_x(), tb.shell_rect.bottom + 12.0, 9),
                IslandHitRegion::Outside
            );
        }
    }
}
