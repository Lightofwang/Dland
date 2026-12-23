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
    let Ok(current_exe) = std::env::current_exe() else {
        return false;
    };
    let current_norm = current_exe.to_string_lossy().to_ascii_lowercase();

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
    let mut value_type = REG_SZ;
    let query_len = unsafe {
        RegQueryValueExW(
            hkey,
            PCWSTR(val_wide.as_ptr()),
            None,
            Some(&mut value_type),
            None,
            Some(&mut size),
        )
    };
    let matched = if query_len.is_ok() && value_type == REG_SZ && size >= 2 {
        let mut buf = vec![0u8; size as usize];
        let status = unsafe {
            RegQueryValueExW(
                hkey,
                PCWSTR(val_wide.as_ptr()),
                None,
                Some(&mut value_type),
                Some(buf.as_mut_ptr()),
                Some(&mut size),
            )
        };
        if status.is_ok() {
            let word_count = (size as usize) / 2;
            let mut u16_buf = Vec::with_capacity(word_count);
            for &chunk in buf[..word_count * 2].as_chunks::<2>().0 {
                u16_buf.push(u16::from_le_bytes(chunk));
            }
            let raw = crate::utf16_slice_to_string(&u16_buf);
            let trimmed = raw.trim();
            let exe_part = if let Some(rest) = trimmed.strip_prefix('"') {
                rest.split('"').next().unwrap_or("")
            } else {
                trimmed.split_whitespace().next().unwrap_or("")
            };
            exe_part.to_ascii_lowercase() == current_norm
        } else {
            false
        }
    } else {
        false
    };
    let _ = unsafe { RegCloseKey(hkey) };
    matched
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
