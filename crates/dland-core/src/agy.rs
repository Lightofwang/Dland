//! Antigravity (AGY) quota, context-window occupancy, and task-checklist models
//! ported from Shima's `AgyQuotaModels.cs`.
//!
//! Privacy invariant: models only hold opaque hashed account keys, short aliases,
//! numeric counters, and pool labels—never email addresses, prompts, or file paths.

use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum AgyQuotaTone {
    #[default]
    Unknown,
    Ok,
    Warning,
    Critical,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum AgyContextTone {
    #[default]
    Unknown,
    Normal,
    Warning,
    Critical,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum AgyContextCategoryKind {
    ChatMessages,
    SystemPrompt,
    Tools,
    McpTools,
    Skills,
    Rules,
    Subagents,
    Plugins,
    OtherInstructions,
    Other,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AgyContextCategorySlice {
    pub kind: AgyContextCategoryKind,
    pub is_instructions_and_tools: bool,
    pub tokens: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AgyContextWindowSnapshot {
    pub used_tokens: i64,
    pub max_context_tokens: i64,
    pub categories: Vec<AgyContextCategorySlice>,
    pub sampled_at_ms: i64,
    pub tokens_per_minute: Option<f64>,
    pub estimated_time_to_full_secs: Option<u64>,
    pub last_compacted_saved_tokens: Option<i64>,
}

impl AgyContextWindowSnapshot {
    pub fn is_valid(&self) -> bool {
        self.max_context_tokens > 0 && self.used_tokens >= 0
    }

    pub fn usage_fraction(&self) -> f64 {
        if self.is_valid() {
            self.used_tokens as f64 / self.max_context_tokens as f64
        } else {
            0.0
        }
    }

    pub fn is_overflow(&self) -> bool {
        self.is_valid() && self.used_tokens > self.max_context_tokens
    }

    pub fn tone(&self) -> AgyContextTone {
        if self.is_valid() {
            classify_context_tone(Some(self.usage_fraction()))
        } else {
            AgyContextTone::Unknown
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct AgyTaskChecklistProgress {
    pub done: i32,
    pub in_progress: i32,
    pub pending: i32,
    pub skipped: i32,
    pub failed: i32,
    pub total: i32,
    pub source_step_idx: i32,
}

impl AgyTaskChecklistProgress {
    pub fn has_valid_progress(&self) -> bool {
        self.total > 0 && self.done >= 0 && self.done <= self.total
    }

    /// Strict percentage returning `100` only when every item is actually done.
    pub fn strict_percent(&self) -> i32 {
        if !self.has_valid_progress() || self.done <= 0 {
            return 0;
        }
        if self.done >= self.total {
            return 100;
        }
        let pct = ((self.done as f64 / self.total as f64) * 100.0).round() as i32;
        pct.clamp(1, 99)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum AgyMilestoneKind {
    QuotaDrop10,
    AltFiveHourReady,
    ContextWarning80,
    ContextCritical92,
    ContextOverflow,
    ContextCompacted,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AgyPoolWindow {
    pub bucket_id: String,
    pub window_kind: String,
    pub raw_fraction: f64,
    pub effective_fraction: f64,
    pub reset_time_ms: Option<i64>,
    pub last_sample_at_ms: i64,
    pub is_reset: bool,
    pub tone: AgyQuotaTone,
    pub observed_tokens: i64,
    pub observed_requests: i32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AgyPoolGroup {
    pub key: String,
    pub display_name: String,
    pub short_name: String,
    pub window_5h: Option<AgyPoolWindow>,
    pub window_weekly: Option<AgyPoolWindow>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AgyAccountQuota {
    pub index: i32,
    pub label: String,
    pub is_active: bool,
    pub pools: Vec<AgyPoolGroup>,
    pub last_sample_at_ms: Option<i64>,
    pub account_key: String,
    pub alias: Option<String>,
}

pub fn classify_quota_tone(fraction: Option<f64>) -> AgyQuotaTone {
    let Some(f) = fraction.filter(|v| v.is_finite()) else {
        return AgyQuotaTone::Unknown;
    };
    let clamped = f.clamp(0.0, 1.0);
    if clamped < 0.10 {
        AgyQuotaTone::Critical
    } else if clamped < 0.25 {
        AgyQuotaTone::Warning
    } else {
        AgyQuotaTone::Ok
    }
}

pub fn classify_context_tone(fraction: Option<f64>) -> AgyContextTone {
    let Some(f) = fraction.filter(|v| v.is_finite() && *v >= 0.0) else {
        return AgyContextTone::Unknown;
    };
    if f >= 0.92 {
        AgyContextTone::Critical
    } else if f >= 0.80 {
        AgyContextTone::Warning
    } else {
        AgyContextTone::Normal
    }
}

pub fn format_tokens(tokens: i64) -> String {
    if tokens <= 0 {
        return "0".to_string();
    }
    if tokens >= 999_500_000 {
        let b = tokens as f64 / 1_000_000_000.0;
        return if b >= 100.0 {
            format!("{}B", b.round() as i64)
        } else {
            format_one_decimal(b, 'B')
        };
    }
    if tokens >= 999_500 {
        let m = tokens as f64 / 1_000_000.0;
        return if m >= 100.0 {
            format!("{}M", m.round() as i64)
        } else {
            format_one_decimal(m, 'M')
        };
    }
    if tokens >= 1_000 {
        let k = tokens as f64 / 1_000.0;
        return if k >= 100.0 {
            format!("{}K", k.round() as i64)
        } else {
            format_one_decimal(k, 'K')
        };
    }
    tokens.to_string()
}

fn format_one_decimal(value: f64, suffix: char) -> String {
    let rounded = (value * 10.0).round() / 10.0;
    if (rounded - rounded.round()).abs() < 0.05 {
        format!("{}{suffix}", rounded.round() as i64)
    } else {
        format!("{rounded:.1}{suffix}")
    }
}

pub fn shorten_model_name(full: &str) -> String {
    let mut raw = full.trim();
    if raw.is_empty() {
        return String::new();
    }
    if raw
        .get(..12)
        .is_some_and(|p| p.eq_ignore_ascii_case("orchestrator"))
        && let (Some(open), Some(close)) = (raw.find('('), raw.rfind(')'))
        && close > open
    {
        raw = raw[open + 1..close].trim();
    }

    let mut base = raw;
    let mut suffix = "";
    if raw.ends_with(')')
        && let Some(open) = raw.rfind('(')
        && open > 0
    {
        base = raw[..open].trim();
        suffix = raw[open + 1..raw.len() - 1].trim();
    }

    if base
        .get(..7)
        .is_some_and(|p| p.eq_ignore_ascii_case("gpt-oss"))
    {
        return base.to_string();
    }

    let base_out = if base
        .get(..7)
        .is_some_and(|p| p.eq_ignore_ascii_case("gemini-"))
        && !base.contains(' ')
    {
        let parts: Vec<&str> = base.split('-').filter(|s| !s.is_empty()).collect();
        if parts.len() >= 2 {
            let mut toks = Vec::with_capacity(parts.len());
            let mut start = 1usize;
            if parts[1].as_bytes().first().is_some_and(u8::is_ascii_digit) {
                toks.push(format!("G{}", parts[1]));
                start = 2;
            } else {
                toks.push("G".to_string());
            }
            let mut end = parts.len();
            if suffix.is_empty() && end > start + 1 && is_slug_variant(parts[end - 1]) {
                suffix = parts[end - 1];
                end -= 1;
            }
            for &p in &parts[start..end] {
                toks.push(title_word(p));
            }
            toks.join(" ")
        } else {
            base.to_string()
        }
    } else if base
        .get(..7)
        .is_some_and(|p| p.eq_ignore_ascii_case("gemini "))
    {
        format!("G{}", base.get(7..).unwrap_or("").trim_start())
    } else if base
        .get(..7)
        .is_some_and(|p| p.eq_ignore_ascii_case("claude "))
    {
        base.get(7..).unwrap_or("").trim_start().to_string()
    } else {
        base.to_string()
    };

    let short_suffix = normalize_effort_suffix(suffix);
    if short_suffix.is_empty() {
        base_out
    } else {
        format!("{base_out} · {short_suffix}")
    }
}

pub fn classify_model_pool(model_name: &str) -> &'static str {
    let lower = model_name.to_ascii_lowercase();
    if lower.contains("argon") {
        "argon"
    } else if ["claude", "gpt", "sonnet", "opus", "haiku"]
        .iter()
        .any(|k| lower.contains(k))
    {
        "3p"
    } else {
        "gemini"
    }
}

/// Validates and trims a short local account alias (rejects `@` emails, max 6 chars).
pub fn sanitize_alias(raw: &str) -> Option<String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed.contains('@') {
        return None;
    }
    let clean: String = trimmed
        .chars()
        .filter(|c| !c.is_control())
        .take(6)
        .collect();
    if clean.trim().is_empty() {
        None
    } else {
        Some(clean.trim().to_string())
    }
}

fn normalize_effort_suffix(s: &str) -> String {
    match s.trim().to_ascii_lowercase().as_str() {
        "" => String::new(),
        "medium" => "Med".to_string(),
        "thinking" => "Think".to_string(),
        "extra high" | "xhigh" => "XHigh".to_string(),
        "minimal" => "Min".to_string(),
        "high" => "High".to_string(),
        "low" => "Low".to_string(),
        "max" => "Max".to_string(),
        _ => s.trim().to_string(),
    }
}

fn is_slug_variant(token: &str) -> bool {
    matches!(
        token.to_ascii_lowercase().as_str(),
        "tiered" | "thinking" | "high" | "medium" | "low" | "xhigh" | "minimal"
    )
}

fn title_word(token: &str) -> String {
    let mut chars = token.chars();
    let Some(first) = chars.next() else {
        return String::new();
    };
    if first.is_ascii_digit() {
        return token.to_string();
    }
    let mut out = String::new();
    for u in first.to_uppercase() {
        out.push(u);
    }
    out.push_str(chars.as_str());
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tones_tokens_checklist_and_aliases() {
        assert_eq!(classify_quota_tone(Some(0.05)), AgyQuotaTone::Critical);
        assert_eq!(classify_quota_tone(Some(0.18)), AgyQuotaTone::Warning);
        assert_eq!(classify_quota_tone(Some(0.80)), AgyQuotaTone::Ok);

        assert_eq!(classify_context_tone(Some(0.95)), AgyContextTone::Critical);
        assert_eq!(classify_context_tone(Some(0.82)), AgyContextTone::Warning);
        assert_eq!(classify_context_tone(Some(0.50)), AgyContextTone::Normal);

        assert_eq!(format_tokens(1_250), "1.3K");
        assert_eq!(format_tokens(2_000_000), "2M");
        assert_eq!(shorten_model_name("gemini-2.5-pro-high"), "G2.5 Pro · High");
        assert_eq!(shorten_model_name("中文模型"), "中文模型");
        assert_eq!(shorten_model_name("🚀模型测试名"), "🚀模型测试名");
        assert_eq!(classify_model_pool("Claude Sonnet 4"), "3p");
        assert_eq!(classify_model_pool("gemini-2.5-flash"), "gemini");

        assert_eq!(sanitize_alias("my@email.com"), None);
        assert_eq!(sanitize_alias("  PrimaryAccount  "), Some("Primar".into()));

        let partial = AgyTaskChecklistProgress {
            done: 199,
            in_progress: 1,
            pending: 0,
            skipped: 0,
            failed: 0,
            total: 200,
            source_step_idx: 1,
        };
        assert_eq!(partial.strict_percent(), 99);
    }

    #[test]
    fn context_window_snapshot_helpers_cover_invalid_thresholds_and_overflow() {
        let make = |used_tokens: i64, max_context_tokens: i64| AgyContextWindowSnapshot {
            used_tokens,
            max_context_tokens,
            categories: Vec::new(),
            sampled_at_ms: 0,
            tokens_per_minute: None,
            estimated_time_to_full_secs: None,
            last_compacted_saved_tokens: None,
        };

        // Invalid: zero or negative max_context_tokens, or negative used_tokens.
        for invalid in [
            make(100, 0),
            make(100, -200_000),
            make(-1, 200_000),
            make(-5, 0),
        ] {
            assert!(!invalid.is_valid());
            assert!((invalid.usage_fraction() - 0.0).abs() < f64::EPSILON);
            assert!(!invalid.is_overflow());
            assert_eq!(invalid.tone(), AgyContextTone::Unknown);
        }

        // Valid zero and normal usage (< 0.80).
        let empty = make(0, 200_000);
        assert!(empty.is_valid());
        assert!((empty.usage_fraction() - 0.0).abs() < f64::EPSILON);
        assert!(!empty.is_overflow());
        assert_eq!(empty.tone(), AgyContextTone::Normal);

        let normal = make(159_999, 200_000);
        assert!(normal.is_valid());
        assert!((normal.usage_fraction() - 159_999.0 / 200_000.0).abs() < 1e-9);
        assert!(!normal.is_overflow());
        assert_eq!(normal.tone(), AgyContextTone::Normal);

        // Warning threshold [0.80, 0.92).
        let warn_edge = make(160_000, 200_000);
        assert!(warn_edge.is_valid());
        assert!((warn_edge.usage_fraction() - 0.80).abs() < 1e-9);
        assert!(!warn_edge.is_overflow());
        assert_eq!(warn_edge.tone(), AgyContextTone::Warning);

        let warn_high = make(183_999, 200_000);
        assert!(warn_high.is_valid());
        assert!(!warn_high.is_overflow());
        assert_eq!(warn_high.tone(), AgyContextTone::Warning);

        // Critical threshold [0.92, 1.0] (not overflow).
        let crit_edge = make(184_000, 200_000);
        assert!(crit_edge.is_valid());
        assert!((crit_edge.usage_fraction() - 0.92).abs() < 1e-9);
        assert!(!crit_edge.is_overflow());
        assert_eq!(crit_edge.tone(), AgyContextTone::Critical);

        let full = make(200_000, 200_000);
        assert!(full.is_valid());
        assert!((full.usage_fraction() - 1.0).abs() < 1e-9);
        assert!(!full.is_overflow());
        assert_eq!(full.tone(), AgyContextTone::Critical);

        // Overflow (used_tokens > max_context_tokens).
        let overflow = make(220_000, 200_000);
        assert!(overflow.is_valid());
        assert!((overflow.usage_fraction() - 1.1).abs() < 1e-9);
        assert!(overflow.is_overflow());
        assert_eq!(overflow.tone(), AgyContextTone::Critical);
    }
}
