//! Win32 foreground fullscreen detection and zero-polling foreground event hook.

#[cfg(windows)]
use std::sync::atomic::{AtomicIsize, Ordering};

#[cfg(windows)]
use dland_core::config::FullscreenBehavior;
#[cfg(windows)]
use windows::Win32::Foundation::{CloseHandle, ERROR_ACCESS_DENIED, HWND, RECT};
#[cfg(windows)]
use windows::Win32::Graphics::Gdi::{
    GetMonitorInfoW, HMONITOR, MONITOR_DEFAULTTONEAREST, MONITORINFO, MonitorFromWindow,
};
#[cfg(windows)]
use windows::Win32::System::Threading::{
    OpenProcess, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION, QueryFullProcessImageNameW,
};
#[cfg(windows)]
use windows::Win32::UI::Accessibility::{HWINEVENTHOOK, SetWinEventHook, UnhookWinEvent};
#[cfg(windows)]
use windows::Win32::UI::Shell::{
    QUNS_BUSY, QUNS_PRESENTATION_MODE, QUNS_QUIET_TIME, QUNS_RUNNING_D3D_FULL_SCREEN,
    SHQueryUserNotificationState,
};
#[cfg(windows)]
use windows::Win32::UI::WindowsAndMessaging::{
    EVENT_SYSTEM_FOREGROUND, GWL_STYLE, GetClassNameW, GetDesktopWindow, GetForegroundWindow,
    GetShellWindow, GetWindowLongPtrW, GetWindowRect, GetWindowThreadProcessId, IsIconic,
    IsWindowVisible, PostMessageW, WINEVENT_OUTOFCONTEXT, WINEVENT_SKIPOWNPROCESS, WS_CAPTION,
};
#[cfg(windows)]
use windows::core::PWSTR;

#[cfg(windows)]
use crate::{
    FullscreenDecisionInput, UserNotificationState, evaluate_fullscreen_yield,
    utf16_slice_to_string,
};

pub const SHELL_CLASS_NAMES: &[&str] = &[
    "Progman",
    "WorkerW",
    "Shell_TrayWnd",
    "Shell_SecondaryTrayWnd",
    "Windows.UI.Core.CoreWindow",
    "XamlExplorerHostIslandWindow",
    "MultitaskingViewFrame",
    "TaskSwitcherWnd",
    "ForegroundStaging",
    "LockScreenControllerProxyWindow",
];

/// Returns `true` if `class_name` belongs to a Windows shell surface that should never trigger
/// fullscreen yield.
pub fn is_shell_window_class(class_name: &str) -> bool {
    SHELL_CLASS_NAMES.contains(&class_name)
}

#[cfg(windows)]
static HOOK_TARGET_HWND: AtomicIsize = AtomicIsize::new(0);
#[cfg(windows)]
static HOOK_NOTIFY_MSG: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);

/// RAII wrapper around `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` posting `notify_msg` to `hwnd`.
#[cfg(windows)]
pub struct ForegroundEventHook {
    hook: HWINEVENTHOOK,
}

#[cfg(windows)]
impl ForegroundEventHook {
    pub fn install(hwnd: HWND, notify_msg: u32) -> Option<Self> {
        HOOK_TARGET_HWND.store(hwnd.0 as isize, Ordering::SeqCst);
        HOOK_NOTIFY_MSG.store(notify_msg, Ordering::SeqCst);
        let hook = unsafe {
            SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_FOREGROUND,
                None,
                Some(win_event_proc),
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS,
            )
        };
        if hook.is_invalid() {
            None
        } else {
            Some(Self { hook })
        }
    }
}

#[cfg(windows)]
impl Drop for ForegroundEventHook {
    fn drop(&mut self) {
        if !self.hook.is_invalid() {
            let _ = unsafe { UnhookWinEvent(self.hook) };
        }
        HOOK_TARGET_HWND.store(0, Ordering::SeqCst);
    }
}

#[cfg(windows)]
unsafe extern "system" fn win_event_proc(
    _hook: HWINEVENTHOOK,
    _event: u32,
    _hwnd: HWND,
    _id_object: i32,
    _id_child: i32,
    _thread: u32,
    _time: u32,
) {
    let target = HOOK_TARGET_HWND.load(Ordering::Relaxed);
    let msg = HOOK_NOTIFY_MSG.load(Ordering::Relaxed);
    if target != 0 && msg != 0 {
        let hwnd = HWND(target as *mut core::ffi::c_void);
        let _ = unsafe {
            PostMessageW(
                Some(hwnd),
                msg,
                windows::Win32::Foundation::WPARAM(0),
                windows::Win32::Foundation::LPARAM(0),
            )
        };
    }
}

/// Queries Windows `SHQueryUserNotificationState()` and maps it to [`UserNotificationState`],
/// including Focus Assist (`QUNS_QUIET_TIME`).
#[cfg(windows)]
pub fn query_user_notification_state() -> Option<UserNotificationState> {
    unsafe { SHQueryUserNotificationState() }.ok().map(|state| {
        if state == QUNS_PRESENTATION_MODE {
            UserNotificationState::PresentationMode
        } else if state == QUNS_RUNNING_D3D_FULL_SCREEN {
            UserNotificationState::RunningD3dFullScreen
        } else if state == QUNS_BUSY {
            UserNotificationState::Busy
        } else if state == QUNS_QUIET_TIME {
            UserNotificationState::QuietTime
        } else {
            UserNotificationState::Other
        }
    })
}

/// Returns `true` when Windows Focus Assist (`QUNS_QUIET_TIME`) is currently active.
#[cfg(windows)]
pub fn is_focus_assist_active() -> bool {
    crate::is_focus_assist_quiet_time(query_user_notification_state())
}

/// Checks whether the island should yield to the current foreground fullscreen app or projection.
#[cfg(windows)]
pub fn should_yield_to_fullscreen(
    island_hwnd: HWND,
    behavior: FullscreenBehavior,
    target_monitor: Option<HMONITOR>,
) -> bool {
    if behavior == FullscreenBehavior::AlwaysShow {
        return false;
    }

    let island_monitor = target_monitor
        .unwrap_or_else(|| unsafe { MonitorFromWindow(island_hwnd, MONITOR_DEFAULTTONEAREST) });

    let quns = query_user_notification_state();

    let fg = unsafe { GetForegroundWindow() };
    let mut fg_class: Option<String> = None;
    let mut fg_proc: Option<String> = None;
    let mut access_denied = false;
    let mut covering_same_monitor = false;
    let mut is_own_overlay = false;

    if !fg.is_invalid()
        && fg != unsafe { GetShellWindow() }
        && fg != unsafe { GetDesktopWindow() }
        && unsafe { IsWindowVisible(fg).as_bool() }
        && !unsafe { IsIconic(fg).as_bool() }
    {
        let mut pid = 0u32;
        unsafe { GetWindowThreadProcessId(fg, Some(&mut pid)) };
        if pid == std::process::id() {
            is_own_overlay = true;
        } else if pid != 0 {
            let mut class_buf = [0u16; 256];
            let len = unsafe { GetClassNameW(fg, &mut class_buf) };
            let class_name = if len > 0 {
                utf16_slice_to_string(&class_buf[..len as usize])
            } else {
                String::new()
            };

            let is_shell = is_shell_window_class(&class_name);
            if !is_shell {
                let (proc_name, denied) = query_process_image_name(pid);
                fg_proc = proc_name;
                access_denied = denied;
                fg_class = Some(class_name);

                let style = unsafe { GetWindowLongPtrW(fg, GWL_STYLE) };
                let has_caption = (style & (WS_CAPTION.0 as isize)) == (WS_CAPTION.0 as isize);
                let mut wr = RECT::default();
                let fg_mon = unsafe { MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST) };
                let same_mon = !island_monitor.is_invalid() && fg_mon == island_monitor;

                if same_mon && unsafe { GetWindowRect(fg, &mut wr) }.is_ok() {
                    let mut mi = MONITORINFO {
                        cbSize: std::mem::size_of::<MONITORINFO>() as u32,
                        ..Default::default()
                    };
                    if unsafe { GetMonitorInfoW(fg_mon, &mut mi).as_bool() } {
                        let mr = mi.rcMonitor;
                        let covers_monitor = mr.right > mr.left
                            && mr.bottom > mr.top
                            && wr.left <= mr.left + 1
                            && wr.top <= mr.top + 1
                            && wr.right >= mr.right - 1
                            && wr.bottom >= mr.bottom - 1;
                        if covers_monitor
                            && (!has_caption
                                || quns == Some(UserNotificationState::RunningD3dFullScreen))
                        {
                            covering_same_monitor = true;
                        }
                    }
                }
            }
        }
    }

    evaluate_fullscreen_yield(&FullscreenDecisionInput {
        behavior,
        quns,
        is_screenshot_overlay: is_own_overlay,
        is_covering_same_monitor: covering_same_monitor,
        fg_process_name: fg_proc.as_deref(),
        fg_class_name: fg_class.as_deref(),
        fg_process_access_denied: access_denied,
    })
}

#[cfg(windows)]
fn query_process_image_name(pid: u32) -> (Option<String>, bool) {
    let proc_handle = match unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) } {
        Ok(h) => h,
        Err(e) => {
            let denied = e.code() == ERROR_ACCESS_DENIED.to_hresult();
            return (None, denied);
        }
    };

    let mut buf = [0u16; 512];
    let mut size = buf.len() as u32;
    let ok = unsafe {
        QueryFullProcessImageNameW(
            proc_handle,
            PROCESS_NAME_WIN32,
            PWSTR(buf.as_mut_ptr()),
            &mut size,
        )
    }
    .is_ok();
    let _ = unsafe { CloseHandle(proc_handle) };

    if ok && size > 0 {
        (Some(utf16_slice_to_string(&buf[..size as usize])), false)
    } else {
        (None, false)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn recognizes_all_windows_shell_window_classes() {
        assert_eq!(SHELL_CLASS_NAMES.len(), 10);
        for &class_name in SHELL_CLASS_NAMES {
            assert!(
                is_shell_window_class(class_name),
                "expected {class_name} to be classified as shell window"
            );
        }
    }

    #[test]
    fn excludes_non_shell_and_case_mismatched_classes() {
        for class_name in [
            "",
            "UnrealWindow",
            "Chrome_WidgetWin_1",
            "UnityWndClass",
            "progman",
            "Shell_TrayWnd ",
        ] {
            assert!(
                !is_shell_window_class(class_name),
                "did not expect {class_name:?} to match shell class list"
            );
        }
    }
}
