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

#[cfg(windows)]
pub mod win32 {
    use windows::Win32::Networking::NetworkListManager::{
        INetworkListManager, NLM_CONNECTIVITY_DISCONNECTED, NLM_CONNECTIVITY_IPV4_INTERNET,
        NLM_CONNECTIVITY_IPV6_INTERNET, NetworkListManager,
    };
    use windows::Win32::System::Com::{
        CLSCTX_ALL, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx, CoUninitialize,
    };

    use super::NetworkConnectivity;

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
}
