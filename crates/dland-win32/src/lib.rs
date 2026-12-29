//! Win32 platform helpers for DLAND.
//!
//! Pure decision logic (such as [`evaluate_fullscreen_yield`]) is exposed on all
//! platforms for deterministic unit testing; live Win32 bindings live behind `cfg(windows)`.

use dland_core::annotation::RectI32;
pub use dland_core::centering::MonitorDescriptor;
use dland_core::config::FullscreenBehavior;
use thiserror::Error;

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

/// Shared state machine coordinating the asynchronous backdrop luminance worker thread.
///
/// Coalesces rapid sample requests, discards stale pending/in-flight results while paused
/// (during animations or hidden/fullscreen states), and wakes cleanly on shutdown.
#[derive(Debug, Default)]
pub struct BackdropWorkerState {
    pub paused: bool,
    pub shutdown: bool,
    pub pending_request: Option<(RectI32, RectI32)>,
    pub latest_luminance: Option<f64>,
    generation: u64,
}

impl BackdropWorkerState {
    pub fn new() -> Self {
        Self::default()
    }

    /// Enqueues (or overwrites) a sample request when not paused or shutting down.
    /// Returns `true` if the worker thread should be signaled.
    pub fn request_sample(&mut self, island_rect_px: RectI32, monitor_rect_px: RectI32) -> bool {
        if self.paused || self.shutdown {
            return false;
        }
        self.pending_request = Some((island_rect_px, monitor_rect_px));
        true
    }

    /// Updates pause state. Entering paused state drops any queued request and bumps
    /// generation so an in-flight sample completing while paused is discarded.
    pub fn set_paused(&mut self, paused: bool) -> bool {
        if self.paused == paused {
            return false;
        }
        self.paused = paused;
        if paused {
            self.pending_request = None;
            self.latest_luminance = None;
            self.generation = self.generation.wrapping_add(1);
        }
        true
    }

    /// Pops the next request and returns `(island_rect, monitor_rect, generation)` if ready.
    pub fn take_next_request(&mut self) -> Option<(RectI32, RectI32, u64)> {
        if self.paused || self.shutdown {
            return None;
        }
        self.pending_request
            .take()
            .map(|(island, monitor)| (island, monitor, self.generation))
    }

    /// Publishes a completed luminance sample only if the worker is still unpaused and the
    /// generation matches (discarding samples that finished after pausing).
    pub fn publish_result(&mut self, generation: u64, luma: f64) -> bool {
        if self.paused || self.shutdown || self.generation != generation {
            return false;
        }
        self.latest_luminance = Some(luma.clamp(0.0, 1.0));
        true
    }

    pub fn take_latest_luminance(&mut self) -> Option<f64> {
        self.latest_luminance.take()
    }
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

    #[test]
    fn backdrop_worker_state_coalesces_requests_and_discards_paused_inflight_results() {
        let mut st = BackdropWorkerState::new();
        let mon = RectI32::new(0, 0, 1920, 1080);
        let r1 = RectI32::new(800, 10, 200, 40);
        let r2 = RectI32::new(780, 10, 240, 40);

        assert!(st.request_sample(r1, mon));
        // Second request before worker wakes coalesces cleanly.
        assert!(st.request_sample(r2, mon));
        let (island, got_mon, gen0) = st.take_next_request().unwrap();
        assert_eq!(island, r2);
        assert_eq!(got_mon, mon);
        assert!(st.take_next_request().is_none());

        // Pausing while a sample is in flight discards its stale result.
        assert!(st.set_paused(true));
        assert!(!st.request_sample(r1, mon));
        assert!(!st.publish_result(gen0, 0.85));
        assert!(st.take_latest_luminance().is_none());

        // Resuming accepts new requests and publishes fresh results.
        assert!(st.set_paused(false));
        assert!(st.request_sample(r1, mon));
        let (_, _, gen1) = st.take_next_request().unwrap();
        assert!(st.publish_result(gen1, 0.72));
        assert_eq!(st.take_latest_luminance(), Some(0.72));
    }
}
