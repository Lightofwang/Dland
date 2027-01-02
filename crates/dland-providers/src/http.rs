//! Minimal zero-dependency HTTPS GET client built on Windows inbox `WinHTTP`.
//!
//! Strictly opt-in: callers only invoke [`win32::http_get_text`] when the user has enabled
//! online features (`config.weather_enabled` or `config.lyrics_enabled`).

use std::net::{Ipv4Addr, Ipv6Addr};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

/// Cooperative cancellation token shared across background HTTP and location-resolution tasks.
///
/// Supports parent-child hierarchies via [`CancelToken::child`]: cancelling a parent
/// automatically cancels all descendants, while cancelling a child does not affect its parent.
#[derive(Debug, Clone, Default)]
pub struct CancelToken {
    cancelled: Arc<AtomicBool>,
    parent: Option<Arc<CancelToken>>,
}

impl CancelToken {
    pub fn new() -> Self {
        Self {
            cancelled: Arc::new(AtomicBool::new(false)),
            parent: None,
        }
    }

    pub fn child(&self) -> Self {
        Self {
            cancelled: Arc::new(AtomicBool::new(false)),
            parent: Some(Arc::new(self.clone())),
        }
    }

    pub fn cancel(&self) {
        self.cancelled.store(true, Ordering::Release);
    }

    pub fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::Acquire)
            || self.parent.as_ref().is_some_and(|p| p.is_cancelled())
    }
}

/// Tracks a total wall-clock timeout budget for a single HTTP request so that multi-phase
/// WinHTTP timeouts (`resolve`, `connect`, `send`, `receive`) cannot stack past the total cap.
#[derive(Debug, Clone, Copy)]
pub struct WallClockBudget {
    deadline: Instant,
}

impl WallClockBudget {
    pub fn new(total_timeout_ms: u64) -> Self {
        let clamped = total_timeout_ms.clamp(200, 15_000);
        Self {
            deadline: Instant::now() + Duration::from_millis(clamped),
        }
    }

    pub fn remaining(&self) -> Option<Duration> {
        let now = Instant::now();
        (self.deadline > now).then(|| self.deadline.saturating_duration_since(now))
    }

    pub fn remaining_ms(&self) -> Option<i32> {
        let rem = self.remaining()?;
        let ms = rem.as_millis().clamp(1, i32::MAX as u128) as i32;
        Some(ms)
    }

    /// Splits the remaining wall-clock budget across `(resolve, connect, send, receive)`
    /// milliseconds so `resolve + connect + send <= remaining` and `receive <= remaining`.
    pub fn send_phase_timeouts_ms(&self) -> Option<(i32, i32, i32, i32)> {
        let rem = self.remaining_ms()?;
        let resolve = ((rem as i64 * 30) / 100).clamp(1, rem as i64) as i32;
        let connect = ((rem as i64 * 40) / 100).clamp(1, rem as i64) as i32;
        let send = (rem - resolve - connect).max(1).min(rem);
        Some((resolve, connect, send, rem))
    }
}

/// Parsed HTTPS URL components validated before handing to WinHTTP.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ParsedUrl {
    pub https: bool,
    pub host: String,
    pub port: u16,
    pub path_and_query: String,
}

fn is_disallowed_ipv4(ip: Ipv4Addr) -> bool {
    let octets = ip.octets();
    let is_cgnat = octets[0] == 100 && (octets[1] & 0b1100_0000) == 64;
    ip.is_loopback()
        || ip.is_private()
        || ip.is_link_local()
        || ip.is_unspecified()
        || ip.is_broadcast()
        || ip.is_multicast()
        || is_cgnat
}

fn is_disallowed_ipv6(ip: Ipv6Addr) -> bool {
    let seg0 = ip.segments()[0];
    let is_unique_local = (seg0 & 0xfe00) == 0xfc00;
    let is_link_local = (seg0 & 0xffc0) == 0xfe80;
    if ip.is_loopback()
        || ip.is_unspecified()
        || ip.is_multicast()
        || is_unique_local
        || is_link_local
    {
        return true;
    }
    if let Some(v4) = ip.to_ipv4_mapped() {
        return is_disallowed_ipv4(v4);
    }
    if let Some(v4) = ip.to_ipv4() {
        return is_disallowed_ipv4(v4);
    }
    false
}

fn parse_port(port_str: &str) -> Option<u16> {
    if port_str.is_empty() || !port_str.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    let port = port_str.parse::<u16>().ok()?;
    (port != 0).then_some(port)
}

fn is_valid_public_hostname(host: &str) -> bool {
    if host.is_empty() || host.len() > 253 {
        return false;
    }
    let lower = host.to_ascii_lowercase();
    if lower == "localhost" || lower.ends_with(".localhost") {
        return false;
    }
    if let Ok(ip) = host.parse::<Ipv4Addr>() {
        return !is_disallowed_ipv4(ip);
    }

    let mut label_count = 0usize;
    let mut last_label = "";
    for label in host.split('.') {
        if label.is_empty() || label.len() > 63 {
            return false;
        }
        let bytes = label.as_bytes();
        if bytes[0] == b'-' || bytes[bytes.len() - 1] == b'-' {
            return false;
        }
        if !bytes
            .iter()
            .all(|b| b.is_ascii_alphanumeric() || *b == b'-')
        {
            return false;
        }
        label_count += 1;
        last_label = label;
    }

    // Require a multi-label public DNS name and reject all-numeric final labels
    // (blocks short-form/octal/decimal IPv4 literals like `127.1` or `0177.0.0.1`).
    label_count >= 2 && !last_label.bytes().all(|b| b.is_ascii_digit())
}

/// Parses and validates an `https://` URL without pulling in any external URL crate.
///
/// Rejects cleartext `http://`, control characters, whitespace, `#` fragments,
/// userinfo (`@`), `?` in authority, invalid hostnames, and loopback/private/link-local
/// IP literals.
pub fn parse_http_url(url: &str) -> Option<ParsedUrl> {
    if url.bytes().any(|b| b < 0x20 || b == 0x7F || b == b'#')
        || url.chars().any(char::is_whitespace)
    {
        return None;
    }

    let rest = url.strip_prefix("https://")?;

    let (authority, path_and_query) = match rest.find('/') {
        Some(idx) => (&rest[..idx], rest[idx..].to_string()),
        None => (rest, "/".to_string()),
    };
    if authority.is_empty() || authority.contains('@') || authority.contains('?') {
        return None;
    }

    let (host, port) = if let Some(after_open) = authority.strip_prefix('[') {
        let close_idx = after_open.find(']')?;
        let ipv6_str = &after_open[..close_idx];
        let remainder = &after_open[close_idx + 1..];
        let port = if remainder.is_empty() {
            443
        } else {
            let port_str = remainder.strip_prefix(':')?;
            parse_port(port_str)?
        };
        let ip = ipv6_str.parse::<Ipv6Addr>().ok()?;
        if is_disallowed_ipv6(ip) {
            return None;
        }
        (ipv6_str.to_string(), port)
    } else if let Some((h, p_str)) = authority.rsplit_once(':') {
        if h.contains(':') {
            return None;
        }
        let port = parse_port(p_str)?;
        if !is_valid_public_hostname(h) {
            return None;
        }
        (h.to_string(), port)
    } else {
        if !is_valid_public_hostname(authority) {
            return None;
        }
        (authority.to_string(), 443)
    };

    Some(ParsedUrl {
        https: true,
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
    use std::fs::File;
    use std::io::Write;
    use std::path::Path;
    use std::sync::OnceLock;
    use std::sync::atomic::{AtomicBool, Ordering};

    use windows::Win32::Networking::WinHttp::{
        WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_ADDREQ_FLAG_ADD, WINHTTP_FLAG_SECURE,
        WINHTTP_OPTION_REDIRECT_POLICY, WINHTTP_OPTION_REDIRECT_POLICY_NEVER,
        WINHTTP_QUERY_CONTENT_LENGTH, WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_QUERY_LOCATION,
        WINHTTP_QUERY_STATUS_CODE, WinHttpAddRequestHeaders, WinHttpCloseHandle, WinHttpConnect,
        WinHttpOpen, WinHttpOpenRequest, WinHttpQueryDataAvailable, WinHttpQueryHeaders,
        WinHttpReadData, WinHttpReceiveResponse, WinHttpSendRequest, WinHttpSetOption,
        WinHttpSetTimeouts,
    };
    use windows::core::{PCWSTR, w};

    use super::{CancelToken, WallClockBudget, parse_http_url};

    const MAX_RESPONSE_BYTES: usize = 2 * 1024 * 1024;
    const READ_BUFFER_BYTES: usize = 16 * 1024;
    const DOWNLOAD_BUFFER_BYTES: usize = 32 * 1024;

    struct SharedSession(*mut c_void);

    // SAFETY: A process-wide WinHTTP session handle is safe to share across threads for
    // concurrent `WinHttpConnect` calls as long as it is never closed while requests are active.
    unsafe impl Send for SharedSession {}
    unsafe impl Sync for SharedSession {}

    fn shared_session() -> Result<*mut c_void, String> {
        static SESSION: OnceLock<Option<SharedSession>> = OnceLock::new();
        SESSION
            .get_or_init(|| {
                let ua = to_wide_null(&format!(
                    "DLAND/{} (Windows)",
                    dland_core::version::APP_VERSION
                ));
                let handle = unsafe {
                    WinHttpOpen(
                        PCWSTR(ua.as_ptr()),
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

    fn query_status_code(req: *mut c_void) -> u32 {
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
        status_code
    }

    fn query_header_string(req: *mut c_void, query_flag: u32) -> Option<String> {
        let mut len_bytes: u32 = 0;
        let _ = unsafe {
            WinHttpQueryHeaders(
                req,
                query_flag,
                PCWSTR::null(),
                None,
                &mut len_bytes,
                std::ptr::null_mut(),
            )
        };
        if !(2..=16 * 1024).contains(&len_bytes) {
            return None;
        }
        let mut buf = vec![0u16; (len_bytes as usize).div_ceil(2)];
        let mut actual_bytes = (buf.len() * 2) as u32;
        unsafe {
            WinHttpQueryHeaders(
                req,
                query_flag,
                PCWSTR::null(),
                Some(buf.as_mut_ptr().cast()),
                &mut actual_bytes,
                std::ptr::null_mut(),
            )
        }
        .ok()?;
        let wchar_len = (actual_bytes as usize / 2).min(buf.len());
        let trimmed = String::from_utf16_lossy(&buf[..wchar_len])
            .trim_end_matches('\0')
            .trim()
            .to_string();
        (!trimmed.is_empty()).then_some(trimmed)
    }

    /// Performs a bounded HTTPS GET request using a shared Windows inbox WinHTTP session
    /// with automatic redirects disabled, per-request total wall-clock budget (clamped to 1–15s),
    /// and a 2 MiB response cap. Returns UTF-8 body text on HTTP 2xx.
    pub fn http_get_text(url: &str, timeout_ms: i32) -> Result<String, String> {
        http_get_text_with_headers(url, timeout_ms, None)
    }

    /// Same as [`http_get_text`] with optional extra HTTP request headers (`"Header: Value\r\n"`).
    pub fn http_get_text_with_headers(
        url: &str,
        timeout_ms: i32,
        extra_headers: Option<&str>,
    ) -> Result<String, String> {
        http_get_text_cancellable(url, timeout_ms.clamp(1_000, 15_000), extra_headers, None)
    }

    /// Same as [`http_get_text_with_headers`] with cooperative cancellation via [`CancelToken`]
    /// and a strict total wall-clock timeout budget across all WinHTTP phases.
    pub fn http_get_text_cancellable(
        url: &str,
        total_timeout_ms: i32,
        extra_headers: Option<&str>,
        cancel: Option<&CancelToken>,
    ) -> Result<String, String> {
        let is_cancelled = || cancel.is_some_and(CancelToken::is_cancelled);
        if is_cancelled() {
            return Err("cancelled".into());
        }
        let parsed = parse_http_url(url).ok_or_else(|| "invalid or non-HTTPS URL".to_string())?;
        if !parsed.https {
            return Err("HTTPS required".into());
        }
        let budget = WallClockBudget::new(total_timeout_ms.max(200) as u64);
        let session = shared_session()?;

        if is_cancelled() {
            return Err("cancelled".into());
        }
        let host_w = to_wide_null(&parsed.host);
        let conn = unsafe { WinHttpConnect(session, PCWSTR(host_w.as_ptr()), parsed.port, 0) };
        if conn.is_null() {
            return Err("WinHttpConnect failed".into());
        }
        let _c_guard = HInternetGuard(conn);

        if is_cancelled() {
            return Err("cancelled".into());
        }
        let path_w = to_wide_null(&parsed.path_and_query);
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
                WINHTTP_FLAG_SECURE,
            )
        };
        if req.is_null() {
            return Err("WinHttpOpenRequest failed".into());
        }
        let _r_guard = HInternetGuard(req);
        let redirect_policy = WINHTTP_OPTION_REDIRECT_POLICY_NEVER.to_ne_bytes();
        unsafe {
            WinHttpSetOption(
                Some(req.cast_const()),
                WINHTTP_OPTION_REDIRECT_POLICY,
                Some(&redirect_policy),
            )
        }
        .map_err(|e| format!("WinHttpSetOption(REDIRECT_POLICY): {e}"))?;

        let (resolve_ms, connect_ms, send_ms, recv_ms) = budget
            .send_phase_timeouts_ms()
            .ok_or_else(|| "request timed out".to_string())?;
        unsafe {
            let _ = WinHttpSetTimeouts(req, resolve_ms, connect_ms, send_ms, recv_ms);
        }

        if let Some(headers) = extra_headers.filter(|h| !h.is_empty()) {
            let hdr_w: Vec<u16> = headers.encode_utf16().collect();
            unsafe { WinHttpAddRequestHeaders(req, &hdr_w, WINHTTP_ADDREQ_FLAG_ADD) }
                .map_err(|e| format!("WinHttpAddRequestHeaders: {e}"))?;
        }

        if is_cancelled() {
            return Err("cancelled".into());
        }
        unsafe { WinHttpSendRequest(req, None, None, 0, 0, 0) }
            .map_err(|e| format!("WinHttpSendRequest: {e}"))?;

        if is_cancelled() {
            return Err("cancelled".into());
        }
        let recv_rem = budget
            .remaining_ms()
            .ok_or_else(|| "request timed out".to_string())?;
        unsafe {
            let _ = WinHttpSetTimeouts(req, recv_rem, recv_rem, recv_rem, recv_rem);
        }
        unsafe { WinHttpReceiveResponse(req, std::ptr::null_mut()) }
            .map_err(|e| format!("WinHttpReceiveResponse: {e}"))?;

        let status_code = query_status_code(req);
        if !(200..300).contains(&status_code) {
            return Err(format!("HTTP {status_code}"));
        }

        let mut body = Vec::new();
        let mut chunk = [0u8; READ_BUFFER_BYTES];
        loop {
            if is_cancelled() {
                return Err("cancelled".into());
            }
            let read_rem = budget
                .remaining_ms()
                .ok_or_else(|| "request timed out".to_string())?;
            unsafe {
                let _ = WinHttpSetTimeouts(req, read_rem, read_rem, read_rem, read_rem);
            }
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

    /// Streams an HTTPS download to `dest_path`, manually following up to `max_redirects` HTTP 3xx
    /// redirects while validating every hop via `validate_hop`.
    ///
    /// Automatic WinHTTP redirects remain disabled (`WINHTTP_OPTION_REDIRECT_POLICY_NEVER`) so
    /// untrusted redirect targets are rejected before opening any connection to them.
    #[allow(clippy::too_many_arguments)]
    pub fn http_download_file_validated<V, P>(
        initial_url: &str,
        dest_path: &Path,
        timeout_ms: i32,
        max_bytes: u64,
        max_redirects: usize,
        cancel_flag: &AtomicBool,
        validate_hop: V,
        mut on_progress: P,
    ) -> Result<u64, String>
    where
        V: Fn(&str) -> Result<(), String>,
        P: FnMut(u64, u64),
    {
        let session = shared_session()?;
        let t = timeout_ms.clamp(2_000, 30_000);
        let mut current_url = initial_url.to_string();

        for hop in 0..=max_redirects {
            if cancel_flag.load(Ordering::Relaxed) {
                return Err("cancelled".into());
            }
            validate_hop(&current_url)?;
            let parsed = parse_http_url(&current_url)
                .ok_or_else(|| "invalid or non-HTTPS URL".to_string())?;
            if !parsed.https {
                return Err("HTTPS required".into());
            }

            let host_w = to_wide_null(&parsed.host);
            let conn = unsafe { WinHttpConnect(session, PCWSTR(host_w.as_ptr()), parsed.port, 0) };
            if conn.is_null() {
                return Err("WinHttpConnect failed".into());
            }
            let _c_guard = HInternetGuard(conn);

            let path_w = to_wide_null(&parsed.path_and_query);
            let req = unsafe {
                WinHttpOpenRequest(
                    conn,
                    w!("GET"),
                    PCWSTR(path_w.as_ptr()),
                    PCWSTR::null(),
                    PCWSTR::null(),
                    std::ptr::null(),
                    WINHTTP_FLAG_SECURE,
                )
            };
            if req.is_null() {
                return Err("WinHttpOpenRequest failed".into());
            }
            let _r_guard = HInternetGuard(req);
            let redirect_policy = WINHTTP_OPTION_REDIRECT_POLICY_NEVER.to_ne_bytes();
            unsafe {
                WinHttpSetOption(
                    Some(req.cast_const()),
                    WINHTTP_OPTION_REDIRECT_POLICY,
                    Some(&redirect_policy),
                )
            }
            .map_err(|e| format!("WinHttpSetOption(REDIRECT_POLICY): {e}"))?;
            unsafe {
                let _ = WinHttpSetTimeouts(req, t, t, t, t);
            }

            unsafe { WinHttpSendRequest(req, None, None, 0, 0, 0) }
                .map_err(|e| format!("WinHttpSendRequest: {e}"))?;
            unsafe { WinHttpReceiveResponse(req, std::ptr::null_mut()) }
                .map_err(|e| format!("WinHttpReceiveResponse: {e}"))?;

            let status_code = query_status_code(req);
            if matches!(status_code, 301 | 302 | 303 | 307 | 308) {
                if hop >= max_redirects {
                    return Err("too many redirects".into());
                }
                let loc = query_header_string(req, WINHTTP_QUERY_LOCATION)
                    .ok_or_else(|| format!("HTTP {status_code} missing Location header"))?;
                current_url = loc;
                continue;
            }
            if !(200..300).contains(&status_code) {
                return Err(format!("HTTP {status_code}"));
            }

            let total_bytes = query_header_string(req, WINHTTP_QUERY_CONTENT_LENGTH)
                .and_then(|s| s.parse::<u64>().ok())
                .unwrap_or(0);
            if total_bytes > max_bytes {
                return Err(format!(
                    "file exceeds max size ({total_bytes} > {max_bytes})"
                ));
            }

            if let Some(parent) = dest_path.parent() {
                let _ = std::fs::create_dir_all(parent);
            }
            let mut file =
                File::create(dest_path).map_err(|e| format!("create temp file failed: {e}"))?;
            let mut downloaded: u64 = 0;
            let mut chunk = [0u8; DOWNLOAD_BUFFER_BYTES];
            on_progress(0, total_bytes);

            loop {
                if cancel_flag.load(Ordering::Relaxed) {
                    drop(file);
                    let _ = std::fs::remove_file(dest_path);
                    return Err("cancelled".into());
                }
                let mut avail: u32 = 0;
                unsafe { WinHttpQueryDataAvailable(req, &mut avail) }
                    .map_err(|e| format!("WinHttpQueryDataAvailable: {e}"))?;
                if avail == 0 {
                    break;
                }
                let to_read = (avail as usize).min(chunk.len());
                let mut read: u32 = 0;
                unsafe {
                    WinHttpReadData(req, chunk.as_mut_ptr().cast(), to_read as u32, &mut read)
                }
                .map_err(|e| format!("WinHttpReadData: {e}"))?;
                if read == 0 {
                    break;
                }
                downloaded = downloaded.saturating_add(u64::from(read));
                if downloaded > max_bytes {
                    drop(file);
                    let _ = std::fs::remove_file(dest_path);
                    return Err("download exceeded maximum allowed size".into());
                }
                file.write_all(&chunk[..read as usize])
                    .map_err(|e| format!("write temp file failed: {e}"))?;
                on_progress(downloaded, total_bytes);
            }

            file.flush().map_err(|e| format!("flush failed: {e}"))?;
            return Ok(downloaded);
        }

        Err("too many redirects".into())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_https_urls_and_encodes_utf8_query() {
        let u = parse_http_url("https://api.open-meteo.com/v1/forecast?latitude=39.9").unwrap();
        assert!(u.https);
        assert_eq!(u.host, "api.open-meteo.com");
        assert_eq!(u.port, 443);
        assert_eq!(u.path_and_query, "/v1/forecast?latitude=39.9");

        // All existing HTTPS provider endpoints (including `@` in path for jsDelivr).
        let provider_urls = [
            "https://geocoding-api.open-meteo.com/v1/search?name=Beijing&count=1",
            "https://ipwho.is/",
            "https://ipapi.co/json/",
            "https://music.163.com/api/song/lyric?id=123&lv=1",
            "https://amll-ttml-db.gbclstudio.cn/ncm-lyrics/123.ttml",
            "https://cdn.jsdelivr.net/gh/amll-dev/amll-ttml-db@main/ncm-lyrics/123.ttml",
            "https://raw.githubusercontent.com/amll-dev/amll-ttml-db/main/ncm-lyrics/123.ttml",
            "https://lrclib.net/api/get?track_name=test&artist_name=artist",
        ];
        for url in provider_urls {
            let parsed = parse_http_url(url).unwrap_or_else(|| panic!("should accept {url}"));
            assert!(parsed.https);
            assert_eq!(parsed.port, 443);
        }

        let custom_port = parse_http_url("https://example.com:8443/api").unwrap();
        assert!(custom_port.https);
        assert_eq!(custom_port.host, "example.com");
        assert_eq!(custom_port.port, 8443);
        assert_eq!(custom_port.path_and_query, "/api");

        let public_ip = parse_http_url("https://1.1.1.1/dns-query").unwrap();
        assert_eq!(public_ip.host, "1.1.1.1");
        assert_eq!(public_ip.port, 443);

        let public_v6 = parse_http_url("https://[2606:4700:4700::1111]:8443/dns-query").unwrap();
        assert_eq!(public_v6.host, "2606:4700:4700::1111");
        assert_eq!(public_v6.port, 8443);

        assert_eq!(
            url_encode_component("周杰伦 晴天"),
            "%E5%91%A8%E6%9D%B0%E4%BC%A6%20%E6%99%B4%E5%A4%A9"
        );
    }

    #[test]
    fn rejects_cleartext_ssrf_and_malformed_urls() {
        let rejected = [
            // Cleartext and non-HTTPS schemes
            "http://example.com/",
            "http://ip-api.com/json/?lang=zh-CN",
            "http://127.0.0.1:8080/health",
            "ftp://example.com",
            // Control characters (CRLF, NUL, DEL, tabs)
            "https://user@example.com/a\r\nX-Test: 1",
            "https://example.com/a\r\nX-Test: 1",
            "https://example.com/path\nfoo",
            "https://example.com/path\0ignored",
            "https://example.com/path\x7f",
            "https://example.com/path\tbar",
            // Whitespace and fragments
            "https://exa mple.com/path",
            "https://example.com/pa th",
            " https://example.com/path",
            "https://example.com/path ",
            "https://example.com/path#frag",
            // Userinfo and invalid authority characters
            "https://user@example.com/path",
            "https://user:pass@example.com/path",
            "https://example.com?query=1",
            "https://example.com\\path",
            "https://exa_mple.com/path",
            "https://-example.com/path",
            "https://example-.com/path",
            // Empty labels, empty host, invalid ports
            "https:///path",
            "https://.example.com/path",
            "https://example.com./path",
            "https://a..b.com/path",
            "https://example.com:0/path",
            "https://example.com:+443/path",
            "https://example.com:abc/path",
            "https://example.com:/path",
            // Loopback, localhost, private, and link-local addresses
            "https://localhost/health",
            "https://LOCALHOST:8443/health",
            "https://sub.localhost/health",
            "https://127.0.0.1/health",
            "https://127.255.255.254:8443/health",
            "https://127.1/health",
            "https://0177.0.0.1/health",
            "https://2130706433/health",
            "https://0x7f000001/health",
            "https://10.0.0.1/internal",
            "https://172.16.0.1/internal",
            "https://172.31.255.255/internal",
            "https://192.168.1.1/internal",
            "https://169.254.169.254/latest/meta-data/",
            "https://0.0.0.0/",
            "https://[::1]/health",
            "https://[::1]:8443/health",
            "https://::1/health",
            "https://[::]/",
            "https://[::ffff:127.0.0.1]/health",
            "https://[::ffff:10.0.0.1]/internal",
            "https://[fe80::1]/",
            "https://[fc00::1]/",
            "https://[fd12:3456::1]/",
        ];

        for input in rejected {
            assert!(
                parse_http_url(input).is_none(),
                "expected parse_http_url to reject {input:?}"
            );
        }
    }

    #[test]
    fn cancel_token_propagates_parent_cancellation_without_cancelling_parent_from_child() {
        let parent = CancelToken::new();
        let child_a = parent.child();
        let child_b = parent.child();

        assert!(!parent.is_cancelled());
        assert!(!child_a.is_cancelled());
        assert!(!child_b.is_cancelled());

        child_a.cancel();
        assert!(child_a.is_cancelled());
        assert!(!parent.is_cancelled());
        assert!(!child_b.is_cancelled());

        parent.cancel();
        assert!(parent.is_cancelled());
        assert!(child_a.is_cancelled());
        assert!(child_b.is_cancelled());
    }

    #[test]
    fn wall_clock_budget_splits_send_phases_within_total_and_expires() {
        let budget = WallClockBudget::new(3_000);
        let (resolve, connect, send, recv) = budget.send_phase_timeouts_ms().unwrap();
        assert!(resolve >= 1 && connect >= 1 && send >= 1);
        assert!(resolve + connect + send <= recv);
        assert!(recv <= 3_000);

        let expired = WallClockBudget {
            deadline: Instant::now() - Duration::from_millis(10),
        };
        assert!(expired.remaining().is_none());
        assert!(expired.remaining_ms().is_none());
        assert!(expired.send_phase_timeouts_ms().is_none());
    }
}
