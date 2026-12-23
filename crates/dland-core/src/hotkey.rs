//! Global hotkey kinds and parser (`RegisterHotKey`-compatible modifiers & VK codes).
//!
//! Safety rules preserved from Shima:
//! - Bare letters/digits and Shift-only combos are rejected so system typing is never hijacked.
//! - Standalone `F1`–`F24` and `PrintScreen` (`VK_SNAPSHOT = 0x2C`) are allowed for screenshot ergonomics.

use serde::{Deserialize, Serialize};

pub const MOD_ALT: u32 = 0x0001;
pub const MOD_CONTROL: u32 = 0x0002;
pub const MOD_SHIFT: u32 = 0x0004;
pub const MOD_WIN: u32 = 0x0008;
pub const MOD_NOREPEAT: u32 = 0x4000;

pub const VK_SNAPSHOT: u32 = 0x2C;

/// User-bindable global shortcut actions (no `Plugins` entry in DLAND).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum HotkeyKind {
    Expand,
    Dot,
    Clipboard,
    Files,
    Settings,
    Hide,
    Screenshot,
    ScreenshotRepeatLast,
    ScreenshotDelayed,
    ScreenshotPinClipboard,
}

impl HotkeyKind {
    pub const ALL: &'static [HotkeyKind] = &[
        HotkeyKind::Expand,
        HotkeyKind::Dot,
        HotkeyKind::Clipboard,
        HotkeyKind::Files,
        HotkeyKind::Settings,
        HotkeyKind::Hide,
        HotkeyKind::Screenshot,
        HotkeyKind::ScreenshotRepeatLast,
        HotkeyKind::ScreenshotDelayed,
        HotkeyKind::ScreenshotPinClipboard,
    ];
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HotkeyBinding {
    pub modifiers: u32,
    pub vk: u32,
    pub label: String,
}

impl HotkeyBinding {
    /// Parses strings like `"Ctrl+Alt+A"`, `"Alt+Shift+F9"`, `"F1"`, or `"PrintScreen"`.
    pub fn parse(text: &str) -> Option<Self> {
        let trimmed = text.trim();
        if trimmed.is_empty() {
            return None;
        }

        let raw_parts: Vec<&str> = trimmed.split('+').map(str::trim).collect();
        if raw_parts.is_empty() || raw_parts.iter().any(|s| s.is_empty()) {
            return None;
        }

        let mut mods = 0u32;
        let mut vk = 0u32;
        let mut key_name = String::new();

        for part in raw_parts {
            match part.to_ascii_lowercase().as_str() {
                "ctrl" | "control" => {
                    if vk != 0 {
                        return None;
                    }
                    mods |= MOD_CONTROL;
                }
                "alt" => {
                    if vk != 0 {
                        return None;
                    }
                    mods |= MOD_ALT;
                }
                "shift" => {
                    if vk != 0 {
                        return None;
                    }
                    mods |= MOD_SHIFT;
                }
                "win" | "windows" | "meta" => {
                    if vk != 0 {
                        return None;
                    }
                    mods |= MOD_WIN;
                }
                _ => {
                    if vk != 0 {
                        return None;
                    }
                    let (parsed_vk, parsed_name) = parse_key(part)?;
                    vk = parsed_vk;
                    key_name = parsed_name;
                }
            }
        }

        if vk == 0 {
            return None;
        }

        let has_primary_mod = has_required_modifier(mods);
        let standalone_allowed = mods == 0 && is_standalone_allowed_vk(vk);
        if !has_primary_mod && !standalone_allowed {
            return None;
        }

        let mut names: Vec<&str> = Vec::with_capacity(5);
        if mods & MOD_CONTROL != 0 {
            names.push("Ctrl");
        }
        if mods & MOD_ALT != 0 {
            names.push("Alt");
        }
        if mods & MOD_SHIFT != 0 {
            names.push("Shift");
        }
        if mods & MOD_WIN != 0 {
            names.push("Win");
        }
        names.push(&key_name);

        Some(Self {
            modifiers: mods,
            vk,
            label: names.join("+"),
        })
    }
}

pub fn has_required_modifier(modifiers: u32) -> bool {
    (modifiers & (MOD_CONTROL | MOD_ALT | MOD_WIN)) != 0
}

pub fn is_standalone_allowed_vk(vk: u32) -> bool {
    vk == VK_SNAPSHOT || (0x70..=0x87).contains(&vk)
}

fn parse_key(name: &str) -> Option<(u32, String)> {
    if name.len() == 1 {
        let ch = name.as_bytes()[0].to_ascii_uppercase();
        if ch.is_ascii_uppercase() || ch.is_ascii_digit() {
            return Some((ch as u32, (ch as char).to_string()));
        }
        return None;
    }

    let lower = name.to_ascii_lowercase();
    if let Some(rest) = lower.strip_prefix('f')
        && let Ok(n) = rest.parse::<u32>()
        && (1..=24).contains(&n)
    {
        return Some((0x70 + n - 1, format!("F{n}")));
    }

    let (vk, label) = match lower.as_str() {
        "printscreen" | "prtsc" | "prtscn" | "snapshot" => (VK_SNAPSHOT, "PrintScreen"),
        "space" => (0x20, "Space"),
        "enter" | "return" => (0x0D, "Enter"),
        "tab" => (0x09, "Tab"),
        "esc" | "escape" => (0x1B, "Esc"),
        "backspace" => (0x08, "Backspace"),
        "insert" | "ins" => (0x2D, "Insert"),
        "delete" | "del" => (0x2E, "Delete"),
        "home" => (0x24, "Home"),
        "end" => (0x23, "End"),
        "pageup" | "pgup" => (0x21, "PageUp"),
        "pagedown" | "pgdn" => (0x22, "PageDown"),
        "up" => (0x26, "Up"),
        "down" => (0x28, "Down"),
        "left" => (0x25, "Left"),
        "right" => (0x27, "Right"),
        _ => return None,
    };

    Some((vk, label.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_standard_and_standalone_screenshot_hotkeys() {
        let a = HotkeyBinding::parse(" ctrl + alt + a ").unwrap();
        assert_eq!(a.modifiers, MOD_CONTROL | MOD_ALT);
        assert_eq!(a.vk, b'A' as u32);
        assert_eq!(a.label, "Ctrl+Alt+A");

        let f1 = HotkeyBinding::parse("f1").unwrap();
        assert_eq!(f1.modifiers, 0);
        assert_eq!(f1.vk, 0x70);
        assert_eq!(f1.label, "F1");

        let prtsc = HotkeyBinding::parse("PrtSc").unwrap();
        assert_eq!(prtsc.modifiers, 0);
        assert_eq!(prtsc.vk, VK_SNAPSHOT);
        assert_eq!(prtsc.label, "PrintScreen");

        let reordered = HotkeyBinding::parse("Shift+Alt+Ctrl+Win+K").unwrap();
        assert_eq!(reordered.label, "Ctrl+Alt+Shift+Win+K");
        assert_eq!(
            HotkeyBinding::parse("Alt+Ctrl+A").unwrap().label,
            HotkeyBinding::parse("Ctrl+Alt+A").unwrap().label
        );
        assert_eq!(MOD_NOREPEAT, 0x4000);
    }

    #[test]
    fn rejects_unsafe_or_malformed_bindings() {
        assert!(HotkeyBinding::parse("A").is_none());
        assert!(HotkeyBinding::parse("Shift+A").is_none());
        assert!(HotkeyBinding::parse("Shift+F1").is_none());
        assert!(HotkeyBinding::parse("Ctrl+A+B").is_none());
        assert!(HotkeyBinding::parse("Ctrl+").is_none());
        assert!(HotkeyBinding::parse("Ctrl+A+").is_none());
        assert!(HotkeyBinding::parse("+++Ctrl+A").is_none());
        assert!(HotkeyBinding::parse("Ctrl++A").is_none());
        assert!(HotkeyBinding::parse("A+Ctrl").is_none());
        assert!(HotkeyBinding::parse("").is_none());
    }

    #[test]
    fn verification_confirms_press_or_rolls_back_on_timeout() {
        let mut verifier = HotkeyVerificationState::Idle;
        let cand = HotkeyBinding::parse("Alt+A").unwrap();
        let prev = HotkeyBinding::parse("Ctrl+Alt+S").unwrap();

        verifier.begin(
            HotkeyKind::Screenshot,
            cand.clone(),
            Some(prev.clone()),
            1_000,
        );
        assert!(verifier.is_waiting());
        assert!(!verifier.on_press(HotkeyKind::Expand));
        assert!(verifier.on_press(HotkeyKind::Screenshot));
        assert!(matches!(verifier, HotkeyVerificationState::Verified { .. }));

        verifier.begin(HotkeyKind::Screenshot, cand, Some(prev.clone()), 2_000);
        assert!(verifier.poll_timeout(7_999).is_none());
        let rolled_back = verifier.poll_timeout(8_000).unwrap();
        assert_eq!(rolled_back.0, HotkeyKind::Screenshot);
        assert_eq!(rolled_back.1, Some(prev));
        assert!(matches!(verifier, HotkeyVerificationState::TimedOut { .. }));
    }
}

/// Timeout matching Shima's live hotkey press verification window (6 seconds).
pub const HOTKEY_VERIFY_TIMEOUT_MS: u64 = 6_000;

/// Tracks live verification after `RegisterHotKey` succeeds, detecting third-party
/// low-level keyboard hooks that silently swallow keystrokes.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub enum HotkeyVerificationState {
    #[default]
    Idle,
    Waiting {
        kind: HotkeyKind,
        candidate: HotkeyBinding,
        previous: Option<HotkeyBinding>,
        deadline_ms: u64,
    },
    Verified {
        kind: HotkeyKind,
        binding: HotkeyBinding,
    },
    TimedOut {
        kind: HotkeyKind,
        restored: Option<HotkeyBinding>,
    },
}

impl HotkeyVerificationState {
    pub fn begin(
        &mut self,
        kind: HotkeyKind,
        candidate: HotkeyBinding,
        previous: Option<HotkeyBinding>,
        now_ms: u64,
    ) {
        *self = Self::Waiting {
            kind,
            candidate,
            previous,
            deadline_ms: now_ms.saturating_add(HOTKEY_VERIFY_TIMEOUT_MS),
        };
    }

    pub fn is_waiting(&self) -> bool {
        matches!(self, Self::Waiting { .. })
    }

    /// Marks verification succeeded when the matching `WM_HOTKEY` arrives.
    pub fn on_press(&mut self, pressed_kind: HotkeyKind) -> bool {
        let matched = match self {
            Self::Waiting {
                kind, candidate, ..
            } if *kind == pressed_kind => Some((*kind, candidate.clone())),
            _ => None,
        };
        if let Some((kind, binding)) = matched {
            *self = Self::Verified { kind, binding };
            true
        } else {
            false
        }
    }

    /// Checks whether the 6-second window expired, returning `(kind, previous_binding)` to restore.
    pub fn poll_timeout(&mut self, now_ms: u64) -> Option<(HotkeyKind, Option<HotkeyBinding>)> {
        let expired = match self {
            Self::Waiting {
                kind,
                previous,
                deadline_ms,
                ..
            } if now_ms >= *deadline_ms => Some((*kind, previous.clone())),
            _ => None,
        };
        if let Some((kind, restored)) = expired {
            *self = Self::TimedOut {
                kind,
                restored: restored.clone(),
            };
            Some((kind, restored))
        } else {
            None
        }
    }
}
