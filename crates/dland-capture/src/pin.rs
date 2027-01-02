//! Topmost floating desktop Pin-to-Screen windows (`PinManager`) with mouse-wheel zoom,
//! `Ctrl+Wheel` opacity adjustment, left-drag positioning, double-click/`Esc` dismiss,
//! reversible beautify frame toggle, and `Ctrl+C` / `Ctrl+S` export.

use std::borrow::Cow;
use std::sync::Arc;

use dland_core::config::ScreenshotConfig;

use crate::beautify::{
    BeautifyOptions, BeautifyPreset, apply_beautify_frame, beautify_output_dimensions,
};

/// Async export request emitted by a floating pin window (`Ctrl+C`, `Ctrl+S`, or context menu)
/// so WIC encoding, `CF_DIBV5` preparation, and atomic disk writes run on `dland-io-worker`
/// instead of blocking the shared UI thread.
#[derive(Debug, Clone)]
pub enum PinExportAction {
    Copy {
        width: u32,
        height: u32,
        bgra: Arc<Vec<u8>>,
        jpeg_quality: u8,
    },
    Save {
        width: u32,
        height: u32,
        bgra: Arc<Vec<u8>>,
        config: ScreenshotConfig,
    },
}

/// Callback injected into `PinManager` by `dland-app` to offload pin exports to `IoWorker`.
pub type PinExportDispatcher = Arc<dyn Fn(PinExportAction) + Send + Sync>;

pub const PIN_MIN_SCALE: f32 = 0.2;
pub const PIN_MAX_SCALE: f32 = 5.0;
pub const PIN_MIN_OPACITY: f32 = 0.2;
pub const PIN_MAX_OPACITY: f32 = 1.0;

/// Pure cross-platform view state for a floating desktop pin window.
#[derive(Debug, Clone, PartialEq)]
pub struct PinWindowState {
    pub scale: f32,
    pub opacity: f32,
    pub beautified: bool,
    pub beautify_preset: BeautifyPreset,
}

impl Default for PinWindowState {
    fn default() -> Self {
        Self {
            scale: 1.0,
            opacity: 1.0,
            beautified: false,
            beautify_preset: BeautifyPreset::Sunset,
        }
    }
}

impl PinWindowState {
    /// Adjusts zoom scale by mouse-wheel notches (`+1` = zoom in ~10%, `-1` = zoom out ~10%).
    pub fn zoom_by_notches(&mut self, notches: f32) -> f32 {
        let factor = 1.1f32.powf(notches.clamp(-10.0, 10.0));
        self.scale = (self.scale * factor).clamp(PIN_MIN_SCALE, PIN_MAX_SCALE);
        self.scale
    }

    /// Adjusts window opacity by mouse-wheel notches (`±0.10` per notch) in `[0.2, 1.0]`.
    pub fn adjust_opacity_by_notches(&mut self, notches: f32) -> f32 {
        self.opacity = (self.opacity + notches * 0.10).clamp(PIN_MIN_OPACITY, PIN_MAX_OPACITY);
        self.opacity
    }

    /// Resets scale to `100%` and opacity to `100%`.
    pub fn reset_view(&mut self) {
        self.scale = 1.0;
        self.opacity = 1.0;
    }

    /// Computes scaled window dimensions in physical pixels, preserving aspect ratio while
    /// clamping to safe Win32 bounds (`[32, 4096]`).
    pub fn scaled_size_px(&self, src_w: u32, src_h: u32) -> (i32, i32) {
        let sw = (src_w.max(1) as f32) * self.scale;
        let sh = (src_h.max(1) as f32) * self.scale;
        let max_side = sw.max(sh);
        let min_side = sw.min(sh);
        let adj = if max_side > 4096.0 {
            4096.0 / max_side
        } else if min_side < 32.0 {
            let up = 32.0 / min_side.max(1e-3);
            if max_side * up <= 4096.0 { up } else { 1.0 }
        } else {
            1.0
        };
        let w = (sw * adj).round().clamp(32.0, 4096.0) as i32;
        let h = (sh * adj).round().clamp(32.0, 4096.0) as i32;
        (w, h)
    }

    /// Returns the 8-bit `LWA_ALPHA` byte corresponding to `opacity`.
    pub fn alpha_byte(&self) -> u8 {
        (self.opacity.clamp(PIN_MIN_OPACITY, PIN_MAX_OPACITY) * 255.0).round() as u8
    }

    pub fn beautify_options(&self) -> BeautifyOptions {
        BeautifyOptions {
            preset: self.beautify_preset,
            ..Default::default()
        }
    }
}

/// Converts straight-alpha BGRA8 pixels to premultiplied PBGRA8 for Direct2D bitmap upload,
/// borrowing the input slice without allocation when every pixel is already fully opaque
/// (`alpha == 255`).
pub fn premultiply_bgra_cow(bgra: &[u8]) -> Cow<'_, [u8]> {
    if bgra.as_chunks::<4>().0.iter().all(|px| px[3] == 255) {
        return Cow::Borrowed(bgra);
    }
    let mut out = bgra.to_vec();
    for px in out.as_chunks_mut::<4>().0 {
        let a = px[3] as u32;
        if a == 255 {
            continue;
        }
        if a == 0 {
            px[0] = 0;
            px[1] = 0;
            px[2] = 0;
        } else {
            px[0] = ((px[0] as u32 * a + 127) / 255) as u8;
            px[1] = ((px[1] as u32 * a + 127) / 255) as u8;
            px[2] = ((px[2] as u32 * a + 127) / 255) as u8;
        }
    }
    Cow::Owned(out)
}

/// Converts straight-alpha BGRA8 pixels to premultiplied PBGRA8 for Direct2D bitmap upload.
pub fn premultiply_bgra(bgra: &[u8]) -> Vec<u8> {
    premultiply_bgra_cow(bgra).into_owned()
}

/// Prepares BGRA8 pixels for Direct2D bitmap upload, returning `(pixels, is_opaque)`.
///
/// When `known_opaque` is `true` (e.g. a framed beautify output) or a fast scan confirms all
/// pixels have `alpha == 255`, borrows `bgra` with zero allocation and sets `is_opaque = true`
/// so the caller can upload with `D2D1_ALPHA_MODE_IGNORE`.
#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn prepare_d2d_upload_bgra(bgra: &[u8], known_opaque: bool) -> (Cow<'_, [u8]>, bool) {
    if known_opaque {
        return (Cow::Borrowed(bgra), true);
    }
    match premultiply_bgra_cow(bgra) {
        Cow::Borrowed(slice) => (Cow::Borrowed(slice), true),
        Cow::Owned(vec) => (Cow::Owned(vec), false),
    }
}

/// Resolves the initial active pixel buffer for a pin window, reusing a pre-rendered beautified
/// frame when `beautified` is enabled and the buffer matches the expected beautified dimensions
/// and byte length. Falls back to `render_beautify` otherwise.
#[cfg(test)]
pub(crate) fn resolve_initial_pin_pixels_with<F>(
    orig_w: u32,
    orig_h: u32,
    orig_bgra: &[u8],
    beautified: bool,
    options: &BeautifyOptions,
    initial_beautified_frame: Option<(u32, u32, Vec<u8>)>,
    render_beautify: F,
) -> (u32, u32, Option<Vec<u8>>)
where
    F: FnOnce(u32, u32, &[u8], &BeautifyOptions) -> (u32, u32, Vec<u8>),
{
    if !beautified {
        return (orig_w, orig_h, None);
    }
    if let Some((bw, bh, mut buf)) = initial_beautified_frame {
        let (expected_w, expected_h) = beautify_output_dimensions(orig_w, orig_h, options);
        let expected_len = (bw as usize)
            .checked_mul(bh as usize)
            .and_then(|n| n.checked_mul(4));
        if bw > 0
            && bh > 0
            && bw == expected_w
            && bh == expected_h
            && let Some(len) = expected_len
            && buf.len() >= len
        {
            buf.truncate(len);
            return (bw, bh, Some(buf));
        }
    }
    let (bw, bh, framed) = render_beautify(orig_w, orig_h, orig_bgra, options);
    (bw, bh, Some(framed))
}

#[cfg(test)]
pub(crate) fn resolve_initial_pin_pixels(
    orig_w: u32,
    orig_h: u32,
    orig_bgra: &[u8],
    beautified: bool,
    options: &BeautifyOptions,
    initial_beautified_frame: Option<(u32, u32, Vec<u8>)>,
) -> (u32, u32, Option<Vec<u8>>) {
    resolve_initial_pin_pixels_with(
        orig_w,
        orig_h,
        orig_bgra,
        beautified,
        options,
        initial_beautified_frame,
        apply_beautify_frame,
    )
}

#[cfg_attr(not(windows), allow(dead_code))]
pub(crate) fn resolve_initial_pin_pixels_shared(
    orig_w: u32,
    orig_h: u32,
    orig_bgra: &[u8],
    beautified: bool,
    options: &BeautifyOptions,
    initial_beautified_frame: Option<(u32, u32, Arc<Vec<u8>>)>,
) -> (u32, u32, Option<Arc<Vec<u8>>>) {
    if !beautified {
        return (orig_w, orig_h, None);
    }
    if let Some((bw, bh, buf)) = initial_beautified_frame {
        let (expected_w, expected_h) = beautify_output_dimensions(orig_w, orig_h, options);
        let expected_len = (bw as usize)
            .checked_mul(bh as usize)
            .and_then(|n| n.checked_mul(4));
        if bw > 0
            && bh > 0
            && bw == expected_w
            && bh == expected_h
            && let Some(len) = expected_len
            && buf.len() == len
        {
            return (bw, bh, Some(buf));
        }
    }
    let (bw, bh, framed) = apply_beautify_frame(orig_w, orig_h, orig_bgra, options);
    (bw, bh, Some(Arc::new(framed)))
}

#[cfg(windows)]
pub mod win32 {
    use std::cell::RefCell;
    use std::rc::Rc;
    use std::sync::{Arc, OnceLock};

    use dland_core::config::{ScreenshotConfig, ScreenshotFormat, UiLanguage};
    use dland_core::i18n::pick;
    use windows::Win32::Foundation::{
        COLORREF, D2DERR_RECREATE_TARGET, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM,
    };
    use windows::Win32::Graphics::Direct2D::Common::{
        D2D_RECT_F, D2D_SIZE_U, D2D1_ALPHA_MODE_IGNORE, D2D1_ALPHA_MODE_PREMULTIPLIED,
        D2D1_COLOR_F, D2D1_PIXEL_FORMAT,
    };
    use windows::Win32::Graphics::Direct2D::{
        D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, D2D1_BITMAP_PROPERTIES,
        D2D1_FACTORY_TYPE_SINGLE_THREADED, D2D1_HWND_RENDER_TARGET_PROPERTIES,
        D2D1_PRESENT_OPTIONS_NONE, D2D1_RENDER_TARGET_PROPERTIES, D2D1CreateFactory, ID2D1Bitmap,
        ID2D1Factory, ID2D1HwndRenderTarget, ID2D1RenderTarget, ID2D1SolidColorBrush,
    };
    use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_B8G8R8A8_UNORM;
    use windows::Win32::Graphics::Gdi::{InvalidateRect, ValidateRect};
    use windows::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows::Win32::UI::Input::KeyboardAndMouse::{
        GetKeyState, ReleaseCapture, SetCapture, VK_CONTROL, VK_ESCAPE,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        AppendMenuW, CS_DBLCLKS, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyMenu,
        DestroyWindow, GWLP_USERDATA, GetCursorPos, GetWindowLongPtrW, GetWindowRect, HWND_TOPMOST,
        IDC_SIZEALL, IsWindow, LWA_ALPHA, LoadCursorW, MF_CHECKED, MF_SEPARATOR, MF_STRING,
        PostMessageW, RegisterClassExW, SW_SHOWNOACTIVATE, SWP_NOACTIVATE, SWP_NOSIZE,
        SetForegroundWindow, SetLayeredWindowAttributes, SetWindowLongPtrW, SetWindowPos,
        ShowWindow, TPM_RETURNCMD, TPM_RIGHTBUTTON, TrackPopupMenuEx, WM_CANCELMODE,
        WM_CAPTURECHANGED, WM_ERASEBKGND, WM_KEYDOWN, WM_LBUTTONDBLCLK, WM_LBUTTONDOWN,
        WM_LBUTTONUP, WM_MOUSEMOVE, WM_MOUSEWHEEL, WM_NCDESTROY, WM_NULL, WM_PAINT, WM_RBUTTONUP,
        WNDCLASSEXW, WS_EX_LAYERED, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_POPUP,
    };
    use windows::core::{Interface, PCWSTR, w};

    use crate::CaptureError;
    use crate::beautify::{BeautifyPreset, apply_beautify_frame};
    use crate::export::resolve_screenshot_save_dir;
    use crate::export::win32::{
        copy_image_to_clipboard, encode_image_wic, save_screenshot_with_timestamp,
    };
    use crate::pin::{
        PinExportAction, PinExportDispatcher, PinWindowState, prepare_d2d_upload_bgra,
        resolve_initial_pin_pixels_shared,
    };

    pub const PIN_WINDOW_CLASS: &str = "DLAND_PIN_WND";
    static PIN_CLASS_REGISTERED: OnceLock<bool> = OnceLock::new();

    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    enum PinMenuCmd {
        Copy = 2001,
        Save = 2002,
        ToggleBeautify = 2003,
        CyclePreset = 2004,
        ResetView = 2005,
        Opacity100 = 2006,
        Opacity75 = 2007,
        Opacity50 = 2008,
        Close = 2009,
    }

    impl PinMenuCmd {
        fn from_id(id: u16) -> Option<Self> {
            match id {
                2001 => Some(Self::Copy),
                2002 => Some(Self::Save),
                2003 => Some(Self::ToggleBeautify),
                2004 => Some(Self::CyclePreset),
                2005 => Some(Self::ResetView),
                2006 => Some(Self::Opacity100),
                2007 => Some(Self::Opacity75),
                2008 => Some(Self::Opacity50),
                2009 => Some(Self::Close),
                _ => None,
            }
        }
    }

    #[derive(Default)]
    struct PinPostActions {
        set_capture: bool,
        release_capture: bool,
        move_to: Option<(i32, i32)>,
        resize_to: Option<(i32, i32)>,
        set_alpha: Option<u8>,
        invalidate: bool,
        open_menu: bool,
        destroy: bool,
    }

    struct PinWindowInner {
        hwnd: HWND,
        factory: ID2D1Factory,
        rt: Option<ID2D1HwndRenderTarget>,
        brush: Option<ID2D1SolidColorBrush>,
        bitmap: Option<ID2D1Bitmap>,
        bitmap_dirty: bool,
        orig_w: u32,
        orig_h: u32,
        orig_bgra: Arc<Vec<u8>>,
        active_w: u32,
        active_h: u32,
        active_bgra: Option<Arc<Vec<u8>>>,
        state: PinWindowState,
        config: ScreenshotConfig,
        language: UiLanguage,
        dragging_offset: Option<(i32, i32)>,
        export_dispatcher: Option<PinExportDispatcher>,
    }

    impl PinWindowInner {
        fn active_pixels(&self) -> (u32, u32, &[u8]) {
            if self.state.beautified
                && let Some(buf) = &self.active_bgra
            {
                return (self.active_w, self.active_h, buf.as_ref());
            }
            (self.orig_w, self.orig_h, self.orig_bgra.as_ref())
        }

        fn active_pixels_shared(&self) -> (u32, u32, Arc<Vec<u8>>) {
            if self.state.beautified
                && let Some(buf) = &self.active_bgra
            {
                return (self.active_w, self.active_h, Arc::clone(buf));
            }
            (self.orig_w, self.orig_h, Arc::clone(&self.orig_bgra))
        }

        fn rebuild_beautify_cache(&mut self) {
            if self.state.beautified {
                let (bw, bh, buf) = apply_beautify_frame(
                    self.orig_w,
                    self.orig_h,
                    &self.orig_bgra,
                    &self.state.beautify_options(),
                );
                self.active_w = bw;
                self.active_h = bh;
                self.active_bgra = Some(Arc::new(buf));
            } else {
                self.active_w = self.orig_w;
                self.active_h = self.orig_h;
                self.active_bgra = None;
            }
            self.bitmap = None;
            self.bitmap_dirty = true;
        }

        fn reset_resources(&mut self) {
            self.bitmap = None;
            self.brush = None;
            self.rt = None;
            self.bitmap_dirty = true;
        }

        fn ensure_resources(&mut self) -> Result<(), CaptureError> {
            let mut wr = RECT::default();
            let _ = unsafe { GetWindowRect(self.hwnd, &mut wr) };
            let cur_w = (wr.right - wr.left).max(1) as u32;
            let cur_h = (wr.bottom - wr.top).max(1) as u32;

            if self.rt.is_none() {
                let rt_props = D2D1_RENDER_TARGET_PROPERTIES {
                    pixelFormat: D2D1_PIXEL_FORMAT {
                        format: DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode: D2D1_ALPHA_MODE_IGNORE,
                    },
                    dpiX: 96.0,
                    dpiY: 96.0,
                    ..Default::default()
                };
                let hwnd_props = D2D1_HWND_RENDER_TARGET_PROPERTIES {
                    hwnd: self.hwnd,
                    pixelSize: D2D_SIZE_U {
                        width: cur_w,
                        height: cur_h,
                    },
                    presentOptions: D2D1_PRESENT_OPTIONS_NONE,
                };
                let rt = unsafe { self.factory.CreateHwndRenderTarget(&rt_props, &hwnd_props) }
                    .map_err(|e| {
                        CaptureError::Overlay(format!("pin CreateHwndRenderTarget: {e}"))
                    })?;
                let brush = unsafe {
                    rt.CreateSolidColorBrush(
                        &D2D1_COLOR_F {
                            r: 0.027,
                            g: 0.757,
                            b: 0.376,
                            a: 0.85,
                        },
                        None,
                    )
                }
                .map_err(|e| CaptureError::Overlay(format!("pin brush: {e}")))?;
                self.rt = Some(rt);
                self.brush = Some(brush);
                self.bitmap_dirty = true;
            } else if let Some(rt) = &self.rt {
                let sz = unsafe { rt.GetPixelSize() };
                if sz.width != cur_w || sz.height != cur_h {
                    let _ = unsafe {
                        rt.Resize(&D2D_SIZE_U {
                            width: cur_w,
                            height: cur_h,
                        })
                    };
                }
            }

            if (self.bitmap.is_none() || self.bitmap_dirty)
                && let Some(rt) = &self.rt
            {
                let (sw, sh, pixels) = self.active_pixels();
                let known_opaque = self.state.beautified
                    && self.active_bgra.is_some()
                    && (sw > self.orig_w || sh > self.orig_h);
                let (upload_pixels, is_opaque) = prepare_d2d_upload_bgra(pixels, known_opaque);
                let pitch = sw.saturating_mul(4);
                let props = D2D1_BITMAP_PROPERTIES {
                    pixelFormat: D2D1_PIXEL_FORMAT {
                        format: DXGI_FORMAT_B8G8R8A8_UNORM,
                        alphaMode: if is_opaque {
                            D2D1_ALPHA_MODE_IGNORE
                        } else {
                            D2D1_ALPHA_MODE_PREMULTIPLIED
                        },
                    },
                    dpiX: 96.0,
                    dpiY: 96.0,
                };
                let base_rt: ID2D1RenderTarget = rt
                    .cast()
                    .map_err(|e| CaptureError::Overlay(format!("pin cast RT: {e}")))?;
                let bmp = unsafe {
                    base_rt.CreateBitmap(
                        D2D_SIZE_U {
                            width: sw,
                            height: sh,
                        },
                        Some(upload_pixels.as_ptr().cast()),
                        pitch,
                        &props,
                    )
                }
                .map_err(|e| CaptureError::Overlay(format!("pin CreateBitmap: {e}")))?;
                self.bitmap = Some(bmp);
                self.bitmap_dirty = false;
            }
            Ok(())
        }

        fn render(&mut self) -> bool {
            if self.ensure_resources().is_err() {
                return false;
            }
            let (Some(rt), Some(brush), Some(bmp)) = (&self.rt, &self.brush, &self.bitmap) else {
                return false;
            };
            let Ok(base_rt) = rt.cast::<ID2D1RenderTarget>() else {
                return false;
            };
            let sz = unsafe { rt.GetPixelSize() };
            let dst = D2D_RECT_F {
                left: 0.0,
                top: 0.0,
                right: sz.width as f32,
                bottom: sz.height as f32,
            };
            let border = D2D_RECT_F {
                left: 0.5,
                top: 0.5,
                right: (sz.width as f32 - 0.5).max(1.0),
                bottom: (sz.height as f32 - 0.5).max(1.0),
            };
            let bg = D2D1_COLOR_F {
                r: 0.09,
                g: 0.09,
                b: 0.11,
                a: 1.0,
            };
            unsafe {
                base_rt.BeginDraw();
                base_rt.Clear(Some(&bg));
                base_rt.DrawBitmap(
                    bmp,
                    Some(&dst),
                    1.0,
                    D2D1_BITMAP_INTERPOLATION_MODE_LINEAR,
                    None,
                );
                base_rt.DrawRectangle(&border, brush, 1.25, None);
            }
            let res = unsafe { base_rt.EndDraw(None, None) };
            if let Err(e) = res
                && e.code() == D2DERR_RECREATE_TARGET
            {
                self.reset_resources();
                return true;
            }
            false
        }

        fn copy_to_clipboard(&self) {
            if let Some(dispatch) = &self.export_dispatcher {
                let (w, h, bgra) = self.active_pixels_shared();
                dispatch(PinExportAction::Copy {
                    width: w,
                    height: h,
                    bgra,
                    jpeg_quality: self.config.jpeg_quality,
                });
                return;
            }
            let (w, h, pixels) = self.active_pixels();
            let png = encode_image_wic(
                w,
                h,
                pixels,
                ScreenshotFormat::Png,
                self.config.jpeg_quality,
            )
            .map(|(b, _)| b)
            .unwrap_or_default();
            let _ = copy_image_to_clipboard(Some(self.hwnd), w, h, pixels, &png);
        }

        fn save_to_disk(&self) {
            if let Some(dispatch) = &self.export_dispatcher {
                let (w, h, bgra) = self.active_pixels_shared();
                dispatch(PinExportAction::Save {
                    width: w,
                    height: h,
                    bgra,
                    config: self.config.clone(),
                });
                return;
            }
            let (w, h, pixels) = self.active_pixels();
            let dir = resolve_screenshot_save_dir(self.config.save_dir.as_deref());
            let _ = save_screenshot_with_timestamp(
                &dir,
                &self.config.filename_template,
                self.config.format,
                self.config.jpeg_quality,
                w,
                h,
                pixels,
            );
        }

        fn apply_menu_cmd(&mut self, cmd: PinMenuCmd, out: &mut PinPostActions) {
            match cmd {
                PinMenuCmd::Copy => self.copy_to_clipboard(),
                PinMenuCmd::Save => self.save_to_disk(),
                PinMenuCmd::ToggleBeautify => {
                    self.state.beautified = !self.state.beautified;
                    self.rebuild_beautify_cache();
                    let (sw, sh, _) = self.active_pixels();
                    out.resize_to = Some(self.state.scaled_size_px(sw, sh));
                    out.invalidate = true;
                }
                PinMenuCmd::CyclePreset => {
                    self.state.beautify_preset = self.state.beautify_preset.next();
                    self.state.beautified = true;
                    self.rebuild_beautify_cache();
                    let (sw, sh, _) = self.active_pixels();
                    out.resize_to = Some(self.state.scaled_size_px(sw, sh));
                    out.invalidate = true;
                }
                PinMenuCmd::ResetView => {
                    self.state.reset_view();
                    let (sw, sh, _) = self.active_pixels();
                    out.resize_to = Some(self.state.scaled_size_px(sw, sh));
                    out.set_alpha = Some(self.state.alpha_byte());
                    out.invalidate = true;
                }
                PinMenuCmd::Opacity100 => {
                    self.state.opacity = 1.0;
                    out.set_alpha = Some(self.state.alpha_byte());
                }
                PinMenuCmd::Opacity75 => {
                    self.state.opacity = 0.75;
                    out.set_alpha = Some(self.state.alpha_byte());
                }
                PinMenuCmd::Opacity50 => {
                    self.state.opacity = 0.50;
                    out.set_alpha = Some(self.state.alpha_byte());
                }
                PinMenuCmd::Close => {
                    out.destroy = true;
                }
            }
        }
    }

    struct PinWindowHost {
        hwnd: HWND,
        inner: RefCell<PinWindowInner>,
    }

    impl PinWindowHost {
        fn execute(&self, actions: PinPostActions) {
            if actions.release_capture {
                let _ = unsafe { ReleaseCapture() };
            }
            if actions.set_capture {
                let _ = unsafe { SetCapture(self.hwnd) };
            }
            if let Some((x, y)) = actions.move_to {
                let _ = unsafe {
                    SetWindowPos(
                        self.hwnd,
                        Some(HWND_TOPMOST),
                        x,
                        y,
                        0,
                        0,
                        SWP_NOSIZE | SWP_NOACTIVATE,
                    )
                };
            }
            if let Some((w, h)) = actions.resize_to {
                let nw = w.max(32);
                let nh = h.max(32);
                let mut wr = RECT::default();
                let (nx, ny) = if unsafe { GetWindowRect(self.hwnd, &mut wr) }.is_ok() {
                    let cx = (wr.left + wr.right) / 2;
                    let cy = (wr.top + wr.bottom) / 2;
                    (cx - nw / 2, cy - nh / 2)
                } else {
                    (0, 0)
                };
                let _ = unsafe {
                    SetWindowPos(
                        self.hwnd,
                        Some(HWND_TOPMOST),
                        nx,
                        ny,
                        nw,
                        nh,
                        SWP_NOACTIVATE,
                    )
                };
            }
            if let Some(alpha) = actions.set_alpha {
                let _ =
                    unsafe { SetLayeredWindowAttributes(self.hwnd, COLORREF(0), alpha, LWA_ALPHA) };
            }
            if actions.invalidate {
                let _ = unsafe { InvalidateRect(Some(self.hwnd), None, false) };
            }
            if actions.open_menu {
                let menu_snapshot = self
                    .inner
                    .try_borrow()
                    .ok()
                    .map(|st| (st.language, st.state.clone()));
                if let Some((lang, st_copy)) = menu_snapshot
                    && let Some(cmd) = show_pin_context_menu(self.hwnd, lang, &st_copy)
                    && unsafe { IsWindow(Some(self.hwnd)).as_bool() }
                {
                    let next = {
                        if let Ok(mut inner) = self.inner.try_borrow_mut() {
                            let mut a = PinPostActions::default();
                            inner.apply_menu_cmd(cmd, &mut a);
                            Some(a)
                        } else {
                            None
                        }
                    };
                    if let Some(a) = next {
                        self.execute(a);
                    }
                }
            }
            if actions.destroy && unsafe { IsWindow(Some(self.hwnd)).as_bool() } {
                let _ = unsafe { DestroyWindow(self.hwnd) };
            }
        }
    }

    fn to_wide_null(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    fn append_pin_menu(
        menu: windows::Win32::UI::WindowsAndMessaging::HMENU,
        cmd: PinMenuCmd,
        label: &str,
        checked: bool,
    ) {
        let flags = if checked {
            MF_STRING | MF_CHECKED
        } else {
            MF_STRING
        };
        let wide = to_wide_null(label);
        let _ = unsafe { AppendMenuW(menu, flags, cmd as usize, PCWSTR(wide.as_ptr())) };
    }

    fn show_pin_context_menu(
        hwnd: HWND,
        lang: UiLanguage,
        st: &PinWindowState,
    ) -> Option<PinMenuCmd> {
        let menu = unsafe { CreatePopupMenu() }.ok()?;
        append_pin_menu(
            menu,
            PinMenuCmd::Copy,
            pick(lang, "Copy (Ctrl+C)", "复制 (Ctrl+C)"),
            false,
        );
        append_pin_menu(
            menu,
            PinMenuCmd::Save,
            pick(lang, "Save Image (Ctrl+S)", "保存文件 (Ctrl+S)"),
            false,
        );
        let _ = unsafe { AppendMenuW(menu, MF_SEPARATOR, 0, None) };
        append_pin_menu(
            menu,
            PinMenuCmd::ToggleBeautify,
            pick(lang, "Beautify Frame", "美化套壳边框"),
            st.beautified,
        );
        let preset_label = match lang {
            UiLanguage::Zh => format!("切换背景风格 ({})", st.beautify_preset.label_zh()),
            UiLanguage::En => format!("Backdrop Style ({})", st.beautify_preset.label_en()),
        };
        append_pin_menu(menu, PinMenuCmd::CyclePreset, &preset_label, false);
        append_pin_menu(
            menu,
            PinMenuCmd::ResetView,
            pick(lang, "Reset 100%", "恢复 100% 尺寸"),
            false,
        );
        let _ = unsafe { AppendMenuW(menu, MF_SEPARATOR, 0, None) };
        append_pin_menu(
            menu,
            PinMenuCmd::Opacity100,
            pick(lang, "Opacity 100%", "不透明度 100%"),
            (st.opacity - 1.0).abs() < 0.05,
        );
        append_pin_menu(
            menu,
            PinMenuCmd::Opacity75,
            pick(lang, "Opacity 75%", "不透明度 75%"),
            (st.opacity - 0.75).abs() < 0.08,
        );
        append_pin_menu(
            menu,
            PinMenuCmd::Opacity50,
            pick(lang, "Opacity 50%", "不透明度 50%"),
            (st.opacity - 0.50).abs() < 0.08,
        );
        let _ = unsafe { AppendMenuW(menu, MF_SEPARATOR, 0, None) };
        append_pin_menu(
            menu,
            PinMenuCmd::Close,
            pick(lang, "Close Pin (Esc)", "关闭贴图 (Esc)"),
            false,
        );

        let mut pt = POINT::default();
        let _ = unsafe { GetCursorPos(&mut pt) };
        let _ = unsafe { SetForegroundWindow(hwnd) };
        let cmd = unsafe {
            TrackPopupMenuEx(
                menu,
                (TPM_RETURNCMD | TPM_RIGHTBUTTON).0,
                pt.x,
                pt.y,
                hwnd,
                None,
            )
        };
        let _ = unsafe { PostMessageW(Some(hwnd), WM_NULL, WPARAM(0), LPARAM(0)) };
        let _ = unsafe { DestroyMenu(menu) };
        if cmd.0 == 0 {
            None
        } else {
            PinMenuCmd::from_id(cmd.0 as u16)
        }
    }

    fn is_ctrl_down() -> bool {
        (unsafe { GetKeyState(VK_CONTROL.0 as i32) } as u16 & 0x8000) != 0
    }

    unsafe extern "system" fn pin_wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        let ptr = unsafe { GetWindowLongPtrW(hwnd, GWLP_USERDATA) } as *const PinWindowHost;
        if ptr.is_null() {
            return unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) };
        }
        if msg == WM_NCDESTROY {
            unsafe {
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
                drop(Rc::from_raw(ptr));
            }
            return unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) };
        }
        // Hold a strong Rc clone across the entire WndProc frame so synchronous DestroyWindow
        // or nested TrackPopupMenuEx modal loops can never free PinWindowHost while referenced.
        let host: Rc<PinWindowHost> = unsafe {
            Rc::increment_strong_count(ptr);
            Rc::from_raw(ptr)
        };

        match msg {
            WM_ERASEBKGND => LRESULT(1),
            WM_PAINT => {
                let recreate = if let Ok(mut inner) = host.inner.try_borrow_mut() {
                    inner.render()
                } else {
                    false
                };
                let _ = unsafe { ValidateRect(Some(hwnd), None) };
                if recreate {
                    let _ = unsafe { InvalidateRect(Some(hwnd), None, false) };
                }
                LRESULT(0)
            }
            WM_LBUTTONDOWN => {
                let actions = {
                    if let Ok(mut inner) = host.inner.try_borrow_mut() {
                        let mut cur = POINT::default();
                        let mut wr = RECT::default();
                        let _ = unsafe { GetCursorPos(&mut cur) };
                        let _ = unsafe { GetWindowRect(hwnd, &mut wr) };
                        inner.dragging_offset = Some((cur.x - wr.left, cur.y - wr.top));
                        Some(PinPostActions {
                            set_capture: true,
                            ..Default::default()
                        })
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    host.execute(a);
                }
                LRESULT(0)
            }
            WM_MOUSEMOVE => {
                let actions = {
                    if let Ok(inner) = host.inner.try_borrow() {
                        if let Some((ox, oy)) = inner.dragging_offset {
                            let mut cur = POINT::default();
                            let _ = unsafe { GetCursorPos(&mut cur) };
                            Some(PinPostActions {
                                move_to: Some((cur.x - ox, cur.y - oy)),
                                ..Default::default()
                            })
                        } else {
                            None
                        }
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    host.execute(a);
                }
                LRESULT(0)
            }
            WM_LBUTTONUP => {
                let actions = {
                    if let Ok(mut inner) = host.inner.try_borrow_mut() {
                        if inner.dragging_offset.take().is_some() {
                            Some(PinPostActions {
                                release_capture: true,
                                ..Default::default()
                            })
                        } else {
                            None
                        }
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    host.execute(a);
                }
                LRESULT(0)
            }
            WM_CAPTURECHANGED | WM_CANCELMODE => {
                if let Ok(mut inner) = host.inner.try_borrow_mut() {
                    inner.dragging_offset = None;
                }
                LRESULT(0)
            }
            WM_LBUTTONDBLCLK => {
                host.execute(PinPostActions {
                    destroy: true,
                    ..Default::default()
                });
                LRESULT(0)
            }
            WM_RBUTTONUP => {
                host.execute(PinPostActions {
                    open_menu: true,
                    ..Default::default()
                });
                LRESULT(0)
            }
            WM_MOUSEWHEEL => {
                let delta = ((wparam.0 >> 16) as u16 as i16) as f32 / 120.0;
                let ctrl = is_ctrl_down();
                let actions = {
                    if let Ok(mut inner) = host.inner.try_borrow_mut() {
                        let mut a = PinPostActions::default();
                        if ctrl {
                            inner.state.adjust_opacity_by_notches(delta);
                            a.set_alpha = Some(inner.state.alpha_byte());
                        } else {
                            inner.state.zoom_by_notches(delta);
                            let (sw, sh, _) = inner.active_pixels();
                            a.resize_to = Some(inner.state.scaled_size_px(sw, sh));
                            a.invalidate = true;
                        }
                        Some(a)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    host.execute(a);
                }
                LRESULT(0)
            }
            WM_KEYDOWN => {
                let vk = wparam.0 as u16;
                let ctrl = is_ctrl_down();
                let actions = {
                    if let Ok(inner) = host.inner.try_borrow() {
                        let mut a = PinPostActions::default();
                        if vk == VK_ESCAPE.0 {
                            a.destroy = true;
                        } else if ctrl && vk == b'C' as u16 {
                            inner.copy_to_clipboard();
                        } else if ctrl && vk == b'S' as u16 {
                            inner.save_to_disk();
                        }
                        Some(a)
                    } else {
                        None
                    }
                };
                if let Some(a) = actions {
                    host.execute(a);
                }
                LRESULT(0)
            }
            _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
        }
    }

    /// Owns all live floating desktop pin windows created during the DLAND session.
    #[derive(Default)]
    pub struct PinManager {
        windows: Vec<HWND>,
        export_dispatcher: Option<PinExportDispatcher>,
    }

    impl PinManager {
        pub fn new() -> Self {
            Self {
                windows: Vec::new(),
                export_dispatcher: None,
            }
        }

        pub fn with_export_dispatcher(dispatcher: PinExportDispatcher) -> Self {
            Self {
                windows: Vec::new(),
                export_dispatcher: Some(dispatcher),
            }
        }

        fn prune_closed(&mut self) {
            self.windows
                .retain(|&h| unsafe { IsWindow(Some(h)).as_bool() });
        }

        pub fn active_count(&mut self) -> usize {
            self.prune_closed();
            self.windows.len()
        }

        /// Spawns a topmost floating pin window at `(x, y)` displaying `width × height` straight BGRA8
        /// pixels. When `initial_beautified` is true, displays the beautified frame immediately while
        /// keeping `bgra` as the unmodified original so toggling Beautify or cycling presets is 100%
        /// reversible without double-wrapping. If `initial_beautified_frame` contains a valid
        /// pre-rendered beautified buffer matching the expected dimensions, it is reused directly
        /// instead of invoking `apply_beautify_frame` a second time.
        #[allow(clippy::too_many_arguments)]
        pub fn pin_image(
            &mut self,
            x: i32,
            y: i32,
            width: u32,
            height: u32,
            bgra: Arc<Vec<u8>>,
            initial_beautified: bool,
            initial_preset: BeautifyPreset,
            initial_beautified_frame: Option<(u32, u32, Arc<Vec<u8>>)>,
            config: &ScreenshotConfig,
            language: UiLanguage,
        ) -> Result<(), CaptureError> {
            self.prune_closed();
            let expected = (width as usize)
                .checked_mul(height as usize)
                .and_then(|n| n.checked_mul(4))
                .ok_or_else(|| CaptureError::Overlay("pin image dimensions overflow".into()))?;
            if width == 0 || height == 0 || bgra.len() < expected {
                return Err(CaptureError::Overlay("invalid pin image buffer".into()));
            }

            let hinst = unsafe { GetModuleHandleW(None) }
                .map_err(|e| CaptureError::Overlay(format!("GetModuleHandleW: {e}")))?;
            let class_name = w!("DLAND_PIN_WND");
            if PIN_CLASS_REGISTERED.get().is_none() {
                let wc = WNDCLASSEXW {
                    cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
                    style: CS_DBLCLKS,
                    lpfnWndProc: Some(pin_wnd_proc),
                    hInstance: hinst.into(),
                    hCursor: unsafe { LoadCursorW(None, IDC_SIZEALL) }.unwrap_or_default(),
                    lpszClassName: class_name,
                    ..Default::default()
                };
                if unsafe { RegisterClassExW(&wc) } != 0 {
                    let _ = PIN_CLASS_REGISTERED.set(true);
                }
            }

            let factory: ID2D1Factory =
                unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                    .map_err(|e| CaptureError::Overlay(format!("pin D2D1CreateFactory: {e}")))?;

            let pixels: Arc<Vec<u8>> = if bgra.len() == expected {
                bgra
            } else {
                Arc::new(bgra[..expected].to_vec())
            };

            let state = PinWindowState {
                beautified: initial_beautified,
                beautify_preset: initial_preset,
                ..Default::default()
            };
            let (active_w, active_h, active_bgra) = resolve_initial_pin_pixels_shared(
                width,
                height,
                &pixels,
                state.beautified,
                &state.beautify_options(),
                initial_beautified_frame,
            );

            let (win_w, win_h) = state.scaled_size_px(active_w, active_h);
            // If beautified expanded the canvas relative to the raw selection, center it over (x, y, width, height).
            let win_x = if state.beautified {
                x - (win_w - width as i32) / 2
            } else {
                x
            };
            let win_y = if state.beautified {
                y - (win_h - height as i32) / 2
            } else {
                y
            };

            let hwnd = unsafe {
                CreateWindowExW(
                    WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED,
                    class_name,
                    w!("DLAND Pin"),
                    WS_POPUP,
                    win_x,
                    win_y,
                    win_w,
                    win_h,
                    None,
                    None,
                    Some(hinst.into()),
                    None,
                )
            }
            .map_err(|e| CaptureError::Overlay(format!("pin CreateWindowExW: {e}")))?;

            let _ = unsafe { SetLayeredWindowAttributes(hwnd, COLORREF(0), 255, LWA_ALPHA) };

            let host = Rc::new(PinWindowHost {
                hwnd,
                inner: RefCell::new(PinWindowInner {
                    hwnd,
                    factory,
                    rt: None,
                    brush: None,
                    bitmap: None,
                    bitmap_dirty: true,
                    orig_w: width,
                    orig_h: height,
                    orig_bgra: pixels,
                    active_w,
                    active_h,
                    active_bgra,
                    state,
                    config: config.clone(),
                    language,
                    dragging_offset: None,
                    export_dispatcher: self.export_dispatcher.clone(),
                }),
            });
            let raw = Rc::into_raw(host);
            unsafe {
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, raw as isize);
                let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                let _ = InvalidateRect(Some(hwnd), None, false);
            }

            self.windows.push(hwnd);
            Ok(())
        }

        /// Destroys all currently open floating desktop pin windows cleanly.
        pub fn close_all(&mut self) {
            for hwnd in self.windows.drain(..) {
                if unsafe { IsWindow(Some(hwnd)).as_bool() } {
                    let _ = unsafe { DestroyWindow(hwnd) };
                }
            }
        }
    }

    impl Drop for PinManager {
        fn drop(&mut self) {
            self.close_all();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pin_state_clamps_zoom_opacity_and_preserves_aspect_ratio() {
        let mut st = PinWindowState::default();
        assert_eq!(st.alpha_byte(), 255);
        assert_eq!(st.scaled_size_px(400, 300), (400, 300));

        // Tall scrolling screenshot (600x8000) must downscale uniformly, NOT squash to 600x4096.
        let (tw, th) = st.scaled_size_px(600, 8000);
        assert_eq!(th, 4096);
        assert!((tw - 307).abs() <= 1, "expected ~307px width, got {tw}");

        st.zoom_by_notches(50.0);
        assert!(st.scale <= PIN_MAX_SCALE);
        st.zoom_by_notches(-50.0);
        assert!(st.scale >= PIN_MIN_SCALE);

        st.adjust_opacity_by_notches(-20.0);
        assert!((st.opacity - PIN_MIN_OPACITY).abs() < 1e-6);
        assert_eq!(st.alpha_byte(), 51);

        st.reset_view();
        assert_eq!(st.scale, 1.0);
        assert_eq!(st.opacity, 1.0);
        assert_eq!(st.scaled_size_px(10, 10), (32, 32));
        assert_eq!(st.beautify_options().preset, BeautifyPreset::Sunset);
    }

    #[test]
    fn premultiply_bgra_scales_rgb_by_alpha_and_zeros_transparent_pixels() {
        let straight = vec![
            200, 100, 50, 255, // opaque -> unchanged
            200, 100, 50, 0, // fully transparent -> zeroed RGB
            255, 128, 0, 128, // ~50% alpha -> scaled by 128/255
        ];
        let pm = premultiply_bgra(&straight);
        assert_eq!(&pm[0..4], &[200, 100, 50, 255]);
        assert_eq!(&pm[4..8], &[0, 0, 0, 0]);
        assert_eq!(&pm[8..12], &[128, 64, 0, 128]);
    }

    #[test]
    fn premultiply_bgra_fast_path_borrows_opaque_and_premultiplies_translucent() {
        let opaque = vec![10, 20, 30, 255, 40, 50, 60, 255, 70, 80, 90, 255];

        // 1. Fast scan on opaque slice borrows with zero copy.
        let cow = premultiply_bgra_cow(&opaque);
        assert!(matches!(cow, Cow::Borrowed(_)));
        assert!(std::ptr::eq(cow.as_ptr(), opaque.as_ptr()));

        let (upload_scan, is_opaque_scan) = prepare_d2d_upload_bgra(&opaque, false);
        assert!(is_opaque_scan);
        assert!(matches!(upload_scan, Cow::Borrowed(_)));
        assert!(std::ptr::eq(upload_scan.as_ptr(), opaque.as_ptr()));

        // 2. Known-opaque beautify output skips even the scan and borrows directly.
        let (upload_known, is_opaque_known) = prepare_d2d_upload_bgra(&opaque, true);
        assert!(is_opaque_known);
        assert!(matches!(upload_known, Cow::Borrowed(_)));
        assert!(std::ptr::eq(upload_known.as_ptr(), opaque.as_ptr()));

        // 3. Buffer with any translucent or transparent pixel allocates and premultiplies.
        let mixed = vec![
            200, 100, 50, 255, // opaque
            200, 100, 50, 0, // transparent
            255, 128, 0, 128, // semi-transparent
        ];
        let (upload_mixed, is_opaque_mixed) = prepare_d2d_upload_bgra(&mixed, false);
        assert!(!is_opaque_mixed);
        assert!(matches!(upload_mixed, Cow::Owned(_)));
        assert_eq!(
            upload_mixed.as_ref(),
            &[200, 100, 50, 255, 0, 0, 0, 0, 128, 64, 0, 128]
        );
    }

    #[test]
    fn pin_beautify_handoff_reuses_prerendered_frame_and_preserves_reversibility() {
        let orig_w = 120u32;
        let orig_h = 80u32;
        let mut orig_bgra = vec![0u8; (orig_w * orig_h * 4) as usize];
        for (i, px) in orig_bgra.as_chunks_mut::<4>().0.iter_mut().enumerate() {
            px[0] = (i % 251) as u8;
            px[1] = ((i * 3) % 251) as u8;
            px[2] = ((i * 7) % 251) as u8;
            px[3] = 255;
        }

        let mut state = PinWindowState {
            beautified: true,
            beautify_preset: BeautifyPreset::Sunset,
            ..Default::default()
        };
        let opts = state.beautify_options();

        // Simulate overlay.rs rendering the beautified frame once before pinning.
        let mut render_calls = 0usize;
        let (pre_w, pre_h, pre_bgra) = {
            render_calls += 1;
            apply_beautify_frame(orig_w, orig_h, &orig_bgra, &opts)
        };
        let expected_beautified = pre_bgra.clone();

        // Pin handoff must reuse pre_bgra without calling apply_beautify_frame again.
        let (active_w, active_h, active_bgra) = resolve_initial_pin_pixels_with(
            orig_w,
            orig_h,
            &orig_bgra,
            state.beautified,
            &opts,
            Some((pre_w, pre_h, pre_bgra)),
            |w, h, buf, o| {
                render_calls += 1;
                apply_beautify_frame(w, h, buf, o)
            },
        );
        assert_eq!(
            render_calls, 1,
            "beautified pin flow must invoke apply_beautify_frame only once"
        );
        assert_eq!((active_w, active_h), (pre_w, pre_h));
        assert_eq!(active_bgra.as_deref(), Some(expected_beautified.as_slice()));

        // Toggling Beautify off restores the exact unmodified original pixels.
        state.beautified = false;
        let (off_w, off_h, off_bgra) = resolve_initial_pin_pixels(
            orig_w,
            orig_h,
            &orig_bgra,
            state.beautified,
            &state.beautify_options(),
            active_bgra.map(|b| (active_w, active_h, b)),
        );
        assert_eq!((off_w, off_h), (orig_w, orig_h));
        assert!(off_bgra.is_none());

        // Switching preset re-renders cleanly from unmodified orig_bgra.
        state.beautified = true;
        state.beautify_preset = state.beautify_preset.next();
        assert_eq!(state.beautify_preset, BeautifyPreset::Ocean);
        let (ocean_w, ocean_h, ocean_bgra) = resolve_initial_pin_pixels(
            orig_w,
            orig_h,
            &orig_bgra,
            state.beautified,
            &state.beautify_options(),
            None,
        );
        assert_eq!((ocean_w, ocean_h), (pre_w, pre_h));
        let ocean_buf = ocean_bgra.expect("expected Ocean beautified buffer");
        assert_ne!(ocean_buf, expected_beautified);
        let expected_ocean =
            apply_beautify_frame(orig_w, orig_h, &orig_bgra, &state.beautify_options()).2;
        assert_eq!(ocean_buf, expected_ocean);
    }

    #[test]
    fn pin_beautify_handoff_falls_back_when_prerendered_frame_is_invalid() {
        let orig_w = 100u32;
        let orig_h = 80u32;
        let orig_bgra = vec![255u8; (orig_w * orig_h * 4) as usize];
        let state = PinWindowState {
            beautified: true,
            beautify_preset: BeautifyPreset::Lavender,
            ..Default::default()
        };
        let opts = state.beautify_options();
        let (expected_w, expected_h, expected_buf) =
            apply_beautify_frame(orig_w, orig_h, &orig_bgra, &opts);

        // Wrong dimensions must fall back safely.
        let mut fallback_calls = 0usize;
        let (w1, h1, b1) = resolve_initial_pin_pixels_with(
            orig_w,
            orig_h,
            &orig_bgra,
            true,
            &opts,
            Some((
                expected_w + 4,
                expected_h,
                vec![0u8; ((expected_w + 4) * expected_h * 4) as usize],
            )),
            |w, h, buf, o| {
                fallback_calls += 1;
                apply_beautify_frame(w, h, buf, o)
            },
        );
        assert_eq!(fallback_calls, 1);
        assert_eq!((w1, h1), (expected_w, expected_h));
        assert_eq!(b1.as_deref(), Some(expected_buf.as_slice()));

        // Truncated byte buffer must fall back safely.
        let (w2, h2, b2) = resolve_initial_pin_pixels_with(
            orig_w,
            orig_h,
            &orig_bgra,
            true,
            &opts,
            Some((expected_w, expected_h, vec![0u8; 16])),
            |w, h, buf, o| {
                fallback_calls += 1;
                apply_beautify_frame(w, h, buf, o)
            },
        );
        assert_eq!(fallback_calls, 2);
        assert_eq!((w2, h2), (expected_w, expected_h));
        assert_eq!(b2.as_deref(), Some(expected_buf.as_slice()));
    }

    #[test]
    fn resolve_initial_pin_pixels_shared_reuses_arc_zero_copy_and_falls_back_safely() {
        let orig_w = 80u32;
        let orig_h = 60u32;
        let orig_bgra: Arc<Vec<u8>> = Arc::new(vec![0x7Fu8; (orig_w * orig_h * 4) as usize]);
        let state = PinWindowState {
            beautified: true,
            beautify_preset: BeautifyPreset::Sunset,
            ..Default::default()
        };
        let opts = state.beautify_options();

        // Unbeautified returns original dimensions and None.
        let (uw, uh, ub) =
            resolve_initial_pin_pixels_shared(orig_w, orig_h, &orig_bgra, false, &opts, None);
        assert_eq!((uw, uh), (orig_w, orig_h));
        assert!(ub.is_none());

        // Matching pre-rendered Arc<Vec<u8>> is reused zero-copy without reallocating.
        let (bw, bh, framed) = apply_beautify_frame(orig_w, orig_h, &orig_bgra, &opts);
        let shared_framed: Arc<Vec<u8>> = Arc::new(framed);
        let (rw, rh, rb) = resolve_initial_pin_pixels_shared(
            orig_w,
            orig_h,
            &orig_bgra,
            true,
            &opts,
            Some((bw, bh, Arc::clone(&shared_framed))),
        );
        assert_eq!((rw, rh), (bw, bh));
        let reused = rb.expect("should reuse shared beautified buffer");
        assert!(
            Arc::ptr_eq(&reused, &shared_framed),
            "exact-length pre-rendered beautified frame must be reused zero-copy"
        );

        // Oversized or mismatched dimensions fall back to rendering cleanly.
        let (fw, fh, fb) = resolve_initial_pin_pixels_shared(
            orig_w,
            orig_h,
            &orig_bgra,
            true,
            &opts,
            Some((
                bw + 2,
                bh,
                Arc::new(vec![0u8; ((bw + 2) * bh * 4) as usize]),
            )),
        );
        assert_eq!((fw, fh), (bw, bh));
        assert_eq!(
            fb.as_deref().map(Vec::as_slice),
            Some(shared_framed.as_slice())
        );

        // PinExportAction shares Arc<[u8]> without cloning the underlying pixels.
        let action = PinExportAction::Copy {
            width: orig_w,
            height: orig_h,
            bgra: Arc::clone(&orig_bgra),
            jpeg_quality: 90,
        };
        match action {
            PinExportAction::Copy { bgra, .. } => assert!(Arc::ptr_eq(&bgra, &orig_bgra)),
            PinExportAction::Save { .. } => panic!("expected Copy action"),
        }
    }
}
