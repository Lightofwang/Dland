//! Named mutex single-instance guard & cross-process activation wakeup.

use windows::Win32::Foundation::{
    CloseHandle, ERROR_ALREADY_EXISTS, GetLastError, HANDLE, LPARAM, WPARAM,
};
use windows::Win32::System::Threading::CreateMutexW;
use windows::Win32::UI::WindowsAndMessaging::{FindWindowW, PostMessageW, RegisterWindowMessageW};
use windows::core::PCWSTR;

use crate::{Win32Error, to_wide_null};

const MUTEX_NAME: &str = "Local\\DLAND.SingleInstance.v1";
const ACTIVATE_MSG_NAME: &str = "DLAND_ACTIVATE_INSTANCE";

/// Returns the registered window message ID sent when a second instance launches.
pub fn activate_message_id() -> u32 {
    let wide = to_wide_null(ACTIVATE_MSG_NAME);
    unsafe { RegisterWindowMessageW(PCWSTR(wide.as_ptr())) }
}

/// Holds the single-instance mutex for the lifetime of the primary process.
pub struct SingleInstanceGuard {
    handle: HANDLE,
}

impl SingleInstanceGuard {
    /// Acquires the single-instance mutex, or signals the existing window and returns `Ok(None)`.
    pub fn acquire_or_signal(window_class: &str) -> Result<Option<Self>, Win32Error> {
        let mutex_wide = to_wide_null(MUTEX_NAME);
        let handle = unsafe { CreateMutexW(None, true, PCWSTR(mutex_wide.as_ptr())) }
            .map_err(|e| Win32Error::Api(format!("CreateMutexW: {e}")))?;

        let last_err = unsafe { GetLastError() };
        if last_err == ERROR_ALREADY_EXISTS {
            let class_wide = to_wide_null(window_class);
            if let Ok(hwnd) = unsafe { FindWindowW(PCWSTR(class_wide.as_ptr()), None) }
                && !hwnd.is_invalid()
            {
                let msg = activate_message_id();
                if msg != 0 {
                    let _ = unsafe { PostMessageW(Some(hwnd), msg, WPARAM(0), LPARAM(0)) };
                }
            }
            let _ = unsafe { CloseHandle(handle) };
            return Ok(None);
        }

        Ok(Some(Self { handle }))
    }
}

impl Drop for SingleInstanceGuard {
    fn drop(&mut self) {
        if !self.handle.is_invalid() {
            let _ = unsafe { CloseHandle(self.handle) };
        }
    }
}
