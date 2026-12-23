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

        let parts: Vec<&str> = trimmed
            .split('+')
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .collect();
        if parts.is_empty() {
            return None;
        }

        let mut mods = 0u32;
        let mut vk = 0u32;
        let mut names: Vec<String> = Vec::with_capacity(parts.len());

        for part in parts {
            match part.to_ascii_lowercase().as_str() {
                "ctrl" | "control" => {
                    if mods & MOD_CONTROL == 0 {
                        mods |= MOD_CONTROL;
                        names.push("Ctrl".to_string());
                    }
                }
                "alt" => {
                    if mods & MOD_ALT == 0 {
                        mods |= MOD_ALT;
                        names.push("Alt".to_string());
                    }
                }
                "shift" => {
                    if mods & MOD_SHIFT == 0 {
                        mods |= MOD_SHIFT;
                        names.push("Shift".to_string());
                    }
                }
                "win" | "windows" | "meta" => {
                    if mods & MOD_WIN == 0 {
                        mods |= MOD_WIN;
                        names.push("Win".to_string());
                    }
                }
                _ => {
                    if vk != 0 {
                        return None;
                    }
                    let (parsed_vk, key_name) = parse_key(part)?;
                    vk = parsed_vk;
                    names.push(key_name);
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
    }

    #[test]
    fn rejects_unsafe_or_malformed_bindings() {
        assert!(HotkeyBinding::parse("A").is_none());
        assert!(HotkeyBinding::parse("Shift+A").is_none());
        assert!(HotkeyBinding::parse("Shift+F1").is_none());
        assert!(HotkeyBinding::parse("Ctrl+A+B").is_none());
        assert!(HotkeyBinding::parse("Ctrl+").is_none());
        assert!(HotkeyBinding::parse("").is_none());
    }
}
