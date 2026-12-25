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
        let standalone_allowed =
            (mods == 0 || mods == MOD_SHIFT) && is_standalone_allowed_vk(vk);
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
        let b = name.as_bytes()[0];
        let ch = b.to_ascii_uppercase();
        if ch.is_ascii_uppercase() || ch.is_ascii_digit() {
            return Some((ch as u32, (ch as char).to_string()));
        }
        let oem = match b {
            b'`' | b'~' => Some((0xC0, "`")),
            b'-' | b'_' => Some((0xBD, "-")),
            b'=' => Some((0xBB, "=")),
            b'[' => Some((0xDB, "[")),
            b']' => Some((0xDD, "]")),
            b'\\' => Some((0xDC, "\\")),
            b';' => Some((0xBA, ";")),
            b'\'' => Some((0xDE, "'")),
            b',' => Some((0xBC, ",")),
            b'.' => Some((0xBE, ".")),
            b'/' => Some((0xBF, "/")),
            _ => None,
        };
        if let Some((vk, label)) = oem {
            return Some((vk, label.to_string()));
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
        "up" | "arrowup" => (0x26, "Up"),
        "down" | "arrowdown" => (0x28, "Down"),
        "left" | "arrowleft" => (0x25, "Left"),
        "right" | "arrowright" => (0x27, "Right"),
        "backquote" | "grave" | "tilde" => (0xC0, "`"),
        "minus" => (0xBD, "-"),
        "equal" | "equals" => (0xBB, "="),
        "bracketleft" => (0xDB, "["),
        "bracketright" => (0xDD, "]"),
        "backslash" => (0xDC, "\\"),
        "semicolon" => (0xBA, ";"),
        "quote" | "apostrophe" => (0xDE, "'"),
        "comma" => (0xBC, ","),
        "period" => (0xBE, "."),
        "slash" => (0xBF, "/"),
        _ => return None,
    };

    Some((vk, label.to_string()))
}

/// Default WeChat-style screenshot hotkey candidate proposed when no hotkey is bound yet.
pub const DEFAULT_SCREENSHOT_HOTKEY: &str = "Alt+A";

/// Out-of-the-box default global shortcut for each [`HotkeyKind`].
/// Every default is conflict-free across the set and immediately customizable in Settings.
pub const fn default_hotkey_for(kind: HotkeyKind) -> &'static str {
    match kind {
        HotkeyKind::Screenshot => DEFAULT_SCREENSHOT_HOTKEY,
        HotkeyKind::ScreenshotRepeatLast => "Ctrl+Alt+R",
        HotkeyKind::ScreenshotDelayed => "Ctrl+Alt+D",
        HotkeyKind::ScreenshotPinClipboard => "Ctrl+Alt+P",
        HotkeyKind::Expand => "Ctrl+Alt+Space",
        HotkeyKind::Dot => "Ctrl+Alt+O",
        HotkeyKind::Clipboard => "Ctrl+Alt+V",
        HotkeyKind::Files => "Ctrl+Alt+F",
        HotkeyKind::Settings => "Ctrl+Alt+S",
        HotkeyKind::Hide => "Ctrl+Alt+H",
    }
}

/// Selects the hotkey to run a live 6-second anti-hijack verification test against:
/// 1. Configured `HotkeyKind::Screenshot`, if valid;
/// 2. Otherwise the first valid configured hotkey in `HotkeyKind::ALL`;
/// 3. Otherwise the default `Alt+A` candidate for `HotkeyKind::Screenshot` (bound & saved once verified).
pub fn select_verifiable_hotkey(config: &crate::config::AppConfig) -> (HotkeyKind, HotkeyBinding) {
    if let Some(text) = config.get_hotkey(HotkeyKind::Screenshot)
        && let Some(binding) = HotkeyBinding::parse(text)
    {
        return (HotkeyKind::Screenshot, binding);
    }
    for &kind in HotkeyKind::ALL {
        if let Some(text) = config.get_hotkey(kind)
            && let Some(binding) = HotkeyBinding::parse(text)
        {
            return (kind, binding);
        }
    }
    let fallback = HotkeyBinding::parse(DEFAULT_SCREENSHOT_HOTKEY).unwrap_or(HotkeyBinding {
        modifiers: MOD_ALT,
        vk: b'A' as u32,
        label: DEFAULT_SCREENSHOT_HOTKEY.to_string(),
    });
    (HotkeyKind::Screenshot, fallback)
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

    pub fn deadline_ms(&self) -> Option<u64> {
        match self {
            Self::Waiting { deadline_ms, .. } => Some(*deadline_ms),
            _ => None,
        }
    }

    pub fn verified_binding(&self) -> Option<(HotkeyKind, &HotkeyBinding)> {
        match self {
            Self::Verified { kind, binding } => Some((*kind, binding)),
            _ => None,
        }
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
        let shift_f1 = HotkeyBinding::parse("Shift+F1").unwrap();
        assert_eq!(shift_f1.modifiers, MOD_SHIFT);
        assert_eq!(shift_f1.vk, 0x70);
        assert_eq!(shift_f1.label, "Shift+F1");

        let ctrl_grave = HotkeyBinding::parse("Ctrl+`").unwrap();
        assert_eq!(ctrl_grave.modifiers, MOD_CONTROL);
        assert_eq!(ctrl_grave.vk, 0xC0);
        assert_eq!(ctrl_grave.label, "Ctrl+`");
        assert_eq!(MOD_NOREPEAT, 0x4000);

        // All 10 default hotkeys must parse cleanly and be pairwise distinct.
        let mut seen = std::collections::HashSet::new();
        for &kind in HotkeyKind::ALL {
            let parsed = HotkeyBinding::parse(default_hotkey_for(kind))
                .expect("default hotkey must parse");
            assert!(
                seen.insert((parsed.modifiers, parsed.vk)),
                "duplicate default hotkey for {kind:?}: {}",
                parsed.label
            );
        }
    }

    #[test]
    fn rejects_unsafe_or_malformed_bindings() {
        assert!(HotkeyBinding::parse("A").is_none());
        assert!(HotkeyBinding::parse("Shift+A").is_none());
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

    #[test]
    fn verification_handles_verified_binding_and_same_binding_reverify() {
        let mut verifier = HotkeyVerificationState::Idle;
        let current = HotkeyBinding::parse("Alt+A").unwrap();

        verifier.begin(
            HotkeyKind::Screenshot,
            current.clone(),
            Some(current.clone()),
            5_000,
        );
        assert_eq!(verifier.deadline_ms(), Some(11_000));
        assert!(verifier.on_press(HotkeyKind::Screenshot));
        assert_eq!(verifier.deadline_ms(), None);
        assert_eq!(
            verifier.verified_binding(),
            Some((HotkeyKind::Screenshot, &current))
        );

        // Re-starting while idle with no previous binding rolls back to None on timeout.
        let fresh = HotkeyBinding::parse("F9").unwrap();
        verifier.begin(HotkeyKind::Expand, fresh, None, 20_000);
        assert_eq!(verifier.deadline_ms(), Some(26_000));
        let (kind, prev) = verifier.poll_timeout(26_000).unwrap();
        assert_eq!(kind, HotkeyKind::Expand);
        assert_eq!(prev, None);
    }

    #[test]
    fn selects_preferred_verifiable_hotkey_from_config() {
        let mut cfg = crate::config::AppConfig::default();
        // Default config ships with Alt+A for Screenshot.
        let (kind, binding) = select_verifiable_hotkey(&cfg);
        assert_eq!(kind, HotkeyKind::Screenshot);
        assert_eq!(binding.label, "Alt+A");

        // Clearing all hotkeys still proposes Alt+A for Screenshot.
        for &k in HotkeyKind::ALL {
            cfg.set_hotkey(k, None);
        }
        let (kind_empty, binding_empty) = select_verifiable_hotkey(&cfg);
        assert_eq!(kind_empty, HotkeyKind::Screenshot);
        assert_eq!(binding_empty.label, "Alt+A");

        // Configured non-screenshot hotkey is preferred over the default proposal.
        cfg.set_hotkey(HotkeyKind::Expand, Some("Ctrl+Alt+D".to_string()));
        let (kind2, binding2) = select_verifiable_hotkey(&cfg);
        assert_eq!(kind2, HotkeyKind::Expand);
        assert_eq!(binding2.label, "Ctrl+Alt+D");

        // Configured Screenshot hotkey takes highest priority.
        cfg.set_hotkey(HotkeyKind::Screenshot, Some("F1".to_string()));
        let (kind3, binding3) = select_verifiable_hotkey(&cfg);
        assert_eq!(kind3, HotkeyKind::Screenshot);
        assert_eq!(binding3.label, "F1");
    }
}
