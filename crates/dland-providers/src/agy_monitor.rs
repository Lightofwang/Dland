//! Antigravity (AGY) local read-only quota, context-window, and task-checklist monitor.
//!
//! Zero external crate dependencies & strict privacy invariants:
//! - Reads local `quota-samples.json` / `account-timeline.json` (from `shima-quota-sync` and
//!   `agy-powertools`) and Antigravity `conversations/*.db` via Windows' built-in
//!   `winsqlite3.dll` (`SQLITE_OPEN_READONLY` + `PRAGMA query_only=ON`).
//! - Never makes HTTP requests, never reads credentials, and never stores email addresses,
//!   prompts, task titles, or file paths in snapshots or activities.
//! - Runs all disk/SQLite work on a throttled background worker thread so the UI thread never
//!   stalls and idle CPU remains ~0%.

use std::collections::{HashMap, HashSet};
use std::ffi::CStr;
use std::path::{Path, PathBuf};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::{SystemTime, UNIX_EPOCH};

use dland_core::activity::{ActivityPayload, ActivityPriority, IslandActivity};
use dland_core::agy::{
    AgyAccountQuota, AgyAgentState, AgyContextCategoryKind, AgyContextCategorySlice,
    AgyContextTone, AgyContextWindowSnapshot, AgyLatestGenerationStats, AgyPoolGroup,
    AgyPoolWindow, AgyQuotaTone, AgySessionStats, AgyTaskChecklistProgress, classify_quota_tone,
    format_tokens, sanitize_alias, shorten_model_name,
};
use dland_core::annotation::Rgba;
use dland_core::config::{AppConfig, UiLanguage};

use crate::IslandProvider;

const MAX_SAFE_UNIX_MS: i64 = 4_102_444_800_000; // 2100-01-01
const MAX_CONTEXT_CATEGORY_ENTRIES: usize = 32;
const MAX_CHECKLIST_ITEMS: usize = 64;
const WAL_FRESHNESS_WINDOW_MS: i64 = 90_000;
const WAITING_FRESHNESS_WINDOW_MS: i64 = 15 * 60_000;
const MAX_SESSION_GEN_ROWS: usize = 256;
const IDLE_REFRESH_SECS: i64 = 12;
const ACTIVE_REFRESH_SECS: i64 = 3;
const INSTALL_REPROBE_SECS: i64 = 60;
const CRITICAL_ALERT_DURATION_MS: u64 = 8_000;

#[cfg_attr(not(any(windows, test)), allow(dead_code))]
const CHECKLIST_TURN_START_SQL: &CStr = c"SELECT idx FROM steps WHERE step_type = 14 AND (status IS NULL OR status NOT IN (4, 5, 6, 11)) ORDER BY idx DESC LIMIT 1";
#[cfg_attr(not(any(windows, test)), allow(dead_code))]
const CHECKLIST_CONSOLIDATED_SQL: &CStr = c"SELECT idx, metadata, step_payload FROM steps WHERE step_type = 132 AND idx > ?1 AND status = 3 AND (error_details IS NULL OR length(error_details) = 0) ORDER BY idx DESC LIMIT 256";
#[cfg_attr(not(windows), allow(dead_code))]
const STEPS_STATS_SQL: &CStr = c"SELECT COUNT(*), COALESCE(SUM(CASE WHEN status IN (4, 5, 6, 11) OR (error_details IS NOT NULL AND length(error_details) > 0) THEN 1 ELSE 0 END), 0) FROM steps";
#[cfg_attr(not(windows), allow(dead_code))]
const GEN_COUNT_SQL: &CStr = c"SELECT COUNT(*) FROM gen_metadata";
#[cfg_attr(not(windows), allow(dead_code))]
const GEN_BLOBS_SQL: &CStr = c"SELECT data FROM gen_metadata ORDER BY idx DESC LIMIT 256";

/// Backward-compatible alias retained from M0 scaffold.
#[derive(Debug, Default, Clone)]
pub struct AgyMonitorState {
    pub accounts: Vec<AgyAccountQuota>,
}

/// Complete read-only AGY monitor snapshot (zero PII).
#[derive(Debug, Clone, Default, PartialEq)]
pub struct AgyMonitorSnapshot {
    pub has_local_install: bool,
    pub accounts: Vec<AgyAccountQuota>,
    pub active_account_key: Option<String>,
    pub overall_tone: AgyQuotaTone,
    pub lowest_pool_short_name: Option<String>,
    pub lowest_fraction: Option<f64>,
    pub is_running: bool,
    pub agent_state: AgyAgentState,
    pub active_model_name: Option<String>,
    /// Opaque hashed identifier of the active conversation DB filename (never a raw path).
    pub conversation_key: Option<String>,
    pub context_window: Option<AgyContextWindowSnapshot>,
    pub latest_generation: Option<AgyLatestGenerationStats>,
    pub session_stats: Option<AgySessionStats>,
    pub checklist: Option<AgyTaskChecklistProgress>,
    /// Most recent `.db` / `.db-wal` modification timestamp (Unix ms) of the selected conversation.
    pub last_activity_ms: Option<i64>,
    /// Number of concurrent local conversations currently `Running` or `WaitingForUser`.
    pub active_session_count: u32,
    pub sampled_at_ms: i64,
}

impl AgyMonitorSnapshot {
    /// Returns the effective agent state, preserving compatibility with snapshots that only set `is_running`.
    pub fn effective_agent_state(&self) -> AgyAgentState {
        match self.agent_state {
            AgyAgentState::Idle if self.is_running => AgyAgentState::Running,
            other => other,
        }
    }

    pub fn active_account(&self) -> Option<&AgyAccountQuota> {
        if let Some(key) = &self.active_account_key
            && let Some(acc) = self.accounts.iter().find(|a| &a.account_key == key)
        {
            return Some(acc);
        }
        self.accounts
            .iter()
            .find(|a| a.is_active)
            .or_else(|| self.accounts.first())
    }

    /// Compares all semantically and visually relevant fields, excluding `sampled_at_ms`
    /// (and nested `context_window.sampled_at_ms`).
    pub fn visually_eq(&self, other: &Self) -> bool {
        self.has_local_install == other.has_local_install
            && self.accounts == other.accounts
            && self.active_account_key == other.active_account_key
            && self.overall_tone == other.overall_tone
            && self.lowest_pool_short_name == other.lowest_pool_short_name
            && self.lowest_fraction == other.lowest_fraction
            && self.is_running == other.is_running
            && self.agent_state == other.agent_state
            && self.active_model_name == other.active_model_name
            && self.conversation_key == other.conversation_key
            && match (&self.context_window, &other.context_window) {
                (None, None) => true,
                (Some(a), Some(b)) => a.visually_eq(b),
                _ => false,
            }
            && self.latest_generation == other.latest_generation
            && self.session_stats == other.session_stats
            && self.checklist == other.checklist
            && self.last_activity_ms == other.last_activity_ms
            && self.active_session_count == other.active_session_count
    }
}

/// Decoded generation row from `gen_metadata.data` protobuf.
#[derive(Debug, Clone, PartialEq)]
pub struct DecodedGeneration {
    pub model_name: String,
    pub input_tokens: i64,
    pub cache_read_tokens: i64,
    pub output_tokens: i64,
    pub context_window: Option<AgyContextWindowSnapshot>,
    pub is_provider_reported: bool,
}

/// Aggregated result from scanning newest-first `gen_metadata.data` protobuf blobs.
#[derive(Debug, Default, Clone, PartialEq)]
pub struct AggregatedGenerations {
    pub latest_model: Option<String>,
    pub context_window: Option<AgyContextWindowSnapshot>,
    pub latest_generation: Option<AgyLatestGenerationStats>,
    pub decoded_turns: u32,
    pub cumulative_input_tokens: i64,
    pub cumulative_cache_read_tokens: i64,
    pub cumulative_output_tokens: i64,
}

/// Decodes newest-first `gen_metadata.data` blobs into latest model/context/usage
/// and cumulative session counters (zero PII, bounded to `MAX_SESSION_GEN_ROWS`).
pub fn aggregate_generation_blobs<'a, I>(blobs: I) -> AggregatedGenerations
where
    I: IntoIterator<Item = &'a [u8]>,
{
    let mut out = AggregatedGenerations::default();
    let mut provider_ctx: Option<AgyContextWindowSnapshot> = None;
    let mut provider_latest_gen: Option<AgyLatestGenerationStats> = None;
    let mut estimate_ctx: Option<AgyContextWindowSnapshot> = None;
    let mut estimate_latest_gen: Option<AgyLatestGenerationStats> = None;
    let mut fallback_latest_gen: Option<AgyLatestGenerationStats> = None;

    for blob in blobs.into_iter().take(MAX_SESSION_GEN_ROWS) {
        let Some(decoded) = decode_generation_metadata(blob) else {
            continue;
        };
        out.decoded_turns = out.decoded_turns.saturating_add(1);
        let inp = decoded.input_tokens.max(0);
        let cache = decoded.cache_read_tokens.max(0);
        let output = decoded.output_tokens.max(0);
        out.cumulative_input_tokens = out.cumulative_input_tokens.saturating_add(inp);
        out.cumulative_cache_read_tokens = out.cumulative_cache_read_tokens.saturating_add(cache);
        out.cumulative_output_tokens = out.cumulative_output_tokens.saturating_add(output);

        if out.latest_model.is_none() && !decoded.model_name.is_empty() {
            out.latest_model = Some(decoded.model_name);
        }

        let gen_stats = AgyLatestGenerationStats {
            input_tokens: inp,
            cache_read_tokens: cache,
            output_tokens: output,
            is_provider_reported: decoded.is_provider_reported,
        };
        if fallback_latest_gen.is_none() && gen_stats.has_usage() {
            fallback_latest_gen = Some(gen_stats.clone());
        }

        if let Some(ctx) = decoded.context_window
            && ctx.is_valid()
        {
            if decoded.is_provider_reported {
                if provider_ctx.is_none() {
                    provider_ctx = Some(ctx);
                    provider_latest_gen = Some(gen_stats);
                }
            } else if estimate_ctx.is_none() {
                estimate_ctx = Some(ctx);
                estimate_latest_gen = Some(gen_stats);
            }
        }
    }

    out.context_window = provider_ctx.or(estimate_ctx);
    out.latest_generation = provider_latest_gen
        .or(estimate_latest_gen)
        .or(fallback_latest_gen);
    out
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ChecklistParseOutcome {
    Invalid,
    ExplicitEmpty,
    Valid(AgyTaskChecklistProgress),
}

/// Detects whether Antigravity (or agy-powertools / shima-quota-sync) exists under `profile_dir`.
pub fn has_local_install_in(profile_dir: &Path) -> bool {
    let agy_root = profile_dir.join(".gemini").join("antigravity");
    let shima_sync = agy_root.join("plugin_data").join("shima-quota-sync");
    let powertools = agy_root.join("plugin_data").join("agy-powertools");
    shima_sync.is_dir() || powertools.is_dir() || agy_root.is_dir()
}

/// Default local Antigravity root (`%USERPROFILE%\.gemini\antigravity` or `$HOME/.gemini/antigravity`).
pub fn default_user_profile_dir() -> Option<PathBuf> {
    std::env::var_os("USERPROFILE")
        .or_else(|| std::env::var_os("HOME"))
        .map(PathBuf::from)
}

pub fn has_local_install() -> bool {
    default_user_profile_dir().is_some_and(|p| has_local_install_in(&p))
}

/// Computes a non-reversible opaque 16-hex-char account key from an identifier and optional local salt.
/// Emails are normalized (trim + lowercase) and immediately hashed so no PII is ever retained.
pub fn hash_opaque_account_key(raw: &str, salt: Option<&str>) -> String {
    let norm = raw.trim().to_ascii_lowercase();
    if norm.is_empty() {
        return String::new();
    }
    let s = salt.unwrap_or("dland-agy-v1");
    let mut h1: u64 = 0xcbf2_9ce4_8422_2325;
    let mut h2: u64 = 0x8422_2325_cbf2_9ce4;
    for &b in s.as_bytes().iter().chain(b"\x1f").chain(norm.as_bytes()) {
        h1 ^= u64::from(b);
        h1 = h1.wrapping_mul(0x0000_0100_0000_01B3);
        h2 = h2.wrapping_mul(0x9E37_79B9_7F4A_7C15) ^ u64::from(b).wrapping_add(0x517C_C1B7);
    }
    h1 ^= h2 >> 33;
    h1 = h1.wrapping_mul(0xff51_afd7_ed55_8ccd);
    h1 ^= h1 >> 33;
    format!("{h1:016x}")
}

/// Formats a remaining countdown until `reset_time_ms` (e.g. `"2h 15m"`, `"18m"`, `"Ready"`).
pub fn format_reset_countdown(
    reset_time_ms: Option<i64>,
    is_reset: bool,
    now_ms: i64,
    lang: UiLanguage,
) -> String {
    if is_reset {
        return match lang {
            UiLanguage::Zh => "已恢复".into(),
            UiLanguage::En => "Ready".into(),
        };
    }
    let Some(rt) = reset_time_ms.filter(|&v| v > 0) else {
        return match lang {
            UiLanguage::Zh => "满额".into(),
            UiLanguage::En => "Full".into(),
        };
    };
    let rem_ms = rt.saturating_sub(now_ms);
    if rem_ms <= 0 {
        return match lang {
            UiLanguage::Zh => "已恢复".into(),
            UiLanguage::En => "Ready".into(),
        };
    }
    let total_mins = rem_ms.saturating_add(59_999) / 60_000;
    let days = total_mins / (24 * 60);
    let hours = (total_mins % (24 * 60)) / 60;
    let mins = total_mins % 60;
    if days > 0 {
        format!("{days}d {hours}h")
    } else if hours > 0 {
        format!("{hours}h {mins:02}m")
    } else {
        format!("{mins}m")
    }
}

// ============================================================================
// Multi-source quota-samples.json + account-timeline.json parser & merger
// ============================================================================

#[derive(Debug, Clone)]
struct RawSampleEntry {
    account_hash: String,
    bucket_id: String,
    reset_time_ms: i64,
    last_at_ms: i64,
    raw_fraction: f64,
    checkpoint_at_ms: i64,
    observed_tokens: i64,
    observed_requests: i32,
    is_active: bool,
    source_priority: usize,
}

#[derive(Debug, Default)]
struct TimelineSummary {
    latest_hash: String,
    latest_since_ms: i64,
    first_since_by_account: HashMap<String, i64>,
}

/// Parses and merges multiple `(quota_json, timeline_json)` sources in priority order (`0` = highest).
pub fn parse_merged_quota_sources(
    sources: &[(&str, Option<&str>)],
    now_ms: i64,
    salt: Option<&str>,
    aliases: &HashMap<String, String>,
    hidden_keys: &[String],
) -> (
    Vec<AgyAccountQuota>,
    Option<String>,
    AgyQuotaTone,
    Option<String>,
    Option<f64>,
) {
    let mut all_entries: Vec<RawSampleEntry> = Vec::new();
    let mut merged_first_since: HashMap<String, i64> = HashMap::new();
    let mut best_latest_hash = String::new();
    let mut best_latest_since = i64::MIN;
    let mut best_latest_priority = usize::MAX;

    for (priority, (quota_json, timeline_json)) in sources.iter().enumerate() {
        let parsed = parse_raw_quota_entries(quota_json, priority, salt);
        all_entries.extend(parsed);

        if let Some(tl_json) = timeline_json {
            let tl = parse_timeline_json(tl_json, salt);
            for (h, since) in tl.first_since_by_account {
                merged_first_since
                    .entry(h)
                    .and_modify(|e| {
                        if since < *e {
                            *e = since;
                        }
                    })
                    .or_insert(since);
            }
            if !tl.latest_hash.is_empty()
                && (tl.latest_since_ms > best_latest_since
                    || (tl.latest_since_ms == best_latest_since && priority < best_latest_priority))
            {
                best_latest_since = tl.latest_since_ms;
                best_latest_priority = priority;
                best_latest_hash = tl.latest_hash;
            }
        }
    }

    if all_entries.is_empty() {
        return (Vec::new(), None, AgyQuotaTone::Unknown, None, None);
    }

    let mut by_account: HashMap<String, Vec<RawSampleEntry>> = HashMap::new();
    for entry in all_entries {
        by_account
            .entry(entry.account_hash.clone())
            .or_default()
            .push(entry);
    }

    // Ignore unscoped orphan entries when at least one scoped account exists.
    if by_account.len() > 1 {
        by_account.remove("");
    }

    struct BuiltAcct {
        account_hash: String,
        pools: Vec<AgyPoolGroup>,
        last_sample_at_ms: Option<i64>,
        max_last_at: i64,
        max_reset_time: i64,
        min_last_at: i64,
        lowest_frac: Option<f64>,
        lowest_short: Option<String>,
        overall_tone: AgyQuotaTone,
    }

    let hidden_set: HashSet<&str> = hidden_keys.iter().map(String::as_str).collect();
    let mut built_accounts: Vec<BuiltAcct> = Vec::new();
    for (acct_hash, entries) in by_account {
        if !acct_hash.is_empty() && hidden_set.contains(acct_hash.as_str()) {
            continue;
        }
        let mut latest_by_bucket: HashMap<String, RawSampleEntry> = HashMap::new();
        let mut last_sample_at_ms: Option<i64> = None;
        let mut max_last_at = i64::MIN;
        let mut max_reset_time = i64::MIN;
        let mut min_last_at = i64::MAX;

        for e in entries {
            let eff_last = if e.last_at_ms > 0 {
                e.last_at_ms
            } else {
                e.checkpoint_at_ms
            };
            let entry_sync = e.last_at_ms.max(e.checkpoint_at_ms);
            if entry_sync > 0 {
                last_sample_at_ms =
                    Some(last_sample_at_ms.map_or(entry_sync, |v| v.max(entry_sync)));
            }
            max_last_at = max_last_at.max(eff_last);
            min_last_at = min_last_at.min(eff_last);
            max_reset_time = max_reset_time.max(e.reset_time_ms);

            match latest_by_bucket.get(&e.bucket_id) {
                None => {
                    latest_by_bucket.insert(e.bucket_id.clone(), e);
                }
                Some(prev) if is_newer_sample(&e, prev) => {
                    latest_by_bucket.insert(e.bucket_id.clone(), e);
                }
                _ => {}
            }
        }

        struct PoolAccumulator {
            sort_order: usize,
            display_name: String,
            short_name: String,
            window_5h: Option<AgyPoolWindow>,
            window_weekly: Option<AgyPoolWindow>,
        }

        let mut pool_map: HashMap<String, PoolAccumulator> = HashMap::new();

        for entry in latest_by_bucket.into_values() {
            let (pool_key, display_name, short_name, sort_order, window_kind) =
                classify_bucket(&entry.bucket_id);
            let sample_at_ms = if entry.last_at_ms > 0 {
                entry.last_at_ms.max(entry.checkpoint_at_ms)
            } else {
                entry.checkpoint_at_ms
            };
            let raw_fraction = entry.raw_fraction.clamp(0.0, 1.0);
            let reset_time_ms = (entry.reset_time_ms > 0).then_some(entry.reset_time_ms);

            let is_reset = reset_time_ms.is_some_and(|rt| now_ms >= rt && sample_at_ms < rt);
            let effective_fraction =
                if is_reset || (reset_time_ms.is_none() && raw_fraction >= 0.999) {
                    1.0
                } else {
                    raw_fraction
                };
            let tone = classify_quota_tone(Some(effective_fraction));

            let win = AgyPoolWindow {
                bucket_id: entry.bucket_id,
                window_kind: window_kind.to_string(),
                raw_fraction,
                effective_fraction,
                reset_time_ms,
                last_sample_at_ms: sample_at_ms,
                is_reset,
                tone,
                observed_tokens: entry.observed_tokens.max(0),
                observed_requests: entry.observed_requests.max(0),
            };

            let slot = pool_map
                .entry(pool_key.to_string())
                .or_insert_with(|| PoolAccumulator {
                    sort_order,
                    display_name: display_name.to_string(),
                    short_name: short_name.to_string(),
                    window_5h: None,
                    window_weekly: None,
                });
            let replace_window = |prev: Option<&AgyPoolWindow>, cand: &AgyPoolWindow| -> bool {
                match prev {
                    None => true,
                    Some(p) => {
                        if cand.last_sample_at_ms != p.last_sample_at_ms {
                            cand.last_sample_at_ms > p.last_sample_at_ms
                        } else if (cand.effective_fraction - p.effective_fraction).abs() > 1e-9 {
                            // Most constrained bucket wins on equal-timestamp ties.
                            cand.effective_fraction < p.effective_fraction
                        } else {
                            cand.bucket_id < p.bucket_id
                        }
                    }
                }
            };
            if window_kind == "weekly" {
                if replace_window(slot.window_weekly.as_ref(), &win) {
                    slot.window_weekly = Some(win);
                }
            } else if replace_window(slot.window_5h.as_ref(), &win) {
                slot.window_5h = Some(win);
            }
        }

        let mut pool_entries: Vec<_> = pool_map.into_iter().collect();
        pool_entries.sort_by(|a, b| {
            a.1.sort_order
                .cmp(&b.1.sort_order)
                .then_with(|| a.0.cmp(&b.0))
        });

        let pools: Vec<AgyPoolGroup> = pool_entries
            .into_iter()
            .map(|(key, acc)| AgyPoolGroup {
                key,
                display_name: acc.display_name,
                short_name: acc.short_name,
                window_5h: acc.window_5h,
                window_weekly: acc.window_weekly,
            })
            .collect();

        if pools.is_empty() {
            continue;
        }

        let mut lowest_frac: Option<f64> = None;
        let mut lowest_short: Option<String> = None;
        let mut has_crit = false;
        let mut has_warn = false;

        for pool in &pools {
            for w in [pool.window_5h.as_ref(), pool.window_weekly.as_ref()]
                .into_iter()
                .flatten()
            {
                match w.tone {
                    AgyQuotaTone::Critical => has_crit = true,
                    AgyQuotaTone::Warning => has_warn = true,
                    _ => {}
                }
                if lowest_frac.is_none_or(|cur| w.effective_fraction < cur) {
                    lowest_frac = Some(w.effective_fraction);
                    lowest_short = Some(pool.short_name.clone());
                }
            }
        }

        let overall_tone = if has_crit {
            AgyQuotaTone::Critical
        } else if has_warn {
            AgyQuotaTone::Warning
        } else if lowest_frac.is_some() {
            AgyQuotaTone::Ok
        } else {
            AgyQuotaTone::Unknown
        };

        built_accounts.push(BuiltAcct {
            account_hash: acct_hash,
            pools,
            last_sample_at_ms,
            max_last_at,
            max_reset_time,
            min_last_at,
            lowest_frac,
            lowest_short,
            overall_tone,
        });
    }

    if built_accounts.is_empty() {
        return (Vec::new(), None, AgyQuotaTone::Unknown, None, None);
    }

    let active_hash = if !best_latest_hash.is_empty()
        && built_accounts
            .iter()
            .any(|a| a.account_hash == best_latest_hash)
    {
        best_latest_hash
    } else {
        built_accounts
            .iter()
            .max_by(|a, b| {
                a.max_last_at
                    .cmp(&b.max_last_at)
                    .then_with(|| a.max_reset_time.cmp(&b.max_reset_time))
                    .then_with(|| b.account_hash.cmp(&a.account_hash))
            })
            .map(|a| a.account_hash.clone())
            .unwrap_or_default()
    };

    built_accounts.sort_by(|a, b| {
        let sa = merged_first_since
            .get(&a.account_hash)
            .copied()
            .unwrap_or(i64::MAX);
        let sb = merged_first_since
            .get(&b.account_hash)
            .copied()
            .unwrap_or(i64::MAX);
        sa.cmp(&sb)
            .then_with(|| a.min_last_at.cmp(&b.min_last_at))
            .then_with(|| a.account_hash.cmp(&b.account_hash))
    });

    let mut active_tone = AgyQuotaTone::Unknown;
    let mut active_lowest_short = None;
    let mut active_lowest_frac = None;

    let accounts: Vec<AgyAccountQuota> = built_accounts
        .into_iter()
        .enumerate()
        .map(|(i, acct)| {
            let is_active = acct.account_hash == active_hash;
            if is_active {
                active_tone = acct.overall_tone;
                active_lowest_short = acct.lowest_short.clone();
                active_lowest_frac = acct.lowest_frac;
            }
            let alias = aliases
                .get(&acct.account_hash)
                .and_then(|raw| sanitize_alias(raw));
            let label = alias
                .clone()
                .unwrap_or_else(|| format!("Account {}", i + 1));
            AgyAccountQuota {
                index: (i + 1) as i32,
                label,
                is_active,
                pools: acct.pools,
                last_sample_at_ms: acct.last_sample_at_ms,
                account_key: acct.account_hash,
                alias,
            }
        })
        .collect();

    (
        accounts,
        (!active_hash.is_empty()).then_some(active_hash),
        active_tone,
        active_lowest_short,
        active_lowest_frac,
    )
}

fn is_newer_sample(cand: &RawSampleEntry, exist: &RawSampleEntry) -> bool {
    let cl = if cand.last_at_ms > 0 {
        cand.last_at_ms
    } else {
        cand.checkpoint_at_ms
    };
    let el = if exist.last_at_ms > 0 {
        exist.last_at_ms
    } else {
        exist.checkpoint_at_ms
    };
    if cl != el {
        return cl > el;
    }
    if cand.reset_time_ms != exist.reset_time_ms {
        return cand.reset_time_ms > exist.reset_time_ms;
    }
    if cand.checkpoint_at_ms != exist.checkpoint_at_ms {
        return cand.checkpoint_at_ms > exist.checkpoint_at_ms;
    }
    if cand.is_active != exist.is_active {
        return cand.is_active && !exist.is_active;
    }
    cand.source_priority < exist.source_priority
}

fn classify_bucket(
    bucket_id: &str,
) -> (
    &'static str,
    &'static str,
    &'static str,
    usize,
    &'static str,
) {
    let lower = bucket_id.to_ascii_lowercase();
    let window_kind = if lower.contains("weekly") {
        "weekly"
    } else {
        "5h"
    };
    if lower.contains("argon") {
        ("argon", "Argon", "Argon", 2, window_kind)
    } else if [
        "claude",
        "3p",
        "gpt",
        "sonnet",
        "opus",
        "haiku",
        "anthropic",
    ]
    .iter()
    .any(|k| lower.contains(k))
    {
        ("3p", "Claude / 3P", "3P", 1, window_kind)
    } else {
        ("gemini", "Gemini", "Gem", 0, window_kind)
    }
}

fn parse_raw_quota_entries(
    quota_json: &str,
    source_priority: usize,
    salt: Option<&str>,
) -> Vec<RawSampleEntry> {
    let Ok(serde_json::Value::Array(items)) = serde_json::from_str::<serde_json::Value>(quota_json)
    else {
        return Vec::new();
    };
    let mut out = Vec::with_capacity(items.len());
    for item in items {
        let Some(obj) = item.as_object() else {
            continue;
        };
        let Some(raw_id) = obj
            .get("bucketId")
            .or_else(|| obj.get("id"))
            .and_then(|v| v.as_str())
        else {
            continue;
        };
        let (account_hash, bucket_id) = if let Some((acct_part, rest)) = raw_id.split_once("::") {
            (
                hash_opaque_account_key(acct_part, salt),
                rest.trim().to_string(),
            )
        } else if let Some(email) = obj.get("email").and_then(|v| v.as_str()) {
            (
                hash_opaque_account_key(email, salt),
                raw_id.trim().to_string(),
            )
        } else {
            (String::new(), raw_id.trim().to_string())
        };

        // Never retain email-like strings or paths in bucket_id.
        if bucket_id.is_empty()
            || bucket_id.contains('@')
            || bucket_id.contains('/')
            || bucket_id.contains('\\')
        {
            continue;
        }

        let is_active = obj
            .get("isActive")
            .and_then(|v| v.as_bool())
            .unwrap_or(false);

        let mut has_valid_reset_time = false;
        let mut reset_time_ms = 0i64;
        if let Some(rt_val) = obj.get("resetTimeMs")
            && !rt_val.is_null()
        {
            let Some(parsed) = json_as_i64(rt_val) else {
                continue;
            };
            if parsed > MAX_SAFE_UNIX_MS {
                continue;
            }
            if parsed > 0 {
                has_valid_reset_time = true;
                reset_time_ms = parsed;
            }
        }

        let mut last_at_ms = obj.get("lastAt").and_then(json_as_i64).unwrap_or(0);
        if !(0..=MAX_SAFE_UNIX_MS).contains(&last_at_ms) {
            last_at_ms = 0;
        }

        let mut best_frac: Option<f64> = None;
        let mut best_cp_at = 0i64;
        let mut best_tokens = 0i64;
        let mut best_reqs = 0i32;

        if let Some(serde_json::Value::Array(cps)) = obj.get("checkpoints") {
            for cp in cps {
                let Some(cobj) = cp.as_object() else {
                    continue;
                };
                let Some(frac) = cobj
                    .get("fraction")
                    .and_then(|v| v.as_f64())
                    .filter(|f| f.is_finite() && (0.0..=1.0).contains(f))
                else {
                    continue;
                };
                let mut at_ms = cobj.get("atMs").and_then(json_as_i64).unwrap_or(0);
                if !(0..=MAX_SAFE_UNIX_MS).contains(&at_ms) {
                    at_ms = 0;
                }
                if best_frac.is_none() || at_ms >= best_cp_at {
                    best_frac = Some(frac);
                    best_cp_at = at_ms;
                    best_tokens = cobj
                        .get("observedTokens")
                        .and_then(json_as_i64)
                        .unwrap_or(0);
                    best_reqs = cobj
                        .get("observedRequests")
                        .and_then(json_as_i64)
                        .unwrap_or(0)
                        .clamp(0, i64::from(i32::MAX)) as i32;
                }
            }
        }

        if let Some(serde_json::Value::Object(pobj)) = obj.get("pendingCheckpoint")
            && let Some(pfrac) = pobj
                .get("fraction")
                .and_then(|v| v.as_f64())
                .filter(|f| f.is_finite() && (0.0..=1.0).contains(f))
        {
            let mut pat = pobj.get("atMs").and_then(json_as_i64).unwrap_or(0);
            if !(0..=MAX_SAFE_UNIX_MS).contains(&pat) {
                pat = 0;
            }
            if best_frac.is_none() || pat >= best_cp_at {
                best_frac = Some(pfrac);
                best_cp_at = pat;
                best_tokens = pobj
                    .get("observedTokens")
                    .and_then(json_as_i64)
                    .unwrap_or(0);
                best_reqs = pobj
                    .get("observedRequests")
                    .and_then(json_as_i64)
                    .unwrap_or(0)
                    .clamp(0, i64::from(i32::MAX)) as i32;
            }
        }

        if let Some(top_frac) = obj
            .get("fraction")
            .or_else(|| obj.get("remainingFraction"))
            .and_then(|v| v.as_f64())
            .filter(|f| f.is_finite() && (0.0..=1.0).contains(f))
            && (best_frac.is_none() || last_at_ms >= best_cp_at)
        {
            best_frac = Some(top_frac);
            best_cp_at = best_cp_at.max(last_at_ms);
            if best_tokens == 0 {
                best_tokens = obj.get("observedTokens").and_then(json_as_i64).unwrap_or(0);
            }
            if best_reqs == 0 {
                best_reqs = obj
                    .get("observedRequests")
                    .and_then(json_as_i64)
                    .unwrap_or(0)
                    .clamp(0, i64::from(i32::MAX)) as i32;
            }
        }

        let Some(raw_fraction) = best_frac else {
            continue;
        };
        if !has_valid_reset_time && raw_fraction < 0.999 {
            continue;
        }

        out.push(RawSampleEntry {
            account_hash,
            bucket_id,
            reset_time_ms,
            last_at_ms,
            raw_fraction,
            checkpoint_at_ms: best_cp_at,
            observed_tokens: best_tokens,
            observed_requests: best_reqs,
            is_active,
            source_priority,
        });
    }
    out
}

fn parse_timeline_json(timeline_json: &str, salt: Option<&str>) -> TimelineSummary {
    let Ok(serde_json::Value::Array(items)) =
        serde_json::from_str::<serde_json::Value>(timeline_json)
    else {
        return TimelineSummary::default();
    };
    let mut first_since_by_account: HashMap<String, i64> = HashMap::new();
    let mut latest_hash = String::new();
    let mut latest_since_ms = i64::MIN;

    for item in items {
        let Some(obj) = item.as_object() else {
            continue;
        };
        let Some(email) = obj.get("email").and_then(|v| v.as_str()) else {
            continue;
        };
        let hash = hash_opaque_account_key(email, salt);
        if hash.is_empty() {
            continue;
        }
        let Some(since_ms) = obj.get("sinceMs").and_then(json_as_i64).filter(|&v| v >= 0) else {
            continue;
        };
        first_since_by_account
            .entry(hash.clone())
            .and_modify(|e| {
                if since_ms < *e {
                    *e = since_ms;
                }
            })
            .or_insert(since_ms);
        if since_ms >= latest_since_ms {
            latest_since_ms = since_ms;
            latest_hash = hash;
        }
    }

    TimelineSummary {
        latest_hash,
        latest_since_ms,
        first_since_by_account,
    }
}

fn json_as_i64(v: &serde_json::Value) -> Option<i64> {
    if let Some(i) = v.as_i64() {
        Some(i)
    } else if let Some(u) = v.as_u64() {
        i64::try_from(u).ok()
    } else if let Some(f) = v.as_f64() {
        if f.is_finite() && f >= i64::MIN as f64 && f <= i64::MAX as f64 {
            Some(f as i64)
        } else {
            None
        }
    } else {
        None
    }
}

// ============================================================================
// Pure-Rust zero-dependency Protobuf wire decoder for `gen_metadata` & `steps`
// ============================================================================

fn read_varint(data: &[u8], offset: &mut usize) -> Option<u64> {
    let mut result = 0u64;
    let mut shift = 0u32;
    while *offset < data.len() && shift < 64 {
        let byte = data[*offset];
        *offset += 1;
        result |= u64::from(byte & 0x7F) << shift;
        if (byte & 0x80) == 0 {
            return Some(result);
        }
        shift += 7;
    }
    None
}

fn read_bytes<'a>(data: &'a [u8], offset: &mut usize) -> Option<&'a [u8]> {
    let len = usize::try_from(read_varint(data, offset)?).ok()?;
    let end = offset.checked_add(len)?;
    if end > data.len() {
        return None;
    }
    let slice = &data[*offset..end];
    *offset = end;
    Some(slice)
}

fn skip_field(data: &[u8], offset: &mut usize, wire_type: u32) -> bool {
    match wire_type {
        0 => read_varint(data, offset).is_some(),
        1 => offset
            .checked_add(8)
            .filter(|&e| e <= data.len())
            .map(|e| *offset = e)
            .is_some(),
        2 => read_bytes(data, offset).is_some(),
        5 => offset
            .checked_add(4)
            .filter(|&e| e <= data.len())
            .map(|e| *offset = e)
            .is_some(),
        _ => false,
    }
}

fn decode_proto_tag(data: &[u8], offset: &mut usize) -> Option<(u32, u32)> {
    let tag = read_varint(data, offset)?;
    let field_number = u32::try_from(tag >> 3).ok()?;
    if field_number == 0 {
        return None;
    }
    Some((field_number, (tag & 7) as u32))
}

fn sanitize_model_name(bytes: &[u8]) -> Option<String> {
    if bytes.is_empty() || bytes.len() > 128 {
        return None;
    }
    let s = std::str::from_utf8(bytes).ok()?.trim();
    if s.is_empty()
        || s.chars()
            .any(|c| c.is_control() || matches!(c, '@' | '/' | '\\'))
    {
        return None;
    }
    Some(s.to_string())
}

/// Decodes a `gen_metadata.data` protobuf blob into model name, token usage, and reconciled context window.
pub fn decode_generation_metadata(data: &[u8]) -> Option<DecodedGeneration> {
    let mut offset = 0usize;
    let mut model21 = String::new();
    let mut model19 = String::new();
    let mut input_tokens = 0i64;
    let mut cache_read_tokens = 0i64;
    let mut output_tokens = 0i64;
    let mut context_window: Option<AgyContextWindowSnapshot> = None;

    while offset < data.len() {
        let (field_number, wire_type) = decode_proto_tag(data, &mut offset)?;
        if field_number == 1 && wire_type == 2 {
            let chat_bytes = read_bytes(data, &mut offset)?;
            decode_chat_model(
                chat_bytes,
                &mut model21,
                &mut model19,
                &mut input_tokens,
                &mut cache_read_tokens,
                &mut output_tokens,
                &mut context_window,
            )?;
        } else if !skip_field(data, &mut offset, wire_type) {
            return None;
        }
    }

    let mut is_provider_reported = false;
    if let Some(ctx) = context_window.take() {
        let (reconciled, prov) =
            reconcile_context_with_provider_usage(ctx, input_tokens, cache_read_tokens);
        context_window = Some(reconciled);
        is_provider_reported = prov;
    }

    let model_name = if !model21.is_empty() {
        model21
    } else {
        model19
    };
    Some(DecodedGeneration {
        model_name,
        input_tokens,
        cache_read_tokens,
        output_tokens,
        context_window,
        is_provider_reported,
    })
}

fn decode_chat_model(
    data: &[u8],
    model21: &mut String,
    model19: &mut String,
    input_tokens: &mut i64,
    cache_read_tokens: &mut i64,
    output_tokens: &mut i64,
    context_window: &mut Option<AgyContextWindowSnapshot>,
) -> Option<()> {
    let mut offset = 0usize;
    while offset < data.len() {
        let (field_number, wire_type) = decode_proto_tag(data, &mut offset)?;
        match (field_number, wire_type) {
            (21, 2) => {
                let bytes = read_bytes(data, &mut offset)?;
                if model21.is_empty()
                    && let Some(clean) = sanitize_model_name(bytes)
                {
                    *model21 = clean;
                }
            }
            (19, 2) => {
                let bytes = read_bytes(data, &mut offset)?;
                if model19.is_empty()
                    && let Some(clean) = sanitize_model_name(bytes)
                {
                    *model19 = clean;
                }
            }
            (4, 2) => {
                let usage_bytes = read_bytes(data, &mut offset)?;
                decode_usage(usage_bytes, input_tokens, cache_read_tokens, output_tokens)?;
            }
            (9, 2) => {
                let field9_bytes = read_bytes(data, &mut offset)?;
                // Isolate field 9 wire drift so context decode errors never break model/usage parsing.
                if let Some(ctx) = decode_chat_model_field9_context(field9_bytes) {
                    *context_window = Some(ctx);
                }
            }
            _ => {
                if !skip_field(data, &mut offset, wire_type) {
                    return None;
                }
            }
        }
    }
    Some(())
}

fn decode_usage(
    data: &[u8],
    input_tokens: &mut i64,
    cache_read_tokens: &mut i64,
    output_tokens: &mut i64,
) -> Option<()> {
    let mut offset = 0usize;
    while offset < data.len() {
        let (field_number, wire_type) = decode_proto_tag(data, &mut offset)?;
        if wire_type == 0 && matches!(field_number, 2 | 3 | 5) {
            let raw = read_varint(data, &mut offset)?;
            if let Ok(val) = i64::try_from(raw) {
                match field_number {
                    2 if *input_tokens == 0 => *input_tokens = val,
                    3 if *output_tokens == 0 => *output_tokens = val,
                    5 if *cache_read_tokens == 0 => *cache_read_tokens = val,
                    _ => {}
                }
            }
        } else if !skip_field(data, &mut offset, wire_type) {
            return None;
        }
    }
    Some(())
}

fn decode_chat_model_field9_context(data: &[u8]) -> Option<AgyContextWindowSnapshot> {
    let mut offset = 0usize;
    let mut found = None;
    while offset < data.len() {
        let Some((field_number, wire_type)) = decode_proto_tag(data, &mut offset) else {
            return found;
        };
        if field_number == 10 && wire_type == 2 {
            let Some(stats_bytes) = read_bytes(data, &mut offset) else {
                return found;
            };
            if let Some(decoded) = decode_context_window_stats(stats_bytes) {
                found = Some(decoded);
            }
        } else if !skip_field(data, &mut offset, wire_type) {
            return found;
        }
    }
    found
}

fn decode_context_window_stats(data: &[u8]) -> Option<AgyContextWindowSnapshot> {
    let mut offset = 0usize;
    let mut has_used = false;
    let mut used_tokens = 0i64;
    let mut has_max = false;
    let mut max_context_tokens = 0i64;
    let mut category_map: HashMap<AgyContextCategoryKind, (bool, i64)> = HashMap::new();

    while offset < data.len() {
        let (field_number, wire_type) = decode_proto_tag(data, &mut offset)?;
        match (field_number, wire_type) {
            (1, 0) => {
                let raw = read_varint(data, &mut offset)?;
                if let Ok(val) = i64::try_from(raw) {
                    used_tokens = val;
                    has_used = true;
                }
            }
            (4, 0) => {
                let raw = read_varint(data, &mut offset)?;
                if let Ok(val) = i64::try_from(raw) {
                    max_context_tokens = val;
                    has_max = true;
                }
            }
            (3, 2) => {
                let breakdown = read_bytes(data, &mut offset)?;
                decode_context_breakdown(breakdown, &mut category_map);
            }
            _ => {
                if !skip_field(data, &mut offset, wire_type) {
                    return None;
                }
            }
        }
    }

    if !has_max || max_context_tokens <= 0 {
        return None;
    }

    let mut category_sum = 0i64;
    let mut categories: Vec<AgyContextCategorySlice> = category_map
        .into_iter()
        .filter(|(_, (_, toks))| *toks > 0)
        .map(|(kind, (is_inst, tokens))| {
            category_sum = category_sum.saturating_add(tokens);
            AgyContextCategorySlice {
                kind,
                is_instructions_and_tools: is_inst,
                tokens,
            }
        })
        .collect();
    categories.sort_by(|a, b| {
        b.tokens
            .cmp(&a.tokens)
            .then_with(|| (a.kind as u8).cmp(&(b.kind as u8)))
    });

    if !has_used {
        if category_sum <= 0 {
            return None;
        }
        used_tokens = category_sum;
    }
    if used_tokens < 0 {
        return None;
    }

    Some(AgyContextWindowSnapshot {
        used_tokens,
        max_context_tokens,
        categories,
        sampled_at_ms: 0,
        tokens_per_minute: None,
        estimated_time_to_full_secs: None,
        last_compacted_saved_tokens: None,
    })
}

fn decode_context_breakdown(
    data: &[u8],
    category_map: &mut HashMap<AgyContextCategoryKind, (bool, i64)>,
) {
    let mut offset = 0usize;
    let mut count = 0usize;
    while offset < data.len() && count < MAX_CONTEXT_CATEGORY_ENTRIES {
        let Some((field_number, wire_type)) = decode_proto_tag(data, &mut offset) else {
            return;
        };
        if field_number == 1 && wire_type == 2 {
            let Some(entry_bytes) = read_bytes(data, &mut offset) else {
                return;
            };
            count += 1;
            if let Some((kind, is_inst, tokens)) = decode_context_breakdown_entry(entry_bytes)
                && tokens > 0
            {
                category_map
                    .entry(kind)
                    .and_modify(|(inst, prev)| {
                        *inst = *inst || is_inst;
                        *prev = prev.saturating_add(tokens);
                    })
                    .or_insert((is_inst, tokens));
            }
        } else if !skip_field(data, &mut offset, wire_type) {
            return;
        }
    }
}

fn decode_context_breakdown_entry(data: &[u8]) -> Option<(AgyContextCategoryKind, bool, i64)> {
    let mut offset = 0usize;
    let mut name: Option<&[u8]> = None;
    let mut is_instructions = false;
    let mut tokens = 0i64;
    let mut has_tokens = false;

    while offset < data.len() {
        let (field_number, wire_type) = decode_proto_tag(data, &mut offset)?;
        match (field_number, wire_type) {
            (1, 2) => {
                let bytes = read_bytes(data, &mut offset)?;
                if name.is_none() {
                    name = Some(bytes);
                }
            }
            (3, 0) => {
                let flag = read_varint(data, &mut offset)?;
                is_instructions = flag == 1;
            }
            (4, 0) => {
                let raw = read_varint(data, &mut offset)?;
                if let Ok(val) = i64::try_from(raw) {
                    tokens = val;
                    has_tokens = true;
                }
            }
            _ => {
                if !skip_field(data, &mut offset, wire_type) {
                    return None;
                }
            }
        }
    }

    if !has_tokens || tokens <= 0 {
        return None;
    }
    let kind = classify_context_category(name.unwrap_or(b""), is_instructions);
    Some((kind, is_instructions, tokens))
}

fn classify_context_category(raw_name: &[u8], is_instructions: bool) -> AgyContextCategoryKind {
    let trimmed = std::str::from_utf8(raw_name).unwrap_or("").trim();
    if trimmed.eq_ignore_ascii_case("Chat Messages") {
        AgyContextCategoryKind::ChatMessages
    } else if trimmed.eq_ignore_ascii_case("System Prompt") {
        AgyContextCategoryKind::SystemPrompt
    } else if trimmed.eq_ignore_ascii_case("Tools") {
        AgyContextCategoryKind::Tools
    } else if trimmed.eq_ignore_ascii_case("Mcp Tools") {
        AgyContextCategoryKind::McpTools
    } else if trimmed.eq_ignore_ascii_case("Skills") {
        AgyContextCategoryKind::Skills
    } else if trimmed.eq_ignore_ascii_case("Rules") {
        AgyContextCategoryKind::Rules
    } else if trimmed.eq_ignore_ascii_case("Subagents") {
        AgyContextCategoryKind::Subagents
    } else if trimmed.eq_ignore_ascii_case("Plugins") {
        AgyContextCategoryKind::Plugins
    } else if is_instructions {
        AgyContextCategoryKind::OtherInstructions
    } else {
        AgyContextCategoryKind::Other
    }
}

/// Reconciles local tokenizer context estimate against provider-reported prompt tokens
/// (`input_tokens + cache_read_tokens`) using Hamilton's largest-remainder apportionment.
pub fn reconcile_context_with_provider_usage(
    mut ctx: AgyContextWindowSnapshot,
    input_tokens: i64,
    cache_read_tokens: i64,
) -> (AgyContextWindowSnapshot, bool) {
    let provider_prompt = input_tokens.max(0).saturating_add(cache_read_tokens.max(0));
    if provider_prompt <= 0 {
        return (ctx, false);
    }
    ctx.categories = apportion_context_categories(&ctx.categories, provider_prompt);
    ctx.used_tokens = provider_prompt;
    (ctx, true)
}

pub fn apportion_context_categories(
    categories: &[AgyContextCategorySlice],
    target_total: i64,
) -> Vec<AgyContextCategorySlice> {
    if categories.is_empty() || target_total <= 0 {
        return categories.to_vec();
    }
    let total_weight: u128 = categories
        .iter()
        .filter(|c| c.tokens > 0)
        .map(|c| c.tokens as u128)
        .sum();
    if total_weight == 0 {
        return Vec::new();
    }
    let target_u128 = target_total as u128;
    if total_weight == target_u128 {
        return categories.to_vec();
    }

    let mut allocated = vec![0i64; categories.len()];
    let mut remainders = vec![0u128; categories.len()];
    let mut assigned = 0i64;

    for (i, c) in categories.iter().enumerate() {
        if c.tokens <= 0 {
            continue;
        }
        let prod = target_u128 * (c.tokens as u128);
        let q = (prod / total_weight) as i64;
        let rem = prod % total_weight;
        allocated[i] = q;
        remainders[i] = rem;
        assigned = assigned.saturating_add(q);
    }

    let remaining = target_total.saturating_sub(assigned) as usize;
    if remaining > 0 {
        let mut order: Vec<usize> = (0..categories.len()).collect();
        order.sort_by(|&a, &b| {
            remainders[b]
                .cmp(&remainders[a])
                .then_with(|| categories[b].tokens.cmp(&categories[a].tokens))
                .then_with(|| (categories[a].kind as u8).cmp(&(categories[b].kind as u8)))
        });
        for &idx in order.iter().take(remaining.min(categories.len())) {
            if categories[idx].tokens > 0 {
                allocated[idx] = allocated[idx].saturating_add(1);
            }
        }
    }

    let mut out: Vec<AgyContextCategorySlice> = categories
        .iter()
        .enumerate()
        .filter_map(|(i, c)| {
            (allocated[i] > 0).then_some(AgyContextCategorySlice {
                kind: c.kind,
                is_instructions_and_tools: c.is_instructions_and_tools,
                tokens: allocated[i],
            })
        })
        .collect();
    out.sort_by(|a, b| {
        b.tokens
            .cmp(&a.tokens)
            .then_with(|| (a.kind as u8).cmp(&(b.kind as u8)))
    });
    out
}

/// Checks `steps.metadata` protobuf path `field 4 -> field 2 == "update_steps"`.
pub fn is_update_steps_tool_metadata(metadata: &[u8]) -> bool {
    let mut offset = 0usize;
    while offset < metadata.len() {
        let Some((field_number, wire_type)) = decode_proto_tag(metadata, &mut offset) else {
            return false;
        };
        if field_number == 4 && wire_type == 2 {
            let Some(tool_info) = read_bytes(metadata, &mut offset) else {
                return false;
            };
            if tool_info_has_name(tool_info, b"update_steps") {
                return true;
            }
        } else if !skip_field(metadata, &mut offset, wire_type) {
            return false;
        }
    }
    false
}

fn tool_info_has_name(data: &[u8], expected: &[u8]) -> bool {
    let mut offset = 0usize;
    while offset < data.len() {
        let Some((field_number, wire_type)) = decode_proto_tag(data, &mut offset) else {
            return false;
        };
        if field_number == 2 && wire_type == 2 {
            let Some(name_bytes) = read_bytes(data, &mut offset) else {
                return false;
            };
            if name_bytes == expected {
                return true;
            }
        } else if !skip_field(data, &mut offset, wire_type) {
            return false;
        }
    }
    false
}

/// Extracts `"steps"` JSON bytes from `step_payload.field 140 -> repeated field 1 (KeyValue)`.
pub fn extract_update_steps_json(payload: &[u8]) -> Option<&[u8]> {
    let mut offset = 0usize;
    while offset < payload.len() {
        let (field_number, wire_type) = decode_proto_tag(payload, &mut offset)?;
        if field_number == 140 && wire_type == 2 {
            let args = read_bytes(payload, &mut offset)?;
            if let Some(val) = find_kv_in_args(args, b"steps") {
                return Some(val);
            }
        } else if !skip_field(payload, &mut offset, wire_type) {
            return None;
        }
    }
    None
}

fn find_kv_in_args<'a>(args: &'a [u8], key: &[u8]) -> Option<&'a [u8]> {
    let mut offset = 0usize;
    while offset < args.len() {
        let (field_number, wire_type) = decode_proto_tag(args, &mut offset)?;
        if field_number == 1 && wire_type == 2 {
            let kv = read_bytes(args, &mut offset)?;
            if let Some(val) = decode_kv_pair(kv, key) {
                return Some(val);
            }
        } else if !skip_field(args, &mut offset, wire_type) {
            return None;
        }
    }
    None
}

fn decode_kv_pair<'a>(kv: &'a [u8], target_key: &[u8]) -> Option<&'a [u8]> {
    let mut offset = 0usize;
    let mut key: Option<&[u8]> = None;
    let mut val: Option<&[u8]> = None;
    while offset < kv.len() {
        let (field_number, wire_type) = decode_proto_tag(kv, &mut offset)?;
        match (field_number, wire_type) {
            (1, 2) => key = Some(read_bytes(kv, &mut offset)?),
            (2, 2) => val = Some(read_bytes(kv, &mut offset)?),
            _ => {
                if !skip_field(kv, &mut offset, wire_type) {
                    return None;
                }
            }
        }
    }
    if key == Some(target_key) { val } else { None }
}

/// Parses `update_steps` JSON array into numeric counters only (all step titles are discarded).
pub fn parse_checklist_steps_json(json_bytes: &[u8], step_idx: i32) -> ChecklistParseOutcome {
    let Ok(serde_json::Value::Array(items)) =
        serde_json::from_slice::<serde_json::Value>(json_bytes)
    else {
        return ChecklistParseOutcome::Invalid;
    };
    if items.is_empty() {
        return ChecklistParseOutcome::ExplicitEmpty;
    }

    let mut done = 0i32;
    let mut in_progress = 0i32;
    let mut pending = 0i32;
    let mut skipped = 0i32;
    let mut failed = 0i32;
    let mut total = 0i32;

    for item in items.iter().take(MAX_CHECKLIST_ITEMS) {
        let Some(status) = item
            .as_object()
            .and_then(|o| o.get("status"))
            .and_then(|v| v.as_str())
        else {
            continue;
        };
        total += 1;
        match status.trim().to_ascii_lowercase().as_str() {
            "done" | "completed" => done += 1,
            "in_progress" | "running" => in_progress += 1,
            "skipped" => skipped += 1,
            "failed" | "error" => failed += 1,
            _ => pending += 1,
        }
    }

    if total == 0 {
        ChecklistParseOutcome::Invalid
    } else {
        ChecklistParseOutcome::Valid(AgyTaskChecklistProgress {
            done,
            in_progress,
            pending,
            skipped,
            failed,
            total,
            source_step_idx: step_idx,
        })
    }
}

// ============================================================================
// Context growth rate & compaction tracker
// ============================================================================

#[derive(Debug, Default)]
struct ContextRateTracker {
    conversation_key: Option<String>,
    samples: Vec<(i64, i64)>,
    last_used: i64,
    last_compacted_saved: Option<i64>,
    last_compacted_at_ms: i64,
}

impl ContextRateTracker {
    fn reset(&mut self) {
        self.conversation_key = None;
        self.samples.clear();
        self.last_used = 0;
        self.last_compacted_saved = None;
        self.last_compacted_at_ms = 0;
    }

    fn update(
        &mut self,
        conversation_key: Option<&str>,
        ctx: &mut AgyContextWindowSnapshot,
        now_ms: i64,
    ) {
        // Switching to a different conversation must never trigger a false compaction drop
        // or blend token rates across unrelated sessions.
        if self.conversation_key.as_deref() != conversation_key {
            self.reset();
            self.conversation_key = conversation_key.map(ToString::to_string);
        }

        ctx.sampled_at_ms = now_ms;
        if self.last_used > 0 && ctx.used_tokens < self.last_used {
            let saved = self.last_used - ctx.used_tokens;
            let drop_ratio = saved as f64 / self.last_used.max(1) as f64;
            if saved >= 10_000 && drop_ratio >= 0.25 {
                self.last_compacted_saved = Some(saved);
                self.last_compacted_at_ms = now_ms;
                self.samples.clear();
            }
        }
        self.last_used = ctx.used_tokens;

        if self
            .samples
            .last()
            .is_none_or(|&(t, _)| now_ms.saturating_sub(t) >= 30_000)
        {
            self.samples.push((now_ms, ctx.used_tokens));
            if self.samples.len() > 16 {
                self.samples.remove(0);
            }
        }
        self.samples
            .retain(|&(t, _)| now_ms.saturating_sub(t) <= 15 * 60_000);

        if let (Some(&(t0, u0)), Some(&(t1, u1))) = (self.samples.first(), self.samples.last()) {
            let dt_ms = t1 - t0;
            let du = u1 - u0;
            if dt_ms >= 30_000 && du >= 2_000 {
                let tpm = (du as f64) * 60_000.0 / (dt_ms as f64);
                if tpm >= 500.0 {
                    ctx.tokens_per_minute = Some(tpm);
                    let rem = ctx.max_context_tokens.saturating_sub(ctx.used_tokens);
                    if rem > 0 {
                        let secs = ((rem as f64 / tpm) * 60.0).round() as u64;
                        if secs <= 12 * 3_600 {
                            ctx.estimated_time_to_full_secs = Some(secs);
                        }
                    }
                }
            }
        }

        if let Some(saved) = self.last_compacted_saved
            && now_ms.saturating_sub(self.last_compacted_at_ms) <= 10 * 60_000
        {
            ctx.last_compacted_saved_tokens = Some(saved);
        }
    }
}

// ============================================================================
// Runtime AgyMonitorProvider (non-blocking background probe)
// ============================================================================

#[derive(Debug, Clone, PartialEq, Eq)]
struct CriticalAlertKey {
    account_key: String,
    pool_short_name: String,
    reset_time_ms: Option<i64>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
struct AgyProbeConfig {
    salt: Option<String>,
    aliases: HashMap<String, String>,
    hidden_keys: Vec<String>,
}

impl AgyProbeConfig {
    fn matches(&self, cfg: &AppConfig) -> bool {
        self.salt == cfg.agy_account_key_salt
            && self.aliases == cfg.agy_account_aliases
            && self.hidden_keys == cfg.hidden_agy_account_keys
    }

    fn from_app_config(cfg: &AppConfig) -> Self {
        Self {
            salt: cfg.agy_account_key_salt.clone(),
            aliases: cfg.agy_account_aliases.clone(),
            hidden_keys: cfg.hidden_agy_account_keys.clone(),
        }
    }
}

struct AgyProbeRequest {
    request_id: u64,
    config_update: Option<Arc<AgyProbeConfig>>,
    probe_cache: Arc<Mutex<AgyProbeCache>>,
}

struct AgyProbeResponse {
    request_id: u64,
    snapshot: AgyMonitorSnapshot,
}

struct AgyProbeWorker {
    req_tx: Option<Sender<AgyProbeRequest>>,
    resp_rx: Receiver<AgyProbeResponse>,
    handle: Option<JoinHandle<()>>,
}

#[cfg(test)]
type AgyProbeFn = Arc<
    dyn Fn(
            Option<&str>,
            &HashMap<String, String>,
            &[String],
            &Mutex<AgyProbeCache>,
        ) -> AgyMonitorSnapshot
        + Send
        + Sync,
>;

pub struct AgyMonitorProvider {
    running: bool,
    local_install: bool,
    last_install_check_secs: i64,
    latest: AgyMonitorSnapshot,
    active_activity: Option<IslandActivity>,
    last_critical_alert: Option<CriticalAlertKey>,
    last_refresh_secs: i64,
    worker: Option<AgyProbeWorker>,
    next_request_id: u64,
    in_flight_request_id: Option<u64>,
    last_probe_config: Option<Arc<AgyProbeConfig>>,
    rate_tracker: ContextRateTracker,
    probe_cache: Arc<Mutex<AgyProbeCache>>,
    #[cfg(test)]
    probe_fn: Option<AgyProbeFn>,
}

impl Default for AgyMonitorProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for AgyMonitorProvider {
    fn drop(&mut self) {
        self.shutdown_worker();
    }
}

impl AgyMonitorProvider {
    pub fn new() -> Self {
        let local_install = has_local_install();
        Self {
            running: false,
            local_install,
            last_install_check_secs: 0,
            latest: AgyMonitorSnapshot {
                has_local_install: local_install,
                ..Default::default()
            },
            active_activity: None,
            last_critical_alert: None,
            last_refresh_secs: 0,
            worker: None,
            next_request_id: 1,
            in_flight_request_id: None,
            last_probe_config: None,
            rate_tracker: ContextRateTracker::default(),
            probe_cache: Arc::new(Mutex::new(AgyProbeCache::default())),
            #[cfg(test)]
            probe_fn: None,
        }
    }

    #[cfg(test)]
    fn with_probe_fn(probe_fn: AgyProbeFn) -> Self {
        let mut provider = Self::new();
        provider.probe_fn = Some(probe_fn);
        provider
    }

    #[cfg(test)]
    fn attach_test_channel(&mut self, rx: Receiver<AgyProbeResponse>, request_id: u64) {
        self.shutdown_worker();
        self.worker = Some(AgyProbeWorker {
            req_tx: None,
            resp_rx: rx,
            handle: None,
        });
        self.in_flight_request_id = Some(request_id);
    }

    fn spawn_worker(&mut self) -> bool {
        let (req_tx, req_rx) = mpsc::channel::<AgyProbeRequest>();
        let (resp_tx, resp_rx) = mpsc::channel::<AgyProbeResponse>();
        #[cfg(test)]
        let probe_fn = self.probe_fn.clone();

        let spawned = std::thread::Builder::new()
            .name("dland-agy-probe".into())
            .spawn(move || {
                let mut config = Arc::new(AgyProbeConfig::default());
                while let Ok(req) = req_rx.recv() {
                    if let Some(updated) = req.config_update {
                        config = updated;
                    }
                    #[cfg(test)]
                    let snapshot = if let Some(custom_probe) = &probe_fn {
                        custom_probe(
                            config.salt.as_deref(),
                            &config.aliases,
                            &config.hidden_keys,
                            &req.probe_cache,
                        )
                    } else {
                        probe_local_agy(
                            config.salt.as_deref(),
                            &config.aliases,
                            &config.hidden_keys,
                            &req.probe_cache,
                        )
                    };
                    #[cfg(not(test))]
                    let snapshot = probe_local_agy(
                        config.salt.as_deref(),
                        &config.aliases,
                        &config.hidden_keys,
                        &req.probe_cache,
                    );
                    if resp_tx
                        .send(AgyProbeResponse {
                            request_id: req.request_id,
                            snapshot,
                        })
                        .is_err()
                    {
                        break;
                    }
                }
            });

        match spawned {
            Ok(handle) => {
                self.worker = Some(AgyProbeWorker {
                    req_tx: Some(req_tx),
                    resp_rx,
                    handle: Some(handle),
                });
                self.last_probe_config = None;
                true
            }
            Err(_) => false,
        }
    }

    fn drain_stale_responses(&mut self) {
        let disconnected = if let Some(worker) = self.worker.as_ref() {
            loop {
                match worker.resp_rx.try_recv() {
                    Ok(_) => continue,
                    Err(mpsc::TryRecvError::Empty) => break false,
                    Err(mpsc::TryRecvError::Disconnected) => break true,
                }
            }
        } else {
            false
        };
        if disconnected {
            self.shutdown_worker();
        }
    }

    fn shutdown_worker(&mut self) {
        if let Some(mut worker) = self.worker.take() {
            drop(worker.req_tx.take());
            if let Some(handle) = worker.handle.take() {
                let _ = handle.join();
            }
        }
        self.in_flight_request_id = None;
        self.last_probe_config = None;
    }

    pub fn has_local_install(&self) -> bool {
        self.local_install
    }

    /// Re-checks whether `~/.gemini/antigravity` now exists (throttled to every 60s unless `force`),
    /// so installing Antigravity while DLAND is running in Auto mode is detected without restart.
    pub fn refresh_local_install_if_due(&mut self, now_unix_secs: i64, force: bool) -> bool {
        if !force
            && now_unix_secs.saturating_sub(self.last_install_check_secs) < INSTALL_REPROBE_SECS
        {
            return false;
        }
        self.last_install_check_secs = now_unix_secs;
        let detected = has_local_install();
        if detected != self.local_install {
            self.local_install = detected;
            self.latest.has_local_install = detected;
            true
        } else {
            false
        }
    }

    pub fn snapshot(&self) -> &AgyMonitorSnapshot {
        &self.latest
    }

    pub fn is_active_run(&self) -> bool {
        self.latest.effective_agent_state() != AgyAgentState::Idle
    }

    /// Applies an externally produced snapshot (used by `poll_updates` and deterministic unit tests).
    pub fn apply_snapshot(&mut self, mut snap: AgyMonitorSnapshot) -> bool {
        self.local_install = snap.has_local_install;
        let conv_key = snap.conversation_key.clone();
        if let Some(ctx) = snap.context_window.as_mut() {
            self.rate_tracker
                .update(conv_key.as_deref(), ctx, snap.sampled_at_ms);
        } else if conv_key.is_none() {
            self.rate_tracker.reset();
        }
        if snap.overall_tone != AgyQuotaTone::Critical {
            self.last_critical_alert = None;
        }
        let changed = !snap.visually_eq(&self.latest);
        self.latest = snap;
        changed
    }

    /// Triggers a non-blocking background read of local AGY quota JSON + read-only SQLite
    /// conversation state when the refresh cadence has elapsed (or `force` is true).
    pub fn maybe_refresh(&mut self, cfg: &AppConfig, now_unix_secs: i64, force: bool) {
        if !cfg.is_provider_enabled("agy_quota", self.local_install) {
            self.in_flight_request_id = None;
            self.drain_stale_responses();
            return;
        }
        if self.in_flight_request_id.is_some() {
            return;
        }
        let interval = if self.latest.is_running {
            ACTIVE_REFRESH_SECS
        } else {
            IDLE_REFRESH_SECS
        };
        if !force && now_unix_secs.saturating_sub(self.last_refresh_secs) < interval {
            return;
        }

        if self.worker.is_none() && !self.spawn_worker() {
            return;
        }

        let config_update = if self
            .last_probe_config
            .as_ref()
            .is_some_and(|cached| cached.matches(cfg))
        {
            None
        } else {
            let updated = Arc::new(AgyProbeConfig::from_app_config(cfg));
            self.last_probe_config = Some(Arc::clone(&updated));
            Some(updated)
        };

        let request_id = self.next_request_id;
        self.next_request_id = self.next_request_id.wrapping_add(1).max(1);

        let sent = self
            .worker
            .as_ref()
            .and_then(|w| w.req_tx.as_ref())
            .is_some_and(|tx| {
                tx.send(AgyProbeRequest {
                    request_id,
                    config_update: config_update.clone(),
                    probe_cache: Arc::clone(&self.probe_cache),
                })
                .is_ok()
            });

        if sent {
            self.last_refresh_secs = now_unix_secs;
            self.in_flight_request_id = Some(request_id);
            return;
        }

        // Worker exited unexpectedly: respawn once and send full config.
        self.shutdown_worker();
        if !self.spawn_worker() {
            return;
        }
        let updated = Arc::new(AgyProbeConfig::from_app_config(cfg));
        self.last_probe_config = Some(Arc::clone(&updated));
        if self
            .worker
            .as_ref()
            .and_then(|w| w.req_tx.as_ref())
            .is_some_and(|tx| {
                tx.send(AgyProbeRequest {
                    request_id,
                    config_update: Some(updated),
                    probe_cache: Arc::clone(&self.probe_cache),
                })
                .is_ok()
            })
        {
            self.last_refresh_secs = now_unix_secs;
            self.in_flight_request_id = Some(request_id);
        }
    }

    /// Drains any completed background probe and updates context rate tracking.
    /// Returns `true` when the visual snapshot changed.
    pub fn poll_updates(&mut self) -> bool {
        let Some(expected_id) = self.in_flight_request_id else {
            self.drain_stale_responses();
            return false;
        };
        let Some(worker) = self.worker.as_ref() else {
            self.in_flight_request_id = None;
            return false;
        };
        loop {
            match worker.resp_rx.try_recv() {
                Ok(resp) => {
                    if resp.request_id == expected_id {
                        self.in_flight_request_id = None;
                        return self.apply_snapshot(resp.snapshot);
                    }
                    // Discard stale result from a prior cancelled/cleared probe.
                }
                Err(mpsc::TryRecvError::Empty) => return false,
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.shutdown_worker();
                    return false;
                }
            }
        }
    }

    pub fn clear(&mut self) {
        self.in_flight_request_id = None;
        self.drain_stale_responses();
        self.active_activity = None;
        self.last_critical_alert = None;
        self.last_refresh_secs = 0;
        self.rate_tracker.reset();
        self.probe_cache = Arc::new(Mutex::new(AgyProbeCache::default()));
        self.latest = AgyMonitorSnapshot {
            has_local_install: self.local_install,
            ..Default::default()
        };
    }

    /// Builds a persistent live activity pill while AGY is actively running or waiting for user confirmation.
    pub fn to_running_activity(&mut self, lang: UiLanguage) -> Option<IslandActivity> {
        let snap = &self.latest;
        let state = snap.effective_agent_state();
        if state == AgyAgentState::Idle {
            self.active_activity = None;
            return None;
        }

        let model_short = snap
            .active_model_name
            .as_deref()
            .map(shorten_model_name)
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| "AGY".into());
        let mut act = IslandActivity::new("agy:run", "agy_quota", model_short);
        act.priority = ActivityPriority::Normal;
        act.glyph = "\u{E9D9}".into();
        act.payload = ActivityPayload::AgyQuota;

        if state == AgyAgentState::WaitingForUser {
            let wait_lbl = match lang {
                UiLanguage::Zh => "待你确认",
                UiLanguage::En => "Waiting",
            };
            act.subtitle = Some(
                if let Some(cl) = snap.checklist.filter(|c| c.has_valid_progress()) {
                    format!("{wait_lbl} · {}/{}", cl.done, cl.total)
                } else {
                    wait_lbl.into()
                },
            );
            act.accent_color = Some(Rgba::rgb(0xFF, 0xD6, 0x0A));
            self.active_activity = Some(act.clone());
            return Some(act);
        }

        if let Some(cl) = snap.checklist.filter(|c| c.has_valid_progress()) {
            act.subtitle = Some(format!(
                "{}/{} · {}%",
                cl.done,
                cl.total,
                cl.strict_percent()
            ));
            act.progress = Some((cl.strict_percent() as f64 / 100.0).clamp(0.0, 1.0));
        } else if let Some(ctx) = snap.context_window.as_ref().filter(|c| c.is_valid()) {
            let pct = (ctx.usage_fraction() * 100.0).round() as i32;
            act.subtitle = Some(format!(
                "{} / {} ({pct}%)",
                format_tokens(ctx.used_tokens),
                format_tokens(ctx.max_context_tokens)
            ));
            act.progress = Some(ctx.usage_fraction().clamp(0.0, 1.0));
            act.accent_color = Some(match ctx.tone() {
                AgyContextTone::Critical => Rgba::rgb(0xFF, 0x45, 0x3A),
                AgyContextTone::Warning => Rgba::rgb(0xFF, 0xD6, 0x0A),
                _ => Rgba::rgb(0x38, 0xBD, 0xF8),
            });
        } else {
            act.subtitle = Some(match lang {
                UiLanguage::Zh => "运行中".into(),
                UiLanguage::En => "Running".into(),
            });
            act.accent_color = Some(Rgba::rgb(0x38, 0xBD, 0xF8));
        }
        self.active_activity = Some(act.clone());
        Some(act)
    }

    /// Emits a one-shot edge-triggered transient alert (`auto_dismiss_after_ms = Some(8_000)`)
    /// when quota enters `Critical`, preventing hours-long pill hijacking over Music/Clock.
    pub fn take_critical_alert(&mut self, lang: UiLanguage) -> Option<IslandActivity> {
        let snap = &self.latest;
        if snap.overall_tone != AgyQuotaTone::Critical {
            self.last_critical_alert = None;
            return None;
        }
        let frac = snap.lowest_fraction?;
        let pool_name = snap
            .lowest_pool_short_name
            .clone()
            .unwrap_or_else(|| "AGY".into());
        let reset_time_ms = snap.active_account().and_then(|acc| {
            acc.pools
                .iter()
                .filter(|p| p.short_name == pool_name)
                .flat_map(|p| p.window_5h.iter().chain(p.window_weekly.iter()))
                .min_by(|a, b| a.effective_fraction.total_cmp(&b.effective_fraction))
                .and_then(|w| w.reset_time_ms)
        });
        let key = CriticalAlertKey {
            account_key: snap.active_account_key.clone().unwrap_or_default(),
            pool_short_name: pool_name.clone(),
            reset_time_ms,
        };
        if self.last_critical_alert.as_ref() == Some(&key) {
            return None;
        }
        self.last_critical_alert = Some(key);

        let pct = (frac * 100.0).round() as i32;
        let title = match lang {
            UiLanguage::Zh => format!("AGY {pool_name} 仅剩 {pct}%"),
            UiLanguage::En => format!("AGY {pool_name} {pct}% left"),
        };
        let mut act = IslandActivity::new("agy:low", "agy_alert", title);
        act.priority = ActivityPriority::High;
        act.glyph = "\u{E9D9}".into();
        act.payload = ActivityPayload::AgyQuota;
        act.accent_color = Some(Rgba::rgb(0xFF, 0x45, 0x3A));
        act.progress = Some(frac.clamp(0.0, 1.0));
        act.wants_main_slot = true;
        act.auto_dismiss_after_ms = Some(CRITICAL_ALERT_DURATION_MS);
        Some(act)
    }

    /// Convenience helper returning either the live running activity or a one-shot critical alert.
    pub fn to_activity(&mut self, lang: UiLanguage) -> Option<IslandActivity> {
        self.to_running_activity(lang)
            .or_else(|| self.take_critical_alert(lang))
    }
}

impl IslandProvider for AgyMonitorProvider {
    fn id(&self) -> &'static str {
        "agy_quota"
    }

    fn start(&mut self) {
        self.running = true;
    }

    fn stop(&mut self) {
        self.running = false;
        self.in_flight_request_id = None;
        self.drain_stale_responses();
    }

    fn peek(&self) -> Option<IslandActivity> {
        self.active_activity.clone()
    }
}

fn unix_now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |d| d.as_millis() as i64)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct FileFingerprint {
    modified_ms: i64,
    byte_len: u64,
}

fn fingerprint_from_metadata(meta: &std::fs::Metadata) -> Option<FileFingerprint> {
    let modified_ms = meta
        .modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_millis() as i64)?;
    Some(FileFingerprint {
        modified_ms,
        byte_len: meta.len(),
    })
}

fn file_fingerprint(path: &Path) -> Option<FileFingerprint> {
    let meta = std::fs::metadata(path).ok()?;
    fingerprint_from_metadata(&meta)
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct QuotaCacheKey {
    fingerprints: [(Option<FileFingerprint>, Option<FileFingerprint>); 2],
    salt: Option<String>,
    aliases: HashMap<String, String>,
    hidden_keys: Vec<String>,
}

impl QuotaCacheKey {
    fn matches(
        &self,
        fingerprints: &[(Option<FileFingerprint>, Option<FileFingerprint>); 2],
        salt: Option<&str>,
        aliases: &HashMap<String, String>,
        hidden_keys: &[String],
    ) -> bool {
        &self.fingerprints == fingerprints
            && self.salt.as_deref() == salt
            && &self.aliases == aliases
            && self.hidden_keys.as_slice() == hidden_keys
    }
}

#[derive(Debug, Clone)]
struct CachedQuotaResult {
    accounts: Vec<AgyAccountQuota>,
    active_account_key: Option<String>,
    overall_tone: AgyQuotaTone,
    lowest_pool_short_name: Option<String>,
    lowest_fraction: Option<f64>,
    earliest_pending_reset_ms: Option<i64>,
}

#[derive(Debug, Clone)]
struct QuotaCacheEntry {
    key: QuotaCacheKey,
    result: CachedQuotaResult,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[cfg_attr(not(any(windows, test)), allow(dead_code))]
struct ConversationCacheKey {
    db: FileFingerprint,
    wal: Option<FileFingerprint>,
}

#[derive(Debug, Clone, Default)]
#[cfg_attr(not(any(windows, test)), allow(dead_code))]
struct RawConversationRead {
    conversation_key: Option<String>,
    last_step_status: Option<i32>,
    model_name: Option<String>,
    context_window: Option<AgyContextWindowSnapshot>,
    latest_generation: Option<AgyLatestGenerationStats>,
    session_stats: Option<AgySessionStats>,
    checklist: Option<AgyTaskChecklistProgress>,
    checklist_loaded: bool,
    immutable_checked: bool,
}

#[derive(Debug, Clone)]
#[cfg_attr(not(any(windows, test)), allow(dead_code))]
struct CachedConversationEntry {
    key: ConversationCacheKey,
    data: Option<RawConversationRead>,
    immutable_checked: bool,
}

#[derive(Debug, Default)]
struct AgyProbeCache {
    quota: Option<QuotaCacheEntry>,
    conversations: HashMap<PathBuf, CachedConversationEntry>,
}

impl AgyProbeCache {
    fn clear(&mut self) {
        self.quota = None;
        self.conversations.clear();
    }
}

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
#[cfg_attr(not(test), allow(dead_code))]
struct ProbeStats {
    json_reads: usize,
    json_parses: usize,
    db_opens: usize,
}

fn earliest_pending_reset_ms(accounts: &[AgyAccountQuota]) -> Option<i64> {
    accounts
        .iter()
        .flat_map(|acc| acc.pools.iter())
        .flat_map(|p| {
            [p.window_5h.as_ref(), p.window_weekly.as_ref()]
                .into_iter()
                .flatten()
        })
        .filter(|w| !w.is_reset)
        .filter_map(|w| w.reset_time_ms.filter(|&rt| w.last_sample_at_ms < rt))
        .min()
}

fn probe_quota_sources_with_cache(
    source_dirs: &[PathBuf; 2],
    now_ms: i64,
    salt: Option<&str>,
    aliases: &HashMap<String, String>,
    hidden_keys: &[String],
    cache: &mut AgyProbeCache,
    stats: &mut ProbeStats,
) -> CachedQuotaResult {
    let paths = [
        (
            source_dirs[0].join("quota-samples.json"),
            source_dirs[0].join("account-timeline.json"),
        ),
        (
            source_dirs[1].join("quota-samples.json"),
            source_dirs[1].join("account-timeline.json"),
        ),
    ];
    let fingerprints = [
        (file_fingerprint(&paths[0].0), file_fingerprint(&paths[0].1)),
        (file_fingerprint(&paths[1].0), file_fingerprint(&paths[1].1)),
    ];

    if let Some(entry) = cache.quota.as_ref()
        && entry.key.matches(&fingerprints, salt, aliases, hidden_keys)
        && entry
            .result
            .earliest_pending_reset_ms
            .is_none_or(|rt| now_ms < rt)
    {
        return entry.result.clone();
    }

    let mut loaded_texts: Vec<(String, Option<String>)> = Vec::new();
    for (idx, (q_path, t_path)) in paths.iter().enumerate() {
        if fingerprints[idx].0.is_some()
            && let Ok(q_txt) = std::fs::read_to_string(q_path)
        {
            stats.json_reads += 1;
            let t_txt = if fingerprints[idx].1.is_some() {
                match std::fs::read_to_string(t_path) {
                    Ok(txt) => {
                        stats.json_reads += 1;
                        Some(txt)
                    }
                    Err(_) => None,
                }
            } else {
                None
            };
            loaded_texts.push((q_txt, t_txt));
        }
    }

    let result = if loaded_texts.is_empty() {
        CachedQuotaResult {
            accounts: Vec::new(),
            active_account_key: None,
            overall_tone: AgyQuotaTone::Unknown,
            lowest_pool_short_name: None,
            lowest_fraction: None,
            earliest_pending_reset_ms: None,
        }
    } else {
        stats.json_parses += 1;
        let borrowed: Vec<(&str, Option<&str>)> = loaded_texts
            .iter()
            .map(|(q, t)| (q.as_str(), t.as_deref()))
            .collect();
        let (accounts, active_account_key, overall_tone, lowest_pool_short_name, lowest_fraction) =
            parse_merged_quota_sources(&borrowed, now_ms, salt, aliases, hidden_keys);
        let earliest_pending_reset_ms = earliest_pending_reset_ms(&accounts);
        CachedQuotaResult {
            accounts,
            active_account_key,
            overall_tone,
            lowest_pool_short_name,
            lowest_fraction,
            earliest_pending_reset_ms,
        }
    };

    cache.quota = Some(QuotaCacheEntry {
        key: QuotaCacheKey {
            fingerprints,
            salt: salt.map(ToString::to_string),
            aliases: aliases.clone(),
            hidden_keys: hidden_keys.to_vec(),
        },
        result: result.clone(),
    });
    result
}

#[cfg_attr(not(any(windows, test)), allow(dead_code))]
fn is_running_step_status(status: Option<i32>) -> bool {
    // Antigravity Cortex step statuses: 1=PENDING/QUEUED, 2=RUNNING, 7=WAITING_FOR_USER, 8=GENERATING
    matches!(status, Some(1 | 2 | 8))
}

#[cfg_attr(not(any(windows, test)), allow(dead_code))]
fn classify_agent_state(eff_ms: i64, now_ms: i64, last_step_status: Option<i32>) -> AgyAgentState {
    let age_ms = now_ms.saturating_sub(eff_ms);
    if age_ms <= WAL_FRESHNESS_WINDOW_MS && is_running_step_status(last_step_status) {
        AgyAgentState::Running
    } else if age_ms <= WAITING_FRESHNESS_WINDOW_MS && last_step_status == Some(7) {
        AgyAgentState::WaitingForUser
    } else {
        AgyAgentState::Idle
    }
}

#[cfg_attr(not(any(windows, test)), allow(dead_code))]
fn evaluate_checklist_step_row(
    step_idx: i32,
    metadata: &[u8],
    payload: &[u8],
) -> Option<Option<AgyTaskChecklistProgress>> {
    if !is_update_steps_tool_metadata(metadata) || payload.is_empty() {
        return None;
    }
    let json_bytes = extract_update_steps_json(payload)?;
    match parse_checklist_steps_json(json_bytes, step_idx) {
        ChecklistParseOutcome::ExplicitEmpty => Some(None),
        ChecklistParseOutcome::Valid(progress) => Some(Some(progress)),
        ChecklistParseOutcome::Invalid => None,
    }
}

#[derive(Debug)]
#[cfg_attr(not(any(windows, test)), allow(dead_code))]
struct ConversationCandidate {
    eff_ms: i64,
    path: PathBuf,
    key: ConversationCacheKey,
    activity_fresh: bool,
}

#[cfg_attr(not(any(windows, test)), allow(dead_code))]
fn scan_conversation_candidates(
    dir: &Path,
    now_ms: i64,
) -> Option<(Vec<ConversationCandidate>, HashSet<PathBuf>)> {
    let rd = std::fs::read_dir(dir).ok()?;
    let mut dbs: Vec<(String, PathBuf, FileFingerprint)> = Vec::new();
    let mut wal_fps: HashMap<String, FileFingerprint> = HashMap::new();
    let mut live_paths: HashSet<PathBuf> = HashSet::new();

    for entry in rd.flatten() {
        let file_name = entry.file_name();
        let Some(name) = file_name.to_str() else {
            continue;
        };
        if name.ends_with(".db") {
            let path = entry.path();
            let db_fp = entry
                .metadata()
                .ok()
                .or_else(|| std::fs::metadata(&path).ok())
                .and_then(|m| fingerprint_from_metadata(&m));
            if let Some(fp) = db_fp {
                live_paths.insert(path.clone());
                dbs.push((name.to_string(), path, fp));
            }
        } else if let Some(db_name) = name.strip_suffix("-wal")
            && db_name.ends_with(".db")
        {
            let wal_fp = entry
                .metadata()
                .ok()
                .or_else(|| std::fs::metadata(entry.path()).ok())
                .and_then(|m| fingerprint_from_metadata(&m));
            if let Some(fp) = wal_fp {
                wal_fps.insert(db_name.to_string(), fp);
            }
        }
    }

    let mut candidates: Vec<ConversationCandidate> = Vec::with_capacity(dbs.len());
    for (db_name, path, db_fp) in dbs {
        let wal_fp = wal_fps.get(&db_name).copied();
        let eff_ms = db_fp.modified_ms.max(wal_fp.map_or(0, |w| w.modified_ms));
        if eff_ms > 0 {
            let activity_fresh = now_ms.saturating_sub(eff_ms) <= WAL_FRESHNESS_WINDOW_MS;
            candidates.push(ConversationCandidate {
                eff_ms,
                path,
                key: ConversationCacheKey {
                    db: db_fp,
                    wal: wal_fp,
                },
                activity_fresh,
            });
        }
    }
    candidates.sort_by(|a, b| b.eff_ms.cmp(&a.eff_ms).then_with(|| a.path.cmp(&b.path)));
    Some((candidates, live_paths))
}

#[cfg_attr(not(any(windows, test)), allow(dead_code))]
fn probe_conversations_dir_with_reader<F>(
    dir: &Path,
    now_ms: i64,
    cache: &mut HashMap<PathBuf, CachedConversationEntry>,
    stats: &mut ProbeStats,
    mut reader: F,
) -> ConversationProbeResult
where
    F: FnMut(&Path, bool) -> Option<RawConversationRead>,
{
    let Some((candidates, live_paths)) = scan_conversation_candidates(dir, now_ms) else {
        cache.clear();
        return ConversationProbeResult::default();
    };
    cache.retain(|path, _| live_paths.contains(path));

    let mut best_running: Option<ConversationProbeResult> = None;
    let mut best_waiting: Option<ConversationProbeResult> = None;
    let mut fallback: Option<ConversationProbeResult> = None;
    let mut active_session_count = 0u32;

    for cand in candidates.into_iter().take(4) {
        // Once we already have a Running session, skip older candidates that are outside
        // the waiting freshness window so we never open cold idle DBs unnecessarily.
        if best_running.is_some()
            && now_ms.saturating_sub(cand.eff_ms) > WAITING_FRESHNESS_WINDOW_MS
        {
            break;
        }

        let cached_hit = cache.get(&cand.path).and_then(|entry| {
            if entry.key != cand.key {
                return None;
            }
            match &entry.data {
                Some(raw) => {
                    let agent_state =
                        classify_agent_state(cand.eff_ms, now_ms, raw.last_step_status);
                    let is_running = agent_state == AgyAgentState::Running;
                    if agent_state != AgyAgentState::Idle && !raw.checklist_loaded {
                        return None;
                    }
                    if !cand.activity_fresh
                        && raw.model_name.is_none()
                        && raw.context_window.is_none()
                        && !raw.immutable_checked
                    {
                        return None;
                    }
                    Some(Some(ConversationProbeResult {
                        conversation_key: raw.conversation_key.clone(),
                        is_running,
                        agent_state,
                        model_name: raw.model_name.clone(),
                        context_window: raw.context_window.clone(),
                        latest_generation: raw.latest_generation.clone(),
                        session_stats: raw.session_stats.clone(),
                        checklist: raw.checklist,
                        last_activity_ms: Some(cand.eff_ms),
                        active_session_count: 0,
                    }))
                }
                None => {
                    if !cand.activity_fresh && !entry.immutable_checked {
                        None
                    } else {
                        Some(None)
                    }
                }
            }
        });

        let probed = match cached_hit {
            Some(result) => result,
            None => {
                stats.db_opens += 1;
                let raw = reader(&cand.path, cand.activity_fresh);
                let result = raw.as_ref().map(|r| {
                    let agent_state = classify_agent_state(cand.eff_ms, now_ms, r.last_step_status);
                    let is_running = agent_state == AgyAgentState::Running;
                    ConversationProbeResult {
                        conversation_key: r.conversation_key.clone(),
                        is_running,
                        agent_state,
                        model_name: r.model_name.clone(),
                        context_window: r.context_window.clone(),
                        latest_generation: r.latest_generation.clone(),
                        session_stats: r.session_stats.clone(),
                        checklist: r.checklist,
                        last_activity_ms: Some(cand.eff_ms),
                        active_session_count: 0,
                    }
                });
                let immutable_checked = raw
                    .as_ref()
                    .map_or(!cand.activity_fresh, |r| r.immutable_checked);
                cache.insert(
                    cand.path,
                    CachedConversationEntry {
                        key: cand.key,
                        data: raw,
                        immutable_checked,
                    },
                );
                result
            }
        };

        if let Some(res) = probed {
            if res.agent_state != AgyAgentState::Idle {
                active_session_count = active_session_count.saturating_add(1);
            }
            match res.agent_state {
                AgyAgentState::Running if best_running.is_none() => {
                    best_running = Some(res);
                }
                AgyAgentState::WaitingForUser if best_waiting.is_none() => {
                    best_waiting = Some(res);
                }
                _ => {
                    let has_useful_data = res.context_window.is_some()
                        || res.model_name.is_some()
                        || res.session_stats.as_ref().is_some_and(|s| s.has_any())
                        || res.checklist.is_some();
                    if fallback.is_none() && has_useful_data {
                        fallback = Some(res);
                    }
                }
            }
        }
    }

    let mut chosen = best_running
        .or(best_waiting)
        .or(fallback)
        .unwrap_or_default();
    chosen.active_session_count = active_session_count;
    chosen
}

fn probe_local_agy(
    salt: Option<&str>,
    aliases: &HashMap<String, String>,
    hidden_keys: &[String],
    probe_cache: &Mutex<AgyProbeCache>,
) -> AgyMonitorSnapshot {
    let now_ms = unix_now_ms();
    let Some(profile) = default_user_profile_dir() else {
        return AgyMonitorSnapshot {
            sampled_at_ms: now_ms,
            ..Default::default()
        };
    };
    let mut cache = probe_cache
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let mut stats = ProbeStats::default();
    probe_local_agy_in(
        &profile,
        now_ms,
        salt,
        aliases,
        hidden_keys,
        &mut cache,
        &mut stats,
    )
}

fn probe_local_agy_in(
    profile: &Path,
    now_ms: i64,
    salt: Option<&str>,
    aliases: &HashMap<String, String>,
    hidden_keys: &[String],
    cache: &mut AgyProbeCache,
    stats: &mut ProbeStats,
) -> AgyMonitorSnapshot {
    let installed = has_local_install_in(profile);
    if !installed {
        cache.clear();
        return AgyMonitorSnapshot {
            has_local_install: false,
            sampled_at_ms: now_ms,
            ..Default::default()
        };
    }

    let agy_root = profile.join(".gemini").join("antigravity");
    let source_dirs = [
        agy_root.join("plugin_data").join("shima-quota-sync"),
        agy_root.join("plugin_data").join("agy-powertools"),
    ];
    let quota = probe_quota_sources_with_cache(
        &source_dirs,
        now_ms,
        salt,
        aliases,
        hidden_keys,
        cache,
        stats,
    );

    #[cfg(windows)]
    let conv_probe = win32::probe_conversations_dir(
        &agy_root.join("conversations"),
        now_ms,
        &mut cache.conversations,
        stats,
    );
    #[cfg(not(windows))]
    let conv_probe = ConversationProbeResult::default();

    AgyMonitorSnapshot {
        has_local_install: true,
        accounts: quota.accounts,
        active_account_key: quota.active_account_key,
        overall_tone: quota.overall_tone,
        lowest_pool_short_name: quota.lowest_pool_short_name,
        lowest_fraction: quota.lowest_fraction,
        is_running: conv_probe.is_running,
        agent_state: conv_probe.agent_state,
        active_model_name: conv_probe.model_name,
        conversation_key: conv_probe.conversation_key,
        context_window: conv_probe.context_window,
        latest_generation: conv_probe.latest_generation,
        session_stats: conv_probe.session_stats,
        checklist: conv_probe.checklist,
        last_activity_ms: conv_probe.last_activity_ms,
        active_session_count: conv_probe.active_session_count,
        sampled_at_ms: now_ms,
    }
}

#[derive(Debug, Default)]
struct ConversationProbeResult {
    conversation_key: Option<String>,
    is_running: bool,
    agent_state: AgyAgentState,
    model_name: Option<String>,
    context_window: Option<AgyContextWindowSnapshot>,
    latest_generation: Option<AgyLatestGenerationStats>,
    session_stats: Option<AgySessionStats>,
    checklist: Option<AgyTaskChecklistProgress>,
    last_activity_ms: Option<i64>,
    active_session_count: u32,
}

/// Formats a local filesystem path (standard drive, `\\?\` verbatim, `\\server\share` / `\\?\UNC\`
/// UNC, or POSIX) into a valid SQLite `file:` URI with `?immutable=1` and UTF-8 percent-encoding.
pub fn format_sqlite_immutable_uri(raw: &str) -> Option<String> {
    if raw.is_empty() || raw.as_bytes().contains(&0) {
        return None;
    }
    let (prefix, body) = if let Some(rest) = raw
        .strip_prefix(r"\\?\UNC\")
        .or_else(|| raw.strip_prefix(r"\\?\unc\"))
    {
        ("file://", rest)
    } else if let Some(rest) = raw.strip_prefix(r"\\?\") {
        ("file:///", rest)
    } else if let Some(rest) = raw.strip_prefix(r"\\") {
        ("file://", rest)
    } else if let Some(rest) = raw.strip_prefix('/') {
        ("file:///", rest)
    } else {
        ("file:///", raw)
    };
    if body.is_empty() {
        return None;
    }
    let mut uri = String::with_capacity(prefix.len() + body.len() * 2 + 16);
    uri.push_str(prefix);
    for &b in body.as_bytes() {
        match b {
            b'\\' => uri.push('/'),
            b'?' | b'#' | b'%' | b' ' | 0x80..=0xFF => {
                use std::fmt::Write;
                let _ = write!(uri, "%{b:02X}");
            }
            _ => uri.push(char::from(b)),
        }
    }
    uri.push_str("?immutable=1");
    Some(uri)
}

// ============================================================================
// Windows built-in `winsqlite3.dll` read-only conversation DB reader
// ============================================================================

#[cfg(windows)]
mod win32 {
    use std::collections::HashMap;
    use std::ffi::{CStr, CString, c_char, c_int, c_void};
    use std::path::{Path, PathBuf};
    use std::sync::OnceLock;

    use dland_core::agy::{
        AgyContextWindowSnapshot, AgyLatestGenerationStats, AgySessionStats,
        AgyTaskChecklistProgress,
    };
    use windows::Win32::Foundation::FreeLibrary;
    use windows::Win32::System::LibraryLoader::{
        GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW,
    };
    use windows::core::{s, w};

    use super::{
        AggregatedGenerations, CHECKLIST_CONSOLIDATED_SQL, CHECKLIST_TURN_START_SQL,
        CachedConversationEntry, ConversationProbeResult, GEN_BLOBS_SQL, GEN_COUNT_SQL, ProbeStats,
        RawConversationRead, STEPS_STATS_SQL, aggregate_generation_blobs,
        evaluate_checklist_step_row, format_sqlite_immutable_uri, hash_opaque_account_key,
        is_update_steps_tool_metadata, probe_conversations_dir_with_reader,
    };

    const SQLITE_OK: c_int = 0;
    const SQLITE_ROW: c_int = 100;
    const SQLITE_NULL: c_int = 5;
    const SQLITE_OPEN_READONLY: c_int = 0x0000_0001;
    const SQLITE_OPEN_URI: c_int = 0x0000_0040;

    type OpenV2Fn =
        unsafe extern "system" fn(*const c_char, *mut *mut c_void, c_int, *const c_char) -> c_int;
    type CloseV2Fn = unsafe extern "system" fn(*mut c_void) -> c_int;
    type ExecFn = unsafe extern "system" fn(
        *mut c_void,
        *const c_char,
        *mut c_void,
        *mut c_void,
        *mut *mut c_char,
    ) -> c_int;
    type FreeFn = unsafe extern "system" fn(*mut c_void);
    type PrepareV2Fn = unsafe extern "system" fn(
        *mut c_void,
        *const c_char,
        c_int,
        *mut *mut c_void,
        *mut *const c_char,
    ) -> c_int;
    type BindIntFn = unsafe extern "system" fn(*mut c_void, c_int, c_int) -> c_int;
    type StepFn = unsafe extern "system" fn(*mut c_void) -> c_int;
    type FinalizeFn = unsafe extern "system" fn(*mut c_void) -> c_int;
    type ColumnTypeFn = unsafe extern "system" fn(*mut c_void, c_int) -> c_int;
    type ColumnIntFn = unsafe extern "system" fn(*mut c_void, c_int) -> c_int;
    type ColumnBlobFn = unsafe extern "system" fn(*mut c_void, c_int) -> *const c_void;
    type ColumnBytesFn = unsafe extern "system" fn(*mut c_void, c_int) -> c_int;

    #[derive(Clone, Copy)]
    struct WinSqliteApi {
        open_v2: OpenV2Fn,
        close_v2: CloseV2Fn,
        exec: ExecFn,
        free: FreeFn,
        prepare_v2: PrepareV2Fn,
        bind_int: BindIntFn,
        step: StepFn,
        finalize: FinalizeFn,
        column_type: ColumnTypeFn,
        column_int: ColumnIntFn,
        column_blob: ColumnBlobFn,
        column_bytes: ColumnBytesFn,
    }

    /// Process-pinned handle to Windows' built-in `winsqlite3.dll` (zero external SQLite crate).
    static WINSQLITE3: OnceLock<Option<WinSqliteApi>> = OnceLock::new();

    fn load_winsqlite3() -> Option<&'static WinSqliteApi> {
        WINSQLITE3
            .get_or_init(|| {
                let Ok(hmod) = (unsafe {
                    LoadLibraryExW(w!("winsqlite3.dll"), None, LOAD_LIBRARY_SEARCH_SYSTEM32)
                }) else {
                    return None;
                };
                macro_rules! sym {
                    ($name:literal, $ty:ty) => {{
                        let Some(p) = (unsafe { GetProcAddress(hmod, s!($name)) }) else {
                            unsafe {
                                let _ = FreeLibrary(hmod);
                            }
                            return None;
                        };
                        unsafe {
                            std::mem::transmute::<unsafe extern "system" fn() -> isize, $ty>(p)
                        }
                    }};
                }
                Some(WinSqliteApi {
                    open_v2: sym!("sqlite3_open_v2", OpenV2Fn),
                    close_v2: sym!("sqlite3_close_v2", CloseV2Fn),
                    exec: sym!("sqlite3_exec", ExecFn),
                    free: sym!("sqlite3_free", FreeFn),
                    prepare_v2: sym!("sqlite3_prepare_v2", PrepareV2Fn),
                    bind_int: sym!("sqlite3_bind_int", BindIntFn),
                    step: sym!("sqlite3_step", StepFn),
                    finalize: sym!("sqlite3_finalize", FinalizeFn),
                    column_type: sym!("sqlite3_column_type", ColumnTypeFn),
                    column_int: sym!("sqlite3_column_int", ColumnIntFn),
                    column_blob: sym!("sqlite3_column_blob", ColumnBlobFn),
                    column_bytes: sym!("sqlite3_column_bytes", ColumnBytesFn),
                })
            })
            .as_ref()
    }

    struct DbGuard {
        api: &'static WinSqliteApi,
        db: *mut c_void,
    }
    impl Drop for DbGuard {
        fn drop(&mut self) {
            if !self.db.is_null() {
                unsafe { (self.api.close_v2)(self.db) };
            }
        }
    }

    struct StmtGuard {
        api: &'static WinSqliteApi,
        stmt: *mut c_void,
    }
    impl Drop for StmtGuard {
        fn drop(&mut self) {
            if !self.stmt.is_null() {
                unsafe { (self.api.finalize)(self.stmt) };
            }
        }
    }

    fn with_suffix(path: &Path, suffix: &str) -> PathBuf {
        let mut os = path.as_os_str().to_os_string();
        os.push(suffix);
        PathBuf::from(os)
    }

    fn build_immutable_uri(path: &Path) -> Option<CString> {
        let uri = format_sqlite_immutable_uri(path.to_str()?)?;
        CString::new(uri).ok()
    }

    pub(super) fn probe_conversations_dir(
        dir: &Path,
        now_ms: i64,
        cache: &mut HashMap<PathBuf, CachedConversationEntry>,
        stats: &mut ProbeStats,
    ) -> ConversationProbeResult {
        let Some(api) = load_winsqlite3() else {
            return ConversationProbeResult::default();
        };
        probe_conversations_dir_with_reader(dir, now_ms, cache, stats, |db_path, activity_fresh| {
            read_single_conversation(api, db_path, activity_fresh)
        })
    }

    fn open_db_readonly(
        api: &'static WinSqliteApi,
        target: &CStr,
        flags: c_int,
    ) -> Option<DbGuard> {
        let mut db_ptr = std::ptr::null_mut();
        let rc = unsafe { (api.open_v2)(target.as_ptr(), &mut db_ptr, flags, std::ptr::null()) };
        if rc != SQLITE_OK || db_ptr.is_null() {
            if !db_ptr.is_null() {
                unsafe { (api.close_v2)(db_ptr) };
            }
            return None;
        }
        let db = DbGuard { api, db: db_ptr };
        let pragma = c"PRAGMA query_only=ON; PRAGMA busy_timeout=150; PRAGMA cache_size=-512;";
        let mut err_ptr: *mut c_char = std::ptr::null_mut();
        let _ = unsafe {
            (api.exec)(
                db.db,
                pragma.as_ptr(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                &mut err_ptr,
            )
        };
        if !err_ptr.is_null() {
            unsafe { (api.free)(err_ptr.cast()) };
        }
        Some(db)
    }

    fn read_single_conversation(
        api: &'static WinSqliteApi,
        db_path: &Path,
        activity_fresh: bool,
    ) -> Option<RawConversationRead> {
        let conv_key = db_path
            .file_name()
            .and_then(|n| n.to_str())
            .map(|n| hash_opaque_account_key(n, Some("dland-agy-conv")))
            .filter(|s| !s.is_empty());

        let mut opened_any = false;
        let mut last_step_status = None;
        let mut model_name = None;
        let mut context_window = None;
        let mut latest_generation = None;
        let mut session_stats = None;
        let mut checklist = None;
        let mut checklist_loaded = false;
        let mut immutable_checked = false;

        // Scope the normal read-only handle so it is fully closed before any `immutable=1`
        // fallback opens the same file, and allow open failures to fall through to the fallback.
        if let Ok(path_c) = CString::new(db_path.to_string_lossy().as_bytes())
            && let Some(db) = open_db_readonly(api, &path_c, SQLITE_OPEN_READONLY)
        {
            opened_any = true;
            last_step_status = query_last_step_status(api, db.db);
            let (m, c, lg, stats) = query_generation_and_session_stats(api, db.db);
            model_name = m;
            context_window = c;
            latest_generation = lg;
            session_stats = stats;
            checklist = query_latest_checklist(api, db.db);
            checklist_loaded = true;
        }

        // When an uncheckpointed WAL DB lost its `-shm` file (e.g. after a crash),
        // retry strictly read-only with `immutable=1` for idle snapshots so context still loads.
        if !activity_fresh && model_name.is_none() && context_window.is_none() {
            immutable_checked = true;
            if !with_suffix(db_path, "-shm").exists()
                && let Some(uri_c) = build_immutable_uri(db_path)
                && let Some(imm_db) =
                    open_db_readonly(api, &uri_c, SQLITE_OPEN_READONLY | SQLITE_OPEN_URI)
            {
                opened_any = true;
                let (m, c, lg, stats) = query_generation_and_session_stats(api, imm_db.db);
                model_name = m;
                context_window = c;
                latest_generation = lg;
                session_stats = stats;
                if checklist.is_none() {
                    checklist = query_latest_checklist(api, imm_db.db);
                    checklist_loaded = true;
                }
            }
        }

        if !opened_any {
            return None;
        }

        Some(RawConversationRead {
            conversation_key: conv_key,
            last_step_status,
            model_name,
            context_window,
            latest_generation,
            session_stats,
            checklist,
            checklist_loaded,
            immutable_checked,
        })
    }

    fn prepare(api: &'static WinSqliteApi, db: *mut c_void, sql: &CStr) -> Option<StmtGuard> {
        let mut stmt = std::ptr::null_mut();
        let rc = unsafe { (api.prepare_v2)(db, sql.as_ptr(), -1, &mut stmt, std::ptr::null_mut()) };
        if rc == SQLITE_OK && !stmt.is_null() {
            Some(StmtGuard { api, stmt })
        } else {
            if !stmt.is_null() {
                unsafe { (api.finalize)(stmt) };
            }
            None
        }
    }

    fn query_last_step_status(api: &'static WinSqliteApi, db: *mut c_void) -> Option<c_int> {
        let stmt = prepare(
            api,
            db,
            c"SELECT status FROM steps ORDER BY idx DESC LIMIT 1",
        )?;
        if unsafe { (api.step)(stmt.stmt) } == SQLITE_ROW
            && unsafe { (api.column_type)(stmt.stmt, 0) } != SQLITE_NULL
        {
            Some(unsafe { (api.column_int)(stmt.stmt, 0) })
        } else {
            None
        }
    }

    fn query_steps_stats(api: &'static WinSqliteApi, db: *mut c_void) -> (u32, u32) {
        let Some(stmt) = prepare(api, db, STEPS_STATS_SQL) else {
            return (0, 0);
        };
        if unsafe { (api.step)(stmt.stmt) } == SQLITE_ROW {
            let total = unsafe { (api.column_int)(stmt.stmt, 0) }.max(0) as u32;
            let errors = unsafe { (api.column_int)(stmt.stmt, 1) }.max(0) as u32;
            (total, errors)
        } else {
            (0, 0)
        }
    }

    fn query_gen_count(api: &'static WinSqliteApi, db: *mut c_void) -> u32 {
        let Some(stmt) = prepare(api, db, GEN_COUNT_SQL) else {
            return 0;
        };
        if unsafe { (api.step)(stmt.stmt) } == SQLITE_ROW {
            unsafe { (api.column_int)(stmt.stmt, 0) }.max(0) as u32
        } else {
            0
        }
    }

    fn query_generation_and_session_stats(
        api: &'static WinSqliteApi,
        db: *mut c_void,
    ) -> (
        Option<String>,
        Option<AgyContextWindowSnapshot>,
        Option<AgyLatestGenerationStats>,
        Option<AgySessionStats>,
    ) {
        let (total_steps, error_steps) = query_steps_stats(api, db);
        let sql_turns = query_gen_count(api, db);

        let mut blobs: Vec<Vec<u8>> = Vec::new();
        if let Some(stmt) = prepare(api, db, GEN_BLOBS_SQL) {
            while unsafe { (api.step)(stmt.stmt) } == SQLITE_ROW {
                let ptr = unsafe { (api.column_blob)(stmt.stmt, 0) } as *const u8;
                let len = unsafe { (api.column_bytes)(stmt.stmt, 0) };
                if ptr.is_null() || len <= 0 {
                    continue;
                }
                let slice = unsafe { std::slice::from_raw_parts(ptr, len as usize) };
                blobs.push(slice.to_vec());
            }
        }

        let AggregatedGenerations {
            latest_model,
            context_window,
            latest_generation,
            decoded_turns,
            cumulative_input_tokens,
            cumulative_cache_read_tokens,
            cumulative_output_tokens,
        } = aggregate_generation_blobs(blobs.iter().map(Vec::as_slice));

        let stats = AgySessionStats {
            total_turns: sql_turns.max(decoded_turns),
            total_steps,
            error_steps,
            cumulative_input_tokens,
            cumulative_cache_read_tokens,
            cumulative_output_tokens,
        };
        let session_stats = stats.has_any().then_some(stats);

        (
            latest_model,
            context_window,
            latest_generation,
            session_stats,
        )
    }

    fn query_latest_checklist(
        api: &'static WinSqliteApi,
        db: *mut c_void,
    ) -> Option<AgyTaskChecklistProgress> {
        let turn_start_idx = {
            let stmt = prepare(api, db, CHECKLIST_TURN_START_SQL)?;
            if unsafe { (api.step)(stmt.stmt) } == SQLITE_ROW {
                unsafe { (api.column_int)(stmt.stmt, 0) }
            } else {
                -1
            }
        };

        let stmt = prepare(api, db, CHECKLIST_CONSOLIDATED_SQL)?;
        if unsafe { (api.bind_int)(stmt.stmt, 1, turn_start_idx) } != SQLITE_OK {
            return None;
        }

        while unsafe { (api.step)(stmt.stmt) } == SQLITE_ROW {
            let step_idx = unsafe { (api.column_int)(stmt.stmt, 0) };
            let mptr = unsafe { (api.column_blob)(stmt.stmt, 1) } as *const u8;
            let mlen = unsafe { (api.column_bytes)(stmt.stmt, 1) };
            if mptr.is_null() || mlen <= 0 {
                continue;
            }
            let meta = unsafe { std::slice::from_raw_parts(mptr, mlen as usize) };
            if !is_update_steps_tool_metadata(meta) {
                continue;
            }
            let pptr = unsafe { (api.column_blob)(stmt.stmt, 2) } as *const u8;
            let plen = unsafe { (api.column_bytes)(stmt.stmt, 2) };
            if pptr.is_null() || plen <= 0 {
                continue;
            }
            let payload = unsafe { std::slice::from_raw_parts(pptr, plen as usize) };
            if let Some(resolved) = evaluate_checklist_step_row(step_idx, meta, payload) {
                return resolved;
            }
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn encode_varint(mut v: u64, out: &mut Vec<u8>) {
        loop {
            let mut b = (v & 0x7F) as u8;
            v >>= 7;
            if v != 0 {
                b |= 0x80;
            }
            out.push(b);
            if v == 0 {
                break;
            }
        }
    }

    fn encode_len_field(field_num: u32, bytes: &[u8], out: &mut Vec<u8>) {
        encode_varint((u64::from(field_num) << 3) | 2, out);
        encode_varint(bytes.len() as u64, out);
        out.extend_from_slice(bytes);
    }

    fn encode_varint_field(field_num: u32, val: u64, out: &mut Vec<u8>) {
        encode_varint(u64::from(field_num) << 3, out);
        encode_varint(val, out);
    }

    #[test]
    fn merges_multi_source_quotas_projects_past_resets_and_strips_emails() {
        let now_ms = 1_750_000_000_000i64;
        let past_reset = now_ms - 60_000;
        let future_reset = now_ms + 3_600_000;

        let src_primary = format!(
            r#"[
              {{"bucketId":"alice@example.com::gemini_5h","resetTimeMs":{future_reset},"lastAt":{},"fraction":0.18,"observedTokens":12000}},
              {{"bucketId":"alice@example.com::claude_weekly","resetTimeMs":{past_reset},"lastAt":{},"fraction":0.05}}
            ]"#,
            now_ms - 10_000,
            past_reset - 120_000
        );
        let src_secondary = format!(
            r#"[
              {{"bucketId":"bob@example.com::gemini_5h","resetTimeMs":{future_reset},"lastAt":{},"fraction":0.80}}
            ]"#,
            now_ms - 50_000
        );
        let timeline = format!(
            r#"[{{"email":"alice@example.com","sinceMs":{}}},{{"email":"bob@example.com","sinceMs":{}}}]"#,
            now_ms - 20_000,
            now_ms - 90_000
        );

        let alice_key = hash_opaque_account_key("alice@example.com", Some("test-salt"));
        let mut aliases = HashMap::new();
        aliases.insert(alice_key.clone(), " Work ".into());

        let (accounts, active_key, tone, lowest_pool, lowest_frac) = parse_merged_quota_sources(
            &[(&src_primary, Some(&timeline)), (&src_secondary, None)],
            now_ms,
            Some("test-salt"),
            &aliases,
            &[],
        );

        assert_eq!(accounts.len(), 2);
        assert_eq!(active_key.as_deref(), Some(alice_key.as_str()));
        assert_eq!(tone, AgyQuotaTone::Warning);
        assert_eq!(lowest_pool.as_deref(), Some("Gem"));
        assert!((lowest_frac.unwrap() - 0.18).abs() < 1e-6);

        let alice = accounts
            .iter()
            .find(|a| a.account_key == alice_key)
            .unwrap();
        assert_eq!(alice.label, "Work");
        assert!(!alice.account_key.contains('@'));
        let claude = alice.pools.iter().find(|p| p.key == "3p").unwrap();
        let wk = claude.window_weekly.as_ref().unwrap();
        assert!(wk.is_reset);
        assert!((wk.effective_fraction - 1.0).abs() < 1e-6);
    }

    #[test]
    fn decodes_gen_metadata_protobuf_and_apportions_provider_context() {
        // Build breakdown entries: Chat Messages (6000), Tools (4000, instructions=1)
        let mut e1 = Vec::new();
        encode_len_field(1, b"Chat Messages", &mut e1);
        encode_varint_field(4, 6_000, &mut e1);
        let mut e2 = Vec::new();
        encode_len_field(1, b"Tools", &mut e2);
        encode_varint_field(3, 1, &mut e2);
        encode_varint_field(4, 4_000, &mut e2);

        let mut breakdown = Vec::new();
        encode_len_field(1, &e1, &mut breakdown);
        encode_len_field(1, &e2, &mut breakdown);

        let mut stats = Vec::new();
        encode_varint_field(1, 10_000, &mut stats); // local estimate
        encode_len_field(3, &breakdown, &mut stats);
        encode_varint_field(4, 200_000, &mut stats); // max_context

        let mut field9 = Vec::new();
        encode_len_field(10, &stats, &mut field9);

        let mut usage = Vec::new();
        encode_varint_field(2, 5_000, &mut usage); // input
        encode_varint_field(3, 1_200, &mut usage); // output
        encode_varint_field(5, 2_500, &mut usage); // cache_read -> provider prompt = 7500

        let mut chat = Vec::new();
        encode_len_field(21, b"gemini-2.5-pro-high", &mut chat);
        encode_len_field(4, &usage, &mut chat);
        encode_len_field(9, &field9, &mut chat);

        let mut gen_blob = Vec::new();
        encode_len_field(1, &chat, &mut gen_blob);

        let dec = decode_generation_metadata(&gen_blob).expect("decode gen_metadata");
        assert_eq!(dec.model_name, "gemini-2.5-pro-high");
        assert!(dec.is_provider_reported);
        let ctx = dec.context_window.expect("context window");
        assert_eq!(ctx.used_tokens, 7_500);
        assert_eq!(ctx.max_context_tokens, 200_000);
        let sum: i64 = ctx.categories.iter().map(|c| c.tokens).sum();
        assert_eq!(sum, 7_500);
        assert_eq!(ctx.categories[0].kind, AgyContextCategoryKind::ChatMessages);
        assert_eq!(ctx.categories[0].tokens, 4_500);
        assert_eq!(ctx.categories[1].kind, AgyContextCategoryKind::Tools);
        assert_eq!(ctx.categories[1].tokens, 3_000);
    }

    #[test]
    fn extracts_and_parses_update_steps_checklist_without_retaining_titles() {
        let mut tool_info = Vec::new();
        encode_len_field(2, b"update_steps", &mut tool_info);
        let mut meta = Vec::new();
        encode_len_field(4, &tool_info, &mut meta);
        assert!(is_update_steps_tool_metadata(&meta));

        let steps_json = br#"[{"title":"Secret path C:\\Users","status":"done"},{"title":"Step 2","status":"in_progress"},{"title":"Step 3","status":"pending"}]"#;
        let mut kv = Vec::new();
        encode_len_field(1, b"steps", &mut kv);
        encode_len_field(2, steps_json, &mut kv);
        let mut args = Vec::new();
        encode_len_field(1, &kv, &mut args);
        let mut payload = Vec::new();
        encode_len_field(140, &args, &mut payload);

        let extracted = extract_update_steps_json(&payload).expect("extract steps json");
        match parse_checklist_steps_json(extracted, 42) {
            ChecklistParseOutcome::Valid(p) => {
                assert_eq!(p.done, 1);
                assert_eq!(p.in_progress, 1);
                assert_eq!(p.pending, 1);
                assert_eq!(p.total, 3);
                assert_eq!(p.strict_percent(), 33);
            }
            other => panic!("expected Valid checklist, got {other:?}"),
        }

        assert_eq!(
            parse_checklist_steps_json(b"[]", 43),
            ChecklistParseOutcome::ExplicitEmpty
        );
    }

    #[test]
    fn equal_timestamp_pool_buckets_resolve_deterministically() {
        let now_ms = 1_750_000_000_000i64;
        let reset_ms = now_ms + 3_600_000;
        let quota_json = format!(
            r#"[
              {{"email":"dev@example.com","bucketId":"gemini_flash_5h","resetTimeMs":{reset_ms},"lastAt":{now_ms},"fraction":0.82}},
              {{"email":"dev@example.com","bucketId":"gemini_pro_5h","resetTimeMs":{reset_ms},"lastAt":{now_ms},"fraction":0.35}}
            ]"#
        );
        for _ in 0..20 {
            let (accounts, _, _, _, _) = parse_merged_quota_sources(
                &[(&quota_json, None)],
                now_ms,
                Some("salt"),
                &HashMap::new(),
                &[],
            );
            assert_eq!(accounts.len(), 1);
            let w5h = accounts[0].pools[0].window_5h.as_ref().expect("5h window");
            assert_eq!(w5h.bucket_id, "gemini_pro_5h");
            assert!((w5h.effective_fraction - 0.35).abs() < 1e-6);
        }
    }

    #[test]
    fn critical_quota_alert_is_one_shot_transient_and_resets_after_recovery() {
        let mut prov = AgyMonitorProvider::new();
        let make_snap = |tone: AgyQuotaTone, frac: f64| AgyMonitorSnapshot {
            has_local_install: true,
            active_account_key: Some("acct1".into()),
            overall_tone: tone,
            lowest_pool_short_name: Some("Gemini".into()),
            lowest_fraction: Some(frac),
            sampled_at_ms: 1_000_000,
            ..Default::default()
        };

        prov.apply_snapshot(make_snap(AgyQuotaTone::Critical, 0.05));
        let first = prov
            .take_critical_alert(UiLanguage::En)
            .expect("first critical alert");
        assert_eq!(
            first.auto_dismiss_after_ms,
            Some(CRITICAL_ALERT_DURATION_MS)
        );
        assert!(first.wants_main_slot);
        assert_eq!(first.provider_id, "agy_alert");

        // Subsequent ticks while still Critical must NOT re-emit and hijack the main pill.
        assert!(prov.take_critical_alert(UiLanguage::En).is_none());

        // Recovering to Ok clears dedup; re-entering Critical fires once again.
        prov.apply_snapshot(make_snap(AgyQuotaTone::Ok, 0.90));
        assert!(prov.take_critical_alert(UiLanguage::En).is_none());

        prov.apply_snapshot(make_snap(AgyQuotaTone::Critical, 0.04));
        assert!(prov.take_critical_alert(UiLanguage::En).is_some());
    }

    #[test]
    fn conversation_switch_avoids_false_compaction_and_clear_resets_tracker() {
        let mut prov = AgyMonitorProvider::new();
        let make_ctx = |used: i64| AgyContextWindowSnapshot {
            used_tokens: used,
            max_context_tokens: 200_000,
            categories: Vec::new(),
            sampled_at_ms: 0,
            tokens_per_minute: None,
            estimated_time_to_full_secs: None,
            last_compacted_saved_tokens: None,
        };

        // Session A at 150K
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            conversation_key: Some("conv_a".into()),
            context_window: Some(make_ctx(150_000)),
            sampled_at_ms: 100_000,
            ..Default::default()
        });

        // Switch to Session B at 12K -> must NOT report compaction!
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            conversation_key: Some("conv_b".into()),
            context_window: Some(make_ctx(12_000)),
            sampled_at_ms: 110_000,
            ..Default::default()
        });
        assert_eq!(
            prov.snapshot()
                .context_window
                .as_ref()
                .and_then(|c| c.last_compacted_saved_tokens),
            None
        );

        // Same session B grows to 140K then compacts to 30K -> MUST report 110K saved.
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            conversation_key: Some("conv_b".into()),
            context_window: Some(make_ctx(140_000)),
            sampled_at_ms: 120_000,
            ..Default::default()
        });
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            conversation_key: Some("conv_b".into()),
            context_window: Some(make_ctx(30_000)),
            sampled_at_ms: 130_000,
            ..Default::default()
        });
        assert_eq!(
            prov.snapshot()
                .context_window
                .as_ref()
                .and_then(|c| c.last_compacted_saved_tokens),
            Some(110_000)
        );

        // clear() resets tracker & critical alert state cleanly.
        prov.clear();
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            conversation_key: Some("conv_b".into()),
            context_window: Some(make_ctx(10_000)),
            sampled_at_ms: 140_000,
            ..Default::default()
        });
        assert_eq!(
            prov.snapshot()
                .context_window
                .as_ref()
                .and_then(|c| c.last_compacted_saved_tokens),
            None
        );
    }

    #[test]
    fn protobuf_sanitizes_model_name_and_rejects_overflow_field_tags() {
        // Model field 21 containing email/path must be rejected as PII wire drift.
        let mut chat = Vec::new();
        encode_len_field(21, b"user@example.com", &mut chat);
        encode_len_field(19, b"C:\\Users\\secret", &mut chat);
        let mut blob = Vec::new();
        encode_len_field(1, &chat, &mut blob);
        let dec = decode_generation_metadata(&blob).expect("decodes safely");
        assert!(dec.model_name.is_empty());

        // >32-bit field number ((1u64 << 32) | 1) << 3 | 2 must NOT alias field 1.
        let mut bad_tag_blob = Vec::new();
        let bad_tag = (((1u64 << 32) | 1) << 3) | 2;
        encode_varint(bad_tag, &mut bad_tag_blob);
        bad_tag_blob.push(0);
        assert!(decode_generation_metadata(&bad_tag_blob).is_none());
    }

    #[test]
    fn formats_sqlite_immutable_uri_for_drive_verbatim_unc_and_cjk_paths() {
        assert_eq!(
            format_sqlite_immutable_uri(r"C:\Users\Alice\conv.db").as_deref(),
            Some("file:///C:/Users/Alice/conv.db?immutable=1")
        );
        assert_eq!(
            format_sqlite_immutable_uri(r"\\?\C:\Users\Alice\conv.db").as_deref(),
            Some("file:///C:/Users/Alice/conv.db?immutable=1")
        );
        assert_eq!(
            format_sqlite_immutable_uri(r"\\fileserver\users\alice\conv.db").as_deref(),
            Some("file://fileserver/users/alice/conv.db?immutable=1")
        );
        assert_eq!(
            format_sqlite_immutable_uri(r"\\?\UNC\fileserver\users\alice\conv.db").as_deref(),
            Some("file://fileserver/users/alice/conv.db?immutable=1")
        );
        assert_eq!(
            format_sqlite_immutable_uri(r"C:\Users\王\a #1%?db.db").as_deref(),
            Some("file:///C:/Users/%E7%8E%8B/a%20%231%25%3Fdb.db?immutable=1")
        );
        assert!(format_sqlite_immutable_uri("").is_none());
        assert!(format_sqlite_immutable_uri("bad\0path").is_none());
    }

    struct TempTestDir(PathBuf);

    impl TempTestDir {
        fn new(prefix: &str) -> Self {
            use std::sync::atomic::{AtomicU64, Ordering};
            static SEQ: AtomicU64 = AtomicU64::new(0);
            let n = SEQ.fetch_add(1, Ordering::Relaxed);
            let pid = std::process::id();
            let dir = std::env::temp_dir().join(format!("dland_agy_test_{prefix}_{pid}_{n}"));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).expect("create temp test dir");
            Self(dir)
        }

        fn path(&self) -> &Path {
            &self.0
        }
    }

    impl Drop for TempTestDir {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn build_update_steps_meta(tool_name: &[u8]) -> Vec<u8> {
        let mut tool_info = Vec::new();
        encode_len_field(2, tool_name, &mut tool_info);
        let mut meta = Vec::new();
        encode_len_field(4, &tool_info, &mut meta);
        meta
    }

    fn build_update_steps_payload(steps_json: &[u8]) -> Vec<u8> {
        let mut kv = Vec::new();
        encode_len_field(1, b"steps", &mut kv);
        encode_len_field(2, steps_json, &mut kv);
        let mut args = Vec::new();
        encode_len_field(1, &kv, &mut args);
        let mut payload = Vec::new();
        encode_len_field(140, &args, &mut payload);
        payload
    }

    #[test]
    fn quota_cache_skips_reads_when_unchanged_and_invalidates_on_changes_or_reset() {
        let tmp = TempTestDir::new("quota_cache");
        let agy_root = tmp.path().join(".gemini").join("antigravity");
        let shima_dir = agy_root.join("plugin_data").join("shima-quota-sync");
        let powertools_dir = agy_root.join("plugin_data").join("agy-powertools");
        std::fs::create_dir_all(&shima_dir).unwrap();
        std::fs::create_dir_all(&powertools_dir).unwrap();

        let now_ms = 1_750_000_000_000i64;
        let reset_ms = now_ms + 60_000;
        let q1 = format!(
            r#"[{{"bucketId":"alice@example.com::gemini_5h","resetTimeMs":{reset_ms},"lastAt":{},"fraction":0.25}}]"#,
            now_ms - 5_000
        );
        let t1 = format!(
            r#"[{{"email":"alice@example.com","sinceMs":{}}}]"#,
            now_ms - 10_000
        );
        let q2 = format!(
            r#"[{{"bucketId":"bob@example.com::gemini_5h","resetTimeMs":{},"lastAt":{},"fraction":0.85}}]"#,
            reset_ms + 3_600_000,
            now_ms - 8_000
        );
        let t2 = format!(
            r#"[{{"email":"bob@example.com","sinceMs":{}}}]"#,
            now_ms - 20_000
        );
        std::fs::write(shima_dir.join("quota-samples.json"), &q1).unwrap();
        std::fs::write(shima_dir.join("account-timeline.json"), &t1).unwrap();
        std::fs::write(powertools_dir.join("quota-samples.json"), &q2).unwrap();
        std::fs::write(powertools_dir.join("account-timeline.json"), &t2).unwrap();

        let dirs = [shima_dir.clone(), powertools_dir.clone()];
        let mut cache = AgyProbeCache::default();
        let mut aliases = HashMap::new();
        let mut hidden: Vec<String> = Vec::new();

        // 1. Cold poll reads all 4 files and parses once.
        let mut stats = ProbeStats::default();
        let r1 = probe_quota_sources_with_cache(
            &dirs,
            now_ms,
            Some("salt-a"),
            &aliases,
            &hidden,
            &mut cache,
            &mut stats,
        );
        assert_eq!(stats.json_reads, 4);
        assert_eq!(stats.json_parses, 1);
        assert_eq!(r1.accounts.len(), 2);
        assert!((r1.lowest_fraction.unwrap() - 0.25).abs() < 1e-6);

        // 2. Warm poll with unchanged files and now_ms < reset_ms skips all disk reads & JSON parses.
        let mut stats = ProbeStats::default();
        let r2 = probe_quota_sources_with_cache(
            &dirs,
            now_ms + 12_000,
            Some("salt-a"),
            &aliases,
            &hidden,
            &mut cache,
            &mut stats,
        );
        assert_eq!(stats.json_reads, 0);
        assert_eq!(stats.json_parses, 0);
        assert_eq!(r2.accounts.len(), 2);
        assert!((r2.lowest_fraction.unwrap() - 0.25).abs() < 1e-6);

        // 3. Changing aliases invalidates cache immediately.
        let alice_key = hash_opaque_account_key("alice@example.com", Some("salt-a"));
        aliases.insert(alice_key.clone(), "Work".into());
        let mut stats = ProbeStats::default();
        let r3 = probe_quota_sources_with_cache(
            &dirs,
            now_ms + 15_000,
            Some("salt-a"),
            &aliases,
            &hidden,
            &mut cache,
            &mut stats,
        );
        assert_eq!(stats.json_reads, 4);
        assert_eq!(stats.json_parses, 1);
        let alice = r3
            .accounts
            .iter()
            .find(|a| a.account_key == alice_key)
            .unwrap();
        assert_eq!(alice.label, "Work");

        // 3b. Changing salt invalidates cache immediately and re-hashes account keys.
        let mut stats = ProbeStats::default();
        let r3_salt = probe_quota_sources_with_cache(
            &dirs,
            now_ms + 16_000,
            Some("salt-b"),
            &aliases,
            &hidden,
            &mut cache,
            &mut stats,
        );
        assert_eq!(stats.json_reads, 4);
        assert_eq!(stats.json_parses, 1);
        assert!(r3_salt.accounts.iter().all(|a| a.account_key != alice_key));

        // 4. Changing hidden_keys invalidates cache immediately.
        let bob_key = hash_opaque_account_key("bob@example.com", Some("salt-a"));
        hidden.push(bob_key);
        let mut stats = ProbeStats::default();
        let r4 = probe_quota_sources_with_cache(
            &dirs,
            now_ms + 20_000,
            Some("salt-a"),
            &aliases,
            &hidden,
            &mut cache,
            &mut stats,
        );
        assert_eq!(stats.json_reads, 4);
        assert_eq!(stats.json_parses, 1);
        assert_eq!(r4.accounts.len(), 1);

        // 5. Crossing earliest pending reset_time_ms invalidates cache without file changes.
        let mut stats = ProbeStats::default();
        let r5 = probe_quota_sources_with_cache(
            &dirs,
            reset_ms,
            Some("salt-a"),
            &aliases,
            &hidden,
            &mut cache,
            &mut stats,
        );
        assert_eq!(stats.json_reads, 4);
        assert_eq!(stats.json_parses, 1);
        assert!((r5.lowest_fraction.unwrap() - 1.0).abs() < 1e-6);
        assert!(r5.accounts[0].pools[0].window_5h.as_ref().unwrap().is_reset);

        // 6. Poll after reset hits cache again (no remaining pending resets).
        let mut stats = ProbeStats::default();
        let _ = probe_quota_sources_with_cache(
            &dirs,
            reset_ms + 12_000,
            Some("salt-a"),
            &aliases,
            &hidden,
            &mut cache,
            &mut stats,
        );
        assert_eq!(stats.json_reads, 0);
        assert_eq!(stats.json_parses, 0);

        // 7. Modifying file content invalidates cache immediately.
        let q1_updated = format!(
            r#"[{{"bucketId":"alice@example.com::gemini_5h","resetTimeMs":{},"lastAt":{},"fraction":0.10,"observedTokens":999}}]"#,
            reset_ms + 7_200_000,
            reset_ms + 15_000
        );
        std::fs::write(shima_dir.join("quota-samples.json"), &q1_updated).unwrap();
        let mut stats = ProbeStats::default();
        let r7 = probe_quota_sources_with_cache(
            &dirs,
            reset_ms + 16_000,
            Some("salt-a"),
            &aliases,
            &hidden,
            &mut cache,
            &mut stats,
        );
        assert_eq!(stats.json_reads, 4);
        assert_eq!(stats.json_parses, 1);
        assert!((r7.lowest_fraction.unwrap() - 0.10).abs() < 1e-6);

        // 8. Deleting quota files clears cached accounts and avoids reads on subsequent polls.
        std::fs::remove_file(shima_dir.join("quota-samples.json")).unwrap();
        std::fs::remove_file(powertools_dir.join("quota-samples.json")).unwrap();
        let mut stats = ProbeStats::default();
        let r8 = probe_quota_sources_with_cache(
            &dirs,
            reset_ms + 20_000,
            Some("salt-a"),
            &aliases,
            &hidden,
            &mut cache,
            &mut stats,
        );
        assert_eq!(stats.json_reads, 0);
        assert_eq!(stats.json_parses, 0);
        assert!(r8.accounts.is_empty());
    }

    #[test]
    fn conversation_cache_reuses_unchanged_db_recomputes_running_and_prunes_deleted() {
        let tmp = TempTestDir::new("conv_cache");
        let conv_dir = tmp.path().join("conversations");
        std::fs::create_dir_all(&conv_dir).unwrap();

        let db_a = conv_dir.join("active.db");
        let wal_a = conv_dir.join("active.db-wal");
        let db_b = conv_dir.join("stale.db");
        std::fs::write(&db_a, b"sqlite-active-db").unwrap();
        std::fs::write(&wal_a, b"wal-v1").unwrap();
        std::fs::write(&db_b, b"sqlite-stale-db").unwrap();
        // Ensure stale.db has a strictly older mtime than active.db-wal across all filesystems.
        let stale_mtime = std::fs::metadata(&wal_a)
            .unwrap()
            .modified()
            .unwrap()
            .checked_sub(std::time::Duration::from_secs(60))
            .unwrap();
        std::fs::File::options()
            .write(true)
            .open(&db_b)
            .unwrap()
            .set_modified(stale_mtime)
            .unwrap();

        let db_a_mtime = file_fingerprint(&wal_a).unwrap().modified_ms;
        let fresh_now = db_a_mtime + 10_000;
        let expired_now = db_a_mtime + WAL_FRESHNESS_WINDOW_MS + 5_000;

        let mut cache: HashMap<PathBuf, CachedConversationEntry> = HashMap::new();
        let make_checklist = || AgyTaskChecklistProgress {
            done: 2,
            in_progress: 1,
            pending: 1,
            skipped: 0,
            failed: 0,
            total: 4,
            source_step_idx: 12,
        };
        let reader = |path: &Path, activity_fresh: bool| -> Option<RawConversationRead> {
            let name = path.file_name()?.to_str()?;
            if name == "active.db" {
                let last_step_status = Some(2); // RUNNING
                Some(RawConversationRead {
                    conversation_key: Some("conv-active".into()),
                    last_step_status,
                    model_name: Some("gemini-2.5-pro".into()),
                    context_window: None,
                    latest_generation: None,
                    session_stats: None,
                    checklist: Some(make_checklist()),
                    checklist_loaded: true,
                    immutable_checked: !activity_fresh,
                })
            } else {
                Some(RawConversationRead {
                    conversation_key: Some("conv-stale".into()),
                    last_step_status: Some(3), // COMPLETED
                    model_name: Some("claude-sonnet".into()),
                    context_window: None,
                    latest_generation: None,
                    session_stats: None,
                    checklist: None,
                    checklist_loaded: true,
                    immutable_checked: !activity_fresh,
                })
            }
        };

        // 1. Cold fresh poll inspects fresh candidates once (to count concurrent active sessions)
        //    and returns running + checklist.
        let mut stats = ProbeStats::default();
        let r1 = probe_conversations_dir_with_reader(
            &conv_dir, fresh_now, &mut cache, &mut stats, reader,
        );
        assert_eq!(stats.db_opens, 2);
        assert!(r1.is_running);
        assert_eq!(r1.agent_state, AgyAgentState::Running);
        assert_eq!(r1.active_session_count, 1);
        assert_eq!(r1.model_name.as_deref(), Some("gemini-2.5-pro"));
        assert_eq!(r1.checklist, Some(make_checklist()));

        // 2. Warm fresh poll performs ZERO DB opens and preserves running + checklist.
        let mut stats = ProbeStats::default();
        let r2 = probe_conversations_dir_with_reader(
            &conv_dir,
            fresh_now + 3_000,
            &mut cache,
            &mut stats,
            reader,
        );
        assert_eq!(stats.db_opens, 0);
        assert!(r2.is_running);
        assert_eq!(r2.checklist, Some(make_checklist()));

        // 3. Once WAL_FRESHNESS_WINDOW_MS elapses without file changes, is_running transitions to false
        //    while checklist PERSISTS for the latest conversation without reopening either DB.
        let mut stats = ProbeStats::default();
        let r3 = probe_conversations_dir_with_reader(
            &conv_dir,
            expired_now,
            &mut cache,
            &mut stats,
            reader,
        );
        assert!(!r3.is_running);
        assert_eq!(r3.agent_state, AgyAgentState::Idle);
        assert_eq!(r3.active_session_count, 0);
        assert_eq!(r3.checklist, Some(make_checklist()));
        assert_eq!(r3.model_name.as_deref(), Some("gemini-2.5-pro"));
        assert_eq!(stats.db_opens, 0);

        // 4. Subsequent idle poll performs ZERO DB opens across all cached databases.
        let mut stats = ProbeStats::default();
        let r4 = probe_conversations_dir_with_reader(
            &conv_dir,
            expired_now + 12_000,
            &mut cache,
            &mut stats,
            reader,
        );
        assert_eq!(stats.db_opens, 0);
        assert!(!r4.is_running);
        assert_eq!(r4.model_name.as_deref(), Some("gemini-2.5-pro"));

        // 5. Updating the -wal file invalidates only active.db's cache entry.
        std::fs::write(&wal_a, b"wal-v2-longer-payload").unwrap();
        let updated_mtime = file_fingerprint(&wal_a).unwrap().modified_ms;
        let mut stats = ProbeStats::default();
        let r5 = probe_conversations_dir_with_reader(
            &conv_dir,
            updated_mtime + 1_000,
            &mut cache,
            &mut stats,
            reader,
        );
        assert_eq!(stats.db_opens, 1);
        assert!(r5.is_running);
        assert_eq!(r5.checklist, Some(make_checklist()));

        // 6. Deleting stale.db prunes its cache entry on the next poll.
        assert!(cache.contains_key(&db_b));
        std::fs::remove_file(&db_b).unwrap();
        let mut stats = ProbeStats::default();
        let _ = probe_conversations_dir_with_reader(
            &conv_dir,
            updated_mtime + 2_000,
            &mut cache,
            &mut stats,
            reader,
        );
        assert_eq!(stats.db_opens, 0);
        assert!(!cache.contains_key(&db_b));
        assert!(cache.contains_key(&db_a));

        // 7. AgyMonitorProvider::clear() resets its probe cache cleanly.
        let mut prov = AgyMonitorProvider::new();
        {
            let mut guard = prov.probe_cache.lock().unwrap();
            guard
                .conversations
                .insert(db_a.clone(), cache.remove(&db_a).expect("cached entry"));
            assert_eq!(guard.conversations.len(), 1);
        }
        prov.clear();
        let guard = prov.probe_cache.lock().unwrap();
        assert!(guard.quota.is_none());
        assert!(guard.conversations.is_empty());
    }

    #[test]
    fn conversation_cache_allows_immutable_fallback_after_freshness_expires() {
        let tmp = TempTestDir::new("conv_immutable");
        let conv_dir = tmp.path().join("conversations");
        std::fs::create_dir_all(&conv_dir).unwrap();

        let db_path = conv_dir.join("crashed.db");
        std::fs::write(&db_path, b"uncheckpointed-wal-db").unwrap();
        let mtime = file_fingerprint(&db_path).unwrap().modified_ms;

        let mut cache: HashMap<PathBuf, CachedConversationEntry> = HashMap::new();
        let reader = |_path: &Path, activity_fresh: bool| -> Option<RawConversationRead> {
            if activity_fresh {
                // Normal read-only open fails while fresh (no immutable=1 fallback allowed yet).
                None
            } else {
                // Idle poll runs immutable=1 fallback and recovers model_name.
                Some(RawConversationRead {
                    conversation_key: Some("conv-crashed".into()),
                    last_step_status: None,
                    model_name: Some("gemini-2.5-flash".into()),
                    context_window: None,
                    latest_generation: None,
                    session_stats: None,
                    checklist: None,
                    checklist_loaded: true,
                    immutable_checked: true,
                })
            }
        };

        // Fresh poll fails to open; caches negative result with immutable_checked = false.
        let mut stats = ProbeStats::default();
        let r1 = probe_conversations_dir_with_reader(
            &conv_dir,
            mtime + 5_000,
            &mut cache,
            &mut stats,
            reader,
        );
        assert_eq!(stats.db_opens, 1);
        assert_eq!(r1.model_name, None);

        // Once idle, cache re-probes once so immutable=1 fallback recovers context.
        let mut stats = ProbeStats::default();
        let r2 = probe_conversations_dir_with_reader(
            &conv_dir,
            mtime + WAL_FRESHNESS_WINDOW_MS + 5_000,
            &mut cache,
            &mut stats,
            reader,
        );
        assert_eq!(stats.db_opens, 1);
        assert_eq!(r2.model_name.as_deref(), Some("gemini-2.5-flash"));

        // Subsequent idle poll reuses cached immutable result with zero DB opens.
        let mut stats = ProbeStats::default();
        let r3 = probe_conversations_dir_with_reader(
            &conv_dir,
            mtime + WAL_FRESHNESS_WINDOW_MS + 17_000,
            &mut cache,
            &mut stats,
            reader,
        );
        assert_eq!(stats.db_opens, 0);
        assert_eq!(r3.model_name.as_deref(), Some("gemini-2.5-flash"));
    }

    #[test]
    fn consolidated_checklist_sql_and_row_evaluation_match_valid_empty_and_invalid() {
        let turn_sql = CHECKLIST_TURN_START_SQL.to_str().unwrap();
        assert!(turn_sql.contains("step_type = 14"));

        let sql = CHECKLIST_CONSOLIDATED_SQL.to_str().unwrap();
        assert!(sql.contains("SELECT idx, metadata, step_payload FROM steps"));
        assert!(sql.contains("step_type = 132"));
        assert!(sql.contains("idx > ?1"));
        assert!(sql.contains("status = 3"));
        assert!(sql.contains("(error_details IS NULL OR length(error_details) = 0)"));

        let other_meta = build_update_steps_meta(b"read_file");
        let update_meta = build_update_steps_meta(b"update_steps");
        let invalid_payload = build_update_steps_payload(b"not-valid-json");
        let empty_payload = build_update_steps_payload(b"[]");
        let valid_payload = build_update_steps_payload(
            br#"[{"title":"A","status":"done"},{"title":"B","status":"running"}]"#,
        );

        // Non-update_steps rows and invalid payloads return None (continue scanning).
        assert_eq!(
            evaluate_checklist_step_row(50, &other_meta, &valid_payload),
            None
        );
        assert_eq!(
            evaluate_checklist_step_row(49, &update_meta, &invalid_payload),
            None
        );

        // Explicit empty returns Some(None) (stop scanning, clear checklist).
        assert_eq!(
            evaluate_checklist_step_row(48, &update_meta, &empty_payload),
            Some(None)
        );

        // Valid payload returns Some(Some(progress)).
        let resolved = evaluate_checklist_step_row(47, &update_meta, &valid_payload)
            .expect("should resolve")
            .expect("should be valid progress");
        assert_eq!(resolved.done, 1);
        assert_eq!(resolved.in_progress, 1);
        assert_eq!(resolved.total, 2);
        assert_eq!(resolved.source_step_idx, 47);
    }

    #[test]
    fn benchmark_uncached_vs_cached_poll_on_20_conversations_and_2_quota_dirs() {
        use std::time::Instant;

        let tmp = TempTestDir::new("bench_20_dbs");
        let agy_root = tmp.path().join(".gemini").join("antigravity");
        let shima_dir = agy_root.join("plugin_data").join("shima-quota-sync");
        let powertools_dir = agy_root.join("plugin_data").join("agy-powertools");
        let conv_dir = agy_root.join("conversations");
        std::fs::create_dir_all(&shima_dir).unwrap();
        std::fs::create_dir_all(&powertools_dir).unwrap();
        std::fs::create_dir_all(&conv_dir).unwrap();

        let now_ms = 1_750_000_000_000i64;
        let future_reset = now_ms + 3_600_000;

        // Populate realistic multi-account quota JSON files in both plugin directories.
        let mut q_entries = Vec::new();
        let mut t_entries = Vec::new();
        for i in 0..8 {
            q_entries.push(format!(
                r#"{{"bucketId":"acct{i}@example.com::gemini_5h","resetTimeMs":{future_reset},"lastAt":{},"fraction":0.65,"observedTokens":24000,"observedRequests":12}}"#,
                now_ms - 5_000 - i * 1_000
            ));
            q_entries.push(format!(
                r#"{{"bucketId":"acct{i}@example.com::claude_weekly","resetTimeMs":{future_reset},"lastAt":{},"fraction":0.42,"observedTokens":18000,"observedRequests":9}}"#,
                now_ms - 5_000 - i * 1_000
            ));
            t_entries.push(format!(
                r#"{{"email":"acct{i}@example.com","sinceMs":{}}}"#,
                now_ms - 100_000 + i * 1_000
            ));
        }
        let q_json = format!("[{}]", q_entries.join(","));
        let t_json = format!("[{}]", t_entries.join(","));
        std::fs::write(shima_dir.join("quota-samples.json"), &q_json).unwrap();
        std::fs::write(shima_dir.join("account-timeline.json"), &t_json).unwrap();
        std::fs::write(powertools_dir.join("quota-samples.json"), &q_json).unwrap();
        std::fs::write(powertools_dir.join("account-timeline.json"), &t_json).unwrap();

        // Populate 20 conversation databases (with one active -wal sidecar).
        let dummy_db_bytes = vec![0x53u8; 16 * 1024];
        for i in 0..20 {
            let db_path = conv_dir.join(format!("conversation_{i:02}.db"));
            std::fs::write(&db_path, &dummy_db_bytes).unwrap();
        }
        std::fs::write(conv_dir.join("conversation_00.db-wal"), &dummy_db_bytes).unwrap();

        let source_dirs = [shima_dir, powertools_dir];
        let aliases = HashMap::new();
        let hidden: Vec<String> = Vec::new();
        let poll_now_ms = file_fingerprint(&conv_dir.join("conversation_00.db-wal"))
            .unwrap()
            .modified_ms
            + WAL_FRESHNESS_WINDOW_MS
            + 5_000; // idle so all 4 top candidates are inspected

        let simulated_db_reader =
            |path: &Path, _activity_fresh: bool| -> Option<RawConversationRead> {
                // Simulate opening and reading pages from a SQLite DB file.
                let bytes = std::fs::read(path).ok()?;
                let _checksum: usize = bytes.iter().map(|&b| usize::from(b)).sum();
                Some(RawConversationRead {
                    conversation_key: path
                        .file_name()
                        .and_then(|n| n.to_str())
                        .map(|n| hash_opaque_account_key(n, Some("dland-agy-conv"))),
                    last_step_status: Some(3),
                    model_name: Some("gemini-2.5-pro".into()),
                    context_window: None,
                    latest_generation: None,
                    session_stats: None,
                    checklist: None,
                    checklist_loaded: true,
                    immutable_checked: true,
                })
            };

        const ITERATIONS: usize = 40;

        // Baseline (uncached): fresh cache on every poll.
        let mut uncached_stats = ProbeStats::default();
        let t0 = Instant::now();
        for _ in 0..ITERATIONS {
            let mut fresh_cache = AgyProbeCache::default();
            let _ = probe_quota_sources_with_cache(
                &source_dirs,
                now_ms,
                Some("bench-salt"),
                &aliases,
                &hidden,
                &mut fresh_cache,
                &mut uncached_stats,
            );
            let _ = probe_conversations_dir_with_reader(
                &conv_dir,
                poll_now_ms,
                &mut fresh_cache.conversations,
                &mut uncached_stats,
                simulated_db_reader,
            );
        }
        let uncached_elapsed = t0.elapsed();

        // Warm up the cache with 1 cold poll, then measure ITERATIONS warm polls.
        let mut warm_cache = AgyProbeCache::default();
        let mut warmup_stats = ProbeStats::default();
        let _ = probe_quota_sources_with_cache(
            &source_dirs,
            now_ms,
            Some("bench-salt"),
            &aliases,
            &hidden,
            &mut warm_cache,
            &mut warmup_stats,
        );
        let _ = probe_conversations_dir_with_reader(
            &conv_dir,
            poll_now_ms,
            &mut warm_cache.conversations,
            &mut warmup_stats,
            simulated_db_reader,
        );

        let mut cached_stats = ProbeStats::default();
        let t1 = Instant::now();
        for _ in 0..ITERATIONS {
            let _ = probe_quota_sources_with_cache(
                &source_dirs,
                now_ms,
                Some("bench-salt"),
                &aliases,
                &hidden,
                &mut warm_cache,
                &mut cached_stats,
            );
            let _ = probe_conversations_dir_with_reader(
                &conv_dir,
                poll_now_ms,
                &mut warm_cache.conversations,
                &mut cached_stats,
                simulated_db_reader,
            );
        }
        let cached_elapsed = t1.elapsed();

        let uncached_avg_us = uncached_elapsed.as_secs_f64() * 1e6 / ITERATIONS as f64;
        let cached_avg_us = cached_elapsed.as_secs_f64() * 1e6 / ITERATIONS as f64;
        eprintln!(
            "[agy_monitor bench] uncached avg={uncached_avg_us:.1}us (reads={}, parses={}, db_opens={}) | cached avg={cached_avg_us:.1}us (reads={}, parses={}, db_opens={})",
            uncached_stats.json_reads,
            uncached_stats.json_parses,
            uncached_stats.db_opens,
            cached_stats.json_reads,
            cached_stats.json_parses,
            cached_stats.db_opens,
        );

        assert_eq!(uncached_stats.json_reads, ITERATIONS * 4);
        assert_eq!(uncached_stats.json_parses, ITERATIONS);
        assert_eq!(uncached_stats.db_opens, ITERATIONS * 4);
        assert_eq!(cached_stats.json_reads, 0);
        assert_eq!(cached_stats.json_parses, 0);
        assert_eq!(cached_stats.db_opens, 0);
        assert!(
            cached_elapsed < uncached_elapsed,
            "expected cached polls ({cached_avg_us:.1}us) to be faster than uncached polls ({uncached_avg_us:.1}us)"
        );
    }

    #[test]
    fn format_reset_countdown_covers_states_units_and_languages() {
        let now_ms = 1_750_000_000_000i64;

        // Explicitly reset windows always report Ready / 已恢复.
        assert_eq!(
            format_reset_countdown(Some(now_ms + 3_600_000), true, now_ms, UiLanguage::En),
            "Ready"
        );
        assert_eq!(
            format_reset_countdown(Some(now_ms + 3_600_000), true, now_ms, UiLanguage::Zh),
            "已恢复"
        );

        // Missing or non-positive reset timestamps report Full / 满额.
        for rt in [None, Some(0), Some(-5_000)] {
            assert_eq!(
                format_reset_countdown(rt, false, now_ms, UiLanguage::En),
                "Full"
            );
            assert_eq!(
                format_reset_countdown(rt, false, now_ms, UiLanguage::Zh),
                "满额"
            );
        }

        // Elapsed windows (equal or in the past) report Ready / 已恢复.
        for rt in [Some(now_ms), Some(now_ms - 1), Some(now_ms - 120_000)] {
            assert_eq!(
                format_reset_countdown(rt, false, now_ms, UiLanguage::En),
                "Ready"
            );
            assert_eq!(
                format_reset_countdown(rt, false, now_ms, UiLanguage::Zh),
                "已恢复"
            );
        }

        // Minute outputs (ceiling to next minute).
        assert_eq!(
            format_reset_countdown(Some(now_ms + 1), false, now_ms, UiLanguage::En),
            "1m"
        );
        assert_eq!(
            format_reset_countdown(Some(now_ms + 60_000), false, now_ms, UiLanguage::Zh),
            "1m"
        );
        assert_eq!(
            format_reset_countdown(Some(now_ms + 18 * 60_000), false, now_ms, UiLanguage::En),
            "18m"
        );

        // Hour outputs (zero-padded minutes).
        assert_eq!(
            format_reset_countdown(
                Some(now_ms + (2 * 60 + 5) * 60_000),
                false,
                now_ms,
                UiLanguage::En
            ),
            "2h 05m"
        );
        assert_eq!(
            format_reset_countdown(Some(now_ms + 60 * 60_000), false, now_ms, UiLanguage::Zh),
            "1h 00m"
        );

        // Day outputs.
        assert_eq!(
            format_reset_countdown(
                Some(now_ms + 24 * 60 * 60_000),
                false,
                now_ms,
                UiLanguage::En
            ),
            "1d 0h"
        );
        assert_eq!(
            format_reset_countdown(
                Some(now_ms + (2 * 24 + 5) * 60 * 60_000 + 30 * 60_000),
                false,
                now_ms,
                UiLanguage::Zh
            ),
            "2d 5h"
        );
    }

    #[test]
    fn is_newer_sample_handles_checkpoint_fallback_and_all_tie_breakers() {
        let base = || RawSampleEntry {
            account_hash: "acct".into(),
            bucket_id: "gemini_5h".into(),
            reset_time_ms: 10_000,
            last_at_ms: 5_000,
            raw_fraction: 0.5,
            checkpoint_at_ms: 4_000,
            observed_tokens: 0,
            observed_requests: 0,
            is_active: false,
            source_priority: 1,
        };

        // 1. Primary comparison: effective last_at_ms (falling back to checkpoint_at_ms when <= 0).
        let mut cand = base();
        let mut exist = base();
        cand.last_at_ms = 0;
        cand.checkpoint_at_ms = 6_000;
        assert!(is_newer_sample(&cand, &exist));
        assert!(!is_newer_sample(&exist, &cand));

        cand.last_at_ms = 5_500;
        exist.last_at_ms = 0;
        exist.checkpoint_at_ms = 5_400;
        assert!(is_newer_sample(&cand, &exist));
        assert!(!is_newer_sample(&exist, &cand));

        // 2. Tie-breaker 1: reset_time_ms.
        let mut cand = base();
        let exist = base();
        cand.reset_time_ms = exist.reset_time_ms + 1;
        assert!(is_newer_sample(&cand, &exist));
        assert!(!is_newer_sample(&exist, &cand));

        // 3. Tie-breaker 2: checkpoint_at_ms (when last_at_ms and reset_time_ms tie).
        let mut cand = base();
        let exist = base();
        cand.checkpoint_at_ms = exist.checkpoint_at_ms + 1;
        assert!(is_newer_sample(&cand, &exist));
        assert!(!is_newer_sample(&exist, &cand));

        // 4. Tie-breaker 3: is_active.
        let mut cand = base();
        let exist = base();
        cand.is_active = true;
        assert!(is_newer_sample(&cand, &exist));
        assert!(!is_newer_sample(&exist, &cand));

        // 5. Tie-breaker 4: source_priority (lower index = higher priority).
        let mut cand = base();
        let exist = base();
        cand.source_priority = 0;
        assert!(is_newer_sample(&cand, &exist));
        assert!(!is_newer_sample(&exist, &cand));

        // Identical entries are not newer.
        assert!(!is_newer_sample(&exist, &exist));
    }

    #[test]
    fn parse_merged_quota_sources_handles_checkpoints_and_pending_checkpoint() {
        let now_ms = 1_750_000_000_000i64;
        let reset_ms = now_ms + 3_600_000;
        let overflow_ts = MAX_SAFE_UNIX_MS + 10_000;

        // 1. checkpoints array with invalid entries, out-of-range timestamps, and newest selection.
        let checkpoints_json = format!(
            r#"[{{
              "bucketId": "alice@example.com::gemini_5h",
              "resetTimeMs": {reset_ms},
              "lastAt": 0,
              "checkpoints": [
                "not-an-object",
                {{"fraction": -0.2, "atMs": {t1}, "observedTokens": 999}},
                {{"fraction": 1.5, "atMs": {t2}, "observedTokens": 999}},
                {{"fraction": "bad", "atMs": {t2}}},
                {{"fraction": 0.90, "atMs": {overflow_ts}, "observedTokens": 100, "observedRequests": 1}},
                {{"fraction": 0.70, "atMs": {t1}, "observedTokens": 4500, "observedRequests": 3}},
                {{"fraction": 0.45, "atMs": {t2}, "observedTokens": 12345, "observedRequests": 9}},
                {{"fraction": 0.60, "atMs": {t1}, "observedTokens": 7777, "observedRequests": 5}}
              ]
            }}]"#,
            t1 = now_ms - 20_000,
            t2 = now_ms - 5_000,
        );

        let (accounts, _, tone, lowest_pool, lowest_frac) = parse_merged_quota_sources(
            &[(&checkpoints_json, None)],
            now_ms,
            Some("cp-salt"),
            &HashMap::new(),
            &[],
        );
        assert_eq!(accounts.len(), 1);
        assert_eq!(tone, AgyQuotaTone::Ok);
        assert_eq!(lowest_pool.as_deref(), Some("Gem"));
        assert!((lowest_frac.unwrap() - 0.45).abs() < 1e-6);
        let w5h = accounts[0].pools[0].window_5h.as_ref().unwrap();
        assert_eq!(w5h.last_sample_at_ms, now_ms - 5_000);
        assert_eq!(w5h.observed_tokens, 12_345);
        assert_eq!(w5h.observed_requests, 9);

        // 2. pendingCheckpoint overrides older checkpoints when newer or equal, and skips older/invalid.
        let pending_newer_json = format!(
            r#"[
              {{
                "bucketId": "alice@example.com::gemini_5h",
                "resetTimeMs": {reset_ms},
                "lastAt": 0,
                "checkpoints": [
                  {{"fraction": 0.80, "atMs": {t1}, "observedTokens": 1000, "observedRequests": 2}}
                ],
                "pendingCheckpoint": {{
                  "fraction": 0.22,
                  "atMs": {t2},
                  "observedTokens": 8800,
                  "observedRequests": 14
                }}
              }},
              {{
                "bucketId": "alice@example.com::claude_weekly",
                "resetTimeMs": {reset_ms},
                "lastAt": 0,
                "checkpoints": [
                  {{"fraction": 0.65, "atMs": {t2}, "observedTokens": 3000, "observedRequests": 4}}
                ],
                "pendingCheckpoint": {{
                  "fraction": 0.10,
                  "atMs": {overflow_ts},
                  "observedTokens": 9999,
                  "observedRequests": 99
                }}
              }},
              {{
                "bucketId": "alice@example.com::argon_5h",
                "resetTimeMs": {reset_ms},
                "lastAt": 0,
                "pendingCheckpoint": {{
                  "fraction": 1.25,
                  "atMs": {t2}
                }}
              }}
            ]"#,
            t1 = now_ms - 30_000,
            t2 = now_ms - 4_000,
        );

        let (accounts, _, tone, lowest_pool, lowest_frac) = parse_merged_quota_sources(
            &[(&pending_newer_json, None)],
            now_ms,
            Some("cp-salt"),
            &HashMap::new(),
            &[],
        );
        assert_eq!(accounts.len(), 1);
        assert_eq!(tone, AgyQuotaTone::Warning);
        assert_eq!(lowest_pool.as_deref(), Some("Gem"));
        assert!((lowest_frac.unwrap() - 0.22).abs() < 1e-6);

        let gem = accounts[0]
            .pools
            .iter()
            .find(|p| p.key == "gemini")
            .unwrap()
            .window_5h
            .as_ref()
            .unwrap();
        assert!((gem.effective_fraction - 0.22).abs() < 1e-6);
        assert_eq!(gem.last_sample_at_ms, now_ms - 4_000);
        assert_eq!(gem.observed_tokens, 8_800);
        assert_eq!(gem.observed_requests, 14);

        // Out-of-range pendingCheckpoint atMs clamps to 0, so the newer checkpoint (0.65) wins.
        let claude = accounts[0]
            .pools
            .iter()
            .find(|p| p.key == "3p")
            .unwrap()
            .window_weekly
            .as_ref()
            .unwrap();
        assert!((claude.effective_fraction - 0.65).abs() < 1e-6);
        assert_eq!(claude.observed_tokens, 3_000);
        assert_eq!(claude.observed_requests, 4);

        // Invalid pendingCheckpoint fraction with no other checkpoints drops the entry.
        assert!(accounts[0].pools.iter().all(|p| p.key != "argon"));
    }

    #[test]
    fn skip_field_handles_all_wire_types_truncation_and_invalid_types() {
        // Wire type 0: varint (single-byte, multi-byte, truncated).
        let mut varint_buf = Vec::new();
        encode_varint(300, &mut varint_buf);
        let mut off = 0;
        assert!(skip_field(&varint_buf, &mut off, 0));
        assert_eq!(off, varint_buf.len());

        let mut off = 0;
        assert!(!skip_field(&[0x80, 0x80], &mut off, 0));

        // Wire type 1: fixed64 (8 bytes exact vs truncated).
        let mut off = 0;
        assert!(skip_field(&[1, 2, 3, 4, 5, 6, 7, 8, 9], &mut off, 1));
        assert_eq!(off, 8);
        let mut off = 0;
        assert!(!skip_field(&[1, 2, 3, 4, 5, 6, 7], &mut off, 1));

        // Wire type 2: length-delimited (valid vs truncated payload vs truncated length).
        let mut off = 0;
        assert!(skip_field(&[3, b'a', b'b', b'c', 0xFF], &mut off, 2));
        assert_eq!(off, 4);
        let mut off = 0;
        assert!(!skip_field(&[5, b'a', b'b'], &mut off, 2));
        let mut off = 0;
        assert!(!skip_field(&[0x80], &mut off, 2));

        // Wire type 5: fixed32 (4 bytes exact vs truncated).
        let mut off = 0;
        assert!(skip_field(&[1, 2, 3, 4, 5], &mut off, 5));
        assert_eq!(off, 4);
        let mut off = 0;
        assert!(!skip_field(&[1, 2, 3], &mut off, 5));

        // Invalid wire types (3, 4, 6, 7).
        for bad_wire in [3u32, 4, 6, 7] {
            let mut off = 0;
            assert!(!skip_field(&[0u8; 16], &mut off, bad_wire));
            assert_eq!(off, 0);
        }
    }

    #[test]
    fn decode_generation_metadata_skips_unknowns_rejects_bad_outer_and_isolates_field9() {
        // Build a valid chat_model with unknown fields of wire types 0, 1, 2, 5 and a malformed field 9.
        let mut usage = Vec::new();
        encode_varint_field(2, 4_000, &mut usage);
        encode_varint_field(3, 800, &mut usage);
        encode_varint_field(5, 1_000, &mut usage);

        let mut chat = Vec::new();
        // Unknown varint (field 2, wire 0)
        encode_varint_field(2, 42, &mut chat);
        // Unknown fixed64 (field 3, wire 1)
        encode_varint((3u64 << 3) | 1, &mut chat);
        chat.extend_from_slice(&[0u8; 8]);
        // Unknown fixed32 (field 5, wire 5)
        encode_varint((5u64 << 3) | 5, &mut chat);
        chat.extend_from_slice(&[0u8; 4]);
        // Unknown length-delimited (field 6, wire 2)
        encode_len_field(6, b"ignored-blob", &mut chat);
        // Valid model (field 19 fallback when field 21 is absent)
        encode_len_field(19, b"claude-sonnet-4", &mut chat);
        // Valid usage (field 4)
        encode_len_field(4, &usage, &mut chat);
        // Malformed field 9 (invalid wire type 3 inside field 9)
        let malformed_field9 = vec![(10u8 << 3) | 3, 0xFF];
        encode_len_field(9, &malformed_field9, &mut chat);

        let mut outer = Vec::new();
        // Unknown outer fields before and after field 1
        encode_varint_field(2, 99, &mut outer);
        encode_varint((3u64 << 3) | 1, &mut outer);
        outer.extend_from_slice(&[7u8; 8]);
        encode_len_field(1, &chat, &mut outer);
        encode_varint((7u64 << 3) | 5, &mut outer);
        outer.extend_from_slice(&[9u8; 4]);
        encode_len_field(8, b"trailing-unknown", &mut outer);

        let dec = decode_generation_metadata(&outer)
            .expect("unknown fields and malformed field 9 should not fail decode");
        assert_eq!(dec.model_name, "claude-sonnet-4");
        assert_eq!(dec.input_tokens, 4_000);
        assert_eq!(dec.output_tokens, 800);
        assert_eq!(dec.cache_read_tokens, 1_000);
        assert!(dec.context_window.is_none());
        assert!(!dec.is_provider_reported);

        // Malformed outer wire types (3, 4, 6, 7) must return None.
        for bad_wire in [3u64, 4, 6, 7] {
            let mut bad_outer = Vec::new();
            encode_varint((2u64 << 3) | bad_wire, &mut bad_outer);
            bad_outer.extend_from_slice(&[0u8; 8]);
            assert!(decode_generation_metadata(&bad_outer).is_none());
        }
    }

    #[test]
    fn context_rate_tracker_computes_burn_rate_eta_retention_and_thresholds() {
        let make_ctx = |used: i64, max: i64| AgyContextWindowSnapshot {
            used_tokens: used,
            max_context_tokens: max,
            categories: Vec::new(),
            sampled_at_ms: 0,
            tokens_per_minute: None,
            estimated_time_to_full_secs: None,
            last_compacted_saved_tokens: None,
        };

        // 1. 30-second sample interval, TPM computation, and ETA within 12 hours.
        let mut tracker = ContextRateTracker::default();
        let mut c0 = make_ctx(10_000, 100_000);
        tracker.update(Some("conv-1"), &mut c0, 1_000_000);
        assert_eq!(tracker.samples.len(), 1);
        assert_eq!(c0.tokens_per_minute, None);

        // Within 30s interval: sample is not recorded, no TPM yet.
        let mut c_early = make_ctx(15_000, 100_000);
        tracker.update(Some("conv-1"), &mut c_early, 1_029_999);
        assert_eq!(tracker.samples.len(), 1);
        assert_eq!(c_early.tokens_per_minute, None);

        // At +30s with +3,000 tokens -> 6,000 TPM; remaining = 87,000 -> 870s ETA.
        let mut c1 = make_ctx(13_000, 100_000);
        tracker.update(Some("conv-1"), &mut c1, 1_030_000);
        assert_eq!(tracker.samples.len(), 2);
        assert!((c1.tokens_per_minute.unwrap() - 6_000.0).abs() < 1e-6);
        assert_eq!(c1.estimated_time_to_full_secs, Some(870));

        // 2. 16-sample cap: pushing 20 samples spaced 30s apart keeps only the newest 16.
        let mut cap_tracker = ContextRateTracker::default();
        for i in 0..20i64 {
            let mut c = make_ctx(10_000 + i * 1_000, 500_000);
            cap_tracker.update(Some("conv-cap"), &mut c, i * 30_000);
        }
        assert_eq!(cap_tracker.samples.len(), 16);
        assert_eq!(cap_tracker.samples.first().unwrap().0, 4 * 30_000);
        assert_eq!(cap_tracker.samples.last().unwrap().0, 19 * 30_000);

        // 3. 15-minute retention window prunes stale samples.
        let mut ret_tracker = ContextRateTracker::default();
        let mut r0 = make_ctx(10_000, 200_000);
        ret_tracker.update(Some("conv-ret"), &mut r0, 0);
        let mut r1 = make_ctx(20_000, 200_000);
        ret_tracker.update(Some("conv-ret"), &mut r1, 16 * 60_000);
        assert_eq!(ret_tracker.samples.len(), 1);
        assert_eq!(ret_tracker.samples[0], (16 * 60_000, 20_000));
        assert_eq!(r1.tokens_per_minute, None);

        // 4. Omitted below 2,000 token delta (even when TPM would be >= 500).
        let mut small_delta = ContextRateTracker::default();
        let mut s0 = make_ctx(10_000, 200_000);
        small_delta.update(Some("conv-sd"), &mut s0, 0);
        let mut s1 = make_ctx(11_999, 200_000);
        small_delta.update(Some("conv-sd"), &mut s1, 30_000);
        assert_eq!(s1.tokens_per_minute, None);
        assert_eq!(s1.estimated_time_to_full_secs, None);

        // 5. Omitted below 500 TPM (even when token delta >= 2,000: 2,000 over 5 min = 400 TPM).
        let mut slow_rate = ContextRateTracker::default();
        let mut l0 = make_ctx(10_000, 200_000);
        slow_rate.update(Some("conv-sr"), &mut l0, 0);
        let mut l1 = make_ctx(12_000, 200_000);
        slow_rate.update(Some("conv-sr"), &mut l1, 5 * 60_000);
        assert_eq!(l1.tokens_per_minute, None);
        assert_eq!(l1.estimated_time_to_full_secs, None);

        // 6. ETA omitted when remaining tokens <= 0 or ETA exceeds 12 hours.
        let mut eta_tracker = ContextRateTracker::default();
        let mut e0 = make_ctx(190_000, 200_000);
        eta_tracker.update(Some("conv-eta"), &mut e0, 0);
        let mut e_full = make_ctx(200_000, 200_000);
        eta_tracker.update(Some("conv-eta"), &mut e_full, 60_000);
        assert!((e_full.tokens_per_minute.unwrap() - 10_000.0).abs() < 1e-6);
        assert_eq!(e_full.estimated_time_to_full_secs, None);

        // 1,000 TPM with 1,000,000 remaining tokens -> 1,000 min (> 12h = 720 min) -> ETA omitted.
        let mut long_eta = ContextRateTracker::default();
        let mut g0 = make_ctx(10_000, 1_012_000);
        long_eta.update(Some("conv-long"), &mut g0, 0);
        let mut g1 = make_ctx(12_000, 1_012_000);
        long_eta.update(Some("conv-long"), &mut g1, 2 * 60_000);
        assert!((g1.tokens_per_minute.unwrap() - 1_000.0).abs() < 1e-6);
        assert_eq!(g1.estimated_time_to_full_secs, None);
    }

    #[test]
    fn provider_poll_updates_handles_none_empty_ok_and_disconnected() {
        let mut prov = AgyMonitorProvider::default();

        // None channel.
        assert!(!prov.poll_updates());

        // Empty channel stays in-flight and returns false.
        let (tx, rx) = mpsc::channel();
        prov.attach_test_channel(rx, 1);
        assert!(!prov.poll_updates());
        assert!(prov.in_flight_request_id.is_some());

        // Ok with changed snapshot returns true and clears in-flight.
        let snap = AgyMonitorSnapshot {
            has_local_install: true,
            is_running: true,
            active_model_name: Some("gemini-2.5-pro".into()),
            sampled_at_ms: 42_000,
            ..Default::default()
        };
        tx.send(AgyProbeResponse {
            request_id: 1,
            snapshot: snap.clone(),
        })
        .unwrap();
        assert!(prov.poll_updates());
        assert!(prov.in_flight_request_id.is_none());
        assert!(prov.is_active_run());
        assert_eq!(
            prov.snapshot().active_model_name.as_deref(),
            Some("gemini-2.5-pro")
        );

        // Ok with unchanged snapshot returns false and clears in-flight.
        let (tx2, rx2) = mpsc::channel();
        prov.attach_test_channel(rx2, 2);
        tx2.send(AgyProbeResponse {
            request_id: 2,
            snapshot: snap,
        })
        .unwrap();
        assert!(!prov.poll_updates());
        assert!(prov.in_flight_request_id.is_none());

        // Disconnected channel returns false and clears in-flight.
        let (tx3, rx3) = mpsc::channel::<AgyProbeResponse>();
        drop(tx3);
        prov.attach_test_channel(rx3, 3);
        assert!(!prov.poll_updates());
        assert!(prov.in_flight_request_id.is_none());
        assert!(prov.worker.is_none());
    }

    #[test]
    fn provider_to_running_activity_covers_idle_checklist_context_tones_and_fallbacks() {
        let mut prov = AgyMonitorProvider::new();

        // 1. Valid checklist takes precedence over context window.
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            is_running: true,
            active_model_name: Some("gemini-2.5-pro-high".into()),
            checklist: Some(AgyTaskChecklistProgress {
                done: 3,
                in_progress: 1,
                pending: 0,
                skipped: 0,
                failed: 0,
                total: 4,
                source_step_idx: 10,
            }),
            ..Default::default()
        });
        let cl_act = prov
            .to_running_activity(UiLanguage::En)
            .expect("running checklist activity");
        assert_eq!(cl_act.id, "agy:run");
        assert_eq!(cl_act.title, "G2.5 Pro · High");
        assert_eq!(cl_act.subtitle.as_deref(), Some("3/4 · 75%"));
        assert!((cl_act.progress.unwrap() - 0.75).abs() < 1e-6);
        assert_eq!(prov.peek(), Some(cl_act));

        // 2. Context window Normal, Warning, and Critical tones.
        let cases = [
            (
                100_000,
                "100K / 200K (50%)",
                0.50,
                Rgba::rgb(0x38, 0xBD, 0xF8),
            ),
            (
                164_000,
                "164K / 200K (82%)",
                0.82,
                Rgba::rgb(0xFF, 0xD6, 0x0A),
            ),
            (
                190_000,
                "190K / 200K (95%)",
                0.95,
                Rgba::rgb(0xFF, 0x45, 0x3A),
            ),
        ];
        for (used, expected_sub, expected_prog, expected_color) in cases {
            prov.apply_snapshot(AgyMonitorSnapshot {
                has_local_install: true,
                is_running: true,
                active_model_name: None,
                context_window: Some(AgyContextWindowSnapshot {
                    used_tokens: used,
                    max_context_tokens: 200_000,
                    categories: Vec::new(),
                    sampled_at_ms: 0,
                    tokens_per_minute: None,
                    estimated_time_to_full_secs: None,
                    last_compacted_saved_tokens: None,
                }),
                ..Default::default()
            });
            let act = prov
                .to_running_activity(UiLanguage::En)
                .expect("context activity");
            assert_eq!(act.title, "AGY");
            assert_eq!(act.subtitle.as_deref(), Some(expected_sub));
            assert!((act.progress.unwrap() - expected_prog).abs() < 1e-6);
            assert_eq!(act.accent_color, Some(expected_color));
        }

        // 3. Localized fallback subtitles when neither checklist nor valid context is present.
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            is_running: true,
            active_model_name: Some("   ".into()),
            ..Default::default()
        });
        let en_act = prov
            .to_running_activity(UiLanguage::En)
            .expect("en fallback");
        assert_eq!(en_act.title, "AGY");
        assert_eq!(en_act.subtitle.as_deref(), Some("Running"));
        assert_eq!(en_act.accent_color, Some(Rgba::rgb(0x38, 0xBD, 0xF8)));

        let zh_act = prov
            .to_running_activity(UiLanguage::Zh)
            .expect("zh fallback");
        assert_eq!(zh_act.subtitle.as_deref(), Some("运行中"));

        // 4. Idle snapshot returns None and clears active_activity.
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            is_running: false,
            ..Default::default()
        });
        assert!(prov.to_running_activity(UiLanguage::En).is_none());
        assert!(prov.peek().is_none());
    }

    #[test]
    fn provider_take_critical_alert_selects_lowest_window_reset_and_formats_zh() {
        let mut prov = AgyMonitorProvider::new();
        let make_window = |bucket: &str, kind: &str, frac: f64, reset_ms: i64| AgyPoolWindow {
            bucket_id: bucket.into(),
            window_kind: kind.into(),
            raw_fraction: frac,
            effective_fraction: frac,
            reset_time_ms: Some(reset_ms),
            last_sample_at_ms: 1_000_000,
            is_reset: false,
            tone: classify_quota_tone(Some(frac)),
            observed_tokens: 0,
            observed_requests: 0,
        };
        let make_snap = |reset_5h: i64, reset_weekly: i64| AgyMonitorSnapshot {
            has_local_install: true,
            active_account_key: Some("acct-1".into()),
            accounts: vec![AgyAccountQuota {
                index: 1,
                label: "Work".into(),
                is_active: true,
                pools: vec![AgyPoolGroup {
                    key: "gemini".into(),
                    display_name: "Gemini".into(),
                    short_name: "Gem".into(),
                    window_5h: Some(make_window("gemini_5h", "5h", 0.08, reset_5h)),
                    window_weekly: Some(make_window("gemini_weekly", "weekly", 0.04, reset_weekly)),
                }],
                last_sample_at_ms: Some(1_000_000),
                account_key: "acct-1".into(),
                alias: Some("Work".into()),
            }],
            overall_tone: AgyQuotaTone::Critical,
            lowest_pool_short_name: Some("Gem".into()),
            lowest_fraction: Some(0.04),
            sampled_at_ms: 1_000_000,
            ..Default::default()
        };

        // Lowest-fraction window is window_weekly (0.04) -> reset_time_ms = 2_000_000.
        prov.apply_snapshot(make_snap(1_500_000, 2_000_000));
        let first = prov
            .take_critical_alert(UiLanguage::Zh)
            .expect("first zh critical alert");
        assert_eq!(first.title, "AGY Gem 仅剩 4%");
        assert_eq!(
            prov.last_critical_alert
                .as_ref()
                .and_then(|k| k.reset_time_ms),
            Some(2_000_000)
        );

        // Changing only the higher-fraction 5h reset_time_ms keeps the same dedup key.
        prov.apply_snapshot(make_snap(1_600_000, 2_000_000));
        assert!(prov.take_critical_alert(UiLanguage::Zh).is_none());

        // Changing the lowest-fraction weekly reset_time_ms re-fires the alert.
        prov.apply_snapshot(make_snap(1_600_000, 2_500_000));
        let second = prov
            .take_critical_alert(UiLanguage::En)
            .expect("re-fired alert on new reset_time_ms");
        assert_eq!(second.title, "AGY Gem 4% left");
        assert_eq!(
            prov.last_critical_alert
                .as_ref()
                .and_then(|k| k.reset_time_ms),
            Some(2_500_000)
        );
    }

    #[test]
    fn provider_to_activity_precedence_trait_methods_and_throttle_guards() {
        let mut prov = AgyMonitorProvider::new();

        // IslandProvider trait methods.
        assert_eq!(prov.id(), "agy_quota");
        prov.start();
        assert!(prov.running);
        let (_tx, rx) = mpsc::channel();
        prov.attach_test_channel(rx, 1);
        prov.stop();
        assert!(!prov.running);
        assert!(prov.in_flight_request_id.is_none());

        // to_activity precedence: running wins over critical alert without consuming the alert.
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            active_account_key: Some("acct-1".into()),
            overall_tone: AgyQuotaTone::Critical,
            lowest_pool_short_name: Some("Gem".into()),
            lowest_fraction: Some(0.05),
            is_running: true,
            active_model_name: Some("gemini-2.5-pro".into()),
            ..Default::default()
        });
        let run_act = prov.to_activity(UiLanguage::En).expect("running wins");
        assert_eq!(run_act.id, "agy:run");
        assert_eq!(prov.peek(), Some(run_act));

        // Once idle, to_activity falls through to the unconsumed critical alert.
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            active_account_key: Some("acct-1".into()),
            overall_tone: AgyQuotaTone::Critical,
            lowest_pool_short_name: Some("Gem".into()),
            lowest_fraction: Some(0.05),
            is_running: false,
            ..Default::default()
        });
        let alert_act = prov
            .to_activity(UiLanguage::En)
            .expect("alert fires once idle");
        assert_eq!(alert_act.id, "agy:low");
        assert!(prov.peek().is_none());

        // refresh_local_install_if_due throttle & force guards (no env var mutation).
        let actual_install = has_local_install();
        prov.local_install = !actual_install;
        prov.latest.has_local_install = !actual_install;
        prov.last_install_check_secs = 1_000;
        assert!(!prov.refresh_local_install_if_due(1_000 + INSTALL_REPROBE_SECS - 1, false));
        assert_eq!(prov.last_install_check_secs, 1_000);
        assert_eq!(prov.has_local_install(), !actual_install);

        assert!(prov.refresh_local_install_if_due(1_000 + INSTALL_REPROBE_SECS, false));
        assert_eq!(prov.last_install_check_secs, 1_000 + INSTALL_REPROBE_SECS);
        assert_eq!(prov.has_local_install(), actual_install);
        assert_eq!(prov.snapshot().has_local_install, actual_install);

        // Forced check within throttle window updates timestamp and returns false when unchanged.
        assert!(!prov.refresh_local_install_if_due(1_000 + INSTALL_REPROBE_SECS + 5, true));
        assert_eq!(
            prov.last_install_check_secs,
            1_000 + INSTALL_REPROBE_SECS + 5
        );

        // maybe_refresh guards (never reaches thread spawn).
        let mut disabled_cfg = AppConfig::default();
        disabled_cfg.providers.insert("agy_quota".into(), false);
        let (_tx_dis, rx_dis) = mpsc::channel();
        prov.attach_test_channel(rx_dis, 2);
        prov.maybe_refresh(&disabled_cfg, 2_000, true);
        assert!(prov.in_flight_request_id.is_none());

        let mut enabled_cfg = AppConfig::default();
        enabled_cfg.providers.insert("agy_quota".into(), true);

        // In-flight guard skips without updating last_refresh_secs.
        prov.last_refresh_secs = 2_000;
        let (_tx_busy, rx_busy) = mpsc::channel();
        prov.attach_test_channel(rx_busy, 3);
        prov.maybe_refresh(&enabled_cfg, 3_000, true);
        assert!(prov.in_flight_request_id.is_some());
        assert_eq!(prov.last_refresh_secs, 2_000);
        prov.in_flight_request_id = None;

        // Idle throttle guard (< IDLE_REFRESH_SECS).
        prov.latest.is_running = false;
        prov.last_refresh_secs = 2_000;
        prov.maybe_refresh(&enabled_cfg, 2_000 + IDLE_REFRESH_SECS - 1, false);
        assert!(prov.in_flight_request_id.is_none());
        assert_eq!(prov.last_refresh_secs, 2_000);

        // Active throttle guard (< ACTIVE_REFRESH_SECS).
        prov.latest.is_running = true;
        prov.last_refresh_secs = 2_000;
        prov.maybe_refresh(&enabled_cfg, 2_000 + ACTIVE_REFRESH_SECS - 1, false);
        assert!(prov.in_flight_request_id.is_none());
        assert_eq!(prov.last_refresh_secs, 2_000);
    }

    #[test]
    fn aggregates_multi_turn_generation_blobs_and_prefers_provider_reported_context() {
        let make_blob = |model: &str, inp: u64, cache: u64, out: u64, local_used: u64| {
            let mut e1 = Vec::new();
            encode_len_field(1, b"Chat Messages", &mut e1);
            encode_varint_field(4, local_used, &mut e1);
            let mut breakdown = Vec::new();
            encode_len_field(1, &e1, &mut breakdown);

            let mut stats = Vec::new();
            encode_varint_field(1, local_used, &mut stats);
            encode_len_field(3, &breakdown, &mut stats);
            encode_varint_field(4, 200_000, &mut stats);

            let mut field9 = Vec::new();
            encode_len_field(10, &stats, &mut field9);

            let mut usage = Vec::new();
            if inp > 0 {
                encode_varint_field(2, inp, &mut usage);
            }
            if out > 0 {
                encode_varint_field(3, out, &mut usage);
            }
            if cache > 0 {
                encode_varint_field(5, cache, &mut usage);
            }

            let mut chat = Vec::new();
            encode_len_field(21, model.as_bytes(), &mut chat);
            if !usage.is_empty() {
                encode_len_field(4, &usage, &mut chat);
            }
            encode_len_field(9, &field9, &mut chat);

            let mut gen_blob = Vec::new();
            encode_len_field(1, &chat, &mut gen_blob);
            gen_blob
        };

        // Turn 3 (newest): local estimate only (no provider input/cache tokens yet)
        let b3 = make_blob("gemini-2.5-pro-high", 0, 0, 400, 18_000);
        // Turn 2: provider-reported usage (2000 input + 8000 cache = 10000 prompt, 1200 output)
        let b2 = make_blob("gemini-2.5-pro-high", 2_000, 8_000, 1_200, 11_000);
        // Turn 1: older provider-reported usage
        let b1 = make_blob("gemini-2.5-pro-high", 1_000, 3_000, 800, 4_000);

        let agg = aggregate_generation_blobs([b3.as_slice(), b2.as_slice(), b1.as_slice()]);
        assert_eq!(agg.latest_model.as_deref(), Some("gemini-2.5-pro-high"));
        assert_eq!(agg.decoded_turns, 3);
        assert_eq!(agg.cumulative_input_tokens, 3_000);
        assert_eq!(agg.cumulative_cache_read_tokens, 11_000);
        assert_eq!(agg.cumulative_output_tokens, 2_400);

        // Provider-reported context from b2 wins over b3's estimate.
        let ctx = agg.context_window.expect("context");
        assert_eq!(ctx.used_tokens, 10_000);
        let lg = agg.latest_generation.expect("latest gen");
        assert!(lg.is_provider_reported);
        assert_eq!(lg.input_tokens, 2_000);
        assert_eq!(lg.cache_read_tokens, 8_000);
        assert_eq!(lg.output_tokens, 1_200);
    }

    #[test]
    fn distinguishes_waiting_for_user_and_counts_concurrent_active_sessions() {
        let now_ms = 1_750_000_000_000i64;
        assert_eq!(
            classify_agent_state(now_ms - 10_000, now_ms, Some(2)),
            AgyAgentState::Running
        );
        assert_eq!(
            classify_agent_state(now_ms - 120_000, now_ms, Some(7)),
            AgyAgentState::WaitingForUser
        );
        assert_eq!(
            classify_agent_state(
                now_ms - WAITING_FRESHNESS_WINDOW_MS - 1_000,
                now_ms,
                Some(7)
            ),
            AgyAgentState::Idle
        );

        let tmp =
            std::env::temp_dir().join(format!("dland_agy_concurrent_test_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp);
        std::fs::create_dir_all(&tmp).unwrap();

        let db_run = tmp.join("run.db");
        let db_wait = tmp.join("wait.db");
        std::fs::write(&db_run, b"run-db").unwrap();
        std::fs::write(&db_wait, b"wait-db").unwrap();
        let mtime = file_fingerprint(&db_run).unwrap().modified_ms;

        let mut cache = HashMap::new();
        let mut stats = ProbeStats::default();
        let res = probe_conversations_dir_with_reader(
            &tmp,
            mtime + 5_000,
            &mut cache,
            &mut stats,
            |path, _| {
                let name = path.file_name()?.to_str()?;
                if name == "run.db" {
                    Some(RawConversationRead {
                        conversation_key: Some("k-run".into()),
                        last_step_status: Some(2),
                        model_name: Some("gemini-2.5-pro".into()),
                        checklist_loaded: true,
                        ..Default::default()
                    })
                } else {
                    Some(RawConversationRead {
                        conversation_key: Some("k-wait".into()),
                        last_step_status: Some(7),
                        model_name: Some("claude-sonnet".into()),
                        checklist_loaded: true,
                        ..Default::default()
                    })
                }
            },
        );
        assert_eq!(res.agent_state, AgyAgentState::Running);
        assert!(res.is_running);
        assert_eq!(res.active_session_count, 2);
        assert_eq!(res.model_name.as_deref(), Some("gemini-2.5-pro"));
        assert!(res.last_activity_ms.is_some());

        // Provider emits WaitingForUser activity in ZH & EN.
        let mut prov = AgyMonitorProvider::new();
        prov.apply_snapshot(AgyMonitorSnapshot {
            has_local_install: true,
            agent_state: AgyAgentState::WaitingForUser,
            active_model_name: Some("gemini-2.5-pro".into()),
            checklist: Some(AgyTaskChecklistProgress {
                done: 2,
                in_progress: 1,
                pending: 2,
                skipped: 0,
                failed: 0,
                total: 5,
                source_step_idx: 8,
            }),
            ..Default::default()
        });
        assert!(prov.is_active_run());
        let zh = prov.to_running_activity(UiLanguage::Zh).expect("zh wait");
        assert_eq!(zh.subtitle.as_deref(), Some("待你确认 · 2/5"));
        let en = prov.to_running_activity(UiLanguage::En).expect("en wait");
        assert_eq!(en.subtitle.as_deref(), Some("Waiting · 2/5"));

        let _ = std::fs::remove_dir_all(&tmp);
    }

    #[test]
    fn apply_snapshot_ignores_sampling_timestamps_and_detects_semantic_and_rate_changes() {
        let mut prov = AgyMonitorProvider::new();
        let make_base = |sampled_at_ms: i64| AgyMonitorSnapshot {
            has_local_install: true,
            accounts: vec![AgyAccountQuota {
                index: 0,
                label: "Account 1".into(),
                is_active: true,
                pools: vec![AgyPoolGroup {
                    key: "gem".into(),
                    display_name: "Gemini".into(),
                    short_name: "Gem".into(),
                    window_5h: Some(AgyPoolWindow {
                        bucket_id: "b1".into(),
                        window_kind: "5h".into(),
                        raw_fraction: 0.80,
                        effective_fraction: 0.80,
                        reset_time_ms: Some(2_000_000),
                        last_sample_at_ms: 900_000,
                        is_reset: false,
                        tone: AgyQuotaTone::Ok,
                        observed_tokens: 10_000,
                        observed_requests: 5,
                    }),
                    window_weekly: None,
                }],
                last_sample_at_ms: Some(900_000),
                account_key: "acct-1".into(),
                alias: None,
            }],
            active_account_key: Some("acct-1".into()),
            overall_tone: AgyQuotaTone::Ok,
            lowest_pool_short_name: Some("Gem".into()),
            lowest_fraction: Some(0.80),
            is_running: false,
            agent_state: AgyAgentState::Idle,
            active_model_name: Some("gemini-2.5-pro".into()),
            conversation_key: Some("conv-1".into()),
            context_window: Some(AgyContextWindowSnapshot {
                used_tokens: 60_000,
                max_context_tokens: 200_000,
                categories: vec![AgyContextCategorySlice {
                    kind: AgyContextCategoryKind::ChatMessages,
                    is_instructions_and_tools: false,
                    tokens: 60_000,
                }],
                sampled_at_ms: sampled_at_ms.saturating_sub(500),
                tokens_per_minute: None,
                estimated_time_to_full_secs: None,
                last_compacted_saved_tokens: None,
            }),
            latest_generation: Some(AgyLatestGenerationStats {
                input_tokens: 1_000,
                cache_read_tokens: 9_000,
                output_tokens: 500,
                is_provider_reported: true,
            }),
            session_stats: Some(AgySessionStats {
                total_turns: 2,
                total_steps: 10,
                error_steps: 0,
                cumulative_input_tokens: 2_000,
                cumulative_cache_read_tokens: 18_000,
                cumulative_output_tokens: 1_000,
            }),
            checklist: Some(AgyTaskChecklistProgress {
                done: 1,
                in_progress: 1,
                pending: 2,
                skipped: 0,
                failed: 0,
                total: 4,
                source_step_idx: 3,
            }),
            last_activity_ms: Some(950_000),
            active_session_count: 0,
            sampled_at_ms,
        };

        // First snapshot applies and reports changed = true.
        assert!(prov.apply_snapshot(make_base(1_000_000)));
        assert_eq!(prov.snapshot().sampled_at_ms, 1_000_000);
        assert_eq!(
            prov.snapshot()
                .context_window
                .as_ref()
                .unwrap()
                .sampled_at_ms,
            1_000_000
        );

        // Identical business state with newer sampled_at_ms and context_window.sampled_at_ms:
        // must return false while still advancing internal timestamps.
        let second = make_base(1_012_000);
        assert_ne!(&second, prov.snapshot());
        assert!(!prov.apply_snapshot(second));
        assert_eq!(prov.snapshot().sampled_at_ms, 1_012_000);
        assert_eq!(
            prov.snapshot()
                .context_window
                .as_ref()
                .unwrap()
                .sampled_at_ms,
            1_012_000
        );

        // 1. Quota change returns true immediately.
        let mut quota_changed = make_base(1_024_000);
        quota_changed.lowest_fraction = Some(0.55);
        assert!(prov.apply_snapshot(quota_changed.clone()));
        assert!(!prov.apply_snapshot(AgyMonitorSnapshot {
            sampled_at_ms: 1_036_000,
            ..quota_changed.clone()
        }));

        // 2. Running/agent state change returns true immediately.
        let mut run_changed = AgyMonitorSnapshot {
            sampled_at_ms: 1_039_000,
            is_running: true,
            agent_state: AgyAgentState::Running,
            ..quota_changed
        };
        assert!(prov.apply_snapshot(run_changed.clone()));

        // 3. Model name change returns true immediately.
        run_changed.sampled_at_ms = 1_042_000;
        run_changed.active_model_name = Some("claude-sonnet-4".into());
        assert!(prov.apply_snapshot(run_changed.clone()));

        // 4. Checklist change returns true immediately.
        run_changed.sampled_at_ms = 1_045_000;
        run_changed.checklist.as_mut().unwrap().done = 2;
        assert!(prov.apply_snapshot(run_changed.clone()));

        // 5. Context token growth after >= 30s since last recorded sample (1_036_000) triggers
        //    tokens_per_minute & ETA calculation -> returns true.
        run_changed.sampled_at_ms = 1_070_000;
        run_changed.context_window.as_mut().unwrap().used_tokens = 66_000;
        assert!(prov.apply_snapshot(run_changed.clone()));
        assert!(
            prov.snapshot()
                .context_window
                .as_ref()
                .unwrap()
                .tokens_per_minute
                .is_some()
        );
        assert!(
            prov.snapshot()
                .context_window
                .as_ref()
                .unwrap()
                .estimated_time_to_full_secs
                .is_some()
        );

        // 6. Compaction drop records last_compacted_saved_tokens -> returns true,
        //    unchanged repeat within 10 min returns false, and 10 min expiry clears it -> returns true.
        run_changed.sampled_at_ms = 2_000_000;
        run_changed.context_window.as_mut().unwrap().used_tokens = 20_000;
        assert!(prov.apply_snapshot(run_changed.clone()));
        assert_eq!(
            prov.snapshot()
                .context_window
                .as_ref()
                .unwrap()
                .last_compacted_saved_tokens,
            Some(46_000)
        );

        run_changed.sampled_at_ms = 2_300_000; // +5 min: still active
        assert!(!prov.apply_snapshot(run_changed.clone()));

        run_changed.sampled_at_ms = 2_660_000; // +11 min: expired -> cleared -> UI must update!
        assert!(prov.apply_snapshot(run_changed.clone()));
        assert_eq!(
            prov.snapshot()
                .context_window
                .as_ref()
                .unwrap()
                .last_compacted_saved_tokens,
            None
        );

        run_changed.sampled_at_ms = 2_672_000; // steady again -> no redraw
        assert!(!prov.apply_snapshot(run_changed));
    }

    #[test]
    fn persistent_worker_is_lazy_reuses_same_thread_updates_config_and_discards_cleared_in_flight()
    {
        use std::sync::atomic::{AtomicUsize, Ordering};
        use std::thread::ThreadId;
        use std::time::{Duration, Instant};

        #[derive(Debug, Clone)]
        struct RecordedCall {
            thread_id: ThreadId,
            thread_name: Option<String>,
            salt: Option<String>,
            alias_count: usize,
            hidden_count: usize,
        }

        let calls: Arc<Mutex<Vec<RecordedCall>>> = Arc::new(Mutex::new(Vec::new()));
        let call_counter = Arc::new(AtomicUsize::new(0));
        let (block_started_tx, block_started_rx) = mpsc::channel::<()>();
        let (unblock_tx, unblock_rx) = mpsc::channel::<()>();
        let unblock_rx = Arc::new(Mutex::new(unblock_rx));
        let block_started_tx = Arc::new(Mutex::new(block_started_tx));

        let calls_clone = Arc::clone(&calls);
        let counter_clone = Arc::clone(&call_counter);
        let probe_fn: AgyProbeFn = Arc::new(move |salt, aliases, hidden, _cache| {
            let seq = counter_clone.fetch_add(1, Ordering::SeqCst) + 1;
            calls_clone.lock().unwrap().push(RecordedCall {
                thread_id: std::thread::current().id(),
                thread_name: std::thread::current().name().map(ToString::to_string),
                salt: salt.map(ToString::to_string),
                alias_count: aliases.len(),
                hidden_count: hidden.len(),
            });

            // Block on call #3 to deterministically test clear() while a probe is in-flight.
            if seq == 3 {
                let _ = block_started_tx.lock().unwrap().send(());
                let _ = unblock_rx.lock().unwrap().recv();
                return AgyMonitorSnapshot {
                    has_local_install: true,
                    active_model_name: Some("stale-model-should-be-dropped".into()),
                    sampled_at_ms: 3_000_000,
                    ..Default::default()
                };
            }

            AgyMonitorSnapshot {
                has_local_install: true,
                active_model_name: Some(if seq <= 2 {
                    "gemini-2.5-pro".into()
                } else {
                    "claude-sonnet-4".into()
                }),
                sampled_at_ms: (seq as i64) * 100_000,
                ..Default::default()
            }
        });

        let wait_for_poll = |prov: &mut AgyMonitorProvider| -> bool {
            let deadline = Instant::now() + Duration::from_secs(3);
            while prov.in_flight_request_id.is_some() {
                if prov.poll_updates() {
                    return true;
                }
                assert!(
                    Instant::now() < deadline,
                    "timed out waiting for persistent AGY probe worker"
                );
                std::thread::sleep(Duration::from_millis(2));
            }
            false
        };

        let mut prov = AgyMonitorProvider::with_probe_fn(probe_fn);
        // Lazy spawn: no worker thread created at construction or when disabled.
        assert!(prov.worker.is_none());
        let mut cfg = AppConfig::default();
        cfg.providers.insert("agy_quota".into(), false);
        prov.maybe_refresh(&cfg, 100, true);
        assert!(prov.worker.is_none());

        // Enable AGY and run call #1 -> spawns worker, returns changed = true.
        cfg.providers.insert("agy_quota".into(), true);
        cfg.agy_account_key_salt = Some("salt-v1".into());
        cfg.agy_account_aliases.insert("k1".into(), "Work".into());
        prov.maybe_refresh(&cfg, 100, true);
        assert!(prov.worker.is_some());
        assert!(wait_for_poll(&mut prov));
        assert_eq!(
            prov.snapshot().active_model_name.as_deref(),
            Some("gemini-2.5-pro")
        );

        // Call #2 with identical config and identical visual state (only sampled_at_ms advances):
        // reuses same worker thread, returns changed = false.
        let cached_cfg_ptr = Arc::as_ptr(prov.last_probe_config.as_ref().unwrap());
        prov.maybe_refresh(&cfg, 100 + IDLE_REFRESH_SECS, false);
        assert_eq!(
            Arc::as_ptr(prov.last_probe_config.as_ref().unwrap()),
            cached_cfg_ptr,
            "unchanged config must not re-clone AgyProbeConfig"
        );
        assert!(!wait_for_poll(&mut prov));
        assert_eq!(prov.snapshot().sampled_at_ms, 200_000);

        // Call #3: update config, trigger refresh, wait until worker is mid-flight, then call clear().
        cfg.agy_account_key_salt = Some("salt-v2".into());
        cfg.hidden_agy_account_keys.push("hidden-1".into());
        prov.maybe_refresh(&cfg, 100 + IDLE_REFRESH_SECS * 2, false);
        block_started_rx
            .recv_timeout(Duration::from_secs(3))
            .expect("worker started call #3");
        prov.clear();
        assert!(prov.in_flight_request_id.is_none());
        assert!(prov.snapshot().active_model_name.is_none());

        // Unblock call #3 and give worker time to push its stale response.
        unblock_tx.send(()).unwrap();
        std::thread::sleep(Duration::from_millis(20));
        assert!(!prov.poll_updates());
        assert!(
            prov.snapshot().active_model_name.is_none(),
            "stale in-flight result after clear() must be discarded"
        );

        // Call #4 after clear(): must reuse the exact same worker thread and apply fresh snapshot.
        prov.maybe_refresh(&cfg, 100 + IDLE_REFRESH_SECS * 3, true);
        assert!(wait_for_poll(&mut prov));
        assert_eq!(
            prov.snapshot().active_model_name.as_deref(),
            Some("claude-sonnet-4")
        );

        let recorded = calls.lock().unwrap().clone();
        assert_eq!(recorded.len(), 4);
        let worker_tid = recorded[0].thread_id;
        assert_ne!(worker_tid, std::thread::current().id());
        for (idx, rec) in recorded.iter().enumerate() {
            assert_eq!(
                rec.thread_id,
                worker_tid,
                "call #{} ran on a different thread",
                idx + 1
            );
            assert_eq!(rec.thread_name.as_deref(), Some("dland-agy-probe"));
        }
        assert_eq!(recorded[0].salt.as_deref(), Some("salt-v1"));
        assert_eq!(recorded[0].alias_count, 1);
        assert_eq!(recorded[0].hidden_count, 0);
        assert_eq!(recorded[1].salt.as_deref(), Some("salt-v1"));
        assert_eq!(recorded[2].salt.as_deref(), Some("salt-v2"));
        assert_eq!(recorded[2].hidden_count, 1);
        assert_eq!(recorded[3].salt.as_deref(), Some("salt-v2"));

        // Dropping provider cleanly closes channel and joins the worker thread.
        drop(prov);
    }

    #[test]
    fn apportion_context_categories_covers_guards_fast_path_and_three_tier_remainders() {
        let slice =
            |kind: AgyContextCategoryKind, is_inst: bool, tokens: i64| AgyContextCategorySlice {
                kind,
                is_instructions_and_tools: is_inst,
                tokens,
            };

        // Empty slice and non-positive target_total return input unchanged.
        assert!(apportion_context_categories(&[], 100).is_empty());
        let base = vec![slice(AgyContextCategoryKind::ChatMessages, false, 50)];
        assert_eq!(apportion_context_categories(&base, 0), base);
        assert_eq!(apportion_context_categories(&base, -10), base);

        // All-zero / non-positive weights return empty Vec.
        let non_positive = vec![
            slice(AgyContextCategoryKind::ChatMessages, false, 0),
            slice(AgyContextCategoryKind::Tools, true, -5),
        ];
        assert!(apportion_context_categories(&non_positive, 100).is_empty());

        // Fast path: total_weight == target_total returns input unchanged.
        let exact = vec![
            slice(AgyContextCategoryKind::ChatMessages, false, 60),
            slice(AgyContextCategoryKind::SystemPrompt, true, 40),
        ];
        assert_eq!(apportion_context_categories(&exact, 100), exact);

        // Non-positive weight items are ignored while positive weights are apportioned.
        let mixed = vec![
            slice(AgyContextCategoryKind::Other, false, 0),
            slice(AgyContextCategoryKind::Plugins, true, -10),
            slice(AgyContextCategoryKind::ChatMessages, false, 1),
            slice(AgyContextCategoryKind::SystemPrompt, true, 3),
        ];
        let mixed_out = apportion_context_categories(&mixed, 40);
        assert_eq!(
            mixed_out,
            vec![
                slice(AgyContextCategoryKind::SystemPrompt, true, 30),
                slice(AgyContextCategoryKind::ChatMessages, false, 10),
            ]
        );

        // Tier 1 (largest remainder): weights [2, 3] with target 4 ->
        // weight 2 has q=1, rem=3; weight 3 has q=2, rem=2; remaining=1 goes to weight 2.
        let tier1 = vec![
            slice(AgyContextCategoryKind::Tools, true, 2),
            slice(AgyContextCategoryKind::ChatMessages, false, 3),
        ];
        let tier1_out = apportion_context_categories(&tier1, 4);
        assert_eq!(
            tier1_out,
            vec![
                slice(AgyContextCategoryKind::ChatMessages, false, 2),
                slice(AgyContextCategoryKind::Tools, true, 2),
            ]
        );

        // Tier 2 (equal remainders -> larger original tokens wins even with higher kind discriminant):
        // weights [1, 3] with target 2 -> weight 1: q=0, rem=2; weight 3: q=1, rem=2; remaining=1 -> Tools.
        let tier2 = vec![
            slice(AgyContextCategoryKind::ChatMessages, false, 1),
            slice(AgyContextCategoryKind::Tools, true, 3),
        ];
        let tier2_out = apportion_context_categories(&tier2, 2);
        assert_eq!(
            tier2_out,
            vec![slice(AgyContextCategoryKind::Tools, true, 2)]
        );

        // Tier 3 (equal remainders and equal original tokens -> smaller kind as u8 wins):
        // unsorted input [Tools(2), ChatMessages(0), SystemPrompt(1)] with weights [1, 1, 1], target 4.
        // remaining=1 must go to ChatMessages (discriminant 0).
        let tier3 = vec![
            slice(AgyContextCategoryKind::Tools, true, 1),
            slice(AgyContextCategoryKind::ChatMessages, false, 1),
            slice(AgyContextCategoryKind::SystemPrompt, true, 1),
        ];
        let tier3_out = apportion_context_categories(&tier3, 4);
        assert_eq!(
            tier3_out,
            vec![
                slice(AgyContextCategoryKind::ChatMessages, false, 2),
                slice(AgyContextCategoryKind::SystemPrompt, true, 1),
                slice(AgyContextCategoryKind::Tools, true, 1),
            ]
        );
    }

    #[test]
    fn reconcile_context_with_provider_usage_handles_non_positive_and_positive_totals() {
        let initial = AgyContextWindowSnapshot {
            used_tokens: 100,
            max_context_tokens: 200_000,
            categories: vec![
                AgyContextCategorySlice {
                    kind: AgyContextCategoryKind::ChatMessages,
                    is_instructions_and_tools: false,
                    tokens: 75,
                },
                AgyContextCategorySlice {
                    kind: AgyContextCategoryKind::SystemPrompt,
                    is_instructions_and_tools: true,
                    tokens: 25,
                },
            ],
            sampled_at_ms: 1_000,
            tokens_per_minute: None,
            estimated_time_to_full_secs: None,
            last_compacted_saved_tokens: None,
        };

        // Zero or negative provider usage -> early return (unchanged, false).
        let (unchanged_zero, reconciled_zero) =
            reconcile_context_with_provider_usage(initial.clone(), 0, 0);
        assert!(!reconciled_zero);
        assert_eq!(unchanged_zero, initial);

        let (unchanged_neg, reconciled_neg) =
            reconcile_context_with_provider_usage(initial.clone(), -50, -10);
        assert!(!reconciled_neg);
        assert_eq!(unchanged_neg, initial);

        // Positive provider usage (with negative component clamped to 0) reconciles categories and used_tokens.
        let (updated, reconciled) = reconcile_context_with_provider_usage(initial, -20, 400);
        assert!(reconciled);
        assert_eq!(updated.used_tokens, 400);
        assert_eq!(updated.categories.len(), 2);
        assert_eq!(
            updated.categories[0].kind,
            AgyContextCategoryKind::ChatMessages
        );
        assert_eq!(updated.categories[0].tokens, 300);
        assert_eq!(
            updated.categories[1].kind,
            AgyContextCategoryKind::SystemPrompt
        );
        assert_eq!(updated.categories[1].tokens, 100);
    }

    #[test]
    fn classify_context_category_covers_all_ten_variants_and_normalization() {
        let cases: &[(&[u8], bool, AgyContextCategoryKind)] = &[
            (
                b"Chat Messages",
                false,
                AgyContextCategoryKind::ChatMessages,
            ),
            (
                b"  chat messages\t",
                true,
                AgyContextCategoryKind::ChatMessages,
            ),
            (b"System Prompt", true, AgyContextCategoryKind::SystemPrompt),
            (
                b" SYSTEM PROMPT ",
                false,
                AgyContextCategoryKind::SystemPrompt,
            ),
            (b"Tools", true, AgyContextCategoryKind::Tools),
            (b"  tools  ", false, AgyContextCategoryKind::Tools),
            (b"Mcp Tools", true, AgyContextCategoryKind::McpTools),
            (b"\tmcp tools\n", false, AgyContextCategoryKind::McpTools),
            (b"Skills", true, AgyContextCategoryKind::Skills),
            (b" SKILLS ", false, AgyContextCategoryKind::Skills),
            (b"Rules", true, AgyContextCategoryKind::Rules),
            (b"rules", false, AgyContextCategoryKind::Rules),
            (b"Subagents", false, AgyContextCategoryKind::Subagents),
            (b" SUBAGENTS ", true, AgyContextCategoryKind::Subagents),
            (b"Plugins", true, AgyContextCategoryKind::Plugins),
            (b"plugins", false, AgyContextCategoryKind::Plugins),
            (
                b"Custom Bucket",
                true,
                AgyContextCategoryKind::OtherInstructions,
            ),
            (b"Custom Bucket", false, AgyContextCategoryKind::Other),
            (
                &[0xFF, 0xFE],
                true,
                AgyContextCategoryKind::OtherInstructions,
            ),
            (&[0xFF, 0xFE], false, AgyContextCategoryKind::Other),
        ];

        for &(raw, is_inst, expected) in cases {
            assert_eq!(
                classify_context_category(raw, is_inst),
                expected,
                "failed for raw={raw:?}, is_inst={is_inst}"
            );
        }
    }

    #[test]
    fn parse_checklist_steps_json_covers_all_statuses_and_invalid_fallbacks() {
        let json = br#"[
            {"status": "done"},
            {"status": " COMPLETED "},
            {"status": "in_progress"},
            {"status": "Running"},
            {"status": "skipped"},
            {"status": "  SKIPPED\t"},
            {"status": "failed"},
            {"status": "ERROR"},
            {"status": "queued"},
            {"no_status": true},
            "ignored_non_object"
        ]"#;
        match parse_checklist_steps_json(json, 17) {
            ChecklistParseOutcome::Valid(progress) => {
                assert_eq!(progress.done, 2);
                assert_eq!(progress.in_progress, 2);
                assert_eq!(progress.skipped, 2);
                assert_eq!(progress.failed, 2);
                assert_eq!(progress.pending, 1);
                assert_eq!(progress.total, 9);
                assert_eq!(progress.source_step_idx, 17);
            }
            other => panic!("expected Valid checklist outcome, got {other:?}"),
        }

        assert_eq!(
            parse_checklist_steps_json(b"[]", 1),
            ChecklistParseOutcome::ExplicitEmpty
        );
        assert_eq!(
            parse_checklist_steps_json(b"{}", 2),
            ChecklistParseOutcome::Invalid
        );
        assert_eq!(
            parse_checklist_steps_json(b"not-json", 3),
            ChecklistParseOutcome::Invalid
        );
        assert_eq!(
            parse_checklist_steps_json(br#"[{}, {"status": 123}, null, "x"]"#, 4),
            ChecklistParseOutcome::Invalid
        );
    }

    #[test]
    fn json_as_i64_covers_signed_unsigned_float_overflow_and_non_numeric_values() {
        // Signed i64 values
        assert_eq!(json_as_i64(&serde_json::json!(42)), Some(42));
        assert_eq!(json_as_i64(&serde_json::json!(-99)), Some(-99));
        assert_eq!(json_as_i64(&serde_json::json!(i64::MAX)), Some(i64::MAX));
        assert_eq!(json_as_i64(&serde_json::json!(i64::MIN)), Some(i64::MIN));

        // u64 overflowing i64::MAX -> None
        assert_eq!(json_as_i64(&serde_json::json!((i64::MAX as u64) + 1)), None);
        assert_eq!(json_as_i64(&serde_json::json!(u64::MAX)), None);

        // Finite in-range f64 -> truncated i64
        assert_eq!(json_as_i64(&serde_json::json!(123.75)), Some(123));
        assert_eq!(json_as_i64(&serde_json::json!(-45.9)), Some(-45));

        // Out-of-range f64 -> None
        assert_eq!(json_as_i64(&serde_json::json!(1e30)), None);
        assert_eq!(json_as_i64(&serde_json::json!(-1e30)), None);

        // Non-numeric JSON values -> None
        assert_eq!(json_as_i64(&serde_json::Value::Null), None);
        assert_eq!(json_as_i64(&serde_json::json!(true)), None);
        assert_eq!(json_as_i64(&serde_json::json!("123")), None);
        assert_eq!(json_as_i64(&serde_json::json!([1])), None);
        assert_eq!(json_as_i64(&serde_json::json!({"a": 1})), None);
    }
}
