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
        phone_cn: Regex::new(
            r"(?:^|\D)((?:\+?86[\s\-]?)?1[3-9]\d[\s\-]?\d{4}[\s\-]?\d{4})(?:$|\D)",
        )
        .unwrap(),
        email: Regex::new(r"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}").unwrap(),
        ipv4: Regex::new(
            r"(?:^|[^0-9.])((?:25[0-5]|2[0-4]\d|1?\d?\d)(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3})(?:$|[^0-9.])",
        )
        .unwrap(),
        api_key: Regex::new(
            r"\b(?:sk-[A-Za-z0-9_\-]{16,}|gh[pos]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[baprs]-[A-Za-z0-9\-]{10,}|AIza[0-9A-Za-z_\-]{20,}|AKIA[0-9A-Z]{16})\b",
        )
        .unwrap(),
    })
}

/// Scans OCR word boxes locally for phone numbers, emails, IPv4 addresses, and API keys.
///
/// Checks individual word boxes first, then groups horizontally adjacent same-line boxes
/// (up to 4 tokens) so WinRT OCR's space-split sequences such as `+86 138 1234 5678` are
/// reliably matched and merged into a single bounding rectangle.
pub fn detect_sensitive_boxes(boxes: &[OcrWordBox]) -> Vec<(SensitiveKind, RectI32)> {
    let p = patterns();
    let mut out = Vec::new();
    let mut matched = vec![false; boxes.len()];

    for (idx, item) in boxes.iter().enumerate() {
        let text = item.text.trim();
        if text.is_empty() {
            continue;
        }
        if let Some(kind) = classify_text(p, text) {
            out.push((kind, item.bounds));
            matched[idx] = true;
        }
    }

    // Group adjacent same-line unmatched words (e.g. "+86", "138", "1234", "5678").
    // Track exact byte spans per token so unrelated leading ("Tel:") or trailing ("Contact")
    // words are never swallowed into the union blur box.
    let mut i = 0usize;
    while i < boxes.len() {
        if matched[i] || boxes[i].text.trim().is_empty() {
            i += 1;
            continue;
        }
        let mut found_span: Option<(usize, SensitiveKind, RectI32)> = None;
        let max_end = (i + 4).min(boxes.len());
        let first_text = boxes[i].text.trim();
        let mut combined = first_text.to_string();
        let mut token_ranges: Vec<(usize, usize)> = vec![(0, first_text.len())];
        let mut union_rect = boxes[i].bounds;
        let mut prev_rect = boxes[i].bounds;

        for j in (i + 1)..max_end {
            if matched[j] {
                break;
            }
            let cur_text = boxes[j].text.trim();
            if cur_text.is_empty() || !same_line_adjacent(prev_rect, boxes[j].bounds) {
                break;
            }
            combined.push(' ');
            let tok_start = combined.len();
            combined.push_str(cur_text);
            let tok_end = combined.len();
            token_ranges.push((tok_start, tok_end));
            union_rect = rect_union(union_rect, boxes[j].bounds);
            prev_rect = boxes[j].bounds;

            if let Some((kind, match_start, match_end)) = classify_match(p, &combined) {
                let first_end = token_ranges[0].1;
                let last_start = token_ranges.last().unwrap().0;
                // Only accept this span if the matched sensitive substring begins inside token `i`
                // and extends into token `j` (excluding unrelated leading/trailing words).
                if match_start < first_end && match_end > last_start {
                    found_span = Some((j, kind, union_rect));
                }
            }
        }

        if let Some((end_idx, kind, rect)) = found_span {
            for flag in &mut matched[i..=end_idx] {
                *flag = true;
            }
            out.push((kind, rect));
            i = end_idx + 1;
        } else {
            i += 1;
        }
    }

    out
}

fn classify_text(p: &Patterns, text: &str) -> Option<SensitiveKind> {
    classify_match(p, text).map(|(k, _, _)| k)
}

/// Returns `(kind, start_byte, end_byte)` of the sensitive payload itself (excluding
/// non-digit boundary characters around `phone_cn` and `ipv4`).
fn classify_match(p: &Patterns, text: &str) -> Option<(SensitiveKind, usize, usize)> {
    if let Some(m) = p.api_key.find(text) {
        Some((SensitiveKind::ApiKey, m.start(), m.end()))
    } else if let Some(m) = p.email.find(text) {
        Some((SensitiveKind::Email, m.start(), m.end()))
    } else if let Some(caps) = p.phone_cn.captures(text)
        && let Some(m) = caps.get(1)
    {
        Some((SensitiveKind::PhoneCn, m.start(), m.end()))
    } else if let Some(caps) = p.ipv4.captures(text)
        && let Some(m) = caps.get(1)
    {
        Some((SensitiveKind::Ipv4, m.start(), m.end()))
    } else {
        None
    }
}

fn same_line_adjacent(a: RectI32, b: RectI32) -> bool {
    let min_h = a.height.min(b.height).max(1);
    let max_h = a.height.max(b.height).max(1);
    let overlap_y = a.bottom().min(b.bottom()) - a.y.max(b.y);
    if overlap_y * 2 < min_h {
        return false;
    }
    let gap_x = b.x - a.right();
    gap_x >= -min_h / 2 && gap_x <= max_h * 3
}

fn rect_union(a: RectI32, b: RectI32) -> RectI32 {
    let x0 = a.x.min(b.x);
    let y0 = a.y.min(b.y);
    let x1 = a.right().max(b.right());
    let y1 = a.bottom().max(b.bottom());
    RectI32::new(x0, y0, (x1 - x0).max(0), (y1 - y0).max(0))
}

/// Converts detected sensitive regions into editable, undoable blur/pixelate rectangles.
pub fn to_blur_annotations(
    matches: &[(SensitiveKind, RectI32)],
    mode: MosaicMode,
    intensity: f32,
) -> Vec<AnnotationKind> {
    matches
        .iter()
        .map(|(_, rect)| {
            let inf = rect.inflate(2);
            let clamped = if inf.x < 0 || inf.y < 0 {
                let x = inf.x.max(0);
                let y = inf.y.max(0);
                RectI32::new(
                    x,
                    y,
                    inf.right().saturating_sub(x).max(0),
                    inf.bottom().saturating_sub(y).max(0),
                )
            } else {
                inf
            };
            AnnotationKind::Mosaic {
                mode,
                shape: MosaicShape::Rect(clamped),
                intensity,
            }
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

        let edge = RectI32::new(0, 1, 10, 10);
        let extra = vec![
            OcrWordBox {
                text: "+86 138-1234-5678".into(),
                bounds: edge,
            },
            OcrWordBox {
                text: "github_pat_1234567890abcdefghijklm".into(),
                bounds: edge,
            },
            OcrWordBox {
                text: "ghs_1234567890abcdefghijklm".into(),
                bounds: edge,
            },
            OcrWordBox {
                text: "xoxb-1234567890-abcdef".into(),
                bounds: edge,
            },
        ];
        let extra_found = detect_sensitive_boxes(&extra);
        assert_eq!(extra_found.len(), 4);
        let extra_anns = to_blur_annotations(&extra_found, MosaicMode::Pixelate, 8.0);
        if let AnnotationKind::Mosaic {
            shape: MosaicShape::Rect(r),
            ..
        } = &extra_anns[0]
        {
            assert_eq!(r.x, 0);
            assert_eq!(r.y, 0);
            assert_eq!(r.width, 12);
            assert_eq!(r.height, 13);
        } else {
            panic!("expected mosaic rect");
        }
    }

    #[test]
    fn detects_space_split_winrt_ocr_phone_number_across_adjacent_words() {
        let words = vec![
            OcrWordBox {
                text: "Tel:".into(),
                bounds: RectI32::new(10, 40, 28, 18),
            },
            OcrWordBox {
                text: "+86".into(),
                bounds: RectI32::new(44, 40, 26, 18),
            },
            OcrWordBox {
                text: "138".into(),
                bounds: RectI32::new(76, 40, 28, 18),
            },
            OcrWordBox {
                text: "1234".into(),
                bounds: RectI32::new(110, 40, 36, 18),
            },
            OcrWordBox {
                text: "5678".into(),
                bounds: RectI32::new(152, 40, 36, 18),
            },
        ];
        let found = detect_sensitive_boxes(&words);
        assert_eq!(found.len(), 1);
        assert_eq!(found[0].0, SensitiveKind::PhoneCn);
        assert_eq!(found[0].1, RectI32::new(44, 40, 144, 18));

        // 3-token mobile surrounded by unrelated leading ("Tel:") and trailing ("Contact") words,
        // followed by a second phone on the same line: neither unrelated word may be swallowed.
        let bounded = vec![
            OcrWordBox {
                text: "Tel:".into(),
                bounds: RectI32::new(10, 80, 28, 18),
            },
            OcrWordBox {
                text: "138".into(),
                bounds: RectI32::new(44, 80, 28, 18),
            },
            OcrWordBox {
                text: "1234".into(),
                bounds: RectI32::new(78, 80, 36, 18),
            },
            OcrWordBox {
                text: "5678".into(),
                bounds: RectI32::new(120, 80, 36, 18),
            },
            OcrWordBox {
                text: "Contact".into(),
                bounds: RectI32::new(162, 80, 50, 18),
            },
            OcrWordBox {
                text: "+86".into(),
                bounds: RectI32::new(220, 80, 26, 18),
            },
            OcrWordBox {
                text: "139".into(),
                bounds: RectI32::new(252, 80, 28, 18),
            },
            OcrWordBox {
                text: "8765".into(),
                bounds: RectI32::new(286, 80, 36, 18),
            },
            OcrWordBox {
                text: "4321".into(),
                bounds: RectI32::new(328, 80, 36, 18),
            },
        ];
        let found2 = detect_sensitive_boxes(&bounded);
        assert_eq!(found2.len(), 2);
        assert_eq!(
            found2[0],
            (SensitiveKind::PhoneCn, RectI32::new(44, 80, 112, 18))
        );
        assert_eq!(
            found2[1],
            (SensitiveKind::PhoneCn, RectI32::new(220, 80, 144, 18))
        );
    }
}
