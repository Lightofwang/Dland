//! Win32 global hotkey manager with 6-second live press verification and rollback.

#[cfg(windows)]
use std::collections::HashMap;

#[cfg(windows)]
use dland_core::config::AppConfig;
use dland_core::hotkey::{HotkeyBinding, HotkeyKind};
#[cfg(windows)]
use dland_core::hotkey::{HotkeyVerificationState, MOD_NOREPEAT};
#[cfg(windows)]
use windows::Win32::Foundation::HWND;
#[cfg(windows)]
use windows::Win32::UI::Input::KeyboardAndMouse::{
    HOT_KEY_MODIFIERS, RegisterHotKey, UnregisterHotKey,
};

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum HotkeyDispatch {
    Trigger(HotkeyKind),
    Verified(HotkeyKind, HotkeyBinding),
}

pub fn hotkey_id(kind: HotkeyKind) -> i32 {
    match kind {
        HotkeyKind::Expand => 1,
        HotkeyKind::Dot => 2,
        HotkeyKind::Clipboard => 3,
        HotkeyKind::Files => 4,
        HotkeyKind::Settings => 5,
        HotkeyKind::Hide => 6,
        HotkeyKind::Screenshot => 7,
        HotkeyKind::ScreenshotRepeatLast => 8,
        HotkeyKind::ScreenshotDelayed => 9,
        HotkeyKind::ScreenshotPinClipboard => 10,
        HotkeyKind::ToggleDnd => 11,
        HotkeyKind::ScreenshotFullScreen => 12,
        HotkeyKind::ScreenshotActiveWindow => 13,
    }
}

pub fn kind_from_id(id: i32) -> Option<HotkeyKind> {
    match id {
        1 => Some(HotkeyKind::Expand),
        2 => Some(HotkeyKind::Dot),
        3 => Some(HotkeyKind::Clipboard),
        4 => Some(HotkeyKind::Files),
        5 => Some(HotkeyKind::Settings),
        6 => Some(HotkeyKind::Hide),
        7 => Some(HotkeyKind::Screenshot),
        8 => Some(HotkeyKind::ScreenshotRepeatLast),
        9 => Some(HotkeyKind::ScreenshotDelayed),
        10 => Some(HotkeyKind::ScreenshotPinClipboard),
        11 => Some(HotkeyKind::ToggleDnd),
        12 => Some(HotkeyKind::ScreenshotFullScreen),
        13 => Some(HotkeyKind::ScreenshotActiveWindow),
        _ => None,
    }
}

/// Manages OS-level `RegisterHotKey` registrations and live press verification.
#[cfg(windows)]
#[derive(Debug, Default)]
pub struct HotkeyManager {
    registered: HashMap<HotkeyKind, HotkeyBinding>,
    pub verifier: HotkeyVerificationState,
}

#[cfg(windows)]
impl HotkeyManager {
    pub fn new() -> Self {
        Self::default()
    }

    /// Synchronizes all configured global hotkeys onto `hwnd`.
    /// Returns any `(kind, label)` bindings whose OS `RegisterHotKey` call failed (e.g. held by another app).
    pub fn sync_from_config(
        &mut self,
        hwnd: HWND,
        config: &AppConfig,
    ) -> Vec<(HotkeyKind, String)> {
        self.unregister_all(hwnd);
        self.verifier = HotkeyVerificationState::Idle;
        let mut failed = Vec::new();
        for &kind in HotkeyKind::ALL {
            if let Some(text) = config.get_hotkey(kind)
                && let Some(binding) = HotkeyBinding::parse(text)
            {
                let label = binding.label.clone();
                if !self.register_binding(hwnd, kind, binding) {
                    failed.push((kind, label));
                }
            }
        }
        failed
    }

    pub fn register_binding(
        &mut self,
        hwnd: HWND,
        kind: HotkeyKind,
        binding: HotkeyBinding,
    ) -> bool {
        let id = hotkey_id(kind);
        let _ = unsafe { UnregisterHotKey(Some(hwnd), id) };
        let ok = unsafe {
            RegisterHotKey(
                Some(hwnd),
                id,
                HOT_KEY_MODIFIERS(binding.modifiers | MOD_NOREPEAT),
                binding.vk,
            )
        }
        .is_ok();
        if ok {
            self.registered.insert(kind, binding);
        } else {
            self.registered.remove(&kind);
        }
        ok
    }

    /// Registers `candidate` and arms the 6-second live press check, preserving `previous` for rollback.
    /// Any previously pending verification is rolled back first so stale bindings are never stranded.
    pub fn begin_verification(
        &mut self,
        hwnd: HWND,
        kind: HotkeyKind,
        candidate: HotkeyBinding,
        now_ms: u64,
    ) -> bool {
        if let HotkeyVerificationState::Waiting {
            kind: old_kind,
            previous: old_prev,
            ..
        } = std::mem::take(&mut self.verifier)
        {
            self.restore_binding(hwnd, old_kind, old_prev);
        }

        let previous = self.registered.get(&kind).cloned();
        if !self.register_binding(hwnd, kind, candidate.clone()) {
            if let Some(prev) = previous {
                let _ = self.register_binding(hwnd, kind, prev);
            }
            return false;
        }
        self.verifier.begin(kind, candidate, previous, now_ms);
        true
    }

    /// Handles `WM_HOTKEY` (`wParam` ID), suppressing normal action dispatch when consuming verification.
    pub fn on_wm_hotkey(&mut self, id: i32) -> Option<HotkeyDispatch> {
        let kind = kind_from_id(id)?;
        if self.verifier.on_press(kind)
            && let Some((_, binding)) = self.verifier.verified_binding()
        {
            return Some(HotkeyDispatch::Verified(kind, binding.clone()));
        }
        Some(HotkeyDispatch::Trigger(kind))
    }

    pub fn verification_deadline_ms(&self) -> Option<u64> {
        self.verifier.deadline_ms()
    }

    /// Restores the previous binding if a pending verification timed out after 6 seconds.
    pub fn poll_verification_timeout(&mut self, hwnd: HWND, now_ms: u64) -> Option<HotkeyKind> {
        let (kind, prev) = self.verifier.poll_timeout(now_ms)?;
        self.restore_binding(hwnd, kind, prev);
        Some(kind)
    }

    fn restore_binding(&mut self, hwnd: HWND, kind: HotkeyKind, prev: Option<HotkeyBinding>) {
        match prev {
            Some(binding) => {
                let _ = self.register_binding(hwnd, kind, binding);
            }
            None => {
                let _ = unsafe { UnregisterHotKey(Some(hwnd), hotkey_id(kind)) };
                self.registered.remove(&kind);
            }
        }
    }

    pub fn unregister_all(&mut self, hwnd: HWND) {
        for &kind in HotkeyKind::ALL {
            let _ = unsafe { UnregisterHotKey(Some(hwnd), hotkey_id(kind)) };
        }
        self.registered.clear();
    }
}

#[cfg(test)]
mod tests {
    use std::collections::HashSet;

    use super::*;

    #[test]
    fn hotkey_id_round_trips_all_kinds_uniquely() {
        let mut seen = HashSet::new();
        for &kind in HotkeyKind::ALL {
            let id = hotkey_id(kind);
            assert!(id > 0, "hotkey ID for {kind:?} must be positive");
            assert!(seen.insert(id), "duplicate hotkey ID {id} for {kind:?}");
            assert_eq!(kind_from_id(id), Some(kind));
        }
        assert_eq!(seen.len(), HotkeyKind::ALL.len());
    }

    #[test]
    fn kind_from_id_rejects_unknown_ids() {
        for invalid in [i32::MIN, -1, 0, 14, 999, i32::MAX] {
            assert_eq!(kind_from_id(invalid), None);
        }
    }
}
