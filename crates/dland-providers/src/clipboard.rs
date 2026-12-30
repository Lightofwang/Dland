//! DPAPI-encrypted Clipboard History & File Shelf provider.
//!
//! Tracks clipboard text (`CF_UNICODETEXT`) and copied/dropped files (`CF_HDROP`) via
//! `WM_CLIPBOARDUPDATE`, suppresses self-write echoes via `GetClipboardSequenceNumber`,
//! enforces user-configured retention policies, and persists encrypted snapshots using
//! Windows DPAPI (`%LOCALAPPDATA%\DLAND\shelf.bin`).

use std::path::{Path, PathBuf};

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

    fn clipboard_pinned_prefix_len(&self) -> usize {
        self.clipboard.iter().take_while(|e| e.pinned).count()
    }

    /// Inserts or promotes a clipboard text item. Returns `true` when the store changed.
    pub fn push_text(&mut self, raw: &str, now_unix_secs: i64) -> bool {
        self.push_text_with_preview(raw, now_unix_secs).is_some()
    }

    /// Inserts or promotes a clipboard text item and returns its normalized preview when changed.
    ///
    /// Pinned items always remain fixed at the top of `self.clipboard` above all unpinned items:
    /// - Re-copying a pinned item promotes it to index `0` (top of pinned items).
    /// - Re-copying or inserting an unpinned item places it at the top of the unpinned section
    ///   (immediately after all pinned items).
    pub fn push_text_with_preview(&mut self, raw: &str, now_unix_secs: i64) -> Option<String> {
        if raw.trim().is_empty() {
            return None;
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
            existing.preview = preview.clone();
            let insert_idx = if existing.pinned {
                0
            } else {
                self.clipboard_pinned_prefix_len()
            };
            self.clipboard.insert(insert_idx, existing);
            return Some(preview);
        }

        let id = self.alloc_id();
        let insert_idx = self.clipboard_pinned_prefix_len();
        self.clipboard.insert(
            insert_idx,
            ClipboardEntry {
                id,
                hash,
                text,
                preview: preview.clone(),
                created_unix_secs: now_unix_secs,
                pinned: false,
            },
        );
        evict_unpinned(&mut self.clipboard, MAX_CLIPBOARD_ITEMS, |e| e.pinned);
        Some(preview)
    }

    /// Inserts or promotes file/folder paths into the file shelf without performing blocking
    /// filesystem metadata probes. Returns the number of non-empty paths processed.
    pub fn push_files(&mut self, paths: &[String], now_unix_secs: i64) -> usize {
        self.push_files_internal(paths, now_unix_secs).0
    }

    /// Two-phase non-blocking file enqueue: immediately inserts or promotes paths in memory with
    /// placeholder metadata (`is_dir = false, size_bytes = None` for new entries) and returns
    /// deduplicated `(entry_id, path)` pairs for surviving entries that should have their
    /// filesystem metadata probed on a background I/O worker.
    pub fn push_files_deferred(
        &mut self,
        paths: &[String],
        now_unix_secs: i64,
    ) -> Vec<(u64, String)> {
        self.push_files_internal(paths, now_unix_secs).1
    }

    fn push_files_internal(
        &mut self,
        paths: &[String],
        now_unix_secs: i64,
    ) -> (usize, Vec<(u64, String)>) {
        let mut changed = 0usize;
        let mut touched_ids: Vec<u64> = Vec::new();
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

            let entry_id = if let Some(pos) = self
                .files
                .iter()
                .position(|f| f.path.to_ascii_lowercase() == norm)
            {
                let mut existing = self.files.remove(pos);
                let id = existing.id;
                existing.created_unix_secs = now_unix_secs;
                self.files.insert(0, existing);
                id
            } else {
                let id = self.alloc_id();
                self.files.insert(
                    0,
                    FileShelfEntry {
                        id,
                        path: trimmed.to_string(),
                        display_name,
                        is_dir: false,
                        size_bytes: None,
                        created_unix_secs: now_unix_secs,
                        pinned: false,
                    },
                );
                id
            };
            if !touched_ids.contains(&entry_id) {
                touched_ids.push(entry_id);
            }
            changed += 1;
        }
        if changed > 0 {
            evict_unpinned(&mut self.files, MAX_FILE_ITEMS, |e| e.pinned);
        }
        let pending_probes = touched_ids
            .into_iter()
            .filter_map(|id| {
                self.files
                    .iter()
                    .find(|f| f.id == id)
                    .map(|f| (f.id, f.path.clone()))
            })
            .collect();
        (changed, pending_probes)
    }

    /// Applies background-probed filesystem metadata (`is_dir`, `size_bytes`) to a file shelf
    /// entry if it still exists and its metadata changed. Returns `true` when modified.
    pub fn apply_file_metadata(&mut self, id: u64, is_dir: bool, size_bytes: Option<u64>) -> bool {
        let Some(entry) = self.files.iter_mut().find(|e| e.id == id) else {
            return false;
        };
        if entry.is_dir == is_dir && entry.size_bytes == size_bytes {
            return false;
        }
        entry.is_dir = is_dir;
        entry.size_bytes = size_bytes;
        true
    }

    pub fn toggle_pin_clipboard(&mut self, id: u64) -> bool {
        let Some(pos) = self.clipboard.iter().position(|e| e.id == id) else {
            return false;
        };
        let mut entry = self.clipboard.remove(pos);
        entry.pinned = !entry.pinned;
        if entry.pinned {
            self.clipboard.insert(0, entry);
        } else {
            let pinned_count = self.clipboard_pinned_prefix_len();
            let rel_idx = self.clipboard[pinned_count..]
                .iter()
                .position(|e| (e.created_unix_secs, e.id) < (entry.created_unix_secs, entry.id))
                .unwrap_or(self.clipboard.len() - pinned_count);
            self.clipboard.insert(pinned_count + rel_idx, entry);
        }
        true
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
        store.clipboard.sort_by_key(|e| !e.pinned);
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

fn is_windows_drive_path(s: &str) -> bool {
    let bytes = s.as_bytes();
    bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && matches!(bytes[2], b'\\' | b'/')
}

fn has_uri_scheme(s: &str) -> bool {
    let Some(colon) = s.find(':') else {
        return false;
    };
    if colon == 0 {
        return false;
    }
    let mut chars = s[..colon].chars();
    let Some(first) = chars.next() else {
        return false;
    };
    first.is_ascii_alphabetic()
        && chars.all(|c| c.is_ascii_alphanumeric() || matches!(c, '+' | '-' | '.'))
}

/// Probes filesystem metadata (`is_dir`, `size_bytes`) for a path. Intended to be invoked on a
/// background I/O worker thread so slow disks or SMB shares never block the UI thread.
pub fn probe_file_metadata(path: &Path) -> (bool, Option<u64>) {
    std::fs::metadata(path)
        .map(|m| (m.is_dir(), if m.is_file() { Some(m.len()) } else { None }))
        .unwrap_or((false, None))
}

/// Validates the syntax of a local filesystem path before passing it to Windows Shell APIs.
///
/// Rejects empty strings, NUL/control characters, embedded quotes, UNC/device prefixes
/// (`\\server\share`, `//server/share`, `\\?\...`, `\\.\...`), URI schemes (`http:`, `file:`,
/// `ms-msdt:`, etc.), NTFS alternate data streams, and relative paths.
fn validate_local_shell_path_syntax(raw: &str) -> Result<PathBuf, String> {
    if raw.chars().any(|c| c == '\0' || c.is_control()) {
        return Err("path contains control characters".into());
    }
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err("path is empty".into());
    }
    if trimmed.contains('"') {
        return Err("path contains embedded quotes".into());
    }
    let bytes = trimmed.as_bytes();
    if bytes.len() >= 2 && matches!(bytes[0], b'\\' | b'/') && matches!(bytes[1], b'\\' | b'/') {
        return Err("UNC and device paths are not allowed".into());
    }
    if is_windows_drive_path(trimmed) {
        if trimmed[2..].contains(':') {
            return Err("path contains unexpected ':' character".into());
        }
        return Ok(PathBuf::from(trimmed));
    }
    if has_uri_scheme(trimmed) {
        return Err("URI schemes are not allowed".into());
    }
    #[cfg(not(windows))]
    if trimmed.starts_with('/') {
        if trimmed.contains(':') {
            return Err("path contains unexpected ':' character".into());
        }
        return Ok(PathBuf::from(trimmed));
    }
    Err("path must be an absolute local filesystem path".into())
}

/// Validates that `raw` is a safe, absolute local filesystem path that currently exists on disk.
pub fn validate_local_shell_path(raw: &str) -> Result<PathBuf, String> {
    let path = validate_local_shell_path_syntax(raw)?;
    if !path.exists() {
        return Err("path does not exist".into());
    }
    Ok(path)
}

#[cfg(windows)]
pub mod win32 {
    use std::fs;
    use std::io::Write;
    use std::path::{Path, PathBuf};

    use windows::Win32::Foundation::{HANDLE, HGLOBAL, HWND, RPC_E_CHANGED_MODE};
    use windows::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize};
    use windows::Win32::System::DataExchange::{
        AddClipboardFormatListener, CloseClipboard, EmptyClipboard, GetClipboardData,
        GetClipboardSequenceNumber, OpenClipboard, RemoveClipboardFormatListener, SetClipboardData,
    };
    use windows::Win32::System::Memory::{GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalUnlock};
    use windows::Win32::UI::Shell::Common::ITEMIDLIST;
    use windows::Win32::UI::Shell::{
        DragQueryFileW, HDROP, ILCreateFromPathW, ILFree, SHOpenFolderAndSelectItems, ShellExecuteW,
    };
    use windows::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;
    use windows::core::{PCWSTR, w};

    use super::{ShelfStore, validate_local_shell_path};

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

    struct ComGuard(bool);

    impl ComGuard {
        fn init_sta() -> Result<Self, String> {
            let hr = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) };
            if hr.is_ok() {
                Ok(Self(true))
            } else if hr == RPC_E_CHANGED_MODE {
                Ok(Self(false))
            } else {
                Err(format!("CoInitializeEx failed: {hr:?}"))
            }
        }
    }

    impl Drop for ComGuard {
        fn drop(&mut self) {
            if self.0 {
                unsafe {
                    CoUninitialize();
                }
            }
        }
    }

    struct PidlGuard(*mut ITEMIDLIST);

    impl Drop for PidlGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                unsafe {
                    ILFree(Some(self.0 as *const ITEMIDLIST));
                }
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
        let validated = validate_local_shell_path(path)?;
        let normalized = validated.to_string_lossy().replace('/', "\\");
        let wide: Vec<u16> = normalized
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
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
        let validated = validate_local_shell_path(path)?;
        let _com = ComGuard::init_sta()?;
        let normalized = validated.to_string_lossy().replace('/', "\\");
        let wide: Vec<u16> = normalized
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        let pidl = unsafe { ILCreateFromPathW(PCWSTR(wide.as_ptr())) };
        if pidl.is_null() {
            return Err("ILCreateFromPathW failed".into());
        }
        let _pidl_guard = PidlGuard(pidl);
        unsafe { SHOpenFolderAndSelectItems(pidl, None, 0) }
            .map_err(|e| format!("SHOpenFolderAndSelectItems failed: {e}"))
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

        // JSON round-trip restores next_id safely while keeping pinned item fixed at the top.
        let bytes = store.to_json_bytes().unwrap();
        let mut restored = ShelfStore::from_json_bytes(&bytes).unwrap();
        assert_eq!(restored.clipboard.len(), 1);
        assert!(restored.push_text("after restore", 5_000));
        assert_eq!(restored.clipboard[0].id, older_id);
        assert!(restored.clipboard[0].pinned);
        assert_eq!(restored.clipboard[1].text, "after restore");
        assert_ne!(restored.clipboard[1].id, older_id);
    }

    #[test]
    fn pinning_moves_item_to_top_and_new_entries_stay_below_pinned() {
        let mut store = ShelfStore::new();
        assert!(store.push_text("first", 100));
        assert!(store.push_text("second", 200));
        assert!(store.push_text("third", 300));
        let texts: Vec<&str> = store.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(texts, vec!["third", "second", "first"]);

        // Pinning the oldest item moves it immediately to index 0 (above all unpinned items).
        let first_id = store.clipboard[2].id;
        assert!(store.toggle_pin_clipboard(first_id));
        let texts: Vec<&str> = store.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(texts, vec!["first", "third", "second"]);
        assert!(store.clipboard[0].pinned);
        assert!(!store.clipboard[1].pinned);

        // Pushing new unpinned items keeps the pinned item fixed at index 0.
        let preview = store.push_text_with_preview("fourth", 400);
        assert_eq!(preview.as_deref(), Some("fourth"));
        let texts: Vec<&str> = store.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(texts, vec!["first", "fourth", "third", "second"]);

        // Re-copying an unpinned item promotes it to the top of unpinned items (still below pinned).
        let preview = store.push_text_with_preview("second", 500);
        assert_eq!(preview.as_deref(), Some("second"));
        let texts: Vec<&str> = store.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(texts, vec!["first", "second", "fourth", "third"]);
        assert!(store.clipboard[0].pinned);
        assert!(!store.clipboard[1].pinned);
    }

    #[test]
    fn multiple_pinned_items_stay_ordered_at_top_and_unpin_restores_below_pinned() {
        let mut store = ShelfStore::new();
        assert!(store.push_text("a", 100));
        assert!(store.push_text("b", 200));
        assert!(store.push_text("c", 300));
        assert!(store.push_text("d", 400));

        let id_a = store.clipboard.iter().find(|e| e.text == "a").unwrap().id;
        let id_b = store.clipboard.iter().find(|e| e.text == "b").unwrap().id;

        // Pin b, then pin a -> most-recently-pinned appears at index 0, both above unpinned.
        assert!(store.toggle_pin_clipboard(id_b));
        assert!(store.toggle_pin_clipboard(id_a));
        let texts: Vec<&str> = store.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(texts, vec!["a", "b", "d", "c"]);
        assert!(store.clipboard[0].pinned && store.clipboard[1].pinned);
        assert!(!store.clipboard[2].pinned && !store.clipboard[3].pinned);

        // Inserting a new unpinned item places it below both pinned items.
        assert!(store.push_text("e", 500));
        let texts: Vec<&str> = store.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(texts, vec!["a", "b", "e", "d", "c"]);

        // Re-copying pinned item `b` promotes it to index 0 within the pinned group.
        assert!(store.push_text("b", 600));
        let texts: Vec<&str> = store.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(texts, vec!["b", "a", "e", "d", "c"]);

        // Unpinning `b` (timestamp 600) moves it below remaining pinned `a`,
        // ahead of older unpinned `e` (500).
        assert!(store.toggle_pin_clipboard(id_b));
        let texts: Vec<&str> = store.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(texts, vec!["a", "b", "e", "d", "c"]);
        assert!(store.clipboard[0].pinned);
        assert!(!store.clipboard[1].pinned);

        // Unpinning `a` (timestamp 100) restores it chronologically below all newer unpinned items.
        assert!(store.toggle_pin_clipboard(id_a));
        let texts: Vec<&str> = store.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(texts, vec!["b", "e", "d", "c", "a"]);
        assert!(store.clipboard.iter().all(|e| !e.pinned));
    }

    #[test]
    fn json_reload_preserves_pinned_order_and_normalizes_legacy_unsorted_pins() {
        let mut store = ShelfStore::new();
        assert!(store.push_text("unpinned-old", 100));
        assert!(store.push_text("pinned-first", 200));
        assert!(store.push_text("unpinned-new", 300));
        assert!(store.push_text("pinned-second", 400));

        let p1 = store
            .clipboard
            .iter()
            .find(|e| e.text == "pinned-first")
            .unwrap()
            .id;
        let p2 = store
            .clipboard
            .iter()
            .find(|e| e.text == "pinned-second")
            .unwrap()
            .id;
        assert!(store.toggle_pin_clipboard(p1));
        assert!(store.toggle_pin_clipboard(p2));

        // Round-trip preserves exact pinned-at-top ordering.
        let bytes = store.to_json_bytes().unwrap();
        let restored = ShelfStore::from_json_bytes(&bytes).unwrap();
        let texts: Vec<&str> = restored.clipboard.iter().map(|e| e.text.as_str()).collect();
        assert_eq!(
            texts,
            vec![
                "pinned-second",
                "pinned-first",
                "unpinned-new",
                "unpinned-old"
            ]
        );

        // Simulate legacy shelf.bin where pinned entries were saved below unpinned entries.
        let mut legacy = store.clone();
        legacy.clipboard.reverse();
        assert!(!legacy.clipboard[0].pinned);
        let legacy_bytes = legacy.to_json_bytes().unwrap();
        let normalized = ShelfStore::from_json_bytes(&legacy_bytes).unwrap();
        let texts: Vec<&str> = normalized
            .clipboard
            .iter()
            .map(|e| e.text.as_str())
            .collect();
        assert_eq!(
            texts,
            vec![
                "pinned-first",
                "pinned-second",
                "unpinned-old",
                "unpinned-new"
            ]
        );
        assert!(normalized.clipboard[0].pinned && normalized.clipboard[1].pinned);
        assert!(!normalized.clipboard[2].pinned && !normalized.clipboard[3].pinned);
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

    #[test]
    fn validate_local_shell_path_accepts_existing_local_files_with_commas_and_rejects_unsafe_inputs()
     {
        // Syntax check accepts legal Windows drive paths containing commas and spaces.
        assert_eq!(
            validate_local_shell_path_syntax(r"C:\Users\test\report,test.txt").unwrap(),
            PathBuf::from(r"C:\Users\test\report,test.txt")
        );
        assert_eq!(
            validate_local_shell_path_syntax("D:/Projects/a,b c/file.png").unwrap(),
            PathBuf::from("D:/Projects/a,b c/file.png")
        );

        // Create a real temporary file with a comma in its filename to test end-to-end existence check.
        let dir =
            std::env::temp_dir().join(format!("dland_shell_path_test_{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let existing_file = dir.join("report,test.txt");
        std::fs::write(&existing_file, b"ok").unwrap();
        let missing_file = dir.join("missing,file.txt");
        let _ = std::fs::remove_file(&missing_file);

        let accepted = validate_local_shell_path(existing_file.to_str().unwrap());
        assert_eq!(accepted.as_deref(), Ok(existing_file.as_path()));
        assert!(validate_local_shell_path(missing_file.to_str().unwrap()).is_err());

        // Cleanup temporary test artifacts.
        let _ = std::fs::remove_file(&existing_file);
        let _ = std::fs::remove_dir(&dir);

        // Reject empty/whitespace, UNC/device paths, URI schemes, embedded quotes, control chars,
        // relative paths, and NTFS alternate data streams.
        let rejected = [
            "",
            "   ",
            r"\\server\share\file.txt",
            "//server/share/file.txt",
            r"\/server\share\file.txt",
            r"/\server\share\file.txt",
            r"\\?\C:\Windows\notepad.exe",
            r"\\.\COM1",
            "http://example.com/payload.exe",
            "https://example.com",
            "file:///C:/Windows/System32/calc.exe",
            "ms-msdt:/id PCWDiagnostic",
            "shell:AppsFolder",
            r#"C:\Users\test\report"test.txt"#,
            "C:\\Users\\test\\report\0test.txt",
            "C:\\Users\\test\\report\ntest.txt",
            "C:\\Users\\test\\report\rtest.txt",
            "C:\\Users\\test\\report\ttest.txt",
            r"C:relative.txt",
            r"relative\path\file.txt",
            r"C:\Users\test\file.txt:stream",
        ];
        for bad in rejected {
            assert!(
                validate_local_shell_path_syntax(bad).is_err(),
                "expected syntax rejection for {bad:?}"
            );
            assert!(
                validate_local_shell_path(bad).is_err(),
                "expected full validation rejection for {bad:?}"
            );
        }
    }

    #[test]
    fn evict_unpinned_enforces_clipboard_file_and_screenshot_capacities() {
        // Clipboard capacity: oldest unpinned items are evicted first while pinned items stay intact.
        let mut store = ShelfStore::new();
        for i in 0..(MAX_CLIPBOARD_ITEMS + 5) {
            assert!(store.push_text(&format!("clip-{i}"), i as i64));
            if i == 0 || i == 1 {
                let id = store
                    .clipboard
                    .iter()
                    .find(|e| e.text == format!("clip-{i}"))
                    .unwrap()
                    .id;
                assert!(store.toggle_pin_clipboard(id));
            }
        }
        assert_eq!(store.clipboard.len(), MAX_CLIPBOARD_ITEMS);
        assert!(
            store
                .clipboard
                .iter()
                .any(|e| e.text == "clip-0" && e.pinned)
        );
        assert!(
            store
                .clipboard
                .iter()
                .any(|e| e.text == "clip-1" && e.pinned)
        );
        // Oldest unpinned entries (clip-2..clip-6) were evicted; clip-7 is the oldest surviving unpinned.
        for evicted in 2..7 {
            assert!(
                !store
                    .clipboard
                    .iter()
                    .any(|e| e.text == format!("clip-{evicted}"))
            );
        }
        assert!(store.clipboard.iter().any(|e| e.text == "clip-7"));
        assert!(
            store
                .clipboard
                .iter()
                .any(|e| e.text == format!("clip-{}", MAX_CLIPBOARD_ITEMS + 4))
        );

        // File shelf capacity: oldest unpinned files are evicted first while pinned files remain.
        let mut file_store = ShelfStore::new();
        for i in 0..(MAX_FILE_ITEMS + 4) {
            let path = format!("C:\\Files\\file_{i}.txt");
            assert_eq!(file_store.push_files(&[path], i as i64), 1);
            if i == 0 {
                let id = file_store.files[0].id;
                assert!(file_store.toggle_pin_file(id));
            }
        }
        assert_eq!(file_store.files.len(), MAX_FILE_ITEMS);
        assert!(
            file_store
                .files
                .iter()
                .any(|f| f.path == "C:\\Files\\file_0.txt" && f.pinned)
        );
        for evicted in 1..5 {
            assert!(
                !file_store
                    .files
                    .iter()
                    .any(|f| f.path == format!("C:\\Files\\file_{evicted}.txt"))
            );
        }
        assert!(
            file_store
                .files
                .iter()
                .any(|f| f.path == "C:\\Files\\file_5.txt")
        );

        // Screenshot gallery capacity: oldest unpinned screenshots are evicted first while pinned remain.
        let mut shot_store = ShelfStore::new();
        for i in 0..(MAX_SCREENSHOT_ITEMS + 3) {
            let path = format!("C:\\Shots\\shot_{i}.png");
            let id = shot_store
                .push_screenshot(&path, 800, 600, i as i64)
                .unwrap();
            if i == 0 {
                assert!(shot_store.toggle_pin_screenshot(id));
            }
        }
        assert_eq!(shot_store.screenshots.len(), MAX_SCREENSHOT_ITEMS);
        assert!(
            shot_store
                .screenshots
                .iter()
                .any(|s| s.path == "C:\\Shots\\shot_0.png" && s.pinned)
        );
        for evicted in 1..4 {
            assert!(
                !shot_store
                    .screenshots
                    .iter()
                    .any(|s| s.path == format!("C:\\Shots\\shot_{evicted}.png"))
            );
        }
        assert!(
            shot_store
                .screenshots
                .iter()
                .any(|s| s.path == "C:\\Shots\\shot_4.png")
        );

        // All-pinned guard: evict_unpinned breaks safely without removing pinned items or looping.
        let mut all_pinned: Vec<(usize, bool)> = (0..5).map(|i| (i, true)).collect();
        evict_unpinned(&mut all_pinned, 2, |item| item.1);
        assert_eq!(all_pinned.len(), 5);
    }

    #[test]
    fn truncate_utf8_bytes_backtracks_on_multibyte_boundaries_and_small_limits() {
        // Short input within limit is returned unchanged.
        assert_eq!(truncate_utf8_bytes("hello", 10), "hello");

        // 3-byte CJK characters: "你好世界" is 12 bytes (3 bytes each).
        let cjk = "你好世界";
        assert_eq!(truncate_utf8_bytes(cjk, 7), "你好");
        assert_eq!(truncate_utf8_bytes(cjk, 6), "你好");
        assert_eq!(truncate_utf8_bytes(cjk, 5), "你");
        assert_eq!(truncate_utf8_bytes(cjk, 2), "");
        assert_eq!(truncate_utf8_bytes(cjk, 0), "");

        // 4-byte emoji characters: "🚀🎉🔥" is 12 bytes (4 bytes each).
        let emojis = "🚀🎉🔥";
        assert_eq!(truncate_utf8_bytes(emojis, 9), "🚀🎉");
        assert_eq!(truncate_utf8_bytes(emojis, 7), "🚀");
        assert_eq!(truncate_utf8_bytes(emojis, 3), "");

        // End-to-end push_text with multi-byte text crossing MAX_CLIPBOARD_TEXT_BYTES (16384).
        // Prefixing with 1 ASCII byte ensures 16384 falls inside a 3-byte CJK char.
        let mut store = ShelfStore::new();
        let long_cjk = format!("a{}", "中".repeat(6_000));
        assert!(long_cjk.len() > MAX_CLIPBOARD_TEXT_BYTES);
        assert!(store.push_text(&long_cjk, 100));
        assert!(store.clipboard[0].text.len() <= MAX_CLIPBOARD_TEXT_BYTES);
        assert_eq!(
            store.clipboard[0].text.len(),
            1 + ((MAX_CLIPBOARD_TEXT_BYTES - 1) / 3) * 3
        );
        assert!(store.clipboard[0].text.starts_with("a中"));
    }

    #[test]
    fn build_preview_clips_with_ellipsis_on_whitespace_and_non_whitespace_boundaries() {
        // Input below limit collapses internal whitespace/control chars without ellipsis.
        assert_eq!(
            build_preview("  hello\t\n  world  ", PREVIEW_MAX_CHARS),
            "hello world"
        );

        // Exceeds PREVIEW_MAX_CHARS (96) on a whitespace boundary (95 non-ws chars followed by space + word).
        let ws_boundary_input = format!("{} tail", "a".repeat(PREVIEW_MAX_CHARS - 1));
        let ws_preview = build_preview(&ws_boundary_input, PREVIEW_MAX_CHARS);
        assert_eq!(ws_preview.chars().count(), PREVIEW_MAX_CHARS);
        assert!(ws_preview.ends_with('…'));
        assert_eq!(
            ws_preview,
            format!("{}…", "a".repeat(PREVIEW_MAX_CHARS - 1))
        );

        // Exceeds PREVIEW_MAX_CHARS (96) on a non-whitespace character.
        let non_ws_input = "b".repeat(PREVIEW_MAX_CHARS + 10);
        let non_ws_preview = build_preview(&non_ws_input, PREVIEW_MAX_CHARS);
        assert_eq!(non_ws_preview.chars().count(), PREVIEW_MAX_CHARS);
        assert!(non_ws_preview.ends_with('…'));
        assert_eq!(
            non_ws_preview,
            format!("{}…", "b".repeat(PREVIEW_MAX_CHARS - 1))
        );
    }

    #[test]
    fn retention_ttl_secs_covers_all_variants_and_custom_clamps() {
        let cases_clip = [
            (ClipboardRetentionMode::OneHour, 0, Some(3_600)),
            (ClipboardRetentionMode::FiveHours, 0, Some(5 * 3_600)),
            (ClipboardRetentionMode::TwelveHours, 0, Some(12 * 3_600)),
            (ClipboardRetentionMode::OneDay, 0, Some(24 * 3_600)),
            (ClipboardRetentionMode::SevenDays, 0, Some(7 * 24 * 3_600)),
            (ClipboardRetentionMode::Never, 0, None),
            (ClipboardRetentionMode::Custom, 0, Some(60)),
            (ClipboardRetentionMode::Custom, 1, Some(60)),
            (ClipboardRetentionMode::Custom, 45, Some(45 * 60)),
            (ClipboardRetentionMode::Custom, 43_200, Some(43_200 * 60)),
            (ClipboardRetentionMode::Custom, 99_999, Some(43_200 * 60)),
        ];
        for (mode, custom_mins, expected) in cases_clip {
            let cfg = AppConfig {
                clipboard_retention: mode,
                clipboard_custom_retention_minutes: custom_mins,
                ..Default::default()
            };
            assert_eq!(clipboard_ttl_secs(&cfg), expected);
        }

        let cases_files = [
            (FilesRetentionMode::OneHour, 0, Some(3_600)),
            (FilesRetentionMode::FiveHours, 0, Some(5 * 3_600)),
            (FilesRetentionMode::TwelveHours, 0, Some(12 * 3_600)),
            (FilesRetentionMode::OneDay, 0, Some(24 * 3_600)),
            (FilesRetentionMode::ClearOnExit, 0, None),
            (FilesRetentionMode::Custom, 0, Some(60)),
            (FilesRetentionMode::Custom, 1, Some(60)),
            (FilesRetentionMode::Custom, 90, Some(90 * 60)),
            (FilesRetentionMode::Custom, 43_200, Some(43_200 * 60)),
            (FilesRetentionMode::Custom, 100_000, Some(43_200 * 60)),
        ];
        for (mode, custom_mins, expected) in cases_files {
            let cfg = AppConfig {
                files_retention: mode,
                files_custom_retention_minutes: custom_mins,
                ..Default::default()
            };
            assert_eq!(files_ttl_secs(&cfg), expected);
        }
    }

    #[test]
    fn prune_expired_enforces_exact_boundaries_and_exit_policy_respects_non_clear_modes() {
        let mut store = ShelfStore::new();
        assert!(store.push_text("pinned-clip", 1_000));
        let pinned_clip_id = store.clipboard[0].id;
        assert!(store.toggle_pin_clipboard(pinned_clip_id));
        assert!(store.push_text("temp-clip", 1_000));

        assert_eq!(
            store.push_files(
                &["C:\\Shelf\\pinned.txt".into(), "C:\\Shelf\\temp.txt".into()],
                1_000
            ),
            2
        );
        let pinned_file_id = store
            .files
            .iter()
            .find(|f| f.path == "C:\\Shelf\\pinned.txt")
            .unwrap()
            .id;
        assert!(store.toggle_pin_file(pinned_file_id));

        let cfg = AppConfig {
            clipboard_retention: ClipboardRetentionMode::OneHour,
            files_retention: FilesRetentionMode::OneHour,
            ..Default::default()
        };

        // At exact age == ttl_secs (3600), unpinned items are still retained.
        assert!(!store.prune_expired(&cfg, 1_000 + 3_600));
        assert_eq!(store.clipboard.len(), 2);
        assert_eq!(store.files.len(), 2);

        // apply_exit_policy is a no-op when FilesRetentionMode is not ClearOnExit.
        assert!(!store.apply_exit_policy(&cfg));
        assert_eq!(store.files.len(), 2);

        // At age == ttl_secs + 1 (3601), unpinned items expire while pinned items stay intact.
        assert!(store.prune_expired(&cfg, 1_000 + 3_601));
        assert_eq!(store.clipboard.len(), 1);
        assert_eq!(store.clipboard[0].id, pinned_clip_id);
        assert_eq!(store.files.len(), 1);
        assert_eq!(store.files[0].id, pinned_file_id);
    }

    #[test]
    fn crud_delete_clear_and_unknown_id_guards() {
        let mut store = ShelfStore::new();
        assert!(store.push_text("keep-pinned", 100));
        assert!(store.push_text("delete-me", 200));
        assert!(store.push_text("clear-me", 300));
        let keep_id = store
            .clipboard
            .iter()
            .find(|e| e.text == "keep-pinned")
            .unwrap()
            .id;
        let del_clip_id = store
            .clipboard
            .iter()
            .find(|e| e.text == "delete-me")
            .unwrap()
            .id;
        assert!(store.toggle_pin_clipboard(keep_id));

        assert!(store.delete_clipboard(del_clip_id));
        assert!(!store.delete_clipboard(del_clip_id));
        assert!(!store.delete_clipboard(999_999));

        assert!(store.clear_unpinned_clipboard());
        assert_eq!(store.clipboard.len(), 1);
        assert_eq!(store.clipboard[0].id, keep_id);
        assert!(!store.clear_unpinned_clipboard());

        assert_eq!(
            store.push_files(&["C:\\a.txt".into(), "C:\\b.txt".into()], 400),
            2
        );
        let del_file_id = store.files[0].id;
        assert!(store.delete_file(del_file_id));
        assert!(!store.delete_file(del_file_id));
        assert!(!store.delete_file(999_999));

        let shot_id = store
            .push_screenshot("C:\\Shots\\only.png", 640, 480, 500)
            .unwrap();
        assert!(store.delete_screenshot(shot_id));
        assert!(!store.delete_screenshot(shot_id));
        assert!(!store.delete_screenshot(999_999));

        // Unknown-ID toggle_pin calls return false.
        assert!(!store.toggle_pin_clipboard(999_999));
        assert!(!store.toggle_pin_file(999_999));
        assert!(!store.toggle_pin_screenshot(999_999));
    }

    #[test]
    fn duplicate_path_promotion_and_empty_or_zero_dimension_guards() {
        let mut store = ShelfStore::new();

        // Empty/whitespace guards for clipboard text, files, and screenshots.
        assert!(!store.push_text("", 100));
        assert!(!store.push_text("   \t\n  ", 100));
        assert_eq!(store.push_text_with_preview("  \r\n ", 100), None);
        assert!(store.clipboard.is_empty());

        assert_eq!(store.push_files(&[], 100), 0);
        assert_eq!(store.push_files(&["".into(), "   \t ".into()], 100), 0);
        assert!(store.files.is_empty());

        assert_eq!(store.push_screenshot("", 100, 100, 100), None);
        assert_eq!(store.push_screenshot("   ", 100, 100, 100), None);
        assert_eq!(
            store.push_screenshot("C:\\Shots\\zero_w.png", 0, 100, 100),
            None
        );
        assert_eq!(
            store.push_screenshot("C:\\Shots\\zero_h.png", 100, 0, 100),
            None
        );
        assert!(store.screenshots.is_empty());

        // Case-insensitive duplicate path promotion in push_files.
        assert_eq!(
            store.push_files(
                &[
                    "C:\\Users\\Demo\\Alpha.txt".into(),
                    "C:\\Users\\Demo\\Beta.txt".into()
                ],
                100
            ),
            2
        );
        let alpha_id = store
            .files
            .iter()
            .find(|f| f.path == "C:\\Users\\Demo\\Alpha.txt")
            .unwrap()
            .id;
        assert!(store.toggle_pin_file(alpha_id));
        assert_eq!(
            store.push_files(&["c:\\users\\demo\\alpha.txt".into()], 250),
            1
        );
        assert_eq!(store.files.len(), 2);
        assert_eq!(store.files[0].id, alpha_id);
        assert_eq!(store.files[0].created_unix_secs, 250);
        assert!(store.files[0].pinned);

        // Case-insensitive duplicate path promotion in push_screenshot.
        let s1 = store
            .push_screenshot("C:\\Shots\\Capture_01.PNG", 800, 600, 100)
            .unwrap();
        let s2 = store
            .push_screenshot("C:\\Shots\\Capture_02.PNG", 640, 480, 200)
            .unwrap();
        assert_eq!(store.screenshots[0].id, s2);
        let promoted_id = store
            .push_screenshot("c:\\shots\\capture_01.png", 1920, 1080, 350)
            .unwrap();
        assert_eq!(promoted_id, s1);
        assert_eq!(store.screenshots.len(), 2);
        assert_eq!(store.screenshots[0].id, s1);
        assert_eq!(store.screenshots[0].width, 1920);
        assert_eq!(store.screenshots[0].height, 1080);
        assert_eq!(store.screenshots[0].created_unix_secs, 350);
    }

    #[test]
    fn push_files_deferred_enqueues_without_metadata_and_applies_probed_updates() {
        let dir =
            std::env::temp_dir().join(format!("dland_push_files_deferred_{}", std::process::id()));
        let _ = std::fs::create_dir_all(&dir);
        let file_path = dir.join("sample.bin");
        std::fs::write(&file_path, b"hello world!").unwrap();

        let dir_str = dir.to_string_lossy().into_owned();
        let file_str = file_path.to_string_lossy().into_owned();
        let missing_str = dir.join("missing.txt").to_string_lossy().into_owned();

        let mut store = ShelfStore::new();
        let probes = store.push_files_deferred(
            &[file_str.clone(), dir_str.clone(), file_str.clone()],
            1_000,
        );
        // Duplicate path in same batch is deduplicated in probe list.
        assert_eq!(probes.len(), 2);
        // Initial enqueue does not perform blocking metadata probing.
        for entry in &store.files {
            assert!(!entry.is_dir);
            assert_eq!(entry.size_bytes, None);
        }

        // Background probe resolves file size and directory flag.
        let (file_id, _) = probes.iter().find(|(_, p)| p == &file_str).unwrap();
        let (dir_id, _) = probes.iter().find(|(_, p)| p == &dir_str).unwrap();
        let (f_is_dir, f_size) = probe_file_metadata(&file_path);
        assert!(!f_is_dir);
        assert_eq!(f_size, Some(12));
        let (d_is_dir, d_size) = probe_file_metadata(&dir);
        assert!(d_is_dir);
        assert_eq!(d_size, None);
        assert_eq!(probe_file_metadata(Path::new(&missing_str)), (false, None));

        assert!(store.apply_file_metadata(*file_id, f_is_dir, f_size));
        // Re-applying identical metadata is a no-op.
        assert!(!store.apply_file_metadata(*file_id, f_is_dir, f_size));
        assert!(store.apply_file_metadata(*dir_id, d_is_dir, d_size));

        // Deleting an entry causes stale metadata updates to be discarded.
        assert!(store.delete_file(*file_id));
        assert!(!store.apply_file_metadata(*file_id, false, Some(999)));

        let _ = std::fs::remove_file(&file_path);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
