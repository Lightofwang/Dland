//! Windows DPAPI per-user encryption helper for clipboard & file shelf persistence.
//!
//! Uses `CryptProtectData` / `CryptUnprotectData` with `CRYPTPROTECT_UI_FORBIDDEN` and an
//! application-specific entropy tag so encrypted history files on disk (`shelf.bin`) can only
//! be decrypted by the same Windows user account on the same machine.

use windows::Win32::Foundation::{HLOCAL, LocalFree};
use windows::Win32::Security::Cryptography::{
    CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData, CryptUnprotectData,
};
use windows::core::PCWSTR;

use crate::Win32Error;

struct LocalBlobGuard(*mut u8);

impl Drop for LocalBlobGuard {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                let _ = LocalFree(Some(HLOCAL(self.0.cast())));
            }
        }
    }
}

/// Encrypts `plaintext` for the current Windows user with optional `entropy`.
pub fn protect_bytes(plaintext: &[u8], entropy: &[u8]) -> Result<Vec<u8>, Win32Error> {
    let data_in = CRYPT_INTEGER_BLOB {
        cbData: u32::try_from(plaintext.len())
            .map_err(|_| Win32Error::Api("DPAPI plaintext too large".into()))?,
        pbData: plaintext.as_ptr().cast_mut(),
    };
    let entropy_blob = CRYPT_INTEGER_BLOB {
        cbData: u32::try_from(entropy.len())
            .map_err(|_| Win32Error::Api("DPAPI entropy too large".into()))?,
        pbData: entropy.as_ptr().cast_mut(),
    };
    let entropy_opt = if entropy.is_empty() {
        None
    } else {
        Some(&entropy_blob as *const CRYPT_INTEGER_BLOB)
    };

    let mut data_out = CRYPT_INTEGER_BLOB::default();
    unsafe {
        CryptProtectData(
            &data_in,
            PCWSTR::null(),
            entropy_opt,
            None,
            None,
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut data_out,
        )
    }
    .map_err(|e| Win32Error::Api(format!("CryptProtectData: {e}")))?;

    let _guard = LocalBlobGuard(data_out.pbData);
    if data_out.pbData.is_null() || data_out.cbData == 0 {
        return Ok(Vec::new());
    }
    let slice = unsafe { std::slice::from_raw_parts(data_out.pbData, data_out.cbData as usize) };
    Ok(slice.to_vec())
}

/// Decrypts `ciphertext` previously protected with [`protect_bytes`] and the same `entropy`.
pub fn unprotect_bytes(ciphertext: &[u8], entropy: &[u8]) -> Result<Vec<u8>, Win32Error> {
    if ciphertext.is_empty() {
        return Ok(Vec::new());
    }
    let data_in = CRYPT_INTEGER_BLOB {
        cbData: u32::try_from(ciphertext.len())
            .map_err(|_| Win32Error::Api("DPAPI ciphertext too large".into()))?,
        pbData: ciphertext.as_ptr().cast_mut(),
    };
    let entropy_blob = CRYPT_INTEGER_BLOB {
        cbData: u32::try_from(entropy.len())
            .map_err(|_| Win32Error::Api("DPAPI entropy too large".into()))?,
        pbData: entropy.as_ptr().cast_mut(),
    };
    let entropy_opt = if entropy.is_empty() {
        None
    } else {
        Some(&entropy_blob as *const CRYPT_INTEGER_BLOB)
    };

    let mut data_out = CRYPT_INTEGER_BLOB::default();
    unsafe {
        CryptUnprotectData(
            &data_in,
            None,
            entropy_opt,
            None,
            None,
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut data_out,
        )
    }
    .map_err(|e| Win32Error::Api(format!("CryptUnprotectData: {e}")))?;

    let _guard = LocalBlobGuard(data_out.pbData);
    if data_out.pbData.is_null() || data_out.cbData == 0 {
        return Ok(Vec::new());
    }
    let slice = unsafe { std::slice::from_raw_parts(data_out.pbData, data_out.cbData as usize) };
    Ok(slice.to_vec())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dpapi_round_trips_utf8_payload_with_entropy() {
        let plain = "DLAND 剪贴板加密测试 2026".as_bytes();
        let entropy = b"DLAND-SHELF-V1";
        let cipher = protect_bytes(plain, entropy).expect("DPAPI protect should succeed");
        assert_ne!(cipher.as_slice(), plain);
        let decoded = unprotect_bytes(&cipher, entropy).expect("DPAPI unprotect should succeed");
        assert_eq!(decoded.as_slice(), plain);
        assert!(unprotect_bytes(&cipher, b"WRONG-ENTROPY").is_err());
    }
}
