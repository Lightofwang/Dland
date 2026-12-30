//! Offline OCR (`Windows.Media.Ocr`) + pure-Rust QR decode + one-click privacy redaction bridge.
//!
//! All WinRT OCR work runs on a dedicated MTA worker thread (`RoInitialize(RO_INIT_MULTITHREADED)`)
//! with a bounded timeout so the Win32 STA UI thread can never deadlock on `IAsyncOperation::join`.

use std::sync::Arc;

use dland_core::annotation::{AnnotationKind, MosaicMode, RectI32};
use dland_core::privacy_redact::{
    OcrWordBox, SensitiveKind, detect_sensitive_boxes, to_blur_annotations,
};

use crate::qr::{DecodedQrCode, decode_qr_codes_bgra};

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
/// `Arc<[u8]>` BGRA buffer without copying the image between workers.
pub fn extract_text_and_qr_shared(width: u32, height: u32, bgra: Arc<[u8]>) -> OcrExtraction {
    let Some(total) = expected_bgra_len(width, height) else {
        return OcrExtraction::default();
    };
    if bgra.len() < total {
        return OcrExtraction::default();
    }

    #[cfg(windows)]
    {
        run_qr_and_ocr_parallel(
            width,
            height,
            bgra,
            decode_qr_codes_bgra,
            win32::recognize_text_winrt_shared,
        )
    }
    #[cfg(not(windows))]
    {
        run_qr_and_ocr_parallel(width, height, bgra, decode_qr_codes_bgra, |_, _, _| {
            (String::new(), Vec::new())
        })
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
    use std::sync::{Arc, mpsc};
    use std::time::Duration;

    use dland_core::annotation::RectI32;
    use dland_core::privacy_redact::OcrWordBox;
    use windows::Graphics::Imaging::{BitmapPixelFormat, SoftwareBitmap};
    use windows::Media::Ocr::OcrEngine;
    use windows::Security::Cryptography::CryptographicBuffer;
    use windows::Win32::System::WinRT::{RO_INIT_MULTITHREADED, RoInitialize, RoUninitialize};

    use crate::compositor::downscale_bgra_box;

    const OCR_TIMEOUT: Duration = Duration::from_millis(4_500);

    struct RoMtaGuard(bool);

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

    /// Runs `Windows.Media.Ocr` on a short-lived MTA worker thread with a bounded timeout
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

        let (tx, rx) = mpsc::channel();
        let _ = std::thread::Builder::new()
            .name("dland-ocr".to_string())
            .spawn(move || {
                let res = recognize_in_mta(width, height, &bgra[..total]).unwrap_or_default();
                let _ = tx.send(res);
            });

        rx.recv_timeout(OCR_TIMEOUT).unwrap_or_default()
    }

    /// Runs `Windows.Media.Ocr` on a short-lived MTA worker thread with a bounded timeout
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

    fn recognize_in_mta(
        width: u32,
        height: u32,
        bgra: &[u8],
    ) -> windows::core::Result<(String, Vec<OcrWordBox>)> {
        let _ro = RoMtaGuard::init();
        let engine = OcrEngine::TryCreateFromUserProfileLanguages()?;
        let max_dim = OcrEngine::MaxImageDimension().unwrap_or(4096).max(256);

        let (ocr_w, ocr_h, scaled_buf) = if width > max_dim || height > max_dim {
            let (sw, sh, down) = downscale_bgra_box(bgra, width, height, max_dim, max_dim);
            (sw.max(1), sh.max(1), Some(down))
        } else {
            (width, height, None)
        };
        let scale_x = width as f64 / ocr_w as f64;
        let scale_y = height as f64 / ocr_h as f64;
        let pixels = scaled_buf.as_deref().unwrap_or(bgra);

        let ibuf = CryptographicBuffer::CreateFromByteArray(pixels)?;
        let bitmap = SoftwareBitmap::CreateCopyFromBuffer(
            &ibuf,
            BitmapPixelFormat::Bgra8,
            ocr_w as i32,
            ocr_h as i32,
        )?;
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
}
