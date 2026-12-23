//! Windows HKCU Run-key autostart registration for DLAND.

use windows::Win32::System::Registry::{
    HKEY, HKEY_CURRENT_USER, KEY_READ, KEY_WRITE, REG_SZ, RegCloseKey, RegDeleteValueW,
    RegOpenKeyExW, RegQueryValueExW, RegSetValueExW,
};
use windows::core::PCWSTR;

use crate::{Win32Error, to_wide_null};

const RUN_KEY_PATH: &str = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
const VALUE_NAME: &str = "DLAND";

pub fn is_enabled() -> bool {
    let key_wide = to_wide_null(RUN_KEY_PATH);
    let val_wide = to_wide_null(VALUE_NAME);
    let mut hkey = HKEY::default();
    if unsafe {
        RegOpenKeyExW(
            HKEY_CURRENT_USER,
            PCWSTR(key_wide.as_ptr()),
            None,
            KEY_READ,
            &mut hkey,
        )
    }
    .is_err()
    {
        return false;
    }
    let mut size = 0u32;
    let status = unsafe {
        RegQueryValueExW(
            hkey,
            PCWSTR(val_wide.as_ptr()),
            None,
            None,
            None,
            Some(&mut size),
        )
    };
    let _ = unsafe { RegCloseKey(hkey) };
    status.is_ok() && size > 0
}

pub fn set_enabled(enabled: bool) -> Result<(), Win32Error> {
    let key_wide = to_wide_null(RUN_KEY_PATH);
    let val_wide = to_wide_null(VALUE_NAME);
    let mut hkey = HKEY::default();
    unsafe {
        RegOpenKeyExW(
            HKEY_CURRENT_USER,
            PCWSTR(key_wide.as_ptr()),
            None,
            KEY_WRITE,
            &mut hkey,
        )
    }
    .ok()
    .map_err(|e| Win32Error::Api(format!("RegOpenKeyExW: {e}")))?;

    let result = if enabled {
        let exe = std::env::current_exe()?;
        let cmd = format!("\"{}\" --autostart", exe.display());
        let cmd_wide = to_wide_null(&cmd);
        let bytes = unsafe {
            std::slice::from_raw_parts(cmd_wide.as_ptr().cast::<u8>(), cmd_wide.len() * 2)
        };
        unsafe { RegSetValueExW(hkey, PCWSTR(val_wide.as_ptr()), None, REG_SZ, Some(bytes)) }
            .ok()
            .map_err(|e| Win32Error::Api(format!("RegSetValueExW: {e}")))
    } else {
        let _ = unsafe { RegDeleteValueW(hkey, PCWSTR(val_wide.as_ptr())) };
        Ok(())
    };

    let _ = unsafe { RegCloseKey(hkey) };
    result
}
