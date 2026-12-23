//! Automatic local privacy redaction rules (OCR word boxes -> editable blur rectangles).

use std::sync::OnceLock;

use regex_lite::Regex;

use crate::annotation::{AnnotationKind, MosaicMode, MosaicShape, RectI32};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct OcrWordBox {
    pub text: String,
    pub bounds: RectI32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum SensitiveKind {
    PhoneCn,
    Email,
    Ipv4,
    ApiKey,
}

struct Patterns {
    phone_cn: Regex,
    email: Regex,
    ipv4: Regex,
    api_key: Regex,
}

fn patterns() -> &'static Patterns {
    static P: OnceLock<Patterns> = OnceLock::new();
    P.get_or_init(|| Patterns {
        phone_cn: Regex::new(r"(?:^|\D)(1[3-9]\d{9})(?:$|\D)").unwrap(),
        email: Regex::new(r"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}").unwrap(),
        ipv4: Regex::new(
            r"(?:^|[^0-9.])((?:25[0-5]|2[0-4]\d|1?\d?\d)(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3})(?:$|[^0-9.])",
        )
        .unwrap(),
        api_key: Regex::new(
            r"\b(?:sk-[A-Za-z0-9_\-]{16,}|gh[po]_[A-Za-z0-9]{20,}|AIza[0-9A-Za-z_\-]{20,}|AKIA[0-9A-Z]{16})\b",
        )
        .unwrap(),
    })
}

/// Scans OCR word boxes locally for phone numbers, emails, IPv4 addresses, and API keys.
pub fn detect_sensitive_boxes(boxes: &[OcrWordBox]) -> Vec<(SensitiveKind, RectI32)> {
    let p = patterns();
    let mut out = Vec::new();
    for item in boxes {
        let text = item.text.trim();
        if text.is_empty() {
            continue;
        }
        if p.api_key.is_match(text) {
            out.push((SensitiveKind::ApiKey, item.bounds));
        } else if p.email.is_match(text) {
            out.push((SensitiveKind::Email, item.bounds));
        } else if p.phone_cn.is_match(text) {
            out.push((SensitiveKind::PhoneCn, item.bounds));
        } else if p.ipv4.is_match(text) {
            out.push((SensitiveKind::Ipv4, item.bounds));
        }
    }
    out
}

/// Converts detected sensitive regions into editable, undoable blur/pixelate rectangles.
pub fn to_blur_annotations(
    matches: &[(SensitiveKind, RectI32)],
    mode: MosaicMode,
    intensity: f32,
) -> Vec<AnnotationKind> {
    matches
        .iter()
        .map(|(_, rect)| AnnotationKind::Mosaic {
            mode,
            shape: MosaicShape::Rect(rect.inflate(2)),
            intensity,
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn detects_phone_email_ip_and_keys() {
        let b = RectI32::new(10, 20, 100, 20);
        let inputs = vec![
            OcrWordBox {
                text: "13812345678".into(),
                bounds: b,
            },
            OcrWordBox {
                text: "user@example.com".into(),
                bounds: b,
            },
            OcrWordBox {
                text: "192.168.1.42".into(),
                bounds: b,
            },
            OcrWordBox {
                text: "sk-1234567890abcdefghijklmnop".into(),
                bounds: b,
            },
            OcrWordBox {
                text: "hello-world".into(),
                bounds: b,
            },
        ];
        let found = detect_sensitive_boxes(&inputs);
        let kinds: Vec<SensitiveKind> = found.iter().map(|(k, _)| *k).collect();
        assert_eq!(
            kinds,
            vec![
                SensitiveKind::PhoneCn,
                SensitiveKind::Email,
                SensitiveKind::Ipv4,
                SensitiveKind::ApiKey,
            ]
        );
        let anns = to_blur_annotations(&found, MosaicMode::GaussianBlur, 12.0);
        assert_eq!(anns.len(), 4);
    }
}
