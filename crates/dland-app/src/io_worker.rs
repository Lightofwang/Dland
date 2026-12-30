//! Dedicated asynchronous I/O, WIC image decoding, and coalesced DPAPI persistence worker.
//!
//! Keeps all blocking disk reads/writes, WIC full-resolution image decoding/downscaling,
//! filesystem metadata probing, and Windows DPAPI (`CryptProtectData`) encryption completely
//! off the 240Hz UI thread. Completed results are delivered back to the island window via
//! a coalesced `PostMessageW` notification (`WM_WORKER_IO`).

#![cfg_attr(not(windows), allow(dead_code))]

use std::collections::{HashMap, HashSet, VecDeque};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

use dland_providers::clipboard::ShelfStore;
use dland_render::ThumbnailPreview;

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

#[derive(Debug, Clone)]
pub enum CopyScreenshotOutcome {
    MissingFile,
    DecodeFailed,
    Ready {
        width: u32,
        height: u32,
        bgra: Vec<u8>,
        png_bytes: Arc<[u8]>,
    },
}

#[derive(Debug, Clone)]
pub struct CopyScreenshotResult {
    pub request_id: u64,
    pub outcome: CopyScreenshotOutcome,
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
    CopyScreenshot(CopyScreenshotRequest),
    WriteScreenshotPng(PngWriteRequest),
    DecodeThumb(ThumbDecodeRequest),
    ProbeFileMetadata(Vec<FileMetadataRequest>),
    SaveShelf(ShelfSaveRequest),
}

#[derive(Debug)]
pub enum IoCompletion {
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
    pending_copy: Option<CopyScreenshotRequest>,
    pending_png_writes: VecDeque<PngWriteRequest>,
    pending_thumbs: VecDeque<ThumbDecodeRequest>,
    pending_metadata: Vec<FileMetadataRequest>,
    pending_shelf_save: Option<PendingShelfSave>,
    shutdown: bool,
}

/// Priority-ordered, coalescing work queue shared between the UI thread and the async I/O worker.
pub struct IoWorkQueue {
    state: Mutex<IoQueueState>,
    wake: Condvar,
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
            debounce,
        }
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

    /// Signals shutdown, discards UI-only work, and wakes the worker to flush all pending PNG
    /// writes and any coalesced DPAPI shelf save before exiting.
    pub fn request_flush_and_shutdown(&self) {
        let Ok(mut guard) = self.state.lock() else {
            return;
        };
        guard.shutdown = true;
        guard.pending_copy = None;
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
            if let Some(png) = guard.pending_png_writes.pop_front() {
                return Ok(Some(IoWorkItem::WriteScreenshotPng(png)));
            }
            if let Some(shelf) = guard.pending_shelf_save.take() {
                return Ok(Some(IoWorkItem::SaveShelf(shelf.req)));
            }
            return Ok(None);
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

/// Monotonic request ID tracker ensuring only the latest screenshot copy click updates the
/// system clipboard when a user clicks multiple gallery cards rapidly.
#[derive(Default)]
pub struct CopyRequestTracker {
    latest_id: u64,
}

impl CopyRequestTracker {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn next_request_id(&mut self) -> u64 {
        self.latest_id = self.latest_id.saturating_add(1);
        self.latest_id
    }

    pub fn is_latest(&self, request_id: u64) -> bool {
        request_id != 0 && request_id == self.latest_id
    }
}

#[cfg(windows)]
pub mod win32 {
    use std::sync::Arc;
    use std::thread::JoinHandle;

    use dland_capture::compositor::downscale_bgra_box;
    use dland_capture::export::win32::decode_image_wic;
    use dland_capture::export::write_file_atomic;
    use dland_providers::clipboard::{self, ShelfStore};
    use windows::Win32::Foundation::{HWND, LPARAM, WPARAM};
    use windows::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize};
    use windows::Win32::UI::WindowsAndMessaging::PostMessageW;

    use super::{
        CopyScreenshotOutcome, CopyScreenshotRequest, CopyScreenshotResult, FileMetadataRequest,
        FileMetadataResult, IoCompletion, IoResultQueue, IoWorkItem, IoWorkQueue, PngWriteRequest,
        SHELF_SAVE_DEBOUNCE, ThumbDecodeRequest, ThumbDecodeResult,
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

    /// Owns the dedicated `"dland-io-worker"` thread executing disk I/O, WIC image decoding,
    /// file metadata probing, and coalesced DPAPI shelf persistence off the UI thread.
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
                    // Initialize STA COM once for WIC decoding on this worker thread.
                    let _com_guard = ComStaGuard::enter();

                    while let Some(item) = worker_shared.queue.take_next_blocking() {
                        match item {
                            IoWorkItem::CopyScreenshot(req) => {
                                let res = execute_copy_screenshot(req);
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
                                if worker_shared
                                    .results
                                    .publish(IoCompletion::PngWriteFinished { path: req.path, ok })
                                    && !worker_shared.queue.is_shutdown()
                                {
                                    post_io_ready(target_hwnd, wm_io);
                                }
                            }
                            IoWorkItem::DecodeThumb(req) => {
                                let res = execute_thumb_decode(req);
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

        /// Signals shutdown, waits for the worker thread to flush all pending PNG writes and any
        /// debounced DPAPI shelf save, and falls back to synchronous writes if thread spawn failed.
        pub fn flush_and_shutdown(&mut self) {
            self.shared.queue.request_flush_and_shutdown();
            if let Some(handle) = self.join_handle.take() {
                let _ = handle.join();
            }
            let (unflushed_pngs, unflushed_shelf) = self.shared.queue.take_unflushed_persistence();
            for png in unflushed_pngs {
                let _ = execute_png_write(&png);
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

    fn execute_png_write(req: &PngWriteRequest) -> bool {
        if let Some(parent) = req.path.parent() {
            let _ = std::fs::create_dir_all(parent);
        }
        write_file_atomic(&req.path, &req.png_bytes).is_ok()
    }

    fn execute_thumb_decode(req: ThumbDecodeRequest) -> ThumbDecodeResult {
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
        let Ok((w, h, bgra)) = decode_image_wic(&bytes) else {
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

    fn execute_copy_screenshot(req: CopyScreenshotRequest) -> CopyScreenshotResult {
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
        let Ok((width, height, bgra)) = decode_image_wic(&png_bytes) else {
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
                bgra,
                png_bytes,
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

        let mut copy_tracker = CopyRequestTracker::new();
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
}
