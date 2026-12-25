//! Native Win32 OLE `IDropTarget` implementation allowing users to drag-and-drop
//! files and folders directly onto the Dynamic Island File Shelf (中转站).

use std::sync::{Arc, Mutex};

use windows::Win32::Foundation::{HWND, LPARAM, POINTL, WPARAM};
use windows::Win32::System::Com::{DVASPECT_CONTENT, FORMATETC, IDataObject, TYMED_HGLOBAL};
use windows::Win32::System::Ole::{
    DROPEFFECT, DROPEFFECT_COPY, DROPEFFECT_NONE, IDropTarget, IDropTarget_Impl, RegisterDragDrop,
    ReleaseStgMedium, RevokeDragDrop,
};
use windows::Win32::System::SystemServices::MODIFIERKEYS_FLAGS;
use windows::Win32::UI::Shell::{DragQueryFileW, HDROP};
use windows::Win32::UI::WindowsAndMessaging::{PostMessageW, WM_APP};
use windows::core::{Ref, Result as WinResult, implement};

pub const WM_ISLAND_DRAG_ENTER: u32 = WM_APP + 120;
pub const WM_ISLAND_DRAG_LEAVE: u32 = WM_APP + 121;
pub const WM_ISLAND_FILES_DROPPED: u32 = WM_APP + 122;

const CF_HDROP_FMT: u16 = 15;

fn hdrop_format() -> FORMATETC {
    FORMATETC {
        cfFormat: CF_HDROP_FMT,
        ptd: std::ptr::null_mut(),
        dwAspect: DVASPECT_CONTENT.0,
        lindex: -1,
        tymed: TYMED_HGLOBAL.0 as u32,
    }
}

fn has_hdrop(data_obj: Ref<'_, IDataObject>) -> bool {
    let Some(obj) = data_obj.as_ref() else {
        return false;
    };
    let fmt = hdrop_format();
    unsafe { obj.QueryGetData(&fmt) }.is_ok()
}

fn extract_dropped_paths(data_obj: Ref<'_, IDataObject>) -> Vec<String> {
    let Some(obj) = data_obj.as_ref() else {
        return Vec::new();
    };
    let fmt = hdrop_format();
    let Ok(mut medium) = (unsafe { obj.GetData(&fmt) }) else {
        return Vec::new();
    };

    let mut paths = Vec::new();
    if medium.tymed == TYMED_HGLOBAL.0 as u32 {
        let hglobal = unsafe { medium.u.hGlobal };
        if !hglobal.is_invalid() {
            let hdrop = HDROP(hglobal.0);
            let count = unsafe { DragQueryFileW(hdrop, u32::MAX, None) };
            for idx in 0..count.min(64) {
                let needed = unsafe { DragQueryFileW(hdrop, idx, None) };
                if needed == 0 || needed > 4096 {
                    continue;
                }
                let mut buf = vec![0u16; needed as usize + 1];
                let written = unsafe { DragQueryFileW(hdrop, idx, Some(&mut buf)) };
                if written > 0 {
                    paths.push(String::from_utf16_lossy(&buf[..written as usize]));
                }
            }
        }
    }
    unsafe { ReleaseStgMedium(&mut medium) };
    paths
}

#[implement(IDropTarget)]
struct IslandDropTarget {
    hwnd: HWND,
    pending_paths: Arc<Mutex<Vec<String>>>,
}

impl IDropTarget_Impl for IslandDropTarget_Impl {
    fn DragEnter(
        &self,
        pdataobj: Ref<'_, IDataObject>,
        _grfkeystate: MODIFIERKEYS_FLAGS,
        _pt: &POINTL,
        pdweffect: *mut DROPEFFECT,
    ) -> WinResult<()> {
        let ok = has_hdrop(pdataobj);
        if !pdweffect.is_null() {
            unsafe {
                *pdweffect = if ok { DROPEFFECT_COPY } else { DROPEFFECT_NONE };
            }
        }
        if ok {
            let _ = unsafe {
                PostMessageW(Some(self.hwnd), WM_ISLAND_DRAG_ENTER, WPARAM(0), LPARAM(0))
            };
        }
        Ok(())
    }

    fn DragOver(
        &self,
        _grfkeystate: MODIFIERKEYS_FLAGS,
        _pt: &POINTL,
        pdweffect: *mut DROPEFFECT,
    ) -> WinResult<()> {
        if !pdweffect.is_null() {
            unsafe {
                *pdweffect = DROPEFFECT_COPY;
            }
        }
        Ok(())
    }

    fn DragLeave(&self) -> WinResult<()> {
        let _ =
            unsafe { PostMessageW(Some(self.hwnd), WM_ISLAND_DRAG_LEAVE, WPARAM(0), LPARAM(0)) };
        Ok(())
    }

    fn Drop(
        &self,
        pdataobj: Ref<'_, IDataObject>,
        _grfkeystate: MODIFIERKEYS_FLAGS,
        _pt: &POINTL,
        pdweffect: *mut DROPEFFECT,
    ) -> WinResult<()> {
        let paths = extract_dropped_paths(pdataobj);
        if !pdweffect.is_null() {
            unsafe {
                *pdweffect = if paths.is_empty() {
                    DROPEFFECT_NONE
                } else {
                    DROPEFFECT_COPY
                };
            }
        }
        if !paths.is_empty() {
            if let Ok(mut guard) = self.pending_paths.lock() {
                guard.extend(paths);
            }
            let _ = unsafe {
                PostMessageW(
                    Some(self.hwnd),
                    WM_ISLAND_FILES_DROPPED,
                    WPARAM(0),
                    LPARAM(0),
                )
            };
        } else {
            let _ = unsafe {
                PostMessageW(Some(self.hwnd), WM_ISLAND_DRAG_LEAVE, WPARAM(0), LPARAM(0))
            };
        }
        Ok(())
    }
}

/// Manages OLE drag-and-drop registration and delivers dropped file paths to the island event loop.
pub struct DropTargetHost {
    hwnd: HWND,
    registered: bool,
    pending_paths: Arc<Mutex<Vec<String>>>,
}

impl DropTargetHost {
    pub fn register(hwnd: HWND) -> Self {
        let pending_paths = Arc::new(Mutex::new(Vec::new()));
        let target: IDropTarget = IslandDropTarget {
            hwnd,
            pending_paths: Arc::clone(&pending_paths),
        }
        .into();
        let registered = unsafe { RegisterDragDrop(hwnd, &target) }.is_ok();
        Self {
            hwnd,
            registered,
            pending_paths,
        }
    }

    pub fn take_dropped_paths(&self) -> Vec<String> {
        self.pending_paths
            .lock()
            .map(|mut g| std::mem::take(&mut *g))
            .unwrap_or_default()
    }

    pub fn revoke(&mut self) {
        if self.registered {
            let _ = unsafe { RevokeDragDrop(self.hwnd) };
            self.registered = false;
        }
    }
}

impl Drop for DropTargetHost {
    fn drop(&mut self) {
        self.revoke();
    }
}
