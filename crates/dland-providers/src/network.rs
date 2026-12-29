//! Network online / offline transition provider (`INetworkListManager`).

use dland_core::activity::{ActivityPriority, IslandActivity};
use dland_core::config::UiLanguage;

use crate::IslandProvider;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NetworkConnectivity {
    Internet,
    LocalOnly,
    Disconnected,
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

/// Converts raw Win32 `NLM_CONNECTIVITY` bitflags into [`NetworkConnectivity`].
///
/// Bit definitions from `netlistmgr.h`:
/// - `NLM_CONNECTIVITY_DISCONNECTED = 0x0000`
/// - `NLM_CONNECTIVITY_IPV4_INTERNET = 0x0040`
/// - `NLM_CONNECTIVITY_IPV6_INTERNET = 0x0400`
pub fn connectivity_from_nlm_flags(raw: i32) -> NetworkConnectivity {
    const IPV4_INTERNET: i32 = 0x0040;
    const IPV6_INTERNET: i32 = 0x0400;
    if (raw & (IPV4_INTERNET | IPV6_INTERNET)) != 0 {
        NetworkConnectivity::Internet
    } else if raw == 0 {
        NetworkConnectivity::Disconnected
    } else {
        NetworkConnectivity::LocalOnly
    }
}

/// Deduplicates `INetworkListManagerEvents::ConnectivityChanged` callbacks so identical
/// connectivity states do not wake the UI thread redundantly.
#[derive(Debug, Default)]
pub struct NetworkWatchTracker {
    last_emitted: Option<NetworkConnectivity>,
}

impl NetworkWatchTracker {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn accept(&mut self, state: NetworkConnectivity) -> Option<NetworkConnectivity> {
        if self.last_emitted == Some(state) {
            return None;
        }
        self.last_emitted = Some(state);
        Some(state)
    }
}

#[cfg(windows)]
pub mod win32 {
    use std::sync::{Arc, Mutex};
    use std::thread::{self, JoinHandle};

    use windows::Win32::Foundation::{CloseHandle, HANDLE, HWND, LPARAM, WAIT_OBJECT_0, WPARAM};
    use windows::Win32::Networking::NetworkListManager::{
        INetworkListManager, INetworkListManagerEvents, INetworkListManagerEvents_Impl,
        NLM_CONNECTIVITY, NetworkListManager,
    };
    use windows::Win32::System::Com::{
        CLSCTX_ALL, COINIT_APARTMENTTHREADED, COINIT_MULTITHREADED, CoCreateInstance,
        CoInitializeEx, CoUninitialize, IConnectionPointContainer,
    };
    use windows::Win32::System::Threading::{
        CreateEventW, INFINITE, SetEvent, WaitForSingleObject,
    };
    use windows::Win32::UI::WindowsAndMessaging::PostMessageW;
    use windows::core::{IUnknown, Interface, Result as WinResult, implement};

    use super::{NetworkConnectivity, NetworkWatchTracker, connectivity_from_nlm_flags};

    #[implement(INetworkListManagerEvents)]
    struct NetworkEventsSink {
        hwnd_raw: usize,
        notify_msg: u32,
        shared: Arc<Mutex<(NetworkWatchTracker, Option<NetworkConnectivity>)>>,
    }

    impl NetworkEventsSink {
        fn push_state(&self, state: NetworkConnectivity) {
            let changed = if let Ok(mut guard) = self.shared.lock() {
                if let Some(emitted) = guard.0.accept(state) {
                    guard.1 = Some(emitted);
                    true
                } else {
                    false
                }
            } else {
                false
            };
            if changed {
                let hwnd = HWND(self.hwnd_raw as *mut _);
                if !hwnd.is_invalid() {
                    let _ =
                        unsafe { PostMessageW(Some(hwnd), self.notify_msg, WPARAM(0), LPARAM(0)) };
                }
            }
        }
    }

    impl INetworkListManagerEvents_Impl for NetworkEventsSink_Impl {
        fn ConnectivityChanged(&self, newconnectivity: NLM_CONNECTIVITY) -> WinResult<()> {
            self.push_state(connectivity_from_nlm_flags(newconnectivity.0));
            Ok(())
        }
    }

    /// Event-driven `INetworkListManagerEvents` watcher attached via `IConnectionPoint` on a
    /// dedicated MTA COM thread with zero steady-state polling.
    pub struct NetworkWatcher {
        stop_event_raw: usize,
        shared: Arc<Mutex<(NetworkWatchTracker, Option<NetworkConnectivity>)>>,
        handle: Option<JoinHandle<()>>,
    }

    impl NetworkWatcher {
        pub fn start(hwnd: HWND, notify_msg: u32) -> Option<Self> {
            let stop_event = unsafe { CreateEventW(None, true, false, None) }.ok()?;
            let stop_event_raw = stop_event.0 as usize;
            let shared = Arc::new(Mutex::new((NetworkWatchTracker::new(), None)));
            let worker_shared = Arc::clone(&shared);
            let hwnd_raw = hwnd.0 as usize;

            let handle = thread::Builder::new()
                .name("dland-network-watch".into())
                .spawn(move || {
                    let com_ok = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.is_ok();
                    let stop_h = HANDLE(stop_event_raw as *mut _);

                    loop {
                        let setup = (|| -> WinResult<_> {
                            let mgr: INetworkListManager =
                                unsafe { CoCreateInstance(&NetworkListManager, None, CLSCTX_ALL) }?;
                            let initial_flags = unsafe { mgr.GetConnectivity() }.ok();
                            let cpc: IConnectionPointContainer = mgr.cast()?;
                            let cp = unsafe {
                                cpc.FindConnectionPoint(&INetworkListManagerEvents::IID)
                            }?;
                            let sink: INetworkListManagerEvents = NetworkEventsSink {
                                hwnd_raw,
                                notify_msg,
                                shared: Arc::clone(&worker_shared),
                            }
                            .into();
                            let sink_unk: IUnknown = sink.cast()?;
                            let cookie = unsafe { cp.Advise(&sink_unk) }?;
                            Ok((mgr, cp, cookie, initial_flags))
                        })();

                        match setup {
                            Ok((_mgr, cp, cookie, initial_flags)) => {
                                if let Some(flags) = initial_flags {
                                    let state = connectivity_from_nlm_flags(flags.0);
                                    let changed = if let Ok(mut guard) = worker_shared.lock() {
                                        if let Some(emitted) = guard.0.accept(state) {
                                            guard.1 = Some(emitted);
                                            true
                                        } else {
                                            false
                                        }
                                    } else {
                                        false
                                    };
                                    if changed {
                                        let hwnd = HWND(hwnd_raw as *mut _);
                                        if !hwnd.is_invalid() {
                                            let _ = unsafe {
                                                PostMessageW(
                                                    Some(hwnd),
                                                    notify_msg,
                                                    WPARAM(0),
                                                    LPARAM(0),
                                                )
                                            };
                                        }
                                    }
                                }

                                // Sleep indefinitely until shutdown; COM RPC delivers callbacks.
                                let _ = unsafe { WaitForSingleObject(stop_h, INFINITE) };
                                unsafe {
                                    let _ = cp.Unadvise(cookie);
                                }
                                break;
                            }
                            Err(_) => {
                                // Transient COM / netprofm error: wait before retrying, or exit on stop.
                                let wait = unsafe { WaitForSingleObject(stop_h, 5_000) };
                                if wait == WAIT_OBJECT_0 {
                                    break;
                                }
                            }
                        }
                    }

                    if com_ok {
                        unsafe { CoUninitialize() };
                    }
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
                shared,
                handle,
            })
        }

        pub fn take_latest(&self) -> Option<NetworkConnectivity> {
            self.shared.lock().ok().and_then(|mut g| g.1.take())
        }
    }

    impl Drop for NetworkWatcher {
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
            Some(connectivity_from_nlm_flags(flags.0))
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
    fn maps_nlm_connectivity_flags_and_deduplicates_watcher_callbacks() {
        assert_eq!(
            connectivity_from_nlm_flags(0),
            NetworkConnectivity::Disconnected
        );
        assert_eq!(
            connectivity_from_nlm_flags(0x0001),
            NetworkConnectivity::LocalOnly
        );
        assert_eq!(
            connectivity_from_nlm_flags(0x0040),
            NetworkConnectivity::Internet
        );
        assert_eq!(
            connectivity_from_nlm_flags(0x0400),
            NetworkConnectivity::Internet
        );
        assert_eq!(
            connectivity_from_nlm_flags(0x0443),
            NetworkConnectivity::Internet
        );

        let mut tracker = NetworkWatchTracker::new();
        assert_eq!(
            tracker.accept(NetworkConnectivity::Internet),
            Some(NetworkConnectivity::Internet)
        );
        assert_eq!(tracker.accept(NetworkConnectivity::Internet), None);
        assert_eq!(
            tracker.accept(NetworkConnectivity::Disconnected),
            Some(NetworkConnectivity::Disconnected)
        );
        assert_eq!(tracker.accept(NetworkConnectivity::Disconnected), None);
        assert_eq!(
            tracker.accept(NetworkConnectivity::LocalOnly),
            Some(NetworkConnectivity::LocalOnly)
        );
    }
}
