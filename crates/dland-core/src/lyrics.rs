//! Multi-source lyrics parsing (LRC, NetEase YRC, AMLL TTML) and MAD-gated
//! cross-source translation alignment ported from Shima's `Lyrics.cs`.

use std::sync::OnceLock;

use regex_lite::Regex;

use crate::config::LyricTranslationMode;

pub const INSTRUMENTAL_NOTICE_ENGLISH: &str = "Instrumental, please enjoy";
pub const TRANSLATION_MATCH_TOLERANCE_MS: i64 = 500;
pub const ALIGNMENT_MIN_ANCHORS: usize = 5;
pub const ALIGNMENT_ANCHOR_WINDOW_MS: f64 = 4_000.0;
pub const ALIGNMENT_MAX_MEDIAN_DELTA_MS: f64 = 3_000.0;
pub const ALIGNMENT_MAX_MAD_MS: f64 = 300.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LyricSourceKind {
    None,
    AmllTtml,
    NetEaseYrc,
    NetEaseLrc,
    Lrclib,
    LrclibWithNetEaseTranslation,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LyricLine {
    pub time_ms: i64,
    pub text: String,
    pub translation: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TranslationAlignmentOutcome {
    NoWork,
    Attached,
    InsufficientAnchors,
    RejectedByGate,
}

struct LyricRegexes {
    leading_tag: Regex,
    inline_time: Regex,
    offset_tag: Regex,
    credit_line: Regex,
    section_tag: Regex,
    yrc_line: Regex,
    yrc_word: Regex,
    instrumental_notice: Regex,
    instrumental_title: Regex,
    ttml_p: Regex,
    ttml_begin: Regex,
}

fn rx() -> &'static LyricRegexes {
    static RX: OnceLock<LyricRegexes> = OnceLock::new();
    RX.get_or_init(|| LyricRegexes {
        leading_tag: Regex::new(r"^\s*\[(\d+):(\d{2})(?:[.:](\d{1,6}))?\]").unwrap(),
        inline_time: Regex::new(r"\[\d+:\d{2}[.:]\d{1,6}\]").unwrap(),
        offset_tag: Regex::new(r"(?i)^\s*\[offset\s*:\s*([+-]?\d+)\s*\]\s*$").unwrap(),
        credit_line: Regex::new(
            r"(?i)^\s*(?:(?:作词|作曲|编曲|制作|统筹|策划|监制|出品|发行|版权|声明|鸣谢|录音|混音|母带|吉他|贝斯|鼓|键盘|弦乐|合声|和声|和音|人声|声乐|词|曲|词曲)|(?:OP|SP|lyricist|lyrics|composer|arranger|producer|mixing|mixed\s*by|mastering|mastered\s*by|recorded\s*by|vocals?|guitars?|bass|drums?|keyboards?)\b)[^:：]{0,8}\s*[:：]",
        )
        .unwrap(),
        section_tag: Regex::new(
            r"(?i)^\s*[\[\(【（]\s*(?:intro|outro|verse|pre[\s\-]?chorus|post[\s\-]?chorus|chorus|bridge|hook|refrain|interlude|instrumental|break|breakdown|solo|drop|coda|rap|spoken|part|主歌|副歌|前奏|间奏|尾奏|桥段|过门)(?:\s*(?:(?:\d+|[ivx]+)(?:\s*[:：\-]\s*[^\]\)】）]{1,24})?|[:：\-]\s*[^\]\)】）]{1,24}))?\s*[\]\)】）]\s*$",
        )
        .unwrap(),
        yrc_line: Regex::new(r"^\[(\d+),(\d+)\](.*)$").unwrap(),
        yrc_word: Regex::new(r"\((\d+),(\d+),\d+\)").unwrap(),
        instrumental_notice: Regex::new(
            r"^\s*(?:此(?:歌曲|曲目)?(?:为|為)?(?:没有|沒有)?(?:填词|填詞)?(?:的)?)?(?:纯音乐|純音樂)(?:[\s,，、·:：—\-]*(?:(?:敬)?(?:请|請)(?:您)?(?:欣赏|欣賞)|(?:无|無)(?:歌词|歌詞)))?[\s。.~～!！]*$",
        )
        .unwrap(),
        instrumental_title: Regex::new(
            r"(?i)(?:[\(\[【（]\s*(?:inst\.?|instrumental|off\s*[-]?\s*vocal|karaoke|bgm|伴奏|纯音乐|純音樂|消音|无人声|無人聲)(?:\s+(?:ver\.?|version|mix|edit))?\s*[\)\]】）]|(?:\s[-—–]\s|\s)(?:instrumental|off\s*[-]?\s*vocal|伴奏|纯音乐|純音樂)\s*$)",
        )
        .unwrap(),
        ttml_p: Regex::new(r"(?s)<p\b([^>]*)>(.*?)</p>").unwrap(),
        ttml_begin: Regex::new(r#"begin\s*=\s*"([^"]+)""#).unwrap(),
    })
}

pub fn is_non_sung_metadata_line(text: &str) -> bool {
    let r = rx();
    r.credit_line.is_match(text) || r.section_tag.is_match(text)
}

pub fn is_instrumental_notice(text: &str) -> bool {
    let trimmed = text.trim();
    !trimmed.is_empty()
        && (rx().instrumental_notice.is_match(trimmed)
            || trimmed.eq_ignore_ascii_case(INSTRUMENTAL_NOTICE_ENGLISH))
}

pub fn has_explicit_instrumental_title(title: &str) -> bool {
    !title.trim().is_empty() && rx().instrumental_title.is_match(title)
}

/// Parses standard LRC lyrics with optional paired translation LRC (`±500ms`, ignoring `"-"`).
pub fn parse_lrc(lrc: &str, translation: Option<&str>) -> Vec<LyricLine> {
    let mut main = parse_lrc_raw(lrc, true);
    if main.is_empty() {
        return main;
    }

    if let Some(tr_raw) = translation {
        let tr_lines = parse_lrc_raw(tr_raw, false);
        if !tr_lines.is_empty() {
            for line in &mut main {
                if !line.text.trim().is_empty() {
                    line.translation = match_translation(&tr_lines, line.time_ms);
                }
            }
        }
    }
    main
}

fn parse_lrc_raw(raw: &str, filter_metadata: bool) -> Vec<LyricLine> {
    let r = rx();
    let mut offset_ms = 0i64;
    let mut out: Vec<LyricLine> = Vec::new();

    for raw_line in raw.lines() {
        let line = raw_line.trim().trim_start_matches('\u{FEFF}');
        if line.is_empty() {
            continue;
        }
        if let Some(cap) = r.offset_tag.captures(line)
            && let Ok(v) = cap[1].parse::<i64>()
        {
            offset_ms = v;
            continue;
        }

        let mut rest = line;
        let mut timestamps = Vec::new();
        while let Some(cap) = r.leading_tag.captures(rest) {
            let mins = cap[1].parse::<i64>().unwrap_or(0);
            let secs = cap[2].parse::<i64>().unwrap_or(0);
            let frac_ms = cap.get(3).map_or(0, |m| parse_frac_ms(m.as_str()));
            let ts = mins
                .saturating_mul(60_000)
                .saturating_add(secs.saturating_mul(1_000))
                .saturating_add(frac_ms);
            timestamps.push(ts);
            let full_len = cap.get(0).map_or(0, |m| m.end());
            rest = &rest[full_len..];
        }

        if timestamps.is_empty() {
            continue;
        }

        let cleaned = r.inline_time.replace_all(rest, "").trim().to_string();
        if filter_metadata && !cleaned.is_empty() && is_non_sung_metadata_line(&cleaned) {
            continue;
        }
        if !filter_metadata && cleaned == "-" {
            // Keep placeholder as empty sentinel so nearby translations cannot bleed over.
            for t in timestamps {
                out.push(LyricLine {
                    time_ms: t.saturating_sub(offset_ms).max(0),
                    text: String::new(),
                    translation: None,
                });
            }
            continue;
        }

        for t in timestamps {
            out.push(LyricLine {
                time_ms: t.saturating_sub(offset_ms).max(0),
                text: cleaned.clone(),
                translation: None,
            });
        }
    }

    out.sort_by_key(|l| l.time_ms);
    out
}

/// Parses NetEase word-by-word YRC lyrics and optionally pairs `ytlrc` / fallback `tlyric`.
pub fn parse_yrc(yrc: &str, ytlrc: Option<&str>, fallback_tlyric: Option<&str>) -> Vec<LyricLine> {
    let r = rx();
    let mut raw_entries: Vec<(i64, i64, String)> = Vec::new();

    for raw_line in yrc.lines() {
        let trimmed = raw_line.trim().trim_start_matches('\u{FEFF}');
        if trimmed.is_empty() || (trimmed.starts_with('{') && trimmed.ends_with('}')) {
            continue;
        }
        let Some(cap) = r.yrc_line.captures(trimmed) else {
            continue;
        };
        let Ok(start_ms) = cap[1].parse::<i64>() else {
            continue;
        };
        let duration_ms = cap[2].parse::<i64>().unwrap_or(0).max(0);
        let body = &cap[3];
        let text = r.yrc_word.replace_all(body, "").trim().to_string();
        if !text.is_empty() && is_non_sung_metadata_line(&text) {
            continue;
        }
        raw_entries.push((start_ms.max(0), duration_ms, text));
    }

    raw_entries.sort_by_key(|(start_ms, _, _)| *start_ms);

    let mut lines: Vec<LyricLine> = Vec::with_capacity(raw_entries.len() + 2);
    for (idx, (start_ms, duration_ms, text)) in raw_entries.iter().enumerate() {
        lines.push(LyricLine {
            time_ms: *start_ms,
            text: text.clone(),
            translation: None,
        });
        if text.is_empty() {
            continue;
        }
        let end_ms = start_ms.saturating_add(*duration_ms);
        if let Some((next_start, _, next_text)) = raw_entries.get(idx + 1) {
            if !next_text.is_empty() && next_start.saturating_sub(end_ms) >= 5_000 {
                let clear_at = end_ms
                    .saturating_add(1_500)
                    .min(next_start.saturating_sub(1));
                if clear_at > *start_ms {
                    lines.push(LyricLine {
                        time_ms: clear_at,
                        text: String::new(),
                        translation: None,
                    });
                }
            }
        } else if *duration_ms > 0 {
            lines.push(LyricLine {
                time_ms: end_ms.saturating_add(1_500),
                text: String::new(),
                translation: None,
            });
        }
    }

    lines.sort_by_key(|l| l.time_ms);

    let tr_source = ytlrc.filter(|s| !s.trim().is_empty()).or(fallback_tlyric);
    if let Some(tr_raw) = tr_source {
        let tr_lines = parse_lrc_raw(tr_raw, false);
        for line in &mut lines {
            if !line.text.is_empty() {
                line.translation = match_translation(&tr_lines, line.time_ms);
            }
        }
    }

    lines
}

/// Lightweight AMLL TTML parser extracting `<p begin="...">` and optional
/// `<span ttm:role="x-translation">` translations without heavy XML dependencies.
pub fn parse_ttml(ttml: &str) -> Vec<LyricLine> {
    let r = rx();
    let mut out = Vec::new();

    for cap in r.ttml_p.captures_iter(ttml) {
        let attrs = &cap[1];
        let inner = &cap[2];
        let Some(begin_cap) = r.ttml_begin.captures(attrs) else {
            continue;
        };
        let Some(time_ms) = parse_ttml_time_ms(&begin_cap[1]) else {
            continue;
        };

        let (main_raw, tr_raw) = extract_ttml_p_text(inner);
        let cleaned = decode_xml_entities(main_raw.trim());
        let translation = tr_raw
            .map(|t| decode_xml_entities(t.trim()))
            .filter(|t| !t.is_empty() && t != "-");
        if !cleaned.is_empty() && is_non_sung_metadata_line(&cleaned) {
            continue;
        }
        out.push(LyricLine {
            time_ms,
            text: cleaned,
            translation,
        });
    }

    out.sort_by_key(|l| l.time_ms);
    out
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SpanRole {
    Main,
    Translation,
    Ignored,
}

fn extract_ttml_p_text(inner: &str) -> (String, Option<String>) {
    let mut main_text = String::new();
    let mut translation = String::new();
    let mut stack: Vec<SpanRole> = Vec::new();
    let mut pos = 0usize;

    while let Some(rel_lt) = inner[pos..].find('<') {
        let lt = pos + rel_lt;
        let text_chunk = &inner[pos..lt];
        match current_span_role(&stack) {
            SpanRole::Main => main_text.push_str(text_chunk),
            SpanRole::Translation => translation.push_str(text_chunk),
            SpanRole::Ignored => {}
        }

        let Some(rel_gt) = inner[lt..].find('>') else {
            pos = inner.len();
            break;
        };
        let gt = lt + rel_gt;
        let tag_content = inner[lt + 1..gt].trim();
        let lower = tag_content.to_ascii_lowercase();
        if lower.starts_with("/span") {
            let _ = stack.pop();
        } else if lower.starts_with("span")
            && lower
                .as_bytes()
                .get(4)
                .is_none_or(|b| b.is_ascii_whitespace() || *b == b'/')
            && !tag_content.ends_with('/')
        {
            let parent = current_span_role(&stack);
            let role = if parent == SpanRole::Ignored {
                SpanRole::Ignored
            } else if parent == SpanRole::Translation || lower.contains("x-translation") {
                SpanRole::Translation
            } else if lower.contains("x-roman") || lower.contains("x-bg") {
                SpanRole::Ignored
            } else {
                SpanRole::Main
            };
            stack.push(role);
        }
        pos = gt + 1;
    }

    if pos < inner.len() {
        let tail = &inner[pos..];
        match current_span_role(&stack) {
            SpanRole::Main => main_text.push_str(tail),
            SpanRole::Translation => translation.push_str(tail),
            SpanRole::Ignored => {}
        }
    }

    let tr_opt = if translation.trim().is_empty() {
        None
    } else {
        Some(translation)
    };
    (main_text, tr_opt)
}

fn current_span_role(stack: &[SpanRole]) -> SpanRole {
    stack.last().copied().unwrap_or(SpanRole::Main)
}

pub fn parse_ttml_time_ms(raw: &str) -> Option<i64> {
    let s = raw.trim();
    if let Some(ms) = s.strip_suffix("ms") {
        let val = ms.parse::<f64>().ok()?;
        if !val.is_finite() {
            return None;
        }
        return Some(val.round() as i64);
    }
    if let Some(sec) = s.strip_suffix('s') {
        let val = sec.parse::<f64>().ok()?;
        if !val.is_finite() {
            return None;
        }
        return Some((val * 1000.0).round() as i64);
    }
    let parts: Vec<&str> = s.split(':').collect();
    match parts.as_slice() {
        [mm, ss] => {
            let m = mm.parse::<i64>().ok()?;
            let s_ms = parse_sec_and_frac_ms(ss)?;
            Some(m.saturating_mul(60_000).saturating_add(s_ms))
        }
        [hh, mm, ss] => {
            let h = hh.parse::<i64>().ok()?;
            let m = mm.parse::<i64>().ok()?;
            let s_ms = parse_sec_and_frac_ms(ss)?;
            Some(
                h.saturating_mul(3_600_000)
                    .saturating_add(m.saturating_mul(60_000))
                    .saturating_add(s_ms),
            )
        }
        _ => None,
    }
}

/// Cross-source translation enrichment gated by anchor count, median delta, and MAD.
/// Never alters `primary_lines` timestamps.
pub fn attach_aligned_translations(
    primary_lines: &[LyricLine],
    reference_lines: &[LyricLine],
) -> (Vec<LyricLine>, TranslationAlignmentOutcome) {
    if primary_lines.is_empty() || reference_lines.is_empty() {
        return (primary_lines.to_vec(), TranslationAlignmentOutcome::NoWork);
    }

    let mut ref_anchors: Vec<(i64, String)> = Vec::new();
    let mut ref_entries: Vec<LyricLine> = Vec::new();
    let mut has_any_tr = false;

    for r in reference_lines {
        let has_text = !r.text.trim().is_empty();
        let tr = r.translation.as_deref().unwrap_or("").trim();
        let tr = if tr == "-" { "" } else { tr };
        if !tr.is_empty() {
            has_any_tr = true;
            ref_entries.push(LyricLine {
                time_ms: r.time_ms,
                text: tr.to_string(),
                translation: None,
            });
        } else if has_text {
            ref_entries.push(LyricLine {
                time_ms: r.time_ms,
                text: String::new(),
                translation: None,
            });
        }

        if has_text && !tr.is_empty() {
            let norm = normalize_text(&r.text);
            if !norm.is_empty() {
                ref_anchors.push((r.time_ms, norm));
            }
        }
    }

    if !has_any_tr {
        return (primary_lines.to_vec(), TranslationAlignmentOutcome::NoWork);
    }
    if ref_anchors.len() < ALIGNMENT_MIN_ANCHORS {
        return (
            primary_lines.to_vec(),
            TranslationAlignmentOutcome::InsufficientAnchors,
        );
    }

    let mut used = vec![false; ref_anchors.len()];
    let mut deltas: Vec<f64> = Vec::new();

    for p in primary_lines {
        if p.text.trim().is_empty() {
            continue;
        }
        let norm_p = normalize_text(&p.text);
        if norm_p.is_empty() {
            continue;
        }

        let mut best_idx: Option<usize> = None;
        let mut best_abs = f64::INFINITY;
        let mut best_delta = 0.0;

        for (j, (ref_t, ref_norm)) in ref_anchors.iter().enumerate() {
            if used[j] {
                continue;
            }
            let delta = (p.time_ms - *ref_t) as f64;
            let abs_d = delta.abs();
            if abs_d <= ALIGNMENT_ANCHOR_WINDOW_MS && abs_d < best_abs && norm_p == *ref_norm {
                best_abs = abs_d;
                best_delta = delta;
                best_idx = Some(j);
            }
        }

        if let Some(idx) = best_idx {
            used[idx] = true;
            deltas.push(best_delta);
        }
    }

    if deltas.len() < ALIGNMENT_MIN_ANCHORS {
        return (
            primary_lines.to_vec(),
            TranslationAlignmentOutcome::InsufficientAnchors,
        );
    }

    let median_delta = compute_median(&mut deltas);
    if median_delta.abs() > ALIGNMENT_MAX_MEDIAN_DELTA_MS {
        return (
            primary_lines.to_vec(),
            TranslationAlignmentOutcome::RejectedByGate,
        );
    }

    let mut devs: Vec<f64> = deltas.iter().map(|d| (d - median_delta).abs()).collect();
    let mad = compute_median(&mut devs);
    if mad > ALIGNMENT_MAX_MAD_MS {
        return (
            primary_lines.to_vec(),
            TranslationAlignmentOutcome::RejectedByGate,
        );
    }

    let shift_ms = median_delta.round() as i64;
    let mut shifted: Vec<LyricLine> = ref_entries
        .into_iter()
        .map(|mut e| {
            e.time_ms += shift_ms;
            e
        })
        .collect();
    shifted.sort_by_key(|l| l.time_ms);

    let mut result = primary_lines.to_vec();
    let mut attached = 0usize;
    for line in &mut result {
        if !line.text.trim().is_empty()
            && line.translation.as_deref().unwrap_or("").trim().is_empty()
            && let Some(matched) = match_translation(&shifted, line.time_ms)
        {
            line.translation = Some(matched);
            attached += 1;
        }
    }

    if attached == 0 {
        (primary_lines.to_vec(), TranslationAlignmentOutcome::NoWork)
    } else {
        (result, TranslationAlignmentOutcome::Attached)
    }
}

/// Binary-searches the active lyric line at `position_ms`.
pub fn line_at(lines: &[LyricLine], position_ms: i64) -> Option<&LyricLine> {
    if lines.is_empty() || position_ms < lines[0].time_ms {
        return None;
    }
    let mut lo = 0usize;
    let mut hi = lines.len() - 1;
    while lo < hi {
        let mid = (lo + hi).div_ceil(2);
        if lines[mid].time_ms <= position_ms {
            lo = mid;
        } else {
            hi = mid - 1;
        }
    }
    Some(&lines[lo])
}

/// Expands a lyric line into `(main, sub)` according to `LyricTranslationMode`.
pub fn present(
    line: Option<&LyricLine>,
    mode: LyricTranslationMode,
) -> (Option<&str>, Option<&str>) {
    let Some(hit) = line else {
        return (None, None);
    };
    if hit.text.trim().is_empty() {
        return (None, None);
    }
    if is_instrumental_notice(&hit.text) {
        return (Some(INSTRUMENTAL_NOTICE_ENGLISH), None);
    }
    let tr = hit.translation.as_deref().filter(|s| !s.trim().is_empty());
    match mode {
        LyricTranslationMode::OriginalOnly => (Some(hit.text.as_str()), None),
        LyricTranslationMode::TranslationOnly => (Some(tr.unwrap_or(hit.text.as_str())), None),
        LyricTranslationMode::Both => (Some(hit.text.as_str()), tr),
    }
}

fn match_translation(refs: &[LyricLine], target_ms: i64) -> Option<String> {
    let mut best: Option<(i64, &str)> = None;
    for r in refs {
        let delta = (r.time_ms - target_ms).abs();
        if delta > TRANSLATION_MATCH_TOLERANCE_MS {
            continue;
        }
        if best.is_none_or(|(d, _)| delta < d) {
            best = Some((delta, r.text.as_str()));
        }
    }
    match best {
        Some((_, text)) if !text.trim().is_empty() => Some(text.to_string()),
        _ => None,
    }
}

fn parse_frac_ms(frac: &str) -> i64 {
    let mut digits = frac.bytes().take(3).collect::<Vec<u8>>();
    while digits.len() < 3 {
        digits.push(b'0');
    }
    std::str::from_utf8(&digits)
        .ok()
        .and_then(|s| s.parse::<i64>().ok())
        .unwrap_or(0)
}

fn parse_sec_and_frac_ms(s: &str) -> Option<i64> {
    if let Some((sec, frac)) = s.split_once('.') {
        Some(sec.parse::<i64>().ok()? * 1000 + parse_frac_ms(frac))
    } else {
        Some(s.parse::<i64>().ok()? * 1000)
    }
}

fn decode_xml_entities(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut rest = s;
    while let Some(amp) = rest.find('&') {
        out.push_str(&rest[..amp]);
        let after = &rest[amp + 1..];
        let Some(semi) = after.find(';') else {
            out.push_str(&rest[amp..]);
            return out;
        };
        let entity = &after[..semi];
        let decoded = match entity {
            "lt" => Some('<'),
            "gt" => Some('>'),
            "quot" => Some('"'),
            "apos" => Some('\''),
            "amp" => Some('&'),
            _ if entity.starts_with("#x") || entity.starts_with("#X") => {
                u32::from_str_radix(&entity[2..], 16)
                    .ok()
                    .and_then(char::from_u32)
            }
            _ if entity.starts_with('#') => {
                entity[1..].parse::<u32>().ok().and_then(char::from_u32)
            }
            _ => None,
        };
        if let Some(ch) = decoded {
            out.push(ch);
            rest = &after[semi + 1..];
        } else {
            out.push('&');
            rest = after;
        }
    }
    out.push_str(rest);
    out
}

fn normalize_text(value: &str) -> String {
    value
        .chars()
        .filter(|c| c.is_alphanumeric())
        .flat_map(|c| c.to_lowercase())
        .collect()
}

fn compute_median(values: &mut [f64]) -> f64 {
    values.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    let n = values.len();
    if n == 0 {
        0.0
    } else if n % 2 == 1 {
        values[n / 2]
    } else {
        (values[n / 2 - 1] + values[n / 2]) * 0.5
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_lrc_with_credits_and_translation_tolerance() {
        let lrc =
            "[00:01.00]作词: 测试\n[00:02.00][Verse 1]\n[00:05.00]Hello world\n[00:10.00]Oh oh";
        let tr = "[00:05.20]你好世界\n[00:10.00]-\n";
        let lines = parse_lrc(lrc, Some(tr));
        assert_eq!(lines.len(), 2);
        assert_eq!(lines[0].text, "Hello world");
        assert_eq!(lines[0].translation.as_deref(), Some("你好世界"));
        assert_eq!(lines[1].translation, None);

        let hit = line_at(&lines, 7500);
        assert_eq!(
            present(hit, LyricTranslationMode::Both),
            (Some("Hello world"), Some("你好世界"))
        );
        assert_eq!(
            present(
                line_at(&lines, 11000),
                LyricTranslationMode::TranslationOnly
            ),
            (Some("Oh oh"), None)
        );
    }

    #[test]
    fn parses_yrc_and_ttml() {
        let yrc = "[1200,800](1200,400,0)Hel(1600,400,0)lo\n";
        let parsed = parse_yrc(yrc, None, None);
        assert_eq!(parsed[0].time_ms, 1200);
        assert_eq!(parsed[0].text, "Hello");

        let ttml = r#"<p begin="00:04.250"><span>Good</span> <span>morning</span><span ttm:role="x-translation">早上好</span></p>"#;
        let ttml_lines = parse_ttml(ttml);
        assert_eq!(ttml_lines.len(), 1);
        assert_eq!(ttml_lines[0].time_ms, 4250);
        assert_eq!(ttml_lines[0].text, "Good morning");
        assert_eq!(ttml_lines[0].translation.as_deref(), Some("早上好"));
    }

    #[test]
    fn mad_alignment_accepts_consistent_shift_and_rejects_jitter() {
        let primary: Vec<LyricLine> = (0..6)
            .map(|i| LyricLine {
                time_ms: (i + 1) * 5_000,
                text: format!("Line {i}"),
                translation: None,
            })
            .collect();
        let good_ref: Vec<LyricLine> = (0..6)
            .map(|i| LyricLine {
                time_ms: (i + 1) * 5_000 + 800,
                text: format!("Line {i}"),
                translation: Some(format!("译文 {i}")),
            })
            .collect();
        let (aligned, outcome) = attach_aligned_translations(&primary, &good_ref);
        assert_eq!(outcome, TranslationAlignmentOutcome::Attached);
        assert_eq!(aligned[0].translation.as_deref(), Some("译文 0"));
        assert_eq!(aligned[0].time_ms, 5_000);

        let jitter_ref: Vec<LyricLine> = (0..6)
            .map(|i| LyricLine {
                time_ms: (i + 1) * 5_000 + if i % 2 == 0 { -900 } else { 900 },
                text: format!("Line {i}"),
                translation: Some(format!("错位 {i}")),
            })
            .collect();
        let (_, rejected) = attach_aligned_translations(&primary, &jitter_ref);
        assert_eq!(rejected, TranslationAlignmentOutcome::RejectedByGate);
    }

    #[test]
    fn detects_instrumental_notices_and_titles() {
        assert!(is_instrumental_notice("纯音乐，请欣赏"));
        assert!(has_explicit_instrumental_title("Song (Instrumental)"));
        assert!(!has_explicit_instrumental_title("Instinct"));
    }

    #[test]
    fn handles_nested_ttml_entities_ms_and_yrc_interlude() {
        assert_eq!(parse_ttml_time_ms("1500ms"), Some(1500));
        assert_eq!(
            decode_xml_entities("&amp;lt; &#x4F60;&#22909;"),
            "&lt; 你好"
        );

        let ttml = r#"<p begin="1500ms"><span ttm:role="x-bg"><span>ignore</span></span><span><span>Hello</span> &amp;lt;world&amp;gt;</span><span ttm:role="x-translation"><span>你好</span> 世界</span></p>"#;
        let parsed = parse_ttml(ttml);
        assert_eq!(parsed.len(), 1);
        assert_eq!(parsed[0].time_ms, 1500);
        assert_eq!(parsed[0].text, "Hello &lt;world&gt;");
        assert_eq!(parsed[0].translation.as_deref(), Some("你好 世界"));

        let yrc = "[1000,1000](1000,1000,0)A\n[10000,1000](10000,1000,0)B\n";
        let ylines = parse_yrc(yrc, None, None);
        assert_eq!(ylines.len(), 4);
        assert_eq!(ylines[1].time_ms, 3500);
        assert!(ylines[1].text.is_empty());
        assert_eq!(ylines[3].time_ms, 12500);
        assert!(ylines[3].text.is_empty());
    }

    #[test]
    fn parses_lrc_positive_and_negative_offset_tags() {
        let positive = "[offset:500]\n[00:00.20]Clamped\n[00:05.00]Shifted earlier\n";
        let pos_lines = parse_lrc(positive, None);
        assert_eq!(pos_lines.len(), 2);
        assert_eq!(pos_lines[0].time_ms, 0);
        assert_eq!(pos_lines[0].text, "Clamped");
        assert_eq!(pos_lines[1].time_ms, 4_500);
        assert_eq!(pos_lines[1].text, "Shifted earlier");

        let negative = "[OFFSET: -500 ]\n[00:05.00]Shifted later\n";
        let neg_lines = parse_lrc(negative, None);
        assert_eq!(neg_lines.len(), 1);
        assert_eq!(neg_lines[0].time_ms, 5_500);
        assert_eq!(neg_lines[0].text, "Shifted later");

        let explicit_plus = "[offset:+250]\n[00:01.00]Plus sign\n";
        let plus_lines = parse_lrc(explicit_plus, None);
        assert_eq!(plus_lines.len(), 1);
        assert_eq!(plus_lines[0].time_ms, 750);
    }

    #[test]
    fn parse_yrc_prefers_ytlrc_falls_back_to_tlyric_and_skips_empty_interludes() {
        // Explicit empty interlude at 4000ms and synthesized interlude clearing line at 12500ms.
        let yrc = concat!(
            "[1000,1000](1000,500,0)Hel(1500,500,0)lo\n",
            "[4000,500]\n",
            "[10000,1000](10000,1000,0)World\n",
        );
        let ytlrc = "[00:01.00]YTLRC 你好\n[00:04.00]不应匹配空行\n[00:10.00]YTLRC 世界\n[00:12.50]不应匹配尾空行\n";
        let tlyric = "[00:01.00]TLYRIC 你好\n[00:10.00]TLYRIC 世界\n";

        let with_ytlrc = parse_yrc(yrc, Some(ytlrc), Some(tlyric));
        assert_eq!(with_ytlrc.len(), 4);
        assert_eq!(with_ytlrc[0].text, "Hello");
        assert_eq!(with_ytlrc[0].translation.as_deref(), Some("YTLRC 你好"));
        // Explicit empty line at 4000ms must not receive translation.
        assert!(with_ytlrc[1].text.is_empty());
        assert_eq!(with_ytlrc[1].translation, None);
        assert_eq!(with_ytlrc[2].text, "World");
        assert_eq!(with_ytlrc[2].translation.as_deref(), Some("YTLRC 世界"));
        // Synthesized trailing clear line at 12500ms must not receive translation.
        assert!(with_ytlrc[3].text.is_empty());
        assert_eq!(with_ytlrc[3].translation, None);

        // Blank ytlrc falls back to tlyric.
        let with_fallback = parse_yrc(yrc, Some("   \n  "), Some(tlyric));
        assert_eq!(with_fallback[0].translation.as_deref(), Some("TLYRIC 你好"));
        assert_eq!(with_fallback[1].translation, None);
        assert_eq!(with_fallback[2].translation.as_deref(), Some("TLYRIC 世界"));
        assert_eq!(with_fallback[3].translation, None);
    }

    #[test]
    fn parse_ttml_time_ms_covers_seconds_hms_non_finite_and_invalid() {
        // s-suffix formats
        assert_eq!(parse_ttml_time_ms("12.5s"), Some(12_500));
        assert_eq!(parse_ttml_time_ms("0.25s"), Some(250));
        assert_eq!(parse_ttml_time_ms("3s"), Some(3_000));

        // HH:MM:SS and MM:SS formats
        assert_eq!(parse_ttml_time_ms("01:02:03.450"), Some(3_723_450));
        assert_eq!(parse_ttml_time_ms("01:02:03"), Some(3_723_000));
        assert_eq!(parse_ttml_time_ms("02:05"), Some(125_000));

        // Non-finite values
        assert_eq!(parse_ttml_time_ms("NaNs"), None);
        assert_eq!(parse_ttml_time_ms("infs"), None);
        assert_eq!(parse_ttml_time_ms("-infs"), None);
        assert_eq!(parse_ttml_time_ms("NaNms"), None);
        assert_eq!(parse_ttml_time_ms("infms"), None);

        // Invalid strings
        assert_eq!(parse_ttml_time_ms(""), None);
        assert_eq!(parse_ttml_time_ms("abc"), None);
        assert_eq!(parse_ttml_time_ms("1:2:3:4"), None);
        assert_eq!(parse_ttml_time_ms("12"), None);
        assert_eq!(parse_ttml_time_ms("xx:yy"), None);
        assert_eq!(parse_ttml_time_ms("01:xx:00"), None);
    }

    #[test]
    fn attach_aligned_translations_covers_no_work_insufficient_anchors_and_median_gate() {
        let make_lines = |count: usize, offset_ms: i64, with_tr: bool| -> Vec<LyricLine> {
            (0..count)
                .map(|i| LyricLine {
                    time_ms: (i as i64 + 1) * 5_000 + offset_ms,
                    text: format!("Line {i}"),
                    translation: with_tr.then(|| format!("译文 {i}")),
                })
                .collect()
        };

        let primary = make_lines(6, 0, false);

        // NoWork: empty primary or empty reference.
        let (_, outcome) = attach_aligned_translations(&[], &primary);
        assert_eq!(outcome, TranslationAlignmentOutcome::NoWork);
        let (_, outcome) = attach_aligned_translations(&primary, &[]);
        assert_eq!(outcome, TranslationAlignmentOutcome::NoWork);

        // NoWork: reference has no usable translations (None / empty / "-").
        let ref_no_tr: Vec<LyricLine> = (0..6)
            .map(|i| LyricLine {
                time_ms: (i as i64 + 1) * 5_000,
                text: format!("Line {i}"),
                translation: match i % 3 {
                    0 => None,
                    1 => Some(String::new()),
                    _ => Some("-".into()),
                },
            })
            .collect();
        let (_, outcome) = attach_aligned_translations(&primary, &ref_no_tr);
        assert_eq!(outcome, TranslationAlignmentOutcome::NoWork);

        // NoWork: all primary lines already have translations (attached == 0).
        let already_translated = make_lines(6, 0, true);
        let ref_matching = make_lines(6, 200, true);
        let (_, outcome) = attach_aligned_translations(&already_translated, &ref_matching);
        assert_eq!(outcome, TranslationAlignmentOutcome::NoWork);

        // InsufficientAnchors: fewer than ALIGNMENT_MIN_ANCHORS (5) reference anchors.
        let few_refs = make_lines(4, 0, true);
        let (_, outcome) = attach_aligned_translations(&primary, &few_refs);
        assert_eq!(outcome, TranslationAlignmentOutcome::InsufficientAnchors);

        // InsufficientAnchors: >= 5 reference anchors, but none match primary text.
        let mismatched_refs: Vec<LyricLine> = (0..6)
            .map(|i| LyricLine {
                time_ms: (i as i64 + 1) * 5_000,
                text: format!("Other {i}"),
                translation: Some(format!("译文 {i}")),
            })
            .collect();
        let (_, outcome) = attach_aligned_translations(&primary, &mismatched_refs);
        assert_eq!(outcome, TranslationAlignmentOutcome::InsufficientAnchors);

        // RejectedByGate via median-delta gate: consistent 3500ms shift is within
        // ALIGNMENT_ANCHOR_WINDOW_MS (4000ms) with MAD=0, but exceeds ALIGNMENT_MAX_MEDIAN_DELTA_MS (3000ms).
        let large_shift_ref = make_lines(6, 3_500, true);
        let (out, outcome) = attach_aligned_translations(&primary, &large_shift_ref);
        assert_eq!(outcome, TranslationAlignmentOutcome::RejectedByGate);
        assert!(out.iter().all(|l| l.translation.is_none()));
    }

    #[test]
    fn decode_xml_entities_covers_named_unterminated_and_unknown_entities() {
        assert_eq!(
            decode_xml_entities("&lt;tag attr=&quot;val&quot;&gt;it&apos;s &amp; ok&lt;/tag&gt;"),
            "<tag attr=\"val\">it's & ok</tag>"
        );
        assert_eq!(decode_xml_entities("&#65;&#x42;&#X43;"), "ABC");
        assert_eq!(decode_xml_entities("rock & roll"), "rock & roll");
        assert_eq!(decode_xml_entities("trailing &"), "trailing &");
        assert_eq!(
            decode_xml_entities("&unknown; &#; &#xZZ; &#x110000;"),
            "&unknown; &#; &#xZZ; &#x110000;"
        );
        // Unmatched '&' before a valid entity preserves the first '&' and still decodes the second.
        assert_eq!(decode_xml_entities("&bad&lt;"), "&bad<");
    }
}
