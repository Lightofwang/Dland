//! Deterministic activity arbitration scheduler ported from Shima's `ActivityScheduler.cs`.
//!
//! Purely driven by an explicit monotonic `now_ms: u64` clock with zero OS threads or
//! timers inside `dland-core`. Callers schedule wakeups using [`ActivityScheduler::next_deadline_ms`].

use std::collections::HashMap;

use crate::activity::{ActivityPriority, ActivitySet, IslandActivity, IslandSlotWeights};

/// Equal-weight main-slot stickiness cooldown preventing rapid cross-provider ping-pong.
pub const EQUAL_WEIGHT_SWITCH_COOLDOWN_MS: u64 = 2_500;

#[derive(Debug, Clone, Copy)]
struct DismissEntry {
    deadline_ms: u64,
    generation: u64,
}

/// Arbitrates resident main-slot activities and transient Split-slot activities.
#[derive(Debug, Default)]
pub struct ActivityScheduler {
    current: HashMap<String, IslandActivity>,
    update_order: HashMap<String, u64>,
    dismiss: HashMap<String, DismissEntry>,
    dismiss_gen_seq: u64,
    sequence: u64,
    main_winner_provider: Option<String>,
    main_winner_since_ms: u64,
    pinned_provider: Option<String>,
    pinned_peek: Option<IslandActivity>,
    dnd_active: bool,
    winner: ActivitySet,
}

impl ActivityScheduler {
    pub fn new() -> Self {
        Self::default()
    }

    /// Inserts or updates a provider's current activity.
    /// Returns `Some(new_set)` only when the visible [`ActivitySet`] changed meaningfully.
    pub fn upsert(
        &mut self,
        provider_id: &str,
        activity: IslandActivity,
        now_ms: u64,
    ) -> Option<ActivitySet> {
        let should_refresh_order = {
            let prev = self.current.get(provider_id);
            if activity.wants_main() {
                match prev {
                    None => true,
                    Some(p) => {
                        !p.wants_main()
                            || p.id != activity.id
                            || activity.reassert_main_slot
                            || IslandSlotWeights::resolve_main_weight(&activity)
                                > IslandSlotWeights::resolve_main_weight(p)
                    }
                }
            } else {
                match prev {
                    None => true,
                    Some(p) => !p.is_same_visual(&activity),
                }
            }
        };

        let ttl = activity.auto_dismiss_after_ms;
        self.current.insert(provider_id.to_string(), activity);
        if should_refresh_order {
            self.sequence += 1;
            self.update_order
                .insert(provider_id.to_string(), self.sequence);
        }

        self.schedule_dismiss(provider_id, ttl, now_ms);
        self.commit_arbitration(now_ms)
    }

    /// Clears a provider's activity and unpins it if it was pinned.
    pub fn clear(&mut self, provider_id: &str, now_ms: u64) -> Option<ActivitySet> {
        self.current.remove(provider_id);
        self.update_order.remove(provider_id);
        self.dismiss.remove(provider_id);
        if self.main_winner_provider.as_deref() == Some(provider_id) {
            self.main_winner_provider = None;
        }
        if self.pinned_provider.as_deref() == Some(provider_id) {
            self.pinned_provider = None;
            self.pinned_peek = None;
        }
        self.commit_arbitration(now_ms)
    }

    /// Expires all transient activities whose deadline is `<= now_ms`.
    pub fn expire_due(&mut self, now_ms: u64) -> Option<ActivitySet> {
        let due_entries: Vec<(String, u64)> = self
            .dismiss
            .iter()
            .filter(|(_, entry)| entry.deadline_ms <= now_ms)
            .map(|(id, entry)| (id.clone(), entry.generation))
            .collect();

        if due_entries.is_empty() {
            return None;
        }

        let mut changed_any = false;
        for (provider_id, generation) in due_entries {
            if self.dismiss.get(&provider_id).map(|e| e.generation) != Some(generation) {
                continue;
            }
            self.dismiss.remove(&provider_id);
            self.current.remove(&provider_id);
            self.update_order.remove(&provider_id);
            if self.main_winner_provider.as_deref() == Some(provider_id.as_str()) {
                self.main_winner_provider = None;
            }
            if self.pinned_provider.as_deref() == Some(provider_id.as_str())
                && self.pinned_peek.is_none()
            {
                self.pinned_provider = None;
            }
            changed_any = true;
        }

        if changed_any {
            self.commit_arbitration(now_ms)
        } else {
            None
        }
    }

    /// Earliest upcoming auto-dismiss deadline for event-loop sleep scheduling.
    pub fn next_deadline_ms(&self) -> Option<u64> {
        self.dismiss.values().map(|e| e.deadline_ms).min()
    }

    /// Temporarily pins a provider (with optional synthesized `peek` taking precedence over live state).
    pub fn pin(
        &mut self,
        provider_id: &str,
        peek: Option<IslandActivity>,
        now_ms: u64,
    ) -> Option<ActivitySet> {
        if self.pinned_provider.as_deref() == Some(provider_id) && self.pinned_peek == peek {
            return None;
        }
        self.pinned_provider = Some(provider_id.to_string());
        self.pinned_peek = peek;
        self.commit_arbitration(now_ms)
    }

    pub fn unpin(&mut self, now_ms: u64) -> Option<ActivitySet> {
        if self.pinned_provider.is_none() && self.pinned_peek.is_none() {
            return None;
        }
        self.pinned_provider = None;
        self.pinned_peek = None;
        self.commit_arbitration(now_ms)
    }

    pub fn clear_pin_if_not(&mut self, provider_id: &str, now_ms: u64) -> Option<ActivitySet> {
        match self.pinned_provider.as_deref() {
            Some(p) if p != provider_id => self.unpin(now_ms),
            _ => None,
        }
    }

    pub fn is_pinned(&self) -> bool {
        self.pinned_provider.is_some()
    }

    /// Returns whether Do Not Disturb mode is currently suppressing Split transient activities.
    pub fn is_dnd(&self) -> bool {
        self.dnd_active
    }

    /// Enables or disables Do Not Disturb mode and re-arbitrates immediately.
    /// When enabled, Split transient activities are suppressed while the resident main slot
    /// continues operating normally. Disabling restores any still-unexpired transient activity.
    pub fn set_dnd(&mut self, active: bool, now_ms: u64) -> Option<ActivitySet> {
        if self.dnd_active == active {
            return None;
        }
        self.dnd_active = active;
        self.commit_arbitration(now_ms)
    }

    pub fn current_of(&self, provider_id: &str) -> Option<&IslandActivity> {
        self.current.get(provider_id)
    }

    pub fn peek_set(&self) -> &ActivitySet {
        &self.winner
    }

    pub fn peek_main(&self) -> Option<&IslandActivity> {
        self.winner.main()
    }

    fn schedule_dismiss(&mut self, provider_id: &str, ttl_ms: Option<u64>, now_ms: u64) {
        self.dismiss.remove(provider_id);
        if let Some(delay) = ttl_ms {
            self.dismiss_gen_seq += 1;
            self.dismiss.insert(
                provider_id.to_string(),
                DismissEntry {
                    deadline_ms: now_ms.saturating_add(delay),
                    generation: self.dismiss_gen_seq,
                },
            );
        }
    }

    fn commit_arbitration(&mut self, now_ms: u64) -> Option<ActivitySet> {
        let next = self.arbitrate(now_ms);
        if self.winner.is_same_visual(&next) {
            // Keep fresh non-visual fields (like live progress) without triggering a UI transition.
            self.winner = next;
            None
        } else {
            self.winner = next.clone();
            Some(next)
        }
    }

    fn arbitrate(&mut self, now_ms: u64) -> ActivitySet {
        // Pinned view wins unconditionally and suppresses Split transient distractions.
        if let Some(pinned_id) = &self.pinned_provider {
            let shown = self
                .pinned_peek
                .clone()
                .or_else(|| self.current.get(pinned_id).cloned());
            if let Some(activity) = shown {
                return ActivitySet {
                    resident: Some(activity),
                    transient: None,
                };
            }
        }

        let sticky_eligible = self.main_winner_provider.is_some()
            && now_ms >= self.main_winner_since_ms
            && (now_ms - self.main_winner_since_ms) < EQUAL_WEIGHT_SWITCH_COOLDOWN_MS;

        let mut resident: Option<&IslandActivity> = None;
        let mut resident_provider: Option<&str> = None;
        let mut resident_weight = i32::MIN;
        let mut resident_sticky = false;
        let mut resident_order = 0u64;

        let mut transient: Option<&IslandActivity> = None;
        let mut transient_order = 0u64;

        for (provider_id, activity) in &self.current {
            let order = self.update_order.get(provider_id).copied().unwrap_or(0);
            if activity.wants_main() && activity.priority > ActivityPriority::Low {
                let weight = IslandSlotWeights::resolve_main_weight(activity);
                let is_sticky = sticky_eligible
                    && self.main_winner_provider.as_deref() == Some(provider_id.as_str());

                if beats_main(
                    weight,
                    is_sticky,
                    order,
                    resident.is_some(),
                    resident_weight,
                    resident_sticky,
                    resident_order,
                ) {
                    resident = Some(activity);
                    resident_provider = Some(provider_id.as_str());
                    resident_weight = weight;
                    resident_sticky = is_sticky;
                    resident_order = order;
                }
            } else if (!activity.wants_main() || activity.auto_dismiss_after_ms.is_some())
                && beats_transient(activity, order, transient, transient_order)
            {
                transient = Some(activity);
                transient_order = order;
            }
        }

        let final_resident = if let Some(r) = resident {
            if self.main_winner_provider.as_deref() != resident_provider {
                self.main_winner_provider = resident_provider.map(str::to_string);
                self.main_winner_since_ms = now_ms;
            }
            Some(r.clone())
        } else {
            self.main_winner_provider = None;
            self.fallback_resident().cloned()
        };

        ActivitySet {
            resident: final_resident,
            transient: if self.dnd_active {
                None
            } else {
                transient.cloned()
            },
        }
    }

    fn fallback_resident(&self) -> Option<&IslandActivity> {
        let mut best: Option<&IslandActivity> = None;
        let mut best_order = 0u64;
        for (provider_id, activity) in &self.current {
            if activity.auto_dismiss_after_ms.is_some() {
                continue;
            }
            let order = self.update_order.get(provider_id).copied().unwrap_or(0);
            if beats_transient(activity, order, best, best_order) {
                best = Some(activity);
                best_order = order;
            }
        }
        best
    }
}

fn beats_main(
    candidate_weight: i32,
    candidate_sticky: bool,
    candidate_order: u64,
    has_best: bool,
    best_weight: i32,
    best_sticky: bool,
    best_order: u64,
) -> bool {
    if !has_best {
        return true;
    }
    if candidate_weight != best_weight {
        return candidate_weight > best_weight;
    }
    if candidate_sticky != best_sticky {
        return candidate_sticky;
    }
    candidate_order > best_order
}

fn beats_transient(
    candidate: &IslandActivity,
    order: u64,
    best: Option<&IslandActivity>,
    best_order: u64,
) -> bool {
    match best {
        None => true,
        Some(b) => {
            candidate.priority > b.priority
                || (candidate.priority == b.priority && order > best_order)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::activity::ActivityPayload;

    #[test]
    fn split_mode_pairs_media_and_transient_event() {
        let mut sched = ActivityScheduler::new();
        let mut clock = IslandActivity::new("clk", "clock", "12:00");
        clock.priority = ActivityPriority::Low;
        sched.upsert("clock", clock, 0);

        let media = IslandActivity::new("song-1", "media", "Track A");
        let set = sched.upsert("media", media, 100).unwrap();
        assert_eq!(set.resident.as_ref().unwrap().title, "Track A");
        assert!(!set.is_split());

        let mut volume = IslandActivity::new("vol", "volume", "68%");
        volume.priority = ActivityPriority::High;
        volume.auto_dismiss_after_ms = Some(2000);
        let split = sched.upsert("volume", volume, 200).unwrap();
        assert!(split.is_split());
        assert_eq!(split.resident.as_ref().unwrap().provider_id, "media");
        assert_eq!(split.transient.as_ref().unwrap().provider_id, "volume");
        assert_eq!(sched.next_deadline_ms(), Some(2200));

        // Renewal extends deadline and does not expire prematurely.
        let mut volume2 = IslandActivity::new("vol", "volume", "72%");
        volume2.priority = ActivityPriority::High;
        volume2.auto_dismiss_after_ms = Some(2000);
        sched.upsert("volume", volume2, 1500);
        assert!(sched.expire_due(2200).is_none());
        let after = sched.expire_due(3500).unwrap();
        assert!(!after.is_split());
        assert_eq!(after.resident.as_ref().unwrap().provider_id, "media");
    }

    #[test]
    fn equal_weight_cooldown_and_order_decoupling() {
        let mut sched = ActivityScheduler::new();
        let a = IslandActivity::new("a1", "provA", "A");
        sched.upsert("provA", a, 1000);

        let b = IslandActivity::new("b1", "provB", "B");
        // Within 2500ms cooldown, provA keeps the slot despite provB arriving.
        assert!(sched.upsert("provB", b.clone(), 1500).is_none());
        assert_eq!(sched.peek_main().unwrap().provider_id, "provA");

        // Routine progress update on provA does not re-emit visual event.
        let mut a_prog = IslandActivity::new("a1", "provA", "A");
        a_prog.progress = Some(0.5);
        let a_prog2 = IslandActivity {
            progress: Some(0.7),
            ..a_prog.clone()
        };
        assert!(sched.upsert("provA", a_prog, 2000).is_some());
        assert!(sched.upsert("provA", a_prog2, 2100).is_none());

        // After cooldown expires, newer-ordered provB takes over.
        let b2 = IslandActivity::new("b2", "provB", "B2");
        let switched = sched.upsert("provB", b2, 4000).unwrap();
        assert_eq!(switched.resident.as_ref().unwrap().provider_id, "provB");
    }

    #[test]
    fn pin_peek_overrides_live_activity_and_suppresses_transient() {
        let mut sched = ActivityScheduler::new();
        let mut alert = IslandActivity::new("alert", "weather", "Storm Warning");
        alert.priority = ActivityPriority::Critical;
        sched.upsert("weather", alert, 0);

        let mut vol = IslandActivity::new("vol", "volume", "40%");
        vol.priority = ActivityPriority::High;
        vol.auto_dismiss_after_ms = Some(2000);
        sched.upsert("volume", vol, 10);

        let mut peek = IslandActivity::new("rain-peek", "weather", "Clear for 4h");
        peek.payload = ActivityPayload::WeatherChart {
            bars: vec![0.0, 0.0, 0.2],
            caption: Some("Next 4h".into()),
            highlight_from: -1,
            highlight_to: -1,
        };
        assert!(!sched.is_pinned());
        let pinned = sched.pin("weather", Some(peek), 20).unwrap();
        assert!(sched.is_pinned());
        assert_eq!(pinned.resident.as_ref().unwrap().id, "rain-peek");
        assert!(pinned.transient.is_none());

        let unpinned = sched.clear_pin_if_not("other", 30).unwrap();
        assert!(!sched.is_pinned());
        assert_eq!(unpinned.resident.as_ref().unwrap().id, "alert");
    }

    #[test]
    fn expired_pinned_transient_clears_pin_and_low_transient_shows_in_split() {
        let mut sched = ActivityScheduler::new();
        let media = IslandActivity::new("song", "media", "Playing");
        sched.upsert("media", media, 0);

        let mut note = IslandActivity::new("n1", "notice", "Hint");
        note.priority = ActivityPriority::Low;
        note.wants_main_slot = true;
        note.auto_dismiss_after_ms = Some(1000);
        let set = sched.upsert("notice", note, 100).unwrap();
        assert!(set.is_split());
        assert_eq!(set.transient.as_ref().unwrap().id, "n1");

        sched.pin("notice", None, 200);
        assert_eq!(sched.peek_main().unwrap().id, "n1");
        let after = sched.expire_due(1100).unwrap();
        assert_eq!(after.resident.as_ref().unwrap().provider_id, "media");
        assert!(after.transient.is_none());
    }

    #[test]
    fn dnd_suppresses_split_transients_preserves_resident_and_restores_unexpired() {
        let mut sched = ActivityScheduler::new();
        assert!(!sched.is_dnd());

        let media = IslandActivity::new("song-1", "media", "Playing Track");
        sched.upsert("media", media, 0);

        let mut volume = IslandActivity::new("vol", "volume", "60%");
        volume.priority = ActivityPriority::High;
        volume.auto_dismiss_after_ms = Some(3_000);
        let split = sched.upsert("volume", volume, 100).unwrap();
        assert!(split.is_split());
        assert_eq!(split.transient.as_ref().unwrap().provider_id, "volume");

        // Enabling DND immediately clears the transient slot while keeping resident media.
        let muted = sched.set_dnd(true, 200).unwrap();
        assert!(sched.is_dnd());
        assert!(!muted.is_split());
        assert_eq!(muted.resident.as_ref().unwrap().provider_id, "media");
        assert!(muted.transient.is_none());
        // Setting DND to the same value is a no-op.
        assert!(sched.set_dnd(true, 210).is_none());

        // New transient notifications arriving during DND do not surface in the Split slot.
        let mut notice = IslandActivity::new("clip", "notice", "Copied");
        notice.priority = ActivityPriority::Critical;
        notice.auto_dismiss_after_ms = Some(2_000);
        assert!(sched.upsert("notice", notice, 500).is_none());
        assert!(sched.peek_set().transient.is_none());
        assert_eq!(sched.peek_main().unwrap().provider_id, "media");

        // Resident updates still surface normally while DND is active.
        let media2 = IslandActivity::new("song-2", "media", "Next Track");
        let resident_update = sched.upsert("media", media2, 600).unwrap();
        assert_eq!(resident_update.resident.as_ref().unwrap().id, "song-2");
        assert!(resident_update.transient.is_none());

        // Disabling DND before expiry restores the highest-priority unexpired transient.
        let restored = sched.set_dnd(false, 1_000).unwrap();
        assert!(!sched.is_dnd());
        assert!(restored.is_split());
        assert_eq!(restored.resident.as_ref().unwrap().id, "song-2");
        assert_eq!(restored.transient.as_ref().unwrap().id, "clip");
    }
}
