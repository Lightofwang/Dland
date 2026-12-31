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

pub mod autostart;
pub mod backdrop;
#[cfg(windows)]
pub mod dpapi;
#[cfg(windows)]
pub mod dpi;
pub mod fullscreen;
pub mod hotkey;
pub mod region;
#[cfg(windows)]
pub mod single_instance;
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
    QuietTime,
}

/// Returns `true` when the queried Windows shell notification state indicates Focus Assist
/// (`QUNS_QUIET_TIME`) is active.
pub fn is_focus_assist_quiet_time(state: Option<UserNotificationState>) -> bool {
    state == Some(UserNotificationState::QuietTime)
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
    let lower = after_slash.trim().to_ascii_lowercase();
    lower
        .strip_suffix(".exe")
        .unwrap_or(&lower)
        .trim()
        .to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalize_process_stem_handles_mixed_case_paths_and_edges() {
        assert_eq!(normalize_process_stem("MsEdge.Exe"), "msedge");
        assert_eq!(normalize_process_stem("DLAND.eXe"), "dland");
        assert_eq!(
            normalize_process_stem("PotPlayerMini64.Exe"),
            "potplayermini64"
        );
        assert_eq!(
            normalize_process_stem(r"  C:\Program Files\DLAND\DLAND.eXe  "),
            "dland"
        );
        assert_eq!(
            normalize_process_stem("D:/Apps/Browser/MsEdge.Exe"),
            "msedge"
        );
        assert_eq!(normalize_process_stem("  msedge .Exe "), "msedge");
        assert_eq!(normalize_process_stem(""), "");
        assert_eq!(normalize_process_stem("   "), "");
        assert_eq!(normalize_process_stem(".exe"), "");
        assert_eq!(normalize_process_stem(".Exe"), "");
        assert_eq!(normalize_process_stem(r"C:\Program Files\DLAND\"), "");

        assert!(is_screenshot_overlay_process(
            r"C:\Program Files\DLAND\DLAND.eXe"
        ));
        assert!(is_known_non_game_process("MsEdge.Exe"));
        assert!(is_known_non_game_process(
            "D:/Tools/PotPlayer/PotPlayerMini64.Exe"
        ));
        assert!(is_known_game_class("  UnityWndClass  "));
        assert!(!is_known_game_class("Chrome_WidgetWin_1"));
    }

    #[test]
    fn exempts_screenshot_overlays_and_distinguishes_games() {
        let own_overlay = FullscreenDecisionInput {
            behavior: FullscreenBehavior::AutoHide,
            is_covering_same_monitor: true,
            fg_process_name: Some(r"C:\Program Files\DLAND\DLAND.eXe"),
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&own_overlay));

        let explicit_overlay_flag = FullscreenDecisionInput {
            behavior: FullscreenBehavior::AutoHide,
            is_screenshot_overlay: true,
            is_covering_same_monitor: true,
            quns: Some(UserNotificationState::PresentationMode),
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&explicit_overlay_flag));

        let browser_f11 = FullscreenDecisionInput {
            behavior: FullscreenBehavior::GamesOnly,
            is_covering_same_monitor: true,
            fg_process_name: Some("MsEdge.Exe"),
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&browser_f11));

        let potplayer_mixed_case = FullscreenDecisionInput {
            behavior: FullscreenBehavior::GamesOnly,
            is_covering_same_monitor: true,
            fg_process_name: Some("C:/Media/PotPlayerMini64.Exe"),
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&potplayer_mixed_case));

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

    #[test]
    fn evaluate_fullscreen_yield_covers_all_behavior_branches() {
        // AlwaysShow never yields regardless of QUNS, coverage, or game class.
        let always_show = FullscreenDecisionInput {
            behavior: FullscreenBehavior::AlwaysShow,
            quns: Some(UserNotificationState::PresentationMode),
            is_covering_same_monitor: true,
            fg_class_name: Some("UnrealWindow"),
            fg_process_access_denied: true,
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&always_show));

        // AutoHide yields in PresentationMode even without same-monitor coverage,
        // and yields whenever covering the same monitor.
        let auto_hide_presentation = FullscreenDecisionInput {
            behavior: FullscreenBehavior::AutoHide,
            quns: Some(UserNotificationState::PresentationMode),
            is_covering_same_monitor: false,
            ..Default::default()
        };
        assert!(evaluate_fullscreen_yield(&auto_hide_presentation));

        let auto_hide_same_monitor = FullscreenDecisionInput {
            behavior: FullscreenBehavior::AutoHide,
            is_covering_same_monitor: true,
            fg_process_name: Some("MsEdge.Exe"),
            ..Default::default()
        };
        assert!(evaluate_fullscreen_yield(&auto_hide_same_monitor));

        // GamesOnly does not yield when not covering the same monitor.
        let games_only_other_monitor = FullscreenDecisionInput {
            behavior: FullscreenBehavior::GamesOnly,
            quns: Some(UserNotificationState::RunningD3dFullScreen),
            is_covering_same_monitor: false,
            fg_process_access_denied: true,
            fg_class_name: Some("UnrealWindow"),
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&games_only_other_monitor));

        // GamesOnly yields on RunningD3dFullScreen when covering the same monitor.
        let games_only_d3d = FullscreenDecisionInput {
            behavior: FullscreenBehavior::GamesOnly,
            quns: Some(UserNotificationState::RunningD3dFullScreen),
            is_covering_same_monitor: true,
            fg_process_name: Some("msedge.exe"),
            ..Default::default()
        };
        assert!(evaluate_fullscreen_yield(&games_only_d3d));

        // GamesOnly yields when foreground process access is denied (e.g. anti-cheat).
        let games_only_access_denied = FullscreenDecisionInput {
            behavior: FullscreenBehavior::GamesOnly,
            is_covering_same_monitor: true,
            fg_process_access_denied: true,
            ..Default::default()
        };
        assert!(evaluate_fullscreen_yield(&games_only_access_denied));

        // GamesOnly falls back to yielding for unknown fullscreen processes.
        let games_only_unknown_process = FullscreenDecisionInput {
            behavior: FullscreenBehavior::GamesOnly,
            is_covering_same_monitor: true,
            fg_process_name: Some(r"D:\Games\UnknownTitle.Exe"),
            fg_class_name: Some("CustomRendererWindow"),
            ..Default::default()
        };
        assert!(evaluate_fullscreen_yield(&games_only_unknown_process));
    }

    #[test]
    fn quiet_time_maps_to_focus_assist_without_altering_fullscreen_yield() {
        assert!(is_focus_assist_quiet_time(Some(
            UserNotificationState::QuietTime
        )));
        assert!(!is_focus_assist_quiet_time(Some(
            UserNotificationState::Other
        )));
        assert!(!is_focus_assist_quiet_time(Some(
            UserNotificationState::PresentationMode
        )));
        assert!(!is_focus_assist_quiet_time(None));

        // QuietTime alone must not trigger fullscreen yield in AutoHide, GamesOnly, or AlwaysShow.
        for behavior in [
            FullscreenBehavior::AutoHide,
            FullscreenBehavior::GamesOnly,
            FullscreenBehavior::AlwaysShow,
        ] {
            let input = FullscreenDecisionInput {
                behavior,
                quns: Some(UserNotificationState::QuietTime),
                is_covering_same_monitor: false,
                ..Default::default()
            };
            assert!(!evaluate_fullscreen_yield(&input));
        }

        // Covering same monitor with a non-game browser in GamesOnly + QuietTime still does not yield.
        let browser_quiet = FullscreenDecisionInput {
            behavior: FullscreenBehavior::GamesOnly,
            quns: Some(UserNotificationState::QuietTime),
            is_covering_same_monitor: true,
            fg_process_name: Some("chrome.exe"),
            ..Default::default()
        };
        assert!(!evaluate_fullscreen_yield(&browser_quiet));
    }
}
