//! Screenshot export: `CF_DIBV5` builder, filename templates, atomic file saving,
//! and (on Windows) WIC PNG/JPEG encoding, `CF_DIBV5`+`PNG` clipboard copy, and
//! Win32 Shell OLE file drag-out (`SHDoDragDrop`).

use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};

use dland_core::config::ScreenshotFormat;

use crate::CaptureError;

/// Size of Win32 `BITMAPV5HEADER` in bytes.
pub const BITMAPV5HEADER_SIZE: usize = 124;

/// Builds a standard bottom-up 32-bit `CF_DIBV5` payload (`BITMAPV5HEADER` + BGRA pixels)
/// compatible with WeChat, Office, Paint, browsers, and modern alpha-aware Win32 apps.
pub fn build_dibv5_payload(width: u32, height: u32, bgra: &[u8]) -> Option<Vec<u8>> {
    let row_bytes = (width as usize).checked_mul(4)?;
    let pixel_bytes = row_bytes.checked_mul(height as usize)?;
    if pixel_bytes == 0 || bgra.len() < pixel_bytes {
        return None;
    }

    let mut out = Vec::with_capacity(BITMAPV5HEADER_SIZE + pixel_bytes);
    let push_u32 = |v: &mut Vec<u8>, x: u32| v.extend_from_slice(&x.to_le_bytes());
    let push_i32 = |v: &mut Vec<u8>, x: i32| v.extend_from_slice(&x.to_le_bytes());
    let push_u16 = |v: &mut Vec<u8>, x: u16| v.extend_from_slice(&x.to_le_bytes());

    push_u32(&mut out, BITMAPV5HEADER_SIZE as u32); // bV5Size
    push_i32(&mut out, width as i32); // bV5Width
    push_i32(&mut out, height as i32); // bV5Height (positive = bottom-up)
    push_u16(&mut out, 1); // bV5Planes
    push_u16(&mut out, 32); // bV5BitCount
    push_u32(&mut out, 3); // bV5Compression = BI_BITFIELDS
    push_u32(&mut out, pixel_bytes as u32); // bV5SizeImage
    push_i32(&mut out, 3780); // bV5XPelsPerMeter (~96 DPI)
    push_i32(&mut out, 3780); // bV5YPelsPerMeter
    push_u32(&mut out, 0); // bV5ClrUsed
    push_u32(&mut out, 0); // bV5ClrImportant
    push_u32(&mut out, 0x00FF_0000); // bV5RedMask
    push_u32(&mut out, 0x0000_FF00); // bV5GreenMask
    push_u32(&mut out, 0x0000_00FF); // bV5BlueMask
    push_u32(&mut out, 0xFF00_0000); // bV5AlphaMask
    push_u32(&mut out, 0x7352_4742); // bV5CSType = LCS_sRGB ('sRGB')
    // bV5Endpoints (36 bytes) + Gamma R/G/B (12 bytes) + Intent/ProfileData/ProfileSize/Reserved (16 bytes) = 64 bytes
    out.resize(BITMAPV5HEADER_SIZE, 0);
    debug_assert_eq!(out.len(), BITMAPV5HEADER_SIZE);

    // Bottom-up pixel rows for universal Win32 clipboard compatibility.
    for row in (0..height as usize).rev() {
        let start = row * row_bytes;
        out.extend_from_slice(&bgra[start..start + row_bytes]);
    }
    Some(out)
}

/// Returns the file extension for a configured screenshot format.
pub fn format_extension(format: ScreenshotFormat) -> &'static str {
    match format {
        ScreenshotFormat::Png => "png",
        ScreenshotFormat::Jpeg => "jpg",
        ScreenshotFormat::WebP => "webp",
    }
}

/// Expands a filename template (e.g. `"DLAND_{YYYYMMDD}_{HHMMSS}"`) safely without path traversal.
#[allow(clippy::too_many_arguments)]
pub fn format_screenshot_filename(
    template: &str,
    format: ScreenshotFormat,
    year: i32,
    month: u32,
    day: u32,
    hour: u32,
    minute: u32,
    second: u32,
) -> String {
    let yyyy = format!("{year:04}");
    let mm = format!("{month:02}");
    let dd = format!("{day:02}");
    let hh = format!("{hour:02}");
    let min = format!("{minute:02}");
    let ss = format!("{second:02}");

    let raw = if template.trim().is_empty() {
        "DLAND_{YYYYMMDD}_{HHMMSS}"
    } else {
        template.trim()
    };

    let expanded = raw
        .replace("{YYYYMMDD}", &format!("{yyyy}{mm}{dd}"))
        .replace("{HHMMSS}", &format!("{hh}{min}{ss}"))
        .replace("{YYYY}", &yyyy)
        .replace("{MM}", &mm)
        .replace("{DD}", &dd)
        .replace("{HH}", &hh)
        .replace("{mm}", &min)
        .replace("{ss}", &ss);

    let sanitized: String = expanded
        .chars()
        .filter(|&c| {
            !matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*') && !c.is_control()
        })
        .collect();
    let base = sanitized.trim().trim_matches('.');
    let stem = if base.is_empty() {
        format!("DLAND_{yyyy}{mm}{dd}_{hh}{min}{ss}")
    } else {
        base.to_string()
    };

    let ext = format_extension(format);
    if stem.to_ascii_lowercase().ends_with(&format!(".{ext}")) {
        stem
    } else {
        format!("{stem}.{ext}")
    }
}

/// Default directory for user-saved screenshots (`~/Pictures/DLAND`).
pub fn default_screenshots_dir() -> PathBuf {
    if let Ok(profile) = std::env::var("USERPROFILE").or_else(|_| std::env::var("HOME")) {
        return PathBuf::from(profile).join("Pictures").join("DLAND");
    }
    std::env::temp_dir().join("DLAND").join("Screenshots")
}

/// Cache file path used when dragging the latest screenshot directly out of the Dynamic Island.
pub fn last_screenshot_cache_path() -> PathBuf {
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        return PathBuf::from(local)
            .join("DLAND")
            .join("cache")
            .join("DLAND_last_screenshot.png");
    }
    std::env::temp_dir().join("DLAND_last_screenshot.png")
}

/// Atomically writes bytes to `path` via a sibling `.tmp` file + `sync_all` + `rename`.
pub fn write_file_atomic(path: &Path, bytes: &[u8]) -> Result<(), CaptureError> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|e| CaptureError::Io(e.to_string()))?;
    }
    let tmp_name = format!(
        ".{}.tmp",
        path.file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("capture")
    );
    let tmp = path.with_file_name(tmp_name);
    {
        let mut f = fs::File::create(&tmp).map_err(|e| CaptureError::Io(e.to_string()))?;
        f.write_all(bytes)
            .map_err(|e| CaptureError::Io(e.to_string()))?;
        f.sync_all().map_err(|e| CaptureError::Io(e.to_string()))?;
    }
    fs::rename(&tmp, path).map_err(|e| CaptureError::Io(e.to_string()))?;
    Ok(())
}

#[cfg(windows)]
pub mod win32 {
    use std::path::{Path, PathBuf};
    use std::time::Duration;

    use dland_core::config::ScreenshotFormat;
    use windows::Win32::Foundation::{GlobalFree, HANDLE, HGLOBAL, HWND};
    use windows::Win32::Graphics::Imaging::{
        CLSID_WICImagingFactory, CLSID_WICJpegEncoder, CLSID_WICPngEncoder,
        GUID_WICPixelFormat32bppBGRA, IWICImagingFactory, WICBitmapEncoderNoCache,
    };
    use windows::Win32::System::Com::StructuredStorage::CreateStreamOnHGlobal;
    use windows::Win32::System::Com::{
        CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx,
        CoTaskMemFree, IDataObject,
    };
    use windows::Win32::System::DataExchange::{
        CloseClipboard, EmptyClipboard, OpenClipboard, RegisterClipboardFormatW, SetClipboardData,
    };
    use windows::Win32::System::Memory::{
        GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalSize, GlobalUnlock,
    };
    use windows::Win32::System::Ole::{CF_DIBV5, CF_UNICODETEXT, DROPEFFECT_COPY};
    use windows::Win32::UI::Shell::{
        ILCreateFromPathW, IShellFolder, SHBindToParent, SHDoDragDrop,
    };
    use windows::core::{PCWSTR, w};

    use crate::CaptureError;
    use crate::export::{build_dibv5_payload, format_screenshot_filename, write_file_atomic};

    fn to_wide_null(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    struct ClipboardGuard;
    impl Drop for ClipboardGuard {
        fn drop(&mut self) {
            unsafe {
                let _ = CloseClipboard();
            }
        }
    }

    fn open_clipboard_with_retry(owner: Option<HWND>) -> Result<ClipboardGuard, CaptureError> {
        for _ in 0..8 {
            if unsafe { OpenClipboard(owner) }.is_ok() {
                return Ok(ClipboardGuard);
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        Err(CaptureError::Clipboard(
            "OpenClipboard failed after retries".into(),
        ))
    }

    fn alloc_global_copy(bytes: &[u8]) -> Result<HGLOBAL, CaptureError> {
        let hmem = unsafe { GlobalAlloc(GMEM_MOVEABLE, bytes.len()) }
            .map_err(|e| CaptureError::Clipboard(format!("GlobalAlloc: {e}")))?;
        let ptr = unsafe { GlobalLock(hmem) };
        if ptr.is_null() {
            unsafe {
                let _ = GlobalFree(Some(hmem));
            }
            return Err(CaptureError::Clipboard("GlobalLock returned null".into()));
        }
        unsafe {
            std::ptr::copy_nonoverlapping(bytes.as_ptr(), ptr as *mut u8, bytes.len());
            let _ = GlobalUnlock(hmem);
        }
        Ok(hmem)
    }

    /// Encodes a 32-bit BGRA8 image into PNG or JPEG bytes using Windows Imaging Component (WIC).
    /// Note: WebP falls back to PNG if the system WebP WIC encoder is not installed.
    pub fn encode_image_wic(
        width: u32,
        height: u32,
        bgra: &[u8],
        format: ScreenshotFormat,
    ) -> Result<Vec<u8>, CaptureError> {
        let row_bytes = (width as usize)
            .checked_mul(4)
            .ok_or_else(|| CaptureError::Export("image width overflow".into()))?;
        let total = row_bytes
            .checked_mul(height as usize)
            .ok_or_else(|| CaptureError::Export("image size overflow".into()))?;
        if total == 0 || bgra.len() < total {
            return Err(CaptureError::Export(
                "empty or truncated BGRA buffer".into(),
            ));
        }

        let _ = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) };
        let factory: IWICImagingFactory =
            unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
                .map_err(|e| CaptureError::Export(format!("WIC factory: {e}")))?;

        let stream = unsafe { CreateStreamOnHGlobal(HGLOBAL::default(), true) }
            .map_err(|e| CaptureError::Export(format!("CreateStreamOnHGlobal: {e}")))?;

        let encoder_clsid = match format {
            ScreenshotFormat::Jpeg => CLSID_WICJpegEncoder,
            ScreenshotFormat::Png | ScreenshotFormat::WebP => CLSID_WICPngEncoder,
        };
        let encoder = unsafe { factory.CreateEncoder(&encoder_clsid, std::ptr::null()) }
            .map_err(|e| CaptureError::Export(format!("WIC CreateEncoder: {e}")))?;
        unsafe { encoder.Initialize(&stream, WICBitmapEncoderNoCache) }
            .map_err(|e| CaptureError::Export(format!("WIC Initialize: {e}")))?;

        let mut frame = None;
        let mut props = None;
        unsafe { encoder.CreateNewFrame(&mut frame, &mut props) }
            .map_err(|e| CaptureError::Export(format!("WIC CreateNewFrame: {e}")))?;
        let frame = frame.ok_or_else(|| CaptureError::Export("null WIC frame".into()))?;

        unsafe { frame.Initialize(props.as_ref()) }
            .map_err(|e| CaptureError::Export(format!("WIC frame.Initialize: {e}")))?;
        unsafe { frame.SetSize(width, height) }
            .map_err(|e| CaptureError::Export(format!("WIC frame.SetSize: {e}")))?;
        let mut pixel_fmt = GUID_WICPixelFormat32bppBGRA;
        unsafe { frame.SetPixelFormat(&mut pixel_fmt) }
            .map_err(|e| CaptureError::Export(format!("WIC frame.SetPixelFormat: {e}")))?;

        // Convert to tightly packed BGRA or RGB if encoder negotiated a different format,
        // or write directly when BGRA32 is accepted (PNG always accepts 32bppBGRA).
        let bitmap = unsafe {
            factory.CreateBitmapFromMemory(
                width,
                height,
                &GUID_WICPixelFormat32bppBGRA,
                row_bytes as u32,
                &bgra[..total],
            )
        }
        .map_err(|e| CaptureError::Export(format!("WIC CreateBitmapFromMemory: {e}")))?;

        unsafe { frame.WriteSource(&bitmap, std::ptr::null()) }
            .map_err(|e| CaptureError::Export(format!("WIC frame.WriteSource: {e}")))?;
        unsafe { frame.Commit() }
            .map_err(|e| CaptureError::Export(format!("WIC frame.Commit: {e}")))?;
        unsafe { encoder.Commit() }
            .map_err(|e| CaptureError::Export(format!("WIC encoder.Commit: {e}")))?;

        // Read back the HGLOBAL owned by the IStream.
        let hglobal = unsafe {
            windows::Win32::System::Com::StructuredStorage::GetHGlobalFromStream(&stream)
        }
        .map_err(|e| CaptureError::Export(format!("GetHGlobalFromStream: {e}")))?;
        let size = unsafe { GlobalSize(hglobal) };
        if size == 0 {
            return Err(CaptureError::Export("empty WIC output stream".into()));
        }
        let ptr = unsafe { GlobalLock(hglobal) };
        if ptr.is_null() {
            return Err(CaptureError::Export(
                "GlobalLock on WIC stream failed".into(),
            ));
        }
        let bytes = unsafe { std::slice::from_raw_parts(ptr as *const u8, size).to_vec() };
        unsafe {
            let _ = GlobalUnlock(hglobal);
        }
        Ok(bytes)
    }

    /// Copies a screenshot to the Windows clipboard in **both** `CF_DIBV5` and `"PNG"` formats
    /// inside a single atomic clipboard transaction.
    pub fn copy_image_to_clipboard(
        owner: Option<HWND>,
        width: u32,
        height: u32,
        bgra: &[u8],
        png_bytes: &[u8],
    ) -> Result<(), CaptureError> {
        let dib_bytes = build_dibv5_payload(width, height, bgra).ok_or_else(|| {
            CaptureError::Clipboard("invalid image dimensions for CF_DIBV5".into())
        })?;
        let png_fmt = unsafe { RegisterClipboardFormatW(w!("PNG")) };

        let _guard = open_clipboard_with_retry(owner)?;
        unsafe { EmptyClipboard() }
            .map_err(|e| CaptureError::Clipboard(format!("EmptyClipboard: {e}")))?;

        // 1. CF_DIBV5 (broad compatibility: WeChat, Paint, Office, legacy Win32)
        let h_dib = alloc_global_copy(&dib_bytes)?;
        if unsafe { SetClipboardData(CF_DIBV5.0 as u32, Some(HANDLE(h_dib.0))) }.is_err() {
            unsafe {
                let _ = GlobalFree(Some(h_dib));
            }
            return Err(CaptureError::Clipboard(
                "SetClipboardData(CF_DIBV5) failed".into(),
            ));
        }

        // 2. Registered "PNG" format (preserves lossless compression & full alpha in modern apps)
        if png_fmt != 0 && !png_bytes.is_empty() {
            let h_png = alloc_global_copy(png_bytes)?;
            if unsafe { SetClipboardData(png_fmt, Some(HANDLE(h_png.0))) }.is_err() {
                unsafe {
                    let _ = GlobalFree(Some(h_png));
                }
            }
        }

        Ok(())
    }

    /// Copies UTF-8 text (e.g. `#FA5151` from magnifier `C` key) to `CF_UNICODETEXT`.
    pub fn copy_text_to_clipboard(owner: Option<HWND>, text: &str) -> Result<(), CaptureError> {
        let wide = to_wide_null(text);
        let byte_slice =
            unsafe { std::slice::from_raw_parts(wide.as_ptr() as *const u8, wide.len() * 2) };

        let _guard = open_clipboard_with_retry(owner)?;
        unsafe { EmptyClipboard() }
            .map_err(|e| CaptureError::Clipboard(format!("EmptyClipboard: {e}")))?;

        let hmem = alloc_global_copy(byte_slice)?;
        if unsafe { SetClipboardData(CF_UNICODETEXT.0 as u32, Some(HANDLE(hmem.0))) }.is_err() {
            unsafe {
                let _ = GlobalFree(Some(hmem));
            }
            return Err(CaptureError::Clipboard(
                "SetClipboardData(CF_UNICODETEXT) failed".into(),
            ));
        }
        Ok(())
    }

    /// Encodes and atomically saves a screenshot to `dir` using `template` and current local time.
    pub fn save_screenshot_with_timestamp(
        dir: &Path,
        template: &str,
        format: ScreenshotFormat,
        width: u32,
        height: u32,
        bgra: &[u8],
    ) -> Result<(PathBuf, Vec<u8>), CaptureError> {
        let png_or_fmt = encode_image_wic(width, height, bgra, format)?;
        let st = unsafe { windows::Win32::System::SystemInformation::GetLocalTime() };
        let filename = format_screenshot_filename(
            template,
            format,
            st.wYear as i32,
            st.wMonth as u32,
            st.wDay as u32,
            st.wHour as u32,
            st.wMinute as u32,
            st.wSecond as u32,
        );
        let path = dir.join(filename);
        write_file_atomic(&path, &png_or_fmt)?;
        Ok((path, png_or_fmt))
    }

    /// Starts a native Windows Shell OLE file drag-out (`CF_HDROP` via `SHDoDragDrop`)
    /// so users can drag the screenshot capsule straight into WeChat, browsers, or Explorer.
    pub fn start_file_drag_out(owner: HWND, file_path: &Path) -> Result<(), CaptureError> {
        if !file_path.exists() {
            return Err(CaptureError::Io("drag source file does not exist".into()));
        }
        let wide = to_wide_null(&file_path.to_string_lossy());
        let pidl = unsafe { ILCreateFromPathW(PCWSTR(wide.as_ptr())) };
        if pidl.is_null() {
            return Err(CaptureError::Export("ILCreateFromPathW failed".into()));
        }

        struct PidlGuard(*mut windows::Win32::UI::Shell::Common::ITEMIDLIST);
        impl Drop for PidlGuard {
            fn drop(&mut self) {
                unsafe {
                    CoTaskMemFree(Some(self.0 as *const _));
                }
            }
        }
        let _pidl_guard = PidlGuard(pidl);

        let mut child_pidl: *mut windows::Win32::UI::Shell::Common::ITEMIDLIST =
            std::ptr::null_mut();
        let folder: IShellFolder = unsafe { SHBindToParent(pidl, Some(&mut child_pidl)) }
            .map_err(|e| CaptureError::Export(format!("SHBindToParent: {e}")))?;
        let child_slice = [child_pidl as *const _];
        let data_obj: IDataObject = unsafe { folder.GetUIObjectOf(owner, &child_slice, None) }
            .map_err(|e| CaptureError::Export(format!("IShellFolder::GetUIObjectOf: {e}")))?;

        let _ = unsafe { SHDoDragDrop(Some(owner), &data_obj, None, DROPEFFECT_COPY) };
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn builds_valid_bottom_up_dibv5_header_and_flips_rows() {
        // 2x2 BGRA: top row = red (0,0,255,255), bottom row = green (0,255,0,255)
        let bgra = vec![
            0, 0, 255, 255, 0, 0, 255, 255, // top row (y=0)
            0, 255, 0, 255, 0, 255, 0, 255, // bottom row (y=1)
        ];
        let dib = build_dibv5_payload(2, 2, &bgra).unwrap();
        assert_eq!(dib.len(), BITMAPV5HEADER_SIZE + 16);
        assert_eq!(u32::from_le_bytes(dib[0..4].try_into().unwrap()), 124);
        assert_eq!(i32::from_le_bytes(dib[4..8].try_into().unwrap()), 2);
        assert_eq!(i32::from_le_bytes(dib[8..12].try_into().unwrap()), 2);
        assert_eq!(u16::from_le_bytes(dib[14..16].try_into().unwrap()), 32);
        assert_eq!(u32::from_le_bytes(dib[16..20].try_into().unwrap()), 3); // BI_BITFIELDS
        // First stored row in bottom-up DIB is y=1 (green), second is y=0 (red).
        assert_eq!(&dib[124..128], &[0, 255, 0, 255]);
        assert_eq!(&dib[132..136], &[0, 0, 255, 255]);
    }

    #[test]
    fn formats_and_sanitizes_screenshot_filenames() {
        let name = format_screenshot_filename(
            "DLAND_{YYYYMMDD}_{HHMMSS}",
            ScreenshotFormat::Png,
            2026,
            12,
            23,
            8,
            5,
            9,
        );
        assert_eq!(name, "DLAND_20261223_080509.png");

        let traversal = format_screenshot_filename(
            "../../bad:name*?.jpg",
            ScreenshotFormat::Jpeg,
            2026,
            1,
            2,
            3,
            4,
            5,
        );
        assert!(!traversal.contains('/'));
        assert!(!traversal.contains(':'));
        assert!(traversal.ends_with(".jpg"));
    }
}
