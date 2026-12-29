//! DPAPI-encrypted Clipboard History & File Shelf provider.
//!
//! Tracks clipboard text (`CF_UNICODETEXT`) and copied/dropped files (`CF_HDROP`) via
//! `WM_CLIPBOARDUPDATE`, suppresses self-write echoes via `GetClipboardSequenceNumber`,
//! enforces user-configured retention policies, and persists encrypted snapshots using
//! Windows DPAPI (`%LOCALAPPDATA%\DLAND\shelf.bin`).

use std::path::Path;

use dland_core::config::{AppConfig, ClipboardRetentionMode, FilesRetentionMode};
use serde::{Deserialize, Serialize};

pub const MAX_CLIPBOARD_ITEMS: usize = 50;
pub const MAX_FILE_ITEMS: usize = 30;
pub const MAX_SCREENSHOT_ITEMS: usize = 24;
pub const MAX_CLIPBOARD_TEXT_BYTES: usize = 16 * 1024;
pub const PREVIEW_MAX_CHARS: usize = 96;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ClipboardEntry {
    pub id: u64,
    pub hash: u64,
    pub text: String,
    pub preview: String,
    pub created_unix_secs: i64,
    pub pinned: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FileShelfEntry {
    pub id: u64,
    pub path: String,
    pub display_name: String,
    pub is_dir: bool,
    pub size_bytes: Option<u64>,
    pub created_unix_secs: i64,
    pub pinned: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ScreenshotShelfEntry {
    pub id: u64,
    pub path: String,
    pub display_name: String,
    pub width: u32,
    pub height: u32,
    pub created_unix_secs: i64,
    pub pinned: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct ShelfStore {
    pub clipboard: Vec<ClipboardEntry>,
    pub files: Vec<FileShelfEntry>,
    #[serde(default)]
    pub screenshots: Vec<ScreenshotShelfEntry>,
    #[serde(default = "default_next_id")]
    next_id: u64,
    #[serde(skip)]
    last_self_write_seq: Option<u32>,
}

fn default_next_id() -> u64 {
    1
}

impl ShelfStore {
    pub fn new() -> Self {
        Self {
            clipboard: Vec::new(),
            files: Vec::new(),
            screenshots: Vec::new(),
            next_id: 1,
            last_self_write_seq: None,
        }
    }

    fn alloc_id(&mut self) -> u64 {
        let id = self.next_id.max(1);
        self.next_id = id.saturating_add(1);
        id
    }

    /// Inserts or promotes a clipboard text item. Returns `true` when the store changed.
    pub fn push_text(&mut self, raw: &str, now_unix_secs: i64) -> bool {
        if raw.trim().is_empty() {
            return false;
        }
        let text = truncate_utf8_bytes(raw, MAX_CLIPBOARD_TEXT_BYTES);
        let hash = fnv1a_64(text.as_bytes());
        let preview = build_preview(&text, PREVIEW_MAX_CHARS);

        if let Some(pos) = self
            .clipboard
            .iter()
            .position(|e| e.hash == hash && e.text == text)
        {
            let mut existing = self.clipboard.remove(pos);
            existing.created_unix_secs = now_unix_secs;
            existing.preview = preview;
            self.clipboard.insert(0, existing);
            return true;
        }

        let id = self.alloc_id();
        self.clipboard.insert(
            0,
            ClipboardEntry {
                id,
                hash,
                text,
                preview,
                created_unix_secs: now_unix_secs,
                pinned: false,
            },
        );
        evict_unpinned(&mut self.clipboard, MAX_CLIPBOARD_ITEMS, |e| e.pinned);
        true
    }

    /// Inserts or promotes file/folder paths into the file shelf. Returns number of entries updated.
    pub fn push_files(&mut self, paths: &[String], now_unix_secs: i64) -> usize {
        let mut changed = 0usize;
        for raw in paths {
            let trimmed = raw.trim();
            if trimmed.is_empty() {
                continue;
            }
            let norm = trimmed.to_ascii_lowercase();
            let p = Path::new(trimmed);
            let display_name = p
                .file_name()
                .and_then(|s| s.to_str())
                .filter(|s| !s.is_empty())
                .unwrap_or(trimmed)
                .to_string();
            let (is_dir, size_bytes) = std::fs::metadata(p)
                .map(|m| (m.is_dir(), if m.is_file() { Some(m.len()) } else { None }))
                .unwrap_or((false, None));

            if let Some(pos) = self
                .files
                .iter()
                .position(|f| f.path.to_ascii_lowercase() == norm)
            {
                let mut existing = self.files.remove(pos);
                existing.created_unix_secs = now_unix_secs;
                existing.is_dir = is_dir;
                existing.size_bytes = size_bytes;
                self.files.insert(0, existing);
            } else {
                let id = self.alloc_id();
                self.files.insert(
                    0,
                    FileShelfEntry {
                        id,
                        path: trimmed.to_string(),
                        display_name,
                        is_dir,
                        size_bytes,
                        created_unix_secs: now_unix_secs,
                        pinned: false,
                    },
                );
            }
            changed += 1;
        }
        if changed > 0 {
            evict_unpinned(&mut self.files, MAX_FILE_ITEMS, |e| e.pinned);
        }
        changed
    }

    pub fn toggle_pin_clipboard(&mut self, id: u64) -> bool {
        if let Some(entry) = self.clipboard.iter_mut().find(|e| e.id == id) {
            entry.pinned = !entry.pinned;
            return true;
        }
        false
    }

    pub fn delete_clipboard(&mut self, id: u64) -> bool {
        let before = self.clipboard.len();
        self.clipboard.retain(|e| e.id != id);
        self.clipboard.len() != before
    }

    pub fn clear_unpinned_clipboard(&mut self) -> bool {
        let before = self.clipboard.len();
        self.clipboard.retain(|e| e.pinned);
        self.clipboard.len() != before
    }

    pub fn toggle_pin_file(&mut self, id: u64) -> bool {
        if let Some(entry) = self.files.iter_mut().find(|e| e.id == id) {
            entry.pinned = !entry.pinned;
            return true;
        }
        false
    }

    pub fn delete_file(&mut self, id: u64) -> bool {
        let before = self.files.len();
        self.files.retain(|e| e.id != id);
        self.files.len() != before
    }

    pub fn clear_unpinned_files(&mut self) -> bool {
        let before = self.files.len();
        self.files.retain(|e| e.pinned);
        self.files.len() != before
    }

    /// Records a captured screenshot in the Screenshot Gallery and returns its entry ID.
    pub fn push_screenshot(
        &mut self,
        path: &str,
        width: u32,
        height: u32,
        now_unix_secs: i64,
    ) -> Option<u64> {
        let trimmed = path.trim();
        if trimmed.is_empty() || width == 0 || height == 0 {
            return None;
        }
        let norm = trimmed.to_ascii_lowercase();
        let p = Path::new(trimmed);
        let display_name = p
            .file_name()
            .and_then(|s| s.to_str())
            .filter(|s| !s.is_empty())
            .unwrap_or(trimmed)
            .to_string();

        if let Some(pos) = self
            .screenshots
            .iter()
            .position(|s| s.path.to_ascii_lowercase() == norm)
        {
            let mut existing = self.screenshots.remove(pos);
            existing.width = width;
            existing.height = height;
            existing.created_unix_secs = now_unix_secs;
            let id = existing.id;
            self.screenshots.insert(0, existing);
            return Some(id);
        }

        let id = self.alloc_id();
        self.screenshots.insert(
            0,
            ScreenshotShelfEntry {
                id,
                path: trimmed.to_string(),
                display_name,
                width,
                height,
                created_unix_secs: now_unix_secs,
                pinned: false,
            },
        );
        evict_unpinned(&mut self.screenshots, MAX_SCREENSHOT_ITEMS, |s| s.pinned);
        Some(id)
    }

    pub fn toggle_pin_screenshot(&mut self, id: u64) -> bool {
        if let Some(entry) = self.screenshots.iter_mut().find(|e| e.id == id) {
            entry.pinned = !entry.pinned;
            return true;
        }
        false
    }

    pub fn delete_screenshot(&mut self, id: u64) -> bool {
        let before = self.screenshots.len();
        self.screenshots.retain(|e| e.id != id);
        self.screenshots.len() != before
    }

    pub fn clear_unpinned_screenshots(&mut self) -> bool {
        let before = self.screenshots.len();
        self.screenshots.retain(|e| e.pinned);
        self.screenshots.len() != before
    }

    /// Prunes expired unpinned items according to `AppConfig` retention settings.
    pub fn prune_expired(&mut self, cfg: &AppConfig, now_unix_secs: i64) -> bool {
        let mut changed = false;
        if let Some(ttl_secs) = clipboard_ttl_secs(cfg) {
            let before = self.clipboard.len();
            self.clipboard.retain(|e| {
                e.pinned || now_unix_secs.saturating_sub(e.created_unix_secs) <= ttl_secs
            });
            changed |= self.clipboard.len() != before;
        }
        if let Some(ttl_secs) = files_ttl_secs(cfg) {
            let before = self.files.len();
            self.files.retain(|e| {
                e.pinned || now_unix_secs.saturating_sub(e.created_unix_secs) <= ttl_secs
            });
            changed |= self.files.len() != before;
        }
        changed
    }

    /// Returns the earliest Unix timestamp (in seconds) at which any unpinned
    /// clipboard or file shelf entry will expire under `cfg`, or `None` if no
    /// entry has a finite expiry deadline.
    pub fn next_expiry_unix_secs(&self, cfg: &AppConfig) -> Option<i64> {
        let mut earliest: Option<i64> = None;
        if let Some(ttl_secs) = clipboard_ttl_secs(cfg) {
            for entry in &self.clipboard {
                if !entry.pinned {
                    // `prune_expired` removes items once `now - created > ttl`, i.e. at `created + ttl + 1`.
                    let exp = entry
                        .created_unix_secs
                        .saturating_add(ttl_secs)
                        .saturating_add(1);
                    earliest = Some(earliest.map_or(exp, |cur| cur.min(exp)));
                }
            }
        }
        if let Some(ttl_secs) = files_ttl_secs(cfg) {
            for entry in &self.files {
                if !entry.pinned {
                    let exp = entry
                        .created_unix_secs
                        .saturating_add(ttl_secs)
                        .saturating_add(1);
                    earliest = Some(earliest.map_or(exp, |cur| cur.min(exp)));
                }
            }
        }
        earliest
    }

    /// Applies exit-time cleanup (e.g. `FilesRetentionMode::ClearOnExit`).
    pub fn apply_exit_policy(&mut self, cfg: &AppConfig) -> bool {
        if cfg.files_retention == FilesRetentionMode::ClearOnExit {
            self.clear_unpinned_files()
        } else {
            false
        }
    }

    /// Records the Windows clipboard sequence number after DLAND itself writes to the clipboard.
    pub fn record_self_write_sequence(&mut self, seq: u32) {
        self.last_self_write_seq = Some(seq);
    }

    /// Returns `true` and clears the marker if `seq` matches our own write (echo suppression).
    pub fn consume_self_write(&mut self, seq: u32) -> bool {
        if self.last_self_write_seq == Some(seq) {
            self.last_self_write_seq = None;
            true
        } else {
            false
        }
    }

    pub fn to_json_bytes(&self) -> Result<Vec<u8>, serde_json::Error> {
        serde_json::to_vec(self)
    }

    pub fn from_json_bytes(bytes: &[u8]) -> Result<Self, serde_json::Error> {
        let mut store: Self = serde_json::from_slice(bytes)?;
        let max_id = store
            .clipboard
            .iter()
            .map(|e| e.id)
            .chain(store.files.iter().map(|e| e.id))
            .chain(store.screenshots.iter().map(|e| e.id))
            .max()
            .unwrap_or(0);
        store.next_id = store.next_id.max(max_id.saturating_add(1));
        Ok(store)
    }
}

pub fn clipboard_ttl_secs(cfg: &AppConfig) -> Option<i64> {
    match cfg.clipboard_retention {
        ClipboardRetentionMode::OneHour => Some(3_600),
        ClipboardRetentionMode::FiveHours => Some(5 * 3_600),
        ClipboardRetentionMode::TwelveHours => Some(12 * 3_600),
        ClipboardRetentionMode::OneDay => Some(24 * 3_600),
        ClipboardRetentionMode::SevenDays => Some(7 * 24 * 3_600),
        ClipboardRetentionMode::Never => None,
        ClipboardRetentionMode::Custom => {
            Some(i64::from(cfg.clipboard_custom_retention_minutes.clamp(1, 43_200)) * 60)
        }
    }
}

pub fn files_ttl_secs(cfg: &AppConfig) -> Option<i64> {
    match cfg.files_retention {
        FilesRetentionMode::OneHour => Some(3_600),
        FilesRetentionMode::FiveHours => Some(5 * 3_600),
        FilesRetentionMode::TwelveHours => Some(12 * 3_600),
        FilesRetentionMode::OneDay => Some(24 * 3_600),
        FilesRetentionMode::ClearOnExit => None,
        FilesRetentionMode::Custom => {
            Some(i64::from(cfg.files_custom_retention_minutes.clamp(1, 43_200)) * 60)
        }
    }
}

fn evict_unpinned<T, F: Fn(&T) -> bool>(items: &mut Vec<T>, limit: usize, is_pinned: F) {
    while items.len() > limit {
        if let Some(pos) = items.iter().rposition(|item| !is_pinned(item)) {
            items.remove(pos);
        } else {
            break;
        }
    }
}

fn build_preview(text: &str, max_chars: usize) -> String {
    let mut out = String::new();
    let mut prev_ws = false;
    let mut count = 0usize;
    for ch in text.trim().chars() {
        if ch.is_control() || ch.is_whitespace() {
            if !prev_ws && !out.is_empty() {
                if count + 1 >= max_chars {
                    out.push('…');
                    return out;
                }
                out.push(' ');
                count += 1;
                prev_ws = true;
            }
            continue;
        }
        if count + 1 >= max_chars {
            out.push('…');
            return out;
        }
        out.push(ch);
        count += 1;
        prev_ws = false;
    }
    out
}

fn truncate_utf8_bytes(s: &str, max_bytes: usize) -> String {
    if s.len() <= max_bytes {
        return s.to_string();
    }
    let mut end = max_bytes;
    while end > 0 && !s.is_char_boundary(end) {
        end -= 1;
    }
    s[..end].to_string()
}

fn fnv1a_64(bytes: &[u8]) -> u64 {
    let mut hash: u64 = 0xcbf29ce484222325;
    for &b in bytes {
        hash ^= u64::from(b);
        hash = hash.wrapping_mul(0x100000001b3);
    }
    hash
}

#[cfg(windows)]
pub mod win32 {
    use std::fs;
    use std::io::Write;
    use std::path::{Path, PathBuf};

    use windows::Win32::Foundation::{HANDLE, HGLOBAL, HWND};
    use windows::Win32::System::DataExchange::{
        AddClipboardFormatListener, CloseClipboard, EmptyClipboard, GetClipboardData,
        GetClipboardSequenceNumber, OpenClipboard, RemoveClipboardFormatListener, SetClipboardData,
    };
    use windows::Win32::System::Memory::{GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalUnlock};
    use windows::Win32::UI::Shell::{DragQueryFileW, HDROP, ShellExecuteW};
    use windows::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;
    use windows::core::{PCWSTR, w};

    use super::ShelfStore;

    const CF_UNICODETEXT: u32 = 13;
    const CF_HDROP: u32 = 15;
    const SHELF_DPAPI_ENTROPY: &[u8] = b"DLAND-SHELF-V1";

    #[derive(Debug, Clone, PartialEq, Eq)]
    pub enum ClipboardPayload {
        Text(String),
        Files(Vec<String>),
        Empty,
    }

    struct ClipboardGuard;

    impl Drop for ClipboardGuard {
        fn drop(&mut self) {
            unsafe {
                let _ = CloseClipboard();
            }
        }
    }

    pub fn default_shelf_path() -> PathBuf {
        if let Ok(local_app_data) = std::env::var("LOCALAPPDATA")
            && !local_app_data.trim().is_empty()
        {
            return PathBuf::from(local_app_data)
                .join("DLAND")
                .join("shelf.bin");
        }
        std::env::temp_dir().join("DLAND").join("shelf.bin")
    }

    pub fn default_screenshots_dir() -> PathBuf {
        if let Ok(local_app_data) = std::env::var("LOCALAPPDATA")
            && !local_app_data.trim().is_empty()
        {
            return PathBuf::from(local_app_data)
                .join("DLAND")
                .join("screenshots");
        }
        std::env::temp_dir().join("DLAND").join("screenshots")
    }

    /// Encrypts the shelf store with per-user DPAPI and persists atomically via sibling `.tmp`.
    pub fn save_store_dpapi(store: &ShelfStore, path: &Path) -> Result<(), String> {
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent).map_err(|e| format!("create_dir_all: {e}"))?;
        }
        let plain = store
            .to_json_bytes()
            .map_err(|e| format!("serialize shelf: {e}"))?;
        let cipher = dland_win32::dpapi::protect_bytes(&plain, SHELF_DPAPI_ENTROPY)
            .map_err(|e| format!("DPAPI protect: {e}"))?;
        let tmp = path.with_extension("bin.tmp");
        {
            let mut file = fs::File::create(&tmp).map_err(|e| format!("create tmp: {e}"))?;
            file.write_all(&cipher)
                .map_err(|e| format!("write tmp: {e}"))?;
            let _ = file.sync_all();
        }
        fs::rename(&tmp, path).map_err(|e| format!("rename shelf: {e}"))?;
        Ok(())
    }

    /// Loads and decrypts the per-user DPAPI shelf store. Missing files return an empty store.
    pub fn load_store_dpapi(path: &Path) -> Result<ShelfStore, String> {
        if !path.exists() {
            return Ok(ShelfStore::new());
        }
        let cipher = fs::read(path).map_err(|e| format!("read shelf: {e}"))?;
        if cipher.is_empty() {
            return Ok(ShelfStore::new());
        }
        let plain = dland_win32::dpapi::unprotect_bytes(&cipher, SHELF_DPAPI_ENTROPY)
            .map_err(|e| format!("DPAPI unprotect: {e}"))?;
        ShelfStore::from_json_bytes(&plain).map_err(|e| format!("parse shelf: {e}"))
    }

    pub fn register_clipboard_listener(hwnd: HWND) -> bool {
        unsafe { AddClipboardFormatListener(hwnd).is_ok() }
    }

    pub fn unregister_clipboard_listener(hwnd: HWND) {
        unsafe {
            let _ = RemoveClipboardFormatListener(hwnd);
        }
    }

    pub fn clipboard_sequence_number() -> u32 {
        unsafe { GetClipboardSequenceNumber() }
    }

    /// Reads either dropped/copied file paths (`CF_HDROP`) or Unicode text (`CF_UNICODETEXT`).
    pub fn read_clipboard_payload(owner: HWND) -> ClipboardPayload {
        if unsafe { OpenClipboard(Some(owner)) }.is_err() {
            return ClipboardPayload::Empty;
        }
        let _guard = ClipboardGuard;

        if let Ok(handle) = unsafe { GetClipboardData(CF_HDROP) }
            && !handle.is_invalid()
        {
            let hdrop = HDROP(handle.0);
            let count = unsafe { DragQueryFileW(hdrop, u32::MAX, None) };
            if count > 0 {
                let mut paths = Vec::with_capacity((count as usize).min(32));
                for idx in 0..count.min(32) {
                    let needed = unsafe { DragQueryFileW(hdrop, idx, None) };
                    if needed == 0 || needed > 4096 {
                        continue;
                    }
                    let mut buf = vec![0u16; needed as usize + 1];
                    let written = unsafe { DragQueryFileW(hdrop, idx, Some(&mut buf)) };
                    if written > 0 {
                        paths.push(String::from_utf16_lossy(&buf[..written as usize]));
                    }
                }
                if !paths.is_empty() {
                    return ClipboardPayload::Files(paths);
                }
            }
        }

        if let Ok(handle) = unsafe { GetClipboardData(CF_UNICODETEXT) }
            && !handle.is_invalid()
        {
            let hglobal = HGLOBAL(handle.0);
            let alloc_u16 = unsafe { windows::Win32::System::Memory::GlobalSize(hglobal) } / 2;
            let ptr = unsafe { GlobalLock(hglobal) }.cast::<u16>();
            if !ptr.is_null() {
                let mut len = 0usize;
                let max_u16 = alloc_u16.min(super::MAX_CLIPBOARD_TEXT_BYTES / 2);
                unsafe {
                    while len < max_u16 && *ptr.add(len) != 0 {
                        len += 1;
                    }
                    let slice = std::slice::from_raw_parts(ptr, len);
                    let text = String::from_utf16_lossy(slice);
                    let _ = GlobalUnlock(hglobal);
                    if !text.trim().is_empty() {
                        return ClipboardPayload::Text(text);
                    }
                }
            }
        }

        ClipboardPayload::Empty
    }

    /// Writes `text` to the Windows clipboard and returns the new sequence number for echo suppression.
    pub fn write_text_to_clipboard(owner: HWND, text: &str) -> Result<u32, String> {
        let wide: Vec<u16> = text.encode_utf16().chain(std::iter::once(0)).collect();
        let bytes = wide.len() * std::mem::size_of::<u16>();

        unsafe { OpenClipboard(Some(owner)) }.map_err(|e| format!("OpenClipboard: {e}"))?;
        let _guard = ClipboardGuard;
        unsafe { EmptyClipboard() }.map_err(|e| format!("EmptyClipboard: {e}"))?;

        let hmem = unsafe { GlobalAlloc(GMEM_MOVEABLE, bytes) }
            .map_err(|e| format!("GlobalAlloc: {e}"))?;
        let ptr = unsafe { GlobalLock(hmem) };
        if ptr.is_null() {
            let _ = unsafe { windows::Win32::Foundation::GlobalFree(Some(hmem)) };
            return Err("GlobalLock failed".into());
        }
        unsafe {
            std::ptr::copy_nonoverlapping(wide.as_ptr().cast::<u8>(), ptr.cast::<u8>(), bytes);
            let _ = GlobalUnlock(hmem);
            if let Err(e) = SetClipboardData(CF_UNICODETEXT, Some(HANDLE(hmem.0))) {
                let _ = windows::Win32::Foundation::GlobalFree(Some(hmem));
                return Err(format!("SetClipboardData: {e}"));
            }
        }
        Ok(unsafe { GetClipboardSequenceNumber() })
    }

    pub fn open_file_in_shell(path: &str) -> Result<(), String> {
        let wide: Vec<u16> = path.encode_utf16().chain(std::iter::once(0)).collect();
        let rc = unsafe {
            ShellExecuteW(
                None,
                w!("open"),
                PCWSTR(wide.as_ptr()),
                PCWSTR::null(),
                PCWSTR::null(),
                SW_SHOWNORMAL,
            )
        };
        if (rc.0 as isize) <= 32 {
            Err(format!(
                "ShellExecuteW open failed (code {})",
                rc.0 as isize
            ))
        } else {
            Ok(())
        }
    }

    pub fn reveal_file_in_explorer(path: &str) -> Result<(), String> {
        let args = format!("/select,\"{path}\"");
        let args_w: Vec<u16> = args.encode_utf16().chain(std::iter::once(0)).collect();
        let rc = unsafe {
            ShellExecuteW(
                None,
                w!("open"),
                w!("explorer.exe"),
                PCWSTR(args_w.as_ptr()),
                PCWSTR::null(),
                SW_SHOWNORMAL,
            )
        };
        if (rc.0 as isize) <= 32 {
            Err(format!(
                "ShellExecuteW explorer failed (code {})",
                rc.0 as isize
            ))
        } else {
            Ok(())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dedups_pins_expires_and_suppresses_self_write() {
        let mut store = ShelfStore::new();
        assert!(store.push_text("hello world\nsecond line", 1_000));
        assert!(store.push_text("second item", 1_100));
        assert_eq!(store.clipboard.len(), 2);
        assert_eq!(store.clipboard[0].text, "second item");

        // Pin the older item and re-copy it -> promoted to index 0 with pinned preserved.
        let older_id = store.clipboard[1].id;
        assert!(store.toggle_pin_clipboard(older_id));
        assert!(store.push_text("hello world\nsecond line", 1_200));
        assert_eq!(store.clipboard[0].id, older_id);
        assert!(store.clipboard[0].pinned);
        assert_eq!(store.clipboard[0].preview, "hello world second line");

        // Retention expiry removes unpinned item but retains pinned item.
        let cfg = AppConfig {
            clipboard_retention: ClipboardRetentionMode::OneHour,
            ..Default::default()
        };
        assert!(store.prune_expired(&cfg, 1_100 + 3_601));
        assert_eq!(store.clipboard.len(), 1);
        assert_eq!(store.clipboard[0].id, older_id);

        // Self-write echo suppression works once.
        store.record_self_write_sequence(42);
        assert!(store.consume_self_write(42));
        assert!(!store.consume_self_write(42));

        // JSON round-trip restores next_id safely.
        let bytes = store.to_json_bytes().unwrap();
        let mut restored = ShelfStore::from_json_bytes(&bytes).unwrap();
        assert_eq!(restored.clipboard.len(), 1);
        assert!(restored.push_text("after restore", 5_000));
        assert_ne!(restored.clipboard[0].id, older_id);
    }

    #[test]
    fn file_shelf_dedups_and_applies_clear_on_exit() {
        let mut store = ShelfStore::new();
        assert_eq!(
            store.push_files(
                &[
                    "C:\\Users\\demo\\a.txt".into(),
                    "C:\\Users\\demo\\b.png".into()
                ],
                100
            ),
            2
        );
        assert_eq!(store.files.len(), 2);
        let pin_id = store.files[1].id;
        assert!(store.toggle_pin_file(pin_id));

        let cfg = AppConfig {
            files_retention: FilesRetentionMode::ClearOnExit,
            ..Default::default()
        };
        assert!(store.apply_exit_policy(&cfg));
        assert_eq!(store.files.len(), 1);
        assert_eq!(store.files[0].id, pin_id);
    }

    #[test]
    fn screenshot_gallery_dedups_pins_clears_and_round_trips() {
        let mut store = ShelfStore::new();
        let id1 = store
            .push_screenshot("C:\\Shots\\shot_1.png", 1280, 720, 100)
            .unwrap();
        let id2 = store
            .push_screenshot("C:\\Shots\\shot_2.png", 640, 480, 200)
            .unwrap();
        assert_eq!(store.screenshots.len(), 2);
        assert_eq!(store.screenshots[0].id, id2);
        assert!(store.toggle_pin_screenshot(id1));
        assert!(store.clear_unpinned_screenshots());
        assert_eq!(store.screenshots.len(), 1);
        assert_eq!(store.screenshots[0].id, id1);

        let bytes = store.to_json_bytes().unwrap();
        let mut restored = ShelfStore::from_json_bytes(&bytes).unwrap();
        assert_eq!(restored.screenshots.len(), 1);
        let id3 = restored
            .push_screenshot("C:\\Shots\\shot_3.png", 800, 600, 300)
            .unwrap();
        assert!(id3 > id2);
    }

    #[test]
    fn next_expiry_unix_secs_computes_earliest_unpinned_deadline() {
        let mut store = ShelfStore::new();
        let cfg = AppConfig {
            clipboard_retention: ClipboardRetentionMode::OneHour,
            files_retention: FilesRetentionMode::FiveHours,
            ..Default::default()
        };
        assert_eq!(store.next_expiry_unix_secs(&cfg), None);

        assert!(store.push_text("pinned-old", 100));
        let pinned_id = store.clipboard[0].id;
        assert!(store.toggle_pin_clipboard(pinned_id));
        assert_eq!(store.next_expiry_unix_secs(&cfg), None);

        assert!(store.push_text("temp-clip", 2_000));
        assert_eq!(store.push_files(&["C:\\a.txt".into()], 1_000), 1);
        // Clipboard item expires at 2_000 + 3_600 + 1 = 5_601; file item expires at 1_000 + 18_000 + 1 = 19_001.
        assert_eq!(store.next_expiry_unix_secs(&cfg), Some(5_601));

        // Pruning right at the deadline removes the clipboard entry and advances to the file deadline.
        assert!(store.prune_expired(&cfg, 5_601));
        assert_eq!(store.next_expiry_unix_secs(&cfg), Some(19_001));

        // Never / ClearOnExit modes produce no deadline.
        let no_ttl_cfg = AppConfig {
            clipboard_retention: ClipboardRetentionMode::Never,
            files_retention: FilesRetentionMode::ClearOnExit,
            ..Default::default()
        };
        assert_eq!(store.next_expiry_unix_secs(&no_ttl_cfg), None);
    }
}
