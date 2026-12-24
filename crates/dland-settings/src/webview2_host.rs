//! Lazy-loaded Windows WebView2 + Warm Rice-Paper Direct2D Settings Window Host (Option B).
//!
//! Lifecycle guarantees:
//! - Starts completely inert (`hwnd = None`, 0 MB WebView2 RAM, 0 OS handles).
//! - On open, dynamically loads `WebView2Loader.dll` if available and boots `ICoreWebView2`
//!   pointing at [`crate::SETTINGS_HTML`] over a typed JSON-RPC bridge (`window.chrome.webview`).
//! - When `WebView2Loader.dll` is absent (e.g. standalone single-file `DLAND.exe`), seamlessly
//!   renders an interactive warm rice-paper (`#F6F3EC`) Direct2D + DirectWrite Settings UI inside
//!   the same window, dispatching every toggle/change through [`crate::handle_rpc_with_effects`].
//! - On `WM_CLOSE` / `WM_DESTROY`, closes `ICoreWebView2Controller`, releases all COM/D2D objects
//!   and `WebView2Loader.dll`, returning background memory overhead to 0 MB.

use std::cell::RefCell;
use std::ffi::c_void;
use std::rc::Rc;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};

use dland_core::config::{
    AppConfig, ClipboardRetentionMode, FilesRetentionMode, FullscreenBehavior, IslandScalePreset,
    LyricTranslationMode, MonitorTargetMode, ScreenshotFormat, SurfaceThemeMode, UiLanguage,
};
use windows::Win32::Foundation::{FreeLibrary, HMODULE, HWND, LPARAM, LRESULT, RECT, WPARAM};
use windows::Win32::Graphics::Direct2D::Common::{D2D_RECT_F, D2D_SIZE_U, D2D1_COLOR_F};
use windows::Win32::Graphics::Direct2D::{
    D2D1_DRAW_TEXT_OPTIONS_CLIP, D2D1_FACTORY_TYPE_SINGLE_THREADED,
    D2D1_HWND_RENDER_TARGET_PROPERTIES, D2D1_RENDER_TARGET_PROPERTIES, D2D1_ROUNDED_RECT,
    D2D1CreateFactory, ID2D1Factory, ID2D1HwndRenderTarget, ID2D1SolidColorBrush,
};
use windows::Win32::Graphics::DirectWrite::{
    DWRITE_FACTORY_TYPE_SHARED, DWRITE_FONT_STRETCH_NORMAL, DWRITE_FONT_STYLE_NORMAL,
    DWRITE_FONT_WEIGHT_BOLD, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_WEIGHT_SEMI_BOLD,
    DWRITE_MEASURING_MODE_NATURAL, DWRITE_PARAGRAPH_ALIGNMENT_CENTER, DWRITE_TEXT_ALIGNMENT_CENTER,
    DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_TRIMMING, DWRITE_TRIMMING_GRANULARITY_CHARACTER,
    DWRITE_WORD_WRAPPING_NO_WRAP, DWriteCreateFactory, IDWriteFactory, IDWriteTextFormat,
};
use windows::Win32::Graphics::Gdi::{BeginPaint, EndPaint, InvalidateRect, PAINTSTRUCT};
use windows::Win32::System::Com::CoTaskMemFree;
use windows::Win32::System::LibraryLoader::{GetModuleHandleW, GetProcAddress, LoadLibraryW};
use windows::Win32::UI::WindowsAndMessaging::{
    CW_USEDEFAULT, CreateWindowExW, DefWindowProcW, DestroyWindow, GWLP_USERDATA, GetClientRect,
    GetSystemMetrics, GetWindowLongPtrW, IDC_ARROW, IsWindow, LoadCursorW, PostMessageW,
    RegisterClassExW, SM_CXSCREEN, SM_CYSCREEN, SW_RESTORE, SW_SHOW, SetForegroundWindow,
    SetWindowLongPtrW, ShowWindow, WM_APP, WM_CLOSE, WM_DESTROY, WM_LBUTTONDOWN, WM_NCDESTROY,
    WM_PAINT, WM_SIZE, WNDCLASSEXW, WS_CAPTION, WS_CLIPCHILDREN, WS_MINIMIZEBOX, WS_OVERLAPPED,
    WS_SYSMENU, WS_VISIBLE,
};
use windows::core::{GUID, HRESULT, PCWSTR, PWSTR, s, w};

use crate::{SETTINGS_HTML, SettingsRpcRequest, SettingsSideEffect, handle_rpc_with_effects};

pub const SETTINGS_WINDOW_CLASS: &str = "DLAND_SETTINGS_WND";
/// Posted to the owner island window whenever Settings saves a change or triggers an action.
pub const WM_SETTINGS_EVENT: u32 = WM_APP + 140;

const WIN_WIDTH: i32 = 820;
const WIN_HEIGHT: i32 = 580;
const SIDEBAR_W: f32 = 192.0;

#[derive(Debug, Clone)]
pub struct SettingsUpdate {
    pub config: AppConfig,
    pub autostart_enabled: bool,
    pub effects: Vec<SettingsSideEffect>,
}

/// Lazy controller owned by the island app. Holds zero resources while Settings is closed.
pub struct SettingsWindowHost {
    hwnd: Option<HWND>,
    rx: Option<Receiver<SettingsUpdate>>,
}

impl Default for SettingsWindowHost {
    fn default() -> Self {
        Self::new()
    }
}

impl SettingsWindowHost {
    pub const fn new() -> Self {
        Self {
            hwnd: None,
            rx: None,
        }
    }

    pub fn is_open(&self) -> bool {
        self.hwnd
            .is_some_and(|h| !h.is_invalid() && unsafe { IsWindow(Some(h)).as_bool() })
    }

    pub fn open_or_focus(
        &mut self,
        owner_hwnd: HWND,
        config: &AppConfig,
        autostart_enabled: bool,
        app_version: &str,
    ) -> Result<(), String> {
        if let Some(hwnd) = self.hwnd
            && !hwnd.is_invalid()
            && unsafe { IsWindow(Some(hwnd)).as_bool() }
        {
            unsafe {
                let _ = ShowWindow(hwnd, SW_RESTORE);
                let _ = SetForegroundWindow(hwnd);
            }
            return Ok(());
        }

        let (tx, rx) = mpsc::channel();
        let state = Rc::new(RefCell::new(SettingsWndState::new(
            owner_hwnd,
            config.clone(),
            autostart_enabled,
            app_version.to_string(),
            tx,
        )));

        let hwnd = create_settings_window(Rc::clone(&state))?;
        {
            let mut st = state.borrow_mut();
            st.hwnd = hwnd;
            st.try_init_webview2(hwnd);
            if !st.webview_ready && !st.webview_pending {
                let _ = st.init_native_d2d(hwnd);
            }
        }
        unsafe {
            let _ = ShowWindow(hwnd, SW_SHOW);
            let _ = SetForegroundWindow(hwnd);
        }
        self.hwnd = Some(hwnd);
        self.rx = Some(rx);
        Ok(())
    }

    pub fn poll_updates(&mut self) -> Vec<SettingsUpdate> {
        let mut out = Vec::new();
        if let Some(rx) = &self.rx {
            while let Ok(upd) = rx.try_recv() {
                out.push(upd);
            }
        }
        if !self.is_open() {
            self.hwnd = None;
            self.rx = None;
        }
        out
    }

    pub fn close(&mut self) {
        if let Some(hwnd) = self.hwnd.take()
            && !hwnd.is_invalid()
            && unsafe { IsWindow(Some(hwnd)).as_bool() }
        {
            unsafe {
                let _ = DestroyWindow(hwnd);
            }
        }
        self.rx = None;
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SettingsTab {
    Appearance,
    Screenshot,
    Lyrics,
    ShelfWeather,
    About,
}

impl SettingsTab {
    const ALL: [Self; 5] = [
        Self::Appearance,
        Self::Screenshot,
        Self::Lyrics,
        Self::ShelfWeather,
        Self::About,
    ];

    fn title(self, lang: UiLanguage) -> &'static str {
        match (lang, self) {
            (UiLanguage::Zh, Self::Appearance) => "通用与外观",
            (UiLanguage::Zh, Self::Screenshot) => "截图与标注",
            (UiLanguage::Zh, Self::Lyrics) => "音乐与歌词",
            (UiLanguage::Zh, Self::ShelfWeather) => "中转站与天气",
            (UiLanguage::Zh, Self::About) => "关于与隐私",
            (UiLanguage::En, Self::Appearance) => "Appearance",
            (UiLanguage::En, Self::Screenshot) => "Screenshot",
            (UiLanguage::En, Self::Lyrics) => "Media & Lyrics",
            (UiLanguage::En, Self::ShelfWeather) => "Shelf & Weather",
            (UiLanguage::En, Self::About) => "About & Privacy",
        }
    }
}

#[derive(Debug, Clone)]
struct HitRow {
    rect: D2D_RECT_F,
    action: NativeRowAction,
}

type NativeRowDesc = (
    String,
    String,
    Option<String>,
    bool,
    Option<NativeRowAction>,
);

#[derive(Debug, Clone)]
enum NativeRowAction {
    SelectTab(SettingsTab),
    CycleLanguage,
    CycleTheme,
    CycleScale,
    CycleMonitor,
    CycleFullscreen,
    ToggleHoverExpand,
    ToggleDotMode,
    ToggleAutoStart,
    CycleShotFormat,
    ToggleShotAutoCopy,
    ToggleShotBeautify,
    ToggleShotPrivacyRedact,
    ToggleShotIncludeIsland,
    TriggerScreenshot,
    ToggleMediaEnabled,
    TogglePulseEnabled,
    ToggleIgnoreBrowser,
    ToggleLyricsEnabled,
    CycleLyricTranslation,
    StepLyricOffset(i32),
    ToggleShelfEnabled,
    CycleClipboardRetention,
    CycleFilesRetention,
    ToggleWeatherEnabled,
    RefreshWeather,
    ResetCurrentSection,
}

struct NativeD2D {
    _factory: ID2D1Factory,
    rt: ID2D1HwndRenderTarget,
    brush: ID2D1SolidColorBrush,
    _dwrite: IDWriteFactory,
    fmt_brand: IDWriteTextFormat,
    fmt_heading: IDWriteTextFormat,
    fmt_body: IDWriteTextFormat,
    fmt_sub: IDWriteTextFormat,
    fmt_pill: IDWriteTextFormat,
}

struct SettingsWndState {
    hwnd: HWND,
    owner_hwnd: HWND,
    config: AppConfig,
    autostart_enabled: bool,
    app_version: String,
    tx: Sender<SettingsUpdate>,
    active_tab: SettingsTab,
    toast: Option<String>,
    hit_rows: Vec<HitRow>,
    native_d2d: Option<NativeD2D>,
    webview_loader: Option<HMODULE>,
    webview_controller: *mut c_void,
    webview_core: *mut c_void,
    webview_ready: bool,
    webview_pending: bool,
}

impl SettingsWndState {
    fn new(
        owner_hwnd: HWND,
        config: AppConfig,
        autostart_enabled: bool,
        app_version: String,
        tx: Sender<SettingsUpdate>,
    ) -> Self {
        Self {
            hwnd: HWND::default(),
            owner_hwnd,
            config,
            autostart_enabled,
            app_version,
            tx,
            active_tab: SettingsTab::Appearance,
            toast: None,
            hit_rows: Vec::new(),
            native_d2d: None,
            webview_loader: None,
            webview_controller: std::ptr::null_mut(),
            webview_core: std::ptr::null_mut(),
            webview_ready: false,
            webview_pending: false,
        }
    }

    fn process_rpc(&mut self, raw_json: &str) -> String {
        match handle_rpc_with_effects(
            raw_json,
            &mut self.config,
            &mut self.autostart_enabled,
            &self.app_version,
        ) {
            Ok((resp, effects)) => {
                if !effects.is_empty() {
                    let _ = self.tx.send(SettingsUpdate {
                        config: self.config.clone(),
                        autostart_enabled: self.autostart_enabled,
                        effects,
                    });
                    if !self.owner_hwnd.is_invalid() {
                        unsafe {
                            let _ = PostMessageW(
                                Some(self.owner_hwnd),
                                WM_SETTINGS_EVENT,
                                WPARAM(0),
                                LPARAM(0),
                            );
                        }
                    }
                    self.toast = Some(match self.config.language {
                        UiLanguage::Zh => "已保存并实时生效".into(),
                        UiLanguage::En => "Saved & applied".into(),
                    });
                }
                resp
            }
            Err(err) => {
                self.toast = Some(err.to_string());
                format!(r#"{{"kind":"error","payload":{{"message":"{err}"}}}}"#)
            }
        }
    }

    fn post_json_to_webview(&self, json: &str) {
        if !self.webview_core.is_null() {
            unsafe {
                wv2_post_web_message_as_json(self.webview_core, json);
            }
        }
    }

    fn try_init_webview2(&mut self, hwnd: HWND) {
        let Ok(loader) = (unsafe { LoadLibraryW(w!("WebView2Loader.dll")) }) else {
            return;
        };
        let Some(proc) =
            (unsafe { GetProcAddress(loader, s!("CreateCoreWebView2EnvironmentWithOptions")) })
        else {
            unsafe {
                let _ = FreeLibrary(loader);
            }
            return;
        };
        self.webview_loader = Some(loader);
        self.webview_pending = true;

        type CreateEnvFn =
            unsafe extern "system" fn(PCWSTR, PCWSTR, *mut c_void, *mut c_void) -> HRESULT;
        let create_env: CreateEnvFn = unsafe { std::mem::transmute(proc) };

        let user_data_dir = std::env::var("LOCALAPPDATA")
            .map(|p| format!("{p}\\DLAND\\WebView2"))
            .unwrap_or_else(|_| {
                std::env::temp_dir()
                    .join("DLAND_WebView2")
                    .to_string_lossy()
                    .into_owned()
            });
        let udd_w: Vec<u16> = user_data_dir
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();

        let handler = EnvCompletedHandler::new_raw(hwnd);
        let hr = unsafe {
            create_env(
                PCWSTR::null(),
                PCWSTR(udd_w.as_ptr()),
                std::ptr::null_mut(),
                handler,
            )
        };
        if hr.is_err() {
            self.webview_pending = false;
            unsafe { com_release(handler) };
        }
    }

    fn resize_surfaces(&mut self, width: u32, height: u32) {
        if !self.webview_controller.is_null() {
            let bounds = RECT {
                left: 0,
                top: 0,
                right: width as i32,
                bottom: height as i32,
            };
            unsafe { wv2_controller_put_bounds(self.webview_controller, bounds) };
        }
        if let Some(d2d) = &self.native_d2d {
            let _ = unsafe {
                d2d.rt.Resize(&D2D_SIZE_U {
                    width: width.max(1),
                    height: height.max(1),
                })
            };
        }
    }

    fn teardown(&mut self) {
        if !self.webview_core.is_null() {
            unsafe { com_release(self.webview_core) };
            self.webview_core = std::ptr::null_mut();
        }
        if !self.webview_controller.is_null() {
            unsafe {
                wv2_controller_close(self.webview_controller);
                com_release(self.webview_controller);
            }
            self.webview_controller = std::ptr::null_mut();
        }
        self.webview_ready = false;
        self.webview_pending = false;
        self.native_d2d = None;
        if let Some(hmod) = self.webview_loader.take() {
            unsafe {
                let _ = FreeLibrary(hmod);
            }
        }
    }

    fn init_native_d2d(&mut self, hwnd: HWND) -> Result<(), String> {
        if self.native_d2d.is_some() {
            return Ok(());
        }
        let factory: ID2D1Factory =
            unsafe { D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None) }
                .map_err(|e| format!("D2D1CreateFactory: {e}"))?;
        let mut rc = RECT::default();
        let _ = unsafe { GetClientRect(hwnd, &mut rc) };
        let rt = unsafe {
            factory.CreateHwndRenderTarget(
                &D2D1_RENDER_TARGET_PROPERTIES::default(),
                &D2D1_HWND_RENDER_TARGET_PROPERTIES {
                    hwnd,
                    pixelSize: D2D_SIZE_U {
                        width: (rc.right - rc.left).max(1) as u32,
                        height: (rc.bottom - rc.top).max(1) as u32,
                    },
                    ..Default::default()
                },
            )
        }
        .map_err(|e| format!("CreateHwndRenderTarget: {e}"))?;
        let brush = unsafe {
            rt.CreateSolidColorBrush(
                &D2D1_COLOR_F {
                    r: 0.08,
                    g: 0.08,
                    b: 0.075,
                    a: 1.0,
                },
                None,
            )
        }
        .map_err(|e| format!("CreateSolidColorBrush: {e}"))?;

        let dwrite: IDWriteFactory = unsafe { DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED) }
            .map_err(|e| format!("DWriteCreateFactory: {e}"))?;
        let make_fmt = |weight, size, align| -> Result<IDWriteTextFormat, String> {
            let fmt = unsafe {
                dwrite.CreateTextFormat(
                    w!("Segoe UI"),
                    None,
                    weight,
                    DWRITE_FONT_STYLE_NORMAL,
                    DWRITE_FONT_STRETCH_NORMAL,
                    size,
                    w!(""),
                )
            }
            .map_err(|e| format!("CreateTextFormat: {e}"))?;
            let _ = unsafe { fmt.SetTextAlignment(align) };
            let _ = unsafe { fmt.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER) };
            let _ = unsafe { fmt.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP) };
            let trim = DWRITE_TRIMMING {
                granularity: DWRITE_TRIMMING_GRANULARITY_CHARACTER,
                delimiter: 0,
                delimiterCount: 0,
            };
            if let Ok(ellipsis) = unsafe { dwrite.CreateEllipsisTrimmingSign(&fmt) } {
                let _ = unsafe { fmt.SetTrimming(&trim, &ellipsis) };
            }
            Ok(fmt)
        };

        let fmt_brand = make_fmt(DWRITE_FONT_WEIGHT_BOLD, 19.0, DWRITE_TEXT_ALIGNMENT_LEADING)?;
        let fmt_heading = make_fmt(
            DWRITE_FONT_WEIGHT_SEMI_BOLD,
            17.5,
            DWRITE_TEXT_ALIGNMENT_LEADING,
        )?;
        let fmt_body = make_fmt(
            DWRITE_FONT_WEIGHT_SEMI_BOLD,
            13.5,
            DWRITE_TEXT_ALIGNMENT_LEADING,
        )?;
        let fmt_sub = make_fmt(
            DWRITE_FONT_WEIGHT_NORMAL,
            11.8,
            DWRITE_TEXT_ALIGNMENT_LEADING,
        )?;
        let fmt_pill = make_fmt(
            DWRITE_FONT_WEIGHT_SEMI_BOLD,
            12.5,
            DWRITE_TEXT_ALIGNMENT_CENTER,
        )?;

        self.native_d2d = Some(NativeD2D {
            _factory: factory,
            rt,
            brush,
            _dwrite: dwrite,
            fmt_brand,
            fmt_heading,
            fmt_body,
            fmt_sub,
            fmt_pill,
        });
        Ok(())
    }

    fn paint_native(&mut self) {
        if self.webview_ready {
            return;
        }
        if self.native_d2d.is_none() && self.init_native_d2d(self.hwnd).is_err() {
            return;
        }
        let mut rc = RECT::default();
        let _ = unsafe { GetClientRect(self.hwnd, &mut rc) };
        let w = (rc.right - rc.left).max(1) as f32;
        let h = (rc.bottom - rc.top).max(1) as f32;

        self.hit_rows.clear();
        let rows = self.build_tab_rows();
        let lang = self.config.language;
        let tab = self.active_tab;
        let version = self.app_version.clone();
        let toast = self.toast.clone();

        let Some(d2d) = &self.native_d2d else {
            return;
        };

        let paper = color_rgb(0xF6, 0xF3, 0xEC, 1.0);
        let sidebar = color_rgb(0xEF, 0xEA, 0xE0, 1.0);
        let card = color_rgb(0xFD, 0xFB, 0xF7, 1.0);
        let ink = color_rgb(0x14, 0x14, 0x13, 1.0);
        let muted = color_rgb(0x6C, 0x6A, 0x64, 1.0);
        let line = color_rgb(0x14, 0x14, 0x13, 0.12);
        let accent = color_rgb(0x07, 0xC1, 0x60, 1.0);
        let white = color_rgb(0xFF, 0xFF, 0xFF, 1.0);

        unsafe {
            d2d.rt.BeginDraw();
            d2d.rt.Clear(Some(&paper));

            // Sidebar background
            d2d.brush.SetColor(&sidebar);
            d2d.rt.FillRectangle(
                &D2D_RECT_F {
                    left: 0.0,
                    top: 0.0,
                    right: SIDEBAR_W,
                    bottom: h,
                },
                &d2d.brush,
            );
            d2d.brush.SetColor(&line);
            d2d.rt.DrawLine(
                windows_numerics::Vector2 {
                    X: SIDEBAR_W,
                    Y: 0.0,
                },
                windows_numerics::Vector2 { X: SIDEBAR_W, Y: h },
                &d2d.brush,
                1.0,
                None,
            );
        }

        draw_d2d_text(
            &d2d.rt,
            &d2d.brush,
            &d2d.fmt_brand,
            "DLAND",
            D2D_RECT_F {
                left: 20.0,
                top: 18.0,
                right: SIDEBAR_W - 12.0,
                bottom: 44.0,
            },
            ink,
        );
        draw_d2d_text(
            &d2d.rt,
            &d2d.brush,
            &d2d.fmt_sub,
            &format!("v{version} · 按需轻量设置"),
            D2D_RECT_F {
                left: 20.0,
                top: 44.0,
                right: SIDEBAR_W - 10.0,
                bottom: 64.0,
            },
            muted,
        );

        // Sidebar tabs
        for (i, t) in SettingsTab::ALL.iter().enumerate() {
            let y = 84.0 + i as f32 * 40.0;
            let rect = D2D_RECT_F {
                left: 12.0,
                top: y,
                right: SIDEBAR_W - 12.0,
                bottom: y + 34.0,
            };
            if *t == tab {
                let rr = D2D1_ROUNDED_RECT {
                    rect,
                    radiusX: 10.0,
                    radiusY: 10.0,
                };
                unsafe {
                    d2d.brush.SetColor(&card);
                    d2d.rt.FillRoundedRectangle(&rr, &d2d.brush);
                    d2d.brush.SetColor(&line);
                    d2d.rt.DrawRoundedRectangle(&rr, &d2d.brush, 0.8, None);
                }
            }
            draw_d2d_text(
                &d2d.rt,
                &d2d.brush,
                &d2d.fmt_body,
                t.title(lang),
                D2D_RECT_F {
                    left: rect.left + 12.0,
                    top: rect.top,
                    right: rect.right - 8.0,
                    bottom: rect.bottom,
                },
                ink,
            );
            self.hit_rows.push(HitRow {
                rect,
                action: NativeRowAction::SelectTab(*t),
            });
        }

        // Main heading + reset button
        let content_l = SIDEBAR_W + 26.0;
        let content_r = (w - 26.0).max(content_l + 120.0);
        draw_d2d_text(
            &d2d.rt,
            &d2d.brush,
            &d2d.fmt_heading,
            tab.title(lang),
            D2D_RECT_F {
                left: content_l,
                top: 18.0,
                right: content_r - 100.0,
                bottom: 50.0,
            },
            ink,
        );

        if tab != SettingsTab::About {
            let reset_rect = D2D_RECT_F {
                left: content_r - 92.0,
                top: 22.0,
                right: content_r,
                bottom: 48.0,
            };
            let rr = D2D1_ROUNDED_RECT {
                rect: reset_rect,
                radiusX: 8.0,
                radiusY: 8.0,
            };
            unsafe {
                d2d.brush.SetColor(&card);
                d2d.rt.FillRoundedRectangle(&rr, &d2d.brush);
                d2d.brush.SetColor(&line);
                d2d.rt.DrawRoundedRectangle(&rr, &d2d.brush, 1.0, None);
            }
            draw_d2d_text(
                &d2d.rt,
                &d2d.brush,
                &d2d.fmt_pill,
                if lang == UiLanguage::Zh {
                    "恢复默认"
                } else {
                    "Reset"
                },
                reset_rect,
                muted,
            );
            self.hit_rows.push(HitRow {
                rect: reset_rect,
                action: NativeRowAction::ResetCurrentSection,
            });
        }

        // Rows card
        let row_h = 52.0f32;
        let card_top = 64.0f32;
        let card_bot = (card_top + rows.len() as f32 * row_h + 8.0).min(h - 46.0);
        let card_rr = D2D1_ROUNDED_RECT {
            rect: D2D_RECT_F {
                left: content_l,
                top: card_top,
                right: content_r,
                bottom: card_bot,
            },
            radiusX: 14.0,
            radiusY: 14.0,
        };
        unsafe {
            d2d.brush.SetColor(&card);
            d2d.rt.FillRoundedRectangle(&card_rr, &d2d.brush);
            d2d.brush.SetColor(&line);
            d2d.rt.DrawRoundedRectangle(&card_rr, &d2d.brush, 1.0, None);
        }

        for (i, (title, subtitle, value_pill, is_accent, action)) in rows.into_iter().enumerate() {
            let y = card_top + 4.0 + i as f32 * row_h;
            if y + row_h > card_bot + 2.0 {
                break;
            }
            if i > 0 {
                unsafe {
                    d2d.brush.SetColor(&line);
                    d2d.rt.DrawLine(
                        windows_numerics::Vector2 {
                            X: content_l + 16.0,
                            Y: y,
                        },
                        windows_numerics::Vector2 {
                            X: content_r - 16.0,
                            Y: y,
                        },
                        &d2d.brush,
                        0.8,
                        None,
                    );
                }
            }

            let pill_rect = D2D_RECT_F {
                left: content_r - 134.0,
                top: y + 11.0,
                right: content_r - 16.0,
                bottom: y + 41.0,
            };
            draw_d2d_text(
                &d2d.rt,
                &d2d.brush,
                &d2d.fmt_body,
                &title,
                D2D_RECT_F {
                    left: content_l + 16.0,
                    top: y + 6.0,
                    right: pill_rect.left - 12.0,
                    bottom: y + 28.0,
                },
                ink,
            );
            draw_d2d_text(
                &d2d.rt,
                &d2d.brush,
                &d2d.fmt_sub,
                &subtitle,
                D2D_RECT_F {
                    left: content_l + 16.0,
                    top: y + 27.0,
                    right: pill_rect.left - 12.0,
                    bottom: y + 47.0,
                },
                muted,
            );

            if let Some(pill_text) = value_pill {
                let prr = D2D1_ROUNDED_RECT {
                    rect: pill_rect,
                    radiusX: 9.0,
                    radiusY: 9.0,
                };
                unsafe {
                    d2d.brush.SetColor(if is_accent { &accent } else { &paper });
                    d2d.rt.FillRoundedRectangle(&prr, &d2d.brush);
                    if !is_accent {
                        d2d.brush.SetColor(&line);
                        d2d.rt.DrawRoundedRectangle(&prr, &d2d.brush, 0.9, None);
                    }
                }
                draw_d2d_text(
                    &d2d.rt,
                    &d2d.brush,
                    &d2d.fmt_pill,
                    &pill_text,
                    pill_rect,
                    if is_accent { white } else { ink },
                );
            }

            if let Some(act) = action {
                self.hit_rows.push(HitRow {
                    rect: D2D_RECT_F {
                        left: content_l,
                        top: y,
                        right: content_r,
                        bottom: y + row_h,
                    },
                    action: act,
                });
            }
        }

        if let Some(msg) = toast {
            let t_rect = D2D_RECT_F {
                left: content_l,
                top: h - 36.0,
                right: content_r,
                bottom: h - 10.0,
            };
            draw_d2d_text(&d2d.rt, &d2d.brush, &d2d.fmt_sub, &msg, t_rect, accent);
        }

        let _ = unsafe { d2d.rt.EndDraw(None, None) };
    }

    fn build_tab_rows(&self) -> Vec<NativeRowDesc> {
        let cfg = &self.config;
        let on_off = |b: bool| {
            if b {
                "已开启".to_string()
            } else {
                "已关闭".to_string()
            }
        };
        match self.active_tab {
            SettingsTab::Appearance => vec![
                (
                    "界面语言".into(),
                    "点击在简体中文与 English 间切换".into(),
                    Some(match cfg.language {
                        UiLanguage::Zh => "简体中文".into(),
                        UiLanguage::En => "English".into(),
                    }),
                    false,
                    Some(NativeRowAction::CycleLanguage),
                ),
                (
                    "表面主题".into(),
                    "Auto 依据顶部壁纸亮度自动翻转".into(),
                    Some(format!("{:?}", cfg.surface_theme)),
                    false,
                    Some(NativeRowAction::CycleTheme),
                ),
                (
                    "灵动岛缩放".into(),
                    "Compact (90%) / Standard (100%) / Large (115%)".into(),
                    Some(format!("{:?}", cfg.island_scale)),
                    false,
                    Some(NativeRowAction::CycleScale),
                ),
                (
                    "目标显示器".into(),
                    "主显示器或跟随光标所在屏幕".into(),
                    Some(format!("{:?}", cfg.monitor_target)),
                    false,
                    Some(NativeRowAction::CycleMonitor),
                ),
                (
                    "全屏避让策略".into(),
                    "全屏应用/游戏自动隐藏灵动岛".into(),
                    Some(format!("{:?}", cfg.fullscreen_behavior)),
                    false,
                    Some(NativeRowAction::CycleFullscreen),
                ),
                (
                    "悬停自动展开".into(),
                    "鼠标停留在胶囊上时自动展开面板".into(),
                    Some(on_off(cfg.hover_auto_expand)),
                    cfg.hover_auto_expand,
                    Some(NativeRowAction::ToggleHoverExpand),
                ),
                (
                    "圆点待机模式".into(),
                    "空闲时收缩为顶部极简小圆点".into(),
                    Some(on_off(cfg.dot_mode)),
                    cfg.dot_mode,
                    Some(NativeRowAction::ToggleDotMode),
                ),
                (
                    "开机自启动".into(),
                    "写入 HKCU\\...\\Run 当前用户自启项".into(),
                    Some(on_off(self.autostart_enabled)),
                    self.autostart_enabled,
                    Some(NativeRowAction::ToggleAutoStart),
                ),
            ],
            SettingsTab::Screenshot => vec![
                (
                    "立即启动区域截图".into(),
                    "触发微信级截图、标注、贴图与 OCR".into(),
                    Some("开始截图".into()),
                    true,
                    Some(NativeRowAction::TriggerScreenshot),
                ),
                (
                    "导出图片格式".into(),
                    "循环切换 PNG / JPEG / WebP".into(),
                    Some(format!("{:?}", cfg.screenshot.format)),
                    false,
                    Some(NativeRowAction::CycleShotFormat),
                ),
                (
                    "完成后自动复制剪贴板".into(),
                    "写入 PNG + DIBV5 兼容微信与 Office".into(),
                    Some(on_off(cfg.screenshot.auto_copy_on_finish)),
                    cfg.screenshot.auto_copy_on_finish,
                    Some(NativeRowAction::ToggleShotAutoCopy),
                ),
                (
                    "默认套壳美化".into(),
                    "自动添加渐变背景、圆角与柔和阴影".into(),
                    Some(on_off(cfg.screenshot.beautify_default)),
                    cfg.screenshot.beautify_default,
                    Some(NativeRowAction::ToggleShotBeautify),
                ),
                (
                    "自动隐私打码".into(),
                    "使用本地 WinRT OCR 自动打码敏感信息".into(),
                    Some(on_off(cfg.screenshot.privacy_auto_redact)),
                    cfg.screenshot.privacy_auto_redact,
                    Some(NativeRowAction::ToggleShotPrivacyRedact),
                ),
                (
                    "截图包含灵动岛".into(),
                    "关闭时自动隐藏灵动岛再抓取桌面".into(),
                    Some(on_off(cfg.screenshot.include_island)),
                    cfg.screenshot.include_island,
                    Some(NativeRowAction::ToggleShotIncludeIsland),
                ),
            ],
            SettingsTab::Lyrics => vec![
                (
                    "启用媒体卡片 (GSMTC)".into(),
                    "显示系统正在播放的歌曲封面、进度与播控".into(),
                    Some(on_off(cfg.media_enabled)),
                    cfg.media_enabled,
                    Some(NativeRowAction::ToggleMediaEnabled),
                ),
                (
                    "8 段实时频谱律动 (WASAPI FFT)".into(),
                    "纯 Rust 1024 点 FFT，仅在播放态运行，空闲 0% CPU".into(),
                    Some(on_off(cfg.pulse_enabled)),
                    cfg.pulse_enabled,
                    Some(NativeRowAction::TogglePulseEnabled),
                ),
                (
                    "忽略浏览器媒体".into(),
                    "过滤 Edge / Chrome / Firefox 网页媒体会话".into(),
                    Some(on_off(cfg.ignore_browser_media)),
                    cfg.ignore_browser_media,
                    Some(NativeRowAction::ToggleIgnoreBrowser),
                ),
                (
                    "启用在线歌词 (默认关闭)".into(),
                    "开启后通过 WinHTTP 获取 AMLL TTML / LRCLIB".into(),
                    Some(on_off(cfg.lyrics_enabled)),
                    cfg.lyrics_enabled,
                    Some(NativeRowAction::ToggleLyricsEnabled),
                ),
                (
                    "歌词译文显示模式".into(),
                    "双语对照 / 仅译文 / 仅原文".into(),
                    Some(format!("{:?}", cfg.lyric_translation)),
                    false,
                    Some(NativeRowAction::CycleLyricTranslation),
                ),
                (
                    "全局歌词偏移微调".into(),
                    "点击步进 +100ms（超 500ms 归零循环）".into(),
                    Some(format!("{} ms", cfg.lyric_offset_ms)),
                    false,
                    Some(NativeRowAction::StepLyricOffset(100)),
                ),
            ],
            SettingsTab::ShelfWeather => vec![
                (
                    "启用剪贴板与文件中转站".into(),
                    "使用 Windows DPAPI 用户密钥加密持久化 shelf.bin".into(),
                    Some(on_off(cfg.shelf_enabled)),
                    cfg.shelf_enabled,
                    Some(NativeRowAction::ToggleShelfEnabled),
                ),
                (
                    "剪贴板保留时长".into(),
                    "已置顶条目永不自动清理".into(),
                    Some(format!("{:?}", cfg.clipboard_retention)),
                    false,
                    Some(NativeRowAction::CycleClipboardRetention),
                ),
                (
                    "文件中转站保留时长".into(),
                    "支持按时长或退出清空".into(),
                    Some(format!("{:?}", cfg.files_retention)),
                    false,
                    Some(NativeRowAction::CycleFilesRetention),
                ),
                (
                    "启用在线天气 (Open-Meteo)".into(),
                    "隐私默认关闭；开启后每 15 分钟更新降水预报".into(),
                    Some(on_off(cfg.weather_enabled)),
                    cfg.weather_enabled,
                    Some(NativeRowAction::ToggleWeatherEnabled),
                ),
                (
                    "立即刷新天气预报".into(),
                    "仅在已开启在线天气时生效".into(),
                    Some("刷新".into()),
                    cfg.weather_enabled,
                    Some(NativeRowAction::RefreshWeather),
                ),
            ],
            SettingsTab::About => vec![
                (
                    "DLAND 原生架构".into(),
                    "Rust + Win32 + D3D11 + Direct2D 1.1 + DirectComposition".into(),
                    Some(format!("v{}", self.app_version)),
                    true,
                    None,
                ),
                (
                    "按需设置中心（方案 B）".into(),
                    "关闭本窗口立即释放全部宿主与 WebView2 内存 (0 MB)".into(),
                    Some("已启用".into()),
                    false,
                    None,
                ),
                (
                    "隐私与精简承诺".into(),
                    "在线歌词/天气默认关闭；剪贴板 DPAPI 加密；已移除 AirPods/彩窗/SEP".into(),
                    None,
                    false,
                    None,
                ),
            ],
        }
    }

    fn handle_native_click(&mut self, x: f32, y: f32) {
        let matched = self
            .hit_rows
            .iter()
            .find(|r| {
                x >= r.rect.left && x <= r.rect.right && y >= r.rect.top && y <= r.rect.bottom
            })
            .map(|r| r.action.clone());
        let Some(action) = matched else {
            return;
        };

        let mut next = self.config.clone();
        match action {
            NativeRowAction::SelectTab(t) => {
                self.active_tab = t;
                unsafe {
                    let _ = InvalidateRect(Some(self.hwnd), None, false);
                }
                return;
            }
            NativeRowAction::ToggleAutoStart => {
                let req = SettingsRpcRequest::SetAutoStart {
                    enabled: !self.autostart_enabled,
                };
                if let Ok(json) = serde_json::to_string(&req) {
                    let _ = self.process_rpc(&json);
                }
                unsafe {
                    let _ = InvalidateRect(Some(self.hwnd), None, false);
                }
                return;
            }
            NativeRowAction::TriggerScreenshot => {
                if let Ok(json) = serde_json::to_string(&SettingsRpcRequest::TriggerScreenshot) {
                    let _ = self.process_rpc(&json);
                }
                unsafe {
                    let _ = InvalidateRect(Some(self.hwnd), None, false);
                }
                return;
            }
            NativeRowAction::RefreshWeather => {
                if let Ok(json) = serde_json::to_string(&SettingsRpcRequest::RefreshWeather) {
                    let _ = self.process_rpc(&json);
                }
                unsafe {
                    let _ = InvalidateRect(Some(self.hwnd), None, false);
                }
                return;
            }
            NativeRowAction::ResetCurrentSection => {
                let sec = match self.active_tab {
                    SettingsTab::Appearance => "appearance",
                    SettingsTab::Screenshot => "screenshot",
                    SettingsTab::Lyrics => "lyrics",
                    SettingsTab::ShelfWeather => "shelf",
                    SettingsTab::About => return,
                };
                if let Ok(json) = serde_json::to_string(&SettingsRpcRequest::ResetSection {
                    section: sec.to_string(),
                }) {
                    let _ = self.process_rpc(&json);
                }
                unsafe {
                    let _ = InvalidateRect(Some(self.hwnd), None, false);
                }
                return;
            }
            NativeRowAction::CycleLanguage => {
                next.language = match next.language {
                    UiLanguage::Zh => UiLanguage::En,
                    UiLanguage::En => UiLanguage::Zh,
                };
            }
            NativeRowAction::CycleTheme => {
                next.surface_theme = match next.surface_theme {
                    SurfaceThemeMode::Auto => SurfaceThemeMode::Dark,
                    SurfaceThemeMode::Dark => SurfaceThemeMode::Light,
                    SurfaceThemeMode::Light => SurfaceThemeMode::Auto,
                };
            }
            NativeRowAction::CycleScale => {
                next.island_scale = match next.island_scale {
                    IslandScalePreset::Compact => IslandScalePreset::Standard,
                    IslandScalePreset::Standard => IslandScalePreset::Large,
                    IslandScalePreset::Large => IslandScalePreset::Compact,
                };
            }
            NativeRowAction::CycleMonitor => {
                next.monitor_target = match next.monitor_target {
                    MonitorTargetMode::Primary => MonitorTargetMode::FollowCursor,
                    _ => MonitorTargetMode::Primary,
                };
            }
            NativeRowAction::CycleFullscreen => {
                next.fullscreen_behavior = match next.fullscreen_behavior {
                    FullscreenBehavior::AutoHide => FullscreenBehavior::GamesOnly,
                    FullscreenBehavior::GamesOnly => FullscreenBehavior::AlwaysShow,
                    FullscreenBehavior::AlwaysShow => FullscreenBehavior::AutoHide,
                };
            }
            NativeRowAction::ToggleHoverExpand => next.hover_auto_expand = !next.hover_auto_expand,
            NativeRowAction::ToggleDotMode => next.dot_mode = !next.dot_mode,
            NativeRowAction::CycleShotFormat => {
                next.screenshot.format = match next.screenshot.format {
                    ScreenshotFormat::Png => ScreenshotFormat::Jpeg,
                    ScreenshotFormat::Jpeg => ScreenshotFormat::WebP,
                    ScreenshotFormat::WebP => ScreenshotFormat::Png,
                };
            }
            NativeRowAction::ToggleShotAutoCopy => {
                next.screenshot.auto_copy_on_finish = !next.screenshot.auto_copy_on_finish;
            }
            NativeRowAction::ToggleShotBeautify => {
                next.screenshot.beautify_default = !next.screenshot.beautify_default;
            }
            NativeRowAction::ToggleShotPrivacyRedact => {
                next.screenshot.privacy_auto_redact = !next.screenshot.privacy_auto_redact;
            }
            NativeRowAction::ToggleShotIncludeIsland => {
                next.screenshot.include_island = !next.screenshot.include_island;
            }
            NativeRowAction::ToggleMediaEnabled => next.media_enabled = !next.media_enabled,
            NativeRowAction::TogglePulseEnabled => next.pulse_enabled = !next.pulse_enabled,
            NativeRowAction::ToggleIgnoreBrowser => {
                next.ignore_browser_media = !next.ignore_browser_media;
            }
            NativeRowAction::ToggleLyricsEnabled => next.lyrics_enabled = !next.lyrics_enabled,
            NativeRowAction::CycleLyricTranslation => {
                next.lyric_translation = match next.lyric_translation {
                    LyricTranslationMode::Both => LyricTranslationMode::TranslationOnly,
                    LyricTranslationMode::TranslationOnly => LyricTranslationMode::OriginalOnly,
                    LyricTranslationMode::OriginalOnly => LyricTranslationMode::Both,
                };
            }
            NativeRowAction::StepLyricOffset(step) => {
                let v = next.lyric_offset_ms + step;
                next.lyric_offset_ms = if v > 500 { -500 } else { v };
            }
            NativeRowAction::ToggleShelfEnabled => next.shelf_enabled = !next.shelf_enabled,
            NativeRowAction::CycleClipboardRetention => {
                next.clipboard_retention = match next.clipboard_retention {
                    ClipboardRetentionMode::OneHour => ClipboardRetentionMode::FiveHours,
                    ClipboardRetentionMode::FiveHours => ClipboardRetentionMode::TwelveHours,
                    ClipboardRetentionMode::TwelveHours => ClipboardRetentionMode::OneDay,
                    ClipboardRetentionMode::OneDay => ClipboardRetentionMode::SevenDays,
                    ClipboardRetentionMode::SevenDays => ClipboardRetentionMode::Never,
                    _ => ClipboardRetentionMode::OneHour,
                };
            }
            NativeRowAction::CycleFilesRetention => {
                next.files_retention = match next.files_retention {
                    FilesRetentionMode::OneHour => FilesRetentionMode::FiveHours,
                    FilesRetentionMode::FiveHours => FilesRetentionMode::TwelveHours,
                    FilesRetentionMode::TwelveHours => FilesRetentionMode::OneDay,
                    FilesRetentionMode::OneDay => FilesRetentionMode::ClearOnExit,
                    _ => FilesRetentionMode::OneHour,
                };
            }
            NativeRowAction::ToggleWeatherEnabled => next.weather_enabled = !next.weather_enabled,
        }

        if let Ok(json) = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
            config: Box::new(next),
        }) {
            let _ = self.process_rpc(&json);
        }
        unsafe {
            let _ = InvalidateRect(Some(self.hwnd), None, false);
        }
    }
}

fn color_rgb(r: u8, g: u8, b: u8, a: f32) -> D2D1_COLOR_F {
    D2D1_COLOR_F {
        r: f32::from(r) / 255.0,
        g: f32::from(g) / 255.0,
        b: f32::from(b) / 255.0,
        a,
    }
}

fn draw_d2d_text(
    rt: &ID2D1HwndRenderTarget,
    brush: &ID2D1SolidColorBrush,
    fmt: &IDWriteTextFormat,
    text: &str,
    rect: D2D_RECT_F,
    color: D2D1_COLOR_F,
) {
    let utf16: Vec<u16> = text.encode_utf16().collect();
    unsafe {
        brush.SetColor(&color);
        rt.DrawText(
            &utf16,
            fmt,
            &rect,
            brush,
            D2D1_DRAW_TEXT_OPTIONS_CLIP,
            DWRITE_MEASURING_MODE_NATURAL,
        );
    }
}

fn create_settings_window(state: Rc<RefCell<SettingsWndState>>) -> Result<HWND, String> {
    let hinstance =
        unsafe { GetModuleHandleW(None) }.map_err(|e| format!("GetModuleHandleW: {e}"))?;
    let class_name: Vec<u16> = SETTINGS_WINDOW_CLASS
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();
    let cursor = unsafe { LoadCursorW(None, IDC_ARROW) }.unwrap_or_default();
    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        lpfnWndProc: Some(settings_wnd_proc),
        hInstance: hinstance.into(),
        hCursor: cursor,
        lpszClassName: PCWSTR(class_name.as_ptr()),
        ..Default::default()
    };
    unsafe {
        let _ = RegisterClassExW(&wc);
    }

    let screen_w = unsafe { GetSystemMetrics(SM_CXSCREEN) };
    let screen_h = unsafe { GetSystemMetrics(SM_CYSCREEN) };
    let x = if screen_w > WIN_WIDTH {
        (screen_w - WIN_WIDTH) / 2
    } else {
        CW_USEDEFAULT
    };
    let y = if screen_h > WIN_HEIGHT {
        (screen_h - WIN_HEIGHT) / 2
    } else {
        CW_USEDEFAULT
    };

    let hwnd = unsafe {
        CreateWindowExW(
            Default::default(),
            PCWSTR(class_name.as_ptr()),
            w!("DLAND 设置中心"),
            WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX | WS_CLIPCHILDREN | WS_VISIBLE,
            x,
            y,
            WIN_WIDTH,
            WIN_HEIGHT,
            None,
            None,
            Some(hinstance.into()),
            None,
        )
    }
    .map_err(|e| format!("CreateWindowExW: {e}"))?;

    let raw = Rc::into_raw(state);
    unsafe {
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, raw as isize);
    }
    Ok(hwnd)
}

fn with_state<R>(hwnd: HWND, f: impl FnOnce(&mut SettingsWndState) -> R) -> Option<R> {
    let ptr = unsafe { GetWindowLongPtrW(hwnd, GWLP_USERDATA) } as *const RefCell<SettingsWndState>;
    if ptr.is_null() {
        return None;
    }
    let cell = unsafe { &*ptr };
    cell.try_borrow_mut().ok().map(|mut guard| f(&mut guard))
}

unsafe extern "system" fn settings_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match msg {
        WM_SIZE => {
            let width = (lparam.0 & 0xFFFF) as u32;
            let height = ((lparam.0 >> 16) & 0xFFFF) as u32;
            with_state(hwnd, |st| st.resize_surfaces(width, height));
            LRESULT(0)
        }
        WM_PAINT => {
            let mut ps = PAINTSTRUCT::default();
            unsafe {
                let _ = BeginPaint(hwnd, &mut ps);
            }
            with_state(hwnd, |st| st.paint_native());
            unsafe {
                let _ = EndPaint(hwnd, &ps);
            }
            LRESULT(0)
        }
        WM_LBUTTONDOWN => {
            let x = (lparam.0 as i16) as f32;
            let y = ((lparam.0 >> 16) as i16) as f32;
            with_state(hwnd, |st| {
                if !st.webview_ready {
                    st.handle_native_click(x, y);
                }
            });
            LRESULT(0)
        }
        WM_CLOSE => {
            unsafe {
                let _ = DestroyWindow(hwnd);
            }
            LRESULT(0)
        }
        WM_DESTROY => {
            with_state(hwnd, |st| st.teardown());
            LRESULT(0)
        }
        WM_NCDESTROY => {
            let ptr = unsafe { SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0) }
                as *const RefCell<SettingsWndState>;
            if !ptr.is_null() {
                unsafe {
                    drop(Rc::from_raw(ptr));
                }
            }
            unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
        }
        _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
    }
}

// ============================================================================
// Minimal zero-dependency raw COM vtable bridge for WebView2Loader.dll
// ============================================================================

#[repr(C)]
struct ComVtblHeader {
    query_interface:
        unsafe extern "system" fn(*mut c_void, *const GUID, *mut *mut c_void) -> HRESULT,
    add_ref: unsafe extern "system" fn(*mut c_void) -> u32,
    release: unsafe extern "system" fn(*mut c_void) -> u32,
}

unsafe fn com_add_ref(obj: *mut c_void) {
    if !obj.is_null() {
        let vtbl = unsafe { &**(obj as *const *const ComVtblHeader) };
        unsafe { (vtbl.add_ref)(obj) };
    }
}

unsafe fn com_release(obj: *mut c_void) {
    if !obj.is_null() {
        let vtbl = unsafe { &**(obj as *const *const ComVtblHeader) };
        unsafe { (vtbl.release)(obj) };
    }
}

unsafe fn wv2_env_create_controller(env: *mut c_void, hwnd: HWND, handler: *mut c_void) -> HRESULT {
    let vtbl = unsafe { *(env as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, HWND, *mut c_void) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(3)) };
    unsafe { func(env, hwnd, handler) }
}

unsafe fn wv2_controller_put_bounds(ctrl: *mut c_void, bounds: RECT) {
    let vtbl = unsafe { *(ctrl as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, RECT) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(6)) };
    let _ = unsafe { func(ctrl, bounds) };
}

unsafe fn wv2_controller_close(ctrl: *mut c_void) {
    let vtbl = unsafe { *(ctrl as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(24)) };
    let _ = unsafe { func(ctrl) };
}

unsafe fn wv2_controller_get_core(ctrl: *mut c_void) -> *mut c_void {
    let vtbl = unsafe { *(ctrl as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, *mut *mut c_void) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(25)) };
    let mut core = std::ptr::null_mut();
    if unsafe { func(ctrl, &mut core) }.is_ok() {
        core
    } else {
        std::ptr::null_mut()
    }
}

unsafe fn wv2_navigate_to_string(core: *mut c_void, html: &str) {
    let wide: Vec<u16> = html.encode_utf16().chain(std::iter::once(0)).collect();
    let vtbl = unsafe { *(core as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, PCWSTR) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(6)) };
    let _ = unsafe { func(core, PCWSTR(wide.as_ptr())) };
}

unsafe fn wv2_post_web_message_as_json(core: *mut c_void, json: &str) {
    let wide: Vec<u16> = json.encode_utf16().chain(std::iter::once(0)).collect();
    let vtbl = unsafe { *(core as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, PCWSTR) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(32)) };
    let _ = unsafe { func(core, PCWSTR(wide.as_ptr())) };
}

unsafe fn wv2_add_web_message_received(core: *mut c_void, handler: *mut c_void) {
    let vtbl = unsafe { *(core as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut i64) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(34)) };
    let mut token = 0i64;
    let _ = unsafe { func(core, handler, &mut token) };
}

unsafe fn wv2_args_try_get_string(args: *mut c_void) -> Option<String> {
    let vtbl = unsafe { *(args as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, *mut PWSTR) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(5)) };
    let mut pw = PWSTR::null();
    if unsafe { func(args, &mut pw) }.is_ok() && !pw.is_null() {
        let s = unsafe { pw.to_string().ok() };
        unsafe { CoTaskMemFree(Some(pw.0.cast())) };
        s
    } else {
        None
    }
}

#[repr(C)]
struct HandlerVtbl {
    base: ComVtblHeader,
    invoke: unsafe extern "system" fn(*mut c_void, HRESULT, *mut c_void) -> HRESULT,
}

#[repr(C)]
struct EnvCompletedHandler {
    vtbl: *const HandlerVtbl,
    refs: AtomicU32,
    hwnd: HWND,
}

impl EnvCompletedHandler {
    fn new_raw(hwnd: HWND) -> *mut c_void {
        static VTBL: HandlerVtbl = HandlerVtbl {
            base: ComVtblHeader {
                query_interface: env_qi,
                add_ref: env_add_ref,
                release: env_release,
            },
            invoke: env_invoke,
        };
        Box::into_raw(Box::new(Self {
            vtbl: &VTBL,
            refs: AtomicU32::new(1),
            hwnd,
        }))
        .cast()
    }
}

unsafe extern "system" fn env_qi(
    this: *mut c_void,
    _iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    unsafe {
        *out = this;
        env_add_ref(this);
    }
    HRESULT(0)
}

unsafe extern "system" fn env_add_ref(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const EnvCompletedHandler) };
    me.refs.fetch_add(1, Ordering::Relaxed) + 1
}

unsafe extern "system" fn env_release(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const EnvCompletedHandler) };
    let prev = me.refs.fetch_sub(1, Ordering::Release);
    if prev == 1 {
        std::sync::atomic::fence(Ordering::Acquire);
        unsafe { drop(Box::from_raw(this as *mut EnvCompletedHandler)) };
    }
    prev.saturating_sub(1)
}

unsafe extern "system" fn env_invoke(
    this: *mut c_void,
    result: HRESULT,
    env: *mut c_void,
) -> HRESULT {
    let hwnd = unsafe { (*(this as *const EnvCompletedHandler)).hwnd };
    if !unsafe { IsWindow(Some(hwnd)).as_bool() } {
        return HRESULT(0);
    }
    if result.is_err() || env.is_null() {
        with_state(hwnd, |st| {
            st.webview_pending = false;
            let _ = st.init_native_d2d(hwnd);
            unsafe {
                let _ = InvalidateRect(Some(hwnd), None, false);
            }
        });
        return HRESULT(0);
    }
    let ctrl_handler = CtrlCompletedHandler::new_raw(hwnd);
    let hr = unsafe { wv2_env_create_controller(env, hwnd, ctrl_handler) };
    if hr.is_err() {
        unsafe { com_release(ctrl_handler) };
        with_state(hwnd, |st| {
            st.webview_pending = false;
            let _ = st.init_native_d2d(hwnd);
            unsafe {
                let _ = InvalidateRect(Some(hwnd), None, false);
            }
        });
    }
    HRESULT(0)
}

#[repr(C)]
struct CtrlCompletedHandler {
    vtbl: *const HandlerVtbl,
    refs: AtomicU32,
    hwnd: HWND,
}

impl CtrlCompletedHandler {
    fn new_raw(hwnd: HWND) -> *mut c_void {
        static VTBL: HandlerVtbl = HandlerVtbl {
            base: ComVtblHeader {
                query_interface: ctrl_qi,
                add_ref: ctrl_add_ref,
                release: ctrl_release,
            },
            invoke: ctrl_invoke,
        };
        Box::into_raw(Box::new(Self {
            vtbl: &VTBL,
            refs: AtomicU32::new(1),
            hwnd,
        }))
        .cast()
    }
}

unsafe extern "system" fn ctrl_qi(
    this: *mut c_void,
    _iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    unsafe {
        *out = this;
        ctrl_add_ref(this);
    }
    HRESULT(0)
}

unsafe extern "system" fn ctrl_add_ref(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const CtrlCompletedHandler) };
    me.refs.fetch_add(1, Ordering::Relaxed) + 1
}

unsafe extern "system" fn ctrl_release(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const CtrlCompletedHandler) };
    let prev = me.refs.fetch_sub(1, Ordering::Release);
    if prev == 1 {
        std::sync::atomic::fence(Ordering::Acquire);
        unsafe { drop(Box::from_raw(this as *mut CtrlCompletedHandler)) };
    }
    prev.saturating_sub(1)
}

unsafe extern "system" fn ctrl_invoke(
    this: *mut c_void,
    result: HRESULT,
    controller: *mut c_void,
) -> HRESULT {
    let hwnd = unsafe { (*(this as *const CtrlCompletedHandler)).hwnd };
    if !unsafe { IsWindow(Some(hwnd)).as_bool() } {
        if !controller.is_null() {
            unsafe { wv2_controller_close(controller) };
        }
        return HRESULT(0);
    }
    if result.is_err() || controller.is_null() {
        with_state(hwnd, |st| {
            st.webview_pending = false;
            let _ = st.init_native_d2d(hwnd);
            unsafe {
                let _ = InvalidateRect(Some(hwnd), None, false);
            }
        });
        return HRESULT(0);
    }

    let core = unsafe { wv2_controller_get_core(controller) };
    if core.is_null() {
        unsafe { wv2_controller_close(controller) };
        with_state(hwnd, |st| {
            st.webview_pending = false;
            let _ = st.init_native_d2d(hwnd);
            unsafe {
                let _ = InvalidateRect(Some(hwnd), None, false);
            }
        });
        return HRESULT(0);
    }

    unsafe { com_add_ref(controller) };
    let mut rc = RECT::default();
    let _ = unsafe { GetClientRect(hwnd, &mut rc) };
    unsafe {
        wv2_controller_put_bounds(controller, rc);
        let msg_handler = WebMsgHandler::new_raw(hwnd);
        wv2_add_web_message_received(core, msg_handler);
        com_release(msg_handler);
        wv2_navigate_to_string(core, SETTINGS_HTML);
    }

    with_state(hwnd, |st| {
        st.webview_controller = controller;
        st.webview_core = core;
        st.webview_ready = true;
        st.webview_pending = false;
        st.native_d2d = None;
    });
    HRESULT(0)
}

#[repr(C)]
struct WebMsgVtbl {
    base: ComVtblHeader,
    invoke: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut c_void) -> HRESULT,
}

#[repr(C)]
struct WebMsgHandler {
    vtbl: *const WebMsgVtbl,
    refs: AtomicU32,
    hwnd: HWND,
}

impl WebMsgHandler {
    fn new_raw(hwnd: HWND) -> *mut c_void {
        static VTBL: WebMsgVtbl = WebMsgVtbl {
            base: ComVtblHeader {
                query_interface: msg_qi,
                add_ref: msg_add_ref,
                release: msg_release,
            },
            invoke: msg_invoke,
        };
        Box::into_raw(Box::new(Self {
            vtbl: &VTBL,
            refs: AtomicU32::new(1),
            hwnd,
        }))
        .cast()
    }
}

unsafe extern "system" fn msg_qi(
    this: *mut c_void,
    _iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    unsafe {
        *out = this;
        msg_add_ref(this);
    }
    HRESULT(0)
}

unsafe extern "system" fn msg_add_ref(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const WebMsgHandler) };
    me.refs.fetch_add(1, Ordering::Relaxed) + 1
}

unsafe extern "system" fn msg_release(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const WebMsgHandler) };
    let prev = me.refs.fetch_sub(1, Ordering::Release);
    if prev == 1 {
        std::sync::atomic::fence(Ordering::Acquire);
        unsafe { drop(Box::from_raw(this as *mut WebMsgHandler)) };
    }
    prev.saturating_sub(1)
}

unsafe extern "system" fn msg_invoke(
    this: *mut c_void,
    _sender: *mut c_void,
    args: *mut c_void,
) -> HRESULT {
    let hwnd = unsafe { (*(this as *const WebMsgHandler)).hwnd };
    if !unsafe { IsWindow(Some(hwnd)).as_bool() } || args.is_null() {
        return HRESULT(0);
    }
    if let Some(raw_json) = unsafe { wv2_args_try_get_string(args) } {
        with_state(hwnd, |st| {
            let resp = st.process_rpc(&raw_json);
            st.post_json_to_webview(&resp);
        });
    }
    HRESULT(0)
}
