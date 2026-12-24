//! Lightweight system side-alert provider (CapsLock / NumLock indicator transitions).

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct LockKeySnapshot {
    pub caps_lock: bool,
    pub num_lock: bool,
}

pub struct SideAlertsProvider {
    running: bool,
    last: Option<LockKeySnapshot>,
    active: Option<IslandActivity>,
}

impl Default for SideAlertsProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl SideAlertsProvider {
    pub fn new() -> Self {
        Self {
            running: false,
            last: None,
            active: None,
        }
    }

    pub fn update_sample(
        &mut self,
        snap: LockKeySnapshot,
        lang: UiLanguage,
    ) -> Option<IslandActivity> {
        let prev = self.last;
        self.last = Some(snap);
        let prev = prev?;
        let (id, title) = if snap.caps_lock != prev.caps_lock {
            (
                "lock:caps",
                match (snap.caps_lock, lang) {
                    (true, UiLanguage::Zh) => "大写锁定已开启 (Caps)",
                    (false, UiLanguage::Zh) => "大写锁定已关闭 (Caps)",
                    (true, UiLanguage::En) => "Caps Lock ON",
                    (false, UiLanguage::En) => "Caps Lock OFF",
                },
            )
        } else if snap.num_lock != prev.num_lock {
            (
                "lock:num",
                match (snap.num_lock, lang) {
                    (true, UiLanguage::Zh) => "数字锁定已开启 (Num)",
                    (false, UiLanguage::Zh) => "数字锁定已关闭 (Num)",
                    (true, UiLanguage::En) => "Num Lock ON",
                    (false, UiLanguage::En) => "Num Lock OFF",
                },
            )
        } else {
            return None;
        };

        let mut act = IslandActivity::new(id, "side_alert", title);
        act.priority = ActivityPriority::Normal;
        act.glyph = "\u{E765}".to_string(); // KeyboardClassic
        act.wants_main_slot = false;
        act.auto_dismiss_after_ms = Some(1_600);
        self.active = Some(act.clone());
        Some(act)
    }
}

impl IslandProvider for SideAlertsProvider {
    fn id(&self) -> &'static str {
        "side_alert"
    }

    fn start(&mut self) {
        self.running = true;
    }

    fn stop(&mut self) {
        self.running = false;
    }

    fn peek(&self) -> Option<IslandActivity> {
        if self.running {
            self.active.clone()
        } else {
            None
        }
    }
}

#[cfg(windows)]
pub mod win32 {
    use windows::Win32::UI::Input::KeyboardAndMouse::{GetKeyState, VK_CAPITAL, VK_NUMLOCK};

    use super::LockKeySnapshot;

    /// Samples current Windows CapsLock and NumLock toggle bits (`& 1`).
    pub fn sample_lock_keys() -> LockKeySnapshot {
        let caps_lock = (unsafe { GetKeyState(VK_CAPITAL.0 as i32) } & 1) != 0;
        let num_lock = (unsafe { GetKeyState(VK_NUMLOCK.0 as i32) } & 1) != 0;
        LockKeySnapshot {
            caps_lock,
            num_lock,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn emits_side_alert_on_caps_lock_toggle() {
        let mut prov = SideAlertsProvider::new();
        prov.start();
        assert!(
            prov.update_sample(
                LockKeySnapshot {
                    caps_lock: false,
                    num_lock: true
                },
                UiLanguage::Zh
            )
            .is_none()
        );
        let act = prov
            .update_sample(
                LockKeySnapshot {
                    caps_lock: true,
                    num_lock: true,
                },
                UiLanguage::Zh,
            )
            .unwrap();
        assert!(act.title.contains("大写锁定已开启"));
    }
}
