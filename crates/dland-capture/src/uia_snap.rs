//! DWM extended-frame top-level window enumeration and bounded-budget UI Automation
//! child-control edge snapping (offloaded to a dedicated MTA worker thread so `WM_MOUSEMOVE`
//! never blocks the UI thread).

use std::ffi::c_void;
use std::sync::Arc;
use std::sync::atomic::{AtomicIsize, AtomicU32, Ordering};
use std::time::Instant;

use dland_core::annotation::RectI32;
use windows::Win32::Foundation::{HWND, LPARAM, RECT, WPARAM};
use windows::Win32::Graphics::Dwm::{
    DWMWA_CLOAKED, DWMWA_EXTENDED_FRAME_BOUNDS, DwmGetWindowAttribute,
};
use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance};
use windows::Win32::UI::Accessibility::{
    CUIAutomation, IUIAutomation, IUIAutomationElement, IUIAutomationTreeWalker,
};
use windows::Win32::UI::WindowsAndMessaging::{
    EnumWindows, GWL_EXSTYLE, GetLayeredWindowAttributes, GetWindowLongW, GetWindowRect, IsIconic,
    IsWindowVisible, LAYERED_WINDOW_ATTRIBUTES_FLAGS, LWA_ALPHA, PostMessageW, WS_EX_LAYERED,
    WS_EX_TOOLWINDOW, WS_EX_TRANSPARENT,
};
use windows::core::BOOL;

use crate::ComGuard;
use crate::snap::{
    AsyncSnapCore, MAX_UIA_QUERY_BUDGET, SnapCandidate, TopLevelWindowProbe, UiaTreeWalker,
    WindowSnapTarget, filter_top_level_window, traverse_uia_controls_bounded,
};

/// Holds MTA COM state exclusively on the UIA worker thread.
struct MtaUiaProvider {
    uia: IUIAutomation,
    // Must be declared LAST: Rust drops struct fields in declaration order, so `uia`
    // (`IUIAutomation`) is released before `ComGuard` calls `CoUninitialize()`.
    _com: ComGuard,
}

/// Snapshot of visible desktop windows (captured before showing screenshot overlays)
/// paired with lazy, time-bounded per-HWND UI Automation child-control caching on a
/// dedicated MTA worker thread.
pub struct WindowSnapEngine {
    core: AsyncSnapCore,
    notify_hwnd: Arc<AtomicIsize>,
    notify_msg: Arc<AtomicU32>,
}

impl WindowSnapEngine {
    /// Captures all visible, non-cloaked, non-transparent top-level DWM windows excluding
    /// `excluded_hwnds`. Must be called **before** showing the fullscreen screenshot overlays.
    pub fn capture_snapshot(excluded_hwnds: &[HWND]) -> Self {
        let windows = collect_visible_dwm_windows(excluded_hwnds);
        Self::from_windows_with_worker(windows, || {
            let com = ComGuard::init_mta();
            let uia: IUIAutomation =
                unsafe { CoCreateInstance(&CUIAutomation, None, CLSCTX_INPROC_SERVER) }.ok()?;
            let provider = MtaUiaProvider { uia, _com: com };
            Some(move |hwnd_raw: isize, z_order: usize| {
                query_uia_controls_bounded(&provider.uia, HWND(hwnd_raw as *mut c_void), z_order)
            })
        })
    }

    fn from_windows_with_worker<FInit, FQuery>(
        windows: Vec<WindowSnapTarget>,
        init_provider: FInit,
    ) -> Self
    where
        FInit: FnOnce() -> Option<FQuery> + Send + 'static,
        FQuery: FnMut(isize, usize) -> Vec<SnapCandidate> + 'static,
    {
        let notify_hwnd = Arc::new(AtomicIsize::new(0));
        let notify_msg = Arc::new(AtomicU32::new(0));

        let notify_hwnd_worker = Arc::clone(&notify_hwnd);
        let notify_msg_worker = Arc::clone(&notify_msg);

        let core =
            AsyncSnapCore::with_worker_setup(windows, "dland-uia-snap", init_provider, move || {
                let raw = notify_hwnd_worker.load(Ordering::Acquire);
                if raw != 0 {
                    let msg = notify_msg_worker.load(Ordering::Acquire);
                    if msg != 0 {
                        let _ = unsafe {
                            PostMessageW(Some(HWND(raw as *mut c_void)), msg, WPARAM(0), LPARAM(0))
                        };
                    }
                }
            });

        Self {
            core,
            notify_hwnd,
            notify_msg,
        }
    }

    /// Attaches the overlay window handle and custom `WM_APP` message to notify when the
    /// background MTA worker completes a UIA control query.
    pub fn set_notify_target(&self, hwnd: HWND, msg: u32) {
        self.notify_msg.store(msg, Ordering::Release);
        self.notify_hwnd.store(hwnd.0 as isize, Ordering::Release);
    }

    /// Clears the notification target so the background worker stops posting messages
    /// before overlay windows are destroyed.
    pub fn clear_notify_target(&self) {
        self.notify_hwnd.store(0, Ordering::Release);
    }

    /// Drains completed UIA control lists from the background worker into the local cache.
    /// Returns the number of newly cached windows.
    pub fn drain_completed(&mut self) -> usize {
        self.core.drain_completed()
    }

    /// Computes the best snap rectangle (cached UIA sub-control or DWM window or full monitor)
    /// under virtual screen coordinate `(cursor_x, cursor_y)` without blocking the UI thread.
    pub fn snap_at(&mut self, cursor_x: i32, cursor_y: i32, monitor_bounds: RectI32) -> RectI32 {
        self.core.snap_at(cursor_x, cursor_y, monitor_bounds)
    }
}

impl Drop for WindowSnapEngine {
    fn drop(&mut self) {
        self.clear_notify_target();
        // `self.core` Drop signals worker shutdown without `JoinHandle::join()`.
    }
}

struct EnumCtx<'a> {
    excluded: &'a [isize],
    out: Vec<WindowSnapTarget>,
}

unsafe extern "system" fn enum_windows_proc(hwnd: HWND, lparam: LPARAM) -> BOOL {
    let ctx = unsafe { &mut *(lparam.0 as *mut EnumCtx<'_>) };
    let id = hwnd.0 as isize;
    let is_excluded = ctx.excluded.contains(&id);
    let is_visible = !is_excluded && unsafe { IsWindowVisible(hwnd) }.as_bool();
    let is_iconic = is_visible && unsafe { IsIconic(hwnd) }.as_bool();

    // Skip expensive DWM/style/rect Win32 queries for windows already failing cheap checks,
    // while routing all 7 eligibility rules through `filter_top_level_window`.
    let dwm_cloaked = if is_visible && !is_iconic {
        let mut cloaked = 0u32;
        unsafe {
            DwmGetWindowAttribute(
                hwnd,
                DWMWA_CLOAKED,
                (&mut cloaked as *mut u32).cast(),
                std::mem::size_of::<u32>() as u32,
            )
        }
        .is_ok()
        .then_some(cloaked)
    } else {
        None
    };

    let (is_tool_window, is_transparent, layered_alpha) = if is_visible
        && !is_iconic
        && !dwm_cloaked.is_some_and(|c| c != 0)
    {
        let ex = unsafe { GetWindowLongW(hwnd, GWL_EXSTYLE) } as u32;
        let tool = (ex & WS_EX_TOOLWINDOW.0) != 0;
        let transparent = (ex & WS_EX_TRANSPARENT.0) != 0;
        let alpha_opt = if !tool && !transparent && (ex & WS_EX_LAYERED.0) != 0 {
            let mut alpha = 255u8;
            let mut flags = LAYERED_WINDOW_ATTRIBUTES_FLAGS(0);
            if unsafe { GetLayeredWindowAttributes(hwnd, None, Some(&mut alpha), Some(&mut flags)) }
                .is_ok()
                && (flags.0 & LWA_ALPHA.0) != 0
            {
                Some(alpha)
            } else {
                None
            }
        } else {
            None
        };
        (tool, transparent, alpha_opt)
    } else {
        (false, false, None)
    };

    let rect = if is_visible
        && !is_iconic
        && !dwm_cloaked.is_some_and(|c| c != 0)
        && !is_tool_window
        && !is_transparent
        && layered_alpha != Some(0)
    {
        let mut r = RECT::default();
        let got_dwm = unsafe {
            DwmGetWindowAttribute(
                hwnd,
                DWMWA_EXTENDED_FRAME_BOUNDS,
                (&mut r as *mut RECT).cast(),
                std::mem::size_of::<RECT>() as u32,
            )
        }
        .is_ok();
        if got_dwm || unsafe { GetWindowRect(hwnd, &mut r) }.is_ok() {
            Some(RectI32::new(
                r.left,
                r.top,
                r.right - r.left,
                r.bottom - r.top,
            ))
        } else {
            None
        }
    } else {
        None
    };

    let probe = TopLevelWindowProbe {
        id,
        is_visible,
        is_iconic,
        dwm_cloaked,
        is_tool_window,
        is_transparent,
        layered_alpha,
        rect,
    };

    let Some(accepted_rect) = filter_top_level_window(&probe, ctx.excluded) else {
        return BOOL(1);
    };

    let z_order = ctx.out.len();
    ctx.out.push(WindowSnapTarget {
        id,
        candidate: SnapCandidate {
            rect: accepted_rect,
            z_order,
            is_uia_control: false,
        },
    });
    BOOL(1)
}

fn collect_visible_dwm_windows(excluded_hwnds: &[HWND]) -> Vec<WindowSnapTarget> {
    let excluded_ids: Vec<isize> = excluded_hwnds.iter().map(|h| h.0 as isize).collect();
    let mut ctx = EnumCtx {
        excluded: &excluded_ids,
        out: Vec::with_capacity(48),
    };
    let _ = unsafe {
        EnumWindows(
            Some(enum_windows_proc),
            LPARAM((&mut ctx as *mut EnumCtx<'_>) as isize),
        )
    };
    ctx.out
}

struct Win32UiaTreeWalker<'a>(&'a IUIAutomationTreeWalker);

impl UiaTreeWalker for Win32UiaTreeWalker<'_> {
    type Node = IUIAutomationElement;

    fn first_child(&mut self, node: &Self::Node) -> Option<Self::Node> {
        unsafe { self.0.GetFirstChildElement(node) }.ok()
    }

    fn next_sibling(&mut self, node: &Self::Node) -> Option<Self::Node> {
        unsafe { self.0.GetNextSiblingElement(node) }.ok()
    }

    fn is_offscreen(&mut self, node: &Self::Node) -> bool {
        unsafe { node.CurrentIsOffscreen() }
            .ok()
            .is_some_and(|b| b.as_bool())
    }

    fn bounding_rect(&mut self, node: &Self::Node) -> Option<RectI32> {
        let r = unsafe { node.CurrentBoundingRectangle() }.ok()?;
        Some(RectI32::new(
            r.left,
            r.top,
            r.right - r.left,
            r.bottom - r.top,
        ))
    }
}

/// Walks UIA control-view children via bounded breadth-first traversal (`MAX_UIA_DEPTH`,
/// `MAX_UIA_CONTROLS_PER_WINDOW`, and `MAX_UIA_QUERY_BUDGET` wall-clock cap) so large
/// Chrome/Electron/VS Code DOM trees never stall the UI thread.
fn query_uia_controls_bounded(
    uia: &IUIAutomation,
    hwnd: HWND,
    z_order: usize,
) -> Vec<SnapCandidate> {
    let Ok(root) = (unsafe { uia.ElementFromHandle(hwnd) }) else {
        return Vec::new();
    };
    let Ok(walker) = (unsafe { uia.ControlViewWalker() }) else {
        return Vec::new();
    };

    let deadline = Instant::now() + MAX_UIA_QUERY_BUDGET;
    let mut adapter = Win32UiaTreeWalker(&walker);
    traverse_uia_controls_bounded(&mut adapter, root, z_order, || Instant::now() >= deadline)
}

#[cfg(test)]
mod tests {
    use std::sync::{Arc, Condvar, Mutex};
    use std::time::{Duration, Instant};

    use super::*;

    #[test]
    fn window_snap_engine_returns_dwm_immediately_and_refines_after_worker() {
        let monitor = RectI32::new(0, 0, 1920, 1080);
        let win_rect = RectI32::new(100, 100, 600, 500);
        let btn_rect = RectI32::new(160, 150, 120, 40);
        let windows = vec![WindowSnapTarget {
            id: 0x1001,
            candidate: SnapCandidate {
                rect: win_rect,
                z_order: 0,
                is_uia_control: false,
            },
        }];

        let mut engine = WindowSnapEngine::from_windows_with_worker(windows, move || {
            Some(move |_id: isize, z_order: usize| {
                std::thread::sleep(Duration::from_millis(80));
                vec![SnapCandidate {
                    rect: btn_rect,
                    z_order,
                    is_uia_control: true,
                }]
            })
        });

        // Sub-millisecond UI-thread snap_at returns DWM fallback while worker is busy.
        let t0 = Instant::now();
        assert_eq!(engine.snap_at(200, 170, monitor), win_rect);
        let avg_probe_start = Instant::now();
        for _ in 0..32 {
            assert_eq!(engine.snap_at(200, 170, monitor), win_rect);
        }
        assert!(avg_probe_start.elapsed() / 32 < Duration::from_millis(1));
        assert!(t0.elapsed() < Duration::from_millis(50));

        // Wait for worker completion and confirm refinement.
        let deadline = Instant::now() + Duration::from_secs(2);
        while engine.drain_completed() == 0 {
            assert!(Instant::now() < deadline, "timed out waiting for worker");
            std::thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(engine.snap_at(200, 170, monitor), btn_rect);
    }

    #[test]
    fn window_snap_engine_coalesces_latest_hwnd() {
        let monitor = RectI32::new(0, 0, 1920, 1080);
        let win_a = RectI32::new(0, 0, 400, 400);
        let win_b = RectI32::new(500, 0, 400, 400);
        let win_c = RectI32::new(1000, 0, 400, 400);
        let ctrl_c = RectI32::new(1040, 40, 100, 40);
        let windows = vec![
            WindowSnapTarget {
                id: 10,
                candidate: SnapCandidate {
                    rect: win_a,
                    z_order: 0,
                    is_uia_control: false,
                },
            },
            WindowSnapTarget {
                id: 20,
                candidate: SnapCandidate {
                    rect: win_b,
                    z_order: 1,
                    is_uia_control: false,
                },
            },
            WindowSnapTarget {
                id: 30,
                candidate: SnapCandidate {
                    rect: win_c,
                    z_order: 2,
                    is_uia_control: false,
                },
            },
        ];

        let started_a = Arc::new((Mutex::new(false), Condvar::new()));
        let started_a_w = Arc::clone(&started_a);
        let release_a = Arc::new((Mutex::new(false), Condvar::new()));
        let release_a_w = Arc::clone(&release_a);
        let queried = Arc::new(Mutex::new(Vec::<isize>::new()));
        let queried_w = Arc::clone(&queried);

        let mut engine = WindowSnapEngine::from_windows_with_worker(windows, move || {
            Some(move |id: isize, z_order: usize| {
                queried_w.lock().unwrap().push(id);
                if id == 10 {
                    {
                        let (lock, cvar) = &*started_a_w;
                        *lock.lock().unwrap() = true;
                        cvar.notify_all();
                    }
                    let (lock, cvar) = &*release_a_w;
                    let mut open = lock.lock().unwrap();
                    while !*open {
                        open = cvar.wait(open).unwrap();
                    }
                    Vec::new()
                } else if id == 30 {
                    vec![SnapCandidate {
                        rect: ctrl_c,
                        z_order,
                        is_uia_control: true,
                    }]
                } else {
                    Vec::new()
                }
            })
        });

        assert_eq!(engine.snap_at(100, 100, monitor), win_a);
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

        // Hover B then C while A is in flight.
        assert_eq!(engine.snap_at(600, 100, monitor), win_b);
        assert_eq!(engine.snap_at(1080, 60, monitor), win_c);

        {
            let (lock, cvar) = &*release_a;
            *lock.lock().unwrap() = true;
            cvar.notify_all();
        }

        let deadline = Instant::now() + Duration::from_secs(2);
        let mut drained = 0usize;
        while drained < 2 {
            drained += engine.drain_completed();
            if drained < 2 {
                assert!(Instant::now() < deadline, "timed out waiting for A and C");
                std::thread::sleep(Duration::from_millis(10));
            }
        }

        assert_eq!(*queried.lock().unwrap(), vec![10, 30]);
        assert_eq!(engine.snap_at(1080, 60, monitor), ctrl_c);
    }
}
