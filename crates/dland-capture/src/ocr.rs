//! Offline OCR (`Windows.Media.Ocr`) + pure-Rust QR decode + one-click privacy redaction bridge.
//!
//! All WinRT OCR work runs on a dedicated MTA worker thread (`RoInitialize(RO_INIT_MULTITHREADED)`)
//! with a bounded timeout so the Win32 STA UI thread can never deadlock on `IAsyncOperation::join`.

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

/// Runs offline OCR word recognition ONLY (without running full-image QR decoding),
/// used by one-click / auto privacy redaction to avoid wasted QR scans.
pub fn recognize_words_only(width: u32, height: u32, bgra: &[u8]) -> Vec<OcrWordBox> {
    #[cfg(windows)]
    {
        win32::recognize_text_winrt(width, height, bgra).1
    }
    #[cfg(not(windows))]
    {
        let _ = (width, height, bgra);
        Vec::new()
    }
}

/// Runs offline QR decoding on all platforms; on Windows also invokes `Windows.Media.Ocr`.
pub fn extract_text_and_qr(width: u32, height: u32, bgra: &[u8]) -> OcrExtraction {
    let qr_codes = decode_qr_codes_bgra(width, height, bgra);
    #[cfg(windows)]
    {
        let (full_text, words) = win32::recognize_text_winrt(width, height, bgra);
        OcrExtraction {
            full_text,
            words,
            qr_codes,
        }
    }
    #[cfg(not(windows))]
    {
        OcrExtraction {
            full_text: String::new(),
            words: Vec::new(),
            qr_codes,
        }
    }
}

#[cfg(windows)]
pub mod win32 {
    use std::sync::mpsc;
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
    /// so the STA UI thread never deadlocks waiting for WinRT async completion.
    pub fn recognize_text_winrt(width: u32, height: u32, bgra: &[u8]) -> (String, Vec<OcrWordBox>) {
        let expected = (width as usize)
            .checked_mul(height as usize)
            .and_then(|n| n.checked_mul(4));
        let Some(total) = expected else {
            return (String::new(), Vec::new());
        };
        if width == 0 || height == 0 || width > 16_384 || height > 16_384 || bgra.len() < total {
            return (String::new(), Vec::new());
        }

        let buf = bgra[..total].to_vec();
        let (tx, rx) = mpsc::channel();
        let _ = std::thread::Builder::new()
            .name("dland-ocr".to_string())
            .spawn(move || {
                let res = recognize_in_mta(width, height, &buf).unwrap_or_default();
                let _ = tx.send(res);
            });

        rx.recv_timeout(OCR_TIMEOUT).unwrap_or_default()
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
}
