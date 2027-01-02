//! Offline OCR (`Windows.Media.Ocr`) + pure-Rust QR decode + one-click privacy redaction bridge.
//!
//! All WinRT OCR work runs on a lazily-initialized persistent MTA worker thread
//! (`RoInitialize(RO_INIT_MULTITHREADED)`) that caches `OcrEngine` across invocations with
//! bounded timeout isolation, single-retry self-healing on WinRT error, and `SoftwareBitmap::LockBuffer`
//! single-pass direct writes so the Win32 STA UI thread can never deadlock on `IAsyncOperation::join`.

use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, mpsc};
use std::time::{Duration, Instant};

use dland_core::annotation::{AnnotationKind, MosaicMode, RectI32};
use dland_core::privacy_redact::{
    OcrWordBox, SensitiveKind, detect_sensitive_boxes, to_blur_annotations,
};

use crate::qr::{DecodedQrCode, decode_qr_codes_bgra};

#[cfg_attr(not(windows), allow(dead_code))]
const OCR_TIMEOUT: Duration = Duration::from_millis(4_500);

/// Combined offline text + QR extraction result for a screenshot region.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct OcrExtraction {
    /// Full recognized text joined by newlines (empty if OCR found no text).
    pub full_text: String,
    /// Word bounding boxes in region-local coordinates `(0..width, 0..height)`.
    pub words: Vec<OcrWordBox>,
    /// Any QR codes decoded offline from the same screenshot region.
    pub qr_codes: Vec<DecodedQrCode>,
}

impl OcrExtraction {
    /// Combines OCR text and decoded QR payloads into a clean clipboard string.
    pub fn combined_clipboard_text(&self) -> String {
        let mut parts: Vec<String> = Vec::new();
        let trimmed = self.full_text.trim();
        if !trimmed.is_empty() {
            parts.push(trimmed.to_string());
        }
        for qr in &self.qr_codes {
            if !qr.payload.trim().is_empty()
                && !parts.iter().any(|existing| existing.contains(&qr.payload))
            {
                parts.push(qr.payload.clone());
            }
        }
        parts.join("\n")
    }
}

/// Offsets region-local OCR word bounding boxes into virtual-screen pixel coordinates.
pub fn offset_word_boxes(words: &[OcrWordBox], origin_x: i32, origin_y: i32) -> Vec<OcrWordBox> {
    words
        .iter()
        .map(|w| OcrWordBox {
            text: w.text.clone(),
            bounds: RectI32::new(
                w.bounds.x.saturating_add(origin_x),
                w.bounds.y.saturating_add(origin_y),
                w.bounds.width,
                w.bounds.height,
            ),
        })
        .collect()
}

/// Runs local regex privacy detection (`dland_core::privacy_redact`) on region-local OCR word
/// boxes, inflates & clamps in region-local space, then offsets into virtual-screen coordinates
/// so secondary monitors with negative origins (e.g. `x = -1920`) never get clamped to `0`.
pub fn detect_privacy_redactions(
    words: &[OcrWordBox],
    origin_x: i32,
    origin_y: i32,
    mode: MosaicMode,
    intensity: f32,
) -> (Vec<SensitiveKind>, Vec<AnnotationKind>) {
    let matches = detect_sensitive_boxes(words);
    let kinds: Vec<SensitiveKind> = matches.iter().map(|(k, _)| *k).collect();
    let anns = to_blur_annotations(&matches, mode, intensity)
        .into_iter()
        .map(|ann| match ann {
            AnnotationKind::Mosaic {
                mode,
                shape: dland_core::annotation::MosaicShape::Rect(r),
                intensity,
            } => AnnotationKind::Mosaic {
                mode,
                shape: dland_core::annotation::MosaicShape::Rect(RectI32::new(
                    r.x.saturating_add(origin_x),
                    r.y.saturating_add(origin_y),
                    r.width,
                    r.height,
                )),
                intensity,
            },
            other => other,
        })
        .collect();
    (kinds, anns)
}

fn expected_bgra_len(width: u32, height: u32) -> Option<usize> {
    if width == 0 || height == 0 {
        return None;
    }
    (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4))
}

/// Copies `height` rows of packed BGRA pixels (`width * 4` bytes per row) into a
/// destination bitmap plane slice starting at `start_index` with byte stride `stride`.
/// Returns `false` if any dimension, stride, or capacity check fails.
#[cfg_attr(not(windows), allow(dead_code))]
fn copy_bgra_rows_into_plane(
    src: &[u8],
    width: usize,
    height: usize,
    dst: &mut [u8],
    start_index: usize,
    stride: usize,
) -> bool {
    if width == 0 || height == 0 {
        return false;
    }
    let Some(row_bytes) = width.checked_mul(4) else {
        return false;
    };
    let Some(src_needed) = row_bytes.checked_mul(height) else {
        return false;
    };
    if src.len() < src_needed || stride < row_bytes {
        return false;
    }
    let Some(last_row_off) = height
        .checked_sub(1)
        .and_then(|last| last.checked_mul(stride))
        .and_then(|off| start_index.checked_add(off))
    else {
        return false;
    };
    let Some(dst_end) = last_row_off.checked_add(row_bytes) else {
        return false;
    };
    if dst_end > dst.len() {
        return false;
    }

    for y in 0..height {
        let src_off = y * row_bytes;
        let dst_off = start_index + y * stride;
        dst[dst_off..dst_off + row_bytes].copy_from_slice(&src[src_off..src_off + row_bytes]);
    }
    true
}

#[cfg_attr(not(windows), allow(dead_code))]
struct OcrJob {
    width: u32,
    height: u32,
    total_bytes: usize,
    bgra: Arc<[u8]>,
    reply_tx: mpsc::Sender<(String, Vec<OcrWordBox>)>,
}

/// Backend contract hosted inside [`PersistentOcrWorker`] (WinRT MTA `OcrEngine` on Windows,
/// mock backends in cross-platform unit tests).
#[cfg_attr(not(windows), allow(dead_code))]
trait OcrBackend: Send + 'static {
    type Guard;
    type Engine;

    fn enter_thread(&mut self) -> Self::Guard;
    fn init_engine(&mut self) -> Result<Self::Engine, ()>;
    fn recognize(
        &mut self,
        engine: &mut Self::Engine,
        width: u32,
        height: u32,
        bgra: &[u8],
    ) -> Result<(String, Vec<OcrWordBox>), ()>;
}

#[cfg_attr(not(windows), allow(dead_code))]
struct ActiveWorker {
    generation: u64,
    tx: mpsc::Sender<OcrJob>,
}

/// Lazily-initialized persistent OCR worker with cached engine reuse, single-retry
/// self-healing on engine error, bounded timeout isolation, and automatic replacement
/// of wedged worker threads.
#[cfg_attr(not(windows), allow(dead_code))]
struct PersistentOcrWorker<F> {
    thread_name: &'static str,
    timeout: Duration,
    make_backend: F,
    state: Mutex<Option<ActiveWorker>>,
    next_generation: AtomicU64,
    timeout_count: AtomicU64,
    spawn_count: AtomicU64,
}

#[cfg_attr(not(windows), allow(dead_code))]
struct PendingOcrJob<'a, F> {
    worker: &'a PersistentOcrWorker<F>,
    generation: u64,
    reply_rx: mpsc::Receiver<(String, Vec<OcrWordBox>)>,
    deadline: Instant,
}

#[cfg_attr(not(windows), allow(dead_code))]
impl<F, B> PersistentOcrWorker<F>
where
    F: Fn() -> B + Send + Sync + 'static,
    B: OcrBackend,
{
    fn new(thread_name: &'static str, timeout: Duration, make_backend: F) -> Self {
        Self {
            thread_name,
            timeout,
            make_backend,
            state: Mutex::new(None),
            next_generation: AtomicU64::new(1),
            timeout_count: AtomicU64::new(0),
            spawn_count: AtomicU64::new(0),
        }
    }

    fn spawn_worker_locked(
        &self,
        guard: &mut Option<ActiveWorker>,
    ) -> Option<(u64, mpsc::Sender<OcrJob>)> {
        let generation = self.next_generation.fetch_add(1, Ordering::AcqRel);
        let (tx, rx) = mpsc::channel::<OcrJob>();
        let mut backend = (self.make_backend)();

        let spawned = std::thread::Builder::new()
            .name(self.thread_name.to_string())
            .spawn(move || {
                let _thread_guard = backend.enter_thread();
                let mut cached_engine: Option<B::Engine> = None;

                while let Ok(job) = rx.recv() {
                    let slice = &job.bgra[..job.total_bytes];
                    if cached_engine.is_none() {
                        cached_engine = backend.init_engine().ok();
                    }

                    let result = if let Some(engine) = cached_engine.as_mut() {
                        match backend.recognize(engine, job.width, job.height, slice) {
                            Ok(res) => res,
                            Err(()) => {
                                // Engine self-healing: rebuild once and retry once.
                                cached_engine = None;
                                if let Ok(mut fresh) = backend.init_engine() {
                                    match backend
                                        .recognize(&mut fresh, job.width, job.height, slice)
                                    {
                                        Ok(res) => {
                                            cached_engine = Some(fresh);
                                            res
                                        }
                                        Err(()) => (String::new(), Vec::new()),
                                    }
                                } else {
                                    (String::new(), Vec::new())
                                }
                            }
                        }
                    } else {
                        (String::new(), Vec::new())
                    };

                    let _ = job.reply_tx.send(result);
                }
            });

        if spawned.is_ok() {
            self.spawn_count.fetch_add(1, Ordering::AcqRel);
            *guard = Some(ActiveWorker {
                generation,
                tx: tx.clone(),
            });
            Some((generation, tx))
        } else {
            None
        }
    }

    fn get_or_spawn(&self) -> Option<(u64, mpsc::Sender<OcrJob>)> {
        let mut guard = self.state.lock().ok()?;
        if let Some(active) = guard.as_ref() {
            return Some((active.generation, active.tx.clone()));
        }
        self.spawn_worker_locked(&mut guard)
    }

    fn detach_if_generation(&self, generation: u64) {
        if let Ok(mut guard) = self.state.lock()
            && guard.as_ref().is_some_and(|w| w.generation == generation)
        {
            *guard = None;
        }
    }

    fn record_timeout_and_detach(&self, generation: u64) {
        self.timeout_count.fetch_add(1, Ordering::AcqRel);
        self.detach_if_generation(generation);
    }

    fn submit_async(
        &self,
        width: u32,
        height: u32,
        total_bytes: usize,
        bgra: Arc<[u8]>,
    ) -> Option<PendingOcrJob<'_, F>> {
        let deadline = Instant::now() + self.timeout;
        let (reply_tx, reply_rx) = mpsc::channel();
        let job = OcrJob {
            width,
            height,
            total_bytes,
            bgra,
            reply_tx,
        };

        let (mut generation, tx) = self.get_or_spawn()?;
        if let Err(send_err) = tx.send(job) {
            self.detach_if_generation(generation);
            let (fresh_gen, fresh_tx) = self.get_or_spawn()?;
            generation = fresh_gen;
            if fresh_tx.send(send_err.0).is_err() {
                self.detach_if_generation(generation);
                return None;
            }
        }

        Some(PendingOcrJob {
            worker: self,
            generation,
            reply_rx,
            deadline,
        })
    }

    fn recognize_blocking(
        &self,
        width: u32,
        height: u32,
        total_bytes: usize,
        bgra: Arc<[u8]>,
    ) -> (String, Vec<OcrWordBox>) {
        self.submit_async(width, height, total_bytes, bgra)
            .map(PendingOcrJob::wait)
            .unwrap_or_default()
    }

    #[cfg(test)]
    fn timeout_count(&self) -> u64 {
        self.timeout_count.load(Ordering::Acquire)
    }

    #[cfg(test)]
    fn spawn_count(&self) -> u64 {
        self.spawn_count.load(Ordering::Acquire)
    }
}

#[cfg_attr(not(windows), allow(dead_code))]
impl<F, B> PendingOcrJob<'_, F>
where
    F: Fn() -> B + Send + Sync + 'static,
    B: OcrBackend,
{
    fn wait(self) -> (String, Vec<OcrWordBox>) {
        let remaining = self.deadline.saturating_duration_since(Instant::now());
        match self.reply_rx.recv_timeout(remaining) {
            Ok(res) => res,
            Err(mpsc::RecvTimeoutError::Timeout) => {
                self.worker.record_timeout_and_detach(self.generation);
                (String::new(), Vec::new())
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                self.worker.detach_if_generation(self.generation);
                (String::new(), Vec::new())
            }
        }
    }
}

#[cfg(test)]
fn run_qr_and_ocr_parallel<FQr, FOcr>(
    width: u32,
    height: u32,
    bgra: Arc<[u8]>,
    qr_fn: FQr,
    ocr_fn: FOcr,
) -> OcrExtraction
where
    FQr: FnOnce(u32, u32, &[u8]) -> Vec<DecodedQrCode> + Send,
    FOcr: FnOnce(u32, u32, Arc<[u8]>) -> (String, Vec<OcrWordBox>) + Send,
{
    std::thread::scope(|scope| {
        let bgra_for_qr = Arc::clone(&bgra);
        let qr_spawn = std::thread::Builder::new()
            .name("dland-qr".to_string())
            .spawn_scoped(scope, move || qr_fn(width, height, &bgra_for_qr));
        match qr_spawn {
            Ok(qr_handle) => {
                let (full_text, words) = ocr_fn(width, height, bgra);
                let qr_codes = qr_handle.join().unwrap_or_default();
                OcrExtraction {
                    full_text,
                    words,
                    qr_codes,
                }
            }
            Err(_) => {
                let qr_codes = decode_qr_codes_bgra(width, height, &bgra);
                let (full_text, words) = ocr_fn(width, height, bgra);
                OcrExtraction {
                    full_text,
                    words,
                    qr_codes,
                }
            }
        }
    })
}

/// Runs offline OCR word recognition ONLY on a shared BGRA buffer (without running full-image QR
/// decoding), avoiding redundant pixel buffer copies on background worker threads.
pub fn recognize_words_only_shared(width: u32, height: u32, bgra: Arc<[u8]>) -> Vec<OcrWordBox> {
    let Some(total) = expected_bgra_len(width, height) else {
        return Vec::new();
    };
    if bgra.len() < total {
        return Vec::new();
    }
    #[cfg(windows)]
    {
        win32::recognize_text_winrt_shared(width, height, bgra).1
    }
    #[cfg(not(windows))]
    {
        let _ = (width, height, bgra);
        Vec::new()
    }
}

/// Runs offline OCR word recognition ONLY (without running full-image QR decoding),
/// used by one-click / auto privacy redaction to avoid wasted QR scans.
pub fn recognize_words_only(width: u32, height: u32, bgra: &[u8]) -> Vec<OcrWordBox> {
    let Some(total) = expected_bgra_len(width, height) else {
        return Vec::new();
    };
    if bgra.len() < total {
        return Vec::new();
    }
    recognize_words_only_shared(width, height, Arc::from(&bgra[..total]))
}

/// Runs offline QR decoding and (on Windows) `Windows.Media.Ocr` in parallel on a shared
/// `Arc<[u8]>` BGRA buffer without copying the image between workers or spawning per-call threads.
pub fn extract_text_and_qr_shared(width: u32, height: u32, bgra: Arc<[u8]>) -> OcrExtraction {
    let Some(total) = expected_bgra_len(width, height) else {
        return OcrExtraction::default();
    };
    if bgra.len() < total {
        return OcrExtraction::default();
    }

    #[cfg(windows)]
    {
        let pending_ocr = win32::submit_ocr_async(width, height, total, Arc::clone(&bgra));
        let qr_codes = decode_qr_codes_bgra(width, height, &bgra);
        let (full_text, words) = pending_ocr.map(PendingOcrJob::wait).unwrap_or_default();
        OcrExtraction {
            full_text,
            words,
            qr_codes,
        }
    }
    #[cfg(not(windows))]
    {
        let qr_codes = decode_qr_codes_bgra(width, height, &bgra);
        OcrExtraction {
            full_text: String::new(),
            words: Vec::new(),
            qr_codes,
        }
    }
}

/// Runs offline QR decoding on all platforms; on Windows also invokes `Windows.Media.Ocr`
/// concurrently with QR decoding.
pub fn extract_text_and_qr(width: u32, height: u32, bgra: &[u8]) -> OcrExtraction {
    let Some(total) = expected_bgra_len(width, height) else {
        return OcrExtraction::default();
    };
    if bgra.len() < total {
        return OcrExtraction::default();
    }
    extract_text_and_qr_shared(width, height, Arc::from(&bgra[..total]))
}

#[cfg(windows)]
pub mod win32 {
    use std::sync::{Arc, OnceLock};

    use dland_core::annotation::RectI32;
    use dland_core::privacy_redact::OcrWordBox;
    use windows::Graphics::Imaging::{BitmapBufferAccessMode, BitmapPixelFormat, SoftwareBitmap};
    use windows::Media::Ocr::OcrEngine;
    use windows::Win32::Foundation::E_INVALIDARG;
    use windows::Win32::System::WinRT::{
        IMemoryBufferByteAccess, RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize,
    };
    use windows::core::Interface;

    use crate::compositor::downscale_bgra_box;

    use super::{OCR_TIMEOUT, OcrBackend, PendingOcrJob, PersistentOcrWorker};

    pub(super) struct RoMtaGuard(bool);

    impl RoMtaGuard {
        fn init() -> Self {
            let ok = unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_ok();
            Self(ok)
        }
    }

    impl Drop for RoMtaGuard {
        fn drop(&mut self) {
            if self.0 {
                unsafe {
                    RoUninitialize();
                }
            }
        }
    }

    pub(super) struct CachedWinrtOcrEngine {
        engine: OcrEngine,
        max_dim: u32,
    }

    pub(super) struct WinrtOcrBackend;

    impl OcrBackend for WinrtOcrBackend {
        type Guard = RoMtaGuard;
        type Engine = CachedWinrtOcrEngine;

        fn enter_thread(&mut self) -> Self::Guard {
            RoMtaGuard::init()
        }

        fn init_engine(&mut self) -> Result<Self::Engine, ()> {
            let engine = OcrEngine::TryCreateFromUserProfileLanguages().map_err(|_| ())?;
            let max_dim = OcrEngine::MaxImageDimension().unwrap_or(4096).max(256);
            Ok(CachedWinrtOcrEngine { engine, max_dim })
        }

        fn recognize(
            &mut self,
            cached: &mut Self::Engine,
            width: u32,
            height: u32,
            bgra: &[u8],
        ) -> Result<(String, Vec<OcrWordBox>), ()> {
            recognize_with_engine(&cached.engine, cached.max_dim, width, height, bgra)
                .map_err(|_| ())
        }
    }

    fn make_winrt_backend() -> WinrtOcrBackend {
        WinrtOcrBackend
    }

    fn winrt_worker() -> &'static PersistentOcrWorker<fn() -> WinrtOcrBackend> {
        static WORKER: OnceLock<PersistentOcrWorker<fn() -> WinrtOcrBackend>> = OnceLock::new();
        WORKER.get_or_init(|| {
            PersistentOcrWorker::new("dland-ocr-worker", OCR_TIMEOUT, make_winrt_backend)
        })
    }

    pub(super) fn submit_ocr_async(
        width: u32,
        height: u32,
        total_bytes: usize,
        bgra: Arc<[u8]>,
    ) -> Option<PendingOcrJob<'static, fn() -> WinrtOcrBackend>> {
        if width > 16_384 || height > 16_384 || bgra.len() < total_bytes {
            return None;
        }
        winrt_worker().submit_async(width, height, total_bytes, bgra)
    }

    /// Runs `Windows.Media.Ocr` on the persistent MTA worker thread with a bounded timeout
    /// using a shared `Arc<[u8]>` buffer (zero redundant pixel copy) so the STA UI thread
    /// never deadlocks waiting for WinRT async completion.
    pub fn recognize_text_winrt_shared(
        width: u32,
        height: u32,
        bgra: Arc<[u8]>,
    ) -> (String, Vec<OcrWordBox>) {
        let Some(total) = super::expected_bgra_len(width, height) else {
            return (String::new(), Vec::new());
        };
        if width > 16_384 || height > 16_384 || bgra.len() < total {
            return (String::new(), Vec::new());
        }
        winrt_worker().recognize_blocking(width, height, total, bgra)
    }

    /// Runs `Windows.Media.Ocr` on the persistent MTA worker thread with a bounded timeout
    /// so the STA UI thread never deadlocks waiting for WinRT async completion.
    pub fn recognize_text_winrt(width: u32, height: u32, bgra: &[u8]) -> (String, Vec<OcrWordBox>) {
        let Some(total) = super::expected_bgra_len(width, height) else {
            return (String::new(), Vec::new());
        };
        if width > 16_384 || height > 16_384 || bgra.len() < total {
            return (String::new(), Vec::new());
        }
        recognize_text_winrt_shared(width, height, Arc::from(&bgra[..total]))
    }

    fn write_bgra_to_software_bitmap(
        bitmap: &SoftwareBitmap,
        width: u32,
        height: u32,
        pixels: &[u8],
    ) -> windows::core::Result<()> {
        let buffer = bitmap.LockBuffer(BitmapBufferAccessMode::Write)?;
        let plane = buffer.GetPlaneDescription(0)?;
        let reference = buffer.CreateReference()?;
        let access: IMemoryBufferByteAccess = reference.cast()?;

        let mut dst_ptr = std::ptr::null_mut();
        let mut capacity = 0u32;
        unsafe {
            access.GetBuffer(&mut dst_ptr, &mut capacity)?;
        }

        let ok = if dst_ptr.is_null()
            || plane.StartIndex < 0
            || plane.Stride <= 0
            || plane.Width < width as i32
            || plane.Height < height as i32
        {
            false
        } else {
            let dst_slice = unsafe { std::slice::from_raw_parts_mut(dst_ptr, capacity as usize) };
            super::copy_bgra_rows_into_plane(
                pixels,
                width as usize,
                height as usize,
                dst_slice,
                plane.StartIndex as usize,
                plane.Stride as usize,
            )
        };

        drop(access);
        let _ = reference.Close();
        drop(reference);
        let _ = buffer.Close();
        drop(buffer);

        if !ok {
            return Err(windows::core::Error::from(E_INVALIDARG));
        }
        Ok(())
    }

    fn recognize_with_engine(
        engine: &OcrEngine,
        max_dim: u32,
        width: u32,
        height: u32,
        bgra: &[u8],
    ) -> windows::core::Result<(String, Vec<OcrWordBox>)> {
        let (ocr_w, ocr_h, scaled_buf) = if width > max_dim || height > max_dim {
            let (sw, sh, down) = downscale_bgra_box(bgra, width, height, max_dim, max_dim);
            (sw.max(1), sh.max(1), Some(down))
        } else {
            (width, height, None)
        };
        let scale_x = width as f64 / ocr_w as f64;
        let scale_y = height as f64 / ocr_h as f64;
        let pixels = scaled_buf.as_deref().unwrap_or(bgra);

        let bitmap = SoftwareBitmap::Create(BitmapPixelFormat::Bgra8, ocr_w as i32, ocr_h as i32)?;
        write_bgra_to_software_bitmap(&bitmap, ocr_w, ocr_h, pixels)?;
        let result = engine.RecognizeAsync(&bitmap)?.join()?;

        let mut lines_out = Vec::new();
        let mut words_out = Vec::new();
        let lines = result.Lines()?;
        for line in lines {
            let line_text = line.Text()?.to_string();
            if !line_text.trim().is_empty() {
                lines_out.push(line_text);
            }
            if let Ok(words) = line.Words() {
                for word in words {
                    if let (Ok(wt), Ok(rect)) = (word.Text(), word.BoundingRect()) {
                        let text = wt.to_string();
                        if !text.trim().is_empty() {
                            words_out.push(OcrWordBox {
                                text,
                                bounds: RectI32::new(
                                    (rect.X as f64 * scale_x).floor() as i32,
                                    (rect.Y as f64 * scale_y).floor() as i32,
                                    (rect.Width as f64 * scale_x).ceil().max(1.0) as i32,
                                    (rect.Height as f64 * scale_y).ceil().max(1.0) as i32,
                                ),
                            });
                        }
                    }
                }
            }
        }
        Ok((lines_out.join("\n"), words_out))
    }
}

#[cfg(test)]
mod tests {
    use dland_core::annotation::MosaicShape;

    use super::*;

    #[test]
    fn offsets_ocr_words_and_builds_editable_privacy_blur_annotations() {
        let words = vec![
            OcrWordBox {
                text: "联系".into(),
                bounds: RectI32::new(4, 10, 30, 18),
            },
            OcrWordBox {
                text: "13912345678".into(),
                bounds: RectI32::new(40, 10, 96, 18),
            },
            OcrWordBox {
                text: "dev@dland.app".into(),
                bounds: RectI32::new(40, 34, 110, 18),
            },
        ];

        // Negative monitor origin (-1920, 100) must preserve exact virtual screen coordinates!
        let (kinds, anns) =
            detect_privacy_redactions(&words, -1920, 100, MosaicMode::GaussianBlur, 12.0);
        assert_eq!(kinds, vec![SensitiveKind::PhoneCn, SensitiveKind::Email]);
        assert_eq!(anns.len(), 2);
        if let AnnotationKind::Mosaic {
            shape: MosaicShape::Rect(r),
            ..
        } = &anns[0]
        {
            // local (40, 10, 96, 18) inflated by 2 => (38, 8, 100, 22), offset by (-1920, 100)
            assert_eq!(r.x, -1882);
            assert_eq!(r.y, 108);
            assert_eq!(r.width, 100);
            assert_eq!(r.height, 22);
        } else {
            panic!("expected mosaic rect");
        }
    }

    #[test]
    fn combines_ocr_text_and_unique_qr_payloads() {
        let ext = OcrExtraction {
            full_text: "扫码打开".into(),
            words: Vec::new(),
            qr_codes: vec![DecodedQrCode {
                payload: "https://example.com".into(),
                bounds: RectI32::new(0, 0, 50, 50),
                version: 1,
            }],
        };
        assert_eq!(
            ext.combined_clipboard_text(),
            "扫码打开\nhttps://example.com"
        );
    }

    #[test]
    fn parallel_qr_and_ocr_overlap_execution_and_match_serial_result() {
        use std::sync::{Condvar, Mutex};
        use std::time::{Duration, Instant};

        let bgra: Arc<[u8]> = Arc::from(vec![255u8; 64 * 64 * 4]);
        let ptr_before = bgra.as_ptr() as usize;
        let rendezvous = Arc::new((Mutex::new(0usize), Condvar::new()));
        let r_qr = Arc::clone(&rendezvous);
        let r_ocr = Arc::clone(&rendezvous);

        let qr_delay = Duration::from_millis(90);
        let ocr_delay = Duration::from_millis(90);

        let started = Instant::now();
        let result = run_qr_and_ocr_parallel(
            64,
            64,
            bgra,
            move |_w, _h, slice| {
                // Verify zero-copy pointer sharing with the original Arc<[u8]>.
                assert_eq!(slice.as_ptr() as usize, ptr_before);
                let (lock, cv) = &*r_qr;
                let mut count = lock.lock().unwrap();
                *count += 1;
                cv.notify_all();
                let (guard, timeout) = cv
                    .wait_timeout_while(count, Duration::from_secs(2), |c| *c < 2)
                    .unwrap();
                assert!(
                    !timeout.timed_out() && *guard == 2,
                    "QR and OCR did not overlap concurrently"
                );
                drop(guard);
                std::thread::sleep(qr_delay);
                vec![DecodedQrCode {
                    payload: "https://dland.app".into(),
                    bounds: RectI32::new(4, 4, 32, 32),
                    version: 2,
                }]
            },
            move |_w, _h, shared| {
                assert_eq!(shared.as_ptr() as usize, ptr_before);
                let (lock, cv) = &*r_ocr;
                let mut count = lock.lock().unwrap();
                *count += 1;
                cv.notify_all();
                let (guard, timeout) = cv
                    .wait_timeout_while(count, Duration::from_secs(2), |c| *c < 2)
                    .unwrap();
                assert!(
                    !timeout.timed_out() && *guard == 2,
                    "OCR and QR did not overlap concurrently"
                );
                drop(guard);
                std::thread::sleep(ocr_delay);
                (
                    "Hello DLAND".into(),
                    vec![OcrWordBox {
                        text: "Hello".into(),
                        bounds: RectI32::new(10, 12, 40, 16),
                    }],
                )
            },
        );
        let elapsed = started.elapsed();

        assert!(
            elapsed < qr_delay + ocr_delay,
            "expected parallel execution < {:?}, took {:?}",
            qr_delay + ocr_delay,
            elapsed
        );
        assert_eq!(result.full_text, "Hello DLAND");
        assert_eq!(result.words.len(), 1);
        assert_eq!(result.qr_codes.len(), 1);
        assert_eq!(
            result.combined_clipboard_text(),
            "Hello DLAND\nhttps://dland.app"
        );
    }

    #[test]
    fn parallel_4k_bgra_matches_serial_qr_and_overlaps_ocr() {
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::time::{Duration, Instant};

        // 4K blank BGRA buffer (~33 MB) shared via Arc<[u8]> without copying.
        let w = 3840u32;
        let h = 2160u32;
        let bgra: Arc<[u8]> = Arc::from(vec![240u8; (w as usize) * (h as usize) * 4]);
        let ptr_before = bgra.as_ptr() as usize;

        let serial_qr = decode_qr_codes_bgra(w, h, &bgra);
        let ocr_delay = Duration::from_millis(80);
        let ocr_ran = Arc::new(AtomicBool::new(false));
        let ocr_ran_flag = Arc::clone(&ocr_ran);

        let t0 = Instant::now();
        let ext = run_qr_and_ocr_parallel(
            w,
            h,
            Arc::clone(&bgra),
            move |width, height, slice| {
                assert_eq!(slice.as_ptr() as usize, ptr_before);
                decode_qr_codes_bgra(width, height, slice)
            },
            move |_width, _height, shared| {
                assert_eq!(shared.as_ptr() as usize, ptr_before);
                std::thread::sleep(ocr_delay);
                ocr_ran_flag.store(true, Ordering::Release);
                (
                    "4K text".into(),
                    vec![OcrWordBox {
                        text: "4K".into(),
                        bounds: RectI32::new(100, 200, 50, 24),
                    }],
                )
            },
        );
        let _elapsed = t0.elapsed();

        assert!(ocr_ran.load(Ordering::Acquire));
        assert_eq!(ext.qr_codes, serial_qr);
        assert_eq!(ext.full_text, "4K text");
        assert_eq!(ext.words.len(), 1);

        // Public entry points handle invalid/empty inputs safely without panicking.
        assert_eq!(extract_text_and_qr(0, 100, &[]), OcrExtraction::default());
        assert_eq!(
            extract_text_and_qr(10, 10, &[0u8; 4]),
            OcrExtraction::default()
        );
        assert!(recognize_words_only(0, 0, &[]).is_empty());
        assert!(recognize_words_only(10, 10, &[0u8; 4]).is_empty());
    }

    #[test]
    fn offset_word_boxes_applies_positive_negative_and_saturating_offsets() {
        let words = vec![
            OcrWordBox {
                text: "Primary".into(),
                bounds: RectI32::new(10, 20, 80, 24),
            },
            OcrWordBox {
                text: "MaxBound".into(),
                bounds: RectI32::new(i32::MAX - 5, i32::MIN + 5, 40, 16),
            },
        ];

        // Negative secondary-monitor origin (-1920, -1080).
        let neg = offset_word_boxes(&words, -1920, -1080);
        assert_eq!(neg.len(), 2);
        assert_eq!(neg[0].text, "Primary");
        assert_eq!(neg[0].bounds, RectI32::new(-1910, -1060, 80, 24));
        assert_eq!(neg[1].text, "MaxBound");
        assert_eq!(
            neg[1].bounds,
            RectI32::new(i32::MAX - 1925, i32::MIN, 40, 16)
        );

        // Positive monitor origin with saturating upper bound.
        let pos = offset_word_boxes(&words, 1920, 240);
        assert_eq!(pos[0].bounds, RectI32::new(1930, 260, 80, 24));
        assert_eq!(
            pos[1].bounds,
            RectI32::new(i32::MAX, i32::MIN + 245, 40, 16)
        );
    }

    #[test]
    fn extract_text_and_qr_decodes_qr_and_recognize_words_only_handles_blank_inputs() {
        let payload = "https://dland.app/ocr-qr-test";
        let (w, h, bgra) = crate::qr::tests::encode_test_qr_bgra(payload.as_bytes(), 3, 4, 5);
        let ext = extract_text_and_qr(w, h, &bgra);
        assert_eq!(ext.qr_codes.len(), 1);
        assert_eq!(ext.qr_codes[0].payload, payload);
        assert_eq!(ext.qr_codes[0].version, 3);

        // Blank white image and empty/zero-dimension inputs return empty word list safely.
        let blank = vec![255u8; 16 * 16 * 4];
        assert!(recognize_words_only(16, 16, &blank).is_empty());
        assert!(recognize_words_only(0, 16, &blank).is_empty());
        assert!(recognize_words_only(16, 0, &blank).is_empty());
        assert!(recognize_words_only_shared(0, 0, Arc::from([])).is_empty());
        assert!(recognize_words_only_shared(8, 8, Arc::from([0u8; 4])).is_empty());
    }

    #[test]
    fn copy_bgra_rows_into_plane_honors_start_index_padded_stride_and_rejects_invalid_bounds() {
        // 2x2 BGRA image: row 0 = [1..8], row 1 = [9..16]
        let src: Vec<u8> = (1u8..=16).collect();
        // Destination with start_index = 4 and padded stride = 12 (row_bytes = 8, 4 bytes padding)
        let mut dst = vec![0xAAu8; 4 + 12 + 8 + 4];
        assert!(copy_bgra_rows_into_plane(&src, 2, 2, &mut dst, 4, 12));
        // Prefix untouched
        assert_eq!(&dst[0..4], &[0xAA; 4]);
        // Row 0 at 4..12
        assert_eq!(&dst[4..12], &src[0..8]);
        // Padding between row 0 and row 1 untouched
        assert_eq!(&dst[12..16], &[0xAA; 4]);
        // Row 1 at 16..24
        assert_eq!(&dst[16..24], &src[8..16]);
        // Suffix untouched
        assert_eq!(&dst[24..28], &[0xAA; 4]);

        // Reject invalid dimensions, stride < row_bytes, short src, short dst, or overflow.
        let mut small_dst = vec![0u8; 16];
        assert!(!copy_bgra_rows_into_plane(&src, 0, 2, &mut small_dst, 0, 8));
        assert!(!copy_bgra_rows_into_plane(&src, 2, 0, &mut small_dst, 0, 8));
        assert!(!copy_bgra_rows_into_plane(&src, 2, 2, &mut small_dst, 0, 4));
        assert!(!copy_bgra_rows_into_plane(
            &src[..12],
            2,
            2,
            &mut small_dst,
            0,
            8
        ));
        assert!(!copy_bgra_rows_into_plane(
            &src,
            2,
            2,
            &mut small_dst[..15],
            0,
            8
        ));
        assert!(!copy_bgra_rows_into_plane(
            &src,
            2,
            2,
            &mut small_dst,
            usize::MAX,
            8
        ));
    }

    #[test]
    fn persistent_ocr_worker_reuses_thread_and_engine_and_self_heals_on_error() {
        use std::sync::atomic::AtomicUsize;
        use std::thread::ThreadId;

        struct MockShared {
            enter_count: AtomicUsize,
            init_count: AtomicUsize,
            fail_next: AtomicUsize,
            seen_threads: Mutex<Vec<ThreadId>>,
        }

        struct MockBackend(Arc<MockShared>);

        impl OcrBackend for MockBackend {
            type Guard = ();
            type Engine = usize;

            fn enter_thread(&mut self) -> Self::Guard {
                self.0.enter_count.fetch_add(1, Ordering::AcqRel);
            }

            fn init_engine(&mut self) -> Result<Self::Engine, ()> {
                let id = self.0.init_count.fetch_add(1, Ordering::AcqRel) + 1;
                Ok(id)
            }

            fn recognize(
                &mut self,
                engine: &mut Self::Engine,
                width: u32,
                height: u32,
                _bgra: &[u8],
            ) -> Result<(String, Vec<OcrWordBox>), ()> {
                self.0
                    .seen_threads
                    .lock()
                    .unwrap()
                    .push(std::thread::current().id());
                if self
                    .0
                    .fail_next
                    .try_update(Ordering::AcqRel, Ordering::Acquire, |n| n.checked_sub(1))
                    .is_ok()
                {
                    return Err(());
                }
                Ok((
                    format!("engine#{engine}:{width}x{height}"),
                    vec![OcrWordBox {
                        text: format!("e{engine}"),
                        bounds: RectI32::new(1, 2, 10, 12),
                    }],
                ))
            }
        }

        let shared = Arc::new(MockShared {
            enter_count: AtomicUsize::new(0),
            init_count: AtomicUsize::new(0),
            fail_next: AtomicUsize::new(0),
            seen_threads: Mutex::new(Vec::new()),
        });
        let factory_shared = Arc::clone(&shared);
        let worker =
            PersistentOcrWorker::new("test-ocr-worker", Duration::from_secs(2), move || {
                MockBackend(Arc::clone(&factory_shared))
            });

        let bgra: Arc<[u8]> = Arc::from(vec![0u8; 4 * 4 * 4]);

        // Consecutive requests reuse the same OS thread and cached engine#1.
        let r1 = worker.recognize_blocking(4, 4, bgra.len(), Arc::clone(&bgra));
        let r2 = worker.recognize_blocking(4, 4, bgra.len(), Arc::clone(&bgra));
        assert_eq!(r1.0, "engine#1:4x4");
        assert_eq!(r2.0, "engine#1:4x4");
        assert_eq!(worker.spawn_count(), 1);
        assert_eq!(shared.enter_count.load(Ordering::Acquire), 1);
        assert_eq!(shared.init_count.load(Ordering::Acquire), 1);

        // Trigger a single transient WinRT error: worker should rebuild engine#2 once and succeed.
        shared.fail_next.store(1, Ordering::Release);
        let r3 = worker.recognize_blocking(4, 4, bgra.len(), Arc::clone(&bgra));
        assert_eq!(r3.0, "engine#2:4x4");
        assert_eq!(worker.spawn_count(), 1);
        assert_eq!(shared.init_count.load(Ordering::Acquire), 2);

        // All calls executed on the exact same persistent worker thread.
        let tids = shared.seen_threads.lock().unwrap();
        assert!(tids.len() >= 4);
        assert!(tids.iter().all(|&tid| tid == tids[0]));
    }

    #[test]
    fn persistent_ocr_worker_timeout_isolates_caller_and_replaces_wedged_worker() {
        use std::sync::atomic::AtomicBool;

        struct HangShared {
            should_hang_next: AtomicBool,
            release_hang: Arc<(Mutex<bool>, std::sync::Condvar)>,
        }

        struct HangBackend(Arc<HangShared>);

        impl OcrBackend for HangBackend {
            type Guard = ();
            type Engine = ();

            fn enter_thread(&mut self) -> Self::Guard {}

            fn init_engine(&mut self) -> Result<Self::Engine, ()> {
                Ok(())
            }

            fn recognize(
                &mut self,
                _engine: &mut Self::Engine,
                _width: u32,
                _height: u32,
                _bgra: &[u8],
            ) -> Result<(String, Vec<OcrWordBox>), ()> {
                if self.0.should_hang_next.swap(false, Ordering::AcqRel) {
                    let (lock, cv) = &*self.0.release_hang;
                    let released = lock.lock().unwrap();
                    let _ = cv
                        .wait_timeout_while(released, Duration::from_secs(2), |r| !*r)
                        .unwrap();
                    return Ok(("stale".into(), Vec::new()));
                }
                Ok(("recovered".into(), Vec::new()))
            }
        }

        let release_hang = Arc::new((Mutex::new(false), std::sync::Condvar::new()));
        let shared = Arc::new(HangShared {
            should_hang_next: AtomicBool::new(true),
            release_hang: Arc::clone(&release_hang),
        });
        let factory_shared = Arc::clone(&shared);
        let worker =
            PersistentOcrWorker::new("test-ocr-timeout", Duration::from_millis(80), move || {
                HangBackend(Arc::clone(&factory_shared))
            });

        let bgra: Arc<[u8]> = Arc::from(vec![0u8; 4 * 4 * 4]);

        // First request hangs past timeout -> caller returns empty without deadlock.
        let t0 = Instant::now();
        let timed_out = worker.recognize_blocking(4, 4, bgra.len(), Arc::clone(&bgra));
        assert!(timed_out.0.is_empty() && timed_out.1.is_empty());
        assert!(t0.elapsed() < Duration::from_millis(500));
        assert_eq!(worker.timeout_count(), 1);
        assert_eq!(worker.spawn_count(), 1);

        // Next request must NOT block on the wedged worker; it spawns a replacement and succeeds.
        let recovered = worker.recognize_blocking(4, 4, bgra.len(), Arc::clone(&bgra));
        assert_eq!(recovered.0, "recovered");
        assert_eq!(worker.spawn_count(), 2);

        // Unblock the detached hung thread so it exits cleanly.
        let (lock, cv) = &*release_hang;
        *lock.lock().unwrap() = true;
        cv.notify_all();
    }
}
