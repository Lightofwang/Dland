//! Windows HKCU Run-key autostart registration for DLAND.

#[cfg(windows)]
use windows::Win32::System::Registry::{
    HKEY, HKEY_CURRENT_USER, KEY_READ, KEY_WRITE, REG_SZ, RegCloseKey, RegDeleteValueW,
    RegOpenKeyExW, RegQueryValueExW, RegSetValueExW,
};
#[cfg(windows)]
use windows::core::PCWSTR;

#[cfg(windows)]
use crate::{Win32Error, to_wide_null};

#[cfg(windows)]
const RUN_KEY_PATH: &str = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
#[cfg(windows)]
const VALUE_NAME: &str = "DLAND";

/// Extracts the executable path from a Windows Run-key command line (quoted or unquoted).
pub fn extract_autostart_exe_path(raw: &str) -> &str {
    let trimmed = raw.trim();
    if let Some(rest) = trimmed.strip_prefix('"') {
        rest.split('"').next().unwrap_or("")
    } else {
        trimmed.split_whitespace().next().unwrap_or("")
    }
}

/// Checks whether a stored Run-key command line points to `current_exe_path` (ASCII case-insensitive).
pub fn autostart_value_matches_exe(raw: &str, current_exe_path: &str) -> bool {
    extract_autostart_exe_path(raw).eq_ignore_ascii_case(current_exe_path)
}

#[cfg(windows)]
pub fn is_enabled() -> bool {
    let Ok(current_exe) = std::env::current_exe() else {
        return false;
    };
    let current_exe_str = current_exe.to_string_lossy();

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
            autostart_value_matches_exe(&raw, &current_exe_str)
        } else {
            false
        }
    } else {
        false
    };
    let _ = unsafe { RegCloseKey(hkey) };
    matched
}

#[cfg(windows)]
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn extracts_quoted_and_unquoted_autostart_executable_paths() {
        assert_eq!(
            extract_autostart_exe_path(r#""C:\Program Files\DLAND\DLAND.exe" --autostart"#),
            r"C:\Program Files\DLAND\DLAND.exe"
        );
        assert_eq!(
            extract_autostart_exe_path(r#"  "C:\Users\Alice Smith\DLAND.exe"  "#),
            r"C:\Users\Alice Smith\DLAND.exe"
        );
        assert_eq!(
            extract_autostart_exe_path(r"C:\DLAND\DLAND.exe --autostart"),
            r"C:\DLAND\DLAND.exe"
        );
        assert_eq!(
            extract_autostart_exe_path(r"  C:\DLAND\DLAND.exe  "),
            r"C:\DLAND\DLAND.exe"
        );
        assert_eq!(extract_autostart_exe_path(r#""""#), "");
        assert_eq!(extract_autostart_exe_path("   "), "");
    }

    #[test]
    fn matches_autostart_value_case_insensitively() {
        let reg_val = r#""C:\Program Files\DLAND\DLAND.exe" --autostart"#;
        assert!(autostart_value_matches_exe(
            reg_val,
            r"c:\program files\dland\dland.exe"
        ));
        assert!(!autostart_value_matches_exe(reg_val, r"C:\Other\DLAND.exe"));
    }
}
