//! System tray icon (`Shell_NotifyIconW`) and bilingual context menu.

use dland_core::config::{AppConfig, SurfaceThemeMode, UiLanguage};
use dland_core::i18n::pick;
use windows::Win32::Foundation::{HINSTANCE, HWND, LPARAM, POINT, WPARAM};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::Shell::{
    NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NOTIFYICONDATAW, Shell_NotifyIconW,
};
use windows::Win32::UI::WindowsAndMessaging::{
    AppendMenuW, CreatePopupMenu, CreateWindowExW, DestroyMenu, DestroyWindow, GetCursorPos,
    GetSystemMetrics, HICON, IDI_APPLICATION, IMAGE_ICON, LR_DEFAULTCOLOR, LR_SHARED, LoadIconW,
    LoadImageW, MF_CHECKED, MF_GRAYED, MF_SEPARATOR, MF_STRING, PostMessageW,
    RegisterWindowMessageW, SM_CXICON, SM_CXSMICON, SM_CYICON, SM_CYSMICON, SetForegroundWindow,
    TPM_BOTTOMALIGN, TPM_RETURNCMD, TPM_RIGHTBUTTON, TrackPopupMenuEx, WM_APP, WM_NULL,
    WS_EX_TOOLWINDOW, WS_POPUP, WS_VISIBLE,
};
use windows::core::{PCWSTR, w};

use crate::{Win32Error, to_wide_null};

pub const WM_TRAYICON: u32 = WM_APP + 101;
const TRAY_UID: u32 = 1;

/// Loads the embedded DLAND icon (resource ID `1`) at the exact system small (`16/24px`) or
/// large (`32/48px`) metric using `LR_SHARED` so no `DestroyIcon` cleanup is required.
pub fn load_app_icon(hinst: HINSTANCE, small: bool) -> Option<HICON> {
    let (cx, cy) = unsafe {
        if small {
            (GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON))
        } else {
            (GetSystemMetrics(SM_CXICON), GetSystemMetrics(SM_CYICON))
        }
    };
    unsafe {
        LoadImageW(
            Some(hinst),
            PCWSTR(core::ptr::without_provenance(1)),
            IMAGE_ICON,
            cx,
            cy,
            LR_DEFAULTCOLOR | LR_SHARED,
        )
    }
    .ok()
    .map(|h| HICON(h.0))
}

/// Returns the dynamic `TaskbarCreated` message ID sent when `explorer.exe` restarts.
pub fn taskbar_created_message_id() -> u32 {
    unsafe { RegisterWindowMessageW(w!("TaskbarCreated")) }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TrayCommand {
    Screenshot = 1001,
    ToggleDotMode = 1002,
    ToggleHoverExpand = 1003,
    ThemeAuto = 1004,
    ThemeDark = 1005,
    ThemeLight = 1006,
    ToggleLanguage = 1007,
    ToggleHideIsland = 1008,
    OpenSettings = 1009,
    ToggleAutoStart = 1010,
    Exit = 1011,
    VerifyHotkey = 1012,
    ScreenshotDelayed = 1013,
    ScreenshotRepeatLast = 1014,
    ScreenshotPinClipboard = 1015,
    CloseAllPins = 1016,
}

impl TrayCommand {
    pub fn from_id(id: u16) -> Option<Self> {
        match id {
            1001 => Some(Self::Screenshot),
            1002 => Some(Self::ToggleDotMode),
            1003 => Some(Self::ToggleHoverExpand),
            1004 => Some(Self::ThemeAuto),
            1005 => Some(Self::ThemeDark),
            1006 => Some(Self::ThemeLight),
            1007 => Some(Self::ToggleLanguage),
            1008 => Some(Self::ToggleHideIsland),
            1009 => Some(Self::OpenSettings),
            1010 => Some(Self::ToggleAutoStart),
            1011 => Some(Self::Exit),
            1012 => Some(Self::VerifyHotkey),
            1013 => Some(Self::ScreenshotDelayed),
            1014 => Some(Self::ScreenshotRepeatLast),
            1015 => Some(Self::ScreenshotPinClipboard),
            1016 => Some(Self::CloseAllPins),
            _ => None,
        }
    }
}

pub struct TrayIconHost {
    nid: NOTIFYICONDATAW,
}

impl TrayIconHost {
    pub fn new(hwnd: HWND, tooltip: &str) -> Result<Self, Win32Error> {
        let hinst = unsafe { GetModuleHandleW(None) }
            .map_err(|e| Win32Error::Api(format!("GetModuleHandleW: {e}")))?;
        let icon = load_app_icon(hinst.into(), true)
            .or_else(|| unsafe { LoadIconW(None, IDI_APPLICATION) }.ok())
            .ok_or_else(|| Win32Error::Api("LoadImageW/LoadIconW failed".into()))?;

        let mut nid = NOTIFYICONDATAW {
            cbSize: std::mem::size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: hwnd,
            uID: TRAY_UID,
            uFlags: NIF_ICON | NIF_MESSAGE | NIF_TIP,
            uCallbackMessage: WM_TRAYICON,
            hIcon: icon,
            ..Default::default()
        };
        let tip_wide = to_wide_null(tooltip);
        let max_copy = nid.szTip.len().saturating_sub(1);
        let copy_len = tip_wide.len().min(max_copy);
        nid.szTip[..copy_len].copy_from_slice(&tip_wide[..copy_len]);
        nid.szTip[nid.szTip.len() - 1] = 0;

        if !unsafe { Shell_NotifyIconW(NIM_ADD, &nid).as_bool() } {
            return Err(Win32Error::Api("Shell_NotifyIconW(NIM_ADD) failed".into()));
        }
        Ok(Self { nid })
    }

    /// Re-registers the tray icon after `explorer.exe` restarts (`TaskbarCreated`).
    pub fn re_add(&self) -> bool {
        unsafe { Shell_NotifyIconW(NIM_ADD, &self.nid).as_bool() }
    }
}

/// Shows the bilingual tray context menu on a temporary visible host window using
/// `TPM_RETURNCMD` so dismissal works even while the main island is hidden and
/// no re-entrant `WM_COMMAND` hits `IslandHost`'s `RefCell`.
pub fn show_context_menu(
    config: &AppConfig,
    is_hidden: bool,
    autostart_enabled: bool,
    pin_count: usize,
) -> Option<TrayCommand> {
    let menu = unsafe { CreatePopupMenu() }.ok()?;
    let lang = config.language;
    let shot_on = config.screenshot.enabled;

    append_item_state(
        menu,
        TrayCommand::Screenshot,
        pick(lang, "Screenshot", "截图"),
        false,
        shot_on,
    );
    let delay_s = config.screenshot.delayed_seconds.clamp(1, 15);
    let delay_label = match lang {
        UiLanguage::Zh => format!("延时截图 ({delay_s}s)"),
        UiLanguage::En => format!("Delayed Screenshot ({delay_s}s)"),
    };
    append_item_state(
        menu,
        TrayCommand::ScreenshotDelayed,
        &delay_label,
        false,
        shot_on,
    );
    append_item_state(
        menu,
        TrayCommand::ScreenshotRepeatLast,
        pick(lang, "Repeat Last Region", "重复上次截图区域"),
        false,
        shot_on && config.screenshot.last_region.is_some(),
    );
    append_item_state(
        menu,
        TrayCommand::ScreenshotPinClipboard,
        pick(lang, "Pin Clipboard Image", "剪贴板贴图"),
        false,
        shot_on,
    );
    if pin_count > 0 {
        let close_pins_label = match lang {
            UiLanguage::Zh => format!("关闭全部贴图 ({pin_count})"),
            UiLanguage::En => format!("Close All Pins ({pin_count})"),
        };
        append_item_state(
            menu,
            TrayCommand::CloseAllPins,
            &close_pins_label,
            false,
            true,
        );
    }
    append_sep(menu);
    append_item(
        menu,
        TrayCommand::ToggleDotMode,
        pick(lang, "Dot Mode", "灵动点模式"),
        config.dot_mode,
    );
    append_item(
        menu,
        TrayCommand::ToggleHoverExpand,
        pick(lang, "Hover Auto-Expand", "悬停自动展开"),
        config.hover_auto_expand,
    );
    append_item(
        menu,
        TrayCommand::ToggleHideIsland,
        pick(lang, "Hide Island", "隐藏灵动岛"),
        is_hidden,
    );
    append_sep(menu);
    append_item(
        menu,
        TrayCommand::ThemeAuto,
        pick(lang, "Surface: Auto", "外观：自适应"),
        config.surface_theme == SurfaceThemeMode::Auto,
    );
    append_item(
        menu,
        TrayCommand::ThemeDark,
        pick(lang, "Surface: Dark", "外观：深色"),
        config.surface_theme == SurfaceThemeMode::Dark,
    );
    append_item(
        menu,
        TrayCommand::ThemeLight,
        pick(lang, "Surface: Light", "外观：浅色"),
        config.surface_theme == SurfaceThemeMode::Light,
    );
    append_sep(menu);
    let lang_label = if lang == UiLanguage::Zh {
        "Switch to English"
    } else {
        "切换为简体中文"
    };
    append_item(menu, TrayCommand::ToggleLanguage, lang_label, false);
    append_item(
        menu,
        TrayCommand::ToggleAutoStart,
        pick(lang, "Launch at Startup", "开机自启动"),
        autostart_enabled,
    );
    let (_, verify_binding) = dland_core::hotkey::select_verifiable_hotkey(config);
    let verify_label = match lang {
        UiLanguage::Zh => format!("验证快捷键 6s ({})", verify_binding.label),
        UiLanguage::En => format!("Verify Hotkey 6s ({})", verify_binding.label),
    };
    append_item(menu, TrayCommand::VerifyHotkey, &verify_label, false);
    append_item(
        menu,
        TrayCommand::OpenSettings,
        pick(lang, "Settings...", "设置..."),
        false,
    );
    append_sep(menu);
    append_item(
        menu,
        TrayCommand::Exit,
        pick(lang, "Exit DLAND", "退出 DLAND"),
        false,
    );

    let host_hwnd = unsafe {
        CreateWindowExW(
            WS_EX_TOOLWINDOW,
            w!("STATIC"),
            w!(""),
            WS_POPUP | WS_VISIBLE,
            -32_000,
            -32_000,
            0,
            0,
            None,
            None,
            None,
            None,
        )
    }
    .ok();

    let mut pt = POINT::default();
    let _ = unsafe { GetCursorPos(&mut pt) };
    let selected = if let Some(hwnd) = host_hwnd {
        let _ = unsafe { SetForegroundWindow(hwnd) };
        let cmd = unsafe {
            TrackPopupMenuEx(
                menu,
                (TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN).0,
                pt.x,
                pt.y,
                hwnd,
                None,
            )
        };
        let _ = unsafe { PostMessageW(Some(hwnd), WM_NULL, WPARAM(0), LPARAM(0)) };
        let _ = unsafe { DestroyWindow(hwnd) };
        cmd.0 as u16
    } else {
        0
    };

    let _ = unsafe { DestroyMenu(menu) };
    if selected == 0 {
        None
    } else {
        TrayCommand::from_id(selected)
    }
}

impl Drop for TrayIconHost {
    fn drop(&mut self) {
        let _ = unsafe { Shell_NotifyIconW(NIM_DELETE, &self.nid) };
    }
}

fn append_item(
    menu: windows::Win32::UI::WindowsAndMessaging::HMENU,
    cmd: TrayCommand,
    label: &str,
    checked: bool,
) {
    append_item_state(menu, cmd, label, checked, true);
}

fn append_item_state(
    menu: windows::Win32::UI::WindowsAndMessaging::HMENU,
    cmd: TrayCommand,
    label: &str,
    checked: bool,
    enabled: bool,
) {
    let mut flags = MF_STRING;
    if checked {
        flags |= MF_CHECKED;
    }
    if !enabled {
        flags |= MF_GRAYED;
    }
    let wide = to_wide_null(label);
    let _ = unsafe { AppendMenuW(menu, flags, cmd as usize, PCWSTR(wide.as_ptr())) };
}

fn append_sep(menu: windows::Win32::UI::WindowsAndMessaging::HMENU) {
    let _ = unsafe { AppendMenuW(menu, MF_SEPARATOR, 0, None) };
}
