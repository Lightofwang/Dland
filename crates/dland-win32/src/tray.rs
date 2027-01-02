//! System tray icon (`Shell_NotifyIconW`) and bilingual context menu.

use dland_core::config::AppConfig;
#[cfg(windows)]
use dland_core::config::UiLanguage;
use dland_core::hotkey::HotkeyKind;
#[cfg(windows)]
use dland_core::i18n::pick;
#[cfg(windows)]
use windows::Win32::Foundation::{HINSTANCE, HWND, LPARAM, POINT, WPARAM};
#[cfg(windows)]
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
#[cfg(windows)]
use windows::Win32::UI::Shell::{
    NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NOTIFYICONDATAW, Shell_NotifyIconW,
};
#[cfg(windows)]
use windows::Win32::UI::WindowsAndMessaging::{
    AppendMenuW, CreatePopupMenu, CreateWindowExW, DestroyMenu, DestroyWindow, GetCursorPos,
    GetSystemMetrics, HICON, IDI_APPLICATION, IMAGE_ICON, LR_DEFAULTCOLOR, LR_SHARED, LoadIconW,
    LoadImageW, MF_CHECKED, MF_GRAYED, MF_POPUP, MF_SEPARATOR, MF_STRING, PostMessageW,
    RegisterWindowMessageW, SM_CXICON, SM_CXSMICON, SM_CYICON, SM_CYSMICON, SetForegroundWindow,
    TPM_BOTTOMALIGN, TPM_RETURNCMD, TPM_RIGHTBUTTON, TrackPopupMenuEx, WM_APP, WM_NULL,
    WS_EX_TOOLWINDOW, WS_POPUP, WS_VISIBLE,
};
#[cfg(windows)]
use windows::core::{PCWSTR, w};

#[cfg(windows)]
use crate::{Win32Error, to_wide_null};

#[cfg(windows)]
pub const WM_TRAYICON: u32 = WM_APP + 101;
#[cfg(windows)]
const TRAY_UID: u32 = 1;

/// Loads the embedded DLAND icon (resource ID `1`) at the exact system small (`16/24px`) or
/// large (`32/48px`) metric using `LR_SHARED` so no `DestroyIcon` cleanup is required.
#[cfg(windows)]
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
#[cfg(windows)]
pub fn taskbar_created_message_id() -> u32 {
    unsafe { RegisterWindowMessageW(w!("TaskbarCreated")) }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TrayCommand {
    Screenshot = 1001,
    ToggleHideIsland = 1008,
    OpenSettings = 1009,
    Exit = 1011,
    ScreenshotDelayed = 1013,
    ScreenshotRepeatLast = 1014,
    ScreenshotPinClipboard = 1015,
    CloseAllPins = 1016,
    ToggleDnd = 1017,
    CheckForUpdates = 1018,
    ScreenshotFullScreen = 1019,
    ScreenshotActiveWindow = 1020,
}

impl TrayCommand {
    pub fn from_id(id: u16) -> Option<Self> {
        match id {
            1001 => Some(Self::Screenshot),
            1008 => Some(Self::ToggleHideIsland),
            1009 => Some(Self::OpenSettings),
            1011 => Some(Self::Exit),
            1013 => Some(Self::ScreenshotDelayed),
            1014 => Some(Self::ScreenshotRepeatLast),
            1015 => Some(Self::ScreenshotPinClipboard),
            1016 => Some(Self::CloseAllPins),
            1017 => Some(Self::ToggleDnd),
            1018 => Some(Self::CheckForUpdates),
            1019 => Some(Self::ScreenshotFullScreen),
            1020 => Some(Self::ScreenshotActiveWindow),
            _ => None,
        }
    }
}

#[cfg(windows)]
pub struct TrayIconHost {
    nid: NOTIFYICONDATAW,
}

#[cfg(windows)]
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

pub fn with_hotkey_hint(label: &str, config: &AppConfig, kind: HotkeyKind) -> String {
    match config.get_hotkey(kind) {
        Some(hk) if !hk.trim().is_empty() => format!("{label}\t{hk}"),
        _ => label.to_string(),
    }
}

/// Shows the streamlined bilingual tray context menu on a temporary visible host window using
/// `TPM_RETURNCMD` so dismissal works even while the main island is hidden and
/// no re-entrant `WM_COMMAND` hits `IslandHost`'s `RefCell`.
#[cfg(windows)]
pub fn show_context_menu(
    config: &AppConfig,
    is_hidden: bool,
    is_dnd: bool,
    pin_count: usize,
) -> Option<TrayCommand> {
    let menu = unsafe { CreatePopupMenu() }.ok()?;
    let lang = config.language;
    let shot_on = config.screenshot.enabled;

    let shot_label = with_hotkey_hint(
        pick(lang, "Area Screenshot", "区域截图"),
        config,
        HotkeyKind::Screenshot,
    );
    append_item_state(menu, TrayCommand::Screenshot, &shot_label, false, shot_on);

    // Secondary screenshot modes live inside a clean submenu to keep the top-level tray uncluttered.
    if let Ok(more_shots) = unsafe { CreatePopupMenu() } {
        let fullscreen_label = with_hotkey_hint(
            pick(lang, "Full Screen Screenshot", "全屏截图"),
            config,
            HotkeyKind::ScreenshotFullScreen,
        );
        append_item_state(
            more_shots,
            TrayCommand::ScreenshotFullScreen,
            &fullscreen_label,
            false,
            shot_on,
        );

        let active_window_label = with_hotkey_hint(
            pick(lang, "Active Window Screenshot", "活动窗口截图"),
            config,
            HotkeyKind::ScreenshotActiveWindow,
        );
        append_item_state(
            more_shots,
            TrayCommand::ScreenshotActiveWindow,
            &active_window_label,
            false,
            shot_on,
        );

        let delay_s = config.screenshot.delayed_seconds.clamp(1, 30);
        let delay_base = match lang {
            UiLanguage::Zh => format!("延时截图 ({delay_s}s)"),
            UiLanguage::En => format!("Delayed Screenshot ({delay_s}s)"),
        };
        let delay_label = with_hotkey_hint(&delay_base, config, HotkeyKind::ScreenshotDelayed);
        append_item_state(
            more_shots,
            TrayCommand::ScreenshotDelayed,
            &delay_label,
            false,
            shot_on,
        );

        let repeat_label = with_hotkey_hint(
            pick(lang, "Repeat Last Region", "重复上次区域"),
            config,
            HotkeyKind::ScreenshotRepeatLast,
        );
        append_item_state(
            more_shots,
            TrayCommand::ScreenshotRepeatLast,
            &repeat_label,
            false,
            shot_on && config.screenshot.last_region.is_some(),
        );

        let pin_label = with_hotkey_hint(
            pick(lang, "Pin Clipboard Image", "剪贴板贴图"),
            config,
            HotkeyKind::ScreenshotPinClipboard,
        );
        append_item_state(
            more_shots,
            TrayCommand::ScreenshotPinClipboard,
            &pin_label,
            false,
            shot_on,
        );

        let sub_title = to_wide_null(pick(lang, "More Capture", "更多截图"));
        if unsafe {
            AppendMenuW(
                menu,
                MF_POPUP,
                more_shots.0 as usize,
                PCWSTR(sub_title.as_ptr()),
            )
        }
        .is_err()
        {
            let _ = unsafe { DestroyMenu(more_shots) };
        }
    }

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
    let visibility_label = if is_hidden {
        pick(lang, "Show Island", "显示灵动岛")
    } else {
        pick(lang, "Hide Island", "隐藏灵动岛")
    };
    let visibility_with_hk = with_hotkey_hint(visibility_label, config, HotkeyKind::Hide);
    append_item(
        menu,
        TrayCommand::ToggleHideIsland,
        &visibility_with_hk,
        false,
    );

    let dnd_label = with_hotkey_hint(
        pick(lang, "Do Not Disturb", "勿扰模式"),
        config,
        HotkeyKind::ToggleDnd,
    );
    append_item(menu, TrayCommand::ToggleDnd, &dnd_label, is_dnd);

    append_sep(menu);
    let settings_label = with_hotkey_hint(
        pick(lang, "Settings...", "设置中心..."),
        config,
        HotkeyKind::Settings,
    );
    append_item(menu, TrayCommand::OpenSettings, &settings_label, false);
    append_item(
        menu,
        TrayCommand::CheckForUpdates,
        pick(lang, "Check for Updates", "检查更新"),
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

#[cfg(windows)]
impl Drop for TrayIconHost {
    fn drop(&mut self) {
        let _ = unsafe { Shell_NotifyIconW(NIM_DELETE, &self.nid) };
    }
}

#[cfg(windows)]
fn append_item(
    menu: windows::Win32::UI::WindowsAndMessaging::HMENU,
    cmd: TrayCommand,
    label: &str,
    checked: bool,
) {
    append_item_state(menu, cmd, label, checked, true);
}

#[cfg(windows)]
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

#[cfg(windows)]
fn append_sep(menu: windows::Win32::UI::WindowsAndMessaging::HMENU) {
    let _ = unsafe { AppendMenuW(menu, MF_SEPARATOR, 0, None) };
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tray_command_from_id_decodes_all_known_variants() {
        let cases = [
            (1001, TrayCommand::Screenshot),
            (1008, TrayCommand::ToggleHideIsland),
            (1009, TrayCommand::OpenSettings),
            (1011, TrayCommand::Exit),
            (1013, TrayCommand::ScreenshotDelayed),
            (1014, TrayCommand::ScreenshotRepeatLast),
            (1015, TrayCommand::ScreenshotPinClipboard),
            (1016, TrayCommand::CloseAllPins),
            (1017, TrayCommand::ToggleDnd),
            (1018, TrayCommand::CheckForUpdates),
            (1019, TrayCommand::ScreenshotFullScreen),
            (1020, TrayCommand::ScreenshotActiveWindow),
        ];
        for (id, expected) in cases {
            assert_eq!(expected as u16, id);
            assert_eq!(TrayCommand::from_id(id), Some(expected));
        }
    }

    #[test]
    fn tray_command_from_id_rejects_unknown_and_gap_ids() {
        for invalid in [0, 1000, 1002, 1007, 1010, 1012, 1021, u16::MAX] {
            assert_eq!(TrayCommand::from_id(invalid), None);
        }
    }

    #[test]
    fn with_hotkey_hint_appends_configured_binding_or_returns_plain_label() {
        let mut config = AppConfig::default();
        config.set_hotkey(HotkeyKind::Screenshot, Some("Ctrl+Alt+A".to_string()));
        assert_eq!(
            with_hotkey_hint("Area Screenshot", &config, HotkeyKind::Screenshot),
            "Area Screenshot\tCtrl+Alt+A"
        );

        config.set_hotkey(HotkeyKind::Screenshot, Some("   ".to_string()));
        assert_eq!(
            with_hotkey_hint("Area Screenshot", &config, HotkeyKind::Screenshot),
            "Area Screenshot"
        );

        config.set_hotkey(HotkeyKind::Screenshot, None);
        assert_eq!(
            with_hotkey_hint("Area Screenshot", &config, HotkeyKind::Screenshot),
            "Area Screenshot"
        );
    }
}
