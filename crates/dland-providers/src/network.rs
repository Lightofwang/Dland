//! Network online / offline transition provider (`NotifyNetworkConnectivityHintChange` with
//! `INetworkListManager` fallback).

use std::sync::Mutex;

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NetworkConnectivity {
    Internet,
    LocalOnly,
    Disconnected,
}

/// Raw `NL_NETWORK_CONNECTIVITY_LEVEL_HINT` values from WinSock / IP Helper (`netioapi.h`).
pub const CONNECTIVITY_LEVEL_HINT_UNKNOWN: i32 = 0;
pub const CONNECTIVITY_LEVEL_HINT_NONE: i32 = 1;
pub const CONNECTIVITY_LEVEL_HINT_LOCAL_ACCESS: i32 = 2;
pub const CONNECTIVITY_LEVEL_HINT_INTERNET_ACCESS: i32 = 3;
pub const CONNECTIVITY_LEVEL_HINT_CONSTRAINED_INTERNET_ACCESS: i32 = 4;
pub const CONNECTIVITY_LEVEL_HINT_HIDDEN: i32 = 5;

/// Maps a raw `NL_NETWORK_CONNECTIVITY_LEVEL_HINT` discriminant into [`NetworkConnectivity`].
///
/// Returns `None` for transient `Hidden` (and unknown future values) so callers ignore them
/// without disturbing the current connectivity baseline.
pub fn map_connectivity_level_hint(level: i32) -> Option<NetworkConnectivity> {
    match level {
        CONNECTIVITY_LEVEL_HINT_INTERNET_ACCESS => Some(NetworkConnectivity::Internet),
        CONNECTIVITY_LEVEL_HINT_LOCAL_ACCESS
        | CONNECTIVITY_LEVEL_HINT_CONSTRAINED_INTERNET_ACCESS => {
            Some(NetworkConnectivity::LocalOnly)
        }
        CONNECTIVITY_LEVEL_HINT_NONE | CONNECTIVITY_LEVEL_HINT_UNKNOWN => {
            Some(NetworkConnectivity::Disconnected)
        }
        CONNECTIVITY_LEVEL_HINT_HIDDEN => None,
        _ => None,
    }
}

#[derive(Default)]
struct NetworkSlotState {
    latest: Option<NetworkConnectivity>,
    notified: bool,
}

/// Lock-guarded coalescing result slot delivering network connectivity updates from the
/// Windows IP Helper callback threadpool to the UI thread with at-most-one pending
/// `PostMessageW` notification.
pub struct NetworkSnapshotSlot {
    state: Mutex<NetworkSlotState>,
}

impl Default for NetworkSnapshotSlot {
    fn default() -> Self {
        Self::new()
    }
}

impl NetworkSnapshotSlot {
    pub fn new() -> Self {
        Self {
            state: Mutex::new(NetworkSlotState::default()),
        }
    }

    /// Stores the latest connectivity state and returns `true` when the caller should post a
    /// wake message to the UI thread.
    pub fn publish(&self, state: NetworkConnectivity) -> bool {
        let Ok(mut guard) = self.state.lock() else {
            return false;
        };
        guard.latest = Some(state);
        if !guard.notified {
            guard.notified = true;
            true
        } else {
            false
        }
    }

    /// Drains the latest pending connectivity state and resets the notification coalescing flag.
    pub fn take(&self) -> Option<NetworkConnectivity> {
        let Ok(mut guard) = self.state.lock() else {
            return None;
        };
        guard.notified = false;
        guard.latest.take()
    }

    /// Clears any queued connectivity state (used when network monitoring is disabled).
    pub fn clear(&self) {
        if let Ok(mut guard) = self.state.lock() {
            guard.latest = None;
            guard.notified = false;
        }
    }
}

pub struct NetworkProvider {
    running: bool,
    last: Option<NetworkConnectivity>,
    active: Option<IslandActivity>,
}

impl Default for NetworkProvider {
    fn default() -> Self {
        Self::new()
    }
}

impl NetworkProvider {
    pub fn new() -> Self {
        Self {
            running: false,
            last: None,
            active: None,
        }
    }

    pub fn connectivity(&self) -> Option<NetworkConnectivity> {
        self.last
    }

    /// Resets cached connectivity baseline and active notice (used when network monitoring is
    /// disabled).
    pub fn clear(&mut self) {
        self.last = None;
        self.active = None;
    }

    /// Feeds a connectivity sample; emits a transient pill notice only on state transitions.
    pub fn update_sample(
        &mut self,
        state: NetworkConnectivity,
        lang: UiLanguage,
    ) -> Option<IslandActivity> {
        let changed = self.last.is_some_and(|prev| prev != state);
        self.last = Some(state);
        if !changed {
            return None;
        }
        let (title, glyph, prio) = match (state, lang) {
            (NetworkConnectivity::Internet, UiLanguage::Zh) => {
                ("网络已恢复连接", "\u{E701}", ActivityPriority::Normal)
            }
            (NetworkConnectivity::LocalOnly, UiLanguage::Zh) => (
                "仅局域网连接（无互联网）",
                "\u{E871}",
                ActivityPriority::High,
            ),
            (NetworkConnectivity::Disconnected, UiLanguage::Zh) => {
                ("网络连接已断开", "\u{EB55}", ActivityPriority::High)
            }
            (NetworkConnectivity::Internet, UiLanguage::En) => {
                ("Back Online", "\u{E701}", ActivityPriority::Normal)
            }
            (NetworkConnectivity::LocalOnly, UiLanguage::En) => {
                ("Local Network Only", "\u{E871}", ActivityPriority::High)
            }
            (NetworkConnectivity::Disconnected, UiLanguage::En) => {
                ("Network Disconnected", "\u{EB55}", ActivityPriority::High)
            }
        };
        let mut act = IslandActivity::new(format!("net:{state:?}"), "network", title);
        act.priority = prio;
        act.glyph = glyph.to_string();
        act.wants_main_slot = true;
        act.auto_dismiss_after_ms = Some(2_800);
        self.active = Some(act.clone());
        Some(act)
    }
}

impl IslandProvider for NetworkProvider {
    fn id(&self) -> &'static str {
        "network"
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
    use windows::Win32::Foundation::{FreeLibrary, HANDLE, HMODULE, NO_ERROR, WIN32_ERROR};
    use windows::Win32::NetworkManagement::IpHelper::{
        CancelMibChangeNotify2, PNETWORK_CONNECTIVITY_HINT_CHANGE_CALLBACK,
    };
    use windows::Win32::Networking::NetworkListManager::{
        INetworkListManager, NLM_CONNECTIVITY_DISCONNECTED, NLM_CONNECTIVITY_IPV4_INTERNET,
        NLM_CONNECTIVITY_IPV6_INTERNET, NetworkListManager,
    };
    use windows::Win32::Networking::WinSock::NL_NETWORK_CONNECTIVITY_HINT;
    use windows::Win32::System::Com::{
        CLSCTX_ALL, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize,
    };
    use windows::Win32::System::LibraryLoader::{
        GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW,
    };
    use windows::core::{s, w};

    use super::{NetworkConnectivity, map_connectivity_level_hint};

    type NotifyNetworkConnectivityHintChangeFn = unsafe extern "system" fn(
        callback: PNETWORK_CONNECTIVITY_HINT_CHANGE_CALLBACK,
        callercontext: *const core::ffi::c_void,
        initialnotification: bool,
        notificationhandle: *mut HANDLE,
    ) -> WIN32_ERROR;

    /// Maps a Windows `NL_NETWORK_CONNECTIVITY_HINT` into [`NetworkConnectivity`].
    pub fn map_connectivity_hint(
        hint: NL_NETWORK_CONNECTIVITY_HINT,
    ) -> Option<NetworkConnectivity> {
        map_connectivity_level_hint(hint.ConnectivityLevel.0)
    }

    struct WatcherContext {
        on_change: Box<dyn Fn(NetworkConnectivity) + Send + Sync>,
    }

    unsafe extern "system" fn connectivity_hint_callback(
        caller_context: *const core::ffi::c_void,
        hint: NL_NETWORK_CONNECTIVITY_HINT,
    ) {
        if caller_context.is_null() {
            return;
        }
        let Some(state) = map_connectivity_hint(hint) else {
            return;
        };
        let ctx = unsafe { &*(caller_context as *const WatcherContext) };
        (ctx.on_change)(state);
    }

    /// COM-free, event-driven Windows network connectivity watcher powered by IP Helper's
    /// `NotifyNetworkConnectivityHintChange` (Windows 10 2004+ / Windows 11).
    ///
    /// Dynamically resolves `NotifyNetworkConnectivityHintChange` from `iphlpapi.dll` so older
    /// Windows 10 builds launch cleanly and return `None` from [`NetworkWatcher::spawn`] to
    /// engage the controlled [`NetworkComSession`] fallback.
    pub struct NetworkWatcher {
        handle: HANDLE,
        ctx: *mut WatcherContext,
        module: HMODULE,
    }

    // SAFETY: `NetworkWatcher` exclusively owns the IP Helper registration handle, the
    // heap-allocated `WatcherContext` (whose closure is `Send + Sync`), and the `iphlpapi.dll`
    // module reference. `shutdown()` cancels the registration synchronously before freeing.
    unsafe impl Send for NetworkWatcher {}

    impl NetworkWatcher {
        /// Registers a system connectivity hint notification with `initialnotification = true`
        /// so the caller receives an immediate baseline sample followed by push notifications on
        /// every connectivity change.
        pub fn spawn<F>(on_change: F) -> Option<Self>
        where
            F: Fn(NetworkConnectivity) + Send + Sync + 'static,
        {
            let module =
                unsafe { LoadLibraryExW(w!("iphlpapi.dll"), None, LOAD_LIBRARY_SEARCH_SYSTEM32) }
                    .ok()?;
            let Some(proc_addr) =
                (unsafe { GetProcAddress(module, s!("NotifyNetworkConnectivityHintChange")) })
            else {
                unsafe {
                    let _ = FreeLibrary(module);
                }
                return None;
            };
            let notify_fn: NotifyNetworkConnectivityHintChangeFn =
                unsafe { std::mem::transmute(proc_addr) };

            let ctx = Box::into_raw(Box::new(WatcherContext {
                on_change: Box::new(on_change),
            }));
            let mut handle = HANDLE::default();
            let err = unsafe {
                notify_fn(
                    Some(connectivity_hint_callback),
                    ctx as *const core::ffi::c_void,
                    true,
                    &mut handle,
                )
            };
            if err != NO_ERROR || handle.is_invalid() {
                unsafe {
                    drop(Box::from_raw(ctx));
                    let _ = FreeLibrary(module);
                }
                return None;
            }

            Some(Self {
                handle,
                ctx,
                module,
            })
        }

        /// Cancels the system notification synchronously via `CancelMibChangeNotify2` and frees
        /// the callback context cleanly (idempotent).
        pub fn shutdown(&mut self) {
            if !self.handle.is_invalid() {
                let handle = std::mem::take(&mut self.handle);
                // `CancelMibChangeNotify2` waits for any in-flight callback invocation to return
                // before returning, guaranteeing `self.ctx` is no longer accessed afterward.
                unsafe {
                    let _ = CancelMibChangeNotify2(handle);
                }
            }
            if !self.ctx.is_null() {
                let ctx = std::mem::replace(&mut self.ctx, std::ptr::null_mut());
                unsafe {
                    drop(Box::from_raw(ctx));
                }
            }
            if !self.module.is_invalid() {
                let module = std::mem::take(&mut self.module);
                unsafe {
                    let _ = FreeLibrary(module);
                }
            }
        }
    }

    impl Drop for NetworkWatcher {
        fn drop(&mut self) {
            self.shutdown();
        }
    }

    /// Reusable `INetworkListManager` COM session for a thread that has already initialized COM.
    ///
    /// Lazily creates and caches `INetworkListManager` across polls, clearing the cached
    /// interface on failure so subsequent polls recover cleanly.
    pub struct NetworkComSession {
        manager: Option<INetworkListManager>,
    }

    impl Default for NetworkComSession {
        fn default() -> Self {
            Self::new()
        }
    }

    impl NetworkComSession {
        pub fn new() -> Self {
            Self { manager: None }
        }

        /// Queries system internet connectivity using the cached `INetworkListManager`.
        pub fn sample_connectivity(&mut self) -> Option<NetworkConnectivity> {
            if self.manager.is_none() {
                self.manager =
                    unsafe { CoCreateInstance(&NetworkListManager, None, CLSCTX_ALL) }.ok();
            }
            let mgr = self.manager.as_ref()?;
            let Ok(flags) = (unsafe { mgr.GetConnectivity() }) else {
                self.manager = None;
                return None;
            };
            let raw = flags.0;
            if (raw & (NLM_CONNECTIVITY_IPV4_INTERNET.0 | NLM_CONNECTIVITY_IPV6_INTERNET.0)) != 0 {
                Some(NetworkConnectivity::Internet)
            } else if raw == NLM_CONNECTIVITY_DISCONNECTED.0 {
                Some(NetworkConnectivity::Disconnected)
            } else {
                Some(NetworkConnectivity::LocalOnly)
            }
        }
    }

    /// Queries system internet connectivity via Windows `INetworkListManager`.
    pub fn sample_connectivity() -> Option<NetworkConnectivity> {
        let com_ok = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) }.is_ok();
        let res = NetworkComSession::new().sample_connectivity();
        if com_ok {
            unsafe { CoUninitialize() };
        }
        res
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn emits_notice_only_on_network_transitions() {
        let mut prov = NetworkProvider::new();
        prov.start();
        assert!(
            prov.update_sample(NetworkConnectivity::Internet, UiLanguage::Zh)
                .is_none()
        );
        let drop = prov
            .update_sample(NetworkConnectivity::Disconnected, UiLanguage::Zh)
            .unwrap();
        assert!(drop.title.contains("断开"));
        assert!(
            prov.update_sample(NetworkConnectivity::Disconnected, UiLanguage::Zh)
                .is_none()
        );
    }

    #[test]
    fn covers_local_only_and_internet_recovery_in_zh_and_en() {
        let mut prov = NetworkProvider::new();
        prov.start();

        assert!(
            prov.update_sample(NetworkConnectivity::Internet, UiLanguage::Zh)
                .is_none()
        );
        assert_eq!(prov.connectivity(), Some(NetworkConnectivity::Internet));

        // Transition to LocalOnly in Zh
        let local_zh = prov
            .update_sample(NetworkConnectivity::LocalOnly, UiLanguage::Zh)
            .unwrap();
        assert_eq!(local_zh.id, "net:LocalOnly");
        assert_eq!(local_zh.title, "仅局域网连接（无互联网）");
        assert_eq!(local_zh.glyph, "\u{E871}");
        assert_eq!(local_zh.priority, ActivityPriority::High);

        // Recovery back to Internet in Zh
        let online_zh = prov
            .update_sample(NetworkConnectivity::Internet, UiLanguage::Zh)
            .unwrap();
        assert_eq!(online_zh.id, "net:Internet");
        assert_eq!(online_zh.title, "网络已恢复连接");
        assert_eq!(online_zh.glyph, "\u{E701}");
        assert_eq!(online_zh.priority, ActivityPriority::Normal);

        // Transition to LocalOnly in En
        let local_en = prov
            .update_sample(NetworkConnectivity::LocalOnly, UiLanguage::En)
            .unwrap();
        assert_eq!(local_en.title, "Local Network Only");
        assert_eq!(local_en.glyph, "\u{E871}");
        assert_eq!(local_en.priority, ActivityPriority::High);

        // Transition to Disconnected in En
        let disc_en = prov
            .update_sample(NetworkConnectivity::Disconnected, UiLanguage::En)
            .unwrap();
        assert_eq!(disc_en.title, "Network Disconnected");
        assert_eq!(disc_en.glyph, "\u{EB55}");
        assert_eq!(disc_en.priority, ActivityPriority::High);

        // Recovery back to Internet in En
        let online_en = prov
            .update_sample(NetworkConnectivity::Internet, UiLanguage::En)
            .unwrap();
        assert_eq!(online_en.title, "Back Online");
        assert_eq!(online_en.glyph, "\u{E701}");
        assert_eq!(online_en.priority, ActivityPriority::Normal);
        assert_eq!(prov.connectivity(), Some(NetworkConnectivity::Internet));
    }

    #[test]
    fn maps_all_nl_connectivity_level_hints() {
        assert_eq!(
            map_connectivity_level_hint(CONNECTIVITY_LEVEL_HINT_INTERNET_ACCESS),
            Some(NetworkConnectivity::Internet)
        );
        assert_eq!(
            map_connectivity_level_hint(CONNECTIVITY_LEVEL_HINT_LOCAL_ACCESS),
            Some(NetworkConnectivity::LocalOnly)
        );
        assert_eq!(
            map_connectivity_level_hint(CONNECTIVITY_LEVEL_HINT_CONSTRAINED_INTERNET_ACCESS),
            Some(NetworkConnectivity::LocalOnly)
        );
        assert_eq!(
            map_connectivity_level_hint(CONNECTIVITY_LEVEL_HINT_NONE),
            Some(NetworkConnectivity::Disconnected)
        );
        assert_eq!(
            map_connectivity_level_hint(CONNECTIVITY_LEVEL_HINT_UNKNOWN),
            Some(NetworkConnectivity::Disconnected)
        );
        assert_eq!(
            map_connectivity_level_hint(CONNECTIVITY_LEVEL_HINT_HIDDEN),
            None
        );
        assert_eq!(map_connectivity_level_hint(99), None);
        assert_eq!(map_connectivity_level_hint(-1), None);
    }

    #[test]
    fn network_snapshot_slot_coalesces_and_clears() {
        let slot = NetworkSnapshotSlot::default();
        assert_eq!(slot.take(), None);

        // First publish returns true to request a UI wake message.
        assert!(slot.publish(NetworkConnectivity::Internet));
        // Subsequent publishes before take() coalesce the latest value and suppress duplicate wakes.
        assert!(!slot.publish(NetworkConnectivity::LocalOnly));
        assert!(!slot.publish(NetworkConnectivity::Disconnected));

        assert_eq!(slot.take(), Some(NetworkConnectivity::Disconnected));
        assert_eq!(slot.take(), None);

        // Re-armed after take().
        assert!(slot.publish(NetworkConnectivity::Internet));
        slot.clear();
        assert_eq!(slot.take(), None);

        // Re-armed after clear().
        assert!(slot.publish(NetworkConnectivity::LocalOnly));
        assert_eq!(slot.take(), Some(NetworkConnectivity::LocalOnly));
    }

    #[test]
    fn clear_resets_network_provider_baseline_and_active_notice() {
        let mut prov = NetworkProvider::default();
        prov.start();
        assert!(
            prov.update_sample(NetworkConnectivity::Internet, UiLanguage::En)
                .is_none()
        );
        assert!(
            prov.update_sample(NetworkConnectivity::Disconnected, UiLanguage::En)
                .is_some()
        );
        assert!(prov.peek().is_some());
        assert_eq!(prov.connectivity(), Some(NetworkConnectivity::Disconnected));

        prov.clear();
        assert_eq!(prov.connectivity(), None);
        assert!(prov.peek().is_none());

        // First sample after clear establishes a fresh baseline without emitting a spurious alert.
        assert!(
            prov.update_sample(NetworkConnectivity::Internet, UiLanguage::En)
                .is_none()
        );
        assert_eq!(prov.connectivity(), Some(NetworkConnectivity::Internet));
    }

    #[cfg(windows)]
    #[test]
    fn win32_connectivity_hint_constants_match_cross_platform_mapping() {
        use windows::Win32::Networking::WinSock::{
            NL_NETWORK_CONNECTIVITY_HINT, NetworkConnectivityLevelHintConstrainedInternetAccess,
            NetworkConnectivityLevelHintHidden, NetworkConnectivityLevelHintInternetAccess,
            NetworkConnectivityLevelHintLocalAccess, NetworkConnectivityLevelHintNone,
            NetworkConnectivityLevelHintUnknown,
        };

        let wrap = |level| {
            win32::map_connectivity_hint(NL_NETWORK_CONNECTIVITY_HINT {
                ConnectivityLevel: level,
                ..Default::default()
            })
        };
        assert_eq!(
            wrap(NetworkConnectivityLevelHintInternetAccess),
            Some(NetworkConnectivity::Internet)
        );
        assert_eq!(
            wrap(NetworkConnectivityLevelHintLocalAccess),
            Some(NetworkConnectivity::LocalOnly)
        );
        assert_eq!(
            wrap(NetworkConnectivityLevelHintConstrainedInternetAccess),
            Some(NetworkConnectivity::LocalOnly)
        );
        assert_eq!(
            wrap(NetworkConnectivityLevelHintNone),
            Some(NetworkConnectivity::Disconnected)
        );
        assert_eq!(
            wrap(NetworkConnectivityLevelHintUnknown),
            Some(NetworkConnectivity::Disconnected)
        );
        assert_eq!(wrap(NetworkConnectivityLevelHintHidden), None);
    }
}
