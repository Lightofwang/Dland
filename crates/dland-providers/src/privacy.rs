//! Microphone (orange dot) and Webcam (green dot) active-use privacy monitor.
//!
//! Reads Windows CapabilityAccessManager `ConsentStore` registry timestamps (`LastUsedTimeStart > 0`
//! and `LastUsedTimeStop == 0`) with zero audio/video capture overhead.

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct PrivacySnapshot {
    pub mic_active: bool,
    pub cam_active: bool,
    pub mic_apps: Vec<String>,
    pub cam_apps: Vec<String>,
}

impl PrivacySnapshot {
    pub fn any_active(&self) -> bool {
        self.mic_active || self.cam_active
    }
}

/// Cleans a ConsentStore subkey name (e.g. `C:#Program Files#Zoom#Zoom.exe` or UWP PFN) into a
/// concise human-readable app label.
pub fn format_consent_app_name(raw_key: &str) -> String {
    let trimmed = raw_key.trim();
    if trimmed.is_empty() {
        return String::new();
    }
    // NonPackaged keys replace `\` with `#` (e.g. `C:#Users#...#chrome.exe`).
    if trimmed.contains('#') {
        let leaf = trimmed.rsplit('#').next().unwrap_or(trimmed);
        return leaf
            .strip_suffix(".exe")
            .or_else(|| leaf.strip_suffix(".EXE"))
            .unwrap_or(leaf)
            .to_string();
    }
    // Packaged UWP keys look like `Microsoft.WindowsCamera_8wekyb3d8bbwe`
    trimmed.split('_').next().unwrap_or(trimmed).to_string()
}

pub struct PrivacyProvider {
    running: bool,
    last: PrivacySnapshot,
    active: Option<IslandActivity>,
}

impl Default for PrivacyProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl PrivacyProvider {
    pub fn new() -> Self {
        Self {
            running: false,
            last: PrivacySnapshot::default(),
            active: None,
        }
    }

    pub fn snapshot(&self) -> &PrivacySnapshot {
        &self.last
    }

    /// Updates privacy sensor state; returns a transient notice when mic or camera activates.
    pub fn update_sample(
        &mut self,
        snap: PrivacySnapshot,
        lang: UiLanguage,
    ) -> Option<IslandActivity> {
        let newly_activated = (snap.mic_active && !self.last.mic_active)
            || (snap.cam_active && !self.last.cam_active);
        let act = if newly_activated {
            let (title, glyph) = match (snap.cam_active, snap.mic_active, lang) {
                (true, true, UiLanguage::Zh) => ("摄像头与麦克风使用中", "\u{E722}"),
                (true, false, UiLanguage::Zh) => ("摄像头正在使用", "\u{E722}"),
                (false, true, UiLanguage::Zh) => ("麦克风正在使用", "\u{E720}"),
                (true, true, UiLanguage::En) => ("Camera & Mic in use", "\u{E722}"),
                (true, false, UiLanguage::En) => ("Camera in use", "\u{E722}"),
                (false, true, UiLanguage::En) => ("Microphone in use", "\u{E720}"),
                (false, false, _) => ("", ""),
            };
            let app = snap
                .cam_apps
                .first()
                .or_else(|| snap.mic_apps.first())
                .cloned();
            let mut a = IslandActivity::new("privacy:active", "privacy", title);
            a.priority = ActivityPriority::High;
            a.glyph = glyph.to_string();
            a.subtitle = app;
            a.wants_main_slot = true;
            a.auto_dismiss_after_ms = Some(2_600);
            self.active = Some(a.clone());
            Some(a)
        } else {
            if !snap.any_active() {
                self.active = None;
            }
            None
        };
        self.last = snap;
        act
    }
}

impl IslandProvider for PrivacyProvider {
    fn id(&self) -> &'static str {
        "privacy"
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
    use windows::Win32::System::Registry::{
        HKEY, HKEY_CURRENT_USER, KEY_READ, REG_VALUE_TYPE, RegCloseKey, RegEnumKeyExW,
        RegOpenKeyExW, RegQueryValueExW,
    };
    use windows::core::{PCWSTR, PWSTR, w};

    use super::{PrivacySnapshot, format_consent_app_name};

    struct RegKeyGuard(HKEY);
    impl Drop for RegKeyGuard {
        fn drop(&mut self) {
            if !self.0.is_invalid() {
                unsafe {
                    let _ = RegCloseKey(self.0);
                }
            }
        }
    }

    fn read_qword(hkey: HKEY, name: PCWSTR) -> Option<u64> {
        let mut ty = REG_VALUE_TYPE(0);
        let mut val = 0u64;
        let mut len = std::mem::size_of::<u64>() as u32;
        let ok = unsafe {
            RegQueryValueExW(
                hkey,
                name,
                None,
                Some(&mut ty),
                Some((&mut val as *mut u64).cast()),
                Some(&mut len),
            )
        };
        if ok.is_ok() && len == 8 {
            Some(val)
        } else {
            None
        }
    }

    fn scan_consent_branch(hive: HKEY, root_path: PCWSTR, out_apps: &mut Vec<String>) {
        let mut root = HKEY::default();
        if unsafe { RegOpenKeyExW(hive, root_path, Some(0), KEY_READ, &mut root) }.is_err() {
            return;
        }
        let _guard = RegKeyGuard(root);
        let mut idx = 0u32;
        let mut name_buf = [0u16; 260];
        loop {
            let mut name_len = name_buf.len() as u32;
            let res = unsafe {
                RegEnumKeyExW(
                    root,
                    idx,
                    Some(PWSTR(name_buf.as_mut_ptr())),
                    &mut name_len,
                    None,
                    None,
                    None,
                    None,
                )
            };
            if res.is_err() {
                break;
            }
            idx += 1;
            let sub_name = String::from_utf16_lossy(&name_buf[..name_len as usize]);
            if sub_name.eq_ignore_ascii_case("NonPackaged") {
                continue;
            }
            let mut sub_key = HKEY::default();
            if unsafe {
                RegOpenKeyExW(
                    root,
                    PCWSTR(name_buf.as_ptr()),
                    Some(0),
                    KEY_READ,
                    &mut sub_key,
                )
            }
            .is_ok()
            {
                let _sub_guard = RegKeyGuard(sub_key);
                let start = read_qword(sub_key, w!("LastUsedTimeStart")).unwrap_or(0);
                let stop = read_qword(sub_key, w!("LastUsedTimeStop")).unwrap_or(u64::MAX);
                if start > 0 && stop == 0 {
                    let clean = format_consent_app_name(&sub_name);
                    if !clean.is_empty() && !out_apps.contains(&clean) {
                        out_apps.push(clean);
                    }
                }
            }
        }
    }

    /// Queries Windows ConsentStore registry (both HKCU and HKLM) for any app actively using mic or webcam.
    pub fn sample_privacy_status() -> PrivacySnapshot {
        let mut mic_apps = Vec::new();
        let mut cam_apps = Vec::new();
        for hive in [
            HKEY_CURRENT_USER,
            windows::Win32::System::Registry::HKEY_LOCAL_MACHINE,
        ] {
            scan_consent_branch(
                hive,
                w!(
                    "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\microphone"
                ),
                &mut mic_apps,
            );
            scan_consent_branch(
                hive,
                w!(
                    "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\microphone\\NonPackaged"
                ),
                &mut mic_apps,
            );
            scan_consent_branch(
                hive,
                w!(
                    "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\webcam"
                ),
                &mut cam_apps,
            );
            scan_consent_branch(
                hive,
                w!(
                    "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\webcam\\NonPackaged"
                ),
                &mut cam_apps,
            );
        }
        PrivacySnapshot {
            mic_active: !mic_apps.is_empty(),
            cam_active: !cam_apps.is_empty(),
            mic_apps,
            cam_apps,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cleans_consent_keys_and_detects_mic_and_cam_activation() {
        assert_eq!(
            format_consent_app_name("C:#Program Files#Zoom#bin#Zoom.exe"),
            "Zoom"
        );
        assert_eq!(
            format_consent_app_name("Microsoft.WindowsCamera_8wekyb3d8bbwe"),
            "Microsoft.WindowsCamera"
        );

        let mut prov = PrivacyProvider::new();
        prov.start();
        let act = prov
            .update_sample(
                PrivacySnapshot {
                    mic_active: true,
                    cam_active: false,
                    mic_apps: vec!["WeChat".into()],
                    cam_apps: Vec::new(),
                },
                UiLanguage::Zh,
            )
            .unwrap();
        assert_eq!(act.title, "麦克风正在使用");
        assert_eq!(act.subtitle.as_deref(), Some("WeChat"));
    }

    #[test]
    fn covers_camera_only_combined_english_titles_and_deactivation_clearing() {
        assert_eq!(format_consent_app_name("   "), "");
        assert_eq!(format_consent_app_name("C:#Tools#OBS.EXE"), "OBS");

        let mut prov = PrivacyProvider::new();
        prov.start();

        // Camera-only activation in Zh
        let cam_only_zh = prov
            .update_sample(
                PrivacySnapshot {
                    mic_active: false,
                    cam_active: true,
                    mic_apps: Vec::new(),
                    cam_apps: vec!["Camera".into()],
                },
                UiLanguage::Zh,
            )
            .unwrap();
        assert_eq!(cam_only_zh.title, "摄像头正在使用");
        assert_eq!(cam_only_zh.glyph, "\u{E722}");
        assert_eq!(cam_only_zh.subtitle.as_deref(), Some("Camera"));
        assert!(prov.peek().is_some());

        // Adding mic while camera stays active triggers combined Zh notice
        let both_zh = prov
            .update_sample(
                PrivacySnapshot {
                    mic_active: true,
                    cam_active: true,
                    mic_apps: vec!["WeChat".into()],
                    cam_apps: vec!["Zoom".into()],
                },
                UiLanguage::Zh,
            )
            .unwrap();
        assert_eq!(both_zh.title, "摄像头与麦克风使用中");
        assert_eq!(both_zh.glyph, "\u{E722}");
        assert_eq!(both_zh.subtitle.as_deref(), Some("Zoom"));

        // Steady active state emits no duplicate alert and keeps self.active
        assert!(
            prov.update_sample(
                PrivacySnapshot {
                    mic_active: true,
                    cam_active: true,
                    mic_apps: vec!["WeChat".into()],
                    cam_apps: vec!["Zoom".into()],
                },
                UiLanguage::Zh,
            )
            .is_none()
        );
        assert!(prov.peek().is_some());

        // Deactivating all sensors returns None and clears self.active
        assert!(
            prov.update_sample(PrivacySnapshot::default(), UiLanguage::Zh)
                .is_none()
        );
        assert!(prov.peek().is_none());

        // Combined activation in English
        let both_en = prov
            .update_sample(
                PrivacySnapshot {
                    mic_active: true,
                    cam_active: true,
                    mic_apps: vec!["Discord".into()],
                    cam_apps: vec!["Teams".into()],
                },
                UiLanguage::En,
            )
            .unwrap();
        assert_eq!(both_en.title, "Camera & Mic in use");
        assert_eq!(both_en.glyph, "\u{E722}");
        assert_eq!(both_en.subtitle.as_deref(), Some("Teams"));

        // Reset then test camera-only and mic-only in English
        assert!(
            prov.update_sample(PrivacySnapshot::default(), UiLanguage::En)
                .is_none()
        );
        assert!(prov.peek().is_none());

        let cam_en = prov
            .update_sample(
                PrivacySnapshot {
                    mic_active: false,
                    cam_active: true,
                    mic_apps: Vec::new(),
                    cam_apps: vec!["OBS".into()],
                },
                UiLanguage::En,
            )
            .unwrap();
        assert_eq!(cam_en.title, "Camera in use");
        assert_eq!(cam_en.glyph, "\u{E722}");

        assert!(
            prov.update_sample(PrivacySnapshot::default(), UiLanguage::En)
                .is_none()
        );
        let mic_en = prov
            .update_sample(
                PrivacySnapshot {
                    mic_active: true,
                    cam_active: false,
                    mic_apps: vec!["Slack".into()],
                    cam_apps: Vec::new(),
                },
                UiLanguage::En,
            )
            .unwrap();
        assert_eq!(mic_en.title, "Microphone in use");
        assert_eq!(mic_en.glyph, "\u{E720}");
        assert_eq!(mic_en.subtitle.as_deref(), Some("Slack"));
    }
}
