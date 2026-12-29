//! USB storage volume arrival / removal light-alert provider (`WM_DEVICECHANGE`).

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UsbVolumeEvent {
    pub arrived: bool,
    pub drive_letter: char,
    pub label: String,
}

/// Decodes a Windows `dbcv_unitmask` bitmask into uppercase drive letters (`A..=Z`).
pub fn drive_letters_from_unitmask(mask: u32) -> Vec<char> {
    let mut out = Vec::new();
    for bit in 0..26u32 {
        if (mask & (1u32 << bit)) != 0 {
            out.push((b'A' + bit as u8) as char);
        }
    }
    out
}

pub struct UsbProvider {
    running: bool,
    active: Option<IslandActivity>,
}

impl Default for UsbProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl UsbProvider {
    pub fn new() -> Self {
        Self {
            running: false,
            active: None,
        }
    }

    pub fn on_volume_event(&mut self, ev: &UsbVolumeEvent, lang: UiLanguage) -> IslandActivity {
        let drive = format!("{}:", ev.drive_letter);
        let title = match (ev.arrived, lang) {
            (true, UiLanguage::Zh) => format!("已接入存储设备 ({drive})"),
            (false, UiLanguage::Zh) => format!("已安全移除设备 ({drive})"),
            (true, UiLanguage::En) => format!("USB Drive Connected ({drive})"),
            (false, UiLanguage::En) => format!("USB Drive Removed ({drive})"),
        };
        let mut act = IslandActivity::new(
            format!("usb:{}:{}", ev.drive_letter, ev.arrived),
            "usb",
            title,
        );
        act.priority = ActivityPriority::High;
        act.glyph = "\u{E88E}".to_string(); // USB
        if !ev.label.trim().is_empty() {
            act.subtitle = Some(ev.label.trim().to_string());
        }
        act.wants_main_slot = true;
        act.auto_dismiss_after_ms = Some(3_000);
        self.active = Some(act.clone());
        act
    }
}

impl IslandProvider for UsbProvider {
    fn id(&self) -> &'static str {
        "usb"
    }

    fn start(&mut self) {
        self.running = true;
    }

    fn stop(&mut self) {
        self.running = false;
    }

    fn peek(&self) -> Option<IslandActivity> {
        if self.running {
            self.active.clone()
        } else {
            None
        }
    }
}

#[cfg(windows)]
pub mod win32 {
    use windows::Win32::Storage::FileSystem::GetVolumeInformationW;
    use windows::Win32::UI::WindowsAndMessaging::{
        DBT_DEVICEARRIVAL, DBT_DEVICEREMOVECOMPLETE, DBT_DEVTYP_VOLUME, DEV_BROADCAST_HDR,
        DEV_BROADCAST_VOLUME,
    };
    use windows::core::PCWSTR;

    use super::{UsbVolumeEvent, drive_letters_from_unitmask};

    fn query_volume_label(drive_letter: char) -> String {
        let root: Vec<u16> = format!("{drive_letter}:\\")
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        let mut buf = [0u16; 128];
        let ok = unsafe {
            GetVolumeInformationW(
                PCWSTR(root.as_ptr()),
                Some(&mut buf),
                None,
                None,
                None,
                None,
            )
        };
        if ok.is_ok() {
            let end = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
            String::from_utf16_lossy(&buf[..end])
        } else {
            String::new()
        }
    }

    /// Parses a `WM_DEVICECHANGE` `(wparam, lparam)` notification into `UsbVolumeEvent`s.
    pub fn parse_wm_devicechange(wparam: usize, lparam: isize) -> Vec<UsbVolumeEvent> {
        let arrived = match wparam as u32 {
            DBT_DEVICEARRIVAL => true,
            DBT_DEVICEREMOVECOMPLETE => false,
            _ => return Vec::new(),
        };
        if lparam == 0 {
            return Vec::new();
        }
        let hdr = unsafe { &*(lparam as *const DEV_BROADCAST_HDR) };
        if hdr.dbch_devicetype != DBT_DEVTYP_VOLUME {
            return Vec::new();
        }
        let vol = unsafe { &*(lparam as *const DEV_BROADCAST_VOLUME) };
        drive_letters_from_unitmask(vol.dbcv_unitmask)
            .into_iter()
            .map(|drive_letter| UsbVolumeEvent {
                arrived,
                drive_letter,
                label: if arrived {
                    query_volume_label(drive_letter)
                } else {
                    String::new()
                },
            })
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decodes_drive_unitmask_and_formats_usb_alert() {
        // Bit 4 = E:, Bit 5 = F:
        assert_eq!(
            drive_letters_from_unitmask((1 << 4) | (1 << 5)),
            vec!['E', 'F']
        );
        let mut prov = UsbProvider::new();
        prov.start();
        let act = prov.on_volume_event(
            &UsbVolumeEvent {
                arrived: true,
                drive_letter: 'E',
                label: "SANDISK".into(),
            },
            UiLanguage::Zh,
        );
        assert!(act.title.contains("E:"));
        assert_eq!(act.subtitle.as_deref(), Some("SANDISK"));
    }

    #[test]
    fn formats_usb_removal_in_both_languages_and_handles_blank_labels() {
        let mut prov = UsbProvider::new();
        prov.start();

        let rem_zh = prov.on_volume_event(
            &UsbVolumeEvent {
                arrived: false,
                drive_letter: 'G',
                label: "   ".into(),
            },
            UiLanguage::Zh,
        );
        assert_eq!(rem_zh.id, "usb:G:false");
        assert_eq!(rem_zh.title, "已安全移除设备 (G:)");
        assert_eq!(rem_zh.subtitle, None);
        assert_eq!(rem_zh.glyph, "\u{E88E}");

        let rem_en = prov.on_volume_event(
            &UsbVolumeEvent {
                arrived: false,
                drive_letter: 'G',
                label: String::new(),
            },
            UiLanguage::En,
        );
        assert_eq!(rem_en.id, "usb:G:false");
        assert_eq!(rem_en.title, "USB Drive Removed (G:)");
        assert_eq!(rem_en.subtitle, None);

        let arr_en = prov.on_volume_event(
            &UsbVolumeEvent {
                arrived: true,
                drive_letter: 'H',
                label: "  BACKUP  ".into(),
            },
            UiLanguage::En,
        );
        assert_eq!(arr_en.id, "usb:H:true");
        assert_eq!(arr_en.title, "USB Drive Connected (H:)");
        assert_eq!(arr_en.subtitle.as_deref(), Some("BACKUP"));
        assert_eq!(prov.peek().map(|a| a.id), Some("usb:H:true".to_string()));
    }
}
