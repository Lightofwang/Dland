//! Microphone (orange dot) and Webcam (green dot) active-use privacy monitor.
//!
//! Reads Windows CapabilityAccessManager `ConsentStore` registry timestamps (`LastUsedTimeStart > 0`
//! and `LastUsedTimeStop == 0`) with zero audio/video capture overhead.

use std::sync::Mutex;
use std::time::{Duration, Instant};

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

/// Default debounce window (within 100–200ms) coalescing burst ConsentStore registry writes.
pub const DEFAULT_DEBOUNCE_MS: u64 = 150;
/// Initial retry backoff for missing, inaccessible, or deleted ConsentStore root keys.
pub const INITIAL_RETRY_BACKOFF_MS: u64 = 2_000;
/// Maximum retry backoff cap for degraded ConsentStore root keys.
pub const MAX_RETRY_BACKOFF_MS: u64 = 30_000;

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

/// The 4 top-level Windows `ConsentStore` parent branches watched with `bWatchSubtree = true`
/// (each automatically covers both packaged subkeys and its `NonPackaged` subtree).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[repr(usize)]
pub enum ConsentBranch {
    HkcuMicrophone = 0,
    HklmMicrophone = 1,
    HkcuWebcam = 2,
    HklmWebcam = 3,
}

impl ConsentBranch {
    pub const ALL: [ConsentBranch; 4] = [
        ConsentBranch::HkcuMicrophone,
        ConsentBranch::HklmMicrophone,
        ConsentBranch::HkcuWebcam,
        ConsentBranch::HklmWebcam,
    ];

    pub const fn index(self) -> usize {
        self as usize
    }

    pub const fn is_microphone(self) -> bool {
        matches!(
            self,
            ConsentBranch::HkcuMicrophone | ConsentBranch::HklmMicrophone
        )
    }
}

/// Compares a UTF-16 slice against an ASCII byte slice case-insensitively without heap allocation.
pub fn utf16_eq_ignore_ascii_case(wide: &[u16], ascii: &[u8]) -> bool {
    wide.len() == ascii.len()
        && wide
            .iter()
            .zip(ascii.iter())
            .all(|(&w, &b)| w <= 0x7F && (w as u8).eq_ignore_ascii_case(&b))
}

/// Pure, deterministic state machine managing branch-level ConsentStore caching, debounce
/// coalescing, change detection, and degraded-branch retry backoff.
#[derive(Debug, Clone)]
pub struct PrivacyWatchState {
    branch_apps: [Vec<String>; 4],
    dirty_mask: u8,
    debounce_deadline: Option<Instant>,
    debounce_window: Duration,
    last_emitted: PrivacySnapshot,
    retry_at: [Option<Instant>; 4],
    retry_backoff_ms: [u64; 4],
}

impl PrivacyWatchState {
    pub fn new(debounce_window: Duration) -> Self {
        Self {
            branch_apps: [Vec::new(), Vec::new(), Vec::new(), Vec::new()],
            dirty_mask: 0,
            debounce_deadline: None,
            debounce_window,
            last_emitted: PrivacySnapshot::default(),
            retry_at: [None; 4],
            retry_backoff_ms: [INITIAL_RETRY_BACKOFF_MS; 4],
        }
    }

    /// Marks `branch` as having received a registry notification, starting a bounded debounce
    /// window if one is not already active.
    pub fn mark_dirty(&mut self, branch: ConsentBranch, now: Instant) {
        self.dirty_mask |= 1u8 << branch.index();
        if self.debounce_deadline.is_none() {
            self.debounce_deadline = Some(now + self.debounce_window);
        }
    }

    /// Records a watch failure for `branch` and schedules an exponential-backoff retry.
    pub fn mark_degraded(&mut self, branch: ConsentBranch, now: Instant) {
        let idx = branch.index();
        let delay_ms = self.retry_backoff_ms[idx];
        self.retry_at[idx] = Some(now + Duration::from_millis(delay_ms));
        self.retry_backoff_ms[idx] = delay_ms.saturating_mul(2).min(MAX_RETRY_BACKOFF_MS);
    }

    /// Marks `branch` as actively watched again and resets its retry backoff.
    pub fn mark_healthy(&mut self, branch: ConsentBranch) {
        let idx = branch.index();
        self.retry_at[idx] = None;
        self.retry_backoff_ms[idx] = INITIAL_RETRY_BACKOFF_MS;
    }

    pub fn has_degraded(&self) -> bool {
        self.retry_at.iter().any(Option::is_some)
    }

    /// Returns the shortest remaining duration until either the active debounce window or any
    /// degraded-branch retry becomes due, or `None` when the watcher can sleep indefinitely.
    pub fn next_wait_timeout(&self, now: Instant) -> Option<Duration> {
        let mut earliest = self.debounce_deadline;
        for t in self.retry_at.into_iter().flatten() {
            earliest = Some(match earliest {
                Some(cur) => cur.min(t),
                None => t,
            });
        }
        earliest.map(|deadline| deadline.saturating_duration_since(now))
    }

    /// Drains and returns dirty branches once the debounce window has elapsed.
    pub fn take_due_dirty_branches(&mut self, now: Instant) -> Vec<ConsentBranch> {
        if self.debounce_deadline.is_some_and(|d| now >= d) {
            self.debounce_deadline = None;
            let mask = self.dirty_mask;
            self.dirty_mask = 0;
            ConsentBranch::ALL
                .into_iter()
                .filter(|b| (mask & (1u8 << b.index())) != 0)
                .collect()
        } else {
            Vec::new()
        }
    }

    /// Drains and returns degraded branches whose retry deadline has elapsed.
    pub fn take_due_retries(&mut self, now: Instant) -> Vec<ConsentBranch> {
        let mut due = Vec::new();
        for branch in ConsentBranch::ALL {
            let idx = branch.index();
            if self.retry_at[idx].is_some_and(|t| now >= t) {
                self.retry_at[idx] = None;
                due.push(branch);
            }
        }
        due
    }

    /// Replaces the cached active app list for a single branch.
    pub fn set_branch_apps(&mut self, branch: ConsentBranch, apps: Vec<String>) {
        self.branch_apps[branch.index()] = apps;
    }

    /// Merges the 4 cached branch app lists into a single deduplicated [`PrivacySnapshot`].
    pub fn merged_snapshot(&self) -> PrivacySnapshot {
        let mut mic_apps = Vec::new();
        for branch in [ConsentBranch::HkcuMicrophone, ConsentBranch::HklmMicrophone] {
            for app in &self.branch_apps[branch.index()] {
                if !mic_apps.contains(app) {
                    mic_apps.push(app.clone());
                }
            }
        }
        let mut cam_apps = Vec::new();
        for branch in [ConsentBranch::HkcuWebcam, ConsentBranch::HklmWebcam] {
            for app in &self.branch_apps[branch.index()] {
                if !cam_apps.contains(app) {
                    cam_apps.push(app.clone());
                }
            }
        }
        PrivacySnapshot {
            mic_active: !mic_apps.is_empty(),
            cam_active: !cam_apps.is_empty(),
            mic_apps,
            cam_apps,
        }
    }

    /// Returns `Some(snapshot)` only if the merged snapshot differs from the last emitted one.
    pub fn take_changed_snapshot(&mut self) -> Option<PrivacySnapshot> {
        let merged = self.merged_snapshot();
        if merged != self.last_emitted {
            self.last_emitted = merged.clone();
            Some(merged)
        } else {
            None
        }
    }
}

#[derive(Default)]
struct PrivacySlotState {
    latest: Option<PrivacySnapshot>,
    notified: bool,
}

/// Lock-guarded coalescing result slot delivering privacy snapshots from `dland-privacy-watcher`
/// to the UI thread with at-most-one pending `PostMessageW` notification.
pub struct PrivacySnapshotSlot {
    state: Mutex<PrivacySlotState>,
}

impl Default for PrivacySnapshotSlot {
    fn default() -> Self {
        Self::new()
    }
}

impl PrivacySnapshotSlot {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(PrivacySlotState::default()),
        }
    }

    /// Stores the latest snapshot and returns `true` when the caller should post a wake message
    /// to the UI thread.
    pub fn publish(&self, snap: PrivacySnapshot) -> bool {
        let Ok(mut guard) = self.state.lock() else {
            return false;
        };
        guard.latest = Some(snap);
        if !guard.notified {
            guard.notified = true;
            true
        } else {
            false
        }
    }

    /// Drains the latest pending snapshot and resets the notification coalescing flag.
    pub fn take(&self) -> Option<PrivacySnapshot> {
        let Ok(mut guard) = self.state.lock() else {
            return None;
        };
        guard.notified = false;
        guard.latest.take()
    }

    /// Clears any queued snapshot (used when privacy monitoring is disabled).
    pub fn clear(&self) {
        if let Ok(mut guard) = self.state.lock() {
            guard.latest = None;
            guard.notified = false;
        }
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

    /// Resets cached sensor snapshot and active notice (used when privacy monitoring is disabled).
    pub fn clear(&mut self) {
        self.last = PrivacySnapshot::default();
        self.active = None;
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
    use std::sync::Arc;
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::thread::JoinHandle;
    use std::time::{Duration, Instant};

    use windows::Win32::Foundation::{
        CloseHandle, HANDLE, WAIT_FAILED, WAIT_OBJECT_0, WAIT_TIMEOUT,
    };
    use windows::Win32::System::Registry::{
        HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_NOTIFY, KEY_READ,
        REG_NOTIFY_CHANGE_LAST_SET, REG_NOTIFY_CHANGE_NAME, REG_VALUE_TYPE, RegCloseKey,
        RegEnumKeyExW, RegNotifyChangeKeyValue, RegOpenKeyExW, RegQueryValueExW,
    };
    use windows::Win32::System::Threading::{
        CreateEventW, INFINITE, SetEvent, WaitForMultipleObjects,
    };
    use windows::core::{PCWSTR, PWSTR, w};

    use super::{
        ConsentBranch, DEFAULT_DEBOUNCE_MS, PrivacySnapshot, PrivacyWatchState,
        format_consent_app_name, utf16_eq_ignore_ascii_case,
    };

    const MIC_CONSENT_SUBKEY: &str = "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\microphone";
    const CAM_CONSENT_SUBKEY: &str = "Software\\Microsoft\\Windows\\CurrentVersion\\CapabilityAccessManager\\ConsentStore\\webcam";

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
    impl EventHandleGuard {
        fn new_auto_reset() -> Option<Self> {
            let h = unsafe { CreateEventW(None, false, false, PCWSTR::null()) }.ok()?;
            if h.is_invalid() { None } else { Some(Self(h)) }
        }

        fn raw(&self) -> HANDLE {
            self.0
        }
    }

    impl Drop for EventHandleGuard {
        fn drop(&mut self) {
            if !self.0.is_invalid() {
                unsafe {
                    let _ = CloseHandle(self.0);
                }
            }
        }
    }

    struct StopEvent {
        handle: HANDLE,
        signaled: AtomicBool,
    }

    // SAFETY: Win32 Event HANDLEs are kernel objects safe to signal/wait across threads;
    // `Arc<StopEvent>` guarantees `CloseHandle` runs only after both main and watcher threads drop.
    unsafe impl Send for StopEvent {}
    unsafe impl Sync for StopEvent {}

    impl StopEvent {
        fn new_manual_reset() -> Option<Self> {
            let handle = unsafe { CreateEventW(None, true, false, PCWSTR::null()) }.ok()?;
            if handle.is_invalid() {
                None
            } else {
                Some(Self {
                    handle,
                    signaled: AtomicBool::new(false),
                })
            }
        }

        fn signal(&self) {
            self.signaled.store(true, Ordering::SeqCst);
            unsafe {
                let _ = SetEvent(self.handle);
            }
        }

        fn is_signaled(&self) -> bool {
            self.signaled.load(Ordering::SeqCst)
        }

        fn raw(&self) -> HANDLE {
            self.handle
        }
    }

    impl Drop for StopEvent {
        fn drop(&mut self) {
            if !self.handle.is_invalid() {
                unsafe {
                    let _ = CloseHandle(self.handle);
                }
            }
        }
    }

    #[derive(Clone)]
    struct WatchRoot {
        branch: ConsentBranch,
        hive_raw: isize,
        subkey_wide: Vec<u16>,
    }

    impl WatchRoot {
        fn new(branch: ConsentBranch, hive: HKEY, subkey: &str) -> Self {
            let mut subkey_wide: Vec<u16> = subkey.encode_utf16().collect();
            subkey_wide.push(0);
            Self {
                branch,
                hive_raw: hive.0 as isize,
                subkey_wide,
            }
        }

        fn hive(&self) -> HKEY {
            HKEY(self.hive_raw as *mut core::ffi::c_void)
        }

        fn subkey_pcwstr(&self) -> PCWSTR {
            PCWSTR(self.subkey_wide.as_ptr())
        }
    }

    fn default_watch_roots() -> [WatchRoot; 4] {
        [
            WatchRoot::new(
                ConsentBranch::HkcuMicrophone,
                HKEY_CURRENT_USER,
                MIC_CONSENT_SUBKEY,
            ),
            WatchRoot::new(
                ConsentBranch::HklmMicrophone,
                HKEY_LOCAL_MACHINE,
                MIC_CONSENT_SUBKEY,
            ),
            WatchRoot::new(
                ConsentBranch::HkcuWebcam,
                HKEY_CURRENT_USER,
                CAM_CONSENT_SUBKEY,
            ),
            WatchRoot::new(
                ConsentBranch::HklmWebcam,
                HKEY_LOCAL_MACHINE,
                CAM_CONSENT_SUBKEY,
            ),
        ]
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

    /// Scans an already-opened ConsentStore directory key, skipping `"NonPackaged"` without
    /// allocation and only allocating `String` / calling `format_consent_app_name` when
    /// `LastUsedTimeStart > 0 && LastUsedTimeStop == 0`.
    fn scan_consent_dir(root: HKEY, out_apps: &mut Vec<String>) {
        let mut idx = 0u32;
        let mut name_buf = [0u16; 260];
        loop {
            let mut name_len = (name_buf.len() - 1) as u32;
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
            let len = (name_len as usize).min(name_buf.len() - 1);
            name_buf[len] = 0;
            let wide_name = &name_buf[..len];
            if utf16_eq_ignore_ascii_case(wide_name, b"NonPackaged") {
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
                    let sub_name = String::from_utf16_lossy(wide_name);
                    let clean = format_consent_app_name(&sub_name);
                    if !clean.is_empty() && !out_apps.contains(&clean) {
                        out_apps.push(clean);
                    }
                }
            }
        }
    }

    fn scan_consent_root_with_non_packaged(
        root: &WatchRoot,
        open_key: Option<HKEY>,
    ) -> Vec<String> {
        let mut apps = Vec::new();
        let owned_guard;
        let active_key = if let Some(hkey) = open_key {
            hkey
        } else {
            let mut opened = HKEY::default();
            if unsafe {
                RegOpenKeyExW(
                    root.hive(),
                    root.subkey_pcwstr(),
                    Some(0),
                    KEY_READ,
                    &mut opened,
                )
            }
            .is_err()
            {
                return apps;
            }
            owned_guard = RegKeyGuard(opened);
            owned_guard.0
        };

        scan_consent_dir(active_key, &mut apps);

        let mut non_packaged = HKEY::default();
        if unsafe {
            RegOpenKeyExW(
                active_key,
                w!("NonPackaged"),
                Some(0),
                KEY_READ,
                &mut non_packaged,
            )
        }
        .is_ok()
        {
            let _np_guard = RegKeyGuard(non_packaged);
            scan_consent_dir(non_packaged, &mut apps);
        }

        apps
    }

    fn arm_notify(hkey: HKEY, event: HANDLE) -> bool {
        let filter = REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET;
        unsafe { RegNotifyChangeKeyValue(hkey, true, filter, Some(event), true) }.is_ok()
    }

    fn open_and_arm_root(root: &WatchRoot, event: HANDLE) -> Option<RegKeyGuard> {
        let mut hkey = HKEY::default();
        if unsafe {
            RegOpenKeyExW(
                root.hive(),
                root.subkey_pcwstr(),
                Some(0),
                KEY_READ | KEY_NOTIFY,
                &mut hkey,
            )
        }
        .is_err()
        {
            return None;
        }
        let guard = RegKeyGuard(hkey);
        if arm_notify(guard.0, event) {
            Some(guard)
        } else {
            None
        }
    }

    /// Queries Windows ConsentStore registry (both HKCU and HKLM) for any app actively using mic or webcam.
    pub fn sample_privacy_status() -> PrivacySnapshot {
        let mut state = PrivacyWatchState::new(Duration::from_millis(DEFAULT_DEBOUNCE_MS));
        for root in default_watch_roots() {
            let apps = scan_consent_root_with_non_packaged(&root, None);
            state.set_branch_apps(root.branch, apps);
        }
        state.merged_snapshot()
    }

    /// Dedicated event-driven Windows registry watcher running on `"dland-privacy-watcher"`.
    ///
    /// Watches the 4 `ConsentStore` parent keys (`HKCU`/`HKLM` x `microphone`/`webcam`) with
    /// `bWatchSubtree = true` via `RegNotifyChangeKeyValue` + `WaitForMultipleObjects`, achieving
    /// zero idle registry polling while delivering debounced branch-only updates within ~150ms.
    pub struct PrivacyWatcher {
        stop_event: Arc<StopEvent>,
        join_handle: Option<JoinHandle<()>>,
    }

    impl PrivacyWatcher {
        /// Spawns the `"dland-privacy-watcher"` thread monitoring standard Windows `ConsentStore`
        /// microphone and webcam branches, invoking `on_snapshot` only when the merged
        /// [`PrivacySnapshot`] changes.
        pub fn spawn<F>(on_snapshot: F) -> Option<Self>
        where
            F: Fn(PrivacySnapshot) + Send + 'static,
        {
            Self::spawn_with_roots(
                default_watch_roots(),
                Duration::from_millis(DEFAULT_DEBOUNCE_MS),
                on_snapshot,
            )
        }

        fn spawn_with_roots<F>(
            roots: [WatchRoot; 4],
            debounce_window: Duration,
            on_snapshot: F,
        ) -> Option<Self>
        where
            F: Fn(PrivacySnapshot) + Send + 'static,
        {
            let stop_event = Arc::new(StopEvent::new_manual_reset()?);
            let thread_stop = Arc::clone(&stop_event);

            let join_handle = std::thread::Builder::new()
                .name("dland-privacy-watcher".into())
                .spawn(move || {
                    run_watcher_loop(roots, debounce_window, thread_stop, on_snapshot);
                })
                .ok()?;

            Some(Self {
                stop_event,
                join_handle: Some(join_handle),
            })
        }

        /// Signals the watcher thread to stop and joins it cleanly (idempotent).
        pub fn shutdown(&mut self) {
            self.stop_event.signal();
            if let Some(handle) = self.join_handle.take() {
                let _ = handle.join();
            }
        }
    }

    impl Drop for PrivacyWatcher {
        fn drop(&mut self) {
            self.shutdown();
        }
    }

    fn run_watcher_loop<F>(
        roots: [WatchRoot; 4],
        debounce_window: Duration,
        stop_event: Arc<StopEvent>,
        on_snapshot: F,
    ) where
        F: Fn(PrivacySnapshot) + Send + 'static,
    {
        let mut branch_events: Vec<EventHandleGuard> = Vec::with_capacity(4);
        for _ in 0..4 {
            match EventHandleGuard::new_auto_reset() {
                Some(ev) => branch_events.push(ev),
                None => return,
            }
        }

        let mut watch_keys: [Option<RegKeyGuard>; 4] = [None, None, None, None];
        let mut state = PrivacyWatchState::new(debounce_window);
        let init_now = Instant::now();

        // 1. Open and arm all 4 parent branches, then perform one initial baseline scan.
        for (idx, root) in roots.iter().enumerate() {
            if let Some(guard) = open_and_arm_root(root, branch_events[idx].raw()) {
                let apps = scan_consent_root_with_non_packaged(root, Some(guard.0));
                state.set_branch_apps(root.branch, apps);
                state.mark_healthy(root.branch);
                watch_keys[idx] = Some(guard);
            } else {
                let apps = scan_consent_root_with_non_packaged(root, None);
                state.set_branch_apps(root.branch, apps);
                state.mark_degraded(root.branch, init_now);
            }
        }

        if let Some(snap) = state.take_changed_snapshot()
            && !stop_event.is_signaled()
        {
            on_snapshot(snap);
        }

        // 2. Event-driven wait loop: INFINITE when idle & healthy; bounded when debouncing or retrying.
        while !stop_event.is_signaled() {
            let mut wait_handles = [HANDLE::default(); 5];
            let mut slot_to_branch = [0usize; 5];
            wait_handles[0] = stop_event.raw();
            let mut handle_count = 1usize;

            for (idx, key_opt) in watch_keys.iter().enumerate() {
                if key_opt.is_some() {
                    wait_handles[handle_count] = branch_events[idx].raw();
                    slot_to_branch[handle_count] = idx;
                    handle_count += 1;
                }
            }

            let timeout_ms = match state.next_wait_timeout(Instant::now()) {
                None => INFINITE,
                Some(dur) => dur.as_millis().min(u128::from(u32::MAX - 1)) as u32,
            };

            let wait_res =
                unsafe { WaitForMultipleObjects(&wait_handles[..handle_count], false, timeout_ms) };

            if wait_res == WAIT_OBJECT_0 {
                break;
            }

            let now = Instant::now();
            if wait_res.0 > WAIT_OBJECT_0.0 && (wait_res.0 - WAIT_OBJECT_0.0) < handle_count as u32
            {
                let slot = (wait_res.0 - WAIT_OBJECT_0.0) as usize;
                let idx = slot_to_branch[slot];
                let branch = roots[idx].branch;
                state.mark_dirty(branch, now);

                // Re-arm immediately before debounce expires so writes during debounce/scan are never lost.
                let rearmed = watch_keys[idx]
                    .as_ref()
                    .is_some_and(|g| arm_notify(g.0, branch_events[idx].raw()));
                if !rearmed {
                    watch_keys[idx] = None;
                    if let Some(guard) = open_and_arm_root(&roots[idx], branch_events[idx].raw()) {
                        watch_keys[idx] = Some(guard);
                        state.mark_healthy(branch);
                    } else {
                        state.mark_degraded(branch, now);
                    }
                }
            } else if wait_res == WAIT_FAILED {
                if stop_event.is_signaled() {
                    break;
                }
                std::thread::sleep(Duration::from_millis(50));
            } else if wait_res != WAIT_TIMEOUT && stop_event.is_signaled() {
                break;
            }

            // 3. Process due degraded-branch retries and due debounced dirty branches.
            let check_now = Instant::now();
            let mut scanned_any = false;

            for branch in state.take_due_retries(check_now) {
                let idx = branch.index();
                if let Some(guard) = open_and_arm_root(&roots[idx], branch_events[idx].raw()) {
                    let apps = scan_consent_root_with_non_packaged(&roots[idx], Some(guard.0));
                    state.set_branch_apps(branch, apps);
                    state.mark_healthy(branch);
                    watch_keys[idx] = Some(guard);
                } else {
                    // Fallback read-only local check so active status is not missed if KEY_NOTIFY fails.
                    let apps = scan_consent_root_with_non_packaged(&roots[idx], None);
                    state.set_branch_apps(branch, apps);
                    state.mark_degraded(branch, check_now);
                }
                scanned_any = true;
            }

            for branch in state.take_due_dirty_branches(check_now) {
                let idx = branch.index();
                let open_hkey = watch_keys[idx].as_ref().map(|g| g.0);
                let apps = scan_consent_root_with_non_packaged(&roots[idx], open_hkey);
                state.set_branch_apps(branch, apps);
                scanned_any = true;
            }

            if scanned_any
                && let Some(snap) = state.take_changed_snapshot()
                && !stop_event.is_signaled()
            {
                on_snapshot(snap);
            }
        }
    }

    #[cfg(test)]
    mod win32_tests {
        use std::sync::mpsc;
        use std::time::{Duration, Instant};

        use windows::Win32::System::Registry::{
            HKEY, HKEY_CURRENT_USER, KEY_WRITE, REG_OPTION_NON_VOLATILE, REG_QWORD,
            RegCreateKeyExW, RegDeleteTreeW, RegSetValueExW,
        };
        use windows::core::{PCWSTR, w};

        use super::{ConsentBranch, PrivacyWatcher, RegKeyGuard, WatchRoot};

        struct TempRegTreeGuard {
            subkey_wide: Vec<u16>,
        }

        impl TempRegTreeGuard {
            fn new(subkey: &str) -> Self {
                let mut subkey_wide: Vec<u16> = subkey.encode_utf16().collect();
                subkey_wide.push(0);
                Self { subkey_wide }
            }
        }

        impl Drop for TempRegTreeGuard {
            fn drop(&mut self) {
                unsafe {
                    let _ = RegDeleteTreeW(HKEY_CURRENT_USER, PCWSTR(self.subkey_wide.as_ptr()));
                }
            }
        }

        fn to_wide(s: &str) -> Vec<u16> {
            let mut v: Vec<u16> = s.encode_utf16().collect();
            v.push(0);
            v
        }

        fn create_key(path: &str) -> RegKeyGuard {
            let wide = to_wide(path);
            let mut hkey = HKEY::default();
            let err = unsafe {
                RegCreateKeyExW(
                    HKEY_CURRENT_USER,
                    PCWSTR(wide.as_ptr()),
                    Some(0),
                    PCWSTR::null(),
                    REG_OPTION_NON_VOLATILE,
                    KEY_WRITE,
                    None,
                    &mut hkey,
                    None,
                )
            };
            assert!(err.is_ok(), "RegCreateKeyExW failed for {path}: {err:?}");
            RegKeyGuard(hkey)
        }

        fn write_qword(hkey: HKEY, name: PCWSTR, val: u64) {
            let bytes = val.to_le_bytes();
            let err = unsafe { RegSetValueExW(hkey, name, Some(0), REG_QWORD, Some(&bytes)) };
            assert!(err.is_ok(), "RegSetValueExW failed: {err:?}");
        }

        #[test]
        fn watcher_detects_registry_subtree_write_within_debounce_and_shuts_down_cleanly() {
            let pid = std::process::id();
            let base = format!("Software\\DLAND_Test_PrivacyWatcher_{pid}");
            let _cleanup = TempRegTreeGuard::new(&base);

            let mic_root = format!("{base}\\microphone");
            let mic_np = format!("{mic_root}\\NonPackaged");
            let cam_root = format!("{base}\\webcam");
            let missing_1 = format!("{base}\\unused_hklm_mic");
            let missing_2 = format!("{base}\\unused_hklm_cam");

            let _k1 = create_key(&mic_root);
            let _k2 = create_key(&mic_np);
            let _k3 = create_key(&cam_root);

            let roots = [
                WatchRoot::new(ConsentBranch::HkcuMicrophone, HKEY_CURRENT_USER, &mic_root),
                WatchRoot::new(ConsentBranch::HklmMicrophone, HKEY_CURRENT_USER, &missing_1),
                WatchRoot::new(ConsentBranch::HkcuWebcam, HKEY_CURRENT_USER, &cam_root),
                WatchRoot::new(ConsentBranch::HklmWebcam, HKEY_CURRENT_USER, &missing_2),
            ];

            let (tx, rx) = mpsc::channel();
            let mut watcher =
                PrivacyWatcher::spawn_with_roots(roots, Duration::from_millis(100), move |snap| {
                    let _ = tx.send(snap);
                })
                .expect("PrivacyWatcher should spawn");

            // Write an active NonPackaged microphone entry and verify notification arrives quickly.
            let app_key_path = format!("{mic_np}\\C:#Program Files#Zoom#Zoom.exe");
            let t0 = Instant::now();
            let app_key = create_key(&app_key_path);
            write_qword(app_key.0, w!("LastUsedTimeStart"), 133_500_000_000_000_000);
            write_qword(app_key.0, w!("LastUsedTimeStop"), 0);

            let snap = rx
                .recv_timeout(Duration::from_millis(1_000))
                .expect("watcher should emit activation snapshot");
            assert!(snap.mic_active);
            assert!(!snap.cam_active);
            assert_eq!(snap.mic_apps, vec!["Zoom".to_string()]);
            assert!(
                t0.elapsed() < Duration::from_millis(1_000),
                "event-driven detection should complete promptly"
            );

            // Mark microphone stopped and verify deactivation snapshot.
            write_qword(app_key.0, w!("LastUsedTimeStop"), 133_500_000_100_000_000);
            let stop_snap = rx
                .recv_timeout(Duration::from_millis(1_000))
                .expect("watcher should emit deactivation snapshot");
            assert!(!stop_snap.mic_active);
            assert!(stop_snap.mic_apps.is_empty());

            // Verify shutdown wakes and joins thread cleanly.
            let t_stop = Instant::now();
            watcher.shutdown();
            assert!(
                t_stop.elapsed() < Duration::from_millis(500),
                "watcher shutdown should wake immediately via stop event"
            );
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

        // clear() resets cached snapshot and active notice so re-enabling triggers fresh alerts
        prov.clear();
        assert_eq!(prov.snapshot(), &PrivacySnapshot::default());
        assert!(prov.peek().is_none());
    }

    #[test]
    fn utf16_ascii_case_insensitive_match_avoids_allocation() {
        let np: Vec<u16> = "NonPackaged".encode_utf16().collect();
        let np_lower: Vec<u16> = "nonpackaged".encode_utf16().collect();
        let np_upper: Vec<u16> = "NONPACKAGED".encode_utf16().collect();
        let other: Vec<u16> = "Zoom.exe".encode_utf16().collect();
        let non_ascii: Vec<u16> = "NonPackag\u{00E9}d".encode_utf16().collect();

        assert!(utf16_eq_ignore_ascii_case(&np, b"NonPackaged"));
        assert!(utf16_eq_ignore_ascii_case(&np_lower, b"NonPackaged"));
        assert!(utf16_eq_ignore_ascii_case(&np_upper, b"NonPackaged"));
        assert!(!utf16_eq_ignore_ascii_case(&other, b"NonPackaged"));
        assert!(!utf16_eq_ignore_ascii_case(&non_ascii, b"NonPackaged"));
    }

    #[test]
    fn watch_state_merges_branches_deduplicates_and_detects_changes() {
        let mut state = PrivacyWatchState::new(Duration::from_millis(DEFAULT_DEBOUNCE_MS));
        // Initial empty state matches default last_emitted -> no spurious emission.
        assert!(state.take_changed_snapshot().is_none());

        state.set_branch_apps(
            ConsentBranch::HkcuMicrophone,
            vec!["Zoom".into(), "WeChat".into()],
        );
        state.set_branch_apps(
            ConsentBranch::HklmMicrophone,
            vec!["WeChat".into(), "Discord".into()],
        );
        state.set_branch_apps(ConsentBranch::HkcuWebcam, vec!["OBS".into()]);
        state.set_branch_apps(ConsentBranch::HklmWebcam, vec!["OBS".into()]);

        let snap = state
            .take_changed_snapshot()
            .expect("first active snapshot should emit");
        assert!(snap.mic_active);
        assert!(snap.cam_active);
        assert_eq!(snap.mic_apps, vec!["Zoom", "WeChat", "Discord"]);
        assert_eq!(snap.cam_apps, vec!["OBS"]);

        // Re-evaluating without changes returns None.
        assert!(state.take_changed_snapshot().is_none());

        // Updating only the webcam branch preserves cached mic apps untouched.
        state.set_branch_apps(ConsentBranch::HkcuWebcam, Vec::new());
        state.set_branch_apps(ConsentBranch::HklmWebcam, Vec::new());
        let next = state
            .take_changed_snapshot()
            .expect("deactivating webcam should emit");
        assert!(next.mic_active);
        assert!(!next.cam_active);
        assert_eq!(next.mic_apps, vec!["Zoom", "WeChat", "Discord"]);
        assert!(next.cam_apps.is_empty());
    }

    #[test]
    fn watch_state_debounces_bursts_and_tracks_only_dirty_branches() {
        let mut state = PrivacyWatchState::new(Duration::from_millis(150));
        let t0 = Instant::now();
        assert_eq!(state.next_wait_timeout(t0), None);
        assert!(ConsentBranch::HkcuMicrophone.is_microphone());
        assert!(!ConsentBranch::HkcuWebcam.is_microphone());

        // Burst writes on HKCU mic at t0 and t0 + 40ms coalesce into a single 150ms window.
        state.mark_dirty(ConsentBranch::HkcuMicrophone, t0);
        assert_eq!(
            state.next_wait_timeout(t0),
            Some(Duration::from_millis(150))
        );

        let t_mid = t0 + Duration::from_millis(40);
        state.mark_dirty(ConsentBranch::HkcuMicrophone, t_mid);
        state.mark_dirty(ConsentBranch::HkcuWebcam, t_mid);
        // Deadline remains anchored at t0 + 150ms so burst writes cannot starve emission.
        assert_eq!(
            state.next_wait_timeout(t_mid),
            Some(Duration::from_millis(110))
        );
        assert!(state.take_due_dirty_branches(t_mid).is_empty());

        let t_due = t0 + Duration::from_millis(150);
        let dirty = state.take_due_dirty_branches(t_due);
        assert_eq!(
            dirty,
            vec![ConsentBranch::HkcuMicrophone, ConsentBranch::HkcuWebcam]
        );
        // After draining, idle timeout returns None (INFINITE).
        assert_eq!(state.next_wait_timeout(t_due), None);
    }

    #[test]
    fn watch_state_degraded_branch_uses_exponential_backoff_and_recovers() {
        let mut state = PrivacyWatchState::new(Duration::from_millis(150));
        let t0 = Instant::now();
        assert!(!state.has_degraded());

        state.mark_degraded(ConsentBranch::HklmWebcam, t0);
        assert!(state.has_degraded());
        assert_eq!(
            state.next_wait_timeout(t0),
            Some(Duration::from_millis(INITIAL_RETRY_BACKOFF_MS))
        );
        assert!(
            state
                .take_due_retries(t0 + Duration::from_millis(1_000))
                .is_empty()
        );

        let t1 = t0 + Duration::from_millis(INITIAL_RETRY_BACKOFF_MS);
        assert_eq!(state.take_due_retries(t1), vec![ConsentBranch::HklmWebcam]);

        // Second failure doubles backoff to 4s, capped at MAX_RETRY_BACKOFF_MS.
        state.mark_degraded(ConsentBranch::HklmWebcam, t1);
        assert_eq!(
            state.next_wait_timeout(t1),
            Some(Duration::from_millis(INITIAL_RETRY_BACKOFF_MS * 2))
        );

        // Recovery clears degraded state and resets backoff to initial value.
        state.mark_healthy(ConsentBranch::HklmWebcam);
        assert!(!state.has_degraded());
        assert_eq!(state.next_wait_timeout(t1), None);
    }

    #[test]
    fn snapshot_slot_coalesces_notifications_and_clears() {
        let slot = PrivacySnapshotSlot::new();
        assert!(slot.take().is_none());

        assert!(slot.publish(PrivacySnapshot {
            mic_active: true,
            cam_active: false,
            mic_apps: vec!["Zoom".into()],
            cam_apps: Vec::new(),
        }));
        // Second publish before UI drains coalesces notification (returns false) and keeps latest.
        assert!(!slot.publish(PrivacySnapshot {
            mic_active: true,
            cam_active: true,
            mic_apps: vec!["Zoom".into()],
            cam_apps: vec!["OBS".into()],
        }));

        let drained = slot.take().expect("latest snapshot");
        assert!(drained.cam_active);
        assert_eq!(drained.cam_apps, vec!["OBS"]);
        assert!(slot.take().is_none());

        // Clear resets pending state so subsequent publish notifies again.
        assert!(slot.publish(PrivacySnapshot::default()));
        slot.clear();
        assert!(slot.take().is_none());
        assert!(slot.publish(PrivacySnapshot::default()));
    }
}
