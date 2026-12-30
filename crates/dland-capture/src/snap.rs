//! Window & UI Automation child-control edge snapping geometry and candidate ranking.

use std::collections::{HashMap, HashSet, VecDeque};
use std::sync::mpsc;
use std::sync::{Arc, Condvar, Mutex};
use std::time::Duration;

use dland_core::annotation::RectI32;

const MIN_SNAP_EXTENT_PX: i32 = 8;
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) const MIN_TOP_LEVEL_WINDOW_EXTENT_PX: i32 = 16;
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) const MAX_UIA_CONTROLS_PER_WINDOW: usize = 120;
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) const MAX_UIA_DEPTH: u8 = 4;
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) const MAX_UIA_QUERY_BUDGET: Duration = Duration::from_millis(25);

/// A candidate snap rectangle collected from DWM top-level windows or UIA child controls.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SnapCandidate {
    pub rect: RectI32,
    /// Lower Z-order is closer to the foreground (0 = topmost).
    pub z_order: usize,
    /// `true` when discovered via UI Automation element tree inside a window.
    pub is_uia_control: bool,
}

/// A visible top-level window snapshot entry pairing an opaque handle identifier
/// (`HWND` cast to `isize` on Windows) with its precomputed DWM `SnapCandidate`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct WindowSnapTarget {
    pub id: isize,
    pub candidate: SnapCandidate,
}

#[derive(Debug, Clone, Copy)]
struct PendingSnapRequest {
    id: isize,
    z_order: usize,
}

#[derive(Default)]
struct SnapWorkerState {
    pending: Option<PendingSnapRequest>,
    in_flight: Option<isize>,
    shutdown: bool,
}

/// Cross-platform asynchronous window/control snap coordinator.
///
/// Precomputes `window_candidates` once per snapshot, serves `snap_at` without blocking
/// the UI thread (immediately returning DWM window bounds on a cache miss), coalesces
/// unstarted hover targets onto a single pending slot for a dedicated worker thread, and
/// drains completed child-control lists into a per-window cache.
pub struct AsyncSnapCore {
    windows: Vec<WindowSnapTarget>,
    window_candidates: Vec<SnapCandidate>,
    uia_cache: HashMap<isize, Vec<SnapCandidate>>,
    shared: Arc<(Mutex<SnapWorkerState>, Condvar)>,
    completed_rx: mpsc::Receiver<(isize, Vec<SnapCandidate>)>,
}

impl AsyncSnapCore {
    /// Creates an `AsyncSnapCore` backed by one dedicated worker thread.
    ///
    /// `init_provider` runs on the worker thread so thread-bound resources (such as an MTA
    /// `ComGuard` and `IUIAutomation`) are created and dropped exclusively on that thread.
    /// If `init_provider` returns `None` or thread spawning fails, `AsyncSnapCore` degrades
    /// gracefully to DWM-only window snapping.
    pub fn with_worker_setup<FInit, FQuery, FNotify>(
        windows: Vec<WindowSnapTarget>,
        thread_name: &str,
        init_provider: FInit,
        on_completed: FNotify,
    ) -> Self
    where
        FInit: FnOnce() -> Option<FQuery> + Send + 'static,
        FQuery: FnMut(isize, usize) -> Vec<SnapCandidate> + 'static,
        FNotify: Fn() + Send + 'static,
    {
        let window_candidates: Vec<SnapCandidate> = windows.iter().map(|w| w.candidate).collect();
        let shared = Arc::new((Mutex::new(SnapWorkerState::default()), Condvar::new()));
        let (completed_tx, completed_rx) = mpsc::channel();

        let shared_worker = Arc::clone(&shared);
        let spawn_res = std::thread::Builder::new()
            .name(thread_name.to_string())
            .spawn(move || {
                let Some(mut query_fn) = init_provider() else {
                    let (lock, _) = &*shared_worker;
                    let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
                    state.pending = None;
                    state.shutdown = true;
                    return;
                };

                let mut queried: HashSet<isize> = HashSet::new();
                loop {
                    let req = {
                        let (lock, cvar) = &*shared_worker;
                        let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
                        loop {
                            if state.shutdown {
                                state.in_flight = None;
                                return;
                            }
                            if let Some(next) = state.pending.take() {
                                state.in_flight = Some(next.id);
                                break next;
                            }
                            state = cvar.wait(state).unwrap_or_else(|e| e.into_inner());
                        }
                    };

                    if queried.insert(req.id) {
                        let controls = query_fn(req.id, req.z_order);
                        let send_ok = completed_tx.send((req.id, controls)).is_ok();
                        let is_shutdown = {
                            let (lock, _) = &*shared_worker;
                            let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
                            state.in_flight = None;
                            state.shutdown
                        };
                        if send_ok && !is_shutdown {
                            on_completed();
                        }
                    } else {
                        let (lock, _) = &*shared_worker;
                        let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
                        state.in_flight = None;
                    }
                }
            });

        if spawn_res.is_err() {
            let (lock, _) = &*shared;
            let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
            state.shutdown = true;
        }

        Self {
            windows,
            window_candidates,
            uia_cache: HashMap::new(),
            shared,
            completed_rx,
        }
    }

    /// Drains all completed child-control queries from the worker channel into the cache.
    /// Returns the number of newly cached window entries.
    pub fn drain_completed(&mut self) -> usize {
        let mut drained = 0usize;
        while let Ok((id, controls)) = self.completed_rx.try_recv() {
            self.uia_cache.insert(id, controls);
            drained += 1;
        }
        drained
    }

    /// Computes the best snap rectangle under `(cursor_x, cursor_y)` without blocking.
    ///
    /// On a UIA cache miss, updates the worker's single pending slot (coalescing any older
    /// unstarted hover target), wakes the worker, and returns the DWM window rect immediately.
    pub fn snap_at(&mut self, cursor_x: i32, cursor_y: i32, monitor_bounds: RectI32) -> RectI32 {
        self.drain_completed();

        let top_win = self
            .windows
            .iter()
            .filter_map(|w| {
                let clipped = intersect_rect(w.candidate.rect, monitor_bounds)?;
                if clipped.width >= MIN_SNAP_EXTENT_PX
                    && clipped.height >= MIN_SNAP_EXTENT_PX
                    && clipped.contains(cursor_x, cursor_y)
                {
                    Some(w)
                } else {
                    None
                }
            })
            .min_by_key(|w| w.candidate.z_order)
            .copied();

        let uia_controls: &[SnapCandidate] = if let Some(win) = top_win {
            if let Some(cached) = self.uia_cache.get(&win.id) {
                cached.as_slice()
            } else {
                self.enqueue_target(win.id, win.candidate.z_order);
                &[]
            }
        } else {
            &[]
        };

        pick_snap_rect(
            &self.window_candidates,
            uia_controls,
            cursor_x,
            cursor_y,
            monitor_bounds,
        )
    }

    fn enqueue_target(&self, id: isize, z_order: usize) {
        let (lock, cvar) = &*self.shared;
        let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
        if state.shutdown {
            return;
        }
        if state.in_flight == Some(id) {
            // Already querying this target; clear any stale queued hover target.
            state.pending = None;
            return;
        }
        if state.pending.is_some_and(|p| p.id == id) {
            return;
        }
        state.pending = Some(PendingSnapRequest { id, z_order });
        cvar.notify_one();
    }
}

impl Drop for AsyncSnapCore {
    fn drop(&mut self) {
        let (lock, cvar) = &*self.shared;
        let mut state = lock.lock().unwrap_or_else(|e| e.into_inner());
        state.pending = None;
        state.shutdown = true;
        cvar.notify_all();
        // Intentionally do NOT call `JoinHandle::join()`: a hung target process during
        // cross-process UIA traversal must never block screenshot overlay teardown.
    }
}

/// Intersects `a` with `b`, returning `None` if the intersection is empty.
pub fn intersect_rect(a: RectI32, b: RectI32) -> Option<RectI32> {
    let left = a.x.max(b.x);
    let top = a.y.max(b.y);
    let right = a.right().min(b.right());
    let bottom = a.bottom().min(b.bottom());
    let w = right - left;
    let h = bottom - top;
    if w > 0 && h > 0 {
        Some(RectI32::new(left, top, w, h))
    } else {
        None
    }
}

/// Picks the best snap rectangle under `(cursor_x, cursor_y)` in virtual screen coordinates:
/// 1. Finds the topmost DWM window containing the cursor (clipped to `monitor_bounds`).
/// 2. If a valid UIA child control under the cursor fits within that topmost window (with small
///    border tolerance), prefers the smallest-area UIA control for surgical sub-element snapping.
/// 3. Falls back to the topmost DWM window, or finally the full `monitor_bounds`.
pub fn pick_snap_rect(
    windows: &[SnapCandidate],
    uia_controls: &[SnapCandidate],
    cursor_x: i32,
    cursor_y: i32,
    monitor_bounds: RectI32,
) -> RectI32 {
    let top_window = windows
        .iter()
        .filter(|c| !c.is_uia_control)
        .filter_map(|c| {
            let clipped = intersect_rect(c.rect, monitor_bounds)?;
            if clipped.width >= MIN_SNAP_EXTENT_PX
                && clipped.height >= MIN_SNAP_EXTENT_PX
                && clipped.contains(cursor_x, cursor_y)
            {
                Some((c.z_order, clipped))
            } else {
                None
            }
        })
        .min_by_key(|(z, _)| *z)
        .map(|(_, rect)| rect);

    let clip_scope = top_window.unwrap_or(monitor_bounds);
    let scope_area = (clip_scope.width as i64) * (clip_scope.height as i64);

    let best_uia = uia_controls
        .iter()
        .filter_map(|c| {
            let clipped = intersect_rect(c.rect, clip_scope)?;
            if clipped.width >= MIN_SNAP_EXTENT_PX
                && clipped.height >= MIN_SNAP_EXTENT_PX
                && clipped.contains(cursor_x, cursor_y)
            {
                let area = (clipped.width as i64) * (clipped.height as i64);
                // Ignore UIA nodes that are essentially identical to the full window or tiny noise.
                if area < scope_area {
                    Some((area, clipped))
                } else {
                    None
                }
            } else {
                None
            }
        })
        .min_by_key(|(area, _)| *area)
        .map(|(_, rect)| rect);

    best_uia.or(top_window).unwrap_or(monitor_bounds)
}

/// Platform-independent snapshot of a candidate top-level window's attributes
/// evaluated against the 7 DWM snap eligibility rules.
#[cfg_attr(not(windows), allow(dead_code))]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct TopLevelWindowProbe {
    pub id: isize,
    pub is_visible: bool,
    pub is_iconic: bool,
    /// `Some(cloaked_flags)` when `DWMWA_CLOAKED` succeeded; `None` if unavailable.
    pub dwm_cloaked: Option<u32>,
    pub is_tool_window: bool,
    pub is_transparent: bool,
    /// `Some(alpha)` when `WS_EX_LAYERED` is set and `GetLayeredWindowAttributes`
    /// succeeded with `LWA_ALPHA`; `None` otherwise.
    pub layered_alpha: Option<u8>,
    /// Window bounds (`DWMWA_EXTENDED_FRAME_BOUNDS` preferred, `GetWindowRect` fallback).
    pub rect: Option<RectI32>,
}

/// Evaluates the 7 top-level window eligibility rules:
/// 1. Not in `excluded_ids`
/// 2. Visible (`is_visible`)
/// 3. Not minimized (`!is_iconic`)
/// 4. Not DWM-cloaked (`dwm_cloaked == None || dwm_cloaked == Some(0)`)
/// 5. Not `WS_EX_TOOLWINDOW` and not `WS_EX_TRANSPARENT`
/// 6. Not a zero-alpha layered window (`layered_alpha != Some(0)`)
/// 7. Has valid bounds of at least `16×16` physical pixels
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn filter_top_level_window(
    probe: &TopLevelWindowProbe,
    excluded_ids: &[isize],
) -> Option<RectI32> {
    if excluded_ids.contains(&probe.id) {
        return None;
    }
    if !probe.is_visible || probe.is_iconic {
        return None;
    }
    if probe.dwm_cloaked.is_some_and(|c| c != 0) {
        return None;
    }
    if probe.is_tool_window || probe.is_transparent {
        return None;
    }
    if probe.layered_alpha == Some(0) {
        return None;
    }
    let rect = probe.rect?;
    if rect.width < MIN_TOP_LEVEL_WINDOW_EXTENT_PX || rect.height < MIN_TOP_LEVEL_WINDOW_EXTENT_PX {
        return None;
    }
    Some(rect)
}

/// Abstraction over UI Automation tree traversal (COM `IUIAutomationTreeWalker` on Windows,
/// in-memory mock trees in cross-platform unit tests).
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) trait UiaTreeWalker {
    type Node: Clone;

    fn first_child(&mut self, node: &Self::Node) -> Option<Self::Node>;
    fn next_sibling(&mut self, node: &Self::Node) -> Option<Self::Node>;
    fn is_offscreen(&mut self, node: &Self::Node) -> bool;
    fn bounding_rect(&mut self, node: &Self::Node) -> Option<RectI32>;
}

/// Walks UIA control-view children via bounded breadth-first traversal (`MAX_UIA_DEPTH`,
/// `MAX_UIA_CONTROLS_PER_WINDOW`, and a caller-supplied `budget_exceeded` check) so large
/// Chrome/Electron/VS Code DOM trees never stall the UI thread.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn traverse_uia_controls_bounded<W: UiaTreeWalker>(
    walker: &mut W,
    root: W::Node,
    z_order: usize,
    mut budget_exceeded: impl FnMut() -> bool,
) -> Vec<SnapCandidate> {
    let mut queue: VecDeque<(W::Node, u8)> = VecDeque::with_capacity(32);
    let mut out = Vec::with_capacity(32);
    queue.push_back((root, 0));

    while let Some((node, depth)) = queue.pop_front() {
        if out.len() >= MAX_UIA_CONTROLS_PER_WINDOW || budget_exceeded() {
            break;
        }
        if depth >= MAX_UIA_DEPTH {
            continue;
        }

        let mut child_opt = walker.first_child(&node);
        while let Some(child) = child_opt {
            if out.len() >= MAX_UIA_CONTROLS_PER_WINDOW || budget_exceeded() {
                break;
            }
            if !walker.is_offscreen(&child)
                && let Some(rect) = walker.bounding_rect(&child)
                && rect.width >= MIN_SNAP_EXTENT_PX
                && rect.height >= MIN_SNAP_EXTENT_PX
            {
                out.push(SnapCandidate {
                    rect,
                    z_order,
                    is_uia_control: true,
                });
                if depth + 1 < MAX_UIA_DEPTH {
                    queue.push_back((child.clone(), depth + 1));
                }
            }
            child_opt = walker.next_sibling(&child);
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn picks_topmost_window_and_prefers_smaller_uia_subcontrol() {
        let monitor = RectI32::new(0, 0, 1920, 1080);
        let windows = vec![
            SnapCandidate {
                rect: RectI32::new(100, 100, 800, 600),
                z_order: 1,
                is_uia_control: false,
            },
            SnapCandidate {
                rect: RectI32::new(200, 150, 500, 400),
                z_order: 0,
                is_uia_control: false,
            },
        ];
        // Without UIA controls, picks z_order 0 window.
        assert_eq!(
            pick_snap_rect(&windows, &[], 300, 250, monitor),
            RectI32::new(200, 150, 500, 400)
        );

        // With UIA button inside z_order 0 window, snaps to the button.
        let uia = vec![
            SnapCandidate {
                rect: RectI32::new(220, 170, 460, 80),
                z_order: 0,
                is_uia_control: true,
            },
            SnapCandidate {
                rect: RectI32::new(260, 190, 120, 36),
                z_order: 0,
                is_uia_control: true,
            },
        ];
        assert_eq!(
            pick_snap_rect(&windows, &uia, 300, 200, monitor),
            RectI32::new(260, 190, 120, 36)
        );

        // Outside all windows falls back to full monitor.
        assert_eq!(pick_snap_rect(&windows, &uia, 10, 10, monitor), monitor);
    }

    #[test]
    fn clips_offscreen_window_and_ignores_degenerate_controls() {
        let monitor = RectI32::new(1920, 0, 1920, 1080);
        let windows = vec![SnapCandidate {
            rect: RectI32::new(1800, 100, 400, 300),
            z_order: 0,
            is_uia_control: false,
        }];
        let tiny_uia = vec![SnapCandidate {
            rect: RectI32::new(1950, 150, 3, 3),
            z_order: 0,
            is_uia_control: true,
        }];
        assert_eq!(
            pick_snap_rect(&windows, &tiny_uia, 1951, 151, monitor),
            RectI32::new(1920, 100, 280, 300)
        );
    }

    #[test]
    fn async_snap_returns_dwm_immediately_and_refines_after_worker_completion() {
        use std::time::{Duration, Instant};

        let monitor = RectI32::new(0, 0, 1920, 1080);
        let win_rect = RectI32::new(100, 100, 600, 500);
        let btn_rect = RectI32::new(150, 140, 120, 40);
        let windows = vec![WindowSnapTarget {
            id: 1,
            candidate: SnapCandidate {
                rect: win_rect,
                z_order: 0,
                is_uia_control: false,
            },
        }];

        let gate = Arc::new((Mutex::new(false), Condvar::new()));
        let gate_worker = Arc::clone(&gate);
        let notify = Arc::new((Mutex::new(0usize), Condvar::new()));
        let notify_worker = Arc::clone(&notify);

        let mut core = AsyncSnapCore::with_worker_setup(
            windows,
            "test-snap-refine",
            move || {
                Some(move |_id: isize, z_order: usize| {
                    let (lock, cvar) = &*gate_worker;
                    let mut open = lock.lock().unwrap();
                    while !*open {
                        open = cvar.wait(open).unwrap();
                    }
                    vec![SnapCandidate {
                        rect: btn_rect,
                        z_order,
                        is_uia_control: true,
                    }]
                })
            },
            move || {
                let (lock, cvar) = &*notify_worker;
                let mut count = lock.lock().unwrap();
                *count += 1;
                cvar.notify_all();
            },
        );

        // Cache miss returns DWM window bounds immediately without waiting on gate.
        let t0 = Instant::now();
        assert_eq!(core.snap_at(200, 160, monitor), win_rect);
        assert!(t0.elapsed() < Duration::from_millis(50));

        // Release worker gate and wait for completion notification.
        {
            let (lock, cvar) = &*gate;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }
        {
            let (lock, cvar) = &*notify;
            let mut count = lock.lock().unwrap();
            let deadline = Instant::now() + Duration::from_secs(2);
            while *count < 1 {
                let rem = deadline.saturating_duration_since(Instant::now());
                assert!(!rem.is_zero(), "timed out waiting for snap worker");
                count = cvar.wait_timeout(count, rem).unwrap().0;
            }
        }

        // Draining completed results refines the snap rect to the UIA control.
        assert_eq!(core.drain_completed(), 1);
        assert_eq!(core.snap_at(200, 160, monitor), btn_rect);
    }

    #[test]
    fn async_snap_coalesces_unstarted_targets_to_latest_hwnd() {
        use std::time::{Duration, Instant};

        let monitor = RectI32::new(0, 0, 1920, 1080);
        let win_a = RectI32::new(0, 0, 400, 400);
        let win_b = RectI32::new(500, 0, 400, 400);
        let win_c = RectI32::new(1000, 0, 400, 400);
        let ctrl_c = RectI32::new(1050, 50, 120, 40);

        let windows = vec![
            WindowSnapTarget {
                id: 1,
                candidate: SnapCandidate {
                    rect: win_a,
                    z_order: 0,
                    is_uia_control: false,
                },
            },
            WindowSnapTarget {
                id: 2,
                candidate: SnapCandidate {
                    rect: win_b,
                    z_order: 1,
                    is_uia_control: false,
                },
            },
            WindowSnapTarget {
                id: 3,
                candidate: SnapCandidate {
                    rect: win_c,
                    z_order: 2,
                    is_uia_control: false,
                },
            },
        ];

        let started_a = Arc::new((Mutex::new(false), Condvar::new()));
        let started_a_worker = Arc::clone(&started_a);
        let release_a = Arc::new((Mutex::new(false), Condvar::new()));
        let release_a_worker = Arc::clone(&release_a);
        let queried = Arc::new(Mutex::new(Vec::<isize>::new()));
        let queried_worker = Arc::clone(&queried);
        let notify = Arc::new((Mutex::new(0usize), Condvar::new()));
        let notify_worker = Arc::clone(&notify);

        let mut core = AsyncSnapCore::with_worker_setup(
            windows,
            "test-snap-coalesce",
            move || {
                Some(move |id: isize, z_order: usize| {
                    queried_worker.lock().unwrap().push(id);
                    if id == 1 {
                        {
                            let (lock, cvar) = &*started_a_worker;
                            *lock.lock().unwrap() = true;
                            cvar.notify_all();
                        }
                        let (lock, cvar) = &*release_a_worker;
                        let mut open = lock.lock().unwrap();
                        while !*open {
                            open = cvar.wait(open).unwrap();
                        }
                        Vec::new()
                    } else if id == 3 {
                        vec![SnapCandidate {
                            rect: ctrl_c,
                            z_order,
                            is_uia_control: true,
                        }]
                    } else {
                        Vec::new()
                    }
                })
            },
            move || {
                let (lock, cvar) = &*notify_worker;
                let mut count = lock.lock().unwrap();
                *count += 1;
                cvar.notify_all();
            },
        );

        // Hover A and wait until worker starts querying A.
        assert_eq!(core.snap_at(100, 100, monitor), win_a);
        {
            let (lock, cvar) = &*started_a;
            let mut started = lock.lock().unwrap();
            let deadline = Instant::now() + Duration::from_secs(2);
            while !*started {
                let rem = deadline.saturating_duration_since(Instant::now());
                assert!(!rem.is_zero(), "timed out waiting for worker to start A");
                started = cvar.wait_timeout(started, rem).unwrap().0;
            }
        }

        // While A is in flight, hover B then C; C must overwrite unstarted B.
        assert_eq!(core.snap_at(600, 100, monitor), win_b);
        assert_eq!(core.snap_at(1100, 70, monitor), win_c);

        // Release A and wait for 2 completions (A and C).
        {
            let (lock, cvar) = &*release_a;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }
        {
            let (lock, cvar) = &*notify;
            let mut count = lock.lock().unwrap();
            let deadline = Instant::now() + Duration::from_secs(2);
            while *count < 2 {
                let rem = deadline.saturating_duration_since(Instant::now());
                assert!(!rem.is_zero(), "timed out waiting for A and C completions");
                count = cvar.wait_timeout(count, rem).unwrap().0;
            }
        }

        assert_eq!(*queried.lock().unwrap(), vec![1, 3]);
        assert_eq!(core.snap_at(1100, 70, monitor), ctrl_c);
    }

    #[test]
    fn async_snap_caches_empty_controls_and_does_not_retry_failed_window() {
        use std::sync::atomic::{AtomicUsize, Ordering};
        use std::time::{Duration, Instant};

        let monitor = RectI32::new(0, 0, 1920, 1080);
        let win_rect = RectI32::new(100, 100, 400, 300);
        let windows = vec![WindowSnapTarget {
            id: 42,
            candidate: SnapCandidate {
                rect: win_rect,
                z_order: 0,
                is_uia_control: false,
            },
        }];

        let calls = Arc::new(AtomicUsize::new(0));
        let calls_worker = Arc::clone(&calls);
        let notify = Arc::new((Mutex::new(0usize), Condvar::new()));
        let notify_worker = Arc::clone(&notify);

        let mut core = AsyncSnapCore::with_worker_setup(
            windows,
            "test-snap-empty-cache",
            move || {
                Some(move |_id: isize, _z_order: usize| {
                    calls_worker.fetch_add(1, Ordering::SeqCst);
                    Vec::new()
                })
            },
            move || {
                let (lock, cvar) = &*notify_worker;
                let mut count = lock.lock().unwrap();
                *count += 1;
                cvar.notify_all();
            },
        );

        assert_eq!(core.snap_at(200, 200, monitor), win_rect);
        {
            let (lock, cvar) = &*notify;
            let mut count = lock.lock().unwrap();
            let deadline = Instant::now() + Duration::from_secs(2);
            while *count < 1 {
                let rem = deadline.saturating_duration_since(Instant::now());
                assert!(!rem.is_zero(), "timed out waiting for empty-result worker");
                count = cvar.wait_timeout(count, rem).unwrap().0;
            }
        }
        assert_eq!(core.drain_completed(), 1);

        // Subsequent hovers hit the cached empty Vec and never re-query the closed window.
        for _ in 0..10 {
            assert_eq!(core.snap_at(200, 200, monitor), win_rect);
        }
        std::thread::sleep(Duration::from_millis(20));
        assert_eq!(calls.load(Ordering::SeqCst), 1);
    }

    #[test]
    fn async_snap_ui_thread_latency_is_sub_millisecond_with_slow_mock_provider() {
        use std::time::{Duration, Instant};

        let monitor = RectI32::new(0, 0, 1920, 1080);
        let windows: Vec<WindowSnapTarget> = (0..8)
            .map(|i| WindowSnapTarget {
                id: (i + 1) as isize,
                candidate: SnapCandidate {
                    rect: RectI32::new(i * 200, 100, 180, 400),
                    z_order: i as usize,
                    is_uia_control: false,
                },
            })
            .collect();

        let mut core = AsyncSnapCore::with_worker_setup(
            windows,
            "test-snap-latency",
            move || {
                Some(move |_id: isize, _z_order: usize| {
                    std::thread::sleep(Duration::from_millis(120));
                    Vec::new()
                })
            },
            || {},
        );

        // Warm up the lock/worker path with one call, then measure 64 UI-thread snap_at calls.
        let _ = core.snap_at(50, 200, monitor);
        let iterations = 64u32;
        let t0 = Instant::now();
        for i in 0..iterations {
            let idx = (i % 8) as i32;
            let rect = core.snap_at(idx * 200 + 50, 200, monitor);
            assert_eq!(rect, RectI32::new(idx * 200, 100, 180, 400));
        }
        let elapsed = t0.elapsed();
        let avg_per_call = elapsed / iterations;
        assert!(
            avg_per_call < Duration::from_millis(1),
            "expected sub-millisecond UI-thread snap_at latency, got avg {avg_per_call:?} (total {elapsed:?})"
        );
        assert!(
            elapsed < Duration::from_millis(60),
            "UI thread appears to have blocked on 120 ms mock provider (total {elapsed:?})"
        );
    }

    #[test]
    fn async_snap_drop_does_not_block_on_hung_worker() {
        use std::time::{Duration, Instant};

        let monitor = RectI32::new(0, 0, 1920, 1080);
        let win_rect = RectI32::new(100, 100, 400, 300);
        let windows = vec![WindowSnapTarget {
            id: 99,
            candidate: SnapCandidate {
                rect: win_rect,
                z_order: 0,
                is_uia_control: false,
            },
        }];

        let entered = Arc::new((Mutex::new(false), Condvar::new()));
        let entered_worker = Arc::clone(&entered);
        let release = Arc::new((Mutex::new(false), Condvar::new()));
        let release_worker = Arc::clone(&release);

        let mut core = AsyncSnapCore::with_worker_setup(
            windows,
            "test-snap-hung-drop",
            move || {
                Some(move |_id: isize, _z_order: usize| {
                    {
                        let (lock, cvar) = &*entered_worker;
                        *lock.lock().unwrap() = true;
                        cvar.notify_all();
                    }
                    let (lock, cvar) = &*release_worker;
                    let mut open = lock.lock().unwrap();
                    while !*open {
                        open = cvar.wait(open).unwrap();
                    }
                    Vec::new()
                })
            },
            || {},
        );

        let _ = core.snap_at(200, 200, monitor);
        {
            let (lock, cvar) = &*entered;
            let mut started = lock.lock().unwrap();
            let deadline = Instant::now() + Duration::from_secs(2);
            while !*started {
                let rem = deadline.saturating_duration_since(Instant::now());
                assert!(!rem.is_zero(), "timed out waiting for hung worker to start");
                started = cvar.wait_timeout(started, rem).unwrap().0;
            }
        }

        // Dropping while worker is blocked must return immediately without joining.
        let t0 = Instant::now();
        drop(core);
        assert!(
            t0.elapsed() < Duration::from_millis(50),
            "AsyncSnapCore::drop blocked on hung worker"
        );

        // Unblock detached test worker thread cleanly.
        {
            let (lock, cvar) = &*release;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }
    }

    fn base_valid_window_probe() -> TopLevelWindowProbe {
        TopLevelWindowProbe {
            id: 0x1001,
            is_visible: true,
            is_iconic: false,
            dwm_cloaked: Some(0),
            is_tool_window: false,
            is_transparent: false,
            layered_alpha: None,
            rect: Some(RectI32::new(100, 100, 640, 480)),
        }
    }

    #[test]
    fn filter_top_level_window_enforces_all_seven_rejection_rules_and_accepts_valid() {
        let valid = base_valid_window_probe();
        assert_eq!(
            filter_top_level_window(&valid, &[0x2002]),
            Some(RectI32::new(100, 100, 640, 480))
        );

        // Exact 16x16 minimum size, dwm_cloaked == None, and non-zero layered alpha are accepted.
        let boundary_valid = TopLevelWindowProbe {
            dwm_cloaked: None,
            layered_alpha: Some(1),
            rect: Some(RectI32::new(0, 0, 16, 16)),
            ..valid
        };
        assert_eq!(
            filter_top_level_window(&boundary_valid, &[]),
            Some(RectI32::new(0, 0, 16, 16))
        );

        // Rule 1: Excluded handle
        assert_eq!(filter_top_level_window(&valid, &[0x1001]), None);

        // Rule 2: Not visible
        assert_eq!(
            filter_top_level_window(
                &TopLevelWindowProbe {
                    is_visible: false,
                    ..valid
                },
                &[]
            ),
            None
        );

        // Rule 3: Minimized (iconic)
        assert_eq!(
            filter_top_level_window(
                &TopLevelWindowProbe {
                    is_iconic: true,
                    ..valid
                },
                &[]
            ),
            None
        );

        // Rule 4: DWM cloaked (non-zero)
        assert_eq!(
            filter_top_level_window(
                &TopLevelWindowProbe {
                    dwm_cloaked: Some(2),
                    ..valid
                },
                &[]
            ),
            None
        );

        // Rule 5: WS_EX_TOOLWINDOW or WS_EX_TRANSPARENT
        assert_eq!(
            filter_top_level_window(
                &TopLevelWindowProbe {
                    is_tool_window: true,
                    ..valid
                },
                &[]
            ),
            None
        );
        assert_eq!(
            filter_top_level_window(
                &TopLevelWindowProbe {
                    is_transparent: true,
                    ..valid
                },
                &[]
            ),
            None
        );

        // Rule 6: Layered window with LWA_ALPHA and alpha == 0
        assert_eq!(
            filter_top_level_window(
                &TopLevelWindowProbe {
                    layered_alpha: Some(0),
                    ..valid
                },
                &[]
            ),
            None
        );

        // Rule 7: Missing rect or below 16x16 minimum extent
        assert_eq!(
            filter_top_level_window(
                &TopLevelWindowProbe {
                    rect: None,
                    ..valid
                },
                &[]
            ),
            None
        );
        assert_eq!(
            filter_top_level_window(
                &TopLevelWindowProbe {
                    rect: Some(RectI32::new(0, 0, 15, 16)),
                    ..valid
                },
                &[]
            ),
            None
        );
        assert_eq!(
            filter_top_level_window(
                &TopLevelWindowProbe {
                    rect: Some(RectI32::new(0, 0, 16, 15)),
                    ..valid
                },
                &[]
            ),
            None
        );
    }

    struct MockUiaNode {
        rect: Option<RectI32>,
        offscreen: bool,
        children: Vec<usize>,
    }

    struct MockUiaTree {
        nodes: Vec<MockUiaNode>,
        /// Maps node index -> next sibling index in its parent's children list.
        next_sibling: HashMap<usize, usize>,
    }

    impl MockUiaTree {
        fn new() -> Self {
            Self {
                nodes: vec![MockUiaNode {
                    rect: Some(RectI32::new(0, 0, 1000, 1000)),
                    offscreen: false,
                    children: Vec::new(),
                }],
                next_sibling: HashMap::new(),
            }
        }

        fn add_child(&mut self, parent: usize, rect: Option<RectI32>, offscreen: bool) -> usize {
            let idx = self.nodes.len();
            self.nodes.push(MockUiaNode {
                rect,
                offscreen,
                children: Vec::new(),
            });
            if let Some(&prev) = self.nodes[parent].children.last() {
                self.next_sibling.insert(prev, idx);
            }
            self.nodes[parent].children.push(idx);
            idx
        }
    }

    impl UiaTreeWalker for MockUiaTree {
        type Node = usize;

        fn first_child(&mut self, node: &Self::Node) -> Option<Self::Node> {
            self.nodes[*node].children.first().copied()
        }

        fn next_sibling(&mut self, node: &Self::Node) -> Option<Self::Node> {
            self.next_sibling.get(node).copied()
        }

        fn is_offscreen(&mut self, node: &Self::Node) -> bool {
            self.nodes[*node].offscreen
        }

        fn bounding_rect(&mut self, node: &Self::Node) -> Option<RectI32> {
            self.nodes[*node].rect
        }
    }

    #[test]
    fn traverse_uia_controls_bounded_enforces_depth_offscreen_and_min_size() {
        let mut tree = MockUiaTree::new();

        // Depth 1: valid, offscreen (with valid child that must be skipped), 7x7 too small, 8x8 exact
        let d1_valid = tree.add_child(0, Some(RectI32::new(10, 10, 200, 100)), false);
        let d1_offscreen = tree.add_child(0, Some(RectI32::new(220, 10, 100, 100)), true);
        let _d2_under_offscreen =
            tree.add_child(d1_offscreen, Some(RectI32::new(230, 20, 50, 50)), false);
        let _d1_too_small = tree.add_child(0, Some(RectI32::new(330, 10, 7, 7)), false);
        let _d1_too_narrow = tree.add_child(0, Some(RectI32::new(340, 10, 7, 20)), false);
        let _d1_too_short = tree.add_child(0, Some(RectI32::new(350, 10, 20, 7)), false);
        let _d1_no_rect = tree.add_child(0, None, false);
        let _d1_exact_min = tree.add_child(0, Some(RectI32::new(380, 10, 8, 8)), false);

        // Chain from depth 2 -> depth 3 -> depth 4 -> depth 5 (depth 5 must NOT be visited)
        let d2 = tree.add_child(d1_valid, Some(RectI32::new(20, 20, 100, 80)), false);
        let d3 = tree.add_child(d2, Some(RectI32::new(30, 30, 80, 60)), false);
        let d4 = tree.add_child(d3, Some(RectI32::new(40, 40, 60, 40)), false);
        let _d5_beyond_max = tree.add_child(d4, Some(RectI32::new(45, 45, 30, 20)), false);

        let result = traverse_uia_controls_bounded(&mut tree, 0, 3, || false);
        let rects: Vec<RectI32> = result.iter().map(|c| c.rect).collect();
        assert_eq!(
            rects,
            vec![
                RectI32::new(10, 10, 200, 100), // depth 1
                RectI32::new(380, 10, 8, 8),    // depth 1 (8x8 exact minimum)
                RectI32::new(20, 20, 100, 80),  // depth 2
                RectI32::new(30, 30, 80, 60),   // depth 3
                RectI32::new(40, 40, 60, 40),   // depth 4 (MAX_UIA_DEPTH)
            ]
        );
        assert!(result.iter().all(|c| c.z_order == 3 && c.is_uia_control));
    }

    #[test]
    fn traverse_uia_controls_bounded_enforces_max_controls_and_budget_timeout() {
        // 150 valid siblings under root -> must stop at MAX_UIA_CONTROLS_PER_WINDOW (120).
        let mut wide_tree = MockUiaTree::new();
        for i in 0..150i32 {
            wide_tree.add_child(0, Some(RectI32::new(i * 10, 0, 16, 16)), false);
        }
        let capped = traverse_uia_controls_bounded(&mut wide_tree, 0, 0, || false);
        assert_eq!(capped.len(), MAX_UIA_CONTROLS_PER_WINDOW);

        // Budget exceeded immediately -> returns empty.
        let timed_out_immediately = traverse_uia_controls_bounded(&mut wide_tree, 0, 0, || true);
        assert!(timed_out_immediately.is_empty());

        // Budget exceeded mid-sibling loop (after 1 outer check + 5 sibling checks -> 5 items).
        let mut checks = 0usize;
        let partial = traverse_uia_controls_bounded(&mut wide_tree, 0, 0, || {
            checks += 1;
            checks > 6
        });
        assert_eq!(partial.len(), 5);
    }
}
