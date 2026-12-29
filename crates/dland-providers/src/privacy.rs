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

/// Deduplicates `PrivacySnapshot` emissions so unrelated ConsentStore registry writes do not
/// wake the UI thread when active mic/camera state has not changed.
#[derive(Debug, Default)]
pub struct PrivacyWatchTracker {
    last_emitted: Option<PrivacySnapshot>,
}

impl PrivacyWatchTracker {
    pub fn new() -> Self {
        Self::default()
    }

    /// Returns `Some(snap)` only when `snap` differs from the previously emitted snapshot
    /// (or on initial scan when any sensor is active).
    pub fn accept(&mut self, snap: PrivacySnapshot) -> Option<PrivacySnapshot> {
        let should_emit = match &self.last_emitted {
            None => snap.any_active(),
            Some(prev) => *prev != snap,
        };
        self.last_emitted = Some(snap.clone());
        if should_emit { Some(snap) } else { None }
    }
}

#[cfg(windows)]
pub mod win32 {
    use std::sync::{Arc, Mutex};
    use std::thread::{self, JoinHandle};

    use windows::Win32::Foundation::{CloseHandle, HANDLE, HWND, LPARAM, WAIT_OBJECT_0, WPARAM};
    use windows::Win32::System::Registry::{
        HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_NOTIFY, KEY_READ,
        REG_NOTIFY_CHANGE_LAST_SET, REG_NOTIFY_CHANGE_NAME, REG_VALUE_TYPE, RegCloseKey,
        RegEnumKeyExW, RegNotifyChangeKeyValue, RegOpenKeyExW, RegQueryValueExW,
    };
    use windows::Win32::System::Threading::{
        CreateEventW, INFINITE, SetEvent, WaitForMultipleObjects,
    };
    use windows::Win32::UI::WindowsAndMessaging::PostMessageW;
    use windows::core::{PCWSTR, PWSTR, w};

    use super::{PrivacySnapshot, PrivacyWatchTracker, format_consent_app_name};

    const CONSENT_MIC_PATH: PCWSTR = w!(
        "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\microphone"
    );
    const CONSENT_MIC_NONPACKAGED_PATH: PCWSTR = w!(
        "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\microphone\\NonPackaged"
    );
    const CONSENT_CAM_PATH: PCWSTR = w!(
        "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\webcam"
    );
    const CONSENT_CAM_NONPACKAGED_PATH: PCWSTR = w!(
        "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\webcam\\NonPackaged"
    );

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

    struct EventHandleGuard(HANDLE);
    impl Drop for EventHandleGuard {
        fn drop(&mut self) {
            if !self.0.is_invalid() {
                unsafe {
                    let _ = CloseHandle(self.0);
                }
            }
        }
    }

    fn arm_registry_watch(hkey: HKEY, event: HANDLE) -> bool {
        unsafe {
            RegNotifyChangeKeyValue(
                hkey,
                true,
                REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET,
                Some(event),
                true,
            )
            .is_ok()
        }
    }

    /// Event-driven ConsentStore registry watcher using `RegNotifyChangeKeyValue` on HKCU and HKLM
    /// microphone and webcam subtrees. Sleeps on `WaitForMultipleObjects(..., INFINITE)` with zero
    /// steady-state polling.
    pub struct PrivacyWatcher {
        stop_event_raw: usize,
        latest: Arc<Mutex<Option<PrivacySnapshot>>>,
        handle: Option<JoinHandle<()>>,
    }

    impl PrivacyWatcher {
        pub fn start(hwnd: HWND, notify_msg: u32) -> Option<Self> {
            let stop_event = unsafe { CreateEventW(None, true, false, None) }.ok()?;
            let stop_event_raw = stop_event.0 as usize;
            let latest = Arc::new(Mutex::new(None));
            let worker_latest = Arc::clone(&latest);
            let hwnd_raw = hwnd.0 as usize;

            let handle = thread::Builder::new()
                .name("dland-privacy-watch".into())
                .spawn(move || {
                    let stop_h = HANDLE(stop_event_raw as *mut _);
                    let mut tracker = PrivacyWatchTracker::new();

                    // Open HKCU + HKLM microphone & webcam root keys with subtree watch.
                    let targets = [
                        (HKEY_CURRENT_USER, CONSENT_MIC_PATH),
                        (HKEY_CURRENT_USER, CONSENT_CAM_PATH),
                        (HKEY_LOCAL_MACHINE, CONSENT_MIC_PATH),
                        (HKEY_LOCAL_MACHINE, CONSENT_CAM_PATH),
                    ];
                    let mut watched: Vec<(RegKeyGuard, EventHandleGuard)> = Vec::new();
                    for (hive, path) in targets {
                        let mut key = HKEY::default();
                        if unsafe {
                            RegOpenKeyExW(hive, path, Some(0), KEY_READ | KEY_NOTIFY, &mut key)
                        }
                        .is_ok()
                            && let Ok(ev) = unsafe { CreateEventW(None, false, false, None) }
                        {
                            if arm_registry_watch(key, ev) {
                                watched.push((RegKeyGuard(key), EventHandleGuard(ev)));
                            } else {
                                unsafe {
                                    let _ = CloseHandle(ev);
                                    let _ = RegCloseKey(key);
                                }
                            }
                        }
                    }

                    // Perform initial baseline scan off the UI thread.
                    let initial = sample_privacy_status();
                    if let Some(snap) = tracker.accept(initial) {
                        if let Ok(mut g) = worker_latest.lock() {
                            *g = Some(snap);
                        }
                        let hwnd = HWND(hwnd_raw as *mut _);
                        if !hwnd.is_invalid() {
                            let _ = unsafe {
                                PostMessageW(Some(hwnd), notify_msg, WPARAM(0), LPARAM(0))
                            };
                        }
                    }

                    let mut wait_handles: Vec<HANDLE> = Vec::with_capacity(1 + watched.len());
                    wait_handles.push(stop_h);
                    for (_, ev) in &watched {
                        wait_handles.push(ev.0);
                    }

                    loop {
                        let res = unsafe { WaitForMultipleObjects(&wait_handles, false, INFINITE) };
                        let base = WAIT_OBJECT_0.0;
                        if res.0 == base {
                            // Stop event signaled.
                            break;
                        }
                        let idx = res.0.saturating_sub(base) as usize;
                        if idx >= 1 && idx <= watched.len() {
                            let (key_guard, ev_guard) = &watched[idx - 1];
                            // Re-arm before scanning so concurrent writes are never missed.
                            let _ = arm_registry_watch(key_guard.0, ev_guard.0);
                            let snap = sample_privacy_status();
                            if let Some(changed_snap) = tracker.accept(snap) {
                                if let Ok(mut g) = worker_latest.lock() {
                                    *g = Some(changed_snap);
                                }
                                let hwnd = HWND(hwnd_raw as *mut _);
                                if !hwnd.is_invalid() {
                                    let _ = unsafe {
                                        PostMessageW(Some(hwnd), notify_msg, WPARAM(0), LPARAM(0))
                                    };
                                }
                            }
                        } else {
                            // Unexpected wait failure: exit cleanly instead of busy-looping.
                            break;
                        }
                    }
                    // `watched` drops here, closing all HKEYs and event HANDLEs.
                })
                .ok();

            if handle.is_none() {
                unsafe {
                    let _ = CloseHandle(stop_event);
                }
                return None;
            }

            Some(Self {
                stop_event_raw,
                latest,
                handle,
            })
        }

        pub fn take_latest(&self) -> Option<PrivacySnapshot> {
            self.latest.lock().ok().and_then(|mut g| g.take())
        }
    }

    impl Drop for PrivacyWatcher {
        fn drop(&mut self) {
            let stop_h = HANDLE(self.stop_event_raw as *mut _);
            if !stop_h.is_invalid() {
                unsafe {
                    let _ = SetEvent(stop_h);
                }
            }
            if let Some(h) = self.handle.take() {
                let _ = h.join();
            }
            if !stop_h.is_invalid() {
                unsafe {
                    let _ = CloseHandle(stop_h);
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
        for hive in [HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE] {
            scan_consent_branch(hive, CONSENT_MIC_PATH, &mut mic_apps);
            scan_consent_branch(hive, CONSENT_MIC_NONPACKAGED_PATH, &mut mic_apps);
            scan_consent_branch(hive, CONSENT_CAM_PATH, &mut cam_apps);
            scan_consent_branch(hive, CONSENT_CAM_NONPACKAGED_PATH, &mut cam_apps);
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
    fn privacy_watch_tracker_suppresses_unchanged_registry_writes() {
        let mut tracker = PrivacyWatchTracker::new();
        // Initial idle scan does not wake the UI thread.
        assert!(tracker.accept(PrivacySnapshot::default()).is_none());

        let mic_on = PrivacySnapshot {
            mic_active: true,
            cam_active: false,
            mic_apps: vec!["Zoom".into()],
            cam_apps: Vec::new(),
        };
        assert_eq!(tracker.accept(mic_on.clone()), Some(mic_on.clone()));
        // Duplicate write with identical state is suppressed.
        assert!(tracker.accept(mic_on).is_none());

        // Deactivation emits update so the orange dot clears immediately.
        assert_eq!(
            tracker.accept(PrivacySnapshot::default()),
            Some(PrivacySnapshot::default())
        );
    }
}
