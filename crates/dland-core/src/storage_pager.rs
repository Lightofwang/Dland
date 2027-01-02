//! Pure, cross-platform pagination and local wheel-routing state for expanded
//! Dynamic Island storage panels (Clipboard History, File Shelf, Screenshot Gallery).

use std::ops::Range;

use crate::island_state::IslandVisualState;
use crate::squircle::RectF64;

/// Standard Windows mouse wheel detent (`WHEEL_DELTA`).
pub const WHEEL_DELTA: i32 = 120;

/// Expanded storage-type panels that support locally-scoped wheel pagination.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum StoragePanelKind {
    Clipboard,
    Files,
    Screenshots,
}

/// Mouse wheel / trackpad scroll axis.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WheelAxis {
    /// `WM_MOUSEWHEEL`: negative delta scrolls forward (next page), positive scrolls backward.
    Vertical,
    /// `WM_MOUSEHWHEEL`: positive delta scrolls forward (next page), negative scrolls backward.
    Horizontal,
}

/// Per-panel pagination state with sub-detent wheel accumulation for precision touchpads.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct StoragePager {
    page: usize,
    wheel_accum: i32,
}

impl StoragePager {
    pub const fn new() -> Self {
        Self {
            page: 0,
            wheel_accum: 0,
        }
    }

    /// Total number of pages for `total_items` at `page_size` items per page (at least 1).
    pub fn page_count(total_items: usize, page_size: usize) -> usize {
        let size = page_size.max(1);
        total_items.div_ceil(size).max(1)
    }

    /// Returns the clamped 0-based page index for the given item count and page size.
    pub fn current_page(&self, total_items: usize, page_size: usize) -> usize {
        let max_page = Self::page_count(total_items, page_size) - 1;
        self.page.min(max_page)
    }

    /// Returns the item index slice `start..end` visible on the current page.
    pub fn visible_range(&self, total_items: usize, page_size: usize) -> Range<usize> {
        let size = page_size.max(1);
        if total_items == 0 {
            return 0..0;
        }
        let page = self.current_page(total_items, size);
        let start = page.saturating_mul(size).min(total_items);
        let end = start.saturating_add(size).min(total_items);
        start..end
    }

    /// Clamps `page` after deletions or retention pruning. Returns `true` if `page` changed.
    pub fn clamp(&mut self, total_items: usize, page_size: usize) -> bool {
        let pages = Self::page_count(total_items, page_size);
        let clamped = self.page.min(pages - 1);
        let changed = clamped != self.page;
        self.page = clamped;
        if pages <= 1 {
            self.wheel_accum = 0;
        }
        changed
    }

    /// Advances to the next page, wrapping around to page `0` after the last page.
    /// Returns `true` if the active page changed.
    pub fn next_page_wrap(&mut self, total_items: usize, page_size: usize) -> bool {
        let pages = Self::page_count(total_items, page_size);
        let prev = self.page.min(pages - 1);
        self.wheel_accum = 0;
        if pages <= 1 {
            self.page = 0;
            return false;
        }
        self.page = (prev + 1) % pages;
        self.page != prev
    }

    /// Resets pagination to the first page and clears any residual wheel delta.
    pub fn reset(&mut self) {
        self.page = 0;
        self.wheel_accum = 0;
    }

    /// Clears residual sub-detent wheel accumulation without changing the current page.
    pub fn reset_accum(&mut self) {
        self.wheel_accum = 0;
    }

    /// Applies a raw Win32 wheel delta (`WM_MOUSEWHEEL` / `WM_MOUSEHWHEEL`) to this pager.
    ///
    /// Returns `true` when the active page changed (caller should re-render).
    pub fn apply_wheel(
        &mut self,
        delta: i16,
        axis: WheelAxis,
        total_items: usize,
        page_size: usize,
    ) -> bool {
        let pages = Self::page_count(total_items, page_size);
        let max_page = pages - 1;
        self.page = self.page.min(max_page);

        if delta == 0 || pages <= 1 {
            self.wheel_accum = 0;
            return false;
        }

        // Normalize into signed "forward" units where positive = next page, negative = prev page.
        let forward_delta = match axis {
            WheelAxis::Vertical => -(delta as i32),
            WheelAxis::Horizontal => delta as i32,
        };

        // Reset residual sub-detent accumulation immediately on direction reversal.
        if (self.wheel_accum > 0 && forward_delta < 0)
            || (self.wheel_accum < 0 && forward_delta > 0)
        {
            self.wheel_accum = 0;
        }

        self.wheel_accum = self.wheel_accum.saturating_add(forward_delta);
        let steps = self.wheel_accum / WHEEL_DELTA;
        if steps == 0 {
            return false;
        }
        self.wheel_accum -= steps * WHEEL_DELTA;

        let prev_page = self.page;
        let next_page = if steps > 0 {
            self.page.saturating_add(steps as usize).min(max_page)
        } else {
            self.page.saturating_sub(steps.unsigned_abs() as usize)
        };
        self.page = next_page;

        // Avoid building up residual debt against the start/end boundary.
        if (self.page == 0 && self.wheel_accum < 0)
            || (self.page == max_page && self.wheel_accum > 0)
        {
            self.wheel_accum = 0;
        }

        self.page != prev_page
    }
}

/// Independent pagination state for each expanded storage panel.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct StoragePanelPagers {
    pub clipboard: StoragePager,
    pub files: StoragePager,
    pub screenshots: StoragePager,
}

impl StoragePanelPagers {
    pub const fn new() -> Self {
        Self {
            clipboard: StoragePager::new(),
            files: StoragePager::new(),
            screenshots: StoragePager::new(),
        }
    }

    pub const fn pager(&self, kind: StoragePanelKind) -> &StoragePager {
        match kind {
            StoragePanelKind::Clipboard => &self.clipboard,
            StoragePanelKind::Files => &self.files,
            StoragePanelKind::Screenshots => &self.screenshots,
        }
    }

    pub fn pager_mut(&mut self, kind: StoragePanelKind) -> &mut StoragePager {
        match kind {
            StoragePanelKind::Clipboard => &mut self.clipboard,
            StoragePanelKind::Files => &mut self.files,
            StoragePanelKind::Screenshots => &mut self.screenshots,
        }
    }

    pub fn reset_panel(&mut self, kind: StoragePanelKind) {
        self.pager_mut(kind).reset();
    }

    pub fn reset_all(&mut self) {
        self.clipboard.reset();
        self.files.reset();
        self.screenshots.reset();
    }
}

/// Determines whether a mouse wheel / trackpad scroll event at `cursor_dip` must be
/// routed strictly locally to an expanded storage panel instead of global/island wheel actions.
pub fn should_route_wheel_to_storage_panel(
    visual_state: IslandVisualState,
    active_storage_panel: Option<StoragePanelKind>,
    body_rect: RectF64,
    cursor_dip: (f64, f64),
    drag_in_progress: bool,
) -> Option<StoragePanelKind> {
    if visual_state != IslandVisualState::Expanded || drag_in_progress {
        return None;
    }
    let panel = active_storage_panel?;
    if body_rect.contains(cursor_dip.0, cursor_dip.1) {
        Some(panel)
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn browses_full_capacity_for_clipboard_50_files_30_and_screenshots_24() {
        // Clipboard: 50 items, 3 per page -> 17 pages (last page has 2 items: 48..50).
        let mut clip = StoragePager::new();
        assert_eq!(StoragePager::page_count(50, 3), 17);
        assert_eq!(clip.visible_range(50, 3), 0..3);
        for expected_page in 1..17 {
            assert!(clip.apply_wheel(-120, WheelAxis::Vertical, 50, 3));
            assert_eq!(clip.current_page(50, 3), expected_page);
        }
        assert_eq!(clip.visible_range(50, 3), 48..50);
        // Scrolling further past last page is a no-op.
        assert!(!clip.apply_wheel(-120, WheelAxis::Vertical, 50, 3));
        assert_eq!(clip.visible_range(50, 3), 48..50);

        // File Shelf: 30 items, 3 per page -> 10 pages (last page: 27..30).
        let mut files = StoragePager::new();
        assert_eq!(StoragePager::page_count(30, 3), 10);
        assert!(files.apply_wheel(-120 * 9, WheelAxis::Vertical, 30, 3));
        assert_eq!(files.current_page(30, 3), 9);
        assert_eq!(files.visible_range(30, 3), 27..30);

        // Screenshot Gallery: 24 items, 3 per page -> 8 pages (last page: 21..24).
        let mut shots = StoragePager::new();
        assert_eq!(StoragePager::page_count(24, 3), 8);
        for expected_page in 1..8 {
            assert!(shots.apply_wheel(120, WheelAxis::Horizontal, 24, 3));
            assert_eq!(shots.current_page(24, 3), expected_page);
        }
        assert_eq!(shots.visible_range(24, 3), 21..24);
        assert!(shots.apply_wheel(-120, WheelAxis::Horizontal, 24, 3));
        assert_eq!(shots.visible_range(24, 3), 18..21);
    }

    #[test]
    fn empty_and_single_page_lists_are_safe_no_ops() {
        let mut pager = StoragePager::new();
        assert_eq!(StoragePager::page_count(0, 3), 1);
        assert_eq!(pager.visible_range(0, 3), 0..0);
        assert!(!pager.apply_wheel(-120, WheelAxis::Vertical, 0, 3));

        assert_eq!(StoragePager::page_count(3, 3), 1);
        assert_eq!(pager.visible_range(3, 3), 0..3);
        assert!(!pager.apply_wheel(-120, WheelAxis::Vertical, 3, 3));
        assert!(!pager.apply_wheel(120, WheelAxis::Vertical, 3, 3));
        assert_eq!(pager.current_page(3, 3), 0);
    }

    #[test]
    fn accumulates_sub_detent_touchpad_deltas_and_resets_on_reversal() {
        let mut pager = StoragePager::new();
        // Four -30 vertical deltas sum to -120 -> advance 1 page.
        assert!(!pager.apply_wheel(-30, WheelAxis::Vertical, 12, 3));
        assert!(!pager.apply_wheel(-30, WheelAxis::Vertical, 12, 3));
        assert!(!pager.apply_wheel(-30, WheelAxis::Vertical, 12, 3));
        assert!(pager.apply_wheel(-30, WheelAxis::Vertical, 12, 3));
        assert_eq!(pager.current_page(12, 3), 1);

        // Partial forward delta followed by reversal should discard the forward remainder.
        assert!(!pager.apply_wheel(-60, WheelAxis::Vertical, 12, 3));
        assert!(!pager.apply_wheel(60, WheelAxis::Vertical, 12, 3));
        assert!(pager.apply_wheel(60, WheelAxis::Vertical, 12, 3));
        assert_eq!(pager.current_page(12, 3), 0);
    }

    #[test]
    fn clamps_page_on_deletion_and_resets_on_addition_or_collapse() {
        let mut pagers = StoragePanelPagers::new();
        // 4 items -> 2 pages; move to page 1 (item index 3..4).
        assert!(
            pagers
                .clipboard
                .apply_wheel(-120, WheelAxis::Vertical, 4, 3)
        );
        assert_eq!(pagers.clipboard.visible_range(4, 3), 3..4);

        // Deleting the last item leaves 3 items (1 page) -> clamp snaps back to page 0.
        assert!(pagers.clipboard.clamp(3, 3));
        assert_eq!(pagers.clipboard.current_page(3, 3), 0);
        assert_eq!(pagers.clipboard.visible_range(3, 3), 0..3);

        // Independent panel states + reset_all on collapse.
        assert!(pagers.files.apply_wheel(-120, WheelAxis::Vertical, 9, 3));
        assert!(
            pagers
                .screenshots
                .apply_wheel(-240, WheelAxis::Vertical, 12, 3)
        );
        assert_eq!(pagers.files.current_page(9, 3), 1);
        assert_eq!(pagers.screenshots.current_page(12, 3), 2);
        pagers.reset_panel(StoragePanelKind::Files);
        assert_eq!(pagers.files.current_page(9, 3), 0);
        assert_eq!(pagers.screenshots.current_page(12, 3), 2);
        pagers.reset_all();
        assert_eq!(pagers.screenshots.current_page(12, 3), 0);
    }

    #[test]
    fn wheel_routing_is_strictly_scoped_to_expanded_storage_panel_body() {
        let body = RectF64::from_xywh(230.0, 8.0, 420.0, 140.0);
        let inside = (350.0, 80.0);
        let on_toolbar = (350.0, 175.0);
        let outside_left = (100.0, 80.0);

        // Allowed: Expanded + storage panel + cursor inside body + no drag.
        for kind in [
            StoragePanelKind::Clipboard,
            StoragePanelKind::Files,
            StoragePanelKind::Screenshots,
        ] {
            assert_eq!(
                should_route_wheel_to_storage_panel(
                    IslandVisualState::Expanded,
                    Some(kind),
                    body,
                    inside,
                    false
                ),
                Some(kind)
            );
        }

        // Blocked: Collapsed Pill or Dot.
        assert_eq!(
            should_route_wheel_to_storage_panel(
                IslandVisualState::Pill,
                Some(StoragePanelKind::Clipboard),
                body,
                inside,
                false
            ),
            None
        );
        assert_eq!(
            should_route_wheel_to_storage_panel(
                IslandVisualState::Dot,
                Some(StoragePanelKind::Screenshots),
                body,
                inside,
                false
            ),
            None
        );

        // Blocked: Non-storage panel (Clock/Media/Weather/Power/AgyQuota -> None).
        assert_eq!(
            should_route_wheel_to_storage_panel(
                IslandVisualState::Expanded,
                None,
                body,
                inside,
                false
            ),
            None
        );

        // Blocked: Cursor on bottom toolbar or outside body.
        assert_eq!(
            should_route_wheel_to_storage_panel(
                IslandVisualState::Expanded,
                Some(StoragePanelKind::Clipboard),
                body,
                on_toolbar,
                false
            ),
            None
        );
        assert_eq!(
            should_route_wheel_to_storage_panel(
                IslandVisualState::Expanded,
                Some(StoragePanelKind::Files),
                body,
                outside_left,
                false
            ),
            None
        );

        // Blocked: Drag gesture in progress.
        assert_eq!(
            should_route_wheel_to_storage_panel(
                IslandVisualState::Expanded,
                Some(StoragePanelKind::Screenshots),
                body,
                inside,
                true
            ),
            None
        );
    }

    #[test]
    fn next_page_wrap_cycles_pages_and_noops_on_single_page() {
        let mut pager = StoragePager::new();
        assert!(!pager.next_page_wrap(0, 3));
        assert!(!pager.next_page_wrap(3, 3));
        assert_eq!(pager.current_page(3, 3), 0);

        // 7 items at 3 per page -> 3 pages: 0 -> 1 -> 2 -> 0
        assert!(pager.next_page_wrap(7, 3));
        assert_eq!(pager.current_page(7, 3), 1);
        assert_eq!(pager.visible_range(7, 3), 3..6);

        assert!(pager.next_page_wrap(7, 3));
        assert_eq!(pager.current_page(7, 3), 2);
        assert_eq!(pager.visible_range(7, 3), 6..7);

        assert!(pager.next_page_wrap(7, 3));
        assert_eq!(pager.current_page(7, 3), 0);
        assert_eq!(pager.visible_range(7, 3), 0..3);
    }
}
