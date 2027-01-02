//! Lazy-loaded Windows WebView2 + Warm Rice-Paper Direct2D Settings Window Host (Option B).
//!
//! Lifecycle guarantees:
//! - Starts completely inert (`hwnd = None`, 0 MB WebView2 RAM, 0 OS handles).
//! - On open, dynamically loads `WebView2Loader.dll` if available (pinned once per process so
//!   asynchronous COM callbacks never land in unloaded code) and boots `ICoreWebView2` pointing
//!   at [`crate::SETTINGS_HTML`] over a typed JSON-RPC bridge (`window.chrome.webview`).
//! - When `WebView2Loader.dll` is absent (e.g. standalone single-file `DLAND.exe`), seamlessly
//!   renders an interactive DPI-aware warm rice-paper (`#F6F3EC`) Direct2D + DirectWrite Settings
//!   UI inside the same window, dispatching every toggle/change through
//!   [`crate::handle_rpc_with_effects`].
//! - On `WM_CLOSE` / `WM_DESTROY`, closes `ICoreWebView2Controller` and releases all COM/D2D
//!   objects, returning background WebView2 browser memory overhead to 0 MB.

use std::cell::RefCell;
use std::ffi::c_void;
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::OnceLock;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};

use dland_core::config::{AppConfig, UiLanguage};
use dland_core::updater::UpdateSnapshot;
use windows::Win32::Foundation::{
    E_NOINTERFACE, E_POINTER, FreeLibrary, HWND, LPARAM, LRESULT, RECT, WPARAM,
};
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
use windows::Win32::Graphics::Dwm::{DWMWINDOWATTRIBUTE, DwmSetWindowAttribute};
use windows::Win32::Graphics::Gdi::{
    BeginPaint, CreateFontW, DeleteObject, EndPaint, HFONT, InvalidateRect, PAINTSTRUCT,
};
use windows::Win32::Security::WinTrust::{
    WINTRUST_ACTION_GENERIC_VERIFY_V2, WINTRUST_DATA, WINTRUST_DATA_0, WINTRUST_FILE_INFO,
    WTD_CACHE_ONLY_URL_RETRIEVAL, WTD_CHOICE_FILE, WTD_REVOKE_NONE, WTD_STATEACTION_CLOSE,
    WTD_STATEACTION_VERIFY, WTD_UI_NONE, WinVerifyTrust,
};
use windows::Win32::System::Com::CoTaskMemFree;
use windows::Win32::System::LibraryLoader::{
    GetModuleHandleW, GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW,
};
use windows::Win32::System::Registry::{HKEY_CURRENT_USER, RRF_RT_REG_DWORD, RegGetValueW};
use windows::Win32::UI::HiDpi::{GetDpiForSystem, GetDpiForWindow};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    GetKeyState, MAPVK_VSC_TO_VK, MAPVK_VSC_TO_VK_EX, MapVirtualKeyW, SetFocus, VK_CONTROL,
    VK_ESCAPE, VK_LCONTROL, VK_LMENU, VK_LSHIFT, VK_LWIN, VK_MENU, VK_PROCESSKEY, VK_RCONTROL,
    VK_RETURN, VK_RMENU, VK_RSHIFT, VK_RWIN, VK_SHIFT, VK_SNAPSHOT,
};
use windows::Win32::UI::WindowsAndMessaging::{
    CW_USEDEFAULT, CallWindowProcW, CreateWindowExW, DefWindowProcW, DestroyWindow, GWLP_USERDATA,
    GWLP_WNDPROC, GetClientRect, GetSystemMetrics, GetWindowLongPtrW, GetWindowTextLengthW,
    GetWindowTextW, HICON, IDC_ARROW, IMAGE_ICON, IsWindow, LR_DEFAULTCOLOR, LR_SHARED,
    LoadCursorW, LoadImageW, PostMessageW, RegisterClassExW, SM_CXICON, SM_CXSCREEN, SM_CXSMICON,
    SM_CYICON, SM_CYSCREEN, SM_CYSMICON, SW_RESTORE, SW_SHOW, SWP_NOACTIVATE, SWP_NOZORDER,
    SendMessageW, SetForegroundWindow, SetWindowLongPtrW, SetWindowPos, SetWindowTextW, ShowWindow,
    WM_APP, WM_CHAR, WM_CLOSE, WM_COMMAND, WM_DESTROY, WM_DPICHANGED, WM_KEYDOWN, WM_KEYUP,
    WM_KILLFOCUS, WM_LBUTTONDOWN, WM_NCDESTROY, WM_PAINT, WM_SETFONT, WM_SETTINGCHANGE, WM_SIZE,
    WM_SYSCHAR, WM_SYSKEYDOWN, WM_SYSKEYUP, WNDCLASSEXW, WNDPROC, WS_BORDER, WS_CAPTION, WS_CHILD,
    WS_CLIPCHILDREN, WS_EX_CLIENTEDGE, WS_MINIMIZEBOX, WS_OVERLAPPED, WS_SYSMENU, WS_VISIBLE,
};
use windows::core::{BOOL, GUID, HRESULT, PCWSTR, PWSTR, s, w};

use crate::host_logic::{
    apply_region_editor_input, format_rpc_error_response, resolve_settings_dark_mode_for,
    saved_toast_message, should_show_saved_toast,
};
use crate::native_ui::{
    ModifierState, NativeHostCommand, NativeUiState, RectF, SIDEBAR_W, SettingsTab, is_modifier_vk,
};
use crate::{
    SettingsRpcRequest, SettingsRpcResponse, handle_rpc_with_effects_and_update,
    is_allowed_settings_navigation_uri, is_allowed_settings_rpc_source, render_settings_html,
};

pub const SETTINGS_WINDOW_CLASS: &str = "DLAND_SETTINGS_WND";
/// Posted to the owner island window whenever Settings saves a change or triggers an action.
pub const WM_SETTINGS_EVENT: u32 = WM_APP + 140;

const WIN_WIDTH_DIP: i32 = 900;
const WIN_HEIGHT_DIP: i32 = 640;

fn is_windows_apps_dark_mode() -> bool {
    let mut val: u32 = 1;
    let mut size = std::mem::size_of::<u32>() as u32;
    let err = unsafe {
        RegGetValueW(
            HKEY_CURRENT_USER,
            w!("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize"),
            w!("AppsUseLightTheme"),
            RRF_RT_REG_DWORD,
            None,
            Some((&mut val as *mut u32).cast()),
            Some(&mut size),
        )
    };
    err.is_ok() && val == 0
}

fn resolve_settings_dark_mode(cfg: &AppConfig) -> bool {
    resolve_settings_dark_mode_for(cfg.surface_theme, is_windows_apps_dark_mode())
}

/// Matches the Win11 DWM title bar seamlessly to the Settings canvas (eliminating jarring
/// system accent caption bars). Gracefully no-ops on older Windows 10 builds.
fn apply_dwm_window_theme(hwnd: HWND, is_dark: bool) {
    if hwnd.is_invalid() {
        return;
    }
    let dark_flag: u32 = u32::from(is_dark);
    // Win32 COLORREF is 0x00BBGGRR: dark #141416 -> 0x00161414, light #F6F4EF -> 0x00EFF4F6.
    let caption_color: u32 = if is_dark { 0x0016_1414 } else { 0x00EF_F4F6 };
    let text_color: u32 = if is_dark { 0x00F6_F4F4 } else { 0x001B_1818 };
    unsafe {
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWINDOWATTRIBUTE(20), // DWMWA_USE_IMMERSIVE_DARK_MODE
            (&dark_flag as *const u32).cast(),
            std::mem::size_of::<u32>() as u32,
        );
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWINDOWATTRIBUTE(35), // DWMWA_CAPTION_COLOR
            (&caption_color as *const u32).cast(),
            std::mem::size_of::<u32>() as u32,
        );
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWINDOWATTRIBUTE(36), // DWMWA_TEXT_COLOR
            (&text_color as *const u32).cast(),
            std::mem::size_of::<u32>() as u32,
        );
    }
}

/// `D2DERR_RECREATE_TARGET` (`0x8899000C`): Direct2D device lost; recreate render target cleanly.
const D2DERR_RECREATE_TARGET_HR: HRESULT = HRESULT(0x8899_000Cu32 as i32);

/// COM `IUnknown` IID (`00000000-0000-0000-C000-000000000046`).
const IID_IUNKNOWN: GUID = GUID::from_u128(0x0000_0000_0000_0000_C000_0000_0000_0046);
/// `ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler`
const IID_ENV_COMPLETED_HANDLER: GUID = GUID::from_u128(0x4E8A_3389_C9D8_4BD2_B6B5_124F_EE6C_C14D);
/// `ICoreWebView2CreateCoreWebView2ControllerCompletedHandler`
const IID_CTRL_COMPLETED_HANDLER: GUID = GUID::from_u128(0x6C48_19F3_C9B7_4260_8127_C9F5_BDE7_F68C);
/// `ICoreWebView2WebMessageReceivedEventHandler`
const IID_WEB_MSG_HANDLER: GUID = GUID::from_u128(0x5721_3F19_00E6_49FA_8E07_898E_A01E_CBD2);
/// `ICoreWebView2NavigationStartingEventHandler`
const IID_NAV_STARTING_HANDLER: GUID = GUID::from_u128(0x9ADB_E429_F36D_432B_9DDC_F888_1FBD_76E3);
/// `ICoreWebView2NewWindowRequestedEventHandler`
const IID_NEW_WINDOW_HANDLER: GUID = GUID::from_u128(0xD4C1_85FE_C81C_4989_97AF_2D3F_A7AB_5651);
/// `ICoreWebView2Controller4`
const IID_CONTROLLER4: GUID = GUID::from_u128(0x97D4_18D5_A426_4E49_A151_E1A1_0F32_7D9E);

type CreateEnvFn = unsafe extern "system" fn(PCWSTR, PCWSTR, *mut c_void, *mut c_void) -> HRESULT;

/// Process-pinned `CreateCoreWebView2EnvironmentWithOptions` entry point from `WebView2Loader.dll`.
/// Never calls `FreeLibrary` after a successful load so in-flight async COM callbacks cannot fault
/// on unloaded DLL code during window teardown.
static WEBVIEW2_CREATE_ENV_FN: OnceLock<Option<CreateEnvFn>> = OnceLock::new();

fn resolve_webview2_loader_path() -> Option<PathBuf> {
    let exe_dir = std::env::current_exe().ok()?.parent()?.to_path_buf();
    let dll_path = exe_dir.join("WebView2Loader.dll");
    dll_path.is_file().then_some(dll_path)
}

/// Verifies the Authenticode signature of a DLL on disk without making network requests.
fn verify_authenticode_signature(path: &Path) -> bool {
    let wide_path: Vec<u16> = path
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();

    let mut file_info = WINTRUST_FILE_INFO {
        cbStruct: std::mem::size_of::<WINTRUST_FILE_INFO>() as u32,
        pcwszFilePath: PCWSTR(wide_path.as_ptr()),
        hFile: windows::Win32::Foundation::HANDLE::default(),
        pgKnownSubject: std::ptr::null_mut(),
    };

    let mut trust_data = WINTRUST_DATA {
        cbStruct: std::mem::size_of::<WINTRUST_DATA>() as u32,
        dwUIChoice: WTD_UI_NONE,
        fdwRevocationChecks: WTD_REVOKE_NONE,
        dwUnionChoice: WTD_CHOICE_FILE,
        Anonymous: WINTRUST_DATA_0 {
            pFile: &mut file_info,
        },
        dwStateAction: WTD_STATEACTION_VERIFY,
        dwProvFlags: WTD_CACHE_ONLY_URL_RETRIEVAL,
        ..Default::default()
    };

    let mut action_id = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    let status = unsafe {
        WinVerifyTrust(
            HWND(-1isize as *mut c_void),
            &mut action_id,
            (&mut trust_data as *mut WINTRUST_DATA).cast(),
        )
    };

    trust_data.dwStateAction = WTD_STATEACTION_CLOSE;
    unsafe {
        let _ = WinVerifyTrust(
            HWND(-1isize as *mut c_void),
            &mut action_id,
            (&mut trust_data as *mut WINTRUST_DATA).cast(),
        );
    }

    status == 0
}

fn load_webview2_create_env_fn() -> Option<CreateEnvFn> {
    *WEBVIEW2_CREATE_ENV_FN.get_or_init(|| {
        let dll_path = resolve_webview2_loader_path()?;
        if !verify_authenticode_signature(&dll_path) {
            return None;
        }
        let wide_path: Vec<u16> = dll_path
            .as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        let Ok(loader) = (unsafe {
            LoadLibraryExW(
                PCWSTR(wide_path.as_ptr()),
                None,
                LOAD_LIBRARY_SEARCH_SYSTEM32,
            )
        }) else {
            return None;
        };
        let Some(proc) =
            (unsafe { GetProcAddress(loader, s!("CreateCoreWebView2EnvironmentWithOptions")) })
        else {
            unsafe {
                let _ = FreeLibrary(loader);
            }
            return None;
        };
        let func: CreateEnvFn = unsafe { std::mem::transmute(proc) };
        Some(func)
    })
}

pub use crate::SettingsUpdate;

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
        self.open_or_focus_tab(
            owner_hwnd,
            config,
            autostart_enabled,
            app_version,
            None,
            &UpdateSnapshot::Idle,
        )
    }

    pub fn open_or_focus_tab(
        &mut self,
        owner_hwnd: HWND,
        config: &AppConfig,
        autostart_enabled: bool,
        app_version: &str,
        initial_tab: Option<SettingsTab>,
        update_state: &UpdateSnapshot,
    ) -> Result<(), String> {
        if let Some(hwnd) = self.hwnd
            && !hwnd.is_invalid()
            && unsafe { IsWindow(Some(hwnd)).as_bool() }
        {
            with_state(hwnd, |st| {
                st.set_update_state(update_state.clone());
                if let Some(tab) = initial_tab {
                    st.select_tab(tab);
                }
            });
            unsafe {
                let _ = ShowWindow(hwnd, SW_RESTORE);
                let _ = SetForegroundWindow(hwnd);
            }
            return Ok(());
        }

        let (tx, rx) = mpsc::channel();
        let mut wnd_state = SettingsWndState::new(
            owner_hwnd,
            config.clone(),
            autostart_enabled,
            app_version.to_string(),
            tx,
        );
        wnd_state.ui.update_state = update_state.clone();
        if let Some(tab) = initial_tab {
            wnd_state.ui.active_tab = tab;
            wnd_state.pending_webview_tab = Some(tab);
        }
        let state = Rc::new(RefCell::new(wnd_state));

        let hwnd = create_settings_window(Rc::clone(&state), config.language)?;
        apply_dwm_window_theme(hwnd, resolve_settings_dark_mode(config));
        {
            let mut st = state.borrow_mut();
            st.hwnd = hwnd;
            st.try_init_webview2(hwnd);
            if !st.webview_ready && !st.webview_pending {
                let _ = st.init_native_d2d(hwnd);
            }
        }
        unsafe {
            let _ = InvalidateRect(Some(hwnd), None, false);
            let _ = ShowWindow(hwnd, SW_SHOW);
            let _ = SetForegroundWindow(hwnd);
        }
        self.hwnd = Some(hwnd);
        self.rx = Some(rx);
        Ok(())
    }

    pub fn push_update_state(&self, update_state: &UpdateSnapshot) {
        if let Some(hwnd) = self.hwnd
            && !hwnd.is_invalid()
            && unsafe { IsWindow(Some(hwnd)).as_bool() }
        {
            with_state(hwnd, |st| st.set_update_state(update_state.clone()));
        }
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

const REGION_EDIT_CTRL_ID: usize = 4101;
const ES_AUTOHSCROLL_STYLE: u32 = 0x0080;
const EN_KILLFOCUS_CODE: u16 = 0x0200;
const WM_REGION_EDITOR_DONE: u32 = WM_APP + 141;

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
    ui: NativeUiState,
    region_edit_hwnd: Option<HWND>,
    region_edit_font: Option<HFONT>,
    region_edit_orig_proc: WNDPROC,
    native_d2d: Option<NativeD2D>,
    webview_controller: *mut c_void,
    webview_core: *mut c_void,
    webview_ready: bool,
    webview_pending: bool,
    pending_webview_tab: Option<SettingsTab>,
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
            ui: NativeUiState::new(),
            region_edit_hwnd: None,
            region_edit_font: None,
            region_edit_orig_proc: None,
            native_d2d: None,
            webview_controller: std::ptr::null_mut(),
            webview_core: std::ptr::null_mut(),
            webview_ready: false,
            webview_pending: false,
            pending_webview_tab: None,
        }
    }

    fn set_update_state(&mut self, state: UpdateSnapshot) {
        self.ui.update_state = state.clone();
        if self.webview_ready
            && let Ok(json) = serde_json::to_string(&SettingsRpcResponse::UpdateState { state })
        {
            self.post_json_to_webview(&json);
        } else if !self.hwnd.is_invalid() {
            unsafe {
                let _ = InvalidateRect(Some(self.hwnd), None, false);
            }
        }
    }

    fn select_tab(&mut self, tab: SettingsTab) {
        self.ui.active_tab = tab;
        if self.webview_ready {
            if let Ok(json) = serde_json::to_string(&SettingsRpcResponse::SelectTab {
                tab: tab.html_tab_id().to_string(),
            }) {
                self.post_json_to_webview(&json);
            }
        } else {
            self.pending_webview_tab = Some(tab);
            if !self.hwnd.is_invalid() {
                unsafe {
                    let _ = InvalidateRect(Some(self.hwnd), None, false);
                }
            }
        }
    }

    fn cancel_recording_hotkey(&mut self) {
        if let Some(req) = self.ui.set_recording_hotkey(None)
            && let Ok(json) = serde_json::to_string(&req)
        {
            let _ = self.process_rpc(&json);
        }
    }

    fn execute_native_commands(&mut self, commands: Vec<NativeHostCommand>) {
        let mut repaint = false;
        for cmd in commands {
            match cmd {
                NativeHostCommand::Rpc(req) => {
                    if let Ok(json) = serde_json::to_string(&req) {
                        let _ = self.process_rpc(&json);
                    }
                }
                NativeHostCommand::OpenRegionEditor => {
                    self.open_region_editor();
                }
                NativeHostCommand::SetToast(msg) => {
                    self.ui.toast = Some(msg);
                }
                NativeHostCommand::Repaint => {
                    repaint = true;
                }
            }
        }
        if repaint && !self.hwnd.is_invalid() {
            unsafe {
                let _ = InvalidateRect(Some(self.hwnd), None, false);
            }
        }
    }

    fn open_region_editor(&mut self) {
        self.close_region_editor(false);
        let Some(rect_dip) = self.ui.region_edit_rect_dip else {
            return;
        };
        let dpi = unsafe { GetDpiForWindow(self.hwnd) }.max(96) as f32;
        let scale = dpi / 96.0;
        let x = (rect_dip.left * scale).round() as i32;
        let y = (rect_dip.top * scale).round() as i32;
        let w = ((rect_dip.right - rect_dip.left) * scale)
            .round()
            .max(120.0) as i32;
        let h = ((rect_dip.bottom - rect_dip.top) * scale).round().max(26.0) as i32;
        let initial = self.config.weather_region.clone().unwrap_or_default();
        let init_w: Vec<u16> = initial.encode_utf16().chain(std::iter::once(0)).collect();
        let hinst = unsafe { GetModuleHandleW(None) }.ok().map(Into::into);
        let style = WS_CHILD
            | WS_VISIBLE
            | WS_BORDER
            | windows::Win32::UI::WindowsAndMessaging::WINDOW_STYLE(ES_AUTOHSCROLL_STYLE);
        let Ok(edit_hwnd) = (unsafe {
            CreateWindowExW(
                WS_EX_CLIENTEDGE,
                w!("EDIT"),
                PCWSTR(init_w.as_ptr()),
                style,
                x,
                y,
                w,
                h,
                Some(self.hwnd),
                Some(windows::Win32::UI::WindowsAndMessaging::HMENU(
                    REGION_EDIT_CTRL_ID as *mut c_void,
                )),
                hinst,
                None,
            )
        }) else {
            return;
        };
        let font_px = -((13.0 * scale).round() as i32);
        let font = unsafe {
            use windows::Win32::Graphics::Gdi::{
                FONT_CHARSET, FONT_CLIP_PRECISION, FONT_OUTPUT_PRECISION, FONT_QUALITY,
            };
            CreateFontW(
                font_px,
                0,
                0,
                0,
                400,
                0,
                0,
                0,
                FONT_CHARSET(1),
                FONT_OUTPUT_PRECISION(0),
                FONT_CLIP_PRECISION(0),
                FONT_QUALITY(5),
                0,
                w!("Segoe UI"),
            )
        };
        if !font.is_invalid() {
            unsafe {
                let _ = SendMessageW(
                    edit_hwnd,
                    WM_SETFONT,
                    Some(WPARAM(font.0 as usize)),
                    Some(LPARAM(1)),
                );
            }
            self.region_edit_font = Some(font);
        }
        unsafe {
            SetWindowLongPtrW(edit_hwnd, GWLP_USERDATA, self.hwnd.0 as isize);
            let prev_ptr = SetWindowLongPtrW(
                edit_hwnd,
                GWLP_WNDPROC,
                region_edit_subclass_proc as *const () as isize,
            );
            let orig: WNDPROC = if prev_ptr != 0 {
                Some(std::mem::transmute::<
                    isize,
                    unsafe extern "system" fn(HWND, u32, WPARAM, LPARAM) -> LRESULT,
                >(prev_ptr))
            } else {
                None
            };
            self.region_edit_orig_proc = orig;
            let _ = SetFocus(Some(edit_hwnd));
            // Select all text so typing immediately replaces existing city.
            let _ = SendMessageW(
                edit_hwnd,
                0x00B1, // EM_SETSEL
                Some(WPARAM(0)),
                Some(LPARAM(-1isize)),
            );
        }
        self.region_edit_hwnd = Some(edit_hwnd);
        self.ui.region_editor_open = true;
        self.ui.toast = Some(match self.config.language {
            UiLanguage::Zh => {
                "输入城市名（如 上海、深圳市南山区），按 Enter 保存，Esc 取消，留空自动定位".into()
            }
            UiLanguage::En => {
                "Type a city name, press Enter to save, Esc to cancel, empty for auto IP".into()
            }
        });
        unsafe {
            let _ = InvalidateRect(Some(self.hwnd), None, false);
        }
    }

    fn close_region_editor(&mut self, commit: bool) {
        self.ui.region_editor_open = false;
        let Some(edit_hwnd) = self.region_edit_hwnd.take() else {
            return;
        };
        let typed = if commit && unsafe { IsWindow(Some(edit_hwnd)).as_bool() } {
            let len = unsafe { GetWindowTextLengthW(edit_hwnd) }.max(0) as usize;
            let mut buf = vec![0u16; len + 1];
            let got = unsafe { GetWindowTextW(edit_hwnd, &mut buf) }.max(0) as usize;
            Some(String::from_utf16_lossy(&buf[..got]).trim().to_string())
        } else {
            None
        };
        self.region_edit_orig_proc = None;
        if unsafe { IsWindow(Some(edit_hwnd)).as_bool() } {
            unsafe {
                let _ = DestroyWindow(edit_hwnd);
            }
        }
        if let Some(font) = self.region_edit_font.take() {
            unsafe {
                let _ = DeleteObject(font.into());
            }
        }
        if let Some(text) = typed
            && let Some(next) = apply_region_editor_input(&self.config, &text)
            && let Ok(json) = serde_json::to_string(&SettingsRpcRequest::SaveConfig {
                config: Box::new(next),
            })
        {
            let _ = self.process_rpc(&json);
        }
        if !self.hwnd.is_invalid() && unsafe { IsWindow(Some(self.hwnd)).as_bool() } {
            unsafe {
                let _ = SetFocus(Some(self.hwnd));
                let _ = InvalidateRect(Some(self.hwnd), None, false);
            }
        }
    }

    fn process_rpc(&mut self, raw_json: &str) -> String {
        match handle_rpc_with_effects_and_update(
            raw_json,
            &mut self.config,
            &mut self.autostart_enabled,
            &self.app_version,
            &self.ui.update_state,
        ) {
            Ok((resp, effects)) => {
                if let Some(tab) = self.pending_webview_tab.take()
                    && self.webview_ready
                    && let Ok(sel_json) = serde_json::to_string(&SettingsRpcResponse::SelectTab {
                        tab: tab.html_tab_id().to_string(),
                    })
                {
                    self.post_json_to_webview(&sel_json);
                }
                if !effects.is_empty() {
                    let show_saved_toast = should_show_saved_toast(&effects);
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
                    self.update_window_title();
                    if show_saved_toast {
                        self.ui.toast = Some(saved_toast_message(self.config.language).into());
                    }
                }
                resp
            }
            Err(err) => {
                let message = err.to_string();
                self.ui.toast = Some(message.clone());
                format_rpc_error_response(&message)
            }
        }
    }

    fn update_window_title(&self) {
        if self.hwnd.is_invalid() {
            return;
        }
        apply_dwm_window_theme(self.hwnd, resolve_settings_dark_mode(&self.config));
        let title = match self.config.language {
            UiLanguage::Zh => w!("DLAND 设置中心"),
            UiLanguage::En => w!("DLAND Settings"),
        };
        unsafe {
            let _ = SetWindowTextW(self.hwnd, title);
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
        let Some(create_env) = load_webview2_create_env_fn() else {
            return;
        };
        self.webview_pending = true;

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
        // Always release our caller reference: WebView2 AddRefs the handler if async creation starts.
        unsafe { com_release(handler) };
        if hr.is_err() {
            self.webview_pending = false;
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

    fn set_native_dpi(&self, new_dpi: f32) {
        let dpi = new_dpi.max(96.0);
        if let Some(d2d) = &self.native_d2d {
            unsafe {
                d2d.rt.SetDpi(dpi, dpi);
            }
        }
    }

    fn teardown(&mut self) {
        self.cancel_recording_hotkey();
        self.close_region_editor(false);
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
        self.ui.suppress_syskeyup = false;
        self.native_d2d = None;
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
        let win_dpi = unsafe { GetDpiForWindow(hwnd) }.max(96) as f32;
        unsafe {
            rt.SetDpi(win_dpi, win_dpi);
        }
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
            13.2,
            DWRITE_TEXT_ALIGNMENT_LEADING,
        )?;
        let fmt_sub = make_fmt(
            DWRITE_FONT_WEIGHT_NORMAL,
            11.4,
            DWRITE_TEXT_ALIGNMENT_LEADING,
        )?;
        let fmt_pill = make_fmt(
            DWRITE_FONT_WEIGHT_SEMI_BOLD,
            12.0,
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

    fn physical_to_dip(&self, phys_x: f32, phys_y: f32) -> (f32, f32) {
        if let Some(d2d) = &self.native_d2d {
            let mut dpi_x = 96.0f32;
            let mut dpi_y = 96.0f32;
            unsafe {
                d2d.rt.GetDpi(&mut dpi_x, &mut dpi_y);
            }
            (
                phys_x * 96.0 / dpi_x.max(1.0),
                phys_y * 96.0 / dpi_y.max(1.0),
            )
        } else {
            (phys_x, phys_y)
        }
    }

    fn paint_native(&mut self) {
        if self.webview_ready {
            return;
        }
        if self.native_d2d.is_none() && self.init_native_d2d(self.hwnd).is_err() {
            return;
        }

        // Always lay out in Direct2D DIPs so 125% / 150% / 200% displays match hit boxes 1:1.
        let (w, h) = {
            let Some(d2d) = &self.native_d2d else {
                return;
            };
            let size = unsafe { d2d.rt.GetSize() };
            (size.width.max(1.0), size.height.max(1.0))
        };

        let active_modifiers = if self.ui.recording_hotkey.is_some() {
            current_modifier_state(false)
        } else {
            ModifierState::default()
        };
        let layout = self.ui.compute_layout(
            w,
            h,
            &self.config,
            self.autostart_enabled,
            &self.app_version,
            active_modifiers,
        );
        let lang = self.config.language;
        let tab = self.ui.active_tab;
        let version = self.app_version.clone();
        let toast = self.ui.toast.clone();

        let Some(d2d) = &self.native_d2d else {
            return;
        };

        let is_dark = resolve_settings_dark_mode(&self.config);
        let (paper, sidebar, card, ink, muted, line, accent, on_accent) = if is_dark {
            (
                color_rgb(0x14, 0x14, 0x16, 1.0),
                color_rgb(0x1B, 0x1B, 0x1F, 1.0),
                color_rgb(0x1F, 0x1F, 0x24, 1.0),
                color_rgb(0xF4, 0xF4, 0xF6, 1.0),
                color_rgb(0x98, 0x98, 0xA3, 1.0),
                color_rgb(0xFF, 0xFF, 0xFF, 0.10),
                color_rgb(0x10, 0xB9, 0x81, 1.0),
                color_rgb(0x0B, 0x1F, 0x14, 1.0),
            )
        } else {
            (
                color_rgb(0xF6, 0xF4, 0xEF, 1.0),
                color_rgb(0xEE, 0xEA, 0xE2, 1.0),
                color_rgb(0xFF, 0xFF, 0xFF, 1.0),
                color_rgb(0x18, 0x18, 0x1B, 1.0),
                color_rgb(0x5C, 0x5A, 0x55, 1.0),
                color_rgb(0x18, 0x18, 0x1B, 0.10),
                color_rgb(0x05, 0x7A, 0x3C, 1.0),
                color_rgb(0xFF, 0xFF, 0xFF, 1.0),
            )
        };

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
        let subtitle_tag = dland_core::version::format_display_version(&version);
        draw_d2d_text(
            &d2d.rt,
            &d2d.brush,
            &d2d.fmt_sub,
            &subtitle_tag,
            D2D_RECT_F {
                left: 20.0,
                top: 44.0,
                right: SIDEBAR_W - 10.0,
                bottom: 64.0,
            },
            muted,
        );

        // Sidebar tabs
        for (t, tab_rect) in &layout.sidebar_tabs {
            let rect = rect_to_d2d(*tab_rect);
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
        }

        // Main heading + reset button
        let content_l = layout.content_l;
        let content_r = layout.content_r;
        draw_d2d_text(
            &d2d.rt,
            &d2d.brush,
            &d2d.fmt_heading,
            tab.title(lang),
            D2D_RECT_F {
                left: content_l,
                top: 18.0,
                right: content_r - 104.0,
                bottom: 50.0,
            },
            ink,
        );

        if let Some(reset_rect) = layout.reset_rect {
            let reset_rect = rect_to_d2d(reset_rect);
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
        }

        // Rows card
        let card_rr = D2D1_ROUNDED_RECT {
            rect: rect_to_d2d(layout.card_rect),
            radiusX: 14.0,
            radiusY: 14.0,
        };
        unsafe {
            d2d.brush.SetColor(&card);
            d2d.rt.FillRoundedRectangle(&card_rr, &d2d.brush);
            d2d.brush.SetColor(&line);
            d2d.rt.DrawRoundedRectangle(&card_rr, &d2d.brush, 1.0, None);
        }

        for row in layout.rows {
            if let Some(y) = row.divider_y {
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

            if let (Some((sec_label, _)), Some(sec_rect)) =
                (&row.desc.secondary_pill, row.secondary_pill_rect)
            {
                draw_pill_button(
                    &d2d.rt,
                    &d2d.brush,
                    &d2d.fmt_pill,
                    rect_to_d2d(sec_rect),
                    sec_label,
                    paper,
                    line,
                    ink,
                    false,
                );
            }
            if let (Some((ter_label, _)), Some(ter_rect)) =
                (&row.desc.tertiary_pill, row.tertiary_pill_rect)
            {
                draw_pill_button(
                    &d2d.rt,
                    &d2d.brush,
                    &d2d.fmt_pill,
                    rect_to_d2d(ter_rect),
                    ter_label,
                    paper,
                    line,
                    muted,
                    false,
                );
            }

            draw_d2d_text(
                &d2d.rt,
                &d2d.brush,
                &d2d.fmt_body,
                &row.desc.title,
                rect_to_d2d(row.title_rect),
                ink,
            );
            draw_d2d_text(
                &d2d.rt,
                &d2d.brush,
                &d2d.fmt_sub,
                &row.desc.subtitle,
                rect_to_d2d(row.subtitle_rect),
                muted,
            );

            if let (Some(pill_text), Some(pill_rect)) = (&row.desc.value_pill, row.value_pill_rect)
            {
                draw_pill_button(
                    &d2d.rt,
                    &d2d.brush,
                    &d2d.fmt_pill,
                    rect_to_d2d(pill_rect),
                    pill_text,
                    if row.desc.is_accent { accent } else { paper },
                    line,
                    if row.desc.is_accent { on_accent } else { ink },
                    row.desc.is_accent,
                );
            }
        }

        if let Some(msg) = toast {
            let t_rect = D2D_RECT_F {
                left: content_l,
                top: h - 34.0,
                right: content_r,
                bottom: h - 8.0,
            };
            draw_d2d_text(&d2d.rt, &d2d.brush, &d2d.fmt_sub, &msg, t_rect, accent);
        }

        if let Err(err) = unsafe { d2d.rt.EndDraw(None, None) }
            && err.code() == D2DERR_RECREATE_TARGET_HR
        {
            self.native_d2d = None;
            unsafe {
                let _ = InvalidateRect(Some(self.hwnd), None, false);
            }
        }
    }

    fn handle_native_click(&mut self, phys_x: f32, phys_y: f32) {
        // Ensure the settings window owns keyboard focus so hotkey recording receives all keys
        // even when opened from the WS_EX_NOACTIVATE island pill.
        if self.region_edit_hwnd.is_some() {
            self.close_region_editor(true);
        }
        unsafe {
            let _ = SetFocus(Some(self.hwnd));
        }

        let (x, y) = self.physical_to_dip(phys_x, phys_y);
        let commands = self
            .ui
            .handle_click(x, y, &self.config, self.autostart_enabled);
        self.execute_native_commands(commands);
    }

    fn handle_native_keydown(&mut self, raw_vk: u32, lparam: LPARAM, is_syskey: bool) -> bool {
        if self.ui.recording_hotkey.is_none() {
            return false;
        }
        // Recover the real virtual key from hardware scan code when a Chinese IME intercepts
        // WM_KEYDOWN and delivers VK_PROCESSKEY (0xE5).
        let vk = if raw_vk == u32::from(VK_PROCESSKEY.0) {
            let scancode = ((lparam.0 as u32) >> 16) & 0xFF;
            let extended = ((lparam.0 as u32) & (1 << 24)) != 0;
            let mapped = unsafe { MapVirtualKeyW(scancode, MAPVK_VSC_TO_VK_EX) };
            let resolved = if mapped != 0 {
                mapped
            } else {
                unsafe { MapVirtualKeyW(scancode, MAPVK_VSC_TO_VK) }
            };
            if extended && resolved == u32::from(VK_RETURN.0) {
                u32::from(VK_RETURN.0)
            } else if resolved != 0 {
                resolved
            } else {
                raw_vk
            }
        } else {
            raw_vk
        };

        let alt_from_lparam = ((lparam.0 as u32) & (1 << 29)) != 0;
        let modifiers = current_modifier_state(alt_from_lparam);
        let (handled, commands) = self
            .ui
            .handle_keydown(vk, modifiers, is_syskey, &self.config);
        self.execute_native_commands(commands);
        handled
    }
}

fn rect_to_d2d(r: RectF) -> D2D_RECT_F {
    D2D_RECT_F {
        left: r.left,
        top: r.top,
        right: r.right,
        bottom: r.bottom,
    }
}

fn key_down(vk: u16) -> bool {
    (unsafe { GetKeyState(i32::from(vk)) } as u16 & 0x8000) != 0
}

fn current_modifier_state(alt_from_lparam: bool) -> ModifierState {
    ModifierState {
        ctrl: key_down(VK_CONTROL.0) || key_down(VK_LCONTROL.0) || key_down(VK_RCONTROL.0),
        alt: alt_from_lparam || key_down(VK_MENU.0) || key_down(VK_LMENU.0) || key_down(VK_RMENU.0),
        shift: key_down(VK_SHIFT.0) || key_down(VK_LSHIFT.0) || key_down(VK_RSHIFT.0),
        win: key_down(VK_LWIN.0) || key_down(VK_RWIN.0),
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

#[allow(clippy::too_many_arguments)]
fn draw_pill_button(
    rt: &ID2D1HwndRenderTarget,
    brush: &ID2D1SolidColorBrush,
    fmt: &IDWriteTextFormat,
    rect: D2D_RECT_F,
    label: &str,
    bg: D2D1_COLOR_F,
    border: D2D1_COLOR_F,
    fg: D2D1_COLOR_F,
    filled_accent: bool,
) {
    let prr = D2D1_ROUNDED_RECT {
        rect,
        radiusX: 8.0,
        radiusY: 8.0,
    };
    unsafe {
        brush.SetColor(&bg);
        rt.FillRoundedRectangle(&prr, brush);
        if !filled_accent {
            brush.SetColor(&border);
            rt.DrawRoundedRectangle(&prr, brush, 0.9, None);
        }
    }
    draw_d2d_text(rt, brush, fmt, label, rect, fg);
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

fn create_settings_window(
    state: Rc<RefCell<SettingsWndState>>,
    language: UiLanguage,
) -> Result<HWND, String> {
    let hinstance =
        unsafe { GetModuleHandleW(None) }.map_err(|e| format!("GetModuleHandleW: {e}"))?;
    let class_name: Vec<u16> = SETTINGS_WINDOW_CLASS
        .encode_utf16()
        .chain(std::iter::once(0))
        .collect();
    let cursor = unsafe { LoadCursorW(None, IDC_ARROW) }.unwrap_or_default();
    let load_icon = |cx_metric, cy_metric| -> HICON {
        let (cx, cy) = unsafe { (GetSystemMetrics(cx_metric), GetSystemMetrics(cy_metric)) };
        unsafe {
            LoadImageW(
                Some(hinstance.into()),
                PCWSTR(core::ptr::without_provenance(1)),
                IMAGE_ICON,
                cx,
                cy,
                LR_DEFAULTCOLOR | LR_SHARED,
            )
        }
        .ok()
        .map(|h| HICON(h.0))
        .unwrap_or_default()
    };
    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        lpfnWndProc: Some(settings_wnd_proc),
        hInstance: hinstance.into(),
        hIcon: load_icon(SM_CXICON, SM_CYICON),
        hIconSm: load_icon(SM_CXSMICON, SM_CYSMICON),
        hCursor: cursor,
        lpszClassName: PCWSTR(class_name.as_ptr()),
        ..Default::default()
    };
    unsafe {
        let _ = RegisterClassExW(&wc);
    }

    let dpi = unsafe { GetDpiForSystem() }.max(96) as i32;
    let win_w = (WIN_WIDTH_DIP * dpi + 48) / 96;
    let win_h = (WIN_HEIGHT_DIP * dpi + 48) / 96;

    let screen_w = unsafe { GetSystemMetrics(SM_CXSCREEN) };
    let screen_h = unsafe { GetSystemMetrics(SM_CYSCREEN) };
    let x = if screen_w > win_w {
        (screen_w - win_w) / 2
    } else {
        CW_USEDEFAULT
    };
    let y = if screen_h > win_h {
        (screen_h - win_h) / 2
    } else {
        CW_USEDEFAULT
    };

    let title = match language {
        UiLanguage::Zh => w!("DLAND 设置中心"),
        UiLanguage::En => w!("DLAND Settings"),
    };

    // Omit WS_VISIBLE so GWLP_USERDATA and D2D/WebView2 state are bound before the first WM_PAINT.
    let hwnd = unsafe {
        CreateWindowExW(
            Default::default(),
            PCWSTR(class_name.as_ptr()),
            title,
            WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX | WS_CLIPCHILDREN,
            x,
            y,
            win_w,
            win_h,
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

unsafe extern "system" fn region_edit_subclass_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    let parent = HWND(unsafe { GetWindowLongPtrW(hwnd, GWLP_USERDATA) } as *mut c_void);
    if msg == WM_KEYDOWN {
        let vk = wparam.0 as u32;
        if vk == u32::from(VK_RETURN.0) {
            if !parent.is_invalid() {
                unsafe {
                    let _ = PostMessageW(Some(parent), WM_REGION_EDITOR_DONE, WPARAM(1), LPARAM(0));
                }
            }
            return LRESULT(0);
        }
        if vk == u32::from(VK_ESCAPE.0) {
            if !parent.is_invalid() {
                unsafe {
                    let _ = PostMessageW(Some(parent), WM_REGION_EDITOR_DONE, WPARAM(0), LPARAM(0));
                }
            }
            return LRESULT(0);
        }
    }
    let orig = if !parent.is_invalid() {
        with_state(parent, |st| st.region_edit_orig_proc).flatten()
    } else {
        None
    };
    if let Some(prev) = orig {
        unsafe { CallWindowProcW(Some(prev), hwnd, msg, wparam, lparam) }
    } else {
        unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
    }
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
        WM_SETTINGCHANGE => {
            with_state(hwnd, |st| {
                apply_dwm_window_theme(hwnd, resolve_settings_dark_mode(&st.config));
                if !st.webview_ready {
                    unsafe {
                        let _ = InvalidateRect(Some(hwnd), None, false);
                    }
                }
            });
            unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
        }
        WM_DPICHANGED => {
            let new_dpi = (wparam.0 & 0xFFFF) as f32;
            if lparam.0 != 0 {
                let suggested = unsafe { *(lparam.0 as *const RECT) };
                // Apply DPI to the render target first, then release the RefCell borrow BEFORE
                // calling SetWindowPos (which synchronously dispatches WM_SIZE on this thread).
                with_state(hwnd, |st| st.set_native_dpi(new_dpi));
                unsafe {
                    let _ = SetWindowPos(
                        hwnd,
                        None,
                        suggested.left,
                        suggested.top,
                        (suggested.right - suggested.left).max(1),
                        (suggested.bottom - suggested.top).max(1),
                        SWP_NOZORDER | SWP_NOACTIVATE,
                    );
                    let _ = InvalidateRect(Some(hwnd), None, false);
                }
            }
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
        WM_COMMAND => {
            let ctrl_id = wparam.0 & 0xFFFF;
            let notify_code = ((wparam.0 >> 16) & 0xFFFF) as u16;
            if ctrl_id == REGION_EDIT_CTRL_ID && notify_code == EN_KILLFOCUS_CODE {
                unsafe {
                    let _ = PostMessageW(Some(hwnd), WM_REGION_EDITOR_DONE, WPARAM(1), LPARAM(0));
                }
            }
            LRESULT(0)
        }
        WM_REGION_EDITOR_DONE => {
            let commit = wparam.0 != 0;
            with_state(hwnd, |st| st.close_region_editor(commit));
            LRESULT(0)
        }
        WM_KILLFOCUS => {
            with_state(hwnd, |st| {
                if !st.webview_ready && st.ui.recording_hotkey.is_some() {
                    st.cancel_recording_hotkey();
                    unsafe {
                        let _ = InvalidateRect(Some(hwnd), None, false);
                    }
                }
            });
            unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
        }
        WM_KEYDOWN | WM_SYSKEYDOWN => {
            let is_sys = msg == WM_SYSKEYDOWN;
            let handled = with_state(hwnd, |st| {
                if !st.webview_ready {
                    st.handle_native_keydown(wparam.0 as u32, lparam, is_sys)
                } else {
                    false
                }
            })
            .unwrap_or(false);
            if handled {
                LRESULT(0)
            } else {
                unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
            }
        }
        WM_CHAR | WM_SYSCHAR => {
            let swallow = with_state(hwnd, |st| {
                !st.webview_ready && (st.ui.recording_hotkey.is_some() || st.ui.suppress_syskeyup)
            })
            .unwrap_or(false);
            if swallow {
                LRESULT(0)
            } else {
                unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
            }
        }
        WM_KEYUP | WM_SYSKEYUP => {
            // Windows delivers PrintScreen (VK_SNAPSHOT) only via WM_KEYUP / WM_SYSKEYUP.
            let vk = wparam.0 as u32;
            let is_sys = msg == WM_SYSKEYUP;
            let handled = with_state(hwnd, |st| {
                if st.webview_ready {
                    return false;
                }
                if vk == u32::from(VK_SNAPSHOT.0) && st.ui.recording_hotkey.is_some() {
                    return st.handle_native_keydown(vk, lparam, is_sys);
                }
                if st.ui.recording_hotkey.is_some() {
                    if is_modifier_vk(vk) {
                        unsafe {
                            let _ = InvalidateRect(Some(hwnd), None, false);
                        }
                    }
                    return true;
                }
                if is_sys && st.ui.suppress_syskeyup {
                    if !key_down(VK_MENU.0) && !key_down(VK_LMENU.0) && !key_down(VK_RMENU.0) {
                        st.ui.suppress_syskeyup = false;
                    }
                    return true;
                }
                false
            })
            .unwrap_or(false);
            if handled {
                LRESULT(0)
            } else {
                unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
            }
        }
        WM_CLOSE => {
            with_state(hwnd, |st| st.close_region_editor(true));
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

unsafe fn com_query_interface_single(
    this: *mut c_void,
    iid: *const GUID,
    out: *mut *mut c_void,
    expected_iid: GUID,
    add_ref: unsafe extern "system" fn(*mut c_void) -> u32,
) -> HRESULT {
    if out.is_null() {
        return E_POINTER;
    }
    if iid.is_null() {
        unsafe { *out = std::ptr::null_mut() };
        return E_NOINTERFACE;
    }
    let requested = unsafe { *iid };
    if requested == IID_IUNKNOWN || requested == expected_iid {
        unsafe {
            *out = this;
            add_ref(this);
        }
        HRESULT(0)
    } else {
        unsafe { *out = std::ptr::null_mut() };
        E_NOINTERFACE
    }
}

unsafe fn com_query_interface(obj: *mut c_void, iid: &GUID) -> *mut c_void {
    if obj.is_null() {
        return std::ptr::null_mut();
    }
    let vtbl = unsafe { &**(obj as *const *const ComVtblHeader) };
    let mut out = std::ptr::null_mut();
    if unsafe { (vtbl.query_interface)(obj, iid, &mut out) }.is_ok() {
        out
    } else {
        std::ptr::null_mut()
    }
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

unsafe fn com_get_pwstr(obj: *mut c_void, vtbl_slot: usize) -> Option<String> {
    if obj.is_null() {
        return None;
    }
    let vtbl = unsafe { *(obj as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, *mut PWSTR) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(vtbl_slot)) };
    let mut pw = PWSTR::null();
    let hr = unsafe { func(obj, &mut pw) };
    if !pw.is_null() {
        let s = if hr.is_ok() {
            unsafe { pw.to_string().ok() }
        } else {
            None
        };
        unsafe { CoTaskMemFree(Some(pw.0.cast())) };
        s
    } else {
        None
    }
}

unsafe fn com_put_bool(obj: *mut c_void, vtbl_slot: usize, value: bool) {
    if obj.is_null() {
        return;
    }
    let vtbl = unsafe { *(obj as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, BOOL) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(vtbl_slot)) };
    let _ = unsafe { func(obj, BOOL::from(value)) };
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

unsafe fn wv2_controller_disable_external_drop(ctrl: *mut c_void) {
    let ctrl4 = unsafe { com_query_interface(ctrl, &IID_CONTROLLER4) };
    if !ctrl4.is_null() {
        // ICoreWebView2Controller4::put_AllowExternalDrop (vtable slot 37)
        unsafe {
            com_put_bool(ctrl4, 37, false);
            com_release(ctrl4);
        }
    }
}

unsafe fn wv2_get_settings(core: *mut c_void) -> *mut c_void {
    let vtbl = unsafe { *(core as *const *const *const c_void) };
    // ICoreWebView2::get_Settings (vtable slot 3)
    let func: unsafe extern "system" fn(*mut c_void, *mut *mut c_void) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(3)) };
    let mut settings = std::ptr::null_mut();
    if unsafe { func(core, &mut settings) }.is_ok() {
        settings
    } else {
        std::ptr::null_mut()
    }
}

unsafe fn wv2_settings_harden(core: *mut c_void) {
    let settings = unsafe { wv2_get_settings(core) };
    if !settings.is_null() {
        unsafe {
            // Keep IsScriptEnabled (slot 4) and IsWebMessageEnabled (slot 6) enabled for SETTINGS_HTML.
            // Disable unnecessary browser surfaces in ICoreWebView2Settings:
            // slot 8: put_AreDefaultScriptDialogsEnabled
            // slot 10: put_IsStatusBarEnabled
            // slot 12: put_AreDevToolsEnabled
            // slot 14: put_AreDefaultContextMenusEnabled
            // slot 20: put_IsBuiltInErrorPageEnabled
            com_put_bool(settings, 8, false);
            com_put_bool(settings, 10, false);
            com_put_bool(settings, 12, false);
            com_put_bool(settings, 14, false);
            com_put_bool(settings, 20, false);
            com_release(settings);
        }
    }
}

unsafe fn wv2_navigate_to_string(core: *mut c_void, html: &str) {
    let wide: Vec<u16> = html.encode_utf16().chain(std::iter::once(0)).collect();
    let vtbl = unsafe { *(core as *const *const *const c_void) };
    let func: unsafe extern "system" fn(*mut c_void, PCWSTR) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(6)) };
    let _ = unsafe { func(core, PCWSTR(wide.as_ptr())) };
}

unsafe fn wv2_add_navigation_starting(core: *mut c_void, handler: *mut c_void) {
    let vtbl = unsafe { *(core as *const *const *const c_void) };
    // ICoreWebView2::add_NavigationStarting (vtable slot 7)
    let func: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut i64) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(7)) };
    let mut token = 0i64;
    let _ = unsafe { func(core, handler, &mut token) };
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

unsafe fn wv2_add_new_window_requested(core: *mut c_void, handler: *mut c_void) {
    let vtbl = unsafe { *(core as *const *const *const c_void) };
    // ICoreWebView2::add_NewWindowRequested (vtable slot 44)
    let func: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut i64) -> HRESULT =
        unsafe { std::mem::transmute(*vtbl.add(44)) };
    let mut token = 0i64;
    let _ = unsafe { func(core, handler, &mut token) };
}

unsafe fn wv2_args_get_source(args: *mut c_void) -> Option<String> {
    // ICoreWebView2WebMessageReceivedEventArgs::get_Source (vtable slot 3)
    unsafe { com_get_pwstr(args, 3) }
}

unsafe fn wv2_args_try_get_string(args: *mut c_void) -> Option<String> {
    // ICoreWebView2WebMessageReceivedEventArgs::TryGetWebMessageAsString (vtable slot 5)
    unsafe { com_get_pwstr(args, 5) }
}

unsafe fn wv2_nav_args_get_uri(args: *mut c_void) -> Option<String> {
    // ICoreWebView2NavigationStartingEventArgs::get_Uri (vtable slot 3)
    unsafe { com_get_pwstr(args, 3) }
}

unsafe fn wv2_nav_args_put_cancel(args: *mut c_void, cancel: bool) {
    // ICoreWebView2NavigationStartingEventArgs::put_Cancel (vtable slot 8)
    unsafe { com_put_bool(args, 8, cancel) }
}

unsafe fn wv2_new_window_args_put_handled(args: *mut c_void, handled: bool) {
    // ICoreWebView2NewWindowRequestedEventArgs::put_Handled (vtable slot 6)
    unsafe { com_put_bool(args, 6, handled) }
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
    iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    unsafe { com_query_interface_single(this, iid, out, IID_ENV_COMPLETED_HANDLER, env_add_ref) }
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
    // Always release caller ref: WebView2 AddRefs ctrl_handler on async launch.
    unsafe { com_release(ctrl_handler) };
    if hr.is_err() {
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
    iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    unsafe { com_query_interface_single(this, iid, out, IID_CTRL_COMPLETED_HANDLER, ctrl_add_ref) }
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
        wv2_controller_disable_external_drop(controller);
        wv2_settings_harden(core);

        let nav_handler = NavStartingHandler::new_raw();
        wv2_add_navigation_starting(core, nav_handler);
        com_release(nav_handler);

        let new_win_handler = NewWindowRequestedHandler::new_raw();
        wv2_add_new_window_requested(core, new_win_handler);
        com_release(new_win_handler);

        let msg_handler = WebMsgHandler::new_raw(hwnd);
        wv2_add_web_message_received(core, msg_handler);
        com_release(msg_handler);

        let initial_html = with_state(hwnd, |st| render_settings_html(&st.app_version))
            .unwrap_or_else(|| render_settings_html(dland_core::version::APP_VERSION));
        wv2_navigate_to_string(core, &initial_html);
    }

    let stored = with_state(hwnd, |st| {
        st.webview_controller = controller;
        st.webview_core = core;
        st.webview_ready = true;
        st.webview_pending = false;
        st.native_d2d = None;
    });
    if stored.is_none() {
        // Window state is gone or torn down mid-init: close and release to prevent a leaked
        // WebView2 browser process.
        unsafe {
            wv2_controller_close(controller);
            com_release(core);
            com_release(controller);
        }
    }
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
    iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    unsafe { com_query_interface_single(this, iid, out, IID_WEB_MSG_HANDLER, msg_add_ref) }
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
    let Some(source) = (unsafe { wv2_args_get_source(args) }) else {
        return HRESULT(0);
    };
    if !is_allowed_settings_rpc_source(&source) {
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

#[repr(C)]
struct NavStartingHandler {
    vtbl: *const WebMsgVtbl,
    refs: AtomicU32,
}

impl NavStartingHandler {
    fn new_raw() -> *mut c_void {
        static VTBL: WebMsgVtbl = WebMsgVtbl {
            base: ComVtblHeader {
                query_interface: nav_qi,
                add_ref: nav_add_ref,
                release: nav_release,
            },
            invoke: nav_invoke,
        };
        Box::into_raw(Box::new(Self {
            vtbl: &VTBL,
            refs: AtomicU32::new(1),
        }))
        .cast()
    }
}

unsafe extern "system" fn nav_qi(
    this: *mut c_void,
    iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    unsafe { com_query_interface_single(this, iid, out, IID_NAV_STARTING_HANDLER, nav_add_ref) }
}

unsafe extern "system" fn nav_add_ref(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const NavStartingHandler) };
    me.refs.fetch_add(1, Ordering::Relaxed) + 1
}

unsafe extern "system" fn nav_release(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const NavStartingHandler) };
    let prev = me.refs.fetch_sub(1, Ordering::Release);
    if prev == 1 {
        std::sync::atomic::fence(Ordering::Acquire);
        unsafe { drop(Box::from_raw(this as *mut NavStartingHandler)) };
    }
    prev.saturating_sub(1)
}

unsafe extern "system" fn nav_invoke(
    _this: *mut c_void,
    _sender: *mut c_void,
    args: *mut c_void,
) -> HRESULT {
    if args.is_null() {
        return HRESULT(0);
    }
    let allowed = unsafe { wv2_nav_args_get_uri(args) }
        .is_some_and(|uri| is_allowed_settings_navigation_uri(&uri));
    if !allowed {
        unsafe { wv2_nav_args_put_cancel(args, true) };
    }
    HRESULT(0)
}

#[repr(C)]
struct NewWindowRequestedHandler {
    vtbl: *const WebMsgVtbl,
    refs: AtomicU32,
}

impl NewWindowRequestedHandler {
    fn new_raw() -> *mut c_void {
        static VTBL: WebMsgVtbl = WebMsgVtbl {
            base: ComVtblHeader {
                query_interface: new_win_qi,
                add_ref: new_win_add_ref,
                release: new_win_release,
            },
            invoke: new_win_invoke,
        };
        Box::into_raw(Box::new(Self {
            vtbl: &VTBL,
            refs: AtomicU32::new(1),
        }))
        .cast()
    }
}

unsafe extern "system" fn new_win_qi(
    this: *mut c_void,
    iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    unsafe { com_query_interface_single(this, iid, out, IID_NEW_WINDOW_HANDLER, new_win_add_ref) }
}

unsafe extern "system" fn new_win_add_ref(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const NewWindowRequestedHandler) };
    me.refs.fetch_add(1, Ordering::Relaxed) + 1
}

unsafe extern "system" fn new_win_release(this: *mut c_void) -> u32 {
    let me = unsafe { &*(this as *const NewWindowRequestedHandler) };
    let prev = me.refs.fetch_sub(1, Ordering::Release);
    if prev == 1 {
        std::sync::atomic::fence(Ordering::Acquire);
        unsafe { drop(Box::from_raw(this as *mut NewWindowRequestedHandler)) };
    }
    prev.saturating_sub(1)
}

unsafe extern "system" fn new_win_invoke(
    _this: *mut c_void,
    _sender: *mut c_void,
    args: *mut c_void,
) -> HRESULT {
    if !args.is_null() {
        unsafe { wv2_new_window_args_put_handled(args, true) };
    }
    HRESULT(0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicBool, AtomicI32};
    use windows::Win32::Foundation::E_FAIL;
    use windows::Win32::System::Com::CoTaskMemAlloc;

    const UNKNOWN_IID: GUID = GUID::from_u128(0x1111_2222_3333_4444_5555_6666_7777_8888);

    #[repr(C)]
    struct MockUnknownVtbl {
        base: ComVtblHeader,
        put_bool: unsafe extern "system" fn(*mut c_void, BOOL) -> HRESULT,
    }

    #[repr(C)]
    struct MockComObj {
        vtbl: *const MockUnknownVtbl,
        refs: AtomicU32,
        last_bool: AtomicI32,
    }

    unsafe extern "system" fn mock_qi(
        this: *mut c_void,
        iid: *const GUID,
        out: *mut *mut c_void,
    ) -> HRESULT {
        unsafe { com_query_interface_single(this, iid, out, IID_CONTROLLER4, mock_add_ref) }
    }

    unsafe extern "system" fn mock_add_ref(this: *mut c_void) -> u32 {
        let me = unsafe { &*(this as *const MockComObj) };
        me.refs.fetch_add(1, Ordering::Relaxed) + 1
    }

    unsafe extern "system" fn mock_release(this: *mut c_void) -> u32 {
        let me = unsafe { &*(this as *const MockComObj) };
        me.refs.fetch_sub(1, Ordering::AcqRel).saturating_sub(1)
    }

    unsafe extern "system" fn mock_put_bool(this: *mut c_void, value: BOOL) -> HRESULT {
        let me = unsafe { &*(this as *const MockComObj) };
        me.last_bool.store(value.0, Ordering::SeqCst);
        HRESULT(0)
    }

    static MOCK_UNKNOWN_VTBL: MockUnknownVtbl = MockUnknownVtbl {
        base: ComVtblHeader {
            query_interface: mock_qi,
            add_ref: mock_add_ref,
            release: mock_release,
        },
        put_bool: mock_put_bool,
    };

    unsafe fn assert_handler_com_lifecycle(raw: *mut c_void, expected_iid: GUID) {
        assert!(!raw.is_null());
        let vtbl = unsafe { &**(raw as *const *const ComVtblHeader) };

        // Initial refcount is 1: AddRef -> 2, Release -> 1.
        assert_eq!(unsafe { (vtbl.add_ref)(raw) }, 2);
        assert_eq!(unsafe { (vtbl.release)(raw) }, 1);

        // Null `out` pointer returns E_POINTER.
        assert_eq!(
            unsafe { (vtbl.query_interface)(raw, &expected_iid, std::ptr::null_mut()) },
            E_POINTER
        );

        // Null `iid` clears `*out` and returns E_NOINTERFACE.
        let mut out: *mut c_void = std::ptr::dangling_mut::<u8>().cast();
        assert_eq!(
            unsafe { (vtbl.query_interface)(raw, std::ptr::null(), &mut out) },
            E_NOINTERFACE
        );
        assert!(out.is_null());

        // Unknown IID clears `*out` and returns E_NOINTERFACE.
        out = std::ptr::dangling_mut::<u8>().cast();
        assert_eq!(
            unsafe { (vtbl.query_interface)(raw, &UNKNOWN_IID, &mut out) },
            E_NOINTERFACE
        );
        assert!(out.is_null());

        // IID_IUNKNOWN succeeds and increments refcount.
        assert_eq!(
            unsafe { (vtbl.query_interface)(raw, &IID_IUNKNOWN, &mut out) },
            HRESULT(0)
        );
        assert_eq!(out, raw);
        assert_eq!(unsafe { (vtbl.release)(out) }, 1);

        // Expected handler IID succeeds and increments refcount.
        out = std::ptr::null_mut();
        assert_eq!(
            unsafe { (vtbl.query_interface)(raw, &expected_iid, &mut out) },
            HRESULT(0)
        );
        assert_eq!(out, raw);
        assert_eq!(unsafe { (vtbl.release)(out) }, 1);

        // Final Release drops the handler cleanly.
        assert_eq!(unsafe { (vtbl.release)(raw) }, 0);
    }

    #[test]
    fn com_query_interface_single_validates_pointers_iids_and_refcount() {
        let mut obj = MockComObj {
            vtbl: &MOCK_UNKNOWN_VTBL,
            refs: AtomicU32::new(1),
            last_bool: AtomicI32::new(-1),
        };
        let this = (&mut obj as *mut MockComObj).cast::<c_void>();

        // Null `out` -> E_POINTER, refcount untouched.
        assert_eq!(
            unsafe {
                com_query_interface_single(
                    this,
                    &IID_CONTROLLER4,
                    std::ptr::null_mut(),
                    IID_CONTROLLER4,
                    mock_add_ref,
                )
            },
            E_POINTER
        );
        assert_eq!(obj.refs.load(Ordering::SeqCst), 1);

        // Null `iid` -> clears `*out`, returns E_NOINTERFACE, refcount untouched.
        let mut out: *mut c_void = std::ptr::dangling_mut::<u8>().cast();
        assert_eq!(
            unsafe {
                com_query_interface_single(
                    this,
                    std::ptr::null(),
                    &mut out,
                    IID_CONTROLLER4,
                    mock_add_ref,
                )
            },
            E_NOINTERFACE
        );
        assert!(out.is_null());
        assert_eq!(obj.refs.load(Ordering::SeqCst), 1);

        // Unknown IID -> clears `*out`, returns E_NOINTERFACE, refcount untouched.
        out = std::ptr::dangling_mut::<u8>().cast();
        assert_eq!(
            unsafe {
                com_query_interface_single(
                    this,
                    &UNKNOWN_IID,
                    &mut out,
                    IID_CONTROLLER4,
                    mock_add_ref,
                )
            },
            E_NOINTERFACE
        );
        assert!(out.is_null());
        assert_eq!(obj.refs.load(Ordering::SeqCst), 1);

        // IID_IUNKNOWN -> returns HRESULT(0), sets `*out = this`, increments refcount.
        assert_eq!(
            unsafe {
                com_query_interface_single(
                    this,
                    &IID_IUNKNOWN,
                    &mut out,
                    IID_CONTROLLER4,
                    mock_add_ref,
                )
            },
            HRESULT(0)
        );
        assert_eq!(out, this);
        assert_eq!(obj.refs.load(Ordering::SeqCst), 2);

        // Target IID -> returns HRESULT(0), sets `*out = this`, increments refcount.
        out = std::ptr::null_mut();
        assert_eq!(
            unsafe {
                com_query_interface_single(
                    this,
                    &IID_CONTROLLER4,
                    &mut out,
                    IID_CONTROLLER4,
                    mock_add_ref,
                )
            },
            HRESULT(0)
        );
        assert_eq!(out, this);
        assert_eq!(obj.refs.load(Ordering::SeqCst), 3);
    }

    #[test]
    fn all_webview2_handlers_implement_com_refcount_and_qi() {
        unsafe {
            assert_handler_com_lifecycle(
                EnvCompletedHandler::new_raw(HWND::default()),
                IID_ENV_COMPLETED_HANDLER,
            );
            assert_handler_com_lifecycle(
                CtrlCompletedHandler::new_raw(HWND::default()),
                IID_CTRL_COMPLETED_HANDLER,
            );
            assert_handler_com_lifecycle(
                WebMsgHandler::new_raw(HWND::default()),
                IID_WEB_MSG_HANDLER,
            );
            assert_handler_com_lifecycle(NavStartingHandler::new_raw(), IID_NAV_STARTING_HANDLER);
            assert_handler_com_lifecycle(
                NewWindowRequestedHandler::new_raw(),
                IID_NEW_WINDOW_HANDLER,
            );
        }
    }

    #[test]
    fn com_helpers_handle_null_and_mock_vtables() {
        // Null pointers are safe no-ops / return null.
        unsafe {
            assert!(com_query_interface(std::ptr::null_mut(), &IID_IUNKNOWN).is_null());
            com_add_ref(std::ptr::null_mut());
            com_release(std::ptr::null_mut());
            com_put_bool(std::ptr::null_mut(), 3, true);
        }

        let mut obj = MockComObj {
            vtbl: &MOCK_UNKNOWN_VTBL,
            refs: AtomicU32::new(1),
            last_bool: AtomicI32::new(-1),
        };
        let ptr = (&mut obj as *mut MockComObj).cast::<c_void>();

        unsafe {
            com_add_ref(ptr);
            assert_eq!(obj.refs.load(Ordering::SeqCst), 2);

            let qi_ok = com_query_interface(ptr, &IID_CONTROLLER4);
            assert_eq!(qi_ok, ptr);
            assert_eq!(obj.refs.load(Ordering::SeqCst), 3);

            let qi_miss = com_query_interface(ptr, &UNKNOWN_IID);
            assert!(qi_miss.is_null());
            assert_eq!(obj.refs.load(Ordering::SeqCst), 3);

            com_put_bool(ptr, 3, true);
            assert_eq!(obj.last_bool.load(Ordering::SeqCst), 1);
            com_put_bool(ptr, 3, false);
            assert_eq!(obj.last_bool.load(Ordering::SeqCst), 0);

            com_release(qi_ok);
            com_release(ptr);
            com_release(ptr);
            assert_eq!(obj.refs.load(Ordering::SeqCst), 0);
        }
    }

    unsafe fn alloc_co_task_pwstr(text: &str) -> PWSTR {
        let wide: Vec<u16> = text.encode_utf16().chain(std::iter::once(0)).collect();
        let bytes = wide.len() * std::mem::size_of::<u16>();
        let mem = unsafe { CoTaskMemAlloc(bytes) }.cast::<u16>();
        assert!(!mem.is_null(), "CoTaskMemAlloc returned null");
        unsafe { std::ptr::copy_nonoverlapping(wide.as_ptr(), mem, wide.len()) };
        PWSTR(mem)
    }

    unsafe extern "system" fn noop_qi(
        _this: *mut c_void,
        _iid: *const GUID,
        out: *mut *mut c_void,
    ) -> HRESULT {
        if !out.is_null() {
            unsafe { *out = std::ptr::null_mut() };
        }
        E_NOINTERFACE
    }

    unsafe extern "system" fn noop_ref(_this: *mut c_void) -> u32 {
        1
    }

    #[repr(C)]
    struct MockNavArgsVtbl {
        base: ComVtblHeader,
        get_uri: unsafe extern "system" fn(*mut c_void, *mut PWSTR) -> HRESULT,
        _reserved: [usize; 4],
        put_cancel: unsafe extern "system" fn(*mut c_void, BOOL) -> HRESULT,
    }

    #[repr(C)]
    struct MockNavArgs {
        vtbl: *const MockNavArgsVtbl,
        uri: Option<&'static str>,
        cancel_called: AtomicBool,
        cancel_value: AtomicBool,
    }

    unsafe extern "system" fn mock_nav_get_uri(this: *mut c_void, out: *mut PWSTR) -> HRESULT {
        let me = unsafe { &*(this as *const MockNavArgs) };
        match me.uri {
            Some(uri) => {
                unsafe { *out = alloc_co_task_pwstr(uri) };
                HRESULT(0)
            }
            None => {
                unsafe { *out = PWSTR::null() };
                E_FAIL
            }
        }
    }

    unsafe extern "system" fn mock_nav_put_cancel(this: *mut c_void, cancel: BOOL) -> HRESULT {
        let me = unsafe { &*(this as *const MockNavArgs) };
        me.cancel_called.store(true, Ordering::SeqCst);
        me.cancel_value.store(cancel.as_bool(), Ordering::SeqCst);
        HRESULT(0)
    }

    static MOCK_NAV_ARGS_VTBL: MockNavArgsVtbl = MockNavArgsVtbl {
        base: ComVtblHeader {
            query_interface: noop_qi,
            add_ref: noop_ref,
            release: noop_ref,
        },
        get_uri: mock_nav_get_uri,
        _reserved: [0; 4],
        put_cancel: mock_nav_put_cancel,
    };

    #[test]
    fn nav_invoke_allows_about_blank_and_cancels_external_or_failed_uris() {
        // Null args is handled safely.
        assert_eq!(
            unsafe {
                nav_invoke(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                )
            },
            HRESULT(0)
        );

        // `about:blank` (case-insensitive) is allowed and does not cancel navigation.
        for allowed in ["about:blank", "ABOUT:BLANK"] {
            let mut args = MockNavArgs {
                vtbl: &MOCK_NAV_ARGS_VTBL,
                uri: Some(allowed),
                cancel_called: AtomicBool::new(false),
                cancel_value: AtomicBool::new(false),
            };
            let hr = unsafe {
                nav_invoke(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    (&mut args as *mut MockNavArgs).cast(),
                )
            };
            assert_eq!(hr, HRESULT(0));
            assert!(!args.cancel_called.load(Ordering::SeqCst));
        }

        // External URI is canceled (`put_Cancel(true)`).
        let mut external_args = MockNavArgs {
            vtbl: &MOCK_NAV_ARGS_VTBL,
            uri: Some("https://example.com"),
            cancel_called: AtomicBool::new(false),
            cancel_value: AtomicBool::new(false),
        };
        let hr = unsafe {
            nav_invoke(
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                (&mut external_args as *mut MockNavArgs).cast(),
            )
        };
        assert_eq!(hr, HRESULT(0));
        assert!(external_args.cancel_called.load(Ordering::SeqCst));
        assert!(external_args.cancel_value.load(Ordering::SeqCst));

        // Failed `get_Uri` also cancels navigation defensively.
        let mut failed_args = MockNavArgs {
            vtbl: &MOCK_NAV_ARGS_VTBL,
            uri: None,
            cancel_called: AtomicBool::new(false),
            cancel_value: AtomicBool::new(false),
        };
        let hr_fail = unsafe {
            nav_invoke(
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                (&mut failed_args as *mut MockNavArgs).cast(),
            )
        };
        assert_eq!(hr_fail, HRESULT(0));
        assert!(failed_args.cancel_called.load(Ordering::SeqCst));
        assert!(failed_args.cancel_value.load(Ordering::SeqCst));
    }

    #[repr(C)]
    struct MockNewWinArgsVtbl {
        base: ComVtblHeader,
        _reserved: [usize; 3],
        put_handled: unsafe extern "system" fn(*mut c_void, BOOL) -> HRESULT,
    }

    #[repr(C)]
    struct MockNewWinArgs {
        vtbl: *const MockNewWinArgsVtbl,
        handled_called: AtomicBool,
        handled_value: AtomicBool,
    }

    unsafe extern "system" fn mock_new_win_put_handled(
        this: *mut c_void,
        handled: BOOL,
    ) -> HRESULT {
        let me = unsafe { &*(this as *const MockNewWinArgs) };
        me.handled_called.store(true, Ordering::SeqCst);
        me.handled_value.store(handled.as_bool(), Ordering::SeqCst);
        HRESULT(0)
    }

    static MOCK_NEW_WIN_ARGS_VTBL: MockNewWinArgsVtbl = MockNewWinArgsVtbl {
        base: ComVtblHeader {
            query_interface: noop_qi,
            add_ref: noop_ref,
            release: noop_ref,
        },
        _reserved: [0; 3],
        put_handled: mock_new_win_put_handled,
    };

    #[test]
    fn new_win_invoke_marks_request_handled() {
        assert_eq!(
            unsafe {
                new_win_invoke(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                )
            },
            HRESULT(0)
        );

        let mut args = MockNewWinArgs {
            vtbl: &MOCK_NEW_WIN_ARGS_VTBL,
            handled_called: AtomicBool::new(false),
            handled_value: AtomicBool::new(false),
        };
        let hr = unsafe {
            new_win_invoke(
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                (&mut args as *mut MockNewWinArgs).cast(),
            )
        };
        assert_eq!(hr, HRESULT(0));
        assert!(args.handled_called.load(Ordering::SeqCst));
        assert!(args.handled_value.load(Ordering::SeqCst));
    }
}
