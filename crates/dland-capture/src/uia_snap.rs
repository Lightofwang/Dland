//! DWM extended-frame top-level window enumeration and bounded-budget UI Automation
//! child-control edge snapping (cached per HWND, never blocking the UI thread).

use std::collections::{HashMap, VecDeque};
use std::time::{Duration, Instant};

use dland_core::annotation::RectI32;
use windows::Win32::Foundation::{HWND, LPARAM, RECT};
use windows::Win32::Graphics::Dwm::{
    DWMWA_CLOAKED, DWMWA_EXTENDED_FRAME_BOUNDS, DwmGetWindowAttribute,
};
use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance};
use windows::Win32::UI::Accessibility::{CUIAutomation, IUIAutomation, IUIAutomationElement};
use windows::Win32::UI::WindowsAndMessaging::{
    EnumWindows, GWL_EXSTYLE, GetLayeredWindowAttributes, GetWindowLongW, GetWindowRect, IsIconic,
    IsWindowVisible, LAYERED_WINDOW_ATTRIBUTES_FLAGS, LWA_ALPHA, WS_EX_LAYERED, WS_EX_TOOLWINDOW,
    WS_EX_TRANSPARENT,
};
use windows::core::BOOL;

use crate::ComGuard;
use crate::snap::{SnapCandidate, intersect_rect, pick_snap_rect};

const MAX_UIA_CONTROLS_PER_WINDOW: usize = 120;
const MAX_UIA_DEPTH: u8 = 4;
const MAX_UIA_QUERY_BUDGET: Duration = Duration::from_millis(25);

#[derive(Debug, Clone, Copy)]
struct TopWindowInfo {
    hwnd: HWND,
    candidate: SnapCandidate,
}

/// Snapshot of visible desktop windows (captured before showing screenshot overlays)
/// paired with lazy, time-bounded per-HWND UI Automation child-control caching.
pub struct WindowSnapEngine {
    windows: Vec<TopWindowInfo>,
    uia: Option<IUIAutomation>,
    uia_cache: HashMap<isize, Vec<SnapCandidate>>,
    // Must be declared LAST: Rust drops struct fields in declaration order, so `uia`
    // (`IUIAutomation`) must be released before `ComGuard` calls `CoUninitialize()`.
    _com: ComGuard,
}

impl WindowSnapEngine {
    /// Captures all visible, non-cloaked, non-transparent top-level DWM windows excluding
    /// `excluded_hwnds`. Must be called **before** showing the fullscreen screenshot overlays.
    pub fn capture_snapshot(excluded_hwnds: &[HWND]) -> Self {
        let com = ComGuard::init_sta();
        let uia = unsafe { CoCreateInstance(&CUIAutomation, None, CLSCTX_INPROC_SERVER) }.ok();
        let windows = collect_visible_dwm_windows(excluded_hwnds);
        Self {
            windows,
            uia,
            uia_cache: HashMap::new(),
            _com: com,
        }
    }

    /// Computes the best snap rectangle (UIA sub-control or DWM window or full monitor)
    /// under virtual screen coordinate `(cursor_x, cursor_y)`.
    pub fn snap_at(&mut self, cursor_x: i32, cursor_y: i32, monitor_bounds: RectI32) -> RectI32 {
        let top_win = self
            .windows
            .iter()
            .filter_map(|w| {
                let clipped = intersect_rect(w.candidate.rect, monitor_bounds)?;
                if clipped.width >= 8 && clipped.height >= 8 && clipped.contains(cursor_x, cursor_y)
                {
                    Some(w)
                } else {
                    None
                }
            })
            .min_by_key(|w| w.candidate.z_order)
            .copied();

        let uia_controls: &[SnapCandidate] = if let Some(win) = top_win {
            let key = win.hwnd.0 as isize;
            if !self.uia_cache.contains_key(&key) {
                let controls = self
                    .uia
                    .as_ref()
                    .map(|uia| query_uia_controls_bounded(uia, win.hwnd, win.candidate.z_order))
                    .unwrap_or_default();
                self.uia_cache.insert(key, controls);
            }
            self.uia_cache.get(&key).map(Vec::as_slice).unwrap_or(&[])
        } else {
            &[]
        };

        let win_candidates: Vec<SnapCandidate> = self.windows.iter().map(|w| w.candidate).collect();
        pick_snap_rect(
            &win_candidates,
            uia_controls,
            cursor_x,
            cursor_y,
            monitor_bounds,
        )
    }
}

struct EnumCtx<'a> {
    excluded: &'a [HWND],
    out: Vec<TopWindowInfo>,
}

unsafe extern "system" fn enum_windows_proc(hwnd: HWND, lparam: LPARAM) -> BOOL {
    let ctx = unsafe { &mut *(lparam.0 as *mut EnumCtx<'_>) };
    if ctx.excluded.contains(&hwnd) {
        return BOOL(1);
    }
    if !unsafe { IsWindowVisible(hwnd) }.as_bool() || unsafe { IsIconic(hwnd) }.as_bool() {
        return BOOL(1);
    }

    // Skip cloaked UWP / virtual-desktop windows.
    let mut cloaked = 0u32;
    let cloaked_ok = unsafe {
        DwmGetWindowAttribute(
            hwnd,
            DWMWA_CLOAKED,
            (&mut cloaked as *mut u32).cast(),
            std::mem::size_of::<u32>() as u32,
        )
    }
    .is_ok();
    if cloaked_ok && cloaked != 0 {
        return BOOL(1);
    }

    // Skip tool windows, click-through transparent overlays, and zero-alpha layered windows.
    let ex = unsafe { GetWindowLongW(hwnd, GWL_EXSTYLE) } as u32;
    if (ex & WS_EX_TOOLWINDOW.0) != 0 || (ex & WS_EX_TRANSPARENT.0) != 0 {
        return BOOL(1);
    }
    if (ex & WS_EX_LAYERED.0) != 0 {
        let mut alpha = 255u8;
        let mut flags = LAYERED_WINDOW_ATTRIBUTES_FLAGS(0);
        if unsafe { GetLayeredWindowAttributes(hwnd, None, Some(&mut alpha), Some(&mut flags)) }
            .is_ok()
            && (flags.0 & LWA_ALPHA.0) != 0
            && alpha == 0
        {
            return BOOL(1);
        }
    }

    let mut rect = RECT::default();
    let got_dwm = unsafe {
        DwmGetWindowAttribute(
            hwnd,
            DWMWA_EXTENDED_FRAME_BOUNDS,
            (&mut rect as *mut RECT).cast(),
            std::mem::size_of::<RECT>() as u32,
        )
    }
    .is_ok();
    if !got_dwm && unsafe { GetWindowRect(hwnd, &mut rect) }.is_err() {
        return BOOL(1);
    }

    let w = rect.right - rect.left;
    let h = rect.bottom - rect.top;
    if w < 16 || h < 16 {
        return BOOL(1);
    }

    let z_order = ctx.out.len();
    ctx.out.push(TopWindowInfo {
        hwnd,
        candidate: SnapCandidate {
            rect: RectI32::new(rect.left, rect.top, w, h),
            z_order,
            is_uia_control: false,
        },
    });
    BOOL(1)
}

fn collect_visible_dwm_windows(excluded_hwnds: &[HWND]) -> Vec<TopWindowInfo> {
    let mut ctx = EnumCtx {
        excluded: excluded_hwnds,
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
    let mut queue: VecDeque<(IUIAutomationElement, u8)> = VecDeque::with_capacity(32);
    let mut out = Vec::with_capacity(32);
    queue.push_back((root, 0));

    while let Some((node, depth)) = queue.pop_front() {
        if out.len() >= MAX_UIA_CONTROLS_PER_WINDOW || Instant::now() >= deadline {
            break;
        }
        if depth >= MAX_UIA_DEPTH {
            continue;
        }

        let mut child_opt = unsafe { walker.GetFirstChildElement(&node) }.ok();
        while let Some(child) = child_opt {
            if out.len() >= MAX_UIA_CONTROLS_PER_WINDOW || Instant::now() >= deadline {
                break;
            }
            let offscreen = unsafe { child.CurrentIsOffscreen() }
                .ok()
                .is_some_and(|b| b.as_bool());
            if !offscreen && let Ok(r) = unsafe { child.CurrentBoundingRectangle() } {
                let w = r.right - r.left;
                let h = r.bottom - r.top;
                if w >= 8 && h >= 8 {
                    out.push(SnapCandidate {
                        rect: RectI32::new(r.left, r.top, w, h),
                        z_order,
                        is_uia_control: true,
                    });
                    if depth + 1 < MAX_UIA_DEPTH {
                        queue.push_back((child.clone(), depth + 1));
                    }
                }
            }
            child_opt = unsafe { walker.GetNextSiblingElement(&child) }.ok();
        }
    }
    out
}
