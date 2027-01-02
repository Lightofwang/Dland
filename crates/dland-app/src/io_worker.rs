//! Dedicated asynchronous I/O, WIC image decoding, and coalesced DPAPI persistence worker.
//!
//! Keeps all blocking disk reads/writes, WIC full-resolution image decoding/downscaling,
//! filesystem metadata probing, and Windows DPAPI (`CryptProtectData`) encryption completely
//! off the 240Hz UI thread. Completed results are delivered back to the island window via
//! a coalesced `PostMessageW` notification (`WM_WORKER_IO`).

#![cfg_attr(not(windows), allow(dead_code))]

use std::collections::{HashMap, HashSet, VecDeque};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

use dland_core::config::{ScreenshotConfig, ScreenshotFormat};
use dland_providers::clipboard::ShelfStore;
use dland_render::ThumbnailPreview;

/// Maximum number of non-blocking `WM_TIMER` retries when `OpenClipboard` is temporarily occupied.
pub const CLIPBOARD_RETRY_MAX_ATTEMPTS: u8 = 8;

/// Delay between non-blocking `WM_TIMER` clipboard retry attempts.
pub const CLIPBOARD_RETRY_INTERVAL_MS: u32 = 10;

/// Pre-allocated clipboard image handle bundle built on `dland-io-worker`.
#[cfg(windows)]
pub type ClipboardImagePayload = dland_capture::export::win32::PreparedClipboardImage;

/// Cross-platform stand-in for `PreparedClipboardImage` in non-Windows unit tests.
#[cfg(not(windows))]
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ClipboardImagePayload {
    pub width: u32,
    pub height: u32,
}

/// Debounce window for coalescing rapid `ShelfStore` DPAPI saves into a single background write.
pub const SHELF_SAVE_DEBOUNCE: Duration = Duration::from_millis(250);

/// Maximum number of in-memory PNG payloads kept as fallback while background writes are in flight.
pub const MAX_PENDING_PNG_CACHE: usize = 8;

/// Maximum number of queued thumbnail decode requests retained in the pending deque.
const MAX_QUEUED_THUMBS: usize = 48;

#[derive(Debug, Clone)]
pub struct ThumbDecodeRequest {
    pub id: u64,
    pub path: PathBuf,
    pub in_memory_png: Option<Arc<[u8]>>,
}

#[derive(Debug, Clone)]
pub struct ThumbDecodeResult {
    pub id: u64,
    pub thumb: Option<(u32, u32, Vec<u8>)>,
}

#[derive(Debug, Clone)]
pub struct PngWriteRequest {
    pub path: PathBuf,
    pub png_bytes: Arc<[u8]>,
}

#[derive(Debug, Clone)]
pub struct CopyScreenshotRequest {
    pub request_id: u64,
    pub path: PathBuf,
    pub in_memory_png: Option<Arc<[u8]>>,
}

#[derive(Debug)]
pub enum CopyScreenshotOutcome {
    MissingFile,
    DecodeFailed,
    Ready {
        width: u32,
        height: u32,
        prepared_clipboard: ClipboardImagePayload,
    },
}

#[derive(Debug)]
pub struct CopyScreenshotResult {
    pub request_id: u64,
    pub outcome: CopyScreenshotOutcome,
}

/// Full asynchronous screenshot export request executed on `dland-io-worker`.
#[derive(Debug, Clone)]
pub struct ExportScreenshotRequest {
    pub export_id: u64,
    pub copy_request_id: Option<u64>,
    pub width: u32,
    pub height: u32,
    pub bgra: Arc<Vec<u8>>,
    pub config: ScreenshotConfig,
    pub copy_attempted: bool,
    pub save_attempted: bool,
    pub save_as_target: Option<(PathBuf, ScreenshotFormat)>,
    /// Single-write gallery target (`DLAND_shot_{now_unix_ms}.png`) used when `save_attempted` is
    /// false (copy-only / pin mode) or if explicit disk save fails, eliminating duplicate writes
    /// to `DLAND_last_screenshot.png`.
    pub gallery_fallback_path: Option<PathBuf>,
    pub pinned: bool,
    pub pin_failed: bool,
    pub now_unix_secs: i64,
}

/// Result of an asynchronous screenshot export delivered back to the UI thread via `WM_WORKER_IO`.
#[derive(Debug)]
pub struct ExportScreenshotResult {
    pub export_id: u64,
    pub copy_request_id: Option<u64>,
    pub width: u32,
    pub height: u32,
    pub thumbnail: Option<(u32, u32, Vec<u8>)>,
    pub saved_path: Option<PathBuf>,
    pub save_attempted: bool,
    pub save_failed: bool,
    pub gallery_path: Option<PathBuf>,
    pub copy_attempted: bool,
    pub prepared_clipboard: Option<ClipboardImagePayload>,
    pub pinned: bool,
    pub pin_failed: bool,
    pub now_unix_secs: i64,
}

/// Async export operation initiated by a floating pin window (`Ctrl+C`, `Ctrl+S`, or menu).
#[derive(Debug, Clone)]
pub enum PinExportKind {
    Copy { request_id: u64, jpeg_quality: u8 },
    Save { config: ScreenshotConfig },
}

#[derive(Debug, Clone)]
pub struct PinExportRequest {
    pub width: u32,
    pub height: u32,
    pub bgra: Arc<Vec<u8>>,
    pub kind: PinExportKind,
}

#[derive(Debug)]
pub struct PinCopyResult {
    pub request_id: u64,
    pub width: u32,
    pub height: u32,
    pub prepared_clipboard: Option<ClipboardImagePayload>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FileMetadataRequest {
    pub id: u64,
    pub path: PathBuf,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FileMetadataResult {
    pub id: u64,
    pub is_dir: bool,
    pub size_bytes: Option<u64>,
}

#[derive(Debug, Clone)]
pub struct ShelfSaveRequest {
    pub store: ShelfStore,
    pub path: PathBuf,
}

#[derive(Debug)]
pub enum IoWorkItem {
    ExportScreenshot(ExportScreenshotRequest),
    PinExport(PinExportRequest),
    CopyScreenshot(CopyScreenshotRequest),
    WriteScreenshotPng(PngWriteRequest),
    DecodeThumb(ThumbDecodeRequest),
    ProbeFileMetadata(Vec<FileMetadataRequest>),
    SaveShelf(ShelfSaveRequest),
}

#[derive(Debug)]
pub enum IoCompletion {
    ScreenshotExported(Box<ExportScreenshotResult>),
    PinCopyReady(PinCopyResult),
    PinSaveFinished { path: Option<PathBuf>, ok: bool },
    ThumbDecoded(ThumbDecodeResult),
    CopyScreenshotReady(CopyScreenshotResult),
    PngWriteFinished { path: PathBuf, ok: bool },
    FileMetadataProbed(Vec<FileMetadataResult>),
}

struct PendingShelfSave {
    req: ShelfSaveRequest,
    ready_at: Instant,
}

#[derive(Default)]
struct IoQueueState {
    pending_exports: VecDeque<ExportScreenshotRequest>,
    pending_pin_exports: VecDeque<PinExportRequest>,
    pending_copy: Option<CopyScreenshotRequest>,
    pending_png_writes: VecDeque<PngWriteRequest>,
    pending_thumbs: VecDeque<ThumbDecodeRequest>,
    pending_metadata: Vec<FileMetadataRequest>,
    pending_shelf_save: Option<PendingShelfSave>,
    in_flight_writes: HashMap<PathBuf, usize>,
    shutdown: bool,
}

/// Priority-ordered, coalescing work queue shared between the UI thread and the async I/O worker.
pub struct IoWorkQueue {
    state: Mutex<IoQueueState>,
    wake: Condvar,
    write_done: Condvar,
    debounce: Duration,
}

impl Default for IoWorkQueue {
    fn default() -> Self {
        Self::new(SHELF_SAVE_DEBOUNCE)
    }
}

impl IoWorkQueue {
    pub fn new(debounce: Duration) -> Self {
        Self {
            state: Mutex::new(IoQueueState::default()),
            wake: Condvar::new(),
            write_done: Condvar::new(),
            debounce,
        }
    }

    fn track_in_flight_path_locked(guard: &mut IoQueueState, path: PathBuf) {
        *guard.in_flight_writes.entry(path).or_insert(0) += 1;
    }

    /// Marks an in-flight disk write path as finished and wakes any drag-out waiter.
    pub fn mark_path_finished(&self, path: &Path) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if let Some(count) = guard.in_flight_writes.get_mut(path) {
            if *count <= 1 {
                guard.in_flight_writes.remove(path);
            } else {
                *count -= 1;
            }
            self.write_done.notify_all();
        }
    }

    /// Waits up to `timeout` for any in-flight write targeting `path` to finish.
    /// Returns `true` if the path is no longer in flight before `timeout` elapses.
    pub fn wait_for_path_written(&self, path: &Path, timeout: Duration) -> bool {
        let Ok(mut guard) = self.state.lock() else {
            return false;
        };
        let deadline = Instant::now() + timeout;
        while guard.in_flight_writes.contains_key(path) {
            let now = Instant::now();
            if now >= deadline {
                return false;
            }
            let wait_for = deadline.saturating_duration_since(now);
            match self.write_done.wait_timeout(guard, wait_for) {
                Ok((g, _)) => guard = g,
                Err(_) => return false,
            }
        }
        true
    }

    /// Queues a high-priority full screenshot export (WIC encode + thumbnail + clipboard prep +
    /// single-path atomic disk write).
    pub fn enqueue_screenshot_export(&self, req: ExportScreenshotRequest) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if guard.shutdown {
            return;
        }
        if let Some(path) = &req.gallery_fallback_path {
            Self::track_in_flight_path_locked(&mut guard, path.clone());
        }
        guard.pending_exports.push_back(req);
        self.wake.notify_one();
    }

    /// Queues a high-priority pin window copy or save request.
    pub fn enqueue_pin_export(&self, req: PinExportRequest) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if guard.shutdown {
            return;
        }
        // Coalesce rapid pin copy requests so only the latest pin copy is prepared, while
        // preserving all explicit Save requests in FIFO order.
        if matches!(req.kind, PinExportKind::Copy { .. }) {
            guard
                .pending_pin_exports
                .retain(|existing| !matches!(existing.kind, PinExportKind::Copy { .. }));
        }
        guard.pending_pin_exports.push_back(req);
        self.wake.notify_one();
    }

    /// Schedules a DPAPI shelf save with latest-snapshot coalescing and debounce.
    pub fn schedule_shelf_save(&self, store: ShelfStore, path: PathBuf) {
        self.schedule_shelf_save_at(store, path, Instant::now());
    }

    pub fn schedule_shelf_save_at(&self, store: ShelfStore, path: PathBuf, now: Instant) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if guard.shutdown {
            return;
        }
        guard.pending_shelf_save = Some(PendingShelfSave {
            req: ShelfSaveRequest { store, path },
            ready_at: now + self.debounce,
        });
        self.wake.notify_one();
    }

    /// Queues an atomic PNG write for a newly captured screenshot.
    pub fn enqueue_png_write(&self, req: PngWriteRequest) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if guard.shutdown {
            return;
        }
        Self::track_in_flight_path_locked(&mut guard, req.path.clone());
        guard.pending_png_writes.push_back(req);
        self.wake.notify_one();
    }

    /// Enqueues visible-page thumbnail decode requests at the front of the queue (preserving
    /// visual card order) so rapid gallery paging always decodes the current page first.
    pub fn enqueue_visible_thumbs(&self, requests: Vec<ThumbDecodeRequest>) {
        if requests.is_empty() {
            return;
        }
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if guard.shutdown {
            return;
        }
        for req in requests.into_iter().rev() {
            guard
                .pending_thumbs
                .retain(|existing| existing.id != req.id);
            guard.pending_thumbs.push_front(req);
        }
        while guard.pending_thumbs.len() > MAX_QUEUED_THUMBS {
            guard.pending_thumbs.pop_back();
        }
        self.wake.notify_one();
    }

    /// Schedules a background screenshot decode for clipboard copy (latest click wins).
    pub fn enqueue_copy_screenshot(&self, req: CopyScreenshotRequest) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if guard.shutdown {
            return;
        }
        guard.pending_copy = Some(req);
        self.wake.notify_one();
    }

    /// Queues background `std::fs::metadata` probes for newly dropped file shelf entries.
    pub fn enqueue_file_metadata(&self, requests: Vec<FileMetadataRequest>) {
        if requests.is_empty() {
            return;
        }
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        if guard.shutdown {
            return;
        }
        for req in requests {
            if let Some(existing) = guard.pending_metadata.iter_mut().find(|r| r.id == req.id) {
                existing.path = req.path;
            } else {
                guard.pending_metadata.push(req);
            }
        }
        self.wake.notify_one();
    }

    /// Signals shutdown, discards UI-only work, and wakes the worker to flush all pending
    /// screenshot exports, pin disk saves, PNG writes, and any coalesced DPAPI shelf save before
    /// exiting.
    pub fn request_flush_and_shutdown(&self) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        guard.shutdown = true;
        guard.pending_copy = None;
        guard
            .pending_pin_exports
            .retain(|req| matches!(req.kind, PinExportKind::Save { .. }));
        guard.pending_thumbs.clear();
        guard.pending_metadata.clear();
        self.wake.notify_all();
    }

    pub fn is_shutdown(&self) -> bool {
        self.state.lock().map_or(true, |g| g.shutdown)
    }

    /// Fallback drain used only if the background worker thread could not be spawned.
    pub fn take_unflushed_persistence(&self) -> (Vec<PngWriteRequest>, Option<ShelfSaveRequest>) {
        let Ok(mut guard) = self.state.lock() else {
            return (Vec::new(), None);
        };
        let pngs = guard.pending_png_writes.drain(..).collect();
        let shelf = guard.pending_shelf_save.take().map(|s| s.req);
        (pngs, shelf)
    }

    /// Fallback drain for pending screenshot exports and pin disk saves if the worker thread
    /// could not be spawned.
    pub fn take_unflushed_exports(&self) -> (Vec<ExportScreenshotRequest>, Vec<PinExportRequest>) {
        let Ok(mut guard) = self.state.lock() else {
            return (Vec::new(), Vec::new());
        };
        let exports = guard.pending_exports.drain(..).collect();
        let pin_saves = guard
            .pending_pin_exports
            .drain(..)
            .filter(|req| matches!(req.kind, PinExportKind::Save { .. }))
            .collect();
        (exports, pin_saves)
    }

    /// Non-blocking deterministic dequeue at `now`, returning either the next ready work item or
    /// the remaining wait duration until a debounced shelf save becomes due.
    #[cfg(test)]
    pub fn try_take_next_at(&self, now: Instant) -> Result<Option<IoWorkItem>, Duration> {
        let Ok(mut guard) = self.state.lock() else {
            return Ok(None);
        };
        Self::pop_next_locked(&mut guard, now)
    }

    /// Blocks until either a work item is ready or shutdown completes with all persistence flushed.
    pub fn take_next_blocking(&self) -> Option<IoWorkItem> {
        let Ok(mut guard) = self.state.lock() else {
            return None;
        };
        loop {
            match Self::pop_next_locked(&mut guard, Instant::now()) {
                Ok(Some(item)) => return Some(item),
                Ok(None) => {
                    if guard.shutdown {
                        return None;
                    }
                    guard = match self.wake.wait(guard) {
                        Ok(g) => g,
                        Err(_) => return None,
                    };
                }
                Err(wait_for) => {
                    guard = match self.wake.wait_timeout(guard, wait_for) {
                        Ok((g, _)) => g,
                        Err(_) => return None,
                    };
                }
            }
        }
    }

    fn pop_next_locked(
        guard: &mut IoQueueState,
        now: Instant,
    ) -> Result<Option<IoWorkItem>, Duration> {
        if guard.shutdown {
            if let Some(export) = guard.pending_exports.pop_front() {
                return Ok(Some(IoWorkItem::ExportScreenshot(export)));
            }
            while let Some(pin) = guard.pending_pin_exports.pop_front() {
                if matches!(pin.kind, PinExportKind::Save { .. }) {
                    return Ok(Some(IoWorkItem::PinExport(pin)));
                }
            }
            if let Some(png) = guard.pending_png_writes.pop_front() {
                return Ok(Some(IoWorkItem::WriteScreenshotPng(png)));
            }
            if let Some(shelf) = guard.pending_shelf_save.take() {
                return Ok(Some(IoWorkItem::SaveShelf(shelf.req)));
            }
            return Ok(None);
        }

        if let Some(export) = guard.pending_exports.pop_front() {
            return Ok(Some(IoWorkItem::ExportScreenshot(export)));
        }
        if let Some(pin) = guard.pending_pin_exports.pop_front() {
            return Ok(Some(IoWorkItem::PinExport(pin)));
        }
        if let Some(copy) = guard.pending_copy.take() {
            return Ok(Some(IoWorkItem::CopyScreenshot(copy)));
        }
        if let Some(png) = guard.pending_png_writes.pop_front() {
            return Ok(Some(IoWorkItem::WriteScreenshotPng(png)));
        }
        if let Some(thumb) = guard.pending_thumbs.pop_front() {
            return Ok(Some(IoWorkItem::DecodeThumb(thumb)));
        }
        if !guard.pending_metadata.is_empty() {
            let batch = std::mem::take(&mut guard.pending_metadata);
            return Ok(Some(IoWorkItem::ProbeFileMetadata(batch)));
        }
        if let Some(shelf) = guard.pending_shelf_save.as_ref() {
            if now >= shelf.ready_at {
                let due = guard.pending_shelf_save.take().map(|s| s.req);
                return Ok(due.map(IoWorkItem::SaveShelf));
            }
            return Err(shelf.ready_at.saturating_duration_since(now));
        }
        Ok(None)
    }
}

#[derive(Default)]
struct IoResultState {
    completions: VecDeque<IoCompletion>,
    notified: bool,
}

/// Lock-guarded completion queue delivering I/O results to the UI thread with at-most-one pending
/// `PostMessageW` notification in flight.
pub struct IoResultQueue {
    state: Mutex<IoResultState>,
}

impl Default for IoResultQueue {
    fn default() -> Self {
        Self::new()
    }
}

impl IoResultQueue {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(IoResultState::default()),
        }
    }

    /// Publishes a completion and returns `true` when the worker should post `WM_WORKER_IO`.
    pub fn publish(&self, item: IoCompletion) -> bool {
        let Ok(mut guard) = self.state.lock() else {
            return false;
        };
        guard.completions.push_back(item);
        if !guard.notified {
            guard.notified = true;
            true
        } else {
            false
        }
    }

    /// Drains all queued completions and resets the notification coalescing flag.
    pub fn drain(&self) -> Vec<IoCompletion> {
        let Ok(mut guard) = self.state.lock() else {
            return Vec::new();
        };
        guard.notified = false;
        guard.completions.drain(..).collect()
    }
}

/// Bounded in-memory PNG fallback cache for screenshots whose background `write_file_atomic`
/// has not yet completed, preventing "file missing" errors on immediate copy clicks.
#[derive(Default)]
pub struct PendingPngCache {
    entries: VecDeque<(PathBuf, Arc<[u8]>)>,
}

impl PendingPngCache {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn insert(&mut self, path: PathBuf, png_bytes: Arc<[u8]>) {
        self.entries.retain(|(p, _)| p != &path);
        self.entries.push_back((path, png_bytes));
        while self.entries.len() > MAX_PENDING_PNG_CACHE {
            self.entries.pop_front();
        }
    }

    pub fn get(&self, path: &Path) -> Option<Arc<[u8]>> {
        self.entries
            .iter()
            .find(|(p, _)| p.as_path() == path)
            .map(|(_, bytes)| Arc::clone(bytes))
    }

    pub fn remove(&mut self, path: &Path) -> bool {
        let before = self.entries.len();
        self.entries.retain(|(p, _)| p.as_path() != path);
        self.entries.len() != before
    }

    #[cfg(test)]
    pub fn len(&self) -> usize {
        self.entries.len()
    }

    #[cfg(test)]
    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }
}

/// Tracks in-flight thumbnail decodes on the UI thread to prevent duplicate submissions and
/// safely discard stale completions for deleted or evicted screenshots.
#[derive(Default)]
pub struct ThumbDecodeTracker {
    in_flight: HashSet<u64>,
}

impl ThumbDecodeTracker {
    pub fn new() -> Self {
        Self::default()
    }

    /// Collects visible screenshots that are neither cached nor currently in-flight, marks them
    /// in-flight, and returns prioritized decode requests.
    pub fn collect_missing_visible(
        &mut self,
        visible: &[(u64, String)],
        cached: &HashMap<u64, ThumbnailPreview>,
        pending_pngs: &PendingPngCache,
    ) -> Vec<ThumbDecodeRequest> {
        let mut out = Vec::new();
        for (id, path_str) in visible {
            if cached.contains_key(id) || self.in_flight.contains(id) {
                continue;
            }
            self.in_flight.insert(*id);
            let path = PathBuf::from(path_str);
            let in_memory_png = pending_pngs.get(&path);
            out.push(ThumbDecodeRequest {
                id: *id,
                path,
                in_memory_png,
            });
        }
        out
    }

    /// Applies a completed thumbnail decode if the screenshot ID still exists in `valid_ids`
    /// and is not already cached. Returns `true` when `gallery_thumbs` was updated.
    pub fn apply_result(
        &mut self,
        res: ThumbDecodeResult,
        valid_ids: &[u64],
        gallery_thumbs: &mut HashMap<u64, ThumbnailPreview>,
        screenshot_rev: &mut u64,
    ) -> bool {
        self.in_flight.remove(&res.id);
        let Some((tw, th, tbgra)) = res.thumb else {
            return false;
        };
        if tw == 0 || th == 0 {
            return false;
        }
        if !valid_ids.contains(&res.id) || gallery_thumbs.contains_key(&res.id) {
            return false;
        }
        *screenshot_rev = screenshot_rev.saturating_add(1);
        gallery_thumbs.insert(
            res.id,
            ThumbnailPreview {
                revision: *screenshot_rev,
                width: tw,
                height: th,
                bgra: Arc::from(tbgra),
            },
        );
        true
    }

    #[cfg(test)]
    pub fn in_flight_len(&self) -> usize {
        self.in_flight.len()
    }
}

/// Monotonic request ID tracker ensuring only the latest screenshot/pin/gallery copy request
/// updates the system clipboard when a user triggers multiple copies rapidly.
///
/// Cloneable and thread-safe (`Arc<AtomicU64>`) so `PinManager`'s export dispatcher and the main
/// UI thread share a single unified latest-wins sequence without borrowing `IslandAppState`.
#[derive(Clone, Default)]
pub struct CopyRequestTracker {
    latest_id: Arc<AtomicU64>,
}

impl CopyRequestTracker {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn next_request_id(&self) -> u64 {
        self.latest_id
            .fetch_add(1, Ordering::AcqRel)
            .saturating_add(1)
    }

    pub fn is_latest(&self, request_id: u64) -> bool {
        request_id != 0 && request_id == self.latest_id.load(Ordering::Acquire)
    }
}

/// Non-blocking clipboard commit error classification.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ClipboardCommitStatus {
    /// Clipboard is temporarily locked by another process; retry on `WM_TIMER`.
    Busy,
    /// Commit failed fatally (no retry).
    Failed,
}

/// Identifies which UI flow originated a pending clipboard commit so completion/failure feedback
/// updates the right surface (screenshot capsule vs gallery/pin toast).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ClipboardCommitSource {
    ScreenshotExport { export_id: u64 },
    GalleryCopy { width: u32, height: u32 },
    PinCopy { width: u32, height: u32 },
}

/// Result of stepping [`ClipboardRetryQueue::try_commit_with`] on the UI thread.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ClipboardRetryStep {
    Idle,
    Committed {
        request_id: u64,
        source: ClipboardCommitSource,
    },
    ScheduleRetry {
        delay_ms: u32,
        attempt: u8,
    },
    Failed {
        request_id: u64,
        source: ClipboardCommitSource,
    },
}

struct PendingClipboardCommit<T> {
    request_id: u64,
    payload: Option<T>,
    source: ClipboardCommitSource,
    attempts: u8,
}

/// Non-blocking `WM_TIMER`-driven clipboard commit retry state machine.
///
/// Replaces blocking `std::thread::sleep(10ms)` loops on the UI thread. At most one latest
/// clipboard payload is retained at a time; submitting a newer `request_id` immediately drops any
/// older payload (automatically calling `GlobalFree` on `OwnedHGlobal` handles).
pub struct ClipboardRetryQueue<T> {
    pending: Option<PendingClipboardCommit<T>>,
}

impl<T> Default for ClipboardRetryQueue<T> {
    fn default() -> Self {
        Self::new()
    }
}

impl<T> ClipboardRetryQueue<T> {
    pub fn new() -> Self {
        Self { pending: None }
    }

    /// Replaces any older pending commit with `request_id` and `payload` (dropping the older
    /// payload immediately).
    pub fn submit(&mut self, request_id: u64, payload: T, source: ClipboardCommitSource) {
        self.pending = Some(PendingClipboardCommit {
            request_id,
            payload: Some(payload),
            source,
            attempts: 0,
        });
    }

    #[cfg(test)]
    pub fn has_pending(&self) -> bool {
        self.pending.is_some()
    }

    #[cfg(test)]
    pub fn pending_request_id(&self) -> Option<u64> {
        self.pending.as_ref().map(|p| p.request_id)
    }

    /// Attempts a single non-blocking commit via `try_fn`.
    pub fn try_commit_with<F>(&mut self, mut try_fn: F) -> ClipboardRetryStep
    where
        F: FnMut(&mut Option<T>) -> Result<(), ClipboardCommitStatus>,
    {
        let Some(entry) = self.pending.as_mut() else {
            return ClipboardRetryStep::Idle;
        };
        match try_fn(&mut entry.payload) {
            Ok(()) => {
                let done = self.pending.take().expect("pending checked above");
                ClipboardRetryStep::Committed {
                    request_id: done.request_id,
                    source: done.source,
                }
            }
            Err(ClipboardCommitStatus::Busy) => {
                entry.attempts = entry.attempts.saturating_add(1);
                if entry.attempts >= CLIPBOARD_RETRY_MAX_ATTEMPTS {
                    let failed = self.pending.take().expect("pending checked above");
                    ClipboardRetryStep::Failed {
                        request_id: failed.request_id,
                        source: failed.source,
                    }
                } else {
                    ClipboardRetryStep::ScheduleRetry {
                        delay_ms: CLIPBOARD_RETRY_INTERVAL_MS,
                        attempt: entry.attempts,
                    }
                }
            }
            Err(ClipboardCommitStatus::Failed) => {
                let failed = self.pending.take().expect("pending checked above");
                ClipboardRetryStep::Failed {
                    request_id: failed.request_id,
                    source: failed.source,
                }
            }
        }
    }
}

#[cfg(windows)]
pub mod win32 {
    use std::path::Path;
    use std::sync::Arc;
    use std::thread::JoinHandle;
    use std::time::Duration;

    use dland_capture::compositor::downscale_bgra_box;
    use dland_capture::export::win32::{
        PreparedClipboardImage, create_wic_factory, decode_image_wic_with_factory,
        encode_image_wic_with_factory, prepare_clipboard_image,
        save_encoded_screenshot_with_timestamp,
    };
    use dland_capture::export::{
        ensure_save_as_extension, resolve_screenshot_save_dir, write_file_atomic,
    };
    use dland_capture::overlay::export_captured_image_with;
    use dland_core::config::ScreenshotFormat;
    use dland_providers::clipboard::{self, ShelfStore};
    use windows::Win32::Foundation::{HWND, LPARAM, WPARAM};
    use windows::Win32::Graphics::Imaging::IWICImagingFactory;
    use windows::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize};
    use windows::Win32::UI::WindowsAndMessaging::PostMessageW;

    use super::{
        CopyScreenshotOutcome, CopyScreenshotRequest, CopyScreenshotResult,
        ExportScreenshotRequest, ExportScreenshotResult, FileMetadataRequest, FileMetadataResult,
        IoCompletion, IoResultQueue, IoWorkItem, IoWorkQueue, PinCopyResult, PinExportKind,
        PinExportRequest, PngWriteRequest, SHELF_SAVE_DEBOUNCE, ThumbDecodeRequest,
        ThumbDecodeResult,
    };

    struct ComStaGuard(bool);

    impl ComStaGuard {
        fn enter() -> Self {
            Self(unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) }.is_ok())
        }
    }

    impl Drop for ComStaGuard {
        fn drop(&mut self) {
            if self.0 {
                unsafe { CoUninitialize() };
            }
        }
    }

    struct SharedIoWorker {
        queue: IoWorkQueue,
        results: IoResultQueue,
    }

    /// Cloneable, thread-safe handle to the `IoWorker` queue for dispatching pin exports and
    /// waiting on in-flight disk writes without borrowing `IslandAppState`.
    #[derive(Clone)]
    pub struct IoWorkerHandle {
        shared: Arc<SharedIoWorker>,
    }

    impl IoWorkerHandle {
        pub fn enqueue_pin_export(&self, req: PinExportRequest) {
            self.shared.queue.enqueue_pin_export(req);
        }

        pub fn wait_for_path_written(&self, path: &Path, timeout: Duration) -> bool {
            self.shared.queue.wait_for_path_written(path, timeout)
        }
    }

    /// Owns the dedicated `"dland-io-worker"` thread executing disk I/O, WIC image encoding/decoding,
    /// `CF_DIBV5` clipboard buffer preparation, thumbnail downscaling, file metadata probing, and
    /// coalesced DPAPI shelf persistence off the UI thread.
    pub struct IoWorker {
        shared: Arc<SharedIoWorker>,
        join_handle: Option<JoinHandle<()>>,
    }

    impl IoWorker {
        pub fn spawn(hwnd: HWND, wm_io: u32) -> Self {
            let shared = Arc::new(SharedIoWorker {
                queue: IoWorkQueue::new(SHELF_SAVE_DEBOUNCE),
                results: IoResultQueue::new(),
            });
            let worker_shared = Arc::clone(&shared);
            let hwnd_raw = hwnd.0 as usize;

            let join_handle = std::thread::Builder::new()
                .name("dland-io-worker".into())
                .spawn(move || {
                    let target_hwnd = HWND(hwnd_raw as *mut core::ffi::c_void);
                    // Initialize STA COM and a single reusable IWICImagingFactory once for the
                    // lifetime of this worker thread.
                    let _com_guard = ComStaGuard::enter();
                    let mut wic_factory = create_wic_factory().ok();

                    while let Some(item) = worker_shared.queue.take_next_blocking() {
                        match item {
                            IoWorkItem::ExportScreenshot(req) => {
                                let tracked_path = req.gallery_fallback_path.clone();
                                let shutting_down = worker_shared.queue.is_shutdown();
                                let res =
                                    execute_screenshot_export(&mut wic_factory, req, shutting_down);
                                if let Some(path) = &tracked_path {
                                    worker_shared.queue.mark_path_finished(path);
                                }
                                if !shutting_down
                                    && worker_shared
                                        .results
                                        .publish(IoCompletion::ScreenshotExported(Box::new(res)))
                                    && !worker_shared.queue.is_shutdown()
                                {
                                    post_io_ready(target_hwnd, wm_io);
                                }
                            }
                            IoWorkItem::PinExport(req) => {
                                let shutting_down = worker_shared.queue.is_shutdown();
                                if let Some(completion) =
                                    execute_pin_export(&mut wic_factory, req, shutting_down)
                                    && !shutting_down
                                    && worker_shared.results.publish(completion)
                                    && !worker_shared.queue.is_shutdown()
                                {
                                    post_io_ready(target_hwnd, wm_io);
                                }
                            }
                            IoWorkItem::CopyScreenshot(req) => {
                                let res = execute_copy_screenshot(&mut wic_factory, req);
                                if worker_shared
                                    .results
                                    .publish(IoCompletion::CopyScreenshotReady(res))
                                    && !worker_shared.queue.is_shutdown()
                                {
                                    post_io_ready(target_hwnd, wm_io);
                                }
                            }
                            IoWorkItem::WriteScreenshotPng(req) => {
                                let ok = execute_png_write(&req);
                                worker_shared.queue.mark_path_finished(&req.path);
                                if worker_shared
                                    .results
                                    .publish(IoCompletion::PngWriteFinished { path: req.path, ok })
                                    && !worker_shared.queue.is_shutdown()
                                {
                                    post_io_ready(target_hwnd, wm_io);
                                }
                            }
                            IoWorkItem::DecodeThumb(req) => {
                                let res = execute_thumb_decode(&mut wic_factory, req);
                                if worker_shared
                                    .results
                                    .publish(IoCompletion::ThumbDecoded(res))
                                    && !worker_shared.queue.is_shutdown()
                                {
                                    post_io_ready(target_hwnd, wm_io);
                                }
                            }
                            IoWorkItem::ProbeFileMetadata(reqs) => {
                                let updates: Vec<FileMetadataResult> = reqs
                                    .into_iter()
                                    .map(|r| {
                                        let (is_dir, size_bytes) =
                                            clipboard::probe_file_metadata(&r.path);
                                        FileMetadataResult {
                                            id: r.id,
                                            is_dir,
                                            size_bytes,
                                        }
                                    })
                                    .collect();
                                if !updates.is_empty()
                                    && worker_shared
                                        .results
                                        .publish(IoCompletion::FileMetadataProbed(updates))
                                    && !worker_shared.queue.is_shutdown()
                                {
                                    post_io_ready(target_hwnd, wm_io);
                                }
                            }
                            IoWorkItem::SaveShelf(req) => {
                                let _ = clipboard::win32::save_store_dpapi(&req.store, &req.path);
                            }
                        }
                    }
                })
                .ok();

            Self {
                shared,
                join_handle,
            }
        }

        pub fn handle(&self) -> IoWorkerHandle {
            IoWorkerHandle {
                shared: Arc::clone(&self.shared),
            }
        }

        pub fn enqueue_screenshot_export(&self, req: ExportScreenshotRequest) {
            self.shared.queue.enqueue_screenshot_export(req);
        }

        pub fn schedule_shelf_save(&self, store: ShelfStore, path: std::path::PathBuf) {
            self.shared.queue.schedule_shelf_save(store, path);
        }

        pub fn enqueue_png_write(&self, req: PngWriteRequest) {
            self.shared.queue.enqueue_png_write(req);
        }

        pub fn enqueue_visible_thumbs(&self, requests: Vec<ThumbDecodeRequest>) {
            self.shared.queue.enqueue_visible_thumbs(requests);
        }

        pub fn enqueue_copy_screenshot(&self, req: CopyScreenshotRequest) {
            self.shared.queue.enqueue_copy_screenshot(req);
        }

        pub fn enqueue_file_metadata(&self, requests: Vec<FileMetadataRequest>) {
            self.shared.queue.enqueue_file_metadata(requests);
        }

        pub fn drain_completions(&self) -> Vec<IoCompletion> {
            self.shared.results.drain()
        }

        /// Signals shutdown, waits for the worker thread to flush all pending screenshot exports,
        /// pin disk saves, PNG writes, and any debounced DPAPI shelf save, and falls back to
        /// synchronous writes if thread spawn failed.
        pub fn flush_and_shutdown(&mut self) {
            self.shared.queue.request_flush_and_shutdown();
            if let Some(handle) = self.join_handle.take() {
                let _ = handle.join();
            }
            let (unflushed_exports, unflushed_pin_saves) =
                self.shared.queue.take_unflushed_exports();
            if !unflushed_exports.is_empty() || !unflushed_pin_saves.is_empty() {
                let _com_guard = ComStaGuard::enter();
                let mut wic_factory = create_wic_factory().ok();
                for req in unflushed_exports {
                    let tracked = req.gallery_fallback_path.clone();
                    let _ = execute_screenshot_export(&mut wic_factory, req, true);
                    if let Some(path) = &tracked {
                        self.shared.queue.mark_path_finished(path);
                    }
                }
                for pin in unflushed_pin_saves {
                    let _ = execute_pin_export(&mut wic_factory, pin, true);
                }
            }
            let (unflushed_pngs, unflushed_shelf) = self.shared.queue.take_unflushed_persistence();
            for png in unflushed_pngs {
                let _ = execute_png_write(&png);
                self.shared.queue.mark_path_finished(&png.path);
            }
            if let Some(shelf) = unflushed_shelf {
                let _ = clipboard::win32::save_store_dpapi(&shelf.store, &shelf.path);
            }
        }
    }

    impl Drop for IoWorker {
        fn drop(&mut self) {
            self.flush_and_shutdown();
        }
    }

    fn post_io_ready(target_hwnd: HWND, wm_io: u32) {
        unsafe {
            let _ = PostMessageW(Some(target_hwnd), wm_io, WPARAM(0), LPARAM(0));
        }
    }

    fn ensure_wic_factory(slot: &mut Option<IWICImagingFactory>) -> Option<&IWICImagingFactory> {
        if slot.is_none() {
            *slot = create_wic_factory().ok();
        }
        slot.as_ref()
    }

    fn execute_screenshot_export(
        wic_factory: &mut Option<IWICImagingFactory>,
        req: ExportScreenshotRequest,
        shutting_down: bool,
    ) -> ExportScreenshotResult {
        let thumbnail = if shutting_down {
            None
        } else {
            let (tw, th, tbgra) = downscale_bgra_box(&req.bgra, req.width, req.height, 160, 120);
            (tw > 0 && th > 0).then_some((tw, th, tbgra))
        };

        let requested_format = req
            .save_as_target
            .as_ref()
            .map_or(req.config.format, |(_, fmt)| *fmt);
        let copy_during_run = req.copy_attempted && !shutting_down;
        let mut prepared_clipboard: Option<PreparedClipboardImage> = None;

        let outcome = export_captured_image_with(
            requested_format,
            req.save_attempted,
            copy_during_run,
            |fmt| {
                let factory = ensure_wic_factory(wic_factory).ok_or_else(|| {
                    dland_capture::CaptureError::Export("WIC factory unavailable".into())
                })?;
                encode_image_wic_with_factory(
                    factory,
                    req.width,
                    req.height,
                    &req.bgra,
                    fmt,
                    req.config.jpeg_quality,
                )
            },
            |png_bytes| {
                let prepared =
                    prepare_clipboard_image(req.width, req.height, &req.bgra, png_bytes)?;
                prepared_clipboard = Some(prepared);
                Ok(())
            },
            |actual_format, encoded_bytes| {
                if let Some((path, _)) = &req.save_as_target {
                    let target = ensure_save_as_extension(path, actual_format);
                    write_file_atomic(&target, encoded_bytes)?;
                    Ok(target)
                } else {
                    let dir = resolve_screenshot_save_dir(req.config.save_dir.as_deref());
                    save_encoded_screenshot_with_timestamp(
                        &dir,
                        &req.config.filename_template,
                        actual_format,
                        encoded_bytes,
                    )
                }
            },
            // Single-write gallery persistence: when `save_attempted` is false (copy-only or pin
            // mode) or explicit save failed, write PNG directly to the gallery path once instead
            // of writing `DLAND_last_screenshot.png` and duplicating it later.
            |png_bytes| {
                let Some(path) = &req.gallery_fallback_path else {
                    return Err(dland_capture::CaptureError::Io(
                        "no gallery fallback path configured".into(),
                    ));
                };
                if let Some(parent) = path.parent() {
                    let _ = std::fs::create_dir_all(parent);
                }
                write_file_atomic(path, png_bytes)?;
                Ok(path.clone())
            },
        );

        let gallery_path = outcome
            .saved_path
            .clone()
            .or_else(|| outcome.drag_file_path.clone());

        ExportScreenshotResult {
            export_id: req.export_id,
            copy_request_id: req.copy_request_id,
            width: req.width,
            height: req.height,
            thumbnail,
            saved_path: outcome.saved_path,
            save_attempted: req.save_attempted,
            save_failed: outcome.save_failed,
            gallery_path,
            copy_attempted: req.copy_attempted,
            prepared_clipboard,
            pinned: req.pinned,
            pin_failed: req.pin_failed,
            now_unix_secs: req.now_unix_secs,
        }
    }

    fn execute_pin_export(
        wic_factory: &mut Option<IWICImagingFactory>,
        req: PinExportRequest,
        shutting_down: bool,
    ) -> Option<IoCompletion> {
        match req.kind {
            PinExportKind::Copy {
                request_id,
                jpeg_quality,
            } => {
                if shutting_down {
                    return None;
                }
                let png = ensure_wic_factory(wic_factory)
                    .and_then(|factory| {
                        encode_image_wic_with_factory(
                            factory,
                            req.width,
                            req.height,
                            &req.bgra,
                            ScreenshotFormat::Png,
                            jpeg_quality,
                        )
                        .ok()
                    })
                    .map(|(b, _)| b)
                    .unwrap_or_default();
                let prepared_clipboard =
                    prepare_clipboard_image(req.width, req.height, &req.bgra, &png).ok();
                Some(IoCompletion::PinCopyReady(PinCopyResult {
                    request_id,
                    width: req.width,
                    height: req.height,
                    prepared_clipboard,
                }))
            }
            PinExportKind::Save { config } => {
                let saved = ensure_wic_factory(wic_factory).and_then(|factory| {
                    let (encoded, actual_format) = encode_image_wic_with_factory(
                        factory,
                        req.width,
                        req.height,
                        &req.bgra,
                        config.format,
                        config.jpeg_quality,
                    )
                    .ok()?;
                    let dir = resolve_screenshot_save_dir(config.save_dir.as_deref());
                    save_encoded_screenshot_with_timestamp(
                        &dir,
                        &config.filename_template,
                        actual_format,
                        &encoded,
                    )
                    .ok()
                });
                let ok = saved.is_some();
                Some(IoCompletion::PinSaveFinished { path: saved, ok })
            }
        }
    }

    fn execute_png_write(req: &PngWriteRequest) -> bool {
        if let Some(parent) = req.path.parent() {
            let _ = std::fs::create_dir_all(parent);
        }
        write_file_atomic(&req.path, &req.png_bytes).is_ok()
    }

    fn execute_thumb_decode(
        wic_factory: &mut Option<IWICImagingFactory>,
        req: ThumbDecodeRequest,
    ) -> ThumbDecodeResult {
        let bytes = match req.in_memory_png {
            Some(mem) => mem,
            None => match std::fs::read(&req.path) {
                Ok(disk) => Arc::from(disk),
                Err(_) => {
                    return ThumbDecodeResult {
                        id: req.id,
                        thumb: None,
                    };
                }
            },
        };
        let Some(factory) = ensure_wic_factory(wic_factory) else {
            return ThumbDecodeResult {
                id: req.id,
                thumb: None,
            };
        };
        let Ok((w, h, bgra)) = decode_image_wic_with_factory(factory, &bytes) else {
            return ThumbDecodeResult {
                id: req.id,
                thumb: None,
            };
        };
        let (tw, th, tbgra) = downscale_bgra_box(&bgra, w, h, 160, 100);
        if tw > 0 && th > 0 {
            ThumbDecodeResult {
                id: req.id,
                thumb: Some((tw, th, tbgra)),
            }
        } else {
            ThumbDecodeResult {
                id: req.id,
                thumb: None,
            }
        }
    }

    fn execute_copy_screenshot(
        wic_factory: &mut Option<IWICImagingFactory>,
        req: CopyScreenshotRequest,
    ) -> CopyScreenshotResult {
        let png_bytes = match req.in_memory_png {
            Some(mem) => mem,
            None => match std::fs::read(&req.path) {
                Ok(disk) => Arc::from(disk),
                Err(_) => {
                    return CopyScreenshotResult {
                        request_id: req.request_id,
                        outcome: CopyScreenshotOutcome::MissingFile,
                    };
                }
            },
        };
        let Some(factory) = ensure_wic_factory(wic_factory) else {
            return CopyScreenshotResult {
                request_id: req.request_id,
                outcome: CopyScreenshotOutcome::DecodeFailed,
            };
        };
        let Ok((width, height, bgra)) = decode_image_wic_with_factory(factory, &png_bytes) else {
            return CopyScreenshotResult {
                request_id: req.request_id,
                outcome: CopyScreenshotOutcome::DecodeFailed,
            };
        };
        let Ok(prepared_clipboard) = prepare_clipboard_image(width, height, &bgra, &png_bytes)
        else {
            return CopyScreenshotResult {
                request_id: req.request_id,
                outcome: CopyScreenshotOutcome::DecodeFailed,
            };
        };
        CopyScreenshotResult {
            request_id: req.request_id,
            outcome: CopyScreenshotOutcome::Ready {
                width,
                height,
                prepared_clipboard,
            },
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shelf_save_coalesces_20_rapid_updates_to_single_latest_snapshot() {
        let queue = IoWorkQueue::new(Duration::from_millis(250));
        let t0 = Instant::now();
        let path = PathBuf::from("/tmp/dland_test_shelf.bin");

        let mut store = ShelfStore::new();
        for i in 0..20 {
            assert!(store.push_text(&format!("copied item #{i}"), 1_000 + i));
            queue.schedule_shelf_save_at(
                store.clone(),
                path.clone(),
                t0 + Duration::from_millis(i as u64 * 5),
            );
        }

        // Before the 250ms debounce window elapses after the last write (t0 + 95ms + 250ms = 345ms),
        // the save must NOT be dispatched yet.
        let wait = queue
            .try_take_next_at(t0 + Duration::from_millis(200))
            .expect_err("debounced save should still be waiting");
        assert!(wait > Duration::ZERO);

        // Once the debounce window elapses, exactly ONE save is emitted with all 20 items.
        let item = queue
            .try_take_next_at(t0 + Duration::from_millis(350))
            .expect("save should be due")
            .expect("expected SaveShelf item");
        match item {
            IoWorkItem::SaveShelf(req) => {
                assert_eq!(req.path, path);
                assert_eq!(req.store.clipboard.len(), 20);
                assert_eq!(req.store.clipboard[0].text, "copied item #19");
            }
            other => panic!("expected SaveShelf, got {other:?}"),
        }

        // No duplicate saves remain queued.
        assert!(
            queue
                .try_take_next_at(t0 + Duration::from_millis(600))
                .unwrap()
                .is_none()
        );
    }

    #[test]
    fn shutdown_flushes_pending_png_writes_and_debounced_shelf_save_and_drops_ui_work() {
        let queue = IoWorkQueue::new(Duration::from_millis(250));
        let t0 = Instant::now();

        let mut store = ShelfStore::new();
        store.push_text("final-before-exit", 500);
        queue.schedule_shelf_save_at(store, PathBuf::from("/tmp/shelf.bin"), t0);
        queue.enqueue_png_write(PngWriteRequest {
            path: PathBuf::from("/tmp/shot_1.png"),
            png_bytes: Arc::from(vec![1u8, 2, 3, 4]),
        });
        queue.enqueue_visible_thumbs(vec![ThumbDecodeRequest {
            id: 7,
            path: PathBuf::from("/tmp/shot_7.png"),
            in_memory_png: None,
        }]);
        queue.enqueue_copy_screenshot(CopyScreenshotRequest {
            request_id: 1,
            path: PathBuf::from("/tmp/shot_7.png"),
            in_memory_png: None,
        });
        queue.enqueue_file_metadata(vec![FileMetadataRequest {
            id: 9,
            path: PathBuf::from("/tmp/doc.pdf"),
        }]);

        // Request shutdown immediately (before debounce elapses).
        queue.request_flush_and_shutdown();
        assert!(queue.is_shutdown());

        // Further submissions after shutdown are ignored.
        queue.schedule_shelf_save(ShelfStore::new(), PathBuf::from("/tmp/ignored.bin"));
        queue.enqueue_png_write(PngWriteRequest {
            path: PathBuf::from("/tmp/ignored.png"),
            png_bytes: Arc::from(vec![0u8]),
        });

        // Worker drains PNG write first, then immediately flushes debounced shelf save, then exits.
        let first = queue.take_next_blocking().expect("expected PNG flush");
        assert!(
            matches!(first, IoWorkItem::WriteScreenshotPng(ref r) if r.path == Path::new("/tmp/shot_1.png"))
        );

        let second = queue.take_next_blocking().expect("expected shelf flush");
        assert!(
            matches!(second, IoWorkItem::SaveShelf(ref r) if r.store.clipboard[0].text == "final-before-exit")
        );

        // UI-only work (thumb decode, copy, metadata) was dropped on shutdown.
        assert!(queue.take_next_blocking().is_none());
    }

    #[test]
    fn visible_thumbs_are_prioritized_ahead_of_older_pages_and_deduplicated() {
        let queue = IoWorkQueue::default();

        // Page 1 queued first: [1, 2, 3]
        queue.enqueue_visible_thumbs(vec![
            ThumbDecodeRequest {
                id: 1,
                path: PathBuf::from("/tmp/1.png"),
                in_memory_png: None,
            },
            ThumbDecodeRequest {
                id: 2,
                path: PathBuf::from("/tmp/2.png"),
                in_memory_png: None,
            },
            ThumbDecodeRequest {
                id: 3,
                path: PathBuf::from("/tmp/3.png"),
                in_memory_png: None,
            },
        ]);

        // User scrolls to Page 2: [4, 5, 2] (id 2 re-prioritized without duplication).
        queue.enqueue_visible_thumbs(vec![
            ThumbDecodeRequest {
                id: 4,
                path: PathBuf::from("/tmp/4.png"),
                in_memory_png: None,
            },
            ThumbDecodeRequest {
                id: 5,
                path: PathBuf::from("/tmp/5.png"),
                in_memory_png: None,
            },
            ThumbDecodeRequest {
                id: 2,
                path: PathBuf::from("/tmp/2.png"),
                in_memory_png: None,
            },
        ]);

        let now = Instant::now();
        let mut order = Vec::new();
        while let Ok(Some(IoWorkItem::DecodeThumb(req))) = queue.try_take_next_at(now) {
            order.push(req.id);
        }
        assert_eq!(order, vec![4, 5, 2, 1, 3]);
    }

    #[test]
    fn thumb_tracker_dedups_in_flight_and_discards_stale_or_failed_results() {
        let mut tracker = ThumbDecodeTracker::new();
        let mut gallery_thumbs: HashMap<u64, ThumbnailPreview> = HashMap::new();
        let mut rev = 10u64;
        let mut pending_pngs = PendingPngCache::new();
        pending_pngs.insert(PathBuf::from("/tmp/s1.png"), Arc::from(vec![9u8, 8, 7]));

        let visible = vec![
            (1u64, "/tmp/s1.png".to_string()),
            (2u64, "/tmp/s2.png".to_string()),
        ];

        // First call submits both missing IDs and attaches in-memory PNG fallback for id 1.
        let batch1 = tracker.collect_missing_visible(&visible, &gallery_thumbs, &pending_pngs);
        assert_eq!(batch1.len(), 2);
        assert!(batch1[0].in_memory_png.is_some());
        assert!(batch1[1].in_memory_png.is_none());
        assert_eq!(tracker.in_flight_len(), 2);

        // Second call while both are in-flight submits nothing (dedup).
        let batch2 = tracker.collect_missing_visible(&visible, &gallery_thumbs, &pending_pngs);
        assert!(batch2.is_empty());

        // Suppose id 2 was deleted before its decode finished -> stale result must be discarded.
        let valid_ids = vec![1u64];
        let applied_stale = tracker.apply_result(
            ThumbDecodeResult {
                id: 2,
                thumb: Some((160, 100, vec![255u8; 160 * 100 * 4])),
            },
            &valid_ids,
            &mut gallery_thumbs,
            &mut rev,
        );
        assert!(!applied_stale);
        assert!(!gallery_thumbs.contains_key(&2));
        assert_eq!(rev, 10);
        assert_eq!(tracker.in_flight_len(), 1);

        // Valid result for id 1 updates cache and increments screenshot_rev.
        let applied_ok = tracker.apply_result(
            ThumbDecodeResult {
                id: 1,
                thumb: Some((160, 100, vec![128u8; 160 * 100 * 4])),
            },
            &valid_ids,
            &mut gallery_thumbs,
            &mut rev,
        );
        assert!(applied_ok);
        assert_eq!(rev, 11);
        assert_eq!(gallery_thumbs[&1].revision, 11);
        assert_eq!(tracker.in_flight_len(), 0);

        // Failed decode removes from in_flight without touching cache.
        let batch3 = tracker.collect_missing_visible(
            &[(3u64, "/tmp/missing.png".to_string())],
            &gallery_thumbs,
            &pending_pngs,
        );
        assert_eq!(batch3.len(), 1);
        assert!(!tracker.apply_result(
            ThumbDecodeResult { id: 3, thumb: None },
            &[1, 3],
            &mut gallery_thumbs,
            &mut rev,
        ));
        assert_eq!(tracker.in_flight_len(), 0);
        assert_eq!(rev, 11);
    }

    #[test]
    fn pending_png_cache_serves_immediate_fallback_and_enforces_bound() {
        let mut cache = PendingPngCache::new();
        assert!(cache.is_empty());

        for i in 0..(MAX_PENDING_PNG_CACHE + 3) {
            cache.insert(
                PathBuf::from(format!("/tmp/shot_{i}.png")),
                Arc::from(vec![i as u8; 16]),
            );
        }
        assert_eq!(cache.len(), MAX_PENDING_PNG_CACHE);
        // Oldest entries were evicted; newest entry is immediately readable.
        assert!(cache.get(Path::new("/tmp/shot_0.png")).is_none());
        let latest_path = PathBuf::from(format!("/tmp/shot_{}.png", MAX_PENDING_PNG_CACHE + 2));
        assert_eq!(cache.get(&latest_path).unwrap().len(), 16);

        // Removal after disk write frees the cache entry.
        assert!(cache.remove(&latest_path));
        assert!(!cache.remove(&latest_path));
        assert!(cache.get(&latest_path).is_none());
    }

    #[test]
    fn result_queue_coalesces_post_message_and_copy_tracker_keeps_latest_click() {
        let results = IoResultQueue::new();
        assert!(results.publish(IoCompletion::PngWriteFinished {
            path: PathBuf::from("/tmp/a.png"),
            ok: true,
        }));
        assert!(
            !results.publish(IoCompletion::FileMetadataProbed(vec![FileMetadataResult {
                id: 1,
                is_dir: false,
                size_bytes: Some(42),
            }]))
        );
        let drained = results.drain();
        assert_eq!(drained.len(), 2);
        assert!(
            results.publish(IoCompletion::ThumbDecoded(ThumbDecodeResult {
                id: 5,
                thumb: None,
            }))
        );
        assert_eq!(results.drain().len(), 1);

        let copy_tracker = CopyRequestTracker::new();
        assert!(!copy_tracker.is_latest(0));
        let r1 = copy_tracker.next_request_id();
        let r2 = copy_tracker.next_request_id();
        assert!(!copy_tracker.is_latest(r1));
        assert!(copy_tracker.is_latest(r2));
    }

    #[test]
    fn priority_order_and_unflushed_fallback_behave_as_designed() {
        let queue = IoWorkQueue::default();
        let now = Instant::now();

        queue.enqueue_file_metadata(vec![
            FileMetadataRequest {
                id: 1,
                path: PathBuf::from("/tmp/old.txt"),
            },
            FileMetadataRequest {
                id: 1,
                path: PathBuf::from("/tmp/new.txt"),
            },
        ]);
        queue.enqueue_visible_thumbs(vec![ThumbDecodeRequest {
            id: 2,
            path: PathBuf::from("/tmp/t.png"),
            in_memory_png: None,
        }]);
        queue.enqueue_png_write(PngWriteRequest {
            path: PathBuf::from("/tmp/p.png"),
            png_bytes: Arc::from(vec![1u8]),
        });
        queue.enqueue_copy_screenshot(CopyScreenshotRequest {
            request_id: 1,
            path: PathBuf::from("/tmp/c1.png"),
            in_memory_png: None,
        });
        // Latest click overwrites earlier pending copy.
        queue.enqueue_copy_screenshot(CopyScreenshotRequest {
            request_id: 2,
            path: PathBuf::from("/tmp/c2.png"),
            in_memory_png: None,
        });

        assert!(matches!(
            queue.try_take_next_at(now),
            Ok(Some(IoWorkItem::CopyScreenshot(ref r))) if r.request_id == 2
        ));
        assert!(matches!(
            queue.try_take_next_at(now),
            Ok(Some(IoWorkItem::WriteScreenshotPng(_)))
        ));
        assert!(matches!(
            queue.try_take_next_at(now),
            Ok(Some(IoWorkItem::DecodeThumb(_)))
        ));
        match queue.try_take_next_at(now) {
            Ok(Some(IoWorkItem::ProbeFileMetadata(batch))) => {
                assert_eq!(batch.len(), 1);
                assert_eq!(batch[0].path, Path::new("/tmp/new.txt"));
            }
            other => panic!("expected ProbeFileMetadata, got {other:?}"),
        }

        // Verify fallback drain when no worker thread ran.
        queue.enqueue_png_write(PngWriteRequest {
            path: PathBuf::from("/tmp/fallback.png"),
            png_bytes: Arc::from(vec![7u8]),
        });
        queue.schedule_shelf_save(ShelfStore::new(), PathBuf::from("/tmp/fallback.bin"));
        let (pngs, shelf) = queue.take_unflushed_persistence();
        assert_eq!(pngs.len(), 1);
        assert!(shelf.is_some());
    }

    #[test]
    fn benchmark_ui_thread_dispatch_latency_and_coalescing_under_hot_path_load() {
        let queue = Arc::new(IoWorkQueue::new(Duration::from_millis(250)));
        let mut store = ShelfStore::new();
        let mut tracker = ThumbDecodeTracker::new();
        let gallery_thumbs: HashMap<u64, ThumbnailPreview> = HashMap::new();
        let pending_pngs = PendingPngCache::new();

        // 1. 20 rapid clipboard text copies -> UI thread only clones & enqueues, coalesced to 1 save.
        let t_clip = Instant::now();
        let mut max_clip_dispatch = Duration::ZERO;
        let base = Instant::now();
        for i in 0..20 {
            let iter_start = Instant::now();
            assert!(store.push_text(&format!("rapid clipboard copy #{i} — payload"), 1_000 + i));
            queue.schedule_shelf_save_at(
                store.clone(),
                PathBuf::from("/tmp/bench_shelf.bin"),
                base + Duration::from_millis(i as u64 * 2),
            );
            max_clip_dispatch = max_clip_dispatch.max(iter_start.elapsed());
        }
        let total_clip = t_clip.elapsed();
        assert!(
            max_clip_dispatch < Duration::from_millis(2),
            "single clipboard dispatch took {max_clip_dispatch:?}"
        );

        // 2. 10 dropped files -> non-blocking push_files_deferred + metadata enqueue.
        let paths: Vec<String> = (0..10)
            .map(|i| format!("/tmp/slow_smb_share/report_{i}.pdf"))
            .collect();
        let t_drop = Instant::now();
        let probes = store.push_files_deferred(&paths, 2_000);
        queue.enqueue_file_metadata(
            probes
                .into_iter()
                .map(|(id, path)| FileMetadataRequest {
                    id,
                    path: PathBuf::from(path),
                })
                .collect(),
        );
        let drop_elapsed = t_drop.elapsed();
        assert!(
            drop_elapsed < Duration::from_millis(2),
            "10-file drop dispatch took {drop_elapsed:?}"
        );

        // 3. 3 visible 4K screenshot gallery cards -> non-blocking thumb dispatch.
        let visible = vec![
            (101u64, "/tmp/4k_shot_1.png".to_string()),
            (102u64, "/tmp/4k_shot_2.png".to_string()),
            (103u64, "/tmp/4k_shot_3.png".to_string()),
        ];
        let t_thumbs = Instant::now();
        let missing = tracker.collect_missing_visible(&visible, &gallery_thumbs, &pending_pngs);
        queue.enqueue_visible_thumbs(missing);
        let thumbs_elapsed = t_thumbs.elapsed();
        assert!(
            thumbs_elapsed < Duration::from_millis(2),
            "3-card gallery thumb dispatch took {thumbs_elapsed:?}"
        );

        // Drain all items after debounce deadline and verify 20 saves collapsed into exactly 1.
        let after_debounce = base + Duration::from_millis(400);
        let mut save_count = 0usize;
        let mut thumb_count = 0usize;
        let mut meta_batches = 0usize;
        while let Ok(Some(item)) = queue.try_take_next_at(after_debounce) {
            match item {
                IoWorkItem::SaveShelf(_) => save_count += 1,
                IoWorkItem::DecodeThumb(_) => thumb_count += 1,
                IoWorkItem::ProbeFileMetadata(b) => {
                    assert_eq!(b.len(), 10);
                    meta_batches += 1;
                }
                _ => {}
            }
        }
        assert_eq!(
            save_count, 1,
            "20 rapid saves must coalesce into 1 DPAPI save"
        );
        assert_eq!(thumb_count, 3);
        assert_eq!(meta_batches, 1);

        eprintln!(
            "[io_worker bench] 20x clip total={total_clip:?} max={max_clip_dispatch:?} (1 coalesced save), 10x drop={drop_elapsed:?}, 3x 4K thumb dispatch={thumbs_elapsed:?}"
        );
    }

    fn make_export_req(export_id: u64, copy_req: Option<u64>) -> ExportScreenshotRequest {
        ExportScreenshotRequest {
            export_id,
            copy_request_id: copy_req,
            width: 4,
            height: 4,
            bgra: Arc::new(vec![0xFFu8; 64]),
            config: ScreenshotConfig::default(),
            save_attempted: false,
            copy_attempted: copy_req.is_some(),
            pinned: false,
            pin_failed: false,
            save_as_target: None,
            gallery_fallback_path: Some(PathBuf::from(format!("/tmp/DLAND_shot_{export_id}.png"))),
            now_unix_secs: 1_700_000_000,
        }
    }

    #[test]
    fn export_and_pin_work_items_preempt_thumbs_and_metadata_and_flush_on_shutdown() {
        let queue = IoWorkQueue::new(Duration::from_millis(300));
        let now = Instant::now();

        // Enqueue in reverse priority order: lowest priority first.
        queue.enqueue_file_metadata(vec![FileMetadataRequest {
            id: 1,
            path: PathBuf::from("/tmp/doc.pdf"),
        }]);
        queue.enqueue_visible_thumbs(vec![ThumbDecodeRequest {
            id: 2,
            path: PathBuf::from("/tmp/thumb.png"),
            in_memory_png: None,
        }]);
        queue.enqueue_png_write(PngWriteRequest {
            path: PathBuf::from("/tmp/legacy.png"),
            png_bytes: Arc::from(vec![1u8, 2, 3]),
        });
        queue.enqueue_copy_screenshot(CopyScreenshotRequest {
            request_id: 10,
            path: PathBuf::from("/tmp/gallery.png"),
            in_memory_png: None,
        });
        queue.enqueue_pin_export(PinExportRequest {
            width: 4,
            height: 4,
            bgra: Arc::new(vec![0u8; 64]),
            kind: PinExportKind::Copy {
                request_id: 11,
                jpeg_quality: 90,
            },
        });
        queue.enqueue_screenshot_export(make_export_req(100, Some(12)));

        // Dequeue order must prioritize ExportScreenshot -> PinExport -> CopyScreenshot
        // -> WriteScreenshotPng -> DecodeThumb -> ProbeFileMetadata.
        let mut order = Vec::new();
        while let Ok(Some(item)) = queue.try_take_next_at(now) {
            let tag = match item {
                IoWorkItem::ExportScreenshot(r) => format!("export:{}", r.export_id),
                IoWorkItem::PinExport(_) => "pin_export".to_string(),
                IoWorkItem::CopyScreenshot(_) => "copy_screenshot".to_string(),
                IoWorkItem::WriteScreenshotPng(_) => "write_png".to_string(),
                IoWorkItem::DecodeThumb(_) => "decode_thumb".to_string(),
                IoWorkItem::ProbeFileMetadata(_) => "probe_meta".to_string(),
                IoWorkItem::SaveShelf(_) => "save_shelf".to_string(),
            };
            order.push(tag);
        }
        assert_eq!(
            order,
            vec![
                "export:100",
                "pin_export",
                "copy_screenshot",
                "write_png",
                "decode_thumb",
                "probe_meta",
            ]
        );

        // Shutdown flush must preserve ExportScreenshot, PinExport(Save), and WriteScreenshotPng,
        // while dropping UI-only PinExport(Copy), CopyScreenshot, DecodeThumb, and ProbeFileMetadata.
        queue.enqueue_file_metadata(vec![FileMetadataRequest {
            id: 3,
            path: PathBuf::from("/tmp/drop_meta.pdf"),
        }]);
        queue.enqueue_visible_thumbs(vec![ThumbDecodeRequest {
            id: 4,
            path: PathBuf::from("/tmp/drop_thumb.png"),
            in_memory_png: None,
        }]);
        queue.enqueue_copy_screenshot(CopyScreenshotRequest {
            request_id: 20,
            path: PathBuf::from("/tmp/drop_copy.png"),
            in_memory_png: None,
        });
        queue.enqueue_pin_export(PinExportRequest {
            width: 4,
            height: 4,
            bgra: Arc::new(vec![0u8; 64]),
            kind: PinExportKind::Copy {
                request_id: 21,
                jpeg_quality: 90,
            },
        });
        queue.enqueue_pin_export(PinExportRequest {
            width: 4,
            height: 4,
            bgra: Arc::new(vec![0u8; 64]),
            kind: PinExportKind::Save {
                config: ScreenshotConfig::default(),
            },
        });
        queue.enqueue_screenshot_export(make_export_req(200, Some(22)));
        queue.request_flush_and_shutdown();

        let mut drained = Vec::new();
        while let Ok(Some(item)) = queue.try_take_next_at(now) {
            match item {
                IoWorkItem::ExportScreenshot(r) => drained.push(format!("export:{}", r.export_id)),
                IoWorkItem::PinExport(PinExportRequest {
                    kind: PinExportKind::Save { .. },
                    ..
                }) => drained.push("pin_save".to_string()),
                other => panic!("unexpected non-durable item during shutdown: {other:?}"),
            }
        }
        assert_eq!(drained, vec!["export:200", "pin_save"]);
        assert!(matches!(queue.try_take_next_at(now), Ok(None)));

        // Also verify take_unflushed_exports fallback returns queued exports and pin saves.
        let q2 = IoWorkQueue::new(Duration::from_millis(300));
        q2.enqueue_screenshot_export(make_export_req(300, None));
        q2.enqueue_pin_export(PinExportRequest {
            width: 4,
            height: 4,
            bgra: Arc::new(vec![0u8; 64]),
            kind: PinExportKind::Copy {
                request_id: 30,
                jpeg_quality: 90,
            },
        });
        q2.enqueue_pin_export(PinExportRequest {
            width: 4,
            height: 4,
            bgra: Arc::new(vec![0u8; 64]),
            kind: PinExportKind::Save {
                config: ScreenshotConfig::default(),
            },
        });
        let (exports, pin_saves) = q2.take_unflushed_exports();
        assert_eq!(exports.len(), 1);
        assert_eq!(exports[0].export_id, 300);
        assert_eq!(pin_saves.len(), 1);
        assert!(matches!(pin_saves[0].kind, PinExportKind::Save { .. }));
    }

    #[test]
    fn copy_request_tracker_clones_share_latest_wins_sequence_and_reject_stale_ids() {
        let ui_tracker = CopyRequestTracker::new();
        let pin_tracker = ui_tracker.clone();

        let id1 = ui_tracker.next_request_id();
        assert!(ui_tracker.is_latest(id1));
        assert!(pin_tracker.is_latest(id1));

        let id2 = pin_tracker.next_request_id();
        assert!(id2 > id1);
        assert!(!ui_tracker.is_latest(id1));
        assert!(ui_tracker.is_latest(id2));

        let id3 = ui_tracker.next_request_id();
        assert!(!pin_tracker.is_latest(id2));
        assert!(pin_tracker.is_latest(id3));
    }

    #[test]
    fn clipboard_retry_queue_retries_non_blocking_degrades_after_max_attempts_and_drops_preempted_payload()
     {
        use std::sync::atomic::{AtomicUsize, Ordering};

        struct TrackedPayload {
            id: u64,
            drops: Arc<AtomicUsize>,
        }
        impl Drop for TrackedPayload {
            fn drop(&mut self) {
                self.drops.fetch_add(1, Ordering::SeqCst);
            }
        }

        let drops = Arc::new(AtomicUsize::new(0));
        let mut retry: ClipboardRetryQueue<TrackedPayload> = ClipboardRetryQueue::new();
        assert!(!retry.has_pending());
        assert_eq!(retry.pending_request_id(), None);
        assert_eq!(retry.try_commit_with(|_| Ok(())), ClipboardRetryStep::Idle);

        // 1. Preemption drops older payload immediately (simulating OwnedHGlobal GlobalFree).
        retry.submit(
            1,
            TrackedPayload {
                id: 1,
                drops: Arc::clone(&drops),
            },
            ClipboardCommitSource::GalleryCopy {
                width: 640,
                height: 480,
            },
        );
        retry.submit(
            2,
            TrackedPayload {
                id: 2,
                drops: Arc::clone(&drops),
            },
            ClipboardCommitSource::ScreenshotExport { export_id: 99 },
        );
        assert_eq!(
            drops.load(Ordering::SeqCst),
            1,
            "preempted payload must be dropped immediately"
        );
        assert!(retry.has_pending());
        assert_eq!(retry.pending_request_id(), Some(2));

        // 2. Busy twice, then Committed on attempt 3 without sleeping.
        let mut seen_attempts = 0u8;
        for expected_attempt in 1..=2u8 {
            let step = retry.try_commit_with(|slot| {
                assert_eq!(slot.as_ref().unwrap().id, 2);
                seen_attempts += 1;
                Err(ClipboardCommitStatus::Busy)
            });
            assert_eq!(
                step,
                ClipboardRetryStep::ScheduleRetry {
                    delay_ms: CLIPBOARD_RETRY_INTERVAL_MS,
                    attempt: expected_attempt,
                }
            );
            assert!(retry.has_pending());
        }
        let step3 = retry.try_commit_with(|slot| {
            let taken = slot.take().unwrap();
            assert_eq!(taken.id, 2);
            seen_attempts += 1;
            Ok(())
        });
        assert_eq!(seen_attempts, 3);
        assert_eq!(
            step3,
            ClipboardRetryStep::Committed {
                request_id: 2,
                source: ClipboardCommitSource::ScreenshotExport { export_id: 99 },
            }
        );
        assert!(!retry.has_pending());
        assert_eq!(drops.load(Ordering::SeqCst), 2);

        // 3. Exhausting CLIPBOARD_RETRY_MAX_ATTEMPTS Busy responses degrades to Failed and drops.
        retry.submit(
            3,
            TrackedPayload {
                id: 3,
                drops: Arc::clone(&drops),
            },
            ClipboardCommitSource::PinCopy {
                width: 100,
                height: 80,
            },
        );
        for attempt in 1..CLIPBOARD_RETRY_MAX_ATTEMPTS {
            let step = retry.try_commit_with(|_| Err(ClipboardCommitStatus::Busy));
            assert_eq!(
                step,
                ClipboardRetryStep::ScheduleRetry {
                    delay_ms: CLIPBOARD_RETRY_INTERVAL_MS,
                    attempt,
                }
            );
        }
        let final_step = retry.try_commit_with(|_| Err(ClipboardCommitStatus::Busy));
        assert_eq!(
            final_step,
            ClipboardRetryStep::Failed {
                request_id: 3,
                source: ClipboardCommitSource::PinCopy {
                    width: 100,
                    height: 80,
                },
            }
        );
        assert!(!retry.has_pending());
        assert_eq!(drops.load(Ordering::SeqCst), 3);

        // 4. Fatal failure stops immediately without scheduling retries.
        retry.submit(
            4,
            TrackedPayload {
                id: 4,
                drops: Arc::clone(&drops),
            },
            ClipboardCommitSource::GalleryCopy {
                width: 320,
                height: 240,
            },
        );
        let fatal = retry.try_commit_with(|_| Err(ClipboardCommitStatus::Failed));
        assert_eq!(
            fatal,
            ClipboardRetryStep::Failed {
                request_id: 4,
                source: ClipboardCommitSource::GalleryCopy {
                    width: 320,
                    height: 240,
                },
            }
        );
        assert!(!retry.has_pending());
        assert_eq!(drops.load(Ordering::SeqCst), 4);
    }

    #[test]
    fn in_flight_write_tracker_waits_for_completion_and_respects_timeout() {
        let queue = Arc::new(IoWorkQueue::new(Duration::from_millis(300)));
        let target = PathBuf::from("/tmp/DLAND_shot_drag_race.png");

        // Unknown path returns immediately.
        assert!(queue.wait_for_path_written(&target, Duration::from_millis(50)));

        // Enqueueing an export with gallery_fallback_path marks `target` as in-flight.
        let mut req = make_export_req(501, None);
        req.gallery_fallback_path = Some(target.clone());
        queue.enqueue_screenshot_export(req);
        assert!(!queue.wait_for_path_written(&target, Duration::from_millis(15)));

        // Spawn a thread that finishes the write shortly after; waiter must unblock and return true.
        let q_bg = Arc::clone(&queue);
        let target_bg = target.clone();
        let handle = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(10));
            q_bg.mark_path_finished(&target_bg);
        });
        assert!(queue.wait_for_path_written(&target, Duration::from_millis(500)));
        handle.join().unwrap();
    }

    #[test]
    fn async_export_ui_handoff_stays_under_240hz_frame_budget_for_4k_and_long_shots() {
        use dland_capture::compositor::downscale_bgra_box;
        use dland_capture::export::{build_dibv5_payload, write_file_atomic};

        let queue = IoWorkQueue::new(Duration::from_millis(300));
        let temp_dir =
            std::env::temp_dir().join(format!("dland_export_perf_bench_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&temp_dir);
        std::fs::create_dir_all(&temp_dir).unwrap();

        for (label, w, h) in [("4K", 3840u32, 2160u32), ("1920x8000", 1920u32, 8000u32)] {
            let byte_len = (w as usize) * (h as usize) * 4;
            let raw_frame = vec![0x88u8; byte_len];

            // Measure new UI-thread handoff: wrap in O(1) Arc<Vec<u8>> + enqueue into IoWorkQueue.
            let t_handoff = Instant::now();
            let shared: Arc<Vec<u8>> = Arc::new(raw_frame);
            let pin_share = Arc::clone(&shared);
            queue.enqueue_screenshot_export(ExportScreenshotRequest {
                export_id: 1,
                copy_request_id: Some(1),
                width: w,
                height: h,
                bgra: Arc::clone(&shared),
                config: ScreenshotConfig::default(),
                save_attempted: false,
                copy_attempted: true,
                pinned: true,
                pin_failed: false,
                save_as_target: None,
                gallery_fallback_path: Some(temp_dir.join(format!("DLAND_shot_{label}.png"))),
                now_unix_secs: 1_700_000_000,
            });
            let handoff_elapsed = t_handoff.elapsed();
            assert!(Arc::ptr_eq(&shared, &pin_share));

            // Drain queue item and measure old synchronous pure-Rust baseline work (downscale +
            // CF_DIBV5 + 2x atomic PNG writes in copy-only mode).
            let item = queue.try_take_next_at(Instant::now()).unwrap().unwrap();
            let req = match item {
                IoWorkItem::ExportScreenshot(r) => r,
                other => panic!("expected ExportScreenshot, got {other:?}"),
            };

            let fake_png = vec![0x55u8; 512 * 1024];
            let t_baseline = Instant::now();
            let _thumb = downscale_bgra_box(&req.bgra, req.width, req.height, 160, 120);
            let _dib = build_dibv5_payload(req.width, req.height, &req.bgra).unwrap();
            let p1 = temp_dir.join(format!("baseline_last_{label}.png"));
            let p2 = temp_dir.join(format!("baseline_gallery_{label}.png"));
            write_file_atomic(&p1, &fake_png).unwrap();
            write_file_atomic(&p2, &fake_png).unwrap();
            let baseline_elapsed = t_baseline.elapsed();

            eprintln!(
                "[export bench {label} ({w}x{h})] ui_handoff={handoff_elapsed:?} vs sync_baseline={baseline_elapsed:?}"
            );
            // In release mode, UI handoff must stay well under the 4.17ms 240Hz frame budget.
            #[cfg(not(debug_assertions))]
            assert!(
                handoff_elapsed < Duration::from_millis(4),
                "{label} UI-thread handoff took {handoff_elapsed:?}, exceeding 4ms budget"
            );
            // Even in unoptimized debug builds, Arc::from + queue push takes <100ms.
            #[cfg(debug_assertions)]
            assert!(
                handoff_elapsed < Duration::from_millis(100),
                "{label} debug UI-thread handoff took {handoff_elapsed:?}"
            );
        }

        let _ = std::fs::remove_dir_all(&temp_dir);
    }
}
