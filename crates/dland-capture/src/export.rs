//! Screenshot export: `CF_DIBV5` builder, filename templates, atomic file saving,
//! and (on Windows) WIC PNG/JPEG encoding (with `jpeg_quality` & pixel-format conversion),
//! `CF_DIBV5`+`PNG` clipboard copy, and Win32 Shell OLE file drag-out (`SHDoDragDrop`).

use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};

use dland_core::config::ScreenshotFormat;

use crate::CaptureError;

/// Size of Win32 `BITMAPV5HEADER` in bytes.
pub const BITMAPV5HEADER_SIZE: usize = 124;

/// Returns the total byte length (`BITMAPV5HEADER_SIZE + width * height * 4`) of a 32-bit
/// `CF_DIBV5` payload, or `None` if dimensions are zero or overflow.
pub fn dibv5_payload_size(width: u32, height: u32) -> Option<usize> {
    let row_bytes = (width as usize).checked_mul(4)?;
    let pixel_bytes = row_bytes.checked_mul(height as usize)?;
    if pixel_bytes == 0 {
        return None;
    }
    BITMAPV5HEADER_SIZE.checked_add(pixel_bytes)
}

/// Writes a standard bottom-up 32-bit `CF_DIBV5` payload (`BITMAPV5HEADER` + flipped BGRA rows)
/// directly into `dst`, returning the number of bytes written.
pub fn write_dibv5_payload_into(
    width: u32,
    height: u32,
    bgra: &[u8],
    dst: &mut [u8],
) -> Option<usize> {
    let row_bytes = (width as usize).checked_mul(4)?;
    let pixel_bytes = row_bytes.checked_mul(height as usize)?;
    let total_bytes = BITMAPV5HEADER_SIZE.checked_add(pixel_bytes)?;
    if pixel_bytes == 0 || bgra.len() < pixel_bytes || dst.len() < total_bytes {
        return None;
    }

    let hdr = &mut dst[..BITMAPV5HEADER_SIZE];
    hdr.fill(0);
    hdr[0..4].copy_from_slice(&(BITMAPV5HEADER_SIZE as u32).to_le_bytes()); // bV5Size
    hdr[4..8].copy_from_slice(&(width as i32).to_le_bytes()); // bV5Width
    hdr[8..12].copy_from_slice(&(height as i32).to_le_bytes()); // bV5Height (positive = bottom-up)
    hdr[12..14].copy_from_slice(&1u16.to_le_bytes()); // bV5Planes
    hdr[14..16].copy_from_slice(&32u16.to_le_bytes()); // bV5BitCount
    hdr[16..20].copy_from_slice(&3u32.to_le_bytes()); // bV5Compression = BI_BITFIELDS
    hdr[20..24].copy_from_slice(&(pixel_bytes as u32).to_le_bytes()); // bV5SizeImage
    hdr[24..28].copy_from_slice(&3780i32.to_le_bytes()); // bV5XPelsPerMeter (~96 DPI)
    hdr[28..32].copy_from_slice(&3780i32.to_le_bytes()); // bV5YPelsPerMeter
    // bV5ClrUsed (32..36) & bV5ClrImportant (36..40) are 0
    hdr[40..44].copy_from_slice(&0x00FF_0000u32.to_le_bytes()); // bV5RedMask
    hdr[44..48].copy_from_slice(&0x0000_FF00u32.to_le_bytes()); // bV5GreenMask
    hdr[48..52].copy_from_slice(&0x0000_00FFu32.to_le_bytes()); // bV5BlueMask
    hdr[52..56].copy_from_slice(&0xFF00_0000u32.to_le_bytes()); // bV5AlphaMask
    hdr[56..60].copy_from_slice(&0x7352_4742u32.to_le_bytes()); // bV5CSType = LCS_sRGB ('sRGB')

    // Bottom-up pixel rows for universal Win32 clipboard compatibility.
    let mut dst_off = BITMAPV5HEADER_SIZE;
    for row in (0..height as usize).rev() {
        let start = row * row_bytes;
        dst[dst_off..dst_off + row_bytes].copy_from_slice(&bgra[start..start + row_bytes]);
        dst_off += row_bytes;
    }
    Some(total_bytes)
}

/// Builds a standard bottom-up 32-bit `CF_DIBV5` payload (`BITMAPV5HEADER` + BGRA pixels)
/// compatible with WeChat, Office, Paint, browsers, and modern alpha-aware Win32 apps.
pub fn build_dibv5_payload(width: u32, height: u32, bgra: &[u8]) -> Option<Vec<u8>> {
    let total_bytes = dibv5_payload_size(width, height)?;
    let mut out = vec![0u8; total_bytes];
    write_dibv5_payload_into(width, height, bgra, &mut out)?;
    Some(out)
}

/// Decodes a Windows `CF_DIB` / `CF_DIBV5` byte buffer (24-bit or 32-bit, top-down or bottom-up,
/// `BI_RGB` or `BI_BITFIELDS`) into top-down 32-bit BGRA8 pixels `(width, height, bgra)`.
pub fn decode_dib_to_bgra(dib: &[u8]) -> Option<(u32, u32, Vec<u8>)> {
    if dib.len() < 40 {
        return None;
    }
    let header_size = u32::from_le_bytes(dib[0..4].try_into().ok()?) as usize;
    let width_i = i32::from_le_bytes(dib[4..8].try_into().ok()?);
    let height_i = i32::from_le_bytes(dib[8..12].try_into().ok()?);
    let bit_count = u16::from_le_bytes(dib[14..16].try_into().ok()?);
    let compression = u32::from_le_bytes(dib[16..20].try_into().ok()?);
    let clr_used = u32::from_le_bytes(dib[32..36].try_into().ok()?) as usize;

    if header_size < 40 || width_i <= 0 || height_i == 0 {
        return None;
    }
    let width = width_i as u32;
    let height = height_i.unsigned_abs();
    if width > 16_384 || height > 16_384 {
        return None;
    }
    let top_down = height_i < 0;

    // BI_RGB = 0, BI_BITFIELDS = 3
    if compression != 0 && compression != 3 {
        return None;
    }
    if bit_count != 32 && bit_count != 24 {
        return None;
    }

    // For 40-byte BITMAPINFOHEADER with BI_BITFIELDS, 3 DWORD color masks follow the header.
    let masks_len = if header_size == 40 && compression == 3 {
        12usize
    } else {
        0usize
    };
    let palette_len = clr_used.checked_mul(4)?;
    let pixel_offset = header_size
        .checked_add(masks_len)?
        .checked_add(palette_len)?;
    if pixel_offset >= dib.len() {
        return None;
    }

    // Extract explicit channel masks for 32-bit BI_BITFIELDS DIBs (40-byte + 12B masks, or V3/V4/V5).
    let bitfields_masks: Option<(u32, u32, u32, u32)> = if bit_count == 32 && compression == 3 {
        if header_size == 40 {
            if dib.len() < 52 {
                return None;
            }
            let r = u32::from_le_bytes(dib[40..44].try_into().ok()?);
            let g = u32::from_le_bytes(dib[44..48].try_into().ok()?);
            let b = u32::from_le_bytes(dib[48..52].try_into().ok()?);
            if r == 0 || g == 0 || b == 0 {
                return None;
            }
            Some((r, g, b, 0))
        } else if header_size >= 56 && dib.len() >= 56 {
            let r = u32::from_le_bytes(dib[40..44].try_into().ok()?);
            let g = u32::from_le_bytes(dib[44..48].try_into().ok()?);
            let b = u32::from_le_bytes(dib[48..52].try_into().ok()?);
            let a = u32::from_le_bytes(dib[52..56].try_into().ok()?);
            if r == 0 || g == 0 || b == 0 {
                return None;
            }
            Some((r, g, b, a))
        } else if header_size >= 52 && dib.len() >= 52 {
            let r = u32::from_le_bytes(dib[40..44].try_into().ok()?);
            let g = u32::from_le_bytes(dib[44..48].try_into().ok()?);
            let b = u32::from_le_bytes(dib[48..52].try_into().ok()?);
            if r == 0 || g == 0 || b == 0 {
                return None;
            }
            Some((r, g, b, 0))
        } else {
            return None;
        }
    } else {
        None
    };

    let bpp = (bit_count as usize) / 8;
    let src_row_stride = (width as usize).checked_mul(bpp)?.checked_add(3)? & !3;
    let src_needed = src_row_stride.checked_mul(height as usize)?;
    if dib.len() - pixel_offset < src_needed {
        return None;
    }

    let dst_row = (width as usize).checked_mul(4)?;
    let mut out = vec![0u8; dst_row.checked_mul(height as usize)?];
    for dst_y in 0..height as usize {
        let src_y = if top_down {
            dst_y
        } else {
            (height as usize) - 1 - dst_y
        };
        let s_off = pixel_offset + src_y * src_row_stride;
        let d_off = dst_y * dst_row;
        if bit_count == 32 {
            match bitfields_masks {
                Some((0x00FF_0000, 0x0000_FF00, 0x0000_00FF, 0xFF00_0000)) | None => {
                    out[d_off..d_off + dst_row].copy_from_slice(&dib[s_off..s_off + dst_row]);
                }
                Some((r_mask, g_mask, b_mask, a_mask)) => {
                    for x in 0..width as usize {
                        let si = s_off + x * 4;
                        let di = d_off + x * 4;
                        let px =
                            u32::from_le_bytes([dib[si], dib[si + 1], dib[si + 2], dib[si + 3]]);
                        out[di] = extract_mask_channel(px, b_mask);
                        out[di + 1] = extract_mask_channel(px, g_mask);
                        out[di + 2] = extract_mask_channel(px, r_mask);
                        out[di + 3] = if a_mask == 0 {
                            255
                        } else {
                            extract_mask_channel(px, a_mask)
                        };
                    }
                }
            }
        } else {
            for x in 0..width as usize {
                let si = s_off + x * 3;
                let di = d_off + x * 4;
                out[di] = dib[si];
                out[di + 1] = dib[si + 1];
                out[di + 2] = dib[si + 2];
                out[di + 3] = 255;
            }
        }
    }

    if bit_count == 32 && out.as_chunks::<4>().0.iter().all(|px| px[3] == 0) {
        for px in out.as_chunks_mut::<4>().0 {
            px[3] = 255;
        }
    }
    Some((width, height, out))
}

#[inline]
fn extract_mask_channel(pixel: u32, mask: u32) -> u8 {
    if mask == 0 {
        return 0;
    }
    let shift = mask.trailing_zeros();
    let max_val = mask >> shift;
    let raw = (pixel & mask) >> shift;
    if max_val == 255 {
        raw as u8
    } else if max_val == 0 {
        0
    } else {
        ((raw as u64 * 255 + (max_val as u64 / 2)) / max_val as u64).min(255) as u8
    }
}

/// Returns the file extension for a screenshot format.
pub fn format_extension(format: ScreenshotFormat) -> &'static str {
    match format {
        ScreenshotFormat::Png => "png",
        ScreenshotFormat::Jpeg => "jpg",
        ScreenshotFormat::WebP => "webp",
    }
}

/// Resolves the actual WIC-supported output format (currently PNG or JPEG; WebP falls back
/// to PNG so file extensions always match the encoded byte stream).
pub fn resolve_wic_output_format(requested: ScreenshotFormat) -> ScreenshotFormat {
    match requested {
        ScreenshotFormat::Jpeg => ScreenshotFormat::Jpeg,
        ScreenshotFormat::Png | ScreenshotFormat::WebP => ScreenshotFormat::Png,
    }
}

/// Result returned when the user confirms a destination in the native Save As dialog.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SaveAsSelection {
    pub path: PathBuf,
    pub format: ScreenshotFormat,
}

/// Maps a [`ScreenshotFormat`] to its 1-based `IFileSaveDialog` file-type filter index.
pub fn filter_index_for_format(format: ScreenshotFormat) -> u32 {
    match format {
        ScreenshotFormat::Png => 1,
        ScreenshotFormat::Jpeg => 2,
        ScreenshotFormat::WebP => 3,
    }
}

/// Maps a 1-based `IFileSaveDialog` file-type filter index back to a [`ScreenshotFormat`].
pub fn format_from_filter_index(index: u32) -> ScreenshotFormat {
    match index {
        2 => ScreenshotFormat::Jpeg,
        3 => ScreenshotFormat::WebP,
        _ => ScreenshotFormat::Png,
    }
}

/// Determines the requested [`ScreenshotFormat`] for a Save As target path, prioritizing
/// an explicit recognized file extension and falling back to the active dialog filter index.
pub fn resolve_save_as_format(path: &Path, filter_index: u32) -> ScreenshotFormat {
    match path
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase())
        .as_deref()
    {
        Some("png") => ScreenshotFormat::Png,
        Some("jpg" | "jpeg") => ScreenshotFormat::Jpeg,
        Some("webp") => ScreenshotFormat::WebP,
        _ => format_from_filter_index(filter_index),
    }
}

/// Appends the extension for `format` when `path` does not already specify one.
pub fn ensure_save_as_extension(path: &Path, format: ScreenshotFormat) -> PathBuf {
    if path.extension().is_some_and(|e| !e.is_empty()) {
        path.to_path_buf()
    } else {
        path.with_extension(format_extension(format))
    }
}

/// Expands a filename template (supporting both `{yyyyMMdd}_{HHmmss}` and `{YYYYMMDD}_{HHMMSS}`
/// as well as individual tokens) safely without path traversal.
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
    let ymd = format!("{yyyy}{mm}{dd}");
    let hms = format!("{hh}{min}{ss}");

    let raw = if template.trim().is_empty() {
        "DLAND_{yyyyMMdd}_{HHmmss}"
    } else {
        template.trim()
    };

    let expanded = raw
        .replace("{yyyyMMdd}", &ymd)
        .replace("{YYYYMMDD}", &ymd)
        .replace("{HHmmss}", &hms)
        .replace("{HHMMSS}", &hms)
        .replace("{yyyy}", &yyyy)
        .replace("{YYYY}", &yyyy)
        .replace("{MM}", &mm)
        .replace("{dd}", &dd)
        .replace("{DD}", &dd)
        .replace("{HH}", &hh)
        .replace("{hh}", &hh)
        .replace("{mm}", &min)
        .replace("{ss}", &ss)
        .replace("{SS}", &ss);

    let sanitized: String = expanded
        .chars()
        .filter(|&c| {
            !matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*') && !c.is_control()
        })
        .collect();
    let base = sanitized.trim().trim_matches('.');
    let stem = if base.is_empty() {
        format!("DLAND_{ymd}_{hms}")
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

/// Returns a non-colliding sibling path (`name.png`, `name_1.png`, `name_2.png`, ...)
/// so saving twice in the same second never overwrites an existing screenshot.
pub fn unique_screenshot_path(dir: &Path, filename: &str) -> PathBuf {
    let candidate = dir.join(filename);
    if !candidate.exists() {
        return candidate;
    }
    let path_ref = Path::new(filename);
    let stem = path_ref
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("DLAND_capture");
    let ext = path_ref.extension().and_then(|s| s.to_str());
    for n in 1..=999u32 {
        let next_name = match ext {
            Some(e) if !e.is_empty() => format!("{stem}_{n}.{e}"),
            _ => format!("{stem}_{n}"),
        };
        let next = dir.join(next_name);
        if !next.exists() {
            return next;
        }
    }
    candidate
}

/// Default directory for user-saved screenshots (`~/Pictures/DLAND`).
pub fn default_screenshots_dir() -> PathBuf {
    if let Ok(profile) = std::env::var("USERPROFILE").or_else(|_| std::env::var("HOME")) {
        return PathBuf::from(profile).join("Pictures").join("DLAND");
    }
    std::env::temp_dir().join("DLAND").join("Screenshots")
}

/// Resolves a configured screenshot save directory, validating it via
/// [`dland_core::config::sanitize_save_dir`] and falling back to [`default_screenshots_dir`].
pub fn resolve_screenshot_save_dir(configured: Option<&str>) -> PathBuf {
    configured
        .and_then(dland_core::config::sanitize_save_dir)
        .map(PathBuf::from)
        .unwrap_or_else(default_screenshots_dir)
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

/// Atomically writes bytes to `path` via a sibling `.tmp` file + `sync_all` + `rename`,
/// cleaning up the `.tmp` file if any step fails.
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
    let write_res: Result<(), CaptureError> = (|| {
        let mut f = fs::File::create(&tmp).map_err(|e| CaptureError::Io(e.to_string()))?;
        f.write_all(bytes)
            .map_err(|e| CaptureError::Io(e.to_string()))?;
        f.sync_all().map_err(|e| CaptureError::Io(e.to_string()))?;
        Ok(())
    })();
    if let Err(e) = write_res {
        let _ = fs::remove_file(&tmp);
        return Err(e);
    }
    if let Err(e) = fs::rename(&tmp, path) {
        let _ = fs::remove_file(&tmp);
        return Err(CaptureError::Io(e.to_string()));
    }
    Ok(())
}

/// Atomically saves already-encoded screenshot bytes to `dir` using `template`, `actual_format`,
/// and an explicit timestamp `(year, month, day, hour, minute, second)`, avoiding same-second
/// filename collisions.
#[allow(clippy::too_many_arguments)]
pub fn save_encoded_screenshot_at_timestamp(
    dir: &Path,
    template: &str,
    actual_format: ScreenshotFormat,
    encoded_bytes: &[u8],
    year: i32,
    month: u32,
    day: u32,
    hour: u32,
    minute: u32,
    second: u32,
) -> Result<PathBuf, CaptureError> {
    if encoded_bytes.is_empty() {
        return Err(CaptureError::Export("empty encoded image buffer".into()));
    }
    let filename = format_screenshot_filename(
        template,
        actual_format,
        year,
        month,
        day,
        hour,
        minute,
        second,
    );
    let path = unique_screenshot_path(dir, &filename);
    write_file_atomic(&path, encoded_bytes)?;
    Ok(path)
}

#[cfg(windows)]
pub mod win32 {
    use std::path::{Path, PathBuf};
    use std::time::Duration;

    use dland_core::config::{ScreenshotConfig, ScreenshotFormat, UiLanguage};
    use windows::Win32::Foundation::{ERROR_CANCELLED, GlobalFree, HANDLE, HGLOBAL, HWND};
    use windows::Win32::Graphics::Imaging::{
        CLSID_WICImagingFactory, GUID_ContainerFormatJpeg, GUID_ContainerFormatPng,
        GUID_WICPixelFormat32bppBGRA, IWICBitmapSource, IWICImagingFactory,
        WICBitmapDitherTypeNone, WICBitmapEncoderNoCache, WICBitmapPaletteTypeCustom,
        WICDecodeMetadataCacheOnDemand,
    };
    use windows::Win32::System::Com::StructuredStorage::{
        CreateStreamOnHGlobal, GetHGlobalFromStream, PROPBAG2,
    };
    use windows::Win32::System::Com::{
        CLSCTX_INPROC_SERVER, CoCreateInstance, CoTaskMemFree, IDataObject, STATFLAG_NONAME,
        STATSTG,
    };
    use windows::Win32::System::DataExchange::{
        CloseClipboard, EmptyClipboard, GetClipboardData, OpenClipboard, RegisterClipboardFormatW,
        SetClipboardData,
    };
    use windows::Win32::System::Memory::{
        GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalSize, GlobalUnlock,
    };
    use windows::Win32::System::Ole::{CF_DIB, CF_DIBV5, CF_UNICODETEXT, DROPEFFECT_COPY};
    use windows::Win32::System::Variant::VARIANT;
    use windows::Win32::UI::Shell::Common::COMDLG_FILTERSPEC;
    use windows::Win32::UI::Shell::{
        FOS_FORCEFILESYSTEM, FOS_NOCHANGEDIR, FOS_OVERWRITEPROMPT, FileSaveDialog, IFileSaveDialog,
        ILCreateFromPathW, IShellFolder, IShellItem, SHBindToParent, SHCreateItemFromParsingName,
        SHDoDragDrop, SIGDN_FILESYSPATH,
    };
    use windows::core::{Interface, PCWSTR, PWSTR, w};

    use crate::export::{
        SaveAsSelection, decode_dib_to_bgra, dibv5_payload_size, ensure_save_as_extension,
        filter_index_for_format, format_extension, format_screenshot_filename,
        resolve_save_as_format, resolve_screenshot_save_dir, resolve_wic_output_format,
        save_encoded_screenshot_at_timestamp, write_dibv5_payload_into, write_file_atomic,
    };
    use crate::{CaptureError, ComGuard};

    /// RAII wrapper around a process-global Win32 `HGLOBAL` allocated via
    /// `GlobalAlloc(GMEM_MOVEABLE, ...)`.
    ///
    /// Automatically calls `GlobalFree` on `Drop` unless ownership is transferred to the
    /// Windows clipboard via [`OwnedHGlobal::into_raw`].
    pub struct OwnedHGlobal(HGLOBAL);

    // SAFETY: Win32 global memory handles allocated with `GlobalAlloc(GMEM_MOVEABLE, ...)` are
    // process-wide handles not bound to a specific thread or COM apartment. Ownership is moved
    // exclusively from the background worker thread to the UI thread, and freed on drop if not
    // transferred to `SetClipboardData`.
    unsafe impl Send for OwnedHGlobal {}

    impl OwnedHGlobal {
        /// Allocates a moveable `HGLOBAL` and copies `bytes` into it.
        pub fn from_bytes(bytes: &[u8]) -> Result<Self, CaptureError> {
            let hmem = alloc_global_copy(bytes)?;
            Ok(Self(hmem))
        }

        /// Allocates a moveable `HGLOBAL` and writes a bottom-up 32-bit `CF_DIBV5` payload
        /// directly into the locked global memory in a single pass (avoiding an intermediate
        /// full-frame `Vec<u8>` copy).
        pub fn from_dibv5(width: u32, height: u32, bgra: &[u8]) -> Result<Self, CaptureError> {
            let total_bytes = dibv5_payload_size(width, height).ok_or_else(|| {
                CaptureError::Clipboard("invalid image dimensions for CF_DIBV5".into())
            })?;
            let hmem = unsafe { GlobalAlloc(GMEM_MOVEABLE, total_bytes) }
                .map_err(|e| CaptureError::Clipboard(format!("GlobalAlloc: {e}")))?;
            let ptr = unsafe { GlobalLock(hmem) };
            if ptr.is_null() {
                unsafe {
                    let _ = GlobalFree(Some(hmem));
                }
                return Err(CaptureError::Clipboard("GlobalLock returned null".into()));
            }
            let written = unsafe {
                let dst = std::slice::from_raw_parts_mut(ptr as *mut u8, total_bytes);
                write_dibv5_payload_into(width, height, bgra, dst)
            };
            unsafe {
                let _ = GlobalUnlock(hmem);
            }
            if written.is_none() {
                unsafe {
                    let _ = GlobalFree(Some(hmem));
                }
                return Err(CaptureError::Clipboard(
                    "invalid image buffer for CF_DIBV5".into(),
                ));
            }
            Ok(Self(hmem))
        }

        /// Consumes the guard and returns the raw `HGLOBAL` without freeing it.
        /// The caller assumes full responsibility for transferring it to `SetClipboardData`
        /// or freeing it with `GlobalFree`.
        pub fn into_raw(mut self) -> HGLOBAL {
            let handle = self.0;
            self.0 = HGLOBAL(std::ptr::null_mut());
            handle
        }

        pub fn is_valid(&self) -> bool {
            !self.0.0.is_null()
        }
    }

    impl Drop for OwnedHGlobal {
        fn drop(&mut self) {
            if !self.0.0.is_null() {
                unsafe {
                    let _ = GlobalFree(Some(self.0));
                }
                self.0 = HGLOBAL(std::ptr::null_mut());
            }
        }
    }

    /// Pre-allocated `CF_DIBV5` + optional `"PNG"` clipboard handles prepared off the UI thread.
    pub struct PreparedClipboardImage {
        pub dibv5: OwnedHGlobal,
        pub png: Option<OwnedHGlobal>,
        pub width: u32,
        pub height: u32,
    }

    impl std::fmt::Debug for PreparedClipboardImage {
        fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
            f.debug_struct("PreparedClipboardImage")
                .field("width", &self.width)
                .field("height", &self.height)
                .field("dibv5_valid", &self.dibv5.is_valid())
                .field("has_png", &self.png.is_some())
                .finish()
        }
    }

    /// Outcome of a single non-blocking clipboard commit attempt on the UI thread.
    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    pub enum ClipboardCommitError {
        /// Another process temporarily holds the clipboard (`OpenClipboard` failed); caller may
        /// retry via `WM_TIMER` without blocking.
        Busy,
        /// Clipboard commit failed after opening the clipboard.
        Failed,
    }

    /// Builds `CF_DIBV5` and optional `"PNG"` `OwnedHGlobal` payloads off the UI thread.
    pub fn prepare_clipboard_image(
        width: u32,
        height: u32,
        bgra: &[u8],
        png_bytes: &[u8],
    ) -> Result<PreparedClipboardImage, CaptureError> {
        let dibv5 = OwnedHGlobal::from_dibv5(width, height, bgra)?;
        let png = if !png_bytes.is_empty() {
            Some(OwnedHGlobal::from_bytes(png_bytes)?)
        } else {
            None
        };
        Ok(PreparedClipboardImage {
            dibv5,
            png,
            width,
            height,
        })
    }

    /// Performs a single non-blocking clipboard commit (`OpenClipboard` + `EmptyClipboard` +
    /// `SetClipboardData` for `CF_DIBV5` and `"PNG"`).
    ///
    /// When `OpenClipboard` is temporarily occupied by another process, returns
    /// `Err(ClipboardCommitError::Busy)` while leaving `payload` intact for timer-based retry.
    pub fn try_commit_prepared_clipboard_image(
        owner: Option<HWND>,
        payload: &mut Option<PreparedClipboardImage>,
    ) -> Result<(), ClipboardCommitError> {
        if payload.is_none() {
            return Err(ClipboardCommitError::Failed);
        }
        if unsafe { OpenClipboard(owner) }.is_err() {
            return Err(ClipboardCommitError::Busy);
        }
        let _guard = ClipboardGuard;
        if unsafe { EmptyClipboard() }.is_err() {
            return Err(ClipboardCommitError::Failed);
        }

        let Some(mut prepared) = payload.take() else {
            return Err(ClipboardCommitError::Failed);
        };

        let h_dib = prepared.dibv5.into_raw();
        if unsafe { SetClipboardData(CF_DIBV5.0 as u32, Some(HANDLE(h_dib.0))) }.is_err() {
            unsafe {
                let _ = GlobalFree(Some(h_dib));
            }
            return Err(ClipboardCommitError::Failed);
        }

        let png_fmt = unsafe { RegisterClipboardFormatW(w!("PNG")) };
        if png_fmt != 0
            && let Some(png_handle) = prepared.png.take()
        {
            let h_png = png_handle.into_raw();
            if unsafe { SetClipboardData(png_fmt, Some(HANDLE(h_png.0))) }.is_err() {
                unsafe {
                    let _ = GlobalFree(Some(h_png));
                }
            }
        }

        Ok(())
    }

    /// Creates a reusable `IWICImagingFactory` on a COM-initialized STA thread.
    pub fn create_wic_factory() -> Result<IWICImagingFactory, CaptureError> {
        unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
            .map_err(|e| CaptureError::Export(format!("WIC factory: {e}")))
    }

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

    /// Encodes a 32-bit BGRA8 image into PNG or JPEG bytes using a caller-supplied
    /// `IWICImagingFactory`, avoiding per-call `CoCreateInstance` overhead on long-lived STA
    /// worker threads.
    pub fn encode_image_wic_with_factory(
        factory: &IWICImagingFactory,
        width: u32,
        height: u32,
        bgra: &[u8],
        format: ScreenshotFormat,
        jpeg_quality: u8,
    ) -> Result<(Vec<u8>, ScreenshotFormat), CaptureError> {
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

        let stream = unsafe { CreateStreamOnHGlobal(HGLOBAL::default(), true) }
            .map_err(|e| CaptureError::Export(format!("CreateStreamOnHGlobal: {e}")))?;

        let actual_format = resolve_wic_output_format(format);
        let container_format = match actual_format {
            ScreenshotFormat::Jpeg => GUID_ContainerFormatJpeg,
            ScreenshotFormat::Png | ScreenshotFormat::WebP => GUID_ContainerFormatPng,
        };
        let encoder = unsafe { factory.CreateEncoder(&container_format, std::ptr::null()) }
            .map_err(|e| CaptureError::Export(format!("WIC CreateEncoder: {e}")))?;
        unsafe { encoder.Initialize(&stream, WICBitmapEncoderNoCache) }
            .map_err(|e| CaptureError::Export(format!("WIC Initialize: {e}")))?;

        let mut frame = None;
        let mut props = None;
        unsafe { encoder.CreateNewFrame(&mut frame, &mut props) }
            .map_err(|e| CaptureError::Export(format!("WIC CreateNewFrame: {e}")))?;
        let frame = frame.ok_or_else(|| CaptureError::Export("null WIC frame".into()))?;

        if actual_format == ScreenshotFormat::Jpeg
            && let Some(bag) = &props
        {
            let mut prop_name = to_wide_null("ImageQuality");
            let prop_bag = PROPBAG2 {
                pstrName: PWSTR(prop_name.as_mut_ptr()),
                ..Default::default()
            };
            let quality = (jpeg_quality.clamp(1, 100) as f32) / 100.0;
            let val = VARIANT::from(quality);
            let _ = unsafe { bag.Write(1, &prop_bag, &val) };
        }

        unsafe { frame.Initialize(props.as_ref()) }
            .map_err(|e| CaptureError::Export(format!("WIC frame.Initialize: {e}")))?;
        unsafe { frame.SetSize(width, height) }
            .map_err(|e| CaptureError::Export(format!("WIC frame.SetSize: {e}")))?;
        let mut pixel_fmt = GUID_WICPixelFormat32bppBGRA;
        unsafe { frame.SetPixelFormat(&mut pixel_fmt) }
            .map_err(|e| CaptureError::Export(format!("WIC frame.SetPixelFormat: {e}")))?;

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

        let source: IWICBitmapSource = if pixel_fmt != GUID_WICPixelFormat32bppBGRA {
            let converter = unsafe { factory.CreateFormatConverter() }
                .map_err(|e| CaptureError::Export(format!("WIC CreateFormatConverter: {e}")))?;
            unsafe {
                converter.Initialize(
                    &bitmap,
                    &pixel_fmt,
                    WICBitmapDitherTypeNone,
                    None,
                    0.0,
                    WICBitmapPaletteTypeCustom,
                )
            }
            .map_err(|e| CaptureError::Export(format!("WIC FormatConverter::Initialize: {e}")))?;
            converter
                .cast()
                .map_err(|e| CaptureError::Export(format!("cast IWICBitmapSource: {e}")))?
        } else {
            bitmap
                .cast()
                .map_err(|e| CaptureError::Export(format!("cast IWICBitmapSource: {e}")))?
        };

        unsafe { frame.WriteSource(&source, std::ptr::null()) }
            .map_err(|e| CaptureError::Export(format!("WIC frame.WriteSource: {e}")))?;
        unsafe { frame.Commit() }
            .map_err(|e| CaptureError::Export(format!("WIC frame.Commit: {e}")))?;
        unsafe { encoder.Commit() }
            .map_err(|e| CaptureError::Export(format!("WIC encoder.Commit: {e}")))?;

        // Use exact stream written length from IStream::Stat (never raw GlobalSize capacity).
        let mut stat = STATSTG::default();
        unsafe { stream.Stat(&mut stat, STATFLAG_NONAME) }
            .map_err(|e| CaptureError::Export(format!("IStream::Stat: {e}")))?;
        let hglobal = unsafe { GetHGlobalFromStream(&stream) }
            .map_err(|e| CaptureError::Export(format!("GetHGlobalFromStream: {e}")))?;
        let alloc_size = unsafe { GlobalSize(hglobal) };
        let exact_len = (stat.cbSize as usize).min(alloc_size);
        if exact_len == 0 {
            return Err(CaptureError::Export("empty WIC output stream".into()));
        }
        let ptr = unsafe { GlobalLock(hglobal) };
        if ptr.is_null() {
            return Err(CaptureError::Export(
                "GlobalLock on WIC stream failed".into(),
            ));
        }
        let bytes = unsafe { std::slice::from_raw_parts(ptr as *const u8, exact_len).to_vec() };
        unsafe {
            let _ = GlobalUnlock(hglobal);
        }
        Ok((bytes, actual_format))
    }

    /// Encodes a 32-bit BGRA8 image into PNG or JPEG bytes using Windows Imaging Component (WIC),
    /// returning `(encoded_bytes, actual_format)`. Respects `jpeg_quality` (1..=100), explicitly
    /// converts pixel formats via `IWICFormatConverter` (e.g. `32bppBGRA -> 24bppBGR` for JPEG),
    /// and slices to the exact stream byte count reported by `IStream::Stat`.
    pub fn encode_image_wic(
        width: u32,
        height: u32,
        bgra: &[u8],
        format: ScreenshotFormat,
        jpeg_quality: u8,
    ) -> Result<(Vec<u8>, ScreenshotFormat), CaptureError> {
        let _com = ComGuard::init_sta();
        let factory = create_wic_factory()?;
        encode_image_wic_with_factory(&factory, width, height, bgra, format, jpeg_quality)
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
        let mut prepared = Some(prepare_clipboard_image(width, height, bgra, png_bytes)?);
        let _guard = open_clipboard_with_retry(owner)?;
        unsafe { EmptyClipboard() }
            .map_err(|e| CaptureError::Clipboard(format!("EmptyClipboard: {e}")))?;

        let Some(mut prep) = prepared.take() else {
            return Err(CaptureError::Clipboard("missing prepared payload".into()));
        };

        // 1. CF_DIBV5 (broad compatibility: WeChat, Paint, Office, legacy Win32)
        let h_dib = prep.dibv5.into_raw();
        if unsafe { SetClipboardData(CF_DIBV5.0 as u32, Some(HANDLE(h_dib.0))) }.is_err() {
            unsafe {
                let _ = GlobalFree(Some(h_dib));
            }
            return Err(CaptureError::Clipboard(
                "SetClipboardData(CF_DIBV5) failed".into(),
            ));
        }

        // 2. Registered "PNG" format (preserves lossless compression & full alpha in modern apps)
        let png_fmt = unsafe { RegisterClipboardFormatW(w!("PNG")) };
        if png_fmt != 0
            && let Some(png_handle) = prep.png.take()
        {
            let h_png = png_handle.into_raw();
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

    /// Atomically saves already-encoded screenshot bytes to `dir` using `template` and current
    /// local time, avoiding same-second filename collisions and matching extension to
    /// `actual_format`.
    pub fn save_encoded_screenshot_with_timestamp(
        dir: &Path,
        template: &str,
        actual_format: ScreenshotFormat,
        encoded_bytes: &[u8],
    ) -> Result<PathBuf, CaptureError> {
        let st = unsafe { windows::Win32::System::SystemInformation::GetLocalTime() };
        save_encoded_screenshot_at_timestamp(
            dir,
            template,
            actual_format,
            encoded_bytes,
            st.wYear as i32,
            st.wMonth as u32,
            st.wDay as u32,
            st.wHour as u32,
            st.wMinute as u32,
            st.wSecond as u32,
        )
    }

    /// Encodes and atomically saves a screenshot to `dir` using `template` and current local time,
    /// avoiding same-second filename collisions and matching extension to the actual encoded format.
    #[allow(clippy::too_many_arguments)]
    pub fn save_screenshot_with_timestamp(
        dir: &Path,
        template: &str,
        format: ScreenshotFormat,
        jpeg_quality: u8,
        width: u32,
        height: u32,
        bgra: &[u8],
    ) -> Result<(PathBuf, Vec<u8>), CaptureError> {
        let (encoded, actual_format) = encode_image_wic(width, height, bgra, format, jpeg_quality)?;
        let path = save_encoded_screenshot_with_timestamp(dir, template, actual_format, &encoded)?;
        Ok((path, encoded))
    }

    /// Shows the native Win32 COM `IFileSaveDialog` so the user can choose a destination folder,
    /// filename, and image format (PNG / JPEG / WebP). Returns `Ok(None)` when cancelled.
    pub fn prompt_save_as_dialog(
        owner: Option<HWND>,
        config: &ScreenshotConfig,
        lang: UiLanguage,
    ) -> Result<Option<SaveAsSelection>, CaptureError> {
        let _com = ComGuard::init_sta();
        let dialog: IFileSaveDialog =
            unsafe { CoCreateInstance(&FileSaveDialog, None, CLSCTX_INPROC_SERVER) }.map_err(
                |e| CaptureError::Export(format!("CoCreateInstance(FileSaveDialog): {e}")),
            )?;

        let current_opts = unsafe { dialog.GetOptions() }
            .map_err(|e| CaptureError::Export(format!("IFileSaveDialog::GetOptions: {e}")))?;
        unsafe {
            dialog.SetOptions(
                current_opts | FOS_OVERWRITEPROMPT | FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR,
            )
        }
        .map_err(|e| CaptureError::Export(format!("IFileSaveDialog::SetOptions: {e}")))?;

        let title = match lang {
            UiLanguage::Zh => w!("另存为截图"),
            UiLanguage::En => w!("Save Screenshot As"),
        };
        let _ = unsafe { dialog.SetTitle(title) };

        let filter_specs = [
            COMDLG_FILTERSPEC {
                pszName: match lang {
                    UiLanguage::Zh => w!("PNG 图片 (*.png)"),
                    UiLanguage::En => w!("PNG Image (*.png)"),
                },
                pszSpec: w!("*.png"),
            },
            COMDLG_FILTERSPEC {
                pszName: match lang {
                    UiLanguage::Zh => w!("JPEG 图片 (*.jpg;*.jpeg)"),
                    UiLanguage::En => w!("JPEG Image (*.jpg;*.jpeg)"),
                },
                pszSpec: w!("*.jpg;*.jpeg"),
            },
            COMDLG_FILTERSPEC {
                pszName: match lang {
                    UiLanguage::Zh => w!("WebP 图片 (*.webp)"),
                    UiLanguage::En => w!("WebP Image (*.webp)"),
                },
                pszSpec: w!("*.webp"),
            },
        ];
        unsafe { dialog.SetFileTypes(&filter_specs) }
            .map_err(|e| CaptureError::Export(format!("IFileSaveDialog::SetFileTypes: {e}")))?;
        let _ = unsafe { dialog.SetFileTypeIndex(filter_index_for_format(config.format)) };

        let default_ext = to_wide_null(format_extension(config.format));
        let _ = unsafe { dialog.SetDefaultExtension(PCWSTR(default_ext.as_ptr())) };

        let default_dir = resolve_screenshot_save_dir(config.save_dir.as_deref());
        let initial_dir = if default_dir.is_dir() {
            Some(default_dir.as_path())
        } else {
            default_dir.parent().filter(|p| p.is_dir())
        };
        if let Some(dir) = initial_dir {
            let dir_wide = to_wide_null(&dir.to_string_lossy());
            if let Ok(folder_item) = unsafe {
                SHCreateItemFromParsingName::<_, _, IShellItem>(PCWSTR(dir_wide.as_ptr()), None)
            } {
                let _ = unsafe { dialog.SetDefaultFolder(&folder_item) };
                let _ = unsafe { dialog.SetFolder(&folder_item) };
            }
        }

        let st = unsafe { windows::Win32::System::SystemInformation::GetLocalTime() };
        let default_name = format_screenshot_filename(
            &config.filename_template,
            config.format,
            st.wYear as i32,
            st.wMonth as u32,
            st.wDay as u32,
            st.wHour as u32,
            st.wMinute as u32,
            st.wSecond as u32,
        );
        let name_wide = to_wide_null(&default_name);
        let _ = unsafe { dialog.SetFileName(PCWSTR(name_wide.as_ptr())) };

        match unsafe { dialog.Show(owner) } {
            Ok(()) => {}
            Err(e) if e.code() == ERROR_CANCELLED.to_hresult() => return Ok(None),
            Err(e) => {
                return Err(CaptureError::Export(format!("IFileSaveDialog::Show: {e}")));
            }
        }

        let result_item = unsafe { dialog.GetResult() }
            .map_err(|e| CaptureError::Export(format!("IFileSaveDialog::GetResult: {e}")))?;
        let raw_path: PWSTR = unsafe { result_item.GetDisplayName(SIGDN_FILESYSPATH) }
            .map_err(|e| CaptureError::Export(format!("IShellItem::GetDisplayName: {e}")))?;

        struct CoTaskMemPwstr(PWSTR);
        impl Drop for CoTaskMemPwstr {
            fn drop(&mut self) {
                unsafe {
                    CoTaskMemFree(Some(self.0.0 as *const _));
                }
            }
        }
        let _guard = CoTaskMemPwstr(raw_path);
        let path_str = unsafe { raw_path.to_string() }
            .map_err(|e| CaptureError::Export(format!("Save As path UTF-16 decode: {e}")))?;
        let path = PathBuf::from(path_str);
        let filter_index = unsafe { dialog.GetFileTypeIndex() }
            .unwrap_or_else(|_| filter_index_for_format(config.format));
        let format = resolve_save_as_format(&path, filter_index);

        Ok(Some(SaveAsSelection { path, format }))
    }

    /// Encodes a screenshot using the target format (derived from `path` extension or
    /// `fallback_format`) and atomically writes it to `path`.
    #[allow(clippy::too_many_arguments)]
    pub fn save_screenshot_to_path(
        path: &Path,
        fallback_format: ScreenshotFormat,
        jpeg_quality: u8,
        width: u32,
        height: u32,
        bgra: &[u8],
    ) -> Result<(PathBuf, Vec<u8>), CaptureError> {
        let requested_format =
            resolve_save_as_format(path, filter_index_for_format(fallback_format));
        let (encoded, actual_format) =
            encode_image_wic(width, height, bgra, requested_format, jpeg_quality)?;
        let target_path = ensure_save_as_extension(path, actual_format);
        write_file_atomic(&target_path, &encoded)?;
        Ok((target_path, encoded))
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

    fn read_clipboard_format_bytes(fmt: u32) -> Option<Vec<u8>> {
        let handle = unsafe { GetClipboardData(fmt) }.ok()?;
        let hglobal = HGLOBAL(handle.0);
        let size = unsafe { GlobalSize(hglobal) };
        if size == 0 {
            return None;
        }
        let ptr = unsafe { GlobalLock(hglobal) };
        if ptr.is_null() {
            return None;
        }
        let bytes = unsafe { std::slice::from_raw_parts(ptr as *const u8, size).to_vec() };
        unsafe {
            let _ = GlobalUnlock(hglobal);
        }
        Some(bytes)
    }

    /// Decodes encoded PNG/JPEG/BMP bytes into top-down 32-bit BGRA8 pixels using a
    /// caller-supplied `IWICImagingFactory`.
    pub fn decode_image_wic_with_factory(
        factory: &IWICImagingFactory,
        bytes: &[u8],
    ) -> Result<(u32, u32, Vec<u8>), CaptureError> {
        if bytes.is_empty() {
            return Err(CaptureError::Export("empty image buffer".into()));
        }

        let hmem = alloc_global_copy(bytes)?;
        let stream = match unsafe { CreateStreamOnHGlobal(hmem, true) } {
            Ok(s) => s,
            Err(e) => {
                unsafe {
                    let _ = GlobalFree(Some(hmem));
                }
                return Err(CaptureError::Export(format!("CreateStreamOnHGlobal: {e}")));
            }
        };

        let decoder = unsafe {
            factory.CreateDecoderFromStream(
                &stream,
                std::ptr::null(),
                WICDecodeMetadataCacheOnDemand,
            )
        }
        .map_err(|e| CaptureError::Export(format!("WIC CreateDecoderFromStream: {e}")))?;
        let frame = unsafe { decoder.GetFrame(0) }
            .map_err(|e| CaptureError::Export(format!("WIC GetFrame: {e}")))?;

        let mut w = 0u32;
        let mut h = 0u32;
        unsafe { frame.GetSize(&mut w, &mut h) }
            .map_err(|e| CaptureError::Export(format!("WIC GetSize: {e}")))?;
        if w == 0 || h == 0 || w > 16_384 || h > 16_384 {
            return Err(CaptureError::Export(
                "invalid decoded image dimensions".into(),
            ));
        }

        let converter = unsafe { factory.CreateFormatConverter() }
            .map_err(|e| CaptureError::Export(format!("WIC CreateFormatConverter: {e}")))?;
        unsafe {
            converter.Initialize(
                &frame,
                &GUID_WICPixelFormat32bppBGRA,
                WICBitmapDitherTypeNone,
                None,
                0.0,
                WICBitmapPaletteTypeCustom,
            )
        }
        .map_err(|e| CaptureError::Export(format!("WIC FormatConverter::Initialize: {e}")))?;

        let stride = w
            .checked_mul(4)
            .ok_or_else(|| CaptureError::Export("decoded stride overflow".into()))?;
        let total = (stride as usize)
            .checked_mul(h as usize)
            .ok_or_else(|| CaptureError::Export("decoded buffer overflow".into()))?;
        let mut out = vec![0u8; total];
        unsafe { converter.CopyPixels(std::ptr::null(), stride, &mut out) }
            .map_err(|e| CaptureError::Export(format!("WIC CopyPixels: {e}")))?;
        Ok((w, h, out))
    }

    /// Decodes encoded PNG/JPEG/BMP bytes into top-down 32-bit BGRA8 pixels using WIC.
    pub fn decode_image_wic(bytes: &[u8]) -> Result<(u32, u32, Vec<u8>), CaptureError> {
        let _com = ComGuard::init_sta();
        let factory = create_wic_factory()?;
        decode_image_wic_with_factory(&factory, bytes)
    }

    /// Reads an image from the Windows clipboard (`"PNG"` -> `CF_DIBV5` -> `CF_DIB`) and
    /// returns top-down 32-bit BGRA8 pixels `(width, height, bgra)` for Pin-to-Screen.
    ///
    /// Captures all available candidate formats inside the clipboard lock so a malformed `"PNG"`
    /// payload cleanly falls back to `CF_DIBV5` or `CF_DIB`.
    pub fn read_image_from_clipboard(
        owner: Option<HWND>,
    ) -> Result<(u32, u32, Vec<u8>), CaptureError> {
        let png_fmt = unsafe { RegisterClipboardFormatW(w!("PNG")) };
        let (png_raw, dibv5_raw, dib_raw) = {
            let _guard = open_clipboard_with_retry(owner)?;
            let png = if png_fmt != 0 {
                read_clipboard_format_bytes(png_fmt)
            } else {
                None
            };
            let dibv5 = read_clipboard_format_bytes(CF_DIBV5.0 as u32);
            let dib = read_clipboard_format_bytes(CF_DIB.0 as u32);
            (png, dibv5, dib)
        };

        if let Some(png) = png_raw
            && let Ok(decoded) = decode_image_wic(&png)
        {
            return Ok(decoded);
        }
        if let Some(d5) = dibv5_raw
            && let Some(decoded) = decode_dib_to_bgra(&d5)
        {
            return Ok(decoded);
        }
        if let Some(d) = dib_raw
            && let Some(decoded) = decode_dib_to_bgra(&d)
        {
            return Ok(decoded);
        }
        Err(CaptureError::Clipboard(
            "clipboard does not contain a supported image".into(),
        ))
    }
}

#[cfg(test)]
mod tests {
    use dland_core::config::ScreenshotConfig;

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

        // Round-trip decode back to top-down BGRA8.
        let (dw, dh, decoded) = decode_dib_to_bgra(&dib).unwrap();
        assert_eq!((dw, dh), (2, 2));
        assert_eq!(decoded, bgra);
    }

    #[test]
    fn decodes_24bit_padded_top_down_bitfields_and_rejects_corrupt_dibs() {
        // 1. 24-bit odd-width (3x2) top-down (height = -2) DIB with 4-byte row padding (9 -> 12 bytes/row)
        let mut dib24 = vec![0u8; 40 + 24];
        dib24[0..4].copy_from_slice(&40u32.to_le_bytes());
        dib24[4..8].copy_from_slice(&3i32.to_le_bytes());
        dib24[8..12].copy_from_slice(&(-2i32).to_le_bytes()); // top-down
        dib24[12..14].copy_from_slice(&1u16.to_le_bytes());
        dib24[14..16].copy_from_slice(&24u16.to_le_bytes());
        // Row 0: (B=10, G=20, R=30), (40,50,60), (70,80,90) + 3 pad bytes
        dib24[40..49].copy_from_slice(&[10, 20, 30, 40, 50, 60, 70, 80, 90]);
        // Row 1: (1,2,3), (4,5,6), (7,8,9) + 3 pad bytes
        dib24[52..61].copy_from_slice(&[1, 2, 3, 4, 5, 6, 7, 8, 9]);
        let (w, h, out) = decode_dib_to_bgra(&dib24).unwrap();
        assert_eq!((w, h), (3, 2));
        assert_eq!(&out[0..4], &[10, 20, 30, 255]);
        assert_eq!(&out[12..16], &[1, 2, 3, 255]);

        // 2. 40-byte BITMAPINFOHEADER + 32-bit BI_BITFIELDS RGBA/RGBX masks (R in low byte, A mask = 0)
        // Must swap R/B into BGRA and force A = 255 even when unused byte is 0x42.
        let mut dib_bf = vec![0u8; 40 + 12 + 4];
        dib_bf[0..4].copy_from_slice(&40u32.to_le_bytes());
        dib_bf[4..8].copy_from_slice(&1i32.to_le_bytes());
        dib_bf[8..12].copy_from_slice(&(-1i32).to_le_bytes());
        dib_bf[12..14].copy_from_slice(&1u16.to_le_bytes());
        dib_bf[14..16].copy_from_slice(&32u16.to_le_bytes());
        dib_bf[16..20].copy_from_slice(&3u32.to_le_bytes()); // BI_BITFIELDS
        dib_bf[40..44].copy_from_slice(&0x0000_00FFu32.to_le_bytes()); // RedMask
        dib_bf[44..48].copy_from_slice(&0x0000_FF00u32.to_le_bytes()); // GreenMask
        dib_bf[48..52].copy_from_slice(&0x00FF_0000u32.to_le_bytes()); // BlueMask
        // Pixel bytes: [R=200, G=100, B=50, X=0x42]
        dib_bf[52..56].copy_from_slice(&[200, 100, 50, 0x42]);
        let (bw, bh, bf_out) = decode_dib_to_bgra(&dib_bf).unwrap();
        assert_eq!((bw, bh), (1, 1));
        assert_eq!(bf_out, vec![50, 100, 200, 255]);

        // 3. 32-bit BI_RGB with all-zero alpha normalizes alpha to 255.
        let mut dib_zero_a = vec![0u8; 40 + 4];
        dib_zero_a[0..4].copy_from_slice(&40u32.to_le_bytes());
        dib_zero_a[4..8].copy_from_slice(&1i32.to_le_bytes());
        dib_zero_a[8..12].copy_from_slice(&1i32.to_le_bytes());
        dib_zero_a[14..16].copy_from_slice(&32u16.to_le_bytes());
        dib_zero_a[40..44].copy_from_slice(&[10, 20, 30, 0]);
        let (_, _, norm_out) = decode_dib_to_bgra(&dib_zero_a).unwrap();
        assert_eq!(norm_out, vec![10, 20, 30, 255]);

        // 4. Reject i32::MIN height and truncated buffers without panicking.
        let mut bad_h = vec![0u8; 48];
        bad_h[0..4].copy_from_slice(&40u32.to_le_bytes());
        bad_h[4..8].copy_from_slice(&1i32.to_le_bytes());
        bad_h[8..12].copy_from_slice(&i32::MIN.to_le_bytes());
        bad_h[14..16].copy_from_slice(&32u16.to_le_bytes());
        assert!(decode_dib_to_bgra(&bad_h).is_none());
        assert!(decode_dib_to_bgra(&dib24[..45]).is_none());
    }

    #[cfg(windows)]
    #[test]
    fn wic_encode_and_decode_png_round_trip() {
        let src = vec![
            10, 20, 30, 255, 40, 50, 60, 128, // row 0
            70, 80, 90, 255, 100, 110, 120, 255, // row 1
        ];
        let (png, fmt) =
            win32::encode_image_wic(2, 2, &src, ScreenshotFormat::Png, 92).expect("WIC PNG encode");
        assert_eq!(fmt, ScreenshotFormat::Png);
        let (dw, dh, decoded) = win32::decode_image_wic(&png).expect("WIC PNG decode");
        assert_eq!((dw, dh), (2, 2));
        assert_eq!(decoded, src);

        let (jpg, jfmt) = win32::encode_image_wic(2, 2, &src, ScreenshotFormat::Jpeg, 90)
            .expect("WIC JPEG encode");
        assert_eq!(jfmt, ScreenshotFormat::Jpeg);
        assert!(jpg.starts_with(&[0xFF, 0xD8, 0xFF]));
        let (jw, jh, _) = win32::decode_image_wic(&jpg).expect("WIC JPEG decode");
        assert_eq!((jw, jh), (2, 2));
    }

    #[test]
    fn formats_default_mixed_case_and_uppercase_templates_and_resolves_webp_extension() {
        let default_cfg = ScreenshotConfig::default();
        let default_name = format_screenshot_filename(
            &default_cfg.filename_template,
            resolve_wic_output_format(default_cfg.format),
            2026,
            12,
            23,
            8,
            5,
            9,
        );
        assert_eq!(default_name, "DLAND_20261223_080509.png");

        let upper_name = format_screenshot_filename(
            "DLAND_{YYYYMMDD}_{HHMMSS}",
            ScreenshotFormat::Png,
            2026,
            12,
            23,
            8,
            5,
            9,
        );
        assert_eq!(upper_name, "DLAND_20261223_080509.png");

        // WebP resolves to PNG so encoded bytes match file extension.
        assert_eq!(
            resolve_wic_output_format(ScreenshotFormat::WebP),
            ScreenshotFormat::Png
        );
        assert_eq!(
            format_extension(resolve_wic_output_format(ScreenshotFormat::WebP)),
            "png"
        );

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

    #[test]
    fn unique_screenshot_path_avoids_same_second_collision() {
        let dir = std::env::temp_dir().join(format!("dland_unique_test_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let p1 = unique_screenshot_path(&dir, "DLAND_20261223_080509.png");
        assert!(p1.ends_with("DLAND_20261223_080509.png"));
        write_file_atomic(&p1, b"first").unwrap();

        let p2 = unique_screenshot_path(&dir, "DLAND_20261223_080509.png");
        assert!(p2.ends_with("DLAND_20261223_080509_1.png"));

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn save_encoded_screenshot_at_timestamp_writes_atomically_and_avoids_collisions() {
        let dir =
            std::env::temp_dir().join(format!("dland_save_encoded_test_{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);

        // Rejects empty payloads without creating a 0-byte file.
        let empty_err = save_encoded_screenshot_at_timestamp(
            &dir,
            "DLAND_{yyyyMMdd}_{HHmmss}",
            ScreenshotFormat::Png,
            &[],
            2026,
            12,
            23,
            8,
            5,
            9,
        );
        assert!(empty_err.is_err());

        let first = save_encoded_screenshot_at_timestamp(
            &dir,
            "DLAND_{yyyyMMdd}_{HHmmss}",
            ScreenshotFormat::Png,
            b"\x89PNGfirst",
            2026,
            12,
            23,
            8,
            5,
            9,
        )
        .expect("first save");
        assert!(first.ends_with("DLAND_20261223_080509.png"));
        assert_eq!(fs::read(&first).unwrap(), b"\x89PNGfirst");

        let second = save_encoded_screenshot_at_timestamp(
            &dir,
            "DLAND_{yyyyMMdd}_{HHmmss}",
            ScreenshotFormat::Png,
            b"\x89PNGsecond",
            2026,
            12,
            23,
            8,
            5,
            9,
        )
        .expect("second save in same second");
        assert!(second.ends_with("DLAND_20261223_080509_1.png"));
        assert_eq!(fs::read(&second).unwrap(), b"\x89PNGsecond");
        // First file must remain untouched.
        assert_eq!(fs::read(&first).unwrap(), b"\x89PNGfirst");

        let jpeg = save_encoded_screenshot_at_timestamp(
            &dir,
            "DLAND_{yyyyMMdd}_{HHmmss}",
            ScreenshotFormat::Jpeg,
            b"\xFF\xD8\xFFjpeg",
            2026,
            12,
            23,
            8,
            5,
            9,
        )
        .expect("jpeg save");
        assert!(jpeg.ends_with("DLAND_20261223_080509.jpg"));
        assert_eq!(fs::read(&jpeg).unwrap(), b"\xFF\xD8\xFFjpeg");

        let _ = fs::remove_dir_all(&dir);
    }

    #[cfg(windows)]
    #[test]
    fn win32_save_encoded_screenshot_with_timestamp_writes_and_avoids_collisions() {
        let dir = std::env::temp_dir().join(format!(
            "dland_win32_save_encoded_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);

        let p1 = win32::save_encoded_screenshot_with_timestamp(
            &dir,
            "DLAND_fixed_name",
            ScreenshotFormat::Png,
            b"\x89PNG_1",
        )
        .expect("first win32 save");
        let p2 = win32::save_encoded_screenshot_with_timestamp(
            &dir,
            "DLAND_fixed_name",
            ScreenshotFormat::Png,
            b"\x89PNG_2",
        )
        .expect("second win32 save");

        assert_ne!(p1, p2);
        assert!(p1.ends_with("DLAND_fixed_name.png"));
        assert!(p2.ends_with("DLAND_fixed_name_1.png"));
        assert_eq!(fs::read(&p1).unwrap(), b"\x89PNG_1");
        assert_eq!(fs::read(&p2).unwrap(), b"\x89PNG_2");

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn resolve_screenshot_save_dir_validates_and_falls_back() {
        let fallback = default_screenshots_dir();
        assert_eq!(
            resolve_screenshot_save_dir(Some(r"  D:\Screenshots\DLAND  ")),
            PathBuf::from(r"D:\Screenshots\DLAND")
        );
        assert_eq!(resolve_screenshot_save_dir(None), fallback);
        assert_eq!(
            resolve_screenshot_save_dir(Some(r"\\192.0.2.1\share\shots")),
            fallback
        );
        assert_eq!(
            resolve_screenshot_save_dir(Some("../escaped_shots")),
            fallback
        );
        assert_eq!(
            resolve_screenshot_save_dir(Some(r#"C:\Users\Public\shots" /select,canary"#)),
            fallback
        );
    }

    #[test]
    fn decode_dib_to_bgra_supports_v2_v3_bitfields_alpha_and_non_8bit_masks() {
        // 1. 52-byte BITMAPV2INFOHEADER with BI_BITFIELDS (no alpha mask -> alpha = 255).
        let mut dib_v2 = vec![0u8; 52 + 4];
        dib_v2[0..4].copy_from_slice(&52u32.to_le_bytes()); // header_size = 52
        dib_v2[4..8].copy_from_slice(&1i32.to_le_bytes());
        dib_v2[8..12].copy_from_slice(&(-1i32).to_le_bytes()); // top-down
        dib_v2[12..14].copy_from_slice(&1u16.to_le_bytes());
        dib_v2[14..16].copy_from_slice(&32u16.to_le_bytes());
        dib_v2[16..20].copy_from_slice(&3u32.to_le_bytes()); // BI_BITFIELDS
        dib_v2[40..44].copy_from_slice(&0x0000_00FFu32.to_le_bytes()); // R
        dib_v2[44..48].copy_from_slice(&0x0000_FF00u32.to_le_bytes()); // G
        dib_v2[48..52].copy_from_slice(&0x00FF_0000u32.to_le_bytes()); // B
        dib_v2[52..56].copy_from_slice(&[180, 90, 45, 0x00]);
        let (w2, h2, out2) = decode_dib_to_bgra(&dib_v2).expect("BITMAPV2INFOHEADER decode");
        assert_eq!((w2, h2), (1, 1));
        assert_eq!(out2, vec![45, 90, 180, 255]);

        // Zero channel mask in BITMAPV2INFOHEADER is rejected.
        let mut bad_v2 = dib_v2.clone();
        bad_v2[44..48].copy_from_slice(&0u32.to_le_bytes());
        assert!(decode_dib_to_bgra(&bad_v2).is_none());

        // 2. 56-byte BITMAPV3INFOHEADER with non-zero alpha mask (RGB565-in-32bit + 2-bit alpha)
        // exercises both non-zero alpha extraction and non-8-bit channel scaling.
        let mut dib_v3 = vec![0u8; 56 + 4];
        dib_v3[0..4].copy_from_slice(&56u32.to_le_bytes()); // header_size = 56
        dib_v3[4..8].copy_from_slice(&1i32.to_le_bytes());
        dib_v3[8..12].copy_from_slice(&(-1i32).to_le_bytes());
        dib_v3[12..14].copy_from_slice(&1u16.to_le_bytes());
        dib_v3[14..16].copy_from_slice(&32u16.to_le_bytes());
        dib_v3[16..20].copy_from_slice(&3u32.to_le_bytes()); // BI_BITFIELDS
        // R: 5-bit [15:11], G: 6-bit [10:5], B: 5-bit [4:0], A: 2-bit [31:30]
        dib_v3[40..44].copy_from_slice(&0x0000_F800u32.to_le_bytes()); // R (max 31)
        dib_v3[44..48].copy_from_slice(&0x0000_07E0u32.to_le_bytes()); // G (max 63)
        dib_v3[48..52].copy_from_slice(&0x0000_001Fu32.to_le_bytes()); // B (max 31)
        dib_v3[52..56].copy_from_slice(&0xC000_0000u32.to_le_bytes()); // A (max 3)
        // R=31 (255), G=32 (~130), B=0 (0), A=2 (170)
        let px_v3: u32 = (2 << 30) | (31 << 11) | (32 << 5);
        dib_v3[56..60].copy_from_slice(&px_v3.to_le_bytes());
        let (w3, h3, out3) = decode_dib_to_bgra(&dib_v3).expect("BITMAPV3INFOHEADER decode");
        assert_eq!((w3, h3), (1, 1));
        assert_eq!(out3, vec![0, 130, 255, 170]);

        // 3. Direct unit checks for extract_mask_channel: zero mask fallback, 5/6/10-bit scaling.
        assert_eq!(extract_mask_channel(0xFFFF_FFFF, 0), 0);
        assert_eq!(extract_mask_channel(31 << 11, 0x0000_F800), 255);
        assert_eq!(extract_mask_channel(63 << 5, 0x0000_07E0), 255);
        assert_eq!(extract_mask_channel(512 << 20, 0x3FF0_0000), 128);
        assert_eq!(extract_mask_channel(1023 << 20, 0x3FF0_0000), 255);
    }

    #[test]
    fn last_screenshot_cache_path_and_atomic_write_error_cleanup() {
        let cache = last_screenshot_cache_path();
        assert_eq!(
            cache.file_name().and_then(|n| n.to_str()),
            Some("DLAND_last_screenshot.png")
        );

        let root = std::env::temp_dir().join(format!(
            "dland_atomic_err_cleanup_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&root);
        let target_dir = root.join("existing_dir_target.png");
        fs::create_dir_all(&target_dir).expect("create blocking target directory");

        // Renaming a temp file over an existing directory fails on both Linux and Windows.
        let err = write_file_atomic(&target_dir, b"atomic-payload");
        assert!(matches!(err, Err(CaptureError::Io(_))));

        // The sibling temporary file must have been cleaned up on rename failure.
        let tmp_path = root.join(".existing_dir_target.png.tmp");
        assert!(
            !tmp_path.exists(),
            "temporary file should be removed after atomic rename failure"
        );

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn save_as_format_and_extension_helpers_cover_png_jpeg_webp_and_fallback() {
        assert_eq!(filter_index_for_format(ScreenshotFormat::Png), 1);
        assert_eq!(filter_index_for_format(ScreenshotFormat::Jpeg), 2);
        assert_eq!(filter_index_for_format(ScreenshotFormat::WebP), 3);

        assert_eq!(format_from_filter_index(1), ScreenshotFormat::Png);
        assert_eq!(format_from_filter_index(2), ScreenshotFormat::Jpeg);
        assert_eq!(format_from_filter_index(3), ScreenshotFormat::WebP);
        assert_eq!(format_from_filter_index(99), ScreenshotFormat::Png);

        assert_eq!(
            resolve_save_as_format(Path::new("shot.PNG"), 2),
            ScreenshotFormat::Png
        );
        assert_eq!(
            resolve_save_as_format(Path::new("shot.jpg"), 1),
            ScreenshotFormat::Jpeg
        );
        assert_eq!(
            resolve_save_as_format(Path::new("shot.JPEG"), 1),
            ScreenshotFormat::Jpeg
        );
        assert_eq!(
            resolve_save_as_format(Path::new("shot.webp"), 1),
            ScreenshotFormat::WebP
        );
        assert_eq!(
            resolve_save_as_format(Path::new("shot_no_ext"), 2),
            ScreenshotFormat::Jpeg
        );
        assert_eq!(
            resolve_save_as_format(Path::new("shot.unknown"), 3),
            ScreenshotFormat::WebP
        );

        assert_eq!(
            ensure_save_as_extension(Path::new("C:\\shots\\demo"), ScreenshotFormat::Jpeg),
            PathBuf::from("C:\\shots\\demo.jpg")
        );
        assert_eq!(
            ensure_save_as_extension(Path::new("C:\\shots\\demo.png"), ScreenshotFormat::Jpeg),
            PathBuf::from("C:\\shots\\demo.png")
        );
    }

    #[test]
    fn write_dibv5_payload_into_matches_build_dibv5_payload_and_validates_inputs() {
        for (w, h) in [(1u32, 1u32), (3, 2), (7, 5), (16, 9)] {
            let bgra: Vec<u8> = (0..(w * h * 4) as usize)
                .map(|i| ((i * 37 + 11) % 256) as u8)
                .collect();
            let expected = build_dibv5_payload(w, h, &bgra).expect("build_dibv5_payload");
            let expected_size = dibv5_payload_size(w, h).expect("dibv5_payload_size");
            assert_eq!(expected.len(), expected_size);

            let mut dst = vec![0xAAu8; expected_size];
            let written =
                write_dibv5_payload_into(w, h, &bgra, &mut dst).expect("write_dibv5_payload_into");
            assert_eq!(written, expected_size);
            assert_eq!(dst, expected);

            // Undersized destination buffer must return None cleanly.
            let mut short = vec![0u8; expected_size - 1];
            assert!(write_dibv5_payload_into(w, h, &bgra, &mut short).is_none());
        }

        // Degenerate dimensions and mismatched BGRA buffer length must return None cleanly.
        assert!(dibv5_payload_size(0, 10).is_none());
        assert!(dibv5_payload_size(10, 0).is_none());
        let mut buf = vec![0u8; 256];
        assert!(write_dibv5_payload_into(2, 2, &[0u8; 8], &mut buf).is_none());
    }
}
