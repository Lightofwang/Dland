//! Win32 platform helpers for DLAND.
//!
//! Pure decision logic (such as [`evaluate_fullscreen_yield`]) is exposed on all
//! platforms for deterministic unit testing; live Win32 bindings live behind `cfg(windows)`.

use dland_core::annotation::RectI32;
pub use dland_core::centering::MonitorDescriptor;
use dland_core::config::FullscreenBehavior;
use thiserror::Error;

/// Pure pixel-space shape used to build the OS click-through window region.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RegionShapePx {
    Squircle { rect: RectI32, radius_px: i32 },
    Rect(RectI32),
}

#[cfg(windows)]
pub mod autostart;
#[cfg(windows)]
pub mod backdrop;
#[cfg(windows)]
pub mod dpapi;
#[cfg(windows)]
pub mod dpi;
#[cfg(windows)]
pub mod fullscreen;
#[cfg(windows)]
pub mod hotkey;
#[cfg(windows)]
pub mod region;
#[cfg(windows)]
pub mod single_instance;
#[cfg(windows)]
pub mod tray;

#[derive(Debug, Error)]
pub enum Win32Error {
    #[error("Win32 call failed: {0}")]
    Api(String),
    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),
}

#[cfg(windows)]
pub(crate) fn to_wide_null(s: &str) -> Vec<u16> {
    use std::ffi::OsStr;
    use std::os::windows::ffi::OsStrExt;
    OsStr::new(s)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect()
}

#[cfg(windows)]
pub(crate) fn utf16_slice_to_string(buf: &[u16]) -> String {
    let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
    String::from_utf16_lossy(&buf[..end])
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum UserNotificationState {
    Other,
    Busy,
    RunningD3dFullScreen,
    PresentationMode,
}

#[derive(Debug, Clone, Default)]
pub struct FullscreenDecisionInput<'a> {
    pub behavior: FullscreenBehavior,
    pub quns: Option<UserNotificationState>,
    pub is_screenshot_overlay: bool,
    pub is_covering_same_monitor: bool,
    pub fg_process_name: Option<&'a str>,
    pub fg_class_name: Option<&'a str>,
    pub fg_process_access_denied: bool,
}

const SCREENSHOT_OVERLAY_PROCESSES: &[&str] = &[
    "dland",
    "screenclippinghost",
    "snippingtool",
    "snipaste",
    "pixpin",
    "sharex",
    "fscapture",
];

const KNOWN_GAME_WINDOW_CLASSES: &[&str] = &[
    "unitywndclass",
    "unrealwindow",
    "sdl_app",
    "cryengine",
    "glfw30",
    "valve001",
    "launchunrealuwindowsclient",
];

const KNOWN_NON_GAME_PROCESSES: &[&str] = &[
    "chrome",
    "msedge",
    "firefox",
    "brave",
    "opera",
    "vivaldi",
    "arc",
    "devenv",
    "code",
    "cursor",
    "windsurf",
    "antigravity",
    "windowsterminal",
    "wt",
    "wezterm-gui",
    "alacritty",
    "kitty",
    "vlc",
    "mpv",
    "mpc-hc64",
    "bilibili",
    "powerpnt",
    "winword",
    "excel",
    "obsidian",
    "notion",
    "figma",
    "wechat",
    "weixin",
    "qq",
    "discord",
    "slack",
    "explorer",
];

/// Pure fullscreen-yield decision logic ported from Shima's `WindowInterop.cs`.
/// Always exempts screenshot overlays (including DLAND's own capture overlay).
pub fn evaluate_fullscreen_yield(input: &FullscreenDecisionInput<'_>) -> bool {
    if input.behavior == FullscreenBehavior::AlwaysShow {
        return false;
    }
    if input.is_screenshot_overlay
        || input
            .fg_process_name
            .is_some_and(is_screenshot_overlay_process)
    {
        return false;
    }

    match input.behavior {
        FullscreenBehavior::AlwaysShow => false,
        FullscreenBehavior::AutoHide => {
            if input.quns == Some(UserNotificationState::PresentationMode) {
                return true;
            }
            input.is_covering_same_monitor
        }
        FullscreenBehavior::GamesOnly => {
            if !input.is_covering_same_monitor {
                return false;
            }
            if input.quns == Some(UserNotificationState::RunningD3dFullScreen) {
                return true;
            }
            if input.fg_process_access_denied {
                return true;
            }
            if input.fg_class_name.is_some_and(is_known_game_class) {
                return true;
            }
            if input.fg_process_name.is_some_and(is_known_non_game_process) {
                return false;
            }
            true
        }
    }
}

pub fn is_screenshot_overlay_process(name: &str) -> bool {
    let stem = normalize_process_stem(name);
    SCREENSHOT_OVERLAY_PROCESSES.iter().any(|p| *p == stem)
}

pub fn is_known_game_class(class_name: &str) -> bool {
    let lower = class_name.trim().to_ascii_lowercase();
    KNOWN_GAME_WINDOW_CLASSES.iter().any(|c| *c == lower)
}

pub fn is_known_non_game_process(name: &str) -> bool {
    let stem = normalize_process_stem(name);
    stem.starts_with("potplayer") || KNOWN_NON_GAME_PROCESSES.iter().any(|p| *p == stem)
}

fn normalize_process_stem(raw: &str) -> String {
    let trimmed = raw.trim();
    let after_slash = trimmed.rsplit(['\\', '/']).next().unwrap_or(trimmed);
    after_slash
        .strip_suffix(".exe")
        .or_else(|| after_slash.strip_suffix(".EXE"))
        .unwrap_or(after_slash)
        .trim()
        .to_ascii_lowercase()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exempts_screenshot_overlays_and_distinguishes_games() {
        let own_overlay = FullscreenDecisionInput {
            behavior: FullscreenBehavior::AutoHide,
            is_covering_same_monitor: true,
            fg_process_name: Some("C:\\Program Files\\DLAND\\DLAND.exe"),
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&own_overlay));

        let browser_f11 = FullscreenDecisionInput {
            behavior: FullscreenBehavior::GamesOnly,
            is_covering_same_monitor: true,
            fg_process_name: Some("msedge.exe"),
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&browser_f11));

        let game = FullscreenDecisionInput {
            behavior: FullscreenBehavior::GamesOnly,
            is_covering_same_monitor: true,
            fg_class_name: Some("UnrealWindow"),
            ..Default::default()
        };
        assert!(evaluate_fullscreen_yield(&game));

        let other_monitor_d3d = FullscreenDecisionInput {
            behavior: FullscreenBehavior::AutoHide,
            quns: Some(UserNotificationState::RunningD3dFullScreen),
            is_covering_same_monitor: false,
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&other_monitor_d3d));
    }
}
