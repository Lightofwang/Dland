//! Per-character rolling digit animation state for the Dynamic Island clock.

/// Duration of a single digit roll transition in seconds.
pub const ROLL_DURATION_SECS: f64 = 0.22;

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RollingChar {
    pub prev: char,
    pub next: char,
    /// Raw linear progress in `0.0..=1.0`; `1.0` means settled/unchanged.
    pub progress: f64,
}

impl RollingChar {
    /// Cubic ease-out value in `0.0..=1.0` for vertical glyph sliding.
    pub fn eased_progress(&self) -> f64 {
        let t = self.progress.clamp(0.0, 1.0);
        let inv = 1.0 - t;
        1.0 - inv * inv * inv
    }

    pub fn is_rolling(&self) -> bool {
        self.progress < 1.0 && self.prev != self.next
    }
}

/// Tracks per-character transitions so only digits that actually changed animate.
#[derive(Debug, Clone, Default)]
pub struct RollingClockState {
    chars: Vec<RollingChar>,
}

impl RollingClockState {
    pub fn new(initial: &str) -> Self {
        let mut state = Self::default();
        state.snap_text(initial);
        state
    }

    pub fn snap_text(&mut self, text: &str) {
        self.chars = text
            .chars()
            .map(|c| RollingChar {
                prev: c,
                next: c,
                progress: 1.0,
            })
            .collect();
    }

    /// Updates target text, animating only characters whose value changed.
    pub fn set_text(&mut self, new_text: &str, reduced_motion: bool) {
        if reduced_motion || self.chars.is_empty() {
            self.snap_text(new_text);
            return;
        }

        let new_chars: Vec<char> = new_text.chars().collect();
        if new_chars.len() != self.chars.len() {
            self.snap_text(new_text);
            return;
        }

        for (slot, ch) in self.chars.iter_mut().zip(new_chars) {
            if slot.next != ch {
                slot.prev = slot.next;
                slot.next = ch;
                slot.progress = 0.0;
            }
        }
    }

    /// Advances active character rolls by `dt` seconds. Returns `true` if still animating.
    pub fn update(&mut self, dt: f64, reduced_motion: bool) -> bool {
        if reduced_motion {
            for slot in &mut self.chars {
                if slot.progress < 1.0 {
                    slot.prev = slot.next;
                    slot.progress = 1.0;
                }
            }
            return false;
        }

        if !dt.is_finite() || dt <= 0.0 {
            return self.is_animating();
        }

        let delta = dt.min(0.1) / ROLL_DURATION_SECS;
        let mut still_rolling = false;
        for slot in &mut self.chars {
            if slot.progress < 1.0 {
                slot.progress = (slot.progress + delta).min(1.0);
                if slot.progress < 1.0 {
                    still_rolling = true;
                } else {
                    slot.prev = slot.next;
                }
            }
        }
        still_rolling
    }

    pub fn chars(&self) -> &[RollingChar] {
        &self.chars
    }

    pub fn is_animating(&self) -> bool {
        self.chars.iter().any(RollingChar::is_rolling)
    }

    pub fn current_text(&self) -> String {
        self.chars.iter().map(|c| c.next).collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_changed_digit_rolls_and_settles() {
        let mut clock = RollingClockState::new("12:34");
        assert!(!clock.is_animating());

        clock.set_text("12:35", false);
        assert!(clock.is_animating());
        assert!(!clock.chars()[0].is_rolling());
        assert!(!clock.chars()[3].is_rolling());
        assert!(clock.chars()[4].is_rolling());
        assert_eq!(clock.chars()[4].prev, '4');
        assert_eq!(clock.chars()[4].next, '5');

        assert!(clock.update(0.10, false));
        assert!(clock.chars()[4].eased_progress() > 0.5);
        assert!(clock.update(0.08, false));
        assert!(!clock.update(0.10, false));
        assert!(!clock.is_animating());
        assert_eq!(clock.current_text(), "12:35");
    }

    #[test]
    fn reduced_motion_snaps_immediately() {
        let mut clock = RollingClockState::new("09:59");
        clock.set_text("10:00", true);
        assert!(!clock.is_animating());
        assert_eq!(clock.current_text(), "10:00");
    }
}
