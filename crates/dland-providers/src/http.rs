//! Minimal zero-dependency HTTP/HTTPS GET client built on Windows inbox `WinHTTP`.
//!
//! Strictly opt-in: callers only invoke [`win32::http_get_text`] when the user has enabled
//! online features (`config.weather_enabled` or `config.lyrics_enabled`).

/// Parsed HTTP(S) URL components validated before handing to WinHTTP.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ParsedUrl {
    pub https: bool,
    pub host: String,
    pub port: u16,
    pub path_and_query: String,
}

/// Parses an `http://` or `https://` URL without pulling in any external URL crate.
pub fn parse_http_url(url: &str) -> Option<ParsedUrl> {
    let trimmed = url.trim();
    let (https, rest) = if let Some(r) = trimmed.strip_prefix("https://") {
        (true, r)
    } else {
        (false, trimmed.strip_prefix("http://")?)
    };

    let (authority, path_and_query) = match rest.find('/') {
        Some(idx) => (&rest[..idx], rest[idx..].to_string()),
        None => (rest, "/".to_string()),
    };
    if authority.is_empty() {
        return None;
    }

    let (host, port) = if let Some((h, p_str)) = authority.rsplit_once(':') {
        if let Ok(port) = p_str.parse::<u16>() {
            (h.to_string(), port)
        } else {
            return None;
        }
    } else {
        (authority.to_string(), if https { 443 } else { 80 })
    };
    if host.is_empty() {
        return None;
    }

    Some(ParsedUrl {
        https,
        host,
        port,
        path_and_query,
    })
}

/// Percent-encodes a UTF-8 query parameter value per RFC 3986.
pub fn url_encode_component(input: &str) -> String {
    let mut out = String::with_capacity(input.len() * 2);
    for &b in input.as_bytes() {
        if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.' | b'~') {
            out.push(b as char);
        } else if b == b' ' {
            out.push_str("%20");
        } else {
            out.push('%');
            const HEX: &[u8; 16] = b"0123456789ABCDEF";
            out.push(HEX[(b >> 4) as usize] as char);
            out.push(HEX[(b & 0x0F) as usize] as char);
        }
    }
    out
}

#[cfg(windows)]
pub mod win32 {
    use std::ffi::c_void;
    use std::sync::OnceLock;

    use windows::Win32::Networking::WinHttp::{
        WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_FLAG_SECURE, WINHTTP_OPEN_REQUEST_FLAGS,
        WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_QUERY_STATUS_CODE, WinHttpCloseHandle, WinHttpConnect,
        WinHttpOpen, WinHttpOpenRequest, WinHttpQueryDataAvailable, WinHttpQueryHeaders,
        WinHttpReadData, WinHttpReceiveResponse, WinHttpSendRequest, WinHttpSetTimeouts,
    };
    use windows::core::{PCWSTR, w};

    use super::parse_http_url;

    const MAX_RESPONSE_BYTES: usize = 2 * 1024 * 1024;
    const READ_BUFFER_BYTES: usize = 16 * 1024;

    struct SharedSession(*mut c_void);

    // SAFETY: A process-wide WinHTTP session handle is safe to share across threads for
    // concurrent `WinHttpConnect` calls as long as it is never closed while requests are active.
    unsafe impl Send for SharedSession {}
    unsafe impl Sync for SharedSession {}

    fn shared_session() -> Result<*mut c_void, String> {
        static SESSION: OnceLock<Option<SharedSession>> = OnceLock::new();
        SESSION
            .get_or_init(|| {
                let handle = unsafe {
                    WinHttpOpen(
                        w!("DLAND/0.1 (Windows)"),
                        WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                        PCWSTR::null(),
                        PCWSTR::null(),
                        0,
                    )
                };
                if handle.is_null() {
                    None
                } else {
                    Some(SharedSession(handle))
                }
            })
            .as_ref()
            .map(|s| s.0)
            .ok_or_else(|| "WinHttpOpen failed".to_string())
    }

    struct HInternetGuard(*mut c_void);

    impl Drop for HInternetGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                unsafe {
                    let _ = WinHttpCloseHandle(self.0);
                }
            }
        }
    }

    fn to_wide_null(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    /// Performs a bounded HTTPS/HTTP GET request using a shared Windows inbox WinHTTP session
    /// with per-request timeouts (clamped to 1–15s) and a 2 MiB response cap. Returns UTF-8
    /// body text on HTTP 2xx.
    pub fn http_get_text(url: &str, timeout_ms: i32) -> Result<String, String> {
        let parsed = parse_http_url(url).ok_or_else(|| "invalid URL".to_string())?;
        let session = shared_session()?;
        let t = timeout_ms.clamp(1_000, 15_000);

        let host_w = to_wide_null(&parsed.host);
        let conn = unsafe { WinHttpConnect(session, PCWSTR(host_w.as_ptr()), parsed.port, 0) };
        if conn.is_null() {
            return Err("WinHttpConnect failed".into());
        }
        let _c_guard = HInternetGuard(conn);

        let path_w = to_wide_null(&parsed.path_and_query);
        let flags = if parsed.https {
            WINHTTP_FLAG_SECURE
        } else {
            WINHTTP_OPEN_REQUEST_FLAGS(0)
        };
        let referer_w = if parsed.host.eq_ignore_ascii_case("music.163.com")
            || parsed.host.to_ascii_lowercase().ends_with(".music.163.com")
        {
            Some(to_wide_null("https://music.163.com"))
        } else {
            None
        };
        let referer_ptr = referer_w
            .as_ref()
            .map_or(PCWSTR::null(), |w| PCWSTR(w.as_ptr()));
        let req = unsafe {
            WinHttpOpenRequest(
                conn,
                w!("GET"),
                PCWSTR(path_w.as_ptr()),
                PCWSTR::null(),
                referer_ptr,
                std::ptr::null(),
                flags,
            )
        };
        if req.is_null() {
            return Err("WinHttpOpenRequest failed".into());
        }
        let _r_guard = HInternetGuard(req);
        unsafe {
            let _ = WinHttpSetTimeouts(req, t, t, t, t);
        }

        unsafe { WinHttpSendRequest(req, None, None, 0, 0, 0) }
            .map_err(|e| format!("WinHttpSendRequest: {e}"))?;
        unsafe { WinHttpReceiveResponse(req, std::ptr::null_mut()) }
            .map_err(|e| format!("WinHttpReceiveResponse: {e}"))?;

        let mut status_code: u32 = 0;
        let mut status_len = std::mem::size_of::<u32>() as u32;
        unsafe {
            let _ = WinHttpQueryHeaders(
                req,
                WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                PCWSTR::null(),
                Some((&mut status_code as *mut u32).cast()),
                &mut status_len,
                std::ptr::null_mut(),
            );
        }
        if !(200..300).contains(&status_code) {
            return Err(format!("HTTP {status_code}"));
        }

        let mut body = Vec::new();
        let mut chunk = [0u8; READ_BUFFER_BYTES];
        loop {
            let mut avail: u32 = 0;
            unsafe { WinHttpQueryDataAvailable(req, &mut avail) }
                .map_err(|e| format!("WinHttpQueryDataAvailable: {e}"))?;
            if avail == 0 {
                break;
            }
            let remaining = MAX_RESPONSE_BYTES.saturating_sub(body.len());
            if remaining == 0 {
                break;
            }
            let to_read = (avail as usize).min(remaining).min(chunk.len());
            let mut read: u32 = 0;
            unsafe { WinHttpReadData(req, chunk.as_mut_ptr().cast(), to_read as u32, &mut read) }
                .map_err(|e| format!("WinHttpReadData: {e}"))?;
            if read == 0 {
                break;
            }
            body.extend_from_slice(&chunk[..read as usize]);
        }

        Ok(String::from_utf8_lossy(&body).into_owned())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_http_and_https_urls_and_encodes_utf8_query() {
        let u = parse_http_url("https://api.open-meteo.com/v1/forecast?latitude=39.9").unwrap();
        assert!(u.https);
        assert_eq!(u.host, "api.open-meteo.com");
        assert_eq!(u.port, 443);
        assert_eq!(u.path_and_query, "/v1/forecast?latitude=39.9");

        let custom = parse_http_url("http://127.0.0.1:8080/health").unwrap();
        assert!(!custom.https);
        assert_eq!(custom.host, "127.0.0.1");
        assert_eq!(custom.port, 8080);
        assert!(parse_http_url("ftp://example.com").is_none());

        assert_eq!(
            url_encode_component("周杰伦 晴天"),
            "%E5%91%A8%E6%9D%B0%E4%BC%A6%20%E6%99%B4%E5%A4%A9"
        );
    }
}
