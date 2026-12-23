//! System tray icon (`Shell_NotifyIconW`) and bilingual context menu.

use dland_core::config::{AppConfig, SurfaceThemeMode, UiLanguage};
use dland_core::i18n::pick;
use windows::Win32::Foundation::{HWND, LPARAM, POINT, WPARAM};
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::Shell::{
    NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NOTIFYICONDATAW, Shell_NotifyIconW,
};
use windows::Win32::UI::WindowsAndMessaging::{
    AppendMenuW, CreatePopupMenu, DestroyMenu, GetCursorPos, IDI_APPLICATION, LoadIconW,
    MF_CHECKED, MF_SEPARATOR, MF_STRING, PostMessageW, SetForegroundWindow, TPM_BOTTOMALIGN,
    TPM_RIGHTBUTTON, TrackPopupMenuEx, WM_APP, WM_NULL,
};
use windows::core::PCWSTR;

use crate::{Win32Error, to_wide_null};

pub const WM_TRAYICON: u32 = WM_APP + 101;
const TRAY_UID: u32 = 1;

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
        let icon =
            unsafe { LoadIconW(Some(hinst.into()), PCWSTR(core::ptr::without_provenance(1))) }
                .or_else(|_| unsafe { LoadIconW(None, IDI_APPLICATION) })
                .map_err(|e| Win32Error::Api(format!("LoadIconW: {e}")))?;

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
        let copy_len = tip_wide.len().min(nid.szTip.len());
        nid.szTip[..copy_len].copy_from_slice(&tip_wide[..copy_len]);

        if !unsafe { Shell_NotifyIconW(NIM_ADD, &nid).as_bool() } {
            return Err(Win32Error::Api("Shell_NotifyIconW(NIM_ADD) failed".into()));
        }
        Ok(Self { nid })
    }

    pub fn show_context_menu(
        &self,
        hwnd: HWND,
        config: &AppConfig,
        is_hidden: bool,
        autostart_enabled: bool,
    ) {
        let Ok(menu) = (unsafe { CreatePopupMenu() }) else {
            return;
        };
        let lang = config.language;

        append_item(
            menu,
            TrayCommand::Screenshot,
            pick(lang, "Screenshot", "截图"),
            false,
        );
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

        let mut pt = POINT::default();
        let _ = unsafe { GetCursorPos(&mut pt) };
        let _ = unsafe { SetForegroundWindow(hwnd) };
        let _ = unsafe {
            TrackPopupMenuEx(
                menu,
                (TPM_RIGHTBUTTON | TPM_BOTTOMALIGN).0,
                pt.x,
                pt.y,
                hwnd,
                None,
            )
        };
        let _ = unsafe { PostMessageW(Some(hwnd), WM_NULL, WPARAM(0), LPARAM(0)) };
        let _ = unsafe { DestroyMenu(menu) };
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
    let flags = if checked {
        MF_STRING | MF_CHECKED
    } else {
        MF_STRING
    };
    let wide = to_wide_null(label);
    let _ = unsafe { AppendMenuW(menu, flags, cmd as usize, PCWSTR(wide.as_ptr())) };
}

fn append_sep(menu: windows::Win32::UI::WindowsAndMessaging::HMENU) {
    let _ = unsafe { AppendMenuW(menu, MF_SEPARATOR, 0, None) };
}
