//! Right-click bottom view toolbar catalog and ordering logic.
//!
//! Includes `screenshot` and `agy_quota`; removes `plugins` and `airpods`.

use std::collections::HashSet;

pub const DEFAULT_TOOLBAR_ORDER: &[&str] = &[
    "media",
    "screenshot",
    "weather",
    "clock",
    "power",
    "system_monitor",
    "agy_quota",
    "shelf:clipboard",
    "shelf:files",
];

/// Resolves visible toolbar item IDs honoring user order, hidden entries, and module enablement.
pub fn resolve_visible(
    order: &[String],
    hidden: &[String],
    is_enabled: impl Fn(&str) -> bool,
) -> Vec<String> {
    let hidden_set: HashSet<&str> = hidden.iter().map(String::as_str).collect();
    let known: HashSet<&str> = DEFAULT_TOOLBAR_ORDER.iter().copied().collect();
    let mut seen: HashSet<&str> = HashSet::new();
    let mut out = Vec::with_capacity(DEFAULT_TOOLBAR_ORDER.len());

    for id in order {
        let key = id.as_str();
        if !known.contains(key) || !seen.insert(key) {
            continue;
        }
        if !hidden_set.contains(key) && is_enabled(key) {
            out.push(id.clone());
        }
    }

    for &key in DEFAULT_TOOLBAR_ORDER {
        if seen.insert(key) && !hidden_set.contains(key) && is_enabled(key) {
            out.push(key.to_string());
        }
    }

    out
}

/// Drops unknown/removed IDs (like legacy `"plugins"` or `"airpods"`) and deduplicates.
pub fn sanitize_toolbar_ids(ids: &[String]) -> Vec<String> {
    let known: HashSet<&str> = DEFAULT_TOOLBAR_ORDER.iter().copied().collect();
    let mut seen = HashSet::new();
    ids.iter()
        .filter(|id| known.contains(id.as_str()) && seen.insert(id.as_str()))
        .cloned()
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn orders_filters_and_drops_legacy_plugins() {
        let order = vec![
            "screenshot".into(),
            "plugins".into(),
            "clock".into(),
            "screenshot".into(),
        ];
        let hidden = vec!["weather".into()];
        let visible = resolve_visible(&order, &hidden, |id| id != "power");
        assert_eq!(
            visible,
            vec![
                "screenshot",
                "clock",
                "media",
                "system_monitor",
                "agy_quota",
                "shelf:clipboard",
                "shelf:files"
            ]
        );
    }

    #[test]
    fn registers_system_monitor_and_keeps_removed_modules_excluded() {
        assert!(DEFAULT_TOOLBAR_ORDER.contains(&"system_monitor"));
        assert!(!DEFAULT_TOOLBAR_ORDER.contains(&"airpods"));
        assert!(!DEFAULT_TOOLBAR_ORDER.contains(&"plugins"));
        let sanitized = sanitize_toolbar_ids(&[
            "system_monitor".into(),
            "airpods".into(),
            "plugins".into(),
            "system_monitor".into(),
        ]);
        assert_eq!(sanitized, vec!["system_monitor"]);
    }
}
